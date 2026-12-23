extern alias AnalyticsWeb;

using Common.Entities;
using Common.Entities.UserFilters;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Runtime.Caching;
using System.Threading.Tasks;
using CachedUserDirectorySource = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.CachedUserDirectorySource;
using GlobalFilterProviders = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.GlobalFilterProviders;
using PortalAccessPolicy = AnalyticsWeb::Web.AnalyticsWeb.Security.PortalAccessPolicy;
using PortalRoles = AnalyticsWeb::Web.AnalyticsWeb.Security.PortalRoles;
using ReportAreaData = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportAreaData;
using ReportCategory = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportCategory;
using ReportChart = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportChart;
using ReportChartCoverage = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportChartCoverage;
using ReportMatrix = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportMatrix;
using ReportMatrixCell = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportMatrixCell;
using ReportScopeResolver = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.ReportScopeResolver;
using ReportSeries = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportSeries;
using ReportTimePoint = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportTimePoint;
using ReportWeekPeople = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportWeekPeople;
using ReportsAPIController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.ReportsAPIController;

namespace Tests.UnitTests
{
    /// <summary>
    /// The Reports areas' totals over everyone in the reader's scope (#844): a week, or a whole period, one to four people
    /// are behind is withheld from a reader without See PII, whoever the scope is.
    /// </summary>
    [TestClass]
    public class ReportsSmallScopeFloorTests
    {
        private static readonly DateTime Monday = new DateTime(2026, 6, 1);

        [DataTestMethod]
        [DataRow(0, true, DisplayName = "Nobody identified: the activity is real, and nobody's in particular")]
        [DataRow(1, false)]
        [DataRow(4, false)]
        [DataRow(5, true)]
        [DataRow(20, true)]
        public void AWeekOfActivity_IsShownOnlyWithFiveOrMorePeopleBehindIt(int people, bool shown)
        {
            var chart = Weekly(120, 0);
            ReportsAPIController.SetWeekPeople(chart, Counted(people), addUpToAShownTotal: false);

            var trimmed = chart.WithoutSmallGroups(5);

            var week = trimmed.Series[0].Points[0];
            Assert.AreEqual(shown ? 120d : (double?)null, week.Value);
            Assert.AreEqual(!shown, week.Withheld);
            Assert.AreEqual(0d, trimmed.Series[0].Points[1].Value, "A week with no activity is a true zero, never withheld.");
            Assert.AreEqual(shown ? (int?)null : 5, trimmed.MinimumGroupSize);
            Assert.AreEqual(120d, chart.Series[0].Points[0].Value, "The cached chart is never edited.");
        }

        [DataTestMethod]
        [DataRow(0, true)]
        [DataRow(1, false)]
        [DataRow(4, false)]
        [DataRow(5, true)]
        [DataRow(20, true)]
        public void AWeeklyHeadcount_IsItsOwnPeople(int people, bool shown)
        {
            var chart = Weekly(people, null, 30);
            chart.WeekPeople = ReportWeekPeople.IsTheValue;

            var points = chart.WithoutSmallGroups(5).Series[0].Points;

            Assert.AreEqual(shown ? people : (double?)null, points[0].Value);
            Assert.AreEqual(!shown, points[0].Withheld);
            Assert.IsNull(points[1].Value);
            Assert.IsFalse(points[1].Withheld, "A week whose report never arrived stays a gap in the data.");
            Assert.AreEqual(30d, points[2].Value);
        }

        [TestMethod]
        public void OneSmallWeek_TakesTheSmallestShownWeekWithIt_WhereTheAreaAlsoGivesTheTotal()
        {
            var chart = Weekly(500, 40, 300, 0);
            ReportsAPIController.SetWeekPeople(chart, Counted(30, 2, 12, 0), addUpToAShownTotal: true);

            CollectionAssert.AreEqual(new double?[] { 500, null, null, 0 }, Values(chart.WithoutSmallGroups(5)),
                "The two people's 40 would be the total less the weeks shown.");

            ReportsAPIController.SetWeekPeople(chart, Counted(30, 2, 12, 0), addUpToAShownTotal: false);
            CollectionAssert.AreEqual(new double?[] { 500, null, 300, 0 }, Values(chart.WithoutSmallGroups(5)));
        }

