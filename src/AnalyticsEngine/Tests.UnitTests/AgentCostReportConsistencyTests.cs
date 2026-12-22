extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities;
using Common.Entities.AgentCosts;
using Common.Entities.CopilotInvestment;
using Common.Entities.CopilotSpend;
using Common.Entities.Entities.AgentCosts;
using Common.Entities.UserFilters;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Configuration = Common.Entities.Migrations.Configuration;

namespace Tests.UnitTests
{
    /// <summary>
    /// The Agent costs report's consistency rules (#851, R2-11), run by <see cref="SqlAgentCostReportStore"/> against a
    /// throwaway database with every migration applied: what a distinct count counts, which name an agent is shown under,
    /// and which values a capped picker keeps.
    /// </summary>
    /// <remarks>
    /// Each test seeds usage dates of its own, years from any real data, so no test reads another's rows. Synthetic
    /// Contoso names only.
    /// </remarks>
    [TestClass]
    [TestCategory("SqlIntegration")]
    public class AgentCostReportConsistencyTests
    {
        private static ScratchDatabase _database;
        private static int _rows;
        private static int _azureDays;

        [ClassInitialize]
        public static void CreateMigratedDatabase(TestContext context)
        {
            _database = ScratchDatabase.Create("AgentCostReport");
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(_database.ConnectionString, "Microsoft.Data.SqlClient"),
            }).Update();
            SeedFloorRows();
        }

        [ClassCleanup]
        public static void DropDatabase()
        {
            SqlConnection.ClearAllPools();
            _database?.Dispose();
        }

        private static SqlAgentCostReportStore NewStore() =>
            new SqlAgentCostReportStore(new ConnectionStringAnalyticsDbContextFactory(_database.ConnectionString));

        private static void Seed(params CopilotStudioCreditDaily[] rows)
        {
            using (var db = new AnalyticsEntitiesContext(_database.ConnectionString, true, false))
            {
                db.Configuration.AutoDetectChangesEnabled = false;
                db.CopilotStudioCreditDaily.AddRange(rows);
                db.ChangeTracker.DetectChanges();
                db.SaveChanges();
            }
        }

        private static CopilotStudioCreditDaily Row(DateTime day, string agentId, string agentName, decimal credits,
            string environmentId = "env-contoso", string environmentName = "Contoso (default)", string feature = "Generative answer",
            int? users = null) =>
            new CopilotStudioCreditDaily
            {
                UsageDate = day,
                AgentId = agentId,
                AgentName = agentName,
                EnvironmentId = environmentId,
                EnvironmentName = environmentName,
                FeatureName = feature,
                BilledCredits = credits,
                DistinctUsers = users,
                DimensionHash = "contoso-" + Interlocked.Increment(ref _rows),
                ImportedUtc = DateTime.UtcNow,
            };

        [TestMethod]
        public async Task Azure_OverlappingHistoricalScopes_WithholdTotalsAndBreakdownsWithoutDeletingRows()
        {
            var day = new DateTime(2032, 1, 5);
            using (var db = new AnalyticsEntitiesContext(_database.ConnectionString, true, false))
            {
                db.AzureCostDaily.AddRange(new[]
                {
                    AzureRow(day, "/subscriptions/contoso", 10m),
                    AzureRow(day, "/subscriptions/contoso/resourceGroups/finance", 10m),
                });
                db.SaveChanges();
            }
            Seed(Row(day, "agent-contoso", "Contoso assistant", 7m));

            var summary = await NewStore().GetSummaryAsync(new AgentCostQuery { FromUtc = day, ToUtc = day });
            Assert.AreEqual(7m, summary.BilledCredits, "Copilot Studio is independent of Azure scope ambiguity.");
            Assert.IsTrue(JObject.FromObject(summary)["azureCostsWithheld"]?.Value<bool>() == true);
            Assert.AreEqual(0, summary.AzureCost.Count, "An ambiguous total must never be shown as a measured number.");

            using (var host = AgentCostsHost(PortalRoles.SeePii))
            {
                var response = await host.Client.GetAsync("api/AgentCosts/azure?from=2032-01-05&to=2032-01-05");
                Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
                var body = JObject.Parse(await response.Content.ReadAsStringAsync());
                Assert.AreEqual("azureCostScopesOverlap", (string)body["code"]);
            }
            using (var db = new AnalyticsEntitiesContext(_database.ConnectionString, true, false))
            {
                Assert.AreEqual(2, db.AzureCostDaily.Count(r => r.UsageDate == day), "Reporting must preserve historical billing evidence.");
            }
        }

        [DataTestMethod]
        [DataRow("/subscriptions/contoso", "/SUBSCRIPTIONS/CONTOSO", true)]
        [DataRow("/subscriptions/contoso", "/subscriptions/contoso/", true)]
        [DataRow("/subscriptions/contoso", "/subscriptions/contoso ", true)]
        [DataRow("/providers/Microsoft.Management/managementGroups/contoso", "/subscriptions/contoso", true)]
        [DataRow("/subscriptions/contoso/resourceGroups/finance", "/subscriptions/contoso/resourceGroups/operations", false)]
        [DataRow("/subscriptions/contoso", "/subscriptions/contoso-other", false)]
        [DataRow("/subscriptions/contoso", "/subscriptions/contoso", false)]
        public async Task Azure_HistoricalScopeAliasesAreNotCollapsedBySqlCollation(string first, string second, bool ambiguous)
        {
            var day = new DateTime(2032, 2, 1).AddDays(Interlocked.Increment(ref _azureDays));
            using (var db = new AnalyticsEntitiesContext(_database.ConnectionString, true, false))
            {
                db.AzureCostDaily.AddRange(new[] { AzureRow(day, first, 10m), AzureRow(day, second, 20m) });
                db.SaveChanges();
            }

            var summary = await NewStore().GetSummaryAsync(new AgentCostQuery { FromUtc = day, ToUtc = day });
            Assert.AreEqual(ambiguous, summary.AzureCostsWithheld);
            Assert.AreEqual(ambiguous ? 0 : 30m, summary.AzureCost.Sum(r => r.Cost));
            if (!ambiguous)
            {
                var breakdown = await NewStore().GetAzureBreakdownAsync(
                    new AgentCostQuery { FromUtc = day, ToUtc = day }, AzureCostDimensions.Meter, 20);
                Assert.AreEqual(30m, breakdown.Sum(r => r.Cost));
            }
        }

        [TestMethod]
        public async Task Azure_AChangeOfScopeOnDifferentUsageDays_IsNotDoubleCounting()
        {
            var day = new DateTime(2032, 3, 1);
            using (var db = new AnalyticsEntitiesContext(_database.ConnectionString, true, false))
            {
                db.AzureCostDaily.AddRange(new[]
                {
                    AzureRow(day, "/subscriptions/contoso", 10m),
                    AzureRow(day.AddDays(1), "/subscriptions/contoso/resourceGroups/finance", 20m),
                });
                db.SaveChanges();
            }

            var summary = await NewStore().GetSummaryAsync(new AgentCostQuery { FromUtc = day, ToUtc = day.AddDays(1) });
            Assert.IsFalse(summary.AzureCostsWithheld);
            Assert.AreEqual(30m, summary.AzureCost.Single().Cost);
        }

        private static AzureCostDaily AzureRow(DateTime day, string scope, decimal cost) => new AzureCostDaily
        {
            UsageDate = day,
            Scope = scope,
            Cost = cost,
            Currency = "GBP",
            MeterName = "Contoso meter",
            RowHash = "contoso-azure-" + Interlocked.Increment(ref _rows),
            ImportedUtc = day,
        };

        [TestMethod]
        public async Task Summary_DistinctCounts_DoNotCountAMissingAgentOrEnvironmentAsOneMore()
        {
            var day = new DateTime(2031, 1, 6);
            Seed(
                Row(day, "agent-hr", "Contoso HR", 2m),
                Row(day, "agent-finance", "Contoso Finance", 3m),
                Row(day, null, null, 5m, environmentId: null, environmentName: null));

            var summary = await NewStore().GetSummaryAsync(new AgentCostQuery { FromUtc = day, ToUtc = day });

            Assert.AreEqual(10m, summary.BilledCredits, "Credits with no agent still count towards the total.");
            Assert.AreEqual(2, summary.DistinctAgents, "Two agents: credits with no agent are not a third.");
            Assert.AreEqual(1, summary.DistinctEnvironments, "One environment: credits with none are not a second.");
        }

        [TestMethod]
        public async Task AnAgentAndAnEnvironment_AreShownUnderTheirLatestName_NotTheAlphabeticallyGreatest()
        {
            var monday = new DateTime(2031, 2, 3);
            var tuesday = monday.AddDays(1);
            var wednesday = monday.AddDays(2);
            Seed(
                // Renamed on Tuesday. MAX kept "Zeta helper" and "Zulu environment" for as long as Monday was in the window.
                Row(monday, "agent-renamed", "Zeta helper", 1m, environmentId: "env-renamed", environmentName: "Zulu environment"),
                Row(tuesday, "agent-renamed", "Alpha helper", 1m, environmentId: "env-renamed", environmentName: "Alpha environment"),
                // A later row that carried no name does not blank it.
                Row(wednesday, "agent-renamed", null, 1m, environmentId: "env-renamed", environmentName: null),
                // Tenant text, shown as written.
                Row(monday, "agent-greek", "Καλημέρα κόσμε", 1m, environmentId: "env-renamed", environmentName: "Zulu environment"));

            var store = NewStore();
            var query = new AgentCostQuery { FromUtc = monday, ToUtc = wednesday };

            var byAgent = await store.GetBreakdownAsync(query, AgentCostDimensions.Agent, 10);
            Assert.AreEqual("Alpha helper", byAgent.Single(r => r.Key == "agent-renamed").Label);
            Assert.AreEqual("Καλημέρα κόσμε", byAgent.Single(r => r.Key == "agent-greek").Label);

            var byEnvironment = await store.GetBreakdownAsync(query, AgentCostDimensions.Environment, 10);
            Assert.AreEqual("Alpha environment", byEnvironment.Single(r => r.Key == "env-renamed").Label);

            var options = await store.GetFilterOptionsAsync(query);
            Assert.AreEqual("Alpha helper", options.Agents.Single(a => a.Id == "agent-renamed").Label, "The picker names it the same way.");
            Assert.AreEqual("Καλημέρα κόσμε", options.Agents.Single(a => a.Id == "agent-greek").Label);
            Assert.AreEqual("Alpha environment", options.Environments.Single(e => e.Id == "env-renamed").Label);
        }

        [TestMethod]
        public async Task CappedPickers_KeepTheBiggestSpenders()
        {
            // One agent and one feature more than the pickers hold, with ids that sort in the reverse order of their spend:
            // an unordered cap, which SQL Server tends to fill in key order, left out the biggest spender of each.
            var day = new DateTime(2031, 3, 3);
            var agents = SqlAgentCostReportStore.MaxAgentOptions + 1;
            var features = SqlAgentCostReportStore.MaxFeatureOptions + 1;
            Seed(Enumerable.Range(0, agents)
                .Select(i => Row(day, "agent-" + i.ToString("D4"), null, credits: i + 1,
                    feature: "feature-" + Math.Min(i, features - 1).ToString("D4")))
                .ToArray());

            var options = await NewStore().GetFilterOptionsAsync(new AgentCostQuery { FromUtc = day, ToUtc = day });

            Assert.AreEqual(SqlAgentCostReportStore.MaxAgentOptions, options.Agents.Count);
            var top = "agent-" + (agents - 1).ToString("D4");
            Assert.IsTrue(options.Agents.Any(a => a.Id == top), "The agent behind the biggest share of the bill must be offered.");
            Assert.IsFalse(options.Agents.Any(a => a.Id == "agent-0000"), "The smallest spender is the one the cap leaves out.");
            Assert.AreEqual(top, options.Agents.Single(a => a.Id == top).Label, "An agent that never reported a name is shown by its id.");

            Assert.AreEqual(SqlAgentCostReportStore.MaxFeatureOptions, options.Features.Count);
            CollectionAssert.Contains(options.Features, "feature-" + (features - 1).ToString("D4"), "The biggest-spending feature must be offered.");
            CollectionAssert.DoesNotContain(options.Features, "feature-0000", "The smallest-spending feature is the one left out.");
        }

        #region The privacy floor for a reader without See PII (#844 G1)

        private static readonly DateTime FloorDay1 = new DateTime(2031, 4, 7);
        private static readonly DateTime FloorDay2 = FloorDay1.AddDays(1);
        private static readonly DateTime FloorDay3 = FloorDay1.AddDays(2);

        private const string SharedEnvironment = "env-contoso-shared";
        private const string DeveloperEnvironment = "env-contoso-dev";

        /// <summary>August 2032: lines with no people count, as Microsoft's usage reports give, and none of fewer than five.</summary>
        private static readonly DateTime ReportMonthDay1 = new DateTime(2032, 8, 3);
        private static readonly DateTime ReportMonthDay2 = new DateTime(2032, 8, 4);
        private static readonly DateTime ReportMonthEnd = new DateTime(2032, 8, 31);

        /// <summary>September 2032: a line with no people count beside an older line of 2 people, late in the month.</summary>
        private static readonly DateTime MixedMonthStart = new DateTime(2032, 9, 1);
        private static readonly DateTime MixedMonthUncountedDay = new DateTime(2032, 9, 10);
        private static readonly DateTime MixedMonthCountedDay = new DateTime(2032, 9, 12);
        private static readonly DateTime MixedMonthSmallDay = new DateTime(2032, 9, 25);
        private static readonly DateTime MixedMonthEnd = new DateTime(2032, 9, 30);

        /// <summary>
        /// April 2031: one agent of 12 people with a quiet day of 2, one of exactly 5, a developer's own agent in their own
        /// environment (1 person a day) and an agent Microsoft gave no people count for, in the same month as those small
        /// lines. August 2032: the usage reports' lines with no people count, one of them in that developer's environment,
        /// beside a line of 9 people. September 2032: a line with no count, a line of 6 and an older line of 2. Seeded with
        /// the database: every floor test reads these months, and no other test does.
        /// </summary>
        private static void SeedFloorRows() =>
            Seed(
                Row(FloorDay1, "agent-helpdesk", "Contoso helpdesk", 10m, SharedEnvironment, "Contoso shared", users: 12),
                Row(FloorDay2, "agent-helpdesk", "Contoso helpdesk", 4m, SharedEnvironment, "Contoso shared", users: 2),
                Row(FloorDay1, "agent-hr", "Contoso HR", 6m, SharedEnvironment, "Contoso shared", users: 5),
                Row(FloorDay1, "agent-sandbox", "Contoso sandbox bot", 3m, DeveloperEnvironment, "Contoso dev sandbox", users: 1),
                Row(FloorDay2, "agent-sandbox", "Contoso sandbox bot", 2m, DeveloperEnvironment, "Contoso dev sandbox",
                    feature: "Tenant graph grounding", users: 1),
                Row(FloorDay3, "agent-uncounted", "Contoso uncounted", 8m, SharedEnvironment, "Contoso shared", users: null),
                Row(ReportMonthDay1, "agent-reports", "Contoso reports agent", 7m, SharedEnvironment, "Contoso shared", users: null),
                Row(ReportMonthDay2, "agent-planner", "Contoso planner", 5m, DeveloperEnvironment, "Contoso dev sandbox", users: null),
                Row(ReportMonthDay2, "agent-helpdesk", "Contoso helpdesk", 4m, SharedEnvironment, "Contoso shared", users: 9),
                Row(MixedMonthUncountedDay, "agent-reports", "Contoso reports agent", 20m, SharedEnvironment, "Contoso shared", users: null),
                Row(MixedMonthCountedDay, "agent-hr", "Contoso HR", 8m, SharedEnvironment, "Contoso shared", users: 6),
                Row(MixedMonthSmallDay, "agent-legacy", "Contoso legacy bot", 3m, SharedEnvironment, "Contoso shared", users: 2));

        /// <summary>The Agent costs API over the scratch database, for a reader holding <paramref name="roles"/>.</summary>
        private static PortalTestHost AgentCostsHost(params string[] roles) =>
            new PortalTestHost(
                new[] { typeof(AgentCostsAPIController) },
                PortalTestHost.SignedIn(roles),
                PortalAccessPolicy.Enforcing,
                type => new AgentCostsAPIController(NewStore(), () => new ImportTaskSettings()));

        private static async Task<JToken> GetAsync(PortalTestHost host, string path, DateTime? from = null, DateTime? to = null)
        {
            var separator = path.Contains("?") ? "&" : "?";
            var url = "api/AgentCosts/" + path + separator
                + "from=" + (from ?? FloorDay1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                + "&to=" + (to ?? FloorDay3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var response = await host.Client.GetAsync(url);
            var body = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, url + ": " + body);
            return JToken.Parse(body);
        }

        /// <summary>Every people count in the answers, wherever it sits, so none of 1-4 can hide in a field a test did not name.</summary>
        private static IEnumerable<int> PeopleCountsIn(params JToken[] answers) => answers
            .SelectMany(a => a is JContainer container ? container.DescendantsAndSelf() : Enumerable.Empty<JToken>())
            .OfType<JProperty>()
            .Where(p => p.Name == "distinctUsers" || p.Name == "peakDistinctUsers" || p.Name == "peakDistinctUsersOnASlice")
            .Where(p => p.Value.Type == JTokenType.Integer)
            .Select(p => (int)p.Value);

        /// <summary>A figure withheld from the reader: null on the wire - never zero.</summary>
        private static void AssertWithheld(JToken answer, string figure, string because)
        {
            var value = answer[figure];
            Assert.IsTrue(value == null || value.Type == JTokenType.Null, because + " " + figure + " was " + value);
        }

        [TestMethod]
        public async Task AReaderWithoutSeePii_IsGivenOnlySlicesOfFiveOrMorePeople_WithSmallAgentsAndEnvironmentsCombinedIntoOneRowWithoutFigures()
        {
            using (var host = AgentCostsHost())
            {
                var summary = await GetAsync(host, "summary");
                Assert.AreEqual(16m, (decimal)summary["billedCredits"],
                    "Only the 12- and the 5-person slices count: the helpdesk's quiet day and the sandbox are left out, and so is "
                    + "the uncounted agent, whose line falls in the same month as theirs.");
                Assert.AreEqual(2, (int)summary["distinctAgents"]);
                Assert.AreEqual(1, (int)summary["distinctEnvironments"], "The developer's environment is in no figure.");
                Assert.AreEqual(1, (int)summary["daysWithUsage"]);
                Assert.AreEqual(12, (int)summary["peakDistinctUsersOnASlice"]);
                Assert.AreEqual(5, (int)summary["minPeoplePerSlice"]);
                Assert.IsTrue((bool)summary["smallSlicesWithheld"], "The page must say slices were left out, or its totals read as complete.");
                Assert.IsFalse((bool)summary["withheld"]);

                var trend = (JArray)await GetAsync(host, "trend");
                Assert.AreEqual(1, trend.Count, "Days whose slices are all small are left out, never drawn as zero.");
                Assert.AreEqual(16m, (decimal)trend[0]["billedCredits"]);

                var byAgent = (JArray)await GetAsync(host, "breakdown?dimension=agent");
                CollectionAssert.AreEqual(new[] { "agent-helpdesk", "agent-hr", null }, byAgent.Select(r => (string)r["key"]).ToList());
                Assert.AreEqual(10m, (decimal)byAgent[0]["billedCredits"], "The helpdesk's 2-person day is not in its row.");
                Assert.AreEqual(1, (int)byAgent[0]["activeDays"]);
                Assert.AreEqual(6m, (decimal)byAgent[1]["billedCredits"], "Five people is enough.");
                var combined = byAgent[2];
                Assert.IsTrue((bool)combined["withheld"]);
                Assert.AreEqual(2, (int)combined["folded"], "The sandbox agent, and the agent with no people count in a month with small lines.");
                Assert.IsNull((string)combined["label"]);
                foreach (var figure in new[] { "billedCredits", "nonBilledCredits", "activeDays", "peakDistinctUsers" })
                {
                    AssertWithheld(combined, figure, "On the combined row, withheld - never zero:");
                }

                var byEnvironment = (JArray)await GetAsync(host, "breakdown?dimension=environment");
                CollectionAssert.AreEqual(new[] { SharedEnvironment, null }, byEnvironment.Select(r => (string)r["key"]).ToList());
                Assert.AreEqual(1, (int)byEnvironment[1]["folded"], "The developer's own environment is combined, without its name.");
                Assert.IsFalse(byEnvironment.ToString().Contains("Contoso dev sandbox"), "The environment's name identifies its developer.");

                var detail = await GetAsync(host, "detail");
                Assert.AreEqual(2, (int)detail["totalRows"], "Only the two slices of five or more people are billed lines.");
                CollectionAssert.AreEquivalent(new[] { "agent-helpdesk", "agent-hr" }, detail["rows"].Select(r => (string)r["agentId"]).ToList());
                Assert.IsTrue((bool)detail["smallSlicesWithheld"]);

                var options = await GetAsync(host, "filters");
                CollectionAssert.AreEquivalent(new[] { "agent-helpdesk", "agent-hr" }, options["agents"].Select(a => (string)a["id"]).ToList(),
                    "A picker never offers a value that could only answer 'withheld', or the name of a personal agent.");
                CollectionAssert.AreEqual(new[] { SharedEnvironment }, options["environments"].Select(e => (string)e["id"]).ToList());

                var counts = PeopleCountsIn(summary, trend, byAgent, byEnvironment, detail).ToList();
                Assert.IsTrue(counts.Count > 0);
                Assert.IsTrue(counts.All(c => c >= 5), "No people count under five reaches this reader: " + string.Join(", ", counts));
            }
        }

        [TestMethod]
        public async Task AReaderWithoutSeePii_NarrowingOrSearchingToAGroupOfFewerThanFivePeople_GetsItsFiguresWithheld_NeverZero()
        {
            using (var host = AgentCostsHost())
            {
                foreach (var narrowing in new[] { "agentId=agent-sandbox", "environmentId=" + DeveloperEnvironment, "search=sandbox",
                    "agentId=agent-uncounted", "feature=Tenant%20graph%20grounding" })
                {
                    var summary = await GetAsync(host, "summary?" + narrowing);
                    Assert.IsTrue((bool)summary["withheld"], narrowing + ": withheld");
                    foreach (var figure in new[] { "billedCredits", "nonBilledCredits", "distinctAgents", "distinctEnvironments", "daysWithUsage",
                        "peakDistinctUsersOnASlice", "unclassifiedHarnessCredits" })
                    {
                        AssertWithheld(summary, figure, narrowing + ": withheld, never zero:");
                    }

                    Assert.AreEqual(0, ((JArray)await GetAsync(host, "trend?" + narrowing)).Count, narrowing + ": no day of it is drawn.");

                    var byAgent = (JArray)await GetAsync(host, "breakdown?dimension=agent&" + narrowing);
                    Assert.AreEqual(1, byAgent.Count, narrowing);
                    Assert.IsTrue((bool)byAgent[0]["withheld"], narrowing + ": only the combined row, without figures.");

                    var detail = await GetAsync(host, "detail?" + narrowing);
                    Assert.AreEqual(0, (int)detail["totalRows"], narrowing);
                    Assert.IsTrue((bool)detail["smallSlicesWithheld"], narrowing + ": the empty list says why.");
                }

                // A narrowing to a group of enough people is answered, from its slices of enough people.
                var helpdesk = await GetAsync(host, "summary?agentId=agent-helpdesk");
                Assert.AreEqual(10m, (decimal)helpdesk["billedCredits"]);
                Assert.IsTrue((bool)helpdesk["smallSlicesWithheld"], "Its 2-person day is left out, and the page says so.");

                // Nothing billed at all is zero, not withheld: there is nobody to protect.
                var nobody = await GetAsync(host, "summary?agentId=agent-not-in-this-tenant");
                Assert.IsFalse((bool)nobody["withheld"]);
                Assert.IsFalse((bool)nobody["smallSlicesWithheld"]);
                Assert.AreEqual(0m, (decimal)nobody["billedCredits"]);
            }
        }

        [TestMethod]
        public async Task ForAReaderWithoutSeePii_NoTotalLessTheFiguresShown_GivesBackAWithheldSlice()
        {
            using (var host = AgentCostsHost())
            {
                var total = (decimal)(await GetAsync(host, "summary"))["billedCredits"];

                // The withheld slices (17 credits) are in no figure, so every total equals the figures shown beside it.
                foreach (var dimension in new[] { "agent", "environment", "feature" })
                {
                    var rows = (JArray)await GetAsync(host, "breakdown?dimension=" + dimension);
                    Assert.AreEqual(total, rows.Where(r => !(bool)r["withheld"]).Sum(r => (decimal)r["billedCredits"]),
                        dimension + ": the total less the rows shown is nothing, not the combined row's credits.");
                }

                var detail = await GetAsync(host, "detail?pageSize=500");
                Assert.AreEqual(total, detail["rows"].Sum(r => (decimal)r["billedCredits"]), "The total less the billed lines shown is nothing.");
                Assert.AreEqual(total, ((JArray)await GetAsync(host, "trend")).Sum(p => (decimal)p["billedCredits"]));

                var agent = await GetAsync(host, "summary?agentId=agent-helpdesk");
                var agentLines = await GetAsync(host, "detail?agentId=agent-helpdesk");
                Assert.AreEqual((decimal)agent["billedCredits"], agentLines["rows"].Sum(r => (decimal)r["billedCredits"]),
                    "An agent's total less its billed lines does not give back its 2-person day.");

                // One period less a shorter one gives back only days of enough people.
                var twoDays = (decimal)(await GetAsync(host, "summary", FloorDay1, FloorDay2))["billedCredits"];
                var oneDay = (decimal)(await GetAsync(host, "summary", FloorDay1, FloorDay1))["billedCredits"];
                Assert.AreEqual(0m, twoDays - oneDay, "The second day's slices are all small, so adding the day adds nothing.");
                var shared = (decimal)(await GetAsync(host, "summary?environmentId=" + SharedEnvironment))["billedCredits"];
                Assert.AreEqual(total, shared, "Everything less one environment does not give back the developer's own environment.");
            }
        }

        [TestMethod]
        public async Task AReaderWithSeePii_IsGivenEverySlice_AsBefore()
        {
            using (var host = AgentCostsHost(PortalRoles.SeePii))
            {
                var summary = await GetAsync(host, "summary");
                Assert.AreEqual(33m, (decimal)summary["billedCredits"], "Every slice, small or uncounted.");
                Assert.AreEqual(4, (int)summary["distinctAgents"]);
                Assert.AreEqual(3, (int)summary["daysWithUsage"]);
                Assert.AreEqual(JTokenType.Null, summary["minPeoplePerSlice"].Type);
                Assert.IsFalse((bool)summary["smallSlicesWithheld"]);
                Assert.IsFalse((bool)summary["withheld"]);

                Assert.AreEqual(3, ((JArray)await GetAsync(host, "trend")).Count);

                var byAgent = (JArray)await GetAsync(host, "breakdown?dimension=agent");
                Assert.AreEqual(4, byAgent.Count, "No combined row.");
                Assert.IsTrue(byAgent.All(r => !(bool)r["withheld"]));
                Assert.AreEqual(1, (int)byAgent.Single(r => (string)r["key"] == "agent-sandbox")["peakDistinctUsers"]);

                var detail = await GetAsync(host, "detail");
                Assert.AreEqual(6, (int)detail["totalRows"]);
                Assert.IsFalse((bool)detail["smallSlicesWithheld"]);

                var sandbox = await GetAsync(host, "summary?agentId=agent-sandbox");
                Assert.AreEqual(5m, (decimal)sandbox["billedCredits"]);

                Assert.AreEqual(4, (await GetAsync(host, "filters"))["agents"].Count());
            }
        }

        [TestMethod]
        public async Task ALineWithNoPeopleCount_IsShownToAReaderWithoutSeePii_LikeAzureCosts_InAMonthWithNoLineOfFewerThanFivePeople()
        {
            using (var host = AgentCostsHost())
            using (var seePii = AgentCostsHost(PortalRoles.SeePii))
            {
                var summary = await GetAsync(host, "summary", ReportMonthDay1, ReportMonthEnd);
                Assert.AreEqual(16m, (decimal)summary["billedCredits"], "Every line: the two with no people count and the 9-person one.");
                Assert.AreEqual(16m, (decimal)(await GetAsync(seePii, "summary", ReportMonthDay1, ReportMonthEnd))["billedCredits"],
                    "The same figure a reader with See PII is given.");
                Assert.AreEqual(3, (int)summary["distinctAgents"]);
                Assert.AreEqual(2, (int)summary["distinctEnvironments"]);
                Assert.AreEqual(2, (int)summary["daysWithUsage"]);
                Assert.AreEqual(9, (int)summary["peakDistinctUsersOnASlice"]);
                Assert.IsFalse((bool)summary["smallSlicesWithheld"], "Nothing was left out, so no note says it was.");
                Assert.IsFalse((bool)summary["withheld"]);

                var trend = (JArray)await GetAsync(host, "trend", ReportMonthDay1, ReportMonthEnd);
                CollectionAssert.AreEqual(new[] { 7m, 9m }, trend.Select(p => (decimal)p["billedCredits"]).ToList());

                var byAgent = (JArray)await GetAsync(host, "breakdown?dimension=agent", ReportMonthDay1, ReportMonthEnd);
                CollectionAssert.AreEqual(new[] { "agent-reports", "agent-planner", "agent-helpdesk" }, byAgent.Select(r => (string)r["key"]).ToList(),
                    "Billing per agent, with no person in it: no row is combined or withheld.");
                Assert.IsTrue(byAgent.All(r => !(bool)r["withheld"]));

                var byEnvironment = (JArray)await GetAsync(host, "breakdown?dimension=environment", ReportMonthDay1, ReportMonthEnd);
                CollectionAssert.AreEquivalent(new[] { SharedEnvironment, DeveloperEnvironment }, byEnvironment.Select(r => (string)r["key"]).ToList());
                StringAssert.Contains(byEnvironment.ToString(), "Contoso dev sandbox", "Shown under its name, as an Azure resource group is.");

                var detail = await GetAsync(host, "detail", ReportMonthDay1, ReportMonthEnd);
                Assert.AreEqual(3, (int)detail["totalRows"], "Every billed line is listed, counted and exported.");
                Assert.AreEqual(16m, detail["rows"].Sum(r => (decimal)r["billedCredits"]));
                Assert.IsFalse((bool)detail["smallSlicesWithheld"]);

                var options = await GetAsync(host, "filters", ReportMonthDay1, ReportMonthEnd);
                CollectionAssert.AreEquivalent(new[] { "agent-helpdesk", "agent-planner", "agent-reports" }, options["agents"].Select(a => (string)a["id"]).ToList());
            }
        }

        [TestMethod]
        public async Task InAMonthWithALineOfFewerThanFivePeople_ItsLinesWithNoPeopleCountAreWithheldToo_SoTheMonthsTotalCannotGiveItBack()
        {
            using (var host = AgentCostsHost())
            using (var seePii = AgentCostsHost(PortalRoles.SeePii))
            {
                var summary = await GetAsync(host, "summary", MixedMonthStart, MixedMonthEnd);
                Assert.AreEqual(8m, (decimal)summary["billedCredits"], "Only the 6-person line: the 2-person line, and the line with no count beside it.");
                Assert.IsTrue((bool)summary["smallSlicesWithheld"]);
                var month = (decimal)(await GetAsync(seePii, "summary", MixedMonthStart, MixedMonthEnd))["billedCredits"];
                Assert.AreEqual(31m, month);
                Assert.AreEqual(23m, month - (decimal)summary["billedCredits"],
                    "The month's tenant total (the capacity tiles' month to date) less the figures shown is the 2-person line together "
                    + "with the line with no count - never the 2-person line's 3 credits on their own.");

                var trend = (JArray)await GetAsync(host, "trend", MixedMonthStart, MixedMonthEnd);
                CollectionAssert.AreEqual(new[] { MixedMonthCountedDay }, trend.Select(p => (DateTime)p["date"]).ToList());

                var byAgent = (JArray)await GetAsync(host, "breakdown?dimension=agent", MixedMonthStart, MixedMonthEnd);
                CollectionAssert.AreEqual(new[] { "agent-hr", null }, byAgent.Select(r => (string)r["key"]).ToList());
                Assert.AreEqual(2, (int)byAgent[1]["folded"], "The 2-person agent and the agent with no count, in one row without figures.");
                AssertWithheld(byAgent[1], "billedCredits", "On the combined row, withheld - never zero:");

                var detail = await GetAsync(host, "detail", MixedMonthStart, MixedMonthEnd);
                Assert.AreEqual(1, (int)detail["totalRows"]);
                Assert.IsTrue((bool)detail["smallSlicesWithheld"]);
                CollectionAssert.AreEqual(new[] { "agent-hr" }, (await GetAsync(host, "filters", MixedMonthStart, MixedMonthEnd))["agents"]
                    .Select(a => (string)a["id"]).ToList());

                // Decided by the month, never the selection: a window or a narrowing that leaves the small line out still
                // withholds the line with no count beside it.
                foreach (var (narrowing, from, to) in new[]
                {
                    ("summary", MixedMonthUncountedDay, MixedMonthUncountedDay),
                    ("summary?agentId=agent-reports", MixedMonthStart, MixedMonthEnd),
                })
                {
                    var narrowed = await GetAsync(host, narrowing, from, to);
                    Assert.IsTrue((bool)narrowed["withheld"], narrowing);
                    AssertWithheld(narrowed, "billedCredits", narrowing + ": withheld, never zero:");
                    Assert.AreEqual(20m, (decimal)(await GetAsync(seePii, narrowing, from, to))["billedCredits"], narrowing + ": the control.");
                }

                // A month without a small line keeps its lines with no count, whatever month the window also takes.
                var twoMonths = await GetAsync(host, "summary", ReportMonthDay1, MixedMonthEnd);
                Assert.AreEqual(24m, (decimal)twoMonths["billedCredits"], "August's 16 and September's 8.");
            }
        }

        [TestMethod]
        public async Task AcrossNewYear_TheWholeMonthDecidesWithholding_WithoutDuplicatingShownLines()
        {
            var december = new DateTime(2033, 12, 31);
            var january = december.AddDays(1);
            const string selected = "agent-contoso-year-end";
            Seed(
                Row(december.AddDays(-30), "agent-small-a", "Contoso small A", 3m, users: 2),
                Row(december.AddDays(-1), "agent-small-b", "Contoso small B", 4m, users: 4),
                Row(december, selected, "Contoso year-end", 20m),
                Row(december, selected, "Contoso year-end", 8m, feature: "Action", users: 5),
                Row(january, selected, "Contoso year-end", 7m));

            using (var host = AgentCostsHost())
            {
                var summary = await GetAsync(host, "summary?agentId=" + selected, december, january);
                Assert.AreEqual(15m, (decimal)summary["billedCredits"], "Show the five-person line and January's uncounted line.");
                Assert.IsTrue((bool)summary["smallSlicesWithheld"], "December's uncounted line is withheld by two small lines outside both filters.");

                var detail = await GetAsync(host, "detail?agentId=" + selected, december, january);
                Assert.AreEqual(2, (int)detail["totalRows"]);
                Assert.IsTrue((bool)detail["smallSlicesWithheld"]);
                CollectionAssert.AreEquivalent(new[] { 8m, 7m }, detail["rows"].Select(r => (decimal)r["billedCredits"]).ToList());

                var januaryOnly = await GetAsync(host, "summary?agentId=" + selected, january, january);
                Assert.AreEqual(7m, (decimal)januaryOnly["billedCredits"]);
                Assert.IsFalse((bool)januaryOnly["smallSlicesWithheld"], "December's small lines cannot change January's floor.");
            }
        }

        /// <summary>
        /// Copilot spend and Copilot investment read the same ledger in SQL of their own (<see cref="CopilotStudioLedgerFloor"/>):
        /// the part of each figure a reader without See PII may be given is what the Agent costs page shows that reader.
        /// </summary>
        [TestMethod]
        public async Task CopilotSpendAndInvestment_ReadTheLedgerUnderTheSameFloor_AsTheAgentCostsPage()
        {
            Func<SqlConnection> connect = () => new SqlConnection(_database.ConnectionString);

            var breakdown = await new SqlCopilotSpendFactsSource(connect).GetStudioBreakdownAsync(ReportMonthDay1, MixedMonthEnd.AddDays(1),
                ReportUserScope.Everyone, CancellationToken.None);
            var days = breakdown.Days.ToDictionary(d => d.Date);
            Assert.AreEqual(5, days.Count);
            foreach (var shown in new[] { ReportMonthDay1, ReportMonthDay2, MixedMonthCountedDay })
            {
                Assert.AreEqual((double)days[shown].Credits, days[shown].ShownCredits, 1e-9, shown + ": every line is shown.");
                Assert.AreEqual(0, days[shown].WithheldLines, shown.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
            Assert.AreEqual(0d, days[MixedMonthUncountedDay].ShownCredits, "The line with no count, in a month with a small line, is withheld.");
            Assert.AreEqual(1, days[MixedMonthUncountedDay].WithheldLines);
            Assert.AreEqual(0d, days[MixedMonthSmallDay].ShownCredits, "The 2-person line is withheld.");
            Assert.AreEqual(1, days[MixedMonthSmallDay].WithheldLines);

            var developer = breakdown.Environments.Single(e => e.EnvironmentId == DeveloperEnvironment);
            Assert.AreEqual(5d, developer.ShownCredits, 1e-9, "The usage reports' line in a developer's own environment is shown, as on the Agent costs page.");
            var shared = breakdown.Environments.Single(e => e.EnvironmentId == SharedEnvironment);
            Assert.AreEqual(42d, (double)shared.Credits, 1e-9);
            Assert.AreEqual(19d, shared.ShownCredits, 1e-9, "August's 7 and 4 and September's 8.");
            Assert.AreEqual(2, shared.WithheldLines);
            Assert.AreEqual(3, shared.ShownDays);

            var agents = breakdown.Agents.ToDictionary(a => a.AgentId);
            Assert.AreEqual(27d, agents["agent-reports"].Credits, 1e-9);
            Assert.AreEqual(7d, agents["agent-reports"].ShownCredits, 1e-9, "August's line is shown; September's is withheld with the small one.");
            Assert.AreEqual(1, agents["agent-reports"].WithheldLines);
            Assert.AreEqual(0d, agents["agent-legacy"].ShownCredits);
            Assert.AreEqual(0, agents["agent-legacy"].ShownDays);

            // Copilot investment: the window's total and the equal-length period's before it, each floored the same way.
            var facts = new SqlCopilotInvestmentFactsSource(connect);
            var september = await facts.GetStudioFactsAsync(MixedMonthStart, MixedMonthEnd.AddDays(1), CancellationToken.None);
            Assert.AreEqual(31d, september.TenantCredits.Value, 1e-9);
            Assert.AreEqual(8d, september.TenantShownCredits.Value, 1e-9);
            Assert.AreEqual(2, september.TenantWithheldLines);
            Assert.AreEqual(16d, september.TenantPriorCredits.Value, 1e-9, "August, the 30 days before.");
            Assert.AreEqual(16d, september.TenantPriorShownCredits.Value, 1e-9);
            Assert.AreEqual(0, september.TenantPriorWithheldLines);

            var october = await facts.GetStudioFactsAsync(new DateTime(2032, 10, 1), new DateTime(2032, 10, 31), CancellationToken.None);
            Assert.IsNull(october.TenantCredits);
            Assert.AreEqual(31d, october.TenantPriorCredits.Value, 1e-9);
            Assert.AreEqual(8d, october.TenantPriorShownCredits.Value, 1e-9, "The period before is floored as the window is.");
            Assert.AreEqual(2, october.TenantPriorWithheldLines);
        }

        /// <summary>
        /// Why the periods of these two reports need no rounding though they overlap (#844, S3-3): a line is shown or withheld
        /// the same in every period that holds it, whatever else of its month the period holds. So one period less another is
        /// again a sum of shown lines.
        /// </summary>
        [TestMethod]
        public async Task ALedgerLine_IsShownOrWithheld_TheSameInEveryPeriodThatHoldsIt()
        {
            Func<SqlConnection> connect = () => new SqlConnection(_database.ConnectionString);
            var spend = new SqlCopilotSpendFactsSource(connect);
            var investment = new SqlCopilotInvestmentFactsSource(connect);
            Func<CopilotSpendDay, string> asShown = d =>
                string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd}: {1} shown, {2} withheld", d.Date, d.ShownCredits, d.WithheldLines);
            var longest = await spend.GetStudioBreakdownAsync(ReportMonthDay1, MixedMonthEnd.AddDays(1), ReportUserScope.Everyone, CancellationToken.None);
            Assert.AreEqual(2, longest.Days.Count(d => d.WithheldLines > 0), "The control: September's small line, and the uncounted one of its month.");

            foreach (var start in longest.Days.Select(d => d.Date))
            foreach (var end in new[] { MixedMonthEnd.AddDays(1), MixedMonthSmallDay }.Where(e => e > start))
            {
                var period = string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd} to {1:yyyy-MM-dd}", start, end);
                var held = longest.Days.Where(d => d.Date >= start && d.Date < end).OrderBy(d => d.Date).ToList();

                var days = (await spend.GetStudioBreakdownAsync(start, end, ReportUserScope.Everyone, CancellationToken.None)).Days;
                CollectionAssert.AreEqual(held.Select(asShown).ToList(), days.OrderBy(d => d.Date).Select(asShown).ToList(), period);

                var facts = await investment.GetStudioFactsAsync(start, end, CancellationToken.None);
                Assert.AreEqual(held.Sum(d => d.ShownCredits), facts.TenantShownCredits ?? 0, 1e-9, period);
                Assert.AreEqual(held.Sum(d => d.WithheldLines), facts.TenantWithheldLines, period);
            }
        }

        #endregion
    }

    /// <summary>The Agent costs report's window, as the API reads it from the query string (#851, R2-11).</summary>
    [TestClass]
    public class AgentCostsWindowTests
    {
        [TestMethod]
        public async Task TheWindowIsAtMost180Dates_CountingBothEnds()
        {
            var store = new CapturingStore();
            var controller = new AgentCostsAPIController(store, () => new ImportTaskSettings());

            await controller.Summary(from: "2026-01-01", to: "2026-06-29");
            Assert.AreEqual(new DateTime(2026, 1, 1), store.Query.FromUtc, "180 dates is the widest window, and is answered as asked.");
            Assert.AreEqual(new DateTime(2026, 6, 29), store.Query.ToUtc);

            await controller.Summary(from: "2026-01-01", to: "2026-06-30");
            Assert.AreEqual(new DateTime(2026, 6, 30), store.Query.ToUtc);
            Assert.AreEqual(new DateTime(2026, 1, 2), store.Query.FromUtc, "181 dates is one too many, so the oldest is dropped.");

            await controller.Summary(from: "2025-01-01", to: "2026-06-30");
            Assert.AreEqual(180, (store.Query.ToUtc - store.Query.FromUtc).TotalDays + 1, "A wider request is answered with 180 dates.");
        }

        private sealed class CapturingStore : IAgentCostReportStore
        {
            internal AgentCostQuery Query { get; private set; }

            private Task<T> Capture<T>(AgentCostQuery query, T result)
            {
                Query = query;
                return Task.FromResult(result);
            }

            public Task<AgentCostAvailability> GetAvailabilityAsync(bool copilotStudioCreditsEnabled, bool azureCostsEnabled) =>
                Task.FromResult(new AgentCostAvailability());
            public Task<AgentCostSummary> GetSummaryAsync(AgentCostQuery query) => Capture(query, new AgentCostSummary());
            public Task<List<AgentCostDailyPoint>> GetDailyTrendAsync(AgentCostQuery query) => Capture(query, new List<AgentCostDailyPoint>());
            public Task<List<AgentCostBreakdownRow>> GetBreakdownAsync(AgentCostQuery query, string dimension, int top) =>
                Capture(query, new List<AgentCostBreakdownRow>());
            public Task<AgentCostDetailPage> GetDetailAsync(AgentCostQuery query) => Capture(query, new AgentCostDetailPage());
            public Task<List<AzureCostBreakdownRow>> GetAzureBreakdownAsync(AgentCostQuery query, string dimension, int top) =>
                Capture(query, new List<AzureCostBreakdownRow>());
            public Task<AgentCostFilterOptions> GetFilterOptionsAsync(AgentCostQuery query) => Capture(query, new AgentCostFilterOptions());
        }
    }
}
