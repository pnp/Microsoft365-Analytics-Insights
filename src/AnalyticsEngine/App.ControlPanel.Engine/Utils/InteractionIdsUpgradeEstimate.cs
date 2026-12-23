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

        /// <summary>Null when the upgrade has nothing to do, or was started before: that run has to be finished whatever it takes.</summary>
        public static async Task<InteractionIdsUpgradeEstimate> ReadAsync(string connectionString, CancellationToken cancellationToken)
        {
            using (var connection = AzureSqlTokenAuth.CreateConnection(connectionString, cancellationToken))
            {
                await connection.OpenAsync(cancellationToken);
                using (var pending = new SqlCommand(@"SELECT COUNT(*) FROM sys.columns
WHERE object_id = OBJECT_ID(N'dbo.copilot_interactions', N'U') AND name = N'id' AND user_type_id = TYPE_ID(N'int') AND OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL;", connection))
                    if ((int)await pending.ExecuteScalarAsync(cancellationToken) == 0) return null;

                using (var estimate = new SqlCommand("SET NOCOUNT ON;\n" + WidenCopilotInteractionIds.Estimate_Sql + "SELECT @estimate, @minutes_to, @too_full;", connection))
                using (var reader = await estimate.ExecuteReaderAsync(cancellationToken))
                {
                    await reader.ReadAsync(cancellationToken);
                    return new InteractionIdsUpgradeEstimate
                    {
                        Text = reader.GetString(0),
                        MinutesTo = reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1),
                        TooFull = reader.GetBoolean(2)
                    };
                }
            }
        }

        /// <summary>Why the upgrade must not start now, or null when it can.</summary>
        public string Refusal(bool importsCalls)
        {
            if (TooFull)
                return "The database is too full for this release's database upgrade, so nothing has been paused, stopped or changed. " + Text +
                    " Raise the database's maximum size, then run the installer again. On Azure SQL that can need a higher tier: Basic can't go above 2 GB.";

            if (importsCalls && MinutesTo > LongestOutageForCallsMinutes)
                return "This release's database upgrade could take more than 4 hours, and the site is stopped while it runs. Teams calls that end " +
                    "during a longer stop can be lost for good, because Microsoft Graph gives up on a call notification after 4 hours. So nothing has " +
                    "been paused, stopped or changed. " + Text + " Either scale the database up for the upgrade and run the installer again, or have a DBA " +
                    "run this release's manual SQL scripts first, with the WebJobs stopped and the App Service left running, and then run the installer.";

            return null;
        }
    }
}
