using System;

namespace App.ControlPanel.Engine
{
    /// <summary>
    /// Plain-English advice for a database-upgrade failure whose raw error does not say what to do.
    /// </summary>
    /// <remarks>
    /// The conversation-content upgrade (<c>202612041500001_AddCopilotConversationContent</c>) has to take a brief
    /// schema lock on <c>dbo.copilot_interactions</c> and on <c>dbo.copilot_interaction_user_watermarks</c> to link its
    /// tables to them, and gives up after 30 seconds rather than queue every reader behind either. It then raises a
    /// message containing <see cref="InteractionsLockTimeoutMarker"/>, followed by SQL Server's own 1222 / 1750 errors.
    /// RAISERROR with text reports error number 50000, so the marker in the message is the only reliable signal: never
    /// classify this failure by number.
    /// </remarks>
    public static class MigrationFailureAdvice
    {
        public const string InteractionsLockTimeoutMarker = "[51150]";

        public const string InteractionsLockTimeoutAdvice =
            "The database upgrade could not get a brief lock on dbo.copilot_interactions or " +
            "dbo.copilot_interaction_user_watermarks within 30 seconds, because a running import or a long query (for " +
            "example a Power BI refresh or an export) kept the table busy. Stop the Office 365 importer WebJob, let long " +
            "queries finish, then run the upgrade again. Nothing is lost: everything already created is kept, and the " +
            "re-run carries on from where this one stopped.";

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
        public static string For(string failureText) =>
            failureText != null && failureText.IndexOf(InteractionsLockTimeoutMarker, StringComparison.Ordinal) >= 0
                ? InteractionsLockTimeoutAdvice
                : null;
    }
}
