using Common.Entities;
using Common.Entities.Config;
using Common.Entities.UserScope;
using DataUtils;
using Microsoft.Data.SqlClient;
using Microsoft.Kiota.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity.Core;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Tests.UnitTests.FakeLoaderClasses;
using UnitTests.FakeLoaderClasses;
using WebJob.Office365ActivityImporter.Engine;
using WebJob.Office365ActivityImporter.Engine.Graph;
using WebJob.Office365ActivityImporter.Engine.Graph.Sections;
using WebJob.Office365ActivityImporter.Engine.Graph.Teams;

namespace Tests.UnitTests
{
    /// <summary>
    /// Pins what <see cref="ProductionGraphImportSectionFactory"/> composes: which sections exist, in what
    /// order, which <c>ImportJobSettings</c> flag switches each one on, which cadence key and interval it
    /// carries, and the exact "Skipping ..." line an operator greps for.
    ///
    /// This is the evidence that lifting the section bodies out of <c>GraphImporter</c> (issue #376) changed
    /// nothing an operator can observe. It runs offline: the factory builds a Graph client and user-group
    /// cache but neither touches the network until a call is actually made. The failure tests run production
    /// section descriptors and replace only the import bodies that would require external services.
    /// </summary>
    [TestClass]
    public class GraphImportSectionCompositionTests
    {
        private static AppConfig SettingsWithDistinctIntervals()
        {
            // Deliberately distinct so a section reading the wrong interval property fails rather than
            // matching by coincidence.
            return new AppConfig
            {
                ImportJobSettings = new ImportTaskSettings(),
                GraphMetadataImportIntervalHours = 11,
                GraphCopilotUsageReportsIntervalHours = 22,
                GraphTeamsImportIntervalHours = 33,
                CopilotInteractionHistoryIntervalHours = 44,
                UserGroupsFilter = "Pilot Group;Καλημέρα κόσμε",
                DaysBeforeNowToDownload = 9,
            };
        }

        private static ProductionGraphImportSectionFactory BuildFactory(AppConfig settings, ActivityReportsImport activityReports,
            IUserImportScopeProvider userScopeProvider = null)
        {
            return new ProductionGraphImportSectionFactory(
                AnalyticsLogger.ConsoleOnlyTracer(),
                settings,
                graphAppIndentityOAuthContext: null,
                graphClient: null,
                sentEmailMailboxSkipList: null,
                activityReportsImport: activityReports,
                dbContextFactory: null,
                clock: null,
                userScopeProvider: userScopeProvider);
        }

        private static ActivityReportsImport NeverCalled()
        {
            return (days, client, scope) => throw new AssertFailedException("The activity-report phase must not run while sections are merely being composed.");
        }

        internal static ProductionGraphImportSectionFactory MetadataFactory(AppConfig settings, IImportLastRunStore store,
            IClock clock, Func<Task<bool>> importMetadata, ActivityReportsImport reports = null, CancellationToken stop = default)
        {
            return new ProductionGraphImportSectionFactory(AnalyticsLogger.ConsoleOnlyTracer(), settings,
                graphAppIndentityOAuthContext: null, graphClient: null, sentEmailMailboxSkipList: null,
                activityReportsImport: reports ?? NeverCalled(), dbContextFactory: null, clock: clock, lastRunStore: store,
                userScopeProvider: TestUserScopes.Provider(TestUserScopes.Of("pilot@contoso.com")), shutdownToken: stop,
                importUserMetadata: _ => importMetadata());
        }

        [DataTestMethod]
        [DataRow(429, true)]
        [DataRow(503, true)]
        [DataRow(400, false)]
        [DataRow(403, false)]
        [DataRow(501, false)]
        public async Task ProductionMetadata_IsolatesOnlyRetryableGraphResponses(int status, bool recoverable)
        {
            await AssertMetadataFailure(new ApiException { ResponseStatusCode = status }, recoverable);
        }

