using Common.Entities;
using Common.Entities.Entities.WebTraffic;
using Common.Entities.SpoWebActivity;
using Common.Entities.UserFilters;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity.Migrations;
using System.Linq;
using System.Threading.Tasks;
using Configuration = Common.Entities.Migrations.Configuration;

namespace Tests.UnitTests
{
    /// <summary>
    /// Runs every SharePoint web-activity query against a real, throwaway SQL Server database.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The store executes hand-written SQL, so a typo, a wrong column name, or a result type EF
    /// cannot materialise is invisible to the compiler and only appears when an admin opens the
    /// page. This test exists to make that failure happen in CI instead - and it covers more than
    /// smoke: <c>Database.SqlQuery&lt;T&gt;</c> reads each column with a TYPED getter, so a
    /// <c>COUNT(*)</c> (int) landing in a <c>long</c> property throws at runtime.
    /// </para>
    /// <para>
    /// It also pins the definitions the page's credibility rests on, each of which is easy to get
    /// quietly wrong:
    /// </para>
    /// <list type="number">
    /// <item>A bounce is a visit with exactly ONE page view, not a visit with a short dwell time.</item>
    /// <item>Unique page views count a page once per VISIT, so a refresh inflates page views but not
    /// unique page views.</item>
    /// <item>A page-to-page step never counts a move to the same page, or a refresh dominates the
    /// journey table.</item>
    /// <item>A search is a dead end only when no page view follows it outside the grace window - the
    /// search results page is itself a page view.</item>
    /// </list>
    /// </remarks>
    [TestClass]
    [TestCategory("SqlIntegration")]
    public class WebActivitySqlIntegrationTests
    {
        private static ScratchDatabase _database;
        private static string ConnectionString => _database.ConnectionString;

        /// <summary>
        /// "Καλημέρα κόσμε" on a genuinely Unicode column.
        /// </summary>
        /// <remarks>
        /// Deliberately a PAGE TITLE and a URL, not a user principal name. <c>dbo.users.user_name</c>
        /// is <c>varchar(250)</c> because Entra restricts a UPN to ASCII, so a non-Latin value there
        /// would be corrupted at rest and a test asserting it round-trips would be asserting a bug.
        /// <c>page_titles.title</c> and <c>urls.full_url</c> are <c>nvarchar</c>, so this crosses a
        /// real encoding boundary - and SharePoint page names genuinely are non-Latin in plenty of
        /// tenants.
        /// </remarks>
        private const string GreekTitle = "\u039A\u03B1\u03BB\u03B7\u03BC\u03AD\u03C1\u03B1 \u03BA\u03CC\u03C3\u03BC\u03B5";

        private static DateTime Today => DateTime.UtcNow.Date;

        /// <summary>
        /// The day the seeded traffic happens on: a weekday, and inside the reporting window.
        /// </summary>
        /// <remarks>
        /// Pinned to a weekday because the out-of-hours measure treats the weekend as out of hours.
        /// Seeding on "today minus four days" would make the expected value depend on which day the
        /// test happened to run.
        /// </remarks>
        private static DateTime TrafficDay
        {
            get
            {
                var day = Today.AddDays(-4);
                while (day.DayOfWeek == DayOfWeek.Saturday || day.DayOfWeek == DayOfWeek.Sunday)
                {
                    day = day.AddDays(-1);
                }

                return day;
            }
        }

        private static int _homeUrlId, _newsUrlId, _policyUrlId, _greekUrlId, _quietUrlId, _slowUrlId;

        private const string SiteUrl = "https://contoso.sharepoint.com/sites/intranet";

        /// <summary>
        /// The home page's exact URL.
        /// </summary>
        /// <remarks>
        /// Matched exactly rather than by suffix. The Greek site page is also called
        /// <c>Home.aspx</c> - it just lives in a different folder - so an <c>EndsWith</c> match
        /// silently selects two rows, which is how this test first failed.
        /// </remarks>
        private const string HomeUrl = SiteUrl + "/SitePages/Home.aspx";

        private const string NewsUrl = SiteUrl + "/SitePages/News.aspx";
        private const string PolicyUrl = SiteUrl + "/SitePages/HR-policies.aspx";
        private const string QuietUrl = SiteUrl + "/SitePages/Archive-2019.aspx";
        private const string SlowUrl = SiteUrl + "/SitePages/Expenses.aspx";

        [ClassInitialize]
        public static void CreateMigratedDatabase(TestContext context)
        {
            _database = ScratchDatabase.Create("WebActivityIntegration");

            // The full migration chain, so the queries run against the schema customers actually get
            // rather than a hand-built subset that could omit the very column a query needs.
            var migrationConfig = new Configuration
            {
                TargetDatabase = new System.Data.Entity.Infrastructure.DbConnectionInfo(
                    ConnectionString, "Microsoft.Data.SqlClient"),
            };
            new DbMigrator(migrationConfig).Update();

            Seed();
        }

        [ClassCleanup]
        public static void DropDatabase()
        {
            _database?.Dispose();
        }

        private static SqlWebActivityStore NewStore() =>
            new SqlWebActivityStore(new ConnectionStringAnalyticsDbContextFactory(ConnectionString));

        private static object Scalar(string sql)
        {
            using (var connection = new SqlConnection(ConnectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = sql;
                command.CommandTimeout = 0;
                return command.ExecuteScalar();
            }
        }

        private static WebActivityQuery NewQuery(int days = 28) =>
            WebActivityQuery.Create(days, DateTime.UtcNow);

        #region Seeding

