using Common.Entities.CopilotInvestment;
using Common.Entities.SpoWebActivity;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Common.Entities.AgentProfile
{
    /// <summary>
    /// The agent profile for each reader: the See PII reader's lists cut to length, and the privacy floor (#844) for a reader
    /// without See PII. The built summary is cached and shared between readers, so it is never edited: every method returns
    /// a copy.
    /// </summary>
    public static class AgentProfileFloor
    {
        /// <summary>
        /// The summary for its reader. <paramref name="minimumPeople"/> is the floor for a reader without See PII, or null for
        /// a reader with it, who is given every figure. No copy, for either reader, carries
        /// <see cref="AgentProfileSummary.UnattributedTurns"/>: only the floor reads it, from <paramref name="built"/>.
        /// </summary>
        public static AgentProfileSummary ForReader(AgentProfileSummary built, int? minimumPeople)
        {
            if (built == null) throw new ArgumentNullException(nameof(built));
            if (minimumPeople.HasValue) return WithoutSmallGroups(built, minimumPeople.Value);

            var copy = built.Copy();
            copy.MinPeople = null;
            copy.UnattributedTurns = 0;
            copy.Departments = copy.Departments.Take(AgentProfileSql.TopDepartments).ToList();
            copy.MoreDepartments = built.Departments.Count > AgentProfileSql.TopDepartments;
            return copy;
        }

        /// <summary>
        /// The summary for a reader without See PII (#844). When fewer than <paramref name="minimumPeople"/> people are behind
        /// the agent's turns in the period, every figure is theirs, so all are withheld - never shown as zero. Otherwise:
        /// <list type="bullet">
        /// <item>A date with fewer than <paramref name="minimumPeople"/> people behind its turns is withheld. The period's
        /// turns less the dates shown would then be those dates' turns, and so would the turns of the date's Monday-based week
        /// less its dates shown, which the weekly agent report gives this reader. So within the date's week, and then over the
        /// period unless a date withheld already has the minimum, the shown date with the fewest people of at least the
        /// minimum is withheld with it (<see cref="SmallPopulations.WithholdOverlappingComplement"/>: one person can be
        /// behind several dates, so the dates' people are never added up; <see cref="WithoutSmallDays"/>). People per date
        /// are shown only with See PII: alongside the period's people they would give the number of people absent on a date
        /// (critique round 3, #1). So a date shown carries its turns, and its people are null.</item>
        /// <item>Departments split the people between them, before the list is cut or floored. A department of fewer than the
        /// minimum is left out, and with it the smallest department still listed, as is the smallest when the list goes on
        /// past <see cref="AgentProfileSql.TopDepartments"/> rows: what the period's people less the rows listed give back
        /// then always includes a department of at least the minimum (<see cref="WebActivitySmallGroups.WithoutSmallRows{T}"/>).
        /// Turns per department are shown only with See PII. Turns add up over dates and over departments alike, so beside
        /// the dates' turns a department's turns would give differences the floor never checks: a department's turns less
        /// those of a date only its people used the agent on can be one person's turns on a withheld date (final critique
        /// round 0, F1). So a department listed carries its people, and its turns are null.</item>
        /// </list>
        /// A turn no person can be found for counts in the turns and its date, never in a department, and it was made by an
        /// unknown number of people that could be one. So turns count as at least one person (<see cref="PeopleBehind"/>): an
        /// agent or a date whose only turns are such turns is withheld. While the period has any, the smallest department
        /// listed is left out too, even when none is small: a rule from when this reader was shown department turns, when the
        /// period's turns less the departments' would have been those turns alone. It is kept so that withholding department
        /// turns only takes figures away, and shows no department that was withheld before.
        /// <para>
        /// The guarantee: every figure shown, and every difference between figures shown in one response, nested people
        /// counts included, is of at least <paramref name="minimumPeople"/> people a person was found for. Besides the
        /// period's totals, turns are shown only per date and people only per department, so no figure of one axis is ever
        /// set against a figure of the other: the dates split the period's turns between them, the departments split its
        /// people, and the floor checks what the period less the rows of each gives back. It does not cover inference from
        /// per-person lower bounds: everyone makes at least one turn, so the period's turns less its people are at least the
        /// turns no person was found for, and exactly those turns when everyone else made one turn each. The #955 review
        /// found the same reasoning through the turns of the departments left out, which this reader is no longer shown;
        /// complement suppression allows it wherever a row carries both people and turns (a known gap, #955 review).
        /// </para>
        /// <para>
        /// Across reports (final critique round 1, C1): a week with a small date withheld always has a date of at least
        /// <paramref name="minimumPeople"/> people withheld too, or every date of that week with anyone behind it, so the
        /// weekly agent report less the dates shown never isolates a small date. A week of small dates only is then that
        /// report's own figure, held to its floor (a known gap there, #844), so it is withheld whole: every date of it in the
        /// period is listed withheld, whether anyone used the agent on it or not, and the first or last date the agent was
        /// used on is null when it falls in such a week. Listing only its dates with turns would say which days the weekly
        /// report's figure was made on, and with one such date, that date's turns (final critique round 2, C1;
        /// <see cref="WithSmallWeeksWithheldWhole"/>). A week cut by either end of the period reaches dates of another window
        /// (the gap between windows, #955); see <see cref="WithoutSmallDays"/>.
        /// </para>
        /// The copy never carries <see cref="AgentProfileSummary.UnattributedTurns"/>; the floor reads it from
        /// <paramref name="built"/>.
        /// </summary>
        public static AgentProfileSummary WithoutSmallGroups(AgentProfileSummary built, int minimumPeople)
        {
            if (built == null) throw new ArgumentNullException(nameof(built));
            if (minimumPeople < 1) throw new ArgumentOutOfRangeException(nameof(minimumPeople));

            var copy = built.Copy();
            copy.MinPeople = minimumPeople;
            copy.UnattributedTurns = 0;

            if (SmallPopulations.IsSmall(PeopleBehind(built.Users ?? 0, built.Turns ?? 0), minimumPeople))
            {
                copy.Withheld = true;
                copy.Turns = null;
                copy.Users = null;
                copy.ActiveDays = null;
                copy.FirstActiveDate = null;
                copy.LastActiveDate = null;
                copy.Trend = new List<AgentProfileDay>();
                copy.Departments = new List<AgentProfileDepartment>();
                copy.MoreDepartments = false;
                return copy;
            }

            var smallWeeks = WeeksOfSmallDatesOnly(built.Trend, minimumPeople);
            copy.Trend = WithSmallWeeksWithheldWhole(WithoutSmallDays(built.Trend, minimumPeople), smallWeeks, built.From, built.To);
            // Only repeat dates the trend actually discloses, including in a week with a mix of large and small days.
            if (!copy.Trend.Any(day => day.Date == copy.FirstActiveDate && !day.Withheld)) copy.FirstActiveDate = null;
            if (!copy.Trend.Any(day => day.Date == copy.LastActiveDate && !day.Withheld)) copy.LastActiveDate = null;
            copy.Departments = WithoutSmallDepartments(built.Departments, minimumPeople, built.UnattributedTurns, out var leftOut);
            copy.MoreDepartments = leftOut > 0 || built.Departments.Count > AgentProfileSql.TopDepartments;
            return copy;
        }

        /// <summary>
        /// The people a floor counts behind <paramref name="turns"/> that <paramref name="people"/> people were found for.
        /// Turns no person was found for were still made by someone, perhaps by one person alone, so turns with nobody found
        /// behind them count as one person - a small group - never as nobody.
        /// </summary>
        internal static int PeopleBehind(int people, long turns) => people == 0 && turns > 0 ? 1 : people;

        /// <summary>
        /// The trend with each date of too few people withheld, and the dates that protect them (see
        /// <see cref="WithoutSmallGroups"/>): first within each Monday-based week, then over the period. A withheld date stays
        /// in the list, with no figures, so the reader can tell it from a date nobody used the agent on. A date shown keeps its
        /// turns but never its people: the period's people less a date's people would be the people absent that date, which
        /// can be one to four (critique round 3, #1). Which dates are withheld is still decided on the built people per date.
        /// A new list of new rows.
        /// </summary>
        /// <remarks>
        /// The weekly agent report (<c>ReportsAPIController.BuildCopilotAgentsQuery</c>) gives this reader each Monday-based
        /// UTC week's turns of an agent five or more people used across its window, counted as these dates count them. That
        /// week's turns less the dates of the week shown here are the week's withheld dates together, so a small date is
        /// protected within its own week first (final critique round 1, C1): a week with a small date withheld then always
        /// has a date of at least <paramref name="minimumPeople"/> people withheld too, or every date of that week with anyone
        /// behind it, and the weekly report less the dates shown never isolates a small date. A week whose dates with anyone
        /// behind them are all small is withheld in full, and its turns are the weekly report's own figure, held to that
        /// report's own floor (#844); <see cref="WithoutSmallGroups"/> then lists every date of that week in
        /// the period withheld, so the list does not say which of the week's dates the figure was made on (final critique
        /// round 2, C1; <see cref="WithSmallWeeksWithheldWhole"/>). The period's active days and turns are still given, so
        /// where they leave no choice, as many active days as the period has dates, they say which dates had turns;
        /// <c>PortalPrivacyFloorTests.Registry</c> records that (hardening critique round 5, #2). A week cut by either end
        /// of the period is compared with a whole week of turns, some of them from dates outside it: those dates belong to
        /// another window, under the gap between windows already decided (#955).
        /// </remarks>
        internal static List<AgentProfileDay> WithoutSmallDays(IReadOnlyList<AgentProfileDay> days, int minimumPeople)
        {
            var all = days ?? new List<AgentProfileDay>();
            // A date whose only turns no person was found for counts as one person, so it is withheld and protected like any
            // other small date: the complement skips a withheld row with nobody behind it.
            var people = all.Select(d => PeopleBehind(d.Users ?? 0, d.Turns ?? 0)).ToList();
            var withheld = people.Select(p => SmallPopulations.IsSmall(p, minimumPeople)).ToArray();
            foreach (var week in Enumerable.Range(0, all.Count).GroupBy(i => MondayOf(all[i].Date)))
            {
                var dates = week.ToList();
                var withheldInWeek = dates.Select(i => withheld[i]).ToArray();
                SmallPopulations.WithholdOverlappingComplement(dates.Select(i => people[i]).ToList(), withheldInWeek, minimumPeople);
                for (var k = 0; k < dates.Count; k++) withheld[dates[k]] = withheldInWeek[k];
            }

            // Once any week withheld a date of at least the minimum, this adds nothing.
            SmallPopulations.WithholdOverlappingComplement(people, withheld, minimumPeople);
            return all
                .Select((day, i) => withheld[i]
                    ? new AgentProfileDay { Date = day.Date, Withheld = true }
                    : new AgentProfileDay { Date = day.Date, Turns = day.Turns, Users = null, Withheld = false })
                .ToList();
        }

        /// <summary>
        /// The Monday-based weeks whose dates with anyone behind them are all of fewer than <paramref name="minimumPeople"/>
        /// people, judged on the built people per date as <see cref="WithoutSmallDays"/> judges them. That method withholds
        /// every such date, and the weekly agent report gives this reader the week's turns, which are then those dates' alone;
        /// see <see cref="WithSmallWeeksWithheldWhole"/>.
        /// </summary>
        internal static HashSet<DateTime> WeeksOfSmallDatesOnly(IReadOnlyList<AgentProfileDay> days, int minimumPeople)
        {
            var all = days ?? new List<AgentProfileDay>();
            return new HashSet<DateTime>(all
                .Where(d => PeopleBehind(d.Users ?? 0, d.Turns ?? 0) > 0)
                .GroupBy(d => MondayOf(d.Date))
                .Where(week => week.All(d => SmallPopulations.IsSmall(PeopleBehind(d.Users ?? 0, d.Turns ?? 0), minimumPeople)))
                .Select(week => week.Key));
        }

        /// <summary>
        /// <paramref name="days"/>, from <see cref="WithoutSmallDays"/>, with each week of <paramref name="weeks"/> withheld
        /// whole: in place of that week's rows, a withheld row with no figures for every date of the week from
        /// <paramref name="from"/> to <paramref name="to"/>, whether anyone used the agent on it or not, and for any date of
        /// the week the list has outside them, so no date with turns drops out. The weekly agent report gives a reader
        /// without See PII such a week's turns, which are its small dates' alone, so listing only those dates would say which
        /// days the figure was made on, and with one such date, that date's turns (final critique round 2, C1). A new list,
        /// oldest first, as <paramref name="days"/> is.
        /// </summary>
        internal static List<AgentProfileDay> WithSmallWeeksWithheldWhole(IReadOnlyList<AgentProfileDay> days, ISet<DateTime> weeks,
            DateTime from, DateTime to)
        {
            var all = days ?? new List<AgentProfileDay>();
            if (weeks == null || weeks.Count == 0) return all.ToList();

            var result = new List<AgentProfileDay>();
            // The list is oldest first, so each week's rows are together, and the weeks come in order.
            foreach (var week in all.GroupBy(d => MondayOf(d.Date)))
            {
                if (!weeks.Contains(week.Key))
                {
                    result.AddRange(week);
                    continue;
                }

                // Each date is the week's Monday plus whole days, so it is written as the dates the build read are.
                for (var date = week.Key; date <= week.Key.AddDays(6); date = date.AddDays(1))
                {
                    var current = date;
                    if ((current >= from.Date && current <= to.Date) || week.Any(d => d.Date.Date == current))
                    {
                        result.Add(new AgentProfileDay { Date = current, Withheld = true });
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// The Monday on or before <paramref name="date"/>: the week the weekly agent report counts the date in, worked out as
        /// <c>ReportsAPIController.MondayOf</c> does.
        /// </summary>
        internal static DateTime MondayOf(DateTime date) => date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

        /// <summary>
        /// The departments a reader without See PII is shown, from a list ranked by people and read up to
        /// <see cref="AgentProfileSql.TopDepartments"/> + 1 rows long (see <see cref="WithoutSmallGroups"/>). A new list of
        /// new rows, each with its people and no turns: the built rows are cached and shared, so they are never edited.
        /// </summary>
        /// <param name="unattributedTurns">
        /// The period's turns no person was found for. While any exist and no department is left out, the smallest
        /// department listed is left out too (see <see cref="WithoutSmallGroups"/>).
        /// </param>
        /// <param name="leftOut">How many of the first <see cref="AgentProfileSql.TopDepartments"/> rows were left out.</param>
        internal static List<AgentProfileDepartment> WithoutSmallDepartments(
            IReadOnlyList<AgentProfileDepartment> ranked, int minimumPeople, long unattributedTurns, out int leftOut)
        {
            var all = ranked ?? new List<AgentProfileDepartment>();
            var listed = all.Take(AgentProfileSql.TopDepartments).ToList();
            var shown = WebActivitySmallGroups.WithoutSmallRows(listed, d => d.Users, d => d.Name, minimumPeople, out leftOut);
            if (leftOut == 0 && (all.Count > AgentProfileSql.TopDepartments || unattributedTurns > 0) && shown.Count > 0)
            {
                shown.Remove(shown.OrderBy(d => d.Users).ThenBy(d => d.Name ?? string.Empty, StringComparer.Ordinal).First());
                leftOut++;
            }

            return shown
                .Select(d => new AgentProfileDepartment { Name = d.Name, Users = d.Users, Turns = null })
                .ToList();
        }

        /// <summary>
        /// The agent's billed Copilot Studio credits for its reader, from the ledger lines that carry its key. A reader with
        /// See PII (<paramref name="seePii"/>) is given every line; a reader without it only the lines
        /// <see cref="AgentCosts.CopilotStudioLedgerFloor"/> shows, and every figure is a sum of those alone, so no total
        /// less the figures shown gives a withheld line back.
        /// </summary>
        /// <param name="anyLedgerLines">Whether the ledger holds any line, for any agent, in the period.</param>
        public static AgentProfileStudioCredits Credits(IReadOnlyList<AgentProfileCreditLine> lines, bool anyLedgerLines, bool seePii)
        {
            var all = lines ?? new List<AgentProfileCreditLine>();
            if (all.Count == 0)
            {
                return new AgentProfileStudioCredits
                {
                    State = anyLedgerLines ? AgentProfileCreditStates.NoMatchingLines : AgentProfileCreditStates.NotImported,
                };
            }

            var visible = seePii ? all.ToList() : all.Where(l => l.Shown == 1).ToList();
            var credits = new AgentProfileStudioCredits
            {
                State = AgentProfileCreditStates.Matched,
                Withheld = visible.Count == 0,
                SomeLinesWithheld = visible.Count > 0 && visible.Count < all.Count,
            };
            if (visible.Count == 0) return credits;

            credits.BilledCredits = visible.Sum(l => l.BilledCredits);
            credits.Days = visible
                .GroupBy(l => l.UsageDate.Date)
                .OrderBy(g => g.Key)
                .Select(g => new AgentProfileCreditDay { Date = g.Key, BilledCredits = g.Sum(l => l.BilledCredits) })
                .ToList();
            credits.Environments = visible
                .GroupBy(l => l.EnvironmentId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(g => new AgentProfileCreditEnvironment
                {
                    EnvironmentId = g.First().EnvironmentId,
                    EnvironmentName = g.Select(l => l.EnvironmentName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
                    BilledCredits = g.Sum(l => l.BilledCredits),
                })
                .OrderByDescending(e => e.BilledCredits)
                .ThenBy(e => e.EnvironmentId ?? string.Empty, StringComparer.Ordinal)
                .ToList();
            return credits;
        }
    }
}
