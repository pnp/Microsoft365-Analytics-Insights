extern alias AnalyticsWeb;

using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Http;
using Common.Entities.State;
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
using ReportSeriesWarning = AnalyticsWeb::Web.AnalyticsWeb.Models.ReportSeriesWarning;
using ReportScopeResolver = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.ReportScopeResolver;
using ReportsAPIController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.ReportsAPIController;

namespace Tests.UnitTests
{
    [TestClass]
    public class ReportsAPIControllerTests
    {
        [TestMethod]
        public async Task WeeklyCancellationDuringFactsStopsTheRemainingQueriesAndDoesNotPublish()
        {
            using (var cancellation = new CancellationTokenSource())
            {
                var store = new UsageReportCoverageStore(new InMemoryKeyValueStore(), true);
                var week = new DateTime(2024, 1, 1);
                var queries = 0;
                var chart = ReportsAPIController.UsageCharts(week, new List<DateTime> { week }, store, _ =>
                {
                    queries++;
                    cancellation.Cancel();
                    return Task.FromCanceled<List<ReportsAPIController.UsageWeekRow>>(cancellation.Token);
                }, cancellation.Token).Single();
                await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => chart);
                Assert.AreEqual(1, queries);
            }
        }

        [TestMethod]
        public void FirstWorkloadTimeout_DoesNotAbandonTheRemainingWorkloads()
        {
            // The workloads run in a fixed order and the first one is not special. Bailing out on the
            // first timeout left rowsBySeries empty, so the chart errored anyway - defeating the whole
            // point of partial rendering. Keep going until something has actually been retrieved.
            var noRowsYet = new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>>();

            Assert.IsFalse(
                ReportsAPIController.ShouldStopAfterSeriesFailure(TimeoutException(), noRowsYet),
                "A timeout on the first workload must not stop the others - that would blank the chart.");

            // A workload that returned zero rows is not data to draw either.
            var emptySeries = new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>>
            {
                new KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>(
                    "Teams", new List<ReportsAPIController.WeekValueRow>()),
            };
            Assert.IsFalse(
                ReportsAPIController.ShouldStopAfterSeriesFailure(TimeoutException(), emptySeries),
                "An empty series is nothing to render, so keep trying the remaining workloads.");
        }

        [TestMethod]
        public void UsageWeekCoverage_ConfirmedEmptyDaysCompleteTheWeekAndProduceZeroWhenAllEmpty()
        {
            var week = new DateTime(2026, 8, 10);
            var outcomes = new Dictionary<DateTime, string>();
            var dailyRows = new List<ReportsAPIController.UsageWeekRow>();
            for (var day = 0; day < 7; day++)
            {
                var date = week.AddDays(day);
                var isEmpty = day == 6;
                outcomes[date] = isEmpty
                    ? Common.Entities.State.UsageReportCoverageStore.Empty
                    : Common.Entities.State.UsageReportCoverageStore.Complete;
                dailyRows.Add(new ReportsAPIController.UsageWeekRow
                {
                    WeekStart = week,
                    CoverageDate = date,
                    HasRows = !isEmpty,
                    Value = 4,
                });
            }

            var partiallyActive = ReportsAPIController.AggregateUsageWeekRows(dailyRows, outcomes);
            Assert.AreEqual(1, partiallyActive.WeeklyRows.Count);
            Assert.AreEqual(4d, partiallyActive.WeeklyRows[0].Value);
            Assert.AreEqual(0, partiallyActive.IncompleteWeeks.Count,
                "A day confirmed empty by the importer is covered, not a missing import.");

            foreach (var row in dailyRows)
            {
                row.HasRows = false;
                row.Value = 0;
            }
            foreach (var date in outcomes.Keys.ToList()) outcomes[date] = Common.Entities.State.UsageReportCoverageStore.Empty;
            var allEmpty = ReportsAPIController.AggregateUsageWeekRows(dailyRows, outcomes);
            Assert.AreEqual(1, allEmpty.WeeklyRows.Count);
            Assert.AreEqual(0d, allEmpty.WeeklyRows[0].Value);
            Assert.AreEqual(0, allEmpty.IncompleteWeeks.Count);
        }

