using Common.Entities;
using Common.Entities.Installer;
using DataUtils;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using UsageReporting;
using WebJob.Office365ActivityImporter.Engine.StatsUploader;

namespace Tests.UnitTests
{
    [TestClass]
    public class UsageStatsTests
    {
        /// <summary>
        /// Make sure we can crash a lot and still not affect the caller
        /// </summary>
        [TestMethod]
        public async Task UsageStatsReporterFakeAdaptorTest()
        {
            var tenantId = Guid.NewGuid();
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var r = new UsageStatsManager(new ShittyUsageStatsReporterAdaptor(logger, tenantId),
                new ShittyDatesLoader(logger), new FakeStatsUploader(logger, true), logger);


            var result = await r.ProcessAndFailSilently(); // Crash GetLastSettings
            Assert.IsFalse(result);
            await r.ProcessAndFailSilently();            // Null GetLastUploadDt
            await r.ProcessAndFailSilently();            // Crash LoadUsageStatsModel
            await r.ProcessAndFailSilently();            // Crash RegisterLastUploadDt
            await r.ProcessAndFailSilently();            // Crash SaveUsageStatsModelToDatabase
            result = await r.ProcessAndFailSilently();   // Work
            Assert.IsTrue(result);
        }

        /// <summary>
        /// Use real adaptors. Fake data in the state store & SQL to get new stats set.
        /// </summary>
        [TestMethod]
        public async Task UsageStatsReporterRealTests()
        {
            var tenantId = Guid.NewGuid();
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            using (var db = new AnalyticsEntitiesContext())
            {
                // Fake "last uploaded". Also test the round trip through the persisted loader - the production
                // class, over an in-memory state store so the test needs no Azure Storage.
                var randoDate = DateTime.UtcNow.AddYears(-12);
                var sqlStatsAdaptor = new SqlUsageStatsBuilder(db, logger, tenantId);
                var statsDatesAdaptor = new PersistedStatsDatesLoader(new Common.Entities.State.InMemoryKeyValueStore());

                await statsDatesAdaptor.RegisterLastUploadDt(randoDate);
                var randoDateResult = await statsDatesAdaptor.GetLastUploadDt();
                Assert.IsTrue(randoDateResult.HasValue && randoDateResult.Value == randoDate);

                // Clear out config. Stats should fail
                db.ConfigStates.RemoveRange(db.ConfigStates.ToList());
                await db.SaveChangesAsync();

                // Do everything for real except actually upload stats
                var r = new UsageStatsManager(sqlStatsAdaptor, statsDatesAdaptor, new FakeStatsUploader(logger, false), logger);

                var result = await r.ProcessAndUploadStats();   // Won't work because no config saved in DB
                Assert.IsFalse(result);

                // Add a config
                var cfg = new BaseSolutionInstallConfig()
                {
                    AllowTelemetry = true,
                    SolutionConfig = new TargetSolutionConfig()
                };
                db.ConfigStates.Add(new Common.Entities.Config.ConfigState
                {
                    ConfigJson = JsonConvert.SerializeObject(cfg),
                    DateApplied = DateTime.Now
                });
                await db.SaveChangesAsync();

                // Should now work
                result = await r.ProcessAndUploadStats();
                Assert.IsTrue(result);

                // Verify result saved in DB (read the saved report back directly - the builder no longer
                // exposes a read-back method, it only ever writes).
                var latestReportJson = await db.TelemetryReports.OrderByDescending(s => s.ReportSubmitted).Select(s => s.Report).FirstOrDefaultAsync();
                Assert.IsFalse(string.IsNullOrEmpty(latestReportJson));
                var latestReport = JsonConvert.DeserializeObject<AnonUsageStatsModel>(latestReportJson);
                Assert.IsNotNull(latestReport);
                var configStat = latestReport.TableStats.Single(s => s.SchemaName == "dbo" && s.TableName == "sys_configs");
                Assert.AreEqual(5L, configStat.Rows, "The single saved configuration is reported in the small positive bucket.");

                // One row per table: a table with several indexes must not be reported multiple times
                var duplicated = latestReport.TableStats.GroupBy(s => $"{s.SchemaName}.{s.TableName}").Where(g => g.Count() > 1).Select(g => g.Key).ToList();
                Assert.AreEqual(0, duplicated.Count, $"Each table must appear exactly once. Duplicated: {string.Join(", ", duplicated)}");

                Assert.IsNull(latestReport.ConfiguredSolutionsEnabledDescription);
                Assert.IsTrue(latestReport.ConfiguredImportsEnabledDescription == cfg.SolutionConfig.ImportTaskSettings.ToSettingsString());
            }
        }

