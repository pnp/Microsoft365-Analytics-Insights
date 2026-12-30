using App.ControlPanel.Engine.Entities;
using App.ControlPanel.Engine.Models;
using Common.Entities;
using Common.Entities.Health;
using Common.Entities.Installer;
using DataUtils;
using DataUtils.Sql;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using System;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Diagnostics;
using System.Linq;
using System.Threading;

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

        public static void CheckDbUpgraded(DatabaseUpgradeInfo initInfo, Action<string> log) => CheckDbUpgraded(initInfo, log, null);

        /// <summary>
        /// The upgrade as an installer runs it in the build it downloaded, with the site stopped. That installer can be from an
        /// older release, with no check for a database that is too full or an upgrade long enough to lose Teams calls, so this
        /// build makes the check for it.
        /// </summary>
        public static void CheckDbUpgradedForInstaller(DatabaseUpgradeInfo initInfo, Action<string> log) => CheckDbUpgraded(initInfo, log,
            () => InteractionIdsUpgradeEstimate.ReadAsync(initInfo.ConnectionString, CancellationToken.None).GetAwaiter().GetResult());

        internal static void CheckDbUpgraded(DatabaseUpgradeInfo initInfo, Action<string> log, Func<InteractionIdsUpgradeEstimate> readEstimateForInstaller)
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

            // Deploy-AppServiceContent.ps1 runs this from a WebJob, for which Kudu sets WEBJOBS_NAME, and leaves the site running,
            // so no call is lost however long it takes.
            var siteIsRunning = Environment.GetEnvironmentVariable("WEBJOBS_NAME") != null;
            if (readEstimateForInstaller != null && !initInfo.UpgradeLengthChecked)
                RefuseBeforeStarting(readEstimateForInstaller, () => !siteIsRunning && LastInstallImportsCalls(initInfo.ConnectionString), log);

            using (var turn = new UpgradeTurn(initInfo.ConnectionString, log))
            {
                turn.Take();
                VerifySchema(initInfo.ConnectionString, log, before: true);
                Upgrade(initInfo, turn, log);
            }
        }

        private static void VerifySchema(string connectionString, Action<string> log, bool before)
        {
            var stage = before ? "before" : "after";
            SqlSchemaState state;
            try
            {
                state = DefaultRuntimeHealth.ReadSchemaAsync(connectionString, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (SqlException ex) when (before && ex.Number == 4060)
            {
                // EF also creates databases. A missing catalog is not a successful readiness check.
                log?.Invoke("MigrationSchema: stage=before outcome=NotAccessible sqlError=4060. EF will attempt database initialisation.");
                return;
            }
            catch (Exception ex)
            {
                log?.Invoke($"MigrationSchema: stage={stage} outcome=Failed exceptionType={ex.GetType().Name} sqlError={FindSqlError(ex)?.Number}.");
                throw;
            }
            var canProceed = before ? state.CanUpgrade : state.Current;
            var outcome = canProceed ? (state.Current ? "Current" : "Pending") : "Failed";
            var health = state.Health();
            var line = $"MigrationSchema: stage={stage} outcome={outcome} pending={state.PendingMigrations.Count} " +
                $"firstPending={state.PendingMigrations.FirstOrDefault() ?? "none"} reason={health.ReasonKey}.";
            log?.Invoke(line);
            if (!canProceed) throw new UnexpectedInstallException(line + " " + health.Detail);
        }

        private static void Upgrade(DatabaseUpgradeInfo initInfo, UpgradeTurn turn, Action<string> log)
        {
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
                    string NextPending()
                    {
                        turn.Take();
                        return migrator.GetPendingMigrations().FirstOrDefault();
                    }
                    // A 4060 can mean either a missing catalog or denied access. Only enable cleanup
                    // when this installation actually applies the original schema, never on an upgrade.
                    var freshInstall = false;
                    string applied = null;
                    var connectionsLost = 0;
                    // Never from a list made earlier: EF takes a database that is already past the migration it is given back to it.
                    for (var next = NextPending(); next != null; next = NextPending())
                    {
                        if (next == applied) throw new UnexpectedInstallException($"The database does not record {next} as applied, although it has just been applied.");
                        if (RunMigrationStep(next, () => migrator.Update(next), log, retryLostConnection: connectionsLost < 3))
                        {
                            if (next == "201803011136562_v1") freshInstall = true;
                            applied = next;
                            connectionsLost = 0;
                        }
                        else
                        {
                            connectionsLost++;
                            Thread.Sleep(TimeSpan.FromSeconds(10));
                        }
                    }
                    // Keep EF's final model/snapshot validation and automatic-migration semantics.
                    RunMigrationStep("ModelValidation", () => migrator.Update(), log);
                    VerifySchema(migrationConnection, log, before: false);
                    log?.Invoke($"--Initializing context...");
                    context.Database.Initialize(true);
                    if (freshInstall)
                        context.Database.ExecuteSqlCommand("UPDATE dbo.database_maintenance SET cleanup_enabled = 1 WHERE id = 1 AND revision = 0;");
                    else if (context.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.database_maintenance WHERE id = 1 AND revision = 0 AND cleanup_enabled = 0;").Single() == 1)
                        log?.Invoke("History cleanup is off. Upgrades and resumed installations do not enable deletion. Review Weekly database maintenance in Administration > Service configuration.");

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
            finally
            {
                // A step that failed can leave a pooled connection with a lock that would keep the next run waiting for an hour.
                SqlConnection.ClearAllPools();
            }

            // Run custom SQL scripts
            var rr = new ProjectResourceReader(System.Reflection.Assembly.GetExecutingAssembly());
            try
            {
                turn.Take();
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

        /// <summary>
        /// Stops an upgrade that doesn't fit in the database, or that could lose Teams calls, going by the configuration saved
        /// with the last install: that is the one whose calls would be lost. A failed preflight is not permission to proceed.
        /// </summary>
        private static void RefuseBeforeStarting(Func<InteractionIdsUpgradeEstimate> readEstimate, Func<bool> couldLoseCalls, Action<string> log)
        {
            string refusal;
            try
            {
                var estimate = readEstimate();
                refusal = estimate?.RefusalForOlderInstaller(!estimate.Resuming && estimate.Problem == null && couldLoseCalls());
            }
            catch (SqlException ex) when (ex.Number == 4060)
            {
                log?.Invoke("MigrationSchema: stage=preflight outcome=NotAccessible sqlError=4060. EF will attempt database initialisation.");
                return;
            }
            catch (Exception ex)
            {
                refusal = $"MigrationSchema: stage=preflight outcome=Failed exceptionType={ex.GetType().Name} sqlError={FindSqlError(ex)?.Number}. " +
                    "Could not verify SQL upgrade readiness. Check connectivity, deployment permissions and the saved configuration before retrying.";
            }
            if (refusal == null) return;

            // The installer shows the last line it is sent.
            log?.Invoke(refusal);
            throw new UnexpectedInstallException(refusal);
        }

        private static bool LastInstallImportsCalls(string connectionString)
        {
            // Not through the entity model, which only opens a database that is already upgraded. A row without a
            // configuration says nothing about what is imported.
            using (var connection = AzureSqlTokenAuth.CreateConnection(connectionString))
            using (var command = new SqlCommand("IF OBJECT_ID(N'dbo.sys_configs', N'U') IS NOT NULL SELECT TOP (1) config_json FROM dbo.sys_configs WHERE config_json <> N'' ORDER BY id DESC;", connection))
            {
                connection.Open();
                var json = command.ExecuteScalar() as string;
                return !string.IsNullOrEmpty(json)
                    && JsonConvert.DeserializeObject<BaseSolutionInstallConfig>(json)?.SolutionConfig?.ImportTaskSettings?.Calls == true;
            }
        }

        /// <summary>
        /// Lets one run at a time change the database. Two at once fail on each other's work, or put back the older version of a
        /// procedure that a later migration has already replaced, because many migrations commit as they go. Not being able to
        /// tell never stops an upgrade; another run that is still working after an hour does.
        /// </summary>
        private sealed class UpgradeTurn : IDisposable
        {
            private const int NoSuchDatabase = 4060;
            private static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);
            private static readonly TimeSpan LongestOutage = TimeSpan.FromMinutes(5);
            private readonly string _connectionString;
            private readonly Action<string> _log;
            private SqlConnection _connection;
            private bool _warned;

            internal UpgradeTurn(string connectionString, Action<string> log)
            {
                // Reconnecting would lose the lock without a word.
                _connectionString = new SqlConnectionStringBuilder(connectionString) { Pooling = false, ConnectRetryCount = 0 }.ConnectionString;
                _log = log;
            }

            /// <summary>Called before each step, because the connection that holds the turn can drop during a long one.</summary>
            internal void Take()
            {
                if (IsHeld()) return;
                var waited = Stopwatch.StartNew();
                var waiting = false;
                Stopwatch outage = null;
                do
                {
                    Dispose();
                    try
                    {
                        _connection = AzureSqlTokenAuth.CreateConnection(_connectionString);
                        _connection.Open();
                        if (TryTake(TimeSpan.Zero)) return;
                        outage = null;
                        if (!waiting) _log?.Invoke($"[{DateTime.Now}]: another run of this upgrade is working on this database. Waiting up to an hour for it to finish.");
                        waiting = true;
                        var left = LongestWait - waited.Elapsed;
                        if (left > TimeSpan.Zero && TryTake(left)) return;
                    }
                    // The other run is known to be working, and losing sight of it doesn't mean that it has finished.
                    catch (Exception ex) when (waiting && (outage == null || outage.Elapsed < LongestOutage))
                    {
                        if (outage == null)
                        {
                            outage = Stopwatch.StartNew();
                            _log?.Invoke($"[{DateTime.Now}]: the connection dropped while waiting for the other run ({ex.GetType().Name}: {ex.Message}). Connecting again to carry on waiting.");
                        }
                        Thread.Sleep(TimeSpan.FromSeconds(5));
                    }
                    catch (Exception ex)
                    {
                        Dispose();
                        var newDatabase = ex is SqlException sql && sql.Number == NoSuchDatabase;
                        if (!newDatabase && !_warned)
                        {
                            _warned = true;
                            _log?.Invoke($"WARNING: could not check whether another run of this upgrade is working on this database ({ex.GetType().Name}: {ex.Message}). Continuing.");
                        }
                        return;
                    }
                } while (waited.Elapsed < LongestWait);

                const string refusal = "Another run of this upgrade is still working on this database after an hour, so this one has stopped. " +
                    "Wait until it has finished, then run the upgrade again: it does whatever is left.";
                _log?.Invoke(refusal);
                throw new UnexpectedInstallException(refusal);
            }

            private bool IsHeld()
            {
                if (_connection == null) return false;
                try
                {
                    using (var command = new SqlCommand("SELECT APPLOCK_MODE(N'public', N'AnalyticsDatabaseUpgrade', N'Session');", _connection))
                        return command.ExecuteScalar() as string == "Exclusive";
                }
                catch (Exception ex) when (ex is SqlException || ex is InvalidOperationException)
                {
                    return false;
                }
            }

            private bool TryTake(TimeSpan wait)
            {
                using (var command = new SqlCommand("DECLARE @turn int; EXEC @turn = sys.sp_getapplock @Resource = N'AnalyticsDatabaseUpgrade', " +
                    "@LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = @wait; SELECT @turn;", _connection) { CommandTimeout = (int)wait.TotalSeconds + 60 })
                {
                    command.Parameters.AddWithValue("@wait", (int)wait.TotalMilliseconds);
                    return Convert.ToInt32(command.ExecuteScalar()) >= 0;
                }
            }

            public void Dispose()
            {
                _connection?.Dispose();
                _connection = null;
            }
        }

        /// <summary>A step that another run finished first leaves nothing to do, so it is not a failure. That run can be the
        /// manual script, which does not take turns.</summary>
        /// <returns>False when the connection dropped, so the step may not be finished.</returns>
        private static bool RunMigrationStep(string migration, Action apply, Action<string> log, bool retryLostConnection = false)
        {
            var elapsed = Stopwatch.StartNew();
            log?.Invoke($"[{DateTime.UtcNow:O}] MigrationStarting: migration={migration} stage=apply.");
            try
            {
                apply();
                log?.Invoke($"[{DateTime.UtcNow:O}] MigrationOutcome: migration={migration} stage=apply outcome=Succeeded elapsedMs={elapsed.ElapsedMilliseconds}.");
                return true;
            }
            catch (Exception ex) when (IsAppliedByAnotherRun(ex))
            {
                log?.Invoke($"[{DateTime.UtcNow:O}] MigrationOutcome: migration={migration} stage=apply outcome=AppliedByAnotherRun elapsedMs={elapsed.ElapsedMilliseconds}. " +
                    "Another run of this upgrade finished this step first. Carrying on.");
                return true;
            }
            catch (Exception ex) when (retryLostConnection && IsLostConnection(ex))
            {
                log?.Invoke($"[{DateTime.UtcNow:O}] MigrationOutcome: migration={migration} stage=apply outcome=ConnectionLost elapsedMs={elapsed.ElapsedMilliseconds}. " +
                    "The connection to the database dropped between two statements. Connecting again to carry on from there.");
                return false;
            }
            catch (Exception ex)
            {
                var sqlError = FindSqlError(ex);
                var failed = $"{MigrationFailureAdvice.FailedOutcome(migration)} elapsedMs={elapsed.ElapsedMilliseconds} exceptionType={ex.GetType().Name} " +
                    $"sqlState={sqlError?.State} sqlClass={sqlError?.Class} sqlError={sqlError?.Number}.";
                log?.Invoke($"[{DateTime.UtcNow:O}] {failed}");
                var advice = MigrationFailureAdvice.For(ex) ?? MigrationFailureAdvice.For(failed);
                if (advice != null) log?.Invoke($"[{DateTime.UtcNow:O}] MigrationAdvice: migration={migration} {advice}");
                throw;
            }
        }

        private static SqlException FindSqlError(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException)
                if (current is SqlException sql) return sql;
            return null;
        }

        /// <summary>
        /// Recording a migration is the last thing it does, so when only that fails, because the record is already there, all of
        /// the migration's own statements have worked too.
        /// </summary>
        private static bool IsAppliedByAnotherRun(Exception error)
        {
            const int duplicateKey = 2627;
            for (var current = error; current != null; current = current.InnerException)
                if (current is SqlException sql && sql.Number == duplicateKey && sql.Message.Contains("__MigrationHistory")) return true;
            return false;
        }

        /// <summary>
        /// A connection that dropped between two statements while it held a session lock. SqlClient can't restore such a session,
        /// and reports it as error 0, which Entity Framework's own retry doesn't know.
        /// </summary>
        private static bool IsLostConnection(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException)
                if (current is SqlException sql && sql.Number == 0 && sql.Class >= 20) return true;
            return false;
        }
    }
}
