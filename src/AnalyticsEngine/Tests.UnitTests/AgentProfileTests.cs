extern alias AnalyticsWeb;

using Common.Entities.AgentProfile;
using Common.Entities.Copilot;
using Common.Entities.CopilotSpend;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Formatting;
using AgentProfileController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.AgentProfileAPIController;
using AgentRow = AnalyticsWeb::Web.AnalyticsWeb.Controllers.AgentProfileAPIController.AgentRow;

namespace Tests.UnitTests
{
    /// <summary>
    /// The agent profile's rules that need no database (milestone 28): the privacy floor (#844) a reader without See PII is
    /// held to, the period a request asks for, and how the agent is described from the rows its key is stored on.
    /// <see cref="AgentProfileSqlIntegrationTests"/> runs the SQL. All data is synthetic.
    /// </summary>
    [TestClass]
    public class AgentProfileTests
    {
        private const int Min = 5;
        private const string DeclarativeKey = "CopilotStudio.Declarative.00000000-0000-0000-0000-0000000000a1";
        private static readonly DateTime Day0 = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

        #region The privacy floor

        [TestMethod]
        public void AReaderWithoutSeePii_GetsEveryFigureWithheld_WhenOneToFourPeopleUsedTheAgent_NeverZero()
        {
            var built = Summary(users: 3, days: new[] { 3, 1 }, departments: new[] { 2, 1 });

            var shown = AgentProfileFloor.ForReader(built, Min);

            Assert.IsTrue(shown.Withheld);
            Assert.AreEqual(Min, shown.MinPeople);
            Assert.IsNull(shown.Turns);
            Assert.IsNull(shown.Users);
            Assert.IsNull(shown.ActiveDays);
            Assert.IsNull(shown.FirstActiveDate);
            Assert.IsNull(shown.LastActiveDate);
            Assert.AreEqual(0, shown.Trend.Count);
            Assert.AreEqual(0, shown.Departments.Count);
            Assert.IsFalse(shown.MoreDepartments, "Nothing is listed, so nothing is said to be left out of a list.");
            Assert.AreEqual(DeclarativeKey, shown.Agent.AgentKey, "The agent is still named: it describes the agent, never a person.");

            Assert.AreEqual(3, built.Users, "The shared build is never edited.");
            Assert.AreEqual(2, built.Trend.Count);
        }

        [TestMethod]
        public void AnAgentNobodyUsedInThePeriod_IsNoActivity_NotWithheld()
        {
            var shown = AgentProfileFloor.ForReader(Summary(users: 0, days: new int[0], departments: new int[0]), Min);

            Assert.IsFalse(shown.Withheld, "No one is not a small group: there is nobody to single out.");
            Assert.AreEqual(0L, shown.Turns);
            Assert.AreEqual(0, shown.Users);
            Assert.AreEqual(0, shown.ActiveDays);
        }

        [TestMethod]
        public void ADateOfOneToFourPeople_IsWithheldWithTheSmallestDateOfFiveOrMore_AndStaysInTheTrend()
        {
            var built = Summary(users: 14, days: new[] { 10, 2, 6, 8 }, departments: new[] { 14 });

            var shown = AgentProfileFloor.ForReader(built, Min);

            Assert.IsFalse(shown.Withheld);
            CollectionAssert.AreEqual(new[] { false, true, true, false }, shown.Trend.Select(d => d.Withheld).ToArray(),
                "The 2-person date, and with it the 6-person date: the turns less the dates shown would otherwise be the 2 people's.");
            Assert.IsTrue(shown.Trend.Where(d => d.Withheld).All(d => d.Turns == null && d.Users == null));
            CollectionAssert.AreEqual(built.Trend.Select(d => d.Date).ToArray(), shown.Trend.Select(d => d.Date).ToArray(),
                "A withheld date stays, so it is never read as a date nobody used the agent on.");
            Assert.AreEqual(4, shown.ActiveDays);
            Assert.IsFalse(built.Trend.Any(d => d.Withheld) || built.Trend.Any(d => d.Turns == null), "The shared build is never edited.");

            var withheldTurns = shown.Turns - shown.Trend.Where(d => !d.Withheld).Sum(d => d.Turns);
            Assert.AreEqual(built.Trend[1].Turns + built.Trend[2].Turns, withheldTurns,
                "What the total less the dates shown gives back is two dates together, one of them of 6 people.");
        }

