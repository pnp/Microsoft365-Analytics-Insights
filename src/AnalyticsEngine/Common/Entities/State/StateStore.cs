using Azure.Data.Tables;
using Common.Entities.Config;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Common.Entities.State
{
    /// <summary>
    /// Where the solution keeps its runtime state - the <see cref="TableName"/> table in the solution's own storage
    /// account (the <c>Storage</c> connection string) - and how to open it. This replaced Azure Cache for Redis.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The table is created on first use. Access follows the same rule as every service that takes either a key or Entra
    /// ID: the Storage connection string's own credentials (the account key the installer writes, or a SAS) are used as
    /// they are; if the account denies them - shared-key access disabled, a rotated key - the runtime service principal is
    /// used instead (RBAC, which the installer grants as <b>Storage Table Data Contributor</b>); and with no credentials in
    /// the connection string, RBAC directly. See <see cref="StorageTableClientFactory"/>. On a private-endpoint deployment
    /// it goes through the storage account's <c>table</c> private endpoint - the same path as the audit-import blob
    /// checkpoint table.
    /// </para>
    /// <para>
    /// Every kind of state has its own partition (<see cref="StatePartitions"/>), so an operator can find, audit or
    /// clear one kind without touching the others.
    /// </para>
    /// </remarks>
    public static class StateStore
    {
        /// <summary>The Azure Table that holds the runtime state.</summary>
        public const string TableName = "AnalyticsState";

        private const string Purpose = "runtime state table '" + TableName + "'";

        /// <summary>One opened table per storage account and identity, shared by every store in the process.</summary>
        private static readonly ConcurrentDictionary<string, LazyTableClient> Tables =
            new ConcurrentDictionary<string, LazyTableClient>(StringComparer.Ordinal);

        /// <summary>Whether a Storage connection string is configured. Without one, callers fall back to in-memory state.</summary>
        public static bool IsConfigured(AppConfig config) => !string.IsNullOrWhiteSpace(config?.ConnectionStrings?.StorageConnectionString);

        /// <summary>
        /// The durable store for <paramref name="partition"/>, or <c>null</c> when no Storage connection string is
        /// configured. Opening is lazy: nothing touches the network until the first read or write, and a failure to
        /// open is thrown from that operation (and retried by the next one), never from here.
        /// </summary>
        public static IKeyValueStore TryOpen(AppConfig config, string partition, ILogger logger = null)
        {
            if (string.IsNullOrEmpty(partition)) throw new ArgumentException("A partition is required.", nameof(partition));
            if (!IsConfigured(config)) return null;

            return Open(GetTable(config, logger), partition);
        }

        internal static LazyTableClient GetTable(AppConfig config, ILogger logger)
        {
            if (!IsConfigured(config)) throw new InvalidOperationException("A Storage connection string is required for durable runtime state.");
            var connectionString = config.ConnectionStrings.StorageConnectionString;
            return Tables.GetOrAdd(TableCacheKey(connectionString, config), _ => new LazyTableClient(ct =>
                StorageTableClientFactory.CreateAndEnsureTableAsync(connectionString, TableName, config, logger, Purpose, ct)));
        }

        /// <summary>
        /// Separates cached clients by tenant, runtime app and authentication mode. In particular, certificate mode
        /// must never reuse a client created for a stale client secret (or vice versa).
        /// </summary>
        internal static string TableCacheKey(string connectionString, AppConfig config)
        {
            var mode = config.UseClientCertificate
                ? "certificate|" + (config.KeyVaultUrl ?? string.Empty)
                : "client-secret";
            return connectionString + "|" + config.TenantGUID + "|" + (config.ClientID ?? string.Empty) + "|" + mode;
        }

        /// <summary>
        /// The store for <paramref name="partition"/> over <paramref name="table"/>, which drops a client the storage account
        /// refuses so the next operation opens the table again.
        /// </summary>
        internal static AzureTableKeyValueStore Open(LazyTableClient table, string partition)
        {
            return new AzureTableKeyValueStore(table.GetAsync, TableName, partition, onAccessDenied: table.Invalidate);
        }

        /// <summary>
        /// Opens the table once and keeps the client. A failed open is not cached, so a storage blip at start-up heals on
        /// the next operation instead of pinning the process to a dead client. A client the storage account later refuses
        /// (<see cref="Invalidate"/>) is dropped too, so the next operation opens the table again with the same rule - the
        /// connection string's credentials first, RBAC when they are denied.
        /// </summary>
        internal sealed class LazyTableClient
        {
            private readonly Func<CancellationToken, Task<TableClient>> _open;
            private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
            private TableClient _client;

            public LazyTableClient(Func<CancellationToken, Task<TableClient>> open)
            {
                _open = open;
            }

            public async Task<TableClient> GetAsync(CancellationToken cancellationToken)
            {
                var client = Volatile.Read(ref _client);
                if (client != null) return client;

                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_client == null)
                    {
                        Volatile.Write(ref _client, await _open(cancellationToken).ConfigureAwait(false));
                    }
                    return _client;
                }
                finally
                {
                    _gate.Release();
                }
            }

            /// <summary>
            /// Forgets <paramref name="refused"/> if it is still the cached client: the storage account denied it access (a
            /// rotated key, shared-key access switched off, a role assignment removed), so the next operation opens the
            /// table again instead of failing until the process restarts. A client opened since is kept.
            /// </summary>
            public void Invalidate(TableClient refused)
            {
                if (refused != null)
                {
                    Interlocked.CompareExchange(ref _client, null, refused);
                }
            }
        }
    }

    /// <summary>
    /// The partitions of <see cref="StateStore.TableName"/>. Values are part of the stored data's address: renaming one
    /// orphans everything already stored under it.
    /// </summary>
    public static class StatePartitions
    {
        /// <summary>Event ids awaiting optional Copilot file/meeting enrichment; due index and ETag-protected leases.</summary>
        public const string CopilotEnrichment = "CopilotEnrichment";

        /// <summary>Immutable content-addressed copies of historical DLP workload metadata, archived before correction. No automatic expiry.</summary>
        public const string DlpHistoricalArchive = "DlpHistoricalArchive";

        public const string PromptCategories = "PromptCategories";

        /// <summary>When each interval-gated import last ran (and when a failing usage report may next retry). Round-trip ("o") timestamps.</summary>
        public const string ImportSchedule = "ImportSchedule";

        /// <summary>Exact daily user-detail outcomes (v1:source:yyyyMMdd), not import cadence stamps.</summary>
        public const string UsageReportCoverage = "UsageReportCoverage";

        /// <summary>The Graph user import's <c>/users/delta</c> checkpoint. See <see cref="UserImportCheckpointKeys"/>.</summary>
        public const string UserImport = "UserImport";

        /// <summary>Per-mailbox delta tokens for the sent-email import, plus its list of users with no mailbox.</summary>
        public const string SentEmails = "SentEmails";

        /// <summary>Per-channel delta tokens that make Teams channel-message reads incremental.</summary>
        public const string TeamsChannels = "TeamsChannels";

        /// <summary>Unfinished Teams channel reads, separate from committed delta tokens.</summary>
        public const string TeamsChannelPages = "TeamsChannelPages";

        /// <summary>
        /// Which Teams calls webhook subscription the importer created, keyed by notification URL: its id, the fingerprint
        /// of its clientState, its last known expiry, and when a client-secret rotation superseded it. Written by the
        /// importer, read by the web app. Never the clientState itself. See <c>Common.Entities.Calls.CallSubscriptionRecord</c>.
        /// </summary>
        public const string CallsWebhook = "CallsWebhook";

        /// <summary>
        /// An administrator's latest request, from the portal's Service configuration page, to reprocess or clear the Teams
        /// calls dead-letter queue, and its result: one row, <c>LatestRequest</c>, holding times, the action, counts and stable
        /// codes - never a message, call id or user name. The web app records it; the importer claims it, carries it out and
        /// records the result. Deleting the row forgets the request. See <c>Common.Entities.Calls.CallDeadLetterRequestStore</c>.
        /// </summary>
        public const string CallDeadLetters = "CallDeadLetters";

        /// <summary>
        /// The delegated refresh token authorised for each Team in the portal (Teams deep analytics). Secrets: protected
        /// by the storage account's access control, like every other secret the App Service holds.
        /// </summary>
        public const string TeamsAuth = "TeamsAuth";

        /// <summary>Encrypted MSAL cache for the tenant-wide delegated Copilot Studio billing connection.</summary>
        public const string AgentCostDelegatedAuth = "AgentCostDelegatedAuth";

        /// <summary>Protected per-installation signing key for anonymous usage reporting.</summary>
        public const string TelemetrySigning = "TelemetrySigning";

        /// <summary>Azure AI Language results for Teams messages, kept for a day so the same text is not analysed twice.</summary>
        public const string CognitiveCache = "CognitiveCache";

        /// <summary>
        /// Purges of data about people outside <c>UserGroupsFilter</c>, from the portal's Administration &gt; User scope page:
        /// each purge's record (progress, counts, who started it), which purge is the latest, and stop requests. A finished
        /// purge's record expires after 90 days. Never the list of people a purge removes, which exists only while it runs.
        /// </summary>
        public const string UserScopePurge = "UserScopePurge";

        /// <summary>
        /// Admin-requested Microsoft 365 Copilot audit-search backfills: request, progress, completed days and stop
        /// requests. The actual audit rows still go through the normal audit import tables.
        /// </summary>
        public const string CopilotAuditBackfill = "CopilotAuditBackfill";

        /// <summary>
        /// The Copilot Adoption leadership comparison (#654): the one Entra group an administrator named as the
        /// leadership cohort, the outcome of the last membership refresh, and the members as pages of SQL user ids -
        /// never names or UPNs. Bounded: two slots of at most <c>LeadershipCohortStore.MaxPages</c> pages each. See
        /// <c>Common.Entities.LeadershipCohort.LeadershipCohortStore</c>.
        /// </summary>
        public const string LeadershipCohort = "LeadershipCohort";

        /// <summary>
        /// The tenant-wide Copilot Adoption engagement-score weights and band thresholds set on the portal's
        /// Administration &gt; Copilot Adoption settings page, with their version and change history (who, when,
        /// old and new values). One row; deleting it restores the defaults.
        /// </summary>
        public const string CopilotAdoptionSettings = "CopilotAdoptionSettings";

        /// <summary>
        /// The tenant-wide prices, hourly cost and productivity assumptions set on the portal's Administration &gt;
        /// Copilot investment assumptions page, with their version and change history (who, when, old and new values).
        /// One row; deleting it clears every assumption, so the investment report shows evidence without money.
        /// </summary>
        public const string CopilotInvestmentAssumptions = "CopilotInvestmentAssumptions";

        /// <summary>
        /// Per-person profile and licence refresh requests from the portal's User lookup diagnostics, the queue the
        /// importer drains them from, each person's last verified licence check, and the licence-data generation report
        /// caches key on. Bounded: at most <c>UserRefreshStore.MaxQueueLength</c> queued requests; finished requests
        /// expire after 30 days. Holds UPNs and who asked, so it is protected like every other runtime state partition.
        /// </summary>
        public const string UserRefresh = "UserRefresh";

        /// <summary>
        /// Users the Graph user import could not safely match to a users row - their new sign-in name is held by another
        /// person's row, Graph listed two names for them, and so on - with the latest Graph profile of each, so they are
        /// re-checked every cycle while the <c>/users/delta</c> checkpoint moves on. A header row plus pages, rewritten only
        /// when the set changes. Holds UPNs, so it is protected like every other runtime state partition.
        /// </summary>
        public const string UserIdentityQuarantine = "UserIdentityQuarantine";

        /// <summary>
        /// The web-traffic (Application Insights) import's <c>ingestion_time()</c> cursor: everything App Insights ingested
        /// before it has been saved. One row per Application Insights application id. Deleting it makes the next cycle
        /// start again from the newest stored hit. See <c>WebJob.AppInsightsImporter.Engine.KeyValueIngestionCursorStore</c>.
        /// </summary>
        public const string AppInsightsImport = "AppInsightsImport";
    }
}