        [TestMethod]
        public void UsageWeekCoverage_PartialOutcomeIsNotCompleteButMissingOutcomeKeepsHistoricalRowFallback()
        {
            var week = new DateTime(2026, 8, 10);
            var dailyRows = Enumerable.Range(0, 7).Select(day => new ReportsAPIController.UsageWeekRow
            {
                WeekStart = week,
                CoverageDate = week.AddDays(day),
                HasRows = true,
                Value = 4,
            }).ToList();
            var outcomes = Enumerable.Range(0, 7).ToDictionary(
                day => week.AddDays(day),
                _ => Common.Entities.State.UsageReportCoverageStore.Complete);
            outcomes[week.AddDays(3)] = Common.Entities.State.UsageReportCoverageStore.Incomplete;

            var partial = ReportsAPIController.AggregateUsageWeekRows(dailyRows, outcomes);
            Assert.AreEqual(1, partial.WeeklyRows.Count, "Existing rows remain charted as a lower-bound value.");
            CollectionAssert.AreEqual(new[] { week }, partial.IncompleteWeeks);

            outcomes[week.AddDays(3)] = null;
            var historic = ReportsAPIController.AggregateUsageWeekRows(dailyRows, outcomes);
            Assert.AreEqual(0, historic.IncompleteWeeks.Count,
                "A day predating the ledger retains the old row-presence completeness rule.");

            outcomes.Remove(week.AddDays(3));
            CollectionAssert.AreEqual(new[] { week }, ReportsAPIController.AggregateUsageWeekRows(dailyRows, outcomes).IncompleteWeeks,
                "An unread date cannot use the historical fallback.");
            var unavailable = ReportsAPIController.AggregateUsageWeekRows(dailyRows, new Dictionary<DateTime, string>());
            Assert.AreEqual(4d, unavailable.WeeklyRows.Single().Value);
            CollectionAssert.AreEqual(new[] { week }, unavailable.IncompleteWeeks,
                "An unavailable ledger is not a confirmed key miss: it may hide a purge.");
        }

        [TestMethod]
        public void TimeoutStopsRemainingWorkloads_OnceSomethingCanBeDrawn()
        {
            var week = new DateTime(2026, 8, 10);
            var populated = new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>>
            {
                Series("Teams", week),
            };

            Assert.IsTrue(
                ReportsAPIController.ShouldStopAfterSeriesFailure(TimeoutException(), populated),
                "With data already retrieved, stop rather than waiting on more timeouts.");
        }

        [TestMethod]
        public void NonTimeoutFailure_NeverStopsTheRemainingWorkloads()
        {
            var week = new DateTime(2026, 8, 10);
            var populated = new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>>
            {
                Series("Teams", week),
            };

            Assert.IsFalse(
                ReportsAPIController.ShouldStopAfterSeriesFailure(
                    new InvalidOperationException("bad column"), populated),
                "A workload-specific error says nothing about the other workloads.");
        }

        private static Exception TimeoutException()
        {
            return new Exception("outer", new TimeoutException("The wait operation timed out"));
        }

        [TestMethod]
        public void CompleteMultiTimeSeries_QueryFailureKeepsSuccessfulWorkloads()
        {
            var week = new DateTime(2026, 8, 10);
            var chart = Chart();
            var rows = new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>>
            {
                Series("Teams", week),
            };

            var result = ReportsAPIController.CompleteMultiTimeSeries(
                chart,
                rows,
                new List<string> { "Outlook: query timed out" },
                new List<DateTime> { week },
                new List<ReportSeriesWarning>
                {
                    new ReportSeriesWarning { Series = "Outlook", Reason = "loadFailed", Error = "query timed out" },
                });

            Assert.IsNull(result.Error);
            Assert.AreEqual(1, result.Series.Count);
            Assert.AreEqual("Teams", result.Series[0].Name);
            StringAssert.Contains(result.Warning, "Outlook: query timed out");
            Assert.AreEqual("loadFailed", result.SeriesWarnings.Single().Reason);
            Assert.AreEqual("Outlook", result.SeriesWarnings.Single().Series);
            Assert.AreEqual("query timed out", result.SeriesWarnings.Single().Error);
        }

        [TestMethod]
        public void CompleteMultiTimeSeries_EmptyWorkloadDoesNotBlockPopulatedWorkloads()
        {
            var week = new DateTime(2026, 8, 10);
            var chart = Chart();
            var rows = new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>>
            {
                Series("Teams", week),
                new KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>(
                    "Viva Engage",
                    new List<ReportsAPIController.WeekValueRow>()),
            };

            var result = ReportsAPIController.CompleteMultiTimeSeries(
                chart,
                rows,
                new List<string>(),
                new List<DateTime> { week });

            Assert.IsNull(result.Error);
            Assert.AreEqual(1, result.Series.Count);
            Assert.AreEqual("Teams", result.Series[0].Name);
            StringAssert.Contains(result.Warning, "Viva Engage: no settled usage data");
            Assert.AreEqual("noSettledData", result.SeriesWarnings.Single().Reason);
            Assert.AreEqual("Viva Engage", result.SeriesWarnings.Single().Series);
        }

