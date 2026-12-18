using Azure;
using Azure.AI.TextAnalytics;
using Azure.Core;
using DataUtils;
using DataUtils.Sql;
using Microsoft.Graph.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Graph.Teams;

namespace Tests.UnitTests
{
    /// <summary>
    /// Tenant text - Teams messages, page comments, values SQL Server quotes in its errors - must never reach
    /// the logs, which go to Application Insights and the WebJob console.
    /// </summary>
    [TestClass]
    public class TenantContentLoggingTests
    {
        private const string TenantText = "Contoso private channel text";

        [TestMethod]
        public async Task RejectedDocuments_AreLoggedByIdAndErrorCode_NotByTheirText()
        {
            // "a": sentiment analysis rejects the document. "b": language detection rejects it.
            var client = new CognitiveServicesClient(new RejectingTextAnalyticsClient());
            var logger = new CapturingLogger();
            var samples = new[]
            {
                new TextAnalysisSample<object> { Id = "a", Text = TenantText + " one", Parent = new object() },
                new TextAnalysisSample<object> { Id = "b", Text = TenantText + " two", Parent = new object() },
            };

            var results = await samples.GetCognitiveDataStats(client, logger);

            Assert.AreEqual(0, results.Count, "Neither document can be scored.");
            var everything = string.Join(" | ", logger.Lines.Select(l => l.Message));
            Assert.IsFalse(everything.Contains(TenantText), "The text was logged: " + everything);
            var errors = logger.Lines.Where(l => l.Message.StartsWith("Error in sentiment analysis")).Select(l => l.Message).ToList();
            Assert.AreEqual(2, errors.Count, everything);
            Assert.IsTrue(errors.Any(m => m.Contains("document a") && m.Contains("InvalidDocument")), everything);
            Assert.IsTrue(errors.Any(m => m.Contains("document b") && m.Contains("language detection returned error UnsupportedLanguageCode")), everything);
        }

