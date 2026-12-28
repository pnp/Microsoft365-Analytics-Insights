using Common.Entities.CopilotAdoption;
using Common.Entities.State;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    [TestClass]
    public class CopilotAdoptionAgentSchedulingTests
    {
        [TestMethod]
        public async Task QuietRollingPeriod_SchedulesYearAgoGrowthAndIndependentBuilders()
        {
            var service = new ScriptedService { AuthoringImported = true };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-500));
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-370));

            var analysis = await service.AnalyseAsync();

            Assert.IsFalse(analysis.Summary.DataSources.AuditAvailable);
            Assert.AreEqual(14, analysis.Summary.Agents.Growth.Count);
            Assert.AreEqual(1, analysis.Summary.Agents.Growth.Single(w => w.WindowsAgo == 13).ActiveAgents);
            Assert.AreEqual(10, analysis.Summary.AgentBuilders);
            Assert.IsNull(analysis.Summary.AgentBreadthAgentUsers);
            Assert.IsNull(analysis.Summary.AgentDepthInteractions);
            Assert.IsNull(analysis.AgentReachRows);
            AssertStep(analysis, CopilotAdoptionSteps.AgentReach, false);
            AssertStep(analysis, CopilotAdoptionSteps.AgentGrowth, false);
            Assert.IsFalse(analysis.Summary.Diagnostics.Steps.Any(s => s.Step == CopilotAdoptionSteps.AgentEstate),
                "Growth availability must not broaden the selected-period inventory gate.");
            Assert.IsFalse(service.Calls.Any(c => c.Sql == CopilotAdoptionSql.AgentReachSql()),
                "A quiet rolling window must not query person/agent pairs just to assess builders.");
            var growth = service.Calls.Single(c => c.Sql == CopilotAdoptionSql.AgentGrowthSql);
            Assert.AreEqual(392, ((DateTime)growth.Parameters["@seriesToExclusive"] - (DateTime)growth.Parameters["@seriesFrom"]).Days);
        }

        [TestMethod]
        public async Task NoImportedSources_StayUnknownWithoutGrowthOrBuilderFactReads()
        {
            var service = new ScriptedService();

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(0, analysis.Summary.Agents.Growth.Count);
            Assert.IsNull(analysis.Summary.AgentBuilders);
            Assert.IsNull(analysis.Summary.AgentBreadthAgentUsers);
            Assert.IsNull(analysis.Summary.AgentDepthInteractions);
            Assert.IsFalse(analysis.AgentBuildersAssessed);
            Assert.IsNull(analysis.Summary.Agents.AgentUsers);
            Assert.IsNull(analysis.Summary.Agents.AgentInteractions);
            Assert.IsNull(analysis.Summary.Agents.InteractionsPerAgentUser);
            Assert.IsFalse(service.Calls.Any(c => c.Sql == CopilotAdoptionSql.AgentGrowthAgentsSql
                || c.Sql == CopilotAdoptionSql.AgentGrowthSql || c.Sql == CopilotAdoptionSql.AgentGrowthBillingSql
                || c.Sql == CopilotAdoptionSql.AgentBuildersSql()));
            AssertStep(analysis, CopilotAdoptionSteps.AgentGrowth, false);
            AssertStep(analysis, CopilotAdoptionSteps.AgentReach, false);
        }

        [TestMethod]
        public async Task ImportedHistoryOlderThanTheSeries_KeepsQuietWindowsUnmeasured()
        {
            var service = new ScriptedService();
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-500));

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(14, analysis.Summary.Agents.Growth.Count);
            Assert.IsTrue(analysis.Summary.Agents.Growth.All(w => w.ActiveAgents == null),
                "A window without any Copilot data stays unknown even when older history exists.");
            Assert.IsNull(analysis.Summary.AgentBuilders);
            Assert.IsNull(analysis.Summary.AgentBreadthAgentUsers);
            AssertStep(analysis, CopilotAdoptionSteps.AgentGrowth, false);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task NormalAndHistoricalPeriods_KeepSelectedReachAndLatestGrowthScopes(bool historical)
        {
            var options = new CopilotAdoptionOptions { WindowDays = 28 };
            if (historical)
            {
                options.UsesExplicitDates = true;
                options.FromUtc = DateTime.UtcNow.Date.AddDays(-90);
                options.ToUtc = DateTime.UtcNow.Date.AddDays(-63);
                options.ToExclusiveUtc = options.ToUtc.Value.AddDays(1);
            }
            var service = new ScriptedService(options) { AuthoringImported = true };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(historical ? -75 : -7));

            var analysis = await service.AnalyseAsync();

            Assert.IsTrue(analysis.Summary.DataSources.AuditAvailable);
            Assert.AreEqual(14, analysis.Summary.Agents.Growth.Count);
            Assert.AreEqual(10, analysis.Summary.AgentBuilders);
            AssertStep(analysis, CopilotAdoptionSteps.AgentEstate, false);
            AssertStep(analysis, CopilotAdoptionSteps.AgentReach, false);
            AssertStep(analysis, CopilotAdoptionSteps.AgentGrowth, false);
            var selectedReach = service.Calls.First(c => c.Sql == CopilotAdoptionSql.AgentReachSql());
            Assert.AreEqual(analysis.Summary.FromUtc, selectedReach.Parameters["@from"]);
            var population = service.Calls.Single(c => c.Sql == CopilotAdoptionSql.AgentPeriodUsageSql(new int[0]));
            Assert.AreEqual(analysis.Summary.FromUtc, population.Parameters["@from"]);
            Assert.AreEqual(selectedReach.Parameters["@toExclusive"], population.Parameters["@toExclusive"]);
            var builders = service.Calls.Single(c => c.Sql == CopilotAdoptionSql.AgentBuildersSql());
            Assert.AreEqual(analysis.Summary.FromUtc, builders.Parameters["@from"]);
            var growth = service.Calls.Single(c => c.Sql == CopilotAdoptionSql.AgentGrowthSql);
            Assert.IsTrue((DateTime)growth.Parameters["@seriesToExclusive"] > DateTime.UtcNow.Date.AddDays(-7),
                "Growth stays anchored to the latest settled day, even for a historical selected period.");
        }

        [TestMethod]
        [DataRow("verified", "available")]
        [DataRow("changed", "teamsUnverified")]
        [DataRow("contradiction", "teamsUnverified")]
        [DataRow("missing", "teamsUnverified")]
        public async Task MeetingEvidence_RequiresTheSameTeamsCertificateBeforeAndAfterReadingFacts(string scenario, string status)
        {
            var start = DateTime.UtcNow.Date.AddDays(-40);
            var through = start.AddDays(6);
            var options = new CopilotAdoptionOptions
            {
                UsesExplicitDates = true, FromUtc = start, ToUtc = through, ToExclusiveUtc = through.AddDays(1),
            };
            var coverage = new UsageReportCoverageStore(new InMemoryKeyValueStore(), true);
            var days = Enumerable.Range(0, 7).Select(offset => start.AddDays(offset)).ToList();
            foreach (var day in days.Where(day => scenario != "missing" || day != through))
                await coverage.CompleteDayAsync("teams", day, true, true, false, day.AddDays(4), 3);

            var service = new ScriptedService(options, coverage: coverage)
            {
                WithCopilotSeats = true,
                TeamsDaysWithRows = scenario == "contradiction" ? days.Take(6).ToList() : days,
                OnMeetingQuery = async () =>
                {
                    if (scenario != "changed") return;
                    await coverage.CompleteDayAsync("teams", through, true, true, true, through.AddDays(4), 3);
                    await coverage.CompleteDayAsync("teams", through, true, true, false, through.AddDays(4), 3);
                },
            };
            var analysis = await service.AnalyseAsync();
            Assert.AreEqual(status, analysis.Summary.MeetingWorkload.Status);
            if (scenario == "missing")
            {
                Assert.IsFalse(service.Calls.Any(call => call.Sql == CopilotMeetingWorkloadSql.Select));
                return;
            }
            var query = service.Calls.Single(call => call.Sql == CopilotMeetingWorkloadSql.Select);
            Assert.AreEqual(start, query.Parameters["@from"]);
            Assert.AreEqual(through.AddDays(1), query.Parameters["@toExclusive"]);
            if (status == "available")
                Assert.AreEqual(1, analysis.Summary.MeetingWorkload.Cohorts[0].ObservedPeople);
            else
                Assert.IsNull(analysis.Summary.MeetingWorkload.Cohorts);
        }

        [TestMethod]
        public async Task GrowthAvailabilityFailure_IsIncomplete_NotMeasuredZero_AndDoesNotHideBuilders()
        {
            var service = new ScriptedService { AuthoringImported = true, FailGrowthProbe = true };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-370));

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(0, analysis.Summary.Agents.Growth.Count);
            Assert.AreEqual(10, analysis.Summary.AgentBuilders);
            Assert.IsTrue(analysis.Summary.FiguresIncomplete);
            AssertStep(analysis, CopilotAdoptionSteps.AgentGrowth, true);
            AssertWarning(analysis, CopilotAdoptionQueries.AuditDataProbe);
        }

        [TestMethod]
        public async Task AuthoringProbeFailure_LeavesBuildersUnknownAndGrowthAvailable()
        {
            var service = new ScriptedService { AuthoringImported = true, FailSql = CopilotAdoptionSql.CopilotStudioAuthoringImportedSql };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-370));

            var analysis = await service.AnalyseAsync();

            Assert.IsNull(analysis.Summary.AgentBuilders);
            Assert.IsFalse(analysis.AgentBuildersAssessed);
            Assert.AreEqual(14, analysis.Summary.Agents.Growth.Count);
            AssertStep(analysis, CopilotAdoptionSteps.AgentReach, true);
            AssertWarning(analysis, CopilotAdoptionQueries.AgentBuildersProbe);
        }

        [TestMethod]
        public async Task GrowthUsageFailure_LeavesSeriesEmptyWithItsExistingWarningAndFailedStep()
        {
            var service = new ScriptedService { FailSql = CopilotAdoptionSql.AgentGrowthSql };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-370));

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(0, analysis.Summary.Agents.Growth.Count);
            AssertStep(analysis, CopilotAdoptionSteps.AgentGrowth, true);
            AssertWarning(analysis, CopilotAdoptionQueries.AgentGrowth);
        }

        [TestMethod]
        public async Task AgentPopulationFailure_LeavesFiguresUnknownWithAWarning_NotPartialInventoryTotals()
        {
            var service = new ScriptedService { FailSql = CopilotAdoptionSql.AgentPeriodUsageSql(new int[0]) };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-7));

            var analysis = await service.AnalyseAsync();

            Assert.IsNull(analysis.Summary.Agents.AgentUsers);
            Assert.IsNull(analysis.Summary.Agents.LicensedAgentUsers);
            Assert.IsNull(analysis.Summary.Agents.AgentInteractions);
            Assert.IsNull(analysis.Summary.Agents.InteractionsPerAgentUser);
            Assert.IsTrue(analysis.Summary.FiguresIncomplete);
            AssertStep(analysis, CopilotAdoptionSteps.AgentEstate, true);
            AssertWarning(analysis, CopilotAdoptionQueries.AgentPeriodUsage);
        }

        [TestMethod]
        public async Task AgentInventoryFailure_DoesNotPreventIndependentPopulationMeasurement()
        {
            var service = new ScriptedService { FailSql = CopilotAdoptionSql.AgentUsageSql(new int[0]) };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-7));

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(5, analysis.Summary.Agents.AgentUsers);
            Assert.AreEqual(10L, analysis.Summary.Agents.AgentInteractions);
            Assert.AreEqual(2d, analysis.Summary.Agents.InteractionsPerAgentUser);
            AssertWarning(analysis, CopilotAdoptionQueries.AgentUsage);
        }

        [TestMethod]
        public async Task TransientStageFailure_RetriesAfterOtherStages_AndRemovesTheRecoveredWarning()
        {
            var progress = new CopilotAdoptionRunProgress();
            var service = new ScriptedService(telemetry: progress)
            {
                AuthoringImported = true,
                TransientSql = CopilotAdoptionSql.AgentGrowthSql,
                TransientFailures = 1,
            };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-370));
            CopilotAdoptionProgressSnapshot duringRetry = null;
            service.OnTransientAttempt = attempt =>
            {
                if (attempt == 1) Thread.Sleep(20);
                if (attempt == 2) duringRetry = progress.Snapshot();
            };

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(2, service.Calls.Count(c => c.Sql == CopilotAdoptionSql.AgentGrowthSql));
            Assert.AreEqual(1, service.Calls.Count(c => c.Sql == CopilotAdoptionSql.AgentBuildersSql()),
                "Successful stages must not be queried again.");
            Assert.AreEqual(14, analysis.Summary.Agents.Growth.Count);
            AssertStep(analysis, CopilotAdoptionSteps.AgentGrowth, false);
            Assert.IsFalse(analysis.Summary.WarningDetails.Any(w => w.Key == CopilotAdoptionWarningKeys.CouldNotLoad));
            var stage = progress.Snapshot().Steps.Single(s => s.Step == CopilotAdoptionSteps.AgentGrowth);
            Assert.AreEqual("loaded", stage.State);
            Assert.IsNull(stage.Failure, "A recovered stage must not keep its first attempt's error.");
            Assert.IsNull(stage.Reference);
            Assert.AreEqual(analysis.Summary.Diagnostics.Steps.Single(s => s.Step == CopilotAdoptionSteps.AgentGrowth).DurationMs,
                stage.DurationMs, "Progress and final diagnostics must include each attempt exactly once.");
            Assert.AreEqual("retrying", duringRetry?.Phase);
            var running = duringRetry.Steps.Single(s => s.Step == CopilotAdoptionSteps.AgentGrowth);
            Assert.AreEqual("running", running.State);
            Assert.IsNull(running.Failure);
            Assert.IsNull(running.Reference);
            var attempts = service.Calls.Select((call, index) => new { call.Sql, Index = index })
                .Where(c => c.Sql == CopilotAdoptionSql.AgentGrowthSql).ToList();
            Assert.IsTrue(service.Calls.Skip(attempts[0].Index + 1).Take(attempts[1].Index - attempts[0].Index - 1)
                .Any(c => c.Sql != CopilotAdoptionSql.AgentGrowthSql),
                "The first pass must finish before the failed stage is retried.");
        }

        [TestMethod]
        public async Task PersistentTransientFailure_RetriesOnlyOnce_AndKeepsOneCurrentWarning()
        {
            var service = new ScriptedService
            {
                TransientSql = CopilotAdoptionSql.AgentGrowthSql,
                TransientFailures = int.MaxValue,
            };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-370));

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(2, service.Calls.Count(c => c.Sql == CopilotAdoptionSql.AgentGrowthSql));
            AssertStep(analysis, CopilotAdoptionSteps.AgentGrowth, true);
            Assert.AreEqual(1, analysis.Summary.WarningDetails.Count(w =>
                w.Key == CopilotAdoptionWarningKeys.CouldNotLoad
                && Equals(w.Values["query"], CopilotAdoptionQueries.AgentGrowth)));
        }

        [TestMethod]
        public async Task WeeklyTrendTimeout_RecoversBothCharts_WithoutRepeatingLicensedUserQueries()
        {
            var trendSql = CopilotAdoptionSql.WeeklyAdoptionTrendSql(new[] { 2 }, new int[0]);
            var service = new ScriptedService
            {
                WithCopilotSeats = true,
                TransientSql = trendSql,
                TransientFailures = 1,
                TransientException = () => new InvalidOperationException("Synthetic query failure",
                    new System.ComponentModel.Win32Exception(258)),
            };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-7));

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(2, service.Calls.Count(c => c.Sql == trendSql));
            Assert.AreEqual(1, service.Calls.Count(c => c.Sql == CopilotAdoptionSql.SeatAssignmentsSql(new[] { 2 })));
            Assert.AreEqual(5d, analysis.Summary.WeeklyTrend.Single().Points.Last().Value);
            Assert.AreEqual(50d, analysis.Summary.WeeklyVolumeTrend.Single().Points.Last().Value);
            Assert.AreEqual(5, analysis.Summary.ScoredUsers);
            AssertStep(analysis, CopilotAdoptionSteps.WeeklyTrend, false);
            Assert.IsFalse(analysis.Summary.FiguresIncomplete);
        }

        [TestMethod]
        public async Task ResourceTypesTimeout_IsNotAutomaticallyRetried_ButCanBeRetriedByHand()
        {
            var service = new ScriptedService
            {
                TransientSql = CopilotAdoptionSql.TopResourceTypesSql(),
                TransientFailures = int.MaxValue,
            };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-7));

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(1, service.Calls.Count(c => c.Sql == CopilotAdoptionSql.TopResourceTypesSql()));
            AssertStep(analysis, CopilotAdoptionSteps.ResourceTypes, true);
            Assert.AreEqual(true, analysis.Summary.Diagnostics.CanRetryFailedStages);
            var retryService = new ScriptedService();
            retryService.AuditDates.AddRange(service.AuditDates);

            var recovered = await retryService.RetryFailedStagesAsync(analysis);

            Assert.AreEqual(1, retryService.Calls.Count(c => c.Sql == CopilotAdoptionSql.TopResourceTypesSql()));
            AssertStep(recovered, CopilotAdoptionSteps.ResourceTypes, false);
        }

        [TestMethod]
        public async Task ResourceTypesConnectionFailure_IsStillAutomaticallyRetried()
        {
            var service = new ScriptedService
            {
                TransientSql = CopilotAdoptionSql.TopResourceTypesSql(),
                TransientFailures = 1,
                TransientException = () => new InvalidOperationException("Synthetic query failure",
                    new System.ComponentModel.Win32Exception(53)),
            };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-7));

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(2, service.Calls.Count(c => c.Sql == CopilotAdoptionSql.TopResourceTypesSql()));
            AssertStep(analysis, CopilotAdoptionSteps.ResourceTypes, false);
        }

        [TestMethod]
        public async Task NonTransientStageFailure_IsNotAutomaticallyRetried()
        {
            var service = new ScriptedService { FailSql = CopilotAdoptionSql.AgentGrowthSql };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-370));

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(1, service.Calls.Count(c => c.Sql == CopilotAdoptionSql.AgentGrowthSql));
            AssertStep(analysis, CopilotAdoptionSteps.AgentGrowth, true);
            Assert.AreEqual(false, analysis.Summary.Diagnostics.CanRetryFailedStages);
        }

        [TestMethod]
        public async Task ManualRetry_ReusesSuccessfulStages_RescoresAndDoesNotMutateThePublishedAnalysis()
        {
            var service = new ScriptedService
            {
                AuthoringImported = true,
                TransientSql = CopilotAdoptionSql.AgentGrowthSql,
                TransientFailures = 2,
            };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-370));
            var previous = await service.AnalyseAsync();
            Assert.AreEqual(true, previous.Summary.Diagnostics.CanRetryFailedStages);
            var before = JsonConvert.SerializeObject(previous);
            var retryService = new ScriptedService();
            retryService.AuditDates.AddRange(service.AuditDates);

            var recovered = await retryService.RetryFailedStagesAsync(previous);

            Assert.AreEqual(before, JsonConvert.SerializeObject(previous));
            Assert.AreNotSame(previous, recovered);
            Assert.AreEqual(14, recovered.Summary.Agents.Growth.Count);
            Assert.AreEqual(10, recovered.Summary.AgentBuilders,
                "The retry service has no authoring feed: this figure must come from the successful stage.");
            Assert.AreSame(previous.AgentBuilders, recovered.AgentBuilders);
            Assert.AreEqual(1, retryService.Calls.Count(c => c.Sql == CopilotAdoptionSql.AgentGrowthSql));
            Assert.IsFalse(retryService.Calls.Any(c => c.Sql == CopilotAdoptionSql.LicenceTypesSql
                || c.Sql == CopilotAdoptionSql.AgentBuildersSql()
                || c.Sql == CopilotAdoptionSql.CopilotStudioAuthoringImportedSql));
            Assert.IsFalse(recovered.Summary.WarningDetails.Any(w => w.Key == CopilotAdoptionWarningKeys.CouldNotLoad));
            Assert.AreEqual(false, recovered.Summary.Diagnostics.CanRetryFailedStages);
            AssertStep(recovered, CopilotAdoptionSteps.AgentGrowth, false);
        }

        [TestMethod]
        public async Task ManualRetry_FailingEarlierClearsPartialStageResults_AndDoesNotRetryAgainAutomatically()
        {
            var service = new ScriptedService
            {
                TransientSql = CopilotAdoptionSql.AgentGrowthBillingSql,
                TransientFailures = 2,
            };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-370));
            var previous = await service.AnalyseAsync();
            Assert.AreEqual(14, previous.Summary.Agents.Growth.Count);
            Assert.IsNotNull(previous.Summary.DataSources.AuditHistoryStartUtc);
            var retryService = new ScriptedService
            {
                TransientSql = CopilotAdoptionSql.AgentGrowthAgentsSql,
                TransientFailures = int.MaxValue,
            };
            retryService.AuditDates.AddRange(service.AuditDates);

            var stillFailed = await retryService.RetryFailedStagesAsync(previous);

            Assert.AreEqual(1, retryService.Calls.Count(c => c.Sql == CopilotAdoptionSql.AgentGrowthAgentsSql));
            Assert.AreEqual(0, stillFailed.Summary.Agents.Growth.Count);
            Assert.IsNull(stillFailed.Summary.DataSources.AuditHistoryStartUtc);
            Assert.AreEqual(14, previous.Summary.Agents.Growth.Count);
            Assert.IsNotNull(previous.Summary.DataSources.AuditHistoryStartUtc);
            Assert.AreEqual(1, stillFailed.Summary.WarningDetails.Count(w =>
                w.Key == CopilotAdoptionWarningKeys.CouldNotLoad));
            AssertWarning(stillFailed, CopilotAdoptionQueries.AgentGrowthAgents);
            Assert.AreEqual(true, stillFailed.Summary.Diagnostics.CanRetryFailedStages);
        }

        [TestMethod]
        public async Task ManualRetry_RecoversHeadlinesWithoutChangingThePublishedLicenceCounts()
        {
            var service = new ScriptedService
            {
                WithCopilotSeats = true,
                TransientSql = CopilotAdoptionSql.LicensedUsersSql(new[] { 2 }, new int[0], false, false),
                TransientFailures = 2,
            };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-7));
            var previous = await service.AnalyseAsync();
            Assert.IsTrue(previous.Summary.FiguresIncomplete);
            var before = JsonConvert.SerializeObject(previous);
            var retryService = new ScriptedService { WithCopilotSeats = true };
            retryService.AuditDates.AddRange(service.AuditDates);

            var recovered = await retryService.RetryFailedStagesAsync(previous);

            Assert.AreEqual(before, JsonConvert.SerializeObject(previous));
            Assert.AreEqual(0, previous.Summary.SeatLicenceTypes.Single(s => s.IsCopilotSeat).AssignedIdleUsers);
            Assert.AreEqual(5, recovered.Summary.SeatLicenceTypes.Single(s => s.IsCopilotSeat).AssignedIdleUsers);
            Assert.AreEqual(5, recovered.Summary.ScoredUsers);
            Assert.IsFalse(recovered.Summary.FiguresIncomplete);
            Assert.IsFalse(retryService.Calls.Any(c => c.Sql ==
                CopilotAdoptionSql.WeeklyAdoptionTrendSql(new[] { 2 }, new int[0])));
        }

        [TestMethod]
        public async Task ManualRetry_RecoversInventoryReachWithoutChangingThePublishedAgentRows()
        {
            var service = new ScriptedService
            {
                TransientSql = CopilotAdoptionSql.AgentReachSql(),
                TransientFailures = 2,
            };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-7));
            var previous = await service.AnalyseAsync();
            Assert.IsNull(previous.Agents.Single().WindowUsers);
            var before = JsonConvert.SerializeObject(previous);
            var retryService = new ScriptedService();
            retryService.AuditDates.AddRange(service.AuditDates);

            var recovered = await retryService.RetryFailedStagesAsync(previous);

            Assert.AreEqual(before, JsonConvert.SerializeObject(previous));
            Assert.AreEqual(5, recovered.Agents.Single().WindowUsers);
            Assert.AreNotSame(previous.Agents.Single(), recovered.Agents.Single());
            Assert.IsFalse(retryService.Calls.Any(c => c.Sql == CopilotAdoptionSql.AgentUsageSql(new int[0])));
        }

        [TestMethod]
        public async Task TransientPrerequisiteFailure_ManualRetryRebuildsItsDependentPlan()
        {
            var service = new ScriptedService
            {
                TransientSql = CopilotAdoptionSql.LicenceTypesSql,
                TransientFailures = 1,
            };
            var previous = await service.AnalyseAsync();
            Assert.IsTrue(previous.Summary.FiguresIncomplete);
            Assert.AreEqual(true, previous.Summary.Diagnostics.CanRetryFailedStages);
            var before = JsonConvert.SerializeObject(previous);
            var retryService = new ScriptedService { AuthoringImported = true };

            var recovered = await retryService.RetryFailedStagesAsync(previous);

            Assert.AreEqual(before, JsonConvert.SerializeObject(previous));
            Assert.IsFalse(recovered.Summary.FiguresIncomplete);
            Assert.AreEqual(10, recovered.Summary.AgentBuilders);
            Assert.AreEqual(1, retryService.Calls.Count(c => c.Sql == CopilotAdoptionSql.LicenceTypesSql));
        }

        [TestMethod]
        public async Task MixedTransientAndPermanentFailuresInOneStage_AreNotRetried()
        {
            var service = new ScriptedService
            {
                TransientSql = CopilotAdoptionSql.AgentReachSql(),
                TransientFailures = int.MaxValue,
                FailSql = CopilotAdoptionSql.CopilotStudioAuthoringImportedSql,
            };
            service.AuditDates.Add(DateTime.UtcNow.AddDays(-7));

            var analysis = await service.AnalyseAsync();

            Assert.AreEqual(1, service.Calls.Count(c => c.Sql == CopilotAdoptionSql.AgentReachSql()));
            AssertStep(analysis, CopilotAdoptionSteps.AgentReach, true);
            Assert.AreEqual(false, analysis.Summary.Diagnostics.CanRetryFailedStages);
        }

        [TestMethod]
        public async Task CancellationDuringRetryBackoff_DoesNotStartAnotherQueryOrReturnAPartialReport()
        {
            using (var cancellation = new CancellationTokenSource())
            {
                var service = new ScriptedService
                {
                    TransientSql = CopilotAdoptionSql.AgentGrowthSql,
                    TransientFailures = int.MaxValue,
                    OnTransientAttempt = _ => cancellation.CancelAfter(50),
                };
                service.AuditDates.Add(DateTime.UtcNow.AddDays(-370));

                try
                {
                    await service.AnalyseAsync(cancellationToken: cancellation.Token);
                    Assert.Fail("A cancelled analysis must not be published as a partial report.");
                }
                catch (OperationCanceledException)
                {
                }

                Assert.AreEqual(1, service.Calls.Count(c => c.Sql == CopilotAdoptionSql.AgentGrowthSql));
            }
        }

        private static void AssertStep(CopilotAdoptionAnalysis analysis, string step, bool failed)
        {
            var timing = analysis.Summary.Diagnostics.Steps.SingleOrDefault(s => s.Step == step);
            Assert.IsNotNull(timing, $"The service must schedule {step} independently of the selected audit period.");
            Assert.AreEqual(failed, timing.Failed);
        }

        private static void AssertWarning(CopilotAdoptionAnalysis analysis, string query) =>
            Assert.IsTrue(analysis.Summary.WarningDetails.Any(w => w.Key == CopilotAdoptionWarningKeys.CouldNotLoad
                && w.Values.TryGetValue("query", out var value) && Equals(value, query)));

        private sealed class QueryCall
        {
            public string Sql { get; set; }
            public Dictionary<string, object> Parameters { get; set; }
        }

        private sealed class ScriptedService : CopilotAdoptionService
        {
            private int _auditProbes;
            private int _transientAttempts;
            public ScriptedService(CopilotAdoptionOptions options = null, ICopilotAdoptionRunTelemetry telemetry = null,
                UsageReportCoverageStore coverage = null)
                : base(options, telemetry: telemetry,
                    usageReportCoverage: coverage ?? new UsageReportCoverageStore(new InMemoryKeyValueStore(), true)) { }
            public List<DateTime> AuditDates { get; } = new List<DateTime>();
            public List<QueryCall> Calls { get; } = new List<QueryCall>();
            public bool AuthoringImported { get; set; }
            public bool WithCopilotSeats { get; set; }
            public bool FailGrowthProbe { get; set; }
            public string FailSql { get; set; }
            public string TransientSql { get; set; }
            public int TransientFailures { get; set; }
            public Action<int> OnTransientAttempt { get; set; }
            public Func<Exception> TransientException { get; set; }
            public List<DateTime> TeamsDaysWithRows { get; set; }
            public Func<Task> OnMeetingQuery { get; set; }

            protected override Task<List<T>> QueryAsync<T>(string sql, CancellationToken cancellationToken, params SqlParameter[] parameters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var values = parameters.ToDictionary(p => p.ParameterName, p => p.Value);
                Calls.Add(new QueryCall { Sql = sql, Parameters = values });
                if (sql == TransientSql)
                {
                    var attempt = ++_transientAttempts;
                    OnTransientAttempt?.Invoke(attempt);
                    if (attempt <= TransientFailures)
                        throw TransientException?.Invoke() ?? new TimeoutException("Synthetic query timeout");
                }
                if (sql == FailSql) throw new InvalidOperationException("Synthetic query failure");
                if (sql == CopilotMeetingWorkloadSql.Select) return MeetingRows<T>();
                if (TeamsDaysWithRows != null && sql == CopilotAdoptionSql.UsageDaysWithStoredRowsSql("teams"))
                    return Rows<T>(TeamsDaysWithRows);
                if (sql == CopilotAdoptionSql.LicenceTypesSql)
                    return Rows<T>(WithCopilotSeats
                        ? new[] { new LicenceTypeRow { Id = 2, Name = "Microsoft 365 Copilot", SkuPartNumber = "Microsoft_365_Copilot" } }
                        : new[] { new LicenceTypeRow { Id = 1, Name = "Office 365 E3", SkuPartNumber = "ENTERPRISEPACK" } });
                if (sql == CopilotAdoptionSql.HasCopilotAuditDataSql)
                {
                    if (++_auditProbes > 1 && FailGrowthProbe) throw new InvalidOperationException("Synthetic growth availability failure");
                    var from = (DateTime)values["@from"];
                    var to = (DateTime)values["@toExclusive"];
                    return Rows<T>(new int?[] { AuditDates.Any(d => d >= from && d < to) ? 1 : 0 });
                }

                if (sql == CopilotAdoptionSql.CopilotStudioAuthoringImportedSql)
                    return Rows<T>(new int?[] { AuthoringImported ? 1 : 0 });
                if (typeof(T) == typeof(int?)) return Rows<T>(new int?[] { 0 });
                if (typeof(T) == typeof(DateTime?)) return Rows<T>(new DateTime?[] { null });
                if (typeof(T) == typeof(SeatAssignmentRow))
                    return Rows<T>(Enumerable.Range(1, 5).Select(id => new SeatAssignmentRow
                    { UserId = id, LicenceTypeId = 2, LicenceName = "Microsoft 365 Copilot" }));
                if (typeof(T) == typeof(LicensedUserUsageRow))
                    return Rows<T>(Enumerable.Range(1, 5).Select(id => new LicensedUserUsageRow
                    {
                        UserId = id, UserPrincipalName = $"person{id}@contoso.com",
                        AccountEnabled = true, HoldsSeatToday = true,
                        AccountCreatedUtc = DateTime.UtcNow.AddDays(-200),
                        SeatObservedFromUtc = DateTime.UtcNow.AddDays(-200), SeatObservationSource = 0,
                    }));
                if (typeof(T) == typeof(NamedWeekRow))
                {
                    var week = ((DateTime)values["@trendTo"]).AddDays(-7);
                    return Rows<T>(new[]
                    {
                        new NamedWeekRow { SeriesName = "Licensed users", WeekStart = week, Value = 5 },
                        new NamedWeekRow { SeriesName = "Licensed interactions", WeekStart = week, Value = 50 },
                    });
                }
                if (typeof(T) == typeof(WeekCoverageRow))
                    return Rows<T>(new[] { new WeekCoverageRow { WeekStart = ((DateTime)values["@trendTo"]).AddDays(-7) } });
                if (typeof(T) == typeof(AgentUsageQueryRow))
                    return Rows<T>(new[] { new AgentUsageQueryRow
                    {
                        AgentId = 1, Name = "Contoso agent", AgentKey = "Contoso agent", IsCustomAgent = true,
                        Interactions = 10, WindowInteractions = 10, Users = 5, ActiveDays = 5,
                    } });
                if (typeof(T) == typeof(AgentReachRow))
                    return Rows<T>(Enumerable.Range(1, 5).Select(id => new AgentReachRow
                    { AgentId = 1, UserId = id, DepartmentId = 1, Interactions = 2 }));
                if (typeof(T) == typeof(AgentOriginRow))
                    return Rows<T>(new[] { new AgentOriginRow { Id = 1, AgentKey = "Contoso agent", IsCustomAgent = true } });
                if (typeof(T) == typeof(DepartmentNameRow))
                    return Rows<T>(new[] { new DepartmentNameRow { Id = 1, Name = "Contoso department" } });
                if (sql == CopilotAdoptionSql.AgentGrowthAgentsSql)
                    return Rows<T>(new[] { new AgentGrowthAgentRow { AgentId = 1, AgentKey = "Contoso agent", IsCustomAgent = true } });
                if (typeof(T) == typeof(AgentPeriodUsage))
                    return Rows<T>(new[] { new AgentPeriodUsage { ActiveAgents = 2, AgentUsers = 5, Interactions = 10 } });
                if (sql == CopilotAdoptionSql.AgentGrowthSql)
                    return Rows<T>(CopilotAdoptionAgentGrowth.Windows((DateTime)values["@lastSettledDay"]).Select(window =>
                    {
                        var active = AuditDates.Any(d => d >= window.FromUtc && d < window.ToUtc.AddDays(1));
                        return new AgentGrowthQueryRow
                        {
                            WindowsAgo = window.WindowsAgo,
                            ActiveAgents = active ? 1 : 0, AgentUsers = active ? 1 : 0, AgentInteractions = active ? 1 : 0,
                            HasCopilotData = active, FirstCopilotInteractionUtc = AuditDates.Min(),
                        };
                    }));
                if (sql == CopilotAdoptionSql.AgentBuildersSql())
                    return Rows<T>(Enumerable.Range(1, 10).Select(i => new AgentBuilderRow
                    { UserId = i, UserPrincipalName = $"builder{i}@contoso.com", Department = "Contoso department" }));
                return Task.FromResult(new List<T>());
            }

            private async Task<List<T>> MeetingRows<T>()
            {
                if (OnMeetingQuery != null) await OnMeetingQuery();
                return await Rows<T>(new[] { new MeetingWorkloadRow { UserId = 1, Organiser = true, HasMeetingContext = true } });
            }

            private static Task<List<T>> Rows<T>(IEnumerable rows) => Task.FromResult(rows.Cast<T>().ToList());
        }
    }
}