        [TestMethod]
        public void CompleteMultiTimeSeries_AllWorkloadsEmptyReturnsError()
        {
            var week = new DateTime(2026, 8, 10);
            var chart = Chart();
            var rows = new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>>
            {
                new KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>(
                    "Viva Engage",
                    new List<ReportsAPIController.WeekValueRow>()),
            };

            var result = ReportsAPIController.CompleteMultiTimeSeries(
                chart,
                rows,
                new List<string>(),
                new List<DateTime> { week });

            Assert.IsNotNull(result.Error);
            Assert.AreEqual("noWorkloadSeriesLoaded", result.ErrorKey);
            Assert.AreEqual("noSettledData", result.SeriesWarnings.Single().Reason);
            Assert.IsNull(result.Series);
        }

        [TestMethod]
        public void CompleteMultiTimeSeries_StaleWorkloadDoesNotTruncateTheOthers()
        {
            // A workload with history but no recent rows (e.g. its loader keeps failing) used to drag
            // the whole chart back to ITS last week, silently cutting months off every other workload
            // with no warning at all. It must now keep its own gap instead.
            var week1 = new DateTime(2026, 6, 1);
            var week2 = new DateTime(2026, 6, 8);
            var week3 = new DateTime(2026, 6, 15);
            var chart = Chart();

            var teams = new KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>(
                "Teams",
                new List<ReportsAPIController.WeekValueRow>
                {
                    new ReportsAPIController.WeekValueRow { WeekStart = week1, Value = 1 },
                    new ReportsAPIController.WeekValueRow { WeekStart = week2, Value = 2 },
                    new ReportsAPIController.WeekValueRow { WeekStart = week3, Value = 3 },
                });

            // Stale: stopped after the first week.
            var stale = Series("Viva Engage", week1);

            var result = ReportsAPIController.CompleteMultiTimeSeries(
                chart,
                new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>> { teams, stale },
                new List<string>(),
                new List<DateTime> { week1, week2, week3 });

            Assert.IsNull(result.Error);
            Assert.AreEqual(2, result.Series.Count);

            var teamsSeries = result.Series.Single(s => s.Name == "Teams");
            Assert.AreEqual(3, teamsSeries.Points.Count,
                "The healthy workload must keep every week; a stale workload must not truncate it.");
            Assert.AreEqual(3, teamsSeries.Points[2].Value,
                "The healthy workload's most recent week must still be charted.");

            var staleSeries = result.Series.Single(s => s.Name == "Viva Engage");
            Assert.AreEqual(3, staleSeries.Points.Count);
            Assert.IsNull(staleSeries.Points[2].Value,
                "The stale workload's missing weeks must be gaps, not zeroes.");

            StringAssert.Contains(result.Warning, "Viva Engage",
                "A workload that stopped producing data must be reported, not silently truncated.");
            Assert.AreEqual("noSettledDataForWeek", result.SeriesWarnings.Single().Reason);
            Assert.AreEqual(week3, result.SeriesWarnings.Single().Week);
        }

        [TestMethod]
        public void CompleteMultiTimeSeries_TrimsTrailingWeeksNoWorkloadHasSettled()
        {
            // The trailing trim still has to happen: the newest week(s) commonly have no settled data
            // for anyone yet, and charting them would draw a false collapse to zero.
            var week1 = new DateTime(2026, 6, 1);
            var unsettled = new DateTime(2026, 6, 8);
            var chart = Chart();

            var result = ReportsAPIController.CompleteMultiTimeSeries(
                chart,
                new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>> { Series("Teams", week1) },
                new List<string>(),
                new List<DateTime> { week1, unsettled });

            Assert.IsNull(result.Error);
            Assert.AreEqual(1, result.Series[0].Points.Count,
                "A trailing week no workload has settled data for must be trimmed off the spine.");
        }

