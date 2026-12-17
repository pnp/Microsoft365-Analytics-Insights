using Azure;
using Common.Entities;
using Common.Entities.Config;
using Common.Entities.Entities.Copilot;
using Common.Entities.UserScope;
using DataUtils;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory;

namespace Tests.UnitTests
{
    /// <summary>
    /// What Copilot prompt enrichment sends to Azure AI Language, and so what it costs: the language each prompt is
    /// analysed in, the three analysis switches, the cut, the scoring window, trivial prompts, de-duplication, the
    /// per-cycle budget and who is in scope (#947-#952, milestone 26).
    /// </summary>
    public partial class CopilotInteractionHistoryTests
    {
        private static readonly DateTime CognitiveNow = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);

        private const string Detect = RecordingTextAnalyticsClient.Detect;
        private const string Sentiment = RecordingTextAnalyticsClient.Sentiment;
        private const string KeyPhrases = RecordingTextAnalyticsClient.KeyPhrases;

        #region Language (#947) and the analysis switches (milestone 26)

        [DataTestMethod]
        [DataRow("Spanish", "es", "es")]
        [DataRow("Chinese_Simplified", "zh_chs", "zh-hans")]
        [DataRow("English", "en", "en")]
        public async Task Enricher_AnalysesEachPromptInItsDetectedLanguage(string name, string detected, string analysedIn)
        {
            var service = new RecordingTextAnalyticsClient { Detection = text => Tuple.Create(name, detected) };
            var enricher = NewCognitiveEnricher(service);
            var prompt = CognitivePrompt();

            Assert.AreEqual(1, await enricher.EnrichAsync(new[] { prompt }, new[] { "Resume el informe de ventas de Contoso" }));

            // Without a language the service assumes English, and scores a Spanish prompt with the English model.
            Assert.AreEqual(analysedIn, service.Sent(Sentiment).Single().Language, "Sentiment is analysed in the detected language.");
            Assert.AreEqual(analysedIn, service.Sent(KeyPhrases).Single().Language, "Key phrases are extracted in the detected language.");
            Assert.AreEqual(name, prompt.LanguageName);
            Assert.AreEqual((double?)0.7, prompt.SentimentScore);
            CollectionAssert.AreEqual(new[] { "contoso forecast" }, prompt.KeyPhrases);
        }

        [DataTestMethod]
        [DataRow("Contoso\nrenewal\tplan", " CONTOSO  RENEWAL PLAN ", 1000)]
        [DataRow("FY26 Contoso renewal plan", "Contoso renewal plan", 1000)]
        [DataRow("Contoso renewal plan and next year's forecast", "Contoso renewal plan", 20)]
        [DataRow("R\u00E9sum\u00E9 de Contoso", "Re\u0301sume\u0301 DE CONTOSO", 1000)]
        public async Task Enricher_WithholdsNearVerbatimPhrasesBeforeReusingTheScore(string body, string echo, int maxChars)
        {
            const string topic = "Contoso";
            var service = new RecordingTextAnalyticsClient { PhrasesForText = _ => new[] { echo, topic } };
            var enricher = NewCognitiveEnricher(service, new InteractionCognitiveOptions { MaxChars = maxChars });
            var first = CognitivePrompt();
            var repeated = CognitivePrompt();

            await enricher.EnrichAsync(new[] { first }, new[] { body });
            await enricher.EnrichAsync(new[] { repeated }, new[] { body });

            CollectionAssert.AreEqual(new[] { topic }, first.KeyPhrases);
            CollectionAssert.AreEqual(new[] { topic }, repeated.KeyPhrases);
            Assert.AreEqual(1, service.Calls(KeyPhrases));
            Assert.AreEqual((double?)0.7, first.SentimentScore);
        }

        [TestMethod]
        public async Task Enricher_WithDetectionOff_AnalysesInTheDefaultLanguage_WithoutCallingDetection()
        {
            var service = new RecordingTextAnalyticsClient();
            var enricher = NewCognitiveEnricher(service, new InteractionCognitiveOptions { LanguageDetectionEnabled = false, DefaultLanguage = "fr" });
            var prompt = CognitivePrompt();

            Assert.AreEqual(1, await enricher.EnrichAsync(new[] { prompt }, new[] { "R\u00E9sume le rapport de Contoso" }));

            Assert.AreEqual(0, service.Calls(Detect));
            Assert.AreEqual("fr", service.Sent(Sentiment).Single().Language);
            Assert.AreEqual("fr", service.Sent(KeyPhrases).Single().Language);
            Assert.IsNull(prompt.LanguageName, "Nothing was detected, so no language is recorded.");
        }

        [TestMethod]
        public async Task Enricher_WithNoUsableDetection_AnalysesInTheDefaultLanguage()
        {
            var answers = new Dictionary<string, Func<string, Tuple<string, string>>>
            {
                { "unknown", text => Tuple.Create("(Unknown)", "(Unknown)") },
                { "no code", text => Tuple.Create("Unknown", string.Empty) },
                { "rejected", text => null },
            };

            foreach (var answer in answers)
            {
                var service = new RecordingTextAnalyticsClient { Detection = answer.Value };
                var enricher = NewCognitiveEnricher(service, new InteractionCognitiveOptions { DefaultLanguage = "de" });

                await enricher.EnrichAsync(new[] { CognitivePrompt() }, new[] { "Fasse den Bericht von Contoso zusammen" });

                Assert.AreEqual("de", service.Sent(Sentiment).Single().Language, answer.Key);
                Assert.AreEqual("de", service.Sent(KeyPhrases).Single().Language, answer.Key);
            }
        }

        [TestMethod]
        public async Task Enricher_WhenDetectionFails_UsesTheDefault_WithholdsTheMessage_AndDetectsTheTextNextTime()
        {
            const string text = "Resume el informe trimestral de Contoso";
            var service = new RecordingTextAnalyticsClient
            {
                Detection = t => Tuple.Create("Spanish", "es"),
                DetectionFailuresLeft = 1,
                DetectionFailure = () => new InvalidOperationException("Could not read '" + text + "'"),
            };
            var logger = new CapturingLogger();
            var enricher = NewCognitiveEnricher(service, new InteractionCognitiveOptions { DefaultLanguage = "de" }, logger);

            var first = CognitivePrompt();
            await enricher.EnrichAsync(new[] { first }, new[] { text });

            StringAssert.Contains(logger.Single(LogLevel.Warning), "withheld");
            Assert.IsFalse(logger.Lines.Any(l => l.Message.Contains(text)), "An exception message can quote the prompt, so it is never logged.");
            Assert.AreEqual("de", service.Sent(Sentiment).Single().Language, "Detection failed, so the prompt is analysed in the default language.");
            Assert.IsNull(first.LanguageName);

            var second = CognitivePrompt();
            await enricher.EnrichAsync(new[] { second }, new[] { text });

            Assert.AreEqual(2, service.Calls(Detect), "A failed detection is not remembered, so the text is detected when it comes up again.");
            CollectionAssert.AreEqual(new[] { "de", "es" }, service.Sent(Sentiment).Select(d => d.Language).ToList());
            Assert.AreEqual("Spanish", second.LanguageName);
        }

        [TestMethod]
        public async Task Enricher_LeavesAPromptInAnUnsupportedLanguageUnscored_CountsIt_AndNeverSendsItAgain()
        {
            const string text = "Contosan words about the quarterly forecast";
            var service = new RecordingTextAnalyticsClient { Detection = t => Tuple.Create("Contosan", "qaa") };
            service.UnsupportedLanguages.Add("qaa");
            var logger = new CapturingLogger();
            var enricher = NewCognitiveEnricher(service, logger: logger);
            var prompt = CognitivePrompt();

            Assert.AreEqual(1, await enricher.EnrichAsync(new[] { prompt }, new[] { text }));

            Assert.AreEqual(1, service.Calls(Sentiment));
            Assert.AreEqual(1, service.Calls(KeyPhrases));
            Assert.AreEqual(1, enricher.Cycle.UnsupportedLanguage, "Counted once per prompt, not once per analysis.");
            Assert.IsNull(prompt.SentimentScore);
            Assert.AreEqual(0, prompt.KeyPhrases.Count);
            Assert.AreEqual("Contosan", prompt.LanguageName, "The detected language is still recorded.");
            Assert.IsFalse(logger.Lines.Any(l => l.Level >= LogLevel.Warning),
                "Expected, so neither a warning nor an error: " + string.Join(" | ", logger.Lines.Select(l => l.Message)));

            var again = CognitivePrompt();
            Assert.AreEqual(0, await enricher.EnrichAsync(new[] { again }, new[] { text }), "A retry is billed and gets the same answer.");
            Assert.AreEqual(3, service.TotalCalls);
            Assert.AreEqual(1, enricher.Cycle.Deduplicated);
            Assert.AreEqual(1, enricher.Cycle.UnsupportedLanguage);
        }

