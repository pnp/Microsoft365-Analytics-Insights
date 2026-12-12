using Common.Entities;
using Common.Entities.Config;
using Common.Entities.Entities.AgentCosts;
using Common.Entities.Entities.AuditLog;
using Common.Entities.Entities.Copilot;
using Common.Entities.Entities.Email;
using Common.Entities.Entities.Teams;
using Common.Entities.State;
using Common.Entities.UserDiagnostics;
using DataUtils;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using Microsoft.Data.SqlClient;
using System.Linq;
using System.Runtime.Caching;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Web.AnalyticsWeb.Models;
using Web.AnalyticsWeb.Models.Health;
using Web.AnalyticsWeb.Models.UserDiagnostics;
using Web.AnalyticsWeb.Security;

namespace Web.AnalyticsWeb.Controllers
{
    /// <summary>
    /// Serves the system-status data that used to be the server-rendered home page, now consumed
    /// by the SPA's Home page.
    /// </summary>
    /// <remarks>
    /// Shared by both areas: the Insights overview needs the record counts, and the Administration area's
    /// Service configuration page needs the rest. A reader without the Administration permission gets the
    /// counts only, and the admin detail - connection targets, the call-records webhook and its Graph
    /// subscription - is never even loaded for them (#660).
    /// </remarks>
    [Authorize]
    [Route("api/SystemStatus")]
    public class SystemStatusAPIController  : ControllerBase
    {
        private readonly Func<IReadOnlyList<DataCountDefinition>, CancellationToken, Task<List<NamedCountModel>>> _countFigures;
        private readonly SharedComputation<List<NamedCountModel>> _sharedCounts;
        private readonly IImportStampReader _importStamps;

        public SystemStatusAPIController()
            : this(CountFiguresAsync, SharedDataCounts, DeploymentImportStamps.Instance)
        {
        }

        /// <summary>For tests: how the figures are counted, and the cache and in-flight computations they share.</summary>
        internal SystemStatusAPIController(
            Func<IReadOnlyList<DataCountDefinition>, CancellationToken, Task<List<NamedCountModel>>> countFigures,
            SharedComputation<List<NamedCountModel>> sharedCounts)
            : this(countFigures, sharedCounts, NoImportStamps.Instance)
        {
        }

        /// <summary>For tests: as above, and where the imports' completion stamps are read from.</summary>
        internal SystemStatusAPIController(
            Func<IReadOnlyList<DataCountDefinition>, CancellationToken, Task<List<NamedCountModel>>> countFigures,
            SharedComputation<List<NamedCountModel>> sharedCounts,
            IImportStampReader importStamps)
        {
            _countFigures = countFigures ?? throw new ArgumentNullException(nameof(countFigures));
            _sharedCounts = sharedCounts ?? throw new ArgumentNullException(nameof(sharedCounts));
            _importStamps = importStamps ?? throw new ArgumentNullException(nameof(importStamps));
        }

        // GET: api/SystemStatus
        [HttpGet]
        [Route("")]
        public async Task<IActionResult> Get(CancellationToken cancellationToken)
        {
            var administration = PortalAccess.Evaluate(Request, User).Administration;

            var appConfig = new AppConfig();
            var imports = appConfig.ImportJobSettings;
            var dataCounts = await BuildDataCountsAsync(imports, cancellationToken);

            if (!administration)
            {
                return Ok(SystemStatusApiModel.ForInsights(
                    Common.Entities.BuildConstants.BuildLabel,
                    dataCounts,
                    HealthService.DescribeEnabledImports(imports),
                    importSettingsKnown: imports != null));
            }

            using (var db = new AnalyticsEntitiesContext())
            {
                var s = await SystemStatus.LoadFrom(db);

                var model = new SystemStatusApiModel
                {
                    BuildLabel = s.BuildLabel,
                    HasValidConfig = s.HasValidConfig,
                    DataCounts = dataCounts,
                    EnabledImports = HealthService.DescribeEnabledImports(imports),
                    ImportSettingsKnown = imports != null,
                    WebhookEndpointUrl = (s.WebAppBaseURL ?? string.Empty) + "api/CallRecordWebhook",
                    CallsImportEnabled = s.CallsImportEnabled,
                    CallWebhookState = s.CallWebhookState.ToString(),
                    CallWebhookExpiry = s.CallWebhookExpiry,
                    CallWebhookStatusDetail = s.CallWebhookStatusDetail,
                    WebAppConfigSQL = s.WebAppConfigSQL,
                    WebAppConfigStorage = s.WebAppConfigStorage,
                    WebAppConfigCognitive = s.WebAppConfigCognitive,
                    CognitiveServiceEnabled = s.CognitiveServiceEnabled,
                    WebAppConfigServiceBus = s.WebAppConfigServiceBus,
                };

                return Ok(model);
            }
        }

        private const string DataCountsCacheKeyPrefix = "SystemStatus::DataCounts::";

        /// <summary>
        /// SQL timeout for each statement behind the figures. The one catalog read takes milliseconds; this bounds the
        /// exact counts used when it cannot run.
        /// </summary>
        internal const int CountCommandTimeoutSeconds = 15;

