using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace Common.Entities.CopilotAdoption
{
    /// <summary>Raw per-user usage for someone with no Copilot seat.</summary>
    public class UnlicensedUsageQueryRow
    {
        public int UserId { get; set; }

        /// <summary>
        /// Selected purely so this population can be grouped and filtered by email domain like every
        /// other one. Nothing displays it: an unlicensed user is reported as a count, never by name.
        /// </summary>
        public string UserPrincipalName { get; set; }

        /// <summary>
        /// Selected for the same reason: the domain is derived from the UPN and, when that is the
        /// tenant's own <c>onmicrosoft.com</c> suffix, from the mail address - exactly as for every other
        /// population and for the page-wide user filter, so a person is counted under the domain the
        /// filter would find them under.
        /// </summary>
        public string Mail { get; set; }

        /// <summary>The organisation this person belongs to. See <see cref="CopilotAdoptionEmailDomain"/>.</summary>
        public string EmailDomain { get; set; }

        public string Department { get; set; }
        public long Interactions { get; set; }
        public int ActiveDays { get; set; }
        public int AppsUsed { get; set; }
        public int AgentsUsed { get; set; }
        public DateTime? LastInteractionUtc { get; set; }
    }

    /// <summary>
    /// Unlicensed Copilot Chat treated as a population in its own right, not merely as a pool of
    /// licence candidates.
    ///
    /// Worth reporting separately because it is the one Copilot population Microsoft's own tooling
    /// cannot see at all, and because its shape answers a different question: not "who should get a
    /// seat" but "how much Copilot is this organisation already doing without paying for it".
    /// </summary>
    public class UnlicensedPopulationSummary
    {
        [JsonProperty("activeUsers")]
        public int ActiveUsers { get; set; }

        [JsonProperty("interactions")]
        public long? Interactions { get; set; }

        /// <summary>Mean interactions per active unlicensed user, normalised to a month.</summary>
        [JsonProperty("interactionsPerUserPerMonth")]
        public double? InteractionsPerUserPerMonth { get; set; }

        [JsonProperty("agentUsers")]
        public int? AgentUsers { get; set; }

        /// <summary>The same habit buckets the licensed population uses, so the two are comparable.</summary>
        [JsonProperty("habitBuckets")]
        public List<AdoptionHabitBucket> HabitBuckets { get; set; } = new List<AdoptionHabitBucket>();

        [JsonProperty("usageByApp")]
        public List<AdoptionCategory> UsageByApp { get; set; } = new List<AdoptionCategory>();

        [JsonProperty("usageByDepartment")]
        public List<AdoptionCategory> UsageByDepartment { get; set; } = new List<AdoptionCategory>();

        /// <summary>True when the row cap was hit, so the figures are a floor rather than a total.</summary>
        [JsonProperty("truncated")]
        public bool Truncated { get; set; }

        /// <summary>
        /// True when everything but the head count is withheld from a reader without See PII, because one to four people
        /// used Copilot without a licence (#844). Never on a cached summary.
        /// </summary>
        [JsonProperty("activityWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? ActivityWithheld { get; set; }

        /// <summary>True when only <see cref="AgentUsers"/> is withheld, because it is about one to four people.</summary>
        [JsonProperty("agentUsersWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? AgentUsersWithheld { get; set; }

        /// <summary>A shallow copy, so a reader's trimmed summary can replace a list without editing the cached one.</summary>
        internal UnlicensedPopulationSummary ShallowCopy() => (UnlicensedPopulationSummary)MemberwiseClone();
    }
}
