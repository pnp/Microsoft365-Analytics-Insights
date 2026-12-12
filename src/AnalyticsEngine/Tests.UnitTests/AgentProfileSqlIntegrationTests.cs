extern alias AnalyticsWeb;

using Common.Entities;
using Common.Entities.AgentProfile;
using Common.Entities.Copilot;
using Common.Entities.CopilotSpend;
using Common.Entities.Entities.AgentCosts;
using Common.Entities.Entities.AuditLog;
using Common.Entities.UserFilters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Data.Entity.Migrations;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Runtime.Caching;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using AgentProfileController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.AgentProfileAPIController;
using AgentProfileWindow = AnalyticsWeb::Web.AnalyticsWeb.Controllers.AgentProfileWindow;
using Configuration = Common.Entities.Migrations.Configuration;
using GlobalFilterProviders = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.GlobalFilterProviders;
using PortalAccessPolicy = AnalyticsWeb::Web.AnalyticsWeb.Security.PortalAccessPolicy;
using PortalRoles = AnalyticsWeb::Web.AnalyticsWeb.Security.PortalRoles;
using ReportScopeResolver = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.ReportScopeResolver;
using SummaryCache = AnalyticsWeb::Web.AnalyticsWeb.Models.SharedComputation<Common.Entities.AgentProfile.AgentProfileSummary>;
using WebApiCompatibleJson = AnalyticsWeb::Web.AnalyticsWeb.WebApiCompatibleJson;

namespace Tests.UnitTests
{
    /// <summary>
    /// Runs the agent profile's SQL (milestone 28) against a real, throwaway, fully migrated database: the statements read
    /// temporary tables across commands and EF6 maps their columns by name at run time, so compiling proves nothing.
    /// </summary>
    /// <remarks>
    /// One seeded tenant, all synthetic. The agent under test is stored on two <c>copilot_agents</c> rows, as a build before
    /// #699 could store it, and used by six people over three dates, with every kind of record the counts must leave out: a
    /// turn's extra record, maker testing in the Copilot Studio test pane, another agent's turns and a turn outside the period.
    /// </remarks>
    [TestClass]
    [TestCategory("SqlIntegration")]
    public class AgentProfileSqlIntegrationTests
    {
        private const string MasterConnection =
            @"Data Source=(localdb)\MSSQLLocalDB;Initial Catalog=master;Integrated Security=true;TrustServerCertificate=True";

        private const string AgentKey = "CopilotStudio.Declarative.00000000-0000-0000-0000-0000000000a1";
        private const string OtherAgentKey = "CopilotStudio.Declarative.00000000-0000-0000-0000-0000000000a2";
        private const string IdleAgentKey = "CopilotStudio.Declarative.00000000-0000-0000-0000-0000000000a3";
        private const string UnknownAgentKey = "CopilotStudio.Declarative.00000000-0000-0000-0000-0000000000ff";

        /// <summary>An agent its own test seeds, used by six people of whom a purge deletes one mid-summary.</summary>
        private const string PurgedAgentKey = "CopilotStudio.Declarative.00000000-0000-0000-0000-0000000000a4";

        /// <summary>A billing id exactly as wide as <c>copilot_studio_credit_daily.agent_id</c>, as one cut to fit would be stored.</summary>
        private static readonly string LedgerAgentIdWidth = ("CopilotStudio.Contoso." + new string('0', 200)).Substring(0, 200);

        /// <summary>A billing id the ledger stores only with a trailing space, which <c>=</c> alone ignores (#955 review).</summary>
        private const string SpacedLedgerKey = "CopilotStudio.Declarative.00000000-0000-0000-0000-0000000000b1";

        /// <summary>The first 199 characters of a billing id the ledger stores 200 characters wide, ending in a space.</summary>
        private static readonly string CutSpacedLedgerKey = ("CopilotStudio.Contoso.Spaced." + new string('1', 200)).Substring(0, 199);

        /// <summary>An agent its own test seeds, whose key the ledger also stores with a trailing space, as another id.</summary>
        private const string PairedAgentKey = "CopilotStudio.Declarative.00000000-0000-0000-0000-0000000000c2";

