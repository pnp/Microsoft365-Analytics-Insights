using Common.Entities;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace Web.AnalyticsWeb.Models.Dlp
{
    /// <summary>
    /// Whether this deployment can show the DLP page at all, and what is missing if it cannot.
    /// </summary>
    /// <remarks>
    /// There are deliberately TWO independent switches here because the two DLP sources have different
    /// prerequisites, and conflating them is the mistake this model exists to prevent:
    /// <list type="bullet">
    /// <item><see cref="CopilotDlpAvailable"/> needs only the Copilot audit import. DLP policies scoped
    /// to the "Microsoft 365 Copilot and Copilot Chat" location report themselves inside the Copilot
    /// interaction record, so this - the part that names the AGENT - needs no DLP permission.</item>
    /// <item><see cref="TenantDlpAvailable"/> needs the separate DLP.All import and its
    /// <c>ActivityFeed.ReadDlp</c> grant, and it can never name an agent.</item>
    /// </list>
    /// </remarks>
    public class DlpAvailability
    {
        /// <summary>True when the Copilot audit import is on, so agent-attributable DLP data can exist.</summary>
        [JsonProperty("copilotDlpAvailable")]
        public bool CopilotDlpAvailable { get; set; }

        /// <summary>True when the DLP.All import is on, so tenant-wide DLP rule matches can exist.</summary>
        [JsonProperty("tenantDlpAvailable")]
        public bool TenantDlpAvailable { get; set; }

        /// <summary>True when either source can produce data - i.e. the page is worth showing.</summary>
        [JsonProperty("available")]
        public bool Available => CopilotDlpAvailable || TenantDlpAvailable;

        /// <summary>Admin-facing explanation of anything that is switched off.</summary>
        [JsonProperty("reasons")]
        public List<string> Reasons { get; set; } = new List<string>();
    }

    /// <summary>One named thing (agent, user, policy, label) ranked by how often DLP affected it.</summary>
    public class DlpImpactRow
    {
        /// <summary>Stable identifier, for the UI's key. Null when the source did not supply one.</summary>
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        /// <summary>Policy matches that actually denied content. Null when withheld from a reader without See PII: see <see cref="BlockedPeople"/>.</summary>
        [JsonProperty("blockedCount")]
        public int? BlockedCount { get; set; }

        /// <summary>Policy matches that only matched and audited/notified. Null when withheld, as <see cref="BlockedCount"/> is.</summary>
        [JsonProperty("auditedCount")]
        public int? AuditedCount { get; set; }

        /// <summary>Distinct users affected. Null where the dimension is itself a user.</summary>
        [JsonProperty("usersAffected")]
        public int? UsersAffected { get; set; }

        /// <summary>
        /// Distinct people behind the row, including where <see cref="UsersAffected"/> is not shown (a policy under an
        /// agent, a tenant-wide policy). Only decides what a reader without See PII is shown; internal, so never sent.
        /// </summary>
        internal int People { get; set; }

        /// <summary>
        /// Distinct people behind <see cref="BlockedCount"/>. A row can hold enough people and still have been blocked for
        /// only one of them, so each verdict is withheld on its own people (#844). Internal, so never sent.
        /// </summary>
        internal int BlockedPeople { get; set; }

        /// <summary>Distinct people behind <see cref="AuditedCount"/>; internal, as <see cref="BlockedPeople"/> is.</summary>
        internal int AuditedPeople { get; set; }

        /// <summary>
        /// For an agent row, the individual policies that affected it, ranked the same way. Null on
        /// every other kind of row.
        /// </summary>
        /// <remarks>
        /// Nested rather than returned as a flat (agent, policy) list so the UI does not have to
        /// re-join two collections to answer "which policies blocked THIS agent" - the question the
        /// breakdown exists for. Null (not empty) when it does not apply, so the payload of the
        /// non-agent tables is unchanged.
        /// </remarks>
        [JsonProperty("policies", NullValueHandling = NullValueHandling.Ignore)]
        public List<DlpImpactRow> Policies { get; set; }

        [JsonProperty("totalCount")]
        public int? TotalCount => BlockedCount + AuditedCount;
    }

    /// <summary>A day's block/audit counts, for the trend chart.</summary>
    public class DlpTrendPoint
    {
        [JsonProperty("date")]
        [RoundedAs(FigureKind.Exact)]
        public DateTime Date { get; set; }
        /// <summary>Null when fewer than five people were blocked that day, or to protect such a day, for a reader without See PII.</summary>
        [JsonProperty("blockedCount")]
        public int? BlockedCount { get; set; }
        /// <summary>Null when withheld, as <see cref="BlockedCount"/> is.</summary>
        [JsonProperty("auditedCount")]
        public int? AuditedCount { get; set; }

        /// <summary>Distinct people behind each count. Internal, so never sent.</summary>
        internal int BlockedPeople { get; set; }
        internal int AuditedPeople { get; set; }
    }

    /// <summary>The rows each table left out for a reader without See PII (#844). Counts of rows, never of people or matches.</summary>
    public class DlpWithheldRows
    {
        [JsonProperty("agents")]
        public int Agents { get; set; }

        [JsonProperty("policies")]
        public int Policies { get; set; }

        [JsonProperty("sensitivityLabels")]
        public int SensitivityLabels { get; set; }

        [JsonProperty("tenantPolicies")]
        public int TenantPolicies { get; set; }
    }

    /// <summary>
    /// Everything the DLP page renders, for one reporting window.
    /// </summary>
    public class DlpSummary : IPeriodRounded
    {
        [JsonProperty("fromUtc")]
        public DateTime FromUtc { get; set; }
        [JsonProperty("toUtc")]
        public DateTime ToUtc { get; set; }

        /// <summary>
        /// True when, for a reader without See PII, the figures are rounded because the period is not the default one
        /// (<see cref="PeriodRounding"/>). Sent only when true.
        /// </summary>
        [JsonProperty("rounded", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool Rounded { get; set; }

        /// <summary>
        /// True when fewer than five people are behind every Copilot match in the window, so a reader without See PII is
        /// given none of the Copilot figures. Sent only when true.
        /// </summary>
        [JsonProperty("copilotWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? CopilotWithheld { get; set; }

        /// <summary>The same for the tenant-wide DLP.All figures.</summary>
        [JsonProperty("tenantWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? TenantWithheld { get; set; }

        /// <summary>
        /// Copilot policy matches that denied a resource. For a reader without See PII, null when fewer than five people were
        /// blocked, as are <see cref="UsersImpacted"/> and <see cref="AgentsImpacted"/>, which describe the same people.
        /// </summary>
        [JsonProperty("copilotBlockedCount")]
        public int? CopilotBlockedCount { get; set; } = 0;

        /// <summary>Copilot policy matches in the window that only audited/notified. Null when fewer than five people are behind them.</summary>
        [JsonProperty("copilotAuditedCount")]
        public int? CopilotAuditedCount { get; set; } = 0;

        /// <summary>Distinct users whose Copilot use was blocked.</summary>
        [JsonProperty("usersImpacted")]
        public int? UsersImpacted { get; set; } = 0;

        /// <summary>Distinct agents whose Copilot use was blocked.</summary>
        [JsonProperty("agentsImpacted")]
        public int? AgentsImpacted { get; set; } = 0;

        /// <summary>Distinct DLP policies responsible for at least one Copilot match.</summary>
        [JsonProperty("policiesInvolved")]
        public int? PoliciesInvolved { get; set; } = 0;

        [JsonProperty("topAgents")]
        public List<DlpImpactRow> TopAgents { get; set; } = new List<DlpImpactRow>();
        [JsonProperty("topUsers")]
        public List<DlpImpactRow> TopUsers { get; set; } = new List<DlpImpactRow>();
        [JsonProperty("topPolicies")]
        public List<DlpImpactRow> TopPolicies { get; set; } = new List<DlpImpactRow>();
        [JsonProperty("topSensitivityLabels")]
        public List<DlpImpactRow> TopSensitivityLabels { get; set; } = new List<DlpImpactRow>();
        [JsonProperty("trend")]
        public List<DlpTrendPoint> Trend { get; set; } = new List<DlpTrendPoint>();

        /// <summary>
        /// For a reader without See PII, the fewest people an agent, policy or sensitivity-label row - or a policy under
        /// an agent - describes: rows that affected fewer are left out (#844), and so, whenever a table or an agent's policies
        /// leave one out or a table has more rows than it lists, is the row that affected the fewest people of those still
        /// listed. Null for a reader with See PII, who is shown every row.
        /// </summary>
        [JsonProperty("minimumGroupSize")]
        public int? MinimumGroupSize { get; set; }

        /// <summary>Rows left out of the agent, policy, sensitivity-label and tenant policy tables for a reader without See PII.</summary>
        [JsonProperty("withheldRows")]
        public int WithheldRows { get; set; }

        /// <summary>
        /// <see cref="WithheldRows"/> table by table, so that a table that lists nothing can say whether there was nothing
        /// or everything was left out. Null for a reader with See PII.
        /// </summary>
        [JsonProperty("withheldRowsByTable")]
        public DlpWithheldRows WithheldRowsByTable { get; set; }

        /// <summary>
        /// Tenant-wide DLP policies from the DLP.All feed, shown as a SEPARATE section.
        /// </summary>
        /// <remarks>
        /// Kept apart from the Copilot figures on purpose. These records carry the human UserId and no
        /// agent identity at all, so they cannot be attributed to an agent - and they must not be joined
        /// to Copilot interactions on user+time to guess one, because that would manufacture attribution
        /// the audit data does not support.
        /// </remarks>
        [JsonProperty("tenantTopPolicies")]
        public List<DlpImpactRow> TenantTopPolicies { get; set; } = new List<DlpImpactRow>();

        /// <summary>Blocked rule matches across the tenant. Null when fewer than five people are behind them, for a reader without See PII.</summary>
        [JsonProperty("tenantBlockedCount")]
        public int? TenantBlockedCount { get; set; } = 0;

        /// <summary>Audited-only rule matches across the tenant in the window. Null as <see cref="TenantBlockedCount"/> is.</summary>
        [JsonProperty("tenantAuditedCount")]
        public int? TenantAuditedCount { get; set; } = 0;
    }
}
