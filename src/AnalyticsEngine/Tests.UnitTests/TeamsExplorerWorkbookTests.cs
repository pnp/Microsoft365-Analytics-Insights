extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.Localisation;
using Common.Entities.TeamsExplorer;
using Common.Entities.UserFilters;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;
using static Tests.UnitTests.CopilotInvestmentWorkbookLanguageTests;

namespace Tests.UnitTests
{
    [TestClass]
    public class TeamsExplorerWorkbookTests
    {
        private const string Url = "api/TeamsExplorer/workbook/";

        [TestMethod]
        public async Task Workbook_UsesTheDisplayedScopeGroupingAndCache_AndFoldsSmallGroupsBeforeTop()
        {
            var store = new Store();
            var filter = GlobalFilterProviders.Fixed(new GlobalFilterRecord
            {
                StorageAvailable = true, Revision = 1, FilterJson = "[{\"d\":\"department\",\"v\":[\"Sales\"]}]",
            });
            var resolver = new ReportScopeResolver(filter, new Directory());
            using (var cache = new MemoryCache("teams-filtered"))
            using (var host = Host(store, cache, resolver))
            {
                const string path = "adoption?days=90&groupBy=office";
                await host.Client.GetStringAsync("api/TeamsExplorer/" + path);
                var sheets = await Download(host, path + "&language=es&top=1", spanish: true);
                var texts = Texts(sheets);
                Assert.AreEqual(1, store.Reads.Count, "The workbook must share the page read and never load unrelated tabs.");
                var query = store.Reads.Single();
                Assert.IsTrue(query.UserScope.IsRestricted && query.DirectoryPopulation);
                Assert.AreEqual(int.MaxValue, query.Top);
                Assert.AreEqual(90, query.Days);
                Assert.AreEqual("office", query.GroupBy);
                var from = sheets[0].Cells.Single(c => c.Ref == "B6");
                Assert.AreEqual("5", from.Style);
                Assert.AreEqual(query.UsageFromUtc.ToOADate(), double.Parse(from.Value, CultureInfo.InvariantCulture));
                Assert.IsTrue(texts.Any(t => t.StartsWith("Aplicado a las personas.")));
                CollectionAssert.Contains(texts, "Oficina");
                CollectionAssert.Contains(texts, "Otros grupos combinados");
                CollectionAssert.Contains(texts, "Móvil (cualquiera)");
                CollectionAssert.DoesNotContain(texts, "Tiny");
                CollectionAssert.DoesNotContain(texts, "Complement");
                CollectionAssert.DoesNotContain(texts, "Beyond top");
                CollectionAssert.Contains(texts, "=Πωλήσεις & <Ventas>");
                var rows = sheets[2].Cells;
                Assert.AreEqual("0.625", rows.Single(c => c.Ref == "C3").Value);
                Assert.AreEqual("4", rows.Single(c => c.Ref == "C3").Style, "Numeric Excel percentage, not locale-formatted text.");
                Assert.AreEqual("8", rows.Single(c => c.Ref == "B23").Value, "Twenty named groups, then the combined group.");
                Assert.IsFalse(sheets.SelectMany(s => s.Cells).Any(c => c.Formula));
                Assert.IsFalse(texts.Any(t => t.Contains("SELECT") || t.Contains("{count}")));

                host.Principal = PortalTestHost.SignedIn(PortalRoles.Administration, PortalRoles.SeePii);
                host.Client.DefaultRequestHeaders.Add("Cookie", "GlobalFilterBypass=1");
                var bypass = await Download(host, path);
                Assert.IsFalse(store.Reads.Last().UserScope.IsRestricted);
                CollectionAssert.Contains(Texts(bypass), "Not applied");
                CollectionAssert.Contains(Texts(bypass), "Tiny");
                Assert.AreEqual(TeamsExplorerQuery.DefaultTop, store.Reads.Last().Top);
            }
        }

