extern alias AnalyticsWeb;

using Common.Entities;
using Common.Entities.Config;
using Common.Entities.ConversationContent;
using Common.Entities.Entities.Copilot;
using DataUtils;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory;
using Coverage = AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent.ConversationContentCoverage;
using CoverageReasons = AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent.ConversationCoverageReasons;
using ResultStates = AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent.ConversationResultStates;
using static Tests.UnitTests.LocalDbTestSql;

namespace Tests.UnitTests
{
    /// <summary>
    /// Conversation content capture (milestone 27): how a Graph message becomes the stored original and the text a reader
    /// or the summary model sees, the forward-only policy, summaries, failures as capture gaps, the per-chunk memory cap,
    /// and an end-to-end import through the governed procedures. Every message here is synthetic.
    /// </summary>
    [TestClass]
    public class ConversationContentCaptureTests
    {
        private const string ZeroGuid = "00000000-0000-0000-0000-000000000000";
        private static readonly DateTime Epoch = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
        /// <summary>The importer's user scope purge fence when no purge runs; without it the importer would read the test
        /// configuration's durable state.</summary>
        private static readonly Func<DateTime, CancellationToken, Task<bool>> NoScopePurge = (since, token) => Task.FromResult(false);

        #region The stored original and its plain text

        /// <summary>
        /// The shape of the Microsoft 365 Copilot Chat response in the Graph v1.0 getAllEnterpriseInteractions example: a
        /// body that is only an attachment marker, and the answer in an inline Adaptive Card. Storing the body alone would
        /// store the marker and lose the answer.
        /// </summary>
        [TestMethod]
        public void Rendering_ChatResponse_KeepsTheInlineCard_AndReadsTheAnswerFromIt()
        {
            var interaction = ChatResponseShape("Contoso synthetic answer about the Q3 plan.");

            var original = ConversationContentRendering.BuildOriginal(interaction.Body.ContentType, interaction.Body.Content, interaction.Attachments);

            Assert.AreEqual(ConversationContentFormat.Envelope, original.Format);
            var envelope = JObject.Parse(original.Text);
            Assert.AreEqual(1, (int)envelope["v"]);
            Assert.AreEqual(ZeroGuid, (string)envelope["attachments"][0]["attachmentId"]);
            Assert.IsNull(envelope["attachments"][0]["contentUrl"], "Only inline content is stored.");
            var text = ConversationContentRendering.ToPlainText(original.Format, original.Text);
            Assert.AreEqual("Contoso synthetic answer about the Q3 plan.", text,
                "The MessageTextField TextBlock is the answer; the card's other TextBlocks are not.");
        }

        [TestMethod]
        public void Rendering_CardWithoutMessageTextField_JoinsItsTextBlocks()
        {
            var card = new JObject
            {
                ["type"] = "AdaptiveCard",
                ["body"] = new JArray
                {
                    new JObject { ["type"] = "TextBlock", ["text"] = "Contoso first" },
                    new JObject { ["type"] = "Container", ["items"] = new JArray { new JObject { ["type"] = "TextBlock", ["text"] = "Contoso second" } } }
                }
            };
            Assert.AreEqual("Contoso first\n\nContoso second",
                ConversationContentRendering.AttachmentText(ConversationContentRendering.AdaptiveCardContentType, card.ToString()));
        }

        /// <summary>The Teams example's shape: a text answer with a reference attachment, which is never fetched or stored.</summary>
        [TestMethod]
        public void Rendering_ReferenceAttachment_IsNeverStored()
        {
            var attachments = new List<JToken>
            {
                JObject.FromObject(new { attachmentId = ZeroGuid, contentType = "reference", contentUrl = "https://contoso.sharepoint.com/sites/synthetic/plan.docx", name = "plan.docx", content = (string)null })
            };

            var original = ConversationContentRendering.BuildOriginal("text", "Contoso synthetic reply.", attachments);

            Assert.AreEqual(ConversationContentFormat.Text, original.Format);
            Assert.AreEqual("Contoso synthetic reply.", original.Text);
        }

        [TestMethod]
        public void Rendering_Html_BecomesText_AndIsNeverRendered()
        {
            var text = ConversationContentRendering.ToPlainText(ConversationContentFormat.Html,
                "<p>Contoso <b>plan</b> &amp; budget</p><script>alert('x')</script><ul><li>One</li><li>Two</li></ul>");

            Assert.AreEqual("Contoso plan & budget\n- One\n- Two", text);
        }

        /// <summary>Code pasted into a prompt keeps its spacing and indentation; only line endings and blank ends change.</summary>
        [TestMethod]
        public void Rendering_Text_KeepsSpacingAndIndentation()
        {
            var text = ConversationContentRendering.ToPlainText(ConversationContentFormat.Text,
                "\r\n  \r\n    if (contoso)\r\n    {\r\n        total  =  1;\t// synthetic\r\n    }\r\n\r\n\r\n\r\nEnd  \r\n");

            Assert.AreEqual("    if (contoso)\n    {\n        total  =  1;\t// synthetic\n    }\n\n\n\nEnd", text);
        }

        /// <summary>A body can name one attachment more than once; its text is shown once, at the first marker.</summary>
        [TestMethod]
        public void Rendering_RepeatedMarker_ShowsTheAttachmentOnce()
        {
            var marker = $"<attachment id=\"{ZeroGuid}\"></attachment>";
            var attachments = new List<JToken>
            {
                JObject.FromObject(new { attachmentId = ZeroGuid, contentType = "text", content = "Contoso synthetic attachment" })
            };
            var original = ConversationContentRendering.BuildOriginal("text", $"Before {marker} between {marker} after", attachments);

            Assert.AreEqual(ConversationContentFormat.Envelope, original.Format);
            Assert.AreEqual("Before Contoso synthetic attachment between after",
                ConversationContentRendering.ToPlainText(original.Format, original.Text));
        }

        /// <summary>
        /// A person can type attachment syntax into a prompt. No attachment of the message has that id, so it is text and is
        /// kept, with the prompt's spacing, as in a Text original.
        /// </summary>
        [TestMethod]
        public void Rendering_TypedMarkerInAPlainPrompt_IsKept()
        {
            const string prompt = "  Explain this Contoso template line:\n    <attachment id=\"example\"/>  and <attachment id=\"other\"></attachment>";

            var original = ConversationContentRendering.BuildOriginal("text", prompt, null);

            Assert.AreEqual(ConversationContentFormat.Envelope, original.Format,
                "A body with marker syntax is stored with the evidence of which ids are attachments.");
            Assert.AreEqual(prompt, ConversationContentRendering.ToPlainText(original.Format, original.Text));
            Assert.AreEqual("a <attachment id=\"example\"/> b",
                ConversationContentRendering.ToPlainText(ConversationContentFormat.Text, "a <attachment id=\"example\"/> b"),
                "A Text original has no markers by construction, so it is rendered as it is.");
        }

        /// <summary>A reference attachment (a file, never fetched) is stored as its id only, and its marker is dropped.</summary>
        [TestMethod]
        public void Rendering_ReferenceAttachmentMarker_IsDropped_AndOnlyItsIdIsStored()
        {
            var attachments = new List<JToken>
            {
                JObject.FromObject(new { attachmentId = ZeroGuid, contentType = "reference", contentUrl = "https://contoso.sharepoint.com/sites/synthetic/plan.docx", name = "plan.docx", content = (string)null })
            };

            var original = ConversationContentRendering.BuildOriginal("text", $"Summarise <attachment id=\"{ZeroGuid}\"></attachment> for the Contoso board.", attachments);

            Assert.AreEqual(ConversationContentFormat.Envelope, original.Format);
            var envelope = JObject.Parse(original.Text);
            CollectionAssert.AreEqual(new[] { ZeroGuid }, envelope["references"].Select(t => (string)t).ToArray());
            Assert.AreEqual(0, ((JArray)envelope["attachments"]).Count);
            Assert.IsFalse(original.Text.Contains("plan.docx") || original.Text.Contains("sharepoint"), "Never a name or a URL.");
            Assert.AreEqual("Summarise for the Contoso board.", ConversationContentRendering.ToPlainText(original.Format, original.Text));
        }

        /// <summary>One body with all three kinds: an inline attachment's marker (twice), a reference's, and typed syntax.</summary>
        [TestMethod]
        public void Rendering_InlineReferenceAndTypedMarkers_EachKeepTheirMeaning()
        {
            const string inlineId = "00000000-0000-0000-0000-000000000001";
            const string referenceId = "00000000-0000-0000-0000-000000000002";
            var attachments = new List<JToken>
            {
                JObject.FromObject(new { attachmentId = inlineId, contentType = "text", content = "Contoso inline" }),
                JObject.FromObject(new { attachmentId = referenceId, contentType = "reference", contentUrl = "https://contoso.example/synthetic", content = (string)null })
            };
            var body = $"A <attachment id=\"{inlineId}\"></attachment> B <attachment id=\"{referenceId}\"></attachment> C " +
                       $"<attachment id=\"{inlineId}\"/> D <attachment id=\"typed\"/>";

            var original = ConversationContentRendering.BuildOriginal("text", body, attachments);

            Assert.AreEqual("A Contoso inline B C D <attachment id=\"typed\"/>",
                ConversationContentRendering.ToPlainText(original.Format, original.Text),
                "The inline text appears once, the reference's marker goes, and the typed syntax stays.");
        }

        /// <summary>In an HTML body, typed marker syntax arrives escaped. With no attachment of that id, it is decoded and kept.</summary>
        [TestMethod]
        public void Rendering_HtmlEscapedTypedMarker_IsDecodedAndKept()
        {
            var original = ConversationContentRendering.BuildOriginal("html",
                "<p>Type &lt;attachment id=&quot;example&quot;/&gt; in the Contoso template.</p>", null);

            Assert.AreEqual(ConversationContentFormat.Envelope, original.Format);
            Assert.AreEqual("Type <attachment id=\"example\"/> in the Contoso template.",
                ConversationContentRendering.ToPlainText(original.Format, original.Text));
        }

        /// <summary>F7: in an HTML body, a raw marker no attachment of the message has is kept as literal text, as the
        /// escaped form is, not stripped as markup.</summary>
        [TestMethod]
        public void Rendering_HtmlRawUnknownMarker_IsKeptAsLiteralText()
        {
            var attachments = new List<JToken>
            {
                JObject.FromObject(new { attachmentId = ZeroGuid, contentType = "text", content = "Contoso inline" })
            };
            var original = ConversationContentRendering.BuildOriginal("html",
                $"<p>See <attachment id=\"{ZeroGuid}\"></attachment> and type <attachment id=\"example\"/> in the Contoso template.</p>", attachments);

            Assert.AreEqual(ConversationContentFormat.Envelope, original.Format);
            Assert.AreEqual("See Contoso inline and type <attachment id=\"example\"/> in the Contoso template.",
                ConversationContentRendering.ToPlainText(original.Format, original.Text));
        }

        /// <summary>F7: an attachment with empty or blank content is a reference: its id is kept, and its name never is.</summary>
        [TestMethod]
        public void Rendering_AttachmentWithBlankContent_IsAReference_AndItsNameIsNeverStored()
        {
            const string emptyId = "00000000-0000-0000-0000-000000000003";
            const string blankId = "00000000-0000-0000-0000-000000000004";
            var attachments = new List<JToken>
            {
                JObject.FromObject(new { attachmentId = emptyId, contentType = "text", name = "Contoso synthetic name one.docx", content = "" }),
                JObject.FromObject(new { attachmentId = blankId, contentType = "text", name = "Contoso synthetic name two.docx", content = " \n " })
            };

            var original = ConversationContentRendering.BuildOriginal("text",
                $"Compare <attachment id=\"{emptyId}\"></attachment> with <attachment id=\"{blankId}\"></attachment> today.", attachments);

            Assert.AreEqual(ConversationContentFormat.Envelope, original.Format);
            var envelope = JObject.Parse(original.Text);
            CollectionAssert.AreEqual(new[] { emptyId, blankId }, envelope["references"].Select(t => (string)t).ToArray());
            Assert.AreEqual(0, ((JArray)envelope["attachments"]).Count);
            Assert.IsFalse(original.Text.Contains("synthetic name"), "Never the name of an attachment without content.");
            Assert.AreEqual("Compare with today.", ConversationContentRendering.ToPlainText(original.Format, original.Text));
        }

        [TestMethod]
        public void Codec_IsGzipOfUtf16_SoSqlDecompressCanReadIt()
        {
            const string text = "Contoso synthetic Καλημέρα 😀";
            var compressed = ConversationContentCodec.Compress(text);

            Assert.AreEqual(0x1f, compressed[0]);
            Assert.AreEqual(0x8b, compressed[1], "DECOMPRESS reads GZIP.");
            Assert.AreEqual(text, ConversationContentCodec.Decompress(compressed));
        }

        #endregion

        #region Settings, batching and the summary model

        [TestMethod]
        public void Settings_AreOffByDefault_AndInvalidValuesFallBackToTheirDefaults()
        {
            var defaults = ConversationContentSettings.Read(_ => null);
            Assert.IsFalse(defaults.FullCaptureEnabled);
            Assert.IsFalse(defaults.SummariesEnabled);
            Assert.AreEqual(30, defaults.RetentionDays);
            Assert.AreEqual(365, defaults.AuditRetentionDays);
            Assert.AreEqual(1000, defaults.SummariesMaxPerCycle);
            Assert.IsNull(defaults.ExpiryBudgetSeconds, "Not set, the expiry budget is automatic.");
            Assert.AreEqual(600, defaults.SummariesBudgetSeconds);
            Assert.IsFalse(defaults.SummaryModelConfigured);
            Assert.AreEqual(0, defaults.InvalidSettings.Count);

            var values = new Dictionary<string, string>
            {
                [ConversationContentSettings.RetentionDaysName] = "0",
                [ConversationContentSettings.AuditRetentionDaysName] = "10",
                [ConversationContentSettings.SummariesBudgetSecondsName] = "5",
                [ConversationContentSettings.ExpiryBudgetSecondsName] = "5",
                [ConversationContentSettings.SummaryEndpointName] = "http://contoso.openai.azure.com/",
                [ConversationContentSettings.SummaryDeploymentName] = "contoso-summary",
            };
            var invalid = ConversationContentSettings.Read(name => values.TryGetValue(name, out var v) ? v : null);
            Assert.AreEqual(30, invalid.RetentionDays);
            Assert.AreEqual(365, invalid.AuditRetentionDays);
            Assert.AreEqual(600, invalid.SummariesBudgetSeconds);
            Assert.IsNull(invalid.ExpiryBudgetSeconds, "An invalid expiry budget falls back to the automatic one.");
            Assert.IsFalse(invalid.SummaryModelConfigured, "Only an https endpoint is used.");
            CollectionAssert.IsSubsetOf(new[] { ConversationContentSettings.RetentionDaysName, ConversationContentSettings.AuditRetentionDaysName,
                ConversationContentSettings.SummariesBudgetSecondsName, ConversationContentSettings.ExpiryBudgetSecondsName }, invalid.InvalidSettings.ToList());

            values[ConversationContentSettings.AuditRetentionDaysName] = "0";
            values[ConversationContentSettings.SummaryEndpointName] = "https://contoso.openai.azure.com/";
            values[ConversationContentSettings.ExpiryBudgetSecondsName] = "300";
            var forever = ConversationContentSettings.Read(name => values.TryGetValue(name, out var v) ? v : null);
            Assert.AreEqual(0, forever.AuditRetentionDays, "0 keeps the access audit for ever.");
            Assert.IsTrue(forever.SummaryModelConfigured);
            Assert.AreEqual(300, forever.ExpiryBudgetSeconds);
        }

        /// <summary>
        /// A fixed two minutes a cycle deletes about 400,000 rows, less than a large tenant writes in a day once cycles are
        /// hours apart, so content would be kept past its retention period (performance gate, #968). Unset, the budget is a
        /// tenth of the time since the previous run, between two minutes and an hour. Set, it is a fixed cap.
        /// </summary>
        [TestMethod]
        public void ExpiryBudget_IsATenthOfTheTimeSinceThePreviousRun_UnlessSetExplicitly()
        {
            Assert.AreEqual(120, ConversationContentSettings.ExpiryBudget(null, null).TotalSeconds, "First run after a start.");
            Assert.AreEqual(1440, ConversationContentSettings.ExpiryBudget(null, TimeSpan.FromHours(4)).TotalSeconds);
            Assert.AreEqual(3600, ConversationContentSettings.ExpiryBudget(null, TimeSpan.FromHours(48)).TotalSeconds, "Capped at an hour.");
            Assert.AreEqual(120, ConversationContentSettings.ExpiryBudget(null, TimeSpan.FromMinutes(10)).TotalSeconds, "Never below two minutes.");

            Assert.AreEqual(300, ConversationContentSettings.ExpiryBudget(300, null).TotalSeconds);
            Assert.AreEqual(300, ConversationContentSettings.ExpiryBudget(300, TimeSpan.FromMinutes(10)).TotalSeconds);
            Assert.AreEqual(300, ConversationContentSettings.ExpiryBudget(300, TimeSpan.FromHours(48)).TotalSeconds, "A set budget is a fixed cap.");
        }

        /// <summary>
        /// Content and the access audit expire separately: content that can't be expired this cycle (a time-out, a blocker)
        /// must not keep the audit past its retention period too, and the line says which part failed.
        /// </summary>
        [TestMethod]
        public async Task Expiry_AuditStillExpiresWhenContentExpiryFails()
        {
            var auditBatches = 0;
            var outcome = await ConversationContentMaintenance.ExpireAsync(
                _ => throw new TimeoutException(),
                _ =>
                {
                    auditBatches++;
                    return Task.FromResult(new ConversationAuditExpiryBatch { Deleted = 7, MoreRemaining = auditBatches < 2 });
                },
                System.Diagnostics.Stopwatch.StartNew(), TimeSpan.FromMinutes(2), CancellationToken.None);

            Assert.AreEqual("timeout", outcome.ContentFailure);
            Assert.IsNull(outcome.AuditFailure);
            Assert.AreEqual(2, auditBatches);
            Assert.AreEqual(14, outcome.Audit);
            Assert.AreEqual("content expiry failed (timeout)", outcome.FailureText);

            var contentBatches = 0;
            outcome = await ConversationContentMaintenance.ExpireAsync(
                _ =>
                {
                    contentBatches++;
                    return Task.FromResult(new ConversationContentExpiryBatch { BodiesDeleted = 3, SummariesDeleted = 2, GapsDeleted = 1 });
                },
                _ => throw new InvalidOperationException("Contoso synthetic"),
                System.Diagnostics.Stopwatch.StartNew(), TimeSpan.FromMinutes(2), CancellationToken.None);

            Assert.AreEqual(1, contentBatches);
            Assert.AreEqual(3, outcome.Bodies);
            Assert.IsNull(outcome.ContentFailure);
            Assert.IsFalse(outcome.ContentStoppedAtBudget, "Content finished, so its budget did not stop it.");
            Assert.AreEqual("access audit expiry failed (unexpected)", outcome.FailureText, "A classification, never the message.");
        }