        [TestMethod]
        public void PeopleThatCouldNotBeCounted_WithholdTheWeek_AndSaySo()
        {
            foreach (var people in new[] { null, new List<ReportsAPIController.WeekPeopleRow>() })
            {
                var chart = Weekly(500, 0);
                ReportsAPIController.SetWeekPeople(chart, people, addUpToAShownTotal: true);
                var trimmed = chart.WithoutSmallGroups(5);

                CollectionAssert.AreEqual(new double?[] { null, 0 }, Values(trimmed));
                Assert.IsTrue(trimmed.PeopleUnchecked, "Not checked is not the same as few.");
            }
        }

        [DataTestMethod]
        [DataRow(0, true)]
        [DataRow(1, false)]
        [DataRow(4, false)]
        [DataRow(5, true)]
        [DataRow(20, true)]
        [DataRow(null, false)]
        public void AChartOfTheWholePeriod_NeedsFivePeopleBehindThePeriod(int? people, bool shown)
        {
            var chart = Bars(new ReportCategory { Label = "Teams", Value = 90 }, new ReportCategory { Label = "Word", Value = 10 });
            chart.FlooredOnPeriodPeople = true;
            chart.PeriodPeople = people;

            var trimmed = chart.WithoutSmallGroups(5);

            Assert.AreEqual(shown ? 2 : 0, trimmed.Categories.Count);
            Assert.AreEqual(!shown, trimmed.PeriodWithheld);
            Assert.AreEqual(people == null, trimmed.PeopleUnchecked);
            Assert.AreEqual(2, chart.Categories.Count);

            var empty = Bars();
            empty.FlooredOnPeriodPeople = true;
            empty.PeriodPeople = people;
            Assert.IsFalse(empty.WithoutSmallGroups(5).PeriodWithheld, "An empty source is no data, not withheld.");
        }

        [DataTestMethod]
        [DataRow(0, 0, true, true)]
        [DataRow(0, 3, true, false, DisplayName = "Three people's prompts, none of them scored")]
        [DataRow(1, 30, false, false)]
        [DataRow(4, 30, false, false)]
        [DataRow(5, 30, true, true)]
        [DataRow(25, 30, true, true)]
        public void PromptSentiment_NeedsFivePeopleWithAScoredPrompt_ForItsMeanAndItsCoverage(int scored, int prompting, bool meanShown, bool coverageShown)
        {
            var chart = Weekly(scored == 0 ? (double?)null : 0);
            chart.Coverage = new ReportChartCoverage { Scored = scored * 2, Total = prompting * 3 };
            ReportsAPIController.SetSentimentPeople(chart, new List<ReportsAPIController.WeekPeopleRow>
            {
                new ReportsAPIController.WeekPeopleRow { WeekStart = Monday, People = scored, FirstTimePeople = scored, FirstTimePeopleOfAnyRecord = prompting },
            });

            var trimmed = chart.WithoutSmallGroups(5);

            Assert.AreEqual(!meanShown, trimmed.Series[0].Points[0].Withheld, "A mean of zero is still a figure about them.");
            Assert.AreEqual(coverageShown, trimmed.Coverage != null);
            Assert.AreEqual(!coverageShown, trimmed.PeriodWithheld);
        }