        /// <summary>
        /// A tiny but deliberately awkward intranet.
        /// </summary>
        /// <remarks>
        /// <para>Six visits, chosen so every measure on the page has something non-trivial to find:</para>
        /// <list type="bullet">
        /// <item>a three-page visit that ends on the policy page;</item>
        /// <item>a two-page visit that refreshes the home page, so total and unique page views differ
        /// and a same-page step exists to be excluded from the journey table;</item>
        /// <item>two single-page bounces, one of them on a mobile device;</item>
        /// <item>a visit that searches and then keeps browsing;</item>
        /// <item>a visit that searches and stops, which is both the dead end and a third bounce.</item>
        /// </list>
        /// </remarks>
        private static void Seed()
        {
            using (var db = new AnalyticsEntitiesContext(ConnectionString, true, false))
            {
                // UPNs are ASCII by Entra policy - the Unicode samples are on the page title and URL.
                var ada = new User { UserPrincipalName = "ada@contoso.com", AccountEnabled = true };
                var grace = new User { UserPrincipalName = "grace@contoso.com", AccountEnabled = true };
                var alan = new User { UserPrincipalName = "alan@contoso.com", AccountEnabled = true };
                var absent = new User { UserPrincipalName = "katherine@contoso.com", AccountEnabled = true };
                db.users.AddRange(new[] { ada, grace, alan, absent });

                var site = new Site { UrlBase = SiteUrl, SiteId = Guid.NewGuid().ToString() };
                db.sites.Add(site);
                db.SaveChanges();

                var web = new Web { url_base = site.UrlBase, title = "Contoso intranet", site = site, site_id = site.ID };
                db.webs.Add(web);

                var edge = new Browser { browser_name = "Edge 129.0" };
                var chrome = new Browser { browser_name = "Chrome 129.0" };
                db.browsers.AddRange(new[] { edge, chrome });

                var workstation = new Device { device_name = "Workstation" };
                var iphone = new Device { device_name = "iPhone" };
                db.devices.AddRange(new[] { workstation, iphone });

                var windows = new Common.Entities.OperatingSystem { os_name = "Windows 11" };
                var ios = new Common.Entities.OperatingSystem { os_name = "iOS 18" };
                db.operating_systems.AddRange(new[] { windows, ios });

                var uk = new Country { country_name = "United Kingdom" };
                var london = new City { city_name = "London" };
                var england = new Province { province_name = "England" };
                db.countries.Add(uk);
                db.cities.Add(london);
                db.provinces.Add(england);

                db.SaveChanges();

                _homeUrlId = AddPage(db, HomeUrl, "Contoso intranet - Home");
                _newsUrlId = AddPage(db, NewsUrl, "Contoso news");
                _policyUrlId = AddPage(db, PolicyUrl, "HR policies");
                _greekUrlId = AddPage(db, SiteUrl + "/SitePages/" + GreekTitle + "/Home.aspx", GreekTitle);
                _quietUrlId = AddPage(db, QuietUrl, "Archive 2019");
                _slowUrlId = AddPage(db, SlowUrl, "Expenses claim form");
                db.SaveChanges();

                var context = new SeedContext
                {
                    Db = db,
                    Web = web,
                    Browser = edge,
                    MobileBrowser = chrome,
                    Device = workstation,
                    MobileDevice = iphone,
                    Os = windows,
                    MobileOs = ios,
                    Country = uk,
                    City = london,
                    Province = england,
                };

                // Visit 1: Home -> News -> HR policies. Ends on the policy page.
                var deep = NewSession(db, ada, "s-deep");
                AddHit(context, deep, _homeUrlId, TrafficDay.AddHours(9), 20, 0.8);
                AddHit(context, deep, _newsUrlId, TrafficDay.AddHours(9).AddMinutes(1), 60, 0.9);
                AddHit(context, deep, _policyUrlId, TrafficDay.AddHours(9).AddMinutes(3), 120, 1.4);

                // Visit 2: Home, refreshed, then the Greek page. The refresh is why total and unique
                // page views must differ, and why a same-page step must be excluded from journeys.
                var refreshed = NewSession(db, grace, "s-refresh");
                AddHit(context, refreshed, _homeUrlId, TrafficDay.AddHours(10), 15, 0.7);
                AddHit(context, refreshed, _homeUrlId, TrafficDay.AddHours(10).AddMinutes(1), 15, 0.7);
                AddHit(context, refreshed, _greekUrlId, TrafficDay.AddHours(10).AddMinutes(2), 45, 1.0);

                // Visits 3 and 4: single-page bounces, one from a phone.
                var bounce = NewSession(db, alan, "s-bounce");
                AddHit(context, bounce, _homeUrlId, TrafficDay.AddHours(11), 8, 0.6);

                var mobileBounce = NewSession(db, alan, "s-mobile");
                AddHit(context, mobileBounce, _slowUrlId, TrafficDay.AddHours(12), 200, 6.5, mobile: true);

                // Visit 5: searched, then kept going. Well outside the dead-end grace window.
                var searched = NewSession(db, ada, "s-search");
                AddHit(context, searched, _homeUrlId, TrafficDay.AddHours(13), 10, 0.7);
                AddHit(context, searched, _policyUrlId, TrafficDay.AddHours(13).AddMinutes(5), 90, 1.3);

                // Visit 6: searched and stopped. The search results page view lands INSIDE the grace
                // window, which is exactly the case a naive "was there a later hit?" test gets wrong.
                var deadEnd = NewSession(db, grace, "s-deadend");
                AddHit(context, deadEnd, _quietUrlId, TrafficDay.AddHours(14), 12, 0.9, withoutCountry: true);

                db.SaveChanges();

                var policyTerm = new SearchTerm { search_term = "holiday policy" };
                var missingTerm = new SearchTerm { search_term = "car parking permit" };
                db.search_terms.AddRange(new[] { policyTerm, missingTerm });
                db.SaveChanges();

                db.searches.Add(new Search
                {
                    session = searched,
                    search_term = policyTerm,
                    DateTime = TrafficDay.AddHours(13).AddMinutes(1),
                });

                db.searches.Add(new Search
                {
                    session = deadEnd,
                    search_term = missingTerm,
                    DateTime = TrafficDay.AddHours(14).AddSeconds(-5),
                });

                db.SaveChanges();

                // One element click, on the home page's first view.
                var firstHomeHit = db.hits
                    .Where(h => h.url.ID == _homeUrlId)
                    .OrderBy(h => h.hit_timestamp)
                    .First();

                db.Clicks.Add(new Clicks
                {
                    UrlId = _homeUrlId,
                    HitID = firstHomeHit.ID,
                    Title = new ClickedElementTitle { Name = "Book annual leave" },
                    TimeStamp = TrafficDay.AddHours(9).AddSeconds(5),
                });

                db.SaveChanges();
            }
        }

        private sealed class SeedContext
        {
            public AnalyticsEntitiesContext Db;
            public Web Web;
            public Browser Browser, MobileBrowser;
            public Device Device, MobileDevice;
            public Common.Entities.OperatingSystem Os, MobileOs;
            public Country Country;
            public City City;
            public Province Province;
        }

        /// <summary>Adds a page and its title, keeping the two ids paired for <see cref="AddHit"/>.</summary>
        private static readonly Dictionary<int, PageTitle> Titles = new Dictionary<int, PageTitle>();

        private static int AddPage(AnalyticsEntitiesContext db, string url, string title)
        {
            var page = new Url { FullUrl = url };
            var pageTitle = new PageTitle { title = title };
            db.urls.Add(page);
            db.page_titles.Add(pageTitle);
            db.SaveChanges();
            Titles[page.ID] = pageTitle;
            return page.ID;
        }

        private static UserSession NewSession(AnalyticsEntitiesContext db, User user, string id)
        {
            var session = new UserSession { ai_session_id = id, user = user };
            db.sessions.Add(session);
            db.SaveChanges();
            return session;
        }

        private static void AddHit(
            SeedContext context,
            UserSession session,
            int urlId,
            DateTime when,
            double seconds,
            double load,
            bool mobile = false,
            bool withoutCountry = false)
        {
            var db = context.Db;

            db.hits.Add(new Hit
            {
                url = db.urls.Single(u => u.ID == urlId),
                page_title = Titles[urlId],
                web = context.Web,
                session = session,
                hit_timestamp = when,
                seconds_on_page = seconds,
                page_load_time = load,
                page_request_id = Guid.NewGuid(),
                agent = mobile ? context.MobileBrowser : context.Browser,
                device = mobile ? context.MobileDevice : context.Device,
                os = mobile ? context.MobileOs : context.Os,
                // One seeded page view resolves to a city but NOT a country. Geo-IP genuinely does
                // this, and it is the case that tells a per-attribute denominator apart from a single
                // "located" total - without it the fixture cannot detect that regression.
                country = withoutCountry ? null : context.Country,
                city = context.City,
                location_province = context.Province,
            });
        }

        #endregion

        #region Tests

        /// <summary>
        /// Once for the rows a reader asks for, and once for the section a reader without See PII is floored from, which also
        /// counts the people behind its figures (#844) - those counts run for nobody else.
        /// </summary>
        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task EverySectionRunsAgainstTheRealSchemaWithoutError(bool forFloor)
        {
            var store = NewStore();
            var query = forFloor ? NewQuery().ForFloor() : NewQuery();
            var sources = new WebActivitySources { WebTraffic = true, UserMetadata = true, AppInsightsConfigured = true };

            var sections = new List<Common.Entities.SpoWebActivity.WebActivitySection>
            {
                await store.GetOverviewAsync(query, sources),
                await store.GetVisitsAsync(query),
                await store.GetPagesAsync(query),
                await store.GetJourneysAsync(query),
                await store.GetGeographyAsync(query),
                await store.GetSearchAsync(query),
                await store.GetTechnologyAsync(query),
            };

            var failures = sections
                .SelectMany(s => s.Queries)
                .Where(q => q.Error != null)
                .Select(q => q.Key + ": " + q.Error)
                .ToList();

            Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures));

            Assert.AreEqual(forFloor ? sections.Count : 0, sections.SelectMany(s => s.Queries).Count(q => q.Key.EndsWith("-people", StringComparison.Ordinal)));

            // Every section must also publish its SQL, or the "show me the query" popover the page
            // relies on to be checkable is empty.
            foreach (var section in sections)
            {
                Assert.IsTrue(section.Queries.Count > 0);
                foreach (var info in section.Queries)
                {
                    Assert.IsFalse(string.IsNullOrWhiteSpace(info.Sql), info.Key);
                    StringAssert.Contains(info.Sql, "DECLARE @from", info.Key);
                }
            }
        }

        [TestMethod]
        public async Task Overview_CountsVisitsVisitorsAndBouncesFromTheSeededTraffic()
        {
            var overview = await NewStore().GetOverviewAsync(
                NewQuery(), new WebActivitySources { WebTraffic = true, UserMetadata = true });

            var kpis = overview.Kpis;

            Assert.AreEqual(6, kpis.Visits);
            Assert.AreEqual(11, kpis.PageViews);
            Assert.AreEqual(3, kpis.Visitors, "The fourth user never visited.");
            Assert.AreEqual(4, kpis.KnownUsers, "Reach is measured against the whole enabled directory.");
            Assert.AreEqual(6, kpis.UniquePages);
            Assert.AreEqual(1, kpis.Sites);

            // The refreshed home page is one unique page view but two page views.
            Assert.AreEqual(10, kpis.UniquePageViews);

            // Three of six visits saw exactly one page.
            Assert.AreEqual(3, overview.VisitDepth.Single(b => b.Key == "1 page").Count);
            Assert.AreEqual(50.0, kpis.BouncePct.Value, 0.01);
            Assert.AreEqual(11.0 / 6, kpis.PagesPerVisit, 0.01);

            Assert.IsTrue(kpis.AverageLoadSeconds > 0);
            Assert.IsTrue(kpis.AverageSecondsOnPage > 0);

            // One of the eleven page views came from a phone, and every page view has a device.
            Assert.AreEqual(100.0 / 11, kpis.MobilePageViewPct.Value, 0.01);

            // Reach is the ENABLED directory visitors over the enabled directory, so it can never
            // exceed 100% even when someone who visited has since been disabled.
            Assert.AreEqual(75.0, kpis.ReachPct.Value, 0.01);
            Assert.IsTrue(kpis.DirectoryImported);

            Assert.IsTrue(overview.Judgements.Count > 0);
            Assert.IsTrue(overview.Heatmap.Sum(c => c.Visits) == 6,
                "Visits are counted where they STARTED, so the heatmap cells sum to the visit total.");
        }

