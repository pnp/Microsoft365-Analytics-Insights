extern alias AnalyticsWeb;

using Common.Entities.CopilotAdoption;
using UnitTests.FakeLoaderClasses;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Http;
using System.Web.Http.Controllers;
using System.Web.Http.Routing;
using CopilotAdoptionAPIController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.CopilotAdoptionAPIController;
using AdoptionCoordinator = AnalyticsWeb::Web.AnalyticsWeb.Models.CopilotAdoption.CopilotAdoptionAnalysisCoordinator;

namespace Tests.UnitTests
{
    /// <summary>
    /// Tests for the Copilot licence-adoption engine.
    ///
    /// All the rules that decide what an executive sees - which SKUs count as a Copilot seat, how a
    /// user is scored and banded, how a licence candidate is ranked - live in pure functions in
    /// Common.Entities precisely so they can be pinned down here. These outputs are used to justify
    /// licence spend and to pick who gets training, so a silent change in any of them is a real cost
    /// to a customer, not a cosmetic regression.
    /// </summary>
    [TestClass]
    public class CopilotAdoptionTests
    {
        private static readonly DateTime WindowStart = new DateTime(2026, 7, 24, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Now = new DateTime(2026, 8, 21, 0, 0, 0, DateTimeKind.Utc);

        #region Licence classification

        [TestMethod]
        public void CopilotSeatSkus_AreRecognised()
        {
            // The two SKU part numbers Microsoft has shipped the Microsoft 365 Copilot seat under, plus
            // the education variant - all three appear in the licensing CSV this product ships with.
            Assert.IsTrue(CopilotLicenceClassifier.IsCopilotSeat("M365_Copilot", "Microsoft Copilot for Microsoft 365"));
            Assert.IsTrue(CopilotLicenceClassifier.IsCopilotSeat("Microsoft_365_Copilot", "Microsoft Copilot for Microsoft 365"));
            Assert.IsTrue(CopilotLicenceClassifier.IsCopilotSeat("Microsoft_365_Copilot_EDU", "Microsoft 365 Copilot (Education Faculty)"));
        }

        [TestMethod]
        public void SuiteThatIncludesTheCopilotSeat_IsRecognised()
        {
            // Microsoft 365 E7 is not Copilot-branded, but it carries every Microsoft 365 Copilot service
            // plan. Missing it counted its holders as unlicensed, so they could be recommended for a
            // Copilot licence they already hold.
            Assert.IsTrue(CopilotLicenceClassifier.IsCopilotSeat("MICROSOFT_365_E7", "Microsoft 365 E7"));
            Assert.IsTrue(CopilotLicenceClassifier.IsCopilotSeat("Microsoft_365_E7", "Microsoft_365_E7"),
                "Matching is by part number and case-insensitive, so it must not depend on the CSV naming the SKU.");

            // ...without sweeping in the suites that do not include it.
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("SPE_E5", "Microsoft 365 E5"));
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("SPE_E3", "Microsoft 365 E3"));
        }

        [TestMethod]
        public void FutureCopilotSeatSku_IsRecognisedByPrefix()
        {
            // A SKU newer than the licensing CSV shipped in this build has no display name, so the
            // importer stores the part number as the name too. Prefix matching is what stops a
            // customer's newest (and most expensive) seats from silently vanishing from the report.
            Assert.IsTrue(
                CopilotLicenceClassifier.IsCopilotSeat("Microsoft_365_Copilot_Business_Preview", "Microsoft_365_Copilot_Business_Preview"),
                "An unrecognised Microsoft_365_Copilot* SKU must still be counted as a seat.");
        }