        [TestMethod]
        public void BarsThatSplitPeopleBetweenThem_LoseTheSmallestShownBarWithASmallOne_AndTheirShares()
        {
            var breadth = Bars(People("1 app", 40), People("2 apps", 12), People("3 apps", 3));
            breadth.ShowShare = true;

            var trimmed = breadth.WithoutSmallGroups(5);
            CollectionAssert.AreEqual(new[] { "1 app" }, trimmed.Categories.Select(c => c.Label).ToArray(),
                "Everyone less the two bars shown would be the three people.");
            Assert.AreEqual(2, trimmed.WithheldItems);
            Assert.IsFalse(trimmed.ShowShare, "A share of the bars that are left is a share of the wrong total.");

            var large = Bars(People("1 app", 40), People("2 apps", 12), People("None", 0));
            large.ShowShare = true;
            trimmed = large.WithoutSmallGroups(5);
            Assert.AreEqual(3, trimmed.Categories.Count, "A true zero is nobody's figure.");
            Assert.IsTrue(trimmed.ShowShare);

            // People counted on more than one bar (platforms): a bar left out says nothing about the others.
            var platforms = Bars(People("Windows", 40), People("Web", 12), People("Mac", 3)).WithoutSmallGroups(5);
            CollectionAssert.AreEqual(new[] { "Windows", "Web" }, platforms.Categories.Select(c => c.Label).ToArray());
        }

        [TestMethod]
        public void AGridOfAppsByPlatform_WithholdsItsSmallCells_AndKeepsItsColumns()
        {
            var chart = new ReportChart
            {
                Type = "matrix",
                Matrix = new ReportMatrix
                {
                    Rows = new List<string> { "Word" },
                    Columns = new List<string> { "Windows", "Mac" },
                    Cells = new List<ReportMatrixCell>
                    {
                        new ReportMatrixCell { Row = "Word", Column = "Windows", Value = 5 },
                        new ReportMatrixCell { Row = "Word", Column = "Mac", Value = 4 },
                    },
                },
            };

            var matrix = chart.WithoutSmallGroups(5).Matrix;

            CollectionAssert.AreEqual(new[] { "Windows", "Mac" }, matrix.Columns.ToArray());
            CollectionAssert.AreEqual(new double?[] { 5, null }, matrix.Cells.Select(c => c.Value).ToArray());
            Assert.IsTrue(matrix.Cells[1].Withheld);
            Assert.AreEqual(4d, chart.Matrix.Cells[1].Value);
        }

        /// <summary>
        /// Each area over HTTP against SQL Server: last week had <paramref name="people"/> people, the week before thirty.
        /// The people queries run only for the reader who is held to them, and a reader with See PII is sent what they always were.
        /// </summary>
        [DataTestMethod]
        [TestCategory("SqlIntegration")]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(4)]
        [DataRow(5)]
        [DataRow(20)]
        public async Task EveryActivityArea_WithholdsAWeekOfOneToFourPeople_FromAReaderWithoutSeePii(int people)
        {
            using (var db = ScratchDatabase.Create("ReportsSmallScope"))
            {
                Seed(db, people);
                var small = people > 0 && people < 5;

                foreach (var (area, key, each, takesTheComplement) in new[]
                {
                    ("spo-audit", "spo-operations", 2d, true),
                    ("web-traffic", "web-page-views", 3d, false),
                    ("web-traffic", "web-visitors", 1d, false),
                    ("calls", "calls-count", 1d, false),
                    ("calls", "calls-minutes", 30d, false),
                    ("emails", "emails-sent", 1d, false),
                    ("office-apps", "office-apps-trend", 1d, false),
                    ("office-apps", "office-apps-platform-trend", 1d, false),
                })
                {
                    var everything = Points(await Read(db, area, seePii: true), key);
                    CollectionAssert.AreEqual(new double?[] { 30 * each, people * each }, everything, $"{key}: a See PII reader keeps every week.");

                    var floored = await Read(db, area, seePii: false);
                    CollectionAssert.AreEqual(
                        new[] { small && takesTheComplement ? null : (double?)30 * each, small ? null : (double?)people * each },
                        Points(floored, key), key);
                    var chart = floored.Charts.Single(c => c.Key == key);
                    Assert.IsNull(chart.Error);
                    Assert.AreEqual(small, chart.Series[0].Points.Any(p => p.Withheld), key);
                    Assert.IsFalse(chart.PeopleUnchecked, key + ": its people query must run.");
                }

                var byType = (await Read(db, "spo-audit", seePii: false)).Charts.Single(c => c.Key == "spo-by-type");
                Assert.AreEqual(60d + people * 2, byType.Categories.Single().Value, "Thirty people are behind the period.");
            }
        }

