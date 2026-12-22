extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.CopilotInvestment;
using Common.Entities.SpoWebActivity;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Formatting;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    /// <summary>
    /// The privacy floor on the SharePoint web activity page (#844): a reader without the portal's See PII permission is
    /// never sent search terms, or a site, page, step, flow, clicked element, place, platform or technology row of fewer
    /// than five people - on screen or in a file - nor the smallest row still shown beside a row left out; a See PII reader
    /// is sent the cached section exactly as it was built.
    /// </summary>
    [TestClass]
    public class WebActivityPrivacyFloorTests
    {
        private const int Minimum = 5;

        [TestMethod]
        public async Task Search_WithoutSeePii_WithholdsEveryTermAndTheSitesSearched_AndSeePiiStillReadsThem()
        {
            var store = new FakeWebActivityStore();
            var query = WebActivityQuery.Create(28, DateTime.UtcNow, 41);
            await WithHost(store, new[] { query.CacheKey("search") }, async host =>
            {
                var trimmed = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/search?days=28&top=41"));
                Assert.AreEqual(0, ((JArray)trimmed["topTerms"]).Count, "A search term is text a person typed.");
                Assert.AreEqual(0, ((JArray)trimmed["deadEndTerms"]).Count);
                Assert.IsTrue((bool)trimmed["termsWithheld"]);
                Assert.AreEqual(0, ((JArray)trimmed["bySite"]).Count, "Nothing counts the people who searched on a site.");
                Assert.IsTrue((bool)trimmed["sitesWithheld"]);
                Assert.AreEqual(Minimum, (int)trimmed["minimumGroupSize"]);
                Assert.IsFalse(trimmed.ToString().Contains("Alex Contoso"), "Not one typed term reaches the reader.");
                Assert.IsFalse(trimmed.ToString().Contains("parental leave"));
                Assert.AreEqual(17, (long)trimmed["kpis"]["searches"], "The scope's own totals are still there.");
                Assert.AreEqual(10, (int)trimmed["kpis"]["searchers"]);
                Assert.AreEqual(2, ((JArray)trimmed["trend"]).Count);

                // The next reader holds the permission and is served the complete section.
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/search?days=28&top=41"));
                CollectionAssert.AreEqual(
                    new[] { "payroll form", "Alex Contoso" },
                    full["topTerms"].Select(t => (string)t["term"]).ToArray());
                Assert.AreEqual("parental leave", (string)full["deadEndTerms"][0]["term"]);
                Assert.AreEqual(1, ((JArray)full["bySite"]).Count);
                Assert.IsFalse((bool)full["termsWithheld"]);
                Assert.AreEqual(JTokenType.Null, full["minimumGroupSize"].Type);
                Assert.AreEqual(2, store.SearchCalls, "A See PII reader is served the section built for them, never the entry this reader is floored from.");
            });
        }

        [TestMethod]
        public async Task Geography_WithoutSeePii_LeavesOutPlacesOfFewerThanFiveVisitors_AndWhatIsLeftOutIsNeverOneSmallPlace()
        {
            var store = new FakeWebActivityStore();
            var query = WebActivityQuery.Create(28, DateTime.UtcNow, 42);
            await WithHost(store, new[] { query.CacheKey("geography") }, async host =>
            {
                // A See PII reader first: the cache must not keep anything trimmed for the reader after them.
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/geography?days=28&top=42"));
                Assert.AreEqual(3, ((JArray)full["countries"]).Count);
                Assert.AreEqual(4, ((JArray)full["cities"]).Count);
                Assert.AreEqual(0, (int)full["withheldCities"]);
                Assert.AreEqual(JTokenType.Null, full["minimumGroupSize"].Type);

                host.Principal = PortalTestHost.SignedIn();
                var trimmed = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/geography?days=28&top=42"));
                Assert.AreEqual(2, store.GeographyCalls, "This reader is cut from the section built for every row, cached apart.");
                await host.Client.GetStringAsync("api/WebActivity/geography?days=28&top=15");
                Assert.AreEqual(2, store.GeographyCalls, "Whatever rows a reader without See PII asks for, it is the same section.");
                Assert.AreEqual(Minimum, (int)trimmed["minimumGroupSize"]);

                // Portugal had one visitor. Spain, the smallest country shown, goes with it, so the country page views less
                // the countries shown are Spain and Portugal together - never Portugal's own figure.
                CollectionAssert.AreEqual(new[] { "United Kingdom" }, trimmed["countries"].Select(c => (string)c["name"]).ToArray());
                Assert.AreEqual(2, (int)trimmed["withheldCountries"]);
                var remainder = (long)trimmed["kpis"]["countryPageViews"] - trimmed["countries"].Sum(c => (long)c["pageViews"]);
                Assert.AreEqual(9 + 120, remainder);
                CollectionAssert.AreEqual(new[] { "London" }, trimmed["cities"].Select(c => (string)c["name"]).ToArray());
                Assert.AreEqual(3, (int)trimmed["withheldCities"], "Lisbon and Θεσσαλονίκη, and Madrid beside them.");
                CollectionAssert.AreEqual(new[] { "England" }, trimmed["provinces"].Select(c => (string)c["name"]).ToArray());
                Assert.AreEqual(2, (int)trimmed["withheldProvinces"]);
                foreach (var place in new[] { "Lisbon", "Θεσσαλονίκη", "Madrid", "Portugal", "Spain", "Attica" })
                    Assert.IsFalse(trimmed.ToString().Contains(place), place + " is a place too few people visited from.");

                // The countries over time draw no series of their own for a country the list leaves out.
                CollectionAssert.AreEquivalent(
                    new[] { "United Kingdom", "(other countries)", "(unknown country)" },
                    trimmed["countryOverTime"].Select(p => (string)p["name"]).Distinct().ToArray());
                Assert.AreEqual(
                    60 + 5,
                    trimmed["countryOverTime"].Where(p => (string)p["name"] == "(other countries)").Sum(p => (long)p["count"]),
                    "Spain's and Portugal's weeks are folded together, with the week's total unchanged.");
                Assert.AreEqual(
                    store.Geography.CountryOverTime.Sum(p => p.Count),
                    trimmed["countryOverTime"].Sum(p => (long)p["count"]));
                Assert.AreEqual(529, (long)trimmed["kpis"]["countryPageViews"], "The scope's own totals are still there.");
            });
        }

        [TestMethod]
        public async Task Technology_WithoutSeePii_LeavesOutDetailRowsAndPlatformsOfFewerThanFiveVisitors()
        {
            var store = new FakeWebActivityStore();
            var query = WebActivityQuery.Create(28, DateTime.UtcNow, 43);
            await WithHost(store, new[] { query.CacheKey("technology"), query.CacheKey("geography") }, async host =>
            {
                var trimmed = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/technology?days=28&top=43"));
                Assert.AreEqual(Minimum, (int)trimmed["minimumGroupSize"]);
                CollectionAssert.AreEqual(
                    new[] { "Edge/London", "Chrome/London" },
                    trimmed["detail"].Select(r => (string)r["browser"] + "/" + (string)r["city"]).ToArray(),
                    "Firefox in Lisbon was one person, Madrid is a city Geography does not show, and Safari in London, the smallest "
                    + "row shown, goes with them.");
                Assert.AreEqual(3, (int)trimmed["withheldDetailRows"]);
                CollectionAssert.AreEqual(new[] { "Edge" }, trimmed["browsers"].Select(r => (string)r["name"]).ToArray());
                Assert.AreEqual(2, (int)trimmed["withheldBrowsers"]);
                CollectionAssert.AreEquivalent(
                    new[] { "Desktop", "(other devices)" },
                    trimmed["deviceOverTime"].Select(p => (string)p["name"]).Distinct().ToArray());
                Assert.AreEqual(1000, (long)trimmed["kpis"]["pageViews"]);

                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/technology?days=28&top=43"));
                Assert.AreEqual(5, ((JArray)full["detail"]).Count);
                Assert.AreEqual("Lisbon", (string)full["detail"][4]["city"]);
                Assert.AreEqual(3, ((JArray)full["browsers"]).Count);
                Assert.AreEqual(2, store.TechnologyCalls, "A See PII reader is served the section as asked for, never this reader's every-row entry.");
            });
        }

        /// <summary>
        /// The #876 cross-tab residual: Geography leaves Madrid out as the smallest city it still shows (8 visitors), so the
        /// cities' page views less the cities shown are Madrid and the small cities together. Chrome in Madrid (8 visitors) is
        /// big enough on its own, and its page views would take Madrid back out of that remainder, leaving the small cities'.
        /// </summary>
        [TestMethod]
        public async Task Technology_WithoutSeePii_NamesOnlyCitiesGeographyShows_OnScreenAndInTheExport()
        {
            var store = new FakeWebActivityStore();
            var query = WebActivityQuery.Create(28, DateTime.UtcNow, 49);
            var export = WebActivityQuery.Create(28, DateTime.UtcNow, 50);
            var keys = new[] { query.CacheKey("technology"), query.CacheKey("geography"), export.CacheKey("geography") }
                .Concat(new[] { "export::technology", "export::technology::without-see-pii" }.Select(export.CacheKey));
            await WithHost(store, keys, async host =>
            {
                var geography = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/geography?days=28&top=49"));
                CollectionAssert.AreEqual(new[] { "London" }, geography["cities"].Select(c => (string)c["name"]).ToArray());

                var trimmed = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/technology?days=28&top=49"));
                Assert.IsFalse(trimmed["detail"].Any(r => (string)r["city"] == "Madrid"), "Geography left Madrid out.");
                Assert.AreEqual(1, store.GeographyCalls, "Technology is floored against Geography's own cached section.");

                var file = await host.Client.GetStringAsync("api/WebActivity/export/technology?days=28&top=50");
                Assert.IsFalse(file.Contains("Madrid"), "The file is floored the same way.");
                StringAssert.Contains(file, "London");

                // A See PII reader still sees every city, Madrid included.
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                StringAssert.Contains(await host.Client.GetStringAsync("api/WebActivity/export/technology?days=28&top=50"), "Madrid");
                var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/technology?days=28&top=49"));
                Assert.IsTrue(full["detail"].Any(r => (string)r["city"] == "Madrid"));
            });
        }

        [TestMethod]
        public void SiteOverTime_WithoutSeePii_IsFoldedBySite_NotByATitleTwoSitesShare()
        {
            var week = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
            var visits = new WebActivityVisits
            {
                BySite = new List<WebActivityNamedCount>
                {
                    new WebActivityNamedCount { Name = "Contoso Intranet", Count = 250, People = 50, Key = 1 },
                    new WebActivityNamedCount { Name = "Contoso Team Site", Count = 40, People = 9, Key = 2 },
                    new WebActivityNamedCount { Name = "Contoso HR", Count = 30, People = 7, Key = 3 },
                    new WebActivityNamedCount { Name = "Contoso Legal", Count = 5, People = 3, Key = 5 },
                },

                // Ranked by page views, the chart's busiest sites are not the list's: another site called Contoso Team Site,
                // of two visitors, made the chart, and the list's Contoso Team Site did not.
                SiteOverTime = new List<WebActivityStackPoint>
                {
                    new WebActivityStackPoint { WeekStart = week, Name = "Contoso Intranet", Count = 400, Key = 1 },
                    new WebActivityStackPoint { WeekStart = week, Name = "Contoso Team Site", Count = 60, Key = 4 },
                    new WebActivityStackPoint { WeekStart = week, Name = "Contoso HR", Count = 30, Key = 3 },
                    new WebActivityStackPoint { WeekStart = week, Name = "(other sites)", Count = 10 },
                    new WebActivityStackPoint { WeekStart = week, Name = "(unknown site)", Count = 2 },
                },
            };

            visits.People = new WebActivityPeopleCounts().Set(WebActivityPeopleCounts.Week, WebActivityPeopleCounts.WeekKey(week), 60);

            var trimmed = visits.WithoutSmallGroups(Minimum);

            CollectionAssert.AreEqual(new[] { "Contoso Intranet", "Contoso Team Site" }, trimmed.BySite.Select(s => s.Name).ToArray());
            CollectionAssert.AreEquivalent(
                new[] { "Contoso Intranet", "(other sites)", "(unknown site)" },
                trimmed.SiteOverTime.Select(p => p.Name).ToArray(),
                "The Contoso Team Site on the chart is not the one the list shows.");
            Assert.AreEqual(60 + 30 + 10, trimmed.SiteOverTime.Single(p => p.Name == "(other sites)").Count);
            Assert.AreEqual(visits.SiteOverTime.Sum(p => p.Count), trimmed.SiteOverTime.Sum(p => p.Count), "Each week's total is unchanged.");
            Assert.AreEqual(5, visits.SiteOverTime.Count, "The cached series are never edited.");
        }

        [TestMethod]
        public async Task PagesVisitsAndOverview_WithoutSeePii_LeaveOutPagesAndSitesOfFewerThanFivePeople_WithTheSmallestShown()
        {
            var store = new FakeWebActivityStore();
            var query = WebActivityQuery.Create(28, DateTime.UtcNow, 44);
            var keys = new[] { "pages", "visits" }.Select(query.CacheKey)
                .Concat(new[] { WebActivityQuery.Create(28, DateTime.UtcNow).CacheKey("overview") })
                .ToArray();
            await WithHost(store, keys, async host =>
            {
                var pages = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28&top=44"));
                Assert.AreEqual(Minimum, (int)pages["minimumGroupSize"]);

                // Grievances had two visitors; HR policies, the smallest page still shown, goes with it, so the page views
                // less the pages shown are never one small page's.
                CollectionAssert.AreEqual(new[] { "Home", "News" }, Titles(pages["topPages"]));
                Assert.AreEqual(2, (int)pages["withheldTopPages"]);
                CollectionAssert.AreEqual(new[] { "Expenses" }, Titles(pages["slowestPages"]), "Archive had three people, and Forms goes with it.");
                Assert.AreEqual(2, (int)pages["withheldSlowestPages"]);
                Assert.AreEqual(0, ((JArray)pages["quietPages"]).Count, "A quiet page is viewed three times or fewer: never five people.");
                Assert.AreEqual(2, (int)pages["withheldQuietPages"]);
                CollectionAssert.AreEqual(new[] { "Contoso Intranet" }, pages["bySite"].Select(s => (string)s["name"]).ToArray());
                Assert.AreEqual(2, (int)pages["withheldSites"], "Contoso Legal's three visitors, and Contoso HR beside them.");
                foreach (var hidden in new[] { "Grievances", "HR policies", "Archive", "Forms", "Quiet" })
                    Assert.IsFalse(pages.ToString().Contains(PageUrl(hidden)), hidden);
                Assert.AreEqual(1000, (long)pages["kpis"]["pageViews"], "The scope's own totals are still there.");
                Assert.IsNull(pages["topPages"][0]["people"], "The people count only decides; it is never sent.");

                // No page on this tab carries a figure counted in visits: its unique page views are the Visits tab's visits by
                // page, and its entries, exits and bounces the Journeys tab's, each floored on its own tab.
                Assert.IsTrue((bool)pages["visitFiguresWithheld"]);
                foreach (var row in pages["topPages"].Concat(pages["slowestPages"]))
                {
                    foreach (var figure in new[] { "uniquePageViews", "entries", "exits", "bounces", "bouncePct" })
                        Assert.IsNull(row[figure], (string)row["title"] + " carries no " + figure + ".");
                }

                var visits = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/visits?days=28&top=44"));
                CollectionAssert.AreEqual(new[] { "Home" }, visits["byPage"].Select(p => (string)p["name"]).ToArray());
                Assert.AreEqual(2, (int)visits["withheldPages"], "Grievances, and News beside it.");
                CollectionAssert.AreEqual(new[] { "Contoso Intranet" }, visits["bySite"].Select(s => (string)s["name"]).ToArray());
                Assert.AreEqual(2, (int)visits["withheldSites"]);
                CollectionAssert.AreEqual(new[] { "Desktop" }, visits["byDevice"].Select(s => (string)s["name"]).ToArray());
                Assert.AreEqual(2, (int)visits["withheldDevices"]);
                CollectionAssert.AreEquivalent(
                    new[] { "Contoso Intranet", "(other sites)" },
                    visits["siteOverTime"].Select(p => (string)p["name"]).Distinct().ToArray());
                Assert.IsNull(visits["bySite"][0]["people"], "The people count only decides; it is never sent.");

                var overview = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/overview?days=28"));
                CollectionAssert.AreEqual(new[] { "Contoso Intranet" }, overview["topSites"].Select(s => (string)s["name"]).ToArray());
                Assert.AreEqual(2, (int)overview["withheldSites"]);
                Assert.AreEqual(1000, (long)overview["kpis"]["pageViews"]);

                // The engagement mix: three occasional visitors, and the rare ones, the smallest segment shown, go with them -
                // the visitors less the segments shown are both segments together. An empty segment is not listed either, so
                // the segments listed never say which ones were left out.
                CollectionAssert.AreEqual(new[] { "Daily", "Regular" }, overview["visitorSegments"].Select(b => (string)b["key"]).ToArray());
                Assert.AreEqual(2, (int)overview["withheldSegments"]);
                Assert.AreEqual(3 + 8, (long)overview["kpis"]["visitors"] - overview["visitorSegments"].Sum(b => (long)b["count"]));

                // The next reader holds See PII and is served the complete sections built for the rows they asked for.
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var fullPages = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28&top=44"));
                CollectionAssert.AreEqual(new[] { "Home", "News", "HR policies", "Grievances" }, Titles(fullPages["topPages"]));
                Assert.AreEqual(500, (long)fullPages["topPages"][0]["entries"]);
                Assert.IsNotNull(fullPages["topPages"][0]["uniquePageViews"]);
                Assert.IsNull(fullPages["visitFiguresWithheld"], "Sent only to a reader whose figures are left out.");
                Assert.AreEqual(2, ((JArray)fullPages["quietPages"]).Count);
                Assert.AreEqual(0, (int)fullPages["withheldTopPages"]);
                Assert.AreEqual(3, ((JArray)fullPages["bySite"]).Count);
                var fullVisits = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/visits?days=28&top=44"));
                Assert.AreEqual(3, ((JArray)fullVisits["byPage"]).Count);
                var fullOverview = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/overview?days=28"));
                Assert.AreEqual(3, ((JArray)fullOverview["topSites"]).Count);
                Assert.AreEqual(5, ((JArray)fullOverview["visitorSegments"]).Count);
                Assert.AreEqual(0, (int)fullOverview["withheldSegments"]);
                Assert.AreEqual(2, store.PagesCalls, "Each kind of reader has its own cache entry.");
                Assert.AreEqual(2, store.VisitsCalls);
                Assert.AreEqual(2, store.OverviewCalls);
            });
        }

        [TestMethod]
        public async Task Journeys_WithoutSeePii_LeaveOutSmallRows_WithTheSmallestShown_AndASmallStepWithTheSmallestStepOutOfItsPage()
        {
            var store = new FakeWebActivityStore();
            var query = WebActivityQuery.Create(28, DateTime.UtcNow, 46);
            await WithHost(store, new[] { query.CacheKey("journeys") }, async host =>
            {
                var journeys = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/journeys?days=28&top=46"));
                Assert.AreEqual(Minimum, (int)journeys["minimumGroupSize"]);
                CollectionAssert.AreEqual(new[] { "Home" }, Titles(journeys["entryPages"]), "Grievances, and News beside it.");
                Assert.AreEqual(2, (int)journeys["withheldEntryPages"]);
                CollectionAssert.AreEqual(new[] { "Home" }, Titles(journeys["exitPages"]), "Grievances, and HR policies beside it.");
                Assert.AreEqual(2, (int)journeys["withheldExitPages"]);
                Assert.AreEqual(0, ((JArray)journeys["bouncePages"]).Count, "With one page big enough, it would be the bounces less the small one.");
                Assert.AreEqual(2, (int)journeys["withheldBouncePages"]);

                // A step's share gives away the steps out of its page. The one-person step out of Home goes with the smallest
                // step out of Home (seven people) - not with News to HR policies (six), the smallest step overall, which
                // would leave Home's steps less the steps shown as that one person's.
                CollectionAssert.AreEqual(
                    new[] { "Home>News", "News>Home", "News>HR policies" },
                    journeys["transitions"].Select(s => (string)s["fromTitle"] + ">" + (string)s["toTitle"]).ToArray());
                Assert.AreEqual(2, (int)journeys["withheldTransitions"]);

                // Home to Grievances was two people, and News to News, the smallest flow shown, goes with it. Home to News
                // ends on News, a page the entry pages leave out: a page's flows add up to its entries and exits.
                CollectionAssert.AreEqual(
                    new[] { "Home>Home" },
                    journeys["flows"].Select(f => (string)f["startTitle"] + ">" + (string)f["endTitle"]).ToArray());
                Assert.AreEqual(3, (int)journeys["withheldFlows"]);
                Assert.AreEqual(40, (double)journeys["flowsCoveragePct"], 1e-9, "The coverage is of the flows shown.");

                CollectionAssert.AreEqual(new[] { "Book a desk" }, journeys["clickedElements"].Select(c => (string)c["name"]).ToArray());
                Assert.AreEqual(2, (int)journeys["withheldClickedElements"], "Report a colleague, and Search beside it.");
                Assert.IsFalse(journeys.ToString().Contains("Report a colleague"));
                Assert.IsFalse(journeys.ToString().Contains("Grievances"));
                Assert.AreEqual(300, (long)journeys["kpis"]["visits"], "The scope's own totals are still there.");
                Assert.AreEqual(2, ((JArray)journeys["depth"]).Count);

                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/journeys?days=28&top=46"));
                Assert.AreEqual(5, ((JArray)full["transitions"]).Count);
                Assert.AreEqual(4, ((JArray)full["flows"]).Count);
                Assert.AreEqual(71.33, (double)full["flowsCoveragePct"], 1e-9);
                Assert.AreEqual(3, ((JArray)full["clickedElements"]).Count);
                Assert.AreEqual(2, store.JourneysCalls, "A See PII reader is served the section as asked for, never this reader's every-row entry.");
            });
        }

        [TestMethod]
        public async Task SeePii_IsSentEveryPageAndPathListAsBuilt_AndNeverAPeopleCount()
        {
            var store = new FakeWebActivityStore();
            var query = WebActivityQuery.Create(28, DateTime.UtcNow, 47);
            var keys = new[] { "pages", "journeys", "visits" }.Select(query.CacheKey).ToArray();
            await WithHost(store, keys, async host =>
            {
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var settings = new JsonMediaTypeFormatter().SerializerSettings;
                foreach (var (tab, built) in new (string, object)[] { ("pages", store.Pages), ("journeys", store.Journeys), ("visits", store.Visits) })
                {
                    var sent = await host.Client.GetStringAsync("api/WebActivity/" + tab + "?days=28&top=47");
                    Assert.IsTrue(
                        JToken.DeepEquals(JObject.Parse(JsonConvert.SerializeObject(built, settings)), JObject.Parse(sent)),
                        tab + ": a See PII reader is sent the section exactly as it was built.");
                    Assert.IsFalse(sent.IndexOf("\"people\"", StringComparison.OrdinalIgnoreCase) >= 0, tab + " never carries a people count.");
                    Assert.IsTrue(sent.Contains("\"minimumGroupSize\":null"), tab);
                }

                // And the next reader, without See PII, is cut from the section built for every row - never sent the See PII
                // reader's entry.
                host.Principal = PortalTestHost.SignedIn();
                var trimmed = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/journeys?days=28&top=47"));
                Assert.AreEqual(3, ((JArray)trimmed["transitions"]).Count);
                Assert.AreEqual(2, store.JourneysCalls);
            });
        }

        [TestMethod]
        public async Task Export_WithoutSeePii_EveryFileCarriesItsScreensFlooredRows_AndOnlyTheSearchTermsAreRefused()
        {
            var store = new FakeWebActivityStore();
            var query = WebActivityQuery.Create(28, DateTime.UtcNow, 45);
            var keys = WebActivityExports.Sections
                .SelectMany(s => new[] { query.CacheKey("export::" + s), query.CacheKey("export::" + s + "::without-see-pii") })
                .Concat(new[] { query.CacheKey("geography") })
                .ToArray();
            await WithHost(store, keys, async host =>
            {
                var refused = await host.Client.GetAsync("api/WebActivity/export/search-terms?days=28&top=45");
                Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode, "A search term is text a person typed, however many searched.");
                Assert.AreEqual("portalPermissionRequired", (string)JObject.Parse(await refused.Content.ReadAsStringAsync())["code"]);
                Assert.AreEqual(0, store.SearchCalls, "A refused file runs no query.");
                Assert.IsTrue(WebActivityExports.WithheldWithoutSeePii("SEARCH-TERMS"));
                foreach (var section in WebActivityExports.Sections.Where(s => s != "search-terms"))
                    Assert.IsFalse(WebActivityExports.WithheldWithoutSeePii(section), section);

                // Each file is the screen's rows: the small ones left out, with the smallest row shown beside them.
                async Task<string[]> Lines(string section) =>
                    (await host.Client.GetStringAsync("api/WebActivity/export/" + section + "?days=28&top=45"))
                        .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();

                CollectionAssert.AreEqual(new[] { "Home", "News" }, (await Lines("pages")).Select(FirstField).ToArray());
                var pagesHeader = (await host.Client.GetStringAsync("api/WebActivity/export/pages?days=28&top=45")).Split('\n')[0];
                Assert.IsFalse(
                    pagesHeader.Contains("Unique page views") || pagesHeader.Contains("Visits entering here") || pagesHeader.Contains("Bounces"),
                    "No figure counted in visits: " + pagesHeader);
                foreach (var file in new[] { "slow-pages", "quiet-pages" })
                {
                    var header = (await host.Client.GetStringAsync("api/WebActivity/export/" + file + "?days=28&top=45")).Split('\n')[0];
                    Assert.IsFalse(header.Contains("Unique page views"), file + ": " + header);
                }
                CollectionAssert.AreEqual(new[] { "Expenses" }, (await Lines("slow-pages")).Select(FirstField).ToArray());
                Assert.AreEqual(0, (await Lines("quiet-pages")).Length, "Every quiet page is a page of fewer than five people.");
                CollectionAssert.AreEqual(new[] { "Home" }, (await Lines("entry-pages")).Select(FirstField).ToArray());
                CollectionAssert.AreEqual(new[] { "Home" }, (await Lines("exit-pages")).Select(FirstField).ToArray());
                var steps = await Lines("transitions");
                Assert.AreEqual(3, steps.Length);
                Assert.IsFalse(steps.Any(s => s.Contains("Grievances") || s.StartsWith("Home," + PageUrl("Home") + ",HR policies,", StringComparison.Ordinal)));
                var flows = await Lines("flows");
                Assert.AreEqual(1, flows.Length, "Home to Home: every other flow is small, the smallest shown, or touches a page the entry pages leave out.");
                Assert.IsFalse(flows.Any(f => f.Contains("Grievances") || f.Contains("News")));
                var technology = string.Join("\n", await Lines("technology"));
                StringAssert.Contains(technology, "London");
                Assert.IsFalse(technology.Contains("Lisbon"), "A row of one visitor is left out of the file as it is on the screen.");
                Assert.IsFalse(technology.Contains("Madrid"));

                // A See PII reader next: the floored files must not have been cached for them.
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                CollectionAssert.AreEqual(new[] { "Home", "News", "HR policies", "Grievances" }, (await Lines("pages")).Select(FirstField).ToArray());
                var fullHeader = (await host.Client.GetStringAsync("api/WebActivity/export/pages?days=28&top=45")).Split('\n')[0];
                StringAssert.Contains(fullHeader, "Unique page views");
                StringAssert.Contains(fullHeader, "Visits entering here");
                StringAssert.Contains((await host.Client.GetStringAsync("api/WebActivity/export/slow-pages?days=28&top=45")).Split('\n')[0], "Unique page views");
                Assert.AreEqual(2, (await Lines("quiet-pages")).Length);
                Assert.AreEqual(5, (await Lines("transitions")).Length);
                Assert.AreEqual(4, (await Lines("flows")).Length);
                StringAssert.Contains(string.Join("\n", await Lines("technology")), "Lisbon");
                StringAssert.Contains(await host.Client.GetStringAsync("api/WebActivity/export/search-terms?days=28&top=45"), "Alex Contoso");
            });
        }

        [TestMethod]
        public async Task Export_ASeePiiReadersFile_IsNeverServedToTheNextReaderWithoutSeePii()
        {
            var store = new FakeWebActivityStore();
            var query = WebActivityQuery.Create(28, DateTime.UtcNow, 48);
            var keys = WebActivityExports.Sections
                .SelectMany(s => new[] { query.CacheKey("export::" + s), query.CacheKey("export::" + s + "::without-see-pii") })
                .ToArray();
            await WithHost(store, keys, async host =>
            {
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                foreach (var section in new[] { "pages", "entry-pages", "transitions", "flows" })
                    StringAssert.Contains(await host.Client.GetStringAsync("api/WebActivity/export/" + section + "?days=28&top=48"), "Grievances", section);

                host.Principal = PortalTestHost.SignedIn();
                foreach (var section in new[] { "pages", "entry-pages", "transitions", "flows" })
                    Assert.IsFalse(
                        (await host.Client.GetStringAsync("api/WebActivity/export/" + section + "?days=28&top=48")).Contains("Grievances"),
                        section + ": the See PII reader's file is cached apart.");
            });
        }

        [TestMethod]
        public async Task Export_CachesExcelAndStandardFilesSeparately_WithoutSharingProtectedRows()
        {
            var store = new FakeWebActivityStore();
            store.Pages.TopPages[0].AverageSecondsOnPage = 1.25;
            const string path = "api/WebActivity/export/pages?days=28&top=49";
            const string spanishPath = path + "&excelLocale=es-ES";

            await WithHost(store, Enumerable.Empty<string>(), async host =>
            {
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var excel = await host.Client.GetStringAsync(spanishPath);
                StringAssert.StartsWith(excel, "Page title;URL;Site;");
                StringAssert.Contains(excel, ";1,25;");
                StringAssert.Contains(excel, "Grievances");
                StringAssert.Contains(excel, "Unique page views");

                var standard = await host.Client.GetStringAsync(path);
                StringAssert.StartsWith(standard, "Page title,URL,Site,");
                StringAssert.Contains(standard, ",1.25,");
                Assert.AreEqual(excel, await host.Client.GetStringAsync(spanishPath));
                Assert.AreEqual(2, store.PagesCalls, "A repeat download must use the corresponding cache entry.");

                host.Principal = PortalTestHost.SignedIn();
                var floored = await host.Client.GetStringAsync(spanishPath);
                StringAssert.StartsWith(floored, "Page title;URL;Site;");
                Assert.IsFalse(floored.Contains("Grievances"));
                Assert.IsFalse(floored.Contains("Unique page views"));

                using (var refused = await host.Client.GetAsync("api/WebActivity/export/search-terms?excelLocale=es-ES"))
                    Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
            });
        }

        private static string FirstField(string csvLine) => csvLine.Split(',')[0];

        /// <summary>
        /// #881's decision 2, the leak: floored over only the rows asked for, a 15-row answer with no small row in it showed
        /// a row that the 500-row answer leaves out as its smallest shown - and that row's figures, taken off the longer
        /// answer's remainder, left the small row's. Every list here holds 20 rows: rank 18 is two people, rank 10 is five,
        /// the fewest of the rest, and none of ranks 1 to 15 is small.
        /// </summary>
        [TestMethod]
        public async Task EveryFlooredList_WithoutSeePii_IsTheFirstRowsOfOneFlooredList_SoAShortAnswerNeverShowsARowALongerOneLeavesOut()
        {
            var store = TwentyRowStore();
            await WithHost(store, Enumerable.Empty<string>(), async host =>
            {
                var expected = Ranks.Where(r => r != 10 && r != 18).ToArray();
                foreach (var tab in TwentyRowLists.GroupBy(l => l.Tab))
                {
                    var path = "api/WebActivity/" + tab.Key + "?days=28";
                    var shortAnswer = JObject.Parse(await host.Client.GetStringAsync(path + (tab.Key == "overview" ? string.Empty : "&top=15")));
                    var longAnswer = tab.Key == "overview" ? null : JObject.Parse(await host.Client.GetStringAsync(path + "&top=500"));
                    Assert.AreEqual(15, (int)shortAnswer["window"]["top"], tab.Key + ": the window captions the rows asked for.");

                    foreach (var list in tab)
                    {
                        var label = tab.Key + "." + list.List;
                        var shortRows = Names(shortAnswer[list.List], list.NameField);
                        CollectionAssert.AreEqual(expected.Take(15).Select(r => list.Prefix + " " + r.ToString("00")).ToArray(), shortRows,
                            label + ": the first 15 rows of the one floored list - rank 10, the smallest the 20 rows leave out, is out of these 15 too.");
                        Assert.AreEqual(2, (int)shortAnswer[list.Withheld], label + ": the whole list's rows left out, ranks 10 and 18, however few are shown.");

                        if (longAnswer == null) continue;
                        var longRows = Names(longAnswer[list.List], list.NameField);
                        CollectionAssert.AreEqual(expected.Select(r => list.Prefix + " " + r.ToString("00")).ToArray(), longRows, label);
                        CollectionAssert.AreEqual(longRows.Take(shortRows.Length).ToArray(), shortRows, label + ": a shorter answer is a prefix of a longer one.");
                        Assert.AreEqual(2, (int)longAnswer[list.Withheld], label);

                        // Whatever the reader adds up from either answer, what is left is ranks 10 and 18 together: rank 10 is in
                        // neither answer, so it can never be taken off to leave rank 18's figure on its own.
                        var shown = longAnswer[list.List].Sum(r => (long)r[list.Figure]);
                        Assert.AreEqual(FigureAt(10) + FigureAt(18), Ranks.Sum(FigureAt) - shown, label);
                    }
                }

                // A file is cut the same way: its first 15 rows are the 500-row file's.
                async Task<string[]> Lines(int top) =>
                    (await host.Client.GetStringAsync("api/WebActivity/export/pages?days=28&top=" + top))
                        .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
                var file = await Lines(500);
                CollectionAssert.AreEqual(file.Take(15).ToArray(), await Lines(15));
                Assert.IsFalse(file.Any(l => l.StartsWith("Viewed page 10,", StringComparison.Ordinal)));

                // A See PII reader is sent the rows they asked for, as built, from their own entry.
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28&top=15"));
                CollectionAssert.AreEqual(Ranks.Take(15).Select(r => "Viewed page " + r.ToString("00")).ToArray(), Names(full["topPages"], "title"));
            });
        }

        /// <summary>
        /// The final review of #881: a count of the rows left out of only the first <c>top</c> rows changed, top by top,
        /// exactly at the rank of each row left out - and a list ranked by its figure then brackets that row's figure between
        /// its shown neighbours, exactly on a tie. Every list here holds 20 rows, ranks 10 and 18 left out: each count is the
        /// whole list's, the same at every top a reader can ask for, so none of them says where a row is left out.
        /// </summary>
        [TestMethod]
        public async Task EveryLeftOutCount_WithoutSeePii_IsTheWholeListsWhateverTopIsAskedFor_SoNoneSaysWhereARowIsLeftOut()
        {
            var store = TwentyRowStore();
            await WithHost(store, Enumerable.Empty<string>(), async host =>
            {
                IEnumerable<JProperty> Counts(JObject section) => section.Properties().Where(p => p.Name.StartsWith("withheld", StringComparison.Ordinal));

                // The Overview takes no top - its busiest sites are always the first 15 - so it comes last, beside the others.
                foreach (var tab in TwentyRowLists.GroupBy(l => l.Tab).OrderBy(t => t.Key == "overview"))
                {
                    var tops = tab.Key == "overview" ? new[] { (int?)null } : new int?[] { 1, 15, 499, 500 };
                    var answers = new List<JObject>();
                    foreach (var top in tops)
                        answers.Add(JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/" + tab.Key + "?days=28" + (top == null ? string.Empty : "&top=" + top))));

                    var countsByTop = answers.Select(a => string.Join(", ", Counts(a).Select(p => p.Name + "=" + p.Value))).ToList();
                    Assert.AreEqual(
                        1,
                        countsByTop.Distinct().Count(),
                        tab.Key + ": every count is the same at every top - " + string.Join(" | ", tops.Zip(countsByTop, (top, counts) => "top=" + top + ": " + counts)));
                    foreach (var list in tab)
                        Assert.AreEqual(2, (int)answers[0][list.Withheld], tab.Key + "." + list.List + ": ranks 10 and 18, wherever they rank.");
                }

                // A See PII reader's answer is as it was: built for the rows they ask for, nothing left out at any top.
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                foreach (var top in new[] { 1, 500 })
                {
                    var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/geography?days=28&top=" + top));
                    Assert.IsTrue(Counts(full).All(p => (int)p.Value == 0), "top=" + top);
                    Assert.AreEqual(Math.Min(top, Ranks.Length), ((JArray)full["cities"]).Count, "top=" + top);
                }
            });
        }

        /// <summary>
        /// The entry, exit and bounce pages share each page's entries, exits and bounces, and a page's flows add up to them.
        /// News is the entry pages' smallest page shown beside Grievances (two people): the bounce and exit pages have no
        /// small page of their own, so, floored apart, they would show News with its entries, bounces and exits - and those,
        /// taken off the entry pages' remainder, would leave Grievances'.
        /// </summary>
        [TestMethod]
        public async Task EntryExitAndBouncePages_WithoutSeePii_LeaveOutOneCombinedSetOfPages_SoNoPageIsShownWhereAnotherListHidesIt()
        {
            var store = new SectionStore
            {
                Journeys = q => new WebActivityJourneys
                {
                    Window = WebActivityWindow.From(q),
                    People = new WebActivityPeopleCounts().Set(WebActivityPeopleCounts.All, 0, 40),
                    Kpis = new WebActivityJourneyKpis { Visits = 400 },
                    EntryPages = new List<WebActivityPageRow> { Endpoint("Home", 300, 30), Endpoint("News", 40, 8), Endpoint("Grievances", 3, 2) },
                    BouncePages = new List<WebActivityPageRow> { Endpoint("HR policies", 50, 12), Endpoint("News", 40, 8), Endpoint("Forms", 30, 6) },
                    ExitPages = new List<WebActivityPageRow>
                    {
                        Endpoint("Home", 200, 25), Endpoint("HR policies", 60, 20), Endpoint("News", 45, 12), Endpoint("Forms", 20, 9),
                    },
                    Flows = new List<WebActivityFlowRow>
                    {
                        FlowRow("Home", "Home", 120, 30, 40), FlowRow("News", "HR policies", 20, 5, 7), FlowRow("Home", "Forms", 15, 3.75, 6),
                    },
                },
                Pages = q => new WebActivityPages
                {
                    Window = WebActivityWindow.From(q),
                    TopPages = new List<WebActivityPageRow> { Endpoint("Home", 900, 60), Endpoint("News", 300, 30) },
                },
            };
            await WithHost(store, Enumerable.Empty<string>(), async host =>
            {
                var journeys = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/journeys?days=28&top=15"));
                CollectionAssert.AreEqual(new[] { "Home" }, Titles(journeys["entryPages"]), "Grievances, and News beside it.");
                CollectionAssert.AreEqual(new[] { "HR policies", "Forms" }, Titles(journeys["bouncePages"]), "News, which the entry pages leave out.");
                CollectionAssert.AreEqual(new[] { "Home", "HR policies", "Forms" }, Titles(journeys["exitPages"]));
                CollectionAssert.AreEqual(
                    new[] { "Home>Home", "Home>Forms" },
                    journeys["flows"].Select(f => (string)f["startTitle"] + ">" + (string)f["endTitle"]).ToArray(),
                    "News's flows would add up to its entries.");
                Assert.AreEqual(1, (int)journeys["withheldBouncePages"]);
                Assert.AreEqual(1, (int)journeys["withheldExitPages"]);
                Assert.AreEqual(1, (int)journeys["withheldFlows"]);
                Assert.IsFalse(journeys.ToString().Contains("News"), "News is left out of every list that shares its figures.");

                // The most viewed pages still show News - it had thirty viewers - but no page there carries its entries.
                var pages = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28&top=15"));
                CollectionAssert.AreEqual(new[] { "Home", "News" }, Titles(pages["topPages"]));
                Assert.IsNull(pages["topPages"][1]["entries"]);
                Assert.IsNull(pages["topPages"][1]["bounces"]);
                Assert.IsTrue((bool)pages["visitFiguresWithheld"]);

                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/journeys?days=28&top=15"));
                CollectionAssert.Contains(Titles(full["bouncePages"]), "News");
                CollectionAssert.Contains(Titles(full["exitPages"]), "News");
                Assert.AreEqual(300, (long)JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28&top=15"))["topPages"][1]["entries"]);
            });
        }

        /// <summary>
        /// The most viewed, slowest and quiet pages share each page's page views and unique page views, so they too leave out
        /// one combined set of pages. Over 28 days News is the most viewed pages' smallest page shown beside Grievances (two
        /// people); the slowest pages have no small page of their own, so, floored apart, they would show News with its page
        /// views - and those, taken off the most viewed pages' remainder, would leave Grievances'. Over 7 days it is the other
        /// way round: Forms is the slowest pages' smallest shown beside Expenses (three people), and the most viewed pages,
        /// which have no small page, leave it out too.
        /// </summary>
        [TestMethod]
        public async Task MostViewedSlowestAndQuietPages_WithoutSeePii_LeaveOutOneCombinedSetOfPages_SoNoPageIsShownWhereAnotherListHidesIt()
        {
            WebActivityPageRow Viewed(string title, long views, int people) =>
                new WebActivityPageRow { Title = title, Url = PageUrl(title), PageViews = views, UniquePageViews = views / 2, People = people };

            var store = new SectionStore
            {
                Pages = q => q.Days == 7
                    ? new WebActivityPages
                    {
                        Window = WebActivityWindow.From(q),
                        TopPages = new List<WebActivityPageRow> { Viewed("Home", 900, 60), Viewed("HR policies", 250, 12), Viewed("Forms", 80, 6) },
                        SlowestPages = new List<WebActivityPageRow> { Viewed("Expenses", 20, 3), Viewed("Forms", 80, 6), Viewed("HR policies", 250, 12) },
                    }
                    : new WebActivityPages
                    {
                        Window = WebActivityWindow.From(q),
                        TopPages = new List<WebActivityPageRow>
                        {
                            Viewed("Home", 900, 60), Viewed("News", 300, 8), Viewed("HR policies", 250, 12), Viewed("Grievances", 4, 2),
                        },
                        SlowestPages = new List<WebActivityPageRow> { Viewed("News", 300, 8), Viewed("Forms", 80, 9), Viewed("HR policies", 250, 12) },
                        QuietPages = new List<WebActivityPageRow> { Viewed("Archive", 2, 1) },
                    },
            };
            await WithHost(store, Enumerable.Empty<string>(), async host =>
            {
                var month = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28&top=15"));
                CollectionAssert.AreEqual(new[] { "Home", "HR policies" }, Titles(month["topPages"]), "Grievances, and News beside it.");
                CollectionAssert.AreEqual(new[] { "Forms", "HR policies" }, Titles(month["slowestPages"]), "News, which the most viewed pages leave out.");
                Assert.AreEqual(2, (int)month["withheldTopPages"]);
                Assert.AreEqual(1, (int)month["withheldSlowestPages"]);
                Assert.AreEqual(1, (int)month["withheldQuietPages"]);
                Assert.IsFalse(
                    (await host.Client.GetStringAsync("api/WebActivity/export/slow-pages?days=28&top=15")).Contains("News"),
                    "The file carries the screen's rows.");

                var week = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=7&top=15"));
                CollectionAssert.AreEqual(new[] { "HR policies" }, Titles(week["slowestPages"]), "Expenses, and Forms beside it.");
                CollectionAssert.AreEqual(new[] { "Home", "HR policies" }, Titles(week["topPages"]), "Forms, which the slowest pages leave out.");
                Assert.AreEqual(1, (int)week["withheldTopPages"]);

                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28&top=15"));
                CollectionAssert.AreEqual(new[] { "Home", "News", "HR policies", "Grievances" }, Titles(full["topPages"]));
                CollectionAssert.AreEqual(new[] { "News", "Forms", "HR policies" }, Titles(full["slowestPages"]));
            });
        }

        /// <summary>
        /// A page's unique page views are its visits - the Visits tab's visits by page - and each tab floors its own list
        /// (#881's decision 2). News is the visits by page's smallest page shown beside Grievances (two people); the most
        /// viewed pages have no small page, so they show News, and with its unique page views they would give News's visits
        /// back - and the unique page views less the visits shown, Grievances'. A reader without See PII is sent no page's
        /// unique page views on the Pages tab, on screen or in a file.
        /// </summary>
        [TestMethod]
        public async Task UniquePageViews_WithoutSeePii_AreLeftOffThePagesTab_SoAPageTheVisitsTabLeavesOutCannotBeReadThere()
        {
            WebActivityPageRow Viewed(string title, long views, long visits, int people) =>
                new WebActivityPageRow { Title = title, Url = PageUrl(title), PageViews = views, UniquePageViews = visits, People = people };

            var store = new SectionStore
            {
                Visits = q => new WebActivityVisits
                {
                    Window = WebActivityWindow.From(q),
                    ByPage = new List<WebActivityNamedCount>
                    {
                        new WebActivityNamedCount { Name = "Home", Count = 300, People = 40 },
                        new WebActivityNamedCount { Name = "News", Count = 40, People = 8 },
                        new WebActivityNamedCount { Name = "Grievances", Count = 3, People = 2 },
                    },
                },
                Pages = q => new WebActivityPages
                {
                    Window = WebActivityWindow.From(q),
                    Kpis = new WebActivityPageKpis { PageViews = 1024, UniquePageViews = 343 },
                    People = new WebActivityPeopleCounts().Set(WebActivityPeopleCounts.All, 0, 40),
                    TopPages = new List<WebActivityPageRow> { Viewed("Home", 900, 300, 40), Viewed("News", 120, 40, 8) },
                    SlowestPages = new List<WebActivityPageRow> { Viewed("News", 120, 40, 8) },
                },
            };
            await WithHost(store, Enumerable.Empty<string>(), async host =>
            {
                var visits = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/visits?days=28&top=15"));
                CollectionAssert.AreEqual(new[] { "Home" }, visits["byPage"].Select(p => (string)p["name"]).ToArray(), "Grievances, and News beside it.");

                var pages = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28&top=15"));
                CollectionAssert.AreEqual(new[] { "Home", "News" }, Titles(pages["topPages"]), "News had eight viewers: shown, by its page views.");
                Assert.IsTrue((bool)pages["visitFiguresWithheld"]);
                foreach (var row in pages["topPages"].Concat(pages["slowestPages"]))
                    Assert.IsNull(row["uniquePageViews"], (string)row["title"] + " carries no unique page views.");
                Assert.AreEqual(
                    40 + 3,
                    (long)pages["kpis"]["uniquePageViews"] - visits["byPage"].Sum(p => (long)p["count"]),
                    "The unique page views less every page's visits shown are News's and Grievances' together.");
                foreach (var file in new[] { "pages", "slow-pages" })
                {
                    var csv = await host.Client.GetStringAsync("api/WebActivity/export/" + file + "?days=28&top=15");
                    Assert.IsFalse(csv.Split('\n')[0].Contains("Unique page views"), file);
                    StringAssert.Contains(csv, "News," + PageUrl("News") + ",,120,", file + ": News with its page views and no visits.");
                }

                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28&top=15"));
                Assert.AreEqual(40, (long)full["topPages"][1]["uniquePageViews"]);
                Assert.IsNull(full["visitFiguresWithheld"]);
                StringAssert.Contains(
                    (await host.Client.GetStringAsync("api/WebActivity/export/pages?days=28&top=15")).Split('\n')[0], "Unique page views");
            });
        }

        /// <summary>
        /// #881's decision 4, the cap: every list ranks 501 rows - one more than any reader is shown - and the 501st, past the
        /// cap, is two people's. None of the 500 a reader can be shown is small, and rank 7 has the fewest people among them
        /// (six). Without the cap rule nothing would be left out of those 500, and the total less them would be the 501st
        /// row's figures alone.
        /// </summary>
        [TestMethod]
        public async Task EveryFlooredList_WithoutSeePii_WithOneSmallRowPastTheCap_LeavesOutItsSmallestShownToo()
        {
            var ranks = Enumerable.Range(1, WebActivityQuery.FloorTop).ToArray();
            int People(int r) => r == WebActivityQuery.FloorTop ? 2 : r == 7 ? 6 : 20 + r % 7;
            long Figure(int r) => 10000 - 10 * r;
            var total = ranks.Sum(r => Figure(r));
            var store = RankedStore(ranks, People, Figure, r => Figure(r) * 100.0 / total);
            await WithHost(store, Enumerable.Empty<string>(), async host =>
            {
                var expected = ranks.Where(r => r != 7 && r != WebActivityQuery.FloorTop).ToArray();
                foreach (var tab in TwentyRowLists.GroupBy(l => l.Tab))
                {
                    var path = "api/WebActivity/" + tab.Key + "?days=28";
                    var shortAnswer = JObject.Parse(await host.Client.GetStringAsync(path + (tab.Key == "overview" ? string.Empty : "&top=15")));
                    var longAnswer = tab.Key == "overview" ? null : JObject.Parse(await host.Client.GetStringAsync(path + "&top=500"));
                    foreach (var list in tab)
                    {
                        var label = tab.Key + "." + list.List;
                        CollectionAssert.AreEqual(
                            expected.Take(15).Select(r => list.Prefix + " " + r.ToString("00")).ToArray(),
                            Names(shortAnswer[list.List], list.NameField),
                            label + ": rank 7 is left out with the row past the cap.");
                        Assert.AreEqual(1, (int)shortAnswer[list.Withheld], label);
                        if (longAnswer == null) continue;

                        CollectionAssert.AreEqual(
                            expected.Select(r => list.Prefix + " " + r.ToString("00")).ToArray(),
                            Names(longAnswer[list.List], list.NameField),
                            label + ": 499 of the 500 rows a reader can be shown, and never the row past them.");
                        Assert.AreEqual(1, (int)longAnswer[list.Withheld], label + ": rank 7; the row past the cap is not one of the list's.");
                        var shown = longAnswer[list.List].Sum(r => (long)r[list.Figure]);
                        Assert.AreEqual(Figure(7) + Figure(WebActivityQuery.FloorTop), total - shown, label + ": what is left is never the row past the cap alone.");
                    }
                }

                // The file is floored the same way: 499 rows, and neither rank 7 nor the row past the cap.
                var file = (await host.Client.GetStringAsync("api/WebActivity/export/pages?days=28&top=500"))
                    .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
                Assert.AreEqual(499, file.Length);
                Assert.IsFalse(file.Any(l => l.StartsWith("Viewed page 07,", StringComparison.Ordinal) || l.StartsWith("Viewed page 501,", StringComparison.Ordinal)));

                // A See PII reader is sent the 500 rows they asked for, as built: their section never holds the row past the cap.
                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28&top=500"));
                CollectionAssert.AreEqual(ranks.Take(500).Select(r => "Viewed page " + r.ToString("00")).ToArray(), Names(full["topPages"], "title"));
            });
        }

        [TestMethod]
        public void WithoutSmallRowsWithinCap_TakesNoRowWhenNoneLiesPastTheCap_AndNoSecondRowWhenOneIsLeftOutAlready()
        {
            var rows = Enumerable.Range(1, WebActivityQuery.MaximumTop)
                .Select(r => new WebActivityNamedCount { Name = "Site " + r.ToString("000"), Count = 1000 - r, People = r == 7 ? 6 : 20 })
                .ToList();
            var pastTheCap = new WebActivityNamedCount { Name = "Site 501", Count = 1, People = 2 };

            // A list that ends at the cap holds every row: there is nothing past it to count as left out.
            Assert.AreEqual(500, WebActivitySmallGroups.WithoutSmallRowsWithinCap(rows, s => s.People, s => s.Name, 5).Count);

            // A small row inside the cap already takes the smallest shown with it; the row past the cap takes no second one.
            rows[99].People = 3;
            var shown = WebActivitySmallGroups.WithoutSmallRowsWithinCap(rows.Concat(new[] { pastTheCap }).ToList(), s => s.People, s => s.Name, 5);
            CollectionAssert.AreEquivalent(
                new[] { "Site 007", "Site 100", "Site 501" },
                rows.Concat(new[] { pastTheCap }).Except(shown).Select(s => s.Name).ToArray());
        }

        /// <summary>
        /// A step's share is of every step out of its page, so the steps a list holds tell whether their page has more past
        /// the cap. The list below is cut at the cap: Home's steps go on past it, so Home loses its smallest step shown; News's
        /// two steps are all of News's, so News loses none.
        /// </summary>
        [TestMethod]
        public void StepsOutOfAPage_LoseTheirSmallestShownOnlyWhenThatPagesStepsGoOnPastTheCap()
        {
            WebActivityTransitionRow Step(string from, string to, long count, long ofSteps, int people) => new WebActivityTransitionRow
            {
                FromTitle = from,
                FromUrl = PageUrl(from),
                ToTitle = to,
                ToUrl = PageUrl(to),
                Count = count,
                SharePct = count * 100.0 / ofSteps,
                People = people,
            };

            var homeCounts = Enumerable.Range(1, 499).Select(r => (long)(5000 - 10 * r)).ToList();
            var homeSteps = homeCounts.Sum();
            var steps = homeCounts.Take(498)
                .Select((count, i) => Step("Home", "Page " + (i + 1).ToString("000"), count, homeSteps, i + 1 == 7 ? 6 : 20))
                .Concat(new[] { Step("News", "Home", 90, 150, 9), Step("News", "Forms", 60, 150, 8) })
                .Concat(new[] { Step("Home", "Page 499", homeCounts[498], homeSteps, 2) })
                .ToList();

            var floored = new WebActivityJourneys { Transitions = steps }.WithoutSmallGroups(5, WebActivityQuery.MaximumTop);

            Assert.AreEqual(499, floored.Transitions.Count, "500 steps in the list, less Home's smallest shown; the 501st is past the cap.");
            Assert.IsFalse(floored.Transitions.Any(s => s.ToTitle == "Page 007" || s.ToTitle == "Page 499"));
            CollectionAssert.AreEqual(new[] { "Home", "Forms" }, floored.Transitions.Where(s => s.FromTitle == "News").Select(s => s.ToTitle).ToArray());
            Assert.AreEqual(1, floored.WithheldTransitions);
        }

        private static readonly int[] Ranks = Enumerable.Range(1, 20).ToArray();

        private static int PeopleAt(int rank) => rank == 10 ? 5 : rank == 18 ? 2 : 20 + rank % 7;

        private static long FigureAt(int rank) => 1000 - 10 * rank;

        private static readonly (string Tab, string List, string NameField, string Figure, string Withheld, string Prefix)[] TwentyRowLists =
        {
            ("overview", "topSites", "name", "count", "withheldSites", "Site"),
            ("visits", "bySite", "name", "count", "withheldSites", "Site"),
            ("visits", "byPage", "name", "count", "withheldPages", "Visited page"),
            ("visits", "byDevice", "name", "count", "withheldDevices", "Device"),
            ("visits", "byBrowser", "name", "count", "withheldBrowsers", "Browser"),
            ("pages", "topPages", "title", "pageViews", "withheldTopPages", "Viewed page"),
            ("pages", "slowestPages", "title", "pageViews", "withheldSlowestPages", "Slow page"),
            ("pages", "quietPages", "title", "pageViews", "withheldQuietPages", "Quiet page"),
            ("pages", "bySite", "name", "pageViews", "withheldSites", "Site"),
            ("journeys", "entryPages", "title", "pageViews", "withheldEntryPages", "Entry page"),
            ("journeys", "exitPages", "title", "pageViews", "withheldExitPages", "Exit page"),
            ("journeys", "bouncePages", "title", "pageViews", "withheldBouncePages", "Bounce page"),
            ("journeys", "transitions", "toTitle", "count", "withheldTransitions", "Step"),
            ("journeys", "flows", "startTitle", "visits", "withheldFlows", "Flow"),
            ("journeys", "clickedElements", "name", "count", "withheldClickedElements", "Button"),
            ("geography", "countries", "name", "pageViews", "withheldCountries", "Country"),
            ("geography", "cities", "name", "pageViews", "withheldCities", "City"),
            ("geography", "provinces", "name", "pageViews", "withheldProvinces", "Province"),
            ("technology", "browsers", "name", "pageViews", "withheldBrowsers", "Browser"),
            ("technology", "operatingSystems", "name", "pageViews", "withheldOperatingSystems", "OS"),
            ("technology", "devices", "name", "pageViews", "withheldDevices", "Device"),
            ("technology", "detail", "browser", "pageViews", "withheldDetailRows", "Detail"),
        };

        private static string[] Names(JToken rows, string field) => rows.Select(r => (string)r[field]).ToArray();

        /// <summary>A store whose every floored list ranks 20 rows and returns as many as the query asks for, as SQL's TOP does.</summary>
        private static SectionStore TwentyRowStore() => RankedStore(Ranks, PeopleAt, FigureAt, null);

        /// <summary>
        /// A store whose every floored list ranks <paramref name="ranks"/> and returns as many as the query asks for, as SQL's
        /// TOP does. A step's share is <paramref name="shareAt"/>'s, or none.
        /// </summary>
        private static SectionStore RankedStore(IReadOnlyList<int> ranks, Func<int, int> peopleAt, Func<int, long> figureAt, Func<int, double> shareAt)
        {
            List<T> Rows<T>(WebActivityQuery q, Func<int, string, T> row, string prefix) =>
                ranks.Take(q.Top).Select(r => row(r, prefix + " " + r.ToString("00"))).ToList();
            WebActivityNamedCount Named(int r, string name) => new WebActivityNamedCount { Name = name, Count = figureAt(r), People = peopleAt(r), Key = r };
            WebActivityPageRow PageAt(int r, string name) => new WebActivityPageRow { Title = name, Url = PageUrl(name), PageViews = figureAt(r), People = peopleAt(r) };
            WebActivityPlaceRow Place(int r, string name) => new WebActivityPlaceRow { Name = name, Country = "Contoso", PageViews = figureAt(r), Visitors = peopleAt(r) };
            WebActivityPlatformRow Platform(int r, string name) => new WebActivityPlatformRow { Name = name, PageViews = figureAt(r), Visitors = peopleAt(r) };

            return new SectionStore
            {
                Overview = q => new WebActivityOverview { Window = WebActivityWindow.From(q), TopSites = Rows(q, Named, "Site") },
                Visits = q => new WebActivityVisits
                {
                    Window = WebActivityWindow.From(q),
                    BySite = Rows(q, Named, "Site"),
                    ByPage = Rows(q, Named, "Visited page"),
                    ByDevice = Rows(q, Named, "Device"),
                    ByBrowser = Rows(q, Named, "Browser"),
                },
                Pages = q => new WebActivityPages
                {
                    Window = WebActivityWindow.From(q),
                    TopPages = Rows(q, PageAt, "Viewed page"),
                    SlowestPages = Rows(q, PageAt, "Slow page"),
                    QuietPages = Rows(q, PageAt, "Quiet page"),
                    BySite = Rows(q, (r, name) => new WebActivitySiteRow { Name = name, PageViews = figureAt(r), Visitors = peopleAt(r) }, "Site"),
                },
                Journeys = q => new WebActivityJourneys
                {
                    Window = WebActivityWindow.From(q),
                    EntryPages = Rows(q, PageAt, "Entry page"),
                    ExitPages = Rows(q, PageAt, "Exit page"),
                    BouncePages = Rows(q, PageAt, "Bounce page"),
                    Transitions = Rows(q, (r, name) => new WebActivityTransitionRow
                    {
                        FromTitle = "Home",
                        FromUrl = PageUrl("Home"),
                        ToTitle = name,
                        ToUrl = PageUrl(name),
                        Count = figureAt(r),
                        SharePct = shareAt?.Invoke(r) ?? 0,
                        People = peopleAt(r),
                    }, "Step"),
                    Flows = Rows(q, (r, name) => FlowRow(name, "End of " + name, figureAt(r), 1, peopleAt(r)), "Flow"),
                    ClickedElements = Rows(q, Named, "Button"),
                },
                Geography = q => new WebActivityGeography
                {
                    Window = WebActivityWindow.From(q),
                    Countries = Rows(q, Place, "Country"),
                    Cities = Rows(q, Place, "City"),
                    Provinces = Rows(q, Place, "Province"),
                },
                Technology = q => new WebActivityTechnology
                {
                    Window = WebActivityWindow.From(q),
                    Browsers = Rows(q, Platform, "Browser"),
                    OperatingSystems = Rows(q, Platform, "OS"),
                    Devices = Rows(q, Platform, "Device"),
                    Detail = Rows(q, (r, name) => new WebActivityTechnologyDetailRow
                    {
                        Browser = name, Device = "Desktop", OperatingSystem = "Windows", City = "(unknown)", PageViews = figureAt(r), Visitors = peopleAt(r),
                    }, "Detail"),
                },
            };
        }

        private static WebActivityPageRow Endpoint(string title, long count, int people) => new WebActivityPageRow
        {
            Title = title,
            Url = PageUrl(title),
            PageViews = count,
            Entries = count,
            Exits = count / 2,
            Bounces = count / 4,
            People = people,
        };

        private static WebActivityFlowRow FlowRow(string start, string end, long visits, double share, int people) => new WebActivityFlowRow
        {
            StartTitle = start,
            StartUrl = PageUrl(start),
            EndTitle = end,
            EndUrl = PageUrl(end),
            Visits = visits,
            SharePct = share,
            People = people,
        };

        /// <summary>A store that builds each section from the query it is asked with.</summary>
        private sealed class SectionStore : IWebActivityStore
        {
            internal Func<WebActivityQuery, WebActivityOverview> Overview = q => new WebActivityOverview { Window = WebActivityWindow.From(q) };
            internal Func<WebActivityQuery, WebActivityVisits> Visits = q => new WebActivityVisits { Window = WebActivityWindow.From(q) };
            internal Func<WebActivityQuery, WebActivityPages> Pages = q => new WebActivityPages { Window = WebActivityWindow.From(q) };
            internal Func<WebActivityQuery, WebActivityJourneys> Journeys = q => new WebActivityJourneys { Window = WebActivityWindow.From(q) };
            internal Func<WebActivityQuery, WebActivityGeography> Geography = q => new WebActivityGeography { Window = WebActivityWindow.From(q) };
            internal Func<WebActivityQuery, WebActivitySearch> Search = q => new WebActivitySearch { Window = WebActivityWindow.From(q) };
            internal Func<WebActivityQuery, WebActivityTechnology> Technology = q => new WebActivityTechnology { Window = WebActivityWindow.From(q) };

            public Task<WebActivityCollectionStatus> GetCollectionStatusAsync() =>
                Task.FromResult(new WebActivityCollectionStatus { Readable = true, LastHitUtc = DateTime.UtcNow });

            public Task<Tuple<bool, bool>> GetOptionalFeatureUseAsync() => Task.FromResult(Tuple.Create(true, true));

            public Task<WebActivityOverview> GetOverviewAsync(WebActivityQuery query, WebActivitySources sources) => Task.FromResult(Overview(query));

            public Task<WebActivityVisits> GetVisitsAsync(WebActivityQuery query) => Task.FromResult(Visits(query));

            public Task<WebActivityPages> GetPagesAsync(WebActivityQuery query) => Task.FromResult(Pages(query));

            public Task<WebActivityJourneys> GetJourneysAsync(WebActivityQuery query) => Task.FromResult(Journeys(query));

            public Task<WebActivityGeography> GetGeographyAsync(WebActivityQuery query) => Task.FromResult(Geography(query));

            public Task<WebActivitySearch> GetSearchAsync(WebActivityQuery query) => Task.FromResult(Search(query));

            public Task<WebActivityTechnology> GetTechnologyAsync(WebActivityQuery query) => Task.FromResult(Technology(query));
        }

        private static string[] Titles(JToken rows) => rows.Select(r => (string)r["title"]).ToArray();

        private static string PageUrl(string title) => "https://contoso.sharepoint.com/sites/intranet/SitePages/" + title.Replace(' ', '-') + ".aspx";

        [TestMethod]
        public void WithoutSmallRows_LeavesOutTheSmallestShownRowWithTheSmallOnes_ChosenByPeopleThenName_SoNoRowCanBeWorkedOut()
        {
            var a = new WebActivityPlatformRow { Name = "Contoso A", Visits = 90, PageViews = 100, Visitors = 40 };
            var b = new WebActivityPlatformRow { Name = "Contoso B", Visits = 10, PageViews = 300, Visitors = 6 };
            var c = new WebActivityPlatformRow { Name = "Contoso C", Visits = 30, PageViews = 20, Visitors = 6 };
            var d = new WebActivityPlatformRow { Name = "Contoso D", Visits = 50, PageViews = 9, Visitors = 4 };
            var byVisits = new List<WebActivityPlatformRow> { a, d, c, b };
            var byPageViews = new List<WebActivityPlatformRow> { b, a, c, d };

            var first = WebActivitySmallGroups.WithoutSmallRows(byVisits, r => r.Visitors, r => r.Name, Minimum, out var leftOutFirst);
            var second = WebActivitySmallGroups.WithoutSmallRows(byPageViews, r => r.Visitors, r => r.Name, Minimum, out var leftOutSecond);

            // D has four visitors. B and C tie on six; B goes with D on either ranking, so neither list gives away what the
            // other leaves out.
            CollectionAssert.AreEqual(new[] { a, c }, first);
            CollectionAssert.AreEqual(new[] { a, c }, second.OrderBy(r => r.Name).ToList());
            Assert.AreEqual(2, leftOutFirst);
            Assert.AreEqual(2, leftOutSecond);
            Assert.AreEqual(4, byVisits.Count, "The cached list is never edited.");

            // The total less the rows shown is D and B together, never D alone, and at least five people.
            var total = byVisits.Sum(r => r.PageViews);
            Assert.AreEqual(d.PageViews + b.PageViews, total - first.Sum(r => r.PageViews));
            Assert.IsTrue(b.Visitors >= Minimum);

            Assert.AreEqual(0, WebActivitySmallGroups.WithoutSmallRows(new[] { a, d }, r => r.Visitors, r => r.Name, Minimum, out var both).Count,
                "With one row big enough, it would be the total less the small ones: none is shown.");
            Assert.AreEqual(2, both);
            CollectionAssert.AreEqual(new[] { a, c }, WebActivitySmallGroups.WithoutSmallRows(new[] { a, c }, r => r.Visitors, r => r.Name, Minimum, out var none));
            Assert.AreEqual(0, none);
            Assert.AreEqual(0, WebActivitySmallGroups.WithoutSmallRows(
                new[] { new WebActivityNamedCount { Name = "Contoso", Count = 500 } }, r => r.People, r => r.Name, Minimum, out var uncounted).Count,
                "A row whose people were not counted is treated as small.");
            Assert.AreEqual(1, uncounted);
        }

        [TestMethod]
        public void WithoutSmallRowsInEachGroup_LeavesOutTheSmallestShownRowOfTheSmallRowsOwnGroup_AndKeepsTheOrder()
        {
            var store = new FakeWebActivityStore();
            var steps = store.Journeys.Transitions;

            var shown = WebActivitySmallGroups.WithoutSmallRowsInEachGroup(
                steps, s => s.FromUrl, s => s.People, s => s.ToTitle + "\u0000" + s.ToUrl, Minimum, out var leftOut);

            // Out of Home: Grievances (one person) and HR policies (seven, the smallest step out of Home shown). Out of News,
            // where nothing is small, both steps stay - HR policies there too, although six people is the fewest overall.
            CollectionAssert.AreEqual(new[] { steps[0], steps[3], steps[4] }, shown);
            Assert.AreEqual(2, leftOut);
            Assert.AreEqual(5, steps.Count, "The cached list is never edited.");

            // Out of Home, the steps less the steps shown are Grievances and HR policies together, never Grievances alone.
            var outOfHome = steps.Where(s => s.FromUrl == steps[0].FromUrl).Sum(s => s.Count);
            Assert.AreEqual(steps[1].Count + steps[2].Count, outOfHome - shown.Where(s => s.FromUrl == steps[0].FromUrl).Sum(s => s.Count));

            // The rule over the whole list would have taken News to HR policies instead, leaving Home's remainder one person's.
            var wholeList = WebActivitySmallGroups.WithoutSmallRows(steps, s => s.People, s => s.ToTitle + "\u0000" + s.ToUrl, Minimum, out _);
            CollectionAssert.DoesNotContain(wholeList, steps[4]);
            CollectionAssert.Contains(wholeList, steps[1]);
        }

        private static readonly DateTime Monday = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);

        private static WebActivityBucket Bucket(string key, long count) => new WebActivityBucket { Key = key, Label = key, Count = count };

        private static WebActivityStackPoint Point(int week, string name, long count) =>
            new WebActivityStackPoint { WeekStart = Monday.AddDays(7 * week), Name = name, Count = count };

        private static WebActivityPeopleCounts CountWeeks(WebActivityPeopleCounts people, string kind, params int[] perWeek)
        {
            for (var i = 0; i < perWeek.Length; i++) people.Set(kind, WebActivityPeopleCounts.WeekKey(Monday.AddDays(7 * i)), perWeek[i]);
            return people;
        }

        /// <summary>
        /// A reader whose whole scope is one to four people is shown no figure on any tab, on screen or in a file: its totals
        /// are those people's. A scope nobody is in still shows its zeros, and five people are enough.
        /// </summary>
        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(4)]
        [DataRow(5)]
        [DataRow(20)]
        public async Task TheWholeScopesFigures_WithoutSeePii_AreWithheldWhenOneToFourPeopleAreBehindThem(int people)
        {
            long views = people * 10;
            var counts = CountWeeks(
                CountWeeks(new WebActivityPeopleCounts(), WebActivityPeopleCounts.Week, people), WebActivityPeopleCounts.SearchWeek, people)
                .Set(WebActivityPeopleCounts.All, 0, people)
                .Set(WebActivityPeopleCounts.Searchers, 0, people)
                .Set(WebActivityPeopleCounts.Depth, 0, people)
                .Set(WebActivityPeopleCounts.VisitDay, 0, people)
                .Set(WebActivityPeopleCounts.VisitOutOfHours, 0, people);
            List<WebActivityTrendPoint> Weeks() =>
                new List<WebActivityTrendPoint> { new WebActivityTrendPoint { WeekStart = Monday, PageViews = views, Visits = views, Visitors = people, Bounces = views, Searches = views } };
            List<WebActivityNamedCount> Sites() => new List<WebActivityNamedCount> { new WebActivityNamedCount { Name = "Contoso Intranet", Count = views, People = people } };
            var store = new SectionStore
            {
                Overview = q => new WebActivityOverview
                {
                    Window = WebActivityWindow.From(q),
                    People = counts,
                    Kpis = new WebActivityOverviewKpis { PageViews = views, Visits = views, Visitors = people, BouncePct = people > 0 ? 100 : 0, ReturningVisitors = people },
                    Trend = Weeks(),
                    VisitDepth = new List<WebActivityBucket> { Bucket("1 page", views) },
                    TopSites = Sites(),
                },
                Visits = q => new WebActivityVisits
                {
                    Window = WebActivityWindow.From(q),
                    People = counts,
                    Kpis = new WebActivityVisitKpis { Visits = views, Visitors = people, OutOfHoursVisits = 0, OutOfHoursPct = 0 },
                    Trend = Weeks(),
                    ByDay = new List<WebActivityBucket> { Bucket("0", views) },
                    BySite = Sites(),
                },
                Pages = q => new WebActivityPages
                {
                    Window = WebActivityWindow.From(q),
                    People = counts,
                    Kpis = new WebActivityPageKpis { PageViews = views },
                    TopPages = new List<WebActivityPageRow> { Endpoint("Home", views, people) },
                },
                Journeys = q => new WebActivityJourneys
                {
                    Window = WebActivityWindow.From(q),
                    People = counts,
                    Kpis = new WebActivityJourneyKpis { Visits = views, Bounces = views, BouncePct = people > 0 ? 100 : 0 },
                    Depth = new List<WebActivityBucket> { Bucket("1 page", views) },
                    EntryPages = new List<WebActivityPageRow> { Endpoint("Home", views, people) },
                },
                Geography = q => new WebActivityGeography
                {
                    Window = WebActivityWindow.From(q),
                    People = counts,
                    Kpis = new WebActivityGeographyKpis { Visits = views, Visitors = people, CountryPageViews = views },
                    Countries = new List<WebActivityPlaceRow> { new WebActivityPlaceRow { Name = "Spain", PageViews = views, Visitors = people } },
                    Cities = new List<WebActivityPlaceRow> { new WebActivityPlaceRow { Name = "Madrid", PageViews = views, Visitors = people } },
                },
                Search = q => new WebActivitySearch
                {
                    Window = WebActivityWindow.From(q),
                    People = counts,
                    Kpis = new WebActivitySearchKpis { Searches = views, Searchers = people },
                    Trend = Weeks(),
                },
                Technology = q => new WebActivityTechnology
                {
                    Window = WebActivityWindow.From(q),
                    People = counts,
                    Kpis = new WebActivityTechnologyKpis { PageViews = views },
                    Detail = new List<WebActivityTechnologyDetailRow> { new WebActivityTechnologyDetailRow { Browser = "Edge", City = "Madrid", PageViews = views, Visitors = people } },
                },
            };
            var small = people > 0 && people < Minimum;
            await WithHost(store, Enumerable.Empty<string>(), async host =>
            {
                foreach (var (tab, figure) in new[]
                {
                    ("overview", "pageViews"), ("visits", "visits"), ("pages", "pageViews"), ("journeys", "visits"),
                    ("geography", "visits"), ("search", "searches"), ("technology", "pageViews"),
                })
                {
                    host.Principal = PortalTestHost.SignedIn();
                    var section = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/" + tab + "?days=28"));
                    Assert.AreEqual(small, (bool?)section["withheld"] == true, tab);
                    Assert.AreEqual(Minimum, (int)section["minimumGroupSize"], tab);
                    if (small)
                    {
                        Assert.AreEqual(JTokenType.Null, section["kpis"].Type, tab);
                        var lists = section.Properties().Where(p => p.Name != "queries" && p.Value is JArray).ToList();
                        Assert.IsTrue(lists.Count > 0 && lists.All(p => !p.Value.Any()), tab + " lists nothing.");
                    }
                    else
                    {
                        Assert.AreEqual(views, (long)section["kpis"][figure], tab + ": the scope's own total, zero when nobody is in it.");
                        if (tab == "overview" || tab == "visits") Assert.AreEqual(views, (long)section["trend"][0]["pageViews"], tab);
                        if (tab == "overview" || tab == "journeys") Assert.AreEqual(people > 0 ? 100 : 0, (double)section["kpis"]["bouncePct"], tab);
                    }

                    host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                    var full = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/" + tab + "?days=28"));
                    Assert.AreEqual(views, (long)full["kpis"][figure], tab);
                    Assert.IsNull(full["withheld"], tab + ": nothing is said to a reader nothing is withheld from.");
                }

                // A file of a withheld screen is refused with the permission it needs, not sent empty.
                host.Principal = PortalTestHost.SignedIn();
                foreach (var file in new[] { "pages", "entry-pages", "technology" })
                {
                    using (var response = await host.Client.GetAsync("api/WebActivity/export/" + file + "?days=28"))
                        Assert.AreEqual(small ? HttpStatusCode.Forbidden : HttpStatusCode.OK, response.StatusCode, file);
                }
            });
        }

        /// <summary>
        /// When the people behind the figures could not be counted, nothing says they are enough: the screen shows nothing, with
        /// the failed query beside it, and a file is the failure it is rather than a refusal.
        /// </summary>
        [TestMethod]
        public async Task PeopleWhoCouldNotBeCounted_WithoutSeePii_AreTreatedAsTooFew()
        {
            var store = new SectionStore
            {
                Pages = q => new WebActivityPages
                {
                    Window = WebActivityWindow.From(q),
                    Kpis = new WebActivityPageKpis { PageViews = 500 },
                    Queries = new List<WebActivityQueryInfo> { new WebActivityQueryInfo { Key = "pages-people", Error = "Timed out." } },
                },
            };
            await WithHost(store, Enumerable.Empty<string>(), async host =>
            {
                var pages = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=28"));
                Assert.IsTrue((bool)pages["withheld"]);
                Assert.AreEqual("Timed out.", (string)pages["queries"][0]["error"]);
                using (var file = await host.Client.GetAsync("api/WebActivity/export/pages?days=28"))
                    Assert.AreEqual(HttpStatusCode.ServiceUnavailable, file.StatusCode);
            });
        }

        /// <summary>
        /// A week of four people is withheld with the smallest week shown beside it, so the period less the weeks shown is
        /// never those four people's - and it is the same two weeks on every tab, whose weekly figures all add up to the same
        /// page views. A week whose visits all started the week before is judged on its page views' people.
        /// </summary>
        [TestMethod]
        public void WeeksOfFewerThanFivePeople_AreWithheldWithTheSmallestShown_TheSameWeeksOnEveryTab()
        {
            var people = CountWeeks(new WebActivityPeopleCounts(), WebActivityPeopleCounts.Week, 30, 12, 9, 25, 0);
            CountWeeks(people, WebActivityPeopleCounts.VisitWeek, 30, 12, 4, 25, 0);
            CountWeeks(people, WebActivityPeopleCounts.BounceWeek, 20, 10, 3, 6, 0);
            people.Set(WebActivityPeopleCounts.All, 0, 40).Set(WebActivityPeopleCounts.Depth, 0, 20);
            var views = new long[] { 300, 120, 50, 250, 0 };
            List<WebActivityTrendPoint> Trend() => views.Select((v, i) => new WebActivityTrendPoint
            {
                WeekStart = Monday.AddDays(7 * i), PageViews = v, Visits = v / 2, Visitors = (int)(v / 10), Bounces = v / 5,
            }).ToList();
            List<WebActivityStackPoint> Stack(string name) => views.Take(4).Select((v, i) => Point(i, name, v)).ToList();

            var overview = new WebActivityOverview { People = people, Trend = Trend(), Kpis = new WebActivityOverviewKpis { PageViews = 720, Visitors = 40, BouncePct = 20 } };
            var visits = new WebActivityVisits { People = people, Trend = Trend(), SiteOverTime = Stack("(unknown site)"), Kpis = new WebActivityVisitKpis { Visits = 360, Visitors = 40 } };
            var pages = new WebActivityPages { People = people, PeriodOverTime = Stack("Afternoon"), Kpis = new WebActivityPageKpis { PageViews = 720 } };
            for (var i = 0; i < 4; i++) people.Set(WebActivityPeopleCounts.WeekPeriod, WebActivityPeopleCounts.WeekKey(Monday.AddDays(7 * i)) * 10 + 3, 20);
            var geography = new WebActivityGeography { People = people, CountryOverTime = Stack("(unknown country)"), Kpis = new WebActivityGeographyKpis { Visits = 360, Visitors = 40 } };
            var technology = new WebActivityTechnology { People = people, DeviceOverTime = Stack("(unknown device)"), Kpis = new WebActivityTechnologyKpis { PageViews = 720 } };

            var hidden = new[] { Monday.AddDays(7), Monday.AddDays(14) };
            var shownOverview = overview.WithoutSmallGroups(Minimum);
            var shownVisits = visits.WithoutSmallGroups(Minimum);
            foreach (var trend in new[] { shownOverview.Trend, shownVisits.Trend })
            {
                CollectionAssert.AreEqual(hidden, trend.Where(p => p.Withheld).Select(p => p.WeekStart).ToArray());
                Assert.IsTrue(trend.Where(p => p.Withheld).All(p => p.PageViews == null && p.Visits == null && p.Visitors == null && p.Bounces == null));
                CollectionAssert.AreEqual(new long?[] { 300, 250, 0 }, trend.Where(p => !p.Withheld).Select(p => p.PageViews).ToArray(), "A week of nobody is zero, not withheld.");
            }
            Assert.IsTrue(shownVisits.Trend.All(p => p.Bounces == null), "The Visits tab does not chart one-page visits, so it is not sent them.");
            CollectionAssert.AreEqual(new long?[] { 60, null, null, 50, 0 }, shownOverview.Trend.Select(p => p.Bounces).ToArray());

            foreach (var (stack, weeks) in new[]
            {
                (shownVisits.SiteOverTime, shownVisits.WithheldWeeks),
                (pages.WithoutSmallGroups(Minimum).PeriodOverTime, pages.WithoutSmallGroups(Minimum).WithheldWeeks),
                (geography.WithoutSmallGroups(Minimum).CountryOverTime, geography.WithoutSmallGroups(Minimum).WithheldWeeks),
                (technology.WithoutSmallGroups(Minimum, new HashSet<string>()).DeviceOverTime, technology.WithoutSmallGroups(Minimum, new HashSet<string>()).WithheldWeeks),
            })
            {
                CollectionAssert.AreEqual(hidden, stack.Where(p => p.Withheld).Select(p => p.WeekStart).ToArray());
                Assert.IsTrue(stack.Where(p => p.Withheld).All(p => p.Count == null));
                Assert.AreEqual(2, weeks);
            }

            CollectionAssert.AreEqual(views.Cast<long?>().ToArray(), overview.Trend.Select(p => p.PageViews).ToArray(), "The cached weeks are never edited.");
            Assert.IsTrue(visits.SiteOverTime.All(p => p.Count != null));
        }

        /// <summary>
        /// The visits by period of the day are their hours' added up, so the two are floored together: an hour of two people
        /// goes with the smallest hour of its own period, and a period of one hour needs none beside it when the period is
        /// withheld too. The earliest and latest hours repeat an hour, and the visits out of hours a few hours of it.
        /// </summary>
        [TestMethod]
        public void VisitsByDayPeriodAndHour_WithoutSeePii_LeaveOutTooFewPeople_AndTheHeadlineFiguresThatRepeatThem()
        {
            var people = new WebActivityPeopleCounts().Set(WebActivityPeopleCounts.All, 0, 40)
                .Set(WebActivityPeopleCounts.VisitDay, 0, 30).Set(WebActivityPeopleCounts.VisitDay, 1, 9).Set(WebActivityPeopleCounts.VisitDay, 5, 2)
                .Set(WebActivityPeopleCounts.VisitHour, 9, 30).Set(WebActivityPeopleCounts.VisitHour, 10, 8).Set(WebActivityPeopleCounts.VisitHour, 11, 2)
                .Set(WebActivityPeopleCounts.VisitHour, 12, 20).Set(WebActivityPeopleCounts.VisitHour, 13, 6).Set(WebActivityPeopleCounts.VisitHour, 14, 12)
                .Set(WebActivityPeopleCounts.VisitPeriod, 2, 33).Set(WebActivityPeopleCounts.VisitPeriod, 3, 25)
                .Set(WebActivityPeopleCounts.VisitOutOfHours, 0, 39).Set(WebActivityPeopleCounts.VisitOutOfHours, 1, 2);
            var visits = new WebActivityVisits
            {
                People = people,
                Kpis = new WebActivityVisitKpis { Visits = 200, Visitors = 40, EarliestVisitHour = 9, LatestVisitHour = 14, OutOfHoursVisits = 3, OutOfHoursPct = 1.5 },
                ByDay = new List<WebActivityBucket> { Bucket("0", 150), Bucket("1", 47), Bucket("2", 0), Bucket("5", 3) },
                ByPeriodOfDay = new List<WebActivityBucket> { Bucket("earlyMorning", 0), Bucket("lateMorning", 120), Bucket("afternoon", 80) },
                ByHour = new List<WebActivityBucket> { Bucket("08", 0), Bucket("09", 100), Bucket("10", 16), Bucket("11", 4), Bucket("12", 50), Bucket("13", 10), Bucket("14", 20) },
            };

            var shown = visits.WithoutSmallGroups(Minimum);

            CollectionAssert.AreEqual(new[] { "0", "2" }, shown.ByDay.Select(b => b.Key).ToArray(), "Saturday's two people, and Tuesday beside them. Wednesday is nobody's.");
            Assert.AreEqual(2, shown.WithheldDays);
            CollectionAssert.AreEqual(new[] { "08", "09", "12", "13", "14" }, shown.ByHour.Select(b => b.Key).ToArray(),
                "11:00's two people go with 10:00, the smallest hour of the same period - not 13:00, the smallest of the day.");
            Assert.AreEqual(2, shown.WithheldHours);
            Assert.AreEqual(0, shown.WithheldPeriods);
            Assert.AreEqual(20, shown.ByPeriodOfDay.Single(p => p.Key == "lateMorning").Count - 100, "What is left of the period is both hours together.");
            Assert.AreEqual(9, shown.Kpis.EarliestVisitHour);
            Assert.AreEqual(14, shown.Kpis.LatestVisitHour);
            Assert.IsNull(shown.Kpis.OutOfHoursVisits);
            Assert.IsNull(shown.Kpis.OutOfHoursPct);
            Assert.AreEqual(3, visits.Kpis.OutOfHoursVisits, "The cached figures are never edited.");

            // Four people at the earliest hour: neither the hour nor the headline that names it is shown.
            people.Set(WebActivityPeopleCounts.VisitHour, 9, 4).Set(WebActivityPeopleCounts.VisitOutOfHours, 1, 6);
            var early = visits.WithoutSmallGroups(Minimum);
            Assert.IsNull(early.Kpis.EarliestVisitHour);
            Assert.AreEqual(14, early.Kpis.LatestVisitHour);
            Assert.AreEqual(3, early.Kpis.OutOfHoursVisits, "Six people visited out of hours.");
        }

        /// <summary>
        /// The bounce rate is the one-page visits' share of the visits: when their band is left out - of too few people, or as
        /// the smallest beside one - the rate, the weekly one-page visits and the verdict that quotes it go too.
        /// </summary>
        [TestMethod]
        public void VisitDepth_WithoutSeePii_LeavesOutTooFewPeople_AndTheBounceRateWithTheOnePageBand()
        {
            WebActivityPeopleCounts People(int onePage, int twoPages, int more) => CountWeeks(
                CountWeeks(new WebActivityPeopleCounts(), WebActivityPeopleCounts.Week, 40), WebActivityPeopleCounts.BounceWeek, onePage)
                .Set(WebActivityPeopleCounts.All, 0, 40)
                .Set(WebActivityPeopleCounts.Depth, 0, onePage).Set(WebActivityPeopleCounts.Depth, 1, twoPages).Set(WebActivityPeopleCounts.Depth, 2, more);
            List<WebActivityBucket> Depth() => new List<WebActivityBucket> { Bucket("1 page", 50), Bucket("2 pages", 30), Bucket("3-5 pages", 20), Bucket("6-10 pages", 0) };
            WebActivityOverview Overview(WebActivityPeopleCounts people) => new WebActivityOverview
            {
                People = people,
                Kpis = new WebActivityOverviewKpis { PageViews = 200, Visits = 100, Visitors = 40, BouncePct = 50 },
                Trend = new List<WebActivityTrendPoint> { new WebActivityTrendPoint { WeekStart = Monday, PageViews = 200, Visits = 100, Visitors = 40, Bounces = 50 } },
                VisitDepth = Depth(),
                Judgements = new List<WebActivityJudgement> { new WebActivityJudgement { Key = "bounce" }, new WebActivityJudgement { Key = "reach" } },
            };
            WebActivityJourneys Journeys(WebActivityPeopleCounts people) => new WebActivityJourneys
            {
                People = people, Depth = Depth(), Kpis = new WebActivityJourneyKpis { Visits = 100, Bounces = 50, BouncePct = 50 },
            };

            // Three people read three pages or more. One page has fewer people than two, so it goes with them.
            var overview = Overview(People(8, 25, 3)).WithoutSmallGroups(Minimum);
            var journeys = Journeys(People(8, 25, 3)).WithoutSmallGroups(Minimum);
            foreach (var depth in new[] { overview.VisitDepth, journeys.Depth })
                CollectionAssert.AreEqual(new[] { "2 pages", "6-10 pages" }, depth.Select(b => b.Key).ToArray());
            Assert.AreEqual(2, overview.WithheldDepths);
            Assert.AreEqual(2, journeys.WithheldDepths);
            Assert.IsNull(overview.Kpis.BouncePct);
            Assert.IsNull(overview.Trend[0].Bounces);
            Assert.AreEqual(200, overview.Trend[0].PageViews);
            CollectionAssert.AreEqual(new[] { "reach" }, overview.Judgements.Select(j => j.Key).ToArray());
            Assert.IsNull(journeys.Kpis.Bounces);
            Assert.IsNull(journeys.Kpis.BouncePct);

            // Two pages has the fewest people now, so the one-page visits stay, and the bounce rate with them.
            overview = Overview(People(25, 8, 3)).WithoutSmallGroups(Minimum);
            CollectionAssert.AreEqual(new[] { "1 page", "6-10 pages" }, overview.VisitDepth.Select(b => b.Key).ToArray());
            Assert.AreEqual(50, overview.Kpis.BouncePct);
            Assert.AreEqual(50, overview.Trend[0].Bounces);
            Assert.AreEqual(2, overview.Judgements.Count);
            Assert.AreEqual(50, Journeys(People(25, 8, 3)).WithoutSmallGroups(Minimum).Kpis.Bounces);
        }

        [TestMethod]
        public void OverviewCellsAndNewAndReturningVisitors_WithoutSeePii_LeaveOutTooFewPeople()
        {
            WebActivityHeatCell Cell(int day, int hour, long views) => new WebActivityHeatCell { Day = day, Hour = hour, PageViews = views, Visits = views / 2 };
            var people = new WebActivityPeopleCounts().Set(WebActivityPeopleCounts.All, 0, 40)
                .Set(WebActivityPeopleCounts.Cell, 9, 30).Set(WebActivityPeopleCounts.Cell, 10, 7).Set(WebActivityPeopleCounts.Cell, 11, 1)
                .Set(WebActivityPeopleCounts.Cell, 14, 6).Set(WebActivityPeopleCounts.Cell, 15, 12);
            WebActivityOverview Overview(int newVisitors, int returning, int lapsed) => new WebActivityOverview
            {
                People = people,
                Kpis = new WebActivityOverviewKpis { PageViews = 200, Visitors = 40, NewVisitors = newVisitors, ReturningVisitors = returning },
                LapsedVisitors = lapsed,
                Heatmap = new List<WebActivityHeatCell> { Cell(0, 9, 100), Cell(0, 10, 20), Cell(0, 11, 2), Cell(0, 14, 18), Cell(0, 15, 60) },
            };

            var shown = Overview(10, 25, 5).WithoutSmallGroups(Minimum);
            CollectionAssert.AreEqual(new[] { 9, 14, 15 }, shown.Heatmap.Select(c => c.Hour).ToArray(),
                "One person at eleven, and ten o'clock, the smallest cell of the same period of the day, whose page views the Page views tab gives.");
            Assert.AreEqual(2, shown.WithheldCells);
            Assert.IsTrue(shown.Heatmap.All(c => c.Visits == null), "No tab shows a cell's visits.");
            Assert.AreEqual(10, shown.Kpis.NewVisitors);
            Assert.AreEqual(25, shown.Kpis.ReturningVisitors);

            // Three new visitors, whose complement in the visitors would be the returning ones and the few lapsed.
            shown = Overview(3, 36, 1).WithoutSmallGroups(Minimum);
            Assert.IsNull(shown.Kpis.NewVisitors);
            Assert.IsNull(shown.Kpis.ReturningVisitors);
            Assert.AreEqual(40, shown.Kpis.Visitors);
        }

        /// <summary>
        /// A stacked chart cannot leave out one band of one week, so a period of the day that has too few people in some week
        /// is folded, in every week, with the others - and with the smallest shown when that band would still be a few
        /// people's. Each week's total is unchanged.
        /// </summary>
        [TestMethod]
        public void PeriodsOverTime_WithoutSeePii_FoldsPeriodsOfTooFewPeople_UntilTheBandIsNeverAFewPeoples()
        {
            var people = CountWeeks(new WebActivityPeopleCounts(), WebActivityPeopleCounts.Week, 30, 30).Set(WebActivityPeopleCounts.All, 0, 40);
            void Period(int week, int period, int count) =>
                people.Set(WebActivityPeopleCounts.WeekPeriod, WebActivityPeopleCounts.WeekKey(Monday.AddDays(7 * week)) * 10 + period, count);
            foreach (var week in new[] { 0, 1 })
            {
                Period(week, 1, 7);
                Period(week, 2, 25);
                Period(week, 3, 20);
            }
            Period(1, 4, 2);
            var pages = new WebActivityPages
            {
                People = people,
                Kpis = new WebActivityPageKpis { PageViews = 390 },
                PeriodOverTime = new List<WebActivityStackPoint>
                {
                    Point(0, "Early morning", 20), Point(0, "Late morning", 100), Point(0, "Afternoon", 80),
                    Point(1, "Early morning", 10), Point(1, "Late morning", 90), Point(1, "Afternoon", 85), Point(1, "Evening", 5),
                },
            };

            var shown = pages.WithoutSmallGroups(Minimum).PeriodOverTime;

            CollectionAssert.AreEquivalent(new[] { "Late morning", "Afternoon", "(other times of day)" }, shown.Select(p => p.Name).Distinct().ToArray());
            Assert.AreEqual(5 + 10, shown.Single(p => p.WeekStart == Monday.AddDays(7) && p.Name == "(other times of day)").Count,
                "The evening's two people, never on their own: the early morning, the smallest shown that week, is folded with them.");
            Assert.AreEqual(20, shown.Single(p => p.WeekStart == Monday && p.Name == "(other times of day)").Count);
            Assert.AreEqual(pages.PeriodOverTime.Sum(p => p.Count), shown.Sum(p => p.Count));

            Period(1, 4, 5);
            Assert.AreEqual(4, pages.WithoutSmallGroups(Minimum).PeriodOverTime.Select(p => p.Name).Distinct().Count(), "Five people are enough.");
        }

        [TestMethod]
        public void SearchWeeksDaysAndPeriods_AndClicks_WithoutSeePii_LeaveOutTooFewPeople()
        {
            var people = CountWeeks(new WebActivityPeopleCounts(), WebActivityPeopleCounts.SearchWeek, 12, 4, 9)
                .Set(WebActivityPeopleCounts.Searchers, 0, 20)
                .Set(WebActivityPeopleCounts.SearchDay, 0, 15).Set(WebActivityPeopleCounts.SearchDay, 1, 5)
                .Set(WebActivityPeopleCounts.SearchPeriod, 2, 18).Set(WebActivityPeopleCounts.SearchPeriod, 3, 1);
            var search = new WebActivitySearch
            {
                People = people,
                Kpis = new WebActivitySearchKpis { Searches = 60, Searchers = 20 },
                Trend = new[] { 30L, 6, 24 }.Select((s, i) => new WebActivityTrendPoint { WeekStart = Monday.AddDays(7 * i), Searches = s }).ToList(),
                ByDay = new List<WebActivityBucket> { Bucket("0", 45), Bucket("1", 15) },
                ByPeriodOfDay = new List<WebActivityBucket> { Bucket("lateMorning", 58), Bucket("afternoon", 2), Bucket("evening", 0) },
            }.WithoutSmallGroups(Minimum);

            CollectionAssert.AreEqual(new long?[] { 30, null, null }, search.Trend.Select(p => p.Searches).ToArray());
            Assert.AreEqual(2, search.WithheldWeeks);
            Assert.AreEqual(2, search.ByDay.Count, "Five searchers are enough.");
            CollectionAssert.AreEqual(new[] { "evening" }, search.ByPeriodOfDay.Select(p => p.Key).ToArray());
            Assert.AreEqual(2, search.WithheldPeriods);

            WebActivityJourneys Clicked(int most) => new WebActivityJourneys
            {
                People = new WebActivityPeopleCounts().Set(WebActivityPeopleCounts.All, 0, 40),
                Kpis = new WebActivityJourneyKpis { Visits = 100, Clicks = 9 },
                ClickedElements = new List<WebActivityNamedCount> { new WebActivityNamedCount { Name = "Book a desk", Count = 9, People = most } },
            }.WithoutSmallGroups(Minimum);
            Assert.IsNull(Clicked(4).Kpis.Clicks, "Perhaps only four people clicked at all.");
            Assert.AreEqual(9, Clicked(5).Kpis.Clicks);
        }

        [TestMethod]
        public void WithoutSmallGroups_ReturnsACopy_AndLeavesTheCachedSectionAsItWasBuilt()
        {
            var store = new FakeWebActivityStore();

            var search = store.Search.WithoutSmallGroups(Minimum);
            Assert.AreEqual(2, store.Search.TopTerms.Count);
            Assert.IsFalse(store.Search.TermsWithheld);
            Assert.IsNull(store.Search.MinimumGroupSize);
            Assert.AreNotSame(store.Search, search);

            store.Geography.WithoutSmallGroups(Minimum);
            Assert.AreEqual(3, store.Geography.Countries.Count);
            Assert.AreEqual(0, store.Geography.WithheldCountries);
            Assert.IsTrue(store.Geography.CountryOverTime.Any(p => p.Name == "Portugal"));

            store.Technology.WithoutSmallGroups(Minimum, new HashSet<string> { "London" });
            Assert.AreEqual(5, store.Technology.Detail.Count);
            store.Pages.WithoutSmallGroups(Minimum);
            Assert.AreEqual(4, store.Pages.TopPages.Count);
            Assert.AreEqual(2, store.Pages.QuietPages.Count);
            Assert.AreEqual(0, store.Pages.WithheldTopPages);
            var journeys = store.Journeys.WithoutSmallGroups(Minimum);
            Assert.AreEqual(4, store.Journeys.Flows.Count);
            Assert.AreEqual(71.33, store.Journeys.FlowsCoveragePct, 1e-9);
            Assert.AreEqual(5, store.Journeys.Transitions.Count);
            Assert.AreEqual(3, store.Journeys.ClickedElements.Count);
            Assert.AreNotSame(store.Journeys.Flows, journeys.Flows);
            store.Visits.WithoutSmallGroups(Minimum);
            Assert.AreEqual(3, store.Visits.BySite.Count);
            Assert.AreEqual(3, store.Visits.ByPage.Count);
            store.Overview.WithoutSmallGroups(Minimum);
            Assert.AreEqual(3, store.Overview.TopSites.Count);
            Assert.AreEqual(5, store.Overview.VisitorSegments.Count);
            Assert.AreEqual(0, store.Overview.WithheldSegments);
        }

        /// <summary>
        /// The periods overlap, so only the default one is exact for a reader without See PII (#844, S3-3). The store answers
        /// every period with the same section, so what differs is the rounding.
        /// </summary>
        [TestMethod]
        public async Task EveryPeriodButTheDefault_IsRounded_WithoutSeePii_OnThePageAndInItsFiles()
        {
            var store = new FakeWebActivityStore();
            await WithHost(store, new string[0], async host =>
            {
                await IsRounded<WebActivityOverview>(host, "overview");
                await IsRounded<WebActivityVisits>(host, "visits");
                await IsRounded<WebActivityPages>(host, "pages");
                await IsRounded<WebActivityJourneys>(host, "journeys");
                await IsRounded<WebActivityGeography>(host, "geography");
                await IsRounded<WebActivitySearch>(host, "search");
                await IsRounded<WebActivityTechnology>(host, "technology");

                async Task<(string Name, string Text)> File(int days, bool seePii)
                {
                    host.Principal = seePii ? PortalTestHost.SignedIn(PortalRoles.SeePii) : PortalTestHost.SignedIn();
                    using (var response = await host.Client.GetAsync("api/WebActivity/export/pages?days=" + days))
                    {
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                        return (response.Content.Headers.ContentDisposition.FileName, await response.Content.ReadAsStringAsync());
                    }
                }

                var rounded = await File(90, seePii: false);
                StringAssert.Contains(rounded.Name, "-rounded", "A file outlives the page, so its name says it.");
                Assert.IsFalse((await File(28, seePii: false)).Name.Contains("-rounded") || (await File(90, seePii: true)).Name.Contains("-rounded"));
                host.Principal = PortalTestHost.SignedIn();
                var pages = JObject.Parse(await host.Client.GetStringAsync("api/WebActivity/pages?days=90"))["topPages"];
                Assert.IsTrue(pages.Any());
                foreach (var page in pages)
                    StringAssert.Contains(rounded.Text, "," + (long)page["pageViews"] + ",", "The file has the figures the page has: " + page["title"]);
            });
        }

        private static async Task IsRounded<T>(PortalTestHost host, string section) where T : WebActivitySection
        {
            async Task<T> Read(int days)
            {
                var json = await host.Client.GetStringAsync("api/WebActivity/" + section + "?days=" + days);
                return JsonConvert.DeserializeObject<T>(json);
            }

            host.Principal = PortalTestHost.SignedIn();
            var exact = await Read(28);
            Assert.IsFalse(exact.Rounded, section + ": 28 days is the default period.");
            foreach (var days in new[] { 7, 90, 180 })
            {
                var rounded = await Read(days);
                Assert.IsTrue(rounded.Rounded, section + ": " + days + " days overlap the default period.");
                Assert.IsTrue(RoundedReports.AssertRounded(exact, rounded) > 0, section + " has figures to round.");
            }

            host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
            Assert.IsFalse((await Read(90)).Rounded, section + ": a reader with See PII is given every period as it is.");
        }

        private static async Task WithHost(FakeWebActivityStore store, IEnumerable<string> cacheKeys, Func<PortalTestHost, Task> test) =>
            await WithHost((IWebActivityStore)store, cacheKeys, test);

        /// <summary>
        /// Runs <paramref name="test"/> against a host over <paramref name="store"/>, with no Web activity section cached before
        /// or after it: a reader without See PII is served from a section cached for every row (MaximumTop), and a test that
        /// leaves one behind would serve the next test's reader from it.
        /// </summary>
        private static async Task WithHost(IWebActivityStore store, IEnumerable<string> cacheKeys, Func<PortalTestHost, Task> test)
        {
            var keys = cacheKeys.ToList();
            ClearWebActivityCache(keys);
            try
            {
                using (var host = new PortalTestHost(
                    new[] { typeof(WebActivityAPIController) },
                    PortalTestHost.SignedIn(),
                    PortalAccessPolicy.Enforcing,
                    _ => new WebActivityAPIController(store, () => new WebActivitySources { Readable = true, WebTraffic = true })))
                {
                    await test(host);
                }
            }
            finally
            {
                ClearWebActivityCache(keys);
            }
        }

        private static void ClearWebActivityCache(IEnumerable<string> keys)
        {
            foreach (var key in keys.Concat(MemoryCache.Default.Select(e => e.Key).Where(k => k.StartsWith("WebActivity::", StringComparison.Ordinal))).ToList())
            {
                MemoryCache.Default.Remove(key);
            }
        }

        /// <summary>One synthetic tenant: every list has rows of five people or more, and rows of one to four.</summary>
        private sealed class FakeWebActivityStore : IWebActivityStore
        {
            private int _overview, _visits, _pages, _journeys, _geography, _search, _technology;

            internal int OverviewCalls => _overview;
            internal int VisitsCalls => _visits;
            internal int PagesCalls => _pages;
            internal int JourneysCalls => _journeys;
            internal int GeographyCalls => _geography;
            internal int SearchCalls => _search;
            internal int TechnologyCalls => _technology;

            private static readonly DateTime Week1 = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
            private static readonly DateTime Week2 = Week1.AddDays(7);

            /// <summary>Sixty people behind every week, both visit depths and all the searches.</summary>
            private static WebActivityPeopleCounts People() => new WebActivityPeopleCounts()
                .Set(WebActivityPeopleCounts.All, 0, 60)
                .Set(WebActivityPeopleCounts.Week, WebActivityPeopleCounts.WeekKey(Week1), 60)
                .Set(WebActivityPeopleCounts.Week, WebActivityPeopleCounts.WeekKey(Week2), 60)
                .Set(WebActivityPeopleCounts.Depth, 0, 60)
                .Set(WebActivityPeopleCounts.Depth, 1, 60)
                .Set(WebActivityPeopleCounts.SearchWeek, WebActivityPeopleCounts.WeekKey(Week1), 10)
                .Set(WebActivityPeopleCounts.SearchWeek, WebActivityPeopleCounts.WeekKey(Week2), 10);

            internal WebActivityOverview Overview { get; } = new WebActivityOverview
            {
                People = People(),
                Kpis = new WebActivityOverviewKpis { PageViews = 1000, Visits = 300, Visitors = 53 },
                TopSites = Sites().Select(s => new WebActivityNamedCount { Name = s.Name, Count = s.PageViews, People = s.Visitors }).ToList(),
                VisitorSegments = new List<WebActivityBucket>
                {
                    new WebActivityBucket { Key = "Daily", Label = "Daily", Count = 30, SharePct = 56.6 },
                    new WebActivityBucket { Key = "Regular", Label = "Regular", Count = 12, SharePct = 22.6 },
                    new WebActivityBucket { Key = "Occasional", Label = "Occasional", Count = 3, SharePct = 5.7 },
                    new WebActivityBucket { Key = "Rare", Label = "Rare", Count = 8, SharePct = 15.1 },
                    new WebActivityBucket { Key = "One-off", Label = "One-off", Count = 0, SharePct = 0 },
                },
            };

            internal WebActivityVisits Visits { get; } = new WebActivityVisits
            {
                People = People(),
                Kpis = new WebActivityVisitKpis { Visits = 300, Visitors = 60 },
                BySite = Sites().Select((s, i) => new WebActivityNamedCount { Name = s.Name, Count = s.Visits, People = s.Visitors, Key = i + 1 }).ToList(),
                ByPage = new List<WebActivityNamedCount>
                {
                    new WebActivityNamedCount { Name = "Home", Count = 250, SharePct = 83.3, People = 40 },
                    new WebActivityNamedCount { Name = "News", Count = 80, SharePct = 26.7, People = 12 },
                    new WebActivityNamedCount { Name = "Grievances", Count = 3, SharePct = 1, People = 2 },
                },
                ByDevice = new List<WebActivityNamedCount>
                {
                    new WebActivityNamedCount { Name = "Desktop", Count = 250, People = 50 },
                    new WebActivityNamedCount { Name = "Phone", Count = 40, People = 8 },
                    new WebActivityNamedCount { Name = "Tablet", Count = 10, People = 2 },
                },
                SiteOverTime = new List<WebActivityStackPoint>
                {
                    new WebActivityStackPoint { WeekStart = Week1, Name = "Contoso Intranet", Count = 400, Key = 1 },
                    new WebActivityStackPoint { WeekStart = Week1, Name = "Contoso Legal", Count = 30, Key = 3 },
                    new WebActivityStackPoint { WeekStart = Week1, Name = "Contoso HR", Count = 70, Key = 2 },
                },
            };

            internal WebActivityPages Pages { get; } = new WebActivityPages
            {
                People = People(),
                Kpis = new WebActivityPageKpis { PageViews = 1000, UniquePageViews = 600 },
                TopPages = new List<WebActivityPageRow>
                {
                    Page("Home", 500, people: 40),
                    Page("News", 200, people: 12),
                    Page("HR policies", 60, people: 6),
                    Page("Grievances", 9, people: 2),
                },
                SlowestPages = new List<WebActivityPageRow>
                {
                    Page("Expenses", 40, people: 9),
                    Page("Archive", 7, people: 3),
                    Page("Forms", 30, people: 7),
                },
                QuietPages = new List<WebActivityPageRow> { Page("Quiet", 2, people: 2), Page("Older quiet", 1, people: 1) },
                BySite = Sites(),
            };

            internal WebActivityJourneys Journeys { get; } = new WebActivityJourneys
            {
                People = People(),
                Kpis = new WebActivityJourneyKpis { Visits = 300, Clicks = 20 },
                EntryPages = new List<WebActivityPageRow>
                {
                    Page("Home", 300, people: 30),
                    Page("News", 40, people: 8),
                    Page("Grievances", 3, people: 2),
                },
                ExitPages = new List<WebActivityPageRow>
                {
                    Page("Home", 100, people: 25),
                    Page("HR policies", 50, people: 20),
                    Page("Grievances", 2, people: 1),
                },
                BouncePages = new List<WebActivityPageRow> { Page("News", 40, people: 8), Page("Grievances", 3, people: 2) },
                Transitions = new List<WebActivityTransitionRow>
                {
                    Step("Home", "News", 60, 60, people: 20),
                    Step("Home", "HR policies", 30, 30, people: 7),
                    Step("Home", "Grievances", 10, 10, people: 1),
                    Step("News", "Home", 15, 60, people: 9),
                    Step("News", "HR policies", 10, 40, people: 6),
                },
                Flows = new List<WebActivityFlowRow>
                {
                    Flow("Home", "Home", 120, 40, people: 50),
                    Flow("Home", "News", 60, 20, people: 10),
                    Flow("News", "News", 30, 10, people: 6),
                    Flow("Home", "Grievances", 4, 1.33, people: 2),
                },
                FlowsCoveragePct = 71.33,
                Depth = new List<WebActivityBucket>
                {
                    new WebActivityBucket { Key = "1 page", Label = "1 page", Count = 200 },
                    new WebActivityBucket { Key = "2 pages", Label = "2 pages", Count = 100 },
                },
                ClickedElements = new List<WebActivityNamedCount>
                {
                    new WebActivityNamedCount { Name = "Book a desk", Count = 12, SharePct = 60, People = 9 },
                    new WebActivityNamedCount { Name = "Search", Count = 6, SharePct = 30, People = 5 },
                    new WebActivityNamedCount { Name = "Report a colleague", Count = 2, SharePct = 10, People = 1 },
                },
            };

            internal WebActivityGeography Geography { get; } = new WebActivityGeography
            {
                People = People(),
                Kpis = new WebActivityGeographyKpis { Visits = 300, Visitors = 60, Countries = 3, Cities = 4, Provinces = 3, CountryPageViews = 529 },
                Countries = new List<WebActivityPlaceRow>
                {
                    new WebActivityPlaceRow { Name = "United Kingdom", PageViews = 400, Visits = 120, Visitors = 40 },
                    new WebActivityPlaceRow { Name = "Spain", PageViews = 120, Visits = 30, Visitors = 12 },
                    new WebActivityPlaceRow { Name = "Portugal", PageViews = 9, Visits = 2, Visitors = 1 },
                },
                Cities = new List<WebActivityPlaceRow>
                {
                    new WebActivityPlaceRow { Name = "London", Country = "United Kingdom", PageViews = 300, Visits = 90, Visitors = 30 },
                    new WebActivityPlaceRow { Name = "Madrid", Country = "Spain", PageViews = 80, Visits = 20, Visitors = 8 },
                    new WebActivityPlaceRow { Name = "Θεσσαλονίκη", Country = "Greece", PageViews = 15, Visits = 3, Visitors = 2 },
                    new WebActivityPlaceRow { Name = "Lisbon", Country = "Portugal", PageViews = 9, Visits = 2, Visitors = 1 },
                },
                Provinces = new List<WebActivityPlaceRow>
                {
                    new WebActivityPlaceRow { Name = "England", Country = "United Kingdom", PageViews = 380, Visits = 110, Visitors = 35 },
                    new WebActivityPlaceRow { Name = "Comunidad de Madrid", Country = "Spain", PageViews = 80, Visits = 20, Visitors = 8 },
                    new WebActivityPlaceRow { Name = "Attica", Country = "Greece", PageViews = 15, Visits = 3, Visitors = 2 },
                },
                CountryOverTime = new List<WebActivityStackPoint>
                {
                    new WebActivityStackPoint { WeekStart = Week1, Name = "United Kingdom", Count = 200 },
                    new WebActivityStackPoint { WeekStart = Week1, Name = "Spain", Count = 60 },
                    new WebActivityStackPoint { WeekStart = Week1, Name = "Portugal", Count = 5 },
                    new WebActivityStackPoint { WeekStart = Week2, Name = "United Kingdom", Count = 200 },
                    new WebActivityStackPoint { WeekStart = Week2, Name = "(unknown country)", Count = 3 },
                },
            };

            internal WebActivitySearch Search { get; } = new WebActivitySearch
            {
                People = People(),
                Kpis = new WebActivitySearchKpis { Searches = 17, Terms = 3, Searchers = 10 },
                TopTerms = new List<WebActivitySearchTermRow>
                {
                    new WebActivitySearchTermRow { Term = "payroll form", Searches = 12, Searchers = 9 },
                    new WebActivitySearchTermRow { Term = "Alex Contoso", Searches = 2, Searchers = 1 },
                },
                DeadEndTerms = new List<WebActivitySearchTermRow>
                {
                    new WebActivitySearchTermRow { Term = "parental leave", Searches = 3, DeadEnds = 3, DeadEndPct = 100 },
                },
                Trend = new List<WebActivityTrendPoint>
                {
                    new WebActivityTrendPoint { WeekStart = Week1, Searches = 9 },
                    new WebActivityTrendPoint { WeekStart = Week2, Searches = 8 },
                },
                BySite = new List<WebActivityNamedCount> { new WebActivityNamedCount { Name = "Contoso HR", Count = 17 } },
            };

            internal WebActivityTechnology Technology { get; } = new WebActivityTechnology
            {
                People = People(),
                Kpis = new WebActivityTechnologyKpis { Browsers = 3, PageViews = 1000 },
                Browsers = new List<WebActivityPlatformRow>
                {
                    new WebActivityPlatformRow { Name = "Edge", PageViews = 800, Visits = 240, Visitors = 50 },
                    new WebActivityPlatformRow { Name = "Chrome", PageViews = 190, Visits = 55, Visitors = 9 },
                    new WebActivityPlatformRow { Name = "Firefox", PageViews = 10, Visits = 5, Visitors = 1 },
                },
                Devices = new List<WebActivityPlatformRow>
                {
                    new WebActivityPlatformRow { Name = "Desktop", PageViews = 900, Visits = 250, Visitors = 50 },
                    new WebActivityPlatformRow { Name = "Phone", PageViews = 90, Visits = 40, Visitors = 8 },
                    new WebActivityPlatformRow { Name = "Tablet", PageViews = 10, Visits = 10, Visitors = 2 },
                },
                DeviceOverTime = new List<WebActivityStackPoint>
                {
                    new WebActivityStackPoint { WeekStart = Week1, Name = "Desktop", Count = 450 },
                    new WebActivityStackPoint { WeekStart = Week1, Name = "Phone", Count = 45 },
                    new WebActivityStackPoint { WeekStart = Week1, Name = "Tablet", Count = 5 },
                },
                Detail = new List<WebActivityTechnologyDetailRow>
                {
                    Detail("Edge", "London", 25),
                    Detail("Chrome", "London", 9),
                    Detail("Chrome", "Madrid", 8),
                    Detail("Safari", "London", 6),
                    Detail("Firefox", "Lisbon", 1),
                },
            };

            private static List<WebActivitySiteRow> Sites() => new List<WebActivitySiteRow>
            {
                new WebActivitySiteRow { Name = "Contoso Intranet", Url = "https://contoso.sharepoint.com/sites/intranet", PageViews = 800, Visits = 250, Visitors = 50 },
                new WebActivitySiteRow { Name = "Contoso HR", Url = "https://contoso.sharepoint.com/sites/hr", PageViews = 150, Visits = 40, Visitors = 7 },
                new WebActivitySiteRow { Name = "Contoso Legal", Url = "https://contoso.sharepoint.com/sites/legal", PageViews = 50, Visits = 10, Visitors = 3 },
            };

            private static WebActivityPageRow Page(string title, long views, int people) => new WebActivityPageRow
            {
                Title = title,
                Url = PageUrl(title),
                Site = "Contoso Intranet",
                PageViews = views,
                UniquePageViews = views / 2,
                Entries = views,
                Exits = views / 3,
                Bounces = views / 4,
                People = people,
            };

            private static WebActivityTransitionRow Step(string from, string to, long count, double share, int people) => new WebActivityTransitionRow
            {
                FromTitle = from,
                FromUrl = PageUrl(from),
                ToTitle = to,
                ToUrl = PageUrl(to),
                Count = count,
                SharePct = share,
                People = people,
            };

            private static WebActivityFlowRow Flow(string start, string end, long visits, double share, int people) => new WebActivityFlowRow
            {
                StartTitle = start,
                StartUrl = PageUrl(start),
                EndTitle = end,
                EndUrl = PageUrl(end),
                Visits = visits,
                SharePct = share,
                EndedWhereItStarted = start == end,
                People = people,
            };

            private static WebActivityTechnologyDetailRow Detail(string browser, string city, int visitors) => new WebActivityTechnologyDetailRow
            {
                Browser = browser,
                Device = "Desktop",
                OperatingSystem = "Windows",
                City = city,
                Visits = visitors * 3,
                Visitors = visitors,
                PageViews = visitors * 10,
            };

            public Task<WebActivityCollectionStatus> GetCollectionStatusAsync() =>
                Task.FromResult(new WebActivityCollectionStatus { Readable = true, LastHitUtc = DateTime.UtcNow });

            public Task<Tuple<bool, bool>> GetOptionalFeatureUseAsync() => Task.FromResult(Tuple.Create(true, true));

            public Task<WebActivityOverview> GetOverviewAsync(WebActivityQuery query, WebActivitySources sources)
            {
                Interlocked.Increment(ref _overview);
                return Task.FromResult(Overview);
            }

            public Task<WebActivityVisits> GetVisitsAsync(WebActivityQuery query)
            {
                Interlocked.Increment(ref _visits);
                return Task.FromResult(Visits);
            }

            public Task<WebActivityPages> GetPagesAsync(WebActivityQuery query)
            {
                Interlocked.Increment(ref _pages);
                return Task.FromResult(Pages);
            }

            public Task<WebActivityJourneys> GetJourneysAsync(WebActivityQuery query)
            {
                Interlocked.Increment(ref _journeys);
                return Task.FromResult(Journeys);
            }

            public Task<WebActivityGeography> GetGeographyAsync(WebActivityQuery query)
            {
                Interlocked.Increment(ref _geography);
                return Task.FromResult(Geography);
            }

            public Task<WebActivitySearch> GetSearchAsync(WebActivityQuery query)
            {
                Interlocked.Increment(ref _search);
                return Task.FromResult(Search);
            }

            public Task<WebActivityTechnology> GetTechnologyAsync(WebActivityQuery query)
            {
                Interlocked.Increment(ref _technology);
                return Task.FromResult(Technology);
            }
        }
    }
}
