using System;
using System.Collections.Generic;
using System.Configuration;
using System.Linq;

namespace Common.Entities.Config
{
    /// <summary>
    /// Config for the entire solution
    /// </summary>
    public class AppConfig
    {
        public AppConfig()
        {
            this.ConnectionStrings = new AppConnectionStrings();

            this.AppInsightsConnectionString = ConfigurationManager.AppSettings.Get(nameof(AppInsightsConnectionString));

            this.AppInsightsContainerName = ConfigurationManager.AppSettings["AppInsightsContainerName"];

            this.BuildLabel = BuildConstants.BuildLabel;

            this.ClientID = ConfigurationManager.AppSettings.Get("ClientID");
            this.ClientSecret = ConfigurationManager.AppSettings.Get("ClientSecret");
            this.TenantDomain = ConfigurationManager.AppSettings.Get("TenantDomain");
            this.TenantGUID = Guid.Parse(ConfigurationManager.AppSettings.Get("TenantGUID"));
            this.AADInstance = ConfigurationManager.AppSettings.Get("AADInstance");
            this.KeyVaultUrl = ConfigurationManager.AppSettings.Get("KeyVaultUrl");
            this.EnableDefaultHealthChecks = bool.TryParse(ConfigurationManager.AppSettings.Get("EnableDefaultHealthChecks"), out var healthChecks) && healthChecks;

            RegisterAzureSqlFallbackCredential();

            // New: UserGroupsFilter (optional)
            this.UserGroupsFilter = ConfigurationManager.AppSettings.Get("UserGroupsFilter");

            var useClientCertificate = ConfigurationManager.AppSettings.Get("UseClientCertificate");
            if (!string.IsNullOrEmpty(useClientCertificate))
            {
                bool.TryParse(useClientCertificate, out var useClientCertificateBool);
                this.UseClientCertificate = useClientCertificateBool;
            }
            if (string.IsNullOrEmpty(this.AADInstance))
            {
                this.AADInstance = "https://login.microsoftonline.com/";
            }
            this.WebAppURL = ConfigurationManager.AppSettings.Get("WebAppURL");

            // Preserve default if the config value is missing or invalid (TryParse would otherwise overwrite with TimeSpan.Zero)
            this.ChunkSize = TimeSpan.TryParse(ConfigurationManager.AppSettings.Get("ChunkSize"), out var ts)
                ? ts
                : TimeSpan.FromDays(1);
            this.ContentTypesString = ConfigurationManager.AppSettings.Get("ContentTypesListAsString") ?? "Audit.SharePoint";

            // Preserve default of 6 if config value is missing or invalid
            this.DaysBeforeNowToDownload = int.TryParse(ConfigurationManager.AppSettings.Get("DaysBeforeNowToDownload"), out var daysBeforeNowToDownload)
                ? daysBeforeNowToDownload
                : 6;

            // How far back the Graph daily usage reports look. Separate from DaysBeforeNowToDownload, which sizes the
            // audit (Management Activity API) window: Graph keeps about 28 days of usage-report detail, and a day that
            // falls out of a 6-day window before its import succeeds can never be fetched again.
            this.UsageReportsDaysBack = ParseUsageReportsDaysBack(ConfigurationManager.AppSettings.Get("UsageReportsDaysBack"));
            this.UsageReportCoverageGeneration = ReadRuntimeSetting(nameof(UsageReportCoverageGeneration));

            // Resolve Copilot file/meeting metadata from Graph. Default true so behaviour is unchanged unless
            // a tenant opts out. (The Power Platform workload is toggled separately on ImportJobSettings.)
            this.ResolveCopilotResourceMetadata = bool.TryParse(ConfigurationManager.AppSettings.Get("ResolveCopilotResourceMetadata"), out var resolveCopilotResourceMetadata)
                ? resolveCopilotResourceMetadata
                : true;

            this.MessageTraceMatch = ConfigurationManager.AppSettings.Get("MessageTraceMatch");
            this.MessageTraceContainer = string.IsNullOrWhiteSpace(ConfigurationManager.AppSettings.Get("MessageTraceContainer"))
                ? "message-traces"
                : ConfigurationManager.AppSettings.Get("MessageTraceContainer").Trim();
            this.MessageTraceMaxBodyBytes = long.TryParse(ConfigurationManager.AppSettings.Get("MessageTraceMaxBodyBytes"), out var messageTraceMaxBodyBytes)
                && messageTraceMaxBodyBytes > 0
                ? Math.Min(messageTraceMaxBodyBytes, MaxMessageTraceBodyBytes)
                : 32L * 1024 * 1024;
            this.MessageTraceMaxPerHour = int.TryParse(ConfigurationManager.AppSettings.Get("MessageTraceMaxPerHour"), out var messageTraceMaxPerHour)
                && messageTraceMaxPerHour > 0
                ? messageTraceMaxPerHour
                : 500;

            // Optional: how many days before today to start reading hits from App Insights.
            // Can be overridden via the -readHitsDaysBeforeToday command line argument.
            var readHitsDaysBeforeTodayString = ConfigurationManager.AppSettings.Get("ReadHitsDaysBeforeToday");
            if (!string.IsNullOrEmpty(readHitsDaysBeforeTodayString))
            {
                int readHitsDaysBeforeTodayInt;
                if (int.TryParse(readHitsDaysBeforeTodayString, out readHitsDaysBeforeTodayInt) && readHitsDaysBeforeTodayInt > 0)
                {
                    this.ReadHitsDaysBeforeToday = readHitsDaysBeforeTodayInt;
                }
            }

            // Time chunk overlap in minutes to prevent missing events at boundaries.
            // Preserve default of 5 if config value is missing or invalid.
            this.TimeChunkOverlapMinutes = int.TryParse(ConfigurationManager.AppSettings.Get("TimeChunkOverlapMinutes"), out var timeChunkOverlapMinutes)
                ? timeChunkOverlapMinutes
                : 5;


            this.CognitiveEndpoint = ConfigurationManager.AppSettings.Get("CognitiveEndpoint");
            this.CognitiveKey = ConfigurationManager.AppSettings.Get("CognitiveKey");
            this.SentEmailSentimentLanguage = ReadRuntimeSetting(nameof(SentEmailSentimentLanguage))?.Trim();
            FoundryPromptCategorisationEndpoint = ReadRuntimeSetting(nameof(FoundryPromptCategorisationEndpoint));
            FoundryPromptCategorisationDeployment = ReadRuntimeSetting(nameof(FoundryPromptCategorisationDeployment));
            FoundryPromptCategorisationKey = ReadRuntimeSetting(nameof(FoundryPromptCategorisationKey));
            // Migrate the namespace as a set; never pair a new deployment with an old endpoint or key.
            if (FoundryPromptCategorisationEndpoint == null && FoundryPromptCategorisationDeployment == null &&
                FoundryPromptCategorisationKey == null)
            {
                FoundryPromptCategorisationEndpoint = ReadRuntimeSetting("FoundryPromptEndpoint");
                FoundryPromptCategorisationDeployment = ReadRuntimeSetting("FoundryPromptDeployment");
                FoundryPromptCategorisationKey = ReadRuntimeSetting("FoundryPromptKey");
            }
            ConversationContent = global::Common.Entities.ConversationContent.ConversationContentSettings.Read(ReadRuntimeSetting);
            var teamsPages = ReadRuntimeSetting(nameof(TeamsMaxPagesPerTeamPerCycle));
            if (!string.IsNullOrWhiteSpace(teamsPages))
            {
                if (!int.TryParse(teamsPages, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var pages) || pages < 0)
                    throw new ConfigurationErrorsException("TeamsMaxPagesPerTeamPerCycle must be an integer between 0 and 2147483647. Zero disables the page budget.");
                TeamsMaxPagesPerTeamPerCycle = pages;
            }


            var importJobSettingsString = ConfigurationManager.AppSettings.Get("ImportJobSettings");
            this.ImportJobSettings = new ImportTaskSettings(importJobSettingsString);
            var teamsChannelBudgetSetting = ConfigurationManager.AppSettings.Get("TeamsMaxChannelsPerTeamPerCycle");
            if (!string.IsNullOrWhiteSpace(teamsChannelBudgetSetting))
            {
                if (!int.TryParse(teamsChannelBudgetSetting, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var teamsChannelBudget) || teamsChannelBudget < 0)
                    throw new ConfigurationErrorsException("TeamsMaxChannelsPerTeamPerCycle must be an integer between 0 and 2147483647. Zero disables the budget.");
                this.TeamsMaxChannelsPerTeamPerCycle = teamsChannelBudget;
            }
            this.CopilotCostConnectionEnabled = ParseCopilotCostConnectionEnabled(
                ConfigurationManager.AppSettings.Get(CopilotCostConnectionEnabledSettingName));

            this.StatsApiSecret = ConfigurationManager.AppSettings.Get("StatsApiSecret");
            this.StatsApiUrl = ConfigurationManager.AppSettings.Get("StatsApiUrl");

            var metadataRefreshMinutes = ConfigurationManager.AppSettings.Get("MetadataRefreshMinutes");
            if (!string.IsNullOrEmpty(metadataRefreshMinutes)
                && int.TryParse(metadataRefreshMinutes, out var metadataRefreshMinutesInt)
                && metadataRefreshMinutesInt >= 0)
            {
                this.MetadataRefreshMinutes = metadataRefreshMinutesInt;
            }

            // Optional flag to bypass the "recently imported" gate for usage reports (default false).
            // Replaces a #if DEBUG override so it can be toggled in any build.
            var forceUsageReportsImport = ConfigurationManager.AppSettings.Get("ForceUsageReportsImport");
            if (!string.IsNullOrEmpty(forceUsageReportsImport)
                && bool.TryParse(forceUsageReportsImport, out var forceUsageReportsImportBool))
            {
                this.ForceUsageReportsImport = forceUsageReportsImportBool;
            }

            // Deleting the placeholder users older builds created from concealed usage-report identities. Absent: on. "true" or
            // "false" (any case): as set. Anything else - "0", "no", "off", "disabled" - is not understood, and this is an
            // irreversible delete, so it fails closed: off, and the cleanup logs an Error naming the value (once per process).
            var cleanUpSetting = ConfigurationManager.AppSettings.Get(CleanUpConcealedIdentityUsersSettingName);
            if (string.IsNullOrWhiteSpace(cleanUpSetting))
            {
                this.CleanUpConcealedIdentityUsers = true;
            }
            else if (bool.TryParse(cleanUpSetting, out var cleanUpConcealedIdentityUsers))
            {
                this.CleanUpConcealedIdentityUsers = cleanUpConcealedIdentityUsers;
            }
            else
            {
                this.CleanUpConcealedIdentityUsers = false;
                this.CleanUpConcealedIdentityUsersUnparseableValue = cleanUpSetting.Trim();
            }

            // Optional cap on simultaneous Activity API summary fetches (default 8).
            // Prevents burst throttling when (contentTypes × timeChunks) is large.
            this.MaxSummaryFetchConcurrency = int.TryParse(ConfigurationManager.AppSettings.Get("MaxSummaryFetchConcurrency"), out var maxSummaryFetchConcurrency)
                && maxSummaryFetchConcurrency > 0
                ? maxSummaryFetchConcurrency
                : 8;

            // Import "aggressiveness" preset (High | Balanced | Gentle, default High). It provides
            // the default values for the burst/cadence knobs below so an admin can ease up CPU usage
            // with a single setting. Any explicit per-knob AppSetting still overrides the preset.
            this.ImportAggressiveness = ParseAggressiveness(ConfigurationManager.AppSettings.Get("ImportAggressiveness"));
            var preset = GetPreset(this.ImportAggressiveness);

            // Max simultaneous threads used to full-load audit reports (Office 365 Management Activity
            // API). Was a hardcoded 20; lower values reduce peak CPU on the (often 1-vCPU) App Service
            // plan. Preset-derived unless explicitly set & > 0.
            this.MaxAuditReportLoadConcurrency = int.TryParse(ConfigurationManager.AppSettings.Get("MaxAuditReportLoadConcurrency"), out var maxAuditReportLoadConcurrency)
                && maxAuditReportLoadConcurrency > 0
                ? maxAuditReportLoadConcurrency
                : preset.MaxAuditReportLoadConcurrency;

            // Max simultaneous threads InsertBatch uses to commit staged rows to SQL (was a hardcoded 20
            // inside ParallelListProcessor). Every InsertBatch importer - audit-event persistence, Copilot,
            // Power Platform and App Insights hits - funnels its SQL commit through this one choke point,
            // so it is the lever for the SQL Server CPU/DTU burst on commit. Lower values reduce the SQL
            // peak (and, for insert-bound commits, total SQL CPU). Preset-derived unless explicitly set & > 0.
            this.MaxSqlCommitConcurrency = int.TryParse(ConfigurationManager.AppSettings.Get("MaxSqlCommitConcurrency"), out var maxSqlCommitConcurrency)
                && maxSqlCommitConcurrency > 0
                ? maxSqlCommitConcurrency
                : preset.MaxSqlCommitConcurrency;

            // Time limits on the importer's own HTTP calls: the wait for a response to begin, and the longest gap while its body
            // arrives. Not preset-derived: how long Microsoft's services take doesn't depend on how hard we import.
            this.HttpResponseHeadersTimeoutSeconds = ReadIntSetting(nameof(HttpResponseHeadersTimeoutSeconds), DataUtils.Http.HttpResponseTimeLimits.DefaultHeadersTimeoutSeconds, minimum: 1);
            this.HttpResponseStallTimeoutSeconds = ReadIntSetting(nameof(HttpResponseStallTimeoutSeconds), DataUtils.Http.HttpResponseTimeLimits.DefaultStallTimeoutSeconds, minimum: 1);

            // Minutes the WebJob waits between import cycles (was a hardcoded 10). Preset-derived unless
            // explicitly set & > 0.
            this.ImportCyclePauseMinutes = int.TryParse(ConfigurationManager.AppSettings.Get("ImportCyclePauseMinutes"), out var importCyclePauseMinutes)
                && importCyclePauseMinutes > 0
                ? importCyclePauseMinutes
                : preset.ImportCyclePauseMinutes;

            // Minimum hours between the "static" non-fresh Graph imports (user metadata, user Teams
            // apps). These barely change intraday, so by default they run once a day instead of every
            // cycle. 0 disables the gate (runs every cycle). Preset-derived (High=0 i.e. legacy
            // every-cycle, Balanced/Gentle=24) unless explicitly set >= 0.
            this.GraphMetadataImportIntervalHours = int.TryParse(ConfigurationManager.AppSettings.Get("GraphMetadataImportIntervalHours"), out var graphMetadataImportIntervalHours)
                && graphMetadataImportIntervalHours >= 0
                ? graphMetadataImportIntervalHours
                : preset.NonFreshGraphIntervalHours;

            // Minimum hours between Teams crawls. Teams analytics (channel messages/reactions) is fresher
            // than user metadata and crawls incrementally via delta tokens, so it has its own knob and
            // can be made more frequent without un-gating the static imports. Same preset defaults.
            this.GraphTeamsImportIntervalHours = int.TryParse(ConfigurationManager.AppSettings.Get("GraphTeamsImportIntervalHours"), out var graphTeamsImportIntervalHours)
                && graphTeamsImportIntervalHours >= 0
                ? graphTeamsImportIntervalHours
                : preset.NonFreshGraphIntervalHours;

            // How long a user found to have no Exchange mailbox is skipped before being re-checked.
            // Mailbox-less users (unlicensed, on-premises, inactive, or guest accounts) return HTTP 404
            // from Graph on every sent-email call, forever, so re-checking them each 10-minute cycle is
            // pure waste and noise. The whole directory is re-swept on this interval so newly-licensed
            // users get picked up. 0 disables the skip list (re-checks everyone every cycle).
            this.SentEmailNoMailboxRetryHours = int.TryParse(ConfigurationManager.AppSettings.Get("SentEmailNoMailboxRetryHours"), out var sentEmailNoMailboxRetryHours)
                && sentEmailNoMailboxRetryHours >= 0
                ? sentEmailNoMailboxRetryHours
                : 24;

            // How long one import cycle may spend reading sent emails (#847); see the property.
            this.SentEmailMaxMinutesPerCycle = int.TryParse(ConfigurationManager.AppSettings.Get("SentEmailMaxMinutesPerCycle"), out var sentEmailMaxMinutesPerCycle)
                && sentEmailMaxMinutesPerCycle >= 0
                ? sentEmailMaxMinutesPerCycle
                : DefaultSentEmailMaxMinutesPerCycle;

            // Minimum hours between Copilot usage-report imports. Deliberately NOT preset-derived: the High
            // preset sets NonFreshGraphIntervalHours = 0 (every cycle) to preserve legacy behaviour for the
            // imports that already worked that way, and a 10-minute cycle would re-download and re-process
            // every licensed user's Copilot row against a source that only refreshes about every 48 hours.
            // This feature is new, so it has no legacy cadence to preserve and defaults to daily on every
            // preset. 0 disables the gate; the ForceGraphMetadataImport flag still overrides it for one run.
            this.GraphCopilotUsageReportsIntervalHours = int.TryParse(ConfigurationManager.AppSettings.Get("GraphCopilotUsageReportsIntervalHours"), out var graphCopilotUsageReportsIntervalHours)
                && graphCopilotUsageReportsIntervalHours >= 0
                ? graphCopilotUsageReportsIntervalHours
                : DefaultCopilotUsageReportsIntervalHours;

            // One-off force flag: bypass the cadence gate for the non-fresh Graph imports (user metadata,
            // user apps, Teams) for this run. Mirrors ForceUsageReportsImport. Default false.
            var forceGraphMetadataImport = ConfigurationManager.AppSettings.Get("ForceGraphMetadataImport");
            if (!string.IsNullOrEmpty(forceGraphMetadataImport)
                && bool.TryParse(forceGraphMetadataImport, out var forceGraphMetadataImportBool))
            {
                this.ForceGraphMetadataImport = forceGraphMetadataImportBool;
            }

            // One-off start offset (minutes) applied before the first import cycle, used to stagger the
            // two WebJobs so they don't peak on the shared App Service plan at the same time. 0 disables,
            // which is the default so an upgrade doesn't silently delay the first cycle. Opt in by setting
            // ImportStartStaggerMinutes (a good starting point is half the cycle pause).
            this.ImportStartStaggerMinutes = int.TryParse(ConfigurationManager.AppSettings.Get("ImportStartStaggerMinutes"), out var importStartStaggerMinutes)
                && importStartStaggerMinutes >= 0
                ? importStartStaggerMinutes
                : 0;

            ReadCopilotInteractionCognitiveSettings();

            // ---- Copilot AI interaction history (optional, one Graph call per user) -------------------
            // This import is uniquely expensive, so every knob below exists to bound how much of a cycle
            // it can consume. See CopilotInteractionHistoryImporter for how they combine.
            this.CopilotInteractionHistoryIntervalHours = int.TryParse(ConfigurationManager.AppSettings.Get("CopilotInteractionHistoryIntervalHours"), out var interactionIntervalHours)
                && interactionIntervalHours >= 0
                ? interactionIntervalHours
                : DefaultCopilotInteractionHistoryIntervalHours;

            this.CopilotInteractionHistoryMaxUsersPerCycle = int.TryParse(ConfigurationManager.AppSettings.Get("CopilotInteractionHistoryMaxUsersPerCycle"), out var interactionMaxUsers)
                && interactionMaxUsers > 0
                ? interactionMaxUsers
                : DefaultCopilotInteractionHistoryMaxUsersPerCycle;

            this.CopilotInteractionHistoryMaxDaysBackOnFirstRun = int.TryParse(ConfigurationManager.AppSettings.Get("CopilotInteractionHistoryMaxDaysBackOnFirstRun"), out var interactionMaxDaysBack)
                && interactionMaxDaysBack > 0
                ? interactionMaxDaysBack
                : DefaultCopilotInteractionHistoryMaxDaysBackOnFirstRun;

            this.CopilotInteractionHistoryEmptyUserBackOffHours = int.TryParse(ConfigurationManager.AppSettings.Get("CopilotInteractionHistoryEmptyUserBackOffHours"), out var interactionBackOffHours)
                && interactionBackOffHours >= 0
                ? interactionBackOffHours
                : DefaultCopilotInteractionHistoryEmptyUserBackOffHours;

            // ---- Agent cost imports (optional) --------------------------------------------------------
            this.CopilotStudioCreditsIntervalHours = int.TryParse(ConfigurationManager.AppSettings.Get("CopilotStudioCreditsIntervalHours"), out var creditsIntervalHours)
                && creditsIntervalHours >= 0
                ? creditsIntervalHours
                : DefaultCopilotStudioCreditsIntervalHours;

            this.CopilotStudioCreditsTrailingWindowDays = int.TryParse(ConfigurationManager.AppSettings.Get("CopilotStudioCreditsTrailingWindowDays"), out var creditsWindowDays)
                && creditsWindowDays > 0
                ? creditsWindowDays
                : DefaultCopilotStudioCreditsTrailingWindowDays;

            this.AzureCostImport = new AzureCostImportSettings
            {
                Scopes = AzureCostImportSettings.ParseList(ConfigurationManager.AppSettings.Get("AzureCostScopes")),
                MeterFilterValues = AzureCostImportSettings.ParseList(ConfigurationManager.AppSettings.Get("AzureCostMeterFilterValues")),
                MeterFilterDimension = !string.IsNullOrWhiteSpace(ConfigurationManager.AppSettings.Get("AzureCostMeterFilterDimension"))
                    ? ConfigurationManager.AppSettings.Get("AzureCostMeterFilterDimension").Trim()
                    : AzureCostImportSettings.DefaultMeterFilterDimension,
                TrailingWindowDays = int.TryParse(ConfigurationManager.AppSettings.Get("AzureCostTrailingWindowDays"), out var azureCostWindowDays)
                    && azureCostWindowDays > 0
                    ? azureCostWindowDays
                    : AzureCostImportSettings.DefaultTrailingWindowDays,
                IntervalHours = int.TryParse(ConfigurationManager.AppSettings.Get("AzureCostIntervalHours"), out var azureCostIntervalHours)
                    && azureCostIntervalHours >= 0
                    ? azureCostIntervalHours
                    : AzureCostImportSettings.DefaultIntervalHours,
                GroupBy = AzureCostImportSettings.ParseList(ConfigurationManager.AppSettings.Get("AzureCostGroupBy")),
            };
        }