        [TestMethod]
        [TestCategory("SqlIntegration")]
        public async Task AScopeOfFourPeople_GetsNoFigures_AndSomebodySeenInSeveralWeeksIsCountedOnce()
        {
            using (var db = ScratchDatabase.Create("ReportsSmallScope"))
            {
                Seed(db, people: 4, theWeekBefore: 3);

                var area = await Read(db, "spo-audit", seePii: false);

                CollectionAssert.AreEqual(new double?[] { null, null }, Points(area, "spo-operations"));
                var byType = area.Charts.Single(c => c.Key == "spo-by-type");
                Assert.AreEqual(0, byType.Categories.Count, "Three people and then the same three and one more are four, not seven.");
                Assert.IsTrue(byType.PeriodWithheld);

                byType = (await Read(db, "spo-audit", seePii: true)).Charts.Single(c => c.Key == "spo-by-type");
                Assert.AreEqual(14d, byType.Categories.Single().Value);
                Assert.IsFalse(byType.PeriodWithheld);
            }
        }

        private static double?[] Points(ReportAreaData area, string key)
        {
            var chart = area.Charts.Single(c => c.Key == key);
            Assert.IsNull(chart.Error, $"{key}: {chart.Error}");
            var points = chart.Series.FirstOrDefault()?.Points;
            Assert.IsNotNull(points, key + " has no line at all.");
            var lastWeek = MondayOf(DateTime.UtcNow.Date).AddDays(-7);
            return new[] { lastWeek.AddDays(-7), lastWeek }.Select(w => points.Single(p => p.WeekStart == w).Value).ToArray();
        }

