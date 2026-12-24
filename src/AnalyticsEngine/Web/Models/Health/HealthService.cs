using Azure.Core;
using Azure.Identity;
using Common.Entities;
using Common.Entities.Config;
using Common.Entities.CopilotCosts;
using Common.Entities.State;
using DataUtils;
using DataUtils.AppInsights;
using DataUtils.Health;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using Web.AnalyticsWeb.Models.Calls;

namespace Web.AnalyticsWeb.Models.Health
{
    /// <summary>
    /// Builds the in-app Health tab's "is it working?" data, one <b>independently cached</b> sub-section
    /// at a time (Data / Import liveness / Exceptions / Component health / Configuration) plus a cheap
    /// roll-up <see cref="HealthSummary"/>. The SPA fetches only the sub-section the user is looking at,
    /// so opening Health no longer runs every SQL scan + App Insights query at once.
    ///
    /// Performance: the SQL section uses a short per-query command timeout, runs its two heavy tables in
    /// parallel on separate contexts, and folds each table's 24h/7d counts + freshness into a single pass
    /// (see <see cref="SqlHealthDataSource"/>). On a very large tenant those scans degrade to a per-metric
    /// error instead of hanging the request (mirrors <c>ProfilingStatusAPIController</c>) - the cheap
    /// approximate counts still show. The overall roll-up (Overview) deliberately skips those scans
    /// entirely and only probes database reachability with <c>SELECT 1</c>.
    ///
    /// Reuses the app's existing Entra credential (honouring certificate auth) + App Insights connection
    /// string, so no new API key or config is required. See HEALTH-MONITORING-DESIGN.md (#144).
    ///
    /// SQL access is behind <see cref="IHealthDataSource"/> and caching behind <see cref="IHealthCache"/>
    /// so the section-building logic is testable without a database (issues #379 / #381).
    /// </summary>
    public class HealthService
    {
        public const int CacheSeconds = 60;
        private const decimal CopilotInteractionIdWarningPercent = 75m;

        internal static readonly IReadOnlyDictionary<string, string> ImportLabelsBySettingProperty =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { nameof(ImportTaskSettings.ActivityLog), "Activity/audit" },
                { nameof(ImportTaskSettings.Copilot), "Copilot" },
                { nameof(ImportTaskSettings.CopilotInteractionHistory), "Copilot AI interaction history (tenant-wide unless scoped)" },
                { nameof(ImportTaskSettings.ImportPowerPlatform), "Power Platform" },
                { nameof(ImportTaskSettings.ImportDlp), "DLP policy events" },
                { nameof(ImportTaskSettings.GraphUsersMetadata), "User metadata" },
                { nameof(ImportTaskSettings.GraphUsageReports), "Usage reports" },
                { nameof(ImportTaskSettings.GraphCopilotUsageReports), "Copilot usage reports (Graph)" },
                { nameof(ImportTaskSettings.Agent365PackageCatalog), "Agent 365 package catalog" },
                { nameof(ImportTaskSettings.GraphTeams), "Teams" },
                { nameof(ImportTaskSettings.WebTraffic), "Web traffic" },
                { nameof(ImportTaskSettings.SentEmails), "Sent emails" },
                { nameof(ImportTaskSettings.Calls), "Teams calls" },
                { nameof(ImportTaskSettings.CopilotStudioCredits), "Copilot Studio credits (billed)" },
                { nameof(ImportTaskSettings.AzureCostManagement), "Azure costs (Cost Management)" },
                { nameof(ImportTaskSettings.CopilotCostManagement), "Copilot credit history (preview)" },
            };

        // A full activity import cycle should complete at least this often (see HEALTH-MONITORING-DESIGN.md).
        private const int CycleSlaHours = 24;

        /// <summary>
        /// The friendly names of the imports switched on for this deployment, in the declaration order of
        /// <see cref="ImportLabelsBySettingProperty"/>.
        /// </summary>
        /// <remarks>
        /// Shared with the SPA home page (api/SystemStatus) so the two screens can never disagree about
        /// what is switched on, or label the same toggle differently.
        /// </remarks>
        public static List<string> DescribeEnabledImports(ImportTaskSettings settings)
        {
            var enabled = new List<string>();
            if (settings == null) return enabled;

            foreach (var import in ImportLabelsBySettingProperty)
            {
                var property = typeof(ImportTaskSettings).GetProperty(import.Key);
                if (property != null
                    && property.PropertyType == typeof(bool)
                    && (bool)property.GetValue(settings))
                {
                    enabled.Add(import.Value);
                }
            }

            return enabled;
        }

        private const string CacheVersion = "v3";
        private const string SummaryKey = "health:summary:" + CacheVersion;
        private const string DataKey = "health:data:" + CacheVersion;
        private const string LivenessKey = "health:liveness:" + CacheVersion;
        private const string ExceptionsKey = "health:exceptions:" + CacheVersion;
        private const string ComponentsKey = "health:components:" + CacheVersion;
        private const string ConfigKey = "health:config:" + CacheVersion;
        private const string CredKey = "health:cred:" + CacheVersion;

        // One gate per cache key so a burst of page opens can't stampede a cold section with N
        // simultaneous builds, but different sections still build concurrently.
        private readonly SemaphoreSlim _summaryGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _dataGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _livenessGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _exceptionsGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _componentsGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _configGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _credGate = new SemaphoreSlim(1, 1);

        private readonly IHealthDataSource _dataSource;
        private readonly IHealthCache _cache;
        private readonly Func<AppConfig, Task<string>> _agentCostConnectionStatus;
        private readonly Func<AppConfig, CancellationToken, Task<CostApiConnectionHealth[]>> _costApiHealth;
        private readonly TimeSpan _sectionDeadline;

        /// <summary>
        /// The longest one shared build of an Application Insights / Service Bus / configuration section may take.
        /// </summary>
        /// <remarks>
        /// App Service ends a request at about 230 seconds, and before this a single App Insights query could take
        /// over 400 (four 100-second attempts plus back-off) while its section's gate made every other caller wait
        /// too. A section that runs out of time is answered as unavailable - its error says so - and that answer is
        /// cached only for <see cref="TimedOutCacheSeconds"/>, so a stalled dependency is neither hammered nor left
        /// looking broken for long. The Overview builds its sections in parallel, so it is bounded by this as well.
        /// </remarks>
        internal static readonly TimeSpan DefaultSectionDeadline = TimeSpan.FromSeconds(40);

