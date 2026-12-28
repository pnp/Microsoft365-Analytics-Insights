using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace Web.AnalyticsWeb.Models
{
    /// <summary>
    /// What a home-page figure counts, sent as <see cref="NamedCountModel.Kind"/>. These are stable keys, not display
    /// text: the SPA writes the sentence for each kind in every language, so a value is renamed only together with the
    /// catalog entry that reads it (<c>serverAuthoredText.test.ts</c> fails when they drift apart).
    /// </summary>
    public static class DataFigureKinds
    {
        /// <summary>
        /// A register of things the database knows about now - people, sites, teams, apps. What is held today, not activity
        /// in a period: an entry stays in the register after its last activity.
        /// </summary>
        public const string Inventory = "inventory";

        /// <summary>
        /// Every activity record still held, from the earliest one retained to the newest. Not necessarily everything since
        /// the deployment started: data from before an import was switched on was never collected, and a clean-up may
        /// have deleted older records since.
        /// </summary>
        public const string RetainedActivity = "retainedActivity";

        /// <summary>Activity in the last <see cref="NamedCountModel.WindowDays"/> days only.</summary>
        public const string Window = "window";

        public static readonly IReadOnlyList<string> All = new[] { Inventory, RetainedActivity, Window };
    }

    /// <summary>A named record count for one SQL table, shown in the home page overview.</summary>
    /// <remarks>
    /// Beyond the count, the figure carries facts about the data behind it, never sentences: what kind of figure it is,
    /// and the dates that say how far back and how recent the data is. Each is left out of the JSON when it does not apply
    /// or could not be read in time, so a missing date is never shown as a wrong one.
    /// </remarks>
    public class NamedCountModel
    {
        /// <summary>
        /// Stable identifier for the figure (e.g. "auditEvents"). The SPA keys its icon off this, so it
        /// must not change with the display name - renaming <see cref="Name"/> is a copy edit, renaming
        /// this is a breaking change.
        /// </summary>
        [JsonProperty("key")]
        public string Key { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        /// <summary>
        /// The table's row count. Long, because the fact tables (<c>audit_events</c>, <c>hits</c>) are not bounded by
        /// tenant size. Most figures come from the sys.partitions catalog view rather than a <c>COUNT(*)</c> scan; see
        /// <c>SystemStatusAPIController</c>. Null when the figure could not be counted just now: the figure is still
        /// sent, so the page does not mistake it for an import that is switched off.
        /// </summary>
        [JsonProperty("count")]
        public long? Count { get; set; }

        /// <summary>One short line saying where the number comes from, shown under the figure.</summary>
        [JsonProperty("hint")]
        public string Hint { get; set; }

        /// <summary>One of <see cref="DataFigureKinds"/>: an inventory, all retained activity, or a time window.</summary>
        [JsonProperty("kind", NullValueHandling = NullValueHandling.Ignore)]
        public string Kind { get; set; }

        /// <summary>For a <see cref="DataFigureKinds.Window"/> figure, how many days back it counts.</summary>
        [JsonProperty("windowDays", NullValueHandling = NullValueHandling.Ignore)]
        public int? WindowDays { get; set; }

        /// <summary>
        /// For activity, the day (UTC) of the earliest record still held: how far back the figure reaches. Read with one
        /// index seek, and only where an index leads on the date; otherwise absent. Always midnight: the time of a single
        /// record is never sent.
        /// </summary>
        [JsonProperty("earliestUtc", NullValueHandling = NullValueHandling.Ignore)]
        public DateTime? EarliestUtc { get; set; }

        /// <summary>
        /// For activity, the day (UTC) of the newest record held. The date in the data, not when an import last ran: a
        /// quiet tenant's newest record can be days old while its import ran an hour ago. Always midnight, as above.
        /// </summary>
        [JsonProperty("newestUtc", NullValueHandling = NullValueHandling.Ignore)]
        public DateTime? NewestUtc { get; set; }

        /// <summary>
        /// When the import that maintains this figure last completed successfully (UTC), from the importer's completion
        /// stamp. Only for the imports whose stamp means that (users and licences, Teams).
        /// </summary>
        [JsonProperty("lastRefreshUtc", NullValueHandling = NullValueHandling.Ignore)]
        public DateTime? LastRefreshUtc { get; set; }

        public NamedCountModel() { }

        internal NamedCountModel WithoutRecordDates()
        {
            var copy = (NamedCountModel)MemberwiseClone();
            copy.EarliestUtc = copy.NewestUtc = null;
            return copy;
        }

        public NamedCountModel(string key, string name, long? count, string hint = null)
        {
            Key = key;
            Name = name;
            Count = count;
            Hint = hint;
        }
    }

    /// <summary>
    /// The part of api/SystemStatus every signed-in reader gets: the Insights overview's record counts.
    /// </summary>
    /// <remarks>
    /// A separate type rather than <see cref="SystemStatusApiModel"/> with the admin fields blanked, so the
    /// admin fields are <i>absent</i> from a non-admin's reply rather than present as <c>false</c> - a
    /// <c>hasValidConfig: false</c> would read as "this deployment is misconfigured" to anything that
    /// looked at it (#660).
    /// </remarks>
    public class SystemStatusInsightsModel
    {
        [JsonProperty("buildLabel")]
        public string BuildLabel { get; set; }

        /// <summary>
        /// Record counts for the main / interesting tables (home page overview). Only the figures that
        /// belong to an import this deployment actually runs are included - a tenant that never turned on
        /// the Teams calls import has no business being shown a permanent "Teams calls: 0".
        /// </summary>
        [JsonProperty("dataCounts")]
        public List<NamedCountModel> DataCounts { get; set; } = new List<NamedCountModel>();

        /// <summary>
        /// Friendly names of the imports switched on for this deployment, in a stable display order.
        /// Same labels as the Health page's Configuration section (they share one map, so they can't drift).
        /// </summary>
        [JsonProperty("enabledImports")]
        public List<string> EnabledImports { get; set; } = new List<string>();

        /// <summary>
        /// False when the deployment's import settings could not be read, in which case
        /// <see cref="DataCounts"/> falls back to every figure rather than silently hiding them all.
        /// </summary>
        [JsonProperty("importSettingsKnown")]
        public bool ImportSettingsKnown { get; set; }
    }

    /// <summary>
    /// JSON shape returned by api/SystemStatus and rendered by the SPA's Home page. Mirrors the
    /// fields the old server-rendered home page showed (kept deliberately flat / display-oriented).
    /// Everything declared here, beyond <see cref="SystemStatusInsightsModel"/>, is for the
    /// Administration area only.
    /// </summary>
    public class SystemStatusApiModel : SystemStatusInsightsModel
    {
        /// <summary>The reply for a reader without the Administration permission.</summary>
        public static SystemStatusInsightsModel ForInsights(
            string buildLabel, List<NamedCountModel> dataCounts, List<string> enabledImports, bool importSettingsKnown)
        {
            return new SystemStatusInsightsModel
            {
                BuildLabel = buildLabel,
                DataCounts = dataCounts ?? new List<NamedCountModel>(),
                EnabledImports = enabledImports ?? new List<string>(),
                ImportSettingsKnown = importSettingsKnown,
            };
        }

        [JsonProperty("hasValidConfig")]
        public bool HasValidConfig { get; set; }

        [JsonProperty("webhookEndpointUrl")]
        public string WebhookEndpointUrl { get; set; }

        [JsonProperty("callsImportEnabled")]
        public bool CallsImportEnabled { get; set; }

        /// <summary>Webhook subscription state as a string: Disabled | Active | Missing | Error | MissingRuntimeSecret.</summary>
        [JsonProperty("callWebhookState")]
        public string CallWebhookState { get; set; }

        [JsonProperty("callWebhookExpiry")]
        public DateTimeOffset? CallWebhookExpiry { get; set; }

        [JsonProperty("callWebhookStatusDetail")]
        public string CallWebhookStatusDetail { get; set; }

        [JsonProperty("webAppConfigSQL")]
        public string WebAppConfigSQL { get; set; }

        /// <summary>The storage account holding the runtime state table; the account name only. Null when not configured.</summary>
        [JsonProperty("webAppConfigStorage")]
        public string WebAppConfigStorage { get; set; }

        [JsonProperty("webAppConfigCognitive")]
        public string WebAppConfigCognitive { get; set; }

        [JsonProperty("cognitiveServiceEnabled")]
        public bool CognitiveServiceEnabled { get; set; }

        [JsonProperty("webAppConfigServiceBus")]
        public string WebAppConfigServiceBus { get; set; }
    }
}
