using Azure;
using App.ControlPanel.Engine.Entities;
using App.ControlPanel.Engine.InstallerTasks;
using App.ControlPanel.Engine.Models;
using Azure.ResourceManager.AppService;
using Azure.ResourceManager.AppService.Models;
using Azure.ResourceManager.Automation;
using Azure.ResourceManager.Automation.Models;
using Azure.ResourceManager.KeyVault;
using Azure.ResourceManager.Resources;
using Azure.ResourceManager.Sql;
using Azure.ResourceManager.Storage;
using CloudInstallEngine.Azure;
using CloudInstallEngine.Azure.InstallTasks;
using CloudInstallEngine.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace App.ControlPanel.Engine
{
    /// <summary>
    /// Things to do once Azure components are created
    /// </summary>
    public class ConfigureAzureComponentsTasks : BaseInstallProcessWithProxy
    {
        private readonly string _installedByUsername;
        private readonly SoftwareReleaseConfig _softwareConfig;

        public ConfigureAzureComponentsTasks(SolutionInstallConfig config, ILogger logger, InstallerProxyConfig proxyConfig, string installedByUsername,
            SoftwareReleaseConfig softwareConfig) : base(config, logger, proxyConfig)
        {
            _installedByUsername = installedByUsername;
            _softwareConfig = softwareConfig;
        }

        /// <summary>
        /// Install configure & software on App Service, update target DB. 
        /// </summary>
        public async Task RunPostCreatePaaSTasks(WebSiteResource webApp, AppServicePlanResource appServicePlan, DatabasePaaSInfo dbInfo, StorageAccountResource storage, AutomationAccountResource automationAccount,
            AppInsightsInfo appInsights,
            CognitiveServicesInfo cognitiveServicesInfo,
            FoundryPromptInfo foundryPromptInfo,
            KeyVaultResource keyVault, string serviceBusConnectionString, SubscriptionResource subscription,
            SqlServerResource sqlServer = null, SqlAuthDecision sqlAuthDecision = null, Guid installerObjectId = default(Guid))
        {
            CancellationToken.ThrowIfCancellationRequested();
            var storageInfo = new AzStorageConnectionInfo(storage);
            await ConfigureWebApp(webApp, appServicePlan, dbInfo.ConnectionString, storageInfo.StorageConnectionString,
                cognitiveServicesInfo, foundryPromptInfo, appInsights, serviceBusConnectionString, keyVault.Data.Properties.VaultUri);

            using (var workspace = new InstallPackageWorkspace(_logger))
            {
                await InstallReleaseAsync(workspace, webApp, dbInfo, automationAccount, appInsights, subscription, sqlServer, sqlAuthDecision, installerObjectId);
            }
        }

        private async Task InstallReleaseAsync(InstallPackageWorkspace workspace, WebSiteResource webApp, DatabasePaaSInfo dbInfo,
            AutomationAccountResource automationAccount, AppInsightsInfo appInsights, SubscriptionResource subscription,
            SqlServerResource sqlServer, SqlAuthDecision sqlAuthDecision, Guid installerObjectId)
        {
            // Download/extract the release while the App Service is still available. Kudu/SCM
            // rejects deployments while the site resource is stopped.
            var solutionSources = await GetSolutionFromSource(workspace, subscription, automationAccount, downloadReleaseOnly: true);

            // Prove SQL is reachable BEFORE taking the site offline, self-healing a stale firewall rule if
            // that is what is blocking us. Previously the site was stopped first and the connectivity test ran
            // inside the database step, so a firewall rejection left the customer's web app stopped with no
            // attempt to restart it (issue #326). VerifySQL caches success, so the test inside the database
            // step below becomes a no-op.
            var repairFirewall = BuildFirewallRepairCallback(sqlServer);
            var repairEntraAccess = BuildEntraAccessRepairCallback(dbInfo, installerObjectId);

            // Computed even when no repair is possible: a headless run cannot self-heal, but it still needs
            // to be told which administrator assignment locked the installer out.
            var entraLockoutRemedy = SqlServerAuthDetection.GetInstallerLockoutRemedy(sqlAuthDecision?.ServerState, installerObjectId);

            var sqlReachable = await VerifySqlWithFirewallSelfHeal(dbInfo.ConnectionString, repairFirewall, repairEntraAccess, entraLockoutRemedy);

            // Terminate here rather than carrying a "SQL is broken" flag through the rest of the method. The
            // database step would fail anyway, but only after more work had been done, and the App Service
            // would have been stopped for it - which is the outage this whole change exists to prevent.
            if (!sqlReachable && Config.TasksConfig.UpgradeSchema)
            {
                throw new UnexpectedInstallException(
                    "The SQL connection test failed, so the database upgrade cannot run. The App Service has " +
                    "deliberately NOT been stopped, so the existing deployment keeps running on its current schema. " +
                    "Fix the authentication or connectivity problem reported above and re-run the installer.");
            }

            // Give the App Service's managed identity access to the database. Only needed when the database
            // authenticates with Microsoft Entra ID - a SQL-authentication deployment already has its login
            // in the connection string, and creating a redundant contained user there would be noise. Done
            // BEFORE the schema upgrade so the site comes back up with working access. See issue #117.
            if (sqlReachable && dbInfo.AuthMethod == SqlConnectionAuthMethod.EntraId)
            {
                await GrantAppServiceDatabaseAccess(webApp, dbInfo);
                await GrantAutomationAccountDatabaseAccess(automationAccount, dbInfo, webApp?.Id?.Name);
                await GrantConfiguredDatabaseUsers(dbInfo);
            }

            if (automationAccount != null)
            {
                try
                {
                    await SetMaintenanceTargetAsync(automationAccount.GetAutomationVariables(), MaintenanceTarget(dbInfo), CancellationToken);
                }
                catch (Exception ex) when (!CancellationToken.IsCancellationRequested)
                {
                    _logger.LogError($"Could not set DatabaseMaintenanceTarget ({ex.GetType().Name}). Skipping runbook publication. Check the existing maintenance schedule and database target before the next run.");
                    automationAccount = null;
                }
            }

            // Find downloaded installer app
            var installerExeFile = GetInstallerExe(solutionSources.GetSolutionComponentLocation(SoftwareComponent.ControlPanel), workspace);

            var sqlInstallerTasks = new SqlInstallerTasks(Config, installerExeFile, dbInfo, _logger, _installedByUsername,
                async (connectionString) => await VerifySqlWithFirewallSelfHeal(connectionString, repairFirewall));
            sqlInstallerTasks.CancellationToken = CancellationToken;
            await RunUpgradeDeploymentAsync(Config.TasksConfig.InstallLatestSolutionContent, Config.TasksConfig.UpgradeSchema,
                () => PauseUpgradeWebJobsAsync(webApp, CancellationToken),
                () => EnsureWebJobsRunningAsync(webApp, _logger),
                async () => { await webApp.StopAsync(CancellationToken); },
                // Recovery must finish even when the operation was cancelled after stopping the site.
                async () => { await webApp.StartAsync(); },
                () => sqlInstallerTasks.UpdateSqlDatabaseSchemaAndDataFromDownloadedInstaller(installerExeFile, _installLog),
                () => InstallSolutionContent(solutionSources, workspace, subscription, automationAccount), _logger, CancellationToken,
                () => sqlInstallerTasks.SchemaUpgradeDeferred,
                async () =>
                {
                    await sqlInstallerTasks.CheckDownloadedBuildBeforeUpgradeAsync();
                    await sqlInstallerTasks.CheckDatabaseSizeBeforeUpgradeAsync();
                });

            CancellationToken.ThrowIfCancellationRequested();
            if (this.Config.SolutionConfig.ImportTaskSettings.WebTraffic)
            {
                if (this.Config.TasksConfig.InstallLatestSolutionContent)
                {
                    // Install AITracker from downloaded source
                    var aiTrackerDownload = solutionSources.GetSolutionComponentLocation(SoftwareComponent.AITracker);

                    var spTasks = new SharePointWebComponentsInstallJob(Config, _logger, webApp.Data.DefaultHostName);
                    spTasks.CancellationToken = CancellationToken;
                    await spTasks.InstallAITracker(this.Config.SharePointConfig, aiTrackerDownload, appInsights.ConnectionString, workspace);
                }
                else
                {
                    _logger.LogInformation("Skipping SharePoint web components (AITracker / SPFx) install because 'Update solution with latest release' is not selected.");
                }
            }
        }

        internal static async Task RunUpgradeDeploymentAsync(bool installContent, bool upgradeSchema,
            Func<Task> pauseWebJobs, Func<Task> resumeWebJobs, Func<Task> stopSite, Func<Task> startSite,
            Func<Task> upgradeDatabase, Func<Task> deployContent, ILogger logger, CancellationToken cancellationToken = default(CancellationToken),
            Func<bool> schemaUpgradeDeferred = null, Func<Task> preflight = null)
        {
            var elapsed = Stopwatch.StartNew();
            if (preflight != null)
            {
                // Checks that can refuse the upgrade, such as a downloaded build too old to take the database credentials
                // from a file, run before anything is paused or stopped: a refusal then leaves the WebJobs and the site as
                // they were, instead of leaving WEBJOBS_STOPPED=1 and the imports stopped until a later run succeeds.
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await preflight();
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    logger.LogError("UpgradeDeployment: stage=preflight outcome=Refused exceptionType={ExceptionType}; nothing was paused or stopped by this upgrade.",
                        ex.GetType().Name);
                    throw;
                }
            }

            var stage = "pause";
            var pauseAttempted = false;
            var resumeFailed = false;
            var stopAttempted = false;
            Exception upgradeFailure = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (installContent || upgradeSchema)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // A failed ARM response does not prove the setting was not written.
                    pauseAttempted = true;
                    await pauseWebJobs();
                }

                try
                {
                    if (installContent || upgradeSchema)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        stage = "stop";
                        // A failed response does not prove Azure failed to stop the site.
                        stopAttempted = true;
                        await stopSite();
                    }
                    stage = "schema";
                    cancellationToken.ThrowIfCancellationRequested();
                    await upgradeDatabase();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch (Exception ex)
                {
                    upgradeFailure = ex;
                }

                if (stopAttempted)
                {
                    try
                    {
                        await startSite();
                        logger.LogInformation("UpgradeDeployment: stage=scm outcome=Started; WEBJOBS_STOPPED=1 until deployment cleanup.");
                    }
                    catch (Exception startEx)
                    {
                        logger.LogCritical("UpgradeDeployment: stage=scm outcome=Failed exceptionType={ExceptionType}; start the App Service manually, then re-run the installer. WebJobs pause cleanup will still run.",
                            startEx.GetType().Name);
                        if (upgradeFailure == null)
                        {
                            stage = "scm";
                            upgradeFailure = startEx;
                        }
                    }
                }

                if (upgradeFailure != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(upgradeFailure).Throw();

                if (installContent)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stage = "content";
                    await deployContent();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (schemaUpgradeDeferred?.Invoke() == true)
                {
                    logger.LogWarning("UpgradeDeployment: stage=complete outcome=Deferred elapsedMs={ElapsedMs} contentSelected={ContentSelected}; the schema upgrade did not run. " +
                        "WebJobs pause cleanup will still run. Complete the matching release's database upgrade manually or from an approved machine; " +
                        "the importers may fail until the schema matches the deployed binaries. Continuing remaining installation tasks.",
                        elapsed.ElapsedMilliseconds, installContent);
                    return;
                }
                if (!installContent && upgradeSchema)
                {
                    logger.LogWarning("UpgradeDeployment: stage=schema outcome=Succeeded elapsedMs={ElapsedMs}; schema-only upgrade completed. WebJobs pause cleanup will still run; verify the deployed binaries match the upgraded schema.",
                        elapsed.ElapsedMilliseconds);
                }
            }
            // The token decides, not the exception type: a Cancel during the database step can arrive as a SqlException
            // ("Operation cancelled by user"), and logging that as a failed upgrade is what an operator would act on.
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("UpgradeDeployment: stage={Stage} outcome=Cancelled; no further deployment tasks will run. WebJobs pause cleanup will still run; verify the schema and matching binaries before retrying the upgrade.",
                    stage);
                throw;
            }
            catch (Exception ex)
            {
                logger.LogCritical("UpgradeDeployment: stage={Stage} outcome=Failed elapsedMs={ElapsedMs} exceptionType={ExceptionType} httpStatus={HttpStatus}; WebJobs pause cleanup will still run. Verify the schema and matching binaries, then re-run the installer.",
                    stage, elapsed.ElapsedMilliseconds, ex.GetType().Name, (ex as RequestFailedException)?.Status);
                throw;
            }
            finally
            {
                if (pauseAttempted)
                {
                    try
                    {
                        await resumeWebJobs();
                    }
                    catch (Exception ex)
                    {
                        resumeFailed = true;
                        logger.LogError("UpgradeDeployment: stage=resume outcome=Failed exceptionType={ExceptionType}; the final installation check will retry removing WEBJOBS_STOPPED. The original deployment error, if any, is unchanged.",
                            ex.GetType().Name);
                    }
                }
            }
            logger.LogInformation("UpgradeDeployment: stage=complete outcome={Outcome} elapsedMs={ElapsedMs} schemaSelected={SchemaSelected} contentSelected={ContentSelected}.",
                resumeFailed ? "CleanupFailed" : "Succeeded", elapsed.ElapsedMilliseconds, upgradeSchema, installContent);
        }

        internal const string UpgradeWebJobsStateSetting = "AnalyticsUpgradeWebJobsPreviousState";
        private const string WebJobsStoppedSetting = "WEBJOBS_STOPPED";

        internal static async Task PauseUpgradeWebJobsAsync(WebSiteResource webApp, CancellationToken cancellationToken)
        {
            var settings = await ReadUpgradeSettingsAsync(webApp, cancellationToken);
            PauseUpgradeWebJobs(settings.Properties);
            await WriteApplicationSettingsAsync(webApp, settings, cancellationToken);
        }

        internal static void PauseUpgradeWebJobs(IDictionary<string, string> settings)
        {
            foreach (var key in settings.Keys.Where(k => string.Equals(k, WebJobsStoppedSetting, StringComparison.OrdinalIgnoreCase)).ToArray())
                settings.Remove(key);
            settings[WebJobsStoppedSetting] = "1";
        }

        internal static void ResumeUpgradeWebJobs(IDictionary<string, string> settings)
        {
            foreach (var key in settings.Keys.Where(IsWebJobsPauseSetting).ToArray())
                settings.Remove(key);
        }

        private static bool IsWebJobsPauseSetting(string key) =>
            string.Equals(key, WebJobsStoppedSetting, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, UpgradeWebJobsStateSetting, StringComparison.OrdinalIgnoreCase);

        private static async Task<AppServiceConfigurationDictionary> ReadUpgradeSettingsAsync(WebSiteResource webApp, CancellationToken token)
        {
            var settings = new AppServiceConfigurationDictionary();
            await CopyApplicationSettingsAsync(webApp, settings.Properties, token, ConfigurationStep.Read);
            return settings;
        }

        internal static async Task EnsureWebJobsRunningAsync(WebSiteResource webApp, ILogger logger)
        {
            // Cleanup must survive the user's Cancel, but must not hold the installer open indefinitely.
            using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
            {
                await EnsureWebJobsRunningAsync(
                    ct => ReadUpgradeSettingsAsync(webApp, ct),
                    (settings, ct) => WriteApplicationSettingsAsync(webApp, settings, ct),
                    logger, timeout.Token);
            }
        }

        internal static async Task EnsureWebJobsRunningAsync(
            Func<CancellationToken, Task<AppServiceConfigurationDictionary>> readSettings,
            Func<AppServiceConfigurationDictionary, CancellationToken, Task> writeSettings,
            ILogger logger, CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var settings = await readSettings(cancellationToken);
                    if (settings.Properties.Keys.Any(IsWebJobsPauseSetting))
                    {
                        ResumeUpgradeWebJobs(settings.Properties);
                        await writeSettings(settings, cancellationToken);
                        settings = await readSettings(cancellationToken);
                    }
                    if (settings.Properties.Keys.Any(IsWebJobsPauseSetting))
                        throw new InvalidOperationException("App Service still reports a WebJobs pause setting after cleanup.");

                    logger.LogInformation("WebJobsCleanup: outcome=Verified; WEBJOBS_STOPPED and the legacy upgrade pause marker are absent.");
                    return;
                }
                catch (Exception ex) when (attempt < 3 && !cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("WebJobsCleanup: outcome=Retry attempt={Attempt} exceptionType={ExceptionType}; retrying the final app-settings check.",
                        attempt, ex.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }
            }
        }

        /// <summary>
        /// Grants the App Service's system-assigned managed identity access to the analytics database.
        /// </summary>
        /// <remarks>
        /// Azure SQL has no ARM role that confers data-plane access, so "give the App Service its own
        /// permissions" means creating a contained database user for its identity - which is why this is a
        /// T-SQL step rather than another role assignment in <c>ResourceSecurityInstallJob</c>. Best-effort:
        /// a failure is reported with the manual remedy but does not abort the install. See issue #117.
        /// </remarks>
        private async Task GrantAppServiceDatabaseAccess(WebSiteResource webApp, DatabasePaaSInfo dbInfo)
        {
            if (webApp == null) return;

            // Re-read the site: when this run was the one that turned the system-assigned identity on, the
            // cached ARM payload predates it and its PrincipalId would still be null.
            WebSiteResource current;
            try
            {
                current = await webApp.GetAsync(CancellationToken);
            }
            catch (Exception ex) when (!CancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning($"Could not re-read the App Service to find its managed identity: {ex.Message}");
                current = webApp;
            }

            var principalId = current?.Data?.Identity?.PrincipalId;
            if (principalId == null || principalId == Guid.Empty)
            {
                _logger.LogWarning(
                    "The App Service has no system-assigned managed identity, so it cannot be granted database access. " +
                    "The web application will not be able to connect to a database that has SQL authentication disabled. " +
                    "Re-run the installer to create the identity.");
                return;
            }

            var task = new SqlIdentityAccessTask(_logger, BuildPrincipalResolver(), BuildManagedIdentitySource());
            task.CancellationToken = CancellationToken;
            await task.GrantDatabaseAccessAsync(
                dbInfo.ConnectionString,
                ManagedIdentityOwner.AppService,
                current.Data.Name,
                principalId.Value,
                current.Id?.ToString(),
                SqlContainedUserScript.AppServiceRoles);
        }

        /// <summary>
        /// Grants the Automation account's managed identity access to the analytics database.
        /// </summary>
        /// <remarks>
        /// The database maintenance and profiling runbooks connect to the database directly. With SQL
        /// authentication they use the stored "SQLCredential"; with Microsoft Entra ID there is no
        /// credential to store, so they authenticate as the Automation account and need a contained user.
        /// They run Ola Hallengren's IndexOptimize and create/drop objects in the profiling schema, so
        /// db_owner is the role that actually covers what they do. See issue #117.
        /// </remarks>
        /// <param name="appServiceName">
        /// The App Service's name, so an Automation account with the same name gets a user of its own rather
        /// than dropping the App Service's (see <see cref="SqlIdentityAccessTask.ChooseDatabaseUserName"/>).
        /// </param>
        private async Task GrantAutomationAccountDatabaseAccess(AutomationAccountResource automationAccount, DatabasePaaSInfo dbInfo,
            string appServiceName)
        {
            if (automationAccount == null) return;

            AutomationAccountResource current;
            try
            {
                current = await automationAccount.GetAsync(CancellationToken);
            }
            catch (Exception ex) when (!CancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning($"Could not re-read the Automation account to find its managed identity: {ex.Message}");
                current = automationAccount;
            }

            var principalId = current?.Data?.Identity?.PrincipalId;
            if (principalId == null || principalId == Guid.Empty)
            {
                _logger.LogWarning(
                    "The Automation account has no system-assigned managed identity, so the maintenance " +
                    "runbooks will not be able to connect to a database that has SQL authentication disabled.");
                return;
            }

            var userName = SqlIdentityAccessTask.ChooseDatabaseUserName(
                ManagedIdentityOwner.AutomationAccount, current.Data.Name, appServiceName);
            if (!string.Equals(userName, current.Data.Name, StringComparison.Ordinal))
            {
                _logger.LogInformation(
                    $"The Automation account '{current.Data.Name}' has the same name as the App Service, so its database user is " +
                    $"named '{userName}' to keep the two managed identities apart.");
            }

            var task = new SqlIdentityAccessTask(_logger, BuildPrincipalResolver(), BuildManagedIdentitySource());
            task.CancellationToken = CancellationToken;
            await task.GrantDatabaseAccessAsync(
                dbInfo.ConnectionString,
                ManagedIdentityOwner.AutomationAccount,
                current.Data.Name,
                principalId.Value,
                current.Id?.ToString(),
                new[] { "db_owner" },
                userName);
        }

        /// <summary>
        /// Builds the Microsoft Graph resolver used to turn Entra principals into the identifiers Azure SQL
        /// needs.
        /// </summary>
        /// <remarks>
        /// Both app registrations are offered because neither is guaranteed to hold a directory-read
        /// permission: the installer account is an Azure Resource Manager identity and often has none,
        /// while the runtime account already reads user metadata. Whichever works is used.
        /// </remarks>
        private GraphEntraPrincipalResolver BuildPrincipalResolver()
        {
            return new GraphEntraPrincipalResolver(_logger, Config.InstallerAccount, Config.RuntimeAccountOffice365);
        }

        /// <summary>
        /// Builds the Azure Resource Manager reader that supplies a managed identity's application ID, or
        /// null when the installer account has no client secret to sign in with.
        /// </summary>
        /// <remarks>
        /// Tried before Microsoft Graph: it needs only read access to the resource, which the installer
        /// account already has, while Graph needs a directory permission it often lacks.
        /// </remarks>
        private IManagedIdentityApplicationIdSource BuildManagedIdentitySource()
        {
            var account = Config.InstallerAccount;
            if (account == null || string.IsNullOrWhiteSpace(account.DirectoryId) || string.IsNullOrWhiteSpace(account.ClientId)
                || string.IsNullOrWhiteSpace(account.Secret))
            {
                return null;
            }

            return new ArmManagedIdentityApplicationIdSource(
                new Azure.Identity.ClientSecretCredential(account.DirectoryId, account.ClientId, account.Secret));
        }

        /// <summary>
        /// Grants the Microsoft Entra users and groups configured in the installer their own access to the
        /// analytics database.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Only reached on a database that authenticates with Microsoft Entra ID, and that is a hard
        /// requirement rather than tidiness: SQL Server refuses to create an external (<c>TYPE = E</c>) user
        /// unless the connection creating it is itself Entra-authenticated. Over a SQL login the statement
        /// fails with "Only connections established with Active Directory accounts can create other Active
        /// Directory users" - and on such a server nobody is locked out anyway, because the SQL
        /// administrator login still works.
        /// </para>
        /// <para>
        /// This is the supported alternative to reassigning the server's Entra administrator, which Azure
        /// permits only one of and which would evict the installer's service principal. See issue #117.
        /// </para>
        /// </remarks>
        private async Task GrantConfiguredDatabaseUsers(DatabasePaaSInfo dbInfo)
        {
            var configured = Config.SQLEntraDatabaseUsers;
            if (configured == null || configured.Count == 0) return;

            var resolver = BuildPrincipalResolver();
            var task = new SqlDatabaseUserGrantTask(_logger, resolver);

            await task.GrantConfiguredUsersAsync(dbInfo.ConnectionString, configured, CancellationToken);
        }

        /// <summary>
        /// Builds the delegate that repairs the installer's own database access after SQL rejects its
        /// service principal, or null when that self-healing must not be attempted.
        /// </summary>
        /// <remarks>
        /// Null in three cases, each of which would otherwise make things worse rather than better: a
        /// SQL-authentication deployment (there is no token principal to grant, and the login/password in
        /// the connection string is the thing to fix); an unresolvable installer object ID (there is no SID
        /// to create a user for); and a non-interactive process, where prompting for a sign-in nobody can
        /// complete would hang a scripted install instead of failing it cleanly.
        /// </remarks>
        private Func<Task<bool>> BuildEntraAccessRepairCallback(DatabasePaaSInfo dbInfo, Guid installerObjectId)
        {
            if (dbInfo == null || dbInfo.AuthMethod != SqlConnectionAuthMethod.EntraId) return null;

            var account = Config.InstallerAccount;

            // Azure SQL matches a service principal on its APPLICATION (client) ID, not its object ID, so
            // the client ID is what the repair actually needs - the object ID is only used to diagnose
            // whether we are the server's administrator.
            Guid installerClientId;
            if (account == null || !Guid.TryParse((account.ClientId ?? string.Empty).Trim(), out installerClientId) || installerClientId == Guid.Empty)
            {
                return null;
            }

            if (!SqlEntraAccessBootstrap.CanPromptForSignIn())
            {
                _logger.LogInformation(
                    "This process cannot prompt for an interactive sign-in, so the installer will not try to repair its own " +
                    "database access if SQL Server rejects it.");
                return null;
            }

            return () => SqlEntraAccessBootstrap.TryRepairInstallerAccessAsync(
                dbInfo.ConnectionString, account.DirectoryId, installerClientId, _logger, CancellationToken);
        }

        /// <summary>
        /// Builds the delegate that repairs the installer's own SQL firewall rule for a given client IP, or
        /// null when self-healing must not be attempted.
        /// </summary>
        /// <remarks>
        /// Returns null on a private-only deployment: Azure rejects firewall edits there with
        /// <c>DenyPublicEndpointEnabled</c>, and a public firewall rule is the wrong answer anyway - the
        /// existing VNet guidance is what the operator needs. Also null when no ARM server resource was
        /// supplied, so nothing changes for callers that have not been updated.
        /// </remarks>
        private Func<string, Task<bool>> BuildFirewallRepairCallback(SqlServerResource sqlServer)
        {
            if (sqlServer == null) return null;

            if (PrivateNetworkGuidance.IsPrivateNetworkOnly(Config))
            {
                _logger.LogInformation(
                    "Public network access is disabled for this deployment, so the SQL Server firewall rule will not be " +
                    "auto-repaired - Azure rejects firewall edits on a private-only server, and connectivity is expected " +
                    "to come via the private endpoint.");
                return null;
            }

            return async (clientIp) =>
            {
                try
                {
                    var rules = sqlServer.GetSqlFirewallRules();

                    var existing = rules.GetAll(cancellationToken: CancellationToken)
                        .Where(r => r.Data.Name == AzurePaaSInstallJob.INSTALLER_FIREWALL_RULE_NAME)
                        .Select(r => new SqlFirewallRuleRange(r.Data.Name, r.Data.StartIPAddress, r.Data.EndIPAddress))
                        .SingleOrDefault();

                    if (!SqlFirewallRules.CanSafelyReplaceWithSingleAddress(existing))
                    {
                        // An admin widened our rule into a range. Narrowing it to one address would revoke
                        // access for every other address it covers - worse than the problem being fixed.
                        _logger.LogError(
                            $"SQL Server firewall rule '{AzurePaaSInstallJob.INSTALLER_FIREWALL_RULE_NAME}' has been widened to the " +
                            $"range {existing.StartIp} - {existing.EndIp}. The installer will NOT narrow it to {clientIp}, because " +
                            "that would revoke access for every other address in that range. Extend the range to include " +
                            $"{clientIp} (or add a separate rule for it) and re-run the installer.");
                        return false;
                    }

                    await rules.CreateOrUpdateAsync(
                        WaitUntil.Completed,
                        AzurePaaSInstallJob.INSTALLER_FIREWALL_RULE_NAME,
                        new SqlFirewallRuleData
                        {
                            Name = AzurePaaSInstallJob.INSTALLER_FIREWALL_RULE_NAME,
                            StartIPAddress = clientIp,
                            EndIPAddress = clientIp,
                        }, CancellationToken);

                    _logger.LogInformation(
                        $"SQL Server firewall rule '{AzurePaaSInstallJob.INSTALLER_FIREWALL_RULE_NAME}' updated to allow {clientIp}.");
                    return true;
                }
                catch (Exception ex) when (!CancellationToken.IsCancellationRequested)
                {
                    _logger.LogError(
                        $"Could not update the SQL Server firewall rule to allow {clientIp}: {ex.Message}. " +
                        $"Add a rule named '{AzurePaaSInstallJob.INSTALLER_FIREWALL_RULE_NAME}' for {clientIp} by hand and re-run the installer.");
                    return false;
                }
            };
        }

        FileInfo GetInstallerExe(LocalStorageBlobInfo localStorageBlobInfo, InstallPackageWorkspace workspace)
        {
            CancellationToken.ThrowIfCancellationRequested();
            // Get control-panel
            FileInfo installerExeFile = null;
            DirectoryInfo zipContentsDirControlPanel = null;
            try
            {
                zipContentsDirControlPanel = workspace.Unzip(localStorageBlobInfo, CancellationToken);
            }
            catch (Exception ex) when (!CancellationToken.IsCancellationRequested)
            {
                // Give context to the error
                throw new ApplicationException($"Could not extract control-panel app: '{ex.Message}'");
            }


            // Try and find new EXE name 1st
            foreach (var item in zipContentsDirControlPanel.GetFiles(InstallerConstants.FILENAME_EXE_INSTALLER))
            {
                if (item.Name.ToLower() == InstallerConstants.FILENAME_EXE_INSTALLER.ToLower()) installerExeFile = item;
            }

            if (installerExeFile == null)
            {
                throw new ApplicationException($"Could not find installer EXE in control-panel app");
            }
            return installerExeFile;
        }

        async Task<LocalStorageInstallSourceInfo> GetSolutionFromSource(
            InstallPackageWorkspace workspace,
            SubscriptionResource subscription,
            AutomationAccountResource automationAccount,
            bool downloadReleaseOnly)
        {
            AppServiceContentInstallJob appServiceContentInstallJob = null;
            if (this.Config.DownloadLatestStable)
            {
                // Download webjobs from blob storage. Optionally install.
                appServiceContentInstallJob = new DownloadLatestAppServiceContentInstallJob(_logger, subscription, _softwareConfig, _proxyConfig, this.Config, downloadReleaseOnly, automationAccount, workspace);
            }
            else
            {
                // Use local sources. Optionally install.
                var staged = await workspace.StageLocalPackagesAsync(this.Config.LocalSourceOverride, CancellationToken);
                appServiceContentInstallJob = new UseLocalAppServiceContentInstallJob(_logger, subscription, staged, _proxyConfig, this.Config, downloadReleaseOnly, automationAccount, workspace);
            }

            appServiceContentInstallJob.CancellationToken = CancellationToken;
            await appServiceContentInstallJob.Install();

            return appServiceContentInstallJob.LocalStorageInstallSourceInfo;
        }

        // Bind cleanup to the same deployment as the portal in one write. Legacy profiling variables
        // and SQLCredential can survive both a database move and a switch to Entra authentication.
        internal static AutomationVariableCreateOrUpdateContent MaintenanceTarget(DatabasePaaSInfo dbInfo)
        {
            var target = JsonSerializer.Serialize(new
            {
                Server = dbInfo.Server.Data.FullyQualifiedDomainName,
                Database = dbInfo.Database.Data.Name,
                UseManagedIdentity = dbInfo.AuthMethod == SqlConnectionAuthMethod.EntraId
            });
            return new AutomationVariableCreateOrUpdateContent("DatabaseMaintenanceTarget")
            {
                Value = JsonSerializer.Serialize(target), // Automation stores a JSON-encoded string asset.
                IsEncrypted = false,
                Description = "Installer-managed SQL target and authentication mode for Database_Maintenance"
            };
        }

        internal static async Task SetMaintenanceTargetAsync(AutomationVariableCollection variables,
            AutomationVariableCreateOrUpdateContent target, CancellationToken cancellationToken)
        {
            try
            {
                await variables.CreateOrUpdateAsync(WaitUntil.Completed, target.Name, target, cancellationToken);
            }
            catch (ArgumentNullException ex) when (ex.ParamName == "resourceId")
            {
                // Azure/azure-sdk-for-net#34261: a successful PUT can return a null id. Verify the
                // stored string (not its JSON escaping) before publishing a job that can delete history.
                var stored = (await variables.GetAsync(target.Name, cancellationToken)).Value.Data.Value;
                if (string.IsNullOrWhiteSpace(stored) ||
                    JsonSerializer.Deserialize<string>(stored) != JsonSerializer.Deserialize<string>(target.Value))
                    throw new InvalidOperationException("Automation did not confirm the requested maintenance target.", ex);
            }
        }

        async Task InstallSolutionContent(
            LocalStorageInstallSourceInfo solutionSources,
            InstallPackageWorkspace workspace,
            SubscriptionResource subscription,
            AutomationAccountResource automationAccount)
        {
            var installJob = new UseLocalAppServiceContentInstallJob(
                _logger,
                subscription,
                solutionSources,
                _proxyConfig,
                this.Config,
                downloadReleaseOnly: false,
                automationAccount: automationAccount,
                workspace: workspace);
            installJob.CancellationToken = CancellationToken;
            await installJob.Install();
        }

        internal async Task ConfigureWebApp(WebSiteResource webApp, AppServicePlanResource appServicePlan, string sqlConnectionString,
            string storageConnectionString, CognitiveServicesInfo cognitiveServicesInfo, FoundryPromptInfo foundryPromptInfo,
            AppInsightsInfo appInsights, string serviceBusConnectionString, Uri keyVaultUri)
        {
            // App settings
            var url = $"https://{webApp.Data.HostNames.First()}/";

            var appSettings = new AppServiceConfigurationDictionary();
            appSettings.Properties.Add("WebAppURL", url);
            appSettings.Properties.Add("ClientID", this.Config.RuntimeAccountOffice365.ClientId);
            appSettings.Properties.Add("ClientSecret", this.Config.RuntimeAccountOffice365.Secret);
            appSettings.Properties.Add("TenantGUID", this.Config.RuntimeAccountOffice365.DirectoryId);
            appSettings.Properties.Add("KeyVaultURL", keyVaultUri.ToString());
            appSettings.Properties.Add("WEBSITE_LOAD_USER_PROFILE", "1");       // So certificate loading works - https://learn.microsoft.com/en-us/azure/app-service/reference-app-settings?tabs=kudu%2Cdotnet#build-automation

            // App Insights REST calls have sometimes failed. If they did & we have no config, just don't update this bit of the config & they'll have to do it manually
            if (!string.IsNullOrEmpty(appInsights?.ConnectionString))
            {
                appSettings.Properties.Add("AppInsightsConnectionString", appInsights.ConnectionString);
            }

            if (this.Config.CognitiveServicesEnabled)
            {
                appSettings.Properties.Add("CognitiveEndpoint", cognitiveServicesInfo.Endpoint);
                appSettings.Properties.Add("CognitiveKey", cognitiveServicesInfo.Key);
            }
            else
            {
                appSettings.Properties.Add("CognitiveEndpoint", string.Empty);
                appSettings.Properties.Add("CognitiveKey", string.Empty);
            }

            // These settings are always installer-managed. Writing empty values when disabled clears
            // settings from older deployments without deleting the Azure OpenAI resource or deployment.
            AddOpenAIAppSettings(appSettings.Properties, this.Config, foundryPromptInfo);

            AddImportSelectionAppSettings(appSettings.Properties, this.Config.SolutionConfig.ImportTaskSettings);
            appSettings.Properties.Add("EnableDefaultHealthChecks", (this.Config.HealthMonitoring?.Enabled == true).ToString());
            if (this.Config.TeamsMaxChannelsPerTeamPerCycle < 0)
                throw new InvalidOperationException("TeamsMaxChannelsPerTeamPerCycle must be zero or positive.");
            appSettings.Properties.Add("TeamsMaxChannelsPerTeamPerCycle",
                this.Config.TeamsMaxChannelsPerTeamPerCycle.ToString(System.Globalization.CultureInfo.InvariantCulture));

            if (this.Config.SolutionConfig.ImportTaskSettings.CopilotCostManagement)
            {
                _logger.LogInformation(CopilotCostConnectionSetupMessage);
            }

            // When private VNet is enabled, ensure the app service routes all outbound traffic through
            // the VNet so that private DNS zones resolve Azure PaaS hostnames to private endpoint IPs.
            //
            // Both keys are written in BOTH branches, so they are always installer-managed. That matters
            // because PreserveUnmanagedAppSettings only fills in keys the installer does not write:
            // if these were written solely in the enabled branch, disabling VNet on a later run would
            // leave the previous values in place instead of clearing them - the merge would preserve
            // exactly the setting the operator had just turned off. Writing empty values keeps
            // "disabled" an explicit, enforced state rather than an absence.
            if (this.Config.NetworkConfig?.Enabled == true)
            {
                appSettings.Properties.Add("WEBSITE_VNET_ROUTE_ALL", "1");
                appSettings.Properties.Add("WEBSITE_DNS_SERVER", "168.63.129.16"); // Azure DNS for private DNS zone resolution
                _logger.LogInformation("Private VNet enabled: app service will route all traffic through VNet for private endpoint DNS resolution.");
            }
            else
            {
                appSettings.Properties.Add("WEBSITE_VNET_ROUTE_ALL", string.Empty);
                appSettings.Properties.Add("WEBSITE_DNS_SERVER", string.Empty);
            }

            // Connection strings
            if (string.IsNullOrWhiteSpace(serviceBusConnectionString))
            {
                _logger.LogInformation("Service Bus is disabled; the App Service will not have a 'ServiceBus' connection string.");
            }

            // An upgrade captured both collections before the backend changed the existing site. A new site
            // can only be read after creation. Consume the snapshot once; the writes are separate ARM requests.
            await PreflightExistingSiteAsync(webApp);
            var snapshot = _siteConfiguration;
            _siteConfiguration = null;
            PreserveUnmanagedAppSettings(snapshot.AppSettings, appSettings);
            var connectionStrings = snapshot.UnmanagedConnectionStrings;
            connectionStrings.Properties.Add(SqlConnectionName, new ConnStringValueTypePair(sqlConnectionString, ConnectionStringType.SqlAzure));
            foreach (var name in StorageConnectionNames)
                connectionStrings.Properties.Add(name, new ConnStringValueTypePair(storageConnectionString, ConnectionStringType.Custom));
            if (!string.IsNullOrWhiteSpace(serviceBusConnectionString))
                connectionStrings.Properties.Add(ServiceBusConnectionName, new ConnStringValueTypePair(serviceBusConnectionString, ConnectionStringType.Custom));

            await RunConfigurationStepAsync("site configuration", token => UpdatePostCreateSiteConfigAsync(webApp, appServicePlan, token), CancellationToken);
            await WriteApplicationSettingsAsync(webApp, appSettings, CancellationToken);
            await RunConfigurationStepAsync("connection strings", token => webApp.UpdateConnectionStringsAsync(connectionStrings, token), CancellationToken);

            _logger.LogInformation("App Service connection-strings & app-settings configured");
        }

        private async Task UpdatePostCreateSiteConfigAsync(WebSiteResource webApp, AppServicePlanResource appServicePlan, CancellationToken token)
        {
            var sku = appServicePlan?.Data?.Sku;
            try
            {
                await webApp.UpdateAsync(new SitePatchInfo { SiteConfig = BuildPostCreateSiteConfig(sku) }, token);
            }
            catch (RequestFailedException ex) when (AppServicePlanCapabilities.IsPlanCapabilityConflict(ex))
            {
                token.ThrowIfCancellationRequested();
                _logger.LogWarning(AppServicePlanCapabilities.BuildAlwaysOnUnsupportedWarning(appServicePlan?.Data?.Name ?? Config.AppServicePlanName, sku));
                await webApp.UpdateAsync(new SitePatchInfo { SiteConfig = BuildPostCreateSiteConfig(sku, includePlanSensitiveSettings: false) }, token);
            }
        }

        private const string SqlConnectionName = "SPOInsightsEntities";
        private const string ServiceBusConnectionName = "ServiceBus";
        private static readonly string[] StorageConnectionNames = { "AzureWebJobsDashboard", "AzureWebJobsStorage", "Storage" };
        // Redis was retired; ServiceBus is still ours even when disabled.
        private static readonly HashSet<string> OwnedConnectionNames = new HashSet<string>(StorageConnectionNames, StringComparer.OrdinalIgnoreCase)
            { SqlConnectionName, ServiceBusConnectionName, "Redis" };

        private sealed class SiteConfigurationSnapshot
        {
            public string SiteId { get; }
            public Dictionary<string, string> AppSettings { get; } = new Dictionary<string, string>();
            public ConnectionStringDictionary UnmanagedConnectionStrings { get; } = new ConnectionStringDictionary();
            public SiteConfigurationSnapshot(WebSiteResource site) { SiteId = site.Id.ToString(); }
        }

        private SiteConfigurationSnapshot _siteConfiguration;

        internal async Task PreflightExistingSiteAsync(WebSiteResource webApp)
        {
            CancellationToken.ThrowIfCancellationRequested();
            if (_siteConfiguration != null)
            {
                if (!string.Equals(_siteConfiguration.SiteId, webApp.Id.ToString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The configuration preflight was for a different App Service.");
                return;
            }

            var snapshot = new SiteConfigurationSnapshot(webApp);
            _logger.LogInformation("Reading App Service configuration. Avoid editing application settings or connection strings during deployment; their replacements use the values read here.");
            await CopyApplicationSettingsAsync(webApp, snapshot.AppSettings, CancellationToken, ConfigurationStep.PreflightRead);
            await ReadConfigurationPropertiesAsync("connection strings", webApp.GetConnectionStringsAsync, (entry, listed) =>
            {
                if (OwnedConnectionNames.Contains(entry.Name)) return;
                // The SDK defaults a missing type to the first enum value. Do not guess an operator's type or value.
                if (entry.Value.GetProperty("type").ValueKind != JsonValueKind.String ||
                    entry.Value.GetProperty("value").ValueKind != JsonValueKind.String)
                    throw new InvalidDataException();
                snapshot.UnmanagedConnectionStrings.Properties.Add(entry.Name, listed.Properties[entry.Name]);
            }, CancellationToken, ConfigurationStep.PreflightRead);
            CancellationToken.ThrowIfCancellationRequested();
            _siteConfiguration = snapshot;
        }

        private enum ConfigurationStep { Update, Read, PreflightRead }

        private static Task CopyApplicationSettingsAsync(WebSiteResource webApp, IDictionary<string, string> destination, CancellationToken token, ConfigurationStep read)
            => ReadConfigurationPropertiesAsync("application settings", webApp.GetApplicationSettingsAsync, (entry, listed) =>
            {
                if (entry.Value.ValueKind != JsonValueKind.String) throw new InvalidDataException();
                destination.Add(entry.Name, listed.Properties[entry.Name]);
            }, token, read);

        private static Task WriteApplicationSettingsAsync(WebSiteResource webApp, AppServiceConfigurationDictionary settings, CancellationToken token)
            => RunConfigurationStepAsync("application settings", ct => webApp.UpdateApplicationSettingsAsync(settings, ct), token);

        private static Task ReadConfigurationPropertiesAsync<T>(string collection, Func<CancellationToken, Task<Response<T>>> list,
            Action<JsonProperty, T> preserve, CancellationToken cancellationToken, ConfigurationStep read)
        {
            return RunConfigurationStepAsync(collection, async token =>
            {
                var listed = await list(token);
                // Both SDK models can turn missing/null properties into an empty dictionary. Only an explicit {} is empty.
                using (var body = JsonDocument.Parse(listed.GetRawResponse().Content.ToMemory()))
                {
                    foreach (var entry in body.RootElement.GetProperty("properties").EnumerateObject())
                        preserve(entry, listed.Value);
                }
            }, cancellationToken, read);
        }

        private static async Task RunConfigurationStepAsync(string section, Func<CancellationToken, Task> step, CancellationToken token,
            ConfigurationStep kind = ConfigurationStep.Update)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await step(token);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                token.ThrowIfCancellationRequested();
                if (ex is RequestFailedException response && response.Status >= 100 && response.Status <= 599)
                    throw ConfigurationHttpException.ForStep(section, kind, response);
                throw new InvalidOperationException(ConfigurationFailureMessage(section, kind, ex.GetType().Name));
            }
        }

        private static string ConfigurationFailureMessage(string section, ConfigurationStep kind, string reason, bool checkAccess = false)
        {
            if (kind == ConfigurationStep.Update)
                return $"Could not update the App Service {section} ({reason}).";
            var beforeWrites = kind == ConfigurationStep.PreflightRead ? " No replacement was sent." : "";
            var advice = checkAccess ? "Check the installer's access and retry." : "Verify that Azure can return the complete collection and retry.";
            return $"Could not read the existing App Service {section} ({reason}).{beforeWrites} {advice}";
        }

        // Only this exception has a message safe for the final cleanup log. Do not retain the SDK exception:
        // its message and inner exceptions can contain response bodies and operator settings.
        private sealed class ConfigurationHttpException : InvalidOperationException
        {
            private ConfigurationHttpException(string message) : base(message) { }

            public static ConfigurationHttpException ForStep(string section, ConfigurationStep kind, RequestFailedException response)
            {
                var code = response.ErrorCode;
                var lockOrPolicy = code == "ScopeLocked" || code == "RequestDisallowedByPolicy";
                var reason = $"HTTP {response.Status}" + (lockOrPolicy ? $", {code}" : "");
                var checkAccess = !lockOrPolicy && (response.Status == 401 || response.Status == 403);
                return new ConfigurationHttpException(ConfigurationFailureMessage(section, kind, reason, checkAccess));
            }
        }

        internal static string DescribeWebJobsCleanupFailure(Exception error)
        {
            const string unconfirmed = "could not confirm WEBJOBS_STOPPED was removed.";
            return error is ConfigurationHttpException response ? $"{unconfirmed} {response.Message}" : unconfirmed;
        }

        internal static void AddOpenAIAppSettings(IDictionary<string, string> properties, SolutionInstallConfig config,
            FoundryPromptInfo service)
        {
            foreach (var setting in FoundryPromptAppSettings.Build(config.FoundryPromptEnabled, service,
                config.FoundryPromptCategorisationEnabled))
                properties.Add(setting.Key, setting.Value);

            var content = config.ConversationContent ?? new Common.Entities.Installer.ConversationContentInstallConfig();
            foreach (var setting in content.ToAppSettings(config.FoundryPromptEnabled ? service?.Endpoint : null,
                config.FoundryPromptEnabled ? service?.Deployment : null))
                properties.Add(setting.Key, setting.Value);
        }

        internal const string CopilotCostConnectionSetupMessage =
            "Copilot credit history is enabled. A portal administrator with 'Portal.Administration' must connect "
            + "a delegated reader account from Administration > Connections > Copilot credit history (preview) in the web app. Configure "
            + "the Graph delegated read permissions and admin consent described there; the installer does not grant "
            + "them. Nothing is collected until that connection exists. Connection state is kept in "
            + "Azure Table storage on the solution's storage account.";

        /// <summary>
        /// Writes the App Service settings that carry the installer's import selection.
        /// </summary>
        /// <remarks>
        /// Every key is written on every run, enabled or not, so turning a toggle off in the installer clears it
        /// on the next deployment instead of <c>PreserveUnmanagedAppSettings</c> keeping the old value.
        /// The web app and the importer web-job run in the same App Service, so one set of settings serves both.
        /// </remarks>
        internal static void AddImportSelectionAppSettings(IDictionary<string, string> properties, Common.Entities.ImportTaskSettings settings)
        {
            properties.Add("ImportJobSettings", settings.ToSettingsString());

            // Office 365 Management Activity API feeds to subscribe to, derived from the selected
            // audit-based imports (Copilot => Audit.General, SharePoint audit => Audit.SharePoint).
            properties.Add("ContentTypesListAsString", settings.ToActivityApiContentTypesString());

            // Runtime switch for the Copilot credit history preview; mirrors the saved installer toggle.
            properties.Add(Common.Entities.Config.AppConfig.CopilotCostConnectionEnabledSettingName, settings.CopilotCostManagement ? "true" : "false");
        }

        public static SiteConfigProperties BuildPostCreateSiteConfig(AppServiceSkuDescription appServicePlanSku, bool includePlanSensitiveSettings = true)
        {
            var siteConfig = new SiteConfigProperties();

            if (includePlanSensitiveSettings && AppServicePlanCapabilities.SupportsAlwaysOn(appServicePlanSku))
            {
                siteConfig.IsAlwaysOn = true;
            }

            if (includePlanSensitiveSettings && AppServicePlanCapabilities.Supports64BitWorkerProcess(appServicePlanSku))
            {
                siteConfig.Use32BitWorkerProcess = false;
            }

            return siteConfig;
        }

        /// <summary>
        /// Copies any app setting the installer does not manage from the live App Service into the
        /// settings about to be written.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <c>UpdateApplicationSettingsAsync</c> REPLACES the whole collection - anything absent from the
        /// dictionary is deleted. The dictionary above is built from scratch on every run, so without this
        /// merge an upgrade silently wipes every setting an operator added by hand.
        /// </para>
        /// <para>
        /// That is not a small set. <c>AppConfig</c> reads around 37 app settings and the installer writes
        /// roughly a dozen; the rest are operator-tunable and would be lost on each upgrade - including
        /// <c>TenantDomain</c>, <c>StatsApiSecret</c>, <c>UseClientCertificate</c>, every import-tuning knob
        /// (<c>ImportAggressiveness</c>, <c>ChunkSize</c>, <c>MaxSqlCommitConcurrency</c>, the
        /// <c>CopilotInteractionHistory*</c> values...), and <c>UserGroupsFilter</c>.
        /// </para>
        /// <para>
        /// <c>UserGroupsFilter</c> is the one with a privacy consequence rather than a performance one: it is
        /// the only way to narrow Copilot interaction-history import to a pilot group, and it is not exposed
        /// in the installer UI, so it can ONLY have been set by hand. Erasing it silently widens that import
        /// to every enabled user - and where Cognitive Services is configured, their prompt text is then sent
        /// to Azure AI Language. A scope that disappears on upgrade is worse than one that was never set.
        /// </para>
        /// <para>
        /// Installer-managed keys deliberately win: this only fills in keys the installer is not writing, so
        /// a value the wizard is responsible for still gets refreshed. Keys that are conditional on a feature
        /// being enabled are written in BOTH branches (empty when off) precisely so they stay installer-owned
        /// and cannot be preserved back after the operator turns the feature off.
        /// </para>
        /// <para>
        /// A read failure is FATAL rather than swallowed. Continuing would run the replacing update with a
        /// dictionary that is missing every unmanaged key, which is exactly the data-loss this method exists
        /// to prevent - and it would do it silently, after logging a warning nobody reads until the tuning
        /// values have already gone. A site that genuinely has no settings yet returns an empty collection,
        /// not an error, so a first-time deployment is unaffected.
        /// </para>
        /// </remarks>
        private void PreserveUnmanagedAppSettings(IReadOnlyDictionary<string, string> existing, AppServiceConfigurationDictionary appSettings)
        {
            // The SDK dictionary distinguishes casing; Windows App Service settings do not. Never send a
            // stale spelling alongside the canonical managed value. Keep operator-only keys as supplied.
            var managed = new HashSet<string>(appSettings.Properties.Keys, StringComparer.OrdinalIgnoreCase);
            var preserved = new List<string>();
            foreach (var entry in existing)
            {
                if (managed.Contains(entry.Key)) continue;
                appSettings.Properties.Add(entry.Key, entry.Value);
                preserved.Add(entry.Key);
            }

            if (preserved.Count > 0)
            {
                // Names only - values can be secrets.
                _logger.LogInformation(
                    $"Preserved {preserved.Count} existing app setting(s) the installer does not manage: "
                    + string.Join(", ", preserved) + ".");
            }
        }
    }
}
