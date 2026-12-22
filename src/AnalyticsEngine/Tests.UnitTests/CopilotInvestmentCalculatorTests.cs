extern alias AnalyticsWeb;

using Common.Entities.CopilotCosts;
using Common.Entities.CopilotInvestment;
using Common.Entities.State;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdoptionScoring = Common.Entities.CopilotAdoption.CopilotAdoptionScoring;
using AdoptionDateRange = Common.Entities.CopilotAdoption.CopilotAdoptionDateRange;
using AdoptionTimePoint = Common.Entities.CopilotAdoption.AdoptionTimePoint;
using CopilotInvestmentAPIController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.CopilotInvestmentAPIController;

namespace Tests.UnitTests
{
    /// <summary>
    /// The investment model's arithmetic and its honesty rules: value is counted per active day, the return compares
    /// like with like, preview balances never enter it, and money is never modelled from a figure nobody chose.
    /// </summary>
    [TestClass]
    public class CopilotInvestmentCalculatorTests
    {
        internal static readonly DateTime From = new DateTime(2026, 9, 29, 0, 0, 0, DateTimeKind.Utc);

        internal static CopilotInvestmentAssumptions Assumptions(Action<CopilotInvestmentAssumptions> change = null)
        {
            // Test inputs only - round numbers chosen so the arithmetic can be checked by hand.
            var a = new CopilotInvestmentAssumptions
            {
                Currency = "EUR",
                SeatPricePerMonth = 30,
                CreditPrice = 0.01,
                StudioCreditPrice = 0.02,
                HourlyCost = 60,
                MinutesPerActiveDay = new CopilotInvestmentRange { Conservative = 10, Base = 15, Upside = 30 },
                Realisation = new CopilotInvestmentRange { Conservative = 0.25, Base = 0.5, Upside = 0.75 },
            };
            change?.Invoke(a);
            return a;
        }

        internal static CopilotInvestmentPerson Holder(int id, int activeDays, string band = "Established", long interactions = 10,
            CreditUserFact credit = null, StudioUserFact studio = null, string department = "Sales") =>
            new CopilotInvestmentPerson
            {
                UserId = id,
                UserPrincipalName = $"person{id}@contoso.example",
                Department = department,
                Licensed = true,
                Band = band,
                ActiveDays = activeDays,
                Interactions = interactions,
                Credit = credit,
                Studio = studio,
                ReclaimEligibility = "certain",
            };

        internal static CreditUserFact Balance(int userId, double credits, string period = "unverified") => new CreditUserFact
        {
            ObjectId = new Guid(userId, 0, 0, new byte[8]),
            UserId = userId,
            ObservationDate = From.AddDays(27),
            Quality = 2,
            PeriodStatus = period,
            ServiceRows = 1,
            CreditRows = 1,
            Credits = credits,
        };

        internal static CopilotInvestmentInput Input(List<CopilotInvestmentPerson> people, CopilotInvestmentAssumptions assumptions = null, int windowDays = 28)
        {
            // As in production, every balance a person carries is also one of the facts the sources read.
            var credits = new CreditFacts { TablesPresent = true };
            credits.Users.AddRange(people.Where(p => p.Credit != null).Select(p => p.Credit));
            return new CopilotInvestmentInput
            {
                GeneratedUtc = From.AddDays(windowDays),
                FromUtc = From,
                ToUtc = From.AddDays(windowDays),
                WindowDays = windowDays,
                People = people,
                AdoptionAvailable = true,
                AuditAvailable = true,
                Assumptions = assumptions,
                Credits = credits,
                Studio = new StudioFacts(),
                Dimension = "department",
                GroupOf = id => people.FirstOrDefault(p => p.UserId == id)?.Department,
                MinGroupSize = 1,
            };
        }

        [TestMethod]
        public void Value_IsActiveDaysTimesMinutesTimesRealisationTimesHourlyCost_AgainstTheSameHoldersSeats()
        {
            var summary = CopilotInvestmentCalculator.Calculate(Input(new List<CopilotInvestmentPerson> { Holder(1, 10) }, Assumptions()));

            var months = 28 / CopilotInvestmentCalculator.AverageMonthDays;
            var cost = 30 * months;
            var value = 10 * 15 / 60d * 0.5 * 60;
            var base_ = summary.Value.Scenarios.Single(s => s.Scenario == CopilotInvestmentScenarios.Base);
            Assert.AreEqual(Math.Round(value, 2), base_.Value);
            Assert.AreEqual(Math.Round(cost, 2), summary.Investment.ModelledWindowCost);
            Assert.AreEqual(Math.Round(value / cost, 4), base_.RoiMultiple.Value, 0.0001);
            Assert.AreEqual(Math.Round(cost / (10 * 0.5 * 60 / 60d), 2), summary.BreakEven.MinutesPerActiveDay);
            Assert.AreEqual(1 - cost / 5 / 15, summary.BreakEven.MarginOfSafety.Value, 0.0001);
            Assert.AreEqual(9, summary.Sensitivity.Grid.Count);
            Assert.IsTrue(summary.Value.Scenarios.Select(s => s.Value).SequenceEqual(summary.Value.Scenarios.Select(s => s.Value).OrderBy(v => v)),
                "Conservative, base and upside must not cross.");
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void TheSeatCountIsAllAReaderMaySee_WhenALargeReclaimGroupLeavesOneOtherIdleHolder(bool tooNew)
        {
            var people = Enumerable.Range(1, 10).Select(id => Holder(id, id <= 5 ? 0 : 7)).ToList();
            var otherIdle = Holder(11, 0);
            otherIdle.TooNewToJudge = tooNew;
            otherIdle.ReclaimEligibility = tooNew ? AdoptionScoring.ReclaimEligibilityTiers.Review
                : AdoptionScoring.ReclaimEligibilityTiers.Excluded;
            people.Add(otherIdle);

            var report = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));

            Assert.AreEqual(5, report.Actions.Single(a => a.Code == CopilotInvestmentActionCodes.ReclaimIdle).People);
            Assert.AreEqual(11, report.SuppressSmallView(5)?.SeatHolders);
        }

        [TestMethod]
        public void MorePromptsOnTheSameDays_EarnNothingExtra()
        {
            var light = CopilotInvestmentCalculator.Calculate(Input(new List<CopilotInvestmentPerson> { Holder(1, 8, interactions: 8) }, Assumptions()));
            var heavy = CopilotInvestmentCalculator.Calculate(Input(new List<CopilotInvestmentPerson> { Holder(1, 8, interactions: 800) }, Assumptions()));
            Assert.AreEqual(light.Value.Scenarios.Single(s => s.Scenario == "base").Value, heavy.Value.Scenarios.Single(s => s.Scenario == "base").Value);
        }

        [TestMethod]
        public void PreviewBalances_StayOutOfTheReturn_AndOnlyAppearAsAnExplicitWhatIf()
        {
            var without = CopilotInvestmentCalculator.Calculate(Input(new List<CopilotInvestmentPerson> { Holder(1, 10) }, Assumptions()));
            var with = CopilotInvestmentCalculator.Calculate(Input(new List<CopilotInvestmentPerson> { Holder(1, 10, credit: Balance(1, 5000)) }, Assumptions()));

            Assert.AreEqual(without.Investment.ModelledWindowCost, with.Investment.ModelledWindowCost);
            Assert.AreEqual(without.Value.Scenarios.Single(s => s.Scenario == "base").RoiMultiple, with.Value.Scenarios.Single(s => s.Scenario == "base").RoiMultiple);
            Assert.AreEqual(5000, with.Investment.Credits.Credits);
            Assert.AreEqual(50, with.Investment.Credits.BalanceValue);
            Assert.IsNull(without.Sensitivity.RoiBaseIfBalancesMonthly);
            Assert.IsTrue(with.Sensitivity.RoiBaseIfBalancesMonthly < with.Value.Scenarios.Single(s => s.Scenario == "base").RoiMultiple);
            Assert.AreEqual("unverified", with.Investment.Credits.PeriodStatus);
            Assert.IsTrue(with.Trust.Reasons.Any(r => r.Code == CopilotInvestmentTrustCodes.BalancesUnverified));
        }

        /// <summary>
        /// Copilot Studio credits come from the per-agent ledger, which has no person: the tenant's total is reported for an
        /// unfiltered view, no seat holder's share of it is known, so the modelled cost is the seats alone, and a filtered view
        /// is told the credits cannot be attributed to its people rather than given a zero.
        /// </summary>
        [TestMethod]
        public void CopilotStudioCredits_AreTheTenantsTotal_AndNoLongerPartOfAnyonesCost()
        {
            var people = new List<CopilotInvestmentPerson> { Holder(1, 10), new CopilotInvestmentPerson { UserId = 2, ActiveDays = 12 } };
            var input = Input(people, Assumptions());
            input.Studio = new StudioFacts { HasData = true, TenantCredits = 4321.5, TenantShownCredits = 0, TenantWithheldLines = 3 };
            var summary = CopilotInvestmentCalculator.Calculate(input);
            var months = 28 / CopilotInvestmentCalculator.AverageMonthDays;
            Assert.AreEqual(Math.Round(30 * months, 2), summary.Investment.ModelledWindowCost, "The seats alone.");
            Assert.IsNull(summary.Investment.MonthlyStudioCost, "No holder's Copilot Studio cost is known: unknown, not zero.");
            Assert.AreEqual(4321.5, summary.Investment.Studio.Credits);
            Assert.IsNull(summary.Investment.Studio.HolderCredits);
            Assert.IsNull(summary.Investment.Studio.Users);
            Assert.IsFalse(summary.Investment.Studio.NotAttributableToPeople);
            Assert.AreEqual(Math.Round(10 * 15 / 60d * 0.5 * 60, 2), summary.Value.Scenarios.Single(s => s.Scenario == "base").Value);

            // A reader without See PII, when every line of the window is withheld under the floor of the Agent costs page (lines
            // of fewer than five people, and the lines with no people count in their months): the total is withheld.
            var trimmed = summary.WithoutIndividualData();
            Assert.IsTrue(trimmed.Investment.Studio.LinesWithheld);
            Assert.IsTrue(trimmed.Investment.Studio.CreditsWithheld);
            Assert.IsNull(trimmed.Investment.Studio.Credits);
            Assert.IsFalse(JsonConvert.SerializeObject(trimmed).Contains("4321.5"));

            input.Filtered = true;
            var filtered = CopilotInvestmentCalculator.Calculate(input);
            Assert.IsTrue(filtered.Investment.Studio.NotAttributableToPeople);
            Assert.IsNull(filtered.Investment.Studio.Credits);
        }