        [TestMethod]
        public void CompleteMultiTimeSeries_AWeekMissingADayOfReportsIsDrawnButFlaggedIncomplete()
        {
            // A week with a day's report not imported is drawn from the days it has - a floor, not the week's
            // figure - and must say so, rather than reading as a fall in activity or being zero-filled.
            var complete = new DateTime(2026, 6, 1);
            var missingADay = new DateTime(2026, 6, 8);
            var teams = new KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>(
                "Teams",
                new List<ReportsAPIController.WeekValueRow>
                {
                    new ReportsAPIController.WeekValueRow { WeekStart = complete, Value = 3 },
                    new ReportsAPIController.WeekValueRow { WeekStart = missingADay, Value = 2 },
                });

            var result = ReportsAPIController.CompleteMultiTimeSeries(
                Chart(),
                new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>> { teams },
                new List<string>(),
                new List<DateTime> { complete, missingADay },
                null,
                new Dictionary<string, List<DateTime>> { { "Teams", new List<DateTime> { missingADay } } });

            Assert.IsNull(result.Error);
            var points = result.Series.Single().Points;
            Assert.IsFalse(points[0].Incomplete, "A week whose every day was imported is not flagged.");
            Assert.AreEqual(3d, points[0].Value);
            Assert.IsTrue(points[1].Incomplete, "A week missing a day of reports must be flagged incomplete.");
            Assert.AreEqual(2d, points[1].Value, "It is still drawn, from the days that were imported - never zero-filled.");

            var warning = result.SeriesWarnings.Single();
            Assert.AreEqual("incompleteWeeks", warning.Reason);
            Assert.AreEqual("Teams", warning.Series);
            Assert.AreEqual(missingADay, warning.Week);
            Assert.AreEqual(1, warning.Count);
            StringAssert.Contains(result.Warning, "Counts for those weeks may be too low");

            // Teams is charted, so it must not be reported as an unavailable series (#816).
            Assert.AreEqual("incompleteWeeks", result.WarningKey);
            Assert.IsFalse(result.Warning.Contains("unavailable"), result.Warning);

            var json = JsonConvert.SerializeObject(points);
            Assert.AreEqual(1, json.Split(new[] { "\"incomplete\":true" }, StringSplitOptions.None).Length - 1,
                "Only the incomplete week carries the flag on the wire.");
        }

        [TestMethod]
        public void CompleteMultiTimeSeries_EveryDayImported_RaisesNoIncompleteWarning()
        {
            var week = new DateTime(2026, 6, 1);

            var result = ReportsAPIController.CompleteMultiTimeSeries(
                Chart(),
                new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>> { Series("Teams", week) },
                new List<string>(),
                new List<DateTime> { week },
                null,
                new Dictionary<string, List<DateTime>> { { "Teams", new List<DateTime>() } });

            Assert.IsNull(result.Warning);
            Assert.IsNull(result.WarningKey);
            Assert.IsNull(result.SeriesWarnings);
            Assert.IsFalse(result.Series.Single().Points.Single().Incomplete);
        }

        [TestMethod]
        public void CompleteMultiTimeSeries_KeysTheWarningByWhatIsWrong()
        {
            // An unavailable series and a charted series with incomplete weeks are different facts, and
            // the SPA words each from this key: one sentence each, never one listed as the other.
            var week = new DateTime(2026, 6, 1);
            var weeks = new List<DateTime> { week };

            var unavailable = ReportsAPIController.CompleteMultiTimeSeries(
                Chart(),
                new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>>
                {
                    Series("Teams", week),
                    new KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>("Outlook", new List<ReportsAPIController.WeekValueRow>()),
                },
                new List<string>(),
                weeks);
            Assert.AreEqual("seriesUnavailable", unavailable.WarningKey);
            StringAssert.StartsWith(unavailable.Warning, "Some workload series are unavailable: Outlook");

            var both = ReportsAPIController.CompleteMultiTimeSeries(
                Chart(),
                new List<KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>>
                {
                    Series("Teams", week),
                    new KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>("Outlook", new List<ReportsAPIController.WeekValueRow>()),
                },
                new List<string>(),
                weeks,
                null,
                new Dictionary<string, List<DateTime>> { { "Teams", new List<DateTime> { week } } });
            Assert.AreEqual("seriesUnavailableAndIncompleteWeeks", both.WarningKey);
            StringAssert.StartsWith(both.Warning, "Some workload series are unavailable: Outlook: no settled usage data. Some weeks are incomplete: Teams:");
            CollectionAssert.AreEquivalent(
                new[] { "noSettledData", "incompleteWeeks" },
                both.SeriesWarnings.Select(w => w.Reason).ToList());
        }

        [TestMethod]
        public void CopilotQueries_NeverForceAJoinHint()
        {
            // Measured at 4m audit_events rows: a forced INNER MERGE JOIN degrades to a full scan
            // (a flat 73,857 logical reads) at every window from 30d up, versus 5,210-14,799 for the
            // natural join. Pin the natural join so a hint can't be reintroduced without re-measuring.
            var today = new DateTime(2026, 8, 14);
            var wideUsersSql = ReportsAPIController.BuildCopilotUsersQuery(
                today.AddDays(-90),
                today);

            StringAssert.Contains(wideUsersSql, "INNER JOIN dbo.audit_events");
            Assert.IsFalse(wideUsersSql.Contains("MERGE JOIN"),
                "A forced MERGE JOIN scans all of audit_events; the optimiser must be left to choose.");
            StringAssert.Contains(wideUsersSql, "OPTION (RECOMPILE)");
        }