        /// <summary>The clock every test runs at. The default period is the 28 dates ending on its date.</summary>
        private static readonly DateTime Now = new DateTime(2026, 9, 30, 12, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Today = Now.Date;

        private static string _database;
        private static string _connectionString;
        private static readonly Dictionary<string, int> UserIds = new Dictionary<string, int>(StringComparer.Ordinal);

        [ClassInitialize]
        public static void CreateSeededDatabase(TestContext context)
        {
            _database = "AgentProfileIntegration_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            _connectionString =
                $@"Data Source=(localdb)\MSSQLLocalDB;Initial Catalog={_database};Integrated Security=true;MultipleActiveResultSets=True;TrustServerCertificate=True";

            Execute(MasterConnection, ScratchDatabase.CreateDatabaseSql(_database));
            new DbMigrator(new Configuration
            {
                TargetDatabase = new System.Data.Entity.Infrastructure.DbConnectionInfo(_connectionString, "Microsoft.Data.SqlClient")
            }).Update();

            Seed();
        }

        [ClassCleanup]
        public static void DropDatabase()
        {
            if (_database == null) return;
            SqlConnection.ClearAllPools();
            Execute(MasterConnection,
                $"IF DB_ID('{_database}') IS NOT NULL BEGIN " +
                $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]; END");
        }

        #region The summary

        [TestMethod]
        public async Task TheSummary_CountsEachTurnOnce_WithoutMakerTesting_OtherAgentsOrOtherDates_AcrossEveryRowTheKeyIsStoredOn()
        {
            var summary = await NewController().BuildSummaryAsync(AgentKey, DefaultWindow(), null, CancellationToken.None);

            Assert.IsNotNull(summary);
            Assert.AreEqual("Contoso Travel Assistant", summary.Agent.Name, "The most recently seen of the key's names.");
            CollectionAssert.AreEqual(new[] { "Contoso Travel Helper" }, summary.Agent.OtherNames);
            Assert.AreEqual(CopilotAgentOriginKeys.CustomerBuilt, summary.Agent.OriginKey);
            Assert.AreEqual(CopilotSpendAgentKindKeys.Declarative, summary.Agent.KindKey);
            Assert.IsFalse(summary.Scoped);

            Assert.AreEqual(10L, summary.Turns,
                "Ada 3 (a turn's extra record and maker testing left out), Eve 2, Ben, Cy, Dee and Fay 1 each, and 1 turn no person was found for.");
            Assert.AreEqual(6, summary.Users, "The turn no person was found for adds no one to the people.");
            Assert.AreEqual(1L, summary.UnattributedTurns, "The floor is told about the turn no person was found for.");
            Assert.AreEqual(3, summary.ActiveDays);
            Assert.AreEqual(Today.AddDays(-5), summary.FirstActiveDate);
            Assert.AreEqual(Today.AddDays(-1), summary.LastActiveDate);
            CollectionAssert.AreEqual(
                new[] { $"{Today.AddDays(-5):yyyy-MM-dd}|2|1", $"{Today.AddDays(-2):yyyy-MM-dd}|3|2", $"{Today.AddDays(-1):yyyy-MM-dd}|5|4" },
                summary.Trend.Select(d => $"{d.Date:yyyy-MM-dd}|{d.Turns}|{d.Users}").ToArray());

            CollectionAssert.AreEqual(new[] { "Sales|5|8", "Finance|1|1" }, summary.Departments.Select(d => $"{d.Name}|{d.Users}|{d.Turns}").ToArray(),
                "\" Sales \" and \"Sales\" are one department, as every report groups them; the departments add up to the people.");
        }

        [TestMethod]
        public async Task TheSummary_IsTheAgentsOwnInThePeriodAsked_BothEndsIncluded()
        {
            var controller = NewController();

            var oneDate = await controller.BuildSummaryAsync(AgentKey, new AgentProfileWindow(Today.AddDays(-5), Today.AddDays(-5)), null, CancellationToken.None);
            Assert.AreEqual(2L, oneDate.Turns);
            Assert.AreEqual(1, oneDate.Users);

            var twoDates = await controller.BuildSummaryAsync(AgentKey, new AgentProfileWindow(Today.AddDays(-2), Today.AddDays(-1)), null, CancellationToken.None);
            Assert.AreEqual(8L, twoDates.Turns);
            Assert.AreEqual(5, twoDates.Users);

            var other = await controller.BuildSummaryAsync(OtherAgentKey, DefaultWindow(), null, CancellationToken.None);
            Assert.AreEqual(1L, other.Turns, "Gus's turn with the other agent is that agent's alone.");
            Assert.AreEqual("Contoso Expenses", other.Agent.Name);

            var wide = await controller.BuildSummaryAsync(AgentKey, new AgentProfileWindow(Today.AddDays(-179), Today), null, CancellationToken.None);
            Assert.AreEqual(10L, wide.Turns, "The turn 200 days ago is outside even the widest period.");
        }

        [TestMethod]
        public async Task AnAgentNobodyUsedInThePeriod_HasAProfileOfNoActivity_AndAKeyNoRecordCarried_HasNone()
        {
            var controller = NewController();

            var idle = await controller.BuildSummaryAsync(IdleAgentKey, DefaultWindow(), null, CancellationToken.None);
            Assert.IsNotNull(idle);
            Assert.AreEqual(0L, idle.Turns);
            Assert.AreEqual(0, idle.Users);
            Assert.AreEqual(0, idle.Trend.Count);
            Assert.AreEqual(0, idle.Departments.Count);
            Assert.IsFalse(AgentProfileFloor.ForReader(idle, 5).Withheld, "No activity is not a small group.");

            Assert.IsNull(await controller.BuildSummaryAsync(UnknownAgentKey, DefaultWindow(), null, CancellationToken.None));
            Assert.IsNull(await controller.BuildPeopleAsync(UnknownAgentKey, DefaultWindow(), null, CancellationToken.None));
            Assert.IsNull(await controller.BuildSummaryAsync("Contoso Travel Assistant", DefaultWindow(), null, CancellationToken.None),
                "A display name is not an agent's key.");
        }

        [TestMethod]
        public async Task TheGlobalFilter_NarrowsEveryFigure_ToThePeopleItHolds()
        {
            var scope = ReportUserScope.ForUsers(new[] { UserIds["ada"], UserIds["fay"] });

            var summary = await NewController().BuildSummaryAsync(AgentKey, DefaultWindow(), scope, CancellationToken.None);

            Assert.IsTrue(summary.Scoped);
            Assert.AreEqual(4L, summary.Turns, "Ada's 3 and Fay's 1; a turn no person was found for is in no filtered view.");
            Assert.AreEqual(2, summary.Users);
            CollectionAssert.AreEqual(
                new[] { $"{Today.AddDays(-5):yyyy-MM-dd}|1|1", $"{Today.AddDays(-2):yyyy-MM-dd}|2|1", $"{Today.AddDays(-1):yyyy-MM-dd}|1|1" },
                summary.Trend.Select(d => $"{d.Date:yyyy-MM-dd}|{d.Turns}|{d.Users}").ToArray());
            CollectionAssert.AreEqual(new[] { "Finance|1|1", "Sales|1|3" }, summary.Departments.Select(d => $"{d.Name}|{d.Users}|{d.Turns}").OrderBy(s => s).ToArray());

            var people = await NewController().BuildPeopleAsync(AgentKey, DefaultWindow(), scope, CancellationToken.None);
            Assert.IsTrue(people.Scoped);
            CollectionAssert.AreEqual(new[] { "ada@contoso.com", "fay@contoso.com" }, people.People.Select(p => p.UserPrincipalName).ToArray());

            var nobody = await NewController().BuildSummaryAsync(AgentKey, DefaultWindow(), ReportUserScope.ForUsers(new int[0]), CancellationToken.None);
            Assert.AreEqual(0L, nobody.Turns);
            Assert.AreEqual(0, nobody.Users);
        }

        [TestMethod]
        public async Task ThePeople_AreRankedByTurnsThenActiveDates_WithTheirDepartmentAndJobTitle_AndNoCost()
        {
            var people = await NewController().BuildPeopleAsync(AgentKey, DefaultWindow(), null, CancellationToken.None);

            Assert.IsFalse(people.Scoped);
            Assert.IsFalse(people.MorePeople);
            CollectionAssert.AreEqual(
                new[]
                {
                    $"ada@contoso.com|Sales|Analyst|3|2|{Today.AddDays(-1):yyyy-MM-dd}",
                    $"eve@contoso.com|Sales||2|1|{Today.AddDays(-1):yyyy-MM-dd}",
                    $"ben@contoso.com|Sales||1|1|{Today.AddDays(-2):yyyy-MM-dd}",
                    $"cy@contoso.com|Sales||1|1|{Today.AddDays(-1):yyyy-MM-dd}",
                    $"dee@contoso.com|Sales||1|1|{Today.AddDays(-1):yyyy-MM-dd}",
                    $"fay@contoso.com|Finance||1|1|{Today.AddDays(-5):yyyy-MM-dd}",
                },
                people.People.Select(p => $"{p.UserPrincipalName}|{p.Department}|{p.JobTitle}|{p.Turns}|{p.ActiveDays}|{p.LastActiveDate:yyyy-MM-dd}").ToArray());
            Assert.IsNull(typeof(AgentProfilePerson).GetProperties().FirstOrDefault(p =>
                    p.Name.IndexOf("cost", StringComparison.OrdinalIgnoreCase) >= 0 || p.Name.IndexOf("credit", StringComparison.OrdinalIgnoreCase) >= 0),
                "No supported source bills an agent per person, so no person is given a cost.");
        }

        [TestMethod]
        public async Task TheDepartments_AddUpToThePeriodsPeople_EvenWhenAPurgeDeletesSomeonesUserRowBeforeTheyAreRead()
        {
            // Its own agent and people, so the shared seed is untouched. The person the purge deletes makes three turns and
            // everyone else two, so their turns can be told apart; no turn lacks a person, so nothing else hides a department.
            int purgedUserId;
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var operation = db.event_operations.Single(o => o.Name == "CopilotInteraction");
                var research = new UserDepartment { Name = "Research" };
                var people = new[] { "hal", "ivy", "jo", "kim", "lou", "max" }
                    .Select(name => new User { UserPrincipalName = name + "@contoso.com", Department = research })
                    .ToList();
                foreach (var person in people) db.users.Add(person);
                var agent = new CopilotAgent { AgentID = PurgedAgentKey, Name = "Contoso Research Assistant" };
                db.CopilotAgents.Add(agent);
                db.SaveChanges();

                foreach (var person in people)
                {
                    Turn(db, operation, person, agent, Today.AddDays(-3).AddHours(9));
                    Turn(db, operation, person, agent, Today.AddDays(-3).AddHours(10));
                }
                var purged = people.Last();
                Turn(db, operation, purged, agent, Today.AddDays(-3).AddHours(11));
                db.SaveChanges();
                purgedUserId = purged.ID;
            }

            var purge = new PurgeBeforeDepartmentsInterceptor(purgedUserId);
            System.Data.Entity.Infrastructure.Interception.DbInterception.Add(purge);
            AgentProfileSummary built;
            try
            {
                built = await NewController().BuildSummaryAsync(PurgedAgentKey, DefaultWindow(), null, CancellationToken.None);
            }
            finally
            {
                System.Data.Entity.Infrastructure.Interception.DbInterception.Remove(purge);
            }

            Assert.AreEqual(1, purge.Purges, "The person was deleted after the grain was filled and before the departments were read.");
            Assert.AreEqual(6, built.Users, "All six people were there when the grain was filled.");
            Assert.AreEqual(13L, built.Turns);
            Assert.AreEqual(0L, built.UnattributedTurns);
            Assert.AreEqual(built.Users, built.Departments.Sum(d => d.Users), "The departments add up to the period's people.");
            Assert.AreEqual(built.Turns - built.UnattributedTurns, built.Departments.Sum(d => d.Turns),
                "The departments add up to the period's turns a person was found for.");
            CollectionAssert.AreEqual(new[] { "Research|5|10", "|1|3" }, built.Departments.Select(d => $"{d.Name}|{d.Users}|{d.Turns}").ToArray(),
                "The person whose users row is gone counts in the row of people with no department.");

            var floored = AgentProfileFloor.ForReader(built, ReportScopeResolver.MinimumPeopleWithoutSeePii);
            Assert.IsFalse(floored.Withheld, "Six people used the agent.");
            var peopleNotInADepartmentShown = floored.Users.Value - floored.Departments.Sum(d => d.Users);
            Assert.IsFalse(peopleNotInADepartmentShown > 0 && peopleNotInADepartmentShown < ReportScopeResolver.MinimumPeopleWithoutSeePii,
                $"The period's people less the departments shown are {peopleNotInADepartmentShown}, which is one to four people.");
        }

