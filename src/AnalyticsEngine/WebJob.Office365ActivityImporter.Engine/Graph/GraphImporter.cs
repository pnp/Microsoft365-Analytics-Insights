using Common.Entities;
using Common.Entities.State;
using Common.Entities.ActivityReports;
using Common.Entities.Config;
using Common.Entities.UserScope;
using DataUtils;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Entities.Serialisation.UsageReports;
using WebJob.Office365ActivityImporter.Engine.Graph.Email;
using WebJob.Office365ActivityImporter.Engine.Graph.Sections;
using WebJob.Office365ActivityImporter.Engine.Graph.UsageReports;
using WebJob.Office365ActivityImporter.Engine.Graph.UsageReports.Aggregate;
using WebJob.Office365ActivityImporter.Engine.Graph.UsageReports.Rules;

namespace WebJob.Office365ActivityImporter.Engine.Graph
{
    /// <summary>
    /// Orchestrates the Graph import: selects the enabled sections, applies the per-section cadence gate and
    /// records the last-run time. It does not build any of them - composition lives behind
    /// <see cref="IGraphImportSectionFactory"/> (issue #376), which is what makes this loop testable with fake
    /// sections and no SQL Server, Graph, Azure Storage or Service Bus.
    /// </summary>
    public class GraphImporter : AbstractApiLoader
    {
        private readonly GraphServiceClient _graphClient;
        // Two independent markers: one proves the usage-report phase completed (so finalized dates can be
        // skipped safely), the other gates how often the non-fresh Graph sections re-run.
        private readonly ISingleDateStore _activityReportsLastImportedStore;
        // Per-report completion stamps. The phase marker above cannot answer "is THIS report's stored data
        // complete?" - withholding it after one report fails also emptied the skip list for the ten that
        // succeeded, making them re-download their full window every cycle (issue #311).
        private readonly IReportCompletionStore _reportCompletionStore;
        private readonly IDailyReportWindowStore _dailyReportWindows;
        private readonly IImportLastRunStore _lastRunStore;

        private readonly IGraphImportSectionFactory _sectionFactory;

        private readonly IClock _clock;
        private readonly CancellationToken _shutdownToken;

        // Status for the weekly report's part of the phase summary.
        private volatile string _weeklyStatus = "not run";

        /// <summary>The last usage-report phase run's summary line, as logged. For tests.</summary>
        internal string LastPhaseSummary { get; private set; }

        internal sealed class DailyReportOutcome
        {
            public string Name;
            public int RowsRead;
            public int RowsWritten;
            public int Dates;
            public int DatesSkipped;
            public long Milliseconds;
            public bool? HadRetainedRows;
        }

        internal static readonly TimeSpan WeeklyReportNoSundayBackoff = WeeklyUsageReportRetryPolicy.RetryInterval;

        /// <summary>
        /// Production constructor: builds the <see cref="ProductionGraphImportSectionFactory"/> that holds all
        /// the section wiring.
        /// </summary>
        /// <param name="userScopeProvider">
        /// The process-lifetime <c>UserGroupsFilter</c> scope, shared with every other import in the process so they
        /// all apply the same scope. Null means unfiltered.
        /// </param>
        public GraphImporter(AnalyticsLogger logger, IUserImportScopeProvider userScopeProvider, GraphAppIndentityOAuthContext graphAppIndentityOAuthContext, GraphServiceClient graphClient, AppConfig settings, ISingleDateStore activityReportsLastImportedStore = null, IImportLastRunStore lastRunStore = null, ISentEmailMailboxSkipList sentEmailMailboxSkipList = null, IClock clock = null)
            : this(logger, userScopeProvider, graphAppIndentityOAuthContext, graphClient, settings, activityReportsLastImportedStore, lastRunStore, sentEmailMailboxSkipList, reportCompletionStore: null, clock: clock)
        {
        }

        public GraphImporter(AnalyticsLogger logger, IUserImportScopeProvider userScopeProvider, GraphAppIndentityOAuthContext graphAppIndentityOAuthContext, GraphServiceClient graphClient, AppConfig settings, ISingleDateStore activityReportsLastImportedStore, IImportLastRunStore lastRunStore, ISentEmailMailboxSkipList sentEmailMailboxSkipList, IClock clock, IReportCompletionStore reportCompletionStore)
            : this(logger, userScopeProvider, graphAppIndentityOAuthContext, graphClient, settings, activityReportsLastImportedStore,
                lastRunStore, sentEmailMailboxSkipList, clock, reportCompletionStore, CancellationToken.None)
        {
        }

        public GraphImporter(AnalyticsLogger logger, IUserImportScopeProvider userScopeProvider, GraphAppIndentityOAuthContext graphAppIndentityOAuthContext, GraphServiceClient graphClient, AppConfig settings, ISingleDateStore activityReportsLastImportedStore, IImportLastRunStore lastRunStore, ISentEmailMailboxSkipList sentEmailMailboxSkipList, IClock clock, IReportCompletionStore reportCompletionStore, CancellationToken shutdownToken)
            : base(logger, settings)
        {
            _shutdownToken = shutdownToken;
            _clock = clock ?? SystemClock.Instance;
            _graphClient = graphClient;
            _activityReportsLastImportedStore = activityReportsLastImportedStore;
            _reportCompletionStore = reportCompletionStore;
            _dailyReportWindows = reportCompletionStore as IDailyReportWindowStore ?? new InMemoryReportCompletionStore();

            // Defensive: a per-instance in-memory store still works (just doesn't persist the gate
            // across cycles). Production passes the process-lifetime store hoisted in Program.cs.
            _lastRunStore = lastRunStore ?? new InMemoryImportLastRunStore();

            _sectionFactory = new ProductionGraphImportSectionFactory(
                logger,
                settings,
                graphAppIndentityOAuthContext,
                graphClient,
                sentEmailMailboxSkipList ?? new InMemorySentEmailMailboxSkipList(),
                GetAndSaveActivityReportsMultiThreaded,
                DefaultAnalyticsDbContextFactory.Instance,
                _clock,
                _lastRunStore,
                userScopeProvider, shutdownToken);
        }

        /// <summary>
        /// Orchestration-only constructor: the sections are supplied, so nothing here touches Graph, SQL or
        /// Azure Storage. Separate from the production constructor rather than another optional parameter on it,
        /// because a trailing optional argument is baked in by the calling compiler and so is binary-breaking
        /// for already-compiled callers.
        ///
        /// <b>Internal deliberately.</b> An instance built this way is composed only for the section passes
        /// (<see cref="GetAndSaveAllGraphData"/>, <see cref="GetAndSaveNonDeferredGraphData"/>,
        /// <see cref="GetAndSaveDeferredGraphData"/> and <see cref="GetAndSaveEndOfCycleGraphData"/>): it has no <see cref="GraphServiceClient"/> and no
        /// <see cref="ISingleDateStore"/>, so the still-public
        /// <see cref="GetAndSaveActivityReportsMultiThreaded"/> is not supported on it.
        /// <c>InternalsVisibleTo("Tests.UnitTests")</c> makes it reachable from the test project, which
        /// is its only intended caller; production composes through the constructor above.
        /// </summary>
        internal GraphImporter(AnalyticsLogger logger, AppConfig settings, IGraphImportSectionFactory sectionFactory, IImportLastRunStore lastRunStore, IClock clock, CancellationToken shutdownToken = default)
            : base(logger, settings)
        {
            _shutdownToken = shutdownToken;
            _clock = clock ?? SystemClock.Instance;
            _sectionFactory = sectionFactory ?? throw new ArgumentNullException(nameof(sectionFactory));
            _lastRunStore = lastRunStore ?? new InMemoryImportLastRunStore();
        }