        [TestMethod]
        public void CopilotJoinSelection_IsAlwaysTheNaturalJoin()
        {
            var today = new DateTime(2026, 8, 14);

            foreach (var days in new[] { 30, 45, 90, 180, 365 })
            {
                foreach (var hasAgentFilter in new[] { true, false })
                {
                    Assert.AreEqual(
                        ReportsAPIController.CopilotAuditNaturalJoin,
                        ReportsAPIController.SelectCopilotAuditJoin(
                            today.AddDays(-days),
                            hasAgentFilter,
                            today),
                        $"Window {days}d (agent filter: {hasAgentFilter}) must use the natural join.");
                }
            }
        }

        #region Copilot prompt insight charts (issue #312)

        [TestMethod]
        public void OfficeAppMatrices_CountTheDistinctPeopleBehindEachColumn()
        {
            StringAssert.Contains(ReportsAPIController.AppByDepartmentQuery(), "ActivePeople AS ColumnPeople");
            StringAssert.Contains(ReportsAPIController.AppByDomainQuery(), "ActivePeople AS ColumnPeople");
        }

        [TestMethod]
        public void WithoutSmallGroups_HoldsDepartmentGridCellsAndColumnsToFivePeople_OnACopy()
        {
            var grid = new ReportChart
            {
                Key = "office-apps-by-department",
                Type = "matrix",
                Matrix = new ReportMatrix
                {
                    Rows = new List<string> { "Word", "OneNote" },
                    Columns = new List<string> { "Πωλήσεις", "Contoso Tiny" },
                    Cells = new List<ReportMatrixCell>
                    {
                        new ReportMatrixCell { Row = "Word", Column = "Πωλήσεις", Value = 30 },
                        new ReportMatrixCell { Row = "OneNote", Column = "Πωλήσεις", Value = 2 },
                        new ReportMatrixCell { Row = "Word", Column = "Contoso Tiny", Value = 3 },
                    },
                    ColumnPeople = new Dictionary<string, int> { ["Πωλήσεις"] = 31, ["Contoso Tiny"] = 3 },
                },
            };
            var trend = new ReportChart { Type = "timeseries" };
            var area = new ReportAreaData { Area = "office-apps", Charts = new List<ReportChart> { grid, trend } };
            var trimmed = area.WithoutSmallGroups(5);

            var trimmedGrid = trimmed.Charts[0].Matrix;
            CollectionAssert.AreEqual(new[] { "Πωλήσεις" }, trimmedGrid.Columns.ToArray(), "A department of three is those three.");
            Assert.AreEqual(1, trimmed.Charts[0].WithheldItems);
            Assert.AreEqual(5, trimmed.Charts[0].MinimumGroupSize);
            Assert.AreEqual(30d, trimmedGrid.Cells.Single(c => c.Row == "Word").Value);
            var oneNote = trimmedGrid.Cells.Single(c => c.Row == "OneNote");
            Assert.IsTrue(oneNote.Withheld, "Two people's OneNote use is withheld...");
            Assert.IsNull(oneNote.Value, "...and never sent as a number, nor left out to read as zero.");
            Assert.IsFalse(trimmedGrid.Cells.Any(c => c.Column == "Contoso Tiny"));
            Assert.AreSame(trend, trimmed.Charts[1], "A chart that counts nobody is untouched.");

            var json = JsonConvert.SerializeObject(trimmed);
            Assert.IsFalse(json.Contains("Contoso Tiny"));
            Assert.IsFalse(json.Contains("columnPeople") || json.Contains("\"people\""), "The people counts only decide; they are never sent.");

            // The cached area is never edited: a See PII reader is served it as it was.
            Assert.AreEqual(2, area.Charts[0].Matrix.Columns.Count);
            Assert.AreEqual(2d, area.Charts[0].Matrix.Cells.Single(c => c.Row == "OneNote").Value);
            Assert.IsNull(area.Charts[0].MinimumGroupSize);
        }