        /// <summary>
        /// Parses the <c>ImportAggressiveness</c> AppSetting, defaulting to
        /// <see cref="ImportAggressivenessLevel.High"/> when missing or invalid.
        ///
        /// High is the default deliberately: it reproduces the legacy (pre-throttling) behaviour exactly,
        /// so upgrading does not silently slow anyone's import down. Easing CPU is opt-in.
        /// </summary>
        private static ImportAggressivenessLevel ParseAggressiveness(string raw)
        {
            if (!string.IsNullOrWhiteSpace(raw) && Enum.TryParse<ImportAggressivenessLevel>(raw.Trim(), ignoreCase: true, out var level))
            {
                return level;
            }
            return ImportAggressivenessLevel.High;
        }

        /// <summary>
        /// Preset default values for the burst/cadence knobs, keyed by aggressiveness level.
        /// Audit events &amp; hits keep the same cycle cadence at every level; only the audit burst
        /// concurrency (and, for Gentle, the cycle pause) change.
        /// </summary>
        private static AggressivenessPreset GetPreset(ImportAggressivenessLevel level)
        {
            switch (level)
            {
                case ImportAggressivenessLevel.High:
                    return new AggressivenessPreset { MaxAuditReportLoadConcurrency = 20, MaxSqlCommitConcurrency = 20, ImportCyclePauseMinutes = 10, NonFreshGraphIntervalHours = 0 };
                case ImportAggressivenessLevel.Gentle:
                    return new AggressivenessPreset { MaxAuditReportLoadConcurrency = 3, MaxSqlCommitConcurrency = 3, ImportCyclePauseMinutes = 20, NonFreshGraphIntervalHours = 24 };
                case ImportAggressivenessLevel.Balanced:
                default:
                    return new AggressivenessPreset { MaxAuditReportLoadConcurrency = 8, MaxSqlCommitConcurrency = 8, ImportCyclePauseMinutes = 10, NonFreshGraphIntervalHours = 24 };
            }
        }