        [TestMethod]
        public void DatesOfOnlyFewPeople_AreAllWithheld_ButNotTheirTotal_WhenTheTotalIsOfFiveOrMore()
        {
            var shown = AgentProfileFloor.ForReader(Summary(users: 6, days: new[] { 2, 3, 1 }, departments: new[] { 6 }), Min);

            Assert.IsFalse(shown.Withheld);
            Assert.IsTrue(shown.Trend.All(d => d.Withheld));
            Assert.AreEqual(6, shown.Users);
        }

        [TestMethod]
        public void ADateShown_KeepsItsTurnsButNeverItsPeople_SoThePeriodsPeopleLessADatesNeverGiveThoseAbsentThatDate()
        {
            // The same five people use the agent on two dates, and a sixth uses it alone on a third.
            var built = Summary(users: 6, days: new[] { 5, 5, 1 }, departments: new[] { 6 });

            var shown = AgentProfileFloor.ForReader(built, Min);

            Assert.IsFalse(shown.Withheld);
            Assert.AreEqual(6, shown.Users, "The period's people are shown.");
            Assert.IsTrue(shown.Trend[2].Withheld, "The sixth person's date.");
            Assert.AreEqual(1, shown.Trend.Take(2).Count(d => d.Withheld), "One five-person date protects it.");
            Assert.IsTrue(shown.Trend.Where(d => d.Withheld).All(d => d.Turns == null && d.Users == null));
            var dateShown = shown.Trend.Single(d => !d.Withheld);
            Assert.IsNull(dateShown.Users, "6 people in the period less 5 on the date would be the one person absent that date.");
            Assert.AreEqual(15L, dateShown.Turns, "A date shown keeps its turns.");
            Assert.IsFalse(shown.Trend.Any(d => built.Trend.Any(b => ReferenceEquals(b, d))), "Every date is a new row.");

            CollectionAssert.AreEqual(new int?[] { 5, 5, 1 }, built.Trend.Select(d => d.Users).ToArray(), "The shared build is never edited.");
            Assert.IsFalse(built.Trend.Any(d => d.Withheld));
            CollectionAssert.AreEqual(new int?[] { 5, 5, 1 }, AgentProfileFloor.ForReader(built, null).Trend.Select(d => d.Users).ToArray(),
                "A reader with See PII is given the people per date.");
        }

        [TestMethod]
        public void ADepartmentOfOneToFourPeople_IsLeftOut_WithTheSmallestDepartmentListed()
        {
            var built = Summary(users: 28, days: new[] { 28 }, departments: new[] { 12, 7, 6, 3 });

            var shown = AgentProfileFloor.ForReader(built, Min);

            CollectionAssert.AreEqual(new[] { "Department 1", "Department 2" }, shown.Departments.Select(d => d.Name).ToArray(),
                "The 3-person department, and the 6-person one so that the people less the rows shown are never the 3 alone.");
            Assert.IsTrue(shown.MoreDepartments);
            Assert.AreEqual(4, built.Departments.Count, "The shared build is never edited.");

            var withSeePii = AgentProfileFloor.ForReader(built, null);
            Assert.AreEqual(4, withSeePii.Departments.Count, "A reader with See PII is given every department.");
            Assert.IsFalse(withSeePii.MoreDepartments);
            Assert.IsNull(withSeePii.MinPeople);
        }