        /// <summary>How long a section that ran out of time is served as unavailable before it is tried again.</summary>
        internal const int TimedOutCacheSeconds = 20;

        /// <summary>
        /// The instance the Health API serves every request from. It is deliberately a singleton: the
        /// per-key gates above are instance state, so a new instance per request would lose the
        /// single-flight protection that stops a burst of page opens stampeding a cold section.
        /// </summary>
        public static readonly HealthService Default = new HealthService(new SqlHealthDataSource(), MemoryCacheHealthCache.Instance);

        public HealthService(IHealthDataSource dataSource, IHealthCache cache,
            Func<AppConfig, Task<string>> agentCostConnectionStatus = null,
            Func<AppConfig, CancellationToken, Task<CostApiConnectionHealth[]>> costApiHealth = null)
            : this(dataSource, cache, agentCostConnectionStatus, null, costApiHealth)
        {
        }

        internal HealthService(IHealthDataSource dataSource, IHealthCache cache,
            Func<AppConfig, Task<string>> agentCostConnectionStatus, TimeSpan? sectionDeadline,
            Func<AppConfig, CancellationToken, Task<CostApiConnectionHealth[]>> costApiHealth = null)
        {
            _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _agentCostConnectionStatus = agentCostConnectionStatus ?? ReadAgentCostConnectionStatusAsync;
            _costApiHealth = costApiHealth ?? ((config, token) => Task.WhenAll(
                CostApiHealthReader.ReadGraphAsync(config, token),
                CostApiHealthReader.ReadStudioAsync(config)));
            _sectionDeadline = sectionDeadline ?? DefaultSectionDeadline;
        }

        private static async Task<string> ReadAgentCostConnectionStatusAsync(AppConfig config)
        {
            var store = AgentCostConnectionStore.TryOpen(config);
            return store == null ? "disconnected" : await store.GetStatusAsync();
        }

        // --- Public, independently-cached section loaders (one per api/Health route) ---
        //
        // A caller's cancellation token (its request being abandoned) only stops that caller waiting. The shared
        // build it may be waiting on carries on for everyone else, bounded by the section deadline.

        public Task<HealthSummary> LoadSummaryAsync(AppConfig config, CancellationToken cancellationToken = default(CancellationToken))
            => GetOrBuildAsync(SummaryKey, _summaryGate, _ => BuildSummaryAsync(config), null, cancellationToken);

        public Task<DataOverviewSection> LoadDataAsync()
            => LoadDataAsync(false);

        public Task<DataOverviewSection> LoadDataAsync(bool agent365CatalogEnabled)
            => GetOrBuildAsync(DataKey + (agent365CatalogEnabled ? ":agent365" : ":no-agent365"),
                _dataGate, _ => BuildDataAsync(agent365CatalogEnabled), null, CancellationToken.None);

        public Task<LivenessSection> LoadLivenessAsync(AppConfig config, CancellationToken cancellationToken = default(CancellationToken))
            => GetOrBuildAsync(LivenessKey, _livenessGate, ct => BuildLivenessAsync(config, ct),
                () => FinishLiveness(new LivenessSection { AppInsightsConfigured = true, LivenessError = TimedOutError() }),
                cancellationToken);

        public Task<ExceptionsSection> LoadExceptionsAsync(AppConfig config, CancellationToken cancellationToken = default(CancellationToken))
            => GetOrBuildAsync(ExceptionsKey, _exceptionsGate, ct => BuildExceptionsAsync(config, ct),
                () => FinishExceptions(new ExceptionsSection { AppInsightsConfigured = true, ExceptionsError = TimedOutError() }),
                cancellationToken);

        public Task<ComponentsSection> LoadComponentsAsync(AppConfig config, CancellationToken cancellationToken = default(CancellationToken))
            => GetOrBuildAsync(ComponentsKey, _componentsGate, ct => BuildComponentsAsync(config, ct),
                () => FinishComponents(new ComponentsSection
                {
                    AppInsightsConfigured = !string.IsNullOrEmpty(config?.AppInsightsConnectionString),
                    ComponentHealthError = TimedOutError(),
                }, checksDidNotFinish: true),
                cancellationToken);

        public Task<ConfigSection> LoadConfigAsync(AppConfig config, CancellationToken cancellationToken = default(CancellationToken))
            => GetOrBuildAsync(ConfigKey, _configGate, ct => BuildConfigAsync(config, ct),
                () =>
                {
                    var section = CreateConfigSection(config);
                    section.ConfigError = TimedOutError();
                    return FinishConfig(section, config);
                },
                cancellationToken);

        /// <summary>The error a section that ran out of time carries - a fact for the page's "couldn't load" message.</summary>
        private string TimedOutError()
            => $"Timed out after {Math.Round(_sectionDeadline.TotalSeconds).ToString(CultureInfo.InvariantCulture)} seconds.";