        #endregion

        #region The costs

        [TestMethod]
        public async Task TheCosts_AreTheLedgerLinesCarryingExactlyTheKey_HeldToTheLedgerFloor_AndNeverPerPerson()
        {
            var controller = NewController();

            var full = await controller.BuildCostsAsync(AgentKey, DefaultWindow(), seePii: true, CancellationToken.None);
            Assert.IsNull(full.MinPeople);
            Assert.AreEqual(AgentProfileCreditStates.Matched, full.StudioCredits.State);
            Assert.AreEqual(16m, full.StudioCredits.BilledCredits, "10.5 + 4 + 1.5; the other agent's line and the line by name only are not this agent's.");
            CollectionAssert.AreEqual(new[] { "env-a|12.0", "env-b|4.0" },
                full.StudioCredits.Environments.Select(e => $"{e.EnvironmentId}|{e.BilledCredits:0.0}").ToArray());
            Assert.AreEqual(AgentProfileAzureStates.NotAttributable, full.AzureSpend.State);

            var floored = await controller.BuildCostsAsync(AgentKey, DefaultWindow(), seePii: false, CancellationToken.None);
            Assert.AreEqual(5, floored.MinPeople);
            Assert.AreEqual(AgentProfileCreditStates.Matched, floored.StudioCredits.State);
            Assert.AreEqual(10.5m, floored.StudioCredits.BilledCredits,
                "The 2-person line is withheld, and with it the month's line without a count (CopilotStudioLedgerFloor).");
            Assert.IsTrue(floored.StudioCredits.SomeLinesWithheld);
            CollectionAssert.AreEqual(new[] { Today.AddDays(-2) }, floored.StudioCredits.Days.Select(d => d.Date).ToArray());

            var unmatched = await controller.BuildCostsAsync(IdleAgentKey, DefaultWindow(), seePii: true, CancellationToken.None);
            Assert.AreEqual(AgentProfileCreditStates.NoMatchingLines, unmatched.StudioCredits.State);
            Assert.IsNull(unmatched.StudioCredits.BilledCredits);

            var beforeTheLedger = await controller.BuildCostsAsync(AgentKey, new AgentProfileWindow(new DateTime(2026, 1, 1), new DateTime(2026, 1, 28)), seePii: true, CancellationToken.None);
            Assert.AreEqual(AgentProfileCreditStates.NotImported, beforeTheLedger.StudioCredits.State);
        }

