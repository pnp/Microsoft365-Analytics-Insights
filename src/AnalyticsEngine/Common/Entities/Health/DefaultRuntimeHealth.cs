using Common.Entities.Config;
using Common.Entities.CopilotCosts;
using DataUtils;
using DataUtils.Health;
using DataUtils.Sql;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data.Entity.Migrations.Infrastructure;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Common.Entities.Health
{
    public sealed class SqlSchemaState
    {
        public IReadOnlyList<string> PendingMigrations { get; }
        public string IssueKey { get; }
        public bool Current => IssueKey == null && PendingMigrations.Count == 0;
        public bool ReadOnly { get; }
        public bool Newer { get; }
        public bool InteractionUpgradePending => PendingMigrations.Contains(Migrations.WidenCopilotInteractionIds.MigrationId);
        public bool InteractionUpgradeStarted { get; }
        public bool CanUpgrade => !ReadOnly && !Newer && (IssueKey == null ||
            (IssueKey == "defaultHealth.sqlUpgradeUnfinished" && InteractionUpgradePending));

        public SqlSchemaState(IEnumerable<string> expected, IEnumerable<string> applied, bool checkpoint, bool readOnly = false,
            int? wideInteractionColumns = null)
        {
            var local = expected.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
            var database = new HashSet<string>(applied, StringComparer.OrdinalIgnoreCase);
            PendingMigrations = local.Where(id => !database.Contains(id)).ToArray();
            ReadOnly = readOnly;
            var latest = local.LastOrDefault();
            Newer = latest != null && database.Any(id => StringComparer.OrdinalIgnoreCase.Compare(id, latest) > 0);
            var stamped = database.Contains(Migrations.WidenCopilotInteractionIds.MigrationId);
            InteractionUpgradeStarted = checkpoint || stamped || wideInteractionColumns > 0;
            // A checkpoint is stronger evidence than a stamp, including during rollback. Ignore retired, older stamps.
            if (checkpoint) IssueKey = "defaultHealth.sqlUpgradeUnfinished";
            else if (local.Length == 0) IssueKey = "defaultHealth.sqlSchemaMismatch";
            else if (Newer) IssueKey = "defaultHealth.sqlSchemaNewer";
            else if (readOnly) IssueKey = "defaultHealth.sqlReadOnly";
            else if (stamped && wideInteractionColumns.HasValue && wideInteractionColumns != 4)
                IssueKey = "defaultHealth.sqlInteractionSchemaMismatch";
        }

        public RuntimeHealthResult Health()
        {
            if (IssueKey == "defaultHealth.sqlUpgradeUnfinished")
                return new RuntimeHealthResult(HealthStatus.Unhealthy, "The Copilot interaction ID upgrade is running or was interrupted. If it stopped, fix the SQL error and resume the upgrade. Leave the write guards in place.", reasonKey: IssueKey);
            if (IssueKey == "defaultHealth.sqlSchemaNewer")
                return new RuntimeHealthResult(HealthStatus.Unhealthy, "The database is newer than this build. Deploy the matching portal and importers. Do not downgrade the database.", reasonKey: IssueKey);
            if (IssueKey == "defaultHealth.sqlInteractionSchemaMismatch")
                return new RuntimeHealthResult(HealthStatus.Unhealthy, "The 64-bit Copilot interaction ID upgrade is recorded as complete, but SQL cannot confirm all four ID columns in dbo are bigint. Have a DBA check the schema and metadata access. Do not edit migration history.", reasonKey: IssueKey);
            if (ReadOnly)
                return new RuntimeHealthResult(HealthStatus.Unhealthy, "SQL database is not read/write.", reasonKey: "defaultHealth.sqlReadOnly");
            if (!Current)
                return new RuntimeHealthResult(HealthStatus.Unhealthy, "SQL schema differs from this build; run the matching database upgrader.", reasonKey: "defaultHealth.sqlSchemaMismatch");
            return new RuntimeHealthResult(HealthStatus.Healthy, "SQL is reachable and read/write; migration history matches this build.", reasonKey: "defaultHealth.sqlHealthy");
        }
    }

    public static class DefaultRuntimeHealth
    {
        private static readonly Lazy<string[]> LocalMigrations = new Lazy<string[]>(() =>
            typeof(Migrations.Configuration).Assembly.GetTypes()
                .Where(t => !t.IsAbstract && t.Namespace == typeof(Migrations.Configuration).Namespace
                    && typeof(IMigrationMetadata).IsAssignableFrom(t))
                .Select(t => ((IMigrationMetadata)Activator.CreateInstance(t)).Id).ToArray());

        public static IDisposable Start(AppConfig config, AnalyticsLogger logger, string jobName)
        {
            if (!config.EnableDefaultHealthChecks) return null;
            return new RuntimeHealthMonitor(BuildChecks(config, jobName),
                (component, result) => logger.TrackHealthCheck(component, result.Status, result.Detail,
                    result.DaysToExpiry, result.ReasonKey, jobName));
        }

        /// <summary>
        /// The checks a job registers. The installer's "health check missing" alert requires exactly these component
        /// names (HealthMonitoringInstallTask.ImporterHealthQuery keeps its own list, because the installer assembly
        /// cannot reference <see cref="HealthComponent"/>); a test fails when the two drift apart.
        /// </summary>
        internal static Dictionary<HealthComponent, Func<CancellationToken, Task<RuntimeHealthResult>>> BuildChecks(AppConfig config, string jobName)
        {
            var checks = new Dictionary<HealthComponent, Func<CancellationToken, Task<RuntimeHealthResult>>>
                {
                    [HealthComponent.Sql] = token => CheckSqlAsync(config.ConnectionStrings.DatabaseConnectionString, token),
                    [HealthComponent.Credential] = token => RuntimeCredentialHealth.CheckAsync(config.TenantGUID.ToString(),
                        config.ClientID, config.ClientSecret, config.UseClientCertificate, config.KeyVaultUrl, token)
                };
            if (jobName == ImporterHeartbeat.ActivityJob)
            {
                checks[HealthComponent.CopilotCostApi] = async token =>
                    (await CostApiHealthReader.ReadGraphAsync(config, token).ConfigureAwait(false)).ToRuntimeResult(DateTimeOffset.UtcNow);
                checks[HealthComponent.CopilotStudioConsumption] = async token =>
                    (await CostApiHealthReader.ReadStudioAsync(config).ConfigureAwait(false)).ToRuntimeResult(DateTimeOffset.UtcNow);
            }
            return checks;
        }

        public static async Task<RuntimeHealthResult> CheckSqlAsync(string connectionString, CancellationToken cancellationToken) =>
            (await ReadSchemaAsync(connectionString, cancellationToken).ConfigureAwait(false)).Health();

        public static async Task<SqlSchemaState> ReadSchemaAsync(string connectionString, CancellationToken cancellationToken)
        {
            var builder = new SqlConnectionStringBuilder(connectionString) { ConnectTimeout = 15 };
            using (var connection = AzureSqlTokenAuth.CreateConnection(builder.ConnectionString, cancellationToken))
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                return await ReadSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            }
        }

        internal static async Task<SqlSchemaState> ReadSchemaAsync(SqlConnection connection, CancellationToken cancellationToken)
        {
            // Enumerating the build's migrations is local only: never call Update/GetPendingMigrations,
            // construct an EF runtime context, initialize a DB, or probe master from this monitor.
            var expected = LocalMigrations.Value;
            using (var command = connection.CreateCommand())
            {
                command.CommandTimeout = 15;
                // Runtime identities may not see conversation_content metadata. Verify the four dbo IDs
                // the importer writes, without reading any rows or requiring additional grants.
                command.CommandText = @"SELECT CASE WHEN CONVERT(nvarchar(60), DATABASEPROPERTYEX(DB_NAME(), 'Updateability')) = N'READ_WRITE' THEN 0 ELSE 1 END,
 CASE WHEN OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NOT NULL THEN 1 ELSE 0 END,
 (SELECT COUNT(*) FROM sys.columns WHERE user_type_id = TYPE_ID(N'bigint') AND (
    (object_id = OBJECT_ID(N'dbo.copilot_interactions', N'U') AND name = N'id')
 OR (object_id = OBJECT_ID(N'dbo.copilot_interaction_keywords', N'U') AND name IN (N'id', N'interaction_id'))
 OR (object_id = OBJECT_ID(N'dbo.copilot_prompt_classifications', N'U') AND name = N'interaction_id')));
IF OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NOT NULL
 SELECT MigrationId FROM dbo.__MigrationHistory WHERE ContextKey = @contextKey;";
                command.Parameters.AddWithValue("@contextKey", new Migrations.Configuration().ContextKey);
                var applied = new List<string>();
                using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    var readOnly = reader.GetInt32(0) != 0;
                    var checkpoint = reader.GetInt32(1) != 0;
                    var wideInteractionColumns = reader.GetInt32(2);
                    if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            applied.Add(reader.GetString(0));
                    return new SqlSchemaState(expected, applied, checkpoint, readOnly, wideInteractionColumns);
                }
            }
        }

        public static RuntimeHealthResult CompareSchema(IEnumerable<string> expected, IEnumerable<string> applied) =>
            new SqlSchemaState(expected, applied, false).Health();

        // Startup diagnostics are independent of the optional five-minute monitor. Only the history section
        // requires the widened IDs: recheck when due, since an upgrade can start or finish after startup.
        public static async Task<bool> CheckRuntimeSchemaAsync(string connectionString, AnalyticsLogger logger, CancellationToken token,
            bool forInteractionHistory = false)
        {
            var prefix = forInteractionHistory ? "Copilot interaction history: SQL readiness" : "STARTUP-SCHEMA-CHECK";
            var action = forInteractionHistory ? "Skipping this import before Graph and enrichment; its schedule is unchanged." : "Startup continues; a heartbeat does not confirm successful imports.";
            try
            {
                var state = await ReadSchemaAsync(connectionString, token).ConfigureAwait(false);
                if (forInteractionHistory && state.IssueKey == null && !state.InteractionUpgradePending)
                    return true;
                var health = state.Health();
                if (health.Status == HealthStatus.Healthy)
                {
                    logger.LogInformation($"{prefix}: outcome=Healthy build={BuildConstants.BuildLabel} pending=0; {health.Detail}");
                    return true;
                }
                logger.LogError($"{prefix}: outcome=Unhealthy reason={health.ReasonKey} build={BuildConstants.BuildLabel} pending={state.PendingMigrations.Count} " +
                    $"firstPending={state.PendingMigrations.FirstOrDefault() ?? "none"}; {health.Detail} {action}");
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogError($"{prefix}: outcome=Unknown build={BuildConstants.BuildLabel} exceptionType={ex.GetType().Name} sqlError={(ex as SqlException)?.Number}; " +
                    $"could not verify the SQL schema. {action}");
            }
            return false;
        }
    }
}
