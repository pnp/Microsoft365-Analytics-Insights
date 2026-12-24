using Common.Entities;
using Common.Entities.Config;
using Common.Entities.Entities.AgentCosts;
using Common.Entities.State;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DataUtils.Http;
using WebJob.Office365ActivityImporter.Engine;
using WebJob.Office365ActivityImporter.Engine.AgentCosts;

namespace Tests.UnitTests
{
    /// <summary>
    /// The Copilot Studio per-agent import on Microsoft's Copilot Credit usage reports API (preview, #914): parsing the
    /// downloaded file, the submit / poll / download HTTP contract, resuming a pending report across cycles, and what each
    /// answer does to the billing connection's state. All synthetic: none of this has run against a live tenant.
    /// </summary>
    public partial class AgentCostImportTests
    {
        private const string OperationUrl =
            "https://api.powerplatform.com/copilotstudio/licensing/reports/FeatureDetailsPerResource/operations/00000000-0000-0000-0000-000000000001?api-version=2024-10-01";

        private const string DownloadUrl =
            "https://api.powerplatform.com/copilotstudio/licensing/reports/FeatureDetailsPerResource/files/synthetic-report.json.gz?api-version=2024-10-01";

        private const string DeprecatedPerUserRoute = "/licensing/entitlements/MCSMessages/users";

        /// <summary>
        /// The 18 properties a live tenant returned, in order, with synthetic values: unpopulated text is an empty string,
        /// the credit columns are two-decimal JSON numbers and the date carries no offset.
        /// </summary>
        private static readonly string ReportJson = @"[
  {""ConsumptionDate"":""2026-11-18T00:00:00"",""BillingPlatform"":""Synthetic"",""EnvironmentID"":""Default-00000000-0000-0000-0000-000000000000"",""EnvironmentName"":""Contoso (default)"",""EnvironmentType"":""Default"",""ResourceID"":""00000000-0000-0000-0000-0000000000a1"",""ResourceName"":""" + "Καλημέρα κόσμε" + @""",""ResourceType"":""Agent"",""Product"":""Copilot Studio"",""HarnessType"":"""",""ScenarioName"":"""",""Feature"":""Generative answer"",""Channel"":""Teams"",""KnowledgeSources"":"""",""ToolUsed"":"""",""LLMModel"":"""",""BilledCredits"":1.25,""NonBilledCredits"":0.50},
  {""ConsumptionDate"":""2026-11-18T00:00:00"",""BillingPlatform"":""Synthetic"",""EnvironmentID"":""Default-00000000-0000-0000-0000-000000000000"",""EnvironmentName"":""Contoso (default)"",""EnvironmentType"":""Default"",""ResourceID"":""00000000-0000-0000-0000-0000000000a1"",""ResourceName"":""" + "Καλημέρα κόσμε" + @""",""ResourceType"":""Agent"",""Product"":""Copilot Studio"",""HarnessType"":"""",""ScenarioName"":"""",""Feature"":""Generative answer"",""Channel"":""M365 Copilot"",""KnowledgeSources"":"""",""ToolUsed"":"""",""LLMModel"":"""",""BilledCredits"":2.10,""NonBilledCredits"":0.00},
  {""ConsumptionDate"":""2026-11-19T00:00:00"",""BillingPlatform"":"""",""EnvironmentID"":""00000000-0000-0000-0000-0000000000e2"",""EnvironmentName"":"""",""EnvironmentType"":"""",""ResourceID"":""00000000-0000-0000-0000-0000000000a2"",""ResourceName"":"""",""ResourceType"":"""",""Product"":""Copilot Studio"",""HarnessType"":"""",""ScenarioName"":"""",""Feature"":"""",""Channel"":"""",""KnowledgeSources"":"""",""ToolUsed"":"""",""LLMModel"":"""",""BilledCredits"":3.00,""NonBilledCredits"":0.25}
]";

        #region Report file parsing

        [TestMethod]
        [TestCategory("TimeZone")]
        public void ReportParser_GzippedJson_ReadsWhatTheImporterStores()
        {
            var rows = ReadReport(Gzip(ReportJson));

            Assert.AreEqual(3, rows.Count);
            var first = rows[0];
            Assert.AreEqual(new DateTime(2026, 11, 18), first.ConsumptionDate,
                "A date with no offset is that UTC day, on every host time zone.");
            Assert.AreEqual(DateTimeKind.Utc, first.ConsumptionDate.Value.Kind);
            Assert.AreEqual("Default-00000000-0000-0000-0000-000000000000", first.EnvironmentId, "Environment ids are not always bare GUIDs.");
            Assert.AreEqual("Contoso (default)", first.EnvironmentName);
            Assert.AreEqual("00000000-0000-0000-0000-0000000000a1", first.ResourceId);
            Assert.AreEqual(GreekAgentName, first.ResourceName, "Agent names are Unicode tenant data.");
            Assert.AreEqual("Generative answer", first.Feature);
            Assert.AreEqual(1.25m, first.BilledCredits);
            Assert.AreEqual(0.50m, first.NonBilledCredits);

            var sparse = rows[2];
            Assert.IsNull(sparse.EnvironmentName, "An empty string is 'not reported', not a name.");
            Assert.IsNull(sparse.ResourceName);
            Assert.IsNull(sparse.Feature);
            Assert.AreEqual(3.00m, sparse.BilledCredits);
        }

        [TestMethod]
        public void ReportParser_PlainOrTwiceCompressedJson_IsReadTheSame()
        {
            var plain = ReadReport(Encoding.UTF8.GetBytes(ReportJson));
            var twice = ReadReport(Gzip(Gzip(ReportJson)));
            var bom = ReadReport(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(ReportJson)).ToArray());

            Assert.AreEqual(3, plain.Count);
            Assert.AreEqual(3, twice.Count, "Content-Encoding gzip around an application/gzip body is decompressed both times.");
            Assert.AreEqual(3, bom.Count);
            Assert.AreEqual(plain.Sum(r => r.BilledCredits), twice.Sum(r => r.BilledCredits));
        }

        [TestMethod]
        public void ReportParser_Csv_IsReadByColumnName_WithQuotedValues()
        {
            var csv = "\uFEFFbilledcredits,ResourceName,ConsumptionDate,EnvironmentID,ResourceID,Feature,Channel,NonBilledCredits\r\n"
                + "1.50,\"Contoso \"\"HR\"\", helper\",2026-11-18T00:00:00,env-1,agent-1,Generative answer,Teams,0.25\r\n"
                + "\"2.00\",\"Multi\nline\",2026-11-19T00:00:00Z,env-1,agent-2,,,0\r\n";

            var rows = ReadReport(Gzip(csv));

            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual("Contoso \"HR\", helper", rows[0].ResourceName);
            Assert.AreEqual(1.50m, rows[0].BilledCredits);
            Assert.AreEqual(0.25m, rows[0].NonBilledCredits);
            Assert.AreEqual(new DateTime(2026, 11, 18), rows[0].ConsumptionDate);
            Assert.AreEqual("Multi\nline", rows[1].ResourceName);
            Assert.AreEqual(new DateTime(2026, 11, 19), rows[1].ConsumptionDate, "An explicit 'Z' is the same UTC day.");
            Assert.IsNull(rows[1].Feature);
            Assert.AreEqual(0, ReadReport(Gzip("ConsumptionDate,BilledCredits,NonBilledCredits\r\n")).Count,
                "A header-only CSV is the documented answer for a window without consumption.");
            Assert.AreEqual(0, ReadReport(Gzip("[]")).Count, "So is an empty JSON array.");
        }