        /// <summary>
        /// Runs a "non-fresh" Graph import section at most once per <paramref name="intervalHours"/>.
        /// The last-run timestamp is persisted via <see cref="IImportLastRunStore"/> (the runtime state table when a
        /// Storage connection string is configured, otherwise in-memory) so the gate survives the per-cycle recreation of this
        /// importer. An interval of 0 disables the gate (runs every cycle); <c>ForceGraphMetadataImport</c>
        /// bypasses it for one run. Store failures are fail-open (the section still runs).
        ///
        /// A false return or an explicitly retryable exception records the section as not done without
        /// unwinding the pass. The success stamp and failure back-off are independent.
        /// </summary>
        private async Task RunGraphSectionIfDueAsync(IGraphImportSection section, StageSlot slot)
        {
            var key = section.CadenceKey;
            var intervalHours = section.IntervalHours;
            var sectionName = section.Name;
            var force = _settings.ForceGraphMetadataImport;
            var lastRun = await _lastRunStore.GetLastRunUtc(key);

            if (!ImportCadenceGate.ShouldRun(lastRun, intervalHours, force, _clock.UtcNow))
            {
                _logger.LogInformation($"Skipping {sectionName}: ran recently ({lastRun:u} UTC). " +
                    $"Next run after {lastRun?.AddHours(intervalHours):u} UTC (interval {intervalHours}h). " +
                    $"Set ForceGraphMetadataImport=true, or delete the '{key}' row (partition '{Common.Entities.State.StatePartitions.ImportSchedule}') " +
                    $"from the '{Common.Entities.State.StateStore.TableName}' table, to override.");
                return;
            }

            var backOffAfterFailure = section is IFailureBackoffSection backoffSection && backoffSection.BacksOffAfterFailure;
            var retryReason = (section as IRetryableFailureSection)?.RetryReason;
            var failureStore = backOffAfterFailure || retryReason != null ? _lastRunStore as IImportFailureStore : null;
            // A disabled success cadence still waits an hour after an isolated exception, not after a normal false result.
            var backoffInterval = retryReason != null ? Math.Max(1, intervalHours) : intervalHours;
            if (failureStore != null && !force)
            {
                var failures = await failureStore.GetFailureState(key);
                if (!ImportFailureBackoff.IsOver(failures, backoffInterval, _clock.UtcNow))
                {
                    var retryAfter = failures.LastFailureUtc + ImportFailureBackoff.DelayAfter(failures.ConsecutiveFailures, backoffInterval);
                    _logger.LogInformation($"Skipping {sectionName}: backing off after {failures.ConsecutiveFailures} failed attempt(s) in a row, the last at {failures.LastFailureUtc:u} UTC. " +
                        $"Next attempt after {retryAfter:u} UTC. Set ForceGraphMetadataImport=true, or delete the '{key}' and '{ImportScheduleKeys.FailedAttempts(key)}' rows " +
                        $"(partition '{StatePartitions.ImportSchedule}') from the '{StateStore.TableName}' table, to override.");
                    return;
                }
            }

            if (force)
            {
                _logger.LogInformation($"ForceGraphMetadataImport=true; bypassing the cadence gate for {sectionName}.");
            }

            var timer = new JobTimer(_logger, sectionName);
            timer.Start();

            // A stage per section, so a hang or a slow section shows in the heartbeat and an ImportStage event is sent
            // for a failure too (JobTimer's finished event is only sent on success).
            var stage = StageTracker.Process.Begin(_logger, sectionName, slot);
            bool succeeded;
            Exception retryableFailure = null;
            string reason = null;
            try
            {
                _shutdownToken.ThrowIfCancellationRequested();
                succeeded = await section.RunAsync();
                _shutdownToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested)
            {
                stage.Skipped("HostShutdown");
                throw;
            }
            catch (Exception ex)
            {
                reason = ex is OperationCanceledException ? null : retryReason?.Invoke(ex);
                if (reason == null)
                {
                    stage.Failed(ex);
                    if (backOffAfterFailure && failureStore != null)
                    {
                        await RecordFailedAttemptAsync(failureStore, key, backoffInterval, sectionName);
                    }
                    throw;
                }

                if (_shutdownToken.IsCancellationRequested)
                {
                    stage.Skipped("HostShutdown");
                    _shutdownToken.ThrowIfCancellationRequested();
                }

                retryableFailure = ex;
                succeeded = false;
            }

            if (!succeeded)
            {
                stage.Failed(retryableFailure, reason ?? "DidNotComplete");
                if (retryableFailure == null || failureStore == null)
                {
                    _logger.LogWarning($"{sectionName} did not complete successfully; it will be retried on the next cycle.");
                }
                if (failureStore != null && (backOffAfterFailure || retryableFailure != null))
                {
                    await RecordFailedAttemptAsync(failureStore, key, backoffInterval, sectionName);
                }
                return;
            }

            stage.Succeeded();
            timer.TrackFinishedEventAndStopTimer(AnalyticsLogger.AnalyticsEvent.FinishedSectionImport);

            // The portal also uses this stamp as last completed, even when cadence gating is disabled.
            await _lastRunStore.SetLastRunUtc(key, _clock.UtcNow);
            if (failureStore != null)
            {
                await failureStore.ClearFailureState(key);
            }
        }

        private async Task RecordFailedAttemptAsync(IImportFailureStore failureStore, string key, int intervalHours, string sectionName)
        {
            var previous = await failureStore.GetFailureState(key);
            var state = new ImportFailureState { ConsecutiveFailures = (previous?.ConsecutiveFailures ?? 0) + 1, LastFailureUtc = _clock.UtcNow };
            await failureStore.SetFailureState(key, state);
            _logger.LogWarning($"ImportBackoff: section={sectionName}; consecutiveFailures={state.ConsecutiveFailures}; " +
                $"nextAttemptAfterUtc={state.LastFailureUtc + ImportFailureBackoff.DelayAfter(state.ConsecutiveFailures, intervalHours):u}.");
        }

        /// <summary>
        /// Runs a section that is not cadence-gated: it either has no throttle at all or owns one of its own,
        /// as the activity/usage-report phase does. There is deliberately no "did not complete" warning here -
        /// for that phase, returning false is the ordinary "throttled, nothing to do" answer and would warn on
        /// every cycle inside the window.
        /// </summary>
        private async Task RunUngatedSectionAsync(IGraphImportSection section, StageSlot slot)
        {
            var timer = new JobTimer(_logger, section.Name);
            timer.Start();

            var stage = StageTracker.Process.Begin(_logger, section.Name, slot);
            bool ran;
            try
            {
                _shutdownToken.ThrowIfCancellationRequested();
                ran = await section.RunAsync();
                _shutdownToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested)
            {
                stage.Skipped("HostShutdown");
                throw;
            }
            catch (Exception ex)
            {
                stage.Failed(ex);
                throw;
            }

            if (ran)
            {
                stage.Succeeded();
                timer.TrackFinishedEventAndStopTimer(AnalyticsLogger.AnalyticsEvent.FinishedSectionImport);
            }
            else
            {
                stage.Skipped("throttled");
            }
        }