        private sealed class AggressivenessPreset
        {
            public int MaxAuditReportLoadConcurrency { get; set; }
            public int MaxSqlCommitConcurrency { get; set; }
            public int ImportCyclePauseMinutes { get; set; }

            /// <summary>Default daily-gate (hours) for the non-fresh Graph imports. 0 = every cycle (legacy).</summary>
            public int NonFreshGraphIntervalHours { get; set; }
        }

        /// <summary>
        /// Makes the runtime service principal available as a fallback identity for Azure SQL, for
        /// deployments where the database has SQL authentication disabled and the connection string
        /// therefore carries no login.
        /// </summary>
        /// <remarks>
        /// Only a fallback: <see cref="DataUtils.Sql.AzureSqlTokenAuth"/> prefers the App Service's own
        /// system-assigned managed identity, which is the identity the installer grants database access
        /// to. This covers hosts with no managed identity (a hybrid runbook worker, an on-premises job)
        /// and mirrors how Storage / Service Bus / Azure AI Language already fall back to the runtime principal.
        /// Registered with SetCredentialIfNotSet so it never displaces a credential a caller chose
        /// deliberately - notably the installer's own principal during a schema upgrade.
        /// </remarks>
        private void RegisterAzureSqlFallbackCredential()
        {
            if (DataUtils.Sql.AzureSqlTokenAuth.HasHostManagedIdentity()) return;

            if (this.TenantGUID == Guid.Empty
                || string.IsNullOrEmpty(this.ClientID)
                || string.IsNullOrEmpty(this.ClientSecret))
            {
                return;
            }

            DataUtils.Sql.AzureSqlTokenAuth.SetCredentialIfNotSet(
                new Azure.Identity.ClientSecretCredential(this.TenantGUID.ToString(), this.ClientID, this.ClientSecret));
        }