        [DataTestMethod]
        [DataRow("office-apps-by-department", false)]
        [DataRow("office-apps-by-domain", false)]
        [DataRow("office-apps-by-domain", true)]
        public async Task OfficeAppPopularity_WithholdsTotalsNotExplainedByBothPublishedBreakdowns(string breakdown, bool otherUnavailable)
        {
            var popularity = new ReportChart
            {
                Key = "office-apps-popularity",
                Type = "bar",
                Categories = new List<ReportCategory>
                {
                    new ReportCategory { Label = "Word", Value = 11 },
                    new ReportCategory { Label = "Excel", Value = 5 },
                    new ReportCategory { Label = "Outlook", Value = 13 },
                    new ReportCategory { Label = "PowerPoint", Value = 11 },
                    new ReportCategory { Label = "OneNote", Value = 3 },
                    new ReportCategory { Label = "Teams", Value = 7 },
                },
            };
            var matrix = new ReportMatrix
            {
                Rows = popularity.Categories.Select(c => c.Label).ToList(),
                Columns = new List<string> { "Contoso Group", "Contoso Other Group", "Contoso Small Group" },
                ColumnPeople = new Dictionary<string, int>
                {
                    ["Contoso Group"] = 20,
                    ["Contoso Other Group"] = 10,
                    ["Contoso Small Group"] = 3,
                },
                Cells = new List<ReportMatrixCell>
                {
                    new ReportMatrixCell { Row = "Word", Column = "Contoso Group", Value = 8 },
                    new ReportMatrixCell { Row = "Word", Column = "Contoso Small Group", Value = 3 },
                    new ReportMatrixCell { Row = "Excel", Column = "Contoso Group", Value = 5 },
                    new ReportMatrixCell { Row = "Outlook", Column = "Contoso Group", Value = 8 },
                    new ReportMatrixCell { Row = "PowerPoint", Column = "Contoso Group", Value = 8 },
                    new ReportMatrixCell { Row = "PowerPoint", Column = "Contoso Other Group", Value = 3 },
                    new ReportMatrixCell { Row = "OneNote", Column = "Contoso Group", Value = 3 },
                    new ReportMatrixCell { Row = "Teams", Column = "Contoso Group", Value = 7 },
                    new ReportMatrixCell { Row = "Teams", Column = "Contoso Other Group", Value = 3 },
                },
            };
            var other = breakdown == "office-apps-by-department" ? "office-apps-by-domain" : "office-apps-by-department";
            var area = new ReportAreaData
            {
                Area = "office-apps",
                Months = 3,
                Charts = new List<ReportChart>
                {
                    popularity,
                    new ReportChart { Key = breakdown, Type = "matrix", Matrix = matrix },
                    otherUnavailable
                        ? new ReportChart { Key = other, Type = "matrix", Error = "Query timed out" }
                        : new ReportChart
                        {
                            Key = other,
                            Type = "matrix",
                            Matrix = new ReportMatrix
                            {
                                Rows = matrix.Rows,
                                Columns = new List<string> { "Contoso Group" },
                                ColumnPeople = new Dictionary<string, int> { ["Contoso Group"] = 20 },
                                Cells = popularity.Categories.Select(c =>
                                    new ReportMatrixCell { Row = c.Label, Column = "Contoso Group", Value = c.Value }).ToList(),
                            },
                        },
                },
            };

            using (var cache = new MemoryCache("OfficeAppsPrivacy"))
            {
                cache.Set("Reports::Area::office-apps::3::scope=all", area, ObjectCache.InfiniteAbsoluteExpiration);
                var (reader, readerCache) = await ReadCachedOfficeAppArea(cache, false);

                // Word has a dropped column, PowerPoint a withheld cell, and Outlook a remainder
                // that could come from beyond the column cap. Teams agrees only if a withheld cell
                // is treated as zero, which is not the same as a cell absent from the matrix.
                CollectionAssert.AreEqual(otherUnavailable ? Array.Empty<string>() : new[] { "Excel" },
                    reader.Charts[0].Categories.Select(c => c.Label).ToArray());
                if (!otherUnavailable) Assert.AreEqual(5d, reader.Charts[0].Categories.Single().Value);
                Assert.AreEqual(5, reader.Charts[0].MinimumGroupSize);
                Assert.AreEqual(0, reader.Charts[0].WithheldItems);
                Assert.AreEqual(8d, reader.Charts[1].Matrix.Cells.Single(c => c.Row == "Word").Value);
                Assert.IsTrue(reader.Charts[1].Matrix.Cells.Single(c => c.Row == "PowerPoint" && c.Column == "Contoso Other Group").Withheld);
                Assert.IsTrue(readerCache?.NoStore == true && readerCache.Private);

                var (privileged, privilegedCache) = await ReadCachedOfficeAppArea(cache, true);
                CollectionAssert.AreEqual(new[] { 11d, 5d, 13d, 11d, 3d, 7d },
                    privileged.Charts[0].Categories.Select(c => c.Value).ToArray());
                Assert.IsNull(privileged.Charts[0].MinimumGroupSize);
                Assert.AreEqual(3d, privileged.Charts[1].Matrix.Cells.Single(c => c.Row == "Word" && c.Column == "Contoso Small Group").Value);
                Assert.IsTrue(privilegedCache?.NoStore == true && privilegedCache.Private);
            }
        }

