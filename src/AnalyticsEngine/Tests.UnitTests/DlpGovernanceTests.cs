extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;
using DlpGovernanceLabelShare = AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp.DlpGovernanceLabelShare;
using DlpGovernanceMaths = AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp.DlpGovernanceMaths;
using DlpGovernanceMixRow = AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp.DlpGovernanceMixRow;
using DlpGovernanceRate = AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp.DlpGovernanceRate;
using DlpGovernanceSummary = AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp.DlpGovernanceSummary;

namespace Tests.UnitTests
{
    /// <summary>
    /// The DLP page's governance section (#648): the rate arithmetic and the "not reported is not clean" rule,
    /// without a database. <see cref="DlpApiSqlIntegrationTests"/> runs the SQL that feeds these.
    /// </summary>
    [TestClass]
    public class DlpGovernanceTests
    {
        [TestMethod]
        public void Rate_IsFlaggedInteractionsPerTenThousandReportedOnes()
        {
            Assert.AreEqual(2.5, DlpGovernanceMaths.PerTenThousand(3, 12000).Value, 1e-9);
            Assert.AreEqual(10000.0, DlpGovernanceMaths.PerTenThousand(4, 4).Value, 1e-9, "Every reported interaction flagged.");
        }

        [TestMethod]
        public void Rate_IsUnknown_NotZero_WhenTheFlagWasReportedOnNothing()
        {
            Assert.IsNull(DlpGovernanceMaths.PerTenThousand(0, 0),
                "No interaction reported the flag, so the rate is unknown. 0 would claim a clean bill of health.");

            var rate = new DlpGovernanceRate { FlaggedInteractions = 0, ReportedInteractions = 0 };
            Assert.IsNull(rate.RatePer10000);
        }

        [TestMethod]
        public void Rate_IsAGenuineZero_WhenTheFlagWasReportedAndNeverRaised()
        {
            var rate = new DlpGovernanceRate { FlaggedInteractions = 0, ReportedInteractions = 5000 };
            Assert.AreEqual(0.0, rate.RatePer10000.Value, 1e-9);
        }

        /// <summary>
        /// The rule the denominator exists for. 10,000 interactions, 6,000 of which reported the flag, 3 of those
        /// flagged: the rate is 5 per 10,000. Treating the 4,000 unreported ones as clean would report 3.
        /// </summary>
        [TestMethod]
        public void Rate_UsesTheReportedInteractionsAsItsDenominator_NotEveryInteraction()
        {
            var rate = new DlpGovernanceRate { FlaggedInteractions = 3, ReportedInteractions = 6000 };

            Assert.AreEqual(5.0, rate.RatePer10000.Value, 1e-9);
            Assert.AreNotEqual(DlpGovernanceMaths.PerTenThousand(3, 10000).Value, rate.RatePer10000.Value,
                "Counting an unreported flag as 'no attack' would dilute the rate.");
        }

        [TestMethod]
        public void LabelShare_IsLabelledOverEveryResourceUsed_AndUnknownWhenCopilotUsedNone()
        {
            Assert.AreEqual(0.25, new DlpGovernanceLabelShare { LabelledResources = 25, Resources = 100 }.Share.Value, 1e-9);
            Assert.IsNull(new DlpGovernanceLabelShare { LabelledResources = 0, Resources = 0 }.Share,
                "No resource used means no share, not a share of 0.");
            Assert.AreEqual(0.0, new DlpGovernanceLabelShare { LabelledResources = 0, Resources = 40 }.Share.Value, 1e-9);
        }

        [TestMethod]
        public void Mix_RanksMostUsedFirst_BreaksTiesByName_AndListsAtMostTen()
        {
            var rows = Enumerable.Range(1, 12)
                .Select(i => new DlpGovernanceMixRow { Name = "contoso-model-" + i.ToString("00"), Interactions = i % 4 + 1 })
                .ToList();

            var mix = DlpGovernanceMaths.Mix(rows, interactions: 1000);

            Assert.AreEqual(DlpGovernanceMaths.TopMix, mix.Count);
            CollectionAssert.AreEqual(
                new[] { "contoso-model-03", "contoso-model-07", "contoso-model-11", "contoso-model-02", "contoso-model-06" },
                mix.Take(5).Select(r => r.Name).ToArray(),
                "Most interactions first; equal counts in name order, so the list does not shuffle between loads.");
        }

        [TestMethod]
        public void Mix_SharesAreOfEveryInteractionInTheWindow_NotOfTheListedOnes()
        {
            var mix = DlpGovernanceMaths.Mix(
                new[]
                {
                    new DlpGovernanceMixRow { Name = "BingWebSearch", Interactions = 150 },
                    new DlpGovernanceMixRow { Name = "Contoso.Tickets", Interactions = 50 },
                },
                interactions: 1000);

            Assert.AreEqual(0.15, mix[0].Share.Value, 1e-9);
            Assert.AreEqual(0.05, mix[1].Share.Value, 1e-9,
                "Shares do not add up to 1: most interactions use no plugin, and one interaction can use several.");
        }