        /// <summary>
        /// The import replaces each day it reads, so a body that cannot be read completely must fail the read: stored as if
        /// it were whole, it would delete figures its missing rows would have supplied.
        /// </summary>
        [DataTestMethod]
        [DataRow("", DisplayName = "No body at all")]
        [DataRow("[{\"ConsumptionDate\":\"2026-11-18T00:00:00\",\"BilledCredits\":1.00,\"NonBilledCredits\":0", DisplayName = "Truncated JSON")]
        [DataRow("[{\"ConsumptionDate\":\"2026-11-18T00:00:00\",\"NonBilledCredits\":0}]", DisplayName = "No BilledCredits")]
        [DataRow("[{\"ConsumptionDate\":\"2026-11-18T00:00:00\",\"BilledCredits\":\"lots\",\"NonBilledCredits\":0}]", DisplayName = "Non-numeric credits")]
        [DataRow("[{\"ConsumptionDate\":\"18/11/2026 junk\",\"BilledCredits\":1,\"NonBilledCredits\":0}]", DisplayName = "Unreadable date")]
        [DataRow("[{\"ConsumptionDate\":\"2026-11-18T00:00:00+02:00\",\"BilledCredits\":1,\"NonBilledCredits\":0}]", DisplayName = "A date in another time zone")]
        [DataRow("[1]", DisplayName = "Not a row")]
        [DataRow("ConsumptionDate,BilledCredits,NonBilledCredits\r\n2026-11-18T00:00:00,1.00", DisplayName = "Truncated CSV row")]
        [DataRow("Date,Credits\r\n2026-11-18,1", DisplayName = "Not the report's columns")]
        public void ReportParser_AnIncompleteOrMalformedBody_IsAFailedRead(string body)
        {
            Assert.ThrowsException<AgentCostIncompleteReadException>(() => ReadReport(Gzip(body)));
        }

        #endregion

        #region Usage reports HTTP contract

        [TestMethod]
        public async Task ReportSource_Submit_AsksForADailyJsonReportOfTheWindow_AndNeverRetriesIt()
        {
            var handler = new ScriptedHttpHandler(request => Respond(HttpStatusCode.Accepted, location: OperationUrl, retryAfterSeconds: 300));
            using (var client = new AutoThrottleHttpClient(handler, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger, delegated: true);
                var submission = await source.SubmitUsageReportAsync(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19));

                Assert.AreEqual(CopilotStudioReportSubmissionStatus.Accepted, submission.Status);
                Assert.AreEqual(OperationUrl, submission.OperationUrl, "The Location is used unchanged.");
                Assert.AreEqual(TimeSpan.FromSeconds(300), submission.RetryAfter);

                var request = handler.Requests.Single();
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("https://api.powerplatform.com/copilotstudio/licensing/reports/FeatureDetailsPerResource?api-version=2024-10-01", request.Uri);
                var body = JObject.Parse(request.Body);
                Assert.AreEqual("2026-11-13", (string)body["startDate"]);
                Assert.AreEqual("2026-11-19", (string)body["endDate"]);
                Assert.AreEqual("Daily", (string)body["granularity"]);
                Assert.AreEqual("json", (string)body["format"]);
            }
        }