        [DataTestMethod]
        [DataRow("language")]
        [DataRow("sentiment")]
        public async Task PageCommentEnrichment_InterruptsTheActiveRequestWithoutReportingAnOutage(string stage)
        {
            using (var stop = new CancellationTokenSource())
            {
                var logger = new CapturingLogger();
                var observed = CancellationToken.None;
                var client = new CognitiveServicesClient(new RejectingTextAnalyticsClient
                {
                    OnRequest = (kind, token) =>
                    {
                        if (kind != stage) return;
                        observed = token;
                        stop.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                });
                var samples = new[] { new TextAnalysisSample<object> { Id = "example", Text = "Example comment", Parent = new object() } };
                await Assert.ThrowsAsync<OperationCanceledException>(() => samples.GetCognitiveDataStats(client, logger, stop.Token));
                Assert.AreEqual(stop.Token, observed);
                Assert.IsFalse(logger.Lines.Any(l => l.Level >= Microsoft.Extensions.Logging.LogLevel.Warning));
            }
        }

        private const string Value = "Contoso Tower 47";

        [DataTestMethod]
        [DataRow("String or binary data would be truncated in table 'tempdb.dbo.##staging', column 'full_url'. Truncated value: '" + Value + "'.",
            "Truncated value: <redacted>.")]
        [DataRow("Cannot insert duplicate key row in object 'dbo.user_office_locations' with unique index 'IX_name'. The duplicate key value is (" + Value + ").",
            "The duplicate key value is (<redacted>).")]
        [DataRow("Violation of PRIMARY KEY constraint 'PK_lookup'. Cannot insert duplicate key in object 'dbo.lookup'. The duplicate key value is (" + Value + ", 42).",
            "The duplicate key value is (<redacted>).")]
        [DataRow("Conversion failed when converting the nvarchar value '" + Value + "' to data type int.",
            "converting the nvarchar value '<redacted>' to data type int.")]
        public void SqlErrorMessages_RemoveTheValueSqlServerQuoted(string message, string expectedEnding)
        {
            var redacted = SqlErrorMessages.WithoutValues(message);

            Assert.IsFalse(redacted.Contains(Value), redacted);
            StringAssert.EndsWith(redacted, expectedEnding);
        }

        [TestMethod]
        public void SqlErrorMessages_LeaveAMessageWithoutAValueUnchanged()
        {
            const string message = "Execution Timeout Expired.  The timeout period elapsed prior to completion of the operation or the server is not responding.";

            Assert.AreEqual(message, SqlErrorMessages.WithoutValues(message));
        }

        /// <summary>
        /// Teams messages and page comments are scored in the language detection found (#947). Without one, the service
        /// assumes English and scores a Spanish message with the English model.
        /// </summary>
        [DataTestMethod]
        [DataRow("es", "es")]
        [DataRow("zh_chs", "zh-hans")]
        [DataRow("(Unknown)", null)]
        public async Task TeamsSentiment_IsAnalysedInTheDetectedLanguage(string detected, string analysedIn)
        {
            var service = new RecordingTextAnalyticsClient { Detection = text => Tuple.Create("Detected (synthetic)", detected) };
            var samples = new[] { new TextAnalysisSample<object> { Id = "a", Text = TenantText, Parent = new object() } };

            var results = await samples.GetCognitiveDataStats(new CognitiveServicesClient(service), new CapturingLogger());

            Assert.AreEqual(analysedIn, service.Sent(RecordingTextAnalyticsClient.Sentiment).Single().Language,
                "No usable detection leaves the language unset, which is the client's default.");
            Assert.AreEqual(1, results.Count);
        }

        /// <summary>
        /// A message in a language sentiment analysis doesn't support keeps the language detection found (#947): before
        /// #947 it was scored with the English model and kept its language, so only the score may go.
        /// </summary>
        [TestMethod]
        public async Task TeamsSentiment_InAnUnsupportedLanguage_KeepsItsLanguage_AndIsCountedNotLoggedAsAnError()
        {
            var service = new RecordingTextAnalyticsClient { Detection = text => Tuple.Create("Contosan", "qaa") };
            service.UnsupportedLanguages.Add("qaa");
            var logger = new CapturingLogger();
            var samples = new[] { new TextAnalysisSample<object> { Id = "a", Text = TenantText, Parent = new object() } };

            var results = await samples.GetCognitiveDataStats(new CognitiveServicesClient(service), logger);

            var everything = string.Join(" | ", logger.Lines.Select(l => l.Message));
            var result = results.Single();
            Assert.AreSame(samples[0].Parent, result.Parent);
            Assert.AreEqual("Contosan", result.CognitiveStat.LanguageName, "The message keeps its detected language.");
            Assert.IsNull(result.CognitiveStat.SentimentScore, "Left unscored.");
            Assert.AreEqual(1, service.Calls(RecordingTextAnalyticsClient.Sentiment), "Not retried: a retry is billed.");
            Assert.IsFalse(logger.Lines.Any(l => l.Level >= Microsoft.Extensions.Logging.LogLevel.Error), everything);
            Assert.IsTrue(logger.Lines.Any(l => l.Message.Contains("1 message(s) keep their detected language but have no sentiment score")), everything);
            Assert.IsFalse(everything.Contains(TenantText), "The text was logged: " + everything);
        }

        [TestMethod]
        public async Task TeamsSentiment_InAnUnsupportedLanguage_BuildChatStats_ListsTheLanguage_AndAveragesOnlyScoredMessages()
        {
            var service = new RecordingTextAnalyticsClient
            {
                Detection = text => text.EndsWith("two") ? Tuple.Create("English", "en") : Tuple.Create("Contosan", "qaa"),
            };
            service.UnsupportedLanguages.Add("qaa");
            var samples = new[]
            {
                new TextAnalysisSample<object> { Id = "a", Text = TenantText + " one", Parent = new object() },
                new TextAnalysisSample<object> { Id = "b", Text = TenantText + " two", Parent = new object() },
            };

            var results = await samples.GetCognitiveDataStats(new CognitiveServicesClient(service), new CapturingLogger());

            var unscoredOnly = ChatStats(results.Where(r => r.Parent == samples[0].Parent));
            CollectionAssert.AreEqual(new[] { "Contosan" }, unscoredOnly.Languages);
            Assert.IsNull(unscoredOnly.Sentiment, "No message was scored.");
            Assert.AreEqual(0, unscoredOnly.ScoredMessagesCount);

            var mixed = ChatStats(results);
            CollectionAssert.AreEquivalent(new[] { "Contosan", "English" }, mixed.Languages);
            Assert.AreEqual(1.0, mixed.Sentiment, "The unscored message counts neither as negative nor as neutral.");
            Assert.AreEqual(1, mixed.ScoredMessagesCount);
        }

        /// <summary>
        /// A Teams or page comment detection or sentiment call that fails other than with a service error still fails the
        /// caller, which logs the message and the exception it catches. Neither may carry what the original's message says.
        /// </summary>
        [DataTestMethod]
        [DataRow(RecordingTextAnalyticsClient.Detect, "language detection")]
        [DataRow(RecordingTextAnalyticsClient.Sentiment, "sentiment analysis")]
        public async Task TeamsSentiment_WhenACallFailsOtherwise_EscapesWithItsTypeOnly(string stage, string operation)
        {
            var service = FailingAt(stage, () => new AggregateException("MARKER-123", new InvalidOperationException("MARKER-456")));
            var samples = new[] { new TextAnalysisSample<object> { Id = "a", Text = TenantText, Parent = new object() } };

            var ex = await Assert.ThrowsAsync<CognitiveCallFailedException>(() => samples.GetCognitiveDataStats(new CognitiveServicesClient(service), new CapturingLogger()));

            StringAssert.Contains(ex.Message, operation);
            StringAssert.Contains(ex.Message, nameof(AggregateException));
            Assert.IsNull(ex.InnerException, "The original's message can quote the text it failed on.");
            Assert.IsFalse(ex.ToString().Contains("MARKER-") || ex.ToString().Contains(TenantText), ex.ToString());
        }

        /// <summary>A stop, or a timeout the HTTP stack reports as a cancellation, is not replaced.</summary>
        [DataTestMethod]
        [DataRow(RecordingTextAnalyticsClient.Detect, false)]
        [DataRow(RecordingTextAnalyticsClient.Detect, true)]
        [DataRow(RecordingTextAnalyticsClient.Sentiment, false)]
        [DataRow(RecordingTextAnalyticsClient.Sentiment, true)]
        public async Task TeamsSentiment_WhenCancelled_PassesTheSameExceptionThrough(string stage, bool tokenCancelled)
        {
            using (var stop = new CancellationTokenSource())
            {
                var thrown = new OperationCanceledException();
                var service = FailingAt(stage, () =>
                {
                    if (tokenCancelled) stop.Cancel();
                    return thrown;
                });
                var samples = new[] { new TextAnalysisSample<object> { Id = "a", Text = TenantText, Parent = new object() } };

                var ex = await Assert.ThrowsAsync<OperationCanceledException>(
                    () => samples.GetCognitiveDataStats(new CognitiveServicesClient(service), new CapturingLogger(), stop.Token));

                Assert.AreSame(thrown, ex);
            }
        }

        /// <summary>A service error is still handled where it was: logged by status and code, with nothing scored and nothing thrown.</summary>
        [DataTestMethod]
        [DataRow(RecordingTextAnalyticsClient.Detect)]
        [DataRow(RecordingTextAnalyticsClient.Sentiment)]
        public async Task TeamsSentiment_WhenTheServiceFails_IsStillHandled_NotThrown(string stage)
        {
            const string sentinel = "Contoso sentinel message text";
            var service = FailingAt(stage, () => new RequestFailedException(503, "The service answered: " + sentinel));
            var logger = new CapturingLogger();
            var samples = new[] { new TextAnalysisSample<object> { Id = "a", Text = TenantText, Parent = new object() } };

            var results = await samples.GetCognitiveDataStats(new CognitiveServicesClient(service), logger);

            Assert.AreEqual(0, results?.Count ?? 0, "Nothing scored.");
            var everything = string.Join(" | ", logger.Lines.Select(l => l.Message));
            Assert.IsTrue(logger.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Error && l.Message.Contains("HTTP 503")), everything);
            Assert.IsFalse(everything.Contains(sentinel), everything);
        }