        /// <summary>
        /// One-shot entry point: runs every enabled section in a single call - the main pass, then the deferred
        /// pass, then the end-of-cycle pass - for a caller that does not run them separately. The WebJob calls
        /// <see cref="GetAndSaveNonDeferredGraphData"/> in its import cycle, starts
        /// <see cref="GetAndSaveDeferredGraphData"/> in the background (issue #706) and finishes with
        /// <see cref="GetAndSaveEndOfCycleGraphData"/> (#847).
        ///
        /// A section that returns false or throws an explicitly retryable failure leaves the following sections
        /// runnable. Other exceptions and cancellation still unwind and skip subsequent sections in this call,
        /// except that a failure in the deferred pass does not skip the end-of-cycle pass.
        /// </summary>
        public async Task GetAndSaveAllGraphData(AppConfig settings)
        {
            var sections = _sectionFactory.CreateSections(settings);

            await RunSectionsAsync(sections, settings, GraphPass.Main);
            try
            {
                await RunSectionsAsync(sections, settings, GraphPass.Deferred);
            }
            finally
            {
                await RunSectionsAsync(sections, settings, GraphPass.EndOfCycle);
            }
        }

        /// <summary>
        /// The main pass: every enabled section that belongs to neither the deferred nor the end-of-cycle pass, in factory
        /// order, user metadata first. The WebJob runs it at the start of each import cycle. Error handling is that of
        /// <see cref="GetAndSaveAllGraphData"/>, limited to this pass.
        /// </summary>
        public async Task GetAndSaveNonDeferredGraphData(AppConfig settings)
        {
            await RunSectionsAsync(_sectionFactory.CreateSections(settings), settings, GraphPass.Main);
        }

        /// <summary>
        /// The deferred pass: only the sections marked <see cref="IGraphImportSection.IsDeferred"/> - the once-a-day
        /// usage-report phase. The WebJob starts it in the background, single-flight, and does not wait for it, so the
        /// hours that phase can take on a large tenant no longer hold up the import cycle and its audit import (issue
        /// #706). Sections are selected, gated, timed and logged exactly as in the main pass. Builds its own sections,
        /// so it does not depend on the main pass having run or succeeded.
        /// </summary>
        public async Task GetAndSaveDeferredGraphData(AppConfig settings)
        {
            await RunSectionsAsync(_sectionFactory.CreateSections(settings), settings, GraphPass.Deferred);
        }

        /// <summary>
        /// The end-of-cycle pass: only the sections marked <see cref="IEndOfCycleSection.RunsAtEndOfCycle"/> - the sent-email
        /// import. The WebJob runs it once every other import of the cycle is done, and waits for it (#847). Sections are
        /// selected, gated, timed and logged exactly as in the main pass, and it builds its own, so it does not depend on
        /// any other pass having run or succeeded.
        /// </summary>
        public async Task GetAndSaveEndOfCycleGraphData(AppConfig settings)
        {
            await RunSectionsAsync(_sectionFactory.CreateSections(settings), settings, GraphPass.EndOfCycle);
        }

        private enum GraphPass
        {
            Main,
            Deferred,
            EndOfCycle
        }

        private static GraphPass PassOf(IGraphImportSection section)
        {
            if (section.IsDeferred) return GraphPass.Deferred;
            return section is IEndOfCycleSection endOfCycle && endOfCycle.RunsAtEndOfCycle ? GraphPass.EndOfCycle : GraphPass.Main;
        }

        /// <summary>
        /// Runs the enabled sections of one pass, in factory order. A section belongs to exactly one pass, so its
        /// "Skipping ..." line is still logged once per cycle.
        /// </summary>
        private async Task RunSectionsAsync(IReadOnlyList<IGraphImportSection> sections, AppConfig settings, GraphPass pass)
        {
            foreach (var section in sections)
            {
                _shutdownToken.ThrowIfCancellationRequested();
                if (PassOf(section) != pass)
                {
                    continue;
                }

                if (!section.IsEnabled(settings.ImportJobSettings))
                {
                    _logger.LogInformation(section.DisabledMessage);
                    continue;
                }

                var slot = pass == GraphPass.Deferred ? StageSlot.Background : StageSlot.Cycle;
                if (section.CadenceKey != null)
                {
                    await RunGraphSectionIfDueAsync(section, slot);
                }
                else
                {
                    await RunUngatedSectionAsync(section, slot);
                }
            }
        }


        /// <summary>
        /// Stable per-report key for <see cref="IReportCompletionStore"/>. Derived from the loader type name
        /// rather than the human-readable report label, so renaming a log message cannot silently orphan a
        /// stamp and trigger a full re-download.
        /// </summary>
        internal static string GetReportKey(Type loaderType) => loaderType.Name;

        /// <summary>
        /// The completion date that feeds one report's finalized-date skip list.
        /// </summary>
        /// <remarks>
        /// Deliberately does NOT fall back to the phase-level marker when a per-report stamp is absent. That
        /// marker is an unversioned key that predates the strict-paging fixes (#285 / #310); an older
        /// build could write it after a report had saved a partial day, and skipping a partially-stored date
        /// loses rows permanently once Graph's ~28-day retention passes. One extra full download per report on
        /// the first upgraded cycle is a bounded, one-off cost.
        ///
        /// The phase marker is still used when no per-report store is supplied at all, which keeps existing
        /// behaviour for those callers.
        /// </remarks>
        internal async Task<DateTime?> ResolveReportSkipListInputAsync(string reportKey, DateTime? phaseMarker)
        {
            if (_reportCompletionStore == null) return phaseMarker;

            return await _reportCompletionStore.GetLastSuccessAsync(reportKey);
        }

        private async Task<DailyReportWindow> ReadCompletedWindowAsync(string reportKey, DateTime? lastSuccess, ILogger logger)
        {
            // A legacy timestamp alone cannot distinguish a D+2 fetch from a mature one, or a truncated
            // continuation from a complete day. Recheck such a window once, while Graph still has it.
            if (lastSuccess.HasValue)
            {
                try
                {
                    var previous = await _dailyReportWindows.ReadWindowAsync(reportKey);
                    var stampUtc = lastSuccess.Value.ToUniversalTime();
                    // With no per-report store the caller supplies a phase stamp written AFTER the reports.
                    // Only this importer's own successfully saved window can then be reused.
                    if (previous?.HasRows != null && (_reportCompletionStore == null
                        ? previous.CompletedUtc <= stampUtc : previous.CompletedUtc == stampUtc))
                        return previous;
                }
                catch (Exception ex)
                {
                    logger.LogWarning($"{reportKey}: could not read the finalized dates ({ex.GetType().Name}); rechecking the window.");
                }
            }
            return new DailyReportWindow();
        }

        /// <summary>
        /// Whether a report that has no finalized-date skip list of its own is due to run again.
        /// </summary>
        internal async Task<bool> IsReportDueAsync(string reportKey, TimeSpan minWait)
        {
            if (_reportCompletionStore == null) return true;
            if (_settings.ForceUsageReportsImport) return true;

            if (_reportCompletionStore is IReportAttemptScheduleStore scheduleStore)
            {
                var nextAttemptUtc = await scheduleStore.GetNextAttemptUtcAsync(reportKey);
                if (nextAttemptUtc.HasValue)
                {
                    return _clock.UtcNow >= nextAttemptUtc.Value.ToUniversalTime();
                }
            }

            var lastSuccess = await _reportCompletionStore.GetLastSuccessAsync(reportKey);
            return lastSuccess == null || _clock.UtcNow.Subtract(lastSuccess.Value.ToUniversalTime()) >= minWait;
        }

        internal Task RunWeeklyReportIfDueAsync(SharePointSitesWeeklyUsageReportLoader loader, TimeSpan minWait)
            => RunWeeklyReportIfDueAsync(loader, minWait, logWhenNotDue: true);

