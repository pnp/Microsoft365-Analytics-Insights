using App.ControlPanel.Engine.Models;
using Common.Entities;
using DataUtils;
using DataUtils.Sql;
using Microsoft.Data.SqlClient;
using System;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Diagnostics;
using System.Linq;

namespace App.ControlPanel.Engine
{
    /// <summary>
    /// Single point of entry for database upgrade logic.
    /// </summary>
    public class DatabaseUpgrader
    {
        const string SqlResourceNameStart = "App.ControlPanel.Engine.SqlExtentions";

        /// <summary>
        /// Logged before any connection is opened when the upgrade authenticates with Microsoft Entra ID.
        /// </summary>
        /// <remarks>
        /// Also read back by the parent installer from the child process's captured output
        /// (<c>SqlInstallerTasks.DownloadedBuildEntraHint</c>) to tell whether the release it downloaded
        /// supports Entra ID at all, so the two must stay in step. A const rather than a literal for that
        /// reason.
        /// </remarks>
        public const string EntraAuthAnnouncement = "Authenticating to Azure SQL with Microsoft Entra ID";

        public static void CheckDbUpgraded(DatabaseUpgradeInfo initInfo, Action<string> log)
        {
            var thisAsembly = System.Reflection.Assembly.GetEntryAssembly();
            var buildLabel = Common.Entities.BuildConstants.BuildLabel;

            log?.Invoke($"Build '{buildLabel}' - begin database upgrade.");

            // A connection string with no user id means the server has SQL authentication disabled, so the
            // upgrade has to authenticate with Microsoft Entra ID. The caller supplies the service principal
            // to use (see DatabaseUpgradeInfo); registering it here covers both the EF migration pipeline
            // (via the connection interceptor) and the raw ADO.NET script steps below. See issue #117.
            if (AzureSqlTokenAuth.NeedsAccessToken(initInfo.ConnectionString))
            {
                if (initInfo.HasEntraCredential)
                {
                    log?.Invoke($"{EntraAuthAnnouncement} (no SQL login in the connection string).");
                    AzureSqlTokenAuth.SetCredential(new Azure.Identity.ClientSecretCredential(
                        initInfo.EntraTenantId, initInfo.EntraClientId, initInfo.EntraClientSecret));
                }
                else
                {
                    log?.Invoke(
                        "WARNING: the connection string has no SQL login, so Microsoft Entra ID authentication is required, " +
                        "but no credential was supplied. When the upgrade was launched by the installer, this means the " +
                        "downloaded 'latest stable' build predates Microsoft Entra ID support. When the connection string was " +
                        "entered by hand, use one that includes a SQL login, or run the upgrade from the installer.");
                }
            }

            log?.Invoke($"[{DateTime.Now}]: Connecting to database @ '{StringUtils.RedactSqlConnectionString(initInfo.ConnectionString)}' for explicit Entity Framework migrations...");

            // With MultipleActiveResultSets a lost connection is reported as error -1, which Entity Framework's retry doesn't
            // know, so one network drop would fail an upgrade that can run for hours. Without it, the retry reconnects and the
            // migration carries on. Nothing here reads two results at once.
            var migrationConnection = new SqlConnectionStringBuilder(initInfo.ConnectionString) { MultipleActiveResultSets = false }.ConnectionString;

            // Update schema with EF migration
            try
            {
                using (var progress = new MigrationProgressInterceptor(migrationConnection, log))
                using (var context = new AnalyticsEntitiesContext(migrationConnection, true, false))
                {
                    var migrator = new DbMigrator(new Common.Entities.Migrations.Configuration
                    {
                        TargetDatabase = new DbConnectionInfo(migrationConnection, "Microsoft.Data.SqlClient")
                    }, context);
                    var pending = migrator.GetPendingMigrations().ToList();
                    foreach (var migration in pending)
                    {
                        RunMigrationStep(migration, () => migrator.Update(migration), log);
                    }
                    // Keep EF's final model/snapshot validation and automatic-migration semantics.
                    RunMigrationStep("ModelValidation", () => migrator.Update(), log);
                    log?.Invoke($"--Initializing context...");
                    context.Database.Initialize(true);

                    // If we're here, the DB schema is up to date. Read something just to be sure.
                    log?.Invoke($"--Reading config table...");
                    var configCounts = context.ConfigStates.Count();
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"Initialise database failed with EF. Exception: '{ex}'.");
                throw;
            }

            // Run custom SQL scripts
            var rr = new ProjectResourceReader(System.Reflection.Assembly.GetExecutingAssembly());
            try
            {
                using (var context = new AnalyticsEntitiesContext(initInfo.ConnectionString, true, false))
                {
                    var sqlScriptNames = rr.GetResourceNamesMatchingPathRoot(SqlResourceNameStart);
                    sqlScriptNames.Sort();
                    foreach (var scriptName in sqlScriptNames)
                    {
                        log?.Invoke($"--Running script '{scriptName}'...");
                        var script = rr.ReadResourceString(scriptName);

                        var statements = StringUtils.SplitSqlStatements(script);
                        foreach (var statement in statements)
                            context.Database.ExecuteSqlCommand(statement);
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"Run custom SQL scripts failed. Exception: '{ex}'.");
                throw;
            }

            // Insert org URLs
            try
            {
                using (var context = new AnalyticsEntitiesContext(initInfo.ConnectionString, true, false))
                {
                    initInfo.EnsureOrgURLs(context);
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"Org URL population check failed. Exception: '{ex}'.");
                return;
            }

            // Done
            log?.Invoke($"[{DateTime.Now}]: Database initialised successfully. Everything worked.");
        }

        private static void RunMigrationStep(string migration, Action apply, Action<string> log)
        {
            var elapsed = Stopwatch.StartNew();
            log?.Invoke($"[{DateTime.UtcNow:O}] MigrationStarting: migration={migration} stage=apply.");
            try
            {
                apply();
                log?.Invoke($"[{DateTime.UtcNow:O}] MigrationOutcome: migration={migration} stage=apply outcome=Succeeded elapsedMs={elapsed.ElapsedMilliseconds}.");
            }
            catch (Exception ex)
            {
                var sqlError = ex as Microsoft.Data.SqlClient.SqlException;
                var failed = MigrationFailureAdvice.FailedOutcome(migration);
                log?.Invoke($"[{DateTime.UtcNow:O}] {failed} elapsedMs={elapsed.ElapsedMilliseconds} exceptionType={ex.GetType().Name} sqlError={sqlError?.Number}.");
                var advice = MigrationFailureAdvice.For(ex) ?? MigrationFailureAdvice.For(failed);
                if (advice != null) log?.Invoke($"[{DateTime.UtcNow:O}] MigrationAdvice: migration={migration} {advice}");
                throw;
            }
        }

    }
}
