extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models;
using AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp;
using AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities;
using Common.Entities.AgentProfile;
using Common.Entities.CopilotAdoption;
using Common.Entities.LeadershipCohort;
using Common.Entities.State;
using Common.Entities.TeamsExplorer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.Caching;
using System.Text;
using System.Threading.Tasks;
using System.Web.Http.Controllers;
using AdoptionCache = AnalyticsWeb::Web.AnalyticsWeb.Models.CopilotAdoption.ICopilotAdoptionAnalysisCache;
using AdoptionCoordinator = AnalyticsWeb::Web.AnalyticsWeb.Models.CopilotAdoption.CopilotAdoptionAnalysisCoordinator;
using AdoptionRunner = AnalyticsWeb::Web.AnalyticsWeb.Models.CopilotAdoption.ICopilotAdoptionAnalysisRunner;
using NullAnalysisTelemetry = AnalyticsWeb::Web.AnalyticsWeb.Models.CopilotAdoption.NullCopilotAdoptionAnalysisTelemetry;

namespace Tests.UnitTests
{
    /// <summary>
    /// The endpoints with selectable periods (#844, S3-3): for a reader without See PII, every period but the default is
    /// rounded and says so; the default one, and every period for a reader with See PII, is what it always was. Each fake
    /// answers every period with the same report, so what differs is the rounding. Web activity's are in
    /// <see cref="WebActivityPrivacyFloorTests"/> and Copilot investment's in <see cref="CopilotSpendServiceTests"/>.
    /// </summary>
    [TestClass]
    public class PeriodRoundingApiTests
    {
        [DataTestMethod]
        [DataRow("copilot")]
        [DataRow("copilot-agents")]
        [DataRow("usage")]
        [DataRow("spo-audit")]
        [DataRow("web-traffic")]
        [DataRow("calls")]
        [DataRow("emails")]
        [DataRow("office-apps")]
        public async Task Reports_AreRounded_InEveryPeriodButThreeMonths(string area)
        {
            object Area(int months) => new ReportAreaData
            {
                Area = area,
                Months = months,
                FromWeek = new DateTime(2026, 6, 1),
                Charts =
                {
                    new ReportChart
                    {
                        Key = "contoso-weekly",
                        Type = "timeseries",
                        ValueLabel = "People",
                        WeekPeople = ReportWeekPeople.IsTheValue,
                        Series = new List<ReportSeries> { new ReportSeries { Name = "People", Points = new List<ReportTimePoint>
                        {
                            new ReportTimePoint { WeekStart = new DateTime(2026, 6, 1), Value = 47 },
                            new ReportTimePoint { WeekStart = new DateTime(2026, 6, 8), Value = 63 },
                        } } },
                    },
                },
            };

            using (var cache = new SameForEveryKey(key => key.StartsWith("Reports::Area::", StringComparison.Ordinal)
                ? Area(int.Parse(key.Split(new[] { "::" }, StringSplitOptions.None)[3])) : null))
            using (var host = Host<ReportsAPIController>(() => new ReportsAPIController(ReportScopeResolver.Default, () => false, new NoDatabase(), cache)))
            {
                await IsRoundedOutsideTheDefault<ReportAreaData>(host, "api/Reports/" + area + "?months=3", "api/Reports/" + area + "?months=2");

                host.Principal = PortalTestHost.SignedIn();
                var points = JObject.Parse(await host.Client.GetStringAsync("api/Reports/" + area + "?months=1"))["charts"][0]["series"][0]["points"];
                CollectionAssert.AreEqual(new[] { 45d, 65d }, points.Select(p => (double)p["value"]).ToArray(), "Week by week, as in every other period but the default.");
            }
        }