        public string BuildLabel { get; set; }
        public string AppInsightsContainerName { get; set; }
        public string AppInsightsConnectionString { get; set; }

        public int MetadataRefreshMinutes { get; set; } = 24 * 60; // 24 hours

        public string ClientID { get; set; }
        public string ClientSecret { get; set; }
        public string TenantDomain { get; set; }
        public Guid TenantGUID { get; set; }
        public bool UseClientCertificate { get; set; } = false;

        public string KeyVaultUrl { get; set; }
        public bool EnableDefaultHealthChecks { get; set; }

        /// <summary>
        /// Default: https://login.microsoftonline.com/
        /// </summary>
        public string AADInstance { get; set; }
        public string WebAppURL { get; set; }

        /// <summary>
        /// Default {AADInstance}/{TenantGUID} (https://login.microsoftonline.com/0000-000-00000/)
        /// </summary>
        public string Authority => this.AADInstance + this.TenantGUID;


        /// <summary>
        /// Time-span to query API for in a single request
        /// </summary>
        public TimeSpan ChunkSize { get; set; }

        /// <summary>
        /// List of content-types to import
        /// </summary>
        public List<string> ContentTypesToRead
        {
            get
            {
                var tokens = ContentTypesString.Split(";".ToCharArray(), StringSplitOptions.RemoveEmptyEntries);
                return tokens.ToList();
            }
        }

        public string ContentTypesString { get; set; }

        public int DaysBeforeNowToDownload { get; set; }

        /// <summary>Default for <see cref="UsageReportsDaysBack"/>: a few days inside the ~28 Graph retains.</summary>
        public const int DefaultUsageReportsDaysBack = 25;

        /// <summary>Graph only answers usage-report dates within about the last 28 days.</summary>
        public const int MaxUsageReportsDaysBack = 28;

        /// <summary>
        /// How many days back the Graph daily usage reports (Teams, Outlook, OneDrive, SharePoint, Yammer, apps and
        /// platforms) are requested. Independent of <see cref="DaysBeforeNowToDownload"/>, the audit-log window. Set with
        /// the <c>UsageReportsDaysBack</c> AppSetting; a missing, invalid or non-positive value uses
        /// <see cref="DefaultUsageReportsDaysBack"/>, and anything above <see cref="MaxUsageReportsDaysBack"/> is capped.
        /// Once a report has completed, the days it stored that Graph no longer changes are skipped, so the whole window
        /// is downloaded only on a report's first run - or again after a save that failed part-way.
        /// </summary>
        public int UsageReportsDaysBack { get; set; } = DefaultUsageReportsDaysBack;