        [TestMethod]
        public async Task AKeyAsLongAsTheLedgersAgentIdColumn_MatchesNoLine_BecauseAStoredIdOfThatWidthMayHaveBeenCut()
        {
            using (var connection = new SqlConnection(_connectionString))
            using (var command = new SqlCommand("SELECT COL_LENGTH(N'dbo.copilot_studio_credit_daily', N'agent_id') / 2;", connection))
            {
                connection.Open();
                Assert.AreEqual(AgentProfileController.LedgerAgentIdLength, Convert.ToInt32(command.ExecuteScalar()),
                    "The guard is the migrated ledger column's width, in characters.");
            }

            var costs = await NewController().BuildCostsAsync(LedgerAgentIdWidth, DefaultWindow(), seePii: true, CancellationToken.None);

            Assert.AreEqual(AgentProfileCreditStates.NoMatchingLines, costs.StudioCredits.State,
                "The seeded line carries exactly this key, but the importer cuts a longer billing id to the same 200 characters.");
            Assert.IsNull(costs.StudioCredits.BilledCredits);
        }

        [TestMethod]
        public async Task AStoredIdEndingInASpace_IsNotTheKeyWithoutIt_EvenAtTheLedgersFullWidth()
        {
            Assert.AreEqual(AgentProfileController.LedgerAgentIdLength - 1, CutSpacedLedgerKey.Length);
            using (var connection = new SqlConnection(_connectionString))
            using (var command = new SqlCommand(
                "SELECT COUNT(*) FROM dbo.copilot_studio_credit_daily WHERE agent_id = @spaced OR agent_id = @cut;", connection))
            {
                command.Parameters.AddWithValue("@spaced", SpacedLedgerKey);
                command.Parameters.AddWithValue("@cut", CutSpacedLedgerKey);
                connection.Open();
                Assert.AreEqual(2, Convert.ToInt32(command.ExecuteScalar()), "= alone ignores trailing spaces, so it finds both stored ids.");
            }

            var controller = NewController();
            var spaced = await controller.BuildCostsAsync(SpacedLedgerKey, DefaultWindow(), seePii: true, CancellationToken.None);
            Assert.AreEqual(AgentProfileCreditStates.NoMatchingLines, spaced.StudioCredits.State,
                "The ledger's only line for this id stores it with a trailing space, so it is another id.");

            var cut = await controller.BuildCostsAsync(CutSpacedLedgerKey, DefaultWindow(), seePii: true, CancellationToken.None);
            Assert.AreEqual(AgentProfileCreditStates.NoMatchingLines, cut.StudioCredits.State,
                "A 200-character stored id ending in a space is not its 199-character start.");

            var asStored = await controller.BuildCostsAsync(SpacedLedgerKey + " ", DefaultWindow(), seePii: true, CancellationToken.None);
            Assert.AreEqual(2m, asStored.StudioCredits.BilledCredits, "The id as stored, its trailing space included, is matched.");
        }

