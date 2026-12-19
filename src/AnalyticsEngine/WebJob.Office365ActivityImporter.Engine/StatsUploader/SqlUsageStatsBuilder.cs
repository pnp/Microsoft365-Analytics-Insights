using Common.Entities;
using Common.Entities.Config;
using Common.Entities.Installer;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Core.Metadata.Edm;
using System.Data.Entity.Infrastructure;
using System.Linq;
using System.Threading.Tasks;
using UsageReporting;

namespace WebJob.Office365ActivityImporter.Engine.StatsUploader
{
    /// <summary>
    /// Stats builder for SQL 
    /// </summary>
    public class SqlUsageStatsBuilder : BaseUsageStatsBuilder
    {
        private readonly AnalyticsEntitiesContext _db;
        private readonly IAnonAdoptionStatsProvider _adoptionStatsProvider;

        public SqlUsageStatsBuilder(AnalyticsEntitiesContext db, ILogger logger, Guid tenantId)
            : this(db, logger, tenantId, null)
        {
        }

        /// <param name="adoptionStatsProvider">
        /// Optional. Null keeps the payload to the deployment stats it has always carried.
        /// </param>
        public SqlUsageStatsBuilder(
            AnalyticsEntitiesContext db, ILogger logger, Guid tenantId, IAnonAdoptionStatsProvider adoptionStatsProvider)
            : base(logger, tenantId)
        {
            _db = db;
            _adoptionStatsProvider = adoptionStatsProvider;
        }

        /// <summary>
        /// The configuration the installer saved last, which decides among other things whether usage reports may be sent.
        /// </summary>
        public override async Task<BaseSolutionInstallConfig> GetLastAppliedSolutionConfig()
        {
            var latestConfig = await _db.ConfigStates.LatestSavedFirst().Select(c => c.ConfigJson).FirstOrDefaultAsync();
            if (!string.IsNullOrEmpty(latestConfig))
            {
                try
                {
                    return JsonConvert.DeserializeObject<BaseSolutionInstallConfig>(latestConfig);
                }
                catch (JsonReaderException)
                {
                    // Ignore
                }
            }
            return null;
        }

        /// <summary>
        /// Build stats
        /// </summary>
        public override async Task<AnonUsageStatsModel> LoadUsageStatsModel(BaseSolutionInstallConfig lastSettings)
        {
            // The previous report is the install's own memory: it carries the anonymous client id
            // forward (so this install stays one client across reports), and the last adoption block
            // (so the daily payload still describes adoption on the six days a week the analysis does
            // not run).
            var previous = await LoadPreviousReport();

            var stats = AnonUsageStatsModelLoader.Load(_tenantId, lastSettings, previous?.AnonClientId);
            LogClientIdentity(stats, previous);

            stats.TableStats = await GetStatsFromSql();
            stats.DataPointsFromAITotal = await _db.TeamChannelStats.Where(s => s.SentimentScore.HasValue).CountAsync();
            stats.BuildVersionLabel = Common.Entities.BuildConstants.BuildLabel;
            stats.Adoption = await LoadAdoptionStats(lastSettings, previous);
            return stats;
        }

        /// <summary>
        /// The freshly computed adoption block, or the last one we stored.
        /// </summary>
        /// <remarks>
        /// Re-sending the stored block keeps every payload self-describing, which matters because the
        /// server's merge would otherwise leave a reader unable to tell a genuinely unchanged figure
        /// from one the client simply stopped sending. The block keeps its ORIGINAL
        /// <see cref="AnonAdoptionStats.GeneratedUtc"/>, so a consumer can see it is up to a week old
        /// and de-duplicate the history container on it.
        /// </remarks>
        private async Task<AnonAdoptionStats> LoadAdoptionStats(
            BaseSolutionInstallConfig lastSettings, AnonUsageStatsModel previous)
        {
            if (_adoptionStatsProvider == null) return null;

            var fresh = await _adoptionStatsProvider.GetAdoptionStats(lastSettings);
            if (fresh != null) return fresh;

            var cached = previous?.Adoption;
            if (cached != null)
            {
                _logger?.LogInformation(
                    $"{UsageStatsManager.LOG_PREFIX}re-sending the adoption metrics computed {cached.GeneratedUtc} "
                    + "(they are recalculated weekly, not daily).");
            }

            return cached;
        }

        /// <summary>
        /// Logs the anonymous client id so an operator can find it in their own Application Insights.
        /// </summary>
        /// <remarks>
        /// This is the only way a customer who WANTS to be identified can tell us which anonymous
        /// record is theirs - the id is random by design and we have no way to work it out. See
        /// <see cref="AnonUsageStatsModelLoader.ResolveAnonClientId"/>.
        /// </remarks>
        private void LogClientIdentity(AnonUsageStatsModel stats, AnonUsageStatsModel previous)
        {
            if (_logger == null) return;

            var previousId = previous?.AnonClientId;
            var rotated = !string.IsNullOrEmpty(previousId)
                          && !string.Equals(previousId, stats.AnonClientId, StringComparison.OrdinalIgnoreCase);

            if (rotated)
            {
                // Worth calling out: from the service's point of view this install becomes a brand new
                // client, which would otherwise look like a fault rather than a deliberate one-off.
                _logger.LogInformation(
                    $"{UsageStatsManager.LOG_PREFIX}this install's anonymous telemetry id has been replaced with a new "
                    + "random one, because the previous id was derived from the tenant id and could be traced back to "
                    + "this tenant. Reporting history before now belongs to the old id.");
            }

            _logger.LogInformation(
                $"{UsageStatsManager.LOG_PREFIX}anonymous telemetry client id for this install is "
                + $"'{stats.AnonClientId}'. It is random and contains nothing about this tenant. Quote it to the "
                + "project team if you would like your reports associated with your organisation.");
        }