        [TestMethod]
        public void ADepartmentListThatGoesOnPastTheTop_LeavesOutItsSmallestListedDepartmentToo()
        {
            var ranked = Enumerable.Range(0, AgentProfileSql.TopDepartments + 1).Select(i => 40 - i).ToArray();
            var built = Summary(users: ranked.Sum(), days: new[] { ranked.Sum() }, departments: ranked);

            var shown = AgentProfileFloor.ForReader(built, Min);
            Assert.AreEqual(AgentProfileSql.TopDepartments - 1, shown.Departments.Count,
                "The departments past the list could be one small department's people, so the smallest listed goes too.");
            Assert.IsFalse(shown.Departments.Any(d => d.Users == ranked[AgentProfileSql.TopDepartments - 1]));
            Assert.IsTrue(shown.MoreDepartments);

            var withSeePii = AgentProfileFloor.ForReader(built, null);
            Assert.AreEqual(AgentProfileSql.TopDepartments, withSeePii.Departments.Count);
            Assert.IsTrue(withSeePii.MoreDepartments);

            var exactlyTheTop = Summary(users: 400, days: new[] { 400 }, departments: Enumerable.Repeat(20, AgentProfileSql.TopDepartments).ToArray());
            var all = AgentProfileFloor.ForReader(exactlyTheTop, Min);
            Assert.AreEqual(AgentProfileSql.TopDepartments, all.Departments.Count, "A list that ends inside the top loses nothing.");
            Assert.IsFalse(all.MoreDepartments);
        }

        [TestMethod]
        public void AReaderWithSeePii_IsGivenEveryFigure_EvenOfOneToFourPeople()
        {
            var built = Summary(users: 3, days: new[] { 3, 1 }, departments: new[] { 2, 1 });

            var shown = AgentProfileFloor.ForReader(built, null);

            Assert.IsFalse(shown.Withheld);
            Assert.IsNull(shown.MinPeople);
            Assert.AreEqual(3, shown.Users);
            Assert.AreEqual(built.Turns, shown.Turns);
            Assert.IsFalse(shown.Trend.Any(d => d.Withheld));
            Assert.AreEqual(2, shown.Departments.Count);
        }

        [TestMethod]
        public void ADateWhoseTurnsNoPersonWasFoundFor_IsWithheld_WithTheSmallestDateOfFiveOrMore_NeverShownAsNobodysTurns()
        {
            var built = WithUnattributedTurns(Summary(users: 14, days: new[] { 10, 6, 8 }, departments: new[] { 14 }), day: 3, turns: 4);

            var shown = AgentProfileFloor.ForReader(built, Min);

            Assert.IsFalse(shown.Withheld);
            CollectionAssert.AreEqual(new[] { false, true, false, true }, shown.Trend.Select(d => d.Withheld).ToArray(),
                "The date of the 4 turns no person was found for counts as one person, so the 6-person date protects it.");
            Assert.IsTrue(shown.Trend.Where(d => d.Withheld).All(d => d.Turns == null && d.Users == null));
            Assert.AreEqual(built.Trend[1].Turns + built.Trend[3].Turns, shown.Turns - shown.Trend.Where(d => !d.Withheld).Sum(d => d.Turns),
                "The total less the dates shown is the 4 turns together with a date of 6 people, never the 4 turns alone.");

            var withSeePii = AgentProfileFloor.ForReader(built, null);
            Assert.AreEqual("0|4", $"{withSeePii.Trend[3].Users}|{withSeePii.Trend[3].Turns}", "A reader with See PII is given the date as built.");
        }

        [TestMethod]
        public void AnAgentWhoseOnlyTurnsNoPersonWasFoundFor_IsWithheld_NotShownAsUsedByNobody()
        {
            var built = WithUnattributedTurns(Summary(users: 0, days: new int[0], departments: new int[0]), day: 0, turns: 7);

            var shown = AgentProfileFloor.ForReader(built, Min);

            Assert.IsTrue(shown.Withheld, "Turns were made, by an unknown number of people that could be one.");
            Assert.IsNull(shown.Turns);
            Assert.IsNull(shown.Users);
            Assert.IsNull(shown.ActiveDays);
            Assert.AreEqual(0, shown.Trend.Count);
            Assert.AreEqual(0, shown.Departments.Count);

            var withSeePii = AgentProfileFloor.ForReader(built, null);
            Assert.IsFalse(withSeePii.Withheld);
            Assert.AreEqual("0|7", $"{withSeePii.Users}|{withSeePii.Turns}", "A reader with See PII is given the agent as built.");
        }

