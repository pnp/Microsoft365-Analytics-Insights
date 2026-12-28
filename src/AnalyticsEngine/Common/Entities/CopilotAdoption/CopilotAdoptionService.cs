using Common.Entities.Copilot;
using Common.Entities.AgentCosts;
using Common.Entities.State;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Entity;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using System.Linq;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Common.Entities.CopilotAdoption
{
    /// <summary>
    /// Runs the Copilot licence-adoption analysis.
    ///
    /// Lives in Common.Entities rather than in the web project so the same analysis can be driven from
    /// a web-job later (scheduled adoption e-mails were an explicit requirement) without any of it
    /// having to be lifted out of a controller first. The controller's only job is caching, paging and
    /// serialisation.
    ///
    /// Every query is individually guarded: a failure degrades to a warning on the result rather than
    /// failing the whole report, matching how the Reports area handles its heavy queries. A partially
    /// complete report with an explicit caveat is far more useful to someone preparing a licence review
    /// than an error page.
    /// </summary>
    public class CopilotAdoptionService
    {
        /// <summary>
        /// Per-query timeout. Higher than the Reports area's 25s because this analysis is deliberate
        /// and on-demand rather than a dashboard refresh, but still far below the ~230s at which Azure
        /// App Service kills the request - so a struggling database produces a warning, not a 500.
        /// </summary>
        public const int QueryTimeoutSecs = 90;

        /// <summary>
        /// The scheduled period publisher is explicitly off the interactive request path, so it must not
        /// inherit the request-path budget. A closed-period publish deletes and rebuilds up to one row per
        /// Copilot seat and can legitimately run longer than an HTTP request on a 200k-seat tenant.
        /// </summary>
        public const int PublishCommandTimeoutSecs = 0;

        /// <summary>
        /// How many analysis steps may query the database at once.
        /// </summary>
        /// <remarks>
        /// The steps are independent, so overlapping them makes the page cost the slowest step rather than
        /// the sum of all of them. That is worth much less than it sounds, because they all queue on the
        /// same database - overlapping work does not create capacity. Measured on a synthetic
        /// customer-shaped bench over a 28-day window, all else equal:
        /// <list type="table">
        /// <item><description>1 (sequential): 14,674ms total, slowest step 5,483ms</description></item>
        /// <item><description>2:              12,945ms total (-12%), slowest step 11,267ms</description></item>
        /// <item><description>4:              12,470ms total (-15%), slowest step 12,099ms</description></item>
        /// </list>
        /// Both the gain and the per-step inflation have saturated by 2: going to 4 buys another 3% for
        /// twice the concurrent load on a database this report shares with the importer and every other
        /// page. Hence 2.
        /// <para>
        /// The inflation is the reason this is not set higher. Overlapping makes each individual step
        /// about twice as slow, which moves every step twice as close to
        /// <see cref="QueryTimeoutSecs"/> - and a step that hits that timeout does not fail the page, it
        /// degrades to a warning and silently drops a whole section. Trading a complete report for a
        /// slightly faster incomplete one is the wrong way round for a tool used to justify licence spend.
        /// </para>
        /// <para>
        /// Note the bench cannot see the whole picture: its data is entirely in the buffer pool (zero
        /// physical reads), so it measures the CPU-bound worst case for overlapping. A tenant whose fact
        /// tables do not fit in memory has I/O waits to overlap and should do better than these figures,
        /// which is why this is a constructor parameter rather than a hard-coded constant - it can be
        /// raised for a specific deployment once measured there.
        /// </para>
        /// </remarks>
        public const int MaxConcurrentSteps = 2;

        /// <summary>How far back the weekly trend chart looks. Long enough to show whether an enablement push worked.</summary>
        public const int TrendMonths = 6;

        private readonly CopilotAdoptionOptions _options;
        private readonly IAnalyticsDbContextFactory _contextFactory;
        private readonly int _maxConcurrentSteps;
        private readonly ICopilotAdoptionRunTelemetry _telemetry;
        private readonly UsageReportCoverageStore _usageReportCoverage;

        /// <summary>
        /// The first swallowed failure of each step in the current analysis. The sequential steps' queries go
        /// through the shared Safe* helpers rather than a <see cref="StepOutput"/>, so this is how their
        /// StepFailed event can say why they degraded. Reset by <see cref="AnalyseAsync"/>; like the telemetry
        /// it reports to, an instance serves one analysis at a time.
        /// </summary>
        private readonly ConcurrentDictionary<string, CopilotAdoptionFailure> _firstStepFailures =
            new ConcurrentDictionary<string, CopilotAdoptionFailure>(StringComparer.Ordinal);

        public CopilotAdoptionService(
            CopilotAdoptionOptions options = null,
            IAnalyticsDbContextFactory contextFactory = null,
            int? maxConcurrentSteps = null,
            ICopilotAdoptionRunTelemetry telemetry = null,
            UsageReportCoverageStore usageReportCoverage = null)
        {
            _options = options ?? CopilotAdoptionOptions.Default;
            _contextFactory = contextFactory ?? DefaultAnalyticsDbContextFactory.Instance;
            _maxConcurrentSteps = Math.Max(1, maxConcurrentSteps ?? MaxConcurrentSteps);
            _telemetry = telemetry ?? NullCopilotAdoptionRunTelemetry.Instance;
            _usageReportCoverage = usageReportCoverage;
        }

        public CopilotAdoptionOptions Options => _options;

        /// <summary>
        /// Runs the whole analysis.
        /// </summary>
        /// <param name="seatLicenceTypeIdOverride">
        /// Optional explicit set of licence-type ids to treat as Copilot seats, for the case where the
        /// automatic classification gets a new or unusual SKU wrong. Null means "classify automatically".
        /// </param>
        public async Task<CopilotAdoptionAnalysis> AnalyseAsync(
            IEnumerable<int> seatLicenceTypeIdOverride = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            // The heavy steps run concurrently and each can take up to QueryTimeoutSecs, so if the caller
            // has already given up there is no point starting - and no point continuing between the
            // sequential probes either (see RunStepsAsync).
            cancellationToken.ThrowIfCancellationRequested();
            _firstStepFailures.Clear();

            var nowUtc = DateTime.UtcNow;
            var windowStart = _options.FromUtc ?? CopilotAdoptionScoring.WindowStartUtc(nowUtc, _options.WindowDays);
            var toExclusive = _options.ToExclusiveUtc ?? nowUtc;
            var scoringNowUtc = _options.ToUtc ?? nowUtc;
            var windowDays = _options.UsesExplicitDates
                ? Math.Max(1, (int)(toExclusive.Date - windowStart.Date).TotalDays)
                : _options.WindowDays;
            _options.WindowDays = windowDays;
            var historyStart = _options.UsesExplicitDates
                ? windowStart.AddDays(-Math.Max(0, _options.HistoryDays - windowDays))
                : CopilotAdoptionScoring.WindowStartUtc(nowUtc, Math.Max(_options.WindowDays, _options.HistoryDays));
            var latestSettled = CopilotAdoptionAgentGrowth.LastSettledDay(nowUtc, _options);
            var settled = _options.UsesExplicitDates
                ? (toExclusive.Date.AddDays(-1) < latestSettled ? toExclusive.Date.AddDays(-1) : latestSettled)
                : latestSettled;
            var trendStart = MondayOf(nowUtc.Date.AddMonths(-TrendMonths));
            var trendEndExclusive = MondayOf(nowUtc.Date);

            var analysis = new CopilotAdoptionAnalysis();
            var summary = analysis.Summary;
            summary.Diagnostics.CanRetryFailedStages = false;
            summary.GeneratedUtc = nowUtc;
            summary.WindowDays = _options.WindowDays;
            summary.FromUtc = windowStart;
            summary.ToUtc = _options.UsesExplicitDates ? toExclusive.Date.AddDays(-1) : nowUtc;
            summary.Options = _options;
            if (_options.UsesExplicitDates)
            {
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.PastRangeNamedListsHidden);
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.CurrentOrgDataForPastRange);
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.AgentInventoryAsOfNow);
            }

            // ----- 1. Which licence types count as a Copilot seat -------------------------------
            var licenceTypesOperation = _telemetry.StepStarted(CopilotAdoptionSteps.LicenceTypes);
            var licenceTypesWatch = System.Diagnostics.Stopwatch.StartNew();
            var licenceTypes = await SafeAsync(
                () => QueryAsync<LicenceTypeRow>(CopilotAdoptionSql.LicenceTypesSql, cancellationToken),
                CopilotAdoptionSteps.LicenceTypes,
                CopilotAdoptionQueries.LicenceTypes,
                summary.Warnings,
                summary.WarningDetails,
                "licence types", cancellationToken);
            licenceTypesWatch.Stop();

            // Recorded before the early return below, so a tenant whose analysis stops here still reports
            // where its time went. This step and the probes that follow used to have names in
            // CopilotAdoptionSteps but no timing at all, which quietly understated every other step's
            // share of the total and left the first two database round trips invisible to an operator.
            summary.Diagnostics.Record(
                CopilotAdoptionSteps.LicenceTypes, licenceTypesWatch.ElapsedMilliseconds, licenceTypes == null);
            _firstStepFailures.TryGetValue(CopilotAdoptionSteps.LicenceTypes, out var licenceTypesFailure);
            _telemetry.StepCompleted(
                licenceTypesOperation,
                CopilotAdoptionSteps.LicenceTypes,
                licenceTypesWatch.ElapsedMilliseconds,
                licenceTypes == null,
                licenceTypesFailure);

            if (licenceTypes == null || licenceTypes.Count == 0)
            {
                (_telemetry as ICopilotAdoptionProgressPlan)?.SetPlan(
                    new[] { CopilotAdoptionSteps.LicenceTypes }, blocked: licenceTypes == null);
                if (licenceTypes == null)
                {
                    // The query FAILED, which is not the same as a tenant with no licence data. Without
                    // this the page says "the analysis completed and found no users", which reads as a
                    // finding rather than a fault.
                    summary.MarkFiguresIncomplete("licence types");
                }

                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.NoLicenceInformation);

                // Set here too, or a run that stops at its first query reports a total of zero - and the
                // completion telemetry would say the database answered instantly.
                summary.Diagnostics.TotalMs = (long)(DateTime.UtcNow - nowUtc).TotalMilliseconds;
                AttachPrerequisiteRetry(analysis, seatLicenceTypeIdOverride);
                return analysis;
            }

            summary.SeatLicenceTypes = CopilotLicenceClassifier.Classify(licenceTypes);
            var seatIds = CopilotLicenceClassifier.ResolveSeatLicenceTypeIds(licenceTypes, seatLicenceTypeIdOverride);
            summary.DataSources.UserMetadataAvailable = true;
            SummarisePurchasedSeatCapacity(summary);

            // When an explicit override is supplied, the classification shown to the admin has to reflect
            // what was ACTUALLY counted. Leaving the automatic verdict in place meant the methodology page
            // and the workbook asserted that a SKU was excluded while every figure on the page included it.
            if (seatLicenceTypeIdOverride != null)
            {
                CopilotLicenceClassifier.ApplyOverride(summary.SeatLicenceTypes, seatIds);

                SummarisePurchasedSeatCapacity(summary);
            }

            if (seatIds.Count == 0)
            {
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.NoCopilotLicences);
                // The licence-opportunity side still works with no seats at all - that is exactly the
                // "should we buy Copilot?" case - so carry on rather than returning here.
            }

            // ----- 2. Availability probes -------------------------------------------------------
            var probesOperation = _telemetry.StepStarted(CopilotAdoptionSteps.DataSourceProbes);
            var probeWatch = System.Diagnostics.Stopwatch.StartNew();

            // Each of these decides whether a whole DATA SOURCE is used. A failure here degrades to the
            // same value as a genuine absence ("this tenant has no audit data"), which silently removes
            // entire sections and changes what the opportunities query is allowed to see. That is the
            // issue #360 defect one level up, so every probe failure marks the figures incomplete.
            summary.DataSources.AuditAvailable = await SafeScalarAsync(
                CopilotAdoptionSql.HasCopilotAuditDataSql,
                CopilotAdoptionSteps.DataSourceProbes,
                CopilotAdoptionQueries.AuditDataProbe,
                summary.Warnings,
                summary.WarningDetails,
                "Copilot audit data probe",
                () => summary.MarkFiguresIncomplete("Copilot audit data"),
                cancellationToken,
                new SqlParameter("@from", windowStart),
                new SqlParameter("@toExclusive", toExclusive)) == 1;

            // Every Copilot query filters on copilot_chats.time_stamp, so an interaction whose denormalised
            // columns have not been written yet is simply missing from the figures. Migration
            // DenormaliseCopilotChatUserAndTime backfills existing rows, and the importer merge repairs any
            // the upgrade window left behind - but until that has caught up the page would report numbers
            // that are quietly too low. Say so rather than presenting them as fact: that is the whole
            // lesson of issue #360.
            var backfillPending = await SafeScalarAsync(
                CopilotAdoptionSql.PendingCopilotBackfillSql,
                CopilotAdoptionSteps.DataSourceProbes,
                CopilotAdoptionQueries.PendingBackfillProbe,
                summary.Warnings,
                summary.WarningDetails,
                "Copilot interaction backfill probe",
                () => summary.MarkFiguresIncomplete("Copilot interaction backfill check"),
                cancellationToken) == 1;

            if (backfillPending)
            {
                summary.MarkFiguresIncomplete("Copilot interactions awaiting backfill");
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.CopilotBackfillPending);
            }

            summary.DataSources.CopilotUsageReportDate = await SafeDateAsync(
                CopilotAdoptionSql.LatestCopilotReportDateSql,
                CopilotAdoptionSteps.DataSourceProbes,
                CopilotAdoptionQueries.CopilotReportDate,
                summary.Warnings,
                summary.WarningDetails,
                "Copilot usage-report snapshot date",
                () => summary.MarkFiguresIncomplete("Copilot usage report"),
                cancellationToken,
                new SqlParameter("@settled", settled));
            summary.DataSources.CopilotUsageReportAvailable = summary.DataSources.CopilotUsageReportDate.HasValue;

            if (summary.DataSources.CopilotUsageReportDate.HasValue)
            {
                // Pin the report period as well as the date. Without this the snapshot join fans every
                // licensed user out across D7/D28/D90/D180 - see LatestCopilotReportPeriodSql.
                summary.DataSources.CopilotUsageReportPeriodDays = await SafeScalarAsync(
                    CopilotAdoptionSql.LatestCopilotReportPeriodSql,
                    CopilotAdoptionSteps.DataSourceProbes,
                    CopilotAdoptionQueries.CopilotReportPeriod,
                    summary.Warnings,
                    summary.WarningDetails,
                    "Copilot usage-report snapshot period",
                    // Failing to zero here does NOT disable the report join - it pins it to
                    // report_period_days IS NULL, which no current row matches, so every licensed user
                    // scores as unused while the page still claims the report was used.
                    () => summary.MarkFiguresIncomplete("Copilot usage-report snapshot period"),
                    cancellationToken,
                    new SqlParameter("@copilotReportDate", summary.DataSources.CopilotUsageReportDate.Value),
                    new SqlParameter("@windowDays", _options.WindowDays));
            }

            // This is the assessed daily-report window, not a MAX(fact date) completeness claim.
            // The same settlement boundary is used by the queries and the exact per-day outcome reader.
            summary.DataSources.M365UsageReportDate = settled;

            summary.DataSources.CopilotUsageReportObfuscated = await SafeScalarAsync(
                CopilotAdoptionSql.CopilotReportObfuscatedSql,
                CopilotAdoptionSteps.DataSourceProbes,
                CopilotAdoptionQueries.CopilotReportAnonymisation,
                summary.Warnings,
                summary.WarningDetails,
                "Copilot usage-report anonymisation check",
                // Left defaulting to "not obfuscated" on failure rather than failing closed: flipping it
                // would silently discard the per-user report source, trading one invisible degradation
                // for another. Flagging the figures incomplete is the honest signal, and matches how
                // every other failure in this method is handled.
                () => summary.MarkFiguresIncomplete("Copilot usage-report anonymisation check"),
                cancellationToken) == 1;

            DateTime? licenceHistoryStartUtc = null;
            var useLicenceHistory = false;
            if (_options.UsesExplicitDates && seatIds.Count > 0)
            {
                licenceHistoryStartUtc = await SafeDateAsync(
                    CopilotAdoptionSql.LicenceHistoryStartSql,
                    CopilotAdoptionSteps.DataSourceProbes,
                    CopilotAdoptionQueries.SeatAssignments,
                    summary.Warnings,
                    summary.WarningDetails,
                    "licence history availability",
                    () => summary.MarkFiguresIncomplete("licence history availability"),
                    cancellationToken);
                useLicenceHistory = licenceHistoryStartUtc.HasValue;

                if (useLicenceHistory && windowStart < licenceHistoryStartUtc.Value)
                {
                    CopilotAdoptionWarnings.Add(
                        summary,
                        CopilotAdoptionWarningKeys.LicenceHistoryPartialForRange,
                        new Dictionary<string, object>
                        {
                            { "historyStart", DateTime.SpecifyKind(licenceHistoryStartUtc.Value, DateTimeKind.Utc) },
                        });
                }
                else if (!useLicenceHistory)
                {
                    CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.LicenceHistoryUnavailableForRange);
                }
            }

            // Six to eight sequential round trips (the two report-period probes run only when a snapshot
            // exists), each of which can gate a whole section of the report. Left sequential on purpose: they
            // are cheap existence probes, and the licensed-user and opportunity queries below cannot be
            // shaped until their answers are known.
            if (summary.DataSources.CopilotUsageReportObfuscated)
            {
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.CopilotUsageReportConcealed);
            }

            if (!summary.DataSources.AuditAvailable && !summary.DataSources.CopilotUsageReportAvailable)
            {
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.NoCopilotData);
            }

            if (!summary.DataSources.AuditAvailable && summary.DataSources.CopilotUsageReportAvailable)
            {
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.AuditMissingUsingUsageReport);
            }

            var agentAuditAvailable = summary.DataSources.AuditAvailable;
            // The estate's independent history also matters when a rolling period is quiet.
            if (!agentAuditAvailable)
            {
                var agentProbeHistoryDays = CopilotAdoptionScoring.AgentHistoryWindowDays(_options);
                agentAuditAvailable = await SafeScalarAsync(
                    CopilotAdoptionSql.HasCopilotAuditDataSql,
                    CopilotAdoptionSteps.DataSourceProbes,
                    CopilotAdoptionQueries.AuditDataProbe,
                    summary.Warnings,
                    summary.WarningDetails,
                    "Copilot audit data probe",
                    () => summary.MarkFiguresIncomplete("Copilot audit data"),
                    cancellationToken,
                    new SqlParameter("@from", CopilotAdoptionScoring.WindowStartUtc(nowUtc, agentProbeHistoryDays)),
                    new SqlParameter("@toExclusive", nowUtc)) == 1;
            }

            probeWatch.Stop();
            var probesFailed = _firstStepFailures.TryGetValue(
                CopilotAdoptionSteps.DataSourceProbes, out var probesFailure);
            summary.Diagnostics.Record(
                CopilotAdoptionSteps.DataSourceProbes, probeWatch.ElapsedMilliseconds, probesFailed);
            _telemetry.StepCompleted(
                probesOperation, CopilotAdoptionSteps.DataSourceProbes,
                probeWatch.ElapsedMilliseconds, probesFailed, probesFailure);
            if (probesFailed) AttachPrerequisiteRetry(analysis, seatLicenceTypeIdOverride);

            return await CompleteAnalysisAsync(analysis, new AnalysisContext
            {
                NowUtc = nowUtc,
                WindowStart = windowStart,
                HistoryStart = historyStart,
                ToExclusive = toExclusive,
                ScoringNowUtc = scoringNowUtc,
                TrendStart = trendStart,
                TrendEndExclusive = trendEndExclusive,
                LatestSettled = latestSettled,
                Settled = settled,
                SeatIds = seatIds,
                UseLicenceHistory = useLicenceHistory,
                LicenceHistoryStartUtc = licenceHistoryStartUtc,
                AgentAuditAvailable = agentAuditAvailable,
            }, null, cancellationToken);
        }

        public Task<CopilotAdoptionAnalysis> RetryFailedStagesAsync(
            CopilotAdoptionAnalysis previous, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (previous?.RetryFailedStages == null)
                throw new InvalidOperationException("This analysis has no retryable stages.");
            return previous.RetryFailedStages(this, cancellationToken);
        }

        private static void AttachPrerequisiteRetry(CopilotAdoptionAnalysis analysis, IEnumerable<int> seatIds)
        {
            var failures = analysis.Summary.WarningDetails
                .Where(detail => detail.Key == CopilotAdoptionWarningKeys.CouldNotLoad).ToList();
            if (failures.Count == 0 || failures.Any(detail =>
                !detail.Values.TryGetValue("failure", out var kind) || !IsTransientFailureKind(kind as string)))
                return;

            var ids = seatIds?.ToArray();
            analysis.Summary.Diagnostics.CanRetryFailedStages = true;
            // Prerequisite failure invalidates dependent stages; unlike an independent chart, it needs a fresh plan.
            analysis.RetryFailedStages = (service, token) => service.AnalyseAsync(ids, token);
        }

        private sealed class AnalysisContext
        {
            public DateTime NowUtc, WindowStart, HistoryStart, ToExclusive, ScoringNowUtc;
            public DateTime TrendStart, TrendEndExclusive, LatestSettled, Settled;
            public List<int> SeatIds;
            public bool UseLicenceHistory, AgentAuditAvailable;
            public DateTime? LicenceHistoryStartUtc;
        }

        private async Task<CopilotAdoptionAnalysis> CompleteAnalysisAsync(
            CopilotAdoptionAnalysis analysis, AnalysisContext context,
            Dictionary<string, StepOutput> previousOutputs, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nowUtc = context.NowUtc;
            var windowStart = context.WindowStart;
            var historyStart = context.HistoryStart;
            var toExclusive = context.ToExclusive;
            var scoringNowUtc = context.ScoringNowUtc;
            var trendStart = context.TrendStart;
            var trendEndExclusive = context.TrendEndExclusive;
            var latestSettled = context.LatestSettled;
            var settled = context.Settled;
            var seatIds = context.SeatIds;
            var useLicenceHistory = context.UseLicenceHistory;
            var licenceHistoryStartUtc = context.LicenceHistoryStartUtc;
            var agentAuditAvailable = context.AgentAuditAvailable;
            var summary = analysis.Summary;
            var startedUtc = previousOutputs == null ? nowUtc : DateTime.UtcNow;
            summary.GeneratedUtc = startedUtc;
            if (previousOutputs != null)
            {
                foreach (var step in summary.Diagnostics.Steps)
                {
                    step.DurationMs = 0;
                    var operation = _telemetry.StepStarted(step.Step);
                    _telemetry.StepCompleted(operation, step.Step, 0, step.Failed);
                }
            }
            var foundation = summary.CopyForRetry();
            var foundationSql = new Dictionary<string, string>(analysis.Sql);

            // ----- 3-5. The heavy steps ---------------------------------------------------------
            // These run CONCURRENTLY. Every one of them depends only on the seat ids and the data-source
            // probes resolved above, and each writes to its own part of the result, so there is no order
            // between them - but they used to run one after another, which made the page cost their SUM.
            // With each step allowed up to QueryTimeoutSecs that is a worst case of ten times the timeout;
            // a tenant where several steps were slow spent minutes on the page and then failed, because
            // the client gave up before the sum finished. Run together, the cost is the SLOWEST step
            // rather than the total, and a step that degrades to a warning no longer delays the rest.
            var steps = new List<AnalysisStep>();

            if (seatIds.Count > 0)
            {
                steps.Add(new AnalysisStep(CopilotAdoptionSteps.LicensedUsers,
                    output => BuildLicensedUsersAsync(analysis, output, seatIds, windowStart, historyStart, toExclusive, scoringNowUtc, useLicenceHistory, licenceHistoryStartUtc, cancellationToken)));
                steps.Add(new AnalysisStep(CopilotAdoptionSteps.UsageByApp,
                    output => BuildUsageByAppAsync(analysis, output, seatIds, windowStart, toExclusive, useLicenceHistory, licenceHistoryStartUtc, cancellationToken)));
                steps.Add(new AnalysisStep(CopilotAdoptionSteps.SeatHolderTimeSaved,
                    output => BuildSeatHolderTimeSavedAsync(analysis, output, seatIds, windowStart, toExclusive, useLicenceHistory, licenceHistoryStartUtc, cancellationToken)));
                steps.Add(new AnalysisStep(CopilotAdoptionSteps.WeeklyTrend,
                    output => BuildWeeklyTrendAsync(analysis, output, seatIds, trendStart, trendEndExclusive, cancellationToken)));

                // Cowork readiness only means something for people who hold a Copilot seat: Cowork requires
                // a Copilot licence as a prerequisite, so assessing an unlicensed user for it would produce
                // a recommendation that cannot be acted on. Gated with the other seat-dependent steps.
                steps.Add(new AnalysisStep(CopilotAdoptionSteps.CoworkReadiness,
                    output => BuildCoworkReadinessAsync(analysis, output, seatIds, windowStart, toExclusive, useLicenceHistory, licenceHistoryStartUtc, cancellationToken)));
            }

            // Deliberately not gated on seatIds.Count - see BuildOpportunitiesAsync.
            steps.Add(new AnalysisStep(CopilotAdoptionSteps.LicenceOpportunities,
                output => BuildOpportunitiesAsync(analysis, output, seatIds, windowStart, toExclusive, useLicenceHistory, licenceHistoryStartUtc, cancellationToken)));

            // The populations Microsoft's own reporting cannot see. Agents and unlicensed Copilot Chat are
            // reported in their own right, not merely as inputs to the seat decision: an agent estate has
            // its own retirement problem, and unlicensed Chat use is the one Copilot population that is
            // invisible in Microsoft's usage reports.
            if (summary.DataSources.AuditAvailable)
            {
                steps.Add(new AnalysisStep(CopilotAdoptionSteps.UnlicensedPopulation,
                    output => BuildUnlicensedPopulationAsync(analysis, output, seatIds, windowStart, toExclusive, useLicenceHistory, licenceHistoryStartUtc, cancellationToken)));
                steps.Add(new AnalysisStep(CopilotAdoptionSteps.ResourceTypes,
                    output => BuildResourceTypesAsync(analysis, output, windowStart, toExclusive, cancellationToken)));
            }

            if (agentAuditAvailable)
            {
                steps.Add(new AnalysisStep(CopilotAdoptionSteps.AgentEstate,
                    output => BuildAgentEstateAsync(analysis, output, seatIds, windowStart, toExclusive, nowUtc, useLicenceHistory, licenceHistoryStartUtc, cancellationToken)));
            }

            // Authoring has its own feed; growth has its own fixed history range. A quiet selected
            // period must not suppress either. Each step probes its source before reading facts.
            steps.Add(new AnalysisStep(CopilotAdoptionSteps.AgentReach,
                output => BuildAgentReachAsync(analysis, output, windowStart, toExclusive, nowUtc, summary.DataSources.AuditAvailable, cancellationToken)));
            steps.Add(new AnalysisStep(CopilotAdoptionSteps.AgentGrowth,
                output => BuildAgentGrowthAsync(analysis, output, latestSettled, cancellationToken)));

            // Microsoft's own tenant figures stand on their own: they need neither a seat nor the audit import,
            // so this step is never gated. Last, so the warnings of every step above keep their order.
            var microsoftReportTo = _options.UsesExplicitDates && toExclusive.Date.AddDays(-1) < nowUtc.Date
                ? toExclusive.Date.AddDays(-1)
                : nowUtc.Date;
            steps.Add(new AnalysisStep(CopilotAdoptionSteps.MicrosoftReportFigures,
                output => BuildMicrosoftReportFiguresAsync(analysis, output, microsoftReportTo, cancellationToken)));

            if (previousOutputs != null)
            {
                foreach (var step in steps)
                {
                    if (previousOutputs.TryGetValue(step.Name, out var previous) && !previous.CanRetry)
                    {
                        step.Output = previous;
                        step.Failed = previous.QueryFailed;
                        step.Reused = true;
                    }
                    else
                    {
                        ResetStep(analysis, step.Name);
                    }
                }
            }

            var auditProbeFailed = summary.WarningDetails.Any(detail =>
                detail.Key == CopilotAdoptionWarningKeys.CouldNotLoad
                && detail.Values.TryGetValue("query", out var query)
                && Equals(query, CopilotAdoptionQueries.AuditDataProbe));
            (_telemetry as ICopilotAdoptionProgressPlan)?.SetPlan(
                new[] { CopilotAdoptionSteps.LicenceTypes, CopilotAdoptionSteps.DataSourceProbes }
                    .Concat(steps.Select(step => step.Name))
                    .Concat(new[] { CopilotAdoptionSteps.Scoring }),
                blockedSteps: auditProbeFailed ? new[]
                {
                    CopilotAdoptionSteps.UnlicensedPopulation, CopilotAdoptionSteps.ResourceTypes,
                    CopilotAdoptionSteps.AgentEstate,
                } : null);
            var coverageRead = await UsageReportCoverageStore.BeginPublicationAsync(UsageReportCoverageStore.Sources,
                windowStart.Date, settled, () => _usageReportCoverage ?? UsageReportCoverageStore.Open(new Config.AppConfig()),
                cancellationToken).ConfigureAwait(false);
            await RunStepsAsync(analysis, steps, _maxConcurrentSteps, previousOutputs == null, cancellationToken);

            var canRetryIndependentStages =
                !foundation.Diagnostics.Steps.Any(step => step.Failed) && steps.Any(step => step.Output.CanRetry);
            if (steps.Any(step => step.Output.QueryFailed && !step.Output.CanRetry))
                analysis.RetryFailedStages = null;
            summary.Diagnostics.CanRetryFailedStages = analysis.RetryFailedStages != null || canRetryIndependentStages;
            if (canRetryIndependentStages)
            {
                // Snapshot before coverage/scoring: retain stage results, not duplicate raw query payloads
                // or closures holding a previous service, request, telemetry instance or scored result.
                var seed = analysis.CopyForRetry();
                seed.Summary.Warnings = foundation.Warnings;
                seed.Summary.WarningDetails = foundation.WarningDetails;
                seed.Summary.IncompleteReasons = foundation.IncompleteReasons;
                seed.Summary.FiguresIncomplete = foundation.FiguresIncomplete;
                seed.Summary.Diagnostics = foundation.Diagnostics;
                seed.Sql = foundationSql;
                var outputs = steps.ToDictionary(step => step.Name, step => step.Output, StringComparer.Ordinal);
                AttachIndependentRetry(analysis, seed, context, outputs);
            }

            var scoringOperation = _telemetry.StepStarted(CopilotAdoptionSteps.Scoring);
            _telemetry.Checkpoint(CopilotAdoptionTelemetryStages.ScoringStarted);
            var scoringWatch = System.Diagnostics.Stopwatch.StartNew();
            var scoringFailed = false;
            CopilotAdoptionFailure scoringFailure = null;
            try
            {
                var meeting = await ReadMeetingWorkloadAsync(analysis, coverageRead, windowStart.Date, settled,
                    cancellationToken).ConfigureAwait(false);
                await ApplyWorkloadCoverageAsync(analysis, coverageRead, windowStart.Date, settled, cancellationToken).ConfigureAwait(false);
                // A concurrent refresh/purge or a mismatch with stored rows invalidates the observations.
                if (meeting.Status == CopilotMeetingWorkload.Available && !meeting.IsCertified(summary.DataSources.WorkloadCoverage))
                {
                    meeting.Status = CopilotMeetingWorkload.TeamsUnverified;
                    meeting.Rows = null;
                }
                analysis.MeetingWorkload = meeting;
                FinaliseSummary(analysis);
            }
            catch (Exception ex)
            {
                scoringFailed = true;
                scoringFailure = CopilotAdoptionFailure.From(ex);
                throw;
            }
            finally
            {
                scoringWatch.Stop();
                summary.Diagnostics.Record(
                    CopilotAdoptionSteps.Scoring, scoringWatch.ElapsedMilliseconds, scoringFailed);
                _telemetry.StepCompleted(
                    scoringOperation,
                    CopilotAdoptionSteps.Scoring,
                    scoringWatch.ElapsedMilliseconds,
                    scoringFailed,
                    scoringFailure);
                _telemetry.Checkpoint(
                    CopilotAdoptionTelemetryStages.ScoringCompleted, scoringWatch.ElapsedMilliseconds);
            }

            summary.Diagnostics.TotalMs = (long)(DateTime.UtcNow - startedUtc).TotalMilliseconds;
            return analysis;
        }

        private static void AttachIndependentRetry(
            CopilotAdoptionAnalysis analysis, CopilotAdoptionAnalysis seed, AnalysisContext context,
            Dictionary<string, StepOutput> outputs)
        {
            // A separate closure scope keeps the plan's previous service and analysis out of the retained state.
            analysis.RetryFailedStages = (service, token) =>
                service.CompleteAnalysisAsync(seed.CopyForRetry(), context, outputs, token);
        }

        private static bool IsTransientFailure(CopilotAdoptionFailure failure) =>
            failure != null && IsTransientFailureKind(failure.FailureKind);

        private static bool IsTransientFailureKind(string kind) =>
            kind == CopilotAdoptionFailureKinds.Timeout || kind == CopilotAdoptionFailureKinds.Deadlock
            || kind == CopilotAdoptionFailureKinds.Throttled || kind == CopilotAdoptionFailureKinds.Unavailable
            || kind == CopilotAdoptionFailureKinds.Connection;

        /// <summary>
        /// The resource-types chart is one query whose cost grows with the reporting window. After a timeout,
        /// an immediate second attempt usually times out too and delays the whole report, so the reader
        /// decides whether to run it again.
        /// </summary>
        private static bool IsLeftForManualRetry(AnalysisStep step) =>
            step.Name == CopilotAdoptionSteps.ResourceTypes
            && step.Output.FirstFailure?.FailureKind == CopilotAdoptionFailureKinds.Timeout;

        private static void ResetStep(CopilotAdoptionAnalysis analysis, string step)
        {
            var summary = analysis.Summary;
            switch (step)
            {
                case CopilotAdoptionSteps.LicensedUsers:
                    analysis.LicensedUsers = new List<LicensedUserAdoptionRow>();
                    analysis.LicensedUsersCapped = false;
                    analysis.LicensedUsersNotAnalysed = null;
                    summary.LicensedUsers = 0;
                    break;
                case CopilotAdoptionSteps.UsageByApp:
                    summary.UsageByApp = new List<AdoptionCategory>();
                    break;
                case CopilotAdoptionSteps.SeatHolderTimeSaved:
                    analysis.SeatHolderTimeSavedRows = new List<SeatHolderTimeSavedUserRow>();
                    analysis.SeatHolderTimeSavedAssessed = false;
                    break;
                case CopilotAdoptionSteps.WeeklyTrend:
                    summary.WeeklyTrend = new List<AdoptionSeries>();
                    summary.WeeklyVolumeTrend = new List<AdoptionSeries>();
                    break;
                case CopilotAdoptionSteps.CoworkReadiness:
                    analysis.CoworkSignals = new List<CoworkReadinessSignalRow>();
                    analysis.CoworkAuditAssessed = false;
                    summary.CoworkCreditPosition = new CoworkCreditPosition();
                    break;
                case CopilotAdoptionSteps.LicenceOpportunities:
                    analysis.Opportunities = new List<LicenceOpportunityRow>();
                    analysis.OpportunitiesCapped = null;
                    summary.UnlicensedActiveUsers = 0;
                    break;
                case CopilotAdoptionSteps.UnlicensedPopulation:
                    analysis.UnlicensedUsers = new List<UnlicensedUsageQueryRow>();
                    analysis.UnlicensedUsageAssessed = false;
                    summary.Unlicensed = new UnlicensedPopulationSummary();
                    break;
                case CopilotAdoptionSteps.ResourceTypes:
                    summary.TopResourceTypes = new List<AdoptionResourceTypeRow>();
                    break;
                case CopilotAdoptionSteps.AgentEstate:
                    analysis.Agents = new List<AgentUsageRow>();
                    analysis.AgentUsers = new List<AgentUserRow>();
                    analysis.AgentUsersCapped = false;
                    analysis.AgentPeriodUsage = null;
                    summary.Agents.HistoryDays = 0;
                    summary.Agents.UsageByDepartment = new List<AdoptionCategory>();
                    break;
                case CopilotAdoptionSteps.AgentReach:
                    analysis.AgentReachRows = null;
                    analysis.AgentInventoryReachRows = null;
                    analysis.AgentOrigins = null;
                    analysis.AgentReachDepartments = null;
                    analysis.AgentBuilders = new List<AgentBuilderRow>();
                    analysis.AgentBuildersAssessed = false;
                    break;
                case CopilotAdoptionSteps.AgentGrowth:
                    summary.Agents.Growth = new List<AgentGrowthWindow>();
                    summary.DataSources.AuditHistoryStartUtc = null;
                    break;
                case CopilotAdoptionSteps.MicrosoftReportFigures:
                    summary.MicrosoftReportDate = null;
                    summary.MicrosoftReportPeriodDays = null;
                    summary.MicrosoftReportVersion = null;
                    summary.MicrosoftReportPromptsSubmitted = null;
                    summary.MicrosoftReportAveragePromptsPerActiveUser = null;
                    break;
            }
        }

        /// <summary>One independent step of the analysis, and the work that produces it.</summary>
        private sealed class AnalysisStep
        {
            public AnalysisStep(string name, Func<StepOutput, Task> work)
            {
                Name = name;
                Work = work;
                Output = new StepOutput();
            }

            public string Name { get; }
            public Func<StepOutput, Task> Work { get; }
            public StepOutput Output { get; set; }
            public long DurationMs { get; set; }
            public bool Failed { get; set; }
            public bool Reused { get; set; }
        }

        /// <summary>
        /// The shared side-effects of one step, buffered rather than written straight to the analysis.
        /// </summary>
        /// <remarks>
        /// Steps run concurrently, and <see cref="CopilotAdoptionSummary.Warnings"/>, its incomplete-data
        /// reasons and <see cref="CopilotAdoptionAnalysis.Sql"/> are a plain <c>List</c> and
        /// <c>Dictionary</c> - concurrent writers would corrupt them outright.
        /// <para>
        /// Buffering rather than locking is the deliberate choice. A lock would make the writes safe but
        /// leave their ORDER decided by whichever query happened to finish first, so the same tenant would
        /// get its caveats in a different order on every load. The workbook export exists to be run before
        /// and after an enablement programme and diffed, and that comparison must not fill up with
        /// reordering noise. Merging these buffers in step order instead reproduces exactly the order the
        /// old sequential implementation produced.
        /// </para>
        /// <para>
        /// Everything else a step writes is a property it alone owns (its own rows, its own chart, its own
        /// counters), so those stay direct writes to the analysis.
        /// </para>
        /// </remarks>
        private sealed class StepOutput
        {
            /// <summary>Warnings raised by this step, in the order it raised them.</summary>
            public List<string> Warnings { get; } = new List<string>();

            /// <summary>Structured warnings matching <see cref="Warnings"/> by index.</summary>
            public List<CopilotAdoptionWarningDetail> WarningDetails { get; } = new List<CopilotAdoptionWarningDetail>();

            public void AddWarning(string key, IDictionary<string, object> values = null)
            {
                CopilotAdoptionWarnings.Add(Warnings, WarningDetails, key, values);
            }

            /// <summary>The queries this step ran, for the SQL tab.</summary>
            public Dictionary<string, string> Sql { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

            /// <summary>Datasets this step could not complete. Merged through MarkFiguresIncomplete.</summary>
            public List<string> IncompleteReasons { get; } = new List<string>();

            /// <summary>
            /// Whether any query in this step failed or timed out.
            /// </summary>
            /// <remarks>
            /// Recorded separately from the warnings because a step's warnings are not all failures -
            /// "the agent inventory was capped" is informational - and because SafeAsync turns a failed
            /// query into a warning and returns null, which means the step's own try/catch never sees an
            /// exception. Without this, a query that timed out was reported in the diagnostics as having
            /// succeeded, indistinguishable from one that was simply fast. That is not academic: during
            /// development a syntactically broken query showed up in the performance harness as a step
            /// that got 6.5x faster, because it failed instantly and the failure was invisible.
            /// </remarks>
            public bool QueryFailed { get; private set; }

            /// <summary>
            /// The first failure recorded in this step, so the step's own <c>StepFailed</c> event can say WHY
            /// (a timeout, a deadlock, a missing table) rather than only that one of its queries failed.
            /// </summary>
            public CopilotAdoptionFailure FirstFailure { get; private set; }

            private bool _hasPermanentFailure;
            public bool CanRetry => QueryFailed && FirstFailure != null && !_hasPermanentFailure;

            /// <summary>Records that a query in this step failed. See <see cref="QueryFailed"/>.</summary>
            public void MarkQueryFailed(CopilotAdoptionFailure failure = null)
            {
                QueryFailed = true;
                if (FirstFailure == null && failure != null) FirstFailure = failure;
                if (failure != null && !IsTransientFailure(failure)) _hasPermanentFailure = true;
            }

            /// <summary>Buffered equivalent of <see cref="CopilotAdoptionSummary.MarkFiguresIncomplete"/>.</summary>
            public void MarkIncomplete(string dataset)
            {
                if (!string.IsNullOrWhiteSpace(dataset) && !IncompleteReasons.Contains(dataset))
                {
                    IncompleteReasons.Add(dataset);
                }
            }
        }

        /// <summary>
        /// Runs the independent steps concurrently, then merges their buffered side-effects in step order.
        /// </summary>
        /// <remarks>
        /// Bounded by <see cref="MaxConcurrentSteps"/>. Unbounded concurrency would fire every heavy query
        /// at the database at once, which on a tier-capped Azure SQL database is a good way to turn one
        /// slow report into a whole-database stall that also hits the importer and every other page.
        /// <para>
        /// The merge happens even when a step throws. Only a cancellation or an outright bug gets this far
        /// (a query failure is already degraded to a warning by SafeAsync), but if one step faults the
        /// warnings the others produced are still the honest description of what was gathered.
        /// </para>
        /// </remarks>
        private async Task RunStepsAsync(
            CopilotAdoptionAnalysis analysis, List<AnalysisStep> steps, int maxConcurrency,
            bool retryFailures, CancellationToken cancellationToken)
        {
            if (steps.Count == 0) return;

            using (var gate = new SemaphoreSlim(Math.Min(Math.Max(1, maxConcurrency), steps.Count)))
            {
                var running = steps.Select(step => RunOneStepAsync(step, gate, cancellationToken)).ToArray();

                try
                {
                    await Task.WhenAll(running);
                    var retryable = steps.Where(step => !step.Reused && step.Output.CanRetry
                        && !IsLeftForManualRetry(step)).ToList();
                    if (retryFailures && retryable.Count > 0)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                        foreach (var step in retryable)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            ResetStep(analysis, step.Name);
                            step.Output = new StepOutput();
                            step.Failed = false;
                            await RunOneStepAsync(step, gate, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    // In step order, NOT completion order - see StepOutput.
                    foreach (var step in steps)
                    {
                        analysis.Summary.Diagnostics.Record(step.Name, step.DurationMs, step.Failed);

                        foreach (var warning in step.Output.Warnings)
                        {
                            analysis.Summary.Warnings.Add(warning);
                        }

                        foreach (var detail in step.Output.WarningDetails)
                        {
                            analysis.Summary.WarningDetails.Add(detail.Clone());
                        }

                        foreach (var reason in step.Output.IncompleteReasons)
                        {
                            analysis.Summary.MarkFiguresIncomplete(reason);
                        }

                        foreach (var entry in step.Output.Sql)
                        {
                            analysis.Sql[entry.Key] = entry.Value;
                        }
                    }
                }
            }
        }

        /// <summary>Runs and times one step, holding a slot in the concurrency gate while it works.</summary>
        private async Task RunOneStepAsync(
            AnalysisStep step, SemaphoreSlim gate, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            var operationId = _telemetry.StepStarted(step.Name);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            CopilotAdoptionFailure failure = null;
            try
            {
                if (!step.Reused) await step.Work(step.Output);
            }
            catch (Exception ex)
            {
                step.Failed = true;
                failure = CopilotAdoptionFailure.From(ex, cancellationToken.IsCancellationRequested);
                throw;
            }
            finally
            {
                watch.Stop();
                step.DurationMs += watch.ElapsedMilliseconds;

                // A query that failed or timed out was degraded to a warning by SafeAsync rather than
                // thrown, so the catch above never fires for it. Without this the diagnostics would
                // report the step as successful - see StepOutput.QueryFailed.
                if (step.Output.QueryFailed) step.Failed = true;

                _telemetry.StepCompleted(
                    operationId,
                    step.Name,
                    watch.ElapsedMilliseconds,
                    step.Failed,
                    failure ?? step.Output.FirstFailure);
                gate.Release();
            }
        }

        #region Agents and the unlicensed population

        /// <summary>
        /// The agent estate: every agent used in the history window, with the verdict on each.
        ///
        /// Uses the history window rather than the reporting period on purpose - an agent that has not
        /// been touched for six months is precisely the thing an inventory review is looking for, and
        /// it would be invisible in a 28-day window.
        /// </summary>
        private async Task BuildAgentEstateAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            List<int> seatIds,
            DateTime windowStart,
            DateTime toExclusive,
            DateTime nowUtc,
            bool useLicenceHistory,
            DateTime? licenceHistoryStartUtc,
            CancellationToken cancellationToken)
        {
            var summary = analysis.Summary;

            // The inventory reads its own, much shorter history than the rest of the analysis - see
            // CopilotAdoptionOptions.AgentHistoryDays. Never shorter than the reporting window, or an
            // agent used inside the period could be missing from its own inventory.
            var agentHistoryDays = CopilotAdoptionScoring.AgentHistoryWindowDays(_options);
            var agentHistoryStart = CopilotAdoptionScoring.WindowStartUtc(nowUtc, agentHistoryDays);
            var agentWindowStart = _options.UsesExplicitDates
                ? CopilotAdoptionScoring.WindowStartUtc(nowUtc, _options.WindowDays)
                : windowStart;
            var agentToExclusive = _options.UsesExplicitDates ? nowUtc : toExclusive;

            summary.Agents.HistoryDays = agentHistoryDays;

            var sql = CopilotAdoptionSql.AgentUsageSql(seatIds);
            var parameters = new Dictionary<string, object>
            {
                { "@from", agentWindowStart },
                { "@toExclusive", agentToExclusive },
                { "@historyFrom", agentHistoryStart },
                { "@maxRows", _options.MaxAgents },
            };
            output.Sql["agents"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

            var rows = await SafeAsync(
                () => QueryAsync<AgentUsageQueryRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.AgentEstate,
                CopilotAdoptionQueries.AgentUsage,
                output,
                "Copilot agent usage", cancellationToken);

            // Neither capped inventory rows nor seat-decision lists define the estate's population.
            // Read a single aggregate for the selected period, even when the inventory read failed.
            if (summary.DataSources.AuditAvailable)
            {
                var periodSql = CopilotAdoptionSql.AgentPeriodUsageSql(seatIds, useLicenceHistory);
                var periodParameters = new Dictionary<string, object>
                {
                    { "@from", windowStart },
                    { "@toExclusive", toExclusive },
                };
                if (useLicenceHistory) periodParameters["@historyStart"] = licenceHistoryStartUtc.Value;
                output.Sql["agentsInPeriod"] = CopilotAdoptionSql.ForDisplay(periodSql, periodParameters);

                var periodRows = await SafeAsync(
                    () => QueryAsync<AgentPeriodUsage>(periodSql, cancellationToken, ToSqlParameters(periodParameters)),
                    CopilotAdoptionSteps.AgentEstate,
                    CopilotAdoptionQueries.AgentPeriodUsage,
                    output,
                    "Copilot agent usage in the reporting period", cancellationToken);

                analysis.AgentPeriodUsage = periodRows?.SingleOrDefault();
                if (analysis.AgentPeriodUsage == null) output.MarkIncomplete("agent use in the reporting period");
            }

            if (rows == null) return;

            analysis.Agents = rows
                .Select(r => CopilotAdoptionScoring.ScoreAgent(r, nowUtc, _options))
                .OrderByDescending(a => a.Interactions)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (analysis.Agents.Count >= _options.MaxAgents)
            {
                output.AddWarning(
                    CopilotAdoptionWarningKeys.AgentInventoryCapped,
                    new Dictionary<string, object> { { "maxAgents", _options.MaxAgents } });
            }

            var byDeptSql = CopilotAdoptionSql.AgentUsageByDepartmentSql();
            var byDeptParameters = new Dictionary<string, object>
            {
                { "@from", agentWindowStart },
                { "@toExclusive", agentToExclusive },
                { "@top", _options.TopSegments },
                { "@minUsers", Math.Max(1, _options.MinSeatsPerSegment) },
            };
            output.Sql["agentsByDepartment"] = CopilotAdoptionSql.ForDisplay(byDeptSql, byDeptParameters);

            var byDept = await SafeAsync(
                () => QueryAsync<AgentDepartmentQueryRow>(byDeptSql, cancellationToken, ToSqlParameters(byDeptParameters)),
                CopilotAdoptionSteps.AgentEstate,
                CopilotAdoptionQueries.AgentUsageByDepartment,
                output,
                "agent usage by department", cancellationToken);

            if (byDept != null)
            {
                summary.Agents.UsageByDepartment = byDept
                    .Select(r => new AdoptionCategory { Label = r.Label, Value = r.Value, People = r.People })
                    .ToList();
            }

            var usersSql = CopilotAdoptionSql.AgentUsersSql(seatIds);
            var usersParameters = new Dictionary<string, object>
            {
                { "@from", agentWindowStart },
                { "@toExclusive", agentToExclusive },
                { "@maxRows", _options.MaxAgentUsersScored },
            };
            output.Sql["agentUsers"] = CopilotAdoptionSql.ForDisplay(usersSql, usersParameters);

            var agentUsers = await SafeAsync(
                () => QueryAsync<AgentUserRow>(usersSql, cancellationToken, ToSqlParameters(usersParameters)),
                CopilotAdoptionSteps.AgentEstate,
                CopilotAdoptionQueries.AgentUsers,
                output,
                "agent usage per person", cancellationToken);

            if (agentUsers != null)
            {
                foreach (var row in agentUsers)
                {
                    row.EmailDomain = CopilotAdoptionEmailDomain.From(row.UserPrincipalName, row.Mail);
                }

                analysis.AgentUsers = agentUsers;
                analysis.AgentUsersCapped = agentUsers.Count >= _options.MaxAgentUsersScored;
            }
        }

        /// <summary>
        /// Agents used in this many departments or more count as having spread beyond the team that made
        /// them (#647): two is a team and its neighbour, three is the beginning of a pattern.
        /// </summary>
        public const int AgentReachDepartmentThreshold = 3;

        /// <summary>
        /// Each stored agent's origin key, by <c>copilot_agents.id</c>, through the classifier the importer and the
        /// inventory share (#639) - never through <c>is_custom_agent</c> alone. Internal and static so the mapping
        /// can be tested without a database.
        /// </summary>
        internal static Dictionary<int, string> ResolveAgentOrigins(IEnumerable<AgentOriginRow> rows)
        {
            return (rows ?? Enumerable.Empty<AgentOriginRow>())
                .GroupBy(o => o.Id)
                .ToDictionary(
                    g => g.Key,
                    g => CopilotAgentOriginKeys.For(
                        CopilotAgentClassifier.ResolveStoredOrigin(g.First().AgentKey, g.First().IsCustomAgent)));
        }

        /// <summary>
        /// The (agent, person) pairs behind the agent breadth and depth figures (#646) and each agent's reach
        /// across departments (#647), and the people who build agents in Copilot Studio (#647).
        /// </summary>
        /// <remarks>
        /// <para>Breadth and depth describe the reporting period, like the department table they are columns
        /// of. Reach describes the agent inventory, which reads up to now even for a past range (see
        /// <see cref="BuildAgentEstateAsync"/>), so a past range reads the pairs once for each period; every
        /// other period is read once and shared.</para>
        /// <para>Builders come from Copilot Studio's authoring events, a different feed from the interactions
        /// above, and are never joined to them: see <see cref="CopilotAdoptionSql.AgentBuildersSql"/>.</para>
        /// </remarks>
        private async Task BuildAgentReachAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            DateTime windowStart,
            DateTime toExclusive,
            DateTime nowUtc,
            bool auditAvailableInWindow,
            CancellationToken cancellationToken)
        {
            var agentWindowStart = _options.UsesExplicitDates
                ? CopilotAdoptionScoring.WindowStartUtc(nowUtc, _options.WindowDays)
                : windowStart;
            var agentToExclusive = _options.UsesExplicitDates ? nowUtc : toExclusive;
            var sql = CopilotAdoptionSql.AgentReachSql();
            var warnedTooLarge = false;

            List<AgentReachRow> WithinCap(List<AgentReachRow> rows)
            {
                if (rows == null || rows.Count <= CopilotAdoptionSql.MaxAgentReachRows) return rows;

                // Withheld rather than computed from whichever rows arrived first: a figure computed from an
                // arbitrary part of the pairs would look exact and be wrong.
                if (!warnedTooLarge)
                {
                    output.AddWarning(
                        CopilotAdoptionWarningKeys.AgentReachTooLarge,
                        new Dictionary<string, object> { { "maxRows", CopilotAdoptionSql.MaxAgentReachRows } });
                    warnedTooLarge = true;
                }

                return null;
            }

            Dictionary<string, object> ReachParameters(DateTime from, DateTime to)
            {
                return new Dictionary<string, object>
                {
                    { "@from", from },
                    { "@toExclusive", to },
                    { "@maxRows", CopilotAdoptionSql.MaxAgentReachRows + 1 },
                };
            }

            if (auditAvailableInWindow)
            {
                var parameters = ReachParameters(windowStart, toExclusive);
                output.Sql["agentReach"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

                analysis.AgentReachRows = WithinCap(await SafeAsync(
                    () => QueryAsync<AgentReachRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                    CopilotAdoptionSteps.AgentReach,
                    CopilotAdoptionQueries.AgentReach,
                    output,
                    "agent use per person and department", cancellationToken));
            }

            if (analysis.AgentReachRows != null)
            {
                // Which of those agents count is decided in C# by the classifier #639 shares with the importer,
                // never by is_custom_agent in SQL. Read for every stored agent, so an agent the inventory does
                // not hold - past its row cap, or quiet since a past period - still gets its real origin.
                output.Sql["agentOrigins"] = CopilotAdoptionSql.AgentOriginsSql;

                var origins = await SafeAsync(
                    () => QueryAsync<AgentOriginRow>(CopilotAdoptionSql.AgentOriginsSql, cancellationToken),
                    CopilotAdoptionSteps.AgentReach,
                    CopilotAdoptionQueries.AgentOrigins,
                    output,
                    "agent origins", cancellationToken);

                if (origins != null)
                {
                    analysis.AgentOrigins = ResolveAgentOrigins(origins);
                }
            }

            if (agentWindowStart == windowStart && agentToExclusive == toExclusive)
            {
                analysis.AgentInventoryReachRows = analysis.AgentReachRows;
            }
            else
            {
                var parameters = ReachParameters(agentWindowStart, agentToExclusive);
                output.Sql["agentInventoryReach"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

                analysis.AgentInventoryReachRows = WithinCap(await SafeAsync(
                    () => QueryAsync<AgentReachRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                    CopilotAdoptionSteps.AgentReach,
                    CopilotAdoptionQueries.AgentInventoryReach,
                    output,
                    "agent reach across departments", cancellationToken));
            }

            if (analysis.AgentInventoryReachRows != null)
            {
                var departments = await SafeAsync(
                    () => QueryAsync<DepartmentNameRow>(CopilotAdoptionSql.AgentReachDepartmentsSql, cancellationToken),
                    CopilotAdoptionSteps.AgentReach,
                    CopilotAdoptionQueries.AgentReachDepartments,
                    output,
                    "department names", cancellationToken);

                if (departments == null)
                {
                    // Reach without department names would count departments it cannot name, and pick a home
                    // department it cannot show. Unknown is the honest answer.
                    analysis.AgentInventoryReachRows = null;
                }
                else
                {
                    analysis.AgentReachDepartments = departments
                        .GroupBy(d => d.Id)
                        .ToDictionary(g => g.Key, g => g.First().Name);
                }
            }

            var authoringImported = await SafeScalarAsync(
                CopilotAdoptionSql.CopilotStudioAuthoringImportedSql,
                CopilotAdoptionSteps.AgentReach,
                CopilotAdoptionQueries.AgentBuildersProbe,
                output,
                "Copilot Studio authoring events probe",
                null,
                cancellationToken) == 1;

            // Never imported is not "nobody builds agents": the builder figures stay unknown.
            if (!authoringImported) return;

            var buildersSql = CopilotAdoptionSql.AgentBuildersSql();
            var buildersParameters = new Dictionary<string, object>
            {
                { "@from", windowStart },
                { "@toExclusive", toExclusive },
            };
            output.Sql["agentBuilders"] = CopilotAdoptionSql.ForDisplay(buildersSql, buildersParameters);

            var builders = await SafeAsync(
                () => QueryAsync<AgentBuilderRow>(buildersSql, cancellationToken, ToSqlParameters(buildersParameters)),
                CopilotAdoptionSteps.AgentReach,
                CopilotAdoptionQueries.AgentBuilders,
                output,
                "Copilot Studio agent builders", cancellationToken);

            if (builders == null) return;

            foreach (var builder in builders)
            {
                builder.EmailDomain = CopilotAdoptionEmailDomain.From(builder.UserPrincipalName, builder.Mail);
            }

            analysis.AgentBuilders = builders;
            analysis.AgentBuildersAssessed = true;
        }

        /// <summary>
        /// Year-on-year agent growth: user-initiated agent use over consecutive 28-day windows ending on
        /// the last settled day, and Copilot Studio billing beside it as separate evidence of autonomous
        /// runs (#645). See <see cref="CopilotAdoptionAgentGrowth"/> for the rules.
        /// </summary>
        /// <remarks>
        /// A cheap existence probe of settled audit history gates three reads: the agent table for the
        /// scope decision (one row per agent), one bounded 392-day range seek over the series on the
        /// interaction index, and the billing table's date range. A failed billing read blanks
        /// only the billing evidence. A failed scope or usage read leaves the series empty, and the step's
        /// warning says why: counting agents the scope was meant to leave out would be the wrong number with
        /// the right label, and fourteen blank windows would read as "not measured" rather than "not loaded".
        /// </remarks>
        private async Task BuildAgentGrowthAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            DateTime lastSettledDay,
            CancellationToken cancellationToken)
        {
            var estate = analysis.Summary.Agents;
            estate.GrowthScope = CopilotAdoptionAgentGrowth.Scope;

            // Left empty unless the user-initiated figures load: a series of blank windows would read as
            // "not measured" when the truth is "could not be loaded", which the step's warning says instead.
            estate.Growth = new List<AgentGrowthWindow>();

            var auditHistoryAvailable = await SafeScalarAsync(
                CopilotAdoptionSql.HasCopilotAuditDataSql,
                CopilotAdoptionSteps.AgentGrowth,
                CopilotAdoptionQueries.AuditDataProbe,
                output,
                "Copilot audit data probe",
                () => output.MarkIncomplete("Copilot audit data"),
                cancellationToken,
                new SqlParameter("@from", System.Data.SqlTypes.SqlDateTime.MinValue.Value),
                new SqlParameter("@toExclusive", CopilotAdoptionAgentGrowth.SeriesToExclusiveUtc(lastSettledDay))) == 1;
            if (!auditHistoryAvailable) return;

            var agents = await SafeAsync(
                () => QueryAsync<AgentGrowthAgentRow>(CopilotAdoptionSql.AgentGrowthAgentsSql, cancellationToken),
                CopilotAdoptionSteps.AgentGrowth,
                CopilotAdoptionQueries.AgentGrowthAgents,
                output,
                "agents counted in agent growth", cancellationToken);

            if (agents == null) return;

            var parameters = new Dictionary<string, object>
            {
                { "@lastSettledDay", lastSettledDay },
                { "@seriesFrom", CopilotAdoptionAgentGrowth.SeriesFromUtc(lastSettledDay) },
                { "@seriesToExclusive", CopilotAdoptionAgentGrowth.SeriesToExclusiveUtc(lastSettledDay) },
            };

            var exclusions = CopilotAdoptionAgentGrowth.Exclusions(agents, CopilotAdoptionAgentGrowth.Scope);
            output.Sql["agentGrowth"] = CopilotAdoptionSql.AgentGrowthForDisplay(exclusions, parameters);

            var usage = await SafeAsync(
                () => QueryAsync<AgentGrowthQueryRow>(
                    CopilotAdoptionSql.AgentGrowthSql,
                    cancellationToken,
                    ToSqlParameters(parameters).Concat(CopilotAdoptionSql.AgentGrowthScopeParameters(exclusions)).ToArray()),
                CopilotAdoptionSteps.AgentGrowth,
                CopilotAdoptionQueries.AgentGrowth,
                output,
                "agent growth over 28-day windows", cancellationToken);

            if (usage == null) return;

            analysis.Summary.DataSources.AuditHistoryStartUtc =
                usage.Select(r => r.FirstCopilotInteractionUtc).FirstOrDefault(d => d.HasValue);

            output.Sql["agentGrowthBilling"] = CopilotAdoptionSql.ForDisplay(CopilotAdoptionSql.AgentGrowthBillingSql, parameters);

            var billing = await SafeAsync(
                () => QueryAsync<AgentGrowthBillingRow>(CopilotAdoptionSql.AgentGrowthBillingSql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.AgentGrowth,
                CopilotAdoptionQueries.AgentGrowthBilling,
                output,
                "Copilot Studio billed agents per 28-day window", cancellationToken);

            estate.Growth = CopilotAdoptionAgentGrowth.Build(lastSettledDay, usage, billing);
            estate.GrowthAuditHistoryStartUtc = usage.Select(r => r.FirstCopilotInteractionUtc).FirstOrDefault(d => d.HasValue);
        }

        /// <summary>
        /// Unlicensed Copilot Chat users, described the same way the licensed population is so the two
        /// can be compared directly.
        ///
        /// Deliberately a separate query from the licence-opportunity ranking: that one is capped and
        /// ordered by score, so its rows are a biased sample and must never be used to describe a
        /// population's shape.
        /// </summary>
        private async Task BuildUnlicensedPopulationAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            List<int> seatIds,
            DateTime windowStart,
            DateTime toExclusive,
            bool useLicenceHistory,
            DateTime? licenceHistoryStartUtc,
            CancellationToken cancellationToken)
        {
            var summary = analysis.Summary;

            var sql = CopilotAdoptionSql.UnlicensedUsageRowsSql(seatIds, useLicenceHistory);
            var parameters = new Dictionary<string, object>
            {
                { "@from", windowStart },
                { "@toExclusive", toExclusive },
                { "@maxRows", _options.MaxUnlicensedUsersScored },
            };
            if (useLicenceHistory) parameters["@historyStart"] = licenceHistoryStartUtc.Value;
            output.Sql["unlicensedUsage"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

            var rows = await SafeAsync(
                () => QueryAsync<UnlicensedUsageQueryRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.UnlicensedPopulation,
                CopilotAdoptionQueries.UnlicensedUsage,
                output,
                "unlicensed Copilot usage", cancellationToken);

            if (rows != null)
            {
                foreach (var row in rows)
                {
                    row.EmailDomain = CopilotAdoptionEmailDomain.From(row.UserPrincipalName, row.Mail);
                }

                analysis.UnlicensedUsers = rows;
                analysis.UnlicensedUsageAssessed = true;
                summary.Unlicensed.Truncated = rows.Count >= _options.MaxUnlicensedUsersScored;

                if (summary.Unlicensed.Truncated)
                {
                    output.AddWarning(
                        CopilotAdoptionWarningKeys.UnlicensedUsageCapped,
                        new Dictionary<string, object> { { "maxUsers", _options.MaxUnlicensedUsersScored } });
                }
            }

            var appSql = CopilotAdoptionSql.UnlicensedUsageByAppSql(seatIds, useLicenceHistory);
            var appParameters = new Dictionary<string, object>
            {
                { "@from", windowStart },
                { "@toExclusive", toExclusive },
                { "@top", _options.TopSegments },
            };
            if (useLicenceHistory) appParameters["@historyStart"] = licenceHistoryStartUtc.Value;
            output.Sql["unlicensedUsageByApp"] = CopilotAdoptionSql.ForDisplay(appSql, appParameters);

            var apps = await SafeAsync(
                () => QueryAsync<CategoryQueryRow>(appSql, cancellationToken, ToSqlParameters(appParameters)),
                CopilotAdoptionSteps.UnlicensedPopulation,
                CopilotAdoptionQueries.UnlicensedUsageByApp,
                output,
                "unlicensed Copilot usage by app", cancellationToken);

            if (apps != null)
            {
                summary.Unlicensed.UsageByApp = apps
                    .Select(r => new AdoptionCategory { Label = r.Label, Value = r.Value })
                    .ToList();
            }
        }

        /// <summary>
        /// How Microsoft's audit log typed the resources Copilot referenced when answering, with each
        /// value classified by what it actually describes.
        ///
        /// The classification is the point: <c>AccessedResources[].Type</c> mixes file kinds, Graph
        /// entity names, how the resource was used (CITATION) and grounding from outside the tenant
        /// (WebSearchQuery) in one field, so charting the raw values as "kinds of tenant content" was
        /// wrong for the largest bucket. See <see cref="CopilotAccessedResourceTaxonomy"/> and #468.
        /// </summary>
        private async Task BuildResourceTypesAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            DateTime windowStart,
            DateTime toExclusive,
            CancellationToken cancellationToken)
        {
            var sql = CopilotAdoptionSql.TopResourceTypesSql();
            var parameters = new Dictionary<string, object>
            {
                { "@from", windowStart },
                { "@toExclusive", toExclusive },
                { "@top", _options.TopSegments },
            };
            output.Sql["resourceTypes"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

            var rows = await SafeAsync(
                () => QueryAsync<CategoryQueryRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.ResourceTypes,
                CopilotAdoptionQueries.ResourceTypes,
                output,
                "Copilot accessed resource types", cancellationToken);

            if (rows == null) return;

            analysis.Summary.TopResourceTypes = rows
                .Select(r => new AdoptionResourceTypeRow
                {
                    Label = r.Label,
                    Value = r.Value,
                    // The query already substituted its own label for a missing type, which the
                    // taxonomy does not recognise and so classifies as Unclassified - which is what a
                    // reference with no type is.
                    Kind = CopilotAccessedResourceTaxonomy.Classify(r.Label),
                })
                .ToList();
        }

        #endregion

        #region Microsoft's own tenant figures

        /// <summary>
        /// Microsoft's tenant-wide prompt figures from the usage-report import's stored user-count summary
        /// (#642). One cheap query - see <see cref="CopilotAdoptionSql.MicrosoftReportFiguresSql"/>.
        /// </summary>
        /// <remarks>
        /// A failure is a warning and leaves every figure unknown. It does not mark the page incomplete: no
        /// other figure is derived from these, so the audit-derived figures are exactly as trustworthy without
        /// them.
        /// </remarks>
        private async Task BuildMicrosoftReportFiguresAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            DateTime reportTo,
            CancellationToken cancellationToken)
        {
            var sql = CopilotAdoptionSql.MicrosoftReportFiguresSql;
            var parameters = new Dictionary<string, object>
            {
                { "@reportTo", reportTo },
                { "@targetPeriodDays", CopilotAdoptionSql.MicrosoftReportTargetPeriodDays },
            };
            output.Sql["microsoftReportFigures"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

            var rows = await SafeAsync(
                () => QueryAsync<MicrosoftReportFiguresRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.MicrosoftReportFigures,
                CopilotAdoptionQueries.MicrosoftReportFigures,
                output,
                "Microsoft Copilot usage-report tenant figures", cancellationToken);

            ApplyMicrosoftReportFigures(analysis.Summary, rows?.FirstOrDefault());
        }

        /// <summary>
        /// Copies Microsoft's figures onto the summary exactly as the report stated them. A missing row - no
        /// summary imported, or the query failed - leaves every figure null, and a null in the row stays null:
        /// nothing here is ever coalesced to zero.
        /// </summary>
        internal static void ApplyMicrosoftReportFigures(CopilotAdoptionSummary summary, MicrosoftReportFiguresRow row)
        {
            if (summary == null) return;

            // UTC because it is a calendar date: unmarked, it is serialised without an offset and a browser
            // east of UTC reads midnight as the evening before.
            summary.MicrosoftReportDate = row == null ? (DateTime?)null : DateTime.SpecifyKind(row.ReportDate.Date, DateTimeKind.Utc);
            summary.MicrosoftReportPeriodDays = row?.ReportPeriodDays;
            summary.MicrosoftReportVersion = string.IsNullOrWhiteSpace(row?.ReportVersion) ? null : row.ReportVersion.Trim();
            summary.MicrosoftReportPromptsSubmitted = row?.PromptsSubmitted;
            summary.MicrosoftReportAveragePromptsPerActiveUser = row?.AveragePromptsSubmitted;
        }

        #endregion

        #region Licensed users

        private async Task BuildLicensedUsersAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            List<int> seatIds,
            DateTime windowStart,
            DateTime historyStart,
            DateTime toExclusive,
            DateTime nowUtc,
            bool useHistory,
            DateTime? historyStartUtc,
            CancellationToken cancellationToken)
        {
            var summary = analysis.Summary;

            // Seat assignments are read separately from the detail query for two reasons: it is the
            // only way to name every seat SKU a user holds (a user can hold more than one), and it
            // gives an exact licensed-user count that is not subject to the detail query's row cap.
            var assignmentsSql = useHistory
                ? CopilotAdoptionSql.SeatAssignmentsFromHistorySql(seatIds)
                : CopilotAdoptionSql.SeatAssignmentsSql(seatIds);
            output.Sql["seatAssignments"] = useHistory
                ? CopilotAdoptionSql.ForDisplay(assignmentsSql, new Dictionary<string, object> { { "@from", windowStart }, { "@toExclusive", toExclusive }, { "@historyStart", historyStartUtc.Value } })
                : assignmentsSql;

            var assignments = await SafeAsync(
                () => useHistory
                    ? QueryAsync<SeatAssignmentRow>(
                        assignmentsSql,
                        cancellationToken,
                        new SqlParameter("@from", windowStart),
                        new SqlParameter("@toExclusive", toExclusive),
                        new SqlParameter("@historyStart", historyStartUtc.Value))
                    : QueryAsync<SeatAssignmentRow>(assignmentsSql, cancellationToken),
                CopilotAdoptionSteps.LicensedUsers,
                CopilotAdoptionQueries.SeatAssignments,
                output,
                "Copilot licence assignments", cancellationToken);

            if (assignments == null)
            {
                // The seat count comes from here. Falling through with an empty list would report zero
                // licensed users - indistinguishable from a tenant that genuinely has none.
                output.MarkIncomplete("Copilot licence assignments");
                assignments = new List<SeatAssignmentRow>();
            }

            var assignmentsByUser = assignments
                .GroupBy(a => a.UserId)
                .ToDictionary(g => g.Key, g => g.ToList());

            var licencesByUser = assignmentsByUser
                .ToDictionary(
                    g => g.Key,
                    g => string.Join(", ", g.Value.Select(a => a.LicenceName)
                                            .Where(n => !string.IsNullOrWhiteSpace(n))
                                            .Distinct()
                                            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)));

            summary.LicensedUsers = licencesByUser.Count;

            var includeReport = summary.DataSources.CopilotUsageReportDate.HasValue
                                && !summary.DataSources.CopilotUsageReportObfuscated;

            var coworkAgentIds = await SafeAsync(
                () => QueryAsync<IntValueRow>(CopilotAdoptionSql.CoworkAgentIdsSql, cancellationToken),
                CopilotAdoptionSteps.LicensedUsers,
                CopilotAdoptionQueries.CoworkAgentLookup,
                output,
                "Cowork agent lookup", cancellationToken) ?? new List<IntValueRow>();

            var coworkIds = coworkAgentIds.Select(r => r.Value).ToList();

            var detailSql = CopilotAdoptionSql.LicensedUsersSql(seatIds, coworkIds, includeReport, useHistory);
            var parameters = new Dictionary<string, object>
            {
                { "@from", windowStart },
                { "@toExclusive", toExclusive },
                { "@historyFrom", historyStart },
                { "@maxRows", _options.MaxLicensedUsersScored },
            };
            if (useHistory)
            {
                parameters["@historyStart"] = historyStartUtc.Value;
            }
            if (includeReport)
            {
                parameters["@copilotReportDate"] = summary.DataSources.CopilotUsageReportDate.Value;
                parameters["@copilotReportPeriodDays"] = summary.DataSources.CopilotUsageReportPeriodDays;
            }

            output.Sql["licensedUsers"] = CopilotAdoptionSql.ForDisplay(detailSql, parameters);

            var rows = await SafeAsync(
                () => QueryAsync<LicensedUserUsageRow>(detailSql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.LicensedUsers,
                CopilotAdoptionQueries.LicensedUserDetail,
                output,
                "licensed user detail", cancellationToken);

            if (rows == null)
            {
                // Every rate, funnel stage, band and segment on the page is computed from this list. An
                // empty one renders as "nobody uses Copilot", which is the most damaging thing this tool
                // could say incorrectly.
                output.MarkIncomplete("licensed user detail");
                return;
            }

            if (rows.Count >= _options.MaxLicensedUsersScored)
            {
                output.AddWarning(
                    CopilotAdoptionWarningKeys.LicensedUserDetailCapped,
                    new Dictionary<string, object>
                    {
                        { "maxUsers", _options.MaxLicensedUsersScored },
                    });

                // Who the cap left out, from the uncapped assignments, so a filtered view can say how
                // many of its own people are missing rather than showing them as nobody.
                analysis.LicensedUsersNotAnalysed = NotAnalysed(assignmentsByUser.Keys, rows.Select(r => r.UserId));
                analysis.LicensedUsersCapped = true;
            }

            var tenureSql = CopilotAdoptionSql.CurrentSeatTenureSql(seatIds);
            output.Sql["currentSeatTenure"] = CopilotAdoptionSql.ForDisplay(
                tenureSql, new Dictionary<string, object> { { "@asOf", nowUtc } });
            var tenure = await SafeAsync(
                () => QueryAsync<LicensedUserUsageRow>(tenureSql, cancellationToken, new SqlParameter("@asOf", nowUtc)),
                CopilotAdoptionSteps.LicensedUsers,
                CopilotAdoptionQueries.CurrentSeatTenure,
                output,
                "current Copilot seat tenure", cancellationToken);
            // Missing history or a failed read leaves tenure unknown, never inferred from account age.
            var tenureByUser = (tenure ?? new List<LicensedUserUsageRow>()).ToDictionary(r => r.UserId);

            foreach (var row in rows)
            {
                string licences;
                row.SeatLicences = licencesByUser.TryGetValue(row.UserId, out licences) ? licences : null;
                if (tenureByUser.TryGetValue(row.UserId, out var holding))
                {
                    row.SeatObservedFromUtc = holding.SeatObservedFromUtc;
                    row.SeatObservationSource = holding.SeatObservationSource;
                }
                if (assignmentsByUser.TryGetValue(row.UserId, out var userAssignments))
                {
                    row.SeatLicenceTypeIds = userAssignments
                        .Select(a => a.LicenceTypeId)
                        .Distinct()
                        .ToList();
                    var heldDays = userAssignments
                        .Select(a => a.SeatHeldDays)
                        .Where(d => d.HasValue)
                        .Select(d => d.Value)
                        .ToList();
                    if (heldDays.Count > 0)
                    {
                        row.SeatHeldDays = heldDays.Max();
                    }
                }
            }

            analysis.LicensedUsers = rows
                .Select(row => CopilotAdoptionScoring.Score(
                    row, windowStart, nowUtc, summary.DataSources.AuditAvailable, _options))
                .ToList();

            // The exact count comes from the seat-assignment read; fall back to what was scored if
            // that query is the one that failed, so the percentages still have a sane denominator.
            if (summary.LicensedUsers == 0)
            {
                summary.LicensedUsers = analysis.LicensedUsers.Count;
            }
        }

        /// <summary>The seat holders a capped licensed-user query did not return, in the order given.</summary>
        internal static int[] NotAnalysed(IEnumerable<int> seatHolders, IEnumerable<int> analysed)
        {
            var covered = new HashSet<int>(analysed);
            return seatHolders.Where(id => !covered.Contains(id)).ToArray();
        }

        private async Task BuildSeatHolderTimeSavedAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            List<int> seatIds,
            DateTime windowStart,
            DateTime toExclusive,
            bool useHistory,
            DateTime? historyStartUtc,
            CancellationToken cancellationToken)
        {
            if (!analysis.Summary.DataSources.AuditAvailable)
            {
                return;
            }

            var coworkAgentIds = await SafeAsync(
                () => QueryAsync<IntValueRow>(CopilotAdoptionSql.CoworkAgentIdsSql, cancellationToken),
                CopilotAdoptionSteps.SeatHolderTimeSaved,
                CopilotAdoptionQueries.CoworkAgentLookup,
                output,
                "Cowork agent lookup", cancellationToken) ?? new List<IntValueRow>();

            var sql = CopilotAdoptionSeatTimeSql.SeatHolderTimeSavedSql(seatIds, coworkAgentIds.Select(r => r.Value), useHistory);
            var parameters = new Dictionary<string, object>
            {
                { "@from", windowStart },
                { "@toExclusive", toExclusive },
            };
            if (useHistory)
            {
                parameters["@historyStart"] = historyStartUtc.Value;
            }
            output.Sql["seatHolderTimeSaved"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

            var rows = await SafeAsync(
                () => QueryAsync<SeatHolderTimeSavedUserRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.SeatHolderTimeSaved,
                CopilotAdoptionQueries.SeatHolderTimeSaved,
                output,
                "seat-holder Copilot time-saved inputs", cancellationToken);

            if (rows != null)
            {
                analysis.SeatHolderTimeSavedRows = rows;
                analysis.SeatHolderTimeSavedAssessed = true;
            }
            else
            {
                output.MarkIncomplete("seat-holder Copilot time-saved inputs");
            }
        }

        private async Task BuildUsageByAppAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            List<int> seatIds,
            DateTime windowStart,
            DateTime toExclusive,
            bool useLicenceHistory,
            DateTime? licenceHistoryStartUtc,
            CancellationToken cancellationToken)
        {
            if (!analysis.Summary.DataSources.AuditAvailable)
            {
                return;
            }

            var sql = CopilotAdoptionSql.UsageByAppSql(seatIds, useLicenceHistory);
            var parameters = new Dictionary<string, object>
            {
                { "@from", windowStart },
                { "@toExclusive", toExclusive },
                { "@top", _options.TopSegments },
            };
            if (useLicenceHistory) parameters["@historyStart"] = licenceHistoryStartUtc.Value;
            output.Sql["usageByApp"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

            var rows = await SafeAsync(
                () => QueryAsync<CategoryQueryRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.UsageByApp,
                CopilotAdoptionQueries.LicensedUsageByApp,
                output,
                "Copilot usage by app", cancellationToken);

            if (rows == null) return;

            analysis.Summary.UsageByApp = rows
                .Select(r => new AdoptionCategory { Label = r.Label, Value = r.Value })
                .ToList();
        }

        private async Task BuildWeeklyTrendAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            List<int> seatIds,
            DateTime trendStart,
            DateTime trendEndExclusive,
            CancellationToken cancellationToken)
        {
            if (!analysis.Summary.DataSources.AuditAvailable)
            {
                return;
            }

            var coworkAgentIds = await SafeAsync(
                () => QueryAsync<IntValueRow>(CopilotAdoptionSql.CoworkAgentIdsSql, cancellationToken),
                CopilotAdoptionSteps.WeeklyTrend,
                CopilotAdoptionQueries.CoworkAgentLookup,
                output,
                "Cowork agent lookup", cancellationToken) ?? new List<IntValueRow>();

            var sql = CopilotAdoptionSql.WeeklyAdoptionTrendSql(seatIds, coworkAgentIds.Select(r => r.Value));
            var parameters = new Dictionary<string, object>
            {
                { "@trendFrom", trendStart },
                { "@trendTo", trendEndExclusive },
            };
            output.Sql["weeklyTrend"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

            var rows = await SafeAsync(
                () => QueryAsync<NamedWeekRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.WeeklyTrend,
                CopilotAdoptionQueries.WeeklyTrend,
                output,
                "weekly adoption trend", cancellationToken);

            if (rows == null) return;

            var coverageSql = CopilotAdoptionSql.WeeklyCopilotAuditCoverageSql;
            output.Sql["weeklyTrendCoverage"] = CopilotAdoptionSql.ForDisplay(coverageSql, parameters);
            var coverageRows = await SafeAsync(
                () => QueryAsync<WeekCoverageRow>(coverageSql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.WeeklyTrend,
                CopilotAdoptionQueries.WeeklyTrendCoverage,
                output,
                "weekly Copilot audit coverage", cancellationToken);

            if (coverageRows == null)
            {
                output.MarkIncomplete("weekly Copilot audit coverage");
                coverageRows = new List<WeekCoverageRow>();
            }

            var weekSpine = ClipLeadingUnverifiedWeeks(
                CompletedWeekSpine(trendStart, trendEndExclusive),
                coverageRows.Select(r => r.WeekStart.Date),
                rows);
            var coveredWeeks = coverageRows.Select(r => r.WeekStart.Date);

            var series = rows
                .GroupBy(r => r.SeriesName)
                .OrderBy(g => g.Key)
                .Select(g => new AdoptionSeries
                {
                    Name = g.Key,
                    Points = FillWeeks(weekSpine, g.ToList(), coveredWeeks),
                })
                .ToList();

            // Headcounts and interaction volumes come from one pass over the same rows, but they cannot
            // share an axis - a few hundred users plotted against tens of thousands of interactions
            // flattens the user line onto zero. Split into two charts.
            analysis.Summary.WeeklyTrend = series
                .Where(s => !CopilotAdoptionSql.VolumeTrendSeries.Contains(s.Name))
                .ToList();

            analysis.Summary.WeeklyVolumeTrend = series
                .Where(s => CopilotAdoptionSql.VolumeTrendSeries.Contains(s.Name))
                .ToList();
        }

        #endregion

        #region Licence opportunities

        private async Task BuildOpportunitiesAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            List<int> seatIds,
            DateTime windowStart,
            DateTime toExclusive,
            bool useLicenceHistory,
            DateTime? licenceHistoryStartUtc,
            CancellationToken cancellationToken)
        {
            var summary = analysis.Summary;

            // Deliberately not gated on seatIds.Count: the "should we buy Copilot?" case has no seat SKUs at
            // all, and that is exactly when this count matters most. UnlicensedActiveUsersSql renders an
            // empty id list as IN (-1), so every active user correctly counts as unlicensed. Requiring seats
            // here reported a flat zero while the candidate list below simultaneously showed real users.
            if (summary.DataSources.AuditAvailable)
            {
                var unlicensedSql = CopilotAdoptionSql.UnlicensedActiveUsersSql(seatIds, useLicenceHistory);
                var unlicensedParameters = new Dictionary<string, object> { { "@from", windowStart }, { "@toExclusive", toExclusive } };
                if (useLicenceHistory) unlicensedParameters["@historyStart"] = licenceHistoryStartUtc.Value;
                output.Sql["unlicensedActiveUsers"] = CopilotAdoptionSql.ForDisplay(unlicensedSql, unlicensedParameters);

                summary.UnlicensedActiveUsers = await SafeScalarAsync(
                    unlicensedSql,
                    CopilotAdoptionSteps.LicenceOpportunities,
                    CopilotAdoptionQueries.UnlicensedActiveUsers,
                    output,
                    "unlicensed Copilot users",
                    // Published as a headline KPI, and zero is a meaningful answer here - so a failure that
                    // reads as zero is indistinguishable from "nobody uses Copilot without a licence".
                    () => output.MarkIncomplete("unlicensed Copilot users"),
                    cancellationToken,
                    ToSqlParameters(unlicensedParameters));
            }

            var includeAudit = summary.DataSources.AuditAvailable;
            // Read retained observations from every workload, even when Teams is absent.
            // Publication gates below distinguish partial positives from verified zeros.
            var includeM365 = true;

            var sql = CopilotAdoptionSql.LicenceOpportunitiesSql(seatIds, _options, includeAudit, includeM365, useLicenceHistory);
            var parameters = new Dictionary<string, object>
            {
                { "@maxRows", _options.MaxOpportunityCandidates },
            };
            if (includeAudit || useLicenceHistory)
            {
                parameters["@from"] = windowStart;
                parameters["@toExclusive"] = toExclusive;
            }
            if (useLicenceHistory) parameters["@historyStart"] = licenceHistoryStartUtc.Value;
            if (includeM365)
            {
                // The Microsoft 365 figures are read across the whole window, not from one report date.
                // Date-only column, so the bound is the window's first calendar day rather than the
                // timestamp - otherwise the earliest day of the window is silently dropped.
                parameters["@m365From"] = windowStart.Date;
                parameters["@m365ReportDate"] = summary.DataSources.M365UsageReportDate.Value;
                parameters["@m365ToExclusive"] = (summary.DataSources.M365UsageReportDate.Value.Date.AddDays(1) < toExclusive.Date ? summary.DataSources.M365UsageReportDate.Value.Date.AddDays(1) : toExclusive.Date);
            }

            output.Sql["licenceOpportunities"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

            var rows = await SafeAsync(
                () => QueryAsync<UnlicensedUserSignalRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.LicenceOpportunities,
                CopilotAdoptionQueries.LicenceOpportunities,
                output,
                "licence opportunities", cancellationToken);

            if (rows == null)
            {
                // RecommendedForLicence is published as a headline KPI and the opportunity list drives a
                // whole tab and a CSV export. This is one of the queries that times out at the median on a
                // large tenant, so a silent empty list here reads as "nobody is worth a licence".
                output.MarkIncomplete("licence opportunities");
                return;
            }

            if (!includeM365)
            {
                output.AddWarning(CopilotAdoptionWarningKeys.LicenceCandidatesAuditOnly);
            }

            // TOP (@maxRows) returned a full page: candidates below the cut were never scored, so every
            // figure built from this list - the licence estimate above all - is a floor rather than a total.
            analysis.OpportunitiesCapped = rows.Count >= _options.MaxOpportunityCandidates;

            analysis.Opportunities = rows.Select(r => CopilotAdoptionScoring.ScoreOpportunity(r, _options)).ToList();
        }

        #endregion

        #region Cowork readiness

        /// <summary>
        /// Scores every Copilot seat holder for Cowork readiness.
        ///
        /// <para>Runs concurrently with the other heavy steps and writes only to its own part of the
        /// result, so a failure here costs the Cowork tab and nothing else. That matters more than usual:
        /// this step depends on the Microsoft 365 usage reports, which are a separate import from the
        /// Copilot audit log and routinely absent on a new installation.</para>
        ///
        /// <para>The Copilot engagement score is joined in from the already-scored licensed users rather
        /// than recomputed, so the two tabs can never disagree about whether someone is fluent. That does
        /// make this step depend on <see cref="BuildLicensedUsersAsync"/> having populated
        /// <see cref="CopilotAdoptionAnalysis.LicensedUsers"/> - which is why the join happens in
        /// <see cref="FinaliseCowork"/> during scoring, after every step has completed, rather than here
        /// while they are still running in parallel.</para>
        /// </summary>
        private async Task BuildCoworkReadinessAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            List<int> seatIds,
            DateTime windowStart,
            DateTime toExclusive,
            bool useLicenceHistory,
            DateTime? licenceHistoryStartUtc,
            CancellationToken cancellationToken)
        {
            var summary = analysis.Summary;
            var includeAudit = summary.DataSources.AuditAvailable;
            var includeM365 = true;

            var coworkAgentIds = new List<IntValueRow>();
            if (includeAudit)
            {
                coworkAgentIds = await SafeAsync(
                    () => QueryAsync<IntValueRow>(CopilotAdoptionSql.CoworkAgentIdsSql, cancellationToken),
                    CopilotAdoptionSteps.CoworkReadiness,
                    CopilotAdoptionQueries.CoworkAgentLookup,
                    output,
                    "Cowork agent lookup", cancellationToken);

                if (coworkAgentIds == null)
                {
                    output.MarkIncomplete("Cowork agent lookup");
                    coworkAgentIds = new List<IntValueRow>();
                }
            }

            var agentIds = coworkAgentIds.Select(r => r.Value).ToList();

            var sql = CopilotAdoptionSql.CoworkReadinessSql(
                seatIds, agentIds, _options, includeAudit, includeM365, useLicenceHistory);

            var parameters = new Dictionary<string, object>
            {
                { "@maxRows", _options.MaxCoworkUsersScored },
            };
            if (includeAudit || useLicenceHistory)
            {
                parameters["@from"] = windowStart;
                parameters["@toExclusive"] = toExclusive;
            }
            if (useLicenceHistory) parameters["@historyStart"] = licenceHistoryStartUtc.Value;
            if (includeM365)
            {
                // Date-only columns, so the lower bound is the window's first calendar day rather than the
                // timestamp - otherwise the earliest day of the window is silently dropped.
                parameters["@m365From"] = windowStart.Date;
                parameters["@m365ReportDate"] = summary.DataSources.M365UsageReportDate.Value;
                parameters["@m365ToExclusive"] = (summary.DataSources.M365UsageReportDate.Value.Date.AddDays(1) < toExclusive.Date ? summary.DataSources.M365UsageReportDate.Value.Date.AddDays(1) : toExclusive.Date);
            }

            output.Sql["coworkReadiness"] = CopilotAdoptionSql.ForDisplay(sql, parameters);

            var rows = await SafeAsync(
                () => QueryAsync<CoworkReadinessSignalRow>(sql, cancellationToken, ToSqlParameters(parameters)),
                CopilotAdoptionSteps.CoworkReadiness,
                CopilotAdoptionQueries.CoworkReadiness,
                output,
                "Cowork readiness", cancellationToken);

            if (rows == null)
            {
                // The prime-candidate count is a headline KPI and this list drives a whole tab and its CSV
                // export. An empty list here would read as "nobody is a candidate for Cowork", which is a
                // finding rather than a fault.
                output.MarkIncomplete("Cowork readiness");
                return;
            }

            foreach (var row in rows)
            {
                row.EmailDomain = CopilotAdoptionEmailDomain.From(row.UserPrincipalName, row.Mail);
            }

            if (!includeM365)
            {
                output.AddWarning(CopilotAdoptionWarningKeys.CoworkM365UsageMissing);
            }

            if (!includeAudit)
            {
                output.AddWarning(CopilotAdoptionWarningKeys.CoworkAuditMissing);
            }

            // Credits are a decoration on this tab, not a load-bearing figure, and they come from a
            // SEPARATE import whose tables a database predating the agent-cost migration does not have
            // at all. Probe first: without this, every Cowork analysis on such a database would raise
            // "Invalid object name" as a warning, which reads as a fault rather than as an import that
            // was never enabled - and a page whose warnings cry wolf stops being read.
            var hasCreditTables = await SafeScalarAsync(
                CopilotAdoptionSql.HasCreditTablesSql,
                CopilotAdoptionSteps.CoworkReadiness,
                CopilotAdoptionQueries.CoworkCreditProbe,
                output,
                "Copilot Credit table probe",
                // No MarkIncomplete: an absent optional import does not make the readiness figures wrong.
                null,
                cancellationToken) == 1;

            if (hasCreditTables)
            {
                await AddCoworkCreditsAsync(analysis, output, rows, seatIds, windowStart, toExclusive, useLicenceHistory, licenceHistoryStartUtc, cancellationToken);
            }

            // Stored raw. Scoring happens in FinaliseCowork, once the licensed-user step has finished and
            // the engagement scores are available to join against - the same raw-then-finalise shape the
            // unlicensed population already uses.
            analysis.CoworkSignals = rows;
            analysis.CoworkAuditAssessed = includeAudit;
        }

        /// <summary>
        /// Attaches optional Copilot Studio credit data: the tenant capacity snapshot.
        ///
        /// <para><b>It does not measure Cowork funding, usage or spend.</b> It is from the separate
        /// Copilot Studio credit import and must be labelled accordingly.</para>
        /// </summary>
        private async Task AddCoworkCreditsAsync(
            CopilotAdoptionAnalysis analysis,
            StepOutput output,
            List<CoworkReadinessSignalRow> rows,
            List<int> seatIds,
            DateTime windowStart,
            DateTime toExclusive,
            bool useLicenceHistory,
            DateTime? licenceHistoryStartUtc,
            CancellationToken cancellationToken)
        {
            var summary = analysis.Summary;

            // Per-seat-holder Copilot Studio credits are no longer read: Microsoft's usage reports, the only supported source
            // of Copilot Studio consumption, have no person. PerUserCreditsAvailable stays false and TotalCopilotCredits null,
            // so the tab shows no per-person credit column. The capacity snapshot below is tenant-wide and still valid.

            var capacity = await SafeAsync(
                () => QueryAsync<CreditCapacityRow>(
                    CopilotAdoptionSql.CoworkCreditCapacitySql, cancellationToken),
                CopilotAdoptionSteps.CoworkReadiness,
                CopilotAdoptionQueries.CoworkCreditCapacity,
                output,
                "Copilot Studio credit capacity", cancellationToken);

            var snapshot = capacity?.FirstOrDefault();
            if (snapshot != null)
            {
                var position = summary.CoworkCreditPosition;
                position.Available = true;
                position.SnapshotUtc = snapshot.SnapshotUtc;
                position.Entitled = snapshot.Entitled;
                position.Consumed = snapshot.Consumed;
                position.AvailableCredits = snapshot.AvailableCredits;
                position.PayAsYouGoConsumed = snapshot.PayAsYouGoConsumed;
                position.Status = snapshot.Status;
            }
        }

        #endregion

        #region Summary assembly

        /// <summary>
        /// Turns the scored rows into the headline figures and breakdown charts. Pure - no database -
        /// so the whole executive view can be unit-tested from hand-written user rows.
        /// </summary>
        public void FinaliseSummary(CopilotAdoptionAnalysis analysis)        {
            if (analysis == null) throw new ArgumentNullException(nameof(analysis));

            var summary = analysis.Summary;
            var users = analysis.LicensedUsers ?? new List<LicensedUserAdoptionRow>();

            // Everything raised up to this point describes a DATA SOURCE - a failed query, a capped
            // result set, a missing import - and stays true of any subset of the population. Everything
            // this method adds describes the population itself. Splitting them here is what lets a
            // domain-scoped view inherit the first set and recompute the second for its own numbers,
            // instead of either losing "the audit import is behind" or quoting the tenant-wide count of
            // report-sourced users next to one subsidiary's figures.
            summary.SourceWarnings = new List<string>(summary.Warnings);
            summary.SourceWarningDetails = summary.WarningDetails.Select(d => d.Clone()).ToList();

            SummarisePurchasedSeatCapacity(summary);
            summary.GuidanceCatalogueVersion = CopilotAdoptionGuidanceCatalogue.Version;
            summary.GuidanceLinks = CopilotAdoptionGuidanceCatalogue.All.ToList();

            if (summary.LicensedUsers == 0)
            {
                summary.LicensedUsers = users.Count;
            }

            // Every rate below divides by the users actually scored, NOT by the seat count. Those are
            // the same number unless the detail query hit its row cap - and when it does, dividing by
            // the seat count is arithmetically wrong rather than merely approximate: a 200,000-seat
            // tenant scored 50,000 deep could never report adoption above 25%, however healthy it
            // really was, and the funnel would open with a 75% drop that is pure measurement artefact.
            summary.ScoredUsers = users.Count;
            summary.MeetingWorkload = CopilotMeetingWorkload.Build(analysis.MeetingWorkload, users);
            var denominator = summary.ScoredUsers;
            var reportSourcedUsers = users
                .Where(IsUsageReportSourced)
                .ToList();
            var auditInteractionUsers = users
                .Where(u => !IsUsageReportSourced(u))
                .ToList();
            var analysisWindowDays = summary.WindowDays > 0 ? summary.WindowDays : _options.WindowDays;
            summary.UsageReportSourcedUsers = reportSourcedUsers.Count;
            summary.UsageReportSourcedUserPct = CopilotAdoptionScoring.Percentage(reportSourcedUsers.Count, denominator);
            summary.UsageReportWindowMismatch = reportSourcedUsers.Count > 0
                && summary.DataSources.CopilotUsageReportPeriodDays > 0
                && summary.DataSources.CopilotUsageReportPeriodDays != analysisWindowDays;

            if (summary.ScoredUsers > 0 && summary.ScoredUsers < summary.LicensedUsers)
            {
                CopilotAdoptionWarnings.Add(
                    summary,
                    CopilotAdoptionWarningKeys.LicensedUsersSubset,
                    new Dictionary<string, object>
                    {
                        { "licensedUsers", summary.LicensedUsers },
                        { "scoredUsers", summary.ScoredUsers },
                    });
            }

            if (summary.UsageReportSourcedUsers > 0)
            {
                CopilotAdoptionWarnings.Add(
                    summary,
                    CopilotAdoptionWarningKeys.UsageReportSourcedUsers,
                    new Dictionary<string, object>
                    {
                        { "count", summary.UsageReportSourcedUsers },
                        { "userPlural", summary.UsageReportSourcedUsers == 1 ? string.Empty : "s" },
                        { "percentage", summary.UsageReportSourcedUserPct },
                    });
            }

            if (summary.UsageReportWindowMismatch)
            {
                CopilotAdoptionWarnings.Add(
                    summary,
                    CopilotAdoptionWarningKeys.UsageReportWindowMismatch,
                    new Dictionary<string, object>
                    {
                        { "reportDays", summary.DataSources.CopilotUsageReportPeriodDays },
                        { "analysisDays", analysisWindowDays },
                    });
            }

            summary.ActiveUsers = users.Count(u => u.Band > AdoptionBand.Dormant);
            summary.NeverUsedUsers = users.Count(u => u.Band == AdoptionBand.NeverUsed);
            summary.DormantUsers = users.Count(u => u.Band == AdoptionBand.Dormant);
            summary.HabitualUsers = users.Count(u => CopilotAdoptionScoring.IsHabitual(u.Band));
            // ----- Reclaim: tiers first, then the two things held back from the headline -----
            //
            // Written for the combination, not taken from either side. Two independent mechanisms now
            // keep a seat out of "Reclaimable licences", and they compose:
            //
            //   * confidence tiering  - certain + probable only; review and excluded are parked
            //   * window mismatch     - a row scored from Microsoft's report over a period that is not
            //                           the selected window cannot justify taking a licence away
            //
            // Both hold-backs are published, because a headline that quietly disagrees with the band
            // breakdown loses a licence argument however good the reason behind it. The identity that
            // must hold on screen - asserted by CopilotAdoptionTests - is:
            //
            //   NeverUsed + Dormant + ReclaimSeatsFromActiveBands
            //     == ReclaimableSeats + ReclaimSeatsHeldBackForWindowMismatch + ReclaimSeatsHeldBackForReview
            //        + ReclaimSeatsNoLongerHeld
            //
            // The left-hand extra term is there because "certain" is not a subset of the idle bands: a
            // disabled account that was active right up to the day it was disabled is the clearest
            // reclaim there is, and it is not in NeverUsed + Dormant.
            summary.DisabledLicensedUsers = users.Count(u => u.AccountEnabled == false && u.HoldsSeatToday != false);
            summary.ReclaimCertainSeats = users.Count(u => IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Certain));
            summary.ReclaimProbableSeats = users.Count(u => IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Probable));
            summary.ReclaimReviewSeats = users.Count(u => IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Review));
            summary.ReclaimExcludedUsers = users.Count(u => IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Excluded));
            summary.ExpiredReclaimExclusions = users.Count(u => u.ReclaimExclusionExpired);
            summary.TooNewToJudgeUsers = users.Count(u => u.TooNewToJudge);

            var reclaimCandidates = users
                .Where(u => IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Certain)
                         || IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Probable))
                .ToList();

            // The window-mismatch hold-back only applies to PROBABLE seats. Probable is an inference
            // from an absence of recorded use, and an absence measured over Microsoft's period rather
            // than the selected one is not evidence about the selected one. Certain is not an
            // inference at all - the account is disabled - so a report-period technicality must never
            // remove a disabled seat from the reclaim total. Before this was restricted, the mismatch
            // held back exactly the wrong rows: see the note on IsUsageReportSourced.
            var heldBackForWindowMismatch = summary.UsageReportWindowMismatch
                ? reclaimCandidates.Count(u =>
                    IsUsageReportSourced(u)
                    && IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Probable))
                : 0;

            summary.ReclaimSeatsHeldBackForWindowMismatch = heldBackForWindowMismatch;
            summary.ReclaimableSeats = users.Count(u => CountsAsReclaimableSeat(u, summary.UsageReportWindowMismatch));
            summary.ReclaimSeatsFromActiveBands = reclaimCandidates.Count(u => !IsIdleBand(u.Band));
            summary.ReclaimSeatsHeldBackForReview = users.Count(u =>
                IsIdleBand(u.Band)
                && (IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Review)
                    || IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Excluded)));
            summary.ReclaimSeatsNoLongerHeld = users.Count(u => IsIdleBand(u.Band) && u.HoldsSeatToday == false);

            summary.ReclaimCaveatKey = CopilotAdoptionWarningKeys.ReclaimCaveat;
            summary.ReclaimCaveat = "Reclaim excludes admin exclusions and separates review-only cases. Leave, part-time patterns, service/shared accounts and role-based mailboxes are not detectable from Microsoft 365 usage data.";
            PopulateAssignedIdleBySku(summary, users);
            // Report-sourced rows carry Microsoft's prompt count in Interactions. Do not publish a total
            // that adds prompts to audit-log interactions; they are different units over potentially
            // different windows.
            summary.TotalInteractions = auditInteractionUsers.Sum(u => u.Interactions);
            summary.AuditActiveUsers = auditInteractionUsers.Count(CopilotAdoptionScoring.IsActive);

            summary.AdoptionRatePct = CopilotAdoptionScoring.Percentage(summary.ActiveUsers, denominator);
            summary.HabitRatePct = CopilotAdoptionScoring.Percentage(summary.HabitualUsers ?? 0, denominator);
            summary.AverageAdoptionScore = users.Count == 0
                ? 0
                : Math.Round(users.Average(u => u.AdoptionScore), 1, MidpointRounding.AwayFromZero);
            summary.MedianAdoptionScore = CopilotAdoptionScoring.Median(users.Select(u => u.AdoptionScore));

            // Cowork use comes from the Copilot audit log only (#692): people with at least one Cowork
            // interaction in the window. Interactions are counted, never tasks.
            summary.CoworkAuditUsers = users.Count(u => u.CoworkInteractions > 0);
            summary.CoworkInteractions = users.Sum(u => u.CoworkInteractions);
            summary.CoworkUsers = summary.CoworkAuditUsers;
            summary.CoworkEligibilityKnown = summary.CoworkEligibleUsers.HasValue;
            summary.CoworkAdoptionPct = summary.CoworkEligibilityKnown
                ? (double?)CopilotAdoptionScoring.Percentage(summary.CoworkUsers.Value, summary.CoworkEligibleUsers.Value)
                : null;
            if (!summary.CoworkEligibilityKnown && summary.CoworkUsers.GetValueOrDefault() > 0)
            {
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.CoworkEligibilityUnknown);
            }
            // Only claim a Cowork signal when Cowork was actually seen. On a tenant that has not been enabled
            // for it, "0% Cowork adoption" reads as a failure rather than as "not available".
            summary.CoworkDetected = summary.CoworkInteractions.GetValueOrDefault() > 0;

            summary.Funnel = BuildFunnel(summary, users);
            summary.BandBreakdown = BuildBandBreakdown(users);
            summary.HabitBuckets = BuildHabitBuckets(users.Select(u => (double)u.ActiveDays));
            summary.ActionPlan = BuildActionPlan(users);
            summary.Concentration = CopilotAdoptionScoring.Concentration(
                auditInteractionUsers.Where(CopilotAdoptionScoring.IsActive).Select(u => u.Interactions));
            summary.ScoreProfiles = BuildScoreProfiles(auditInteractionUsers);
            summary.AdoptionByDepartment = BuildSegments(users, u => u.Department, "(no department)", s => s.AdoptionRatePct);
            summary.HabitByDepartment = BuildSegments(users, u => u.Department, "(no department)", HabitRatePct);
            summary.AdoptionByCountry = BuildSegments(users, u => u.Country, "(no country)", s => s.AdoptionRatePct);
            summary.IntensityByDepartment = BuildIntensity(auditInteractionUsers, u => u.Department, "(no department)");
            summary.AccountabilityDimension = NormaliseAccountabilityDimension(_options.AccountabilityDimension);
            summary.AccountabilityDimensionLabel = AccountabilityDimensionLabel(summary.AccountabilityDimension);
            if (summary.AccountabilityRollup.Count == 0)
            {
                summary.AccountabilityRollup = BuildAccountabilityRollup(users, summary.AccountabilityDimension);
            }

            // Do people managers use Copilot themselves, and how do their teams compare (#641)? From the
            // rows already in memory: one dictionary build and one pass, no SQL. Resolved against the
            // whole tenant's rows even in a narrowed view, and after the department breakdown, whose
            // departments it is shown beside.
            CopilotAdoptionManagerModelling.Apply(analysis, "(no department)", _options.MinSeatsPerSegment);

            FinaliseAgents(analysis);
            FinaliseUnlicensed(analysis);
            FinaliseCowork(analysis);
            CopilotAdoptionCoworkOpportunity.Apply(analysis, _options);
            FinaliseSeatHolderTimeSaved(analysis);
            var agentFigures = BuildAgentAdoptionFigures(analysis);
            summary.CombinedByDepartment = BuildCombinedSegments(analysis, agentFigures);
            ApplyAgentAdoptionFigures(summary, agentFigures);

            var opportunities = analysis.Opportunities ?? new List<LicenceOpportunityRow>();
            var recommended = opportunities.Where(o => o.Recommended).ToList();
            summary.RecommendedForLicence = recommended.Count;

            // Each department row's own candidate count, from every recommended candidate. The executive league
            // table used to look its departments up in OpportunityByDepartment below - the departments with the
            // MOST candidates - while its rows are the ones with the LOWEST habit rate, so most rows found nothing.
            var candidateListIncomplete = analysis.OpportunitiesCapped != false;
            AssignRecommendedCandidates(summary.AdoptionByDepartment, recommended, "(no department)", _options.MinSeatsPerSegment, candidateListIncomplete);
            AssignRecommendedCandidates(summary.HabitByDepartment, recommended, "(no department)", _options.MinSeatsPerSegment, candidateListIncomplete);

            // Like every other department breakdown, a department needs MinSeatsPerSegment people behind its
            // figure: one or two candidates would say which of a small team's few unlicensed people work hardest.
            summary.OpportunityByDepartment = recommended
                .GroupBy(o => string.IsNullOrWhiteSpace(o.Department) ? "(no department)" : o.Department.Trim())
                .Where(g => g.Count() >= _options.MinSeatsPerSegment)
                .Select(g => new AdoptionCategory { Label = g.Key, Value = g.Count() })
                .OrderByDescending(c => c.Value)
                .Take(_options.TopSegments)
                .ToList();

            // The licence estimate: what Microsoft 365 Copilot could give back to the people recommended
            // for a seat - the figure a licence purchase is justified with, and the only place the Copilot
            // minutes are applied. Partial coverage still supports a labelled model of available activity,
            // without filling gaps. With no activity to model, "0 hours" would misstate a missing import. The
            // candidate cap is kept either way: it is a fact about the list, not about the figure, and this
            // estimate is where the portal reads it - without it a tenant with no usage reports, and every
            // filtered view of it, said nothing about the cap, and a view whose candidates all ranked below
            // the tenant-wide cut-off read as "nobody in this tenant qualifies".
            var volumesObserved = summary.DataSources?.M365UsageReportsAvailable ?? false;
            var cap = analysis.OpportunitiesCapped;
            LicenceValueEstimate LicenceEstimate(List<LicenceOpportunityRow> cohort,
                LicenceEstimateCohort kind = LicenceEstimateCohort.Recommended)
            {
                if (!cap.HasValue) return null;
                return CopilotAdoptionScoring.EstimateLicenceValue(cohort, _options, cap.Value, kind,
                    workloadCoverageComplete: volumesObserved);
            }
            summary.LicenceOpportunityEstimate = LicenceEstimate(recommended);

            // Beside it, the candidates already using Copilot Chat without a licence: the same definition
            // as the list's "Already using Copilot" filter, so a reader can bring up exactly these people.
            summary.LicenceChatUsersEstimate = LicenceEstimate(recommended.Where(o => o.UnlicensedCopilotInteractions > 0).ToList());

            // And every candidate, recommended or not - the portal's "all users" option. Recommended stays
            // the default, but when nobody uses Microsoft 365 heavily enough to be recommended it is empty,
            // and this is then the only figure a purchase can be sized with.
            summary.LicenceAllCandidatesEstimate = LicenceEstimate(opportunities, LicenceEstimateCohort.AllCandidates);

            // The same people, through the Cowork model instead: what Cowork could add for everyone without
            // a seat once licensed. Offered on the Cowork tab beside the seat holders; never summed with the
            // licence figure above, which is the time the licence itself would give back.
            summary.CoworkWithoutLicenceEstimate = !cap.HasValue ? null : volumesObserved
                ? CopilotAdoptionScoring.EstimateCoworkValueWithoutLicence(opportunities, _options)
                : new CoworkValueEstimate();

            // Last, because it reads the licensed, unlicensed, opportunity and Cowork populations
            // together - the point of the domain view is that those four answer one question per
            // organisation rather than four separate ones.
            summary.EmailDomains = BuildEmailDomains(analysis);
        }

        private void FinaliseSeatHolderTimeSaved(CopilotAdoptionAnalysis analysis)
        {
            var summary = analysis.Summary;
            var users = analysis.LicensedUsers ?? new List<LicensedUserAdoptionRow>();
            if (!analysis.SeatHolderTimeSavedAssessed)
            {
                summary.SeatHolderTimeSavedEstimate = new SeatHolderTimeSavedEstimate();
                return;
            }

            var rows = (analysis.SeatHolderTimeSavedRows ?? new List<SeatHolderTimeSavedUserRow>())
                .ToDictionary(r => r.UserId);
            var modelledUsers = users.Where(u => !IsUsageReportSourced(u)).ToList();
            var scale = Math.Max(1, _options.HabitBucketNormalisationDays) / (double)Math.Max(1, summary.WindowDays);

            double Outlook(LicensedUserAdoptionRow u) { return rows.TryGetValue(u.UserId, out var r) ? r.OutlookActions * scale : 0d; }
            double Office(LicensedUserAdoptionRow u) { return rows.TryGetValue(u.UserId, out var r) ? r.OfficeActions * scale : 0d; }
            double Meetings(LicensedUserAdoptionRow u) { return rows.TryGetValue(u.UserId, out var r) ? r.TeamsMeetingActions * scale : 0d; }
            double Other(LicensedUserAdoptionRow u) { return rows.TryGetValue(u.UserId, out var r) ? r.UncreditedActions * scale : 0d; }
            int[] Contributors(List<LicensedUserAdoptionRow> people) => new[]
            {
                people.Count(u => Outlook(u) > 0), people.Count(u => Office(u) > 0), people.Count(u => Meetings(u) > 0), people.Count(u => Other(u) > 0),
            };
            SeatHolderTimeSavedSegment Segment(string name, List<LicensedUserAdoptionRow> people)
            {
                var segment = CopilotAdoptionScoring.ModelSeatHolderTimeSavedSegment(
                    name, people.Count, people.Sum(Outlook), people.Sum(Office), people.Sum(Meetings), people.Sum(Other), _options);
                segment.Contributors = Contributors(people);
                return segment;
            }

            summary.SeatHolderTimeSavedEstimate = CopilotAdoptionScoring.ModelSeatHolderTimeSaved(
                modelledUsers.Count,
                users.Count(IsUsageReportSourced),
                modelledUsers.Sum(Outlook),
                modelledUsers.Sum(Office),
                modelledUsers.Sum(Meetings),
                modelledUsers.Sum(Other),
                _options);
            summary.SeatHolderTimeSavedEstimate.Contributors = Contributors(modelledUsers);

            summary.SeatHolderTimeSavedEstimate.ByBand = modelledUsers
                .GroupBy(u => u.BandName ?? u.Band.ToString())
                .Select(g => Segment(g.Key, g.ToList()))
                .OrderByDescending(s => s.HoursPerMonthHigh)
                .ThenBy(s => s.Segment, StringComparer.OrdinalIgnoreCase)
                .ToList();

            summary.SeatHolderTimeSavedEstimate.ByDepartment = modelledUsers
                .GroupBy(u => string.IsNullOrWhiteSpace(u.Department) ? "(no department)" : u.Department.Trim())
                .Where(g => g.Count() >= _options.MinSeatsPerSegment)
                .Select(g => Segment(g.Key, g.ToList()))
                .OrderByDescending(s => s.HoursPerMonthHigh)
                .ThenBy(s => s.Segment, StringComparer.OrdinalIgnoreCase)
                .Take(_options.TopSegments)
                .ToList();
        }

        /// <summary>
        /// Adoption per email domain - i.e. per organisation sharing this tenant.
        /// </summary>
        /// <remarks>
        /// <para>Four populations, one row each. A domain with idle seats <i>and</i> unlicensed Chat use
        /// is a seat-allocation problem inside one company; a domain with strong adoption and a queue of
        /// licence candidates is a business case. Neither is visible when the same people are split
        /// across departments that span every company in the tenant.</para>
        /// <para>Unlike the department breakdown this keeps a row for a domain that has <b>no seats at
        /// all</b> but does have unlicensed users or licence candidates, because that is the single most
        /// actionable thing this view can find: an acquired business that was never given Copilot and is
        /// using Chat anyway. The same <see cref="CopilotAdoptionOptions.MinSeatsPerSegment"/> floor is
        /// applied to the combined population so one person in a domain is still not a data point. A reader
        /// without See PII is given each population floored on its own as well
        /// (<see cref="CopilotAdoptionSmallGroups.EmailDomainsWithoutSmallPopulations"/>).</para>
        /// </remarks>
        private List<AdoptionDomainRow> BuildEmailDomains(CopilotAdoptionAnalysis analysis)
        {
            var licensed = (analysis.LicensedUsers ?? new List<LicensedUserAdoptionRow>())
                .GroupBy(u => CopilotAdoptionEmailDomain.Label(u.EmailDomain), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var unlicensed = (analysis.UnlicensedUsers ?? new List<UnlicensedUsageQueryRow>())
                .GroupBy(u => CopilotAdoptionEmailDomain.Label(u.EmailDomain), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var candidates = (analysis.Opportunities ?? new List<LicenceOpportunityRow>())
                .Where(o => o.Recommended)
                .GroupBy(o => CopilotAdoptionEmailDomain.Label(o.EmailDomain), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var cowork = (analysis.CoworkReadiness ?? new List<CoworkReadinessRow>())
                .Where(r => r.Tier == CopilotAdoptionScoring.CoworkTiers.PrimeCandidate)
                .GroupBy(r => CopilotAdoptionEmailDomain.Label(r.EmailDomain), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var rows = new List<AdoptionDomainRow>();

            foreach (var domain in licensed.Keys
                .Concat(unlicensed.Keys)
                .Concat(candidates.Keys)
                .Concat(cowork.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                List<LicensedUserAdoptionRow> seats;
                licensed.TryGetValue(domain, out seats);
                seats = seats ?? new List<LicensedUserAdoptionRow>();

                List<UnlicensedUsageQueryRow> chat;
                unlicensed.TryGetValue(domain, out chat);
                chat = chat ?? new List<UnlicensedUsageQueryRow>();

                int recommended;
                candidates.TryGetValue(domain, out recommended);

                int primeCandidates;
                cowork.TryGetValue(domain, out primeCandidates);

                if (seats.Count + chat.Count < _options.MinSeatsPerSegment) continue;

                var row = CopilotAdoptionScoring.Summarise(domain, seats);

                rows.Add(new AdoptionDomainRow
                {
                    Segment = row.Segment,
                    LicensedUsers = row.LicensedUsers,
                    ActiveUsers = row.ActiveUsers,
                    HabitualUsers = row.HabitualUsers,
                    NeverUsedUsers = row.NeverUsedUsers,
                    AdoptionRatePct = row.AdoptionRatePct,
                    AverageAdoptionScore = row.AverageAdoptionScore,

                    ReclaimableSeats = seats.Count(u =>
                        CountsAsReclaimableSeat(u, analysis.Summary.UsageReportWindowMismatch)),

                    // Per seat held, not per active seat, so this is comparable with the unlicensed
                    // column on the same row. Report-sourced rows carry Microsoft prompt counts rather
                    // than audit interactions, so they stay in the denominator but never the numerator.
                    InteractionsPerLicensedUser = PerUserPerMonth(
                        seats.Where(u => !IsUsageReportSourced(u)).Sum(u => (double)u.Interactions),
                        seats.Count),
                    LicensedAuditActivePeople = seats.Count(u => !IsUsageReportSourced(u) && CopilotAdoptionScoring.IsActive(u)),

                    UnlicensedActiveUsers = chat.Count,
                    RecommendedForLicence = recommended,
                    CoworkPrimeCandidates = analysis.Summary.DataSources.M365UsageReportsAvailable ? (int?)primeCandidates : null,

                    // Guests are attributed to their home organisation, so an all-guest domain is a
                    // partner rather than part of this business. Judged on the seat holders when there
                    // are any, because they are the population every other column describes.
                    External = seats.Count > 0
                        ? seats.All(u => CopilotAdoptionEmailDomain.IsExternalGuest(u.UserPrincipalName))
                        : chat.Count > 0 && chat.All(u => CopilotAdoptionEmailDomain.IsExternalGuest(u.UserPrincipalName)),
                });
            }

            // Worst adoption first - the reading order of an enablement plan - but a domain with no
            // seats at all has no adoption rate to rank on, so those sort by how much unlicensed use
            // they represent instead. Ties break on size, so a large mediocre org outranks a tiny
            // terrible one.
            return rows
                .OrderBy(r => r.LicensedUsers.GetValueOrDefault() == 0 ? 1 : 0)
                .ThenBy(r => r.LicensedUsers.GetValueOrDefault() == 0 ? 0 : r.AdoptionRatePct.GetValueOrDefault())
                .ThenByDescending(r => r.LicensedUsers.GetValueOrDefault())
                .ThenByDescending(r => r.UnlicensedActiveUsers.GetValueOrDefault())
                .ThenBy(r => r.Segment, StringComparer.OrdinalIgnoreCase)
                .Take(_options.TopSegments)
                .ToList();
        }


        private static void PopulateAssignedIdleBySku(CopilotAdoptionSummary summary, IReadOnlyCollection<LicensedUserAdoptionRow> users)
        {
            foreach (var licence in summary.SeatLicenceTypes.Where(l => l.IsCopilotSeat))
            {
                licence.AssignedIdleUsers = users.Count(user =>
                    UserHasLicence(user, licence)
                    && CountsAsReclaimableSeat(user, summary.UsageReportWindowMismatch));
            }
        }

        /// <summary>
        /// Whether this seat counts towards a reclaim total.
        /// </summary>
        /// <remarks>
        /// The single definition of "reclaimable", used by the headline, by the per-SKU idle counts and
        /// by the per-domain breakdown - because a licence conversation goes badly when the table under
        /// the headline adds up to a different number from the headline.
        /// <para>Certain and Probable only; Review and Excluded are parked. The window-mismatch
        /// hold-back applies to PROBABLE alone: probable is an inference from an absence of recorded
        /// use, and an absence measured over Microsoft's report period rather than the selected one is
        /// not evidence about the selected one. Certain is not an inference at all - the account is
        /// disabled - so a report-period technicality must never remove a disabled seat.</para>
        /// </remarks>
        private static bool CountsAsReclaimableSeat(LicensedUserAdoptionRow user, bool usageReportWindowMismatch)
        {
            var certain = IsReclaimTier(user, CopilotAdoptionScoring.ReclaimEligibilityTiers.Certain);
            var probable = IsReclaimTier(user, CopilotAdoptionScoring.ReclaimEligibilityTiers.Probable);

            if (!certain && !probable) return false;

            return !(usageReportWindowMismatch && probable && IsUsageReportSourced(user));
        }

        internal static bool UserHasLicence(LicensedUserAdoptionRow user, LicenceTypeClassification licence)
        {
            return user.SeatLicenceTypeIds != null && user.SeatLicenceTypeIds.Contains(licence.Id);
        }

        private static void SummarisePurchasedSeatCapacity(CopilotAdoptionSummary summary)
        {
            var copilotSkus = summary.SeatLicenceTypes.Where(l => l.IsCopilotSeat).ToList();
            var hasCopilotSkus = copilotSkus.Count > 0;
            var allPurchasedKnown = hasCopilotSkus && copilotSkus.All(l => l.PurchasedUnits.HasValue);
            var allUnassignedKnown = allPurchasedKnown && copilotSkus.All(l => l.UnassignedUnits.HasValue);

            summary.SubscribedSkusAvailable = allPurchasedKnown;
            summary.PurchasedCopilotSeats = allPurchasedKnown
                ? copilotSkus.Sum(l => l.PurchasedUnits.GetValueOrDefault())
                : (int?)null;
            summary.UnassignedCopilotSeats = allUnassignedKnown
                ? copilotSkus.Sum(l => l.UnassignedUnits.GetValueOrDefault())
                : (int?)null;

            if (hasCopilotSkus && !allPurchasedKnown && !summary.WarningDetails.Any(w => w.Key == CopilotAdoptionWarningKeys.PurchasedSeatsUnknown))
            {
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.PurchasedSeatsUnknown);
            }

            foreach (var licence in copilotSkus.Where(l => l.PurchasedUnits.HasValue && !l.UnassignedUnits.HasValue))
            {
                var values = new Dictionary<string, object>
                {
                    { "skuName", licence.SkuPartNumber ?? licence.Name },
                    { "purchased", licence.PurchasedUnits.Value },
                    { "assigned", licence.AssignedUsers },
                };
                if (!summary.WarningDetails.Any(w => w.Key == CopilotAdoptionWarningKeys.SkuSeatMismatch
                    && w.Values.TryGetValue("skuName", out var skuName)
                    && string.Equals(Convert.ToString(skuName), Convert.ToString(values["skuName"]), StringComparison.Ordinal)))
                {
                    CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.SkuSeatMismatch, values);
                }
            }
        }

        private static int ReclaimTierRank(string tier)
        {
            if (string.Equals(tier, CopilotAdoptionScoring.ReclaimEligibilityTiers.Certain, StringComparison.OrdinalIgnoreCase)) return 0;
            if (string.Equals(tier, CopilotAdoptionScoring.ReclaimEligibilityTiers.Probable, StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(tier, CopilotAdoptionScoring.ReclaimEligibilityTiers.Review, StringComparison.OrdinalIgnoreCase)) return 2;
            if (string.Equals(tier, CopilotAdoptionScoring.ReclaimEligibilityTiers.Excluded, StringComparison.OrdinalIgnoreCase)) return 3;
            return 4;
        }

        /// <summary>
        /// Whether this row's engagement was scored from Microsoft's usage report rather than from the
        /// Copilot audit import.
        /// </summary>
        /// <remarks>
        /// Worth knowing when reading the reclaim arithmetic: <c>CopilotAdoptionScoring.Score</c> only
        /// selects the report when the report has a non-zero signal, and a non-zero signal makes the
        /// user active in the window. A report-sourced row therefore can never be banded never-used or
        /// dormant, which means it can never be <c>probable</c> either. The window-mismatch hold-back is
        /// consequently defence-in-depth rather than a live filter today. It is kept because the
        /// alternative - deleting it - would silently remove the guard if the source-selection rule ever
        /// changes, and because a hold-back that is wired up and provably zero is easier to reason about
        /// than one that has to be remembered. See the deferred item in the pull request: the residual
        /// exposure is a user with NO audit signal at all while Microsoft's period is shorter than the
        /// selected window, who is currently banded never-used from audit data that does not cover them.
        /// </remarks>
        private static bool IsUsageReportSourced(LicensedUserAdoptionRow row)
        {
            return row != null
                && string.Equals(row.SignalSource, CopilotAdoptionScoring.SignalSourceUsageReport, StringComparison.Ordinal);
        }

        /// <summary>Whether a row carries the given reclaim confidence tier.</summary>
        private static bool IsReclaimTier(LicensedUserAdoptionRow row, string tier)
        {
            return row != null && string.Equals(row.ReclaimEligibility, tier, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The two bands that make up the idle-seat population the reclaim arithmetic reconciles
        /// against. Kept as one definition so the hold-back counts and the headline cannot drift apart.
        /// </summary>
        private static bool IsIdleBand(AdoptionBand band)
        {
            return band == AdoptionBand.NeverUsed || band == AdoptionBand.Dormant;
        }

        /// <summary>
        /// The adoption funnel: every stage is a subset of the one before it, so the biggest drop-off
        /// is visible at a glance and points straight at the intervention that is needed.
        ///
        /// The first stage is the scored population rather than the seat count. They are the same
        /// unless the detail query hit its row cap, and if it did, opening the funnel with the seat
        /// count would draw a huge drop between stage one and stage two that is entirely an artefact
        /// of how many users were read - the most misleading thing this chart could possibly say.
        /// </summary>
        private static List<AdoptionCategory> BuildFunnel(
            CopilotAdoptionSummary summary,
            IReadOnlyCollection<LicensedUserAdoptionRow> users)
        {
            var everUsed = users.Count(u => u.Band != AdoptionBand.NeverUsed);
            var champions = users.Count(u => u.Band == AdoptionBand.Champion);

            return new List<AdoptionCategory>
            {
                new AdoptionCategory { Label = "Licensed", Value = summary.ScoredUsers },
                new AdoptionCategory { Label = "Ever used Copilot", Value = everUsed },
                new AdoptionCategory { Label = "Active this period", Value = summary.ActiveUsers },
                new AdoptionCategory { Label = "Habitual users", Value = summary.HabitualUsers ?? 0 },
                new AdoptionCategory { Label = "Champions", Value = champions },
            };
        }

        /// <summary>Band distribution, always including empty bands - an empty "Champions" bar is itself the finding.</summary>
        private static List<AdoptionCategory> BuildBandBreakdown(IReadOnlyCollection<LicensedUserAdoptionRow> users)
        {
            return CopilotAdoptionScoring.AllBands
                .Select(band => new AdoptionCategory
                {
                    Label = CopilotAdoptionScoring.BandDisplayName(band),
                    Value = users.Count(u => u.Band == band),
                    Key = band.ToString(),
                })
                .ToList();
        }

        /// <summary>
        /// The shape of engagement for the typical active user, next to the shape for the Champions.
        ///
        /// The comparison is what makes it useful: the gap between the two profiles says which of the
        /// three behaviours an enablement programme should actually target here. A tenant whose
        /// average user matches its Champions on frequency but not breadth has a completely different
        /// problem from one where the gap is depth, and the overall score is identical in both cases.
        ///
        /// Averaged over active users only - an idle seat contributes zero to all three components,
        /// which drags the whole profile towards the origin and says nothing about shape.
        /// </summary>
        private static List<AdoptionScoreProfile> BuildScoreProfiles(
            IReadOnlyCollection<LicensedUserAdoptionRow> users)
        {
            var profiles = new List<AdoptionScoreProfile>();

            var active = users.Where(CopilotAdoptionScoring.IsActive).ToList();
            if (active.Count == 0) return profiles;

            profiles.Add(Profile("Typical active user", active));

            var champions = active.Where(u => u.Band == AdoptionBand.Champion).ToList();
            if (champions.Count > 0)
            {
                profiles.Add(Profile("Your Champions", champions));
            }

            return profiles;
        }

        private static AdoptionScoreProfile Profile(string label, IReadOnlyCollection<LicensedUserAdoptionRow> users)
        {
            return new AdoptionScoreProfile
            {
                Label = label,
                Users = users.Count,
                FrequencyScore = Math.Round(users.Average(u => u.FrequencyScore), 1, MidpointRounding.AwayFromZero),
                DepthScore = Math.Round(users.Average(u => u.DepthScore), 1, MidpointRounding.AwayFromZero),
                BreadthScore = Math.Round(users.Average(u => u.BreadthScore), 1, MidpointRounding.AwayFromZero),
            };
        }

        /// <summary>
        /// Rolls the scored agents up into the estate headline figures.
        ///
        /// "Active" means used inside the reporting period; the inventory itself covers the longer
        /// history window, because an agent nobody has touched for six months is exactly what an
        /// inventory review is looking for and would be invisible in a 28-day count.
        /// </summary>
        private void FinaliseAgents(CopilotAdoptionAnalysis analysis)
        {
            var summary = analysis.Summary;
            var agents = analysis.Agents ?? new List<AgentUsageRow>();
            var estate = summary.Agents;

            estate.KnownAgents = agents.Count;
            // Origin is decided per agent when the inventory is read (CopilotAgentClassifier.ResolveStoredOrigin).
            // An agent of unknown origin is counted on its own rather than as customer-built or as Microsoft's.
            estate.CustomAgents = agents.Count(a => a.IsCustomerBuilt);
            estate.UnknownOriginAgents = agents.Count(a =>
                a.Origin != CopilotAgentOriginKeys.CustomerBuilt && a.Origin != CopilotAgentOriginKeys.Microsoft);

            var period = analysis.AgentPeriodUsage;
            estate.ActiveAgents = period?.ActiveAgents;
            estate.AgentInteractions = period?.Interactions;
            estate.AgentUsers = period?.AgentUsers;
            estate.LicensedAgentUsers = period?.LicensedAgentUsers;
            estate.InteractionsPerAgentUser = period == null || period.AgentUsers == 0
                ? (double?)null
                : Math.Round(period.Interactions / (double)period.AgentUsers, 1, MidpointRounding.AwayFromZero);
            if (period == null && _options.UsesExplicitDates
                && !(summary.DataSources?.AuditAvailable ?? false) && agents.Count > 0)
            {
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.AgentPeriodFiguresUnavailable);
            }

            estate.MostPopularAgent = MostPopularAgent(agents)?.Name;
            estate.MostVersatileAgent = MostVersatileAgent(agents)?.Name;

            estate.HealthBreakdown = CopilotAdoptionScoring.AllAgentHealthStates
                .Select(health => new AdoptionCategory
                {
                    Label = CopilotAdoptionScoring.AgentHealthDisplayName(health),
                    Value = agents.Count(a => a.Health == health),
                    Key = health.ToString(),
                })
                .ToList();

            estate.UsageByAgent = agents
                .Where(a => a.Interactions > 0)
                .OrderByDescending(a => a.Interactions)
                .Take(_options.TopSegments)
                .Select(a => new AdoptionCategory { Label = a.Name, Value = a.Interactions ?? 0 })
                .ToList();

            estate.Agents = agents;

            // Reach is a property of the tenant-wide inventory, written onto its rows once, by the tenant
            // analysis. A filtered view shares those rows and has no pairs of its own here, so it leaves them
            // alone and carries the tenant count across with the rest of the inventory (CarryUnscopedSections).
            if (analysis.AgentInventoryReachRows != null)
            {
                AssignAgentReach(
                    agents,
                    analysis.AgentInventoryReachRows,
                    analysis.AgentReachDepartments,
                    _options.MinSeatsPerSegment);
                summary.AgentsInThreeOrMoreDepartments = AgentsAcrossDepartments(agents);
                summary.AgentsInThreeOrMoreDepartmentsUnknownOrigin = UnknownOriginAgentsAcrossDepartments(agents);
            }

            // On the summary itself rather than on the estate: the estate is tenant-level and a filtered
            // view carries it whole, but these are people, and a filtered view lists its own.
            summary.TopAgentUsers = (analysis.AgentUsers ?? new List<AgentUserRow>())
                .OrderByDescending(u => u.Interactions)
                .ThenBy(u => u.UserId)
                .Take(Math.Max(0, _options.TopAgentUsers))
                .ToList();
            summary.TopAgentUsersCapped = analysis.AgentUsersCapped;
        }

        internal static AgentUsageRow MostPopularAgent(IEnumerable<AgentUsageRow> agents) => agents
            .OrderByDescending(a => a.Users)
            .ThenByDescending(a => a.Interactions)
            .FirstOrDefault();

        /// <summary>
        /// Versatility is breadth of surface, not volume - an agent used everywhere by a few people is doing a broader job
        /// than one used constantly in a single host.
        /// </summary>
        internal static AgentUsageRow MostVersatileAgent(IEnumerable<AgentUsageRow> agents) => agents
            .OrderByDescending(a => a.AppsUsed)
            .ThenByDescending(a => a.Users)
            .FirstOrDefault();

        internal static int AgentsAcrossDepartments(IEnumerable<AgentUsageRow> agents) => agents.Count(a =>
            CopilotAgentFigureScope.Includes(a.Origin) && (a.Departments ?? 0) >= AgentReachDepartmentThreshold);

        internal static int UnknownOriginAgentsAcrossDepartments(IEnumerable<AgentUsageRow> agents) => agents.Count(a =>
            IsUnknownOrigin(a.Origin) && (a.Departments ?? 0) >= AgentReachDepartmentThreshold);

        /// <summary>
        /// Writes each inventory agent's reach across departments onto its row (#647): how many departments
        /// it had a user in during the period, which department most of its users came from, and what share
        /// of its users that is.
        /// </summary>
        /// <remarks>
        /// <para>The home department is the one with the most of the agent's users; a tie goes to the one with
        /// more interactions, then alphabetically, so the same data always names the same department. Its name
        /// is withheld when it contributed fewer than <paramref name="minSeatsPerSegment"/> users - the same
        /// privacy floor as every department breakdown here, so a home department of one or two people never
        /// points at them. The share is still published: it names nobody.</para>
        /// <para>People with no department are counted in the agent's users but are not a department, so
        /// they can neither be its home nor add to its department count.</para>
        /// <para>An inventory agent with no use in the period reaches no department. Internal and static so it
        /// can be tested from hand-built rows.</para>
        /// </remarks>
        internal static void AssignAgentReach(
            IEnumerable<AgentUsageRow> agents,
            IEnumerable<AgentReachRow> rows,
            IReadOnlyDictionary<int, string> departmentNames,
            int minSeatsPerSegment)
        {
            var byAgent = (rows ?? Enumerable.Empty<AgentReachRow>())
                .GroupBy(r => r.AgentId)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var agent in agents ?? Enumerable.Empty<AgentUsageRow>())
            {
                if (!byAgent.TryGetValue(agent.AgentId, out var pairs))
                {
                    agent.WindowUsers = 0;
                    agent.Departments = 0;
                    agent.HomeDepartment = null;
                    agent.HomeDepartmentSharePct = null;
                    continue;
                }

                var users = pairs.Select(p => p.UserId).Distinct().Count();
                var departments = pairs
                    .Select(p => new { Pair = p, Department = NamedDepartment(p.DepartmentId, departmentNames) })
                    .Where(x => x.Department != null)
                    .GroupBy(x => x.Department, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new
                    {
                        Department = g.Key,
                        Users = g.Select(x => x.Pair.UserId).Distinct().Count(),
                        Interactions = g.Sum(x => x.Pair.Interactions),
                    })
                    .OrderByDescending(d => d.Users)
                    .ThenByDescending(d => d.Interactions)
                    .ThenBy(d => d.Department, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var home = departments.FirstOrDefault();
                agent.WindowUsers = users;
                agent.Departments = departments.Count;
                agent.HomeDepartmentSharePct = home == null
                    ? (double?)null
                    : CopilotAdoptionScoring.Percentage(home.Users, users);
                agent.HomeDepartment = home != null && home.Users >= minSeatsPerSegment ? home.Department : null;
            }
        }

        /// <summary>A department id's name as every department breakdown here keys it, or null for "no department".</summary>
        private static string NamedDepartment(int? departmentId, IReadOnlyDictionary<int, string> names)
        {
            if (!departmentId.HasValue || names == null) return null;
            return names.TryGetValue(departmentId.Value, out var name) && !string.IsNullOrWhiteSpace(name)
                ? name.Trim()
                : null;
        }

        /// <summary>The department bucket every department breakdown in this service groups a person into.</summary>
        private static string DepartmentKey(string department)
        {
            return string.IsNullOrWhiteSpace(department) ? "(no department)" : department.Trim();
        }

        /// <summary>
        /// An origin the audit log does not settle - counted the way <see cref="AgentEstateSummary.UnknownOriginAgents"/>
        /// counts it, so the "not counted" figures here and the estate's unknown count agree.
        /// </summary>
        private static bool IsUnknownOrigin(string origin)
        {
            return origin != CopilotAgentOriginKeys.CustomerBuilt && origin != CopilotAgentOriginKeys.Microsoft;
        }

        /// <summary>One department's agent breadth, depth and builder counts (#646, #647).</summary>
        private sealed class DepartmentAgentFigures
        {
            public int ActiveUsers { get; set; }

            public int AgentUsers { get; set; }

            public HashSet<int> Agents { get; } = new HashSet<int>();

            public long Interactions { get; set; }

            public int Builders { get; set; }
        }

        /// <summary>
        /// Agent breadth and depth for the population this analysis holds, by department and in total (#646),
        /// with the builder counts beside them (#647).
        /// </summary>
        private sealed class AgentAdoptionFigures
        {
            /// <summary>False when the (agent, person) pairs are unknown, so breadth and depth are too.</summary>
            public bool Measured { get; set; }

            public int ActiveUsers { get; set; }

            public int AgentUsers { get; set; }

            public HashSet<int> Agents { get; } = new HashSet<int>();

            public long Interactions { get; set; }

            /// <summary>Agents of unknown origin the population used: not counted, so the figures are a floor.</summary>
            public HashSet<int> UnknownOriginAgents { get; } = new HashSet<int>();

            /// <summary>False when no Copilot Studio authoring event was ever imported, or the query failed.</summary>
            public bool BuildersMeasured { get; set; }

            public int Builders { get; set; }

            /// <summary>Departments large enough to report on - see <see cref="BuildCombinedSegments"/>.</summary>
            public HashSet<string> ReportableDepartments { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, DepartmentAgentFigures> ByDepartment { get; } =
                new Dictionary<string, DepartmentAgentFigures>(StringComparer.OrdinalIgnoreCase);

            public DepartmentAgentFigures For(string department)
            {
                if (!ByDepartment.TryGetValue(department, out var figures))
                {
                    figures = new DepartmentAgentFigures();
                    ByDepartment[department] = figures;
                }

                return figures;
            }
        }

        /// <summary>
        /// Counts agent breadth and depth over the active Copilot users the audit log can see, and the
        /// Copilot Studio builders, by department (#646, #647).
        /// </summary>
        /// <remarks>
        /// <para><b>The population.</b> Every active seat holder scored from the audit import, and every
        /// unlicensed user. A seat holder scored from Microsoft's usage report is left out of both sides:
        /// that report carries no agent identity, so counting them would read as "active, and never used an
        /// agent". Numerator and denominator therefore always describe the same people, and the same people
        /// as the rest of the department table.</para>
        /// <para><b>Filtered views.</b> The pairs are tenant-wide, but only pairs whose person is in this
        /// analysis's own licensed or unlicensed rows are counted, so a filtered view narrows every figure
        /// here to its own people without a second list.</para>
        /// <para><b>Which agents.</b> Those <see cref="CopilotAgentFigureScope"/> includes - the one place that
        /// decides - from each agent's stored origin (<see cref="CopilotAdoptionAnalysis.AgentOrigins"/>), not from
        /// the inventory, so an agent past the inventory's row cap or quiet since a past period is still placed.
        /// Without the origins nothing can be counted honestly, so breadth and depth are then not measured.</para>
        /// <para>Cost: one pass over the pairs and one over the people, with hash lookups - linear in both, a
        /// few tens of milliseconds at 200,000 users.</para>
        /// </remarks>
        private AgentAdoptionFigures BuildAgentAdoptionFigures(CopilotAdoptionAnalysis analysis)
        {
            var figures = new AgentAdoptionFigures();

            var departmentOf = new Dictionary<int, string>();
            foreach (var user in analysis.LicensedUsers ?? new List<LicensedUserAdoptionRow>())
            {
                if (IsUsageReportSourced(user) || !CopilotAdoptionScoring.IsActive(user)) continue;
                departmentOf[user.UserId] = DepartmentKey(user.Department);
            }

            foreach (var user in analysis.UnlicensedUsers ?? new List<UnlicensedUsageQueryRow>())
            {
                if (!departmentOf.ContainsKey(user.UserId)) departmentOf[user.UserId] = DepartmentKey(user.Department);
            }

            foreach (var department in departmentOf.Values)
            {
                figures.For(department).ActiveUsers++;
            }

            figures.ActiveUsers = departmentOf.Count;

            if (analysis.AgentReachRows != null && analysis.AgentOrigins != null)
            {
                figures.Measured = true;
                var agentUsers = new HashSet<int>();

                foreach (var pair in analysis.AgentReachRows)
                {
                    if (!departmentOf.TryGetValue(pair.UserId, out var department)) continue;

                    // An agent with no stored row has no evidence of who made it: unknown, like the classifier's own.
                    var origin = analysis.AgentOrigins.TryGetValue(pair.AgentId, out var stored)
                        ? stored
                        : CopilotAgentOriginKeys.Unknown;

                    if (!CopilotAgentFigureScope.Includes(origin))
                    {
                        if (IsUnknownOrigin(origin)) figures.UnknownOriginAgents.Add(pair.AgentId);
                        continue;
                    }

                    var byDepartment = figures.For(department);
                    if (agentUsers.Add(pair.UserId)) byDepartment.AgentUsers++;
                    byDepartment.Agents.Add(pair.AgentId);
                    byDepartment.Interactions += pair.Interactions;
                    figures.Agents.Add(pair.AgentId);
                    figures.Interactions += pair.Interactions;
                }

                figures.AgentUsers = agentUsers.Count;
            }

            if (analysis.AgentBuildersAssessed)
            {
                figures.BuildersMeasured = true;

                foreach (var builder in (analysis.AgentBuilders ?? new List<AgentBuilderRow>())
                             .GroupBy(b => b.UserId)
                             .Select(g => g.First()))
                {
                    figures.Builders++;
                    figures.For(DepartmentKey(builder.Department)).Builders++;
                }
            }

            return figures;
        }

        /// <summary>
        /// Publishes the tenant-level breadth, depth and builder figures (#646, #647). Anything that could not
        /// be measured stays null, so Snapshot facts writes it blank rather than as a zero.
        /// </summary>
        private void ApplyAgentAdoptionFigures(CopilotAdoptionSummary summary, AgentAdoptionFigures figures)
        {
            summary.AgentFiguresScope = CopilotAgentFigureScope.Current;
            summary.AgentBuilders = figures.BuildersMeasured ? figures.Builders : (int?)null;

            if (!figures.Measured)
            {
                summary.AgentActiveUsers = null;
                summary.AgentBreadthAgentUsers = null;
                summary.AgentBreadthUserPct = null;
                summary.AgentBreadthDepartments = null;
                summary.AgentBreadthDepartmentsWithAgentUsers = null;
                summary.AgentBreadthDepartmentPct = null;
                summary.AgentBreadthReportableDepartments = null;
                summary.AgentBreadthReportableDepartmentsWithAgentUsers = null;
                summary.AgentDepthDistinctAgents = null;
                summary.AgentDepthAgentsPer100ActiveUsers = null;
                summary.AgentDepthInteractions = null;
                summary.AgentDepthInteractionsPerActiveAgent = null;
                summary.AgentUnknownOriginAgents = null;
                return;
            }

            // "(no department)" is a bucket of people, not a department, so it never counts here.
            var departments = figures.ReportableDepartments
                .Where(d => !string.Equals(d, DepartmentKey(null), StringComparison.OrdinalIgnoreCase))
                .ToList();
            var withAgentUsers = departments.Count(d => figures.ByDepartment.TryGetValue(d, out var f) && f.AgentUsers > 0);

            summary.AgentActiveUsers = figures.ActiveUsers;
            summary.AgentBreadthAgentUsers = figures.AgentUsers;
            summary.AgentBreadthUserPct = PercentageOrNull(figures.AgentUsers, figures.ActiveUsers);
            summary.AgentBreadthDepartments = departments.Count;
            summary.AgentBreadthDepartmentsWithAgentUsers = withAgentUsers;
            summary.AgentBreadthDepartmentPct = PercentageOrNull(withAgentUsers, departments.Count);

            // Without the departments whose active people are too few to say anything about, for a reader without See PII.
            var reportable = departments
                .Where(d => !figures.ByDepartment.TryGetValue(d, out var f)
                    || !CopilotInvestment.SmallPopulations.IsSmall(f.ActiveUsers, CopilotInvestment.SmallPopulations.MinPeopleWithoutSeePii))
                .ToList();
            summary.AgentBreadthReportableDepartments = reportable.Count;
            summary.AgentBreadthReportableDepartmentsWithAgentUsers =
                reportable.Count(d => figures.ByDepartment.TryGetValue(d, out var f) && f.AgentUsers > 0);
            summary.AgentDepthDistinctAgents = figures.Agents.Count;
            summary.AgentDepthAgentsPer100ActiveUsers = PerHundredOrNull(figures.Agents.Count, figures.ActiveUsers);
            summary.AgentDepthInteractions = figures.Interactions;
            summary.AgentDepthInteractionsPerActiveAgent = PerAgentOrNull(figures.Interactions, figures.Agents.Count);
            summary.AgentUnknownOriginAgents = figures.UnknownOriginAgents.Count;
        }

        private static double? PercentageOrNull(int part, int total)
        {
            return total <= 0 ? (double?)null : CopilotAdoptionScoring.Percentage(part, total);
        }

        private static double? PerHundredOrNull(int count, int users)
        {
            return users <= 0 ? (double?)null : Math.Round(count * 100d / users, 1, MidpointRounding.AwayFromZero);
        }

        private static double? PerAgentOrNull(long interactions, int agents)
        {
            return agents <= 0 ? (double?)null : Math.Round(interactions / (double)agents, 1, MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// Scores the raw Cowork signals and rolls them up into the executive view.
        ///
        /// <para>This is where the two data sources are joined: the coordination load comes from this
        /// feature's own query, while the Copilot engagement score is taken from the already-scored
        /// licensed-user list. Joining here rather than in SQL is what guarantees the Cowork tab and the
        /// Licensed users tab can never disagree about whether somebody is fluent - there is exactly one
        /// engagement calculation and both tabs read its output.</para>
        ///
        /// <para>Pure - no database - so the whole tab can be unit-tested from hand-written rows.</para>
        /// </summary>
        private void FinaliseCowork(CopilotAdoptionAnalysis analysis)
        {
            var summary = analysis.Summary;
            var signals = analysis.CoworkSignals ?? new List<CoworkReadinessSignalRow>();

            if (signals.Count == 0)
            {
                if (analysis.CoworkAssessedForWholePopulation)
                {
                    // A slice of an analysis whose Cowork assessment ran, with nobody in it to assess - a
                    // guest-only filter, or a department with no seat holders. That is a finding (zero),
                    // not a fault, so it is published as zeros rather than as "unavailable", which would
                    // send the reader off to check imports that are working.
                    PublishEmptyCowork(summary);
                    return;
                }

                // Left explicitly unavailable rather than published as a set of zeros. "0 prime candidates"
                // is a finding; "this analysis did not run" is a fault, and the tab has to tell them apart.
                summary.CoworkReadinessAvailable = false;

                // A slice of an assessment that stopped at its row cap: unknown, and said so - otherwise
                // the unavailable card would send the reader to check imports that are working. The cap
                // quoted is the one the tenant assessment ran with, which the seeded summary carries.
                if (analysis.CoworkAssessmentCapped)
                {
                    CopilotAdoptionWarnings.Add(
                        summary,
                        CopilotAdoptionWarningKeys.CoworkSliceNotAssessed,
                        new Dictionary<string, object>
                        {
                            { "maxUsers", summary.Options?.MaxCoworkUsersScored ?? _options.MaxCoworkUsersScored },
                        });
                }

                return;
            }

            // The engagement score and agent count are carried across from the licensed-user analysis
            // rather than recalculated, so the two tabs cannot disagree about the same person.
            var licensed = analysis.LicensedUsers ?? new List<LicensedUserAdoptionRow>();

            // Scorable only when somebody the Cowork assessment reached has a licensed-user row to take
            // fluency from - not merely when there are licensed-user rows: a slice of a capped analysis can
            // hold older seat holders only the licensed query reached and newer ones only Cowork reached,
            // with nobody in both. The row endpoints make the same test (CopilotAdoptionScopeFilter.FilterRows).
            if (!CopilotAdoptionScoring.CoworkCanBeScored(signals, licensed))
            {
                // Cowork signals exist but none of them has a licensed-user row. Uncapped, that cannot
                // occur naturally - CoworkReadinessSql semi-joins to seat holders, so signals imply
                // seat holders - which means the licensed-user step failed and SafeAsync degraded it to a
                // warning. Publishing anyway would score every one of these people at zero fluency and band
                // them "build fluency first": an unavailable input rendered as a measured verdict of "not
                // fluent enough", on the tab used to decide who gets access. Unavailable is the honest
                // answer, and it is the same call the empty-signals guard above makes.
                //
                // The warning names Cowork on purpose: the panel filters warnings on that word, so this is
                // what tells the tab's own diagnostic channel that the fault was upstream rather than the
                // missing usage-report import its unavailable card would otherwise blame.
                summary.CoworkReadinessAvailable = false;

                // Nothing to publish, so no rows either: a slice arrives here carrying the tenant's rows
                // for its people, scored against a fluency of 0, and they must not outlive this verdict.
                analysis.CoworkReadiness = new List<CoworkReadinessRow>();

                // Except in an analysis whose licensed-user query stopped at its cap: the two queries keep
                // different people past their caps - the licensed one by user id, Cowork by coordination
                // load - so a view made up of the newest user records can hold Cowork signals and no
                // licensed-user row for any of them, with both queries complete. Still unavailable, for the
                // same reason, but blamed on the cap rather than on a failure nobody can find.
                if (analysis.LicensedUsersCapped)
                {
                    CopilotAdoptionWarnings.Add(
                        summary,
                        CopilotAdoptionWarningKeys.CoworkSliceBeyondLicensedCap,
                        new Dictionary<string, object>
                        {
                            { "total", signals.Count },
                            { "maxLicensed", summary.Options?.MaxLicensedUsersScored ?? _options.MaxLicensedUsersScored },
                        });
                    return;
                }

                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.CoworkFluencyMissingAll);
                return;
            }

            var scoreByUser = new Dictionary<int, LicensedUserAdoptionRow>();
            foreach (var user in licensed)
            {
                scoreByUser[user.UserId] = user;
            }

            var rows = new List<CoworkReadinessRow>(signals.Count);
            var withoutFluency = 0;
            foreach (var signal in signals)
            {
                if (scoreByUser.TryGetValue(signal.UserId, out var scored))
                {
                    signal.AdoptionScore = scored.AdoptionScore;
                    signal.AgentsUsed = scored.AgentsUsed;
                    signal.CopilotActive = CopilotAdoptionScoring.IsActive(scored);
                }
                else
                {
                    // No licensed-user row to take fluency from, so this person is scored on a DEFAULT of
                    // zero rather than a measured one. Same defect as the licensed.Count == 0 guard above,
                    // only partial: "build fluency first" is then a verdict about a missing input.
                    //
                    // It is reachable because the two queries are capped independently and rank
                    // differently - LicensedUsersSql takes TOP (@maxRows) ORDER BY u.id, CoworkReadinessSql
                    // takes TOP (@maxRows) ORDER BY existing-Cowork-use then load - so above
                    // MaxLicensedUsersScored seat holders the two row sets are different subsets of the
                    // same population, and the overlap is partial rather than total.
                    //
                    // Not marked unavailable: the matched majority is correctly scored and withholding the
                    // whole tab from the largest tenants would be a worse answer than naming the gap. The
                    // warning contains "Cowork" deliberately - the panel filters on that word.
                    withoutFluency++;
                }

                rows.Add(CopilotAdoptionWorkloadEvidence.Apply(
                    CopilotAdoptionScoring.ScoreCoworkReadiness(signal, _options), summary.DataSources.WorkloadCoverage));
            }

            if (withoutFluency > 0)
            {
                // Stated as a fact with its consequence and no remedy, exactly like the licensed-user
                // cap warning this one is downstream of. Neither cap is reachable from the portal, and
                // the excluded users cannot be pulled in by changing the period: SeatUsers is a licence
                // lookup with no date predicate, so the population and its id ordering are the same on
                // every window.
                CopilotAdoptionWarnings.Add(
                    summary,
                    CopilotAdoptionWarningKeys.CoworkFluencyPartial,
                    new Dictionary<string, object>
                    {
                        { "withoutFluency", withoutFluency },
                        { "total", signals.Count },
                        { "maxLicensed", _options.MaxLicensedUsersScored },
                    });
            }

            // An assessment that stopped at its row cap left out the seat holders with the least
            // coordination load, so every count on the tab describes the ones it reached - in the tenant
            // view, and in any slice of it, whose own signals are fewer than the cap however many it lost.
            // An empty slice has already been answered with CoworkSliceNotAssessed above.
            var maxCowork = summary.Options?.MaxCoworkUsersScored ?? _options.MaxCoworkUsersScored;
            if (signals.Count >= maxCowork || analysis.CoworkAssessmentCapped)
            {
                CopilotAdoptionWarnings.Add(
                    summary,
                    CopilotAdoptionWarningKeys.CoworkReadinessCapped,
                    new Dictionary<string, object> { { "maxUsers", maxCowork } });
            }

            // Ordered so the people to act on are first: recommended before not, then by the strength of
            // the case. The CSV export inherits this, so a truncated read of it is still the right people.
            analysis.CoworkReadiness = rows
                .OrderByDescending(r => r.RecommendForPolicy)
                .ThenByDescending(r => r.CoordinationLoadScore)
                .ThenByDescending(r => r.FluencyScore)
                .ThenBy(r => r.UserPrincipalName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            summary.CoworkReadinessAvailable = true;
            summary.CoworkScoredUsers = rows.Count;
            summary.CoworkEstablishedUsers =
                rows.Count(r => r.Tier == CopilotAdoptionScoring.CoworkTiers.Established);
            summary.CoworkTriallingUsers =
                rows.Count(r => r.Tier == CopilotAdoptionScoring.CoworkTiers.Trialling);
            summary.CoworkPrimeCandidates = summary.DataSources.M365UsageReportsAvailable
                ? (int?)rows.Count(r => r.Tier == CopilotAdoptionScoring.CoworkTiers.PrimeCandidate) : null;
            summary.CoworkBuildFluencyFirst = summary.DataSources.M365UsageReportsAvailable
                ? (int?)rows.Count(r => r.Tier == CopilotAdoptionScoring.CoworkTiers.BuildFluencyFirst) : null;
            summary.CoworkRecommendedForPolicy = rows.Count(r => r.RecommendForPolicy);

            var averageLoad = rows.Average(r => r.CoordinationLoadScore);
            summary.CoworkAverageCoordinationLoad = averageLoad.HasValue
                ? (double?)Math.Round(averageLoad.Value, 1, MidpointRounding.AwayFromZero) : null;
            summary.CoworkAverageFluency = Math.Round(
                rows.Average(r => r.FluencyScore), 1, MidpointRounding.AwayFromZero);
            summary.CoworkFluentPeople = rows.Count(r => r.FluencyScore > 0);
            summary.CoworkAgentUplifts = rows.Count(r => r.AgentsUsed > 0);

            summary.CoworkTiers = BuildCoworkTiers(rows, summary.DataSources.M365UsageReportsAvailable);
            summary.CoworkByDepartment = BuildCoworkSegments(rows);
            summary.CoworkQuadrant = BuildCoworkQuadrant(summary.CoworkByDepartment);

            // Modelled only when the Microsoft 365 usage reports supplied the activity it multiplies, for
            // the same reason as the licence estimate: without them everyone has zero meetings, emails,
            // messages and files, and "0 hours" would read as a finding that Cowork has nothing to take on
            // rather than as a missing import. The tab says which it is.
            var activityObserved = summary.DataSources?.M365UsageReportsAvailable ?? false;

            summary.CoworkValueEstimate = activityObserved
                ? CopilotAdoptionScoring.EstimateCoworkValue(rows.Where(r => r.RecommendForPolicy).ToList(), _options)
                : new CoworkValueEstimate();

            // The ceiling: every scored seat holder, not only the people ready today. Same rows, same
            // options, same arithmetic - so the cohort above can never model more time than this.
            summary.CoworkFullRolloutEstimate = activityObserved
                ? CopilotAdoptionScoring.EstimateCoworkValue(rows, _options)
                : new CoworkValueEstimate();
        }

        /// <summary>
        /// The Cowork figures for a slice with nobody to assess: available, every count zero, every tier the
        /// period's evidence can support listed at zero (<see cref="BuildCoworkTiers"/>), and empty estimates -
        /// the same shapes a populated slice publishes, so the tab renders "nobody here" rather than a missing
        /// section.
        /// </summary>
        private void PublishEmptyCowork(CopilotAdoptionSummary summary)
        {
            var none = new List<CoworkReadinessRow>();

            summary.CoworkReadinessAvailable = true;
            summary.CoworkScoredUsers = 0;
            summary.CoworkEstablishedUsers = 0;
            summary.CoworkTriallingUsers = 0;
            summary.CoworkPrimeCandidates = summary.DataSources.M365UsageReportsAvailable ? (int?)0 : null;
            summary.CoworkBuildFluencyFirst = summary.DataSources.M365UsageReportsAvailable ? (int?)0 : null;
            summary.CoworkRecommendedForPolicy = 0;
            summary.CoworkAverageCoordinationLoad = summary.DataSources.M365UsageReportsAvailable ? (double?)0 : null;
            summary.CoworkAverageFluency = 0;
            summary.CoworkTiers = BuildCoworkTiers(none, summary.DataSources.M365UsageReportsAvailable);
            summary.CoworkByDepartment = new List<CoworkSegmentRow>();
            summary.CoworkQuadrant = new List<CoworkQuadrantPoint>();
            summary.CoworkValueEstimate = new CoworkValueEstimate { WorkloadAssessed = summary.DataSources.M365UsageReportsAvailable };
            summary.CoworkFullRolloutEstimate = new CoworkValueEstimate { WorkloadAssessed = summary.DataSources.M365UsageReportsAvailable };
        }

        /// <summary>
        /// Every tier with its population, stated once with a count rather than repeated per row - the
        /// same reasoning as <see cref="BuildActionPlan"/>.
        /// </summary>
        /// <param name="workloadVerified">
        /// Whether the Microsoft 365 workload reports are verified for the period. When they are not, nobody can
        /// be placed in a tier inferred from workload - everyone without observed Cowork use is
        /// <see cref="CopilotAdoptionScoring.CoworkTiers.WorkloadUnavailable"/> - so those tiers are left out
        /// rather than listed at zero. A zero there would read as "nobody is a prime candidate", the finding
        /// the null <see cref="CopilotAdoptionSummary.CoworkPrimeCandidates"/> headline already withholds, on
        /// the tier cards, the population list and the workbook's chart.
        /// </param>
        internal List<CoworkTierSummary> BuildCoworkTiers(IReadOnlyCollection<CoworkReadinessRow> rows, bool workloadVerified)
        {
            return CopilotAdoptionScoring.AllCoworkTiers
                .Where(tier => workloadVerified
                    || CopilotAdoptionScoring.CoworkTierBasis(tier) != CopilotAdoptionScoring.CoworkBasis.Inference)
                .Select(tier =>
                {
                    var count = rows.Count(r => r.Tier == tier);
                    return new CoworkTierSummary
                    {
                        Code = tier,
                        Label = CopilotAdoptionScoring.CoworkTierLabel(tier),
                        Basis = CopilotAdoptionScoring.CoworkTierBasis(tier),
                        Description = CopilotAdoptionScoring.CoworkTierDescription(tier, _options),
                        Users = count,
                        SharePct = CopilotAdoptionScoring.Percentage(count, rows.Count),
                    };
                })
                .ToList();
        }

        /// <summary>
        /// Departments ranked for rollout sequencing: most prime candidates first, so the reader sees the
        /// business unit with the largest concentration of ready users at the top.
        ///
        /// Sorted on the absolute count rather than the rate on purpose. A three-person department where
        /// everyone qualifies is a 100% rate and not somewhere to start a rollout; a 200-person department
        /// at 40% is. <see cref="CopilotAdoptionOptions.MinSeatsPerSegment"/> additionally removes the
        /// segments too small to mean anything, matching the other department tables.
        /// </summary>
        private List<CoworkSegmentRow> BuildCoworkSegments(IReadOnlyCollection<CoworkReadinessRow> rows)
        {
            return rows
                .GroupBy(r => string.IsNullOrWhiteSpace(r.Department) ? "(no department)" : r.Department)
                .Where(g => g.Count() >= _options.MinSeatsPerSegment)
                .Select(g =>
                {
                    var prime = g.Count(r => r.Tier == CopilotAdoptionScoring.CoworkTiers.PrimeCandidate);
                    var regular = g.Count(r => r.RegularCoworkUser);
                    var verified = g.All(r => r.CoordinationLoadScore.HasValue);

                    return new CoworkSegmentRow
                    {
                        Segment = g.Key,
                        LicensedUsers = g.Count(),
                        PrimeCandidates = verified ? (int?)prime : null,
                        PrimeCandidateRatePct = verified
                            ? (double?)CopilotAdoptionScoring.Percentage(prime, g.Count()) : null,
                        RegularCoworkUsers = regular,
                        CoworkAdoptionPct = CopilotAdoptionScoring.Percentage(regular, g.Count()),
                        AverageCoordinationLoad = verified
                            ? (double?)Math.Round(g.Average(r => r.CoordinationLoadScore.Value), 1, MidpointRounding.AwayFromZero)
                            : null,
                        AverageFluency = Math.Round(
                            g.Average(r => r.FluencyScore), 1, MidpointRounding.AwayFromZero),
                        FluentPeople = g.Count(r => r.FluencyScore > 0),
                        AgentUplifts = g.Count(r => r.AgentsUsed > 0),
                    };
                })
                .OrderByDescending(s => s.PrimeCandidates)
                .ThenByDescending(s => s.AverageCoordinationLoad)
                .ThenBy(s => s.Segment, StringComparer.OrdinalIgnoreCase)
                .Take(_options.TopSegments)
                .ToList();
        }

        /// <summary>
        /// The quadrant points, built from the same department rows the sequencing table shows so the
        /// chart and the table below it cannot describe different populations.
        /// </summary>
        private List<CoworkQuadrantPoint> BuildCoworkQuadrant(IEnumerable<CoworkSegmentRow> segments)
        {
            return segments
                .Where(s => s.AverageCoordinationLoad.HasValue)
                .Select(s => new CoworkQuadrantPoint
                {
                    Segment = s.Segment,
                    LicensedUsers = s.LicensedUsers,
                    CoordinationLoadScore = s.AverageCoordinationLoad.Value,
                    FluencyScore = s.AverageFluency.GetValueOrDefault(),
                    RegularCoworkUsers = s.RegularCoworkUsers,
                    PrimeCandidates = s.PrimeCandidates.Value,
                })
                .ToList();
        }

        /// <summary>
        /// Rolls the unlicensed rows up, using exactly the same habit rules as the licensed population
        /// so the two distributions can be read against each other.
        /// </summary>
        private void FinaliseUnlicensed(CopilotAdoptionAnalysis analysis)
        {
            var summary = analysis.Summary;
            var rows = analysis.UnlicensedUsers ?? new List<UnlicensedUsageQueryRow>();
            var unlicensed = summary.Unlicensed;

            unlicensed.ActiveUsers = rows.Count;
            unlicensed.Interactions = rows.Sum(r => r.Interactions);
            unlicensed.AgentUsers = rows.Count(r => r.AgentsUsed > 0);
            unlicensed.InteractionsPerUserPerMonth = rows.Count == 0
                ? 0
                : Math.Round(
                    CopilotAdoptionScoring.NormaliseToMonth(
                        rows.Sum(r => (long)r.Interactions) / (double)rows.Count, _options.WindowDays, _options),
                    1,
                    MidpointRounding.AwayFromZero);

            unlicensed.HabitBuckets = BuildHabitBuckets(rows.Select(r => (double)r.ActiveDays));

            // A department's bar is the sum of its people's interactions, so it needs MinSeatsPerSegment of
            // them: a department with one unlicensed Chat user would publish that person's volume.
            unlicensed.UsageByDepartment = rows
                .GroupBy(r => string.IsNullOrWhiteSpace(r.Department) ? "(no department)" : r.Department.Trim())
                .Where(g => g.Count() >= _options.MinSeatsPerSegment)
                .Select(g => new AdoptionCategory { Label = g.Key, Value = g.Sum(r => (double)r.Interactions), People = g.Count() })
                .OrderByDescending(c => c.Value)
                .Take(_options.TopSegments)
                .ToList();

            // The headline "unlicensed active users" is its own uncapped COUNT query, so only fall back
            // to the row count when that query did not run - never overwrite a true total with a capped one.
            if (summary.UnlicensedActiveUsers == 0 && rows.Count > 0)
            {
                summary.UnlicensedActiveUsers = rows.Count;
            }
        }

        /// <summary>
        /// Licensed and unlicensed Copilot use per department, side by side.
        ///
        /// This is the view that turns two separate reports into a decision: a department with idle
        /// seats <i>and</i> heavy unlicensed Chat use is not an adoption problem, it is a
        /// seat-allocation problem, and it can usually be fixed at no cost.
        ///
        /// It also carries each department's agent breadth, depth and builders (#646, #647) from
        /// <paramref name="agentFigures"/>, which records here every department large enough to report on -
        /// the denominator of the tenant's department breadth.
        /// </summary>
        private List<AdoptionCombinedSegmentRow> BuildCombinedSegments(
            CopilotAdoptionAnalysis analysis, AgentAdoptionFigures agentFigures)
        {
            var licensed = (analysis.LicensedUsers ?? new List<LicensedUserAdoptionRow>())
                .GroupBy(u => string.IsNullOrWhiteSpace(u.Department) ? "(no department)" : u.Department.Trim())
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var unlicensed = (analysis.UnlicensedUsers ?? new List<UnlicensedUsageQueryRow>())
                .GroupBy(u => string.IsNullOrWhiteSpace(u.Department) ? "(no department)" : u.Department.Trim())
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var segments = licensed.Keys
                .Concat(unlicensed.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var rows = new List<AdoptionCombinedSegmentRow>();

            foreach (var segment in segments)
            {
                List<LicensedUserAdoptionRow> seats;
                licensed.TryGetValue(segment, out seats);
                seats = seats ?? new List<LicensedUserAdoptionRow>();

                List<UnlicensedUsageQueryRow> chat;
                unlicensed.TryGetValue(segment, out chat);
                chat = chat ?? new List<UnlicensedUsageQueryRow>();

                // A department needs enough of one population or the other to be worth a row. Without
                // this a single unlicensed Chat user in a department with no seats appears alongside
                // real departments and reads as a finding.
                if (seats.Count < _options.MinSeatsPerSegment && chat.Count < _options.MinSeatsPerSegment)
                {
                    continue;
                }

                agentFigures.ReportableDepartments.Add(segment);
                agentFigures.ByDepartment.TryGetValue(segment, out var agents);
                agents = agents ?? new DepartmentAgentFigures();
                var measured = agentFigures.Measured;

                // Each side is published only when enough people are behind it; a side with nobody on it is a
                // measured zero. The agent figures count both sides together, so with either side withheld they
                // would hand it back by subtraction from the side that is shown - they go too, as they do when
                // the department's active population is itself too small.
                var licensedShown = seats.Count == 0 || seats.Count >= _options.MinSeatsPerSegment;
                var unlicensedShown = chat.Count == 0 || chat.Count >= _options.MinSeatsPerSegment;
                var agentsWithheld = measured
                    && (!licensedShown || !unlicensedShown || (agents.ActiveUsers > 0 && agents.ActiveUsers < _options.MinSeatsPerSegment));
                var agentsShown = measured && !agentsWithheld;

                rows.Add(new AdoptionCombinedSegmentRow
                {
                    Segment = segment,
                    LicensedUsers = licensedShown ? seats.Count : (int?)null,
                    LicensedActiveUsers = licensedShown ? seats.Count(CopilotAdoptionScoring.IsActive) : (int?)null,
                    // Per seat held, not per active seat: this column exists to be compared with the
                    // unlicensed one, and an idle seat is the whole point of the comparison.
                    // Report-sourced licensed rows hold Microsoft prompt counts in Interactions, not
                    // audit interaction counts, so they stay in the seat denominator but never in this
                    // numerator. Otherwise this row adds two different units and labels them as one.
                    InteractionsPerLicensedUser = licensedShown
                        ? PerUserPerMonth(
                            seats.Where(u => !IsUsageReportSourced(u)).Sum(u => (double)u.Interactions),
                            seats.Count)
                        : (double?)null,
                    LicensedAgentUserPct = licensedShown
                        ? CopilotAdoptionScoring.Percentage(seats.Count(u => u.AgentsUsed > 0), seats.Count)
                        : (double?)null,
                    LicensedAgentPeople = seats.Count(u => u.AgentsUsed > 0),
                    LicensedAuditActivePeople = seats.Count(u => !IsUsageReportSourced(u) && CopilotAdoptionScoring.IsActive(u)),
                    UnlicensedActiveUsers = unlicensedShown ? chat.Count : (int?)null,
                    InteractionsPerUnlicensedUser = unlicensedShown
                        ? PerUserPerMonth(chat.Sum(u => (double)u.Interactions), chat.Count)
                        : (double?)null,
                    UnlicensedAgentUserPct = unlicensedShown
                        ? CopilotAdoptionScoring.Percentage(chat.Count(u => u.AgentsUsed > 0), chat.Count)
                        : (double?)null,
                    UnlicensedAgentPeople = chat.Count(u => u.AgentsUsed > 0),
                    AgentFiguresWithheld = agentsWithheld,
                    AgentActiveUsers = agentsShown ? agents.ActiveUsers : (int?)null,
                    AgentUsers = agentsShown ? agents.AgentUsers : (int?)null,
                    AgentUserPct = agentsShown ? PercentageOrNull(agents.AgentUsers, agents.ActiveUsers) : null,
                    DistinctAgents = agentsShown ? agents.Agents.Count : (int?)null,
                    AgentsPer100ActiveUsers = agentsShown ? PerHundredOrNull(agents.Agents.Count, agents.ActiveUsers) : null,
                    AgentInteractions = agentsShown ? agents.Interactions : (long?)null,
                    InteractionsPerActiveAgent = agentsShown ? PerAgentOrNull(agents.Interactions, agents.Agents.Count) : null,
                    AgentBuilders = agentFigures.BuildersMeasured ? agents.Builders : (int?)null,
                });
            }

            return rows
                .OrderByDescending(r => r.LicensedUsers ?? 0)
                .ThenByDescending(r => r.UnlicensedActiveUsers ?? 0)
                .Take(_options.TopSegments)
                .ToList();
        }

        /// <summary>Interactions per user, normalised to a month so the column does not change meaning with the period.</summary>
        private double PerUserPerMonth(double interactions, int users)
        {
            if (users <= 0) return 0;

            return Math.Round(
                CopilotAdoptionScoring.NormaliseToMonth(interactions / users, _options.WindowDays, _options),
                1,
                MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// The habit strip: active licensed users bucketed by how many days a month they actually open
        /// Copilot.
        ///
        /// Reported as a share of <i>active</i> users rather than of all seats, because the question it
        /// answers is "of the people who use it, how many have a habit?" - mixing in the never-used
        /// seats would answer a question the reclaim figures already answer better.
        /// </summary>
        private List<AdoptionHabitBucket> BuildHabitBuckets(IEnumerable<double> activeDaysPerUser)
        {
            var bucketed = (activeDaysPerUser ?? Enumerable.Empty<double>())
                .Select(days => CopilotAdoptionScoring.HabitBucketFor(
                    CopilotAdoptionScoring.NormalisedActiveDaysPerMonth(days, _options.WindowDays, _options),
                    _options))
                .Where(b => b != null)
                .ToList();

            return CopilotAdoptionScoring.AllHabitBuckets
                .Select(bucket =>
                {
                    var count = bucketed.Count(b => b == bucket);
                    return new AdoptionHabitBucket
                    {
                        Label = bucket,
                        RangeLabel = CopilotAdoptionScoring.HabitBucketRangeLabel(bucket, _options),
                        Users = count,
                        SharePct = CopilotAdoptionScoring.Percentage(count, bucketed.Count),
                    };
                })
                .ToList();
        }

        /// <summary>
        /// How many licensed users need each recommended action, biggest job first.
        ///
        /// This is the same information the per-user list carries, aggregated - and it is the form an
        /// admin can actually plan from. It also lets the list itself stop repeating an identical
        /// paragraph on every row of a band.
        ///
        /// The shares are of the users actually scored, which is normally every licensed user but is
        /// capped by <see cref="CopilotAdoptionOptions.MaxLicensedUsersScored"/>. When that cap bites
        /// the analysis already carries an explicit warning, so the denominator is stated rather than
        /// silently different from the licence count.
        /// </summary>
        private List<AdoptionActionSummary> BuildActionPlan(IReadOnlyCollection<LicensedUserAdoptionRow> users)
        {
            return CopilotAdoptionScoring.AllActionCodes
                .Select(code =>
                {
                    var count = users.Count(u => u.RecommendedActionCode == code);
                    return new AdoptionActionSummary
                    {
                        Code = code,
                        Label = CopilotAdoptionScoring.ActionLabel(code),
                        // Passed the real options, not the defaults: the descriptions quote thresholds,
                        // and a tuned deployment must not be shown the shipped numbers.
                        Description = CopilotAdoptionScoring.ActionDescription(code, _options),
                        GuidanceLinks = CopilotAdoptionGuidanceCatalogue.ForAction(code).ToList(),
                        Users = count,
                        SharePct = CopilotAdoptionScoring.Percentage(count, users.Count),
                    };
                })
                .Where(a => a.Users > 0)
                .OrderByDescending(a => a.Users)
                .ToList();
        }

        /// <summary>
        /// Frequency vs intensity per segment: how many days a month its active users open Copilot,
        /// against how many interactions they run on each of those days.
        ///
        /// Two departments on the same adoption percentage sit in completely different places on this
        /// plot, and the intervention differs accordingly - a high-frequency/low-intensity department
        /// needs richer scenarios, a low-frequency/high-intensity one needs a reason to come back
        /// tomorrow. Only active users are averaged, so the never-used seats (already counted in the
        /// reclaim figures) do not drag every department towards the origin.
        /// </summary>
        private List<AdoptionIntensityPoint> BuildIntensity(
            IEnumerable<LicensedUserAdoptionRow> users,
            Func<LicensedUserAdoptionRow, string> selector,
            string emptyLabel)
        {
            return users
                .GroupBy(u => string.IsNullOrWhiteSpace(selector(u)) ? emptyLabel : selector(u).Trim())
                .Where(g => g.Count() >= _options.MinSeatsPerSegment)
                .Select(g =>
                {
                    var active = g.Where(CopilotAdoptionScoring.IsActive).ToList();
                    var activeDayTotal = active.Sum(u => u.ActiveDays);

                    return new AdoptionIntensityPoint
                    {
                        Segment = g.Key,
                        LicensedUsers = g.Count(),
                        ActiveUsers = active.Count,
                        ActiveDaysPerUser = active.Count == 0
                            ? 0
                            : Math.Round(
                                CopilotAdoptionScoring.NormaliseToMonth(
                                    activeDayTotal / (double)active.Count, _options.WindowDays, _options),
                                1,
                                MidpointRounding.AwayFromZero),
                        ActionsPerActiveDay = active.Count == 0
                            ? 0
                            : Math.Round(
                                active.Sum(u => (double)u.Interactions) / Math.Max(1, activeDayTotal),
                                1,
                                MidpointRounding.AwayFromZero),
                        ActiveUserAverageScore = active.Count == 0
                            ? 0
                            : Math.Round(active.Average(u => u.AdoptionScore), 1, MidpointRounding.AwayFromZero),
                    };
                })
                .Where(p => p.ActiveUsers > 0)
                .OrderByDescending(p => p.LicensedUsers)
                .Take(_options.TopSegments)
                .ToList();
        }

        /// <summary>
        /// Adoption per organisational segment, worst first - the running order for an enablement plan.
        /// Segments below <see cref="CopilotAdoptionOptions.MinSeatsPerSegment"/> are dropped because a
        /// 0%-of-two-seats department at the top of an executive chart is noise that invites a bad call.
        /// </summary>
        private List<AdoptionSegmentRow> BuildSegments(
            IEnumerable<LicensedUserAdoptionRow> users,
            Func<LicensedUserAdoptionRow, string> selector,
            string emptyLabel,
            Func<AdoptionSegmentRow, double> primarySort)
        {
            return users
                .GroupBy(u => string.IsNullOrWhiteSpace(selector(u)) ? emptyLabel : selector(u).Trim())
                .Where(g => g.Count() >= _options.MinSeatsPerSegment)
                .Select(g => CopilotAdoptionScoring.Summarise(g.Key, g.ToList()))
                .OrderBy(primarySort)
                .ThenByDescending(s => s.LicensedUsers)
                .Take(_options.TopSegments)
                .ToList();
        }

        /// <summary>
        /// Writes each department row's recommended-candidate count onto it
        /// (<see cref="AdoptionSegmentRow.RecommendedCandidates"/>), counted over every recommended candidate,
        /// whatever departments any other breakdown keeps.
        /// </summary>
        /// <remarks>
        /// Departments are keyed exactly as <see cref="BuildSegments"/> keys them - trimmed, with blanks under
        /// <paramref name="emptyLabel"/> - so a candidate is counted against the row it belongs to. A count is
        /// published when it is zero or reaches <paramref name="minSeatsPerSegment"/>, the floor every department
        /// breakdown keeps; between the two it would say how many of a small team's unlicensed people work
        /// hardest, so it is withheld (null). A zero from a candidate list that stopped at its row cap is
        /// unknown, not measured: the people past the cap were never scored. Internal and static so it can be
        /// tested from hand-built rows.
        /// </remarks>
        internal static void AssignRecommendedCandidates(
            IEnumerable<AdoptionSegmentRow> rows,
            IEnumerable<LicenceOpportunityRow> recommended,
            string emptyLabel,
            int minSeatsPerSegment,
            bool candidatesCapped)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var candidate in recommended ?? Enumerable.Empty<LicenceOpportunityRow>())
            {
                var department = string.IsNullOrWhiteSpace(candidate.Department) ? emptyLabel : candidate.Department.Trim();
                counts.TryGetValue(department, out var count);
                counts[department] = count + 1;
            }

            foreach (var row in rows ?? Enumerable.Empty<AdoptionSegmentRow>())
            {
                counts.TryGetValue(row.Segment ?? emptyLabel, out var count);
                row.RecommendedCandidates = count == 0
                    ? (candidatesCapped ? (int?)null : 0)
                    : count >= minSeatsPerSegment ? count : (int?)null;
            }
        }

        /// <summary>
        /// Aggregates the scored population by the configured accountability unit. This mirrors the
        /// existing segment suppression, but sorts by absolute opportunity rather than by rate so the
        /// biggest fixable spans surface first.
        /// </summary>
        private List<AccountabilityRollupRow> BuildAccountabilityRollup(
            IEnumerable<LicensedUserAdoptionRow> users,
            string dimension)
        {
            var resolved = NormaliseAccountabilityDimension(dimension);
            return users
                .GroupBy(u => AccountabilityKey(u, resolved))
                .Where(g => g.Count() >= _options.MinSeatsPerSegment)
                .Select(g => SummariseAccountability(g.Key, g.ToList(), EmptyAccountabilitySegmentKey(resolved, g.Key)))
                .OrderByDescending(r => r.OpportunityUsers)
                .ThenByDescending(r => r.ReclaimableSeats)
                .ThenByDescending(r => r.NeverUsedUsers)
                .ThenBy(r => r.Segment, StringComparer.OrdinalIgnoreCase)
                .Take(_options.TopSegments)
                .ToList();
        }

        internal static AccountabilityRollupRow SummariseAccountability(
            string segment,
            IEnumerable<LicensedUserAdoptionRow> users,
            string emptySegmentKey = null)
        {
            var list = users as IList<LicensedUserAdoptionRow> ?? users?.ToList() ?? new List<LicensedUserAdoptionRow>();
            var baseRow = CopilotAdoptionScoring.Summarise(segment, list);
            var row = new AccountabilityRollupRow
            {
                Segment = baseRow.Segment,
                EmptySegmentKey = emptySegmentKey,
                LicensedUsers = baseRow.LicensedUsers,
                ActiveUsers = baseRow.ActiveUsers,
                HabitualUsers = baseRow.HabitualUsers,
                NeverUsedUsers = baseRow.NeverUsedUsers,
                AdoptionRatePct = baseRow.AdoptionRatePct,
                AverageAdoptionScore = baseRow.AverageAdoptionScore,
                ReclaimCertainSeats = list.Count(u => IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Certain)),
                ReclaimProbableSeats = list.Count(u => IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Probable)),
                ReclaimReviewSeats = list.Count(u => IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Review)),
                ReclaimExcludedUsers = list.Count(u => IsReclaimTier(u, CopilotAdoptionScoring.ReclaimEligibilityTiers.Excluded)),
                ReclaimUsers = list.Count(u => string.Equals(u.RecommendedActionCode, CopilotAdoptionScoring.AdoptionActionCodes.Reclaim, StringComparison.Ordinal)),
                ReengageUsers = list.Count(u => string.Equals(u.RecommendedActionCode, CopilotAdoptionScoring.AdoptionActionCodes.Reengage, StringComparison.Ordinal)),
                CoachUsers = list.Count(u => string.Equals(u.RecommendedActionCode, CopilotAdoptionScoring.AdoptionActionCodes.Coach, StringComparison.Ordinal)),
                BroadenUsers = list.Count(u => string.Equals(u.RecommendedActionCode, CopilotAdoptionScoring.AdoptionActionCodes.Broaden, StringComparison.Ordinal)),
                GrowUsers = list.Count(u => string.Equals(u.RecommendedActionCode, CopilotAdoptionScoring.AdoptionActionCodes.Grow, StringComparison.Ordinal)),
                SustainUsers = list.Count(u => string.Equals(u.RecommendedActionCode, CopilotAdoptionScoring.AdoptionActionCodes.Sustain, StringComparison.Ordinal)),
                AdvocateUsers = list.Count(u => string.Equals(u.RecommendedActionCode, CopilotAdoptionScoring.AdoptionActionCodes.Advocate, StringComparison.Ordinal)),
                ReviewUsers = list.Count(u => string.Equals(u.RecommendedActionCode, CopilotAdoptionScoring.AdoptionActionCodes.Review, StringComparison.Ordinal)),
                ExcludedUsers = list.Count(u => string.Equals(u.RecommendedActionCode, CopilotAdoptionScoring.AdoptionActionCodes.Excluded, StringComparison.Ordinal)),
            };

            row.ReclaimableSeats = row.ReclaimCertainSeats + row.ReclaimProbableSeats;
            row.OpportunityUsers = row.ReclaimUsers + row.ReengageUsers + row.CoachUsers
                + row.BroadenUsers + row.GrowUsers + row.ReviewUsers;
            return row;
        }

        internal static string NormaliseAccountabilityDimension(string dimension)
        {
            switch ((dimension ?? string.Empty).Trim())
            {
                case CopilotAdoptionAccountabilityDimensions.Department:
                    return CopilotAdoptionAccountabilityDimensions.Department;
                case CopilotAdoptionAccountabilityDimensions.Country:
                    return CopilotAdoptionAccountabilityDimensions.Country;
                case CopilotAdoptionAccountabilityDimensions.Office:
                    return CopilotAdoptionAccountabilityDimensions.Office;
                case CopilotAdoptionAccountabilityDimensions.Company:
                    return CopilotAdoptionAccountabilityDimensions.Company;
                default:
                    return CopilotAdoptionAccountabilityDimensions.DirectManager;
            }
        }

        internal static string AccountabilityDimensionLabel(string dimension)
        {
            switch (NormaliseAccountabilityDimension(dimension))
            {
                case CopilotAdoptionAccountabilityDimensions.Department: return "Department";
                case CopilotAdoptionAccountabilityDimensions.Country: return "Country";
                case CopilotAdoptionAccountabilityDimensions.Office: return "Office";
                case CopilotAdoptionAccountabilityDimensions.Company: return "Company";
                default: return "Direct manager";
            }
        }

        private static string AccountabilityKey(LicensedUserAdoptionRow user, string dimension)
        {
            Func<string, string, string> clean = (value, emptyLabel) =>
                string.IsNullOrWhiteSpace(value) ? emptyLabel : value.Trim();

            switch (NormaliseAccountabilityDimension(dimension))
            {
                case CopilotAdoptionAccountabilityDimensions.Department:
                    return clean(user?.Department, "(no department)");
                case CopilotAdoptionAccountabilityDimensions.Country:
                    return clean(user?.Country, "(no country)");
                case CopilotAdoptionAccountabilityDimensions.Office:
                    return clean(user?.OfficeLocation, "(no office)");
                case CopilotAdoptionAccountabilityDimensions.Company:
                    return clean(user?.CompanyName, "(no company)");
                default:
                    return clean(user?.ManagerUserPrincipalName, "(no manager)");
            }
        }

        internal static string EmptyAccountabilitySegmentKey(string dimension, string segment)
        {
            switch (NormaliseAccountabilityDimension(dimension))
            {
                case CopilotAdoptionAccountabilityDimensions.Department:
                    return string.Equals(segment, "(no department)", StringComparison.Ordinal) ? "noDepartment" : null;
                case CopilotAdoptionAccountabilityDimensions.Country:
                    return string.Equals(segment, "(no country)", StringComparison.Ordinal) ? "noCountry" : null;
                case CopilotAdoptionAccountabilityDimensions.Office:
                    return string.Equals(segment, "(no office)", StringComparison.Ordinal) ? "noOffice" : null;
                case CopilotAdoptionAccountabilityDimensions.Company:
                    return string.Equals(segment, "(no company)", StringComparison.Ordinal) ? "noCompany" : null;
                default:
                    return string.Equals(segment, "(no manager)", StringComparison.Ordinal) ? "noManager" : null;
            }
        }

        private static double HabitRatePct(AdoptionSegmentRow segment)
        {
            return segment.LicensedUsers > 0
                ? segment.HabitualUsers * 100d / segment.LicensedUsers
                : 0d;
        }

        #endregion

        #region Query plumbing

        private async Task<MeetingWorkloadSnapshot> ReadMeetingWorkloadAsync(CopilotAdoptionAnalysis analysis,
            UsageReportCoverageStore.PublicationRead coverageRead, DateTime from, DateTime through, CancellationToken token)
        {
            var snapshot = new MeetingWorkloadSnapshot(from, through);
            var summary = analysis.Summary;
            if (snapshot.Days <= 0) snapshot.Status = CopilotMeetingWorkload.NoSettledDays;
            else if (analysis.LicensedUsersCapped) snapshot.Status = CopilotMeetingWorkload.PopulationCapped;
            else if (summary.LicensedUsers != analysis.LicensedUsers.Count || summary.WarningDetails.Any(detail =>
                detail.Key == CopilotAdoptionWarningKeys.CouldNotLoad
                && detail.Values.TryGetValue("query", out var query)
                && (Equals(query, CopilotAdoptionQueries.SeatAssignments) || Equals(query, CopilotAdoptionQueries.LicensedUserDetail))))
                snapshot.Status = CopilotMeetingWorkload.PopulationUnknown;
            else
            {
                var outcomes = coverageRead.InitialOutcomes()["teams"];
                if (outcomes.Count != snapshot.Days || outcomes.Values.Any(outcome =>
                    outcome != UsageReportCoverageStore.Complete && outcome != UsageReportCoverageStore.Empty))
                    snapshot.Status = CopilotMeetingWorkload.TeamsUnverified;
                else
                {
                    // This is a separate SQL read inside the Teams certificate's before/after bracket.
                    // It is repeated on a stage retry rather than recertifying previously cached rows.
                    snapshot.Rows = analysis.LicensedUsers.Count == 0 ? new List<MeetingWorkloadRow>() : await SafeAsync(
                        () => QueryAsync<MeetingWorkloadRow>(CopilotMeetingWorkloadSql.Select, token,
                            new SqlParameter("@from", from),
                            new SqlParameter("@toExclusive", through.AddDays(1)),
                            new SqlParameter("@attendedMinimum", snapshot.AttendedMinimum),
                            new SqlParameter("@organisedMinimum", snapshot.OrganisedMinimum)),
                        CopilotAdoptionSteps.Scoring, CopilotAdoptionQueries.MeetingWorkload, summary.Warnings,
                        summary.WarningDetails, "meeting workload evidence", token).ConfigureAwait(false);
                    snapshot.Status = snapshot.Rows == null ? CopilotMeetingWorkload.QueryFailed : CopilotMeetingWorkload.Available;
                    if (snapshot.Rows == null) summary.MarkFiguresIncomplete("meeting workload evidence");
                }
            }
            return snapshot;
        }

        private async Task ApplyWorkloadCoverageAsync(CopilotAdoptionAnalysis analysis, UsageReportCoverageStore.PublicationRead coverageRead,
            DateTime from, DateTime through, CancellationToken token)
        {
            var summary = analysis.Summary;
            summary.DataSources.WorkloadCoverage = await coverageRead.SummariseAsync(async source =>
                new HashSet<DateTime>(await QueryAsync<DateTime>(CopilotAdoptionSql.UsageDaysWithStoredRowsSql(source), token,
                    new SqlParameter("@from", from), new SqlParameter("@through", through)).ConfigureAwait(false)), token).ConfigureAwait(false);
            var coverage = summary.DataSources.WorkloadCoverage;
            summary.DataSources.M365UsageReportsAvailable = CopilotAdoptionWorkloadEvidence.Complete(coverage);
            if (!summary.DataSources.M365UsageReportsAvailable)
                CopilotAdoptionWarnings.Add(summary, CopilotAdoptionWarningKeys.WorkloadCoverageUnverified);
            analysis.Opportunities = analysis.Opportunities.Select(row => CopilotAdoptionWorkloadEvidence.Apply(row, coverage))
                // Match the SQL's proven-demand-first cap even when the workload scores are unknown.
                .OrderBy(row => row.QualificationTier == CopilotAdoptionScoring.OpportunityTiers.ProvenDemand ? 0 : 1)
                .ThenByDescending(row => row.OpportunityScore)
                .ThenBy(row => row.UserPrincipalName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Runs a query on its own short-lived context, so one slow report cannot hold a context open.</summary>
        protected virtual async Task<List<T>> QueryAsync<T>(
            string sql,
            CancellationToken cancellationToken,
            params SqlParameter[] parameters)
        {
            using (var db = _contextFactory.Create())
            {
                db.Database.CommandTimeout = QueryTimeoutSecs;
                return await db.Database.SqlQuery<T>(sql, parameters).ToListAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Runs a query, turning any failure into a warning on the result. One heavy query timing out
        /// should cost that one chart, not the whole licence review.
        /// </summary>
        private async Task<List<T>> SafeAsync<T>(
            Func<Task<List<T>>> query,
            string step,
            string queryName,
            List<string> warnings,
            List<CopilotAdoptionWarningDetail> warningDetails,
            string description,
            CancellationToken cancellationToken,
            Action<CopilotAdoptionFailure> onFailure = null)
        {
            var operationId = _telemetry.QueryStarted(step, queryName);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var failed = false;
            CopilotAdoptionFailure failure = null;
            try
            {
                return await query();
            }
            catch (Exception ex)
            {
                failed = true;

                // Classified for telemetry with the SQL error number and the whole exception chain, not just
                // the innermost type: a command timeout's innermost exception is a Win32Exception, which on
                // its own is indistinguishable from a network failure.
                failure = CopilotAdoptionFailure.From(ex, cancellationToken.IsCancellationRequested);

                // Cancellation is decided by the TOKEN, not by the exception type. A token-triggered
                // abort surfaces from EF6 / SqlClient as any of TaskCanceledException, SqlException
                // ("Operation cancelled by user") or InvalidOperationException, so type-matching here
                // misses cases. When the caller has cancelled, the analysis must NOT complete: it is
                // cached as a shared Task, so degrading this to a warning would let an aborted run
                // finish as a "successful" empty result and be served to every other caller until the
                // entry expired. Faulting the task is what makes the cache evict it.
                if (cancellationToken.IsCancellationRequested)
                {
                    if (ex is OperationCanceledException) throw;

                    throw new OperationCanceledException(
                        $"Copilot adoption analysis was cancelled while loading {description}.",
                        ex,
                        cancellationToken);
                }

                // Not cancelled, so this is a genuine query failure - INCLUDING a TaskCanceledException
                // nobody asked for. EF6 / SqlClient surface an async command timeout either as a
                // SqlException ("The wait operation timed out") or as a TaskCanceledException,
                // unpredictably. Rethrowing the latter faulted the whole analysis and returned a 500, so
                // the same timeout produced a degraded page on one run and an error on the next - see
                // issue #360.
                //
                // The warning reaches every signed-in reader, the CSV rows and the workbook, so it carries the
                // failure's reason and error reference, never the exception's text: SqlClient's messages name
                // servers, databases, logins and objects. The reference is the ErrorId of the QueryFailed
                // lifecycle event below, which records the classification.
                var safe = ReportQueryFailure.From(failure);
                CopilotAdoptionWarnings.Add(
                    warnings,
                    warningDetails,
                    CopilotAdoptionWarningKeys.CouldNotLoad,
                    new Dictionary<string, object>
                    {
                        { "description", description },
                        { "query", queryName },
                        { "message", safe.EnglishText },
                        { "failure", safe.Reason },
                        { "reference", safe.Reference },
                    });
                if (step != null && failure != null) _firstStepFailures.TryAdd(step, failure);
                onFailure?.Invoke(failure);
                return null;
            }
            finally
            {
                watch.Stop();
                _telemetry.QueryCompleted(
                    operationId,
                    step,
                    queryName,
                    watch.ElapsedMilliseconds,
                    failed,
                    failure);
            }
        }

        /// <summary>
        /// As above, for a step running in the concurrent phase: also records that the query failed, so
        /// the step's diagnostics say so instead of reporting a silent degradation as a success.
        /// </summary>
        private async Task<List<T>> SafeAsync<T>(
            Func<Task<List<T>>> query,
            string step,
            string queryName,
            StepOutput output,
            string description,
            CancellationToken cancellationToken)
        {
            // SafeAsync returns null exactly when it swallowed a failure, which is what makes this work
            // without every call site having to remember to report it. The callback carries WHY, so the
            // step's own StepFailed event can name the failure kind.
            var rows = await SafeAsync(
                query, step, queryName, output.Warnings, output.WarningDetails, description, cancellationToken,
                failure => output.MarkQueryFailed(failure));
            if (rows == null) output.MarkQueryFailed();
            return rows;
        }

        private async Task<int> SafeScalarAsync(
            string sql,
            string step,
            string queryName,
            List<string> warnings,
            List<CopilotAdoptionWarningDetail> warningDetails,
            string description,
            CancellationToken cancellationToken,
            params SqlParameter[] parameters)
        {
            return await SafeScalarAsync(
                sql, step, queryName, warnings, warningDetails, description, null, cancellationToken, parameters);
        }

        /// <summary>Step-scoped <see cref="SafeScalarAsync(string, List{string}, string, Action, CancellationToken, SqlParameter[])"/>.</summary>
        private async Task<int> SafeScalarAsync(
            string sql,
            string step,
            string queryName,
            StepOutput output,
            string description,
            Action onFailure,
            CancellationToken cancellationToken,
            params SqlParameter[] parameters)
        {
            var rows = await SafeAsync(
                () => QueryAsync<int?>(sql, cancellationToken, parameters),
                step,
                queryName,
                output,
                description,
                cancellationToken);

            if (rows == null)
            {
                onFailure?.Invoke();
                return 0;
            }

            return rows.FirstOrDefault() ?? 0;
        }

        /// <summary>
        /// As <see cref="SafeScalarAsync(string, List{string}, string, CancellationToken, SqlParameter[])"/>,
        /// but tells the caller when the query FAILED rather than legitimately returning zero.
        /// </summary>
        /// <remarks>
        /// The distinction matters wherever zero is a meaningful answer. Collapsing a failure to zero is how
        /// a timed-out query becomes an authoritative-looking headline figure - the defect issue #360 is
        /// about. <paramref name="onFailure"/> lets the caller mark the affected figures incomplete.
        /// </remarks>
        private async Task<int> SafeScalarAsync(
            string sql,
            string step,
            string queryName,
            List<string> warnings,
            List<CopilotAdoptionWarningDetail> warningDetails,
            string description,
            Action onFailure,
            CancellationToken cancellationToken,
            params SqlParameter[] parameters)
        {
            var rows = await SafeAsync(
                () => QueryAsync<int?>(sql, cancellationToken, parameters),
                step,
                queryName,
                warnings,
                warningDetails,
                description,
                cancellationToken);

            if (rows == null)
            {
                onFailure?.Invoke();
                return 0;
            }

            return rows.FirstOrDefault() ?? 0;
        }

        private async Task<DateTime?> SafeDateAsync(
            string sql,
            string step,
            string queryName,
            List<string> warnings,
            List<CopilotAdoptionWarningDetail> warningDetails,
            string description,
            CancellationToken cancellationToken,
            params SqlParameter[] parameters)
        {
            return await SafeDateAsync(
                sql, step, queryName, warnings, warningDetails, description, null, cancellationToken, parameters);
        }

        /// <summary>
        /// As <see cref="SafeDateAsync(string, List{string}, string, CancellationToken, SqlParameter[])"/>,
        /// but tells the caller when the query FAILED rather than legitimately finding no snapshot.
        /// </summary>
        /// <remarks>
        /// These dates drive availability decisions: a null reads as "this tenant has no usage report",
        /// which silently removes a whole data source from the analysis. That is the same
        /// failure-looks-like-absence defect as issue #360, one level up.
        /// </remarks>
        private async Task<DateTime?> SafeDateAsync(
            string sql,
            string step,
            string queryName,
            List<string> warnings,
            List<CopilotAdoptionWarningDetail> warningDetails,
            string description,
            Action onFailure,
            CancellationToken cancellationToken,
            params SqlParameter[] parameters)
        {
            var rows = await SafeAsync(
                () => QueryAsync<DateTime?>(sql, cancellationToken, parameters),
                step,
                queryName,
                warnings,
                warningDetails,
                description,
                cancellationToken);

            if (rows == null)
            {
                onFailure?.Invoke();
                return null;
            }

            return rows.FirstOrDefault();
        }

        private static SqlParameter[] ToSqlParameters(IDictionary<string, object> parameters)
        {
            return parameters
                .Select(p => new SqlParameter(p.Key, p.Value ?? DBNull.Value))
                .ToArray();
        }

        #endregion

        #region Week helpers

        /// <summary>The Monday of the week containing <paramref name="date"/>.</summary>
        internal static DateTime MondayOf(DateTime date)
        {
            return date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        }

        /// <summary>Every Monday from first to last inclusive.</summary>
        internal static List<DateTime> WeekSpine(DateTime firstMonday, DateTime lastMonday)
        {
            var weeks = new List<DateTime>();
            for (var week = firstMonday; week <= lastMonday; week = week.AddDays(7))
            {
                weeks.Add(week);
            }
            return weeks;
        }

        /// <summary>
        /// Every completed week from first to the week before the exclusive end. The current partial
        /// week is deliberately absent: plotting it always creates an artificial drop.
        /// </summary>
        internal static List<DateTime> CompletedWeekSpine(DateTime firstMonday, DateTime exclusiveMonday)
        {
            return WeekSpine(firstMonday, exclusiveMonday.AddDays(-7));
        }

        /// <summary>
        /// Projects query rows onto the full completed-week spine. Missing weeks are zero only when the
        /// Audit.General import has evidence in that week; otherwise they remain null so the chart draws
        /// a gap instead of pretending an import outage was zero Copilot use.
        /// </summary>
        internal static List<AdoptionTimePoint> FillWeeks(
            List<DateTime> weekSpine,
            List<NamedWeekRow> rows,
            IEnumerable<DateTime> verifiedCoverageWeeks)
        {
            var byWeek = new Dictionary<DateTime, double>();
            foreach (var row in rows)
            {
                byWeek[row.WeekStart.Date] = row.Value;
            }

            var coveredWeeks = new HashSet<DateTime>(
                (verifiedCoverageWeeks ?? Enumerable.Empty<DateTime>()).Select(w => w.Date));
            foreach (var week in byWeek.Keys)
            {
                coveredWeeks.Add(week);
            }

            return weekSpine
                .Select(week => new AdoptionTimePoint
                {
                    WeekStart = week,
                    Value = byWeek.TryGetValue(week, out var value)
                        ? value
                        : coveredWeeks.Contains(week) ? 0 : (double?)null,
                })
                .ToList();
        }

        /// <summary>
        /// Leading unknown weeks predate the tenant's imported audit history and are not informative;
        /// keep unknown weeks after the first evidence week so true interior coverage holes remain gaps.
        /// </summary>
        internal static List<DateTime> ClipLeadingUnverifiedWeeks(
            List<DateTime> weekSpine,
            IEnumerable<DateTime> verifiedCoverageWeeks,
            IEnumerable<NamedWeekRow> rows)
        {
            if (weekSpine == null || weekSpine.Count == 0) return weekSpine ?? new List<DateTime>();

            var evidenceWeeks = (verifiedCoverageWeeks ?? Enumerable.Empty<DateTime>())
                .Select(w => w.Date)
                .Concat((rows ?? Enumerable.Empty<NamedWeekRow>()).Select(r => r.WeekStart.Date))
                .Where(w => weekSpine.Contains(w))
                .ToList();

            if (evidenceWeeks.Count == 0) return weekSpine;

            var firstEvidenceWeek = evidenceWeeks.Min();
            return weekSpine.Where(w => w >= firstEvidenceWeek).ToList();
        }

        #endregion

        #region Raw query row shapes

        /// <summary>One (user, Copilot seat SKU) assignment.</summary>
        public class SeatAssignmentRow
        {
            public int UserId { get; set; }

            public int LicenceTypeId { get; set; }

            public string SkuPartNumber { get; set; }

            public string LicenceName { get; set; }

            public double? SeatHeldDays { get; set; }
        }

        /// <summary>A single integer column, for id lookups.</summary>
        public class IntValueRow
        {
            public int Value { get; set; }
        }

        /// <summary>
        /// The tenant's Copilot Studio credit-capacity snapshot. Every figure is nullable because the licensing
        /// API legitimately omits some of them - notably pay-as-you-go consumption, which a tenant on
        /// pre-purchased capacity simply does not have.
        /// </summary>
        public class CreditCapacityRow
        {
            public DateTime SnapshotUtc { get; set; }

            public decimal? Entitled { get; set; }

            public decimal? Consumed { get; set; }

            public decimal? AvailableCredits { get; set; }

            public decimal? PayAsYouGoConsumed { get; set; }

            public string Status { get; set; }
        }

        /// <summary>A label/value pair for the categorical charts.</summary>
        public class CategoryQueryRow
        {
            public string Label { get; set; }

            public double Value { get; set; }
        }

        /// <summary>One department of <see cref="CopilotAdoptionSql.AgentUsageByDepartmentSql"/>, with the people behind its bar.</summary>
        public class AgentDepartmentQueryRow
        {
            public string Label { get; set; }

            public double Value { get; set; }

            public int People { get; set; }
        }

        /// <summary>A point of a named weekly series.</summary>
        public class NamedWeekRow
        {
            public string SeriesName { get; set; }

            public DateTime WeekStart { get; set; }

            public double Value { get; set; }
        }

        /// <summary>A completed week where Audit.General has at least one imported event.</summary>
        public class WeekCoverageRow
        {
            public DateTime WeekStart { get; set; }
        }

        /// <summary>
        /// The "Any App" row of Microsoft's latest stored user-count summary. Every figure is nullable because a
        /// version 1 report does not carry it, and a missing figure must stay missing.
        /// </summary>
        public class MicrosoftReportFiguresRow
        {
            public DateTime ReportDate { get; set; }

            public int ReportPeriodDays { get; set; }

            public long? PromptsSubmitted { get; set; }

            public double? AveragePromptsSubmitted { get; set; }

            public string ReportVersion { get; set; }
        }

        #endregion
    }
}