        /// <param name="logWhenNotDue">
        /// False for the check made on every cycle between the daily phase's runs, where "not due" is the normal
        /// answer and logging it would add a line to every cycle.
        /// </param>
        internal async Task RunWeeklyReportIfDueAsync(SharePointSitesWeeklyUsageReportLoader loader, TimeSpan minWait, bool logWhenNotDue)
        {
            var reportKey = GetReportKey(loader.GetType());

            if (!await IsReportDueAsync(reportKey, minWait))
            {
                _weeklyStatus = "not due";
                if (logWhenNotDue)
                {
                    _logger.LogInformation(
                        "SharePoint sites weekly usage: skipping - it is not due yet: it runs at most every " +
                        $"{minWait.TotalHours} hours, and waits for Graph to publish Sunday's report. It has no finalized-date skip list, " +
                        "so re-running it while another report retries would re-download the whole report for nothing.");
                }
                return;
            }

            if (_reportCompletionStore != null)
            {
                await _reportCompletionStore.ClearAsync(reportKey);
            }

            WeeklyUsageReportSaveResult result;
            var weeklyWatch = Stopwatch.StartNew();
            try
            {
                result = await loader.LoadAndSaveLastWeeksReportsIfRefreshOnDayWithResult(System.DayOfWeek.Sunday);
            }
            catch (Exception ex)
            {
                _weeklyStatus = $"failed ({ex.GetType().Name}) after {weeklyWatch.ElapsedMilliseconds:N0} ms";
                // The caller surfaces the failure. Retry on this report's own short schedule: it no longer waits for
                // the daily phase, and a failure must not leave it due on every cycle either.
                await TryScheduleReportAttemptAtAsync(reportKey, _clock.UtcNow.Add(WeeklyReportNoSundayBackoff));
                throw;
            }

            _weeklyStatus = result.ObservedRefreshDayReport
                ? $"imported Sunday's report ({result.UsableRows:N0} of {result.RowsReturned:N0} row(s) usable, {weeklyWatch.ElapsedMilliseconds:N0} ms)"
                : $"ran but Sunday's report is not stored yet ({result.RowsReturned:N0} row(s) returned, {result.UsableRows:N0} usable, {weeklyWatch.ElapsedMilliseconds:N0} ms)";

            if (_reportCompletionStore != null)
            {
                if (result.ObservedRefreshDayReport)
                {
                    await _reportCompletionStore.SaveSuccessAsync(reportKey);
                    await ScheduleNextReportAttemptAsync(reportKey, minWait);
                }
                else
                {
                    var nowUtc = _clock.UtcNow;
                    var nextAttemptUtc = WeeklyUsageReportRetryPolicy.NextAttemptAfterMissedRefreshDayUtc(
                        nowUtc, result.LatestRefreshDate, System.DayOfWeek.Sunday, noUsableRows: result.NoUsableRows);
                    var newestRefresh = result.LatestRefreshDate?.ToString("yyyy-MM-dd") ?? "none";
                    string message;
                    if (!result.NoUsableRows)
                    {
                        message = $"SharePoint sites weekly usage: Graph returned {result.RowsReturned:N0} row(s), {result.UsableRows:N0} with a usable site URL, " +
                            $"but none of those had a Sunday refresh date (newest refresh date: {newestRefresh}). " +
                            $"Not recording a data-success stamp; retrying at {nextAttemptUtc:u} UTC, then every " +
                            $"{WeeklyReportNoSundayBackoff.TotalMinutes} minutes until Sunday's report is stored - on its own schedule, " +
                            "not the daily reports' once-a-day one.";
                    }
                    else if (WeeklyUsageReportRetryPolicy.IsRefreshDayReportStillCurrent(nowUtc, result.LatestRefreshDate, System.DayOfWeek.Sunday))
                    {
                        message = $"SharePoint sites weekly usage: Graph returned {result.RowsReturned:N0} row(s) of Sunday's report ({newestRefresh}), but none " +
                            "could be used - none had a site URL. Not recording a data-success stamp. Sunday's report can only be downloaded until Graph " +
                            $"replaces it with Monday's, so it is retried every {WeeklyUsageReportRetryPolicy.UnusableRefreshDayReportRetryInterval.TotalHours} " +
                            $"hours until then - by {WeeklyUsageReportRetryPolicy.ReportReplacedByUtc(result.LatestRefreshDate.Value):u} UTC at the latest - " +
                            $"in case the cause is fixed in time. The next attempt is at {nextAttemptUtc:u} UTC.";
                    }
                    else
                    {
                        message = $"SharePoint sites weekly usage: Graph returned {result.RowsReturned:N0} row(s), but none could be used - none had a site URL " +
                            $"(newest refresh date: {newestRefresh}). Not recording a data-success stamp; the next attempt is at {nextAttemptUtc:u} UTC, " +
                            "since retrying sooner cannot change that.";
                    }
                    _logger.LogInformation(message);
                    await ScheduleReportAttemptAtAsync(reportKey, nextAttemptUtc);
                }
            }
        }

        private async Task ScheduleNextReportAttemptAsync(string reportKey, TimeSpan interval)
        {
            if (!(_reportCompletionStore is IReportAttemptScheduleStore scheduleStore)) return;

            var now = _clock.UtcNow;
            var previousDue = await scheduleStore.GetNextAttemptUtcAsync(reportKey);
            DateTime nextDueUtc;
            if (previousDue.HasValue && previousDue.Value.ToUniversalTime() <= now)
            {
                nextDueUtc = previousDue.Value.ToUniversalTime();
                do
                {
                    nextDueUtc = nextDueUtc.Add(interval);
                }
                while (nextDueUtc <= now);
            }
            else
            {
                nextDueUtc = now.Add(interval);
            }

            await scheduleStore.SaveNextAttemptUtcAsync(reportKey, DateTime.SpecifyKind(nextDueUtc, DateTimeKind.Utc));
        }

        private async Task ScheduleReportAttemptAtAsync(string reportKey, DateTime nextAttemptUtc)
        {
            if (_reportCompletionStore is IReportAttemptScheduleStore scheduleStore)
            {
                await scheduleStore.SaveNextAttemptUtcAsync(reportKey, DateTime.SpecifyKind(nextAttemptUtc, DateTimeKind.Utc));
            }
        }

        private async Task TryScheduleReportAttemptAtAsync(string reportKey, DateTime nextAttemptUtc)
        {
            try
            {
                await ScheduleReportAttemptAtAsync(reportKey, nextAttemptUtc);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Could not record when to retry the '{reportKey}' usage report ({ex.GetType().Name}: {ex.Message}); " +
                    "it will be retried on the next cycle instead.");
            }
        }

        /// <summary>One report of the usage-report phase: its name for log lines, and the work that imports it.</summary>
        internal sealed class ActivityReportRun
        {
            public ActivityReportRun(string name, Func<Task<DailyReportOutcome>> run)
            {
                Name = name;
                Run = run;
            }

            public string Name { get; }
            public Func<Task<DailyReportOutcome>> Run { get; }
        }

        /// <param name="userScope">The <c>UserGroupsFilter</c> scope for this cycle; null means unfiltered.</param>
        public Task<bool> GetAndSaveActivityReportsMultiThreaded(int daysBackMax, ManualGraphCallClient client, UserImportScope userScope)
        {
            return RunActivityReportPhaseAsync(
                daysBackMax,
                HasAnyActivityDataAsync,
                (lookupIdCache, lastImportedDate) => CreateDailyReports(daysBackMax, client, userScope, lookupIdCache, lastImportedDate),
                run => WithSharePointSitesWeeklyLoaderAsync(client, run));
        }

