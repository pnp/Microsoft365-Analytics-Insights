extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models;
using AnalyticsWeb::Web.AnalyticsWeb.Models.Health;
using AnalyticsWeb::Web.AnalyticsWeb.Models.UserDiagnostics;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities;
using Common.Entities.State;
using Common.Entities.UserDiagnostics;
using DataUtils.Sql;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data.Common;
using System.Data.Entity.Infrastructure.Interception;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    /// <summary>
    /// Tests for the home page's import-aware figures (api/SystemStatus).
    ///
    /// The point of the gating is that a permanent "Teams calls: 0" on a tenant that never switched the
    /// calls import on is indistinguishable from a broken import - and it is the first thing an admin
    /// sees. It is also a performance decision: a figure that is not shown is never counted, so a
    /// deployment with the web-traffic import off no longer pays for a COUNT(*) over <c>hits</c> on
    /// every home page load.
    /// </summary>
    [TestClass]
    public class SystemStatusOverviewTests
    {
        private static ImportTaskSettings NothingEnabled() => new ImportTaskSettings();

        [TestMethod]
        public void ApplicableCountKeys_NothingEnabled_KeepsOnlyTheImportAgnosticFigures()
        {
            var keys = SystemStatusAPIController.ApplicableCountKeys(NothingEnabled());

            // Users are filled by every import, so the figure is meaningful whatever is switched on.
            CollectionAssert.AreEqual(new List<string> { "users" }, keys);
        }

        [TestMethod]
        public void ApplicableCountKeys_UnknownSettings_ShowsEverything()
        {
            // No saved config yet: showing every figure beats showing an empty home page, and it is the
            // behaviour the page reports to the user ("import settings couldn't be read").
            var keys = SystemStatusAPIController.ApplicableCountKeys(null);

            Assert.IsTrue(keys.Contains("teamsCalls"));
            Assert.IsTrue(keys.Contains("webHits"));
            Assert.IsTrue(keys.Contains("dlpMatches"));
        }

        [TestMethod]
        public void ApplicableCountKeys_ActivityLogOnly_DoesNotOfferWebTrafficFigures()
        {
            var keys = SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { ActivityLog = true });

            CollectionAssert.AreEqual(new List<string> { "users", "auditEvents", "sharePointSites" }, keys);
        }

        [TestMethod]
        public void ApplicableCountKeys_WebTrafficOnly_AlsoOffersSharePointSites()
        {
            // sites are populated by either the audit feed or the web tracker, so either switch is enough.
            var keys = SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { WebTraffic = true });

            CollectionAssert.AreEqual(new List<string> { "users", "webHits", "trackedUrls", "sharePointSites" }, keys);
        }

        [TestMethod]
        public void ApplicableCountKeys_EachImportUnlocksItsOwnFigure()
        {
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { Copilot = true }).Contains("copilotInteractions"));
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { CopilotInteractionHistory = true }).Contains("copilotAiInteractions"));
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { SentEmails = true }).Contains("sentEmails"));
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { GraphTeams = true }).Contains("teams"));
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { GraphTeams = true }).Contains("teamsTracked"));
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { Calls = true }).Contains("teamsCalls"));
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { ImportPowerPlatform = true }).Contains("powerApps"));
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { ImportDlp = true }).Contains("dlpMatches"));
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { GraphUsersMetadata = true }).Contains("licenceTypes"));
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { CopilotStudioCredits = true }).Contains("copilotStudioCreditDays"));
            Assert.IsTrue(SystemStatusAPIController.ApplicableCountKeys(new ImportTaskSettings { AzureCostManagement = true }).Contains("azureCostDays"));
        }

        [TestMethod]
        public void ApplicableCountKeys_AreUnique()
        {
            // The SPA keys its icon map - and the server keys its per-shape cache entry - off these, so a
            // duplicate would silently collide.
            var keys = SystemStatusAPIController.ApplicableCountKeys(null);

            Assert.AreEqual(keys.Count, keys.Distinct().Count());
        }

        /// <summary>
        /// A count that never finishes - a blocked scan - must not hold the landing page: it fails at its deadline, a
        /// request that gives up stops waiting at once, and the failure is reused briefly rather than started again by
        /// the next burst of requests.
        /// </summary>
        [TestMethod]
        [Timeout(30000)]
        public async Task SharedCount_ThatNeverFinishes_FailsAtItsDeadline_AndIsNotStartedAgainByTheNextRequest()
        {
            var calls = 0;
            var never = new TaskCompletionSource<List<NamedCountModel>>();
            Func<CancellationToken, Task<List<NamedCountModel>>> stalled = ct =>
            {
                Interlocked.Increment(ref calls);
                return never.Task;
            };

            using (var cache = new MemoryCache("SystemStatusOverviewTests.Deadline"))
            using (var gaveUp = new CancellationTokenSource())
            {
                var shared = new SharedComputation<List<NamedCountModel>>(cache, "test::", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(300));

                var abandoned = shared.GetAsync("users", stalled, gaveUp.Token);
                var patient = shared.GetAsync("users", stalled, CancellationToken.None);
                gaveUp.Cancel();

                try
                {
                    await abandoned;
                    Assert.Fail("A request that gave up must stop waiting.");
                }
                catch (OperationCanceledException)
                {
                }

                await Assert.ThrowsExceptionAsync<TimeoutException>(() => patient);
                await Assert.ThrowsExceptionAsync<TimeoutException>(() => shared.GetAsync("users", stalled, CancellationToken.None));
                Assert.AreEqual(1, calls, "One count for every request, including the one after it failed.");
            }
        }

        /// <summary>
        /// Against a real database: every figure comes back, the whole-table ones from one read of the
        /// <c>sys.partitions</c> catalog view, and no table is counted row by row.
        /// </summary>
        [TestMethod]
        public async Task Figures_ComeFromOneCatalogRead_NotACountPerTable()
        {
            using (var db = new AnalyticsEntitiesContext())
            {
                db.Database.Initialize(false);
            }

            var recorder = new CommandRecorder();
            List<NamedCountModel> figures;
            DbInterception.Add(recorder);
            try
            {
                figures = await SystemStatusAPIController.CountFiguresAsync(SystemStatusAPIController.AllCountDefinitions, CancellationToken.None);
            }
            finally
            {
                DbInterception.Remove(recorder);
            }

            CollectionAssert.AreEqual(
                SystemStatusAPIController.AllCountDefinitions.Select(d => d.Key).ToList(),
                figures.Select(f => f.Key).ToList());
            Assert.IsTrue(figures.All(f => f.Count.HasValue && f.Count >= 0));
            Assert.IsTrue(figures.All(f => DataFigureKinds.All.Contains(f.Kind)), "Each figure says what it counts.");
            Assert.AreEqual(1, recorder.Commands.Count(c => c.Contains("sys.partitions")));
            Assert.IsFalse(recorder.Commands.Any(c => c.Contains("sys.dm_")),
                "A dynamic management view needs VIEW DATABASE STATE, which the web app's managed identity is not given.");
            Assert.IsFalse(recorder.Commands.Any(c => c.Contains("COUNT_BIG(*) FROM [dbo]")),
                "With the row counts available, no table is scanned to be counted.");
        }

        /// <summary>
        /// On an Entra-only server the web app signs in as its managed identity, which the installer makes only
        /// db_datareader, db_datawriter and db_ddladmin. The row counts were read from a DMV that needs VIEW DATABASE
        /// STATE, so they failed on every such deployment. Read here as a database user holding db_datareader alone.
        /// </summary>
        [TestMethod]
        public async Task RowCounts_NeedOnlyTheReadPermissionTheWebAppIsGiven()
        {
            const string reader = "ws_systemstatus_reader";
            using (var db = new AnalyticsEntitiesContext())
            {
                db.Database.Initialize(false);
                await AzureSqlTokenAuth.OpenAsync(db.Database.Connection);
                await ExecuteAsync(db, $"IF USER_ID(N'{reader}') IS NULL CREATE USER [{reader}] WITHOUT LOGIN; ALTER ROLE db_datareader ADD MEMBER [{reader}];");
                try
                {
                    await ExecuteAsync(db, $"EXECUTE AS USER = N'{reader}';");
                    Dictionary<string, long> counts;
                    try
                    {
                        // The test only proves something if this principal really is restricted.
                        Exception denied = null;
                        try
                        {
                            await ExecuteAsync(db, "SELECT TOP (1) 1 FROM sys.dm_db_partition_stats;");
                        }
                        catch (Exception ex)
                        {
                            denied = ex;
                        }

                        Assert.IsNotNull(denied, "A db_datareader member must not be able to read the DMV.");
                        StringAssert.Contains(denied.GetBaseException().Message, "VIEW DATABASE");

                        counts = await SqlHealthDataSource.LoadApproxRowCounts(db);
                    }
                    finally
                    {
                        await ExecuteAsync(db, "REVERT;");
                    }

                    Assert.IsTrue(counts.ContainsKey("users"), "Every table a reader may read is in the catalog view.");
                    Assert.IsTrue(counts.ContainsKey("audit_events"));
                }
                finally
                {
                    await ExecuteAsync(db, $"IF USER_ID(N'{reader}') IS NOT NULL DROP USER [{reader}];");
                }
            }
        }

        /// <summary>
        /// The row counts are keyed by table name, and the figures behind them read <c>[dbo]</c>. A same-named table in
        /// another schema (a reporting copy, an add-on's) used to be added into the dbo table's count.
        /// </summary>
        [TestMethod]
        public async Task RowCounts_IgnoreSameNamedTablesInOtherSchemas()
        {
            const string schema = "s10_rowcount_other";
            using (var db = new AnalyticsEntitiesContext())
            {
                db.Database.Initialize(false);
                await AzureSqlTokenAuth.OpenAsync(db.Database.Connection);
                await ExecuteAsync(db, $"IF OBJECT_ID(N'[{schema}].[users]') IS NOT NULL DROP TABLE [{schema}].[users]; IF SCHEMA_ID(N'{schema}') IS NOT NULL DROP SCHEMA [{schema}];");
                var before = (await SqlHealthDataSource.LoadApproxRowCounts(db))["users"];
                await ExecuteAsync(db, $"EXEC(N'CREATE SCHEMA [{schema}]'); CREATE TABLE [{schema}].[users] (id int NOT NULL); INSERT [{schema}].[users] (id) VALUES (1),(2),(3),(4),(5);");
                try
                {
                    var after = await SqlHealthDataSource.LoadApproxRowCounts(db);

                    Assert.AreEqual(before, after["users"], "Only the [dbo] table is counted.");
                }
                finally
                {
                    await ExecuteAsync(db, $"DROP TABLE [{schema}].[users]; DROP SCHEMA [{schema}];");
                }
            }
        }

        /// <summary>
        /// A figure that cannot be counted keeps its place, without a count: dropped, it reads as an import that is
        /// switched off, and the page shows the audit and web freshness badges only when those figures are there.
        /// </summary>
        [TestMethod]
        public async Task AFigureThatCannotBeCounted_KeepsItsPlaceWithoutACount()
        {
            var users = SystemStatusAPIController.AllCountDefinitions.Single(d => d.Key == "users");
            var broken = new SystemStatusAPIController.DataCountDefinition(
                "auditEvents", "Audit events", "synthetic",
                (db, ct) => Task.FromException<int>(new TimeoutException("synthetic: Execution Timeout Expired")));

            var figures = await SystemStatusAPIController.CountFiguresAsync(new[] { users, broken }, CancellationToken.None);

            CollectionAssert.AreEqual(new[] { "users", "auditEvents" }, figures.Select(f => f.Key).ToArray());
            Assert.IsTrue(figures[0].Count.HasValue);
            Assert.IsNull(figures[1].Count);
            Assert.AreEqual(JTokenType.Null, JObject.FromObject(figures[1])["count"].Type, "The page is sent a null, not a zero.");
            Assert.IsTrue(SystemStatusAPIController.AnyFigureUncounted(figures));

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => SystemStatusAPIController.CountFiguresAsync(new[] { broken }, CancellationToken.None),
                "Not one figure counted means the database is unreachable: an error, not a page of blanks.");
        }

        [TestMethod]
        public async Task AnAnswerWithAFigureMissing_IsReusedOnlyBriefly()
        {
            var calls = 0;
            Func<CancellationToken, Task<List<NamedCountModel>>> count = ct =>
            {
                var call = Interlocked.Increment(ref calls);
                return Task.FromResult(new List<NamedCountModel> { new NamedCountModel("users", "Users", call == 1 ? (long?)null : 3) });
            };

            using (var cache = new MemoryCache("SystemStatusOverviewTests.Degraded"))
            {
                var shared = new SharedComputation<List<NamedCountModel>>(cache, "test::",
                    TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(30), SystemStatusAPIController.AnyFigureUncounted);

                Assert.IsNull((await shared.GetAsync("users", count, CancellationToken.None))[0].Count);
                await Task.Delay(400);
                Assert.AreEqual((long?)3, (await shared.GetAsync("users", count, CancellationToken.None))[0].Count);
                Assert.AreEqual((long?)3, (await shared.GetAsync("users", count, CancellationToken.None))[0].Count);
                Assert.AreEqual(2, calls, "The gap is filled soon after; the complete answer is then reused.");
            }
        }

        private static Task ExecuteAsync(AnalyticsEntitiesContext db, string sql)
            => db.Database.ExecuteSqlCommandAsync(System.Data.Entity.TransactionalBehavior.DoNotEnsureTransaction, sql);

        private sealed class CommandRecorder : IDbCommandInterceptor
        {
            private readonly List<string> _commands = new List<string>();

            internal IReadOnlyList<string> Commands
            {
                get { lock (_commands) return _commands.ToList(); }
            }

            private void Record(DbCommand command)
            {
                lock (_commands) _commands.Add(command.CommandText);
            }

            public void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> interceptionContext) => Record(command);
            public void ScalarExecuting(DbCommand command, DbCommandInterceptionContext<object> interceptionContext) => Record(command);
            public void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> interceptionContext) => Record(command);
            public void ReaderExecuted(DbCommand command, DbCommandInterceptionContext<DbDataReader> interceptionContext) { }
            public void ScalarExecuted(DbCommand command, DbCommandInterceptionContext<object> interceptionContext) { }
            public void NonQueryExecuted(DbCommand command, DbCommandInterceptionContext<int> interceptionContext) { }
        }

        [TestMethod]
        public void DescribeEnabledImports_NullSettings_IsEmptyRatherThanThrowing()
        {
            CollectionAssert.AreEqual(new List<string>(), HealthService.DescribeEnabledImports(null));
        }

        /// <summary>
        /// A cold cache used to mean every request counted for itself - the burst after a recycle, or several admins
        /// opening the landing page, each ran every COUNT(*) in turn.
        /// </summary>
        [TestMethod]
        public async Task ConcurrentColdRequests_ShareOneCount()
        {
            var counts = 0;
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<IReadOnlyList<SystemStatusAPIController.DataCountDefinition>, CancellationToken, Task<List<NamedCountModel>>> count = async (figures, ct) =>
            {
                Interlocked.Increment(ref counts);
                await release.Task;
                return figures.Select(f => new NamedCountModel(f.Key, f.Name, 3_000_000_000L, f.Hint)).ToList();
            };

            using (var cache = new MemoryCache("SystemStatusOverviewTests"))
            {
                var shared = new SharedComputation<List<NamedCountModel>>(cache, "test::", TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30));
                using (var host = new PortalTestHost(
                    new[] { typeof(SystemStatusAPIController) },
                    PortalTestHost.SignedIn(),
                    PortalAccessPolicy.Enforcing,
                    _ => new SystemStatusAPIController(count, shared)))
                {
                    var requests = Enumerable.Range(0, 6).Select(_ => host.Client.GetAsync("api/SystemStatus")).ToArray();
                    for (var waited = 0; Volatile.Read(ref counts) == 0 && waited < 100; waited++) await Task.Delay(50);
                    await Task.Delay(200);
                    release.SetResult(true);

                    foreach (var response in await Task.WhenAll(requests))
                    {
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                        var figure = JObject.Parse(await response.Content.ReadAsStringAsync())["dataCounts"].First;
                        Assert.AreEqual(3_000_000_000L, (long)figure["count"], "A fact table can outgrow an int.");
                    }

                    Assert.AreEqual(1, counts, "Six cold requests must share one count.");
                    Assert.AreEqual(HttpStatusCode.OK, (await host.Client.GetAsync("api/SystemStatus")).StatusCode);
                    Assert.AreEqual(1, counts, "And the next request is answered from the cache.");
                }
            }
        }

        /// <summary>
        /// Whole-table figures come from the partition statistics, read once, and are tied to the right tables. Only
        /// the filtered tracked-Teams figure is a query of its own, on a small table.
        /// </summary>
        [TestMethod]
        public void WholeTableFigures_ReadTheirEntitysMappedTable_NotACountQuery()
        {
            var expected = new Dictionary<string, Type>
            {
                ["users"] = typeof(User),
                ["auditEvents"] = typeof(CommonAuditEvent),
                ["webHits"] = typeof(Hit),
            };

            foreach (var figure in SystemStatusAPIController.AllCountDefinitions)
            {
                if (figure.Key == "teamsTracked")
                {
                    Assert.IsNull(figure.Table);
                    Assert.IsNotNull(figure.ExactCountAsync);
                    continue;
                }

                Assert.IsNotNull(figure.Table, figure.Key + " must come from the partition statistics, not a COUNT(*) scan.");
                Assert.IsNull(figure.ExactCountAsync, figure.Key);
            }

            foreach (var pair in expected)
            {
                var figure = SystemStatusAPIController.AllCountDefinitions.Single(f => f.Key == pair.Key);
                Assert.AreEqual(pair.Value.GetCustomAttribute<TableAttribute>().Name, figure.Table, pair.Key);
            }
        }

        [TestMethod]
        public void DescribeEnabledImports_ReportsOnlyTheSwitchedOnImports()
        {
            var labels = HealthService.DescribeEnabledImports(new ImportTaskSettings { ActivityLog = true, Copilot = true });

            CollectionAssert.AreEqual(new List<string> { "Activity/audit", "Copilot" }, labels);
        }

        [TestMethod]
        public void DescribeEnabledImports_UsesTheSameLabelsAsTheHealthPage()
        {
            // The home page and Health -> Configuration must never disagree about what is switched on, so
            // they share one map. This guards the sharing, not the wording.
            var all = new ImportTaskSettings
            {
                ActivityLog = true,
                Copilot = true,
                WebTraffic = true,
                Calls = true,
            };

            var labels = HealthService.DescribeEnabledImports(all);

            foreach (var label in labels)
            {
                Assert.IsTrue(
                    HealthService.ImportLabelsBySettingProperty.Values.Contains(label),
                    $"'{label}' is not one of the shared import labels");
            }
        }

        /// <summary>
        /// "1,234,567 audit events" reads as a measure of something. Each figure says whether it is a register of what
        /// exists now, every activity record still held, or a window, so the page can say which.
        /// </summary>
        [TestMethod]
        public void EveryFigure_SaysWhatItCounts()
        {
            foreach (var figure in SystemStatusAPIController.AllCountDefinitions)
            {
                CollectionAssert.Contains(DataFigureKinds.All.ToList(), figure.Kind, figure.Key + " must say what kind of figure it is.");
                if (figure.DateColumn != null)
                {
                    Assert.AreEqual(DataFigureKinds.RetainedActivity, figure.Kind, figure.Key + ": only activity has an earliest record.");
                }
                Assert.AreEqual(figure.Kind == DataFigureKinds.Window, figure.WindowDays.HasValue, figure.Key);
            }

            var byKey = SystemStatusAPIController.AllCountDefinitions.ToDictionary(d => d.Key);
            Assert.AreEqual(DataFigureKinds.Inventory, byKey["users"].Kind);
            Assert.AreEqual(DataFigureKinds.Inventory, byKey["sharePointSites"].Kind);
            Assert.AreEqual(DataFigureKinds.RetainedActivity, byKey["auditEvents"].Kind);
            Assert.AreEqual("time_stamp", byKey["auditEvents"].DateColumn);
            Assert.AreEqual("hit_timestamp", byKey["webHits"].DateColumn);
            Assert.IsNull(byKey["dlpMatches"].DateColumn, "The table holds no date of its own.");
            Assert.IsNull(byKey["sharePointSites"].RefreshStampKey, "Sites are added by whichever import sees them, so no one import's completion dates them.");
        }

        [TestMethod]
        public void AWindow_IsCountedByAQuery_NeverReadFromAWholeTablesRowCount()
        {
            var wholeTable = new SystemStatusAPIController.DataCountDefinition("webHits", "Web page hits", "synthetic", "hits");
            Assert.ThrowsException<InvalidOperationException>(() => wholeTable.Window(28), "A table's row count is all of it, whatever the label says.");

            var counted = new SystemStatusAPIController.DataCountDefinition("recentHits", "Recent hits", "synthetic", (db, ct) => Task.FromResult(0)).Window(28);
            Assert.AreEqual(DataFigureKinds.Window, counted.Kind);
            Assert.AreEqual(28, counted.WindowDays);
            Assert.ThrowsException<ArgumentOutOfRangeException>(
                () => new SystemStatusAPIController.DataCountDefinition("noDays", "No days", "synthetic", (db, ct) => Task.FromResult(0)).Window(0));
        }

        /// <summary>
        /// The dates are read only where an index leads on the date column, so a dated figure whose table has no such index
        /// in the schema the migrations build would never show its dates. This catches a dropped or reshaped index.
        /// </summary>
        [TestMethod]
        public async Task EveryDatedFigure_HasAnIndexLeadingOnItsDate_InTheMigratedSchema()
        {
            var wanted = SystemStatusAPIController.AllCountDefinitions
                .Where(d => d.DateColumn != null)
                .Select(d => new SystemStatusAPIController.TableColumn(d.Table, d.DateColumn))
                .Distinct()
                .ToList();
            Assert.IsTrue(wanted.Count >= 5, "The activity figures are dated.");

            List<SystemStatusAPIController.TableColumn> indexed;
            using (var db = new AnalyticsEntitiesContext())
            {
                db.Database.Initialize(false);
                indexed = await db.Database
                    .SqlQuery<SystemStatusAPIController.TableColumn>(
                        SystemStatusAPIController.BuildIndexGuardSql(wanted.Count),
                        SystemStatusAPIController.IndexGuardParameters(wanted))
                    .ToListAsync();
            }

            foreach (var pair in wanted)
            {
                Assert.IsTrue(indexed.Contains(pair), $"No usable index leads on [{pair.TableName}].[{pair.ColumnName}], so that figure would never be dated.");
            }
        }

        /// <summary>
        /// The earliest and newest dates come from the largest tables in the database, on the landing page. They are read
        /// only where an index makes each end one seek: a table without one, or with it partitioned (a minimum can then take
        /// a seek per partition), goes without its dates rather than being scanned. Read as a db_datareader member, which
        /// is all the web app's managed identity may be.
        /// </summary>
        [TestMethod]
        [DoNotParallelize]
        public async Task RetainedDates_AreReadOnlyThroughAnIndexOnTheDate_AsTheWebAppsReader()
        {
            const string reader = "s26_systemstatus_reader";
            const string indexed = "s26_dated_indexed";
            var tables = new[] { indexed, "s26_dated_unindexed", "s26_dated_partitioned" };
            var definitions = tables
                .Select(t => new SystemStatusAPIController.DataCountDefinition(t, t, "synthetic", t).RetainedActivity("happened"))
                .ToList();
            var figures = definitions.Select(d => new NamedCountModel(d.Key, d.Name, 3, d.Hint) { Kind = d.Kind }).ToList();

            using (var db = new AnalyticsEntitiesContext())
            {
                db.Database.Initialize(false);
                await AzureSqlTokenAuth.OpenAsync(db.Database.Connection);
                await DropDatedScratchAsync(db, reader);
                try
                {
                    await ExecuteAsync(db, "CREATE TABLE dbo.s26_dated_indexed (id int NOT NULL PRIMARY KEY, happened datetime NOT NULL); " +
                        "CREATE NONCLUSTERED INDEX IX_s26_dated_indexed_happened ON dbo.s26_dated_indexed (happened);");
                    await ExecuteAsync(db, "CREATE TABLE dbo.s26_dated_unindexed (id int NOT NULL PRIMARY KEY, happened datetime NOT NULL);");
                    await ExecuteAsync(db, "CREATE PARTITION FUNCTION s26_dated_pf (datetime) AS RANGE RIGHT FOR VALUES ('2026-01-01');");
                    await ExecuteAsync(db, "CREATE PARTITION SCHEME s26_dated_ps AS PARTITION s26_dated_pf ALL TO ([PRIMARY]);");
                    await ExecuteAsync(db, "CREATE TABLE dbo.s26_dated_partitioned (id int NOT NULL, happened datetime NOT NULL) ON s26_dated_ps (happened); " +
                        "CREATE CLUSTERED INDEX IX_s26_dated_partitioned_happened ON dbo.s26_dated_partitioned (happened) ON s26_dated_ps (happened);");
                    foreach (var table in tables)
                    {
                        await ExecuteAsync(db, $"INSERT dbo.{table} (id, happened) VALUES (1, '2026-03-15T12:00:00'), (2, '2025-01-31T23:30:00'), (3, '2026-11-30T08:00:00');");
                    }
                    await ExecuteAsync(db, $"CREATE USER [{reader}] WITHOUT LOGIN; ALTER ROLE db_datareader ADD MEMBER [{reader}];");

                    await ExecuteAsync(db, $"EXECUTE AS USER = N'{reader}';");
                    try
                    {
                        await SystemStatusAPIController.AddRetainedDatesAsync(db, definitions, figures, CancellationToken.None, CancellationToken.None);
                    }
                    finally
                    {
                        await ExecuteAsync(db, "REVERT;");
                    }
                }
                finally
                {
                    await DropDatedScratchAsync(db, reader);
                }
            }

            var dated = figures.Single(f => f.Key == indexed);
            Assert.AreEqual(new DateTime(2025, 1, 31), dated.EarliestUtc, "The earliest record's day, not its 23:30.");
            Assert.AreEqual(DateTimeKind.Utc, dated.EarliestUtc.Value.Kind, "Sent as UTC, so the page shows it in the reader's own time zone.");
            Assert.AreEqual(new DateTime(2026, 11, 30), dated.NewestUtc, "The newest record's day, not its 08:00.");
            Assert.AreEqual(DateTimeKind.Utc, dated.NewestUtc.Value.Kind);

            foreach (var undated in figures.Where(f => f.Key != indexed))
            {
                Assert.IsNull(undated.EarliestUtc, undated.Key + ": without a usable index on the date, the table is not read.");
                Assert.IsNull(undated.NewestUtc, undated.Key);
            }
        }

        private static async Task DropDatedScratchAsync(AnalyticsEntitiesContext db, string reader)
        {
            await ExecuteAsync(db,
                "IF OBJECT_ID(N'dbo.s26_dated_indexed') IS NOT NULL DROP TABLE dbo.s26_dated_indexed; " +
                "IF OBJECT_ID(N'dbo.s26_dated_unindexed') IS NOT NULL DROP TABLE dbo.s26_dated_unindexed; " +
                "IF OBJECT_ID(N'dbo.s26_dated_partitioned') IS NOT NULL DROP TABLE dbo.s26_dated_partitioned;");
            await ExecuteAsync(db, "IF EXISTS (SELECT 1 FROM sys.partition_schemes WHERE name = N's26_dated_ps') DROP PARTITION SCHEME s26_dated_ps;");
            await ExecuteAsync(db, "IF EXISTS (SELECT 1 FROM sys.partition_functions WHERE name = N's26_dated_pf') DROP PARTITION FUNCTION s26_dated_pf;");
            await ExecuteAsync(db, $"IF USER_ID(N'{reader}') IS NOT NULL DROP USER [{reader}];");
        }

        /// <summary>
        /// The dates go to every reader, and the page shows only the day. The time of the earliest or newest record is one
        /// act by one person, so it never leaves the API (critique round 1 of #953).
        /// </summary>
        [TestMethod]
        public void RetainedDates_AreSentAsTheirUtcDay_NeverTheTimeOfARecord()
        {
            var day = SystemStatusAPIController.ToUtcDay(new DateTime(2026, 3, 15, 23, 59, 59, 997, DateTimeKind.Unspecified));
            Assert.AreEqual(new DateTime(2026, 3, 15), day);
            Assert.AreEqual(TimeSpan.Zero, day.Value.TimeOfDay);
            Assert.AreEqual(DateTimeKind.Utc, day.Value.Kind);

            Assert.AreEqual(new DateTime(2026, 3, 15), SystemStatusAPIController.ToUtcDay(new DateTime(2026, 3, 15)), "Midnight is already its day.");
            Assert.IsNull(SystemStatusAPIController.ToUtcDay(null), "An empty table has no dates.");
        }

        [TestMethod]
        public void RetainedDates_AreTwoSeeksPerTable_NeverACount()
        {
            var sql = SystemStatusAPIController.BuildRetainedDatesSql(new[]
            {
                new SystemStatusAPIController.TableColumn("audit_events", "time_stamp"),
                new SystemStatusAPIController.TableColumn("hits", "hit_timestamp"),
            });

            StringAssert.Contains(sql, "(SELECT MIN([time_stamp]) FROM [dbo].[audit_events])");
            StringAssert.Contains(sql, "(SELECT MAX([time_stamp]) FROM [dbo].[audit_events])");
            StringAssert.Contains(sql, "(SELECT MIN([hit_timestamp]) FROM [dbo].[hits])");
            StringAssert.Contains(sql, "(SELECT MAX([hit_timestamp]) FROM [dbo].[hits])");
            StringAssert.Contains(sql, " UNION ALL ");
            Assert.IsFalse(sql.Contains("COUNT"), "The counts come from the catalog; the dates add no count.");
            Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(sql, @"MIN\(\[[a-z_]+\]\)\s*,\s*MAX"),
                "Each end is its own subquery, so each is a seek by construction, not left to the optimiser's plan for a combined MIN and MAX.");
        }

        [TestMethod]
        public void RetainedDates_RefuseANameThatIsNotAPlainIdentifier()
        {
            Assert.ThrowsException<InvalidOperationException>(() => SystemStatusAPIController.BuildRetainedDatesSql(
                new[] { new SystemStatusAPIController.TableColumn("hits]; SELECT 1; --", "hit_timestamp") }));
            Assert.ThrowsException<InvalidOperationException>(() => SystemStatusAPIController.BuildRetainedDatesSql(
                new[] { new SystemStatusAPIController.TableColumn("hits", "hit timestamp") }));
        }

        [TestMethod]
        public void RefreshStamps_DateOnlyTheFiguresWhoseImportIsSwitchedOn()
        {
            var all = SystemStatusAPIController.AllCountDefinitions;

            Assert.AreEqual(0, SystemStatusAPIController.RefreshStampsFor(all, null).Count,
                "Unknown settings say nothing about which imports run, so no figure is dated by one.");
            Assert.AreEqual(0, SystemStatusAPIController.RefreshStampsFor(all, NothingEnabled()).Count,
                "An import that is switched off can have left a stamp a year old that still looks current.");

            var users = SystemStatusAPIController.RefreshStampsFor(all, new ImportTaskSettings { GraphUsersMetadata = true });
            CollectionAssert.AreEquivalent(new[] { "users", "licenceTypes" }, users.Keys.ToArray());
            Assert.IsTrue(users.Values.All(k => k == ImportScheduleKeys.GraphUsersMetadata));

            var others = SystemStatusAPIController.RefreshStampsFor(all, new ImportTaskSettings { GraphTeams = true, CopilotInteractionHistory = true });
            CollectionAssert.AreEquivalent(new[] { "teams", "teamsTracked" }, others.Keys.ToArray());
        }

        /// <summary>
        /// The interaction-history import's stamp also advances on a cycle in which every user failed (#956), so it is not
        /// shown as the figure's last refresh, whatever the settings and whatever the stamp says.
        /// </summary>
        [TestMethod]
        public void CopilotAiInteractions_NeverCarriesALastRefresh()
        {
            var everything = new ImportTaskSettings
            {
                GraphUsersMetadata = true,
                GraphTeams = true,
                CopilotInteractionHistory = true,
                Copilot = true,
                ActivityLog = true,
            };
            var definition = SystemStatusAPIController.AllCountDefinitions.Single(d => d.Key == "copilotAiInteractions");
            Assert.IsNull(definition.RefreshStampKey);

            var stampKeyByFigure = SystemStatusAPIController.RefreshStampsFor(SystemStatusAPIController.AllCountDefinitions, everything);
            Assert.IsFalse(stampKeyByFigure.ContainsKey("copilotAiInteractions"));

            var figures = new[] { new NamedCountModel("copilotAiInteractions", "Copilot AI interactions", 3), new NamedCountModel("teams", "Teams", 3) };
            var stamps = new Dictionary<string, ImportStamp>
            {
                [ImportScheduleKeys.CopilotInteractionHistory] = new ImportStamp(StampStates.Recorded, new DateTime(2026, 11, 30, 6, 0, 0)),
                [ImportScheduleKeys.GraphTeams] = new ImportStamp(StampStates.Recorded, new DateTime(2026, 11, 30, 5, 0, 0)),
            };
            SystemStatusAPIController.ApplyRefreshStamps(figures, stampKeyByFigure, stamps);

            Assert.IsNull(figures[0].LastRefreshUtc, "A recorded interaction-history stamp is still not this figure's last refresh.");
            Assert.IsNotNull(figures[1].LastRefreshUtc, "Other figures keep theirs.");
        }

        [TestMethod]
        public void CacheKey_ChangesWhenAFigureGainsItsRefreshDate()
        {
            var applicable = SystemStatusAPIController.AllCountDefinitions.Where(d => d.Key == "users" || d.Key == "auditEvents").ToList();

            var undated = SystemStatusAPIController.DataCountsCacheKey(applicable, new Dictionary<string, string>());
            var dated = SystemStatusAPIController.DataCountsCacheKey(
                applicable, SystemStatusAPIController.RefreshStampsFor(applicable, new ImportTaskSettings { GraphUsersMetadata = true }));

            Assert.AreEqual("users,auditEvents", undated);
            Assert.AreNotEqual(undated, dated, "Switching the users import on must not keep serving figures cached without its date.");
        }

        [TestMethod]
        public void RefreshDate_IsTakenOnlyFromAStampThatWasRecorded()
        {
            var figures = new[] { "users", "licenceTypes", "teams", "s26_synthetic", "auditEvents" }
                .Select(k => new NamedCountModel(k, k, 3))
                .ToList();
            var stampKeyByFigure = new Dictionary<string, string>
            {
                ["users"] = ImportScheduleKeys.GraphUsersMetadata,
                ["licenceTypes"] = ImportScheduleKeys.GraphUsersMetadata,
                ["teams"] = ImportScheduleKeys.GraphTeams,
                ["s26_synthetic"] = "s26_synthetic_stamp",
            };
            var stamps = new Dictionary<string, ImportStamp>
            {
                [ImportScheduleKeys.GraphUsersMetadata] = new ImportStamp(StampStates.Recorded, new DateTime(2026, 11, 30, 6, 15, 0, DateTimeKind.Unspecified)),
                [ImportScheduleKeys.GraphTeams] = new ImportStamp(StampStates.StorageUnavailable, new DateTime(2026, 11, 29)),
                ["s26_synthetic_stamp"] = new ImportStamp(StampStates.Recorded, null),
            };

            SystemStatusAPIController.ApplyRefreshStamps(figures, stampKeyByFigure, stamps);

            Assert.AreEqual(new DateTime(2026, 11, 30, 6, 15, 0), figures[0].LastRefreshUtc);
            Assert.AreEqual(DateTimeKind.Utc, figures[0].LastRefreshUtc.Value.Kind);
            Assert.AreEqual(figures[0].LastRefreshUtc, figures[1].LastRefreshUtc, "Licences are refreshed by the same import as users.");
            Assert.IsNull(figures[2].LastRefreshUtc, "Only a stamp that was read is a date.");
            Assert.IsNull(figures[3].LastRefreshUtc, "A stamp without a completion is not a date.");
            Assert.IsNull(figures[4].LastRefreshUtc, "No single import keeps audit events current.");
        }

        [TestMethod]
        public async Task RefreshDates_AreWaitedForOnlyBriefly_AndNeverFailThePage()
        {
            var never = new TaskCompletionSource<IReadOnlyDictionary<string, ImportStamp>>().Task;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var late = await SystemStatusAPIController.WithinAsync(never, TimeSpan.FromMilliseconds(100), CancellationToken.None);
            watch.Stop();
            Assert.AreEqual(0, late.Count);
            Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(10), "The figures do not wait on the stamps beyond the wait.");

            var failed = Task.FromException<IReadOnlyDictionary<string, ImportStamp>>(new InvalidOperationException("synthetic: storage unreachable"));
            Assert.AreEqual(0, (await SystemStatusAPIController.WithinAsync(failed, TimeSpan.FromSeconds(3), CancellationToken.None)).Count);

            var read = Task.FromResult<IReadOnlyDictionary<string, ImportStamp>>(new Dictionary<string, ImportStamp>
            {
                [ImportScheduleKeys.GraphTeams] = new ImportStamp(StampStates.Recorded, new DateTime(2026, 11, 30)),
            });
            Assert.AreEqual(1, (await SystemStatusAPIController.WithinAsync(read, TimeSpan.FromSeconds(3), CancellationToken.None)).Count);
        }

        /// <summary>
        /// The API reports facts and the page writes the sentences: each figure's kind is a stable key, its record dates are
        /// UTC days and its refresh is an exact UTC time, and whatever does not apply - or could not be read in time - is left
        /// out rather than sent as a wrong value. The stub supplies record dates as production does, already midnight UTC
        /// (<see cref="RetainedDates_AreSentAsTheirUtcDay_NeverTheTimeOfARecord"/> and
        /// <see cref="RetainedDates_AreReadOnlyThroughAnIndexOnTheDate_AsTheWebAppsReader"/> prove the truncation).
        /// </summary>
        [TestMethod]
        public async Task Figures_SendTheirFactsAsKeysAndUtcDates_AndLeaveOutWhatDoesNotApply()
        {
            Func<IReadOnlyList<SystemStatusAPIController.DataCountDefinition>, CancellationToken, Task<List<NamedCountModel>>> count = (figures, ct) =>
                Task.FromResult(new List<NamedCountModel>
                {
                    new NamedCountModel("users", "Users", 200_000, "synthetic")
                    {
                        Kind = DataFigureKinds.Inventory,
                        LastRefreshUtc = new DateTime(2026, 11, 30, 6, 15, 0, DateTimeKind.Utc),
                    },
                    new NamedCountModel("auditEvents", "Audit events", 12_345_678, "synthetic")
                    {
                        Kind = DataFigureKinds.RetainedActivity,
                        EarliestUtc = new DateTime(2025, 1, 31, 0, 0, 0, DateTimeKind.Utc),
                        NewestUtc = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc),
                    },
                });

            using (var cache = new MemoryCache("SystemStatusOverviewTests.Facts"))
            {
                var shared = new SharedComputation<List<NamedCountModel>>(cache, "test::", TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30));
                using (var host = new PortalTestHost(
                    new[] { typeof(SystemStatusAPIController) },
                    PortalTestHost.SignedIn(),
                    PortalAccessPolicy.Enforcing,
                    _ => new SystemStatusAPIController(count, shared)))
                {
                    var response = await host.Client.GetAsync("api/SystemStatus");
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    var json = await response.Content.ReadAsStringAsync();

                    StringAssert.Contains(json, "\"kind\":\"inventory\"");
                    StringAssert.Contains(json, "\"kind\":\"retainedActivity\"");
                    StringAssert.Contains(json, "\"lastRefreshUtc\":\"2026-11-30T06:15:00Z\"");
                    StringAssert.Contains(json, "\"earliestUtc\":\"2025-01-31T00:00:00Z\"");
                    StringAssert.Contains(json, "\"newestUtc\":\"2026-11-30T00:00:00Z\"");

                    var figures = (JArray)JObject.Parse(json)["dataCounts"];
                    var users = (JObject)figures[0];
                    Assert.IsNull(users["earliestUtc"], "An inventory has no earliest record.");
                    Assert.IsNull(users["windowDays"], "Only a window says how many days it covers.");
                    Assert.IsNull(figures[1]["lastRefreshUtc"], "No single import keeps audit events current.");
                }
            }
        }
    }
}