        /// <summary>
        /// A profile opened by a key that ends in a space, as Agent costs opens one by a ledger id, is that key's alone: its
        /// usage and its credits compare the key the same way, so the credits of <c>Contoso.Agent </c> are never shown beside
        /// the usage of <c>Contoso.Agent</c> (final critique round 0, F2).
        /// </summary>
        [TestMethod]
        public async Task AKeyEndingInASpace_IsNotTheAgentWithoutIt_ForItsUsageAsForItsCredits()
        {
            // Its own agent, person and ledger lines, so the shared seed is untouched.
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var operation = db.event_operations.Single(o => o.Name == "CopilotInteraction");
                var person = new User { UserPrincipalName = "nia@contoso.com" };
                db.users.Add(person);
                var agent = new CopilotAgent { AgentID = PairedAgentKey, Name = "Contoso Paired Agent" };
                db.CopilotAgents.Add(agent);
                db.SaveChanges();

                Turn(db, operation, person, agent, Today.AddDays(-3).AddHours(9));
                db.CopilotStudioCreditDaily.Add(Ledger(Today.AddDays(-3), "env-d", "Contoso Pairs", PairedAgentKey, 5m, 9));
                db.CopilotStudioCreditDaily.Add(Ledger(Today.AddDays(-3), "env-d", "Contoso Pairs", PairedAgentKey + " ", 7m, 9));
                db.SaveChanges();
            }

            using (var connection = new SqlConnection(_connectionString))
            using (var command = new SqlCommand("SELECT COUNT(*) FROM dbo.copilot_agents WHERE agent_id = @spaced;", connection))
            {
                command.Parameters.AddWithValue("@spaced", PairedAgentKey + " ");
                connection.Open();
                Assert.AreEqual(1, Convert.ToInt32(command.ExecuteScalar()), "= alone ignores trailing spaces, so it finds the agent stored without one.");
            }

            var controller = NewController();
            var usage = await controller.BuildSummaryAsync(PairedAgentKey, DefaultWindow(), null, CancellationToken.None);
            Assert.AreEqual(1L, usage.Turns);
            var credits = await controller.BuildCostsAsync(PairedAgentKey, DefaultWindow(), seePii: true, CancellationToken.None);
            Assert.AreEqual(5m, credits.StudioCredits.BilledCredits, "Only the line stored without the space.");

            Assert.IsNull(await controller.BuildSummaryAsync(PairedAgentKey + " ", DefaultWindow(), null, CancellationToken.None),
                "No interaction record carried the key with its space, so it has no usage: the agent without the space is another key.");
            Assert.IsNull(await controller.BuildPeopleAsync(PairedAgentKey + " ", DefaultWindow(), null, CancellationToken.None));
            var spacedCredits = await controller.BuildCostsAsync(PairedAgentKey + " ", DefaultWindow(), seePii: true, CancellationToken.None);
            Assert.AreEqual(7m, spacedCredits.StudioCredits.BilledCredits, "Only the line stored with the space.");

            var notFound = await Execute(await NewController(seePii: true).Summary(CancellationToken.None, PairedAgentKey + " "));
            Assert.AreEqual(HttpStatusCode.NotFound, notFound.Status, "The page says no record names the agent, beside the spaced key's own credits.");
        }

        #endregion

        #region The actions

        [TestMethod]
        public async Task TheSummaryAction_HoldsAReaderWithoutSeePiiToTheFloor_WithoutEditingTheBuildAReaderWithSeePiiIsGiven()
        {
            var shared = NewSummaries();

            var floored = Content<AgentProfileSummary>(await NewController(seePii: false, summaries: shared)
                .Summary(CancellationToken.None, AgentKey));
            Assert.AreEqual(5, floored.MinPeople);
            Assert.IsFalse(floored.Withheld, "Six people used the agent.");
            Assert.AreEqual(10L, floored.Turns);
            Assert.IsTrue(floored.Trend.All(d => d.Withheld), "Every date was used by fewer than five people.");
            Assert.AreEqual(0, floored.Departments.Count, "Finance is one person, so Sales goes with it.");
            Assert.IsTrue(floored.MoreDepartments);

            var full = Content<AgentProfileSummary>(await NewController(seePii: true, summaries: shared)
                .Summary(CancellationToken.None, AgentKey));
            Assert.IsNull(full.MinPeople);
            Assert.IsFalse(full.Trend.Any(d => d.Withheld));
            Assert.AreEqual(2, full.Departments.Count);
            Assert.AreEqual(10L, full.Turns);
        }