        private static async Task<bool> HasAnyActivityDataAsync()
        {
            using (var db = new AnalyticsEntitiesContext())
            {
                return await HasAnyActivityDataAsync(db);
            }
        }

        // One EXISTS over UNION ALL. A single row from any daily report is enough; neither a count nor a
        // distinct union over the tenant's usage history belongs on the cadence check.
        internal static Task<bool> HasAnyActivityDataAsync(AnalyticsEntitiesContext db) =>
            db.TeamUserActivityLogs.Select(_ => 1)
                .Concat(db.OutlookUsageActivityLogs.Select(_ => 1))
                .Concat(db.SharePointUserActivityLogs.Select(_ => 1))
                .Concat(db.OneDriveUserActivityLogs.Select(_ => 1))
                .Concat(db.OneDriveUsageLogs.Select(_ => 1))
                .Concat(db.TeamsUserDeviceUsageLog.Select(_ => 1))
                .Concat(db.AppPlatformUserUsageLog.Select(_ => 1))
                .Concat(db.YammerUserActivityLogs.Select(_ => 1))
                .Concat(db.YammerGroupActivityLogs.Select(_ => 1))
                .Concat(db.YammerDeviceActivityLogs.Select(_ => 1))
                .AnyAsync();

        internal IReadOnlyList<ActivityReportRun> CreateDailyReports(int daysBackMax, ManualGraphCallClient client, UserImportScope userScope,
            ConcurrentLookupDbIdsCache lookupIdCache, DateTime? lastImportedDate,
            Common.Entities.State.UsageReportCoverageStore coverage = null, IAnalyticsDbContextFactory dbFactory = null)
        {
            coverage = coverage ?? Common.Entities.State.UsageReportCoverageStore.Open(_settings, _logger);
            ActivityReportRun Daily<TLog, TDetail, TLookup, TCache>(string name,
                AbstractDailyActivityLoader<TLog, TDetail, TLookup, TCache> loader, string coverageSource = null)
                where TLog : AbstractUsageActivityLog, new() where TDetail : AbstractActivityRecord<TLookup>
                where TLookup : AbstractEFEntity where TCache : DBLookupCache<TLookup>
            {
                loader.Clock = _clock;
                if (coverageSource != null)
                {
                    loader.CoverageStore = coverage;
                    loader.CoverageSource = coverageSource;
                    loader.CoverageWholeTenant = userScope?.IsFiltered != true;
                }
                return new ActivityReportRun(name, () => LoadAndSaveDailyImportReport(loader, daysBackMax, name, _logger, lookupIdCache, lastImportedDate, dbFactory));
            }

            return new List<ActivityReportRun>
            {
                Daily("Teams user activity", new TeamsUserUsageLoader(client, userScope, _logger), "teams"),
                Daily("Teams user device", new TeamsUserDeviceLoader(client, userScope, _logger)),
                Daily("Outlook activity", new OutlookUserActivityLoader(client, userScope, _logger), "outlook"),
                Daily("OneDrive usage", new OneDriveUsageLoader(client, userScope, _logger)),
                Daily("OneDrive activity", new OneDriveUserActivityLoader(client, userScope, _logger), "onedrive"),
                Daily("SharePoint user activity", new SharePointUserActivityLoader(client, userScope, _logger), "sharepoint"),
                Daily("Yammer user activity", new YammerUserUsageLoader(client, userScope, _logger), "yammer"),
                Daily("Yammer group activity", new YammerGroupUsageLoader(client, _logger)),
                Daily("Yammer device activity", new YammerDeviceUsageLoader(client, userScope, _logger)),
                Daily("Apps & platform activity", new AppPlatformUserActivityLoader(client, userScope, _logger)),
            };
        }

        private async Task WithSharePointSitesWeeklyLoaderAsync(ManualGraphCallClient client, Func<SharePointSitesWeeklyUsageReportLoader, Task> run)
        {
            using (var db = new AnalyticsEntitiesContext())
            {
                var loader = new SharePointSitesWeeklyUsageReportLoader(db, client, _logger, new GraphSPSiteIdToUrlCache(_graphClient, db, _logger));
                await run(loader);
            }
        }