        [TestMethod]
        public async Task ProductionMetadata_IsolatesManualGraphRequestFailure()
        {
            await AssertMetadataFailure(new GraphHttpException(HttpStatusCode.ServiceUnavailable,
                "https://graph.microsoft.com/v1.0/subscribedSkus", null, null), true);
        }

        [TestMethod]
        public async Task ProductionMetadata_OrdinaryIncompleteResultRetriesWithoutBackoff()
        {
            var settings = MetadataSettings();
            settings.ImportJobSettings.GraphUsageReports = false;
            var store = new InMemoryImportLastRunStore();
            var clock = new FixedClock(DateTime.UtcNow);
            var runs = 0;
            var factory = MetadataFactory(settings, store, clock, () => Task.FromResult(++runs > 1));
            var importer = new GraphImporter(AnalyticsLogger.ConsoleOnlyTracer(), settings, factory, store, clock);

            await importer.GetAndSaveAllGraphData(settings);
            await AssertMetadataUnstamped(store, false);
            await importer.GetAndSaveAllGraphData(settings);

            Assert.AreEqual(2, runs, "An ordinary incomplete result leaves metadata due immediately.");
            Assert.AreEqual(clock.UtcNow, await store.GetLastRunUtc(ProductionGraphImportSectionFactory.GraphUsersMetadataLastImportedKey));
        }

        [TestMethod]
        public async Task ProductionMetadata_DoesNotInferAnOutageFromExceptionText()
        {
            await AssertMetadataFailure(new InvalidOperationException("The connection is broken; the writer lock was lost."), false);
        }