        /// <summary>
        /// A batch that leaves more to delete, then a failure well before the deadline: the line reports the failure, not a
        /// time budget that was never reached, so an operator is not sent to raise a budget that did not stop anything.
        /// </summary>
        [TestMethod]
        public async Task Expiry_AFailureAfterAFullBatch_IsReportedAsTheFailure_NotTheBudget()
        {
            int contentBatches = 0, auditBatches = 0;
            var outcome = await ConversationContentMaintenance.ExpireAsync(
                _ =>
                {
                    if (++contentBatches == 1) return Task.FromResult(new ConversationContentExpiryBatch { BodiesDeleted = 5, MoreRemaining = true });
                    throw new TimeoutException();
                },
                _ =>
                {
                    if (++auditBatches == 1) return Task.FromResult(new ConversationAuditExpiryBatch { Deleted = 4, MoreRemaining = true });
                    throw new InvalidOperationException("Contoso synthetic");
                },
                System.Diagnostics.Stopwatch.StartNew(), TimeSpan.FromMinutes(2), CancellationToken.None);

            Assert.AreEqual("timeout", outcome.ContentFailure);
            Assert.AreEqual("unexpected", outcome.AuditFailure);
            Assert.AreEqual(5, outcome.Bodies);
            Assert.AreEqual(4, outcome.Audit);
            Assert.IsFalse(outcome.ContentStoppedAtBudget || outcome.AuditStoppedAtBudget || outcome.StoppedByShutdown,
                "Both loops ended through a failure, not the deadline or a shutdown.");
            Assert.AreEqual("", outcome.StopText, "A failure is reported only as the failure, never as the time budget too.");
            Assert.AreEqual("content expiry failed (timeout) and access audit expiry failed (unexpected)", outcome.FailureText);
        }

        /// <summary>The importer shutting down between batches is said to be a shutdown, not the time budget.</summary>
        [TestMethod]
        public async Task Expiry_AShutdownBetweenBatches_IsNotReportedAsTheBudget()
        {
            using (var shutdown = new CancellationTokenSource())
            {
                var contentBatches = 0;
                var outcome = await ConversationContentMaintenance.ExpireAsync(
                    _ =>
                    {
                        contentBatches++;
                        shutdown.Cancel();
                        return Task.FromResult(new ConversationContentExpiryBatch { BodiesDeleted = 3, MoreRemaining = true });
                    },
                    null, System.Diagnostics.Stopwatch.StartNew(), TimeSpan.FromMinutes(2), shutdown.Token);

                Assert.AreEqual(1, contentBatches);
                Assert.IsTrue(outcome.StoppedByShutdown);
                Assert.IsFalse(outcome.ContentStoppedAtBudget, "The deadline was minutes away.");
                Assert.IsFalse(outcome.Failed);
                StringAssert.Contains(outcome.StopText, "shutting down");
                Assert.IsFalse(outcome.StopText.Contains("time budget"), $"A shutdown is not the time budget: '{outcome.StopText}'.");
            }
        }

        /// <summary>The audit gets one batch a cycle even when content used the whole budget; content stops at the deadline.</summary>
        [TestMethod]
        public async Task Expiry_StopsAtTheDeadline_ButAlwaysGivesTheAuditOneBatch()
        {
            int contentBatches = 0, auditBatches = 0;
            var outcome = await ConversationContentMaintenance.ExpireAsync(
                _ =>
                {
                    contentBatches++;
                    return Task.FromResult(new ConversationContentExpiryBatch { BodiesDeleted = 1, MoreRemaining = true });
                },
                _ =>
                {
                    auditBatches++;
                    return Task.FromResult(new ConversationAuditExpiryBatch { Deleted = 1, MoreRemaining = true });
                },
                System.Diagnostics.Stopwatch.StartNew(), TimeSpan.Zero, CancellationToken.None);

            Assert.AreEqual(1, contentBatches);
            Assert.AreEqual(1, auditBatches);
            Assert.IsTrue(outcome.ContentRemaining && outcome.AuditRemaining);
            Assert.IsFalse(outcome.Failed);
            Assert.IsTrue(outcome.ContentStoppedAtBudget && outcome.AuditStoppedAtBudget, "The deadline ended both loops.");
            Assert.IsFalse(outcome.StoppedByShutdown);
            Assert.AreEqual(" and stopped at its time budget with more to delete", outcome.StopText);
        }

        /// <summary>
        /// The installer writes what the importer reads; a config with summaries off clears the model so it cannot
        /// be reused by accident; the model's key is never written, so one an administrator set survives; and an
        /// older config file loads with both switches off.
        /// </summary>
        [TestMethod]
        public void InstallerConfig_WritesTheSettingsTheImporterReads_AndOlderConfigsLoadWithContentOff()
        {
            var config = new Common.Entities.Installer.ConversationContentInstallConfig
            {
                FullCaptureEnabled = true,
                SummariesEnabled = true,
                RetentionDays = 14,
                AuditRetentionDays = 0,
                SummariesMaxPerCycle = 250,
                SummaryEndpoint = "https://contoso.openai.azure.com/",
                SummaryDeployment = "contoso-summary"
            };
            var written = config.ToAppSettings();
            Assert.IsFalse(written.ContainsKey(ConversationContentSettings.SummaryKeyName), "The model's key is never installer-managed.");
            var read = ConversationContentSettings.Read(name => written.TryGetValue(name, out var v) ? v : null);
            Assert.IsTrue(read.FullCaptureEnabled && read.SummariesEnabled && read.SummaryModelConfigured);
            Assert.AreEqual(14, read.RetentionDays);
            Assert.AreEqual(0, read.AuditRetentionDays);
            Assert.AreEqual(250, read.SummariesMaxPerCycle);
            Assert.AreEqual(0, read.InvalidSettings.Count);

            config.SummariesEnabled = false;
            written = config.ToAppSettings();
            Assert.AreEqual("", written[ConversationContentSettings.SummaryEndpointName]);
            Assert.AreEqual("", written[ConversationContentSettings.SummaryDeploymentName]);
            Assert.AreEqual("false", written[ConversationContentSettings.SummariesEnabledName]);

            config.SummariesEnabled = true;
            config.SummaryEndpoint = "https://contoso.example/";
            config.RetentionDays = 0;
            var errors = config.GetErrors();
            Assert.IsTrue(errors.Any(e => e.Contains("SummaryEndpoint")));
            Assert.IsTrue(errors.Any(e => e.Contains("RetentionDays")));
            Assert.ThrowsException<InvalidOperationException>(() => config.ToAppSettings());

            var older = JsonConvert.DeserializeObject<Common.Entities.Installer.BaseSolutionInstallConfig>("{}");
            Assert.IsFalse(older.ConversationContent.FullCaptureEnabled || older.ConversationContent.SummariesEnabled);
            Assert.AreEqual("false", older.ConversationContent.ToAppSettings()[ConversationContentSettings.FullCaptureEnabledName]);
            var saved = new Common.Entities.Installer.BaseSolutionInstallConfig();
            saved.ConversationContent.FullCaptureEnabled = true;
            Assert.IsTrue(JsonConvert.DeserializeObject<Common.Entities.Installer.BaseSolutionInstallConfig>(JsonConvert.SerializeObject(saved))
                .ConversationContent.FullCaptureEnabled);
        }

        [TestMethod]
        public void BodyBatches_AreCappedByRowsAndBytes_AndAnOversizedBodyGoesAlone()
        {
            var rows = Enumerable.Range(1, 2500).Select(i => Body(i, 10)).ToList();
            rows.Add(Body(42, 10));
            rows.Add(Body(9000, ConversationContentStore.BodyBatchBytes + 1));

            var batches = ConversationContentStore.BodyBatches(rows).ToList();

            Assert.IsTrue(batches.All(b => b.Count <= ConversationContentStore.BodyBatchRows));
            Assert.IsTrue(batches.Where(b => b.Count > 1).All(b => b.Sum(r => (long)r.Body.Length) <= ConversationContentStore.BodyBatchBytes));
            Assert.AreEqual(2501, batches.Sum(b => b.Count), "A repeated id is sent once.");
            Assert.AreEqual(1, batches.Single(b => b.Any(r => r.InteractionId == 9000)).Count, "An unusually large message is sent on its own, not truncated.");
            CollectionAssert.AreEqual(new[] { 500, 500, 500, 500, 500, 1 }, batches.Select(b => b.Count).ToArray(),
                "Small bodies go in 500-row calls: the call is superlinear in rows, so 1,000-row calls cost more than twice as much.");
        }

        [TestMethod]
        public void BodyBatches_CloseAtTwoMegabytes_SoOneCallNeverHoldsTensOfMegabytes()
        {
            var rows = Enumerable.Range(1, 10).Select(i => Body(i, 600 * 1024)).ToList();

            var batches = ConversationContentStore.BodyBatches(rows).ToList();

            CollectionAssert.AreEqual(new[] { 3, 3, 3, 1 }, batches.Select(b => b.Count).ToArray(),
                "Three 600 KB bodies fit in 2 MB and a fourth does not; an 8 MB cap would have sent all ten in one call.");
            var almostFull = Body(1, ConversationContentStore.BodyBatchBytes - 1);
            almostFull.SearchFilter = ConversationSearchFilter.Create(ConversationContentFormat.Text, "Contoso");
            Assert.AreEqual(2, ConversationContentStore.BodyBatches(new[] { almostFull, Body(2, 1) }).Count(),
                "The sensitive search data travels in the same call and counts towards its limit.");
        }

        [TestMethod]
        public async Task SummaryModel_SendsAPlainBoundedChatCompletion_AndTreatsAContentFilter400AsRefused()
        {
            var handler = new StubHandler();
            var settings = new AppConfig
            {
                ConversationContent = ConversationContentSettings.Read(name =>
                    name == ConversationContentSettings.SummaryEndpointName ? "https://contoso.openai.azure.com/" :
                    name == ConversationContentSettings.SummaryDeploymentName ? "contoso-summary" :
                    name == ConversationContentSettings.SummaryKeyName ? "synthetic-key" : null)
            };
            using (var backend = new AzureFoundryResponseSummaryBackend(settings, new HttpClient(handler)))
            {
                handler.Reply = () => new HttpResponseMessage(HttpStatusCode.BadRequest)
                { Content = new StringContent("{\"error\":{\"code\":\"content_filter\",\"message\":\"synthetic\"}}") };
                Assert.AreEqual("refused", (await backend.SummariseAsync("Contoso synthetic response", CancellationToken.None)).Failure);

                handler.Reply = () => new HttpResponseMessage(HttpStatusCode.BadRequest)
                { Content = new StringContent("{\"error\":{\"code\":\"invalid_request\"}}") };
                Assert.AreEqual("service-failure", (await backend.SummariseAsync("Contoso synthetic response", CancellationToken.None)).Failure);

                handler.Reply = () => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"Contoso   synthetic summary.\"}}]}") };
                var ok = await backend.SummariseAsync(new string('x', AzureFoundryResponseSummaryBackend.MaxInputChars + 500), CancellationToken.None);
                Assert.AreEqual("Contoso synthetic summary.", ok.Summary);
            }

