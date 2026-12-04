using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Common.Entities.Entities.AgentCosts
{
    /// <summary>
    /// Which Copilot Studio "harness" a billed row belongs to.
    ///
    /// The licensing API does not return a harness field. It is inferred from
    /// <see cref="CopilotStudioCreditDaily.FeatureName"/>, so an unrecognised feature must land on
    /// <see cref="Unknown"/> rather than being guessed into one of the real harnesses - the same reasoning as
    /// <c>CopilotTenantGroundingBasis</c>: a value we cannot classify must stay visibly unclassified.
    ///
    /// Stored as a string rather than an enum so an older reader of a persisted row cannot silently coerce a
    /// value it does not know into the first enum member.
    /// </summary>
    public static class CopilotStudioHarness
    {
        /// <summary>The feature name was absent, so no inference was attempted.</summary>
        public const string NotAssessed = "NotAssessed";

        /// <summary>
        /// A feature name we do recognise, but which does not identify a harness. This is the honest answer
        /// for the classic/generative Copilot Studio features that both the Standard and Copilot Chat
        /// harnesses produce - the API gives no way to tell those two apart.
        /// </summary>
        public const string StandardOrCopilotChat = "StandardOrCopilotChat";

        /// <summary>
        /// Agents running on the GitHub Copilot harness.
        /// </summary>
        /// <remarks>
        /// Inferred from the "Process Agent" feature name. This mapping is <b>community-observed, not
        /// documented by Microsoft</b>, so it is deliberately a single well-known string rather than a
        /// pattern - if Microsoft changes or extends it, rows land on <see cref="Unknown"/> and the gap is
        /// visible, instead of quietly mis-attributing spend to a harness.
        /// </remarks>
        public const string GitHubCopilot = "GitHubCopilot";

        /// <summary>A feature name this product does not recognise at all.</summary>
        public const string Unknown = "Unknown";
    }

    /// <summary>
    /// One row of billed Microsoft Copilot Studio consumption ("Copilot Credits") for one usage day, environment, agent
    /// and billing feature, from Microsoft's Copilot Credit usage report (<c>FeatureDetailsPerResource</c>).
    ///
    /// <para><b>Grain:</b> usage date x environment x agent x billing feature. The report also splits consumption by
    /// channel, knowledge source, tool, model and scenario; those finer rows are summed into this grain, because this
    /// table has no columns for them.</para>
    ///
    /// <para><b>There is deliberately no user FK on this table.</b> This is the per-AGENT view, and Microsoft's usage
    /// report carries no person. Rows imported before the usage reports API were derived from Microsoft's per-user routes,
    /// since deprecated, and carry a distinct-user <i>count</i> (<see cref="DistinctUsers"/>); rows from the report do not.
    /// The historical per-user figures stay in <see cref="CopilotStudioCreditUserDaily"/>.</para>
    ///
    /// <para>This is <b>billed</b> consumption from Microsoft, and is not the same thing as the per-conversation
    /// <c>CopilotCreditEstimation</c> this product derives from audit events. The two will disagree - the
    /// estimate is an inference over audit data, this is what Microsoft charged - so they are kept in separate
    /// tables rather than reconciled into one.</para>
    /// </summary>
    [Table("copilot_studio_credit_daily")]
    public class CopilotStudioCreditDaily : AbstractEFEntity
    {
        /// <summary>The usage day this consumption belongs to (date only; the API reports a daily grain).</summary>
        [Column("usage_date")]
        public DateTime UsageDate { get; set; }

        [Column("environment_id")]
        [MaxLength(200)]
        public string EnvironmentId { get; set; }

        /// <summary>
        /// The environment's display name, as the usage report gives it; looked up from the environment-management API only
        /// for a row that arrives without one, and null when that is unavailable too.
        /// </summary>
        [Column("environment_name")]
        [MaxLength(255)]
        public string EnvironmentName { get; set; }

        /// <summary>
        /// The agent ("resource") the credits were billed against.
        /// </summary>
        /// <remarks>
        /// Held as a plain string with <b>no foreign key to <c>copilot_studio_bots</c></b>. That table's
        /// <c>bot_id</c> comes from the Management Activity audit feed, and nothing verifies that it uses the
        /// same identifier as the licensing API's <c>resourceId</c>. Populating a FK on an unproven equality
        /// would manufacture a join that may be silently wrong, and a FK that never matches reads as "this
        /// agent had no usage".
        /// </remarks>
        [Column("agent_id")]
        [MaxLength(200)]
        public string AgentId { get; set; }

        [Column("agent_name")]
        [MaxLength(255)]
        public string AgentName { get; set; }

        /// <summary>
        /// Inferred harness - one of the <see cref="CopilotStudioHarness"/> constants. See that type for why
        /// this is an inference rather than a reported field.
        /// </summary>
        [Column("harness")]
        [MaxLength(50)]
        public string Harness { get; set; }

        /// <summary>
        /// The billing feature the credits were charged under, verbatim from the API - e.g. "Generative
        /// answer", "Tenant graph grounding", "Process Agent". Kept raw as well as classified into
        /// <see cref="Harness"/> so a future harness mapping can be recomputed from stored data.
        /// </summary>
        [Column("feature_name")]
        [MaxLength(200)]
        public string FeatureName { get; set; }

        /// <summary>Copilot Credits actually charged for this slice.</summary>
        [Column("billed_credits")]
        public decimal BilledCredits { get; set; }

        /// <summary>
        /// Credits consumed but not charged (for example covered by an included allowance): the report's
        /// <c>NonBilledCredits</c>. Null only on rows imported before the usage reports API that lacked it.
        /// </summary>
        [Column("non_billed_credits")]
        public decimal? NonBilledCredits { get; set; }

        /// <summary>
        /// How many distinct users contributed to this slice. Only rows imported before the usage reports API carry it -
        /// they were summed from per-user reads of routes Microsoft has since deprecated. Microsoft's usage report has no people, so
        /// this is null on every row imported since, and the privacy floor (#844) treats such a row as one it cannot
        /// show a reader without See PII.
        /// </summary>
        [Column("distinct_users")]
        public int? DistinctUsers { get; set; }

        /// <summary>
        /// Not populated: neither the usage report nor the routes before it carry Microsoft's "last recalculated" stamp.
        /// The column stays (dropping it would need a migration for no benefit) and is always null for new rows.
        /// </summary>
        [Column("last_refreshed_utc")]
        public DateTime? LastRefreshedUtc { get; set; }

        /// <summary>
        /// SHA-256 (hex) of the dimension values that identify this slice within its usage date. The
        /// dimensions are collectively far too wide for a SQL Server index key (the limit is 1700 bytes, and
        /// these are Unicode at 2 bytes per character), so the natural key is expressed as this fixed-width
        /// hash instead. Together with <see cref="UsageDate"/> it is the upsert key.
        /// </summary>
        [Column("dimension_hash")]
        [MaxLength(64)]
        [Required]
        public string DimensionHash { get; set; }

        [Column("imported_utc")]
        public DateTime ImportedUtc { get; set; }

        public override string ToString()
        {
            return $"{UsageDate:yyyy-MM-dd} {AgentName ?? AgentId} [{FeatureName}]: {BilledCredits} credit(s)";
        }
    }

    /// <summary>
    /// Billed Copilot Studio credit consumption attributed to an individual user, per day. <b>Historical: no longer
    /// written.</b>
    ///
    /// <para>Filled from Microsoft's per-user Entitlement Insight routes (<c>/licensing/entitlements/{id}/users</c>),
    /// which Microsoft has since marked deprecated and stopped answering. No supported Microsoft API reports Copilot Studio
    /// credits per person any more, so the importer no longer writes this table and the Agent costs page no longer shows
    /// it. The rows already stored stay - dropping the table would need a migration and would delete data customers may
    /// still want - and reports that read them (Copilot Spend, Copilot Investment) show them only for the days they
    /// cover. The user-data purge still removes a person's rows here.</para>
    ///
    /// <para><b>The raw identifier from the API is kept in <c>entra_object_id</c>, and
    /// <c>user_id</c> is a real foreign key to <c>dbo.users</c>.</b> Microsoft documents the licensing
    /// API's <c>userId</c> only as a string, but measured against a live tenant it is an Entra object id -
    /// the same value <c>dbo.users.azure_ad_id</c> already carries, because the user import maps it from
    /// Graph's <c>user.id</c>. The importer resolves one to the other; when a user is not in
    /// <c>dbo.users</c> yet it is fetched from Graph by object id.</para>
    ///
    /// <para>The foreign key is <b>nullable on purpose</b>. A billing row must never be lost because its
    /// user could not be resolved - the person may have been deleted from the directory, or created since
    /// the last user import. Such a row still reports its credits, attributed to the raw object id, and is
    /// re-resolved on later cycles. Losing spend to make a key tidy would be the wrong trade on a cost
    /// report.</para>
    /// </summary>
    [Table("copilot_studio_credit_user_daily")]
    public class CopilotStudioCreditUserDaily : AbstractEFEntity
    {
        [Column("usage_date")]
        public DateTime UsageDate { get; set; }

        /// <summary>
        /// The user identifier exactly as the licensing API reported it - in practice an Entra object id.
        /// Always stored, whether or not it could be resolved, so an unresolved row still reports its spend
        /// and can be re-resolved later.
        /// </summary>
        [Column("entra_object_id")]
        [MaxLength(200)]
        public string EntraObjectId { get; set; }

        /// <summary>
        /// The resolved <c>dbo.users</c> row, or null when the identifier could not be matched to a user.
        /// Null is a real state here, not a defect - see the class remarks.
        /// </summary>
        [ForeignKey(nameof(User))]
        [Column("user_id")]
        public int? UserId { get; set; }

        public User User { get; set; }

        [Column("environment_id")]
        [MaxLength(200)]
        public string EnvironmentId { get; set; }

        [Column("environment_name")]
        [MaxLength(255)]
        public string EnvironmentName { get; set; }

        /// <summary>
        /// The agent these credits were spent on, when the row came from the per-agent user breakdown.
        /// Null when the row is the user's total across all agents.
        /// </summary>
        [Column("agent_id")]
        [MaxLength(200)]
        public string AgentId { get; set; }

        [Column("billed_credits")]
        public decimal BilledCredits { get; set; }

        [Column("unit")]
        [MaxLength(50)]
        public string Unit { get; set; }

        /// <summary>
        /// SHA-256 (hex) of the identifying dimensions, for the same reason as
        /// <see cref="CopilotStudioCreditDaily.DimensionHash"/> - the natural key is wider than a SQL Server
        /// index key allows, and the import re-reads a trailing window.
        /// </summary>
        [Column("dimension_hash")]
        [MaxLength(64)]
        [Required]
        public string DimensionHash { get; set; }

        [Column("imported_utc")]
        public DateTime ImportedUtc { get; set; }

        public override string ToString()
        {
            return $"{UsageDate:yyyy-MM-dd} {EntraObjectId}: {BilledCredits} credit(s)";
        }
    }

    /// <summary>
    /// A daily snapshot of the tenant's whole <c>MCSMessages</c> (Copilot Credits) entitlement - what it is
    /// entitled to, what it has consumed, and whether it is in overage.
    ///
    /// Kept separate from <see cref="CopilotStudioCreditDaily"/> because it answers a different question
    /// ("are we about to run out of capacity?" rather than "where did the spend go?") and because it is a
    /// point-in-time tenant total that must not be summed alongside per-agent rows.
    /// </summary>
    [Table("copilot_studio_credit_capacity")]
    public class CopilotStudioCreditCapacity : AbstractEFEntity
    {
        /// <summary>When this product read the figures.</summary>
        [Column("snapshot_utc")]
        public DateTime SnapshotUtc { get; set; }

        /// <summary>
        /// The usage day Microsoft's consumption figure is current as of, which normally lags
        /// <see cref="SnapshotUtc"/>. Null when the API did not report it.
        /// </summary>
        [Column("consumption_as_of")]
        public DateTime? ConsumptionAsOf { get; set; }

        [Column("entitled")]
        public decimal? Entitled { get; set; }

        /// <summary>Consumed so far, on the basis named by <see cref="ConsumptionType"/>.</summary>
        [Column("consumed")]
        public decimal? Consumed { get; set; }

        /// <summary>What the consumed figure is measured over, e.g. "MonthToDate".</summary>
        [Column("consumption_type")]
        [MaxLength(50)]
        public string ConsumptionType { get; set; }

        [Column("allocated")]
        public decimal? Allocated { get; set; }

        [Column("available")]
        public decimal? Available { get; set; }

        /// <summary>Consumption billed as pay-as-you-go rather than against pre-purchased capacity.</summary>
        [Column("pay_as_you_go_consumed")]
        public decimal? PayAsYouGoConsumed { get; set; }

        /// <summary>Capacity status as reported, e.g. "WithinCapacity", "Overage", "CoveredOverage".</summary>
        [Column("status")]
        [MaxLength(50)]
        public string Status { get; set; }

        public override string ToString()
        {
            return $"{SnapshotUtc:u}: consumed {Consumed} of {Entitled} ({Status})";
        }
    }

    /// <summary>
    /// One row of Azure spend from Microsoft Cost Management, at a daily grain.
    ///
    /// <para><b>There is deliberately no user FK.</b> Azure billing is resource-scoped: no Cost Management
    /// surface - including the full cost-details export - carries a user identity. Cost can be attributed to a
    /// meter, a resource and a subscription, and no further.</para>
    ///
    /// <para><b>Rows are restated.</b> Azure re-estimates an open billing period several times a day and only
    /// finalises it after the invoice, so an importer must re-read a trailing window and <i>upsert</i> on
    /// <see cref="RowHash"/> rather than append. <see cref="IsEstimated"/> records whether the figure was
    /// still provisional when it was read.</para>
    /// </summary>
    [Table("azure_cost_daily")]
    public class AzureCostDaily : AbstractEFEntity
    {
        /// <summary>The usage day the cost was incurred on.</summary>
        [Column("usage_date")]
        public DateTime UsageDate { get; set; }

        /// <summary>
        /// The Cost Management scope the row was read from, e.g. <c>/subscriptions/{id}</c>. Stored because a
        /// deployment may import more than one scope, and costs from different scopes must not be conflated.
        /// </summary>
        [Column("scope")]
        [MaxLength(400)]
        public string Scope { get; set; }

        [Column("subscription_id")]
        [MaxLength(100)]
        public string SubscriptionId { get; set; }

        [Column("resource_id")]
        [MaxLength(850)]
        public string ResourceId { get; set; }

        [Column("resource_group")]
        [MaxLength(255)]
        public string ResourceGroup { get; set; }

        [Column("service_name")]
        [MaxLength(255)]
        public string ServiceName { get; set; }

        [Column("meter_category")]
        [MaxLength(255)]
        public string MeterCategory { get; set; }

        [Column("meter_sub_category")]
        [MaxLength(255)]
        public string MeterSubCategory { get; set; }

        [Column("meter_name")]
        [MaxLength(255)]
        public string MeterName { get; set; }

        /// <summary>
        /// The tag name the query was grouped by, e.g. <c>serviceName</c>. Null unless a tag grouping was
        /// configured - see <c>AzureCostImportSettings.GroupBy</c>.
        /// </summary>
        /// <remarks>
        /// Stored alongside the value rather than assumed, because the tag to group by is configurable. A
        /// value on its own would be uninterpretable: "Cowork" means nothing without knowing it came from
        /// <c>serviceName</c>.
        /// </remarks>
        [Column("tag_key")]
        [MaxLength(256)]
        public string TagKey { get; set; }

        /// <summary>
        /// The tag's value for this row, e.g. <c>Cowork</c>. Null both when no tag grouping is configured and
        /// when the row's resource simply does not carry the tag - Cost Management returns a row with an empty
        /// tag value for everything untagged, which is a real answer rather than a gap.
        /// </summary>
        /// <remarks>
        /// This is the only thing that separates Copilot Cowork, Work IQ API and Copilot Studio spend from one
        /// another: Microsoft bills all three through a single <c>Pay As You Go Copilot Credit</c> meter under
        /// the <c>Microsoft Copilot Studio</c> service, and documents that there is no separate line item per
        /// experience. Without the tag the meter is the finest grain available, and it cannot answer "how much
        /// of this was Cowork?".
        /// </remarks>
        [Column("tag_value")]
        [MaxLength(512)]
        public string TagValue { get; set; }

        /// <summary>
        /// Cost in the billing currency named by <see cref="Currency"/> - the figure that appears on the
        /// invoice. Never aggregate across rows with different currencies without converting first.
        /// </summary>
        [Column("cost")]
        public decimal Cost { get; set; }

        [Column("currency")]
        [MaxLength(10)]
        public string Currency { get; set; }

        /// <summary>Metered quantity, when the query returned it.</summary>
        [Column("quantity")]
        public decimal? Quantity { get; set; }

        /// <summary>
        /// True when the row was read from a billing period Azure had not yet finalised, so the figure can
        /// still change. Recorded rather than inferred from the date, because the finalisation lag depends on
        /// the agreement type.
        /// </summary>
        [Column("is_estimated")]
        public bool IsEstimated { get; set; }

        /// <summary>
        /// SHA-256 (hex) of the identifying columns for this row. Same reasoning as
        /// <see cref="CopilotStudioCreditDaily.DimensionHash"/>: the natural key (scope + resource id + meter
        /// + currency) is far wider than a SQL Server index key allows. With <see cref="UsageDate"/> this is
        /// the upsert key that makes re-importing a restated window idempotent.
        /// </summary>
        [Column("row_hash")]
        [MaxLength(64)]
        [Required]
        public string RowHash { get; set; }

        [Column("imported_utc")]
        public DateTime ImportedUtc { get; set; }

        public override string ToString()
        {
            return $"{UsageDate:yyyy-MM-dd} {MeterName}: {Cost} {Currency}";
        }
    }

    /// <summary>
    /// One row per agent-cost import attempt, so the Health page can answer "did this work, and why not"
    /// without scanning the fact tables. Modelled on <c>CopilotUsageReportImportLog</c>, and for the same
    /// reason: several of the failure modes here return a perfectly successful-looking empty result.
    ///
    /// A tenant with no Copilot Studio agents, an app registration that has not been granted the Power
    /// Platform reader role, and a cost query whose meter filter matches nothing all produce zero rows. Only
    /// an explicit record tells those apart.
    /// </summary>
    [Table("agent_cost_import_log")]
    public class AgentCostImportLog : AbstractEFEntity
    {
        /// <summary>Which import ran - one of the <see cref="AgentCostImportNames"/> constants.</summary>
        [Column("import_name")]
        [MaxLength(100)]
        public string ImportName { get; set; }

        [Column("imported_utc")]
        public DateTime ImportedUtc { get; set; }

        /// <summary>First usage day requested (inclusive).</summary>
        [Column("window_from")]
        public DateTime? WindowFrom { get; set; }

        /// <summary>Last usage day requested (inclusive).</summary>
        [Column("window_to")]
        public DateTime? WindowTo { get; set; }

        /// <summary>Rows parsed out of the API response.</summary>
        [Column("rows_read")]
        public int RowsRead { get; set; }

        /// <summary>Rows inserted or updated in SQL.</summary>
        [Column("rows_saved")]
        public int RowsSaved { get; set; }

        /// <summary>
        /// Populated when the import failed, so the Health page can show the reason rather than an
        /// indistinguishable "no data".
        /// </summary>
        [Column("error")]
        [MaxLength(1000)]
        public string Error { get; set; }

        public override string ToString()
        {
            return $"{ImportName} @ {ImportedUtc:u}: read {RowsRead}, saved {RowsSaved}"
                + (string.IsNullOrEmpty(Error) ? string.Empty : $" - ERROR: {Error}");
        }
    }

    /// <summary>Stable <see cref="AgentCostImportLog.ImportName"/> values.</summary>
    public static class AgentCostImportNames
    {
        public const string CopilotStudioCredits = "CopilotStudioCredits";
        public const string CopilotStudioCapacity = "CopilotStudioCapacity";

        /// <summary>
        /// The per-user import, which no longer runs (see <see cref="CopilotStudioCreditUserDaily"/>). Kept because reports
        /// read its last row to say how far the historical per-user figures reach.
        /// </summary>
        public const string CopilotStudioUserCredits = "CopilotStudioUserCredits";
        public const string AzureCostManagement = "AzureCostManagement";

        /// <summary>
        /// Stored in an import log's <c>Error</c> instead of a message when consumption was not attempted because
        /// no delegated administrator connection exists. Read by the report store; equals the stable key the
        /// portal translates.
        /// </summary>
        public const string ConnectionRequired = "agentCosts.import.connectionRequired";
    }
}