        private static RecordingTextAnalyticsClient FailingAt(string stage, Func<Exception> failure)
        {
            var service = new RecordingTextAnalyticsClient();
            if (stage == RecordingTextAnalyticsClient.Detect)
            {
                service.DetectionFailuresLeft = 1;
                service.DetectionFailure = failure;
            }
            else
            {
                service.SentimentFailure = failure;
            }
            return service;
        }

        private static WebJob.Office365ActivityImporter.Engine.Entities.MessageCognitiveStats ChatStats(IEnumerable<TextAnalysisResult<object>> results) =>
            WebJob.Office365ActivityImporter.Engine.Graph.Teams.CognitiveHelper.BuildChatStats(
                new WebJob.Office365ActivityImporter.Engine.Graph.Teams.TeamsCognitiveExtensions.TeamsMessagesCognitiveStats
                {
                    SentimentAndLanguages = results.Select(r => r.CognitiveStat).ToList(),
                },
                new WebJob.Office365ActivityImporter.Engine.Graph.Teams.ChannelWithReactions(), new DateTime(2026, 1, 1));

        [TestMethod]
        public async Task TeamsSentiment_IsNotRequested_ForADocumentDetectionRejected()
        {
            var service = new RecordingTextAnalyticsClient { Detection = text => text.EndsWith("two") ? null : Tuple.Create("English", "en") };
            var logger = new CapturingLogger();
            var samples = new[]
            {
                new TextAnalysisSample<object> { Id = "a", Text = TenantText + " one", Parent = new object() },
                new TextAnalysisSample<object> { Id = "b", Text = TenantText + " two", Parent = new object() },
            };

            var results = await samples.GetCognitiveDataStats(new CognitiveServicesClient(service), logger);

            CollectionAssert.AreEqual(new[] { "a" }, service.Sent(RecordingTextAnalyticsClient.Sentiment).Select(d => d.Id).ToList(),
                "Its sentiment would be thrown away, and the call is billed.");
            Assert.AreEqual(1, results.Count);
            var everything = string.Join(" | ", logger.Lines.Select(l => l.Message));
            Assert.IsTrue(logger.Lines.Any(l => l.Message.Contains("document b") && l.Message.Contains("InvalidDocument")), everything);
            Assert.IsFalse(everything.Contains(TenantText), "The text was logged: " + everything);
        }