        [TestMethod]
        public async Task TheActions_SayWhenNoRecordCarriedTheKey_AndRefuseARequestWithoutOne()
        {
            var notFound = await Execute(await NewController(seePii: true).Summary(CancellationToken.None, UnknownAgentKey));
            Assert.AreEqual(HttpStatusCode.NotFound, notFound.Status);
            Assert.AreEqual("agentNotFound", (string)notFound.Body["code"]);

            var peopleNotFound = await Execute(await NewController(seePii: true).People(CancellationToken.None, UnknownAgentKey));
            Assert.AreEqual(HttpStatusCode.NotFound, peopleNotFound.Status);

            var noKey = await Execute(await NewController(seePii: true).Summary(CancellationToken.None, " "));
            Assert.AreEqual(HttpStatusCode.BadRequest, noKey.Status);
            Assert.AreEqual("invalidRequest", (string)noKey.Body["code"]);

            var badDate = await Execute(await NewController(seePii: true).Costs(CancellationToken.None, AgentKey, null, "yesterday"));
            Assert.AreEqual(HttpStatusCode.BadRequest, badDate.Status);

            var costs = Content<AgentProfileCosts>(await NewController(seePii: false).Costs(CancellationToken.None, UnknownAgentKey));
            Assert.AreEqual(AgentProfileCreditStates.NoMatchingLines, costs.StudioCredits.State,
                "Billing is read by key alone: a key no interaction record carried can still have been billed.");
        }

        /// <summary>
        /// Final critique round 1's A4: a date SQL's <c>datetime</c> cannot hold, or one whose period works out to such a date,
        /// failed the statements and came back as a 500 (<c>agentProfileLoadFailed</c>), as if the database were unreachable.
        /// </summary>
        [TestMethod]
        public async Task ADateSqlCannotHold_IsABadRequest_NotAProfileThatFailedToLoad()
        {
            var periods = new (string From, string To)[] { ("0001-01-01", "0001-01-01"), (null, "9999-12-31"), ("1752-12-31", "1753-03-01") };
            foreach (var (from, to) in periods)
            {
                var answers = new Dictionary<string, (HttpStatusCode Status, JObject Body)>
                {
                    ["summary"] = await Execute(await NewController(seePii: true).Summary(CancellationToken.None, AgentKey, null, from, to)),
                    ["people"] = await Execute(await NewController(seePii: true).People(CancellationToken.None, AgentKey, null, from, to)),
                    ["costs"] = await Execute(await NewController(seePii: false).Costs(CancellationToken.None, AgentKey, null, from, to)),
                };

                foreach (var answer in answers)
                {
                    Assert.AreEqual(HttpStatusCode.BadRequest, answer.Value.Status, $"{answer.Key} from={from} to={to}: {answer.Value.Body}");
                    Assert.AreEqual("invalidRequest", (string)answer.Value.Body["code"], answer.Key);
                    StringAssert.Contains((string)answer.Value.Body["message"], "from 1900-01-01 to 9000-12-31", answer.Key);
                }
            }
        }