        /// <summary>
        /// How long the exact counts (used only when the catalog read fails) may take between them. Inside the shared
        /// deadline, so the figures counted by then are still returned rather than lost to a timeout.
        /// </summary>
        private static readonly TimeSpan ExactCountBudget = TimeSpan.FromSeconds(20);

        /// <summary>
        /// SQL timeout for the activity figures' earliest and newest dates. Each end is one index seek, so this is generous;
        /// it bounds a read that waits behind an import's open transaction, which then costs the figures their dates only.
        /// </summary>
        internal const int DateCommandTimeoutSeconds = 5;

        /// <summary>
        /// How long the figures wait, once counted, for the imports' completion stamps. They are read from the state table
        /// while the database is counted, so this is only ever the slow part of a slow read.
        /// </summary>
        internal static readonly TimeSpan ImportStampWait = TimeSpan.FromSeconds(3);

        /// <summary>
        /// The figures for every concurrent home-page load, counted once and reused for a minute (the counts only need to
        /// be roughly current). An answer with a figure missing, or a count that failed outright, is reused for only 15
        /// seconds, and the whole count gives up after 30, so the landing page cannot hang on it.
        /// </summary>
        private static readonly SharedComputation<List<NamedCountModel>> SharedDataCounts =
            new SharedComputation<List<NamedCountModel>>(
                MemoryCache.Default, DataCountsCacheKeyPrefix,
                successTtl: TimeSpan.FromSeconds(60), failureTtl: TimeSpan.FromSeconds(15), deadline: TimeSpan.FromSeconds(30),
                isDegraded: AnyFigureUncounted);

        private static readonly Lazy<AnalyticsLogger> Logger = new Lazy<AnalyticsLogger>(
            () => new AnalyticsLogger(new AppConfig().AppInsightsConnectionString, "SystemStatus"));

        /// <summary>
        /// One headline figure on the home page: a stable key, its label, a one-line explanation of where
        /// the data comes from, the import switches that make it meaningful, and how to count it.
        /// </summary>
        internal sealed class DataCountDefinition
        {
            public string Key { get; }
            public string Name { get; }
            public string Hint { get; }

            /// <summary>
            /// The figure is shown when <b>any</b> of these imports is switched on. Empty means "always"
            /// (the figure is filled by several imports, so it is meaningful whatever is enabled).
            /// </summary>
            public Func<ImportTaskSettings, bool>[] EnabledBy { get; }

            /// <summary>
            /// The whole table, its row count read from the sys.partitions catalog view rather than scanned; null for a figure that
            /// is a filtered count (<see cref="ExactCountAsync"/>).
            /// </summary>
            public string Table { get; }

            /// <summary>A filtered count of a small table, run as a query; null for a whole-table figure.</summary>
            public Func<AnalyticsEntitiesContext, CancellationToken, Task<int>> ExactCountAsync { get; }

            /// <summary>One of <see cref="DataFigureKinds"/>: what the number counts. Null only for a figure built without one.</summary>
            public string Kind { get; private set; }

            /// <summary>For a <see cref="DataFigureKinds.Window"/> figure, how many days back it counts.</summary>
            public int? WindowDays { get; private set; }

            /// <summary>
            /// For activity, the column of <see cref="Table"/> that dates each record. Its earliest and newest values are read
            /// only where an index leads on it, so each end is one seek (see <see cref="AddRetainedDatesAsync"/>).
            /// </summary>
            public string DateColumn { get; private set; }

            /// <summary>The completion stamp (one of <see cref="ImportScheduleKeys"/>) of the import that keeps this figure current.</summary>
            public string RefreshStampKey { get; private set; }

            private Func<ImportTaskSettings, bool> _refreshStampApplies;

            public DataCountDefinition(
                string key,
                string name,
                string hint,
                string table,
                params Func<ImportTaskSettings, bool>[] enabledBy)
                : this(key, name, hint, enabledBy)
            {
                Table = table ?? throw new ArgumentNullException(nameof(table));
            }

            public DataCountDefinition(
                string key,
                string name,
                string hint,
                Func<AnalyticsEntitiesContext, CancellationToken, Task<int>> exactCountAsync,
                params Func<ImportTaskSettings, bool>[] enabledBy)
                : this(key, name, hint, enabledBy)
            {
                ExactCountAsync = exactCountAsync ?? throw new ArgumentNullException(nameof(exactCountAsync));
            }

            private DataCountDefinition(string key, string name, string hint, Func<ImportTaskSettings, bool>[] enabledBy)
            {
                Key = key;
                Name = name;
                Hint = hint;
                EnabledBy = enabledBy ?? new Func<ImportTaskSettings, bool>[0];
            }

            /// <summary>Whether this figure is worth showing, given the deployment's import settings.</summary>
            public bool AppliesTo(ImportTaskSettings settings)
            {
                // Unknown settings (no saved config yet) show everything rather than an empty home page.
                if (settings == null || EnabledBy.Length == 0) return true;
                return EnabledBy.Any(predicate => predicate(settings));
            }

