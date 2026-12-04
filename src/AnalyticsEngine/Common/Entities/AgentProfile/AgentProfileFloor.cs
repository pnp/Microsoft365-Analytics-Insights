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
        /// turns less the dates shown would then be those dates' turns, so the shown date with the fewest people of at least
        /// the minimum is withheld with them (<see cref="SmallPopulations.WithholdOverlappingComplement"/>: one person can be
        /// behind several dates, so the dates' people are never added up). People per date are shown only with See PII:
        /// alongside the period's people they would give the number of people absent on a date (critique round 3, #1). So a
        /// date shown carries its turns, and its people are null.</item>
        /// <item>Departments split the people between them, and add up to the period's people and turns. A department of
        /// fewer than the minimum is left out, and with it the smallest department still listed, as is the smallest when the
        /// list goes on past <see cref="AgentProfileSql.TopDepartments"/> rows: what the totals less the rows listed give back
        /// then always includes a department of at least the minimum (<see cref="WebActivitySmallGroups.WithoutSmallRows{T}"/>).</item>
        /// </list>
        /// A turn no person can be found for counts in the turns and its date, never in a department, and it was made by an
        /// unknown number of people that could be one. So turns count as at least one person (<see cref="PeopleBehind"/>): an
        /// agent or a date whose only turns are such turns is withheld, and when the period has any, the smallest department
        /// listed is left out even when none is small, so the period's turns less the departments shown are never those
        /// turns alone.
        /// <para>
        /// The guarantee: every figure shown, and every difference between figures shown in one response, nested people
        /// counts included, is of at least <paramref name="minimumPeople"/> people a person was found for. People per date
        /// are not shown to this reader, so the only people counts shown are the period's and its departments', which split
        /// the period's people between them. It does not cover inference from per-person lower
        /// bounds: everyone makes at least one turn, so when the people left out made one turn each, the turns left out can
        /// give the exact number of turns no person was found for. Complement suppression allows the same reasoning wherever
        /// it is used (a known gap, #955 review).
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

            copy.Trend = WithoutSmallDays(built.Trend, minimumPeople);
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
        /// The trend with each date of too few people withheld, and the date that protects them (see
        /// <see cref="WithoutSmallGroups"/>). A withheld date stays in the list, with no figures, so the reader can tell it
        /// from a date nobody used the agent on. A date shown keeps its turns but never its people: the period's people less
        /// a date's people would be the people absent that date, which can be one to four (critique round 3, #1). Which
        /// dates are withheld is still decided on the built people per date. A new list of new rows.
        /// </summary>
        internal static List<AgentProfileDay> WithoutSmallDays(IReadOnlyList<AgentProfileDay> days, int minimumPeople)
        {
            var all = days ?? new List<AgentProfileDay>();
            // A date whose only turns no person was found for counts as one person, so it is withheld and protected like any
            // other small date: the complement skips a withheld row with nobody behind it.
            var people = all.Select(d => PeopleBehind(d.Users ?? 0, d.Turns ?? 0)).ToList();
            var withheld = people.Select(p => SmallPopulations.IsSmall(p, minimumPeople)).ToArray();
            SmallPopulations.WithholdOverlappingComplement(people, withheld, minimumPeople);
            return all
                .Select((day, i) => withheld[i]
                    ? new AgentProfileDay { Date = day.Date, Withheld = true }
                    : new AgentProfileDay { Date = day.Date, Turns = day.Turns, Users = null, Withheld = false })
                .ToList();
        }

        /// <summary>
        /// The departments a reader without See PII is shown, from a list ranked by people and read up to
        /// <see cref="AgentProfileSql.TopDepartments"/> + 1 rows long (see <see cref="WithoutSmallGroups"/>). A new list.
        /// </summary>
        /// <param name="unattributedTurns">
        /// The period's turns no person was found for. They count in the period's turns but in no department, so while any
        /// exist and no department is left out, the period's turns less the departments shown would be exactly those turns:
        /// the smallest department listed is left out too.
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

            return shown;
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