        [TestMethod]
        public async Task ExplicitDates_NeedSeePii_ForTheSummary_ButNotForTheCosts()
        {
            var from = Today.AddDays(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var to = Today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var refused = await Execute(await NewController(seePii: false).Summary(CancellationToken.None, AgentKey, null, from, to));
            Assert.AreEqual(HttpStatusCode.Forbidden, refused.Status,
                "Two periods of the reader's choosing can differ by any one date, so their totals would give back a withheld date.");
            Assert.AreEqual("seePii", (string)refused.Body["permission"]);
            var onlyTo = await Execute(await NewController(seePii: false).Summary(CancellationToken.None, AgentKey, null, null, to));
            Assert.AreEqual(HttpStatusCode.Forbidden, onlyTo.Status);

            var rolling = Content<AgentProfileSummary>(await NewController(seePii: false).Summary(CancellationToken.None, AgentKey, 7));
            Assert.AreEqual(10L, rolling.Turns, "The rolling windows every report offers, all ending today, are open to everyone.");
            Assert.AreEqual(Today.AddDays(-6), rolling.From);

            var named = Content<AgentProfileSummary>(await NewController(seePii: true).Summary(CancellationToken.None, AgentKey, null, from, to));
            Assert.AreEqual(8L, named.Turns);
            Assert.AreEqual(Today.AddDays(-2), named.From);
            Assert.AreEqual(Today.AddDays(-1), named.To);

            var costs = Content<AgentProfileCosts>(await NewController(seePii: false).Costs(CancellationToken.None, AgentKey, null, from, to));
            Assert.AreEqual(10.5m, costs.StudioCredits.BilledCredits,
                "A ledger line is shown or withheld by its month, never by the period, so periods differ only by lines shown.");
        }

        #endregion

        #region Seeding

        private static void Seed()
        {
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var sales = new UserDepartment { Name = "Sales" };
                var spacedSales = new UserDepartment { Name = " Sales " };
                var finance = new UserDepartment { Name = "Finance" };
                var analyst = new UserJobTitle { Name = "Analyst" };
                var users = new Dictionary<string, User>
                {
                    ["ada"] = new User { UserPrincipalName = "ada@contoso.com", Department = sales, JobTitle = analyst },
                    ["ben"] = new User { UserPrincipalName = "ben@contoso.com", Department = sales },
                    ["cy"] = new User { UserPrincipalName = "cy@contoso.com", Department = sales },
                    ["dee"] = new User { UserPrincipalName = "dee@contoso.com", Department = spacedSales },
                    ["eve"] = new User { UserPrincipalName = "eve@contoso.com", Department = spacedSales },
                    ["fay"] = new User { UserPrincipalName = "fay@contoso.com", Department = finance },
                    ["gus"] = new User { UserPrincipalName = "gus@contoso.com" },
                };
                foreach (var user in users.Values) db.users.Add(user);

                var helper = new CopilotAgent { AgentID = AgentKey, Name = "Contoso Travel Helper" };
                var assistant = new CopilotAgent { AgentID = AgentKey, Name = "Contoso Travel Assistant" };
                var expenses = new CopilotAgent { AgentID = OtherAgentKey, Name = "Contoso Expenses" };
                db.CopilotAgents.Add(helper);
                db.CopilotAgents.Add(assistant);
                db.CopilotAgents.Add(expenses);
                db.CopilotAgents.Add(new CopilotAgent { AgentID = IdleAgentKey, Name = "Contoso Idle Agent" });

                // audit_events.operation_id is a real foreign key.
                var operation = new EventOperation { Name = "CopilotInteraction" };
                db.event_operations.Add(operation);
                db.SaveChanges();
                foreach (var pair in users) UserIds[pair.Key] = pair.Value.ID;

                var adaFirst = Turn(db, operation, users["ada"], helper, Today.AddDays(-2).AddHours(10));
                Turn(db, operation, users["ada"], assistant, Today.AddDays(-2).AddHours(11));
                var adaExtraRecord = Turn(db, operation, users["ada"], helper, Today.AddDays(-2).AddHours(12));
                Turn(db, operation, users["ada"], helper, Today.AddDays(-2).AddHours(13), CopilotTurnSql.MakerTestAppHost);
                Turn(db, operation, users["ada"], helper, Today.AddDays(-1).AddHours(9));
                Turn(db, operation, users["ben"], assistant, Today.AddDays(-2).AddHours(9));
                Turn(db, operation, users["cy"], helper, Today.AddDays(-1).AddHours(10));
                Turn(db, operation, users["dee"], helper, Today.AddDays(-1).AddHours(11));
                Turn(db, operation, users["eve"], helper, Today.AddDays(-1).AddHours(12));
                Turn(db, operation, users["eve"], assistant, Today.AddDays(-1).AddHours(13));
                Turn(db, operation, users["fay"], helper, Today.AddDays(-5).AddHours(8));
                var nobody = Turn(db, operation, users["gus"], helper, Today.AddDays(-5).AddHours(9));
                Turn(db, operation, users["gus"], helper, Today.AddDays(-200));
                Turn(db, operation, users["gus"], expenses, Today.AddDays(-1).AddHours(14));

                db.CopilotStudioCreditDaily.Add(Ledger(Today.AddDays(-2), "env-a", "Contoso Production", AgentKey, 10.5m, 6));
                db.CopilotStudioCreditDaily.Add(Ledger(Today.AddDays(-1), "env-b", null, AgentKey, 4m, 2));
                db.CopilotStudioCreditDaily.Add(Ledger(Today.AddDays(-1), "env-a", "Contoso Production", AgentKey, 1.5m, null));
                db.CopilotStudioCreditDaily.Add(Ledger(Today.AddDays(-2), "env-a", "Contoso Production", OtherAgentKey, 7m, 9));
                db.CopilotStudioCreditDaily.Add(Ledger(Today.AddDays(-2), "env-a", "Contoso Production", "00000000-0000-0000-0000-0000000000c1", 99m, 9,
                    agentName: "Contoso Travel Assistant"));
                db.CopilotStudioCreditDaily.Add(Ledger(Today.AddDays(-2), "env-c", "Contoso Sandbox", LedgerAgentIdWidth, 3m, 9));
                db.CopilotStudioCreditDaily.Add(Ledger(Today.AddDays(-2), "env-c", "Contoso Sandbox", SpacedLedgerKey + " ", 2m, 9));
                db.CopilotStudioCreditDaily.Add(Ledger(Today.AddDays(-2), "env-c", "Contoso Sandbox", CutSpacedLedgerKey + " ", 2m, 9));
                db.SaveChanges();

                // A turn's extra record (#699), and a turn whose person the importer could not find.
                Execute(_connectionString, $@"
INSERT dbo.copilot_chat_duplicates (event_id, time_stamp, counted_event_id, reason)
SELECT event_id, time_stamp, '{adaFirst}', 1 FROM dbo.copilot_chats WHERE event_id = '{adaExtraRecord}';
UPDATE dbo.copilot_chats SET user_id = NULL WHERE event_id = '{nobody}';
UPDATE dbo.copilot_agents SET name_seen_utc = '{Today.AddDays(-60):yyyy-MM-dd}' WHERE id = {helper.ID};
UPDATE dbo.copilot_agents SET name_seen_utc = '{Today.AddDays(-15):yyyy-MM-dd}' WHERE id = {assistant.ID};");
            }
        }

        private static Guid Turn(AnalyticsEntitiesContext db, EventOperation operation, User user, CopilotAgent agent, DateTime at,
            string appHost = "BizChat")
        {
            var id = Guid.NewGuid();
            db.AuditEventsCommon.Add(new CommonAuditEvent { Id = id, TimeStamp = at, User = user, Operation = operation });
            db.CopilotChats.Add(new CopilotChat { EventID = id, AppHost = appHost, Agent = agent, UserId = user.ID, TimeStampUtc = at });
            return id;
        }

        private static CopilotStudioCreditDaily Ledger(DateTime day, string environmentId, string environmentName, string agentId,
            decimal billed, int? people, string agentName = null) =>
            new CopilotStudioCreditDaily
            {
                UsageDate = day,
                EnvironmentId = environmentId,
                EnvironmentName = environmentName,
                AgentId = agentId,
                AgentName = agentName ?? "Contoso agent",
                Harness = "CopilotStudio",
                FeatureName = "Classic answer",
                BilledCredits = billed,
                DistinctUsers = people,
                DimensionHash = Guid.NewGuid().ToString("N"),
                ImportedUtc = Now,
            };

        #endregion

        private static AgentProfileWindow DefaultWindow() => AgentProfileController.ParseWindow(Now, null, null, null);

        private static SummaryCache NewSummaries() =>
            new SummaryCache(new MemoryCache("AgentProfileSqlIntegrationTests-" + Guid.NewGuid().ToString("N")), "test::",
                TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(2));

        /// <summary>
        /// The controller as ASP.NET Core hands it a request.
        /// </summary>
        /// <remarks>
        /// net10: the role policy is pinned where <c>PortalAccess</c> reads it on this host, the request's
        /// <see cref="HttpContext.Items"/>, rather than in Web API 2's <c>HttpConfiguration</c> properties.
        /// </remarks>
        private static AgentProfileController NewController(bool seePii = true, SummaryCache summaries = null)
        {
            var http = new DefaultHttpContext();
            http.Items[typeof(PortalAccessPolicy)] = PortalAccessPolicy.Enforcing;
            http.Request.Method = HttpMethods.Get;
            http.Request.Scheme = "https";
            http.Request.Host = new HostString("contoso.example");
            http.Request.Path = "/api/AgentProfile/summary";
            var identity = new ClaimsIdentity("Test");
            identity.AddClaim(new Claim("upn", "reader@contoso.example"));
            if (seePii) identity.AddClaim(new Claim("roles", PortalRoles.SeePii));
            http.User = new ClaimsPrincipal(identity);

            return new AgentProfileController(
                new ConnectionStringAnalyticsDbContextFactory(_connectionString),
                new ReportScopeResolver(GlobalFilterProviders.None, new CopilotSpendServiceTests.FixedDirectory(null)),
                summaries ?? NewSummaries(),
                () => Now)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            };
        }