            /// <summary>
            /// Whether <see cref="RefreshStampKey"/> is this figure's last refresh: the import that writes it is switched on.
            /// Unknown settings say no. The stamp of an import since switched off can be a year old and still look current.
            /// </summary>
            public bool RefreshedUnder(ImportTaskSettings settings)
                => RefreshStampKey != null && settings != null && _refreshStampApplies(settings);

            /// <summary>Things that exist now; see <see cref="DataFigureKinds.Inventory"/>.</summary>
            public DataCountDefinition Inventory()
            {
                Kind = DataFigureKinds.Inventory;
                return this;
            }

            /// <summary>
            /// Every activity record still held; see <see cref="DataFigureKinds.RetainedActivity"/>. Dated by
            /// <paramref name="dateColumn"/>, when the table has one.
            /// </summary>
            public DataCountDefinition RetainedActivity(string dateColumn = null)
            {
                Kind = DataFigureKinds.RetainedActivity;
                DateColumn = dateColumn;
                return this;
            }

            /// <summary>Activity in the last <paramref name="days"/> days only; see <see cref="DataFigureKinds.Window"/>.</summary>
            public DataCountDefinition Window(int days)
            {
                if (days < 1) throw new ArgumentOutOfRangeException(nameof(days), days, "A window is at least one day.");

                // A table's row count is all of it, whatever the label says; a window has to be counted by a query over it.
                if (Table != null) throw new InvalidOperationException($"'{Key}' counts its whole table, so it cannot be a {days}-day window.");

                Kind = DataFigureKinds.Window;
                WindowDays = days;
                return this;
            }

            /// <summary>The import that keeps this figure current, by the completion stamp it writes, and when that import runs.</summary>
            public DataCountDefinition RefreshedBy(string stampKey, Func<ImportTaskSettings, bool> importRuns)
            {
                RefreshStampKey = stampKey ?? throw new ArgumentNullException(nameof(stampKey));
                _refreshStampApplies = importRuns ?? throw new ArgumentNullException(nameof(importRuns));
                return this;
            }
        }

        /// <summary>
        /// The table behind one of the context's sets, from the entity's <c>[Table]</c> mapping - so a figure is tied
        /// to the set it counts, and a renamed table cannot leave it reading another table's row count.
        /// </summary>
        internal static string TableOf(string dbSetProperty)
        {
            var entity = EntityOf(dbSetProperty);

            // Read by name: the attribute's assembly (System.ComponentModel.DataAnnotations) is not referenced here.
            var mapping = entity.GetCustomAttributes(true).FirstOrDefault(a => a.GetType().Name == "TableAttribute");
            return mapping?.GetType().GetProperty("Name")?.GetValue(mapping) as string
                ?? throw new InvalidOperationException($"{entity.Name} has no [Table] mapping, so its row count cannot be read.");
        }

        /// <summary>
        /// The column behind one of an entity's properties, from its <c>[Column]</c> mapping, or the property's own name
        /// when it has none (as EF maps it) - so a figure's date is tied to the property it reads.
        /// </summary>
        internal static string ColumnOf(string dbSetProperty, string entityProperty)
        {
            var entity = EntityOf(dbSetProperty);
            var property = entity.GetProperty(entityProperty)
                ?? throw new InvalidOperationException($"{entity.Name} has no property {entityProperty}.");

            var mapping = property.GetCustomAttributes(true).FirstOrDefault(a => a.GetType().Name == "ColumnAttribute");
            return mapping?.GetType().GetProperty("Name")?.GetValue(mapping) as string ?? property.Name;
        }

        private static Type EntityOf(string dbSetProperty)
            => typeof(AnalyticsEntitiesContext).GetProperty(dbSetProperty).PropertyType.GetGenericArguments()[0];