        [DataTestMethod]
        [DataRow(429)]
        [DataRow(404)]
        [DataRow(403)]
        [DataRow(401)]
        [DataRow(400)]
        public async Task ReportSource_Submit_ReportsEachDocumentedAnswer(int status)
        {
            var handler = new ScriptedHttpHandler(request => Respond((HttpStatusCode)status, retryAfterSeconds: 120,
                body: status == 400 ? "{\"error\":{\"code\":\"InvalidRequestContent\",\"message\":\"Synthetic: startDate must be on or after 2026-11-02.\"}}" : null));
            using (var client = new AutoThrottleHttpClient(handler, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger, delegated: true);
                Func<Task<CopilotStudioReportSubmission>> submit = () => source.SubmitUsageReportAsync(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19));

                switch (status)
                {
                    case 429:
                        var throttled = await submit();
                        Assert.AreEqual(CopilotStudioReportSubmissionStatus.Throttled, throttled.Status);
                        Assert.AreEqual(TimeSpan.FromSeconds(120), throttled.RetryAfter);
                        break;
                    case 404:
                        Assert.AreEqual(CopilotStudioReportSubmissionStatus.NotAvailable, (await submit()).Status);
                        break;
                    case 403:
                        var refused = await CatchAsync<AgentCostAdminRoleRequiredException>(submit);
                        StringAssert.Contains(refused.Message, "Global Administrator, Power Platform Administrator or Dynamics 365 Administrator");
                        break;
                    case 401:
                        var rejected = await CatchAsync<AgentCostAuthorisationException>(submit);
                        Assert.IsNotInstanceOfType(rejected, typeof(AgentCostAdminRoleRequiredException));
                        StringAssert.Contains(rejected.Message, "reconnect in Administration");
                        break;
                    default:
                        var invalid = await CatchAsync<AgentCostConfigurationException>(submit);
                        StringAssert.Contains(invalid.Message, "on or after 2026-11-02", "Microsoft's message names the earliest date it accepts.");
                        break;
                }

                Assert.AreEqual(1, handler.Requests.Count, "A report request is never repeated by the client - least of all a 429.");
            }
        }

        [DataTestMethod]
        [DataRow(200, "{\"status\":\"Running\"}", "Running")]
        [DataRow(200, "{\"status\":\"Succeeded\",\"fileName\":\"synthetic-report.json.gz\"}", "Succeeded")]
        [DataRow(200, "{\"status\":\"Failed\",\"error\":\"Synthetic generation failure\"}", "Failed")]
        [DataRow(404, "", "NotFound")]
        [DataRow(429, "", "TryLater")]
        [DataRow(503, "", "TryLater")]
        public async Task ReportSource_Poll_ReadsTheStatusFromTheBodyNotTheHttpCode(int status, string body, string expected)
        {
            var handler = new ScriptedHttpHandler(request => Respond((HttpStatusCode)status, body: body, retryAfterSeconds: 60,
                location: expected == "Succeeded" ? DownloadUrl : null));
            using (var client = new AutoThrottleHttpClient(handler, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger, delegated: true);
                var poll = await source.GetUsageReportOperationAsync(OperationUrl);

                Assert.AreEqual(expected, poll.State.ToString());
                Assert.AreEqual(OperationUrl, handler.Requests.Single().Uri, "The operation URL is used unchanged.");
                Assert.AreEqual(TimeSpan.FromSeconds(60), poll.RetryAfter);
                if (expected == "Succeeded") Assert.AreEqual(DownloadUrl, poll.DownloadUrl);
                if (expected == "Failed") Assert.AreEqual("Synthetic generation failure", poll.Error);
            }
        }

        [TestMethod]
        public async Task ReportSource_Poll_A200WithoutAKnownStatus_IsNotReadAsRunning()
        {
            var handler = new ScriptedHttpHandler(request => Respond(HttpStatusCode.OK, body: "{\"status\":\"Queued\"}"));
            using (var client = new AutoThrottleHttpClient(handler, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger, delegated: true);
                await Assert.ThrowsExceptionAsync<AgentCostIncompleteReadException>(() => source.GetUsageReportOperationAsync(OperationUrl));
            }
        }

        /// <summary>The client attaches the billing administrator's token to every request, so it only follows Power Platform URLs.</summary>
        [DataTestMethod]
        [DataRow("https://contoso.example/copilotstudio/licensing/reports/FeatureDetailsPerResource/operations/1")]
        [DataRow("http://api.powerplatform.com/copilotstudio/licensing/reports/FeatureDetailsPerResource/operations/1")]
        [DataRow("https://api.powerplatform.com.contoso.example/operations/1")]
        [DataRow("https://user:secret@api.powerplatform.com/operations/1")]
        [DataRow("not a url")]
        public async Task ReportSource_NeverSendsTheTokenOutsideThePowerPlatformApi(string url)
        {
            var handler = new ScriptedHttpHandler(request => Respond(HttpStatusCode.OK, body: "{\"status\":\"Running\"}"));
            using (var client = new AutoThrottleHttpClient(handler, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger, delegated: true);
                await Assert.ThrowsExceptionAsync<AgentCostIncompleteReadException>(() => source.GetUsageReportOperationAsync(url));
                await Assert.ThrowsExceptionAsync<AgentCostIncompleteReadException>(() => source.ReadUsageReportAsync(url, _ => { }));
                Assert.AreEqual(0, handler.Requests.Count);
            }

            var redirecting = new ScriptedHttpHandler(request => Respond(HttpStatusCode.Accepted, location: url == "not a url" ? "https://contoso.example/x" : url));
            using (var client = new AutoThrottleHttpClient(redirecting, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger, delegated: true);
                await Assert.ThrowsExceptionAsync<AgentCostIncompleteReadException>(() =>
                    source.SubmitUsageReportAsync(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19)));
            }
        }

        /// <summary>
        /// #914: the whole import - request, poll, download, store - through the real HTTP source, which must never call the
        /// Entitlement Insight per-user routes Microsoft deprecated.
        /// </summary>
        [TestMethod]
        public async Task ReportImport_ThroughTheRealSource_UsesOnlyTheUsageReportsApi()
        {
            var handler = new ScriptedHttpHandler(request =>
            {
                if (request.Method == HttpMethod.Post) return Respond(HttpStatusCode.Accepted, location: OperationUrl, retryAfterSeconds: 300);
                if (request.Uri == OperationUrl) return Respond(HttpStatusCode.OK, body: "{\"status\":\"Succeeded\",\"fileName\":\"synthetic-report.json.gz\"}", location: DownloadUrl);
                if (request.Uri == DownloadUrl) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Gzip(ReportJson)) };
                return Respond(HttpStatusCode.NotFound);
            });
            var clock = new FixedClock(new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc));
            var store = new RecordingAgentCostStore();
            var operations = new CopilotStudioCreditReportOperationStore(new InMemoryKeyValueStore(), "synthetic-generation", Logger);
            using (var client = new AutoThrottleHttpClient(handler, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger, delegated: true);
                Assert.IsTrue((await new CopilotStudioCreditImporter(Logger, source, store, 7, clock, operations).ImportConsumptionAsync()).IsPending);
                clock.UtcNow = clock.UtcNow.AddMinutes(6);
                Assert.IsTrue((await new CopilotStudioCreditImporter(Logger, source, store, 7, clock, operations).ImportConsumptionAsync()).Succeeded);
            }

            // Request, poll and download; plus the environment-name lookup, because one row arrived without a name.
            Assert.AreEqual(3, handler.Requests.Count(r => r.Uri.StartsWith("https://api.powerplatform.com/copilotstudio/licensing/reports/", StringComparison.Ordinal)));
            Assert.IsTrue(handler.Requests.All(r =>
                r.Uri.StartsWith("https://api.powerplatform.com/copilotstudio/licensing/reports/", StringComparison.Ordinal)
                || r.Uri.StartsWith("https://api.powerplatform.com/environmentmanagement/environments?", StringComparison.Ordinal)));
            Assert.IsFalse(handler.Requests.Any(r => r.Uri.Contains(DeprecatedPerUserRoute)));
            Assert.AreEqual(3.35m, store.Credits.Single(r => r.UsageDate == new DateTime(2026, 11, 18)).BilledCredits);
        }

        #endregion

        #region Importer: request, resume, poll, store

        [TestMethod]
        public async Task ReportImport_RequestsOnce_ResumesAcrossCycles_ThenReplacesTheWindow()
        {
            var clock = new FixedClock(new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc));
            var operations = new CopilotStudioCreditReportOperationStore(new InMemoryKeyValueStore(), "synthetic-generation", Logger);
            var source = new ScriptedReportSource();
            source.Submissions.Enqueue(Accepted(TimeSpan.FromMinutes(5)));
            var store = new RecordingAgentCostStore();
            CopilotStudioCreditImporter NewImporter() => new CopilotStudioCreditImporter(Logger, source, store, 7, clock, operations);

            var requested = await NewImporter().ImportConsumptionAsync();
            Assert.IsTrue(requested.IsPending && requested.SubmittedNow);
            Assert.IsFalse(requested.Succeeded || requested.IsTransientFailure, "Pending is neither a success nor a failure.");
            Assert.AreEqual(Tuple.Create(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19)), source.SubmitCalls.Single(),
                "Seven complete UTC days, ending yesterday: today is not over.");
            Assert.AreEqual(0, store.Logs.Count, "Nothing is logged while the report is generated.");
            Assert.AreEqual(OperationUrl, (await operations.GetAsync()).OperationUrl);

            clock.UtcNow = clock.UtcNow.AddMinutes(2);
            Assert.IsTrue((await NewImporter().ImportConsumptionAsync()).IsPending);
            Assert.AreEqual(0, source.PollCalls.Count, "Retry-After has not passed, so Microsoft is not asked.");

            clock.UtcNow = clock.UtcNow.AddMinutes(4);
            source.Polls.Enqueue(new CopilotStudioReportOperationStatus { State = CopilotStudioReportOperationState.Running, RetryAfter = TimeSpan.FromMinutes(10) });
            var running = await NewImporter().ImportConsumptionAsync();
            Assert.IsTrue(running.IsPending);
            Assert.AreEqual(clock.UtcNow.AddMinutes(10), running.NextCheckUtc, "The latest Retry-After decides the next poll.");

            clock.UtcNow = clock.UtcNow.AddMinutes(11);
            source.Polls.Enqueue(new CopilotStudioReportOperationStatus { State = CopilotStudioReportOperationState.Succeeded, DownloadUrl = DownloadUrl });
            var day = new DateTime(2026, 11, 18);
            source.Rows.AddRange(new[]
            {
                Row(day, "agent-a", GreekAgentName, "Generative answer", 1.25m, 0.50m),
                Row(day, "agent-a", GreekAgentName, "Generative answer", 2.10m, 0m),
                Row(day, "agent-a", GreekAgentName, "Agent action", 0.40m, 0m),
                Row(day.AddDays(1), "agent-b", null, "Classic answer", 3m, 0m),
                Row(new DateTime(2026, 11, 2), "agent-b", null, "Classic answer", 9m, 0m),
            });
            var stored = await NewImporter().ImportConsumptionAsync();

            Assert.IsTrue(stored.Succeeded);
            Assert.AreEqual(1, source.SubmitCalls.Count, "No second report was requested while the first was pending.");
            Assert.AreEqual(DownloadUrl, source.DownloadCalls.Single());
            Assert.AreEqual(Tuple.Create(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19)), store.CreditReplaceCalls.Single(),
                "The rows are bounded by the requested window.");
            var generative = store.Credits.Single(r => r.AgentId == "agent-a" && r.FeatureName == "Generative answer");
            Assert.AreEqual(3.35m, generative.BilledCredits, "Rows that differ only by channel are one stored slice.");
            Assert.AreEqual(0.50m, generative.NonBilledCredits);
            Assert.AreEqual(GreekAgentName, generative.AgentName);
            Assert.AreEqual("Contoso Production", generative.EnvironmentName);
            Assert.AreEqual(CopilotStudioHarness.StandardOrCopilotChat, generative.Harness);
            Assert.IsNull(generative.DistinctUsers, "The usage report has no people.");
            Assert.AreEqual(3, store.Credits.Count, "A row dated outside the window is not stored.");
            var log = store.Logs.Single();
            Assert.AreEqual(AgentCostImportNames.CopilotStudioCredits, log.ImportName);
            Assert.AreEqual(5, log.RowsRead);
            Assert.AreEqual(3, log.RowsSaved);
            Assert.IsNull(log.Error);
            Assert.IsNull(await operations.GetAsync(), "A stored report is finished with.");
        }

        /// <summary>
        /// A finished report replaces only the days it has rows for. A day it has nothing for keeps what was stored - so an
        /// empty report (a documented answer) changes nothing at all, rather than deleting figures already imported.
        /// </summary>
        [DataTestMethod]
        [DataRow(true, DisplayName = "A report with rows for one day of the window")]
        [DataRow(false, DisplayName = "An empty report")]
        public async Task ReportImport_ReplacesOnlyTheDaysTheReportHasRowsFor(bool reportHasRows)
        {
            var (importer, source, store, operations) = PendingImporter();
            var reported = new DateTime(2026, 11, 18);
            var unreported = new DateTime(2026, 11, 17);
            store.Credits.Add(new CopilotStudioCreditDaily { UsageDate = reported, AgentId = "agent-a", FeatureName = "Generative answer", BilledCredits = 9m, DimensionHash = "stored-1" });
            store.Credits.Add(new CopilotStudioCreditDaily { UsageDate = unreported, AgentId = "agent-a", FeatureName = "Generative answer", BilledCredits = 5m, DimensionHash = "stored-2" });
            source.Polls.Enqueue(new CopilotStudioReportOperationStatus { State = CopilotStudioReportOperationState.Succeeded, DownloadUrl = DownloadUrl });
            if (reportHasRows) source.Rows.Add(Row(reported, "agent-a", "Contoso helper", "Generative answer", 1.5m, 0m));

            var outcome = await importer.ImportConsumptionAsync();

            Assert.IsTrue(outcome.Succeeded, "An empty report is a documented answer, not a failure.");
            Assert.AreEqual(5m, store.Credits.Single(r => r.UsageDate == unreported).BilledCredits,
                "A day the report has nothing for keeps what was stored.");
            Assert.AreEqual(reportHasRows ? 1.5m : 9m, store.Credits.Single(r => r.UsageDate == reported).BilledCredits,
                reportHasRows ? "A day the report has rows for is replaced." : "An empty report changes nothing.");
            var log = store.Logs.Single();
            Assert.IsNull(log.Error);
            Assert.AreEqual(reportHasRows ? 1 : 0, log.RowsSaved);
            Assert.IsNull(await operations.GetAsync(), "Either way the report is finished with.");
        }

        /// <summary>A body with nothing in it at all is not the documented empty answer: it fails the read and changes nothing.</summary>
        [TestMethod]
        public async Task ReportImport_ABlankBody_IsAFailedReadThatChangesNothing()
        {
            var (importer, source, store, operations) = PendingImporter();
            var day = new DateTime(2026, 11, 18);
            store.Credits.Add(new CopilotStudioCreditDaily { UsageDate = day, AgentId = "agent-a", FeatureName = "Generative answer", BilledCredits = 9m, DimensionHash = "stored-1" });
            source.Polls.Enqueue(new CopilotStudioReportOperationStatus { State = CopilotStudioReportOperationState.Succeeded, DownloadUrl = DownloadUrl });
            source.DownloadErrors.Enqueue(Assert.ThrowsException<AgentCostIncompleteReadException>(
                () => CopilotStudioCreditReportParser.Read(new System.IO.MemoryStream(new byte[0]), _ => { })));

            var outcome = await importer.ImportConsumptionAsync();

            Assert.IsTrue(outcome.IsPending, "The same report is fetched again later, not treated as empty.");
            Assert.AreEqual(9m, store.Credits.Single().BilledCredits);
            Assert.AreEqual(0, store.CreditReplaceCalls.Count);
            Assert.AreEqual(1, (await operations.GetAsync()).DownloadAttempts);
        }

        [DataTestMethod]
        [DataRow(206, "[{\"consumptiondate\":\"2026-11-18\",\"BilledCredits\":2,\"NonBilledCredits\":0}]",
            DisplayName = "Partial HTTP response with valid JSON")]
        [DataRow(200, "[{\"ConsumptionDate\":\"2026-11-18\",\"BilledCredits\":1,\"NonBilledCredits\":0},"
            + "{\"ConsumptionDate\":\"2026-11-18\",\"BilledCredits\":2,\"BilledCredits\":3,\"NonBilledCredits\":0}]",
            DisplayName = "JSON repeated property after a valid row")]
        [DataRow(200, "[{\"ConsumptionDate\":\"2026-11-18\",\"BilledCredits\":2,\"billedcredits\":3,\"NonBilledCredits\":0}]",
            DisplayName = "JSON repeated property with different casing")]
        [DataRow(200, "ConsumptionDate,BilledCredits, billedcredits ,NonBilledCredits\r\n2026-11-18,2,3,0\r\n",
            DisplayName = "CSV repeated header after normalisation")]
        public async Task ReportImport_RejectsPartialOrAmbiguousDownloadsWithoutReplacingStoredDays(int statusCode, string body)
        {
            var (_, _, store, operations) = PendingImporter();
            var day = new DateTime(2026, 11, 18);
            store.Credits.Add(new CopilotStudioCreditDaily
            {
                UsageDate = day, AgentId = "agent-a", BilledCredits = 9m, DimensionHash = "stored-1",
            });
            var handler = new ScriptedHttpHandler(request =>
            {
                if (request.Uri == OperationUrl)
                    return Respond(HttpStatusCode.OK, location: DownloadUrl, body: "{\"status\":\"Succeeded\"}");
                Assert.AreEqual(DownloadUrl, request.Uri);
                return new HttpResponseMessage((HttpStatusCode)statusCode) { Content = new ByteArrayContent(Gzip(body)) };
            });

            using (var client = new AutoThrottleHttpClient(handler, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger, delegated: true);
                var clock = new FixedClock(new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc));
                var outcome = await new CopilotStudioCreditImporter(Logger, source, store, 7, clock, operations).ImportConsumptionAsync();

                Assert.IsTrue(outcome.IsPending, "A failed download retries the existing report rather than marking it imported.");
                Assert.AreEqual(0, store.CreditReplaceCalls.Count);
                Assert.AreEqual(9m, store.Credits.Single().BilledCredits);
                Assert.AreEqual(1, (await operations.GetAsync()).DownloadAttempts);
                CollectionAssert.AreEqual(new[] { OperationUrl, DownloadUrl }, handler.Requests.Select(r => r.Uri).ToArray());
            }
        }

        [TestMethod]
        public async Task ReportImport_AFailedReportIsNotResumed()
        {
            var (importer, source, store, operations) = PendingImporter();
            source.Polls.Enqueue(new CopilotStudioReportOperationStatus { State = CopilotStudioReportOperationState.Failed, Error = "Synthetic generation failure" });

            var outcome = await importer.ImportConsumptionAsync();

            Assert.IsTrue(outcome.IsTransientFailure);
            StringAssert.Contains(store.Logs.Single().Error, "Synthetic generation failure");
            StringAssert.Contains(store.Logs.Single().Error, "can't be resumed");
            Assert.IsNull(await operations.GetAsync());
            Assert.AreEqual(0, store.CreditReplaceCalls.Count, "Nothing is replaced without a report.");
        }

        [TestMethod]
        public async Task ReportImport_AThrottledRequest_RecordsWhyAndHowLongToWait()
        {
            var source = new ScriptedReportSource();
            source.Submissions.Enqueue(new CopilotStudioReportSubmission { Status = CopilotStudioReportSubmissionStatus.Throttled, RetryAfter = TimeSpan.FromHours(3) });
            var store = new RecordingAgentCostStore();
            var operations = new CopilotStudioCreditReportOperationStore(new InMemoryKeyValueStore(), null, Logger);

            var outcome = await new CopilotStudioCreditImporter(Logger, source, store, 7, null, operations).ImportConsumptionAsync();

            Assert.IsTrue(outcome.IsTransientFailure);
            Assert.AreEqual(TimeSpan.FromHours(3), outcome.RetryAfter);
            Assert.AreEqual(AgentCostDelegatedHttpClient.ReportsBusyDiagnostic, store.Logs.Single().Error);
            Assert.IsNull(await operations.GetAsync(), "A 429 starts no report, so there is nothing to resume.");
        }

        [TestMethod]
        public async Task ReportImport_ReportsUnavailableForTheTenant_IsNotRetriedEveryCycle()
        {
            var source = new ScriptedReportSource();
            source.Submissions.Enqueue(new CopilotStudioReportSubmission { Status = CopilotStudioReportSubmissionStatus.NotAvailable });
            var store = new RecordingAgentCostStore();

            var outcome = await new CopilotStudioCreditImporter(Logger, source, store, 7).ImportConsumptionAsync();

            Assert.IsTrue(outcome.IsConfigurationFailure);
            Assert.IsFalse(outcome.IsTransientFailure);
            Assert.AreEqual(AgentCostDelegatedHttpClient.ReportsUnavailableDiagnostic, store.Logs.Single().Error);
        }

        [TestMethod]
        public async Task ReportImport_AnUnreadablePendingRecord_FailsClosedWithoutRequestingAReport()
        {
            var source = new ScriptedReportSource();
            var store = new RecordingAgentCostStore();
            var unreadable = new OutageKeyValueStore { Down = true };
            var operations = new CopilotStudioCreditReportOperationStore(unreadable, "synthetic-generation", Logger, mirror: new InMemoryKeyValueStore());

            var outcome = await new CopilotStudioCreditImporter(Logger, source, store, 7, null, operations).ImportConsumptionAsync();

            Assert.AreEqual(0, source.SubmitCalls.Count, "Without knowing whether a report is pending, none is requested.");
            Assert.IsTrue(outcome.IsTransientFailure);
            StringAssert.Contains(store.Logs.Single().Error, "no new report was requested");
        }

        [TestMethod]
        public async Task ReportImport_AFailedStateWrite_StillNeverRequestsASecondReport()
        {
            var backing = new OutageKeyValueStore();
            var mirror = new InMemoryKeyValueStore();
            var operations = new CopilotStudioCreditReportOperationStore(backing, "synthetic-generation", Logger, mirror);
            var source = new ScriptedReportSource();
            source.Submissions.Enqueue(Accepted(TimeSpan.FromMinutes(5)));
            var clock = new FixedClock(new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc));

            backing.FailNextWrites = 1;
            Assert.IsTrue((await new CopilotStudioCreditImporter(Logger, source, new RecordingAgentCostStore(), 7, clock, operations).ImportConsumptionAsync()).IsPending);
            clock.UtcNow = clock.UtcNow.AddMinutes(1);
            Assert.IsTrue((await new CopilotStudioCreditImporter(Logger, source, new RecordingAgentCostStore(), 7, clock, operations).ImportConsumptionAsync()).IsPending);

            Assert.AreEqual(1, source.SubmitCalls.Count, "The process-lifetime mirror remembers the report Storage failed to.");
        }

        [TestMethod]
        public async Task ReportImport_AReportStillNotReadyAfterTwelveHours_IsAbandoned()
        {
            var (importer, source, store, operations) = PendingImporter(submittedHoursAgo: 13);

            var outcome = await importer.ImportConsumptionAsync();

            Assert.IsTrue(outcome.IsTransientFailure);
            Assert.AreEqual(0, source.PollCalls.Count);
            Assert.AreEqual(0, source.SubmitCalls.Count, "The next request waits for the back-off, not this cycle.");
            Assert.IsNull(await operations.GetAsync());
            StringAssert.Contains(store.Logs.Single().Error, "abandoned");
        }

        [TestMethod]
        public async Task ReportImport_ADownloadFailure_FetchesTheSameReportAgainBeforeGivingUp()
        {
            var (importer, source, store, operations) = PendingImporter();
            for (var i = 0; i < CopilotStudioCreditImporter.MaxDownloadAttempts; i++)
            {
                source.Polls.Enqueue(new CopilotStudioReportOperationStatus { State = CopilotStudioReportOperationState.Succeeded, DownloadUrl = DownloadUrl });
                source.DownloadErrors.Enqueue(new HttpRequestException("Synthetic dropped connection"));
            }

            for (var attempt = 1; attempt < CopilotStudioCreditImporter.MaxDownloadAttempts; attempt++)
            {
                Assert.IsTrue((await importer.ImportConsumptionAsync()).IsPending, "The generated report is fetched again, not requested again.");
                var pending = await operations.GetAsync();
                Assert.AreEqual(attempt, pending.DownloadAttempts);
                pending.NextPollUtc = DateTime.MinValue;
                await operations.SaveAsync(pending);
            }

            var outcome = await importer.ImportConsumptionAsync();
            Assert.IsTrue(outcome.IsTransientFailure);
            Assert.IsNull(await operations.GetAsync());
            Assert.AreEqual(0, store.CreditReplaceCalls.Count);
            Assert.AreEqual(0, source.SubmitCalls.Count);
        }

        [TestMethod]
        public async Task ReportImport_AnAdministratorRoleRefusal_IsAnAuthorisationOutcome()
        {
            var source = new ScriptedReportSource { SubmitError = new AgentCostAdminRoleRequiredException(AgentCostDelegatedHttpClient.AdminRoleRequiredDiagnostic) };
            var store = new RecordingAgentCostStore();

            var outcome = await new CopilotStudioCreditImporter(Logger, source, store, 7).ImportConsumptionAsync();

            Assert.IsTrue(outcome.IsAuthorisationFailure);
            Assert.AreEqual(AgentCostDelegatedHttpClient.AdminRoleRequiredDiagnostic, store.Logs.Single().Error);
        }

        [DataTestMethod]
        [DataRow(7, 7)]
        [DataRow(28, 28)]
        [DataRow(30, 28)]
        [DataRow(180, 28)]
        [DataRow(0, 28)]
        public async Task ReportImport_TheWindowEndsYesterday_DefaultsTo28Days_AndIsCappedThere(int configured, int expectedDays)
        {
            var source = new ScriptedReportSource();
            source.Submissions.Enqueue(Accepted(null));
            var clock = new FixedClock(new DateTime(2026, 12, 2, 23, 59, 0, DateTimeKind.Utc));

            await new CopilotStudioCreditImporter(Logger, source, new RecordingAgentCostStore(), configured, clock).ImportConsumptionAsync();

            var window = source.SubmitCalls.Single();
            Assert.AreEqual(new DateTime(2026, 12, 1), window.Item2);
            Assert.AreEqual(expectedDays, (window.Item2 - window.Item1).Days + 1);
            Assert.AreEqual(28, AppConfig.DefaultCopilotStudioCreditsTrailingWindowDays, "28 days is the window verified against the live service.");
            Assert.AreEqual(28, AppConfig.MaxCopilotStudioCreditsTrailingWindowDays,
                "Microsoft documents a 30-day lookback without saying whether a start date exactly 30 days back is accepted.");
        }

        [TestMethod]
        public async Task ReportImport_WithNoConnection_RequestsNothingAndRecordsConnectionRequired()
        {
            var source = new ScriptedReportSource { CanRead = false };
            var store = new RecordingAgentCostStore();

            var outcome = await new CopilotStudioCreditImporter(Logger, source, store, 3).ImportConsumptionAsync();

            Assert.AreEqual(0, source.SubmitCalls.Count);
            Assert.IsTrue(outcome.IsConnectionRequired);
            Assert.IsTrue(outcome.Succeeded, "Not a failure: nothing was refused.");
            Assert.AreEqual(AgentCostImportNames.ConnectionRequired, store.Logs.Single().Error);
            Assert.IsFalse(store.Logs.Any(l => l.ImportName == AgentCostImportNames.CopilotStudioUserCredits),
                "The per-person import no longer exists, so it writes no log row.");
        }

        [TestMethod]
        public async Task ReportImport_EnvironmentNamesAreLookedUpOnlyForRowsWithoutOne()
        {
            var (importer, source, store, _) = PendingImporter();
            source.Polls.Enqueue(new CopilotStudioReportOperationStatus { State = CopilotStudioReportOperationState.Succeeded, DownloadUrl = DownloadUrl });
            var named = Row(new DateTime(2026, 11, 18), "agent-a", "Agent A", "Generative answer", 1m, 0m);
            var unnamed = Row(new DateTime(2026, 11, 18), "agent-b", "Agent B", "Generative answer", 1m, 0m, environmentId: "env-2", environmentName: null);
            source.Rows.AddRange(new[] { named, unnamed });
            source.EnvironmentNames["env-2"] = "Contoso Sandbox";

            await importer.ImportConsumptionAsync();

            Assert.AreEqual(1, source.EnvironmentNameCalls);
            Assert.AreEqual("Contoso Production", store.Credits.Single(r => r.AgentId == "agent-a").EnvironmentName);
            Assert.AreEqual("Contoso Sandbox", store.Credits.Single(r => r.AgentId == "agent-b").EnvironmentName);
        }

        #endregion

        #region Phase: cadence while a report is pending

        [TestMethod]
        public async Task Phase_WhileAReportIsPending_NeitherStampsNorImportsCapacity_ThenStampsOnceStored()
        {
            var settings = new AppConfig
            {
                ImportJobSettings = new ImportTaskSettings { CopilotStudioCredits = true },
                CopilotStudioCreditsIntervalHours = 24,
            };
            var clock = new FixedClock(new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc));
            var source = new ScriptedReportSource { Capacity = new CopilotStudioCapacitySnapshot { Entitled = 100m, Consumed = 10m } };
            source.Submissions.Enqueue(Accepted(TimeSpan.FromMinutes(5)));
            var store = new RecordingAgentCostStore();
            var stamps = new InMemoryImportLastRunStore();
            var operations = new CopilotStudioCreditReportOperationStore(new InMemoryKeyValueStore(), "synthetic-generation", Logger);
            var health = new List<string>();
            var phase = new AgentCostImportPhase(Logger, settings, stamps,
                () => new CopilotStudioCreditImporter(Logger, source, store, 7, clock, operations),
                () => throw new AssertFailedException("The Azure import is not enabled."),
                clock,
                creditConnectionVersion: () => Task.FromResult("synthetic-generation"),
                creditHealth: (version, failure) => { health.Add(failure); return Task.CompletedTask; });
            var cadenceKey = AgentCostImportPhase.CopilotStudioCreditsLastImportedKey + "_synthetic-generation";

            await phase.RunAsync();
            clock.UtcNow = clock.UtcNow.AddMinutes(1);
            await phase.RunAsync();

            Assert.IsNull(await stamps.GetLastRunUtc(cadenceKey), "A pending report is not an up-to-date import.");
            Assert.AreEqual(0, store.Capacities.Count, "Capacity is read once per finished run, not every cycle a report is pending.");
            Assert.AreEqual(0, health.Count);

            clock.UtcNow = clock.UtcNow.AddMinutes(5);
            source.Polls.Enqueue(new CopilotStudioReportOperationStatus { State = CopilotStudioReportOperationState.Succeeded, DownloadUrl = DownloadUrl });
            await phase.RunAsync();

            Assert.AreEqual(clock.UtcNow, await stamps.GetLastRunUtc(cadenceKey));
            Assert.AreEqual(1, store.Capacities.Count);
            CollectionAssert.AreEqual(new string[] { null }, health, "A stored report is a healthy connection.");

            clock.UtcNow = clock.UtcNow.AddHours(1);
            await phase.RunAsync();
            Assert.AreEqual(1, source.SubmitCalls.Count, "The next report waits for the daily interval.");
        }

        [TestMethod]
        public async Task Phase_AThrottledRequest_WaitsAtLeastTheRetryAfter()
        {
            var settings = new AppConfig
            {
                ImportJobSettings = new ImportTaskSettings { CopilotStudioCredits = true },
                CopilotStudioCreditsIntervalHours = 24,
            };
            var clock = new FixedClock(new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc));
            var source = new ScriptedReportSource();
            source.Submissions.Enqueue(new CopilotStudioReportSubmission { Status = CopilotStudioReportSubmissionStatus.Throttled, RetryAfter = TimeSpan.FromHours(3) });
            var stamps = new InMemoryImportLastRunStore();
            var phase = new AgentCostImportPhase(Logger, settings, stamps,
                () => new CopilotStudioCreditImporter(Logger, source, new RecordingAgentCostStore(), 7, clock),
                () => throw new AssertFailedException("The Azure import is not enabled."),
                clock);

            await phase.RunAsync();

            Assert.AreEqual(clock.UtcNow.AddHours(3), await stamps.GetLastRunUtc(AgentCostImportPhase.CopilotStudioCreditsRetryAfterKey),
                "Microsoft asked for three hours; the usual one-hour back-off would resubmit too soon.");
            clock.UtcNow = clock.UtcNow.AddHours(2);
            await phase.RunAsync();
            Assert.AreEqual(1, source.SubmitCalls.Count);
        }

        [TestMethod]
        public async Task Phase_WithNoConnection_StampsTheGateAndStillImportsCapacity()
        {
            var settings = new AppConfig
            {
                ImportJobSettings = new ImportTaskSettings { CopilotStudioCredits = true },
                CopilotStudioCreditsIntervalHours = 24,
            };
            var lastRunStore = new InMemoryImportLastRunStore();
            var store = new RecordingAgentCostStore();
            var source = new ScriptedReportSource
            {
                CanRead = false,
                Capacity = new CopilotStudioCapacitySnapshot { Entitled = 100m, Consumed = 10m },
            };

            await new AgentCostImportPhase(Logger, settings, lastRunStore,
                () => new CopilotStudioCreditImporter(Logger, source, store, 1),
                () => throw new AssertFailedException("The Azure import is not enabled.")).RunAsync();

            Assert.IsNotNull(await lastRunStore.GetLastRunUtc(AgentCostImportPhase.CopilotStudioCreditsLastImportedKey),
                "Connection-required is a settled state, not a failure to retry every cycle.");
            Assert.AreEqual(0, source.SubmitCalls.Count);
            Assert.AreEqual(1, store.Capacities.Count, "Capacity must still be imported app-only.");
        }

        [TestMethod]
        public async Task Phase_ARefusalIsReportedAsPermissionDenied_AndWaitsForTheInterval()
        {
            var settings = new AppConfig
            {
                ImportJobSettings = new ImportTaskSettings { CopilotStudioCredits = true },
                CopilotStudioCreditsIntervalHours = 24,
            };
            var clock = new FixedClock(new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc));
            var source = new ScriptedReportSource { SubmitError = new AgentCostAdminRoleRequiredException(AgentCostDelegatedHttpClient.AdminRoleRequiredDiagnostic) };
            var stamps = new InMemoryImportLastRunStore();
            var health = new List<string>();
            var phase = new AgentCostImportPhase(Logger, settings, stamps,
                () => new CopilotStudioCreditImporter(Logger, source, new RecordingAgentCostStore(), 7, clock),
                () => throw new AssertFailedException("The Azure import is not enabled."), clock,
                creditConnectionVersion: () => Task.FromResult("synthetic-generation"),
                creditHealth: (version, failure) => { health.Add(failure); return Task.CompletedTask; });

            await phase.RunAsync();
            clock.UtcNow = clock.UtcNow.AddHours(2);
            await phase.RunAsync();

            CollectionAssert.AreEqual(new[] { "permissionDenied" }, health);
            Assert.AreEqual(1, source.SubmitCalls.Count, "Asking again cannot grant a role, so it waits for the interval.");
        }

        #endregion

        #region Connection state

        /// <summary>
        /// Through the real source: a 401 means the sign-in is no longer accepted (reconnect); a 403 from the usage reports
        /// API means the account lacks a Global, Power Platform or Dynamics 365 administrator role - its own state, which
        /// must not block token refresh, and which the next accepted request clears.
        /// </summary>
        [DataTestMethod]
        [DataRow(HttpStatusCode.Unauthorized)]
        [DataRow(HttpStatusCode.Forbidden)]
        public async Task DelegatedSource_A401NeedsAReconnect_A403NeedsAnAdministratorRole(HttpStatusCode status)
        {
            var store = new AgentCostConnectionStore(new InMemoryKeyValueStore());
            await store.ConnectAsync("synthetic-encrypted-cache");
            var head = await store.GetHeadAsync();
            var answer = status;
            var handler = new ScriptedHttpHandler(request => Respond(answer, location: answer == HttpStatusCode.Accepted ? OperationUrl : null));
            using (var client = new AutoThrottleHttpClient(handler, Logger))
            {
                var source = new DelegatedAgentCostSource(new PowerPlatformLicensingCreditSource(client, Logger, delegated: true),
                    new ScriptedReportSource(), store, head.Version);
                var error = await CatchAsync<AgentCostAuthorisationException>(() =>
                    source.SubmitUsageReportAsync(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19)));

                if (status == HttpStatusCode.Forbidden)
                {
                    Assert.IsInstanceOfType(error, typeof(AgentCostAdminRoleRequiredException));
                    Assert.AreEqual(AgentCostDelegatedHttpClient.AdminRoleRequiredDiagnostic, error.Message);
                    Assert.AreEqual("adminRoleRequired", await store.GetStatusAsync());
                    Assert.IsFalse(await store.NeedsReconnectAsync(head.Version), "The sign-in is valid, so token refresh must keep working.");

                    answer = HttpStatusCode.Accepted;
                    var accepted = new DelegatedAgentCostSource(new PowerPlatformLicensingCreditSource(client, Logger, delegated: true),
                        new ScriptedReportSource(), store, head.Version);
                    await accepted.SubmitUsageReportAsync(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19));
                    Assert.AreEqual("connected", await store.GetStatusAsync(), "The next accepted request clears it, with no reconnect.");
                }
                else
                {
                    Assert.IsNotInstanceOfType(error, typeof(AgentCostAdminRoleRequiredException));
                    Assert.AreEqual(AgentCostDelegatedHttpClient.ReconnectDiagnostic, error.Message);
                    Assert.AreEqual("reconnectNeeded", await store.GetStatusAsync());
                }
            }
        }

        /// <summary>
        /// Upgrading from a version that recorded Microsoft's refusal of the deprecated per-user routes must not leave the
        /// connection looking refused - or stop the new import - and the first accepted request tidies the old marker away.
        /// </summary>
        [TestMethod]
        public async Task ConnectionStore_ALegacyRouteRefusedMarker_NeitherBlocksNorMisreportsTheConnection()
        {
            var backing = new InMemoryKeyValueStore();
            var store = new AgentCostConnectionStore(backing);
            await store.ConnectAsync("synthetic-encrypted-cache");
            var head = await store.GetHeadAsync();
            var legacyKey = AgentCostConnectionStore.LegacyRouteRefusedKey(head.Version);
            await backing.SetStringAsync(legacyKey, "routeRefused");

            Assert.AreEqual("connected", await store.GetStatusAsync());
            Assert.IsFalse(await store.NeedsReconnectAsync(head.Version), "Token acquisition is not blocked.");

            var source = new ScriptedReportSource();
            source.Submissions.Enqueue(Accepted(null));
            await new DelegatedAgentCostSource(source, new ScriptedReportSource(), store, head.Version)
                .SubmitUsageReportAsync(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19));
            Assert.IsFalse(await backing.ExistsAsync(legacyKey));

            await backing.SetStringAsync(legacyKey, "routeRefused");
            await store.RequireAdminRoleAsync(head.Version);
            await store.DisconnectAsync();
            Assert.IsFalse(await backing.ExistsAsync(legacyKey), "Disconnect removes every key of the old connection.");
            Assert.IsFalse(await store.IsAdminRoleRequiredAsync(head.Version));
        }

        [TestMethod]
        public async Task DelegatedSource_ATokenRefreshFailureStillRequiresReconnect()
        {
            // The token handler turns a refresh Microsoft refuses into this exact exception before any request is sent.
            var store = new AgentCostConnectionStore(new InMemoryKeyValueStore());
            await store.ConnectAsync("synthetic-encrypted-cache");
            var head = await store.GetHeadAsync();
            var source = new DelegatedAgentCostSource(
                new ScriptedReportSource { SubmitError = new AgentCostAuthorisationException(AgentCostDelegatedHttpClient.ReconnectDiagnostic) },
                new ScriptedReportSource(), store, head.Version);

            var error = await CatchAsync<AgentCostAuthorisationException>(() =>
                source.SubmitUsageReportAsync(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19)));

            Assert.IsNotInstanceOfType(error, typeof(AgentCostAdminRoleRequiredException));
            Assert.AreEqual("reconnectNeeded", await store.GetStatusAsync());
        }

        [TestMethod]
        public async Task DelegatedSource_AStorageOutageNeitherFailsARequestNorHidesARefusal()
        {
            var backing = new OutageKeyValueStore();
            var store = new AgentCostConnectionStore(backing);
            await store.ConnectAsync("synthetic-encrypted-cache");
            var head = await store.GetHeadAsync();
            backing.Down = true;

            var working = new ScriptedReportSource();
            working.Submissions.Enqueue(Accepted(null));
            Assert.AreEqual(CopilotStudioReportSubmissionStatus.Accepted,
                (await new DelegatedAgentCostSource(working, new ScriptedReportSource(), store, head.Version)
                    .SubmitUsageReportAsync(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19))).Status);

            var refused = new DelegatedAgentCostSource(new ScriptedReportSource { SubmitError = new AgentCostAdminRoleRequiredException("Synthetic 403") },
                new ScriptedReportSource(), store, head.Version);
            var error = await CatchAsync<AgentCostAdminRoleRequiredException>(() =>
                refused.SubmitUsageReportAsync(new DateTime(2026, 11, 13), new DateTime(2026, 11, 19)));
            Assert.AreEqual(AgentCostDelegatedHttpClient.AdminRoleRequiredDiagnostic, error.Message);
        }

        #endregion

        #region Helpers and fakes

        private static List<CopilotStudioReportRow> ReadReport(byte[] body)
        {
            var rows = new List<CopilotStudioReportRow>();
            using (var stream = new MemoryStream(body))
            {
                CopilotStudioCreditReportParser.Read(stream, rows.Add);
            }
            return rows;
        }

        private static byte[] Gzip(string text) => Gzip(Encoding.UTF8.GetBytes(text));

        private static byte[] Gzip(byte[] bytes)
        {
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
                {
                    gzip.Write(bytes, 0, bytes.Length);
                }
                return output.ToArray();
            }
        }

        private static HttpResponseMessage Respond(HttpStatusCode status, string location = null, int? retryAfterSeconds = null, string body = null)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body ?? string.Empty) };
            if (location != null) response.Headers.Location = new Uri(location);
            if (retryAfterSeconds.HasValue) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds.Value));
            return response;
        }

        private static CopilotStudioReportSubmission Accepted(TimeSpan? retryAfter) => new CopilotStudioReportSubmission
        {
            Status = CopilotStudioReportSubmissionStatus.Accepted,
            OperationUrl = OperationUrl,
            RetryAfter = retryAfter,
        };

        private static CopilotStudioReportRow Row(DateTime day, string agentId, string agentName, string feature, decimal billed, decimal nonBilled,
            string environmentId = "env-1", string environmentName = "Contoso Production") => new CopilotStudioReportRow
            {
                ConsumptionDate = day,
                EnvironmentId = environmentId,
                EnvironmentName = environmentName,
                ResourceId = agentId,
                ResourceName = agentName,
                Feature = feature,
                BilledCredits = billed,
                NonBilledCredits = nonBilled,
            };

        /// <summary>An importer whose report was requested (by default a minute ago) and is due to be polled.</summary>
        private static (CopilotStudioCreditImporter importer, ScriptedReportSource source, RecordingAgentCostStore store, CopilotStudioCreditReportOperationStore operations)
            PendingImporter(int submittedHoursAgo = 0)
        {
            var clock = new FixedClock(new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc));
            var operations = new CopilotStudioCreditReportOperationStore(new InMemoryKeyValueStore(), "synthetic-generation", Logger);
            operations.SaveAsync(new PendingCopilotStudioReport
            {
                OperationUrl = OperationUrl,
                WindowFrom = "2026-11-13",
                WindowTo = "2026-11-19",
                SubmittedUtc = clock.UtcNow.AddHours(-submittedHoursAgo).AddMinutes(-1),
                NextPollUtc = clock.UtcNow.AddSeconds(-1),
            }).GetAwaiter().GetResult();
            var source = new ScriptedReportSource();
            var store = new RecordingAgentCostStore();
            return (new CopilotStudioCreditImporter(Logger, source, store, 7, clock, operations), source, store, operations);
        }

        /// <summary>A scriptable report source: answers are queued, and every call is recorded.</summary>
        private sealed class ScriptedReportSource : ICopilotStudioCreditSource
        {
            public bool CanRead { get; set; } = true;
            public Exception SubmitError { get; set; }
            public CopilotStudioCapacitySnapshot Capacity { get; set; }
            public Queue<CopilotStudioReportSubmission> Submissions { get; } = new Queue<CopilotStudioReportSubmission>();
            public Queue<CopilotStudioReportOperationStatus> Polls { get; } = new Queue<CopilotStudioReportOperationStatus>();
            public Queue<Exception> DownloadErrors { get; } = new Queue<Exception>();
            public List<CopilotStudioReportRow> Rows { get; } = new List<CopilotStudioReportRow>();
            public Dictionary<string, string> EnvironmentNames { get; } = new Dictionary<string, string>();
            public List<Tuple<DateTime, DateTime>> SubmitCalls { get; } = new List<Tuple<DateTime, DateTime>>();
            public List<string> PollCalls { get; } = new List<string>();
            public List<string> DownloadCalls { get; } = new List<string>();
            public int EnvironmentNameCalls { get; private set; }

            public bool CanReadConsumption => CanRead;

            public Task<CopilotStudioReportSubmission> SubmitUsageReportAsync(DateTime startDate, DateTime endDate)
            {
                SubmitCalls.Add(Tuple.Create(startDate, endDate));
                if (SubmitError != null) throw SubmitError;
                return Task.FromResult(Submissions.Count > 0 ? Submissions.Dequeue() : Accepted(null));
            }

            public Task<CopilotStudioReportOperationStatus> GetUsageReportOperationAsync(string operationUrl)
            {
                PollCalls.Add(operationUrl);
                return Task.FromResult(Polls.Count > 0
                    ? Polls.Dequeue()
                    : new CopilotStudioReportOperationStatus { State = CopilotStudioReportOperationState.Running });
            }

            public Task<int> ReadUsageReportAsync(string downloadUrl, Action<CopilotStudioReportRow> onRow)
            {
                DownloadCalls.Add(downloadUrl);
                if (DownloadErrors.Count > 0) throw DownloadErrors.Dequeue();
                foreach (var row in Rows) onRow(row);
                return Task.FromResult(Rows.Count);
            }

            public Task<CopilotStudioCapacitySnapshot> GetCapacityAsync() => Task.FromResult(Capacity);

            public Task<IReadOnlyDictionary<string, string>> GetEnvironmentNamesAsync()
            {
                EnvironmentNameCalls++;
                return Task.FromResult<IReadOnlyDictionary<string, string>>(EnvironmentNames);
            }
        }

        /// <summary>Answers each request with a function of it, and records what was sent.</summary>
        private sealed class ScriptedHttpHandler : HttpMessageHandler
        {
            private readonly Func<SentRequest, HttpResponseMessage> _respond;

            public ScriptedHttpHandler(Func<SentRequest, HttpResponseMessage> respond) { _respond = respond; }

            public List<SentRequest> Requests { get; } = new List<SentRequest>();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var sent = new SentRequest
                {
                    Method = request.Method,
                    Uri = request.RequestUri.AbsoluteUri,
                    Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(),
                };
                Requests.Add(sent);
                return _respond(sent);
            }
        }

        private sealed class SentRequest
        {
            public HttpMethod Method { get; set; }
            public string Uri { get; set; }
            public string Body { get; set; }
        }

        #endregion
    }
}