        [TestMethod]
        public async Task TeamsSentiment_AsksTheServiceNotToKeepTheText()
        {
            var service = new RecordingTextAnalyticsClient();
            var samples = new[] { new TextAnalysisSample<object> { Id = "a", Text = TenantText, Parent = new object() } };

            await samples.GetCognitiveDataStats(new CognitiveServicesClient(service), new CapturingLogger());

            // Unless asked not to, the service keeps each request's text for 48 hours for troubleshooting.
            Assert.AreEqual(true, service.Sent(RecordingTextAnalyticsClient.Detect).Single().DisableServiceLogs);
            Assert.AreEqual(true, service.Sent(RecordingTextAnalyticsClient.Sentiment).Single().DisableServiceLogs);
        }

        [TestMethod]
        public async Task TeamsSentiment_WhenTheServiceFails_LogsItsStatusAndCode_NotItsMessage()
        {
            const string sentinel = "Contoso sentinel message text";
            var service = new RecordingTextAnalyticsClient
            {
                DetectionFailuresLeft = 1,
                DetectionFailure = () => new RequestFailedException(503, "The service answered: " + sentinel),
            };
            var logger = new CapturingLogger();
            var samples = new[] { new TextAnalysisSample<object> { Id = "a", Text = TenantText, Parent = new object() } };

            await samples.GetCognitiveDataStats(new CognitiveServicesClient(service), logger);

            var everything = string.Join(" | ", logger.Lines.Select(l => l.Message));
            Assert.IsTrue(logger.Lines.Any(l => l.Message.Contains("Couldn't detect languages") && l.Message.Contains("HTTP 503")), everything);
            Assert.IsFalse(everything.Contains(sentinel),
                "A RequestFailedException's message carries the service's response, so it is never logged: " + everything);
        }

        /// <summary>
        /// A failed Teams key phrase call fails that Team's save, and the Teams importer logs the message and the
        /// exception it catches. Neither may carry the service's response, or the text the call failed on.
        /// </summary>
        [TestMethod]
        public async Task TeamsKeyPhrases_WhenTheServiceFails_EscapeWithItsStatusAndCodeOnly()
        {
            const string sentinel = "Contoso sentinel message text";
            var service = new RecordingTextAnalyticsClient
            {
                KeyPhraseFailure = () => new RequestFailedException(400, "The service answered: " + sentinel, "InvalidArgument", new Exception(sentinel)),
            };

            var ex = await Assert.ThrowsAsync<CognitiveCallFailedException>(() => ExtractTeamsKeyPhrases(service));

            Assert.IsFalse(ex.Message.Contains(sentinel), ex.Message);
            Assert.IsFalse(ex.ToString().Contains(sentinel), ex.ToString());
            Assert.IsNull(ex.InnerException, "The original's message carries the service's response.");
            StringAssert.Contains(ex.Message, "HTTP 400");
            StringAssert.Contains(ex.Message, "InvalidArgument");
            Assert.AreEqual(400, ex.Status);
            Assert.AreEqual("InvalidArgument", ex.ErrorCode);
        }