        [TestMethod]
        public async Task Pages_SeparateTotalFromUniqueViewsAndRankEntriesAndBounces()
        {
            var pages = await NewStore().GetPagesAsync(NewQuery());

            var home = pages.TopPages.Single(p => p.Url == HomeUrl);
            Assert.AreEqual(5, home.PageViews, "Four visits started here, one of which refreshed.");
            Assert.AreEqual(4, home.UniquePageViews, "A refresh does not make a second unique page view.");
            Assert.AreEqual(4, home.Entries);
            Assert.AreEqual(1, home.Bounces);
            Assert.AreEqual(25.0, home.BouncePct.Value, 0.01);

            // The Unicode page title must survive the round trip through nvarchar.
            Assert.IsTrue(pages.TopPages.Any(p => p.Title == GreekTitle),
                "A non-Latin page title must render, not arrive as question marks.");

            Assert.AreEqual(11, pages.Kpis.PageViews);
            Assert.AreEqual(10, pages.Kpis.UniquePageViews);

            var quiet = pages.QuietPages.Select(p => p.Url).ToList();
            Assert.IsTrue(quiet.Contains(QuietUrl), "A page viewed once belongs on the pruning list.");
            Assert.IsFalse(quiet.Contains(HomeUrl), "The busiest page must never appear on the pruning list.");

            Assert.AreEqual(1, pages.BySite.Count);
            Assert.AreEqual(11, pages.BySite[0].PageViews);
            Assert.AreEqual(10, pages.BySite[0].UniquePageViews);
        }

        [TestMethod]
        public async Task Journeys_ExcludeSamePageStepsAndRankEntryAndExitPages()
        {
            var journeys = await NewStore().GetJourneysAsync(NewQuery());

            Assert.AreEqual(6, journeys.Kpis.Visits);
            Assert.AreEqual(3, journeys.Kpis.Bounces);
            Assert.AreEqual(1, journeys.Kpis.Clicks);
            Assert.IsTrue(journeys.Kpis.AverageVisitSeconds.HasValue);

            var entry = journeys.EntryPages.Single(p => p.Url == HomeUrl);
            Assert.AreEqual(4, entry.Entries);

            var exits = journeys.ExitPages.ToDictionary(p => p.Url, p => p.Exits);
            Assert.AreEqual(2, exits[PolicyUrl], "Two visits ended on the policy page.");

            // The refreshed home page produced a Home -> Home step. If it were counted, a refresh
            // would out-rank every real route on a busy intranet.
            Assert.IsFalse(journeys.Transitions.Any(t => t.FromUrl == t.ToUrl),
                "A step to the same page is a refresh, not a journey.");

            var homeToNews = journeys.Transitions.Single(t => t.FromUrl == HomeUrl && t.ToUrl == NewsUrl);
            Assert.AreEqual(1, homeToNews.Count);

            // Shares are of the steps OUT of the From page, so they answer "where do people go from
            // here?" rather than "what fraction of all journeys is this?".
            var fromHome = journeys.Transitions.Where(t => t.FromUrl == HomeUrl).Sum(t => t.SharePct);
            Assert.AreEqual(100, fromHome, 0.01);
        }

        [TestMethod]
        public void Journeys_TransitionsUsesHashJoinsForEndpointTitles()
        {
            StringAssert.Contains(WebActivitySql.Transitions,
                "LEFT HASH JOIN #journey_pages AS ft ON ft.url_id = s.FromUrlId");
            StringAssert.Contains(WebActivitySql.Transitions,
                "LEFT HASH JOIN #journey_pages AS tt ON tt.url_id = s.ToUrlId");
        }

        [TestMethod]
        public async Task Journeys_TopStepUsesAllOutgoingStepsAndTheLatestTitlesInScope()
        {
            var week = WebActivityQuery.Create(7, new DateTime(2021, 1, 7, 12, 0, 0, DateTimeKind.Utc), top: 1);
            int adaId;
            using (var db = new AnalyticsEntitiesContext(ConnectionString, true, false))
            {
                var ada = db.users.Single(u => u.UserPrincipalName == "ada@contoso.com");
                adaId = ada.ID;
                var grace = db.users.Single(u => u.UserPrincipalName == "grace@contoso.com");
                var home = db.urls.Find(_homeUrlId);
                var news = db.urls.Find(_newsUrlId);
                var homeTitle = db.page_titles.Find(Titles[_homeUrlId].ID);
                var newsTitle = db.page_titles.Find(Titles[_newsUrlId].ID);
                var renamed = db.page_titles.Find(Titles[_greekUrlId].ID);

                void View(UserSession visit, Url page, DateTime when, PageTitle title = null)
                {
                    db.hits.Add(new Hit
                    {
                        session = visit, url = page, hit_timestamp = when, page_title = title, page_request_id = Guid.NewGuid(),
                    });
                    db.SaveChanges(); // Fix the id order when timestamps tie.
                }

                var day = week.FromUtc;
                var first = NewSession(db, ada, "s-steps-first");
                View(first, home, day, homeTitle);
                View(first, news, day);
                var second = NewSession(db, ada, "s-steps-second");
                View(second, home, day.AddHours(1));
                View(second, db.urls.Find(_policyUrlId), day.AddHours(2));
                var third = NewSession(db, grace, "s-steps-third");
                View(third, home, day.AddHours(3));
                View(third, news, day.AddHours(4), newsTitle);
                View(null, home, day.AddHours(5), renamed);
                View(null, news, day.AddHours(6));
                View(first, home, week.ToExclusiveUtc, newsTitle);
            }

            var store = NewStore();
            var all = (await store.GetJourneysAsync(week)).Transitions.Single();
            Assert.AreEqual(2, all.Count, "A pair of views without a visit is not a step.");
            Assert.AreEqual(2, all.People);
            Assert.AreEqual(200.0 / 3, all.SharePct, 1e-9, "The other destination still counts outside TOP.");
            Assert.AreEqual(GreekTitle, all.FromTitle, "A later view without a visit can still supply a title.");
            Assert.AreEqual("Contoso news", all.ToTitle);

            var adaOnly = week.WithUserScope(ReportUserScope.ForUsers(new[] { adaId }));
            var scoped = (await store.GetJourneysAsync(adaOnly)).Transitions.Single();
            Assert.AreEqual(HomeUrl, scoped.FromUrl);
            Assert.AreEqual(NewsUrl, scoped.ToUrl, "Equal counts break on destination id.");
            Assert.AreEqual(1, scoped.People);
            Assert.AreEqual(50.0, scoped.SharePct, 1e-9);
            Assert.AreEqual("Contoso intranet - Home", scoped.FromTitle);
            Assert.AreEqual(NewsUrl, scoped.ToTitle, "Only the excluded visit supplied a title for News.");
        }

        [TestMethod]
        public void Journeys_FlowsPreaggregateVisitCountsAndShareTotal()
        {
            StringAssert.Contains(WebActivitySql.StartEndFlows, "VisitCounts AS (");
            StringAssert.Contains(WebActivitySql.StartEndFlows, "GROUP BY h.session_id");
            StringAssert.Contains(WebActivitySql.StartEndFlows, "SUM(COUNT_BIG(*)) OVER ()");
            StringAssert.Contains(WebActivitySql.StartEndFlows, "NULLIF(fl.TotalVisits, 0)");
            Assert.IsFalse(WebActivitySql.StartEndFlows.Contains("(SELECT SUM(f2.Visits) FROM Flows AS f2)"));
        }

