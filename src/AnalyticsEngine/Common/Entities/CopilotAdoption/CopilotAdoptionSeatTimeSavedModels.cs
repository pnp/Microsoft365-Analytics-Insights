using Newtonsoft.Json;
using System.Collections.Generic;

namespace Common.Entities.CopilotAdoption
{
    /// <summary>
    /// Modelled time Microsoft 365 Copilot has already given back to people who hold a Copilot seat.
    ///
    /// <b>Hours only, never money.</b> Counts are observed Copilot audit interactions and distinct
    /// person-meeting contexts for seat holders. Default email/document credits are based on Microsoft's
    /// Copilot assisted-hours metric definitions. That method uses duration for meeting summarisation;
    /// this import identifies neither that intent nor a reliable duration. Its meeting credit is instead
    /// an editable assumption per person-meeting context. Copilot Chat, agents and Cowork default to
    /// zero here because Microsoft does not publish a per-prompt credit for this model. Cowork is excluded
    /// altogether; existing-user Cowork benefit is not estimated.
    ///
    /// Sources: https://learn.microsoft.com/en-us/viva/insights/advanced/reference/metrics and
    /// https://learn.microsoft.com/en-us/viva/insights/org-team-insights/copilot-dashboard#details-on-the-copilot-assisted-hours-metric.
    /// </summary>
    public class SeatHolderTimeSavedEstimate
    {
        [JsonProperty("isModelled")]
        public bool IsModelled { get; set; } = true;

        [JsonProperty("cohortUsers")]
        public int CohortUsers { get; set; }

        [JsonProperty("excludedUsageReportSourcedUsers")]
        public int ExcludedUsageReportSourcedUsers { get; set; }

        [JsonProperty("observedOutlookActions")]
        public double? ObservedOutlookActions { get; set; }

        [JsonProperty("observedOfficeActions")]
        public double? ObservedOfficeActions { get; set; }

        [JsonProperty("observedTeamsMeetingActions")]
        public double? ObservedTeamsMeetingActions { get; set; }

        [JsonProperty("observedUncreditedActions")]
        public double? ObservedUncreditedActions { get; set; }