        /// <summary>
        /// The home page's figures, in display order. Each is tied to the import(s) that populate it so a
        /// deployment is never shown a permanent zero for a workload it deliberately never turned on -
        /// which is indistinguishable from "the import is broken" and is exactly the wrong first impression.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every whole-table figure comes from one read of the <c>sys.partitions</c> catalog view - the same source as
        /// the Health page's Data section - not a <c>COUNT(*)</c> per table. Those scans ran one after another on
        /// the landing page, on the largest tables in the database (<c>audit_events</c>, <c>hits</c>) with no
        /// timeout, by every request that found the cache cold.
        /// </para>
        /// <para>
        /// Each figure also says what it counts (<see cref="DataFigureKinds"/>), because "1,234,567 audit events" reads as
        /// a measure of something, and a reader cannot tell a register of what exists from a pile of everything ever kept.
        /// Activity tables are dated where an index makes it cheap, and inventories that one import keeps current say when
        /// it last completed. Neither is guessed at where it is not: no date for a table without one, and no "refreshed"
        /// for a figure that no single import keeps current (sites, for one, are added by whichever import sees them).
        /// </para>
        /// </remarks>
        private static readonly DataCountDefinition[] DataCountCatalogue =
        {
            new DataCountDefinition("users", "Users", "People discovered by any import",
                TableOf(nameof(AnalyticsEntitiesContext.users)))
                .Inventory()
                .RefreshedBy(ImportScheduleKeys.GraphUsersMetadata, s => s.GraphUsersMetadata),

            new DataCountDefinition("auditEvents", "Audit events", "Activity from the unified audit log",
                TableOf(nameof(AnalyticsEntitiesContext.AuditEventsCommon)),
                s => s.ActivityLog)
                .RetainedActivity(ColumnOf(nameof(AnalyticsEntitiesContext.AuditEventsCommon), nameof(CommonAuditEvent.TimeStamp))),

            new DataCountDefinition("copilotInteractions", "Copilot interactions", "Copilot chats from the audit feed",
                TableOf(nameof(AnalyticsEntitiesContext.CopilotChats)),
                s => s.Copilot)
                .RetainedActivity(ColumnOf(nameof(AnalyticsEntitiesContext.CopilotChats), nameof(CopilotChat.TimeStampUtc))),

            // Not RefreshedBy its import's stamp: that stamp also advances on a cycle in which every user failed (#956),
            // so as "last refreshed" it could date a refresh that read nothing.
            new DataCountDefinition("copilotAiInteractions", "Copilot AI interactions", "From Graph AI interaction history",
                TableOf(nameof(AnalyticsEntitiesContext.CopilotInteractions)),
                s => s.CopilotInteractionHistory)
                .RetainedActivity(ColumnOf(nameof(AnalyticsEntitiesContext.CopilotInteractions), nameof(CopilotInteraction.CreatedUtc))),

            new DataCountDefinition("webHits", "Web page hits", "Page views from the SharePoint tracker",
                TableOf(nameof(AnalyticsEntitiesContext.hits)),
                s => s.WebTraffic)
                .RetainedActivity(ColumnOf(nameof(AnalyticsEntitiesContext.hits), nameof(Hit.hit_timestamp))),

            new DataCountDefinition("trackedUrls", "Tracked URLs", "Distinct pages seen by the tracker",
                TableOf(nameof(AnalyticsEntitiesContext.urls)),
                s => s.WebTraffic)
                .Inventory(),

            new DataCountDefinition("sharePointSites", "SharePoint sites", "Sites seen in activity or web traffic",
                TableOf(nameof(AnalyticsEntitiesContext.sites)),
                s => s.ActivityLog, s => s.WebTraffic)
                .Inventory(),

            new DataCountDefinition("sentEmails", "Sent emails", "Mail sent, imported from Graph",
                TableOf(nameof(AnalyticsEntitiesContext.SentEmails)),
                s => s.SentEmails)
                .RetainedActivity(ColumnOf(nameof(AnalyticsEntitiesContext.SentEmails), nameof(SentEmail.SentDate))),

            new DataCountDefinition("teams", "Teams discovered", "Teams found in the tenant",
                TableOf(nameof(AnalyticsEntitiesContext.Teams)),
                s => s.GraphTeams)
                .Inventory()
                .RefreshedBy(ImportScheduleKeys.GraphTeams, s => s.GraphTeams),

            // Filtered, so it cannot come from the catalog - but teams is a small table (thousands of rows).
            new DataCountDefinition("teamsTracked", "Teams with deep tracking", "Teams that granted channel-level analytics",
                (db, ct) => db.Teams.Where(t => t.HasRefreshToken).CountAsync(ct),
                s => s.GraphTeams)
                .Inventory()
                .RefreshedBy(ImportScheduleKeys.GraphTeams, s => s.GraphTeams),

            new DataCountDefinition("teamsCalls", "Teams calls", "Call records from Graph",
                TableOf(nameof(AnalyticsEntitiesContext.CallRecords)),
                s => s.Calls)
                .RetainedActivity(ColumnOf(nameof(AnalyticsEntitiesContext.CallRecords), nameof(CallRecord.StartDateTime))),

            new DataCountDefinition("powerApps", "Power Apps", "Apps seen in Power Platform activity",
                TableOf(nameof(AnalyticsEntitiesContext.power_apps)),
                s => s.ImportPowerPlatform)
                .Inventory(),

            // A match is activity, but the table holds no date of its own, so the figure is not dated.
            new DataCountDefinition("dlpMatches", "DLP rule matches", "Purview DLP rules triggered",
                TableOf(nameof(AnalyticsEntitiesContext.dlp_rule_matches)),
                s => s.ImportDlp)
                .RetainedActivity(),

            new DataCountDefinition("licenceTypes", "Licence SKUs", "Licence types assigned in the tenant",
                TableOf(nameof(AnalyticsEntitiesContext.LicenseTypes)),
                s => s.GraphUsersMetadata)
                .Inventory()
                .RefreshedBy(ImportScheduleKeys.GraphUsersMetadata, s => s.GraphUsersMetadata),

            new DataCountDefinition("copilotStudioCreditDays", "Copilot Studio credit lines", "Copilot Studio agent credits, billed and non-billed: one line per agent, environment, billing feature and day",
                TableOf(nameof(AnalyticsEntitiesContext.CopilotStudioCreditDaily)),
                s => s.CopilotStudioCredits)
                .RetainedActivity(ColumnOf(nameof(AnalyticsEntitiesContext.CopilotStudioCreditDaily), nameof(CopilotStudioCreditDaily.UsageDate))),

            new DataCountDefinition("azureCostDays", "Azure cost lines", "Daily Azure spend lines from Cost Management, kept per billing scope and split by the configured grouping (resource and meter by default)",
                TableOf(nameof(AnalyticsEntitiesContext.AzureCostDaily)),
                s => s.AzureCostManagement)
                .RetainedActivity(ColumnOf(nameof(AnalyticsEntitiesContext.AzureCostDaily), nameof(AzureCostDaily.UsageDate))),
        };