        /// <summary>
        /// The average visit length is over the visits that reported a dwell time (#851, R7-6). A visit none of whose pages
        /// reported one is unmeasured, and counting it in the denominator shortened the average as if it took no time.
        /// </summary>
        /// <remarks>
        /// Seeded in March and April 2020, years before the fixture's traffic, and read through windows that cover only
        /// those weeks, so no other test sees these visits and these figures see no other test's.
        /// </remarks>
        [TestMethod]
        public async Task Journeys_AverageVisitLength_IsOverTheVisitsWithAMeasuredDwellTime()
        {
            var measuredDay = new DateTime(2020, 3, 10, 9, 0, 0, DateTimeKind.Utc);
            var unmeasuredDay = new DateTime(2020, 4, 7, 9, 0, 0, DateTimeKind.Utc);

            using (var db = new AnalyticsEntitiesContext(ConnectionString, true, false))
            {
                var ada = db.users.Single(u => u.UserPrincipalName == "ada@contoso.com");
                var home = db.urls.Single(u => u.ID == _homeUrlId);
                var news = db.urls.Single(u => u.ID == _newsUrlId);

                void Visit(string id, DateTime start, params (Url Page, double? Seconds)[] pages)
                {
                    var session = NewSession(db, ada, id);
                    for (var i = 0; i < pages.Length; i++)
                    {
                        db.hits.Add(new Hit
                        {
                            url = pages[i].Page,
                            session = session,
                            hit_timestamp = start.AddMinutes(i),
                            seconds_on_page = pages[i].Seconds,
                            page_request_id = Guid.NewGuid(),
                        });
                    }

                    db.SaveChanges();
                }

                // Two measured visits, 60s and 90s - the second only partly measured - and two that reported no dwell
                // time at all: a single page, and two pages.
                Visit("s-2020-measured", measuredDay, (home, 30), (news, 30));
                Visit("s-2020-partly", measuredDay.AddHours(1), (home, 90), (news, null));
                Visit("s-2020-bounce", measuredDay.AddHours(2), (home, null));
                Visit("s-2020-unmeasured", measuredDay.AddHours(3), (home, null), (news, null));

                Visit("s-2020-april", unmeasuredDay, (home, null), (news, null));
            }

            var store = NewStore();

            var march = await store.GetJourneysAsync(WebActivityQuery.Create(7, new DateTime(2020, 3, 13, 12, 0, 0, DateTimeKind.Utc)));
            Assert.AreEqual(0, march.Queries.Count(q => q.Error != null), string.Join(" | ", march.Queries.Select(q => q.Key + ": " + q.Error)));
            Assert.AreEqual(4, march.Kpis.Visits);
            Assert.AreEqual(2, march.Kpis.MeasuredVisits, "Only two of the four visits reported a dwell time.");
            Assert.AreEqual(75.0, march.Kpis.AverageVisitSeconds.Value, 1e-9,
                "(60 + 90) seconds over the two measured visits - not over all four, which would say 37.5.");

            var april = await store.GetJourneysAsync(WebActivityQuery.Create(7, new DateTime(2020, 4, 10, 12, 0, 0, DateTimeKind.Utc)));
            Assert.AreEqual(1, april.Kpis.Visits);
            Assert.AreEqual(0, april.Kpis.MeasuredVisits);
            Assert.IsNull(april.Kpis.AverageVisitSeconds, "No visit was measured, which is not a zero-second average.");
        }