        private static async Task<(ReportAreaData, CacheControlHeaderValue)> ReadCachedOfficeAppArea(ObjectCache cache, bool seePii)
        {
            var scope = new ReportScopeResolver(GlobalFilterProviders.None, CachedUserDirectorySource.Default);
            using (var controller = new ReportsAPIController(scope, () => false, cache: cache))
            using (var configuration = new HttpConfiguration())
            using (var request = new HttpRequestMessage(HttpMethod.Get, "https://contoso.example/api/Reports/office-apps"))
            {
                configuration.Properties[typeof(PortalAccessPolicy)] = PortalAccessPolicy.Enforcing;
                request.SetConfiguration(configuration);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                controller.Request = request;
                controller.Configuration = configuration;
                controller.User = seePii ? PortalTestHost.SignedIn(PortalRoles.SeePii) : PortalTestHost.SignedIn();
                using (var response = await (await controller.OfficeApps()).ExecuteAsync(CancellationToken.None))
                {
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    return (JsonConvert.DeserializeObject<ReportAreaData>(await response.Content.ReadAsStringAsync()),
                        response.Headers.CacheControl);
                }
            }
        }

        [TestMethod]
        public void KeyPhrasesQuery_AggregatesAndCapsInSql()
        {
            // copilot_interaction_keywords is ~10 rows per scored prompt, so a million prompts is ~10M
            // rows. This MUST be a SQL-side TOP N aggregate - fetching rows to count them client-side
            // would pull the whole link table into the web app.
            var sql = ReportsAPIController.BuildCopilotKeyPhrasesQuery(top: 40);

            StringAssert.Contains(sql, "TOP 40");
            StringAssert.Contains(sql, "GROUP BY");
            StringAssert.Contains(sql, "COUNT_BIG(*)");
            StringAssert.Contains(sql, "dbo.copilot_interaction_keywords");
            StringAssert.Contains(sql, "dbo.keywords");
            StringAssert.Contains(sql, "OPTION (RECOMPILE)");

            // Bounded by the reporting window, not the whole table.
            StringAssert.Contains(sql, "i.created_utc >= @from");
        }

        [TestMethod]
        public void SentimentQuery_AveragesScoredPrompts_AndCountsThePeriodsPromptsInTheSamePass()
        {
            // An unscored prompt is not an unhappy one. The score is the confidence that the wording is positive, so counting
            // NULL as 0 would drag the mean down in proportion to how much of the data was never scored.
            var sql = ReportsAPIController.BuildCopilotSentimentQuery();

            StringAssert.Contains(sql, "AVG(i.sentiment_score)");
            Assert.IsFalse(sql.Contains("ISNULL") || sql.Contains("COALESCE"), "AVG leaves NULLs out; nothing may turn them into a score.");

            // The coverage beside the line, from the same read of the window rather than a second query.
            StringAssert.Contains(sql, "COUNT_BIG(i.sentiment_score) AS Scored");
            StringAssert.Contains(sql, "COUNT_BIG(*) AS Prompts");

            // Only user prompts are ever scored, so only they are counted: Copilot's responses would halve the coverage. The
            // prompt type's id is resolved once, before the scan, rather than joined to every row of the window.
            StringAssert.Contains(sql,
                "DECLARE @promptType int = (SELECT t.id FROM dbo.copilot_interaction_types AS t WHERE t.[name] = N'userPrompt');");
            StringAssert.Contains(sql, "i.interaction_type_id = @promptType");
            Assert.IsFalse(sql.Contains("JOIN"), "The type table is read once for its id, not joined to the interactions.");

            StringAssert.Contains(sql, "i.created_utc >= @from");
            StringAssert.Contains(sql, "OPTION (RECOMPILE)");
        }

        [TestMethod]
        public void SentimentCoverage_IsThePeriodsScoredPromptsOutOfAllOfThem()
        {
            var coverage = ReportsAPIController.SentimentCoverage(new[]
            {
                new ReportsAPIController.SentimentWeekRow { WeekStart = new DateTime(2026, 6, 1), Value = 0.5, Scored = 2, Prompts = 4 },
                new ReportsAPIController.SentimentWeekRow { WeekStart = new DateTime(2026, 6, 8), Value = null, Scored = 0, Prompts = 3_000_000_000 },
            });

            Assert.AreEqual(2L, coverage.Scored);
            Assert.AreEqual(3_000_000_004L, coverage.Total, "A large tenant's prompts outgrow an int.");

            var none = ReportsAPIController.SentimentCoverage(new ReportsAPIController.SentimentWeekRow[0]);
            Assert.AreEqual(0L, none.Scored);
            Assert.AreEqual(0L, none.Total, "A period without prompts is a coverage of none, which the page says, not a missing one.");
        }

