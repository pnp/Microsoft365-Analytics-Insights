extern alias AnalyticsWeb;

using Common.Entities;
using Common.Entities.Migrations;
using Common.Entities.UserFilters;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Caching;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Http;
using GlobalFilterProviders = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.GlobalFilterProviders;
using IUserDirectorySource = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.IUserDirectorySource;
using PortalAccessPolicy = AnalyticsWeb::Web.AnalyticsWeb.Security.PortalAccessPolicy;
using PortalRoles = AnalyticsWeb::Web.AnalyticsWeb.Security.PortalRoles;
using ReportAreaData = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportAreaData;
using ReportScopeResolver = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.ReportScopeResolver;
using ReportsAPIController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.ReportsAPIController;

namespace Tests.UnitTests
{
    /// <summary>
    /// The administrator's global filter against SQL Server: where it is kept, the by-hand upgrade that
    /// creates that table, and the Reports area's SQL run for real under the filter.
    /// </summary>
    [TestClass]
    [TestCategory("SqlIntegration")]
    public class GlobalFilterSqlTests
    {
        private const string MigrationId = "202610011330001_PortalGlobalFilter";
        private const string PredecessorId = "202609221200001_UserOrganisations";

        /// <summary>A stand-in for the predecessor's gzipped EDMX snapshot; only its equality matters here.</summary>
        private const string PredecessorModel = "0x1F8B0800AABBCCDD";

        #region Where it is kept

        [TestMethod]
        public async Task Store_BeforeTheUpgrade_ReadsAsNoFilter_AndRefusesToSave()
        {
            using (var db = ScratchDatabase.Create("gfstore"))
            {
                var store = GlobalFilterStores.Create(db.ConnectionString);

                var record = await store.GetAsync(CancellationToken.None);
                Assert.IsFalse(record.StorageAvailable);
                Assert.AreEqual(string.Empty, record.FilterJson);

                await Assert.ThrowsExceptionAsync<GlobalFilterStorageMissingException>(
                    () => store.SaveAsync("[]", 0, "admin@contoso.com", CancellationToken.None));
            }
        }

        [TestMethod]
        public async Task Store_SavesOnlyOverTheRevisionItWasOpenedAt_AndKeepsNonLatinValues()
        {
            using (var db = ScratchDatabase.Create("gfstore"))
            {
                db.Execute(PortalGlobalFilter.Up_Sql);
                var store = GlobalFilterStores.Create(db.ConnectionString);

                var empty = await store.GetAsync(CancellationToken.None);
                Assert.IsTrue(empty.StorageAvailable);
                Assert.AreEqual(0, empty.Revision);
                Assert.AreEqual(string.Empty, empty.FilterJson);

                const string greek = "[{\"d\":\"department\",\"v\":[\"Οικονομικά\"]}]";
                var first = await store.SaveAsync(greek, 0, "admin@contoso.com", CancellationToken.None);
                Assert.AreEqual(1, first.Revision);

                var read = await store.GetAsync(CancellationToken.None);
                Assert.AreEqual(greek, read.FilterJson, "The definition holds tenant text and must survive as Unicode.");
                Assert.AreEqual("admin@contoso.com", read.ModifiedBy);
                Assert.IsNotNull(read.ModifiedUtc);

                Assert.IsNull(
                    await store.SaveAsync(string.Empty, 0, "other@contoso.com", CancellationToken.None),
                    "A save from before someone else's change is refused.");
                Assert.AreEqual(greek, (await store.GetAsync(CancellationToken.None)).FilterJson);

                var second = await store.SaveAsync(string.Empty, 1, "other@contoso.com", CancellationToken.None);
                Assert.AreEqual(2, second.Revision);
                Assert.AreEqual(string.Empty, (await store.GetAsync(CancellationToken.None)).FilterJson);
            }
        }

