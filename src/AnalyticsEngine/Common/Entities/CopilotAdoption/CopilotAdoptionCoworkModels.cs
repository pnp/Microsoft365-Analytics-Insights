using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace Common.Entities.CopilotAdoption
{
    /// <summary>
    /// One Copilot seat holder's raw Cowork-readiness signals, exactly as the database returns them.
    ///
    /// Kept separate from the scored row for the same reason
    /// <see cref="LicensedUserUsageRow"/> is: the scoring rules can then be unit-tested against
    /// hand-written inputs with no database involved.
    /// </summary>
    public class CoworkReadinessSignalRow
    {
        public int UserId { get; set; }

        public string UserPrincipalName { get; set; }

        public string Mail { get; set; }

        /// <summary>
        /// The organisation this person belongs to, derived once when the rows are loaded rather than
        /// re-parsed from the UPN on every filtered request. See <see cref="CopilotAdoptionEmailDomain"/>.
        /// </summary>
        public string EmailDomain { get; set; }

        public string Department { get; set; }

        public string JobTitle { get; set; }

        public string Country { get; set; }

        public string OfficeLocation { get; set; }

        public string CompanyName { get; set; }

        public string ManagerUserPrincipalName { get; set; }

        public bool? AccountEnabled { get; set; }

        #region Cowork usage (evidence, from the Copilot audit log)

        /// <summary>Cowork interactions inside the reporting window.</summary>
        public long CoworkInteractions { get; set; }

        /// <summary>
        /// Distinct calendar days inside the window with at least one Cowork interaction.
        ///
        /// This, not <see cref="CoworkInteractions"/>, is what decides whether use is regular: a single
        /// afternoon of experimentation can produce a large interaction count and is not adoption.
        /// </summary>
        public int CoworkActiveDays { get; set; }

        /// <summary>Most recent Cowork interaction inside the window.</summary>
        public DateTime? LastCoworkInteractionUtc { get; set; }

        #endregion

        #region Microsoft 365 coordination load (per active day)

        /// <summary>Teams chat + channel messages on a typical active day.</summary>
        public long TeamsMessages { get; set; }

        /// <summary>Teams meetings attended + organised on a typical active day.</summary>
        public long TeamsMeetings { get; set; }

        public long EmailsSent { get; set; }

        public long EmailsRead { get; set; }

        /// <summary>SharePoint + OneDrive files viewed or edited on a typical active day.</summary>
        public long FilesViewedOrEdited { get; set; }

        /// <summary>Most recent activity date across the Microsoft 365 usage reports.</summary>
        public DateTime? LastM365ActivityUtc { get; set; }

        #endregion

        #region The work Cowork could take on (per active day, UNROUNDED)

        /// <summary>
        /// Meetings organised on a typical active day - Teams' <c>meetings_organized_count</c> - unrounded.
        ///
        /// <para>The coordination-load figures above are rounded to whole numbers per active day, which is
        /// harmless for a 0-100 score and wrong for a volume: someone who organises two meetings a week
        /// averages 0.4 a day, and rounding models them as organising none. These five feed the Cowork
        /// estimate (<see cref="CoworkActivities"/>) and stay floats from the query to the sum.</para>
        /// </summary>
        public double MeetingsOrganisedPerActiveDay { get; set; }

        /// <summary>Meetings attended on a typical active day - Teams' <c>meetings_attended_count</c> - unrounded.</summary>
        public double MeetingsAttendedPerActiveDay { get; set; }

        /// <summary>
        /// Teams chat plus channel messages on a typical active day, unrounded. Channel messages
        /// (<c>team_chat_count</c>) already include the posts and replies Microsoft also reports
        /// separately, so those are not added a second time.
        /// </summary>
        public double ChatAndChannelMessagesPerActiveDay { get; set; }

        /// <summary>Emails sent on a typical active day - Outlook's <c>email_send_count</c> - unrounded.</summary>
        public double EmailsSentPerActiveDay { get; set; }

        /// <summary>SharePoint plus OneDrive files viewed or edited on a typical active day, unrounded.</summary>
        public double FilesPerActiveDay { get; set; }

        #endregion

        /// <summary>
        /// The user's Copilot engagement score, carried across from the licensed-user analysis rather than
        /// recomputed here.
        ///
        /// Deliberately populated in memory from the already-scored
        /// <see cref="LicensedUserAdoptionRow"/> set instead of being re-derived in this query. Two
        /// independent implementations of the engagement score would eventually disagree, and a page that
        /// showed a user as Established on one tab and not fluent enough on another would be indefensible.
        /// </summary>
        public double AdoptionScore { get; set; }

        /// <summary>Distinct Copilot agents used inside the window, carried across with the score.</summary>
        public int AgentsUsed { get; set; }

        /// <summary>Whether the user was active in Copilot at all inside the window.</summary>
        public bool CopilotActive { get; set; }

        /// <summary>
        /// Copilot Studio Credits billed to this user in the window, where the optional per-user import
        /// has rows for them.
        ///
        /// <b>Null means "not attributable", never zero.</b> This is Copilot Studio usage from that
        /// import, not Cowork usage or spend. Cowork billing is managed separately in the Microsoft 365
        /// admin center.
        /// </summary>
        public decimal? TotalCopilotCredits { get; set; }
    }

    /// <summary>
    /// A Copilot seat holder with the Cowork readiness maths applied. This is what the UI lists and the
    /// CSV exports.
    /// </summary>
    public class CoworkReadinessRow
    {
        [JsonProperty("userId")]
        public int UserId { get; set; }

        [JsonProperty("userPrincipalName")]
        public string UserPrincipalName { get; set; }

        [JsonProperty("mail")]
        public string Mail { get; set; }

        /// <summary>The organisation this person belongs to. See <see cref="CopilotAdoptionEmailDomain"/>.</summary>
        [JsonProperty("emailDomain")]
        public string EmailDomain { get; set; }

        [JsonProperty("department")]
        public string Department { get; set; }

        [JsonProperty("jobTitle")]
        public string JobTitle { get; set; }

        [JsonProperty("country")]
        public string Country { get; set; }

        [JsonProperty("officeLocation")]
        public string OfficeLocation { get; set; }

        [JsonProperty("companyName")]
        public string CompanyName { get; set; }

        [JsonProperty("manager")]
        public string ManagerUserPrincipalName { get; set; }

        [JsonProperty("accountEnabled")]
        public bool? AccountEnabled { get; set; }

        #region Cowork use (interactions, from the Copilot audit log)

        // Interactions, not tasks. The Copilot audit log records Cowork interactions. Microsoft's own unit, the
        // Cowork task, is reported in its Cowork usage report, which Microsoft publishes in the Microsoft 365
        // admin centre (Copilot > Cowork > Usage) and not through Microsoft Graph, so it is not imported (#692).
        // The two are different units and are never compared.

        [JsonProperty("coworkInteractions")]
        public long CoworkInteractions { get; set; }

        [JsonProperty("coworkActiveDays")]
        public int CoworkActiveDays { get; set; }

        [JsonProperty("lastCoworkInteractionUtc")]
        public DateTime? LastCoworkInteractionUtc { get; set; }

        /// <summary>True when the Copilot audit log shows at least one Cowork interaction in the window.</summary>
        [JsonProperty("usedCowork")]
        public bool UsedCowork { get; set; }

        /// <summary>True when Cowork use clears <see cref="CopilotAdoptionOptions.CoworkRegularMinActiveDays"/>.</summary>
        [JsonProperty("regularCoworkUser")]
        public bool RegularCoworkUser { get; set; }

        #endregion

        #region The two axes

        /// <summary>
        /// Coordination load, 0-100: how much delegable, multi-step coordination work this person carries.
        /// The x-axis of the quadrant.
        /// </summary>
        [JsonProperty("coordinationLoadScore")]
        public double? CoordinationLoadScore { get; set; }

        [JsonProperty("workloadUnavailableReason")]
        public string WorkloadUnavailableReason { get; set; }

        /// <summary>
        /// Copilot fluency, 0-100: the engagement score plus a bounded agent-familiarity uplift. The
        /// y-axis of the quadrant.
        /// </summary>
        [JsonProperty("fluencyScore")]
        public double FluencyScore { get; set; }

        /// <summary>Engagement score before the agent-familiarity uplift, so the uplift is auditable.</summary>
        [JsonProperty("adoptionScore")]
        public double AdoptionScore { get; set; }

        [JsonProperty("agentsUsed")]
        public int AgentsUsed { get; set; }

        #endregion

        #region Coordination-load components

        [JsonProperty("collaborationScore")]
        public double? CollaborationScore { get; set; }

        [JsonProperty("meetingScore")]
        public double? MeetingScore { get; set; }

        [JsonProperty("emailScore")]
        public double? EmailScore { get; set; }

        [JsonProperty("documentScore")]
        public double? DocumentScore { get; set; }

        [JsonProperty("teamsMessages")]
        public long? TeamsMessages { get; set; }

        [JsonProperty("teamsMeetings")]
        public long? TeamsMeetings { get; set; }

        [JsonProperty("emailsSent")]
        public long? EmailsSent { get; set; }

        [JsonProperty("emailsRead")]
        public long? EmailsRead { get; set; }

        [JsonProperty("filesViewedOrEdited")]
        public long? FilesViewedOrEdited { get; set; }

        [JsonProperty("lastM365ActivityUtc")]
        public DateTime? LastM365ActivityUtc { get; set; }

        #endregion

        #region The work Cowork could take on - model inputs, not serialised

        // Carried across from the signal row for the Cowork estimate, and deliberately kept out of the
        // API: they are the unrounded twins of the per-active-day figures above, so serialising them would
        // put two figures for "emails sent" on every row that disagree in the decimals - and the estimate
        // they feed is a cohort-level model, never a per-person one (CsvSchema_OmitsThePerUserModelledEstimate).

        [JsonIgnore]
        public double MeetingsOrganisedPerActiveDay { get; set; }

        [JsonIgnore]
        public double MeetingsAttendedPerActiveDay { get; set; }

        [JsonIgnore]
        public double ChatAndChannelMessagesPerActiveDay { get; set; }

        [JsonIgnore]
        public double EmailsSentPerActiveDay { get; set; }

        [JsonIgnore]
        public double FilesPerActiveDay { get; set; }

        #endregion

        /// <summary>
        /// Which population this user is in: see <see cref="CopilotAdoptionScoring.CoworkTiers"/>.
        /// </summary>
        [JsonProperty("tier")]
        public string Tier { get; set; }

        /// <summary>Short display label for <see cref="Tier"/>.</summary>
        [JsonProperty("tierLabel")]
        public string TierLabel { get; set; }

        /// <summary>
        /// Whether this row's tier rests on observed Cowork use (<c>evidence</c>) or on an inference from
        /// workload and Copilot fluency (<c>inference</c>).
        ///
        /// Exported as its own field rather than left implicit in the tier name because the distinction is
        /// the entire basis on which a reader should weigh the row - and because
        /// <see cref="LicenceOpportunityRow.QualificationTier"/> already established that a
        /// "recommended" flag which hides its provenance is not good enough for a spend decision.
        /// </summary>
        [JsonProperty("basis")]
        public string Basis { get; set; }

        /// <summary>
        /// True when this user should be scoped into the Cowork spending policy now. Covers both the
        /// prime candidates and the people already using Cowork, since removing a current user from scope
        /// would break them.
        /// </summary>
        [JsonProperty("recommendForPolicy")]
        public bool RecommendForPolicy { get; set; }

        /// <summary>Plain-English justification, safe to paste into a rollout request.</summary>
        [JsonProperty("rationale")]
        public string Rationale { get; set; }

        /// <summary>
        /// All Copilot Credits billed to this user in the window, or null for "not attributable".
        ///
        /// <b>Not a Cowork figure.</b> This is Copilot Studio usage from the optional per-user import.
        /// Null is rendered as "not attributable" rather than as zero, which would read as "this user
        /// has no Copilot Studio usage".
        /// </summary>
        [JsonProperty("totalCopilotCredits")]
        public decimal? TotalCopilotCredits { get; set; }
    }

    /// <summary>One point of the readiness quadrant: a department placed on the two axes.</summary>
    public class CoworkQuadrantPoint
    {
        [JsonProperty("segment")]
        public string Segment { get; set; }

        /// <summary>Copilot seats in the segment - the bubble size.</summary>
        [JsonProperty("licensedUsers")]
        public int LicensedUsers { get; set; }

        [JsonProperty("coordinationLoadScore")]
        public double CoordinationLoadScore { get; set; }

        [JsonProperty("fluencyScore")]
        public double FluencyScore { get; set; }

        /// <summary>Users in this segment already using Cowork regularly.</summary>
        [JsonProperty("regularCoworkUsers")]
        public int RegularCoworkUsers { get; set; }

        /// <summary>Users in this segment in the prime-candidate tier.</summary>
        [JsonProperty("primeCandidates")]
        public int PrimeCandidates { get; set; }
    }

    /// <summary>
    /// One department's Cowork rollout position, ordered so an executive can sequence a rollout by
    /// business unit rather than reading a flat list of thousands of people.
    /// </summary>
    public class CoworkSegmentRow
    {
        [JsonProperty("segment")]
        public string Segment { get; set; }

        [JsonProperty("licensedUsers")]
        public int LicensedUsers { get; set; }

        [JsonProperty("primeCandidates")]
        public int? PrimeCandidates { get; set; }

        /// <summary>Prime candidates as a share of the segment's seats.</summary>
        [JsonProperty("primeCandidateRatePct")]
        public double? PrimeCandidateRatePct { get; set; }

        [JsonProperty("regularCoworkUsers")]
        public int RegularCoworkUsers { get; set; }

        [JsonProperty("coworkAdoptionPct")]
        public double CoworkAdoptionPct { get; set; }

        [JsonProperty("averageCoordinationLoad")]
        public double? AverageCoordinationLoad { get; set; }

        /// <summary>
        /// Null - never 0 - only for a reader without See PII, when one to four active people make it or it would give
        /// such a department's back (#844). The department is then left out of the readiness quadrant.
        /// </summary>
        [JsonProperty("averageFluency")]
        public double? AverageFluency { get; set; }

        /// <summary>The people behind <see cref="AverageFluency"/>, and those of them it was raised for because they used an agent. Never serialised (#844).</summary>
        [JsonIgnore]
        internal int FluentPeople { get; set; }

        [JsonIgnore]
        internal int CoordinationPeople { get; set; }

        [JsonIgnore]
        internal int AgentUplifts { get; set; }

        /// <summary>A copy, so a reader's trimmed summary never edits the cached row.</summary>
        internal CoworkSegmentRow Clone() => (CoworkSegmentRow)MemberwiseClone();
    }

    /// <summary>One Cowork tier with how many seat holders are in it.</summary>
    public class CoworkTierSummary
    {
        [JsonProperty("code")]
        public string Code { get; set; }

        [JsonProperty("label")]
        public string Label { get; set; }

        /// <summary><c>evidence</c> or <c>inference</c>.</summary>
        [JsonProperty("basis")]
        public string Basis { get; set; }

        /// <summary>What this group is and what to do about it.</summary>
        [JsonProperty("description")]
        public string Description { get; set; }

        [JsonProperty("users")]
        public int Users { get; set; }

        [JsonProperty("sharePct")]
        public double SharePct { get; set; }
    }

    /// <summary>
    /// The tenant's Copilot Studio credit-capacity snapshot.
    ///
    /// <b>This is not Cowork funding, usage or rollout headroom.</b> It is a separate Copilot Studio
    /// capacity snapshot; Cowork's usage-based billing is managed separately in the Microsoft 365
    /// admin center.
    /// </summary>
    public class CoworkCreditPosition
    {
        internal CoworkCreditPosition CopyForRetry() => (CoworkCreditPosition)MemberwiseClone();

        [JsonProperty("available")]
        public bool Available { get; set; }

        [JsonProperty("snapshotUtc")]
        public DateTime? SnapshotUtc { get; set; }

        [JsonProperty("entitled")]
        public decimal? Entitled { get; set; }

        [JsonProperty("consumed")]
        public decimal? Consumed { get; set; }

        [JsonProperty("available_credits")]
        public decimal? AvailableCredits { get; set; }

        [JsonProperty("payAsYouGoConsumed")]
        public decimal? PayAsYouGoConsumed { get; set; }

        [JsonProperty("status")]
        public string Status { get; set; }

        /// <summary>
        /// Whether any per-user credit rows exist at all. When false the UI must not render a per-user
        /// credit column, rather than rendering a column of "not attributable".
        /// </summary>
        [JsonProperty("perUserCreditsAvailable")]
        public bool PerUserCreditsAvailable { get; set; }
    }

    /// <summary>
    /// Audit facts for the assessed seat-holder population, not completed tasks or measured benefit.
    /// Active user-days sum each person's distinct active days; they are not distinct days for the cohort.
    /// </summary>
    public class CoworkObservedUsage
    {
        [JsonProperty("available")]
        public bool Available { get; set; }

        [JsonProperty("assessedUsers")]
        public int? AssessedUsers { get; set; }

        [JsonProperty("users")]
        public int? Users { get; set; }

        [JsonProperty("interactions")]
        public long? Interactions { get; set; }

        [JsonProperty("activeUserDays")]
        public long? ActiveUserDays { get; set; }

        [JsonProperty("lastInteractionUtc")]
        public DateTime? LastInteractionUtc { get; set; }

        [JsonProperty("partial")]
        public bool Partial { get; set; }

        /// <summary>
        /// Not estimated until conversation/task coverage, credit units and model provenance are validated
        /// (#897 Stage B). Neither workload volumes nor arbitrary interaction credits establish this benefit.
        /// </summary>
        [JsonProperty("assistedHours")]
        public double? AssistedHours => null;

        [JsonProperty("withheldReason", NullValueHandling = NullValueHandling.Ignore)]
        public string WithheldReason { get; set; }

        /// <summary>Shared, assessed-only and licensed-audit-only people; private privacy-floor provenance.</summary>
        [JsonIgnore]
        internal int[] AuditPopulationParts { get; set; }

    }

    /// <summary>
    /// The modelled Cowork estimate for one cohort: the time Cowork could give back ON TOP of what
    /// Microsoft 365 Copilot already saves. The new-adoption estimates select eligible people with no
    /// observed Cowork use; the legacy API forecasts still accept the complete policy audience.
    ///
    /// <b>Every hour here is derived from an assumption and none of it is measured.</b> The observed
    /// input - the work the cohort already does by hand (<see cref="Activities"/>) - is real; the share of
    /// that work handed to Cowork and the minutes saved on it are not. <see cref="Assumptions"/>
    /// travels with the numbers so no surface can render a figure without the assumption that produced
    /// it, and <see cref="IsModelled"/> exists so a consumer cannot mistake this for evidence.
    /// </summary>
    /// <remarks>
    /// <para><b>Where the time would come from, person by person.</b> Everyone in the cohort is modelled
    /// from what Microsoft's usage reports say they already do - the meetings they organise and attend,
    /// the emails they send, their Teams messages, the files they work on - each kind of work times the
    /// share of it they are assumed to hand to Cowork and the minutes Cowork saves on each piece
    /// (<see cref="CoworkActivities"/>). A flat tasks-a-person projection could not say where the time
    /// was, and modelled the busiest and the quietest person alike.</para>
    ///
    /// <para><b>Not an existing-user benefit model.</b> Legacy forecasts may model existing users'
    /// workloads for compatibility. The new-adoption forecasts exclude those users, and observed-use
    /// assisted hours remain unestimated until the evidence gates in #897 Stage B are met.</para>
    ///
    /// <para><b>Cowork only, on purpose.</b> This is the figure a tenant uses to justify Copilot
    /// Credits: the value of enabling Cowork for people who already hold a Copilot licence. It used to
    /// carry a Microsoft 365 Copilot layer as well, and most of the headline was that layer, for people
    /// whose licence already gives it back. Enabling Cowork does not unlock it, so the minutes here are
    /// Cowork's increment over Copilot alone, and the Copilot minutes size the decision they belong to -
    /// buying licences - in <see cref="LicenceValueEstimate"/>.</para>
    ///
    /// <para>No study has measured Cowork's time savings, alone or for people who already use
    /// Copilot, so every hour here rests on assumed shares and minutes, and every surface that shows it
    /// says so.</para>
    /// </remarks>
    public class CoworkValueEstimate
    {
        // The legacy API uses the same empty object for a withheld forecast and an assessed empty cohort.
        internal bool WorkloadAssessed { get; set; }

        /// <summary>Always true. Present so serialised consumers carry the caveat with the payload.</summary>
        [JsonProperty("isModelled")]
        public bool IsModelled { get; set; } = true;

        /// <summary>Seat holders the estimate covers.</summary>
        [JsonProperty("cohortUsers")]
        public int CohortUsers { get; set; }

        #region The work Cowork could take on (observed volumes, assumed shares and minutes)

        /// <summary>
        /// What the cohort already does by hand a month, one entry per kind of work, in
        /// <see cref="CoworkActivities.All"/> order - every kind is present, at zero if nobody does it.
        /// Observed: per-active-day averages from Microsoft's usage reports, times working days a month,
        /// rounded as published.
        /// </summary>
        /// <remarks>
        /// The observed input the modelled hours rest on, so Snapshot facts carries each kind of work as a
        /// row of its own (<c>coworkValueEstimate.activities.sendEmail</c>): a change in it is real even
        /// though the hours are modelled.
        /// </remarks>
        [JsonProperty("activities")]
        [SnapshotFactsBreakdown(typeof(CoworkActivities))]
        public List<CoworkActivityVolume> Activities { get; set; } = new List<CoworkActivityVolume>();

        /// <summary>
        /// Pieces of work a month the model hands to Cowork across the cohort: each volume times its
        /// share, summed, then rounded. Modelled, and not a count of Cowork tasks.
        /// </summary>
        [JsonProperty("projectedCoworkTasks")]
        public double ProjectedCoworkTasks { get; set; }

        #endregion

        #region Modelled outputs

        /// <summary>
        /// Low end of the modelled monthly hours Cowork could give back across the cohort, on top of
        /// Copilot: the high end at the conservative share of the assumptions.
        /// </summary>
        [JsonProperty("hoursPerMonthLow")]
        public double HoursPerMonthLow { get; set; }

        /// <summary>
        /// High end of the modelled monthly hours: each kind of work x its share x its minutes.
        /// </summary>
        [JsonProperty("hoursPerMonthHigh")]
        public double HoursPerMonthHigh { get; set; }

        // Deliberately no monetary figure, and no monetary figure anywhere else in this report either.
        // Epic #559 rejected an ROI calculator because a fabricated money figure discredits the measured
        // ones beside it. The idle-licence-spend figure that #553 once allowed has since been withdrawn
        // as well: it priced idle seats from a per-SKU price typed into the page header, which is not a
        // source of truth about what a tenant pays, and a money figure derived from one gets quoted in a
        // renewal negotiation as though it were. This estimate is modelled from assumed shares and
        // minutes, so pricing it would be worse again.
        //
        // The HOURS model is kept, and is the Cowork tab's headline, on the terms that make it
        // defensible: it is always labelled as modelled, it is always published as a range, its
        // assumptions are shown beside it - with the plain statement that no study has measured Cowork -
        // and the reader can replace any of them with their own figure (TimeSavedOverrides). Converting
        // it to money is still the line the epic draws.

        #endregion

        /// <summary>
        /// The assumptions used, in plain English, for display next to the numbers. Never empty when any
        /// figure above is non-zero.
        /// </summary>
        [JsonProperty("assumptions")]
        public List<string> Assumptions { get; set; } = new List<string>();
    }

    /// <summary>
    /// What one cohort already does by hand of one kind of work Cowork could take on, a month.
    /// Observed, not modelled - see <see cref="CoworkActivities"/>.
    /// </summary>
    public class CoworkActivityVolume : ISnapshotFactsBreakdownRow
    {
        /// <summary>One of the <see cref="CoworkActivities"/> keys, e.g. <c>organiseMeetings</c>.</summary>
        [JsonProperty("activity")]
        public string Activity { get; set; }

        /// <summary>The work done by hand a month by the people the estimate covers.</summary>
        [JsonProperty("volumePerMonth")]
        public double VolumePerMonth { get; set; }

        string ISnapshotFactsBreakdownRow.BreakdownMember => Activity;

        object ISnapshotFactsBreakdownRow.BreakdownValue => VolumePerMonth;
    }

    /// <summary>
    /// One cohort's input to the Cowork model: the work it does by hand. Everything the hours are computed
    /// from, so an estimate can be restated under a reader's own assumptions without re-running the
    /// analysis.
    /// </summary>
    public class CoworkTaskInputs
    {
        /// <summary>
        /// The cohort's work done by hand a month, keyed by <see cref="CoworkActivities"/> key. A kind of
        /// work that is absent counts as none.
        /// </summary>
        public IDictionary<string, double> ActivityVolumes { get; set; } = new Dictionary<string, double>(StringComparer.Ordinal);
    }

    /// <summary>A page of Cowork readiness rows, matching the shape of the other paged endpoints.</summary>
    public class CoworkReadinessPage
    {
        [JsonProperty("total")]
        public int Total { get; set; }

        [JsonProperty("skip")]
        public int Skip { get; set; }

        [JsonProperty("take")]
        public int Take { get; set; }

        [JsonProperty("rows")]
        public List<CoworkReadinessRow> Rows { get; set; } = new List<CoworkReadinessRow>();

        [JsonProperty("warnings")]
        public List<string> Warnings { get; set; } = new List<string>();

        [JsonProperty("warningDetails")]
        public List<CopilotAdoptionWarningDetail> WarningDetails { get; set; } = new List<CopilotAdoptionWarningDetail>();
    }
}