        [TestMethod]
        public void TurnsNoPersonWasFoundFor_OnADateOfFiveOrMorePeople_AreShownInThatDatesTurns()
        {
            var built = WithUnattributedTurns(Summary(users: 8, days: new[] { 8, 6 }, departments: new[] { 8 }), day: 0, turns: 5);

            var shown = AgentProfileFloor.ForReader(built, Min);

            Assert.IsFalse(shown.Trend[0].Withheld, "8 people are behind the date, so its turns are not any one person's.");
            Assert.AreEqual(29L, shown.Trend[0].Turns, "The 8 people's 24 turns and the 5 no person was found for.");
            Assert.IsNull(shown.Trend[0].Users, "People per date are shown only with See PII.");
            Assert.IsFalse(shown.Trend[1].Withheld);
            Assert.AreEqual(47L, shown.Turns);
        }

        [TestMethod]
        public void WithTurnsNoPersonWasFoundFor_TheSmallestDepartmentListedIsStillLeftOut_AndNoDepartmentCarriesTurns()
        {
            var built = Summary(users: 25, days: new[] { 25 }, departments: new[] { 12, 8, 5 });
            built.Trend[0].Turns = built.Turns = built.Departments.Sum(d => d.Turns);

            var withoutThem = AgentProfileFloor.ForReader(built, Min);
            Assert.AreEqual(3, withoutThem.Departments.Count, "Every department is of five or more.");
            Assert.IsFalse(withoutThem.MoreDepartments);

            WithUnattributedTurns(built, day: 0, turns: 3);
            var shown = AgentProfileFloor.ForReader(built, Min);

            CollectionAssert.AreEqual(new[] { "Department 1", "Department 2" }, shown.Departments.Select(d => d.Name).ToArray(),
                "The rule from when departments carried turns stays, so withholding their turns shows no department withheld before.");
            Assert.IsTrue(shown.MoreDepartments);
            Assert.IsTrue(shown.Departments.All(d => d.Turns == null),
                "No department carries turns, so the period's turns less the departments' are never the 3 turns no person was found for.");

            var withSeePii = AgentProfileFloor.ForReader(built, null);
            Assert.AreEqual(3, withSeePii.Departments.Count, "A reader with See PII is given every department.");
            Assert.IsFalse(withSeePii.MoreDepartments);
            Assert.AreEqual(built.Turns - built.UnattributedTurns, withSeePii.Departments.Sum(d => d.Turns), "With their turns.");
        }

