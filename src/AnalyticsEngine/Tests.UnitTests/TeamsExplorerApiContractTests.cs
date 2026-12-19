extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.TeamsExplorer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    /// <summary>
    /// Pins the JSON contract of every Teams Explorer model that reaches the portal.
    /// </summary>
    /// <remarks>
    /// This exists because of a real, shipped defect. The web application configures NO camelCase
    /// contract resolver, so each Teams Explorer model opts in individually with
    /// <c>[JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))]</c>.
    /// <see cref="TeamsJudgement"/> lives in <c>TeamsExplorerScoring.cs</c> rather than next to the
    /// other models and was the one type that never got the attribute, so it serialised as
    /// <c>Headline</c> / <c>Detail</c> / <c>Tone</c>. The Overview tab read <c>judgement.headline</c>,
    /// got <c>undefined</c>, and rendered a row of correctly-counted, completely blank cards.
    ///
    /// Nothing in C# can see that failure: the scoring, the controller and the model were each
    /// correct in isolation and every unit test passed. Only loading the page in a browser showed it.
    /// So the contract is asserted here, over the whole reachable object graph, rather than type by
    /// type - a new model added without the attribute fails the build instead of the page.
    /// </remarks>
    [TestClass]
    public class TeamsExplorerApiContractTests
    {
        /// <summary>The payload roots - one per <c>api/TeamsExplorer/*</c> endpoint.</summary>
        private static readonly Type[] PayloadRoots =
        {
            typeof(TeamsExplorerAvailability),
            typeof(TeamsOverview),
            typeof(TeamsAdoption),
            typeof(TeamsMeetings),
            typeof(TeamsCollaboration),
            typeof(TeamsConversations),
            typeof(TeamsPeople),
        };

        /// <summary>
        /// Every model reachable from a Teams Explorer response must serialise camelCase, either by
        /// carrying the naming strategy or by naming each property explicitly.
        /// </summary>
        [TestMethod]
        public void EveryModelReachableFromATeamsExplorerResponseSerialisesCamelCase()
        {
            var failures = new List<string>();

            foreach (var type in ReachableModels())
            {
                var naming = type.GetCustomAttribute<JsonObjectAttribute>()?.NamingStrategyType;
                if (naming == typeof(CamelCaseNamingStrategy)) continue;

                var unnamed = type
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.GetIndexParameters().Length == 0)
                    .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() == null)
                    .Where(p =>
                    {
                        var name = p.GetCustomAttribute<JsonPropertyAttribute>()?.PropertyName;
                        return string.IsNullOrEmpty(name) || !char.IsLower(name[0]);
                    })
                    .Select(p => p.Name)
                    .ToList();

                if (unnamed.Count > 0)
                {
                    failures.Add(
                        $"{type.Name} is serialised to the portal but neither declares "
                        + "[JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))] nor gives a camelCase "
                        + "[JsonProperty] name to: " + string.Join(", ", unnamed));
                }
            }

            Assert.AreEqual(
                0,
                failures.Count,
                "This app has no camelCase contract resolver, so these would serialise in PascalCase and the "
                + "portal would read undefined:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
        }

        /// <summary>
        /// The exact defect, asserted end to end: a serialised overview carries the judgement fields
        /// the Overview tab renders, spelled the way the TypeScript spells them.
        /// </summary>
        [TestMethod]
        public void SerialisedJudgementsCarryTheFieldsTheOverviewTabRenders()
        {
            var overview = new TeamsOverview();
            overview.Judgements.Add(new TeamsJudgement("reach", "good", "Headline sentence.", "Detail sentence."));

            var judgement = JObject.Parse(JsonConvert.SerializeObject(overview))["judgements"].Single();

            Assert.AreEqual("reach", (string)judgement["key"]);
            Assert.AreEqual("good", (string)judgement["tone"]);
            Assert.AreEqual("Headline sentence.", (string)judgement["headline"],
                "The Overview tab reads judgement.headline. PascalCase here renders a blank card.");
            Assert.AreEqual("Detail sentence.", (string)judgement["detail"]);

            Assert.IsNull(judgement["Headline"], "PascalCase must not be emitted alongside the camelCase name.");
        }

        /// <summary>
        /// The judgements the scoring actually produces all survive serialisation with a non-empty
        /// headline, so an empty card can only mean "no finding", never "wrong field name".
        /// </summary>
        [TestMethod]
        public void EveryProducedJudgementSerialisesWithContent()
        {
            var findings = TeamsExplorerScoring.Judgements(new TeamsJudgementInputs
            {
                UsageReportsAvailable = true,
                CallsAvailable = true,
                TeamsAnalyticsAvailable = true,
                ActiveUsers = 859,
                KnownUsers = 955,
                OpenCollaborationPct = 50.4,
                MeetingsPerActiveUser = 19.5,
                AfterHoursPct = 4,
                OrganiserConcentrationPct = 30,
                ActiveTeams = 13,
                TotalTeams = 13,
            });

            Assert.IsTrue(findings.Count > 0, "This input should produce headline findings.");

            foreach (var serialised in JArray.Parse(JsonConvert.SerializeObject(findings)))
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace((string)serialised["headline"]),
                    "A judgement serialised without a headline renders as an empty card: " + serialised);
                Assert.IsFalse(string.IsNullOrWhiteSpace((string)serialised["detail"]), serialised.ToString());
                Assert.IsFalse(string.IsNullOrWhiteSpace((string)serialised["tone"]), serialised.ToString());
            }
        }

        #region Exports

        /// <summary>
        /// A failed query used to come back as a 200 with a header-only file - "nobody is dormant" - because the
        /// store captures the failure as the section's error and returns no rows.
        /// </summary>
        [TestMethod]
        public async Task Export_WhoseQueryFailed_IsA503WithItsKey_NotAnEmptyFile()
        {
            var store = new ExportStore();
            store.People.Queries.Add(new TeamsExplorerQueryInfo { Key = "people-dormant", Error = "synthetic: Execution Timeout Expired on dbo.users" });

            using (var host = ExportHost(store))
            {
                var response = await host.Client.GetAsync("api/TeamsExplorer/export/dormant");
                var body = await response.Content.ReadAsStringAsync();

                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.IsNull(response.Content.Headers.ContentDisposition, "No file is offered.");
                var failure = JObject.Parse(body);
                Assert.AreEqual("exportQueryFailed", (string)failure["code"]);
                Assert.AreEqual("people-dormant", (string)failure["queryKey"]);
                Assert.IsFalse(body.Contains("dbo.users"), "The SQL error stays on the server: " + body);
            }
        }

        [TestMethod]
        public async Task Export_EachSectionChecksTheQueryThatProducesItsRows()
        {
            var cases = new Dictionary<string, Action<ExportStore>>
            {
                ["people"] = s => s.People.Queries.Add(Failed("people-champions")),
                ["teams"] = s => s.Collaboration.Queries.Add(Failed("collab-teams")),
                ["channels"] = s => s.Collaboration.Queries.Add(Failed("collab-channels")),
                ["adoption"] = s => s.Adoption.Queries.Add(Failed("adoption-breakdown")),
            };

            foreach (var exportCase in cases)
            {
                var store = new ExportStore();
                exportCase.Value(store);
                using (var host = ExportHost(store))
                {
                    var response = await host.Client.GetAsync("api/TeamsExplorer/export/" + exportCase.Key);
                    Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode, exportCase.Key);
                }
            }
        }

        [TestMethod]
        public async Task Export_IsNotSpoiledByAnotherSectionsFailure_AndAnEmptyResultIsStillAFile()
        {
            var store = new ExportStore();
            store.People.Queries.Add(Failed("people-champions"));
            store.People.Queries.Add(new TeamsExplorerQueryInfo { Key = "people-dormant" });

            using (var host = ExportHost(store))
            {
                var response = await host.Client.GetAsync("api/TeamsExplorer/export/dormant");

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode,
                    "The dormant list's own query succeeded; the champions failing is not this file's problem.");
                Assert.AreEqual("text/csv", response.Content.Headers.ContentType.MediaType);
                Assert.IsNotNull(response.Content.Headers.ContentDisposition);
            }
        }

        [TestMethod]
        public async Task Export_ExcelLocaleIsExplicit_AndDefaultBytesRemainInvariant()
        {
            var store = new ExportStore();
            store.Adoption.Breakdown.Add(new TeamsDemographicRow
            {
                Name = "Καλημέρα; Contoso", KnownUsers = 10, ActiveUsers = 7,
                ReachPct = 70, MessagesPerActiveUser = 2.5, MeetingsPerActiveUser = 1.25,
            });
            store.Adoption.Breakdown.Add(new TeamsDemographicRow
            {
                Name = "=1+1, \"Contoso\"\r\nDemo", KnownUsers = 10, ActiveUsers = 5, ReachPct = 50,
            });

            const string path = "api/TeamsExplorer/export/adoption";
            var standard = Encoding.UTF8.GetBytes(
                "\uFEFFDepartment,Known users,Active users,Reach (%),Messages per active user,Meetings per active user\r\n"
                + "Καλημέρα; Contoso,10,7,70,2.5,1.25\r\n"
                + "\"'=1+1, \"\"Contoso\"\"\r\nDemo\",10,5,50,0,0\r\n");
            var spanish = Encoding.UTF8.GetBytes(
                "\uFEFFDepartment;Known users;Active users;Reach (%);Messages per active user;Meetings per active user\r\n"
                + "\"Καλημέρα; Contoso\";10;7;70;2,5;1,25\r\n"
                + "\"'=1+1, \"\"Contoso\"\"\r\nDemo\";10;5;50;0;0\r\n");

            using (var host = ExportHost(store))
            using (var request = new HttpRequestMessage(HttpMethod.Get, path))
            {
                request.Headers.AcceptLanguage.ParseAdd("es-ES");
                using (var response = await host.Client.SendAsync(request))
                {
                    response.EnsureSuccessStatusCode();
                    Assert.AreEqual("text/csv", response.Content.Headers.ContentType.MediaType);
                    Assert.AreEqual("utf-8", response.Content.Headers.ContentType.CharSet);
                    StringAssert.StartsWith(response.Content.Headers.ContentDisposition.FileName, "teams-adoption-breakdown-");
                    CollectionAssert.AreEqual(standard, await response.Content.ReadAsByteArrayAsync());
                }

                foreach (var (locale, expected) in new[] { ("es-ES", spanish), ("en-GB", standard), ("unsupported", standard) })
                {
                    using (var response = await host.Client.GetAsync(path + "?excelLocale=" + locale))
                    {
                        response.EnsureSuccessStatusCode();
                        Assert.AreEqual(locale != "unsupported", response.Content.Headers.ContentDisposition.FileName.Contains("-excel-"), locale);
                        CollectionAssert.AreEqual(expected, await response.Content.ReadAsByteArrayAsync(), locale);
                    }
                }
            }
        }

        private static TeamsExplorerQueryInfo Failed(string key) =>
            new TeamsExplorerQueryInfo { Key = key, Error = "synthetic: the query failed" };

        [TestMethod]
        public async Task FailedExport_LogsTheQueryKeyAndElapsed_WhileTheBodyCarriesNoSqlDetail()
        {
            var store = new ExportStore();
            store.People.Queries.Add(new TeamsExplorerQueryInfo { Key = "people-champions", Error = "synthetic: Server=contoso-sql", ElapsedMs = 1234 });
            var logger = new CapturingLogger();

            using (var host = ExportHost(store, logger))
            {
                var response = await host.Client.GetAsync("api/TeamsExplorer/export/people");
                var body = await response.Content.ReadAsStringAsync();

                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.IsFalse(body.Contains("contoso-sql"), body);
            }

            var line = logger.Single(Microsoft.Extensions.Logging.LogLevel.Error);
            StringAssert.Contains(line, "section=people ");
            StringAssert.Contains(line, "key=people-champions");
            StringAssert.Contains(line, "elapsedMs=1234");
            Assert.IsFalse(line.Contains("contoso-sql"), line);
        }

        [TestMethod]
        public async Task AFailedStoreQuery_LogsATimeoutWarning_WithoutTheExceptionMessage()
        {
            var logger = new CapturingLogger();
            var store = new SqlTeamsExplorerStore(
                new FailingContextFactory(new InvalidOperationException("synthetic: Server=contoso-sql", new TimeoutException("synthetic timeout"))),
                30,
                logger);

            var adoption = await store.GetAdoptionAsync(TeamsExplorerQuery.Create(28, DateTime.UtcNow));

            Assert.IsTrue(adoption.Queries.All(q => !string.IsNullOrEmpty(q.Error)));
            var lines = logger.Lines.Where(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning).Select(l => l.Message).ToList();
            Assert.AreEqual(adoption.Queries.Count, lines.Count, "One Warning per failed query.");
            foreach (var query in adoption.Queries)
            {
                var line = lines.Single(l => l.Contains("key=" + query.Key + " "));
                StringAssert.Contains(line, "exceptionType=TimeoutException");
                StringAssert.Contains(line, "sqlError=none");
                StringAssert.Contains(line, "timedOut=true");
                StringAssert.Contains(line, "elapsedMs=");
                Assert.IsFalse(line.Contains("contoso-sql"), line);
            }
        }

        private sealed class FailingContextFactory : Common.Entities.IAnalyticsDbContextFactory
        {
            private readonly Exception _failure;

            internal FailingContextFactory(Exception failure)
            {
                _failure = failure;
            }

            public Common.Entities.AnalyticsEntitiesContext Create() => throw _failure;
        }

        private static PortalTestHost ExportHost(ExportStore store, Microsoft.Extensions.Logging.ILogger logger = null) =>
            new PortalTestHost(
                new[] { typeof(TeamsExplorerAPIController) },
                PortalTestHost.SignedIn(PortalRoles.SeePii),
                PortalAccessPolicy.Enforcing,
                _ => new TeamsExplorerAPIController(store, () => new TeamsExplorerSources(), null, logger));

        private sealed class ExportStore : ITeamsExplorerStore
        {
            internal TeamsPeople People { get; } = new TeamsPeople();
            internal TeamsCollaboration Collaboration { get; } = new TeamsCollaboration();
            internal TeamsAdoption Adoption { get; } = new TeamsAdoption();

            public Task<Tuple<int, int>> GetTeamCountsAsync() => Task.FromResult(Tuple.Create(0, 0));
            public Task<TeamsOverview> GetOverviewAsync(TeamsExplorerQuery query, TeamsExplorerSources sources) => Task.FromResult(new TeamsOverview());
            public Task<TeamsAdoption> GetAdoptionAsync(TeamsExplorerQuery query) => Task.FromResult(Adoption);
            public Task<TeamsMeetings> GetMeetingsAsync(TeamsExplorerQuery query) => Task.FromResult(new TeamsMeetings());
            public Task<TeamsCollaboration> GetCollaborationAsync(TeamsExplorerQuery query) => Task.FromResult(Collaboration);
            public Task<TeamsConversations> GetConversationsAsync(TeamsExplorerQuery query, bool cognitiveAvailable) => Task.FromResult(new TeamsConversations());
            public Task<TeamsPeople> GetPeopleAsync(TeamsExplorerQuery query) => Task.FromResult(People);
        }

        #endregion

        /// <summary>
        /// Walks the payload roots, collecting every Teams Explorer model type that ends up on the
        /// wire. Property types are unwrapped through nullables and collections.
        /// </summary>
        private static IEnumerable<Type> ReachableModels()
        {
            var seen = new HashSet<Type>();
            var pending = new Queue<Type>(PayloadRoots);

            while (pending.Count > 0)
            {
                var type = pending.Dequeue();
                if (!seen.Add(type)) continue;

                var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.GetIndexParameters().Length == 0);

                foreach (var property in properties)
                {
                    foreach (var candidate in Unwrap(property.PropertyType))
                    {
                        if (IsTeamsExplorerModel(candidate)) pending.Enqueue(candidate);
                    }
                }
            }

            return seen;
        }

        /// <summary>Strips nullables and collection wrappers down to the types actually serialised.</summary>
        private static IEnumerable<Type> Unwrap(Type type)
        {
            var underlying = Nullable.GetUnderlyingType(type) ?? type;

            if (underlying.IsArray)
            {
                return Unwrap(underlying.GetElementType());
            }

            if (underlying.IsGenericType && typeof(IEnumerable).IsAssignableFrom(underlying))
            {
                return underlying.GetGenericArguments().SelectMany(Unwrap);
            }

            return new[] { underlying };
        }

        private static bool IsTeamsExplorerModel(Type type)
        {
            return type.IsClass
                && type != typeof(string)
                && type.Namespace == typeof(TeamsOverview).Namespace;
        }
    }
}