        [TestMethod]
        public async Task Store_TwoAdministratorsSavingTogether_OnlyOneWins()
        {
            using (var db = ScratchDatabase.Create("gfstore"))
            {
                db.Execute(PortalGlobalFilter.Up_Sql);
                var store = GlobalFilterStores.Create(db.ConnectionString);

                var saves = Enumerable.Range(0, 8)
                    .Select(i => Task.Run(() => store.SaveAsync(
                        "[{\"d\":\"department\",\"v\":[\"D" + i + "\"]}]", 0, "admin" + i + "@contoso.com", CancellationToken.None)))
                    .ToArray();
                var results = await Task.WhenAll(saves);

                Assert.AreEqual(1, results.Count(r => r != null), "Exactly one save from revision 0 may succeed, first one or not.");
                Assert.AreEqual(1, (await store.GetAsync(CancellationToken.None)).Revision);
            }
        }

        [TestMethod]
        public async Task Store_ASaveReportsTheRevisionItWrote_EvenWhenAnotherSaveFollowsAtOnce()
        {
            using (var db = ScratchDatabase.Create("gfstore"))
            {
                db.Execute(PortalGlobalFilter.Up_Sql);
                var store = GlobalFilterStores.Create(db.ConnectionString);

                for (var revision = 0; revision < 40; revision += 2)
                {
                    var next = revision + 1;

                    // The follower saves over the revision the leader is about to write, as soon as it exists. Told
                    // the follower's revision instead of its own, the leader's editor could later overwrite the
                    // follower's filter without a conflict.
                    var follower = Task.Run(async () =>
                    {
                        var until = DateTime.UtcNow.AddSeconds(30);
                        while (DateTime.UtcNow < until)
                        {
                            var saved = await store.SaveAsync("[]", next, "follower@contoso.com", CancellationToken.None);
                            if (saved != null) return saved;
                        }

                        throw new TimeoutException("The leader's save never landed.");
                    });

                    var leader = await store.SaveAsync(
                        "[{\"d\":\"department\",\"v\":[\"Sales\"]}]", revision, "leader@contoso.com", CancellationToken.None);
                    var followed = await follower;

                    Assert.AreEqual(next, leader.Revision, "The leader is told the revision it wrote, not the follower's.");
                    Assert.AreEqual("leader@contoso.com", leader.ModifiedBy);
                    Assert.AreEqual(next + 1, followed.Revision);
                    Assert.AreEqual("follower@contoso.com", followed.ModifiedBy);
                }
            }
        }

        #endregion

        #region The by-hand upgrade

        [TestMethod]
        public void Script_EmbedsTheMigrationsOwnUpSqlVerbatim()
        {
            StringAssert.Contains(
                Script(),
                PortalGlobalFilter.Up_Sql.Trim(),
                "The manual script must embed the migration's Up_Sql verbatim, or a by-hand upgrade applies something different.");
        }

        [TestMethod]
        public void Script_CreatesTheTableAndStampsTheMigration_WithThePredecessorsModel()
        {
            using (var db = NewDatabase())
            {
                StampPredecessor(db);

                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                Assert.IsNotNull(db.Scalar("SELECT OBJECT_ID(N'dbo.portal_global_filters', N'U')") as int?);
                Assert.AreEqual(1, StampCount(db));
                Assert.AreEqual(
                    "yes",
                    db.Scalar(
                        "SELECT CASE WHEN (SELECT Model FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId
                        + "') = (SELECT Model FROM dbo.__MigrationHistory WHERE MigrationId = N'" + PredecessorId
                        + "') THEN 'yes' ELSE 'no' END"),
                    "This migration changes no entity, so its model snapshot is the predecessor's.");
            }
        }

        [TestMethod]
        public void Script_ReRunIsACleanNoOp()
        {
            using (var db = NewDatabase())
            {
                StampPredecessor(db);

                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                db.Execute("INSERT INTO dbo.portal_global_filters (id, filter_json) VALUES (1, N'[]');");
                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                Assert.AreEqual(1, StampCount(db));
                Assert.AreEqual(1, Convert.ToInt32(db.Scalar("SELECT COUNT(*) FROM dbo.portal_global_filters")), "A re-run keeps the saved filter.");
            }
        }

