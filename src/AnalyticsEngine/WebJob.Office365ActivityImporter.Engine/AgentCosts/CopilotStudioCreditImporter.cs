using Common.Entities.Config;
using Common.Entities.Entities.AgentCosts;
using Common.Entities.State;
using DataUtils;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.AgentCosts
{
    /// <summary>
    /// Imports billed Microsoft Copilot Studio consumption ("Copilot Credits") per agent and day into SQL.
    ///
    /// <para>This is <b>what Microsoft charged</b>. It is deliberately not reconciled with the per-conversation
    /// <c>CopilotCreditEstimation</c> this product derives from audit events: that one is an inference over audit data and
    /// the two will legitimately disagree.</para>
    ///
    /// <para><b>Where the figures come from.</b> Microsoft's Copilot Credit usage reports API (public preview): a Daily
    /// <c>FeatureDetailsPerResource</c> report over the trailing window, ending yesterday (UTC), per agent, environment
    /// and billing feature. It carries no person, so nothing here is per person; the Entitlement Insight per-user routes
    /// this import used to read are deprecated and refused by Microsoft, and are not called.</para>
    ///
    /// <para><b>Asynchronous, across cycles.</b> A report takes minutes to generate. The importer requests one, records
    /// where to poll (<see cref="CopilotStudioCreditReportOperationStore"/>) and returns; later cycles poll it when its
    /// Retry-After has passed, and download and store it once it has succeeded. It never requests a report while one is
    /// pending, and it abandons a report that is not ready after <see cref="MaxPendingAge"/>.</para>
    /// </summary>
    public class CopilotStudioCreditImporter
    {
        /// <summary>A report not ready after this long is abandoned, and a new one requested on a later run.</summary>
        public static readonly TimeSpan MaxPendingAge = TimeSpan.FromHours(12);

        /// <summary>Downloads (and writes) of one generated report attempted before it is abandoned.</summary>
        public const int MaxDownloadAttempts = 3;

        /// <summary>Bounds on the wait between polls, whatever Retry-After says: never a tight loop, never longer than an hour.</summary>
        internal static readonly TimeSpan MinPollDelay = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan MaxPollDelay = TimeSpan.FromHours(1);

        /// <summary>
        /// A ceiling on stored slices (day x environment x agent x feature) from one report, so a malformed report cannot
        /// exhaust memory. A month of thousands of agents is far below it.
        /// </summary>
        public const int MaxSlices = 250000;

        private readonly ILogger _logger;
        private readonly ICopilotStudioCreditSource _source;
        private readonly IAgentCostStore _store;
        private readonly IClock _clock;
        private readonly int _trailingWindowDays;
        private readonly CopilotStudioCreditReportOperationStore _operations;

        public CopilotStudioCreditImporter(
            ILogger logger,
            ICopilotStudioCreditSource source,
            IAgentCostStore store,
            int trailingWindowDays = AppConfig.DefaultCopilotStudioCreditsTrailingWindowDays,
            IClock clock = null,
            CopilotStudioCreditReportOperationStore operations = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _clock = clock ?? SystemClock.Instance;
            _operations = operations ?? new CopilotStudioCreditReportOperationStore(new InMemoryKeyValueStore(), null, logger);
            _trailingWindowDays = trailingWindowDays > 0
                ? Math.Min(trailingWindowDays, AppConfig.MaxCopilotStudioCreditsTrailingWindowDays)
                : AppConfig.DefaultCopilotStudioCreditsTrailingWindowDays;
        }

        /// <summary>
        /// The window a report is requested for: <paramref name="days"/> complete UTC days, ending yesterday. Today is never
        /// asked for, because it is not over.
        /// </summary>
        internal static void Window(DateTime todayUtc, int days, out DateTime from, out DateTime to)
        {
            to = todayUtc.Date.AddDays(-1);
            from = to.AddDays(-(Math.Max(1, days) - 1));
        }

        /// <summary>
        /// Advances the import by one step: requests a report, checks a pending one, or downloads and stores a finished
        /// one. Returns <see cref="AgentCostImportOutcome.IsPending"/> while a report is being generated. Never throws, so a
        /// failure here cannot take down the import sections that run after it.
        /// </summary>
        public async Task<AgentCostImportOutcome> ImportConsumptionAsync()
        {
            var now = _clock.UtcNow;
            Window(now.Date, _trailingWindowDays, out var from, out var to);

            if (!_source.CanReadConsumption)
            {
                // The usage reports API takes only a signed-in administrator's token, so don't send requests that are
                // known to fail. A named state the portal can act on, not an error.
                var log = NewLog(from, to);
                log.Error = AgentCostImportNames.ConnectionRequired;
                _logger.LogInformation("Copilot Studio consumption was not imported: no delegated administrator connection "
                    + "exists. Connect one in Administration > Copilot Studio billing connection. Capacity is unaffected.");
                await SafeSaveLogAsync(log);
                return new AgentCostImportOutcome(log, isConnectionRequired: true);
            }

            PendingCopilotStudioReport pending;
            try
            {
                pending = await _operations.GetAsync();
            }
            catch (Exception ex)
            {
                // Fail closed: without knowing whether a report is already pending, requesting another could double the
                // load Microsoft's tenant-wide service protection counts.
                return await FailAsync(NewLog(from, to), "Couldn't read whether a Copilot Credit usage report is already pending "
                    + $"({ex.Message}), so no new report was requested. It will be tried again later.");
            }

            try
            {
                if (pending != null && now - pending.SubmittedUtc > MaxPendingAge)
                {
                    await _operations.ClearAsync();
                    return await FailAsync(NewLog(pending.From, pending.To),
                        $"The Copilot Credit usage report requested at {pending.SubmittedUtc:u} was still not ready after "
                        + $"{MaxPendingAge.TotalHours:N0} hours, so it was abandoned. A new report will be requested on a later run.");
                }

                if (pending == null) return await SubmitAsync(from, to, now);

                if (now < pending.NextPollUtc) return AgentCostImportOutcome.Pending(pending.NextPollUtc, submittedNow: false);

                return await PollAsync(pending, now);
            }
            catch (AgentCostAuthorisationException ex)
            {
                // A refusal (a 401 that needs a reconnect, or a 403 for a missing administrator role) will not change by
                // asking again, so the pending report, if any, is let go; the next run after the fix requests a fresh one.
                await _operations.ClearAsync();
                _logger.LogError(ex, "Copilot Studio credit import failed: " + ex.Message);
                return await FailAsync(NewLog(pending?.From ?? from, pending?.To ?? to), ex.Message, authorisation: true, alreadyLogged: true);
            }
            catch (AgentCostConfigurationException ex)
            {
                _logger.LogError(ex, "Copilot Studio credit import failed: " + ex.Message);
                return await FailAsync(NewLog(from, to), ex.Message, configuration: true, alreadyLogged: true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Copilot Studio credit import failed: {ex.Message}. No other import is affected; this one will be retried.");
                return await FailAsync(NewLog(pending?.From ?? from, pending?.To ?? to), ex.Message, alreadyLogged: true);
            }
        }

        private async Task<AgentCostImportOutcome> SubmitAsync(DateTime from, DateTime to, DateTime now)
        {
            var submission = await _source.SubmitUsageReportAsync(from, to);
            switch (submission.Status)
            {
                case CopilotStudioReportSubmissionStatus.Accepted:
                    var next = now + ClampDelay(submission.RetryAfter);
                    await _operations.SaveAsync(new PendingCopilotStudioReport
                    {
                        OperationUrl = submission.OperationUrl,
                        WindowFrom = PendingCopilotStudioReport.Day(from),
                        WindowTo = PendingCopilotStudioReport.Day(to),
                        SubmittedUtc = now,
                        NextPollUtc = next,
                    });
                    _logger.LogInformation($"Copilot Studio credits: requested Microsoft's Copilot Credit usage report for "
                        + $"{Day(from)}..{Day(to)}. Reports take minutes to generate, so it will be checked on a later cycle, "
                        + $"not before {next:u}.");
                    return AgentCostImportOutcome.Pending(next, submittedNow: true);

                case CopilotStudioReportSubmissionStatus.Throttled:
                    // No report was started. Microsoft asks for at least Retry-After before the next submission, never a loop.
                    var wait = submission.RetryAfter.HasValue && submission.RetryAfter.Value > TimeSpan.Zero
                        ? submission.RetryAfter.Value
                        : TimeSpan.FromHours(1);
                    _logger.LogWarning("Copilot Studio credits: Microsoft's service protection refused the usage report request "
                        + $"(HTTP 429), so no report was started. The next request waits at least {wait.TotalMinutes:N0} minute(s).");
                    var throttled = NewLog(from, to);
                    throttled.Error = AgentCostDelegatedHttpClient.ReportsBusyDiagnostic;
                    await SafeSaveLogAsync(throttled);
                    return new AgentCostImportOutcome(throttled, retryAfter: wait);

                default:
                    _logger.LogWarning("Copilot Studio credits: Microsoft says Copilot Credit usage reports aren't available for "
                        + "this tenant (HTTP 404), so no consumption was imported. It will be tried again at the next scheduled run.");
                    var unavailable = NewLog(from, to);
                    unavailable.Error = AgentCostDelegatedHttpClient.ReportsUnavailableDiagnostic;
                    await SafeSaveLogAsync(unavailable);
                    return new AgentCostImportOutcome(unavailable, isConfigurationFailure: true);
            }
        }

        private async Task<AgentCostImportOutcome> PollAsync(PendingCopilotStudioReport pending, DateTime now)
        {
            CopilotStudioReportOperationStatus status;
            try
            {
                status = await _source.GetUsageReportOperationAsync(pending.OperationUrl);
            }
            catch (Exception ex) when (IsRetryable(ex))
            {
                return await PollLaterAsync(pending, now, null, $"checking the pending usage report failed ({ex.Message})");
            }

            switch (status.State)
            {
                case CopilotStudioReportOperationState.Running:
                    return await PollLaterAsync(pending, now, status.RetryAfter, null);

                case CopilotStudioReportOperationState.TryLater:
                    return await PollLaterAsync(pending, now, status.RetryAfter,
                        $"checking the pending usage report returned HTTP {status.HttpStatus}");

                case CopilotStudioReportOperationState.Succeeded:
                    return await DownloadAndStoreAsync(pending, status.DownloadUrl, now);

                case CopilotStudioReportOperationState.Failed:
                    await _operations.ClearAsync();
                    return await FailAsync(NewLog(pending.From, pending.To),
                        $"Microsoft could not generate the Copilot Credit usage report requested at {pending.SubmittedUtc:u}"
                        + (string.IsNullOrWhiteSpace(status.Error) ? "." : ": " + Shorten(status.Error))
                        + " A failed report can't be resumed, so a new one will be requested on a later run.");

                default:
                    await _operations.ClearAsync();
                    return await FailAsync(NewLog(pending.From, pending.To),
                        $"Microsoft no longer has the Copilot Credit usage report requested at {pending.SubmittedUtc:u} (HTTP 404), "
                        + "so a new one will be requested on a later run.");
            }
        }

        private async Task<AgentCostImportOutcome> PollLaterAsync(PendingCopilotStudioReport pending, DateTime now, TimeSpan? retryAfter, string problem)
        {
            pending.NextPollUtc = now + ClampDelay(retryAfter);
            await _operations.SaveAsync(pending);
            if (problem == null)
            {
                _logger.LogInformation($"Copilot Studio credits: the usage report for {pending.WindowFrom}..{pending.WindowTo} is still "
                    + $"being generated; it will be checked again after {pending.NextPollUtc:u}.");
            }
            else
            {
                _logger.LogWarning($"Copilot Studio credits: {problem}; it will be checked again after {pending.NextPollUtc:u}.");
            }
            return AgentCostImportOutcome.Pending(pending.NextPollUtc, submittedNow: false);
        }

        private async Task<AgentCostImportOutcome> DownloadAndStoreAsync(PendingCopilotStudioReport pending, string downloadUrl, DateTime now)
        {
            var log = NewLog(pending.From, pending.To);
            var slices = new SliceAggregator(pending.From, pending.To);
            var storedDays = 0;
            try
            {
                log.RowsRead = await _source.ReadUsageReportAsync(downloadUrl, slices.Add);

                IReadOnlyDictionary<string, string> environmentNames = null;
                if (slices.AnyWithoutEnvironmentName)
                {
                    environmentNames = await _source.GetEnvironmentNamesAsync();
                }

                var rows = slices.ToRows(environmentNames, now);
                storedDays = rows.Select(r => r.UsageDate.Date).Distinct().Count();
                log.RowsSaved = await _store.ReplaceCopilotStudioCreditsAsync(rows, pending.From, pending.To);
            }
            catch (Exception ex) when (!(ex is AgentCostAuthorisationException))
            {
                pending.DownloadAttempts++;
                if (pending.DownloadAttempts < MaxDownloadAttempts)
                {
                    // The report is still there: fetch it again later rather than request a new one.
                    return await PollLaterAsync(pending, now, null, $"downloading or storing the generated usage report failed "
                        + $"({ex.Message}), attempt {pending.DownloadAttempts} of {MaxDownloadAttempts}");
                }

                await _operations.ClearAsync();
                _logger.LogError(ex, $"Copilot Studio credit import failed: {ex.Message}");
                return await FailAsync(log, $"The Copilot Credit usage report could not be downloaded and stored after "
                    + $"{MaxDownloadAttempts} attempts ({ex.Message}). Nothing was changed; a new report will be requested on a later run.", alreadyLogged: true);
            }

            await _operations.ClearAsync();

            if (slices.RowsOutsideWindow > 0)
            {
                _logger.LogWarning($"Copilot Studio credits: {slices.RowsOutsideWindow:N0} report row(s) were dated outside the requested "
                    + $"{pending.WindowFrom}..{pending.WindowTo} and were not stored.");
            }

            if (storedDays == 0)
            {
                _logger.LogInformation($"Copilot Studio credits: Microsoft's usage report for {pending.WindowFrom}..{pending.WindowTo} "
                    + $"had no rows in that window (read {log.RowsRead:N0}), so nothing stored was changed.");
            }
            else
            {
                _logger.LogInformation($"Copilot Studio credits: read {log.RowsRead:N0} usage report row(s) for {pending.WindowFrom}.."
                    + $"{pending.WindowTo} and stored {log.RowsSaved:N0} per-agent row(s), replacing what was stored for the {storedDays:N0} "
                    + "day(s) the report has; days it has nothing for keep what was stored.");
            }
            await SafeSaveLogAsync(log);
            return new AgentCostImportOutcome(log);
        }

        /// <summary>
        /// Whether asking again later might succeed: a network failure, a timeout or an HTTP error the source did not
        /// classify. A refusal and an unreadable answer are deterministic.
        /// </summary>
        internal static bool IsRetryable(Exception ex) =>
            ex is HttpRequestException || ex is TimeoutException || ex is TaskCanceledException || ex is System.IO.IOException;

        private static TimeSpan ClampDelay(TimeSpan? retryAfter)
        {
            var delay = retryAfter ?? PowerPlatformLicensingCreditSource.DefaultRetryAfter;
            if (delay < MinPollDelay) return MinPollDelay;
            return delay > MaxPollDelay ? MaxPollDelay : delay;
        }

        private static string Day(DateTime day) => PendingCopilotStudioReport.Day(day);

        private static string Shorten(string text)
        {
            var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return single.Length > 300 ? single.Substring(0, 300) : single;
        }

        private AgentCostImportLog NewLog(DateTime from, DateTime to) => new AgentCostImportLog
        {
            ImportName = AgentCostImportNames.CopilotStudioCredits,
            ImportedUtc = _clock.UtcNow,
            WindowFrom = from,
            WindowTo = to,
        };

        private async Task<AgentCostImportOutcome> FailAsync(AgentCostImportLog log, string error, bool authorisation = false, bool configuration = false,
            bool alreadyLogged = false)
        {
            if (!alreadyLogged) _logger.LogError("Copilot Studio credit import failed: " + error);
            log.Error = error;
            await SafeSaveLogAsync(log);
            return new AgentCostImportOutcome(log, isAuthorisationFailure: authorisation, isConfigurationFailure: configuration);
        }

        private async Task SafeSaveLogAsync(AgentCostImportLog log)
        {
            try
            {
                await _store.SaveImportLogAsync(log);
            }
            catch (Exception ex)
            {
                // The log row is a diagnostic. Failing to write it must not turn a successful import into a
                // failed one, nor mask the error it was recording.
                _logger.LogWarning($"Couldn't write the Copilot Studio credit import log row: {ex.Message}");
            }
        }

        /// <summary>
        /// Sums report rows into the slices <c>copilot_studio_credit_daily</c> stores: usage day x environment x agent x
        /// billing feature.
        /// </summary>
        /// <remarks>
        /// The report also splits each slice by channel, knowledge source, tool, model, scenario and harness. The table has
        /// no columns for those, so their rows are summed: the day's total for the agent and feature is exact, only the finer
        /// split is not kept. No slice has a number of people - the report has none - so <c>distinct_users</c> stays null.
        /// </remarks>
        internal sealed class SliceAggregator
        {
            private readonly DateTime _from;
            private readonly DateTime _to;
            private readonly Dictionary<string, Slice> _slices = new Dictionary<string, Slice>(StringComparer.Ordinal);

            public SliceAggregator(DateTime from, DateTime to)
            {
                _from = from.Date;
                _to = to.Date;
            }

            public int RowsOutsideWindow { get; private set; }

            public bool AnyWithoutEnvironmentName => _slices.Values.Any(s => s.EnvironmentName == null && s.EnvironmentId != null);

            public void Add(CopilotStudioReportRow row)
            {
                if (row == null) return;
                if (!row.ConsumptionDate.HasValue)
                {
                    // A Daily report dates every row. One that doesn't cannot be placed on a day, and guessing would put spend
                    // on the wrong day - so the read fails and nothing is replaced.
                    throw new AgentCostIncompleteReadException(
                        "A row of the Copilot Credit usage report has no ConsumptionDate, so it cannot be placed on a day. Nothing was stored.");
                }

                var day = row.ConsumptionDate.Value.Date;
                if (day < _from || day > _to)
                {
                    RowsOutsideWindow++;
                    return;
                }

                var key = Key(day, row.EnvironmentId, row.ResourceId, row.Feature);
                if (!_slices.TryGetValue(key, out var slice))
                {
                    if (_slices.Count >= MaxSlices)
                    {
                        throw new AgentCostIncompleteReadException(
                            $"The Copilot Credit usage report has more than {MaxSlices:N0} agent, environment, feature and day "
                            + "combinations, the importer's safety limit. Nothing was stored.");
                    }

                    slice = new Slice { Day = day, EnvironmentId = row.EnvironmentId, ResourceId = row.ResourceId, Feature = row.Feature };
                    _slices.Add(key, slice);
                }

                slice.BilledCredits += row.BilledCredits;
                slice.NonBilledCredits += row.NonBilledCredits;
                if (row.EnvironmentName != null) slice.EnvironmentName = row.EnvironmentName;
                if (row.ResourceName != null) slice.ResourceName = row.ResourceName;
            }

            public IReadOnlyList<CopilotStudioCreditDaily> ToRows(IReadOnlyDictionary<string, string> environmentNames, DateTime importedUtc)
            {
                var rows = new List<CopilotStudioCreditDaily>(_slices.Count);
                foreach (var slice in _slices.Values)
                {
                    var environmentName = slice.EnvironmentName;
                    if (environmentName == null && slice.EnvironmentId != null && environmentNames != null)
                    {
                        environmentNames.TryGetValue(slice.EnvironmentId, out environmentName);
                    }

                    rows.Add(new CopilotStudioCreditDaily
                    {
                        UsageDate = slice.Day,
                        EnvironmentId = Fit(slice.EnvironmentId, 200),
                        EnvironmentName = Fit(environmentName, 255),
                        AgentId = Fit(slice.ResourceId, 200),
                        AgentName = Fit(slice.ResourceName, 255),
                        Harness = CopilotStudioHarnessClassifier.Classify(slice.Feature),
                        FeatureName = Fit(slice.Feature, 200),
                        BilledCredits = slice.BilledCredits,
                        NonBilledCredits = slice.NonBilledCredits,
                        DistinctUsers = null,
                        // The full values, not the fitted ones: two long ids that share a prefix stay two slices.
                        DimensionHash = AgentCostRowHasher.Hash(
                            slice.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), slice.EnvironmentId, slice.ResourceId, slice.Feature),
                        ImportedUtc = importedUtc,
                    });
                }
                return rows;
            }

            private static string Key(DateTime day, params string[] parts) =>
                day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\u001F"
                + string.Join("\u001F", parts.Select(p => p == null ? "\u0000" : p));

            /// <summary>Within the column's length, so an unexpectedly long value cannot fail the whole save.</summary>
            private static string Fit(string value, int max) => value == null || value.Length <= max ? value : value.Substring(0, max);

            private sealed class Slice
            {
                public DateTime Day;
                public string EnvironmentId;
                public string EnvironmentName;
                public string ResourceId;
                public string ResourceName;
                public string Feature;
                public decimal BilledCredits;
                public decimal NonBilledCredits;
            }
        }

        /// <summary>
        /// Takes a snapshot of the tenant's overall Copilot Credits entitlement - entitled, consumed,
        /// available and overage status.
        ///
        /// Separate from <see cref="ImportConsumptionAsync"/> because it answers a different question ("are we about to
        /// run out?" rather than "where did the spend go?") and because it is cheap: one call, one row. Never
        /// throws, for the same reason as the consumption import.
        /// </summary>
        public async Task<AgentCostImportOutcome> ImportCapacityAsync()
        {
            var log = new AgentCostImportLog
            {
                ImportName = AgentCostImportNames.CopilotStudioCapacity,
                ImportedUtc = _clock.UtcNow,
            };

            try
            {
                var snapshot = await _source.GetCapacityAsync();
                if (snapshot == null)
                {
                    // Not an error: a tenant with no Copilot Studio entitlement legitimately has nothing to
                    // report. Recorded as zero rows so it can be told apart from a failure.
                    _logger.LogInformation("Copilot Studio credit entitlement: the API returned no entitlement for this tenant.");
                }
                else
                {
                    await _store.SaveCapacitySnapshotAsync(new CopilotStudioCreditCapacity
                    {
                        SnapshotUtc = _clock.UtcNow,
                        ConsumptionAsOf = snapshot.ConsumedLastUpdatedOn,
                        Entitled = snapshot.Entitled,
                        Consumed = snapshot.Consumed,
                        ConsumptionType = snapshot.ConsumptionType,
                        Allocated = snapshot.Allocated,
                        Available = snapshot.Available,
                        PayAsYouGoConsumed = snapshot.PayAsYouGoConsumed,
                        Status = snapshot.Status,
                    });

                    log.RowsRead = 1;
                    log.RowsSaved = 1;

                    _logger.LogInformation($"Copilot Studio credit entitlement: consumed {snapshot.Consumed} of "
                        + $"{snapshot.Entitled} ({snapshot.Status}).");
                }
            }
            catch (AgentCostAuthorisationException ex)
            {
                log.Error = ex.Message;
                _logger.LogError(ex, "Copilot Studio credit entitlement read failed: " + ex.Message);
                await SafeSaveLogAsync(log);
                return new AgentCostImportOutcome(log, isAuthorisationFailure: true);
            }
            catch (Exception ex)
            {
                log.Error = ex.Message;
                _logger.LogError(ex, $"Copilot Studio credit entitlement read failed: {ex.Message}. "
                    + "No other import is affected; this one will be retried on the next cycle.");
            }

            await SafeSaveLogAsync(log);
            return new AgentCostImportOutcome(log);
        }
    }
}