        /// <summary>
        /// The usage-report phase's orchestration: the once-a-day gate, the weekly report's own schedule, and what
        /// each outcome stamps. The SQL- and Graph-bound parts are passed in, so this runs in a test with neither.
        /// </summary>
        /// <param name="hasAnyActivityData">
        /// Whether any daily fact remains, including outside the configured look-back. Distinguishes an
        /// unexpected loss of previously retained rows from a run that legitimately left no rows.
        /// </param>
        /// <param name="createDailyReports">The daily reports, given the shared lookup cache and the previous phase stamp.</param>
        /// <param name="withWeeklyLoader">Builds the weekly SharePoint sites loader, runs the callback with it, and disposes it.</param>
        internal async Task<bool> RunActivityReportPhaseAsync(
            int daysBackMax,
            Func<Task<bool>> hasAnyActivityData,
            Func<ConcurrentLookupDbIdsCache, DateTime?, IReadOnlyList<ActivityReportRun>> createDailyReports,
            Func<Func<SharePointSitesWeeklyUsageReportLoader, Task>, Task> withWeeklyLoader)
        {
            var MIN_WAIT = TimeSpan.FromDays(1);

            // Throttle the whole activity/usage-report phase (all daily loaders + the weekly SharePoint sites
            // loader) to run at most once a day. The store is injected so it survives across import cycles:
            // the runtime state table when Storage is configured, otherwise an in-memory fallback (see ActivityReportsLastImportedStoreFactory).
            // When no store is supplied (e.g. unit tests) we don't throttle and always import.
            DateTime? lastImportedDate = null;
            var lastImportedStore = _activityReportsLastImportedStore;
            if (lastImportedStore != null)
            {
                lastImportedDate = await lastImportedStore.GetLastDT();
            }
            else
            {
                _logger.LogWarning("No activity-reports throttle store configured - cannot check last import date; will import this cycle.");
            }

            // The weekly SharePoint sites report keeps its own schedule when the completion store can hold one. Graph only
            // offers its current refresh, so a Sunday missed while it is the newest refresh is lost for good - and the
            // daily phase's gate, which opens 24 hours after the phase last COMPLETED, drifts later every day and steps
            // over that window. So the weekly report is checked on every invocation, not only when the daily reports run;
            // and a failure of one no longer changes the other's cadence.
            var weeklyHasOwnSchedule = _reportCompletionStore is IReportAttemptScheduleStore;

            // Cadence is elapsed time. Old timestamps can be local, including across a DST change.
            var runImport = ActivityReportsCadenceGate.ShouldRun(lastImportedDate, MIN_WAIT, _clock.UtcNow);
            if (_settings.ForceUsageReportsImport)
            {
                _logger.LogInformation("ForceUsageReportsImport=true; bypassing recently-imported gate.");
                runImport = true;
            }
            else if (!runImport && !await IsConcealedIdentityRefusalCurrentAsync() && !await hasAnyActivityData()
                && await ShouldRecheckEmptyPhaseAsync(lastImportedDate.Value))
            {
                lastImportedDate = null;
                runImport = true;
            }
            if (runImport)
            {
                var phaseWatch = Stopwatch.StartNew();
                _weeklyStatus = "not run";
                var outcomes = new System.Collections.Concurrent.ConcurrentBag<DailyReportOutcome>();

                // The timestamp is both the once-a-day throttle and the proof that every daily report
                // completed. Clear it before any batched writes: if this phase fails after a
                // partial save, the next cycle must re-import rather than trusting the old marker.
                // Keep lastImportedDate locally so rows covered by that prior successful phase can
                // still be skipped safely during this run.
                if (lastImportedStore != null)
                {
                    await lastImportedStore.DeleteDt();
                }

                _logger.LogInformation($"Reading all activity reports from {daysBackMax} days back (the UsageReportsDaysBack setting; " +
                    "the audit import's DaysBeforeNowToDownload window is separate)...");

                // Each report is run through RunReportSafely so ONE failing report cannot discard the work
                // of the others: whatever downloaded successfully is still saved. Failures are collected and
                // decide whether this phase is allowed to stamp itself complete below.
                var importTasks = new List<Task>();
                var failedReports = new System.Collections.Concurrent.ConcurrentBag<string>();
                // Refused because the tenant conceals identities. Reported as failures, but they do not disarm the
                // once-a-day throttle: retrying cannot succeed until an administrator changes the tenant setting, and
                // re-downloading every report each cycle until then would only add Graph load.
                var concealedReports = new System.Collections.Concurrent.ConcurrentBag<string>();
                // A weekly failure retries on the weekly report's own schedule, so it does not hold back the daily stamp.
                var weeklyFailures = weeklyHasOwnSchedule ? new System.Collections.Concurrent.ConcurrentBag<string>() : failedReports;

                const string PhaseRetries = "This phase will NOT be recorded as complete, so it retries on the next cycle.";

                async Task RunReportSafely(string reportName, Func<Task> work, System.Collections.Concurrent.ConcurrentBag<string> failures, string retryConsequence)
                {
                    try
                    {
                        await work();
                    }
                    catch (ConcealedUsageReportException ex)
                    {
                        concealedReports.Add($"{reportName} (identities concealed)");
                        _logger.LogError($"{reportName}: {ex.Message} The other activity reports are unaffected. Retrying sooner cannot help, " +
                            "so this report is tried again with the next once-a-day run of this phase.");
                    }
                    catch (GraphHttpException ex)
                    {
                        failures.Add($"{reportName} (HTTP {(int)ex.StatusCode} {ex.StatusCode})");
                        _logger.LogError($"{reportName} failed with HTTP {(int)ex.StatusCode} ({ex.StatusCode}): {ex.Message} " +
                            "The other activity reports are unaffected and keep whatever they downloaded; this report kept only the dates it had " +
                            "downloaded and saved before the failure. " +
                            retryConsequence + " " +
                            "A 401/403 here almost always means the Reports.Read.All application permission is missing or not admin-consented.");
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{reportName} ({ex.GetType().Name})");
                        _logger.LogError(ex, $"{reportName} failed: {ex.Message}. The other activity reports are unaffected; " +
                            char.ToLowerInvariant(retryConsequence[0]) + retryConsequence.Substring(1));
                    }
                }

                var lookupIdCache = new ConcurrentLookupDbIdsCache();

                // Daily imports
                foreach (var report in createDailyReports(lookupIdCache, lastImportedDate))
                {
                    importTasks.Add(RunReportSafely(report.Name, async () => outcomes.Add(await report.Run()), failedReports, PhaseRetries));
                }

                // Weekly import
                importTasks.Add(RunReportSafely(WeeklyReportName,
                    () => withWeeklyLoader(loader => RunWeeklyReportIfDueAsync(loader, MIN_WAIT)),
                    weeklyFailures, weeklyHasOwnSchedule ? WeeklyRetriesOnItsOwnSchedule : PhaseRetries));

                await Task.WhenAll(importTasks);

                LogPhaseSummary(importTasks.Count - 1, outcomes, failedReports, concealedReports, weeklyHasOwnSchedule ? weeklyFailures : Enumerable.Empty<string>(), phaseWatch.ElapsedMilliseconds);
                // Recorded whatever else failed, so the next cycles know an empty table is the tenant's privacy
                // setting at work, not a fresh database; and cleared by a run that refused nothing.
                await RecordConcealedIdentityRefusalAsync(concealedReports.Count > 0, MIN_WAIT);

                // Remember last import date so the next cycle within the throttle window is skipped - but
                // ONLY when every daily report actually completed. The timestamp is the proof that the phase
                // finished, so stamping it after a failure is what used to make a broken import look
                // healthy and idle for 24 hours (issue #285). Anything that downloaded successfully has
                // already been saved above, so a retry next cycle is cheap and picks up only what is missing.
                if (failedReports.Count > 0)
                {
                    var everyFailure = failedReports.Concat(concealedReports).Concat(weeklyHasOwnSchedule ? weeklyFailures : Enumerable.Empty<string>()).ToList();
                    _logger.LogError($"Activity reports did NOT fully import - {everyFailure.Count} of {importTasks.Count} report(s) failed: " +
                        string.Join(", ", everyFailure.OrderBy(r => r)) + ". " +
                        "Reports that succeeded have been saved AND stamped complete, so on the next cycle they re-import only the most recent " +
                        "days that Graph can still change - the failed report(s) retry their own full window. This phase has NOT been marked " +
                        "complete, so the once-a-day throttle stays disarmed and it re-runs every cycle until every report succeeds. " +
                        "If this repeats, check the runtime account has the Reports.Read.All application permission granted and admin-consented.");
                    return false;
                }

                if (lastImportedStore is IActivityReportsPhaseStore phaseStore)
                {
                    var facts = DailyPhaseFacts.Unverified;
                    if (concealedReports.IsEmpty && !outcomes.IsEmpty)
                    {
                        if (outcomes.Any(o => o.HadRetainedRows == true))
                            facts = DailyPhaseFacts.RowsPresent;
                        else if (outcomes.All(o => o.HadRetainedRows == false))
                        {
                            // Our window was rowless, but SQL may still hold older history. Check existence
                            // once, not a count per table. A later wipe must invalidate a populated database.
                            facts = await hasAnyActivityData() ? DailyPhaseFacts.RowsPresent : DailyPhaseFacts.ExpectedEmpty;
                        }
                    }
                    await phaseStore.SavePhaseAsync(DateTime.SpecifyKind(_clock.UtcNow, DateTimeKind.Utc), facts);
                }
                else if (lastImportedStore != null)
                {
                    await lastImportedStore.SaveDT();
                }

                if (concealedReports.Count > 0 || weeklyFailures.Count > 0)
                {
                    _logger.LogError($"Activity reports did NOT fully import - {concealedReports.Count + weeklyFailures.Count} of {importTasks.Count} report(s) failed: " +
                        string.Join(", ", concealedReports.Concat(weeklyFailures).OrderBy(r => r)) + ". " +
                        "Every other report has been saved and stamped complete, and the phase runs again in " +
                        $"{MIN_WAIT.TotalHours} hours. " +
                        (concealedReports.Count > 0
                            ? "Reports refused for concealed identities import nothing until 'Display concealed user, group, and site names in all reports' " +
                              "is turned off in the Microsoft 365 admin centre (Settings > Org settings > Services > Reports). "
                            : string.Empty) +
                        (weeklyFailures.Count > 0 ? WeeklyRetriesOnItsOwnSchedule : string.Empty));
                    return false;
                }

                _logger.LogInformation($"Activity reports imported. Will run again in {MIN_WAIT.TotalHours} hours");
                return true;
            }
            else
            {
                _logger.LogInformation($"Skipping activity reports as have processed recently (less than {MIN_WAIT.TotalHours} hours ago). " +
                    $"Will import again after {ActivityReportsCadenceGate.NextRunUtc(lastImportedDate.Value, MIN_WAIT).ToLocalTime()}.");

                // Between the daily runs, only the weekly report can be due - on its own schedule. Quiet when it is not,
                // which is the normal answer on almost every cycle.
                if (weeklyHasOwnSchedule)
                {
                    try
                    {
                        await withWeeklyLoader(loader => RunWeeklyReportIfDueAsync(loader, MIN_WAIT, logWhenNotDue: false));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{WeeklyReportName} failed: {ex.Message}. The daily activity reports are unaffected. " + WeeklyRetriesOnItsOwnSchedule);
                    }
                }
                return false;
            }
        }