        [TestMethod]
        public void CopilotBrandedProductsThatAreNotSeats_AreExcluded()
        {
            // These are separately-sold products. Counting them would inflate the licensed population
            // and make adoption look far worse than it is - the failure mode that matters most, because
            // this number is used to argue about spend.
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("Microsoft_Copilot_for_Sales", "Microsoft 365 Copilot for Sales"));
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("Microsoft_Viva_Sales", "Microsoft Sales Copilot"));
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("Microsoft_Copilot_for_Finance_trial", "Microsoft 365 Copilot for Finance (Preview)"));
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("Power_Virtual_Agents", "Microsoft Copilot Studio"));
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("VIRTUAL_AGENT_USL", "Microsoft Copilot Studio User License"));
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("CCIBOTS_PRIVPREV_VIRAL", "Microsoft Copilot Studio Viral Trial"));
        }

        [TestMethod]
        public void NonCopilotProducts_AreNotSeats()
        {
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("ENTERPRISEPACK", "Office 365 E3"));
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("SPE_E5", "Microsoft 365 E5"));
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat(null, null));
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat(string.Empty, string.Empty));
        }

        [TestMethod]
        public void RenamedSeatSku_IsRecognisedByDisplayName()
        {
            // Fallback path: an unrecognised part number, but a display name that clearly identifies the
            // Microsoft 365 Copilot product.
            Assert.IsTrue(CopilotLicenceClassifier.IsCopilotSeat("SOME_NEW_STEM", "Microsoft 365 Copilot"));

            // ...and the fallback must not swallow the other Copilot-branded products.
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("SOME_NEW_STEM", "Microsoft 365 Copilot Studio"));
            Assert.IsFalse(CopilotLicenceClassifier.IsCopilotSeat("SOME_NEW_STEM", "Microsoft 365 Copilot for Finance"));
        }


        [TestMethod]
        public void PurchasedSeats_KeepUnknownDistinctFromZero()
        {
            var classified = CopilotLicenceClassifier.Classify(new[]
            {
                new LicenceTypeRow { Id = 1, Name = "Microsoft 365 Copilot", SkuPartNumber = "Microsoft_365_Copilot", AssignedUsers = 7, PurchasedUnits = null },
                new LicenceTypeRow { Id = 2, Name = "Microsoft 365 Copilot Zero", SkuPartNumber = "Microsoft_365_Copilot_Zero", AssignedUsers = 0, PurchasedUnits = 0 },
            });

            Assert.IsNull(classified[0].PurchasedUnits, "Missing subscribedSkus data must be unknown, not zero.");
            Assert.IsNull(classified[0].UnassignedUnits, "Unassigned cannot be calculated when purchased is unknown.");
            Assert.AreEqual(0, classified[1].PurchasedUnits);
            Assert.AreEqual(0, classified[1].UnassignedUnits);
        }

        [TestMethod]
        public void ExplicitOverride_ReplacesTheAutomaticClassification()
        {
            var licenceTypes = new List<LicenceTypeRow>
            {
                new LicenceTypeRow { Id = 1, SkuPartNumber = "Microsoft_365_Copilot", Name = "Microsoft Copilot for Microsoft 365" },
                new LicenceTypeRow { Id = 2, SkuPartNumber = "ENTERPRISEPACK", Name = "Office 365 E3" },
                new LicenceTypeRow { Id = 3, SkuPartNumber = "WEIRD_PARTNER_SKU", Name = "Bundled Copilot Seat (reseller)" },
            };

            CollectionAssert.AreEqual(
                new[] { 1 },
                CopilotLicenceClassifier.ResolveSeatLicenceTypeIds(licenceTypes, null).ToArray(),
                "With no override, only the automatically classified seat should count.");

            CollectionAssert.AreEqual(
                new[] { 1, 3 },
                CopilotLicenceClassifier.ResolveSeatLicenceTypeIds(licenceTypes, new[] { 1, 3 }).ToArray(),
                "An admin override must be honoured for SKUs the classifier cannot know about.");

            CollectionAssert.AreEqual(
                new[] { 2 },
                CopilotLicenceClassifier.ResolveSeatLicenceTypeIds(licenceTypes, new[] { 2, 99 }).ToArray(),
                "Ids that do not exist must be dropped rather than reaching the query.");
        }

        #endregion

        #region Engagement scoring

        [TestMethod]
        public void DailyMultiAppUser_ScoresAsAChampion()
        {
            // 20 active days over a 28-day window (every working day), 6 interactions a day, 4 apps:
            // full marks on all three components.
            var row = UsageRow(interactions: 120, activeDays: 20, appsUsed: 4, lastUse: Now.AddDays(-1));

            var scored = CopilotAdoptionScoring.Score(row, WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(100, scored.AdoptionScore, "Maximum on every component should be 100.");
            Assert.AreEqual(AdoptionBand.Champion, scored.Band);
            Assert.IsTrue(CopilotAdoptionScoring.IsHabitual(scored.Band));
        }

        [TestMethod]
        public void ScoreIsGraded_NotBinary()
        {
            // The requirement this feature exists for: usage is "rarely a yes/no". Two users who both
            // count as "active" in Microsoft's reports must be clearly separated here.
            var occasional = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 3, activeDays: 2, appsUsed: 1, lastUse: Now.AddDays(-6)),
                WindowStart, Now, auditAvailable: true);

            var regular = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 60, activeDays: 15, appsUsed: 3, lastUse: Now.AddDays(-1)),
                WindowStart, Now, auditAvailable: true);

            Assert.IsTrue(occasional.AdoptionScore > 0, "Some use must never score zero - that is the dormant band.");
            Assert.IsTrue(
                regular.AdoptionScore > occasional.AdoptionScore + 40,
                $"A regular user ({regular.AdoptionScore}) must be clearly separated from an occasional one ({occasional.AdoptionScore}).");
            Assert.AreEqual(AdoptionBand.Trialling, occasional.Band);
            Assert.AreEqual(AdoptionBand.Champion, regular.Band);
        }

        [TestMethod]
        public void NeverUsed_AndDormant_AreDifferentBands()
        {
            // The distinction that pays for the feature: one needs onboarding, the other needs a
            // conversation or the seat back. Averaging them into "not using it" hides both.
            var neverUsed = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 0, activeDays: 0, appsUsed: 0, lastUse: null),
                WindowStart, Now, auditAvailable: true);

            var dormantRow = UsageRow(interactions: 0, activeDays: 0, appsUsed: 0, lastUse: WindowStart.AddDays(-30));
            dormantRow.PriorInteractions = 42;
            var dormant = CopilotAdoptionScoring.Score(dormantRow, WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(AdoptionBand.NeverUsed, neverUsed.Band);
            Assert.AreEqual(AdoptionBand.Dormant, dormant.Band);
            Assert.AreEqual(0, neverUsed.AdoptionScore);
            Assert.AreEqual(0, dormant.AdoptionScore);
            StringAssert.Contains(neverUsed.RecommendedAction, "Reclaim");
            StringAssert.Contains(dormant.RecommendedAction, "Win back");
        }

        [TestMethod]
        public void BreadthIsScoredSeparatelyFromFrequency()
        {
            // Someone using Copilot every day but only in one app is a different (and much cheaper to
            // fix) problem than someone using it rarely across many apps. The components must not be
            // collapsed into a single number that treats them the same.
            var deepButNarrow = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 100, activeDays: 20, appsUsed: 1, lastUse: Now),
                WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(100, deepButNarrow.FrequencyScore);
            Assert.AreEqual(100, deepButNarrow.DepthScore);
            Assert.IsTrue(deepButNarrow.BreadthScore < 40, "One app out of a target of three is a low breadth score.");
            Assert.IsTrue(deepButNarrow.AdoptionScore < 100, "A narrow user must not score full marks overall.");
            StringAssert.Contains(deepButNarrow.RecommendedAction, "broaden",
                "Even a deep user working in a single surface should be told the cheapest available gain.");
        }

        [DataTestMethod]
        [DataRow(2, 1, true)]
        [DataRow(2, 2, false)]
        [DataRow(3, 1, true)]
        [DataRow(3, 2, false)]
        [DataRow(5, 2, true)]
        [DataRow(5, 3, false)]
        public void AddAnotherApp_FollowsTheConfiguredBreadthTarget(int targetApps, int appsUsed, bool broaden)
        {
            // Broaden used fixed breadth-score thresholds (below 34, below 50) that meant "one app" only at the
            // default target of 3: with a target of 2 nobody in one app was told to broaden, and with a target of
            // 5 a Developing user in two apps was not either. The rule is now at most half the target, whatever
            // it is, and the wording never assumes the person is in exactly one app.
            var options = new CopilotAdoptionOptions { BreadthTargetApps = targetApps };

            var developing = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 8, activeDays: 3, appsUsed: appsUsed, lastUse: Now), WindowStart, Now, auditAvailable: true, options);
            var established = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 25, activeDays: 5, appsUsed: appsUsed, lastUse: Now), WindowStart, Now, auditAvailable: true, options);
            var champion = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 100, activeDays: 20, appsUsed: appsUsed, lastUse: Now), WindowStart, Now, auditAvailable: true, options);

            Assert.AreEqual(AdoptionBand.Developing, developing.Band, "Test setup: a Developing habit.");
            Assert.AreEqual(AdoptionBand.Established, established.Band, "Test setup: an Established habit.");
            Assert.AreEqual(AdoptionBand.Champion, champion.Band, "Test setup: a Champion.");

            Assert.AreEqual(broaden ? CopilotAdoptionScoring.AdoptionActionCodes.Broaden : CopilotAdoptionScoring.AdoptionActionCodes.Grow,
                developing.RecommendedActionCode, $"Developing, {appsUsed} of a target of {targetApps} apps.");
            Assert.AreEqual(broaden ? CopilotAdoptionScoring.AdoptionActionCodes.Broaden : CopilotAdoptionScoring.AdoptionActionCodes.Sustain,
                established.RecommendedActionCode, $"Established, {appsUsed} of a target of {targetApps} apps.");
            Assert.AreEqual(broaden, champion.RecommendedAction.Contains("and broaden"), $"Champion, {appsUsed} of a target of {targetApps} apps.");
            Assert.AreEqual(broaden, developing.NeedsBroadening, "The fact the portal words its advice from.");

            foreach (var scored in new[] { developing, established, champion })
            {
                StringAssert.DoesNotMatch(scored.RecommendedAction, new System.Text.RegularExpressions.Regex("second"),
                    "Someone in two apps of five is not adding a second app.");
                StringAssert.DoesNotMatch(scored.RecommendedActionLabel ?? string.Empty, new System.Text.RegularExpressions.Regex("second"));
            }

            if (broaden)
            {
                StringAssert.StartsWith(developing.RecommendedAction, "Add another app");
                StringAssert.Contains(developing.RecommendedAction, appsUsed == 1 ? "a single Copilot app" : $"{appsUsed} Copilot apps");
            }
        }

        [TestMethod]
        public void BroadenDescription_NamesTheConfiguredTargetRatherThanASingleSurface()
        {
            var description = CopilotAdoptionScoring.ActionDescription(
                CopilotAdoptionScoring.AdoptionActionCodes.Broaden, new CopilotAdoptionOptions { BreadthTargetApps = 5 });

            StringAssert.Contains(description, "half of the 5 Copilot apps");
            Assert.IsFalse(description.Contains("single"), "With a target of 5, someone in two apps qualifies too.");
        }

        [TestMethod]
        public void WhenAuditIsUnavailable_MicrosoftsReportIsUsedInstead()
        {
            // Without this fallback, a deployment that only imports Microsoft's Copilot usage report
            // would report its entire licensed population as "never used" - both wrong and expensive.
            var row = UsageRow(interactions: 0, activeDays: 0, appsUsed: 0, lastUse: null);
            row.ReportPrompts = 90;
            row.ReportActiveDays = 18;
            row.ReportAppsUsed = 3;
            row.ReportLastActivityUtc = Now.AddDays(-2);

            var scored = CopilotAdoptionScoring.Score(row, WindowStart, Now, auditAvailable: false);

            Assert.AreEqual(CopilotAdoptionScoring.SignalSourceUsageReport, scored.SignalSource,
                "The row must record which source it was scored from.");
            Assert.AreEqual(AdoptionBand.Champion, scored.Band);
            Assert.AreEqual(18, scored.ActiveDays);
        }

        [TestMethod]
        public void AGapInTheAuditDataForOneUser_DoesNotMarkThemNeverUsed()
        {
            // The dangerous case: the audit import is working overall, but has nothing for this user
            // while Microsoft says they were active. Reporting them as "never used" would put an
            // actively working person on a list of seats to take away.
            var row = UsageRow(interactions: 0, activeDays: 0, appsUsed: 0, lastUse: null);
            row.ReportPrompts = 90;
            row.ReportActiveDays = 18;
            row.ReportAppsUsed = 3;
            row.ReportLastActivityUtc = Now.AddDays(-2);

            var scored = CopilotAdoptionScoring.Score(row, WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(CopilotAdoptionScoring.SignalSourceUsageReport, scored.SignalSource);
            Assert.AreNotEqual(AdoptionBand.NeverUsed, scored.Band,
                "Microsoft's report says this user is active; they must not be listed as never having used Copilot.");
            Assert.AreEqual(AdoptionBand.Champion, scored.Band);
        }

        [TestMethod]
        public void AuditDataWinsWhenItHasSomethingToSay()
        {
            // When both sources have data for a user, the audit log wins: it is bucketed to exactly
            // the window that was requested, whereas Microsoft's report uses its own.
            var row = UsageRow(interactions: 4, activeDays: 2, appsUsed: 1, lastUse: Now.AddDays(-3));
            row.ReportPrompts = 500;
            row.ReportActiveDays = 20;
            row.ReportAppsUsed = 6;
            row.ReportLastActivityUtc = Now.AddDays(-1);

            var scored = CopilotAdoptionScoring.Score(row, WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(CopilotAdoptionScoring.SignalSourceAudit, scored.SignalSource);
            Assert.AreEqual(2, scored.ActiveDays, "The audit figures, not Microsoft's.");
            Assert.AreEqual(4, scored.Interactions);
            Assert.AreNotEqual(AdoptionBand.Champion, scored.Band,
                "Microsoft's 500 prompts across 20 days and 6 apps would band this user Champion. That is "
                + "the leak this test exists to catch.");
            Assert.AreEqual(AdoptionBand.Trialling, scored.Band,
                "Four interactions across two days of a 28-day window is occasional use. (This read "
                + "Developing until the depth component was made confidence-weighted: two active days "
                + "used to earn 40% of the depth marks outright, which flattered a two-day user into a "
                + "band whose advice is 'a habit is forming'.)");
        }

        [TestMethod]
        public void DualSourceComparison_IsExposedOnlyWhenBothSourcesCoverTheUser()
        {
            var both = UsageRow(interactions: 12, activeDays: 4, appsUsed: 2, lastUse: Now.AddDays(-1));
            both.ReportPrompts = 18;
            both.ReportActiveDays = 5;
            both.ReportAppsUsed = 3;
            both.ReportLastActivityUtc = Now.AddDays(-2);

            var bothScored = CopilotAdoptionScoring.Score(both, WindowStart, Now, auditAvailable: true);

            Assert.IsTrue(bothScored.SourceComparisonAvailable,
                "A row covered by both the audit log and Microsoft's usage report must carry the side-by-side comparison.");
            Assert.AreEqual(CopilotAdoptionScoring.SignalSourceAudit, bothScored.SignalSource,
                "The comparison must not change the scoring source: audit still wins when it has signal.");
            Assert.AreEqual(12, bothScored.AuditInteractions);
            Assert.AreEqual(4, bothScored.AuditActiveDays);
            Assert.AreEqual(2, bothScored.AuditAppsUsed);
            Assert.AreEqual(18, bothScored.ReportPrompts);
            Assert.AreEqual(5, bothScored.ReportActiveDays);

            var reportOnly = UsageRow(interactions: 0, activeDays: 0, appsUsed: 0, lastUse: null);
            reportOnly.ReportPrompts = 18;
            reportOnly.ReportActiveDays = 5;
            var reportScored = CopilotAdoptionScoring.Score(reportOnly, WindowStart, Now, auditAvailable: true);

            Assert.IsTrue(reportScored.SourceComparisonAvailable,
                "A report fallback row is exactly where the audit zero and Microsoft activity must be reconciled.");
            Assert.AreEqual(0, reportScored.AuditInteractions);
            Assert.AreEqual(0, reportScored.AuditActiveDays);

            var auditOnly = UsageRow(interactions: 12, activeDays: 4, appsUsed: 2, lastUse: Now.AddDays(-1));
            var auditScored = CopilotAdoptionScoring.Score(auditOnly, WindowStart, Now, auditAvailable: true);

            Assert.IsFalse(auditScored.SourceComparisonAvailable,
                "An audit-only row has no Microsoft report figure to reconcile.");

            var reportZeroStillCovers = UsageRow(interactions: 12, activeDays: 4, appsUsed: 2, lastUse: Now.AddDays(-1));
            reportZeroStillCovers.ReportPrompts = 0;
            reportZeroStillCovers.ReportActiveDays = 0;
            var zeroReportScored = CopilotAdoptionScoring.Score(reportZeroStillCovers, WindowStart, Now, auditAvailable: true);

            Assert.IsTrue(zeroReportScored.SourceComparisonAvailable,
                "A Microsoft report row with zero activity is still a source figure to compare against audit activity.");
        }

        [TestMethod]
        public void SqlScoreExpression_CollapsesUnavailableSourcesToZero()
        {
            // When a data source is unavailable its CTE and join are omitted from the query, so the
            // ranking expression must not still reference them - that is an unbound-identifier error at
            // run time, not a compile-time one, so only a real database (or this test) catches it.
            var auditOnly = CopilotAdoptionSql.LicenceOpportunitiesSql(
                new[] { 1 }, CopilotAdoptionOptions.Default, includeCopilotAudit: true, includeM365Usage: false);

            Assert.IsFalse(auditOnly.Contains("teams."), "The Teams CTE is not in this query, so nothing may reference it.");
            Assert.IsFalse(auditOnly.Contains("mail."), "The Outlook CTE is not in this query.");
            Assert.IsFalse(auditOnly.Contains("files."), "The file CTE is not in this query.");

            var usageOnly = CopilotAdoptionSql.LicenceOpportunitiesSql(
                new[] { 1 }, CopilotAdoptionOptions.Default, includeCopilotAudit: false, includeM365Usage: true);

            Assert.IsFalse(usageOnly.Contains("copilot."), "The Copilot CTE is not in this query.");
            StringAssert.Contains(usageOnly, "teams.Messages");
        }

        [TestMethod]
        public void TargetActiveDays_UsesWorkingDaysNotCalendarDays()
        {
            // Scoring against calendar days would cap a genuinely daily user at ~71%, which is not a
            // number anyone should have to explain to a CFO.
            var options = new CopilotAdoptionOptions { WindowDays = 28 };

            Assert.AreEqual(20d, CopilotAdoptionScoring.AvailableWorkingDays(options), 0.001);
            Assert.AreEqual(12d, CopilotAdoptionScoring.TargetActiveDays(options), 0.001);
        }

        [TestMethod]
        public void BrandNewInactiveUser_IsTooNewToJudgeNotReclaimable()
        {
            // New starters are the highest-risk false positive: without a tenure grace period a person
            // licensed five days ago is scored against a full month and lands in the reclaim list before
            // onboarding has had a fair chance to work.
            var row = UsageRow(interactions: 0, activeDays: 0, appsUsed: 0, lastUse: null);
            row.AccountEnabled = true;
            row.AccountCreatedUtc = Now.AddDays(-5);
            row.SeatObservedFromUtc = Now.AddDays(-5);
            row.SeatObservationSource = 1;

            var scored = CopilotAdoptionScoring.Score(row, WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(AdoptionBand.NeverUsed, scored.Band, "The raw usage state is still true.");
            Assert.IsTrue(scored.TooNewToJudge);
            Assert.AreEqual(CopilotAdoptionScoring.ReclaimEligibilityTiers.Review, scored.ReclaimEligibility,
                "Too-new users need a later review, not an automatic reclaim recommendation.");
            Assert.AreEqual(CopilotAdoptionScoring.AdoptionActionCodes.Review, scored.RecommendedActionCode);
            StringAssert.Contains(scored.RecommendedAction, "Too new to judge");
            Assert.AreEqual(CopilotAdoptionScoring.TenureBasisSeatObservedLowerBound, scored.TenureBasis,
                "The row must identify recorded seat evidence, not account age.");
        }

        [TestMethod]
        public void BrandNewHighlyActiveUser_GetsProratedFrequencyTarget()
        {
            // The grace period protects in both directions. A daily user who joined last week is a
            // champion-in-progress, not a Trialling user, because they could not possibly have been
            // active on the full-window target days.
            var row = UsageRow(interactions: 30, activeDays: 5, appsUsed: 3, lastUse: Now.AddDays(-1));
            row.AccountEnabled = true;
            row.AccountCreatedUtc = Now.AddDays(-5);

            var scored = CopilotAdoptionScoring.Score(row, WindowStart, Now, auditAvailable: true);

            Assert.IsTrue(scored.ExpectedActiveDays < CopilotAdoptionScoring.TargetActiveDays(CopilotAdoptionOptions.Default),
                "Frequency must be prorated for an account created inside the grace period.");
            Assert.AreEqual(100, scored.FrequencyScore);
            Assert.AreEqual(AdoptionBand.Champion, scored.Band);
            Assert.IsFalse(scored.TooNewToJudge && scored.ReclaimEligibility == CopilotAdoptionScoring.ReclaimEligibilityTiers.Probable,
                "Active new users must never leak into reclaim tiers.");
        }

        [TestMethod]
        public void LongTenuredInactiveUser_IsProbableReclaim()
        {
            // This is the low-risk reclaim case: no observed use, account enabled, and the available
            // tenure signal is comfortably beyond the grace period.
            var row = UsageRow(interactions: 0, activeDays: 0, appsUsed: 0, lastUse: null);
            row.AccountEnabled = true;
            row.AccountCreatedUtc = Now.AddDays(-120);

            var scored = CopilotAdoptionScoring.Score(row, WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(AdoptionBand.NeverUsed, scored.Band);
            Assert.AreEqual(CopilotAdoptionScoring.ReclaimEligibilityTiers.Probable, scored.ReclaimEligibility);
            Assert.AreEqual(CopilotAdoptionScoring.AdoptionActionCodes.Reclaim, scored.RecommendedActionCode);
            StringAssert.Contains(scored.ReclaimEligibilityReason, "beyond the 30-day grace period");
        }

        [TestMethod]
        public void WindowStart_SpansExactlyTheRequestedNumberOfDates()
        {
            // "Last 28 days" has to contain 28 distinct calendar dates. Starting at midnight 28 days
            // ago spans 29 of them, so somebody active every single day recorded 29 active days while
            // the frequency component divided by a target derived from 28 - inflating the score of
            // precisely the most engaged users, and making the dates shown in the UI a day wider than
            // the window they are labelled with.
            var nowUtc = new DateTime(2026, 8, 24, 14, 30, 0, DateTimeKind.Utc);

            foreach (var windowDays in new[] { 7, 28, 90, 180 })
            {
                var start = CopilotAdoptionScoring.WindowStartUtc(nowUtc, windowDays);

                var distinctDates = 0;
                for (var day = start; day.Date <= nowUtc.Date; day = day.AddDays(1))
                {
                    distinctDates++;
                }

                Assert.AreEqual(windowDays, distinctDates,
                    $"a {windowDays}-day window must contain exactly {windowDays} dates");
                Assert.AreEqual(start.TimeOfDay, TimeSpan.Zero, "the window must start at midnight");
            }
        }

        [TestMethod]
        public void WindowStart_NeverProducesMoreActiveDaysThanTheFrequencyTargetAssumes()
        {
            // The end-to-end version of the bug above: a user active on every date of the window must
            // not be able to beat the "available working days" the target is derived from.
            var options = new CopilotAdoptionOptions { WindowDays = 28 };
            var nowUtc = new DateTime(2026, 8, 24, 23, 59, 0, DateTimeKind.Utc);
            var start = CopilotAdoptionScoring.WindowStartUtc(nowUtc, options.WindowDays);

            var datesInWindow = (int)(nowUtc.Date - start.Date).TotalDays + 1;

            Assert.AreEqual(options.WindowDays, datesInWindow);
            Assert.IsTrue(datesInWindow <= options.WindowDays,
                "the numerator's window cannot be wider than the denominator's");
        }

        [TestMethod]
        public void Diagnostics_RecordTimingsAndIdentifyTheSlowestStep()
        {
            // The slowest step is reported as a plain string property so an operator can triage from the
            // event list without unpacking customMeasurements.
            var diagnostics = new CopilotAdoptionDiagnostics();
            Assert.IsNull(diagnostics.SlowestStep, "With nothing recorded there is no slowest step.");

            diagnostics.Record(CopilotAdoptionSteps.LicensedUsers, 4200);
            diagnostics.Record(CopilotAdoptionSteps.WeeklyTrend, 90000, failed: true);
            diagnostics.Record(CopilotAdoptionSteps.AgentEstate, 300);

            Assert.AreEqual(3, diagnostics.Steps.Count);
            Assert.AreEqual(CopilotAdoptionSteps.WeeklyTrend, diagnostics.SlowestStep.Step);
            Assert.AreEqual(90000, diagnostics.SlowestStep.DurationMs);

            // A step that failed still has to carry its duration: a query abandoned at the command
            // timeout is the single most useful thing in this telemetry, and dropping it would hide
            // exactly the tenants whose report is quietly degrading.
            Assert.IsTrue(diagnostics.Steps.Single(s => s.Step == CopilotAdoptionSteps.WeeklyTrend).Failed);
            Assert.IsFalse(diagnostics.Steps.Single(s => s.Step == CopilotAdoptionSteps.AgentEstate).Failed);
        }

        [TestMethod]
        public void Diagnostics_IgnoreAnUnnamedStep()
        {
            // Step names become App Insights measurement names, so a blank one would produce an unusable
            // metric rather than a useful one.
            var diagnostics = new CopilotAdoptionDiagnostics();

            diagnostics.Record(null, 10);
            diagnostics.Record(string.Empty, 10);
            diagnostics.Record("   ", 10);

            Assert.AreEqual(0, diagnostics.Steps.Count);
        }

        [TestMethod]
        public void Diagnostics_AreSerialisedInCamelCaseLikeEveryOtherModel()
        {
            // This solution has no global camelCase contract resolver, so a model without explicit
            // [JsonProperty] names silently serialises as PascalCase and the client reads undefined.
            // That has already happened once in this feature, to CopilotAdoptionOptions.
            var diagnostics = new CopilotAdoptionDiagnostics { TotalMs = 1234 };
            diagnostics.Record(CopilotAdoptionSteps.LicensedUsers, 42);

            var json = JsonConvert.SerializeObject(diagnostics);

            StringAssert.Contains(json, "\"totalMs\"");
            StringAssert.Contains(json, "\"steps\"");
            StringAssert.Contains(json, "\"durationMs\"");
            Assert.IsFalse(json.Contains("\"TotalMs\""), "Serialised names must be camelCase.");
        }

        [TestMethod]
        public void AgentUsageQuery_DoesNotCountUnattributedEventsAsAUser()
        {
            // dbo.audit_events.user_id is nullable, and the agent query's driving CTE does not exclude
            // NULL users. The original COUNT(DISTINCT au.user_id) skipped them implicitly; the rewritten
            // form groups by (agent_id, user_id), which puts unattributed events into their own NULL
            // group. COUNT(*) would count that group as a person - COUNT(user_id) does not.
            //
            // This is not cosmetic. Users is the adoption threshold: AgentHealthFor returns Review below
            // AgentMinUsers (default 3) and Keep at or above it, so one unattributed interaction against
            // an agent genuinely used by two people would flip its verdict and print "used by 3 people.
            // Genuinely adopted - keep supporting it."
            //
            // A row-for-row comparison against a synthetic tenant does not catch this, because generated
            // data has no unattributed events. Hence a test on the query text.
            var sql = CopilotAdoptionSql.AgentUsageSql(new[] { 1 });

            StringAssert.Contains(sql, "COUNT(user_id) AS Users");
            Assert.AreEqual(0, CountOccurrences(sql, "COUNT(*) AS Users"),
                "COUNT(*) over a (agent, user) grouping counts the NULL-user group as a person.");
        }

        [TestMethod]
        public void CustomWeights_StillProduceAScoreOutOfOneHundred()
        {
            // The weights are tunable, so a set that does not sum to 1 must still normalise rather than
            // silently producing scores above 100 or capping everyone at a fraction of the range.
            var options = new CopilotAdoptionOptions
            {
                FrequencyWeight = 2,
                DepthWeight = 2,
                BreadthWeight = 2,
            };

            var scored = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 200, activeDays: 20, appsUsed: 5, lastUse: Now),
                WindowStart, Now, auditAvailable: true, options: options);

            Assert.AreEqual(100, scored.AdoptionScore);
        }

        [TestMethod]
        public void ScoreIsCapped_ByExtremeUsage()
        {
            // A runaway automation account must not produce a score of 4,000 and distort every average
            // and department breakdown on the page.
            var scored = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 100000, activeDays: 28, appsUsed: 25, lastUse: Now),
                WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(100, scored.AdoptionScore);
            Assert.AreEqual(100, scored.FrequencyScore);
            Assert.AreEqual(100, scored.BreadthScore);
        }

        #endregion

        #region Licence-opportunity scoring

        [TestMethod]
        public void ExistingUnlicensedCopilotUse_IsTheStrongestSignal()
        {
            // Evidence must beat inference: someone already using Copilot Chat has demonstrated demand
            // for Copilot, which is a better argument than "sends a lot of email".
            var provenDemand = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                UnlicensedCopilotInteractions = 40,
                UnlicensedCopilotActiveDays = 12,
            });

            var busyButUntried = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                TeamsMessages = 30,
                TeamsMeetings = 10,
                EmailsSent = 20,
                EmailsRead = 20,
            });

            Assert.AreEqual(35, provenDemand.OpportunityScore,
                "Maxing the Copilot-demand component alone should award its full weight.");
            Assert.IsTrue(
                provenDemand.OpportunityScore > busyButUntried.OpportunityScore,
                "Proven Copilot demand must outrank general Microsoft 365 busyness.");
            StringAssert.Contains(provenDemand.Rationale, "already using Copilot Chat without a licence");
        }

        [TestMethod]
        public void HeavyUserAcrossEveryWorkload_IsRecommended()
        {
            var heavy = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                UserPrincipalName = "someone@contoso.com",
                UnlicensedCopilotInteractions = 25,
                UnlicensedCopilotActiveDays = 10,
                TeamsMessages = 50,
                TeamsMeetings = 20,
                EmailsSent = 40,
                EmailsRead = 60,
                FilesViewedOrEdited = 55,
            });

            Assert.AreEqual(100, heavy.OpportunityScore);
            Assert.IsTrue(heavy.Recommended);
            Assert.AreEqual(CopilotAdoptionScoring.OpportunityTiers.ProvenDemand, heavy.QualificationTier,
                "Ten days of unlicensed Copilot use is evidence, not inference.");
            StringAssert.StartsWith(heavy.Rationale, "Recommended");
        }

        [TestMethod]
        public void UserWithNoActivity_ScoresZeroAndIsNotRecommended()
        {
            var idle = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow());

            Assert.AreEqual(0, idle.OpportunityScore);
            Assert.IsFalse(idle.Recommended);
            StringAssert.Contains(idle.Rationale, "No qualifying");
        }

        [TestMethod]
        public void OneDayTrialist_IsNotReportedAsFormingAHabit()
        {
            // The defect this guards: depth is interactions per *active* day, so a single active day
            // made full depth marks trivial to reach. Five prompts crammed into one afternoon scored
            // 40.8 and banded Developing - whose advice is "Deepen to daily use - a habit is forming" -
            // for somebody who tried Copilot once and never came back. Worse, being active on FEWER
            // days could outscore being active on more: this user beat the two-day user below.
            var triedOnce = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 5, activeDays: 1, appsUsed: 1, lastUse: Now.AddDays(-20)),
                WindowStart, Now, auditAvailable: true);

            var twoDays = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 3, activeDays: 2, appsUsed: 1, lastUse: Now.AddDays(-2)),
                WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(AdoptionBand.Trialling, triedOnce.Band,
                "One active day in a 28-day window is a trial, not a forming habit.");
            Assert.IsTrue(triedOnce.AdoptionScore < twoDays.AdoptionScore,
                $"More active days must never score worse: one day scored {triedOnce.AdoptionScore}, "
                + $"two days scored {twoDays.AdoptionScore}.");
            Assert.IsFalse(CopilotAdoptionScoring.IsHabitual(triedOnce.Band));
        }

        [TestMethod]
        public void SingleDayOfUse_CannotReachFullDepthMarks()
        {
            // The mechanism, pinned separately from the banding so a threshold change cannot quietly
            // reintroduce the defect: depth is scaled by how much of the minimum sample was observed.
            var options = CopilotAdoptionOptions.Default;

            var oneDay = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 50, activeDays: 1, appsUsed: 1, lastUse: Now),
                WindowStart, Now, auditAvailable: true, options: options);

            Assert.IsTrue(oneDay.DepthScore < 100,
                "A one-day sample must not earn full depth marks however many interactions it contains.");
            Assert.AreEqual(
                Math.Round(100d / options.DepthMinActiveDays, 1), oneDay.DepthScore, 0.05,
                "One of the three minimum days observed should earn a third of the depth marks.");
        }

        [TestMethod]
        public void DepthConfidence_DoesNotPenaliseAGenuinelyDeepUser()
        {
            // The other side of the fix: at or above the minimum sample nothing changes at all. If this
            // fails, the confidence factor is taxing the users it was never meant to touch.
            var deep = CopilotAdoptionScoring.Score(
                UsageRow(interactions: 100, activeDays: 20, appsUsed: 1, lastUse: Now),
                WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(100, deep.FrequencyScore);
            Assert.AreEqual(100, deep.DepthScore,
                "Twenty active days is far above the minimum sample, so depth is untouched.");
        }

        [TestMethod]
        public void DisabledAccountHoldingASeat_IsAlwaysAReclaim()
        {
            // A disabled account cannot be won back or coached - the person has gone. Branching on the
            // band alone told a previously-active disabled account to "Win back" (write to someone who
            // has left) and a recently-active one that no action was needed, while the page itself
            // calls this "the clearest reclaim there is".
            var wasActive = UsageRow(interactions: 80, activeDays: 18, appsUsed: 3, lastUse: Now.AddDays(-1));
            wasActive.AccountEnabled = false;

            var scored = CopilotAdoptionScoring.Score(wasActive, WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(CopilotAdoptionScoring.AdoptionActionCodes.Reclaim, scored.RecommendedActionCode,
                "A disabled account is a reclaim whatever its usage looked like beforehand.");
            StringAssert.Contains(scored.RecommendedAction, "disabled");
            Assert.AreNotEqual(CopilotAdoptionScoring.AdoptionActionCodes.Sustain, scored.RecommendedActionCode);
            Assert.AreNotEqual(CopilotAdoptionScoring.AdoptionActionCodes.Reengage, scored.RecommendedActionCode);
        }

        [TestMethod]
        public void PastRangeUserNoLongerHoldingSeat_IsNotReclaimable()
        {
            var wasActive = UsageRow(interactions: 0, activeDays: 0, appsUsed: 0, lastUse: null);
            wasActive.AccountEnabled = false;
            wasActive.HoldsSeatToday = false;

            var scored = CopilotAdoptionScoring.Score(wasActive, WindowStart, Now, auditAvailable: true);

            Assert.AreEqual(string.Empty, scored.ReclaimEligibility);
            Assert.AreNotEqual(CopilotAdoptionScoring.AdoptionActionCodes.Reclaim, scored.RecommendedActionCode,
                "A historical seat cannot be reclaimed after it has already been removed.");
        }

        [TestMethod]
        public void ProvenCopilotDemand_QualifiesOnItsOwn()
        {
            // The defect this guards: the Copilot-demand weight (35) sits below the recommendation bar
            // (50), so the one signal that PROVES demand for Copilot could never clear it alone - while
            // general Microsoft 365 busyness (25 + 20 + 20 = 65) could. Somebody using Copilot Chat
            // every day without a licence was not recommended for one; somebody who had never opened
            // Copilot was. Microsoft's own readiness guidance ranks these the other way round.
            var provenDemand = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                UserPrincipalName = "daily@contoso.com",
                UnlicensedCopilotInteractions = 1000,
                UnlicensedCopilotActiveDays = 20,
            });

            var busyButNeverTriedCopilot = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                UserPrincipalName = "busy@contoso.com",
                TeamsMessages = 60,
                TeamsMeetings = 10,
                EmailsSent = 40,
                EmailsRead = 40,
                FilesViewedOrEdited = 40,
            });

            Assert.IsTrue(provenDemand.Recommended,
                $"A thousand unlicensed Copilot interactions scored {provenDemand.OpportunityScore} and "
                + "must be recommended regardless - the composite score cannot express proven demand.");
            Assert.AreEqual(CopilotAdoptionScoring.OpportunityTiers.ProvenDemand, provenDemand.QualificationTier);
            StringAssert.Contains(provenDemand.Rationale, "proven demand");

            Assert.AreEqual(
                CopilotAdoptionScoring.OpportunityTiers.WorkloadInferred,
                busyButNeverTriedCopilot.QualificationTier,
                "Busyness is inference, not evidence, and must be labelled as such even when it clears the bar.");
            StringAssert.StartsWith(busyButNeverTriedCopilot.Rationale, "Candidate for assessment");
        }

        [TestMethod]
        public void TryingCopilotOnce_IsNotProvenDemand()
        {
            // "Recurrent" is the point. A single day of unlicensed use is curiosity, not demand, and
            // must not short-circuit the score - otherwise the tier would recommend a seat for anyone
            // who ever opened Copilot once.
            var curious = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                UserPrincipalName = "curious@contoso.com",
                UnlicensedCopilotInteractions = 2,
                UnlicensedCopilotActiveDays = 1,
            });

            Assert.AreNotEqual(CopilotAdoptionScoring.OpportunityTiers.ProvenDemand, curious.QualificationTier);
            Assert.IsFalse(curious.Recommended);
            Assert.AreEqual(CopilotAdoptionScoring.OpportunityTiers.None, curious.QualificationTier);
        }

        [TestMethod]
        public void ProvenDemandCandidates_SurviveTheRowCap()
        {
            // The C# tier is not enough on its own. The candidate list is TOP (@maxRows) ORDER BY the
            // composite score, and that score cannot express proven demand - so on a large tenant a
            // daily unlicensed Copilot user could be ranked below thousands of merely busy users and
            // truncated away before the C# scorer ever saw them, silently reinstating the defect.
            var sql = CopilotAdoptionSql.LicenceOpportunitiesSql(
                new[] { 1 }, CopilotAdoptionOptions.Default, includeCopilotAudit: true, includeM365Usage: true);

            var orderByIndex = sql.IndexOf("ORDER BY", StringComparison.Ordinal);
            Assert.IsTrue(orderByIndex >= 0, "The candidate query must be ordered.");

            var orderBy = sql.Substring(orderByIndex);
            StringAssert.Contains(orderBy, "copilot.ActiveDays",
                "Proven demand must be part of the ranking, or the row cap can discard it.");
            Assert.IsTrue(
                orderBy.IndexOf("copilot.ActiveDays", StringComparison.Ordinal)
                    < orderBy.IndexOf("RankScore", StringComparison.Ordinal),
                "Proven demand must sort ahead of the composite score, not after it.");
        }

        [TestMethod]
        public void WithoutTheAuditImport_TheCandidateQueryStillOrdersValidly()
        {
            // Proven demand is unobservable without the audit import, and a bare constant in an ORDER BY
            // is a SQL Server error ("a constant expression was encountered in the ORDER BY list"), so
            // the clause has to be omitted rather than collapsed to a literal.
            var sql = CopilotAdoptionSql.LicenceOpportunitiesSql(
                new[] { 1 }, CopilotAdoptionOptions.Default, includeCopilotAudit: false, includeM365Usage: true);

            StringAssert.Contains(sql, "ORDER BY RankScore DESC");
            Assert.IsFalse(sql.Contains("copilot.ActiveDays"),
                "Without the audit CTE its columns must not be referenced anywhere, including the ORDER BY.");
        }

        [TestMethod]
        public void CopilotDemandTarget_ScalesWithTheReportingWindow()
        {
            // The other three opportunity components are per-active-day averages, so they mean the same
            // thing at any window length. The Copilot component is a raw total, so without scaling the
            // same person clears the bar over 180 days and misses it over 7 - their recommendation
            // flipping because the reader changed the period drop-down, in a list used to decide who
            // gets a paid seat.
            var week = new CopilotAdoptionOptions { WindowDays = 7 };
            var month = new CopilotAdoptionOptions { WindowDays = 28 };
            var halfYear = new CopilotAdoptionOptions { WindowDays = 180 };

            Assert.AreEqual(5, CopilotAdoptionScoring.OpportunityCopilotTargetForWindow(week), 0.01,
                "A quarter of the 28-day basis is a quarter of the target.");
            Assert.AreEqual(20, CopilotAdoptionScoring.OpportunityCopilotTargetForWindow(month), 0.01,
                "The default window must leave the shipped target exactly as documented.");
            Assert.IsTrue(
                CopilotAdoptionScoring.OpportunityCopilotTargetForWindow(halfYear) > 100,
                "Six months of use has to clear a proportionally higher bar.");

            // The behaviour that matters: identical raw usage, scored under two windows.
            var signals = new Func<UnlicensedUserSignalRow>(() => new UnlicensedUserSignalRow
            {
                UserPrincipalName = "same@contoso.com",
                UnlicensedCopilotInteractions = 20,
                UnlicensedCopilotActiveDays = 1,
            });

            var overAWeek = CopilotAdoptionScoring.ScoreOpportunity(signals(), week);
            var overHalfAYear = CopilotAdoptionScoring.ScoreOpportunity(signals(), halfYear);

            Assert.AreEqual(100, overAWeek.CopilotDemandScore,
                "Twenty interactions in a week is heavy unlicensed use.");
            Assert.IsTrue(overHalfAYear.CopilotDemandScore < 20,
                $"The same twenty interactions spread over six months is not, but scored "
                + $"{overHalfAYear.CopilotDemandScore}.");
        }

        [TestMethod]
        public void CopilotDemandTarget_IsNeverFreeOnAShortWindow()
        {
            // A pathologically short window must not scale the target to zero and hand every user who
            // has ever touched Copilot a full-marks demand score.
            var tiny = new CopilotAdoptionOptions { WindowDays = 1, OpportunityCopilotTarget = 2 };

            Assert.IsTrue(CopilotAdoptionScoring.OpportunityCopilotTargetForWindow(tiny) >= 1,
                "The scaled target is floored at one interaction.");
        }

        /// <summary>
        /// Formats a double exactly as <c>CopilotAdoptionScoring</c>'s private <c>Num()</c> helper does
        /// when it embeds a number in generated SQL.
        /// </summary>
        /// <remarks>
        /// Do not replace this with a bare <c>double.ToString(CultureInfo.InvariantCulture)</c>. The two
        /// agree on .NET Framework and disagree on .NET Core, because the default numeric format changed:
        /// <c>"G15"</c> on net48 renders the 180-day scaled target as <c>128.571428571429</c>, while the
        /// shortest-round-trippable default from .NET Core 3.0 onwards renders it as
        /// <c>128.57142857142858</c>.
        /// <para>
        /// The emitted SQL is identical on both runtimes - <c>Num()</c> pins an explicit format - so a
        /// bare <c>ToString()</c> here asserts against a string the production code never produces, and
        /// the test fails on .NET 10 while the behaviour it guards is unchanged. That is a false alarm on
        /// the branch whose whole job is to surface real ones, so the assertion is pinned to the
        /// production format instead.
        /// </para>
        /// <para>
        /// Currently only the window-scaled target is fractional; the weights and unscaled targets are
        /// whole numbers and format identically either way. They use this helper too, so making one of
        /// them fractional later cannot quietly reintroduce the same break.
        /// </para>
        /// </remarks>
        private static string SqlNum(double value)
        {
            return value.ToString("0.###############", CultureInfo.InvariantCulture);
        }

        [TestMethod]
        public void OpportunitySqlExpression_UsesTheWindowScaledCopilotTarget()
        {
            // The database ranks candidates, so if the SQL used the unscaled target while C# used the
            // scaled one, the query would return a different set of people from the one the displayed
            // scores describe - and the drill-through would disagree with its own headline.
            var halfYear = new CopilotAdoptionOptions { WindowDays = 180 };
            var expected = CopilotAdoptionScoring.OpportunityCopilotTargetForWindow(halfYear);

            var sql = CopilotAdoptionScoring.BuildOpportunityScoreSql(
                halfYear, "cop", "teams", "meetings", "sent", "read", "files");

            // Formatted the way the SQL builder's own Num() helper formats it, NOT with a bare
            // double.ToString() - see SqlNum.
            var expectedInSql = SqlNum(expected);

            StringAssert.Contains(sql, expectedInSql,
                "The ranking expression must use the same window-scaled target as the C# scorer.");
        }

        [TestMethod]
        public void OpportunitySqlExpression_UsesTheSameWeightsAsTheCsharpScorer()
        {
            // The database ranks candidates so a 200k-user tenant does not have to be pulled into
            // memory. The expression is generated from the same options object, so if the weights ever
            // drift apart the SQL would return the wrong people - even though the displayed score
            // (always recomputed in C#) would still look right.
            var options = CopilotAdoptionOptions.Default;

            var sql = CopilotAdoptionScoring.BuildOpportunityScoreSql(
                options, "cop", "teams", "meetings", "sent", "read", "files");

            foreach (var weight in new[]
            {
                options.OpportunityUnlicensedCopilotWeight,
                options.OpportunityCollaborationWeight,
                options.OpportunityEmailWeight,
                options.OpportunityDocumentWeight,
            })
            {
                StringAssert.Contains(sql, SqlNum(weight),
                    "Every C# weight must appear in the generated ranking expression.");
            }

            foreach (var target in new[]
            {
                options.OpportunityCopilotTarget,
                options.OpportunityCollaborationTarget,
                options.OpportunityEmailTarget,
                options.OpportunityDocumentTarget,
            })
            {
                StringAssert.Contains(sql, SqlNum(target));
            }

            StringAssert.Contains(sql, "CAST(cop AS float)", "Integer division would floor every ratio to 0 or 1.");
            StringAssert.Contains(sql, "(teams + meetings)");
            StringAssert.Contains(sql, "(sent + read)");
        }

        [TestMethod]
        public void OpportunitySqlExpression_IsCultureInvariant()
        {
            // A server running a European culture would otherwise emit "0,35" and produce SQL that is
            // either a syntax error or - far worse - silently parsed as two arguments.
            var original = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");

                var sql = CopilotAdoptionScoring.BuildOpportunityScoreSql(
                    new CopilotAdoptionOptions { OpportunityCopilotTarget = 2.5, OpportunityUnlicensedCopilotWeight = 12.5 },
                    "cop", "teams", "meetings", "sent", "read", "files");

                StringAssert.Contains(sql, "2.5");
                StringAssert.Contains(sql, "12.5");
                Assert.IsFalse(sql.Contains("2,5"), "A comma decimal separator would break the generated SQL.");
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = original;
            }
        }

        #endregion

        #region SQL construction

        [TestMethod]
        public void EmptyLicenceTypeList_ProducesAValidAlwaysFalsePredicate()
        {
            // A tenant that has bought no Copilot licences must get an empty report, not a 500 from
            // "IN ()".
            Assert.AreEqual("-1", CopilotAdoptionSql.IdList(new int[0]));
            Assert.AreEqual("-1", CopilotAdoptionSql.IdList(null));
            Assert.AreEqual("3, 7", CopilotAdoptionSql.IdList(new[] { 3, 7, 3 }));
        }

        [TestMethod]
        public void CoworkPredicate_MatchesTheAppHostAndAnyKnownCoworkAgent()
        {
            var withoutAgents = CopilotAdoptionSql.CoworkPredicate(new int[0]);
            Assert.AreEqual("c.app_host = 'cowork'", withoutAgents);
            Assert.IsFalse(withoutAgents.Contains("LOWER("),
                "Wrapping an indexed column in LOWER() makes the predicate non-SARGable for no benefit - the collation is already case-insensitive.");

            var withAgents = CopilotAdoptionSql.CoworkPredicate(new[] { 4, 9 });
            StringAssert.Contains(withAgents, "c.app_host = 'cowork'");
            StringAssert.Contains(withAgents, "c.agent_id IN (4, 9)");
        }

        [TestMethod]
        public void WeekBucket_UsesDayArithmeticNotDatediffWeek()
        {
            // DATEDIFF(WEEK, ...) splits weeks on Sunday, which would push every Sunday's rows into the
            // following week and quietly disagree with the Reports area's charts.
            var bucket = CopilotAdoptionSql.WeekBucket("au.time_stamp");

            StringAssert.Contains(bucket, "DATEDIFF(DAY, 0, au.time_stamp) % 7");
            Assert.IsFalse(bucket.ToUpperInvariant().Contains("DATEDIFF(WEEK"));
        }

        [TestMethod]
        public void LicensedUsersQuery_SplitsTheWindowFromTheHistoryInOnePass()
        {
            var sql = CopilotAdoptionSql.LicensedUsersSql(new[] { 1 }, new int[0], includeCopilotReport: true);

            // One bounded scan of the audit history: the "in the window" and "before the window"
            // aggregates are CASE expressions over the same pass, not two joins.
            Assert.AreEqual(1, CountOccurrences(sql, "dbo.copilot_chats"),
                "The Copilot audit history must be read exactly once - it is the most expensive read in the report.");

            // Performance contract, not a style rule: this query must NOT touch dbo.audit_events.
            // copilot_chats carries denormalised user_id / time_stamp precisely so it does not have to
            // (migration DenormaliseCopilotChatUserAndTime). Re-introducing the join took this query from
            // 22.5s to 91.0s at a 28-day window and from 41.4s to 117.8s at 90 days on the synthetic
            // 200k-user bench - past the 90s command timeout, which is the failure in issue #360.
            Assert.AreEqual(0, CountOccurrences(sql, "dbo.audit_events"),
                "Copilot queries must read the denormalised columns on copilot_chats, never join audit_events.");

            StringAssert.Contains(sql, "c.time_stamp >= @historyFrom");
            StringAssert.Contains(sql, "SUM(CASE WHEN c.time_stamp >= @from THEN 1 ELSE 0 END) AS Interactions");
            StringAssert.Contains(sql, "SUM(CASE WHEN c.time_stamp <  @from THEN 1 ELSE 0 END) AS PriorInteractions");

            // Deterministic truncation, so a capped report is reproducible rather than randomly
            // different between runs.
            StringAssert.Contains(sql, "TOP (@maxRows)");
            StringAssert.Contains(sql, "u.created_utc AS AccountCreatedUtc",
                "The user detail rows must carry account creation for the frequency observation window.");
            StringAssert.Contains(sql, "dbo.copilot_adoption_reclaim_exclusions",
                "Reclaim exclusions must be read with the same user-id key the detail list drills through on.");
            StringAssert.Contains(sql, "ORDER BY u.id");
            StringAssert.Contains(sql, "OPTION (RECOMPILE)");
        }

        [TestMethod]
        public void NoCopilotQueryJoinsAuditEvents()
        {
            // The whole point of migration DenormaliseCopilotChatUserAndTime: copilot_chats carries its own
            // user_id and time_stamp, so nothing here needs dbo.audit_events - the largest table in the
            // product, clustered on a random uniqueidentifier. Re-introducing that join anywhere brings back
            // the timeouts in issue #360, and it is an easy mistake to make when adding a query because the
            // old shape is all over the git history.
            var seats = new[] { 1 };
            var queries = new Dictionary<string, string>
            {
                { "HasCopilotAuditData", CopilotAdoptionSql.HasCopilotAuditDataSql },
                { "LicensedUsers", CopilotAdoptionSql.LicensedUsersSql(seats, new int[0], includeCopilotReport: true) },
                { "LicenceOpportunities", CopilotAdoptionSql.LicenceOpportunitiesSql(
                    seats, CopilotAdoptionOptions.Default, includeCopilotAudit: true, includeM365Usage: true) },
                { "UnlicensedActiveUsers", CopilotAdoptionSql.UnlicensedActiveUsersSql(seats) },
                { "AgentUsage", CopilotAdoptionSql.AgentUsageSql(seats) },
                { "AgentUsageByDepartment", CopilotAdoptionSql.AgentUsageByDepartmentSql() },
                { "UnlicensedUsageRows", CopilotAdoptionSql.UnlicensedUsageRowsSql(seats) },
                { "TopResourceTypes", CopilotAdoptionSql.TopResourceTypesSql() },
                { "UsageByApp", CopilotAdoptionSql.UsageByAppSql(seats) },
                { "UnlicensedUsageByApp", CopilotAdoptionSql.UnlicensedUsageByAppSql(seats) },
                { "WeeklyAdoptionTrend", CopilotAdoptionSql.WeeklyAdoptionTrendSql(seats, new int[0]) },
            };

            foreach (var query in queries)
            {
                Assert.AreEqual(0, CountOccurrences(query.Value, "dbo.audit_events"),
                    $"{query.Key} must read copilot_chats.user_id / .time_stamp, not join dbo.audit_events.");
                Assert.AreEqual(0, CountOccurrences(query.Value, "AS au"),
                    $"{query.Key} still aliases the audit-events table.");
            }
        }

        [TestMethod]
        public void LicensedUsersQuery_NeverAsksForSeveralDistinctCountsInOneGrouping()
        {
            // This is a performance contract, not a style rule.
            //
            // SQL Server streams a single distinct aggregate cheaply, but two or more in the same
            // GROUP BY force it to fan the input out through a spool and process each distinct
            // separately. Measured on a synthetic 200k-user / 12M-interaction tenant, writing the
            // three per-user distinct counts as COUNT(DISTINCT ...) in one grouping cost 115M logical
            // reads and 281s on the default 28-day window - past the 90s command timeout, so the
            // report silently degraded to a warning. Computing each from its own pre-projected
            // DISTINCT set is the same answer in 772k reads and 73s.
            //
            // Re-introducing COUNT(DISTINCT ...) here would be an easy, innocent-looking edit, and the
            // damage only shows up on a tenant large enough that nobody is testing against it.
            var sql = CopilotAdoptionSql.LicensedUsersSql(new[] { 1 }, new int[0], includeCopilotReport: true);

            Assert.AreEqual(0, CountOccurrences(sql, "COUNT(DISTINCT"),
                "Per-user distinct counts must come from their own DISTINCT sub-selects, not from "
                + "COUNT(DISTINCT ...) aggregates sharing one GROUP BY.");

            // The shape that replaces them.
            StringAssert.Contains(sql, "SELECT DISTINCT user_id, CAST(time_stamp AS date)");
            StringAssert.Contains(sql, "SELECT DISTINCT user_id, app_host");
            StringAssert.Contains(sql, "SELECT DISTINCT user_id, agent_id");
        }

        [TestMethod]
        public void EveryQueryBoundsAppHostBeforeUsingItAsAGroupingKey()
        {
            // Another performance contract, and the cause of issue: the 90- and 180-day windows of
            // the Copilot Adoption page timing out on a large tenant while 28 days was fine.
            //
            // dbo.copilot_chats.app_host is nvarchar(max) - the EF property carries no MaxLength - so
            // it is a LOB, even though every value it holds is a short product-surface name. SQL
            // Server sizes hash tables, sort buffers and above all the query's MEMORY GRANT from the
            // column's DECLARED width. Using the raw column as a grouping key of a multi-million-row
            // aggregate was measured asking for 65GB (90-day) / 130GB (180-day) of workspace against
            // 3.3GB / 6.6GB once bounded - a request no database can grant, so it is capped, the
            // aggregate spills, and under concurrent load it queues on RESOURCE_SEMAPHORE.
            //
            // Dropping the CAST back out is a one-character-looking edit whose damage only appears on
            // a tenant nobody tests against, so it is pinned here.
            var seats = new[] { 1 };

            var grouping = new Dictionary<string, string>
            {
                { "UnlicensedUsageRowsSql", CopilotAdoptionSql.UnlicensedUsageRowsSql(seats) },
                { "AgentUsageSql", CopilotAdoptionSql.AgentUsageSql(seats) },
                { "UsageByAppSql", CopilotAdoptionSql.UsageByAppSql(seats) },
                { "UnlicensedUsageByAppSql", CopilotAdoptionSql.UnlicensedUsageByAppSql(seats) },
                { "LicensedUsersSql", CopilotAdoptionSql.LicensedUsersSql(seats, new int[0], includeCopilotReport: true) },
            };

            foreach (var q in grouping)
            {
                StringAssert.Contains(q.Value, "AS nvarchar(100))",
                    q.Key + " must bound app_host to a fixed width before grouping or DISTINCT-ing on it.");

                Assert.AreEqual(0, CountOccurrences(q.Value, "ISNULL(c.app_host, '(unknown)') AS app_host"),
                    q.Key + " still projects the raw nvarchar(max) app_host as a grouping key.");
                Assert.AreEqual(0, CountOccurrences(q.Value, "GROUP BY ISNULL(c.app_host"),
                    q.Key + " still groups by the raw nvarchar(max) app_host.");
            }

            // The Cowork test is an EQUALITY against the stored value, not a grouping key, so it must
            // keep comparing the base column - casting it would change what it matches.
            StringAssert.Contains(CopilotAdoptionSql.CoworkPredicate(new int[0]), "c.app_host = ");
        }

        [TestMethod]
        public void LicensedUsersQuery_OmitsTheReportJoinWhenThereIsNoSnapshot()
        {
            var sql = CopilotAdoptionSql.LicensedUsersSql(new[] { 1 }, new int[0], includeCopilotReport: false);

            Assert.IsFalse(sql.Contains("copilot_usage_user_activity_log"),
                "With no settled snapshot the report table must not be joined at all.");
            StringAssert.Contains(sql, "CAST(NULL AS int) AS ReportPrompts",
                "The result shape must stay the same so the row still materialises.");
        }

        [TestMethod]
        public void OpportunitiesQuery_ExcludesGuestsInEveryDataSourceCombination()
        {
            // The exclusion lives in the shared WHERE clause, but the query is assembled differently
            // depending on which imports have data - so assert it survives every shape.
            var combinations = new[]
            {
                new { Audit = true, M365 = true },
                new { Audit = true, M365 = false },
                new { Audit = false, M365 = true },
            };

            foreach (var c in combinations)
            {
                var sql = CopilotAdoptionSql.LicenceOpportunitiesSql(
                    new[] { 1 }, CopilotAdoptionOptions.Default, c.Audit, c.M365);

                StringAssert.Contains(sql, "u.user_name NOT LIKE '%#EXT#@%'",
                    $"Guests must be excluded with includeCopilotAudit={c.Audit}, includeM365Usage={c.M365}.");
            }
        }

        [TestMethod]
        public void UnlicensedQueries_ExcludeGuestsConsistentlyWithTheCandidateList()
        {
            // These all describe the SAME population: users with Copilot activity and no seat. The
            // headline count is what the page calls proven unmet demand, and the candidate list is what
            // it tells you to act on. Excluding guests from one and not the others would let the page
            // report demand that can never appear in the list it points at.
            var seatIds = new[] { 1 };
            var queries = new Dictionary<string, string>
            {
                { "unlicensed active users (headline)", CopilotAdoptionSql.UnlicensedActiveUsersSql(seatIds) },
                { "unlicensed usage rows (detail)", CopilotAdoptionSql.UnlicensedUsageRowsSql(seatIds) },
                { "unlicensed usage by app", CopilotAdoptionSql.UnlicensedUsageByAppSql(seatIds) },
            };

            foreach (var q in queries)
            {
                StringAssert.Contains(q.Value, "guest_check.user_name LIKE '%#EXT#@%'",
                    $"The {q.Key} query must exclude guests, like the candidate list does.");
            }
        }

        [TestMethod]
        public void UnlicensedGuestExclusion_KeepsUsersMissingFromTheDirectory()
        {
            // Written as NOT EXISTS rather than a join on purpose: a user id the directory import has
            // not caught up with has no dbo.users row, and an inner join would silently drop it from the
            // figures - re-creating the very class of invisible loss this change exists to remove.
            var sql = CopilotAdoptionSql.UnlicensedActiveUsersSql(new[] { 1 });

            StringAssert.Contains(sql, "AND NOT EXISTS (");
            StringAssert.Contains(sql, "FROM dbo.users AS guest_check");
            Assert.IsFalse(sql.Contains("JOIN dbo.users AS guest_check"),
                "A join would drop users with no directory row instead of keeping them.");
        }

        [TestMethod]
        public void WeeklyTrend_ExcludesGuestsFromTheUnlicensedSeriesOnly()
        {
            var sql = CopilotAdoptionSql.WeeklyAdoptionTrendSql(new[] { 1 }, new int[0]);

            // Unlicensed series: guests removed, so the trend agrees with the headline count.
            StringAssert.Contains(sql, "SUM(CASE WHEN IsLicensed = 0 AND IsGuest = 0 THEN 1 ELSE 0 END) AS UnlicensedUsers");
            StringAssert.Contains(sql, "SUM(CASE WHEN IsGuest = 0 THEN UnlicensedInteractions ELSE 0 END)");

            // Licensed series: untouched. A guest that somehow holds a seat is a real licence being
            // spent, so hiding it would understate what the tenant is paying for.
            StringAssert.Contains(sql, "SUM(IsLicensed) AS ActiveUsers");
            StringAssert.Contains(sql, "SUM(LicensedInteractions) AS LicensedInteractions");
        }

        [TestMethod]
        public void WeeklyTrend_FiltersOutTheCurrentPartialWeek()
        {
            var now = new DateTime(2026, 9, 16, 12, 0, 0, DateTimeKind.Utc);
            var currentMonday = CopilotAdoptionService.MondayOf(now.Date);
            var firstMonday = currentMonday.AddDays(-14);

            var weeks = CopilotAdoptionService.CompletedWeekSpine(firstMonday, currentMonday);

            CollectionAssert.AreEqual(
                new[] { firstMonday, firstMonday.AddDays(7) },
                weeks,
                "A mid-week report must plot only completed weeks; the Monday that began the current week is partial.");

            var sql = CopilotAdoptionSql.WeeklyAdoptionTrendSql(new[] { 1 }, new int[0]);
            StringAssert.Contains(sql, "c.time_stamp < @trendTo",
                "The query must not fetch the partial current week and rely on the renderer to hide it.");
        }

        [TestMethod]
        public void WeeklyTrendCoverage_UsesAuditGeneralEvidenceRatherThanCopilotRows()
        {
            var sql = CopilotAdoptionSql.WeeklyCopilotAuditCoverageSql;

            StringAssert.Contains(sql, "dbo.event_meta_general",
                "Coverage comes from the Audit.General feed, not from Copilot activity rows.");
            StringAssert.Contains(sql, "ae.time_stamp < @trendTo");
            StringAssert.Contains(sql, "CROSS APPLY",
                "Coverage must be driven from the small week spine, not from a full-window row aggregate.");
            StringAssert.Contains(sql, "TOP (1)",
                "Each weekly seek should stop as soon as coverage is proven.");
            Assert.IsFalse(sql.Contains("GROUP BY"),
                "Grouping every matching audit row is unbounded over the largest fact table.");
            Assert.IsFalse(sql.Contains("dbo.copilot_chats"),
                "Using copilot_chats for coverage would make a genuine zero indistinguishable from an import gap.");
        }

        [TestMethod]
        public void WeeklyTrend_ClipsLeadingWeeksBeforeAuditEvidence()
        {
            var firstWeek = new DateTime(2026, 8, 3, 0, 0, 0, DateTimeKind.Utc);
            var weekSpine = CopilotAdoptionService.WeekSpine(firstWeek, firstWeek.AddDays(28));

            var clipped = CopilotAdoptionService.ClipLeadingUnverifiedWeeks(
                weekSpine,
                new[] { firstWeek.AddDays(14) },
                new List<CopilotAdoptionService.NamedWeekRow>());

            CollectionAssert.AreEqual(
                new[] { firstWeek.AddDays(14), firstWeek.AddDays(21), firstWeek.AddDays(28) },
                clipped,
                "Weeks before the tenant's first audit evidence should not create permanent trend gaps.");
        }

        [TestMethod]
        public void WeeklyTrend_KeepsInteriorUnverifiedWeeksAfterAuditEvidence()
        {
            var firstWeek = new DateTime(2026, 8, 3, 0, 0, 0, DateTimeKind.Utc);
            var weekSpine = CopilotAdoptionService.WeekSpine(firstWeek, firstWeek.AddDays(28));

            var clipped = CopilotAdoptionService.ClipLeadingUnverifiedWeeks(
                weekSpine,
                new[] { firstWeek.AddDays(7), firstWeek.AddDays(28) },
                new List<CopilotAdoptionService.NamedWeekRow>());

            CollectionAssert.AreEqual(
                new[] { firstWeek.AddDays(7), firstWeek.AddDays(14), firstWeek.AddDays(21), firstWeek.AddDays(28) },
                clipped,
                "Interior unverifiable weeks after audit evidence begins must remain in the spine so charts show a gap.");
        }

        [TestMethod]
        public void FillWeeks_UsesNullForUnverifiableCoverage()
        {
            var week = new DateTime(2026, 9, 7, 0, 0, 0, DateTimeKind.Utc);

            var points = CopilotAdoptionService.FillWeeks(
                new List<DateTime> { week },
                new List<CopilotAdoptionService.NamedWeekRow>(),
                new DateTime[0]);

            Assert.IsNull(points.Single().Value,
                "No trend row and no Audit.General coverage evidence is an unknown import window, not zero adoption.");
        }

        [TestMethod]
        public void FillWeeks_KeepsZeroForVerifiedNoActivityWeeks()
        {
            var week = new DateTime(2026, 9, 7, 0, 0, 0, DateTimeKind.Utc);

            var points = CopilotAdoptionService.FillWeeks(
                new List<DateTime> { week },
                new List<CopilotAdoptionService.NamedWeekRow>(),
                new[] { week });

            Assert.AreEqual(0, points.Single().Value,
                "A covered Audit.General week with no Copilot trend row is a genuine zero.");
        }

        [TestMethod]
        public void FillWeeks_KeepsExplicitZeroRowsEvenWhenCoverageIsNotVerifiedSeparately()
        {
            var week = new DateTime(2026, 9, 7, 0, 0, 0, DateTimeKind.Utc);

            var points = CopilotAdoptionService.FillWeeks(
                new List<DateTime> { week },
                new List<CopilotAdoptionService.NamedWeekRow>
                {
                    new CopilotAdoptionService.NamedWeekRow
                    {
                        SeriesName = "Cowork users",
                        WeekStart = week,
                        Value = 0,
                    },
                },
                new DateTime[0]);

            Assert.AreEqual(0, points.Single().Value,
                "If SQL emitted an explicit zero, keep it; null is only for gaps whose coverage cannot be verified.");
        }

        [TestMethod]
        public void AgentEstate_DoesNotExcludeGuests()
        {
            // The agent inventory is deliberately tenant-wide - an agent's value does not depend on the
            // licence or account type of the people using it. Filtering guests here would understate
            // real usage of an agent rather than correct a seat decision.
            var sql = CopilotAdoptionSql.AgentUsageSql(new[] { 1 });

            Assert.IsFalse(sql.Contains("#EXT#"),
                "The agent estate counts all users on purpose; see the query's own remarks.");
        }

        #region Incomplete figures (issue #360)

        [TestMethod]
        public void Summary_IsNotIncompleteByDefault()
        {
            var summary = new CopilotAdoptionSummary();

            Assert.IsFalse(summary.FiguresIncomplete);
            Assert.AreEqual(0, summary.IncompleteReasons.Count);
        }

        [TestMethod]
        public void MarkFiguresIncomplete_RecordsTheDatasetThatFailed()
        {
            var summary = new CopilotAdoptionSummary();

            summary.MarkFiguresIncomplete("licensed user detail");

            Assert.IsTrue(summary.FiguresIncomplete);
            CollectionAssert.AreEqual(new[] { "licensed user detail" }, summary.IncompleteReasons.ToArray());
        }

        [TestMethod]
        public void MarkFiguresIncomplete_DoesNotRepeatTheSameDataset()
        {
            // Both licensed-user queries can fail in the same run; the message must not say it twice.
            var summary = new CopilotAdoptionSummary();

            summary.MarkFiguresIncomplete("licensed user detail");
            summary.MarkFiguresIncomplete("licensed user detail");
            summary.MarkFiguresIncomplete("Copilot licence assignments");

            Assert.AreEqual(2, summary.IncompleteReasons.Count);
        }

        [TestMethod]
        public void MarkFiguresIncomplete_IgnoresABlankDatasetButStillFlags()
        {
            var summary = new CopilotAdoptionSummary();

            summary.MarkFiguresIncomplete(null);
            summary.MarkFiguresIncomplete("   ");

            Assert.IsTrue(summary.FiguresIncomplete,
                "The flag is what suppresses the figures; it must be set even without a description.");
            Assert.AreEqual(0, summary.IncompleteReasons.Count);
        }

        [TestMethod]
        public void IncompleteIsDistinctFromAWarning()
        {
            // A warning means "one chart is missing". Incomplete means "the population these numbers are
            // derived from could not be loaded". Conflating them is what let a timed-out licence query
            // render as a normal dashboard reporting almost no adoption.
            var summary = new CopilotAdoptionSummary();
            summary.Warnings.Add("Could not load Copilot agent usage: timeout");

            Assert.IsFalse(summary.FiguresIncomplete,
                "A degraded chart must not suppress the headline figures.");
        }

        [TestMethod]
        public async Task AnalyseAsync_WhenEveryQueryFails_FlagsIncompleteRatherThanReportingZeroAdoption()
        {
            // The exact customer symptom behind issue #360: the queries fail (there, by timing out), every
            // count degrades to zero, and the page then renders as though the tenant had never used
            // Copilot. A failing context factory reproduces the failure path without needing a database -
            // what matters is that a failure is DISTINGUISHABLE from a genuine zero.
            var service = new CopilotAdoptionService(
                CopilotAdoptionOptions.Default,
                new ThrowingAnalyticsDbContextFactory("simulated database failure"));

            var analysis = await service.AnalyseAsync();
            var summary = analysis.Summary;

            Assert.IsTrue(summary.FiguresIncomplete,
                "Every query failed, so the headline figures are not trustworthy and must say so.");
            Assert.IsTrue(summary.Warnings.Count > 0, "Each failed dataset should also warn.");
            Assert.AreEqual(0, summary.LicensedUsers,
                "The count still reads zero - which is exactly why the flag has to exist.");
        }

        [TestMethod]
        public async Task AnalyseAsync_WhenCancelled_FaultsInsteadOfReturningAnEmptyAnalysis()
        {
            // The analysis is shared between callers through a cached Task. If a cancellation were
            // degraded into warnings, the aborted run would complete "successfully" with empty figures and
            // be served to everyone else until the cache expired.
            var service = new CopilotAdoptionService(
                CopilotAdoptionOptions.Default,
                new ThrowingAnalyticsDbContextFactory("should not be reached"));

            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();

                try
                {
                    await service.AnalyseAsync(null, cts.Token);
                    Assert.Fail("A cancelled analysis must not return a result.");
                }
                catch (OperationCanceledException)
                {
                    // Expected.
                }
            }
        }

        #endregion

        [TestMethod]
        public void OpportunitiesQuery_IsDrivenFromActivityNotFromTheDirectory()
        {
            var sql = CopilotAdoptionSql.LicenceOpportunitiesSql(
                new[] { 1 }, CopilotAdoptionOptions.Default, includeCopilotAudit: true, includeM365Usage: true);

            // Driving from dbo.users would scan every account in a 200k-user tenant to discard the
            // overwhelming majority that have no activity at all.
            StringAssert.Contains(sql, "FROM Candidates AS cand");
            StringAssert.Contains(sql, "JOIN dbo.users AS u ON u.id = cand.user_id");
            StringAssert.Contains(sql, "NOT EXISTS (SELECT 1 FROM SeatUsers");

            // Disabled accounts cannot use a licence, so proposing one would discredit the whole list.
            StringAssert.Contains(sql, "u.account_enabled IS NULL OR u.account_enabled = 1");

            // Neither can an external guest, and there is no userType column to tell them apart - the
            // '#EXT#' UPN marker Entra writes is the only signal available. On a real tenant guests were a
            // meaningful share of the directory, every one of them ranked as an unactionable candidate.
            StringAssert.Contains(sql, "u.user_name NOT LIKE '%#EXT#@%'");

            // The Microsoft 365 tables are Graph's DAILY user-detail reports: one row per user per day
            // they did something. Seeking a single [date] made the candidate list "whoever happened to
            // be active last Tuesday" and emptied the tab whenever that day was a weekend. The window
            // has to be read whole, and each table read exactly once.
            Assert.AreEqual(1, CountOccurrences(sql, "FROM dbo.teams_user_activity_log AS t"));
            StringAssert.Contains(sql, "t.[date] >= @m365From AND t.[date] < @m365ToExclusive");
            StringAssert.Contains(sql, "o.[date] >= @m365From AND o.[date] < @m365ToExclusive");
            StringAssert.Contains(sql, "sp.[date] >= @m365From AND sp.[date] < @m365ToExclusive");
            StringAssert.Contains(sql, "od.[date] >= @m365From AND od.[date] < @m365ToExclusive");
            Assert.AreEqual(0, CountOccurrences(sql, "[date] = @m365ReportDate"),
                "A single-date equality seek is exactly the bug this query shape replaced.");

            // Averaged per active day, not summed, so the OpportunityXTarget values keep their units: the
            // window's totals are divided by the user's own distinct active days.
            StringAssert.Contains(sql, "COUNT(DISTINCT CAST(t.[date] AS date)) AS ActiveDays");
            StringAssert.Contains(sql, "CAST(ROUND(tt.MessagesTotal / NULLIF(tt.ActiveDays, 0), 0) AS bigint) AS Messages");
            StringAssert.Contains(sql, "CAST(ROUND(mt.SentTotal / NULLIF(mt.ActiveDays, 0), 0) AS bigint) AS EmailsSent");
            StringAssert.Contains(sql, "CAST(ROUND(ft.ViewedOrEditedTotal / NULLIF(ft.ActiveDays, 0), 0) AS bigint) AS ViewedOrEdited");
        }

        [TestMethod]
        public void OpportunitiesQuery_RefusesToBuildWithNoDataSource()
        {
            // An empty candidate CTE would be a syntax error; failing loudly here is better than
            // producing SQL that cannot run.
            Assert.ThrowsException<ArgumentException>(() =>
                CopilotAdoptionSql.LicenceOpportunitiesSql(
                    new[] { 1 }, CopilotAdoptionOptions.Default, includeCopilotAudit: false, includeM365Usage: false));
        }

        [TestMethod]
        public void DisplaySql_DeclaresItsParametersSoItCanBePastedIntoSsms()
        {
            var display = CopilotAdoptionSql.ForDisplay(
                "SELECT 1 WHERE x >= @from;",
                new Dictionary<string, object>
                {
                    { "@from", new DateTime(2026, 8, 1) },
                    { "@maxRows", 500 },
                });

            StringAssert.Contains(display, "DECLARE @from datetime = '2026-08-01 00:00:00';");
            StringAssert.Contains(display, "DECLARE @maxRows int = 500;");
            StringAssert.Contains(display, "SELECT 1 WHERE x >= @from;");
        }

        #endregion

        #region CSV export

        [TestMethod]
        public void Csv_QuotesAndEscapesPerRfc4180()
        {
            Assert.AreEqual("plain", CsvSerialiser.Escape("plain"));
            Assert.AreEqual("\"has, comma\"", CsvSerialiser.Escape("has, comma"));
            Assert.AreEqual("\"has \"\"quotes\"\"\"", CsvSerialiser.Escape("has \"quotes\""));
            Assert.AreEqual("\"line\r\nbreak\"", CsvSerialiser.Escape("line\r\nbreak"));
            Assert.AreEqual("\" leading space\"", CsvSerialiser.Escape(" leading space"));
        }

        [TestMethod]
        public void Csv_NeutralisesSpreadsheetFormulaInjection()
        {
            // Department and job title come from the customer's own directory and are not trusted
            // input. A cell starting "=" is executed as a formula by Excel and Google Sheets.
            foreach (var dangerous in new[] { "=cmd|'/c calc'!A1", "+1+1", "-1+1", "@SUM(A1)" })
            {
                var escaped = CsvSerialiser.Escape(dangerous);
                Assert.IsTrue(
                    escaped.StartsWith("'") || escaped.StartsWith("\"'"),
                    $"'{dangerous}' must be prefixed so a spreadsheet treats it as text, but was '{escaped}'.");
            }
        }

        [TestMethod]
        public void Csv_IsUtf8WithABomSoExcelRendersNonLatinNames()
        {
            // Real tenants have departments in Greek, Cyrillic, Japanese and so on. Without a BOM, Excel
            // on Windows assumes the local ANSI code page and renders them as mojibake - in a document
            // that is about to be sent to an executive. The UPN is ASCII because Entra does not permit
            // anything else (#402/#414); Department carries the Unicode here.
            var rows = new[]
            {
                new LicensedUserAdoptionRow
                {
                    UserPrincipalName = "kalimera@contoso.com",
                    Department = "\u039A\u03B1\u03BB\u03B7\u03BC\u03AD\u03C1\u03B1 \u03BA\u03CC\u03C3\u03BC\u03B5",
                    BandName = "Champion",
                },
            };

            var bytes = CsvSerialiser.ToBytes(rows, CopilotAdoptionExports.LicensedUserColumns());

            CollectionAssert.AreEqual(
                new byte[] { 0xEF, 0xBB, 0xBF },
                bytes.Take(3).ToArray(),
                "The file must start with a UTF-8 BOM.");

            var text = new UTF8Encoding(false).GetString(bytes.Skip(3).ToArray());
            StringAssert.Contains(text, "\u039A\u03B1\u03BB\u03B7\u03BC\u03AD\u03C1\u03B1 \u03BA\u03CC\u03C3\u03BC\u03B5",
                "Greek text must survive the round trip unchanged.");
        }

        [TestMethod]
        public void Csv_WritesNumbersAndDatesInvariantly()
        {
            var original = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");

                var csv = CsvSerialiser.ToCsv(
                    new[] { new LicensedUserAdoptionRow { AdoptionScore = 12.5, UsedCowork = true, LastInteractionUtc = new DateTime(2026, 8, 20, 9, 30, 0) } },
                    CopilotAdoptionExports.LicensedUserColumns());

                StringAssert.Contains(csv, "12.5", "A comma decimal separator would be read as a column break.");
                StringAssert.Contains(csv, "2026-08-20 09:30:00");
                StringAssert.Contains(csv, "Yes", "Booleans are written for people to read, not as True/False.");
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = original;
            }
        }

        [TestMethod]
        public void Csv_HeaderMatchesTheColumnCountOnEveryRow()
        {
            var rows = new[]
            {
                ScoredUser("a@contoso.com", 10, AdoptionBand.Trialling),
                ScoredUser("b@contoso.com", 80, AdoptionBand.Champion),
            };

            var columns = CopilotAdoptionExports.LicensedUserColumns();
            var lines = CsvSerialiser.ToCsv(rows, columns)
                .Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);

            Assert.AreEqual(3, lines.Length, "One header plus one line per row.");
            foreach (var line in lines)
            {
                Assert.AreEqual(columns.Count - 1, line.Count(c => c == ','),
                    $"Every line must have the same number of fields: '{line}'");
            }
        }

        [TestMethod]
        public void ExportFileName_IsSafeAndDated()
        {
            Assert.AreEqual(
                "copilot-licensed-users-2026-08-20.csv",
                CsvSerialiser.FileName("copilot-licensed-users", new DateTime(2026, 8, 20)));

            Assert.AreEqual(
                "a-b-c-2026-08-20.csv",
                CsvSerialiser.FileName("a/b\\c", new DateTime(2026, 8, 20)),
                "Path separators must never reach a Content-Disposition file name.");
        }

        #endregion

        #region Filtering, sorting and paging

        [TestMethod]
        public void BandFilter_SelectsOnlyTheRequestedBands()
        {
            var rows = new[]
            {
                ScoredUser("never@contoso.com", 0, AdoptionBand.NeverUsed),
                ScoredUser("dormant@contoso.com", 0, AdoptionBand.Dormant),
                ScoredUser("champ@contoso.com", 90, AdoptionBand.Champion),
            };

            var reclaimable = CopilotAdoptionExports.Apply(rows, new LicensedUserQuery
            {
                Bands = new List<AdoptionBand> { AdoptionBand.NeverUsed, AdoptionBand.Dormant },
            });

            Assert.AreEqual(2, reclaimable.Count);
            CollectionAssert.AreEquivalent(
                new[] { "never@contoso.com", "dormant@contoso.com" },
                reclaimable.Select(r => r.UserPrincipalName).ToArray());
        }

        [TestMethod]
        public void DisabledAccountFilter_TreatsUnknownAsNotDisabled()
        {
            // AccountEnabled is nullable: null means "we have not imported that flag", which is not the
            // same as "disabled" and must not be swept into a list of seats to reclaim.
            var enabled = ScoredUser("on@contoso.com", 50, AdoptionBand.Established);
            enabled.AccountEnabled = true;
            var disabled = ScoredUser("off@contoso.com", 0, AdoptionBand.NeverUsed);
            disabled.AccountEnabled = false;
            var unknown = ScoredUser("unknown@contoso.com", 0, AdoptionBand.NeverUsed);
            unknown.AccountEnabled = null;

            var result = CopilotAdoptionExports.Apply(
                new[] { enabled, disabled, unknown },
                new LicensedUserQuery { DisabledAccountsOnly = true });

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("off@contoso.com", result[0].UserPrincipalName);
        }

        [TestMethod]
        public void Sorting_IsStableSoPagingCannotDuplicateOrDropUsers()
        {
            // Without a deterministic tie-break, two users on the same score can swap places between
            // page 1 and page 2 and appear twice - or not at all - in an export.
            var rows = new[]
            {
                ScoredUser("charlie@contoso.com", 40, AdoptionBand.Developing),
                ScoredUser("alice@contoso.com", 40, AdoptionBand.Developing),
                ScoredUser("bob@contoso.com", 40, AdoptionBand.Developing),
            };

            var first = CopilotAdoptionExports.Apply(rows, new LicensedUserQuery());
            var second = CopilotAdoptionExports.Apply(rows.Reverse().ToArray(), new LicensedUserQuery());

            CollectionAssert.AreEqual(
                first.Select(r => r.UserPrincipalName).ToArray(),
                second.Select(r => r.UserPrincipalName).ToArray(),
                "The same set in a different input order must sort identically.");
            Assert.AreEqual("alice@contoso.com", first[0].UserPrincipalName);
        }

        [TestMethod]
        public void DefaultSort_PutsTheLeastEngagedFirst()
        {
            // The entire purpose of the list is finding people who are not getting value from a licence
            // somebody is paying for, so the default must not bury them on the last page.
            var rows = new[]
            {
                ScoredUser("champ@contoso.com", 95, AdoptionBand.Champion),
                ScoredUser("never@contoso.com", 0, AdoptionBand.NeverUsed),
                ScoredUser("mid@contoso.com", 45, AdoptionBand.Developing),
            };

            var sorted = CopilotAdoptionExports.Apply(rows, new LicensedUserQuery());

            Assert.AreEqual("never@contoso.com", sorted[0].UserPrincipalName);
            Assert.AreEqual("champ@contoso.com", sorted[2].UserPrincipalName);
        }

        [TestMethod]
        public void Search_MatchesAcrossMetadataAndIgnoresCase()
        {
            var row = ScoredUser("someone@contoso.com", 20, AdoptionBand.Trialling);
            row.Department = "Finance";
            row.JobTitle = "Financial Controller";
            row.ManagerUserPrincipalName = "cfo@contoso.com";

            Assert.AreEqual(1, CopilotAdoptionExports.Apply(new[] { row }, new LicensedUserQuery { Search = "finance" }).Count);
            Assert.AreEqual(1, CopilotAdoptionExports.Apply(new[] { row }, new LicensedUserQuery { Search = "CFO@" }).Count);
            Assert.AreEqual(0, CopilotAdoptionExports.Apply(new[] { row }, new LicensedUserQuery { Search = "marketing" }).Count);
        }

        [TestMethod]
        public void Paging_ClampsAnOversizedPageRequest()
        {
            var rows = Enumerable.Range(0, 200).Select(i => ScoredUser($"u{i:D3}@contoso.com", i % 100, AdoptionBand.Developing)).ToList();

            Assert.AreEqual(50, CopilotAdoptionExports.Page(rows, 0, 50).Count);
            Assert.AreEqual(100, CopilotAdoptionExports.Page(rows, 0, 100000, maxTake: 100).Count,
                "A stray query string must not be able to ask for an unbounded page.");
            Assert.AreEqual(0, CopilotAdoptionExports.Page(rows, 500, 50).Count);
        }

        [TestMethod]
        public void OpportunityFilters_IsolateTheProvenDemandGroup()
        {
            var alreadyUsing = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                UserPrincipalName = "using@contoso.com",
                UnlicensedCopilotInteractions = 5,
                UnlicensedCopilotActiveDays = 3,
            });
            var neverTried = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                UserPrincipalName = "untried@contoso.com",
                TeamsMessages = 100,
            });

            var result = CopilotAdoptionExports.Apply(
                new[] { alreadyUsing, neverTried },
                new LicenceOpportunityQuery { ExistingCopilotUsersOnly = true });

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("using@contoso.com", result[0].UserPrincipalName);
        }

        #endregion

        #region Summary assembly


        /// <summary>
        /// The adoption summary reports seats and people, never money.
        /// </summary>
        /// <remarks>
        /// The page used to take per-SKU seat prices typed into its header and publish an "idle licence
        /// spend" figure from them. That was withdrawn deliberately: a price typed into a report header
        /// is not a source of truth about what a tenant pays, and a money figure derived from one gets
        /// quoted in a renewal negotiation as though it were. The only value estimates the product makes
        /// are the time-saved models - the licence estimate and the Cowork estimate - and both are
        /// reported in hours.
        ///
        /// Asserted over the serialised payload rather than over a property list, because the way this
        /// comes back is somebody re-adding a currency field to a nested model.
        /// </remarks>
        [TestMethod]
        public void Summary_CarriesNoMonetaryFigures()
        {
            var analysis = SampleAnalysis();
            analysis.Summary.SeatLicenceTypes.Add(new LicenceTypeClassification
            {
                Id = 1,
                Name = "Microsoft 365 Copilot",
                SkuPartNumber = "Microsoft_365_Copilot",
                AssignedUsers = 6,
                PurchasedUnits = 6,
                UnassignedUnits = 0,
                IsCopilotSeat = true,
            });
            foreach (var user in analysis.LicensedUsers)
            {
                user.SeatLicences = "Microsoft 365 Copilot";
                user.SeatLicenceTypeIds.Add(1);
            }

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var json = Newtonsoft.Json.JsonConvert.SerializeObject(analysis.Summary);

            foreach (var banned in new[] { "idleLicenceSpend", "seatCost", "currency", "spendExposure", "reducibleAtRenewal" })
            {
                Assert.IsFalse(
                    json.IndexOf(banned, StringComparison.OrdinalIgnoreCase) >= 0,
                    $"The Copilot Adoption summary must not carry '{banned}'. This report deliberately talks about "
                    + "seats and people, and about time saved in hours - never about money.");
            }

            // The seat COUNTS are still published: they are observed, not priced.
            Assert.AreEqual(6, analysis.Summary.PurchasedCopilotSeats);
            Assert.AreEqual(0, analysis.Summary.UnassignedCopilotSeats);
        }

        [TestMethod]
        public void PurchasedSeats_AreUnknownNotZeroWhenNoSkuIsClassified()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.SeatLicenceTypes.Add(new LicenceTypeClassification
            {
                Id = 1,
                Name = "Contoso Productivity Add-on",
                SkuPartNumber = "CONTOSO_PRODUCTIVITY",
                AssignedUsers = 10,
                PurchasedUnits = 25,
                UnassignedUnits = 15,
                IsCopilotSeat = false,
            });

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.IsFalse(analysis.Summary.SubscribedSkusAvailable);
            Assert.IsNull(analysis.Summary.PurchasedCopilotSeats, "No classified Copilot SKU must render as unknown, not a confident zero.");
            Assert.IsNull(analysis.Summary.UnassignedCopilotSeats, "No classified Copilot SKU must render as unknown, not a confident zero.");
        }

        [TestMethod]
        public void PurchasedSeatContradiction_MakesUnassignedUnknown()
        {
            var classified = CopilotLicenceClassifier.Classify(new[]
            {
                new LicenceTypeRow { Id = 1, Name = "Microsoft 365 Copilot", SkuPartNumber = "Microsoft_365_Copilot", AssignedUsers = 40, PurchasedUnits = 10 },
            });

            Assert.AreEqual(10, classified[0].PurchasedUnits);
            Assert.IsNull(classified[0].UnassignedUnits, "Assigned greater than purchased is a data contradiction, not zero unassigned.");

            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.SeatLicenceTypes.Add(classified[0]);
            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(10, analysis.Summary.PurchasedCopilotSeats);
            Assert.IsNull(analysis.Summary.UnassignedCopilotSeats);
            Assert.IsTrue(
                analysis.Summary.Warnings.Any(w => w.Contains("40") && w.Contains("10") && w.Contains("Unknown")),
                "The contradiction has to be visible where the KPI/workbook warnings come from.");
        }

        /// <summary>
        /// Assigned-idle seats are still broken down per SKU - that is a seat count, not a price.
        /// </summary>
        [TestMethod]
        public void AssignedIdleSeats_AreCountedPerSku()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.SeatLicenceTypes.AddRange(new[]
            {
                new LicenceTypeClassification { Id = 1, Name = "Microsoft 365 Copilot", SkuPartNumber = "Microsoft_365_Copilot", AssignedUsers = 3, PurchasedUnits = 5, UnassignedUnits = 2, IsCopilotSeat = true },
                new LicenceTypeClassification { Id = 2, Name = "Microsoft 365 Copilot EDU", SkuPartNumber = "Microsoft_365_Copilot_EDU", AssignedUsers = 1, PurchasedUnits = 2, UnassignedUnits = 1, IsCopilotSeat = true },
            });
            var certain = ScoredUser("disabled@contoso.com", 0, AdoptionBand.NeverUsed);
            certain.AccountEnabled = false;
            CopilotAdoptionScoring.ApplyReclaimEligibility(certain);
            certain.SeatLicences = "Microsoft 365 Copilot";
            certain.SeatLicenceTypeIds.Add(1);
            var probable = ScoredUser("probable@contoso.com", 0, AdoptionBand.NeverUsed);
            probable.SeatLicences = "Microsoft 365 Copilot EDU";
            probable.SeatLicenceTypeIds.Add(2);
            var review = ScoredUser("review@contoso.com", 0, AdoptionBand.Dormant);
            review.SeatLicences = "Microsoft 365 Copilot";
            review.SeatLicenceTypeIds.Add(1);
            analysis.LicensedUsers.AddRange(new[] { certain, probable, review });
            analysis.Summary.LicensedUsers = 3;

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(1, analysis.Summary.SeatLicenceTypes.Single(l => l.SkuPartNumber == "Microsoft_365_Copilot").AssignedIdleUsers);
            Assert.AreEqual(1, analysis.Summary.SeatLicenceTypes.Single(l => l.SkuPartNumber == "Microsoft_365_Copilot_EDU").AssignedIdleUsers);
        }

        /// <summary>
        /// #844 G4: the SKU table must not tell a reader without See PII how many of a Copilot seat's one to four holders
        /// left it unused - nor let the reclaimable headline, less the counts shown, give that figure back.
        /// </summary>
        [TestMethod]
        public void SeatIdleCounts_OfACopilotSeatHeldByOneToFourPeople_AreWithheldWithoutSeePii_AndShownWithIt()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.SeatLicenceTypes.AddRange(new[]
            {
                new LicenceTypeClassification { Id = 1, Name = "Microsoft 365 Copilot", SkuPartNumber = "Microsoft_365_Copilot", AssignedUsers = 12, IsCopilotSeat = true },
                new LicenceTypeClassification { Id = 2, Name = "Contoso Copilot pilot", SkuPartNumber = "CONTOSO_COPILOT_PILOT", AssignedUsers = 3, IsCopilotSeat = true },
                new LicenceTypeClassification { Id = 3, Name = "Microsoft 365 Copilot EDU", SkuPartNumber = "Microsoft_365_Copilot_EDU", AssignedUsers = 5, IsCopilotSeat = true },
                new LicenceTypeClassification { Id = 4, Name = "Office 365 E3", SkuPartNumber = "ENTERPRISEPACK", AssignedUsers = 2, IsCopilotSeat = false },
            });
            void Holders(int licenceId, int idle, int active)
            {
                for (var i = 0; i < idle + active; i++)
                {
                    var user = i < idle
                        ? ScoredUser($"idle{licenceId}-{i}@contoso.com", 0, AdoptionBand.NeverUsed)
                        : ScoredUser($"active{licenceId}-{i}@contoso.com", 60, AdoptionBand.Established);
                    user.SeatLicenceTypeIds.Add(licenceId);
                    analysis.LicensedUsers.Add(user);
                }
            }
            Holders(1, idle: 4, active: 8);
            Holders(2, idle: 2, active: 1);
            Holders(3, idle: 1, active: 4);
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;

            new CopilotAdoptionService().FinaliseSummary(analysis);
            var summary = analysis.Summary;
            Assert.AreEqual(7, summary.ReclaimableSeats, "fixture: every idle holder counts towards the headline");

            var trimmed = summary.WithoutIndividualData();
            LicenceTypeClassification Row(CopilotAdoptionSummary s, int id) => s.SeatLicenceTypes.Single(l => l.Id == id);

            var pilot = Row(trimmed, 2);
            Assert.IsNull(pilot.AssignedIdleUsers, "Withheld is withheld - never a 0 standing in for it.");
            Assert.IsTrue(pilot.AssignedIdleWithheld);
            Assert.AreEqual(SeatIdleWithheldReasons.FewHolders, pilot.AssignedIdleWithheldReason);
            Assert.AreEqual(5, pilot.MinimumHolders);
            Assert.AreEqual(3, pilot.AssignedUsers, "How many hold it stays, as Licence activity keeps it.");

            // Five holders are not too few: the EDU seat is withheld only because the headline would give the pilot back.
            var edu = Row(trimmed, 3);
            Assert.IsNull(edu.AssignedIdleUsers);
            Assert.AreEqual(SeatIdleWithheldReasons.RevealsSmallerSeat, edu.AssignedIdleWithheldReason);
            Assert.AreEqual(4, Row(trimmed, 1).AssignedIdleUsers);
            Assert.IsFalse(Row(trimmed, 1).AssignedIdleWithheld);
            Assert.AreEqual(0, Row(trimmed, 4).AssignedIdleUsers, "A licence that is not a Copilot seat has no idle count to withhold.");
            Assert.IsFalse(Row(trimmed, 4).AssignedIdleWithheld);

            var shown = trimmed.SeatLicenceTypes.Where(l => l.IsCopilotSeat && !l.AssignedIdleWithheld).Sum(l => l.AssignedIdleUsers.Value);
            Assert.AreNotEqual(Row(summary, 2).AssignedIdleUsers, trimmed.ReclaimableSeats - shown,
                "The reclaimable headline less the counts shown must not be the pilot's own figure.");
            Assert.IsTrue(trimmed.SeatLicenceTypes.Where(l => l.AssignedIdleWithheld).Sum(l => l.AssignedUsers) >= 5);
            Assert.AreEqual(summary.ReclaimableSeats, trimmed.ReclaimableSeats, "The headline stays for every reader.");

            // A reader with See PII is given the cached summary, which was never edited.
            Assert.AreEqual(2, Row(summary, 2).AssignedIdleUsers);
            Assert.AreEqual(1, Row(summary, 3).AssignedIdleUsers);
            Assert.IsFalse(summary.SeatLicenceTypes.Any(l => l.AssignedIdleWithheld || l.AssignedIdleWithheldReason != null || l.MinimumHolders != null));
        }

        [TestMethod]
        public void SeatIdleWithholding_WithholdsTheSmallestSeatThatWouldGiveASmallOneBack_AndNothingWhenNoSeatIsSmall()
        {
            LicenceTypeClassification Seat(int id, int holders, bool copilot = true) =>
                new LicenceTypeClassification { Id = id, AssignedUsers = holders, AssignedIdleUsers = holders / 2, IsCopilotSeat = copilot };
            Dictionary<int, string> Reasons(List<LicenceTypeClassification> licences) =>
                LicenceTypeClassification.WithoutSmallSeatIdleCounts(licences, 5)
                    .Where(l => l.AssignedIdleWithheld)
                    .ToDictionary(l => l.Id, l => l.AssignedIdleWithheldReason);

            // Two small seats: one person can hold both, so their counts together prove nothing about how many different
            // people they cover. The next seat of at least five holders is withheld with them, the smallest of those.
            CollectionAssert.AreEquivalent(
                new Dictionary<int, string>
                {
                    [1] = SeatIdleWithheldReasons.FewHolders,
                    [2] = SeatIdleWithheldReasons.FewHolders,
                    [4] = SeatIdleWithheldReasons.RevealsSmallerSeat,
                },
                Reasons(new List<LicenceTypeClassification> { Seat(1, 3), Seat(2, 4), Seat(3, 40), Seat(4, 9), Seat(5, 1, copilot: false) }));

            // The only Copilot seat, held by few: withheld, with nothing else that could give it back.
            CollectionAssert.AreEquivalent(
                new Dictionary<int, string> { [1] = SeatIdleWithheldReasons.FewHolders },
                Reasons(new List<LicenceTypeClassification> { Seat(1, 4), Seat(2, 300, copilot: false) }));

            // Five holders, and nobody, are not a handful of people: the same list comes back.
            var noneSmall = new List<LicenceTypeClassification> { Seat(1, 5), Seat(2, 0), Seat(3, 40) };
            Assert.AreSame(noneSmall, LicenceTypeClassification.WithoutSmallSeatIdleCounts(noneSmall, 5));
        }

        [TestMethod]
        public void Funnel_NarrowsMonotonically()
        {
            var analysis = SampleAnalysis();
            new CopilotAdoptionService().FinaliseSummary(analysis);

            var funnel = analysis.Summary.Funnel;
            Assert.AreEqual(5, funnel.Count);
            for (var i = 1; i < funnel.Count; i++)
            {
                Assert.IsTrue(
                    funnel[i].Value <= funnel[i - 1].Value,
                    $"'{funnel[i].Label}' ({funnel[i].Value}) cannot exceed '{funnel[i - 1].Label}' ({funnel[i - 1].Value}) - each stage is a subset of the last.");
            }
        }

        [TestMethod]
        public void HeadlineFigures_AreConsistentWithEachOther()
        {
            var analysis = SampleAnalysis();
            var summary = analysis.Summary;
            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(6, summary.LicensedUsers);
            Assert.AreEqual(3, summary.ActiveUsers, "Trialling, Established and Champion are active.");
            Assert.AreEqual(2, summary.NeverUsedUsers);
            Assert.AreEqual(1, summary.DormantUsers);
            Assert.AreEqual(2, summary.ReclaimableSeats, "Only certain/probable seats are reclaimable; dormant seats are review-only.");
            Assert.AreEqual(0, summary.ReclaimCertainSeats);
            Assert.AreEqual(2, summary.ReclaimProbableSeats);
            Assert.AreEqual(1, summary.ReclaimReviewSeats, "Dormant users need a human review, not automatic reclaim.");
            Assert.AreEqual(2, summary.HabitualUsers, "Established and Champion only.");
            Assert.AreEqual(50, summary.AdoptionRatePct);
            Assert.AreEqual(
                summary.LicensedUsers,
                summary.ActiveUsers + summary.NeverUsedUsers + summary.DormantUsers,
                "Every licensed user must land in exactly one of active / dormant / never used.");
        }

        [TestMethod]
        public void Summary_SplitsReclaimByConfidenceAndShowsExclusions()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(new[]
            {
                ScoredUser("disabled@contoso.com", 0, AdoptionBand.NeverUsed),
                ScoredUser("probable@contoso.com", 0, AdoptionBand.NeverUsed),
                ScoredUser("dormant@contoso.com", 0, AdoptionBand.Dormant),
                ScoredUser("excluded@contoso.com", 0, AdoptionBand.NeverUsed),
            });
            analysis.LicensedUsers[0].AccountEnabled = false;
            analysis.LicensedUsers[3].ReclaimExclusionReason = "service account";
            analysis.LicensedUsers[3].ReclaimExcludedBy = "admin@contoso.com";
            foreach (var user in analysis.LicensedUsers)
            {
                CopilotAdoptionScoring.ApplyReclaimEligibility(user);
                user.RecommendedActionCode = CopilotAdoptionScoring.RecommendedActionCode(user);
            }

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(1, analysis.Summary.DisabledLicensedUsers);
            Assert.AreEqual(1, analysis.Summary.ReclaimCertainSeats);
            Assert.AreEqual(1, analysis.Summary.ReclaimProbableSeats);
            Assert.AreEqual(1, analysis.Summary.ReclaimReviewSeats);
            Assert.AreEqual(1, analysis.Summary.ReclaimExcludedUsers);
            Assert.AreEqual(2, analysis.Summary.ReclaimableSeats,
                "Excluded and review-only rows remain licensed seats but must not inflate the actionable reclaim KPI.");
        }

        [TestMethod]
        public void BandBreakdown_AlwaysShowsEveryBand()
        {
            // An empty "Champions" bar is itself the finding, so the chart must not silently drop it.
            var analysis = SampleAnalysis();
            new CopilotAdoptionService().FinaliseSummary(analysis);

            CollectionAssert.AreEqual(
                CopilotAdoptionScoring.AllBands.Select(CopilotAdoptionScoring.BandDisplayName).ToArray(),
                analysis.Summary.BandBreakdown.Select(b => b.Label).ToArray());
        }

        [TestMethod]
        public void CoworkIsNotReportedAsZeroPercentWhenItWasNeverSeen()
        {
            // On a tenant that has not been enabled for Cowork, "0% Cowork adoption" reads as a failure
            // rather than as "not available here" - and would be quoted as one.
            var analysis = SampleAnalysis();
            new CopilotAdoptionService().FinaliseSummary(analysis);
            Assert.IsFalse(analysis.Summary.CoworkDetected);

            analysis.LicensedUsers[0].UsedCowork = true;
            analysis.LicensedUsers[0].CoworkInteractions = 12;
            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.IsTrue(analysis.Summary.CoworkDetected);
            Assert.AreEqual(1, analysis.Summary.CoworkUsers);
            Assert.AreEqual(12, analysis.Summary.CoworkInteractions);
        }

        [TestMethod]
        public void SmallDepartmentsAreExcludedFromTheBreakdown()
        {
            // "0% adopted" across two seats at the top of an executive chart is noise that invites the
            // wrong decision.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 6).Select(i => Departmental($"big{i}@contoso.com", "Engineering", i * 20)));
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 2).Select(i => Departmental($"small{i}@contoso.com", "Legal", 0)));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var departments = analysis.Summary.AdoptionByDepartment.Select(d => d.Segment).ToList();
            CollectionAssert.Contains(departments, "Engineering");
            CollectionAssert.DoesNotContain(departments, "Legal");
        }

        [TestMethod]
        public void DepartmentBreakdown_IsOrderedWorstFirst()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 6).Select(i => Departmental($"good{i}@contoso.com", "Sales", 90)));
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 6).Select(i => Departmental($"bad{i}@contoso.com", "Operations", 0)));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual("Operations", analysis.Summary.AdoptionByDepartment.First().Segment,
                "The department needing the most help must be first - it is the running order for an enablement plan.");
        }

        [TestMethod]
        public void AccountabilityRollup_DefaultsToDirectManager()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 5)
                .Select(i => Managed(ScoredUser($"report{i}@contoso.com", 0, AdoptionBand.NeverUsed), "leader@contoso.com")));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(CopilotAdoptionAccountabilityDimensions.DirectManager, analysis.Summary.AccountabilityDimension);
            Assert.AreEqual("Direct manager", analysis.Summary.AccountabilityDimensionLabel);
            Assert.AreEqual("leader@contoso.com", analysis.Summary.AccountabilityRollup.Single().Segment);
        }

        [TestMethod]
        public void AccountabilityRollup_SuppressesSmallLeaderGroupsLikeSegments()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 5)
                .Select(i => Managed(ScoredUser($"large{i}@contoso.com", 0, AdoptionBand.NeverUsed), "large.manager@contoso.com")));
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 2)
                .Select(i => Managed(ScoredUser($"small{i}@contoso.com", 0, AdoptionBand.NeverUsed), "small.manager@contoso.com")));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var groups = analysis.Summary.AccountabilityRollup.Select(r => r.Segment).ToList();
            CollectionAssert.Contains(groups, "large.manager@contoso.com");
            CollectionAssert.DoesNotContain(groups, "small.manager@contoso.com");
        }

        [TestMethod]
        public void AccountabilityRollup_ReportsUsersWithNoManagerAsAnExplicitGroup()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 5)
                .Select(i => ScoredUser($"orphan{i}@contoso.com", 0, AdoptionBand.NeverUsed)));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual("(no manager)", analysis.Summary.AccountabilityRollup.Single().Segment,
                "Users with no manager must be visible as their own accountability group, not silently dropped.");
            Assert.AreEqual("noManager", analysis.Summary.AccountabilityRollup.Single().EmptySegmentKey,
                "The API must flag product-authored empty labels so the SPA can translate them without touching tenant data.");
        }

        [TestMethod]
        public void AccountabilityRollup_IsSortedByLargestAbsoluteOpportunity()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 10)
                .Select(i => Managed(ScoredUser($"large-idle{i}@contoso.com", 0, AdoptionBand.NeverUsed), "large.manager@contoso.com")));
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 10)
                .Select(i => Managed(ScoredUser($"large-ok{i}@contoso.com", 90, AdoptionBand.Champion), "large.manager@contoso.com")));
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 5)
                .Select(i => Managed(ScoredUser($"small-idle{i}@contoso.com", 0, AdoptionBand.NeverUsed), "small.manager@contoso.com")));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual("large.manager@contoso.com", analysis.Summary.AccountabilityRollup.First().Segment,
                "A larger team with more people needing action must outrank a smaller team with a worse percentage.");
            Assert.AreEqual(10, analysis.Summary.AccountabilityRollup.First().OpportunityUsers);
        }

        [TestMethod]
        public void AccountabilityRollup_CanUseAConfiguredDimension()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 5)
                .Select(i => Departmentalise(
                    Managed(ScoredUser($"finance{i}@contoso.com", 0, AdoptionBand.NeverUsed), "leader@contoso.com"),
                    "Finance")));

            new CopilotAdoptionService(new CopilotAdoptionOptions
            {
                AccountabilityDimension = CopilotAdoptionAccountabilityDimensions.Department
            }).FinaliseSummary(analysis);

            Assert.AreEqual(CopilotAdoptionAccountabilityDimensions.Department, analysis.Summary.AccountabilityDimension);
            Assert.AreEqual("Department", analysis.Summary.AccountabilityDimensionLabel);
            Assert.AreEqual("Finance", analysis.Summary.AccountabilityRollup.Single().Segment);
            Assert.IsNull(analysis.Summary.AccountabilityRollup.Single().EmptySegmentKey,
                "Real tenant department names must not be flagged for translation.");
        }

        [TestMethod]
        public void AccountabilityRollup_SerialisesEmptySegmentKeyAsCamelCaseContract()
        {
            var row = CopilotAdoptionService.SummariseAccountability(
                "(no department)",
                Enumerable.Range(0, 5).Select(i => ScoredUser($"nodept{i}@contoso.com", 0, AdoptionBand.NeverUsed)),
                "noDepartment");

            var json = JsonConvert.SerializeObject(row);

            StringAssert.Contains(json, "\"emptySegmentKey\":\"noDepartment\"",
                "The Web project has no camel-case resolver; additive API fields must carry their JSON name explicitly.");
        }

        [TestMethod]
        public void PastRangeSummary_HidesDirectManagerAccountabilityRollupOnCopy()
        {
            var summary = new CopilotAdoptionSummary
            {
                Options = new CopilotAdoptionOptions { UsesExplicitDates = true },
                AccountabilityDimension = CopilotAdoptionAccountabilityDimensions.DirectManager,
                AccountabilityRollup = new List<AccountabilityRollupRow>
                {
                    new AccountabilityRollupRow { Segment = "manager@contoso.com", ReclaimableSeats = 3 },
                },
            };

            var visible = summary.WithoutPastRangeNamedLists();

            Assert.AreEqual(1, summary.AccountabilityRollup.Count, "The cached summary must not be mutated.");
            Assert.AreEqual(0, visible.AccountabilityRollup.Count, "Historical ranges hide named manager roll-ups even for See PII readers.");
        }

        [TestMethod]
        public void RollingSeatDependentSql_DoesNotUseLicenceHistoryShape()
        {
            var options = CopilotAdoptionOptions.Default;
            var rollingQueries = new[]
            {
                CopilotAdoptionSql.UsageByAppSql(new[] { 1 }),
                CopilotAdoptionSql.UnlicensedActiveUsersSql(new[] { 1 }),
                CopilotAdoptionSql.UnlicensedUsageRowsSql(new[] { 1 }),
                CopilotAdoptionSql.UnlicensedUsageByAppSql(new[] { 1 }),
                CopilotAdoptionSql.LicenceOpportunitiesSql(new[] { 1 }, options, includeCopilotAudit: true, includeM365Usage: true),
                CopilotAdoptionSql.CoworkReadinessSql(new[] { 1 }, new int[0], options, includeCopilotAudit: true, includeM365Usage: true),
            };

            foreach (var sql in rollingQueries)
            {
                Assert.IsFalse(sql.Contains("user_license_history"), sql);
                Assert.IsFalse(sql.Contains("license_refresh_runs"), sql);
                Assert.IsFalse(sql.Contains("@historyStart"), sql);
                StringAssert.Contains(sql, "user_license_type_lookups");
            }

            var explicitQueries = new[]
            {
                CopilotAdoptionSql.UsageByAppSql(new[] { 1 }, useLicenceHistory: true),
                CopilotAdoptionSql.UnlicensedActiveUsersSql(new[] { 1 }, useLicenceHistory: true),
                CopilotAdoptionSql.UnlicensedUsageRowsSql(new[] { 1 }, useLicenceHistory: true),
                CopilotAdoptionSql.UnlicensedUsageByAppSql(new[] { 1 }, useLicenceHistory: true),
                CopilotAdoptionSql.LicenceOpportunitiesSql(new[] { 1 }, options, includeCopilotAudit: true, includeM365Usage: true, useLicenceHistory: true),
                CopilotAdoptionSql.CoworkReadinessSql(new[] { 1 }, new int[0], options, includeCopilotAudit: true, includeM365Usage: true, useLicenceHistory: true),
            };

            foreach (var sql in explicitQueries)
            {
                StringAssert.Contains(sql, "user_license_history");
                StringAssert.Contains(sql, "@historyStart");
            }
        }

        [TestMethod]
        public void DepartmentHabitBreakdown_IsRankedByHabitNotAdoption()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 5).Select(i => Departmental($"ops{i}@contoso.com", "Operations", i == 0 ? 80 : 0)));
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 5).Select(i => Departmental($"support{i}@contoso.com", "Support", 10)));

            var options = new CopilotAdoptionOptions { TopSegments = 1 };

            new CopilotAdoptionService(options).FinaliseSummary(analysis);

            Assert.AreEqual("Operations", analysis.Summary.AdoptionByDepartment.Single().Segment,
                "The analyst adoption breakdown remains ordered by adoption rate.");
            Assert.AreEqual("Support", analysis.Summary.HabitByDepartment.Single().Segment,
                "The executive league table must still surface departments where everyone tried Copilot but no habit formed.");
        }

        [TestMethod]
        public void OpportunityByDepartment_TrimsDepartmentNamesToMatchSegmentKeys()
        {
            // Five candidates - the breakdown's minimum - only one group once the names are trimmed.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Opportunities.AddRange(Enumerable.Range(0, 5).Select(i => new LicenceOpportunityRow
            {
                Department = i < 3 ? "Finance " : "Finance",
                Recommended = true,
            }));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual("Finance", analysis.Summary.OpportunityByDepartment.Single().Label,
                "Candidate counts must use the same trimmed department key as the adoption segments.");
            Assert.AreEqual(5d, analysis.Summary.OpportunityByDepartment.Single().Value);
        }

        [TestMethod]
        public void DepartmentRows_CarryTheirOwnCandidateCount_NotTheTopCandidateDepartmentsLookup()
        {
            // The league table's rows are the departments with the LOWEST habit rate; the candidate chart keeps
            // the departments with the MOST candidates. Joined, a low-habit department outside that chart read as
            // having no candidates at all. Each row now carries its own count, over every candidate.
            var analysis = new CopilotAdoptionAnalysis { OpportunitiesCapped = false };
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 5).Select(i => Departmental($"support{i}@contoso.com", "Support", 10)));
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 5).Select(i => Departmental($"legal{i}@contoso.com", "Legal", 10)));
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 5).Select(i => Departmental($"sales{i}@contoso.com", "Sales", 80)));
            analysis.Opportunities.AddRange(Enumerable.Range(0, 6)
                .Select(i => new LicenceOpportunityRow { UserId = 100 + i, Department = i % 2 == 0 ? "Support " : "Support", Recommended = true }));
            analysis.Opportunities.AddRange(Enumerable.Range(0, 9)
                .Select(i => new LicenceOpportunityRow { UserId = 200 + i, Department = "Sales", Recommended = true }));
            analysis.Opportunities.AddRange(Enumerable.Range(0, 8)
                .Select(i => new LicenceOpportunityRow { UserId = 400 + i, Department = "Marketing", Recommended = true }));
            analysis.Opportunities.Add(new LicenceOpportunityRow { UserId = 300, Department = "Legal", Recommended = false });

            new CopilotAdoptionService(new CopilotAdoptionOptions { TopSegments = 2 }).FinaliseSummary(analysis);
            var summary = analysis.Summary;

            CollectionAssert.AreEqual(new[] { "Sales", "Marketing" }, summary.OpportunityByDepartment.Select(c => c.Label).ToList(),
                "The candidate chart keeps the departments with the most candidates - Support is not among them.");
            CollectionAssert.AreEquivalent(new[] { "Support", "Legal" }, summary.HabitByDepartment.Select(r => r.Segment).ToList());
            Assert.AreEqual(6, summary.HabitByDepartment.Single(r => r.Segment == "Support").RecommendedCandidates,
                "A department's own candidates, trimmed to the segment key, whichever departments the chart kept.");
            Assert.AreEqual(0, summary.HabitByDepartment.Single(r => r.Segment == "Legal").RecommendedCandidates,
                "A department with nobody recommended has a measured zero.");
            var expected = new Dictionary<string, int?> { { "Support", 6 }, { "Legal", 0 }, { "Sales", 9 } };
            foreach (var row in summary.AdoptionByDepartment)
            {
                Assert.AreEqual(expected[row.Segment], row.RecommendedCandidates, $"The adoption breakdown's {row.Segment} row.");
            }
        }

        [TestMethod]
        public void DepartmentCandidateCounts_KeepTheSmallGroupFloor()
        {
            var rows = new List<AdoptionSegmentRow>
            {
                new AdoptionSegmentRow { Segment = "Finance" },
                new AdoptionSegmentRow { Segment = "Legal" },
                new AdoptionSegmentRow { Segment = "Support" },
                new AdoptionSegmentRow { Segment = "(no department)" },
            };
            var candidates = new List<LicenceOpportunityRow>();
            candidates.AddRange(Enumerable.Range(0, 5).Select(i => new LicenceOpportunityRow { UserId = i, Department = "Finance" }));
            candidates.AddRange(Enumerable.Range(0, 4).Select(i => new LicenceOpportunityRow { UserId = 10 + i, Department = "Legal" }));
            candidates.AddRange(Enumerable.Range(0, 5).Select(i => new LicenceOpportunityRow { UserId = 20 + i, Department = i == 0 ? null : "  " }));

            CopilotAdoptionService.AssignRecommendedCandidates(rows, candidates, "(no department)", minSeatsPerSegment: 5, candidatesCapped: false);

            Assert.AreEqual(5, rows[0].RecommendedCandidates, "At the floor: published.");
            Assert.IsNull(rows[1].RecommendedCandidates, "Four of a small team's unlicensed people: withheld, not zero.");
            Assert.AreEqual(0, rows[2].RecommendedCandidates, "No candidates: a measured zero.");
            Assert.AreEqual(5, rows[3].RecommendedCandidates, "Blank departments count under the same label as the row.");

            CopilotAdoptionService.AssignRecommendedCandidates(rows, candidates, "(no department)", minSeatsPerSegment: 5, candidatesCapped: true);

            Assert.IsNull(rows[2].RecommendedCandidates,
                "Past the candidate list's cap nobody was scored, so a zero there is unknown rather than measured.");
            Assert.AreEqual(5, rows[0].RecommendedCandidates);
        }

        [TestMethod]
        public void DepartmentBreakdowns_LeaveOutDepartmentsWithFewerPeopleThanTheMinimum()
        {
            // One unlicensed Chat user's volume, or one or two candidates, would describe identifiable people in a
            // small team - and these breakdowns are served to readers without See PII. Five or more are kept.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.UnlicensedUsers.AddRange(Enumerable.Range(0, 5)
                .Select(i => Unlicensed($"chat{i}@contoso.com", "Legal", activeDays: 5, interactions: 10)));
            analysis.UnlicensedUsers.Add(Unlicensed("lone@contoso.com", "Facilities", activeDays: 20, interactions: 500));
            analysis.Opportunities.AddRange(Enumerable.Range(0, 5)
                .Select(i => new LicenceOpportunityRow { UserId = 100 + i, Department = "Legal", Recommended = true }));
            analysis.Opportunities.AddRange(Enumerable.Range(0, 2)
                .Select(i => new LicenceOpportunityRow { UserId = 200 + i, Department = "Facilities", Recommended = true }));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var usage = analysis.Summary.Unlicensed.UsageByDepartment;
            Assert.AreEqual("Legal", usage.Single().Label, "One person's interactions are not a department figure.");
            Assert.AreEqual(50d, usage.Single().Value);
            Assert.AreEqual(550, analysis.Summary.Unlicensed.Interactions, "The tenant total still counts everyone.");

            var candidates = analysis.Summary.OpportunityByDepartment;
            Assert.AreEqual("Legal", candidates.Single().Label);
            Assert.AreEqual(5d, candidates.Single().Value);
            Assert.AreEqual(7, analysis.Summary.RecommendedForLicence, "The tenant total still counts everyone.");
        }

        [TestMethod]
        public void DepartmentCandidateCounts_WithoutSeePii_NeverLetTheTotalLessTheCountsShownGiveBackAWithheldDepartment()
        {
            // The league table's rows and the candidate chart publish each department's count once it reaches five, beside
            // the tenant's recommended candidates. Sales 8 and Finance 6 shown, Legal's 2 withheld: 16 - 14 = 2 was
            // Legal's count, given back. For a reader without See PII the smallest count shown goes too.
            var analysis = new CopilotAdoptionAnalysis();
            foreach (var department in new[] { "Sales", "Finance", "Legal" })
            {
                analysis.LicensedUsers.AddRange(Enumerable.Range(0, 6)
                    .Select(i => Departmental($"{department.ToLowerInvariant()}{i}@contoso.com", department, 40)));
            }

            var id = 100;
            foreach (var (department, count) in new[] { ("Sales", 8), ("Finance", 6), ("Legal", 2) })
            {
                analysis.Opportunities.AddRange(Enumerable.Range(0, count)
                    .Select(i => new LicenceOpportunityRow { UserId = id++, Department = department, Recommended = true }));
            }

            new CopilotAdoptionService().FinaliseSummary(analysis);
            var summary = analysis.Summary;
            int? Count(IEnumerable<AdoptionSegmentRow> rows, string department) => rows.Single(r => r.Segment == department).RecommendedCandidates;

            Assert.AreEqual(16, summary.RecommendedForLicence);
            Assert.AreEqual(6, Count(summary.HabitByDepartment, "Finance"), "The control: with See PII, every count of five or more is shown.");
            Assert.IsNull(Count(summary.HabitByDepartment, "Legal"));
            CollectionAssert.AreEquivalent(new[] { "Sales", "Finance" }, summary.OpportunityByDepartment.Select(c => c.Label).ToList());

            var trimmed = summary.WithoutIndividualData();

            foreach (var rows in new[] { trimmed.HabitByDepartment, trimmed.AdoptionByDepartment })
            {
                Assert.IsNull(Count(rows, "Finance"), "Withheld, never 0: with the total it would give Legal's two back.");
                Assert.AreEqual(SmallGroupWithheldReasons.RevealsSmallerGroup, rows.Single(r => r.Segment == "Finance").RecommendedCandidatesWithheld);
                Assert.AreEqual(8, Count(rows, "Sales"), "One more is enough: the difference now holds eight people.");
                Assert.IsNull(Count(rows, "Legal"));
                Assert.IsNull(rows.Single(r => r.Segment == "Legal").RecommendedCandidatesWithheld, "Legal's own floor applies to every reader, as before.");
            }

            CollectionAssert.AreEqual(new[] { "Sales" }, trimmed.OpportunityByDepartment.Select(c => c.Label).ToList(),
                "The chart is a third place the count is shown, so it leaves Finance out too.");
            Assert.AreEqual(SmallGroupWithheldReasons.RevealsSmallerGroup, trimmed.OpportunityByDepartmentWithheld);
            Assert.AreEqual(16, trimmed.RecommendedForLicence, "The headline stays.");

            var shown = trimmed.HabitByDepartment.Concat(trimmed.AdoptionByDepartment)
                .Where(r => r.RecommendedCandidates.HasValue)
                .GroupBy(r => r.Segment)
                .Sum(g => g.First().RecommendedCandidates.Value);
            Assert.IsTrue(trimmed.RecommendedForLicence - shown >= 5, "The total less the counts shown holds at least five people.");

            Assert.AreEqual(6, Count(summary.HabitByDepartment, "Finance"), "The cached summary must never be edited for one reader.");
            Assert.AreEqual(2, summary.OpportunityByDepartment.Count);
            Assert.IsNull(summary.OpportunityByDepartmentWithheld);

            // Nothing to protect: with no department withheld and nothing left over, every count stays.
            var none = new CopilotAdoptionAnalysis();
            none.LicensedUsers.AddRange(analysis.LicensedUsers.Where(u => u.Department != "Legal"));
            none.Opportunities.AddRange(analysis.Opportunities.Where(o => o.Department != "Legal"));
            new CopilotAdoptionService().FinaliseSummary(none);
            Assert.AreSame(none.Summary.HabitByDepartment, none.Summary.WithoutIndividualData().HabitByDepartment);
        }

        [TestMethod]
        public void DepartmentBreakdowns_WithoutSeePii_LeaveOutTheSmallestListedDepartmentFromEveryView_WhenTheyLeaveOneOut()
        {
            // Sales 12, Support 8 and Finance 6 seat holders are listed; Legal's 3 are left out for every reader. The scored
            // seat holders less the departments listed - 29 - 26 - are Legal's three, given back with their figures. For a
            // reader without See PII the smallest listed department, Finance, goes too, from every view of the breakdown.
            var analysis = new CopilotAdoptionAnalysis();
            var id = 0;
            foreach (var (department, seats) in new[] { ("Sales", 12), ("Support", 8), ("Finance", 6), ("Legal", 3) })
            {
                analysis.LicensedUsers.AddRange(Enumerable.Range(0, seats)
                    .Select(i => Departmentalise(ActiveUser($"user{id++}@contoso.com", activeDays: 4, interactions: 20), department)));
            }

            new CopilotAdoptionService(new CopilotAdoptionOptions
            {
                AccountabilityDimension = CopilotAdoptionAccountabilityDimensions.Department,
            }).FinaliseSummary(analysis);
            var summary = analysis.Summary;

            var views = new (string Name, Func<CopilotAdoptionSummary, IEnumerable<string>> Shown)[]
            {
                ("adoption", s => s.AdoptionByDepartment.Select(r => r.Segment)),
                ("habit (the league table)", s => s.HabitByDepartment.Select(r => r.Segment)),
                ("intensity", s => s.IntensityByDepartment.Select(r => r.Segment)),
                ("accountability", s => s.AccountabilityRollup.Select(r => r.Segment)),
                ("licensed side", s => s.CombinedByDepartment.Where(r => r.LicensedUsers.HasValue).Select(r => r.Segment)),
            };

            foreach (var (name, shown) in views)
            {
                CollectionAssert.AreEquivalent(new[] { "Sales", "Support", "Finance" }, shown(summary).ToList(),
                    $"The control: with See PII every department of five or more is in the {name} view.");
            }

            Assert.IsNull(summary.SmallestGroupsWithheld);

            var trimmed = summary.WithoutIndividualData();

            foreach (var (name, shown) in views)
            {
                CollectionAssert.AreEquivalent(new[] { "Sales", "Support" }, shown(trimmed).ToList(),
                    $"Finance goes from the {name} view too, so no view shows a department another hides.");
            }

            var finance = trimmed.CombinedByDepartment.Single(r => r.Segment == "Finance");
            Assert.IsNull(finance.LicensedUsers, "Withheld, never 0.");
            Assert.IsNull(finance.LicensedActiveUsers);
            Assert.IsNull(finance.InteractionsPerLicensedUser);
            Assert.AreEqual(SmallGroupWithheldReasons.RevealsSmallerGroup, finance.LicensedWithheld);
            Assert.AreEqual(29, trimmed.ScoredUsers, "The headline stays.");
            Assert.AreEqual(9, trimmed.ScoredUsers - trimmed.AdoptionByDepartment.Sum(r => r.LicensedUsers),
                "The total less the departments shown now holds Finance's six as well as Legal's three.");
            CollectionAssert.AreEquivalent(
                new[] { CopilotAdoptionWithheldBreakdowns.Departments, CopilotAdoptionWithheldBreakdowns.Accountability },
                trimmed.SmallestGroupsWithheld);

            Assert.AreEqual(3, summary.AdoptionByDepartment.Count, "The cached summary must never be edited for one reader.");
            Assert.AreEqual(6, summary.CombinedByDepartment.Single(r => r.Segment == "Finance").LicensedUsers);
            Assert.IsNull(summary.CombinedByDepartment.Single(r => r.Segment == "Finance").LicensedWithheld);

            // Nothing left out, nothing more withheld: without Legal every department is listed.
            var none = new CopilotAdoptionAnalysis();
            none.LicensedUsers.AddRange(analysis.LicensedUsers.Where(u => u.Department != "Legal"));
            new CopilotAdoptionService().FinaliseSummary(none);
            var noneTrimmed = none.Summary.WithoutIndividualData();
            Assert.AreSame(none.Summary.AdoptionByDepartment, noneTrimmed.AdoptionByDepartment);
            Assert.AreSame(none.Summary.CombinedByDepartment, noneTrimmed.CombinedByDepartment);
            Assert.IsNull(noneTrimmed.SmallestGroupsWithheld);
        }

        [TestMethod]
        public void CountryAndOfficeBreakdowns_WithoutSeePii_LeaveOutTheirSmallestListedGroup_WhenTheyLeaveOneOut()
        {
            // Countries: the United Kingdom 10, Spain 7 and France 5 are listed, Portugal's 2 left out. Offices: Leeds 9,
            // Madrid 8 and Paris 5 listed, Lisbon's 2 left out. Each table leaves out its smallest listed group too.
            var analysis = new CopilotAdoptionAnalysis();
            var id = 0;
            foreach (var (country, office, seats) in new[]
            {
                ("United Kingdom", "Leeds", 9), ("United Kingdom", "Madrid", 1), ("Spain", "Madrid", 7),
                ("France", "Paris", 5), ("Portugal", "Lisbon", 2),
            })
            {
                analysis.LicensedUsers.AddRange(Enumerable.Range(0, seats).Select(i =>
                {
                    var user = ActiveUser($"user{id++}@contoso.com", activeDays: 4, interactions: 20);
                    user.Country = country;
                    user.OfficeLocation = office;
                    return user;
                }));
            }

            new CopilotAdoptionService(new CopilotAdoptionOptions
            {
                AccountabilityDimension = CopilotAdoptionAccountabilityDimensions.Office,
            }).FinaliseSummary(analysis);
            var summary = analysis.Summary;
            CollectionAssert.AreEquivalent(new[] { "United Kingdom", "Spain", "France" }, summary.AdoptionByCountry.Select(r => r.Segment).ToList());
            CollectionAssert.AreEquivalent(new[] { "Leeds", "Madrid", "Paris" }, summary.AccountabilityRollup.Select(r => r.Segment).ToList());

            var trimmed = summary.WithoutIndividualData();

            CollectionAssert.AreEquivalent(new[] { "United Kingdom", "Spain" }, trimmed.AdoptionByCountry.Select(r => r.Segment).ToList(),
                "France, the smallest listed, goes: 24 - 17 is now Portugal's two and France's five.");
            CollectionAssert.AreEquivalent(new[] { "Leeds", "Madrid" }, trimmed.AccountabilityRollup.Select(r => r.Segment).ToList(),
                "Paris, the smallest listed office, goes for the same reason.");
            CollectionAssert.AreEquivalent(
                new[] { CopilotAdoptionWithheldBreakdowns.Countries, CopilotAdoptionWithheldBreakdowns.Accountability },
                trimmed.SmallestGroupsWithheld);
            Assert.AreEqual(3, summary.AdoptionByCountry.Count, "The cached summary must never be edited for one reader.");
        }

        [TestMethod]
        public void UnlicensedSide_WithoutSeePii_LeavesOutTheSmallestListedDepartment_InTheTableAndTheUseByDepartmentChart()
        {
            // Unlicensed Copilot Chat users: Sales 10, Support 7 and Finance 6 are listed in the side-by-side table and the
            // chart of their use by department; Legal's 3 are withheld from the table and left out of the chart. The
            // tenant's 26 less the 23 shown would be Legal's three.
            var analysis = new CopilotAdoptionAnalysis();
            var id = 0;
            foreach (var (department, seats, chat) in new[] { ("Sales", 8, 10), ("Support", 6, 7), ("Finance", 6, 6), ("Legal", 6, 3) })
            {
                analysis.LicensedUsers.AddRange(Enumerable.Range(0, seats)
                    .Select(i => Departmentalise(ActiveUser($"seat{id++}@contoso.com", activeDays: 4, interactions: 20), department)));
                analysis.UnlicensedUsers.AddRange(Enumerable.Range(0, chat)
                    .Select(i => Unlicensed($"chat{id++}@contoso.com", department, activeDays: 3, interactions: 10)));
            }

            new CopilotAdoptionService().FinaliseSummary(analysis);
            var summary = analysis.Summary;
            Assert.IsNull(summary.CombinedByDepartment.Single(r => r.Segment == "Legal").UnlicensedActiveUsers, "Legal's three: withheld for every reader.");
            Assert.AreEqual(6, summary.CombinedByDepartment.Single(r => r.Segment == "Finance").UnlicensedActiveUsers);

            var trimmed = summary.WithoutIndividualData();

            var finance = trimmed.CombinedByDepartment.Single(r => r.Segment == "Finance");
            Assert.IsNull(finance.UnlicensedActiveUsers, "Withheld, never 0.");
            Assert.IsNull(finance.InteractionsPerUnlicensedUser);
            Assert.AreEqual(SmallGroupWithheldReasons.RevealsSmallerGroup, finance.UnlicensedWithheld);
            Assert.AreEqual(6, finance.LicensedUsers, "Its seat holders are another population, listed with every department.");
            CollectionAssert.AreEquivalent(new[] { "Sales", "Support" }, trimmed.Unlicensed.UsageByDepartment.Select(c => c.Label).ToList(),
                "The chart is the other view of the same people, so Finance goes from it too.");
            Assert.AreEqual(26, trimmed.Unlicensed.ActiveUsers, "The headline stays.");
            Assert.AreEqual(9, trimmed.Unlicensed.ActiveUsers - trimmed.CombinedByDepartment.Sum(r => r.UnlicensedActiveUsers ?? 0));
            CollectionAssert.Contains(trimmed.SmallestGroupsWithheld, CopilotAdoptionWithheldBreakdowns.UnlicensedDepartments);
            CollectionAssert.DoesNotContain(trimmed.SmallestGroupsWithheld, CopilotAdoptionWithheldBreakdowns.Departments,
                "Every department's seat holders are listed, so their tables are untouched.");

            Assert.AreEqual(3, summary.Unlicensed.UsageByDepartment.Count, "The cached summary must never be edited for one reader.");
            Assert.AreEqual(6, summary.CombinedByDepartment.Single(r => r.Segment == "Finance").UnlicensedActiveUsers);
        }

        [TestMethod]
        public void Breakdowns_WithoutSeePii_NeverLetATotalLessTheGroupsShownIsolateASmallGroup_AndEveryViewAgrees()
        {
            // Random tenants: departments of 0-15 seat holders and 0-11 unlicensed Chat users, in five countries, grouped
            // for accountability by department or by country. For a reader without See PII, in every breakdown and every
            // view of it, the total less the groups shown is nobody or at least five people; a group one view withholds no
            // other view shows; an average is shown for no group with one to four active people, and never leaves that few
            // behind it either; and the cached summary is never edited.
            var random = new Random(844);
            var countries = new[] { "United Kingdom", "Spain", "France", "Portugal", "Ireland" };
            for (var trial = 0; trial < 300; trial++)
            {
                var analysis = new CopilotAdoptionAnalysis();
                var id = 0;
                for (var d = random.Next(1, 14); d > 0; d--)
                {
                    var department = "Department " + d;
                    for (var i = random.Next(0, 16); i > 0; i--)
                    {
                        var user = Departmentalise(ActiveUser($"seat{id++}@contoso.com", activeDays: random.Next(0, 20), interactions: random.Next(0, 200)), department);
                        user.Country = countries[random.Next(countries.Length)];
                        analysis.LicensedUsers.Add(user);
                    }

                    for (var i = random.Next(0, 12); i > 0; i--)
                    {
                        analysis.UnlicensedUsers.Add(Unlicensed($"chat{id++}@contoso.com", department, activeDays: 3, interactions: 10));
                    }
                }

                var byDepartment = random.Next(2) == 0;
                new CopilotAdoptionService(new CopilotAdoptionOptions
                {
                    AccountabilityDimension = byDepartment
                        ? CopilotAdoptionAccountabilityDimensions.Department
                        : CopilotAdoptionAccountabilityDimensions.Country,
                }).FinaliseSummary(analysis);
                var summary = analysis.Summary;
                var cached = JsonConvert.SerializeObject(summary);

                var trimmed = summary.WithoutIndividualData();
                Assert.AreEqual(cached, JsonConvert.SerializeObject(summary), $"Trial {trial}: the cached summary must never be edited for one reader.");

                var rollup = trimmed.AccountabilityRollup.Select(r => (r.Segment, r.LicensedUsers));
                var none = Enumerable.Empty<(string, int)>();
                AssertNoSmallComplement($"Trial {trial}, seat holders by department", trimmed.ScoredUsers,
                    trimmed.AdoptionByDepartment.Select(r => (r.Segment, r.LicensedUsers)),
                    trimmed.HabitByDepartment.Select(r => (r.Segment, r.LicensedUsers)),
                    trimmed.CombinedByDepartment.Where(r => r.LicensedUsers > 0).Select(r => (r.Segment, r.LicensedUsers.Value)),
                    byDepartment ? rollup : none);
                AssertNoSmallComplement($"Trial {trial}, seat holders by department (intensity)", trimmed.ScoredUsers - trimmed.UsageReportSourcedUsers,
                    trimmed.IntensityByDepartment.Select(r => (r.Segment, r.LicensedUsers)));
                AssertNoSmallComplement($"Trial {trial}, seat holders by country", trimmed.ScoredUsers,
                    trimmed.AdoptionByCountry.Select(r => (r.Segment, r.LicensedUsers)),
                    byDepartment ? none : rollup);
                AssertNoSmallComplement($"Trial {trial}, unlicensed users by department", trimmed.Unlicensed.ActiveUsers,
                    trimmed.CombinedByDepartment.Where(r => r.UnlicensedActiveUsers > 0).Select(r => (r.Segment, r.UnlicensedActiveUsers.Value)),
                    trimmed.Unlicensed.UsageByDepartment.Select(c => (c.Label, c.People)));

                // The same for the people who make each average: the active seat holders, not every seat. An intensity
                // point holds a score too, so it is read with the scores as well as with the interactions.
                void AssertAverages(string breakdown, int total, params IEnumerable<(string Name, int People)>[] views)
                {
                    foreach (var (name, people) in views.SelectMany(v => v))
                        Assert.IsFalse(people > 0 && people < 5, $"Trial {trial}, {breakdown}: {name} shows an average of {people} people.");
                    AssertNoSmallComplement($"Trial {trial}, {breakdown}", total, views);
                }

                IEnumerable<(string, int)> Scored(IEnumerable<AdoptionSegmentRow> rows) =>
                    rows.Where(r => r.AverageAdoptionScore.HasValue).Select(r => (r.Segment, r.ActiveUsers));
                if (trimmed.LicensedActivityWithheld != true)
                {
                    AssertAverages("active seat holders by department", trimmed.ActiveUsers, Scored(trimmed.AdoptionByDepartment),
                        Scored(trimmed.HabitByDepartment), trimmed.IntensityByDepartment.Select(r => (r.Segment, r.ActiveUsers)),
                        byDepartment ? Scored(trimmed.AccountabilityRollup) : none);
                    AssertAverages("active seat holders by country", trimmed.ActiveUsers, Scored(trimmed.AdoptionByCountry),
                        byDepartment ? none : Scored(trimmed.AccountabilityRollup));
                    AssertAverages("audited seat holders by department", summary.AuditActiveUsers,
                        trimmed.IntensityByDepartment.Select(r => (r.Segment, r.ActiveUsers)),
                        trimmed.CombinedByDepartment.Where(r => r.InteractionsPerLicensedUser.HasValue).Select(r => (r.Segment, r.LicensedAuditActivePeople)));
                }

                // Every view agrees: the departments this reader is not shown are one set, gone from every seat-holder view,
                // the licensed side included, and nothing else in those views changes - but for a point whose averages are
                // withheld, which leaves its chart while the department stays in the tables.
                var departmentViews = new Func<CopilotAdoptionSummary, IEnumerable<string>>[]
                {
                    s => s.AdoptionByDepartment.Select(r => r.Segment),
                    s => s.HabitByDepartment.Select(r => r.Segment),
                    s => s.IntensityByDepartment.Select(r => r.Segment),
                    s => s.CombinedByDepartment.Where(r => r.LicensedUsers > 0).Select(r => r.Segment),
                };
                var withheld = departmentViews.SelectMany(view => view(summary))
                    .Except(departmentViews.SelectMany(view => view(trimmed)))
                    .ToList();
                var fewActive = trimmed.SmallestGroupsWithheld?.Contains(CopilotAdoptionWithheldBreakdowns.FewActiveDepartments) == true;
                foreach (var view in departmentViews)
                {
                    if (fewActive && view == departmentViews[2])
                    {
                        CollectionAssert.IsSubsetOf(view(trimmed).ToList(), view(summary).Except(withheld).ToList());
                        continue;
                    }

                    CollectionAssert.AreEquivalent(view(summary).Except(withheld).ToList(), view(trimmed).ToList(), $"Trial {trial}: every view agrees.");
                }

                Assert.AreEqual(withheld.Count > 0, trimmed.SmallestGroupsWithheld?.Contains(CopilotAdoptionWithheldBreakdowns.Departments) == true,
                    $"Trial {trial}: the summary says when a department is withheld, and only then.");
                Assert.IsTrue(withheld.Count <= 2, $"Trial {trial}: one department more than the floor leaves out, or one per population that needs it.");
            }
        }

        /// <summary>
        /// Each view on its own, and every view together, against the total beside them: the total less the groups shown
        /// is nobody, or at least five people - never one to four, which would be a small group's figures given back. A
        /// view that lists nobody leaves the total itself, the headline every reader is given.
        /// </summary>
        private static void AssertNoSmallComplement(string breakdown, int total, params IEnumerable<(string Name, int People)>[] views)
        {
            foreach (var view in views.Append(views.SelectMany(v => v)))
            {
                var shown = view
                    .GroupBy(g => g.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                    .Sum(g => g.Max(x => x.People));
                if (shown == 0) continue;

                var leftOver = total - shown;
                Assert.IsFalse(leftOver > 0 && leftOver < 5, $"{breakdown}: the total less the groups shown is {leftOver} people.");
            }
        }

        [TestMethod]
        public void MedianIsReportedAlongsideTheMean()
        {
            // A handful of Champions pulls the mean up and makes adoption look healthier than it is.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(new[]
            {
                ScoredUser("a@contoso.com", 0, AdoptionBand.NeverUsed),
                ScoredUser("b@contoso.com", 0, AdoptionBand.NeverUsed),
                ScoredUser("c@contoso.com", 0, AdoptionBand.NeverUsed),
                ScoredUser("d@contoso.com", 100, AdoptionBand.Champion),
                ScoredUser("e@contoso.com", 100, AdoptionBand.Champion),
            });

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(40, analysis.Summary.AverageAdoptionScore);
            Assert.AreEqual(0, analysis.Summary.MedianAdoptionScore,
                "The median exposes what the mean hides: most of this population is not using Copilot at all.");
        }

        [TestMethod]
        public void Median_HandlesEvenAndEmptyPopulations()
        {
            Assert.AreEqual(0, CopilotAdoptionScoring.Median(new double[0]));
            Assert.AreEqual(30, CopilotAdoptionScoring.Median(new double[] { 10, 50 }));
            Assert.AreEqual(50, CopilotAdoptionScoring.Median(new double[] { 10, 50, 90 }));
        }

        [TestMethod]
        public void PercentagesNeverDivideByZero()
        {
            var analysis = new CopilotAdoptionAnalysis();
            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(0, analysis.Summary.AdoptionRatePct);
            Assert.AreEqual(0, analysis.Summary.HabitRatePct);
            Assert.IsNull(analysis.Summary.CoworkAdoptionPct);
            Assert.AreEqual(0, CopilotAdoptionScoring.Percentage(5, 0));
        }

        [TestMethod]
        public void RatesDivideByTheUsersActuallyAnalysed_NotTheSeatCount()
        {
            // The failure this guards against is arithmetic, not cosmetic. If the detail query hits its
            // row cap and the rates still divide by the seat count, a 200,000-seat tenant scored 50,000
            // deep can never report adoption above 25% however healthy it really is - and the funnel
            // opens with a 75% drop that is purely an artefact of how many rows were read.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 10).Select(i => ScoredUser($"u{i}@contoso.com", 80, AdoptionBand.Champion)));

            // Ten users analysed, but the tenant holds forty seats.
            analysis.Summary.LicensedUsers = 40;

            new CopilotAdoptionService().FinaliseSummary(analysis);
            var summary = analysis.Summary;

            Assert.AreEqual(40, summary.LicensedUsers, "The true seat count must be preserved.");
            Assert.AreEqual(10, summary.ScoredUsers);
            Assert.AreEqual(100, summary.AdoptionRatePct,
                "All ten analysed users are active, so adoption is 100% of what was measured - not 25%.");
            Assert.AreEqual(100, summary.HabitRatePct);

            Assert.AreEqual(10, summary.Funnel.First().Value,
                "The funnel must open at the analysed population, or stage one to stage two shows a fake collapse.");

            Assert.IsTrue(
                summary.Warnings.Any(w => w.Contains("40") && w.Contains("10")),
                "A capped analysis must say so, naming both the seat count and the analysed count.");
        }

        [TestMethod]
        public void CappedAnalysisWarning_NamesTheOldestRecordBias()
        {
            // The denominator warning was true but incomplete: ORDER BY u.id makes the capped set
            // reproducible, not representative. New joiners and recently-onboarded subsidiaries are the
            // first people excluded, and they are exactly the population most likely to be never-used.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(
                Enumerable.Range(0, 10).Select(i => ScoredUser($"u{i}@contoso.com", 80, AdoptionBand.Champion)));
            analysis.Summary.LicensedUsers = 40;

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.IsTrue(
                analysis.Summary.Warnings.Any(w =>
                    w.Contains("oldest user records") && w.Contains("newest joiners")),
                "A capped analysis must say the subset is biased towards older directory records, not merely smaller.");
        }

        [TestMethod]
        public void WhenEveryLicensedUserIsAnalysed_TheDenominatorsAreIdentical()
        {
            // The normal case must be untouched by the fix above.
            var analysis = SampleAnalysis();
            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(analysis.Summary.LicensedUsers, analysis.Summary.ScoredUsers);
            Assert.AreEqual(50, analysis.Summary.AdoptionRatePct);
            Assert.IsFalse(
                analysis.Summary.Warnings.Any(w => w.Contains("could be analysed")),
                "An uncapped analysis must not carry a truncation warning.");
        }

        [TestMethod]
        public void AgentInteractionsPerUser_UsesTheSameWindowForBothSidesOfTheRatio()
        {
            // The inventory reads a long history so a dormant agent is still visible, but the agent-user
            // count is scoped to the reporting period. Summing the history-wide interaction total and
            // dividing it by that user count inflated a headline KPI by the ratio of the two windows -
            // roughly four times at the default settings.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.FromUtc = Now.AddDays(-28);

            var user = ScoredUser("power@contoso.com", 80, AdoptionBand.Champion);
            user.AgentsUsed = 1;
            analysis.LicensedUsers.Add(user);
            analysis.Summary.LicensedUsers = 1;

            var agent = Agent("Contoso Expenses Agent", users: 1, interactions: 1000, appsUsed: 1);
            agent.WindowInteractions = 40;
            analysis.Agents.Add(agent);
            analysis.AgentPeriodUsage = new AgentPeriodUsage
                { ActiveAgents = 1, Interactions = 40, AgentUsers = 1, LicensedAgentUsers = 1 };

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(40L, analysis.Summary.Agents.AgentInteractions,
                "The headline interaction count must be the in-period figure, not the whole history.");
            Assert.AreEqual(40, analysis.Summary.Agents.InteractionsPerAgentUser.Value, 0.01,
                "Numerator and denominator must share the reporting window.");
        }

        [TestMethod]
        public void AgentHeadlineFigures_ForAPastRange_DescribeThePeriodNotTheLatestWeeks()
        {
            // A past range: the inventory reads up to now, so its agents look "active" since the period
            // started and their window interactions are the latest weeks'. Divided by the PERIOD's agent
            // users that gave a ratio belonging to no period. The period's own read must win.
            var options = new CopilotAdoptionOptions { UsesExplicitDates = true };
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.FromUtc = Now.AddDays(-200);
            analysis.Summary.DataSources.AuditAvailable = true;

            for (var i = 0; i < 3; i++)
            {
                var user = ScoredUser($"agentuser{i}@contoso.com", 80, AdoptionBand.Champion);
                user.AgentsUsed = 1;
                analysis.LicensedUsers.Add(user);
            }
            analysis.Summary.LicensedUsers = 3;

            var latest = Agent("Contoso Expenses Agent", users: 40, interactions: 5000, appsUsed: 2);
            latest.WindowInteractions = 1000;
            analysis.Agents.Add(latest);
            analysis.Agents.Add(Agent("Contoso Travel Agent", users: 10, interactions: 900, appsUsed: 1));
            analysis.AgentPeriodUsage = new AgentPeriodUsage
                { ActiveAgents = 1, Interactions = 60, AgentUsers = 3, LicensedAgentUsers = 3 };

            new CopilotAdoptionService(options).FinaliseSummary(analysis);
            var estate = analysis.Summary.Agents;

            Assert.AreEqual(1, estate.ActiveAgents, "Agents used in the period, not the inventory's agents.");
            Assert.AreEqual(60L, estate.AgentInteractions, "The period's interactions, not the latest weeks'.");
            Assert.AreEqual(3, estate.AgentUsers);
            Assert.AreEqual(20d, estate.InteractionsPerAgentUser.Value, 0.01, "Both sides of the ratio describe the period.");
            Assert.AreEqual(2, estate.KnownAgents, "The inventory itself is still today's.");
            Assert.IsFalse(analysis.Summary.WarningDetails.Any(d => d.Key == CopilotAdoptionWarningKeys.AgentPeriodFiguresUnavailable));
        }

        [TestMethod]
        public void AgentHeadlineFigures_ForAPastRangeTheAuditLogDoesNotHold_AreBlankAndSaySo()
        {
            // Only today's inventory exists: its figures must not stand in for the period's, and the reader is
            // told why the tiles are blank.
            var options = new CopilotAdoptionOptions { UsesExplicitDates = true };
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.FromUtc = Now.AddDays(-400);
            analysis.Summary.DataSources.AuditAvailable = false;
            analysis.Agents.Add(Agent("Contoso Expenses Agent", users: 40, interactions: 5000, appsUsed: 2));

            new CopilotAdoptionService(options).FinaliseSummary(analysis);
            var estate = analysis.Summary.Agents;

            Assert.IsNull(estate.ActiveAgents, "Not measured, not the inventory's count.");
            Assert.IsNull(estate.AgentInteractions);
            Assert.IsNull(estate.InteractionsPerAgentUser);
            Assert.AreEqual(1, estate.KnownAgents);
            Assert.AreEqual(1, analysis.Summary.WarningDetails.Count(d => d.Key == CopilotAdoptionWarningKeys.AgentPeriodFiguresUnavailable));
            AssertWarningDetailsMatchEnglish(analysis.Summary);
        }

        [TestMethod]
        public void AgentHeadlineFigures_ForAPastRangeWhosePeriodReadFailed_AreBlankWithoutClaimingNoHistory()
        {
            // The audit log holds the period but its read failed: the couldNotLoad warning already says so,
            // and "holds nothing for this period" would be untrue.
            var options = new CopilotAdoptionOptions { UsesExplicitDates = true };
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.FromUtc = Now.AddDays(-200);
            analysis.Summary.DataSources.AuditAvailable = true;
            analysis.Agents.Add(Agent("Contoso Expenses Agent", users: 40, interactions: 5000, appsUsed: 2));

            new CopilotAdoptionService(options).FinaliseSummary(analysis);

            Assert.IsNull(analysis.Summary.Agents.ActiveAgents);
            Assert.IsNull(analysis.Summary.Agents.InteractionsPerAgentUser);
            Assert.IsFalse(analysis.Summary.WarningDetails.Any(d => d.Key == CopilotAdoptionWarningKeys.AgentPeriodFiguresUnavailable));
        }

        [TestMethod]
        public void AgentPeriodUsage_MeasuredZeroHasNoPerPersonRatio()
        {
            var analysis = new CopilotAdoptionAnalysis { AgentPeriodUsage = new AgentPeriodUsage() };

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(0, analysis.Summary.Agents.ActiveAgents);
            Assert.AreEqual(0, analysis.Summary.Agents.AgentUsers);
            Assert.AreEqual(0, analysis.Summary.Agents.LicensedAgentUsers);
            Assert.AreEqual(0L, analysis.Summary.Agents.AgentInteractions);
            Assert.IsNull(analysis.Summary.Agents.InteractionsPerAgentUser,
                "Zero people is not a measured zero interactions per person.");
        }

        [TestMethod]
        public void ConcentrationAndSegments_CountAUserWithPromptsButNoDayBreakdown()
        {
            // Microsoft's usage report can supply a prompt count with no per-day breakdown. Scoring
            // treats that as active; several downstream views tested active days alone and silently
            // dropped those users, so the headline and the breakdowns disagreed about the population.
            var analysis = new CopilotAdoptionAnalysis();
            var reportOnly = ScoredUser("reportonly@contoso.com", 40, AdoptionBand.Developing);
            reportOnly.Interactions = 30;
            reportOnly.ActiveDays = 0;
            reportOnly.Department = "Finance";

            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 5)
                .Select(i => Departmentalise(ActiveUser($"u{i}@contoso.com", 10, 50), "Finance")));
            analysis.LicensedUsers.Add(reportOnly);
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(6, analysis.Summary.Concentration.Sum(b => b.Users),
                "A user with prompts but no day breakdown is active, and must be ranked.");

            var finance = analysis.Summary.IntensityByDepartment.Single();
            Assert.AreEqual(6, finance.ActiveUsers,
                "The intensity view must count the same active population as the headline figures.");
        }

        [TestMethod]
        public void MixedSignalSources_DoNotAddMicrosoftPromptsToAuditInteractionTotals()
        {
            // A report-sourced row stores Microsoft's prompt count in Interactions because that is what
            // the per-user score used. Adding it to audit interaction counts publishes one number with
            // two units, and the same unit mix used to leak into concentration, intensity, score profiles
            // and the licensed/unlicensed segment comparison.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.LicensedUsers = 12;

            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 6)
                .Select(i =>
                {
                    var row = Departmentalise(ActiveUser($"audit{i}@contoso.com", activeDays: 5, interactions: 10), "Finance");
                    row.SignalSource = CopilotAdoptionScoring.SignalSourceAudit;
                    return row;
                }));

            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 6)
                .Select(i =>
                {
                    var row = Departmentalise(ActiveUser($"report{i}@contoso.com", activeDays: 18, interactions: 1000), "Finance");
                    row.SignalSource = CopilotAdoptionScoring.SignalSourceUsageReport;
                    row.ReportPrompts = 1000;
                    row.ReportActiveDays = 18;
                    return row;
                }));

            analysis.UnlicensedUsers.AddRange(Enumerable.Range(0, 6)
                .Select(i => Unlicensed($"chat{i}@contoso.com", "Finance", activeDays: 10, interactions: 100)));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(6, analysis.Summary.UsageReportSourcedUsers);
            Assert.AreEqual(50, analysis.Summary.UsageReportSourcedUserPct);
            Assert.AreEqual(60, analysis.Summary.TotalInteractions,
                "Only audit interactions may appear in the licensed interaction total.");
            Assert.AreEqual(6, analysis.Summary.Concentration.Sum(b => b.Users),
                "Usage concentration is an audit-interaction distribution, not a prompt distribution.");
            Assert.AreEqual(6, analysis.Summary.ScoreProfiles.Single(p => p.Label == "Typical active user").Users,
                "The depth profile is interaction-derived, so report-prompt rows must not dilute it.");

            var financeIntensity = analysis.Summary.IntensityByDepartment.Single(r => r.Segment == "Finance");
            Assert.AreEqual(6, financeIntensity.ActiveUsers,
                "The intensity plot is interactions per audit active day; report-prompt rows must be disclosed, not mixed.");
            Assert.AreEqual(2, financeIntensity.ActionsPerActiveDay);

            var financeCombined = analysis.Summary.CombinedByDepartment.Single(r => r.Segment == "Finance");
            Assert.AreEqual(12, financeCombined.LicensedUsers);
            Assert.AreEqual(5, financeCombined.InteractionsPerLicensedUser,
                "The comparison keeps all seats in the denominator but counts only audit interactions in the numerator.");

            Assert.IsTrue(
                analysis.Summary.Warnings.Any(w => w.Contains("Microsoft prompt counts are not added")),
                "The summary must disclose that a visible share of rows came from a different source.");
            AssertWarningDetailsMatchEnglish(analysis.Summary);
            Assert.IsTrue(
                analysis.Summary.WarningDetails.Any(d =>
                    d.Key == CopilotAdoptionWarningKeys.UsageReportSourcedUsers
                    && Convert.ToInt32(d.Values["count"]) == 6
                    && Convert.ToDouble(d.Values["percentage"]) == 50d),
                "The translated warning needs the raw count and percentage, not a pre-formatted English string.");
        }

        [TestMethod]
        public void ReportPeriodMismatch_ExcludesReportSourcedRowsFromReclaimableSeats()
        {
            // We choose exclusion rather than linear normalisation for reclaim decisions. Normalising a
            // D7/D90/D180 Microsoft prompt window into the selected window would still be inferring an
            // absence of use for the exact users whose audit signal is already suspect; excluding them
            // is conservative and avoids taking a licence from someone the fallback says may be active.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.LicensedUsers = 2;
            analysis.Summary.DataSources.CopilotUsageReportPeriodDays = 90;

            var auditNever = ScoredUser("audit-never@contoso.com", 0, AdoptionBand.NeverUsed);
            auditNever.SignalSource = CopilotAdoptionScoring.SignalSourceAudit;

            var reportNever = ScoredUser("report-never@contoso.com", 0, AdoptionBand.NeverUsed);
            reportNever.SignalSource = CopilotAdoptionScoring.SignalSourceUsageReport;

            analysis.LicensedUsers.Add(auditNever);
            analysis.LicensedUsers.Add(reportNever);

            new CopilotAdoptionService(new CopilotAdoptionOptions { WindowDays = 28 }).FinaliseSummary(analysis);

            Assert.IsTrue(analysis.Summary.UsageReportWindowMismatch);
            Assert.AreEqual(2, analysis.Summary.NeverUsedUsers,
                "The band breakdown still describes the scored rows and carries the source warning.");
            Assert.AreEqual(1, analysis.Summary.ReclaimableSeats,
                "A report-sourced row from a mismatched Microsoft period must not be counted as a licence to reclaim.");
            Assert.IsTrue(
                analysis.Summary.Warnings.Any(w => w.Contains("pinned Copilot usage-report period is D90")),
                "The conservative exclusion must be visible in the summary warnings.");

            // The figures must still tie out. Excluding rows from the reclaim headline while the band
            // breakdown keeps counting them leaves a gap the reader cannot account for, and a number
            // that does not reconcile loses the argument however defensible the reason behind it.
            Assert.AreEqual(1, analysis.Summary.ReclaimSeatsHeldBackForWindowMismatch,
                "The held-back seats must be published, not silently dropped.");
            AssertReclaimArithmeticTiesOut(analysis.Summary);
            Assert.IsTrue(
                analysis.Summary.Warnings.Any(w => w.Contains("held back for window mismatch")),
                "The warning must name the reconciling figure so the gap is explainable on screen.");
            AssertWarningDetailsMatchEnglish(analysis.Summary);
            Assert.IsTrue(
                analysis.Summary.WarningDetails.Any(d =>
                    d.Key == CopilotAdoptionWarningKeys.UsageReportWindowMismatch
                    && Convert.ToInt32(d.Values["reportDays"]) == 90
                    && Convert.ToInt32(d.Values["analysisDays"]) == 28),
                "The translated mismatch warning needs both window lengths as numbers.");
        }

        [TestMethod]
        public void ReclaimArithmeticTiesOut_WithConfidenceTiersAndAWindowMismatchAtTheSameTime()
        {
            // The two hold-back mechanisms were built on separate branches and had never met: confidence
            // tiering parks review/excluded seats, and a Microsoft report-period mismatch parks
            // report-sourced seats. They compose, and the composition is what a reader actually sees, so
            // this asserts the published figures still reconcile with BOTH active at once.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.LicensedUsers = 7;
            analysis.Summary.DataSources.CopilotUsageReportPeriodDays = 90;

            // Probable, audit-sourced: the only unambiguously reclaimable idle seat here.
            var auditProbable = ScoredUser("audit-probable@contoso.com", 0, AdoptionBand.NeverUsed);
            auditProbable.SignalSource = CopilotAdoptionScoring.SignalSourceAudit;

            // Probable on the tier, but scored from Microsoft's report over a period that is not the
            // selected window - held back by the second mechanism.
            //
            // NOTE: Score() cannot currently produce this combination. It only prefers the report when
            // the report has a non-zero signal, and a non-zero signal makes the user active in the
            // window, so a report-sourced row is never idle and therefore never "probable". The row is
            // constructed directly here because the hold-back is defence-in-depth against exactly that
            // rule changing - see ReportSourcedRows_AreNeverIdle_SoTheMismatchHoldBackIsDefenceInDepth,
            // which pins the reachability fact itself.
            var reportProbable = ScoredUser("report-probable@contoso.com", 0, AdoptionBand.NeverUsed);
            reportProbable.SignalSource = CopilotAdoptionScoring.SignalSourceUsageReport;

            // Dormant: review-only, held back by the first mechanism.
            var dormant = ScoredUser("dormant@contoso.com", 0, AdoptionBand.Dormant);
            dormant.SignalSource = CopilotAdoptionScoring.SignalSourceAudit;

            // Inside the grace period: review-only, held back by the first mechanism.
            var tooNew = ScoredUser("too-new@contoso.com", 0, AdoptionBand.NeverUsed);
            tooNew.SignalSource = CopilotAdoptionScoring.SignalSourceAudit;
            tooNew.AccountCreatedUtc = Now.AddDays(-5);
            tooNew.TenureStartUtc = tooNew.AccountCreatedUtc;
            tooNew.DaysSinceTenureStart = 5;
            tooNew.TooNewToJudge = true;

            // Admin exclusion: held back by the first mechanism, still a licensed seat.
            var excluded = ScoredUser("excluded@contoso.com", 0, AdoptionBand.NeverUsed);
            excluded.SignalSource = CopilotAdoptionScoring.SignalSourceAudit;
            excluded.ReclaimExclusionReason = "shared mailbox";
            excluded.ReclaimExcludedBy = "admin@contoso.com";

            // Disabled but was active right up to the day it was disabled. Certain reclaim, and the
            // reason the identity needs a term for reclaimable seats that are NOT idle.
            var disabledButActive = ScoredUser("disabled-active@contoso.com", 82, AdoptionBand.Champion);
            disabledButActive.SignalSource = CopilotAdoptionScoring.SignalSourceAudit;
            disabledButActive.AccountEnabled = false;

            // A healthy user, to prove nothing here depends on the population being all-idle.
            var healthy = ScoredUser("healthy@contoso.com", 70, AdoptionBand.Established);
            healthy.SignalSource = CopilotAdoptionScoring.SignalSourceAudit;

            analysis.LicensedUsers.AddRange(new[]
            {
                auditProbable, reportProbable, dormant, tooNew, excluded, disabledButActive, healthy,
            });

            foreach (var user in analysis.LicensedUsers)
            {
                CopilotAdoptionScoring.ApplyReclaimEligibility(user);
                user.RecommendedActionCode = CopilotAdoptionScoring.RecommendedActionCode(user);
            }

            new CopilotAdoptionService(new CopilotAdoptionOptions { WindowDays = 28 }).FinaliseSummary(analysis);

            var summary = analysis.Summary;

            Assert.IsTrue(summary.UsageReportWindowMismatch, "Both mechanisms must be live for this test to mean anything.");
            Assert.AreEqual(4, summary.NeverUsedUsers);
            Assert.AreEqual(1, summary.DormantUsers);

            Assert.AreEqual(1, summary.ReclaimCertainSeats, "The disabled account, even though it was active.");
            Assert.AreEqual(2, summary.ReclaimProbableSeats, "The two established-tenure never-used accounts.");
            Assert.AreEqual(2, summary.ReclaimReviewSeats, "Dormant and too-new.");
            Assert.AreEqual(1, summary.ReclaimExcludedUsers);

            Assert.AreEqual(1, summary.ReclaimSeatsHeldBackForWindowMismatch,
                "Only the report-sourced probable seat is held back for the window mismatch.");
            Assert.AreEqual(3, summary.ReclaimSeatsHeldBackForReview,
                "Dormant, too-new and admin-excluded idle seats are held back by the tiering.");
            Assert.AreEqual(1, summary.ReclaimSeatsFromActiveBands,
                "The disabled-but-active seat is reclaimable without being never-used or dormant.");

            Assert.AreEqual(2, summary.ReclaimableSeats,
                "Certain + probable, minus the report-sourced row on a mismatched window.");

            AssertReclaimArithmeticTiesOut(summary);
        }

        [TestMethod]
        public void ReclaimArithmeticTiesOut_ForPastRangeFormerSeatHolders()
        {
            var analysis = new CopilotAdoptionAnalysis();
            var formerDisabled = ScoredUser("former-disabled@contoso.com", 0, AdoptionBand.NeverUsed);
            formerDisabled.AccountEnabled = false;
            formerDisabled.HoldsSeatToday = false;
            var formerDormant = ScoredUser("former-dormant@contoso.com", 0, AdoptionBand.Dormant);
            formerDormant.HoldsSeatToday = false;

            analysis.LicensedUsers.AddRange(new[] { formerDisabled, formerDormant });
            foreach (var user in analysis.LicensedUsers)
            {
                CopilotAdoptionScoring.ApplyReclaimEligibility(user);
                user.RecommendedActionCode = CopilotAdoptionScoring.RecommendedActionCode(user);
            }

            new CopilotAdoptionService(new CopilotAdoptionOptions { UsesExplicitDates = true }).FinaliseSummary(analysis);

            Assert.AreEqual(0, analysis.Summary.DisabledLicensedUsers,
                "Former seat holders disabled today must not be labelled as disabled accounts still holding a licence.");
            Assert.AreEqual(0, analysis.Summary.ReclaimSeatsHeldBackForReview,
                "Former seat holders are not review-only seats: there is no seat left to review.");
            Assert.AreEqual(2, analysis.Summary.ReclaimSeatsNoLongerHeld,
                "Idle former seat holders are the explicit non-reclaimable term that keeps the displayed identity exact.");
            AssertReclaimArithmeticTiesOut(analysis.Summary);
        }

        /// <summary>
        /// The one identity the Copilot Adoption reclaim figures must always satisfy, whichever hold-back
        /// mechanisms happen to be active. A reclaim headline that cannot be reconciled against the band
        /// breakdown on screen loses a licence argument however defensible the reason behind it.
        /// </summary>
        private static void AssertReclaimArithmeticTiesOut(CopilotAdoptionSummary summary)
        {
            Assert.AreEqual(
                summary.NeverUsedUsers + summary.DormantUsers + summary.ReclaimSeatsFromActiveBands,
                summary.ReclaimableSeats
                    + summary.ReclaimSeatsHeldBackForWindowMismatch
                    + summary.ReclaimSeatsHeldBackForReview
                    + summary.ReclaimSeatsNoLongerHeld,
                "NeverUsed + Dormant + ReclaimSeatsFromActiveBands must equal "
                + "ReclaimableSeats + ReclaimSeatsHeldBackForWindowMismatch + ReclaimSeatsHeldBackForReview + ReclaimSeatsNoLongerHeld.");
        }

        private static void AssertWarningDetailsMatchEnglish(CopilotAdoptionSummary summary)
        {
            Assert.AreEqual(summary.Warnings.Count, summary.WarningDetails.Count,
                "Structured warning details must stay index-aligned with the compatibility English warnings.");

            for (var i = 0; i < summary.Warnings.Count; i++)
            {
                Assert.AreEqual(
                    summary.Warnings[i],
                    CopilotAdoptionWarnings.RenderEnglish(summary.WarningDetails[i].Key, summary.WarningDetails[i].Values),
                    "The structured warning must render back to the English compatibility string at the same index.");
            }
        }

        [TestMethod]
        public void WarningTemplates_RenderTheLegacyEnglishCompatibilityText()
        {
            var cases = new Dictionary<string, Tuple<Dictionary<string, object>, string>>
            {
                { CopilotAdoptionWarningKeys.NoLicenceInformation, Case("No licence information has been imported, so Copilot licences cannot be identified. Enable the user metadata import to use this tool.") },
                { CopilotAdoptionWarningKeys.NoCopilotLicences, Case("No Microsoft 365 Copilot licences were found in this tenant. Adoption cannot be reported until at least one Copilot licence is assigned and the user import has run.") },
                { CopilotAdoptionWarningKeys.CopilotBackfillPending, Case("Some Copilot interactions have not finished being upgraded to the new reporting format, so every Copilot figure below is currently too low. This repairs itself automatically on the next few import cycles - re-run this report once the importer has caught up. If it persists, check that the Office 365 activity importer web job is running.") },
                { CopilotAdoptionWarningKeys.CopilotUsageReportConcealed, Case("This tenant has 'concealed user information' enabled, so Microsoft's per-user Copilot report returns hashed identities and cannot be used. Per-user figures below come from the Copilot audit log, which is unaffected by that setting.") },
                { CopilotAdoptionWarningKeys.NoCopilotData, Case("Neither the Copilot audit import nor Microsoft's Copilot usage report has any data for this period, so every licensed user will appear as unused. Check the Health page before acting on these numbers.") },
                { CopilotAdoptionWarningKeys.AuditMissingUsingUsageReport, Case("The Copilot audit import has no data for this period, so per-user engagement is derived from Microsoft's own usage report. That report covers Microsoft's aggregation window rather than the period selected here, and excludes unlicensed Copilot Chat use entirely.") },
                // The two cap warnings are the one deliberate English change here: dev interpolated the caps
                // with no format ("capped at 5000 agents"); they now group thousands like every other count
                // in these warnings ("5,000"). Every other expected string is dev's text verbatim.
                { CopilotAdoptionWarningKeys.AgentInventoryCapped, Case("The agent inventory was capped at 1,234 agents, so the agent figures are a floor rather than a total.", "maxAgents", 1234) },
                { CopilotAdoptionWarningKeys.AgentReachTooLarge, Case("More than 1,000,000 combinations of agent and person were used in this period, so agent breadth, depth and reach were not calculated rather than calculated from part of them.", "maxRows", 1000000) },
                { CopilotAdoptionWarningKeys.UnlicensedUsageCapped, Case("Unlicensed Copilot usage was capped at 1,234 users, so those figures are a floor rather than a total.", "maxUsers", 1234) },
                { CopilotAdoptionWarningKeys.LicensedUserDetailCapped, Case("Only the first 1,234 licensed users were analysed. The figures below therefore describe that subset, not the whole tenant. The subset is ordered by internal user id for reproducibility, so the oldest user records are over-represented and the newest user records are excluded first.", "maxUsers", 1234) },
                { CopilotAdoptionWarningKeys.LicensedUsersSubset, Case("This tenant holds 5,000 Copilot licences, but only 1,234 users could be analysed in one pass. Every rate and breakdown below describes those 1,234 users, not the whole tenant - they are not tenant-wide figures and must not be quoted as such. Because the drill-down query is ordered by internal user id, the oldest user records are over-represented and the newest joiners or newly onboarded subsidiaries are excluded first; the subset is reproducible, but not representative.", "licensedUsers", 5000, "scoredUsers", 1234) },
                { CopilotAdoptionWarningKeys.ScopedLicensedUsersNotAnalysed, Case("The analysis covers only the first 50,000 of this tenant's Copilot licence holders, and this view selects licence holders beyond that limit (1,234 of them), so every figure below leaves them out. The limit follows internal user id, so it is the newest user records that are missed, and a filtered view can be made up largely or entirely of them. Treat these figures as a partial count of this view, not as its total.", "count", 1234, "maxUsers", 50000) },
                { CopilotAdoptionWarningKeys.LicenceOpportunitiesNoSources, Case("Licence opportunities need either the Copilot audit import or the Microsoft 365 usage reports. Neither has data, so no candidates can be identified.") },
                { CopilotAdoptionWarningKeys.LicenceCandidatesAuditOnly, Case("The Microsoft 365 usage reports are not available, so licence candidates are ranked only on unlicensed Copilot Chat use. Heavy Microsoft 365 users who have never tried Copilot will not appear.") },
                { CopilotAdoptionWarningKeys.CoworkReadinessNoSources, Case("Cowork readiness needs the Copilot audit import or the Microsoft 365 usage reports. Neither has data for this period, so no readiness assessment is possible.") },
                { CopilotAdoptionWarningKeys.CoworkM365UsageMissing, Case("The Microsoft 365 workload reports are unverified. Coordination load and workload-fit classifications are unavailable, not zero. Check daily usage-report imports and durable runtime state.") },
                { CopilotAdoptionWarningKeys.WorkloadCoverageUnverified, Case("Daily import outcomes do not verify every workload for the assessed period. Missing values are unknown, not zero. Workload-fit classifications are withheld. Licence estimates can use available activity with a partial-data caveat; Cowork forecasts remain withheld. Legacy completion stamps cannot establish this coverage.") },
                // #692 changed these two on purpose: neither may name Microsoft's Cowork usage report, which this
                // product cannot read, and the coworkUsageReportMissing warning about that report is gone.
                { CopilotAdoptionWarningKeys.CoworkAuditMissing, Case("The Copilot audit import has no data for this period. Cowork interactions come only from the Copilot audit log, so nobody can be shown as already using Cowork, and everyone is assessed on coordination load and Copilot fluency alone.") },
                { CopilotAdoptionWarningKeys.UsageReportSourcedUsers, Case("1 licensed user (50.0%) were scored from Microsoft's Copilot usage report because the audit import had no per-user signal for them. Their Microsoft prompt counts are not added to audit interaction totals, concentration, intensity or licensed/unlicensed interaction comparisons.", "count", 1, "userPlural", string.Empty, "percentage", 50d) },
                                { CopilotAdoptionWarningKeys.LicenceHistoryUnavailableForRange, Case("Licence assignment history is not available yet, so this date range is scored against today's Copilot seat holders. People who held a seat during the range but no longer hold one are missing, and people licensed only after the range may be included.") },
                { CopilotAdoptionWarningKeys.LicenceHistoryPartialForRange, Case("Licence assignment history starts on 1 Jan 2026. Seat holders before that date are reconstructed from seeded rows held at the first history refresh, so people whose seat was removed earlier are missing, and people first licensed after the selected period may be included from the range start.", "historyStart", new DateTime(2026, 1, 1)) },
                { CopilotAdoptionWarningKeys.PastRangeNamedListsHidden, Case("This period does not end today, so named reclaim and recommendation lists and their exports are hidden. Counts remain visible; named action lists are only shown for periods ending today.") },
                { CopilotAdoptionWarningKeys.CurrentOrgDataForPastRange, Case("Department, manager, country, office, company, account status and reclaim exclusions are today's values, not historical values for the selected period.") },
                { CopilotAdoptionWarningKeys.AgentInventoryAsOfNow, Case("The agent inventory - the agents listed, their health verdicts and agent use by department - remains an as-of-now view even when the reporting period is historical. Active agents, agent users and interactions per agent user describe the selected period.") },
                { CopilotAdoptionWarningKeys.AgentPeriodFiguresUnavailable, Case("The Copilot audit log holds nothing for this period, so its active agents, agent interactions and interactions per agent user are left blank rather than taken from the agent inventory, which describes the latest weeks and not this period.") },
                { CopilotAdoptionWarningKeys.UsageReportWindowMismatch, Case("Microsoft's pinned Copilot usage-report period is D90, but this analysis window is D28. A report whose last activity predates this window supplies historical evidence only, not current activity or habit. Other report-sourced rows retain report-native counters: an in-window or missing last-activity date does not establish how many prompts or active days belong to this window. These rows remain in the population rather than becoming never used. A report-sourced PROBABLE reclaim is held back for window mismatch, outside reclaimable-seat totals; certain (disabled-account) seats are not, because disabling is not an inference from absent use.", "reportDays", 90, "analysisDays", 28) },
                { CopilotAdoptionWarningKeys.CoworkEligibilityUnknown, Case("Cowork use is shown as a number of people, not as a percentage. Working out a percentage needs the number of people allowed to use Cowork. That is decided by your spending policies that include Cowork, not by the number of Copilot licences, and this tool can't read those policies. The Cowork entry in the Microsoft 365 admin centre (Agents > All Agents) no longer controls access, so it isn't used as a substitute. This is expected and needs no action.") },
                { CopilotAdoptionWarningKeys.PurchasedSeatsUnknown, Case("Purchased and unassigned Copilot seats are unknown because Graph subscribedSkus/prepaidUnits has not been imported. Grant Organization.Read.All and rerun the user metadata import; the report deliberately does not show zero for unassigned seats when the purchase inventory is missing.") },
                { CopilotAdoptionWarningKeys.SkuSeatMismatch, Case("Purchased and assigned Copilot seats disagree for Contoso Copilot SKU: Graph reports 1,234 purchased but 1,200 assigned, so unassigned seats are shown as Unknown rather than zero.", "skuName", "Contoso Copilot SKU", "purchased", 1234, "assigned", 1200) },
                { CopilotAdoptionWarningKeys.CoworkFluencyMissingAll, Case("Cowork readiness was measured, but the licensed-user analysis it takes Copilot fluency from did not complete, so the tab could not be scored. This is NOT a missing usage report import - the Cowork signals imported fine. Check the Health page and re-run.") },
                { CopilotAdoptionWarningKeys.CoworkFluencyPartial, Case("Cowork readiness: 1,234 of 5,678 seat holders were scored without a Copilot fluency figure, because they fall outside the 2,000-row licensed-user analysis this tab joins against. Their fluency reads as 0 rather than as unknown, so they band lower than they should - most will show as \"build fluency first\". Treat the tier of those rows as unreliable; the rest of the tab is unaffected.", "withoutFluency", 1234, "total", 5678, "maxLicensed", 2000) },
                { CopilotAdoptionWarningKeys.CoworkSliceNotAssessed, Case("Cowork readiness scores at most 50,000 seat holders, ranked by coordination load (when the Copilot audit log is imported, anyone it shows already using Cowork is taken first), and this tenant reached that limit. Nobody in this filtered population made the list, so there is nothing to show here. This is NOT a missing import: the Cowork assessment ran. Widen the filter, or read the Cowork tab for the whole tenant.", "maxUsers", 50000) },
                { CopilotAdoptionWarningKeys.CoworkReadinessCapped, Case("Cowork readiness scores at most 50,000 seat holders, ranked by coordination load (when the Copilot audit log is imported, anyone it shows already using Cowork is taken first), and this tenant reached that limit. Every count on this tab describes the seat holders who made the list, not all of them; those left out are the ones with the least coordination load, who are the least likely Cowork candidates.", "maxUsers", 50000) },
                { CopilotAdoptionWarningKeys.CoworkSliceBeyondLicensedCap, Case("Cowork readiness can't be scored for this view: every seat holder in it that the Cowork assessment reached (1,234) falls outside the 50,000-row licensed-user analysis this tab takes Copilot fluency from. That limit follows internal user id, so it is the newest user records that are missed, and a filtered view can be made up entirely of them. This is NOT a failed import or query - both ran. Read the Cowork tab for the whole tenant, or widen the filter.", "total", 1234, "maxLicensed", 50000) },
                { CopilotAdoptionWarningKeys.CouldNotLoad, Case("Could not load licensed user detail: timeout", "description", "licensed user detail", "query", "LicensedUserDetail", "message", "timeout") },
            };

            CollectionAssert.AreEquivalent(
                CopilotAdoptionWarnings.EnglishTemplates.Keys.ToList(),
                cases.Keys.ToList(),
                "Every structured warning key needs a golden English compatibility assertion.");

            foreach (var entry in cases)
            {
                Assert.AreEqual(
                    entry.Value.Item2,
                    CopilotAdoptionWarnings.RenderEnglish(entry.Key, entry.Value.Item1),
                    entry.Key);
            }
        }

        private static Tuple<Dictionary<string, object>, string> Case(string expected, params object[] values)
        {
            var dictionary = new Dictionary<string, object>(StringComparer.Ordinal);
            for (var i = 0; i < values.Length; i += 2)
            {
                dictionary[(string)values[i]] = values[i + 1];
            }
            return Tuple.Create(dictionary, expected);
        }

        [TestMethod]
        public void TenureProration_HasNoCliffAtTheGracePeriodOnALongWindow()
        {
            // Proration answers "how many active days could this person even have had?", which depends
            // on the reporting window - not on the reclaim grace period, which answers the different
            // question "is this seat too new to take away?".
            //
            // Tying the two together put a cliff at the grace boundary on every window longer than it:
            // on a 180-day report a 29-day-old account was measured against about 13 active days and a
            // 30-day-old one against 77, so somebody using Copilot every working day since joining was
            // scored as a light user for having existed one day longer.
            foreach (var windowDays in new[] { 7, 28, 90, 180 })
            {
                var options = new CopilotAdoptionOptions { WindowDays = windowDays };
                var fullTarget = CopilotAdoptionScoring.TargetActiveDays(options);
                // Seeded from age 0, not from zero: the target has a deliberate floor of 1 active day,
                // so the very first value is a floor rather than a step.
                var previous = CopilotAdoptionScoring.TargetActiveDaysForTenure(
                    new LicensedUserUsageRow { AccountCreatedUtc = Now }, Now, options);

                for (var age = 1; age <= windowDays + 5; age++)
                {
                    var row = new LicensedUserUsageRow { AccountCreatedUtc = Now.AddDays(-age) };
                    var target = CopilotAdoptionScoring.TargetActiveDaysForTenure(row, Now, options);

                    Assert.IsTrue(target >= previous,
                        $"D{windowDays}: the expected-active-days target must never fall as an account gets older (age {age}).");

                    Assert.IsTrue(target <= fullTarget + 0.001,
                        $"D{windowDays}: proration must never exceed the full-window target (age {age}).");

                    // No step bigger than one window-day's worth of target. A cliff shows up here.
                    var maxStep = (fullTarget / windowDays) + 0.001;
                    Assert.IsTrue(target - previous <= maxStep,
                        $"D{windowDays}: target jumped from {previous} to {target} at age {age} - that is a cliff, not proration.");

                    previous = target;
                }

                var established = new LicensedUserUsageRow { AccountCreatedUtc = Now.AddDays(-(windowDays + 1)) };
                Assert.AreEqual(
                    CopilotAdoptionScoring.TargetActiveDays(options),
                    CopilotAdoptionScoring.TargetActiveDaysForTenure(established, Now, options),
                    0.001,
                    $"D{windowDays}: an account older than the window must use the full target, so the metric stays comparable.");
            }
        }

        [TestMethod]
        public void Opportunities_RankProvenDemandAboveAHigherScoringInferredCandidate()
        {
            // The SQL sorts proven-demand candidates into the row cap first; sorting on score alone in
            // memory would undo that in the list the reader actually sees. It is not an edge case: the
            // Copilot component is worth 35 and the recommendation bar is 50, so a proven-demand user
            // with no other Microsoft 365 activity scores BELOW a merely busy one by construction.
            var proven = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                UserId = 1,
                UserPrincipalName = "proven@contoso.com",
                UnlicensedCopilotInteractions = 9,
                UnlicensedCopilotActiveDays = 6,
            });

            var busy = CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                UserId = 2,
                UserPrincipalName = "busy@contoso.com",
                TeamsMessages = 60,
                TeamsMeetings = 30,
                EmailsSent = 90,
                EmailsRead = 90,
            });

            Assert.AreEqual(CopilotAdoptionScoring.OpportunityTiers.ProvenDemand, proven.QualificationTier);
            Assert.IsTrue(busy.OpportunityScore > proven.OpportunityScore,
                "The premise of this test is that the inferred candidate scores higher.");

            var sorted = CopilotAdoptionExports.Apply(
                new[] { busy, proven },
                new LicenceOpportunityQuery { SortBy = LicenceOpportunitySortFields.Score, SortDescending = true });

            Assert.AreEqual("proven@contoso.com", sorted[0].UserPrincipalName,
                "Evidence must outrank inference in the default ordering, not just in the SQL row cap.");
        }

        [TestMethod]
        public void AnExclusionThatWasRenewed_IsNotReportedAsExpired()
        {
            // The expired lookup matches any exclusion whose review date has passed. A user who was
            // excluded, allowed to lapse and then excluded again is currently excluded - reporting them
            // as expired as well sends an admin back to a decision somebody already re-made.
            var sql = CopilotAdoptionSql.LicensedUsersSql(
                new[] { 1 }, new[] { 2 }, includeCopilotReport: true);

            StringAssert.Contains(
                sql,
                "CASE WHEN expired.user_id IS NOT NULL AND exclusion.excluded_utc IS NULL THEN 1 ELSE 0 END",
                "ReclaimExclusionExpired must be false while an active exclusion exists for the same user.");

            StringAssert.Contains(
                sql,
                "NULLIF(LTRIM(RTRIM(exclusion.reason)), N'')",
                "A blank reason must still count as an exclusion, or the seat is offered for reclaim anyway.");
        }

        [TestMethod]
        public void AWindowMismatch_NeverHoldsBackADisabledAccount()
        {
            // A disabled account holding a seat is a CERTAIN reclaim - it is not an inference from an
            // absence of recorded use, so a Microsoft report-period technicality has no bearing on it.
            //
            // This is the case the mismatch hold-back actually reaches, and before it was restricted to
            // probable seats it held back exactly the wrong rows: a leaver's seat vanished from the
            // reclaim headline because Microsoft's report period was D90 and the reader had picked D28,
            // while the row itself still said "Reclaim - the account is disabled".
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.LicensedUsers = 2;
            analysis.Summary.DataSources.CopilotUsageReportPeriodDays = 90;

            var disabledReportSourced = ScoredUser("disabled-report@contoso.com", 60, AdoptionBand.Established);
            disabledReportSourced.AccountEnabled = false;
            disabledReportSourced.SignalSource = CopilotAdoptionScoring.SignalSourceUsageReport;

            var idleAudit = ScoredUser("idle-audit@contoso.com", 0, AdoptionBand.NeverUsed);
            idleAudit.SignalSource = CopilotAdoptionScoring.SignalSourceAudit;

            analysis.LicensedUsers.AddRange(new[] { disabledReportSourced, idleAudit });
            foreach (var user in analysis.LicensedUsers)
            {
                CopilotAdoptionScoring.ApplyReclaimEligibility(user);
                user.RecommendedActionCode = CopilotAdoptionScoring.RecommendedActionCode(user);
            }

            new CopilotAdoptionService(new CopilotAdoptionOptions { WindowDays = 28 }).FinaliseSummary(analysis);

            var summary = analysis.Summary;
            Assert.IsTrue(summary.UsageReportWindowMismatch);
            Assert.AreEqual(1, summary.ReclaimCertainSeats);
            Assert.AreEqual(0, summary.ReclaimSeatsHeldBackForWindowMismatch,
                "A disabled seat is certain, not inferred, so a report-period mismatch must not hold it back.");
            Assert.AreEqual(2, summary.ReclaimableSeats,
                "Both the disabled seat and the audit-sourced never-used seat remain reclaimable.");
            Assert.AreEqual(CopilotAdoptionScoring.AdoptionActionCodes.Reclaim, disabledReportSourced.RecommendedActionCode,
                "The row-level advice and the headline must agree about a disabled seat.");
            AssertReclaimArithmeticTiesOut(summary);
        }

        [TestMethod]
        public void ReportSourcedRows_AreNeverIdle_SoTheMismatchHoldBackIsDefenceInDepth()
        {
            // Pins the reachability fact the hold-back's scope depends on. Score() only prefers
            // Microsoft's report when the report carries a non-zero signal, and a non-zero signal makes
            // the user active in the window - so a report-sourced row can never band never-used or
            // dormant, and therefore can never be "probable".
            //
            // If the source-selection rule is ever relaxed (for example to mark a user report-sourced
            // when the audit import is unavailable even though the report is empty), this test fails and
            // whoever changed it has to decide deliberately what the reclaim hold-back should then do -
            // rather than discovering that a dormant guard has quietly come alive.
            var nowUtc = Now;

            var reportOnly = CopilotAdoptionScoring.Score(
                new LicensedUserUsageRow
                {
                    UserId = 1,
                    UserPrincipalName = "report-only@contoso.com",
                    AccountEnabled = true,
                    AccountCreatedUtc = nowUtc.AddDays(-400),
                    ReportPrompts = 12,
                    ReportActiveDays = 4,
                    ReportLastActivityUtc = nowUtc.AddDays(-2),
                },
                WindowStart,
                nowUtc,
                auditAvailable: false);

            Assert.AreEqual(CopilotAdoptionScoring.SignalSourceUsageReport, reportOnly.SignalSource);
            Assert.IsTrue(reportOnly.Band > AdoptionBand.Dormant,
                "A report-sourced row is only ever produced when the report shows activity, so it cannot be idle.");

            var noSignalAnywhere = CopilotAdoptionScoring.Score(
                new LicensedUserUsageRow
                {
                    UserId = 2,
                    UserPrincipalName = "no-signal@contoso.com",
                    AccountEnabled = true,
                    AccountCreatedUtc = nowUtc.AddDays(-400),
                    ReportPrompts = 0,
                    ReportActiveDays = 0,
                },
                WindowStart,
                nowUtc,
                auditAvailable: false);

            Assert.AreEqual(CopilotAdoptionScoring.SignalSourceAudit, noSignalAnywhere.SignalSource,
                "With nothing from either source the row stays audit-sourced, which is why the window-mismatch "
                + "hold-back cannot reach it. See the deferred item in the pull request.");
            Assert.AreEqual(AdoptionBand.NeverUsed, noSignalAnywhere.Band);
        }

        [TestMethod]
        public void WithoutAWindowMismatch_NoSeatsAreHeldBack()
        {
            // The reconciling figure must be zero in the normal case, not merely ignored - otherwise a
            // non-zero value would be indistinguishable from an unset one.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.LicensedUsers = 2;
            analysis.Summary.DataSources.CopilotUsageReportPeriodDays = 28;

            var auditNever = ScoredUser("audit-never@contoso.com", 0, AdoptionBand.NeverUsed);
            auditNever.SignalSource = CopilotAdoptionScoring.SignalSourceAudit;
            var reportNever = ScoredUser("report-never@contoso.com", 0, AdoptionBand.NeverUsed);
            reportNever.SignalSource = CopilotAdoptionScoring.SignalSourceUsageReport;
            analysis.LicensedUsers.Add(auditNever);
            analysis.LicensedUsers.Add(reportNever);

            new CopilotAdoptionService(new CopilotAdoptionOptions { WindowDays = 28 }).FinaliseSummary(analysis);

            Assert.IsFalse(analysis.Summary.UsageReportWindowMismatch);
            Assert.AreEqual(2, analysis.Summary.ReclaimableSeats,
                "With matching windows a report-sourced idle seat is still an idle seat.");
            Assert.AreEqual(0, analysis.Summary.ReclaimSeatsHeldBackForWindowMismatch);
        }

        #endregion

        #region Explainability: the options must survive serialisation

        [TestMethod]
        public void EveryTuningValue_IsSerialisedInCamelCase()
        {
            // The UI states the formula behind every figure using the options the API returns. Without
            // an explicit camelCase JsonProperty the client reads `undefined` for every threshold and
            // the entire "How this is calculated" tab renders as "NaN% of the score" - which is exactly
            // the regression this test exists to stop happening again.
            var json = Newtonsoft.Json.Linq.JObject.Parse(
                Newtonsoft.Json.JsonConvert.SerializeObject(CopilotAdoptionOptions.Default));

            var propertyNames = json.Properties().Select(p => p.Name).ToList();

            // Counted from the model rather than against a magic offset, so the guard keeps its meaning
            // as properties are added: every public instance property that is not explicitly ignored
            // must appear. A derived value (WorkbookUserRows, which only clamps another option) carries
            // [JsonIgnore] precisely so it does not become a second, PascalCase row in the payload.
            var expected = typeof(CopilotAdoptionOptions)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetCustomAttribute<Newtonsoft.Json.JsonIgnoreAttribute>() == null)
                .ToList();

            CollectionAssert.AreEquivalent(
                expected.Select(p => p.GetCustomAttribute<Newtonsoft.Json.JsonPropertyAttribute>()?.PropertyName ?? p.Name).ToList(),
                propertyNames,
                "Every tuning property must be serialised, and nothing else should appear.");

            foreach (var name in propertyNames)
            {
                Assert.IsTrue(
                    char.IsLower(name[0]),
                    $"'{name}' is serialised in PascalCase; the client reads camelCase and would show NaN.");
            }

            // Spot-check the values the methodology tab quotes directly.
            Assert.AreEqual(0.5, (double)json["frequencyWeight"]);
            Assert.AreEqual(75, (double)json["championScore"]);
            Assert.AreEqual(50, (double)json["opportunityRecommendScore"]);
            Assert.AreEqual(35, (double)json["opportunityUnlicensedCopilotWeight"]);
            Assert.AreEqual(28, (int)json["habitBucketNormalisationDays"]);
            Assert.AreEqual(CopilotAdoptionAccountabilityDimensions.DirectManager, (string)json["accountabilityDimension"]);
            Assert.AreEqual(CopilotAdoptionGuidanceCatalogue.Version, (string)json["guidanceCatalogueVersion"]);
        }

        [TestMethod]
        public void GuidanceCatalogue_AttributesMicrosoftLinksToEveryActionExceptSustain()
        {
            var deadUrls = new[]
            {
                "https://adoption.microsoft.com/en-us/" + "scenarios/",
                "https://adoption.microsoft.com/en-us/copilot/" + "plan/",
                "https://adoption.microsoft.com/en-us/copilot/" + "adopt/",
                "https://adoption.microsoft.com/en-us/copilot/" + "essential-guide/",
                "https://aka.ms/" + "CopilotAdoptionPlaybook",
                // Renders the WorkLab home page with HTTP 200 for any path, so it reads as working to a
                // link checker while never showing the report (#643).
                "https://www.microsoft.com/en-us/worklab/work-trend-index/" + "2026/annual-report",
            };

            Assert.AreEqual(CopilotAdoptionGuidanceCatalogue.ExpectedLinkCount, CopilotAdoptionGuidanceCatalogue.All.Count,
                "The scheduled link checker relies on this count so a parser miss fails loudly instead of skipping a link.");

            foreach (var code in CopilotAdoptionScoring.AllActionCodes
                .Where(c => c != CopilotAdoptionScoring.AdoptionActionCodes.Sustain))
            {
                var links = CopilotAdoptionGuidanceCatalogue.ForAction(code);
                Assert.IsTrue(links.Count > 0, $"{code} has no Microsoft guidance link.");
                Assert.IsTrue(links.All(l => l.Publisher == "Microsoft"), $"{code} has an unattributed link.");
                Assert.IsTrue(links.All(l => l.CatalogueVersion == CopilotAdoptionGuidanceCatalogue.Version),
                    $"{code} has a link from the wrong catalogue version.");
                Assert.IsTrue(links.All(l => !string.IsNullOrWhiteSpace(l.ExpectedTitle)),
                    $"{code} has a link without a content-check title.");
            }

            var unlicensedLinks = CopilotAdoptionGuidanceCatalogue.ForAction(CopilotAdoptionGuidanceCatalogue.UnlicensedActionCode);
            Assert.IsTrue(unlicensedLinks.Count > 0, "Unlicensed licence-opportunity guidance is missing.");
            Assert.IsTrue(unlicensedLinks.All(l => l.Publisher == "Microsoft"));
            Assert.AreEqual(0, CopilotAdoptionGuidanceCatalogue.ForAction(CopilotAdoptionScoring.AdoptionActionCodes.Sustain).Count,
                "Sustain is deliberately not linked: no action is needed.");

            var allUrls = CopilotAdoptionGuidanceCatalogue.All.Select(l => l.Url).ToList();
            foreach (var deadUrl in deadUrls)
            {
                CollectionAssert.DoesNotContain(allUrls, deadUrl);
            }
        }

        [TestMethod]
        public void GuidanceCatalogue_EveryResourceHasOneStableTitleKey()
        {
            var all = CopilotAdoptionGuidanceCatalogue.All;
            Assert.IsTrue(all.All(l => !string.IsNullOrWhiteSpace(l.TitleKey)),
                "Every link needs a titleKey: the portal translates the title through it and would otherwise show English on a Spanish page.");
            Assert.IsTrue(all.All(l => System.Text.RegularExpressions.Regex.IsMatch(l.TitleKey, "^[a-z][A-Za-z0-9]*$")),
                "Title keys are part of a catalog key path, so they must be plain camelCase identifiers.");

            // One key per resource: the same resource attached to several actions keeps its key, and two
            // resources never share one, or the portal would show one resource under the other's name.
            foreach (var byKey in all.GroupBy(l => l.TitleKey))
            {
                Assert.AreEqual(1, byKey.Select(l => l.Title).Distinct().Count(), $"{byKey.Key} names more than one title.");
                Assert.AreEqual(1, byKey.Select(l => l.Url).Distinct().Count(), $"{byKey.Key} points at more than one URL.");
            }
            foreach (var byUrl in all.GroupBy(l => l.Url))
            {
                Assert.AreEqual(1, byUrl.Select(l => l.TitleKey).Distinct().Count(), $"{byUrl.Key} has more than one titleKey.");
            }
        }

        [TestMethod]
        public void GuidanceCatalogue_LinksThe2026WorkTrendIndexAsGuidanceForCoachAndAdvocate()
        {
            const string WorkTrendIndex2026 =
                "https://www.microsoft.com/en-us/worklab/work-trend-index/agents-human-agency-and-the-opportunity-for-every-organization";
            const string FrontierFirmResources = "https://www.microsoft.com/en-us/worklab/frontier-firm-resources";

            foreach (var code in new[] { CopilotAdoptionScoring.AdoptionActionCodes.Coach, CopilotAdoptionScoring.AdoptionActionCodes.Advocate })
            {
                CollectionAssert.Contains(CopilotAdoptionGuidanceCatalogue.ForAction(code).Select(l => l.Url).ToList(), WorkTrendIndex2026,
                    $"{code} should carry the 2026 Work Trend Index.");
            }
            CollectionAssert.Contains(
                CopilotAdoptionGuidanceCatalogue.ForAction(CopilotAdoptionScoring.AdoptionActionCodes.Advocate).Select(l => l.Url).ToList(),
                FrontierFirmResources);

            // Guidance, not a benchmark (#547): the report is attached as reading for the people running an
            // action, never to an action that judges a person against the report's numbers.
            var reportActions = CopilotAdoptionGuidanceCatalogue.All
                .Where(l => l.Url == WorkTrendIndex2026 || l.Url == FrontierFirmResources)
                .Select(l => l.ActionCode)
                .Distinct()
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToList();
            CollectionAssert.AreEqual(
                new[] { CopilotAdoptionScoring.AdoptionActionCodes.Advocate, CopilotAdoptionScoring.AdoptionActionCodes.Coach }
                    .OrderBy(c => c, StringComparer.Ordinal).ToList(),
                reportActions);
        }

        [TestMethod]
        public void ActionPlan_AttachesGuidanceToActionNotEveryRow()
        {
            var analysis = new CopilotAdoptionAnalysis
            {
                LicensedUsers =
                {
                    new LicensedUserAdoptionRow { RecommendedActionCode = CopilotAdoptionScoring.AdoptionActionCodes.Coach },
                    new LicensedUserAdoptionRow { RecommendedActionCode = CopilotAdoptionScoring.AdoptionActionCodes.Coach },
                },
            };

            new CopilotAdoptionService(new CopilotAdoptionOptions { WindowDays = 28 }).FinaliseSummary(analysis);

            var coach = analysis.Summary.ActionPlan.Single(a => a.Code == CopilotAdoptionScoring.AdoptionActionCodes.Coach);
            Assert.AreEqual(2, coach.Users);
            Assert.IsTrue(coach.GuidanceLinks.Count > 0);
            Assert.AreEqual(
                coach.GuidanceLinks.Select(l => l.Url).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                coach.GuidanceLinks.Count,
                "The same guidance URL should appear once on the action card, not once per row.");
        }

        [TestMethod]
        public void CsvExports_CarryGuidanceOnEveryRelevantRow()
        {
            var licensedCsv = CsvSerialiser.ToCsv(
                new[]
                {
                    new LicensedUserAdoptionRow
                    {
                        UserPrincipalName = "adele@contoso.com",
                        RecommendedActionCode = CopilotAdoptionScoring.AdoptionActionCodes.Coach,
                        RecommendedActionLabel = CopilotAdoptionScoring.ActionLabel(CopilotAdoptionScoring.AdoptionActionCodes.Coach),
                        RecommendedAction = "Build a first habit.",
                    },
                },
                CopilotAdoptionExports.LicensedUserColumns());

            StringAssert.Contains(licensedCsv, "Microsoft guidance resources");
            StringAssert.Contains(licensedCsv, "Copilot Academy");
            StringAssert.Contains(licensedCsv, "https://aka.ms/copilot-academy");

            var opportunitiesCsv = CsvSerialiser.ToCsv(
                new[] { new LicenceOpportunityRow { UserPrincipalName = "alex@contoso.com", Rationale = "Proven demand." } },
                CopilotAdoptionExports.LicenceOpportunityColumns());

            StringAssert.Contains(opportunitiesCsv, "Microsoft Copilot Readiness Report");
            StringAssert.Contains(opportunitiesCsv, "https://aka.ms/Copilot/ImplementationSummaryGuide");
        }

        #endregion

        #region Habit buckets

        [TestMethod]
        public void HabitBuckets_MeanTheSameThingWhicheverPeriodIsSelected()
        {
            // 12 active days is a near-daily habit over 28 days and an occasional one over 90. Without
            // normalisation the same tile would silently change meaning when the reader changed the
            // period drop-down - the sort of thing nobody notices until a decision has been made on it.
            var over28 = CopilotAdoptionScoring.NormalisedActiveDaysPerMonth(12, 28);
            var over90 = CopilotAdoptionScoring.NormalisedActiveDaysPerMonth(12, 90);

            Assert.AreEqual(12, over28, 0.01);
            Assert.AreEqual(3.73, over90, 0.01);
            Assert.AreEqual("Frequent", CopilotAdoptionScoring.HabitBucketFor(over28));
            Assert.AreEqual("Infrequent", CopilotAdoptionScoring.HabitBucketFor(over90));
        }

        [TestMethod]
        public void AUserWithNoActivity_IsNotCalledInfrequent()
        {
            // They are a reclaimable seat, which is a much more expensive problem. Folding them into
            // "infrequent" would hide it inside a bucket that looks like light-but-real usage.
            Assert.IsNull(CopilotAdoptionScoring.HabitBucketFor(0));
            Assert.AreEqual("Infrequent", CopilotAdoptionScoring.HabitBucketFor(1));

            // One interaction in a 180-day window normalises to well under a day. It must still land in
            // a bucket rather than vanishing, because it is real activity.
            Assert.AreEqual(
                "Infrequent",
                CopilotAdoptionScoring.HabitBucketFor(CopilotAdoptionScoring.NormalisedActiveDaysPerMonth(1, 180)));
        }

        [TestMethod]
        public void BucketBoundaries_MatchTheirPrintedCaptions()
        {
            // The tiles are captioned "1-5 / 6-10 / 11-19 / 20+ active days a month". Because the
            // normalised figure is fractional, it is rounded to whole days first - otherwise a user on
            // 5.6 days would be filed under a caption that visibly excludes them.
            Assert.AreEqual("Infrequent", CopilotAdoptionScoring.HabitBucketFor(5.4));
            Assert.AreEqual("Moderate", CopilotAdoptionScoring.HabitBucketFor(5.6));
            Assert.AreEqual("Moderate", CopilotAdoptionScoring.HabitBucketFor(10.4));
            Assert.AreEqual("Frequent", CopilotAdoptionScoring.HabitBucketFor(10.6));
            Assert.AreEqual("Frequent", CopilotAdoptionScoring.HabitBucketFor(19.4));
            Assert.AreEqual("Daily", CopilotAdoptionScoring.HabitBucketFor(19.6));

            StringAssert.StartsWith(CopilotAdoptionScoring.HabitBucketRangeLabel("Infrequent"), "1-5");
            StringAssert.StartsWith(CopilotAdoptionScoring.HabitBucketRangeLabel("Moderate"), "6-10");
            StringAssert.StartsWith(CopilotAdoptionScoring.HabitBucketRangeLabel("Frequent"), "11-19");
            StringAssert.StartsWith(CopilotAdoptionScoring.HabitBucketRangeLabel("Daily"), "20+");
        }

        [TestMethod]
        public void HabitBucketShares_AreOfActiveUsersAndSumTo100()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(new[]
            {
                ActiveUser("daily@contoso.com", activeDays: 20, interactions: 200),
                ActiveUser("frequent@contoso.com", activeDays: 12, interactions: 60),
                ActiveUser("moderate@contoso.com", activeDays: 7, interactions: 21),
                ActiveUser("rare@contoso.com", activeDays: 2, interactions: 3),
                ScoredUser("never@contoso.com", 0, AdoptionBand.NeverUsed),
            });
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var buckets = analysis.Summary.HabitBuckets;
            CollectionAssert.AreEqual(
                CopilotAdoptionScoring.AllHabitBuckets.ToArray(),
                buckets.Select(b => b.Label).ToArray(),
                "Every bucket must appear, including the empty ones - an empty 'Daily' tile is the finding.");

            Assert.AreEqual(4, buckets.Sum(b => b.Users), "The never-used seat must not be bucketed.");
            Assert.AreEqual(100, buckets.Sum(b => b.SharePct), 0.11);
            Assert.AreEqual(1, buckets.Single(b => b.Label == "Daily").Users);
            Assert.AreEqual(25, buckets.Single(b => b.Label == "Daily").SharePct, 0.01);
        }

        #endregion

        #region Enablement plan

        [TestMethod]
        public void EveryLicensedUser_GetsExactlyOneAction()
        {
            // The plan is only usable as a plan if the counts add up to the whole population - an admin
            // reads it as "these are all the jobs, and this is how big each one is".
            var analysis = SampleAnalysis();
            foreach (var user in analysis.LicensedUsers)
            {
                user.RecommendedActionCode = CopilotAdoptionScoring.RecommendedActionCode(user);
            }

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(
                analysis.Summary.LicensedUsers,
                analysis.Summary.ActionPlan.Sum(a => a.Users),
                "Every licensed user must be counted in exactly one action group.");
            Assert.IsTrue(analysis.Summary.ActionPlan.All(a => a.Users > 0), "Empty action groups are padding.");
            Assert.IsTrue(
                analysis.Summary.ActionPlan.All(a => !string.IsNullOrWhiteSpace(a.Description)),
                "Each action must explain itself once, since the per-row prose was removed.");
        }

        [TestMethod]
        public void TheActionTagAndTheExportedProse_NeverDisagree()
        {
            // The screen shows a two-word tag and the CSV carries the full sentence. If those two are
            // derived independently they will drift, and a department lead will act on prose that
            // contradicts the tag someone else filtered on.
            var cases = new[]
            {
                CopilotAdoptionScoring.Score(UsageRow(0, 0, 0, null), WindowStart, Now, auditAvailable: true),
                CopilotAdoptionScoring.Score(UsageRow(2, 1, 1, Now.AddDays(-1)), WindowStart, Now, auditAvailable: true),
                CopilotAdoptionScoring.Score(UsageRow(30, 6, 1, Now), WindowStart, Now, auditAvailable: true),
                CopilotAdoptionScoring.Score(UsageRow(100, 20, 1, Now), WindowStart, Now, auditAvailable: true),
                CopilotAdoptionScoring.Score(UsageRow(100, 20, 4, Now), WindowStart, Now, auditAvailable: true),
            };

            // The middle case must be the one that used to disagree: an Established user whose habit is
            // confined to a single surface is tagged "Broaden", so the sentence has to say Broaden too.
            Assert.IsTrue(
                cases.Any(c => c.RecommendedActionCode == CopilotAdoptionScoring.AdoptionActionCodes.Broaden),
                "This test is only meaningful if it covers the broaden case.");

            foreach (var scored in cases)
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(scored.RecommendedActionCode), $"{scored.Band} has no action code.");
                Assert.AreEqual(
                    CopilotAdoptionScoring.ActionLabel(scored.RecommendedActionCode),
                    scored.RecommendedActionLabel);
                StringAssert.StartsWith(
                    scored.RecommendedAction,
                    FirstWord(scored.RecommendedActionLabel),
                    $"The '{scored.RecommendedActionLabel}' tag must match the sentence exported for band {scored.Band}.");
            }
        }

        [TestMethod]
        public void EveryActionLabel_IsDistinctAndNamesTheStepToTake()
        {
            // The action column exists so an admin can group by it and say "these 76 need X". That
            // only works if two different interventions do not read as the same instruction. The
            // original "Coach" / "Grow" pair failed this: both are vague encouragement verbs, and a
            // reader had to know the band thresholds to tell them apart.
            var labels = CopilotAdoptionScoring.AllActionCodes
                .Select(CopilotAdoptionScoring.ActionLabel)
                .ToList();

            CollectionAssert.AllItemsAreUnique(labels.ToList(), "Two actions share a label.");

            foreach (var code in CopilotAdoptionScoring.AllActionCodes)
            {
                var label = CopilotAdoptionScoring.ActionLabel(code);
                Assert.IsFalse(string.IsNullOrWhiteSpace(label), $"'{code}' has no label.");
                Assert.IsFalse(
                    string.IsNullOrWhiteSpace(CopilotAdoptionScoring.ActionDescription(code)),
                    $"'{code}' has a label but no explanation of why anyone qualifies for it.");

                // A label that is a bare single word is almost always a state ("Coach", "Sustain")
                // rather than an instruction. The one exception would have to be argued for.
                Assert.IsTrue(
                    label.Split(' ').Length > 1,
                    $"'{label}' is a single word - say what to do, not what the user is.");
            }

            // No label may be wholly contained in another: that is the shape of a near-synonym pair.
            foreach (var a in labels)
            {
                foreach (var b in labels.Where(x => x != a))
                {
                    Assert.IsFalse(
                        b.IndexOf(a, StringComparison.OrdinalIgnoreCase) >= 0,
                        $"'{a}' is contained in '{b}' - these will read as the same action.");
                }
            }
        }

        #endregion

        #region Frequency vs intensity

        [TestMethod]
        public void IntensityPlot_SeparatesFrequentButShallowFromDeepButOccasional()
        {
            // The whole point of the chart: these two departments have identical adoption rates and
            // identical average scores would still hide which intervention each of them needs.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 6)
                .Select(i => Departmentalise(ActiveUser($"shallow{i}@contoso.com", activeDays: 20, interactions: 20), "Support")));
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 6)
                .Select(i => Departmentalise(ActiveUser($"deep{i}@contoso.com", activeDays: 4, interactions: 80), "Legal")));
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var support = analysis.Summary.IntensityByDepartment.Single(p => p.Segment == "Support");
            var legal = analysis.Summary.IntensityByDepartment.Single(p => p.Segment == "Legal");

            Assert.IsTrue(support.ActiveDaysPerUser > legal.ActiveDaysPerUser, "Support opens Copilot far more often.");
            Assert.IsTrue(legal.ActionsPerActiveDay > support.ActionsPerActiveDay, "Legal does far more each time.");
            Assert.AreEqual(1, support.ActionsPerActiveDay, 0.01);
            Assert.AreEqual(20, legal.ActionsPerActiveDay, 0.01);
        }

        [TestMethod]
        public void IntensityBubbleColour_AveragesTheSamePopulationAsItsAxes()
        {
            // The bubble is coloured by engagement, and both its axes describe active users only. If
            // the colour averaged the whole department it would contradict the chart's own caption and
            // double-count the unused seats that the reclaim figures already report.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 3)
                .Select(i => Departmentalise(ActiveUser($"active{i}@contoso.com", activeDays: 10, interactions: 50), "Finance")));
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 3)
                .Select(i => Departmentalise(ScoredUser($"idle{i}@contoso.com", 0, AdoptionBand.NeverUsed), "Finance")));
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var finance = analysis.Summary.IntensityByDepartment.Single();
            Assert.AreEqual(50, finance.ActiveUserAverageScore, 0.01,
                "Averaged over the three active users, not diluted to 25 by the three unused seats.");

            // The department table deliberately keeps the whole-population average - the two answer
            // different questions and both are labelled as such.
            Assert.AreEqual(25, analysis.Summary.AdoptionByDepartment.Single().AverageAdoptionScore.Value, 0.01);
        }

        [TestMethod]
        public void IntensityPlot_IgnoresUnusedSeatsSoDepartmentsAreNotDraggedToTheOrigin()
        {
            // Unused seats are already counted (and acted on) as reclaimable. Averaging them in here
            // would make every department look mediocre and hide the real spread between them.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 3)
                .Select(i => Departmentalise(ActiveUser($"active{i}@contoso.com", activeDays: 10, interactions: 50), "Finance")));
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 3)
                .Select(i => Departmentalise(ScoredUser($"idle{i}@contoso.com", 0, AdoptionBand.NeverUsed), "Finance")));
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var finance = analysis.Summary.IntensityByDepartment.Single();
            Assert.AreEqual(6, finance.LicensedUsers, "The bubble is still sized by all the seats held.");
            Assert.AreEqual(3, finance.ActiveUsers);
            Assert.AreEqual(10, finance.ActiveDaysPerUser, 0.01, "Averaged over the active users only.");
            Assert.AreEqual(5, finance.ActionsPerActiveDay, 0.01);
        }

        #endregion

        #region Agent inventory

        [TestMethod]
        public void ANewAgentIsNotRetired_HoweverFewPeopleUseIt()
        {
            // The exemption that stops an agent programme being strangled in its first month. A
            // brand-new agent with one user has not failed, it has not started.
            Assert.AreEqual(
                AgentHealth.New,
                CopilotAdoptionScoring.AgentHealthFor(daysSinceFirstUse: 5, daysSinceLastUse: 1, users: 1));

            // The same agent a few months later, still with one user, is a genuine review candidate.
            Assert.AreEqual(
                AgentHealth.Review,
                CopilotAdoptionScoring.AgentHealthFor(daysSinceFirstUse: 120, daysSinceLastUse: 1, users: 1));
        }

        [TestMethod]
        public void AgentVerdicts_FollowInactivityThenAdoption()
        {
            var o = CopilotAdoptionOptions.Default;

            Assert.AreEqual(
                AgentHealth.Retire,
                CopilotAdoptionScoring.AgentHealthFor(200, o.AgentRetireInactiveDays, 50),
                "Long-dormant agents are retire candidates however popular they once were.");

            Assert.AreEqual(
                AgentHealth.Review,
                CopilotAdoptionScoring.AgentHealthFor(200, o.AgentReviewInactiveDays, 50),
                "Going quiet is a review, not yet a retirement.");

            Assert.AreEqual(
                AgentHealth.Keep,
                CopilotAdoptionScoring.AgentHealthFor(200, 1, o.AgentMinUsers),
                "Current and genuinely adopted.");

            Assert.AreEqual(
                AgentHealth.Review,
                CopilotAdoptionScoring.AgentHealthFor(200, 1, o.AgentMinUsers - 1),
                "Current but below the adoption floor - usually the author testing it.");
        }

        [TestMethod]
        public void AnAgentWithNoRecordedUse_IsRetiredRatherThanCrashing()
        {
            Assert.AreEqual(AgentHealth.Retire, CopilotAdoptionScoring.AgentHealthFor(null, null, 0));
            Assert.AreEqual(AgentHealth.New, CopilotAdoptionScoring.AgentHealthFor(3, null, 0));
        }

        [TestMethod]
        public void EveryAgentVerdict_ExplainsItself()
        {
            // Same rule as the rest of the tool: an assertion the reader cannot check is not evidence.
            var scored = CopilotAdoptionScoring.ScoreAgent(
                new AgentUsageQueryRow
                {
                    AgentId = 1,
                    Name = "Contoso Expenses Agent",
                    Interactions = 40,
                    Users = 8,
                    AppsUsed = 2,
                    FirstUsedUtc = Now.AddDays(-200),
                    LastUsedUtc = Now.AddDays(-1),
                },
                Now);

            Assert.AreEqual(AgentHealth.Keep, scored.Health);
            Assert.AreEqual("Keep", scored.HealthName);
            Assert.IsFalse(string.IsNullOrWhiteSpace(scored.HealthReason));
            Assert.AreEqual(5, scored.InteractionsPerUser.Value, 0.01);
            Assert.AreEqual(1, scored.DaysSinceLastUse);
        }

        [TestMethod]
        public void MostPopularAndMostVersatile_AnswerDifferentQuestions()
        {
            // An agent one person runs constantly is not the most widely useful one, and an agent used
            // everywhere by a few people is doing a broader job than a high-volume single-surface one.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.FromUtc = Now.AddDays(-28);
            analysis.Agents.AddRange(new[]
            {
                Agent("Heavy single-surface agent", users: 2, interactions: 5000, appsUsed: 1),
                Agent("Widely used agent", users: 40, interactions: 400, appsUsed: 2),
                Agent("Everywhere agent", users: 6, interactions: 120, appsUsed: 5),
            });

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual("Widely used agent", analysis.Summary.Agents.MostPopularAgent);
            Assert.AreEqual("Everywhere agent", analysis.Summary.Agents.MostVersatileAgent);
        }

        [TestMethod]
        public void AgentUsers_AreNotDoubleCountedAcrossAgents()
        {
            // Summing users across agents would count anyone using two agents twice, which is how an
            // agent programme ends up reporting more users than the tenant has people.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.FromUtc = Now.AddDays(-28);

            var multiAgentUser = ScoredUser("power@contoso.com", 80, AdoptionBand.Champion);
            multiAgentUser.AgentsUsed = 3;
            analysis.LicensedUsers.Add(multiAgentUser);
            analysis.LicensedUsers.Add(ScoredUser("none@contoso.com", 10, AdoptionBand.Trialling));
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;

            analysis.Agents.AddRange(new[]
            {
                Agent("A", users: 1, interactions: 10, appsUsed: 1),
                Agent("B", users: 1, interactions: 10, appsUsed: 1),
                Agent("C", users: 1, interactions: 10, appsUsed: 1),
            });
            analysis.AgentPeriodUsage = new AgentPeriodUsage
            {
                ActiveAgents = 3, AgentUsers = 1, LicensedAgentUsers = 1, Interactions = 30,
            };

            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(1, analysis.Summary.Agents.AgentUsers,
                "One person using three agents is one agent user, not three.");
            Assert.AreEqual(1, analysis.Summary.Agents.LicensedAgentUsers);
        }

        #endregion

        #region Usage concentration

        [TestMethod]
        public void Concentration_ExposesUsageCarriedByAFewPeople()
        {
            // Two tenants with identical adoption rates and identical totals; only the distribution
            // differs. The adoption percentage cannot tell them apart, which is the whole point.
            var even = CopilotAdoptionScoring.Concentration(Enumerable.Repeat(10L, 100));
            var skewed = CopilotAdoptionScoring.Concentration(
                Enumerable.Repeat(91L, 10).Concat(Enumerable.Repeat(1L, 90)));

            var evenTop = even.Single(b => b.Label == "Top 10%");
            var skewedTop = skewed.Single(b => b.Label == "Top 10%");

            Assert.AreEqual(10, evenTop.SharePct, 0.5, "Evenly spread usage puts ~10% of activity in the top 10%.");
            Assert.IsTrue(skewedTop.SharePct > 85,
                $"A tenant carried by its top decile must show it - got {skewedTop.SharePct}%.");
        }

        [TestMethod]
        public void Concentration_AccountsForEveryActiveUserExactlyOnce()
        {
            // Rounding percentile boundaries is the obvious way to lose or duplicate a user.
            foreach (var count in new[] { 1, 2, 3, 7, 13, 99, 100, 101, 1000 })
            {
                var bands = CopilotAdoptionScoring.Concentration(
                    Enumerable.Range(1, count).Select(i => (long)i));

                Assert.AreEqual(count, bands.Sum(b => b.Users),
                    $"Every one of the {count} active users must land in exactly one cohort.");
                Assert.AreEqual(100, bands.Sum(b => b.SharePct), 0.2);
            }
        }

        [TestMethod]
        public void Concentration_IgnoresIdleSeats()
        {
            // Including them would put every idle seat in the bottom cohort at zero and give every
            // tenant on earth the same chart.
            var bands = CopilotAdoptionScoring.Concentration(new long[] { 100, 50, 0, 0, 0, 0 });
            Assert.AreEqual(2, bands.Sum(b => b.Users));
        }

        [TestMethod]
        public void Concentration_HandlesAnEmptyPopulation()
        {
            Assert.AreEqual(0, CopilotAdoptionScoring.Concentration(new long[0]).Count);
            Assert.AreEqual(0, CopilotAdoptionScoring.Concentration(null).Count);
        }

        #endregion

        #region Unlicensed population and the combined view

        [TestMethod]
        public void UnlicensedUsers_AreBucketedByTheSameHabitRulesAsLicensedOnes()
        {
            // The two strips are meant to be read against each other, which only works if they mean
            // the same thing.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.Add(ActiveUser("seat@contoso.com", activeDays: 20, interactions: 100));
            analysis.Summary.LicensedUsers = 1;
            analysis.UnlicensedUsers.AddRange(new[]
            {
                Unlicensed("chat1@contoso.com", department: "Legal", activeDays: 20, interactions: 200),
                Unlicensed("chat2@contoso.com", department: "Legal", activeDays: 2, interactions: 4),
            });

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var unlicensed = analysis.Summary.Unlicensed;
            Assert.AreEqual(2, unlicensed.ActiveUsers);
            Assert.AreEqual(204, unlicensed.Interactions);
            CollectionAssert.AreEqual(
                CopilotAdoptionScoring.AllHabitBuckets.ToArray(),
                unlicensed.HabitBuckets.Select(b => b.Label).ToArray());
            Assert.AreEqual(1, unlicensed.HabitBuckets.Single(b => b.Label == "Daily").Users);
            Assert.AreEqual(1, unlicensed.HabitBuckets.Single(b => b.Label == "Infrequent").Users);
        }

        [TestMethod]
        public void CombinedView_ShowsIdleSeatsNextToHeavyUnlicensedUse()
        {
            // The seat-allocation case: a department whose seats sit idle while its unlicensed people
            // use Copilot heavily. Neither single-population view can show this.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 6)
                .Select(i => Departmentalise(ScoredUser($"idle{i}@contoso.com", 0, AdoptionBand.NeverUsed), "Legal")));
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;
            analysis.UnlicensedUsers.AddRange(Enumerable.Range(0, 6)
                .Select(i => Unlicensed($"chat{i}@contoso.com", "Legal", activeDays: 15, interactions: 280)));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var legal = analysis.Summary.CombinedByDepartment.Single(r => r.Segment == "Legal");
            Assert.AreEqual(6, legal.LicensedUsers);
            Assert.AreEqual(0, legal.LicensedActiveUsers);
            Assert.AreEqual(0, legal.InteractionsPerLicensedUser);
            Assert.AreEqual(6, legal.UnlicensedActiveUsers);
            Assert.IsTrue(legal.InteractionsPerUnlicensedUser > 0,
                "The unlicensed side of a department with entirely idle seats is the finding.");
        }

        [TestMethod]
        public void CombinedView_DropsDepartmentsTooSmallToRead()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 6)
                .Select(i => Departmentalise(ActiveUser($"big{i}@contoso.com", 10, 50), "Engineering")));
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;
            analysis.UnlicensedUsers.Add(Unlicensed("lone@contoso.com", "Facilities", activeDays: 20, interactions: 500));

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var segments = analysis.Summary.CombinedByDepartment.Select(r => r.Segment).ToList();
            CollectionAssert.Contains(segments, "Engineering");
            CollectionAssert.DoesNotContain(segments, "Facilities",
                "One unlicensed user is not a department-level finding.");
        }

        [TestMethod]
        public void CombinedView_LeavesASideWithTooFewPeopleBlank_AndTheAgentFiguresWithIt()
        {
            // Engineering is listed for its six seats, but its one unlicensed Chat user's volume and agent use must
            // not be - nor the agent figures, which count both sides and would give that person back by subtraction.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 6)
                .Select(i => Departmentalise(ActiveUser($"eng{i}@contoso.com", 10, 50), "Engineering")));
            analysis.LicensedUsers.AddRange(Enumerable.Range(0, 6)
                .Select(i => Departmentalise(ActiveUser($"legal{i}@contoso.com", 10, 50), "Legal")));
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;
            analysis.UnlicensedUsers.Add(Unlicensed("lone@contoso.com", "Engineering", activeDays: 20, interactions: 500));
            analysis.UnlicensedUsers.AddRange(Enumerable.Range(0, 5)
                .Select(i => Unlicensed($"chat{i}@contoso.com", "Legal", activeDays: 5, interactions: 10)));
            analysis.AgentReachRows = new List<AgentReachRow>();
            analysis.AgentOrigins = new Dictionary<int, string>();

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var engineering = analysis.Summary.CombinedByDepartment.Single(r => r.Segment == "Engineering");
            Assert.AreEqual(6, engineering.LicensedUsers);
            Assert.AreEqual(6, engineering.LicensedActiveUsers);
            Assert.IsNotNull(engineering.InteractionsPerLicensedUser);
            Assert.IsNull(engineering.UnlicensedActiveUsers, "Withheld, never published as a count of one.");
            Assert.IsNull(engineering.InteractionsPerUnlicensedUser);
            Assert.IsNull(engineering.UnlicensedAgentUserPct);
            Assert.IsTrue(engineering.AgentFiguresWithheld);
            Assert.IsNull(engineering.AgentActiveUsers);
            Assert.IsNull(engineering.AgentUsers);
            Assert.IsNull(engineering.AgentUserPct);
            Assert.IsNull(engineering.AgentInteractions);

            // Enough people on both sides: every figure is published, as before.
            var legal = analysis.Summary.CombinedByDepartment.Single(r => r.Segment == "Legal");
            Assert.AreEqual(6, legal.LicensedUsers);
            Assert.AreEqual(5, legal.UnlicensedActiveUsers);
            Assert.IsNotNull(legal.InteractionsPerUnlicensedUser);
            Assert.IsFalse(legal.AgentFiguresWithheld);
            Assert.AreEqual(11, legal.AgentActiveUsers);
            Assert.AreEqual(0, legal.AgentUsers);
        }

        #endregion

        #region Controller parameter handling

        [TestMethod]
        public void RequestedWindow_IsSnappedToASupportedValue()
        {
            // A free-form window would let a hand-edited URL ask for an arbitrarily long scan of the
            // Copilot audit history.
            Assert.AreEqual(28, CopilotAdoptionAPIController.NormaliseWindowDays(28));
            Assert.AreEqual(28, CopilotAdoptionAPIController.NormaliseWindowDays(30));
            Assert.AreEqual(7, CopilotAdoptionAPIController.NormaliseWindowDays(1));
            Assert.AreEqual(180, CopilotAdoptionAPIController.NormaliseWindowDays(9999));
            Assert.AreEqual(7, CopilotAdoptionAPIController.NormaliseWindowDays(-5));
        }

        [TestMethod]
        public void DateRange_ValidatesCustomBoundariesAndKeepsRollingWindowsUnchangedAtMidnight()
        {
            var now = new DateTime(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc);

            Assert.AreEqual(7, CopilotAdoptionDateRange.Create(28, "2026-09-25", "2026-10-01", now).WindowDays);
            Assert.AreEqual(180, CopilotAdoptionDateRange.Create(28, "2026-04-05", "2026-10-01", now).WindowDays);
            Assert.AreEqual(28, CopilotAdoptionDateRange.Create(28, null, null, now).WindowDays,
                "Rolling windows must keep the requested windowDays exactly, including at UTC midnight.");

            AssertRangeError("copilotAdoption.error.invalidDateRange", "2026-09-26", "2026-10-01", now);
            AssertRangeError("copilotAdoption.error.invalidDateRange", "2026-04-04", "2026-10-01", now);
            AssertRangeError("copilotAdoption.error.invalidDateRange", "2026-09-25", "2026-10-02", now);
            AssertRangeError("copilotAdoption.error.invalidDateRange", "2026-10-01", "2026-09-25", now);
            AssertRangeError("copilotAdoption.error.invalidDateFormat", "not-a-date", "2026-10-01", now);
            AssertRangeError("copilotAdoption.error.missingDate", "2026-09-25", null, now);
        }

        [TestMethod]
        public void AnalysisCacheKey_IncludesExplicitRangeButLeavesRollingKeyShapeUnchanged()
        {
            Assert.AreEqual("CopilotAdoption::Analysis::28::rolling::1,2", AdoptionCoordinator.CacheKey(28, new[] { 2, 1 }));

            var range = CopilotAdoptionDateRange.Create(28, "2026-09-01", "2026-09-30", new DateTime(2026, 10, 2));
            StringAssert.Contains(AdoptionCoordinator.CacheKey(range, new[] { 1 }), "20260901-20260930");
        }

        private static void AssertRangeError(string expected, string from, string to, DateTime now)
        {
            try
            {
                CopilotAdoptionDateRange.Create(28, from, to, now);
                Assert.Fail("Expected range validation to reject the input.");
            }
            catch (ArgumentException ex)
            {
                Assert.AreEqual(expected, ex.Message);
            }
        }

        [TestMethod]
        public void LicenceIdParameter_DiscardsAnythingThatIsNotAnInteger()
        {
            // These ids are interpolated into SQL after being checked against the licence types that
            // actually exist. Discarding non-numeric input here is the first of the two gates.
            CollectionAssert.AreEqual(
                new[] { 1, 4 },
                CopilotAdoptionAPIController.ParseIds("1, 4, 1, abc, 1; DROP TABLE users").ToArray());

            Assert.AreEqual(0, CopilotAdoptionAPIController.ParseIds(null).Count);
            Assert.AreEqual(0, CopilotAdoptionAPIController.ParseIds("   ").Count);
        }

        [TestMethod]
        public void BandParameter_AcceptsNumbersAndNames()
        {
            CollectionAssert.AreEquivalent(
                new[] { AdoptionBand.NeverUsed, AdoptionBand.Dormant },
                CopilotAdoptionAPIController.ParseBands("0,1").ToArray());

            CollectionAssert.AreEquivalent(
                new[] { AdoptionBand.Champion },
                CopilotAdoptionAPIController.ParseBands("champion").ToArray());

            Assert.AreEqual(0, CopilotAdoptionAPIController.ParseBands("99,not-a-band").Count);
        }

        [TestMethod]
        public void ActionFilter_DrillsThroughToExactlyTheGroupThePlanCounted()
        {
            // The whole value of the drill-through is that the list it lands on has the same members
            // as the aggregate that was clicked. If it filtered by band instead, "Add a second app" -
            // which spans Developing and Established - would land on a different set of people than
            // the number the reader just clicked, which is worse than having no link at all.
            var rows = new[]
            {
                ActionRow("a@contoso.com", CopilotAdoptionScoring.AdoptionActionCodes.Broaden),
                ActionRow("b@contoso.com", CopilotAdoptionScoring.AdoptionActionCodes.Broaden),
                ActionRow("c@contoso.com", CopilotAdoptionScoring.AdoptionActionCodes.Reclaim),
            };

            var broaden = CopilotAdoptionExports.Apply(rows, new LicensedUserQuery
            {
                Actions = new List<string> { CopilotAdoptionScoring.AdoptionActionCodes.Broaden },
            });

            CollectionAssert.AreEquivalent(
                new[] { "a@contoso.com", "b@contoso.com" },
                broaden.Select(r => r.UserPrincipalName).ToArray());

            // No filter must mean no filtering, not "match nothing".
            Assert.AreEqual(3, CopilotAdoptionExports.Apply(rows, new LicensedUserQuery()).Count);

            // Codes arrive from a query string, so casing and whitespace are not guaranteed.
            CollectionAssert.AreEqual(
                new[] { CopilotAdoptionScoring.AdoptionActionCodes.Reclaim },
                CopilotAdoptionAPIController.ParseActions(" RECLAIM , reclaim ").ToArray());

            // An unknown code must not silently filter the list down to nothing - that reads as
            // "there is nobody in this group", which is the most misleading possible failure here.
            Assert.AreEqual(0, CopilotAdoptionAPIController.ParseActions("not-an-action").Count);
            Assert.AreEqual(
                3,
                CopilotAdoptionExports.Apply(rows, new LicensedUserQuery
                {
                    Actions = CopilotAdoptionAPIController.ParseActions("not-an-action"),
                }).Count);
        }

        [TestMethod]
        public void EveryLicensedUserColumn_CanBeSortedFromItsHeader()
        {
            // The table shows twelve columns and every one of them is now a clickable header, so every
            // sort key the UI can send has to be handled. An unrecognised key silently falls through to
            // the score sort, which looks like the click did nothing - the worst kind of failure here,
            // because the reader concludes the data is wrong rather than the control.
            var rows = new[]
            {
                SortableUser("b@contoso.com", "Sales", 10, AdoptionBand.Trialling, 5, 2, 1, "audit", CopilotAdoptionScoring.ReclaimEligibilityTiers.Review),
                SortableUser("a@contoso.com", "Ops", 90, AdoptionBand.Champion, 50, 20, 4, "usageReport", null),
                SortableUser("c@contoso.com", "Eng", 0, AdoptionBand.NeverUsed, 0, 0, 0, "audit", CopilotAdoptionScoring.ReclaimEligibilityTiers.Certain),
            };

            // Ascending by each key, then the first row's expected UPN.
            var expectations = new (string SortBy, string FirstUpn, string Because)[]
            {
                (LicensedUserSortFields.UserPrincipalName, "a@contoso.com", "alphabetical by sign-in address"),
                (LicensedUserSortFields.Department, "c@contoso.com", "alphabetical by department"),
                (LicensedUserSortFields.Score, "c@contoso.com", "lowest engagement first"),
                (LicensedUserSortFields.Band, "c@contoso.com", "the adoption ladder, not the alphabet"),
                (LicensedUserSortFields.Interactions, "c@contoso.com", "fewest interactions first"),
                (LicensedUserSortFields.ActiveDays, "c@contoso.com", "fewest active days first"),
                (LicensedUserSortFields.Apps, "c@contoso.com", "fewest Copilot surfaces first"),
                (LicensedUserSortFields.SignalSource, "b@contoso.com", "audit before usageReport"),
                (LicensedUserSortFields.ReclaimEligibility, "c@contoso.com", "certain before review before none"),
            };

            foreach (var e in expectations)
            {
                var sorted = CopilotAdoptionExports.Apply(rows, new LicensedUserQuery { SortBy = e.SortBy, SortDescending = false });
                Assert.AreEqual(e.FirstUpn, sorted[0].UserPrincipalName,
                    $"Ascending by '{e.SortBy}' should lead with {e.FirstUpn} - {e.Because}.");

                // Not asserted as an exact reversal: the stable UPN tie-break stays ascending within
                // equal keys, so a column with ties (signal source here) is legitimately not the mirror
                // image. What must hold is that the direction actually changes which row leads.
                var reversed = CopilotAdoptionExports.Apply(rows, new LicensedUserQuery { SortBy = e.SortBy, SortDescending = true });
                Assert.AreEqual(rows.Length, reversed.Count, $"Sorting by '{e.SortBy}' must not drop rows.");
                Assert.AreNotEqual(sorted[0].UserPrincipalName, reversed[0].UserPrincipalName,
                    $"Descending by '{e.SortBy}' must change the leading row - a header click that does nothing reads as broken.");
            }
        }

        [TestMethod]
        public void ReclaimTierSort_RunsMostActionableFirstNotAlphabetically()
        {
            // "certain, excluded, probable, review" is the alphabet. The order an admin works through is
            // certain, probable, review, excluded - most actionable first - and that is what the column
            // has to do, or the sort actively misleads.
            var tiers = new[]
            {
                CopilotAdoptionScoring.ReclaimEligibilityTiers.Review,
                CopilotAdoptionScoring.ReclaimEligibilityTiers.Excluded,
                CopilotAdoptionScoring.ReclaimEligibilityTiers.Certain,
                CopilotAdoptionScoring.ReclaimEligibilityTiers.Probable,
            };

            var rows = tiers.Select((t, i) => SortableUser($"u{i}@contoso.com", "Ops", 0, AdoptionBand.NeverUsed, 0, 0, 0, "audit", t)).ToArray();

            var sorted = CopilotAdoptionExports.Apply(
                rows, new LicensedUserQuery { SortBy = LicensedUserSortFields.ReclaimEligibility, SortDescending = false });

            CollectionAssert.AreEqual(
                new[]
                {
                    CopilotAdoptionScoring.ReclaimEligibilityTiers.Certain,
                    CopilotAdoptionScoring.ReclaimEligibilityTiers.Probable,
                    CopilotAdoptionScoring.ReclaimEligibilityTiers.Review,
                    CopilotAdoptionScoring.ReclaimEligibilityTiers.Excluded,
                },
                sorted.Select(r => r.ReclaimEligibility).ToArray());
        }

        [TestMethod]
        public void OpportunityLastActivityColumn_CanBeSorted()
        {
            // Never-seen must sort as the beginning of time rather than being scattered by a null, so an
            // ascending sort leads with the people there is no recent evidence for.
            var rows = new[]
            {
                OpportunityRow(1, "recent@contoso.com", Now.AddDays(-1)),
                OpportunityRow(2, "never@contoso.com", null),
                OpportunityRow(3, "old@contoso.com", Now.AddDays(-100)),
            };

            var sorted = CopilotAdoptionExports.Apply(
                rows, new LicenceOpportunityQuery { SortBy = LicenceOpportunitySortFields.LastM365Activity, SortDescending = false });

            CollectionAssert.AreEqual(
                new[] { "never@contoso.com", "old@contoso.com", "recent@contoso.com" },
                sorted.Select(r => r.UserPrincipalName).ToArray());
        }

        private static LicensedUserAdoptionRow SortableUser(
            string upn, string department, double score, AdoptionBand band,
            long interactions, int activeDays, int appsUsed, string signalSource, string reclaimTier)
        {
            return new LicensedUserAdoptionRow
            {
                UserId = upn.GetHashCode(),
                UserPrincipalName = upn,
                Department = department,
                AdoptionScore = score,
                Band = band,
                BandName = CopilotAdoptionScoring.BandDisplayName(band),
                Interactions = interactions,
                ActiveDays = activeDays,
                AppsUsed = appsUsed,
                SignalSource = signalSource,
                ReclaimEligibility = reclaimTier,
                RecommendedActionCode = CopilotAdoptionScoring.AdoptionActionCodes.Reclaim,
                RecommendedActionLabel = CopilotAdoptionScoring.ActionLabel(CopilotAdoptionScoring.AdoptionActionCodes.Reclaim),
            };
        }

        private static LicenceOpportunityRow OpportunityRow(int id, string upn, DateTime? lastM365)
        {
            return new LicenceOpportunityRow
            {
                UserId = id,
                UserPrincipalName = upn,
                LastM365ActivityUtc = lastM365,
            };
        }

        private static LicensedUserAdoptionRow ActionRow(string upn, string actionCode)
        {
            return new LicensedUserAdoptionRow
            {
                UserPrincipalName = upn,
                RecommendedActionCode = actionCode,
                RecommendedActionLabel = CopilotAdoptionScoring.ActionLabel(actionCode),
            };
        }


        #endregion

        #region Test data helpers

        private static LicensedUserUsageRow UsageRow(long interactions, int activeDays, int appsUsed, DateTime? lastUse)
        {
            return new LicensedUserUsageRow
            {
                UserId = 1,
                UserPrincipalName = "user@contoso.com",
                AccountEnabled = true,
                AccountCreatedUtc = Now.AddDays(-120),
                SeatObservedFromUtc = Now.AddDays(-120),
                SeatObservationSource = 0,
                Interactions = interactions,
                ActiveDays = activeDays,
                AppsUsed = appsUsed,
                LastInteractionUtc = lastUse,
                FirstInteractionUtc = lastUse,
            };
        }

        private static LicensedUserAdoptionRow ScoredUser(string upn, double score, AdoptionBand band)
        {
            var row = new LicensedUserAdoptionRow
            {
                UserId = upn.GetHashCode(),
                UserPrincipalName = upn,
                AccountEnabled = true,
                AccountCreatedUtc = Now.AddDays(-120),
                TenureStartUtc = Now.AddDays(-120),
                TenureBasis = CopilotAdoptionScoring.TenureBasisSeatObservedLowerBound,
                SeatObservationSource = 0,
                DaysSinceTenureStart = 120,
                AdoptionScore = score,
                Band = band,
                BandName = CopilotAdoptionScoring.BandDisplayName(band),
            };
            CopilotAdoptionScoring.ApplyReclaimEligibility(row);
            row.RecommendedActionCode = CopilotAdoptionScoring.RecommendedActionCode(row);
            row.RecommendedActionLabel = CopilotAdoptionScoring.ActionLabel(row.RecommendedActionCode);
            return row;
        }

        private static LicensedUserAdoptionRow Departmental(string upn, string department, double score)
        {
            var row = ScoredUser(upn, score, score >= 50 ? AdoptionBand.Established : score > 0 ? AdoptionBand.Trialling : AdoptionBand.NeverUsed);
            row.Department = department;
            return row;
        }

        /// <summary>A user with real activity, for the habit-bucket and intensity tests.</summary>
        private static LicensedUserAdoptionRow ActiveUser(string upn, int activeDays, long interactions)
        {
            var row = ScoredUser(upn, 50, AdoptionBand.Established);
            row.ActiveDays = activeDays;
            row.Interactions = interactions;
            row.AppsUsed = 2;
            return row;
        }

        private static LicensedUserAdoptionRow Departmentalise(LicensedUserAdoptionRow row, string department)
        {
            row.Department = department;
            return row;
        }

        private static LicensedUserAdoptionRow Managed(LicensedUserAdoptionRow row, string manager)
        {
            row.ManagerUserPrincipalName = manager;
            return row;
        }

        /// <summary>An agent for the estate roll-up tests, active as of "now".</summary>
        private static AgentUsageRow Agent(string name, int users, long interactions, int appsUsed)
        {
            return new AgentUsageRow
            {
                AgentId = Math.Abs(name.GetHashCode()),
                Name = name,
                Users = users,
                LicensedUsers = users,
                Interactions = interactions,
                WindowInteractions = interactions,
                AppsUsed = appsUsed,
                FirstUsedUtc = Now.AddDays(-200),
                LastUsedUtc = Now.AddDays(-1),
                Health = AgentHealth.Keep,
                HealthName = "Keep",
            };
        }

        /// <summary>One unlicensed Copilot Chat user.</summary>
        private static UnlicensedUsageQueryRow Unlicensed(string upn, string department, int activeDays, long interactions)
        {
            return new UnlicensedUsageQueryRow
            {
                UserId = upn.GetHashCode(),
                Department = department,
                ActiveDays = activeDays,
                Interactions = interactions,
                AppsUsed = 1,
                LastInteractionUtc = Now.AddDays(-1),
            };
        }

        /// <summary>First word of an action label, which is how the exported sentence always opens.</summary>
        private static string FirstWord(string label)
        {
            return string.IsNullOrEmpty(label) ? label : label.Split(' ')[0];
        }

        /// <summary>Six licensed users spread across the bands, for the summary assembly tests.</summary>
        private static CopilotAdoptionAnalysis SampleAnalysis()
        {
            var analysis = new CopilotAdoptionAnalysis();
            analysis.LicensedUsers.AddRange(new[]
            {
                ScoredUser("champ@contoso.com", 90, AdoptionBand.Champion),
                ScoredUser("established@contoso.com", 60, AdoptionBand.Established),
                ScoredUser("trialling@contoso.com", 10, AdoptionBand.Trialling),
                ScoredUser("dormant@contoso.com", 0, AdoptionBand.Dormant),
                ScoredUser("never1@contoso.com", 0, AdoptionBand.NeverUsed),
                ScoredUser("never2@contoso.com", 0, AdoptionBand.NeverUsed),
            });
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count;
            return analysis;
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            var count = 0;
            var index = 0;
            while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }
            return count;
        }

        #endregion
    }
}
