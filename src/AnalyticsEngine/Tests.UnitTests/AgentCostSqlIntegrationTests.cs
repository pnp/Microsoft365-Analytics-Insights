using Common.Entities;
using Common.Entities.AgentCosts;
using Common.Entities.Entities.AgentCosts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.AgentCosts;
using Configuration = Common.Entities.Migrations.Configuration;

namespace Tests.UnitTests
{
    /// <summary>
    /// SQL-backed tests for the agent-cost store.
    ///
    /// The property under test is the one the whole design rests on: <b>both importers re-read a trailing
    /// window on every run</b>, because Azure re-estimates an open billing period several times a day and
    /// Copilot Studio recalculates consumption as usage days settle. If the write were an append rather than
    /// an upsert, every restated day would be multiplied by the number of runs that had seen it - and the
    /// customer's reported spend would climb on its own. That cannot be proven with an in-memory fake,
    /// because it is the unique index and the lookup-by-key that enforce it.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class AgentCostSqlIntegrationTests
    {
        private const string TestMarker = "agentcost-test";

        private static readonly DateTime Day1 = new DateTime(2001, 1, 8);
        private static readonly DateTime Day2 = new DateTime(2001, 1, 9);

        private const string GreekAgentName = "Καλημέρα κόσμε";

        private static ScratchDatabase _database;
        private readonly IAnalyticsDbContextFactory _factory = new ScratchContextFactory();
        private SqlAgentCostStore _store;

        [ClassInitialize]
        public static void CreateMigratedDatabase(TestContext context)
        {
            // Day replacement deletes every agent's rows on the reported day, not just this fixture's marker.
            _database = ScratchDatabase.Create("AgentCostStore").DisposeWithin(20);
            try
            {
                new DbMigrator(new Configuration
                {
                    TargetDatabase = new DbConnectionInfo(_database.ConnectionString, "Microsoft.Data.SqlClient"),
                }).Update();
            }
            catch
            {
                DropDatabase();
                throw;
            }
        }

        [ClassCleanup]
        public static void DropDatabase() => _database?.Dispose();

        private sealed class ScratchContextFactory : IAnalyticsDbContextFactory
        {
            public AnalyticsEntitiesContext Create() =>
                new AnalyticsEntitiesContext(_database.ConnectionString, isConnectionString: true, autoUpdate: false);
        }

        [TestInitialize]
        public void Setup()
        {
            _store = new SqlAgentCostStore(_factory, NullLogger.Instance);
        }

        [TestCleanup]
        public void Cleanup()
        {
            using (var db = _factory.Create())
            {
                db.CopilotStudioCreditDaily.RemoveRange(db.CopilotStudioCreditDaily.Where(r => r.EnvironmentId == TestMarker));
                db.AzureCostDaily.RemoveRange(db.AzureCostDaily.Where(r => r.Scope == TestMarker));
                db.AgentCostImportLogs.RemoveRange(db.AgentCostImportLogs.Where(l => l.ImportName == TestMarker));
                db.SaveChanges();
            }
        }

        [TestMethod]
        public async Task AzureCosts_Replace_ARestatedDayIsSavedAlongsideNewRows()
        {
            // The scoped replace path: one row restated, one row new, in the same batch. Both must land.
            await _store.ReplaceAzureCostsAsync(new[] { CostRow(Day1, "Copilot Studio", "GBP", 2.00m, estimated: true) },
                TestMarker, Day1, Day2);

            await _store.ReplaceAzureCostsAsync(new[]
            {
                CostRow(Day1, "Copilot Studio", "GBP", 2.40m, estimated: false),
                CostRow(Day2, "Copilot Studio", "GBP", 1.10m, estimated: true),
            }, TestMarker, Day1, Day2);

            using (var db = _factory.Create())
            {
                var stored = await db.AzureCostDaily.Where(r => r.Scope == TestMarker).OrderBy(r => r.UsageDate).ToListAsync();

                Assert.AreEqual(2, stored.Count);
                Assert.AreEqual(2.40m, stored[0].Cost, "The restated day must be updated in place.");
                Assert.IsFalse(stored[0].IsEstimated);
                Assert.AreEqual(1.10m, stored[1].Cost);
            }
        }

        [TestMethod]
        public async Task Credits_ReImportingTheSameWindow_UpdatesInPlaceInsteadOfDuplicating()
        {
            var first = CreditRow(Day1, "agent-1", "Generative answer", credits: 10m, users: 4);
            await _store.UpsertCopilotStudioCreditsAsync(new[] { first });

            // The same usage day, re-read on the next run with a restated (higher) figure - exactly what the
            // trailing window exists to pick up.
            var restated = CreditRow(Day1, "agent-1", "Generative answer", credits: 17.5m, users: 9);
            await _store.UpsertCopilotStudioCreditsAsync(new[] { restated });

            using (var db = _factory.Create())
            {
                var stored = await db.CopilotStudioCreditDaily.Where(r => r.EnvironmentId == TestMarker).ToListAsync();

                Assert.AreEqual(1, stored.Count, "A re-read of the same slice must UPDATE, not append a second row.");
                Assert.AreEqual(17.5m, stored[0].BilledCredits, "The restated figure must win.");
                Assert.AreEqual(9, stored[0].DistinctUsers);
            }
        }

        /// <summary>
        /// The usage report is authoritative for each day it has rows for, so the import replaces those whole days. The rows
        /// an earlier version derived from the deprecated per-user routes carry their own feature names and slices: merged by
        /// hash, they would survive beside the report's rows for the same day and count the spend twice. A day of the window
        /// the report has nothing for keeps what was stored, and an empty report changes nothing. Re-reads a CHANGED value,
        /// which is what proves the batched write (change detection run once) saves anything at all.
        /// </summary>
        [TestMethod]
        public async Task Credits_Replace_ReplacesOnlyTheDaysTheReportHasRowsFor()
        {
            var before = new DateTime(1999, 3, 9);
            var first = new DateTime(1999, 3, 10);
            var second = new DateTime(1999, 3, 11);
            var after = new DateTime(1999, 3, 12);
            await _store.UpsertCopilotStudioCreditsAsync(new[]
            {
                CreditRow(before, "agent-1", "Generative answer", credits: 1m, users: 6),
                CreditRow(first, "agent-1", "Generative answers (per-user route)", credits: 9m, users: 6),
                CreditRow(second, "agent-2", "Generative answer", credits: 4m, users: 6),
                CreditRow(after, "agent-1", "Generative answer", credits: 2m, users: 6),
            });

            var fromReport = CreditRow(first, "agent-1", "Generative answer", credits: 3.25m);
            fromReport.AgentName = GreekAgentName;
            fromReport.NonBilledCredits = 0.5m;
            Assert.AreEqual(1, await _store.ReplaceCopilotStudioCreditsAsync(new[] { fromReport }, first, second));

            fromReport = CreditRow(first, "agent-1", "Generative answer", credits: 4.75m);
            fromReport.AgentName = GreekAgentName;
            fromReport.NonBilledCredits = 0.5m;
            await _store.ReplaceCopilotStudioCreditsAsync(new[] { fromReport }, first, second);

            Assert.AreEqual(0, await _store.ReplaceCopilotStudioCreditsAsync(new CopilotStudioCreditDaily[0], first, second),
                "An empty report writes nothing.");

            using (var db = _factory.Create())
            {
                var stored = await db.CopilotStudioCreditDaily.Where(r => r.EnvironmentId == TestMarker).OrderBy(r => r.UsageDate).ToListAsync();

                CollectionAssert.AreEqual(new[] { before, first, second, after }, stored.Select(r => r.UsageDate).ToList(),
                    "A reported day holds only the report's rows; a day it has nothing for, and days outside the window, are untouched.");
                Assert.AreEqual(1, stored.Count(r => r.UsageDate == first), "The per-user-route row of a reported day is gone.");
                Assert.AreEqual(4m, stored.Single(r => r.UsageDate == second).BilledCredits,
                    "A day the report has nothing for keeps what was stored, and so does every day after an empty report.");
                var replaced = stored.Single(r => r.UsageDate == first);
                Assert.AreEqual(4.75m, replaced.BilledCredits, "A restated figure must be saved.");
                Assert.AreEqual(0.5m, replaced.NonBilledCredits);
                Assert.AreEqual(GreekAgentName, replaced.AgentName, "Agent names are Unicode tenant data and must round-trip.");
                Assert.IsNull(replaced.DistinctUsers, "The report has no people.");
                Assert.AreEqual(1m, stored.Single(r => r.UsageDate == before).BilledCredits);
                Assert.AreEqual(2m, stored.Single(r => r.UsageDate == after).BilledCredits);
            }
        }

        [TestMethod]
        public async Task Credits_DifferentDimensionsOnTheSameDay_AreStoredSeparately()
        {
            await _store.UpsertCopilotStudioCreditsAsync(new[]
            {
                CreditRow(Day1, "agent-1", "Generative answer", credits: 3m),
                CreditRow(Day1, "agent-1", "Tenant graph grounding", credits: 5m),
                CreditRow(Day1, "agent-2", "Generative answer", credits: 7m),
            });

            using (var db = _factory.Create())
            {
                var stored = await db.CopilotStudioCreditDaily.Where(r => r.EnvironmentId == TestMarker).ToListAsync();

                Assert.AreEqual(3, stored.Count, "Feature and agent are both part of the billing tuple.");
                Assert.AreEqual(15m, stored.Sum(r => r.BilledCredits));
            }
        }

        [TestMethod]
        public async Task Credits_DuplicateSlicesInsideOneBatch_DoNotViolateTheUniqueIndex()
        {
            // The importer aggregates before writing, but the store must not depend on that: two rows with
            // the same key in one batch would otherwise both be Added and blow up on SaveChanges.
            var duplicateA = CreditRow(Day1, "agent-1", "Generative answer", credits: 2m);
            var duplicateB = CreditRow(Day1, "agent-1", "Generative answer", credits: 6m);

            await _store.UpsertCopilotStudioCreditsAsync(new[] { duplicateA, duplicateB });

            using (var db = _factory.Create())
            {
                var stored = await db.CopilotStudioCreditDaily.Where(r => r.EnvironmentId == TestMarker).ToListAsync();
                Assert.AreEqual(1, stored.Count);
                Assert.AreEqual(6m, stored[0].BilledCredits, "The later row in the batch wins, as it would on a re-read.");
            }
        }

        [TestMethod]
        public async Task AzureCosts_ReImportingARestatedDay_UpdatesInPlace()
        {
            await _store.UpsertAzureCostsAsync(new[] { CostRow(Day1, "Copilot Studio", "GBP", 1.20m, estimated: true) });

            // Azure finalised the period: same identity, corrected amount, no longer an estimate.
            await _store.UpsertAzureCostsAsync(new[] { CostRow(Day1, "Copilot Studio", "GBP", 1.35m, estimated: false) });

            using (var db = _factory.Create())
            {
                var stored = await db.AzureCostDaily.Where(r => r.Scope == TestMarker).ToListAsync();

                Assert.AreEqual(1, stored.Count, "Azure restates history; a re-read must correct the row, not add one.");
                Assert.AreEqual(1.35m, stored[0].Cost);
                Assert.IsFalse(stored[0].IsEstimated, "The estimate flag must be corrected too, or the UI keeps warning.");
            }
        }

        [TestMethod]
        public async Task AzureCosts_SameMeterInTwoCurrencies_AreSeparateRows()
        {
            await _store.UpsertAzureCostsAsync(new[]
            {
                CostRow(Day1, "Copilot Studio", "GBP", 1m, estimated: false),
                CostRow(Day1, "Copilot Studio", "USD", 1m, estimated: false),
            });

            using (var db = _factory.Create())
            {
                Assert.AreEqual(2, await db.AzureCostDaily.CountAsync(r => r.Scope == TestMarker),
                    "Currency is part of the identity - amounts in different currencies are different quantities.");
            }
        }

        [TestMethod]
        public async Task Credits_StoresFullUnicodeAgentNames()
        {
            // Agent display names come from a customer tenant. The column is nvarchar, and this test crosses
            // the real storage boundary rather than asserting against a scratch table of its own design.
            const string greek = "Καλημέρα κόσμε";

            var row = CreditRow(Day1, "agent-greek", "Generative answer", credits: 1m);
            row.AgentName = greek;
            await _store.UpsertCopilotStudioCreditsAsync(new[] { row });

            using (var db = _factory.Create())
            {
                var stored = await db.CopilotStudioCreditDaily.SingleAsync(r => r.EnvironmentId == TestMarker);
                Assert.AreEqual(greek, stored.AgentName, "A non-Latin agent name must survive the round trip to SQL.");
            }
        }

        [TestMethod]
        public async Task ImportLog_AnOverlongErrorIsTruncatedRatherThanLost()
        {
            // The error column is nvarchar(1000) and the message can carry an API response fragment. An
            // over-length value would throw on SaveChanges, losing the very diagnostic the row exists for.
            await _store.SaveImportLogAsync(new AgentCostImportLog
            {
                ImportName = TestMarker,
                ImportedUtc = DateTime.UtcNow,
                Error = new string('x', 5000),
            });

            using (var db = _factory.Create())
            {
                var log = await db.AgentCostImportLogs.SingleAsync(l => l.ImportName == TestMarker);
                Assert.AreEqual(1000, log.Error.Length);
            }
        }

        [TestMethod]
        public async Task ReportStore_SummaryTakesTheMaxUserCountNeverTheSum()
        {
            // Summing distinct-user counts across slices would double-count anyone who used two agents, and
            // would report more "users" than the tenant has. This is the single easiest number to get wrong.
            await _store.UpsertCopilotStudioCreditsAsync(new[]
            {
                CreditRow(Day1, "agent-1", "Generative answer", credits: 1m, users: 4),
                CreditRow(Day1, "agent-2", "Generative answer", credits: 1m, users: 6),
                CreditRow(Day2, "agent-1", "Generative answer", credits: 1m, users: 2),
            });

            var reportStore = new SqlAgentCostReportStore(_factory);
            var summary = await reportStore.GetSummaryAsync(new AgentCostQuery
            {
                FromUtc = Day1,
                ToUtc = Day2,
                EnvironmentId = TestMarker,
            });

            Assert.AreEqual(6, summary.PeakDistinctUsersOnASlice, "Expected MAX (6), not SUM (12).");
            Assert.AreEqual(3m, summary.BilledCredits, "Credits, by contrast, DO add up.");
            Assert.AreEqual(2, summary.DistinctAgents);
            Assert.AreEqual(2, summary.DaysWithUsage);
        }

        [TestMethod]
        public async Task ReportStore_BreakdownGroupsByTheRequestedDimension()
        {
            await _store.UpsertCopilotStudioCreditsAsync(new[]
            {
                CreditRow(Day1, "agent-1", "Generative answer", credits: 10m),
                CreditRow(Day2, "agent-1", "Generative answer", credits: 5m),
                CreditRow(Day1, "agent-2", "Generative answer", credits: 2m),
            });

            var reportStore = new SqlAgentCostReportStore(_factory);
            var rows = await reportStore.GetBreakdownAsync(
                new AgentCostQuery { FromUtc = Day1, ToUtc = Day2, EnvironmentId = TestMarker },
                AgentCostDimensions.Agent, 10);

            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual("agent-1", rows[0].Key, "Biggest spender first.");
            Assert.AreEqual(15m, rows[0].BilledCredits);
            Assert.AreEqual(2, rows[0].ActiveDays, "agent-1 was active on both days.");
        }

        /// <summary>
        /// Issue #851 (R2-10). The column is "Days with usage": a day with credit use that Microsoft did not bill - billed
        /// credits of zero - is still a day with usage in the per-agent breakdown.
        /// </summary>
        [TestMethod]
        public async Task ReportStore_DaysWithUsage_CountDaysWithNothingBilled()
        {
            var allowanceDay = CreditRow(Day2, "agent-1", "Generative answer", credits: 0m);
            allowanceDay.NonBilledCredits = 4m;
            await _store.UpsertCopilotStudioCreditsAsync(new[]
            {
                CreditRow(Day1, "agent-1", "Generative answer", credits: 10m),
                allowanceDay,
            });

            var reportStore = new SqlAgentCostReportStore(_factory);
            var query = new AgentCostQuery { FromUtc = Day1, ToUtc = Day2, EnvironmentId = TestMarker };

            var agent = (await reportStore.GetBreakdownAsync(query, AgentCostDimensions.Agent, 10)).Single();
            Assert.AreEqual(10m, agent.BilledCredits);
            Assert.AreEqual(4m, agent.NonBilledCredits);
            Assert.AreEqual(2, agent.ActiveDays, "Day 2's use was not billed, but it is a day with usage.");
        }

        [TestMethod]
        public async Task ReportStore_DetailPagingIsStableAcrossPages()
        {
            // Equal sort keys with no tie-breaker let SQL Server return a different order per call, which
            // makes paging silently drop and repeat rows.
            var rows = Enumerable.Range(0, 10)
                .Select(i => CreditRow(Day1, "agent-" + i, "Generative answer", credits: 1m))
                .ToArray();
            await _store.UpsertCopilotStudioCreditsAsync(rows);

            var reportStore = new SqlAgentCostReportStore(_factory);
            var query = new AgentCostQuery { FromUtc = Day1, ToUtc = Day2, EnvironmentId = TestMarker, PageSize = 4, Sort = "credits" };

            query.Page = 1;
            var page1 = await reportStore.GetDetailAsync(query);
            query.Page = 2;
            var page2 = await reportStore.GetDetailAsync(query);
            query.Page = 3;
            var page3 = await reportStore.GetDetailAsync(query);

            Assert.AreEqual(10, page1.TotalRows);

            var seen = page1.Rows.Concat(page2.Rows).Concat(page3.Rows).Select(r => r.AgentId).ToList();
            Assert.AreEqual(10, seen.Count, "Every row must appear exactly once across the pages.");
            Assert.AreEqual(10, seen.Distinct().Count(), "No row may be repeated on a later page.");
        }

        [TestMethod]
        public async Task AzureCosts_Replace_RemovesRowsTheLatestQueryNoLongerReturns()
        {
            // A Cost Management answer is a complete snapshot of its scope and window. After the meter filter
            // is narrowed, the rows it no longer returns are no longer true - leaving them behind would
            // overstate spend and look like a rise that never happened.
            await _store.ReplaceAzureCostsAsync(
                new[]
                {
                    CostRow(Day1, "Meter A", "GBP", 1m, estimated: false),
                    CostRow(Day1, "Meter B", "GBP", 2m, estimated: false),
                },
                TestMarker, Day1, Day1);

            // The next run's filter matches only Meter A.
            await _store.ReplaceAzureCostsAsync(
                new[] { CostRow(Day1, "Meter A", "GBP", 1m, estimated: false) },
                TestMarker, Day1, Day1);

            using (var db = _factory.Create())
            {
                var stored = await db.AzureCostDaily.Where(r => r.Scope == TestMarker).ToListAsync();
                Assert.AreEqual(1, stored.Count, "Meter B is no longer returned, so it must no longer be stored.");
                Assert.AreEqual("Meter A", stored[0].MeterName);
            }
        }

        [TestMethod]
        public async Task AzureCosts_Replace_WithNoRows_ClearsTheWindow()
        {
            // "The filter now matches nothing" has to remove what was there before. An early return on an
            // empty result would leave the old rows visible for ever while the run logged cleanly.
            await _store.ReplaceAzureCostsAsync(
                new[] { CostRow(Day1, "Meter A", "GBP", 1m, estimated: false) }, TestMarker, Day1, Day1);

            await _store.ReplaceAzureCostsAsync(new List<AzureCostDaily>(), TestMarker, Day1, Day1);

            using (var db = _factory.Create())
            {
                Assert.AreEqual(0, await db.AzureCostDaily.CountAsync(r => r.Scope == TestMarker));
            }
        }

        [TestMethod]
        public async Task AzureCosts_Replace_NeverTouchesAnotherScopeOrAnotherDay()
        {
            // The delete is the most dangerous operation in this feature. It must be bounded by BOTH the
            // scope and the window, or one subscription's import would wipe another's rows.
            var otherScope = TestMarker + "-other";

            await _store.ReplaceAzureCostsAsync(
                new[] { CostRow(Day1, "Meter A", "GBP", 1m, estimated: false) }, TestMarker, Day1, Day1);
            await _store.ReplaceAzureCostsAsync(
                new[] { CostRow(Day2, "Meter A", "GBP", 3m, estimated: false) }, TestMarker, Day2, Day2);

            var otherRow = CostRow(Day1, "Meter A", "GBP", 9m, estimated: false);
            otherRow.Scope = otherScope;
            otherRow.RowHash = AgentCostRowHasher.Hash(Day1.ToString("yyyy-MM-dd"), otherScope, "Meter A", "GBP");
            await _store.ReplaceAzureCostsAsync(new[] { otherRow }, otherScope, Day1, Day1);

            try
            {
                // Re-run day 1 for the first scope with nothing returned.
                await _store.ReplaceAzureCostsAsync(new List<AzureCostDaily>(), TestMarker, Day1, Day1);

                using (var db = _factory.Create())
                {
                    Assert.AreEqual(0, await db.AzureCostDaily.CountAsync(r => r.Scope == TestMarker && r.UsageDate == Day1),
                        "The targeted scope and day should have been cleared.");
                    Assert.AreEqual(1, await db.AzureCostDaily.CountAsync(r => r.Scope == TestMarker && r.UsageDate == Day2),
                        "A DIFFERENT DAY in the same scope must be untouched.");
                    Assert.AreEqual(1, await db.AzureCostDaily.CountAsync(r => r.Scope == otherScope),
                        "A DIFFERENT SCOPE must be untouched.");
                }
            }
            finally
            {
                using (var db = _factory.Create())
                {
                    db.AzureCostDaily.RemoveRange(db.AzureCostDaily.Where(r => r.Scope == otherScope));
                    await db.SaveChangesAsync();
                }
            }
        }

        private static CopilotStudioCreditDaily CreditRow(DateTime day, string agentId, string feature, decimal credits, int? users = null)
        {
            var hash = AgentCostRowHasher.Hash(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TestMarker, agentId, feature);

            return new CopilotStudioCreditDaily
            {
                UsageDate = day,
                EnvironmentId = TestMarker,
                AgentId = agentId,
                AgentName = agentId,
                FeatureName = feature,
                Harness = CopilotStudioHarnessClassifier.Classify(feature),
                BilledCredits = credits,
                DistinctUsers = users,
                DimensionHash = hash,
                ImportedUtc = DateTime.UtcNow,
            };
        }

        private static AzureCostDaily CostRow(DateTime day, string meter, string currency, decimal cost, bool estimated)
        {
            var hash = AgentCostRowHasher.Hash(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TestMarker, meter, currency);

            return new AzureCostDaily
            {
                UsageDate = day,
                Scope = TestMarker,
                MeterName = meter,
                Currency = currency,
                Cost = cost,
                IsEstimated = estimated,
                RowHash = hash,
                ImportedUtc = DateTime.UtcNow,
            };
        }
    }
}