        [DataTestMethod]
        [DataRow("WAITFOR DELAY '00:00:05';", -2, true)]
        [DataRow("SELECT id FROM dbo.missing_test_table;", 208, false)]
        public async Task ProductionMetadata_IsolatesOnlyRetryableSqlErrors(string commandText, int number, bool recoverable)
        {
            using (var database = ScratchDatabase.Create("MetadataFailure"))
            using (var connection = new SqlConnection(database.ConnectionString))
            using (var command = new SqlCommand(commandText, connection) { CommandTimeout = 1 })
            {
                await connection.OpenAsync();
                var sql = await Assert.ThrowsExactlyAsync<SqlException>(() => command.ExecuteNonQueryAsync());
                Assert.AreEqual(number, sql.Number);
                await AssertMetadataFailure(new EntityCommandExecutionException("synthetic EF6 wrapper", sql), recoverable);
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ProductionMetadata_CancellationNeverSchedulesRetryOrContinues(bool hostStopsWithRetryableError)
        {
            using (var stop = new CancellationTokenSource())
            {
                var settings = MetadataSettings();
                var store = new InMemoryImportLastRunStore();
                var factory = MetadataFactory(settings, store, new FixedClock(DateTime.UtcNow), () =>
                {
                    if (!hostStopsWithRetryableError) throw new OperationCanceledException();
                    stop.Cancel();
                    throw new ApiException { ResponseStatusCode = 503 };
                }, stop: stop.Token);
                var importer = new GraphImporter(AnalyticsLogger.ConsoleOnlyTracer(), settings, factory, store,
                    new FixedClock(DateTime.UtcNow), stop.Token);

                await Assert.ThrowsAsync<OperationCanceledException>(() => importer.GetAndSaveAllGraphData(settings));
                await AssertMetadataUnstamped(store, false);
            }
        }

        private static AppConfig MetadataSettings()
        {
            var settings = SettingsWithDistinctIntervals();
            settings.ForceGraphMetadataImport = false;
            settings.ImportJobSettings = new ImportTaskSettings { GraphUsersMetadata = true, GraphUsageReports = true };
            return settings;
        }

        private static async Task AssertMetadataFailure(Exception failure, bool recoverable)
        {
            var settings = MetadataSettings();
            var store = new InMemoryImportLastRunStore();
            var clock = new FixedClock(DateTime.UtcNow);
            var reportRuns = 0;
            var factory = MetadataFactory(settings, store, clock, () => Task.FromException<bool>(failure),
                (days, client, scope) => { reportRuns++; return Task.FromResult(true); });
            var importer = new GraphImporter(AnalyticsLogger.ConsoleOnlyTracer(), settings, factory, store, clock);

            if (recoverable)
            {
                await importer.GetAndSaveAllGraphData(settings);
            }
            else
            {
                var thrown = await Assert.ThrowsAsync<Exception>(() => importer.GetAndSaveAllGraphData(settings));
                Assert.AreSame(failure, thrown);
            }

            Assert.AreEqual(recoverable ? 1 : 0, reportRuns);
            await AssertMetadataUnstamped(store, recoverable);
        }

        private static async Task AssertMetadataUnstamped(InMemoryImportLastRunStore store, bool backedOff)
        {
            var key = ProductionGraphImportSectionFactory.GraphUsersMetadataLastImportedKey;
            Assert.IsNull(await store.GetLastRunUtc(key));
            Assert.AreEqual(backedOff ? 1 : 0, (await store.GetFailureState(key))?.ConsecutiveFailures ?? 0);
        }

        [TestMethod]
        public void ProductionSections_AreTheSevenSectionsInRunOrder()
        {
            var sections = BuildFactory(SettingsWithDistinctIntervals(), NeverCalled())
                .CreateSections(SettingsWithDistinctIntervals());

            CollectionAssert.AreEqual(
                new[]
                {
                    "User metadata refresh",
                    "Copilot usage reports",
                    "Agent 365 package catalog",
                    "Teams import",
                    "Copilot interaction history import",
                    "Usage reports",
                    "Sent emails import",
                },
                sections.Select(s => s.Name).ToArray(),
                "Section order is behaviour: user metadata runs before everything that joins to the users table, "
                + "the cheap tenant-aggregate Copilot reports run before the per-user one, and the usage reports - "
                + "which run in the deferred pass, started in the background at the end of a cycle (#706) - are listed after "
                + "the main pass. Sent email, which costs a Graph call per mailbox, is the last import of the cycle (#847).");
        }

        [TestMethod]
        public void ProductionSections_OnlyTheUsageReportsAreDeferred()
        {
            var sections = BuildFactory(SettingsWithDistinctIntervals(), NeverCalled())
                .CreateSections(SettingsWithDistinctIntervals());

            CollectionAssert.AreEqual(new[] { "Usage reports" },
                sections.Where(s => s.IsDeferred).Select(s => s.Name).ToArray(),
                "Only the once-a-day usage-report phase is taken off the import cycle (#706). The user import must "
                + "stay ahead of the audit import, and the Copilot usage reports are quick enough to stay where they are.");
        }

        [TestMethod]
        public void ProductionSections_OnlySentEmailRunsAtTheEndOfTheCycle()
        {
            var sections = BuildFactory(SettingsWithDistinctIntervals(), NeverCalled())
                .CreateSections(SettingsWithDistinctIntervals());

            CollectionAssert.AreEqual(new[] { "Sent emails import" },
                sections.OfType<IEndOfCycleSection>().Where(s => s.RunsAtEndOfCycle).Cast<IGraphImportSection>().Select(s => s.Name).ToArray(),
                "In the main pass, sent email holds up the audit, Copilot and cost imports for hours on a large tenant (#847).");
        }

        [TestMethod]
        public async Task InteractionHistory_StopsBeforeGraphAndEnrichmentUntilUpgradeFinishes_OtherSectionsContinue()
        {
            using (var db = ScratchDatabase.CreateMigrated("HistoryReadiness"))
            {
                var settings = MetadataSettings();
                settings.ConnectionStrings = new AppConnectionStrings { DatabaseConnectionString = db.ConnectionString };
                settings.ImportJobSettings.CopilotInteractionHistory = true;
                var store = new InMemoryImportLastRunStore();
                var clock = new FixedClock(DateTime.UtcNow);
                var history = 0;
                var reports = 0;
                var logger = AnalyticsLogger.ConsoleOnlyTracer();
                var factory = new ProductionGraphImportSectionFactory(logger, settings, null, null, null,
                    (days, client, scope) => { reports++; return Task.FromResult(true); }, null, clock, store, null,
                    CancellationToken.None, _ => Task.FromResult(true), _ => { history++; return Task.FromResult(true); });
                var importer = new GraphImporter(logger, settings, factory, store, clock);
                const string key = ProductionGraphImportSectionFactory.CopilotInteractionHistoryLastImportedKey;

                db.Execute("CREATE TABLE dbo.copilot_interaction_id_upgrade (seq int);");
                await importer.GetAndSaveAllGraphData(settings);
                Assert.AreEqual(0, history, "The Graph and Language import body must not start, even with a stamp.");
                Assert.IsNull(await store.GetLastRunUtc(key));
                Assert.AreEqual(1, reports);

                db.Execute(@"DROP TABLE dbo.copilot_interaction_id_upgrade;
UPDATE dbo.__MigrationHistory SET ContextKey = 'Contoso.Other' WHERE MigrationId = '202612221200001_WidenCopilotInteractionIds';");
                await importer.GetAndSaveAllGraphData(settings);
                Assert.AreEqual(0, history, "The last step can remove the checkpoint before validation and stamping.");
                Assert.IsNull(await store.GetLastRunUtc(key));
                Assert.AreEqual(2, reports);

                db.Execute("UPDATE dbo.__MigrationHistory SET ContextKey = 'Common.Entities.Migrations.Configuration' WHERE ContextKey = 'Contoso.Other';");
                await importer.GetAndSaveAllGraphData(settings);
                Assert.AreEqual(1, history, "The next cycle should recover without a process restart.");
                Assert.AreEqual(clock.UtcNow, await store.GetLastRunUtc(key));
            }
        }

        [TestMethod]
        public async Task UsageReportSection_RunsInTheDeferredPassOnly()
        {
            // Through the production composition AND the real orchestrator, not fakes: the main pass, which the
            // WebJob runs in its import cycle, must not start the usage reports, and the deferred pass, which it
            // starts in the background, must start them exactly once (#706). Every other section is switched off, so
            // nothing here reaches Graph, SQL or Azure Storage.
            var settings = SettingsWithDistinctIntervals();
            settings.ForceGraphMetadataImport = false;
            settings.ImportJobSettings = new ImportTaskSettings { GraphUsageReports = true };

            var runs = 0;
            var factory = BuildFactory(settings, (days, client, userScope) =>
            {
                runs++;
                return Task.FromResult(true);
            });
            var importer = new GraphImporter(AnalyticsLogger.ConsoleOnlyTracer(), settings, factory,
                new RecordingImportLastRunStore(), new FixedClock(new DateTime(2026, 10, 6, 12, 0, 0, DateTimeKind.Utc)));

            await importer.GetAndSaveNonDeferredGraphData(settings);
            Assert.AreEqual(0, runs, "The main pass runs before the audit import, so it must not hold the audit import behind the usage reports.");

            await importer.GetAndSaveDeferredGraphData(settings);
            Assert.AreEqual(1, runs, "The deferred pass is where the usage reports now run.");

            await importer.GetAndSaveAllGraphData(settings);
            Assert.AreEqual(2, runs, "A one-shot caller still runs the usage reports.");
        }

        [TestMethod]
        public void ProductionSections_KeepTheOriginalSkippedMessages()
        {
            // These lines are what an operator greps the WebJob log for when an import "isn't running".
            var expected = new Dictionary<string, string>
            {
                { "User metadata refresh", "Skipping user metadata import" },
                { "Usage reports", "Skipping usage reports import" },
                { "Copilot usage reports", "Skipping Graph Copilot usage reports import" },
                { "Agent 365 package catalog", "Skipping Agent 365 package catalog import" },
                { "Teams import", "Skipping Teams import" },
                { "Sent emails import", "Skipping sent emails import" },
                { "Copilot interaction history import", "Skipping Copilot interaction history import" },
            };

            foreach (var section in BuildFactory(SettingsWithDistinctIntervals(), NeverCalled()).CreateSections(SettingsWithDistinctIntervals()))
            {
                Assert.AreEqual(expected[section.Name], section.DisabledMessage, $"Wrong 'skipping' message for {section.Name}.");
            }
        }

        [TestMethod]
        public void ProductionSections_CarryTheOriginalCadenceKeysAndIntervals()
        {
            var settings = SettingsWithDistinctIntervals();
            var sections = BuildFactory(settings, NeverCalled()).CreateSections(settings).ToDictionary(s => s.Name);

            AssertGated(sections["User metadata refresh"], "GraphUsersMetadataLastImported", 11);
            AssertGated(sections["Copilot usage reports"], "GraphCopilotUsageReportsLastImported", 22);
            AssertGated(sections["Agent 365 package catalog"], "Agent365PackageCatalogLastImported", 24);
            AssertGated(sections["Teams import"], "GraphTeamsLastImported", 33);
            AssertGated(sections["Copilot interaction history import"], "CopilotInteractionHistoryLastImported", 44);

            // The activity/usage-report phase throttles itself via ISingleDateStore, and the sent-email
            // import has never been gated at all. Giving either a cadence key would double-gate it.
            AssertUngated(sections["Usage reports"]);
            AssertUngated(sections["Sent emails import"]);
        }

        private static void AssertGated(IGraphImportSection section, string expectedKey, int expectedIntervalHours)
        {
            Assert.AreEqual(expectedKey, section.CadenceKey, $"{section.Name} must keep its cadence key - operators clear these rows by hand.");
            Assert.AreEqual(expectedIntervalHours, section.IntervalHours, $"{section.Name} is reading the wrong interval setting.");
        }

        private static void AssertUngated(IGraphImportSection section)
        {
            Assert.IsNull(section.CadenceKey, $"{section.Name} must not be cadence-gated.");
        }

        /// <summary>
        /// Without a Storage account the sent-email checkpoints are kept in memory. The sections are rebuilt every import cycle, and a
        /// store created inside one forgot every mailbox's checkpoint each cycle - so, with the per-mailbox read bound, every mailbox
        /// restarted from the first page of its sent items every cycle and never got further. The fallback is one store per process.
        /// </summary>
        [TestMethod]
        public async Task SentEmailCheckpoints_WithoutStorage_SurviveTheNextCycle()
        {
            var firstCycle = ProductionGraphImportSectionFactory.SelectSentEmailDeltaTokenStore(null, AnalyticsLogger.ConsoleOnlyTracer());
            await firstCycle.SetDeltaToken("SentEmails-user@contoso.example", "token-after-page-1");

            var nextCycle = ProductionGraphImportSectionFactory.SelectSentEmailDeltaTokenStore(null, AnalyticsLogger.ConsoleOnlyTracer());

            Assert.AreSame(firstCycle, nextCycle, "One in-memory store for the life of the process.");
            Assert.AreEqual("token-after-page-1", await nextCycle.GetDeltaToken("SentEmails-user@contoso.example"));
        }

        [TestMethod]
        public void SentEmailCheckpoints_WithStorage_AreDurable_NotTheInMemoryFallback()
        {
            var state = new Common.Entities.State.InMemoryKeyValueStore();

            var store = ProductionGraphImportSectionFactory.SelectSentEmailDeltaTokenStore(state, AnalyticsLogger.ConsoleOnlyTracer());

            Assert.IsInstanceOfType(store, typeof(WebJob.Office365ActivityImporter.Engine.Graph.Email.PersistedDeltaTokenStore));
        }

        [TestMethod]
        public void TeamsImport_IsTheOnlySectionThatBacksOffAfterReturningFalse()
        {
            var settings = SettingsWithDistinctIntervals();
            var sections = BuildFactory(settings, NeverCalled()).CreateSections(settings);

            var backingOff = sections.Where(s => s is IFailureBackoffSection b && b.BacksOffAfterFailure).Select(s => s.Name).ToList();

            CollectionAssert.AreEqual(new[] { "Teams import" }, backingOff, "User metadata must still retry ordinary incomplete results next cycle.");
        }

        [TestMethod]
        public void ProductionSections_EachMapToExactlyOneImportSettingFlag()
        {
            // One flag at a time, deliberately: turning several on at once would let two crossed mappings
            // both read as correct.
            var flags = new List<Tuple<string, Action<ImportTaskSettings>>>
            {
                Tuple.Create<string, Action<ImportTaskSettings>>("User metadata refresh", s => s.GraphUsersMetadata = true),
                Tuple.Create<string, Action<ImportTaskSettings>>("Usage reports", s => s.GraphUsageReports = true),
                Tuple.Create<string, Action<ImportTaskSettings>>("Copilot usage reports", s => s.GraphCopilotUsageReports = true),
                Tuple.Create<string, Action<ImportTaskSettings>>("Agent 365 package catalog", s => s.Agent365PackageCatalog = true),
                Tuple.Create<string, Action<ImportTaskSettings>>("Teams import", s => s.GraphTeams = true),
                Tuple.Create<string, Action<ImportTaskSettings>>("Sent emails import", s => s.SentEmails = true),
                Tuple.Create<string, Action<ImportTaskSettings>>("Copilot interaction history import", s => s.CopilotInteractionHistory = true),
            };

            var sections = BuildFactory(SettingsWithDistinctIntervals(), NeverCalled()).CreateSections(SettingsWithDistinctIntervals());

            var allOff = new ImportTaskSettings();
            CollectionAssert.AreEqual(new string[0], sections.Where(s => s.IsEnabled(allOff)).Select(s => s.Name).ToArray(),
                "With every import flag off, no section may run.");

            foreach (var flag in flags)
            {
                var settings = new ImportTaskSettings();
                flag.Item2(settings);

                CollectionAssert.AreEqual(new[] { flag.Item1 }, sections.Where(s => s.IsEnabled(settings)).Select(s => s.Name).ToArray(),
                    $"Turning on only the flag for '{flag.Item1}' must enable exactly that section.");
            }
        }

        [TestMethod]
        public async Task UsageReportSection_PassesTheUsageReportWindowAndTheSharedUserScope()
        {
            // Guards the one place the section list reads the per-cycle settings ARGUMENT rather than the
            // factory's own AppConfig, plus that the usage reports apply the process's shared UserGroupsFilter scope.
            // The window is UsageReportsDaysBack, NOT the audit import's DaysBeforeNowToDownload: Graph keeps ~28 days
            // of usage detail, and borrowing the audit's 6-day window lost any date that aged out before it imported.
            var fieldSettings = SettingsWithDistinctIntervals();
            var argumentSettings = SettingsWithDistinctIntervals();
            argumentSettings.DaysBeforeNowToDownload = 6;
            argumentSettings.UsageReportsDaysBack = 21;

            int observedDays = -1;
            UserImportScope observedScope = null;
            var sharedScope = TestUserScopes.Of("pilot@contoso.com");

            var factory = BuildFactory(fieldSettings, (days, client, userScope) =>
            {
                observedDays = days;
                observedScope = userScope;
                return Task.FromResult(true);
            }, TestUserScopes.Provider(sharedScope));

            var usageReports = factory.CreateSections(argumentSettings).Single(s => s.Name == "Usage reports");

            Assert.AreEqual(-1, observedDays, "Composing the sections must not run any of them.");

            Assert.IsTrue(await usageReports.RunAsync());
            Assert.AreEqual(21, observedDays, "The days window is the UsageReportsDaysBack passed to GetAndSaveAllGraphData.");
            Assert.AreSame(sharedScope, observedScope,
                "The usage reports apply the shared scope, so every import in the process uses the same resolution.");
        }

        [TestMethod]
        public void ProductionScopeProvider_ParsesTheConfiguredFilter_IncludingNonLatinGroupNames()
        {
            // No credentials are configured here, so the provider cannot build a Graph client; it must still parse the
            // filter (and fail open, with an error, when asked to resolve it) rather than throw at start-up.
            var provider = UserImportScopeProvider.CreateForGraph(SettingsWithDistinctIntervals(), AnalyticsLogger.ConsoleOnlyTracer());

            CollectionAssert.AreEqual(new[] { "Pilot Group", "Καλημέρα κόσμε" }, provider.Filter.Patterns,
                "The user-group filter is parsed from configuration - including non-Latin group names.");
        }

        [TestMethod]
        public async Task CopilotUsageReportCadence_FailedReportDoesNotRedownloadSuccessfulReportsBeforeInterval()
        {
            var clock = new FixedClock(new DateTime(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc));
            var store = new RecordingImportLastRunStore();
            var runner = new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner(
                AnalyticsLogger.ConsoleOnlyTracer(),
                store,
                clock,
                intervalHours: 24,
                force: false);

            var trendRuns = 0;
            var summaryRuns = 0;
            var userDetailRuns = 0;

            var reports = new[]
            {
                new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner.Report("Copilot user-count trend", "copilot-trend", () => { trendRuns++; return Task.FromResult(true); }),
                new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner.Report("Copilot user-count summary", "copilot-summary", () => { summaryRuns++; return Task.FromResult(false); }),
                new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner.Report("Copilot per-user usage detail", "copilot-user-detail", () => { userDetailRuns++; return Task.FromResult(true); }),
            };

            Assert.IsFalse(await runner.RunAsync(reports),
                "The section must still report failure so the failed report can retry next cycle.");
            Assert.IsFalse(await runner.RunAsync(reports),
                "The second cycle should retry only the failed report while the successful reports remain gated.");

            Assert.AreEqual(1, trendRuns, "The successful aggregate trend report must not be re-downloaded before its interval.");
            Assert.AreEqual(2, summaryRuns, "The failed report remains eligible to retry.");
            Assert.AreEqual(1, userDetailRuns, "The expensive per-user detail report must not be re-downloaded before its interval.");
            CollectionAssert.AreEquivalent(new[] { "copilot-trend", "copilot-user-detail" },
                store.Writes.Select(w => w.Key).ToArray(),
                "Only reports that succeeded should get per-report cadence stamps.");
        }

        [TestMethod]
        public async Task CopilotUsageReportCadence_AllReportsSucceededReturnsTrueAndStampsEveryReport()
        {
            var clock = new FixedClock(new DateTime(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc));
            var store = new RecordingImportLastRunStore();
            var runner = new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner(
                AnalyticsLogger.ConsoleOnlyTracer(),
                store,
                clock,
                intervalHours: 24,
                force: false);

            var reports = new[]
            {
                new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner.Report("Copilot user-count trend", "copilot-trend", () => Task.FromResult(true)),
                new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner.Report("Copilot user-count summary", "copilot-summary", () => Task.FromResult(true)),
                new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner.Report("Copilot per-user usage detail", "copilot-user-detail", () => Task.FromResult(true)),
            };

            Assert.IsTrue(await runner.RunAsync(reports),
                "When every report succeeds, the Copilot section can be stamped by the outer gate.");
            CollectionAssert.AreEquivalent(new[] { "copilot-trend", "copilot-summary", "copilot-user-detail" },
                store.Writes.Select(w => w.Key).ToArray(),
                "Every successful report should get its own cadence stamp.");
        }

        [TestMethod]
        public async Task CopilotUsageReportCadence_WeeklyReading_IsStampedOnlyWhenItAskedForAReading()
        {
            // The weekly 7-day reading can only be taken while Microsoft's newest per-user report is dated that Sunday.
            // Cycle 1: the 28-day import fails, so the weekly check finds nothing due. Cycle 2, minutes later: the 28-day
            // import recovers and records Sunday. The weekly check must run in cycle 2; a stamp from the no-op in cycle 1
            // held it back a whole interval, by when Graph had moved on to Monday and the week was lost.
            var clock = new FixedClock(new DateTime(2026, 9, 27, 12, 0, 0, DateTimeKind.Utc));
            var store = new RecordingImportLastRunStore();
            var runner = new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner(
                AnalyticsLogger.ConsoleOnlyTracer(), store, clock, intervalHours: 24, force: false);

            var userDetailSucceeds = false;
            var weeklyDue = false;
            var weeklyAttempted = false;
            var userDetailRuns = 0;
            var weeklyRuns = 0;
            var reports = new[]
            {
                new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner.Report("Copilot per-user usage detail", "copilot-user-detail",
                    () => { userDetailRuns++; weeklyDue = userDetailSucceeds; return Task.FromResult(userDetailSucceeds); }),
                new ProductionGraphImportSectionFactory.CopilotUsageReportCadenceRunner.Report("Copilot per-user weekly reading", "copilot-weekly",
                    () => { weeklyRuns++; weeklyAttempted = weeklyDue; return Task.FromResult(true); }, attempted: () => weeklyAttempted),
            };

            Assert.IsFalse(await runner.RunAsync(reports), "Cycle 1: the 28-day import failed.");
            Assert.IsFalse(store.Writes.Any(w => w.Key == "copilot-weekly"), "A weekly check that found nothing due is not stamped.");

            userDetailSucceeds = true;
            Assert.IsTrue(await runner.RunAsync(reports), "Cycle 2: the 28-day import recovered.");
            Assert.AreEqual(2, weeklyRuns, "The weekly check ran in the recovered cycle, so it could take the reading.");
            Assert.IsTrue(store.Writes.Any(w => w.Key == "copilot-weekly"), "A weekly check that asked for a reading is stamped.");

            // Cycle 3, minutes later, as when another report keeps the section retrying: the reading that was asked for is
            // not asked for again until the interval has passed, whether it was stored or discarded.
            Assert.IsTrue(await runner.RunAsync(reports));
            Assert.AreEqual(2, weeklyRuns, "Gated by its stamp after an attempt.");
            Assert.AreEqual(2, userDetailRuns, "The 28-day import is gated once it has succeeded.");
        }

        [TestMethod]
        public void TeamTokenManager_HoldsNoProcessWideState()
        {
            // TeamTokenManager used to keep a static Lazy<Dictionary<O365Team, RefreshOAuthToken>> keyed by
            // object identity. O365Team overrides neither Equals nor GetHashCode and GetRefreshToken has a
            // single call site that always passes a freshly-constructed team, so the lookup could never hit -
            // it only leaked a fully-populated O365Team per team per cycle for the life of the process, and
            // raced, because the Teams crawl runs teams in parallel. Removing it is what issue #376 is for;
            // this stops it coming back.
            var statics = typeof(TeamTokenManager)
                .GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .Where(f => !f.IsLiteral)   // const is fine; a static field is not
                .Select(f => f.Name)
                .ToArray();

            CollectionAssert.AreEqual(new string[0], statics,
                "TeamTokenManager must hold no process-wide state. Found: " + string.Join(", ", statics));
        }

        [TestMethod]
        public void O365Team_UsesReferenceEquality()
        {
            // The premise of the test above: identical teams are still different dictionary keys, which is
            // why the removed cache could never produce a hit. If O365Team ever gains value equality this
            // will fail, and the reasoning in TeamTokenManager's summary will need revisiting.
            Assert.AreEqual(typeof(object), typeof(O365Team).GetMethod("GetHashCode").DeclaringType,
                "O365Team does not override GetHashCode, so it is compared by reference.");
            Assert.AreEqual(typeof(object), typeof(O365Team).GetMethod("Equals", new[] { typeof(object) }).DeclaringType,
                "O365Team does not override Equals, so it is compared by reference.");
        }
    }
}