        [DataTestMethod]
        [DataRow(true, true, true)]
        [DataRow(true, false, false)]
        [DataRow(false, true, false)]
        [DataRow(false, false, true)]
        [DataRow(true, true, false)]
        [DataRow(true, false, true)]
        [DataRow(false, true, true)]
        [DataRow(false, false, false)]
        public async Task Enricher_CallsOnlyTheAnalysesSwitchedOn(bool sentiment, bool keyPhrases, bool detection)
        {
            var service = new RecordingTextAnalyticsClient { Detection = text => Tuple.Create("Spanish", "es") };
            var enricher = NewCognitiveEnricher(service, new InteractionCognitiveOptions
            {
                SentimentEnabled = sentiment,
                KeyPhrasesEnabled = keyPhrases,
                LanguageDetectionEnabled = detection,
            });
            var prompt = CognitivePrompt();
            var any = sentiment || keyPhrases || detection;

            Assert.AreEqual(any, enricher.IsEnabled);
            Assert.AreEqual(any ? 1 : 0, await enricher.EnrichAsync(new[] { prompt }, new[] { "Resume el informe de ventas de Contoso" }));

            Assert.AreEqual(sentiment ? 1 : 0, service.Calls(Sentiment), "Sentiment calls");
            Assert.AreEqual(keyPhrases ? 1 : 0, service.Calls(KeyPhrases), "Key phrase calls");
            Assert.AreEqual(detection ? 1 : 0, service.Calls(Detect), "Detection calls");
            Assert.AreEqual(sentiment ? (double?)0.7 : null, prompt.SentimentScore);
            Assert.AreEqual(keyPhrases ? 1 : 0, prompt.KeyPhrases.Count);
            Assert.AreEqual(detection ? "Spanish" : null, prompt.LanguageName);
            foreach (var document in service.Sent(Sentiment).Concat(service.Sent(KeyPhrases)))
                Assert.AreEqual(detection ? "es" : "en", document.Language);
        }

        [TestMethod]
        public void Factory_WithEveryAnalysisOff_NeedsNoCognitiveConfiguration_AndCallsNothing()
        {
            var unconfigured = new AppConfig
            {
                CognitiveEndpoint = null,
                CopilotInteractionSentimentEnabled = false,
                CopilotInteractionKeyPhrasesEnabled = false,
                CopilotInteractionLanguageDetectionEnabled = false,
            };
            var quiet = new CapturingLogger();
            Assert.IsFalse(InteractionCognitiveEnricherFactory.Create(unconfigured, quiet).IsEnabled);
            Assert.AreEqual(0, quiet.Lines.Count, "With no Azure AI Language resource either, there is nothing to explain.");

            var configured = new AppConfig
            {
                CognitiveEndpoint = "https://contoso.cognitiveservices.azure.com/",
                CognitiveKey = new string('0', 32),
                CopilotInteractionSentimentEnabled = false,
                CopilotInteractionKeyPhrasesEnabled = false,
                CopilotInteractionLanguageDetectionEnabled = false,
            };
            var logger = new CapturingLogger();
            Assert.IsFalse(InteractionCognitiveEnricherFactory.Create(configured, logger).IsEnabled, "A configured resource is not called.");
            StringAssert.Contains(logger.Single(LogLevel.Information), "CopilotInteractionSentimentEnabled",
                "An admin with a resource configured is told why it is not used.");

            configured.CopilotInteractionLanguageDetectionEnabled = true;
            Assert.IsTrue(InteractionCognitiveEnricherFactory.Create(configured, new CapturingLogger()).IsEnabled, "One analysis is enough.");
        }

        [TestMethod]
        public async Task Enricher_AsksTheServiceNotToKeepThePromptText()
        {
            var service = new RecordingTextAnalyticsClient();
            var enricher = NewCognitiveEnricher(service);

            await enricher.EnrichAsync(new[] { CognitivePrompt() }, new[] { "Summarise the Contoso forecast" });

            // Unless asked not to, the service keeps each request's text for 48 hours for troubleshooting.
            foreach (var operation in new[] { Detect, Sentiment, KeyPhrases })
                Assert.AreEqual(true, service.Sent(operation).Single().DisableServiceLogs, operation);
        }

        [TestMethod]
        public async Task Enricher_WhenTheServiceFails_LogsItsStatusAndCode_NotItsMessage()
        {
            const string sentinel = "Contoso sentinel prompt text";
            var service = new RecordingTextAnalyticsClient
            {
                DetectionFailuresLeft = 1,
                DetectionFailure = () => new RequestFailedException(503, "The service answered: " + sentinel),
            };
            var logger = new CapturingLogger();
            var enricher = NewCognitiveEnricher(service, logger: logger);

            await enricher.EnrichAsync(new[] { CognitivePrompt() }, new[] { "Summarise the Contoso forecast" });

            var warning = logger.Single(LogLevel.Warning);
            StringAssert.Contains(warning, "HTTP 503");
            StringAssert.Contains(warning, "code 'unknown'");
            Assert.IsFalse(logger.Lines.Any(l => l.Message.Contains(sentinel)),
                "A RequestFailedException's message carries the service's response, so it is never logged: " + warning);
        }

        #endregion

        #region What is sent (#948, #950, #951)

        [TestMethod]
        public async Task Enricher_SendsALongPromptCutToMaxChars_OnAWordBoundary()
        {
            var longPrompt = string.Concat(Enumerable.Repeat("forecast ", 334)).Substring(0, 3000);
            var service = new RecordingTextAnalyticsClient();
            var enricher = NewCognitiveEnricher(service);

            await enricher.EnrichAsync(new[] { CognitivePrompt() }, new[] { longPrompt });

            foreach (var operation in new[] { Detect, Sentiment, KeyPhrases })
            {
                var sent = service.Sent(operation).Single().Text;
                Assert.IsTrue(sent.Length <= 1000, $"{operation}: {sent.Length} characters sent.");
                StringAssert.StartsWith(longPrompt, sent, operation);
                StringAssert.EndsWith(sent, "forecast", operation + ": cut between words, not inside one.");
            }
            Assert.AreEqual(3, enricher.Cycle.EstimatedBilledRecords, "One text record per analysis, not three.");
        }

        [TestMethod]
        public void Cut_NeverSplitsASurrogatePair_AndKeepsAHardCutInAnUnbrokenRun()
        {
            Assert.AreEqual(new string('a', 999), CognitiveTextPreparer.Cut(new string('a', 999) + "\uD83D\uDE00" + "bbb", 1000),
                "Half an emoji is not valid text, so both halves are left out.");
            Assert.AreEqual(new string('x', 1000), CognitiveTextPreparer.Cut(new string('x', 3000), 1000),
                "With no space to cut at (a pasted URL), the hard cut keeps the text rather than losing most of it.");
            Assert.AreEqual("Summarise the Contoso forecast", CognitiveTextPreparer.Cut("Summarise the Contoso forecast", 1000));
        }

        [TestMethod]
        public async Task Enricher_CollapsesWhitespaceBeforeTheCut_SoSpacingAloneIsNotSentTwice()
        {
            const string words = "Summarise the Contoso forecast for the northern region and then the southern region";
            var spaced = words.Replace(" ", "      ");
            var service = new RecordingTextAnalyticsClient();
            var enricher = NewCognitiveEnricher(service, new InteractionCognitiveOptions { MaxChars = 50 });

            Assert.AreEqual(1, await enricher.EnrichAsync(new[] { CognitivePrompt(), CognitivePrompt() }, new[] { words, spaced }),
                "Cut first, the runs of spaces would move the cut, and the two would send different texts.");

            Assert.AreEqual(1, enricher.Cycle.Deduplicated);
            Assert.AreEqual("Summarise the Contoso forecast for the northern", service.Sent(Sentiment).Single().Text);
        }

        [TestMethod]
        public void CollapseWhitespace_KeepsALineBreak_AndTrimsBothEnds()
        {
            Assert.AreEqual("Summarise the forecast\nthen the memo",
                CognitiveTextPreparer.CollapseWhitespace("  Summarise \t the   forecast \r\n\r\n then  the memo \n"));
        }

