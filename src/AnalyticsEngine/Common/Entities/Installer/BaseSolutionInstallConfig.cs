using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Common.Entities.Installer
{
    /// <summary>
    /// A base model for solution install config. Installer app uses a more concrete version but we need to parse some settings in the web-jobs too.
    /// On which class each property should be should probably be reviewed. For now, anything uncomplicated stays here. 
    /// </summary>
    public class BaseSolutionInstallConfig : BaseConfig
    {
        // Schema version of the installer's SolutionInstallConfig (the saved *.json config the installer
        // reads/writes). BUMP THIS whenever the SolutionInstallConfig schema changes - i.e. any add/remove/
        // rename of a persisted property on BaseSolutionInstallConfig / SolutionInstallConfig /
        // TargetSolutionConfig / ImportTaskSettings (a new import toggle, a new resource field, etc.). Use
        // Major.Minor.Patch: minor for additive changes, major for breaking ones.
        // History: 1.8.0 -> 1.9.0 added ImportTaskSettings.ImportPowerPlatform (opt-in Power Platform workload).
        //          1.9.0 -> 1.10.0 added ImportTaskSettings.GraphCopilotUsageReports (opt-in Graph Copilot usage reports).
        //          1.10.0 -> 2.0.0 BREAKING: removed ImportTaskSettings.GraphUserApps - Teams add-on / app-install
        //          tracking is deprecated and the import no longer exists. Older configs still load; the
        //          property is simply ignored.
        //          2.0.0 -> 2.1.0 added ImportTaskSettings.CopilotInteractionHistory (opt-in Copilot AI
        //          interaction history import).
        //          2.1.0 -> 2.2.0 added SharePointConfig.AuthClientId / AuthTenantId (optional Entra ID app
        //          registration for the interactive SharePoint sign-in, replacing the old cookie web-login).
        //          2.2.0 -> 2.3.0 added SqlAuthMode + SQLEntraAdminLogin / SQLEntraAdminObjectId /
        //          SQLEntraAdminPrincipalType (Microsoft Entra ID authentication for Azure SQL). Additive
        //          and back-compatible: SQLServerAdminUsername / SQLServerAdminPasswordHash are retained
        //          (deprecated) and an existing config with neither new field keeps using SQL auth exactly
        //          as before. See issue #117.
        //          2.3.0 -> 2.4.0 added ImportTaskSettings.CopilotStudioCredits and
        //          ImportTaskSettings.AzureCostManagement (opt-in agent cost imports: billed Copilot Studio
        //          Copilot Credits, and daily Azure spend from Microsoft Cost Management).
        //          2.4.0 -> 2.5.0 added ImportTaskSettings.ImportDlp (opt-in Microsoft Purview DLP import
        //          from the DLP.All content type; needs the separate ActivityFeed.ReadDlp permission).
        //          2.5.0 -> 2.6.0 added SQLEntraDatabaseUsers (Microsoft Entra users/groups the installer
        //          grants a contained database user). Additive: an older config with no such property
        //          grants nobody, exactly as before. Exists because Azure permits only ONE Entra
        //          administrator per SQL server, so handing out data access by reassigning the
        //          administrator evicts the installer's service principal and breaks the next schema
        //          upgrade. See issue #117.
        //          2.6.0 -> 3.0.0 BREAKING: removed RedisName and NetworkConfig.CustomEndpointNames.Redis
        //          because the solution no longer uses Azure Cache for Redis; runtime state moved to Azure
        //          Table storage in the existing storage account. Older configs still load; the properties
        //          are simply ignored.
        //          3.0.0 -> 3.1.0 added ImportTaskSettings.Agent365PackageCatalog (opt-in Agent 365 catalog import).
        //          3.1.0 -> 3.2.0 added optional Azure AI Foundry OpenAI resource and deployment settings.
        //          3.2.0 -> 3.3.0 added Azure OpenAI deployment type; older configs retain regional Standard.
        //          3.3.0 -> 3.4.0 added optional health-alert provisioning, notification email and heartbeat threshold.
        //          3.3.0 -> 3.4.0 added opt-in TeamsMaxChannelsPerTeamPerCycle (zero preserves the legacy crawl).
        //          3.3.0 -> 3.4.0 added persisted prospective private-network creator provenance.
        //          3.4.0 -> 3.5.0 added ImportTaskSettings.CopilotCostManagement (opt-in PREVIEW Copilot
        //          credit history via a delegated reader; mirrored to the CopilotCostConnectionEnabled
        //          app setting). Additive: older configs load with it off. See issue #769.
        //          3.5.0 -> 3.6.0 no property change: the saved secrets (SQLServerAdminPasswordHash and both
        //          accounts' SecretHash) are now written in StringCipher version 2 ("v2:"), which installers
        //          before this build can't read (they say the password is wrong). The first save over a file
        //          with version 1 secrets writes a byte-for-byte <name>.v1-backup.json next to it first
        //          (Version1ConfigBackup).
        //          3.6.0 -> 3.7.0 added ConversationContent (opt-in Copilot conversation content: full prompts and
        //          responses, response summaries with their own model settings, content and access-audit
        //          retention). Additive: older configs load with both switches off. Milestone 27.
        //          3.7.0 -> 3.8.0 added independent prompt categorisation selection on the shared Azure OpenAI
        //          resource. Older configs keep categorisation available; blank summary model settings reuse it.
        const string CONFIG_VERSION = "3.8.0";

        public BaseSolutionInstallConfig()
        {
            this.ResourceGroupName = string.Empty;
            this.StorageAccountName = string.Empty;
            this.SQLServerDatabaseName = string.Empty;
            this.SQLServerName = string.Empty;
            this.CognitiveServiceName = string.Empty;
            this.CognitiveServicesEnabled = true;
            this.ServiceBusEnabled = true;
            this.AllowTelemetry = true;

            this.ConfigSchemaVersion = new Version(CONFIG_VERSION);
        }

        /// <summary>
        /// Specifics of what a target solution needs configuring
        /// </summary>
        public TargetSolutionConfig SolutionConfig { get; set; } = new TargetSolutionConfig();

        public bool AllowTelemetry { get; set; } = true;

        /// <summary>Deep Teams channel reads per Team/cycle; zero disables budgeting. Config-file setting.</summary>
        public int TeamsMaxChannelsPerTeamPerCycle { get; set; }

        /// <summary>Copilot conversation content (milestone 27). Both switches are off by default.</summary>
        public ConversationContentInstallConfig ConversationContent { get; set; } = new ConversationContentInstallConfig();

        public override List<string> ValidatInputAndGetErrors()
        {
            var errors = base.ValidatInputAndGetErrors();
            if (TeamsMaxChannelsPerTeamPerCycle < 0)
                errors.Add("TeamsMaxChannelsPerTeamPerCycle must be zero or positive.");
            if (ConversationContent != null)
                errors.AddRange(ConversationContent.GetErrors(
                    FoundryPromptEnabled ? $"https://{FoundryPromptResourceName}.openai.azure.com/" : null,
                    FoundryPromptEnabled ? FoundryPromptDeploymentName : null));
            return errors;
        }

        public string ResourceGroupName { get; set; } = string.Empty;

        public string AzureLocationName { get; set; } = null;

        public string ServiceBusName { get; set; } = string.Empty;

        /// <summary>
        /// Whether to provision Azure Service Bus and configure related runtime connection strings.
        /// Service Bus is only required by the Teams calls/call-records import.
        /// </summary>
        public bool ServiceBusEnabled { get; set; } = true;

        public string StorageAccountName { get; set; } = string.Empty;

        public string SQLServerName { get; set; } = string.Empty;
        public string SQLServerDatabaseName { get; set; } = string.Empty;

        /// <summary>
        /// DEPRECATED. SQL Server authentication admin login for the Azure SQL server.
        /// </summary>
        /// <remarks>
        /// Kept for backwards compatibility: existing deployments were created with SQL authentication and
        /// must keep working untouched. New deployments should use <see cref="SqlAuthMode"/> =
        /// <see cref="SqlServerAuthMode.EntraId"/>, which authenticates with Microsoft Entra ID and stores
        /// no long-lived secret. See issue #117.
        /// </remarks>
        public string SQLServerAdminUsername { get; set; } = string.Empty;

        /// <summary>
        /// How the solution authenticates to Azure SQL.
        /// </summary>
        /// <remarks>
        /// Defaults to <see cref="SqlServerAuthMode.SqlLogin"/> so a config file written by an older
        /// installer - which has no such property - deserialises to exactly the behaviour it had before.
        /// Only ever applied when the installer CREATES the SQL server; an existing server's authentication
        /// configuration is never changed, and the mode actually used at install time is detected from the
        /// server itself (see <c>SqlServerAuthDetection</c>).
        /// </remarks>
        public SqlServerAuthMode SqlAuthMode { get; set; } = SqlServerAuthMode.SqlLogin;

        /// <summary>
        /// Display name / UPN of the Microsoft Entra ID principal to set as the SQL server's Entra
        /// administrator. Optional: when blank the installer uses its own service principal, which is the
        /// identity that has to run the schema upgrade anyway.
        /// </summary>
        public string SQLEntraAdminLogin { get; set; } = string.Empty;

        /// <summary>
        /// Object (principal) ID of <see cref="SQLEntraAdminLogin"/>. Azure requires the object ID, not the
        /// UPN, to set a server Entra administrator.
        /// </summary>
        public string SQLEntraAdminObjectId { get; set; } = string.Empty;

        /// <summary>
        /// Principal type of the configured Entra administrator - "User", "Group" or "Application".
        /// </summary>
        public string SQLEntraAdminPrincipalType { get; set; } = "User";

        /// <summary>
        /// Microsoft Entra users and groups to give direct query access to the analytics database, as
        /// contained database users.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This is the supported way to let people read the data on a server that uses Microsoft Entra ID
        /// authentication. The tempting alternative - assigning yourself as the server's Entra administrator
        /// in the portal - does not work here: Azure permits exactly ONE administrator per server, and it is
        /// the installer's own service principal, so replacing it removes the identity that applies schema
        /// upgrades and the next upgrade fails with
        /// <c>Login failed for user '&lt;token-identified principal&gt;'</c>.
        /// </para>
        /// <para>
        /// The installer applies these grants itself on every run, because on an Entra-only server it is the
        /// only thing that can authenticate as the administrator. Empty by default, which grants nobody and
        /// matches the behaviour of every config written before this property existed.
        /// </para>
        /// </remarks>
        public List<SqlDatabaseUser> SQLEntraDatabaseUsers { get; set; } = new List<SqlDatabaseUser>();

        public bool CognitiveServicesEnabled { get; set; } = true;
        public string CognitiveServiceName { get; set; } = string.Empty;

        /// <summary>Whether to provision the shared Azure OpenAI resource and model deployment.</summary>
        public bool FoundryPromptEnabled { get; set; } = false;

        /// <summary>Make the shared model available for prompt categorisation. True preserves older configs;
        /// processing still needs its separate portal opt-in.</summary>
        public bool FoundryPromptCategorisationEnabled { get; set; } = true;

        /// <summary>Resource name for the optional Azure OpenAI account.</summary>
        public string FoundryPromptResourceName { get; set; } = string.Empty;

        public const string DefaultFoundryPromptDeploymentName = "copilot-conversations";

        /// <summary>Shared model deployment name for the selected Azure OpenAI features.</summary>
        // A saved config that omitted the name must still point to the original deployment.
        [DefaultValue("prompt-categories")]
        [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Populate)]
        public string FoundryPromptDeploymentName { get; set; } = DefaultFoundryPromptDeploymentName;

        /// <summary>Azure OpenAI model name to deploy.</summary>
        public string FoundryPromptModelName { get; set; } = "gpt-4o-mini";

        /// <summary>Optional Azure OpenAI model version; blank lets Azure choose its current default.</summary>
        public string FoundryPromptModelVersion { get; set; } = string.Empty;

        /// <summary>Pay-per-token deployment type; regional Standard remains the default.</summary>
        public string FoundryPromptDeploymentType { get; set; } = "Standard";

        /// <summary>Deployment capacity in model-specific rate-limit units (not provisioned throughput units).</summary>
        public int FoundryPromptCapacity { get; set; } = 1;

        public bool DownloadLatestStable { get; set; } = true;

        /// <summary>
        /// DEPRECATED. Encrypted SQL Server authentication admin password.
        /// </summary>
        /// <remarks>
        /// Retained so existing config files keep loading and existing SQL-authentication servers keep
        /// working. Not written when <see cref="SqlAuthMode"/> is <see cref="SqlServerAuthMode.EntraId"/>.
        /// See issue #117.
        /// </remarks>
        public string SQLServerAdminPasswordHash { get; set; } = string.Empty;

        public string AppInsightsName { get; set; } = string.Empty;
        public string AppInsightsWorkspaceName { get; set; } = string.Empty;

        public string AppServiceWebAppName { get; set; } = string.Empty;
        public string AppServicePlanName { get; set; } = string.Empty;

        public string KeyVaultName { get; set; } = string.Empty;
        public string AutomationAccountName { get; set; } = string.Empty;

        [Newtonsoft.Json.JsonProperty("ConfigSchemaVersion")]
        public string ConfigSchemaVersionString { get; set; } = string.Empty;

        /// <summary>
        /// The schema version this build writes (<c>CONFIG_VERSION</c>). Every config the installer saves is stamped with
        /// it, whatever version the file was loaded from: a re-saved file has this build's shape - a 2.x config loses its
        /// removed Redis properties, for example - so it must not keep claiming its old version.
        /// </summary>
        public static Version CurrentConfigSchemaVersion => new Version(CONFIG_VERSION);

        /// <summary>
        /// The schema version of this config: the version its file was saved with when it was loaded from one (so an
        /// older file reports its own version until it is saved again), otherwise <see cref="CurrentConfigSchemaVersion"/>.
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        public Version ConfigSchemaVersion
        {
            get
            {
                var v = new Version(CONFIG_VERSION);
                if (string.IsNullOrEmpty(this.ConfigSchemaVersionString))
                {
                    return v;
                }
                else
                {
                    return Version.Parse(this.ConfigSchemaVersionString);
                }
            }
            set
            {
                if (value == null)
                {
                    this.ConfigSchemaVersionString = new Version(CONFIG_VERSION).ToString();
                }
                else
                {
                    this.ConfigSchemaVersionString = value.ToString();
                }
            }
        }

        public List<AzTag> Tags { get; set; } = new List<AzTag>();

        public VNetConfig NetworkConfig { get; set; } = new VNetConfig();

        public HealthMonitoringConfig HealthMonitoring { get; set; } = new HealthMonitoringConfig();
    }

    /// <summary>
    /// How the solution authenticates to its Azure SQL database.
    /// </summary>
    /// <remarks>
    /// Serialised by name so saved config files stay readable and stay valid if members are ever
    /// reordered. <see cref="SqlLogin"/> is deliberately the zero/default value so a config file written
    /// before this property existed loads as "SQL authentication", which is what those deployments use.
    /// </remarks>
    [Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public enum SqlServerAuthMode
    {
        /// <summary>
        /// DEPRECATED for new deployments. SQL Server authentication with an admin login and password
        /// stored in the connection string. Still fully supported: existing servers are never migrated.
        /// </summary>
        SqlLogin = 0,

        /// <summary>
        /// Microsoft Entra ID authentication. No password is stored anywhere; the App Service uses its
        /// system-assigned managed identity and the installer uses its own service principal.
        /// </summary>
        EntraId = 1,
    }

    /// <summary>
    /// Configuration for private VNet integration of Azure PaaS resources.
    /// </summary>
    public class VNetConfig : BaseConfig
    {
        public bool Enabled { get; set; } = false;

        public string VNetName { get; set; } = string.Empty;

        public string SubnetName { get; set; } = "default";

        public string AddressPrefix { get; set; } = "10.0.0.0/16";

        public string SubnetAddressPrefix { get; set; } = "10.0.0.0/24";

        /// <summary>
        /// Subnet name for App Service regional VNet integration.
        /// Must be a dedicated subnet (not shared with private endpoints).
        /// </summary>
        public string AppServiceIntegrationSubnetName { get; set; } = "app-integration";

        /// <summary>
        /// Address prefix for the App Service integration subnet (e.g. 10.0.1.0/24).
        /// </summary>
        public string AppServiceIntegrationSubnetAddressPrefix { get; set; } = "10.0.2.0/24";

        /// <summary>
        /// Whether to deploy Azure Private DNS zones for each private endpoint.
        /// Set to false if using custom DNS management (e.g. on-premises DNS or Azure DNS Private Resolver).
        /// </summary>
        public bool DeployDnsZones { get; set; } = true;

        /// <summary>
        /// Whether to allow public network access on Azure PaaS resources created/updated by the installer.
        /// Only honoured when <see cref="Enabled"/> is true (VNet integration enabled). When VNet is disabled,
        /// resources are always created with public access enabled (legacy/default behaviour).
        /// Some customers' Azure policies disallow creation of PaaS resources with public access, so this can
        /// be turned off to require all data-plane access to flow over private endpoints.
        /// </summary>
        public bool AllowPublicAccess { get; set; } = true;

        /// <summary>
        /// Custom private endpoint names. Leave empty/null to use auto-generated defaults (pe-{resourceName}-{suffix}).
        /// </summary>
        public PrivateEndpointNames CustomEndpointNames { get; set; } = new PrivateEndpointNames();

        /// <summary>
        /// Optional: Azure Resource ID of a VM to use as a Hybrid Runbook Worker for the automation account.
        /// When set, the installer will create a hybrid worker group, register the VM, and install the Hybrid Worker extension.
        /// This allows automation runbooks to execute inside the VNet for private endpoint connectivity.
        /// </summary>
        public string HybridWorkerVmResourceId { get; set; } = string.Empty;

        public override List<string> ValidatInputAndGetErrors()
        {
            var errs = new List<string>();
            if (!Enabled) return errs;

            if (string.IsNullOrWhiteSpace(VNetName))
                errs.Add("Provide a VNet name when networking is enabled.");
            if (string.IsNullOrWhiteSpace(SubnetName))
                errs.Add("Provide a subnet name when networking is enabled.");
            if (string.IsNullOrWhiteSpace(AddressPrefix))
                errs.Add("Provide a VNet address prefix (e.g. 10.0.0.0/16).");
            if (string.IsNullOrWhiteSpace(SubnetAddressPrefix))
                errs.Add("Provide a subnet address prefix (e.g. 10.0.0.0/24).");
            if (!string.IsNullOrWhiteSpace(HybridWorkerVmResourceId) && !HybridWorkerVmResourceId.Contains("/providers/Microsoft.Compute/virtualMachines/"))
                errs.Add("Hybrid Worker VM Resource ID must be a valid Azure VM resource ID (e.g. /subscriptions/.../providers/Microsoft.Compute/virtualMachines/myVM).");

            return errs;
        }
    }

    /// <summary>
    /// Custom names for private endpoints. Empty or null values will use auto-generated defaults.
    /// </summary>
    public class PrivateEndpointNames
    {
        public string SqlServer { get; set; } = string.Empty;
        public string AppService { get; set; } = string.Empty;
        public string Storage { get; set; } = string.Empty;
        public string StorageTable { get; set; } = string.Empty;
        public string KeyVault { get; set; } = string.Empty;
        public string ServiceBus { get; set; } = string.Empty;
        public string CognitiveServices { get; set; } = string.Empty;
        public string AutomationAccount { get; set; } = string.Empty;

        /// <summary>
        /// Gets the endpoint name, falling back to the default if the custom name is empty.
        /// </summary>
        public string GetNameOrDefault(string customName, string defaultName)
        {
            return string.IsNullOrWhiteSpace(customName) ? defaultName : customName.Trim();
        }
    }

    public class AzTag
    {
        public AzTag(string name, string val)
        {
            this.Name = name;
            this.Value = val;
        }

        public string Name { get; set; } = null;
        public string Value { get; set; } = null;
    }

    public static class AzTagExtensions
    {
        public static Dictionary<string, string> ToDictionary(this IEnumerable<AzTag> tags)
        {
            var dict = new Dictionary<string, string>();
            foreach (var tag in tags)
            {
                dict.Add(tag.Name, tag.Value);
            }
            return dict;
        }
    }
}
