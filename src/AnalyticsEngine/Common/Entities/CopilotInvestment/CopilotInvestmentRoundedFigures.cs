using Common.Entities.CopilotAdoption;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Common.Entities.CopilotInvestment
{
    /// <summary>
    /// The money of a Copilot investment report, worked out again from its rounded people and active days
    /// (<see cref="PeriodRounding"/>).
    /// </summary>
    /// <remarks>
    /// <para>Every value in the report is the active days times known assumptions, and the cost measured against it is the
    /// analysed seats times a known price. There are more than twenty of them, and each rounded on its own would give the
    /// active days within a percent. So each is what it would be for the rounded active days and seats, and says no more than
    /// those two do.</para>
    /// <para>The licence facts stay exact: how many seats there are and what they cost follow from the licences, not from what
    /// anybody did. So do the credit balances, which are the latest ones whatever the period.</para>
    /// </remarks>
    internal static class CopilotInvestmentRoundedFigures
    {
        /// <param name="rounded">The report with every figure rounded on its own, which this completes.</param>
        /// <param name="exact">The report it was rounded from, after the privacy floor.</param>
        internal static void Apply(CopilotInvestmentSummary rounded, CopilotInvestmentSummary exact)
        {
            var evidence = rounded.Evidence;
            var seats = rounded.Investment.Seats;
            var months = exact.MonthsInWindow;
            var days = Ratio(evidence.TotalActiveDays, exact.Evidence.TotalActiveDays);
            var cost = Ratio(evidence.AnalysedHolders, exact.Evidence.AnalysedHolders);
            var windowCost = exact.Investment.Seats.AnalysedWindowCost * cost;
            // Null when the cost is unknown or withheld, and then so is everything measured against it.
            var modelledCost = exact.Investment.ModelledWindowCost * cost;

            seats.OtherPeriodHolders = exact.Investment.Seats.OtherPeriodHolders == 0 ? 0
                : (int)Math.Max(PeriodRounding.People(1), PeriodRounding.Rest(seats.Holders - seats.NotAnalysedHolders - seats.AnalysedHolders));
            rounded.Sources.Adoption.UsageReportSignalHolders = seats.OtherPeriodHolders;
            seats.CostPerActiveHolderMonthly = exact.Investment.Seats.CostPerActiveHolderMonthly.HasValue
                ? PerActiveHolder(windowCost) : null;
            rounded.Investment.ModelledWindowCost = Two(modelledCost);
            rounded.Investment.ModelledMonthlyCost = Two(exact.Investment.ModelledMonthlyCost * cost);
            rounded.Investment.MonthlySeatCost = Two(exact.Investment.MonthlySeatCost * cost);
            Balances();

            evidence.ActiveDaysPerActiveHolderMonthly = exact.Evidence.ActiveDaysPerActiveHolderMonthly.HasValue
                ? PerActiveHolder(evidence.TotalActiveDays) : null;
            foreach (var (bucket, was) in evidence.Distribution.Zip(exact.Evidence.Distribution, (b, w) => (b, w)))
                if (bucket.Key == "none" && was.Holders == exact.Evidence.IdleHolders) bucket.Holders = evidence.IdleHolders;
            IdleBands(evidence.Bands, exact.Evidence.Bands, b => b.Band, b => b.Holders, (b, people) => b.Holders = people);
            IdleBands(rounded.Cohorts, exact.Cohorts, c => c.Band, c => c.Holders, (c, people) => c.Holders = people);

            var assumed = (double?)null;
            var baseValue = (double?)null;
            for (var i = 0; i < rounded.Value.Scenarios.Count; i++)
            {
                var scenario = rounded.Value.Scenarios[i];
                var was = exact.Value.Scenarios[i];
                var value = was.Value * days;
                scenario.AssistedHours = Two(was.AssistedHours * days).Value;
                scenario.RealisedHours = Two(was.RealisedHours * days).Value;
                scenario.Value = Two(value).Value;
                scenario.MonthlyValue = Two(was.MonthlyValue * days).Value;
                scenario.RoiMultiple = was.RoiMultiple.HasValue ? Return(value, modelledCost) : null;
                scenario.Net = was.Net.HasValue ? Two(value - modelledCost) : null;
                if (was.Scenario != CopilotInvestmentScenarios.Base) continue;
                assumed = was.MinutesPerActiveDay;
                baseValue = value;
            }
            rounded.Value.ValuePerActiveHolderMonthly = exact.Value.ValuePerActiveHolderMonthly.HasValue ? PerActiveHolder(baseValue) : null;

            var breakEven = rounded.BreakEven;
            var minutes = exact.BreakEven.MinutesPerActiveDay * cost / days;
            breakEven.MinutesPerActiveDay = Two(minutes);
            breakEven.MarginOfSafety = exact.BreakEven.MarginOfSafety.HasValue && assumed > 0 ? Math.Round(1 - minutes.Value / assumed.Value, 2) : (double?)null;
            if (exact.BreakEven.HoldersNoEvidence == exact.Evidence.IdleHolders) breakEven.HoldersNoEvidence = evidence.IdleHolders;
            breakEven.ShareAtOrAbove = exact.BreakEven.ShareAtOrAbove.HasValue ? Share(breakEven.HoldersAtOrAbove, evidence.AnalysedHolders) : null;

            Actions();
            Sensitivity();
            Path();
            Cohorts();
            Groups();
            foreach (var week in rounded.Trajectory.Weeks)
                if (week.Share.HasValue) week.Share = Share(week.ActiveHolders ?? 0, rounded.Trajectory.SeatHolders);

            foreach (var reason in rounded.Trust.Reasons)
            {
                if (reason.Code != CopilotInvestmentTrustCodes.UsageReportSignal) continue;
                reason.Values = new Dictionary<string, double?>(reason.Values, reason.Values.Comparer) { ["holders"] = seats.OtherPeriodHolders };
            }

            // The floor left out the findings it withheld, and what is null in the report by now is null in the finding.
            double? Quoted(string code, string value) =>
                exact.Findings.Where(f => f.Code == code && f.Values.ContainsKey(value)).Select(f => f.Values[value]).FirstOrDefault();
            var kept = new HashSet<string>(exact.Findings.Select(f => f.Code), StringComparer.Ordinal);
            rounded.Findings = CopilotInvestmentCalculator
                .Findings(rounded, Quoted(CopilotInvestmentFindingCodes.RunRate, "price"), Quoted(CopilotInvestmentFindingCodes.BreakEven, "assumed"))
                .Where(f => kept.Contains(f.Code)).ToList();

            double? PerActiveHolder(double? amount) => evidence.ActiveHolders > 0 ? Two(amount / evidence.ActiveHolders / months) : null;

            void Balances()
            {
                var was = exact.Investment.Credits;
                var credits = was.Copy();
                if (was.HolderCredits.HasValue) credits.HolderCredits = PeriodRounding.Amount(was.HolderCredits.Value);
                if (was.NonHolderCredits.HasValue)
                {
                    // The two add up to the total, which is exact.
                    credits.NonHolderCredits = was.Credits.HasValue && was.HolderCredits.HasValue
                        ? Math.Round(Math.Max(0, was.Credits.Value - credits.HolderCredits.Value), 6)
                        : PeriodRounding.Amount(was.NonHolderCredits.Value);
                }
                rounded.Investment.Credits = credits;
            }

            void Actions()
            {
                for (var i = 0; i < rounded.Actions.Count; i++)
                {
                    var action = rounded.Actions[i];
                    var was = exact.Actions[i];
                    switch (was.Code)
                    {
                        case CopilotInvestmentActionCodes.ReclaimIdle:
                        case CopilotInvestmentActionCodes.ReviewIdle:
                        case CopilotInvestmentActionCodes.ExpandEvidenced:
                        case CopilotInvestmentActionCodes.ExpandRecommended:
                            // So many seats at a known price.
                            action.MonthlyAmount = Two(was.MonthlyAmount * Ratio(action.People, was.People));
                            break;
                        case CopilotInvestmentActionCodes.ReviewHighSpendThinEvidence:
                            // So many credits at a known price.
                            if (was.Credits.HasValue) action.MonthlyAmount = Two(was.MonthlyAmount * Ratio(action.Credits.Value, was.Credits.Value));
                            break;
                        case CopilotInvestmentActionCodes.ImproveCoverage:
                            // The credit collection's own records, which the period does not change.
                            action.People = was.People;
                            break;
                    }
                    if (was.Code == CopilotInvestmentActionCodes.ExpandEvidenced || was.Code == CopilotInvestmentActionCodes.SetAssumptions)
                        action.Metric = was.Metric;
                }
            }

            void Sensitivity()
            {
                var was = exact.Sensitivity;
                var sensitivity = rounded.Sensitivity;
                for (var i = 0; i < sensitivity.Grid.Count; i++)
                {
                    sensitivity.Grid[i].Value = Two(was.Grid[i].Value * days).Value;
                    sensitivity.Grid[i].RoiMultiple = was.Grid[i].RoiMultiple.HasValue ? Return(was.Grid[i].Value * days, modelledCost) : null;
                }
                sensitivity.RoiBaseHourlyMinus20 = was.RoiBaseHourlyMinus20.HasValue ? Return(baseValue * 0.8, modelledCost) : null;
                sensitivity.RoiBaseHourlyPlus20 = was.RoiBaseHourlyPlus20.HasValue ? Return(baseValue * 1.2, modelledCost) : null;
                sensitivity.RoiBaseIfBalancesMonthly = was.RoiBaseIfBalancesMonthly.HasValue
                    ? Return(baseValue, modelledCost + rounded.Investment.Credits.HolderCredits * exact.Assumptions.Values?.CreditPrice * months) : null;

                var reclaim = rounded.Actions.FirstOrDefault(a => a.Code == CopilotInvestmentActionCodes.ReclaimIdle);
                sensitivity.RoiBaseAfterReclaim = was.RoiBaseAfterReclaim.HasValue ? Return(baseValue, modelledCost - reclaim?.MonthlyAmount * months) : null;
                if (reclaim?.RoiBaseAfter != null) reclaim.RoiBaseAfter = sensitivity.RoiBaseAfterReclaim;
            }

            void Path()
            {
                var was = exact.Path;
                var path = rounded.Path;
                if (!was.Available) return;
                path.MonthlyCost = Two(was.MonthlyCost * cost);
                path.MonthlyValueBase = Two(was.MonthlyValueBase * days);
                var gap = was.MonthlyGap.HasValue ? was.MonthlyCost * cost - was.MonthlyValueBase * days : null;
                path.MonthlyGap = Two(gap);
                var extra = gap > 0 && was.ValuePerActiveDay > 0 ? gap / was.ValuePerActiveDay : null;
                path.ExtraActiveDaysPerMonth = Two(extra);
                path.ExtraDaysPerActiveHolder = extra.HasValue && path.ActiveHolders > 0 ? Two(extra / path.ActiveHolders) : null;
                path.MinutesNeeded = was.MinutesNeeded.HasValue ? breakEven.MinutesPerActiveDay : null;
                path.RoiAfterReclaim = was.RoiAfterReclaim.HasValue ? rounded.Sensitivity.RoiBaseAfterReclaim : null;
            }

            void Cohorts()
            {
                for (var i = 0; i < (rounded.Cohorts?.Count ?? 0); i++)
                {
                    var cohort = rounded.Cohorts[i];
                    var was = exact.Cohorts[i];
                    var members = Ratio(cohort.Holders, was.Holders);
                    var active = Ratio(cohort.ActiveDays ?? 0, was.ActiveDays ?? 0);
                    cohort.Cost = Two(was.Cost * members);
                    cohort.RoiBase = was.RoiBase.HasValue ? Return(was.ValueBase * active, was.Cost * members) : null;
                    if (was.ShareOfHolders.HasValue) cohort.ShareOfHolders = Share(cohort.Holders, evidence.AnalysedHolders);
                    if (was.ShareOfActiveDays.HasValue) cohort.ShareOfActiveDays = Share(cohort.ActiveDays ?? 0, evidence.TotalActiveDays);
                }
            }

            void Groups()
            {
                for (var i = 0; i < (rounded.Organisation?.Groups.Count ?? 0); i++)
                {
                    var group = rounded.Organisation.Groups[i];
                    var was = exact.Organisation.Groups[i];
                    var members = Ratio(group.Holders, was.Holders);
                    var active = members * Ratio(group.ActiveDaysPerHolderMonthly ?? 0, was.ActiveDaysPerHolderMonthly ?? 0);
                    group.ValueBase = Two(was.ValueBase * active);
                    group.RoiBase = was.RoiBase.HasValue ? Return(was.ValueBase * active, was.Cost * members) : null;
                }
            }

            // The bands without activity add up to the idle seats: the second is what is left of them.
            void IdleBands<T>(List<T> bands, List<T> were, Func<T, string> band, Func<T, int> holders, Action<T, int> set)
            {
                int Of(List<T> list, AdoptionBand name) => list?.Where(b => band(b) == name.ToString()).Sum(holders) ?? 0;
                var dormant = Of(were, AdoptionBand.Dormant);
                if (dormant == 0 || Of(were, AdoptionBand.NeverUsed) + dormant != exact.Evidence.IdleHolders) return;
                var left = PeriodRounding.Rest(evidence.IdleHolders - Of(bands, AdoptionBand.NeverUsed));
                set(bands.Single(b => band(b) == AdoptionBand.Dormant.ToString()), (int)Math.Max(PeriodRounding.People(1), left));
            }
        }

        private static double Ratio(double rounded, double exact) => exact == 0 ? 1 : rounded / exact;

        private static double? Two(double? amount) => amount.HasValue ? PeriodRounding.TwoFigures(amount.Value) : (double?)null;

        private static double? Return(double? value, double? cost) => cost > 0 ? Two(value / cost) : null;

        private static double? Share(double part, double whole) => whole > 0 ? Math.Round(Math.Min(1, part / whole), 2) : (double?)null;
    }
}