        /// <summary>net10: <c>Ok(x)</c> is an <see cref="OkObjectResult"/> rather than Web API 2's negotiated content result.</summary>
        private static T Content<T>(IActionResult result)
        {
            var ok = result as OkObjectResult;
            Assert.IsNotNull(ok, "Expected 200 with a " + typeof(T).Name + ", got " + result?.GetType().Name);
            Assert.IsInstanceOfType(ok.Value, typeof(T), "Expected 200 with a " + typeof(T).Name + ", got " + ok.Value?.GetType().Name);
            return (T)ok.Value;
        }

        /// <summary>
        /// net10: an action's result as the status and body it would send. ASP.NET Core results are inspected rather than
        /// executed, and the body is written with the portal's own Newtonsoft settings, as <c>AddWebApiCompatibleJson</c>
        /// writes it on the wire.
        /// </summary>
        private static Task<(HttpStatusCode Status, JObject Body)> Execute(IActionResult result)
        {
            int? status;
            object value;
            switch (result)
            {
                case ObjectResult reply: status = reply.StatusCode ?? 200; value = reply.Value; break;
                case JsonResult json: status = json.StatusCode ?? 200; value = json.Value; break;
                case StatusCodeResult bare: status = bare.StatusCode; value = null; break;
                default: throw new AssertFailedException("Unexpected result " + result?.GetType().Name);
            }

            var body = value == null ? new JObject()
                : JObject.Parse(JsonConvert.SerializeObject(value, WebApiCompatibleJson.Apply(new JsonSerializerSettings())));
            return Task.FromResult(((HttpStatusCode)status.Value, body));
        }

        private static void Execute(string connectionString, string sql)
        {
            using (var connection = new SqlConnection(connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = sql;
                command.CommandTimeout = 0;
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Deletes one person as a scope purge does - their records, then their <c>users</c> row - on a connection of its
        /// own, just before the summary reads its departments: the moment between the grain fill and the departments read
        /// that no snapshot covers (critique round 4, #1). Only once, and only for this class's database.
        /// </summary>
        private sealed class PurgeBeforeDepartmentsInterceptor : System.Data.Entity.Infrastructure.Interception.DbCommandInterceptor
        {
            private readonly int _userId;

            public PurgeBeforeDepartmentsInterceptor(int userId)
            {
                _userId = userId;
            }

            public int Purges { get; private set; }

            public override void ReaderExecuting(System.Data.Common.DbCommand command,
                System.Data.Entity.Infrastructure.Interception.DbCommandInterceptionContext<System.Data.Common.DbDataReader> interceptionContext)
            {
                if (Purges > 0
                    || command.Connection.Database != _database
                    || command.CommandText.Trim() != AgentProfileSql.DepartmentsSql.Trim())
                {
                    return;
                }

                Purges++;
                Execute(_connectionString,
                    $"DELETE FROM dbo.copilot_chats WHERE user_id = {_userId};\r\n" +
                    $"DELETE FROM dbo.audit_events WHERE user_id = {_userId};\r\n" +
                    $"DELETE FROM dbo.users WHERE id = {_userId};");
            }
        }
    }
}