        /// <summary>
        /// The shape of final critique round 0's C1, all synthetic: a date only one department's people used the agent on, a
        /// date of two people that is withheld, and a department of one person. Turns add up over dates and over departments
        /// alike, so a department's turns beside its date's would give back one person's turns on the withheld date. A
        /// department carries its people and never its turns, as a date carries its turns and never its people.
        /// </summary>
        [TestMethod]
        public void ADepartmentListed_KeepsItsPeopleButNeverItsTurns_SoADepartmentLessADateNeverGivesBackAWithheldDatesTurns()
        {
            var built = new AgentProfileSummary
            {
                Agent = new AgentProfileAgent { AgentKey = DeclarativeKey, Name = "Contoso Travel Assistant" },
                From = Day0,
                To = Day0.AddDays(27),
                Turns = 67,
                Users = 12,
                ActiveDays = 3,
                FirstActiveDate = Day0,
                LastActiveDate = Day0.AddDays(2),
                Trend = new List<AgentProfileDay>
                {
                    // Department A's six people, and no one else.
                    new AgentProfileDay { Date = Day0, Users = 6, Turns = 24 },
                    // Department B's five people.
                    new AgentProfileDay { Date = Day0.AddDays(1), Users = 5, Turns = 25 },
                    // One of Department A's people, with 7 turns, and Department C's one person, with 11.
                    new AgentProfileDay { Date = Day0.AddDays(2), Users = 2, Turns = 18 },
                },
                Departments = new List<AgentProfileDepartment>
                {
                    new AgentProfileDepartment { Name = "Department A", Users = 6, Turns = 31 },
                    new AgentProfileDepartment { Name = "Department B", Users = 5, Turns = 25 },
                    new AgentProfileDepartment { Name = "Department C", Users = 1, Turns = 11 },
                },
            };

            var shown = AgentProfileFloor.ForReader(built, Min);

            Assert.IsFalse(shown.Withheld);
            CollectionAssert.AreEqual(new[] { "24", "withheld", "withheld" },
                shown.Trend.Select(d => d.Withheld ? "withheld" : d.Turns.ToString()).ToArray(),
                "The two-person date is withheld with the five-person date that protects it; the date only Department A used is shown.");
            CollectionAssert.AreEqual(new[] { "Department A|6" }, shown.Departments.Select(d => $"{d.Name}|{d.Users}").ToArray(),
                "Department C's one person is left out, and with it Department B, the smallest still listed.");
            Assert.IsTrue(shown.Departments.All(d => d.Turns == null),
                "Department A's 31 turns less its date's 24 would be the 7 turns one of its people made on the withheld date.");
            Assert.AreEqual(6, shown.Users - shown.Departments.Sum(d => d.Users),
                "The people left out are Department B's five and Department C's one, together.");
            Assert.IsFalse(shown.Departments.Any(d => built.Departments.Any(b => ReferenceEquals(b, d))), "Every department is a new row.");

            var json = JObject.Parse(new ObjectContent<AgentProfileSummary>(shown, new JsonMediaTypeFormatter()).ReadAsStringAsync().Result);
            Assert.IsTrue(json["departments"].All(d => d["turns"] != null && d["turns"].Type == JTokenType.Null),
                $"A department shown to a reader without See PII is written with null turns: {json}");

            CollectionAssert.AreEqual(new long?[] { 31, 25, 11 }, built.Departments.Select(d => d.Turns).ToArray(), "The shared build is never edited.");
            CollectionAssert.AreEqual(new[] { "Department A|6|31", "Department B|5|25", "Department C|1|11" },
                AgentProfileFloor.ForReader(built, null).Departments.Select(d => $"{d.Name}|{d.Users}|{d.Turns}").ToArray(),
                "A reader with See PII is given every department with its turns.");
        }

        [TestMethod]
        public void TheTurnsNoPersonWasFoundFor_AreOnNoCopyForAReader_AndNeverOnTheWire_InJsonOrXml()
        {
            var built = WithUnattributedTurns(Summary(users: 25, days: new[] { 25 }, departments: new[] { 12, 8, 5 }), day: 0, turns: 7);

            foreach (var minimumPeople in new int?[] { Min, null })
            {
                var reader = minimumPeople.HasValue ? "a reader without See PII" : "a reader with See PII";
                var shown = AgentProfileFloor.ForReader(built, minimumPeople);
                Assert.AreEqual(0L, shown.UnattributedTurns, $"The copy for {reader} never carries the figure only the floor reads.");

                foreach (var formatter in new MediaTypeFormatter[] { new JsonMediaTypeFormatter(), new XmlMediaTypeFormatter() })
                {
                    var wire = new ObjectContent<AgentProfileSummary>(shown, formatter).ReadAsStringAsync().Result;
                    StringAssert.Contains(wire, DeclarativeKey, $"{formatter.GetType().Name} wrote the summary for {reader}.");
                    Assert.IsFalse(wire.IndexOf("UnattributedTurns", StringComparison.OrdinalIgnoreCase) >= 0,
                        $"{formatter.GetType().Name} sent the turns no person was found for to {reader}: {wire}");
                }
            }

            Assert.AreEqual(7L, built.UnattributedTurns, "The shared build keeps the figure the floor reads.");
        }