        [TestMethod]
        public void Coverage_IsSentOnlyWithTheChartThatHasIt()
        {
            var languages = JsonConvert.SerializeObject(new ReportChart { Key = "copilot-languages", Type = "category" });
            Assert.IsFalse(languages.Contains("coverage"));

            var sentiment = JsonConvert.SerializeObject(new ReportChart
            {
                Key = "copilot-sentiment",
                Type = "timeseries",
                Coverage = new ReportChartCoverage { Scored = 250, Total = 1000 },
            });
            StringAssert.Contains(sentiment, "\"coverage\":{\"scored\":250,\"total\":1000}");
        }

        [TestMethod]
        public void LanguagesQuery_IsBoundedAndIgnoresUndetected()
        {
            var sql = ReportsAPIController.BuildCopilotLanguagesQuery(top: 8);

            StringAssert.Contains(sql, "TOP 8");
            StringAssert.Contains(sql, "dbo.languages");
            StringAssert.Contains(sql, "i.language_id IS NOT NULL");
            StringAssert.Contains(sql, "i.created_utc >= @from");
            StringAssert.Contains(sql, "OPTION (RECOMPILE)");
        }

        [TestMethod]
        public void PromptInsightQueries_ReadInteractionHistoryNotTheAuditLog()
        {
            // These three are the ONLY Copilot charts sourced from the opt-in Graph interaction-history
            // import. The rest of the tab reads copilot_chats/audit_events. Mixing them up would silently
            // report on a different population.
            var queries = new[]
            {
                ReportsAPIController.BuildCopilotKeyPhrasesQuery(),
                ReportsAPIController.BuildCopilotSentimentQuery(),
                ReportsAPIController.BuildCopilotLanguagesQuery(),
            };

            foreach (var sql in queries)
            {
                StringAssert.Contains(sql, "dbo.copilot_interactions");
                Assert.IsFalse(sql.Contains("copilot_chats"),
                    "Prompt insight charts must not read the audit-log Copilot tables.");
                Assert.IsFalse(sql.Contains("audit_events"),
                    "Prompt insight charts must not read the audit-log Copilot tables.");
            }
        }

        [TestMethod]
        public void CognitiveConfigured_IsSentToTheUiAsAJsonFlag()
        {
            // Issue #312 requires the three prompt-insight charts to be hidden WITH AN EXPLANATION when
            // cognitive services are not configured. The controller omits the charts; this flag is what
            // lets the page say why instead of three panels silently disappearing. The JSON name is a
            // contract with ReportsPage.tsx, which reads data.cognitiveConfigured - renaming the property
            // without the attribute would break the explanation and leave the original silent behaviour.
            var json = JsonConvert.SerializeObject(new ReportAreaData
            {
                Area = "copilot",
                Months = 3,
                CognitiveConfigured = false,
            });

            StringAssert.Contains(json, "\"cognitiveConfigured\":false");

            var round = JsonConvert.DeserializeObject<ReportAreaData>(json);
            Assert.IsFalse(round.CognitiveConfigured);

            // It must serialise when true as well - the UI distinguishes "configured but no data yet"
            // (charts present, each carrying its own no-data warning) from "not configured at all".
            StringAssert.Contains(
                JsonConvert.SerializeObject(new ReportAreaData { Area = "copilot", CognitiveConfigured = true }),
                "\"cognitiveConfigured\":true");
        }

        #endregion

        [TestMethod]
        public void QueryTimeoutDetection_RecognizesNestedTimeout()
        {
            var error = new InvalidOperationException(
                "EF wrapper",
                new TimeoutException("Query timed out"));

            Assert.IsTrue(ReportsAPIController.IsQueryTimeout(error));
            Assert.IsFalse(ReportsAPIController.IsQueryTimeout(new InvalidOperationException("Other failure")));
        }

        private static ReportChart Chart() => new ReportChart
        {
            Description = "Distinct users active in each completed week.",
        };

        private static KeyValuePair<string, List<ReportsAPIController.WeekValueRow>> Series(
            string name,
            DateTime week) =>
            new KeyValuePair<string, List<ReportsAPIController.WeekValueRow>>(
                name,
                new List<ReportsAPIController.WeekValueRow>
                {
                    new ReportsAPIController.WeekValueRow { WeekStart = week, Value = 1 },
                });
    }
}