        [TestMethod]
        public void Script_WithoutThePredecessor_CreatesTheTableButRefusesToStamp()
        {
            using (var db = NewDatabase())
            {
                var refusal = Assert.ThrowsException<SqlException>(() => db.ExecuteScript(Script(), quotedIdentifierOn: false));

                StringAssert.Contains(refusal.Message, PredecessorId);
                StringAssert.Contains(refusal.Message, "NOT stamped");
                Assert.AreEqual(0, StampCount(db));

                // Once the chain is repaired, the same script stamps.
                StampPredecessor(db);
                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                Assert.AreEqual(1, StampCount(db));
            }
        }

        [TestMethod]
        public void Script_ATableOfAnOlderShape_IsNotStamped()
        {
            using (var db = NewDatabase())
            {
                StampPredecessor(db);
                db.Execute("CREATE TABLE dbo.portal_global_filters (id int NOT NULL PRIMARY KEY, filter_json nvarchar(max) NOT NULL);");

                var refusal = Assert.ThrowsException<SqlException>(() => db.ExecuteScript(Script(), quotedIdentifierOn: false));

                StringAssert.Contains(refusal.Message, "older shape");
                Assert.AreEqual(0, StampCount(db));
            }
        }

        [TestMethod]
        public void Schema_HoldsOneFilterOnly()
        {
            using (var db = NewDatabase())
            {
                StampPredecessor(db);
                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                db.Execute("INSERT INTO dbo.portal_global_filters (id, filter_json) VALUES (1, N'[]');");
                Assert.ThrowsException<SqlException>(
                    () => db.Execute("INSERT INTO dbo.portal_global_filters (id, filter_json) VALUES (2, N'[]');"),
                    "A second row would leave two filters, and no way to say which applies.");
            }
        }

        private static string Script()
        {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null)
            {
                var candidate = Path.Combine(directory.FullName, "Common", "Entities", "Migrations", MigrationId + ".manual.sql");
                if (File.Exists(candidate)) return File.ReadAllText(candidate);
                directory = directory.Parent;
            }

            Assert.Fail($"Could not find {MigrationId}.manual.sql by walking up from the test assembly.");
            return null;
        }