        [TestMethod]
        public void ADateShownToAReaderWithoutSeePii_GoesOnTheWireWithItsTurns_AndNullPeople_InJson()
        {
            var built = Summary(users: 6, days: new[] { 5, 5, 1 }, departments: new[] { 6 });

            foreach (var minimumPeople in new int?[] { Min, null })
            {
                var json = new ObjectContent<AgentProfileSummary>(AgentProfileFloor.ForReader(built, minimumPeople), new JsonMediaTypeFormatter())
                    .ReadAsStringAsync().Result;
                var dates = JObject.Parse(json)["trend"].Where(d => !(bool)d["withheld"]).ToList();
                Assert.IsTrue(dates.Count > 0, json);
                Assert.IsTrue(dates.All(d => d["turns"].Type == JTokenType.Integer), json);
                if (minimumPeople.HasValue)
                {
                    Assert.IsTrue(dates.All(d => d["users"] != null && d["users"].Type == JTokenType.Null),
                        $"A date shown to a reader without See PII is written with null people: {json}");
                }
                else
                {
                    CollectionAssert.AreEqual(new[] { 5, 5, 1 }, dates.Select(d => (int)d["users"]).ToArray(),
                        $"A reader with See PII is given the people per date: {json}");
                }
            }
        }

        [TestMethod]
        public void BilledCredits_AddUpOnlyTheLinesTheLedgerFloorShows_AndSaySomeWereLeftOut()
        {
            var lines = new List<AgentProfileCreditLine>
            {
                Line(0, "env-a", "Contoso Production", 10.5m, shown: true),
                Line(0, "env-b", null, 4m, shown: false),
                Line(1, "env-a", "Contoso Production", 2m, shown: true),
                Line(2, "ENV-A", null, 1.25m, shown: true),
            };

            var floored = AgentProfileFloor.Credits(lines, anyLedgerLines: true, seePii: false);
            Assert.AreEqual(AgentProfileCreditStates.Matched, floored.State);
            Assert.AreEqual(13.75m, floored.BilledCredits, "The withheld line is in no figure, so no total less another gives it back.");
            Assert.IsFalse(floored.Withheld);
            Assert.IsTrue(floored.SomeLinesWithheld);
            CollectionAssert.AreEqual(new[] { Day0, Day0.AddDays(1), Day0.AddDays(2) }, floored.Days.Select(d => d.Date).ToArray());
            Assert.AreEqual(10.5m, floored.Days[0].BilledCredits);
            Assert.AreEqual(1, floored.Environments.Count, "Environment ids are matched as the ledger stores them, ignoring case.");
            Assert.AreEqual("Contoso Production", floored.Environments[0].EnvironmentName);

            var withSeePii = AgentProfileFloor.Credits(lines, anyLedgerLines: true, seePii: true);
            Assert.AreEqual(17.75m, withSeePii.BilledCredits);
            Assert.IsFalse(withSeePii.SomeLinesWithheld);
            CollectionAssert.AreEqual(new[] { "env-a", "env-b" }, withSeePii.Environments.Select(e => e.EnvironmentId).ToArray(),
                "Most credits first.");
        }

        [TestMethod]
        public void BilledCredits_AreWithheld_NeverZero_WhenTheFloorShowsNoneOfTheAgentsLines()
        {
            var credits = AgentProfileFloor.Credits(new[] { Line(0, "env-a", null, 3m, shown: false) }, anyLedgerLines: true, seePii: false);

            Assert.AreEqual(AgentProfileCreditStates.Matched, credits.State);
            Assert.IsTrue(credits.Withheld);
            Assert.IsNull(credits.BilledCredits);
            Assert.AreEqual(0, credits.Days.Count);
            Assert.AreEqual(0, credits.Environments.Count);
        }

        [TestMethod]
        public void BilledCredits_TellNoLineForThisAgent_FromNoLedgerImported()
        {
            var noMatch = AgentProfileFloor.Credits(new AgentProfileCreditLine[0], anyLedgerLines: true, seePii: true);
            Assert.AreEqual(AgentProfileCreditStates.NoMatchingLines, noMatch.State);
            Assert.IsNull(noMatch.BilledCredits, "No line carries the key, which does not prove the agent cost nothing.");

            var notImported = AgentProfileFloor.Credits(null, anyLedgerLines: false, seePii: true);
            Assert.AreEqual(AgentProfileCreditStates.NotImported, notImported.State);
            Assert.IsNull(notImported.BilledCredits);
        }

        #endregion

        #region The request