        /// <summary>
        /// For a reader without See PII the Copilot Studio totals keep only the ledger lines the floor of the Agent costs page
        /// shows (<see cref="Common.Entities.AgentCosts.CopilotStudioLedgerFloor"/>), in the window and in the period before it
        /// alike, so no total less another figure gives back a withheld line. With none withheld - the usage reports' lines,
        /// which have no people count - every reader is given the same figures.
        /// </summary>
        [TestMethod]
        public void TheStudioTotals_KeepTheLinesTheFloorShows_InTheWindowAndThePeriodBefore_ForAReaderWithoutSeePii()
        {
            var input = Input(new List<CopilotInvestmentPerson> { Holder(1, 10) }, Assumptions());
            CopilotInvestmentStudioSpend Trimmed(StudioFacts facts, out CopilotInvestmentSummary calculated)
            {
                facts.HasData = true;
                facts.PriorComplete = true;
                input.Studio = facts;
                calculated = CopilotInvestmentCalculator.Calculate(input);
                return calculated.WithoutIndividualData().Investment.Studio;
            }

            var shown = Trimmed(new StudioFacts { TenantCredits = 4321.25, TenantShownCredits = 4321.25, TenantPriorCredits = 3333.75,
                TenantPriorShownCredits = 3333.75 }, out _);
            Assert.AreEqual(4321.25, shown.Credits, "Billing per agent with no person in it is shown, like Azure costs.");
            Assert.AreEqual(3333.75, shown.PriorCredits);
            Assert.IsFalse(shown.LinesWithheld || shown.CreditsWithheld || shown.PriorCreditsWithheld);

            var window = Trimmed(new StudioFacts { TenantCredits = 4321.25, TenantShownCredits = 1200.5, TenantWithheldLines = 2,
                TenantPriorCredits = 3333.75, TenantPriorShownCredits = 3333.75 }, out var full);
            Assert.AreEqual(4321.25, full.Investment.Studio.Credits, "A reader with See PII is given every line.");
            Assert.AreEqual(1200.5, window.Credits);
            Assert.AreEqual(3333.75, window.PriorCredits, "Nothing of the period before was withheld.");
            Assert.IsTrue(window.LinesWithheld);
            var json = JsonConvert.SerializeObject(full.WithoutIndividualData());
            Assert.IsFalse(json.Contains("4321.25"), "The window's full total is not in the copy.");
            Assert.IsTrue(full.Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.StudioTrend), "The control: the finding is there.");
            Assert.IsFalse(full.WithoutIndividualData().Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.StudioTrend),
                "No finding quotes a total this reader may not see.");

            var prior = Trimmed(new StudioFacts { TenantCredits = 1500.75, TenantShownCredits = 1500.75, TenantPriorCredits = 2222.25,
                TenantPriorShownCredits = 1111.5, TenantPriorWithheldLines = 1 }, out full);
            Assert.AreEqual(1500.75, prior.Credits);
            Assert.AreEqual(1111.5, prior.PriorCredits, "The period before is floored as the window is, never given whole.");
            Assert.IsTrue(prior.LinesWithheld);
            Assert.IsFalse(JsonConvert.SerializeObject(full.WithoutIndividualData()).Contains("2222.25"));

            var priorWithheld = Trimmed(new StudioFacts { TenantCredits = 1500.75, TenantShownCredits = 1500.75, TenantPriorCredits = 2222.25,
                TenantPriorShownCredits = 0, TenantPriorWithheldLines = 3 }, out _);
            Assert.IsTrue(priorWithheld.PriorCreditsWithheld, "A period whose every line is withheld is withheld, never zero.");
            Assert.IsNull(priorWithheld.PriorCredits);
            Assert.AreEqual(1500.75, priorWithheld.Credits);
        }

        [TestMethod]
        public void MissingAssumptions_WithholdMoney_AndSayWhichInputIsMissing()
        {
            var summary = CopilotInvestmentCalculator.Calculate(Input(new List<CopilotInvestmentPerson> { Holder(1, 10), Holder(2, 0) },
                new CopilotInvestmentAssumptions { Currency = "EUR", SeatPricePerMonth = 30 }));

            Assert.IsFalse(summary.Value.Available);
            CollectionAssert.AreEquivalent(new[] { "hourlyCost", "minutesPerActiveDay.conservative", "minutesPerActiveDay.base", "minutesPerActiveDay.upside",
                "realisation.conservative", "realisation.base", "realisation.upside" }, summary.Value.Missing);
            Assert.IsFalse(summary.BreakEven.Available);
            Assert.AreEqual(0, summary.Sensitivity.Grid.Count);
            Assert.IsNotNull(summary.Investment.Seats.MonthlyRunRate, "A seat price alone still prices the seats.");
            Assert.AreEqual(CopilotInvestmentAssumptionStatus.Partial, summary.Assumptions.Status);
            Assert.IsTrue(summary.Actions.Any(a => a.Code == CopilotInvestmentActionCodes.SetAssumptions));
            Assert.IsTrue(summary.People.All(p => p.ValueBase == null));

            var none = CopilotInvestmentCalculator.Calculate(Input(new List<CopilotInvestmentPerson> { Holder(1, 10) }));
            Assert.AreEqual(CopilotInvestmentAssumptionStatus.Unavailable, none.Assumptions.Status);
            Assert.IsNull(none.Investment.Seats.MonthlyRunRate);
            Assert.IsNull(none.Investment.ModelledWindowCost);
        }

        [TestMethod]
        public void QuietPeopleWithoutASeat_AreCountedAsObservedButNotListed()
        {
            var credits = new List<CreditUserFact> { Balance(1, 10), Balance(2, 0), Balance(3, 0), Balance(4, 25) };
            var people = CopilotInvestmentPeopleBuilder.Build(null, credits, new List<StudioUserFact>(), _ => true, _ => null, out _, out var scoped);
            Assert.AreEqual(4, scoped.Count);
            CollectionAssert.AreEqual(new[] { 1, 4 }, people.Select(p => p.UserId).ToArray(), "A zero balance with nothing else to say adds no row.");

            var input = Input(people, Assumptions());
            input.ScopedCredits = scoped;
            var summary = CopilotInvestmentCalculator.Calculate(input);
            Assert.AreEqual(4, summary.Investment.Credits.ObservedUsers);
            Assert.AreEqual(2, summary.Investment.Credits.ConsumingUsers);
            Assert.AreEqual(35, summary.Investment.Credits.Credits);
        }

        [TestMethod]
        public void HighSpendOnThinEvidence_IsFlagged_WhileEvidencedHeavyUseIsNot()
        {
            var people = new List<CopilotInvestmentPerson>();
            for (int i = 1; i <= 9; i++) people.Add(Holder(i, 15, "Champion", credit: Balance(i, 10 * i)));
            people.Add(Holder(10, 0, "Dormant", credit: Balance(10, 2000)));
            people.Add(Holder(11, 18, "Champion", credit: Balance(11, 1900)));
            var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));

            var flagged = summary.People.Where(p => p.Flags.Contains(CopilotInvestmentFlags.HighSpendThinEvidence)).Select(p => p.UserId).ToList();
            CollectionAssert.AreEqual(new[] { 10 }, flagged);
            Assert.IsTrue(summary.Actions.Any(a => a.Code == CopilotInvestmentActionCodes.ReviewHighSpendThinEvidence && a.People == 1));
            Assert.AreEqual(CopilotInvestmentSignals.NoEvidence, summary.People.Single(p => p.UserId == 10).Signal);
        }

        [TestMethod]
        public void IndividualData_IsTrimmedOnACopy_AndTheManagerGroupingHidden()
        {
            var input = Input(new List<CopilotInvestmentPerson> { Holder(1, 10, department: "\u0391\u03b8\u03ae\u03bd\u03b1 Sales"), Holder(2, 4) }, Assumptions());
            input.Dimension = "manager";
            var summary = CopilotInvestmentCalculator.Calculate(input);
            Assert.IsTrue(summary.Organisation.Groups.Count > 0);

            var trimmed = summary.WithoutIndividualData();
            Assert.AreEqual(0, trimmed.People.Count);
            Assert.IsTrue(trimmed.IndividualDataHidden);
            Assert.IsTrue(trimmed.Organisation.Hidden);
            Assert.AreEqual(0, trimmed.Organisation.Groups.Count);
            Assert.AreEqual(2, summary.People.Count, "The cached original must not be edited.");
            Assert.IsTrue(summary.Organisation.Groups.Count > 0);

            input.Dimension = "department";
            var byDepartment = CopilotInvestmentCalculator.Calculate(input);
            Assert.IsTrue(byDepartment.Organisation.Groups.Any(g => g.Label == "\u0391\u03b8\u03ae\u03bd\u03b1 Sales"), "Customer text keeps its non-Latin characters.");
            Assert.IsTrue(JsonConvert.SerializeObject(byDepartment.WithoutIndividualData()).Contains("\u0391\u03b8\u03ae\u03bd\u03b1"),
                "An aggregate grouping by department is not individual data.");
        }

        /// <summary>
        /// Five people in Sales, one in Legal (holding a distinctive balance) and two in Finance. Legal and Finance each fall
        /// short of a minimum of three or more, and together they are exactly three people.
        /// </summary>
        internal static CopilotInvestmentInput SmallGroupsInput(int minGroupSize)
        {
            var people = Enumerable.Range(1, 5).Select(id => Holder(id, 10, department: "Sales")).ToList();
            people.Add(Holder(6, 9, credit: Balance(6, 7777), department: "Legal"));
            people.Add(Holder(7, 4, credit: Balance(7, 100), department: "Finance"));
            people.Add(Holder(8, 2, credit: Balance(8, 200), department: "Finance"));
            var input = Input(people, Assumptions());
            input.MinGroupSize = minGroupSize;
            return input;
        }

        [TestMethod]
        public void TheCombinedRowOfSmallGroups_ShowsNoFigures_WhenItIsMadeOfFewerPeopleThanTheMinimum()
        {
            // A minimum of four: Legal and Finance are three people between them - fewer than a group needs to be shown.
            var summary = CopilotInvestmentCalculator.Calculate(SmallGroupsInput(minGroupSize: 4));
            var groups = summary.Organisation.Groups;

            Assert.AreEqual(2, groups.Count);
            Assert.AreEqual("Sales", groups[0].Label);
            Assert.IsFalse(groups[0].Withheld, "A group that reaches the minimum is shown as it always was.");
            Assert.AreEqual(5, groups[0].Holders);

            var combined = groups[1];
            Assert.AreEqual(CopilotInvestmentCalculator.GroupKeys.OtherSmallGroups, combined.EmptyKey);
            Assert.IsTrue(combined.Withheld, "Three people in two groups are fewer than a minimum of four.");
            Assert.AreEqual(2, summary.Organisation.FoldedGroups, "How many groups were combined is still said.");
            Assert.IsNull(combined.Label);
            Assert.AreEqual(0, combined.Holders + combined.ActiveHolders + combined.IdleHolders + combined.CreditConsumers + combined.UnlicensedActiveUsers);
            Assert.AreEqual(0, combined.Credits, "The one balance among the three people is not shown.");
            Assert.IsNull(combined.StudioCredits, "Copilot Studio credits name no person, so no group of people has any.");
            Assert.IsNull(combined.ActiveShare);
            Assert.IsNull(combined.ActiveDaysPerHolderMonthly);
            Assert.IsNull(combined.Cost);
            Assert.IsNull(combined.ValueBase);
            Assert.IsNull(combined.RoiBase);

            var json = JsonConvert.SerializeObject(combined);
            StringAssert.Contains(json, "\"withheld\":true");
            Assert.IsFalse(json.Contains("7777"), "Nothing of the three people leaves the server: " + json);
        }

        [TestMethod]
        public void TheCombinedRowOfSmallGroups_ShowsItsFigures_OnceItReachesTheMinimum()
        {
            // A minimum of three: all three people in the combined group contribute to the credit total.
            var summary = CopilotInvestmentCalculator.Calculate(SmallGroupsInput(minGroupSize: 3));
            var combined = summary.Organisation.Groups.Single(g => g.EmptyKey == CopilotInvestmentCalculator.GroupKeys.OtherSmallGroups);

            Assert.IsFalse(combined.Withheld);
            Assert.AreEqual(3, combined.Holders);
            Assert.AreEqual(8077, combined.Credits);
            Assert.AreEqual(3, combined.CreditConsumers);
            Assert.IsNotNull(combined.Cost);
            Assert.AreEqual(2, summary.Organisation.FoldedGroups);
            StringAssert.Contains(JsonConvert.SerializeObject(combined), "\"withheld\":false");
        }

        [TestMethod]
        public void AGroupWithEnoughPeople_WithholdsFiguresWhenTheirContributorPopulationIsTooSmall()
        {
            var creditPeople = Enumerable.Range(1, 5).Select(id => Holder(id, 0)).ToList();
            creditPeople[0].Credit = Balance(1, 10);
            var creditGroup = Group(creditPeople);
            Assert.IsTrue(creditGroup.Withheld, "A single credit consumer cannot be isolated by the group's total headcount.");
            Assert.AreEqual(0, creditGroup.CreditConsumers);
            Assert.AreEqual(0, creditGroup.Credits);

            var studioPeople = Enumerable.Range(1, 5).Select(id => Holder(id, 0)).ToList();
            studioPeople[0].Studio = new StudioUserFact { Credits = 10 };
            Assert.IsTrue(Group(studioPeople).Withheld, "A single Studio consumer cannot be isolated by the group's total headcount.");

            var activePeople = Enumerable.Range(1, 5).Select(id => Holder(id, 0)).ToList();
            activePeople[0].ActiveDays = 1;
            Assert.IsTrue(Group(activePeople).Withheld, "A single active holder cannot be isolated by the group's total headcount.");

            var noContributors = Enumerable.Range(1, 5).Select(id => Holder(id, 0)).ToList();
            Assert.IsFalse(Group(noContributors).Withheld, "An empty contributor population does not disclose an individual.");
        }

        private static CopilotInvestmentGroupRow Group(List<CopilotInvestmentPerson> people)
        {
            var input = Input(people, Assumptions());
            input.MinGroupSize = 5;
            return CopilotInvestmentCalculator.Calculate(input).Organisation.Groups.Single();
        }

        [TestMethod]
        public void AGroupWithheldFromAReaderWithoutSeePii_CannotBeWorkedOutFromTheTotalLessTheGroupsShown()
        {
            // Legal's six holders include one with a reading (7777.25), so Legal is withheld. Alone, the report's credit total
            // less Sales and Finance would be that one reading, under Legal's name.
            var people = Enumerable.Range(1, 5).Select(id => Holder(id, 10, credit: Balance(id, 20), department: "Sales")).ToList();
            people.AddRange(Enumerable.Range(6, 6).Select(id => Holder(id, 8, credit: Balance(id, 30), department: "Finance")));
            people.AddRange(Enumerable.Range(12, 6).Select(id => Holder(id, 9, credit: id == 12 ? Balance(id, 7777.25) : null, department: "Legal")));
            var input = Input(people, Assumptions());
            input.MinGroupSize = 5;
            var summary = CopilotInvestmentCalculator.Calculate(input);
            CopilotInvestmentGroupRow Cached(string label) => summary.Organisation.Groups.Single(g => g.Label == label);
            Assert.IsTrue(Cached("Legal").Withheld);
            Assert.IsFalse(Cached("Sales").Withheld, "The control: a reader with See PII sees every group large enough on its own.");
            Assert.AreEqual(8057.25, summary.Investment.Credits.Credits.Value, 1e-9, "The total every reader is given.");

            var trimmed = summary.WithoutIndividualData().Organisation;
            CopilotInvestmentGroupRow Trimmed(string label) => trimmed.Groups.Single(g => g.Label == label);
            Assert.IsTrue(Trimmed("Legal").Withheld);
            Assert.IsTrue(Trimmed("Sales").Withheld, "Five readings: the fewest of the groups still shown, withheld with Legal's one.");
            Assert.AreEqual(0, Trimmed("Sales").Credits + Trimmed("Sales").Holders + Trimmed("Sales").ActiveHolders);
            Assert.IsNull(Trimmed("Sales").Cost);
            Assert.IsFalse(Trimmed("Finance").Withheld);
            var residual = summary.Investment.Credits.Credits.Value - trimmed.Groups.Where(g => !g.Withheld).Sum(g => g.Credits);
            Assert.AreNotEqual(7777.25, residual, 1e-6, "The total less the groups shown is two groups' readings together, six people.");
            Assert.IsFalse(JsonConvert.SerializeObject(summary.WithoutIndividualData()).Contains("7777.25"));

            Assert.IsFalse(Cached("Sales").Withheld, "The cached summary, a reader with See PII's, is never edited.");
            Assert.AreEqual(100, Cached("Sales").Credits, 1e-9);
            Assert.AreSame(summary.Organisation.Groups.Single(g => g.Label == "Finance"), Trimmed("Finance"));
        }

        [TestMethod]
        public void AConcentrationCurveOfTooFewPeople_IsNotGivenToAReaderWithoutSeePii_NorTheFindingThatQuotesIt()
        {
            // Twelve readings: each tenth of the curve is one or two people, and the top tenth is the largest reading alone.
            var people = Enumerable.Range(1, 12).Select(id => Holder(id, 10, credit: Balance(id, id == 12 ? 4321.25 : 10 * id))).ToList();
            var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));
            Assert.IsNotNull(summary.Concentration.Credits, "The control: a reader with See PII is given the curve.");
            Assert.IsTrue(summary.Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.CreditConcentration));
            Assert.IsTrue(summary.Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.EvidenceConcentration));

            var trimmed = summary.WithoutIndividualData();
            Assert.IsNull(trimmed.Concentration.Credits, "Its top share is one person's reading, and each tenth one or two people's.");
            Assert.IsNull(trimmed.Concentration.ActiveDays, "Twelve holders' active days: the same.");
            Assert.IsFalse(trimmed.Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.CreditConcentration || f.Code == CopilotInvestmentFindingCodes.EvidenceConcentration),
                "A finding quoting the withheld curve's top share goes with it.");
            Assert.AreEqual(summary.Findings.Count - 2, trimmed.Findings.Count, "Only those two.");
            Assert.IsFalse(JsonConvert.SerializeObject(trimmed).Contains("4321.25"));
            Assert.IsNotNull(summary.Concentration.Credits, "The cached summary is never edited.");

            // Sixty readings: every tenth of the curve is six people, so it singles no one out.
            var many = Enumerable.Range(1, 60).Select(id => Holder(id, 10, credit: Balance(id, 10 + id))).ToList();
            var large = CopilotInvestmentCalculator.Calculate(Input(many, Assumptions())).WithoutIndividualData();
            Assert.IsNotNull(large.Concentration.Credits);
            Assert.IsNotNull(large.Concentration.ActiveDays);
            Assert.IsTrue(large.Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.CreditConcentration));
        }

        [TestMethod]
        public void ACurve_SinglesNoOneOut_OnlyWhenEveryCutHoldsNobodyOrFivePeopleWithAValue()
        {
            Assert.IsFalse(CopilotInvestmentStatistics.EveryCutHoldsEnough(Enumerable.Range(1, 10).Select(v => (double)v).ToList(), 0.1, 5), "Ten values: a tenth is one person.");
            Assert.IsTrue(CopilotInvestmentStatistics.EveryCutHoldsEnough(Enumerable.Range(1, 50).Select(v => (double)v).ToList(), 0.1, 5));
            var twoActive = Enumerable.Repeat(0d, 98).Concat(new[] { 3d, 9d }).ToList();
            Assert.IsFalse(CopilotInvestmentStatistics.EveryCutHoldsEnough(twoActive, 0.2, 5), "A hundred holders, two of them active: the top tenth is those two.");
            Assert.IsTrue(CopilotInvestmentStatistics.EveryCutHoldsEnough(Enumerable.Repeat(0d, 30).ToList(), 0.2, 5), "Nobody with a value singles nobody out.");
        }

        [TestMethod]
        public void AQuadrantOfTooFewPeople_KeepsItsCountButNotItsCredits_WithEnoughOthersWithheld()
        {
            var concentration = new CopilotInvestmentConcentration
            {
                QuadrantMedianCredits = 40,
                Quadrants =
                {
                    new CopilotInvestmentQuadrant { Key = CopilotInvestmentCalculator.QuadrantKeys.HighSpendStrongEvidence, People = 6, Credits = 600.5 },
                    new CopilotInvestmentQuadrant { Key = CopilotInvestmentCalculator.QuadrantKeys.HighSpendThinEvidence, People = 1, Credits = 777.75 },
                    new CopilotInvestmentQuadrant { Key = CopilotInvestmentCalculator.QuadrantKeys.LowSpendStrongEvidence, People = 7, Credits = 70.25 },
                    new CopilotInvestmentQuadrant { Key = CopilotInvestmentCalculator.QuadrantKeys.LowSpendThinEvidence, People = 0, Credits = 0 },
                },
            };
            var trimmed = concentration.WithoutSmallPopulations(5).Quadrants.ToDictionary(q => q.Key);

            var one = trimmed[CopilotInvestmentCalculator.QuadrantKeys.HighSpendThinEvidence];
            Assert.IsTrue(one.Withheld, "One person.");
            Assert.AreEqual(1, one.People, "How many is a count, not anyone's credits.");
            Assert.AreEqual(0, one.Credits);
            Assert.IsTrue(trimmed[CopilotInvestmentCalculator.QuadrantKeys.HighSpendStrongEvidence].Withheld, "Six people, the fewest of the rest: seven together.");
            Assert.IsFalse(trimmed[CopilotInvestmentCalculator.QuadrantKeys.LowSpendStrongEvidence].Withheld);
            Assert.AreEqual(70.25, trimmed[CopilotInvestmentCalculator.QuadrantKeys.LowSpendStrongEvidence].Credits, 1e-9);
            Assert.IsFalse(trimmed[CopilotInvestmentCalculator.QuadrantKeys.LowSpendThinEvidence].Withheld, "Nobody in it.");
            var json = JsonConvert.SerializeObject(concentration.WithoutSmallPopulations(5));
            Assert.IsFalse(json.Contains("777.75") || json.Contains("600.5"), json);
            Assert.AreEqual(40d, concentration.WithoutSmallPopulations(5).QuadrantMedianCredits, "Fourteen people are split at it.");
            Assert.AreEqual(777.75, concentration.Quadrants[1].Credits, 1e-9, "The cached object is never edited.");

            var few = new CopilotInvestmentConcentration { QuadrantMedianCredits = 40 };
            few.Quadrants.Add(new CopilotInvestmentQuadrant { Key = CopilotInvestmentCalculator.QuadrantKeys.HighSpendStrongEvidence, People = 3, Credits = 90 });
            Assert.IsNull(few.WithoutSmallPopulations(5).QuadrantMedianCredits, "Three people's median is one of their readings.");
        }

        /// <summary>A figure as the summary's JSON writes it, to show that a withheld one never leaves the server.</summary>
        private static string Json(double figure) => JsonConvert.ToString(figure);

        [TestMethod]
        public void BalancesOfOneToFourPeople_AreWithheldFromAReaderWithoutSeePii_WhileFiveAreShown()
        {
            foreach (var holding in new[] { 1, 4, 5 })
            {
                var people = Enumerable.Range(1, 20).Select(id => Holder(id, 10, credit: id <= holding ? Balance(id, 2468.25) : null)).ToList();
                var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));
                var total = 2468.25 * holding;
                Assert.AreEqual(total, summary.Investment.Credits.Credits.Value, 1e-9, "The control: a reader with See PII is given the total.");
                Assert.IsNotNull(summary.Sensitivity.RoiBaseIfBalancesMonthly);

                var trimmed = summary.WithoutIndividualData();
                var balances = trimmed.Investment.Credits;
                var band = trimmed.Cohorts.Single(c => c.Holders > 0);
                var json = JsonConvert.SerializeObject(trimmed);
                if (holding < 5)
                {
                    Assert.IsTrue(balances.CreditsWithheld && balances.HolderCreditsWithheld, holding + " people with a balance");
                    Assert.IsNull(balances.Credits);
                    Assert.IsNull(balances.BalanceValue);
                    Assert.IsNull(balances.HolderCredits);
                    Assert.AreEqual(holding, balances.ConsumingUsers, "How many is a count, not anyone's balance.");
                    Assert.IsNull(trimmed.Sensitivity.RoiBaseIfBalancesMonthly, "The what-if adds those balances to a cost the reader is given.");
                    Assert.IsTrue(band.CreditsWithheld);
                    Assert.IsNull(band.Credits);
                    Assert.IsTrue(trimmed.Organisation.Groups.Single().Withheld, "The one group adds up to the withheld total.");
                    Assert.IsFalse(trimmed.Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.BalancesUnverified));
                    Assert.IsFalse(trimmed.Investment.StudioCostWithheld, "Balances are never in the cost.");
                    foreach (var figure in new[] { total, Math.Round(total * 0.01, 2) })
                        Assert.IsFalse(json.Contains(Json(figure)), holding + " people with a balance: " + Json(figure) + " left the server.");
                }
                else
                {
                    Assert.IsFalse(balances.CreditsWithheld || balances.HolderCreditsWithheld || band.CreditsWithheld);
                    Assert.AreEqual(total, balances.Credits.Value, 1e-9);
                    Assert.AreEqual(total, balances.HolderCredits.Value, 1e-9);
                    Assert.AreEqual(summary.Sensitivity.RoiBaseIfBalancesMonthly, trimmed.Sensitivity.RoiBaseIfBalancesMonthly);
                    Assert.AreEqual(total, band.Credits.Value, 1e-9);
                }
                Assert.AreEqual(total, summary.Investment.Credits.Credits.Value, 1e-9, "The cached summary is never edited.");
                Assert.AreEqual(total, summary.Cohorts.Single(c => c.Holders > 0).Credits.Value, 1e-9);
            }
        }

        [TestMethod]
        public void TheFiguresOfOneToFourPeopleWithoutASeat_AreWithheldFromAReaderWithoutSeePii_WhileFiveAreShown()
        {
            foreach (var metered in new[] { 1, 4, 5 })
            {
                var people = Enumerable.Range(1, 20).Select(id => Holder(id, 10)).ToList();
                people.AddRange(Enumerable.Range(101, metered).Select(id => new CopilotInvestmentPerson
                {
                    UserId = id,
                    Department = "Sales",
                    ActiveDays = 7,
                    Credit = Balance(id, 975.5),
                }));
                var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));
                Assert.AreEqual(975.5 * metered, summary.Metered.Credits.Value, 1e-9, "The control: a reader with See PII is given them.");

                var trimmed = summary.WithoutIndividualData();
                var json = JsonConvert.SerializeObject(trimmed);
                if (metered < 5)
                {
                    Assert.IsTrue(trimmed.Metered.CreditsWithheld && trimmed.Metered.ActiveDaysWithheld);
                    Assert.IsNull(trimmed.Metered.Credits);
                    Assert.IsNull(trimmed.Metered.CreditBalanceValue);
                    Assert.IsNull(trimmed.Metered.ActiveDays);
                    Assert.IsTrue(trimmed.Evidence.UnlicensedActiveDaysWithheld);
                    Assert.IsNull(trimmed.Evidence.UnlicensedActiveDays);
                    Assert.AreEqual(metered, trimmed.Metered.People);
                    // They are everyone with a balance, so the totals are theirs too.
                    Assert.IsNull(trimmed.Investment.Credits.Credits);
                    Assert.IsNull(trimmed.Investment.Credits.NonHolderCredits);
                    Assert.IsFalse(trimmed.Investment.StudioCostWithheld, "None of them is in the cost.");
                    foreach (var figure in new[] { 975.5 * metered, Math.Round(975.5 * metered * 0.01, 2) })
                        Assert.IsFalse(json.Contains(Json(figure)), metered + " people without a seat: " + Json(figure) + " left the server.");
                }
                else
                {
                    Assert.IsFalse(trimmed.Metered.CreditsWithheld || trimmed.Metered.ActiveDaysWithheld);
                    Assert.AreEqual(975.5 * metered, trimmed.Metered.Credits.Value, 1e-9);
                    Assert.AreEqual(7L * metered, trimmed.Metered.ActiveDays);
                    Assert.AreEqual(7L * metered, trimmed.Evidence.UnlicensedActiveDays);
                }
                Assert.IsFalse(summary.Metered.StudioWithheld, "The cached summary is never edited.");
                Assert.AreEqual(7L * metered, summary.Metered.ActiveDays);
            }
        }

        [TestMethod]
        public void ATotalLessThePartsShownBesideIt_NeverGivesBackAWithheldPart()
        {
            // Ten analysed holders, each holding a balance of 50; two people without a seat, each holding 333.25. The two are
            // too few to be shown on their own. (Copilot Studio credits no longer have people to be parts of.)
            var people = Enumerable.Range(1, 10).Select(id => Holder(id, 10, credit: Balance(id, 50))).ToList();
            people.AddRange(Enumerable.Range(101, 2).Select(id => new CopilotInvestmentPerson
            {
                UserId = id,
                Department = "Sales",
                ActiveDays = 3,
                Credit = Balance(id, 333.25),
            }));
            var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));
            var trimmed = summary.WithoutIndividualData();
            var json = JsonConvert.SerializeObject(trimmed);
            Assert.IsNull(trimmed.Metered.Credits);
            Assert.AreEqual(summary.Investment.ModelledMonthlyCost, trimmed.Investment.ModelledMonthlyCost, "No Copilot Studio part is in the cost any more.");
            Assert.IsNotNull(trimmed.Value.Scenarios.Single(s => s.Scenario == CopilotInvestmentScenarios.Base).RoiMultiple);

            // Balances: the total stays, so the holders' part goes with the two people's, and the bands that add up to it.
            Assert.AreEqual(500 + 666.5, trimmed.Investment.Credits.Credits.Value, 1e-9);
            Assert.IsNull(trimmed.Investment.Credits.HolderCredits);
            Assert.IsNull(trimmed.Investment.Credits.NonHolderCredits);
            Assert.IsTrue(trimmed.Cohorts.Single(c => c.Holders > 0).CreditsWithheld, "Ten holders' balances, but they add up to the withheld part.");
            Assert.IsNull(trimmed.Sensitivity.RoiBaseIfBalancesMonthly);

            // (The holders' own 500 is null above: as a number it is also a cell of the sensitivity grid, so it is not searched for.)
            Assert.IsFalse(json.Contains(Json(666.5)), Json(666.5) + " left the server.");
            Assert.AreEqual(500, summary.Investment.Credits.HolderCredits.Value, 1e-9, "The cached summary is never edited.");
        }

        [TestMethod]
        public void AnAdoptionBandOfOneToFourHolders_IsWithheldWithEnoughOthers_WhileFiveAreShown()
        {
            foreach (var champions in new[] { 1, 4, 5 })
            {
                var people = Enumerable.Range(1, 10).Select(id => Holder(id, 10, "Established")).ToList();
                people.AddRange(Enumerable.Range(11, champions).Select(id => Holder(id, 19, "Champion")));
                people.AddRange(Enumerable.Range(31, 6).Select(id => Holder(id, 3, "Developing")));
                var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));
                var trimmed = summary.WithoutIndividualData();
                CopilotInvestmentCohort Band(string band) => trimmed.Cohorts.Single(c => c.Band == band);

                Assert.AreEqual(champions, Band("Champion").Holders, "How many is a count, never withheld.");
                Assert.IsFalse(Band("Established").Withheld);
                Assert.AreEqual(100L, Band("Established").ActiveDays);
                if (champions < 5)
                {
                    var champion = Band("Champion");
                    Assert.IsTrue(champion.Withheld && champion.CostWithheld, champions + " champions");
                    Assert.IsNull(champion.ActiveDays);
                    Assert.IsNull(champion.MedianActiveDays);
                    Assert.IsNull(champion.ShareOfActiveDays);
                    Assert.IsNull(champion.ValueBase);
                    Assert.IsNull(champion.Cost);
                    Assert.IsNull(champion.RoiBase);
                    Assert.IsTrue(Band("Developing").Withheld, "The fewest holders of the rest: withheld with it.");
                    // The report's total less the bands shown is the withheld bands together: at least five holders.
                    var behind = trimmed.Cohorts.Where(c => c.Withheld).Sum(c => c.Holders);
                    Assert.IsTrue(behind >= 5);
                    Assert.AreEqual(trimmed.Evidence.TotalActiveDays - trimmed.Cohorts.Where(c => !c.Withheld).Sum(c => c.ActiveDays ?? 0), 19L * champions + 18L);
                }
                else
                {
                    Assert.IsFalse(trimmed.Cohorts.Any(c => c.Withheld || c.CostWithheld));
                    Assert.AreEqual(19L * champions, Band("Champion").ActiveDays);
                }
                Assert.AreEqual(19L * champions, summary.Cohorts.Single(c => c.Band == "Champion").ActiveDays, "The cached summary is never edited.");
            }
        }

        [TestMethod]
        public void TheWorkbookWithoutSeePii_SaysWhyWhereThePageWithholds_AndCarriesNoWithheldFigure()
        {
            // The tenant's Copilot Studio credits, every line of them withheld under the floor of the Agent costs page (fewer than
            // five people, or no people count in a month with such a line): withheld from a reader without See PII, in the
            // workbook as on the page.
            var people = Enumerable.Range(1, 20).Select(id => Holder(id, 10)).ToList();
            var input = Input(people, Assumptions());
            input.Studio = new StudioFacts { HasData = true, TenantCredits = 4321.75, TenantShownCredits = 0, TenantWithheldLines = 4 };
            var summary = CopilotInvestmentCalculator.Calculate(input);
            var withheld = "Not shown: it could single out fewer than 5 people";

            var full = WorkbookParts(CopilotInvestmentWorkbook.Build(summary, includeIndividualData: true, buildLabel: "test"));
            var aggregates = WorkbookParts(CopilotInvestmentWorkbook.Build(summary.WithoutIndividualData(), includeIndividualData: false, buildLabel: "test"));

            Assert.IsTrue(full.Values.Any(xml => xml.Contains(">4321.75<")), "The control: a reader with See PII is given the figure.");
            Assert.IsFalse(full.Values.Any(xml => xml.Contains(withheld)));
            StringAssert.Contains(aggregates["Credits and sources"], withheld);
            foreach (var figure in new[] { 4321.75, Math.Round(4321.75 * 0.02, 2) })
                Assert.IsFalse(aggregates.Values.Any(xml => xml.Contains(">" + figure.ToString(CultureInfo.InvariantCulture) + "<")), figure + " was written.");
            Assert.IsNull(summary.Investment.MonthlyStudioCost, "No seat holder's Copilot Studio cost is known any more.");
        }

        [TestMethod]
        public void AnActionAboutOneToFourPeople_DoesNotQuoteTheirBalancesOrTheirDays_WhileFiveAreQuoted()
        {
            foreach (var few in new[] { 1, 4, 5 })
            {
                // Forty-five regular users with small balances, and as few as one of each: dormant holders among the largest
                // consumers, champions at their credit limit, and holders active on a single day - below their own break-even.
                var people = Enumerable.Range(1, 45).Select(id => Holder(id, 15, "Champion", credit: Balance(id, 10))).ToList();
                people.AddRange(Enumerable.Range(101, few).Select(id => Holder(id, 0, "Dormant", credit: Balance(id, 1000 + id + 0.25))));
                people.AddRange(Enumerable.Range(201, few).Select(id =>
                {
                    var balance = Balance(id, 10);
                    balance.LimitExhaustedRows = 1;
                    return Holder(id, 15, "Champion", credit: balance);
                }));
                people.AddRange(Enumerable.Range(301, few).Select(id => Holder(id, 1, "Trialling")));
                var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));
                CopilotInvestmentAction Cached(string code) => summary.Actions.Single(a => a.Code == code);
                Assert.AreEqual(few, Cached(CopilotInvestmentActionCodes.ReviewHighSpendThinEvidence).People, "The control.");
                Assert.AreEqual(few, Cached(CopilotInvestmentActionCodes.RaiseLimitEvidenced).People);
                Assert.AreEqual(few, Cached(CopilotInvestmentActionCodes.EnableBelowBreakEven).People);
                var highSpend = Cached(CopilotInvestmentActionCodes.ReviewHighSpendThinEvidence).Credits.Value;

                var trimmed = summary.WithoutIndividualData();
                CopilotInvestmentAction Trimmed(string code) => trimmed.Actions.Single(a => a.Code == code);
                var review = Trimmed(CopilotInvestmentActionCodes.ReviewHighSpendThinEvidence);
                var limit = Trimmed(CopilotInvestmentActionCodes.RaiseLimitEvidenced);
                var below = Trimmed(CopilotInvestmentActionCodes.EnableBelowBreakEven);
                var finding = trimmed.Findings.Single(f => f.Code == CopilotInvestmentFindingCodes.HighSpendThinEvidence);
                var json = JsonConvert.SerializeObject(new { trimmed.Actions, trimmed.Findings });
                if (few < 5)
                {
                    Assert.IsTrue(review.CreditsWithheld && review.MonthlyAmountWithheld, few + " people");
                    Assert.IsNull(review.Credits);
                    Assert.IsNull(review.MonthlyAmount);
                    Assert.IsTrue(limit.CreditsWithheld);
                    Assert.IsNull(limit.Credits);
                    Assert.IsTrue(below.MonthlyAmountWithheld && below.MetricWithheld);
                    Assert.IsNull(below.MonthlyAmount);
                    Assert.IsNull(below.Metric);
                    Assert.IsNull(finding.Values["credits"]);
                    Assert.AreEqual(few, finding.Values["people"], "How many is a count, not anyone's balance.");
                    Assert.AreEqual(few, review.People);
                    Assert.IsFalse(json.Contains(Json(highSpend)), Json(highSpend) + " left the server.");
                }
                else
                {
                    Assert.IsFalse(review.CreditsWithheld || review.MonthlyAmountWithheld || limit.CreditsWithheld || below.MonthlyAmountWithheld || below.MetricWithheld);
                    Assert.AreEqual(highSpend, review.Credits.Value, 1e-9);
                    Assert.AreEqual(Cached(CopilotInvestmentActionCodes.EnableBelowBreakEven).Metric, below.Metric);
                    Assert.AreEqual(highSpend, finding.Values["credits"].Value, 1e-9);
                }
                Assert.AreEqual(highSpend, Cached(CopilotInvestmentActionCodes.ReviewHighSpendThinEvidence).Credits.Value, 1e-9, "The cached summary is never edited.");
                Assert.IsNotNull(summary.Findings.Single(f => f.Code == CopilotInvestmentFindingCodes.HighSpendThinEvidence).Values["credits"]);
            }
        }

        [TestMethod]
        public void AFilteredView_WithholdsTenantOnlyFacts()
        {
            var input = Input(new List<CopilotInvestmentPerson> { Holder(1, 10, credit: Balance(1, 10)) }, Assumptions());
            input.Credits.Users.Add(new CreditUserFact { ObjectId = Guid.NewGuid(), Credits = 99, Quality = 2, PeriodStatus = "unverified" });
            var whole = CopilotInvestmentCalculator.Calculate(input);
            Assert.AreEqual(1, whole.Sources.Credits.UnresolvedObjects);
            Assert.AreEqual(99, whole.Sources.Credits.UnresolvedCredits);

            input.Filtered = true;
            var filtered = CopilotInvestmentCalculator.Calculate(input);
            Assert.IsNull(filtered.Sources.Credits.UnresolvedObjects);
            Assert.IsNull(filtered.Sources.Credits.UnresolvedCredits);
        }

        [TestMethod]
        public void UnmatchedBalancesAndStudioCharges_OfOneToFourAccounts_AreWithheldFromAReaderWithoutSeePii()
        {
            var input = Input(new List<CopilotInvestmentPerson> { Holder(1, 10, credit: Balance(1, 10)) }, Assumptions());
            input.Credits.Users.Add(new CreditUserFact { ObjectId = Guid.NewGuid(), Credits = 99, Quality = 2, PeriodStatus = "unverified" });
            input.Studio = new StudioFacts { HasData = true };
            input.Studio.Users.Add(new StudioUserFact { UserId = null, Credits = 7, ActiveDays = 1 });
            var summary = CopilotInvestmentCalculator.Calculate(input);
            var reason = summary.Trust.Reasons.Single(r => r.Code == CopilotInvestmentTrustCodes.CreditsUnresolved);
            Assert.AreEqual(99, reason.Values["credits"]);

            var trimmed = summary.WithoutIndividualData();

            Assert.IsNull(trimmed.Sources.Credits.UnresolvedCredits, "One unmatched account's balance is that account's.");
            Assert.IsTrue(trimmed.Sources.Credits.UnresolvedCreditsWithheld);
            Assert.AreEqual(1, trimmed.Sources.Credits.UnresolvedObjects, "The count stays: it is nobody's balance.");
            Assert.IsNull(trimmed.Sources.Studio.UnresolvedCredits, "One unmatched maker's charges are theirs.");
            Assert.IsTrue(trimmed.Sources.Studio.UnresolvedCreditsWithheld);
            var trimmedReason = trimmed.Trust.Reasons.Single(r => r.Code == CopilotInvestmentTrustCodes.CreditsUnresolved);
            Assert.IsNull(trimmedReason.Values["credits"], "The confidence reason keeps its wording without the figure.");
            Assert.AreEqual(1, trimmedReason.Values["objects"]);

            // The cached summary is never edited: a See PII reader is given the figures as before.
            Assert.AreEqual(99, summary.Sources.Credits.UnresolvedCredits);
            Assert.AreEqual(7, summary.Sources.Studio.UnresolvedCredits);
            Assert.AreEqual(99, reason.Values["credits"]);
            Assert.IsFalse(summary.Sources.Credits.UnresolvedCreditsWithheld || summary.Sources.Studio.UnresolvedCreditsWithheld);

            // Five unmatched accounts with a balance, and five unmatched makers charged: nobody's in particular.
            for (var i = 0; i < 4; i++)
            {
                input.Credits.Users.Add(new CreditUserFact { ObjectId = Guid.NewGuid(), Credits = 1, Quality = 2, PeriodStatus = "unverified" });
                input.Studio.Users.Add(new StudioUserFact { UserId = null, Credits = 1, ActiveDays = 1 });
            }
            var five = CopilotInvestmentCalculator.Calculate(input).WithoutIndividualData();
            Assert.AreEqual(103, five.Sources.Credits.UnresolvedCredits);
            Assert.AreEqual(11, five.Sources.Studio.UnresolvedCredits);
            Assert.IsFalse(five.Sources.Credits.UnresolvedCreditsWithheld || five.Sources.Studio.UnresolvedCreditsWithheld);
        }

        [TestMethod]
        public async Task Assumptions_StartEmpty_SaveWithHistory_AndRefuseAStaleOrInvalidWrite()
        {
            var clock = new DateTime(2026, 10, 27, 9, 0, 0, DateTimeKind.Utc);
            var store = new CopilotInvestmentAssumptionsStore(new InMemoryKeyValueStore(), isDurable: true, () => clock);
            var empty = await store.GetAsync();
            Assert.AreEqual(0, empty.Version);
            Assert.IsNull(empty.Assumptions.SeatPricePerMonth, "No price is invented.");

            var proposed = Assumptions(a => a.Note = "Business case \u2013 \u03a0\u03b9\u03bb\u03bf\u03c4\u03b9\u03ba\u03cc");
            var saved = await store.SaveAsync(proposed, 0, "admin@contoso.example");
            Assert.AreEqual(1, saved.Version);
            Assert.AreEqual("admin@contoso.example", saved.History.Single().ChangedBy);
            Assert.IsTrue(saved.History.Single().Changes.Any(c => c.Field == CopilotInvestmentFields.SeatPricePerMonth && c.OldValue == null && c.NewValue == "30"));
            Assert.AreEqual(proposed.Note, (await store.GetAsync()).Assumptions.Note);

            var stale = await Assert.ThrowsExceptionAsync<CopilotInvestmentAssumptionsRejectedException>(() => store.SaveAsync(Assumptions(a => a.HourlyCost = 70), 0, "other@contoso.example"));
            Assert.AreEqual(CopilotInvestmentErrorCodes.VersionConflict, stale.Code);

            var invalid = await Assert.ThrowsExceptionAsync<CopilotInvestmentAssumptionsRejectedException>(() => store.SaveAsync(Assumptions(a =>
            {
                a.Currency = null;
                a.MinutesPerActiveDay = new CopilotInvestmentRange { Conservative = 20, Base = 10, Upside = 30 };
                a.Realisation = new CopilotInvestmentRange { Conservative = 0.2, Base = 0.5, Upside = 1.5 };
            }), 1, "admin@contoso.example"));
            CollectionAssert.IsSubsetOf(new[] { CopilotInvestmentErrorCodes.CurrencyRequired, CopilotInvestmentErrorCodes.MinutesOrder,
                CopilotInvestmentErrorCodes.RealisationOutOfRange }, invalid.ValidationErrors.ToList());
            Assert.AreEqual(1, (await store.GetAsync()).Version, "A refused save changes nothing.");

            var notDurable = new CopilotInvestmentAssumptionsStore(new InMemoryKeyValueStore(), isDurable: false);
            var refused = await Assert.ThrowsExceptionAsync<CopilotInvestmentAssumptionsRejectedException>(() => notDurable.SaveAsync(Assumptions(), 0, "admin@contoso.example"));
            Assert.AreEqual(CopilotInvestmentErrorCodes.StorageNotConfigured, refused.Code);
        }

        [TestMethod]
        public void TheWorkbook_IsNoLessRedactedThanThePage_AndKeepsTenantTextAsText()
        {
            var people = new List<CopilotInvestmentPerson>
            {
                Holder(1, 10, department: "=HYPERLINK(\"https://contoso.example\",\"x\")"),
                Holder(2, 3, department: "\u0391\u03b8\u03ae\u03bd\u03b1 Sales"),
            };
            var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));

            var full = CopilotInvestmentWorkbook.Build(summary, includeIndividualData: true, buildLabel: "test");
            var aggregates = CopilotInvestmentWorkbook.Build(summary.WithoutIndividualData(), includeIndividualData: false, buildLabel: "test");

            CollectionAssert.Contains(WorkbookParts(full).Keys.ToList(), "People");
            CollectionAssert.DoesNotContain(WorkbookParts(aggregates).Keys.ToList(), "People");
            Assert.IsTrue(WorkbookParts(full)["People"].Contains("person1@contoso.example"));
            Assert.IsFalse(WorkbookParts(aggregates).Values.Any(xml => xml.Contains("@contoso.example")), "No sign-in name without See PII.");

            var organisation = WorkbookParts(aggregates)["Organisation"];
            StringAssert.Contains(organisation, "\u0391\u03b8\u03ae\u03bd\u03b1 Sales");
            Assert.IsFalse(WorkbookParts(full).Values.Any(xml => xml.Contains("<f>") || xml.Contains("<f ")), "No cell is ever a formula.");
            StringAssert.Contains(organisation, "t=\"inlineStr\"");
        }

        /// <summary>Each sheet's XML by sheet name.</summary>
        private static Dictionary<string, string> WorkbookParts(byte[] bytes)
        {
            System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            var parts = new Dictionary<string, string>();
            using (var stream = new System.IO.MemoryStream(bytes))
            using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read))
            {
                List<string> names;
                using (var workbook = zip.GetEntry("xl/workbook.xml").Open())
                    names = System.Xml.Linq.XDocument.Load(workbook).Descendants(ns + "sheet").Select(s => (string)s.Attribute("name")).ToList();
                for (int i = 0; i < names.Count; i++)
                    using (var reader = new System.IO.StreamReader(zip.GetEntry("xl/worksheets/sheet" + (i + 1) + ".xml").Open()))
                        parts[names[i]] = reader.ReadToEnd();
            }
            return parts;
        }

        [TestMethod]
        public void EverythingThePageReads_IsSerialisedWithTheNamesItExpects()
        {
            // Web API serialises with Newtonsoft defaults, so a property without [JsonProperty] reaches the page in
            // PascalCase and silently reads as undefined there.
            var people = new List<CopilotInvestmentPerson>
            {
                Holder(1, 10, credit: Balance(1, 50), studio: new StudioUserFact { UserId = 1, Credits = 10 }),
                Holder(2, 0, "Dormant"),
            };
            var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));
            var page = new CopilotInvestmentPeoplePage { Total = summary.People.Count, Rows = summary.People, Currency = "EUR", ValueAvailable = true };
            var detail = CopilotInvestmentPersonDetailBuilder.Build(summary.People[0], new PersonDetailFacts(), "EUR", From, From.AddDays(28));

            foreach (var payload in new object[] { summary, page, detail, new CreditTrendPoint() })
            {
                var names = ((Newtonsoft.Json.Linq.JContainer)Newtonsoft.Json.Linq.JToken.FromObject(payload)).Descendants().OfType<Newtonsoft.Json.Linq.JProperty>()
                    .Where(p => !(p.Parent?.Parent is Newtonsoft.Json.Linq.JProperty owner && (owner.Name == "values" || owner.Name == "provenance")))
                    .Select(p => p.Name).Distinct().ToList();
                var wrong = names.Where(n => !char.IsLower(n[0])).ToList();
                Assert.AreEqual(0, wrong.Count, payload.GetType().Name + ": " + string.Join(", ", wrong));
            }
            StringAssert.Contains(JsonConvert.SerializeObject(summary), "\"roiBaseIfBalancesMonthly\"");
            Assert.IsFalse(JsonConvert.SerializeObject(summary).Contains("person1@contoso.example"), "The summary never carries the people.");
        }

        [TestMethod]
        public void UsageReportHolders_CountAsSeats_ButStayOutOfValueAndReturn()
        {
            // Microsoft's report covers its own period: the seat is a cost, but its days are not this window's.
            var otherPeriod = Holder(2, 25, "Champion");
            otherPeriod.EvidenceOtherPeriod = true;
            otherPeriod.SignalSource = AdoptionScoring.SignalSourceUsageReport;
            var withOther = CopilotInvestmentCalculator.Calculate(Input(new List<CopilotInvestmentPerson> { Holder(1, 10), otherPeriod }, Assumptions()));
            var alone = CopilotInvestmentCalculator.Calculate(Input(new List<CopilotInvestmentPerson> { Holder(1, 10) }, Assumptions()));

            Assert.AreEqual(2, withOther.Investment.Seats.Holders);
            Assert.AreEqual(1, withOther.Investment.Seats.AnalysedHolders);
            Assert.AreEqual(1, withOther.Investment.Seats.OtherPeriodHolders);
            Assert.AreEqual(alone.Investment.ModelledWindowCost, withOther.Investment.ModelledWindowCost, "Only the matched seat is in the cost.");
            Assert.AreEqual(alone.Value.Scenarios.Single(s => s.Scenario == "base").RoiMultiple, withOther.Value.Scenarios.Single(s => s.Scenario == "base").RoiMultiple);
            Assert.AreEqual(2 * 30d, withOther.Investment.Seats.MonthlyRunRate.Value, 0.001, "The run rate still counts every seat.");
            var row = withOther.People.Single(p => p.UserId == 2);
            Assert.AreEqual(CopilotInvestmentSignals.OtherPeriod, row.Signal);
            Assert.IsNull(row.ValueBase);
            Assert.IsTrue(withOther.Trust.Reasons.Any(r => r.Code == CopilotInvestmentTrustCodes.UsageReportSignal && r.Area == CopilotInvestmentTrustAreas.Evidence));

            var onlyOther = CopilotInvestmentCalculator.Calculate(Input(new List<CopilotInvestmentPerson> { otherPeriod }, Assumptions()));
            Assert.IsFalse(onlyOther.Value.Available);
            Assert.AreEqual(CopilotInvestmentValueUnavailable.NoMatchedHolders, onlyOther.Value.UnavailableReason);
            Assert.IsFalse(onlyOther.BreakEven.Available);
            Assert.IsFalse(onlyOther.Path.Available);
            Assert.IsTrue(onlyOther.Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.NoMatchedHolders));
            Assert.IsFalse(onlyOther.Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.AssumptionsMissing), "The assumptions are all set.");
        }

        [TestMethod]
        public void ASeatHolderTheAnalysisDidNotScore_IsNeverShownAsSomeoneWithoutASeat()
        {
            var credits = new List<CreditUserFact> { Balance(7, 400) };
            var studio = new List<StudioUserFact> { new StudioUserFact { UserId = 8, Credits = 5000 } };
            var people = CopilotInvestmentPeopleBuilder.Build(null, credits, studio, _ => true, _ => null, out _, out var scoped, new[] { 7, 8 });
            Assert.IsTrue(people.All(p => p.Licensed && p.NotAnalysed));

            var input = Input(people, Assumptions());
            input.ScopedCredits = scoped;
            input.HoldersNotAnalysed = 2;
            var summary = CopilotInvestmentCalculator.Calculate(input);
            Assert.AreEqual(2, summary.Investment.Seats.Holders, "Counted once, through the not-analysed total.");
            Assert.AreEqual(0, summary.Investment.Seats.AnalysedHolders);
            Assert.AreEqual(0, summary.Metered.People, "A seat holder is not metered use.");
            Assert.IsTrue(summary.People.All(p => p.Licensed && p.Signal == CopilotInvestmentSignals.NotAnalysed));
            Assert.IsFalse(summary.Actions.Any(a => a.Code == CopilotInvestmentActionCodes.LicenceMeteredHeavy));
        }

        [TestMethod]
        public void AStudioLedgerThatCouldNotBeRead_IsSaid_ButNoLongerLowersTheReturn_WhoseCostIsLicencesOnly()
        {
            var input = Input(new List<CopilotInvestmentPerson> { Holder(1, 10) }, Assumptions());
            input.Studio = new StudioFacts { FailureCode = "studioUnavailable" };
            var summary = CopilotInvestmentCalculator.Calculate(input);

            var reason = summary.Trust.Reasons.Single(r => r.Code == CopilotInvestmentTrustCodes.StudioUnavailable);
            Assert.AreEqual("medium", reason.Impact, "Even with a Studio price set, the cost behind the return is licences only: nothing of it is missing.");
            Assert.AreEqual(CopilotInvestmentTrustAreas.Cost, reason.Area);
            Assert.AreEqual("medium", summary.Trust.Areas.Single(a => a.Area == CopilotInvestmentTrustAreas.Cost).Level);
            Assert.AreEqual("medium", summary.Trust.Level);

            input.Credits = new CreditFacts { FailureCode = "creditsUnavailable" };
            input.Studio = new StudioFacts();
            var balances = CopilotInvestmentCalculator.Calculate(input);
            Assert.IsTrue(balances.Trust.Reasons.Any(r => r.Code == CopilotInvestmentTrustCodes.CreditsUnavailable));
            Assert.IsFalse(balances.Trust.Reasons.Any(r => r.Code == CopilotInvestmentTrustCodes.CreditsMissing), "Unreadable is not the same as empty.");
            Assert.AreEqual("medium", balances.Trust.Level, "Balances are outside the return, so they do not lower its level.");
        }

        [TestMethod]
        public void EachPersonsBreakEven_IsAgainstTheirOwnCost_AndActionsDrillToExactlyThePeopleTheyCount()
        {
            // Seat-only break-even: 30 / (15 / 60 x 0.5 x 60) = 4 active days a month.
            var withStudio = Holder(3, 4, studio: new StudioUserFact { UserId = 3, Credits = 2000 });
            var review = Holder(2, 0);
            review.ReclaimEligibility = AdoptionScoring.ReclaimEligibilityTiers.Review;
            var people = new List<CopilotInvestmentPerson>
            {
                Holder(1, 0),
                review,
                withStudio,
                Holder(4, 20, "Champion", credit: Balance(4, 1200)),
                new CopilotInvestmentPerson { UserId = 5, ActiveDays = 12 },
                new CopilotInvestmentPerson { UserId = 6, Studio = new StudioUserFact { UserId = 6, Credits = 3000 } },
            };
            people[3].Credit.LimitExhaustedRows = 1;
            var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));

            var studioRow = summary.People.Single(p => p.UserId == 3);
            var months = 28 / CopilotInvestmentCalculator.AverageMonthDays;
            var ownCost = 30 * months + 2000 * 0.02;
            Assert.AreEqual(ownCost / 7.5 / months, studioRow.BreakEvenDaysPerMonth.Value, 0.006);
            Assert.IsTrue(studioRow.BreakEvenGapDaysPerMonth > 0, "Their Studio credits add days a seat alone would not need.");
            Assert.IsTrue(studioRow.Flags.Contains(CopilotInvestmentFlags.BelowBaseBreakEven));

            foreach (var action in summary.Actions.Where(a => a.Flag != null))
                Assert.AreEqual(action.People, summary.People.Count(p => p.Flags.Contains(action.Flag)), action.Code);
            CollectionAssert.IsSubsetOf(new[]
            {
                CopilotInvestmentActionCodes.ReclaimIdle, CopilotInvestmentActionCodes.ReviewIdle, CopilotInvestmentActionCodes.EnableBelowBreakEven,
                CopilotInvestmentActionCodes.ExpandEvidenced, CopilotInvestmentActionCodes.RaiseLimitEvidenced, CopilotInvestmentActionCodes.LicenceMeteredHeavy,
            }, summary.Actions.Select(a => a.Code).ToList());
            Assert.IsTrue(summary.Actions.All(a => a.Effect != null && CopilotInvestmentActionEffects.All.Contains(a.Effect)));
        }

        [TestMethod]
        public void ReclaimingSeats_FreesTheSeatCostOnly_AndThePathSaysWhatClosesTheGap()
        {
            var idle = Holder(1, 0, studio: new StudioUserFact { UserId = 1, Credits = 1000 });
            var people = new List<CopilotInvestmentPerson> { idle, Holder(2, 3), new CopilotInvestmentPerson { UserId = 3, ActiveDays = 12 } };
            var summary = CopilotInvestmentCalculator.Calculate(Input(people, Assumptions()));

            var months = 28 / CopilotInvestmentCalculator.AverageMonthDays;
            var seat = 30 * months;
            var cost = 2 * seat + 1000 * 0.02;
            var value = 3 * 7.5;
            Assert.AreEqual(Math.Round(value / (cost - seat), 4), summary.Sensitivity.RoiBaseAfterReclaim.Value, 0.0001,
                "The idle holder's Studio use is billed whether or not they keep a seat.");
            var path = summary.Path;
            Assert.IsTrue(path.Available);
            Assert.AreEqual(Math.Round((cost - value) / months, 2), path.MonthlyGap.Value, 0.01);
            Assert.AreEqual(Math.Round((cost - value) / months / 7.5, 1), path.ExtraActiveDaysPerMonth);
            Assert.AreEqual(1, path.Reclaimable);
            Assert.AreEqual(1, path.EvidencedWithoutSeat);
            Assert.AreEqual(1, path.Reassignable);
            Assert.AreEqual(0, path.NetNewSeats);
            Assert.AreEqual(Math.Round(seat / months, 2), summary.Actions.Single(a => a.Code == CopilotInvestmentActionCodes.ReclaimIdle).MonthlyAmount);
        }

        [TestMethod]
        public void TheDistribution_SplitsAtTheBreakEven_SoNoBarStraddlesIt()
        {
            // Break-even is 30 / 7 = 4.29 days a month. 28 days is 0.92 months, so 4 active days is 4.35 a month - just at
            // or above it - and 3 is below it.
            var people = new List<CopilotInvestmentPerson> { Holder(1, 0), Holder(2, 1), Holder(3, 3), Holder(4, 4), Holder(5, 12) };
            var assumptions = Assumptions(a => a.MinutesPerActiveDay = new CopilotInvestmentRange { Conservative = 10, Base = 14, Upside = 30 });
            var summary = CopilotInvestmentCalculator.Calculate(Input(people, assumptions));
            var breakEven = 30 / (14 / 60d * 0.5 * 60);

            var buckets = summary.Evidence.Distribution;
            Assert.AreEqual(people.Count, buckets.Sum(b => b.Holders));
            Assert.IsTrue(buckets.Any(b => b.MaxDaysPerMonth.HasValue && Math.Abs(b.MaxDaysPerMonth.Value - Math.Round(breakEven, 2)) < 0.01));
            Assert.IsTrue(buckets.All(b => b.BelowBreakEven.HasValue));
            Assert.IsFalse(buckets.Any(b => b.Key == "range" && b.MaxDaysPerMonth.HasValue && b.MaxDaysPerMonth.Value - b.MinDaysPerMonth < 1),
                "The fixed edge at 5 gives way to the break-even rather than leaving a sliver beside it.");
            var below = buckets.Where(b => b.BelowBreakEven == true).Sum(b => b.Holders);
            var above = buckets.Where(b => b.BelowBreakEven == false).Sum(b => b.Holders);
            var months = 28 / CopilotInvestmentCalculator.AverageMonthDays;
            Assert.AreEqual(people.Count(p => p.ActiveDays / months >= breakEven), above);
            Assert.AreEqual(people.Count - above, below);
        }

        [TestMethod]
        public void StudioTrend_IsOnlyComparedLikeForLike_AndTheWeeklyTrendOnlyForTheWholeTenant()
        {
            var input = Input(new List<CopilotInvestmentPerson> { Holder(1, 10) }, Assumptions());
            input.Studio = new StudioFacts { HasData = true, PriorComplete = false, TenantCredits = 500, TenantPriorCredits = 50 };
            var partial = CopilotInvestmentCalculator.Calculate(input);
            Assert.IsNull(partial.Investment.Studio.PriorCredits, "A ledger that starts inside the previous period would read as growth.");
            Assert.IsNull(partial.Findings.Single(f => f.Code == CopilotInvestmentFindingCodes.StudioTrend).Values["prior"]);
            input.Studio.PriorComplete = true;
            Assert.AreEqual(50d, CopilotInvestmentCalculator.Calculate(input).Investment.Studio.PriorCredits);

            input.WeeklyActiveHoldersUnavailable = CopilotInvestmentTrajectoryUnavailable.Filtered;
            var filtered = CopilotInvestmentCalculator.Calculate(input);
            Assert.IsFalse(filtered.Trajectory.Available);
            Assert.AreEqual(CopilotInvestmentTrajectoryUnavailable.Filtered, filtered.Trajectory.UnavailableReason);

            input.WeeklyActiveHoldersUnavailable = null;
            input.WeeklyActiveHolders = Enumerable.Range(0, 14)
                .Select(i => new AdoptionTimePoint { WeekStart = From.AddDays(7 * (i - 14)), Value = i == 5 ? (double?)null : 1 })
                .ToList();
            var tenant = CopilotInvestmentCalculator.Calculate(input);
            Assert.IsTrue(tenant.Trajectory.Available);
            Assert.AreEqual(CopilotInvestmentCalculator.TrajectoryWeeks, tenant.Trajectory.Weeks.Count, "The most recent weeks only.");
            Assert.IsTrue(tenant.Trajectory.Weeks.Any(w => w.ActiveHolders == null), "A week the audit import misses stays absent, not zero.");
            Assert.AreEqual(1d, tenant.Trajectory.Weeks.Last().Share);
            Assert.IsTrue(tenant.Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.Trajectory));
        }

        [DataTestMethod]
        [DataRow(0, false)]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        [DataRow(20, false)]
        public void ThePoolsConsumption_OfOneToFourAccountsInTheTenant_IsWithheldFromAReaderWithoutSeePii_InAFilteredViewToo(int consumers, bool withheld)
        {
            var consumed = 1234.5 * consumers;
            var input = Input(Enumerable.Range(1, 30).Select(id => Holder(id, 10)).ToList(), Assumptions());
            input.Filtered = true;
            input.Credits.Users.AddRange(Enumerable.Range(1, consumers).Select(id => Balance(id, 1234.5)));
            input.Credits.Context = new CreditContextFact
            {
                TenantBalances =
                {
                    new CostTenantBalance
                    {
                        BillingMethod = "prepaidCredits", PurchasedQuantity = 90000, ConsumedQuantity = consumed, RemainingQuantity = 90000 - consumed,
                        Unit = CopilotInvestmentSql.CreditUnit,
                    },
                },
            };
            var summary = CopilotInvestmentCalculator.Calculate(input);

            var trimmed = summary.WithoutIndividualData();
            var pool = trimmed.TenantBalances.Single();
            Assert.AreEqual(withheld, pool.Withheld);
            Assert.AreEqual(withheld ? (double?)null : consumed, pool.Consumed);
            Assert.AreEqual(withheld ? (double?)null : 90000 - consumed, pool.Remaining);
            Assert.AreEqual(90000d, pool.Purchased);
            Assert.AreEqual(consumed, summary.TenantBalances.Single().Consumed, "The cached summary is never edited.");

            var remaining = ">" + (90000 - consumed).ToString(CultureInfo.InvariantCulture) + "<";
            var sheet = WorkbookParts(CopilotInvestmentWorkbook.Build(trimmed, includeIndividualData: false, buildLabel: "test"))["Credits and sources"];
            Assert.AreEqual(!withheld, sheet.Contains(remaining), "The workbook says what the page does.");
        }

        [TestMethod]
        public void AWeekOfOneToFourActiveSeatHolders_IsWithheldFromAReaderWithoutSeePii_WithTheFindingThatQuotesIt()
        {
            var input = Input(Enumerable.Range(1, 30).Select(id => Holder(id, 10)).ToList(), Assumptions());
            CopilotInvestmentSummary Of(params double?[] weeks)
            {
                input.WeeklyActiveHolders = weeks.Select((value, i) => new AdoptionTimePoint { WeekStart = From.AddDays(7 * (i - weeks.Length)), Value = value }).ToList();
                return CopilotInvestmentCalculator.Calculate(input);
            }
            bool Quoted(CopilotInvestmentSummary s) => s.Findings.Any(f => f.Code == CopilotInvestmentFindingCodes.Trajectory);

            var summary = Of(20, 0, 1, 4, 5, null, 22);
            var trimmed = summary.WithoutIndividualData();
            CollectionAssert.AreEqual(new double?[] { 20, 0, null, null, 5, null, 22 }, trimmed.Trajectory.Weeks.Select(w => w.ActiveHolders).ToList());
            CollectionAssert.AreEqual(new[] { false, false, true, true, false, false, false }, trimmed.Trajectory.Weeks.Select(w => w.Withheld).ToList(),
                "A week of nobody is a zero, and a week the import misses is missing rather than withheld.");
            Assert.IsTrue(trimmed.Trajectory.Weeks.Where(w => w.Withheld).All(w => w.Share == null), "The share gives the count back.");
            Assert.IsTrue(Quoted(trimmed), "It quotes the first and the last week, which are both shown.");
            Assert.AreEqual(1d, summary.Trajectory.Weeks[2].ActiveHolders, "The cached summary is never edited.");

            foreach (var ends in new[] { Of(4, 20, 22), Of(20, 22, 4) })
            {
                Assert.IsTrue(Quoted(ends));
                Assert.IsFalse(Quoted(ends.WithoutIndividualData()), "The finding would say what the week does not.");
            }
        }

        [TestMethod]
        public void APersonsTrend_ComparesEqualHalvesOfTheWindow_SoSteadyUseIsNeverADecline()
        {
            var from = new DateTime(2026, 9, 30, 0, 0, 0, DateTimeKind.Utc);
            var to = from.AddDays(28);
            var person = new CopilotInvestmentPersonRow { UserId = 1, Licensed = true, Flags = new List<string>() };
            PersonDetailFacts Facts(Func<DateTime, bool> active)
            {
                var facts = new PersonDetailFacts { ActivityAssessed = true };
                for (var day = from; day < to; day = day.AddDays(1))
                    if (day.DayOfWeek != DayOfWeek.Saturday && day.DayOfWeek != DayOfWeek.Sunday && active(day))
                        facts.Activity.Add(new PersonActivityRow { ActivityDate = day, AppHost = "Word", Turns = day < from.AddDays(3) ? 40 : 2 });
                return facts;
            }

            // Every working day, with a burst of prompts at the start: steady use, not a decline.
            var steady = CopilotInvestmentPersonDetailBuilder.Build(person, Facts(_ => true), "EUR", from, to);
            CollectionAssert.DoesNotContain(steady.Evidence, CopilotInvestmentPersonDetailBuilder.EvidenceCodes.Declining);
            CollectionAssert.DoesNotContain(steady.Evidence, CopilotInvestmentPersonDetailBuilder.EvidenceCodes.Growing);

            var fading = CopilotInvestmentPersonDetailBuilder.Build(person, Facts(d => d < from.AddDays(14)), "EUR", from, to);
            CollectionAssert.Contains(fading.Evidence, CopilotInvestmentPersonDetailBuilder.EvidenceCodes.Declining);
            var building = CopilotInvestmentPersonDetailBuilder.Build(person, Facts(d => d >= from.AddDays(14)), "EUR", from, to);
            CollectionAssert.Contains(building.Evidence, CopilotInvestmentPersonDetailBuilder.EvidenceCodes.Growing);
        }

        [TestMethod]
        public void APersonsTrend_IsShownForTheDefaultRollingWindow_WhichEndsPartwayThroughToday()
        {
            // The portal's default: 28 days ending now. Its exclusive bound is a time of day, not a midnight, and the
            // controller hands it straight to the builder. Cut at today's midnight the window read as 27 days, so each
            // half was 13 - under the minimum - and no trend was ever shown for it. A window that ends on a midnight,
            // as the test above builds, never showed that. Explicit dates are checked alongside: they must not change.
            var now = new DateTime(2026, 10, 28, 15, 30, 0, DateTimeKind.Utc);
            var person = new CopilotInvestmentPersonRow { UserId = 1, Licensed = true, Flags = new List<string>() };

            foreach (var range in new[] { AdoptionDateRange.Create(28, null, null, now), AdoptionDateRange.Create(28, "2026-10-01", "2026-10-28", now.AddDays(3)) })
            {
                var label = range.UsesExplicitDates ? "explicit dates" : "rolling window";
                var lastDay = CopilotInvestmentWindow.LastDay(range);
                var middle = range.FromUtc.AddDays(14);

                List<string> Evidence(Func<DateTime, bool> active)
                {
                    var facts = new PersonDetailFacts { ActivityAssessed = true };
                    for (var day = range.FromUtc; day <= lastDay; day = day.AddDays(1))
                        if (day.DayOfWeek != DayOfWeek.Saturday && day.DayOfWeek != DayOfWeek.Sunday && active(day))
                            facts.Activity.Add(new PersonActivityRow { ActivityDate = day, AppHost = "Word", Turns = 2 });
                    return CopilotInvestmentPersonDetailBuilder.Build(person, facts, "EUR", range.FromUtc, range.ToExclusiveUtc).Evidence;
                }

                var steady = Evidence(_ => true);
                CollectionAssert.DoesNotContain(steady, CopilotInvestmentPersonDetailBuilder.EvidenceCodes.Declining, label);
                CollectionAssert.DoesNotContain(steady, CopilotInvestmentPersonDetailBuilder.EvidenceCodes.Growing, label);
                CollectionAssert.Contains(Evidence(d => d < middle), CopilotInvestmentPersonDetailBuilder.EvidenceCodes.Declining, label);
                CollectionAssert.Contains(Evidence(d => d >= middle), CopilotInvestmentPersonDetailBuilder.EvidenceCodes.Growing, label);
            }
        }

        [TestMethod]
        public void ARollingWindowsTrend_CountsTodayInItsSecondHalf()
        {
            // Active only on the last three days of a 90-day window, today among them: new use, however recent. Today is
            // part of a rolling window, so the second half must reach it; ending at today's midnight counted two days.
            var now = new DateTime(2026, 10, 28, 15, 30, 0, DateTimeKind.Utc);
            var range = AdoptionDateRange.Create(90, null, null, now);
            var person = new CopilotInvestmentPersonRow { UserId = 1, Licensed = true, Flags = new List<string>() };
            var facts = new PersonDetailFacts { ActivityAssessed = true };
            foreach (var daysAgo in new[] { 0, 1, 2 })
                facts.Activity.Add(new PersonActivityRow { ActivityDate = now.Date.AddDays(-daysAgo), AppHost = "Word", Turns = 5 });

            var detail = CopilotInvestmentPersonDetailBuilder.Build(person, facts, "EUR", range.FromUtc, range.ToExclusiveUtc);

            CollectionAssert.Contains(detail.Evidence, CopilotInvestmentPersonDetailBuilder.EvidenceCodes.Growing);
        }

        [TestMethod]
        public void ThePeopleList_SortsEveryoneBeforePaging_MissingValuesLast_TiesByName()
        {
            var rows = Enumerable.Range(1, 120).Select(i => new CopilotInvestmentPersonRow
            {
                UserId = i,
                UserPrincipalName = $"person{i:000}@contoso.example",
                Licensed = i % 2 == 0,
                Band = i % 3 == 0 ? null : i % 3 == 1 ? "Developing" : "Dormant",
                ActiveDaysPerMonth = i % 10,
                AppsUsed = i % 4,
                Cost = i % 5 == 0 ? (double?)null : i,
                Credits = i == 117 ? 5000 : i % 7 == 0 ? (double?)null : i,
                StudioCredits = 200 - i,
                BreakEvenDaysPerMonth = i % 6 == 0 ? (double?)null : 30 - i % 30,
                Signal = i == 101 ? CopilotInvestmentSignals.Supported : i == 2 ? "someFutureSignal" : CopilotInvestmentSignals.NoEvidence,
            }).ToList();
            List<int> Ids(string key, bool descending) => CopilotInvestmentAPIController.SortPeople(rows, key, descending).Select(r => r.UserId).ToList();
            bool HasCredits(int id) => rows[id - 1].Credits.HasValue;

            // The largest balance is the 117th person's: past the first page of fifty, and first once the column is sorted.
            Assert.AreEqual(117, Ids("credits", true).First());
            Assert.AreEqual(1, Ids("credits", false).First());
            // People with no balance sort last whichever way the column is read.
            var withBalance = rows.Count(r => r.Credits.HasValue);
            foreach (var descending in new[] { true, false })
            {
                var order = Ids("credits", descending);
                Assert.IsTrue(order.Take(withBalance).All(HasCredits) && order.Skip(withBalance).All(id => !HasCredits(id)), "descending: " + descending);
            }
            Assert.IsTrue(Ids("cost", false).Skip(rows.Count(r => r.Cost.HasValue)).All(id => !rows[id - 1].Cost.HasValue));
            Assert.IsTrue(Ids("breakEven", true).Skip(rows.Count(r => r.BreakEvenDaysPerMonth.HasValue)).All(id => !rows[id - 1].BreakEvenDaysPerMonth.HasValue));

            // Text, yes/no and numbers both ways.
            Assert.AreEqual(1, Ids("user", false).First());
            Assert.AreEqual(120, Ids("user", true).First());
            CollectionAssert.AreEqual(rows.Where(r => r.Licensed).Select(r => r.UserId).ToList(), Ids("licensed", true).Take(60).ToList(),
                "Licensed people first, in name order.");
            Assert.IsFalse(rows[Ids("licensed", false).First() - 1].Licensed);
            Assert.AreEqual(1, Ids("studioCredits", true).First());
            Assert.AreEqual(120, Ids("studioCredits", false).First());

            // Derived orders: a band by how established the habit is, a signal by the strength of its evidence; neither is alphabetical.
            var bands = Ids("band", true);
            Assert.AreEqual("Developing", rows[bands.First() - 1].Band);
            Assert.IsNull(rows[bands.Last() - 1].Band, "No band sorts last.");
            Assert.AreEqual("Dormant", rows[Ids("band", false).First() - 1].Band);
            Assert.AreEqual(101, Ids("signal", true).First());
            Assert.AreEqual(2, Ids("signal", true).Last(), "A signal this build does not know has no rank, so it sorts last.");
            Assert.AreEqual(2, Ids("signal", false).Last());

            // Ties fall back to the name, then the id, so a page boundary never moves between two identical requests.
            var apps = Ids("apps", true);
            CollectionAssert.AreEqual(apps, Ids("apps", true));
            CollectionAssert.AreEqual(rows.Where(r => r.AppsUsed == 3).Select(r => r.UserId).ToList(), apps.Take(30).ToList());
            CollectionAssert.AreEqual(new[] { 3, 13, 23 }, Ids("activeDays", true).Where(id => rows[id - 1].ActiveDaysPerMonth == 3).Take(3).ToList());
        }

        [TestMethod]
        public void TheHost_LetsThroughAUserFilterWithEveryWhatIfFigure()
        {
            // The export is a plain link, so the reader's filter and what-if figures ride on the query string; over the
            // host's 2,048-character default IIS answers a bare 404.15 before the controller can explain anything.
            var directory = new System.IO.DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            string config = null;
            while (directory != null && config == null)
            {
                var candidate = System.IO.Path.Combine(directory.FullName, "Web", "Web.Template.config");
                config = System.IO.File.Exists(candidate) ? System.IO.File.ReadAllText(candidate) : null;
                directory = directory.Parent;
            }

            Assert.IsNotNull(config, "Web.Template.config was not found.");
            var location = System.Text.RegularExpressions.Regex.Match(config, "<location path=\"api/CopilotInvestment\">(.*?)</location>",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.IsTrue(location.Success);
            StringAssert.Contains(location.Groups[1].Value, "maxQueryStringLength=\"16384\"");
            StringAssert.Contains(location.Groups[1].Value, "maxQueryString=\"16384\"");
        }

        [TestMethod]
        public void EveryApiThatTakesAUserFilter_HasTheLargeQueryStringAllowanceInTheHostConfig()
        {
            // A <location> allowance covers one controller's route prefix and nothing else: api/CopilotSpend shipped with a
            // free-form userFilter on four routes and no block of its own, so a long (but valid) filter got IIS's bare 404.15.
            // The pins above name one controller each; this one finds every controller that takes a filter, so the next one
            // cannot ship without its block.
            var withFilter = PortalTestHost.WebControllers()
                .Where(c => c.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                    .Any(m => m.GetParameters().Any(p => p.Name == "userFilter" && p.ParameterType == typeof(string))))
                .ToList();
            CollectionAssert.IsSubsetOf(
                new[] { "CopilotAdoptionAPIController", "CopilotInvestmentAPIController", "CopilotSpendAPIController", "ActivityAnalysisAPIController" },
                withFilter.Select(c => c.Name).ToList(),
                "The scan no longer finds the controllers known to take a userFilter, so it would pass vacuously.");

            var directory = new System.IO.DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            string config = null;
            while (directory != null && config == null)
            {
                var candidate = System.IO.Path.Combine(directory.FullName, "Web", "Web.Template.config");
                config = System.IO.File.Exists(candidate) ? System.IO.File.ReadAllText(candidate) : null;
                directory = directory.Parent;
            }

            Assert.IsNotNull(config, "Web.Template.config was not found.");
            foreach (var controller in withFilter)
            {
                var prefix = controller.GetCustomAttributes(typeof(System.Web.Http.RoutePrefixAttribute), true)
                    .Cast<System.Web.Http.RoutePrefixAttribute>().Single().Prefix;
                var location = System.Text.RegularExpressions.Regex.Match(config,
                    "<location path=\"" + System.Text.RegularExpressions.Regex.Escape(prefix) + "\">(.*?)</location>",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
                Assert.IsTrue(location.Success, $"Web.Template.config has no <location path=\"{prefix}\"> block, but {controller.Name} takes a free-form userFilter on the query string.");
                StringAssert.Contains(location.Groups[1].Value, "maxQueryStringLength=\"16384\"", prefix);
                StringAssert.Contains(location.Groups[1].Value, "maxQueryString=\"16384\"", prefix);
            }
        }

        [TestMethod]
        public void AReadersWhatIf_ReplacesOnlyWhatItSets_SaysWhereEachFigureCameFrom_AndParsesInvariantly()
        {
            var tenant = Assumptions(a => a.CreditPrice = null);
            var provenance = new Dictionary<string, string>();
            var applied = new CopilotInvestmentScenario { HourlyCost = 80, MinutesBase = 20 }.ApplyTo(tenant, provenance);
            Assert.AreEqual(80, applied.HourlyCost);
            Assert.AreEqual(20, applied.MinutesPerActiveDay.Base);
            Assert.AreEqual(30, applied.SeatPricePerMonth);
            Assert.AreEqual(CopilotInvestmentProvenance.Scenario, provenance[CopilotInvestmentFields.HourlyCost]);
            Assert.AreEqual(CopilotInvestmentProvenance.Tenant, provenance[CopilotInvestmentFields.SeatPricePerMonth]);
            Assert.AreEqual(CopilotInvestmentProvenance.Missing, provenance[CopilotInvestmentFields.CreditPrice]);
            Assert.AreEqual(30, tenant.MinutesPerActiveDay.Upside, "The tenant defaults are never edited.");
            Assert.AreEqual(15, tenant.MinutesPerActiveDay.Base);

            var broken = Assert.ThrowsException<CopilotInvestmentAssumptionsRejectedException>(() =>
                new CopilotInvestmentScenario { MinutesBase = 45 }.ApplyTo(tenant, null));
            Assert.AreEqual(CopilotInvestmentErrorCodes.ScenarioInvalid, broken.Code);

            var previous = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("es-ES");
                var parsed = CopilotInvestmentAPIController.ParseScenario(new[] { new KeyValuePair<string, string>("realisationBase", "0.5") });
                Assert.AreEqual(0.5, parsed.RealisationBase, "A link means the same thing on every server, whatever its culture.");
                Assert.ThrowsException<CopilotInvestmentAssumptionsRejectedException>(() =>
                    CopilotInvestmentAPIController.ParseScenario(new[] { new KeyValuePair<string, string>("seatPrice", "thirty") }));
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = previous;
            }
        }

        [TestMethod]
        public void AWhatIfInAnotherCurrency_IsRefused_UnlessItRestatesEveryMoneyFigureTheOrganisationSet()
        {
            // The organisation's figures are in EUR: seat 30, credits 0.01 and 0.02, an hour 60.
            var tenant = Assumptions();

            // Only the currency and two prices: the credit prices would still be the organisation's euros, shown as dollars.
            var relabelled = Assert.ThrowsException<CopilotInvestmentAssumptionsRejectedException>(() =>
                new CopilotInvestmentScenario { Currency = "usd", SeatPricePerMonth = 32, HourlyCost = 65 }.ApplyTo(tenant, null));
            Assert.AreEqual(CopilotInvestmentErrorCodes.ScenarioInvalid, relabelled.Code, "A refused what-if, as the page and the workbook link expect.");
            CollectionAssert.Contains(relabelled.ValidationErrors.ToList(), CopilotInvestmentErrorCodes.CurrencyChangeNeedsPrices);
            Assert.ThrowsException<CopilotInvestmentAssumptionsRejectedException>(() =>
                new CopilotInvestmentScenario { Currency = "USD" }.ApplyTo(tenant, null), "A currency on its own relabels every figure.");

            // Every money figure restated in the new currency: nothing of the organisation's is relabelled.
            var restated = new CopilotInvestmentScenario
            {
                Currency = "USD", SeatPricePerMonth = 32, CreditPrice = 0.011, StudioCreditPrice = 0.021, HourlyCost = 65,
            }.ApplyTo(tenant, null);
            Assert.AreEqual("USD", restated.Currency);
            Assert.AreEqual(0.011, restated.CreditPrice);

            // The organisation's own currency, however it is typed, is not a change.
            var same = new CopilotInvestmentScenario { Currency = " eur ", HourlyCost = 70 }.ApplyTo(tenant, null);
            Assert.AreEqual("EUR", same.Currency);
            Assert.AreEqual(30, same.SeatPricePerMonth);

            // A price the organisation never set has nothing to relabel, so it need not be given.
            var withoutCredits = Assumptions(a => { a.CreditPrice = null; a.StudioCreditPrice = null; });
            var priced = new CopilotInvestmentScenario { Currency = "USD", SeatPricePerMonth = 32, HourlyCost = 65 }.ApplyTo(withoutCredits, null);
            Assert.AreEqual("USD", priced.Currency);
            Assert.IsNull(priced.CreditPrice);
            Assert.AreEqual("USD", new CopilotInvestmentScenario { Currency = "USD", SeatPricePerMonth = 32 }
                .ApplyTo(new CopilotInvestmentAssumptions(), null).Currency, "An organisation with no figures has no money to relabel.");

            // The workbook link says why, in the reader's language.
            var spanish = Common.Entities.Localisation.PortalLanguage.Spanish;
            var es = Common.Entities.Localisation.PortalCatalog.For(CopilotInvestmentWorkbook.CatalogModule, spanish);
            Assert.IsTrue(es.Has("copilotInvestment.settings.error." + CopilotInvestmentErrorCodes.CurrencyChangeNeedsPrices));
            Assert.AreEqual(
                es.Text("copilotInvestment.workbook.error.whatIf", ("errors", es.Text("copilotInvestment.settings.error.currencyChangeNeedsPrices"))),
                CopilotInvestmentAPIController.WhatIfWorkbookError(relabelled, spanish).Content.ReadAsStringAsync().Result);
        }

        [TestMethod]
        public void Ranks_CountTheExactFraction_EvenWhereFloatingPointLandsJustAboveAWholeNumber()
        {
            int people = 100;
            double fraction = 0.07;
            Assert.AreEqual(8d, Math.Ceiling(people * fraction), "The premise: 100 x 0.07 is 7.000000000000001, so a plain ceiling is one too many.");
            Assert.AreEqual(7, CopilotInvestmentStatistics.TopCount(people, fraction));
            Assert.AreEqual(7, CopilotInvestmentStatistics.NearestRank(people, fraction));

            Assert.AreEqual(3, CopilotInvestmentStatistics.TopCount(30, 0.1), "30 x 0.1 is exactly 3: the fractions the reports use are unaffected.");
        }
    }
}