        [TestMethod]
        public async Task SqlUsageStatsBuilder_ReportsOnlyMappedTablesWithBucketedVolumes()
        {
            using (var scratch = ScratchDatabase.Create("TelemetryTables", "Latin1_General_100_CI_AS"))
            {
                scratch.Execute(@"
CREATE TABLE dbo.sys_telemetry_reports (
    id int IDENTITY NOT NULL PRIMARY KEY, submitted datetime NOT NULL, report nvarchar(max) NULL
);
CREATE INDEX IX_SyntheticSubmitted ON dbo.sys_telemetry_reports (submitted);
INSERT dbo.sys_telemetry_reports (submitted, report)
SELECT GETUTCDATE(), N'{""padding"":""' + REPLICATE(CAST(N'x' AS nvarchar(max)), 300000) + N'""}'
FROM (VALUES (1), (2), (3)) n(i);
CREATE TABLE dbo.teams_channel_stats_log (id int NOT NULL PRIMARY KEY, sentiment_score float NULL);
CREATE TABLE dbo.ContosoCustom (id int NOT NULL PRIMARY KEY);
CREATE TABLE dbo.SYS_CONFIGS (id int NOT NULL PRIMARY KEY);
");
                scratch.Execute("CREATE SCHEMA contoso;");
                scratch.Execute("CREATE TABLE contoso.sys_telemetry_reports (id int NOT NULL PRIMARY KEY);");

                var logger = AnalyticsLogger.ConsoleOnlyTracer();
                var handler = new StubHandler(HttpStatusCode.OK);
                using (var db = new AnalyticsEntitiesContext(scratch.ConnectionString, true, false))
                using (var client = new HttpClient(handler))
                using (var uploader = new WebApiStatsUploader("https://stats.example/", "test-secret", logger, client))
                {
                    var builder = new SqlUsageStatsBuilder(db, logger, Guid.Empty);
                    await uploader.UploadToServer(await builder.LoadUsageStatsModel(new BaseSolutionInstallConfig()));

                    var report = JsonConvert.DeserializeObject<TelemetryPayload>(handler.RequestBody).StatsModel;
                    CollectionAssert.AreEquivalent(
                        new[] { "dbo.sys_telemetry_reports", "dbo.teams_channel_stats_log" },
                        report.TableStats.Select(t => $"{t.SchemaName}.{t.TableName}").ToArray());
                    var populated = report.TableStats.Single(t => t.TableName == "sys_telemetry_reports");
                    Assert.AreEqual(5L, populated.Rows);
                    Assert.AreEqual(5m, populated.TotalSpaceMB);
                    var empty = report.TableStats.Single(t => t.TableName == "teams_channel_stats_log");
                    Assert.AreEqual(0L, empty.Rows);
                    Assert.AreEqual(0m, empty.TotalSpaceMB);
                }
            }
        }

        [TestMethod]
        public void AnonUsageStatsModelTests()
        {
            var tenantId = Guid.NewGuid();

            // The anon client id used to be an unsalted SHA-256 of the tenant id, which made it
            // reversible: Entra tenant GUIDs are publicly discoverable, so anyone holding the
            // telemetry could hash a list of candidate tenants and identify every reporting client.
            // It is now RANDOM, and stability comes from carrying the previous report's id forward
            // rather than from re-deriving it. See AnonUsageStatsModelLoader.ResolveAnonClientId, and
            // AnonAdoptionStatsTests for the rotation rules.
            var statsModel1 = AnonUsageStatsModelLoader.Load(tenantId, null);
            var statsModel2 = AnonUsageStatsModelLoader.Load(tenantId, null);

            Assert.IsNotNull(statsModel1.AnonClientId);
            Assert.AreNotEqual(statsModel1.AnonClientId, statsModel2.AnonClientId,
                "Without a previous report to carry forward, each id must be newly random - not derived from the tenant.");
            Assert.AreNotEqual(AnonUsageStatsModelLoader.LegacyAnonClientId(tenantId), statsModel1.AnonClientId,
                "The id must not be derivable from the tenant id.");

            // Stability across reports comes from the stored previous id.
            var carriedForward = AnonUsageStatsModelLoader.Load(tenantId, null, statsModel1.AnonClientId);
            Assert.AreEqual(statsModel1.AnonClientId, carriedForward.AnonClientId);

            var m1 = new AnonUsageStatsModel()
            {
                AnonClientId = "123",
                BuildVersionLabel = "Build 1",
                DataPointsFromAITotal = 1
            };
            var m1Update = new AnonUsageStatsModel()
            {
                Generated = DateTime.Now,
                AnonClientId = "123",
                BuildVersionLabel = "Build 2",
                TableStats = new System.Collections.Generic.List<AnonUsageStatsModel.TableStat> { new AnonUsageStatsModel.TableStat { Rows = 1, TableName = "Whatevs" } }
            };

            var updated = m1.UpdateWith(m1Update);
            Assert.IsTrue(updated.TableStats.Count == 1);
            Assert.IsTrue(updated.TableStats[0].Rows == 1);
            Assert.IsTrue(updated.BuildVersionLabel == "Build 2");
            Assert.IsTrue(updated.DataPointsFromAITotal == 1);      // not updated as update didn't include

        }



        [TestMethod]
        public void AnonUsageStatsModelDecryptTests()
        {
            const string SECRET = "Test123";

            var tenantId = Guid.NewGuid();

            var statsModel1 = AnonUsageStatsModelLoader.Load(tenantId, null);
            Thread.Sleep(10); // Make sure there's difference between generated dates
            var statsModel2 = AnonUsageStatsModelLoader.Load(tenantId, null);

            Assert.AreNotEqual(statsModel1.Generated, statsModel2.Generated);

            var s = statsModel1.GenerateSecretFromObjectProps(SECRET);
            var sWrongSecret = statsModel1.GenerateSecretFromObjectProps(SECRET + "2");
            Assert.IsNotNull(s);

            // Same shared secret & model. Should work.
            Assert.IsTrue(statsModel1.IsValidSecretForThisObject(s, SECRET));

            // the secret from one model should not work for another model
            Assert.IsFalse(statsModel2.IsValidSecretForThisObject(s, SECRET));

            // ...or the wrong shared secret
            Assert.IsFalse(statsModel2.IsValidSecretForThisObject(sWrongSecret, SECRET));

        }

        [TestMethod]
        public async Task InMemoryStatsDatesLoader_PersistsAcrossCallsOnSameInstance()
        {
            // Program.cs hoists a single IStatsDatesLoader instance outside the import-cycle
            // while(runAgain) loop precisely so the in-memory fallback can throttle across
            // cycles. This test pins that contract: a single instance must survive Register +
            // Get round-trips.
            var loader = new InMemoryStatsDatesLoader();
            Assert.IsNull(await loader.GetLastUploadDt(), "Fresh loader should return null until something registers.");

            var before = DateTime.Now;
            await loader.RegisterLastUploadDt();
            var after = DateTime.Now;

            var seen = await loader.GetLastUploadDt();
            Assert.IsNotNull(seen, "Same-instance GetLastUploadDt must observe the just-registered timestamp.");
            Assert.IsTrue(seen.Value >= before && seen.Value <= after, $"Recorded timestamp {seen} should fall within [{before}, {after}].");
        }

        [TestMethod]
        public async Task InMemoryStatsDatesLoader_FreshInstancesAreIndependent()
        {
            // Conversely, two distinct instances must NOT share state. If Program.cs ever
            // regressed to constructing a new loader per import cycle, this guards us against
            // the cycle-N+1 "always thinks last upload was never" behaviour.
            var loaderA = new InMemoryStatsDatesLoader();
            await loaderA.RegisterLastUploadDt();
            Assert.IsNotNull(await loaderA.GetLastUploadDt());

            var loaderB = new InMemoryStatsDatesLoader();
            Assert.IsNull(await loaderB.GetLastUploadDt(),
                "Per-instance state: a separate loader instance must NOT see the timestamp written to loaderA. " +
                "Program.cs must construct exactly one loader for the process lifetime.");
        }

        [TestMethod]
        public async Task InMemoryStatsDatesLoader_HonoursMinWaitThrottleAcrossCycles()
        {
            // End-to-end: the SAME loader instance threaded through two UsageStatsManager
            // invocations (simulating two import cycles) should let the first through and
            // suppress the second via MIN_WAIT.
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var tenantId = Guid.NewGuid();
            var uploader = new FakeStatsUploader(logger, false);

            // Single shared loader, mirroring Program.cs hoisting it outside the loop.
            var sharedLoader = new InMemoryStatsDatesLoader();

            var mgr1 = new UsageStatsManager(new AlwaysWorksUsageStatsBuilder(logger, tenantId), sharedLoader, uploader, logger);
            Assert.IsTrue(await mgr1.ProcessAndUploadStats(), "First cycle should upload.");

            var mgr2 = new UsageStatsManager(new AlwaysWorksUsageStatsBuilder(logger, tenantId), sharedLoader, uploader, logger);
            Assert.IsFalse(await mgr2.ProcessAndUploadStats(), "Second cycle (same loader) must be throttled by cycle 1's RegisterLastUploadDt.");
        }

        [TestMethod]
        public async Task UsageStatsManager_AllowTelemetryFalse_DoesNotUpload()
        {
            // Tenant operators can opt out of telemetry by setting AllowTelemetry=false on the
            // saved BaseSolutionInstallConfig. Pin that kill switch end-to-end: the manager
            // must NOT call the uploader, and ProcessAndUploadStats must return false so the
            // caller knows no upload happened.
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var tenantId = Guid.NewGuid();
            var loader = new InMemoryStatsDatesLoader();
            var uploader = new CountingStatsUploader();

            var builder = new AlwaysWorksUsageStatsBuilder(logger, tenantId, allowTelemetry: false);
            var mgr = new UsageStatsManager(builder, loader, uploader, logger);

            var result = await mgr.ProcessAndUploadStats();

            Assert.IsFalse(result, "AllowTelemetry=false must short-circuit to a non-uploaded result.");
            Assert.AreEqual(0, uploader.UploadCount, "Uploader must not be invoked when telemetry is disabled.");
            Assert.IsNull(await loader.GetLastUploadDt(), "RegisterLastUploadDt must not run when no upload happened — otherwise opt-out would silently throttle the next opt-in.");
        }

        /// <summary>
        /// The configuration saved last decides whether usage reports are sent, even when it was saved from a machine in a
        /// time zone further west, whose installer stamps it with an earlier local time than the configuration it replaced.
        /// </summary>
        [TestMethod]
        public async Task SqlUsageStatsBuilder_TheConfigSavedLast_Decides_WhateverItsLocalTimestamp()
        {
            using (var scratch = ScratchDatabase.Create("ConfigOrder"))
            {
                // sys_configs as the v1-0-9 migration creates it. It must exist before the context first opens the
                // database, or EF's initializer takes the empty database for one to create.
                scratch.Execute(
                    "CREATE TABLE dbo.sys_configs (id int IDENTITY(1,1) NOT NULL PRIMARY KEY, config_json nvarchar(max) NULL, " +
                    "date_applied datetime NOT NULL, installed_by_username nvarchar(max) NULL, messages nvarchar(max) NULL);");

                // 11:30 UTC, saved from a machine on UTC+5:30: usage reports on. 14:00 UTC, saved from a machine on UTC-5:
                // the admin opts out.
                SaveConfig(scratch, allowTelemetry: true, localTime: new DateTime(2026, 3, 2, 17, 0, 0));
                SaveConfig(scratch, allowTelemetry: false, localTime: new DateTime(2026, 3, 2, 9, 0, 0));

                var logger = AnalyticsLogger.ConsoleOnlyTracer();
                using (var db = new AnalyticsEntitiesContext(scratch.ConnectionString, true, false))
                {
                    var builder = new SqlUsageStatsBuilder(db, logger, Guid.Empty);
                    Assert.IsFalse((await builder.GetLastAppliedSolutionConfig()).AllowTelemetry,
                        "The opt-out was saved last, so it wins over a configuration with a later local time.");

                    // Opting back in later, from anywhere, takes effect too.
                    SaveConfig(scratch, allowTelemetry: true, localTime: new DateTime(2026, 3, 3, 9, 0, 0));
                    Assert.IsTrue((await builder.GetLastAppliedSolutionConfig()).AllowTelemetry);
                }
            }
        }

        private static void SaveConfig(ScratchDatabase scratch, bool allowTelemetry, DateTime localTime)
        {
            var json = JsonConvert.SerializeObject(new BaseSolutionInstallConfig { AllowTelemetry = allowTelemetry, SolutionConfig = new TargetSolutionConfig() });
            scratch.Execute(
                $"INSERT INTO dbo.sys_configs (config_json, date_applied) VALUES (N'{json.Replace("'", "''")}', '{localTime:yyyy-MM-ddTHH:mm:ss}');");
        }

        [TestMethod]
        public async Task WebApiStatsUploader_BlankConfig_ThrowsInvalidOperationException()
        {
            // The uploader contract is "no URL or no secret = configuration error, throw". This is
            // by design: UsageStatsManager.ProcessAndFailSilently catches the throw and logs a
            // warning, but no upload happens. Pin both halves of that contract.
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var model = AnonUsageStatsModelLoader.Load(Guid.NewGuid(), null);

            using (var uploader = new WebApiStatsUploader(string.Empty, string.Empty, logger))
            {
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                    async () => await uploader.UploadToServer(model),
                    "Empty URL + empty secret must throw — caller (ProcessAndFailSilently) relies on this to skip uploading when the operator hasn't configured StatsApiUrl/StatsApiSecret.");
            }

            using (var uploader = new WebApiStatsUploader("https://stats.example/", string.Empty, logger))
            {
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                    async () => await uploader.UploadToServer(model),
                    "Empty secret alone must also throw — half-configured uploader is treated as misconfigured.");
            }
        }

