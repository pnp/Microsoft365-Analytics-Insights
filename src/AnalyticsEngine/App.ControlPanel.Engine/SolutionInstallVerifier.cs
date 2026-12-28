using App.ControlPanel.Engine.Entities;
using App.ControlPanel.Engine.InstallerTasks;
using App.ControlPanel.Engine.Models;
using App.ControlPanel.Engine.Prerequisites;
using Azure;
using Azure.Identity;
using Azure.ResourceManager;
using Azure.ResourceManager.KeyVault;
using Azure.ResourceManager.AppService;
using Azure.ResourceManager.Storage;
using CloudInstallEngine.Azure;
using CloudInstallEngine.Azure.InstallTasks;
using CloudInstallEngine.Models;
using Azure.ResourceManager.Resources;
using Azure.ResourceManager.Sql;
using Common.Entities;
using Common.Entities.Installer;
using DataUtils;
using DataUtils.Http;
using DataUtils.Sql;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine;
using WebJob.Office365ActivityImporter.Engine.ActivityAPI;
using WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory;
using WebJob.Office365ActivityImporter.Engine.Graph.UsageReports;
using static App.ControlPanel.Engine.Models.AutodetectedSqlDetails;

namespace App.ControlPanel.Engine
{
    /// <summary>
    /// All the tests we can run to make sure the installer will work
    /// </summary>
    public class SolutionInstallVerifier : BaseInstallProcess
    {
        protected TestConfiguration _testConfig;
        public SolutionInstallVerifier(SolutionInstallConfig config, ILogger logger, TestConfiguration testConfig)
            : base(config, logger)
        {
            this._testConfig = testConfig;
        }

        /// <summary>
        /// Test we might be able to install the solution.
        /// Run tests 1-by-1 and throw an exception if something serious is found.
        /// </summary>
        public async Task RunTests()
        {
            // Display warning if on old OS. 
            WindowsVersionCheck();
            _logger.LogInformation($"Starting installation/update tests...");

            // Validate the configuration itself first (names, accounts, region, etc.) so fundamental
            // mistakes are reported before we make any Azure calls.
            ReportConfigValidationIssues();
            foreach (var guidance in RuntimeSecretGuidance(Config))
                _logger.LogInformation(guidance);

            // When public access is disabled the data-plane checks below (DNS, Key Vault) only succeed
            // from a host with private-network line-of-sight to the resources - tell the operator up-front.
            if (PrivateNetworkGuidance.IsPrivateNetworkOnly(Config))
            {
                _logger.LogInformation(
                    $"Public network access is disabled for this deployment. Run 'Test Configuration' (and the install itself) " +
                    $"from a host with private-network line-of-sight to the resources - a VM on VNet '{Config.NetworkConfig?.VNetName}' " +
                    $"(or a peered VNet, VPN/ExpressRoute, or Azure Bastion-attached host) - otherwise public DNS may not resolve to " +
                    $"the private endpoint IPs and the DNS / Key Vault data-plane checks below will fail.");
            }

            // Check sub & az group if possible
            var (testRg, azCredsValid) = await GetResourceGroupIfValid();
            if (!azCredsValid)
                _logger.LogError("No valid Azure subscription information entered; can't test Azure configuration.");
            else
            {
                if (testRg == null)
                {
                    _logger.LogInformation($"No resource-group found with name {Config.ResourceGroupName}. Installer can try and create it but might not have permissions to do so - normally the RG is pre-created.");
                }
                else
                {
                    _logger.LogInformation($"Resource-group found with name {Config.ResourceGroupName}.");
                }
            }

            // Verify the existing App Service plan supports solution runtime features.
            await VerifyAppServicePlanCapabilities(testRg);

            // Verify the installer account can create RBAC role assignments
            // (Microsoft.Authorization/roleAssignments/write). Lacking this permission is the cause of
            // "...does not have authorization to perform action 'Microsoft.Authorization/roleAssignments/write'
            // over scope '/subscriptions/.../resourceGroups/...'" failures that abort an install part-way
            // through (e.g. when the installer account only has Contributor). Logs only; never throws.
            await VerifyInstallerCanAssignRoles(testRg, azCredsValid);

            // DNS resolution checks for the configured Azure resource hostnames. Catches the
            // "The remote name could not be resolved" class of failure (broken/limited DNS on the
            // installer host) up-front instead of letting it abort an install part-way through.
            await VerifyResourceDnsResolution(testRg);

            // The audit-import blob checkpoint is a runtime data-plane call from the App Service to Table
            // storage. Read the storage account's firewall from ARM (control plane) rather than probing from
            // the admin's machine, whose network path is not the App Service's network path.
            await VerifyStorageCheckpointFirewall(testRg);

            await VerifyPrivateNetworkLeftovers(testRg);

            // Key Vault data-plane reachability with the installer account (the exact call that failed
            // mid-install). Only runs when the vault already exists and installer credentials are present.
            await VerifyKeyVaultDataPlaneAccess(testRg);

            // Firewall tests
            await VerifySqlConnectivity(testRg);
            if (Config.NetworkConfig?.Enabled == true && !Config.NetworkConfig.AllowPublicAccess
                && string.IsNullOrWhiteSpace(Config.NetworkConfig.HybridWorkerVmResourceId))
                _logger.LogWarning("Weekly database maintenance cannot be scheduled for private SQL without a connected Hybrid Runbook Worker. Select the worker VM on Networking.");
            if (Config.NetworkConfig?.Enabled == true && !string.IsNullOrWhiteSpace(Config.NetworkConfig.HybridWorkerVmResourceId))
                _logger.LogInformation(DeploymentPrerequisites.HybridWorkerRuntime);

            var activityAccountErrs = Config.RuntimeAccountOffice365.GetValidationErrors();
            if (activityAccountErrs.Count > 0)
            {
                _logger.LogError("Can't test runtime account details...");
                foreach (var err in activityAccountErrs)
                {
                    _logger.LogError(err);
                }
            }
            else
            {
                await ExecuteReportFailureAndThrowExceptionIfCritical("Runtime account permission checks", () => VerifyRuntimeAccountAllAPIs());
            }
            // Misc checks
            WindowsVersionCheck();

            _logger.LogInformation("Tests completed.");
        }

        internal static IEnumerable<string> RuntimeSecretGuidance(SolutionInstallConfig config)
        {
            if (!string.IsNullOrWhiteSpace(config?.RuntimeAccountOffice365?.Secret)) yield break;

            var settings = config?.SolutionConfig?.ImportTaskSettings;
            if (settings?.GraphTeams != true && settings?.Calls != true) yield break;

            yield return "Test Configuration does not check the deployed runtime's client secret. If a secret is to be supplied during deployment, verify Service health afterwards.";
            if (settings.GraphTeams) yield return DeploymentPrerequisites.TeamsChannelContentSecretRequirement;
            if (settings.Calls) yield return DeploymentPrerequisites.TeamsCallRecordsSecretRequirement;
        }

        /// <summary>
        /// Run the SQL connectivity test, falling back to autodetecting the target from the installer
        /// configuration when no test target has been saved.
        /// </summary>
        /// <remarks>
        /// Previously this reported "Can't verify SQL Server access - configure a test target in solution
        /// tests configuration menu" whenever the Solution Tests Configuration form had never been opened,
        /// which is the common case: every detail needed to find the server is already in the configuration
        /// being tested, so making the operator open a second form and press Autodetect there was pure
        /// ceremony. The saved test target still wins when there is one, so a deliberately overridden
        /// target (a different server, or a SQL login that differs from the installer's) is never ignored.
        /// </remarks>
        async Task VerifySqlConnectivity(ResourceGroupResource testRg)
        {
            var savedTarget = SavedTestTargetWins(_testConfig);
            var connectionString = savedTarget ? _testConfig.SQLConnectionString : null;

            if (connectionString == null)
            {
                connectionString = await AutodetectSqlTestConnectionString(testRg);
            }

            if (string.IsNullOrEmpty(connectionString))
            {
                _logger.LogError("Can't verify SQL Server access - no SQL test target could be resolved. Configure one in the " +
                    "'Solution Tests Configuration' menu once SQL is created.");
                return;
            }

            bool reachable = false;
            await ExecuteAndReportFailure("SQL connectivity", async () => { reachable = await base.VerifySQL(connectionString); });
            if (reachable && !savedTarget && !string.IsNullOrWhiteSpace(Config.SQLServerDatabaseName))
                await ExecuteAndReportFailure("SQL upgrade readiness", () => VerifyUpgradeReadinessAsync(connectionString));
            if (reachable && !savedTarget && AzureSqlTokenAuth.NeedsAccessToken(connectionString)
                && !string.IsNullOrWhiteSpace(Config.AppServiceWebAppName) && !string.IsNullOrWhiteSpace(Config.SQLServerDatabaseName))
            {
                await ExecuteAndReportFailure("App Service SQL staging grants", () => VerifyAppServiceDdlGrantsAsync(connectionString));
            }
        }

        private async Task VerifyUpgradeReadinessAsync(string connectionString)
        {
            var target = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = Config.SQLServerDatabaseName };
            try
            {
                var estimate = await InteractionIdsUpgradeEstimate.ReadAsync(target.ConnectionString, CancellationToken);
                if (estimate?.Problem != null)
                    _logger.LogError("The SQL deployment identity cannot complete the interaction ID upgrade: {Problem}", estimate.Problem);
                if (estimate?.Resuming == true)
                    _logger.LogWarning("The interaction ID upgrade is running or was interrupted. Check the installer log before resuming. Leave the write guards in place.");
            }
            catch (SqlException ex) when (ex.Number == 4060 || ex.Number == 916 || ex.Number == 911)
            {
                _logger.LogInformation("The analytics database is not yet accessible to Test Configuration; SQL upgrade readiness was not checked.");
            }
        }