        [TestMethod]
        public async Task TheDlpPage_IsRounded_InEveryPeriodButTheDefault()
        {
            using (var cache = new SameForEveryKey(key => key.StartsWith("DlpSummary", StringComparison.Ordinal)
                ? (object)RoundedReports.Filled<DlpSummary>() : RoundedReports.Filled<DlpGovernanceSummary>()))
            {
                var summaries = new SharedComputation<DlpSummary>(cache, "DlpSummary::", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
                var governance = new SharedComputation<DlpGovernanceSummary>(cache, "DlpGovernance::", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
                using (var host = Host<DlpAPIController>(() => new DlpAPIController(new NoDatabase(), null, summaries, governance)))
                {
                    await IsRoundedOutsideTheDefault<DlpSummary>(host, "api/Dlp/summary?days=28", "api/Dlp/summary?days=90");
                    await IsRoundedOutsideTheDefault<DlpGovernanceSummary>(host, "api/Dlp/governance?days=28", "api/Dlp/governance?days=90");
                }
            }
        }

        [TestMethod]
        public async Task TheAgentProfile_IsRounded_InEveryPeriodButTheDefault()
        {
            using (var cache = new SameForEveryKey(_ => RoundedReports.Filled<AgentProfileSummary>()))
            {
                var summaries = new SharedComputation<AgentProfileSummary>(cache, string.Empty, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
                using (var host = Host<AgentProfileAPIController>(() => new AgentProfileAPIController(new NoDatabase(), null, summaries)))
                {
                    const string agent = "api/AgentProfile/summary?agentKey=contoso-agent";
                    await IsRoundedOutsideTheDefault<AgentProfileSummary>(host, agent + "&days=28", agent + "&days=90");
                    await IsRoundedOutsideTheDefault<AgentProfileSummary>(host, agent, agent + "&days=7");
                }
            }
        }

        [TestMethod]
        public async Task TheTeamsExplorer_IsRounded_InEveryPeriodButTheDefault_OnThePageAndInItsFiles()
        {
            using (var cache = new MemoryCache("period-rounding-teams"))
            using (var host = Host<TeamsExplorerAPIController>(() => new TeamsExplorerAPIController(new TeamsStore(),
                () => new TeamsExplorerSources { UsageReports = true, Calls = true, TeamsAnalytics = true, Cognitive = true }, null, null, cache)))
            {
                string Section(string name, int days) => $"api/TeamsExplorer/{name}?days={days}";
                await IsRoundedOutsideTheDefault<TeamsOverview>(host, Section("overview", 28), Section("overview", 90));
                await IsRoundedOutsideTheDefault<TeamsAdoption>(host, Section("adoption", 28), Section("adoption", 90));
                await IsRoundedOutsideTheDefault<TeamsMeetings>(host, Section("meetings", 28), Section("meetings", 90));
                await IsRoundedOutsideTheDefault<TeamsCollaboration>(host, Section("collaboration", 28), Section("collaboration", 90));
                await IsRoundedOutsideTheDefault<TeamsConversations>(host, Section("conversations", 28), Section("conversations", 90));
                await IsRoundedOutsideTheDefault<TeamsPeople>(host, Section("people", 28), Section("people", 90));

                // The files say what the page says. How many members and channels a team has is not of the period, so it stays.
                foreach (var (file, figures, roundedFigures) in new[]
                {
                    ("teams", "Contoso,No,47,47,47,47,47,47,47,0.47", "Contoso,No,47,47,47,47,50,50,50,0.45"),
                    ("channels", "Contoso,Contoso,47,47,47,47,47,0.47", "Contoso,Contoso,47,50,50,45,50,0.45"),
                    ("adoption", "Contoso,47,47,47.3,47.3,47.3", "Contoso,47,45,96,50,50"),
                })
                {
                    host.Principal = PortalTestHost.SignedIn();
                    var usual = await File(host, $"api/TeamsExplorer/export/{file}?days=28");
                    var rounded = await File(host, $"api/TeamsExplorer/export/{file}?days=90");
                    host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                    var full = await File(host, $"api/TeamsExplorer/export/{file}?days=90");

                    StringAssert.Contains(rounded.Name, "-rounded", "A file outlives the page, so its name says it.");
                    Assert.IsFalse(usual.Name.Contains("-rounded") || full.Name.Contains("-rounded"));
                    StringAssert.Contains(usual.Text, figures);
                    StringAssert.Contains(full.Text, figures);
                    StringAssert.Contains(rounded.Text, roundedFigures);
                }
            }
        }

        [TestMethod]
        public async Task CopilotAdoption_IsRounded_InEveryPeriodButTheDefault_OnThePageAndInTheWorkbook()
        {
            var runner = new AdoptionRun();
            var coordinator = new AdoptionCoordinator(runner, runner, (_, __) => NullAnalysisTelemetry.Instance, TimeSpan.FromMinutes(10));
            var leadership = new LeadershipComparisonProvider(() => new LeadershipCohortStore(new InMemoryKeyValueStore(), isDurable: true));
            using (var host = Host<CopilotAdoptionAPIController>(() => new CopilotAdoptionAPIController(coordinator) { LeadershipComparisons = leadership }))
            {
                const string summary = "api/CopilotAdoption/summary?windowDays=";
                await IsRoundedOutsideTheDefault<CopilotAdoptionSummary>(host, summary + 28, summary + 90);

                host.Principal = PortalTestHost.SignedIn();
                var usual = await Workbook(host, "api/CopilotAdoption/export/workbook?windowDays=28");
                var file = await Workbook(host, "api/CopilotAdoption/export/workbook?windowDays=90");
                StringAssert.Contains(file.Name, "-rounded");
                Assert.IsFalse(usual.Name.Contains("-rounded"));
                Assert.IsTrue(file.Texts.Contains(PeriodRounding.WorkbookNote), "The workbook has room to say it.");
                Assert.IsFalse(usual.Texts.Contains(PeriodRounding.WorkbookNote));
            }
        }

        /// <summary>
        /// Asks for the default period and another, with and without See PII: the default one is exact, and the other is the
        /// same report with every figure rounded, for the reader without See PII only.
        /// </summary>
        private static async Task IsRoundedOutsideTheDefault<T>(PortalTestHost host, string defaultPeriod, string otherPeriod) where T : class, IPeriodRounded
        {
            async Task<T> Read(string url)
            {
                using (var response = await host.Client.GetAsync(url))
                {
                    var json = await response.Content.ReadAsStringAsync();
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, url + ": " + json);
                    return JsonConvert.DeserializeObject<T>(json);
                }
            }

            host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
            var full = await Read(otherPeriod);
            Assert.IsFalse(full.Rounded, "A reader with See PII is given every period as it is.");

            host.Principal = PortalTestHost.SignedIn();
            var exact = await Read(defaultPeriod);
            Assert.IsFalse(exact.Rounded, defaultPeriod + " is the default period.");
            var rounded = await Read(otherPeriod);
            Assert.IsTrue(rounded.Rounded, otherPeriod + " overlaps the default period.");

            // The same report for both, so its length is all that may differ besides the rounding.
            foreach (var length in new[] { "WindowDays", "Months" }.Select(name => typeof(T).GetProperty(name)).Where(p => p?.CanWrite == true))
                length.SetValue(exact, length.GetValue(rounded));
            Assert.IsTrue(RoundedReports.AssertRounded(exact, rounded) > 0, otherPeriod + " has figures to round.");
        }

        private static PortalTestHost Host<T>(Func<T> create) where T : IHttpController =>
            new PortalTestHost(new[] { typeof(T) }, PortalTestHost.SignedIn(), PortalAccessPolicy.Enforcing, _ => create());

        private static async Task<(string Name, string Text)> File(PortalTestHost host, string url)
        {
            var (name, bytes) = await Download(host, url);
            return (name, Encoding.UTF8.GetString(bytes));
        }

        private static async Task<(string Name, List<string> Texts)> Workbook(PortalTestHost host, string url)
        {
            var (name, bytes) = await Download(host, url);
            return (name, CopilotInvestmentWorkbookLanguageTests.Texts(CopilotInvestmentWorkbookLanguageTests.Sheets(bytes)));
        }

        private static async Task<(string Name, byte[] Bytes)> Download(PortalTestHost host, string url)
        {
            using (var response = await host.Client.GetAsync(url))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, url + ": " + await response.Content.ReadAsStringAsync());
                return (response.Content.Headers.ContentDisposition.FileName, await response.Content.ReadAsByteArrayAsync());
            }
        }