        /// <summary>
        /// Collapsing only as far as the cut needs must not change what is sent: compared with collapsing the whole
        /// prompt and then cutting it, over generated prompts whose collapsed length sits either side of the cap.
        /// </summary>
        [TestMethod]
        public void PrepareForSending_SendsWhatCollapsingTheWholePromptThenCuttingWould()
        {
            var random = new Random(948);
            foreach (var maxChars in new[] { 1, 2, 10, 1000 })
            {
                for (var i = 0; i < 1000; i++)
                {
                    // Collapsed lengths from maxChars - 3 to maxChars + 3, and every eighth prompt a long one.
                    var target = i % 8 == 7 ? maxChars * 4 + random.Next(100) : Math.Max(0, maxChars - 3 + i % 8);
                    var prompt = GeneratePrompt(random, target);
                    Assert.AreEqual(target, CognitiveTextPreparer.CollapseWhitespace(prompt).Length, "The generator missed its target.");

                    Assert.AreEqual(CognitiveTextPreparer.Cut(CognitiveTextPreparer.CollapseWhitespace(prompt), maxChars),
                        CognitiveTextPreparer.PrepareForSending(prompt, maxChars), $"maxChars {maxChars}, prompt {i}");
                }
            }
        }

        [TestMethod]
        public void PrepareForSending_ALongPastedDocument_IsSentAtMostMaxChars()
        {
            var document = string.Concat(Enumerable.Repeat("Contoso  forecast,\r\n\tnorthern \u00A0region ", 3000));
            Assert.IsTrue(document.Length >= 100_000);

            foreach (var maxChars in new[] { 1, 1000, 5000 })
            {
                var sent = CognitiveTextPreparer.PrepareForSending(document, maxChars);

                Assert.IsTrue(sent.Length <= maxChars, $"{sent.Length} characters sent for a cap of {maxChars}.");
                Assert.AreEqual(CognitiveTextPreparer.Cut(CognitiveTextPreparer.CollapseWhitespace(document), maxChars), sent);
            }
        }

        /// <summary>
        /// A synthetic prompt whose collapsed length is exactly <paramref name="collapsedLength"/>: words of ASCII, CJK
        /// and surrogate pairs, separated by runs of assorted whitespace (each collapses to one character) or joined
        /// directly, with optional runs at either end (which collapse to nothing).
        /// </summary>
        private static string GeneratePrompt(Random random, int collapsedLength)
        {
            var words = new[] { "Contoso", "forecast", "Q3", "a", "I", "7", "?", "\u6E2C\u8A66", "\u65E5\u672C\u8A9E\u306E", "\u6E2C",
                "\uD83D\uDE00", "x\uD83D\uDC4Dy" };
            var spaces = new[] { " ", "\t", "\r\n", "\n", "\u00A0", "\u2003", "\u3000", "\u2028", "\u0085" };
            string Run() => string.Concat(Enumerable.Range(0, 1 + random.Next(4)).Select(_ => spaces[random.Next(spaces.Length)]));

            var prompt = new System.Text.StringBuilder();
            if (random.Next(3) == 0)
                prompt.Append(Run());

            var length = 0;
            while (length < collapsedLength)
            {
                // A separator counts one character, and only before a word, so it needs room for a word after it.
                if (length > 0 && collapsedLength - length >= 2 && random.Next(4) != 0)
                {
                    prompt.Append(Run());
                    length++;
                }

                var room = collapsedLength - length;
                var fitting = words.Where(w => w.Length <= room).ToList();
                var word = fitting[random.Next(fitting.Count)];
                prompt.Append(word);
                length += word.Length;
            }

            if (random.Next(3) == 0)
                prompt.Append(Run());
            return prompt.ToString();
        }

        [TestMethod]
        public async Task Enricher_SkipsTrivialPrompts_UnlessTheCheckIsOff()
        {
            // Fewer than three words: "thanks", "ok", "yes please", "try again", "hi", a thumbs-up, and "thanks" in Chinese.
            var trivial = new[] { "thanks", "ok", "yes please", "try again", "hi", "\uD83D\uDC4D", "\u8C22\u8C22" };
            // Three or more: short requests that are real questions, including "summarise this" in Japanese.
            var kept = new[] { "make it shorter", "summarise this email", "What did Contoso decide?", "\u8981\u7D04\u3057\u3066" };
            var bodies = trivial.Concat(kept).ToArray();

            var service = new RecordingTextAnalyticsClient();
            var enricher = NewCognitiveEnricher(service);
            var stats = bodies.Select(b => CognitivePrompt()).ToArray();

            Assert.AreEqual(kept.Length, await enricher.EnrichAsync(stats, bodies));
            Assert.AreEqual(trivial.Length, enricher.Cycle.SkippedTrivial);
            CollectionAssert.AreEquivalent(kept, service.Sent(Sentiment).Select(d => d.Text).ToList());
            Assert.IsTrue(stats.Take(trivial.Length).All(s => s.SentimentScore == null && s.LanguageName == null));

            var unfiltered = NewCognitiveEnricher(new RecordingTextAnalyticsClient(), new InteractionCognitiveOptions { MinWords = 0 });
            Assert.AreEqual(bodies.Length, await unfiltered.EnrichAsync(bodies.Select(b => CognitivePrompt()).ToArray(), bodies));
            Assert.AreEqual(0, unfiltered.Cycle.SkippedTrivial);
        }

        [TestMethod]
        public async Task Enricher_ScoresOnlyPromptsInsideTheScoringWindow()
        {
            var bodies = new[] { "Summarise the Contoso backlog report", "Summarise the Contoso forecast report" };
            var enricher = NewCognitiveEnricher(new RecordingTextAnalyticsClient(), new InteractionCognitiveOptions { MaxDaysBack = 7 });
            var old = CognitivePrompt(CognitiveNow.AddDays(-8));
            var recent = CognitivePrompt(CognitiveNow.AddDays(-6));

            Assert.AreEqual(1, await enricher.EnrichAsync(new[] { old, recent }, bodies));
            Assert.AreEqual(1, enricher.Cycle.OutsideWindow);
            Assert.IsNull(old.SentimentScore, "Older than the window: its statistics import, but it is not scored.");
            Assert.AreEqual((double?)0.7, recent.SentimentScore);

            var everything = NewCognitiveEnricher(new RecordingTextAnalyticsClient(), new InteractionCognitiveOptions { MaxDaysBack = 0 });
            Assert.AreEqual(2, await everything.EnrichAsync(
                new[] { CognitivePrompt(CognitiveNow.AddDays(-400)), CognitivePrompt(CognitiveNow.AddDays(-6)) }, bodies), "0 scores everything.");
            Assert.AreEqual(0, everything.Cycle.OutsideWindow);
        }

