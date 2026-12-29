using Common.Entities.CopilotAdoption;
using Common.Entities.LeadershipCohort;
using Common.Entities.State;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Tests.UnitTests
{
    /// <summary>
    /// Copilot Adoption's floor on whole populations and on agents (#844): with one to four people behind it, a figure is
    /// withheld from a reader without See PII - on the page and in the workbook, which are built from the same summary.
    /// </summary>
    [TestClass]
    public class CopilotAdoptionSmallPopulationTests
    {
        private static readonly DateTime Now = new DateTime(2026, 8, 23, 0, 0, 0, DateTimeKind.Utc);

        #region Fixtures

        /// <summary>
        /// Twenty-five seat holders of whom <paramref name="active"/> used Copilot, and <paramref name="unlicensed"/> people
        /// using it without a seat, each with one agent. <paramref name="intensity"/> is how much they did, and nothing else.
        /// </summary>
        private static CopilotAdoptionAnalysis Population(int active, int unlicensed, int intensity = 1)
        {
            var options = CopilotAdoptionOptions.Default;
            var analysis = new CopilotAdoptionAnalysis();
            var summary = analysis.Summary;
            summary.Options = options;
            summary.GeneratedUtc = Now;
            summary.WindowDays = options.WindowDays;
            summary.FromUtc = Now.AddDays(-options.WindowDays);
            summary.ToUtc = Now;
            summary.DataSources.AuditAvailable = true;
            summary.DataSources.UserMetadataAvailable = true;

            for (var i = 0; i < 25; i++)
            {
                var used = i < active;
                analysis.LicensedUsers.Add(CopilotAdoptionScoring.Score(
                    new LicensedUserUsageRow
                    {
                        UserId = i + 1,
                        UserPrincipalName = "seat" + i + "@contoso.com",
                        Department = "Contoso Sales",
                        ManagerUserPrincipalName = "manager@contoso.com",
                        Interactions = used ? intensity * 7 + i : 0,
                        ActiveDays = used ? intensity * 2 : 0,
                        AppsUsed = used ? intensity : 0,
                        AgentsUsed = used ? 1 : 0,
                        LastInteractionUtc = used ? Now.AddDays(-intensity) : (DateTime?)null,
                        FirstInteractionUtc = used ? Now.AddDays(-60) : (DateTime?)null,
                    },
                    summary.FromUtc, Now, true, options));
            }

            summary.LicensedUsers = analysis.LicensedUsers.Count;
            analysis.UnlicensedUsers.AddRange(Enumerable.Range(0, unlicensed).Select(i => new UnlicensedUsageQueryRow
            {
                UserId = 900 + i,
                UserPrincipalName = "chat" + i + "@contoso.com",
                EmailDomain = "contoso.com",
                Department = "Contoso Sales",
                Interactions = intensity * 5 + i,
                ActiveDays = intensity * 3,
                AppsUsed = 1,
                AgentsUsed = 1,
                LastInteractionUtc = Now.AddDays(-intensity),
            }));

            var agentUsers = active + unlicensed;
            if (agentUsers > 0)
            {
                analysis.Agents.Add(Agent(10, "Expenses helper", agentUsers, intensity * 100, active));
                analysis.AgentPeriodUsage = new AgentPeriodUsage
                    { ActiveAgents = 1, AgentUsers = agentUsers, LicensedAgentUsers = active, Interactions = intensity * 100 };
                if (active > 0) summary.UsageByApp.Add(new AdoptionCategory { Label = "Teams", Value = intensity * 60 });
                summary.TopResourceTypes.Add(new AdoptionResourceTypeRow { Label = "docx", Value = intensity * 9 });
            }

            AddTrend(summary, Enumerable.Repeat(active, 3).ToArray(), Enumerable.Repeat(intensity * 40, 3).ToArray());
            return analysis;
        }

        private static AgentUsageRow Agent(int id, string name, int users, long interactions, int licensed)
        {
            var agent = CopilotAdoptionScoring.ScoreAgent(new AgentUsageQueryRow
            {
                AgentId = id,
                Name = name,
                IsCustomAgent = true,
                Users = users,
                LicensedUsers = licensed,
                Interactions = interactions,
                WindowInteractions = interactions,
                ActiveDays = 6,
                AppsUsed = 1,
                FirstUsedUtc = Now.AddDays(-(int)(interactions % 90) - 30),
                LastUsedUtc = Now.AddDays(-1),
            }, Now, CopilotAdoptionOptions.Default);
            agent.WindowUsers = users;
            return agent;
        }

        /// <summary>Weekly head counts and interactions of the seat holders, the last week ending as the period does.</summary>
        private static void AddTrend(CopilotAdoptionSummary summary, int[] people, int[] interactions)
        {
            DateTime Week(int i) => Now.AddDays(-7 * (people.Length - i));
            summary.WeeklyTrend.Add(new AdoptionSeries
            {
                Name = CopilotAdoptionSql.ActiveLicensedUsersSeries,
                Points = people.Select((n, i) => new AdoptionTimePoint { WeekStart = Week(i), Value = n }).ToList(),
            });
            summary.WeeklyVolumeTrend.Add(new AdoptionSeries
            {
                Name = CopilotAdoptionSql.LicensedInteractionsSeries,
                Points = interactions.Select((n, i) => new AdoptionTimePoint { WeekStart = Week(i), Value = people[i] == 0 ? 0 : n }).ToList(),
            });
        }

        private static CopilotAdoptionSummary Finalised(CopilotAdoptionAnalysis analysis)
        {
            new CopilotAdoptionService(analysis.Summary.Options).FinaliseSummary(analysis);
            return analysis.Summary;
        }

        /// <summary>The paths at which two answers differ.</summary>
        private static List<string> Differences(CopilotAdoptionSummary first, CopilotAdoptionSummary second)
        {
            Dictionary<string, string> Leaves(CopilotAdoptionSummary summary) => JObject.FromObject(summary)
                .Descendants().OfType<JValue>().ToDictionary(v => v.Path, v => v.ToString(Newtonsoft.Json.Formatting.None));
            var a = Leaves(first);
            var b = Leaves(second);
            return a.Keys.Union(b.Keys)
                .Where(path => !a.TryGetValue(path, out var x) || !b.TryGetValue(path, out var y) || x != y)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList();
        }

        #endregion

        #region Populations of one to four people

        [TestMethod]
        [DataRow(1, 0)]
        [DataRow(4, 0)]
        [DataRow(0, 4)]
        [DataRow(2, 2)]
        public void WhatOneToFourPeopleDid_ChangesNothingAReaderWithoutSeePiiIsGiven(int active, int unlicensed)
        {
            // The same people, doing a little or a great deal. Whatever differs between the two answers is a figure about
            // what those few people did, whichever field it is in - including one added after this test was written.
            CopilotAdoptionAnalysis light = Population(active, unlicensed), heavy = Population(active, unlicensed, intensity: 6);
            CopilotAdoptionSummary lightSummary = Finalised(light), heavySummary = Finalised(heavy);

            Assert.IsTrue(Differences(lightSummary, heavySummary).Count > 10, "The control: with See PII the two are very different.");
            Assert.AreEqual("", string.Join(", ", Differences(lightSummary.WithoutIndividualData(), heavySummary.WithoutIndividualData())));

            Assert.AreNotEqual(Text(light, seePii: true), Text(heavy, seePii: true));
            Assert.AreEqual(Text(light, seePii: false), Text(heavy, seePii: false), "The workbook is built from the same reader's summary.");
        }

        private static string Text(CopilotAdoptionAnalysis analysis, bool seePii) =>
            CopilotAdoptionWorkbookTests.SheetText(CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: seePii));

        [TestMethod]
        [DataRow(0, false)]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        [DataRow(20, false)]
        public void LicensedActivity_NeedsFiveActivePeople_AndTheLicencePositionStays(int active, bool withheld)
        {
            var summary = Finalised(Population(active, 0));
            var before = JObject.FromObject(summary).ToString();
            var reader = summary.WithoutIndividualData();

            Assert.AreEqual(withheld, reader.LicensedActivityWithheld == true);
            Assert.AreEqual(withheld ? (int?)null : summary.HabitualUsers, reader.HabitualUsers);
            Assert.AreEqual(withheld ? (double?)null : summary.AverageAdoptionScore, reader.AverageAdoptionScore);
            Assert.AreEqual(withheld ? (long?)null : summary.TotalInteractions, reader.TotalInteractions, "Nobody active is 0, never withheld.");
            Assert.AreEqual(withheld ? 0 : summary.Funnel.Count, reader.Funnel.Count);
            Assert.AreEqual(withheld ? 0 : summary.AdoptionByDepartment.Count, reader.AdoptionByDepartment.Count);

            Assert.AreEqual(25, reader.LicensedUsers);
            Assert.AreEqual(active, reader.ActiveUsers);
            Assert.AreEqual(summary.AdoptionRatePct, reader.AdoptionRatePct);
            Assert.AreEqual(25 - active, reader.NeverUsedUsers + reader.DormantUsers);
            Assert.AreEqual(summary.ReclaimableSeats, reader.ReclaimableSeats);
            Assert.AreEqual(before, JObject.FromObject(summary).ToString(), "The cached summary must never be edited for one reader.");
        }

        [TestMethod]
        [DataRow(0, false)]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        [DataRow(20, false)]
        public void UnlicensedUse_NeedsFivePeople_ForAnythingButTheirNumber(int unlicensed, bool withheld)
        {
            var summary = Finalised(Population(12, unlicensed));
            var reader = summary.WithoutIndividualData();

            Assert.AreEqual(unlicensed, reader.Unlicensed.ActiveUsers);
            Assert.AreEqual(withheld, reader.Unlicensed.ActivityWithheld == true);
            Assert.AreEqual(withheld ? (long?)null : summary.Unlicensed.Interactions, reader.Unlicensed.Interactions);
            Assert.AreEqual(withheld ? 0 : summary.Unlicensed.HabitBuckets.Count, reader.Unlicensed.HabitBuckets.Count);
            Assert.AreEqual(withheld, reader.Agents.LicensedSplitWithheld == true,
                "The agent users less the seat holders among them are the people without one.");
        }

        [TestMethod]
        public void AWeekOfOneToFourPeople_IsWithheld_AndTheSmallestWeekOfThePeriodGoesWithItsInteractions()
        {
            var summary = Finalised(Population(20, 0));
            summary.WeeklyTrend.Clear();
            summary.WeeklyVolumeTrend.Clear();
            // The reporting period is the last four of these six weeks.
            AddTrend(summary, new[] { 5, 1, 0, 4, 9, 20 }, new[] { 50, 10, 0, 40, 90, 200 });

            var reader = summary.WithoutIndividualData();
            var people = reader.WeeklyTrend.Single().Points;
            var volume = reader.WeeklyVolumeTrend.Single().Points;

            CollectionAssert.AreEqual(new double?[] { 5, null, 0, null, 9, 20 }, people.Select(p => p.Value).ToArray());
            CollectionAssert.AreEqual(new[] { false, true, false, true, false, false }, people.Select(p => p.Withheld == true).ToArray());
            CollectionAssert.AreEqual(new double?[] { 50, null, 0, null, null, 200 }, volume.Select(p => p.Value).ToArray(),
                "The period's interactions less its other weeks would give the withheld week back, so its smallest week goes too. The week of five before the period stays.");
            Assert.IsTrue(volume[4].Withheld == true, "Withheld, not an unverified import.");
            Assert.AreEqual(1d, summary.WeeklyTrend.Single().Points[1].Value, "The cached trend must never be edited for one reader.");
        }

        [TestMethod]
        [DataRow(0, 0, 0, "")]
        [DataRow(4, 0, 20, "recommended")]
        [DataRow(5, 0, 10, "")]
        [DataRow(20, 4, 40, "chatUsers")]
        [DataRow(20, 17, 40, "chatUsers")]
        [DataRow(20, 8, 23, "allCandidates")]
        [DataRow(20, 8, 40, "")]
        public void ALicenceEstimate_NeedsFivePeople_AndFiveMoreOrFewerThanTheOneInsideIt(int recommended, int chat, int all, string withheld)
        {
            LicenceValueEstimate Estimate(int people) => people == 0 ? null : new LicenceValueEstimate { CohortUsers = people, HoursPerMonthHigh = people * 3 };
            var summary = Finalised(Population(20, 0));
            summary.LicenceOpportunityEstimate = Estimate(recommended);
            summary.LicenceChatUsersEstimate = Estimate(chat);
            summary.LicenceAllCandidatesEstimate = Estimate(all);

            var reader = summary.WithoutIndividualData();

            Assert.AreEqual(withheld, string.Join(",", reader.LicenceEstimatesWithheld ?? new List<string>()));
            Assert.AreSame(withheld == "recommended" ? null : summary.LicenceOpportunityEstimate, reader.LicenceOpportunityEstimate);
            Assert.AreSame(withheld == "chatUsers" ? null : summary.LicenceChatUsersEstimate, reader.LicenceChatUsersEstimate);
            Assert.AreSame(withheld == "allCandidates" ? null : summary.LicenceAllCandidatesEstimate, reader.LicenceAllCandidatesEstimate);
        }

        [TestMethod]
        public void TheLeadershipComparison_IsWithheld_WhenOneToFourLicensedPeopleWereActive()
        {
            var few = Population(4, 0);
            Finalised(few).LeadershipComparison = new LeadershipAdoptionComparison
                { Status = LeadershipComparisonStatuses.Ok, MinimumCohort = 10, MembershipRefreshedUtc = Now };

            var reader = few.Summary.WithoutIndividualData().LeadershipComparison;

            Assert.AreEqual(LeadershipComparisonStatuses.Suppressed, reader.Status);
            Assert.AreEqual(LeadershipComparisonReasons.TooFewActive, reader.Reason);
            Assert.AreEqual(5, reader.MinimumCohort);
            Assert.AreEqual(LeadershipComparisonStatuses.Ok, few.Summary.LeadershipComparison.Status);
        }

        [TestMethod]
        [DataRow(0, false)]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        [DataRow(10, false)]
        [DataRow(15, false)]
        [DataRow(16, true)]
        [DataRow(19, true)]
        [DataRow(20, false)]
        public void TheLeadershipComparison_NeedsFiveActivePeople_InTheGroupAndOutsideIt(int activeLeaders, bool withheld)
        {
            var summary = Finalised(Population(20, 0));
            summary.LeadershipComparison = new LeadershipAdoptionComparison
            {
                Status = LeadershipComparisonStatuses.Ok, MinimumCohort = 10, LicensedLeaders = 12,
                ActiveLeaders = activeLeaders, LeaderAverageScore = 31.5, TenantAverageScore = 40, ScoreGap = -8.5,
            };

            var reader = summary.WithoutIndividualData().LeadershipComparison;

            Assert.AreEqual(withheld ? LeadershipComparisonReasons.TooFewActive : null, reader.Reason);
            Assert.AreEqual(withheld ? (double?)null : 31.5, reader.LeaderAverageScore);
            Assert.AreEqual(withheld ? (int?)null : activeLeaders, reader.ActiveLeaders, "Which of the two it was is not said.");
            Assert.AreEqual(31.5, summary.LeadershipComparison.LeaderAverageScore);
        }

        #endregion

        #region Groups with seats enough to list and one to four active people

        /// <summary>
        /// Departments of 25 seat holders, each its own country and email domain: how many the audit log saw using Copilot,
        /// how many Microsoft's usage report did, and how many of the first used an agent. <paramref name="extra"/> is added
        /// to what each active person of the first department did, and changes no count of people.
        /// </summary>
        private static CopilotAdoptionAnalysis Departments(int extra, params (string Name, int Audited, int Reported, int AgentUsers)[] departments)
        {
            var analysis = Population(0, 0);
            var summary = analysis.Summary;
            summary.DataSources.M365UsageReportsAvailable = true;
            summary.DataSources.WorkloadCoverage = UsageReportCoverageStore.Sources
                .Select(source => new UsageReportCoverage { Source = source, Status = "complete" })
                .ToList();
            analysis.LicensedUsers.Clear();
            foreach (var (name, audited, reported, agentUsers) in departments)
            {
                for (var i = 0; i < 25; i++)
                {
                    var used = i < audited + reported;
                    var id = analysis.LicensedUsers.Count + 1;
                    var domain = name.ToLowerInvariant() + ".contoso.com";
                    var user = CopilotAdoptionScoring.Score(new LicensedUserUsageRow
                    {
                        UserId = id,
                        UserPrincipalName = "seat" + id + "@" + domain,
                        Department = name,
                        Country = "Country of " + name,
                        Interactions = used ? 20 + i + (name == departments[0].Name ? extra : 0) : 0,
                        ActiveDays = used ? 4 + (name == departments[0].Name ? extra / 10 : 0) : 0,
                        AppsUsed = used ? 1 : 0,
                        AgentsUsed = i < agentUsers ? 1 : 0,
                        LastInteractionUtc = used ? Now.AddDays(-3) : (DateTime?)null,
                        FirstInteractionUtc = used ? Now.AddDays(-60) : (DateTime?)null,
                    }, summary.FromUtc, Now, true, summary.Options);
                    user.EmailDomain = domain;
                    if (used && i >= audited) user.SignalSource = CopilotAdoptionScoring.SignalSourceUsageReport;
                    analysis.LicensedUsers.Add(user);
                    analysis.CoworkSignals.Add(new CoworkReadinessSignalRow
                    {
                        UserId = id,
                        UserPrincipalName = user.UserPrincipalName,
                        EmailDomain = domain,
                        Department = name,
                        TeamsMeetings = 3,
                    });
                }
            }

            summary.LicensedUsers = analysis.LicensedUsers.Count;
            return analysis;
        }

        /// <summary>The groups each view shows an average for, by view.</summary>
        private static Dictionary<string, List<string>> Shown(CopilotAdoptionSummary summary)
        {
            List<string> Names(IEnumerable<string> names) => names.Select(n => n.Replace("Country of ", "").Replace(".contoso.com", ""))
                .Select(n => n.ToLowerInvariant()).OrderBy(n => n, StringComparer.Ordinal).ToList();
            return new Dictionary<string, List<string>>
            {
                ["adoption"] = Names(summary.AdoptionByDepartment.Where(r => r.AverageAdoptionScore.HasValue).Select(r => r.Segment)),
                ["habit"] = Names(summary.HabitByDepartment.Where(r => r.AverageAdoptionScore.HasValue).Select(r => r.Segment)),
                ["country"] = Names(summary.AdoptionByCountry.Where(r => r.AverageAdoptionScore.HasValue).Select(r => r.Segment)),
                ["rollup"] = Names(summary.AccountabilityRollup.Where(r => r.AverageAdoptionScore.HasValue).Select(r => r.Segment)),
                ["domainScore"] = Names(summary.EmailDomains.Where(r => r.AverageAdoptionScore.HasValue).Select(r => r.Segment)),
                ["domainInteractions"] = Names(summary.EmailDomains.Where(r => r.InteractionsPerLicensedUser.HasValue).Select(r => r.Segment)),
                ["combined"] = Names(summary.CombinedByDepartment.Where(r => r.InteractionsPerLicensedUser.HasValue).Select(r => r.Segment)),
                ["intensity"] = Names(summary.IntensityByDepartment.Select(r => r.Segment)),
                ["fluency"] = Names(summary.CoworkByDepartment.Where(r => r.AverageFluency.HasValue).Select(r => r.Segment)),
                ["quadrant"] = Names(summary.CoworkQuadrant.Select(r => r.Segment)),
            };
        }

        private static void AssertShown(CopilotAdoptionSummary reader, string expected, params string[] views)
        {
            var shown = Shown(reader);
            foreach (var view in views.Length > 0 ? views : shown.Keys.ToArray())
                Assert.AreEqual(expected, string.Join(",", shown[view]), view);
        }

        [TestMethod]
        [DataRow(1, "sales")]
        [DataRow(4, "sales")]
        [DataRow(5, "finance,legal,sales")]
        [DataRow(20, "finance,legal,sales")]
        public void AGroupsAverages_NeedFiveActivePeople_AndTheNextSmallestGoesWithThem(int active, string shown)
        {
            // Legal has 25 seats, so it is listed; its average times 25 is what its one to four active people did. Finance,
            // the next smallest, goes too: the tenant's average less Finance and Sales would be Legal's.
            var analysis = Departments(0, ("Legal", active, 0, active), ("Finance", 12, 0, 12), ("Sales", 24, 0, 24));
            var summary = Finalised(analysis);
            summary.AccountabilityRollup = summary.AdoptionByDepartment
                .Select(r => new AccountabilityRollupRow { Segment = r.Segment, LicensedUsers = r.LicensedUsers, ActiveUsers = r.ActiveUsers, AverageAdoptionScore = r.AverageAdoptionScore })
                .ToList();
            summary.AccountabilityDimension = CopilotAdoptionAccountabilityDimensions.Department;
            AssertShown(summary, "finance,legal,sales");
            var before = JObject.FromObject(summary).ToString();

            var reader = summary.WithoutIndividualData();

            AssertShown(reader, shown);
            Assert.AreEqual(shown == "sales", reader.SmallestGroupsWithheld?.Contains(CopilotAdoptionWithheldBreakdowns.FewActiveDepartments) == true);
            Assert.AreEqual(before, JObject.FromObject(summary).ToString(), "The cached summary must never be edited for one reader.");

            var legal = reader.AdoptionByDepartment.Single(r => r.Segment == "Legal");
            Assert.AreEqual((25, active), (legal.LicensedUsers, legal.ActiveUsers), "How many people used Copilot is not what they did.");
            Assert.AreEqual(3, reader.CoworkByDepartment.Count);

            const string note = "The average score and the interactions per licence are blank";
            Assert.AreEqual(shown == "sales", Text(analysis, seePii: false).Contains(note));
            Assert.IsFalse(Text(analysis, seePii: true).Contains(note));
        }

        [DataTestMethod]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        public void HabitAndActions_FollowActivePeopleAcrossGroups(int active, bool withheld)
        {
            var analysis = Departments(0, ("Legal", active, 0, 0), ("Finance", 12, 0, 0), ("Sales", 24, 0, 0));
            analysis.Summary.Options.AccountabilityDimension = CopilotAdoptionAccountabilityDimensions.Department;
            var full = Finalised(analysis);
            var reader = full.WithoutIndividualData();
            foreach (var name in new[] { "Legal", "Finance" })
            {
                var row = reader.AccountabilityRollup.Single(r => r.Segment == name);
                Assert.AreEqual(withheld, row.OpportunityUsers == null);
                Assert.AreEqual(withheld, row.CoachUsers == null);
                Assert.AreEqual(withheld, row.ReclaimableSeats == null);
                Assert.AreEqual(withheld, row.HabitualUsers == null);
                Assert.AreEqual(withheld, reader.HabitByDepartment.Single(r => r.Segment == name).HabitualUsers == null);
                Assert.AreEqual(withheld, reader.AdoptionByCountry.Single(r => r.Segment == "Country of " + name).HabitualUsers == null);
                Assert.AreEqual(withheld, reader.EmailDomains.Single(r => r.Segment == name.ToLowerInvariant() + ".contoso.com").HabitualUsers == null);
            }
            Assert.IsNotNull(reader.AccountabilityRollup.Single(r => r.Segment == "Sales").OpportunityUsers);
            Assert.IsTrue(full.AccountabilityRollup.All(r => r.HabitualUsers.HasValue && r.OpportunityUsers.HasValue));
            Assert.AreEqual(withheld, Text(analysis, false).Contains("Habit and suggested actions are blank"));
        }

        [DataTestMethod]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        public void CoordinationLoad_NeedsFiveContributors_NotFiveSeats(int people, bool withheld)
        {
            var analysis = Departments(0, ("Legal", 10, 0, 0), ("Finance", 12, 0, 0), ("Sales", 24, 0, 0));
            foreach (var row in analysis.CoworkSignals.Where(r => r.Department == "Legal").Skip(people)
                .Concat(analysis.CoworkSignals.Where(r => r.Department == "Finance").Skip(10)))
                row.TeamsMeetings = 0;

            var full = Finalised(analysis);
            var reader = full.WithoutIndividualData();
            Assert.IsTrue(full.CoworkByDepartment.All(r => r.AverageCoordinationLoad > 0));
            Assert.AreEqual(withheld ? 1 : 3, reader.CoworkByDepartment.Count(r => r.AverageCoordinationLoad.HasValue));
            Assert.IsNotNull(reader.CoworkByDepartment.Single(r => r.Segment == "Sales").AverageCoordinationLoad);
            AssertShown(reader, withheld ? "sales" : "finance,legal,sales", "quadrant");
            Assert.AreEqual(withheld, Text(analysis, false).Contains("The average coordination load is blank"));
        }

        [TestMethod]
        public void AGroupWithNobodyActive_KeepsItsZeros()
        {
            var reader = Finalised(Departments(0, ("Legal", 0, 0, 0), ("Finance", 12, 0, 0), ("Sales", 24, 0, 0))).WithoutIndividualData();

            Assert.AreEqual(0d, reader.AdoptionByDepartment.Single(r => r.Segment == "Legal").AverageAdoptionScore);
            Assert.AreEqual(0d, reader.AdoptionByCountry.Single(r => r.Segment == "Country of Legal").AverageAdoptionScore);
            Assert.AreEqual(0d, reader.EmailDomains.Single(r => r.Segment == "legal.contoso.com").InteractionsPerLicensedUser);
            Assert.AreEqual(0d, reader.CoworkByDepartment.Single(r => r.Segment == "Legal").AverageFluency);
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(4)]
        public void WhatAGroupsFewActivePeopleDid_IsInNoRowAReaderWithoutSeePiiIsGiven(int active)
        {
            CopilotAdoptionSummary Summary(int extra) => Finalised(
                Departments(extra, ("Legal", active, 0, 0), ("Finance", 12, 0, 0), ("Sales", 24, 0, 0)));
            CopilotAdoptionSummary light = Summary(0), heavy = Summary(60);
            bool InARow(string path) => path.Contains("epartment") || path.Contains("ountry") || path.StartsWith("emailDomains")
                || path.StartsWith("coworkQuadrant");

            Assert.IsTrue(Differences(light, heavy).Count(InARow) >= 8, "The control: with See PII every view of Legal differs.");
            Assert.AreEqual("", string.Join(", ", Differences(light.WithoutIndividualData(), heavy.WithoutIndividualData()).Where(InARow)));
        }

        [TestMethod]
        public void AFigure_IsWithheldForThePeopleBehindIt_NotForTheDepartment()
        {
            // Legal: two people the audit log saw and ten from Microsoft's report, so its score is about twelve and its
            // interactions about two. Finance: the other way round, so only its intensity point - beside the score of
            // everybody - would give the two back.
            var reader = Finalised(Departments(0, ("Legal", 2, 10, 0), ("Finance", 10, 2, 0), ("Sales", 24, 0, 0), ("Support", 22, 0, 0)))
                .WithoutIndividualData();

            AssertShown(reader, "finance,legal,sales,support", "adoption", "habit", "country", "domainScore", "fluency", "quadrant");
            AssertShown(reader, "sales,support", "combined", "domainInteractions", "intensity");

            // Two of Legal's twelve used an agent, which raised their fluency: beside the score, it would say by how much.
            reader = Finalised(Departments(0, ("Legal", 12, 0, 2), ("Finance", 10, 0, 6), ("Sales", 24, 0, 24))).WithoutIndividualData();

            AssertShown(reader, "finance,legal,sales", "adoption", "combined", "intensity");
            AssertShown(reader, "sales", "fluency", "quadrant");
        }

        [TestMethod]
        public void ATenantsFewActivePeople_LeaveNoCoworkFluency()
        {
            var summary = Finalised(Departments(0, ("Legal", 3, 0, 0), ("Finance", 1, 0, 0)));
            var reader = summary.WithoutIndividualData();

            Assert.IsTrue(summary.CoworkAverageFluency > 0 && summary.CoworkQuadrant.Count == 2);
            Assert.IsNull(reader.CoworkAverageFluency);
            Assert.AreEqual(0, reader.CoworkQuadrant.Count);
            Assert.IsFalse(reader.CoworkByDepartment.Any(r => r.AverageFluency.HasValue));
        }

        #endregion

        #region Agents

        [TestMethod]
        public void CappedInventory_ProtectsTheUnseenTail_AndDatesAreNeverRecoveredFromTheInventory()
        {
            var analysis = Population(20, 0);
            analysis.Summary.Options.MaxAgents = 2;
            analysis.Agents.Add(Agent(2, "Contoso planner", 6, 60, 6));
            analysis.AgentPeriodUsage = new AgentPeriodUsage { ActiveAgents = 3, AgentUsers = 21, LicensedAgentUsers = 21, Interactions = 161 };
            var summary = Finalised(analysis);
            var reader = summary.WithoutIndividualData();
            var large = reader.Agents.Agents.Single(r => r.AgentId == 10);
            Assert.AreEqual(100L, large.WindowInteractions);
            Assert.IsNull(large.FirstUsedUtc);
            Assert.IsNull(large.LastUsedUtc);
            Assert.IsNull(large.DaysSinceLastUse);
            Assert.IsNull(large.HealthReason);
            Assert.IsNull(reader.Agents.Agents.Single(r => r.AgentId == 2).WindowInteractions);
            Assert.AreEqual(1, reader.Agents.UsageByAgent.Count);
            Assert.IsTrue(summary.Agents.Agents.All(r => r.LastUsedUtc.HasValue && r.WindowInteractions.HasValue));
        }

        [TestMethod]
        [DataRow(0, false)]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        [DataRow(21, false)]
        public void AnAgent_NeedsFiveUsers_AndTheSmallestShownGoesWithOneThatHasFewer(int users, bool withheld)
        {
            var analysis = Population(20, 0);
            analysis.Agents.Clear();
            analysis.Agents.Add(Agent(1, "Zebra planner", users, 7717, users));
            analysis.Agents.Add(Agent(2, "Expenses helper", 6, 6616, 6));
            analysis.Agents.Add(Agent(3, "Contract reviewer", 20, 5515, 20));
            analysis.AgentPeriodUsage = new AgentPeriodUsage { ActiveAgents = 3, AgentUsers = 20, LicensedAgentUsers = 20, Interactions = 19848 };
            var summary = Finalised(analysis);

            var reader = summary.WithoutIndividualData();
            var row = reader.Agents.Agents.Single(a => a.AgentId == 1);

            Assert.AreEqual(withheld, row.FiguresWithheld == true);
            Assert.AreEqual(withheld, reader.Agents.AgentsWithheld == true);
            if (withheld)
            {
                CollectionAssert.AreEqual(new object[] { null, null, null, null, null, null, null, null },
                    new object[] { row.Users, row.ActiveDays, row.Interactions, row.WindowInteractions, row.FirstUsedUtc, row.LastUsedUtc, row.LicensedUsers, row.HealthReason });
                Assert.AreEqual("Zebra planner", row.Name);
                Assert.IsNotNull(row.HealthName, "The verdict is how an administrator finds an agent to retire.");
                Assert.IsTrue(reader.Agents.Agents.Single(a => a.AgentId == 2).FiguresWithheld == true,
                    "The estate's totals less the agents shown must not be this one's.");
                CollectionAssert.AreEqual(new[] { "Contract reviewer" }, reader.Agents.UsageByAgent.Select(a => a.Label).ToArray());
                CollectionAssert.AreEqual(new[] { 3, 2, 1 }, reader.Agents.Agents.Select(a => a.AgentId).ToArray(), "Listed last by name: the order says nothing.");
                Assert.AreEqual("Contract reviewer", reader.Agents.MostPopularAgent);
            }
            else
            {
                Assert.AreEqual(users, row.Users);
                Assert.IsTrue(reader.Agents.Agents.All(a => a.FiguresWithheld != true));
            }

            Assert.AreEqual(20, reader.Agents.Agents.Single(a => a.AgentId == 3).Users);
            Assert.AreEqual(19848, reader.Agents.AgentInteractions, "The estate's totals are about twenty people.");
            Assert.AreEqual(users, summary.Agents.Agents.Single(a => a.AgentId == 1).Users, "The cached row must never be edited for one reader.");

            string trimmed = Text(analysis, seePii: false), full = Text(analysis, seePii: true);
            Assert.AreEqual(!withheld, trimmed.Contains("7717"));
            Assert.AreEqual(!withheld, trimmed.Contains("6616"));
            Assert.IsTrue(trimmed.Contains("5515"));
            Assert.IsTrue(trimmed.Contains("Zebra planner"));
            Assert.IsTrue(full.Contains("7717") && full.Contains("6616"), "With See PII the file is what it always was.");
        }

        [TestMethod]
        public void AnAgentFewPeopleUsedInThePeriod_LosesThePeriodsFigures_AndKeepsTheRest()
        {
            var analysis = Population(20, 0);
            analysis.Agents.Clear();
            var quiet = Agent(1, "Zebra planner", 12, 900, 12);
            quiet.WindowUsers = 3;
            quiet.WindowInteractions = 31;
            analysis.Agents.Add(quiet);
            analysis.Agents.Add(Agent(2, "Expenses helper", 20, 800, 20));

            var reader = Finalised(analysis).WithoutIndividualData();
            var row = reader.Agents.Agents.Single(a => a.AgentId == 1);

            Assert.IsNull(row.FiguresWithheld);
            Assert.IsTrue(row.PeriodFiguresWithheld == true);
            Assert.IsNull(row.WindowInteractions);
            Assert.AreEqual(12, row.Users);
            Assert.AreEqual(900, row.Interactions);
            Assert.IsNull(reader.Agents.Agents.Single(a => a.AgentId == 2).WindowInteractions, "The period's total less this one would be the other.");
        }

        [TestMethod]
        [DataRow(0, false)]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        public void AWindowOfAgentGrowth_NeedsFiveAgentUsers(int users, bool withheld)
        {
            var summary = Finalised(Population(20, 0));
            summary.Agents.Growth = new List<AgentGrowthWindow>
                { new AgentGrowthWindow { ActiveAgents = 2, AgentUsers = users, AgentInteractions = users * 11 } };

            var window = summary.WithoutIndividualData().Agents.Growth.Single();

            Assert.AreEqual(withheld, window.Withheld == true);
            Assert.AreEqual(withheld ? (int?)null : users, window.AgentUsers);
            Assert.AreEqual(withheld ? (long?)null : users * 11, window.AgentInteractions);
        }

        [TestMethod]
        [DataRow(0, null)]
        [DataRow(1, SmallGroupWithheldReasons.FewPeople)]
        [DataRow(4, SmallGroupWithheldReasons.FewPeople)]
        [DataRow(5, null)]
        public void ADepartmentsAgentFigures_NeedFiveAgentUsers_HoweverManyWereActive(int agentUsers, string reason)
        {
            // Fifteen active in each department: the active users alone never withhold anything.
            var analysis = Population(0, 0);
            analysis.LicensedUsers.Clear();
            var departments = new Dictionary<int, string> { { 1, "Contoso Sales" }, { 2, "Contoso Legal" }, { 3, "Contoso Finance" } };
            var pairs = new List<AgentReachRow>();
            foreach (var department in departments)
            {
                for (var i = 0; i < 15; i++)
                {
                    var id = department.Key * 100 + i;
                    var usesAgent = i < (department.Key == 1 ? agentUsers : department.Key == 2 ? 8 : 12);
                    analysis.LicensedUsers.Add(CopilotAdoptionScoring.Score(
                        new LicensedUserUsageRow
                        {
                            UserId = id, UserPrincipalName = "seat" + id + "@contoso.com", Department = department.Value,
                            Interactions = 9, ActiveDays = 3, AppsUsed = 1, AgentsUsed = usesAgent ? 1 : 0,
                            LastInteractionUtc = Now.AddDays(-1), FirstInteractionUtc = Now.AddDays(-60),
                        },
                        analysis.Summary.FromUtc, Now, true, analysis.Summary.Options));
                    if (usesAgent) pairs.Add(new AgentReachRow { AgentId = 10, UserId = id, DepartmentId = department.Key, Interactions = 4 });
                }
            }

            analysis.Agents.Add(Agent(10, "Expenses helper", pairs.Count, 4 * pairs.Count, pairs.Count));
            analysis.AgentReachRows = analysis.AgentInventoryReachRows = pairs;
            analysis.AgentReachDepartments = departments;
            analysis.AgentOrigins = analysis.Agents.ToDictionary(a => a.AgentId, a => a.Origin);
            var summary = Finalised(analysis);
            AdoptionCombinedSegmentRow Row(CopilotAdoptionSummary s, string department) => s.CombinedByDepartment.Single(r => r.Segment == department);
            Assert.AreEqual(agentUsers, Row(summary, "Contoso Sales").AgentUsers, "The control: with See PII, as before.");

            var reader = summary.WithoutIndividualData();

            var sales = Row(reader, "Contoso Sales");
            Assert.AreEqual(reason, sales.AgentFiguresWithheldReason);
            Assert.AreEqual(reason == null ? agentUsers : (int?)null, sales.AgentUsers);
            Assert.AreEqual(15, sales.LicensedUsers, "Its Copilot figures are about fifteen people, and stay.");
            var legal = Row(reader, "Contoso Legal");
            Assert.AreEqual(reason == null ? null : SmallGroupWithheldReasons.RevealsSmallerGroup, legal.AgentFiguresWithheldReason,
                "The tenant's agent users less the departments shown would be Sales'.");
            Assert.AreEqual(12, Row(reader, "Contoso Finance").AgentUsers);
            Assert.AreEqual(reason != null, sales.AgentUserPctWithheld != null);
        }

        #endregion

        #region Modelled time saved

        [TestMethod]
        [DataRow(0, false)]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        public void AKindOfActionOneToFourPeopleDid_IsInNoCountAndNoHours(int meetingPeople, bool withheld)
        {
            var summary = Finalised(Population(20, 0));
            var estimate = CopilotAdoptionScoring.ModelSeatHolderTimeSaved(20, 0, 600, 0, meetingPeople * 30, 0, summary.Options);
            estimate.Contributors = new[] { 18, 0, meetingPeople, 0 };
            summary.SeatHolderTimeSavedEstimate = estimate;

            var reader = summary.WithoutIndividualData().SeatHolderTimeSavedEstimate;

            Assert.AreEqual(withheld, reader.ActionsWithheld == true);
            Assert.AreEqual(withheld ? (double?)null : meetingPeople * 30, reader.ObservedTeamsMeetingActions);
            Assert.AreEqual(600d, reader.ObservedOutlookActions);
            var outlookOnly = CopilotAdoptionScoring.ModelSeatHolderTimeSaved(20, 0, 600, 0, 0, 0, summary.Options);
            Assert.AreEqual(withheld || meetingPeople == 0 ? outlookOnly.HoursPerMonthHigh : estimate.HoursPerMonthHigh, reader.HoursPerMonthHigh,
                "The hours must not be a way back to the withheld count.");
        }

        #endregion
    }
}