        /// <summary>Optional recovery namespace for the coverage ledger. Set the same new GUID on all hosts while offline.</summary>
        public string UsageReportCoverageGeneration { get; set; }

        private static int ParseUsageReportsDaysBack(string raw)
        {
            if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var days) || days <= 0)
            {
                return DefaultUsageReportsDaysBack;
            }

            return Math.Min(days, MaxUsageReportsDaysBack);
        }

        /// <summary>
        /// Resolve Copilot file + meeting resource metadata from the Graph (file name/site, meeting
        /// name/date). Default true. When false, Copilot interactions are still imported with their agent
        /// metadata (agent id/name/type, cost, messages, accessed resources) but the per-event Graph
        /// resolution is skipped - removing serial, network-bound calls from the save path. Set false when
        /// only Copilot agent-level reporting is needed.
        /// </summary>
        public bool ResolveCopilotResourceMetadata { get; set; }

        public string MessageTraceMatch { get; set; }
        public string MessageTraceContainer { get; set; } = "message-traces";
        public const long MaxMessageTraceBodyBytes = 256L * 1024 * 1024;
        public long MessageTraceMaxBodyBytes { get; set; } = 32L * 1024 * 1024;
        public int MessageTraceMaxPerHour { get; set; } = 500;

        /// <summary>
        /// Optional: how many days before today to start reading hits from App Insights.
        /// When set, overrides the default scan-from date logic in the App Insights importer.
        /// The -readHitsDaysBeforeToday command line argument takes precedence over this value.
        /// </summary>
        public int? ReadHitsDaysBeforeToday { get; set; } = null;

        /// <summary>
        /// Number of minutes to overlap between time chunks to prevent missing events at boundaries.
        /// Default: 5 minutes
        /// </summary>
        public int TimeChunkOverlapMinutes { get; set; } = 5;

        public string CognitiveEndpoint { get; set; }
        public string CognitiveKey { get; set; }

        /// <summary>
        /// Optional Azure AI Language code for sent-email sentiment. Unset keeps the service's English default;
        /// no per-email detection call is made.
        /// </summary>
        public string SentEmailSentimentLanguage { get; set; }

        /// <summary>
        /// True when we have enough configuration to talk to Azure AI Language. Valid if the
        /// endpoint is set AND we have either a key (legacy auth) OR the runtime service
        /// principal credentials (used for RBAC/Entra ID auth when the resource has key auth
        /// disabled - <c>403 AuthenticationTypeDisabled</c>).
        /// </summary>
        public bool IsValidCognitiveConfig =>
            !string.IsNullOrEmpty(this.CognitiveEndpoint) &&
            (!string.IsNullOrEmpty(this.CognitiveKey) || HasRuntimeServicePrincipal);

        private bool HasRuntimeServicePrincipal =>
            this.TenantGUID != Guid.Empty &&
            !string.IsNullOrEmpty(this.ClientID) &&
            !string.IsNullOrEmpty(this.ClientSecret);

        /// <summary>
        /// Builds a <see cref="DataUtils.CognitiveServicesClient"/> from the configured
        /// cognitive endpoint. Initially uses key auth when the key is set, otherwise builds
        /// an RBAC client (<see cref="Azure.Identity.ClientSecretCredential"/> from the
        /// runtime service principal). The returned wrapper also auto-retries with RBAC when
        /// a key-auth call is rejected at runtime (e.g. <c>403 AuthenticationTypeDisabled</c>),
        /// so callers don't need to react to <c>disableLocalAuth</c> being toggled on the
        /// resource.
        /// Returns <c>null</c> when no usable configuration is present.
        /// </summary>
        public DataUtils.CognitiveServicesClient CreateCognitiveServicesClient(Microsoft.Extensions.Logging.ILogger logger = null)
        {
            return DataUtils.CognitiveServicesClient.TryCreate(
                this.CognitiveEndpoint,
                this.CognitiveKey,
                this.TenantGUID == Guid.Empty ? null : this.TenantGUID.ToString(),
                this.ClientID,
                this.ClientSecret,
                logger);
        }

        public ImportTaskSettings ImportJobSettings { get; set; }

        /// <summary>
        /// Opt-in limit on distinct channels visited. Zero removes only the channel-count limit.
        /// </summary>
        public int TeamsMaxChannelsPerTeamPerCycle { get; set; }

        /// <summary>Operator setting: Graph message and reply pages shared by a Team per crawl. Zero opts out.</summary>
        public int TeamsMaxPagesPerTeamPerCycle { get; set; } = DefaultTeamsMaxPagesPerTeamPerCycle;
        public const int DefaultTeamsMaxPagesPerTeamPerCycle = 256;

        /// <summary>App Service application setting that switches the Copilot credit history preview on.</summary>
        public const string CopilotCostConnectionEnabledSettingName = "CopilotCostConnectionEnabled";

        /// <summary>
        /// PREVIEW. Whether the Copilot credit history connection is switched on for this deployment.
        /// </summary>
        /// <remarks>
        /// The installer writes this setting from <see cref="ImportTaskSettings.CopilotCostManagement"/> on
        /// every run (always "true" or "false"), so it mirrors the saved installer toggle. Only a value that
        /// parses as <c>true</c> enables it; a missing or malformed value is off rather than guessed.
        /// </remarks>
        public bool CopilotCostConnectionEnabled { get; set; } = false;

        /// <summary>Strict parse of <see cref="CopilotCostConnectionEnabledSettingName"/>: anything but "true" is off.</summary>
        public static bool ParseCopilotCostConnectionEnabled(string value)
        {
            return bool.TryParse(value?.Trim(), out var enabled) && enabled;
        }

        public string StatsApiSecret { get; set; } = null;
        public string StatsApiUrl { get; set; } = null;

        public AppConnectionStrings ConnectionStrings { get; set; } = null;

        /// <summary>
        /// Optional filter for user groups
        /// </summary>
        public string UserGroupsFilter { get; set; }

        /// <summary>
        /// When true, bypasses the "recently imported" gate for Graph usage reports and runs every invocation.
        /// Intended for development/manual reruns. Default false.
        /// </summary>
        public bool ForceUsageReportsImport { get; set; } = false;

        /// <summary>App setting behind <see cref="CleanUpConcealedIdentityUsers"/>.</summary>
        public const string CleanUpConcealedIdentityUsersSettingName = "CleanUpConcealedIdentityUsers";

        /// <summary>
        /// Whether the activity importer deletes, a bounded slice per cycle, the placeholder users that versions before the
        /// concealed-identity fix created from concealed (hashed) usage-report identities, together with their usage-report
        /// rows. Default true when the <c>CleanUpConcealedIdentityUsers</c> app setting is absent; <c>false</c> turns it off.
        /// A value that is present but is neither <c>true</c> nor <c>false</c> (<c>0</c>, <c>no</c>, <c>off</c>) also turns it
        /// off - the delete is irreversible, so it fails closed - and is reported in
        /// <see cref="CleanUpConcealedIdentityUsersUnparseableValue"/>. A runtime setting only - not part of the installer's
        /// saved configuration.
        /// </summary>
        public bool CleanUpConcealedIdentityUsers { get; set; } = true;

        /// <summary>The value of the <c>CleanUpConcealedIdentityUsers</c> app setting when it was present but not a boolean; otherwise null.</summary>
        public string CleanUpConcealedIdentityUsersUnparseableValue { get; set; }

        /// <summary>
        /// Maximum simultaneous Activity API summary fetches (per importer instance).
        /// Default 8. Lower values reduce throttling risk; higher values increase wall-clock throughput.
        /// </summary>
        public int MaxSummaryFetchConcurrency { get; set; } = 8;

        /// <summary>
        /// Import "aggressiveness" preset that supplies the default burst/cadence knobs below.
        /// Default <see cref="ImportAggressivenessLevel.High"/>, which reproduces the legacy
        /// (pre-throttling) behaviour so an upgrade changes nothing until an admin opts in. Set via the
        /// <c>ImportAggressiveness</c> AppSetting (High | Balanced | Gentle).
        /// </summary>
        public ImportAggressivenessLevel ImportAggressiveness { get; set; } = ImportAggressivenessLevel.High;

        /// <summary>
        /// Maximum simultaneous threads used to full-load audit reports from the Office 365 Management
        /// Activity API. Lower values reduce peak CPU. Preset-derived (High=20, Balanced=8, Gentle=3)
        /// unless the <c>MaxAuditReportLoadConcurrency</c> AppSetting is set &amp; &gt; 0.
        /// </summary>
        public int MaxAuditReportLoadConcurrency { get; set; } = 20;

        /// <summary>
        /// Maximum simultaneous threads <see cref="DataUtils.Sql.Inserts.InsertBatch{T}"/> uses to commit
        /// staged rows to SQL (was a hardcoded 20 inside <c>ParallelListProcessor</c>). This is the single
        /// choke point for every InsertBatch importer's SQL commit (audit-event persistence, Copilot,
        /// Power Platform, App Insights hits), so lowering it eases the SQL Server CPU/DTU burst on commit.
        /// Preset-derived (High=20, Balanced=8, Gentle=3) unless the <c>MaxSqlCommitConcurrency</c>
        /// AppSetting is set &amp; &gt; 0. Applied at WebJob startup via
        /// <c>InsertBatchConcurrency.MaxConcurrentThreads</c>.
        /// </summary>
        public int MaxSqlCommitConcurrency { get; set; } = 20;

        /// <summary>
        /// Longest wait, in seconds, for one attempt of an importer HTTP call to begin answering. Default 600, unless the
        /// <c>HttpResponseHeadersTimeoutSeconds</c> AppSetting is set &amp; &gt; 0. Applied at WebJob startup via
        /// <c>HttpResponseTimeLimits</c>; <c>AutoThrottleHttpClient</c> says how the limits work together.
        /// </summary>
        public int HttpResponseHeadersTimeoutSeconds { get; set; } = DataUtils.Http.HttpResponseTimeLimits.DefaultHeadersTimeoutSeconds;

        /// <summary>
        /// Longest gap, in seconds, with no data arriving while a response is downloaded, however long the whole download takes.
        /// Default 300, unless the <c>HttpResponseStallTimeoutSeconds</c> AppSetting is set &amp; &gt; 0.
        /// </summary>
        public int HttpResponseStallTimeoutSeconds { get; set; } = DataUtils.Http.HttpResponseTimeLimits.DefaultStallTimeoutSeconds;

        /// <summary>
        /// Minutes the WebJob waits between import cycles. Preset-derived (High/Balanced=10, Gentle=20)
        /// unless the <c>ImportCyclePauseMinutes</c> AppSetting is set &amp; &gt; 0.
        /// </summary>
        public int ImportCyclePauseMinutes { get; set; } = 10;

        /// <summary>
        /// Minimum hours between the "static" non-fresh Graph imports (user metadata, user Teams apps).
        /// Preset-derived (High=0 i.e. every cycle/legacy, Balanced/Gentle=24) unless the
        /// <c>GraphMetadataImportIntervalHours</c> AppSetting is set &gt;= 0. 0 disables the gate.
        /// </summary>
        public int GraphMetadataImportIntervalHours { get; set; } = 0;

        /// <summary>
        /// Minimum hours between Teams crawls (channel messages/reactions, etc). Separate from
        /// <see cref="GraphMetadataImportIntervalHours"/> because Teams data is fresher and crawls
        /// incrementally. Preset-derived (High=0, Balanced/Gentle=24) unless the
        /// <c>GraphTeamsImportIntervalHours</c> AppSetting is set &gt;= 0. 0 disables the gate.
        /// </summary>
        public int GraphTeamsImportIntervalHours { get; set; } = 0;

        /// <summary>
        /// Default hours between Copilot usage-report imports. The source data only refreshes roughly every
        /// 48 hours, so anything more frequent re-processes every licensed user for nothing.
        /// </summary>
        public const int DefaultCopilotUsageReportsIntervalHours = 24;

        /// <summary>
        /// Minimum hours between imports of the Graph Microsoft 365 Copilot usage reports. Unlike the other
        /// Graph cadence knobs this is NOT preset-derived - see the comment where it is read - and defaults to
        /// <see cref="DefaultCopilotUsageReportsIntervalHours"/> on every preset. Override with the
        /// <c>GraphCopilotUsageReportsIntervalHours</c> AppSetting; 0 disables the gate.
        /// </summary>
        public int GraphCopilotUsageReportsIntervalHours { get; set; } = DefaultCopilotUsageReportsIntervalHours;

        /// <summary>
        /// When true, bypasses the cadence gate for the non-fresh Graph imports (user metadata, user
        /// Teams apps, Teams crawl) for one run - the equivalent of <see cref="ForceUsageReportsImport"/>
        /// for those imports. Default false.
        /// </summary>
        public bool ForceGraphMetadataImport { get; set; } = false;

        /// <summary>
        /// Hours a user found to have no Exchange mailbox is skipped by the sent-emails import before
        /// being re-checked. Such users (unlicensed, on-premises, inactive, or guests) return HTTP 404
        /// from Graph on every call, permanently. Default 24; 0 disables the skip list entirely.
        /// Overridable with the <c>SentEmailNoMailboxRetryHours</c> AppSetting.
        /// </summary>
        public int SentEmailNoMailboxRetryHours { get; set; } = 24;

        /// <summary>
        /// An hour. The rest of the cycle is due again 10 to 20 minutes after sent email finishes (<see cref="ImportCyclePauseMinutes"/>),
        /// so this is about the longest that reading mailboxes can hold back the near-real-time audit import, while a tenant whose
        /// mailboxes are all read within the hour still has every one read on every cycle.
        /// </summary>
        public const int DefaultSentEmailMaxMinutesPerCycle = 60;

        /// <summary>
        /// Minutes one import cycle may spend reading sent emails, which it does after every other import (#847). When they are
        /// up, no further mailbox is started, and the next cycle carries on with the ones not reached. 0 means no limit: every
        /// mailbox is read on every cycle, however long that takes. A missing, negative or non-numeric value means the default,
        /// <see cref="DefaultSentEmailMaxMinutesPerCycle"/>. Overridable with the <c>SentEmailMaxMinutesPerCycle</c> AppSetting.
        /// </summary>
        public int SentEmailMaxMinutesPerCycle { get; set; } = DefaultSentEmailMaxMinutesPerCycle;

        /// <summary>
        /// One-off start offset (minutes) applied before the first import cycle, used to stagger the
        /// two WebJobs so they don't peak on the shared App Service plan simultaneously. Default = half
        /// the cycle pause. 0 disables.
        /// </summary>
        public int ImportStartStaggerMinutes { get; set; } = 0;

        // Reads the App Service variable first, then the config file. App Service also applies its app settings and
        // connection strings to the WebJob's configuration (see the SQLAzure note in the WebJob's App.Template.config,
        // #511), so settings read only through ConfigurationManager, such as ClientID, still reach the hosted job.
        private static string ReadRuntimeSetting(string name) =>
            Environment.GetEnvironmentVariable("APPSETTING_" + name) ??
            Environment.GetEnvironmentVariable(name) ?? ConfigurationManager.AppSettings.Get(name);

        #region Copilot interaction cognitive enrichment (cost controls)

        /// <summary>Default language prompts are analysed in when detection is off or gives no usable answer.</summary>
        public const string DefaultCopilotInteractionCognitiveDefaultLanguage = "en";

        /// <summary>
        /// Default length a prompt is cut to before it is sent to Azure AI Language: one text record, which is
        /// the unit each operation is billed by.
        /// </summary>
        public const int DefaultCopilotInteractionCognitiveMaxChars = 1000;

        /// <summary>Default minimum number of words a prompt needs before it is worth scoring.</summary>
        public const int DefaultCopilotInteractionCognitiveMinWords = 3;

        /// <summary>Default scoring window in days. Older prompts import their statistics but are not scored.</summary>
        public const int DefaultCopilotInteractionCognitiveMaxDaysBack = 7;

        /// <summary>
        /// Score the sentiment of Copilot prompts. Default true. Independent of the other two analyses: switching
        /// it off stops the sentiment call and nothing else. <c>CopilotInteractionSentimentEnabled</c>.
        /// </summary>
        public bool CopilotInteractionSentimentEnabled { get; set; } = true;

        /// <summary>
        /// Extract key phrases from Copilot prompts. Default true. <c>CopilotInteractionKeyPhrasesEnabled</c>.
        /// </summary>
        public bool CopilotInteractionKeyPhrasesEnabled { get; set; } = true;

        /// <summary>
        /// Detect the language of Copilot prompts. Default true. When off, prompts carry no language and the
        /// other analyses use <see cref="CopilotInteractionCognitiveDefaultLanguage"/>.
        /// <c>CopilotInteractionLanguageDetectionEnabled</c>.
        /// </summary>
        public bool CopilotInteractionLanguageDetectionEnabled { get; set; } = true;

        /// <summary>
        /// ISO 639-1 language that sentiment and key phrases use for a prompt whose language was not detected
        /// (detection off, failed, or unknown). Default "en". <c>CopilotInteractionCognitiveDefaultLanguage</c>.
        /// </summary>
        public string CopilotInteractionCognitiveDefaultLanguage { get; set; } = DefaultCopilotInteractionCognitiveDefaultLanguage;

        /// <summary>
        /// Prompts are cut to this many characters, on a word boundary, before they are analysed. Azure AI
        /// Language bills one text record per started 1,000 characters, per operation. Default 1000.
        /// <c>CopilotInteractionCognitiveMaxChars</c>.
        /// </summary>
        public int CopilotInteractionCognitiveMaxChars { get; set; } = DefaultCopilotInteractionCognitiveMaxChars;

        /// <summary>
        /// Prompts with fewer words than this ("thanks", "ok", "try again") are not analysed. Default 3; 0 turns
        /// the check off. <c>CopilotInteractionCognitiveMinWords</c>.
        /// </summary>
        public int CopilotInteractionCognitiveMinWords { get; set; } = DefaultCopilotInteractionCognitiveMinWords;

        /// <summary>
        /// Only prompts created in the last this-many days are analysed; older ones (a first-run backfill) import
        /// their statistics only. Default 7; 0 analyses everything. <c>CopilotInteractionCognitiveMaxDaysBack</c>.
        /// </summary>
        public int CopilotInteractionCognitiveMaxDaysBack { get; set; } = DefaultCopilotInteractionCognitiveMaxDaysBack;

        /// <summary>
        /// Soft per-cycle ceiling on the prompts sent for analysis. Once reached, the remaining due users wait for
        /// this import's next run. Default 0, unlimited. <c>CopilotInteractionCognitiveMaxPromptsPerCycle</c>.
        /// </summary>
        public int CopilotInteractionCognitiveMaxPromptsPerCycle { get; set; } = 0;

        /// <summary>
        /// Entra ID groups that scope the Copilot interaction-history import only, in the same format as
        /// <see cref="UserGroupsFilter"/> and intersected with it. Unset means the import follows
        /// <see cref="UserGroupsFilter"/> alone. <c>CopilotInteractionHistoryGroupsFilter</c>.
        /// </summary>
        public string CopilotInteractionHistoryGroupsFilter { get; set; }

        /// <summary>
        /// Limit the Copilot interaction-history import to users holding a Microsoft 365 Copilot licence, as the
        /// users import last recorded it. Default false. <c>CopilotInteractionHistoryCopilotLicensedOnly</c>.
        /// </summary>
        public bool CopilotInteractionHistoryCopilotLicensedOnly { get; set; } = false;

        private void ReadCopilotInteractionCognitiveSettings()
        {
            this.CopilotInteractionSentimentEnabled = ReadBoolSetting(nameof(CopilotInteractionSentimentEnabled), true);
            this.CopilotInteractionKeyPhrasesEnabled = ReadBoolSetting(nameof(CopilotInteractionKeyPhrasesEnabled), true);
            this.CopilotInteractionLanguageDetectionEnabled = ReadBoolSetting(nameof(CopilotInteractionLanguageDetectionEnabled), true);

            var defaultLanguage = ReadRuntimeSetting(nameof(CopilotInteractionCognitiveDefaultLanguage));
            this.CopilotInteractionCognitiveDefaultLanguage = string.IsNullOrWhiteSpace(defaultLanguage)
                ? DefaultCopilotInteractionCognitiveDefaultLanguage
                : defaultLanguage.Trim();

            this.CopilotInteractionCognitiveMaxChars = ReadIntSetting(nameof(CopilotInteractionCognitiveMaxChars), DefaultCopilotInteractionCognitiveMaxChars, minimum: 1);
            this.CopilotInteractionCognitiveMinWords = ReadIntSetting(nameof(CopilotInteractionCognitiveMinWords), DefaultCopilotInteractionCognitiveMinWords, minimum: 0);
            this.CopilotInteractionCognitiveMaxDaysBack = ReadIntSetting(nameof(CopilotInteractionCognitiveMaxDaysBack), DefaultCopilotInteractionCognitiveMaxDaysBack, minimum: 0);
            this.CopilotInteractionCognitiveMaxPromptsPerCycle = ReadIntSetting(nameof(CopilotInteractionCognitiveMaxPromptsPerCycle), 0, minimum: 0);

            this.CopilotInteractionHistoryGroupsFilter = ReadRuntimeSetting(nameof(CopilotInteractionHistoryGroupsFilter));
            this.CopilotInteractionHistoryCopilotLicensedOnly = ReadBoolSetting(nameof(CopilotInteractionHistoryCopilotLicensedOnly), false);
        }

        private static bool ReadBoolSetting(string name, bool defaultValue) =>
            bool.TryParse(ReadRuntimeSetting(name), out var value) ? value : defaultValue;

        private static int ReadIntSetting(string name, int defaultValue, int minimum) =>
            int.TryParse(ReadRuntimeSetting(name), out var value) && value >= minimum ? value : defaultValue;

        #endregion

        #region Copilot AI interaction history

        public string FoundryPromptCategorisationEndpoint { get; set; }
        public string FoundryPromptCategorisationDeployment { get; set; }
        public string FoundryPromptCategorisationKey { get; set; }

        /// <summary>Full prompts and responses, and response summaries, in the governed <c>conversation_content</c> schema.
        /// Off unless switched on; see the interaction-history readme.</summary>
        public global::Common.Entities.ConversationContent.ConversationContentSettings ConversationContent { get; set; } =
            new global::Common.Entities.ConversationContent.ConversationContentSettings();

        /// <summary>Default cadence for the interaction-history import: once a day.</summary>
        public const int DefaultCopilotInteractionHistoryIntervalHours = 24;

        /// <summary>
        /// Default per-cycle user cap. Deliberately small: the endpoint is one HTTP call per user and this
        /// feature is meant for a pilot group, not a whole tenant.
        /// </summary>
        public const int DefaultCopilotInteractionHistoryMaxUsersPerCycle = 500;

        /// <summary>Default backfill window the first time a user is seen.</summary>
        public const int DefaultCopilotInteractionHistoryMaxDaysBackOnFirstRun = 30;

        /// <summary>Default back-off before re-calling a user who keeps returning nothing.</summary>
        public const int DefaultCopilotInteractionHistoryEmptyUserBackOffHours = 72;

        /// <summary>
        /// Minimum hours between Copilot interaction-history imports. Defaults to
        /// <see cref="DefaultCopilotInteractionHistoryIntervalHours"/>; override with the
        /// <c>CopilotInteractionHistoryIntervalHours</c> AppSetting. 0 disables the gate (runs every cycle),
        /// which is only sensible for a very small pilot group.
        /// </summary>
        public int CopilotInteractionHistoryIntervalHours { get; set; } = DefaultCopilotInteractionHistoryIntervalHours;

        /// <summary>
        /// Hard ceiling on how many users the interaction-history import will call Graph for in a single
        /// cycle. Users are processed oldest-watermark-first, so a scope larger than the cap still gets
        /// covered - just over several cycles, round-robin. Override with
        /// <c>CopilotInteractionHistoryMaxUsersPerCycle</c>.
        /// </summary>
        public int CopilotInteractionHistoryMaxUsersPerCycle { get; set; } = DefaultCopilotInteractionHistoryMaxUsersPerCycle;

        /// <summary>
        /// How far back to reach the first time a user is imported (they have no watermark yet). Bounds the
        /// cost of onboarding a pilot group. Override with
        /// <c>CopilotInteractionHistoryMaxDaysBackOnFirstRun</c>.
        /// </summary>
        public int CopilotInteractionHistoryMaxDaysBackOnFirstRun { get; set; } = DefaultCopilotInteractionHistoryMaxDaysBackOnFirstRun;

        /// <summary>
        /// How long a user who returned no interactions (usually because they have no
        /// <c>M365_COPILOT_BUSINESS_CHAT</c> service plan) is skipped before being retried. Stops unlicensed
        /// users consuming the per-cycle call budget forever. 0 disables the back-off. Override with
        /// <c>CopilotInteractionHistoryEmptyUserBackOffHours</c>.
        /// </summary>
        public int CopilotInteractionHistoryEmptyUserBackOffHours { get; set; } = DefaultCopilotInteractionHistoryEmptyUserBackOffHours;

        #endregion

        #region Agent costs

        /// <summary>Default cadence for the Copilot Studio credit import: once a day.</summary>
        /// <remarks>
        /// Microsoft recalculates consumption as usage days settle, and the entitlement response carries a
        /// "last updated on" date that normally lags by a day or more. Polling more often re-reads the same
        /// numbers.
        /// </remarks>
        public const int DefaultCopilotStudioCreditsIntervalHours = 24;

        /// <summary>
        /// Default trailing window re-read on every Copilot Studio credit run: 28 complete days, ending yesterday. Microsoft
        /// notes that values within its 30-day refresh window can still change as late data arrives, a run costs one report
        /// however long the window, and 28 days is the window verified against the live service with this product's own app
        /// registration.
        /// </summary>
        public const int DefaultCopilotStudioCreditsTrailingWindowDays = 28;

        /// <summary>
        /// Hard ceiling on the Copilot Studio trailing window.
        /// </summary>
        /// <remarks>
        /// Microsoft's Copilot Credit usage reports API only accepts a start date within its lookback - "30 days by default" -
        /// and rejects anything earlier (HTTP 400). Whether a start date exactly 30 days back is accepted is not documented,
        /// so the ceiling is the 28 days verified against the live service; a larger setting is capped rather than turned
        /// into a request Microsoft might refuse. Days older than the window keep the figures already stored for them.
        /// </remarks>
        public const int MaxCopilotStudioCreditsTrailingWindowDays = 28;

        /// <summary>
        /// Minimum hours between Copilot Studio credit imports. Override with the
        /// <c>CopilotStudioCreditsIntervalHours</c> AppSetting; 0 disables the gate.
        /// </summary>
        public int CopilotStudioCreditsIntervalHours { get; set; } = DefaultCopilotStudioCreditsIntervalHours;

        /// <summary>
        /// How many days back the Copilot Studio credit import re-reads on every run, so restated usage days
        /// are corrected rather than frozen at their first value. Override with
        /// <c>CopilotStudioCreditsTrailingWindowDays</c>.
        /// </summary>
        public int CopilotStudioCreditsTrailingWindowDays { get; set; } = DefaultCopilotStudioCreditsTrailingWindowDays;

        /// <summary>
        /// Azure Cost Management import settings. Never null - an unconfigured instance simply reports
        /// <see cref="AzureCostImportSettings.IsConfigured"/> false, and the import declines to run.
        /// </summary>
        public AzureCostImportSettings AzureCostImport { get; set; } = new AzureCostImportSettings();

        #endregion
    }

    /// <summary>
    /// Import aggressiveness presets. Higher levels favour wall-clock speed (more parallelism,
    /// shorter pauses); lower levels favour low, steady CPU usage on the shared App Service plan.
    /// Audit events &amp; hits keep the same cycle cadence at every level.
    /// </summary>
    public enum ImportAggressivenessLevel
    {
        /// <summary>Default. Fastest, highest peak CPU. Full legacy behaviour: 20 audit-load threads, 20 SQL-commit threads, 10-min pause, and the non-fresh Graph imports run every cycle (interval 0). Chosen as the default so upgrading never slows an existing deployment down.</summary>
        High,

        /// <summary>Modestly eased: 8 audit-load threads, 8 SQL-commit threads, 10-min pause, non-fresh Graph imports daily-gated (24h).</summary>
        Balanced,

        /// <summary>Lowest CPU: 3 audit-load threads, 20-min pause, non-fresh Graph imports daily-gated (24h).</summary>
        Gentle
    }
}