        /// <summary>A cache that has an answer for every key, so that no controller asks a database.</summary>
        private sealed class SameForEveryKey : MemoryCache
        {
            private readonly Func<string, object> _answer;

            internal SameForEveryKey(Func<string, object> answer) : base("period-rounding") { _answer = answer; }

            public override object Get(string key, string regionName = null) => _answer(key);
        }

        private sealed class NoDatabase : IAnalyticsDbContextFactory
        {
            public AnalyticsEntitiesContext Create() => throw new AssertFailedException("No database is read.");
        }

        private sealed class TeamsStore : ITeamsExplorerStore
        {
            public Task<Tuple<int, int>> GetTeamCountsAsync() => Task.FromResult(Tuple.Create(47, 47));

            public Task<TeamsOverview> GetOverviewAsync(TeamsExplorerQuery query, TeamsExplorerSources sources) => Report<TeamsOverview>();

            public Task<TeamsAdoption> GetAdoptionAsync(TeamsExplorerQuery query) => Report<TeamsAdoption>();

            public Task<TeamsMeetings> GetMeetingsAsync(TeamsExplorerQuery query) => Report<TeamsMeetings>();

            public Task<TeamsCollaboration> GetCollaborationAsync(TeamsExplorerQuery query) => Report<TeamsCollaboration>();

            public Task<TeamsConversations> GetConversationsAsync(TeamsExplorerQuery query, bool cognitiveAvailable) => Report<TeamsConversations>();

            public Task<TeamsPeople> GetPeopleAsync(TeamsExplorerQuery query) => Report<TeamsPeople>();

            private static Task<T> Report<T>() where T : TeamsExplorerSection
            {
                var report = RoundedReports.Filled<T>();
                report.Queries.Clear();
                return Task.FromResult(report);
            }
        }

        /// <summary>One synthetic tenant, whatever the period.</summary>
        private sealed class AdoptionRun : AdoptionRunner, AdoptionCache
        {
            private readonly Dictionary<string, CopilotAdoptionAnalysis> _entries = new Dictionary<string, CopilotAdoptionAnalysis>();

            public Task<CopilotAdoptionAnalysis> RunAsync(int windowDays, DateTime? fromUtc, DateTime? toUtc, DateTime? toExclusiveUtc, bool usesExplicitDates,
                List<int> seatLicenceTypeIds, CopilotAdoptionEffectiveScoreSettings scoreSettings, ICopilotAdoptionRunTelemetry telemetry,
                CopilotAdoptionAnalysis previous = null)
            {
                var analysis = CopilotAdoptionWorkbookTests.SyntheticAnalysis();
                analysis.Summary.WindowDays = windowDays;
                return Task.FromResult(analysis);
            }

            public bool TryGet(string key, out CopilotAdoptionAnalysis analysis)
            {
                lock (_entries) return _entries.TryGetValue(key, out analysis);
            }

            public void Set(string key, CopilotAdoptionAnalysis analysis, TimeSpan ttl)
            {
                lock (_entries) _entries[key] = analysis;
            }
        }
    }
}