        /// <summary>The most recent report this install stored, or null if it has never uploaded one.</summary>
        private async Task<AnonUsageStatsModel> LoadPreviousReport()
        {
            try
            {
                var latest = await _db.TelemetryReports
                    .OrderByDescending(r => r.ReportSubmitted)
                    .Take(1)
                    .ToListAsync();

                if (latest.Count != 1 || string.IsNullOrEmpty(latest[0].Report)) return null;

                return JsonConvert.DeserializeObject<AnonUsageStatsModel>(latest[0].Report);
            }
            catch (JsonException ex)
            {
                // An unreadable stored report must not stop a new one being built. The consequence is
                // a new client id, which is the same outcome as a first-ever report.
                _logger?.LogWarning(
                    $"{UsageStatsManager.LOG_PREFIX}could not read the last stored telemetry report ({ex.Message}); "
                    + "continuing with a new anonymous client id.");
                return null;
            }
        }

        private async Task<List<AnonUsageStatsModel.TableStat>> GetStatsFromSql()
        {
            // Match the compiled store model by ordinal schema/table spelling, not SQL's collation.
            var store = ((IObjectContextAdapter)_db).ObjectContext.MetadataWorkspace;
            var productTables = new HashSet<(string Schema, string Table)>(store
                .GetItems<EntityContainer>(DataSpace.SSpace)
                .SelectMany(c => c.BaseEntitySets.OfType<EntitySet>())
                .Where(e => string.IsNullOrEmpty(e.DefiningQuery))
                .Select(e => (e.Schema, e.Table ?? e.Name)));

            // Metadata-only (sys.*) so this stays cheap on a large tenant - no scan of customer data.
            // Row counts come from the heap/clustered index only (index_id 0 or 1) via the CROSS APPLY, while
            // size comes from allocation units. Group by object ID to keep each table's figures separate.
            var sql = @"
SELECT
    s.name AS SchemaName,
    t.name AS TableName,
    MAX(tableRows.[Rows]) AS [Rows],
    SUM(a.total_pages) / 128 AS WholeSpaceMB
FROM 
    sys.tables t
INNER JOIN      
    sys.indexes i ON t.object_id = i.object_id
INNER JOIN 
    sys.partitions p ON i.object_id = p.object_id AND i.index_id = p.index_id
INNER JOIN 
    sys.allocation_units a ON p.partition_id = a.container_id
INNER JOIN 
    sys.schemas s ON t.schema_id = s.schema_id
CROSS APPLY 
    (SELECT SUM(pRows.rows) FROM sys.partitions pRows WHERE pRows.object_id = t.object_id AND pRows.index_id IN (0, 1)) AS tableRows([Rows])
WHERE 
    t.is_ms_shipped = 0
GROUP BY
    t.object_id, s.name, t.name
";

            var tables = await _db.Database.SqlQuery<SqlTableVolume>(sql).ToListAsync();
            return tables
                .Where(t => productTables.Contains((t.SchemaName, t.TableName)))
                .Select(t => new AnonUsageStatsModel.TableStat
                {
                    SchemaName = t.SchemaName,
                    TableName = t.TableName,
                    Rows = AnonStatsPrivacy.Bucket(t.Rows) ?? 0,
                    TotalSpaceMB = AnonStatsPrivacy.Bucket(t.WholeSpaceMB) ?? 0,
                })
                // Sort the values actually sent, so ordering doesn't reveal differences within a bucket.
                .OrderByDescending(t => t.TotalSpaceMB)
                .ThenBy(t => t.SchemaName, StringComparer.Ordinal)
                .ThenBy(t => t.TableName, StringComparer.Ordinal)
                .ToList();
        }

        private sealed class SqlTableVolume
        {
            public string SchemaName { get; set; }
            public string TableName { get; set; }
            public long Rows { get; set; }
            public long WholeSpaceMB { get; set; }
        }

        public override async Task SaveUsageStatsModelToDatabase(AnonUsageStatsModel latestStats)
        {
            _db.TelemetryReports.Add(new Common.Entities.Entities.TelemetryReport
            {
                Report = JsonConvert.SerializeObject(latestStats),
                ReportSubmitted = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
        }

        /// <summary>
        /// The report was uploaded and stored, so the adoption block it carried has been delivered and its week can
        /// be used up. A re-sent (older) block is acknowledged too; the provider ignores one it is not waiting on.
        /// </summary>
        public override async Task OnReportDeliveredAsync(AnonUsageStatsModel deliveredStats)
        {
            if (_adoptionStatsProvider == null || deliveredStats?.Adoption == null) return;

            await _adoptionStatsProvider.AcknowledgeDeliveredAsync(deliveredStats.Adoption);
        }
    }
}