        /// <summary>
        /// The keys of the figures that apply to a given set of import settings, in display order. Exposed
        /// so a test can prove the gating without a database.
        /// </summary>
        internal static List<string> ApplicableCountKeys(ImportTaskSettings settings)
            => DataCountCatalogue.Where(d => d.AppliesTo(settings)).Select(d => d.Key).ToList();

        /// <summary>Every figure the home page can show, for tests.</summary>
        internal static IReadOnlyList<DataCountDefinition> AllCountDefinitions => DataCountCatalogue;

        /// <summary>
        /// Record counts for the figures that apply to this deployment, shared by every concurrent request and cached
        /// briefly. Counts for imports that are switched off are not merely hidden - they are never queried, so turning a
        /// workload off also removes its count from the home page.
        /// </summary>
        private Task<List<NamedCountModel>> BuildDataCountsAsync(ImportTaskSettings imports, CancellationToken cancellationToken)
        {
            var applicable = DataCountCatalogue.Where(d => d.AppliesTo(imports)).ToList();
            var stampKeyByFigure = RefreshStampsFor(applicable, imports);

            // The shape of the result now depends on configuration, so the cache key has to as well -
            // otherwise toggling an import would keep serving the previous shape for up to a minute.
            var key = DataCountsCacheKey(applicable, stampKeyByFigure);
            return _sharedCounts.GetAsync(key, ct => CountAndStampAsync(applicable, stampKeyByFigure, ct), cancellationToken);
        }

        /// <summary>
        /// The completion stamp that dates each figure's last refresh, by figure key: only for figures whose import is
        /// switched on. None when the settings are unknown, because then no one can say which imports run.
        /// </summary>
        internal static Dictionary<string, string> RefreshStampsFor(IEnumerable<DataCountDefinition> applicable, ImportTaskSettings settings)
            => applicable
                .Where(d => d.RefreshedUnder(settings))
                .ToDictionary(d => d.Key, d => d.RefreshStampKey, StringComparer.Ordinal);

        /// <summary>The figures shown, and which of them say when they were refreshed: both change with the settings.</summary>
        internal static string DataCountsCacheKey(IReadOnlyList<DataCountDefinition> applicable, IReadOnlyDictionary<string, string> stampKeyByFigure)
        {
            var key = string.Join(",", applicable.Select(d => d.Key));
            return stampKeyByFigure.Count == 0
                ? key
                : key + "|refreshed:" + string.Join(",", applicable.Where(d => stampKeyByFigure.ContainsKey(d.Key)).Select(d => d.Key));
        }

        /// <summary>
        /// Counts the figures and dates their last refresh. The stamps are read from the state table while the database is
        /// counted, and waited for only briefly after: a figure without its refresh date beats a slow home page.
        /// </summary>
        private async Task<List<NamedCountModel>> CountAndStampAsync(
            IReadOnlyList<DataCountDefinition> applicable,
            IReadOnlyDictionary<string, string> stampKeyByFigure,
            CancellationToken cancellationToken)
        {
            var stamps = stampKeyByFigure.Count == 0
                ? null
                : Task.Run(() => ReadImportStampsAsync(stampKeyByFigure.Values.Distinct(StringComparer.Ordinal).ToList()));

            var figures = await _countFigures(applicable, cancellationToken);
            if (stamps != null)
            {
                ApplyRefreshStamps(figures, stampKeyByFigure, await WithinAsync(stamps, ImportStampWait, cancellationToken));
            }
            return figures;
        }

        private async Task<IReadOnlyDictionary<string, ImportStamp>> ReadImportStampsAsync(IReadOnlyList<string> stampKeys)
        {
            try
            {
                return await _importStamps.ReadAsync(stampKeys) ?? NoStamps;
            }
            catch (Exception ex)
            {
                // The reader is not meant to throw; if it does, the figures go without their refresh dates.
                Log($"Home page figures are shown without their last refresh: the imports' completion stamps couldn't be read ({ex.GetType().Name}): {ex.Message}");
                return NoStamps;
            }
        }

        private static readonly IReadOnlyDictionary<string, ImportStamp> NoStamps = new Dictionary<string, ImportStamp>(StringComparer.Ordinal);