        /// <summary>
        /// Cache-or-build helper: single-flight per key, caches the result (even when it carries per-section errors)
        /// for <see cref="CacheSeconds"/>.
        /// </summary>
        /// <param name="timedOut">
        /// The section to answer with when the build outlives <see cref="_sectionDeadline"/>; null for a section with no
        /// deadline (Data, whose every query has its own short SQL timeout, and the Overview, whose parts each have one).
        /// </param>
        private async Task<T> GetOrBuildAsync<T>(string key, SemaphoreSlim gate, Func<CancellationToken, Task<T>> build,
            Func<T> timedOut, CancellationToken cancellationToken) where T : class
        {
            if (_cache.TryGet<T>(key, out var hit)) return hit;

            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Re-check: another request may have built it while we waited for the gate.
                if (_cache.TryGet<T>(key, out var hit2)) return hit2;

                if (timedOut == null)
                {
                    var unbounded = await build(CancellationToken.None).ConfigureAwait(false);
                    _cache.Set(key, unbounded, TimeSpan.FromSeconds(CacheSeconds));
                    return unbounded;
                }

                var deadline = new CancellationTokenSource();
                deadline.CancelAfter(_sectionDeadline);

                // On the thread pool, not the request's context: a build that outlives the deadline finishes after the
                // request that started it has ended, and must not resume on that request's synchronization context.
                var building = Task.Run(() => build(deadline.Token));

                // Not just cancelled: waited for no longer than the deadline, because not everything a section calls
                // honours cancellation (Key Vault, a stalled connection-status read).
                await Task.WhenAny(building, Task.Delay(Timeout.Infinite, deadline.Token)).ConfigureAwait(false);
                if (deadline.IsCancellationRequested)
                {
                    ForgetAbandonedBuild(building, deadline);
                    var unavailable = timedOut();
                    _cache.Set(key, unavailable, TimeSpan.FromSeconds(TimedOutCacheSeconds));
                    return unavailable;
                }

                deadline.Dispose();
                var built = await building.ConfigureAwait(false);
                _cache.Set(key, built, TimeSpan.FromSeconds(CacheSeconds));
                return built;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Lets a build that ran out of time finish on its own: its failure is observed (never an unobserved task
        /// exception) and its deadline source is disposed only once nothing can still be registered on it.
        /// </summary>
        private static void ForgetAbandonedBuild(Task building, CancellationTokenSource deadline)
        {
            building.ContinueWith(t =>
            {
                var ignored = t.Exception;
                deadline.Dispose();
            }, TaskContinuationOptions.ExecuteSynchronously);
        }

        // --- Overview / overall roll-up ---

        private async Task<HealthSummary> BuildSummaryAsync(AppConfig config)
        {
            var summary = new HealthSummary
            {
                BuildLabel = BuildConstants.BuildLabel,
                AppInsightsConfigured = !string.IsNullOrEmpty(config?.AppInsightsConnectionString)
            };

            // Load the cheap-to-medium sections in parallel (each own context / cached credential) and
            // reuse their caches, so clicking into a tab afterwards is instant. The heavy SQL Data
            // section is NOT loaded here - the roll-up only needs DB reachability and identity metadata.
            var configTask = LoadConfigAsync(config);
            var componentsTask = LoadComponentsAsync(config);
            var livenessTask = LoadLivenessAsync(config);
            var exceptionsTask = LoadExceptionsAsync(config);
            var dbProbeTask = _dataSource.ProbeDatabaseAsync();
            await Task.WhenAll(configTask, componentsTask, livenessTask, exceptionsTask, dbProbeTask);

            var cfg = configTask.Result;
            var components = componentsTask.Result;
            var liveness = livenessTask.Result;
            var exceptions = exceptionsTask.Result;
            var dbProbe = dbProbeTask.Result;
            var dataError = dbProbe?.Error;
            if (dbProbe?.Reachable == true && dbProbe.CopilotInteractionIdentity is long identity
                && dbProbe.CopilotInteractionIdentityMaximum is long maximum && maximum > 0)
            {
                // Truncation keeps the displayed percentage below the warning threshold until actually reached.
                summary.CopilotInteractionIdUsedPercent = Math.Floor(identity * 1000m / maximum) / 10m;
            }

            var input = new HealthRollupInput
            {
                NowUtc = summary.LoadedAtUtc,
                DataError = dataError,
                CopilotInteractionIdCapacityWarning = summary.CopilotInteractionIdUsedPercent >= CopilotInteractionIdWarningPercent,
                CopilotInteractionIdCapacityExhausted = summary.CopilotInteractionIdUsedPercent >= 100m,
                SchemaUpToDate = cfg.SchemaUpToDate,
                SchemaIssueKey = cfg.SchemaIssueKey,
                PendingMigrationCount = cfg.PendingMigrations?.Count ?? 0,
                SqlCapacityExceptions24h = exceptions.SqlCapacityExceptions24h,
                CallsImportEnabled = cfg.CallsImportEnabled,
                WebhookState = cfg.WebhookState,
                TeamsChannelContentNeedsRuntimeSecret = TeamsChannelContentNeedsRuntimeSecret(config),
                CallsNeedRuntimeSecret = SystemStatus.CallsNeedRuntimeSecret(config),
                AppInsightsConfigured = summary.AppInsightsConfigured,
                AnyTelemetryQueryError = !string.IsNullOrEmpty(liveness.LivenessError)
                    || !string.IsNullOrEmpty(exceptions.ExceptionsError)
                    || !string.IsNullOrEmpty(components.ComponentHealthError),
                CycleSlaHours = CycleSlaHours,
                Components = components.ComponentHealth
                    .Select(c => new ComponentStatusInput { Component = c.Component, Status = c.Status, Detail = c.Detail })
                    .ToList(),
                Jobs = liveness.LastCyclePerJob
                    .Select(j => new JobLivenessInput { JobName = j.JobName, LastCycleUtc = j.LastCycleUtc })
                    .ToList()
            };

            summary.OverallStatus = HealthRollup.Evaluate(input, out var reasons).ToString();
            summary.OverallReasons = reasons;

            // At-a-glance grid. Data's row comes from the reachability probe (its real counts load on the
            // Data tab), so the Overview stays cheap.
            summary.Sections = new List<SectionStatus>
            {
                HealthDataSectionRules.DataProbeStatus(dataError),
                new SectionStatus { Key = "liveness", Label = "Import liveness", Status = liveness.Status, Reasons = liveness.Reasons },
                new SectionStatus { Key = "exceptions", Label = "Exceptions", Status = exceptions.Status, Reasons = exceptions.Reasons },
                new SectionStatus { Key = "components", Label = "Component health", Status = components.Status, Reasons = components.Reasons },
                new SectionStatus { Key = "config", Label = "Configuration", Status = cfg.Status, Reasons = cfg.Reasons }
            };

            return summary;
        }

        // --- Data overview (SQL) ---

        private async Task<DataOverviewSection> BuildDataAsync(bool agent365CatalogEnabled)
        {
            // Stamped before any SQL runs: the section's timestamp is "when this load started", which is
            // what the page has always shown, and the scans below can take tens of seconds.
            var loadedAtUtc = DateTime.UtcNow;

            var counts = await _dataSource.GetDatabaseCountsAsync(agent365CatalogEnabled);

            // Recent volume + freshness on the two biggest fact tables, run in parallel on separate
            // contexts. Skipped entirely when the cheap block already failed hard (the database is
            // unreachable), which is what the old inline code did too.
            RecentVolumeResult hits = null, audit = null;
            if (string.IsNullOrEmpty(counts?.DataError))
            {
                var hitsTask = _dataSource.GetRecentVolumeAsync("hits", "hit_timestamp");
                var auditTask = _dataSource.GetRecentVolumeAsync("audit_events", "time_stamp");
                await Task.WhenAll(hitsTask, auditTask);
                hits = hitsTask.Result;
                audit = auditTask.Result;
            }

            return HealthDataSectionRules.BuildDataSection(counts, hits, audit, loadedAtUtc, agent365CatalogEnabled);
        }

        // --- Configuration (config + schema + webhook) ---

        private static bool TeamsChannelContentNeedsRuntimeSecret(AppConfig config) =>
            config?.ImportJobSettings?.GraphTeams == true && string.IsNullOrWhiteSpace(config.ClientSecret);

        private static ConfigSection CreateConfigSection(AppConfig config) =>
            SystemStatus.CallsNeedRuntimeSecret(config)
                ? new ConfigSection
                {
                    CallsImportEnabled = true,
                    WebhookState = nameof(CallWebhookSubscriptionState.MissingRuntimeSecret)
                }
                : new ConfigSection();

        private async Task<ConfigSection> BuildConfigAsync(AppConfig config, CancellationToken cancellationToken)
        {
            var section = CreateConfigSection(config);

            // Schema / migration status: read-only, compares this build's migrations against
            // __MigrationHistory. Does NOT apply anything.
            try
            {
                var state = await _dataSource.GetSchemaAsync(config.ConnectionStrings?.DatabaseConnectionString, cancellationToken);
                section.PendingMigrations = state.PendingMigrations.ToList();
                section.SchemaIssueKey = state.IssueKey;
                section.SchemaUpToDate = state.Current;
            }
            catch (Exception ex)
            {
                section.SchemaError = HealthDataSectionRules.InnermostMessage(ex);
            }

            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                section.SqlServer = SafeSqlServer(config);
                section.ServiceBusEndpoint = string.IsNullOrWhiteSpace(config.ConnectionStrings?.ServiceBusConnectionString) ? "(not configured)" : "(configured)";
                section.CognitiveEndpoint = string.IsNullOrWhiteSpace(config.CognitiveEndpoint) ? "(not configured)" : config.CognitiveEndpoint;
                section.WebAppUrl = config.WebAppURL;

                if (config.ImportJobSettings != null)
                {
                    section.EnabledImports = DescribeEnabledImports(config.ImportJobSettings);
                }

                if (!SystemStatus.CallsNeedRuntimeSecret(config))
                {
                    var webhook = await _dataSource.GetCallWebhookStatusAsync();
                    section.CallsImportEnabled = webhook.CallsImportEnabled;
                    section.WebhookState = webhook.WebhookState;
                    section.WebhookExpiryUtc = webhook.WebhookExpiryUtc;
                    section.WebhookDetail = webhook.WebhookDetail;
                }
            }
            catch (Exception ex)
            {
                section.ConfigError = HealthDataSectionRules.InnermostMessage(ex);
            }

            return FinishConfig(section, config);
        }

        /// <summary>Sets the section's status from what it holds - shared by a completed build and one that ran out of time.</summary>
        private static ConfigSection FinishConfig(ConfigSection section, AppConfig config)
        {
            var input = new HealthRollupInput
            {
                NowUtc = section.LoadedAtUtc,
                SchemaUpToDate = section.SchemaUpToDate,
                SchemaIssueKey = section.SchemaIssueKey,
                PendingMigrationCount = section.PendingMigrations.Count,
                CallsImportEnabled = section.CallsImportEnabled,
                WebhookState = section.WebhookState,
                TeamsChannelContentNeedsRuntimeSecret = TeamsChannelContentNeedsRuntimeSecret(config),
                CallsNeedRuntimeSecret = SystemStatus.CallsNeedRuntimeSecret(config)
            };
            HealthDataSectionRules.SetStatusFromRollup(section, input);
            if (!string.IsNullOrEmpty(section.ConfigError) || !string.IsNullOrEmpty(section.SchemaError))
                HealthDataSectionRules.RaiseAtLeastDegraded(section, "Some configuration couldn't be read.");

            return section;
        }

        private static string SafeSqlServer(AppConfig config)
        {
            try
            {
                return new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(config.ConnectionStrings.DatabaseConnectionString).DataSource;
            }
            catch
            {
                return "(unknown)";
            }
        }

        // --- Component health (runtime credential + Service Bus + App Insights HealthCheck) ---

        private async Task<ComponentsSection> BuildComponentsAsync(AppConfig config, CancellationToken cancellationToken)
        {
            var section = new ComponentsSection
            {
                AppInsightsConfigured = !string.IsNullOrEmpty(config?.AppInsightsConnectionString)
            };

            // Runtime credential expiry is the single most valuable proactive signal (a silently expired
            // secret/cert stops all data flow), so surface it here rather than waiting for a telemetry
            // HealthCheck emitter. Certificate expiry is exact; a client secret's expiry isn't visible.
            await LoadCredentialHealth(config, section);

            TokenCredential credential = null;
            try
            {
                credential = await GetCredentialAsync(config, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                section.ComponentHealthError = "Couldn't build the Entra credential: " + HealthDataSectionRules.InnermostMessage(ex);
            }

            if (credential != null)
            {
                await LoadServiceBusHealth(config, credential, section, cancellationToken);

                if (section.AppInsightsConfigured)
                {
                    AppInsightsQueryClient client = null;
                    try
                    {
                        client = new AppInsightsQueryClient(config.AppInsightsConnectionString, credential, AnalyticsLogger.ConsoleOnlyTracer());
                        await LoadComponentHealthFromTelemetry(client, section, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        if (string.IsNullOrEmpty(section.ComponentHealthError)) section.ComponentHealthError = HealthDataSectionRules.InnermostMessage(ex);
                    }
                    finally
                    {
                        client?.Dispose();
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            await LoadAgentCostConnectionHealthAsync(config, section);
            foreach (var health in await _costApiHealth(config, cancellationToken))
            {
                var component = health.Source == "graph" ? "CopilotCostApi" : "CopilotStudioConsumption";
                if (health.Status == "disabled" || health.Status == "disconnected")
                {
                    section.ComponentHealth.RemoveAll(row => row.Component == component);
                    continue;
                }
                var result = health.ToRuntimeResult(DateTimeOffset.UtcNow);
                UpsertComponent(section, new ComponentHealthRow
                {
                    Component = component,
                    Status = result.Status.ToString(), Detail = result.Detail, ReasonKey = result.ReasonKey,
                    LastSeenUtc = DateTime.UtcNow
                });
            }

            return FinishComponents(section);
        }

        /// <summary>Sets the section's status from what it holds - shared by a completed build and one that ran out of time.</summary>
        /// <param name="checksDidNotFinish">
        /// The section ran out of time, so it has no component rows to judge. It must not read as "All checks passing":
        /// it is rolled up as a failed check, whether or not Application Insights is configured.
        /// </param>
        private static ComponentsSection FinishComponents(ComponentsSection section, bool checksDidNotFinish = false)
        {
            var input = new HealthRollupInput
            {
                NowUtc = section.LoadedAtUtc,
                AppInsightsConfigured = section.AppInsightsConfigured || checksDidNotFinish,
                AnyTelemetryQueryError = !string.IsNullOrEmpty(section.ComponentHealthError),
                Components = section.ComponentHealth
                    .Select(c => new ComponentStatusInput { Component = c.Component, Status = c.Status, Detail = c.Detail })
                    .ToList()
            };
            HealthDataSectionRules.SetStatusFromRollup(section, input);
            return section;
        }

        private async Task LoadAgentCostConnectionHealthAsync(AppConfig config, ComponentsSection section)
        {
            if (config?.ImportJobSettings?.CopilotStudioCredits != true) return;

            var row = new ComponentHealthRow
            {
                Component = "PowerPlatformConnection",
                Status = HealthStatusNames.Degraded,
                LastSeenUtc = DateTime.UtcNow
            };
            try
            {
                var status = await _agentCostConnectionStatus(config);
                switch (status)
                {
                    case "connected":
                        row.Status = HealthStatusNames.Healthy;
                        row.ReasonKey = "agentCostConnection.connected";
                        row.Detail = "A Power Platform billing administrator connection is saved for agent credit consumption.";
                        break;
                    case "disconnected":
                        row.ReasonKey = "agentCostConnection.disconnected";
                        row.Detail = "Agent credit tracking is enabled but no Power Platform billing administrator is connected. Connect in Administration > Agent costs.";
                        break;
                    case "reconnectNeeded":
                        row.ReasonKey = "agentCostConnection.reconnectNeeded";
                        row.Detail = "The Power Platform billing administrator connection needs renewal. Reconnect in Administration > Agent costs.";
                        break;
                    case "adminRoleRequired":
                        row.ReasonKey = "agentCostConnection.adminRoleRequired";
                        row.Detail = "The Power Platform billing administrator is still signed in, but Microsoft refused the account the Copilot Credit usage reports (HTTP 403). It must be a Global Administrator, Power Platform Administrator or Dynamics 365 Administrator: give it one of those roles, or reconnect with an account that has one. Copilot Credits capacity and Azure costs are unaffected.";
                        break;
                    default:
                        throw new InvalidOperationException("Unknown Power Platform connection status.");
                }
            }
            catch (Exception)
            {
                row.ReasonKey = "agentCostConnection.checkFailed";
                row.Detail = "The Power Platform billing administrator connection could not be checked. Check Azure Table storage access and Administration > Agent costs.";
            }
            UpsertComponent(section, row);
        }

        private static async Task LoadCredentialHealth(AppConfig config, ComponentsSection section)
        {
            try
            {
                if (config.UseClientCertificate)
                {
                    X509Certificate2 cert = await AuthHelper.RetrieveKeyVaultCertificate(AuthHelper.CertificateName, config.KeyVaultUrl, AnalyticsLogger.ConsoleOnlyTracer());
                    var daysToExpiry = (int)Math.Floor((cert.NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays);
                    string status;
                    if (daysToExpiry < 0) status = HealthStatusNames.Unhealthy;
                    else if (daysToExpiry < 14) status = HealthStatusNames.Degraded;
                    else status = HealthStatusNames.Healthy;

                    UpsertComponent(section, new ComponentHealthRow
                    {
                        Component = "Credential",
                        Status = status,
                        Detail = daysToExpiry < 0
                            ? "Runtime certificate has EXPIRED - data flow will stop."
                            : $"Runtime certificate '{AuthHelper.CertificateName}' valid; expires {cert.NotAfter.ToUniversalTime():yyyy-MM-dd}.",
                        DaysToExpiry = daysToExpiry,
                        LastSeenUtc = DateTime.UtcNow
                    });
                }
                else
                {
                    // Process liveness is not credential validation. Fresh DefaultHealth telemetry below
                    // can supply token-acquisition evidence, but a secret value cannot reveal its expiry.
                    UpsertComponent(section, new ComponentHealthRow
                    {
                        Component = "Credential",
                        Status = HealthStatusNames.Degraded,
                        Detail = "Client-secret validity and expiry are not checked here. Enable default health checks for token validation; track secret expiry in the app registration.",
                        LastSeenUtc = DateTime.UtcNow
                    });
                }
            }
            catch (Exception ex)
            {
                UpsertComponent(section, new ComponentHealthRow
                {
                    Component = "Credential",
                    Status = HealthStatusNames.Degraded,
                    Detail = "Couldn't check the runtime certificate: " + HealthDataSectionRules.InnermostMessage(ex),
                    LastSeenUtc = DateTime.UtcNow
                });
            }
        }

        private static async Task LoadServiceBusHealth(AppConfig config, TokenCredential credential, ComponentsSection section, CancellationToken cancellationToken)
        {
            // Only relevant when Teams calls import is on (that's what uses the Service Bus queue).
            var sbConn = config?.ConnectionStrings?.ServiceBusConnectionString;
            if (config?.ImportJobSettings == null || !config.ImportJobSettings.Calls || string.IsNullOrWhiteSpace(sbConn))
            {
                return;
            }

            try
            {
                var depth = await CallQueueDepth.ReadAsync(sbConn, credential, cancellationToken);

                string status = depth.DeadLetterMessageCount > 0 ? HealthStatusNames.Degraded : HealthStatusNames.Healthy;
                UpsertComponent(section, new ComponentHealthRow
                {
                    Component = "ServiceBus",
                    Status = status,
                    Detail = $"Teams calls queue '{depth.QueueName}': {depth.ActiveMessageCount} active, {depth.DeadLetterMessageCount} dead-lettered.",
                    LastSeenUtc = DateTime.UtcNow
                });
            }
            catch (Exception ex)
            {
                var detail = HealthDataSectionRules.InnermostMessage(ex);

                // A network-layer rejection (rather than an auth failure) in a private deployment almost always
                // means the namespace has public access disabled but no private endpoint - which needs Premium.
                // See issue #228; without this hint the 401 reads like an RBAC problem.
                if (LooksLikeNetworkRejection(detail))
                {
                    detail += " This looks like a network-level block rather than a permissions problem: in a private (VNet) deployment "
                        + "Service Bus must be on the Premium SKU with a private endpoint, otherwise the namespace is unreachable and "
                        + "Teams calls will not import. Either migrate the namespace to Premium, or re-enable public network access on it.";
                }

                UpsertComponent(section, new ComponentHealthRow
                {
                    Component = "ServiceBus",
                    Status = HealthStatusNames.Degraded,
                    Detail = "Couldn't read the Teams calls queue depth: " + detail,
                    LastSeenUtc = DateTime.UtcNow
                });
            }
        }

        /// <summary>
        /// Service Bus rejects a blocked IP before the token is even validated, so the message mentions IP
        /// filtering / VNet service endpoints rather than authorisation.
        /// </summary>
        private static bool LooksLikeNetworkRejection(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            return message.IndexOf("Ip has been prevented", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("IP Filter", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("Virtual Network", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("prevented to connect to the endpoint", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Adds or replaces a component row by name (runtime checks take precedence over any older telemetry row).</summary>
        private static void UpsertComponent(ComponentsSection section, ComponentHealthRow row)
        {
            section.ComponentHealth.RemoveAll(c => string.Equals(c.Component, row.Component, StringComparison.OrdinalIgnoreCase));
            section.ComponentHealth.Add(row);
            section.ComponentHealth = section.ComponentHealth.OrderBy(c => c.Component).ToList();
        }

        private static async Task LoadComponentHealthFromTelemetry(AppInsightsQueryClient client, ComponentsSection section, CancellationToken cancellationToken)
        {
            var table = await client.RunQueryAsync(QueryComponentHealth, cancellationToken);
            ApplyComponentTelemetry(table, section, DateTime.UtcNow);
        }

        internal static void ApplyComponentTelemetry(AppInsightsQueryTable table, ComponentsSection section, DateTime nowUtc)
        {
            foreach (var row in table.Rows)
            {
                var component = table.GetString(row, "Component");
                var reasonKey = table.GetString(row, "ReasonKey");
                if (string.Equals(component, "MessageTracing", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(reasonKey, "messageTracing.disabled", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var current = section.ComponentHealth.FirstOrDefault(c => string.Equals(c.Component, component, StringComparison.OrdinalIgnoreCase));
                if (current != null)
                {
                    // A newly acquired token (or its failure) is stronger evidence than the local
                    // certificate-date-only check. Never hide a current certificate failure with an
                    // older healthy event, or use stale telemetry as proof of credential validity.
                    var defaultCredentialCheck = component == "Credential" && reasonKey?.StartsWith("defaultHealth.", StringComparison.Ordinal) == true;
                    if (!defaultCredentialCheck || current.Status == HealthStatusNames.Unhealthy) continue;
                }
                var lastSeen = table.GetDateTimeUtc(row, "LastSeen");
                var stale = reasonKey?.StartsWith("defaultHealth.", StringComparison.Ordinal) == true
                    && (!lastSeen.HasValue || lastSeen.Value < nowUtc.AddMinutes(-30));

                UpsertComponent(section, new ComponentHealthRow
                {
                    Component = component,
                    Status = stale ? HealthStatusNames.Degraded : table.GetString(row, "Status"),
                    Detail = stale ? "Default health-check telemetry is older than 30 minutes or has no timestamp; current health is unknown." : table.GetString(row, "Detail"),
                    ReasonKey = stale ? "defaultHealth.stale" : reasonKey,
                    ErrorCode = table.GetString(row, "ErrorCode"),
                    HttpStatus = table.GetInt(row, "HttpStatus"),
                    DaysToExpiry = stale ? null : table.GetInt(row, "DaysToExpiry"),
                    LastSeenUtc = lastSeen
                });
            }
        }

        // --- Import liveness (App Insights) ---

        private async Task<LivenessSection> BuildLivenessAsync(AppConfig config, CancellationToken cancellationToken)
        {
            var section = new LivenessSection
            {
                AppInsightsConfigured = !string.IsNullOrEmpty(config?.AppInsightsConnectionString)
            };

            if (!section.AppInsightsConfigured)
            {
                section.Status = HealthStatusNames.Unknown;
                section.Reasons = new List<string> { "Application Insights is not configured." };
                return section;
            }

            TokenCredential credential = null;
            try
            {
                credential = await GetCredentialAsync(config, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                section.LivenessError = "Couldn't build the Entra credential: " + HealthDataSectionRules.InnermostMessage(ex);
            }

            if (credential != null)
            {
                AppInsightsQueryClient client = null;
                try
                {
                    client = new AppInsightsQueryClient(config.AppInsightsConnectionString, credential, AnalyticsLogger.ConsoleOnlyTracer());
                    await LoadLiveness(client, section, cancellationToken);
                }
                catch (Exception ex)
                {
                    if (string.IsNullOrEmpty(section.LivenessError)) section.LivenessError = HealthDataSectionRules.InnermostMessage(ex);
                }
                finally
                {
                    client?.Dispose();
                }
            }

            return FinishLiveness(section);
        }

        /// <summary>Sets the section's status from what it holds - shared by a completed build and one that ran out of time.</summary>
        private static LivenessSection FinishLiveness(LivenessSection section)
        {
            var input = new HealthRollupInput
            {
                NowUtc = section.LoadedAtUtc,
                CycleSlaHours = CycleSlaHours,
                AppInsightsConfigured = true,
                AnyTelemetryQueryError = !string.IsNullOrEmpty(section.LivenessError),
                Jobs = section.LastCyclePerJob
                    .Select(j => new JobLivenessInput { JobName = j.JobName, LastCycleUtc = j.LastCycleUtc })
                    .ToList()
            };
            HealthDataSectionRules.SetStatusFromRollup(section, input);
            return section;
        }

        private static async Task LoadLiveness(AppInsightsQueryClient client, LivenessSection section, CancellationToken cancellationToken)
        {
            var cycles = await client.RunQueryAsync(QueryLastCyclePerJob, cancellationToken);
            foreach (var row in cycles.Rows)
            {
                var duration = cycles.GetString(row, "Duration");
                var durationSeconds = cycles.GetLong(row, "DurationSeconds");
                section.LastCyclePerJob.Add(new ImportCycleRow
                {
                    JobName = cycles.GetString(row, "JobName"),
                    JobKey = cycles.GetString(row, "JobKey"),
                    LastCycleUtc = cycles.GetDateTimeUtc(row, "LastCycle"),
                    DurationSeconds = durationSeconds.HasValue ? (double?)durationSeconds.Value : ParseElapsedSeconds(duration),
                    Duration = duration
                });
            }

            var sections = await client.RunQueryAsync(QueryLastSectionImports, cancellationToken);
            foreach (var row in sections.Rows)
            {
                section.LastSectionImports.Add(new SectionImportRow
                {
                    SectionName = sections.GetString(row, "SectionName"),
                    LastRunUtc = sections.GetDateTimeUtc(row, "LastRun"),
                    Detail = sections.GetString(row, "Detail"),
                    JobName = sections.GetString(row, "JobName")
                });
            }

            var beats = await client.RunQueryAsync(QueryLastHeartbeats, cancellationToken);
            foreach (var row in beats.Rows)
            {
                section.LastHeartbeats.Add(new HeartbeatRow
                {
                    JobName = beats.GetString(row, "JobName"),
                    LastBeatUtc = beats.GetDateTimeUtc(row, "LastBeat"),
                    LastCycleUtc = beats.GetString(row, "LastCycleUtc"),
                    LastCycleDurationSeconds = beats.GetString(row, "LastCycleDurationSeconds")
                });
            }

            // Web-tracker liveness: are pageViews actually arriving in App Insights? Distinguishes
            // "tracker not deployed on the site" from "AppInsightsImporter not running".
            var pv = await client.RunQueryAsync(QueryPageViewsLast24h, cancellationToken);
            if (pv.RowCount > 0)
            {
                var first = pv.Rows[0];
                section.PageViewsLast24h = pv.GetLong(first, "Count") ?? 0;
                section.NewestPageViewUtc = pv.GetDateTimeUtc(first, "Last");
            }
        }

        // --- Exceptions overview (App Insights) ---

        private async Task<ExceptionsSection> BuildExceptionsAsync(AppConfig config, CancellationToken cancellationToken)
        {
            var section = new ExceptionsSection
            {
                AppInsightsConfigured = !string.IsNullOrEmpty(config?.AppInsightsConnectionString)
            };

            if (!section.AppInsightsConfigured)
            {
                section.Status = HealthStatusNames.Unknown;
                section.Reasons = new List<string> { "Application Insights is not configured." };
                return section;
            }

            TokenCredential credential = null;
            try
            {
                credential = await GetCredentialAsync(config, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                section.ExceptionsError = "Couldn't build the Entra credential: " + HealthDataSectionRules.InnermostMessage(ex);
            }

            if (credential != null)
            {
                AppInsightsQueryClient client = null;
                try
                {
                    client = new AppInsightsQueryClient(config.AppInsightsConnectionString, credential, AnalyticsLogger.ConsoleOnlyTracer());
                    await LoadExceptions(client, section, cancellationToken);
                }
                catch (Exception ex)
                {
                    if (string.IsNullOrEmpty(section.ExceptionsError)) section.ExceptionsError = HealthDataSectionRules.InnermostMessage(ex);
                }
                finally
                {
                    client?.Dispose();
                }
            }

            return FinishExceptions(section);
        }

        /// <summary>Sets the section's status from what it holds - shared by a completed build and one that ran out of time.</summary>
        private static ExceptionsSection FinishExceptions(ExceptionsSection section)
        {
            var input = new HealthRollupInput
            {
                NowUtc = section.LoadedAtUtc,
                AppInsightsConfigured = true,
                AnyTelemetryQueryError = !string.IsNullOrEmpty(section.ExceptionsError),
                SqlCapacityExceptions24h = section.SqlCapacityExceptions24h
            };
            HealthDataSectionRules.SetStatusFromRollup(section, input);
            return section;
        }

        private static async Task LoadExceptions(AppInsightsQueryClient client, ExceptionsSection section, CancellationToken cancellationToken)
        {
            var perHour = await client.RunQueryAsync(QueryExceptionsPerHour, cancellationToken);
            foreach (var row in perHour.Rows)
            {
                var count = perHour.GetLong(row, "Count") ?? 0;
                section.ExceptionsPerHour.Add(new HourCount
                {
                    HourUtc = perHour.GetDateTimeUtc(row, "timestamp"),
                    Count = count
                });
                section.ExceptionsLast24h += count;
            }

            var types = await client.RunQueryAsync(QueryTopExceptionTypes, cancellationToken);
            foreach (var row in types.Rows)
            {
                section.TopExceptionTypes.Add(new ExceptionTypeRow
                {
                    Type = types.GetString(row, "type"),
                    ProblemId = types.GetString(row, "problemId"),
                    Count = types.GetLong(row, "Count") ?? 0
                });
            }

            // SQL capacity / read-only is a distinct catastrophic state - count it out of the noise.
            // Only the COUNT is surfaced; exception message text (which can contain data) is not.
            var cap = await client.RunQueryAsync(QuerySqlCapacityExceptions, cancellationToken);
            if (cap.RowCount > 0)
            {
                section.SqlCapacityExceptions24h = cap.GetLong(cap.Rows[0], "Count") ?? 0;
            }
        }

        // --- Shared credential helper ---

        /// <summary>Builds (and briefly caches) the app's Entra credential, honouring certificate auth so the AI sections don't each re-hit Key Vault.</summary>
        private async Task<TokenCredential> GetCredentialAsync(AppConfig config, CancellationToken cancellationToken)
        {
            if (_cache.TryGet<TokenCredential>(CredKey, out var cached)) return cached;

            await _credGate.WaitAsync(cancellationToken);
            try
            {
                if (_cache.TryGet<TokenCredential>(CredKey, out var cached2)) return cached2;

                var built = await BuildCredential(config);
                _cache.Set(CredKey, built, TimeSpan.FromSeconds(CacheSeconds));
                return built;
            }
            finally
            {
                _credGate.Release();
            }
        }

        internal static async Task<TokenCredential> BuildCredential(AppConfig config)
        {
            if (config.UseClientCertificate)
            {
                var cert = await AuthHelper.RetrieveKeyVaultCertificate(AuthHelper.CertificateName, config.KeyVaultUrl, AnalyticsLogger.ConsoleOnlyTracer());
                return new ClientCertificateCredential(config.TenantGUID.ToString(), config.ClientID, cert);
            }
            return new ClientSecretCredential(config.TenantGUID.ToString(), config.ClientID, config.ClientSecret);
        }

        #region KQL

        private static readonly Regex LegacyDurationRegex = new Regex(
            @"^(?<operation>.+): (?:(?<days>\d+) days, )?(?<hours>\d+) hours, (?<minutes>\d+) mins, and (?<seconds>\d+) seconds\.$",
            RegexOptions.Compiled);

        private static double? ParseElapsedSeconds(string duration)
        {
            if (string.IsNullOrWhiteSpace(duration)) return null;
            var match = LegacyDurationRegex.Match(duration);
            if (!match.Success) return null;

            int Part(string name)
                => int.TryParse(match.Groups[name].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

            return (Part("days") * 24 * 60 * 60)
                + (Part("hours") * 60 * 60)
                + (Part("minutes") * 60)
                + Part("seconds");
        }

        private const string QueryComponentHealth =
            "customEvents " +
            "| where name == \"HealthCheck\" " +
            "| extend Component = tostring(customDimensions.Component) " +
            "| summarize arg_max(timestamp, *) by Component " +
            "| project Component, Status = tostring(customDimensions.Status), Detail = tostring(customDimensions.Detail), ReasonKey = tostring(customDimensions.ReasonKey), ErrorCode = tostring(customDimensions.ErrorCode), HttpStatus = toint(customDimensions.HttpStatus), DaysToExpiry = tostring(customDimensions.DaysToExpiry), LastSeen = timestamp " +
            "| order by Component asc";

        private const string QueryLastCyclePerJob =
            "customEvents " +
            "| where name == \"FinishedImportCycle\" " +
            "| summarize arg_max(timestamp, *) by operation_Name " +
            "| project JobName = operation_Name, JobKey = tostring(customDimensions.OperationName), LastCycle = timestamp, DurationSeconds = tolong(customMeasurements.ElapsedSeconds), Duration = tostring(customDimensions.context) " +
            "| order by JobName asc";

        private const string QueryLastSectionImports =
            "customEvents " +
            "| where name == \"FinishedSectionImport\" " +
            "| extend SectionName = tostring(split(tostring(customDimensions.context), \":\")[0]) " +
            "| summarize arg_max(timestamp, *) by SectionName " +
            "| project SectionName, LastRun = timestamp, Detail = tostring(customDimensions.context), JobName = operation_Name " +
            "| order by SectionName asc";

        private const string QueryLastHeartbeats =
            "customEvents " +
            "| where name == \"ImporterHeartbeat\" " +
            "| extend JobName = tostring(customDimensions.JobName) " +
            "| summarize arg_max(timestamp, *) by JobName " +
            "| project JobName, LastBeat = timestamp, LastCycleUtc = tostring(customDimensions.LastCycleUtc), LastCycleDurationSeconds = tostring(customDimensions.LastCycleDurationSeconds) " +
            "| order by JobName asc";

        private const string QueryPageViewsLast24h =
            "pageViews " +
            "| where timestamp > ago(24h) " +
            "| summarize Count = count(), Last = max(timestamp)";

        private const string QueryExceptionsPerHour =
            "exceptions " +
            "| where timestamp > ago(24h) " +
            "| summarize Count = count() by bin(timestamp, 1h) " +
            "| order by timestamp asc";

        private const string QueryTopExceptionTypes =
            "exceptions " +
            "| where timestamp > ago(24h) " +
            "| summarize Count = count() by type, problemId " +
            "| top 10 by Count desc";

        /// <summary>
        /// Capacity and read-only failures only, matched on the texts SQL Server and Azure SQL actually return:
        /// 40544 "has reached its size quota", 1105 "Could not allocate space", 1101 "insufficient disk space",
        /// 9002 "The transaction log for database ... is full", 3906 "the database is read-only", plus the older
        /// "database is full" wording. Both the outer and innermost messages are searched because EF wraps the
        /// SqlException. The 9002 test is the three words "transaction", "log" and "full" in any order, because
        /// the database name sits in the middle of that sentence.
        /// </summary>
        /// <remarks>
        /// It used to count every SqlException, so a login failure or a timeout told admins to check database
        /// storage (#609). The error numbers themselves are deliberately not matched: SqlException.Message never
        /// contains them, so a bare "1105" could only ever match some unrelated message.
        /// </remarks>
        private const string QuerySqlCapacityExceptions =
            "exceptions " +
            "| where timestamp > ago(24h) " +
            "| where " +
            "outerMessage has \"read-only\" or innermostMessage has \"read-only\" " +
            "or outerMessage contains \"database is full\" or innermostMessage contains \"database is full\" " +
            "or outerMessage contains \"insufficient disk space\" or innermostMessage contains \"insufficient disk space\" " +
            "or outerMessage contains \"has reached its size quota\" or innermostMessage contains \"has reached its size quota\" " +
            "or outerMessage contains \"Could not allocate space\" or innermostMessage contains \"Could not allocate space\" " +
            "or (outerMessage has \"transaction\" and outerMessage has \"log\" and outerMessage has \"full\") " +
            "or (innermostMessage has \"transaction\" and innermostMessage has \"log\" and innermostMessage has \"full\") " +
            "| summarize Count = count()";

        #endregion
    }
}
