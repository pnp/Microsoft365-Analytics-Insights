using Common.Entities;
using Common.Entities.CopilotAdoption;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using System.Linq;
using System.Globalization;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Tests.UnitTests
{
    /// <summary>
    /// Runs the Copilot licence-adoption queries against a real, throwaway SQL Server database.
    ///
    /// The pure-logic tests in <see cref="CopilotAdoptionTests"/> cannot catch the failures that
    /// actually break this feature in production: a query that does not parse, a column that does not
    /// exist, a result column that does not map onto its DTO, or an aggregate that quietly counts the
    /// wrong rows. All of those only show up against a real database, and the queries here are
    /// hand-written SQL rather than LINQ, so nothing else would catch them before a customer did.
    ///
    /// Each test builds only the tables its query touches, seeds a handful of rows and drops the
    /// database again, following the same pattern as the migration tests.
    /// </summary>
    [TestClass]
    public class CopilotAdoptionSqlIntegrationTests
    {
        public TestContext TestContext { get; set; }

        internal static async Task<(CopilotAdoptionAnalysis Positive, CopilotAdoptionAnalysis Empty, CopilotAdoptionAnalysis Failed)>
            ReadCandidateForecastFixturesAsync()
        {
            using (var db = ScratchDatabase.Create("CandidateForecast"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateM365UsageTables(db);
                var day = new DateTime(2025, 1, 6, 0, 0, 0, DateTimeKind.Utc);
                db.Execute(@"INSERT dbo.license_types (id,name,sku_id) VALUES (1,N'Contoso baseline',N'CONTOSO');
                    INSERT dbo.users (id,user_name,account_enabled) VALUES (1,'candidate@contoso.com',1);
                    INSERT dbo.outlook_user_activity_log (id,[date],user_id,last_activity_date,email_send_count,email_read_count)
                    VALUES (1,'20250106',1,'20250106',80,100);");
                for (int i = 0; i < 3; i++) SeedCopilotInteractionAt(db, 1, day.AddDays(i), "Copilot Chat");
                var store = new Common.Entities.State.UsageReportCoverageStore(new Common.Entities.State.InMemoryKeyValueStore(), true);
                foreach (var source in Common.Entities.State.UsageReportCoverageStore.Sources)
                {
                    db.Execute($"CREATE INDEX IX_date ON dbo.[{source}_user_activity_log] ([date]);");
                    for (int i = 0; i < 3; i++)
                        await store.CompleteDayAsync(source, day.AddDays(i), true, true, source != "outlook" || i != 0,
                            day.AddDays(10), 3);
                }

                var options = CopilotAdoptionOptions.Default;
                options.UsesExplicitDates = true;
                options.FromUtc = day;
                options.ToUtc = day.AddDays(2);
                options.ToExclusiveUtc = day.AddDays(3);
                var service = new CopilotAdoptionService(options, new AgentInventoryContextFactory(db.ConnectionString),
                    usageReportCoverage: store);
                var positive = await service.AnalyseAsync();
                db.Execute("UPDATE dbo.users SET account_enabled = 0 WHERE id = 1;");
                var empty = await service.AnalyseAsync();
                // The candidate projection needs this column. The independent stored-day and audit reads do not.
                db.Execute("EXEC sp_rename 'dbo.outlook_user_activity_log.email_read_count', 'unavailable_read_count', 'COLUMN';");
                var failed = await service.AnalyseAsync();
                return (positive, empty, failed);
            }
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task CurrentSeatTenure_RollingServiceUsesHistoryOrConservativeUnknown(bool historyAvailable)
        {
            using (var db = ScratchDatabase.Create("CopilotRollingTenure"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                db.Execute(@"INSERT dbo.license_types (id,name,sku_id)
                      VALUES (1,N'Contoso Copilot',N'Microsoft_365_Copilot');
                    INSERT dbo.users (id,user_name,account_enabled,created_utc)
                      VALUES (1,'recent@contoso.com',1,DATEADD(day,-1000,GETUTCDATE())),
                             (2,'mature@contoso.com',1,DATEADD(day,-1000,GETUTCDATE()));
                    INSERT dbo.user_license_type_lookups (id,user_id,license_type_id) VALUES (1,1,1),(2,2,1);");
                if (historyAvailable)
                {
                    db.Execute(Common.Entities.Migrations.LicenceHistory.Up_Sql);
                    db.Execute(@"INSERT dbo.user_license_history (user_id,license_type_id,valid_from_utc,from_source)
                        VALUES (1,1,DATEADD(day,-5,GETUTCDATE()),1),(2,1,DATEADD(day,-120,GETUTCDATE()),0);");
                }
                var analysis = await new CopilotAdoptionService(CopilotAdoptionOptions.Default,
                    new AgentInventoryContextFactory(db.ConnectionString)).AnalyseAsync();
                Assert.AreEqual(2, analysis.Summary.LicensedUsers);
                Assert.AreEqual(2, analysis.LicensedUsers.Count, string.Join(" | ", analysis.Summary.Warnings));
                Assert.AreEqual("review", analysis.LicensedUsers.Single(r => r.UserId == 1).ReclaimEligibility);
                Assert.AreEqual(historyAvailable ? "probable" : "review",
                    analysis.LicensedUsers.Single(r => r.UserId == 2).ReclaimEligibility);
                Assert.AreEqual(historyAvailable ? 1 : 0, analysis.Summary.ReclaimableSeats);
                if (!historyAvailable)
                {
                    Assert.IsTrue(analysis.LicensedUsers.All(r => r.TenureBasis == "unknown"));
                    Assert.IsTrue(analysis.Summary.Warnings.Any(w => w.Contains("current Copilot seat tenure")));
                }
            }
        }

        [TestMethod]
        public void CurrentSeatTenure_UsesOnlyOpenCurrentConfiguredHoldingsWithoutDuplicatingPeople()
        {
            using (var db = ScratchDatabase.Create("CopilotSeatTenure"))
            {
                CreateUserTables(db);
                db.Execute(Common.Entities.Migrations.LicenceHistory.Up_Sql);
                db.Execute(@"INSERT dbo.user_license_type_lookups (id,user_id,license_type_id)
                    VALUES (1,1,1),(2,1,2),(3,2,1),(4,3,1),(5,4,1),(6,5,1),(7,6,1);
                    INSERT dbo.user_license_history (user_id,license_type_id,valid_from_utc,valid_to_utc,from_source)
                    VALUES (1,1,'2026-10-31',NULL,1),(1,2,'2026-08-01',NULL,0),
                           (2,1,'2026-01-01','2026-10-01',1),(2,1,'2026-10-31',NULL,1),
                           (3,1,'2026-10-31',NULL,0),
                           (4,2,'2026-01-01',NULL,1),
                           (5,1,'2026-12-01',NULL,1),
                           (6,1,'2026-01-01',NULL,99);");
                var now = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
                var rows = Query<LicensedUserUsageRow>(db, CopilotAdoptionSql.CurrentSeatTenureSql(new[] { 1, 2 }),
                    new SqlParameter("@asOf", now));
                CollectionAssert.AreEquivalent(new[] { 1, 2, 3 }, rows.Select(r => r.UserId).ToArray());
                Assert.AreEqual(new DateTime(2026, 8, 1), rows.Single(r => r.UserId == 1).SeatObservedFromUtc);
                Assert.AreEqual((byte)0, rows.Single(r => r.UserId == 1).SeatObservationSource);
                Assert.AreEqual(new DateTime(2026, 10, 31), rows.Single(r => r.UserId == 2).SeatObservedFromUtc,
                    "A closed holding cannot mature a reassigned seat.");
                Assert.AreEqual(new DateTime(2026, 10, 31), rows.Single(r => r.UserId == 3).SeatObservedFromUtc,
                    "Never backdate an initial observation to account creation or the report start.");
                foreach (var row in rows)
                {
                    row.AccountEnabled = true;
                    row.AccountCreatedUtc = now.AddDays(-1000);
                    var scored = CopilotAdoptionScoring.Score(row, now.AddDays(-27), now, true);
                    Assert.AreEqual(row.UserId == 1 ? "probable" : "review", scored.ReclaimEligibility);
                }
                var oneSku = Query<LicensedUserUsageRow>(db, CopilotAdoptionSql.CurrentSeatTenureSql(new[] { 1 }),
                    new SqlParameter("@asOf", now));
                Assert.AreEqual(new DateTime(2026, 10, 31), oneSku.Single(r => r.UserId == 1).SeatObservedFromUtc,
                    "Removing a SKU from the configured entitlement set cannot leave its old tenure behind.");
            }
        }

        [TestMethod]
        [TestCategory("Performance")]
        public void CurrentSeatTenure_200kUsers_UsesBatchedIndexedReads()
        {
            using (var db = ScratchDatabase.Create("CopilotSeatTenureScale"))
            {
                CreateUserTables(db);
                db.Execute(Common.Entities.Migrations.LicenceHistory.Up_Sql);
                db.Execute(@"WITH n AS (
                    SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS id
                    FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                    SELECT CAST(id AS int) AS id INTO #people FROM n;
                    INSERT dbo.user_license_type_lookups (id,user_id,license_type_id)
                      SELECT id,id,1 FROM #people UNION ALL SELECT id+200000,id,2 FROM #people WHERE id<=1000;
                    INSERT dbo.user_license_history (user_id,license_type_id,valid_from_utc,valid_to_utc,from_source)
                      SELECT id,1,DATEADD(day,-400-samples.n,'2026-11-01'),DATEADD(day,-399-samples.n,'2026-11-01'),1
                      FROM #people CROSS JOIN (VALUES(0),(10),(20),(30),(40)) samples(n);
                    INSERT dbo.user_license_history (user_id,license_type_id,valid_from_utc,from_source)
                      SELECT id,1,'2026-08-01',0 FROM #people
                      UNION ALL SELECT id,2,'2026-10-31',1 FROM #people WHERE id<=1000;
                    DROP TABLE #people;
                    UPDATE STATISTICS dbo.user_license_history WITH FULLSCAN;
                    UPDATE STATISTICS dbo.user_license_type_lookups WITH FULLSCAN;");

                foreach (var ids in new[] { new[] { 2 }, new[] { 1, 2 } })
                {
                    var readings = new System.Collections.Generic.List<long>();
                    var elapsed = new System.Collections.Generic.List<double>();
                    var operators = new System.Collections.Generic.HashSet<string>();
                    for (var run = 0; run < 4; run++)
                    {
                        var messages = new System.Text.StringBuilder();
                        using (var connection = new SqlConnection(db.ConnectionString))
                        {
                            connection.InfoMessage += (sender, e) => messages.AppendLine(e.Message);
                            connection.Open();
                            using (var command = new SqlCommand("SET STATISTICS IO ON; SET STATISTICS XML ON;\r\n"
                                + CopilotAdoptionSql.CurrentSeatTenureSql(ids).TrimEnd(';') + " OPTION (RECOMPILE);", connection))
                            {
                                command.CommandTimeout = 90;
                                command.Parameters.AddWithValue("@asOf", new DateTime(2026, 11, 1, 12, 0, 0));
                                var watch = System.Diagnostics.Stopwatch.StartNew();
                                using (var reader = command.ExecuteReader())
                                {
                                    var count = 0;
                                    while (reader.Read()) count++;
                                    Assert.AreEqual(ids.Length == 1 ? 1000 : 200000, count);
                                    if (reader.NextResult() && reader.Read())
                                    {
                                        var plan = System.Xml.Linq.XDocument.Parse(reader.GetString(0));
                                        foreach (var op in plan.Descendants().Attributes("PhysicalOp"))
                                            operators.Add(op.Value);
                                    }
                                }
                                watch.Stop();
                                if (run > 0) elapsed.Add(watch.Elapsed.TotalMilliseconds);
                            }
                        }
                        if (run > 0)
                            readings.Add(System.Text.RegularExpressions.Regex.Matches(messages.ToString(), @"logical reads (\d+)")
                                .Cast<System.Text.RegularExpressions.Match>().Sum(m => long.Parse(m.Groups[1].Value)));
                    }
                    Assert.IsTrue(readings.All(r => r > 0), "Capture actual SQL IO, not an in-memory timing.");
                    Assert.IsTrue(operators.Any(op => op.Contains("Index")), "Use the shipped indexes, not a per-person query.");
                    TestContext.WriteLine("CurrentSeatTenure, {0} users: median {1} logical reads, {2:F1} ms including materialisation; {3}",
                        ids.Length == 1 ? 1000 : 200000, readings.OrderBy(x => x).ElementAt(1),
                        elapsed.OrderBy(x => x).ElementAt(1), string.Join(", ", operators.OrderBy(x => x)));
                }
            }
        }

        /// <summary>
        /// A bare EF context used purely to execute raw SQL, so the tests exercise the exact
        /// materialisation path the service uses (<c>Database.SqlQuery&lt;T&gt;</c>) rather than a
        /// hand-rolled reader that could mask a column/property mismatch.
        /// </summary>
        private sealed class RawSqlContext : DbContext
        {
            static RawSqlContext()
            {
                // Nothing here owns a model, and the scratch database is built by the test itself.
                Database.SetInitializer<RawSqlContext>(null);
            }

            public RawSqlContext(string connectionString) : base(connectionString)
            {
            }
        }


        [DataTestMethod]
        [DataRow(28, 90)]
        [DataRow(28, 119)]
        [DataRow(28, 120)]
        [DataRow(90, 120)]
        [DataRow(180, 120)]
        public void AgentRetirementBoundary_RemainsVisibleWithoutChangingDefaultOrWiderHistory(int windowDays, int retirementDays)
        {
            var settings = new CopilotAdoptionScoreSettings { AgentRetireInactiveDays = retirementDays };
            var options = CopilotAdoptionOptions.Default;
            settings.ApplyTo(options);
            options.WindowDays = windowDays;
            var now = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
            using (var db = ScratchDatabase.Create("CopilotRetireBoundary"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                db.Execute(
                    @"INSERT INTO dbo.users (id, user_name) VALUES (1, N'person@contoso.com');
                      INSERT INTO dbo.copilot_agents (id, name, agent_id)
                          VALUES (1, N'Contoso boundary agent', N'contoso.boundary'),
                                 (2, N'Contoso younger agent', N'contoso.younger'),
                                 (3, N'Contoso older agent', N'contoso.older'),
                                 (4, N'Contoso history-edge agent', N'contoso.history-edge');");
                SeedCopilotInteractionAt(db, 1, now.Date.AddDays(-retirementDays).AddHours(9), "Office", agentId: 1);
                SeedCopilotInteractionAt(db, 1, now.Date.AddDays(1 - retirementDays).AddHours(9), "Office", agentId: 2);
                SeedCopilotInteractionAt(db, 1, now.Date.AddDays(-150).AddHours(9), "Office", agentId: 3);
                SeedCopilotInteractionAt(db, 1, now.Date.AddDays(-120).AddHours(9), "Office", agentId: 4);
                var historyStart = CopilotAdoptionScoring.WindowStartUtc(now,
                    CopilotAdoptionScoring.AgentHistoryWindowDays(options));
                var rows = Query<AgentUsageQueryRow>(db, CopilotAdoptionSql.AgentUsageSql(new[] { 1 }),
                    new SqlParameter("@from", CopilotAdoptionScoring.WindowStartUtc(now, options.WindowDays)),
                    new SqlParameter("@toExclusive", now),
                    new SqlParameter("@historyFrom", historyStart),
                    new SqlParameter("@maxRows", options.MaxAgents));

                var expectedIds = windowDays == 180 ? new[] { 1, 2, 3, 4 }
                    : retirementDays == 120 ? new[] { 1, 2, 4 } : new[] { 1, 2 };
                CollectionAssert.AreEquivalent(expectedIds, rows.Select(r => r.AgentId).ToArray());
                Assert.AreEqual(AgentHealth.Retire,
                    CopilotAdoptionScoring.ScoreAgent(rows.Single(r => r.AgentId == 1), now, options).Health);
                Assert.AreEqual(AgentHealth.Review,
                    CopilotAdoptionScoring.ScoreAgent(rows.Single(r => r.AgentId == 2), now, options).Health);
            }
        }

        [DataTestMethod]
        [DataRow(false, 28, true)]
        [DataRow(true, 28, true)]
        [DataRow(false, 90, true)]
        [DataRow(false, 28, false)]
        [DataRow(false, 180, true)]
        public async Task AgentInventory_QuietReportingPeriodStillReviewsRetainedHistory(bool explicitDates, int windowDays, bool hasHistory)
        {
            using (var db = ScratchDatabase.Create("CopilotQuietAgentHistory"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Contoso baseline licence', N'CONTOSO_BASELINE');
                      INSERT INTO dbo.users (id, user_name) VALUES (1, N'person@contoso.com');
                      INSERT INTO dbo.copilot_agents (id, name, agent_id)
                          VALUES (1, N'Contoso quiet agent', N'contoso.quiet');");
                var now = DateTime.UtcNow;
                if (hasHistory)
                    SeedCopilotInteractionAt(db, 1, now.Date.AddDays(-100).AddHours(9), "Office", agentId: 1);
                var options = CopilotAdoptionOptions.Default;
                options.WindowDays = windowDays;
                if (explicitDates)
                {
                    options.UsesExplicitDates = true;
                    options.FromUtc = now.Date.AddDays(1 - windowDays);
                    options.ToUtc = now.Date;
                    options.ToExclusiveUtc = now.Date.AddDays(1);
                }
                var analysis = await new CopilotAdoptionService(options, new AgentInventoryContextFactory(db.ConnectionString))
                    .AnalyseAsync();

                Assert.AreEqual(hasHistory && windowDays == 180, analysis.Summary.DataSources.AuditAvailable);
                Assert.AreEqual(hasHistory ? 1 : 0, analysis.Agents.Count,
                    "A quiet reporting period must not hide agents retained inside the independent inventory history. "
                    + string.Join(" | ", analysis.Summary.Warnings));
                if (hasHistory) Assert.AreEqual(AgentHealth.Retire, analysis.Agents.Single().Health);
            }
        }

        private sealed class AgentInventoryContextFactory : IAnalyticsDbContextFactory
        {
            private readonly string _connectionString;
            public AgentInventoryContextFactory(string connectionString) { _connectionString = connectionString; }
            public AnalyticsEntitiesContext Create() => new AgentInventoryQueryContext(_connectionString);
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task AgentIntensity_UsesUncappedAttributablePeopleIncludingGuests(bool historical, bool capped)
        {
            using (var db = ScratchDatabase.Create("CopilotAgentIntensity"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                db.Execute(@"INSERT dbo.license_types (id,name,sku_id)
                        VALUES (1,N'Contoso Copilot',N'Microsoft_365_Copilot');
                    INSERT dbo.users (id,user_name,account_enabled) VALUES
                        (1,'member@contoso.com',1),(2,'chat@contoso.com',1),
                        (3,'visitor_contoso.com#EXT#@contoso.onmicrosoft.com',1),
                        (4,'unused@contoso.com',1),(5,'echo@contoso.com',1),(6,'maker@contoso.com',1),
                        (7,'another.member@contoso.com',1);
                    INSERT dbo.user_license_type_lookups (id,user_id,license_type_id) VALUES (1,1,1),(2,4,1),(3,7,1);
                    INSERT dbo.copilot_agents (id,name,agent_id,is_custom_agent) VALUES
                        (1,N'Contoso helper',N'contoso.helper',1),
                        (2,N'Contoso assistant',N'contoso.assistant',1),
                        (3,N'Contoso unattributed agent',N'contoso.unattributed',1),
                        (4,N'Contoso test agent',N'contoso.test',1);");
                var today = DateTime.UtcNow.Date;
                var day = today.AddDays(historical ? -75 : -3);
                var counted = SeedCopilotInteractionAtReturningId(db, 1, day, "Office", agentId: 1);
                SeedCopilotInteractionAt(db, 1, day.AddHours(1), "Office", agentId: 2);
                SeedCopilotInteractionAt(db, 2, day.AddHours(2), "Office", agentId: 2);
                SeedCopilotInteractionAt(db, 3, day.AddHours(3), "Office", agentId: 1);
                SeedCopilotInteractionAt(db, 7, day.AddHours(3), "Office", agentId: 1);
                var unattributed = SeedCopilotInteractionAtReturningId(db, 2, day.AddHours(4), "Office", agentId: 3);
                db.Execute($"UPDATE dbo.copilot_chats SET user_id = NULL WHERE event_id = '{unattributed}';");
                var echo = SeedCopilotInteractionAtReturningId(db, 5, day.AddSeconds(5), "m365copilot", agentId: 1);
                db.Execute($@"INSERT dbo.copilot_chat_duplicates (event_id,time_stamp,counted_event_id,reason)
                    SELECT event_id,time_stamp,'{counted}',1 FROM dbo.copilot_chats WHERE event_id = '{echo}';");
                SeedCopilotInteractionAt(db, 6, day.AddHours(5), "Copilot Studio", agentId: 4);
                SeedCopilotInteractionAt(db, 4, day.AddDays(-40), "Office", agentId: 1);
                // Plain Copilot activity is not agent use. Today's inventory must not replace a past period either.
                SeedCopilotInteractionAt(db, 4, day.AddHours(6), "Office");
                if (historical) SeedCopilotInteractionAt(db, 4, today.AddDays(-1), "Office", agentId: 4);
                var options = CopilotAdoptionOptions.Default;
                options.MaxAgents = capped ? 1 : 100;
                options.MaxLicensedUsersScored = capped ? 1 : 100;
                options.MaxUnlicensedUsersScored = capped ? 1 : 100;
                options.MaxAgentUsersScored = capped ? 1 : 100;
                if (historical)
                {
                    options.UsesExplicitDates = true;
                    options.FromUtc = today.AddDays(-90);
                    options.ToUtc = today.AddDays(-63);
                    options.ToExclusiveUtc = today.AddDays(-62);
                }

                var analysis = await new CopilotAdoptionService(options, new AgentInventoryContextFactory(db.ConnectionString))
                    .AnalyseAsync();
                var estate = analysis.Summary.Agents;

                Assert.AreEqual(4, estate.AgentUsers, "Includes the guest, once per person, independently of ranking caps.");
                Assert.AreEqual(2, estate.LicensedAgentUsers, "The active seat holder beyond the scoring cap still counts.");
                Assert.AreEqual(5L, estate.AgentInteractions, "Only the counted, non-test turns of those same people.");
                Assert.AreEqual(1.3, estate.InteractionsPerAgentUser.Value, 0.001);
                Assert.AreEqual(3, estate.ActiveAgents, "Unattributed use remains evidence of an active inventory agent.");
                Assert.IsFalse(analysis.UnlicensedUsers.Any(u => u.UserId == 3), "Seat-decision guest exclusions stay intact.");
                if (capped)
                {
                    Assert.AreEqual(1, analysis.Agents.Count);
                    Assert.AreEqual(1, analysis.AgentUsers.Count);
                    Assert.IsTrue(analysis.AgentUsersCapped);
                }
                else if (!historical)
                {
                    Assert.AreEqual(6L, analysis.Agents.Sum(a => a.WindowInteractions),
                        "The inventory retains unattributed activity, even though per-person intensity cannot use it.");
                }
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void AgentIntensity_EmptyAndUnattributedOnlyHaveZeroPeople_NotAZeroPerPersonRatio(bool unattributed)
        {
            using (var db = ScratchDatabase.Create("CopilotAgentZero"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                db.Execute(@"INSERT dbo.users (id,user_name) VALUES (1,'person@contoso.com');
                    INSERT dbo.copilot_agents (id,name,agent_id) VALUES (1,N'Contoso helper',N'contoso.helper');");
                var from = new DateTime(2026, 1, 1);
                var toExclusive = from.AddDays(3);
                SeedCopilotInteractionAt(db, 1, from.AddSeconds(-1), "Office", agentId: 1);
                SeedCopilotInteractionAt(db, 1, toExclusive, "Office", agentId: 1);
                SeedCopilotInteractionAt(db, 1, from, "Office");
                if (unattributed)
                    db.Execute(@"INSERT dbo.copilot_chats (event_id,user_id,agent_id,time_stamp)
                        VALUES (NEWID(),NULL,1,'20260102');");

                var period = Query<AgentPeriodUsage>(db, CopilotAdoptionSql.AgentPeriodUsageSql(new int[0]),
                    new SqlParameter("@from", from), new SqlParameter("@toExclusive", toExclusive)).Single();
                var analysis = new CopilotAdoptionAnalysis { AgentPeriodUsage = period };
                new CopilotAdoptionService().FinaliseSummary(analysis);

                Assert.AreEqual(unattributed ? 1 : 0, analysis.Summary.Agents.ActiveAgents);
                Assert.AreEqual(0, analysis.Summary.Agents.AgentUsers);
                Assert.AreEqual(0, analysis.Summary.Agents.LicensedAgentUsers);
                Assert.AreEqual(0L, analysis.Summary.Agents.AgentInteractions);
                Assert.IsNull(analysis.Summary.Agents.InteractionsPerAgentUser);
            }
        }

        [TestMethod]
        public void AgentIntensity_HistoricalLicensedShareUsesPeriodHoldings_WithoutDuplicatingPeople()
        {
            using (var db = ScratchDatabase.Create("CopilotAgentPeriodSeats"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateLicenceHistoryTables(db);
                db.Execute(@"INSERT dbo.users (id,user_name) VALUES (1,'person1@contoso.com'),(2,'person2@contoso.com');
                    INSERT dbo.copilot_agents (id,name,agent_id) VALUES (1,N'Contoso helper',N'contoso.helper');
                    INSERT dbo.user_license_type_lookups (id,user_id,license_type_id) VALUES (1,1,1),(2,2,1);
                    INSERT dbo.user_license_history (user_id,license_type_id,valid_from_utc,valid_to_utc,from_source)
                    VALUES (1,1,'20260101','20260201',1),(1,2,'20260101','20260201',1),
                           (2,1,'20260301',NULL,1);");
                var from = new DateTime(2026, 1, 1);
                SeedCopilotInteractionAt(db, 1, from, "Office", agentId: 1);
                SeedCopilotInteractionAt(db, 2, from, "Office", agentId: 1);

                foreach (var historicalSeats in new[] { false, true })
                {
                    var period = Query<AgentPeriodUsage>(db,
                        CopilotAdoptionSql.AgentPeriodUsageSql(new[] { 1, 2 }, historicalSeats),
                        new SqlParameter("@from", from), new SqlParameter("@toExclusive", from.AddDays(28)),
                        new SqlParameter("@historyStart", from)).Single();
                    Assert.AreEqual(2, period.AgentUsers);
                    Assert.AreEqual(2L, period.Interactions);
                    Assert.AreEqual(historicalSeats ? 1 : 2, period.LicensedAgentUsers);
                }
            }
        }

        [TestMethod]
        [TestCategory("Performance")]
        public void AgentIntensity_200kPeople_ReturnsOneAggregateForNarrowAndWideWindows()
        {
            using (var db = ScratchDatabase.Create("CopilotAgentIntensityScale"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                db.Execute(@"WITH n AS (
                    SELECT TOP (200000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS id
                    FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                    SELECT id INTO #people FROM n;
                    INSERT dbo.users (id,user_name) SELECT id,CONCAT('person',id,'@contoso.com') FROM #people;
                    INSERT dbo.copilot_agents (id,name,agent_id) VALUES
                        (1,N'Contoso helper',N'contoso.helper'),(2,N'Contoso assistant',N'contoso.assistant');
                    INSERT dbo.user_license_type_lookups (id,user_id,license_type_id)
                        SELECT id,id,1 FROM #people WHERE id%2=0;
                    INSERT dbo.copilot_chats (event_id,user_id,agent_id,time_stamp)
                        SELECT NEWID(),id,1,DATEADD(day,-(id%90),'20260101') FROM #people
                        UNION ALL SELECT NEWID(),id,2,DATEADD(day,-(id%90),'20260101') FROM #people;
                    DROP TABLE #people;
                    UPDATE STATISTICS dbo.copilot_chats WITH FULLSCAN;");
                foreach (var days in new[] { 28, 90 })
                {
                    var elapsed = new List<double>();
                    var reads = new List<long>();
                    var operators = new HashSet<string>();
                    for (var run = 0; run < 4; run++)
                    {
                        var messages = new System.Text.StringBuilder();
                        using (var connection = new SqlConnection(db.ConnectionString))
                        {
                            connection.InfoMessage += (_, e) => messages.AppendLine(e.Message);
                            connection.Open();
                            using (var command = new SqlCommand("SET STATISTICS IO ON; SET STATISTICS XML ON;\r\n"
                                + CopilotAdoptionSql.AgentPeriodUsageSql(new[] { 1 }), connection))
                            {
                                command.CommandTimeout = 90;
                                command.Parameters.AddWithValue("@from", new DateTime(2026, 1, 2).AddDays(-days));
                                command.Parameters.AddWithValue("@toExclusive", new DateTime(2026, 1, 2));
                                var watch = System.Diagnostics.Stopwatch.StartNew();
                                var rows = 0;
                                using (var reader = command.ExecuteReader())
                                {
                                    do
                                    {
                                        while (reader.Read())
                                        {
                                            if (reader.GetName(0) == "ActiveAgents")
                                            {
                                                rows++;
                                                var expected = Enumerable.Range(1, 200000).Count(id => id % 90 < days);
                                                Assert.AreEqual(expected, reader.GetInt32(reader.GetOrdinal("AgentUsers")));
                                                Assert.AreEqual(2L * expected, reader.GetInt64(reader.GetOrdinal("Interactions")));
                                            }
                                            else if (reader.FieldCount == 1 && reader.GetValue(0) is string xml
                                                && xml.Contains("ShowPlanXML"))
                                            {
                                                var plan = XDocument.Parse(xml);
                                                foreach (var op in plan.Descendants().Attributes("PhysicalOp"))
                                                    operators.Add(op.Value);
                                            }
                                        }
                                    } while (reader.NextResult());
                                }
                                watch.Stop();
                                Assert.AreEqual(1, rows, "Only the aggregate, never 200k people, reaches the client.");
                                if (run > 0) elapsed.Add(watch.Elapsed.TotalMilliseconds);
                            }
                        }
                        if (run > 0)
                            reads.Add(System.Text.RegularExpressions.Regex.Matches(messages.ToString(), @"logical reads (\d+)")
                                .Cast<System.Text.RegularExpressions.Match>().Sum(m => long.Parse(m.Groups[1].Value)));
                    }
                    TestContext.WriteLine("Synthetic 200k people, 400k turns, {0} days: median {1:F0} ms, {2} logical reads; {3}",
                        days, elapsed.OrderBy(n => n).ElementAt(1), reads.OrderBy(n => n).ElementAt(1),
                        string.Join(", ", operators.OrderBy(n => n)));
                }
            }
        }

        [TestMethod]
        public async Task AgentInventory_FailedHistoryProbeMarksItsFiguresIncomplete()
        {
            using (var db = ScratchDatabase.Create("CopilotAgentProbeFailure"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                db.Execute(@"INSERT INTO dbo.license_types (id, name, sku_id)
                    VALUES (1, N'Contoso baseline licence', N'CONTOSO_BASELINE');");
                var options = new CopilotAdoptionOptions { WindowDays = 28 };
                var interceptor = new AgentHistoryProbeFailureInterceptor(
                    new SqlConnectionStringBuilder(db.ConnectionString).InitialCatalog,
                    CopilotAdoptionScoring.AgentHistoryWindowDays(options));
                System.Data.Entity.Infrastructure.Interception.DbInterception.Add(interceptor);
                CopilotAdoptionAnalysis analysis;
                try
                {
                    analysis = await new CopilotAdoptionService(options, new AgentInventoryContextFactory(db.ConnectionString))
                        .AnalyseAsync();
                }
                finally
                {
                    System.Data.Entity.Infrastructure.Interception.DbInterception.Remove(interceptor);
                }

                Assert.AreEqual(1, interceptor.Failures,
                    "Only the bounded history fallback, not the reporting-window or lifetime growth probe, must fail.");
                CollectionAssert.Contains(analysis.Summary.IncompleteReasons, "Copilot audit data");
            }
        }

        private sealed class AgentHistoryProbeFailureInterceptor : System.Data.Entity.Infrastructure.Interception.DbCommandInterceptor
        {
            private readonly string _database;
            private readonly int _historyDays;
            public AgentHistoryProbeFailureInterceptor(string database, int historyDays)
            {
                _database = database;
                _historyDays = historyDays;
            }
            public int Failures { get; private set; }

            public override void ReaderExecuting(System.Data.Common.DbCommand command,
                System.Data.Entity.Infrastructure.Interception.DbCommandInterceptionContext<System.Data.Common.DbDataReader> interceptionContext)
            {
                if (command.Connection.Database == _database
                    && command.CommandText.Trim() == CopilotAdoptionSql.HasCopilotAuditDataSql.Trim()
                    && command.Parameters.Contains("@from")
                    && command.Parameters.Contains("@toExclusive")
                    && command.Parameters["@from"].Value is DateTime from
                    && command.Parameters["@toExclusive"].Value is DateTime toExclusive
                    && from == CopilotAdoptionScoring.WindowStartUtc(toExclusive, _historyDays))
                {
                    Failures++;
                    interceptionContext.Exception = new InvalidOperationException("Synthetic history-probe failure.");
                }
            }
        }

        private sealed class AgentInventoryQueryContext : AnalyticsEntitiesContext
        {
            static AgentInventoryQueryContext() { Database.SetInitializer<AgentInventoryQueryContext>(null); }
            public AgentInventoryQueryContext(string connectionString) : base(new SqlConnection(connectionString)) { }
        }

        #region Licensed users

        [TestMethod]
        public void SeatAssignmentsFromHistory_BackdatesInitialSeedRowsAndProratesObservedHoldings()
        {
            using (var db = ScratchDatabase.Create("CopilotSeatHist"))
            {
                CreateUserTables(db);
                CreateLicenceHistoryTables(db);
                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name)
                          VALUES (1, N'seeded@contoso.com'),
                                 (2, N'observed@contoso.com'),
                                 (3, N'closed-before@contoso.com'),
                                 (4, N'late-seed@contoso.com');
                      INSERT INTO dbo.license_refresh_runs (completed_utc)
                          VALUES ('2026-04-01T00:00:00');
                      INSERT INTO dbo.user_license_history (user_id, license_type_id, valid_from_utc, valid_to_utc, from_source)
                          VALUES (1, 1, '2026-04-01T00:00:00', NULL, 0),
                                 (2, 1, '2026-03-20T00:00:00', '2026-03-25T00:00:00', 1),
                                 (3, 1, '2026-04-01T00:00:00', '2026-04-05T00:00:00', 0),
                                 (4, 1, '2026-04-10T00:00:00', NULL, 0);");

                var sql = CopilotAdoptionSql.SeatAssignmentsFromHistorySql(new[] { 1 });
                var before = Query<CopilotAdoptionService.SeatAssignmentRow>(db, sql,
                    new SqlParameter("@from", new DateTime(2026, 3, 1)),
                    new SqlParameter("@toExclusive", new DateTime(2026, 3, 31)),
                    new SqlParameter("@historyStart", new DateTime(2026, 4, 1)));

                Assert.AreEqual(3, before.Count);
                Assert.AreEqual(30d, before.Single(r => r.UserId == 1).SeatHeldDays.Value, 0.001,
                    "The initial history seed means this user held the seat at history start, so a pre-history range uses the range start.");
                Assert.AreEqual(5d, before.Single(r => r.UserId == 2).SeatHeldDays.Value, 0.001,
                    "Observed assignments use their real start/end and are prorated inside the selected range.");
                Assert.AreEqual(30d, before.Single(r => r.UserId == 3).SeatHeldDays.Value, 0.001,
                    "A user seeded at history start held the seat through the pre-history range even if it was removed shortly after history began.");
                Assert.IsFalse(before.Any(r => r.UserId == 4), "A late drift-repair seeded row is not back-dated.");

                var straddling = Query<CopilotAdoptionService.SeatAssignmentRow>(db, sql,
                    new SqlParameter("@from", new DateTime(2026, 3, 20)),
                    new SqlParameter("@toExclusive", new DateTime(2026, 4, 10)),
                    new SqlParameter("@historyStart", new DateTime(2026, 4, 1)));
                Assert.AreEqual(21d, straddling.Single(r => r.UserId == 1).SeatHeldDays.Value, 0.001,
                    "The initial seed covers the full selected range even when the range straddles history start.");

                var afterClose = Query<CopilotAdoptionService.SeatAssignmentRow>(db, sql,
                    new SqlParameter("@from", new DateTime(2026, 4, 10)),
                    new SqlParameter("@toExclusive", new DateTime(2026, 4, 20)),
                    new SqlParameter("@historyStart", new DateTime(2026, 4, 1)));
                Assert.IsFalse(afterClose.Any(r => r.UserId == 3), "A seeded row closed before the range is not held in the range.");
            }
        }

        [TestMethod]
        public void SeatAssignmentsFromHistory_MergesHeldDaysAcrossSeatSkus()
        {
            using (var db = ScratchDatabase.Create("CopilotSeatIslands"))
            {
                CreateUserTables(db);
                CreateLicenceHistoryTables(db);
                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Copilot SKU A', N'COPILOT_A'),
                                 (2, N'Copilot SKU B', N'COPILOT_B');
                      INSERT INTO dbo.users (id, user_name)
                          VALUES (1, N'consecutive@contoso.com'),
                                 (2, N'overlap@contoso.com'),
                                 (3, N'gap@contoso.com');
                      INSERT INTO dbo.license_refresh_runs (completed_utc)
                          VALUES ('2026-04-01T00:00:00');
                      INSERT INTO dbo.user_license_history (user_id, license_type_id, valid_from_utc, valid_to_utc, from_source)
                          VALUES (1, 1, '2026-07-01T00:00:00', '2026-08-10T00:00:00', 1),
                                 (1, 2, '2026-08-10T00:00:00', '2026-10-01T00:00:00', 1),
                                 (2, 1, '2026-07-01T00:00:00', '2026-09-01T00:00:00', 1),
                                 (2, 2, '2026-08-01T00:00:00', '2026-10-01T00:00:00', 1),
                                 (3, 1, '2026-07-01T00:00:00', '2026-07-15T00:00:00', 1),
                                 (3, 2, '2026-08-01T00:00:00', '2026-08-15T00:00:00', 1);");

                var rows = Query<CopilotAdoptionService.SeatAssignmentRow>(
                    db,
                    CopilotAdoptionSql.SeatAssignmentsFromHistorySql(new[] { 1, 2 }),
                    new SqlParameter("@from", new DateTime(2026, 7, 1)),
                    new SqlParameter("@toExclusive", new DateTime(2026, 10, 1)),
                    new SqlParameter("@historyStart", new DateTime(2026, 4, 1)));

                Assert.AreEqual(92d, rows.First(r => r.UserId == 1).SeatHeldDays.Value, 0.001,
                    "Consecutive seat SKUs should merge into one continuous holding period.");
                Assert.AreEqual(92d, rows.First(r => r.UserId == 2).SeatHeldDays.Value, 0.001,
                    "Overlapping seat SKUs should not double-count held days.");
                Assert.AreEqual(28d, rows.First(r => r.UserId == 3).SeatHeldDays.Value, 0.001,
                    "A real gap between seat SKUs should remain a gap.");
                CollectionAssert.AreEquivalent(
                    new[] { "Copilot SKU A", "Copilot SKU B" },
                    rows.Where(r => r.UserId == 1).Select(r => r.LicenceName).ToArray(),
                    "The query still returns one row per SKU so the UI can name every seat licence.");
            }
        }

        [TestMethod]
        public void LicensedUsersQuery_RunsAndSplitsWindowFromHistory()
        {
            using (var db = ScratchDatabase.Create("CopilotAdoptLic"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateCopilotReportTable(db);

                db.Execute(
                    @"INSERT INTO dbo.user_departments (id, name)
                          VALUES (1, N'Engineering'), (2, N'Καλημέρα κόσμε');
                      INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot'),
                                 (2, N'Office 365 E3', N'ENTERPRISEPACK');

                      -- 'greekdept' carries the Unicode guard on a column that is genuinely Unicode in
                      -- production: its department name. Its UPN stays ASCII because Entra does not
                      -- permit anything else (#402/#414).
                      INSERT INTO dbo.users (id, user_name, mail, account_enabled, department_id)
                          VALUES (10, N'active@contoso.com',  N'active@contoso.com',  1, 1),
                                 (11, N'dormant@contoso.com', N'dormant@contoso.com', 1, 1),
                                 (12, N'never@contoso.com',   N'never@contoso.com',   0, 1),
                                 (13, N'unlicensed@contoso.com', N'unlicensed@contoso.com', 1, 1),
                                 (14, N'greekdept@contoso.com', N'greekdept@contoso.com', 1, 2);

                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                          VALUES (1, 10, 1), (2, 11, 1), (3, 12, 1), (4, 14, 1),
                                 (5, 13, 2);   -- E3 only: not a Copilot seat

                      INSERT INTO dbo.copilot_agents (id, name, agent_id)
                          VALUES (1, N'Copilot Cowork', N'Copilot.M365Copilot.CoworkChat');");

                // 'active' used Copilot on two days inside the window across two app hosts, one of
                // them Cowork; 'dormant' only used it before the window; 'never' has nothing at all.
                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "Teams");
                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "Teams");
                SeedCopilotInteraction(db, userId: 10, daysAgo: 5, appHost: "cowork", agentId: 1);
                SeedCopilotInteraction(db, userId: 11, daysAgo: 120, appHost: "Word");
                SeedCopilotInteraction(db, userId: 13, daysAgo: 2, appHost: "Copilot Chat");

                var sql = CopilotAdoptionSql.LicensedUsersSql(
                    new[] { 1 },
                    new[] { 1 },
                    includeCopilotReport: false);

                var rows = Query<LicensedUserUsageRow>(db, sql,
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@historyFrom", DateTime.UtcNow.Date.AddDays(-365)),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual(4, rows.Count, "Only the four Copilot-licensed users should be returned.");
                Assert.IsFalse(rows.Any(r => r.UserPrincipalName == "unlicensed@contoso.com"),
                    "A user with only an E3 licence must not be counted as a Copilot seat.");
                Assert.AreEqual("Καλημέρα κόσμε",
                    rows.Single(r => r.UserPrincipalName == "greekdept@contoso.com").Department,
                    "A non-ASCII department name must survive the query unchanged. This is a real "
                    + "encoding guard: user_departments.name is nvarchar, so a varchar column or a "
                    + "non-N literal anywhere on this path would return question marks.");

                var active = rows.Single(r => r.UserPrincipalName == "active@contoso.com");
                Assert.IsNull(active.SeatHeldDays, "The current-assignment path must not add a synthetic per-user held-days value.");
                Assert.AreEqual(3, active.Interactions);
                Assert.AreEqual(2, active.ActiveDays, "Two distinct days inside the window.");
                Assert.AreEqual(2, active.AppsUsed, "Teams and Cowork are two distinct app hosts.");
                Assert.AreEqual(1, active.CoworkInteractions, "The Cowork interaction must be identified.");
                Assert.AreEqual(0, active.PriorInteractions);
                Assert.AreEqual("Engineering", active.Department);

                var dormant = rows.Single(r => r.UserPrincipalName == "dormant@contoso.com");
                Assert.AreEqual(0, dormant.Interactions, "Nothing inside the window...");
                Assert.AreEqual(1, dormant.PriorInteractions, "...but history within the lookback, which is what makes them dormant rather than never-used.");
                Assert.IsNotNull(dormant.LastInteractionUtc);

                var never = rows.Single(r => r.UserPrincipalName == "never@contoso.com");
                Assert.AreEqual(0, never.Interactions);
                Assert.AreEqual(0, never.PriorInteractions);
                Assert.IsNull(never.LastInteractionUtc);
                Assert.AreEqual(false, never.AccountEnabled,
                    "A disabled account still holding a seat is the clearest reclaim there is, so the flag must survive.");
            }
        }

            [TestMethod]
            public void LicensedUsersQuery_ExcludesActivityAfterTheSelectedEnd()
            {
                using (var db = ScratchDatabase.Create("CopilotAdoptBound"))
                {
                    CreateUserTables(db);
                    CreateCopilotTables(db);
                    db.Execute(
                        @"INSERT INTO dbo.license_types (id, name, sku_id)
                              VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                          INSERT INTO dbo.users (id, user_name, account_enabled)
                              VALUES (10, N'after@contoso.com', 1),
                                     (11, N'dormant@contoso.com', 1),
                                     (12, N'never@contoso.com', 1);
                          INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                              VALUES (1, 10, 1), (2, 11, 1), (3, 12, 1);");

                    SeedCopilotInteractionAt(db, 10, new DateTime(2026, 1, 11, 12, 0, 0), "Teams");
                    SeedCopilotInteractionAt(db, 11, new DateTime(2025, 12, 20, 12, 0, 0), "Teams");

                    var rows = Query<LicensedUserUsageRow>(db, CopilotAdoptionSql.LicensedUsersSql(new[] { 1 }, new int[0], false),
                        new SqlParameter("@from", new DateTime(2026, 1, 1)),
                        new SqlParameter("@toExclusive", new DateTime(2026, 1, 11)),
                        new SqlParameter("@historyFrom", new DateTime(2025, 12, 1)),
                        new SqlParameter("@maxRows", 1000));

                    var after = rows.Single(r => r.UserId == 10);
                    Assert.AreEqual(0, after.Interactions);
                    Assert.AreEqual(0, after.ActiveDays);
                    Assert.IsNull(after.LastInteractionUtc, "Activity after @toExclusive must not leak into LastInteractionUtc.");

                    var service = new CopilotAdoptionService(new CopilotAdoptionOptions { WindowDays = 10 });
                    var analysis = new CopilotAdoptionAnalysis { LicensedUsers = rows.Select(r => CopilotAdoptionScoring.Score(r, new DateTime(2026, 1, 1), new DateTime(2026, 1, 11), auditAvailable: true)).ToList() };
                    service.FinaliseSummary(analysis);
                    Assert.AreEqual(1, analysis.Summary.DormantUsers, "Only the user with prior in-history use is dormant.");
                    Assert.AreEqual(2, analysis.Summary.NeverUsedUsers, "The after-window interaction does not prevent Never-used classification for this range.");
                }
            }

        [TestMethod]
            public void LicensedUsersQuery_ForExplicitRangeUsesLicenceHistoryPopulation()
        {
                using (var db = ScratchDatabase.Create("CopilotAdoptHist"))
                {
                    CreateUserTables(db);
                    CreateCopilotTables(db);
                    CreateLicenceHistoryTables(db);

                    db.Execute(
                        @"INSERT INTO dbo.license_types (id, name, sku_id)
                              VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                          INSERT INTO dbo.users (id, user_name, account_enabled)
                              VALUES (10, N'former@contoso.com', 1),
                                     (11, N'current@contoso.com', 1),
                                     (12, N'late@contoso.com', 1);
                          INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                              VALUES (1, 11, 1), (2, 12, 1);
                          INSERT INTO dbo.license_refresh_runs (completed_utc)
                              VALUES ('2026-04-01T00:00:00');
                          INSERT INTO dbo.user_license_history (user_id, license_type_id, valid_from_utc, valid_to_utc, from_source)
                              VALUES (10, 1, '2026-01-01T00:00:00', '2026-01-20T00:00:00', 1),
                                     (11, 1, '2026-01-01T00:00:00', NULL, 1),
                                     (12, 1, '2026-02-01T00:00:00', NULL, 1);");

                    SeedCopilotInteractionAt(db, 10, new DateTime(2026, 1, 10, 9, 0, 0), "Outlook");
                    SeedCopilotInteractionAt(db, 11, new DateTime(2026, 1, 10, 9, 0, 0), "Word");
                    SeedCopilotInteractionAt(db, 12, new DateTime(2026, 1, 10, 9, 0, 0), "Excel");

                    var rows = Query<LicensedUserUsageRow>(db, CopilotAdoptionSql.LicensedUsersSql(new[] { 1 }, new int[0], includeCopilotReport: false, useLicenceHistory: true),
                        new SqlParameter("@from", new DateTime(2026, 1, 1)),
                        new SqlParameter("@toExclusive", new DateTime(2026, 1, 31)),
                        new SqlParameter("@historyFrom", new DateTime(2025, 12, 1)),
                        new SqlParameter("@historyStart", new DateTime(2026, 4, 1)),
                        new SqlParameter("@maxRows", 1000));

                    Assert.IsTrue(rows.Any(r => r.UserId == 10), "A person who held a seat during the selected range is included even if they no longer hold one.");
                    Assert.IsTrue(rows.Any(r => r.UserId == 11), "A current holder whose history overlaps the range is included.");
                    Assert.IsFalse(rows.Any(r => r.UserId == 12), "A current holder whose first historical seat starts after the range is excluded.");
                }
            }

            [TestMethod]
            public void ExplicitRangeSeatDependentQueries_UseTheSameHistoryPopulation()
            {
                using (var db = ScratchDatabase.Create("CopilotHistScope"))
                {
                    CreateUserTables(db);
                    CreateCopilotTables(db);
                    CreateLicenceHistoryTables(db);
                    CreateAgentCostTables(db);

                    db.Execute(
                        @"INSERT INTO dbo.license_types (id, name, sku_id)
                              VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                          INSERT INTO dbo.users (id, user_name, account_enabled)
                              VALUES (10, N'former@contoso.com', 1),
                                     (11, N'later@contoso.com', 1);
                          INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                              VALUES (1, 11, 1);
                          INSERT INTO dbo.license_refresh_runs (completed_utc)
                              VALUES ('2026-10-01T00:00:00');
                          INSERT INTO dbo.user_license_history (user_id, license_type_id, valid_from_utc, valid_to_utc, from_source)
                              VALUES (10, 1, '2026-06-01T00:00:00', '2026-09-16T00:00:00', 1),
                                     (11, 1, '2026-09-16T00:00:00', NULL, 1);
                          INSERT INTO dbo.copilot_studio_credit_user_daily
                              (id, usage_date, user_id, billed_credits, dimension_hash, imported_utc)
                              VALUES (1, '2026-08-10T00:00:00', 10, 2.0, N'a', '2026-08-11T00:00:00'),
                                     (2, '2026-08-10T00:00:00', 11, 3.0, N'b', '2026-08-11T00:00:00');");

                    SeedCopilotInteractionAt(db, 10, new DateTime(2026, 8, 10, 9, 0, 0), "Word");
                    SeedCopilotInteractionAt(db, 11, new DateTime(2026, 8, 10, 9, 0, 0), "Copilot Chat");

                    SqlParameter[] RangeParameters(params SqlParameter[] extra)
                    {
                        return new[]
                        {
                            new SqlParameter("@from", new DateTime(2026, 8, 1)),
                            new SqlParameter("@toExclusive", new DateTime(2026, 9, 1)),
                            new SqlParameter("@historyStart", new DateTime(2026, 10, 1)),
                        }.Concat(extra).ToArray();
                    }

                    var usageByApp = Query<CopilotAdoptionService.CategoryQueryRow>(
                        db,
                        CopilotAdoptionSql.UsageByAppSql(new[] { 1 }, useLicenceHistory: true),
                        RangeParameters(new SqlParameter("@top", 10)));
                    Assert.IsTrue(usageByApp.Any(r => r.Label == "Word" && r.Value == 1));
                    Assert.IsFalse(usageByApp.Any(r => r.Label == "Copilot Chat"), "A user licensed only after the range is not licensed usage in that range.");

                    var unlicensedActive = Query<int?>(
                        db,
                        CopilotAdoptionSql.UnlicensedActiveUsersSql(new[] { 1 }, useLicenceHistory: true),
                        RangeParameters()).Single();
                    Assert.AreEqual(1, unlicensedActive);

                    var unlicensedRows = Query<UnlicensedUsageQueryRow>(
                        db,
                        CopilotAdoptionSql.UnlicensedUsageRowsSql(new[] { 1 }, useLicenceHistory: true),
                        RangeParameters(new SqlParameter("@maxRows", 10)));
                    Assert.IsTrue(unlicensedRows.Any(r => r.UserId == 11));
                    Assert.IsFalse(unlicensedRows.Any(r => r.UserId == 10));

                    var unlicensedByApp = Query<CopilotAdoptionService.CategoryQueryRow>(
                        db,
                        CopilotAdoptionSql.UnlicensedUsageByAppSql(new[] { 1 }, useLicenceHistory: true),
                        RangeParameters(new SqlParameter("@top", 10)));
                    Assert.IsTrue(unlicensedByApp.Any(r => r.Label == "Copilot Chat" && r.Value == 1));
                    Assert.IsFalse(unlicensedByApp.Any(r => r.Label == "Word"));

                    var opportunities = Query<UnlicensedUserSignalRow>(
                        db,
                        CopilotAdoptionSql.LicenceOpportunitiesSql(new[] { 1 }, CopilotAdoptionOptions.Default, includeCopilotAudit: true, includeM365Usage: false, useLicenceHistory: true),
                        RangeParameters(new SqlParameter("@maxRows", 10)));
                    Assert.IsTrue(opportunities.Any(r => r.UserId == 11));
                    Assert.IsFalse(opportunities.Any(r => r.UserId == 10));

                    var cowork = Query<CoworkReadinessSignalRow>(
                        db,
                        CopilotAdoptionSql.CoworkReadinessSql(new[] { 1 }, new int[0], CopilotAdoptionOptions.Default, includeCopilotAudit: true, includeM365Usage: false, useLicenceHistory: true),
                        RangeParameters(new SqlParameter("@maxRows", 10)));
                    Assert.IsTrue(cowork.Any(r => r.UserId == 10));
                    Assert.IsFalse(cowork.Any(r => r.UserId == 11), "Cowork readiness must not score someone who had no Copilot seat in the selected range.");

                    var credits = Query<CopilotAdoptionService.UserCreditRow>(
                        db,
                        CopilotAdoptionSql.CoworkUserCreditsSql(new[] { 1 }, useLicenceHistory: true),
                        RangeParameters());
                    Assert.IsTrue(credits.Any(r => r.UserId == 10));
                    Assert.IsFalse(credits.Any(r => r.UserId == 11));
                }
            }

            [TestMethod]
            public void AgentInventoryForExplicitOldRange_UsesTheRollingWindowEndingNow()
            {
                using (var db = ScratchDatabase.Create("CopilotAgentNow"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, account_enabled)
                          VALUES (1, N'person1@contoso.com', 1),
                                 (2, N'person2@contoso.com', 1),
                                 (3, N'person3@contoso.com', 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                          VALUES (1, 1, 1), (2, 2, 1), (3, 3, 1);
                      INSERT INTO dbo.copilot_agents (id, name, agent_id)
                          VALUES (1, N'Keep agent', N'contoso.keep'),
                                 (2, N'Review agent', N'contoso.review'),
                                 (3, N'Retire agent', N'contoso.retire');");

                var today = DateTime.UtcNow.Date;
                SeedCopilotInteractionAt(db, 1, today.AddDays(-2).AddHours(9), "Teams", agentId: 1);
                SeedCopilotInteractionAt(db, 2, today.AddDays(-2).AddHours(9), "Teams", agentId: 1);
                SeedCopilotInteractionAt(db, 3, today.AddDays(-2).AddHours(9), "Teams", agentId: 1);
                SeedCopilotInteractionAt(db, 1, today.AddDays(-20).AddHours(9), "Teams", agentId: 2);
                SeedCopilotInteractionAt(db, 1, today.AddDays(-100).AddHours(9), "Teams", agentId: 3);

                var options = CopilotAdoptionOptions.Default;
                options.WindowDays = 28;
                var sql = CopilotAdoptionSql.AgentUsageSql(new[] { 1 });
                var rollingStart = CopilotAdoptionScoring.WindowStartUtc(DateTime.UtcNow, options.WindowDays);
                var agentHistoryStart = CopilotAdoptionScoring.WindowStartUtc(
                    DateTime.UtcNow,
                    CopilotAdoptionScoring.AgentHistoryWindowDays(options));

                var rollingRows = Query<AgentUsageQueryRow>(db, sql,
                    new SqlParameter("@from", rollingStart),
                    new SqlParameter("@toExclusive", DateTime.UtcNow),
                    new SqlParameter("@historyFrom", agentHistoryStart),
                    new SqlParameter("@maxRows", options.MaxAgents));
                var explicitAsNowRows = Query<AgentUsageQueryRow>(db, sql,
                    new SqlParameter("@from", rollingStart),
                    new SqlParameter("@toExclusive", DateTime.UtcNow),
                    new SqlParameter("@historyFrom", agentHistoryStart),
                    new SqlParameter("@maxRows", options.MaxAgents));

                var rolling = rollingRows.Select(r => CopilotAdoptionScoring.ScoreAgent(r, DateTime.UtcNow, options)).ToList();
                var historical = explicitAsNowRows.Select(r => CopilotAdoptionScoring.ScoreAgent(r, DateTime.UtcNow, options)).ToList();

                CollectionAssert.AreEqual(rolling.Select(a => a.Name).ToArray(), historical.Select(a => a.Name).ToArray());
                CollectionAssert.AreEqual(rolling.Select(a => a.HealthName).ToArray(), historical.Select(a => a.HealthName).ToArray());
                CollectionAssert.AreEqual(rolling.Select(a => a.LastUsedUtc).ToArray(), historical.Select(a => a.LastUsedUtc).ToArray());

                var display = CopilotAdoptionSql.ForDisplay(sql, new Dictionary<string, object>
                {
                    { "@from", rollingStart },
                    { "@toExclusive", DateTime.UtcNow },
                    { "@historyFrom", agentHistoryStart },
                    { "@maxRows", options.MaxAgents },
                });
                StringAssert.Contains(display, "DECLARE @from datetime = '" + rollingStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                StringAssert.Contains(display, "DECLARE @toExclusive datetime = '" + DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
        }

        /// <summary>
        /// The heaviest agent users: ranked by agent interactions in the window, with distinct agents and
        /// days, the agent each used most, and whether each holds a Copilot seat - and with plain Copilot
        /// use, and agent use outside the window, left out.
        /// </summary>
        [TestMethod]
        public void AgentUsersQuery_RanksPeopleByAgentUse_WithTheirMostUsedAgentAndSeat()
        {
            using (var db = ScratchDatabase.Create("CopilotAgentUsers"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                db.Execute(
                    @"INSERT INTO dbo.user_departments (id, name) VALUES (1, N'Καλημέρα κόσμε');
                      INSERT INTO dbo.user_job_titles (id, name) VALUES (1, N'Analyst');
                      INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, mail, account_enabled, department_id, job_title_id)
                          VALUES (1, N'heavy@contoso.com', N'heavy@contoso.com', 1, 1, 1),
                                 (2, N'chat.only@contoso.com', N'chat.only@contoso.com', 1, NULL, NULL),
                                 (3, N'no.agents@contoso.com', N'no.agents@contoso.com', 1, NULL, NULL);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);
                      INSERT INTO dbo.copilot_agents (id, name, agent_id)
                          VALUES (1, N'Expenses helper', N'contoso.expenses'),
                                 (2, N'Travel booker', N'contoso.travel');");

                var today = DateTime.UtcNow.Date;
                // Person 1: four agent interactions over two days and two agents, mostly the expenses helper.
                SeedCopilotInteractionAt(db, 1, today.AddDays(-2).AddHours(9), "Teams", agentId: 1);
                SeedCopilotInteractionAt(db, 1, today.AddDays(-2).AddHours(10), "Teams", agentId: 1);
                SeedCopilotInteractionAt(db, 1, today.AddDays(-3).AddHours(9), "Word", agentId: 1);
                SeedCopilotInteractionAt(db, 1, today.AddDays(-3).AddHours(11), "Teams", agentId: 2);
                // Person 2: unlicensed, two agent interactions - plus agent use before the window, not counted.
                SeedCopilotInteractionAt(db, 2, today.AddDays(-1).AddHours(9), "Teams", agentId: 2);
                SeedCopilotInteractionAt(db, 2, today.AddDays(-1).AddHours(10), "Teams", agentId: 2);
                SeedCopilotInteractionAt(db, 2, today.AddDays(-60).AddHours(9), "Teams", agentId: 1);
                // Person 3: plain Copilot only - not an agent user at all.
                SeedCopilotInteractionAt(db, 3, today.AddDays(-1).AddHours(9), "Outlook");

                var rows = Query<AgentUserRow>(db, CopilotAdoptionSql.AgentUsersSql(new[] { 1 }),
                    new SqlParameter("@from", today.AddDays(-28)),
                    new SqlParameter("@toExclusive", today.AddDays(1)),
                    new SqlParameter("@maxRows", 1000));

                CollectionAssert.AreEqual(new[] { 1, 2 }, rows.Select(r => r.UserId).ToArray(), "Heaviest first; plain Copilot use is not agent use.");

                var heavy = rows[0];
                Assert.AreEqual(4, heavy.Interactions);
                Assert.AreEqual(2, heavy.AgentsUsed);
                Assert.AreEqual(2, heavy.ActiveDays);
                Assert.AreEqual("Expenses helper", heavy.TopAgentName);
                Assert.AreEqual(3, heavy.TopAgentInteractions);
                Assert.IsTrue(heavy.HoldsCopilotSeat);
                Assert.AreEqual("Καλημέρα κόσμε", heavy.Department, "A department is tenant text and must round-trip in full.");
                Assert.AreEqual("Analyst", heavy.JobTitle);
                Assert.AreEqual(today.AddDays(-2).AddHours(10), heavy.LastUsedUtc);

                var chatOnly = rows[1];
                Assert.AreEqual(2, chatOnly.Interactions, "Agent use before the window is not counted.");
                Assert.AreEqual(1, chatOnly.AgentsUsed);
                Assert.AreEqual("Travel booker", chatOnly.TopAgentName);
                Assert.IsFalse(chatOnly.HoldsCopilotSeat);

                var capped = Query<AgentUserRow>(db, CopilotAdoptionSql.AgentUsersSql(new[] { 1 }),
                    new SqlParameter("@from", today.AddDays(-28)),
                    new SqlParameter("@toExclusive", today.AddDays(1)),
                    new SqlParameter("@maxRows", 1));
                Assert.AreEqual(1, capped.Single().UserId, "The cap keeps the heaviest.");
            }
        }

        [TestMethod]
        public void SeatHolderTimeSavedQuery_DeduplicatesMeetings_AndGivesMeetingContextPrecedence()
        {
            using (var db = ScratchDatabase.Create("CopilotSeatTime"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateSeatTimeMeetingTables(db);

                db.Execute(
                    @"INSERT INTO dbo.user_departments (id, name)
                          VALUES (1, N'Finance'), (2, N'Tiny');
                      INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, mail, account_enabled, department_id)
                          VALUES (10, N'licensed@contoso.com', N'licensed@contoso.com', 1, 1),
                                 (11, N'small@contoso.com', N'small@contoso.com', 1, 2);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                          VALUES (1, 10, 1), (2, 11, 1);
                      INSERT INTO dbo.online_meetings (id, created, meeting_id, name)
                          VALUES (1, '2026-01-01T09:00:00', N'meeting-1', N'Weekly review');");

                for (var i = 0; i < 10; i++)
                {
                    var app = i == 0 ? "Outlook" : "Teams";
                    var chat = SeedCopilotInteractionReturningId(db, userId: 10, daysAgo: 1, appHost: app);
                    db.Execute($"INSERT INTO dbo.copilot_event_meetings (copilot_chat_id, meeting_id) VALUES ('{chat}', 1);");
                }

                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "Outlook");
                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "Word");
                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "PowerPoint");
                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "Excel");
                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "Copilot Chat");
                SeedCopilotInteraction(db, userId: 11, daysAgo: 1, appHost: "Outlook");

                var sql = CopilotAdoptionSeatTimeSql.SeatHolderTimeSavedSql(new[] { 1 }, new int[0]);
                var rows = Query<SeatHolderTimeSavedUserRow>(db, sql,
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@toExclusive", DateTime.UtcNow.Date.AddDays(1)));

                var row = rows.Single(r => r.UserId == 10);
                Assert.AreEqual(1, row.TeamsMeetingActions,
                    "Ten prompts linked to one meeting must earn one meeting credit for that user.");
                Assert.AreEqual(1, row.OutlookActions,
                    "The Outlook-hosted meeting interaction is counted as a meeting, not again as Outlook.");
                Assert.AreEqual(3, row.OfficeActions, "Word, PowerPoint and Excel are the Office/document-work bucket.");
                Assert.AreEqual(1, row.UncreditedActions, "Copilot Chat is visible but uncredited by default.");
            }
        }

        [TestMethod]
        public void SeatHolderTimeSavedQuery_ForExplicitRangeUsesLicenceHistoryPopulation()
        {
            using (var db = ScratchDatabase.Create("CopilotSeatTimeHist"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateSeatTimeMeetingTables(db);
                CreateLicenceHistoryTables(db);

                db.Execute(
                    @"INSERT INTO dbo.user_departments (id, name)
                          VALUES (1, N'Finance');
                      INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, mail, account_enabled, department_id)
                          VALUES (10, N'former@contoso.com', N'former@contoso.com', 1, 1),
                                 (11, N'current@contoso.com', N'current@contoso.com', 1, 1),
                                 (12, N'late@contoso.com', N'late@contoso.com', 1, 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                          VALUES (1, 11, 1), (2, 12, 1);
                      INSERT INTO dbo.license_refresh_runs (completed_utc)
                          VALUES ('2026-04-01T00:00:00');
                      INSERT INTO dbo.user_license_history (user_id, license_type_id, valid_from_utc, valid_to_utc, from_source)
                          VALUES (10, 1, '2026-01-01T00:00:00', '2026-01-20T00:00:00', 1),
                                 (11, 1, '2026-01-01T00:00:00', NULL, 1),
                                 (12, 1, '2026-02-01T00:00:00', NULL, 1);");

                SeedCopilotInteractionAt(db, 10, new DateTime(2026, 1, 10, 9, 0, 0), "Outlook");
                SeedCopilotInteractionAt(db, 11, new DateTime(2026, 1, 10, 9, 0, 0), "Word");
                SeedCopilotInteractionAt(db, 12, new DateTime(2026, 1, 10, 9, 0, 0), "Excel");

                var sql = CopilotAdoptionSeatTimeSql.SeatHolderTimeSavedSql(new[] { 1 }, new int[0], useLicenceHistory: true);
                var rows = Query<SeatHolderTimeSavedUserRow>(db, sql,
                    new SqlParameter("@from", new DateTime(2026, 1, 1)),
                    new SqlParameter("@toExclusive", new DateTime(2026, 1, 31)),
                    new SqlParameter("@historyStart", new DateTime(2026, 4, 1)));

                Assert.IsTrue(rows.Any(r => r.UserId == 10), "A person who held a seat during the selected range is included even if they no longer hold one.");
                Assert.IsTrue(rows.Any(r => r.UserId == 11), "A current holder whose history overlaps the range is included.");
                Assert.IsFalse(rows.Any(r => r.UserId == 12), "A current holder whose first historical seat starts after the range is excluded.");
            }
        }

        /// <summary>
        /// The query keeps only non-agent interactions (<c>agent_id IS NULL</c>) and drops Cowork with
        /// <c>NOT (...)</c>. A bare <c>c.agent_id IN (...)</c> inside that NOT is UNKNOWN for every row it
        /// keeps, so once the tenant had a Cowork agent row nothing survived and every seat holder's time
        /// saved read zero. The other tests here pass no Cowork agents, which is why they never saw it.
        /// </summary>
        [TestMethod]
        public void SeatHolderTimeSavedQuery_KeepsNonAgentActions_WhenACoworkAgentIsKnown()
        {
            using (var db = ScratchDatabase.Create("CopilotSeatTimeCowork"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateSeatTimeMeetingTables(db);

                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, mail, account_enabled)
                          VALUES (10, N'licensed@contoso.com', N'licensed@contoso.com', 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                          VALUES (1, 10, 1);
                      INSERT INTO dbo.copilot_agents (id, name, agent_id)
                          VALUES (5, N'Copilot Cowork', N'Copilot.M365Copilot.CoworkAgent');");

                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "Outlook");
                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "Word");
                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "Copilot Chat");
                // Cowork both ways it reaches the audit log: as the Cowork agent, and as a bare app host.
                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "cowork", agentId: 5);
                SeedCopilotInteraction(db, userId: 10, daysAgo: 1, appHost: "cowork");

                var coworkAgentIds = Query<CopilotAdoptionService.IntValueRow>(db, CopilotAdoptionSql.CoworkAgentIdsSql)
                    .Select(r => r.Value)
                    .ToArray();
                CollectionAssert.AreEqual(new[] { 5 }, coworkAgentIds, "Control: the service passes the Cowork agent to the query.");

                var sql = CopilotAdoptionSeatTimeSql.SeatHolderTimeSavedSql(new[] { 1 }, coworkAgentIds);
                var rows = Query<SeatHolderTimeSavedUserRow>(db, sql,
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@toExclusive", DateTime.UtcNow.Date.AddDays(1)));

                var row = rows.SingleOrDefault(r => r.UserId == 10);
                Assert.IsNotNull(row, "A seat holder's non-agent actions must survive the Cowork exclusion when a Cowork agent is known.");
                Assert.AreEqual(1, row.OutlookActions);
                Assert.AreEqual(1, row.OfficeActions);
                Assert.AreEqual(0, row.TeamsMeetingActions);
                Assert.AreEqual(1, row.UncreditedActions, "Copilot Chat only: neither Cowork interaction is counted.");
            }
        }

        /// <summary>
        /// Guards the Unicode requirement end to end on the columns that are genuinely Unicode in
        /// production: a varchar column or a non-N string literal anywhere on this path turns a Greek
        /// department or display name into question marks, in an export about to be sent to an executive.
        ///
        /// The UPN is deliberately ASCII. Entra restricts userPrincipalName to ASCII (#402/#414), so
        /// dbo.users.user_name is varchar(250) by design; asserting a Greek UPN round-trips here would
        /// only pass by declaring the fixture column wider than production, which proves nothing.
        /// </summary>
        [TestMethod]
        public void LicensedUsersQuery_PreservesNonLatinMetadata()
        {
            using (var db = ScratchDatabase.Create("CopilotAdoptUni"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);

                db.Execute(
                    @"INSERT INTO dbo.user_departments (id, name) VALUES (1, N'Καλημέρα κόσμε');
                      INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, mail, account_enabled, department_id)
                          VALUES (1, N'greek.dept@contoso.com', N'greek.dept@contoso.com', 1, 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);");

                var rows = Query<LicensedUserUsageRow>(
                    db,
                    CopilotAdoptionSql.LicensedUsersSql(new[] { 1 }, new int[0], includeCopilotReport: false),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@historyFrom", DateTime.UtcNow.Date.AddDays(-365)),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual(1, rows.Count);
                Assert.AreEqual("greek.dept@contoso.com", rows[0].UserPrincipalName);
                Assert.AreEqual("Καλημέρα κόσμε", rows[0].Department);
            }
        }

        /// <summary>
        /// The manager-modelling figures (#641) find a manager by id, so the licensed-user query has to
        /// carry each user's <c>manager_id</c> and the manager's account state - read from the manager
        /// join it already makes - onto the DTO, for managers with and without a seat alike.
        /// </summary>
        [TestMethod]
        public void LicensedUsersQuery_CarriesEachUsersManagerById_WithTheManagersAccountState()
        {
            using (var db = ScratchDatabase.Create("CopilotAdoptMgr"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);

                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, account_enabled, manager_id)
                          VALUES (1, 'seat.manager@contoso.com', 1, NULL),
                                 (2, 'departed.manager@contoso.com', 0, NULL),
                                 (3, 'unknown.state@contoso.com', NULL, NULL),
                                 (10, 'report.one@contoso.com', 1, 1),
                                 (11, 'report.two@contoso.com', 1, 2),
                                 (12, 'own.manager@contoso.com', 1, 12),
                                 (13, 'report.three@contoso.com', 1, 3);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                          VALUES (1, 1, 1), (2, 10, 1), (3, 11, 1), (4, 12, 1), (5, 13, 1);");

                var rows = Query<LicensedUserUsageRow>(
                    db,
                    CopilotAdoptionSql.LicensedUsersSql(new[] { 1 }, new int[0], includeCopilotReport: false),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@historyFrom", DateTime.UtcNow.Date.AddDays(-365)),
                    new SqlParameter("@maxRows", 1000))
                    .ToDictionary(r => r.UserId);

                Assert.AreEqual(5, rows.Count, "Only the Copilot seat holders.");
                Assert.IsNull(rows[1].ManagerUserId, "No manager recorded.");
                Assert.IsNull(rows[1].ManagerAccountEnabled);
                Assert.AreEqual(1, rows[10].ManagerUserId);
                Assert.AreEqual(true, rows[10].ManagerAccountEnabled);
                Assert.AreEqual(2, rows[11].ManagerUserId, "A manager with no seat of their own is still found by id.");
                Assert.AreEqual(false, rows[11].ManagerAccountEnabled,
                    "A disabled manager must be recognisable as disabled although they hold no seat and have no row here.");
                Assert.AreEqual(12, rows[12].ManagerUserId, "Returned as recorded; the in-memory pass decides what a self-managed user means.");
                Assert.AreEqual(3, rows[13].ManagerUserId);
                Assert.IsNull(rows[13].ManagerAccountEnabled, "An unknown account state stays unknown, not disabled.");
            }
        }

        [TestMethod]
        public void LicensedUsersQuery_ReadsMicrosoftsPerUserReportSnapshot()
        {
            using (var db = ScratchDatabase.Create("CopilotAdoptRpt"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateCopilotReportTable(db);

                var snapshot = DateTime.UtcNow.Date.AddDays(-3);
                var inWindow = DateTime.UtcNow.Date.AddDays(-5);
                var beforeWindow = DateTime.UtcNow.Date.AddDays(-200);

                db.Execute(
                    $@"INSERT INTO dbo.license_types (id, name, sku_id)
                           VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                       INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, N'rpt@contoso.com', 1);
                       INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);

                       INSERT INTO dbo.copilot_usage_user_activity_log
                           (id, [date], user_id, last_activity_date, report_period_days,
                            prompts_all_apps, active_usage_days, report_version,
                            teams_last_activity_date, word_last_activity_date, excel_last_activity_date,
                            chat_last_activity_date)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 1, '{inWindow:yyyy-MM-dd}', 28,
                               47, 12, N'v2',
                               '{inWindow:yyyy-MM-dd}', '{inWindow:yyyy-MM-dd}', '{beforeWindow:yyyy-MM-dd}',
                               '{inWindow:yyyy-MM-dd}');");

                var rows = Query<LicensedUserUsageRow>(
                    db,
                    CopilotAdoptionSql.LicensedUsersSql(new[] { 1 }, new int[0], includeCopilotReport: true),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@historyFrom", DateTime.UtcNow.Date.AddDays(-365)),
                    new SqlParameter("@copilotReportDate", snapshot),
                    new SqlParameter("@copilotReportPeriodDays", 28),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual(1, rows.Count);
                var row = rows[0];

                Assert.AreEqual(47, row.ReportPrompts);
                Assert.AreEqual(12, row.ReportActiveDays);
                Assert.AreEqual(3, row.ReportAppsUsed,
                    "Report app breadth is derived from documented per-app last-activity dates; chat work/web collapse to one surface.");
                Assert.AreEqual(inWindow, row.ReportLastActivityUtc,
                    "The last-activity date is the latest across every per-app column.");
            }
        }

        [TestMethod]
        public void LicensedUsersQuery_PinsTheReportPeriodSoUsersAreNotDuplicated()
        {
            // Regression guard. copilot_usage_user_activity_log holds one row per
            // (date, user_id, report_period_days), and Graph publishes D7/D28/D90/D180 - so a snapshot
            // selected by date alone returns several rows for the same user. Joined to dbo.users that
            // multiplies every licensed user by the number of stored periods, which inflated adoption
            // counts past the licensed population and burned the row cap on duplicates.
            using (var db = ScratchDatabase.Create("CopilotAdoptPeriod"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateCopilotReportTable(db);

                var snapshot = DateTime.UtcNow.Date.AddDays(-3);
                var inWindow = DateTime.UtcNow.Date.AddDays(-5);

                db.Execute(
                    $@"INSERT INTO dbo.license_types (id, name, sku_id)
                           VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                       INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, N'period@contoso.com', 1);
                       INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);

                       -- The SAME user and date, published for two different periods.
                       INSERT INTO dbo.copilot_usage_user_activity_log
                           (id, [date], user_id, last_activity_date, report_period_days,
                            prompts_all_apps, active_usage_days,
                            teams_last_activity_date, word_last_activity_date, excel_last_activity_date,
                            chat_last_activity_date)
                       VALUES
                           (1, '{snapshot:yyyy-MM-dd}', 1, '{inWindow:yyyy-MM-dd}', 7,
                            11, 3,
                            '{inWindow:yyyy-MM-dd}', NULL, NULL, NULL),
                           (2, '{snapshot:yyyy-MM-dd}', 1, '{inWindow:yyyy-MM-dd}', 28,
                            47, 12,
                            '{inWindow:yyyy-MM-dd}', NULL, NULL, NULL);");

                var sql = CopilotAdoptionSql.LicensedUsersSql(new[] { 1 }, new int[0], includeCopilotReport: true);

                var d28 = Query<LicensedUserUsageRow>(
                    db, sql,
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@historyFrom", DateTime.UtcNow.Date.AddDays(-365)),
                    new SqlParameter("@copilotReportDate", snapshot),
                    new SqlParameter("@copilotReportPeriodDays", 28),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual(1, d28.Count, "One licensed user must produce exactly one row, not one per period.");
                Assert.AreEqual(47, d28[0].ReportPrompts, "The pinned D28 figures must be the ones returned.");

                // Asking for the other period returns that period's numbers for the same single user.
                var d7 = Query<LicensedUserUsageRow>(
                    db, sql,
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@historyFrom", DateTime.UtcNow.Date.AddDays(-365)),
                    new SqlParameter("@copilotReportDate", snapshot),
                    new SqlParameter("@copilotReportPeriodDays", 7),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual(1, d7.Count);
                Assert.AreEqual(11, d7[0].ReportPrompts);
            }
        }

        [TestMethod]
        public void LatestReportSnapshot_KeepsReadingTheRollingReport_NotTheWeeklySevenDayReading()
        {
            // Licence activity has a 7-day per-user reading collected every Sunday, beside the daily 28-day one.
            // This page keeps reading the rolling report it always has, whatever its window, rather than
            // switching to the 7-day one on the days a Sunday is the newest snapshot.
            using (var db = ScratchDatabase.Create("CopilotAdoptWeekly"))
            {
                CreateCopilotReportTable(db);
                var sunday = new DateTime(2031, 3, 23);
                db.Execute(
                    @"INSERT INTO dbo.copilot_usage_user_activity_log
                          (id, [date], user_id, report_period_days, prompts_all_apps, active_usage_days)
                      VALUES (1, '2031-03-22', 1, 28, 10, 3),
                             (2, '2031-03-23', 1, 7, 4, 1),
                             (3, '2031-03-23', 1, 28, 12, 4);");

                Assert.AreEqual(sunday, Query<DateTime?>(db, CopilotAdoptionSql.LatestCopilotReportDateSql,
                    new SqlParameter("@settled", sunday.AddDays(1))).Single());
                foreach (var windowDays in new[] { 7, 28, 90 })
                {
                    Assert.AreEqual(28, Query<int?>(db, CopilotAdoptionSql.LatestCopilotReportPeriodSql,
                        new SqlParameter("@copilotReportDate", sunday),
                        new SqlParameter("@windowDays", windowDays)).Single(),
                        "A " + windowDays + "-day window must not switch to the weekly reading.");
                }

                // A date holding only a weekly reading is not a snapshot this page can read.
                db.Execute(
                    @"INSERT INTO dbo.copilot_usage_user_activity_log (id, [date], user_id, report_period_days)
                      VALUES (4, '2031-03-30', 1, 7);");
                Assert.AreEqual(sunday, Query<DateTime?>(db, CopilotAdoptionSql.LatestCopilotReportDateSql,
                    new SqlParameter("@settled", sunday.AddDays(8))).Single());
            }
        }

        #endregion

        #region Licence opportunities

        [TestMethod]
        public void OpportunitiesQuery_RanksUnlicensedUsersAndAgreesWithTheCsharpScore()
        {
            // The database ranks candidates so a 200,000-user tenant does not have to be pulled into
            // memory, but the score shown to the user is always recomputed in C#. If the two ever drift
            // apart the report would return the wrong people while still looking self-consistent, so
            // the agreement is asserted explicitly here.
            using (var db = ScratchDatabase.Create("CopilotAdoptOpp"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateM365UsageTables(db);

                var snapshot = DateTime.UtcNow.Date.AddDays(-3);

                db.Execute(
                    $@"INSERT INTO dbo.user_departments (id, name) VALUES (1, N'Finance');
                       INSERT INTO dbo.license_types (id, name, sku_id)
                           VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');

                       INSERT INTO dbo.users (id, user_name, account_enabled, department_id)
                           VALUES (1, N'licensed@contoso.com',   1, 1),
                                  (2, N'heavy@contoso.com',      1, 1),
                                  (3, N'light@contoso.com',      1, 1),
                                  (4, N'disabled@contoso.com',   0, 1),
                                  (5, N'inactive@contoso.com',   1, 1);

                       INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);

                       INSERT INTO dbo.teams_user_activity_log
                           (id, [date], user_id, last_activity_date, private_chat_count, team_chat_count,
                            post_messages, reply_messages, meetings_attended_count, meetings_organized_count)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 1, '{snapshot:yyyy-MM-dd}', 10, 10, 0, 0, 5, 5),
                              (2, '{snapshot:yyyy-MM-dd}', 2, '{snapshot:yyyy-MM-dd}', 40, 20, 10, 10, 20, 10),
                              (3, '{snapshot:yyyy-MM-dd}', 3, '{snapshot:yyyy-MM-dd}',  2,  0,  0,  0,  1,  0),
                              (4, '{snapshot:yyyy-MM-dd}', 4, '{snapshot:yyyy-MM-dd}', 90, 90, 90, 90, 90, 90);

                       INSERT INTO dbo.outlook_user_activity_log
                           (id, [date], user_id, last_activity_date, email_send_count, email_receive_count, email_read_count)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 2, '{snapshot:yyyy-MM-dd}', 60, 100, 90),
                              (2, '{snapshot:yyyy-MM-dd}', 3, '{snapshot:yyyy-MM-dd}',  1,   2,   1);

                       INSERT INTO dbo.sharepoint_user_activity_log (id, [date], user_id, last_activity_date, viewed_or_edited)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 2, '{snapshot:yyyy-MM-dd}', 30);

                       INSERT INTO dbo.onedrive_user_activity_log (id, [date], user_id, last_activity_date, viewed_or_edited)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 2, '{snapshot:yyyy-MM-dd}', 25);");

                // The heavy user is already using Copilot Chat without a seat - the strongest signal.
                SeedCopilotInteraction(db, userId: 2, daysAgo: 1, appHost: "Copilot Chat");
                SeedCopilotInteraction(db, userId: 2, daysAgo: 4, appHost: "Copilot Chat");
                SeedCopilotInteraction(db, userId: 1, daysAgo: 1, appHost: "Teams");

                var options = CopilotAdoptionOptions.Default;
                var sql = CopilotAdoptionSql.LicenceOpportunitiesSql(
                    new[] { 1 }, options, includeCopilotAudit: true, includeM365Usage: true);

                var rows = Query<UnlicensedUserSignalRow>(db, sql,
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@m365From", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@m365ReportDate", snapshot),
                    new SqlParameter("@maxRows", 1000));

                var upns = rows.Select(r => r.UserPrincipalName).ToList();
                CollectionAssert.DoesNotContain(upns, "licensed@contoso.com",
                    "A user who already holds a Copilot seat is not a licence opportunity.");
                CollectionAssert.DoesNotContain(upns, "disabled@contoso.com",
                    "A disabled account cannot use a licence, and proposing one would discredit the list.");
                CollectionAssert.DoesNotContain(upns, "inactive@contoso.com",
                    "A user with no activity at all is not a candidate and must not be scanned into the result.");
                CollectionAssert.Contains(upns, "heavy@contoso.com");
                CollectionAssert.Contains(upns, "light@contoso.com");

                var heavy = rows.Single(r => r.UserPrincipalName == "heavy@contoso.com");
                Assert.AreEqual(2, heavy.UnlicensedCopilotInteractions);
                Assert.AreEqual(2, heavy.UnlicensedCopilotActiveDays);
                Assert.AreEqual(80, heavy.TeamsMessages, "40 + 20 chat plus 10 + 10 channel messages.");
                Assert.AreEqual(30, heavy.TeamsMeetings, "20 attended plus 10 organised.");
                Assert.AreEqual(60, heavy.EmailsSent);
                Assert.AreEqual(90, heavy.EmailsRead);
                Assert.AreEqual(55, heavy.FilesViewedOrEdited, "SharePoint and OneDrive are one document signal.");
                Assert.AreEqual("Finance", heavy.Department);

                // The database returned the candidates in its own ranked order. Re-scoring in C# must
                // reproduce that order, which is the guarantee that the SQL selects the right people.
                var scored = rows.Select(r => CopilotAdoptionScoring.ScoreOpportunity(r, options)).ToList();

                CollectionAssert.AreEqual(
                    rows.Select(r => r.UserPrincipalName).ToArray(),
                    scored.OrderByDescending(s => s.OpportunityScore)
                          .ThenBy(s => s.UserId)
                          .Select(s => s.UserPrincipalName)
                          .ToArray(),
                    "The SQL ranking and the C# score must agree - otherwise the report returns the wrong candidates.");

                var heavyScored = scored.Single(s => s.UserPrincipalName == "heavy@contoso.com");
                Assert.IsTrue(heavyScored.Recommended, "A heavy user across every workload is a clear recommendation.");
                Assert.IsFalse(
                    scored.Single(s => s.UserPrincipalName == "light@contoso.com").Recommended,
                    "A barely-active user must not be recommended for a paid seat.");
            }
        }

        [TestMethod]
        public void OpportunitiesQuery_FindsUsersWhoWereNotActiveOnTheLatestReportDate()
        {
            // The regression this covers: dbo.teams_user_activity_log and friends are Graph's DAILY
            // user-detail reports, which return only the users who did something on that one day. The
            // query used to seek a single [date], so the candidate list was "whoever happened to be
            // active on the most recent settled report date" - a snapshot landing on a Saturday emptied
            // the tab entirely, and anyone on leave that day was invisible however heavy a user they
            // normally are. Reported as "despite there being other users, there's nothing in this
            // screen" against a tenant whose newest Teams report date held exactly one row.
            using (var db = ScratchDatabase.Create("CopilotAdoptOppWindow"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateM365UsageTables(db);

                var snapshot = DateTime.UtcNow.Date.AddDays(-3);
                var earlier = snapshot.AddDays(-10);
                var alsoEarlier = snapshot.AddDays(-11);

                db.Execute(
                    $@"INSERT INTO dbo.license_types (id, name, sku_id)
                           VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');

                       INSERT INTO dbo.users (id, user_name, account_enabled)
                           VALUES (1, N'onlatestday@contoso.com', 1),
                                  (2, N'onleave@contoso.com', 1);

                       -- Only user 1 appears on the newest report date. User 2 was active earlier in
                       -- the window, across two days, and must still be ranked.
                       INSERT INTO dbo.teams_user_activity_log
                           (id, [date], user_id, last_activity_date, private_chat_count, team_chat_count,
                            post_messages, reply_messages, meetings_attended_count, meetings_organized_count)
                       VALUES (1, '{snapshot:yyyy-MM-dd}',     1, '{snapshot:yyyy-MM-dd}',     10, 0, 0, 0, 0, 0),
                              (2, '{earlier:yyyy-MM-dd}',      2, '{earlier:yyyy-MM-dd}',      30, 0, 0, 0, 4, 0),
                              (3, '{alsoEarlier:yyyy-MM-dd}',  2, '{alsoEarlier:yyyy-MM-dd}',  50, 0, 0, 0, 2, 0);");

                var rows = Query<UnlicensedUserSignalRow>(
                    db,
                    CopilotAdoptionSql.LicenceOpportunitiesSql(
                        new[] { 1 }, CopilotAdoptionOptions.Default, includeCopilotAudit: false, includeM365Usage: true),
                    new SqlParameter("@m365From", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@m365ReportDate", snapshot),
                    new SqlParameter("@maxRows", 1000));

                CollectionAssert.AreEquivalent(
                    new[] { "onlatestday@contoso.com", "onleave@contoso.com" },
                    rows.Select(r => r.UserPrincipalName).ToList(),
                    "Every unlicensed user active anywhere in the period is a candidate, not only those "
                    + "who appeared in the single most recent daily report.");

                // Averaged per ACTIVE day, not per calendar day: the targets describe what a heavy user
                // does on a working day, so weekends and leave must not dilute the figure.
                var onLeave = rows.Single(r => r.UserPrincipalName == "onleave@contoso.com");
                Assert.AreEqual(40, onLeave.TeamsMessages, "(30 + 50) messages over the 2 days they were active.");
                Assert.AreEqual(3, onLeave.TeamsMeetings, "(4 + 2) meetings over the 2 days they were active.");
                Assert.AreEqual(earlier, onLeave.LastM365ActivityUtc, "The most recent activity date in the period.");

                // The Cowork estimate's figures for people without a seat: the same division, unrounded,
                // and split the way a seat holder's are - organised apart from attended.
                Assert.AreEqual(0d, onLeave.MeetingsOrganisedPerActiveDay, 1e-9);
                Assert.AreEqual(3d, onLeave.MeetingsAttendedPerActiveDay, 1e-9);
                Assert.AreEqual(40d, onLeave.ChatAndChannelMessagesPerActiveDay, 1e-9);

                var onLatest = rows.Single(r => r.UserPrincipalName == "onlatestday@contoso.com");
                Assert.AreEqual(10, onLatest.TeamsMessages, "A single active day still reports that day's figure.");
            }
        }

        [TestMethod]
        public void OpportunitiesQuery_CarriesTheCoworkWorkUnrounded_WithoutMovingTheRoundedFigures()
        {
            using (var db = ScratchDatabase.Create("CopilotAdoptOppCowork"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateM365UsageTables(db);

                var day1 = DateTime.UtcNow.Date.AddDays(-5);
                var day2 = DateTime.UtcNow.Date.AddDays(-4);

                db.Execute(
                    $@"INSERT INTO dbo.license_types (id, name, sku_id)
                           VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                       INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, N'candidate@contoso.com', 1);

                       -- One meeting organised over two active days: 0.5 a day, which rounds to 0 or 1.
                       INSERT INTO dbo.teams_user_activity_log
                           (id, [date], user_id, last_activity_date, private_chat_count, team_chat_count,
                            post_messages, reply_messages, meetings_attended_count, meetings_organized_count)
                       VALUES (1, '{day1:yyyy-MM-dd}', 1, '{day1:yyyy-MM-dd}', 3, 4, 1, 1, 2, 1),
                              (2, '{day2:yyyy-MM-dd}', 1, '{day2:yyyy-MM-dd}', 0, 2, 0, 1, 1, 0);

                       INSERT INTO dbo.outlook_user_activity_log
                           (id, [date], user_id, last_activity_date, email_send_count, email_receive_count, email_read_count)
                       VALUES (1, '{day1:yyyy-MM-dd}', 1, '{day1:yyyy-MM-dd}', 3, 10, 4),
                              (2, '{day2:yyyy-MM-dd}', 1, '{day2:yyyy-MM-dd}', 0, 10, 5);

                       INSERT INTO dbo.sharepoint_user_activity_log (id, [date], user_id, last_activity_date, viewed_or_edited)
                       VALUES (1, '{day1:yyyy-MM-dd}', 1, '{day1:yyyy-MM-dd}', 5);");

                var row = Query<UnlicensedUserSignalRow>(
                    db,
                    CopilotAdoptionSql.LicenceOpportunitiesSql(
                        new[] { 1 }, CopilotAdoptionOptions.Default, includeCopilotAudit: false, includeM365Usage: true),
                    new SqlParameter("@m365From", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@maxRows", 1000)).Single();

                // The licence score's figures, rounded exactly as before.
                Assert.AreEqual(6, row.TeamsMessages, "(3+4+1+1) + (0+2+0+1) = 12 messages over 2 active days.");
                Assert.AreEqual(2, row.TeamsMeetings, "(2+1 + 1+0) = 4 meetings over 2 days.");
                Assert.AreEqual(2, row.EmailsSent, "3 sent over 2 days, 1.5 rounded.");
                Assert.AreEqual(5, row.FilesViewedOrEdited, "5 files on the 1 day with file activity.");

                // The Cowork estimate's figures, unrounded.
                Assert.AreEqual(0.5, row.MeetingsOrganisedPerActiveDay, 1e-9, "1 organised over 2 days.");
                Assert.AreEqual(1.5, row.MeetingsAttendedPerActiveDay, 1e-9, "3 attended over 2 days.");
                Assert.AreEqual(4.5, row.ChatAndChannelMessagesPerActiveDay, 1e-9, "Chat plus channel, less the posts and replies channel messages contain: (3+4 + 0+2) over 2 days.");
                Assert.AreEqual(1.5, row.EmailsSentPerActiveDay, 1e-9);
                Assert.AreEqual(5d, row.FilesPerActiveDay, 1e-9);

                var scored = CopilotAdoptionScoring.ScoreOpportunity(row, CopilotAdoptionOptions.Default);
                Assert.AreEqual(0.5, scored.MeetingsOrganisedPerActiveDay, 1e-9, "The scored row keeps them for the estimate.");
            }
        }

        [TestMethod]
        public void OpportunitiesQuery_WorksWithoutTheMicrosoft365UsageReports()
        {
            // A deployment that imports only the Copilot audit log must still be able to find the
            // people already using Copilot Chat without a seat - the highest-value candidates.
            using (var db = ScratchDatabase.Create("CopilotAdoptOppNoUsage"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);

                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, account_enabled)
                          VALUES (1, N'chatuser@contoso.com', 1);");

                SeedCopilotInteraction(db, userId: 1, daysAgo: 2, appHost: "Copilot Chat");

                var rows = Query<UnlicensedUserSignalRow>(
                    db,
                    CopilotAdoptionSql.LicenceOpportunitiesSql(
                        new[] { 1 }, CopilotAdoptionOptions.Default, includeCopilotAudit: true, includeM365Usage: false),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual(1, rows.Count);
                Assert.AreEqual(1, rows[0].UnlicensedCopilotInteractions);
                Assert.AreEqual(0, rows[0].TeamsMessages, "The Microsoft 365 columns must still materialise, as zero.");
                Assert.IsNull(rows[0].LastM365ActivityUtc);
            }
        }

        #endregion

        #region Charts and lookups

        [TestMethod]
        public void CoworkReadinessQuery_JoinsWorkloadToSeatHoldersAndAgreesWithTheCsharpScore()
        {
            // The whole point of this query is joining the four Microsoft 365 daily workload tables to
            // Copilot SEAT HOLDERS - something no other query in the product does. If any of those joins
            // is wrong the Cowork tab silently reports a coordination load of zero for everybody, which
            // reads as "nobody is a candidate" rather than as a fault.
            using (var db = ScratchDatabase.Create("CopilotAdoptCowork"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateM365UsageTables(db);

                var snapshot = DateTime.UtcNow.Date.AddDays(-3);

                db.Execute(
                    $@"INSERT INTO dbo.user_departments (id, name) VALUES (1, N'Operations');
                       INSERT INTO dbo.license_types (id, name, sku_id)
                           VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');

                       INSERT INTO dbo.users (id, user_name, account_enabled, department_id)
                           VALUES (1, N'established@contoso.com', 1, 1),
                                  (2, N'prime@contoso.com',       1, 1),
                                  (3, N'quiet@contoso.com',       1, 1),
                                  (4, N'unlicensed@contoso.com',  1, 1),
                                  (5, N'guest_contoso.com#EXT#@fabrikam.onmicrosoft.com', 1, 1);

                       -- Everyone except the unlicensed user holds a seat, including the guest: a guest
                       -- holding a seat is a real (if odd) state, and the query must drop it from the
                       -- list because a guest cannot be put in a Cowork spending policy.
                       INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                           VALUES (1, 1, 1), (2, 2, 1), (3, 3, 1), (4, 5, 1);

                       INSERT INTO dbo.teams_user_activity_log
                           (id, [date], user_id, last_activity_date, private_chat_count, team_chat_count,
                            post_messages, reply_messages, meetings_attended_count, meetings_organized_count)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 2, '{snapshot:yyyy-MM-dd}', 40, 20, 10, 10, 20, 10),
                              (2, '{snapshot:yyyy-MM-dd}', 3, '{snapshot:yyyy-MM-dd}',  2,  0,  0,  0,  1,  0),
                              (3, '{snapshot:yyyy-MM-dd}', 4, '{snapshot:yyyy-MM-dd}', 99, 99, 99, 99, 99, 99);

                       INSERT INTO dbo.outlook_user_activity_log
                           (id, [date], user_id, last_activity_date, email_send_count, email_receive_count, email_read_count)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 2, '{snapshot:yyyy-MM-dd}', 60, 100, 90);

                       INSERT INTO dbo.sharepoint_user_activity_log (id, [date], user_id, last_activity_date, viewed_or_edited)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 2, '{snapshot:yyyy-MM-dd}', 30);

                       INSERT INTO dbo.onedrive_user_activity_log (id, [date], user_id, last_activity_date, viewed_or_edited)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 2, '{snapshot:yyyy-MM-dd}', 25);

                       INSERT INTO dbo.copilot_agents (id, name, agent_id)
                           VALUES (1, N'Copilot Cowork', N'Copilot.M365Copilot.CoworkChat');");

                // Cowork use on three separate days - the habit, not one long afternoon.
                SeedCopilotInteraction(db, userId: 1, daysAgo: 2, appHost: "cowork");
                SeedCopilotInteraction(db, userId: 1, daysAgo: 4, appHost: "cowork");
                SeedCopilotInteraction(db, userId: 1, daysAgo: 6, appHost: "cowork", agentId: 1);
                // Ordinary Copilot use must NOT count as Cowork.
                SeedCopilotInteraction(db, userId: 2, daysAgo: 2, appHost: "Teams");

                var options = CopilotAdoptionOptions.Default;
                var sql = CopilotAdoptionSql.CoworkReadinessSql(
                    new[] { 1 }, new[] { 1 }, options, includeCopilotAudit: true, includeM365Usage: true);

                var rows = Query<CoworkReadinessSignalRow>(db, sql,
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@m365From", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@m365ReportDate", snapshot),
                    new SqlParameter("@maxRows", 1000));

                var upns = rows.Select(r => r.UserPrincipalName).ToList();
                CollectionAssert.Contains(upns, "established@contoso.com");
                CollectionAssert.Contains(upns, "prime@contoso.com");
                CollectionAssert.Contains(upns, "quiet@contoso.com",
                    "A seat holder with a light workload still belongs on the list - they are a seat "
                    + "being paid for, and the tab has to be able to report that Cowork is not indicated.");
                Assert.IsFalse(upns.Any(u => u.StartsWith("unlicensed")),
                    "Cowork needs a Copilot licence as a prerequisite, so an unlicensed user cannot be a candidate.");
                Assert.IsFalse(upns.Any(u => u.Contains("#EXT#")),
                    "A guest cannot be put in a Cowork spending policy, so proposing one would discredit the list.");

                var prime = rows.Single(r => r.UserPrincipalName == "prime@contoso.com");
                Assert.AreEqual(80, prime.TeamsMessages, "40 + 20 chat plus 10 + 10 channel messages.");
                Assert.AreEqual(30, prime.TeamsMeetings, "20 attended plus 10 organised.");
                Assert.AreEqual(60, prime.EmailsSent);
                Assert.AreEqual(90, prime.EmailsRead);
                Assert.AreEqual(55, prime.FilesViewedOrEdited, "SharePoint and OneDrive are one document signal.");
                Assert.AreEqual("Operations", prime.Department);
                Assert.AreEqual(0, prime.CoworkInteractions, "Ordinary Copilot use is not Cowork use.");

                // The Cowork estimate's volumes, one per kind of work it could take on.
                Assert.AreEqual(10d, prime.MeetingsOrganisedPerActiveDay);
                Assert.AreEqual(20d, prime.MeetingsAttendedPerActiveDay);
                Assert.AreEqual(60d, prime.ChatAndChannelMessagesPerActiveDay,
                    "40 chat + 20 channel. Channel messages already include the 10 posts and 10 replies, so "
                    + "adding those again would count them twice.");
                Assert.AreEqual(60d, prime.EmailsSentPerActiveDay);
                Assert.AreEqual(55d, prime.FilesPerActiveDay);

                var established = rows.Single(r => r.UserPrincipalName == "established@contoso.com");
                Assert.AreEqual(3, established.CoworkInteractions);
                Assert.AreEqual(3, established.CoworkActiveDays,
                    "Active DAYS is what the 'regular use' verdict rests on, not the interaction count.");
                Assert.IsTrue(established.LastCoworkInteractionUtc.HasValue);

                // The database ranks by coordination load so a large tenant is not pulled into memory;
                // the published score is always recomputed in C#. Assert the two agree on who is heaviest.
                var scored = rows
                    .Select(r => CopilotAdoptionScoring.ScoreCoworkReadiness(r, options))
                    .ToList();

                var heaviest = scored.OrderByDescending(s => s.CoordinationLoadScore).First();
                Assert.AreEqual("prime@contoso.com", heaviest.UserPrincipalName,
                    "The SQL ranking and the C# score must agree about who carries the most delegable work.");

                Assert.AreEqual(CopilotAdoptionScoring.CoworkTiers.Established,
                    scored.Single(s => s.UserPrincipalName == "established@contoso.com").Tier);
                Assert.AreEqual(CopilotAdoptionScoring.CoworkTiers.NotIndicated,
                    scored.Single(s => s.UserPrincipalName == "quiet@contoso.com").Tier);
            }
        }

        [TestMethod]
        public void CoworkReadinessQuery_KeepsTheEstimatesVolumesUnrounded()
        {
            // The coordination-load figures are rounded to whole numbers per active day, which a 0-100
            // score shrugs off. A volume cannot: someone organising two meetings a week averages 0.4 a
            // day, and rounding modelled them - and, across a cohort, most of the meetings organised - as
            // none. The Cowork estimate's volumes must come back as they are.
            using (var db = ScratchDatabase.Create("CopilotAdoptCoworkExact"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateM365UsageTables(db);

                var snapshot = DateTime.UtcNow.Date.AddDays(-3);
                var earlier = snapshot.AddDays(-1);

                db.Execute(
                    $@"INSERT INTO dbo.license_types (id, name, sku_id)
                           VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                       INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, N'a@contoso.com', 1);
                       INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);

                       INSERT INTO dbo.teams_user_activity_log
                           (id, [date], user_id, last_activity_date, private_chat_count, team_chat_count,
                            post_messages, reply_messages, meetings_attended_count, meetings_organized_count)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 1, '{snapshot:yyyy-MM-dd}', 3, 0, 0, 0, 1, 1),
                              (2, '{earlier:yyyy-MM-dd}',  1, '{earlier:yyyy-MM-dd}',  2, 0, 0, 0, 2, 0);

                       INSERT INTO dbo.outlook_user_activity_log
                           (id, [date], user_id, last_activity_date, email_send_count, email_receive_count, email_read_count)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 1, '{snapshot:yyyy-MM-dd}', 3, 0, 0),
                              (2, '{earlier:yyyy-MM-dd}',  1, '{earlier:yyyy-MM-dd}',  4, 0, 0);

                       -- One day in SharePoint, another in OneDrive: two active days of document work.
                       INSERT INTO dbo.sharepoint_user_activity_log (id, [date], user_id, last_activity_date, viewed_or_edited)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 1, '{snapshot:yyyy-MM-dd}', 1);
                       INSERT INTO dbo.onedrive_user_activity_log (id, [date], user_id, last_activity_date, viewed_or_edited)
                       VALUES (1, '{earlier:yyyy-MM-dd}', 1, '{earlier:yyyy-MM-dd}', 2);");

                var sql = CopilotAdoptionSql.CoworkReadinessSql(
                    new[] { 1 }, new int[0], CopilotAdoptionOptions.Default,
                    includeCopilotAudit: false, includeM365Usage: true);

                var row = Query<CoworkReadinessSignalRow>(db, sql,
                    new SqlParameter("@m365From", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@m365ReportDate", snapshot),
                    new SqlParameter("@maxRows", 1000)).Single();

                Assert.AreEqual(0.5d, row.MeetingsOrganisedPerActiveDay, "One meeting organised over two active days.");
                Assert.AreEqual(1.5d, row.MeetingsAttendedPerActiveDay);
                Assert.AreEqual(2.5d, row.ChatAndChannelMessagesPerActiveDay);
                Assert.AreEqual(3.5d, row.EmailsSentPerActiveDay);
                Assert.AreEqual(1.5d, row.FilesPerActiveDay, "Three files over the two days either product was used.");

                // The rounded figures beside them are unchanged - the load score still reads those.
                Assert.AreEqual(4, row.EmailsSent, "3.5 a day rounds half away from zero, as it always has.");
            }
        }

        [TestMethod]
        public void CoworkReadinessQuery_DegradesWhenTheUsageReportsAreMissing()
        {
            // A brand-new installation has the Copilot audit import running long before the Microsoft 365
            // usage reports have landed. The query must still parse and run - with the workload CTEs
            // omitted entirely rather than joined against an absent snapshot.
            using (var db = ScratchDatabase.Create("CopilotAdoptCoworkNoM365"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);

                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, N'a@contoso.com', 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);");

                SeedCopilotInteraction(db, userId: 1, daysAgo: 2, appHost: "cowork");

                var sql = CopilotAdoptionSql.CoworkReadinessSql(
                    new[] { 1 }, new int[0], CopilotAdoptionOptions.Default,
                    includeCopilotAudit: true, includeM365Usage: false);

                var rows = Query<CoworkReadinessSignalRow>(db, sql,
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual(1, rows.Count);
                Assert.AreEqual(1, rows[0].CoworkInteractions,
                    "Cowork use is still observable from the audit log without the usage reports.");
                Assert.AreEqual(0, rows[0].TeamsMeetings, "Coordination load collapses to zero, not to an error.");
            }
        }

        /// <summary>
        /// Issue #699 (R3-13). A Cowork agent turn in Microsoft 365 Copilot is two audit records that both carry the
        /// Cowork agent id; the runtime's one is listed in copilot_chat_duplicates. Cowork interactions and active days
        /// count the turn once, like every other interaction count, while distinct Cowork turns still all count.
        /// </summary>
        [TestMethod]
        public void CoworkReadinessQuery_CountsAPairedCoworkTurnOnce()
        {
            using (var db = ScratchDatabase.Create("CopilotAdoptCoworkPairs"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);

                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, account_enabled)
                          VALUES (1, N'paired@contoso.com', 1), (2, N'unpaired@contoso.com', 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1), (2, 2, 1);
                      INSERT INTO dbo.copilot_agents (id, name, agent_id)
                          VALUES (1, N'Copilot Cowork', N'Copilot.M365Copilot.CoworkChat');");

                // User 1: one paired agent turn on its own day (counts once), plus a Cowork-app turn on another day.
                var pairedDay = DateTime.UtcNow.Date.AddDays(-3).AddHours(9);
                var runtime = SeedCopilotInteractionAtReturningId(db, 1, pairedDay, "m365copilot", agentId: 1);
                var client = SeedCopilotInteractionAtReturningId(db, 1, pairedDay.AddSeconds(5), "Office", agentId: 1);
                MarkDuplicate(db, runtime, client, 1);
                SeedCopilotInteractionAt(db, 1, DateTime.UtcNow.Date.AddDays(-5).AddHours(9), "cowork");

                // User 2: the same two agent records with no pairing are two separate turns, and both still count.
                SeedCopilotInteractionAt(db, 2, pairedDay, "m365copilot", agentId: 1);
                SeedCopilotInteractionAt(db, 2, pairedDay.AddSeconds(5), "Office", agentId: 1);

                var sql = CopilotAdoptionSql.CoworkReadinessSql(
                    new[] { 1 }, new[] { 1 }, CopilotAdoptionOptions.Default,
                    includeCopilotAudit: true, includeM365Usage: false);

                var rows = Query<CoworkReadinessSignalRow>(db, sql,
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@maxRows", 1000));

                var paired = rows.Single(r => r.UserPrincipalName == "paired@contoso.com");
                Assert.AreEqual(2, paired.CoworkInteractions,
                    "The paired agent turn counts once (not twice), plus the separate Cowork-app turn.");
                Assert.AreEqual(2, paired.CoworkActiveDays);

                var unpaired = rows.Single(r => r.UserPrincipalName == "unpaired@contoso.com");
                Assert.AreEqual(2, unpaired.CoworkInteractions, "Records that are not paired are distinct turns.");
                Assert.AreEqual(1, unpaired.CoworkActiveDays);
            }
        }

        [TestMethod]
        public void CoworkReadinessQuery_RunsWithoutTheCopilotAuditImport()
        {
            // The mirror case: the usage reports are present but the audit import has nothing. Existing
            // Cowork use is then unobservable, and its columns must collapse to zero rather than joining
            // a CTE that was never declared.
            using (var db = ScratchDatabase.Create("CopilotAdoptCoworkNoAudit"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateM365UsageTables(db);

                var snapshot = DateTime.UtcNow.Date.AddDays(-3);

                db.Execute(
                    $@"INSERT INTO dbo.license_types (id, name, sku_id)
                           VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                       INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, N'a@contoso.com', 1);
                       INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);
                       INSERT INTO dbo.teams_user_activity_log
                           (id, [date], user_id, last_activity_date, private_chat_count, team_chat_count,
                            post_messages, reply_messages, meetings_attended_count, meetings_organized_count)
                       VALUES (1, '{snapshot:yyyy-MM-dd}', 1, '{snapshot:yyyy-MM-dd}', 10, 10, 5, 5, 4, 2);");

                var sql = CopilotAdoptionSql.CoworkReadinessSql(
                    new[] { 1 }, new int[0], CopilotAdoptionOptions.Default,
                    includeCopilotAudit: false, includeM365Usage: true);

                var rows = Query<CoworkReadinessSignalRow>(db, sql,
                    new SqlParameter("@m365From", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@m365ReportDate", snapshot),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual(1, rows.Count);
                Assert.AreEqual(0, rows[0].CoworkInteractions);
                Assert.AreEqual(0, rows[0].CoworkActiveDays);
                Assert.IsNull(rows[0].LastCoworkInteractionUtc);
                Assert.AreEqual(6, rows[0].TeamsMeetings, "4 attended plus 2 organised.");
            }
        }

        [TestMethod]
        public void CoworkReadinessQuery_PreservesNonLatinMetadata()
        {
            // Department is free text from a customer tenant and routinely non-Latin. The scratch tables
            // declare the SAME column types as production (see CreateUserTables) so this assertion
            // actually crosses the encoding boundary rather than being self-fulfilling.
            using (var db = ScratchDatabase.Create("CopilotAdoptCoworkUni"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);

                db.Execute(
                    @"INSERT INTO dbo.user_departments (id, name) VALUES (1, N'Πωλήσεις');
                      INSERT INTO dbo.user_job_titles (id, name) VALUES (1, N'Διευθυντής');
                      INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, account_enabled, department_id, job_title_id)
                          VALUES (1, N'a@contoso.com', 1, 1, 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);");

                SeedCopilotInteraction(db, userId: 1, daysAgo: 2, appHost: "cowork");

                var sql = CopilotAdoptionSql.CoworkReadinessSql(
                    new[] { 1 }, new int[0], CopilotAdoptionOptions.Default,
                    includeCopilotAudit: true, includeM365Usage: false);

                var rows = Query<CoworkReadinessSignalRow>(db, sql,
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual("Πωλήσεις", rows[0].Department);
                Assert.AreEqual("Διευθυντής", rows[0].JobTitle);
            }
        }

        [TestMethod]
        public void CoworkCreditQueries_AreSkippedWhenTheAgentCostTablesDoNotExist()
        {
            // The credit figures come from a SEPARATE, optional import whose tables a database predating
            // the agent-cost migration does not have. Without the probe, every Cowork analysis on such a
            // database raised "Invalid object name" as a warning - which reads as a fault rather than as
            // an import that was never switched on, and a page whose warnings cry wolf stops being read.
            using (var db = ScratchDatabase.Create("CopilotAdoptCoworkNoCredits"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);

                var probe = Query<CopilotAdoptionService.IntValueRow>(db, CopilotAdoptionSql.HasCreditTablesSql);

                Assert.AreEqual(1, probe.Count);
                Assert.AreEqual(0, probe[0].Value,
                    "The probe must report the credit tables as absent so the queries are skipped entirely.");
            }
        }

        [TestMethod]
        public void CoworkCreditQueries_RunAgainstTheRealAgentCostSchema()
        {
            // The mirror case: the tables exist, so both credit queries must bind against their real
            // column names. These are hand-written SQL, so a typo is a broken panel in a customer browser.
            using (var db = ScratchDatabase.Create("CopilotAdoptCoworkCredits"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateAgentCostTables(db);

                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, account_enabled)
                          VALUES (1, N'spender@contoso.com', 1), (2, N'nospend@contoso.com', 1),
                                 (3, N'nettozero@contoso.com', 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                          VALUES (1, 1, 1), (2, 2, 1), (3, 3, 1);

                      INSERT INTO dbo.copilot_studio_credit_user_daily
                          (id, usage_date, entra_object_id, user_id, billed_credits, dimension_hash, imported_utc)
                      VALUES (1, DATEADD(day, -2, GETUTCDATE()), N'obj-1', 1, 12.5, N'h1', GETUTCDATE()),
                             (2, DATEADD(day, -3, GETUTCDATE()), N'obj-1', 1,  7.5, N'h2', GETUTCDATE()),
                             -- An unresolved row: real, but not attributable to a person.
                             (3, DATEADD(day, -2, GETUTCDATE()), N'obj-9', NULL, 99.0, N'h3', GETUTCDATE()),
                             -- Imported rows that net to exactly zero. This user IS attributable and their
                             -- answer is 0, which is a different statement from having no data at all.
                             (4, DATEADD(day, -2, GETUTCDATE()), N'obj-3', 3,  5.0, N'h4', GETUTCDATE()),
                             (5, DATEADD(day, -3, GETUTCDATE()), N'obj-3', 3, -5.0, N'h5', GETUTCDATE());

                      INSERT INTO dbo.copilot_studio_credit_capacity
                          (id, snapshot_utc, entitled, consumed, available, status)
                      VALUES (1, DATEADD(day, -5, GETUTCDATE()), 1000, 100, 900, N'WithinCapacity'),
                             (2, DATEADD(day, -1, GETUTCDATE()), 2000, 400, 1600, N'WithinCapacity');");

                var probe = Query<CopilotAdoptionService.IntValueRow>(db, CopilotAdoptionSql.HasCreditTablesSql);
                Assert.AreEqual(1, probe[0].Value);

                var credits = Query<CopilotAdoptionService.UserCreditRow>(
                    db, CopilotAdoptionSql.CoworkUserCreditsSql(new[] { 1 }),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)));

                Assert.AreEqual(2, credits.Count,
                    "The spender and the net-zero user are both attributable. The seat holder with NO rows "
                    + "must be ABSENT so the UI can render 'not attributable' rather than a zero.");

                var spender = credits.Single(c => c.UserId == 1);
                Assert.AreEqual(20m, spender.BilledCredits, "12.5 + 7.5 across the two days.");

                // Regression guard. An earlier revision ended this query with HAVING SUM(...) > 0, which
                // dropped this user and made the UI say "not attributable" about someone the importer had
                // measured and found to be zero. "We do not know" and "it is nothing" are different claims,
                // and the whole credit section of this tab is built on keeping them apart.
                var netZero = credits.SingleOrDefault(c => c.UserId == 3);
                Assert.IsNotNull(netZero,
                    "A seat holder whose imported rows total zero must be RETURNED as zero, not filtered "
                    + "out into the same bucket as a user the importer never saw.");
                Assert.AreEqual(0m, netZero.BilledCredits);

                Assert.IsFalse(credits.Any(c => c.UserId == 2),
                    "The seat holder with no imported rows at all stays absent.");

                var capacity = Query<CopilotAdoptionService.CreditCapacityRow>(
                    db, CopilotAdoptionSql.CoworkCreditCapacitySql);

                Assert.AreEqual(1, capacity.Count, "Only the latest snapshot - it is a point-in-time total.");
                Assert.AreEqual(2000m, capacity[0].Entitled);
                Assert.AreEqual(1600m, capacity[0].AvailableCredits);
                Assert.AreEqual("WithinCapacity", capacity[0].Status);
            }
        }

        [TestMethod]
        public void LicenceTypesQuery_ReturnsPurchasedCapacityAndKeepsMissingInventoryUnknown()
        {
            using (var db = ScratchDatabase.Create("CopilotLicenceTypesCapacity"))
            {
                CreateUserTables(db);
                db.Execute(
                    @"INSERT INTO dbo.license_types
                          (id, name, sku_id, prepaid_enabled_units, prepaid_warning_units, prepaid_suspended_units, subscribed_sku_refreshed_utc)
                      VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot', 10, 2, 1, '2026-09-01T00:00:00'),
                             (2, N'Microsoft Copilot for Microsoft 365 EDU', N'Microsoft_365_Copilot_EDU', NULL, NULL, NULL, NULL);
                      INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, 'a@contoso.com', 1), (2, 'b@contoso.com', 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id)
                          VALUES (1, 1, 1), (2, 2, 1);");

                var rows = Query<LicenceTypeRow>(db, CopilotAdoptionSql.LicenceTypesSql);

                var known = rows.Single(r => r.Id == 1);
                Assert.AreEqual(2, known.AssignedUsers);
                Assert.AreEqual(13, known.PurchasedUnits, "Enabled, warning and suspended prepaid units all contribute to purchased seats.");
                Assert.AreEqual(new DateTime(2026, 9, 1, 0, 0, 0), known.PurchasedUnitsRefreshedUtc);

                var unknown = rows.Single(r => r.Id == 2);
                Assert.AreEqual(0, unknown.AssignedUsers);
                Assert.IsNull(unknown.PurchasedUnits, "No subscribedSkus snapshot is unknown, not zero.");
                Assert.IsNull(unknown.PurchasedUnitsRefreshedUtc);
            }
        }

        [TestMethod]
        public void SupportingQueries_AllRunAgainstTheRealSchema()
        {
            // These are small, but they are hand-written SQL against real column names, so a typo in
            // any of them is a broken chart that only shows up in a customer's browser.
            using (var db = ScratchDatabase.Create("CopilotAdoptCharts"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateCopilotReportTable(db);
                CreateM365UsageTables(db);
                CreateCopilotImportLogTable(db);

                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, N'a@contoso.com', 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);
                      INSERT INTO dbo.copilot_agents (id, name, agent_id)
                          VALUES (1, N'Copilot Cowork', N'Copilot.M365Copilot.CoworkChat'),
                                 (2, N'Sales helper', N'SPO_1234'),
                                 -- A tenant's OWN agent that happens to have 'Cowork' in its name. Agent
                                 -- display names are customer free text, so matching on them would let a
                                 -- customer promote their own users into the observed-use evidence tiers.
                                 (3, N'Contoso Cowork Helper', N'SPO_9999');");

                SeedCopilotInteraction(db, userId: 1, daysAgo: 7, appHost: "Teams");
                SeedCopilotInteraction(db, userId: 1, daysAgo: 7, appHost: "cowork", agentId: 1);

                var from = DateTime.UtcNow.Date.AddDays(-28);
                var settled = DateTime.UtcNow.Date.AddDays(-3);

                var licenceTypes = Query<LicenceTypeRow>(db, CopilotAdoptionSql.LicenceTypesSql);
                Assert.AreEqual(1, licenceTypes.Count);
                Assert.AreEqual(1, licenceTypes[0].AssignedUsers);
                Assert.IsTrue(CopilotLicenceClassifier.IsCopilotSeat(licenceTypes[0].SkuPartNumber, licenceTypes[0].Name));

                var coworkAgents = Query<CopilotAdoptionService.IntValueRow>(db, CopilotAdoptionSql.CoworkAgentIdsSql);
                CollectionAssert.AreEqual(new[] { 1 }, coworkAgents.Select(a => a.Value).ToArray(),
                    "Cowork audit reconciliation must use the documented first-party prefix only. The ids flow "
                    + "into the observed-use path, so a customer's own agent whose name contains 'Cowork' must "
                    + "not promote its users into evidence tiers or remove them from the candidate list.");

                var seats = Query<CopilotAdoptionService.SeatAssignmentRow>(db, CopilotAdoptionSql.SeatAssignmentsSql(new[] { 1 }));
                Assert.AreEqual(1, seats.Count);
                Assert.AreEqual(1, seats[0].LicenceTypeId);
                Assert.AreEqual("Microsoft_365_Copilot", seats[0].SkuPartNumber);
                Assert.AreEqual("Microsoft Copilot for Microsoft 365", seats[0].LicenceName);

                var byApp = Query<CopilotAdoptionService.CategoryQueryRow>(db,
                    CopilotAdoptionSql.UsageByAppSql(new[] { 1 }),
                    new SqlParameter("@from", from),
                    new SqlParameter("@top", 10));
                Assert.AreEqual(2, byApp.Count, "Teams and Cowork.");

                var trend = Query<CopilotAdoptionService.NamedWeekRow>(db,
                    CopilotAdoptionSql.WeeklyAdoptionTrendSql(new[] { 1 }, new[] { 1 }),
                    new SqlParameter("@trendFrom", DateTime.UtcNow.Date.AddMonths(-6)),
                    new SqlParameter("@trendTo", CopilotAdoptionService.MondayOf(DateTime.UtcNow.Date)));
                Assert.IsTrue(trend.Any(t => t.SeriesName == "Active licensed users"));
                Assert.IsTrue(trend.Any(t => t.SeriesName == "Cowork users"),
                    "The Cowork series must be produced when Cowork interactions exist.");

                // Values, not just presence. Both series are computed in one pass with a conditional
                // COUNT(DISTINCT ...) (#295), so a regression there would still produce two correctly-named
                // series carrying the wrong numbers. This fixture has one user with two interactions in the
                // same week - one Teams, one Cowork - so both series are exactly 1 for that week: the user is
                // counted once despite two interactions, and the Cowork condition selects the same user.
                var activeWeeks = trend.Where(t => t.SeriesName == "Active licensed users").ToList();
                var coworkWeeks = trend.Where(t => t.SeriesName == "Cowork users").ToList();

                Assert.AreEqual(1, activeWeeks.Count, "Both interactions fall in the same week.");
                Assert.AreEqual(1d, activeWeeks[0].Value,
                    "One distinct user, counted once - not once per interaction.");

                Assert.AreEqual(1, coworkWeeks.Count);
                Assert.AreEqual(1d, coworkWeeks[0].Value,
                    "The Cowork conditional count must select the same user.");
                Assert.AreEqual(activeWeeks[0].WeekStart, coworkWeeks[0].WeekStart,
                    "Both series are bucketed from the same rows, so the week must match.");

                var trendCoverage = Query<CopilotAdoptionService.WeekCoverageRow>(db,
                    CopilotAdoptionSql.WeeklyCopilotAuditCoverageSql,
                    new SqlParameter("@trendFrom", DateTime.UtcNow.Date.AddMonths(-6)),
                    new SqlParameter("@trendTo", CopilotAdoptionService.MondayOf(DateTime.UtcNow.Date)));
                Assert.IsTrue(trendCoverage.Any(c => c.WeekStart == activeWeeks[0].WeekStart),
                    "A week with imported Audit.General events must be marked as covered even before #542 period facts exist.");

                var unlicensed = Query<int?>(db,
                    CopilotAdoptionSql.UnlicensedActiveUsersSql(new[] { 1 }),
                    new SqlParameter("@from", from));
                Assert.AreEqual(0, unlicensed.Single(), "The only Copilot user in this fixture holds a seat.");

                var hasAudit = Query<int?>(db, CopilotAdoptionSql.HasCopilotAuditDataSql, new SqlParameter("@from", from), new SqlParameter("@toExclusive", DateTime.UtcNow));
                Assert.AreEqual(1, hasAudit.Single());

                // These two return NULL against an empty table, which must materialise rather than throw.
                Assert.IsNull(Query<DateTime?>(db, CopilotAdoptionSql.LatestCopilotReportDateSql,
                    new SqlParameter("@settled", settled)).Single());
                Assert.IsNull(Query<DateTime?>(db, CopilotAdoptionSql.LatestM365ReportDateSql,
                    new SqlParameter("@settled", settled)).Single());
                Assert.AreEqual(0, Query<int?>(db, CopilotAdoptionSql.CopilotReportObfuscatedSql).Count,
                    "With no import log rows, the anonymisation probe returns nothing rather than failing.");
            }
        }

        [TestMethod]
        public void QueriesSurviveATenantWithNoCopilotLicencesAtAll()
        {
            // "Should we buy Copilot?" is a legitimate use of this tool, so no seats must produce an
            // empty report rather than an IN () syntax error.
            using (var db = ScratchDatabase.Create("CopilotAdoptNoSeats"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateM365UsageTables(db);

                db.Execute(@"INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, N'a@contoso.com', 1);");
                SeedCopilotInteraction(db, userId: 1, daysAgo: 1, appHost: "Copilot Chat");

                var licensed = Query<LicensedUserUsageRow>(
                    db,
                    CopilotAdoptionSql.LicensedUsersSql(new int[0], new int[0], includeCopilotReport: false),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@historyFrom", DateTime.UtcNow.Date.AddDays(-365)),
                    new SqlParameter("@maxRows", 1000));
                Assert.AreEqual(0, licensed.Count);

                var opportunities = Query<UnlicensedUserSignalRow>(
                    db,
                    CopilotAdoptionSql.LicenceOpportunitiesSql(
                        new int[0], CopilotAdoptionOptions.Default, includeCopilotAudit: true, includeM365Usage: false),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual(1, opportunities.Count,
                    "With no seats at all, everyone using Copilot Chat is a licence opportunity.");
            }
        }

        [TestMethod]
        public void AgentAndUnlicensedQueries_ResolveDepartmentsThroughTheLookupTable()
        {
            // These two queries shipped referencing a non-existent `u.department` column. `dbo.users`
            // has `department_id`, an FK to `dbo.user_departments`. Both failed at bind time, and
            // because every query is individually guarded the failure degraded to a warning - so an
            // entire population (unlicensed users) and a whole chart silently went missing rather than
            // the page breaking. Neither builder had any test at all, which is why it shipped.
            using (var db = ScratchDatabase.Create("CopilotAdoptDepartments"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);

                db.Execute(
                    @"INSERT INTO dbo.user_departments (id, name) VALUES (1, N'Finance'), (2, N'Καλημέρα κόσμε');

                      INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');

                      INSERT INTO dbo.users (id, user_name, account_enabled, department_id) VALUES
                          (1, N'seat@contoso.com', 1, 1),
                          (2, N'greek@contoso.com', 1, 2),
                          (3, N'nodept@contoso.com', 1, NULL);

                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1);

                      INSERT INTO dbo.copilot_agents (id, name, agent_id, is_custom_agent)
                          VALUES (1, N'Contoso Expenses Agent', N'Contoso.Expenses', 1);");

                // Licensed user in Finance: two agent interactions on different days, plus one without.
                SeedCopilotInteraction(db, userId: 1, daysAgo: 2, appHost: "Teams", agentId: 1);
                SeedCopilotInteraction(db, userId: 1, daysAgo: 3, appHost: "Word", agentId: 1);
                SeedCopilotInteraction(db, userId: 1, daysAgo: 3, appHost: "Teams");

                // Unlicensed, in the Greek-named department: one agent interaction.
                SeedCopilotInteraction(db, userId: 2, daysAgo: 1, appHost: "Copilot Chat", agentId: 1);

                // Unlicensed, with no department at all - the fallback path.
                SeedCopilotInteraction(db, userId: 3, daysAgo: 1, appHost: "Copilot Chat");

                var from = DateTime.UtcNow.Date.AddDays(-28);

                var byDepartment = Query<CopilotAdoptionService.CategoryQueryRow>(
                    db,
                    CopilotAdoptionSql.AgentUsageByDepartmentSql(),
                    new SqlParameter("@from", from),
                    new SqlParameter("@top", 10),
                    new SqlParameter("@minUsers", 1));

                Assert.AreEqual(2, byDepartment.Count,
                    "Only agent-attributed interactions count, and only two departments produced any.");
                Assert.AreEqual(2d, byDepartment.Single(r => r.Label == "Finance").Value,
                    "Finance ran two agent interactions; its third interaction carried no agent.");
                Assert.AreEqual(1d, byDepartment.Single(r => r.Label == "Καλημέρα κόσμε").Value,
                    "A non-Latin department name must survive the join and the grouping.");

                // The floor counts people, not interactions: Finance's two interactions are one person's.
                Assert.AreEqual(0, Query<CopilotAdoptionService.CategoryQueryRow>(
                        db,
                        CopilotAdoptionSql.AgentUsageByDepartmentSql(),
                        new SqlParameter("@from", from),
                        new SqlParameter("@top", 10),
                        new SqlParameter("@minUsers", 2)).Count,
                    "A department whose agent use is one person's must not be listed.");

                var unlicensed = Query<UnlicensedUsageQueryRow>(
                    db,
                    CopilotAdoptionSql.UnlicensedUsageRowsSql(new[] { 1 }),
                    new SqlParameter("@from", from),
                    new SqlParameter("@maxRows", 1000));

                Assert.AreEqual(2, unlicensed.Count, "The seat holder must be excluded.");

                var greek = unlicensed.Single(r => r.UserId == 2);
                Assert.AreEqual("Καλημέρα κόσμε", greek.Department,
                    "The Department column must map to the property, resolved through user_departments.");
                Assert.AreEqual(1, greek.Interactions);
                Assert.AreEqual(1, greek.ActiveDays);
                Assert.AreEqual(1, greek.AgentsUsed);

                var noDepartment = unlicensed.Single(r => r.UserId == 3);
                Assert.AreEqual(string.Empty, noDepartment.Department,
                    "A user with no department must fall back to blank rather than NULL or an error.");
                Assert.AreEqual(0, noDepartment.AgentsUsed);

                var agents = Query<AgentUsageQueryRow>(
                    db,
                    CopilotAdoptionSql.AgentUsageSql(new[] { 1 }),
                    new SqlParameter("@from", from),
                    new SqlParameter("@historyFrom", DateTime.UtcNow.Date.AddDays(-120)),
                    new SqlParameter("@maxRows", 500));

                Assert.AreEqual(1, agents.Count);
                Assert.AreEqual("Contoso Expenses Agent", agents[0].Name);
                Assert.AreEqual(3, agents[0].Interactions, "Three interactions carried this agent.");
                Assert.AreEqual(3, agents[0].WindowInteractions,
                    "All three fall inside the reporting window here, so the two scopes agree.");
                Assert.AreEqual(2, agents[0].Users, "Two distinct people used it.");
                Assert.AreEqual(1, agents[0].LicensedUsers, "Only one of them holds a seat.");
                Assert.IsTrue(agents[0].IsCustomAgent);

                // The scopes must genuinely differ when the history reaches further back than the
                // window - that separation is what stops the per-user KPI being inflated.
                var narrow = Query<AgentUsageQueryRow>(
                    db,
                    CopilotAdoptionSql.AgentUsageSql(new[] { 1 }),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-2)),
                    new SqlParameter("@historyFrom", DateTime.UtcNow.Date.AddDays(-120)),
                    new SqlParameter("@maxRows", 500));

                Assert.AreEqual(3, narrow[0].Interactions, "History is unchanged by a narrower window.");
                Assert.AreEqual(2, narrow[0].WindowInteractions,
                    "Only the interactions inside the two-day window count towards the period figure.");

                var unlicensedApps = Query<CopilotAdoptionService.CategoryQueryRow>(
                    db,
                    CopilotAdoptionSql.UnlicensedUsageByAppSql(new[] { 1 }),
                    new SqlParameter("@from", from),
                    new SqlParameter("@top", 10));

                Assert.AreEqual(1, unlicensedApps.Count, "Both unlicensed users were in Copilot Chat.");
                Assert.AreEqual("Copilot Chat", unlicensedApps[0].Label);
                Assert.AreEqual(2d, unlicensedApps[0].Value);
            }
        }

        [TestMethod]
        public void TopResourceTypes_RunsAgainstTheRealAccessedResourceSchema()
        {
            // The other builder that had no test. It joins the largest Copilot table through two
            // further hops, so a wrong column name is equally invisible until a customer sees it.
            using (var db = ScratchDatabase.Create("CopilotAdoptResources"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateCopilotResourceTables(db);

                db.Execute(
                    @"INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, N'a@contoso.com', 1);
                      INSERT INTO dbo.copilot_event_accessed_resource_types (id, name)
                          VALUES (1, N'docx'), (2, N'TeamsMeeting');");

                var first = SeedCopilotInteractionReturningId(db, userId: 1, daysAgo: 2, appHost: "Word");
                var second = SeedCopilotInteractionReturningId(db, userId: 1, daysAgo: 3, appHost: "Teams");

                db.Execute(
                    $@"INSERT INTO dbo.copilot_event_accessed_resources (copilot_chat_id, resource_type_id) VALUES
                           ('{first}', 1), ('{first}', 1), ('{second}', 2), ('{second}', NULL);");

                var rows = Query<CopilotAdoptionService.CategoryQueryRow>(
                    db,
                    CopilotAdoptionSql.TopResourceTypesSql(),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@top", 10));

                Assert.AreEqual(3, rows.Count, "docx, TeamsMeeting and the unknown fallback.");
                Assert.AreEqual(2d, rows.Single(r => r.Label == "docx").Value,
                    "One interaction referenced two documents - this counts references, not interactions.");
                Assert.AreEqual(1d, rows.Single(r => r.Label == "TeamsMeeting").Value);
                Assert.AreEqual(1d, rows.Single(r => r.Label == "(unknown)").Value,
                    "A resource with no type must fall back rather than being dropped.");
            }
        }

        /// <summary>
        /// Issue #699. A Microsoft 365 Copilot turn with a Copilot Studio agent is two audit records, the runtime's
        /// one listed in copilot_chat_duplicates; a chat in the Copilot Studio test pane is maker testing. Every
        /// agent figure counts the turn once and leaves maker testing out, and so do the "by app" charts. Maker
        /// testing still counts as Copilot use in a person's interactions and active days.
        /// </summary>
        [TestMethod]
        public void AgentAndAppFigures_CountAPairOnce_AndLeaveOutMakerTesting()
        {
            using (var db = ScratchDatabase.Create("CopilotTurnPairs"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                db.Execute(
                    @"INSERT INTO dbo.license_types (id, name, sku_id)
                          VALUES (1, N'Microsoft Copilot for Microsoft 365', N'Microsoft_365_Copilot');
                      INSERT INTO dbo.users (id, user_name, mail, account_enabled)
                          VALUES (1, N'user@contoso.com', N'user@contoso.com', 1),
                                 (2, N'maker@contoso.com', N'maker@contoso.com', 1);
                      INSERT INTO dbo.user_license_type_lookups (id, user_id, license_type_id) VALUES (1, 1, 1), (2, 2, 1);
                      INSERT INTO dbo.copilot_agents (id, name, agent_id)
                          VALUES (1, N'Contoso Helpdesk', N'11111111-1111-1111-1111-111111111111');");

                var turn = DateTime.UtcNow.Date.AddDays(-2).AddHours(9);
                var runtime = SeedCopilotInteractionAtReturningId(db, 1, turn, "m365copilot", agentId: 1);
                var client = SeedCopilotInteractionAtReturningId(db, 1, turn.AddSeconds(5), "Office", agentId: 1);
                MarkDuplicate(db, runtime, client, 1);
                SeedCopilotInteractionAt(db, 1, turn.AddHours(1), "Word");
                SeedCopilotInteractionAt(db, 2, turn, "Copilot Studio", agentId: 1);
                SeedCopilotInteractionAt(db, 2, turn.AddMinutes(1), "Copilot Studio", agentId: 1);

                var window = new[]
                {
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@historyFrom", DateTime.UtcNow.Date.AddDays(-365)),
                    new SqlParameter("@maxRows", 1000),
                };

                var agent = Query<AgentUsageQueryRow>(db, CopilotAdoptionSql.AgentUsageSql(new[] { 1 }), Clone(window)).Single();
                Assert.AreEqual(1, agent.Interactions, "One turn, two audit records; the maker's test-pane chats are not agent use.");
                Assert.AreEqual(1, agent.WindowInteractions);
                Assert.AreEqual(1, agent.Users, "The maker is not an agent user.");
                Assert.AreEqual(1, agent.AppsUsed, "'Office' only: not 'm365copilot' as well, and not 'Copilot Studio'.");

                var agentUsers = Query<AgentUserRow>(db, CopilotAdoptionSql.AgentUsersSql(new[] { 1 }), Clone(window));
                Assert.AreEqual(1, agentUsers.Single().UserId);
                Assert.AreEqual(1, agentUsers.Single().Interactions);
                Assert.AreEqual(1, agentUsers.Single().AgentsUsed);

                var byApp = Query<CopilotAdoptionService.CategoryQueryRow>(db, CopilotAdoptionSql.UsageByAppSql(new[] { 1 }),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)), new SqlParameter("@top", 10));
                CollectionAssert.AreEquivalent(new[] { "Office", "Word" }, byApp.Select(r => r.Label).ToList(),
                    "The pair is one interaction in Office, and maker testing is not where people use Copilot.");
                Assert.IsTrue(byApp.All(r => r.Value == 1d));

                var licensed = Query<LicensedUserUsageRow>(db, CopilotAdoptionSql.LicensedUsersSql(new[] { 1 }, new int[0], includeCopilotReport: false), Clone(window));
                var user = licensed.Single(r => r.UserId == 1);
                Assert.AreEqual(2, user.Interactions, "The agent turn and the Word interaction.");
                Assert.AreEqual(2, user.AppsUsed, "Office and Word.");
                Assert.AreEqual(1, user.AgentsUsed);
                var maker = licensed.Single(r => r.UserId == 2);
                Assert.AreEqual(2, maker.Interactions, "Maker testing is still Copilot use...");
                Assert.AreEqual(0, maker.AgentsUsed, "...but it is not using an agent.");

                var trend = Query<CopilotAdoptionService.NamedWeekRow>(db, CopilotAdoptionSql.WeeklyAdoptionTrendSql(new[] { 1 }, new int[0]),
                    new SqlParameter("@trendFrom", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@trendTo", DateTime.UtcNow.Date.AddDays(1)));
                Assert.AreEqual(4d, trend.Where(r => r.SeriesName == "Licensed interactions").Sum(r => r.Value),
                    "The pair, the Word interaction and two test-pane chats.");
                Assert.AreEqual(1d, trend.Where(r => r.SeriesName == "Agent users").Sum(r => r.Value),
                    "The maker is not an agent user.");

                var reach = Query<AgentReachRow>(db, CopilotAdoptionSql.AgentReachSql(),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@toExclusive", DateTime.UtcNow.Date.AddDays(1)),
                    new SqlParameter("@maxRows", CopilotAdoptionSql.MaxAgentReachRows + 1));
                var settled = DateTime.UtcNow.Date.AddDays(-1);
                var growthParameters = new[]
                {
                    new SqlParameter("@lastSettledDay", settled),
                    new SqlParameter("@seriesFrom", CopilotAdoptionAgentGrowth.SeriesFromUtc(settled)),
                    new SqlParameter("@seriesToExclusive", CopilotAdoptionAgentGrowth.SeriesToExclusiveUtc(settled)),
                }.Concat(CopilotAdoptionSql.AgentGrowthScopeParameters(null)).ToArray();
                var growth = Query<AgentGrowthQueryRow>(db, CopilotAdoptionSql.AgentGrowthSql, growthParameters)
                    .Single(row => row.WindowsAgo == 0);

                Assert.AreEqual(1, reach.Count, "Agent breadth/reach must not turn maker testing into an agent user.");
                Assert.AreEqual(1L, reach.Single().Interactions, "Agent depth counts the pair once.");
                Assert.AreEqual(1, growth.ActiveAgents);
                Assert.AreEqual(1, growth.AgentUsers, "Year-on-year growth excludes the maker.");
                Assert.AreEqual(1L, growth.AgentInteractions, "Year-on-year growth counts the pair once.");
            }
        }

        /// <summary>
        /// Issue #699. Both audit records of one turn can list the same resource - a web-search result was seen on
        /// both records of a Microsoft 365 Copilot pair. It is one access, so it counts once; a resource only one of
        /// the records lists still counts.
        /// </summary>
        [TestMethod]
        public void TopResourceTypes_AResourceBothRecordsOfATurnList_CountsOnce()
        {
            using (var db = ScratchDatabase.Create("CopilotTurnResources"))
            {
                CreateUserTables(db);
                CreateCopilotTables(db);
                CreateCopilotResourceTables(db);
                db.Execute(
                    @"INSERT INTO dbo.users (id, user_name, account_enabled) VALUES (1, N'a@contoso.com', 1);
                      INSERT INTO dbo.copilot_event_accessed_resource_types (id, name)
                          VALUES (1, N'WebSearchQuery'), (2, N'docx');");

                var turn = DateTime.UtcNow.Date.AddDays(-2).AddHours(9);
                var runtime = SeedCopilotInteractionAtReturningId(db, 1, turn, "m365copilot", agentId: 1);
                var client = SeedCopilotInteractionAtReturningId(db, 1, turn.AddSeconds(5), "Office", agentId: 1);
                var echo = SeedCopilotInteractionAtReturningId(db, 1, turn.AddSeconds(8), "m365copilot", agentId: 1);
                MarkDuplicate(db, runtime, client, 1);
                MarkDuplicate(db, echo, client, 2);

                db.Execute(
                    $@"INSERT INTO dbo.copilot_event_accessed_resources (copilot_chat_id, resource_id_id, resource_type_id, action_id) VALUES
                           ('{runtime}', 10, 1, 1), ('{client}', 10, 1, 1), ('{echo}', 10, 1, 1),
                           ('{runtime}', 11, 2, 1), ('{echo}', 11, 2, 1),
                           ('{runtime}', 12, 1, 1);");

                var rows = Query<CopilotAdoptionService.CategoryQueryRow>(
                    db,
                    CopilotAdoptionSql.TopResourceTypesSql(),
                    new SqlParameter("@from", DateTime.UtcNow.Date.AddDays(-28)),
                    new SqlParameter("@top", 10));

                Assert.AreEqual(2d, rows.Single(r => r.Label == "WebSearchQuery").Value,
                    "Resource 10 is listed on all three records of the turn and counts once; resource 12 is only on the runtime record.");
                Assert.AreEqual(1d, rows.Single(r => r.Label == "docx").Value,
                    "Resource 11 is on the two extra records only, and still counts once.");
            }
        }

        private static SqlParameter[] Clone(SqlParameter[] parameters)
        {
            return parameters.Select(p => new SqlParameter(p.ParameterName, p.Value)).ToArray();
        }

        /// <summary>Lists <paramref name="eventId"/> as an extra audit record of the turn counted on <paramref name="countedEventId"/>.</summary>
        private static void MarkDuplicate(ScratchDatabase db, Guid eventId, Guid countedEventId, int reason)
        {
            db.Execute($@"INSERT INTO dbo.copilot_chat_duplicates (event_id, time_stamp, counted_event_id, reason)
                          SELECT event_id, time_stamp, '{countedEventId}', {reason}
                          FROM dbo.copilot_chats WHERE event_id = '{eventId}';");
        }

        #endregion

        #region Failure classification against the real driver

        [TestMethod]
        public async System.Threading.Tasks.Task FailureClassification_ARealCommandTimeoutIsATimeoutWithSqlErrorMinus2()
        {
            // Through the service's exact path - EF6 Database.SqlQuery + ToListAsync on Microsoft.Data.SqlClient.
            // This is the case the telemetry used to record as a bare "Win32Exception": the innermost exception
            // of a SqlClient command timeout is Win32Exception 258, indistinguishable by type from a network
            // failure. The unit tests cannot construct a SqlException, so the real shape is only provable here.
            using (var db = ScratchDatabase.Create("CopilotAdoptTimeout"))
            using (var context = new RawSqlContext(db.ConnectionString))
            {
                context.Database.CommandTimeout = 1;

                Exception thrown = null;
                try
                {
                    await context.Database.SqlQuery<int>("WAITFOR DELAY '00:00:04'; SELECT 1;").ToListAsync();
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                Assert.IsNotNull(thrown, "a 1-second command timeout must fire on a 4-second WAITFOR");
                var failure = CopilotAdoptionFailure.From(thrown);

                Assert.AreEqual(CopilotAdoptionFailureKinds.Timeout, failure.FailureKind, failure.ExceptionChain);

                // EF6 / SqlClient surface an async command timeout as either shape, unpredictably (see
                // CopilotAdoptionService.SafeAsync). Only the SqlException one carries the numbers.
                if (failure.ExceptionChain.Contains("SqlException"))
                {
                    Assert.AreEqual(-2, failure.SqlErrorNumber, "-2 is SqlClient's 'Execution Timeout Expired'");
                    Assert.AreEqual(258, failure.Win32ErrorCode, "WAIT_TIMEOUT");
                    Assert.AreEqual("Win32Exception", failure.ExceptionType,
                        "ExceptionType keeps its old meaning - which is exactly why it could not identify a timeout");
                    StringAssert.Contains(failure.ExceptionChain, "SqlException>Win32Exception");
                }
                else
                {
                    StringAssert.Contains(failure.ExceptionChain, "CanceledException",
                        "the only other shape is a cancellation nobody asked for");
                }
            }
        }

        [TestMethod]
        public async System.Threading.Tasks.Task FailureClassification_ARequestedCancellationIsCancelledNotAConnectionFailure()
        {
            // SqlClient reports a token-triggered abort as SqlException "Operation cancelled by user", numbered 0 -
            // which on its own maps to a transport failure. It must read as a cancellation when one was asked for.
            using (var db = ScratchDatabase.Create("CopilotAdoptCancel"))
            using (var context = new RawSqlContext(db.ConnectionString))
            using (var cancel = new System.Threading.CancellationTokenSource())
            {
                context.Database.CommandTimeout = 30;
                cancel.CancelAfter(TimeSpan.FromMilliseconds(500));

                Exception thrown = null;
                try
                {
                    await context.Database.SqlQuery<int>("WAITFOR DELAY '00:00:04'; SELECT 1;").ToListAsync(cancel.Token);
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                Assert.IsNotNull(thrown, "cancelling after 500ms must abort a 4-second WAITFOR");
                var failure = CopilotAdoptionFailure.From(thrown, cancellationRequested: true);

                Assert.AreEqual(CopilotAdoptionFailureKinds.Cancelled, failure.FailureKind,
                    $"shape was {failure.ExceptionChain} (SQL error {failure.SqlErrorNumber?.ToString() ?? "none"})");
            }
        }

        [TestMethod]
        public void FailureClassification_AMissingTableIsASchemaMismatchNotATimeout()
        {
            // What a database the upgrade never reached looks like: the query names a table that is not there.
            using (var db = ScratchDatabase.Create("CopilotAdoptSchema"))
            {
                Exception thrown = null;
                try
                {
                    Query<int>(db, "SELECT COUNT(*) FROM dbo.contoso_table_the_upgrade_never_created;");
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                Assert.IsNotNull(thrown);
                var failure = CopilotAdoptionFailure.From(thrown);

                Assert.AreEqual(CopilotAdoptionFailureKinds.SchemaMismatch, failure.FailureKind);
                Assert.AreEqual(208, failure.SqlErrorNumber, "208 is 'Invalid object name'");
                Assert.IsNull(failure.Win32ErrorCode);
            }
        }

        #endregion

        #region Fixture

        private static List<T> Query<T>(ScratchDatabase db, string sql, params SqlParameter[] parameters)
        {
            if (sql.Contains("@toExclusive") && !parameters.Any(p => p.ParameterName == "@toExclusive"))
            {
                parameters = parameters
                    .Concat(new[] { new SqlParameter("@toExclusive", new DateTime(2100, 1, 1)) })
                    .ToArray();
            }
            if (sql.Contains("@m365ToExclusive") && !parameters.Any(p => p.ParameterName == "@m365ToExclusive"))
            {
                parameters = parameters
                    .Concat(new[] { new SqlParameter("@m365ToExclusive", new DateTime(2100, 1, 1)) })
                    .ToArray();
            }
            if (sql.Contains("@historyStart") && !parameters.Any(p => p.ParameterName == "@historyStart"))
            {
                parameters = parameters
                    .Concat(new[] { new SqlParameter("@historyStart", new DateTime(2100, 1, 1)) })
                    .ToArray();
            }
            using (var context = new RawSqlContext(db.ConnectionString))
            {
                context.Database.CommandTimeout = 120;
                return context.Database.SqlQuery<T>(sql, parameters).ToList();
            }
        }

        /// <summary>Users plus the metadata lookup tables the detail queries join to.</summary>

        private static void CreateUserTables(ScratchDatabase db)
        {
            db.Execute(
                @"CREATE TABLE dbo.user_departments (id int NOT NULL PRIMARY KEY, name nvarchar(100) NULL);
                  CREATE TABLE dbo.user_job_titles (id int NOT NULL PRIMARY KEY, name nvarchar(100) NULL);
                  CREATE TABLE dbo.user_country_or_region (id int NOT NULL PRIMARY KEY, name nvarchar(100) NULL);
                  CREATE TABLE dbo.user_office_locations (id int NOT NULL PRIMARY KEY, name nvarchar(100) NULL);
                  CREATE TABLE dbo.user_company_name (id int NOT NULL PRIMARY KEY, name nvarchar(100) NULL);

                  CREATE TABLE dbo.users (
                      id int NOT NULL PRIMARY KEY,
                      -- These types must mirror production, or an assertion made against them proves
                      -- nothing. user_name is varchar(250) NOT NULL (Create DB.sql) because Entra UPNs
                      -- are ASCII (#402/#414); mail is nvarchar(max) (migration ExtendedUsageReports,
                      -- c.String() with no MaxLength). The lookup-table names above are nvarchar(100)
                      -- from AbstractEFEntityWithName.Name's [MaxLength(100)]. A fixture that widened
                      -- user_name to nvarchar would make a Unicode assertion on it self-fulfilling and
                      -- unable to catch the varchar regression it claims to guard.
                      user_name varchar(250) NOT NULL,
                      mail nvarchar(max) NULL,
                      account_enabled bit NULL,
                      created_utc datetime2(7) NULL,
                      department_id int NULL,
                      job_title_id int NULL,
                      country_or_region_id int NULL,
                      office_location_id int NULL,
                      company_name_id int NULL,
                      manager_id int NULL);

                  CREATE TABLE dbo.license_types (
                      id int NOT NULL PRIMARY KEY,
                      name nvarchar(100) NULL,
                      sku_id nvarchar(max) NULL,
                      prepaid_enabled_units int NULL,
                      prepaid_warning_units int NULL,
                      prepaid_suspended_units int NULL,
                      subscribed_sku_refreshed_utc datetime NULL);

                  CREATE TABLE dbo.user_license_type_lookups (
                      id int NOT NULL PRIMARY KEY,
                      user_id int NOT NULL,
                      license_type_id int NOT NULL);

                  CREATE UNIQUE NONCLUSTERED INDEX IX_license_type_id_user_id
                      ON dbo.user_license_type_lookups (license_type_id, user_id);

                  CREATE TABLE dbo.copilot_adoption_reclaim_exclusions (
                      id int NOT NULL PRIMARY KEY,
                      user_id int NOT NULL,
                      reason nvarchar(100) NOT NULL,
                      note nvarchar(1000) NULL,
                      excluded_by nvarchar(256) NOT NULL,
                      excluded_utc datetime2(7) NOT NULL,
                      review_after_utc datetime2(7) NULL);

                  CREATE NONCLUSTERED INDEX IX_copilot_adoption_reclaim_exclusions_user_review
                      ON dbo.copilot_adoption_reclaim_exclusions (user_id, review_after_utc, excluded_utc DESC);");
        }

        private static void CreateCopilotTables(ScratchDatabase db)
        {
            db.Execute(
                @"CREATE TABLE dbo.audit_events (
                      id uniqueidentifier NOT NULL PRIMARY KEY,
                      time_stamp datetime NOT NULL,
                      operation_id int NULL,
                      user_id int NULL,
                      event_data nvarchar(max) NULL);

                CREATE TABLE dbo.event_meta_general (
                    event_id uniqueidentifier NOT NULL PRIMARY KEY,
                    json nvarchar(max) NULL,
                    workload nvarchar(max) NULL);

                CREATE TABLE dbo.copilot_chats (
                      event_id uniqueidentifier NOT NULL PRIMARY KEY,
                      app_host nvarchar(max) NULL,
                      agent_id int NULL,
                      -- Denormalised copies of the parent audit event's columns; see migration
                      -- DenormaliseCopilotChatUserAndTime. Every Copilot query reads these instead of
                      -- joining dbo.audit_events.
                      user_id int NULL,
                      time_stamp datetime NULL,
                      conversation_id nvarchar(450) NULL);

                  CREATE NONCLUSTERED INDEX IX_copilot_chats_time_stamp_user_id
                      ON dbo.copilot_chats ([time_stamp], [user_id])
                      INCLUDE ([app_host], [agent_id]);

                  -- Migration CopilotTurnPairing (#699): extra audit records of a turn counted on another record.
                  CREATE TABLE dbo.copilot_chat_duplicates (
                      event_id uniqueidentifier NOT NULL PRIMARY KEY,
                      time_stamp datetime NOT NULL,
                      counted_event_id uniqueidentifier NOT NULL,
                      reason tinyint NOT NULL);
                  CREATE NONCLUSTERED INDEX IX_copilot_chat_duplicates_time_stamp ON dbo.copilot_chat_duplicates (time_stamp);

                  CREATE TABLE dbo.copilot_agents (
                      id int NOT NULL PRIMARY KEY,
                      name nvarchar(100) NULL,
                      agent_id nvarchar(max) NULL,
                      is_custom_agent bit NULL);");
        }

        private static void CreateLicenceHistoryTables(ScratchDatabase db)
        {
            db.Execute(
                @"CREATE TABLE dbo.license_refresh_runs (
                      id int IDENTITY(1,1) NOT NULL,
                      completed_utc datetime2(0) NOT NULL,
                      previous_completed_utc datetime2(0) NULL,
                      CONSTRAINT PK_license_refresh_runs PRIMARY KEY CLUSTERED (id ASC));
                  CREATE TABLE dbo.user_license_history (
                      id bigint IDENTITY(1,1) NOT NULL,
                      user_id int NOT NULL,
                      license_type_id int NOT NULL,
                      valid_from_utc datetime2(0) NOT NULL,
                      valid_to_utc datetime2(0) NULL,
                      from_source tinyint NOT NULL,
                      valid_from_previous_refresh_utc datetime2(0) NULL,
                      valid_to_previous_refresh_utc datetime2(0) NULL,
                      from_refresh_run_id int NULL,
                      to_refresh_run_id int NULL,
                      CONSTRAINT PK_user_license_history PRIMARY KEY CLUSTERED (id ASC));
                  CREATE NONCLUSTERED INDEX IX_user_license_history_license_from
                      ON dbo.user_license_history (license_type_id ASC, valid_from_utc ASC)
                      INCLUDE (user_id, valid_to_utc, valid_from_previous_refresh_utc, valid_to_previous_refresh_utc, from_source);
                  CREATE NONCLUSTERED INDEX IX_user_license_history_user_from
                      ON dbo.user_license_history (user_id ASC, valid_from_utc ASC)
                      INCLUDE (license_type_id, valid_to_utc, valid_from_previous_refresh_utc, valid_to_previous_refresh_utc, from_source);
                  CREATE UNIQUE NONCLUSTERED INDEX UX_user_license_history_open
                      ON dbo.user_license_history (license_type_id ASC, user_id ASC)
                      WHERE valid_to_utc IS NULL;");
        }

        private static void CreateSeatTimeMeetingTables(ScratchDatabase db)
        {
            db.Execute(
                @"CREATE TABLE dbo.online_meetings (
                      id int NOT NULL PRIMARY KEY,
                      created datetime NOT NULL,
                      meeting_id nvarchar(200) NULL,
                      name nvarchar(100) NULL);

                  CREATE TABLE dbo.copilot_event_meetings (
                      copilot_chat_id uniqueidentifier NOT NULL PRIMARY KEY,
                      meeting_id int NOT NULL);

                  CREATE NONCLUSTERED INDEX IX_copilot_event_meetings_copilot_chat_id
                      ON dbo.copilot_event_meetings (copilot_chat_id);

                  CREATE NONCLUSTERED INDEX IX_copilot_event_meetings_meeting_id
                      ON dbo.copilot_event_meetings (meeting_id);");
        }

        private static void CreateCopilotReportTable(ScratchDatabase db)
        {
            db.Execute(
                @"CREATE TABLE dbo.copilot_usage_user_activity_log (
                      id int NOT NULL PRIMARY KEY,
                      [date] datetime NOT NULL,
                      user_id int NOT NULL,
                      last_activity_date datetime NULL,
                      report_period_days int NOT NULL,
                      prompts_all_apps int NULL,
                      prompts_chat_work int NULL,
                      prompts_chat_web int NULL,
                      active_usage_days int NULL,
                      report_version nvarchar(10) NULL,
                      chat_last_activity_date datetime NULL,
                      teams_last_activity_date datetime NULL,
                      word_last_activity_date datetime NULL,
                      excel_last_activity_date datetime NULL,
                      powerpoint_last_activity_date datetime NULL,
                      outlook_last_activity_date datetime NULL,
                      onenote_last_activity_date datetime NULL,
                      loop_last_activity_date datetime NULL,
                      chat_work_last_activity_date datetime NULL,
                      chat_web_last_activity_date datetime NULL,
                      m365_copilot_last_activity_date datetime NULL,
                      edge_last_activity_date datetime NULL,
                      agent_last_activity_date datetime NULL,
                      is_upn_obfuscated bit NOT NULL DEFAULT(0));");
        }

        private static void CreateCopilotImportLogTable(ScratchDatabase db)
        {
            db.Execute(
                @"CREATE TABLE dbo.copilot_usage_report_import_log (
                      id int NOT NULL PRIMARY KEY,
                      report_name nvarchar(100) NULL,
                      report_refresh_date datetime NULL,
                      report_version nvarchar(10) NULL,
                      report_period nvarchar(10) NULL,
                      imported_utc datetime NOT NULL,
                      rows_read int NOT NULL,
                      rows_saved int NOT NULL,
                      is_upn_obfuscated bit NOT NULL,
                      error nvarchar(1000) NULL);");
        }

        private static void CreateM365UsageTables(ScratchDatabase db)
        {
            db.Execute(
                @"CREATE TABLE dbo.teams_user_activity_log (
                      id int NOT NULL PRIMARY KEY,
                      [date] datetime NOT NULL,
                      user_id int NOT NULL,
                      last_activity_date datetime NULL,
                      private_chat_count bigint NOT NULL DEFAULT(0),
                      team_chat_count bigint NOT NULL DEFAULT(0),
                      post_messages bigint NOT NULL DEFAULT(0),
                      reply_messages bigint NOT NULL DEFAULT(0),
                      meetings_attended_count bigint NOT NULL DEFAULT(0),
                      meetings_organized_count bigint NOT NULL DEFAULT(0));

                  CREATE TABLE dbo.outlook_user_activity_log (
                      id int NOT NULL PRIMARY KEY,
                      [date] datetime NOT NULL,
                      user_id int NOT NULL,
                      last_activity_date datetime NULL,
                      email_send_count bigint NOT NULL DEFAULT(0),
                      email_receive_count bigint NOT NULL DEFAULT(0),
                      email_read_count bigint NOT NULL DEFAULT(0));

                  CREATE TABLE dbo.sharepoint_user_activity_log (
                      id int NOT NULL PRIMARY KEY,
                      [date] datetime NOT NULL,
                      user_id int NOT NULL,
                      last_activity_date datetime NULL,
                      viewed_or_edited bigint NOT NULL DEFAULT(0));

                  CREATE TABLE dbo.onedrive_user_activity_log (
                      id int NOT NULL PRIMARY KEY,
                      [date] datetime NOT NULL,
                      user_id int NOT NULL,
                      last_activity_date datetime NULL,
                      viewed_or_edited bigint NOT NULL DEFAULT(0));");
        }



        /// <summary>One Copilot interaction: an audit event plus its copilot_chats row.</summary>
        /// <summary>
        /// The accessed-resource tables, needed only by <see cref="CopilotAdoptionSql.TopResourceTypesSql"/>.
        /// Kept out of <see cref="CreateCopilotTables"/> because most fixtures do not need them.
        /// </summary>
        /// <summary>
        /// The Copilot Studio credit tables, with the SAME column types as production
        /// (<c>Common.Entities.Entities.AgentCosts.AgentCostClasses</c>). Declaring looser types here
        /// would let a query bind in the test and fail against a real database.
        /// </summary>
        private static void CreateAgentCostTables(ScratchDatabase db)
        {
            db.Execute(
                @"CREATE TABLE dbo.copilot_studio_credit_user_daily (
                      id int NOT NULL PRIMARY KEY,
                      usage_date datetime NOT NULL,
                      entra_object_id nvarchar(200) NULL,
                      user_id int NULL,
                      environment_id nvarchar(200) NULL,
                      environment_name nvarchar(255) NULL,
                      agent_id nvarchar(200) NULL,
                      billed_credits decimal(18,4) NOT NULL,
                      unit nvarchar(50) NULL,
                      dimension_hash nvarchar(64) NOT NULL,
                      imported_utc datetime NOT NULL);

                  CREATE TABLE dbo.copilot_studio_credit_capacity (
                      id int NOT NULL PRIMARY KEY,
                      snapshot_utc datetime NOT NULL,
                      consumption_as_of datetime NULL,
                      entitled decimal(18,4) NULL,
                      consumed decimal(18,4) NULL,
                      consumption_type nvarchar(50) NULL,
                      allocated decimal(18,4) NULL,
                      available decimal(18,4) NULL,
                      pay_as_you_go_consumed decimal(18,4) NULL,
                      status nvarchar(50) NULL);");
        }

        private static void CreateCopilotResourceTables(ScratchDatabase db)
        {            db.Execute(
                @"CREATE TABLE dbo.copilot_event_accessed_resource_types (
                      id int NOT NULL PRIMARY KEY, name nvarchar(100) NULL);

                  CREATE TABLE dbo.copilot_event_accessed_resources (
                      id int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                      copilot_chat_id uniqueidentifier NOT NULL,
                      resource_id_id int NULL,
                      resource_name_id int NULL,
                      resource_site_url_id int NULL,
                      resource_type_id int NULL,
                      sensitivity_label_id int NULL,
                      action_id int NULL,
                      list_item_unique_id_id int NULL);");
        }

        private static void SeedCopilotInteraction(
            ScratchDatabase db, int userId, int daysAgo, string appHost, int? agentId = null)
        {
            SeedCopilotInteractionReturningId(db, userId, daysAgo, appHost, agentId);
        }

        private static void SeedCopilotInteractionAt(
            ScratchDatabase db, int userId, DateTime whenUtc, string appHost, int? agentId = null)
        {
            SeedCopilotInteractionAtReturningId(db, userId, whenUtc, appHost, agentId);
        }

        private static Guid SeedCopilotInteractionAtReturningId(
            ScratchDatabase db, int userId, DateTime whenUtc, string appHost, int? agentId = null)
        {
            var id = Guid.NewGuid();
            db.Execute(
                $@"INSERT INTO dbo.audit_events (id, time_stamp, user_id)
                       VALUES ('{id}', '{whenUtc:yyyy-MM-dd HH:mm:ss}', {userId});
                   INSERT INTO dbo.event_meta_general (event_id, workload)
                       VALUES ('{id}', N'Copilot');
                   INSERT INTO dbo.copilot_chats (event_id, app_host, agent_id, user_id, time_stamp)
                       SELECT '{id}', N'{appHost}', {(agentId.HasValue ? agentId.Value.ToString() : "NULL")},
                              ae.user_id, ae.time_stamp
                       FROM dbo.audit_events AS ae WHERE ae.id = '{id}';");
            return id;
        }

        /// <summary>Seeds one interaction and returns its id, so accessed resources can be attached.</summary>
        private static Guid SeedCopilotInteractionReturningId(
            ScratchDatabase db, int userId, int daysAgo, string appHost, int? agentId = null)
        {
            var id = Guid.NewGuid();
            var when = DateTime.UtcNow.Date.AddDays(-daysAgo).AddHours(9);

            db.Execute(
                $@"INSERT INTO dbo.audit_events (id, time_stamp, user_id)
                       VALUES ('{id}', '{when:yyyy-MM-dd HH:mm:ss}', {userId});
                   INSERT INTO dbo.event_meta_general (event_id, workload)
                       VALUES ('{id}', N'Copilot');
                   -- user_id / time_stamp are denormalised onto the chat row by the real importer merge
                   -- (common_upsert_copilot_agents.sql), which sources them from the audit event it has
                   -- just inserted. Seeded the same way here so these tests exercise the real read path.
                   INSERT INTO dbo.copilot_chats (event_id, app_host, agent_id, user_id, time_stamp)
                       SELECT '{id}', N'{appHost}', {(agentId.HasValue ? agentId.Value.ToString() : "NULL")},
                              ae.user_id, ae.time_stamp
                       FROM dbo.audit_events AS ae WHERE ae.id = '{id}';");

            return id;
        }

        #endregion
    }
}
