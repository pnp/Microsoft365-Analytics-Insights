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
        /// a reader with it, who is given every figure.
        /// </summary>
        public static AgentProfileSummary ForReader(AgentProfileSummary built, int? minimumPeople)
        {
            if (built == null) throw new ArgumentNullException(nameof(built));
            if (minimumPeople.HasValue) return WithoutSmallGroups(built, minimumPeople.Value);

            var copy = built.Copy();
            copy.MinPeople = null;
            copy.Departments = copy.Departments.Take(AgentProfileSql.TopDepartments).ToList();
            copy.MoreDepartments = built.Departments.Count > AgentProfileSql.TopDepartments;
            return copy;
        }

        /// <summary>
        /// The summary for a reader without See PII (#844). When one to <paramref name="minimumPeople"/> - 1 people used the
        /// agent in the period, every figure is theirs, so all are withheld - never shown as zero. Otherwise:
        /// <list type="bullet">
        /// <item>A date one to <paramref name="minimumPeople"/> - 1 people used the agent on is withheld. The period's turns
        /// less the dates shown would then be those dates' turns, so the shown date with the fewest people of at least the
        /// minimum is withheld with them (<see cref="SmallPopulations.WithholdOverlappingComplement"/>: one person can be
        /// behind several dates, so the dates' people are never added up).</item>
        /// <item>Departments split the people between them, and add up to the period's people and turns. A department of
        /// fewer than the minimum is left out, and with it the smallest department still listed, as is the smallest when the
        /// list goes on past <see cref="AgentProfileSql.TopDepartments"/> rows: what the totals less the rows listed give back
        /// then always includes a department of at least the minimum (<see cref="WebActivitySmallGroups.WithoutSmallRows{T}"/>).</item>
        /// </list>
        /// A turn no person can be found for describes nobody: it counts in the turns and its date, never in a department.
        /// </summary>
        public static AgentProfileSummary WithoutSmallGroups(AgentProfileSummary built, int minimumPeople)
        {
            if (built == null) throw new ArgumentNullException(nameof(built));
            if (minimumPeople < 1) throw new ArgumentOutOfRangeException(nameof(minimumPeople));

            var copy = built.Copy();
            copy.MinPeople = minimumPeople;

            if (SmallPopulations.IsSmall(built.Users ?? 0, minimumPeople))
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
            copy.Departments = WithoutSmallDepartments(built.Departments, minimumPeople, out var leftOut);
            copy.MoreDepartments = leftOut > 0 || built.Departments.Count > AgentProfileSql.TopDepartments;
            return copy;
        }

        /// <summary>
        /// The trend with each date of too few people withheld, and the date that protects them (see
        /// <see cref="WithoutSmallGroups"/>). A withheld date stays in the list, with no figures, so the reader can tell it
        /// from a date nobody used the agent on. A new list; a withheld date is a new row.
        /// </summary>
        internal static List<AgentProfileDay> WithoutSmallDays(IReadOnlyList<AgentProfileDay> days, int minimumPeople)
        {
            var all = days ?? new List<AgentProfileDay>();
            var people = all.Select(d => d.Users ?? 0).ToList();
            var withheld = people.Select(p => SmallPopulations.IsSmall(p, minimumPeople)).ToArray();
            SmallPopulations.WithholdOverlappingComplement(people, withheld, minimumPeople);
            return all
                .Select((day, i) => withheld[i] ? new AgentProfileDay { Date = day.Date, Withheld = true } : day)
                .ToList();
        }

        /// <summary>
        /// The departments a reader without See PII is shown, from a list ranked by people and read up to
        /// <see cref="AgentProfileSql.TopDepartments"/> + 1 rows long (see <see cref="WithoutSmallGroups"/>). A new list.
        /// </summary>
        /// <param name="leftOut">How many of the first <see cref="AgentProfileSql.TopDepartments"/> rows were left out.</param>
        internal static List<AgentProfileDepartment> WithoutSmallDepartments(
            IReadOnlyList<AgentProfileDepartment> ranked, int minimumPeople, out int leftOut)
        {
            var all = ranked ?? new List<AgentProfileDepartment>();
            var listed = all.Take(AgentProfileSql.TopDepartments).ToList();
            var shown = WebActivitySmallGroups.WithoutSmallRows(listed, d => d.Users, d => d.Name, minimumPeople, out leftOut);
            if (leftOut == 0 && all.Count > AgentProfileSql.TopDepartments && shown.Count > 0)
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