        private static async Task<ReportAreaData> Read(ScratchDatabase db, string area, bool seePii)
        {
            using (var cache = new MemoryCache("ReportsSmallScope"))
            using (var host = new PortalTestHost(
                new[] { typeof(ReportsAPIController) },
                seePii ? PortalTestHost.SignedIn(PortalRoles.SeePii) : PortalTestHost.SignedIn(),
                PortalAccessPolicy.Enforcing,
                _ => new ReportsAPIController(
                    new ReportScopeResolver(GlobalFilterProviders.None, CachedUserDirectorySource.Default), () => false,
                    new Contexts(db.ConnectionString), cache)))
            using (var response = await host.Client.GetAsync($"api/Reports/{area}?months=1"))
            {
                var json = await response.Content.ReadAsStringAsync();
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, json);
                Assert.IsFalse(json.Contains("\"people\"") || json.Contains("periodPeople"), "The counts only decide; they are never sent.");
                return JsonConvert.DeserializeObject<ReportAreaData>(json);
            }
        }

        private static DateTime MondayOf(DateTime day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

        /// <summary>
        /// Persons 1 to N each did the same: <paramref name="theWeekBefore"/> of them two weeks ago, and
        /// <paramref name="people"/> of them last week.
        /// </summary>
        private static void Seed(ScratchDatabase db, int people, int theWeekBefore = 30)
        {
            var lastWeek = MondayOf(DateTime.UtcNow.Date).AddDays(-7);
            var officeColumns = string.Join(", ", ReportsAPIController.OfficeAppCatalogue.Select(a => a.Column)
                .Concat(ReportsAPIController.OfficePlatformCatalogue.Select(p => p.Value))
                .Select(column => $"[{column}] bit NOT NULL DEFAULT 0"));
            db.Execute($@"
CREATE TABLE dbo.audit_events (id uniqueidentifier NOT NULL, time_stamp datetime NOT NULL, operation_id int NULL, user_id int NULL);
CREATE TABLE dbo.event_meta_sharepoint (event_id uniqueidentifier NOT NULL);
CREATE TABLE dbo.event_operations (id int NOT NULL, operation_name nvarchar(100) NULL);
CREATE TABLE dbo.sessions (id int NOT NULL, user_id int NOT NULL);
CREATE TABLE dbo.hits (session_id int NOT NULL, hit_timestamp datetime NOT NULL);
CREATE TABLE dbo.call_records ([start] datetime NOT NULL, [end] datetime NOT NULL, organizer_id int NULL);
CREATE TABLE dbo.sent_emails (sent_date datetime NOT NULL, user_id int NOT NULL);
CREATE TABLE dbo.platform_user_activity_log (user_id int NOT NULL, [date] datetime NOT NULL, {officeColumns});
CREATE TABLE #actors (id uniqueidentifier NOT NULL, user_id int NOT NULL, at datetime NOT NULL);
WITH n AS (SELECT TOP 30 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns)
INSERT INTO #actors
SELECT NEWID(), i, '{lastWeek.AddDays(-6):yyyy-MM-ddTHH:mm:ss}' FROM n WHERE i <= {theWeekBefore}
UNION ALL SELECT NEWID(), i, '{lastWeek.AddDays(2):yyyy-MM-ddTHH:mm:ss}' FROM n WHERE i <= {people};
INSERT INTO dbo.event_operations VALUES (1, N'FileAccessed');
INSERT INTO dbo.audit_events SELECT id, at, 1, user_id FROM #actors;
UPDATE #actors SET id = NEWID();
INSERT INTO dbo.audit_events SELECT id, at, 1, user_id FROM #actors;
INSERT INTO dbo.event_meta_sharepoint SELECT id FROM dbo.audit_events;
INSERT INTO dbo.sessions SELECT DISTINCT user_id, user_id FROM #actors;
INSERT INTO dbo.hits SELECT user_id, at FROM #actors CROSS JOIN (VALUES (1), (2), (3)) AS views(n);
INSERT INTO dbo.call_records SELECT at, DATEADD(minute, 30, at), user_id FROM #actors;
INSERT INTO dbo.sent_emails SELECT at, user_id FROM #actors;
INSERT INTO dbo.platform_user_activity_log (user_id, [date], word, windows) SELECT user_id, at, 1, 1 FROM #actors;");
        }

        private static ReportChart Weekly(params double?[] values) => new ReportChart
        {
            Type = "timeseries",
            Series = new List<ReportSeries>
            {
                new ReportSeries
                {
                    Name = "Activity",
                    Points = values.Select((value, i) => new ReportTimePoint { WeekStart = Monday.AddDays(7 * i), Value = value }).ToList(),
                },
            },
        };

        private static List<ReportsAPIController.WeekPeopleRow> Counted(params int[] people) => people
            .Select((count, i) => new ReportsAPIController.WeekPeopleRow { WeekStart = Monday.AddDays(7 * i), People = count }).ToList();

        private static double?[] Values(ReportChart chart) => chart.Series[0].Points.Select(p => p.Value).ToArray();

        private static ReportChart Bars(params ReportCategory[] bars) => new ReportChart { Type = "bar", Categories = bars.ToList() };

        private static ReportCategory People(string label, int people) => new ReportCategory { Label = label, Value = people, People = people };

        private sealed class Contexts : IAnalyticsDbContextFactory
        {
            private readonly string _connection;
            public Contexts(string connection) => _connection = connection;
            public AnalyticsEntitiesContext Create() => new Context(_connection);
        }

        private sealed class Context : AnalyticsEntitiesContext
        {
            static Context() => Database.SetInitializer<Context>(null);
            public Context(string connection) : base(new SqlConnection(connection)) { }
        }
    }
}