        [TestMethod]
        public async Task TeamsKeyPhrases_WhenAnythingElseFails_EscapeWithItsTypeOnly()
        {
            const string sentinel = "Contoso sentinel message text";
            var service = new RecordingTextAnalyticsClient { KeyPhraseFailure = () => new InvalidOperationException("Failed on: " + sentinel) };

            var ex = await Assert.ThrowsAsync<CognitiveCallFailedException>(() => ExtractTeamsKeyPhrases(service));

            StringAssert.Contains(ex.Message, nameof(InvalidOperationException));
            Assert.IsFalse(ex.ToString().Contains(sentinel), ex.ToString());
            Assert.IsNull(ex.InnerException);
            Assert.IsNull(ex.Status);
        }

        /// <summary>The Teams crawl tells a stop from a timeout by the exception's type, so a cancellation is not replaced.</summary>
        [DataTestMethod]
        [DataRow(typeof(OperationCanceledException))]
        [DataRow(typeof(TaskCanceledException))]
        public async Task TeamsKeyPhrases_WhenCancelled_PassTheSameExceptionThrough(Type cancellation)
        {
            var thrown = (Exception)Activator.CreateInstance(cancellation);
            var service = new RecordingTextAnalyticsClient { KeyPhraseFailure = () => thrown };

            var ex = await Assert.ThrowsAsync<OperationCanceledException>(() => ExtractTeamsKeyPhrases(service));

            Assert.AreSame(thrown, ex);
        }

        [TestMethod]
        public async Task TeamsKeyPhrases_AskTheServiceNotToKeepTheText()
        {
            var service = new RecordingTextAnalyticsClient();

            var results = await ExtractTeamsKeyPhrases(service);

            Assert.AreEqual(1, results.Count);
            Assert.AreEqual(true, service.Sent(RecordingTextAnalyticsClient.KeyPhrases).Single().DisableServiceLogs);
        }

        [DataTestMethod]
        [DataRow("es", "es", true)]
        [DataRow("zh_chs", "zh-hans", true)]
        [DataRow("(Unknown)", null, true)]
        [DataRow(null, null, false)]
        public async Task TeamsKeyPhrases_ReusesDetectionAndKeepsTheDefaultWhenLanguageIsUnavailable(
            string detectedCode, string expectedLanguage, bool scored)
        {
            var service = new RecordingTextAnalyticsClient
            {
                Detection = _ => detectedCode == null ? null : Tuple.Create("Synthetic detected language", detectedCode),
            };
            var message = TeamsMessage("Gracias por las previsiones de Contoso");

            var (stats, _) = await message.LoadCognitiveStatsFromCacheOrAI(
                new CognitiveServicesClient(service), new CapturingLogger(), new ChannelWithReactions());

            Assert.AreEqual(1, service.Calls(RecordingTextAnalyticsClient.Detect), "Do not buy a second detection for phrases.");
            var phrase = service.Sent(RecordingTextAnalyticsClient.KeyPhrases).Single();
            Assert.AreEqual(message.Id, phrase.Id);
            Assert.AreEqual(expectedLanguage, phrase.Language);
            Assert.AreEqual(true, phrase.DisableServiceLogs);
            Assert.AreEqual(1, stats.KeyWords["contoso forecast"]);
            Assert.AreEqual(scored ? 1 : 0, service.Calls(RecordingTextAnalyticsClient.Sentiment),
                "Only key phrases retain their default-language fallback when detection rejected the document.");
        }