        [TestMethod]
        public async Task UsageStatsManager_BlankUploaderConfig_FailsSilently()
        {
            // End-to-end: a misconfigured uploader must NOT escape ProcessAndFailSilently. The
            // importer's main loop calls ProcessAndFailSilently exactly so transient/config
            // failures in telemetry never break the import cycle.
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var tenantId = Guid.NewGuid();
            using (var uploader = new WebApiStatsUploader(string.Empty, string.Empty, logger))
            {
                var mgr = new UsageStatsManager(new AlwaysWorksUsageStatsBuilder(logger, tenantId), new InMemoryStatsDatesLoader(), uploader, logger);
                var result = await mgr.ProcessAndFailSilently();
                Assert.IsFalse(result, "ProcessAndFailSilently must report failure but not throw when the uploader is misconfigured.");
            }
        }

        /// <summary>
        /// Issue #206 (1): a rejected upload used to be logged and then treated as a success, so the
        /// "last uploaded" date advanced and the report wasn't retried for a whole day - telemetry silently lost.
        /// </summary>
        [TestMethod]
        public async Task WebApiStatsUploader_ServerRejectsUpload_Throws()
        {
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var model = AnonUsageStatsModelLoader.Load(Guid.NewGuid(), null);

            using (var client = new HttpClient(new StubHandler(HttpStatusCode.InternalServerError)))
            using (var uploader = new WebApiStatsUploader("https://stats.example/", "shared-secret", logger, client))
            {
                await Assert.ThrowsExceptionAsync<HttpRequestException>(
                    async () => await uploader.UploadToServer(model),
                    "A non-2xx response must throw so the caller does not register a successful upload.");
            }
        }

