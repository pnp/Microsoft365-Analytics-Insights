using Common.Entities;
using Common.Entities.Agent365;
using DataUtils.Sql;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Migrations;
using Microsoft.Data.SqlClient;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Web.AnalyticsWeb.Models.Health
{
    /// <summary>
    /// EF/SQL adapter for <see cref="IHealthDataSource"/> - the only part of the Health feature that
    /// opens an <see cref="AnalyticsEntitiesContext"/>.
    /// </summary>
    /// <remarks>
    /// Performance: every query here runs with a short per-query command timeout.
    /// <see cref="AnalyticsEntitiesContext"/> sets an infinite command timeout (for long
    /// importer/migration work); here a single unindexed scan of audit_events / hits on a big tenant
    /// would otherwise run until Azure App Service kills the HTTP request (~230s) -&gt; 500. Capping each
    /// query makes it degrade to a per-metric error instead.
    /// </remarks>
    public class SqlHealthDataSource : IHealthDataSource
    {
        /// <summary>Per-query SQL timeout for the heavy Data-section scans.</summary>
        public const int SqlQueryTimeoutSecs = 20;

        /// <summary>Per-query timeout for the lightweight reachability probe.</summary>
        public const int DbProbeTimeoutSecs = 10;
        private const int IdentityProbeTimeoutSecs = 3;

        private readonly IAnalyticsDbContextFactory _contextFactory;

        public SqlHealthDataSource() : this(DefaultAnalyticsDbContextFactory.Instance)
        {
        }

        public SqlHealthDataSource(IAnalyticsDbContextFactory contextFactory)
        {
            _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        }

        public async Task<DatabaseProbeResult> ProbeDatabaseAsync()
        {
            try
            {
                using (var db = _contextFactory.Create())
                {
                    db.Database.CommandTimeout = DbProbeTimeoutSecs;
                    await db.Database.SqlQuery<int>("SELECT 1").ToListAsync();

                    var result = new DatabaseProbeResult();
                    try
                    {
                        db.Database.CommandTimeout = IdentityProbeTimeoutSecs;
                        // IDENT_CURRENT includes rolled-back and deleted IDs and requires only existing table
                        // access, not VIEW DATABASE STATE. Guard the seed and increment the percentage assumes. The limit is
                        // the column's own type: int until the database upgrade that widens it to bigint.
                        var current = await db.Database.SqlQuery<IdentityPosition>(@"
SELECT TRY_CONVERT(bigint, IDENT_CURRENT(N'dbo.copilot_interactions')) AS [Current],
       CASE TYPE_NAME(system_type_id) WHEN N'int' THEN CONVERT(bigint, 2147483647)
            WHEN N'bigint' THEN CONVERT(bigint, 9223372036854775807) END AS [Maximum]
FROM sys.identity_columns
WHERE object_id = OBJECT_ID(N'dbo.copilot_interactions', N'U') AND name = N'id'
  AND seed_value = CONVERT(sql_variant, 1) AND increment_value = CONVERT(sql_variant, 1);").SingleOrDefaultAsync();

                        if (current?.Current > 0 && current.Maximum.HasValue)
                        {
                            result.CopilotInteractionIdentity = current.Current;
                            result.CopilotInteractionIdentityMaximum = current.Maximum;
                        }
                    }
                    catch (Exception)
                    {
                        // Unknown identity headroom does not undo the successful reachability probe.
                    }
                    return result;
                }
            }
            catch (Exception ex)
            {
                return new DatabaseProbeResult { Error = HealthDataSectionRules.InnermostMessage(ex) };
            }
        }

        private sealed class IdentityPosition
        {
            public long? Current { get; set; }
            public long? Maximum { get; set; }
        }

        public async Task<DatabaseCountsResult> GetDatabaseCountsAsync(bool includeAgent365CatalogHealth)
        {
            var result = new DatabaseCountsResult();

            // Approximate counts + DB size come from catalog views (sys.partitions / sys.database_files), which any
            // login that can read the tables can see. Still isolated, so a failure there leaves the more important
            // recent-volume + freshness signals.
            try
            {
                using (var db = _contextFactory.Create())
                {
                    db.Database.CommandTimeout = SqlQueryTimeoutSecs;
                    try
                    {
                        var approx = await LoadApproxRowCounts(db);
                        result.ActivityCount = ApproxFor(approx, "audit_events");
                        result.HitCount = ApproxFor(approx, "hits");
                        result.TeamsCount = ApproxFor(approx, "teams");
                        result.SentEmailCount = ApproxFor(approx, "sent_emails");
                        result.CallRecordCount = ApproxFor(approx, "call_records");
                        result.CopilotChatCount = ApproxFor(approx, "copilot_chats");
                        result.UserCount = ApproxFor(approx, "users");
                        result.DatabaseSizeMb = await LoadDatabaseSizeMb(db);
                    }
                    catch (Exception dmvEx)
                    {
                        // Counts stay 0; the recent-volume / freshness rows are the real "is it flowing" signal.
                        result.CountsError = HealthDataSectionRules.InnermostMessage(dmvEx);
                    }

                    // Teams-being-tracked is a filtered count on a small table (thousands of rows) - cheap.
                    result.TeamsBeingTrackedCount = await db.Teams.Where(t => t.HasRefreshToken).CountAsync();

                    // Latest Copilot usage-report import per report. One row per import on a tiny table, so
                    // this is free. Without it the "tenant conceals user identities" case is invisible: the
                    // import succeeds, stores nothing, and looks exactly like a tenant with no Copilot usage -
                    // and a failed download looks like a recent healthy import.
                    var latestCopilotImports = await db.CopilotUsageReportImportLogs
                        .GroupBy(l => l.ReportName)
                        .Select(g => g.OrderByDescending(l => l.ImportedUtc).FirstOrDefault())
                        .ToListAsync();

                    result.CopilotUsageReportImports = latestCopilotImports
                        .Where(i => i != null)
                        .Select(i => new CopilotUsageReportImportRow
                        {
                            ReportName = i.ReportName,
                            ImportedUtc = i.ImportedUtc,
                            IsUpnObfuscated = i.IsUpnObfuscated,
                            Error = i.Error,
                        })
                        .ToList();

                    if (includeAgent365CatalogHealth)
                    {
                        try
                        {
                            result.Agent365CatalogImportHealth =
                                await new Agent365PackageCatalogStore(_contextFactory).GetImportHealthAsync();
                        }
                        catch (Exception agent365Ex)
                        {
                            result.Agent365CatalogStatusError = HealthDataSectionRules.InnermostMessage(agent365Ex);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                result.DataError = HealthDataSectionRules.InnermostMessage(ex);
            }

            return result;
        }

        public async Task<RecentVolumeResult> GetRecentVolumeAsync(string table, string timestampColumn)
        {
            var volume = new RecentVolumeResult();
            try
            {
                using (var db = _contextFactory.Create())
                {
                    db.Database.CommandTimeout = SqlQueryTimeoutSecs;
                    var p24 = new SqlParameter("@c24", DateTime.UtcNow.AddHours(-24));
                    var p7 = new SqlParameter("@c7", DateTime.UtcNow.AddDays(-7));
                    var sql =
                        $"SELECT SUM(CASE WHEN [{timestampColumn}] > @c24 THEN CAST(1 AS BIGINT) ELSE 0 END) AS Last24h, " +
                        $"SUM(CASE WHEN [{timestampColumn}] > @c7 THEN CAST(1 AS BIGINT) ELSE 0 END) AS Last7d, " +
                        $"MAX([{timestampColumn}]) AS Newest " +
                        $"FROM [dbo].[{table}]";
                    var r = (await db.Database.SqlQuery<RecentVolumeRow>(sql, p24, p7).ToListAsync()).FirstOrDefault();
                    if (r != null)
                    {
                        volume.Last24h = r.Last24h ?? 0;
                        volume.Last7d = r.Last7d ?? 0;
                        volume.Newest = r.Newest.HasValue ? DateTime.SpecifyKind(r.Newest.Value, DateTimeKind.Utc) : (DateTime?)null;
                    }
                }
            }
            catch (Exception ex)
            {
                volume.Error = HealthDataSectionRules.InnermostMessage(ex);
            }
            return volume;
        }

        public async Task<IReadOnlyList<string>> GetPendingMigrationsAsync()
        {
            // Read-only: compares this build's migrations against __MigrationHistory. Does NOT apply
            // anything. Token connections read the history table directly (awaited); the DbMigrator path
            // below is synchronous.
            var migrationsConfig = new Common.Entities.Migrations.Configuration();
            using (var db = _contextFactory.Create())
            {
                if (AzureSqlTokenAuth.NeedsAccessToken(db.Database.Connection.ConnectionString))
                {
                    return await GetPendingMigrationsFromHistoryAsync(db, migrationsConfig);
                }
            }

            var migrator = new DbMigrator(migrationsConfig);
            IReadOnlyList<string> pending = migrator.GetPendingMigrations().ToList();
            return pending;
        }

        /// <summary>
        /// Computes pending migrations without <see cref="DbMigrator.GetPendingMigrations"/>' database
        /// existence probe. On Entra-only Azure SQL, the runtime identity is a contained database user:
        /// it can read this database through the EF interceptor's access token, but it cannot log in to
        /// <c>master</c>. EF6's migrator probes <c>master</c> first and reports every migration as pending
        /// against an already-upgraded database. See issue #609.
        /// </summary>
        public static async Task<IReadOnlyList<string>> GetPendingMigrationsFromHistoryAsync(
            AnalyticsEntitiesContext db,
            Common.Entities.Migrations.Configuration migrationsConfig)
        {
            if (db == null) throw new ArgumentNullException(nameof(db));
            if (migrationsConfig == null) throw new ArgumentNullException(nameof(migrationsConfig));

            var migrator = new DbMigrator(migrationsConfig);
            var localMigrations = migrator.GetLocalMigrations().ToList();
            var appliedMigrations = await ReadAppliedMigrationsAsync(db, migrationsConfig.ContextKey);
            return CompareMigrations(localMigrations, appliedMigrations);
        }

        public static IReadOnlyList<string> CompareMigrations(
            IEnumerable<string> localMigrations,
            IEnumerable<string> appliedMigrations)
        {
            var applied = new HashSet<string>(appliedMigrations ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            return (localMigrations ?? Enumerable.Empty<string>())
                .Where(migration => !applied.Contains(migration))
                .ToList();
        }

        private static async Task<IReadOnlyList<string>> ReadAppliedMigrationsAsync(AnalyticsEntitiesContext db, string contextKey)
        {
            const string sql =
                "SELECT [MigrationId] " +
                "FROM [dbo].[__MigrationHistory] " +
                "WHERE [ContextKey] = @contextKey " +
                "ORDER BY [MigrationId]";

            try
            {
                return await db.Database.SqlQuery<string>(
                    sql,
                    new SqlParameter("@contextKey", contextKey)).ToListAsync();
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return new List<string>();
            }
        }

        public async Task<CallWebhookStatusResult> GetCallWebhookStatusAsync()
        {
            using (var db = _contextFactory.Create())
            {
                // Reuse the homepage's tested logic (config from the applied installer config + a
                // cached Graph lookup of the Teams call-records webhook subscription).
                var status = await SystemStatus.LoadFrom(db);
                return new CallWebhookStatusResult
                {
                    CallsImportEnabled = status.CallsImportEnabled,
                    WebhookState = status.CallWebhookState.ToString(),
                    WebhookExpiryUtc = status.CallWebhookExpiry,
                    WebhookDetail = status.CallWebhookStatusDetail,
                };
            }
        }

        /// <summary>
        /// Every user table's approximate row count from the <c>sys.partitions</c> catalog view - one cheap metadata
        /// read in place of a <c>COUNT(*)</c> scan per table. Shared with the home page's figures.
        /// </summary>
        /// <remarks>
        /// A catalog view, deliberately, not <c>sys.dm_db_partition_stats</c>. That DMV needs VIEW DATABASE STATE
        /// (VIEW DATABASE PERFORMANCE STATE on Azure SQL), and on an Entra-only server the web app signs in as its
        /// managed identity, which the installer makes only db_datareader, db_datawriter and db_ddladmin - so the
        /// DMV failed on every such deployment, and every figure behind it fell back to a scan or to nothing. A
        /// catalog view shows a table, and its row count, to anyone allowed to read the table.
        /// </remarks>
        internal static async Task<Dictionary<string, long>> LoadApproxRowCounts(AnalyticsEntitiesContext db, CancellationToken cancellationToken = default(CancellationToken))
        {
            var rows = await db.Database.SqlQuery<TableRowCount>(ApproxRowCountsSql).ToListAsync(cancellationToken);
            var dict = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows)
            {
                if (!string.IsNullOrEmpty(r.TableName)) dict[r.TableName] = r.Rows;
            }
            return dict;
        }

        /// <summary>The statement behind <see cref="LoadApproxRowCounts"/>: heaps (index 0) and clustered indexes (index 1) only.</summary>
        internal const string ApproxRowCountsSql =
            "SELECT o.name AS TableName, SUM(p.rows) AS Rows " +
            "FROM sys.partitions p " +
            "JOIN sys.objects o ON o.object_id = p.object_id " +
            "WHERE p.index_id IN (0,1) AND o.[type] = 'U' AND o.schema_id = SCHEMA_ID(N'dbo') " +
            "GROUP BY o.name";

        private static long ApproxFor(Dictionary<string, long> counts, string tableName)
            => counts != null && counts.TryGetValue(tableName, out var n) ? n : 0;

        private static async Task<long> LoadDatabaseSizeMb(AnalyticsEntitiesContext db)
        {
            // type = 0 => data files (exclude the log). size is in 8 KB pages.
            const string sql = "SELECT CAST(ISNULL(SUM(CAST(size AS BIGINT)), 0) * 8 / 1024 AS BIGINT) FROM sys.database_files WHERE [type] = 0";
            var result = await db.Database.SqlQuery<long>(sql).ToListAsync();
            return result.FirstOrDefault();
        }

        private class TableRowCount
        {
            public string TableName { get; set; }
            public long Rows { get; set; }
        }

        private class RecentVolumeRow
        {
            public long? Last24h { get; set; }
            public long? Last7d { get; set; }
            public DateTime? Newest { get; set; }
        }
    }
}
