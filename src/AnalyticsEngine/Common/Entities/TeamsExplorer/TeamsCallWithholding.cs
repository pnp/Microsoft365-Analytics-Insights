using Common.Entities.CopilotInvestment;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Common.Entities.TeamsExplorer
{
    /// <summary>
    /// The different people behind the Meetings tab's call figures that name no group - its distributions, heatmap, call types,
    /// feedback and failures - counted (<see cref="TeamsExplorerSql.CallPeople"/>, <see cref="TeamsExplorerSql.CallQualityPeople"/>)
    /// for the reader without See PII they are floored for (#844), and never sent. A call is its attendees', feedback is of
    /// whoever left it, and a failed call is everyone's who was on it.
    /// </summary>
    [RoundedAs(FigureKind.Exact)]
    public sealed class TeamsCallPeople
    {
        internal const string Cell = "cell";
        internal const string Size = "size";
        internal const string Duration = "duration";
        internal const string Period = "period";

        /// <summary>By call type: <see cref="Group"/>, <see cref="Peer"/> or <see cref="OtherType"/>.</summary>
        internal const string Type = "type";
        internal const string Group = "group";
        internal const string Peer = "peer";
        internal const string OtherType = "other";

        /// <summary>By when the call started, one row per <see cref="OutOfHours"/>, <see cref="InHours"/> and so on.</summary>
        internal const string When = "when";
        internal const string OutOfHours = "outOfHours";
        internal const string InHours = "inHours";
        internal const string Weekend = "weekend";
        internal const string Weekday = "weekday";
        internal const string WeekdayOutOfHours = "weekdayOutOfHours";
        internal const string OutOfHoursBeforeNight = "outOfHoursBeforeNight";

        internal const string Feedback = "feedback";
        internal const string Rating = "rating";
        internal const string Failure = "failure";
        internal const string FailureReason = "reason";
        internal const string FailureStage = "stage";

        // SQL Server groups a reason, stage or rating whatever its case, so a count is looked up the same way.
        private readonly Dictionary<string, int> _people = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        internal TeamsCallPeople Set(string kind, string key, int people)
        {
            _people[kind + "|" + key] = people;
            return this;
        }

        internal static TeamsCallPeople From(IEnumerable<TeamsExplorerRows.CallPeopleRow> rows)
        {
            var counts = new TeamsCallPeople();
            foreach (var row in rows) counts.Set(row.Kind, row.Key, row.People);
            return counts;
        }

        /// <summary>
        /// The people behind a figure: nobody when there is no figure, and at least one when there is, so a figure whose people
        /// were not counted - a call with no recorded attendee, or a count that failed - is treated as a small one.
        /// </summary>
        internal int Behind(string kind, string key, bool anyFigure) =>
            !anyFigure ? 0 : _people.TryGetValue(kind + "|" + key, out var people) ? Math.Max(1, people) : 1;

        /// <summary><see cref="Behind(string, string, bool)"/> for one hour of one day of the week.</summary>
        internal int Behind(TeamsHeatCell cell) =>
            Behind(Cell, (cell.DayOfWeek * 24 + cell.Hour).ToString(CultureInfo.InvariantCulture), cell.Calls > 0);
    }

    /// <summary>
    /// What the Overview's finding about calls was derived from and the people behind it, so that it can be derived again for
    /// a reader without See PII (<see cref="TeamsCallWithholding.CallFindingInputs"/>). Never sent.
    /// </summary>
    [RoundedAs(FigureKind.Exact)]
    internal sealed class TeamsCallFindingFacts
    {
        internal TeamsJudgementInputs Inputs { get; set; }

        /// <summary>The window's different organisers with a call.</summary>
        internal int Organisers { get; set; }

        /// <summary>Different attendees of a call outside working hours, of one within them, and of one outside them before the night.</summary>
        internal int OutOfHoursAttendees { get; set; }
        internal int InHoursAttendees { get; set; }
        internal int OutOfHoursBeforeNightAttendees { get; set; }
    }

    /// <summary>
    /// Which of the calls' figures a reader without See PII is not shown, because fewer than the minimum of people are behind
    /// them or because another one's could be worked out from them (#844). Every method returns new objects: the section is
    /// cached and shared between readers.
    /// </summary>
    internal static class TeamsCallWithholding
    {
        /// <summary>
        /// True when the share of calls outside working hours would single out few people: with the calls beside it, it gives
        /// the calls outside working hours, those within them and - less the night's, which are all outside - the rest of those
        /// outside. The Overview's finding is worded from the same share, so both tabs ask this.
        /// </summary>
        internal static bool AfterHoursIsSmall(int outOfHours, int inHours, int outOfHoursBeforeNight, int minimumPeople) =>
            SmallPopulations.IsSmall(outOfHours, minimumPeople)
            || SmallPopulations.IsSmall(inHours, minimumPeople)
            || SmallPopulations.IsSmall(outOfHoursBeforeNight, minimumPeople);

        /// <summary>
        /// True when "the busiest tenth of organisers" is one to <paramref name="minimumPeople"/> - 1 people, whose share of the
        /// meetings would be theirs - or when there is such a share and the organisers were not counted.
        /// </summary>
        internal static bool ConcentrationIsSmall(double? concentrationPct, int organisers, int minimumPeople) =>
            SmallPopulations.IsSmall(TeamsExplorerScoring.TopDecilePeople(Math.Max(organisers, concentrationPct > 0 ? 1 : 0)), minimumPeople);

        /// <summary>
        /// The headline figures, without those that split the calls so that a part of them is of too few people. The calls,
        /// hours and attendees themselves stay: the window as a whole has enough people, or none of this is shown.
        /// </summary>
        internal static TeamsCallKpis Kpis(TeamsCallKpis kpis, IReadOnlyList<TeamsHeatCell> cells, TeamsCallPeople people, int organisers, int minimumPeople)
        {
            bool Any(Func<TeamsHeatCell, bool> when) => cells.Any(c => c.Calls > 0 && when(c));
            bool Small(string when, bool any) => SmallPopulations.IsSmall(people.Behind(TeamsCallPeople.When, when, any), minimumPeople);

            var copy = kpis.Copy();
            if (AfterHoursIsSmall(
                people.Behind(TeamsCallPeople.When, TeamsCallPeople.OutOfHours, (kpis.AfterHoursPct ?? 0) > 0 || Any(IsOutOfHours)),
                people.Behind(TeamsCallPeople.When, TeamsCallPeople.InHours, (kpis.AfterHoursPct ?? 0) < 100 || Any(c => !IsOutOfHours(c))),
                people.Behind(TeamsCallPeople.When, TeamsCallPeople.OutOfHoursBeforeNight, Any(IsOutOfHoursBeforeNight)),
                minimumPeople))
            {
                copy.AfterHoursPct = null;
            }

            if (Small(TeamsCallPeople.Weekend, (kpis.WeekendPct ?? 0) > 0 || Any(IsWeekend))
                || Small(TeamsCallPeople.Weekday, (kpis.WeekendPct ?? 0) < 100 || Any(c => !IsWeekend(c)))
                || (copy.AfterHoursPct != null && Small(
                    TeamsCallPeople.WeekdayOutOfHours,
                    (kpis.AfterHoursPct ?? 0) > (kpis.WeekendPct ?? 0) || Any(c => IsOutOfHours(c) && !IsWeekend(c)))))
            {
                copy.WeekendPct = null;
            }

            // The two types and the calls of neither add up to the calls, so one of too few people hides both.
            var group = kpis.GroupCalls ?? 0;
            var peer = kpis.PeerToPeerCalls ?? 0;
            if (SmallPopulations.IsSmall(people.Behind(TeamsCallPeople.Type, TeamsCallPeople.Group, group > 0), minimumPeople)
                || SmallPopulations.IsSmall(people.Behind(TeamsCallPeople.Type, TeamsCallPeople.Peer, peer > 0), minimumPeople)
                || SmallPopulations.IsSmall(people.Behind(TeamsCallPeople.Type, TeamsCallPeople.OtherType, kpis.Calls > group + peer), minimumPeople))
            {
                copy.GroupCalls = null;
                copy.PeerToPeerCalls = null;
            }

            if (ConcentrationIsSmall(kpis.OrganiserConcentrationPct, organisers, minimumPeople)) copy.OrganiserConcentrationPct = null;
            return copy;
        }

        /// <summary>
        /// A distribution with its buckets of too few people folded into one row (<see cref="TeamsSmallGroups.FoldBuckets"/>).
        /// A bucket without calls is nobody's and stays, as the zero it is. When every bucket with calls is of too few people,
        /// none is left.
        /// </summary>
        internal static List<TeamsBucketRow> Buckets(List<TeamsBucketRow> rows, TeamsCallPeople people, string kind, int minimumPeople)
        {
            var counted = (rows ?? new List<TeamsBucketRow>()).Select(r => r.WithPeople(people.Behind(kind, r.Key, r.Count > 0))).ToList();
            var folded = TeamsSmallGroups.FoldBuckets(counted.Where(r => r.Count > 0).ToList(), minimumPeople, out var small);
            if (small > 0 && folded.Count == 0) return folded;

            var shown = new HashSet<string>(folded.Where(r => !r.Other).Select(r => r.Key), StringComparer.Ordinal);
            return counted.Where(r => r.Count == 0 || shown.Contains(r.Key)).Concat(folded.Where(r => r.Other)).ToList();
        }

        /// <summary>
        /// The heatmap without the hours of too few people, nor those that would give one away: the hours add up to the calls,
        /// to each time of day shown and to the shares outside working hours and at the weekend. A share that would still give
        /// away hours of too few people, with every hour within it either withheld for that or given by another total, is
        /// withheld from <paramref name="shown"/> itself.
        /// </summary>
        internal static List<TeamsHeatCell> Heatmap(
            List<TeamsHeatCell> cells, TeamsCallPeople people, List<TeamsBucketRow> periodsShown, TeamsCallKpis shown, int minimumPeople, out int withheld)
        {
            var all = cells ?? new List<TeamsHeatCell>();
            IReadOnlyList<int> Line(Func<TeamsHeatCell, bool> of) => Enumerable.Range(0, all.Count).Where(i => of(all[i])).ToList();
            string Period(TeamsHeatCell cell) => TeamsCallBuckets.KeyOf(TeamsCallBuckets.Period, cell.Hour);

            var periods = new HashSet<string>(periodsShown.Where(p => !p.Other && p.Count > 0).Select(p => p.Key), StringComparer.Ordinal);
            var behind = all.Select(people.Behind).ToList();
            while (true)
            {
                // The narrower totals first, and the calls themselves last: an hour withheld within one covers the wider ones too.
                var lines = periods.Select(p => Line(c => Period(c) == p)).ToList();
                if (periodsShown.Any(p => p.Other)) lines.Add(Line(c => !periods.Contains(Period(c))));
                var shares = lines.Count;
                if (shown.WeekendPct != null && shown.AfterHoursPct != null) lines.Add(Line(c => IsOutOfHours(c) && !IsWeekend(c)));
                if (shown.WeekendPct != null) { lines.Add(Line(IsWeekend)); lines.Add(Line(c => !IsWeekend(c))); }
                var afterHours = lines.Count;
                if (shown.AfterHoursPct != null) { lines.Add(Line(IsOutOfHours)); lines.Add(Line(c => !IsOutOfHours(c))); }
                lines.Add(Line(c => true));

                var hidden = behind.Select(p => SmallPopulations.IsSmall(p, minimumPeople)).ToArray();
                var uncovered = SmallPopulations.WithholdAcrossTotals(behind, hidden, lines, minimumPeople)
                    .Where(line => line < lines.Count - 1)
                    .ToList();
                if (uncovered.Count == 0 || (shown.WeekendPct == null && shown.AfterHoursPct == null))
                {
                    withheld = hidden.Count(h => h);
                    return all.Where((c, i) => !hidden[i]).ToList();
                }

                // A time of day is given away by an hour that is all of a share, so a share goes for it too.
                if (uncovered.Any(line => line >= shares && line < afterHours) || shown.AfterHoursPct == null) shown.WeekendPct = null;
                else shown.AfterHoursPct = null;
            }
        }

        /// <summary>
        /// The feedback and failures, each withheld when too few people left it or were on the calls that failed, and otherwise
        /// with the ratings, reasons and stages of too few people folded into one row.
        /// </summary>
        internal static TeamsCallQuality Quality(TeamsCallQuality quality, TeamsCallPeople people, int minimumPeople)
        {
            if (quality == null) return null;

            var copy = new TeamsCallQuality();
            if (SmallPopulations.IsSmall(people.Behind(TeamsCallPeople.Feedback, string.Empty, quality.FeedbackCount > 0), minimumPeople))
            {
                copy.FeedbackCount = null;
            }
            else
            {
                copy.FeedbackCount = quality.FeedbackCount;
                copy.Ratings = Buckets(quality.Ratings, people, TeamsCallPeople.Rating, minimumPeople);
            }

            if (SmallPopulations.IsSmall(people.Behind(TeamsCallPeople.Failure, string.Empty, quality.FailureCount > 0), minimumPeople))
            {
                copy.FailureCount = null;
            }
            else
            {
                copy.FailureCount = quality.FailureCount;
                copy.FailureReasons = Buckets(quality.FailureReasons, people, TeamsCallPeople.FailureReason, minimumPeople);
                copy.FailureStages = Buckets(quality.FailureStages, people, TeamsCallPeople.FailureStage, minimumPeople);
            }
            return copy;
        }

        /// <summary>
        /// What the Overview's finding about calls is worded from (<see cref="TeamsExplorerScoring.MeetingLoadFinding"/>), which
        /// is chosen by the shares outside working hours and of the busiest organisers and quotes them: a share of too few
        /// people neither chooses nor words it.
        /// </summary>
        internal static TeamsJudgementInputs CallFindingInputs(TeamsCallFindingFacts facts, int minimumPeople)
        {
            var inputs = facts.Inputs.Copy();
            if (AfterHoursIsSmall(facts.OutOfHoursAttendees, facts.InHoursAttendees, facts.OutOfHoursBeforeNightAttendees, minimumPeople))
            {
                inputs.AfterHoursPct = 0;
            }
            if (ConcentrationIsSmall(inputs.OrganiserConcentrationPct, facts.Organisers, minimumPeople))
            {
                inputs.OrganiserConcentrationPct = 0;
            }
            return inputs;
        }

        private static bool IsWeekend(TeamsHeatCell cell) => cell.DayOfWeek >= 5;

        private static bool IsOutOfHours(TeamsHeatCell cell) =>
            IsWeekend(cell) || cell.Hour < TeamsExplorerScoring.WorkingDayStartHour || cell.Hour >= TeamsExplorerScoring.WorkingDayEndHour;

        private static bool IsOutOfHoursBeforeNight(TeamsHeatCell cell) => IsOutOfHours(cell) && cell.Hour <= TeamsCallBuckets.LastHourBeforeNight;
    }
}
