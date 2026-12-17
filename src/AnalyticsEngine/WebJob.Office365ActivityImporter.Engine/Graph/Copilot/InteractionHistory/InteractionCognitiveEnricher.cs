using Azure;
using Azure.AI.TextAnalytics;
using Common.Entities.Config;
using DataUtils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory
{
    /// <summary>
    /// Enriches Copilot interactions with sentiment, detected language and key phrases.
    /// </summary>
    public interface IInteractionCognitiveEnricher
    {
        bool IsEnabled { get; }

        /// <summary>
        /// Scores the given interactions in place, writing to <see cref="InteractionStats.SentimentScore"/>,
        /// <see cref="InteractionStats.LanguageName"/> and <see cref="InteractionStats.KeyPhrases"/>.
        /// </summary>
        /// <param name="stats">Stats objects to populate, aligned by index with <paramref name="bodies"/>.</param>
        /// <param name="bodies">
        /// Plain-text prompt bodies. Held only for the duration of the call and never returned.
        /// </param>
        /// <returns>Number of documents actually sent to Azure AI Language.</returns>
        Task<int> EnrichAsync(IReadOnlyList<InteractionStats> stats, IReadOnlyList<string> bodies);
    }

    /// <summary>No-op used when cognitive services aren't configured. Everything else still imports.</summary>
    public class NullInteractionCognitiveEnricher : IInteractionCognitiveEnricher
    {
        public static readonly NullInteractionCognitiveEnricher Instance = new NullInteractionCognitiveEnricher();

        public bool IsEnabled => false;

        public Task<int> EnrichAsync(IReadOnlyList<InteractionStats> stats, IReadOnlyList<string> bodies) => Task.FromResult(0);
    }

    /// <summary>
    /// Azure AI Language implementation: detects language, scores sentiment and extracts key phrases for
    /// <b>user prompts only</b>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Copilot responses are deliberately not scored. They are model output rather than a signal about the
    /// user, they are far longer than prompts (so they would dominate the per-character cognitive bill), and
    /// "how did our people feel about what they asked for" is the question this feature exists to answer.
    /// </para>
    /// <para>
    /// Every call is best-effort: a cognitive failure logs and continues, because losing a sentiment score
    /// must never cost us the interaction statistics, which are the point of the import.
    /// </para>
    /// <para>
    /// <b>Cost.</b> Every operation is billed per text record (1,000 characters) of every document sent to it, so
    /// everything here limits what is sent (see <see cref="InteractionCognitiveOptions"/>). Each operation can be
    /// switched off on its own. A prompt is cut to a maximum length. Prompts older than the scoring window, or shorter
    /// than the minimum word count, are not sent. A text already analysed this cycle is not sent again: its results
    /// are copied. A document is analysed in its detected language, or in the configured default, and one the service
    /// rejects for its language is left unscored rather than retried.
    /// </para>
    /// </remarks>
    public class AzureLanguageInteractionCognitiveEnricher : IInteractionCognitiveEnricher, IInteractionCognitiveCycleCounters
    {
        /// <summary>Azure AI Language caps a batch at 10 documents.</summary>
        private const int BatchSize = 10;

        /// <summary>
        /// The most characters sent for one prompt, whatever <c>CopilotInteractionCognitiveMaxChars</c> says. It keeps a
        /// document inside the service's 5,120-character limit for synchronous requests.
        /// </summary>
        internal const int MaxDocChars = 5_000;

        /// <summary>
        /// Cap on key phrases kept per prompt. Azure returns them ranked, so the tail is mostly noise, and an
        /// unbounded list would balloon the link table for one verbose prompt.
        /// </summary>
        internal const int MaxKeyPhrasesPerPrompt = 10;

        /// <summary>
        /// Matches the <c>keywords.name</c> column width. Longer phrases are dropped rather than truncated -
        /// a chopped phrase is meaningless as a topic, and truncation would silently merge distinct phrases
        /// that share a prefix.
        /// </summary>
        internal const int MaxKeyPhraseLength = 100;

        /// <summary>
        /// Texts whose results are remembered for the rest of a cycle. An entry is a hash, a score and at most ten
        /// short phrases, so this bounds memory on a very large cycle. Past it, repeats are still found within each
        /// chunk of users.
        /// </summary>
        internal const int MaxRememberedTextsPerCycle = 20_000;

        private readonly CognitiveServicesClient _client;
        private readonly ILogger _logger;
        private readonly InteractionCognitiveOptions _options;
        private readonly IClock _clock;

        // This cycle's results, keyed by a hash of the text (CognitiveTextPreparer.TextKey), never by the text itself.
        private readonly Dictionary<string, LanguageResult> _languages = new Dictionary<string, LanguageResult>(StringComparer.Ordinal);
        private readonly Dictionary<string, ScoreResult> _scores = new Dictionary<string, ScoreResult>(StringComparer.Ordinal);
        private InteractionCognitiveCycleStats _cycle = new InteractionCognitiveCycleStats();

        public AzureLanguageInteractionCognitiveEnricher(CognitiveServicesClient client, ILogger logger)
            : this(client, logger, null)
        {
        }

        public AzureLanguageInteractionCognitiveEnricher(CognitiveServicesClient client, ILogger logger,
            InteractionCognitiveOptions options, IClock clock = null)
        {
            _client = client;
            _logger = logger ?? NullLogger.Instance;
            _options = options ?? new InteractionCognitiveOptions();
            _clock = clock ?? SystemClock.Instance;
        }

        /// <summary>False when every operation is switched off, so nothing would ever be sent.</summary>
        public bool IsEnabled => _client != null && _options.AnyOperationEnabled;

        /// <summary>The counters of the cycle in progress.</summary>
        public InteractionCognitiveCycleStats Cycle => _cycle;

        /// <summary>Starts a cycle: new counters, and the previous cycle's results forgotten.</summary>
        public InteractionCognitiveCycleStats BeginCycle()
        {
            _cycle = new InteractionCognitiveCycleStats();
            _languages.Clear();
            _scores.Clear();
            return _cycle;
        }

        public async Task<int> EnrichAsync(IReadOnlyList<InteractionStats> stats, IReadOnlyList<string> bodies)
        {
            if (!IsEnabled || stats == null || bodies == null || stats.Count == 0)
                return 0;
            if (stats.Count != bodies.Count)
                throw new ArgumentException("stats and bodies must be the same length.", nameof(bodies));

            var prompts = SelectPrompts(stats, bodies);
            if (prompts.Count == 0)
                return 0;

            // Hashes of the texts this call sent to at least one operation.
            var sent = new HashSet<string>(StringComparer.Ordinal);
            var languages = await DetectLanguagesAsync(prompts, sent);
            var scores = await ScoreAsync(prompts, languages, sent);

            // Every prompt takes its text's results. The first prompt whose text was sent is the one that sent it.
            // Any other prompt with the same text, in this chunk or earlier in the cycle, is a duplicate that cost
            // nothing.
            var senders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prompt in prompts)
            {
                if (!sent.Contains(prompt.TextKey) || !senders.Add(prompt.TextKey))
                    _cycle.Deduplicated++;

                if (languages.TryGetValue(prompt.TextKey, out var language) && language?.Name != null)
                    prompt.Stats.LanguageName = language.Name;

                if (scores.TryGetValue(ScoreKey(prompt.TextKey, LanguageFor(prompt.TextKey, languages)), out var score))
                {
                    if (score.Sentiment.HasValue)
                        prompt.Stats.SentimentScore = score.Sentiment;
                    if (score.KeyPhrases != null)
                        prompt.Stats.KeyPhrases = new List<string>(score.KeyPhrases);
                }
            }

            return sent.Count;
        }

        /// <summary>
        /// The prompts worth sending, each cut to length. Prompts outside the scoring window or below the minimum word
        /// count are counted and left out; their statistics are imported all the same.
        /// </summary>
        private List<PendingPrompt> SelectPrompts(IReadOnlyList<InteractionStats> stats, IReadOnlyList<string> bodies)
        {
            var windowStartUtc = ScoringWindowStartUtc();
            var maxChars = _options.EffectiveMaxChars;
            var prompts = new List<PendingPrompt>();

            for (int i = 0; i < stats.Count; i++)
            {
                var s = stats[i];
                if (s == null || !s.IsUserPrompt)
                    continue;

                var body = bodies[i];
                if (string.IsNullOrWhiteSpace(body))
                    continue;

                if (s.CreatedUtc < windowStartUtc)
                {
                    _cycle.OutsideWindow++;
                    continue;
                }

                if (_options.MinWords > 0 && CognitiveTextPreparer.CountWords(body, _options.MinWords) < _options.MinWords)
                {
                    _cycle.SkippedTrivial++;
                    continue;
                }

                // Whitespace is collapsed before the cut, so two prompts that differ only in their spacing are cut at the
                // same place, send the same text and are analysed once. It is the text sent, and hashed. Only as much of
                // the prompt is collapsed as the cut can keep, so a long pasted document is not copied in full.
                var text = CognitiveTextPreparer.PrepareForSending(body, maxChars);
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                prompts.Add(new PendingPrompt(s, text, CognitiveTextPreparer.TextKey(text)));
            }

            return prompts;
        }

        /// <summary>
        /// The oldest creation time still scored; <see cref="DateTime.MinValue"/> when there is no window, or when the
        /// window reaches back further than the calendar does.
        /// </summary>
        private DateTime ScoringWindowStartUtc()
        {
            if (_options.MaxDaysBack <= 0)
                return DateTime.MinValue;

            var now = _clock.UtcNow;
            return _options.MaxDaysBack >= (now - DateTime.MinValue).TotalDays
                ? DateTime.MinValue
                : now.AddDays(-_options.MaxDaysBack);
        }

        /// <summary>
        /// Detected language per text hash, sending only texts not yet detected this cycle. A text whose detection
        /// failed maps to null, and one detection rejected maps to <see cref="LanguageResult.None"/>. Both are then
        /// analysed in the default language. Empty when detection is switched off.
        /// </summary>
        private async Task<Dictionary<string, LanguageResult>> DetectLanguagesAsync(List<PendingPrompt> prompts, HashSet<string> sent)
        {
            var languages = new Dictionary<string, LanguageResult>(StringComparer.Ordinal);
            if (!_options.LanguageDetectionEnabled)
                return languages;

            var toDetect = new List<PendingPrompt>();
            foreach (var prompt in prompts)
            {
                if (languages.ContainsKey(prompt.TextKey))
                    continue;

                if (_languages.TryGetValue(prompt.TextKey, out var known))
                {
                    languages[prompt.TextKey] = known;
                    continue;
                }

                languages[prompt.TextKey] = null;
                toDetect.Add(prompt);
            }

            for (int i = 0; i < toDetect.Count; i += BatchSize)
            {
                // GetRange, not Skip().Take() - Skip on a List walks every preceding element, so chunking
                // inside a loop is quadratic. Same reasoning as the sent-email scorer.
                var slice = toDetect.GetRange(i, Math.Min(BatchSize, toDetect.Count - i));
                var inputs = slice
                    .Select((p, index) => new DetectLanguageInput(BatchId(index), p.Text))
                    .ToList();
                foreach (var prompt in slice)
                    sent.Add(prompt.TextKey);

                // Counted as it is submitted, so a call that then fails is counted too.
                _cycle.EstimatedBilledRecords += BilledRecords(slice.Select(p => p.Text));
                try
                {
                    var response = await _client.ExecuteAsync(c =>
                        c.DetectLanguageBatchAsync(inputs, CognitiveRequestOptions.WithoutServiceLogs()));

                    foreach (var doc in response.Value)
                    {
                        var prompt = FromBatchId(slice, doc.Id);
                        if (prompt == null)
                            continue;

                        var result = doc.HasError
                            ? LanguageResult.None
                            : new LanguageResult(doc.PrimaryLanguage.Name, CognitiveLanguage.ForAnalysis(doc.PrimaryLanguage.Iso6391Name));
                        languages[prompt.TextKey] = result;
                        Remember(_languages, prompt.TextKey, result);
                    }
                }
                catch (Exception ex)
                {
                    LogCognitiveFailure(ex, "language detection", slice.Count);
                }
            }

            return languages;
        }

        /// <summary>
        /// Sentiment and key phrases per text and language, sending each text only to the operations that have not
        /// already analysed it this cycle. Empty when both are switched off.
        /// </summary>
        private async Task<Dictionary<string, ScoreResult>> ScoreAsync(List<PendingPrompt> prompts,
            Dictionary<string, LanguageResult> languages, HashSet<string> sent)
        {
            var scores = new Dictionary<string, ScoreResult>(StringComparer.Ordinal);
            if (!_options.ScoringEnabled)
                return scores;

            var forSentiment = new List<ScoringDocument>();
            var forKeyPhrases = new List<ScoringDocument>();
            foreach (var prompt in prompts)
            {
                // The language is part of the key, so a result is only reused for a text analysed in the same language.
                var language = LanguageFor(prompt.TextKey, languages);
                var key = ScoreKey(prompt.TextKey, language);
                if (scores.ContainsKey(key))
                    continue;

                if (!_scores.TryGetValue(key, out var score))
                    score = new ScoreResult();
                scores[key] = score;

                var document = new ScoringDocument(prompt.TextKey, prompt.Text, language, score);
                if (_options.SentimentEnabled && !score.SentimentDone)
                    forSentiment.Add(document);
                if (_options.KeyPhrasesEnabled && !score.KeyPhrasesDone)
                    forKeyPhrases.Add(document);
            }

            await AnalyseAsync<AnalyzeSentimentResult>(forSentiment, "sentiment analysis", sent,
                async inputs => (await _client.ExecuteAsync(c =>
                    c.AnalyzeSentimentBatchAsync(inputs, CognitiveRequestOptions.SentimentWithoutServiceLogs()))).Value,
                (document, result) =>
                {
                    document.Score.SentimentDone = true;

                    // Store the positive-confidence score rather than the categorical label, matching what
                    // the sent-email import records so the two are directly comparable in reports.
                    if (result != null)
                        document.Score.Sentiment = result.DocumentSentiment.ConfidenceScores.Positive;
                });

            await AnalyseAsync<ExtractKeyPhrasesResult>(forKeyPhrases, "key phrase extraction", sent,
                async inputs => (await _client.ExecuteAsync(c =>
                    c.ExtractKeyPhrasesBatchAsync(inputs, CognitiveRequestOptions.WithoutServiceLogs()))).Value,
                (document, result) =>
                {
                    document.Score.KeyPhrasesDone = true;
                    if (result != null)
                        document.Score.KeyPhrases = NormaliseKeyPhrases(result.KeyPhrases, document.Text);
                });

            foreach (var pair in scores)
                Remember(_scores, pair.Key, pair.Value);

            return scores;
        }

        /// <summary>
        /// Sends <paramref name="documents"/> to one operation, ten at a time, each with its language. A document the
        /// service rejects is recorded as done, so it is not sent again this cycle: a retry is billed and gets the same
        /// answer. A call that fails leaves its documents to be tried again if the same text comes up later.
        /// </summary>
        private async Task AnalyseAsync<TResult>(List<ScoringDocument> documents, string operation, HashSet<string> sent,
            Func<List<TextDocumentInput>, Task<IEnumerable<TResult>>> call, Action<ScoringDocument, TResult> record)
            where TResult : TextAnalyticsResult
        {
            for (int i = 0; i < documents.Count; i += BatchSize)
            {
                var slice = documents.GetRange(i, Math.Min(BatchSize, documents.Count - i));
                var inputs = slice
                    .Select((d, index) => new TextDocumentInput(BatchId(index), d.Text) { Language = d.Language })
                    .ToList();
                foreach (var document in slice)
                    sent.Add(document.TextKey);

                // Counted as it is submitted, so a call that then fails is counted too.
                _cycle.EstimatedBilledRecords += BilledRecords(slice.Select(d => d.Text));
                try
                {
                    var results = await call(inputs);

                    foreach (var result in results)
                    {
                        var document = FromBatchId(slice, result.Id);
                        if (document == null)
                            continue;

                        if (!result.HasError)
                        {
                            record(document, result);
                            continue;
                        }

                        // Expected when an operation does not support the language. Counted once per text, and never
                        // logged: the error carries only a code, but there is nothing an admin could do per prompt.
                        if (result.Error.ErrorCode == TextAnalyticsErrorCode.UnsupportedLanguageCode && !document.Score.Unsupported)
                        {
                            document.Score.Unsupported = true;
                            _cycle.UnsupportedLanguage++;
                        }
                        record(document, null);
                    }
                }
                catch (Exception ex)
                {
                    LogCognitiveFailure(ex, operation, slice.Count);
                }
            }
        }

        private string LanguageFor(string textKey, Dictionary<string, LanguageResult> languages) =>
            languages.TryGetValue(textKey, out var detected) && detected?.AnalysisLanguage != null
                ? detected.AnalysisLanguage
                : _options.EffectiveDefaultLanguage;

        private static string ScoreKey(string textKey, string language) => textKey + "|" + language.ToLowerInvariant();

        private static string BatchId(int index) => index.ToString(CultureInfo.InvariantCulture);

        private static T FromBatchId<T>(List<T> slice, string id) where T : class =>
            int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < slice.Count
                ? slice[index]
                : null;

        private static long BilledRecords(IEnumerable<string> texts) =>
            texts.Sum(t => (long)CognitiveTextPreparer.BilledRecords(t.Length));

        private static void Remember<T>(Dictionary<string, T> cache, string key, T value)
        {
            if (cache.Count < MaxRememberedTextsPerCycle || cache.ContainsKey(key))
                cache[key] = value;
        }

        /// <summary>
        /// Trims and de-duplicates phrases, omits near-verbatim copies of the submitted prompt, and keeps only
        /// the highest-ranked results that fit the <c>keywords</c> lookup.
        /// </summary>
        internal static List<string> NormaliseKeyPhrases(IEnumerable<string> phrases, string analysedText)
        {
            var result = new List<string>();
            if (phrases == null)
                return result;

            var prompt = CognitiveTextPreparer.NormaliseForDedupe(analysedText);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in phrases)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var phrase = raw.Trim();
                if (phrase.Length > MaxKeyPhraseLength)
                    continue;

                if (!seen.Add(phrase))
                    continue;

                var match = CognitiveTextPreparer.NormaliseForDedupe(phrase);
                // Compare with the text actually sent: a short crop of a long prompt can also be echoed in full.
                if (5 * match.Length >= 4 * prompt.Length && prompt.Contains(match))
                    continue;

                result.Add(phrase);
                if (result.Count >= MaxKeyPhrasesPerPrompt)
                    break;
            }

            return result;
        }

        private void LogCognitiveFailure(Exception ex, string operation, int docCount)
        {
            // Warning, not Error: cognitive enrichment is optional and the import continues without it.
            //
            // Never the exception's message, and never the exception itself. A RequestFailedException's message
            // carries the service's response content, and an arbitrary exception's message routinely quotes the
            // offending value, which here is the user's literal Copilot prompt. Either would write prompt text into
            // Application Insights in clear - the one thing this feature must never do - so a failure is reduced to
            // its status and error code, or to its type name.
            _logger.LogWarning($"Copilot interaction {operation} failed for {docCount} prompt(s) " +
                $"({CognitiveFailure.Describe(ex)}). Continuing without scores for this batch. " +
                "The exception message is withheld because it can contain prompt text.");
        }

        /// <summary>A prompt to send: its statistics, its text as it will be sent, and that text's hash.</summary>
        private sealed class PendingPrompt
        {
            public PendingPrompt(InteractionStats stats, string text, string textKey)
            {
                Stats = stats;
                Text = text;
                TextKey = textKey;
            }

            public InteractionStats Stats { get; }
            public string Text { get; }
            public string TextKey { get; }
        }

        /// <summary>What detection said: the language's name, stored on the prompt, and the code to analyse it in.</summary>
        private sealed class LanguageResult
        {
            /// <summary>Detection rejected the document.</summary>
            public static readonly LanguageResult None = new LanguageResult(null, null);

            public LanguageResult(string name, string analysisLanguage)
            {
                Name = name;
                AnalysisLanguage = analysisLanguage;
            }

            public string Name { get; }

            /// <summary>Null when detection gave no usable language, so the default is used.</summary>
            public string AnalysisLanguage { get; }
        }

        /// <summary>One text's sentiment and key phrases. "Done" means the service answered, with a result or a rejection.</summary>
        private sealed class ScoreResult
        {
            public bool SentimentDone { get; set; }
            public double? Sentiment { get; set; }
            public bool KeyPhrasesDone { get; set; }
            public List<string> KeyPhrases { get; set; }
            public bool Unsupported { get; set; }
        }

        private sealed class ScoringDocument
        {
            public ScoringDocument(string textKey, string text, string language, ScoreResult score)
            {
                TextKey = textKey;
                Text = text;
                Language = language;
                Score = score;
            }

            public string TextKey { get; }
            public string Text { get; }
            public string Language { get; }
            public ScoreResult Score { get; }
        }
    }

    /// <summary>
    /// Builds the enricher from <see cref="AppConfig"/>: the Azure AI Language one when cognitive services
    /// are configured and at least one analysis is switched on, otherwise the no-op.
    /// </summary>
    public static class InteractionCognitiveEnricherFactory
    {
        public static IInteractionCognitiveEnricher Create(AppConfig settings, ILogger logger, IClock clock = null)
        {
            if (settings == null)
                return NullInteractionCognitiveEnricher.Instance;

            // Checked before the cognitive configuration: with every analysis off nothing is sent, so none is needed.
            var options = InteractionCognitiveOptions.FromConfig(settings);
            if (!options.AnyOperationEnabled)
            {
                if (settings.IsValidCognitiveConfig)
                {
                    logger?.LogInformation(
                        "Copilot interaction sentiment, key phrases and language detection are all switched off " +
                        "(CopilotInteractionSentimentEnabled, CopilotInteractionKeyPhrasesEnabled, " +
                        "CopilotInteractionLanguageDetectionEnabled), so no prompt is sent to Azure AI Language. " +
                        "Interaction statistics still import.");
                }
                return NullInteractionCognitiveEnricher.Instance;
            }

            if (!settings.IsValidCognitiveConfig)
                return NullInteractionCognitiveEnricher.Instance;

            // One client per importer run: it caches the inner TextAnalyticsClient and falls back to RBAC by
            // itself if the resource has key auth disabled.
            var client = settings.CreateCognitiveServicesClient(logger);
            if (client == null)
                return NullInteractionCognitiveEnricher.Instance;

            return new AzureLanguageInteractionCognitiveEnricher(client, logger, options, clock);
        }
    }
}
