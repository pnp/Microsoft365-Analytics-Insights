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
    /// It never says how far content is complete: it runs before the import has read anything, so only a completed capture
    /// pass does (<see cref="ConversationContentCapture.RecordPassAsync"/>).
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
            long bodies = 0, summaries = 0, gaps = 0, audit = 0;
            bool contentRemaining = false, auditRemaining = false;
            string expiryFailure = null;
            try
            {
                do
                {
                    var batch = await ConversationContentStore.ExpireContentBatchAsync(connectionString, settings.RetentionDays,
                        cancellationToken: cancellationToken);
                    bodies += batch.BodiesDeleted;
                    summaries += batch.SummariesDeleted;
                    gaps += batch.GapsDeleted;
                    contentRemaining = batch.MoreRemaining;
                } while (contentRemaining && clock.Elapsed < deadline && !cancellationToken.IsCancellationRequested);

                if (settings.AuditRetentionDays > 0)
                {
                    // At least one audit batch a cycle, even when content expiry used the whole budget.
                    do
                    {
                        var batch = await ConversationContentStore.ExpireAccessAuditBatchAsync(connectionString, settings.AuditRetentionDays,
                            cancellationToken: cancellationToken);
                        audit += batch.Deleted;
                        auditRemaining = batch.MoreRemaining;
                    } while (auditRemaining && clock.Elapsed < deadline && !cancellationToken.IsCancellationRequested);
                }
            }
            catch (Exception ex)
            {
                expiryFailure = ConversationContentStore.Classify(ex);
            }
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
                $"expiry deleted {bodies} bodies, {summaries} summaries, {gaps} gap record(s) and {audit} audit row(s) in {expiryElapsed.TotalSeconds:N1}s " +
                $"of a {deadline.TotalSeconds:N0}s {budgetKind} budget" +
                (contentRemaining || auditRemaining ? " and stopped at its time budget with more to delete" : "") +
                (expiryFailure != null ? $", then failed ({expiryFailure})" : "") + ".";
            if (status != null)
            {
                line += $" Content overdue by {status.ContentOverdueHours} h, access audit by {status.AuditOverdueHours} h; " +
                    $"{status.FailedBodies} bodies and {status.FailedSummaries} summaries not captured" +
                    (status.LastCaptureFailureUtc != null ? $" (last failure {status.LastCaptureFailureUtc:u})" : "") + ".";
            }

            var behind = expiryFailure != null || (status != null &&
                (status.ContentOverdueHours >= OverdueWarningHours || status.AuditOverdueHours >= OverdueWarningHours));
            if (behind) logger.LogWarning(line);
            else logger.LogInformation(line);
        }
    }
}
