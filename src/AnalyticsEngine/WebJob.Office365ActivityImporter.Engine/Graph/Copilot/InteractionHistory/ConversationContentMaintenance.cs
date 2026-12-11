using Common.Entities.Config;
using Common.Entities.ConversationContent;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory
{
    /// <summary>
    /// The once-a-cycle housekeeping for Copilot conversation content: records the configured policy, deletes content past
    /// its retention period and access-audit rows past theirs, in small batches inside a time budget, and logs where things
    /// stand.
    /// </summary>
    /// <remarks>
    /// Runs outside every import gate, so content still expires, and a switch-off is still recorded, when the Copilot
    /// interaction import is disabled or failing. Never throws, and never logs content or a SQL error message.
    /// It never records how far everyone in scope has been read: it runs before the import has read anything, so only a
    /// completed capture pass does (<see cref="ConversationContentCapture.RecordPassAsync"/>).
    /// </remarks>
    public static class ConversationContentMaintenance
    {
        /// <summary>When the oldest content is this far past its retention period, the status line becomes a warning.</summary>
        internal const int OverdueWarningHours = 24;

        /// <summary>Logged, when a switch is on, while the database has no governed store or its upgrade is not recorded.</summary>
        internal const string NotUpgradedWarning = "Copilot conversation content: switched on in settings, but the database has not been upgraded to a " +
            "version with the conversation_content schema, or that upgrade has not finished. Run the database upgrade.";

        /// <summary>Started when this process's previous expiry started, so its elapsed time sizes the next automatic budget.
        /// A run that stops before expiry leaves it alone, so the next budget also covers the cycle that deleted nothing.</summary>
        private static Stopwatch _sincePreviousExpiry;

        public static async Task RunAsync(AppConfig appConfig, ILogger logger, CancellationToken cancellationToken = default(CancellationToken))
        {
            var settings = appConfig?.ConversationContent;
            var connectionString = appConfig?.ConnectionStrings?.DatabaseConnectionString;
            if (settings == null || string.IsNullOrWhiteSpace(connectionString)) return;
            var anyOn = settings.FullCaptureEnabled || settings.SummariesEnabled;

            foreach (var name in settings.InvalidSettings)
                logger.LogWarning($"Copilot conversation content: the setting {name} is not valid and its default is used instead.");

            try
            {
                // Summaries are recorded as on only when their model is configured, so a period without summaries is never
                // presented as summarised.
                var summariesOn = settings.SummariesEnabled && settings.SummaryModelConfigured;
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    // Nothing is recorded until the upgrade is. Capture waits for it too, so a switch-on recorded earlier would
                    // date the start of capture before the first message actually kept, and that period would read as kept.
                    if (!await ConversationContentStore.IsInstalledAsync(connectionString, timeout.Token))
                    {
                        if (anyOn) logger.LogWarning(NotUpgradedWarning);
                        return;
                    }
                    await ConversationContentStore.RecordCaptureStateAsync(connectionString, settings.FullCaptureEnabled, summariesOn,
                        settings.RetentionDays, settings.SummaryDeployment, settings.AuditRetentionDays, timeout.Token);
                }
            }
            catch (Exception ex)
            {
                var number = ConversationContentStore.SqlErrorNumber(ex);
                if (number == ConversationContentStore.ProcedureMissing)
                {
                    if (anyOn) logger.LogWarning(NotUpgradedWarning);
                    return;
                }
                var message = $"Copilot conversation content: the capture policy could not be recorded and expired content was not deleted " +
                    $"this cycle ({ConversationContentStore.Classify(ex)}).";
                if (number == ConversationContentStore.StateNotAuthorised) message += " " + ConversationContentCapture.ServiceRoleAdvice;
                if (anyOn) logger.LogWarning(message);
                else logger.LogInformation(message);
                return;
            }

            var clock = Stopwatch.StartNew();
            var sincePrevious = Interlocked.Exchange(ref _sincePreviousExpiry, clock)?.Elapsed;
            var deadline = ConversationContentSettings.ExpiryBudget(settings.ExpiryBudgetSeconds, sincePrevious);
            var budgetKind = settings.ExpiryBudgetSeconds.HasValue ? "fixed" : "automatic";
            var expiry = await ExpireAsync(
                token => ConversationContentStore.ExpireContentBatchAsync(connectionString, settings.RetentionDays, cancellationToken: token),
                settings.AuditRetentionDays > 0
                    ? token => ConversationContentStore.ExpireAccessAuditBatchAsync(connectionString, settings.AuditRetentionDays, cancellationToken: token)
                    : (Func<CancellationToken, Task<ConversationAuditExpiryBatch>>)null,
                clock, deadline, cancellationToken);
            var expiryElapsed = clock.Elapsed;

            ConversationContentStatus status = null;
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    status = await ConversationContentStore.GetStatusAsync(connectionString, cancellationToken: timeout.Token);
                }
            }
            catch (Exception)
            {
                // The line below says what it can without the status.
            }

            var line = $"Copilot conversation content: full capture {(settings.FullCaptureEnabled ? "on" : "off")}" +
                (status?.FullCaptureSinceUtc != null ? $" since {status.FullCaptureSinceUtc:u}" : "") +
                $", summaries {(settings.SummariesEnabled && settings.SummaryModelConfigured ? "on" : "off")}" +
                (status?.SummariesSinceUtc != null ? $" since {status.SummariesSinceUtc:u}" : "") +
                $", retention {settings.RetentionDays} day(s), access audit kept {(settings.AuditRetentionDays == 0 ? "for ever" : settings.AuditRetentionDays + " day(s)")}; " +
                $"expiry deleted {expiry.Bodies} bodies, {expiry.Summaries} summaries, {expiry.Gaps} gap record(s) and {expiry.Audit} audit row(s) " +
                $"in {expiryElapsed.TotalSeconds:N1}s of a {deadline.TotalSeconds:N0}s {budgetKind} budget" +
                expiry.StopText +
                (expiry.Failed ? ", then " + expiry.FailureText : "") + ".";
            if (status != null)
            {
                line += $" Content overdue by {status.ContentOverdueHours} h, access audit by {status.AuditOverdueHours} h; " +
                    $"{status.FailedBodies} bodies and {status.FailedSummaries} summaries not captured" +
                    (status.LastCaptureFailureUtc != null ? $" (last failure {status.LastCaptureFailureUtc:u})" : "") + ".";
            }

            var behind = expiry.Failed || (status != null &&
                (status.ContentOverdueHours >= OverdueWarningHours || status.AuditOverdueHours >= OverdueWarningHours));
            if (behind) logger.LogWarning(line);
            else logger.LogInformation(line);
        }

        /// <summary>
        /// Deletes expired content, then expired access-audit rows, oldest first, in batches until <paramref name="deadline"/>.
        /// Each has its own failure handling, so content that can't be expired never stops the audit from expiring, nor the
        /// other way round. <paramref name="expireAudit"/> is null when the audit is kept for ever.
        /// </summary>
        /// <remarks>
        /// The deadline is checked after each batch, and unless the audit is kept for ever, the budget never skips its first
        /// batch: it is tried even when content used the whole budget, and can still fail like any other. So a run can overrun
        /// its budget by at most one content batch and one audit batch. Each batch's command times out after 300 s; opening
        /// its connection, and signing in, come before that and are not counted.
        /// The line reports the budget only when the deadline ended a loop, and a failure as the failure. A shutdown noticed
        /// between batches, with more to delete, is reported as a shutdown; a batch the shutdown cancels is reported as that
        /// part's failure.
        /// </remarks>
        internal static async Task<ExpiryOutcome> ExpireAsync(Func<CancellationToken, Task<ConversationContentExpiryBatch>> expireContent,
            Func<CancellationToken, Task<ConversationAuditExpiryBatch>> expireAudit, Stopwatch clock, TimeSpan deadline,
            CancellationToken cancellationToken)
        {
            var outcome = new ExpiryOutcome();
            try
            {
                do
                {
                    var batch = await expireContent(cancellationToken);
                    outcome.Bodies += batch.BodiesDeleted;
                    outcome.Summaries += batch.SummariesDeleted;
                    outcome.Gaps += batch.GapsDeleted;
                    outcome.ContentRemaining = batch.MoreRemaining;
                } while (outcome.ContentRemaining && clock.Elapsed < deadline && !cancellationToken.IsCancellationRequested);
                if (outcome.ContentRemaining)
                {
                    if (cancellationToken.IsCancellationRequested) outcome.StoppedByShutdown = true;
                    else outcome.ContentStoppedAtBudget = true;
                }
            }
            catch (Exception ex)
            {
                outcome.ContentFailure = ConversationContentStore.Classify(ex);
            }

            if (expireAudit == null) return outcome;
            try
            {
                do
                {
                    var batch = await expireAudit(cancellationToken);
                    outcome.Audit += batch.Deleted;
                    outcome.AuditRemaining = batch.MoreRemaining;
                } while (outcome.AuditRemaining && clock.Elapsed < deadline && !cancellationToken.IsCancellationRequested);
                if (outcome.AuditRemaining)
                {
                    if (cancellationToken.IsCancellationRequested) outcome.StoppedByShutdown = true;
                    else outcome.AuditStoppedAtBudget = true;
                }
            }
            catch (Exception ex)
            {
                outcome.AuditFailure = ConversationContentStore.Classify(ex);
            }
            return outcome;
        }

        /// <summary>What one cycle's expiry deleted, and how each part failed, as a fixed classification.</summary>
        internal sealed class ExpiryOutcome
        {
            public long Bodies, Summaries, Gaps, Audit;
            public bool ContentRemaining, AuditRemaining;
            /// <summary>That part's loop ended because the deadline passed while it had more to delete: not after a failure or a shutdown.</summary>
            public bool ContentStoppedAtBudget, AuditStoppedAtBudget;
            /// <summary>Cancellation, which is the importer shutting down, was noticed between batches while that part had more to
            /// delete. A batch it cancels is that part's failure instead.</summary>
            public bool StoppedByShutdown;
            public string ContentFailure, AuditFailure;

            public bool Failed => ContentFailure != null || AuditFailure != null;

            /// <summary>The maintenance line's clause saying why expiry stopped with more to delete; empty when it didn't.</summary>
            public string StopText =>
                StoppedByShutdown ? " and stopped because the importer is shutting down, with more to delete"
                : ContentStoppedAtBudget || AuditStoppedAtBudget ? " and stopped at its time budget with more to delete"
                : "";

            public string FailureText =>
                ContentFailure != null && AuditFailure != null
                    ? $"content expiry failed ({ContentFailure}) and access audit expiry failed ({AuditFailure})"
                    : ContentFailure != null ? $"content expiry failed ({ContentFailure})"
                    : AuditFailure != null ? $"access audit expiry failed ({AuditFailure})"
                    : null;
        }
    }
}
