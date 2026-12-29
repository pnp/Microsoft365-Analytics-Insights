using Common.Entities.CopilotInvestment;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Common.Entities.CopilotAdoption
{
    // The part of the floor that is about who is behind a whole figure - a population, a week, an agent, a kind of action -
    // rather than about one row of a breakdown beside its total.
    internal static partial class CopilotAdoptionSmallGroups
    {
        #region Populations of one to four people

        /// <summary>
        /// Every figure about a whole population of one to four people, for a reader without See PII: the active seat holders,
        /// the seat holders the audit log saw, everybody who used Copilot, the unlicensed users, the people behind one week of
        /// a trend, the people a licence estimate models, and the Champions (#844). As on the Copilot Investment page, what is
        /// left is how many people there are, never what they did. A population of nobody keeps its zeroes.
        /// </summary>
        internal static void WithholdSmallPopulations(CopilotAdoptionSummary summary, Func<CopilotAdoptionSummary> writable, int minPeople)
        {
            if (summary == null) return;

            if (SmallPopulations.IsSmall(summary.ActiveUsers, minPeople))
            {
                WithholdLicensedActivity(writable(), minPeople);
            }
            else
            {
                if (SmallPopulations.IsSmall(summary.AuditActiveUsers, minPeople))
                {
                    var copy = writable();
                    copy.InteractionTotalsWithheld = true;
                    copy.TotalInteractions = null;
                    copy.UsageByApp = new List<AdoptionCategory>();
                    copy.IntensityByDepartment = new List<AdoptionIntensityPoint>();
                }

                // Everybody active comes first, then the Champions among them. The first averages the Champions in, so with
                // theirs beside it the other active users' follows.
                var champions = summary.ScoreProfiles?.ElementAtOrDefault(1);
                if (champions != null
                    && (SmallPopulations.IsSmall(champions.Users, minPeople)
                        || SmallPopulations.IsSmall(summary.ActiveUsers - champions.Users, minPeople)))
                {
                    var copy = writable();
                    copy.ScoreProfiles = summary.ScoreProfiles.Where(p => !ReferenceEquals(p, champions)).ToList();
                    copy.ChampionProfileWithheld = true;
                }

                // The leaders' mean score is their active members' alone and, with the tenant's beside it, everybody else's.
                var leaders = summary.LeadershipComparison?.ActiveLeaders;
                if (leaders.HasValue
                    && (SmallPopulations.IsSmall(leaders.Value, minPeople) || SmallPopulations.IsSmall(summary.ActiveUsers - leaders.Value, minPeople)))
                {
                    writable().LeadershipComparison = summary.LeadershipComparison.WithoutFewActivePeople(minPeople);
                }
            }

            var unlicensed = summary.Unlicensed;
            var unlicensedUsers = unlicensed?.ActiveUsers ?? 0;

            // The resources Copilot referenced are counted over everybody the audit log saw, with a seat or without.
            if (summary.TopResourceTypes?.Count > 0 && SmallPopulations.IsSmall(summary.AuditActiveUsers + unlicensedUsers, minPeople))
            {
                var copy = writable();
                copy.TopResourceTypes = new List<AdoptionResourceTypeRow>();
                copy.ResourceTypesWithheld = true;
            }

            if (SmallPopulations.IsSmall(unlicensedUsers, minPeople))
            {
                var copy = unlicensed.ShallowCopy();
                copy.ActivityWithheld = true;
                copy.Interactions = null;
                copy.InteractionsPerUserPerMonth = null;
                copy.AgentUsers = null;
                copy.HabitBuckets = new List<AdoptionHabitBucket>();
                copy.UsageByApp = new List<AdoptionCategory>();
                copy.UsageByDepartment = new List<AdoptionCategory>();
                writable().Unlicensed = copy;
            }

            WithholdSmallWeeks(summary, writable, minPeople);
            WithholdSmallLicenceEstimates(summary, writable, minPeople);
        }

        /// <summary>What is left when one to four seat holders used Copilot: the seats, how many used it, and the idle ones.</summary>
        private static void WithholdLicensedActivity(CopilotAdoptionSummary copy, int minPeople)
        {
            copy.LicensedActivityWithheld = true;
            copy.HabitualUsers = null;
            copy.HabitRatePct = null;
            copy.AverageAdoptionScore = null;
            copy.MedianAdoptionScore = null;
            copy.TotalInteractions = null;
            copy.MicrosoftReportPromptsSubmitted = null;
            copy.MicrosoftReportAveragePromptsPerActiveUser = null;
            copy.LeadershipComparison = copy.LeadershipComparison?.WithoutFewActivePeople(minPeople);
            if (copy.SeatHolderTimeSavedEstimate != null)
            {
                copy.SeatHolderTimeSavedEstimate = null;
                copy.SeatHolderTimeSavedWithheld = true;
            }

            copy.ReportsHabitRatePctManagerActive = null;
            copy.ReportsHabitRatePctManagerInactive = null;
            copy.ReportsHabitRatePctManagerActiveLicensed = null;
            copy.ReportsHabitRatePctManagerActiveUnlicensed = null;
            copy.ReportsHabitRatePctManagerInactiveLicensed = null;
            copy.ReportsHabitRatePctManagerInactiveUnlicensed = null;
            copy.Funnel = new List<AdoptionCategory>();
            copy.BandBreakdown = new List<AdoptionCategory>();
            copy.HabitBuckets = new List<AdoptionHabitBucket>();
            copy.ActionPlan = new List<AdoptionActionSummary>();
            copy.ScoreProfiles = new List<AdoptionScoreProfile>();
            copy.UsageByApp = new List<AdoptionCategory>();
            copy.AdoptionByDepartment = new List<AdoptionSegmentRow>();
            copy.HabitByDepartment = new List<AdoptionSegmentRow>();
            copy.AdoptionByCountry = new List<AdoptionSegmentRow>();
            copy.IntensityByDepartment = new List<AdoptionIntensityPoint>();
            copy.AccountabilityRollup = new List<AccountabilityRollupRow>();
            copy.ManagerModellingByDepartment = new List<ManagerModellingSegmentRow>();
            copy.CombinedByDepartment = copy.CombinedByDepartment?
                .Select(r => r?.LicensedUsers > 0 ? WithoutLicensedSide(r, SmallGroupWithheldReasons.FewPeople, minPeople) : r)
                .ToList();
            copy.EmailDomains = copy.EmailDomains?
                .Select(r => r?.LicensedUsers > 0 ? WithoutSeatHolders(r.Clone(), SmallGroupWithheldReasons.FewPeople, minPeople) : r)
                .ToList();
        }

        /// <summary>
        /// The weeks of the trends about one to four people: the head count, and that week's interactions, whose people are the
        /// head count of the matching series. The period's interactions less its other weeks would come close to a withheld
        /// week's, so of the weeks inside the period one more goes with it.
        /// </summary>
        private static void WithholdSmallWeeks(CopilotAdoptionSummary summary, Func<CopilotAdoptionSummary> writable, int minPeople)
        {
            var volumes = summary.WeeklyVolumeTrend?.Select(series =>
            {
                var peopleSeries = series?.Name == CopilotAdoptionSql.LicensedInteractionsSeries ? CopilotAdoptionSql.ActiveLicensedUsersSeries
                    : series?.Name == CopilotAdoptionSql.UnlicensedInteractionsSeries ? CopilotAdoptionSql.ActiveUnlicensedUsersSeries
                    : null;
                if (series?.Points == null || peopleSeries == null) return series;

                var people = (summary.WeeklyTrend?.FirstOrDefault(s => s?.Name == peopleSeries)?.Points ?? new List<AdoptionTimePoint>())
                    .Where(p => p.Value > 0)
                    .GroupBy(p => p.WeekStart)
                    .ToDictionary(g => g.Key, g => (int)g.First().Value.Value);
                // Interactions in a week with no head count beside them cannot be shown to be about enough people.
                var behind = series.Points
                    .Select(p => !(p.Value > 0) ? 0 : people.TryGetValue(p.WeekStart, out var count) ? count : 1)
                    .ToList();
                var withheld = behind.Select(n => SmallPopulations.IsSmall(n, minPeople)).ToArray();
                var inPeriod = behind
                    .Select((n, i) => series.Points[i].WeekStart.AddDays(7) > summary.FromUtc && series.Points[i].WeekStart < summary.ToUtc ? n : 0)
                    .ToList();
                SmallPopulations.WithholdOverlappingComplement(inPeriod, withheld, minPeople);
                return WithoutWeeks(series, withheld);
            }).ToList();

            var headCounts = summary.WeeklyTrend?.Select(series => series?.Points == null
                ? series
                : WithoutWeeks(series, series.Points.Select(p => p.Value > 0 && p.Value < minPeople).ToArray()))
                .ToList();

            if (volumes != null && volumes.Where((s, i) => !ReferenceEquals(s, summary.WeeklyVolumeTrend[i])).Any())
                writable().WeeklyVolumeTrend = volumes;
            if (headCounts != null && headCounts.Where((s, i) => !ReferenceEquals(s, summary.WeeklyTrend[i])).Any())
                writable().WeeklyTrend = headCounts;
        }

        private static AdoptionSeries WithoutWeeks(AdoptionSeries series, bool[] withheld)
        {
            if (!withheld.Any(w => w)) return series;
            return new AdoptionSeries
            {
                Name = series.Name,
                Points = series.Points
                    .Select((p, i) => withheld[i] ? new AdoptionTimePoint { WeekStart = p.WeekStart, Withheld = true } : p)
                    .ToList(),
            };
        }

        /// <summary>
        /// The licence estimates that model one to four people. The cohorts are nested - Copilot Chat users inside the
        /// recommended candidates, those inside every candidate - so the inner one goes when the rest of the recommended are
        /// that few, and the outer one when the candidates not recommended are.
        /// </summary>
        private static void WithholdSmallLicenceEstimates(CopilotAdoptionSummary summary, Func<CopilotAdoptionSummary> writable, int minPeople)
        {
            var recommended = summary.LicenceOpportunityEstimate?.CohortUsers ?? 0;
            var chat = summary.LicenceChatUsersEstimate?.CohortUsers ?? 0;
            var all = summary.LicenceAllCandidatesEstimate?.CohortUsers ?? 0;
            var withheld = new List<string>();
            if (SmallPopulations.IsSmall(recommended, minPeople)) withheld.Add(CopilotAdoptionWithheldEstimates.Recommended);
            if (chat > 0 && (SmallPopulations.IsSmall(chat, minPeople) || SmallPopulations.IsSmall(recommended - chat, minPeople)))
                withheld.Add(CopilotAdoptionWithheldEstimates.ChatUsers);
            if (all > 0 && (SmallPopulations.IsSmall(all, minPeople) || SmallPopulations.IsSmall(all - recommended, minPeople)))
                withheld.Add(CopilotAdoptionWithheldEstimates.AllCandidates);
            if (withheld.Count == 0) return;

            var copy = writable();
            copy.LicenceEstimatesWithheld = withheld;
            if (withheld.Contains(CopilotAdoptionWithheldEstimates.Recommended)) copy.LicenceOpportunityEstimate = null;
            if (withheld.Contains(CopilotAdoptionWithheldEstimates.ChatUsers)) copy.LicenceChatUsersEstimate = null;
            if (withheld.Contains(CopilotAdoptionWithheldEstimates.AllCandidates)) copy.LicenceAllCandidatesEstimate = null;
        }

        #endregion

        #region Agents used by one to four people

        /// <summary>
        /// The agent figures about one to four people, for a reader without See PII (#844): the inventory rows, the estate's
        /// totals, the growth windows, the tenant's breadth and depth, and agent use by department.
        /// </summary>
        /// <remarks>
        /// <para>An agent that one to four people have used keeps its row, name, origin and health verdict - the inventory is
        /// how an administrator finds an agent to retire - and loses every figure. One person can use several agents, so with
        /// such a row the agent with the fewest users of those with five or more goes too
        /// (<see cref="SmallPopulations.WithholdOverlappingComplement"/>): the estate's totals less the agents shown then always
        /// hold at least five people. The reporting-period figures follow the same rule on the period's own users. Withheld
        /// rows are listed last, by name, so their place says nothing about their use, and the chart and the two headline
        /// agents are read from the rows shown.</para>
        /// <para>Use nobody was identified for has no person behind it and stays, as a zero does.</para>
        /// </remarks>
        internal static void WithholdAgentsOfFewPeople(CopilotAdoptionSummary summary, Func<CopilotAdoptionSummary> writable, int minPeople)
        {
            var source = summary?.Agents;
            if (source == null) return;

            AgentEstateSummary estate = null;
            AgentEstateSummary Estate() => estate ?? (estate = source.CopyForRetry());

            WithholdAgentRows(summary, source, Estate, writable, minPeople);
            WithholdAgentTotals(summary, source, Estate, writable, minPeople);

            bool Few(AgentGrowthWindow w) => w != null && SmallPopulations.IsSmall(w.AgentUsers ?? 0, minPeople);
            if (source.Growth?.Any(Few) == true)
                Estate().Growth = source.Growth.Select(w => Few(w) ? w.WithoutFigures() : w).ToList();

            if (source.AgentUsers.HasValue && source.UsageByDepartment?.Count > 0)
            {
                var departments = SmallestListedGroups(minPeople, (source.AgentUsers.Value, Groups(source.UsageByDepartment, c => c.Label, c => c.People)));
                if (departments.Count > 0)
                {
                    Estate().UsageByDepartment = Without(source.UsageByDepartment, c => c.Label, departments);
                    writable().SmallestGroupsWithheld = (summary.SmallestGroupsWithheld ?? new List<string>())
                        .Concat(new[] { CopilotAdoptionWithheldBreakdowns.AgentUseDepartments })
                        .ToList();
                }
            }

            if (estate != null) writable().Agents = estate;
            WithholdAgentBreadth(summary, writable, minPeople);
        }

        private static void WithholdAgentRows(
            CopilotAdoptionSummary summary, AgentEstateSummary source, Func<AgentEstateSummary> estate, Func<CopilotAdoptionSummary> writable, int minPeople)
        {
            var rows = source.Agents ?? new List<AgentUsageRow>();
            // The inventory is capped, but the period totals are not. Treat an unknown tail as
            // one withheld person in each window, even when every returned agent is large.
            var capped = rows.Count >= (summary.Options?.MaxAgents ?? CopilotAdoptionOptions.Default.MaxAgents);
            var users = rows.Select(a => a.Users ?? 0).ToList();
            if (capped) users.Add(1);
            var withheld = users.Select(n => SmallPopulations.IsSmall(n, minPeople)).ToArray();
            SmallPopulations.WithholdOverlappingComplement(users, withheld, minPeople);

            // Period use whose people were not counted cannot be shown to be about enough of them.
            var periodUsers = rows.Select(a => a.WindowUsers ?? (a.WindowInteractions > 0 && a.Users > 0 ? 1 : 0)).ToList();
            if (capped) periodUsers.Add(1);
            var periodWithheld = periodUsers.Select((n, i) => withheld[i] || SmallPopulations.IsSmall(n, minPeople)).ToArray();
            SmallPopulations.WithholdOverlappingComplement(periodUsers, periodWithheld, minPeople);

            var floored = rows.Select((a, i) =>
            {
                var licensed = a.LicensedUsers ?? 0;
                return a.ForReaderWithoutPii(withheld[i], periodWithheld[i],
                    SmallPopulations.IsSmall(licensed, minPeople) || SmallPopulations.IsSmall(users[i] - licensed, minPeople));
            }).ToList();
            if (floored.Count == 0) return;

            var copy = estate();
            if (!withheld.Any(w => w) && !periodWithheld.Any(w => w))
            {
                copy.Agents = floored;
                return;
            }

            var shown = floored.Where(a => a.FiguresWithheld != true).ToList();
            copy.Agents = shown
                .Concat(floored.Where(a => a.FiguresWithheld == true).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.AgentId))
                .ToList();

            copy.AgentsWithheld = true;
            copy.UsageByAgent = shown
                .Where(a => a.Interactions > 0)
                .OrderByDescending(a => a.Interactions)
                .Take(source.UsageByAgent?.Count ?? 0)
                .Select(a => new AdoptionCategory { Label = a.Name, Value = a.Interactions ?? 0 })
                .ToList();
            bool Shown(AgentUsageRow agent) => agent != null && shown.Any(a => a.AgentId == agent.AgentId);
            if (!Shown(CopilotAdoptionService.MostPopularAgent(rows))) copy.MostPopularAgent = null;
            if (!Shown(CopilotAdoptionService.MostVersatileAgent(rows))) copy.MostVersatileAgent = null;

            if (summary.AgentsInThreeOrMoreDepartments.HasValue)
            {
                var target = writable();
                target.AgentsInThreeOrMoreDepartments = CopilotAdoptionService.AgentsAcrossDepartments(copy.Agents);
                target.AgentsInThreeOrMoreDepartmentsUnknownOrigin = CopilotAdoptionService.UnknownOriginAgentsAcrossDepartments(copy.Agents);
            }
        }

        /// <summary>
        /// The period's agent totals, when one to four people are behind them; otherwise the split of its agent users by
        /// licence - on the estate and on the unlicensed population, which each give the other - when one side is that few.
        /// </summary>
        private static void WithholdAgentTotals(
            CopilotAdoptionSummary summary, AgentEstateSummary source, Func<AgentEstateSummary> estate, Func<CopilotAdoptionSummary> writable, int minPeople)
        {
            var users = source.AgentUsers ?? 0;
            var licensed = source.LicensedAgentUsers ?? 0;
            var unlicensed = summary.Unlicensed?.AgentUsers ?? 0;
            var totalSmall = SmallPopulations.IsSmall(users, minPeople);
            if (totalSmall)
            {
                var copy = estate();
                copy.TotalsWithheld = true;
                copy.ActiveAgents = null;
                copy.AgentUsers = null;
                copy.LicensedAgentUsers = null;
                copy.AgentInteractions = null;
                copy.InteractionsPerAgentUser = null;
            }
            else if (!SmallPopulations.IsSmall(licensed, minPeople)
                && !SmallPopulations.IsSmall(users - licensed, minPeople)
                && !SmallPopulations.IsSmall(unlicensed, minPeople))
            {
                return;
            }
            else if (source.LicensedAgentUsers.HasValue)
            {
                var copy = estate();
                copy.LicensedSplitWithheld = true;
                copy.LicensedAgentUsers = null;
            }

            if (unlicensed > 0)
            {
                var copy = summary.Unlicensed.ShallowCopy();
                copy.AgentUsers = null;
                copy.AgentUsersWithheld = true;
                writable().Unlicensed = copy;
            }
        }

        /// <summary>
        /// The tenant's agent breadth and depth, withheld when one to four people were active or used an agent. The department
        /// counts leave out the departments with one to four active people for this reader, whose own figures are withheld.
        /// </summary>
        private static void WithholdAgentBreadth(CopilotAdoptionSummary summary, Func<CopilotAdoptionSummary> writable, int minPeople)
        {
            var activeSmall = SmallPopulations.IsSmall(summary.AgentActiveUsers ?? 0, minPeople);
            var few = activeSmall || SmallPopulations.IsSmall(summary.AgentBreadthAgentUsers ?? 0, minPeople);

            if (summary.AgentBreadthReportableDepartments.HasValue
                && summary.AgentBreadthReportableDepartments != summary.AgentBreadthDepartments)
            {
                var departments = summary.AgentBreadthReportableDepartments.Value;
                var withAgentUsers = summary.AgentBreadthReportableDepartmentsWithAgentUsers ?? 0;
                var copy = writable();
                copy.AgentBreadthDepartmentsFloored = true;
                copy.AgentBreadthDepartments = departments;
                copy.AgentBreadthDepartmentsWithAgentUsers = withAgentUsers;
                copy.AgentBreadthDepartmentPct = departments > 0 ? CopilotAdoptionScoring.Percentage(withAgentUsers, departments) : (double?)null;
            }

            if (!few) return;

            var target = writable();
            target.AgentBreadthWithheld = true;
            if (activeSmall) target.AgentActiveUsers = null;
            target.AgentBreadthAgentUsers = null;
            target.AgentBreadthUserPct = null;
            target.AgentBreadthDepartmentsWithAgentUsers = null;
            target.AgentBreadthDepartmentPct = null;
            target.AgentDepthDistinctAgents = null;
            target.AgentDepthAgentsPer100ActiveUsers = null;
            target.AgentDepthInteractions = null;
            target.AgentDepthInteractionsPerActiveAgent = null;
        }

        #endregion

        #region Modelled time saved

        /// <summary>Outlook, Office and Teams meetings come first among the kinds of action; the fourth is the uncredited rest.</summary>
        private const int CreditedActionKinds = 3;

        /// <summary>
        /// The modelled time saved without the kinds of action one to four people did (#844). The hours are a credit per
        /// action, and a reader can restate them with a credit for one kind alone, so an action count is that kind's hours:
        /// a kind that few people did in the whole population is in no count and no hours; a band or department where that few
        /// did a kind keeps its people and loses its hours, with the rows the total would otherwise give it back from.
        /// </summary>
        internal static void WithholdFewContributors(CopilotAdoptionSummary summary, Func<CopilotAdoptionSummary> writable, int minPeople)
        {
            var source = summary?.SeatHolderTimeSavedEstimate;
            if (source?.Contributors == null) return;

            var hidden = source.Contributors.Select(n => SmallPopulations.IsSmall(n, minPeople)).ToArray();
            if (hidden.Take(CreditedActionKinds).Any(h => h)
                && !source.Contributors.Take(CreditedActionKinds).Where((n, kind) => n > 0 && !hidden[kind]).Any())
            {
                var copy = writable();
                copy.SeatHolderTimeSavedEstimate = null;
                copy.SeatHolderTimeSavedWithheld = true;
                return;
            }

            bool[] RowsWithheld(List<SeatHolderTimeSavedSegment> rows)
            {
                var kinds = Enumerable.Range(0, hidden.Length).Where(kind => !hidden[kind]).ToList();
                var behind = kinds.Select(kind => rows.Select(r => r?.Contributors?[kind] ?? 0).ToList()).ToList();
                var withheld = rows.Select((r, i) => behind.Any(people => SmallPopulations.IsSmall(people[i], minPeople))).ToArray();
                for (var k = 0; k < kinds.Count; k++)
                    WithholdWhatATotalWouldGiveBack(behind[k], withheld, source.Contributors[kinds[k]], minPeople);
                return withheld;
            }

            var bands = source.ByBand ?? new List<SeatHolderTimeSavedSegment>();
            var departments = source.ByDepartment ?? new List<SeatHolderTimeSavedSegment>();
            var bandsWithheld = RowsWithheld(bands);
            var departmentsWithheld = RowsWithheld(departments);
            if (!hidden.Any(h => h) && !bandsWithheld.Any(w => w) && !departmentsWithheld.Any(w => w)) return;

            var estimate = source.ShallowCopy();
            if (hidden.Any(h => h))
            {
                estimate.ActionsWithheld = true;
                if (hidden[0]) estimate.ObservedOutlookActions = null;
                if (hidden[1]) estimate.ObservedOfficeActions = null;
                if (hidden[2]) estimate.ObservedTeamsMeetingActions = null;
                if (hidden[3]) estimate.ObservedUncreditedActions = null;
                (estimate.HoursPerMonthLow, estimate.HoursPerMonthHigh) = CopilotAdoptionScoring.SeatHolderHours(
                    estimate.ObservedOutlookActions, estimate.ObservedOfficeActions, estimate.ObservedTeamsMeetingActions,
                    estimate.ObservedUncreditedActions, estimate.Credits);
            }

            List<SeatHolderTimeSavedSegment> Floor(List<SeatHolderTimeSavedSegment> rows, bool[] withheld) => rows
                .Select((row, i) => row == null ? null : withheld[i] ? row.WithoutHours() : row.WithoutActions(hidden, estimate.Credits))
                .ToList();
            estimate.ByBand = Floor(bands, bandsWithheld);
            estimate.ByDepartment = Floor(departments, departmentsWithheld);
            writable().SeatHolderTimeSavedEstimate = estimate;
        }

        /// <summary>
        /// The figures of a department, country, accountability group or email domain that only its active people make:
        /// the average score, where an idle seat counts as nothing; the interactions per licence; the frequency and
        /// intensity point; and the Cowork fluency, which starts from the score. A group with seats enough to list can have
        /// one to four active people, and each of these times its seats is then those people's own (#844). They are withheld
        /// there, and on the next smallest group while everybody's figure less the groups shown would be about that few.
        /// </summary>
        /// <remarks>
        /// Seat and active headcounts stay, but habit and suggested actions describe what those people did.
        /// The department views answer together, because a figure withheld in one is given back by another that
        /// shows it, and so do the two by country. Run last: it reads the rows the other floors left.
        /// </remarks>
        internal static void WithholdAveragesOfFewActivePeople(CopilotAdoptionSummary summary, Func<CopilotAdoptionSummary> writable, int minPeople)
        {
            if (summary == null) return;

            var dimension = CopilotAdoptionService.NormaliseAccountabilityDimension(summary.AccountabilityDimension);
            var rollupByDepartment = dimension == CopilotAdoptionAccountabilityDimensions.Department;
            var rollupByCountry = dimension == CopilotAdoptionAccountabilityDimensions.Country;
            var nobody = Enumerable.Empty<(string, int)>();
            var rollup = Groups(summary.AccountabilityRollup, r => r.Segment, r => r.ActiveUsers).ToList();

            // Three populations by department: the active seat holders, those of them the audit log saw, whose interactions
            // and intensity these are, and the ones Cowork readiness scored.
            var active = PeopleByGroup(Groups(summary.AdoptionByDepartment, r => r.Segment, r => r.ActiveUsers)
                .Concat(Groups(summary.HabitByDepartment, r => r.Segment, r => r.ActiveUsers))
                .Concat(Groups(summary.IntensityByDepartment, r => r.Segment, r => r.ActiveUsers))
                .Concat(rollupByDepartment ? rollup : nobody));
            var audited = PeopleByGroup(Groups(summary.IntensityByDepartment, r => r.Segment, r => r.ActiveUsers)
                .Concat(Groups(summary.CombinedByDepartment?.Where(r => r?.LicensedUsers != null), r => r.Segment, r => r.LicensedAuditActivePeople)));
            var fluent = PeopleByGroup(Groups(summary.CoworkByDepartment, r => r.Segment, r => r.FluentPeople));
            var usingAgents = PeopleByGroup(Groups(summary.CoworkByDepartment, r => r.Segment, r => r.AgentUplifts));
            var coordinating = PeopleByGroup(Groups(summary.CoworkByDepartment, r => r.Segment, r => r.CoordinationPeople));
            var load = GroupsOfFewPeople(minPeople, null, (summary.CoworkCoordinationPeople, coordinating));

            var scores = GroupsOfFewPeople(minPeople, null, (summary.ActiveUsers, active), (summary.CoworkFluentPeople, fluent));
            var interactions = GroupsOfFewPeople(minPeople, null, (summary.AuditActiveUsers, audited));

            // Fluency is the score plus an uplift for everybody who used an agent, so beside the score it counts them.
            var fluency = GroupsOfFewPeople(minPeople, scores, (summary.CoworkAgentUplifts, usingAgents));
            if (summary.LicensedActivityWithheld == true) fluency.UnionWith(fluent.Keys);

            // An intensity point carries both the audited people's score and their interactions; beside the average score of
            // everybody active it also gives the score of the few the audit log missed.
            var intensity = Withheld();
            intensity.UnionWith(scores);
            intensity.UnionWith(interactions);
            intensity.UnionWith(audited.Where(g => active.TryGetValue(g.Key, out var all) && SmallPopulations.IsSmall(all - g.Value, minPeople)).Select(g => g.Key));

            var countries = GroupsOfFewPeople(minPeople, null, (summary.ActiveUsers, PeopleByGroup(
                Groups(summary.AdoptionByCountry, r => r.Segment, r => r.ActiveUsers).Concat(rollupByCountry ? rollup : nobody))));
            var units = rollupByDepartment ? scores
                : rollupByCountry ? countries
                : GroupsOfFewPeople(minPeople, null, (summary.ActiveUsers, PeopleByGroup(rollup)));

            void Replace<T>(List<T> rows, Func<T, string> name, HashSet<string> withheld, Func<T, T> without, Action<CopilotAdoptionSummary, List<T>> set)
            {
                if (rows == null || !rows.Any(r => r != null && withheld.Contains(Key(name(r))))) return;
                set(writable(), rows.Select(r => r != null && withheld.Contains(Key(name(r))) ? without(r) : r).ToList());
            }

            T WithoutScore<T>(T row) where T : AdoptionSegmentRow
            {
                var copy = (T)row.CloneSegment();
                copy.AverageAdoptionScore = null;
                copy.HabitualUsers = null;
                if (copy is AccountabilityRollupRow actions)
                {
                    actions.ReclaimableSeats = actions.ReclaimCertainSeats = actions.ReclaimProbableSeats = null;
                    actions.ReclaimReviewSeats = actions.ReclaimExcludedUsers = null;
                    actions.ReclaimUsers = actions.ReengageUsers = actions.CoachUsers = actions.BroadenUsers = null;
                    actions.GrowUsers = actions.SustainUsers = actions.AdvocateUsers = null;
                    actions.ReviewUsers = actions.ExcludedUsers = actions.OpportunityUsers = null;
                }
                return copy;
            }

            Replace(summary.AdoptionByDepartment, r => r.Segment, scores, WithoutScore, (copy, rows) => copy.AdoptionByDepartment = rows);
            // A withheld value must not still rank its group between two visible values.
            Replace(summary.HabitByDepartment, r => r.Segment, scores, WithoutScore, (copy, rows) =>
                copy.HabitByDepartment = rows.OrderBy(r => !r.HabitualUsers.HasValue).ThenBy(r => r.HabitualUsers / (double)r.LicensedUsers)
                    .ThenByDescending(r => r.LicensedUsers).ThenBy(r => r.Segment, StringComparer.OrdinalIgnoreCase).ToList());
            Replace(summary.AdoptionByCountry, r => r.Segment, countries, WithoutScore, (copy, rows) => copy.AdoptionByCountry = rows);
            Replace(summary.AccountabilityRollup, r => r.Segment, units, WithoutScore, (copy, rows) =>
                copy.AccountabilityRollup = rows.OrderByDescending(r => r.OpportunityUsers).ThenByDescending(r => r.ReclaimableSeats)
                    .ThenByDescending(r => r.NeverUsedUsers).ThenBy(r => r.Segment, StringComparer.OrdinalIgnoreCase).ToList());
            Replace(summary.CombinedByDepartment, r => r.Segment, interactions, row =>
            {
                var copy = row.Clone();
                copy.InteractionsPerLicensedUser = null;
                return copy;
            }, (copy, rows) => copy.CombinedByDepartment = rows);
            var quadrantHidden = Withheld();
            quadrantHidden.UnionWith(fluency);
            quadrantHidden.UnionWith(load);
            Replace(summary.CoworkByDepartment, r => r.Segment, quadrantHidden, row =>
            {
                var copy = row.Clone();
                if (fluency.Contains(Key(row.Segment))) copy.AverageFluency = null;
                if (load.Contains(Key(row.Segment))) copy.AverageCoordinationLoad = null;
                return copy;
            }, (copy, rows) => copy.CoworkByDepartment = rows.OrderByDescending(r => r.PrimeCandidates)
                .ThenByDescending(r => r.AverageCoordinationLoad).ThenBy(r => r.Segment, StringComparer.OrdinalIgnoreCase).ToList());

            // A point has no place on a chart without the figure that is one of its axes, so it goes.
            var points = Without(summary.IntensityByDepartment, r => r.Segment, intensity);
            var quadrant = Without(summary.CoworkQuadrant, r => r.Segment, quadrantHidden);
            if (!ReferenceEquals(points, summary.IntensityByDepartment) || !ReferenceEquals(quadrant, summary.CoworkQuadrant))
            {
                var copy = writable();
                copy.IntensityByDepartment = points;
                copy.CoworkQuadrant = quadrant;
                copy.SmallestGroupsWithheld = (summary.SmallestGroupsWithheld ?? new List<string>())
                    .Concat(new[] { CopilotAdoptionWithheldBreakdowns.FewActiveDepartments })
                    .ToList();
            }

            if (SmallPopulations.IsSmall(summary.CoworkCoordinationPeople, minPeople))
                writable().CoworkAverageCoordinationLoad = null;

            if (summary.CoworkAverageFluency.HasValue
                && (summary.LicensedActivityWithheld == true || SmallPopulations.IsSmall(summary.CoworkFluentPeople, minPeople)
                    || SmallPopulations.IsSmall(summary.CoworkAgentUplifts, minPeople)))
            {
                writable().CoworkAverageFluency = null;
            }

            var domains = summary.EmailDomains?.Where(r => r?.LicensedUsers != null).ToList();
            var domainScores = GroupsOfFewPeople(minPeople, null, (summary.ActiveUsers,
                PeopleByGroup(Groups(domains, r => r.Segment, r => r.ActiveUsers ?? 0))));
            var domainInteractions = GroupsOfFewPeople(minPeople, null, (summary.AuditActiveUsers,
                PeopleByGroup(Groups(domains, r => r.Segment, r => r.LicensedAuditActivePeople))));
            var domainRows = Withheld();
            domainRows.UnionWith(domainScores);
            domainRows.UnionWith(domainInteractions);
            Replace(summary.EmailDomains, r => r.Segment, domainRows, row =>
            {
                var copy = row.Clone();
                copy.MinimumPeople = minPeople;
                if (domainScores.Contains(Key(row.Segment)))
                {
                    copy.AverageAdoptionScore = null;
                    copy.HabitualUsers = null;
                    copy.ReclaimableSeats = null;
                }
                if (domainInteractions.Contains(Key(row.Segment))) copy.InteractionsPerLicensedUser = null;
                return copy;
            }, (copy, rows) => copy.EmailDomains = rows);
        }

        /// <summary>The people behind each group's figures; the most of them when several views list the group.</summary>
        private static Dictionary<string, int> PeopleByGroup(IEnumerable<(string Name, int People)> groups)
        {
            var people = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, count) in groups)
            {
                var key = Key(name);
                if (!people.TryGetValue(key, out var known) || count > known) people[key] = count;
            }

            return people;
        }

        /// <summary>
        /// The groups whose figures one to four people make, those in <paramref name="already"/>, and the next smallest while
        /// a total less the groups shown would be about that few. The people of a total no group lists are part of what is
        /// left, so a total whose groups are all listed and all large enough withholds nothing.
        /// </summary>
        private static HashSet<string> GroupsOfFewPeople(
            int minPeople, HashSet<string> already, params (int Total, Dictionary<string, int> Listed)[] populations)
        {
            var names = populations.SelectMany(p => p.Listed.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
            var rows = names
                .Select(name => populations.Select(p => p.Listed.TryGetValue(name, out var people) ? people : 0).ToArray())
                .ToList();
            var withheld = rows
                .Select((row, i) => already?.Contains(names[i]) == true || row.Any(people => SmallPopulations.IsSmall(people, minPeople)))
                .ToList();
            rows.Add(populations.Select(p => Math.Max(0, p.Total - p.Listed.Values.Sum())).ToArray());
            withheld.Add(true);

            var flags = withheld.ToArray();
            SmallPopulations.WithholdComplements(rows, flags, minPeople);
            var groups = Withheld();
            groups.UnionWith(names.Where((_, i) => flags[i]));
            if (already != null) groups.UnionWith(already);
            return groups;
        }

        #endregion
    }
}