        /// <summary>
        /// Every page, step, flow and clicked-element list counts the distinct people behind each row (#844): a person who
        /// did the same thing twice is one person, and a page view with no visit - which the figures still count - adds no
        /// one, as the <c>Visitors</c> CTEs count it. <c>sessions.user_id</c> is NOT NULL, so a visit always has its person;
        /// a page view with no visit is the case the schema allows.
        /// </summary>
        /// <remarks>
        /// Seeded in June 2020 and read through a window that covers only that week, so no other test sees these visits.
        /// Ada visits twice (Home, News, HR policies; Home, News), Grace once (Home, News), Alan once (Home, and leaves);
        /// one more page view of News, and one of the archive page, arrive with no visit, and three clicks are on one
        /// element - Ada's, Grace's and the one with no visit.
        /// </remarks>
        [TestMethod]
        public async Task EveryPageAndPathList_CountsEachPersonOnce_AndAPageViewWithNoVisitAddsNoOne()
        {
            var day = new DateTime(2020, 6, 9, 9, 0, 0, DateTimeKind.Utc);
            using (var db = new AnalyticsEntitiesContext(ConnectionString, true, false))
            {
                var people = db.users.Where(u => new[] { "ada@contoso.com", "grace@contoso.com", "alan@contoso.com" }.Contains(u.UserPrincipalName))
                    .ToDictionary(u => u.UserPrincipalName);
                var pages = db.urls.Where(u => new[] { _homeUrlId, _newsUrlId, _policyUrlId, _quietUrlId }.Contains(u.ID)).ToDictionary(u => u.ID);
                var titleIds = pages.Keys.ToDictionary(id => id, id => Titles[id].ID);
                var titles = pages.Keys.ToDictionary(id => id, id => db.page_titles.Find(titleIds[id]));
                var button = new ClickedElementTitle { Name = "Contoso desk booking" };

                Hit View(UserSession session, int page, DateTime when)
                {
                    var hit = new Hit
                    {
                        url = pages[page],
                        page_title = titles[page],
                        session = session,
                        hit_timestamp = when,
                        seconds_on_page = 30,
                        page_load_time = 1.5,
                        page_request_id = Guid.NewGuid(),
                    };
                    db.hits.Add(hit);
                    return hit;
                }

                void Visit(string user, string id, DateTime start, params int[] visited)
                {
                    var session = NewSession(db, people[user], id);
                    for (var i = 0; i < visited.Length; i++) View(session, visited[i], start.AddMinutes(i));
                }

                Visit("ada@contoso.com", "s-2020-06-ada-1", day, _homeUrlId, _newsUrlId, _policyUrlId);
                Visit("ada@contoso.com", "s-2020-06-ada-2", day.AddHours(2), _homeUrlId, _newsUrlId);
                Visit("grace@contoso.com", "s-2020-06-grace", day.AddHours(3), _homeUrlId, _newsUrlId);
                Visit("alan@contoso.com", "s-2020-06-alan", day.AddHours(4), _homeUrlId);
                var noVisit = View(null, _newsUrlId, day.AddHours(5));
                View(null, _quietUrlId, day.AddHours(6));
                db.SaveChanges();

                var adaHome = db.hits.Single(h => h.session.ai_session_id == "s-2020-06-ada-1" && h.url.ID == _homeUrlId);
                var graceHome = db.hits.Single(h => h.session.ai_session_id == "s-2020-06-grace" && h.url.ID == _homeUrlId);
                foreach (var (hit, page) in new[] { (adaHome, _homeUrlId), (graceHome, _homeUrlId), (noVisit, _newsUrlId) })
                {
                    db.Clicks.Add(new Clicks { UrlId = page, HitID = hit.ID, Title = button, TimeStamp = hit.hit_timestamp.AddSeconds(5) });
                }

                db.SaveChanges();
            }

            var store = NewStore();
            var week = WebActivityQuery.Create(7, new DateTime(2020, 6, 12, 12, 0, 0, DateTimeKind.Utc), minimumViews: 1);
            var pagesTab = await store.GetPagesAsync(week);
            var journeys = await store.GetJourneysAsync(week);
            var visits = await store.GetVisitsAsync(week);
            var failures = pagesTab.Queries.Concat(journeys.Queries).Concat(visits.Queries).Where(q => q.Error != null).Select(q => q.Key + ": " + q.Error).ToList();
            Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures));

            // Pages: four people's visits opened Home, Ada twice - and she is one person.
            var home = pagesTab.TopPages.Single(p => p.Url == HomeUrl);
            Assert.AreEqual(4, home.PageViews);
            Assert.AreEqual(3, home.People, "Ada, Grace and Alan.");
            Assert.AreEqual(0, home.Visitors, "Visitors stays the zero it always was, so a See PII reader's answer does not change.");
            Assert.AreEqual(2, pagesTab.TopPages.Single(p => p.Url == NewsUrl).People);

            // The slowest list counts every page view, visit or not: News has four page views and two people.
            var slowNews = pagesTab.SlowestPages.Single(p => p.Url == NewsUrl);
            Assert.AreEqual(4, slowNews.PageViews, "The page view with no visit is in the figures...");
            Assert.AreEqual(2, slowNews.People, "...and adds no one.");
            var quiet = pagesTab.QuietPages.ToDictionary(p => p.Url);
            Assert.AreEqual(1, quiet[PolicyUrl].People);
            Assert.AreEqual(0, quiet[QuietUrl].People, "A page only ever viewed outside a visit has no one behind it.");

            // Visits by page: Ada's two visits are one person.
            var byPage = visits.ByPage.ToDictionary(p => p.Name);
            Assert.AreEqual(4, byPage["Contoso intranet - Home"].Count);
            Assert.AreEqual(3, byPage["Contoso intranet - Home"].People);
            Assert.AreEqual(3, byPage["Contoso news"].Count, "Three visits; the page view with no visit is not one.");
            Assert.AreEqual(2, byPage["Contoso news"].People);

            // Journeys: entries, exits and bounces are the people whose visits started or ended there.
            Assert.AreEqual(4, journeys.EntryPages.Single(p => p.Url == HomeUrl).Entries);
            Assert.AreEqual(3, journeys.EntryPages.Single(p => p.Url == HomeUrl).People);
            var exits = journeys.ExitPages.ToDictionary(p => p.Url);
            Assert.AreEqual(2, exits[NewsUrl].People, "Ada's second visit and Grace's ended on News.");
            Assert.AreEqual(1, exits[PolicyUrl].People);
            Assert.AreEqual(1, exits[HomeUrl].People, "Alan's.");
            Assert.AreEqual(3, journeys.BouncePages.Single(p => p.Url == HomeUrl).People, "The bounce list counts who entered.");

            // Ada stepped from Home to News twice and Grace once: three steps, two people.
            var step = journeys.Transitions.Single(t => t.FromUrl == HomeUrl && t.ToUrl == NewsUrl);
            Assert.AreEqual(3, step.Count);
            Assert.AreEqual(2, step.People);
            Assert.AreEqual(1, journeys.Transitions.Single(t => t.FromUrl == NewsUrl && t.ToUrl == PolicyUrl).People);

            var flows = journeys.Flows.ToDictionary(f => f.StartUrl + " > " + f.EndUrl);
            Assert.AreEqual(2, flows[HomeUrl + " > " + NewsUrl].Visits);
            Assert.AreEqual(2, flows[HomeUrl + " > " + NewsUrl].People, "Ada's second visit and Grace's.");
            Assert.AreEqual(1, flows[HomeUrl + " > " + PolicyUrl].People);
            Assert.AreEqual(1, flows[HomeUrl + " > " + HomeUrl].People);
            Assert.AreEqual(100.0, journeys.Flows.Sum(f => f.SharePct), 0.01,
                "Flow shares use all paired visits as their denominator.");

            // Three clicks, one of them on a page view with no visit: two people.
            var click = journeys.ClickedElements.Single(c => c.Name == "Contoso desk booking");
            Assert.AreEqual(3, click.Count);
            Assert.AreEqual(2, click.People);
        }

        /// <summary>
        /// The people behind each week, hour, day and visit depth a reader without See PII is floored on (#844): a person who
        /// visits twice is one person, a visit belongs to where it started and a page view to where it happened, a page view
        /// with no visit adds no one, and the global filter narrows the count as it narrows the figures.
        /// </summary>
        /// <remarks>
        /// Seeded in June 2021 and read through a window that covers only those weeks. On Monday 7 June Ada visits at 09:30
        /// (two pages) and 10:30 (one page), and Grace at 09:50 (one page), each searching once at nine. Alan's visit runs
        /// from 23:55 on Sunday 13 June into Monday 14 June, the next week.
        /// </remarks>
        [TestMethod]
        public async Task PeopleBehindEachFigure_AreCountedOnce_WhereTheirVisitStartedAndTheirPagesWereViewed()
        {
            var monday = new DateTime(2021, 6, 7, 0, 0, 0, DateTimeKind.Utc);
            int ada;
            using (var db = new AnalyticsEntitiesContext(ConnectionString, true, false))
            {
                var people = db.users.Where(u => new[] { "ada@contoso.com", "grace@contoso.com", "alan@contoso.com" }.Contains(u.UserPrincipalName))
                    .ToDictionary(u => u.UserPrincipalName);
                ada = people["ada@contoso.com"].ID;
                var home = db.urls.Single(u => u.ID == _homeUrlId);
                var term = new SearchTerm { search_term = "contoso shuttle bus" };

                void View(UserSession session, DateTime when) =>
                    db.hits.Add(new Hit { url = home, session = session, hit_timestamp = when, page_request_id = Guid.NewGuid() });

                UserSession Visit(string user, string id, params DateTime[] views)
                {
                    var session = NewSession(db, people[user], id);
                    foreach (var when in views) View(session, when);
                    return session;
                }

                var first = Visit("ada@contoso.com", "s-2021-ada-1", monday.AddHours(9.5), monday.AddHours(9.6));
                Visit("ada@contoso.com", "s-2021-ada-2", monday.AddHours(10.5));
                var second = Visit("grace@contoso.com", "s-2021-grace", monday.AddMinutes(9 * 60 + 50));
                Visit("alan@contoso.com", "s-2021-alan", monday.AddDays(7).AddMinutes(-5), monday.AddDays(7).AddMinutes(5));
                View(null, monday.AddHours(15));
                foreach (var session in new[] { first, second })
                    db.searches.Add(new Search { session = session, search_term = term, DateTime = monday.AddMinutes(9 * 60 + 55) });
                db.SaveChanges();
            }

            var store = NewStore();
            var query = WebActivityQuery.Create(28, new DateTime(2021, 6, 20, 12, 0, 0, DateTimeKind.Utc)).ForFloor();
            var week = WebActivityPeopleCounts.WeekKey(monday);

            async Task Check(WebActivityQuery q, string who, Func<int, int, int> expected)
            {
                var overview = await store.GetOverviewAsync(q, new WebActivitySources { WebTraffic = true });
                var visits = await store.GetVisitsAsync(q);
                var pages = await store.GetPagesAsync(q);
                var journeys = await store.GetJourneysAsync(q);
                var geography = await store.GetGeographyAsync(q);
                var search = await store.GetSearchAsync(q);
                var technology = await store.GetTechnologyAsync(q);

                // Everyone, then Ada alone.
                foreach (var (section, kind, key, all, adaOnly) in new (WebActivitySection, string, int, int, int)[]
                {
                    (overview, WebActivityPeopleCounts.All, 0, 3, 1),
                    (overview, WebActivityPeopleCounts.Week, week, 3, 1),
                    (overview, WebActivityPeopleCounts.Week, week + 1, 1, 0),
                    (overview, WebActivityPeopleCounts.VisitWeek, week, 3, 1),
                    (overview, WebActivityPeopleCounts.VisitWeek, week + 1, 0, 0),
                    (overview, WebActivityPeopleCounts.BounceWeek, week, 2, 1),
                    (overview, WebActivityPeopleCounts.Cell, 9, 2, 1),
                    (overview, WebActivityPeopleCounts.Cell, 15, 0, 0),
                    (overview, WebActivityPeopleCounts.Cell, 6 * 24 + 23, 1, 0),
                    (overview, WebActivityPeopleCounts.Cell, 0, 1, 0),
                    (overview, WebActivityPeopleCounts.Depth, 0, 2, 1),
                    (overview, WebActivityPeopleCounts.Depth, 1, 2, 1),
                    (visits, WebActivityPeopleCounts.VisitDay, 0, 2, 1),
                    (visits, WebActivityPeopleCounts.VisitDay, 6, 1, 0),
                    (visits, WebActivityPeopleCounts.VisitHour, 9, 2, 1),
                    (visits, WebActivityPeopleCounts.VisitHour, 10, 1, 1),
                    (visits, WebActivityPeopleCounts.VisitHour, 23, 1, 0),
                    (visits, WebActivityPeopleCounts.VisitHour, 0, 0, 0),
                    (visits, WebActivityPeopleCounts.VisitPeriod, 2, 2, 1),
                    (visits, WebActivityPeopleCounts.VisitPeriod, 5, 1, 0),
                    (visits, WebActivityPeopleCounts.VisitOutOfHours, 0, 2, 1),
                    (visits, WebActivityPeopleCounts.VisitOutOfHours, 1, 1, 0),
                    (pages, WebActivityPeopleCounts.WeekPeriod, week * 10 + 2, 2, 1),
                    (pages, WebActivityPeopleCounts.WeekPeriod, (week + 1) * 10, 1, 0),
                    (journeys, WebActivityPeopleCounts.Depth, 0, 2, 1),
                    (geography, WebActivityPeopleCounts.Week, week, 3, 1),
                    (technology, WebActivityPeopleCounts.VisitWeek, week, 3, 1),
                    (search, WebActivityPeopleCounts.Searchers, 0, 2, 1),
                    (search, WebActivityPeopleCounts.SearchWeek, week, 2, 1),
                    (search, WebActivityPeopleCounts.SearchDay, 0, 2, 1),
                    (search, WebActivityPeopleCounts.SearchPeriod, 2, 2, 1),
                })
                {
                    Assert.AreEqual(0, section.Queries.Count(i => i.Error != null), string.Join(" | ", section.Queries.Select(i => i.Key + ": " + i.Error)));
                    Assert.AreEqual(expected(all, adaOnly), section.People.Counted(kind, key), who + ": " + section.GetType().Name + " " + kind + " " + key);
                }
            }

            await Check(query, "everyone", (all, adaOnly) => all);
            await Check(query.WithUserScope(ReportUserScope.ForUsers(new[] { ada })), "Ada", (all, adaOnly) => adaOnly);
        }

        [TestMethod]
        public async Task Search_CountsADeadEndOnlyWhenNothingFollowedOutsideTheGraceWindow()
        {
            var search = await NewStore().GetSearchAsync(NewQuery());

            Assert.AreEqual(2, search.Kpis.Searches);
            Assert.AreEqual(2, search.Kpis.Terms);
            Assert.AreEqual(2, search.Kpis.Searchers);
            Assert.AreEqual(2, search.Kpis.SessionsWithSearch);

            // Exactly one dead end. The other search was followed by a page view five minutes later;
            // if the grace window were missing, BOTH searches would look successful because the
            // results page view itself is a hit.
            Assert.AreEqual(1, search.Kpis.DeadEndSearches);

            var missing = search.TopTerms.Single(t => t.Term == "car parking permit");
            Assert.AreEqual(1, missing.Searches);
            Assert.AreEqual(1, missing.DeadEnds);
            Assert.AreEqual(100, missing.DeadEndPct, 0.01);

            var found = search.TopTerms.Single(t => t.Term == "holiday policy");
            Assert.AreEqual(0, found.DeadEnds);

            // Six visits, two of which searched.
            Assert.AreEqual(100.0 * 2 / 6, search.Kpis.SearchReliancePct, 0.01);

            // The UI states the grace window, so it has to come from the same constant the SQL uses
            // rather than being re-typed into a tooltip - which is how it went stale once already.
            Assert.AreEqual(WebActivitySql.SearchDeadEndGraceSeconds, search.Kpis.DeadEndGraceSeconds);
        }

        [TestMethod]
        public async Task Technology_SplitsPlatformsAndEstimatesTheSlowTail()
        {
            var technology = await NewStore().GetTechnologyAsync(NewQuery());

            Assert.AreEqual(2, technology.Kpis.Browsers);
            Assert.AreEqual(2, technology.Kpis.OperatingSystems);
            Assert.AreEqual(2, technology.Kpis.Devices);
            Assert.AreEqual(100.0 / 11, technology.Kpis.MobilePct.Value, 0.01);
            Assert.AreEqual(11, technology.Kpis.KnownDevicePageViews);
            Assert.AreEqual(11, technology.Kpis.PageViews);

            // One page view took 6.5 seconds, so the 95th percentile must land on the slow tail
            // rather than near the mean.
            Assert.IsTrue(technology.Kpis.P95LoadSeconds >= 6.5,
                "The percentile estimate must never understate the slow tail: got "
                + technology.Kpis.P95LoadSeconds);
            Assert.IsFalse(technology.Kpis.P95AtCeiling, "6.5s is well inside the histogram.");
            Assert.IsTrue(technology.Kpis.AverageLoadSeconds < 2.0);

            Assert.IsTrue(technology.Detail.Count > 0);
            Assert.AreEqual(11, technology.Detail.Sum(d => d.PageViews));
            Assert.IsTrue(technology.Browsers.Sum(b => b.SharePct) > 99.9);
        }

        [TestMethod]
        public async Task Geography_ResolvesPlacesAndReportsWhatItCouldNotResolve()
        {
            var geography = await NewStore().GetGeographyAsync(NewQuery());

            Assert.AreEqual(1, geography.Kpis.Countries);

            // TWO (city, country) pairs, from ONE city lookup row. dbo.cities is keyed on the name
            // alone, so London, UK and London, Ontario would share a row - and here the city-only
            // page view pairs the same London with an unknown country. Counting distinct city rows
            // would say "1 city" above a list showing two, and on a multi-country tenant would merge
            // two real cities' traffic under whichever country id happened to be larger.
            Assert.AreEqual(2, geography.Kpis.Cities);
            Assert.AreEqual(2, geography.Kpis.Provinces);
            Assert.AreEqual(11, geography.Kpis.LocatedPageViews);

            // Each list's share is against the page views that resolved to THAT attribute. A page
            // view with a city but no country belongs to neither a country row nor the country
            // denominator, so a single 'located' total would inflate every country's share.
            // The three denominators must genuinely differ, or this fixture could not tell a
            // per-attribute total from the looser 'located' one - which is the bug being guarded.
            Assert.AreEqual(10, geography.Kpis.CountryPageViews, "One page view has a city but no country.");
            Assert.AreEqual(11, geography.Kpis.CityPageViews);
            Assert.AreEqual(11, geography.Kpis.ProvincePageViews);
            Assert.AreEqual(0, geography.Kpis.UnknownLocationPageViews);
            Assert.AreEqual(6, geography.Kpis.Visits);

            Assert.AreEqual("United Kingdom", geography.Countries[0].Name);
            Assert.AreEqual(10, geography.Countries[0].PageViews);

            // 100% of the page views that RESOLVED TO A COUNTRY, not of all located traffic - the
            // city-only page view belongs to neither this row nor its denominator.
            Assert.AreEqual(100, geography.Countries[0].SharePct, 0.01);

            // A city carries its country so two same-named cities can be told apart - and the
            // city-only page view appears as the same city with no country rather than being folded
            // into the United Kingdom row.
            Assert.AreEqual(2, geography.Cities.Count);
            Assert.AreEqual("United Kingdom", geography.Cities[0].Country);
            Assert.AreEqual(10, geography.Cities[0].PageViews);
            Assert.IsNull(geography.Cities[1].Country);
            Assert.AreEqual(1, geography.Cities[1].PageViews);
        }

        [TestMethod]
        public async Task Visits_ReportTheFirstAndLastVisitHourAndTheOutOfHoursShare()
        {
            var visits = await NewStore().GetVisitsAsync(NewQuery());

            Assert.AreEqual(6, visits.Kpis.Visits);
            Assert.AreEqual(3, visits.Kpis.Visitors);
            Assert.AreEqual(9, visits.Kpis.EarliestVisitHour);
            Assert.AreEqual(14, visits.Kpis.LatestVisitHour);
            Assert.AreEqual(0, visits.Kpis.OutOfHoursVisits, "All seeded traffic is on a weekday, 09:00-14:00 UTC.");

            // Derived views of the same day/hour grid must agree with each other and with the total.
            Assert.AreEqual(6, visits.ByDay.Sum(b => b.Count));
            Assert.AreEqual(6, visits.ByHour.Sum(b => b.Count));
            Assert.AreEqual(6, visits.ByPeriodOfDay.Sum(b => b.Count));

            Assert.AreEqual(1, visits.BySite.Count);
            Assert.IsTrue(visits.ByBrowser.Count >= 2);
        }

        [TestMethod]
        public async Task AWindowThatExcludesTheTraffic_ReturnsZerosRatherThanFailing()
        {
            // The seeded traffic is four days old, so a window ending well before it must be empty -
            // and empty must mean zeros, not nulls the UI would render as "NaN".
            var store = NewStore();
            var past = WebActivityQuery.Create(7, DateTime.UtcNow.AddDays(-60));

            var overview = await store.GetOverviewAsync(past, new WebActivitySources { WebTraffic = true });

            Assert.AreEqual(0, overview.Kpis.PageViews);
            Assert.AreEqual(0, overview.Kpis.Visits);
            Assert.AreEqual(0, overview.Kpis.BouncePct.Value, 1e-9);
            Assert.AreEqual(0, overview.Kpis.PagesPerVisit, 1e-9);
            Assert.IsNull(overview.Kpis.AverageLoadSeconds, "No data is not a zero-second page load.");
            Assert.IsNull(overview.Kpis.AverageSecondsOnPage);
            Assert.IsNull(overview.Kpis.MobilePageViewPct);
            Assert.IsNull(overview.Kpis.ReachPct, "No visitors is not 0% of the directory... it is 0%.");
            Assert.AreEqual(0, overview.Queries.Count(q => q.Error != null));

            // The directory is not windowed, so reach still has a denominator.
            Assert.AreEqual(4, overview.Kpis.KnownUsers);

            var judgement = overview.Judgements.Single();
            Assert.AreEqual("no-traffic", judgement.Key);
        }

        [TestMethod]
        public async Task Availability_ReadsTheLatestHitIgnoringTheReportingWindow()
        {
            var store = NewStore();

            var collection = await store.GetCollectionStatusAsync();
            Assert.IsTrue(collection.Readable, "A successful read must say so, not just return a date.");
            Assert.IsNotNull(collection.LastHitUtc);
            Assert.AreEqual(TrafficDay.AddHours(14), collection.LastHitUtc.Value);
            Assert.AreEqual(DateTimeKind.Utc, collection.LastHitUtc.Value.Kind,
                "An unstamped timestamp serialises with no timezone and is parsed as local time.");

            var optional = await store.GetOptionalFeatureUseAsync();
            Assert.IsNotNull(optional);
            Assert.IsTrue(optional.Item1, "Searches exist.");
            Assert.IsTrue(optional.Item2, "Element clicks exist.");
        }

        [TestMethod]
        public async Task StackedOverTimeSeries_AccountForEveryPageViewIncludingTheTail()
        {
            // A stacked chart is read as "this is the traffic". If the tail of the top-N list is
            // dropped instead of banded, the stack is shorter than the real total and a week that
            // only had tail traffic disappears entirely - so the chart shows a fall that did not
            // happen. Summing every series back to the known page-view total is the guard.
            var query = NewQuery();
            var store = NewStore();

            var overview = await store.GetOverviewAsync(
                query,
                new WebActivitySources { Readable = true, WebTraffic = true, AppInsightsConfigured = true });
            var totalPageViews = overview.Kpis.PageViews;
            Assert.AreEqual(11, totalPageViews, "Fixture sanity: the seeded traffic is 11 page views.");

            var geography = await store.GetGeographyAsync(query);
            Assert.AreEqual(
                totalPageViews,
                geography.CountryOverTime.Sum(p => p.Count),
                "The country stack must account for unlocated and non-top-N page views, not drop them.");

            var technology = await store.GetTechnologyAsync(query);
            Assert.AreEqual(
                totalPageViews,
                technology.DeviceOverTime.Sum(p => p.Count),
                "The device stack must account for unknown and non-top-N devices.");

            var visits = await store.GetVisitsAsync(query);
            Assert.AreEqual(
                totalPageViews,
                visits.SiteOverTime.Sum(p => p.Count),
                "The site stack must account for hits with no web and for non-top-N sites.");
        }

        [TestMethod]
        public async Task BouncePages_AreRankedByRateRatherThanByEntryVolume()
        {
            // The bounce list used to be the entry-page list re-sorted, which meant it could only
            // ever rank pages that were ALREADY in the busiest N entry pages. The page an intranet
            // owner needs to see is the opposite one: little traffic, but nearly everyone who lands
            // on it leaves immediately.
            // minimumViews: 1 because the fixture is deliberately tiny - the default floor of 5
            // entries exists to keep real reports free of noise, not to be met by six visits.
            var journeys = await NewStore().GetJourneysAsync(
                WebActivityQuery.Create(28, DateTime.UtcNow, minimumViews: 1));

            Assert.IsTrue(journeys.BouncePages.Count > 0, "The fixture seeds bounced entries.");
            var rates = journeys.BouncePages.Select(p => p.BouncePct ?? 0).ToList();
            CollectionAssert.AreEqual(
                rates.OrderByDescending(r => r).ToList(),
                rates,
                "Bounce pages must come back ordered by rate, descending.");

            foreach (var page in journeys.BouncePages)
            {
                Assert.IsTrue(page.Entries > 0, "A bounce rate needs entries to divide by.");
                Assert.IsTrue(
                    page.Bounces <= page.Entries,
                    "A page's bounces and entries must come from the same rows, or the rate exceeds 100%.");

                // A page nobody bounced off is not a "landing page people leave from". Without this
                // filter a tenant with few qualifying pages fills the table with its busiest landing
                // pages at 0%, and the volume tie-break puts them at the TOP of a list captioned
                // "the pages costing you the most traffic".
                Assert.IsTrue(page.Bounces > 0, "Zero-bounce pages must not appear in the bounce list.");
            }
        }

        [TestMethod]
        public void LatestTitleId_PicksTheTitleFromTheMostRecentHitAndDependsOnTheColumnLayout()
        {
            // LatestTitleId slices a page_title_id back out of a concatenated binary at byte 9. That
            // offset is only correct while hit_timestamp is an 8-byte datetime and page_title_id is a
            // 4-byte int. Widening hit_timestamp to datetime2 would silently shift the offset and
            // start returning garbage title ids, so assert the layout the expression depends on
            // before trusting the expression itself.
            Assert.AreEqual("datetime", Scalar(
                "SELECT t.name FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id "
                + "WHERE c.object_id = OBJECT_ID('dbo.hits') AND c.name = 'hit_timestamp'"),
                "The byte offset in LatestTitleId assumes an 8-byte datetime.");
            Assert.AreEqual("int", Scalar(
                "SELECT t.name FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id "
                + "WHERE c.object_id = OBJECT_ID('dbo.hits') AND c.name = 'page_title_id'"),
                "The 4-byte slice in LatestTitleId assumes an int.");

            // Now the behaviour, over a table declared with those same production types. The case
            // that matters is a page renamed to a title ANOTHER page introduced earlier: the new
            // title has a LOWER lookup id, so MAX(page_title_id) - the previous implementation -
            // keeps returning the old name forever.
            const string setup = @"
DECLARE @t TABLE (url_id int, hit_timestamp datetime, page_title_id int);
INSERT INTO @t VALUES
 (1, CONVERT(datetime, '2026-01-01 09:00', 120), 100),
 (1, CONVERT(datetime, '2026-06-01 09:00', 120), 1),
 (2, CONVERT(datetime, '2026-01-01 09:00', 120), NULL),
 (3, CONVERT(datetime, '2026-02-01 09:00', 120), 55),
 (3, CONVERT(datetime, '2026-01-01 09:00', 120), 77),
 (4, CONVERT(datetime, '2026-01-01 09:00', 120), 42),
 (4, CONVERT(datetime, '2026-06-01 09:00', 120), NULL),
 (5, CONVERT(datetime, '2026-03-01 09:00', 120), 63),
 (5, CONVERT(datetime, '2026-03-01 09:00', 120), NULL);
";
            var expression = WebActivitySql.LatestTitleId.Replace("h.", string.Empty);

            var renamed = Scalar(setup
                + "SELECT " + expression + " FROM @t WHERE url_id = 1 GROUP BY url_id;");
            Assert.AreEqual(1, renamed,
                "The current title wins even though the old one has a higher lookup id.");

            var neverTitled = Scalar(setup
                + "SELECT " + expression + " FROM @t WHERE url_id = 2 GROUP BY url_id;");
            Assert.AreEqual(DBNull.Value, neverTitled,
                "NULL only when NO hit in the window carried a title.");

            var outOfOrder = Scalar(setup
                + "SELECT " + expression + " FROM @t WHERE url_id = 3 GROUP BY url_id;");
            Assert.AreEqual(55, outOfOrder,
                "Chronology decides, not row order and not the larger id.");

            // An untitled hit is a missing observation, not a rename to "no name". The tracker can
            // fire before document.title resolves, and a page with a perfectly good known title must
            // not fall back to showing its raw URL just because its newest hit happened to lack one.
            var latestHitUntitled = Scalar(setup
                + "SELECT " + expression + " FROM @t WHERE url_id = 4 GROUP BY url_id;");
            Assert.AreEqual(42, latestHitUntitled,
                "The most recent KNOWN title wins over a newer untitled hit.");

            // Same point at a timestamp tie, which is where a sentinel is most dangerous: 0xFFFFFFFF
            // sorts above every real id under the unsigned byte comparison MAX uses.
            var tiedWithUntitled = Scalar(setup
                + "SELECT " + expression + " FROM @t WHERE url_id = 5 GROUP BY url_id;");
            Assert.AreEqual(63, tiedWithUntitled,
                "A tie against an untitled hit must not erase the title.");
        }

        [TestMethod]
        public async Task WeeklySeries_CoverEveryWeekIncludingOnesWithNoTraffic()
        {
            // The charts space points evenly and join neighbours with a line, so a week the query
            // returned no rows for is not drawn as a gap - it is drawn as if it never existed,
            // putting the weeks either side of a collection outage next to each other. The fixture's
            // traffic sits in a few days, so most weeks of a 28-day window are empty.
            var query = WebActivityQuery.Create(28, DateTime.UtcNow);
            var store = NewStore();

            var overview = await store.GetOverviewAsync(
                query,
                new WebActivitySources { Readable = true, WebTraffic = true, AppInsightsConfigured = true });

            var weeks = overview.Trend.Select(p => p.WeekStart).ToList();
            Assert.IsTrue(weeks.Count >= 4, "A 28-day window spans at least four Monday-aligned weeks.");
            CollectionAssert.AllItemsAreUnique(weeks);

            for (var i = 1; i < weeks.Count; i++)
            {
                Assert.AreEqual(
                    7,
                    (weeks[i] - weeks[i - 1]).TotalDays,
                    "Consecutive points must be exactly one week apart, or a gap has been dropped.");
            }

            Assert.IsTrue(weeks.All(w => w.Kind == DateTimeKind.Utc));
            Assert.IsTrue(
                overview.Trend.Any(p => p.PageViews == 0),
                "The fixture's traffic does not fill the window, so at least one week must be a zero.");

            // Stacked series share the spine, and every series must cover every week or the bands
            // slide against each other.
            var technology = await store.GetTechnologyAsync(query);
            if (technology.DeviceOverTime.Count > 0)
            {
                var perName = technology.DeviceOverTime
                    .GroupBy(p => p.Name, StringComparer.Ordinal)
                    .Select(g => g.Count())
                    .Distinct()
                    .ToList();

                Assert.AreEqual(1, perName.Count, "Every stacked series must have the same number of weeks.");
                Assert.AreEqual(weeks.Count, perName[0], "Stacked series must use the same spine as the trend.");
            }

            // The period-of-day chart builds its keys from raw SQL DateTimes (Kind Unspecified) and
            // fills from the spine (Kind Utc). DateTime equality ignores Kind, so those must collide
            // into one key - if they ever stopped doing so, every week would appear twice and the
            // chart would silently double.
            var pages = await store.GetPagesAsync(query);
            if (pages.PeriodOverTime.Count > 0)
            {
                var periodWeeks = pages.PeriodOverTime
                    .GroupBy(p => p.Name, StringComparer.Ordinal)
                    .Select(g => g.Select(p => p.WeekStart).ToList())
                    .ToList();

                foreach (var series in periodWeeks)
                {
                    CollectionAssert.AllItemsAreUnique(series, "A week must appear once per series.");
                    Assert.AreEqual(weeks.Count, series.Count, "The period chart must use the same spine.");
                }

                Assert.IsTrue(
                    pages.PeriodOverTime.All(p => p.WeekStart.Kind == DateTimeKind.Utc),
                    "An unstamped week serialises without a Z and is read as local time by the browser.");
            }
        }

        [TestMethod]
        public async Task Flows_PairEachVisitsFirstPageWithItsLastAndKeepTheOnesThatStayedPut()
        {
            // The Sankey answers a question the entry and exit lists cannot answer between them:
            // which start leads to which end. A visit that never left its landing page is a real
            // answer to that question, so it is kept and flagged rather than dropped.
            var journeys = await NewStore().GetJourneysAsync(NewQuery());

            Assert.IsTrue(journeys.Flows.Count > 0, "The fixture seeds visits with a first and last page.");

            // Every visit has exactly one first page and one last page, so the pairs account for
            // every visit - but the list is TOP (N), so that identity only holds while nothing was
            // truncated. Assert the invariant that is actually true in both cases, and the equality
            // only when the query returned fewer rows than its limit.
            var pairedVisits = journeys.Flows.Sum(f => f.Visits);
            Assert.IsTrue(
                pairedVisits <= journeys.Kpis.Visits,
                "A visit pairs to exactly one (start, end), so the bands can never exceed all visits.");

            if (journeys.Flows.Count < journeys.Window.Top)
            {
                Assert.AreEqual(
                    journeys.Kpis.Visits,
                    pairedVisits,
                    "Nothing was truncated, so every visit must appear on exactly one band.");
            }

            foreach (var flow in journeys.Flows)
            {
                Assert.IsTrue(flow.Visits > 0);
                Assert.IsTrue(flow.SinglePageVisits <= flow.Visits);

                // A single-page visit started and ended on the same page by definition, so it can
                // never appear on a flow between two different pages.
                if (!flow.EndedWhereItStarted)
                {
                    Assert.AreEqual(0, flow.SinglePageVisits,
                        "A visit that moved pages cannot also be a single-page visit.");
                }

                Assert.AreEqual(
                    flow.EndedWhereItStarted,
                    string.Equals(flow.StartUrl, flow.EndUrl, StringComparison.Ordinal),
                    "The self-flow flag must follow the URL, not the title - two pages can share a title.");
            }

            // The fixture seeds bounces, so at least one flow must be a stayed-put one.
            Assert.IsTrue(
                journeys.Flows.Any(f => f.EndedWhereItStarted && f.SinglePageVisits > 0),
                "The seeded bounces must show up as visits that ended where they began.");

            // Shares are against ALL paired visits, not the truncated top N, so the diagram can say
            // honestly how much of the traffic it is showing.
            Assert.IsTrue(journeys.FlowsCoveragePct > 0 && journeys.FlowsCoveragePct <= 100);

            if (journeys.Flows.Count < journeys.Window.Top)
            {
                Assert.AreEqual(
                    100,
                    Math.Round(journeys.FlowsCoveragePct),
                    "Nothing was truncated, so the diagram covers all of the paired visits.");
            }
        }

        /// <summary>
        /// The administrator's global filter - and a reader's own - narrow each statement through markers
        /// that are uncommented only under a restricted scope, so this is the one test that ever runs that
        /// SQL. Ada made two of the six visits and five of the eleven page views.
        /// </summary>
        [TestMethod]
        public async Task UnderARestrictedScope_EverySectionRunsAndCountsOnlyThosePeople()
        {
            var ada = Convert.ToInt32(Scalar("SELECT id FROM dbo.users WHERE user_name = 'ada@contoso.com'"));
            var store = NewStore();
            var query = NewQuery().WithUserScope(ReportUserScope.ForUsers(new[] { ada }));
            var sources = new WebActivitySources { WebTraffic = true, UserMetadata = true, AppInsightsConfigured = true };

            var overview = await store.GetOverviewAsync(query, sources);
            var sections = new List<Common.Entities.SpoWebActivity.WebActivitySection>
            {
                overview,
                await store.GetVisitsAsync(query),
                await store.GetPagesAsync(query),
                await store.GetJourneysAsync(query),
                await store.GetGeographyAsync(query),
                await store.GetSearchAsync(query),
                await store.GetTechnologyAsync(query),
            };

            var failures = sections
                .SelectMany(s => s.Queries)
                .Where(q => q.Error != null)
                .Select(q => q.Key + ": " + q.Error)
                .ToList();
            Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures));

            // The one statement exempt is the "has the tracker ever collected anything" probe, tenant-wide
            // by design: it decides whether to blame the tracker, not what any figure shows, and its SQL must
            // not claim a narrowing it does not have.
            var undeclared = sections
                .SelectMany(s => s.Queries)
                .Where(q => q.Key != "overview-ever-collected" && !q.Sql.Contains("DECLARE @scopeUsers"))
                .Select(q => q.Key)
                .ToList();
            Assert.AreEqual(0, undeclared.Count, "Narrowed statements must say so, and how to reproduce them: " + string.Join(", ", undeclared));
            Assert.IsFalse(
                overview.Queries.Single(q => q.Key == "overview-ever-collected").Sql.Contains("DECLARE @scopeUsers"),
                "A tenant-wide statement must not claim to be narrowed.");

            Assert.AreEqual(2, overview.Kpis.Visits);
            Assert.AreEqual(5, overview.Kpis.PageViews);
            Assert.AreEqual(1, overview.Kpis.Visitors);
            Assert.AreEqual(1, overview.Kpis.KnownUsers, "Reach is measured against the people in scope, not the whole directory.");

            var search = await store.GetSearchAsync(query);
            Assert.AreEqual(1, search.Kpis.Searches, "Grace's dead-end search is outside the scope.");

            // A scope nobody is in is nobody, never everybody.
            var nobody = await store.GetOverviewAsync(NewQuery().WithUserScope(ReportUserScope.ForUsers(new int[0])), sources);
            Assert.IsTrue(nobody.Queries.All(q => q.Error == null), string.Join(" | ", nobody.Queries.Select(q => q.Key + ": " + q.Error)));
            Assert.AreEqual(0, nobody.Kpis.Visits);
            Assert.AreEqual(0, nobody.Kpis.PageViews);
        }

        #endregion
    }
}