        /// <summary>
        /// True when an action count is null because one to four people did that kind of action (#844): it is withheld from a
        /// reader without See PII, and no hours here, or in a breakdown, include it. Never on a cached estimate.
        /// </summary>
        [JsonProperty("actionsWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? ActionsWithheld { get; set; }

        /// <summary>The people behind each action count, in the order the counts are declared. Never serialised.</summary>
        [JsonIgnore]
        internal int[] Contributors { get; set; }

        [JsonProperty("credits")]
        public SeatHolderTimeSavedCredits Credits { get; set; } = new SeatHolderTimeSavedCredits();

        [JsonProperty("hoursPerMonthLow")]
        [RoundedAs(FigureKind.Scaled, Of = nameof(HoursPerMonthHigh))]
        public double HoursPerMonthLow { get; set; }

        [JsonProperty("hoursPerMonthHigh")]
        public double HoursPerMonthHigh { get; set; }

        [JsonProperty("assumptions")]
        public List<string> Assumptions { get; set; } = new List<string>();

        [JsonProperty("byBand")]
        public List<SeatHolderTimeSavedSegment> ByBand { get; set; } = new List<SeatHolderTimeSavedSegment>();

        [JsonProperty("bandBreakdownWithheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? BandBreakdownWithheld { get; set; }

        [JsonProperty("byDepartment")]
        public List<SeatHolderTimeSavedSegment> ByDepartment { get; set; } = new List<SeatHolderTimeSavedSegment>();

        /// <summary>A shallow copy, so a reader's trimmed summary can replace a list without editing the cached estimate.</summary>
        internal SeatHolderTimeSavedEstimate ShallowCopy() => (SeatHolderTimeSavedEstimate)MemberwiseClone();
    }

    [RoundedAs(FigureKind.Exact)]
    public class SeatHolderTimeSavedCredits
    {
        [JsonProperty("outlookMinutesPerAction")]
        public double OutlookMinutesPerAction { get; set; }

        [JsonProperty("officeMinutesPerAction")]
        public double OfficeMinutesPerAction { get; set; }

        [JsonProperty("teamsMeetingMinutesPerAction")]
        public double TeamsMeetingMinutesPerAction { get; set; }

        [JsonProperty("uncreditedMinutesPerAction")]
        public double UncreditedMinutesPerAction { get; set; }

        [JsonProperty("lowerBoundRatio")]
        public double LowerBoundRatio { get; set; }
    }

    public class SeatHolderTimeSavedSegment
    {
        [JsonProperty("segment")]
        public string Segment { get; set; }

        [JsonProperty("cohortUsers")]
        public int CohortUsers { get; set; }

        [JsonProperty("observedOutlookActions")]
        public double? ObservedOutlookActions { get; set; }

        [JsonProperty("observedOfficeActions")]
        public double? ObservedOfficeActions { get; set; }

        [JsonProperty("observedTeamsMeetingActions")]
        public double? ObservedTeamsMeetingActions { get; set; }

        [JsonProperty("observedUncreditedActions")]
        public double? ObservedUncreditedActions { get; set; }

        [JsonProperty("hoursPerMonthLow")]
        [RoundedAs(FigureKind.Scaled, Of = nameof(HoursPerMonthHigh))]
        public double? HoursPerMonthLow { get; set; }

        [JsonProperty("hoursPerMonthHigh")]
        public double? HoursPerMonthHigh { get; set; }

        /// <summary>
        /// True when the row keeps its people but not its hours, because one to four of them did some kind of action, or
        /// because the total less the rows shown would give back a row that is withheld for that (#844).
        /// </summary>
        [JsonProperty("withheld", NullValueHandling = NullValueHandling.Ignore)]
        public bool? Withheld { get; set; }

        /// <summary>The people behind each action count, in the order the counts are declared. Never serialised.</summary>
        [JsonIgnore]
        internal int[] Contributors { get; set; }

        /// <summary>This row without the action kinds withheld from the whole population, or itself when there are none.</summary>
        internal SeatHolderTimeSavedSegment WithoutActions(bool[] hidden, SeatHolderTimeSavedCredits credits)
        {
            if (System.Array.IndexOf(hidden, true) < 0) return this;

            var copy = (SeatHolderTimeSavedSegment)MemberwiseClone();
            if (hidden[0]) copy.ObservedOutlookActions = null;
            if (hidden[1]) copy.ObservedOfficeActions = null;
            if (hidden[2]) copy.ObservedTeamsMeetingActions = null;
            if (hidden[3]) copy.ObservedUncreditedActions = null;
            var (low, high) = CopilotAdoptionScoring.SeatHolderHours(
                copy.ObservedOutlookActions, copy.ObservedOfficeActions, copy.ObservedTeamsMeetingActions,
                copy.ObservedUncreditedActions, credits);
            copy.HoursPerMonthLow = low;
            copy.HoursPerMonthHigh = high;
            return copy;
        }

        internal SeatHolderTimeSavedSegment WithoutHours()
        {
            var copy = (SeatHolderTimeSavedSegment)MemberwiseClone();
            copy.Withheld = true;
            copy.ObservedOutlookActions = null;
            copy.ObservedOfficeActions = null;
            copy.ObservedTeamsMeetingActions = null;
            copy.ObservedUncreditedActions = null;
            copy.HoursPerMonthLow = null;
            copy.HoursPerMonthHigh = null;
            return copy;
        }
    }

    internal class SeatHolderTimeSavedUserRow
    {
        public int UserId { get; set; }
        public string Department { get; set; }
        public long OutlookActions { get; set; }
        public long OfficeActions { get; set; }
        public long TeamsMeetingActions { get; set; }
        public long UncreditedActions { get; set; }
    }
}