        [TestMethod]
        public async Task WebApiStatsUploader_ServerAcceptsUpload_DoesNotThrow()
        {
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var model = AnonUsageStatsModelLoader.Load(Guid.NewGuid(), null);

            using (var client = new HttpClient(new StubHandler(HttpStatusCode.OK)))
            using (var uploader = new WebApiStatsUploader("https://stats.example/", "shared-secret", logger, client))
            {
                await uploader.UploadToServer(model);
            }
        }

        [TestMethod]
        public async Task UsageStatsManager_FailedUpload_DoesNotAdvanceTheOnceADayThrottle()
        {
            // The MIN_WAIT throttle must only advance on a genuinely successful upload, otherwise a
            // server-side outage costs a full day of telemetry per failure.
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var tenantId = Guid.NewGuid();
            var loader = new InMemoryStatsDatesLoader();

            using (var client = new HttpClient(new StubHandler(HttpStatusCode.InternalServerError)))
            using (var uploader = new WebApiStatsUploader("https://stats.example/", "shared-secret", logger, client))
            {
                var mgr = new UsageStatsManager(new AlwaysWorksUsageStatsBuilder(logger, tenantId), loader, uploader, logger);

                Assert.IsFalse(await mgr.ProcessAndFailSilently(), "A rejected upload must be reported as a failure.");
                Assert.IsNull(await loader.GetLastUploadDt(), "A rejected upload must not register a last-upload date, so the next cycle retries.");
            }
        }