        /// <summary>The stamps, if they are read within <paramref name="wait"/>; otherwise none. Never throws.</summary>
        internal static async Task<IReadOnlyDictionary<string, ImportStamp>> WithinAsync(
            Task<IReadOnlyDictionary<string, ImportStamp>> read,
            TimeSpan wait,
            CancellationToken cancellationToken)
        {
            using (var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var first = await Task.WhenAny(read, Task.Delay(wait, timer.Token)).ConfigureAwait(false);
                timer.Cancel();
                if (first == read && read.Status == TaskStatus.RanToCompletion) return read.Result ?? NoStamps;
            }

            Log(read.IsFaulted
                ? $"Home page figures are shown without their last refresh: reading the imports' completion stamps failed ({read.Exception?.GetBaseException().GetType().Name})."
                : $"Home page figures are shown without their last refresh: the imports' completion stamps weren't read within {wait.TotalSeconds:0} seconds.");
            return NoStamps;
        }

        /// <summary>
        /// Sets each figure's <see cref="NamedCountModel.LastRefreshUtc"/> from its import's completion stamp - only a stamp
        /// that was read and recorded; a missing or unreadable one leaves the figure without a refresh date.
        /// </summary>
        internal static void ApplyRefreshStamps(
            IEnumerable<NamedCountModel> figures,
            IReadOnlyDictionary<string, string> stampKeyByFigure,
            IReadOnlyDictionary<string, ImportStamp> stamps)
        {
            foreach (var figure in figures)
            {
                if (stampKeyByFigure.TryGetValue(figure.Key, out var stampKey)
                    && stamps.TryGetValue(stampKey, out var stamp)
                    && stamp != null
                    && stamp.State == StampStates.Recorded
                    && stamp.LastSuccessUtc.HasValue)
                {
                    figure.LastRefreshUtc = DateTime.SpecifyKind(stamp.LastSuccessUtc.Value, DateTimeKind.Utc);
                }
            }
        }

        /// <summary>
        /// Counts the figures: the whole-table ones in one read of the <c>sys.partitions</c> catalog view, the filtered
        /// ones as bounded queries.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The catalog view needs nothing beyond the permission to read the tables (see
        /// <see cref="SqlHealthDataSource.LoadApproxRowCounts"/>), so it works for the web app's managed identity on an
        /// Entra-only server. Should it still fail, each table is counted exactly instead - each with a short timeout,
        /// and only within <see cref="ExactCountBudget"/>.
        /// </para>
        /// <para>
        /// A figure that cannot be counted keeps its place with a null count. Leaving it out would read as "this import
        /// is switched off", and the page keys more than the tile off a figure being there (the freshness badges for
        /// audit events and web hits); a zero would read as "this import is broken". If not one figure could be counted
        /// the database is unreachable, and that is an error, as it has always been.
        /// </para>
        /// </remarks>
        internal static async Task<List<NamedCountModel>> CountFiguresAsync(IReadOnlyList<DataCountDefinition> applicable, CancellationToken cancellationToken)
        {
            var counts = new List<NamedCountModel>(applicable.Count);
            Exception firstFailure = null;

            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var db = new AnalyticsEntitiesContext())
            {
                budget.CancelAfter(ExactCountBudget);
                db.Database.CommandTimeout = CountCommandTimeoutSeconds;

                Dictionary<string, long> statistics = null;
                if (applicable.Any(d => d.Table != null))
                {
                    try
                    {
                        statistics = await SqlHealthDataSource.LoadApproxRowCounts(db, cancellationToken);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        Log($"Home page figures - couldn't read the tables' row counts from sys.partitions ({ex.GetType().Name}), so tables are counted one by one: {ex.Message}");
                    }
                }

                foreach (var definition in applicable)
                {
                    if (definition.Table != null && statistics != null)
                    {
                        // A table missing from the catalog does not exist yet in this database: nothing imported.
                        counts.Add(Figure(definition, statistics.TryGetValue(definition.Table, out var rows) ? rows : 0));
                        continue;
                    }

                    if (budget.IsCancellationRequested)
                    {
                        Log($"Home page figure '{definition.Key}' is shown without a count: the time for counting ran out.");
                        counts.Add(Figure(definition, null));
                        continue;
                    }

                    try
                    {
                        var count = definition.Table != null
                            ? await ExactRowCountAsync(db, definition.Table, budget.Token)
                            : await definition.ExactCountAsync(db, budget.Token);
                        counts.Add(Figure(definition, count));
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        firstFailure = firstFailure ?? ex;
                        Log($"Home page figure '{definition.Key}' couldn't be counted, so it is shown without a count ({ex.GetType().Name}): {ex.Message}");
                        counts.Add(Figure(definition, null));
                    }
                }

                await AddRetainedDatesAsync(db, applicable, counts, budget.Token, cancellationToken);
            }

            if (applicable.Count > 0 && counts.All(c => c.Count == null))
            {
                // Not even one figure: the database is unreachable or hopelessly slow, which is an error - as it was before
                // a figure could go uncounted on its own - not a home page with nothing imported.
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("None of the home page figures could be counted.", firstFailure);
            }

            return counts;
        }

        /// <summary>Whether any figure went uncounted, so the answer is reused only briefly.</summary>
        internal static bool AnyFigureUncounted(List<NamedCountModel> counts) => counts != null && counts.Any(c => c.Count == null);

        private static NamedCountModel Figure(DataCountDefinition definition, long? count)
            => new NamedCountModel(definition.Key, definition.Name, count, definition.Hint)
            {
                Kind = definition.Kind,
                WindowDays = definition.WindowDays,
            };

