using System;

namespace App.ControlPanel.Engine
{
    /// <summary>
    /// Plain-English advice for a database-upgrade failure whose raw error does not say what to do.
    /// </summary>
    /// <remarks>
    /// The conversation-content upgrade (<c>202612041500001_AddCopilotConversationContent</c>) has to take a brief
    /// schema lock on <c>dbo.copilot_interactions</c> and on <c>dbo.copilot_interaction_user_watermarks</c> to link its
    /// tables to them. In each attempt, each of its lock requests waits at most a second (none at all in the first 10
    /// seconds). Its catalog check for the keys still missing sets no lock time-out of its own: the first check uses the
    /// session's (none by default) and the checks after a failed attempt wait without limit, so another session's
    /// unfinished schema change, such as a second upgrade, can hold it up. Other queries on a table queue behind a
    /// request while it waits and, once it has the lock, until that transaction commits or rolls back: the two keys to
    /// <c>dbo.copilot_interactions</c> commit together, before the key to the watermarks is tried.
    /// It retries a lock time-out, a deadlock or error 1750, and its 30-second budget is checked only after one of those:
    /// past it, it raises a message containing <see cref="InteractionsLockTimeoutMarker"/>, followed by SQL
    /// Server's own errors. Those say why: usually a lock time-out (1222 with 1750), but a key that cannot be created
    /// (for example 1785 with 1750) ends the same way, so the advice tells the reader to check them rather than assume a
    /// lock. RAISERROR with text reports error number 50000, so the marker in the message is the only reliable signal:
    /// never classify this failure by number.
    /// The 64-bit interaction ID upgrade (<see cref="WideInteractionIdsMigration"/>) rewrites large tables, so it is the
    /// migration most likely to stop on a full log or a size limit. Those errors do not name it, so it is recognised by the
    /// installer's own outcome line.
    /// </remarks>
    public static class MigrationFailureAdvice
    {
        public const string InteractionsLockTimeoutMarker = "[51150]";

        public const string InteractionsLockTimeoutAdvice =
            "The database upgrade stopped at the step that links the conversation-content tables to " +
            "dbo.copilot_interactions and dbo.copilot_interaction_user_watermarks: it did not finish within its 30-second " +
            "retry window. SQL Server's errors after the [51150] line say why. If they show lock contention (Lock request " +
            "time out period exceeded, or a deadlock), a running import or a long query (for example a Power BI refresh or " +
            "an export) kept a table busy. Stop the Office 365 importer WebJob, let long queries finish, then run the " +
            "upgrade again. If they show anything else, fix that first, then run the upgrade again. Nothing is lost: " +
            "everything already created is kept, and the re-run carries on from where this one stopped.";

        public const string WideInteractionIdsMigration = Common.Entities.Migrations.WidenCopilotInteractionIds.MigrationId;

        public const string WideInteractionIdsAdvice =
            "The database upgrade stopped while changing the Copilot interaction IDs to 64-bit. Fix the SQL Server error it " +
            "reported, then run the upgrade again: it carries on from where it stopped. For a full transaction log or a " +
            "database at its size limit, make room for the index rebuilds first. Copilot interaction writes may be blocked " +
            "until the upgrade finishes.";

        private const string WideInteractionIdsPermissionAdvice =
            "SQL Server denied a permission (229) during the 64-bit Copilot interaction ID upgrade. Check the effective SQL " +
            "permissions of the deployment identity, not the App Service identity. Database CONTROL alone does not override " +
            "the conversation_content schema DENY. Leave the DENY and any write guards in place. Have a DBA review the " +
            "reported permission and resume with the corrected installer or matching manual script as dbo. Copilot " +
            "interaction writes may be blocked until the upgrade finishes.";

        /// <summary>The line the installer logs when <paramref name="migration"/> fails, up to its elapsed time.</summary>
        internal static string FailedOutcome(string migration) => $"MigrationOutcome: migration={migration} stage=apply outcome=Failed";

        /// <summary>Advice for <paramref name="error"/> or any of its inner exceptions; null when none applies.</summary>
        public static string For(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException)
            {
                var advice = For(current.Message);
                if (advice != null) return advice;

                if (current is AggregateException aggregate)
                {
                    foreach (var inner in aggregate.InnerExceptions)
                    {
                        advice = For(inner);
                        if (advice != null) return advice;
                    }
                }
            }
            return null;
        }

        /// <summary>Advice for a failure's text (an exception message or a process's captured output); null when none
        /// applies.</summary>
        public static string For(string failureText)
        {
            if (failureText == null) return null;
            if (failureText.IndexOf(InteractionsLockTimeoutMarker, StringComparison.Ordinal) >= 0) return InteractionsLockTimeoutAdvice;
            var start = failureText.IndexOf(FailedOutcome(WideInteractionIdsMigration), StringComparison.Ordinal);
            if (start < 0) return null;
            // A child process can report several migrations. Only use the error on this outcome line.
            var end = failureText.IndexOfAny(new[] { '\r', '\n' }, start);
            return failureText.IndexOf(" sqlError=229.", start, (end < 0 ? failureText.Length : end) - start, StringComparison.Ordinal) >= 0
                ? WideInteractionIdsPermissionAdvice
                : WideInteractionIdsAdvice;
        }
    }
}