        /// <summary>Issue #206 (4): timestamps that feed the payload signature / document id must be UTC.</summary>
        [TestMethod]
        public void AnonUsageStatsModelLoader_GeneratedIsUtc()
        {
            var model = AnonUsageStatsModelLoader.Load(Guid.NewGuid(), null);

            Assert.IsTrue(model.Generated.HasValue);
            Assert.AreEqual(DateTimeKind.Utc, model.Generated.Value.Kind, "Generated must be UTC - it feeds the payload signature and the server-side document id.");
            Assert.IsTrue(Math.Abs((DateTime.UtcNow - model.Generated.Value).TotalMinutes) < 5);
        }

        /// <summary>
        /// The weekly adoption block used to use up its week as soon as it was computed - before the report carrying
        /// it had been uploaded or stored. A failed upload then lost it: the retry fell back to the last STORED block,
        /// which is a week older, or nothing at all on a first report.
        /// </summary>
        [TestMethod]
        public async Task UsageStatsManager_AFailedUploadKeepsTheFreshAdoptionBlockForTheRetry()
        {
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var startedUtc = DateTime.UtcNow.AddSeconds(-1);
            var oldBlockGenerated = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            using (var db = new AnalyticsEntitiesContext())
            {
                var config = new Common.Entities.Config.ConfigState
                {
                    ConfigJson = JsonConvert.SerializeObject(new BaseSolutionInstallConfig { AllowTelemetry = true, SolutionConfig = new TargetSolutionConfig() }),
                    DateApplied = DateTime.Now,
                };
                db.ConfigStates.Add(config);

                // An older stored block, as the last stored report would carry. The fresh one must win over it.
                db.TelemetryReports.Add(new Common.Entities.Entities.TelemetryReport
                {
                    Report = JsonConvert.SerializeObject(new AnonUsageStatsModel
                    {
                        AnonClientId = Guid.NewGuid().ToString("N"),
                        Adoption = new AnonAdoptionStats { GeneratedUtc = oldBlockGenerated, WindowDays = 28 },
                    }),
                    ReportSubmitted = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();

                try
                {
                    var cadence = new WebJob.Office365ActivityImporter.Engine.InMemoryImportLastRunStore();
                    var analysis = new CountingAdoptionAnalysisSource();
                    var collector = new AdoptionStatsCollector(analysis, cadence, new EmbeddedCsvSkuAllowList(),
                        new ImportTaskSettings { GraphUsersMetadata = true, Copilot = true }, logger);
                    var uploader = new RecordingStatsUploader { FailuresRemaining = 1 };
                    var manager = new UsageStatsManager(new SqlUsageStatsBuilder(db, logger, Guid.NewGuid(), collector),
                        new InMemoryStatsDatesLoader(), uploader, logger);

                    Assert.IsFalse(await manager.ProcessAndFailSilently(), "The first upload is rejected.");
                    Assert.IsNull(await cadence.GetLastRunUtc(AdoptionStatsCollector.LastRunKey),
                        "A block that never reached the server must not use up the week.");

                    Assert.IsTrue(await manager.ProcessAndFailSilently(), "The next cycle retries the upload.");

                    var first = uploader.Attempts[0].Adoption;
                    var retried = uploader.Attempts[1].Adoption;
                    Assert.IsNotNull(first);
                    Assert.IsNotNull(retried, "The retry must carry the adoption block.");
                    Assert.AreEqual(first.GeneratedUtc, retried.GeneratedUtc,
                        "It must be the block computed for the failed upload - not the older stored one.");
                    Assert.AreNotEqual(oldBlockGenerated, retried.GeneratedUtc);
                    Assert.AreEqual(1, analysis.Calls, "The retry re-sends the block it has, rather than repeating the analysis.");
                    Assert.IsNotNull(await cadence.GetLastRunUtc(AdoptionStatsCollector.LastRunKey),
                        "Once the report carrying it is uploaded and stored, the week is used up.");
                }
                finally
                {
                    db.ConfigStates.Remove(config);
                    db.TelemetryReports.RemoveRange(db.TelemetryReports.Where(r => r.ReportSubmitted >= startedUtc).ToList());
                    await db.SaveChangesAsync();
                }
            }
        }

        /// <summary>Counts analyses; returns a small synthetic summary.</summary>
        private class CountingAdoptionAnalysisSource : IAdoptionAnalysisSource
        {
            public int Calls { get; private set; }

            public Task<Common.Entities.CopilotAdoption.CopilotAdoptionSummary> GetCopilotSummary(CancellationToken cancellationToken)
            {
                Calls++;
                return Task.FromResult(new Common.Entities.CopilotAdoption.CopilotAdoptionSummary { WindowDays = 28, LicensedUsers = 500 });
            }

            public Task<Common.Entities.LicenceActivity.LicenceActivityOverview> GetLicenceOverview(CancellationToken cancellationToken)
                => Task.FromResult<Common.Entities.LicenceActivity.LicenceActivityOverview>(null);
        }

        /// <summary>Records every payload it is given, and rejects the first <see cref="FailuresRemaining"/>.</summary>
        private class RecordingStatsUploader : IStatsUploader
        {
            public int FailuresRemaining { get; set; }
            public System.Collections.Generic.List<AnonUsageStatsModel> Attempts { get; } = new System.Collections.Generic.List<AnonUsageStatsModel>();

            public Task UploadToServer(AnonUsageStatsModel stats)
            {
                Attempts.Add(stats);
                if (FailuresRemaining > 0)
                {
                    FailuresRemaining--;
                    throw new HttpRequestException("Synthetic rejected upload");
                }
                return Task.CompletedTask;
            }
        }

        /// <summary>Always returns the configured status code, so upload handling can be tested offline.</summary>
        private class StubHandler : HttpMessageHandler
        {
            private readonly HttpStatusCode _status;
            public StubHandler(HttpStatusCode status) { _status = status; }
            public string RequestBody { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                RequestBody = await request.Content.ReadAsStringAsync();
                return new HttpResponseMessage(_status) { RequestMessage = request };
            }
        }
    }

    // Always-works variant of the stats builder for end-to-end tests that don't want the
    // first-call crash behaviour of ShittyUsageStatsReporterAdaptor.
    internal class AlwaysWorksUsageStatsBuilder : BaseUsageStatsBuilder
    {
        private readonly bool _allowTelemetry;

        public AlwaysWorksUsageStatsBuilder(ILogger logger, Guid tenantId, bool allowTelemetry = true) : base(logger, tenantId)
        {
            _allowTelemetry = allowTelemetry;
        }

        public override Task<BaseSolutionInstallConfig> GetLastAppliedSolutionConfig()
            => Task.FromResult(new BaseSolutionInstallConfig { AllowTelemetry = _allowTelemetry });

        public override Task<AnonUsageStatsModel> LoadUsageStatsModel(BaseSolutionInstallConfig lastSettings)
            => Task.FromResult(AnonUsageStatsModelLoader.Load(_tenantId, lastSettings));

        public override Task SaveUsageStatsModelToDatabase(AnonUsageStatsModel latestStats) => Task.CompletedTask;
    }

    // Records how many times UploadToServer was invoked. Lets tests assert that a code path
    // genuinely skipped uploading (vs. just succeeding silently).
    internal class CountingStatsUploader : IStatsUploader
    {
        public int UploadCount { get; private set; }

        public Task UploadToServer(AnonUsageStatsModel stats)
        {
            UploadCount++;
            return Task.CompletedTask;
        }
    }

    // It crashes, a lot. By design. 
    internal class ShittyDatesLoader : IStatsDatesLoader
    {
        private readonly ILogger _logger;
        private bool _returnNullGetLastUploadDt = true;
        private bool _crashRegisterLastUploadDt = true;

        public ShittyDatesLoader(ILogger logger)
        {
            _logger = logger;
        }

        public Task<DateTime?> GetLastUploadDt()
        {
            if (_returnNullGetLastUploadDt)
            {
                _returnNullGetLastUploadDt = false;
                DateTime? dtNull = null;
                return Task.FromResult(dtNull);
            }
            _logger.LogInformation($"{UsageStatsManager.LOG_PREFIX}got pretend stats uploaded date/time");

            DateTime? dt = DateTime.Now.AddDays(-2);
            return Task.FromResult(dt);
        }

        public Task RegisterLastUploadDt()
        {
            if (_crashRegisterLastUploadDt)
            {
                _crashRegisterLastUploadDt = false;
                throw new Exception();
            }

            _logger.LogInformation($"{UsageStatsManager.LOG_PREFIX}pretend registered last stats upload date/time");
            return Task.CompletedTask;
        }
    }

    // It crashes, a lot. By design. 
    internal class ShittyUsageStatsReporterAdaptor : BaseUsageStatsBuilder
    {
        private bool _crashGetLastSettings = true;
        private bool _crashLoadUsageStatsModel = true;
        private bool _crashSaveUsageStatsModelToDatabase = true;

        public ShittyUsageStatsReporterAdaptor(ILogger logger, Guid tenantId) : base(logger, tenantId)
        {
        }

        public override Task<BaseSolutionInstallConfig> GetLastAppliedSolutionConfig()
        {
            if (_crashGetLastSettings)
            {
                _crashGetLastSettings = false;
                throw new Exception("Test crash");
            }
            _logger.LogInformation($"{UsageStatsManager.LOG_PREFIX}got pretend last solution settings");

            return Task.FromResult(new BaseSolutionInstallConfig() { AllowTelemetry = true }); ;
        }

        public override Task<AnonUsageStatsModel> LoadUsageStatsModel(BaseSolutionInstallConfig lastSettings)
        {
            if (_crashLoadUsageStatsModel)
            {
                _crashLoadUsageStatsModel = false;
                throw new Exception();
            }
            _logger.LogInformation($"{UsageStatsManager.LOG_PREFIX}pretend generated latest stats");

            return Task.FromResult(AnonUsageStatsModelLoader.Load(_tenantId, lastSettings));
        }


        public override Task SaveUsageStatsModelToDatabase(AnonUsageStatsModel latestStats)
        {
            if (_crashSaveUsageStatsModelToDatabase)
            {
                _crashSaveUsageStatsModelToDatabase = false;
                throw new Exception("crashed saving stats to DB");
            }
            _logger.LogInformation($"{UsageStatsManager.LOG_PREFIX}pretend saved stats to DB");

            return Task.CompletedTask;
        }

    }

    internal class FakeStatsUploader : IStatsUploader
    {
        private readonly ILogger _logger;
        private bool _crashUploadToServer = true;

        public FakeStatsUploader(ILogger logger, bool crashFirstTime)
        {
            _logger = logger;
            _crashUploadToServer = crashFirstTime;
        }

        public Task UploadToServer(AnonUsageStatsModel latestStats)
        {
            if (_crashUploadToServer)
            {
                _crashUploadToServer = false;
                throw new Exception("crashed uploading to server");
            }
            _logger.LogInformation($"{UsageStatsManager.LOG_PREFIX}pretend uploaded to stats");

            return Task.CompletedTask;
        }
    }
}