        [TestMethod]
        public async Task Workbook_RefusesATooSmallGlobalFilter_EvenWithAReaderBypassCookie()
        {
            var store = new Store();
            var filter = GlobalFilterProviders.Fixed(new GlobalFilterRecord
            {
                StorageAvailable = true, Revision = 1, FilterJson = "[{\"d\":\"department\",\"v\":[\"Marketing\"]}]",
            });
            using (var cache = new MemoryCache("teams-too-small"))
            using (var host = Host(store, cache, new ReportScopeResolver(filter, new Directory())))
            {
                host.Client.DefaultRequestHeaders.Add("Cookie", "GlobalFilterBypass=1");
                Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Client.GetAsync(Url + "people")).StatusCode);
                Assert.AreEqual(0, store.Reads.Count);
            }
        }

        [TestMethod]
        public async Task Workbook_WithoutSeePii_OmitsNamesSmallRowsAndComplements_AndNeverRestoresTotals()
        {
            var store = new Store();
            using (var cache = new MemoryCache("teams-privacy"))
            using (var host = Host(store, cache))
            {
                foreach (var seePii in new[] { true, false, true })
                {
                    host.Principal = PortalTestHost.SignedIn(seePii ? PortalRoles.SeePii : PortalRoles.Administration);
                    var people = await Download(host, "people");
                    var calls = await Download(host, "meetings");
                    var teams = await Download(host, "collaboration");
                    var conversations = await Download(host, "conversations");
                    var overview = await Download(host, "overview");
                    var all = people.Concat(calls).Concat(teams).Concat(conversations).Concat(overview).ToList();
                    var texts = Texts(all);
                    foreach (var name in new[] { "champion@contoso.com", "dormant@contoso.com", "organiser@contoso.com",
                        "attendee@contoso.com", "Small team", "Other team", "Small channel", "Other channel",
                        "Small department", "Other department", "Secret phrase", "Private language", "Private tab" })
                        Assert.AreEqual(seePii, texts.Contains(name), name);
                    CollectionAssert.Contains(texts, "Visible team");
                    CollectionAssert.Contains(texts, "Visible department");
                    var trend = calls[1].Cells;
                    Assert.AreEqual("30", trend.Single(c => c.Ref == "B3").Value);
                    foreach (var address in new[] { "B4", "C4", "D4", "B5", "C5", "D5" })
                        Assert.AreEqual(!seePii, trend.Single(c => c.Ref == address).Text == "Hidden to protect privacy", address);
                    if (seePii) continue;

                    Assert.AreEqual(2, people.Count, "Only the summary and department counts should remain.");
                    Assert.AreEqual(1, people[1].Cells.Count(c => c.Value != null), "The departments must not add up to the hidden Power segment.");
                    Assert.IsFalse(overview.SelectMany(s => s.Cells).Any(c => c.Value == "29" || c.Value == "3"));
                    Assert.IsFalse(overview.SelectMany(s => s.Cells).Any(c => c.Value == "4567"), "Activity of three people.");
                    Assert.IsFalse(teams.SelectMany(s => s.Cells).Any(c => c.Value == "9876"), "Reactions of two people.");
                    Assert.IsFalse(conversations.SelectMany(s => s.Cells).Any(c => c.Value == "7654"), "Unpublished trend messages.");
                    Assert.AreEqual("30", teams[1].Cells.Single(c => c.Ref == "F3").Value);
                    Assert.AreEqual(1, teams[1].Cells.Count(c => c.Ref.StartsWith("F") && c.Value != null));
                    Assert.AreEqual(1, conversations.Single(s => s.Name == "Sentiment by team").Cells.Count(c => c.Ref.StartsWith("B") && c.Value != null));
                }
            }
        }

        [TestMethod]
        public async Task Overview_WritesOnlyTheReadersFindings_WithLocalisedHeadlinesAndDetails()
        {
            using (var cache = new MemoryCache("teams-findings"))
            using (var host = Host(new Store(), cache))
            {
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var english = Texts(await Download(host, "overview"));
                CollectionAssert.Contains(english, "3 of 30 teams have no recorded owner.");
                CollectionAssert.Contains(english, "25.5% of calls started outside working hours or at the weekend.");
                Assert.IsTrue(english.Any(t => t.StartsWith("Most conversation is happening in private chats")));

                var spanish = Texts(await Download(host, "overview?language=es", true));
                CollectionAssert.Contains(spanish, "3 de 30 equipos no tienen ningún propietario registrado.");
                CollectionAssert.Contains(spanish, "25,5% de las llamadas empezaron fuera del horario laboral o durante el fin de semana.");
                CollectionAssert.Contains(spanish, "3 de 10 usuarios del directorio. En la escala de adopción, esto es \"necesita atención\".");

                host.Principal = PortalTestHost.SignedIn(PortalRoles.Administration);
                var limited = Texts(await Download(host, "overview"));
                CollectionAssert.Contains(limited, "3 of 30 teams have no recorded owner.");
                Assert.IsFalse(limited.Any(t => t.Contains("25.5%") || t.Contains("3 of 10") || t.Contains("private chats")));
            }
        }

        [TestMethod]
        public void Overview_UsesTheReplacementFinding_WhenTooFewOrganisersAreBehindTheOriginal()
        {
            var inputs = new TeamsJudgementInputs
            {
                CallsAvailable = true, OrganiserConcentrationPct = 85.5, MeetingsPerActiveUser = 2.5,
                TeamsAnalyticsAvailable = true, TotalTeams = 30, ActiveTeams = 12,
            };
            var tab = new TeamsOverview
            {
                Kpis = { Calls = 200, MeetingsPerActiveUser = 2.5, TotalTeams = 30, ActiveTeams = 12 },
                CallAttendees = 60,
                CallFinding = new TeamsCallFindingFacts { Inputs = inputs, Organisers = 20, InHoursAttendees = 60 },
                Judgements = TeamsExplorerScoring.Judgements(inputs),
            };
            var query = TeamsExplorerQuery.Create(28, new DateTime(2026, 2, 2));
            var full = Texts(Sheets(TeamsExplorerWorkbook.Build(tab, query, PortalLanguage.English, true)));
            CollectionAssert.Contains(full, "The busiest tenth of organisers ran 85.5% of all meetings.");
            var limited = Texts(Sheets(TeamsExplorerWorkbook.Build(tab.WithoutSmallGroups(5), query, PortalLanguage.Spanish, false)));
            CollectionAssert.Contains(limited, "Los usuarios activos asistieron a 2,5 reuniones de media cada uno.");
            CollectionAssert.Contains(limited, "12 de 30 equipos tuvieron un mensaje de canal (40%).");
            Assert.IsFalse(limited.Any(t => t.Contains("85,5") || t.Contains("85.5")));
        }

        [TestMethod]
        public void EmptyBreakdowns_DistinguishHiddenGroupsFromNoActivity_InBothLanguages()
        {
            var query = TeamsExplorerQuery.Create(28, new DateTime(2026, 2, 2));
            var adoption = new TeamsAdoption
            {
                Breakdown = { new TeamsDemographicRow { Name = "Tiny", KnownUsers = 3, ActiveUsers = 2 } },
            };
            var meetings = new TeamsMeetings
            {
                Kpis = { Calls = 8, Attendees = 8 },
                ModalityMix = { new TeamsBucketRow { Key = "audio", Count = 3, People = 2 } },
            };
            var collaboration = new TeamsCollaboration
            {
                ReactionMix = { new TeamsBucketRow { Label = "like", Count = 2, People = 2 } },
            };
            var people = new TeamsPeople { ChampionsByDepartment = { new TeamsNamedCountRow { Name = "Tiny", Count = 2 } } };
            foreach (var language in new[] { PortalLanguage.English, PortalLanguage.Spanish })
            {
                var catalog = PortalCatalog.For("teamsExplorer", language);
                string Message(string key) => catalog.Text("teamsExplorer." + key, ("count", "5"));
                List<string> Export(TeamsExplorerSection tab) => Texts(Sheets(TeamsExplorerWorkbook.Build(tab, query, language, false)));
                var hidden = Export(adoption.WithoutSmallGroups(5));
                CollectionAssert.Contains(hidden, Message("adoption.reachBy.allGroupsSmall"));
                CollectionAssert.DoesNotContain(hidden, "Tiny");
                var empty = Sheets(TeamsExplorerWorkbook.Build(new TeamsAdoption().WithoutSmallGroups(5), query, language, false));
                Assert.AreEqual(Message("excel.empty"), empty[2].Cells.Single(c => c.Ref == "A3").Text);
                var calls = Export(meetings.WithoutIndividualData().WithoutSmallGroups(5));
                CollectionAssert.Contains(calls, Message("meetings.buckets.allSmall"));
                CollectionAssert.Contains(calls, Message("meetings.modalities.allSmall"));
                CollectionAssert.Contains(Export(collaboration.WithoutSmallGroups(5)), Message("collaboration.reactionsUsed.allSmall"));
                CollectionAssert.Contains(Export(people.WithoutIndividualData(5)), Message("people.championDepartments.allSmall"));
            }
        }

        [TestMethod]
        public async Task Workbook_TranslatesMeetingBucketsAndPreservesNumericCellsUnderSpanishCulture()
        {
            var before = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES");
                using (var cache = new MemoryCache("teams-es"))
                using (var host = Host(new Store(), cache))
                {
                    host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                    var sheets = await Download(host, "meetings?language=es-ES", spanish: true);
                    var texts = Texts(sheets);
                    foreach (var label in new[] { "Reuniones y llamadas", "Menos de 5 minutos", "Uso compartido de pantalla", "Buena", "lunes" })
                        CollectionAssert.Contains(texts, label, label);
                    Assert.IsTrue(sheets[0].Cells.Any(c => c.Value == "12.5"));
                    Assert.IsFalse(sheets.SelectMany(s => s.Cells).Any(c => c.Value == "NaN" || c.Value == "Infinity"));
                    foreach (var tab in new[] { "overview", "people", "conversations", "collaboration" })
                    {
                        var translated = Texts(await Download(host, tab + "?language=es", true));
                        CollectionAssert.Contains(translated, "Explorador de Teams");
                        Assert.IsFalse(translated.Any(t => t.Contains("{")), tab);
                    }
                }
            }
            finally { CultureInfo.CurrentCulture = before; }
        }

        [TestMethod]
        public async Task Workbook_RefusesUnknownUnavailableSuppressedOrFailedTabs_WithoutDiagnostics()
        {
            var store = new Store { Failed = true };
            using (var cache = new MemoryCache("teams-errors"))
            using (var host = Host(store, cache))
            {
                Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync(Url + "unknown")).StatusCode);
                Assert.AreEqual(0, store.Reads.Count);
                var failed = await host.Client.GetAsync(Url + "adoption");
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
                Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("diagnostic"));
                store.FewAttendees = true;
                Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await host.Client.GetAsync(Url + "meetings")).StatusCode);
                store.Sources.UsageReports = false;
                Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await host.Client.GetAsync(Url + "people")).StatusCode);
            }
        }

        private static async Task<List<(string Name, List<Cell> Cells)>> Download(PortalTestHost host, string path, bool spanish = false)
        {
            using (var response = await host.Client.GetAsync(Url + path))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
                Assert.IsTrue(response.Headers.CacheControl?.Private == true && response.Headers.CacheControl.NoStore);
                var headers = response.Content.Headers;
                Assert.AreEqual("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", headers.ContentType.MediaType);
                Assert.AreEqual("attachment", headers.ContentDisposition.DispositionType);
                Assert.AreEqual(spanish ? "explorador-de-teams.xlsx" : "teams-explorer.xlsx", headers.ContentDisposition.FileName);
                var sheets = Sheets(await response.Content.ReadAsByteArrayAsync());
                Assert.AreEqual(spanish ? "Resumen" : "Summary", sheets[0].Name);
                return sheets;
            }
        }

        private static PortalTestHost Host(Store store, MemoryCache cache, ReportScopeResolver scopes = null) =>
            new PortalTestHost(new[] { typeof(TeamsExplorerAPIController) }, PortalTestHost.SignedIn(), PortalAccessPolicy.Enforcing,
                _ => new TeamsExplorerAPIController(store, () => store.Sources, scopes, cache: cache));

        private sealed class Directory : IUserDirectorySource
        {
            public Task<UserDirectorySnapshot> GetAsync(CancellationToken token) => Task.FromResult(ActivityAnalysisReadModelTests.Directory());
            public void Prefetch() { }
            public void Invalidate() { }
        }

        private sealed class Store : ITeamsExplorerStore
        {
            internal readonly TeamsExplorerSources Sources = new TeamsExplorerSources
                { UsageReports = true, Calls = true, TeamsAnalytics = true, Cognitive = true };
            internal readonly List<TeamsExplorerQuery> Reads = new List<TeamsExplorerQuery>();
            internal bool Failed, FewAttendees;

            private Task<T> Read<T>(TeamsExplorerQuery query, T value) where T : TeamsExplorerSection
            {
                Reads.Add(query);
                value.Window = TeamsExplorerWindow.From(query);
                return Task.FromResult(value);
            }

            public Task<Tuple<int, int>> GetTeamCountsAsync() => throw new NotSupportedException();
            private static List<TeamsSegmentSlice> Mix() => new List<TeamsSegmentSlice>
            {
                new TeamsSegmentSlice { Segment = "Power", Users = 29 },
                new TeamsSegmentSlice { Segment = "Regular", Users = 3 },
                new TeamsSegmentSlice { Segment = "Light", Users = 80 },
            };

            public Task<TeamsOverview> GetOverviewAsync(TeamsExplorerQuery q, TeamsExplorerSources sources) =>
                Read(q, new TeamsOverview
                {
                    Kpis = { ActiveUsers = 3, KnownUsers = 10, ReachPct = 30, MeetingsAttended = 4567, Calls = 200, TotalTeams = 30 },
                    Judgements = TeamsExplorerScoring.Judgements(new TeamsJudgementInputs
                    {
                        UsageReportsAvailable = true, CallsAvailable = true, TeamsAnalyticsAvailable = true,
                        ActiveUsers = 3, KnownUsers = 10, TotalTeams = 30, OwnerlessTeams = 3, AfterHoursPct = 25.5,
                    }),
                    SegmentMix = Mix(),
                    Dormancy = new TeamsDormancy { Reason = TeamsDormancy.IncompleteImport, UnmeasuredUsers = 3, ImportedDays = 20, ExpectedDays = 28 },
                });

            public Task<TeamsAdoption> GetAdoptionAsync(TeamsExplorerQuery q)
            {
                var model = new TeamsAdoption { GroupBy = q.GroupBy };
                model.Queries.Add(new TeamsExplorerQueryInfo { Key = "adoption-breakdown", Sql = "SELECT 1", Error = Failed ? "diagnostic" : null });
                model.Devices.Add(new TeamsDeviceRow { PlatformKey = "mobile", Users = 8 });
                model.Breakdown.Add(new TeamsDemographicRow { Name = "Tiny", KnownUsers = 2, ActiveUsers = 2 });
                model.Breakdown.Add(new TeamsDemographicRow { Name = "Complement", KnownUsers = 8, ActiveUsers = 6 });
                for (var i = 0; i <= 20; i++)
                    model.Breakdown.Add(new TeamsDemographicRow { Name = i == 0 ? "=Πωλήσεις & <Ventas>" : i == 20 ? "Beyond top" : "Group " + i,
                        KnownUsers = 16, ActiveUsers = 10, ReachPct = 62.5 });
                model.Breakdown = model.Breakdown.Take(q.Top).ToList();
                return Read(q, model);
            }

            public Task<TeamsMeetings> GetMeetingsAsync(TeamsExplorerQuery q)
            {
                var tab = new TeamsMeetings
                {
                    Kpis = { Calls = 45, Attendees = FewAttendees ? 4 : 20, CallHours = 12.5, MeanAttendees = double.NaN },
                    TopOrganisers = { Count("organiser@contoso.com", 10) },
                    TopAttendees = { Count("attendee@contoso.com", 10) },
                    DurationDistribution = { new TeamsBucketRow { Key = "<5", Count = 8 } },
                    ModalityMix = { new TeamsBucketRow { Key = "screenSharing", Count = 8, People = 6 } },
                    Heatmap = { new TeamsHeatCell { DayOfWeek = 0, Hour = 12, Calls = 8 } },
                    Quality = { FeedbackCount = 7, Ratings = { new TeamsBucketRow { Key = "good", Count = 7 } } },
                };
                foreach (var n in new[] { 30, 3, 12 })
                    tab.Trend.Add(new TeamsCallTrendPoint { WeekStart = q.FromUtc.AddDays(7 * tab.Trend.Count),
                        Attendees = Math.Min(20, n), Calls = n, Minutes = n * 10 });
                return Read(q, tab);
            }

            private static TeamsNamedCountRow Count(string name, int count) => new TeamsNamedCountRow { Name = name, Count = count };

            public Task<TeamsPeople> GetPeopleAsync(TeamsExplorerQuery q) => Read(q, new TeamsPeople
            {
                SegmentMix = Mix(),
                NamesObfuscated = true,
                Champions = { new TeamsPersonRow { UserPrincipalName = "champion@contoso.com", Segment = "Power" } },
                Dormant = { new TeamsPersonRow { UserPrincipalName = "dormant@contoso.com", Segment = "Dormant" } },
                ChampionsByDepartment = { Count("Visible department", 20), Count("Small department", 2), Count("Other department", 7) },
            });

            public Task<TeamsCollaboration> GetCollaborationAsync(TeamsExplorerQuery q) => Read(q, new TeamsCollaboration
            {
                Kpis = { ChannelMessages = 45, Reactions = 9876, ReactingPeople = 2 },
                Teams = {
                    new TeamsTeamRow { Name = "Visible team", Members = 20, Messages = 30, Reactions = 9876, ReactingUsers = 2 },
                    new TeamsTeamRow { Name = "Small team", Members = 2, Messages = 3 },
                    new TeamsTeamRow { Name = "Other team", Members = 7, Messages = 12 },
                },
                TabUsage = { Count("Private tab", 1) },
            });

            public Task<TeamsConversations> GetConversationsAsync(TeamsExplorerQuery q, bool cognitiveAvailable) =>
                Read(q, new TeamsConversations
                {
                    CognitiveAvailable = cognitiveAvailable,
                    Keywords = { Count("Secret phrase", 10) },
                    Languages = { Count("Private language", 11) },
                    SentimentTrend = { new TeamsSentimentPoint { WeekStart = q.FromUtc, Messages = 7654, Members = 2, Sentiment = 0.5 } },
                    SentimentByTeam = Sentiment("team"),
                    SentimentByChannel = Sentiment("channel"),
                });

            private static List<TeamsSentimentRow> Sentiment(string kind) => new List<TeamsSentimentRow>
            {
                new TeamsSentimentRow { Name = "Visible " + kind, Members = 20, Messages = 30 },
                new TeamsSentimentRow { Name = "Small " + kind, Members = 2, Messages = 3 },
                new TeamsSentimentRow { Name = "Other " + kind, Members = 7, Messages = 12 },
            };
        }
    }
}
