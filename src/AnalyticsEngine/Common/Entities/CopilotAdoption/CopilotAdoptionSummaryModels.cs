using Common.Entities.Copilot;
using Common.Entities.AgentCosts;
using Common.Entities.UserFilters;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Common.Entities.CopilotAdoption
{
    /// <summary>
    /// One point of a weekly series. Serialises to the same JSON shape as the Reports area's
    /// <c>ReportTimePoint</c> so the SPA's existing chart components render this with no new code.
    /// A null value means "unknown" (e.g. the week's usage report never arrived) and is drawn as a
    /// gap rather than a misleading drop to zero.
    /// </summary>
    public class AdoptionTimePoint
    {
        [JsonProperty("weekStart")]
        public DateTime WeekStart { get; set; }

        [JsonProperty("value")]
        [RoundedAs(FigureKind.OfItsList)]
        public double? Value { get; set; }

        /// <summary>
        /// True when the week is about one to four people, so its value is withheld from a reader without See PII (#844)
        /// rather than unknown. Never on a cached series.
        /// </summary>
        [JsonProperty("withheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? Withheld { get; set; }
    }

    /// <summary>
    /// The average shape of engagement for a group of users: how much of their score comes from
    /// frequency, from depth, and from breadth.
    ///
    /// Reported as a profile rather than a single number because two populations can average the
    /// same score with completely different shapes - frequent-but-shallow and deep-but-narrow need
    /// opposite programmes - and the overall score cannot tell them apart.
    /// </summary>
    public class AdoptionScoreProfile
    {
        [JsonProperty("label")]
        public string Label { get; set; }

        [JsonProperty("users")]
        public int Users { get; set; }

        [JsonProperty("frequencyScore")]
        public double FrequencyScore { get; set; }

        [JsonProperty("depthScore")]
        public double DepthScore { get; set; }

        [JsonProperty("breadthScore")]
        public double BreadthScore { get; set; }
    }

    /// <summary>
    /// One recommended action and how many licensed users need it.
    ///
    /// Exists so the licensed-user list can stop repeating an identical paragraph on every row of a
    /// band. The explanation is stated once, with a count next to it, which is both less noise and
    /// more information: "coach 76 people" is a plan, "coach this person" x 76 is a wall of text.
    /// </summary>
    public class AdoptionActionSummary
    {
        /// <summary>Stable code: reclaim, reengage, coach, broaden, grow, sustain, advocate.</summary>
        [JsonProperty("code")]
        public string Code { get; set; }

        /// <summary>Short display label, e.g. "Re-engage".</summary>
        [JsonProperty("label")]
        public string Label { get; set; }

        /// <summary>Why these users are in this group and what the action involves.</summary>
        [JsonProperty("description")]
        public string Description { get; set; }

        [JsonProperty("users")]
        public int Users { get; set; }

        [JsonProperty("sharePct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(Users))]
        public double SharePct { get; set; }

        /// <summary>Microsoft-published resources for the person who executes this action.</summary>
        [JsonProperty("guidanceLinks")]
        public List<AdoptionGuidanceLink> GuidanceLinks { get; set; } = new List<AdoptionGuidanceLink>();
    }

    /// <summary>One Microsoft-published resource in the versioned adoption-guidance catalogue.</summary>
    [RoundedAs(FigureKind.Exact)]
    public class AdoptionGuidanceLink
    {
        [JsonProperty("actionCode")]
        public string ActionCode { get; set; }

        /// <summary>
        /// Stable key for the resource, the same for every action it is attached to. The portal
        /// translates the title through it; <see cref="Title"/> is the English fallback.
        /// </summary>
        [JsonProperty("titleKey")]
        public string TitleKey { get; set; }

        [JsonProperty("title")]
        public string Title { get; set; }

        [JsonProperty("url")]
        public string Url { get; set; }

        [JsonProperty("expectedTitle")]
        public string ExpectedTitle { get; set; }

        [JsonProperty("audience")]
        public string Audience { get; set; }

        [JsonProperty("publisher")]
        public string Publisher { get; set; }

        [JsonProperty("catalogueVersion")]
        public string CatalogueVersion { get; set; }
    }

    /// <summary>
    /// One habit-formation bucket: how many licensed users are active on that many days a month, and
    /// what share of the licensed population that is.
    ///
    /// Separate from the engagement bands on purpose. A band folds frequency, depth and breadth into
    /// one judgement; this is the single raw question "how many days a month do they actually open
    /// it?", which is the number a sceptical reader trusts because there is no weighting in it.
    /// </summary>
    public class AdoptionHabitBucket
    {
        /// <summary>Bucket name: Infrequent, Moderate, Frequent or Daily.</summary>
        [JsonProperty("label")]
        public string Label { get; set; }

        /// <summary>Plain-English range, e.g. "6-10 active days a month".</summary>
        [JsonProperty("rangeLabel")]
        public string RangeLabel { get; set; }

        [JsonProperty("users")]
        public int Users { get; set; }

        /// <summary>Share of active licensed users in this bucket. Percentages across the buckets sum to 100.</summary>
        [JsonProperty("sharePct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(Users))]
        public double SharePct { get; set; }
    }

    /// <summary>
    /// A department plotted on the two axes that actually separate "used it" from "relies on it":
    /// how many days a month its users are active (frequency), and how many interactions they run on
    /// each of those days (intensity).
    ///
    /// A single adoption percentage cannot tell a department of daily-but-shallow users apart from a
    /// department of occasional-but-deep ones, and those two need opposite interventions.
    /// </summary>
    public class AdoptionIntensityPoint
    {
        [JsonProperty("segment")]
        public string Segment { get; set; }

        /// <summary>Licensed seats in the department - the bubble size, so a large slow department outranks a tiny one.</summary>
        [JsonProperty("licensedUsers")]
        [RoundedAs(FigureKind.OfItsList)]
        public int LicensedUsers { get; set; }

        [JsonProperty("activeUsers")]
        public int ActiveUsers { get; set; }

        /// <summary>Mean active days per active user, normalised to a month.</summary>
        [JsonProperty("activeDaysPerUser")]
        public double ActiveDaysPerUser { get; set; }

        /// <summary>Mean interactions per active day.</summary>
        [JsonProperty("actionsPerActiveDay")]
        public double ActionsPerActiveDay { get; set; }

        /// <summary>
        /// Mean engagement score across this segment's <i>active</i> users only, matching the two axes.
        ///
        /// Deliberately not the whole-department average that the "adoption by department" table shows:
        /// every other dimension of this plot describes the people who actually use Copilot, so colouring
        /// the bubble by an average that includes never-used seats would make the chart contradict its
        /// own caption - and would double-count a problem the reclaim figures already report.
        /// </summary>
        [JsonProperty("activeUserAverageScore")]
        public double ActiveUserAverageScore { get; set; }
    }

    /// <summary>A named line in a weekly chart. Same JSON shape as the Reports area's <c>ReportSeries</c>.</summary>
    public class AdoptionSeries
    {
        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("points")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<AdoptionTimePoint> Points { get; set; } = new List<AdoptionTimePoint>();
    }

    /// <summary>One bar of a categorical chart. Same JSON shape as the Reports area's <c>ReportCategory</c>.</summary>
    public class AdoptionCategory : ISnapshotFactsBreakdownRow
    {
        [JsonProperty("label")]
        public string Label { get; set; }

        [JsonProperty("value")]
        [RoundedAs(FigureKind.OfItsList)]
        public double Value { get; set; }

        /// <summary>
        /// The people behind the bar, where the chart counts something else - unlicensed use by department sums
        /// interactions. Never serialised: what a reader without See PII is given is decided on it (#844). Zero
        /// when the chart does not record it.
        /// </summary>
        [JsonIgnore]
        internal int People { get; set; }

        /// <summary>
        /// The bar's stable identity when the chart has one bar per member of an enum - the member's name,
        /// e.g. <c>NeverUsed</c> - or <c>null</c> when the label is the identity (a department, an app, an
        /// agent). <see cref="Label"/> is display text and can be reworded; this cannot.
        /// </summary>
        /// <remarks>
        /// Left out of the JSON when null, so every other chart keeps exactly the shape the SPA's chart
        /// components expect. The workbook's Snapshot facts sheet keys a breakdown's rows by it - see
        /// <see cref="SnapshotFactsBreakdownAttribute"/>.
        /// </remarks>
        [JsonProperty("key", NullValueHandling = NullValueHandling.Ignore)]
        public string Key { get; set; }

        string ISnapshotFactsBreakdownRow.BreakdownMember => Key;

        object ISnapshotFactsBreakdownRow.BreakdownValue => Value;
    }

    /// <summary>
    /// Marks a list as a breakdown with exactly one row per member of a fixed set the product defines - the
    /// engagement bands, the agent health verdicts, the kinds of work the Cowork estimate models - so the
    /// workbook's Snapshot facts sheet writes one row per member, keyed by the member's stable name
    /// (<c>bandBreakdown.Champion</c>, <c>coworkValueEstimate.activities.sendEmail</c>), as well as the
    /// list's row count.
    /// </summary>
    /// <remarks>
    /// <para>The set is named by a type: an enum, whose member NAMES are the keys, or a static class of
    /// <c>public const string</c> keys, whose VALUES are (<see cref="CoworkActivities"/>). Either way the
    /// keys come from the type, never from the rows: every member has a row in every export, blank when the
    /// list is missing or carries no row for that member, so two exports line up whatever the data says.
    /// The rows say which member they count through <see cref="ISnapshotFactsBreakdownRow"/>.</para>
    /// <para>Only for a list that always carries a row for every member, zero included, so that a missing
    /// row can only mean the list was not built. A list that leaves out its zero rows would turn a measured
    /// zero into a blank. Never for a list whose rows are tenant data - departments, apps, agents - because a
    /// key must never be derived from a value, and never keyed by a display label, which can be reworded
    /// between builds.</para>
    /// </remarks>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false)]
    public sealed class SnapshotFactsBreakdownAttribute : Attribute
    {
        public SnapshotFactsBreakdownAttribute(Type members)
        {
            Members = members;
        }

        /// <summary>The enum, or the static class of string constants, whose members key the rows.</summary>
        public Type Members { get; }
    }

    /// <summary>One row of a <see cref="SnapshotFactsBreakdownAttribute"/> breakdown.</summary>
    public interface ISnapshotFactsBreakdownRow
    {
        /// <summary>The member this row counts - an enum member's name or a key constant - or null when it is not one of them.</summary>
        string BreakdownMember { get; }

        /// <summary>The figure for that member.</summary>
        object BreakdownValue { get; }
    }

    /// <summary>
    /// One row of the accessed-resource-type breakdown: a raw <c>AccessedResources[].Type</c> value
    /// from Microsoft's Copilot audit log, how many references carried it, and what that value
    /// actually describes.
    ///
    /// The kind exists because the field is not a single taxonomy - see
    /// <see cref="CopilotResourceTypeKind"/>. Without it the chart puts a file kind, a citation and a
    /// web search on one axis and invites the reader to compare them.
    /// </summary>
    public class AdoptionResourceTypeRow
    {
        [JsonProperty("label")]
        public string Label { get; set; }

        [JsonProperty("value")]
        [RoundedAs(FigureKind.Count)]
        public double Value { get; set; }

        /// <summary>
        /// What the label describes. <see cref="CopilotResourceTypeKind.Unclassified"/> for a value
        /// this version does not recognise, which is the expected outcome for anything Microsoft adds
        /// in future.
        /// </summary>
        [JsonProperty("kind")]
        public CopilotResourceTypeKind Kind { get; set; }
    }

    /// <summary>
    /// Adoption for one slice of the organisation (a department, country, office...). Carries the raw
    /// counts as well as the percentage: "40% adopted" means something very different across 5 seats
    /// and across 500, and an executive summary that shows only the percentage invites the wrong call.
    /// </summary>
    public class AdoptionSegmentRow
    {
        [JsonProperty("segment")]
        public string Segment { get; set; }

        [JsonProperty("licensedUsers")]
        [RoundedAs(FigureKind.OfItsList)]
        public int LicensedUsers { get; set; }

        [JsonProperty("activeUsers")]
        public int ActiveUsers { get; set; }

        [JsonProperty("habitualUsers")]
        public int HabitualUsers { get; set; }

        [JsonProperty("neverUsedUsers")]
        public int NeverUsedUsers { get; set; }

        [JsonProperty("adoptionRatePct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(ActiveUsers), Over = nameof(LicensedUsers))]
        public double AdoptionRatePct { get; set; }

        [JsonProperty("averageAdoptionScore")]
        public double AverageAdoptionScore { get; set; }

        /// <summary>
        /// The segment's unlicensed people recommended for a Copilot licence, counted over every recommended
        /// candidate rather than read from the capped <see cref="CopilotAdoptionSummary.OpportunityByDepartment"/>
        /// chart. Set on the department breakdowns only.
        /// </summary>
        /// <remarks>
        /// Null - shown as a dash, never as 0 - when the count is withheld or unknown: between one and
        /// <see cref="CopilotAdoptionOptions.MinSeatsPerSegment"/> - 1 candidates, the same small-group floor as
        /// every department breakdown, or none found in a candidate list that stopped at its row cap, where
        /// the people past the cap were never scored. Zero is a measured zero.
        /// </remarks>
        [JsonProperty("recommendedCandidates")]
        public int? RecommendedCandidates { get; set; }

        /// <summary>
        /// Why <see cref="RecommendedCandidates"/> is withheld when it is not small itself: one of
        /// <see cref="SmallGroupWithheldReasons"/>, for a reader without See PII only. Left out of the JSON otherwise.
        /// </summary>
        [JsonProperty("recommendedCandidatesWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string RecommendedCandidatesWithheld { get; set; }

        /// <summary>A copy of this row, so a reader's trimmed summary never edits the cached one.</summary>
        internal AdoptionSegmentRow CloneSegment() => (AdoptionSegmentRow)MemberwiseClone();
    }

    /// <summary>
    /// Why a figure a reader without See PII would otherwise be given is withheld (#844). Stable keys, not text: the
    /// portal writes the sentence, and the workbook says it in English.
    /// </summary>
    public static class SmallGroupWithheldReasons
    {
        /// <summary>Fewer people than a reader without See PII may be given a figure about are behind it.</summary>
        public const string FewPeople = "fewPeople";

        /// <summary>
        /// Enough people are behind it, but with the total published beside it, it would give back a figure withheld for
        /// having fewer.
        /// </summary>
        public const string RevealsSmallerGroup = "revealsSmallerGroup";
    }

    /// <summary>
    /// The breakdowns <see cref="CopilotAdoptionSummary.SmallestGroupsWithheld"/> names: each withholds, for a reader
    /// without See PII, its smallest listed group from every view of it whenever it leaves a group out (#844).
    /// </summary>
    public static class CopilotAdoptionWithheldBreakdowns
    {
        /// <summary>Seat holders by department: the adoption, habit and intensity tables, the licensed side of the
        /// side-by-side table, the manager columns, time saved and Cowork rollout by department.</summary>
        public const string Departments = "departments";

        /// <summary>Seat holders by country.</summary>
        public const string Countries = "countries";

        /// <summary>The accountability roll-up, whatever it is grouped by.</summary>
        public const string Accountability = "accountability";

        /// <summary>Unlicensed Copilot Chat users by department: the unlicensed side and unlicensed use by department.</summary>
        public const string UnlicensedDepartments = "unlicensedDepartments";

        /// <summary>The side-by-side table's agent figures by department.</summary>
        public const string AgentDepartments = "agentDepartments";

        /// <summary>Agent builders by department.</summary>
        public const string BuilderDepartments = "builderDepartments";

        /// <summary>The agent estate's interactions by department.</summary>
        public const string AgentUseDepartments = "agentUseDepartments";
    }

    /// <summary>The licence estimates <see cref="CopilotAdoptionSummary.LicenceEstimatesWithheld"/> names (#844).</summary>
    public static class CopilotAdoptionWithheldEstimates
    {
        public const string Recommended = "recommended";
        public const string ChatUsers = "chatUsers";
        public const string AllCandidates = "allCandidates";
    }

    /// <summary>
    /// One accountable organisational unit: by default a direct manager's span, but configurable to
    /// department, country, office or company for tenants whose Copilot spend is owned differently.
    /// </summary>
    public class AccountabilityRollupRow : AdoptionSegmentRow
    {
        /// <summary>
        /// Stable key for product-authored empty bucket labels such as "(no manager)".
        /// <c>null</c> means <see cref="AdoptionSegmentRow.Segment"/> is tenant data and must be rendered verbatim.
        /// </summary>
        [JsonProperty("emptySegmentKey")]
        public string EmptySegmentKey { get; set; }

        [JsonProperty("reclaimableSeats")]
        public int ReclaimableSeats { get; set; }

        [JsonProperty("reclaimCertainSeats")]
        public int ReclaimCertainSeats { get; set; }

        [JsonProperty("reclaimProbableSeats")]
        public int ReclaimProbableSeats { get; set; }

        [JsonProperty("reclaimReviewSeats")]
        public int ReclaimReviewSeats { get; set; }

        [JsonProperty("reclaimExcludedUsers")]
        public int ReclaimExcludedUsers { get; set; }

        [JsonProperty("reclaimUsers")]
        public int ReclaimUsers { get; set; }

        [JsonProperty("reengageUsers")]
        public int ReengageUsers { get; set; }

        [JsonProperty("coachUsers")]
        public int CoachUsers { get; set; }

        [JsonProperty("broadenUsers")]
        public int BroadenUsers { get; set; }

        [JsonProperty("growUsers")]
        public int GrowUsers { get; set; }

        [JsonProperty("sustainUsers")]
        public int SustainUsers { get; set; }

        [JsonProperty("advocateUsers")]
        public int AdvocateUsers { get; set; }

        [JsonProperty("reviewUsers")]
        public int ReviewUsers { get; set; }

        [JsonProperty("excludedUsers")]
        public int ExcludedUsers { get; set; }

        /// <summary>
        /// Absolute number of seats with an actionable opportunity, used for sorting. Large teams with
        /// moderate gaps must outrank tiny teams with terrible percentages.
        /// </summary>
        [JsonProperty("opportunityUsers")]
        public int OpportunityUsers { get; set; }
    }

    /// <summary>
    /// Adoption for one email domain: one of the organisations that share this tenant.
    ///
    /// <para>Richer than a plain <see cref="AdoptionSegmentRow"/> because a domain is usually a whole
    /// company rather than a function within one, so the question being asked of it is different. The
    /// interesting comparison is not only "is this org using its seats" but "is it using them while
    /// also running unlicensed Copilot Chat, and does it have people who should be bought seats" - the
    /// three together say whether an acquired business needs training, more licences, or fewer.</para>
    /// <para>Three populations share a row: the seat holders, whom every figure from <see cref="LicensedUsers"/> to
    /// <see cref="CoworkPrimeCandidates"/> describes; the unlicensed Copilot Chat users; and the licence candidates. For a
    /// reader without See PII each is floored on its own (#844): a population of one to four people has its figures
    /// withheld - null, with the reason in <see cref="SeatHoldersWithheld"/>, <see cref="UnlicensedUsersWithheld"/> or
    /// <see cref="LicenceCandidatesWithheld"/> - however many people the others hold. Not an
    /// <see cref="AdoptionSegmentRow"/> for that reason: its figures can be withheld, and a segment row's cannot.</para>
    /// </summary>
    public class AdoptionDomainRow
    {
        [JsonProperty("segment")]
        public string Segment { get; set; }

        /// <summary>Copilot seat holders on this domain. Null when the seat holders' figures are withheld.</summary>
        [JsonProperty("licensedUsers")]
        [RoundedAs(FigureKind.OfItsList)]
        public int? LicensedUsers { get; set; }

        [JsonProperty("activeUsers")]
        public int? ActiveUsers { get; set; }

        [JsonProperty("habitualUsers")]
        public int? HabitualUsers { get; set; }

        [JsonProperty("neverUsedUsers")]
        public int? NeverUsedUsers { get; set; }

        [JsonProperty("adoptionRatePct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(ActiveUsers), Over = nameof(LicensedUsers))]
        public double? AdoptionRatePct { get; set; }

        [JsonProperty("averageAdoptionScore")]
        public double? AverageAdoptionScore { get; set; }

        /// <summary>
        /// Copilot seats in this domain that look reclaimable, on the same confidence tiering the
        /// headline reclaim figure uses.
        /// </summary>
        [JsonProperty("reclaimableSeats")]
        public int? ReclaimableSeats { get; set; }

        /// <summary>
        /// Audit interactions per licensed user, normalised to a month so the column does not change
        /// meaning with the reporting period. Report-sourced rows are excluded from the numerator for
        /// the same reason they are everywhere else: Microsoft prompt counts and audit interactions are
        /// different units.
        /// </summary>
        [JsonProperty("interactionsPerLicensedUser")]
        public double? InteractionsPerLicensedUser { get; set; }

        /// <summary>People in this domain using Copilot Chat in the window with no seat assigned.</summary>
        [JsonProperty("unlicensedActiveUsers")]
        public int? UnlicensedActiveUsers { get; set; }

        /// <summary>People in this domain the licence-opportunity ranking recommends buying a seat for.</summary>
        [JsonProperty("recommendedForLicence")]
        public int? RecommendedForLicence { get; set; }

        /// <summary>
        /// Seat holders in this domain scored as prime Cowork candidates. Zero on a tenant whose Cowork
        /// readiness analysis did not run, which is why the panel reads
        /// <see cref="CopilotAdoptionSummary.CoworkReadinessAvailable"/> before showing the column.
        /// </summary>
        [JsonProperty("coworkPrimeCandidates")]
        public int? CoworkPrimeCandidates { get; set; }

        /// <summary>Why this domain's Cowork prime-candidate count is withheld; uses the same reason values as <see cref="SeatHoldersWithheld"/>.</summary>
        [JsonProperty("coworkPrimeCandidatesWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string CoworkPrimeCandidatesWithheld { get; set; }

        /// <summary>
        /// True when the seats in this domain belong to external guests rather than to members of the
        /// tenant. Worth flagging because it changes what the row means: a guest domain is a partner
        /// being collaborated with, not a part of the business that can be sent on a training course.
        /// </summary>
        [JsonProperty("external")]
        public bool External { get; set; }

        /// <summary>
        /// Why the seat holders' figures - <see cref="LicensedUsers"/> to <see cref="InteractionsPerLicensedUser"/> - are withheld:
        /// one of <see cref="SmallGroupWithheldReasons"/>. Set for a reader without See PII only, and left out of the JSON
        /// when they are shown.
        /// </summary>
        [JsonProperty("seatHoldersWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string SeatHoldersWithheld { get; set; }

        /// <summary>Why <see cref="UnlicensedActiveUsers"/> is withheld, as <see cref="SeatHoldersWithheld"/>.</summary>
        [JsonProperty("unlicensedUsersWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string UnlicensedUsersWithheld { get; set; }

        /// <summary>Why <see cref="RecommendedForLicence"/> is withheld, as <see cref="SeatHoldersWithheld"/>.</summary>
        [JsonProperty("licenceCandidatesWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string LicenceCandidatesWithheld { get; set; }

        /// <summary>The fewest people a figure on this row may describe, when any of them is withheld.</summary>
        [JsonProperty("minimumPeople", NullValueHandling = NullValueHandling.Ignore)]
        public int? MinimumPeople { get; set; }

        /// <summary>A copy, so a reader's trimmed summary never edits the cached row.</summary>
        internal AdoptionDomainRow Clone() => (AdoptionDomainRow)MemberwiseClone();
    }

    /// <summary>Which underlying imports actually supplied data, so no headline number is silently wrong.</summary>
    [RoundedAs(FigureKind.Exact)]
    public class AdoptionDataSources
    {
        /// <summary>The Copilot audit-log import (<c>copilot_chats</c>) is enabled and has data.</summary>
        [JsonProperty("auditAvailable")]
        public bool AuditAvailable { get; set; }

        /// <summary>
        /// Earliest retained Copilot interaction, reused from the agent-growth source check.
        /// An observed boundary, not proof that every intervening day was imported.
        /// </summary>
        [JsonProperty("auditHistoryStartUtc")]
        public DateTime? AuditHistoryStartUtc { get; set; }

        /// <summary>Microsoft's own per-user Copilot usage report has been imported.</summary>
        [JsonProperty("copilotUsageReportAvailable")]
        public bool CopilotUsageReportAvailable { get; set; }

        /// <summary>All four workload reports have durable complete outcomes for the assessed daily window.</summary>
        [JsonProperty("m365UsageReportsAvailable")]
        public bool M365UsageReportsAvailable { get; set; }

        [JsonProperty("workloadCoverage")]
        public List<Common.Entities.State.UsageReportCoverage> WorkloadCoverage { get; set; }
            = new List<Common.Entities.State.UsageReportCoverage>();

        /// <summary>User metadata (departments, managers, licences) has been imported.</summary>
        [JsonProperty("userMetadataAvailable")]
        public bool UserMetadataAvailable { get; set; }

        /// <summary>The report snapshot date the per-user Copilot figures came from.</summary>
        [JsonProperty("copilotUsageReportDate")]
        public DateTime? CopilotUsageReportDate { get; set; }

        /// <summary>
        /// Which Graph report period (7 / 28 / 90 / 180) the snapshot above was read from; 0 when the
        /// imported rows predate the period being recorded. Pinned because the usage-report table holds one
        /// row per (date, user, period), so a date-only snapshot duplicates every user.
        /// </summary>
        [JsonProperty("copilotUsageReportPeriodDays")]
        public int CopilotUsageReportPeriodDays { get; set; }

        /// <summary>
        /// The settled cutoff assessed for daily workload reports. This bounds workload queries;
        /// it is not a MAX fact date or a claim that data exists. See WorkloadCoverage for evidence.
        /// </summary>
        [JsonProperty("m365UsageReportDate")]
        public DateTime? M365UsageReportDate { get; set; }

        /// <summary>
        /// True when the tenant has "concealed user information" switched on, so Microsoft's per-user
        /// report is unusable. Audit-derived figures are unaffected, which is worth saying out loud
        /// because the two sources otherwise appear to contradict each other.
        /// </summary>
        [JsonProperty("copilotUsageReportObfuscated")]
        public bool CopilotUsageReportObfuscated { get; set; }

        internal AdoptionDataSources CopyForRetry() => (AdoptionDataSources)MemberwiseClone();
    }

    /// <summary>The executive view: headline numbers, the adoption funnel and the breakdown charts.</summary>
    public class CopilotAdoptionSummary : IPeriodRounded, IRoundedByContent, IWordedFromFigures
    {
        /// <summary>
        /// True when the figures are rounded: the reader has no See PII permission, and the period is not the default one
        /// (<see cref="ForReaderWithoutSeePii"/>).
        /// </summary>
        [JsonProperty("rounded", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool Rounded { get; set; }

        /// <summary>
        /// The seats held are the same in every period that ends today, so they say nothing about the days between two of them.
        /// Over a date range they are the seats held then, and a change of one is one person's.
        /// </summary>
        FigureKind IRoundedByContent.FigureKind => Options?.UsesExplicitDates == true ? FigureKind.People : FigureKind.Exact;

        void IWordedFromFigures.WordAgain(object exact) => CopilotAdoptionRoundedText.Apply(this, (CopilotAdoptionSummary)exact);

        internal CopilotAdoptionSummary CopyForRetry()
        {
            var copy = (CopilotAdoptionSummary)MemberwiseClone();
            copy.DataSources = DataSources.CopyForRetry();
            copy.SeatLicenceTypes = SeatLicenceTypes.Select(seat => seat.Clone()).ToList();
            copy.Agents = Agents.CopyForRetry();
            copy.Unlicensed = Unlicensed.ShallowCopy();
            copy.CoworkCreditPosition = CoworkCreditPosition.CopyForRetry();
            copy.Warnings = new List<string>(Warnings);
            copy.WarningDetails = WarningDetails.Select(detail => detail.Clone()).ToList();
            copy.IncompleteReasons = new List<string>(IncompleteReasons);
            copy.Diagnostics = new CopilotAdoptionDiagnostics();
            foreach (var step in Diagnostics.Steps)
                copy.Diagnostics.Record(step.Step, step.DurationMs, step.Failed);
            return copy;
        }

        /// <summary>
        /// This summary without the parts that name a person, for a reader who does not hold the portal's
        /// See PII permission (#661), and without a figure about fewer people than such a reader may be given (#844).
        /// Never modifies this instance.
        /// </summary>
        /// <remarks>
        /// <para>A copy rather than an edit because summaries are cached and shared: the analysis coordinator
        /// hands the same instance to every reader of a period for ten minutes, and the next one may hold
        /// the permission. The copy is shallow on purpose - only the collections it replaces differ.</para>
        /// <para>Two parts can name someone. The heaviest agent users (<see cref="TopAgentUsers"/>) always
        /// do. The accountability roll-up does only when it is grouped by direct manager: each row is then
        /// labelled with a manager's sign-in name and describes that manager's team. Grouped by department,
        /// country, office or company it is an aggregate like every other breakdown here, all of which
        /// <see cref="CopilotAdoptionOptions.MinSeatsPerSegment"/> already keeps too large to single anyone
        /// out.</para>
        /// <para>One table is not a breakdown that option governs: the licence types (<see cref="SeatLicenceTypes"/>).
        /// A Copilot seat held by one to four people would say how many of those few left their seat unused, so its idle
        /// count is withheld, with the one that would give it back (<see cref="LicenceTypeClassification.WithoutSmallSeatIdleCounts"/>).</para>
        /// <para>And rows published beside a total are held so that the total less the rows shown never gives back a
        /// withheld one (<see cref="CopilotAdoptionSmallGroups"/>). The department, country and accountability breakdowns,
        /// the unlicensed side, the agent figures and the agent builders each withhold their smallest listed group from
        /// every view of them whenever they leave a group out; then the email-domain table, each of whose populations is
        /// floored on its own; the departments' licence-candidate counts beside the tenant's recommended candidates; and
        /// the departments' manager figures beside the whole population's - each read from the rows the breakdowns left.
        /// Cowork audit and readiness figures, including their legacy estimates, are withheld together when a Cowork cohort
        /// or one of its complements would be smaller than five.</para>
        /// <para>Before any of that, a population that is itself one to four people - the active seat holders, the unlicensed
        /// users, the people behind a week of a trend, a licence estimate or the agents - leaves only its head count
        /// (<see cref="CopilotAdoptionSmallGroups.WithholdSmallPopulations"/>); and an agent that few people used keeps its name
        /// and verdict but none of its figures (<see cref="CopilotAdoptionSmallGroups.WithholdAgentsOfFewPeople"/>).
        /// When nothing applies the summary is returned as it is.</para>
        /// </remarks>
        public CopilotAdoptionSummary WithoutIndividualData()
        {
            var minPeople = CopilotInvestment.SmallPopulations.MinPeopleWithoutSeePii;
            var reader = WithoutNamedLists();
            var copied = !ReferenceEquals(reader, this);
            CopilotAdoptionSummary Writable()
            {
                if (!copied)
                {
                    reader = (CopilotAdoptionSummary)MemberwiseClone();
                    copied = true;
                }

                return reader;
            }

            // The whole population first: with one to four people behind it there is no breakdown left to floor.
            CopilotAdoptionSmallGroups.WithholdSmallPopulations(reader, Writable, minPeople);

            // Then these, because they decide which department rows the floors below are read from.
            CopilotAdoptionSmallGroups.WithholdSmallestListedGroups(reader, Writable, minPeople);
            CopilotAdoptionSmallGroups.WithholdAgentsOfFewPeople(reader, Writable, minPeople);
            CopilotAdoptionSmallGroups.WithholdCoworkOpportunity(reader, Writable, minPeople);

            if (reader.Concentration.Any(band => band.Users < minPeople))
            {
                var copy = Writable();
                copy.Concentration = new List<AdoptionConcentrationBand>();
                copy.ConcentrationWithheld = true;
            }

            var timeSaved = reader.SeatHolderTimeSavedEstimate;
            if (timeSaved != null && CopilotInvestment.SmallPopulations.IsSmall(timeSaved.CohortUsers, minPeople))
            {
                var copy = Writable();
                copy.SeatHolderTimeSavedEstimate = null;
                copy.SeatHolderTimeSavedWithheld = true;
            }
            else if (timeSaved?.ByBand?.Any(band => CopilotInvestment.SmallPopulations.IsSmall(band.CohortUsers, minPeople)) == true)
            {
                // The total less the other bands would give back the withheld band.
                var estimate = timeSaved.ShallowCopy();
                estimate.ByBand = new List<SeatHolderTimeSavedSegment>();
                estimate.BandBreakdownWithheld = true;
                Writable().SeatHolderTimeSavedEstimate = estimate;
            }

            CopilotAdoptionSmallGroups.WithholdFewContributors(reader, Writable, minPeople);

            var meetingWorkload = reader.MeetingWorkload?.WithoutSmallGroups(minPeople);
            if (!ReferenceEquals(meetingWorkload, reader.MeetingWorkload)) Writable().MeetingWorkload = meetingWorkload;

            var seats = LicenceTypeClassification.WithoutSmallSeatIdleCounts(reader.SeatLicenceTypes, minPeople);
            if (!ReferenceEquals(seats, reader.SeatLicenceTypes)) Writable().SeatLicenceTypes = seats;

            var domains = CopilotAdoptionSmallGroups.EmailDomainsWithoutSmallPopulations(reader, minPeople);
            if (!ReferenceEquals(domains, reader.EmailDomains)) Writable().EmailDomains = domains;

            var managers = CopilotAdoptionSmallGroups.ManagerDepartmentsWithoutComplements(reader, minPeople);
            if (!ReferenceEquals(managers, reader.ManagerModellingByDepartment)) Writable().ManagerModellingByDepartment = managers;

            if (CopilotAdoptionSmallGroups.CandidateCountsWithoutComplements(
                    reader, minPeople, out var adoptionByDepartment, out var habitByDepartment, out var opportunityByDepartment))
            {
                var copy = Writable();
                if ((opportunityByDepartment?.Count ?? 0) != (copy.OpportunityByDepartment?.Count ?? 0))
                {
                    copy.OpportunityByDepartmentWithheld = SmallGroupWithheldReasons.RevealsSmallerGroup;
                }

                copy.AdoptionByDepartment = adoptionByDepartment;
                copy.HabitByDepartment = habitByDepartment;
                copy.OpportunityByDepartment = opportunityByDepartment;
            }

            return reader;
        }

        /// <summary>
        /// This summary for a reader without See PII: <see cref="WithoutIndividualData"/>, and with rounded figures unless it is
        /// of the default period (<see cref="PeriodRounding"/>). The page and the workbook are both made from it.
        /// </summary>
        public CopilotAdoptionSummary ForReaderWithoutSeePii()
        {
            return PeriodRounding.ForPeriod(WithoutIndividualData(), IsDefaultPeriod);
        }

        [JsonIgnore]
        internal bool IsDefaultPeriod =>
            WindowDays == CopilotAdoptionOptions.Default.WindowDays && Options?.UsesExplicitDates != true;

        /// <summary>
        /// This summary without the lists that name a person - the manager roll-up and the heaviest agent users - on a
        /// copy, or this instance when neither does. What a period that does not end today hides from every reader; the
        /// figures stay, so a reader with See PII is given them as they are.
        /// </summary>
        internal CopilotAdoptionSummary WithoutNamedLists()
        {
            var rollupNamesManagers = string.Equals(
                CopilotAdoptionService.NormaliseAccountabilityDimension(AccountabilityDimension),
                CopilotAdoptionAccountabilityDimensions.DirectManager,
                StringComparison.Ordinal);
            var namesAgentUsers = TopAgentUsers != null && TopAgentUsers.Count > 0;
            if (!rollupNamesManagers && !namesAgentUsers)
            {
                return this;
            }

            var copy = (CopilotAdoptionSummary)MemberwiseClone();
            if (rollupNamesManagers) copy.AccountabilityRollup = new List<AccountabilityRollupRow>();
            if (namesAgentUsers) copy.TopAgentUsers = new List<AgentUserRow>();
            return copy;
        }

        public CopilotAdoptionSummary WithoutPastRangeNamedLists()
        {
            return Options?.UsesExplicitDates == true ? WithoutNamedLists() : this;
        }

        /// <summary>
        /// A copy of this summary carrying the leadership comparison (#654). Never modifies this instance: the
        /// summary is cached and shared between readers, and the comparison depends on state outside the analysis
        /// (the configured group and its last refresh).
        /// </summary>
        public CopilotAdoptionSummary WithLeadershipComparison(LeadershipCohort.LeadershipAdoptionComparison comparison)
        {
            var copy = (CopilotAdoptionSummary)MemberwiseClone();
            copy.LeadershipComparison = comparison;
            return copy;
        }

        /// <summary>
        /// How the administrator-configured leadership group's adoption compares with the tenant's (#654). Aggregates
        /// only, suppressed below a fixed minimum, and never part of the cached analysis: attached per response by
        /// <see cref="WithLeadershipComparison"/>. Null on a cached summary.
        /// </summary>
        [JsonProperty("leadershipComparison")]
        [RoundedAs(FigureKind.OfItsList)]
        public LeadershipCohort.LeadershipAdoptionComparison LeadershipComparison { get; set; }

        [JsonProperty("generatedUtc")]
        public DateTime GeneratedUtc { get; set; }

        [JsonProperty("windowDays")]
        public int WindowDays { get; set; }

        [JsonProperty("fromUtc")]
        public DateTime FromUtc { get; set; }

        [JsonProperty("toUtc")]
        public DateTime ToUtc { get; set; }

        [JsonProperty("dataSources")]
        public AdoptionDataSources DataSources { get; set; } = new AdoptionDataSources();

        [JsonProperty("guidanceCatalogueVersion")]
        public string GuidanceCatalogueVersion { get; set; } = CopilotAdoptionGuidanceCatalogue.Version;

        [JsonProperty("guidanceLinks")]
        public List<AdoptionGuidanceLink> GuidanceLinks { get; set; } = CopilotAdoptionGuidanceCatalogue.All.ToList();

        /// <summary>Which licence types were counted as Copilot seats, so the population is auditable.</summary>
        [JsonProperty("seatLicenceTypes")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<LicenceTypeClassification> SeatLicenceTypes { get; set; } = new List<LicenceTypeClassification>();

        #region Headline figures

        /// <summary>
        /// Users holding at least one Microsoft 365 Copilot seat. The true seat count, never capped.
        /// </summary>
        [JsonProperty("licensedUsers")]
        [RoundedAs(FigureKind.OfItsList)]
        public int LicensedUsers { get; set; }

        /// <summary>
        /// Licensed users this analysis actually scored, and the denominator of every rate below.
        ///
        /// Normally identical to <see cref="LicensedUsers"/>. It is lower only when the detail query
        /// hit <see cref="CopilotAdoptionOptions.MaxLicensedUsersScored"/>, and in that case every
        /// percentage here describes the scored subset rather than the whole tenant.
        ///
        /// Kept as its own field rather than dividing by the seat count, because doing the latter is
        /// arithmetically wrong the moment the cap bites: a 200,000-seat tenant scored 50,000 users
        /// deep can never report an adoption rate above 25%, however healthy adoption actually is, and
        /// the funnel would open with a 75% drop that is pure measurement artefact.
        /// </summary>
        [JsonProperty("scoredUsers")]
        [RoundedAs(FigureKind.OfItsList)]
        public int ScoredUsers { get; set; }

        /// <summary>Licensed users with at least one Copilot interaction inside the window.</summary>
        [JsonProperty("activeUsers")]
        public int ActiveUsers { get; set; }

        /// <summary>Licensed users with no recorded Copilot activity at all in the history window.</summary>
        [JsonProperty("neverUsedUsers")]
        public int NeverUsedUsers { get; set; }

        /// <summary>Licensed users who used Copilot before the window but not inside it.</summary>
        [JsonProperty("dormantUsers")]
        public int DormantUsers { get; set; }

        /// <summary>Active licensed users as a percentage of all licensed users.</summary>
        [JsonProperty("adoptionRatePct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(ActiveUsers), Over = nameof(ScoredUsers))]
        public double AdoptionRatePct { get; set; }

        /// <summary>Licensed users whose engagement is Established or Champion - i.e. Copilot is a habit.</summary>
        [JsonProperty("habitualUsers")]
        public int? HabitualUsers { get; set; }

        [JsonProperty("habitRatePct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(HabitualUsers), Over = nameof(ScoredUsers))]
        public double? HabitRatePct { get; set; }

        /// <summary>
        /// True when one to four seat holders used Copilot in the period, so a reader without See PII is given only how many
        /// seat holders there are and how many used it: every figure about what those few did is withheld (#844), and an empty
        /// breakdown means withheld, not nothing. Never on a cached summary.
        /// </summary>
        [JsonProperty("licensedActivityWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? LicensedActivityWithheld { get; set; }

        /// <summary>
        /// The same for the interaction totals alone, when the seat holders the audit log saw are one to four people although
        /// Microsoft's usage report saw more.
        /// </summary>
        [JsonProperty("interactionTotalsWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? InteractionTotalsWithheld { get; set; }

        /// <summary>
        /// Active seat holders scored from the audit log: the people behind <see cref="TotalInteractions"/> and
        /// <see cref="UsageByApp"/>. Never serialised: what a reader without See PII is given is decided on it.
        /// </summary>
        [JsonIgnore]
        internal int AuditActiveUsers { get; set; }

        /// <summary>
        /// Seats held by users who did nothing in the window: the directly actionable number. These are
        /// candidates for reassignment to the people on the opportunity list, or for a targeted
        /// enablement push before the next renewal.
        /// </summary>
        [JsonProperty("reclaimableSeats")]
        public int ReclaimableSeats { get; set; }

        /// <summary>Disabled accounts that still hold a Copilot seat. This is the zero-risk reclaim KPI.</summary>
        [JsonProperty("disabledLicensedUsers")]
        [RoundedAs(FigureKind.OfItsList)]
        public int DisabledLicensedUsers { get; set; }

        /// <summary>Purchased-vs-assigned Copilot seat inventory. Purchased is null when Graph subscribedSkUs was unavailable.</summary>
        [JsonProperty("purchasedCopilotSeats")]
        [RoundedAs(FigureKind.Exact)]
        public int? PurchasedCopilotSeats { get; set; }

        [JsonProperty("unassignedCopilotSeats")]
        [RoundedAs(FigureKind.OfItsList)]
        public int? UnassignedCopilotSeats { get; set; }

        [JsonProperty("subscribedSkusAvailable")]
        public bool SubscribedSkusAvailable { get; set; }

        [JsonProperty("reclaimCertainSeats")]
        public int ReclaimCertainSeats { get; set; }

        [JsonProperty("reclaimProbableSeats")]
        public int ReclaimProbableSeats { get; set; }

        [JsonProperty("reclaimReviewSeats")]
        public int ReclaimReviewSeats { get; set; }

        [JsonProperty("reclaimExcludedUsers")]
        public int ReclaimExcludedUsers { get; set; }

        [JsonProperty("expiredReclaimExclusions")]
        [RoundedAs(FigureKind.Exact)]
        public int ExpiredReclaimExclusions { get; set; }

        [JsonProperty("tooNewToJudgeUsers")]
        public int TooNewToJudgeUsers { get; set; }

        [JsonProperty("reclaimCaveat")]
        public string ReclaimCaveat { get; set; }

        [JsonProperty("reclaimCaveatKey")]
        public string ReclaimCaveatKey { get; set; }

        /// <summary>Mean engagement score across all licensed users, including the ones scoring zero.</summary>
        [JsonProperty("averageAdoptionScore")]
        public double? AverageAdoptionScore { get; set; }

        /// <summary>Median engagement score - reported alongside the mean because a few Champions skew the mean upwards.</summary>
        [JsonProperty("medianAdoptionScore")]
        public double? MedianAdoptionScore { get; set; }

        [JsonProperty("totalInteractions")]
        public long? TotalInteractions { get; set; }

        /// <summary>
        /// Licensed users whose engagement row was scored from Microsoft's per-user usage report rather
        /// than from this product's Copilot audit import.
        /// </summary>
        /// <remarks>
        /// The fallback is deliberately preserved because it stops a partial or lagging audit import from
        /// putting active people on a reclaim list. It is nevertheless a different measurement source:
        /// Microsoft's report supplies prompt counts over its own D7/D28/D90/D180 window, so any
        /// interaction-volume aggregate must say how much of the scored population was not eligible for
        /// the audit-interaction totals.
        /// </remarks>
        [JsonProperty("usageReportSourcedUsers")]
        public int UsageReportSourcedUsers { get; set; }

        /// <summary>Share of scored licensed users whose engagement came from Microsoft's usage report.</summary>
        [JsonProperty("usageReportSourcedUserPct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(UsageReportSourcedUsers), Over = nameof(ScoredUsers))]
        public double UsageReportSourcedUserPct { get; set; }

        /// <summary>
        /// True when report-sourced rows used a Microsoft report period that does not match the selected
        /// analysis window, so those rows are deliberately excluded from reclaimable-seat totals.
        /// </summary>
        [JsonProperty("usageReportWindowMismatch")]
        public bool UsageReportWindowMismatch { get; set; }

        /// <summary>
        /// Seats held back from <see cref="ReclaimableSeats"/> because they were scored from Microsoft's
        /// report over a window that does not match the one selected.
        /// </summary>
        /// <remarks>
        /// Published so the arithmetic still reconciles on screen. Without it
        /// <c>ReclaimableSeats != NeverUsedUsers + DormantUsers</c> whenever the windows disagree, and a
        /// reader who adds up the band breakdown finds a gap that nothing on the page accounts for.
        /// A figure that does not tie out is exactly the kind of thing that loses an argument in a
        /// licence negotiation, however defensible the reason behind it.
        /// </remarks>
        [JsonProperty("reclaimSeatsHeldBackForWindowMismatch")]
        public int ReclaimSeatsHeldBackForWindowMismatch { get; set; }

        /// <summary>
        /// Idle seats (never used or dormant) that the confidence tiers deliberately keep out of
        /// <see cref="ReclaimableSeats"/> because a human has to look at them first - dormant users,
        /// users still inside the grace period, users with no tenure or account-state evidence, and
        /// users an administrator has explicitly excluded.
        /// </summary>
        /// <remarks>
        /// Published alongside <see cref="ReclaimSeatsHeldBackForWindowMismatch"/> so the whole
        /// arithmetic ties out on screen:
        /// <c>NeverUsedUsers + DormantUsers + ReclaimSeatsFromActiveBands ==
        /// ReclaimableSeats + ReclaimSeatsHeldBackForWindowMismatch + ReclaimSeatsHeldBackForReview
        /// + ReclaimSeatsNoLongerHeld</c>.
        /// </remarks>
        [JsonProperty("reclaimSeatsHeldBackForReview")]
        public int ReclaimSeatsHeldBackForReview { get; set; }

        /// <summary>
        /// Idle historical seat holders that no longer hold a Copilot seat today. They remain in the
        /// historical band breakdown, but there is no current seat to reclaim or review.
        /// </summary>
        [JsonProperty("reclaimSeatsNoLongerHeld")]
        public int ReclaimSeatsNoLongerHeld { get; set; }

        /// <summary>
        /// Reclaimable seats whose engagement band is better than dormant - in practice, disabled
        /// accounts that were still active right up to the day they were disabled.
        /// </summary>
        /// <remarks>
        /// They are the most certain reclaims there are, and they are <i>not</i> part of
        /// <c>NeverUsedUsers + DormantUsers</c>. Published so a reader adding up the band breakdown can
        /// account for the difference rather than finding an unexplained gap.
        /// </remarks>
        [JsonProperty("reclaimSeatsFromActiveBands")]
        public int ReclaimSeatsFromActiveBands { get; set; }

        #endregion

        #region Microsoft's own tenant figures (#642)

        // Microsoft's figures exactly as its Microsoft 365 Copilot usage report states them, read from the
        // user-count summary the usage-report import already stores (copilot_user_count_log). They answer a
        // different question from every audit-derived figure above, in a different unit, over licensed users
        // only, so they are published beside those figures and NEVER added to them (#534). Each is null - never
        // zero - when the tenant only received version 1 of the report, when no summary has been imported, or
        // in a view narrowed to part of the tenant (they are tenant totals and cannot be narrowed). See
        // CopilotAdoptionSql.MicrosoftReportFiguresSql for which report is read and why.

        /// <summary>
        /// The report date of Microsoft's summary these figures come from: the last day of its report period.
        /// Null when none has been imported.
        /// </summary>
        [JsonProperty("microsoftReportDate")]
        [RoundedAs(FigureKind.Exact)]
        public DateTime? MicrosoftReportDate { get; set; }

        /// <summary>
        /// The length of that report's period in days, as Microsoft stated it: 28 for version 2 of the report,
        /// 30 when the tenant only received version 1. Published because the two are not interchangeable - a
        /// 30-day figure is never a 28-day one.
        /// </summary>
        [JsonProperty("microsoftReportPeriodDays")]
        [RoundedAs(FigureKind.Exact)]
        public int? MicrosoftReportPeriodDays { get; set; }

        /// <summary>
        /// The report schema version ("v1" / "v2") the import recorded for that report, so a blank figure can
        /// be traced to the version that did not carry it. Null when the import log has no record of it.
        /// </summary>
        [JsonProperty("microsoftReportVersion")]
        public string MicrosoftReportVersion { get; set; }

        /// <summary>
        /// Microsoft's "Total prompts submitted" for the tenant over the report period - in Microsoft's words, the
        /// prompts users sent to Microsoft Copilot Chat. Licensed users only, and not limited to agents. Null when
        /// the report did not carry it (version 1).
        /// </summary>
        [JsonProperty("microsoftReportPromptsSubmitted")]
        public long? MicrosoftReportPromptsSubmitted { get; set; }

        /// <summary>
        /// Microsoft's "Average prompts submitted" - the mean per active user, as Microsoft defines active, over
        /// the same period. Null when the report did not carry it (version 1).
        /// </summary>
        [JsonProperty("microsoftReportAveragePromptsPerActiveUser")]
        public double? MicrosoftReportAveragePromptsPerActiveUser { get; set; }

        #endregion

        #region Cowork

        // Every Cowork figure here comes from the Copilot audit log, and counts interactions, never tasks.
        // Microsoft reports Cowork tasks in its Cowork usage report, which it publishes in the Microsoft 365
        // admin centre (Copilot > Cowork > Usage) and not through Microsoft Graph; this product does not
        // import it (#692).

        /// <summary>
        /// Licensed users with at least one Cowork interaction in the Copilot audit log inside the window.
        /// The same people as <see cref="CoworkAuditUsers"/>.
        /// </summary>
        [JsonProperty("coworkUsers")]
        public int? CoworkUsers { get; set; }

        [JsonProperty("coworkAdoptionPct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(CoworkUsers), Over = nameof(CoworkEligibleUsers))]
        public double? CoworkAdoptionPct { get; set; }

        [JsonProperty("coworkEligibilityKnown")]
        public bool CoworkEligibilityKnown { get; set; }

        [JsonProperty("coworkEligibleUsers")]
        public int? CoworkEligibleUsers { get; set; }

        /// <summary>Licensed users with at least one Cowork interaction in the Copilot audit log.</summary>
        [JsonProperty("coworkAuditUsers")]
        public int? CoworkAuditUsers { get; set; }

        /// <summary>Cowork interactions by licensed users in the window, from the Copilot audit log.</summary>
        [JsonProperty("coworkInteractions")]
        public long? CoworkInteractions { get; set; }

        /// <summary>
        /// False when nothing in the data identifies Cowork at all - which on a tenant that has not
        /// been enabled for it is the correct and expected answer, and must not be shown as "0% adoption".
        /// </summary>
        [JsonProperty("coworkDetected")]
        public bool CoworkDetected { get; set; }

        #endregion

        #region Cowork readiness (the Cowork tab)

        /// <summary>
        /// True when the Cowork readiness analysis ran and produced rows. False on a tenant with no Copilot
        /// seats, or where the step failed - in which case the tab must say so rather than render an empty
        /// quadrant that reads as "nobody is a candidate".
        /// </summary>
        [JsonProperty("coworkReadinessAvailable")]
        public bool CoworkReadinessAvailable { get; set; }

        /// <summary>True when the readiness figures were withheld to protect a group smaller than five.</summary>
        [JsonProperty("coworkReadinessWithheld")]
        public bool CoworkReadinessWithheld { get; set; }

        /// <summary>Seat holders scored for Cowork readiness.</summary>
        [JsonProperty("coworkScoredUsers")]
        [RoundedAs(FigureKind.OfItsList)]
        public int? CoworkScoredUsers { get; set; }

        /// <summary>Seat holders using Cowork on enough separate days to count as regular use.</summary>
        [JsonProperty("coworkEstablishedUsers")]
        public int? CoworkEstablishedUsers { get; set; }

        /// <summary>Seat holders who have used Cowork but not yet regularly.</summary>
        [JsonProperty("coworkTriallingUsers")]
        public int? CoworkTriallingUsers { get; set; }

        /// <summary>
        /// The headline number: fluent Copilot users carrying a heavy coordination load who are not yet
        /// using Cowork. This is the population a rollout should target first.
        /// </summary>
        [JsonProperty("coworkPrimeCandidates")]
        public int? CoworkPrimeCandidates { get; set; }

        /// <summary>Users with the workload for Cowork but not yet the Copilot habit to delegate to it.</summary>
        [JsonProperty("coworkBuildFluencyFirst")]
        [RoundedAs(FigureKind.People)]
        public int? CoworkBuildFluencyFirst { get; set; }

        /// <summary>
        /// Everyone who should be in the Cowork spending policy: the prime candidates plus everyone already
        /// using Cowork. Deliberately includes current users - a policy scoped from candidates alone would
        /// revoke access from the people already proving the capability works.
        /// </summary>
        [JsonProperty("coworkRecommendedForPolicy")]
        [RoundedAs(FigureKind.People)]
        public int? CoworkRecommendedForPolicy { get; set; }

        /// <summary>Mean coordination load across scored seat holders.</summary>
        [JsonProperty("coworkAverageCoordinationLoad")]
        [RoundedAs(FigureKind.Percentage)]
        public double? CoworkAverageCoordinationLoad { get; set; }

        /// <summary>Mean Copilot fluency across scored seat holders.</summary>
        [JsonProperty("coworkAverageFluency")]
        [RoundedAs(FigureKind.Percentage)]
        public double? CoworkAverageFluency { get; set; }

        /// <summary>Every Cowork tier with its population, in report order.</summary>
        [JsonProperty("coworkTiers")]
        public List<CoworkTierSummary> CoworkTiers { get; set; } = new List<CoworkTierSummary>();

        /// <summary>Departments plotted on the readiness quadrant.</summary>
        [JsonProperty("coworkQuadrant")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<CoworkQuadrantPoint> CoworkQuadrant { get; set; } = new List<CoworkQuadrantPoint>();

        /// <summary>Departments ranked for rollout sequencing.</summary>
        [JsonProperty("coworkByDepartment")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<CoworkSegmentRow> CoworkByDepartment { get; set; } = new List<CoworkSegmentRow>();

        /// <summary>The tenant's Copilot Studio capacity snapshot, separate from Cowork billing.</summary>
        [JsonProperty("coworkCreditPosition")]
        public CoworkCreditPosition CoworkCreditPosition { get; set; } = new CoworkCreditPosition();

        /// <summary>
        /// Additional potential over Copilot alone for recommended prime candidates with no Cowork use
        /// observed in the reporting window. Null when the observation split cannot be supported.
        /// </summary>
        [JsonProperty("coworkNewAdoptionEstimate")]
        public CoworkValueEstimate CoworkNewAdoptionEstimate { get; set; }

        /// <summary>
        /// The broader scenario over assessed seat holders with no observed Cowork use, excluding
        /// known-disabled accounts. Includes people who are not ready; never includes existing users.
        /// </summary>
        [JsonProperty("coworkNonUserCeilingEstimate")]
        public CoworkValueEstimate CoworkNonUserCeilingEstimate { get; set; }

        /// <summary>A stable reason key, not display text. Null when the split is available.</summary>
        [JsonProperty("coworkAdoptionUnavailableReason")]
        public string CoworkAdoptionUnavailableReason { get; set; } = "notAssessed";

        [JsonProperty("coworkNewAdoptionWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string CoworkNewAdoptionWithheld { get; set; }

        [JsonProperty("coworkNonUserCeilingWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string CoworkNonUserCeilingWithheld { get; set; }

        [JsonProperty("coworkWithoutLicenceWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string CoworkWithoutLicenceWithheld { get; set; }

        /// <summary>Observed use among assessed seat holders, including accounts disabled today.</summary>
        [JsonProperty("coworkObservedUsage")]
        public CoworkObservedUsage CoworkObservedUsage { get; set; } = new CoworkObservedUsage();

        /// <summary>
        /// Legacy workload forecast over the complete recommended policy audience, including existing
        /// Cowork users. Retained for API compatibility; not a new-adoption or existing-benefit estimate.
        /// The portal and workbook use <see cref="CoworkNewAdoptionEstimate"/> instead.
        /// </summary>
        [JsonProperty("coworkValueEstimate")]
        public CoworkValueEstimate CoworkValueEstimate { get; set; } = new CoworkValueEstimate();

        /// <summary>
        /// Legacy workload forecast over every scored seat holder, retained for API compatibility.
        /// The new-adoption ceiling is <see cref="CoworkNonUserCeilingEstimate"/>.
        /// </summary>
        /// <remarks>
        /// Published next to <see cref="CoworkValueEstimate"/> so the page can say both "where to start"
        /// and "how far it goes". Built from the same rows and options, so the recommended cohort can never
        /// model more time than the population it is drawn from. It overstates rather than understates: it
        /// applies the same shares to people who are not ready for Cowork yet, and those people would
        /// likely hand it less. It is every bit as modelled as its sibling and carries the same assumptions.
        /// </remarks>
        [JsonProperty("coworkFullRolloutEstimate")]
        public CoworkValueEstimate CoworkFullRolloutEstimate { get; set; } = new CoworkValueEstimate();

        /// <summary>
        /// The same model over the people WITHOUT a Copilot seat - every licence candidate: what Cowork
        /// could give back to them once they were licensed and enabled for it.
        /// </summary>
        /// <remarks>
        /// Cowork needs a Microsoft 365 Copilot licence, so this is a what-if on top of a purchase, and the
        /// time the licence itself would give back is <see cref="LicenceAllCandidatesEstimate"/> - beside its
        /// own decision, and never added to this. Built from the opportunity rows, so it covers exactly the
        /// people the candidate list ranks, shares its cap, and follows a filtered view. Empty without the
        /// Microsoft 365 usage reports, for the same reason as its siblings.
        /// </remarks>
        [JsonProperty("coworkWithoutLicenceEstimate")]
        public CoworkValueEstimate CoworkWithoutLicenceEstimate { get; set; }

        #endregion

        #region Licence opportunity

        /// <summary>Users with no Copilot seat who nevertheless used Copilot Chat inside the window.</summary>
        [JsonProperty("unlicensedActiveUsers")]
        public int UnlicensedActiveUsers { get; set; }

        /// <summary>Unlicensed users scoring at or above the recommendation threshold.</summary>
        [JsonProperty("recommendedForLicence")]
        [RoundedAs(FigureKind.People)]
        public int RecommendedForLicence { get; set; }

        /// <summary>
        /// The modelled licence estimate: the time Microsoft 365 Copilot could give back to every person
        /// recommended for a licence, and the Licence opportunities tab's headline. Every figure inside is
        /// an assumption applied to observed volume - see <see cref="LicenceValueEstimate"/>. Empty when
        /// nobody is recommended or there is no activity to model. Incomplete coverage is explicitly
        /// labelled on the estimate rather than withholding available activity.
        /// </summary>
        [JsonProperty("licenceOpportunityEstimate")]
        public LicenceValueEstimate LicenceOpportunityEstimate { get; set; }

        /// <summary>
        /// The same model over the recommended candidates already using Copilot Chat without a licence -
        /// the ones the "Already using Copilot" filter shows - published beside
        /// <see cref="LicenceOpportunityEstimate"/> as the strongest part of the case: demand is observed
        /// rather than inferred. Some of it may already be realised through Copilot Chat.
        /// </summary>
        [JsonProperty("licenceChatUsersEstimate")]
        public LicenceValueEstimate LicenceChatUsersEstimate { get; set; }

        /// <summary>
        /// The same model over EVERY licence candidate, recommended or not: everyone the candidate list
        /// ranked - active in Copilot Chat or Microsoft 365 in the period without a Copilot licence.
        /// </summary>
        /// <remarks>
        /// Published beside <see cref="LicenceOpportunityEstimate"/> so the portal can offer "all users"
        /// as well as "recommended users". The recommended cohort stays the default: it is the purchase the
        /// list makes the case for. But on a tenant where nobody uses Microsoft 365 heavily enough to be
        /// recommended, the recommended figure is empty, and this is the only way to size a purchase at
        /// all. Built from the same rows and options, so the recommended cohort can never model more time
        /// than the population it is drawn from, and capped by the same
        /// <see cref="CopilotAdoptionOptions.MaxOpportunityCandidates"/> - which it is far likelier to
        /// reach, and says so through <see cref="LicenceValueEstimate.CandidatesCapped"/>. Empty when the
        /// candidate list is, or there is no activity to model under incomplete coverage.
        /// </remarks>
        [JsonProperty("licenceAllCandidatesEstimate")]
        public LicenceValueEstimate LicenceAllCandidatesEstimate { get; set; }

        /// <summary>
        /// The licence estimates withheld from a reader without See PII because they, or one less another, model one to four
        /// people (#844): <see cref="CopilotAdoptionWithheldEstimates"/> keys. A null estimate not named here was not assessed.
        /// </summary>
        [JsonProperty("licenceEstimatesWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public List<string> LicenceEstimatesWithheld { get; set; }

        /// <summary>
        /// Modelled hours Microsoft 365 Copilot has already given back to people who hold a Copilot seat.
        /// Aggregate only: tenant, engagement band and departments above the privacy floor. Never money,
        /// never a per-person hours figure, and never added to the licence or Cowork estimates.
        /// </summary>
        [JsonProperty("seatHolderTimeSavedEstimate")]
        public SeatHolderTimeSavedEstimate SeatHolderTimeSavedEstimate { get; set; } = new SeatHolderTimeSavedEstimate();

        [JsonProperty("seatHolderTimeSavedWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? SeatHolderTimeSavedWithheld { get; set; }

        [JsonProperty("meetingWorkload")]
        public CopilotMeetingWorkload MeetingWorkload { get; set; }

        #endregion

        #region Manager modelling (#641)

        // Do people managers use Copilot themselves, and how do their direct reports compare? Top-level
        // scalars on purpose, so every one reaches Snapshot facts by itself. Definitions, the "unknown"
        // status and the minimum group size are on ManagerModellingFigures, which computes them; these
        // carry the same names and meanings for the whole population this summary describes. Aggregates
        // only - an association, not a cause - and open to every reader.

        /// <summary>Licensed users counted as direct reports: enabled, with an enabled manager who is someone else.</summary>
        [JsonProperty("reportsWithManager")]
        [RoundedAs(FigureKind.People)]
        public int ReportsWithManager { get; set; }

        /// <summary>People managers whose own Copilot use in the period is known: the denominator of <see cref="ManagersActivePct"/>.</summary>
        [JsonProperty("managersStatusKnown")]
        [RoundedAs(FigureKind.People)]
        public int ManagersStatusKnown { get; set; }

        /// <summary>People managers whose own use cannot be determined - kept apart from "not active".</summary>
        [JsonProperty("managersStatusUnknown")]
        [RoundedAs(FigureKind.People)]
        public int ManagersStatusUnknown { get; set; }

        [JsonProperty("managersActive")]
        public int? ManagersActive { get; set; }

        /// <summary>Share of people managers (of at least one licensed user) whose use is known who used Copilot themselves, licensed or not.</summary>
        [JsonProperty("managersActivePct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(ManagersActive), Over = nameof(ManagersStatusKnown))]
        public double? ManagersActivePct { get; set; }

        [JsonProperty("reportsManagerActive")]
        [RoundedAs(FigureKind.People)]
        public int? ReportsManagerActive { get; set; }

        [JsonProperty("reportsActiveRatePctManagerActive")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerActive))]
        public double? ReportsActiveRatePctManagerActive { get; set; }

        [JsonProperty("reportsHabitRatePctManagerActive")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerActive))]
        public double? ReportsHabitRatePctManagerActive { get; set; }

        [JsonProperty("reportsManagerInactive")]
        [RoundedAs(FigureKind.People)]
        public int? ReportsManagerInactive { get; set; }

        [JsonProperty("reportsActiveRatePctManagerInactive")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerInactive))]
        public double? ReportsActiveRatePctManagerInactive { get; set; }

        [JsonProperty("reportsHabitRatePctManagerInactive")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerInactive))]
        public double? ReportsHabitRatePctManagerInactive { get; set; }

        [JsonProperty("reportsManagerUnknown")]
        [RoundedAs(FigureKind.People)]
        public int ReportsManagerUnknown { get; set; }

        [JsonProperty("reportsManagerActiveLicensed")]
        [RoundedAs(FigureKind.People)]
        public int? ReportsManagerActiveLicensed { get; set; }

        [JsonProperty("reportsActiveRatePctManagerActiveLicensed")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerActiveLicensed))]
        public double? ReportsActiveRatePctManagerActiveLicensed { get; set; }

        [JsonProperty("reportsHabitRatePctManagerActiveLicensed")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerActiveLicensed))]
        public double? ReportsHabitRatePctManagerActiveLicensed { get; set; }

        [JsonProperty("reportsManagerActiveUnlicensed")]
        [RoundedAs(FigureKind.People)]
        public int? ReportsManagerActiveUnlicensed { get; set; }

        [JsonProperty("reportsActiveRatePctManagerActiveUnlicensed")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerActiveUnlicensed))]
        public double? ReportsActiveRatePctManagerActiveUnlicensed { get; set; }

        [JsonProperty("reportsHabitRatePctManagerActiveUnlicensed")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerActiveUnlicensed))]
        public double? ReportsHabitRatePctManagerActiveUnlicensed { get; set; }

        [JsonProperty("reportsManagerInactiveLicensed")]
        [RoundedAs(FigureKind.People)]
        public int? ReportsManagerInactiveLicensed { get; set; }

        [JsonProperty("reportsActiveRatePctManagerInactiveLicensed")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerInactiveLicensed))]
        public double? ReportsActiveRatePctManagerInactiveLicensed { get; set; }

        [JsonProperty("reportsHabitRatePctManagerInactiveLicensed")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerInactiveLicensed))]
        public double? ReportsHabitRatePctManagerInactiveLicensed { get; set; }

        [JsonProperty("reportsManagerInactiveUnlicensed")]
        [RoundedAs(FigureKind.People)]
        public int? ReportsManagerInactiveUnlicensed { get; set; }

        [JsonProperty("reportsActiveRatePctManagerInactiveUnlicensed")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerInactiveUnlicensed))]
        public double? ReportsActiveRatePctManagerInactiveUnlicensed { get; set; }

        [JsonProperty("reportsHabitRatePctManagerInactiveUnlicensed")]
        [RoundedAs(FigureKind.Percentage, Over = nameof(ReportsManagerInactiveUnlicensed))]
        public double? ReportsHabitRatePctManagerInactiveUnlicensed { get; set; }

        /// <summary>
        /// The same figures for each department in <see cref="AdoptionByDepartment"/>, in its order. The
        /// department is the report's own. A list, so Snapshot facts carries its row count only - a
        /// department name is tenant data and never becomes a key.
        /// </summary>
        [JsonProperty("managerModellingByDepartment")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<ManagerModellingSegmentRow> ManagerModellingByDepartment { get; set; } = new List<ManagerModellingSegmentRow>();

        /// <summary>
        /// The people managers behind each group of the figures above, published or not: what keeps them from giving a
        /// department withheld from a reader without See PII back (#844). Never serialised.
        /// </summary>
        [JsonIgnore]
        internal ManagerGroupSizes ManagerGroups { get; set; }

        #endregion

        #region Charts

        /// <summary>Licensed -&gt; ever used -&gt; active -&gt; habitual -&gt; champion. The story in one chart.</summary>
        [JsonProperty("funnel")]
        [RoundedAs(FigureKind.People)]
        public List<AdoptionCategory> Funnel { get; set; } = new List<AdoptionCategory>();

        /// <summary>How many licensed users fall in each <see cref="AdoptionBand"/>.</summary>
        [JsonProperty("bandBreakdown")]
        [SnapshotFactsBreakdown(typeof(AdoptionBand))]
        [RoundedAs(FigureKind.People)]
        public List<AdoptionCategory> BandBreakdown { get; set; } = new List<AdoptionCategory>();

        /// <summary>
        /// Active licensed users bucketed by how many days a month they actually use Copilot. The
        /// unweighted counterpart to the engagement bands - see <see cref="AdoptionHabitBucket"/>.
        /// </summary>
        [JsonProperty("habitBuckets")]
        public List<AdoptionHabitBucket> HabitBuckets { get; set; } = new List<AdoptionHabitBucket>();

        /// <summary>Departments plotted as frequency vs intensity, so shallow-daily and deep-occasional are distinguishable.</summary>
        [JsonProperty("intensityByDepartment")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<AdoptionIntensityPoint> IntensityByDepartment { get; set; } = new List<AdoptionIntensityPoint>();

        /// <summary>
        /// How many licensed users need each recommended action. Turns a column that repeats the same
        /// sentence hundreds of times into the thing an admin actually wants: the size of each job.
        /// </summary>
        [JsonProperty("actionPlan")]
        public List<AdoptionActionSummary> ActionPlan { get; set; } = new List<AdoptionActionSummary>();

        /// <summary>Adoption by department, worst first - i.e. where enablement effort should go.</summary>
        [JsonProperty("adoptionByDepartment")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<AdoptionSegmentRow> AdoptionByDepartment { get; set; } = new List<AdoptionSegmentRow>();

        /// <summary>Departments with the weakest habit formation, for the executive league table.</summary>
        [JsonProperty("habitByDepartment")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<AdoptionSegmentRow> HabitByDepartment { get; set; } = new List<AdoptionSegmentRow>();

        /// <summary>Adoption by country, for organisations that run enablement regionally.</summary>
        [JsonProperty("adoptionByCountry")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<AdoptionSegmentRow> AdoptionByCountry { get; set; } = new List<AdoptionSegmentRow>();

        /// <summary>
        /// Adoption by email domain - i.e. by the organisations that share this tenant.
        ///
        /// <para>A tenant assembled from acquisitions carries several verified domains, and they adopt
        /// Copilot very differently: the company that ran the rollout is not the one whose seats were
        /// handed out during a migration. Department cuts across all of them and hides exactly that
        /// difference, which is why this is a dimension in its own right rather than another
        /// <c>adoptionBy...</c> segment list.</para>
        ///
        /// <para>Worst adoption first, then largest, like every other breakdown here - the reading
        /// order of an enablement plan.</para>
        /// </summary>
        [JsonProperty("emailDomains")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<AdoptionDomainRow> EmailDomains { get; set; } = new List<AdoptionDomainRow>();

        /// <summary>
        /// The email domain this whole summary was narrowed to, or <c>null</c> for the whole tenant.
        /// </summary>
        /// <remarks>
        /// Echoed back rather than assumed from the request, so the page can state on screen which
        /// population every figure describes. A dashboard that is silently showing one subsidiary is
        /// the fastest way to get a licence decision wrong.
        /// </remarks>
        [JsonProperty("scopedEmailDomain")]
        public string ScopedEmailDomain { get; set; }

        /// <summary>
        /// The user filter this whole summary was narrowed by - Entra ID attributes and custom
        /// organisations - or <c>null</c> when none was applied.
        /// </summary>
        /// <remarks>
        /// Echoed back for the same reason as <see cref="ScopedEmailDomain"/>. Carries the normalised
        /// clauses and how many people in the directory match, never a sentence: the page writes the
        /// description in the reader's language.
        /// </remarks>
        [JsonProperty("userFilter")]
        public UserFilterEcho UserFilter { get; set; }

        /// <summary>
        /// The applied user filter in plain English, for the Excel workbook's cover sheet. Not sent to
        /// the browser, which writes its own description in the reader's language.
        /// </summary>
        [JsonIgnore]
        public string UserFilterDescription { get; set; }

        /// <summary>
        /// The administrator's global filter this whole summary was ALSO narrowed by, resolved for the
        /// reader, or <c>null</c> when none applied. Echoed apart from <see cref="UserFilter"/> because the
        /// page shows it apart - locked, where the reader's own conditions can be edited.
        /// </summary>
        [JsonProperty("globalFilter")]
        public GlobalFilterEcho GlobalFilter { get; set; }

        /// <summary>The applied global filter in plain English, for the Excel workbook's cover sheet. Not sent to the browser.</summary>
        [JsonIgnore]
        public string GlobalFilterDescription { get; set; }

        /// <summary>
        /// The tenant-wide Copilot seat count, set only when this summary is narrowed, so a page can say
        /// how much of the tenant the narrowed figures cover. Never set under the administrator's global
        /// filter, whose reader may not learn the size of the population outside it.
        /// </summary>
        [JsonProperty("unscopedLicensedUsers")]
        [RoundedAs(FigureKind.OfItsList)]
        public int? UnscopedLicensedUsers { get; set; }

        /// <summary>
        /// Sections that stayed tenant-wide when <see cref="ScopedEmailDomain"/> is set, because they
        /// come from aggregate queries that carry no per-user identity to filter on.
        /// </summary>
        /// <remarks>
        /// Published rather than silently dropped or silently left unfiltered. Both of those are worse:
        /// dropping loses real information, and leaving a tenant-wide chart unlabelled next to a scoped
        /// one invites the reader to compare two different populations. Naming them lets the UI badge
        /// each one, which is the only honest option. Values are compile-time constants from
        /// <see cref="CopilotAdoptionUnscopedSections"/> - never anything derived from tenant data.
        /// </remarks>
        [JsonProperty("unscopedSections")]
        public List<string> UnscopedSections { get; set; } = new List<string>();

        /// <summary>
        /// The same sections when the administrator's global filter applies: left out, because that filter
        /// decides whose figures this reader may see and these describe everyone, rather than carried across
        /// tenant-wide. Empty otherwise. Values are the <see cref="CopilotAdoptionUnscopedSections"/> constants,
        /// so the page can say which are missing and why instead of showing them as empty.
        /// </summary>
        [JsonProperty("withheldSections")]
        public List<string> WithheldSections { get; set; } = new List<string>();

        /// <summary>
        /// The breakdowns that, for a reader without See PII, withhold one more group than their own floor - the
        /// smallest they list - because they leave a group out and publish a total beside it (#844). Values are the
        /// <see cref="CopilotAdoptionWithheldBreakdowns"/> keys, so the page and the workbook can say which. Null, and
        /// left out of the JSON, for a reader with See PII and whenever nothing more is withheld.
        /// </summary>
        [JsonProperty("smallestGroupsWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public List<string> SmallestGroupsWithheld { get; set; }

        /// <summary>The configured accountability dimension used for <see cref="AccountabilityRollup"/>.</summary>
        [JsonProperty("accountabilityDimension")]
        public string AccountabilityDimension { get; set; } = CopilotAdoptionAccountabilityDimensions.DirectManager;

        /// <summary>Human-readable label for the configured accountability dimension.</summary>
        [JsonProperty("accountabilityDimensionLabel")]
        public string AccountabilityDimensionLabel { get; set; } = "Direct manager";

        /// <summary>
        /// Adoption, reclaim and action counts by accountable organisational unit. Small groups are
        /// suppressed with the same minimum-seat threshold as the existing segment charts.
        /// </summary>
        [JsonProperty("accountabilityRollup")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<AccountabilityRollupRow> AccountabilityRollup { get; set; } = new List<AccountabilityRollupRow>();

        /// <summary>Where Copilot is actually being used (Teams, Word, Outlook, Copilot Chat...).</summary>
        [JsonProperty("usageByApp")]
        public List<AdoptionCategory> UsageByApp { get; set; } = new List<AdoptionCategory>();

        /// <summary>Departments with the most unlicensed users who would benefit from a seat.</summary>
        [JsonProperty("opportunityByDepartment")]
        [RoundedAs(FigureKind.People)]
        public List<AdoptionCategory> OpportunityByDepartment { get; set; } = new List<AdoptionCategory>();

        /// <summary>
        /// Why <see cref="OpportunityByDepartment"/> leaves out departments with enough candidates to show: one of
        /// <see cref="SmallGroupWithheldReasons"/>, for a reader without See PII only (#844). Left out of the JSON otherwise.
        /// </summary>
        [JsonProperty("opportunityByDepartmentWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public string OpportunityByDepartmentWithheld { get; set; }

        /// <summary>
        /// How concentrated Copilot usage is across the people who use it. See
        /// <see cref="AdoptionConcentrationBand"/> - this is what tells a broad programme apart from
        /// one carried by a handful of enthusiasts.
        /// </summary>
        [JsonProperty("concentration")]
        public List<AdoptionConcentrationBand> Concentration { get; set; } = new List<AdoptionConcentrationBand>();

        /// <summary>All ranked bands are withheld together so the remaining shares cannot reveal a small band.</summary>
        [JsonProperty("concentrationWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? ConcentrationWithheld { get; set; }

        /// <summary>Licensed and unlicensed Copilot use per department, side by side.</summary>
        [JsonProperty("combinedByDepartment")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<AdoptionCombinedSegmentRow> CombinedByDepartment { get; set; } = new List<AdoptionCombinedSegmentRow>();

        /// <summary>
        /// How Microsoft's audit log typed the resources Copilot referenced, with each value's own
        /// kind so a file type, a citation and a web search are not read as one taxonomy. See
        /// <see cref="AdoptionResourceTypeRow"/>.
        /// </summary>
        [JsonProperty("topResourceTypes")]
        public List<AdoptionResourceTypeRow> TopResourceTypes { get; set; } = new List<AdoptionResourceTypeRow>();

        /// <summary>True when the resource types are withheld: one to four people used Copilot, with or without a seat (#844).</summary>
        [JsonProperty("resourceTypesWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? ResourceTypesWithheld { get; set; }

        /// <summary>
        /// The shape of engagement for the average active user and for the Champions, so the gap
        /// between "typical here" and "best here" is visible. See <see cref="AdoptionScoreProfile"/>.
        /// </summary>
        [JsonProperty("scoreProfiles")]
        public List<AdoptionScoreProfile> ScoreProfiles { get; set; } = new List<AdoptionScoreProfile>();

        /// <summary>True when the Champions' profile is withheld: they, or the other active users, are one to four people (#844).</summary>
        [JsonProperty("championProfileWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? ChampionProfileWithheld { get; set; }

        /// <summary>The agent estate: what exists, who uses it, and what should be retired.</summary>
        [JsonProperty("agents")]
        public AgentEstateSummary Agents { get; set; } = new AgentEstateSummary();

        /// <summary>
        /// The people who used Copilot agents most in the period, heaviest first, each with whether they
        /// hold a Copilot seat - up to <see cref="CopilotAdoptionOptions.TopAgentUsers"/> of them.
        /// </summary>
        /// <remarks>
        /// Names people, so <see cref="WithoutIndividualData"/> removes it for a reader without the See PII
        /// permission. Kept here rather than on <see cref="Agents"/> because the estate is tenant-level and a
        /// filtered view carries it whole, while this list is rebuilt from the view's own people.
        /// </remarks>
        [JsonProperty("topAgentUsers")]
        public List<AgentUserRow> TopAgentUsers { get; set; } = new List<AgentUserRow>();

        /// <summary>
        /// True when the people <see cref="TopAgentUsers"/> was picked from stopped at
        /// <see cref="CopilotAdoptionOptions.MaxAgentUsersScored"/>, so in a filtered view the list may
        /// miss people who rank below that tenant-wide cut.
        /// </summary>
        [JsonProperty("topAgentUsersCapped")]
        public bool TopAgentUsersCapped { get; set; }

        // ----- Agent breadth and depth (#646), builders and reach (#647) ----------------------------
        // Tenant-level scalars, so each reaches the Snapshot facts sheet as its own key. Every one is null
        // when it could not be measured - its query failed or its source was never imported - so a
        // comparison of two exports never reads "not measured" as a fall to zero. Department names are
        // tenant data and appear only in the department table, never as a key here.

        /// <summary>
        /// Which agents the figures below count: a <see cref="CopilotAgentFigureScope"/> key, worded by the
        /// portal and the workbook in the reader's language.
        /// </summary>
        [JsonProperty("agentFiguresScope")]
        public string AgentFiguresScope { get; set; } = CopilotAgentFigureScope.Current;

        /// <summary>
        /// Breadth denominator: departments large enough to report on - at least
        /// <see cref="CopilotAdoptionOptions.MinSeatsPerSegment"/> Copilot seat holders, or at least that many
        /// active unlicensed Copilot users, the same rule that gives a department a row in the department
        /// table. People with no department are not a department.
        /// </summary>
        [JsonProperty("agentBreadthDepartments")]
        public int? AgentBreadthDepartments { get; set; }

        /// <summary>Of <see cref="AgentBreadthDepartments"/>, those with at least one agent user.</summary>
        [JsonProperty("agentBreadthDepartmentsWithAgentUsers")]
        public int? AgentBreadthDepartmentsWithAgentUsers { get; set; }

        /// <summary>Breadth: <see cref="AgentBreadthDepartmentsWithAgentUsers"/> as a share of <see cref="AgentBreadthDepartments"/>, 0-100.</summary>
        [JsonProperty("agentBreadthDepartmentPct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(AgentBreadthDepartmentsWithAgentUsers), Over = nameof(AgentBreadthDepartments))]
        public double? AgentBreadthDepartmentPct { get; set; }

        /// <summary>
        /// Active Copilot users seen in the audit log: active seat holders scored from the audit import plus
        /// every unlicensed user. The denominator of every per-user breadth and depth figure.
        /// </summary>
        [JsonProperty("agentActiveUsers")]
        public int? AgentActiveUsers { get; set; }

        /// <summary>Of <see cref="AgentActiveUsers"/>, how many used at least one agent.</summary>
        [JsonProperty("agentBreadthAgentUsers")]
        public int? AgentBreadthAgentUsers { get; set; }

        /// <summary>Breadth: <see cref="AgentBreadthAgentUsers"/> as a share of <see cref="AgentActiveUsers"/>, 0-100.</summary>
        [JsonProperty("agentBreadthUserPct")]
        [RoundedAs(FigureKind.Percentage, Of = nameof(AgentBreadthAgentUsers), Over = nameof(AgentActiveUsers))]
        public double? AgentBreadthUserPct { get; set; }

        /// <summary>Depth numerator: distinct agents <see cref="AgentActiveUsers"/> used in the period.</summary>
        [JsonProperty("agentDepthDistinctAgents")]
        public int? AgentDepthDistinctAgents { get; set; }

        /// <summary>Depth: <see cref="AgentDepthDistinctAgents"/> per 100 of <see cref="AgentActiveUsers"/>.</summary>
        [JsonProperty("agentDepthAgentsPer100ActiveUsers")]
        public double? AgentDepthAgentsPer100ActiveUsers { get; set; }

        /// <summary>Their interactions with those agents in the period.</summary>
        [JsonProperty("agentDepthInteractions")]
        public long? AgentDepthInteractions { get; set; }

        /// <summary>Depth: <see cref="AgentDepthInteractions"/> per agent in <see cref="AgentDepthDistinctAgents"/>.</summary>
        [JsonProperty("agentDepthInteractionsPerActiveAgent")]
        public double? AgentDepthInteractionsPerActiveAgent { get; set; }

        /// <summary>
        /// Agents of unknown origin that <see cref="AgentActiveUsers"/> used in the period. Not counted by any
        /// breadth or depth figure above - the classifier never guesses - so those figures are a floor, and this
        /// says by how much it could matter.
        /// </summary>
        [JsonProperty("agentUnknownOriginAgents")]
        public int? AgentUnknownOriginAgents { get; set; }

        /// <summary>
        /// True when the breadth and depth figures are withheld from a reader without See PII, because one to four people used
        /// an agent or were active at all (#844) - so a null is not read as "not measured". Never on a cached summary.
        /// </summary>
        [JsonProperty("agentBreadthWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? AgentBreadthWithheld { get; set; }

        /// <summary>
        /// True when the department counts leave out departments with one to four active people, whose own agent figures are
        /// withheld: counting them would say whether any of those few used an agent (#844). Never on a cached summary.
        /// </summary>
        [JsonProperty("agentBreadthDepartmentsFloored", NullValueHandling = NullValueHandling.Ignore)]
        public bool? AgentBreadthDepartmentsFloored { get; set; }

        /// <summary>The two department counts over departments with no active people or at least the floor; never serialised.</summary>
        [JsonIgnore]
        internal int? AgentBreadthReportableDepartments { get; set; }

        [JsonIgnore]
        internal int? AgentBreadthReportableDepartmentsWithAgentUsers { get; set; }

        /// <summary>
        /// People who created, published or shared a Copilot Studio agent in the period, from the Copilot
        /// Studio authoring events of the Power Platform audit feed. A count only: no builder is ever named.
        /// Null when no Copilot Studio authoring event has ever been imported.
        /// </summary>
        [JsonProperty("agentBuilders")]
        public int? AgentBuilders { get; set; }

        /// <summary>
        /// Agents used by people in at least <see cref="CopilotAdoptionService.AgentReachDepartmentThreshold"/>
        /// departments in the period - local wins that have spread. Counted over the agent inventory, like
        /// the reach columns on each <see cref="AgentUsageRow"/>, so it is tenant-wide in a filtered view too.
        /// </summary>
        [JsonProperty("agentsInThreeOrMoreDepartments")]
        public int? AgentsInThreeOrMoreDepartments { get; set; }

        /// <summary>
        /// Inventory agents of unknown origin used in that many departments - left out of
        /// <see cref="AgentsInThreeOrMoreDepartments"/>, which is therefore a floor.
        /// </summary>
        [JsonProperty("agentsInThreeOrMoreDepartmentsUnknownOrigin")]
        public int? AgentsInThreeOrMoreDepartmentsUnknownOrigin { get; set; }

        #region Agent growth (#645) - fixed Snapshot facts keys

        // Windows 0 and 13 of Agents.Growth, kept as fixed top-level comparison keys alongside the nested
        // estate facts emitted by the recursive Snapshot facts writer.
        // Read straight off the series rather than copied from it, so a summary carrying another summary's
        // estate - a filtered view carries the tenant's whole - can never disagree with it. Null, and so a
        // blank cell, whenever the window was not measured: never zero.

        /// <summary>Which agents the growth series counts - an <see cref="AgentGrowthScopes"/> key.</summary>
        [JsonProperty("agentGrowthScope")]
        public string AgentGrowthScope => Agents?.GrowthScope;

        /// <summary>The last day of window 0: the last settled day the growth series ends on.</summary>
        [JsonProperty("agentGrowthSettledThroughUtc")]
        public DateTime? AgentGrowthSettledThroughUtc => CopilotAdoptionAgentGrowth.Latest(Agents?.Growth)?.ToUtc;

        /// <summary>
        /// Agents in the series' scope (<see cref="AgentGrowthScope"/>: customer-built) with user-initiated use
        /// in the most recent closed 28-day window.
        /// </summary>
        [JsonProperty("agentGrowthActiveAgentsWindow0")]
        public int? AgentGrowthActiveAgentsWindow0 => CopilotAdoptionAgentGrowth.Latest(Agents?.Growth)?.ActiveAgents;

        /// <summary>The same, for the same 28 days a year earlier.</summary>
        [JsonProperty("agentGrowthActiveAgentsWindow13")]
        public int? AgentGrowthActiveAgentsWindow13 => CopilotAdoptionAgentGrowth.YearAgo(Agents?.Growth)?.ActiveAgents;

        /// <summary>Agents of unknown origin used in window 0, left out of the figures beside it: the size of the floor.</summary>
        [JsonProperty("agentGrowthUnknownOriginAgentsWindow0")]
        public int? AgentGrowthUnknownOriginAgentsWindow0 => CopilotAdoptionAgentGrowth.Latest(Agents?.Growth)?.UnknownOriginAgents;

        [JsonProperty("agentGrowthUnknownOriginAgentsWindow13")]
        public int? AgentGrowthUnknownOriginAgentsWindow13 => CopilotAdoptionAgentGrowth.YearAgo(Agents?.Growth)?.UnknownOriginAgents;

        [JsonProperty("agentGrowthAgentUsersWindow0")]
        public int? AgentGrowthAgentUsersWindow0 => CopilotAdoptionAgentGrowth.Latest(Agents?.Growth)?.AgentUsers;

        [JsonProperty("agentGrowthAgentUsersWindow13")]
        public int? AgentGrowthAgentUsersWindow13 => CopilotAdoptionAgentGrowth.YearAgo(Agents?.Growth)?.AgentUsers;

        [JsonProperty("agentGrowthInteractionsWindow0")]
        public long? AgentGrowthInteractionsWindow0 => CopilotAdoptionAgentGrowth.Latest(Agents?.Growth)?.AgentInteractions;

        [JsonProperty("agentGrowthInteractionsWindow13")]
        public long? AgentGrowthInteractionsWindow13 => CopilotAdoptionAgentGrowth.YearAgo(Agents?.Growth)?.AgentInteractions;

        [JsonProperty("agentGrowthInteractionsPerAgentUserWindow0")]
        public double? AgentGrowthInteractionsPerAgentUserWindow0 => CopilotAdoptionAgentGrowth.Latest(Agents?.Growth)?.InteractionsPerAgentUser;

        [JsonProperty("agentGrowthInteractionsPerAgentUserWindow13")]
        public double? AgentGrowthInteractionsPerAgentUserWindow13 => CopilotAdoptionAgentGrowth.YearAgo(Agents?.Growth)?.InteractionsPerAgentUser;

        /// <summary>Evidence of autonomous runs, kept apart: Copilot Studio agents with billed consumption in window 0.</summary>
        [JsonProperty("agentGrowthCopilotStudioBilledAgentsWindow0")]
        public int? AgentGrowthCopilotStudioBilledAgentsWindow0 => CopilotAdoptionAgentGrowth.Latest(Agents?.Growth)?.CopilotStudioBilledAgents;

        [JsonProperty("agentGrowthCopilotStudioBilledAgentsWindow13")]
        public int? AgentGrowthCopilotStudioBilledAgentsWindow13 => CopilotAdoptionAgentGrowth.YearAgo(Agents?.Growth)?.CopilotStudioBilledAgents;

        #endregion

        /// <summary>Unlicensed Copilot Chat as a population in its own right.</summary>
        [JsonProperty("unlicensed")]
        public UnlicensedPopulationSummary Unlicensed { get; set; } = new UnlicensedPopulationSummary();

        /// <summary>Weekly active licensed users, so a trend is visible rather than a single snapshot.</summary>
        [JsonProperty("weeklyTrend")]
        [RoundedAs(FigureKind.People)]
        public List<AdoptionSeries> WeeklyTrend { get; set; } = new List<AdoptionSeries>();

        /// <summary>
        /// Weekly interaction volume, licensed against unlicensed. Kept apart from
        /// <see cref="WeeklyTrend"/> because headcounts and volumes share no sensible axis.
        /// </summary>
        [JsonProperty("weeklyVolumeTrend")]
        public List<AdoptionSeries> WeeklyVolumeTrend { get; set; } = new List<AdoptionSeries>();

        #endregion

        /// <summary>The tuning actually used, echoed back so every figure can be traced to its rule.</summary>
        [JsonProperty("options")]
        public CopilotAdoptionOptions Options { get; set; }

        /// <summary>
        /// Anything that makes a number less trustworthy than it looks - a missing import, a capped
        /// result set, a query that failed. Surfaced prominently rather than logged, because this
        /// report is used to make spending decisions.
        /// </summary>
        [JsonProperty("warnings")]
        public List<string> Warnings { get; set; } = new List<string>();

        [JsonProperty("warningDetails")]
        public List<CopilotAdoptionWarningDetail> WarningDetails { get; set; } = new List<CopilotAdoptionWarningDetail>();

        /// <summary>
        /// The warnings that were already present when scoring began - i.e. the ones about data
        /// sources, failed queries and capped result sets rather than about the population.
        /// </summary>
        /// <remarks>
        /// Snapshotted by <c>CopilotAdoptionService.FinaliseSummary</c> so a domain-scoped view can
        /// inherit exactly those and then raise its own population warnings for its own numbers.
        /// Without the split a scoped summary either loses "the audit import is behind" (which is still
        /// true of the subset) or repeats "N users were scored from the usage report" with the
        /// tenant-wide N next to the scoped one.
        ///
        /// Not serialised: it is a build-time detail of how a scoped summary is assembled, and the UI
        /// only ever renders <see cref="Warnings"/> and their <see cref="WarningDetails"/>.
        /// </remarks>
        [JsonIgnore]
        public List<string> SourceWarnings { get; set; } = new List<string>();

        /// <summary>The structured twin of <see cref="SourceWarnings"/>, kept index-aligned with it.</summary>
        [JsonIgnore]
        public List<CopilotAdoptionWarningDetail> SourceWarningDetails { get; set; } = new List<CopilotAdoptionWarningDetail>();

        /// <summary>
        /// True when a query the headline figures are DERIVED FROM failed, so the adoption numbers below
        /// describe an incomplete population and must not be read as fact.
        /// </summary>
        /// <remarks>
        /// This is not the same as <see cref="Warnings"/>. A warning means "one chart is missing"; this
        /// means "the licensed-user population itself could not be loaded, so every rate, funnel stage and
        /// segment on this page was computed from whatever did load".
        ///
        /// It exists because the failure was previously indistinguishable from a real result. When the
        /// licensed-user queries time out the analysis still completes: the seat count degrades to zero and
        /// the user list to empty, and the page renders a normal-looking dashboard reporting almost no
        /// adoption. On a tenant large enough for those queries to time out at the median, an admin could
        /// reasonably act on that and start reclaiming licences that are in fact being used.
        /// </remarks>
        [JsonProperty("figuresIncomplete")]
        public bool FiguresIncomplete { get; set; }

        /// <summary>
        /// Which specific datasets could not be loaded, for the message shown in place of the figures.
        /// Compile-time descriptions only - never anything derived from tenant data.
        /// </summary>
        [JsonProperty("incompleteReasons")]
        public List<string> IncompleteReasons { get; set; } = new List<string>();

        /// <summary>
        /// Records that a dataset the headline figures depend on could not be loaded.
        /// </summary>
        public void MarkFiguresIncomplete(string dataset)
        {
            FiguresIncomplete = true;

            if (!string.IsNullOrWhiteSpace(dataset) && !IncompleteReasons.Contains(dataset))
            {
                IncompleteReasons.Add(dataset);
            }
        }

        /// <summary>
        /// How long the analysis took, per step. Emitted to App Insights so a tenant whose report is
        /// quietly degrading (queries timing out into warnings rather than errors) is visible to an
        /// operator instead of only to whoever happens to open the page.
        ///
        /// Not rendered on screen; it is telemetry that travels with the analysis so the controller can
        /// report it without re-running anything.
        /// </summary>
        [JsonProperty("diagnostics")]
        public CopilotAdoptionDiagnostics Diagnostics { get; set; } = new CopilotAdoptionDiagnostics();
    }

    /// <summary>Which parts of the adoption tool this deployment can actually show.</summary>
    public class CopilotAdoptionAvailability
    {
        /// <summary>False when neither Copilot data source is imported - the tool then has nothing to say.</summary>
        [JsonProperty("available")]
        public bool Available { get; set; }

        [JsonProperty("copilotAuditImportEnabled")]
        public bool CopilotAuditImportEnabled { get; set; }

        [JsonProperty("copilotUsageReportImportEnabled")]
        public bool CopilotUsageReportImportEnabled { get; set; }

        [JsonProperty("userMetadataImportEnabled")]
        public bool UserMetadataImportEnabled { get; set; }

        [JsonProperty("m365UsageReportImportEnabled")]
        public bool M365UsageReportImportEnabled { get; set; }

        /// <summary>Explains, in plain English, anything that is switched off and what it costs the report.</summary>
        [JsonProperty("messages")]
        public List<string> Messages { get; set; } = new List<string>();
    }

    /// <summary>A page of scored licensed users, plus the totals for the filtered set.</summary>
    public class LicensedUserPage
    {
        [JsonProperty("total")]
        public int Total { get; set; }

        [JsonProperty("skip")]
        public int Skip { get; set; }

        [JsonProperty("take")]
        public int Take { get; set; }

        [JsonProperty("rows")]
        public List<LicensedUserAdoptionRow> Rows { get; set; } = new List<LicensedUserAdoptionRow>();

        [JsonProperty("warnings")]
        public List<string> Warnings { get; set; } = new List<string>();

        [JsonProperty("warningDetails")]
        public List<CopilotAdoptionWarningDetail> WarningDetails { get; set; } = new List<CopilotAdoptionWarningDetail>();
    }

    /// <summary>A page of ranked licence-opportunity candidates.</summary>
    public class LicenceOpportunityPage
    {
        [JsonProperty("total")]
        public int Total { get; set; }

        [JsonProperty("skip")]
        public int Skip { get; set; }

        [JsonProperty("take")]
        public int Take { get; set; }

        [JsonProperty("rows")]
        public List<LicenceOpportunityRow> Rows { get; set; } = new List<LicenceOpportunityRow>();

        [JsonProperty("warnings")]
        public List<string> Warnings { get; set; } = new List<string>();

        [JsonProperty("warningDetails")]
        public List<CopilotAdoptionWarningDetail> WarningDetails { get; set; } = new List<CopilotAdoptionWarningDetail>();
    }

    [RoundedAs(FigureKind.Exact)]
    public class CopilotAdoptionWarningDetail
    {
        [JsonProperty("key")]
        public string Key { get; set; }

        [JsonProperty("values")]
        public Dictionary<string, object> Values { get; set; } = new Dictionary<string, object>(StringComparer.Ordinal);

        public CopilotAdoptionWarningDetail Clone()
        {
            return new CopilotAdoptionWarningDetail
            {
                Key = Key,
                Values = new Dictionary<string, object>(Values ?? new Dictionary<string, object>(), StringComparer.Ordinal),
            };
        }
    }

    public static class CopilotAdoptionWarningKeys
    {
        public const string NoLicenceInformation = "noLicenceInformation";
        public const string NoCopilotLicences = "noCopilotLicences";
        public const string CopilotBackfillPending = "copilotBackfillPending";
        public const string CopilotUsageReportConcealed = "copilotUsageReportConcealed";
        public const string NoCopilotData = "noCopilotData";
        public const string AuditMissingUsingUsageReport = "auditMissingUsingUsageReport";
        public const string AgentInventoryCapped = "agentInventoryCapped";
        public const string AgentReachTooLarge = "agentReachTooLarge";
        public const string UnlicensedUsageCapped = "unlicensedUsageCapped";
        public const string LicensedUserDetailCapped = "licensedUserDetailCapped";
        public const string LicensedUsersSubset = "licensedUsersSubset";
        public const string ScopedLicensedUsersNotAnalysed = "scopedLicensedUsersNotAnalysed";
        public const string LicenceOpportunitiesNoSources = "licenceOpportunitiesNoSources";
        public const string LicenceCandidatesAuditOnly = "licenceCandidatesAuditOnly";
        public const string CoworkReadinessNoSources = "coworkReadinessNoSources";
        public const string CoworkM365UsageMissing = "coworkM365UsageMissing";
        public const string WorkloadCoverageUnverified = "workloadCoverageUnverified";
        public const string CoworkAuditMissing = "coworkAuditMissing";
        public const string UsageReportSourcedUsers = "usageReportSourcedUsers";
        public const string UsageReportWindowMismatch = "usageReportWindowMismatch";
        public const string LicenceHistoryUnavailableForRange = "licenceHistoryUnavailableForRange";
        public const string LicenceHistoryPartialForRange = "licenceHistoryPartialForRange";
        public const string PastRangeNamedListsHidden = "pastRangeNamedListsHidden";
        public const string CurrentOrgDataForPastRange = "currentOrgDataForPastRange";
        public const string AgentInventoryAsOfNow = "agentInventoryAsOfNow";
        public const string AgentPeriodFiguresUnavailable = "agentPeriodFiguresUnavailable";
        public const string CoworkEligibilityUnknown = "coworkEligibilityUnknown";
        public const string PurchasedSeatsUnknown = "purchasedSeatsUnknown";
        public const string SkuSeatMismatch = "skuSeatMismatch";
        public const string CoworkFluencyMissingAll = "coworkFluencyMissingAll";
        public const string CoworkFluencyPartial = "coworkFluencyPartial";
        public const string CoworkSliceNotAssessed = "coworkSliceNotAssessed";
        public const string CoworkReadinessCapped = "coworkReadinessCapped";
        public const string CoworkSliceBeyondLicensedCap = "coworkSliceBeyondLicensedCap";
        public const string CouldNotLoad = "couldNotLoad";
        public const string ReclaimCaveat = "copilotAdoption.server.reclaimCaveat";
    }

    public static class CopilotAdoptionWarnings
    {
        private static readonly Dictionary<string, string> Templates = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { CopilotAdoptionWarningKeys.NoLicenceInformation, "No licence information has been imported, so Copilot licences cannot be identified. Enable the user metadata import to use this tool." },
            { CopilotAdoptionWarningKeys.NoCopilotLicences, "No Microsoft 365 Copilot licences were found in this tenant. Adoption cannot be reported until at least one Copilot licence is assigned and the user import has run." },
            { CopilotAdoptionWarningKeys.CopilotBackfillPending, "Some Copilot interactions have not finished being upgraded to the new reporting format, so every Copilot figure below is currently too low. This repairs itself automatically on the next few import cycles - re-run this report once the importer has caught up. If it persists, check that the Office 365 activity importer web job is running." },
            { CopilotAdoptionWarningKeys.CopilotUsageReportConcealed, "This tenant has 'concealed user information' enabled, so Microsoft's per-user Copilot report returns hashed identities and cannot be used. Per-user figures below come from the Copilot audit log, which is unaffected by that setting." },
            { CopilotAdoptionWarningKeys.NoCopilotData, "Neither the Copilot audit import nor Microsoft's Copilot usage report has any data for this period, so every licensed user will appear as unused. Check the Health page before acting on these numbers." },
            { CopilotAdoptionWarningKeys.AuditMissingUsingUsageReport, "The Copilot audit import has no data for this period, so per-user engagement is derived from Microsoft's own usage report. That report covers Microsoft's aggregation window rather than the period selected here, and excludes unlicensed Copilot Chat use entirely." },
            { CopilotAdoptionWarningKeys.AgentInventoryCapped, "The agent inventory was capped at {maxAgents} agents, so the agent figures are a floor rather than a total." },
            { CopilotAdoptionWarningKeys.AgentReachTooLarge, "More than {maxRows} combinations of agent and person were used in this period, so agent breadth, depth and reach were not calculated rather than calculated from part of them." },
            { CopilotAdoptionWarningKeys.UnlicensedUsageCapped, "Unlicensed Copilot usage was capped at {maxUsers} users, so those figures are a floor rather than a total." },
            { CopilotAdoptionWarningKeys.LicensedUserDetailCapped, "Only the first {maxUsers} licensed users were analysed. The figures below therefore describe that subset, not the whole tenant. The subset is ordered by internal user id for reproducibility, so the oldest user records are over-represented and the newest user records are excluded first." },
            { CopilotAdoptionWarningKeys.LicensedUsersSubset, "This tenant holds {licensedUsers} Copilot licences, but only {scoredUsers} users could be analysed in one pass. Every rate and breakdown below describes those {scoredUsers} users, not the whole tenant - they are not tenant-wide figures and must not be quoted as such. Because the drill-down query is ordered by internal user id, the oldest user records are over-represented and the newest joiners or newly onboarded subsidiaries are excluded first; the subset is reproducible, but not representative." },
            { CopilotAdoptionWarningKeys.ScopedLicensedUsersNotAnalysed, "The analysis covers only the first {maxUsers} of this tenant's Copilot licence holders, and this view selects licence holders beyond that limit ({count} of them), so every figure below leaves them out. The limit follows internal user id, so it is the newest user records that are missed, and a filtered view can be made up largely or entirely of them. Treat these figures as a partial count of this view, not as its total." },
            { CopilotAdoptionWarningKeys.LicenceOpportunitiesNoSources, "Licence opportunities need either the Copilot audit import or the Microsoft 365 usage reports. Neither has data, so no candidates can be identified." },
            { CopilotAdoptionWarningKeys.LicenceCandidatesAuditOnly, "The Microsoft 365 usage reports are not available, so licence candidates are ranked only on unlicensed Copilot Chat use. Heavy Microsoft 365 users who have never tried Copilot will not appear." },
            { CopilotAdoptionWarningKeys.CoworkReadinessNoSources, "Cowork readiness needs the Copilot audit import or the Microsoft 365 usage reports. Neither has data for this period, so no readiness assessment is possible." },
            { CopilotAdoptionWarningKeys.CoworkM365UsageMissing, "The Microsoft 365 workload reports are unverified. Coordination load and workload-fit classifications are unavailable, not zero. Check daily usage-report imports and durable runtime state." },
            { CopilotAdoptionWarningKeys.WorkloadCoverageUnverified, "Daily import outcomes do not verify every workload for the assessed period. Missing values are unknown, not zero. Workload-fit classifications are withheld. Licence estimates can use available activity with a partial-data caveat; Cowork forecasts remain withheld. Legacy completion stamps cannot establish this coverage." },
            { CopilotAdoptionWarningKeys.CoworkAuditMissing, "The Copilot audit import has no data for this period. Cowork interactions come only from the Copilot audit log, so nobody can be shown as already using Cowork, and everyone is assessed on coordination load and Copilot fluency alone." },
            { CopilotAdoptionWarningKeys.UsageReportSourcedUsers, "{count} licensed user{userPlural} ({percentage}%) were scored from Microsoft's Copilot usage report because the audit import had no per-user signal for them. Their Microsoft prompt counts are not added to audit interaction totals, concentration, intensity or licensed/unlicensed interaction comparisons." },
            { CopilotAdoptionWarningKeys.UsageReportWindowMismatch, "Microsoft's pinned Copilot usage-report period is D{reportDays}, but this analysis window is D{analysisDays}. A report whose last activity predates this window supplies historical evidence only, not current activity or habit. Other report-sourced rows retain report-native counters: an in-window or missing last-activity date does not establish how many prompts or active days belong to this window. These rows remain in the population rather than becoming never used. A report-sourced PROBABLE reclaim is held back for window mismatch, outside reclaimable-seat totals; certain (disabled-account) seats are not, because disabling is not an inference from absent use." },
            { CopilotAdoptionWarningKeys.LicenceHistoryUnavailableForRange, "Licence assignment history is not available yet, so this date range is scored against today's Copilot seat holders. People who held a seat during the range but no longer hold one are missing, and people licensed only after the range may be included." },
            { CopilotAdoptionWarningKeys.LicenceHistoryPartialForRange, "Licence assignment history starts on {historyStart}. Seat holders before that date are reconstructed from seeded rows held at the first history refresh, so people whose seat was removed earlier are missing, and people first licensed after the selected period may be included from the range start." },
            { CopilotAdoptionWarningKeys.PastRangeNamedListsHidden, "This period does not end today, so named reclaim and recommendation lists and their exports are hidden. Counts remain visible; named action lists are only shown for periods ending today." },
            { CopilotAdoptionWarningKeys.CurrentOrgDataForPastRange, "Department, manager, country, office, company, account status and reclaim exclusions are today's values, not historical values for the selected period." },
            { CopilotAdoptionWarningKeys.AgentInventoryAsOfNow, "The agent inventory - the agents listed, their health verdicts and agent use by department - remains an as-of-now view even when the reporting period is historical. Active agents, agent users and interactions per agent user describe the selected period." },
            { CopilotAdoptionWarningKeys.AgentPeriodFiguresUnavailable, "The Copilot audit log holds nothing for this period, so its active agents, agent interactions and interactions per agent user are left blank rather than taken from the agent inventory, which describes the latest weeks and not this period." },
            { CopilotAdoptionWarningKeys.CoworkEligibilityUnknown, "Cowork use is shown as a number of people, not as a percentage. Working out a percentage needs the number of people allowed to use Cowork. That is decided by your spending policies that include Cowork, not by the number of Copilot licences, and this tool can't read those policies. The Cowork entry in the Microsoft 365 admin centre (Agents > All Agents) no longer controls access, so it isn't used as a substitute. This is expected and needs no action." },
            { CopilotAdoptionWarningKeys.PurchasedSeatsUnknown, "Purchased and unassigned Copilot seats are unknown because Graph subscribedSkus/prepaidUnits has not been imported. Grant Organization.Read.All and rerun the user metadata import; the report deliberately does not show zero for unassigned seats when the purchase inventory is missing." },
            { CopilotAdoptionWarningKeys.SkuSeatMismatch, "Purchased and assigned Copilot seats disagree for {skuName}: Graph reports {purchased} purchased but {assigned} assigned, so unassigned seats are shown as Unknown rather than zero." },
            { CopilotAdoptionWarningKeys.CoworkFluencyMissingAll, "Cowork readiness was measured, but the licensed-user analysis it takes Copilot fluency from did not complete, so the tab could not be scored. This is NOT a missing usage report import - the Cowork signals imported fine. Check the Health page and re-run." },
            { CopilotAdoptionWarningKeys.CoworkFluencyPartial, "Cowork readiness: {withoutFluency} of {total} seat holders were scored without a Copilot fluency figure, because they fall outside the {maxLicensed}-row licensed-user analysis this tab joins against. Their fluency reads as 0 rather than as unknown, so they band lower than they should - most will show as \"build fluency first\". Treat the tier of those rows as unreliable; the rest of the tab is unaffected." },
            { CopilotAdoptionWarningKeys.CoworkSliceNotAssessed, "Cowork readiness scores at most {maxUsers} seat holders, ranked by coordination load (when the Copilot audit log is imported, anyone it shows already using Cowork is taken first), and this tenant reached that limit. Nobody in this filtered population made the list, so there is nothing to show here. This is NOT a missing import: the Cowork assessment ran. Widen the filter, or read the Cowork tab for the whole tenant." },
            { CopilotAdoptionWarningKeys.CoworkReadinessCapped, "Cowork readiness scores at most {maxUsers} seat holders, ranked by coordination load (when the Copilot audit log is imported, anyone it shows already using Cowork is taken first), and this tenant reached that limit. Every count on this tab describes the seat holders who made the list, not all of them; those left out are the ones with the least coordination load, who are the least likely Cowork candidates." },
            { CopilotAdoptionWarningKeys.CoworkSliceBeyondLicensedCap, "Cowork readiness can't be scored for this view: every seat holder in it that the Cowork assessment reached ({total}) falls outside the {maxLicensed}-row licensed-user analysis this tab takes Copilot fluency from. That limit follows internal user id, so it is the newest user records that are missed, and a filtered view can be made up entirely of them. This is NOT a failed import or query - both ran. Read the Cowork tab for the whole tenant, or widen the filter." },
            { CopilotAdoptionWarningKeys.CouldNotLoad, "Could not load {description}: {message}" },
        };

        public static IReadOnlyDictionary<string, string> EnglishTemplates => Templates;

        public static string RenderEnglish(string key, IDictionary<string, object> values = null)
        {
            string template;
            if (!Templates.TryGetValue(key, out template)) return key;
            var rendered = template;
            if (values == null) return rendered;
            foreach (var value in values)
            {
                rendered = rendered.Replace("{" + value.Key + "}", FormatEnglish(value.Value));
            }
            return rendered;
        }

        public static CopilotAdoptionWarningDetail Detail(string key, IDictionary<string, object> values = null)
        {
            return new CopilotAdoptionWarningDetail
            {
                Key = key,
                Values = values == null
                    ? new Dictionary<string, object>(StringComparer.Ordinal)
                    : new Dictionary<string, object>(values, StringComparer.Ordinal),
            };
        }

        public static void Add(List<string> warnings, List<CopilotAdoptionWarningDetail> details, string key, IDictionary<string, object> values = null)
        {
            warnings.Add(RenderEnglish(key, values));
            details.Add(Detail(key, values));
        }

        public static void Add(CopilotAdoptionSummary summary, string key, IDictionary<string, object> values = null)
        {
            Add(summary.Warnings, summary.WarningDetails, key, values);
        }

        private static string FormatEnglish(object value)
        {
            if (value == null) return string.Empty;
            if (value is DateTime) return ((DateTime)value).ToString("d MMM yyyy", CultureInfo.GetCultureInfo("en-GB"));
            if (value is double) return ((double)value).ToString("N1", CultureInfo.GetCultureInfo("en-GB"));
            if (value is float) return ((float)value).ToString("N1", CultureInfo.GetCultureInfo("en-GB"));
            if (value is decimal) return ((decimal)value).ToString("N1", CultureInfo.GetCultureInfo("en-GB"));
            if (value is int) return ((int)value).ToString("N0", CultureInfo.GetCultureInfo("en-GB"));
            if (value is long) return ((long)value).ToString("N0", CultureInfo.GetCultureInfo("en-GB"));
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }
}