        [DataTestMethod]
        [DataRow(null, 28)]
        [DataRow(7, 7)]
        [DataRow(1, 7)]
        [DataRow(-3, 7)]
        [DataRow(30, 28)]
        [DataRow(59, 28)]
        [DataRow(60, 90)]
        [DataRow(135, 90)]
        [DataRow(136, 180)]
        [DataRow(100000, 180)]
        public void ARollingWindow_IsSnappedToTheNearestOffered_TheShorterOnATie_AndEndsToday(int? days, int expectedDays)
        {
            var now = new DateTime(2026, 9, 30, 23, 59, 0, DateTimeKind.Utc);

            var window = AgentProfileController.ParseWindow(now, days, null, null);

            Assert.AreEqual(now.Date, window.To);
            Assert.AreEqual(now.Date.AddDays(-(expectedDays - 1)), window.From);
            Assert.AreEqual(now.Date.AddDays(1), window.ToExclusive);
        }

        [TestMethod]
        public void ExplicitDates_WinOverDays_AreSwappedWhenReversed_AndCutToTheLatestWidestWindow()
        {
            var now = new DateTime(2026, 9, 30, 8, 0, 0, DateTimeKind.Utc);

            var both = AgentProfileController.ParseWindow(now, 7, "2026-09-01", "2026-09-10");
            Assert.AreEqual(new DateTime(2026, 9, 1), both.From);
            Assert.AreEqual(new DateTime(2026, 9, 10), both.To);
            Assert.AreEqual("2026-09-01..2026-09-10", both.Key);

            var reversed = AgentProfileController.ParseWindow(now, null, "2026-09-10", "2026-09-01");
            Assert.AreEqual(both.Key, reversed.Key);

            var onlyTo = AgentProfileController.ParseWindow(now, null, null, "2026-09-10");
            Assert.AreEqual(new DateTime(2026, 8, 14), onlyTo.From, "28 dates ending on the date given.");

            var onlyFrom = AgentProfileController.ParseWindow(now, null, "2026-09-01", null);
            Assert.AreEqual(now.Date, onlyFrom.To);

            var wide = AgentProfileController.ParseWindow(now, null, "2024-01-01", "2026-09-30");
            Assert.AreEqual(new DateTime(2026, 9, 30), wide.To);
            Assert.AreEqual(new DateTime(2026, 9, 30).AddDays(-(AgentProfileController.MaxDays - 1)), wide.From);

            Assert.ThrowsException<ArgumentException>(() => AgentProfileController.ParseWindow(now, null, "the first of September", null));
        }

        [TestMethod]
        public void TheAgentKey_IsRequired_AndNoLongerThanAnyAgentId()
        {
            Assert.AreEqual(DeclarativeKey, AgentProfileController.ParseAgentKey(DeclarativeKey));
            Assert.ThrowsException<ArgumentException>(() => AgentProfileController.ParseAgentKey(null));
            Assert.ThrowsException<ArgumentException>(() => AgentProfileController.ParseAgentKey("   "));
            Assert.ThrowsException<ArgumentException>(() =>
                AgentProfileController.ParseAgentKey(new string('a', AgentProfileController.MaxAgentKeyLength + 1)));
        }

        #endregion

        #region The agent

        [TestMethod]
        public void TheAgent_IsNamedByItsNewestRealName_WithItsOtherNamesListed_AndClassifiedFromItsKey()
        {
            var rows = new List<AgentRow>
            {
                new AgentRow { Id = 1, Name = "Contoso Travel Helper", NameSeenUtc = Day0 },
                new AgentRow { Id = 2, Name = " Contoso Travel Assistant ", NameSeenUtc = Day0.AddDays(10) },
                new AgentRow { Id = 3, Name = "contoso_travelAgent", NameSeenUtc = Day0.AddDays(20), NameIsFallback = true },
                new AgentRow { Id = 4, Name = "contoso travel helper" },
                new AgentRow { Id = 5, Name = "  " },
            };

            var agent = AgentProfileController.Describe(DeclarativeKey, rows);

            Assert.AreEqual(DeclarativeKey, agent.AgentKey);
            Assert.AreEqual("Contoso Travel Assistant", agent.Name, "A schema-name fallback never wins over a display name, however recent.");
            CollectionAssert.AreEqual(new[] { "Contoso Travel Helper", "contoso_travelAgent" }, agent.OtherNames,
                "Each other name once, whatever its case.");
            Assert.AreEqual(CopilotAgentOriginKeys.CustomerBuilt, agent.OriginKey);
            Assert.AreEqual(CopilotSpendAgentKindKeys.Declarative, agent.KindKey);
        }