        private async Task<bool> ShouldRecheckEmptyPhaseAsync(DateTime completion)
        {
            DailyPhaseFacts? facts = null;
            if (_activityReportsLastImportedStore is IActivityReportsPhaseStore phaseStore)
            {
                try
                {
                    facts = await phaseStore.ReadFactsAsync(completion);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Could not read the daily phase's retained-data evidence ({ex.GetType().Name}); rechecking the empty usage tables.");
                    return true;
                }
            }
            if (facts == DailyPhaseFacts.ExpectedEmpty && completion.ToUniversalTime() <= _clock.UtcNow) return false;

            var reason = facts == DailyPhaseFacts.RowsPresent ? "the last daily phase retained rows"
                : facts == DailyPhaseFacts.Unverified ? "the last daily phase could not verify why no rows were retained"
                : facts == DailyPhaseFacts.ExpectedEmpty ? "the matching completion is in the future"
                : "the phase timestamp has no matching retained-data receipt (older build or reset)";
            _logger.LogInformation($"All daily usage tables are empty and {reason}; rechecking the configured report window.");
            return true;
        }

        /// <summary>
        /// The one line a usage-report phase run writes however it ended: how many reports imported, failed or were refused,
        /// rows read and written, and per report its rows, dates, finalized dates skipped and time; then the weekly report's status.
        /// A Warning when anything failed or was refused, otherwise Information. No identifiers, only counts.
        /// </summary>
        private void LogPhaseSummary(int dailyReportCount, IEnumerable<DailyReportOutcome> completedDaily,
            IEnumerable<string> failedDaily, IEnumerable<string> refused, IEnumerable<string> failedWeekly, long elapsedMs)
        {
            var failed = failedDaily.Concat(failedWeekly).OrderBy(r => r).ToList();
            var refusedList = refused.OrderBy(r => r).ToList();
            var outcomes = completedDaily.OrderBy(o => o.Name).ToList();
            var message = $"Usage report phase: {outcomes.Count} of {dailyReportCount} daily report(s) imported, {failed.Count} failed, {refusedList.Count} refused for concealed identities; " +
                $"{outcomes.Sum(o => (long)o.RowsRead):N0} row(s) read, {outcomes.Sum(o => (long)o.RowsWritten):N0} written, in {elapsedMs:N0} ms. " +
                (outcomes.Count > 0
                    ? "Per report: " + string.Join("; ", outcomes.Select(o => $"{o.Name} {o.RowsRead:N0} read/{o.RowsWritten:N0} written, {o.Dates:N0} date(s) downloaded, " +
                        $"{o.DatesSkipped:N0} finalized date(s) skipped, {o.Milliseconds:N0} ms")) + ". "
                    : string.Empty) +
                (failed.Count > 0 ? "Failed: " + string.Join(", ", failed) + ". " : string.Empty) +
                (refusedList.Count > 0 ? "Refused: " + string.Join(", ", refusedList) + ". " : string.Empty) +
                $"SharePoint sites weekly usage: {_weeklyStatus}.";

            LastPhaseSummary = message;
            if (failed.Count > 0 || refusedList.Count > 0)
            {
                _logger.LogWarning(message);
            }
            else
            {
                _logger.LogInformation(message);
            }
        }

        private const string WeeklyReportName = "SharePoint sites weekly usage";

        /// <summary>
        /// Schedule-store key holding until when the last phase run's refusal of a report for concealed identities
        /// stands (one phase interval). Not a loader type name, so it cannot collide with a report's own schedule.
        /// </summary>
        internal const string ConcealedIdentityRefusalKey = "ConcealedIdentityRefusal";

        private async Task<bool> IsConcealedIdentityRefusalCurrentAsync()
        {
            if (!(_reportCompletionStore is IReportAttemptScheduleStore scheduleStore)) return false;

            try
            {
                var standsUntilUtc = await scheduleStore.GetNextAttemptUtcAsync(ConcealedIdentityRefusalKey);
                return standsUntilUtc.HasValue && _clock.UtcNow < standsUntilUtc.Value.ToUniversalTime();
            }
            catch (Exception ex)
            {
                // Fail open to the long-standing behaviour: the empty-table check runs as it always did.
                _logger.LogWarning($"Could not read whether usage reports were refused for concealed identities ({ex.GetType().Name}: {ex.Message}).");
                return false;
            }
        }