        private static async Task<long> ExactRowCountAsync(AnalyticsEntitiesContext db, string table, CancellationToken cancellationToken)
        {
            // The name is from an entity's [Table] mapping, never from a request.
            var rows = await db.Database.SqlQuery<long>("SELECT COUNT_BIG(*) FROM [dbo].[" + table + "]").ToListAsync(cancellationToken);
            return rows.FirstOrDefault();
        }

        /// <summary>
        /// The days of the earliest and newest record behind each dated activity figure that has any (<see cref="ToUtcDay"/>):
        /// how far back it reaches and how recent it is. Best-effort - a figure whose dates cannot be read in time is shown
        /// without them.
        /// </summary>
        /// <remarks>
        /// <para>
        /// These are the largest tables in the database (<c>audit_events</c>, <c>hits</c>), read on the landing page, so a
        /// date is read only where an index leads on its column, which makes each end of it one seek of a few pages at any
        /// size. The indexes are checked first, from the catalog (<see cref="BuildIndexGuardSql"/>), rather than assumed:
        /// one dropped by hand would otherwise turn the read into a scan of the whole table. Each end is its own scalar
        /// subquery (<see cref="BuildRetainedDatesSql"/>), so each is one seek to its end of the index by construction,
        /// not by the optimiser's choice of plan for a combined <c>MIN</c> and <c>MAX</c>.
        /// </para>
        /// <para>
        /// MEASURED on LocalDB 2019 against 10,000,000 synthetic <c>copilot_interactions</c> rows (2.4 GB), medians of
        /// seven to nine runs: both dates of the table in 6 logical reads and under 1 ms. The same <c>MIN</c> without an
        /// index on its date, which is what the guard prevents, read all 244,761 pages: about 0.8 s with the table in
        /// memory and 9.7 s from disk. The guard itself reads 482 pages of catalog views in about 1 ms.
        /// </para>
        /// <para>
        /// Run after the counts and inside their budget, with a short timeout of their own: a read that waits behind an
        /// import's open transaction then costs the figures their dates, not the page its counts.
        /// </para>
        /// </remarks>
        internal static async Task AddRetainedDatesAsync(
            AnalyticsEntitiesContext db,
            IReadOnlyList<DataCountDefinition> applicable,
            IReadOnlyList<NamedCountModel> counts,
            CancellationToken budget,
            CancellationToken cancellationToken)
        {
            var figureByKey = counts.ToDictionary(c => c.Key, StringComparer.Ordinal);
            var dated = applicable
                .Where(d => d.Table != null && d.DateColumn != null
                    && figureByKey.TryGetValue(d.Key, out var figure) && figure.Count > 0)
                .ToList();
            if (dated.Count == 0) return;

            if (budget.IsCancellationRequested)
            {
                Log("Home page figures are shown without their dates: the time for counting ran out.");
                return;
            }

            var previousTimeout = db.Database.CommandTimeout;
            db.Database.CommandTimeout = DateCommandTimeoutSeconds;
            try
            {
                var wanted = dated.Select(d => new TableColumn(d.Table, d.DateColumn)).Distinct().ToList();
                var indexed = await db.Database
                    .SqlQuery<TableColumn>(BuildIndexGuardSql(wanted.Count), IndexGuardParameters(wanted))
                    .ToListAsync(budget);

                var seekable = wanted.Where(w => indexed.Contains(w)).ToList();
                foreach (var unindexed in wanted.Except(seekable))
                {
                    Log($"Home page figure for [{unindexed.TableName}] is shown without its dates: no index leads on [{unindexed.ColumnName}], so reading them would scan the table.");
                }
                if (seekable.Count == 0) return;

                var rows = await db.Database
                    .SqlQuery<RetainedDatesRow>(BuildRetainedDatesSql(seekable))
                    .ToListAsync(budget);

                foreach (var definition in dated)
                {
                    var row = rows.FirstOrDefault(r => string.Equals(r.TableName, definition.Table, StringComparison.OrdinalIgnoreCase));
                    if (row == null) continue;

                    var figure = figureByKey[definition.Key];
                    figure.EarliestUtc = ToUtcDay(row.Earliest);
                    figure.NewestUtc = ToUtcDay(row.Newest);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log($"Home page figures are shown without their dates ({ex.GetType().Name}): {ex.Message}");
            }
            finally
            {
                db.Database.CommandTimeout = previousTimeout;
            }
        }

        /// <summary>
        /// Which of the wanted (table, column) pairs a usable rowstore index leads on: not disabled, filtered or hypothetical,
        /// and not partitioned, where a minimum can need a seek per partition. Parameters <c>@t0</c>/<c>@c0</c> onwards.
        /// </summary>
        internal static string BuildIndexGuardSql(int pairs)
        {
            if (pairs < 1) throw new ArgumentOutOfRangeException(nameof(pairs), pairs, "At least one table and column to check.");

            var values = string.Join(", ", Enumerable.Range(0, pairs).Select(i => $"(@t{i}, @c{i})"));
            return
                "SELECT DISTINCT t.name AS TableName, c.name AS ColumnName " +
                "FROM sys.tables t " +
                "JOIN sys.indexes i ON i.object_id = t.object_id " +
                "JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id " +
                    "AND ic.key_ordinal = 1 AND ic.is_included_column = 0 " +
                "JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id " +
                "JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id AND ds.[type] = 'FG' " +
                "JOIN (VALUES " + values + ") AS wanted(TableName, ColumnName) " +
                    "ON wanted.TableName = t.name AND wanted.ColumnName = c.name " +
                "WHERE t.schema_id = SCHEMA_ID(N'dbo') AND i.[type] IN (1, 2) " +
                    "AND i.is_disabled = 0 AND i.has_filter = 0 AND i.is_hypothetical = 0";
        }

        internal static object[] IndexGuardParameters(IReadOnlyList<TableColumn> wanted)
            => wanted
                .SelectMany((w, i) => new object[]
                {
                    new SqlParameter("@t" + i, System.Data.SqlDbType.NVarChar, 128) { Value = w.TableName },
                    new SqlParameter("@c" + i, System.Data.SqlDbType.NVarChar, 128) { Value = w.ColumnName },
                })
                .ToArray();

        /// <summary>
        /// One row per table: its earliest and newest value of the date column. Each is a separate scalar subquery so each
        /// is answered by one seek to its end of the index.
        /// </summary>
        internal static string BuildRetainedDatesSql(IReadOnlyCollection<TableColumn> seekable)
        {
            if (seekable == null || seekable.Count == 0) throw new ArgumentException("At least one table and column to date.", nameof(seekable));

            return string.Join(" UNION ALL ", seekable.Select(s =>
            {
                // Names from the entities' [Table] and [Column] mappings, never from a request; checked all the same.
                var table = SqlIdentifier(s.TableName);
                var column = SqlIdentifier(s.ColumnName);
                return $"SELECT N'{table}' AS TableName, " +
                       $"CAST((SELECT MIN([{column}]) FROM [dbo].[{table}]) AS datetime2) AS Earliest, " +
                       $"CAST((SELECT MAX([{column}]) FROM [dbo].[{table}]) AS datetime2) AS Newest";
            }));
        }

        private static readonly Regex PlainIdentifier = new Regex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

        private static string SqlIdentifier(string name)
            => name != null && PlainIdentifier.IsMatch(name)
                ? name
                : throw new InvalidOperationException($"'{name}' is not a plain SQL identifier, so it is not put into a query.");

        /// <summary>
        /// A record's date as its UTC day, for every reader. The page shows only the day. The time of the earliest or newest
        /// record is a fact about one act by one person, and with a handful of people imported it would say whose act it was.
        /// </summary>
        internal static DateTime? ToUtcDay(DateTime? value)
            => value.HasValue ? DateTime.SpecifyKind(value.Value.Date, DateTimeKind.Utc) : (DateTime?)null;

        /// <summary>A table and one of its columns; also the shape of a row of <see cref="BuildIndexGuardSql"/>.</summary>
        internal sealed class TableColumn : IEquatable<TableColumn>
        {
            public TableColumn() { }

            public TableColumn(string tableName, string columnName)
            {
                TableName = tableName;
                ColumnName = columnName;
            }

            public string TableName { get; set; }

            public string ColumnName { get; set; }

            // SQL Server's default collations compare names without regard to case.
            public bool Equals(TableColumn other)
                => other != null
                    && string.Equals(TableName, other.TableName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(ColumnName, other.ColumnName, StringComparison.OrdinalIgnoreCase);

            public override bool Equals(object obj) => Equals(obj as TableColumn);

            public override int GetHashCode()
                => StringComparer.OrdinalIgnoreCase.GetHashCode(TableName ?? string.Empty) * 31
                    + StringComparer.OrdinalIgnoreCase.GetHashCode(ColumnName ?? string.Empty);
        }

        private sealed class RetainedDatesRow
        {
            public string TableName { get; set; }

            public DateTime? Earliest { get; set; }

            public DateTime? Newest { get; set; }
        }

        /// <summary>The deployment's own completion stamps, opened per read so a configuration change is picked up.</summary>
        private sealed class DeploymentImportStamps : IImportStampReader
        {
            public static readonly DeploymentImportStamps Instance = new DeploymentImportStamps();

            public Task<IReadOnlyDictionary<string, ImportStamp>> ReadAsync(IEnumerable<string> keys)
                => TableImportStampReader.ForThisDeployment().ReadAsync(keys);
        }

        /// <summary>For tests that count figures only: no stamp is ever recorded.</summary>
        private sealed class NoImportStamps : IImportStampReader
        {
            public static readonly NoImportStamps Instance = new NoImportStamps();

            public Task<IReadOnlyDictionary<string, ImportStamp>> ReadAsync(IEnumerable<string> keys)
                => Task.FromResult(NoStamps);
        }

        private static void Log(string message)
        {
            try
            {
                Logger.Value.LogWarning(message);
            }
            catch (Exception)
            {
                // The figures are best-effort; logging them must not turn a missing figure into a failed page.
            }
        }
    }
}