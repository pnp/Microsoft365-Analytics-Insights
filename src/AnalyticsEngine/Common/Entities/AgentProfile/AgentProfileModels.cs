using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace Common.Entities.AgentProfile
{
    /// <summary>
    /// The agent a profile describes: its stable key and what the audit log says about it. The key is
    /// <c>copilot_agents.agent_id</c>, the id the Copilot interaction records carry, so a profile survives the agent
    /// being renamed; the display name is only the latest one imported.
    /// </summary>
    public sealed class AgentProfileAgent
    {
        [JsonProperty("agentKey")]
        public string AgentKey { get; set; }

        /// <summary>The name to show; null when no record ever named the agent. Data, never translated.</summary>
        [JsonProperty("name")]
        public string Name { get; set; }

        /// <summary>
        /// Other names stored against the same key: builds before #699 could store one agent once per name. Data, never
        /// translated.
        /// </summary>
        [JsonProperty("otherNames")]
        public List<string> OtherNames { get; set; } = new List<string>();

        /// <summary>One of <see cref="Copilot.CopilotAgentOriginKeys"/>.</summary>
        [JsonProperty("originKey")]
        public string OriginKey { get; set; }

        /// <summary>One of <see cref="CopilotSpend.CopilotSpendAgentKindKeys"/>.</summary>
        [JsonProperty("kindKey")]
        public string KindKey { get; set; }
    }

    /// <summary>
    /// How one agent was used in a period: counted turns, the people and days behind them, and their departments. Never
    /// names a person (that is <see cref="AgentProfilePeople"/>). A reader without See PII is served
    /// <see cref="AgentProfileFloor.WithoutSmallGroups"/>'s copy.
    /// </summary>
    public sealed class AgentProfileSummary : IPeriodRounded
    {
        [JsonProperty("agent")]
        public AgentProfileAgent Agent { get; set; }

        /// <summary>First date of the period (UTC).</summary>
        [JsonProperty("from")]
        [RoundedAs(FigureKind.Exact)]
        public DateTime From { get; set; }

        /// <summary>Last date of the period (UTC), inclusive.</summary>
        [JsonProperty("to")]
        [RoundedAs(FigureKind.Exact)]
        public DateTime To { get; set; }

        /// <summary>True when the administrator's global filter narrowed the figures to the people this reader may see.</summary>
        [JsonProperty("scoped")]
        public bool Scoped { get; set; }

        /// <summary>The smallest group a figure may describe for this reader; null for a reader with See PII.</summary>
        [JsonProperty("minPeople")]
        public int? MinPeople { get; set; }

        /// <summary>
        /// True when fewer than <see cref="MinPeople"/> people are behind the agent's turns in the period, so every figure is
        /// withheld from this reader - never shown as zero. Turns no person was found for count as at least one person
        /// (<see cref="AgentProfileFloor.WithoutSmallGroups"/>), so an agent whose only turns are such turns is withheld too.
        /// </summary>
        [JsonProperty("withheld")]
        public bool Withheld { get; set; }

        /// <summary>
        /// True when, for a reader without See PII, the figures are rounded because the period is not the default one
        /// (<see cref="PeriodRounding"/>). Sent only when true.
        /// </summary>
        [JsonProperty("rounded", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool Rounded { get; set; }

        /// <summary>Counted turns: one per Copilot turn, without a turn's extra records or maker testing (#699).</summary>
        [JsonProperty("turns")]
        public long? Turns { get; set; }

        /// <summary>
        /// The counted turns no person was found for: they count in <see cref="Turns"/> and in their dates, never in a
        /// department. The floor needs it (<see cref="AgentProfileFloor.WithoutSmallGroups"/>); never sent, in any format:
        /// it is ignored by the JSON and XML serializers, and every copy <see cref="AgentProfileFloor.ForReader"/> returns
        /// has it 0.
        /// </summary>
        [JsonIgnore]
        [IgnoreDataMember]
        public long UnattributedTurns { get; set; }

        /// <summary>Different people with at least one counted turn.</summary>
        [JsonProperty("users")]
        public int? Users { get; set; }

        [JsonProperty("activeDays")]
        [RoundedAs(FigureKind.Exact)]
        public int? ActiveDays { get; set; }

        /// <summary>
        /// The first date in the period with a counted turn. Null when there is none, when every figure is withheld, and for a
        /// reader without See PII when it falls in a week listed whole (see <see cref="Trend"/>).
        /// </summary>
        [JsonProperty("firstActiveDate")]
        [RoundedAs(FigureKind.Exact)]
        public DateTime? FirstActiveDate { get; set; }

        /// <summary>
        /// The last date in the period with a counted turn. Null when there is none, when every figure is withheld, and for a
        /// reader without See PII when it falls in a week listed whole (see <see cref="Trend"/>).
        /// </summary>
        [JsonProperty("lastActiveDate")]
        [RoundedAs(FigureKind.Exact)]
        public DateTime? LastActiveDate { get; set; }

        /// <summary>
        /// One row per date with at least one counted turn, oldest first. A date missing from it had none. For a reader without
        /// See PII, a Monday-based week whose dates with anyone behind them all have fewer than <see cref="MinPeople"/> people
        /// is listed whole instead: every date of it in the period, each withheld, whether anyone used the agent on it or not
        /// (<see cref="AgentProfileFloor.WithoutSmallGroups"/>).
        /// </summary>
        [JsonProperty("trend")]
        public List<AgentProfileDay> Trend { get; set; } = new List<AgentProfileDay>();

        /// <summary>
        /// The departments of the people who used the agent, most people first. For a reader without See PII each carries
        /// its people and no turns (<see cref="AgentProfileDepartment.Turns"/>).
        /// </summary>
        [JsonProperty("departments")]
        public List<AgentProfileDepartment> Departments { get; set; } = new List<AgentProfileDepartment>();

        /// <summary>
        /// True when the departments listed are not all of them: the list stops at
        /// <see cref="AgentProfileSql.TopDepartments"/> rows and, for a reader without See PII, leaves out small groups and
        /// the smallest group shown beside them.
        /// </summary>
        [JsonProperty("moreDepartments")]
        public bool MoreDepartments { get; set; }

        internal AgentProfileSummary Copy()
        {
            var copy = (AgentProfileSummary)MemberwiseClone();
            copy.Trend = new List<AgentProfileDay>(Trend ?? new List<AgentProfileDay>());
            copy.Departments = new List<AgentProfileDepartment>(Departments ?? new List<AgentProfileDepartment>());
            return copy;
        }
    }

    /// <summary>One date of <see cref="AgentProfileSummary.Trend"/>.</summary>
    public sealed class AgentProfileDay
    {
        [JsonProperty("date")]
        [RoundedAs(FigureKind.Exact)]
        public DateTime Date { get; set; }

        /// <summary>Null when <see cref="Withheld"/>.</summary>
        [JsonProperty("turns")]
        public long? Turns { get; set; }

        /// <summary>
        /// Null when <see cref="Withheld"/>, and on every date for a reader without See PII: beside the period's people, a
        /// date's people would give the people absent that date (critique round 3, #1).
        /// </summary>
        [JsonProperty("users")]
        public int? Users { get; set; }

        /// <summary>
        /// True when the date's figures are withheld from a reader without See PII: fewer than
        /// <see cref="AgentProfileSummary.MinPeople"/> people are behind its turns (turns no person was found for count as one
        /// person), or it protects such a date: of the dates of at least the minimum, it has the fewest people in that date's
        /// Monday-based week, or else in the period (<see cref="AgentProfileFloor.WithoutSmallGroups"/>). It is also true on
        /// every date of a week listed whole, whether anyone used the agent on it or not (<see cref="AgentProfileSummary.Trend"/>).
        /// </summary>
        [JsonProperty("withheld")]
        public bool Withheld { get; set; }
    }

    /// <summary>One department of <see cref="AgentProfileSummary.Departments"/>.</summary>
    public sealed class AgentProfileDepartment
    {
        /// <summary>The department's name, or null for people with no department. Data, never translated.</summary>
        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("users")]
        public int Users { get; set; }

        /// <summary>
        /// Null for a reader without See PII, on every department: beside the dates' turns, a department's turns would give
        /// differences no floor checks, such as the turns of one department's people on the dates of another (final critique
        /// round 0, F1). As a date shown carries its turns and no people, a department carries its people and no turns.
        /// </summary>
        [JsonProperty("turns")]
        public long? Turns { get; set; }
    }

    /// <summary>
    /// The people who used an agent most in a period. It names people, so only a reader with See PII is given it: the
    /// controller refuses everyone else before any SQL runs.
    /// </summary>
    public sealed class AgentProfilePeople
    {
        [JsonProperty("agentKey")]
        public string AgentKey { get; set; }

        [JsonProperty("from")]
        public DateTime From { get; set; }

        [JsonProperty("to")]
        public DateTime To { get; set; }

        [JsonProperty("scoped")]
        public bool Scoped { get; set; }

        [JsonProperty("people")]
        public List<AgentProfilePerson> People { get; set; } = new List<AgentProfilePerson>();

        /// <summary>True when more people used the agent than <see cref="People"/> lists.</summary>
        [JsonProperty("morePeople")]
        public bool MorePeople { get; set; }
    }

    /// <summary>One person of <see cref="AgentProfilePeople"/>. No cost: nothing Microsoft bills for an agent is per person.</summary>
    public sealed class AgentProfilePerson
    {
        [JsonProperty("userPrincipalName")]
        public string UserPrincipalName { get; set; }

        [JsonProperty("department")]
        public string Department { get; set; }

        [JsonProperty("jobTitle")]
        public string JobTitle { get; set; }

        [JsonProperty("turns")]
        public long Turns { get; set; }

        [JsonProperty("activeDays")]
        public int ActiveDays { get; set; }

        [JsonProperty("lastActiveDate")]
        public DateTime LastActiveDate { get; set; }
    }

    /// <summary>
    /// What an agent cost in a period, where a source attributes the cost to it explicitly. Never per person: Microsoft
    /// bills Copilot Studio per agent, environment and feature, and Azure per resource.
    /// </summary>
    public sealed class AgentProfileCosts
    {
        [JsonProperty("agentKey")]
        public string AgentKey { get; set; }

        [JsonProperty("from")]
        public DateTime From { get; set; }

        [JsonProperty("to")]
        public DateTime To { get; set; }

        /// <summary>The smallest group a ledger line may describe for this reader; null for a reader with See PII.</summary>
        [JsonProperty("minPeople")]
        public int? MinPeople { get; set; }

        [JsonProperty("studioCredits")]
        public AgentProfileStudioCredits StudioCredits { get; set; } = new AgentProfileStudioCredits();

        [JsonProperty("azureSpend")]
        public AgentProfileAzureSpend AzureSpend { get; set; } = new AgentProfileAzureSpend();
    }

    /// <summary>The stable keys of <see cref="AgentProfileStudioCredits.State"/>. A contract with the portal: never rename one.</summary>
    public static class AgentProfileCreditStates
    {
        /// <summary>Ledger lines in the period carry this agent's key: equal under the database's collation and of equal length; never by name.</summary>
        public const string Matched = "matched";

        /// <summary>The period has ledger lines, but none carries this agent's key.</summary>
        public const string NoMatchingLines = "noMatchingLines";

        /// <summary>No Copilot Studio ledger line was imported for any agent in the period.</summary>
        public const string NotImported = "notImported";
    }

    /// <summary>
    /// The agent's billed Copilot Credits from the Copilot Studio ledger (<c>dbo.copilot_studio_credit_daily</c>). A line
    /// is the agent's only when its <c>agent_id</c> - the report's <c>ResourceID</c> - is the agent's key: equal under the
    /// database's collation and of equal length; never by name. The two
    /// identifiers are not proven to be the same for every agent, so nothing is matched by name and nothing is guessed.
    /// </summary>
    public sealed class AgentProfileStudioCredits
    {
        /// <summary>One of <see cref="AgentProfileCreditStates"/>.</summary>
        [JsonProperty("state")]
        public string State { get; set; } = AgentProfileCreditStates.NotImported;

        /// <summary>Billed credits on the lines this reader may be given; null when <see cref="Withheld"/> or nothing matched.</summary>
        [JsonProperty("billedCredits")]
        public decimal? BilledCredits { get; set; }

        /// <summary>True when lines matched but the privacy floor withholds every one of them from this reader.</summary>
        [JsonProperty("withheld")]
        public bool Withheld { get; set; }

        /// <summary>True when the privacy floor withholds some of the matched lines from this reader, so the figures leave them out.</summary>
        [JsonProperty("someLinesWithheld")]
        public bool SomeLinesWithheld { get; set; }

        /// <summary>One row per date with a line this reader may be given, oldest first.</summary>
        [JsonProperty("days")]
        public List<AgentProfileCreditDay> Days { get; set; } = new List<AgentProfileCreditDay>();

        /// <summary>The Power Platform environments those lines were billed in, most credits first.</summary>
        [JsonProperty("environments")]
        public List<AgentProfileCreditEnvironment> Environments { get; set; } = new List<AgentProfileCreditEnvironment>();
    }

    public sealed class AgentProfileCreditDay
    {
        [JsonProperty("date")]
        public DateTime Date { get; set; }

        [JsonProperty("billedCredits")]
        public decimal BilledCredits { get; set; }
    }

    public sealed class AgentProfileCreditEnvironment
    {
        [JsonProperty("environmentId")]
        public string EnvironmentId { get; set; }

        /// <summary>Null when the environment lookup was unavailable at import. Data, never translated.</summary>
        [JsonProperty("environmentName")]
        public string EnvironmentName { get; set; }

        [JsonProperty("billedCredits")]
        public decimal BilledCredits { get; set; }
    }

    /// <summary>The stable keys of <see cref="AgentProfileAzureSpend.State"/>. A contract with the portal: never rename one.</summary>
    public static class AgentProfileAzureStates
    {
        /// <summary>
        /// Azure bills resources, and no imported Azure cost row names an agent, so no Azure spend can be attributed to
        /// one without guessing.
        /// </summary>
        public const string NotAttributable = "notAttributable";
    }

    public sealed class AgentProfileAzureSpend
    {
        /// <summary>One of <see cref="AgentProfileAzureStates"/>.</summary>
        [JsonProperty("state")]
        public string State { get; set; } = AgentProfileAzureStates.NotAttributable;
    }

    /// <summary>One of the agent's ledger lines, as <see cref="AgentProfileSql.CreditLinesSql"/> reads it.</summary>
    public sealed class AgentProfileCreditLine
    {
        public DateTime UsageDate { get; set; }
        public string EnvironmentId { get; set; }
        public string EnvironmentName { get; set; }
        public decimal BilledCredits { get; set; }

        /// <summary>1 when the privacy floor shows the line to a reader without See PII (<see cref="AgentCosts.CopilotStudioLedgerFloor"/>).</summary>
        public int Shown { get; set; }
    }
}
