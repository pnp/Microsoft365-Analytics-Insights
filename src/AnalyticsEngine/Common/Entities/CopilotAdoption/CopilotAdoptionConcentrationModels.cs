using Newtonsoft.Json;

namespace Common.Entities.CopilotAdoption
{
    /// <summary>
    /// One slice of the usage distribution: how much of all Copilot activity a given cohort of users
    /// accounts for.
    ///
    /// Copilot usage is almost always a power law, and the difference between "40% adoption spread
    /// evenly" and "40% adoption where a tenth of them do most of it" is the difference between a
    /// programme that is working and one propped up by a handful of enthusiasts. An adoption
    /// percentage cannot distinguish those two; this can.
    /// </summary>
    public class AdoptionConcentrationBand
    {
        /// <summary>Cohort name, e.g. "Top 10%".</summary>
        [JsonProperty("label")]
        public string Label { get; set; }

        [JsonProperty("users")]
        public int Users { get; set; }

        [JsonProperty("interactions")]
        public long Interactions { get; set; }

        /// <summary>This cohort's share of all interactions by active licensed users.</summary>
        [JsonProperty("sharePct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(Interactions))]
        public double SharePct { get; set; }

        [JsonProperty("interactionsPerUser")]
        public double InteractionsPerUser { get; set; }
    }

    /// <summary>
    /// Licensed and unlicensed Copilot use for one department, side by side.
    ///
    /// The comparison is the point: a department with idle seats <i>and</i> heavy unlicensed Chat use
    /// is not an adoption problem, it is a seat-allocation problem, and no single-population view
    /// makes that visible.
    /// </summary>
    /// <remarks>
    /// A department is listed when either population reaches <see cref="CopilotAdoptionOptions.MinSeatsPerSegment"/>.
    /// The figures of a side smaller than that are null - published blank, never 0 - and so are the agent
    /// figures, which mix both sides: a department with enough seats and one unlicensed Chat user must not
    /// publish that one person's volume or agent use, directly or by subtraction.
    /// </remarks>
    public class AdoptionCombinedSegmentRow
    {
        [JsonProperty("segment")]
        public string Segment { get; set; }

        /// <summary>Seats held in the department. Null, with the rest of the licensed side, when too few to report on.</summary>
        [JsonProperty("licensedUsers")]
        [RoundedAs(FigureKind.OfItsList)]
        public int? LicensedUsers { get; set; }

        [JsonProperty("licensedActiveUsers")]
        public int? LicensedActiveUsers { get; set; }

        /// <summary>Interactions per licensed seat, normalised to a month - including idle seats.</summary>
        [JsonProperty("interactionsPerLicensedUser")]
        public double? InteractionsPerLicensedUser { get; set; }

        /// <summary>Share of licensed users who used at least one agent.</summary>
        [JsonProperty("licensedAgentUserPct")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(LicensedActiveUsers))]
        public double? LicensedAgentUserPct { get; set; }

        /// <summary>People using Copilot Chat without a seat. Null, with the rest of the unlicensed side, when too few to report on.</summary>
        [JsonProperty("unlicensedActiveUsers")]
        public int? UnlicensedActiveUsers { get; set; }

        /// <summary>Interactions per active unlicensed user, normalised to a month.</summary>
        [JsonProperty("interactionsPerUnlicensedUser")]
        public double? InteractionsPerUnlicensedUser { get; set; }

        [JsonProperty("unlicensedAgentUserPct")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(UnlicensedActiveUsers))]
        public double? UnlicensedAgentUserPct { get; set; }

        /// <summary>
        /// True when the agent breadth and depth figures below are null because too few people are behind
        /// them - or because either side above is withheld, which they would otherwise reveal - rather than
        /// because they were not measured.
        /// </summary>
        [JsonProperty("agentFiguresWithheld")]
        public bool AgentFiguresWithheld { get; set; }

        // ----- Agent breadth and depth (#646) and builders (#647) -----------------------------------
        // Counted over the department's active Copilot users SEEN IN THE AUDIT LOG: active seat holders
        // scored from the audit import, plus every unlicensed user. A seat holder scored from Microsoft's
        // usage report is left out of both sides, because that report carries no agent identity - counting
        // them would read as "active and never used an agent". Agents are those
        // CopilotAgentFigureScope includes; see CopilotAdoptionSummary.AgentFiguresScope.