        [TestMethod]
        public void Mix_ShareIsUnknown_WhenTheWindowHasNoInteractions()
        {
            var mix = DlpGovernanceMaths.Mix(new[] { new DlpGovernanceMixRow { Name = "DEEP_LEO", Interactions = 1 } }, interactions: 0);
            Assert.IsNull(mix.Single().Share);
        }

        [TestMethod]
        public void Mix_KeepsMicrosoftsNamesExactly_AndDropsRowsWithNoNameOrNoUse()
        {
            var mix = DlpGovernanceMaths.Mix(
                new[]
                {
                    new DlpGovernanceMixRow { Name = "DEEP_LEO", Interactions = 7 },
                    new DlpGovernanceMixRow { Name = "Καλημέρα κόσμε", Interactions = 3 },
                    new DlpGovernanceMixRow { Name = null, Interactions = 40 },
                    new DlpGovernanceMixRow { Name = "  ", Interactions = 40 },
                    new DlpGovernanceMixRow { Name = "contoso-unused", Interactions = 0 },
                    null,
                },
                interactions: 100);

            CollectionAssert.AreEqual(new[] { "DEEP_LEO", "Καλημέρα κόσμε" }, mix.Select(r => r.Name).ToArray(),
                "Names come from Microsoft's payload and are shown as reported - never rewritten or translated.");
            Assert.AreEqual(0, DlpGovernanceMaths.Mix(null, 100).Count);
        }

        /// <summary>The SPA tells "unknown" from "zero" by a JSON null, so an unknown rate must serialise as one.</summary>
        [TestMethod]
        public void UnknownRatesAndShares_SerialiseAsNull_NeverAsZero()
        {
            var json = JObject.Parse(JsonConvert.SerializeObject(new DlpGovernanceSummary()));

            Assert.AreEqual(JTokenType.Null, json["jailbreak"]["ratePer10000"].Type);
            Assert.AreEqual(JTokenType.Null, json["xpia"]["ratePer10000"].Type);
            Assert.AreEqual(JTokenType.Null, json["sensitivityLabels"]["share"].Type);
            Assert.AreEqual(0, (long)json["jailbreak"]["reportedInteractions"]);
        }

        /// <summary>
        /// #844: a reader without See PII is given no total about one to four people. Nobody is not a few people, so a real
        /// zero stays zero, and a rate whose numerator is withheld keeps the count it is out of.
        /// </summary>
        [DataTestMethod]
        [DataRow(0, false)]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        [DataRow(25, false)]
        public void WithoutFewPeople_WithholdsEachTotalOnItsOwnPeople_AndNeverAZero(int people, bool withheld)
        {
            DlpGovernanceSummary Summary() => new DlpGovernanceSummary
            {
                Interactions = 900,
                People = 40,
                Jailbreak = new DlpGovernanceRate { FlaggedInteractions = people * 2, FlaggedPeople = people, ReportedInteractions = 800, ReportedPeople = 30,
                    CleanPeople = 30, UnknownPeople = 10 },
                Xpia = new DlpGovernanceRate { FlaggedInteractions = 0, FlaggedPeople = 0, ReportedInteractions = people * 3, ReportedPeople = people,
                    CleanPeople = people, UnknownPeople = 30, ResourceUnknownPeople = 10 },
                SensitivityLabels = new DlpGovernanceLabelShare
                {
                    LabelledResources = people, LabelledPeople = people, Resources = 100, InteractionsWithResources = 60, People = 20,
                    UnlabelledPeople = 20, WithoutResourcePeople = 20,
                },
                InteractionsWithModel = people,
                PeopleWithModel = people,
                Models = people == 0 ? new List<DlpGovernanceMixRow>() : new List<DlpGovernanceMixRow> { new DlpGovernanceMixRow { Name = "DEEP_LEO", Interactions = people } },
                InteractionsWithPlugin = 300,
                PeopleWithPlugin = 12,
                Plugins = new List<DlpGovernanceMixRow> { new DlpGovernanceMixRow { Name = "BingWebSearch", Interactions = 2 } },
            };

            var original = Summary();
            var trimmed = original.WithoutFewPeople(5);

            Assert.AreEqual(900L, trimmed.Interactions);
            Assert.AreEqual(withheld ? (long?)null : people * 2, trimmed.Jailbreak.FlaggedInteractions);
            Assert.AreEqual(800L, trimmed.Jailbreak.ReportedInteractions, "What the rate is out of is thirty people's.");
            Assert.AreEqual(withheld, trimmed.Jailbreak.RatePer10000 == null);
            Assert.AreEqual(withheld ? (long?)null : people * 3, trimmed.Xpia.ReportedInteractions);
            Assert.AreEqual(withheld ? (long?)null : 0, trimmed.Xpia.FlaggedInteractions, "'None of theirs was flagged' is about them too.");
            Assert.AreEqual(withheld ? (long?)null : people, trimmed.SensitivityLabels.LabelledResources);
            Assert.AreEqual(100L, trimmed.SensitivityLabels.Resources);
            Assert.AreEqual(withheld ? (long?)null : people, trimmed.InteractionsWithModel);
            Assert.AreEqual(withheld || people == 0 ? 0 : 1, trimmed.Models.Count);
            Assert.AreEqual("BingWebSearch", trimmed.Plugins.Single().Name, "A rarely used plugin is Microsoft's, not a group of people.");
            Assert.IsNull(trimmed.Withheld);
            Assert.AreEqual(JsonConvert.SerializeObject(Summary()), JsonConvert.SerializeObject(original),
                "The cached answer is shared with readers who hold See PII, so it must not change.");
        }