        [TestMethod]
        public void AnAgentWhoseKeyCannotBePlaced_IsCustomerBuiltOnlyWhenTheImporterSaidSo()
        {
            const string bareKey = "00000000-0000-0000-0000-0000000000b2";

            var unplaced = AgentProfileController.Describe(bareKey, new[] { new AgentRow { Id = 1, Name = null } });
            Assert.IsNull(unplaced.Name, "No record named it, and no name is made up.");
            Assert.AreEqual(0, unplaced.OtherNames.Count);
            Assert.AreEqual(CopilotAgentOriginKeys.Unknown, unplaced.OriginKey);
            Assert.AreEqual(CopilotSpendAgentKindKeys.Unknown, unplaced.KindKey);

            var custom = AgentProfileController.Describe(bareKey, new[]
            {
                new AgentRow { Id = 1, Name = "Contoso Desk", IsCustomAgent = false },
                new AgentRow { Id = 2, Name = "Contoso Desk", IsCustomAgent = true },
            });
            Assert.AreEqual(CopilotAgentOriginKeys.CustomerBuilt, custom.OriginKey);
            Assert.AreEqual(0, custom.OtherNames.Count);
        }

        #endregion

        /// <summary>
        /// A built summary: <paramref name="days"/> people per date from <see cref="Day0"/>, each with 3 turns per person, and
        /// departments ranked as given, each with 2 turns per person.
        /// </summary>
        private static AgentProfileSummary Summary(int users, int[] days, int[] departments)
        {
            var trend = days
                .Select((people, i) => new AgentProfileDay { Date = Day0.AddDays(i), Users = people, Turns = people * 3L })
                .ToList();
            return new AgentProfileSummary
            {
                Agent = new AgentProfileAgent { AgentKey = DeclarativeKey, Name = "Contoso Travel Assistant" },
                From = Day0,
                To = Day0.AddDays(27),
                Turns = trend.Sum(d => d.Turns ?? 0),
                Users = users,
                ActiveDays = trend.Count,
                FirstActiveDate = trend.Count > 0 ? trend[0].Date : (DateTime?)null,
                LastActiveDate = trend.Count > 0 ? trend[trend.Count - 1].Date : (DateTime?)null,
                Trend = trend,
                Departments = departments
                    .Select((people, i) => new AgentProfileDepartment { Name = "Department " + (i + 1), Users = people, Turns = people * 2L })
                    .ToList(),
            };
        }

        /// <summary>
        /// Adds <paramref name="turns"/> turns no person was found for on the date <paramref name="day"/> days from
        /// <see cref="Day0"/>, as the build counts them: in the period's turns and the date's, in no department, and adding
        /// no one to the people.
        /// </summary>
        private static AgentProfileSummary WithUnattributedTurns(AgentProfileSummary built, int day, long turns)
        {
            var date = Day0.AddDays(day);
            var row = built.Trend.FirstOrDefault(d => d.Date == date);
            if (row == null)
            {
                row = new AgentProfileDay { Date = date, Users = 0, Turns = 0 };
                built.Trend.Add(row);
                built.Trend.Sort((a, b) => a.Date.CompareTo(b.Date));
            }

            row.Turns += turns;
            built.Turns += turns;
            built.UnattributedTurns += turns;
            built.ActiveDays = built.Trend.Count;
            built.FirstActiveDate = built.Trend[0].Date;
            built.LastActiveDate = built.Trend[built.Trend.Count - 1].Date;
            return built;
        }

        private static AgentProfileCreditLine Line(int day, string environmentId, string environmentName, decimal credits, bool shown) =>
            new AgentProfileCreditLine
            {
                UsageDate = Day0.AddDays(day),
                EnvironmentId = environmentId,
                EnvironmentName = environmentName,
                BilledCredits = credits,
                Shown = shown ? 1 : 0,
            };
    }
}