        private static ScratchDatabase NewDatabase()
        {
            var db = ScratchDatabase.Create("gfmanual");
            db.Execute(@"
CREATE TABLE dbo.__MigrationHistory (
    MigrationId nvarchar(150) NOT NULL CONSTRAINT PK___MigrationHistory PRIMARY KEY,
    ContextKey nvarchar(300) NOT NULL,
    Model varbinary(max) NOT NULL,
    ProductVersion nvarchar(32) NOT NULL
);");
            return db;
        }

        private static void StampPredecessor(ScratchDatabase db)
        {
            db.Execute(
                "INSERT INTO dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion) VALUES ("
                + $"N'{PredecessorId}', N'Common.Entities.Migrations.Configuration', {PredecessorModel}, N'6.5.2');");
        }

        private static int StampCount(ScratchDatabase db)
        {
            return Convert.ToInt32(db.Scalar($"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{MigrationId}'"));
        }

        #endregion

        #region Reports under the filter

        /// <summary>
        /// Every chart in every Reports area, run against the migrated test database under a global filter.
        /// The markers that narrow each chart are only uncommented under a restricted scope, so this is the
        /// one place that SQL is ever executed. A chart may fail here for reasons of its own - so each is
        /// compared with the same chart run with no filter, and only a chart that the filter broke fails.
        /// </summary>
        [TestMethod]
        public async Task Reports_EveryAreaRunsUnderTheGlobalFilter()
        {
            var filtered = new ReportScopeResolver(
                GlobalFilterProviders.Fixed(new GlobalFilterRecord
                {
                    StorageAvailable = true,
                    FilterJson = "[{\"d\":\"department\",\"v\":[\"Sales\"]}]",
                    Revision = 1,
                }),
                new Directory());
            var unfiltered = new ReportScopeResolver(GlobalFilterProviders.None, new Directory());

            var areas = new Dictionary<string, Func<ReportsAPIController, Task<IHttpActionResult>>>
            {
                ["copilot"] = c => c.Copilot(1),
                ["copilot-agents"] = c => c.CopilotAgents(1),
                ["usage"] = c => c.Usage(1),
                ["spo-audit"] = c => c.SpoAudit(1),
                ["web-traffic"] = c => c.WebTraffic(1),
                ["calls"] = c => c.Calls(1),
                ["emails"] = c => c.Emails(1),
                ["office-apps"] = c => c.OfficeApps(1),
            };

            var broken = new List<string>();
            foreach (var area in areas)
            {
                var baseline = (await Area(unfiltered, area.Value)).Charts.ToDictionary(c => c.Key, c => c.Error);
                var scoped = await Area(filtered, area.Value);

                foreach (var chart in scoped.Charts)
                {
                    baseline.TryGetValue(chart.Key, out var unfilteredError);
                    if (chart.Error != null && unfilteredError == null)
                    {
                        broken.Add($"{area.Key}/{chart.Key}: {chart.Error}");
                    }
                }

                Assert.IsTrue(
                    scoped.Charts.Any(c => c.Sql != null && c.Sql.Contains("DECLARE @scopeUsers")),
                    $"No chart in '{area.Key}' says it was narrowed by the filter.");
            }

            Assert.AreEqual(0, broken.Count, string.Join(Environment.NewLine, broken));
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(4)]
        [DataRow(5)]
        public async Task CopilotPromptBreakdowns_RequireSeePii_RegardlessOfPopulationWindowOrCacheOrder(int people)
        {
            using (var db = ScratchDatabase.Create("PromptReports"))
            using (var cache = new MemoryCache(nameof(CopilotPromptBreakdowns_RequireSeePii_RegardlessOfPopulationWindowOrCacheOrder)))
            {
                db.Execute(@"
CREATE TABLE dbo.audit_events (id uniqueidentifier NOT NULL, time_stamp datetime NOT NULL, user_id int NULL);
CREATE TABLE dbo.copilot_chats (event_id uniqueidentifier NOT NULL, app_host nvarchar(max) NULL, time_stamp datetime NULL);
CREATE TABLE dbo.copilot_chat_duplicates (event_id uniqueidentifier NOT NULL, time_stamp datetime NOT NULL);
CREATE TABLE dbo.copilot_interaction_types (id int NOT NULL, [name] nvarchar(100) NULL);
CREATE TABLE dbo.copilot_interactions
    (id int NOT NULL, user_id int NOT NULL, created_utc datetime NOT NULL,
     interaction_type_id int NULL, sentiment_score float NULL, language_id int NULL);
CREATE TABLE dbo.keywords (id int NOT NULL, [name] nvarchar(100) NULL);
CREATE TABLE dbo.languages (id int NOT NULL, [name] nvarchar(100) NULL);
CREATE TABLE dbo.copilot_interaction_keywords (interaction_id int NOT NULL, keyword_id int NOT NULL);
INSERT INTO dbo.copilot_interaction_types VALUES (1, N'userPrompt');
INSERT INTO dbo.keywords VALUES (1, N'Σχέδιο Contoso');
INSERT INTO dbo.languages VALUES (1, N'Greek');
INSERT INTO dbo.copilot_interactions
SELECT id, id, DATEADD(day, CASE WHEN id = 5 THEN -45 ELSE -2 END, GETUTCDATE()), 1, 0.5, 1
FROM (VALUES (1), (2), (3), (4), (5)) AS people(id) WHERE id <= " + people + @";
INSERT INTO dbo.copilot_interaction_keywords SELECT id, 1 FROM dbo.copilot_interactions;");

                var scopes = new ReportScopeResolver(GlobalFilterProviders.None, new Directory());
                var contexts = new PromptReportContextFactory(db.ConnectionString);

                async Task<ReportAreaData> Read(int months, bool cognitive, params string[] roles)
                {
                    using (var configuration = new HttpConfiguration())
                    using (var request = new HttpRequestMessage(HttpMethod.Get, "https://contoso.example/api/Reports/copilot?months=" + months))
                    using (var controller = new ReportsAPIController(scopes, () => cognitive, contexts, cache))
                    {
                        configuration.Properties[typeof(PortalAccessPolicy)] = PortalAccessPolicy.Enforcing;
                        request.SetConfiguration(configuration);
                        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                        var identity = new ClaimsIdentity("Test");
                        foreach (var role in roles) identity.AddClaim(new Claim("roles", role));
                        controller.Request = request;
                        controller.Configuration = configuration;
                        controller.User = new ClaimsPrincipal(identity);
                        using (var response = await (await controller.Copilot(months)).ExecuteAsync(CancellationToken.None))
                        {
                            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true, "HTTP caches must not reuse a privileged response.");
                            Assert.IsTrue(response.Headers.CacheControl.Private);
                            var json = await response.Content.ReadAsStringAsync();
                            if (roles.Contains(PortalRoles.SeePii))
                                Assert.IsFalse(json.Contains("\"promptBreakdownsWithheld\""), "Privileged clients keep the prior payload shape.");
                            else if (cognitive)
                                StringAssert.Contains(json, "\"promptBreakdownsWithheld\":true");
                            return JsonConvert.DeserializeObject<ReportAreaData>(json);
                        }
                    }
                }

                async Task<(ReportAreaData Payload, int Queries)> ReadAndCountQueries(int months, params string[] roles)
                {
                    var before = contexts.Created;
                    var payload = await Read(months, true, roles);
                    return (payload, contexts.Created - before);
                }

                foreach (var months in new[] { 1, 3, 6 })
                {
                    (ReportAreaData Payload, int Queries) restrictedRead;
                    (ReportAreaData Payload, int Queries) privilegedRead;
                    if (months == 1)
                    {
                        restrictedRead = await ReadAndCountQueries(months);
                        privilegedRead = await ReadAndCountQueries(months, PortalRoles.SeePii);
                    }
                    else
                    {
                        privilegedRead = await ReadAndCountQueries(months, PortalRoles.SeePii);
                        restrictedRead = await ReadAndCountQueries(months);
                    }
                    Assert.AreEqual(4 + 2, privilegedRead.Queries, "Only See PII runs the two ranking queries.");
                    Assert.AreEqual(4 + 2, restrictedRead.Queries,
                        "Only a reader held to the small-group floor runs the two that count the people behind the weeks.");

                    var privileged = privilegedRead.Payload;
                    var standard = restrictedRead.Payload;
                    var cached = await ReadAndCountQueries(months, PortalRoles.Administration, PortalRoles.ConversationContent);
                    Assert.AreEqual(0, cached.Queries, "A repeat reader in the same permission class uses the cache.");
                    Assert.IsFalse(privileged.PromptBreakdownsWithheld);
                    var phrase = privileged.Charts.Single(c => c.Key == "copilot-key-phrases");
                    var language = privileged.Charts.Single(c => c.Key == "copilot-languages");
                    Assert.IsNull(phrase.Error);
                    Assert.IsNull(language.Error);
                    var expected = months == 1 ? Math.Min(people, 4) : people;
                    CollectionAssert.AreEqual(expected == 0 ? Array.Empty<string>() : new[] { "Σχέδιο Contoso" },
                        phrase.Categories.Select(c => c.Label).ToArray());
                    CollectionAssert.AreEqual(expected == 0 ? Array.Empty<string>() : new[] { "Greek" },
                        language.Categories.Select(c => c.Label).ToArray());
                    Assert.AreEqual((double)expected, phrase.Categories.Sum(c => c.Value));
                    Assert.AreEqual((double)expected, language.Categories.Sum(c => c.Value));

                    CollectionAssert.AreEqual(new[] { "copilot-interactions", "copilot-users", "copilot-hosts", "copilot-sentiment" },
                        standard.Charts.Select(c => c.Key).ToArray(), "Neither ranking nor any chart-level metadata may be present.");
                    Assert.IsTrue(standard.Charts.All(c => c.Error == null), "The remaining charts must still load.");
                    Assert.IsTrue(standard.PromptBreakdownsWithheld);
                    var sentiment = standard.Charts.Last();
                    Assert.AreEqual((long)expected, privileged.Charts.Single(c => c.Key == "copilot-sentiment").Coverage.Scored);
                    if (expected > 0 && expected < 5)
                    {
                        Assert.IsNull(sentiment.Coverage, "A handful of people's prompts are not counted for this reader.");
                        Assert.IsTrue(sentiment.PeriodWithheld);
                    }
                    else
                    {
                        Assert.AreEqual((long)expected, sentiment.Coverage.Scored);
                    }
                    Assert.IsFalse(sentiment.PeopleUnchecked, "The query that counts them must run.");
                    Assert.IsTrue(sentiment.Series.Single().Points.All(p => p.Value == null),
                        "No week here has five people, even when the period does.");
                    Assert.AreEqual(expected > 0, sentiment.Series.Single().Points.Any(p => p.Withheld));
                    Assert.AreEqual(JsonConvert.SerializeObject(standard),
                        JsonConvert.SerializeObject(cached.Payload), "Other portal roles do not grant the rankings.");
                }

                var unconfigured = await Read(1, false);
                Assert.IsFalse(unconfigured.CognitiveConfigured);
                Assert.IsFalse(unconfigured.PromptBreakdownsWithheld, "Missing configuration is not a permission refusal.");
                Assert.IsFalse(unconfigured.Charts.Any(c => c.Key == "copilot-sentiment"));
            }
        }

        private sealed class PromptReportContextFactory : IAnalyticsDbContextFactory
        {
            private readonly string _connection;
            private int _created;
            public int Created => Volatile.Read(ref _created);
            public PromptReportContextFactory(string connection) => _connection = connection;
            public AnalyticsEntitiesContext Create()
            {
                Interlocked.Increment(ref _created);
                return new PromptReportContext(_connection);
            }
        }

        private sealed class PromptReportContext : AnalyticsEntitiesContext
        {
            static PromptReportContext() => Database.SetInitializer<PromptReportContext>(null);
            public PromptReportContext(string connection) : base(new SqlConnection(connection)) { }
        }

        private static async Task<ReportAreaData> Area(ReportScopeResolver scopes, Func<ReportsAPIController, Task<IHttpActionResult>> call)
        {
            var configuration = new HttpConfiguration();
            configuration.Properties[typeof(PortalAccessPolicy)] = PortalAccessPolicy.Enforcing;
            var request = new HttpRequestMessage(HttpMethod.Get, "https://contoso.example/api/Reports");
            request.SetConfiguration(configuration);

            var identity = new ClaimsIdentity("Test");
            identity.AddClaim(new Claim("upn", "rep@contoso.com"));

            var controller = new ReportsAPIController(scopes)
            {
                Request = request,
                Configuration = configuration,
                User = new ClaimsPrincipal(identity),
            };

            using (var result = await (await call(controller)).ExecuteAsync(CancellationToken.None))
            {
                Assert.AreEqual(HttpStatusCode.OK, result.StatusCode, "The area did not answer 200.");
                return await result.Content.ReadAsAsync<ReportAreaData>();
            }
        }

        /// <summary>Five people in Sales - the fewest a reader without See PII may be shown - and one elsewhere.</summary>
        private sealed class Directory : IUserDirectorySource
        {
            private readonly UserDirectorySnapshot _snapshot;

            public Directory()
            {
                var builder = new UserDirectorySnapshotBuilder();
                builder.AddUser(new UserDirectoryEntry { UserId = 1, UserPrincipalName = "director@contoso.com", Department = "Sales" });
                builder.AddUser(new UserDirectoryEntry { UserId = 2, UserPrincipalName = "rep@contoso.com", Department = "Sales" });
                builder.AddUser(new UserDirectoryEntry { UserId = 3, UserPrincipalName = "peer@contoso.com", Department = "Sales" });
                builder.AddUser(new UserDirectoryEntry { UserId = 5, UserPrincipalName = "analyst@contoso.com", Department = "Sales" });
                builder.AddUser(new UserDirectoryEntry { UserId = 6, UserPrincipalName = "planner@contoso.com", Department = "Sales" });
                builder.AddUser(new UserDirectoryEntry { UserId = 4, UserPrincipalName = "engineer@contoso.com", Department = "Engineering" });
                _snapshot = builder.Build(new DateTime(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc));
            }

            public Task<UserDirectorySnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(_snapshot);

            public void Prefetch()
            {
            }

            public void Invalidate()
            {
            }
        }

        #endregion
    }
}