        [TestMethod]
        public void WithoutFewPeople_WithholdsTheWholeSection_WhenFewerThanFivePeopleUsedCopilot()
        {
            var few = new DlpGovernanceSummary
            {
                Interactions = 70,
                People = 4,
                Jailbreak = new DlpGovernanceRate { FlaggedInteractions = 0, ReportedInteractions = 70, ReportedPeople = 4 },
                Plugins = new List<DlpGovernanceMixRow> { new DlpGovernanceMixRow { Name = "BingWebSearch", Interactions = 9 } },
                InteractionsWithPlugin = 9,
                PeopleWithPlugin = 2,
            }.WithoutFewPeople(5);

            var json = JObject.FromObject(few);
            Assert.IsTrue((bool)json["withheld"]);
            foreach (var path in new[]
            {
                "interactions", "jailbreak.flaggedInteractions", "jailbreak.reportedInteractions", "jailbreak.ratePer10000",
                "xpia.flaggedInteractions", "xpia.reportedInteractions", "sensitivityLabels.labelledResources",
                "sensitivityLabels.resources", "sensitivityLabels.interactionsWithResources", "interactionsWithModel", "interactionsWithPlugin",
            })
            {
                Assert.AreEqual(JTokenType.Null, json.SelectToken(path).Type, path + " must say withheld for every source, empty or not.");
            }

            Assert.AreEqual(0, few.Models.Count + few.Plugins.Count);
            Assert.IsNull(JObject.FromObject(new DlpGovernanceSummary().WithoutFewPeople(5))["withheld"], "Nobody is not a few people.");
        }

        /// <summary>
        /// The governance figures read the largest Copilot tables. Every request that found the cache cold used to run
        /// them itself, and a failure was not remembered at all, so each reload of a struggling database ran them again.
        /// </summary>
        [TestMethod]
        public async Task Governance_ConcurrentColdRequestsShareOneBuild_AndItsFailureIsNotRetriedByEveryReload()
        {
            var database = new BlockedThenFailingDatabase();
            using (var cache = new MemoryCache("DlpGovernanceTests"))
            {
                var governance = new SharedComputation<DlpGovernanceSummary>(cache, "test::",
                    TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
                using (var host = new PortalTestHost(
                    new[] { typeof(DlpAPIController) },
                    PortalTestHost.SignedIn(),
                    PortalAccessPolicy.Enforcing,
                    _ => new DlpAPIController(database, governance: governance)))
                {
                    var requests = Enumerable.Range(0, 5).Select(_ => host.Client.GetAsync("api/Dlp/governance?days=28")).ToArray();
                    for (var waited = 0; Volatile.Read(ref database.Opens) == 0 && waited < 100; waited++) await Task.Delay(50);
                    await Task.Delay(200);
                    database.Release.Set();

                    foreach (var response in await Task.WhenAll(requests))
                    {
                        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
                    }

                    Assert.AreEqual(1, database.Opens, "Five cold requests must share one build.");

                    Assert.AreEqual(HttpStatusCode.InternalServerError, (await host.Client.GetAsync("api/Dlp/governance?days=28")).StatusCode);
                    Assert.AreEqual(1, database.Opens, "A failure is remembered briefly rather than retried by the next reload.");
                }
            }
        }

        /// <summary>A database that keeps the first caller waiting, then fails - the shape of a struggling server.</summary>
        private sealed class BlockedThenFailingDatabase : IAnalyticsDbContextFactory
        {
            internal int Opens;
            internal ManualResetEventSlim Release { get; } = new ManualResetEventSlim(false);

            public AnalyticsEntitiesContext Create()
            {
                Interlocked.Increment(ref Opens);
                Release.Wait(TimeSpan.FromSeconds(10));
                throw new InvalidOperationException("synthetic: the database did not answer");
            }
        }
    }
}
