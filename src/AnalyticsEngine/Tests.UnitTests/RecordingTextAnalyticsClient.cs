using Azure;
using Azure.AI.TextAnalytics;
using Azure.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    /// <summary>
    /// Fake Azure AI Language client that records every document sent to it (operation, batch id, language and text)
    /// and answers by rules the test sets. It overrides the SDK's own virtual methods, so the code under test builds its
    /// requests exactly as it would for the real service.
    /// </summary>
    internal sealed class RecordingTextAnalyticsClient : TextAnalyticsClient
    {
        internal const string Detect = "detect";
        internal const string Sentiment = "sentiment";
        internal const string KeyPhrases = "keyphrases";

        private readonly object _gate = new object();
        private readonly List<SentDocument> _sent = new List<SentDocument>();
        private readonly List<string> _calls = new List<string>();

        /// <summary>Name and ISO 639-1 code that detection returns for a text; null rejects the document. Default English.</summary>
        public Func<string, Tuple<string, string>> Detection { get; set; } = text => Tuple.Create("English", "en");

        /// <summary>Languages that sentiment analysis and key phrase extraction reject with <c>UnsupportedLanguageCode</c>.</summary>
        public HashSet<string> UnsupportedLanguages { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Languages rejected only by key phrase extraction.</summary>
        public HashSet<string> UnsupportedKeyPhraseLanguages { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Detection calls still to fail with <see cref="DetectionFailure"/>. A failing call's documents are recorded first.</summary>
        public int DetectionFailuresLeft { get; set; }

        /// <summary>What a failing detection call throws. Default HTTP 503.</summary>
        public Func<Exception> DetectionFailure { get; set; } = () => new RequestFailedException(503, "Service unavailable (synthetic).");

        /// <summary>What every key phrase call throws, when set. A failing call's documents are recorded first.</summary>
        public Func<Exception> KeyPhraseFailure { get; set; }

        public Func<string, IEnumerable<string>> PhrasesForText { get; set; } = _ => new[] { "contoso forecast" };

        /// <summary>What every sentiment call throws, when set. A failing call's documents are recorded first.</summary>
        public Func<Exception> SentimentFailure { get; set; }

        public IReadOnlyList<SentDocument> Sent(string operation)
        {
            lock (_gate) return _sent.Where(d => d.Operation == operation).ToList();
        }

        public int Calls(string operation)
        {
            lock (_gate) return _calls.Count(c => c == operation);
        }

        public int TotalCalls
        {
            get { lock (_gate) return _calls.Count; }
        }

        public override Task<Response<DetectLanguageResultCollection>> DetectLanguageBatchAsync(
            IEnumerable<DetectLanguageInput> documents, TextAnalyticsRequestOptions options = null, CancellationToken cancellationToken = default)
        {
            var inputs = documents.ToList();
            Record(Detect, inputs.Select(d => new SentDocument(Detect, d.Id, null, d.Text, options?.DisableServiceLogs)));
            lock (_gate)
            {
                if (DetectionFailuresLeft > 0)
                {
                    DetectionFailuresLeft--;
                    return Task.FromException<Response<DetectLanguageResultCollection>>(DetectionFailure());
                }
            }

            var results = inputs.Select(d =>
            {
                var language = Detection(d.Text);
                return language == null
                    ? TextAnalyticsModelFactory.DetectLanguageResult(d.Id, Error("InvalidDocument"))
                    : TextAnalyticsModelFactory.DetectLanguageResult(d.Id, Statistics(d.Text),
                        TextAnalyticsModelFactory.DetectedLanguage(language.Item1, language.Item2, 1.0, new List<TextAnalyticsWarning>()));
            }).ToList();
            return Ok(TextAnalyticsModelFactory.DetectLanguageResultCollection(results, Batch(results.Count), "test"));
        }

        public override Task<Response<AnalyzeSentimentResultCollection>> AnalyzeSentimentBatchAsync(
            IEnumerable<TextDocumentInput> documents, AnalyzeSentimentOptions options = null, CancellationToken cancellationToken = default) =>
            AnalyzeSentiment(documents, options?.DisableServiceLogs);

        public override Task<Response<AnalyzeSentimentResultCollection>> AnalyzeSentimentBatchAsync(
            IEnumerable<TextDocumentInput> documents, TextAnalyticsRequestOptions options, CancellationToken cancellationToken = default) =>
            AnalyzeSentiment(documents, options?.DisableServiceLogs);

        public override Task<Response<ExtractKeyPhrasesResultCollection>> ExtractKeyPhrasesBatchAsync(
            IEnumerable<TextDocumentInput> documents, TextAnalyticsRequestOptions options = null, CancellationToken cancellationToken = default)
        {
            var inputs = documents.ToList();
            Record(KeyPhrases, inputs.Select(d => new SentDocument(KeyPhrases, d.Id, d.Language, d.Text, options?.DisableServiceLogs)));
            var failure = KeyPhraseFailure?.Invoke();
            if (failure != null)
                return Task.FromException<Response<ExtractKeyPhrasesResultCollection>>(failure);

            var results = inputs.Select(d => IsUnsupported(d) || UnsupportedKeyPhraseLanguages.Contains(d.Language ?? string.Empty)
                ? TextAnalyticsModelFactory.ExtractKeyPhrasesResult(d.Id, Error("UnsupportedLanguageCode"))
                : TextAnalyticsModelFactory.ExtractKeyPhrasesResult(d.Id, Statistics(d.Text),
                    TextAnalyticsModelFactory.KeyPhraseCollection(PhrasesForText(d.Text).ToList(), new List<TextAnalyticsWarning>()))).ToList();
            return Ok(TextAnalyticsModelFactory.ExtractKeyPhrasesResultCollection(results, Batch(results.Count), "test"));
        }

        /// <summary>Exercises the SDK overload that sends bare texts with one language for the batch.</summary>
        public override Task<Response<ExtractKeyPhrasesResultCollection>> ExtractKeyPhrasesBatchAsync(
            IEnumerable<string> documents, string language = null, TextAnalyticsRequestOptions options = null, CancellationToken cancellationToken = default) =>
            ExtractKeyPhrasesBatchAsync(documents.Select((text, i) => new TextDocumentInput(i.ToString(), text) { Language = language }), options, cancellationToken);

        private Task<Response<AnalyzeSentimentResultCollection>> AnalyzeSentiment(IEnumerable<TextDocumentInput> documents, bool? disableServiceLogs)
        {
            var inputs = documents.ToList();
            Record(Sentiment, inputs.Select(d => new SentDocument(Sentiment, d.Id, d.Language, d.Text, disableServiceLogs)));
            var failure = SentimentFailure?.Invoke();
            if (failure != null)
                return Task.FromException<Response<AnalyzeSentimentResultCollection>>(failure);

            var results = inputs.Select(d => IsUnsupported(d)
                ? TextAnalyticsModelFactory.AnalyzeSentimentResult(d.Id, Error("UnsupportedLanguageCode"))
                : TextAnalyticsModelFactory.AnalyzeSentimentResult(d.Id, Statistics(d.Text),
                    TextAnalyticsModelFactory.DocumentSentiment(TextSentiment.Positive, 0.7, 0.2, 0.1,
                        new List<SentenceSentiment>(), new List<TextAnalyticsWarning>()))).ToList();
            return Ok(TextAnalyticsModelFactory.AnalyzeSentimentResultCollection(results, Batch(results.Count), "test"));
        }

        private bool IsUnsupported(TextDocumentInput document) => UnsupportedLanguages.Contains(document.Language ?? string.Empty);

        private void Record(string operation, IEnumerable<SentDocument> documents)
        {
            lock (_gate)
            {
                _calls.Add(operation);
                _sent.AddRange(documents);
            }
        }

        private static Task<Response<T>> Ok<T>(T value) => Task.FromResult(Response.FromValue(value, new StubResponse()));

        private static TextAnalyticsError Error(string code) => TextAnalyticsModelFactory.TextAnalyticsError(code, "Rejected by the service.", null);

        private static TextDocumentStatistics Statistics(string text) => TextAnalyticsModelFactory.TextDocumentStatistics(text.Length, 1);

        private static TextDocumentBatchStatistics Batch(int count) => TextAnalyticsModelFactory.TextDocumentBatchStatistics(count, count, 0, count);

        /// <summary>One document as the service received it.</summary>
        internal sealed class SentDocument
        {
            public SentDocument(string operation, string id, string language, string text, bool? disableServiceLogs)
            {
                Operation = operation;
                Id = id;
                Language = language;
                Text = text;
                DisableServiceLogs = disableServiceLogs;
            }

            public string Operation { get; }
            public string Id { get; }

            /// <summary><c>TextDocumentInput.Language</c>; null means the client's default. Always null for detection.</summary>
            public string Language { get; }

            public string Text { get; }

            /// <summary>The request's <c>DisableServiceLogs</c>; null when the call passed no options.</summary>
            public bool? DisableServiceLogs { get; }
        }

        private sealed class StubResponse : Response
        {
            public override int Status => 200;
            public override string ReasonPhrase => "OK";
            public override Stream ContentStream { get; set; }
            public override string ClientRequestId { get; set; } = "test";
            public override void Dispose() { }
            protected override bool ContainsHeader(string name) => false;
            protected override IEnumerable<HttpHeader> EnumerateHeaders() => Enumerable.Empty<HttpHeader>();
            protected override bool TryGetHeader(string name, out string value) { value = null; return false; }
            protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values) { values = null; return false; }
        }
    }
}
