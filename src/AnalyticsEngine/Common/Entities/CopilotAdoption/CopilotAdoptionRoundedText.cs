using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Common.Entities.CopilotAdoption
{
    /// <summary>
    /// What a rounded Copilot adoption summary (<see cref="PeriodRounding"/>) works out again from its rounded figures: the
    /// sentences that quote them, since one left as it was would give the figure beside it back, and the dormant seat holders.
    /// </summary>
    internal static class CopilotAdoptionRoundedText
    {
        /// <summary>The warning values that count people whatever the period.</summary>
        private static readonly string[] PeopleValues = { "count", "withoutFluency" };

        /// <summary>The warning values that count seat holders, who are rounded only over a date range.</summary>
        private static readonly string[] SeatHolderValues = { "licensedUsers", "scoredUsers", "total" };

        /// <summary>The number of people at the start of an estimate's assumption.</summary>
        private static readonly Regex QuotedPeople = new Regex(
            @"^(Covers |Volumes are observed from Microsoft's usage reports for |)\d[\d.,'\u2019\u00A0\u202F]*(?= )", RegexOptions.CultureInvariant);

        internal static void Apply(CopilotAdoptionSummary rounded, CopilotAdoptionSummary exact)
        {
            // Active, never used and dormant add up to the seat holders, so the third is what is left of them.
            if (exact.DormantUsers > 0)
            {
                rounded.DormantUsers = (int)Math.Max(PeriodRounding.People(1),
                    PeriodRounding.Rest(rounded.ScoredUsers - rounded.ActiveUsers - rounded.NeverUsedUsers));
            }

            WordAgentHealth(rounded, exact);

            RequoteWarnings(rounded, rounded.Warnings, rounded.WarningDetails);
            RequoteWarnings(rounded, rounded.SourceWarnings, rounded.SourceWarningDetails);

            foreach (var estimate in new[]
                {
                    rounded.CoworkValueEstimate, rounded.CoworkFullRolloutEstimate, rounded.CoworkWithoutLicenceEstimate,
                    rounded.CoworkNewAdoptionEstimate, rounded.CoworkNonUserCeilingEstimate,
                })
            {
                RequotePeople(estimate?.Assumptions, estimate?.CohortUsers);
            }

            foreach (var estimate in new[]
                { rounded.LicenceOpportunityEstimate, rounded.LicenceChatUsersEstimate, rounded.LicenceAllCandidatesEstimate })
            {
                RequotePeople(estimate?.Assumptions, estimate?.CohortUsers);
            }

            var timeSaved = rounded.SeatHolderTimeSavedEstimate;
            RequotePeople(timeSaved?.Assumptions, timeSaved?.ExcludedUsageReportSourcedUsers);
        }

        private static void WordAgentHealth(CopilotAdoptionSummary rounded, CopilotAdoptionSummary exact)
        {
            var options = rounded.Options ?? CopilotAdoptionOptions.Default;
            var agents = rounded.Agents?.Agents ?? new List<AgentUsageRow>();
            for (var i = 0; i < agents.Count; i++)
            {
                var agent = agents[i];
                if (string.IsNullOrEmpty(agent.HealthReason)) continue;

                // Whole weeks can fall below the line the verdict was given for crossing.
                var worded = agent.CopyForRetry();
                var line = agent.Health == AgentHealth.Retire ? options.AgentRetireInactiveDays : options.AgentReviewInactiveDays;
                if (worded.DaysSinceLastUse.HasValue && exact.Agents.Agents[i].DaysSinceLastUse >= line)
                {
                    worded.DaysSinceLastUse = Math.Max(worded.DaysSinceLastUse.Value, line);
                }

                agent.HealthReason = CopilotAdoptionScoring.AgentHealthReason(worded, options);
            }
        }

        private static void RequoteWarnings(CopilotAdoptionSummary rounded, List<string> warnings, List<CopilotAdoptionWarningDetail> details)
        {
            if (warnings == null || details == null) return;

            var overDates = rounded.Options?.UsesExplicitDates == true;
            for (var i = 0; i < details.Count; i++)
            {
                var detail = details[i];
                var quoted = PeopleValues.Concat(overDates ? SeatHolderValues : new string[0])
                    .Where(name => detail?.Values?.ContainsKey(name) == true).ToList();
                if (quoted.Count == 0) continue;

                // A copy: the rounded summary shares the details of the cached one.
                var again = detail.Clone();
                foreach (var name in quoted)
                {
                    again.Values[name] = (int)PeriodRounding.People(Convert.ToDouble(again.Values[name], CultureInfo.InvariantCulture));
                }

                if (again.Key == CopilotAdoptionWarningKeys.UsageReportSourcedUsers)
                {
                    again.Values["userPlural"] = "s";
                    again.Values["percentage"] = rounded.UsageReportSourcedUserPct;
                }

                var text = warnings.IndexOf(CopilotAdoptionWarnings.RenderEnglish(detail.Key, detail.Values));
                if (text >= 0) warnings[text] = CopilotAdoptionWarnings.RenderEnglish(again.Key, again.Values);
                details[i] = again;
            }
        }

        private static void RequotePeople(List<string> assumptions, int? people)
        {
            if (assumptions == null) return;
            for (var i = 0; i < assumptions.Count; i++)
            {
                assumptions[i] = QuotedPeople.Replace(assumptions[i], quote => $"{quote.Groups[1].Value}{people:N0}")
                    .Replace(" seat holder were ", " seat holders were ");
            }
        }
    }
}
