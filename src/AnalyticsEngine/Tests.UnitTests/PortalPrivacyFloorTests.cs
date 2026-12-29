extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models;
using AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp;
using Common.Entities.ActivityAnalysis;
using Common.Entities.AgentProfile;
using Common.Entities.CopilotAdoption;
using Common.Entities.CopilotInvestment;
using Common.Entities.CopilotSpend;
using Common.Entities.LicenceActivity;
using Common.Entities.PromptCategories;
using Common.Entities.SpoWebActivity;
using Common.Entities.TeamsExplorer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Tests.UnitTests
{
    /// <summary>
    /// The privacy floor (#844): a reader without See PII is never served a figure of what fewer than five people did. How
    /// many people there are can be shown, even when it is one to four: a head count says nothing about what any of them did.
    /// Every Web API action such a reader can call is classified here, as <see cref="PortalPermissionTests"/> records who
    /// may call each one.
    /// </summary>
    /// <remarks>
    /// <para>Each action is one of: <b>no grouped figures</b> (status, settings, names, or figures with no person behind
    /// them); <b>floored</b>, naming the code that applies the floor and the tests that prove it; or a <b>known gap</b>,
    /// grouped figures served without a floor. A narrowing parameter the action refuses without See PII is listed with the
    /// test that proves the refusal.</para>
    /// <para>A floored action can carry an <b>accepted residual</b>: something its figures can still say about a few people
    /// that was decided to be kept, with who decided it. A known gap is one that nobody has decided on. It is
    /// reported in this test's output and does not fail it, and stays visible here until it is fixed or accepted.</para>
    /// <para>Actions that need Administration or See PII are out of scope: a reader without See PII cannot call them, and
    /// with roles switched off (<c>EnforcePortalRoles=false</c>) every reader holds See PII.</para>
    /// </remarks>
    [TestClass]
    public class PortalPrivacyFloorTests
    {
        /// <summary>
        /// How an accepted residual opens. The maintainer left #844's open questions to Copilot, which decided them; they are
        /// open to change in review.
        /// </summary>
        private const string Accepted = "Accepted (#844, decided 2026-12-22 under the maintainer's delegation): ";

        private static readonly Regex AcceptedBy = new Regex(@"^Accepted \(#\d+, [^)]+\): \S");

        /// <summary>What the Investment report's count-only decision leaves.</summary>
        private const string InvestmentAlternateViews = Accepted
            + "the count-only view and the figures withheld with it hold within one report as it is shown. The same people broken "
            + "down another way, or counted by another report from its own source, are floored there on their own.";

        /// <summary>The Copilot Studio ledger's lines without a number of people (<c>CopilotStudioLedgerFloor</c>).</summary>
        private const string LedgerLinesOfNobody = Accepted
            + "a Copilot Studio charge Microsoft reports with no number of people is billed to an agent and not to anyone, so like "
            + "an Azure resource's cost it is shown (#872, judgement call 4; #944), unless its month has a charge of 1-4 people.";

        /// <summary>The counts of the credit balances.</summary>
        private const string PeopleWithABalance = Accepted
            + "how many people have a credit reading, consumed any, reached a limit or are not entitled is a count, never what "
            + "anyone consumed. It stays when it is 1-4, as the count-only view keeps the seat count.";

        /// <summary>#872's judgement call 2.</summary>
        private const string MicrosoftAppBreakdowns = Accepted
            + "a breakdown by Microsoft app, platform or AI model is of Microsoft's catalogue, not of a group of people (#872, "
            + "judgement call 2), once five or more people are behind the figures it breaks down.";

        /// <summary>#872's judgement call 3.</summary>
        private const string PeopleWithoutActivity = Accepted
            + "a count of people less a smaller count of people inside it gives how many had no activity of some kind, never what "
            + "anyone did (#872, judgement call 3). Flooring it would blank most weeks of any stable population.";

        /// <summary>#844's S3-3, for every report whose figures of one period can be taken from another's.</summary>
        private const string OverlappingPeriods = Accepted
            + "the periods a reader can choose overlap, so one period's figure less another's is what happened in the days between, "
            + "and nothing checks how many people were active on those days (S3-3). It takes a deliberate comparison of two reports "
            + "and never says who. Rounding every period but the default was built and rejected the same day (#1129): it distorted trends "
            + "and totals for every reader without See PII, in an organisation of any size, and left the periods shorter than the "
            + "default open.";

        /// <summary>Why the periods of Copilot spend cannot be taken from one another (#844, S3-3).</summary>
        private const string PeriodsOfLedgerLines =
            "Its periods overlap and give nothing back: a ledger line is shown or withheld alike in every period that holds it, so "
            + "one period less another is a sum of shown lines, and the balances are the latest reading whatever the period.";

        /// <summary>Why the periods of the balance trends cannot be taken from one another (#844, S3-3).</summary>
        private const string PeriodsOfReadings =
            "Its periods overlap and give nothing back: a reading is of its own date, never added up, and the same in every period.";

        /// <summary>The lists of the Teams Collaboration and Conversations tabs, each safe on its own (#844, P4-1).</summary>
        private const string TeamsListsApart = Accepted
            + "the team, channel and sentiment lists are each floored on their own. The team rows count members from each team's "
            + "latest snapshot, the channel and sentiment rows from the last 7 days', so a team left out of one list, as too small "
            + "or to protect one that is, can be shown in another.";

        /// <summary>
        /// Figures of the SharePoint web activity tabs that are about part of the people behind them, or about a week and a
        /// category at once. No visit, page or person is named by any of them.
        /// </summary>
        private const string WebActivityFinerFigures = Accepted
            + "a figure about some of the people behind a tab of five or more is not counted apart: the mobile share, struggling "
            + "visits, dead-end searches, measured visits, page views with no location, medians, and one week of a site, country, "
            + "device or period of the day that is itself shown.";

        /// <summary>
        /// Every Web API action a reader without See PII can call, and how it stands against the floor. Adding such an
        /// action without classifying it fails <see cref="EveryActionAReaderWithoutSeePiiCanCall_IsClassifiedForThePrivacyFloor"/>.
        /// </summary>
        private static readonly Dictionary<string, FloorDecision> Registry = new Dictionary<string, FloorDecision>(StringComparer.Ordinal)
        {
            ["ActivityAnalysisAPIController.Availability"] = NoGroupedFigures(
                "Whether the weekly profiling tables are installed, the weeks they cover and the metrics compiled."),
            ["ActivityAnalysisAPIController.Report"] = Floored(
                    "Companies and departments of fewer than 5 people are folded into one unnamed row, the smallest named groups "
                    + "joining it when the fold is itself 1-4 people; when 1-4 people match, every figure but the counts is "
                    + "suppressed; no range bounds, each being one person's total. A metric's sum with 1-4 active people behind it - "
                    + "in a department, a week or the total - is null, with the next smallest department or week when a total "
                    + "less the rest would give it back.")
                .By(typeof(ActivityAnalysisEvaluation), nameof(ActivityAnalysisEvaluation.BuildReport))
                .ProvenBy(
                    Test<ActivityAnalysisApiTests>(nameof(ActivityAnalysisApiTests.AReaderWithoutSeePii_GetsSmallGroupsFolded_AndAHandfulOfPeopleSuppressed)),
                    Test<ActivityAnalysisReadModelTests>(nameof(ActivityAnalysisReadModelTests.ReaderWithoutSeePii_NeverGetsAFoldedRowOfAHandfulOfPeople_TheSmallestNamedGroupsJoinIt)),
                    Test<ActivityAnalysisReadModelTests>(nameof(ActivityAnalysisReadModelTests.ReaderWithoutSeePii_IsNotGivenADepartmentsSum_WhenFewerThanFiveOfItsPeopleAreBehindIt)),
                    Test<ActivityAnalysisReadModelTests>(nameof(ActivityAnalysisReadModelTests.ReaderWithoutSeePii_IsNotGivenATotal_WhenFewerThanFivePeopleAreBehindIt_AndNobodyIsATrueZero)),
                    Test<ActivityAnalysisReadModelTests>(nameof(ActivityAnalysisReadModelTests.ReaderWithoutSeePii_IsNotGivenAWeeksSum_WhenFewerThanFivePeopleAreBehindIt)))
                .Refusing("userFilter, licences, ranges",
                    Test<ActivityAnalysisApiTests>(nameof(ActivityAnalysisApiTests.ThePeopleFilter_NeedsSeePii)),
                    Test<ActivityAnalysisApiTests>(nameof(ActivityAnalysisApiTests.LicenceAndActivityFilters_NeedSeePii))),

            ["ActivityAnalysisAPIController.Export"] = Floored(
                    "Exports the same floored aggregate report as the screen, with no named-person rows, licence populations or range maxima; "
                    + "a suppressed report has only its scope and counts, never activity figures, and a sum withheld on the "
                    + "screen says so in its cell.")
                .By(typeof(ActivityAnalysisEvaluation), nameof(ActivityAnalysisEvaluation.BuildReport))
                .By(typeof(ActivityAnalysisWorkbook), nameof(ActivityAnalysisWorkbook.Build))
                .ProvenBy(
                    Test<ActivityAnalysisApiTests>(nameof(ActivityAnalysisApiTests.Export_WithoutSeePii_FoldsGroupsAndSuppressesSmallPopulations)),
                    Test<ActivityAnalysisApiTests>(nameof(ActivityAnalysisApiTests.Export_WithoutSeePii_SaysWhichSumsAreWithheld_InTheReadersLanguage)))
                .Refusing("userFilter, licences, ranges",
                    Test<ActivityAnalysisApiTests>(nameof(ActivityAnalysisApiTests.Export_RefusesEveryNarrowingWithoutSeePii))),

            ["AgentCostsAPIController.Availability"] = NoGroupedFigures(
                "Whether the agent-cost imports are switched on, when they last ran, their last errors and which dimensions hold data."),
            ["AgentCostsAPIController.Summary"] = Floored(
                    "Billed and non-billed credits, counts and the busiest slice's people add up only the slices the floor shows "
                    + "(CopilotStudioLedgerFloor): those Microsoft reports 5 or more people on, and those with no count - billing per "
                    + "agent with no person in it, like Azure costs - unless their calendar month has a slice of 1-4 people, so that "
                    + "the month's tenant total less the figures shown cannot give that slice back. A withheld slice is in no figure, "
                    + "so no total less another gives one back. Narrowing (agentId, environmentId, harness, feature, search) to "
                    + "slices that are all withheld gets every figure withheld (null, withheld: true), never 0.")
                .By(typeof(AgentCostsAPIController), nameof(AgentCostsAPIController.ForReader))
                .By(typeof(Common.Entities.AgentCosts.SqlAgentCostReportStore), nameof(Common.Entities.AgentCosts.SqlAgentCostReportStore.Floored))
                .ProvenBy(
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithoutSeePii_IsGivenOnlySlicesOfFiveOrMorePeople_WithSmallAgentsAndEnvironmentsCombinedIntoOneRowWithoutFigures)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithoutSeePii_NarrowingOrSearchingToAGroupOfFewerThanFivePeople_GetsItsFiguresWithheld_NeverZero)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.ForAReaderWithoutSeePii_NoTotalLessTheFiguresShown_GivesBackAWithheldSlice)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithSeePii_IsGivenEverySlice_AsBefore)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.ALineWithNoPeopleCount_IsShownToAReaderWithoutSeePii_LikeAzureCosts_InAMonthWithNoLineOfFewerThanFivePeople)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.InAMonthWithALineOfFewerThanFivePeople_ItsLinesWithNoPeopleCountAreWithheldToo_SoTheMonthsTotalCannotGiveItBack)))
                .WithAcceptedResidual(Accepted + "the capacity tiles are the tenant's month-to-date consumed credits, so they less the "
                    + "figures shown give the month's withheld slices together with any consumption Microsoft attributes to nobody. "
                    + "A month with a slice of 1-4 people withholds every slice without a count with it; in a month whose other "
                    + "slices all have 5 or more people it is still one to four people's credits. Only imports before "
                    + "Microsoft's usage reports wrote a people count."),
            ["AgentCostsAPIController.Trend"] = Floored(
                    "Daily credits from the slices the floor shows only (as the summary); a day whose slices are all withheld is left "
                    + "out, never drawn as 0, and narrowing is floored as the summary is.")
                .By(typeof(AgentCostsAPIController), nameof(AgentCostsAPIController.ForReader))
                .By(typeof(Common.Entities.AgentCosts.SqlAgentCostReportStore), nameof(Common.Entities.AgentCosts.SqlAgentCostReportStore.Floored))
                .ProvenBy(
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithoutSeePii_IsGivenOnlySlicesOfFiveOrMorePeople_WithSmallAgentsAndEnvironmentsCombinedIntoOneRowWithoutFigures)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithoutSeePii_NarrowingOrSearchingToAGroupOfFewerThanFivePeople_GetsItsFiguresWithheld_NeverZero)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.ForAReaderWithoutSeePii_NoTotalLessTheFiguresShown_GivesBackAWithheldSlice)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithSeePii_IsGivenEverySlice_AsBefore)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.ALineWithNoPeopleCount_IsShownToAReaderWithoutSeePii_LikeAzureCosts_InAMonthWithNoLineOfFewerThanFivePeople)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.InAMonthWithALineOfFewerThanFivePeople_ItsLinesWithNoPeopleCountAreWithheldToo_SoTheMonthsTotalCannotGiveItBack))),
            ["AgentCostsAPIController.Breakdown"] = Floored(
                    "Rows per agent, environment, harness or feature from the slices the floor shows only (as the summary); the "
                    + "groups with no such slice - an agent only one to four people used before the usage reports - are one last row "
                    + "with their number and no key, name or figures, and are in no other figure.")
                .By(typeof(AgentCostsAPIController), nameof(AgentCostsAPIController.ForReader))
                .By(typeof(Common.Entities.AgentCosts.SqlAgentCostReportStore), nameof(Common.Entities.AgentCosts.SqlAgentCostReportStore.Floored))
                .ProvenBy(
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithoutSeePii_IsGivenOnlySlicesOfFiveOrMorePeople_WithSmallAgentsAndEnvironmentsCombinedIntoOneRowWithoutFigures)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithoutSeePii_NarrowingOrSearchingToAGroupOfFewerThanFivePeople_GetsItsFiguresWithheld_NeverZero)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.ForAReaderWithoutSeePii_NoTotalLessTheFiguresShown_GivesBackAWithheldSlice)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithSeePii_IsGivenEverySlice_AsBefore)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.ALineWithNoPeopleCount_IsShownToAReaderWithoutSeePii_LikeAzureCosts_InAMonthWithNoLineOfFewerThanFivePeople)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.InAMonthWithALineOfFewerThanFivePeople_ItsLinesWithNoPeopleCountAreWithheldToo_SoTheMonthsTotalCannotGiveItBack))),
            ["AgentCostsAPIController.Detail"] = Floored(
                    "Only the billed slices the floor shows (as the summary) are listed, counted and exported (the page's CSV is "
                    + "built from these rows); smallSlicesWithheld says others were left out, never how many.")
                .By(typeof(AgentCostsAPIController), nameof(AgentCostsAPIController.ForReader))
                .By(typeof(Common.Entities.AgentCosts.SqlAgentCostReportStore), nameof(Common.Entities.AgentCosts.SqlAgentCostReportStore.Floored))
                .ProvenBy(
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithoutSeePii_IsGivenOnlySlicesOfFiveOrMorePeople_WithSmallAgentsAndEnvironmentsCombinedIntoOneRowWithoutFigures)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithoutSeePii_NarrowingOrSearchingToAGroupOfFewerThanFivePeople_GetsItsFiguresWithheld_NeverZero)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.ForAReaderWithoutSeePii_NoTotalLessTheFiguresShown_GivesBackAWithheldSlice)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.AReaderWithSeePii_IsGivenEverySlice_AsBefore)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.ALineWithNoPeopleCount_IsShownToAReaderWithoutSeePii_LikeAzureCosts_InAMonthWithNoLineOfFewerThanFivePeople)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.InAMonthWithALineOfFewerThanFivePeople_ItsLinesWithNoPeopleCountAreWithheldToo_SoTheMonthsTotalCannotGiveItBack))),
            ["AgentCostsAPIController.Azure"] = NoGroupedFigures(
                "Azure Cost Management spend by meter, service, category, resource, resource group, subscription or tag: "
                + "resource-scoped billing with no user identity on any row."),
            ["AgentCostsAPIController.Filters"] = NoGroupedFigures(
                "The agents, environments, harnesses and features that occur in the window, for the pickers: names, no figures. "
                + "Without See PII, only values with a slice the floor shows, so no agent only one to four people used is offered."),

            ["AgentProfileAPIController.Summary"] = Floored(
                    "One agent's counted turns, people, active dates, daily trend and departments, never naming a person. When 1-4 "
                    + "people used the agent in the period every figure is withheld (null, withheld: true), never 0. Otherwise a date "
                    + "of 1-4 people is withheld, and with it the shown date of fewest people of at least five in its own Monday-based "
                    + "week, then in the period unless a withheld date already has five or more, because one person can be behind "
                    + "several dates (SmallPopulations.WithholdOverlappingComplement). The weekly agent report "
                    + "(ReportsAPIController.CopilotAgents) gives this reader each week's turns of an agent five or more people used, "
                    + "counted as here on the same UTC dates, so a week with a small date withheld always has a date of five or "
                    + "more people withheld too, or every date of that week with anyone behind it, and the weekly report less the "
                    + "dates shown never isolates a small date (final critique round 1, C1); a week of only small dates is then that "
                    + "report's own figure, unless that report withholds it too, so every date of that week in the period is listed withheld, used "
                    + "or not, and the first or last active date is null unless its day is shown, so neither the trend nor those dates "
                    + "say which of the week's dates the figure was made on (final critique round 2, C1; "
                    + "AgentProfileFloor.WithSmallWeeksWithheldWhole). The period's active days and turns stay (final critique round 2, C1), so where they leave no "
                    + "choice they still say which dates had turns: a seven-day period with seven active days had turns on every "
                    + "date, and with seven turns, one on each; that aggregate is kept on purpose (hardening critique round 5, #2). "
                    + "A department of 1-4 people is left out with the smallest "
                    + "department still listed, as is the "
                    + "smallest when the list goes on past its top rows "
                    + "(WebActivitySmallGroups.WithoutSmallRows), so the period's people less the rows shown never give back a small one. "
                    + "Turns no person was found for count as at least one person (AgentProfileFloor.PeopleBehind): an agent or a "
                    + "date whose only turns are such turns is withheld, never shown as nobody's, and while the period has any, the "
                    + "smallest department listed is left out too, a rule kept from when departments carried turns for this reader. "
                    + "People per date are shown only with See PII: alongside the period's people they would give the number of "
                    + "people absent on a date (critique round 3, #1), so a date shown keeps its turns and its people are null. "
                    + "Turns per department are shown only with See PII too: turns add up over dates and departments alike, so a "
                    + "department's turns less those of a date only its people used the agent on could be one person's turns on a "
                    + "withheld date (final critique round 0, F1), so a department listed keeps its people and its turns are null.")
                .By(typeof(AgentProfileFloor), nameof(AgentProfileFloor.WithoutSmallGroups))
                .ProvenBy(
                    Test<AgentProfileTests>(nameof(AgentProfileTests.AReaderWithoutSeePii_GetsEveryFigureWithheld_WhenOneToFourPeopleUsedTheAgent_NeverZero)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.ADateOfOneToFourPeople_IsWithheldWithTheSmallestDateOfFiveOrMore_AndStaysInTheTrend)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.ADateOfOneToFourPeople_IsWithheldWithADateOfFiveOrMoreOfItsOwnWeek_SoTheWeeklyAgentReportLessTheDatesShownNeverGivesItBack)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.InEveryWeek_TheDatesWithheldIncludeADateOfFiveOrMore_OrEveryDateOfThatWeek_AndThePeriodsGuaranteeStillHolds)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.AWeekWhoseDatesAreAllOfOneToFourPeople_IsListedWholeAndWithheld_SoTheTrendNeverSaysWhichDayTheWeeklyAgentReportsFigureCameFrom)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.DatesOfOnlyFewPeople_AreAllWithheld_ButNotTheirTotal_WhenTheTotalIsOfFiveOrMore)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.ADateShown_KeepsItsTurnsButNeverItsPeople_SoThePeriodsPeopleLessADatesNeverGiveThoseAbsentThatDate)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.ADateShownToAReaderWithoutSeePii_GoesOnTheWireWithItsTurns_AndNullPeople_InJson)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.ADepartmentOfOneToFourPeople_IsLeftOut_WithTheSmallestDepartmentListed)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.ADepartmentListThatGoesOnPastTheTop_LeavesOutItsSmallestListedDepartmentToo)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.ADepartmentListed_KeepsItsPeopleButNeverItsTurns_SoADepartmentLessADateNeverGivesBackAWithheldDatesTurns)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.ADateWhoseTurnsNoPersonWasFoundFor_IsWithheld_WithTheSmallestDateOfFiveOrMore_NeverShownAsNobodysTurns)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.AnAgentWhoseOnlyTurnsNoPersonWasFoundFor_IsWithheld_NotShownAsUsedByNobody)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.TurnsNoPersonWasFoundFor_OnADateOfFiveOrMorePeople_AreShownInThatDatesTurns)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.WithTurnsNoPersonWasFoundFor_TheSmallestDepartmentListedIsStillLeftOut_AndNoDepartmentCarriesTurns)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.TheTurnsNoPersonWasFoundFor_AreOnNoCopyForAReader_AndNeverOnTheWire_InJsonOrXml)),
                    Test<AgentProfileSqlIntegrationTests>(nameof(AgentProfileSqlIntegrationTests.TheSummaryAction_HoldsAReaderWithoutSeePiiToTheFloor_WithoutEditingTheBuildAReaderWithSeePiiIsGiven)))
                .Refusing("from, to",
                    Test<AgentProfileSqlIntegrationTests>(nameof(AgentProfileSqlIntegrationTests.ExplicitDates_NeedSeePii_ForTheSummary_ButNotForTheCosts)))
                .WithAcceptedResidual(OverlappingPeriods)
                .WithAcceptedResidual(Accepted + "the floor holds every shown figure, and every difference between shown figures "
                    + "in one response, to five or more attributed people, but not inference from per-person lower bounds. Every "
                    + "person makes at least one turn, so the period's turns less its people are at least the turns no person was "
                    + "found for, and exactly those turns when everyone else made one turn each. The review's example, the turns of "
                    + "a department of five left out because such turns exist, needs department turns, which a reader without See "
                    + "PII is no longer given (final critique round 0, F1). Complement suppression "
                    + "(WebActivitySmallGroups.WithoutSmallRows) allows the same reasoning wherever a row carries people and turns (#955)."),
            ["AgentProfileAPIController.Costs"] = Floored(
                    "The agent's billed Copilot Studio credits, in total, by date and by environment, add up only the ledger lines "
                    + "carrying its key (equal under the database's collation and of equal length; never by name) that the floor shows (CopilotStudioLedgerFloor, as on the Agent costs page). Lines that "
                    + "matched but are all withheld give withheld: true and no figure, never 0, and someLinesWithheld says others were "
                    + "left out, never how many. A line is shown or withheld by its calendar month, never by the period asked for, so "
                    + "two periods differ only by lines shown. Billing names no person, and no figure divides a cost between people.")
                .By(typeof(AgentProfileFloor), nameof(AgentProfileFloor.Credits))
                .By(typeof(Common.Entities.AgentCosts.CopilotStudioLedgerFloor), nameof(Common.Entities.AgentCosts.CopilotStudioLedgerFloor.LinesCte))
                .ProvenBy(
                    Test<AgentProfileTests>(nameof(AgentProfileTests.BilledCredits_AddUpOnlyTheLinesTheLedgerFloorShows_AndSaySomeWereLeftOut)),
                    Test<AgentProfileTests>(nameof(AgentProfileTests.BilledCredits_AreWithheld_NeverZero_WhenTheFloorShowsNoneOfTheAgentsLines)),
                    Test<AgentProfileSqlIntegrationTests>(nameof(AgentProfileSqlIntegrationTests.TheCosts_AreTheLedgerLinesCarryingExactlyTheKey_HeldToTheLedgerFloor_AndNeverPerPerson)))
                .WithAcceptedResidual(Accepted + "a ledger line with no people count is billing per agent and is shown to every "
                    + "reader, as on the Agent costs page. So an agent whose usage the summary withholds, because one to four people "
                    + "used it, can still show what Microsoft billed for it in a month with no line of 1-4 people (#944)."),

            ["CallRecordWebhookController.Post"] = NoGroupedFigures(
                "Microsoft Graph's call-record change notifications: echoes the validation token or accepts a notification."),

            ["ConversationContentAPIController.Status"] = NoGroupedFigures(
                    "Whether conversation content is kept and since when, and how far it covers a period. Without the "
                    + "Conversation content role, only that the caller is not entitled: no dates, no counts.")
                .ProvenBy(Test<ConversationContentApiTests>(nameof(ConversationContentApiTests.Status_WithoutTheRole_SaysOnlyThatTheCallerIsNotEntitled))),
            ["ConversationContentAPIController.Read"] = NoGroupedFigures(
                    "The text of Copilot conversations for the Conversation content role, every page audited. No figures; without "
                    + "See PII people are labelled pseudonymously, never named.")
                .ProvenBy(Test<ConversationContentApiTests>(nameof(ConversationContentApiTests.Read_WithoutSeePii_LabelsPeoplePseudonymously_AndNeverNamesThem)))
                .Refusing("userPrincipalName",
                    Test<ConversationContentApiTests>(nameof(ConversationContentApiTests.Read_ChoosingAPerson_NeedsSeePii))),
            ["ConversationContentAPIController.ListThreads"] = NoGroupedFigures(
                    "Copilot conversations as threads, with their opening lines and search matches, for the Conversation content "
                    + "role, every page audited. Message counts are per conversation, never grouped; without See PII people are "
                    + "labelled pseudonymously, never named.")
                .ProvenBy(Test<ConversationContentApiTests>(nameof(ConversationContentApiTests.ListThreads_WithoutSeePii_LabelsPeoplePseudonymously_AndNeverNamesThem)))
                .Refusing("userPrincipalName",
                    Test<ConversationContentApiTests>(nameof(ConversationContentApiTests.ListThreads_ChoosingAPerson_NeedsSeePii))),
            ["ConversationContentAPIController.ReadThread"] = NoGroupedFigures(
                    "The messages of one Copilot conversation for the Conversation content role, every page audited. No figures; "
                    + "without See PII its person is labelled pseudonymously, never named.")
                .ProvenBy(Test<ConversationContentApiTests>(nameof(ConversationContentApiTests.ReadThread_WithoutSeePii_LabelsThePersonPseudonymously_AndNeverNamesThem))),

            ["CopilotAdoptionAPIController.Availability"] = NoGroupedFigures(
                "Which of the imports the tool needs are switched on, and what is missing."),
            ["CopilotAdoptionAPIController.Summary"] = Floored(
                    "Every breakdown leaves out groups of fewer than MinSeatsPerSegment (5) people, for every reader; a reader "
                    + "without See PII gets a copy without the manager roll-up or the heaviest agent users, and without the idle "
                    + "count of a Copilot seat 1-4 people hold or of the smallest seat that, with the reclaimable total, would give "
                    + "it back. In the copy, the department, country and accountability breakdowns, the side-by-side table's "
                    + "unlicensed side and agent figures, and the agent builders (each count of 1-4 withheld first) leave out "
                    + "their smallest listed group from every view whenever they leave a group out; each population on an "
                    + "email-domain row - seat holders, unlicensed Chat users, licence candidates - is floored on its own; and "
                    + "rows published beside a total (the domains' columns, the departments' candidate counts in the league "
                    + "table and chart, the departments' manager figures) are withheld, smallest first, until the total less "
                    + "the rows shown can no longer give back 1-4 people. Cowork audit and readiness figures, including "
                    + "tiers, department subgroups and legacy activity-volume estimates, are withheld together when a "
                    + "cohort or complement would be smaller than five. The meeting comparison also protects both cohort "
                    + "sizes and their assessed-seat complement, plus the contributing and complementary people for each metric. "
                    + "Usage concentration and modelled seat-holder time saved withhold the entire breakdown when any band "
                    + "is small. The time-saved estimate itself is withheld when one to four seat holders are modelled, and a kind "
                    + "of action one to four people did is in none of its counts and hours. A population that is itself one to four "
                    + "people leaves only its head count: the active seat holders, those the audit log saw, the unlicensed users, "
                    + "the people behind a licence estimate (or behind one less the one inside it), the agent users of the estate or "
                    + "of a growth window, and a week of a trend, with the period's smallest other week when its interactions "
                    + "would otherwise be the total less the weeks shown. An agent one to four people used keeps its name, origin "
                    + "and verdict and no figure or date, and so does the smallest agent still shown. A department's agent figures "
                    + "need five agent users as well as five active people, and the tenant's count of departments with an agent "
                    + "user counts only departments whose own answer is shown. An average over the seats of a department, country, "
                    + "accountability group or email domain - its score, its interactions per licence, its Cowork fluency, its point "
                    + "on the intensity and Cowork charts - needs five active people behind it however many seats the group has, and "
                    + "the next smallest group's goes with it while everybody's less the groups shown would be that few people's. "
                    + "Habit and recommended actions follow the active population. Cowork coordination load needs five contributors. "
                    + "The agent inventory never gives dates or days since use and protects a capped tail as a withheld agent. "
                    + "The leadership comparison needs five active people in the group and outside it. Seat and active counts stay.")
                .By(typeof(CopilotAdoptionService), nameof(CopilotAdoptionService.FinaliseSummary))
                .By(typeof(CopilotAdoptionSummary), nameof(CopilotAdoptionSummary.WithoutIndividualData))
                .By(typeof(CopilotMeetingWorkload), nameof(CopilotMeetingWorkload.WithoutSmallGroups))
                .By(typeof(LicenceTypeClassification), nameof(LicenceTypeClassification.WithoutSmallSeatIdleCounts))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdSmallestListedGroups))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdCoworkOpportunity))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.EmailDomainsWithoutSmallPopulations))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.CandidateCountsWithoutComplements))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.ManagerDepartmentsWithoutComplements))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdSmallPopulations))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdAgentsOfFewPeople))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdFewContributors))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdAveragesOfFewActivePeople))
                .ProvenBy(
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionMeetingWorkload_UsesSeePiiOnACopyOfTheCachedSummary)),
                    Test<CopilotAdoptionCoworkTests>(nameof(CopilotAdoptionCoworkTests.NewAdoption_WithoutSeePii_WithholdsSmallCohortsAndComplements_OnACopy)),
                    Test<CopilotAdoptionCoworkTests>(nameof(CopilotAdoptionCoworkTests.CoworkAuditFigures_WithholdSmallCohortsAndComplementsTogether)),
                    Test<CopilotAdoptionCoworkTests>(nameof(CopilotAdoptionCoworkTests.CoworkReadiness_WithholdsDepartmentSubgroupsEvenWhenEveryTenantTierIsSafe)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionSummary_WithoutSeePii_WithholdsSmallCoworkFigures_OnTheEndpointAndKeepsThemForSeePii)),
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.DepartmentBreakdowns_LeaveOutDepartmentsWithFewerPeopleThanTheMinimum)),
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.AccountabilityRollup_SuppressesSmallLeaderGroupsLikeSegments)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionSummary_WithoutSeePii_LosesTheManagerRollup_AndTheCachedAnalysisKeepsIt)),
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.SeatIdleCounts_OfACopilotSeatHeldByOneToFourPeople_AreWithheldWithoutSeePii_AndShownWithIt)),
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.SeatIdleWithholding_WithholdsTheSmallestSeatThatWouldGiveASmallOneBack_AndNothingWhenNoSeatIsSmall)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionSeatIdle_OfACopilotSeatHeldByOneToFourPeople_IsWithheldWithoutSeePii_OnEveryEndpoint)),
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.DepartmentBreakdowns_WithoutSeePii_LeaveOutTheSmallestListedDepartmentFromEveryView_WhenTheyLeaveOneOut)),
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.CountryAndOfficeBreakdowns_WithoutSeePii_LeaveOutTheirSmallestListedGroup_WhenTheyLeaveOneOut)),
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.UnlicensedSide_WithoutSeePii_LeavesOutTheSmallestListedDepartment_InTheTableAndTheUseByDepartmentChart)),
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.Breakdowns_WithoutSeePii_NeverLetATotalLessTheGroupsShownIsolateASmallGroup_AndEveryViewAgrees)),
                    Test<CopilotAdoptionAgentBreadthReachTests>(nameof(CopilotAdoptionAgentBreadthReachTests.Builders_WithoutSeePii_AreWithheldForOneToFour_AndForTheSmallestShown_WhenTheTenantsWouldGiveOneBack)),
                    Test<CopilotAdoptionAgentBreadthReachTests>(nameof(CopilotAdoptionAgentBreadthReachTests.AgentFigures_WithoutSeePii_TheTenantsActiveUsersLessTheDepartmentsShown_NeverGiveBackAWithheldOne)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionDepartmentsLeftOut_AreComplementedWithoutSeePii_OnTheSummaryAndTheWorkbook_AndUnchangedWithIt)),
                    Test<CopilotAdoptionEmailDomainTests>(nameof(CopilotAdoptionEmailDomainTests.WithoutSeePii_ADomainOf20SeatHoldersAnd3ChatUsers_WithholdsTheChatCount_AndKeepsTheSeatHolders)),
                    Test<CopilotAdoptionEmailDomainTests>(nameof(CopilotAdoptionEmailDomainTests.WithoutSeePii_NoDomainTotalLessTheRowsShown_GivesBackAFewPeople_AndTheCachedRowsAreNeverEdited)),
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.DepartmentCandidateCounts_WithoutSeePii_NeverLetTheTotalLessTheCountsShownGiveBackAWithheldDepartment)),
                    Test<CopilotAdoptionManagerModellingTests>(nameof(CopilotAdoptionManagerModellingTests.WithoutSeePii_TheWholePopulationLessTheDepartmentsShown_NeverGivesBackAWithheldDepartment_AndWithSeePiiNothingChanges)),
                    Test<CopilotAdoptionManagerModellingTests>(nameof(CopilotAdoptionManagerModellingTests.WithoutSeePii_TheManagerOfADepartmentTooSmallToList_IsNotGivenBackByTheWholeLessTheDepartmentsShown)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionRowsBesideTotals_AreFlooredWithoutSeePii_OnTheSummaryAndTheWorkbook_AndUnchangedWithIt)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionConcentration_WithholdsAllBandsTogether_OnTheSummaryAndWorkbook)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionSeatTime_ProtectsSmallModelledCohorts_OnSummaryAndWorkbook)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.WhatOneToFourPeopleDid_ChangesNothingAReaderWithoutSeePiiIsGiven)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.LicensedActivity_NeedsFiveActivePeople_AndTheLicencePositionStays)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.UnlicensedUse_NeedsFivePeople_ForAnythingButTheirNumber)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.AWeekOfOneToFourPeople_IsWithheld_AndTheSmallestWeekOfThePeriodGoesWithItsInteractions)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.ALicenceEstimate_NeedsFivePeople_AndFiveMoreOrFewerThanTheOneInsideIt)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.TheLeadershipComparison_IsWithheld_WhenOneToFourLicensedPeopleWereActive)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.TheLeadershipComparison_NeedsFiveActivePeople_InTheGroupAndOutsideIt)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.AGroupsAverages_NeedFiveActivePeople_AndTheNextSmallestGoesWithThem)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.WhatAGroupsFewActivePeopleDid_IsInNoRowAReaderWithoutSeePiiIsGiven)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.AFigure_IsWithheldForThePeopleBehindIt_NotForTheDepartment)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.ATenantsFewActivePeople_LeaveNoCoworkFluency)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.AnAgent_NeedsFiveUsers_AndTheSmallestShownGoesWithOneThatHasFewer)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.AnAgentFewPeopleUsedInThePeriod_LosesThePeriodsFigures_AndKeepsTheRest)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.CappedInventory_ProtectsTheUnseenTail_AndDatesAreNeverRecoveredFromTheInventory)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.HabitAndActions_FollowActivePeopleAcrossGroups)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.CoordinationLoad_NeedsFiveContributors_NotFiveSeats)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.AWindowOfAgentGrowth_NeedsFiveAgentUsers)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.ADepartmentsAgentFigures_NeedFiveAgentUsers_HoweverManyWereActive)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.AKindOfActionOneToFourPeopleDid_IsInNoCountAndNoHours)))
                .Refusing("emailDomain, userFilter, seatLicenceTypeIds",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoption_NarrowedAggregates_RequireSeePii)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoption_SeatLicenceOverride_NarrowsThePopulation_SoNeedsSeePii)))
                .WithAcceptedResidual(PeopleWithoutActivity)
                .WithAcceptedResidual(MicrosoftAppBreakdowns)
                .WithAcceptedResidual(OverlappingPeriods),
            ["CopilotAdoptionAPIController.Rebuild"] = NoGroupedFigures(
                    "Starts or joins a rebuild of the analysis, and answers with its generation id and progress only.")
                .ProvenBy(Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionRebuild_RejectsInvalidTokens_AndStaleTokensReturnOnlyGenerationMetadata)))
                .Refusing("emailDomain, userFilter, seatLicenceTypeIds",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionRebuild_NarrowedRequestsRequireSeePiiBeforeStartingWork))),
            ["CopilotAdoptionAPIController.LicenceTypes"] = Floored(
                    "Every licence type with its assigned count, inventory that Licence activity keeps too. A reader without See "
                    + "PII is given the summary's list: without the idle count of a Copilot seat 1-4 people hold, or of the "
                    + "smallest seat that, with the reclaimable total, would give it back.")
                .By(typeof(CopilotAdoptionSummary), nameof(CopilotAdoptionSummary.WithoutIndividualData))
                .By(typeof(LicenceTypeClassification), nameof(LicenceTypeClassification.WithoutSmallSeatIdleCounts))
                .ProvenBy(
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.SeatIdleCounts_OfACopilotSeatHeldByOneToFourPeople_AreWithheldWithoutSeePii_AndShownWithIt)),
                    Test<CopilotAdoptionTests>(nameof(CopilotAdoptionTests.SeatIdleWithholding_WithholdsTheSmallestSeatThatWouldGiveASmallOneBack_AndNothingWhenNoSeatIsSmall)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionSeatIdle_OfACopilotSeatHeldByOneToFourPeople_IsWithheldWithoutSeePii_OnEveryEndpoint)))
                .Refusing("seatLicenceTypeIds",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoption_SeatLicenceOverride_NarrowsThePopulation_SoNeedsSeePii))),
            ["CopilotAdoptionAPIController.Sql"] = NoGroupedFigures(
                    "The SQL text behind the figures, for the query popover.")
                .Refusing("seatLicenceTypeIds",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoption_SeatLicenceOverride_NarrowsThePopulation_SoNeedsSeePii))),
            ["CopilotAdoptionAPIController.Filters"] = NoGroupedFigures(
                    "Only the fixed band and Cowork tier choices. Email domains, departments and countries are not published "
                    + "to readers who cannot use population-narrowing filters.")
                .ProvenBy(Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionFilters_ExposeDirectoryOptionsOnlyWithSeePii)))
                .Refusing("seatLicenceTypeIds",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoption_SeatLicenceOverride_NarrowsThePopulation_SoNeedsSeePii))),
            ["CopilotAdoptionAPIController.ExportWorkbook"] = Floored(
                    "The summary's figures, floored as on screen, without the per-person sheets or named lists; under the "
                    + "administrator's filter the tenant sections it withholds are written blank, never 0. The licence "
                    + "classification says why a withheld idle count is not shown, never 0. Every sheet's figures, the Cowork "
                    + "sheet's tiers, rollout order and quadrant included, are the summary's copy for this reader - the "
                    + "department, country and accountability tables, the side-by-side table, the email domains, the habit "
                    + "table's candidate counts, the candidate chart and the department manager table among them: a withheld "
                    + "group is left out of every sheet the screen leaves it out of, a withheld cell is blank, never 0, and each "
                    + "sheet says why. The meeting workflow uses the same cohort, observation and metric floors as the summary. "
                    + "When usage concentration is withheld, there is no ranked table or chart. A withheld seat-holder time "
                    + "estimate or engagement-band breakdown is replaced with a privacy note, not zeroes. So is each section about a "
                    + "population of one to four people, and an agent that few people used has blank figures and dates.")
                .By(typeof(CopilotAdoptionService), nameof(CopilotAdoptionService.FinaliseSummary))
                .By(typeof(CopilotAdoptionWorkbook), nameof(CopilotAdoptionWorkbook.Build))
                .By(typeof(CopilotMeetingWorkload), nameof(CopilotMeetingWorkload.WithoutSmallGroups))
                .By(typeof(LicenceTypeClassification), nameof(LicenceTypeClassification.WithoutSmallSeatIdleCounts))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdSmallestListedGroups))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdCoworkOpportunity))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.EmailDomainsWithoutSmallPopulations))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.CandidateCountsWithoutComplements))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.ManagerDepartmentsWithoutComplements))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdSmallPopulations))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdAgentsOfFewPeople))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdFewContributors))
                .By(typeof(CopilotAdoptionSmallGroups), nameof(CopilotAdoptionSmallGroups.WithholdAveragesOfFewActivePeople))
                .ProvenBy(
                    Test<CopilotAdoptionWorkbookTests>(nameof(CopilotAdoptionWorkbookTests.MeetingWorkflowSheet_UsesTheSameRedactionAsTheSummary)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionWorkbook_WithoutSeePii_NamesNobody_AndWithItStillDoes)),
                    Test<CopilotAdoptionWorkbookTests>(nameof(CopilotAdoptionWorkbookTests.SnapshotFacts_WriteTheSectionsTheGlobalFilterWithholdsBlank_NeverZero)),
                    Test<CopilotAdoptionWorkbookTests>(nameof(CopilotAdoptionWorkbookTests.LicenceClassification_WithoutSeePii_SaysWhyASmallSeatsIdleCountIsNotShown_NeverZero)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionSeatIdle_OfACopilotSeatHeldByOneToFourPeople_IsWithheldWithoutSeePii_OnEveryEndpoint)),
                    Test<CopilotAdoptionWorkbookTests>(nameof(CopilotAdoptionWorkbookTests.EmailDomainSheet_WithoutSeePii_LeavesAFewPeoplesFiguresBlank_AsTheScreenDoes_AndWithItWritesThem)),
                    Test<CopilotAdoptionWorkbookTests>(nameof(CopilotAdoptionWorkbookTests.DepartmentSheet_WithoutSeePii_LeavesOutTheDepartmentTheScreenDoes_AndSaysWhy_AndWithItWritesEveryOne)),
                    Test<CopilotAdoptionWorkbookTests>(nameof(CopilotAdoptionWorkbookTests.CoworkSheet_WithoutSeePii_ListsOnlyTheDepartmentsTheScreenDoes_AndSaysWhy_AndWithItListsEveryOne)),
                    Test<CopilotAdoptionWorkbookTests>(nameof(CopilotAdoptionWorkbookTests.Workbook_NewAdoptionPrivacyFloor_LeavesWithheldHoursBlank_NotZero)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionRowsBesideTotals_AreFlooredWithoutSeePii_OnTheSummaryAndTheWorkbook_AndUnchangedWithIt)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionDepartmentsLeftOut_AreComplementedWithoutSeePii_OnTheSummaryAndTheWorkbook_AndUnchangedWithIt)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionConcentration_WithholdsAllBandsTogether_OnTheSummaryAndWorkbook)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoptionSeatTime_ProtectsSmallModelledCohorts_OnSummaryAndWorkbook)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.AGroupsAverages_NeedFiveActivePeople_AndTheNextSmallestGoesWithThem)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.WhatOneToFourPeopleDid_ChangesNothingAReaderWithoutSeePiiIsGiven)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.HabitAndActions_FollowActivePeopleAcrossGroups)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.CoordinationLoad_NeedsFiveContributors_NotFiveSeats)),
                    Test<CopilotAdoptionSmallPopulationTests>(nameof(CopilotAdoptionSmallPopulationTests.AnAgent_NeedsFiveUsers_AndTheSmallestShownGoesWithOneThatHasFewer)))
                .Refusing("emailDomain, userFilter, seatLicenceTypeIds",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoption_NarrowedAggregates_RequireSeePii)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.CopilotAdoption_SeatLicenceOverride_NarrowsThePopulation_SoNeedsSeePii)))
                .WithAcceptedResidual(PeopleWithoutActivity)
                .WithAcceptedResidual(MicrosoftAppBreakdowns)
                .WithAcceptedResidual(OverlappingPeriods),

            ["CopilotCostHealthAPIController.Get"] = NoGroupedFigures(
                "Connection outcomes and timestamps of the two Copilot cost sources; no account or tenant identifiers."),

            ["CopilotInvestmentAPIController.Availability"] = NoGroupedFigures(
                "Whether the adoption evidence, the Copilot Studio import and the credit collection are available."),
            ["CopilotInvestmentAPIController.Summary"] = Floored(
                    "A view with fewer than five people in a nonempty scoped, analysed, active or idle seat population shows the scoped seat count alone. "
                    + "Otherwise a copy without the people, "
                    + "with groups, contributor populations, quadrants, concentration curves, balances "
                    + "and Studio charge of fewer than 5 people withheld, together with enough others that a total less the parts "
                    + "shown cannot give one back. The tenant's Copilot Studio totals, of the window and of the period before it, "
                    + "keep only the ledger lines the Agent costs floor shows. The pools' consumption is withheld when 1-4 accounts "
                    + "in the tenant consumed credits, or with the balances' total; and a week of 1-4 active seat holders, with "
                    + "the finding that quotes it.")
                .By(typeof(CopilotInvestmentTenantBalanceRow), nameof(CopilotInvestmentTenantBalanceRow.WithoutFewPeoplesUse))
                .By(typeof(CopilotInvestmentTrajectory), nameof(CopilotInvestmentTrajectory.WithoutSmallWeeks))
                .By(typeof(CopilotInvestmentSummary), nameof(CopilotInvestmentSummary.WithoutIndividualData))
                .By(typeof(CopilotInvestmentSummary), nameof(CopilotInvestmentSummary.SuppressSmallView))
                .By(typeof(CopilotInvestmentWithholding), nameof(CopilotInvestmentWithholding.Apply))
                .By(typeof(Common.Entities.AgentCosts.CopilotStudioLedgerFloor), nameof(Common.Entities.AgentCosts.CopilotStudioLedgerFloor.LinesCte))
                .ProvenBy(
                    Test<CopilotSpendServiceTests>(nameof(CopilotSpendServiceTests.SmallInvestmentViews_OnlyShowTheScopedSeatCount_OnScreenAndInTheWorkbook)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.CopilotSpendAndInvestment_ReadTheLedgerUnderTheSameFloor_AsTheAgentCostsPage)),
                    Test<CopilotInvestmentCalculatorTests>(nameof(CopilotInvestmentCalculatorTests.ThePoolsConsumption_OfOneToFourAccountsInTheTenant_IsWithheldFromAReaderWithoutSeePii_InAFilteredViewToo)),
                    Test<CopilotInvestmentCalculatorTests>(nameof(CopilotInvestmentCalculatorTests.AWeekOfOneToFourActiveSeatHolders_IsWithheldFromAReaderWithoutSeePii_WithTheFindingThatQuotesIt)),
                    Test<CopilotInvestmentCalculatorTests>(nameof(CopilotInvestmentCalculatorTests.TheStudioTotals_KeepTheLinesTheFloorShows_InTheWindowAndThePeriodBefore_ForAReaderWithoutSeePii)),
                    Test<CopilotInvestmentCalculatorTests>(nameof(CopilotInvestmentCalculatorTests.TheCombinedRowOfSmallGroups_ShowsNoFigures_WhenItIsMadeOfFewerPeopleThanTheMinimum)),
                    Test<CopilotInvestmentCalculatorTests>(nameof(CopilotInvestmentCalculatorTests.AGroupWithheldFromAReaderWithoutSeePii_CannotBeWorkedOutFromTheTotalLessTheGroupsShown)),
                    Test<CopilotInvestmentCalculatorTests>(nameof(CopilotInvestmentCalculatorTests.UnmatchedBalancesAndStudioCharges_OfOneToFourAccounts_AreWithheldFromAReaderWithoutSeePii)))
                .Refusing("userFilter, dimension=manager",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.EveryRestrictedEndpoint_RefusesASignedInUserWithoutThePermission)))
                .WithAcceptedResidual(InvestmentAlternateViews)
                .WithAcceptedResidual(LedgerLinesOfNobody)
                .WithAcceptedResidual(PeopleWithABalance)
                .WithAcceptedResidual(OverlappingPeriods),
            ["CopilotInvestmentAPIController.Trend"] = Floored(
                    "Balance readings on sample dates; a reading of fewer than 5 consuming people is withheld from a copy. "
                    + PeriodsOfReadings)
                .By(typeof(CreditTrendPoint), nameof(CreditTrendPoint.WithoutSmallSamples))
                .ProvenBy(Test<CopilotSpendServiceTests>(nameof(CopilotSpendServiceTests.TheBalanceTrend_WithholdsAReadingOfTooFewPeople_FromAReaderWithoutSeePii_OnBothReports)))
                .Refusing("userFilter",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.EveryRestrictedEndpoint_RefusesASignedInUserWithoutThePermission))),
            ["CopilotInvestmentAPIController.ExportWorkbook"] = Floored(
                    "The summary's withheld copy without the people sheet; a view with a small seat population writes only the seat count and reason. "
                    + "Other withheld figures are written as their reason, never as numbers.")
                .By(typeof(CopilotInvestmentSummary), nameof(CopilotInvestmentSummary.WithoutIndividualData))
                .By(typeof(CopilotInvestmentSummary), nameof(CopilotInvestmentSummary.SuppressSmallView))
                .By(typeof(CopilotInvestmentWorkbook), nameof(CopilotInvestmentWorkbook.Build))
                .By(typeof(CopilotInvestmentWorkbook), nameof(CopilotInvestmentWorkbook.BuildSuppressed))
                .By(typeof(Common.Entities.AgentCosts.CopilotStudioLedgerFloor), nameof(Common.Entities.AgentCosts.CopilotStudioLedgerFloor.LinesCte))
                .ProvenBy(
                    Test<CopilotSpendServiceTests>(nameof(CopilotSpendServiceTests.SmallInvestmentViews_OnlyShowTheScopedSeatCount_OnScreenAndInTheWorkbook)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.CopilotSpendAndInvestment_ReadTheLedgerUnderTheSameFloor_AsTheAgentCostsPage)),
                    Test<CopilotInvestmentCalculatorTests>(nameof(CopilotInvestmentCalculatorTests.TheWorkbookWithoutSeePii_SaysWhyWhereThePageWithholds_AndCarriesNoWithheldFigure)),
                    Test<CopilotInvestmentCalculatorTests>(nameof(CopilotInvestmentCalculatorTests.ThePoolsConsumption_OfOneToFourAccountsInTheTenant_IsWithheldFromAReaderWithoutSeePii_InAFilteredViewToo)),
                    Test<CopilotInvestmentWorkbookLanguageTests>(nameof(CopilotInvestmentWorkbookLanguageTests.ACombinedRowOfTooFewPeople_IsWrittenAsItsReasonAlone_InEitherLanguage)))
                .Refusing("userFilter, dimension=manager",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.EveryRestrictedEndpoint_RefusesASignedInUserWithoutThePermission)))
                .WithAcceptedResidual(InvestmentAlternateViews)
                .WithAcceptedResidual(LedgerLinesOfNobody)
                .WithAcceptedResidual(PeopleWithABalance)
                .WithAcceptedResidual(OverlappingPeriods),

            ["CopilotSpendAPIController.Summary"] = Floored(
                    "A copy without the people, with groups, environments, ledger days, source totals, balances and distributions "
                    + "of fewer than 5 people withheld or combined, together with enough others that a total cannot give one back. "
                    + "Copilot Studio days, environments and agents add up only the ledger lines the Agent costs floor shows. The pools' "
                    + "consumption is withheld when 1-4 accounts consumed credits, or with the balances' total, which counts the same. "
                    + PeriodsOfLedgerLines)
                .By(typeof(CopilotInvestmentTenantBalanceRow), nameof(CopilotInvestmentTenantBalanceRow.WithoutFewPeoplesUse))
                .By(typeof(CopilotSpendSummary), nameof(CopilotSpendSummary.WithoutIndividualData))
                .By(typeof(Common.Entities.AgentCosts.CopilotStudioLedgerFloor), nameof(Common.Entities.AgentCosts.CopilotStudioLedgerFloor.LinesCte))
                .ProvenBy(
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.CopilotSpendAndInvestment_ReadTheLedgerUnderTheSameFloor_AsTheAgentCostsPage)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.ALedgerLine_IsShownOrWithheld_TheSameInEveryPeriodThatHoldsIt)),
                    Test<CopilotSpendTests>(nameof(CopilotSpendTests.ThePoolsConsumption_OfOneToFourAccounts_IsWithheldFromAReaderWithoutSeePii_OnThePageAndInTheWorkbook)),
                    Test<CopilotSpendTests>(nameof(CopilotSpendTests.AReaderWithoutSeePii_GetsAggregatesOnly_OnACopy)),
                    Test<CopilotSpendTests>(nameof(CopilotSpendTests.AGroupWithheldFromAReaderWithoutSeePii_CannotBeWorkedOutFromTheTotalLessTheGroupsShown)),
                    Test<CopilotSpendTests>(nameof(CopilotSpendTests.SmallEnvironments_AreCombinedForAReaderWithoutSeePii_OnACopy)),
                    Test<CopilotSpendTests>(nameof(CopilotSpendTests.ADayOfTooFewPeople_IsWithheldFromAReaderWithoutSeePii_WithADayThatKeepsItFromBeingWorkedOut)))
                .Refusing("userFilter, dimension=manager",
                    Test<CopilotSpendServiceTests>(nameof(CopilotSpendServiceTests.AReaderWithoutSeePii_IsRefusedAManagerGrouping_OnThePageAndInTheWorkbook)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.EveryRestrictedEndpoint_RefusesASignedInUserWithoutThePermission)))
                .WithAcceptedResidual(LedgerLinesOfNobody)
                .WithAcceptedResidual(PeopleWithABalance),
            ["CopilotSpendAPIController.Trend"] = Floored(
                    "Balance readings on sample dates; a reading of fewer than 5 consuming people is withheld from a copy. "
                    + PeriodsOfReadings)
                .By(typeof(CreditTrendPoint), nameof(CreditTrendPoint.WithoutSmallSamples))
                .ProvenBy(Test<CopilotSpendServiceTests>(nameof(CopilotSpendServiceTests.TheBalanceTrend_WithholdsAReadingOfTooFewPeople_FromAReaderWithoutSeePii_OnBothReports)))
                .Refusing("userFilter",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.EveryRestrictedEndpoint_RefusesASignedInUserWithoutThePermission))),
            ["CopilotSpendAPIController.ExportWorkbook"] = Floored(
                    "The summary's withheld copy without the people, top-spender and lowest-spender sheets; a withheld figure is "
                    + "written as its reason. "
                    + PeriodsOfLedgerLines)
                .By(typeof(CopilotSpendSummary), nameof(CopilotSpendSummary.WithoutIndividualData))
                .By(typeof(CopilotSpendWorkbook), nameof(CopilotSpendWorkbook.Build))
                .By(typeof(Common.Entities.AgentCosts.CopilotStudioLedgerFloor), nameof(Common.Entities.AgentCosts.CopilotStudioLedgerFloor.LinesCte))
                .ProvenBy(
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.CopilotSpendAndInvestment_ReadTheLedgerUnderTheSameFloor_AsTheAgentCostsPage)),
                    Test<AgentCostReportConsistencyTests>(nameof(AgentCostReportConsistencyTests.ALedgerLine_IsShownOrWithheld_TheSameInEveryPeriodThatHoldsIt)),
                    Test<CopilotSpendTests>(nameof(CopilotSpendTests.ThePoolsConsumption_OfOneToFourAccounts_IsWithheldFromAReaderWithoutSeePii_OnThePageAndInTheWorkbook)),
                    Test<CopilotSpendTests>(nameof(CopilotSpendTests.TheWorkbook_IsWrittenInTheReadersLanguage_WithTheSameTypedCells_AndPeopleOnlyWithSeePii)),
                    Test<CopilotSpendTests>(nameof(CopilotSpendTests.TheDistributionSheet_GivesAReaderWithoutSeePiiTheAnonymisedFigures_AndLeavesAWithheldFigureEmptyWithItsReason)))
                .Refusing("userFilter, dimension=manager",
                    Test<CopilotSpendServiceTests>(nameof(CopilotSpendServiceTests.AReaderWithoutSeePii_IsRefusedAManagerGrouping_OnThePageAndInTheWorkbook)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.EveryRestrictedEndpoint_RefusesASignedInUserWithoutThePermission)))
                .WithAcceptedResidual(LedgerLinesOfNobody)
                .WithAcceptedResidual(PeopleWithABalance),

            ["DlpAPIController.Availability"] = NoGroupedFigures(
                "Which DLP sources are switched on, and why not."),
            ["DlpAPIController.Summary"] = Floored(
                    "Agent, policy, sensitivity-label and tenant DLP policy rows that "
                    + "affected fewer than 5 people are left out of the aggregate-only build. Whenever a table "
                    + "leaves one out or goes on past the 20 rows it lists (each ranking is read one row longer to tell), "
                    + "the smallest row listed goes too, so the KPI totals less the rows listed always "
                    + "hold a row of 5 or more people. The top-users and per-agent policy breakdown queries are not run. A source "
                    + "with fewer than 5 people behind it is withheld whole, and otherwise each blocked or audited count - the KPI "
                    + "tiles, each row's and each day's - is held to the floor on its own people, with the listed count of the fewest "
                    + "people withheld beside a small one, or beside matches of 1-4 people that name no agent, policy or label.")
                .By(typeof(DlpAPIController), nameof(DlpAPIController.WithoutSmallGroups))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRows))
                .ProvenBy(
                    Test<DlpApiSqlIntegrationTests>(nameof(DlpApiSqlIntegrationTests.WithoutSmallGroups_LeavesOutTheSmallestRowListedBesideASmallOne_SoNoTotalLessTheRowsListedIsOneSmallRow)),
                    Test<DlpApiSqlIntegrationTests>(nameof(DlpApiSqlIntegrationTests.WithoutSmallGroups_ATableThatGoesOnPastTheRowsItLists_LeavesOutItsSmallestRowListed)),
                    Test<DlpApiSqlIntegrationTests>(nameof(DlpApiSqlIntegrationTests.Summary_WithoutSeePii_NoTotalLessTheRowsListedIsOneSmallRow_AndWithSeePiiEveryRowIsListed)),
                    Test<DlpApiSqlIntegrationTests>(nameof(DlpApiSqlIntegrationTests.Summary_WithoutSeePii_ATableWithOneSmallRowPastItsTwentyRows_LeavesOutItsSmallestRowListed)),
                    Test<DlpApiSqlIntegrationTests>(nameof(DlpApiSqlIntegrationTests.SummaryExecutesEveryQueryAndCountsBlockedSeparatelyFromAudited)))
                .WithAcceptedResidual(Accepted + "two tables that split the matches alike (one label per policy) can leave out "
                    + "different smallest rows (#866 review). Closing it is a disclosure-control design, not a per-table rule.")
                .By(typeof(DlpAPIController), nameof(DlpAPIController.WithholdSmallSources))
                .ProvenBy(Test<DlpApiSqlIntegrationTests>(nameof(DlpApiSqlIntegrationTests.Summary_WithoutSeePii_WithholdsANonemptySourceWithFewerThanFiveDistinctPeople)))
                .ProvenBy(
                    Test<DlpApiSqlIntegrationTests>(nameof(DlpApiSqlIntegrationTests.WithoutSmallGroups_WithholdsAVerdictOfFewPeople_InARowOfMany_AndWhatWouldGiveItBack)),
                    Test<DlpApiSqlIntegrationTests>(nameof(DlpApiSqlIntegrationTests.Summary_WithoutSeePii_WithholdsTheBlockedFigures_WhenOneToFourPeopleWereBlocked)))
                .WithAcceptedResidual(OverlappingPeriods),
            ["DlpAPIController.Governance"] = Floored(
                    "Rates and shares over the reader's whole scope. Each total - interactions, those with a flag reported or raised, "
                    + "with a labelled resource, with a model or a plugin named - is withheld when fewer than 5 people are behind it, "
                    + "with the rate or list worked out from it; all of them when fewer than 5 people used Copilot at all. "
                    + "Reported, flagged and labelled splits also protect unreported, unflagged and unlabelled activity.")
                .By(typeof(DlpGovernanceSummary), nameof(DlpGovernanceSummary.WithoutFewPeople))
                .ProvenBy(
                    Test<DlpGovernanceTests>(nameof(DlpGovernanceTests.WithoutFewPeople_WithholdsEachTotalOnItsOwnPeople_AndNeverAZero)),
                    Test<DlpGovernanceTests>(nameof(DlpGovernanceTests.WithoutFewPeople_WithholdsTheWholeSection_WhenFewerThanFivePeopleUsedCopilot)),
                    Test<DlpGovernanceTurnSqlTests>(nameof(DlpGovernanceTurnSqlTests.Governance_FloorsUnflaggedUnlabelledAndUnreportedTurnsByTheirOwnPeople)),
                    Test<DlpApiSqlIntegrationTests>(nameof(DlpApiSqlIntegrationTests.Governance_WithoutSeePii_WithholdsTheSignalsOfOneToFourPeople)))
                .WithAcceptedResidual(MicrosoftAppBreakdowns)
                .WithAcceptedResidual(OverlappingPeriods),

            ["GlobalFilterAPIController.Effective"] = NoGroupedFigures(
                    "The administrator's filter as it applies to the reader, how many people it leaves them (a count, no activity) "
                    + "and whether that is too few; sign-in names are withheld without See PII.")
                .ProvenBy(Test<GlobalFilterWebTests>(nameof(GlobalFilterWebTests.Effective_WithholdsSignInNamesFromAReaderWithoutSeePii))),

            ["ImportConfigController.Post"] = NoGroupedFigures(
                "The SharePoint tracker's configuration for the instrumentation key it presents."),

            ["LicenceActivityAPIController.Availability"] = NoGroupedFigures(
                "Whether the user metadata import is switched on, and fixed guidance."),
            ["LicenceActivityAPIController.Overview"] = Floored(
                    "Built with a minimum group of 5 and cached apart from a See PII reader's. Each prospective assignment "
                    + "count and activity distribution is checked against the same partition, across licences, departments, "
                    + "countries and services. Figures that would expose a small intersection or complement are withheld.")
                .By(typeof(LicenceActivityQuery), nameof(LicenceActivityQuery.WithMinimumGroupSize))
                .By(typeof(LicenceActivityReadModel), nameof(LicenceActivityReadModel.BuildOverview))
                .By(typeof(LicenceActivityComplements), nameof(LicenceActivityComplements.TryInclude))
                .ProvenBy(
                    Test<LicenceActivityApiTests>(nameof(LicenceActivityApiTests.WithoutSeePii_DepartmentAndCountryNarrowingIsRefused_AndTheOverviewWithholdsSmallGroups)),
                    Test<LicenceActivityApiTests>(nameof(LicenceActivityApiTests.WithoutSeePii_ALicenceThatWouldGiveASmallOneBack_IsWithheldOnScreenAndInTheWorkbook_AndSeePiiSeesIt)),
                    Test<LicenceActivityReadModelTests>(nameof(LicenceActivityReadModelTests.WithoutSeePii_GroupsOfOneToFourAreFoldedOrWithheld_AndAGroupOfFiveIsShown)),
                    Test<LicenceActivityReadModelTests>(nameof(LicenceActivityReadModelTests.WithoutSeePii_FewerThanFivePeopleWithALicence_WithholdsEveryFigure_ButFiveDoNot)),
                    Test<LicenceActivityReadModelTests>(nameof(LicenceActivityReadModelTests.WithoutSeePii_ASmallLicence_IsWithheldWithTheSmallestLicenceThatWouldOtherwiseGiveItBack)),
                    Test<LicenceActivityReadModelTests>(nameof(LicenceActivityReadModelTests.WithoutSeePii_OverlappingLicences_TheLicenceWithheldIsOneThatActuallyHidesTheSmallOne)),
                    Test<LicenceActivityReadModelTests>(nameof(LicenceActivityReadModelTests.WithoutSeePii_ALicenceNearlyEveryoneHolds_IsWithheldWhenEveryoneLessItIsAHandfulOfPeople)),
                    Test<LicenceActivityReadModelTests>(nameof(LicenceActivityReadModelTests.WithoutSeePii_ALicenceLessTheLicencesInsideIt_NeverGivesBackASmallOne)),
                    Test<LicenceActivityReadModelTests>(nameof(LicenceActivityReadModelTests.WithoutSeePii_RejectsOverlappingMembershipsAndBandsAcrossBreakdowns)),
                    Test<LicenceActivityReadModelTests>(nameof(LicenceActivityReadModelTests.WithSeePii_NoLicenceIsWithheld_AsBefore)))
                .Refusing("departmentId, countryId",
                    Test<LicenceActivityApiTests>(nameof(LicenceActivityApiTests.WithoutSeePii_DepartmentAndCountryNarrowingIsRefused_AndTheOverviewWithholdsSmallGroups))),
            ["LicenceActivityAPIController.View"] = Floored(
                    "Only orders and ranks licences by figures from the reader's already floored overview.")
                .By(typeof(LicenceActivityView), nameof(LicenceActivityView.Project))
                .ProvenBy(Test<LicenceActivityApiTests>(nameof(LicenceActivityApiTests.WithoutSeePii_ALicenceThatWouldGiveASmallOneBack_IsWithheldOnScreenAndInTheWorkbook_AndSeePiiSeesIt))),
            ["LicenceActivityAPIController.Export"] = Floored(
                    "The overview the reader was served, refused if it was built with a different minimum group, so the workbook "
                    + "folds and withholds what the screen does, and says why each licence is withheld.")
                .By(typeof(LicenceActivityWorkbook), nameof(LicenceActivityWorkbook.Build))
                .ProvenBy(
                    Test<LicenceActivityApiTests>(nameof(LicenceActivityApiTests.WithoutSeePii_TheScreenAndTheWorkbookFoldTheSameSmallGroups_AndSeePiiSeesThemAll)),
                    Test<LicenceActivityApiTests>(nameof(LicenceActivityApiTests.WithoutSeePii_ALicenceThatWouldGiveASmallOneBack_IsWithheldOnScreenAndInTheWorkbook_AndSeePiiSeesIt)),
                    Test<LicenceActivityReadModelTests>(nameof(LicenceActivityReadModelTests.WithoutSeePii_TheWorkbookIsTheSameFoldedFigures)),
                    Test<LicenceActivityReadModelTests>(nameof(LicenceActivityReadModelTests.WithoutSeePii_TheWorkbookSaysWhyEachLicenceIsWithheld_AsTheScreenDoes)))
                .Refusing("tab=people",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.EveryRestrictedEndpoint_RefusesASignedInUserWithoutThePermission))),

            ["PortalAccessAPIController.Get"] = NoGroupedFigures(
                    "Which permissions the signed-in user holds, and the app roles that grant them.")
                .ProvenBy(Test<PortalPermissionTests>(nameof(PortalPermissionTests.PortalAccess_TellsTheSpaWhatTheUserHolds))),

            ["PromptCategoriesAPIController.Report"] = Floored(
                    "Every taxonomy version, category and week needs at least 10 distinct people after the administrator's filter "
                    + "(HAVING COUNT(DISTINCT user_id) >= 10), for every reader.")
                .By(typeof(PromptCategoryReportSql), nameof(PromptCategoryReportSql.Versions))
                .By(typeof(PromptCategoryReportSql), nameof(PromptCategoryReportSql.Mix))
                .By(typeof(PromptCategoryReportSql), nameof(PromptCategoryReportSql.Trend))
                .ProvenBy(Test<PromptCategoryReportTests>(nameof(PromptCategoryReportTests.AggregateQueries_RequireTenDistinctPeople_AfterScope_AndNeverMixVersions))),

            ["ReportsAPIController.Areas"] = NoGroupedFigures(
                "Which report areas are switched on."),
            ["ReportsAPIController.Copilot"] = Floored(
                    "Neither the prompt key phrases nor the detected languages are queried or returned without See PII, "
                    + "regardless of group size, window, or cache history. The permission notice does not depend on report data. "
                    + "A week of the interactions, active users or sentiment mean with 1-4 people behind it is withheld from a "
                    + "copy (null, withheld: true), never 0, and with an interactions week the smallest week still shown, because "
                    + "the hosts chart adds the period up. The hosts chart and the sentiment coverage are withheld when 1-4 people "
                    + "are behind the whole period.")
                .By(typeof(ReportsAPIController), nameof(ReportsAPIController.Copilot))
                .By(typeof(ReportChart), nameof(ReportChart.WithoutSmallGroups))
                .ProvenBy(
                    Test<GlobalFilterSqlTests>(nameof(GlobalFilterSqlTests.CopilotPromptBreakdowns_RequireSeePii_RegardlessOfPopulationWindowOrCacheOrder)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.EveryActivityArea_WithholdsAWeekOfOneToFourPeople_FromAReaderWithoutSeePii)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AScopeOfFourPeople_GetsNoFigures_AndSomebodySeenInSeveralWeeksIsCountedOnce)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AWeekOfActivity_IsShownOnlyWithFiveOrMorePeopleBehindIt)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AWeeklyHeadcount_IsItsOwnPeople)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.OneSmallWeek_TakesTheSmallestShownWeekWithIt_WhereTheAreaAlsoGivesTheTotal)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.PeopleThatCouldNotBeCounted_WithholdTheWeek_AndSaySo)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AChartOfTheWholePeriod_NeedsFivePeopleBehindThePeriod)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.PromptSentiment_NeedsFivePeopleWithAScoredPrompt_ForItsMeanAndItsCoverage)),
                    ScopeIsNeverAHandful())
                .WithAcceptedResidual(MicrosoftAppBreakdowns)
                .WithAcceptedResidual(PeopleWithoutActivity)
                .WithAcceptedResidual(Accepted + "the sentiment coverage of a period five or more people prompted in gives how many "
                    + "prompts have no score, which can be a few people's. It is a count of prompts the scoring missed, not of "
                    + "what anyone did.")
                .WithAcceptedResidual(OverlappingPeriods),
            ["ReportsAPIController.CopilotAgents"] = Floored(
                    "Each agent's distinct people are counted in SQL. For this reader the top 1-20 agents are the most used of "
                    + "those five or more people used: an agent of fewer is left out of both charts, its total and its weekly "
                    + "line, and the next agent takes its place. How many were left out is never said, so neither changing the "
                    + "number of agents nor the agentName filter tells where a small agent ranks or whether one by that name exists. "
                    + "A week in which 1-4 people used a shown agent is withheld from its line with the smallest week still shown, "
                    + "so the agent's total less its weeks never gives it back.")
                .By(typeof(ReportsAPIController), nameof(ReportsAPIController.BuildCopilotAgentsQuery))
                .By(typeof(ReportAreaData), nameof(ReportAreaData.WithoutSmallGroups))
                .By(typeof(ReportChart), nameof(ReportChart.WithoutSmallGroups))
                .ProvenBy(
                    Test<CopilotAgentsReportSqlTests>(nameof(CopilotAgentsReportSqlTests.TheAgentsQuery_CountsTheDistinctPeopleBehindEachAgent_AndRanksAgentsOfFewerThanFiveApart)),
                    Test<CopilotAgentsReportSqlTests>(nameof(CopilotAgentsReportSqlTests.AReaderWithoutSeePii_GetsTheTopAgentsOfFiveOrMorePeople_AndASeePiiReaderTheTopAgents)),
                    Test<CopilotAgentsReportSqlTests>(nameof(CopilotAgentsReportSqlTests.AReaderWithoutSeePii_NarrowingToAnAgentOfFewerThanFive_GetsWhatANameMatchingNothingGets)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.OneSmallWeek_TakesTheSmallestShownWeekWithIt_WhereTheAreaAlsoGivesTheTotal)))
                .WithAcceptedResidual(Accepted + "a week's Copilot interactions (the Copilot report) less the shown agents' executions "
                    + "that week are everyone else's use together, which in a week when almost all use was of the shown agents can "
                    + "be a few people's. The two reports count different things (an interaction can run no agent, or several), so "
                    + "the difference is not a figure either one gives.")
                .WithAcceptedResidual(OverlappingPeriods),
            ["ReportsAPIController.Usage"] = Floored(
                    "Weekly active users per Microsoft 365 workload over the reader's whole scope. The figure is its own people "
                    + "count, so a week of 1-4 active users is withheld from a copy (null, withheld: true), never 0.")
                .By(typeof(ReportChart), nameof(ReportChart.WithoutSmallGroups))
                .ProvenBy(
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.EveryActivityArea_WithholdsAWeekOfOneToFourPeople_FromAReaderWithoutSeePii)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AScopeOfFourPeople_GetsNoFigures_AndSomebodySeenInSeveralWeeksIsCountedOnce)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AWeeklyHeadcount_IsItsOwnPeople)),
                    ScopeIsNeverAHandful())
                .WithAcceptedResidual(PeopleWithoutActivity)
                .WithAcceptedResidual(OverlappingPeriods),
            ["ReportsAPIController.SpoAudit"] = Floored(
                    "Weekly SharePoint and OneDrive operations, and the ten most common operation types, over the reader's whole "
                    + "scope. A week 1-4 people made the operations of is withheld from a copy, and with it the smallest week still "
                    + "shown, because the operation types add the period up; the types are withheld when 1-4 people are behind the period.")
                .By(typeof(ReportChart), nameof(ReportChart.WithoutSmallGroups))
                .ProvenBy(
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.EveryActivityArea_WithholdsAWeekOfOneToFourPeople_FromAReaderWithoutSeePii)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AScopeOfFourPeople_GetsNoFigures_AndSomebodySeenInSeveralWeeksIsCountedOnce)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AWeekOfActivity_IsShownOnlyWithFiveOrMorePeopleBehindIt)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.OneSmallWeek_TakesTheSmallestShownWeekWithIt_WhereTheAreaAlsoGivesTheTotal)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.PeopleThatCouldNotBeCounted_WithholdTheWeek_AndSaySo)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AChartOfTheWholePeriod_NeedsFivePeopleBehindThePeriod)),
                    ScopeIsNeverAHandful())
                .WithAcceptedResidual(Accepted + "an operation type (FileAccessed, FileModified and so on) is Microsoft's catalogue, not "
                    + "a group of people, so a type is not floored on the people behind it while five or more are behind the period "
                    + "(#872, judgement call 2).")
                .WithAcceptedResidual(OverlappingPeriods),
            ["ReportsAPIController.WebTraffic"] = Floored(
                    "Weekly page views and unique visitors over the reader's whole scope. A week of 1-4 visitors is withheld from a "
                    + "copy of both charts.")
                .By(typeof(ReportChart), nameof(ReportChart.WithoutSmallGroups))
                .ProvenBy(
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.EveryActivityArea_WithholdsAWeekOfOneToFourPeople_FromAReaderWithoutSeePii)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AScopeOfFourPeople_GetsNoFigures_AndSomebodySeenInSeveralWeeksIsCountedOnce)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AWeekOfActivity_IsShownOnlyWithFiveOrMorePeopleBehindIt)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AWeeklyHeadcount_IsItsOwnPeople)),
                    ScopeIsNeverAHandful())
                .WithAcceptedResidual(PeopleWithoutActivity)
                .WithAcceptedResidual(OverlappingPeriods),
            ["ReportsAPIController.Calls"] = Floored(
                    "Weekly Teams calls and call minutes over the reader's whole scope. A week whose calls 1-4 people organised is "
                    + "withheld from a copy of both charts.")
                .By(typeof(ReportChart), nameof(ReportChart.WithoutSmallGroups))
                .ProvenBy(
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.EveryActivityArea_WithholdsAWeekOfOneToFourPeople_FromAReaderWithoutSeePii)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AScopeOfFourPeople_GetsNoFigures_AndSomebodySeenInSeveralWeeksIsCountedOnce)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AWeekOfActivity_IsShownOnlyWithFiveOrMorePeopleBehindIt)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.PeopleThatCouldNotBeCounted_WithholdTheWeek_AndSaySo)),
                    ScopeIsNeverAHandful())
                .WithAcceptedResidual(OverlappingPeriods),
            ["ReportsAPIController.Emails"] = Floored(
                    "Weekly sent emails over the reader's whole scope. A week whose emails 1-4 people sent is withheld from a copy.")
                .By(typeof(ReportChart), nameof(ReportChart.WithoutSmallGroups))
                .ProvenBy(
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.EveryActivityArea_WithholdsAWeekOfOneToFourPeople_FromAReaderWithoutSeePii)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AScopeOfFourPeople_GetsNoFigures_AndSomebodySeenInSeveralWeeksIsCountedOnce)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AWeekOfActivity_IsShownOnlyWithFiveOrMorePeopleBehindIt)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.PeopleThatCouldNotBeCounted_WithholdTheWeek_AndSaySo)),
                    ScopeIsNeverAHandful())
                .WithAcceptedResidual(OverlappingPeriods),
            ["ReportsAPIController.OfficeApps"] = Floored(
                    "Department and email-domain columns of fewer than 5 people are left out of a copy and cells of 1-4 people "
                    + "withheld, as are the app and platform grid's. Popularity totals are shown only when they count at least 5 "
                    + "people and are already fully published in both breakdowns. A week, platform or number of apps of 1-4 people "
                    + "is withheld; the bars that split people between them (the number of apps used) lose their smallest shown bar "
                    + "with a small one, and every share, and an app 1-4 people used has no Copilot take-up rate.")
                .By(typeof(ReportAreaData), nameof(ReportAreaData.WithoutSmallGroups))
                .By(typeof(ReportChart), nameof(ReportChart.WithoutSmallGroups))
                .By(typeof(ReportChart), nameof(ReportChart.WithoutRevealingMatrixGroups))
                .ProvenBy(
                    Test<ReportsAPIControllerTests>(nameof(ReportsAPIControllerTests.WithoutSmallGroups_HoldsDepartmentGridCellsAndColumnsToFivePeople_OnACopy)),
                    Test<ReportsAPIControllerTests>(nameof(ReportsAPIControllerTests.OfficeAppPopularity_WithholdsTotalsNotExplainedByBothPublishedBreakdowns)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.EveryActivityArea_WithholdsAWeekOfOneToFourPeople_FromAReaderWithoutSeePii)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AWeeklyHeadcount_IsItsOwnPeople)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.BarsThatSplitPeopleBetweenThem_LoseTheSmallestShownBarWithASmallOne_AndTheirShares)),
                    Test<ReportsSmallScopeFloorTests>(nameof(ReportsSmallScopeFloorTests.AGridOfAppsByPlatform_WithholdsItsSmallCells_AndKeepsItsColumns)))
                .WithAcceptedResidual(MicrosoftAppBreakdowns)
                .WithAcceptedResidual(PeopleWithoutActivity)
                .WithAcceptedResidual(Accepted + "the department adoption rate is a percentage of the people in a department of five "
                    + "or more, so with a department's size it gives how many of them used Office apps, or did not.")
                .WithAcceptedResidual(Accepted + "the popularity totals are coordinated with the two breakdowns, not with the platform, "
                    + "app-count and take-up charts: each of those is floored on its own people, and a difference between two of "
                    + "them counts people who use one app or platform and not another.")
                .WithAcceptedResidual(OverlappingPeriods),

            ["SystemStatusAPIController.Get"] = Floored(
                    "Dataset counts and import refresh stamps stay. The earliest and newest record dates are omitted "
                    + "without See PII, independently of Administration.")
                .By(typeof(NamedCountModel), nameof(NamedCountModel.WithoutRecordDates))
                .ProvenBy(
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.SystemStatus_ForAnInsightsReader_CarriesNoAdminFieldAtAll)),
                    Test<SystemStatusOverviewTests>(nameof(SystemStatusOverviewTests.Figures_SendTheirFactsAsKeysAndUtcDates_AndLeaveOutWhatDoesNotApply)),
                    Test<SystemStatusOverviewTests>(nameof(SystemStatusOverviewTests.RetainedDates_AreSentAsTheirUtcDay_NeverTheTimeOfARecord))),

            ["TeamsExplorerAPIController.Availability"] = NoGroupedFigures(
                "Which Teams sources are switched on, and how many teams are authorised for deep analytics."),
            ["TeamsExplorerAPIController.Overview"] = Floored(
                    "Read over the people the Adoption breakdown is made of - the enabled directory users reach is measured "
                    + "against - and cached apart from a See PII reader's section (#844 S4-1), so no total less the breakdown's rows "
                    + "leaves a since-disabled account's activity. A week of fewer than 5 active people is withheld with the week "
                    + "that keeps it from being worked out from the totals, and every week's calls; an engagement segment of fewer "
                    + "than 5 with the segment that keeps it from being worked out from the active people, and the shares; 1-4 "
                    + "licensed people left out of the mix; and, when 1-4 people were active, every usage KPI and the judgements "
                    + "worded from them. The calls KPI is withheld when a nonempty window has fewer than 5 known in-scope "
                    + "attendees or the proof could not be read. Call-selected judgements need a qualifying nonempty window, "
                    + "and are neither chosen nor worded by a share that is of fewer than 5 people's calls, or by the busiest "
                    + "tenth of fewer than 41 organisers.")
                .By(typeof(TeamsCallWithholding), nameof(TeamsCallWithholding.CallFinding))
                .By(typeof(TeamsExplorerQuery), nameof(TeamsExplorerQuery.WithDirectoryPopulation))
                .By(typeof(TeamsExplorerSql), nameof(TeamsExplorerSql.UsagePopulation))
                .By(typeof(TeamsExplorerSql), nameof(TeamsExplorerSql.OverviewTrendOverDirectory))
                .By(typeof(TeamsOverview), nameof(TeamsOverview.WithoutSmallGroups))
                .By(typeof(TeamsSmallGroups), nameof(TeamsSmallGroups.WithoutSmallWeeks))
                .By(typeof(TeamsSmallGroups), nameof(TeamsSmallGroups.WithoutSmallSegments))
                .ProvenBy(
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.Overview_TheFindingAboutCalls_IsNeitherChosenNorWordedByAShareOfFewerThanFivePeople)),
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.Overview_TheBusiestTenthOfOrganisers_IsQuotedOnlyWhenItIsFivePeople)),
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.Overview_WithoutSeePii_IsReadOverTheBreakdownsPopulation_AndNoWeekOrSegmentOrTotalLessTheRowsShownIsUnderFive)),
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.Overview_WithoutSeePii_WhenOneToFourPeopleWereActive_WithholdsEveryUsageKpi_AndTheJudgementsWordedFromThem)),
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.Overview_ReadersWithAndWithoutSeePii_NeverShareACachedSection_InEitherOrder)),
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.WithoutSmallSegments_ADormantSegmentOfOneToFour_IsWithheldWithEveryShare_SoTheMeasuredTotalCannotGiveItBack)),
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.Overview_CallFiguresAndCallSelectedFindings_RequireAttendeeEvidence)),
                    Test<TeamsExplorerPopulationSqlIntegrationTests>(nameof(TeamsExplorerPopulationSqlIntegrationTests.OverTheDirectoryPopulation_EveryUsageFigureLeavesItOut_AndTheOverviewLessTheBreakdownIsNothing)),
                    Test<TeamsExplorerPopulationSqlIntegrationTests>(nameof(TeamsExplorerPopulationSqlIntegrationTests.OverAWiderWindow_TheDirectoryTrends_AddEachPersonsWeekUp_AndLeaveTheDisabledAccountOut)))
                .WithAcceptedResidual(PeopleWithoutActivity)
                .WithAcceptedResidual(Accepted + "a Dormant segment of 1-4 is withheld from the mix, but known less active users "
                    + "gives its count back when everyone in view holds a Teams licence and every day was imported, and monthly "
                    + "less weekly active users (Adoption) can give back part or all of it on a 7-day window (G5). Both count "
                    + "people with no activity.")
                .WithAcceptedResidual(OverlappingPeriods),
            ["TeamsExplorerAPIController.Adoption"] = Floored(
                    "Breakdown groups of fewer than 5 people, whatever groupBy is asked for, are folded into one row over every "
                    + "group and only then cut to top, so none can be worked out from the totals. The rest of the tab is read over "
                    + "the breakdown's own population and cached apart from a See PII reader's (#844 S4-1): a weekly or monthly "
                    + "count of 1-4 active people is withheld, and the daily mean when 1-4 were active in the period; a lifecycle "
                    + "count, engagement segment or platform of 1-4 people with whatever would give it back; a week whose segments "
                    + "include 1-4 people whole.")
                .By(typeof(TeamsAdoption), nameof(TeamsAdoption.WithoutSmallGroups))
                .By(typeof(TeamsAdoption), nameof(TeamsAdoption.WithFirstGroups))
                .By(typeof(TeamsExplorerQuery), nameof(TeamsExplorerQuery.WithDirectoryPopulation))
                .By(typeof(TeamsExplorerSql), nameof(TeamsExplorerSql.UsagePopulation))
                .By(typeof(TeamsExplorerSql), nameof(TeamsExplorerSql.DevicePopulation))
                .By(typeof(TeamsExplorerSql), nameof(TeamsExplorerSql.PerPersonPopulation))
                .By(typeof(TeamsAdoptionRhythm), nameof(TeamsAdoptionRhythm.WithoutSmallGroups))
                .By(typeof(TeamsLifecycle), nameof(TeamsLifecycle.WithoutSmallGroups))
                .By(typeof(TeamsSmallGroups), nameof(TeamsSmallGroups.WithoutSmallPlatforms))
                .ProvenBy(
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsAdoption_WithoutSeePii_FoldsGroupsOfFewerThanFive_OnScreenAndInTheExport_AndTheCachedSectionKeepsThem)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsAdoption_WithoutSeePii_FoldsGroupsBeyondTheMaximumTop_SoNoneCanBeWorkedOutFromTheTotals)),
                    Test<TeamsExplorerScoringTests>(nameof(TeamsExplorerScoringTests.WithoutSmallGroups_AFoldedRowShortOfPeople_TakesTheSmallestShownGroup)),
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.Adoption_WithoutSeePii_IsReadOverTheBreakdownsPopulation_AndHoldsRhythmLifecycleSegmentsAndPlatformsToFivePeople)),
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.Adoption_ASeePiiReader_IsServedTheSectionAsItWas_AndTheTwoReadersNeverShareACachedSection_InEitherOrder)),
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.Rhythm_WithoutSmallGroups_WithholdsTheDailyMean_WhenThePeriodsActivePeopleAreFew_OrCannotBeRead)),
                    Test<TeamsExplorerOverviewFloorTests>(nameof(TeamsExplorerOverviewFloorTests.WithoutSmallPlatforms_WithholdsAnyMobile_WhenIosOrAndroidIs)),
                    Test<TeamsExplorerPopulationSqlIntegrationTests>(nameof(TeamsExplorerPopulationSqlIntegrationTests.OverTheDirectoryPopulation_EveryUsageFigureLeavesItOut_AndTheOverviewLessTheBreakdownIsNothing)),
                    Test<TeamsExplorerPopulationSqlIntegrationTests>(nameof(TeamsExplorerPopulationSqlIntegrationTests.OverAWiderWindow_TheDirectoryTrends_AddEachPersonsWeekUp_AndLeaveTheDisabledAccountOut)))
                .WithAcceptedResidual(PeopleWithoutActivity)
                .WithAcceptedResidual(Accepted + "counts of people that nest are each floored, but not their differences (G5): active "
                    + "in the month and not the last week; in a breakdown group and not active, which summed over the groups can be "
                    + "the Dormant segment's count; licensed and not in the engagement mix; and, while the platform shares are "
                    + "shown, seen on any device and not on one platform. Each counts people with no activity of some kind.")
                .WithAcceptedResidual(OverlappingPeriods),
            ["TeamsExplorerAPIController.Meetings"] = Floored(
                    "A copy without the named organiser and attendee lists; a week of fewer than 5 attendees withheld with the week "
                    + "of fewest attendees still shown, so the calls and call hours less the weeks shown are never one week's; "
                    + "headline, trend and breakdowns withheld when a nonempty view does not have at least 5 confirmed "
                    + "attendees or the proof could not be read. A zero headline does not qualify independently read "
                    + "breakdowns for publication. Modalities of fewer than 5 people are folded. Every other figure is floored on the "
                    + "different people behind it (#844): both call types together, the shares outside working hours and at the "
                    + "weekend, feedback and failures withheld; sizes, lengths, times of day, ratings, reasons and stages folded "
                    + "into one unnamed row; the hours of the heatmap left out, with those that would give one back; and "
                    + "organiser concentration shown only when the busiest tenth is 5 organisers. Counts that cannot be read "
                    + "withhold every one of them.")
                .By(typeof(TeamsCallWithholding), nameof(TeamsCallWithholding.Kpis))
                .By(typeof(TeamsCallWithholding), nameof(TeamsCallWithholding.Buckets))
                .By(typeof(TeamsCallWithholding), nameof(TeamsCallWithholding.Heatmap))
                .By(typeof(TeamsCallWithholding), nameof(TeamsCallWithholding.Quality))
                .By(typeof(TeamsExplorerSql), nameof(TeamsExplorerSql.CallPeople))
                .By(typeof(TeamsExplorerSql), nameof(TeamsExplorerSql.CallQualityPeople))
                .By(typeof(TeamsMeetings), nameof(TeamsMeetings.WithoutIndividualData))
                .By(typeof(TeamsMeetings), nameof(TeamsMeetings.WithoutSmallGroups))
                .By(typeof(TeamsSmallGroups), nameof(TeamsSmallGroups.WithoutSmallCallWeeks))
                .ProvenBy(
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsMeetings_WithoutSeePii_LoseTheNamedLeaderboards_AndTheCachedSectionKeepsThem)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsMeetings_WithoutSeePii_WithholdAWeekOfFewerThanFiveAttendees_AndFoldRareModalities)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsMeetings_WithoutSmallGroups_WithholdsHeadlineAndBreakdowns_WhenFewerThanFivePeopleAttended)),
                    Test<TeamsExplorerMeetingsFloorTests>(nameof(TeamsExplorerMeetingsFloorTests.Meetings_AFigureOfFewerThanFivePeople_IsWithheld_AndOneOfNobodyIsStillZero)),
                    Test<TeamsExplorerMeetingsFloorTests>(nameof(TeamsExplorerMeetingsFloorTests.Meetings_NoTotalLessTheHoursShown_IsFewerThanFivePeoples)),
                    Test<TeamsExplorerSqlIntegrationTests>(nameof(TeamsExplorerSqlIntegrationTests.CallPeople_CountsTheDifferentPeopleBehindEachFigure_AsTheFiguresAreGrouped)),
                    Test<TeamsExplorerMeetingsFloorTests>(nameof(TeamsExplorerMeetingsFloorTests.Meetings_WithoutSeePii_NoTotalLessTheWeeksShown_IsASingleWithheldWeek)),
                    Test<TeamsExplorerMeetingsFloorTests>(nameof(TeamsExplorerMeetingsFloorTests.Meetings_ASeePiiReader_IsServedEveryWeekAsItWas_AndTheCachedSectionIsNeverTrimmed_InEitherOrder)),
                    Test<TeamsExplorerMeetingsFloorTests>(nameof(TeamsExplorerMeetingsFloorTests.Meetings_HeadlinePrivacyUsesTheWholeAttendeePopulation_NotTheNumberOfCalls)),
                    Test<TeamsExplorerMeetingsFloorTests>(nameof(TeamsExplorerMeetingsFloorTests.Meetings_ZeroHeadlineDoesNotPublishDetailsFromIndependentReads)),
                    Test<TeamsExplorerMeetingsFloorTests>(nameof(TeamsExplorerMeetingsFloorTests.WithoutSmallCallWeeks_WithholdsTheQuietestWeekShown_WheneverAWeekIsWithheld)))
                .WithAcceptedResidual(PeopleWithoutActivity)
                .WithAcceptedResidual(OverlappingPeriods),
            ["TeamsExplorerAPIController.Collaboration"] = Floored(
                    "Teams of fewer than 5 members, and their channels, are left out, with the smallest team (channel) shown that has "
                    + "messages, so the channel messages less the rows shown are never one small team's; reactions of 1-4 people "
                    + "withheld, with the fewest-reactor row of 5 or more when nothing else hidden is 5 people's; rare reactions "
                    + "folded; the tab list withheld. Decided over the export-sized list - read with one row more, the rows beyond "
                    + "it counted as left out - and only then cut to top, so no two tops leave out different rows (#844, P4-1). The "
                    + "reactions in all are withheld when 1-4 people reacted, and the channel messages in all when no team with "
                    + "messages has 5 members (who posts is not stored).")
                .By(typeof(TeamsCollaboration), nameof(TeamsCollaboration.WithoutSmallGroups))
                .By(typeof(TeamsCollaboration), nameof(TeamsCollaboration.WithFirstRows))
                .By(typeof(TeamsSmallGroups), nameof(TeamsSmallGroups.WithoutSmallRowsOfList))
                .By(typeof(TeamsSmallGroups), nameof(TeamsSmallGroups.ReactionsWithheld))
                .By(typeof(TeamsExplorerQuery), nameof(TeamsExplorerQuery.WithListProbe))
                .ProvenBy(
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsCollaboration_WithoutSeePii_LeavesOutTeamsOfFewerThanFive_WithholdsFewReactors_OnScreenAndInTheExports)),
                    Test<TeamsExplorerMembershipHorizonSqlIntegrationTests>(nameof(TeamsExplorerMembershipHorizonSqlIntegrationTests.ATeamWhoseOnlyMembershipSnapshotIsOlderThanTheHorizon_IsWithheldFromAReaderWithoutSeePii)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.TheTenantsMessagesReactionsAndSentiment_OfFewerThanFivePeople_AreWithheld)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.Collaboration_WithoutSeePii_LeavesOutTheSameTeamsWhateverTopIsAsked_AndNoTotalLessTheRowsShownIsASmallTeams)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.Collaboration_WithoutSeePii_ATeamBeyondTheExportSizedList_IsCountedAsLeftOut)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.Collaboration_WithoutSeePii_TheReactionsLessThoseShown_AreNeverAHandfulOfPeoples)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.CollaborationAndConversations_ASeePiiReader_IsServedTheSectionAsItWas_AndTheTwoReadersNeverShareACachedSection_InEitherOrder)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.WithoutSmallRowsOfList_LeavesOutWithTheSmallRows_TheSmallestRowShownThatAddsToTheTotals)))
                .WithAcceptedResidual(TeamsListsApart)
                .WithAcceptedResidual(Accepted + "the counts of teams and channels, and of the people in any team week by week, are of "
                    + "what the directory holds rather than of what anyone did, like the seat count a small view keeps.")
                .WithAcceptedResidual(OverlappingPeriods),
            ["TeamsExplorerAPIController.Conversations"] = Floored(
                    "Key phrases and languages withheld; the sentiment of teams of fewer than 5 members, and of their channels, "
                    + "left out with the smallest row shown, so the weekly messages less the rows shown are never one small team's. "
                    + "Decided over the export-sized list - read with one row more, the rows beyond it counted as left out - and "
                    + "only then cut to top (#844, P4-1). A week's sentiment is withheld when no team scored that week has 5 members "
                    + "(who posts is not stored), and the days scored in all when every such week is.")
                .By(typeof(TeamsConversations), nameof(TeamsConversations.WithoutSmallGroups))
                .By(typeof(TeamsConversations), nameof(TeamsConversations.WithFirstRows))
                .By(typeof(TeamsSmallGroups), nameof(TeamsSmallGroups.WithoutSmallRowsOfList))
                .By(typeof(TeamsExplorerQuery), nameof(TeamsExplorerQuery.WithListProbe))
                .ProvenBy(
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsConversations_WithoutSeePii_WithholdKeyPhrasesAndLanguages_AndTheSentimentOfTeamsOfFewerThanFive)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.TheTenantsMessagesReactionsAndSentiment_OfFewerThanFivePeople_AreWithheld)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.Conversations_WithoutSeePii_LeavesOutTheSameSentimentWhateverTopIsAsked_AndTheWeeksMessagesLessThoseShownAreNeverOneSmallTeams)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.CollaborationAndConversations_ASeePiiReader_IsServedTheSectionAsItWas_AndTheTwoReadersNeverShareACachedSection_InEitherOrder)))
                .WithAcceptedResidual(Accepted + "who posts in a channel is not stored, so a team's messages and sentiment, and a "
                    + "week's, are floored on the team's members: five or more could have posted, not that five did.")
                .WithAcceptedResidual(TeamsListsApart)
                .WithAcceptedResidual(OverlappingPeriods),
            ["TeamsExplorerAPIController.People"] = Floored(
                    "A copy without the champion and dormant lists; departments of fewer than 5 power users folded over every "
                    + "department, read over the Power segment's own population (#844, P4-1), before the cut to top. When the "
                    + "Overview and Adoption tabs withhold that Power segment, or the list could be cut short, the departments' total "
                    + "is withheld too: no combined row, no shares, and the smallest named department left out when needed.")
                .By(typeof(TeamsPeople), nameof(TeamsPeople.WithoutIndividualData))
                .By(typeof(TeamsPeople), nameof(TeamsPeople.WithFirstDepartments))
                .By(typeof(TeamsPeople), nameof(TeamsPeople.PowerSegmentWithheld))
                .By(typeof(TeamsExplorerQuery), nameof(TeamsExplorerQuery.WithEveryGroup))
                .By(typeof(TeamsExplorerSql), nameof(TeamsExplorerSql.JoinedUserPopulation))
                .ProvenBy(
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsPeople_WithoutSeePii_KeepTheDepartmentCounts_AndTheCachedSectionKeepsTheNames)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsAdoptionAndPeople_WithoutSeePii_FoldTheSameGroupsWhateverTopIsAskedFor)),
                    Test<TeamsExplorerScoringTests>(nameof(TeamsExplorerScoringTests.PeopleWithoutIndividualData_FoldsDepartmentsWithFewerThanFivePowerUsers_AndNeverLeavesAHandfulInTheFoldedRow)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.People_WithoutSeePii_FoldsADepartmentBeyondTheMaximumTop_SoThePowerUsersLessTheDepartmentsShownAreNeverItAlone)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.People_ASeePiiReader_IsServedTheDepartmentsAsTheyWere_AndTheTwoReadersNeverShareACachedSection_InEitherOrder)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.People_ADepartmentListCutShort_TreatsWhatLiesBeyondAsLeftOut)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.People_WhenTheOverviewWithholdsThePowerSegment_TheDepartmentsNeverAddUpToIt)),
                    Test<TeamsExplorerPopulationSqlIntegrationTests>(nameof(TeamsExplorerPopulationSqlIntegrationTests.People_OverTheDirectoryPopulation_EveryDepartmentsPowerUsersAddUpToThePowerSegment_AndLeaveTheDisabledAccountOut)))
                .WithAcceptedResidual(OverlappingPeriods),
            ["TeamsExplorerAPIController.Workbook"] = Floored(
                    "The selected tab's workbook uses its own reader projection, including complementary withholding, before any display cut.")
                .By(typeof(TeamsOverview), nameof(TeamsOverview.WithoutSmallGroups))
                .By(typeof(TeamsAdoption), nameof(TeamsAdoption.WithoutSmallGroups))
                .By(typeof(TeamsMeetings), nameof(TeamsMeetings.WithoutIndividualData))
                .By(typeof(TeamsMeetings), nameof(TeamsMeetings.WithoutSmallGroups))
                .By(typeof(TeamsCollaboration), nameof(TeamsCollaboration.WithoutSmallGroups))
                .By(typeof(TeamsConversations), nameof(TeamsConversations.WithoutSmallGroups))
                .By(typeof(TeamsPeople), nameof(TeamsPeople.WithoutIndividualData))
                .ProvenBy(
                    Test<TeamsExplorerWorkbookTests>(nameof(TeamsExplorerWorkbookTests.Workbook_WithoutSeePii_OmitsNamesSmallRowsAndComplements_AndNeverRestoresTotals)),
                    Test<TeamsExplorerWorkbookTests>(nameof(TeamsExplorerWorkbookTests.Workbook_UsesTheDisplayedScopeGroupingAndCache_AndFoldsSmallGroupsBeforeTop)))
                .WithAcceptedResidual(TeamsListsApart)
                .WithAcceptedResidual(OverlappingPeriods),
            ["TeamsExplorerAPIController.Export"] = Floored(
                    "The adoption, teams and channels files carry the same folded and floored rows as the page: the teams and "
                    + "channels files are floored over the export-sized list read with one row more, then cut to top.")
                .By(typeof(TeamsAdoption), nameof(TeamsAdoption.WithoutSmallGroups))
                .By(typeof(TeamsCollaboration), nameof(TeamsCollaboration.WithoutSmallGroups))
                .By(typeof(TeamsCollaboration), nameof(TeamsCollaboration.WithFirstRows))
                .By(typeof(TeamsExplorerQuery), nameof(TeamsExplorerQuery.WithListProbe))
                .ProvenBy(
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsAdoption_WithoutSeePii_FoldsGroupsOfFewerThanFive_OnScreenAndInTheExport_AndTheCachedSectionKeepsThem)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsCollaboration_WithoutSeePii_LeavesOutTeamsOfFewerThanFive_WithholdsFewReactors_OnScreenAndInTheExports)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.Collaboration_WithoutSeePii_LeavesOutTheSameTeamsWhateverTopIsAsked_AndNoTotalLessTheRowsShownIsASmallTeams)),
                    Test<TeamsExplorerListFloorTests>(nameof(TeamsExplorerListFloorTests.Collaboration_WithoutSeePii_ATeamBeyondTheExportSizedList_IsCountedAsLeftOut)))
                .Refusing("section people, section dormant",
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.TeamsExplorerExport_OnlyThePeopleSectionsNeedSeePii)),
                    Test<PortalPermissionTests>(nameof(PortalPermissionTests.EveryRestrictedEndpoint_RefusesASignedInUserWithoutThePermission))),

            // WebActivityAPIController: the cache holds the complete section, and a reader without See PII is sent a trimmed copy
            // of it (#844, G2). Every list is floored on the distinct people behind each row, over the first rows it can hold
            // (WebActivityQuery.MaximumTop, fetched with one row more to tell a list cut at that cap) and then cut to the rows
            // asked for; only the search terms are withheld. How many rows a list left out is counted over that whole floored
            // list, the same whatever top is asked for (#844, the final review of #881). The figures over the reader's whole
            // scope - the headlines, weeks, days, hours and visit depth - are floored on WebActivityPeopleCounts, the people
            // behind each, counted by one more query only for a reader without See PII.
            ["WebActivityAPIController.Availability"] = NoGroupedFigures(
                "Whether the tracker is collecting, when it last saw a page view, and whether search and click tracking are in use."),
            ["WebActivityAPIController.Overview"] = Floored(
                    "Nothing is shown when 1-4 people are behind the tab. Weeks, visit-depth bands and heatmap hours of 1-4 people "
                    + "are left out, each with the smallest shown beside it - the same weeks on every tab - and so are the bounce rate, "
                    + "the weekly one-page visits and the new and returning visitors when one of them is about 1-4 people or would "
                    + "give one that is. "
                    + "Sites visited by fewer than 5 people are left out of the busiest sites, and engagement segments of fewer than 5 "
                    + "people out of the segment mix, each with the smallest one shown, so none can be worked out from the page-view "
                    + "or visitor total. The sites are floored over the first 500 sites the list can hold - any site past them "
                    + "counting as one left out - and then cut to the rows shown, so the rows left out never depend on how many were "
                    + "asked for."
                    + " How many rows each list left out is counted over the whole list, the same whatever rows are asked for.")
                .By(typeof(WebActivityOverview), nameof(WebActivityOverview.WithoutSmallGroups))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.OverviewPeople))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRows))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRowsWithinCap))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.FirstRows))
                .By(typeof(WebActivityQuery), nameof(WebActivityQuery.ForFloor))
                .ProvenBy(
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.PagesVisitsAndOverview_WithoutSeePii_LeaveOutPagesAndSitesOfFewerThanFivePeople_WithTheSmallestShown)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_IsTheFirstRowsOfOneFlooredList_SoAShortAnswerNeverShowsARowALongerOneLeavesOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryLeftOutCount_WithoutSeePii_IsTheWholeListsWhateverTopIsAskedFor_SoNoneSaysWhereARowIsLeftOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_WithOneSmallRowPastTheCap_LeavesOutItsSmallestShownToo)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WithoutSmallRowsWithinCap_TakesNoRowWhenNoneLiesPastTheCap_AndNoSecondRowWhenOneIsLeftOutAlready)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WithoutSmallRows_LeavesOutTheSmallestShownRowWithTheSmallOnes_ChosenByPeopleThenName_SoNoRowCanBeWorkedOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.TheWholeScopesFigures_WithoutSeePii_AreWithheldWhenOneToFourPeopleAreBehindThem)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.PeopleWhoCouldNotBeCounted_WithoutSeePii_AreTreatedAsTooFew)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WeeksOfFewerThanFivePeople_AreWithheldWithTheSmallestShown_TheSameWeeksOnEveryTab)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.VisitDepth_WithoutSeePii_LeavesOutTooFewPeople_AndTheBounceRateWithTheOnePageBand)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.OverviewCellsAndNewAndReturningVisitors_WithoutSeePii_LeaveOutTooFewPeople)),
                    Test<WebActivitySqlIntegrationTests>(nameof(WebActivitySqlIntegrationTests.PeopleBehindEachFigure_AreCountedOnce_WhereTheirVisitStartedAndTheirPagesWereViewed)))
                .WithAcceptedResidual(WebActivityFinerFigures)
                .WithAcceptedResidual(OverlappingPeriods),
            ["WebActivityAPIController.Visits"] = Floored(
                    "Nothing is shown when 1-4 people are behind the tab. Weeks, days, periods of the day and hours of 1-4 people are "
                    + "left out, each with the smallest shown beside it, and so are the earliest or latest hour when it is one of them "
                    + "and the visits out of hours when 1-4 people made them. "
                    + "Sites, pages, devices and browsers of fewer than 5 visitors are left out, each list with its smallest row shown, "
                    + "floored over the first 500 rows it can hold - any row past them counting as one left out - and then cut to the "
                    + "rows asked for; a site the list leaves out is folded into '(other sites)' over time - matched by the site's id, "
                    + "so another site with the same title is folded too. A page's visits are its unique page views, which the Pages "
                    + "tab does not send this reader, so they are shown only here."
                    + " How many rows each list left out is counted over the whole list, the same whatever rows are asked for.")
                .By(typeof(WebActivityVisits), nameof(WebActivityVisits.WithoutSmallGroups))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.VisitsPeople))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRows))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRowsWithinCap))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.FirstRows))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithSeriesFolded))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithSeriesFoldedByKey))
                .By(typeof(WebActivityQuery), nameof(WebActivityQuery.ForFloor))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.VisitsByPage))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.SiteOverTime))
                .ProvenBy(
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.PagesVisitsAndOverview_WithoutSeePii_LeaveOutPagesAndSitesOfFewerThanFivePeople_WithTheSmallestShown)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_IsTheFirstRowsOfOneFlooredList_SoAShortAnswerNeverShowsARowALongerOneLeavesOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryLeftOutCount_WithoutSeePii_IsTheWholeListsWhateverTopIsAskedFor_SoNoneSaysWhereARowIsLeftOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_WithOneSmallRowPastTheCap_LeavesOutItsSmallestShownToo)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.UniquePageViews_WithoutSeePii_AreLeftOffThePagesTab_SoAPageTheVisitsTabLeavesOutCannotBeReadThere)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.SiteOverTime_WithoutSeePii_IsFoldedBySite_NotByATitleTwoSitesShare)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WithoutSmallRows_LeavesOutTheSmallestShownRowWithTheSmallOnes_ChosenByPeopleThenName_SoNoRowCanBeWorkedOut)),
                    Test<WebActivitySqlIntegrationTests>(nameof(WebActivitySqlIntegrationTests.EveryPageAndPathList_CountsEachPersonOnce_AndAPageViewWithNoVisitAddsNoOne)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.TheWholeScopesFigures_WithoutSeePii_AreWithheldWhenOneToFourPeopleAreBehindThem)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WeeksOfFewerThanFivePeople_AreWithheldWithTheSmallestShown_TheSameWeeksOnEveryTab)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.VisitsByDayPeriodAndHour_WithoutSeePii_LeaveOutTooFewPeople_AndTheHeadlineFiguresThatRepeatThem)),
                    Test<WebActivitySqlIntegrationTests>(nameof(WebActivitySqlIntegrationTests.PeopleBehindEachFigure_AreCountedOnce_WhereTheirVisitStartedAndTheirPagesWereViewed)))
                .WithAcceptedResidual(WebActivityFinerFigures)
                .WithAcceptedResidual(OverlappingPeriods)
                .WithAcceptedResidual(Accepted + "a site with one page carries that page's visits, so a page the visits by page "
                    + "leave out as their smallest shown can be read from its site's row, which the sites list floors on its own.")
                .WithAcceptedResidual(Accepted + "the Pages tab's sites carry each site's visits too, ranked by page views where "
                    + "these are ranked by visits. With more than 500 sites the two lists can hold different sites and pick their "
                    + "smallest shown apart, so a site one leaves out can be shown with its visits by the other."),
            ["WebActivityAPIController.Pages"] = Floored(
                    "Nothing is shown when 1-4 people are behind the tab. Over time, the weeks every tab leaves out are left out here "
                    + "too, and a period of the day that has 1-4 people in some week is folded into '(other times of day)' in every "
                    + "week, with the smallest shown when that band would itself be 1-4 people's. "
                    + "Top, slowest and quiet pages and sites of fewer than 5 people are left out, each list with its smallest row shown, "
                    + "floored over the first 500 rows it can hold - any row past them counting as one left out - and then cut to the "
                    + "rows asked for, so the page views less the rows shown are never one small page's. A quiet page has at most three "
                    + "page views, so every quiet page is left out. The most viewed, slowest and quiet pages share each page's page "
                    + "views, so they leave out one combined set of pages. No page carries a figure counted in visits: its unique page "
                    + "views are the Visits tab's visits by page, and its entries, exits and bounces the Journeys tab's, each floored "
                    + "on its own tab."
                    + " How many rows each list left out is counted over the whole list, the same whatever rows are asked for.")
                .By(typeof(WebActivityPages), nameof(WebActivityPages.WithoutSmallGroups))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.PagesPeople))
                .By(typeof(WebActivityPageRow), nameof(WebActivityPageRow.VisitFiguresWithheld))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRows))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRowsWithinCap))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.FirstRows))
                .By(typeof(WebActivityQuery), nameof(WebActivityQuery.ForFloor))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.PageStats))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.SlowestPages))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.QuietPages))
                .ProvenBy(
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.PagesVisitsAndOverview_WithoutSeePii_LeaveOutPagesAndSitesOfFewerThanFivePeople_WithTheSmallestShown)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_IsTheFirstRowsOfOneFlooredList_SoAShortAnswerNeverShowsARowALongerOneLeavesOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryLeftOutCount_WithoutSeePii_IsTheWholeListsWhateverTopIsAskedFor_SoNoneSaysWhereARowIsLeftOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_WithOneSmallRowPastTheCap_LeavesOutItsSmallestShownToo)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EntryExitAndBouncePages_WithoutSeePii_LeaveOutOneCombinedSetOfPages_SoNoPageIsShownWhereAnotherListHidesIt)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.MostViewedSlowestAndQuietPages_WithoutSeePii_LeaveOutOneCombinedSetOfPages_SoNoPageIsShownWhereAnotherListHidesIt)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.UniquePageViews_WithoutSeePii_AreLeftOffThePagesTab_SoAPageTheVisitsTabLeavesOutCannotBeReadThere)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WithoutSmallGroups_ReturnsACopy_AndLeavesTheCachedSectionAsItWasBuilt)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.SeePii_IsSentEveryPageAndPathListAsBuilt_AndNeverAPeopleCount)),
                    Test<WebActivitySqlIntegrationTests>(nameof(WebActivitySqlIntegrationTests.EveryPageAndPathList_CountsEachPersonOnce_AndAPageViewWithNoVisitAddsNoOne)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.TheWholeScopesFigures_WithoutSeePii_AreWithheldWhenOneToFourPeopleAreBehindThem)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.PeopleWhoCouldNotBeCounted_WithoutSeePii_AreTreatedAsTooFew)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WeeksOfFewerThanFivePeople_AreWithheldWithTheSmallestShown_TheSameWeeksOnEveryTab)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.PeriodsOverTime_WithoutSeePii_FoldsPeriodsOfTooFewPeople_UntilTheBandIsNeverAFewPeoples)),
                    Test<WebActivitySqlIntegrationTests>(nameof(WebActivitySqlIntegrationTests.PeopleBehindEachFigure_AreCountedOnce_WhereTheirVisitStartedAndTheirPagesWereViewed)))
                .WithAcceptedResidual(WebActivityFinerFigures)
                .WithAcceptedResidual(OverlappingPeriods)
                .WithAcceptedResidual(Accepted + "a row is floored on its own people, but a figure inside a shown row can describe "
                    + "fewer than 5 of them - a page's average time on page and load time are over the page views that reported one.")
                .WithAcceptedResidual(Accepted + "a site with one page carries that page's page views (here and on the Overview), "
                    + "so a page the page lists leave out as their smallest shown can be read from its site's row, which the sites "
                    + "list floors on its own.")
                .WithAcceptedResidual(Accepted + "the sites here carry each site's visits, which the Visits tab ranks by visits "
                    + "where this list ranks by page views. With more than 500 sites the two lists can hold different sites and pick "
                    + "their smallest shown apart, so a site one leaves out can be shown with its visits by the other."),
            ["WebActivityAPIController.Journeys"] = Floored(
                    "Nothing is shown when 1-4 people are behind the tab. Visit-depth bands of 1-4 people are left out with the "
                    + "smallest shown, the bounces and bounce rate with the one-page band, and the clicks when no clicked element is "
                    + "known to have 5 people. "
                    + "Entry, exit and bounce pages, flows and clicked elements of fewer than 5 people are left out, each list with its "
                    + "smallest row shown, floored over the first 500 rows it can hold - any row past them counting as one left out - "
                    + "and then cut to the rows asked for, so the visits, bounces and clicks less the rows shown are never one small "
                    + "row's. The entry, exit and bounce pages, which share each page's entries, exits and bounces, leave out one "
                    + "combined set of pages, and no flow that starts or ends on one is shown; a step of fewer than 5 people is left "
                    + "out with the smallest step out of the same page, whose share it is of, and that smallest step goes too when the "
                    + "page's steps go on past the list."
                    + " How many rows each list left out is counted over the whole list, the same whatever rows are asked for.")
                .By(typeof(WebActivityJourneys), nameof(WebActivityJourneys.WithoutSmallGroups))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.JourneysPeople))
                .By(typeof(WebActivityJourneys), nameof(WebActivityJourneys.StepsGoOnPastTheList))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRows))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRowsWithinCap))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRowsInEachGroup))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.FirstRows))
                .By(typeof(WebActivityQuery), nameof(WebActivityQuery.ForFloor))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.Transitions))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.StartEndFlows))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.ClickedElements))
                .ProvenBy(
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.Journeys_WithoutSeePii_LeaveOutSmallRows_WithTheSmallestShown_AndASmallStepWithTheSmallestStepOutOfItsPage)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EntryExitAndBouncePages_WithoutSeePii_LeaveOutOneCombinedSetOfPages_SoNoPageIsShownWhereAnotherListHidesIt)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_IsTheFirstRowsOfOneFlooredList_SoAShortAnswerNeverShowsARowALongerOneLeavesOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryLeftOutCount_WithoutSeePii_IsTheWholeListsWhateverTopIsAskedFor_SoNoneSaysWhereARowIsLeftOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_WithOneSmallRowPastTheCap_LeavesOutItsSmallestShownToo)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.StepsOutOfAPage_LoseTheirSmallestShownOnlyWhenThatPagesStepsGoOnPastTheCap)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WithoutSmallRowsInEachGroup_LeavesOutTheSmallestShownRowOfTheSmallRowsOwnGroup_AndKeepsTheOrder)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.SeePii_IsSentEveryPageAndPathListAsBuilt_AndNeverAPeopleCount)),
                    Test<WebActivitySqlIntegrationTests>(nameof(WebActivitySqlIntegrationTests.EveryPageAndPathList_CountsEachPersonOnce_AndAPageViewWithNoVisitAddsNoOne)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.TheWholeScopesFigures_WithoutSeePii_AreWithheldWhenOneToFourPeopleAreBehindThem)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.VisitDepth_WithoutSeePii_LeavesOutTooFewPeople_AndTheBounceRateWithTheOnePageBand)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.SearchWeeksDaysAndPeriods_AndClicks_WithoutSeePii_LeaveOutTooFewPeople)),
                    Test<WebActivitySqlIntegrationTests>(nameof(WebActivitySqlIntegrationTests.PeopleBehindEachFigure_AreCountedOnce_WhereTheirVisitStartedAndTheirPagesWereViewed)))
                .WithAcceptedResidual(WebActivityFinerFigures)
                .WithAcceptedResidual(OverlappingPeriods)
                .WithAcceptedResidual(Accepted + "the flows are floored against all paired visits, not against each start or end page: "
                    + "an entry page's entries less its flows shown can be a small flow's visits, without naming where it ended.")
                .WithAcceptedResidual(Accepted + "a row is floored on its own people, but a figure inside a shown row can describe "
                    + "fewer than 5 of them - an entry or exit page's bounces (its single-page visits), a flow's single-page visits "
                    + "and average pages, and the average time on page (over the page views that reported one)."),
            ["WebActivityAPIController.Geography"] = Floored(
                    "Nothing is shown when 1-4 people are behind the tab, and the weeks every tab leaves out are left out here too. "
                    + "Countries, provinces and cities fewer than 5 people visited from are left out, each list with its smallest place "
                    + "shown, floored over the first 500 places it can hold - any place past them counting as one left out - and then "
                    + "cut to the rows asked for, so no place can be worked out from the located page views; a country the list "
                    + "leaves out is folded into '(other countries)' over time."
                    + " How many rows each list left out is counted over the whole list, the same whatever rows are asked for.")
                .By(typeof(WebActivityGeography), nameof(WebActivityGeography.WithoutSmallGroups))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.WeeklyPeople))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRows))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRowsWithinCap))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.FirstRows))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithSeriesFolded))
                .By(typeof(WebActivityQuery), nameof(WebActivityQuery.ForFloor))
                .ProvenBy(
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.Geography_WithoutSeePii_LeavesOutPlacesOfFewerThanFiveVisitors_AndWhatIsLeftOutIsNeverOneSmallPlace)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_IsTheFirstRowsOfOneFlooredList_SoAShortAnswerNeverShowsARowALongerOneLeavesOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryLeftOutCount_WithoutSeePii_IsTheWholeListsWhateverTopIsAskedFor_SoNoneSaysWhereARowIsLeftOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_WithOneSmallRowPastTheCap_LeavesOutItsSmallestShownToo)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WithoutSmallRows_LeavesOutTheSmallestShownRowWithTheSmallOnes_ChosenByPeopleThenName_SoNoRowCanBeWorkedOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.TheWholeScopesFigures_WithoutSeePii_AreWithheldWhenOneToFourPeopleAreBehindThem)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WeeksOfFewerThanFivePeople_AreWithheldWithTheSmallestShown_TheSameWeeksOnEveryTab)))
                .WithAcceptedResidual(WebActivityFinerFigures)
                .WithAcceptedResidual(OverlappingPeriods)
                .WithAcceptedResidual(Accepted + "a country or province with one city carries that city's figures, so a city the "
                    + "cities list leaves out as its smallest shown can be read from its country's or province's row, which those lists "
                    + "floor on their own."),
            ["WebActivityAPIController.Search"] = Floored(
                    "Nothing is shown when 1-4 people searched. Weeks, days and periods of the day 1-4 people searched in are left out, "
                    + "each with the smallest shown beside it. "
                    + "Search terms and dead-end terms are withheld, as Teams key phrases are: they are text people typed. Searches by "
                    + "site count no people and are withheld too.")
                .By(typeof(WebActivitySearch), nameof(WebActivitySearch.WithoutSmallGroups))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.SearchPeople))
                .ProvenBy(
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.Search_WithoutSeePii_WithholdsEveryTermAndTheSitesSearched_AndSeePiiStillReadsThem)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WithoutSmallGroups_ReturnsACopy_AndLeavesTheCachedSectionAsItWasBuilt)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.TheWholeScopesFigures_WithoutSeePii_AreWithheldWhenOneToFourPeopleAreBehindThem)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.SearchWeeksDaysAndPeriods_AndClicks_WithoutSeePii_LeaveOutTooFewPeople)),
                    Test<WebActivitySqlIntegrationTests>(nameof(WebActivitySqlIntegrationTests.PeopleBehindEachFigure_AreCountedOnce_WhereTheirVisitStartedAndTheirPagesWereViewed)))
                .WithAcceptedResidual(WebActivityFinerFigures)
                .WithAcceptedResidual(OverlappingPeriods),
            ["WebActivityAPIController.Technology"] = Floored(
                    "Nothing is shown when 1-4 people are behind the tab, and the weeks every tab leaves out are left out here too. "
                    + "Browsers, operating systems, devices and the browser x device x operating system x city detail are left out below "
                    + "5 visitors, each list with its smallest row shown, floored over the first 500 rows it can hold - any row past "
                    + "them counting as one left out - and then cut to the rows asked for; a device the list leaves out is folded into "
                    + "'(other devices)' over time. The detail names only the cities Geography shows for the same window and scope, so "
                    + "a city Geography leaves out cannot be taken back out of its remainder."
                    + " How many rows each list left out is counted over the whole list, the same whatever rows are asked for.")
                .By(typeof(WebActivityTechnology), nameof(WebActivityTechnology.WithoutSmallGroups))
                .By(typeof(WebActivitySql), nameof(WebActivitySql.WeeklyPeople))
                .By(typeof(WebActivityGeography), nameof(WebActivityGeography.CityNamesShownWithoutSeePii))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRows))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithoutSmallRowsWithinCap))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.FirstRows))
                .By(typeof(WebActivitySmallGroups), nameof(WebActivitySmallGroups.WithSeriesFolded))
                .By(typeof(WebActivityQuery), nameof(WebActivityQuery.ForFloor))
                .ProvenBy(
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.Technology_WithoutSeePii_LeavesOutDetailRowsAndPlatformsOfFewerThanFiveVisitors)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.Technology_WithoutSeePii_NamesOnlyCitiesGeographyShows_OnScreenAndInTheExport)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_IsTheFirstRowsOfOneFlooredList_SoAShortAnswerNeverShowsARowALongerOneLeavesOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryLeftOutCount_WithoutSeePii_IsTheWholeListsWhateverTopIsAskedFor_SoNoneSaysWhereARowIsLeftOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_WithOneSmallRowPastTheCap_LeavesOutItsSmallestShownToo)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WithoutSmallRows_LeavesOutTheSmallestShownRowWithTheSmallOnes_ChosenByPeopleThenName_SoNoRowCanBeWorkedOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.TheWholeScopesFigures_WithoutSeePii_AreWithheldWhenOneToFourPeopleAreBehindThem)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.WeeksOfFewerThanFivePeople_AreWithheldWithTheSmallestShown_TheSameWeeksOnEveryTab)))
                .WithAcceptedResidual(WebActivityFinerFigures)
                .WithAcceptedResidual(OverlappingPeriods)
                .WithAcceptedResidual(Accepted + "a row is floored on its own people, but a figure inside a shown row can describe "
                    + "fewer than 5 of them - a platform's or detail row's average load time and time on page are over the page views "
                    + "that reported one.")
                .WithAcceptedResidual(Accepted + "a browser, device or operating system seen in one detail combination carries "
                    + "that combination's figures, so a detail row the detail leaves out as its smallest shown can be read from the "
                    + "platform's row, which its own list floors apart."),
            ["WebActivityAPIController.Export"] = Floored(
                    "Every file carries its screen's floored rows - pages, quiet and slow pages, entry and exit pages, steps, flows "
                    + "and the technology detail, which names only the cities Geography shows - from the same section, floored the same "
                    + "way and cut to the rows asked for, and cached apart from a See PII reader's file. The page files carry no figure "
                    + "counted in visits: no unique page views, entries, exits or bounces. The search terms are refused, and so is a "
                    + "file of a screen that shows nothing because 1-4 people are behind it.")
                .By(typeof(WebActivityPages), nameof(WebActivityPages.WithoutSmallGroups))
                .By(typeof(WebActivityJourneys), nameof(WebActivityJourneys.WithoutSmallGroups))
                .By(typeof(WebActivityTechnology), nameof(WebActivityTechnology.WithoutSmallGroups))
                .By(typeof(WebActivityGeography), nameof(WebActivityGeography.CityNamesShownWithoutSeePii))
                .By(typeof(WebActivityExports), nameof(WebActivityExports.PageColumns))
                .By(typeof(WebActivityExports), nameof(WebActivityExports.PageTrafficColumns))
                .By(typeof(WebActivityQuery), nameof(WebActivityQuery.ForFloor))
                .ProvenBy(
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.Export_WithoutSeePii_EveryFileCarriesItsScreensFlooredRows_AndOnlyTheSearchTermsAreRefused)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.Export_ASeePiiReadersFile_IsNeverServedToTheNextReaderWithoutSeePii)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_IsTheFirstRowsOfOneFlooredList_SoAShortAnswerNeverShowsARowALongerOneLeavesOut)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.EveryFlooredList_WithoutSeePii_WithOneSmallRowPastTheCap_LeavesOutItsSmallestShownToo)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.MostViewedSlowestAndQuietPages_WithoutSeePii_LeaveOutOneCombinedSetOfPages_SoNoPageIsShownWhereAnotherListHidesIt)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.UniquePageViews_WithoutSeePii_AreLeftOffThePagesTab_SoAPageTheVisitsTabLeavesOutCannotBeReadThere)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.Technology_WithoutSeePii_NamesOnlyCitiesGeographyShows_OnScreenAndInTheExport)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.TheWholeScopesFigures_WithoutSeePii_AreWithheldWhenOneToFourPeopleAreBehindThem)),
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.PeopleWhoCouldNotBeCounted_WithoutSeePii_AreTreatedAsTooFew)))
                .Refusing("section search-terms",
                    Test<WebActivityPrivacyFloorTests>(nameof(WebActivityPrivacyFloorTests.Export_WithoutSeePii_EveryFileCarriesItsScreensFlooredRows_AndOnlyTheSearchTermsAreRefused)))
                .WithAcceptedResidual(Accepted + "a file repeats its screen's accepted figures.")
                .WithAcceptedResidual(OverlappingPeriods),
        };

        #region The checks

        [TestMethod]
        public void EveryActionAReaderWithoutSeePiiCanCall_IsClassifiedForThePrivacyFloor()
        {
            var actions = PortalPermissionTests.WebApiActions()
                .ToDictionary(a => a.Key, a => PortalPermissionTests.Classify(a.Controller, a.Method), StringComparer.Ordinal);
            var callable = new HashSet<string>(actions.Where(a => ReaderWithoutSeePiiCanCall(a.Value)).Select(a => a.Key), StringComparer.Ordinal);
            var problems = new List<string>();

            var unclassified = callable.Except(Registry.Keys).OrderBy(k => k, StringComparer.Ordinal).ToList();
            if (unclassified.Count > 0)
            {
                problems.Add("Web API action(s) that a reader without See PII can call, with no privacy-floor classification. Read what "
                    + "each one serves, then add it to PortalPrivacyFloorTests.Registry as NoGroupedFigures, as Floored - naming the "
                    + "code that applies the floor and the test that proves it - or as a KnownGap for the maintainer: "
                    + string.Join(", ", unclassified));
            }

            var gone = Registry.Keys.Where(k => !actions.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            if (gone.Count > 0)
            {
                problems.Add("PortalPrivacyFloorTests.Registry lists action(s) that no longer exist: " + string.Join(", ", gone));
            }

            var restricted = Registry.Keys.Where(k => actions.ContainsKey(k) && !callable.Contains(k))
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => k + " (" + actions[k] + ")")
                .ToList();
            if (restricted.Count > 0)
            {
                problems.Add("PortalPrivacyFloorTests.Registry lists action(s) a reader without See PII can no longer call. Remove them: "
                    + string.Join(", ", restricted));
            }

            Assert.AreEqual(0, problems.Count, string.Join(Environment.NewLine, problems));
            Console.WriteLine(Summary());
        }

        [TestMethod]
        public void EveryFloorAndRefusal_NamesCodeThatExists_AndATestThatProvesIt()
        {
            var problems = new List<string>();
            foreach (var entry in Registry.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                var key = entry.Key;
                var decision = entry.Value;

                if (string.IsNullOrWhiteSpace(decision.Reason)) problems.Add(key + ": says nothing about what it serves.");

                if (decision.Kind == FloorClass.Floored)
                {
                    if (decision.FlooredBy.Count == 0) problems.Add(key + ": floored, but names no code that applies the floor.");
                    if (decision.Proofs.Count == 0) problems.Add(key + ": floored, but names no test that proves it.");
                }
                else
                {
                    if (decision.FlooredBy.Count > 0) problems.Add(key + ": names code that applies a floor, so classify it as Floored.");
                    if (decision.KnownGaps.Count > 0) problems.Add(key + ": a gap beside a floor belongs on a Floored entry.");
                    if (decision.AcceptedResiduals.Count > 0) problems.Add(key + ": a residual beside a floor belongs on a Floored entry.");
                }

                foreach (var residual in decision.AcceptedResiduals.Where(r => !AcceptedBy.IsMatch(r)))
                {
                    problems.Add(key + ": an accepted residual says who accepted it and when: " + residual);
                }

                foreach (var (type, member) in decision.FlooredBy)
                {
                    if (!HasMember(type, member)) problems.Add(key + ": " + type.Name + "." + member + ", named as applying the floor, does not exist.");
                }

                foreach (var refusal in decision.Refusals)
                {
                    if (string.IsNullOrWhiteSpace(refusal.Parameters)) problems.Add(key + ": a refusal names no parameter.");
                    if (refusal.ProvenBy.Count == 0) problems.Add(key + ": the refusal of " + refusal.Parameters + " names no test that proves it.");
                }

                foreach (var test in decision.Proofs.Concat(decision.Refusals.SelectMany(r => r.ProvenBy)))
                {
                    var problem = WhyItProvesNothing(test);
                    if (problem != null) problems.Add(key + ": " + test + " " + problem);
                }
            }

            Assert.AreEqual(0, problems.Count, string.Join(Environment.NewLine, problems));
        }

        private static bool ReaderWithoutSeePiiCanCall(string whoMayCall) =>
            whoMayCall == PortalPermissionTests.Any || whoMayCall == PortalPermissionTests.Public
            || whoMayCall == PortalPermissionTests.ConversationContent;

        private static bool HasMember(Type type, string name) =>
            type.GetMember(name, MemberTypes.Method | MemberTypes.Field | MemberTypes.Property,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Length > 0;

        /// <summary>Null when the test can prove something: a <c>[TestMethod]</c> of a <c>[TestClass]</c>, neither ignored.</summary>
        private static string WhyItProvesNothing(TestRef test)
        {
            var methods = test.TestClass.GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(m => m.Name == test.Method).ToList();
            if (methods.Count == 0) return "does not exist.";
            if (test.TestClass.GetCustomAttribute<TestClassAttribute>() == null) return "is not in a [TestClass].";
            if (test.TestClass.GetCustomAttribute<IgnoreAttribute>() != null) return "is in an [Ignore]d class.";
            if (!methods.Any(m => m.GetCustomAttribute<TestMethodAttribute>() != null)) return "is not a [TestMethod].";
            if (methods.Any(m => m.GetCustomAttribute<IgnoreAttribute>() != null)) return "is [Ignore]d.";
            return null;
        }

        /// <summary>The classification, every known gap and every accepted residual, for the test output.</summary>
        private static string Summary()
        {
            var text = new StringBuilder();
            text.AppendLine("Privacy floor: " + Registry.Count + " Web API actions a reader without See PII can call.");
            foreach (var kind in Enum.GetValues(typeof(FloorClass)).Cast<FloorClass>())
            {
                text.AppendLine("  " + kind + ": " + Registry.Count(e => e.Value.Kind == kind));
            }

            text.AppendLine("Known gaps, not decided: grouped figures served without a floor.");
            foreach (var entry in Registry.Where(e => e.Value.Kind == FloorClass.KnownGap).OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                text.AppendLine("  " + entry.Key + ": " + entry.Value.Reason);
            }

            text.AppendLine("Known gaps beside a floor, not decided.");
            AppendBesideAFloor(text, d => d.KnownGaps);
            text.AppendLine("Accepted residuals beside a floor.");
            AppendBesideAFloor(text, d => d.AcceptedResiduals);
            return text.ToString();
        }

        private static void AppendBesideAFloor(StringBuilder text, Func<FloorDecision, IEnumerable<string>> notes)
        {
            var byNote = Registry
                .SelectMany(e => notes(e.Value).Select(note => (Note: note, Action: e.Key)))
                .GroupBy(g => g.Note, StringComparer.Ordinal)
                .OrderBy(g => g.Min(x => x.Action), StringComparer.Ordinal);
            foreach (var note in byNote)
            {
                text.AppendLine("  " + note.Key);
                text.AppendLine("    " + string.Join(", ", note.Select(x => x.Action).OrderBy(a => a, StringComparer.Ordinal)));
            }
        }

        #endregion

        #region The registry's vocabulary

        private enum FloorClass
        {
            /// <summary>Status, settings, names, or figures with no person behind them: no figure about a group of people.</summary>
            NoGroupedFigures,

            /// <summary>Grouped figures, floored for a reader without See PII by the named code, as the named tests prove.</summary>
            Floored,

            /// <summary>Grouped figures served without a floor: reported, not failed.</summary>
            KnownGap,
        }

        private static FloorDecision NoGroupedFigures(string why) => new FloorDecision(FloorClass.NoGroupedFigures, why);

        private static FloorDecision Floored(string how) => new FloorDecision(FloorClass.Floored, how);

        private static FloorDecision KnownGap(string exposed) => new FloorDecision(FloorClass.KnownGap, exposed);

        private static TestRef Test<TTestClass>(string method) => new TestRef(typeof(TTestClass), method);

        /// <summary>
        /// A reader without See PII is refused a scope of the administrator's filter that leaves them 1-4 people, so a total over
        /// their whole scope is never a handful of people's.
        /// </summary>
        private static TestRef ScopeIsNeverAHandful() =>
            Test<GlobalFilterWebTests>(nameof(GlobalFilterWebTests.ReaderWithoutSeePii_IsRefusedAScopeOfAHandfulOfPeople_ButNotOneOfNobody));

        private sealed class TestRef
        {
            internal TestRef(Type testClass, string method)
            {
                TestClass = testClass;
                Method = method;
            }

            internal Type TestClass { get; }

            internal string Method { get; }

            public override string ToString() => TestClass.Name + "." + Method;
        }

        private sealed class Refusal
        {
            internal Refusal(string parameters, IReadOnlyList<TestRef> provenBy)
            {
                Parameters = parameters;
                ProvenBy = provenBy;
            }

            /// <summary>The narrowing parameters refused without See PII.</summary>
            internal string Parameters { get; }

            internal IReadOnlyList<TestRef> ProvenBy { get; }
        }

        private sealed class FloorDecision
        {
            internal FloorDecision(FloorClass kind, string reason)
            {
                Kind = kind;
                Reason = reason;
            }

            internal FloorClass Kind { get; }

            /// <summary>What the action serves, and how the floor holds - or, for a known gap, what is exposed.</summary>
            internal string Reason { get; }

            internal List<(Type Type, string Member)> FlooredBy { get; } = new List<(Type Type, string Member)>();

            internal List<TestRef> Proofs { get; } = new List<TestRef>();

            internal List<Refusal> Refusals { get; } = new List<Refusal>();

            /// <summary>What a floored action still serves without a floor, and nobody has decided on.</summary>
            internal List<string> KnownGaps { get; } = new List<string>();

            /// <summary>What a floored action's figures can still say about a few people, kept by decision.</summary>
            internal List<string> AcceptedResiduals { get; } = new List<string>();

            /// <summary>The code that applies the floor: a method, or the field holding the SQL that does.</summary>
            internal FloorDecision By(Type type, string member)
            {
                FlooredBy.Add((type, member));
                return this;
            }

            internal FloorDecision ProvenBy(params TestRef[] tests)
            {
                Proofs.AddRange(tests);
                return this;
            }

            internal FloorDecision Refusing(string parameters, params TestRef[] provenBy)
            {
                Refusals.Add(new Refusal(parameters, provenBy));
                return this;
            }

            internal FloorDecision WithKnownGap(string gap)
            {
                KnownGaps.Add(gap);
                return this;
            }

            internal FloorDecision WithAcceptedResidual(string residual)
            {
                AcceptedResiduals.Add(residual);
                return this;
            }
        }

        #endregion
    }
}