        [TestMethod]
        public async Task Enricher_AScoringWindowLongerThanTheCalendar_ScoresEverything()
        {
            var enricher = NewCognitiveEnricher(new RecordingTextAnalyticsClient(), new InteractionCognitiveOptions { MaxDaysBack = int.MaxValue });

            Assert.AreEqual(1, await enricher.EnrichAsync(new[] { CognitivePrompt(new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)) },
                new[] { "Summarise the Contoso backlog report" }), "Reaches back before the year 1, so nothing is outside it.");
            Assert.AreEqual(0, enricher.Cycle.OutsideWindow);
        }

        [TestMethod]
        public async Task Enricher_CountsOnlyLettersAndDigitsAsWords_InScriptsWrittenWithoutSpaces()
        {
            // Katakana middle dots and ideographic full stops: three characters, no words.
            var punctuation = new[] { "\u30FB\u30FB\u30FB", "\u3002\u3002\u3002" };
            // "Summarise it" in Chinese: four characters, each counted as a word.
            var question = "\u603B\u7ED3\u4E00\u4E0B";
            var service = new RecordingTextAnalyticsClient();
            var enricher = NewCognitiveEnricher(service);

            Assert.AreEqual(1, await enricher.EnrichAsync(new[] { CognitivePrompt(), CognitivePrompt(), CognitivePrompt() },
                punctuation.Concat(new[] { question }).ToArray()));

            Assert.AreEqual(2, enricher.Cycle.SkippedTrivial);
            Assert.AreEqual(question, service.Sent(Sentiment).Single().Text);
        }

        [TestMethod]
        public async Task Enricher_SendsEachTextOncePerCycle_AndCopiesItsResultsToEveryPromptWithIt()
        {
            var bodies = new[]
            {
                "R\u00E9sum\u00E9 of the Contoso forecast",
                "  r\u00E9sum\u00E9   OF the contoso FORECAST ",
                "Re\u0301sume\u0301 of the Contoso forecast",
                "Draft the Contoso budget memo",
            };
            var service = new RecordingTextAnalyticsClient();
            var enricher = NewCognitiveEnricher(service);
            var stats = bodies.Select(b => CognitivePrompt()).ToArray();

            Assert.AreEqual(2, await enricher.EnrichAsync(stats, bodies), "Three spellings of one text (case, spacing, composed accents), and another text.");
            Assert.AreEqual(2, enricher.Cycle.Deduplicated);
            Assert.AreEqual(6, DocumentsSent(service), "Two texts, three analyses each.");
            foreach (var s in stats)
            {
                Assert.AreEqual((double?)0.7, s.SentimentScore);
                Assert.AreEqual("English", s.LanguageName);
                CollectionAssert.AreEqual(new[] { "contoso forecast" }, s.KeyPhrases);
            }

            var later = CognitivePrompt();
            Assert.AreEqual(0, await enricher.EnrichAsync(new[] { later }, new[] { "R\u00C9SUM\u00C9 OF THE CONTOSO FORECAST" }));
            Assert.AreEqual(6, DocumentsSent(service), "Already analysed this cycle, so nothing is sent.");
            Assert.AreEqual(3, enricher.Cycle.Deduplicated);
            Assert.AreEqual((double?)0.7, later.SentimentScore);

            enricher.BeginCycle();
            Assert.AreEqual(1, await enricher.EnrichAsync(new[] { CognitivePrompt() }, new[] { bodies[0] }), "A new cycle remembers nothing.");
            Assert.AreEqual(9, DocumentsSent(service));
        }

        #endregion

        #region Budget and scope (#949, #952)

        [TestMethod]
        public async Task CognitiveBudget_DefersTheRemainingDueUsers_WhoGoFirstNextCycle()
        {
            RequireIsolatedLocalDb();
            var now = CognitiveNow;
            var tag = Guid.NewGuid().ToString("N");
            var upns = Enumerable.Range(1, 3).Select(n => $"budget-{tag}-{n}@contoso.com").ToArray();
            var userIds = new List<int>();
            var runIds = new List<int>();

            // Per user: two prompts worth scoring, and "thanks", which is too short to be.
            Func<string, IReadOnlyList<AiInteraction>> interactions = upn =>
            {
                var n = Array.IndexOf(upns, upn) + 1;
                var session = $"budget-{tag}-session-{n}";
                return new List<AiInteraction>
                {
                    NewPrompt($"p{n}-1", session, $"r{n}-1", now.AddHours(-1), $"Summarise the Contoso forecast, part {n}"),
                    NewPrompt($"p{n}-2", session, $"r{n}-2", now.AddHours(-1).AddMinutes(1), $"Draft the Contoso budget memo, part {n}"),
                    NewPrompt($"p{n}-3", session, $"r{n}-3", now.AddHours(-1).AddMinutes(2), "thanks"),
                };
            };
            var settings = new AppConfig
            {
                CopilotInteractionHistoryMaxUsersPerCycle = 10,
                CopilotInteractionCognitiveMaxPromptsPerCycle = 3,
                CopilotInteractionHistoryIntervalHours = 24,
            };

            try
            {
                using (var db = new AnalyticsEntitiesContext())
                {
                    for (var n = 0; n < upns.Length; n++)
                    {
                        var user = new User { UserPrincipalName = upns[n], AccountEnabled = true };
                        db.users.Add(user);
                        await db.SaveChangesAsync();
                        userIds.Add(user.ID);
                        db.CopilotInteractionUserWatermarks.Add(new CopilotInteractionUserWatermark
                        {
                            UserId = user.ID,
                            LastInteractionUtc = now.AddHours(-2),
                            LastRunUtc = now.AddDays(n - 3),
                        });
                        await db.SaveChangesAsync();
                    }
                }

                var source = new PerUserInteractionSource(interactions);
                using (var captured = new CapturedAnalyticsLogger())
                {
                    var run = await NewBudgetImporter(captured.Logger, settings, source, now, upns).ImportAsync();
                    runIds.Add(run.ID);

                    CollectionAssert.AreEqual(upns.Take(2).ToList(), source.CalledFor,
                        "Checked before each user: the second user starts below the budget, and the third does not.");
                    Assert.AreEqual(4, run.CognitiveDocsScored, "A soft ceiling: the user that crossed it is finished.");

                    var information = captured.Messages(SeverityLevel.Information);
                    var budgetLine = information.Single(m => m.Contains("reached CopilotInteractionCognitiveMaxPromptsPerCycle"));
                    StringAssert.Contains(budgetLine, "CopilotInteractionCognitiveMaxPromptsPerCycle (3)");
                    StringAssert.Contains(budgetLine, "this import's next run, in about 24 h (CopilotInteractionHistoryIntervalHours)",
                        "Deferred users wait for this import's next eligible run, which the cadence interval decides.");
                    var finished = information.Single(m => m.Contains("Copilot interaction history import finished"));
                    StringAssert.Contains(finished, "2 skipped as trivial");
                    StringAssert.Contains(finished, "4 estimated text record(s) submitted");
                    StringAssert.Contains(finished, "budget reached; 1 due user(s) deferred");
                }

                using (var db = new AnalyticsEntitiesContext())
                {
                    var deferredId = userIds[2];
                    var deferred = await db.CopilotInteractionUserWatermarks.SingleAsync(w => w.UserId == deferredId);
                    Assert.AreEqual(now.AddDays(-1), deferred.LastRunUtc, "A deferred user's watermark is left alone.");
                    Assert.AreEqual(now.AddHours(-2), deferred.LastInteractionUtc);
                }

                var nextSource = new PerUserInteractionSource(interactions);
                using (var captured = new CapturedAnalyticsLogger())
                {
                    var next = await NewBudgetImporter(captured.Logger, settings, nextSource, now.AddDays(1), upns).ImportAsync();
                    runIds.Add(next.ID);
                    Assert.AreEqual(upns[2], nextSource.CalledFor.First(), "The deferred user goes first next cycle, so nobody starves.");
                }
            }
            finally
            {
                using (var db = new AnalyticsEntitiesContext())
                {
                    foreach (var id in userIds)
                    {
                        db.Database.ExecuteSqlCommand(
                            @"DELETE dbo.copilot_interactions WHERE user_id=@p0;
                              DELETE dbo.copilot_interaction_sessions WHERE user_id=@p0;
                              DELETE dbo.copilot_interaction_user_watermarks WHERE user_id=@p0;
                              DELETE dbo.users WHERE id=@p0;", id);
                    }
                    foreach (var id in runIds)
                        db.Database.ExecuteSqlCommand("DELETE dbo.copilot_interaction_import_log WHERE id=@p0", id);
                }
            }
        }

        [TestMethod]
        public async Task HistoryGroupsFilter_NarrowsTheImportOnItsOwn_OrIntersectedWithUserGroupsFilter()
        {
            using (var fixture = await CreateHistoryScopeFixtureAsync())
            {
                var settings = new AppConfig { CopilotInteractionHistoryGroupsFilter = "Contoso History" };

                var both = NewScopeImporter(fixture, settings, new UserGroupsFilterModel("Contoso Pilot"),
                    new FakePilotGroupMemberResolver("a@contoso.com", "b@contoso.com"),
                    new FakePilotGroupMemberResolver("b@contoso.com", "c@contoso.com"));
                CollectionAssert.AreEqual(new[] { 2 }, (await SelectDueUserIdsAsync(both)).Ids, "Only the user in both filters.");

                var unusedPilot = new FakePilotGroupMemberResolver("a@contoso.com");
                var alone = NewScopeImporter(fixture, settings, new UserGroupsFilterModel(), unusedPilot,
                    new FakePilotGroupMemberResolver("c@contoso.com"));
                CollectionAssert.AreEqual(new[] { 3 }, (await SelectDueUserIdsAsync(alone)).Ids, "Its own groups, with no UserGroupsFilter.");
                Assert.AreEqual(0, unusedPilot.CallCount, "With no UserGroupsFilter, the pilot groups are not resolved.");
            }
        }

        /// <summary>
        /// A UserGroupsFilter of '*' narrows nothing: with a history group, the import is that group's members alone and the log
        /// names only the history group as narrowing it. Without one, the log says no group filter narrows it.
        /// </summary>
        [TestMethod]
        public async Task HistoryGroupsFilter_WithAUserGroupsFilterOfStar_NarrowsOnItsOwn_AndTheLogNamesOnlyWhatNarrows()
        {
            using (var fixture = await CreateHistoryScopeFixtureAsync())
            {
                var pilot = new FakePilotGroupMemberResolver("a@contoso.com");
                var importer = NewScopeImporter(fixture,
                    new AppConfig { UserGroupsFilter = "*", CopilotInteractionHistoryGroupsFilter = "Contoso History" },
                    new UserGroupsFilterModel("*"), pilot, new FakePilotGroupMemberResolver("c@contoso.com"));

                CollectionAssert.AreEqual(new[] { 3 }, (await SelectDueUserIdsAsync(importer)).Ids, "The history group's members alone.");
                Assert.AreEqual(0, pilot.CallCount, "'*' narrows nothing, so it is not resolved.");
                Assert.AreEqual(" (narrowed by CopilotInteractionHistoryGroupsFilter 'Contoso History')", DescribeScope(importer));

                var label = DescribeScope(NewScopeImporter(fixture, new AppConfig { UserGroupsFilter = "*" }, new UserGroupsFilterModel("*"), null, null));
                StringAssert.Contains(label, "no narrowing group filter - UserGroupsFilter '*' matches every group");
                Assert.IsFalse(label.Contains("narrowed by"), label);
            }
        }

        [DataTestMethod]
        [DataRow("; ;")]
        [DataRow("*")]
        [DataRow("Pilot;*")]
        public async Task HistoryGroupsFilter_ThatCannotNarrow_ImportsNobody_AndSaysWhy(string filter)
        {
            using (var fixture = await CreateHistoryScopeFixtureAsync())
            using (var captured = new CapturedAnalyticsLogger())
            {
                var pilot = new FakePilotGroupMemberResolver("a@contoso.com", "b@contoso.com");
                var history = new FakePilotGroupMemberResolver("a@contoso.com");
                var importer = NewScopeImporter(fixture, new AppConfig { CopilotInteractionHistoryGroupsFilter = filter },
                    new UserGroupsFilterModel(), pilot, history, captured.Logger);

                var (ids, log) = await SelectDueUserIdsAsync(importer);

                Assert.AreEqual(0, ids.Length, "Set to narrow the import, it must not widen it to everyone.");
                Assert.AreEqual(0, log.UsersInScope);
                Assert.AreEqual(0, pilot.CallCount + history.CallCount, "No group is resolved.");
                var warning = captured.Messages(SeverityLevel.Warning).Single(m => m.Contains("CopilotInteractionHistoryGroupsFilter"));
                StringAssert.Contains(warning, "nobody is imported");
                StringAssert.Contains(log.Error, "CopilotInteractionHistoryGroupsFilter", "The run log says why nobody was imported.");
            }
        }

        [TestMethod]
        public async Task HistoryGroupsFilter_OfOnlySpaces_IsUnset()
        {
            using (var fixture = await CreateHistoryScopeFixtureAsync())
            using (var captured = new CapturedAnalyticsLogger())
            {
                var importer = NewScopeImporter(fixture, new AppConfig { CopilotInteractionHistoryGroupsFilter = "  " },
                    new UserGroupsFilterModel(), null, null, captured.Logger);

                var (ids, log) = await SelectDueUserIdsAsync(importer);

                CollectionAssert.AreEqual(new[] { 1, 2, 3 }, ids);
                Assert.IsNull(log.Error);
                Assert.IsFalse(captured.Messages(SeverityLevel.Warning).Any(m => m.Contains("CopilotInteractionHistoryGroupsFilter")));
            }
        }

        /// <summary>A3: with no group narrowing it, the directory path's warning says who is eligible: every enabled user, or
        /// only the Copilot seat holders when CopilotInteractionHistoryCopilotLicensedOnly narrows it.</summary>
        [DataTestMethod]
        [DataRow(null)]
        [DataRow("*")]
        public async Task DirectoryPathWarning_StatesTheSeatScope_WhenLicensedOnlyNarrowsIt(string userGroupsFilter)
        {
            using (var fixture = await CreateHistoryScopeFixtureAsync())
            {
                foreach (var licensedOnly in new[] { false, true })
                {
                    using (var captured = new CapturedAnalyticsLogger())
                    {
                        var settings = new AppConfig { UserGroupsFilter = userGroupsFilter, CopilotInteractionHistoryCopilotLicensedOnly = licensedOnly };
                        var filter = userGroupsFilter == null ? new UserGroupsFilterModel() : new UserGroupsFilterModel(userGroupsFilter);
                        await SelectDueUserIdsAsync(NewScopeImporter(fixture, settings, filter, null, null, captured.Logger));

                        var warning = captured.Messages(SeverityLevel.Warning).Single(m => m.Contains("UserGroupsFilter") && m.Contains("capped per cycle"));
                        if (licensedOnly)
                        {
                            StringAssert.Contains(warning, "only enabled users with an imported Microsoft 365 Copilot seat assignment are eligible");
                            StringAssert.Contains(warning, "nobody is if none has been imported");
                            Assert.IsFalse(warning.Contains("every enabled user") || warning.Contains("tenant-wide"), warning);
                        }
                        else
                        {
                            StringAssert.Contains(warning, "every enabled user is eligible");
                        }
                    }
                }
            }
        }

        /// <summary>The unscoped warning mentions Azure AI Language only while prompt enrichment is on: an endpoint with every
        /// analysis switched off sends no prompt, and neither does an import with no enricher.</summary>
        [TestMethod]
        public async Task DirectoryPathWarning_MentionsAzureAILanguage_OnlyWhileEnrichmentIsOn()
        {
            var allOff = new InteractionCognitiveOptions { SentimentEnabled = false, KeyPhrasesEnabled = false, LanguageDetectionEnabled = false };
            var cases = new[]
            {
                Tuple.Create("enrichment on", (IInteractionCognitiveEnricher)NewCognitiveEnricher(new RecordingTextAnalyticsClient()), true),
                Tuple.Create("an endpoint, every analysis off", (IInteractionCognitiveEnricher)NewCognitiveEnricher(new RecordingTextAnalyticsClient(), allOff), false),
                Tuple.Create("no enricher", (IInteractionCognitiveEnricher)NullInteractionCognitiveEnricher.Instance, false),
            };

            using (var fixture = await CreateHistoryScopeFixtureAsync())
            {
                foreach (var c in cases)
                {
                    Assert.AreEqual(c.Item3, c.Item2.IsEnabled, c.Item1);
                    using (var captured = new CapturedAnalyticsLogger())
                    {
                        await SelectDueUserIdsAsync(NewScopeImporter(fixture, new AppConfig(), new UserGroupsFilterModel(), null, null,
                            captured.Logger, c.Item2));

                        var warning = captured.Messages(SeverityLevel.Warning).Single(m => m.Contains("no UserGroupsFilter is configured"));
                        if (c.Item3)
                            StringAssert.Contains(warning, "eligible prompt text for those users can be sent to Azure AI Language", c.Item1);
                        else
                            Assert.IsFalse(warning.Contains("Azure AI Language"), c.Item1 + ": " + warning);
                        StringAssert.Contains(warning, "Set UserGroupsFilter to the pilot group name(s) to narrow it.", c.Item1);
                    }
                }
            }
        }

        [TestMethod]
        public async Task HistoryGroupPath_TakesTheNeverRunFirst_ThenTheLeastRecentlyRun_UpToTheCap()
        {
            using (var fixture = await CreateHistoryScopeFixtureAsync())
            {
                // a@ (1) ran yesterday, b@ (2) has never run, c@ (3) is backing off until tomorrow, d@ (4) ran 3 days ago.
                await ExecuteAsync(fixture, $@"
INSERT dbo.users(user_name, account_enabled) VALUES ('d@contoso.com', 1);
INSERT dbo.copilot_interaction_user_watermarks(user_id, last_run_utc, consecutive_empty_or_failed, skip_until_utc) VALUES
(1, '{SqlDate(CognitiveNow.AddDays(-1))}', 0, NULL),
(3, '{SqlDate(CognitiveNow.AddDays(-5))}', 3, '{SqlDate(CognitiveNow.AddDays(1))}'),
(4, '{SqlDate(CognitiveNow.AddDays(-3))}', 0, NULL);");
                var settings = new AppConfig { CopilotInteractionHistoryGroupsFilter = "Contoso History", CopilotInteractionHistoryMaxUsersPerCycle = 2 };
                var importer = NewScopeImporter(fixture, settings, new UserGroupsFilterModel(), null,
                    new FakePilotGroupMemberResolver("a@contoso.com", "b@contoso.com", "c@contoso.com", "d@contoso.com"));

                var (ids, log) = await SelectDueUserIdsAsync(importer, inCallOrder: true);

                CollectionAssert.AreEqual(new[] { 2, 4 }, ids, "Never run first, then the least recently run; a@ waits for the next cycle.");
                Assert.AreEqual(4, log.UsersInScope);
                Assert.AreEqual(1, log.UsersSkipped, "c@ is backing off.");
            }
        }

        [TestMethod]
        public async Task FirstImport_SavesPromptsOlderThanTheScoringWindow_ButScoresOnlyTheRecentOnes()
        {
            var service = new RecordingTextAnalyticsClient();
            var sentimentOnly = new InteractionCognitiveOptions { KeyPhrasesEnabled = false, LanguageDetectionEnabled = false, MaxDaysBack = 7 };

            var import = await ImportNewUserAsync(NewCognitiveEnricher(service, sentimentOnly), new AppConfig(), session => new List<AiInteraction>
            {
                NewPrompt("old", session, "r-old", CognitiveNow.AddDays(-20), "Summarise the Contoso backlog report"),
                NewPrompt("recent", session, "r-recent", CognitiveNow.AddDays(-2), "Summarise the Contoso forecast report"),
            });

            Assert.AreEqual("Summarise the Contoso forecast report", service.Sent(Sentiment).Single().Text, "Only the prompt inside the window is sent.");
            Assert.AreEqual(1, import.Run.CognitiveDocsScored);
            Assert.AreEqual(2, import.Saved.Count, "The older prompt's statistics are imported all the same.");
            Assert.IsNull(import.Saved.Single(i => i.GraphInteractionId == "old").SentimentScore);
            Assert.AreEqual((double?)0.7, import.Saved.Single(i => i.GraphInteractionId == "recent").SentimentScore);
            StringAssert.Contains(import.Information.Single(m => m.Contains("Copilot interaction history import finished")), "1 outside the scoring window");
        }

        [TestMethod]
        public async Task Import_WithEveryAnalysisOff_SavesTheStatistics_AndCallsNothing()
        {
            var service = new RecordingTextAnalyticsClient();
            var allOff = new InteractionCognitiveOptions { SentimentEnabled = false, KeyPhrasesEnabled = false, LanguageDetectionEnabled = false };

            var import = await ImportNewUserAsync(NewCognitiveEnricher(service, allOff), new AppConfig(), session => new List<AiInteraction>
            {
                NewPrompt("p-1", session, "r-1", CognitiveNow.AddHours(-2), "Summarise the Contoso forecast report"),
                NewPrompt("p-2", session, "r-2", CognitiveNow.AddHours(-1), "Draft the Contoso budget memo"),
            });

            Assert.AreEqual(0, service.TotalCalls);
            Assert.AreEqual(0, import.Run.CognitiveDocsScored);
            Assert.AreEqual(2, import.Saved.Count);
            Assert.IsTrue(import.Saved.All(i => i.SentimentScore == null));
            Assert.IsNull(import.Run.Error);
        }

        [TestMethod]
        public async Task CopilotLicensedOnly_SelectsSeatHoldersOnly_AndSaysWhyWhenNobodyCanBeConfirmed()
        {
            using (var fixture = await CreateHistoryScopeFixtureAsync())
            {
                var settings = new AppConfig { CopilotInteractionHistoryCopilotLicensedOnly = true };
                var steps = new[]
                {
                    Tuple.Create(string.Empty, "no licence data has been imported yet"),
                    Tuple.Create("INSERT dbo.license_types(name, sku_id) VALUES ('Office 365 E3', 'ENTERPRISEPACK');",
                        "none of the tenant's 1 licence type(s) is a Microsoft 365 Copilot seat"),
                    Tuple.Create("INSERT dbo.license_types(name, sku_id) VALUES ('Microsoft 365 Copilot', 'Microsoft_365_Copilot');",
                        "no user holds a Microsoft 365 Copilot seat in the imported licence data"),
                };

                foreach (var step in steps)
                {
                    if (step.Item1.Length > 0)
                        await ExecuteAsync(fixture, step.Item1);

                    using (var captured = new CapturedAnalyticsLogger())
                    {
                        var importer = NewScopeImporter(fixture, settings, new UserGroupsFilterModel(), null, null, captured.Logger);
                        var (ids, log) = await SelectDueUserIdsAsync(importer);

                        Assert.AreEqual(0, ids.Length, step.Item2);
                        Assert.AreEqual(0, log.UsersInScope, step.Item2);
                        var warning = captured.Messages(SeverityLevel.Warning).Single(m => m.Contains("CopilotInteractionHistoryCopilotLicensedOnly is on"));
                        StringAssert.Contains(warning, step.Item2, "The setting is named, and so is the reason nobody is eligible.");
                    }
                }

                // a@ holds the Copilot seat (licence type 2); b@ holds only Office 365 E3 (licence type 1).
                await ExecuteAsync(fixture, "INSERT dbo.user_license_type_lookups(user_id, license_type_id) VALUES (1, 2), (2, 1);");

                var directory = await SelectDueUserIdsAsync(NewScopeImporter(fixture, settings, new UserGroupsFilterModel(), null, null));
                CollectionAssert.AreEqual(new[] { 1 }, directory.Ids);
                Assert.AreEqual(1, directory.Log.UsersInScope);

                var groups = await SelectDueUserIdsAsync(NewScopeImporter(fixture, settings, new UserGroupsFilterModel("Contoso Pilot"),
                    new FakePilotGroupMemberResolver("a@contoso.com", "b@contoso.com"), null));
                CollectionAssert.AreEqual(new[] { 1 }, groups.Ids, "The group path applies the seat test too.");
            }
        }

        [TestMethod]
        public async Task GroupPath_ReChecksEligibilityAsItLoadsTheRows_SoAChangeBetweenItsTwoReadsCanOnlyDropAUser()
        {
            // The group path reads twice: ids, back-off and order first, then the full rows of the users it picked.
            // Everybody is eligible for the first read. Before the second, b@ is disabled, c@ loses its Copilot seat
            // and d@ starts backing off. Only a@ may be loaded - and never e@, who was in scope but past the cap.
            using (var fixture = await CreateHistoryScopeFixtureAsync())
            {
                await ExecuteAsync(fixture, $@"
INSERT dbo.users(user_name, account_enabled) VALUES ('d@contoso.com', 1), ('e@contoso.com', 1);
INSERT dbo.license_types(name, sku_id) VALUES ('Microsoft 365 Copilot', 'Microsoft_365_Copilot');
INSERT dbo.user_license_type_lookups(user_id, license_type_id) VALUES (1, 1), (2, 1), (3, 1), (4, 1), (5, 1);
INSERT dbo.copilot_interaction_user_watermarks(user_id, last_run_utc, consecutive_empty_or_failed, skip_until_utc) VALUES
(5, '{SqlDate(CognitiveNow.AddDays(-1))}', 0, NULL);");
                var settings = new AppConfig { CopilotInteractionHistoryCopilotLicensedOnly = true, CopilotInteractionHistoryMaxUsersPerCycle = 4 };
                var importer = NewScopeImporter(fixture, settings, new UserGroupsFilterModel("Contoso Pilot"),
                    new FakePilotGroupMemberResolver("a@contoso.com", "b@contoso.com", "c@contoso.com", "d@contoso.com", "e@contoso.com"), null);
                var between = new ChangeBeforeTheSecondWatermarkRead(fixture.ConnectionString, $@"
UPDATE dbo.users SET account_enabled = 0 WHERE id = 2;
DELETE dbo.user_license_type_lookups WHERE user_id = 3;
INSERT dbo.copilot_interaction_user_watermarks(user_id, last_run_utc, consecutive_empty_or_failed, skip_until_utc) VALUES
(4, '{SqlDate(CognitiveNow.AddHours(-1))}', 3, '{SqlDate(CognitiveNow.AddDays(1))}');");

                System.Data.Entity.Infrastructure.Interception.DbInterception.Add(between);
                (int[] Ids, CopilotInteractionImportLog Log) selection;
                try
                {
                    selection = await SelectDueUserIdsAsync(importer, inCallOrder: true);
                }
                finally
                {
                    System.Data.Entity.Infrastructure.Interception.DbInterception.Remove(between);
                }

                Assert.IsTrue(between.Changed, "The change must land between the two reads, or this test proves nothing.");
                CollectionAssert.AreEqual(new[] { 1 }, selection.Ids,
                    "b@ was disabled, c@ lost its seat and d@ started backing off after the first read; e@ was never picked.");
                Assert.AreEqual(5, selection.Log.UsersInScope, "The first read's count.");
                Assert.AreEqual(1, selection.Log.UsersSkipped, "d@ is counted as backing off.");
            }
        }

        [TestMethod]
        public async Task GroupPath_NobodyLeftAfterTheSecondRead_IsReportedAsBackingOffOnlyWhenEveryoneIs()
        {
            // The group path's second read can drop every user it chose. A back-off that started between the reads is a
            // back-off, and the log may say so; a disabled account is not, so the log must not blame back-off for it.
            RequireIsolatedLocalDb();
            var tag = Guid.NewGuid().ToString("N");
            var disabledUpn = $"dropped-{tag}-disabled@contoso.com";
            var backingOffUpn = $"dropped-{tag}-backoff@contoso.com";
            var userIds = new List<int>();
            var runIds = new List<int>();

            try
            {
                string connectionString;
                using (var db = new AnalyticsEntitiesContext())
                {
                    connectionString = db.Database.Connection.ConnectionString;
                    foreach (var upn in new[] { disabledUpn, backingOffUpn })
                    {
                        var user = new User { UserPrincipalName = upn, AccountEnabled = true };
                        db.users.Add(user);
                        await db.SaveChangesAsync();
                        userIds.Add(user.ID);
                    }
                    db.CopilotInteractionUserWatermarks.Add(new CopilotInteractionUserWatermark { UserId = userIds[1], LastRunUtc = CognitiveNow.AddDays(-1) });
                    await db.SaveChangesAsync();
                }

                var disabled = await ImportWithAChangeBeforeTheSecondReadAsync(connectionString, disabledUpn,
                    $"UPDATE dbo.users SET account_enabled = 0 WHERE id = {userIds[0]};", runIds);
                Assert.IsTrue(disabled.Any(m => m.Contains("none of the user(s) chosen this cycle could still be imported")),
                    string.Join(Environment.NewLine, disabled));
                Assert.IsFalse(disabled.Any(m => m.Contains("back-off window")), "Nobody is backing off: the only user chosen was disabled.");

                var backingOff = await ImportWithAChangeBeforeTheSecondReadAsync(connectionString, backingOffUpn,
                    $"UPDATE dbo.copilot_interaction_user_watermarks SET consecutive_empty_or_failed = 3, skip_until_utc = '{SqlDate(CognitiveNow.AddDays(1))}' WHERE user_id = {userIds[1]};",
                    runIds);
                Assert.IsTrue(backingOff.Any(m => m.Contains("all 1 in-scope user(s) are inside their back-off window")),
                    string.Join(Environment.NewLine, backingOff));
            }
            finally
            {
                using (var db = new AnalyticsEntitiesContext())
                {
                    foreach (var id in userIds)
                    {
                        db.Database.ExecuteSqlCommand(
                            @"DELETE dbo.copilot_interaction_user_watermarks WHERE user_id=@p0;
                              DELETE dbo.users WHERE id=@p0;", id);
                    }
                    foreach (var id in runIds)
                        db.Database.ExecuteSqlCommand("DELETE dbo.copilot_interaction_import_log WHERE id=@p0", id);
                }
            }
        }

        /// <summary>Imports one group member, running <paramref name="sql"/> between the group path's two reads, and returns the Information log lines.</summary>
        private static async Task<List<string>> ImportWithAChangeBeforeTheSecondReadAsync(string connectionString, string upn, string sql, List<int> runIds)
        {
            var between = new ChangeBeforeTheSecondWatermarkRead(connectionString, sql);
            var source = new PerUserInteractionSource(_ => new List<AiInteraction>());
            using (var captured = new CapturedAnalyticsLogger())
            {
                System.Data.Entity.Infrastructure.Interception.DbInterception.Add(between);
                try
                {
                    var run = await NewBudgetImporter(captured.Logger, new AppConfig { CopilotInteractionHistoryMaxUsersPerCycle = 10 },
                        source, CognitiveNow, new[] { upn }).ImportAsync();
                    runIds.Add(run.ID);
                }
                finally
                {
                    System.Data.Entity.Infrastructure.Interception.DbInterception.Remove(between);
                }

                Assert.IsTrue(between.Changed, "The change must land between the two reads, or this test proves nothing.");
                Assert.AreEqual(0, source.CalledFor.Count, "Nobody is left to import, so Graph is never called.");
                return captured.Messages(SeverityLevel.Information);
            }
        }

        /// <summary>
        /// Runs a statement on its own connection just before the second statement that reads this scratch database's
        /// watermarks starts: in the group path, the read of the full rows that follows the selection.
        /// </summary>
        private sealed class ChangeBeforeTheSecondWatermarkRead : System.Data.Entity.Infrastructure.Interception.DbCommandInterceptor
        {
            private readonly string _connectionString;
            private readonly string _database;
            private readonly string _sql;
            private int _watermarkReads;

            internal ChangeBeforeTheSecondWatermarkRead(string connectionString, string sql)
            {
                _connectionString = connectionString;
                _database = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString).InitialCatalog;
                _sql = sql;
            }

            internal bool Changed { get; private set; }

            public override void ReaderExecuting(System.Data.Common.DbCommand command,
                System.Data.Entity.Infrastructure.Interception.DbCommandInterceptionContext<System.Data.Common.DbDataReader> interceptionContext)
            {
                if (!string.Equals(command.Connection?.Database, _database, StringComparison.OrdinalIgnoreCase)
                    || command.CommandText.IndexOf("copilot_interaction_user_watermarks", StringComparison.OrdinalIgnoreCase) < 0
                    || ++_watermarkReads != 2)
                {
                    return;
                }

                using (var connection = new Microsoft.Data.SqlClient.SqlConnection(_connectionString))
                using (var change = new Microsoft.Data.SqlClient.SqlCommand(_sql, connection))
                {
                    connection.Open();
                    change.ExecuteNonQuery();
                }
                Changed = true;
            }
        }

        [TestMethod]
        public async Task HistoryGroupResolver_FailsClosed_WithoutReportingTheExceptionMessage()
        {
            var history = new UserGroupsFilterModel("Contoso History");

            var failed = await new CopilotInteractionHistoryGroupResolver(new FakeGroupMembershipResolver(
                filter => throw new InvalidOperationException("Contoso secret group"))).GetMemberUpnsAsync(history);
            Assert.AreEqual(0, failed.MemberUpns.Count);
            StringAssert.Contains(failed.IncompleteReason, nameof(InvalidOperationException));
            Assert.IsFalse(failed.IncompleteReason.Contains("Contoso secret"), failed.IncompleteReason);

            var partialMembers = new UserScopeMembers();
            partialMembers.Add(null, "a@contoso.com", null);
            var partial = await new CopilotInteractionHistoryGroupResolver(new FakeGroupMembershipResolver(
                filter => Task.FromResult(UserImportScopeResolution.Unavailable(partialMembers, new List<ResolvedGroup>(), "paging stopped (synthetic)", CognitiveNow))))
                .GetMemberUpnsAsync(history);
            CollectionAssert.AreEqual(new[] { "a@contoso.com" }, partial.MemberUpns.ToList());
            Assert.AreEqual("paging stopped (synthetic)", partial.IncompleteReason, "A partial scope is reported, so the run records an error.");

            var counting = new FakeGroupMembershipResolver(filter => Task.FromResult(
                UserImportScopeResolution.Resolved(new UserScopeMembers(), new List<ResolvedGroup>(), new List<string>(), CognitiveNow)));
            foreach (var notNarrowing in new[] { string.Empty, "*" })
                Assert.AreEqual(0, (await new CopilotInteractionHistoryGroupResolver(counting).GetMemberUpnsAsync(new UserGroupsFilterModel(notNarrowing))).MemberUpns.Count);
            Assert.AreEqual(0, counting.CallCount, "A filter that narrows nothing is never resolved.");
        }

        #endregion

        #region Cost helpers

        private static AzureLanguageInteractionCognitiveEnricher NewCognitiveEnricher(RecordingTextAnalyticsClient service,
            InteractionCognitiveOptions options = null, ILogger logger = null, IClock clock = null)
        {
            return new AzureLanguageInteractionCognitiveEnricher(new CognitiveServicesClient(service), logger,
                options ?? new InteractionCognitiveOptions(), clock ?? new global::UnitTests.FakeLoaderClasses.FixedClock(CognitiveNow));
        }

        private static InteractionStats CognitivePrompt(DateTime? createdUtc = null)
        {
            return new InteractionStats
            {
                GraphInteractionId = Guid.NewGuid().ToString("N"),
                SessionRef = "contoso-session",
                InteractionType = InteractionTypes.UserPrompt,
                CreatedUtc = createdUtc ?? CognitiveNow.AddHours(-1),
            };
        }

        private static int DocumentsSent(RecordingTextAnalyticsClient service) =>
            service.Sent(Detect).Count + service.Sent(Sentiment).Count + service.Sent(KeyPhrases).Count;

        private static CopilotInteractionHistoryImporter NewBudgetImporter(AnalyticsLogger logger, AppConfig settings,
            IAiInteractionSourceLoader source, DateTime nowUtc, string[] members, IInteractionCognitiveEnricher enricher = null)
        {
            var clock = new global::UnitTests.FakeLoaderClasses.FixedClock(nowUtc);
            var sentimentOnly = new InteractionCognitiveOptions { KeyPhrasesEnabled = false, LanguageDetectionEnabled = false };
            return new CopilotInteractionHistoryImporter(
                logger,
                settings,
                source,
                enricher ?? NewCognitiveEnricher(new RecordingTextAnalyticsClient(), sentimentOnly, clock: clock),
                new FakePilotGroupMemberResolver(members),
                new UserGroupsFilterModel("Contoso synthetic pilot"),
                userChunkSize: 1,
                clock: clock,
                promptClassifier: new PromptCategoryClassifier(null, null),
                promptRunStore: new global::Common.Entities.PromptCategories.PromptCategoryRunStore(
                    new global::Common.Entities.State.InMemoryKeyValueStore()));
        }

        /// <summary>A scratch LocalDB with users a@, b@ and c@ (ids 1 to 3), no watermarks and no licence data.</summary>
        private static async Task<UpnBatchLookupTests.Fixture> CreateHistoryScopeFixtureAsync()
        {
            var fixture = await UpnBatchLookupTests.Fixture.CreateAsync("SQL_Latin1_General_CP1_CI_AS");
            try
            {
                await ExecuteAsync(fixture, @"
DELETE dbo.user_license_type_lookups;
DELETE dbo.users;
DBCC CHECKIDENT ('dbo.users', RESEED, 0);
INSERT dbo.users(user_name, account_enabled) VALUES ('a@contoso.com', 1), ('b@contoso.com', 1), ('c@contoso.com', 1);
CREATE TABLE dbo.copilot_interaction_user_watermarks (
id int IDENTITY PRIMARY KEY, user_id int NOT NULL, last_interaction_utc datetime NULL,
last_run_utc datetime NULL, consecutive_empty_or_failed int NOT NULL, skip_until_utc datetime NULL,
last_error nvarchar(500) NULL);
CREATE TABLE dbo.license_types (id int IDENTITY PRIMARY KEY, name nvarchar(100) NULL, sku_id nvarchar(max) NULL);");
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        private static async Task ExecuteAsync(UpnBatchLookupTests.Fixture fixture, string sql)
        {
            using (var db = new UpnBatchLookupTests.FixtureContext(fixture.ConnectionString))
                await db.Database.ExecuteSqlCommandAsync(sql);
        }

        private static CopilotInteractionHistoryImporter NewScopeImporter(UpnBatchLookupTests.Fixture fixture, AppConfig settings,
            UserGroupsFilterModel userGroupsFilter, IPilotGroupMemberResolver pilotResolver, IPilotGroupMemberResolver historyResolver,
            AnalyticsLogger logger = null, IInteractionCognitiveEnricher enricher = null)
        {
            return new CopilotInteractionHistoryImporter(
                logger ?? AnalyticsLogger.ConsoleOnlyTracer(), settings, new FakeAiInteractionSourceLoader(),
                enricher ?? NullInteractionCognitiveEnricher.Instance, pilotResolver, userGroupsFilter,
                new ScopedFixtureContextFactory(fixture.ConnectionString),
                clock: new global::UnitTests.FakeLoaderClasses.FixedClock(CognitiveNow),
                historyGroupResolver: historyResolver);
        }

        /// <summary>The ids of the users the importer would call this cycle, in id order or the order it would call them, and the run log it filled in.</summary>
        private static async Task<(int[] Ids, CopilotInteractionImportLog Log)> SelectDueUserIdsAsync(CopilotInteractionHistoryImporter importer,
            bool inCallOrder = false)
        {
            var log = new CopilotInteractionImportLog();
            var select = typeof(CopilotInteractionHistoryImporter).GetMethod("SelectDueUsersAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            var task = (Task)select.Invoke(importer, new object[] { log });
            await task;
            var states = (System.Collections.IEnumerable)task.GetType().GetProperty("Result").GetValue(task);
            var ids = states.Cast<object>()
                .Select(state => ((User)state.GetType().GetProperty("User").GetValue(state)).ID)
                .ToArray();
            return (inCallOrder ? ids : ids.OrderBy(id => id).ToArray(), log);
        }

        private static string SqlDate(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH':'mm':'ss", CultureInfo.InvariantCulture);

        /// <summary>The scope the importer's log lines name, such as " (narrowed by ...)".</summary>
        private static string DescribeScope(CopilotInteractionHistoryImporter importer) =>
            (string)typeof(CopilotInteractionHistoryImporter).GetMethod("DescribeScopeForLog", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(importer, null);

        /// <summary>What one new user's first import saved, sent and logged.</summary>
        private sealed class NewUserImport
        {
            public CopilotInteractionImportLog Run { get; set; }
            public List<CopilotInteraction> Saved { get; set; }
            public List<string> Information { get; set; }
        }

        /// <summary>
        /// A first import - no watermark - of one new user's scripted interactions through <paramref name="enricher"/>,
        /// against the shared LocalDB. The user, their rows and the run log are removed afterwards.
        /// </summary>
        private static async Task<NewUserImport> ImportNewUserAsync(IInteractionCognitiveEnricher enricher, AppConfig settings,
            Func<string, IReadOnlyList<AiInteraction>> interactions)
        {
            RequireIsolatedLocalDb();
            var tag = Guid.NewGuid().ToString("N");
            var upn = $"first-import-{tag}@contoso.com";
            var session = $"first-import-{tag}-session";
            int? userId = null;
            int? runId = null;

            try
            {
                using (var db = new AnalyticsEntitiesContext())
                {
                    var user = new User { UserPrincipalName = upn, AccountEnabled = true };
                    db.users.Add(user);
                    await db.SaveChangesAsync();
                    userId = user.ID;
                }

                using (var captured = new CapturedAnalyticsLogger())
                {
                    var run = await NewBudgetImporter(captured.Logger, settings, new PerUserInteractionSource(_ => interactions(session)),
                        CognitiveNow, new[] { upn }, enricher).ImportAsync();
                    runId = run.ID;

                    var id = userId.Value;
                    using (var db = new AnalyticsEntitiesContext())
                    {
                        return new NewUserImport
                        {
                            Run = run,
                            Saved = await db.CopilotInteractions.AsNoTracking().Where(i => i.UserId == id).ToListAsync(),
                            Information = captured.Messages(SeverityLevel.Information).ToList(),
                        };
                    }
                }
            }
            finally
            {
                using (var db = new AnalyticsEntitiesContext())
                {
                    if (userId != null)
                    {
                        db.Database.ExecuteSqlCommand(
                            @"DELETE dbo.copilot_interactions WHERE user_id=@p0;
                              DELETE dbo.copilot_interaction_sessions WHERE user_id=@p0;
                              DELETE dbo.copilot_interaction_user_watermarks WHERE user_id=@p0;
                              DELETE dbo.users WHERE id=@p0;", userId.Value);
                    }
                    if (runId != null)
                        db.Database.ExecuteSqlCommand("DELETE dbo.copilot_interaction_import_log WHERE id=@p0", runId.Value);
                }
            }
        }

        /// <summary>Returns each user's scripted interactions and records whom it was called for, in order.</summary>
        private sealed class PerUserInteractionSource : IAiInteractionSourceLoader
        {
            private readonly Func<string, IReadOnlyList<AiInteraction>> _interactions;
            private readonly List<string> _calledFor = new List<string>();

            public PerUserInteractionSource(Func<string, IReadOnlyList<AiInteraction>> interactions)
            {
                _interactions = interactions;
            }

            public List<string> CalledFor
            {
                get { lock (_calledFor) return _calledFor.ToList(); }
            }

            public Task<bool> HasInteractionReadAccessAsync() => Task.FromResult(true);

            public Task<AiInteractionLoadResult> LoadInteractionsForUserAsync(Common.Entities.User user, DateTime fromUtc, DateTime toUtc)
            {
                lock (_calledFor) _calledFor.Add(user.UserPrincipalName);
                return Task.FromResult(new AiInteractionLoadResult { Interactions = _interactions(user.UserPrincipalName) });
            }
        }

        private sealed class FakeGroupMembershipResolver : IGroupMembershipResolver
        {
            private readonly Func<UserGroupsFilterModel, Task<UserImportScopeResolution>> _resolve;

            public FakeGroupMembershipResolver(Func<UserGroupsFilterModel, Task<UserImportScopeResolution>> resolve)
            {
                _resolve = resolve;
            }

            public int CallCount { get; private set; }

            public Task<UserImportScopeResolution> ResolveAsync(UserGroupsFilterModel filter)
            {
                CallCount++;
                return _resolve(filter);
            }
        }

        #endregion
    }
}