            Assert.AreEqual("https://contoso.openai.azure.com/openai/deployments/contoso-summary/chat/completions?api-version=2024-10-21",
                handler.LastUri.ToString(), "Its own deployment, never the prompt-categorisation one.");
            var request = JObject.Parse(handler.LastBody);
            Assert.IsNull(request["tools"], "A plain chat completion: no tools.");
            Assert.AreEqual(200, (int)request["max_tokens"]);
            Assert.AreEqual(AzureFoundryResponseSummaryBackend.MaxInputChars, ((string)request["messages"][1]["content"]).Length);
        }

        #endregion

        #region Capture

        [TestMethod]
        public async Task Capture_KeepsOnlyMessagesFromTheEpoch_AndStoresThemByTheSavedIds()
        {
            var sink = new FakeSink();
            var capture = NewCapture(sink, bodiesFrom: Epoch);
            var before = Prompt("before", Epoch.AddMinutes(-1), "Contoso synthetic prompt before opt-in");
            var prompt = Prompt("prompt", Epoch.AddMinutes(1), "Contoso synthetic prompt");
            var response = ChatResponseShape("Contoso synthetic answer", "response", Epoch.AddMinutes(2));
            var other = new AiInteraction { Id = "unknown", SessionId = "synthetic-thread", InteractionType = "unknownFutureValue", CreatedDateTime = Epoch.AddMinutes(3), Body = new AiInteractionBody { ContentType = "text", Content = "Contoso synthetic" } };
            var payloads = new[] { before, prompt, response, other };
            var stats = InteractionStatsExtractor.Extract(payloads);

            capture.Collect(payloads, stats);
            var entities = Save(capture, stats, firstId: 100);
            await capture.FlushChunkAsync();

            Assert.AreEqual(2, sink.Bodies.Count, "Only a prompt or response created at or after the epoch is kept.");
            var byId = sink.Bodies.ToDictionary(b => b.InteractionId);
            var promptRow = byId[entities[stats.Single(s => s.GraphInteractionId == "prompt")].ID];
            Assert.AreEqual(ConversationContentFormat.Text, promptRow.Format);
            Assert.AreEqual("Contoso synthetic prompt", ConversationContentCodec.Decompress(promptRow.Body));
            var responseRow = byId[entities[stats.Single(s => s.GraphInteractionId == "response")].ID];
            Assert.AreEqual(ConversationContentFormat.Envelope, responseRow.Format);
            Assert.AreEqual("Contoso synthetic answer", ConversationContentRendering.ToPlainText(responseRow.Format, ConversationContentCodec.Decompress(responseRow.Body)));
            CollectionAssert.AreEqual(ConversationSearchFilter.Create(ConversationContentFormat.Text, "Contoso synthetic answer"),
                responseRow.SearchFilter, "Capture must filter the rendered answer, not its stored envelope.");
            Assert.AreEqual(2, capture.Counters.BodiesCaptured);
            Assert.AreEqual(0, sink.Gaps.Count);
        }

        /// <summary>A long session id and interaction id are matched on their full values, never on a truncated column.</summary>
        [TestMethod]
        public async Task Capture_MatchesPayloadsOnTheirFullIds()
        {
            var sink = new FakeSink();
            var capture = NewCapture(sink, bodiesFrom: Epoch);
            var shared = new string('a', 600);
            var first = Prompt(shared + "-1", Epoch.AddMinutes(1), "Contoso first");
            var second = Prompt(shared + "-2", Epoch.AddMinutes(2), "Contoso second");
            first.SessionId = second.SessionId = new string('s', 600);
            var stats = InteractionStatsExtractor.Extract(new[] { first, second });

            capture.Collect(new[] { first, second }, stats);
            var entities = Save(capture, stats, firstId: 200);
            await capture.FlushChunkAsync();

            Assert.AreEqual("Contoso first", ConversationContentCodec.Decompress(sink.Bodies.Single(b => b.InteractionId == entities[stats[0]].ID).Body));
            Assert.AreEqual("Contoso second", ConversationContentCodec.Decompress(sink.Bodies.Single(b => b.InteractionId == entities[stats[1]].ID).Body));
        }

        [TestMethod]
        public async Task Capture_SummariesOnly_KeepsNoText_AndCountsSummariesRefusalsFailuresAndTheCapSeparately()
        {
            var sink = new FakeSink();
            var model = new FakeSummariser();
            var capture = NewCapture(sink, summariesFrom: Epoch, summariser: model, summaryCap: 4);
            var payloads = new[]
            {
                Prompt("prompt", Epoch.AddMinutes(1), "Contoso synthetic prompt"),
                Response("r1", Epoch.AddMinutes(2), "Contoso summarise me"),
                Response("r2", Epoch.AddMinutes(3), "Contoso refuse me"),
                Response("r3", Epoch.AddMinutes(4), "Contoso fail me"),
                Response("r4", Epoch.AddMinutes(5), "   "),
                Response("r5", Epoch.AddMinutes(6), "Contoso over the cap"),
                Response("old", Epoch.AddMinutes(-6), "Contoso before opt-in"),
            };
            var stats = InteractionStatsExtractor.Extract(payloads);

            capture.Collect(payloads, stats);
            Save(capture, stats, firstId: 300);
            await capture.FlushChunkAsync();

            Assert.AreEqual(0, sink.Bodies.Count, "Summaries do not need full capture, and keep no text.");
            Assert.IsFalse(model.Inputs.Any(i => i.Contains("prompt") || i.Contains("before opt-in")), "Only responses from the epoch are summarised.");
            Assert.IsFalse(model.Inputs.Contains("   "), "An empty response is never sent to the model.");
            Assert.AreEqual(1, sink.Summaries.Count(s => s.Outcome == ResponseSummaryOutcome.Summary && s.Summary == "Contoso synthetic summary."));
            Assert.AreEqual(1, sink.Summaries.Count(s => s.Outcome == ResponseSummaryOutcome.Refused && s.Summary == null));
            Assert.AreEqual(1, sink.Summaries.Count(s => s.Outcome == ResponseSummaryOutcome.NothingToSummarise));
            Assert.IsTrue(sink.Summaries.All(s => s.ModelDeployment == "contoso-summary"));
            Assert.AreEqual(1, capture.Counters.Summarised);
            Assert.AreEqual(1, capture.Counters.Refused);
            Assert.AreEqual(1, capture.Counters.SummariesFailed);
            Assert.AreEqual(1, capture.Counters.SummariesCapped);
            Assert.AreEqual(1, sink.Gaps.Count(g => g.Kind == CaptureGapKind.Summaries && g.Reason == CaptureGapReason.ModelFailed && g.Items == 1));
            Assert.AreEqual(1, sink.Gaps.Count(g => g.Kind == CaptureGapKind.Summaries && g.Reason == CaptureGapReason.NotAttempted && g.Items == 1));
            Assert.AreEqual("summary-service-failure", capture.Counters.LastFailure);
        }

        [TestMethod]
        public async Task Capture_AStorageFailureIsRecordedAsAGap_AndNeverThrows()
        {
            var sink = new FakeSink { BodyFailure = () => new InvalidOperationException("Contoso synthetic text must not be logged") };
            var log = new RecordingLogger();
            var capture = NewCapture(sink, bodiesFrom: Epoch, logger: log);
            var payloads = new[] { Prompt("p1", Epoch.AddMinutes(1), "Contoso synthetic one"), Prompt("p2", Epoch.AddMinutes(9), "Contoso synthetic two") };
            var stats = InteractionStatsExtractor.Extract(payloads);

            capture.Collect(payloads, stats);
            Save(capture, stats, firstId: 400);
            await capture.FlushChunkAsync();
            capture.LogCycle();

            var gap = sink.Gaps.Single();
            Assert.AreEqual(CaptureGapKind.Bodies, gap.Kind);
            Assert.AreEqual(CaptureGapReason.StorageFailed, gap.Reason);
            Assert.AreEqual(2, gap.Items);
            Assert.AreEqual(Epoch.AddMinutes(1), gap.Oldest);
            Assert.AreEqual(Epoch.AddMinutes(9), gap.Newest);
            Assert.AreEqual(2, capture.Counters.BodiesFailed);
            Assert.IsFalse(log.Lines.Any(l => l.Contains("Contoso")), "Neither content nor an exception message is logged.");
            StringAssert.Contains(log.Lines.Last(), "0 bodies captured of 2 offered");
            Assert.IsFalse(capture.PassIncomplete, "A failure recorded as a gap still lets the pass vouch for the period: the gap marks it incomplete.");
        }

        /// <summary>
        /// F1: a message read again and dropped as saved is offered again only for content the database lacks with no gap.
        /// What that stores is counted as restored in the cycle's line; content this cycle can't offer withholds the reads.
        /// </summary>
        [TestMethod]
        public async Task Capture_AMessageReadAgainWithoutItsText_IsStoredAgain_AndCountedAsRestored()
        {
            // Above 2^53, where a number that went through a double would land on its neighbour.
            const long held = 9007199254740993;
            var sink = new FakeSink { TypeOf = id => id == held + 3 ? InteractionTypes.AiResponse : InteractionTypes.UserPrompt };
            sink.Status = new ConversationContentStatus { Installed = true, CallerIsService = true, FullCaptureEnabled = true, FullCaptureSinceUtc = Epoch, RetentionDays = 30 };
            var log = new RecordingLogger();
            var capture = NewCapture(sink, bodiesFrom: Epoch, logger: log);
            var payloads = new[]
            {
                Prompt("held", Epoch.AddMinutes(1), "Contoso synthetic held"),
                Prompt("lost", Epoch.AddMinutes(2), "Contoso synthetic lost"),
                Prompt("new", Epoch.AddMinutes(3), "Contoso synthetic new")
            };
            var stats = InteractionStatsExtractor.Extract(payloads);
            sink.Bodies.Add(Body(held, 4));

            capture.Collect(payloads, stats);
            capture.TrackExisting(held, stats[0]);
            capture.TrackExisting(held + 1, stats[1]);
            Save(capture, new[] { stats[2] }, firstId: held + 2);
            await capture.FlushChunkAsync();
            capture.LogCycle();

            CollectionAssert.AreEquivalent(new[] { held, held + 1 }, sink.ProbeCalls.Single().Select(r => r.InteractionId).ToList(), "Only messages read again are asked about.");
            CollectionAssert.AreEquivalent(new[] { held, held + 1, held + 2 }, sink.Bodies.Select(b => b.InteractionId).ToList(), "The held text is not stored again.");
            Assert.AreEqual("Contoso synthetic lost", ConversationContentCodec.Decompress(sink.Bodies.Single(b => b.InteractionId == held + 1).Body));
            Assert.AreEqual(2, capture.Counters.BodiesCaptured);
            Assert.AreEqual(1, capture.Counters.BodiesRestored);
            StringAssert.Contains(log.Lines.Last(), "messages read again: 1 bodies and 0 summaries restored");
            Assert.IsFalse(capture.PassIncomplete);

            // A response whose summary the database expects, on a cycle that isn't summarising: not offered, so not vouched for.
            sink.Status.SummariesEnabled = true;
            sink.Status.SummariesSinceUtc = Epoch;
            var response = new[] { Response("unsummarised", Epoch.AddMinutes(4), "Contoso synthetic answer") };
            var responseStats = InteractionStatsExtractor.Extract(response);
            sink.Bodies.Add(Body(held + 3, 4));
            capture.Collect(response, responseStats);
            capture.TrackExisting(held + 3, responseStats[0]);
            await capture.FlushChunkAsync();
            await capture.RecordReadsAsync(new[] { ReadOf(1) });

            Assert.AreEqual(0, sink.ReadCalls.Count, "The read is withheld: the response's summary is neither held nor recorded as a gap.");
            Assert.IsTrue(capture.PassIncomplete);
        }

        /// <summary>
        /// A pass tells the store the switches it captured with, so the store can refuse it when they have changed. Content
        /// let go without a gap means the pass can't vouch for what it read: it records nothing and says nothing more.
        /// </summary>
        [TestMethod]
        public async Task RecordPass_SendsTheSwitchesItCapturedWith_AndNothingOnceContentWasLetGoWithoutAGap()
        {
            var sink = new FakeSink();
            var recordedLog = new RecordingLogger();
            using (var capture = NewCapture(sink, bodiesFrom: Epoch, logger: recordedLog))
            {
                Assert.IsTrue(await capture.RecordPassAsync(Epoch.AddDays(1)));
                Assert.AreEqual((Epoch.AddDays(1), true, false), sink.Passes.Single());
                Assert.IsTrue(recordedLog.Lines.Any(l => l.Contains("everyone in scope has been read up to messages created before")));
            }

            sink = new FakeSink
            {
                BodyFailure = () => new InvalidOperationException("Contoso synthetic store failure"),
                GapFailure = () => new InvalidOperationException("Contoso synthetic gap failure")
            };
            var log = new RecordingLogger();
            using (var capture = NewCapture(sink, bodiesFrom: Epoch, logger: log))
            {
                var payloads = new[] { Prompt("p1", Epoch.AddMinutes(1), "Contoso synthetic one") };
                var stats = InteractionStatsExtractor.Extract(payloads);
                capture.Collect(payloads, stats);
                Save(capture, stats, firstId: 450);
                await capture.FlushChunkAsync();

                Assert.IsTrue(capture.PassIncomplete);
                Assert.IsFalse(await capture.RecordPassAsync(Epoch.AddDays(1)));
                Assert.AreEqual(0, sink.Passes.Count, "The store is not asked.");
                Assert.IsFalse(log.Lines.Any(l => l.Contains("everyone in scope has been read")));
            }
        }

        /// <summary>
        /// R16-3: the database declines a pass whose switches differ from its own, one that ends no later than the pass it
        /// already records, or any pass when it records no state, and its answer doesn't say which. The line says the pass
        /// wasn't recorded and what the database requires, without naming a cause.
        /// </summary>
        [TestMethod]
        public async Task RecordPass_WhenTheDatabaseDeclinesIt_SaysItWasNotRecordedWithoutNamingACause()
        {
            var sink = new FakeSink { PassRecorded = false };
            var log = new RecordingLogger();
            using (var capture = NewCapture(sink, bodiesFrom: Epoch, logger: log))
            {
                Assert.IsFalse(await capture.RecordPassAsync(Epoch.AddDays(1)));
                Assert.AreEqual((Epoch.AddDays(1), true, false), sink.Passes.Single(), "The store is asked.");
                Assert.IsTrue(log.Lines.Any(l => l.Contains("the database did not record this pass. It records a pass only when its " +
                    "switches match the ones this cycle captured with, and the pass is the first one recorded or ends later than " +
                    "the one already recorded.")),
                    "The line says the pass wasn't recorded and what the database requires.");
                Assert.IsFalse(log.Lines.Any(l => l.Contains("or a later pass")), "No cause the database's answer can't tell apart.");
                Assert.IsFalse(log.Lines.Any(l => l.Contains("everyone in scope has been read")), "No success line.");
            }
        }

        /// <summary>
        /// Read records are decided per chunk: a chunk that let content go without a gap leaves its people's records alone,
        /// and the next chunk's people are still recorded. The pass as a whole can't vouch for the cycle.
        /// </summary>
        [TestMethod]
        public async Task RecordReads_WithholdsAChunkThatLetContentGo_ButStillRecordsTheNextChunk()
        {
            var sink = new FakeSink
            {
                BodyFailure = () => new InvalidOperationException("Contoso synthetic store failure"),
                GapFailure = () => new InvalidOperationException("Contoso synthetic gap failure")
            };
            var log = new RecordingLogger();
            using (var capture = NewCapture(sink, bodiesFrom: Epoch, logger: log))
            {
                var first = new[] { Prompt("p1", Epoch.AddMinutes(1), "Contoso synthetic one") };
                var stats = InteractionStatsExtractor.Extract(first);
                capture.Collect(first, stats);
                Save(capture, stats, firstId: 700);
                await capture.FlushChunkAsync();
                await capture.RecordReadsAsync(new[] { ReadOf(1) });
                Assert.AreEqual(0, sink.ReadCalls.Count, "The chunk lost content without a gap, so its person's record is left alone.");

                sink.BodyFailure = null;
                sink.GapFailure = null;
                var second = new[] { Prompt("p2", Epoch.AddMinutes(2), "Contoso synthetic two") };
                stats = InteractionStatsExtractor.Extract(second);
                capture.Collect(second, stats);
                Save(capture, stats, firstId: 710);
                await capture.FlushChunkAsync();
                await capture.RecordReadsAsync(new[] { ReadOf(2) });

                var call = sink.ReadCalls.Single();
                CollectionAssert.AreEqual(new[] { 2 }, call.Reads.Select(r => r.UserId).ToList());
                Assert.AreEqual((true, false), (call.FullCapture, call.Summaries), "With the switches it captured with.");
                Assert.IsTrue(capture.PassIncomplete, "The first chunk's loss still keeps the cycle from recording a pass.");
                Assert.AreEqual(1, capture.Counters.ReadsRecorded);
                Assert.AreEqual(1, capture.Counters.ReadsWithheld);
                capture.LogCycle();
                StringAssert.Contains(log.Lines.Last(), "read records: 1 people recorded, 1 withheld;");
            }
        }

        /// <summary>
        /// A read record the database refuses or does not take never fails the import, but no pass is recorded. A failure's
        /// Warning says the database didn't confirm the records, not that they stayed as they were (the write can commit before
        /// the connection drops), and doesn't promise that a later cycle records this cycle's window.
        /// </summary>
        [TestMethod]
        public async Task RecordReads_AFailureOrARecordNotTaken_NeverThrows_AndKeepsTheCycleFromRecordingAPass()
        {
            var sinks = new[]
            {
                new FakeSink { ReadsFailure = () => new TimeoutException() },
                new FakeSink { ReadsTaken = _ => 1 },
            };
            foreach (var sink in sinks)
            {
                var log = new RecordingLogger();
                using (var capture = NewCapture(sink, bodiesFrom: Epoch, logger: log))
                {
                    await capture.FlushChunkAsync();
                    await capture.RecordReadsAsync(new[] { ReadOf(1), ReadOf(2) });

                    Assert.IsTrue(capture.PassIncomplete);
                    Assert.AreEqual(sink.ReadsFailure != null ? 2 : 1, capture.Counters.ReadsWithheld);
                    Assert.IsFalse(await capture.RecordPassAsync(Epoch.AddDays(1)));
                    Assert.AreEqual(0, sink.Passes.Count);
                    var notRecorded = log.Lines.Where(l => l.Contains("how far 2 people have been read could not be recorded")).ToList();
                    Assert.AreEqual(sink.ReadsFailure != null ? 1 : 0, notRecorded.Count, string.Join(Environment.NewLine, log.Lines));
                    if (sink.ReadsFailure != null)
                    {
                        StringAssert.Contains(notRecorded[0], "): the database did not confirm their read records, so no completed pass is " +
                            "recorded this cycle. A later read records only its own window, so searches for them may report this cycle's " +
                            "window as not read unless that read reaches back to where their record ends.");
                        Assert.IsFalse(notRecorded[0].Contains("stay as they were"), "The write can commit before the connection drops.");
                    }
                }
            }
        }

        /// <summary>
        /// The pass is written before the database answers, so a failure the importer sees can come after the pass was
        /// recorded. The Warning says the database did not confirm it and points to the recorded status, rather than saying
        /// the pass was not recorded.
        /// </summary>
        [TestMethod]
        public async Task RecordPass_AFailure_NeverThrows_AndSaysThePassWasNotConfirmed_NotThatItWasNotRecorded()
        {
            var sink = new FakeSink { PassFailure = () => new TimeoutException() };
            var log = new RecordingLogger();
            using (var capture = NewCapture(sink, bodiesFrom: Epoch, logger: log))
            {
                Assert.IsFalse(await capture.RecordPassAsync(Epoch.AddDays(1)));

                Assert.AreEqual(1, sink.Passes.Count, "The write was attempted.");
                var warning = log.Lines.Single(l => l.Contains("the database did not confirm this completed pass"));
                StringAssert.Contains(warning, "so it may or may not have been recorded. The portal's conversation content page shows " +
                    "the latest pass recorded; dates after it may still show as not imported yet until a later pass is recorded.");
                Assert.IsFalse(log.Lines.Any(l => l.Contains("could not be recorded")), string.Join(Environment.NewLine, log.Lines));
            }
        }

        /// <summary>
        /// When a user scope purge may have run, the reads go to the database as extend-only: a person without a record stays
        /// unrecorded, which is withheld and keeps the cycle from recording a pass, and a person with one is extended. The
        /// reason is logged once a cycle, not once a chunk.
        /// </summary>
        [TestMethod]
        public async Task RecordReads_ExtendOnly_RecordsOnlyPeopleWithARecord_AndExplainsWhyOnce()
        {
            var sink = new FakeSink { Status = new ConversationContentStatus { Installed = true, CallerIsService = true, FullCaptureEnabled = true } };
            var log = new RecordingLogger();
            using (var capture = NewCapture(sink, bodiesFrom: Epoch, logger: log))
            {
                await capture.FlushChunkAsync();
                await capture.RecordReadsAsync(new[] { ReadOf(1) });
                await capture.FlushChunkAsync();
                await capture.RecordReadsAsync(new[] { ReadOf(1), ReadOf(2) }, extendOnly: true);
                await capture.FlushChunkAsync();
                await capture.RecordReadsAsync(new[] { ReadOf(3) }, extendOnly: true);

                CollectionAssert.AreEqual(new[] { false, true, true }, sink.ReadCalls.Select(c => c.ExtendOnly).ToList());
                Assert.AreEqual(2, capture.Counters.ReadsRecorded, "Person 1 at first, then person 1 again, extended.");
                Assert.AreEqual(2, capture.Counters.ReadsWithheld, "People 2 and 3 had no record to extend.");
                Assert.IsNull(sink.RecordOf(2).To);
                Assert.IsTrue(capture.PassIncomplete);
                Assert.IsFalse(await capture.RecordPassAsync(Epoch.AddDays(1)));
                var explained = log.Lines.Where(l => l.Contains("a user scope purge may have run while this cycle was reading")).ToList();
                Assert.AreEqual(1, explained.Count, string.Join(Environment.NewLine, log.Lines));
                StringAssert.Contains(explained[0], "People without one, or whose record would have to start again, get no record for " +
                    "this cycle's window, and nothing retries it: a later read records only its own window, so until a recorded read " +
                    "covers this one, searches for them can't report it as having no activity. They report it as not read or not " +
                    "imported yet, unless an earlier coverage reason applies, such as capture being off or the content having expired.");
            }
        }

        [TestMethod]
        public async Task Capture_StopsWhenTheDatabaseSaysFullCaptureWasSwitchedOff()
        {
            var switchedOff = await SqlErrorAsync(ConversationContentStore.FullCaptureOff);
            var sink = new FakeSink { BodyFailure = () => switchedOff };
            var capture = NewCapture(sink, bodiesFrom: Epoch);
            var first = new[] { Prompt("p1", Epoch.AddMinutes(1), "Contoso synthetic one") };
            var stats = InteractionStatsExtractor.Extract(first);
            capture.Collect(first, stats);
            Save(capture, stats, firstId: 500);
            await capture.FlushChunkAsync();

            Assert.AreEqual(0, sink.Gaps.Count, "Switched off is policy, not a failure.");
            Assert.AreEqual(0, capture.Counters.BodiesFailed);
            Assert.IsTrue(capture.PassIncomplete, "Text stopped being kept part-way through the pass, so it can't vouch for the period.");

            sink.BodyFailure = null;
            var second = new[] { Prompt("p2", Epoch.AddMinutes(2), "Contoso synthetic two") };
            stats = InteractionStatsExtractor.Extract(second);
            capture.Collect(second, stats);
            Save(capture, stats, firstId: 600);
            await capture.FlushChunkAsync();
            Assert.AreEqual(0, sink.Bodies.Count, "Nothing more is kept this cycle.");
        }

        /// <summary>
        /// Summaries switched off in the database between two chunks: the second chunk calls no model. The capture asks
        /// before each chunk's model calls, not only when a summary is stored, and a pass that stopped part-way can't vouch
        /// for the period.
        /// </summary>
        [TestMethod]
        public async Task Capture_AsksBeforeEachChunksModelCalls_AndCallsNoModelOnceSummariesAreSwitchedOff()
        {
            var sink = new FakeSink();
            var model = new FakeSummariser();
            var capture = NewCapture(sink, summariesFrom: Epoch, summariser: model);
            var first = new[] { Response("r1", Epoch.AddMinutes(1), "Contoso synthetic answer one") };
            var stats = InteractionStatsExtractor.Extract(first);
            capture.Collect(first, stats);
            Save(capture, stats, firstId: 650);
            await capture.FlushChunkAsync();
            Assert.AreEqual(1, model.Inputs.Count);
            Assert.AreEqual(1, sink.Summaries.Count);

            sink.SummariesOn = false;
            var second = new[] { Response("r2", Epoch.AddMinutes(2), "Contoso synthetic answer two") };
            stats = InteractionStatsExtractor.Extract(second);
            capture.Collect(second, stats);
            Save(capture, stats, firstId: 660);
            await capture.FlushChunkAsync();

            Assert.AreEqual(2, sink.PolicyChecks, "Asked once per chunk.");
            Assert.AreEqual(1, model.Inputs.Count, "No model call once the database says summaries are off.");
            Assert.AreEqual(1, sink.Summaries.Count);
            Assert.AreEqual(0, sink.Gaps.Count, "Switched off is policy, not a gap.");
            Assert.IsTrue(capture.PassIncomplete);
        }

        /// <summary>
        /// A set of summary calls started after the time budget was spent calls no model, though the request cap has room,
        /// and its responses are recorded as not attempted. On .NET Framework a cancellation source created with no time
        /// left cancels later, on a timer thread, so the set must check the time itself (#968 round 23). The test controls
        /// the work time, which the first model call spends, and keeps every set's token live, so only that check can stop
        /// the second set's calls, whatever the timing (#968 round 24).
        /// </summary>
        [TestMethod]
        public async Task Capture_ASetStartedAfterTheTimeBudgetIsSpent_CallsNoModel_AndRecordsItsResponsesAsNotAttempted()
        {
            var sink = new FakeSink();
            var budget = TimeSpan.FromMinutes(5);
            var spent = TimeSpan.Zero;
            var timeLeftGiven = new List<TimeSpan>();
            var model = new CallbackSummariser(() => spent = budget + TimeSpan.FromSeconds(1));
            using (var capture = NewCapture(sink, summariesFrom: Epoch, summariser: model, summaryBudget: budget,
                summaryElapsed: () => spent,
                newSummaryBudget: left => { timeLeftGiven.Add(left); return new CancellationTokenSource(); }))
            {
                var first = new[] { Response("r1", Epoch.AddMinutes(1), "Contoso synthetic answer one") };
                var stats = InteractionStatsExtractor.Extract(first);
                capture.Collect(first, stats);
                Save(capture, stats, firstId: 670);
                await capture.FlushChunkAsync();
                Assert.AreEqual(1, model.Calls, "The first set starts inside the budget, and its one call spends it.");
                Assert.AreEqual(1, sink.Summaries.Count);

                var later = new[]
                {
                    Response("r2", Epoch.AddMinutes(2), "Contoso synthetic answer two"),
                    Response("r3", Epoch.AddMinutes(3), "Contoso synthetic answer three")
                };
                stats = InteractionStatsExtractor.Extract(later);
                capture.Collect(later, stats);
                Save(capture, stats, firstId: 680);
                await capture.FlushChunkAsync();

                CollectionAssert.AreEqual(new[] { budget, TimeSpan.Zero }, timeLeftGiven,
                    "The second set starts with no time left; its token is kept live all the same.");
                Assert.AreEqual(1, model.Calls, "No model is called once the budget is spent, though the cap of 1,000 has room and the token is live.");
                Assert.AreEqual(1, sink.Summaries.Count);
                Assert.AreEqual(2, capture.Counters.SummariesCapped);
                var gap = sink.Gaps.Single();
                Assert.AreEqual(CaptureGapKind.Summaries, gap.Kind);
                Assert.AreEqual(CaptureGapReason.NotAttempted, gap.Reason);
                Assert.AreEqual(2, gap.Items);
                Assert.AreEqual(Epoch.AddMinutes(2), gap.Oldest);
                Assert.AreEqual(Epoch.AddMinutes(3), gap.Newest);
                Assert.IsFalse(capture.PassIncomplete, "The gap accounts for both responses.");
            }
        }

        /// <summary>
        /// Summaries switched off and on again after a chunk was collected: the epoch the database confirms before the model
        /// calls has moved past a response collected under the cycle's old one. That response never reaches the model, and
        /// is neither stored nor a gap, because it is outside the period summaries cover. A later response still is.
        /// </summary>
        [TestMethod]
        public async Task Capture_SendsNoResponseCreatedBeforeTheEpochTheDatabaseConfirms_WhenSummariesWereSwitchedOffAndOnAgain()
        {
            var sink = new FakeSink { SummariesSince = Epoch };
            var model = new FakeSummariser();
            var log = new RecordingLogger();
            var capture = NewCapture(sink, summariesFrom: Epoch, summariser: model, logger: log);
            var chunk = new[]
            {
                Response("r1", Epoch.AddMinutes(1), "Contoso synthetic answer created while summaries were off"),
                Response("r2", Epoch.AddMinutes(10), "Contoso synthetic answer created after they were switched on again")
            };
            var stats = InteractionStatsExtractor.Extract(chunk);
            capture.Collect(chunk, stats);
            var saved = Save(capture, stats, firstId: 700);

            sink.SummariesSince = Epoch.AddMinutes(5);
            await capture.FlushChunkAsync();

            Assert.AreEqual(1, model.Inputs.Count, "Only the response created after the new epoch is sent.");
            Assert.IsTrue(model.Inputs.Single().Contains("after they were switched on again"));
            Assert.AreEqual(saved.Single(s => s.Key.GraphInteractionId == "r2").Value.ID, sink.Summaries.Single().InteractionId);
            Assert.AreEqual(0, sink.Gaps.Count, "Outside the coverage window by definition, so not a gap.");
            Assert.AreEqual(1, capture.Counters.SummariesBeforeSwitchOn);
            Assert.IsFalse(capture.PassIncomplete);
            capture.LogCycle();
            Assert.IsTrue(log.Lines.Any(l => l.Contains("1 created before summaries were last switched on")));
        }

        /// <summary>Fail closed: when the database can't be asked, no model is called, the chunk's responses are recorded
        /// as a gap, and the next chunk asks again.</summary>
        [TestMethod]
        public async Task Capture_CallsNoModelWhenItCannotConfirmSummariesAreOn_AndRecordsThoseResponsesAsAGap()
        {
            var sink = new FakeSink { PolicyFailure = () => new InvalidOperationException("Contoso synthetic text must not be logged") };
            var model = new FakeSummariser();
            var log = new RecordingLogger();
            var capture = NewCapture(sink, summariesFrom: Epoch, summariser: model, logger: log);
            var first = new[] { Response("r1", Epoch.AddMinutes(1), "Contoso synthetic one"), Response("r2", Epoch.AddMinutes(4), "Contoso synthetic two") };
            var stats = InteractionStatsExtractor.Extract(first);
            capture.Collect(first, stats);
            Save(capture, stats, firstId: 670);
            await capture.FlushChunkAsync();

            Assert.AreEqual(0, model.Inputs.Count, "No model call without the database's confirmation.");
            var gap = sink.Gaps.Single();
            Assert.AreEqual(CaptureGapKind.Summaries, gap.Kind);
            Assert.AreEqual(CaptureGapReason.NotAttempted, gap.Reason);
            Assert.AreEqual(2, gap.Items);
            Assert.AreEqual(Epoch.AddMinutes(1), gap.Oldest);
            Assert.AreEqual(Epoch.AddMinutes(4), gap.Newest);
            Assert.AreEqual(2, capture.Counters.SummariesCapped);
            Assert.AreEqual("summary-policy-unexpected", capture.Counters.LastFailure);
            Assert.IsFalse(capture.PassIncomplete, "The gap marks the period incomplete.");
            Assert.IsFalse(log.Lines.Any(l => l.Contains("Contoso")), "Neither content nor an exception message is logged.");

            sink.PolicyFailure = null;
            var second = new[] { Response("r3", Epoch.AddMinutes(5), "Contoso synthetic three") };
            stats = InteractionStatsExtractor.Extract(second);
            capture.Collect(second, stats);
            Save(capture, stats, firstId: 690);
            await capture.FlushChunkAsync();

            Assert.AreEqual(1, model.Inputs.Count, "The next chunk asks again, and is summarised.");
            Assert.AreEqual(1, sink.Summaries.Count);
        }

        /// <summary>When the gap can't be recorded either, the policy Warning has promised no gap: it says one is tried for,
        /// the gap write's own Warning follows it, both at Warning level, and the chunk's read is withheld.</summary>
        [TestMethod]
        public async Task Capture_CannotConfirmSummariesAreOn_NorRecordTheGap_PromisesNoGap_AndWithholdsTheRead()
        {
            var sink = new FakeSink
            {
                PolicyFailure = () => new InvalidOperationException("Contoso synthetic policy failure"),
                GapFailure = () => new InvalidOperationException("Contoso synthetic gap failure")
            };
            var model = new FakeSummariser();
            var log = new RecordingLogger();
            using (var capture = NewCapture(sink, summariesFrom: Epoch, summariser: model, logger: log))
            {
                var first = new[] { Response("r1", Epoch.AddMinutes(1), "Contoso synthetic one") };
                var stats = InteractionStatsExtractor.Extract(first);
                capture.Collect(first, stats);
                Save(capture, stats, firstId: 720);
                await capture.FlushChunkAsync();
                await capture.RecordReadsAsync(new[] { ReadOf(1) });

                Assert.AreEqual(0, model.Inputs.Count, "No model call without the database's confirmation.");
                Assert.AreEqual(0, sink.Gaps.Count);
                var policy = log.Lines.FindIndex(l => l.Contains("could not confirm that response summaries are still switched on (unexpected)"));
                var gap = log.Lines.FindIndex(l => l.Contains("a capture gap of 1 item(s) could not be recorded (unexpected)"));
                Assert.IsTrue(policy >= 0 && gap > policy, "The policy Warning, then the gap write's own.");
                Assert.AreEqual(Microsoft.Extensions.Logging.LogLevel.Warning, log.Levels[policy], "The policy line is a Warning.");
                Assert.AreEqual(Microsoft.Extensions.Logging.LogLevel.Warning, log.Levels[gap], "So is the gap write's.");
                StringAssert.Contains(log.Lines[policy], "so no model is called for the responses about to be summarised, and the importer tries to record them as a capture gap.");
                Assert.IsFalse(log.Lines[policy].Contains("they are recorded as a capture gap"), "It doesn't promise a gap it may not get.");
                Assert.IsTrue(capture.PassIncomplete, "Responses with neither a summary nor a gap keep the cycle from recording a pass.");
                Assert.AreEqual(0, sink.ReadCalls.Count, "The chunk's read is withheld.");
                Assert.AreEqual(1, capture.Counters.ReadsWithheld);
                Assert.IsFalse(log.Lines.Any(l => l.Contains("Contoso")), "Neither content nor an exception message is logged.");
            }
        }

        /// <summary>Each set of summary calls asks on its own. When the check before a chunk's new responses fails, they call
        /// no model and get a gap, while the responses of messages read again, checked next, are summarised in the same chunk:
        /// the Warning speaks only for the responses about to be summarised.</summary>
        [TestMethod]
        public async Task Capture_CannotConfirmSummariesAreOn_ForOneSet_TheNextSetInTheSameChunkAsksAgain()
        {
            var sink = new FakeSink { TypeOf = id => InteractionTypes.AiResponse };
            sink.Status.SummariesEnabled = true;
            sink.Status.SummariesSinceUtc = Epoch;
            var model = new FakeSummariser();
            var log = new RecordingLogger();
            using (var capture = NewCapture(sink, summariesFrom: Epoch, summariser: model, logger: log))
            {
                var payloads = new[] { Response("again", Epoch.AddMinutes(1), "Contoso synthetic read again"), Response("new", Epoch.AddMinutes(2), "Contoso synthetic new") };
                var stats = InteractionStatsExtractor.Extract(payloads);
                capture.Collect(payloads, stats);
                capture.TrackExisting(740, stats[0]);
                Save(capture, new[] { stats[1] }, firstId: 741);
                var checks = sink.PolicyChecks;
                sink.PolicyFailure = () => { sink.PolicyFailure = null; return new InvalidOperationException("Contoso synthetic policy failure"); };
                await capture.FlushChunkAsync();

                Assert.AreEqual(checks + 2, sink.PolicyChecks, "Each set asks on its own: the first check fails, the second doesn't.");
                var gap = sink.Gaps.Single();
                Assert.AreEqual(CaptureGapKind.Summaries, gap.Kind);
                Assert.AreEqual(CaptureGapReason.NotAttempted, gap.Reason);
                Assert.AreEqual(1, gap.Items);
                Assert.AreEqual(Epoch.AddMinutes(2), gap.Oldest, "Only the new response, whose check failed, is a gap.");
                Assert.AreEqual(1, capture.Counters.SummariesCapped);
                Assert.AreEqual(1, model.Inputs.Count, "The response read again is sent to the model.");
                Assert.AreEqual(740, sink.Summaries.Single().InteractionId, "It is summarised in the same chunk.");
                Assert.AreEqual(1, capture.Counters.SummariesRestored);
                var warning = log.Lines.FindIndex(l => l.Contains("could not confirm that response summaries are still switched on (unexpected)"));
                Assert.IsTrue(warning >= 0, "The failed check is logged.");
                Assert.AreEqual(Microsoft.Extensions.Logging.LogLevel.Warning, log.Levels[warning]);
                StringAssert.Contains(log.Lines[warning], "so no model is called for the responses about to be summarised, and the importer tries to " +
                    "record them as a capture gap. It asks again before summarising any more, in this chunk or a later one.");
                Assert.IsFalse(log.Lines[warning].Contains("chunk's responses"), "It doesn't speak for the whole chunk.");
                Assert.IsFalse(capture.PassIncomplete, "The gap accounts for the one response not summarised.");
                Assert.IsFalse(log.Lines.Any(l => l.Contains("Contoso")), "Neither content nor an exception message is logged.");
            }
        }

        [TestMethod]
        public async Task Capture_ChunkMemoryCap_IsReachedByCompressedBytes_AndResetByTheFlush()
        {
            var capture = NewCapture(new FakeSink(), bodiesFrom: Epoch, chunkBudgetBytes: 64);
            var payloads = new[] { Prompt("p1", Epoch.AddMinutes(1), Guid.NewGuid().ToString() + Guid.NewGuid() + Guid.NewGuid()) };
            var stats = InteractionStatsExtractor.Extract(payloads);
            Assert.IsFalse(capture.ChunkBudgetExhausted);

            capture.Collect(payloads, stats);
            Assert.IsTrue(capture.ChunkBudgetExhausted);

            Save(capture, stats, firstId: 700);
            await capture.FlushChunkAsync();
            Assert.IsFalse(capture.ChunkBudgetExhausted);
            Assert.AreEqual(1, capture.Counters.ChunksEndedEarly);
        }

        [TestMethod]
        public async Task Start_BothSwitchesOff_MakesNoDatabaseCall()
        {
            var sink = new FakeSink { StatusFailure = () => new AssertFailedException("The database must not be called.") };
            var capture = await ConversationContentCapture.StartAsync(new AppConfig(), new RecordingLogger(), new FixedClock(Epoch), sink);
            Assert.IsNull(capture);
            Assert.AreEqual(0, sink.StatusCalls);
        }

        [TestMethod]
        public async Task Start_UsesTheDatabaseEpochAndRetention_AndRefusesWithoutTheServiceRole()
        {
            var settings = new AppConfig { ConversationContent = ConversationContentSettings.Read(name => name == ConversationContentSettings.FullCaptureEnabledName ? "true" : null) };
            var now = Epoch.AddDays(40);
            var sink = new FakeSink
            {
                Status = new ConversationContentStatus { Installed = true, CallerIsService = true, FullCaptureEnabled = true, FullCaptureSinceUtc = Epoch, RetentionDays = 30 }
            };
            using (var capture = await ConversationContentCapture.StartAsync(settings, new RecordingLogger(), new FixedClock(now), sink))
            {
                Assert.AreEqual(now.AddDays(-30), capture.BodiesFromUtc, "Nothing older than the retention period is captured.");
                Assert.IsNull(capture.SummariesFromUtc);
            }

            sink.Status.FullCaptureSinceUtc = now.AddDays(-1);
            using (var capture = await ConversationContentCapture.StartAsync(settings, new RecordingLogger(), new FixedClock(now), sink))
                Assert.AreEqual(now.AddDays(-1), capture.BodiesFromUtc, "Forward-only from the database's epoch.");

            sink.Status.FullCaptureEnabled = false;
            Assert.IsNull(await ConversationContentCapture.StartAsync(settings, new RecordingLogger(), new FixedClock(now), sink),
                "Settings alone never start capture: the database records the switch first.");

            sink.Status.FullCaptureEnabled = true;
            sink.Status.CallerIsService = false;
            var log = new RecordingLogger();
            Assert.IsNull(await ConversationContentCapture.StartAsync(settings, log, new FixedClock(now), sink));
            StringAssert.Contains(string.Join("\n", log.Lines), "ALTER ROLE conversation_content_service ADD MEMBER");
        }

        #endregion

        #region End to end through the governed procedures

        /// <summary>
        /// The importer with full capture and summaries on, against the real procedures: a message created before the
        /// switch was recorded is not kept, a chat response is kept with its card and read back as the card's text, the
        /// summary model is given text (never markup) and its summary is stored, and the read creates no new audit row.
        /// </summary>
        [TestMethod]
        public async Task Import_WithCaptureOn_StoresForwardOnly_AndReadsBackWithoutNewAuditRows()
        {
            var connection = LocalDbConnectionStringOrInconclusive();
            var upn = "content-fixture-" + Guid.NewGuid().ToString("N") + "@contoso.com";
            var userId = 0;
            int? runId = null;
            long? auditId = null;
            using (var migrate = new AnalyticsEntitiesContext(connection, true, true))
                migrate.Database.Initialize(true);
            var before = await ConversationContentStore.GetStatusAsync(connection);
            if (!before.Installed) Assert.Inconclusive("The test database has no conversation_content schema.");
            try
            {
                using (var db = new AnalyticsEntitiesContext())
                {
                    var user = new User { UserPrincipalName = upn, AccountEnabled = true };
                    db.users.Add(user);
                    await db.SaveChangesAsync();
                    userId = user.ID;
                }

                var values = new Dictionary<string, string>
                {
                    [ConversationContentSettings.FullCaptureEnabledName] = "true",
                    [ConversationContentSettings.SummariesEnabledName] = "true",
                    [ConversationContentSettings.SummaryEndpointName] = "https://contoso.openai.azure.com/",
                    [ConversationContentSettings.SummaryDeploymentName] = "contoso-summary",
                };
                var settings = new AppConfig
                {
                    CopilotInteractionHistoryMaxUsersPerCycle = 1,
                    ConnectionStrings = new AppConnectionStrings(),
                    ConversationContent = ConversationContentSettings.Read(name => values.TryGetValue(name, out var v) ? v : null)
                };
                await ConversationContentMaintenance.RunAsync(settings, AnalyticsLogger.ConsoleOnlyTracer());
                var status = await ConversationContentStore.GetStatusAsync(connection);
                Assert.IsTrue(status.FullCaptureEnabled && status.SummariesEnabled, "The maintenance stage records the switches.");
                var epoch = status.FullCaptureSinceUtc.Value;
                await Task.Delay(1100);
                var now = DateTime.UtcNow > epoch.AddSeconds(1) ? DateTime.UtcNow : epoch.AddSeconds(1);

                var model = new FakeSummariser();
                var source = new FixedSource(new[]
                {
                    Prompt("old", epoch.AddMinutes(-10), "Contoso synthetic prompt from before opt-in"),
                    Prompt("prompt", now, "Contoso synthetic prompt Καλημέρα"),
                    ChatResponseShape("Contoso summarise me", "response", now.AddSeconds(1))
                });
                var importer = new CopilotInteractionHistoryImporter(AnalyticsLogger.ConsoleOnlyTracer(), settings, source,
                    new DisabledCognitiveEnricher(), new Pilot(upn), new UserGroupsFilterModel("Contoso synthetic pilot"))
                {
                    ResponseSummaryBackend = model,
                    ScopePurgeMayOverlap = NoScopePurge
                };
                var run = await importer.ImportAsync();
                runId = run.ID;
                Assert.IsNull(run.Error);
                Assert.AreEqual(3, run.InteractionsSaved);
                Assert.AreEqual("Contoso summarise me", model.Inputs.Single(), "The model is given the card's text, never the envelope or markup.");
                Assert.AreEqual(run.RunStartedUtc.AddSeconds(-CopilotInteractionHistoryImporter.WatermarkOverlapSeconds),
                    (await ConversationContentStore.GetStatusAsync(connection)).LastCycleUtc.Value,
                    "A cycle that read everyone in scope records how far everyone has been read: its start, less the overlap kept for late arrivals.");
                var person = await ConversationContentStore.GetStatusAsync(connection, userId: userId);
                Assert.IsTrue(person.UserReadFromUtc < run.RunStartedUtc,
                    "A first-time person's read is recorded, once the watermark that ends it is saved, from where their window started.");
                Assert.IsTrue(person.UserReadToUtc >= run.RunStartedUtc.AddSeconds(-CopilotInteractionHistoryImporter.WatermarkOverlapSeconds),
                    $"Read to the window's end less the overlap: {person.UserReadToUtc:o}.");

                long auditRowsBeforeRead;
                using (var sql = new SqlConnection(connection))
                using (var command = new SqlCommand("SELECT COUNT_BIG(*) FROM conversation_content.read_audit;", sql))
                {
                    await sql.OpenAsync();
                    auditRowsBeforeRead = (long)await command.ExecuteScalarAsync();
                }
                var read = await ConversationContentStore.ReadAsync(connection, new ConversationReadRequest
                {
                    ReasonCode = ConversationReadReason.Investigation,
                    CaseReference = "CONTOSO-0000",
                    FromUtc = epoch.AddDays(-1),
                    ToUtc = now.AddDays(1),
                    UserId = userId,
                    MaxRows = 50
                });
                auditId = read.AuditId;
                Assert.IsNull(auditId, "Current-schema reads return no access-audit ID.");
                Assert.AreEqual(2, read.Rows.Count, "The prompt from before the switch was recorded is not kept.");
                var prompt = read.Rows.Single(r => r.Kind == ConversationInteractionKind.Prompt);
                Assert.AreEqual("Contoso synthetic prompt Καλημέρα", ConversationContentRendering.ToPlainText(prompt.BodyFormat.Value, prompt.BodyText));
                var response = read.Rows.Single(r => r.Kind == ConversationInteractionKind.Response);
                Assert.AreEqual(ConversationContentFormat.Envelope, response.BodyFormat);
                Assert.AreEqual("Contoso summarise me", ConversationContentRendering.ToPlainText(response.BodyFormat.Value, response.BodyText));
                Assert.AreEqual(ResponseSummaryOutcome.Summary, response.SummaryOutcome);
                Assert.AreEqual("Contoso synthetic summary.", response.SummaryText);

                using (var sql = new SqlConnection(connection))
                using (var command = new SqlCommand("SELECT COUNT_BIG(*) FROM conversation_content.read_audit;", sql))
                {
                    await sql.OpenAsync();
                    Assert.AreEqual(auditRowsBeforeRead, (long)await command.ExecuteScalarAsync(),
                        "Reading captured content must not append access-audit rows or remove historical ones.");
                }
            }
            finally
            {
                if (userId > 0)
                    using (var db = new AnalyticsEntitiesContext())
                    {
                        await db.Database.ExecuteSqlCommandAsync(
                            @"DELETE dbo.copilot_interactions WHERE user_id=@id;
                              DELETE dbo.copilot_interaction_sessions WHERE user_id=@id;
                              DELETE dbo.copilot_interaction_user_watermarks WHERE user_id=@id;
                              DELETE dbo.users WHERE id=@id;", new SqlParameter("@id", userId));
                        if (runId != null)
                            await db.Database.ExecuteSqlCommandAsync("DELETE dbo.copilot_interaction_import_log WHERE id=@id", new SqlParameter("@id", runId.Value));
                        if (auditId != null)
                            await db.Database.ExecuteSqlCommandAsync("DELETE conversation_content.read_audit WHERE id=@id", new SqlParameter("@id", auditId.Value));
                    }
                await ConversationContentStore.RecordCaptureStateAsync(connection, before.StateRecorded && before.FullCaptureEnabled,
                    before.StateRecorded && before.SummariesEnabled, before.RetentionDays ?? 30, before.SummaryModelDeployment,
                    before.AuditRetentionDays ?? 365);
            }
        }

        /// <summary>
        /// The importer records a pass only after a cycle that read everyone in scope, and as
        /// of the cycle's start less the overlap kept for late arrivals. A cycle that left someone for a later cycle, failed
        /// someone, stopped at the page cap or let content go without a gap records nothing, so the portal never reads a
        /// period it hasn't finished as one with no activity.
        /// </summary>
        [TestMethod]
        public async Task Import_RecordsACompletePass_OnlyAfterReadingEveryoneInScope()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

            var clean = await ImportTwoUsersAsync(now, cap: 2);
            Assert.IsNull(clean.Error);
            Assert.AreEqual(2, clean.Sink.Bodies.Count);
            Assert.AreEqual((now.AddSeconds(-CopilotInteractionHistoryImporter.WatermarkOverlapSeconds), true, false), clean.Sink.Passes.Single(),
                "One pass, as of the cycle's start less the overlap, with the switches it captured with.");

            Assert.AreEqual(0, (await ImportTwoUsersAsync(now, cap: 1)).Sink.Passes.Count, "Someone in scope was left for a later cycle.");
            Assert.AreEqual(0, (await ImportTwoUsersAsync(now, cap: 2, shapeSecond: r => r.Error = "synthetic-503")).Sink.Passes.Count,
                "Someone's read failed.");
            Assert.AreEqual(0, (await ImportTwoUsersAsync(now, cap: 2, shapeSecond: r => r.CompletedBeforeUtc = now.AddMinutes(-8))).Sink.Passes.Count,
                "Someone's read stopped at the page cap.");
            var lost = await ImportTwoUsersAsync(now, cap: 2, sink: new FakeSink
            {
                BodyFailure = () => new TimeoutException(),
                GapFailure = () => new TimeoutException()
            });
            Assert.AreEqual(0, lost.Sink.Passes.Count, "Content was let go without a gap.");
        }

        /// <summary>
        /// Graph's "nothing for this user" answer means the user has nothing only when it comes on the first page. On a later
        /// page the pages before it were read, so the window is read only in part: a failed read, retried next cycle.
        /// </summary>
        [TestMethod]
        public async Task Loader_ATerminalStatusAfterTheFirstPage_IsAFailedRead_NotAnUnavailableUser()
        {
            var graph = new InteractionPages(Epoch);
            graph.LaterPageGone.Add("later@contoso.com");
            graph.Unavailable.Add("unlicensed@contoso.com");
            var loader = graph.Loader();

            var later = await loader.LoadInteractionsForUserAsync(new User { UserPrincipalName = "later@contoso.com" }, Epoch.AddDays(-1), Epoch.AddHours(1));
            Assert.IsTrue(later.Failed, "Page 1 was read, so a 404 on page 2 is a failed read.");
            Assert.IsFalse(later.UserNotAvailable);
            Assert.AreEqual(0, later.Interactions.Count, "Nothing of a failed read is used.");
            StringAssert.Contains(later.Error, "page 2");

            var first = await loader.LoadInteractionsForUserAsync(new User { UserPrincipalName = "unlicensed@contoso.com" }, Epoch.AddDays(-1), Epoch.AddHours(1));
            Assert.IsTrue(first.UserNotAvailable, "On the first page it still means the user has nothing to give, and is backed off.");
            Assert.IsFalse(first.Failed);
        }

        /// <summary>
        /// An attachment's content that looks like a date is kept as the string Graph sent, so the original capture stores is
        /// the text as written, in every time zone. The typed creation time is still read as a date.
        /// </summary>
        [TestMethod]
        public async Task Loader_KeepsADateShapedAttachmentStringAsSent()
        {
            const string dateShaped = "2026-01-01T01:02:03.250+03:00";
            var loader = new InteractionPages(Epoch) { AttachmentContent = dateShaped }.Loader();

            var result = await loader.LoadInteractionsForUserAsync(new User { UserPrincipalName = "dates@contoso.com" }, Epoch.AddDays(-1), Epoch.AddHours(1));

            Assert.IsFalse(result.Failed, result.Error);
            var interaction = result.Interactions.Single();
            var content = interaction.Attachments.Single()["content"];
            Assert.AreEqual(JTokenType.String, content.Type, "A string that looks like a date is read as that string, not as a date.");
            Assert.AreEqual(dateShaped, (string)content);
            Assert.AreEqual((DateTime?)Epoch, interaction.CreatedDateTime, "The typed creation time is still read as a date.");

            // The original capture stores, built as capture builds it.
            var original = ConversationContentRendering.BuildOriginal(interaction.Body?.ContentType, interaction.Body?.Content, interaction.Attachments);
            StringAssert.Contains(original.Text, dateShaped, "The original capture stores keeps the attachment's text exactly as sent.");
            Assert.IsFalse(original.Text.Contains("2025-12-31"), "The original capture stores holds the text as sent, not a date converted to another time zone.");
        }

        /// <summary>
        /// A user whose second page answers "nothing for this user" is counted as failed, so the cycle records no pass, and a
        /// period that ended before this cycle's start, after the previous pass, is never reported as one with no activity.
        /// </summary>
        [TestMethod]
        public async Task Import_ATerminalStatusOnALaterPage_FailsTheUser_AndRecordsNoPass()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var previousPass = now.AddHours(-1);
            var graph = new InteractionPages(now.AddMinutes(-40));

            var result = await ImportTwoUsersAsync(now, cap: 2, source: upns =>
            {
                graph.LaterPageGone.Add(upns[1]);
                return graph.Loader();
            });

            Assert.IsNull(result.Error);
            Assert.AreEqual(1, result.Run.UsersFailed, "The user whose later page failed is a failed read, not a user with nothing.");
            Assert.AreEqual(0, result.Sink.Passes.Count, "A cycle that failed someone records no pass.");
            var after = new ConversationContentStatus
            {
                Installed = true, CallerIsService = true, StateRecorded = true, FullCaptureEnabled = true,
                FullCaptureSinceUtc = now.AddDays(-1), RetentionDays = 30,
                LastCycleUtc = result.Sink.Passes.Count > 0 ? result.Sink.Passes.Last().CoveredTo : previousPass,
                CoveredFromUtc = now.AddDays(-1)
            };
            var coverage = Coverage.Evaluate(after, now.AddMinutes(-50), now.AddMinutes(-10), now);
            Assert.AreNotEqual(ResultStates.NoActivity, Coverage.ResultState(0, coverage),
                "The second user's interactions in this period were never read.");
            CollectionAssert.Contains(coverage.Reasons, CoverageReasons.PendingImport);
        }

        /// <summary>
        /// Each person whose window was read is recorded from the start of the window their load asked for: a complete read
        /// to the window's end less the overlap, and a page-capped read only to the second before the end of the
        /// confirmed older range.
        /// </summary>
        [TestMethod]
        public async Task Import_RecordsEachReadPersonFromTheirWindowsStart_ToWhereTheirNextWindowStarts()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var newest = now.AddMinutes(-10);
            var confirmedEnd = now.AddMinutes(-8);
            RecordingSource loads = null;

            var result = await ImportTwoUsersAsync(now, cap: 2, source: upns => loads = new RecordingSource(upns,
                new PerUserSource(newest, (upn, r) => { if (upn == upns[1]) r.CompletedBeforeUtc = confirmedEnd; })));

            Assert.IsNull(result.Error);
            var call = result.Sink.ReadCalls.Single();
            Assert.AreEqual((true, false), (call.FullCapture, call.Summaries));
            var reads = call.Reads.ToDictionary(r => r.UserId);
            Assert.AreEqual(2, reads.Count);
            var complete = reads[result.UserIds[0]];
            Assert.AreEqual(loads.WindowStartOf(0), complete.WindowFromUtc, "From the start of the window the load asked for.");
            Assert.AreEqual(now.AddSeconds(-CopilotInteractionHistoryImporter.WatermarkOverlapSeconds), complete.ReadToUtc,
                "A complete read: to the window's end less the overlap, where the next window starts.");
            var capped = reads[result.UserIds[1]];
            Assert.AreEqual(loads.WindowStartOf(1), capped.WindowFromUtc);
            Assert.AreEqual(confirmedEnd.AddSeconds(-1), capped.ReadToUtc,
                "Only the older range was read, and its exclusive upper bound was not read.");
            Assert.AreEqual(0, result.Sink.Passes.Count, "A read cut short still keeps the cycle from recording a pass.");
        }

        /// <summary>A failed or unavailable read does not certify any coverage.</summary>
        [TestMethod]
        public async Task Import_RecordsNoReadForAFailedRead_AnUnavailablePerson_OrACapWithoutAConfirmedRange()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var shapes = new (string Name, Action<AiInteractionLoadResult> Shape)[]
            {
                ("failed", r => r.Error = "synthetic-503"),
                ("unavailable", r => r.UserNotAvailable = true),
                ("cap without confirmed range", r => { r.Error = "Could not complete an older part of a page-capped window."; r.Interactions = Array.Empty<AiInteraction>(); }),
            };

            foreach (var shape in shapes)
            {
                var result = await ImportTwoUsersAsync(now, cap: 2, shapeSecond: shape.Shape);

                Assert.IsNull(result.Error, shape.Name);
                CollectionAssert.AreEqual(new[] { result.UserIds[0] }, result.Sink.Reads.Select(r => r.UserId).ToList(), shape.Name);
            }
        }

        /// <summary>
        /// A chunk that let content go without a gap leaves its people's read records alone; the next chunk's people are
        /// still recorded, and the cycle records no pass (amendment C).
        /// </summary>
        [TestMethod]
        public async Task Import_DecidesReadRecordsPerChunk_SoOneChunksLossDoesNotStopTheNext()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var sink = new FakeSink();
            sink.BodyFailure = () => { sink.BodyFailure = null; return new TimeoutException(); };
            sink.GapFailure = () => { sink.GapFailure = null; return new TimeoutException(); };
            RecordingSource loads = null;

            var result = await ImportTwoUsersAsync(now, cap: 2, sink: sink, userChunkSize: 1,
                source: upns => loads = new RecordingSource(upns, new PerUserSource(now.AddMinutes(-10), null)));

            Assert.IsNull(result.Error);
            Assert.AreEqual(2, loads.Loads.Count);
            var secondChunk = result.UserIds[loads.IndexOf(loads.Loads[1].Upn)];
            CollectionAssert.AreEqual(new[] { secondChunk }, result.Sink.Reads.Select(r => r.UserId).ToList(),
                "Only the person in the chunk that kept or accounted for all its content is recorded.");
            Assert.AreEqual(1, result.Sink.Bodies.Count, "The second chunk's text was kept.");
            Assert.AreEqual(0, result.Sink.Passes.Count, "The first chunk's loss keeps the cycle from recording a pass.");
        }

        /// <summary>A read is recorded only once the watermark that ends it is saved: when that save fails, nothing is.</summary>
        [TestMethod]
        public async Task Import_RecordsNoReadWhenTheWatermarksCouldNotBeSaved()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

            var result = await ImportTwoUsersAsync(now, cap: 2, dbContextFactory: new WatermarkSaveFailsFactory());

            Assert.IsNotNull(result.Error, "The failed save fails the run.");
            Assert.AreEqual(2, result.Sink.Bodies.Count, "The chunk's content was flushed before the watermark save.");
            Assert.AreEqual(0, result.Sink.ReadCalls.Count, "No read is recorded without the watermark that ends it.");
            Assert.AreEqual(0, result.Sink.Passes.Count);
        }

        /// <summary>
        /// A small confirmed range inside the overlap advances conservatively; the former watermark cannot stand
        /// in for evidence beyond this range.
        /// </summary>
        [TestMethod]
        public async Task Import_ACappedReadInsideTheOverlap_RecordsOnlyTheConfirmedRange()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 13, 0, 0, DateTimeKind.Utc);
            var watermark = new DateTime(2026, 11, 20, 12, 0, 0, 997, DateTimeKind.Utc);
            var newest = new DateTime(2026, 11, 20, 11, 55, 1, 200, DateTimeKind.Utc);
            var confirmedEnd = new DateTime(2026, 11, 20, 11, 55, 4, DateTimeKind.Utc);
            RecordingSource loads = null;

            var result = await ImportTwoUsersAsync(now, cap: 2, watermarks: new DateTime?[] { watermark, null },
                source: upns => loads = new RecordingSource(upns, new PerUserSource(newest, (upn, r) => { if (upn == upns[0]) r.CompletedBeforeUtc = confirmedEnd; })));

            Assert.IsNull(result.Error);
            Assert.AreEqual(new DateTime(2026, 11, 20, 11, 55, 0, 993, DateTimeKind.Utc), loads.WindowStartOf(0),
                "The window starts the overlap and 4 ms before the stored watermark.");
            var read = result.Sink.Reads.Single(r => r.UserId == result.UserIds[0]);
            Assert.AreEqual(loads.WindowStartOf(0), read.WindowFromUtc);
            Assert.AreEqual(confirmedEnd.AddSeconds(-1), read.ReadToUtc);
        }

        /// <summary>F4: a complete read is recorded to its window's end less the overlap, exactly, even where the watermark's
        /// <c>datetime</c> column will round that end up, here across midnight.</summary>
        [TestMethod]
        public async Task Import_ACompleteRead_EndsAtItsWindowsEndLessTheOverlap_NotWhereTheStoredWatermarkRounds()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 21, 0, 4, 59, 997, DateTimeKind.Utc).AddTicks(10);

            var result = await ImportTwoUsersAsync(now, cap: 2);

            Assert.IsNull(result.Error);
            var end = new DateTime(2026, 11, 20, 23, 59, 59, 997, DateTimeKind.Utc).AddTicks(10);
            CollectionAssert.AreEqual(new[] { end, end }, result.Sink.Reads.Select(r => r.ReadToUtc).ToList(),
                "23:59:59.997001, not midnight: the read reached its window's end less the overlap, and no further.");
        }

        /// <summary>
        /// F4: when the watermark's <c>datetime</c> column rounds a read's end up to the next second (12:04:59.9984 is
        /// stored as 12:05:00.000), the next window still starts no later than the end recorded for that read. That is the
        /// condition on which <c>record_user_reads</c> extends a person's period rather than starting it again.
        /// </summary>
        [TestMethod]
        public async Task Import_TheNextWindowStartsNoLaterThanTheLastRecordedRead_WhenTheStoredWatermarkRoundsUp()
        {
            LocalDbConnectionStringOrInconclusive();
            var first = new DateTime(2026, 11, 20, 12, 4, 59, 998, DateTimeKind.Utc).AddTicks(4000);
            var second = new DateTime(2026, 11, 20, 13, 0, 0, DateTimeKind.Utc);
            RecordingSource loads = null;

            var result = await ImportTwoUsersAsync(first, cap: 2, laterCycles: new[] { second },
                source: upns => loads = new RecordingSource(upns, new PerUserSource(first.AddMinutes(-10), null)));

            Assert.IsNull(result.Error);
            Assert.AreEqual(2, result.Sink.ReadCalls.Count, "One read record per cycle.");
            for (var user = 0; user < 2; user++)
            {
                var firstRead = result.Sink.ReadCalls[0].Reads.Single(r => r.UserId == result.UserIds[user]);
                var secondRead = result.Sink.ReadCalls[1].Reads.Single(r => r.UserId == result.UserIds[user]);
                Assert.AreEqual(first.AddSeconds(-CopilotInteractionHistoryImporter.WatermarkOverlapSeconds), firstRead.ReadToUtc);
                Assert.AreEqual(loads.WindowStartsOf(user)[1], secondRead.WindowFromUtc);
                Assert.IsTrue(secondRead.WindowFromUtc <= firstRead.ReadToUtc,
                    $"The next window ({secondRead.WindowFromUtc:o}) must start no later than the previous read's end ({firstRead.ReadToUtc:o}), " +
                    "or the person's period starts again instead of being extended.");
            }
        }

        /// <summary>
        /// F3: a person Graph answers "not available" for on the first page (a 403) is backed off with no read recorded, so
        /// the cycle hasn't read everyone in scope: the person read in full is recorded, and no pass is.
        /// </summary>
        [TestMethod]
        public async Task Import_APersonGraphSaysIsNotAvailable_KeepsTheCycleFromRecordingAPass()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var graph = new InteractionPages(now.AddMinutes(-40));

            var result = await ImportTwoUsersAsync(now, cap: 2, source: upns =>
            {
                graph.Empty.Add(upns[0]);
                graph.Forbidden.Add(upns[1]);
                return graph.Loader();
            });

            Assert.IsNull(result.Error);
            Assert.AreEqual(0, result.Run.UsersFailed, "A first-page 403 is not a failed read: the person is backed off.");
            CollectionAssert.AreEqual(new[] { result.UserIds[0] }, result.Sink.Reads.Select(r => r.UserId).ToList(),
                "The person read in full, with nothing to read, is recorded.");
            Assert.AreEqual(0, result.Sink.Passes.Count, "Nobody read the other person's period, so the cycle can't speak for everyone.");
        }

        /// <summary>
        /// F1: messages saved with no content and no gap, as a run that stopped between saving them and storing their content
        /// leaves them, are read again with their watermarks not moved on. Their text and summaries are stored through the
        /// normal paths, by the ids they were saved with, before anyone is recorded as read, so a search over that period
        /// can't report it as having no activity while their content is missing: not between the runs, and not after the
        /// next one.
        /// </summary>
        [TestMethod]
        public async Task Import_MessagesSavedWithoutTheirContent_AreRestoredBeforeThePeopleAreRecordedAsRead()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var next = now.AddMinutes(30);
            var replayed = InTheOverlap(now);
            var model = new FakeSummariser();
            var sink = new FakeSink();
            var saved = new List<long>();
            var searches = new List<string>();

            var result = await ImportTwoUsersAsync(now, cap: 2, sink: sink, summariser: model, laterCycles: new[] { next },
                source: upns => new WindowSource(
                    Prompt("replay-prompt", replayed, "Contoso synthetic prompt"),
                    Response("replay-response", replayed.AddSeconds(1), "Contoso synthetic answer")),
                beforeCycle: async (cycle, userIds) =>
                {
                    // Cycle 0 saves the messages and keeps no content: what a stop between the save and the flush leaves.
                    sink.Status.FullCaptureEnabled = sink.Status.SummariesEnabled = cycle > 0;
                    if (cycle == 0) return;
                    using (var db = new AnalyticsEntitiesContext())
                    {
                        foreach (var id in userIds)
                        {
                            await db.Database.ExecuteSqlCommandAsync("DELETE dbo.copilot_interaction_user_watermarks WHERE user_id=@id", new SqlParameter("@id", id));
                            saved.AddRange(await db.Database.SqlQuery<long>("SELECT id FROM dbo.copilot_interactions WHERE user_id=@id",
                                new SqlParameter("@id", id)).ToListAsync());
                        }
                    }
                    // Between the runs, with capture on as it was when the run stopped.
                    foreach (var id in userIds) searches.Add(await PersonSearchAsync(sink, id, now, next));
                },
                afterCycle: async (cycle, userIds) =>
                {
                    if (cycle == 1) foreach (var id in userIds) searches.Add(await PersonSearchAsync(sink, id, now, next));
                });

            Assert.IsNull(result.Error);
            CollectionAssert.AreEqual(new[] { ResultStates.Unavailable, ResultStates.Unavailable, ResultStates.Content, ResultStates.Content }, searches,
                "A search over the replayed period never says there was no activity while the content is missing, and finds it once restored: "
                + string.Join(", ", searches));
            Assert.AreEqual(0, result.Run.InteractionsSaved, "The second cycle read only messages saved already.");
            Assert.AreEqual(4, saved.Count, "A prompt and a response for each person.");
            CollectionAssert.AreEquivalent(saved, sink.Bodies.Select(b => b.InteractionId).ToList(), "Every saved message's text is stored, by its saved id.");
            Assert.AreEqual(2, sink.Summaries.Count(s => s.Outcome == ResponseSummaryOutcome.Summary), "Each response is summarised once.");
            Assert.AreEqual(2, model.Inputs.Count);
            CollectionAssert.AreEquivalent(result.UserIds, sink.Reads.Select(r => r.UserId).ToList(), "Both people are then recorded as read.");
            var firstRead = sink.Calls.IndexOf("reads");
            Assert.IsTrue(sink.Calls.LastIndexOf("bodies") < firstRead && sink.Calls.LastIndexOf("summaries") < firstRead,
                $"Content is stored before anyone is recorded as read: {string.Join(", ", sink.Calls)}.");
        }

        /// <summary>
        /// F1: a cycle whose flush could neither store some text nor record a gap for it withholds its people's reads, while
        /// their watermarks move on. The next cycle reads those messages again in the overlap and drops them as saved, and it
        /// stores their text before it records the reads.
        /// </summary>
        [TestMethod]
        public async Task Import_TextAnEarlierCycleLostWithoutAGap_IsRestoredFromTheOverlap_BeforeTheReadIsRecorded()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var sink = new FakeSink { BodyFailure = () => new TimeoutException(), GapFailure = () => new TimeoutException() };
            var readsAfterFirstCycle = -1;

            var result = await ImportTwoUsersAsync(now, cap: 2, sink: sink, laterCycles: new[] { now.AddMinutes(30) },
                source: upns => new WindowSource(Prompt("overlap-prompt", InTheOverlap(now), "Contoso synthetic prompt")),
                beforeCycle: (cycle, userIds) =>
                {
                    if (cycle == 1)
                    {
                        readsAfterFirstCycle = sink.ReadCalls.Count;
                        sink.BodyFailure = sink.GapFailure = null;
                    }
                    return Task.CompletedTask;
                });

            Assert.IsNull(result.Error);
            Assert.AreEqual(0, readsAfterFirstCycle, "The first cycle let text go without a gap, so it recorded nobody as read.");
            Assert.AreEqual(0, result.Run.InteractionsSaved, "The second cycle read only messages saved already.");
            Assert.AreEqual(2, sink.Bodies.Count, "Both prompts' text is stored by the second cycle.");
            CollectionAssert.AreEquivalent(result.UserIds, sink.Reads.Select(r => r.UserId).ToList());
            Assert.IsTrue(sink.Calls.LastIndexOf("bodies") < sink.Calls.IndexOf("reads"), string.Join(", ", sink.Calls));
            Assert.AreEqual(1, sink.Passes.Count, "The second cycle read everyone and accounted for all it read, so it records a pass.");
        }

        /// <summary>
        /// F1: in the steady state the overlap reads messages whose content is held already. The chunk asks the database once,
        /// stores nothing again, never calls the model, and records the reads.
        /// </summary>
        [TestMethod]
        public async Task Import_OverlapDuplicatesWithTheirContent_CostOneProbe_AndNoStoreOrModelCall()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var model = new FakeSummariser();
            var sink = new FakeSink();
            var before = (Bodies: -1, Summaries: -1, Inputs: -1, ReadCalls: -1, Probes: -1);

            var result = await ImportTwoUsersAsync(now, cap: 2, sink: sink, summariser: model, laterCycles: new[] { now.AddMinutes(30) },
                source: upns => new WindowSource(
                    Prompt("steady-prompt", InTheOverlap(now), "Contoso synthetic prompt"),
                    Response("steady-response", InTheOverlap(now).AddSeconds(1), "Contoso synthetic answer")),
                beforeCycle: (cycle, userIds) =>
                {
                    if (cycle == 1) before = (sink.Bodies.Count, sink.Summaries.Count, model.Inputs.Count, sink.ReadCalls.Count, sink.ProbeCalls.Count);
                    return Task.CompletedTask;
                });

            Assert.IsNull(result.Error);
            Assert.AreEqual((4, 2, 2, 1, 0), before, "The first cycle stored both people's text, summarised both responses and recorded both reads.");
            Assert.AreEqual(1, sink.ProbeCalls.Count, "One probe for the chunk's duplicates.");
            Assert.AreEqual(4, sink.ProbeCalls.Single().Count);
            Assert.AreEqual(4, sink.Bodies.Count, "Nothing is stored again.");
            Assert.AreEqual(2, sink.Summaries.Count);
            Assert.AreEqual(2, model.Inputs.Count, "No model call for content that is held.");
            Assert.AreEqual(2, sink.ReadCalls.Count, "The second cycle records the reads.");
            CollectionAssert.AreEquivalent(result.UserIds, sink.ReadCalls[1].Reads.Select(r => r.UserId).ToList());
        }

        /// <summary>
        /// F1: when the database can't be asked whether messages read again have their content, the chunk's reads are
        /// withheld and the cycle records no pass, and the import carries on. Here the first cycle lost the text without a
        /// gap, so the content is missing when the probe fails, and a search over the replayed period says it is unavailable,
        /// never that there was no activity.
        /// </summary>
        [TestMethod]
        public async Task Import_AProbeFailure_WithholdsTheReads_AndThePass_AndTheImportCarriesOn()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var next = now.AddMinutes(30);
            var sink = new FakeSink { BodyFailure = () => new TimeoutException(), GapFailure = () => new TimeoutException() };
            var searches = new List<string>();

            var result = await ImportTwoUsersAsync(now, cap: 2, sink: sink, laterCycles: new[] { next },
                source: upns => new WindowSource(Prompt("probe-prompt", InTheOverlap(now), "Contoso synthetic prompt")),
                beforeCycle: (cycle, userIds) =>
                {
                    if (cycle == 1)
                    {
                        sink.BodyFailure = sink.GapFailure = null;
                        sink.ProbeFailure = () => new TimeoutException();
                    }
                    return Task.CompletedTask;
                },
                afterCycle: async (cycle, userIds) =>
                {
                    if (cycle == 1) foreach (var id in userIds) searches.Add(await PersonSearchAsync(sink, id, now, next));
                });

            Assert.IsNull(result.Error, "A probe failure is never fatal to the import.");
            CollectionAssert.AreEqual(new[] { ResultStates.Unavailable, ResultStates.Unavailable }, searches,
                "The probe failed while the text was missing, so a search over the replayed period must not say there was no activity: "
                + string.Join(", ", searches));
            Assert.AreEqual(0, result.Run.UsersFailed);
            Assert.AreEqual(1, sink.ProbeAttempts, "The second cycle read both prompts again in the overlap and asked about them once.");
            Assert.AreEqual(0, sink.Bodies.Count, "Nothing was restored.");
            Assert.AreEqual(0, sink.ReadCalls.Count, "No reads: the first cycle lost text without a gap, the second could not ask about it.");
            Assert.AreEqual(0, sink.Passes.Count, "Nor a pass.");
        }

        /// <summary>
        /// A user scope purge deletes a person's watermark, and their read record with it, before it deletes their
        /// conversations, and the import saves a watermark that is missing. So when the purge's fence says one may have run
        /// since a chunk started, the chunk's reads only extend records that exist: a person without one is left "not read",
        /// never "no activity", and the cycle records no pass, while a record that exists is still extended.
        /// </summary>
        [TestMethod]
        public async Task Import_WhenAUserScopePurgeMayHaveRun_ReadsOnlyExtendRecordsThatExist()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var readTo = now.AddSeconds(-CopilotInteractionHistoryImporter.WatermarkOverlapSeconds);

            foreach (var purgeMayHaveRun in new[] { false, true })
            {
                var sink = new FakeSink();
                var asked = new List<DateTime>();
                var searches = new List<string>();
                var result = await ImportTwoUsersAsync(now, cap: 2, sink: sink, source: upns => new WindowSource(),
                    scopePurgeMayOverlap: (since, token) => { lock (asked) asked.Add(since); return Task.FromResult(purgeMayHaveRun); },
                    afterCycle: async (cycle, userIds) =>
                    {
                        foreach (var id in userIds) searches.Add(await PersonSearchAsync(sink, id, readTo, now));
                    });

                Assert.IsNull(result.Error);
                CollectionAssert.AreEqual(new[] { now }, asked, "Asked once for the chunk, about the time it started.");
                Assert.AreEqual(purgeMayHaveRun, sink.ReadCalls.Single().ExtendOnly);
                var expected = purgeMayHaveRun ? ResultStates.Unavailable : ResultStates.NoActivity;
                CollectionAssert.AreEqual(new[] { expected, expected }, searches, string.Join(", ", searches));
                Assert.AreEqual(purgeMayHaveRun ? 0 : 1, sink.Passes.Count, "People left unrecorded keep the cycle from recording a pass.");
            }

            var next = now.AddMinutes(30);
            var extending = new FakeSink();
            var purgeRunning = false;
            var extended = await ImportTwoUsersAsync(now, cap: 2, sink: extending, source: upns => new WindowSource(), laterCycles: new[] { next },
                beforeCycle: (cycle, userIds) => { purgeRunning = cycle == 1; return Task.CompletedTask; },
                scopePurgeMayOverlap: (since, token) => Task.FromResult(purgeRunning));

            Assert.IsNull(extended.Error);
            CollectionAssert.AreEqual(new[] { false, true }, extending.ReadCalls.Select(c => c.ExtendOnly).ToList());
            foreach (var id in extended.UserIds)
                Assert.AreEqual(next.AddSeconds(-CopilotInteractionHistoryImporter.WatermarkOverlapSeconds), extending.RecordOf(id).To,
                    "A record that exists is still extended.");
            Assert.AreEqual(2, extending.Passes.Count, "Everyone's record was extended, so the second cycle records its pass too.");
        }

        /// <summary>A fence that can't be read means a purge may have run: the cycle asks no more, every chunk only extends
        /// records, and the cycle warns once, naming the failure's type but not its message.</summary>
        [TestMethod]
        public async Task Import_WhenTheScopePurgeFenceCannotBeRead_ReadsOnlyExtendRecords_AndWarnsOnce()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            using (var captured = new CapturedAnalyticsLogger())
            {
                var sink = new FakeSink();
                var checks = 0;
                var result = await ImportTwoUsersAsync(now, cap: 2, sink: sink, source: upns => new WindowSource(), userChunkSize: 1,
                    logger: captured.Logger,
                    scopePurgeMayOverlap: (since, token) =>
                    {
                        Interlocked.Increment(ref checks);
                        throw new InvalidOperationException("Contoso synthetic storage failure");
                    });

                Assert.IsNull(result.Error, "A fence that can't be read never fails the import.");
                Assert.AreEqual(1, checks, "The second chunk doesn't ask again.");
                Assert.AreEqual(2, sink.ReadCalls.Count);
                Assert.IsTrue(sink.ReadCalls.All(c => c.ExtendOnly));
                Assert.AreEqual(0, sink.Passes.Count);
                var warnings = captured.Messages(Microsoft.ApplicationInsights.DataContracts.SeverityLevel.Warning)
                    .Where(m => m.Contains("could not check whether a user scope purge is running")).ToList();
                Assert.AreEqual(1, warnings.Count, string.Join(Environment.NewLine, warnings));
                StringAssert.Contains(warnings[0], "(InvalidOperationException), so for the rest of this cycle read records are only " +
                    "extended, without checking again. The next cycle checks again.");
                Assert.IsFalse(warnings[0].Contains("Contoso"), warnings[0]);
            }
        }

        /// <summary>
        /// A fence that doesn't answer holds up one chunk a cycle, not every chunk: once a check has timed out, the cycle's
        /// later chunks only extend records without asking, and the next cycle asks again.
        /// </summary>
        [TestMethod]
        public async Task Import_WhenTheScopePurgeFenceDoesNotAnswer_AsksOnceACycle_AndOnlyExtends()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            using (var captured = new CapturedAnalyticsLogger())
            {
                var sink = new FakeSink();
                var checks = 0;
                var checksByCycle = new List<int>();
                var result = await ImportTwoUsersAsync(now, cap: 2, sink: sink, source: upns => new WindowSource(), userChunkSize: 1,
                    laterCycles: new[] { now.AddMinutes(30) }, clock: new SettableClock(), logger: captured.Logger,
                    scopePurgeFenceTimeout: TimeSpan.FromMilliseconds(200),
                    scopePurgeMayOverlap: (since, token) =>
                    {
                        Interlocked.Increment(ref checks);
                        return new TaskCompletionSource<bool>().Task;
                    },
                    afterCycle: (cycle, userIds) => { checksByCycle.Add(Volatile.Read(ref checks)); return Task.CompletedTask; });

                Assert.IsNull(result.Error);
                CollectionAssert.AreEqual(new[] { 1, 2 }, checksByCycle, "One check a cycle, and the next cycle asks again.");
                Assert.AreEqual(4, sink.ReadCalls.Count, "Two chunks a cycle.");
                Assert.IsTrue(sink.ReadCalls.All(c => c.ExtendOnly), "The chunk that wasn't checked only extends records too.");
                var warnings = captured.Messages(Microsoft.ApplicationInsights.DataContracts.SeverityLevel.Warning)
                    .Where(m => m.Contains("could not check whether a user scope purge is running")).ToList();
                Assert.AreEqual(2, warnings.Count, string.Join(Environment.NewLine, warnings));
                foreach (var warning in warnings)
                    StringAssert.Contains(warning, "(TimeoutException), so for the rest of this cycle read records are only extended, " +
                        "without checking again. The next cycle checks again.");
            }
        }

        /// <summary>
        /// The fence is asked about the time the chunk started, not the time its reads are recorded. A purge revokes one
        /// person's read record and ends while the chunk is still reading Graph, so it ended after the chunk started but more
        /// than the clocks' allowance before the reads are recorded. The chunk still only extends records: the other person's
        /// record is extended, the revoked one is not started again, and no pass is recorded.
        /// </summary>
        [TestMethod]
        public async Task Import_WhenAUserScopePurgeEndsWhileTheChunkReads_AsksAboutTheChunkStart_AndOnlyExtends()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            var next = now.AddMinutes(30);
            var purgeEnded = next.AddMinutes(1);
            var recorded = purgeEnded + global::Common.Entities.State.UsageReportCoverageStore.ScopePurgeClockSkew + TimeSpan.FromMinutes(1);
            var clock = new SettableClock();
            var fence = new global::Common.Entities.State.UsageReportCoverageStore(
                new global::Common.Entities.State.InMemoryKeyValueStore(), durable: true);
            var sink = new FakeSink();
            var asked = new List<DateTime>();
            var cycleNow = -1;
            var loads = 0;
            var revoked = 0;
            var result = await ImportTwoUsersAsync(now, cap: 2, sink: sink, laterCycles: new[] { next }, clock: clock, graphLoadParallelism: 1,
                source: upns => new AfterLoadSource(new WindowSource(), async () =>
                {
                    // Both people's windows are taken by now; the purge runs and ends before the chunk records its reads.
                    if (cycleNow != 1 || Interlocked.Increment(ref loads) != 2) return;
                    await fence.StartScopePurgeAsync("contoso-synthetic-purge", () => Task.CompletedTask);
                    sink.Revoke(revoked);
                    await fence.EndScopePurgeAsync("contoso-synthetic-purge", purgeEnded);
                    clock.UtcNow = recorded;
                }),
                beforeCycle: (cycle, userIds) => { cycleNow = cycle; revoked = userIds[1]; return Task.CompletedTask; },
                scopePurgeMayOverlap: (since, token) =>
                {
                    lock (asked) asked.Add(since);
                    return fence.ScopePurgeMayOverlapAsync(since, token);
                });

            Assert.IsNull(result.Error);
            Assert.AreEqual(2, loads, "The purge ran during the second cycle's load.");
            CollectionAssert.AreEqual(new[] { false, true }, sink.ReadCalls.Select(c => c.ExtendOnly).ToList(),
                "A purge that ended after the chunk started means the chunk only extends records.");
            var kept = result.UserIds[0];
            var firstRead = sink.ReadCalls[0].Reads.Single(r => r.UserId == kept);
            var secondRead = sink.ReadCalls[1].Reads.Single(r => r.UserId == kept);
            Assert.AreEqual(next.AddSeconds(-CopilotInteractionHistoryImporter.WatermarkOverlapSeconds), secondRead.ReadToUtc);
            Assert.AreEqual(((DateTime?)firstRead.WindowFromUtc, (DateTime?)secondRead.ReadToUtc), sink.RecordOf(kept),
                "The other person's record is extended.");
            Assert.IsNull(sink.RecordOf(revoked).To, "The revoked record is not started again.");
            Assert.AreEqual(1, sink.Passes.Count, "Only the first cycle records a pass.");
            CollectionAssert.AreEqual(new[] { now, next }, asked, "Each chunk asks about the time it started.");
        }

        /// <summary>
        /// A1: the content memory cap leaves a user of the last chunk unloaded, and the prompt budget is reached before the
        /// chunk that would carry them. That user is still due, so the budget line and the finish line count them as deferred,
        /// and they are neither called nor given a watermark, which is what puts them first next run.
        /// </summary>
        [TestMethod]
        public async Task Import_BudgetReachedWhileAUserIsCarriedOver_CountsThatUserAsDeferred()
        {
            LocalDbConnectionStringOrInconclusive();
            var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            RecordingSource source = null;
            var watermarked = -1;
            using (var captured = new CapturedAnalyticsLogger())
            {
                var result = await ImportTwoUsersAsync(now, cap: 2,
                    source: upns => source = new RecordingSource(upns, new PerUserSource(now.AddMinutes(-10), null)),
                    enricher: new CountingCognitiveEnricher(), configure: s => s.CopilotInteractionCognitiveMaxPromptsPerCycle = 1,
                    graphLoadParallelism: 1, contentChunkBudgetBytes: 1, logger: captured.Logger,
                    afterCycle: async (cycle, userIds) =>
                    {
                        using (var db = new AnalyticsEntitiesContext())
                            watermarked = await db.CopilotInteractionUserWatermarks.CountAsync(w => userIds.Contains(w.UserId));
                    });

                Assert.IsNull(result.Error);
                Assert.AreEqual(1, source.Loads.Count, "The first user filled the 1-byte cap, so the second was carried over, then the budget stopped the import.");
                Assert.AreEqual(1, watermarked, "The carried user's watermark is left alone.");
                var information = captured.Messages(Microsoft.ApplicationInsights.DataContracts.SeverityLevel.Information);
                StringAssert.Contains(information.Single(m => m.Contains("reached CopilotInteractionCognitiveMaxPromptsPerCycle")),
                    "the remaining 1 due user(s) are deferred");
                StringAssert.Contains(information.Single(m => m.Contains("Copilot interaction history import finished")),
                    "budget reached; 1 due user(s) deferred");
            }
        }

        #endregion

        #region Helpers

        /// <summary>Two synthetic users in a pilot group, imported once through the real importer and SQL, with content going
        /// to <paramref name="sink"/>. <paramref name="source"/>, given the two user principal names, replaces the default
        /// of one prompt each. <paramref name="watermarks"/> seeds the users' watermarks, in the order of their names, and
        /// each of <paramref name="laterCycles"/> runs the import again at that time with the same source and sink. The
        /// users, their rows and the runs are removed afterwards; <c>UserIds</c> are the users' ids, in the order of their
        /// names, and <c>Run</c> is the last run. With <paramref name="summariser"/>, responses are summarised too, and
        /// <paramref name="beforeCycle"/> runs before each cycle with its index (0 first) and the users' ids, and
        /// <paramref name="afterCycle"/> after it, while the users' rows are still there. <paramref name="enricher"/>,
        /// <paramref name="configure"/>, <paramref name="graphLoadParallelism"/>, <paramref name="contentChunkBudgetBytes"/>,
        /// <paramref name="logger"/>, <paramref name="scopePurgeMayOverlap"/> and <paramref name="scopePurgeFenceTimeout"/> replace
        /// the importer's defaults: no scoring, the settings above, the default parallelism and memory cap, a console-only log,
        /// no user scope purge and the 30-second limit on checking for one. With <paramref name="clock"/>, one importer runs
        /// every cycle, and the clock is set to each cycle's time before it starts; the test may move it on during a cycle.</summary>
        private static async Task<(string Error, FakeSink Sink, CopilotInteractionImportLog Run, int[] UserIds)> ImportTwoUsersAsync(DateTime now, int cap,
            Action<AiInteractionLoadResult> shapeSecond = null, FakeSink sink = null, Func<string[], IAiInteractionSourceLoader> source = null,
            int userChunkSize = 0, IAnalyticsDbContextFactory dbContextFactory = null, DateTime?[] watermarks = null, DateTime[] laterCycles = null,
            IResponseSummaryBackend summariser = null, Func<int, int[], Task> beforeCycle = null, Func<int, int[], Task> afterCycle = null,
            IInteractionCognitiveEnricher enricher = null, Action<AppConfig> configure = null, int graphLoadParallelism = 0,
            long contentChunkBudgetBytes = ConversationContentCapture.DefaultChunkBudgetBytes, AnalyticsLogger logger = null,
            Func<DateTime, CancellationToken, Task<bool>> scopePurgeMayOverlap = null, SettableClock clock = null,
            TimeSpan? scopePurgeFenceTimeout = null)
        {
            sink = sink ?? new FakeSink();
            sink.Status = new ConversationContentStatus
            {
                Installed = true, CallerIsService = true, FullCaptureEnabled = true, FullCaptureSinceUtc = now.AddDays(-1), RetentionDays = 30,
                SummariesEnabled = summariser != null, SummariesSinceUtc = summariser != null ? now.AddDays(-1) : (DateTime?)null
            };
            if (summariser != null) sink.SummariesSince = now.AddDays(-1);
            var upns = new[] { "pass-a-", "pass-b-" }.Select(p => p + Guid.NewGuid().ToString("N") + "@contoso.com").ToArray();
            var userIds = new List<int>();
            var runIds = new List<int>();
            try
            {
                using (var db = new AnalyticsEntitiesContext())
                {
                    for (var i = 0; i < upns.Length; i++)
                    {
                        var user = new User { UserPrincipalName = upns[i], AccountEnabled = true };
                        db.users.Add(user);
                        await db.SaveChangesAsync();
                        userIds.Add(user.ID);
                        if (watermarks?[i] != null)
                        {
                            db.CopilotInteractionUserWatermarks.Add(new CopilotInteractionUserWatermark { UserId = user.ID, LastInteractionUtc = watermarks[i] });
                            await db.SaveChangesAsync();
                        }
                    }
                }

                var settings = new AppConfig
                {
                    CopilotInteractionHistoryMaxUsersPerCycle = cap,
                    ConversationContent = ConversationContentSettings.Read(name =>
                        name == ConversationContentSettings.FullCaptureEnabledName
                        || (summariser != null && name == ConversationContentSettings.SummariesEnabledName) ? "true" : null)
                };
                configure?.Invoke(settings);
                var loader = source?.Invoke(upns)
                    ?? new PerUserSource(now.AddMinutes(-10), (upn, result) => { if (upn == upns[1]) shapeSecond?.Invoke(result); });
                CopilotInteractionImportLog run = null;
                CopilotInteractionHistoryImporter importer = null;
                var cycleIndex = 0;
                foreach (var cycle in new[] { now }.Concat(laterCycles ?? Array.Empty<DateTime>()))
                {
                    if (clock != null) clock.UtcNow = cycle;
                    if (beforeCycle != null) await beforeCycle(cycleIndex, userIds.ToArray());
                    cycleIndex++;
                    if (importer == null || clock == null)
                    {
                        importer = new CopilotInteractionHistoryImporter(logger ?? AnalyticsLogger.ConsoleOnlyTracer(), settings, loader,
                            enricher ?? new DisabledCognitiveEnricher(), new Pilot(upns), new UserGroupsFilterModel("Contoso synthetic pilot"),
                            dbContextFactory: dbContextFactory, userChunkSize: userChunkSize, graphLoadParallelism: graphLoadParallelism,
                            clock: (IClock)clock ?? new FixedClock(cycle), promptClassifier: new PromptCategoryClassifier(null, null),
                            promptRunStore: new global::Common.Entities.PromptCategories.PromptCategoryRunStore(new global::Common.Entities.State.InMemoryKeyValueStore()))
                        {
                            ConversationContentSink = sink,
                            ResponseSummaryBackend = summariser,
                            ConversationContentChunkBudgetBytes = contentChunkBudgetBytes,
                            ScopePurgeMayOverlap = scopePurgeMayOverlap ?? NoScopePurge
                        };
                        if (scopePurgeFenceTimeout != null) importer.ScopePurgeFenceTimeout = scopePurgeFenceTimeout.Value;
                    }
                    run = await importer.ImportAsync();
                    runIds.Add(run.ID);
                    if (afterCycle != null) await afterCycle(cycleIndex - 1, userIds.ToArray());
                }
                return (run.Error, sink, run, userIds.ToArray());
            }
            finally
            {
                using (var db = new AnalyticsEntitiesContext())
                {
                    foreach (var id in userIds)
                        await db.Database.ExecuteSqlCommandAsync(
                            @"DELETE dbo.copilot_interactions WHERE user_id=@id;
                              DELETE dbo.copilot_interaction_sessions WHERE user_id=@id;
                              DELETE dbo.copilot_interaction_user_watermarks WHERE user_id=@id;
                              DELETE dbo.users WHERE id=@id;", new SqlParameter("@id", id));
                    foreach (var id in runIds)
                        await db.Database.ExecuteSqlCommandAsync("DELETE dbo.copilot_interaction_import_log WHERE id=@id", new SqlParameter("@id", id));
                }
            }
        }

        /// <summary>A time the next complete read reads again: after its window's start, which is <paramref name="previousEnd"/>
        /// less the overlap and the 4 ms rounding allowance, and before <paramref name="previousEnd"/>, where the previous
        /// window ended.</summary>
        private static DateTime InTheOverlap(DateTime previousEnd) =>
            previousEnd.AddSeconds(1 - CopilotInteractionHistoryImporter.WatermarkOverlapSeconds);

        /// <summary>
        /// What an audited search for one person over the overlap before <paramref name="previousEnd"/> reports, decided as the
        /// portal decides it: the status the database would give from what the import recorded in <paramref name="sink"/>
        /// (the switches, and the person's read interval as <c>record_user_reads</c> builds it), then <c>Evaluate</c>, then
        /// <c>ResultState</c> with the row count the read returns: the person's messages in the period with content held.
        /// </summary>
        private static async Task<string> PersonSearchAsync(FakeSink sink, int userId, DateTime previousEnd, DateTime nowUtc)
        {
            var fromUtc = previousEnd.AddSeconds(-CopilotInteractionHistoryImporter.WatermarkOverlapSeconds);
            List<long> ids;
            using (var db = new AnalyticsEntitiesContext())
                ids = await db.Database.SqlQuery<long>("SELECT id FROM dbo.copilot_interactions WHERE user_id=@id", new SqlParameter("@id", userId)).ToListAsync();

            var (readFrom, readTo) = sink.RecordOf(userId);

            bool InPeriod(DateTime createdUtc) => createdUtc >= fromUtc && createdUtc < previousEnd;
            var status = new ConversationContentStatus
            {
                Installed = true, CallerIsService = true, StateRecorded = true,
                FullCaptureEnabled = sink.Status.FullCaptureEnabled, FullCaptureSinceUtc = sink.Status.FullCaptureSinceUtc,
                SummariesEnabled = sink.Status.SummariesEnabled, SummariesSinceUtc = sink.Status.SummariesSinceUtc,
                RetentionDays = sink.Status.RetentionDays,
                UserReadFromUtc = readFrom, UserReadToUtc = readTo,
                PeriodBodyGapItems = sink.Gaps.Where(g => g.Kind == CaptureGapKind.Bodies && g.Oldest < previousEnd && g.Newest >= fromUtc).Sum(g => (long)g.Items),
                PeriodSummaryGapItems = sink.Gaps.Where(g => g.Kind == CaptureGapKind.Summaries && g.Oldest < previousEnd && g.Newest >= fromUtc).Sum(g => (long)g.Items)
            };
            var coverage = Coverage.Evaluate(status, fromUtc, previousEnd, nowUtc, forPerson: true);
            var rows = sink.Bodies.Where(b => ids.Contains(b.InteractionId) && InPeriod(b.CreatedUtc)).Select(b => b.InteractionId)
                .Union(sink.Summaries.Where(s => ids.Contains(s.InteractionId) && InPeriod(s.CreatedUtc)).Select(s => s.InteractionId))
                .Count();
            return Coverage.ResultState(rows, coverage);
        }

        private static ConversationContentCapture NewCapture(FakeSink sink, DateTime? bodiesFrom = null, DateTime? summariesFrom = null,
            IResponseSummaryBackend summariser = null, int summaryCap = 1000, long chunkBudgetBytes = ConversationContentCapture.DefaultChunkBudgetBytes,
            Microsoft.Extensions.Logging.ILogger logger = null, TimeSpan? summaryBudget = null, Func<TimeSpan> summaryElapsed = null,
            Func<TimeSpan, CancellationTokenSource> newSummaryBudget = null) =>
            new ConversationContentCapture(logger ?? new RecordingLogger(), sink, bodiesFrom, summariesFrom, summariser, false, "contoso-summary",
                summaryCap, summaryBudget ?? TimeSpan.FromMinutes(5), chunkBudgetBytes, summaryElapsed, newSummaryBudget);

        /// <summary>What the importer does between Collect and the flush: one entity per stats row, tracked before the save
        /// and given its id by it.</summary>
        private static Dictionary<InteractionStats, CopilotInteraction> Save(ConversationContentCapture capture, IList<InteractionStats> stats, long firstId)
        {
            var entities = new Dictionary<InteractionStats, CopilotInteraction>();
            foreach (var s in stats)
            {
                var entity = new CopilotInteraction();
                capture.Track(entity, s);
                entities[s] = entity;
            }
            var id = firstId;
            foreach (var entity in entities.Values) entity.ID = id++;
            return entities;
        }

        private static InteractionBodyRow Body(long id, int bytes) => new InteractionBodyRow
        {
            InteractionId = id,
            Format = ConversationContentFormat.Text,
            CharCount = 1,
            Body = new byte[bytes],
            CreatedUtc = Epoch
        };

        private static UserReadRow ReadOf(int userId) => new UserReadRow { UserId = userId, WindowFromUtc = Epoch, ReadToUtc = Epoch.AddHours(1) };

        private static AiInteraction Prompt(string id, DateTime created, string text) => new AiInteraction
        {
            Id = id, SessionId = "synthetic-thread", RequestId = "synthetic-request-" + id, InteractionType = InteractionTypes.UserPrompt,
            CreatedDateTime = created, Body = new AiInteractionBody { ContentType = "text", Content = text }
        };

        private static AiInteraction Response(string id, DateTime created, string text) => new AiInteraction
        {
            Id = id, SessionId = "synthetic-thread", RequestId = "synthetic-request-" + id, InteractionType = InteractionTypes.AiResponse,
            CreatedDateTime = created, Body = new AiInteractionBody { ContentType = "text", Content = text }
        };

        /// <summary>A synthetic copy of the shape of the Microsoft 365 Copilot Chat response in the Graph v1.0
        /// getAllEnterpriseInteractions example, deserialised the way the importer deserialises Graph's JSON.</summary>
        private static AiInteraction ChatResponseShape(string answer, string id = "response", DateTime? created = null)
        {
            var card = new JObject
            {
                ["type"] = "AdaptiveCard",
                ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
                ["version"] = "1.5",
                ["body"] = new JArray
                {
                    new JObject { ["type"] = "TextBlock", ["id"] = "MessageTextField", ["text"] = answer, ["wrap"] = true },
                    new JObject { ["type"] = "TextBlock", ["id"] = "SourcesField", ["text"] = "Contoso synthetic sources [1](https://contoso.example/)" }
                }
            };
            var json = new JObject
            {
                ["id"] = id,
                ["sessionId"] = "synthetic-thread",
                ["requestId"] = "synthetic-request",
                ["appClass"] = "IPM.SkypeTeams.Message.Copilot.BizChat",
                ["interactionType"] = "aiResponse",
                ["conversationType"] = "bizchat",
                ["createdDateTime"] = (created ?? Epoch).ToString("o"),
                ["locale"] = "en-us",
                ["body"] = new JObject { ["contentType"] = "html", ["content"] = $"<attachment id=\"{ZeroGuid}\"></attachment>" },
                ["attachments"] = new JArray
                {
                    new JObject
                    {
                        ["attachmentId"] = ZeroGuid,
                        ["contentType"] = ConversationContentRendering.AdaptiveCardContentType,
                        ["contentUrl"] = null,
                        ["content"] = card.ToString(Formatting.None),
                        ["name"] = null
                    }
                }
            };
            return JsonConvert.DeserializeObject<AiInteraction>(json.ToString(), GraphAiInteractionSourceLoader.GraphJsonSettings);
        }

        private sealed class FakeSink : IConversationContentSink
        {
            public readonly List<InteractionBodyRow> Bodies = new List<InteractionBodyRow>();
            public readonly List<ResponseSummaryRow> Summaries = new List<ResponseSummaryRow>();
            public readonly List<(CaptureGapKind Kind, CaptureGapReason Reason, int Items, DateTime Oldest, DateTime Newest)> Gaps =
                new List<(CaptureGapKind, CaptureGapReason, int, DateTime, DateTime)>();
            public Func<Exception> BodyFailure;
            public Func<Exception> StatusFailure;
            public ConversationContentStatus Status = new ConversationContentStatus { Installed = true, CallerIsService = true };
            public int StatusCalls;

            public Task<ConversationContentStatus> GetStatusAsync(CancellationToken cancellationToken)
            {
                StatusCalls++;
                if (StatusFailure != null) throw StatusFailure();
                return Task.FromResult(Status);
            }

            public Task<int> CaptureBodiesAsync(IReadOnlyList<InteractionBodyRow> batch, CancellationToken cancellationToken)
            {
                if (BodyFailure != null) throw BodyFailure();
                lock (Bodies) Bodies.AddRange(batch);
                lock (Calls) Calls.Add("bodies");
                return Task.FromResult(batch.Count);
            }

            public Task<int> CaptureSummariesAsync(IReadOnlyList<ResponseSummaryRow> batch, CancellationToken cancellationToken)
            {
                lock (Summaries) Summaries.AddRange(batch);
                lock (Calls) Calls.Add("summaries");
                return Task.FromResult(batch.Count);
            }

            public bool SummariesOn = true;
            public DateTime SummariesSince = DateTime.MinValue;
            public Func<Exception> PolicyFailure;
            public int PolicyChecks;

            public Task<DateTime?> SummariesSwitchedOnSinceAsync(CancellationToken cancellationToken)
            {
                PolicyChecks++;
                if (PolicyFailure != null) throw PolicyFailure();
                return Task.FromResult(SummariesOn ? SummariesSince : (DateTime?)null);
            }

            public Task RecordCaptureGapAsync(CaptureGapKind kind, CaptureGapReason reason, int items, DateTime oldestCreatedUtc,
                DateTime newestCreatedUtc, CancellationToken cancellationToken)
            {
                if (GapFailure != null) throw GapFailure();
                lock (Gaps) Gaps.Add((kind, reason, items, oldestCreatedUtc, newestCreatedUtc));
                lock (Calls) Calls.Add("gap");
                return Task.CompletedTask;
            }

            public readonly List<(DateTime CoveredTo, bool FullCapture, bool Summaries)> Passes = new List<(DateTime, bool, bool)>();
            public Func<Exception> GapFailure;
            /// <summary>What the database answers when asked to record a pass; by default that it recorded it.</summary>
            public bool PassRecorded = true;
            public Func<Exception> PassFailure;

            public Task<bool> RecordCapturePassAsync(DateTime coveredToUtc, bool fullCaptureEnabled, bool summariesEnabled,
                CancellationToken cancellationToken)
            {
                Passes.Add((coveredToUtc, fullCaptureEnabled, summariesEnabled));
                if (PassFailure != null) throw PassFailure();
                return Task.FromResult(PassRecorded);
            }

            public readonly List<(List<UserReadRow> Reads, bool FullCapture, bool Summaries, bool ExtendOnly)> ReadCalls =
                new List<(List<UserReadRow>, bool, bool, bool)>();
            public Func<Exception> ReadsFailure;
            /// <summary>How many people the database records, given those sent; by default all of them, except that an
            /// extend-only call records only the people whose record it extends.</summary>
            public Func<IReadOnlyList<UserReadRow>, int> ReadsTaken;

            public IEnumerable<UserReadRow> Reads => ReadCalls.SelectMany(c => c.Reads);

            public Task<int> RecordUserReadsAsync(IReadOnlyList<UserReadRow> reads, bool fullCaptureEnabled, bool summariesEnabled,
                bool extendOnly, CancellationToken cancellationToken)
            {
                if (ReadsFailure != null) throw ReadsFailure();
                int taken;
                lock (ReadCalls)
                {
                    taken = ReadsTaken?.Invoke(reads)
                        ?? reads.Where(r => !extendOnly || Extends(r)).Select(r => r.UserId).Distinct().Count();
                    ReadCalls.Add((reads.ToList(), fullCaptureEnabled, summariesEnabled, extendOnly));
                }
                lock (Calls) Calls.Add("reads");
                return Task.FromResult(taken);
            }

            private bool Extends(UserReadRow read)
            {
                var record = RecordOf(read.UserId);
                return record.To != null && read.WindowFromUtc <= read.ReadToUtc && read.WindowFromUtc <= record.To;
            }

            private readonly Dictionary<int, int> _revokedBefore = new Dictionary<int, int>();

            /// <summary>Deletes a person's read record, as a user scope purge does: calls made so far no longer count for them.</summary>
            public void Revoke(int userId)
            {
                lock (ReadCalls) _revokedBefore[userId] = ReadCalls.Count;
            }

            /// <summary>A person's read record as <c>record_user_reads</c> builds it from the calls so far made with the
            /// database's switches since it was last revoked: a read whose window starts after the record's end starts it
            /// again, unless the call was extend-only, which never starts or restarts one.</summary>
            public (DateTime? From, DateTime? To) RecordOf(int userId)
            {
                DateTime? readFrom = null, readTo = null;
                var since = _revokedBefore.TryGetValue(userId, out var revokedAt) ? revokedAt : 0;
                foreach (var call in ReadCalls.Skip(since).Where(c => c.FullCapture == Status.FullCaptureEnabled && c.Summaries == Status.SummariesEnabled))
                    foreach (var read in call.Reads.Where(r => r.UserId == userId && r.WindowFromUtc <= r.ReadToUtc))
                    {
                        if (readTo == null || read.WindowFromUtc > readTo)
                        {
                            if (call.ExtendOnly) continue;
                            readFrom = read.WindowFromUtc;
                            readTo = read.ReadToUtc;
                        }
                        else if (read.ReadToUtc > readTo) readTo = read.ReadToUtc;
                    }
                return (readFrom, readTo);
            }

            /// <summary>Every call that stores or records something, in order: bodies, summaries, gap, probe, reads.</summary>
            public readonly List<string> Calls = new List<string>();
            public readonly List<List<InteractionProbeRow>> ProbeCalls = new List<List<InteractionProbeRow>>();
            public Func<Exception> ProbeFailure;
            /// <summary>The type of the saved message with this id; by default read from the test database, as
            /// <c>find_uncaptured</c> reads it.</summary>
            public Func<long, string> TypeOf;
            /// <summary>Every call to <c>find_uncaptured</c>, including those that fail.</summary>
            public int ProbeAttempts;

            /// <summary>What <c>find_uncaptured</c> decides, from <see cref="Status"/>'s switches and epochs and what this sink
            /// holds: content of a switched-on kind that is neither stored nor covered by a gap of that kind.</summary>
            public Task<IReadOnlyList<UncapturedInteraction>> FindUncapturedAsync(IReadOnlyList<InteractionProbeRow> rows, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref ProbeAttempts);
                if (ProbeFailure != null) throw ProbeFailure();
                lock (ProbeCalls) ProbeCalls.Add(rows.ToList());
                lock (Calls) Calls.Add("probe");
                var found = new List<UncapturedInteraction>();
                foreach (var row in rows)
                {
                    var type = (TypeOf ?? TypeInTestDatabase)(row.InteractionId);
                    bool Gap(CaptureGapKind kind) { lock (Gaps) return Gaps.Any(g => g.Kind == kind && g.Oldest <= row.CreatedUtc && g.Newest >= row.CreatedUtc); }
                    bool HasBody() { lock (Bodies) return Bodies.Any(b => b.InteractionId == row.InteractionId); }
                    bool HasSummary() { lock (Summaries) return Summaries.Any(s => s.InteractionId == row.InteractionId); }
                    var missingBody = Status.FullCaptureEnabled && Status.FullCaptureSinceUtc != null && row.CreatedUtc >= Status.FullCaptureSinceUtc
                        && (type == InteractionTypes.UserPrompt || type == InteractionTypes.AiResponse) && !HasBody() && !Gap(CaptureGapKind.Bodies);
                    var missingSummary = Status.SummariesEnabled && Status.SummariesSinceUtc != null && row.CreatedUtc >= Status.SummariesSinceUtc
                        && type == InteractionTypes.AiResponse && !HasSummary() && !Gap(CaptureGapKind.Summaries);
                    if (missingBody || missingSummary)
                        found.Add(new UncapturedInteraction { InteractionId = row.InteractionId, MissingBody = missingBody, MissingSummary = missingSummary });
                }
                return Task.FromResult<IReadOnlyList<UncapturedInteraction>>(found);
            }

            private static string TypeInTestDatabase(long interactionId)
            {
                using (var db = new AnalyticsEntitiesContext())
                    return db.Database.SqlQuery<string>(
                        "SELECT t.name FROM dbo.copilot_interactions i JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id WHERE i.id = @id",
                        new SqlParameter("@id", interactionId)).SingleOrDefault();
            }
        }

        private sealed class FakeSummariser : IResponseSummaryBackend
        {
            public readonly ConcurrentBag<string> Inputs = new ConcurrentBag<string>();

            public Task<ResponseSummaryResult> SummariseAsync(string response, CancellationToken cancellationToken)
            {
                Inputs.Add(response);
                if (response.Contains("refuse")) return Task.FromResult(new ResponseSummaryResult { Failure = "refused" });
                if (response.Contains("fail")) return Task.FromResult(new ResponseSummaryResult { Failure = "service-failure" });
                return Task.FromResult(new ResponseSummaryResult { Summary = "Contoso synthetic summary." });
            }
        }

        /// <summary>Runs an action on each call, such as spending the summary time budget, then returns a summary.</summary>
        private sealed class CallbackSummariser : IResponseSummaryBackend
        {
            private readonly Action _onCall;
            public int Calls;

            public CallbackSummariser(Action onCall) { _onCall = onCall; }

            public Task<ResponseSummaryResult> SummariseAsync(string response, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Calls);
                _onCall();
                return Task.FromResult(new ResponseSummaryResult { Summary = "Contoso synthetic summary." });
            }
        }

        private sealed class StubHandler : HttpMessageHandler
        {
            public Func<HttpResponseMessage> Reply;
            public Uri LastUri;
            public string LastBody;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                LastUri = request.RequestUri;
                LastBody = await request.Content.ReadAsStringAsync();
                return Reply();
            }
        }

        private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
        {
            public readonly List<string> Lines = new List<string>();
            /// <summary>Each line's level, at the line's index in <see cref="Lines"/>.</summary>
            public readonly List<Microsoft.Extensions.Logging.LogLevel> Levels = new List<Microsoft.Extensions.Logging.LogLevel>();
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
                Exception exception, Func<TState, Exception, string> formatter)
            {
                lock (Lines)
                {
                    Lines.Add(formatter(state, exception) + (exception != null ? " " + exception.Message : ""));
                    Levels.Add(logLevel);
                }
            }
        }

        private sealed class FixedClock : IClock
        {
            public FixedClock(DateTime now) { UtcNow = now; }
            public DateTime UtcNow { get; }
        }

        private sealed class SettableClock : IClock
        {
            private long _ticks;
            public DateTime UtcNow
            {
                get => new DateTime(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
                set => Interlocked.Exchange(ref _ticks, value.Ticks);
            }
        }

        private sealed class DisabledCognitiveEnricher : IInteractionCognitiveEnricher
        {
            public bool IsEnabled => false;
            public Task<int> EnrichAsync(IReadOnlyList<InteractionStats> stats, IReadOnlyList<string> bodies) => Task.FromResult(0);
        }

        /// <summary>Scores nothing, but reports every interaction it is given as a prompt sent, so the per-cycle budget fills.</summary>
        private sealed class CountingCognitiveEnricher : IInteractionCognitiveEnricher
        {
            public bool IsEnabled => true;
            public Task<int> EnrichAsync(IReadOnlyList<InteractionStats> stats, IReadOnlyList<string> bodies) => Task.FromResult(stats.Count);
        }

        private sealed class Pilot : IPilotGroupMemberResolver
        {
            private readonly string[] _upns;
            public Pilot(params string[] upns) { _upns = upns; }
            public Task<PilotGroupResolution> GetMemberUpnsAsync(UserGroupsFilterModel filter) =>
                Task.FromResult(new PilotGroupResolution(new HashSet<string>(_upns, StringComparer.OrdinalIgnoreCase)));
        }

        /// <summary>One synthetic prompt for each user, shaped per user by the test.</summary>
        private sealed class PerUserSource : IAiInteractionSourceLoader
        {
            private readonly DateTime _created;
            private readonly Action<string, AiInteractionLoadResult> _shape;
            public PerUserSource(DateTime created, Action<string, AiInteractionLoadResult> shape) { _created = created; _shape = shape; }
            public Task<bool> HasInteractionReadAccessAsync() => Task.FromResult(true);
            public Task<AiInteractionLoadResult> LoadInteractionsForUserAsync(User user, DateTime fromUtc, DateTime toUtc)
            {
                var result = new AiInteractionLoadResult
                {
                    Interactions = new[] { Prompt("p-" + Guid.NewGuid().ToString("N"), _created, "Contoso synthetic prompt") }
                };
                _shape?.Invoke(user.UserPrincipalName, result);
                return Task.FromResult(result);
            }
        }

        private sealed class FixedSource : IAiInteractionSourceLoader
        {
            private readonly AiInteraction[] _items;
            public FixedSource(AiInteraction[] items) { _items = items; }
            public Task<bool> HasInteractionReadAccessAsync() => Task.FromResult(true);
            public Task<AiInteractionLoadResult> LoadInteractionsForUserAsync(User user, DateTime fromUtc, DateTime toUtc) =>
                Task.FromResult(new AiInteractionLoadResult { Interactions = _items });
        }

        /// <summary>The same messages for everyone, but only those created inside the window the importer asks for, from its
        /// start up to but not including its end.</summary>
        private sealed class WindowSource : IAiInteractionSourceLoader
        {
            private readonly AiInteraction[] _items;
            public WindowSource(params AiInteraction[] items) { _items = items; }
            public Task<bool> HasInteractionReadAccessAsync() => Task.FromResult(true);
            public Task<AiInteractionLoadResult> LoadInteractionsForUserAsync(User user, DateTime fromUtc, DateTime toUtc) =>
                Task.FromResult(new AiInteractionLoadResult
                {
                    Interactions = _items.Where(i => i.CreatedDateTime >= fromUtc && i.CreatedDateTime < toUtc).ToArray()
                });
        }

        /// <summary>Passes each load on, then runs <c>afterLoad</c> before the importer sees the result: what happens while
        /// Graph is being read.</summary>
        private sealed class AfterLoadSource : IAiInteractionSourceLoader
        {
            private readonly IAiInteractionSourceLoader _inner;
            private readonly Func<Task> _afterLoad;
            public AfterLoadSource(IAiInteractionSourceLoader inner, Func<Task> afterLoad) { _inner = inner; _afterLoad = afterLoad; }
            public Task<bool> HasInteractionReadAccessAsync() => _inner.HasInteractionReadAccessAsync();
            public async Task<AiInteractionLoadResult> LoadInteractionsForUserAsync(User user, DateTime fromUtc, DateTime toUtc)
            {
                var result = await _inner.LoadInteractionsForUserAsync(user, fromUtc, toUtc);
                await _afterLoad();
                return result;
            }
        }

        /// <summary>Passes each load on, recording whose it was and where its window started, in the order they came.</summary>
        private sealed class RecordingSource : IAiInteractionSourceLoader
        {
            private readonly string[] _upns;
            private readonly IAiInteractionSourceLoader _inner;
            public readonly List<(string Upn, DateTime FromUtc)> Loads = new List<(string, DateTime)>();
            public RecordingSource(string[] upns, IAiInteractionSourceLoader inner) { _upns = upns; _inner = inner; }
            public int IndexOf(string upn) => Array.IndexOf(_upns, upn);
            public DateTime WindowStartOf(int index) { lock (Loads) return Loads.Single(l => l.Upn == _upns[index]).FromUtc; }
            public List<DateTime> WindowStartsOf(int index) { lock (Loads) return Loads.Where(l => l.Upn == _upns[index]).Select(l => l.FromUtc).ToList(); }
            public Task<bool> HasInteractionReadAccessAsync() => _inner.HasInteractionReadAccessAsync();
            public Task<AiInteractionLoadResult> LoadInteractionsForUserAsync(User user, DateTime fromUtc, DateTime toUtc)
            {
                lock (Loads) Loads.Add((user.UserPrincipalName, fromUtc));
                return _inner.LoadInteractionsForUserAsync(user, fromUtc, toUtc);
            }
        }

        /// <summary>Contexts whose save fails while it holds a new or changed interaction watermark.</summary>
        private sealed class WatermarkSaveFailsFactory : IAnalyticsDbContextFactory
        {
            public AnalyticsEntitiesContext Create() => new WatermarkSaveFailsContext();
        }

        private sealed class WatermarkSaveFailsContext : AnalyticsEntitiesContext
        {
            public WatermarkSaveFailsContext()
            {
                Database.SetInitializer<WatermarkSaveFailsContext>(null);
            }

            public override Task<int> SaveChangesAsync(CancellationToken cancellationToken)
            {
                if (ChangeTracker.Entries<CopilotInteractionUserWatermark>().Any(e => e.State == EntityState.Added || e.State == EntityState.Modified))
                    throw new TimeoutException("Synthetic watermark save failure.");
                return base.SaveChangesAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Graph's interaction history, for the real loader: one synthetic prompt per user on one page. A user in
        /// <see cref="LaterPageGone"/> has a second page, which answers 404 <c>ResourceNotFound</c>; a user in
        /// <see cref="Unavailable"/> gets that answer on the first page, and one in <see cref="Forbidden"/> a 403. A user in
        /// <see cref="Empty"/> gets one empty page. With <see cref="AttachmentContent"/> set, the prompt has one inline
        /// attachment whose content is that string.
        /// </summary>
        private sealed class InteractionPages : HttpMessageHandler
        {
            private const string NextPagePath = "/v1.0/synthetic-next-page/";
            private readonly DateTime _created;
            public readonly HashSet<string> LaterPageGone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public string AttachmentContent;

            public InteractionPages(DateTime created) { _created = created; }

            public GraphAiInteractionSourceLoader Loader() => new GraphAiInteractionSourceLoader(
                new WebJob.Office365ActivityImporter.Engine.Graph.ManualGraphCallClient(this, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
                null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri.AbsolutePath;
                if (path.StartsWith(NextPagePath, StringComparison.Ordinal)) return Task.FromResult(NotFound());

                // /v1.0/copilot/users/{user}/interactionHistory/getAllEnterpriseInteractions
                var user = Uri.UnescapeDataString(path.Split('/')[4]);
                if (Unavailable.Contains(user)) return Task.FromResult(NotFound());
                if (Forbidden.Contains(user))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("{\"error\":{\"code\":\"Forbidden\",\"message\":\"Synthetic.\"}}", System.Text.Encoding.UTF8, "application/json")
                    });

                var value = new JArray();
                if (!Empty.Contains(user))
                {
                    var prompt = JObject.Parse(JsonConvert.SerializeObject(
                        Prompt("p-" + Guid.NewGuid().ToString("N"), _created, "Contoso synthetic prompt"),
                        new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
                    if (AttachmentContent != null)
                        prompt["attachments"] = new JArray(new JObject { ["attachmentId"] = ZeroGuid, ["contentType"] = "text", ["content"] = AttachmentContent });
                    value.Add(prompt);
                }
                var page = new JObject { ["value"] = value };
                if (LaterPageGone.Contains(user)) page["@odata.nextLink"] = "https://graph.microsoft.com" + NextPagePath + Uri.EscapeDataString(user);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(page.ToString(Formatting.None), System.Text.Encoding.UTF8, "application/json")
                });
            }

            private static HttpResponseMessage NotFound() => new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"error\":{\"code\":\"ResourceNotFound\",\"message\":\"Synthetic.\"}}", System.Text.Encoding.UTF8, "application/json")
            };
        }

        #endregion
    }
}