        [TestMethod]
        public async Task TeamsKeyPhrases_UnsupportedLanguageIsCountedWithoutRetryOrDroppingSentiment()
        {
            var service = new RecordingTextAnalyticsClient { Detection = _ => Tuple.Create("Synthetic language", "zz") };
            service.UnsupportedKeyPhraseLanguages.Add("zz");
            var logger = new CapturingLogger();
            var message = TeamsMessage(TenantText);
            var client = new CognitiveServicesClient(service);
            var channel = new ChannelWithReactions();

            var (stats, _) = await message.LoadCognitiveStatsFromCacheOrAI(client, logger, channel);
            var (_, fromCache) = await message.LoadCognitiveStatsFromCacheOrAI(client, logger, channel);

            Assert.AreEqual(0, stats.KeyWords.Count);
            Assert.AreEqual(1d, stats.Sentiment);
            Assert.IsTrue(fromCache);
            Assert.AreEqual(1, service.Calls(RecordingTextAnalyticsClient.KeyPhrases));
            Assert.IsTrue(logger.Lines.Any(l => l.Message.Contains("1 message(s) left without phrases")));
            Assert.IsFalse(logger.Lines.Any(l => l.Message.Contains(TenantText)));
        }

        private static ChatMessage TeamsMessage(string text) => new ChatMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            CreatedDateTime = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            Body = new ItemBody { Content = text, ContentType = BodyType.Text },
        };

        private static Task<List<ExtractKeyPhrasesResult>> ExtractTeamsKeyPhrases(RecordingTextAnalyticsClient service) =>
            TeamsCognitiveExtensions.ExtractKeyPhrasesAsync(
                new CognitiveServicesClient(service), new List<TextDocumentInput> { new TextDocumentInput("msg", TenantText) });

        /// <summary>Detects English for every document except "b", and rejects document "a" in sentiment analysis.</summary>
        private sealed class RejectingTextAnalyticsClient : TextAnalyticsClient
        {
            public Action<string, CancellationToken> OnRequest { get; set; }

            public override Task<Response<DetectLanguageResultCollection>> DetectLanguageBatchAsync(
                IEnumerable<DetectLanguageInput> documents, TextAnalyticsRequestOptions options = null, CancellationToken cancellationToken = default)
            {
                OnRequest?.Invoke("language", cancellationToken);
                var results = documents.Select(d => d.Id == "b"
                    ? TextAnalyticsModelFactory.DetectLanguageResult(d.Id, Error("UnsupportedLanguageCode"))
                    : TextAnalyticsModelFactory.DetectLanguageResult(d.Id, TextAnalyticsModelFactory.TextDocumentStatistics(d.Text.Length, 1),
                        TextAnalyticsModelFactory.DetectedLanguage("English", "en", 1.0, new List<TextAnalyticsWarning>()))).ToList();
                return Task.FromResult(Response.FromValue(
                    TextAnalyticsModelFactory.DetectLanguageResultCollection(results, Batch(results.Count), "test"), new StubResponse()));
            }

            public override Task<Response<AnalyzeSentimentResultCollection>> AnalyzeSentimentBatchAsync(
                IEnumerable<TextDocumentInput> documents, AnalyzeSentimentOptions options = null, CancellationToken cancellationToken = default) =>
                Sentiment(documents, cancellationToken);

            public override Task<Response<AnalyzeSentimentResultCollection>> AnalyzeSentimentBatchAsync(
                IEnumerable<TextDocumentInput> documents, TextAnalyticsRequestOptions options, CancellationToken cancellationToken = default) =>
                Sentiment(documents, cancellationToken);

            private Task<Response<AnalyzeSentimentResultCollection>> Sentiment(IEnumerable<TextDocumentInput> documents, CancellationToken cancellationToken)
            {
                OnRequest?.Invoke("sentiment", cancellationToken);
                var results = documents.Select(d => d.Id == "a"
                    ? TextAnalyticsModelFactory.AnalyzeSentimentResult(d.Id, Error("InvalidDocument"))
                    : TextAnalyticsModelFactory.AnalyzeSentimentResult(d.Id, TextAnalyticsModelFactory.TextDocumentStatistics(d.Text.Length, 1),
                        TextAnalyticsModelFactory.DocumentSentiment(TextSentiment.Neutral, 0.1, 0.8, 0.1, new List<SentenceSentiment>(), new List<TextAnalyticsWarning>()))).ToList();
                return Task.FromResult(Response.FromValue(
                    TextAnalyticsModelFactory.AnalyzeSentimentResultCollection(results, Batch(results.Count), "test"), new StubResponse()));
            }

            private static TextAnalyticsError Error(string code) => TextAnalyticsModelFactory.TextAnalyticsError(code, "Rejected by the service.", null);

            private static TextDocumentBatchStatistics Batch(int count) => TextAnalyticsModelFactory.TextDocumentBatchStatistics(count, count, 0, count);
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