        private async Task RecordConcealedIdentityRefusalAsync(bool refused, TimeSpan standsFor)
        {
            if (!(_reportCompletionStore is IReportAttemptScheduleStore scheduleStore)) return;

            try
            {
                if (refused)
                {
                    await scheduleStore.SaveNextAttemptUtcAsync(ConcealedIdentityRefusalKey, DateTime.SpecifyKind(_clock.UtcNow.Add(standsFor), DateTimeKind.Utc));
                }
                else
                {
                    await scheduleStore.ClearNextAttemptUtcAsync(ConcealedIdentityRefusalKey);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Could not record whether usage reports were refused for concealed identities ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private static readonly string WeeklyRetriesOnItsOwnSchedule =
            $"The SharePoint sites weekly usage report retries on its own schedule, in {WeeklyReportNoSundayBackoff.TotalMinutes} minutes, " +
            "whether or not the daily reports are due.";

        internal async Task<DailyReportOutcome> LoadAndSaveDailyImportReport<TReportDbType, TUserActivityUserDetail, TLookupType, CACHETYPE>
            (AbstractDailyActivityLoader<TReportDbType, TUserActivityUserDetail, TLookupType, CACHETYPE> abstractActivityLoader,
            int daysBackMax, string thingWeAreImporting, ILogger logger, ConcurrentLookupDbIdsCache userEmailToDbIdCache,
            DateTime? lastSuccessfulPhaseImport, IAnalyticsDbContextFactory dbFactory = null)
            where TReportDbType : AbstractUsageActivityLog, new()
            where TUserActivityUserDetail : AbstractActivityRecord<TLookupType>
            where TLookupType : AbstractEFEntity
            where CACHETYPE : DBLookupCache<TLookupType>
        {
            dbFactory = dbFactory ?? DefaultAnalyticsDbContextFactory.Instance;
            logger.LogInformation($"Importing {thingWeAreImporting} reports...");
            var reportWatch = Stopwatch.StartNew();

            var instrumentation = abstractActivityLoader.SaveInstrumentation ?? NullUsageReportSaveInstrumentation.Instance;
            var instrumentationEnabled = instrumentation.IsEnabled;
            var activeLoaderCountAtStart = 0;
            var phaseWatch = instrumentationEnabled ? Stopwatch.StartNew() : null;
            var reportId = abstractActivityLoader.GetType().Name;
            if (instrumentationEnabled)
            {
                activeLoaderCountAtStart = UsageReportSaveInstrumentationRuntime.IncrementActiveDailyLoaders();
                TrackDailyReportPhaseStage(instrumentation, UsageReportSaveStageIds.ReportPhaseStarted, reportId, thingWeAreImporting, "Started", m =>
                {
                    m["ActiveLoaderCount"] = activeLoaderCountAtStart;
                    m["DaysBackMax"] = daysBackMax;
                    UsageReportSaveInstrumentationRuntime.AddRuntimeMetrics(m);
                });
            }

            try
            {
                var reportKey = GetReportKey(abstractActivityLoader.GetType());
                var lastSuccessfulImport = await ResolveReportSkipListInputAsync(reportKey, lastSuccessfulPhaseImport);

                // Graph usage data is stable once finalized (~2-3 day latency), so days we already hold and that can no
                // longer change don't need re-downloading or re-writing. Skip them unless a forced full re-import is set.
                ISet<DateTime> datesToSkip = null;
                if (!_settings.ForceUsageReportsImport)
                {
                    abstractActivityLoader.PreviousWindow = await ReadCompletedWindowAsync(reportKey, lastSuccessfulImport, logger);
                    using (var db = dbFactory.Create())
                    {
                        datesToSkip = await abstractActivityLoader.GetFinalizedStoredDatesToSkipAsync(
                            db,
                            daysBackMax,
                            lastSuccessfulImport);
                    }
                    if (datesToSkip.Count > 0)
                    {
                        logger.LogInformation($"{thingWeAreImporting}: skipping {datesToSkip.Count} finalized day(s) with matching SQL outcomes; " +
                            "re-importing recent days and any date without a matching mature download.");
                    }
                }

                // The whole look-back window is downloaded: said once per report, with why, because it is the costly path
                // (up to UsageReportsDaysBack dates of every report) and looks the same in the log as a cheap run.
                if (datesToSkip == null || datesToSkip.Count == 0)
                {
                    var windowDates = UsageReportRefreshPolicy.ClampDaysBack(daysBackMax);
                    var reason = _settings.ForceUsageReportsImport
                        ? "ForceUsageReportsImport=true"
                        : lastSuccessfulImport == null
                            ? "this report has no completion stamp (never completed, the runtime state store is not configured or unreachable, or its last save failed)"
                            : "no date has a matching mature download and SQL outcome";
                    logger.LogInformation($"{thingWeAreImporting}: downloading the full {windowDates}-date window from Graph (UsageReportsDaysBack): {reason}.");
                }

                // One date at a time: each is saved before the next is downloaded, so this report holds one date's rows rather
                // than its whole window (at 200,000 users, up to 28 x 200,000 rows for each report running at once).
                using (var db = dbFactory.Create())
                {
                    // The completion stamp is cleared before any write, for the same reason the phase marker is cleared:
                    // if this report fails part-way through, the next cycle must re-import rather than trust a stamp that
                    // claims a window it only partly wrote. Not before the first date has downloaded, though: a download
                    // that fails then has written nothing, so the previous stamp - and with it this report's finalized-date
                    // skip list - still holds, and the retry fetches only what is missing instead of the whole window.
                    var stamps = _reportCompletionStore ?? _dailyReportWindows;

                    await abstractActivityLoader.LoadAndSaveEachDateAsync(daysBackMax, datesToSkip, () => stamps.ClearAsync(reportKey),
                        userEmailToDbIdCache, DBLookupCache<TLookupType>.Create<CACHETYPE>(db));
                    abstractActivityLoader.ThrowIfContinuationMissing();
                    _logger.LogInformation($"{this.GetType().Name} read {abstractActivityLoader.LastLoadedRowCount.ToString("N0")} {thingWeAreImporting} records from Graph API");

                    // Keep the columnstore index (ColumnstoreUsageReportMetrics) compacted. The upserts above
                    // land in the rowstore delta store, which is scanned uncompressed, so without this the
                    // licence-opportunity report gets slower every cycle. A no-op where no columnstore exists.
                    // Never allowed to fail the import: this is maintenance, not data.
                    try
                    {
                        await abstractActivityLoader.CompactColumnstoreAsync(db);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning($"{thingWeAreImporting}: could not compact the columnstore index "
                            + $"({ex.Message}). The import succeeded; the licence-opportunity report may be "
                            + "slower until this is compacted.");
                    }
                }

                // Publish only after every continuation and SQL batch completed. A missing first page is a
                // normal unavailable date; it was not recorded as final and is checked next time.
                var completed = abstractActivityLoader.SavedWindow;
                completed.CompletedUtc = DateTime.SpecifyKind(_clock.UtcNow, DateTimeKind.Utc);
                if (_reportCompletionStore != null && !(_reportCompletionStore is IDailyReportWindowStore))
                {
                    // A custom timestamp-only store chooses its own instant; bind its process-local window
                    // to that exact public stamp. The built-in stores publish both together below.
                    await _reportCompletionStore.SaveSuccessAsync(reportKey);
                    completed.CompletedUtc = (await _reportCompletionStore.GetLastSuccessAsync(reportKey))?.ToUniversalTime() ?? completed.CompletedUtc;
                }
                await _dailyReportWindows.SaveWindowAsync(reportKey, completed);

                var total = abstractActivityLoader.LastLoadedRowCount;
                logger.LogInformation($"Imported {total.ToString("N0")} {thingWeAreImporting} reports.");
                if (instrumentationEnabled)
                {
                    phaseWatch.Stop();
                    TrackDailyReportPhaseStage(instrumentation, UsageReportSaveStageIds.ReportPhaseCompleted, reportId, thingWeAreImporting, "Completed", m =>
                    {
                        m["DurationMs"] = phaseWatch.ElapsedMilliseconds;
                        m["GraphRowCount"] = total;
                        m["DbWriteCount"] = abstractActivityLoader.LastSaveDbWriteCount;
                        // The completed event repeats the concurrency observed when this loader started, not
                        // a racy post-completion snapshot that depends on which sibling reports finish first.
                        m["ActiveLoaderCount"] = activeLoaderCountAtStart;
                        UsageReportSaveInstrumentationRuntime.AddRuntimeMetrics(m);
                    });
                }

                return new DailyReportOutcome
                {
                    Name = thingWeAreImporting,
                    RowsRead = total,
                    RowsWritten = abstractActivityLoader.LastSaveDbWriteCount,
                    Dates = abstractActivityLoader.LastLoadedDateCount,
                    DatesSkipped = datesToSkip?.Count ?? 0,
                    Milliseconds = reportWatch.ElapsedMilliseconds,
                    HadRetainedRows = abstractActivityLoader.LastRunHadRetainedRows,
                };
            }
            catch (Exception ex)
            {
                if (instrumentationEnabled)
                {
                    phaseWatch.Stop();
                    TrackDailyReportPhaseStage(instrumentation, UsageReportSaveStageIds.ReportPhaseFailed, reportId, thingWeAreImporting, "Failed", m =>
                    {
                        m["DurationMs"] = phaseWatch.ElapsedMilliseconds;
                        m["ActiveLoaderCount"] = activeLoaderCountAtStart;
                        UsageReportSaveInstrumentationRuntime.AddRuntimeMetrics(m);
                    }, ex.GetType().Name);
                }
                throw;
            }
            finally
            {
                if (instrumentationEnabled)
                {
                    UsageReportSaveInstrumentationRuntime.DecrementActiveDailyLoaders();
                }
            }
        }

        private static void TrackDailyReportPhaseStage(
            IUsageReportSaveInstrumentation instrumentation,
            string stage,
            string reportId,
            string reportName,
            string outcome,
            Action<Dictionary<string, double>> populateMetrics,
            string exceptionType = null)
        {
            var point = new UsageReportSaveTelemetryPoint
            {
                Stage = stage,
                ReportId = reportId,
                LoaderType = reportId,
                ReportTable = reportName,
                Outcome = outcome,
                ExceptionType = exceptionType,
            };
            populateMetrics?.Invoke(point.Metrics);
            instrumentation.Track(point);
        }
    }
}