        private async Task VerifyAppServiceDdlGrantsAsync(string connectionString)
        {
            var builder = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = Config.SQLServerDatabaseName };
            using (var connection = AzureSqlTokenAuth.CreateConnection(builder.ConnectionString, CancellationToken))
            {
                try
                {
                    await connection.OpenAsync(CancellationToken);
                }
                catch (SqlException ex) when (ex.Number == 4060 || ex.Number == 916 || ex.Number == 911)
                {
                    _logger.LogInformation("The analytics database is not yet accessible to Test Configuration; the App Service SQL grants were not checked.");
                    return;
                }
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = SqlContainedUserScript.InspectAppServiceDdlGrantsSql;
                    cmd.Parameters.Add("@appServiceName", System.Data.SqlDbType.NVarChar, 128).Value = Config.AppServiceWebAppName;
                    var state = await cmd.ExecuteScalarAsync(CancellationToken);
                    if (state == null)
                        _logger.LogInformation("No visible Microsoft Entra database user matches the configured App Service. Its SQL grants could not be checked.");
                    else if ((int)state == -1)
                        _logger.LogWarning("The App Service SQL user still has a direct db_ddladmin grant. Rerun deployment to scope its runtime DDL to dbo.");
                    else if ((int)state == 0)
                        _logger.LogWarning($"The App Service SQL user is missing direct staging grants ({SqlContainedUserScript.AppServiceDdlGrants}). Rerun deployment or ask the database administrator to check the grants.");
                    else
                        _logger.LogInformation("The database user matching the App Service name has the expected direct SQL staging grants and no direct db_ddladmin grant. This check does not test sign-in as that identity.");
                }
            }
        }

        /// <summary>
        /// Whether a saved test target should be used as-is, rather than detecting one. A deliberately
        /// overridden target - a different server, or a SQL login that differs from the installer's - must
        /// never be silently replaced by autodetection.
        /// </summary>
        internal static bool SavedTestTargetWins(TestConfiguration testConfig) => testConfig != null && testConfig.IsValid;

        /// <summary>
        /// Work out a SQL connection string from the configuration under test, so a connectivity test can
        /// run without the operator having saved one by hand first. Never throws - a failed autodetection
        /// only means the connectivity test is skipped, and must not abort the rest of the tests.
        /// </summary>
        async Task<string> AutodetectSqlTestConnectionString(ResourceGroupResource testRg)
        {
            if (!ConfigIsReadyForSqlAutodetection(Config))
            {
                _logger.LogInformation("No SQL test target is configured, and the configuration does not yet have everything " +
                    "needed to detect one (an installer account, subscription, resource-group and SQL Server name).");
                return null;
            }

            if (testRg == null)
            {
                _logger.LogInformation($"No SQL test target is configured, and resource-group '{Config.ResourceGroupName}' was not " +
                    "found, so the SQL Server details can't be detected.");
                return null;
            }

            _logger.LogInformation("No SQL test target is configured - detecting one from this configuration...");

            try
            {
                var detected = await GetSqlDetails(testRg, Config.SQLServerAdminPassword);

                // Server-level, with no database selected: exactly what the saved test target uses. A
                // configuration test legitimately runs before the database exists, so naming the catalog
                // here would turn a healthy pre-install check into a "cannot open database" failure.
                var connectionString = detected?.Sql?.ConnectionString;

                if (!string.IsNullOrEmpty(connectionString))
                {
                    _logger.LogInformation($"Detected SQL test target '{StringUtils.RedactSqlConnectionString(connectionString)}'. " +
                        "Save it in 'Solution Tests Configuration' if you want to test a different server or login.");
                }

                return connectionString;
            }
            catch (Exception ex)
            {
                _logger.LogError($"Couldn't detect the SQL Server details for the connectivity test: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Return SQL details so connectivity tests can run against an existing server.
        /// We cannot read back the SQL password, so it must come from config - unless the deployment uses
        /// Microsoft Entra ID authentication, in which case there is no password at all (issue #117).
        /// </summary>
        public async Task<AutodetectedSqlDetails> GetSqlDetails(string sqlPassword)
        {
            var (testRg, _) = await GetResourceGroupIfValid();
            if (testRg == null)
            {
                _logger.LogError($"Can't find resource-group '{Config.ResourceGroupName}'");
                return null;
            }

            return await GetSqlDetails(testRg, sqlPassword);
        }

        /// <summary>
        /// As <see cref="GetSqlDetails(string)"/>, for a resource-group that has already been resolved.
        /// </summary>
        /// <remarks>
        /// Exists so the configuration test can detect its own SQL target without paying for a second
        /// subscription/resource-group round trip, which it has already made by the time it gets here.
        /// </remarks>
        async Task<AutodetectedSqlDetails> GetSqlDetails(ResourceGroupResource testRg, string sqlPassword)
        {
            if (testRg == null)
            {
                throw new ArgumentNullException(nameof(testRg));
            }

            SqlDetails sqlInfo = null;
            var sqlServer = testRg.GetSqlServers().AsEnumerable().Where(s => s.Data.Name == Config.SQLServerName).SingleOrDefault();
            if (sqlServer == null)
            {
                _logger.LogError($"Can't find SQL Server with name '{Config.SQLServerName}' in resource-group '{testRg.Data.Name}'");
            }
            else
            {
                var decision = await SqlServerAuthReader.DetectAsync(sqlServer, sqlPassword, Config.SqlAuthMode, _logger,
                    await ResolveInstallerObjectIdForDiagnostics(),
                    Config.SQLEntraDatabaseUsers != null && Config.SQLEntraDatabaseUsers.Count > 0);
                sqlInfo = new SqlDetails
                {
                    SqlFqdn = sqlServer.Data.FullyQualifiedDomainName,
                    AuthMethod = decision.Method,
                    SqlPassword = decision.UsesEntraId ? null : sqlPassword,
                    SqlUsername = decision.UsesEntraId ? null : sqlServer.Data.AdministratorLogin
                };
                if (!decision.UsesEntraId)
                    DatabasePaaSInfo.EnsureSqlLoginUsable(sqlInfo.SqlFqdn, sqlInfo.SqlUsername, sqlInfo.SqlPassword);
            }

            return new AutodetectedSqlDetails { Sql = sqlInfo };
        }

        /// <summary>
        /// Object ID of the installer's own service principal, for diagnostics only.
        /// </summary>
        /// <remarks>
        /// Lets the SQL authentication report say whether the installer is actually this server's Microsoft
        /// Entra administrator, which is the difference between "will connect" and "will be rejected with a
        /// login error naming no principal". Never fatal - a failure here just means the question goes
        /// unanswered, so a configuration test is not broken by a diagnostic.
        /// </remarks>
        async Task<Guid> ResolveInstallerObjectIdForDiagnostics()
        {
            var account = Config?.InstallerAccount;
            if (account == null
                || string.IsNullOrWhiteSpace(account.DirectoryId)
                || string.IsNullOrWhiteSpace(account.ClientId)
                || string.IsNullOrWhiteSpace(account.Secret))
            {
                return Guid.Empty;
            }

            try
            {
                var raw = await ServicePrincipalResolver.GetObjectIdFromClientCredentials(
                    account.DirectoryId, account.ClientId, account.Secret);

                Guid parsed;
                return Guid.TryParse(raw, out parsed) ? parsed : Guid.Empty;
            }
            catch (Exception)
            {
                return Guid.Empty;
            }
        }

        /// <summary>
        /// Do we have enough config to autodetect SQL connectivity details?
        /// </summary>
        public static bool ConfigIsReadyForSqlAutodetection(SolutionInstallConfig config)        {
            if (config == null) return false;

            var installerAccErrors = config.InstallerAccount?.GetValidationErrors();
            return installerAccErrors != null && installerAccErrors.Count == 0
                && !string.IsNullOrEmpty(config.ResourceGroupName)
                && config.Subscription != null && config.Subscription.IsValidSubscription
                && !string.IsNullOrEmpty(config.SQLServerName);
        }

        async Task<(ResourceGroupResource, bool)> GetResourceGroupIfValid()
        {
            if (Config.Subscription != null && Config.Subscription.IsValidSubscription)
            {
                var creds = new ClientSecretCredential(Config.InstallerAccount.DirectoryId, Config.InstallerAccount.ClientId, Config.InstallerAccount.Secret);

                var client = new ArmClient(creds);
                var allSubs = client.GetSubscriptions().ToList();
                var subscription = allSubs.Where(sub => sub.Data.SubscriptionId == Config.Subscription.SubId).SingleOrDefault();
                if (subscription == null)
                {
                    _logger.LogError($"Can't find subscription ID '{Config.Subscription.SubId}' (name '{Config.Subscription.DisplayName}') using installer Azure AD account '{Config.InstallerAccount.ClientId}'.");
                }
                else
                {
                    _logger.LogInformation($"Authenticating & selecting subscription '{Config.Subscription.DisplayName}'...");

                    var sub = AzureInstallJob.FromTokenCredential(creds, Config.Subscription.SubId);
                    await AzureResourceProviderPreflight.CheckAsync(sub, Config, _logger);
                    var rgTestOnlyJob = new ResourceGroupTestOnlyInstallJob(_logger, Config.AzureLocation, sub, Config.ResourceGroupName);

                    // Try and get Az group
                    var success = await ExecuteAndReportFailure("Get/Create Azure Resource Group", async () => await rgTestOnlyJob.Install());
                    if (success)
                        return (rgTestOnlyJob.ResourceGroupFound, true);

                }
            }
            return (null, false);
        }

        /// <summary>
        /// Warn when an existing App Service plan cannot run Always On / 64-bit workers so Test Configuration
        /// catches under-provisioned plans before the install writes App Service settings. Unverifiable reads warn;
        /// caller cancellation still stops the check.
        /// </summary>
        internal async Task VerifyAppServicePlanCapabilities(ResourceGroupResource testRg)
        {
            CancellationToken.ThrowIfCancellationRequested();
            if (testRg == null)
            {
                _logger.LogInformation("Skipping App Service plan capability check - resource group is not available.");
                return;
            }

            var planName = string.IsNullOrWhiteSpace(Config.AppServicePlanName) ? Config.AppServiceWebAppName : Config.AppServicePlanName;
            if (string.IsNullOrWhiteSpace(planName))
            {
                _logger.LogInformation("Skipping App Service plan capability check - no App Service plan name is configured.");
                return;
            }

            try
            {
                var expectedGroup = ResourceGroupResource.CreateResourceIdentifier(Config.Subscription.SubId, Config.ResourceGroupName);
                if (!testRg.HasData || !expectedGroup.Equals(testRg.Id))
                    throw new InvalidOperationException("Azure did not return the configured resource group. Verify the subscription and resource group, then retry.");
                // Check the plan the install will really use: an existing web app keeps the plan it runs on, whatever the
                // configured plan name (earlier installers named that plan after the web app).
                var hosting = await AppServiceResourceLookup.DiscoverHostingAsync(testRg, Config.AppServiceWebAppName, planName, CancellationToken);
                var plan = hosting.Plan;
                if (plan == null)
                {
                    _logger.LogInformation($"App Service plan '{planName}' not found yet; the installer will request a new plan. There is no existing tier to check.");
                    return;
                }
                if (!string.Equals(plan.Data.Name, planName, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation($"App Service '{Config.AppServiceWebAppName}' runs on plan '{plan.Data.Name}', which the install keeps. " +
                        $"The configured plan name '{planName}' is only used when the installer creates the web app.");
                }

                if (!AppServicePlanCapabilities.SupportsAlwaysOn(plan.Data.Sku))
                {
                    _logger.LogWarning(AppServicePlanCapabilities.BuildAlwaysOnUnsupportedWarning(plan.Data.Name, plan.Data.Sku));
                }
                else
                {
                    _logger.LogInformation($"App Service plan '{plan.Data.Name}' tier '{AppServicePlanCapabilities.GetDisplayTier(plan.Data.Sku)}' supports Always On and 64-bit workers.");
                }
            }
            catch (Exception ex)
            {
                CancellationToken.ThrowIfCancellationRequested();
                _logger.LogWarning($"Could not check App Service plan '{planName}' capabilities: {ex.Message}");
            }
        }

        #region Configuration & Key Vault checks

        /// <summary>
        /// Run the same configuration validation the installer uses and log any issues up-front, so
        /// fundamental mistakes (missing names, accounts, region, etc.) are reported before any Azure calls.
        /// Logs only; never throws.
        /// </summary>
        void ReportConfigValidationIssues()
        {
            try
            {
                var errors = Config?.ValidatInputAndGetErrors();
                if (errors != null && errors.Count > 0)
                {
                    _logger.LogError($"Configuration validation found {errors.Count} issue(s) that may block installation:");
                    foreach (var e in errors)
                    {
                        _logger.LogError($"  - {e}");
                    }
                }
                else
                {
                    _logger.LogInformation("Configuration validation passed - no issues found.");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Could not run configuration validation: {ex.Message}");
            }
        }

        /// <summary>
        /// Probe the Key Vault data-plane endpoint with the installer account - the exact call
        /// (<c>KeyVaultSecretAddTask</c>) that aborts an install when DNS/network to
        /// <c>&lt;vault&gt;.vault.azure.net</c> is broken. Only runs when the vault already exists and the
        /// installer credentials are present, so it never false-alarms on a fresh install. Logs only; never throws.
        /// </summary>
        async Task VerifyKeyVaultDataPlaneAccess(ResourceGroupResource testRg)
        {
            if (Config == null || string.IsNullOrWhiteSpace(Config.KeyVaultName)) return;

            var installerErrs = Config.InstallerAccount?.GetValidationErrors();
            if (installerErrs == null || installerErrs.Count > 0)
            {
                _logger.LogInformation("Skipping Key Vault data-plane reachability check - installer account details are incomplete.");
                return;
            }

            if (testRg == null)
            {
                _logger.LogInformation("Skipping Key Vault data-plane reachability check - resource group is not available.");
                return;
            }

            KeyVaultResource vault;
            try
            {
                vault = testRg.GetKeyVaults().AsEnumerable().Where(v => v.Data.Name == Config.KeyVaultName).SingleOrDefault();
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Could not enumerate key vaults to check '{Config.KeyVaultName}': {ex.Message}");
                return;
            }

            if (vault == null)
            {
                _logger.LogInformation($"Key Vault '{Config.KeyVaultName}' not found yet; skipping data-plane reachability check (it will be created during install).");
                return;
            }

            _logger.LogInformation($"Checking Key Vault data-plane access to '{Config.KeyVaultName}' with the installer account...");

            var creds = new ClientSecretCredential(Config.InstallerAccount.DirectoryId, Config.InstallerAccount.ClientId, Config.InstallerAccount.Secret);
            var result = await KeyVaultDataPlaneProbe.TryReadAsync(Config.KeyVaultName, creds);

            switch (result.Status)
            {
                case KeyVaultProbeStatus.Reachable:
                    _logger.LogInformation($"Key Vault '{Config.KeyVaultName}' data-plane is reachable and the installer account can read secrets.");
                    break;

                case KeyVaultProbeStatus.TransportFailure:
                    var transportGuidance = PrivateNetworkGuidance.IsPrivateNetworkOnly(Config)
                        ? PrivateNetworkGuidance.BuildVmOnVNetGuidance("reaching the Key Vault", Config.NetworkConfig?.VNetName)
                        : $"Check DNS / network / firewall connectivity from this host to '{Config.KeyVaultName}.vault.azure.net'.";
                    _logger.LogError(
                        $"Could not reach Key Vault '{Config.KeyVaultName}' data-plane ({result.Message}). " +
                        $"This is the DNS/network failure that aborts secret upload during install. " + transportGuidance);
                    break;

                case KeyVaultProbeStatus.Unauthorized:
                    _logger.LogError(
                        $"Key Vault '{Config.KeyVaultName}' is reachable but the installer account was denied data-plane access (403): {result.Message} " +
                        $"Ensure the installer app registration has a Key Vault access policy granting secret Get/List/Set, " +
                        $"and that any vault firewall allows this host's IP.");
                    break;

                default:
                    _logger.LogError($"Unexpected error checking Key Vault '{Config.KeyVaultName}' data-plane access: {result.Message}");
                    break;
            }
        }

        #endregion

        #region Azure RBAC permission checks

        /// <summary>
        /// Check the installer service principal is actually allowed to create Azure RBAC role assignments
        /// (<c>Microsoft.Authorization/roleAssignments/write</c>) at the deployment scope - the permission whose
        /// absence aborts an install with "...does not have authorization to perform action
        /// 'Microsoft.Authorization/roleAssignments/write' over scope '/subscriptions/.../resourceGroups/...'".
        /// Checks at the resource-group scope when it exists (the exact scope the install writes to), otherwise at
        /// the subscription scope. Permissions are inherited, so a subscription-level grant is detected at the RG
        /// scope too. Logs only; never throws.
        /// </summary>
        async Task VerifyInstallerCanAssignRoles(ResourceGroupResource testRg, bool azCredsValid)
        {
            if (!azCredsValid)
            {
                // No usable subscription / credentials - already reported above; nothing to check against.
                return;
            }

            var installerErrs = Config.InstallerAccount?.GetValidationErrors();
            if (installerErrs == null || installerErrs.Count > 0)
            {
                _logger.LogInformation("Skipping installer role-assignment permission check - installer account details are incomplete.");
                return;
            }

            if (Config.Subscription == null || !Config.Subscription.IsValidSubscription)
            {
                _logger.LogInformation("Skipping installer role-assignment permission check - no valid subscription is configured.");
                return;
            }

            string scopeId;
            string scopeDescription;
            if (testRg != null)
            {
                scopeId = testRg.Id.ToString();
                scopeDescription = $"resource group '{Config.ResourceGroupName}'";
            }
            else
            {
                scopeId = $"/subscriptions/{Config.Subscription.SubId}";
                scopeDescription = $"subscription '{Config.Subscription.DisplayName}'";
            }

            _logger.LogInformation($"Checking the installer account can create Azure role assignments on {scopeDescription}...");

            var creds = new ClientSecretCredential(Config.InstallerAccount.DirectoryId, Config.InstallerAccount.ClientId, Config.InstallerAccount.Secret);
            var result = await RbacPermissionProbe.CanAssignRolesAsync(scopeId, creds);

            switch (result.Status)
            {
                case RbacAssignmentProbeStatus.CanAssignRoles:
                    _logger.LogInformation($"Installer account can create role assignments on {scopeDescription} - the RBAC assignment step should succeed.");
                    break;

                case RbacAssignmentProbeStatus.CannotAssignRoles:
                    _logger.LogError(
                        $"The installer account ('{Config.InstallerAccount.ClientId}') does NOT have permission to create Azure role assignments " +
                        $"(action '{RbacPermissionProbe.RoleAssignmentWriteAction}') on {scopeDescription}. " +
                        $"The install will fail part-way through with an error like \"...does not have authorization to perform action " +
                        $"'Microsoft.Authorization/roleAssignments/write' over scope '/subscriptions/.../resourceGroups/...'\". " +
                        $"Grant the installer app registration the 'Owner' or 'User Access Administrator' (or 'Role Based Access Control Administrator') role " +
                        $"on {scopeDescription} (or the subscription) and re-run. Note: 'Contributor' is NOT sufficient - it explicitly excludes role-assignment writes.");
                    break;

                case RbacAssignmentProbeStatus.TransportFailure:
                    var guidance = PrivateNetworkGuidance.IsPrivateNetworkOnly(Config)
                        ? PrivateNetworkGuidance.BuildVmOnVNetGuidance("checking installer role-assignment permissions", Config.NetworkConfig?.VNetName)
                        : "Check DNS / network / firewall connectivity from this host to 'management.azure.com'.";
                    _logger.LogError($"Could not check installer role-assignment permissions - Azure Resource Manager was unreachable ({result.Message}). " + guidance);
                    break;

                default:
                    _logger.LogWarning(
                        $"Could not determine whether the installer account can create role assignments on {scopeDescription}: {result.Message} " +
                        $"Ensure the installer account has 'Owner' or 'User Access Administrator' before installing.");
                    break;
            }
        }

        #endregion

        #region DNS resolution checks
        /// <summary>Public DNS suffix for each Azure PaaS resource the installer / runtime must resolve.</summary>
        private const string DNS_SUFFIX_KEY_VAULT = ".vault.azure.net";
        private const string DNS_SUFFIX_SQL = ".database.windows.net";
        private const string DNS_SUFFIX_STORAGE_BLOB = ".blob.core.windows.net";
        private const string DNS_SUFFIX_STORAGE_TABLE = ".table.core.windows.net";
        private const string DNS_SUFFIX_APP_SERVICE = ".azurewebsites.net";

        private const string DNS_SUFFIX_SERVICE_BUS = ".servicebus.windows.net";
        private const string DNS_SUFFIX_COGNITIVE = ".cognitiveservices.azure.com";

        /// <summary>
        /// Control host the installer always needs to resolve (ARM management plane). If even this fails,
        /// the installer host has no working DNS for Azure at all (broken DNS / no internet / proxy issue).
        /// </summary>
        private const string DNS_CONTROL_HOST = "management.azure.com";

        /// <summary>Max time to wait for a single DNS lookup before treating it as a failure.</summary>
        private static readonly TimeSpan _dnsLookupTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Resolve the public hostnames of the configured Azure resources so DNS / network problems on the
        /// installer host - the cause of "The remote name could not be resolved: '&lt;x&gt;.vault.azure.net'"
        /// install failures - are caught up-front rather than mid-install. Logs only; never throws.
        /// </summary>
        async Task VerifyResourceDnsResolution(ResourceGroupResource testRg)
        {
            _logger.LogInformation("Checking DNS resolution for configured Azure resource hostnames...");

            // First confirm the host can resolve Azure DNS at all. management.azure.com always exists, so a
            // failure here means broken DNS / no connectivity / proxy issue - every data-plane call will fail.
            var (controlOk, controlError) = await TryResolveHost(DNS_CONTROL_HOST);
            if (!controlOk)
            {
                _logger.LogError(
                    $"The installer host cannot resolve Azure DNS names (failed to resolve '{DNS_CONTROL_HOST}': {controlError}). " +
                    $"Installation will fail until DNS / network / proxy connectivity is fixed on this machine.");
            }

            var targets = BuildResourceDnsTargets(Config);
            if (targets.Count == 0)
            {
                _logger.LogInformation("No named Azure resources configured to DNS-check.");
                return;
            }

            var privateOnly = PrivateNetworkGuidance.IsPrivateNetworkOnly(Config);

            foreach (var target in targets)
            {
                // A target can carry more than one candidate hostname. Resolving any one of them proves
                // the resource is reachable, so only report a failure when all of them fail.
                var (ok, resolvedHost, failureDetail) = await TryResolveAnyHost(target.Fqdns);
                if (ok)
                {
                    _logger.LogInformation($"DNS OK: {target.Label} '{resolvedHost}' resolved.");
                    continue;
                }

                // "hostname 'x' (reason)" for a single candidate; "hostname - tried 'x' (reason), 'y' (reason)"
                // when there are several, so the admin can see every name that was attempted and why each failed.
                var failureDescription = target.Fqdns.Count == 1
                    ? $"hostname {failureDetail}"
                    : $"hostname - tried {failureDetail}";

                var hint = string.IsNullOrEmpty(target.FailureHint) ? string.Empty : " " + target.FailureHint;

                if (!controlOk)
                {
                    // Root cause already reported above; don't repeat the per-resource guidance.
                    _logger.LogError($"DNS check: could not resolve {target.Label} {failureDescription}.{hint}");
                }
                else if (privateOnly)
                {
                    // Public access disabled: the host must be on the VNet to resolve the private endpoint IP.
                    var message = $"DNS check: could not resolve {target.Label} {failureDescription}.{hint} " +
                        PrivateNetworkGuidance.BuildVmOnVNetGuidance($"reaching the {target.Label}", Config.NetworkConfig?.VNetName);

                    if (target.PrivateNetworkResolutionFailureIsWarning)
                    {
                        _logger.LogWarning(message);
                    }
                    else
                    {
                        _logger.LogError(message);
                    }
                }
                else
                {
                    // Public access path: if the resource already exists this is a real DNS / network problem
                    // that will break the install; if it has not been created yet, it is expected.
                    _logger.LogError(
                        $"DNS check: could not resolve {target.Label} {failureDescription}.{hint} " +
                        $"If this resource has not been created yet this is expected and can be ignored; " +
                        $"if it already exists, the installer host cannot reach it and data-plane steps " +
                        $"(e.g. Key Vault secret upload) will fail.");
                }
            }

            _logger.LogInformation("DNS resolution checks complete.");
        }

        async Task VerifyStorageCheckpointFirewall(ResourceGroupResource testRg)
        {
            if (testRg == null || string.IsNullOrWhiteSpace(Config?.StorageAccountName)) return;

            try
            {
                var response = await testRg.GetStorageAccountAsync(Config.StorageAccountName.Trim());
                var storage = response.Value;
                var result = EvaluateStorageCheckpointFirewall(
                    PrivateNetworkGuidance.IsPrivateNetworkOnly(Config),
                    storage.Data.PublicNetworkAccess?.ToString(),
                    storage.Data.NetworkRuleSet == null ? null : storage.Data.NetworkRuleSet.DefaultAction.ToString());

                if (result.Warns)
                {
                    _logger.LogWarning(result.Message);
                }
                else
                {
                    _logger.LogInformation(result.Message);
                }
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                _logger.LogInformation($"Storage account '{Config.StorageAccountName}' does not exist yet; skipping the storage firewall check.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Could not read storage account '{Config.StorageAccountName}' firewall settings from ARM: {ex.Message}");
            }
        }

        /// <summary>Lists private networking a public deployment no longer needs. Read-only; doesn't change the configuration.</summary>
        internal async Task VerifyPrivateNetworkLeftovers(ResourceGroupResource testRg)
        {
            if (testRg == null || Config.NetworkConfig?.Enabled == true) return;

            var groupId = testRg.Id.ToString();
            var manifest = Config.PrivateNetworking ?? new PrivateNetworkManifest();
            var advice = manifest.ResourceGroupId != null && !PrivateNetworkProvenance.Same(manifest.ResourceGroupId, groupId)
                ? PrivateNetworkCleanupAdvice.NotChecked(groupId, new InstallException("the saved networking record is for a different resource group"))
                : await PrivateNetworkCleanupClient.FromConfig(testRg, manifest, Config).CheckManualCleanup(CancellationToken);
            advice.LogHeadline(_logger, "below");
            advice.LogDetails(_logger);
        }

        public static StorageCheckpointFirewallEvaluation EvaluateStorageCheckpointFirewall(
            bool privateEndpointInstall, string publicNetworkAccess, string defaultAction)
        {
            if (privateEndpointInstall)
            {
                return StorageCheckpointFirewallEvaluation.Pass(
                    "Storage firewall check skipped: private-endpoint/VNet deployments are expected to restrict public storage access.");
            }

            var publicAccessDisabled = string.Equals(publicNetworkAccess, "Disabled", StringComparison.OrdinalIgnoreCase);
            var defaultDeny = string.Equals(defaultAction, "Deny", StringComparison.OrdinalIgnoreCase);

            if (!publicAccessDisabled && !defaultDeny)
            {
                return StorageCheckpointFirewallEvaluation.Pass(
                    "Storage firewall check passed: public storage access is enabled and the storage firewall default action is not Deny.");
            }

            var reason = publicAccessDisabled
                ? "public network access is Disabled"
                : "the storage firewall default action is Deny ('Enabled from selected virtual networks and IP addresses')";
            if (publicAccessDisabled && defaultDeny)
            {
                reason = "public network access is Disabled and the storage firewall default action is Deny";
            }

            return StorageCheckpointFirewallEvaluation.Warn(
                $"Storage account network rules will block the importer's Table storage because {reason}. " +
                "That Table endpoint holds the importer's runtime state (import schedule, delta tokens, Teams authorisation tokens) " +
                "as well as the audit blob checkpoint, so the Graph user import (and the Graph imports after it) would be deferred every cycle and Teams deep analytics could not be authorised. " +
                "On a public install the importer App Service reaches the storage account's Table endpoint from the same Azure region, " +
                "so storage IP allow-list rules do not apply to that traffic. Use 'Enabled from all networks' for a public install, " +
                "or use VNet integration with a Microsoft.Storage service endpoint / the private-endpoint deployment for stricter networking.");
        }

        /// <summary>
        /// Build the list of (resource, public-FQDN candidates) DNS targets for every resource that is both
        /// enabled and has a name configured. Pure string logic so it is unit-testable without any network
        /// access.
        /// </summary>
        public static List<ResourceDnsTarget> BuildResourceDnsTargets(SolutionInstallConfig config)
        {
            var targets = new List<ResourceDnsTarget>();
            if (config == null) return targets;

            void Add(string label, string name, string suffix)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    targets.Add(new ResourceDnsTarget(label, name.Trim() + suffix));
                }
            }

            Add("Key Vault", config.KeyVaultName, DNS_SUFFIX_KEY_VAULT);
            Add("SQL Server", config.SQLServerName, DNS_SUFFIX_SQL);
            Add("Storage account (blob)", config.StorageAccountName, DNS_SUFFIX_STORAGE_BLOB);
            // The audit-import blob checkpoint uses the storage account's Table endpoint, which has its own
            // private endpoint / DNS zone on private deployments - check it resolves too (see #207 / AzurePaaSInstallJob).
            Add("Storage account (table)", config.StorageAccountName, DNS_SUFFIX_STORAGE_TABLE);
            Add("App Service", config.AppServiceWebAppName, DNS_SUFFIX_APP_SERVICE);

            if (config.ServiceBusEnabled)
            {
                Add("Service Bus", config.ServiceBusName, DNS_SUFFIX_SERVICE_BUS);
            }
            if (config.CognitiveServicesEnabled)
            {
                Add("Cognitive Services", config.CognitiveServiceName, DNS_SUFFIX_COGNITIVE);
            }

            return targets;
        }


        /// <summary>
        /// Resolve the first host name that resolves out of <paramref name="hosts"/>. Returns
        /// (true, the host that resolved, null) on success, and (false, null, detail) when none resolve -
        /// where detail lists every candidate tried and why each failed.
        /// Reporting only the last candidate's error would hide, say, a timeout on the name that actually
        /// matters behind an NXDOMAIN on the legacy fallback. Never throws.
        /// </summary>
        static async Task<(bool ok, string resolvedHost, string failureDetail)> TryResolveAnyHost(IReadOnlyList<string> hosts)
        {
            var failures = new List<string>();
            foreach (var host in hosts)
            {
                var (ok, error) = await TryResolveHost(host);
                if (ok) return (true, host, null);
                failures.Add($"'{host}' ({error})");
            }
            return (false, null, string.Join(", ", failures));
        }

        /// <summary>
        /// Resolve a host name with a timeout. Returns (true, null) on success and (false, message) on
        /// failure or timeout. Never throws.
        /// </summary>
        static async Task<(bool ok, string error)> TryResolveHost(string host)
        {
            try
            {
                var lookup = Dns.GetHostAddressesAsync(host);
                var completed = await Task.WhenAny(lookup, Task.Delay(_dnsLookupTimeout));
                if (completed != lookup)
                {
                    return (false, $"DNS lookup timed out after {_dnsLookupTimeout.TotalSeconds:0}s");
                }

                var addresses = await lookup;   // also re-throws any lookup exception
                if (addresses != null && addresses.Length > 0)
                {
                    return (true, null);
                }
                return (false, "no IP addresses returned");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        #endregion

        void WindowsVersionCheck()
        {
            var os = System.Runtime.InteropServices.RuntimeInformation.OSDescription;

            var supportedOses = new List<string>() { "Windows 10", "Windows Server 2016", "Windows Server 2019" };
            var osIsSupported = false;
            foreach (var supportedOS in supportedOses)
            {
                if (os.Contains(supportedOS)) osIsSupported = true;
            }

            if (!osIsSupported)
                _logger.LogError("Unsupported operating-system detected: this may cause unexpected installer errors. "
                    + "Please run this application on Windows 10/Windows Server 2016 or above.");
        }

        async Task VerifyRuntimeAccountAllAPIs()
        {
            // Activity API test. Gated by ImportTaskSettings.UsesActivityApi (ActivityLog || Copilot ||
            // ImportPowerPlatform || ImportDlp) - the same condition the web-job runs its activity import on - so a
            // Copilot-only, Power-Platform-only or DLP-only tenant is checked here instead of being told "audit-data
            // not being targeted" (issue #329). Every Activity API call, the DLP feed's included, needs ActivityFeed.Read.
            if (Config.SolutionConfig.ImportTaskSettings.UsesActivityApi)
            {
                await VerifyActivityAPIImport(Config.RuntimeAccountOffice365.ClientId, Config.RuntimeAccountOffice365.DirectoryId, Config.RuntimeAccountOffice365.Secret);
            }
            else
                _logger.LogInformation("Skipping Activity API checks as audit-data not being targeted");

            if (Config.SolutionConfig.ImportTaskSettings.ImportDlp)
            {
                await VerifyDlpActivityApiPermission(Config.RuntimeAccountOffice365.ClientId, Config.RuntimeAccountOffice365.DirectoryId, Config.RuntimeAccountOffice365.Secret);
            }
            else
                _logger.LogInformation("Skipping verifying Office 365 Management APIs for DLP import as not being targeted");

            // Teams & Groups enumeration (All Graph tests). Individual tests skipped below
            await VerifyTeamsAndUserActivityImport(Config.RuntimeAccountOffice365.ClientId, Config.RuntimeAccountOffice365.DirectoryId, Config.RuntimeAccountOffice365.Secret);

            // Finally, say out loud which enabled imports Test Configuration could NOT check, so an admin is
            // never left assuming a green run proves every toggle is ready.
            ReportUnverifiedEnabledImports();
        }

        #region Import-toggle verification coverage

        /// <summary>
        /// Declares, for every <c>ImportTaskSettings</c> <c>[ImportProp]</c> toggle, whether Test Configuration
        /// can verify it and - when it cannot - why not.
        /// </summary>
        /// <remarks>
        /// This exists because toggles have three times now shipped with no Test Configuration check at all,
        /// silently: the omission is invisible in the test output, so a green run reads as "everything is
        /// ready" when it is not. A unit test asserts this table covers exactly the toggles that exist, so
        /// adding a toggle without deciding how it is verified fails the build rather than shipping unnoticed.
        /// It is not just documentation - <see cref="ReportUnverifiedEnabledImports"/> logs the unverifiable
        /// ones so the admin sees the gap too.
        /// </remarks>
        public static readonly IReadOnlyList<ImportToggleCoverage> ImportToggleCoverages = new List<ImportToggleCoverage>
        {
            new ImportToggleCoverage(nameof(ImportTaskSettings.ActivityLog),
                "Office 365 Management Activity API subscription read"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.Copilot),
                "Office 365 Management Activity API subscription read (Copilot arrives on the Audit.General feed)"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.ImportPowerPlatform),
                "Office 365 Management Activity API subscription read (Power Platform arrives on the Audit.General feed)"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.ImportDlp),
                "Office 365 Management API token roles include ActivityFeed.ReadDlp"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.GraphUsageReports),
                "Microsoft 365 usage reports via Reports.Read.All"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.GraphCopilotUsageReports),
                "Microsoft 365 usage reports via Reports.Read.All"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.Agent365PackageCatalog),
                "CopilotPackages.Read.All on the runtime Graph app token (Microsoft Agent 365 license is checked by the API at runtime)"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.GraphTeams),
                "Graph group enumeration and Teams channel read"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.CopilotInteractionHistory),
                "AiEnterpriseInteraction.Read.All on the runtime app token"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.WebTraffic), null,
                "there is no runtime API permission to check - the in-page AI Tracker script sends page views to "
                + "Application Insights and the Application Insights importer copies them to SQL, so correctness depends "
                + "on the SharePoint deployment rather than on a Graph or Management API grant."),

            new ImportToggleCoverage(nameof(ImportTaskSettings.GraphUsersMetadata),
                "Graph token roles include User.Read.All, Directory.Read.All and Organization.Read.All"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.Calls),
                "Graph token roles include CallRecords.Read.All (permission only; subscription and queue are post-install resources)"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.SentEmails),
                "Graph token roles include Mail.ReadBasic.All (or Mail.Read when sentiment scoring is on; "
                + "the optional SentEmailSentimentLanguage setting does not change this permission)"),

            new ImportToggleCoverage(nameof(ImportTaskSettings.CopilotStudioCredits), null,
                "no check exercises the Power Platform licensing API. It needs a token for a different audience "
                + "(api.powerplatform.com) plus a Power Platform RBAC role assignment on the service principal, "
                + "neither of which this installer creates. Power Platform supports service-principal authentication "
                + "via RBAC, but verifying a role assignment does not prove access to the licensing endpoints. "
                + "A refused request alone does not establish a setup error or an application-only restriction. The import records the outcome in "
                + "agent_cost_import_log, which is where to look after the first cycle."),

            new ImportToggleCoverage(nameof(ImportTaskSettings.AzureCostManagement), null,
                "no check exercises Microsoft Cost Management. It needs a token for the management.azure.com "
                + "audience and the 'Cost Management Reader' role on each configured scope, which is an Azure "
                + "RBAC (or, for EA/MCA billing accounts, a billing-portal) assignment outside this installer's "
                + "control. The scope itself comes from the AzureCostScopes App Service application setting, "
                + "which is not set at install time."),

            new ImportToggleCoverage(nameof(ImportTaskSettings.CopilotCostManagement), null,
                "this import reads Microsoft Graph APIs with a DELEGATED reader account, and Test Configuration "
                + "only signs in as the runtime app with application permissions - so a passing run proves nothing "
                + "about the delegated access it needs. A portal administrator with 'Portal.Administration' connects "
                + "the reader from Administration > Service configuration in the web app, which explains the Graph "
                + "delegated permissions, admin consent and reader role, and reports whether the connection works."),
        };

        /// <summary>
        /// The ENABLED import toggles that Test Configuration cannot verify. Pure, so it is unit-testable.
        /// </summary>
        internal static IReadOnlyList<ImportToggleCoverage> GetUnverifiedEnabledImports(ImportTaskSettings settings)
        {
            if (settings == null) return new List<ImportToggleCoverage>();

            return ImportToggleCoverages
                .Where(c => !c.IsVerified && settings.IsImportEnabled(c.PropertyName))
                .ToList();
        }

        /// <summary>
        /// Logs every ENABLED import toggle that Test Configuration cannot verify, so a clean run is never
        /// mistaken for "every workload is proven ready". Disabled toggles are not mentioned - they are already
        /// covered by the per-check "not being targeted" lines.
        /// </summary>
        void ReportUnverifiedEnabledImports()
        {
            foreach (var toggle in GetUnverifiedEnabledImports(Config.SolutionConfig.ImportTaskSettings))
            {
                _logger.LogWarning(
                    $"No Test Configuration check exists for the '{toggle.PropertyName}' import: {toggle.NotVerifiedReason}");
            }
        }

        #endregion

        async Task VerifyActivityAPIImport(string clientId, string tenantId, string clientSecret)
        {
            try
            {
                var logger = AnalyticsLogger.ConsoleOnlyTracer();
                var auth = new ActivityAPIAppIndentityOAuthContext(logger, clientId, tenantId, clientSecret, null, false);
                var httpClient = new ConfidentialClientApplicationThrottledHttpClient(auth, false, logger);
                // This will start an auth & activity subscription read, which will fail if error with account and/or permissions
                var downloadSession = await ActivitySubscriptionManager.GetActiveSubscriptions(tenantId, _logger, httpClient);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogError($"ERROR: Got error trying to read basic activity data from Office 365: '{ex.Message}'");
                _logger.LogError("Important: ensure runtime account is correct and permissions are correctly configured to access Office 365 Management APIs.");
                return;
            }

            _logger.LogInformation("Successfully verified runtime account permissions to Office 365 Management APIs for activity data.");
        }

        async Task VerifyDlpActivityApiPermission(string clientId, string tenantId, string clientSecret)
        {
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var auth = new ActivityAPIAppIndentityOAuthContext(logger, clientId, tenantId, clientSecret, null, false);
            await VerifyRequiredTokenPermission(
                auth,
                new[] { "ActivityFeed.ReadDlp" },
                "ActivityFeed.ReadDlp",
                "DLP activity feed import",
                "Office 365 Management APIs",
                "the DLP.All feed subscription is optional at runtime and will be skipped until the grant is consented.");
        }

        async Task VerifyTeamsAndUserActivityImport(string clientId, string tenantId, string clientSecret)
        {
            var logger = AnalyticsLogger.ConsoleOnlyTracer();
            var auth = new GraphAppIndentityOAuthContext(logger, clientId, tenantId, clientSecret, null, false);
            await auth.InitClientCredential();

            var graphClient = new Microsoft.Graph.GraphServiceClient(auth.Creds);
            var manualGraphClient = new WebJob.Office365ActivityImporter.Engine.Graph.ManualGraphCallClient(auth, logger);

            var teamsUserUsageLoader = new TeamsUserUsageLoader(manualGraphClient,
                Common.Entities.UserScope.UserImportScope.Unfiltered,
                logger);

            // Usage reports. Both toggles read Microsoft 365 usage reports via Reports.Read.All, so verify the
            // permission when either is enabled - otherwise a tenant that only enabled the Copilot usage
            // reports would first discover a missing grant at runtime, hours after the install finished.
            if (Config.SolutionConfig.ImportTaskSettings.GraphUsageReports
                || Config.SolutionConfig.ImportTaskSettings.GraphCopilotUsageReports)
            {
                await VerifyUserActivityImport(graphClient, teamsUserUsageLoader);
            }
            else _logger.LogInformation("Skipping verifying Graph API for user activity import as not being targeted");

            // Groups
            if (Config.SolutionConfig.ImportTaskSettings.GraphTeams)
            {
                await VerifyTeamsImport(graphClient);
            }
            else _logger.LogInformation("Skipping verifying Graph API for Teams import as not being targeted");

            // Copilot AI interaction history
            if (Config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory)
            {
                await VerifyCopilotInteractionHistoryImport(auth, manualGraphClient);
            }
            else _logger.LogInformation("Skipping verifying Copilot AI interaction history import as not being targeted");

            if (Config.SolutionConfig.ImportTaskSettings.Agent365PackageCatalog)
            {
                await VerifyRequiredTokenPermission(
                    auth,
                    new[] { "CopilotPackages.Read.All" },
                    "CopilotPackages.Read.All",
                    "Agent 365 package catalog import",
                    "Microsoft Graph",
                    "the Agent 365 catalog import will fail at runtime. A Microsoft Agent 365 license is also required and is checked by the API.");
            }
            else _logger.LogInformation("Skipping verifying Agent 365 package catalog import as not being targeted");

            // Graph user metadata. The user delta call needs User.Read.All. Directory.Read.All is required here too;
            // it covers reading the members of the UserGroupsFilter groups, for which GroupMember.Read.All alone would do.
            // subscribedSkus/prepaidUnits needs Organization.Read.All;
            // without it Copilot Adoption can still see assigned licences but purchased/unassigned seats
            // are deliberately unknown rather than reported as zero.
            if (Config.SolutionConfig.ImportTaskSettings.GraphUsersMetadata)
            {
                await VerifyRequiredTokenPermission(
                    auth,
                    new[] { "User.Read.All" },
                    "User.Read.All",
                    "Graph user metadata import",
                    "Microsoft Graph",
                    "the user delta and per-user metadata calls will fail at runtime.");

                await VerifyRequiredTokenPermission(
                    auth,
                    new[] { "Directory.Read.All" },
                    "Directory.Read.All",
                    "Graph user group membership import",
                    "Microsoft Graph",
                    "directory reads made by the user import will fail at runtime, including reading the members of the " +
                    "groups named in UserGroupsFilter (every import then fails open and imports everyone).");

                await VerifyRequiredTokenPermission(
                    auth,
                    new[] { "Organization.Read.All" },
                    "Organization.Read.All",
                    "Graph subscribed SKUs import",
                    "Microsoft Graph",
                    "Copilot Adoption will show purchased and unassigned Copilot seats as unknown rather than zero.");
            }
            else _logger.LogInformation("Skipping verifying Graph API for user metadata import as not being targeted");

            // Sent email import. Message bodies are read only for sentiment scoring.
            if (Config.SolutionConfig.ImportTaskSettings.SentEmails)
            {
                var (acceptable, permissionName) = SentEmailMailPermissions(Config.CognitiveServicesEnabled);
                await VerifyRequiredTokenPermission(
                    auth,
                    acceptable,
                    permissionName,
                    "sent emails import",
                    "Microsoft Graph",
                    Config.CognitiveServicesEnabled
                        ? "the /mailFolders/sentitems/messages/delta calls cannot read the message bodies that sentiment scoring needs."
                        : "the /mailFolders/sentitems/messages/delta calls will fail at runtime.");
            }
            else _logger.LogInformation("Skipping verifying Graph API for sent emails import as not being targeted");

            // Teams call records. This verifies only the app role; the change-notification subscription and
            // Service Bus queue are created by the install and therefore cannot be proven before it runs.
            if (Config.SolutionConfig.ImportTaskSettings.Calls)
            {
                await VerifyRequiredTokenPermission(
                    auth,
                    new[] { "CallRecords.Read.All" },
                    "CallRecords.Read.All",
                    "Teams call-records import",
                    "Microsoft Graph",
                    "the call-records subscription and reads will fail at runtime.");
            }
            else _logger.LogInformation("Skipping verifying Graph API for call records import as not being targeted");
        }

        /// <summary>
        /// Graph roles that satisfy the sent-email import. Without sentiment scoring the importer selects only
        /// message headers, which Mail.ReadBasic.All covers; scoring also reads bodies, which needs Mail.Read.
        /// </summary>
        internal static (string[] acceptable, string permissionName) SentEmailMailPermissions(bool sentimentScoring) =>
            sentimentScoring
                ? (new[] { "Mail.Read", "Mail.ReadWrite" }, "Mail.Read")
                : (new[] { "Mail.ReadBasic.All", "Mail.ReadBasic", "Mail.Read", "Mail.ReadWrite" }, "Mail.ReadBasic.All");

        async Task VerifyRequiredTokenPermission(
            ImportAppIndentityOAuthContext auth,
            IReadOnlyCollection<string> acceptablePermissions,
            string permissionName,
            string importName,
            string tokenAudience,
            string notGrantedImpact)
        {
            _logger.LogInformation($"Verifying {importName} permission '{permissionName}' on the {tokenAudience} token...");

            var access = await AppTokenPermissionVerifier.GetAccessAsync(
                auth,
                acceptablePermissions,
                _logger,
                permissionName);

            var (level, message) = DescribeRequiredTokenPermissionAccess(
                access,
                permissionName,
                importName,
                tokenAudience,
                notGrantedImpact);
            _logger.Log(level, message);
        }

        internal static (LogLevel level, string message) DescribeRequiredTokenPermissionAccess(
            AppTokenPermissionAccess access,
            string permissionName,
            string importName,
            string tokenAudience,
            string notGrantedImpact)
        {
            switch (access)
            {
                case AppTokenPermissionAccess.Granted:
                    return (LogLevel.Information,
                        $"Successfully verified '{permissionName}' for the {importName} on the {tokenAudience} token.");

                case AppTokenPermissionAccess.NotGranted:
                    return (LogLevel.Error,
                        $"ERROR: the runtime account does not hold the '{permissionName}' application permission on the {tokenAudience} token, " +
                        $"so the {importName} is not ready: {notGrantedImpact} Grant '{permissionName}' as an APPLICATION permission, " +
                        "grant admin consent, then re-run these tests.");

                default:
                    return (LogLevel.Warning,
                        $"Could not confirm whether the runtime account holds '{permissionName}' on the {tokenAudience} token. " +
                        "This is NOT a failure of the grant itself; verify it by hand on the app registration before relying on " +
                        $"the {importName}.");
            }
        }

        /// <summary>
        /// Verifies the runtime app registration actually holds <c>AiEnterpriseInteraction.Read.All</c>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This is the only import whose permission the installer does not grant - it needs separate, explicit
        /// admin consent on the app registration - which makes it simultaneously the most likely toggle to be
        /// misconfigured and, until now, the only one Test Configuration said nothing about.
        /// </para>
        /// <para>
        /// The failure is silent by design at runtime: <c>CopilotInteractionHistoryImporter.ImportAsync</c>
        /// logs a warning and returns, so a missing grant surfaces only as an empty table and a line buried in
        /// web-job logs, hours after the install finished.
        /// </para>
        /// <para>
        /// Deliberately reuses <c>GraphAiInteractionSourceLoader</c>'s permission check - the exact logic the
        /// importer itself gates on - so a passing test guarantees the importer will actually run, which is a
        /// stronger guarantee than most of the other checks give. It reads the <c>roles</c> claim off the app
        /// token: one token acquisition, no Graph call, no tenant data read. The tri-state
        /// <c>GetInteractionReadAccessAsync</c> is used rather than the importer's boolean form, so "could not
        /// tell" is never reported to the admin as "definitely not granted".
        /// </para>
        /// </remarks>
        async Task VerifyCopilotInteractionHistoryImport(
            GraphAppIndentityOAuthContext auth,
            WebJob.Office365ActivityImporter.Engine.Graph.ManualGraphCallClient graphClient)
        {
            _logger.LogInformation("Verifying Copilot AI interaction history import permissions...");

            if (auth == null)
            {
                // HasInteractionReadAccessAsync fails OPEN on a null identity, which is right for the importer
                // (let the per-user calls report the truth) but wrong for a verifier, whose whole job is to
                // prove the permission is there. Never report "couldn't determine" as a pass.
                _logger.LogWarning(
                    "Could not verify the Copilot AI interaction history permission: no runtime app identity was available.");
                return;
            }

            InteractionReadAccess access;
            try
            {
                var loader = new GraphAiInteractionSourceLoader(graphClient, auth, _logger);
                access = await loader.GetInteractionReadAccessAsync();
            }
            catch (Exception ex)
            {
                // GetInteractionReadAccessAsync catches its own failures, so this is belt-and-braces against a
                // future change; a verifier must never let an unexpected throw read as a pass.
                _logger.LogWarning(
                    $"Could not verify whether the runtime account holds 'AiEnterpriseInteraction.Read.All': {ex.Message}. " +
                    "Confirm the grant by hand on the app registration before relying on the Copilot AI interaction history import.");
                return;
            }

            var (level, message) = DescribeInteractionReadAccess(access);
            _logger.Log(level, message);

            if (access != InteractionReadAccess.Granted) return;

            // These App Service settings are not part of the installer config, so this is advice, not a scope check.
            _logger.LogWarning(
                "Copilot AI interaction history is tenant-wide unless scoped and makes a Graph read per selected user. " +
                "Use the 'CopilotInteractionHistoryGroupsFilter' or shared 'UserGroupsFilter' App Service settings to pilot it. " +
                "If 'CopilotInteractionHistoryCopilotLicensedOnly' is enabled, run the User & licence inventory import first. " +
                "This check verifies the app role, not the scope settings or imported licence holdings.");
        }

        /// <summary>
        /// Maps a permission-check outcome to the log level and message Test Configuration reports.
        /// </summary>
        /// <remarks>
        /// Pure and separate from the check itself so the mapping is unit-testable. The levels are the point
        /// of the whole exercise: only a token that was read successfully and lacks the role is an ERROR.
        /// "Could not tell" must be a warning, or an admin is sent off to re-consent a permission they may
        /// already hold; and it must not be silence either, because the check did not actually prove anything.
        /// </remarks>
        internal static (LogLevel level, string message) DescribeInteractionReadAccess(InteractionReadAccess access)
        {
            switch (access)
            {
                case InteractionReadAccess.Granted:
                    return (LogLevel.Information,
                        "Successfully verified 'AiEnterpriseInteraction.Read.All' for the Copilot AI interaction history import.");

                case InteractionReadAccess.NotGranted:
                    return (LogLevel.Error,
                        "ERROR: the runtime account does not hold the 'AiEnterpriseInteraction.Read.All' application permission, " +
                        "so the Copilot AI interaction history import will do nothing (it logs a warning and skips, rather than failing). " +
                        "IMPORTANT: unlike every other import, the installer does NOT grant this permission - add it to the runtime " +
                        "app registration as an APPLICATION permission and grant admin consent, then re-run these tests. " +
                        "Note it also requires the M365_COPILOT_BUSINESS_CHAT service plan on each user you expect data for.");

                default:
                    // Unknown / NoIdentityToInspect. Not a failure of the grant itself, and not a pass either.
                    return (LogLevel.Warning,
                        "Could not confirm whether the runtime account holds 'AiEnterpriseInteraction.Read.All' - the check could " +
                        "not read the app token's permissions. This is NOT a failure of the grant itself; verify it by hand on the " +
                        "app registration. Note the installer does not grant this permission, so it does need explicit admin consent.");
            }
        }

        async Task VerifyTeamsImport(Microsoft.Graph.GraphServiceClient graphClient)
        {
            _logger.LogInformation("Verifying Graph API for Teams...");
            (TeamsReadCheck Outcome, int GroupsChecked) check;
            try
            {
                check = await FindAndReadATeamAsync(graphClient);
            }
            catch (Microsoft.Graph.Models.ODataErrors.ODataError ex)
            {
                _logger.LogError($"ERROR: Got error trying to read Graph API for Teams import: '{ex.Message}'");
                _logger.LogError("Important: ensure runtime account is correct and permissions are correctly configured to access Graph API.");
                return;
            }

            var (level, message) = DescribeTeamsReadCheck(check.Outcome, check.GroupsChecked);
            _logger.Log(level, message);
        }

        /// <summary>How far <see cref="FindAndReadATeamAsync"/> got.</summary>
        internal enum TeamsReadCheck
        {
            /// <summary>Found a group with a Team and read that Team's channels.</summary>
            ChannelsRead,

            /// <summary>Graph returned no groups at all.</summary>
            NoGroups,

            /// <summary>Groups reported their workloads, but none of those checked has a Team.</summary>
            NoTeamFound,

            /// <summary>Groups came back, but not one reported its workloads, so no Team could be identified.</summary>
            WorkloadsNotReported
        }

        /// <summary>The most groups the Teams check reads looking for one with a Team.</summary>
        internal const int TeamsCheckMaxGroups = 5000;

        /// <summary>
        /// Finds a group with a Team - classified exactly as the Teams crawl classifies them, by
        /// <c>TeamsCrawlRules.ClassifyGroup</c> - and reads that Team's channels.
        /// </summary>
        /// <remarks>
        /// This used to look for the workloads in the group's <c>AdditionalData</c>, where Microsoft.Graph 4 put them.
        /// Microsoft.Graph 5 and later deserialise them into <c>Group.ResourceProvisioningOptions</c>, so the check never
        /// found a Team, never read a channel, and still reported "Successfully verified Graph API for Teams". It also only
        /// ever looked at the first page of groups.
        /// </remarks>
        internal static async Task<(TeamsReadCheck Outcome, int GroupsChecked)> FindAndReadATeamAsync(Microsoft.Graph.GraphServiceClient graphClient)
        {
            var firstPage = await graphClient.Groups.GetAsync(rc =>
            {
                rc.QueryParameters.Select = new[] { "displayName", "id", WebJob.Office365ActivityImporter.Engine.Graph.Teams.TeamsCrawlRules.ResourceProvisioningOptionsProperty };
                rc.QueryParameters.Top = 999;
            });

            Microsoft.Graph.Models.Group groupWithTeam = null;
            int groupsChecked = 0, workloadsNotReported = 0;
            if (firstPage?.Value != null)
            {
                var pages = Microsoft.Graph.PageIterator<Microsoft.Graph.Models.Group, Microsoft.Graph.Models.GroupCollectionResponse>
                    .CreatePageIterator(graphClient, firstPage, group =>
                    {
                        groupsChecked++;
                        var status = WebJob.Office365ActivityImporter.Engine.Graph.Teams.TeamsCrawlRules.ClassifyGroup(group);
                        if (status == WebJob.Office365ActivityImporter.Engine.Graph.Teams.GroupTeamStatus.HasTeam)
                        {
                            groupWithTeam = group;
                            return false;
                        }
                        if (status == WebJob.Office365ActivityImporter.Engine.Graph.Teams.GroupTeamStatus.WorkloadsNotReported)
                        {
                            workloadsNotReported++;
                        }
                        return groupsChecked < TeamsCheckMaxGroups;
                    });
                await pages.IterateAsync();
            }

            if (groupWithTeam == null)
            {
                if (groupsChecked == 0)
                {
                    return (TeamsReadCheck.NoGroups, 0);
                }
                return (workloadsNotReported == groupsChecked ? TeamsReadCheck.WorkloadsNotReported : TeamsReadCheck.NoTeamFound, groupsChecked);
            }

            // Load team
            await graphClient.Teams[groupWithTeam.Id].Channels.GetAsync();
            return (TeamsReadCheck.ChannelsRead, groupsChecked);
        }

        /// <summary>
        /// Maps how far the Teams check got to what Test Configuration reports. Only a Team whose channels were actually
        /// read is a pass: a check that couldn't find a Team proved nothing, and must not say it did.
        /// </summary>
        internal static (LogLevel level, string message) DescribeTeamsReadCheck(TeamsReadCheck outcome, int groupsChecked)
        {
            switch (outcome)
            {
                case TeamsReadCheck.ChannelsRead:
                    return (LogLevel.Information, "Successfully verified Graph API for Teams: found a Team and read its channels.");

                case TeamsReadCheck.WorkloadsNotReported:
                    return (LogLevel.Error,
                        $"ERROR: Graph returned {groupsChecked:N0} group(s) but not one reported its provisioned workloads " +
                        "('resourceProvisioningOptions'), so no Team could be identified - and the Teams import identifies Teams " +
                        "the same way, so it would import none. This is a fault in the importer, not in the tenant's permissions.");

                case TeamsReadCheck.NoTeamFound:
                    return (LogLevel.Warning,
                        $"Graph API for Teams was NOT verified: none of the {groupsChecked:N0} group(s) checked has a Team, so reading " +
                        "a Team's channels could not be tested. If the tenant has Teams, create one (or check after the first import) " +
                        "before relying on the Teams import.");

                default:
                    return (LogLevel.Warning,
                        "Graph API for Teams was NOT verified: Graph returned no groups at all, so no Team could be tested. If the " +
                        "tenant does have groups, the runtime account may be missing 'Group.Read.All'.");
            }
        }

        // Graph usage-report aggregation period for the Teams user-activity verification call.
        // MUST be the bare OData value ("D7"): the typed Kiota builder
        // Reports.GetTeamsUserActivityUserDetailWithPeriod(period) wraps the value in single quotes
        // itself when composing getTeamsUserActivityUserDetail(period='...'). Passing a pre-quoted
        // "'D7'" produces period=''D7'', which Graph's OData parser rejects ("Syntax error at
        // position 13 in 'period=''D7'''"). See issue #133.
        internal const string TeamsUserActivityReportPeriod = "D7";
        internal const string GraphReportsUnknownTenantErrorCode = "UnknownTenantId";

        /// <summary>
        /// Reads the Teams user-activity usage report via the typed Graph SDK - the exact call the
        /// installer "Test Configuration" verification exercises. Extracted so the OData period
        /// quoting is covered by an integration test (issue #133).
        /// </summary>
        internal static async Task<string> ReadTeamsUserActivityReportAsync(Microsoft.Graph.GraphServiceClient graphClient)
        {
            using (var stream = await graphClient.Reports.GetTeamsUserActivityUserDetailWithPeriod(TeamsUserActivityReportPeriod).GetAsync())
            {
                if (stream == null)
                {
                    return null;
                }
                using (var reader = new StreamReader(stream))
                {
                    return await reader.ReadToEndAsync();
                }
            }
        }

        /// <summary>
        /// Graph Reports wraps service-specific errors inside the outer Graph error message. For
        /// example, the outer code can be "UnknownError" while its JSON message contains the real
        /// "UnknownTenantId" code. Recognize both shapes without treating unrelated text as a match.
        /// </summary>
        internal static bool IsGraphReportsUnknownTenant(Exception ex)
        {
            if (ex == null)
            {
                return false;
            }

            if (ex is Microsoft.Graph.Models.ODataErrors.ODataError oDataError)
            {
                if (string.Equals(oDataError.Error?.Code, GraphReportsUnknownTenantErrorCode, StringComparison.OrdinalIgnoreCase)
                    || JsonErrorPayloadContainsCode(oDataError.Error?.Message, GraphReportsUnknownTenantErrorCode))
                {
                    return true;
                }
            }

            return JsonErrorPayloadContainsCode(ex.Message, GraphReportsUnknownTenantErrorCode);
        }

        private static bool JsonErrorPayloadContainsCode(string payload, string expectedCode, int remainingNestedMessages = 2)
        {
            if (string.IsNullOrWhiteSpace(payload))
            {
                return false;
            }

            try
            {
                var error = JObject.Parse(payload)["error"];
                if (error == null)
                {
                    return false;
                }

                if (string.Equals(error["code"]?.Value<string>(), expectedCode, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var nestedMessage = error["message"]?.Value<string>();
                return remainingNestedMessages > 0
                    && JsonErrorPayloadContainsCode(nestedMessage, expectedCode, remainingNestedMessages - 1);
            }
            catch (JsonReaderException)
            {
                return false;
            }
        }

        private void LogGraphReportsUnknownTenant()
        {
            _logger.LogWarning(
                $"Microsoft Graph Reports does not recognize this tenant ('{GraphReportsUnknownTenantErrorCode}'), so usage-report access could not be verified. " +
                "For a newly created tenant, the Microsoft 365 reporting service can take time to onboard it and start generating reports. " +
                "Retry after usage reports are available in the Microsoft 365 admin center. If the tenant is not new or this persists, contact Microsoft support. " +
                "This response is not a Reports.Read.All permission denial.");
        }

        async Task VerifyUserActivityImport(Microsoft.Graph.GraphServiceClient graphClient, TeamsUserUsageLoader teamsUserUsageLoader)
        {
            _logger.LogInformation("Verifying Graph API for user activity import...");

            // v5+: typed report endpoint returns the CSV report as a Stream directly, removing
            // the need for the v4 manual HttpRequestMessage / HttpProvider workaround.
            try
            {
                await ReadTeamsUserActivityReportAsync(graphClient);
            }
            catch (Exception ex) when (IsGraphReportsUnknownTenant(ex))
            {
                LogGraphReportsUnknownTenant();
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError($"ERROR: Got error trying to read Graph API for Teams user activity report: '{ex.Message}'");
                _logger.LogError("Important: ensure runtime account is correct and permissions are correctly configured to access Graph API.");
                return;
            }
            _logger.LogInformation("Successfully verified Graph API for Teams user activity report.");

            // Check anonymous settings for usage reports - https://learn.microsoft.com/en-us/microsoft-365/troubleshoot/miscellaneous/reports-show-anonymous-user-name
            _logger.LogInformation("Verifying usage report anonymization settings with test Teams user usage data report...");

            // 4 days should give us some data
            const int DAYS_BACK_CHECK = 3;

            // The daily loaders use strict paging (see AbstractDailyActivityLoader), so a Graph failure
            // here throws rather than yielding an empty report. That is deliberate for the importer - a
            // failed download must never be recorded as a successful empty day - but this is the INSTALL
            // VERIFIER, whose whole job is to report problems rather than propagate them. Catch it and
            // report, matching the Teams-report check above.
            try
            {
                await teamsUserUsageLoader.PopulateLoadedReportPagesFromGraph(DAYS_BACK_CHECK);
            }
            catch (Exception ex) when (IsGraphReportsUnknownTenant(ex))
            {
                LogGraphReportsUnknownTenant();
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError($"ERROR: Got error trying to read the Teams user usage report from Graph: '{ex.Message}'");
                _logger.LogError("Important: ensure the runtime account has the Reports.Read.All application permission granted and admin-consented, and that this is a global-cloud tenant.");
                return;
            }

            bool? validEmailFound = null;
            foreach (var reportPage in teamsUserUsageLoader.LoadedReportPages.Values)
            {
                foreach (var reportPageItem in reportPage)
                {
                    validEmailFound = StringUtils.IsEmail(reportPageItem.UserEmailFieldVal);
                    break;
                }
                if (validEmailFound != null && validEmailFound.Value == true)
                {
                    // Found an email - don't bother looking in any more pages
                    break;
                }
            }
            if (validEmailFound == null)
            {
                _logger.LogInformation($"WARNING: Unable to verify usage report anonymization settings - no Teams user usage data found in {DAYS_BACK_CHECK} days.");
            }
            else
            {
                if (validEmailFound.Value == true)
                    _logger.LogInformation($"Verified usage report anonymization settings - found a user with a valid email address.");
                else
                {
                    _logger.LogError($"Usage report anonymization settings are invalid - users don't appear with real email to correlate to other activity.");
                    _logger.LogError($"Verify this is disabled: https://learn.microsoft.com/en-us/microsoft-365/troubleshoot/miscellaneous/reports-show-anonymous-user-name");
                }
            }

            _logger.LogInformation("Successfully verified user activity settings.");
        }
    }

    public class StorageCheckpointFirewallEvaluation
    {
        private StorageCheckpointFirewallEvaluation(bool warns, string message)
        {
            Warns = warns;
            Message = message;
        }

        public bool Warns { get; }
        public string Message { get; }

        public static StorageCheckpointFirewallEvaluation Pass(string message)
        {
            return new StorageCheckpointFirewallEvaluation(false, message);
        }

        public static StorageCheckpointFirewallEvaluation Warn(string message)
        {
            return new StorageCheckpointFirewallEvaluation(true, message);
        }
    }

    /// <summary>
    /// Whether the installer's Test Configuration can verify one <c>ImportTaskSettings</c> import toggle, and
    /// - when it cannot - the reason, so the gap is stated rather than silently absent from the test output.
    /// </summary>
    public class ImportToggleCoverage
    {
        public ImportToggleCoverage(string propertyName, string verifiedBy, string notVerifiedReason = null)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
                throw new ArgumentException("An import toggle needs a property name.", nameof(propertyName));

            var isVerified = !string.IsNullOrWhiteSpace(verifiedBy);
            if (isVerified == !string.IsNullOrWhiteSpace(notVerifiedReason))
            {
                // Exactly one must be supplied. Both would be contradictory; neither would let a toggle be
                // registered as "covered" while saying nothing about how - the very gap this table exists for.
                throw new ArgumentException(
                    $"Import toggle '{propertyName}' must declare either what verifies it or why nothing can.",
                    nameof(verifiedBy));
            }

            PropertyName = propertyName;
            VerifiedBy = verifiedBy;
            NotVerifiedReason = notVerifiedReason;
        }

        /// <summary>The <c>ImportTaskSettings</c> property name this covers, e.g. "CopilotInteractionHistory".</summary>
        public string PropertyName { get; }

        /// <summary>What Test Configuration checks for this toggle, or null when nothing can be checked.</summary>
        public string VerifiedBy { get; }

        /// <summary>Why nothing is checked. Set only when <see cref="VerifiedBy"/> is null.</summary>
        public string NotVerifiedReason { get; }

        public bool IsVerified => !string.IsNullOrWhiteSpace(VerifiedBy);
    }

    /// <summary>
    /// A configured Azure resource and the public hostname(s) that must resolve for the installer / runtime
    /// to reach it. Built by <see cref="SolutionInstallVerifier.BuildResourceDnsTargets"/>.
    /// </summary>
    public class ResourceDnsTarget
    {
        public ResourceDnsTarget(string label, string fqdn) : this(label, new List<string> { fqdn }, null)
        {
        }

        public ResourceDnsTarget(
            string label,
            string fqdn,
            string failureHint,
            bool privateNetworkResolutionFailureIsWarning)
            : this(label, new List<string> { fqdn }, failureHint, privateNetworkResolutionFailureIsWarning)
        {
        }

        public ResourceDnsTarget(
            string label,
            IReadOnlyList<string> fqdns,
            string failureHint = null,
            bool privateNetworkResolutionFailureIsWarning = false)
        {
            if (fqdns == null || fqdns.Count == 0)
            {
                throw new ArgumentException("A DNS target needs at least one candidate hostname.", nameof(fqdns));
            }

            Label = label;
            Fqdns = fqdns;
            FailureHint = failureHint;
            PrivateNetworkResolutionFailureIsWarning = privateNetworkResolutionFailureIsWarning;
        }

        /// <summary>Human-readable resource description, e.g. "Key Vault".</summary>
        public string Label { get; }

        /// <summary>
        /// Candidate fully-qualified hostnames, in preference order. The resource is considered reachable
        /// when any one of them resolves.
        /// </summary>
        public IReadOnlyList<string> Fqdns { get; }

        /// <summary>
        /// Optional resource-specific guidance appended to the failure message, for anything the generic
        /// "the resource may not exist yet" wording cannot explain. Null when there is nothing extra to say.
        /// </summary>
        public string FailureHint { get; }

        /// <summary>
        /// True when failing to resolve this target from outside a private-endpoint deployment is advisory
        /// rather than proof that installation will fail from that host.
        /// </summary>
        public bool PrivateNetworkResolutionFailureIsWarning { get; }

        /// <summary>Primary (most likely) public fully-qualified hostname, e.g. "myvault.vault.azure.net".</summary>
        public string Fqdn => Fqdns[0];
    }
}
