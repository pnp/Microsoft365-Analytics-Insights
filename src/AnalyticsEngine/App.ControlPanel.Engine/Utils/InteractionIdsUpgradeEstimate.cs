using Common.Entities.Migrations;
using DataUtils.Sql;
using Microsoft.Data.SqlClient;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace App.ControlPanel.Engine
{
    /// <summary>
    /// What the 64-bit interaction ID upgrade (<see cref="WidenCopilotInteractionIds"/>) will need on this database, read
    /// before the installer pauses or stops anything. It is the one upgrade whose length grows with the number of Copilot
    /// interactions, and the site is stopped for all of it.
    /// </summary>
    internal sealed class InteractionIdsUpgradeEstimate
    {
        /// <summary>
        /// Microsoft Graph retries a change notification for up to 4 hours, then drops it for good
        /// (https://learn.microsoft.com/graph/change-notifications-delivery-webhooks). The site receives the one that says a
        /// Teams call has ended, and the call is imported from nothing else.
        /// </summary>
        internal const int LongestOutageForCallsMinutes = 4 * 60;

        public string Text { get; set; }
        /// <summary>The longest the upgrade should take; null when the server doesn't say how fast it can write its log.</summary>
        public int? MinutesTo { get; set; }
        public bool TooFull { get; set; }
        public long Interactions { get; set; }
        public bool Resuming { get; set; }
        /// <summary>What the upgrade would refuse to change, and what to do about it; null when there is nothing in the way.</summary>
        public string Problem { get; set; }

        // The upgrade's own checks, so it can't refuse later for a reason that was already there. A database several releases
        // behind may not have all of the tables yet; the migrations in between create them the way the upgrade expects.
        private const string Check_Sql = @"SET NOCOUNT ON;
DECLARE @target sysname = N'bigint', @problem nvarchar(1500),
 @resuming bit = CASE WHEN OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL THEN 0 ELSE 1 END;
" + WidenCopilotInteractionIds.Columns_Sql + @"
IF @resuming = 0 AND NOT EXISTS (SELECT 1 FROM @columns WHERE ISNULL(type_name, N'') <> @target)
 RETURN;
IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
 SET @problem = N'the account that upgrades the database needs CONTROL on it. Make it a member of db_owner.';
-- Earlier migrations will create the missing tables with int IDs. Include them in the permission check.
IF @resuming = 0
 UPDATE @columns SET type_name = N'int' WHERE object_id IS NULL AND OBJECT_ID(table_name, N'U') IS NULL;
" + WidenCopilotInteractionIds.Problems_Sql;

        private const string Read_Sql = Check_Sql + @"
IF @resuming = 1 OR @problem IS NOT NULL
BEGIN
 SELECT @resuming, @problem;
 RETURN;
END;
" + WidenCopilotInteractionIds.Estimate_Sql + @"
IF @rows IS NULL RETURN;
SELECT @resuming, @problem, @estimate, @minutes_to, @too_full, ISNULL(@rows, 0);";

        /// <summary>On a retry, recheck permissions but never block recovery on space or time estimates for a full run.</summary>
        public static async Task<InteractionIdsUpgradeEstimate> ReadAsync(string connectionString, CancellationToken cancellationToken)
        {
            // Match the migration session: changing execution context can conflict with another MARS batch.
            var target = new SqlConnectionStringBuilder(connectionString) { MultipleActiveResultSets = false };
            using (var connection = AzureSqlTokenAuth.CreateConnection(target.ConnectionString, cancellationToken))
            {
                await connection.OpenAsync(cancellationToken);
                return await ReadAsync(connection, cancellationToken);
            }
        }

        internal static async Task<InteractionIdsUpgradeEstimate> ReadAsync(SqlConnection connection, CancellationToken cancellationToken)
        {
            using (var estimate = new SqlCommand(Read_Sql, connection))
            using (var reader = await estimate.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken)) return null;
                var result = new InteractionIdsUpgradeEstimate
                {
                    Resuming = reader.GetBoolean(0),
                    Problem = reader.IsDBNull(1) ? null : reader.GetString(1)
                };
                if (!result.Resuming && result.Problem == null)
                {
                    result.Text = reader.GetString(2);
                    result.MinutesTo = reader.IsDBNull(3) ? (int?)null : reader.GetInt32(3);
                    result.TooFull = reader.GetBoolean(4);
                    result.Interactions = reader.GetInt64(5);
                }
                return result;
            }
        }

        private bool CouldLoseCalls => MinutesTo > LongestOutageForCallsMinutes;

        private const string InTheWay = "Something in this database stops this release's database upgrade. ";

        private const string DatabaseTooFull = "The database is too full for this release's database upgrade. ";

        private const string MakeRoom = " Raise the database's maximum size, then run the installer again. On Azure SQL that can need a higher tier: " +
            "Basic can't go above 2 GB.";

        private const string CallsRisk = "This release's database upgrade could take more than 4 hours, and the site is stopped while it runs. Teams calls " +
            "that end during a longer stop can be lost for good, because Microsoft Graph gives up on a call notification after 4 hours. ";

        private const string CallsWayRound = " Either scale the database up for the upgrade and run the installer again, or have a DBA run this release's " +
            "manual SQL scripts first, with the WebJobs stopped and the App Service left running, and then run the installer.";

        private string WhatToDo => "What is in the way: " + Problem + " Then run the installer again.";

        private const string Unfinished = "An earlier run started the 64-bit Copilot interaction ID upgrade. Copilot interaction writes may still be blocked. Leave the write guards in place. ";

        /// <summary>Why the upgrade must not start now, or null when it can.</summary>
        public string Refusal(bool importsCalls)
        {
            var nothingDone = "This run has not paused or stopped anything or changed the database. " + (Resuming ? Unfinished : "");
            if (Problem != null) return InTheWay + nothingDone + WhatToDo;
            if (TooFull) return DatabaseTooFull + nothingDone + Text + MakeRoom;
            if (importsCalls && CouldLoseCalls) return CallsRisk + nothingDone + Text + CallsWayRound;
            return null;
        }

        /// <summary>
        /// What to say when calls are imported and the server doesn't say how fast it is, so nobody can tell whether the
        /// upgrade is long enough to lose any. Null for a database so small that it can't be: the slowest Azure SQL tier takes
        /// about 66 minutes for a million interactions.
        /// </summary>
        public string UnknownLengthWarning(bool importsCalls) => importsCalls && MinutesTo == null && Interactions >= 1000000
            ? "This server doesn't say how fast it can write its transaction log, so the installer can't tell how long the database upgrade will take. " +
                "The site is stopped while it runs, and Teams calls that end during a stop of more than 4 hours can be lost for good. Time the upgrade on " +
                "a copy of the database first. If it takes longer than that," + CallsWayRound.Substring(" Either".Length)
            : null;

        /// <summary>
        /// The same refusal when the upgrade is already running: for an installer from before this check, which has stopped the
        /// site by then and starts it again when the upgrade fails, and for one that could not make the check.
        /// </summary>
        public string RefusalForOlderInstaller(bool importsCalls)
        {
            var nothingDone = Resuming ? "This run stopped before making further changes. " + Unfinished
                : "This run has stopped, and the database has not been changed. ";
            if (Problem != null) return InTheWay + nothingDone + WhatToDo;
            if (TooFull) return DatabaseTooFull + nothingDone + Text + MakeRoom;
            if (importsCalls && CouldLoseCalls)
                return CallsRisk + nothingDone + Text + CallsWayRound + " If the installer you used is from an older release, or you are also turning off " +
                    "the import of Teams calls, use the installer from this release: it checks this before it stops the site, and goes by the configuration " +
                    "you are installing.";
            return null;
        }
    }
}