        /// <summary>The department's active Copilot users seen in the audit log - the denominator below.</summary>
        [JsonProperty("agentActiveUsers")]
        public int? AgentActiveUsers { get; set; }

        /// <summary>Of <see cref="AgentActiveUsers"/>, how many used at least one agent.</summary>
        [JsonProperty("agentUsers")]
        public int? AgentUsers { get; set; }

        /// <summary>Breadth: <see cref="AgentUsers"/> as a share of <see cref="AgentActiveUsers"/>, 0-100.</summary>
        [JsonProperty("agentUserPct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(AgentUsers), Over = nameof(AgentActiveUsers))]
        public double? AgentUserPct { get; set; }

        /// <summary>Distinct agents those people used in the period.</summary>
        [JsonProperty("distinctAgents")]
        public int? DistinctAgents { get; set; }

        /// <summary>Depth: <see cref="DistinctAgents"/> per 100 of <see cref="AgentActiveUsers"/>.</summary>
        [JsonProperty("agentsPer100ActiveUsers")]
        public double? AgentsPer100ActiveUsers { get; set; }

        /// <summary>Their interactions with those agents in the period.</summary>
        [JsonProperty("agentInteractions")]
        public long? AgentInteractions { get; set; }

        /// <summary>Depth: <see cref="AgentInteractions"/> per agent in <see cref="DistinctAgents"/>.</summary>
        [JsonProperty("interactionsPerActiveAgent")]
        public double? InteractionsPerActiveAgent { get; set; }

        /// <summary>
        /// People in this department who created, published or shared a Copilot Studio agent in the period
        /// (#647). Null when no Copilot Studio authoring events have been imported, so a missing feed is
        /// not read as "nobody here builds agents" - or, with <see cref="AgentBuildersWithheld"/>, when withheld.
        /// </summary>
        [JsonProperty("agentBuilders")]
        public int? AgentBuilders { get; set; }

        /// <summary>
        /// Why the licensed side is withheld when it has enough people: one of <see cref="SmallGroupWithheldReasons"/>,
        /// for a reader without See PII only (#844). Left out of the JSON otherwise, as are the three below.
        /// </summary>
        [JsonProperty("licensedWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string LicensedWithheld { get; set; }

        /// <summary>Why the unlicensed side is withheld when it has enough people.</summary>
        [JsonProperty("unlicensedWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string UnlicensedWithheld { get; set; }

        /// <summary>Why the agent figures are withheld when <see cref="AgentFiguresWithheld"/> is not their own size.</summary>
        [JsonProperty("agentFiguresWithheldReason", NullValueHandling = NullValueHandling.Ignore)]
        public string AgentFiguresWithheldReason { get; set; }

        /// <summary>Why <see cref="AgentBuilders"/> is withheld from a reader without See PII.</summary>
        [JsonProperty("agentBuildersWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string AgentBuildersWithheld { get; set; }

        /// <summary>The fewest people a figure on this row may describe, when any of them is withheld for a reader without See PII.</summary>
        [JsonProperty("minimumPeople", NullValueHandling = NullValueHandling.Ignore)]
        public int? MinimumPeople { get; set; }

        /// <summary>The people behind the two agent-user shares. Never serialised: what a reader without See PII is given is decided on them (#844).</summary>
        [JsonIgnore]
        internal int LicensedAgentPeople { get; set; }

        [JsonIgnore]
        internal int UnlicensedAgentPeople { get; set; }

        /// <summary>
        /// Why both sides' agent-user shares are withheld when the rest of the row is not: one to four of a side's people used
        /// an agent, or the tenant's agent users less the departments shown would give such a side back.
        /// </summary>
        [JsonProperty("agentUserPctWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string AgentUserPctWithheld { get; set; }

        /// <summary>A copy, so a reader's trimmed summary never edits the cached row.</summary>
        internal AdoptionCombinedSegmentRow Clone() => (AdoptionCombinedSegmentRow)MemberwiseClone();
    }
}
