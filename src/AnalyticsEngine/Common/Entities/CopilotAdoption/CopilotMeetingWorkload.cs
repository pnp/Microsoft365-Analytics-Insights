using Common.Entities.CopilotInvestment;
using Common.Entities.State;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Common.Entities.CopilotAdoption
{
    public sealed class CopilotMeetingWorkload
    {
        internal const string Available = "available";
        internal const string NoSettledDays = "noSettledDays";
        internal const string TeamsUnverified = "teamsUnverified";
        internal const string PopulationUnknown = "populationUnknown";
        internal const string PopulationCapped = "populationCapped";
        internal const string QueryFailed = "queryFailed";
        internal const string NoQualifiers = "noQualifiers";
        internal const string Withheld = "withheld";
        internal const string Organisers = "organisers";
        internal const string Attendees = "attendees";

        [JsonProperty("status")] public string Status { get; private set; }
        [JsonProperty("fromUtc")] public DateTime FromUtc { get; private set; }
        [JsonProperty("throughUtc")] public DateTime ThroughUtc { get; private set; }
        [RoundedAs(FigureKind.Exact)] [JsonProperty("attendedMinimum")] public int AttendedMinimum { get; private set; }
        [RoundedAs(FigureKind.Exact)] [JsonProperty("organisedMinimum")] public int OrganisedMinimum { get; private set; }
        [JsonProperty("cohorts")] public IReadOnlyList<CopilotMeetingWorkloadCohort> Cohorts { get; private set; }

        private int AssessedPeople { get; set; }

        internal static CopilotMeetingWorkload Build(MeetingWorkloadSnapshot snapshot, IReadOnlyCollection<LicensedUserAdoptionRow> users)
        {
            if (snapshot == null) return null;
            var result = new CopilotMeetingWorkload
            {
                Status = snapshot.Status,
                FromUtc = snapshot.FromUtc,
                ThroughUtc = snapshot.ThroughUtc,
                AttendedMinimum = snapshot.AttendedMinimum,
                OrganisedMinimum = snapshot.OrganisedMinimum,
                AssessedPeople = users.Count,
            };
            if (snapshot.Status != Available) return result;

            var ids = new HashSet<int>(users.Select(user => user.UserId));
            var scoped = snapshot.Rows.Where(row => ids.Contains(row.UserId)).ToList();
            if (scoped.Count == 0)
            {
                result.Status = NoQualifiers;
                return result;
            }

            // Disjoint cohorts: someone who qualifies both ways is counted once, with organisers.
            result.Cohorts = new[]
            {
                CopilotMeetingWorkloadCohort.Build(Organisers, scoped.Where(row => row.Organiser).ToList()),
                CopilotMeetingWorkloadCohort.Build(Attendees, scoped.Where(row => !row.Organiser).ToList()),
            };
            return result;
        }

        internal CopilotMeetingWorkload WithoutSmallGroups(int minimumPeople)
        {
            if (Status != Available && Status != NoQualifiers) return this;

            // The assessed-seat total is already public, so consider the complement of both cohorts.
            var remainder = AssessedPeople - (Cohorts?.Sum(cohort => cohort.People) ?? 0);
            if (SmallPopulations.IsSmall(remainder, minimumPeople)
                || Cohorts?.Any(cohort => SmallPopulations.IsSmall(cohort.People, minimumPeople)) == true)
            {
                var withheld = (CopilotMeetingWorkload)MemberwiseClone();
                withheld.Status = Withheld;
                withheld.Cohorts = null;
                return withheld;
            }
            if (Cohorts == null) return this;
            var safe = (CopilotMeetingWorkload)MemberwiseClone();
            safe.Cohorts = Cohorts.Select(cohort => cohort.WithoutSmallGroups(minimumPeople)).ToArray();
            return safe;
        }
    }

    public sealed class CopilotMeetingWorkloadCohort
    {
        [JsonProperty("kind")] public string Kind { get; private set; }
        [JsonProperty("people")] public int People { get; private set; }
        [JsonProperty("observedPeople")] public int? ObservedPeople { get; private set; }
        [JsonProperty("observationWithheld")] public bool ObservationWithheld { get; private set; }
        [JsonProperty("profile")] public IReadOnlyDictionary<string, long?> Profile { get; private set; }

        private IReadOnlyDictionary<string, int> Contributors { get; set; }

        internal static CopilotMeetingWorkloadCohort Build(string kind, List<MeetingWorkloadRow> rows)
        {
            var observed = rows.Count(row => row.HasMeetingContext);
            var totals = new Dictionary<string, long?>();
            var contributors = new Dictionary<string, int>();
            foreach (var metric in MeetingWorkloadRow.Metrics)
            {
                var total = rows.Sum(metric.Value);
                // A zero in a persisted report field can also mean the source omitted the field.
                totals.Add(metric.Key, total > 0 ? total : (long?)null);
                contributors.Add(metric.Key, rows.Count(row => metric.Value(row) > 0));
            }
            return new CopilotMeetingWorkloadCohort
            {
                Kind = kind,
                People = rows.Count,
                // Settled Teams data cannot certify a zero on the audit side.
                ObservedPeople = observed > 0 ? observed : (int?)null,
                Profile = totals,
                Contributors = contributors,
            };
        }

        internal CopilotMeetingWorkloadCohort WithoutSmallGroups(int minPeople)
        {
            bool Unsafe(int people) =>
                SmallPopulations.IsSmall(people, minPeople) || SmallPopulations.IsSmall(People - people, minPeople);

            var copy = (CopilotMeetingWorkloadCohort)MemberwiseClone();
            if (ObservedPeople.HasValue && Unsafe(ObservedPeople.Value))
            {
                copy.ObservedPeople = null;
                copy.ObservationWithheld = true;
            }
            copy.Profile = Profile.ToDictionary(item => item.Key, item => Unsafe(Contributors[item.Key]) ? null : item.Value);
            return copy;
        }
    }

    internal sealed class MeetingWorkloadSnapshot
    {
        public MeetingWorkloadSnapshot(DateTime from, DateTime through)
        {
            FromUtc = from;
            ThroughUtc = through;
        }

        public DateTime FromUtc { get; }
        public DateTime ThroughUtc { get; }
        public int Days => (ThroughUtc - FromUtc).Days + 1;
        public int AttendedMinimum => Minimum(5);
        public int OrganisedMinimum => Minimum(2);
        public string Status { get; set; }
        public IReadOnlyList<MeetingWorkloadRow> Rows { get; set; }

        // Weekly rates are transparent workload cutoffs, not behavioural scores.
        private int Minimum(int occurrencesPerWeek) => (Math.Max(0, Days) * occurrencesPerWeek + 6) / 7;

        public bool IsCertified(IReadOnlyCollection<UsageReportCoverage> coverage) =>
            coverage.Any(source => source.Source == "teams" && source.IsComplete
                && source.FromUtc == FromUtc && source.ThroughUtc == ThroughUtc);
    }

    public sealed class MeetingWorkloadRow
    {
        public int UserId { get; set; }
        public bool Organiser { get; set; }
        public bool HasMeetingContext { get; set; }
        public long AdHocAttended { get; set; }
        public long AdHocOrganised { get; set; }
        public long OneTimeAttended { get; set; }
        public long OneTimeOrganised { get; set; }
        public long RecurringAttended { get; set; }
        public long RecurringOrganised { get; set; }
        public long AudioSeconds { get; set; }
        public long VideoSeconds { get; set; }
        public long ScreenShareSeconds { get; set; }

        internal static readonly IReadOnlyDictionary<string, Func<MeetingWorkloadRow, long>> Metrics =
            new Dictionary<string, Func<MeetingWorkloadRow, long>>
            {
                ["adHocAttended"] = row => row.AdHocAttended,
                ["adHocOrganised"] = row => row.AdHocOrganised,
                ["oneTimeAttended"] = row => row.OneTimeAttended,
                ["oneTimeOrganised"] = row => row.OneTimeOrganised,
                ["recurringAttended"] = row => row.RecurringAttended,
                ["recurringOrganised"] = row => row.RecurringOrganised,
                ["audioSeconds"] = row => row.AudioSeconds,
                ["videoSeconds"] = row => row.VideoSeconds,
                ["screenShareSeconds"] = row => row.ScreenShareSeconds,
            };
    }
}
