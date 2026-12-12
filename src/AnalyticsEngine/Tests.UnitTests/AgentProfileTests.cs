extern alias AnalyticsWeb;

using Common.Entities.AgentProfile;
using Common.Entities.Copilot;
using Common.Entities.CopilotSpend;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Data.SqlTypes;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using AgentProfileController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.AgentProfileAPIController;
using AgentRow = AnalyticsWeb::Web.AnalyticsWeb.Controllers.AgentProfileAPIController.AgentRow;
using WebApiCompatibleJson = AnalyticsWeb::Web.AnalyticsWeb.WebApiCompatibleJson;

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

        /// <summary>
        /// The shape of final critique round 1's C1, all synthetic. The weekly agent report gives a reader without See PII each
        /// Monday-based week's turns of an agent five or more people used across its window, counted as this profile counts
        /// them, on the same UTC dates (<c>ReportsAPIController.BuildCopilotAgentsQuery</c>). A week's turns less the dates
        /// of that week shown here are the week's withheld dates together, so the date of five or more people that protects a
        /// small date has to be in the small date's own week: one in another week leaves the small date alone in its week.
        /// </summary>
        [TestMethod]
        public void ADateOfOneToFourPeople_IsWithheldWithADateOfFiveOrMoreOfItsOwnWeek_SoTheWeeklyAgentReportLessTheDatesShownNeverGivesItBack()
        {
            // Tuesday 1 and Wednesday 2 September 2026 are in the week of Monday 31 August; Tuesday 8 September is in the next.
            var built = Dated(7, (Day0, 1, 0L), (Day0.AddDays(1), 6, 0L), (Day0.AddDays(7), 5, 0L));

            var shown = AgentProfileFloor.ForReader(built, Min);

            Assert.IsFalse(shown.Withheld);
            CollectionAssert.AreEqual(new[] { true, true, false }, shown.Trend.Select(d => d.Withheld).ToArray(),
                "The one-person date is withheld with the six-person date of its own week, so the five-person date of the next "
                + "week is shown.");

            var weeks = WeeksLessTheDatesShown(built, shown);
            Assert.AreEqual(built.Trend[0].Turns + built.Trend[1].Turns, weeks[MondayOn(Day0)],
                "The week's turns less its dates shown are the one person's turns together with the six people's, never alone.");
            Assert.AreEqual(0L, weeks[MondayOn(Day0.AddDays(7))], "The next week's only date is shown.");
            Assert.AreEqual(weeks[MondayOn(Day0)], shown.Turns - shown.Trend.Where(d => !d.Withheld).Sum(d => d.Turns),
                "The period's turns less the dates shown give back the same two dates together.");
        }

        /// <summary>
        /// The shape of final critique round 2's C1, all synthetic: a whole Monday-based week whose only date anyone used the
        /// agent on is of one to four people, in a period another week's five or more people qualify. The weekly agent report
        /// gives a reader without See PII that week's turns, which are that date's alone, so listing the date, even withheld,
        /// would say which date they were made on. Every date of the week is listed withheld, whether anyone used the agent
        /// on it or not, and the first date the agent was used on, which is that date, is not given. This is about the trend
        /// and those dates only: the period's active days and turns stay, and where they leave no choice they can still say
        /// which dates had turns (hardening critique round 5, #2; recorded in <c>PortalPrivacyFloorTests.Registry</c>).
        /// </summary>
        [TestMethod]
        public void AWeekWhoseDatesAreAllOfOneToFourPeople_IsListedWholeAndWithheld_SoTheTrendNeverSaysWhichDayTheWeeklyAgentReportsFigureCameFrom()
        {
            // Wednesday 9 September 2026 is the only date of the week of Monday 7 September; the next week has the people.
            var monday = new DateTime(2026, 9, 7, 0, 0, 0, DateTimeKind.Utc);
            var built = Dated(9, (monday.AddDays(2), 2, 0L), (monday.AddDays(8), 7, 0L), (monday.AddDays(10), 6, 0L));
            built.From = monday.AddDays(-7);
            built.To = monday.AddDays(20);

            var shown = AgentProfileFloor.ForReader(built, Min);

            Assert.IsFalse(shown.Withheld);
            CollectionAssert.AreEqual(Enumerable.Range(0, 7).Select(i => monday.AddDays(i)).ToArray(),
                shown.Trend.Where(d => MondayOn(d.Date) == monday).Select(d => d.Date).ToArray(),
                "Every date of the week is listed, so the reader cannot tell which of them the weekly report's figure was made on.");
            Assert.IsTrue(shown.Trend.Where(d => MondayOn(d.Date) == monday).All(d => d.Withheld && d.Turns == null && d.Users == null));
            Assert.IsNull(shown.FirstActiveDate, "The first date the agent was used on is the week's only date.");
            Assert.AreEqual(monday.AddDays(10), shown.LastActiveDate, "The last is in a week of five or more people, and is given.");
            Assert.AreEqual(3, shown.ActiveDays, "Active days stay: here they say how many dates, not which.");
            Assert.AreEqual(built.Turns, shown.Turns);
            Assert.AreEqual(9, shown.Users);
            CollectionAssert.AreEqual(new[] { "2026-09-15:21", "2026-09-17:withheld" },
                shown.Trend.Where(d => MondayOn(d.Date) != monday)
                    .Select(d => $"{d.Date:yyyy-MM-dd}:{(d.Withheld ? "withheld" : d.Turns.ToString())}").ToArray(),
                "No date of the next week is small, so the period's six-person date protects the two people's date there.");

            var weeks = WeeksLessTheDatesShown(built, shown);
            Assert.AreEqual(built.Trend[0].Turns, weeks[monday],
                "The weekly report less the dates shown is still the week's figure, and the trend no longer says which of the week's dates it was made on.");
            Assert.AreEqual(3, built.Trend.Count, "The shared build is never edited.");
            Assert.AreEqual(monday.AddDays(2), built.FirstActiveDate);

            var withSeePii = AgentProfileFloor.ForReader(built, null);
            CollectionAssert.AreEqual(built.Trend.Select(d => d.Date).ToArray(), withSeePii.Trend.Select(d => d.Date).ToArray(),
                "A reader with See PII is given the dates as built.");
            Assert.AreEqual(monday.AddDays(2), withSeePii.FirstActiveDate);
        }

        /// <summary>
        /// The weekly guarantee over many synthetic trends: weeks across a month's or a year's end, trends that start
        /// mid-week, gaps, dates whose only turns no person was found for, and a seeded random batch. In every Monday-based
        /// week with a withheld date of one to four people, the week's withheld dates include a date of five or more, or they
        /// are every date of that week with anyone behind it (the week's turns are then the weekly report's own figure, held
        /// to that report's floor), and such a week is listed whole: every date of it in the period, each withheld, and the
        /// first or last date the agent was used on is not given when it falls in it (final critique round 2, C1). The
        /// period's guarantee holds as before, and a date of five or more is withheld only to protect a small date: the
        /// fewest people of its week, one at most a week, or the period's when no week needed one.
        /// </summary>
        [TestMethod]
        public void InEveryWeek_TheDatesWithheldIncludeADateOfFiveOrMore_OrEveryDateOfThatWeek_AndThePeriodsGuaranteeStillHolds()
        {
            DateTime D(int year, int month, int day) => new DateTime(year, month, day);
            bool IsSmall(int people) => people > 0 && people < Min;

            var trends = new List<(DateTime Date, int People, long Unattributed)[]>
            {
                // The critique's shape.
                new[] { (Day0, 1, 0L), (Day0.AddDays(1), 6, 0L), (Day0.AddDays(7), 5, 0L) },
                // The week of Monday 28 September 2026 runs to Sunday 4 October, across a month's end.
                new[] { (D(2026, 9, 30), 2, 0L), (D(2026, 10, 1), 9, 0L), (D(2026, 10, 2), 7, 0L), (D(2026, 10, 5), 5, 0L) },
                // Starting on a Saturday, with a small date in each week.
                new[] { (D(2026, 9, 5), 1, 0L), (D(2026, 9, 6), 8, 0L), (D(2026, 9, 7), 6, 0L), (D(2026, 9, 9), 3, 0L), (D(2026, 9, 10), 12, 0L) },
                // A week of small dates only, one of them of turns no person was found for, then a week of none.
                new[] { (D(2026, 9, 14), 2, 0L), (D(2026, 9, 15), 0, 4L), (D(2026, 9, 21), 5, 0L), (D(2026, 9, 22), 10, 0L) },
                // Across a year's end, with gaps.
                new[] { (D(2026, 12, 29), 6, 0L), (D(2026, 12, 31), 1, 0L), (D(2027, 1, 3), 5, 2L), (D(2027, 1, 6), 4, 0L), (D(2027, 1, 8), 9, 0L) },
            };

            var random = new Random(968);
            for (var n = 0; n < 300; n++)
            {
                var start = new DateTime(2026, 1, 1).AddDays(random.Next(365));
                var length = 1 + random.Next(60);
                var dates = new List<(DateTime Date, int People, long Unattributed)>();
                for (var i = 0; i < length; i++)
                {
                    if (random.Next(4) == 0) continue;
                    var people = random.Next(3) == 0 ? random.Next(0, Min) : random.Next(Min, 13);
                    dates.Add((start.AddDays(i), people, people == 0 || random.Next(6) == 0 ? 1L + random.Next(5) : 0L));
                }

                trends.Add(dates.ToArray());
            }

            var weeksChecked = 0;
            var weeksListedWhole = 0;
            foreach (var trend in trends)
            {
                var built = Dated(40, trend);
                var shown = AgentProfileFloor.ForReader(built, Min);
                var builtByDate = built.Trend.ToDictionary(d => d.Date);
                var trace = string.Join(", ", shown.Trend.Select(s => builtByDate.TryGetValue(s.Date, out var b)
                    ? $"{s.Date:yyyy-MM-dd}:{b.Users}/{b.Turns}{(s.Withheld ? " withheld" : string.Empty)}"
                    : $"{s.Date:yyyy-MM-dd}:none{(s.Withheld ? " withheld" : string.Empty)}"));

                CollectionAssert.AreEqual(shown.Trend.Select(d => d.Date).Distinct().OrderBy(d => d).ToArray(),
                    shown.Trend.Select(d => d.Date).ToArray(), "One row per date, oldest first: " + trace);
                var shownByDate = shown.Trend.ToDictionary(d => d.Date);
                Assert.IsTrue(built.Trend.All(b => shownByDate.ContainsKey(b.Date)), "A date anyone used the agent on is always listed: " + trace);
                Assert.IsTrue(shown.Trend.All(d => d.Withheld ? d.Turns == null && d.Users == null : d.Users == null), trace);
                var dates = built.Trend
                    .Select(b => (b.Date, People: AgentProfileFloor.PeopleBehind(b.Users ?? 0, b.Turns ?? 0), shownByDate[b.Date].Withheld))
                    .ToList();
                Assert.IsTrue(dates.All(d => !IsSmall(d.People) || d.Withheld), "Every date of one to four people is withheld: " + trace);

                var wholeWeeks = dates
                    .Where(d => d.People > 0)
                    .GroupBy(d => MondayOn(d.Date))
                    .Where(week => week.All(d => IsSmall(d.People)))
                    .Select(week => week.Key)
                    .ToList();
                foreach (var monday in wholeWeeks)
                {
                    weeksListedWhole++;
                    CollectionAssert.AreEqual(
                        Enumerable.Range(0, 7).Select(i => monday.AddDays(i)).Where(d => d >= built.From && d <= built.To).ToArray(),
                        shown.Trend.Where(d => MondayOn(d.Date) == monday).Select(d => d.Date).ToArray(),
                        $"The week of {monday:yyyy-MM-dd} has only dates of one to four people, so every date of it in the period is listed: {trace}");
                    Assert.IsTrue(shown.Trend.Where(d => MondayOn(d.Date) == monday).All(d => d.Withheld), trace);
                }

                Assert.IsTrue(shown.Trend.Where(d => !builtByDate.ContainsKey(d.Date)).All(d => wholeWeeks.Contains(MondayOn(d.Date))),
                    "A date nobody used the agent on is listed only in a week listed whole: " + trace);
                Assert.AreEqual(built.FirstActiveDate.HasValue && !wholeWeeks.Contains(MondayOn(built.FirstActiveDate.Value)) ? built.FirstActiveDate : null,
                    shown.FirstActiveDate, "The first date is given unless it falls in a week listed whole: " + trace);
                Assert.AreEqual(built.LastActiveDate.HasValue && !wholeWeeks.Contains(MondayOn(built.LastActiveDate.Value)) ? built.LastActiveDate : null,
                    shown.LastActiveDate, "The last date is given unless it falls in a week listed whole: " + trace);
                Assert.AreEqual(built.ActiveDays, shown.ActiveDays, trace);

                foreach (var week in dates.GroupBy(d => MondayOn(d.Date)))
                {
                    if (!week.Any(d => d.Withheld && IsSmall(d.People))) continue;
                    weeksChecked++;
                    Assert.IsTrue(week.Any(d => d.Withheld && d.People >= Min) || week.All(d => d.Withheld || d.People == 0),
                        $"The week of {week.Key:yyyy-MM-dd}'s turns less its dates shown would be dates of one to four people alone: {trace}");
                }

                if (dates.Any(d => d.Withheld && IsSmall(d.People)))
                {
                    Assert.IsTrue(dates.Any(d => d.Withheld && d.People >= Min) || dates.All(d => d.Withheld || d.People == 0),
                        "The period's turns less the dates shown would be dates of one to four people alone: " + trace);
                }

                var protectors = dates.Where(d => d.Withheld && d.People >= Min).ToList();
                foreach (var protector in protectors)
                {
                    var week = dates.Where(d => MondayOn(d.Date) == MondayOn(protector.Date)).ToList();
                    var forItsWeek = week.Any(d => d.Withheld && IsSmall(d.People));
                    var among = forItsWeek ? week : dates;
                    Assert.IsTrue(forItsWeek || (protectors.Count == 1 && dates.Any(d => d.Withheld && IsSmall(d.People))),
                        $"{protector.Date:yyyy-MM-dd} is withheld with no small date to protect: {trace}");
                    Assert.AreEqual(1, among.Count(d => d.Withheld && d.People >= Min), "One date of five or more protects them: " + trace);
                    Assert.IsFalse(among.Any(d => !d.Withheld && d.People >= Min && d.People < protector.People),
                        $"{protector.Date:yyyy-MM-dd} is withheld while a date of fewer people that protects as well is shown: {trace}");
                }
            }

            Assert.IsTrue(weeksChecked > 100, $"Only {weeksChecked} weeks with a small date withheld were checked.");
            Assert.IsTrue(weeksListedWhole > 20, $"Only {weeksListedWhole} weeks of small dates only were checked.");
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

            var json = JObject.Parse(Json(shown));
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

                // net10: the host writes JSON alone (CoreJsonOnlyNegotiationTests). XML is still written here, with the
                // DataContractSerializer that ASP.NET Core's XML formatter would use if one were ever added, so the model's
                // [IgnoreDataMember] stays proven as it is on main.
                foreach (var (formatter, write) in new (string, Func<AgentProfileSummary, string>)[] { ("JSON", Json), ("XML", Xml) })
                {
                    var wire = write(shown);
                    StringAssert.Contains(wire, DeclarativeKey, $"{formatter} wrote the summary for {reader}.");
                    Assert.IsFalse(wire.IndexOf("UnattributedTurns", StringComparison.OrdinalIgnoreCase) >= 0,
                        $"{formatter} sent the turns no person was found for to {reader}: {wire}");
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
                var json = Json(AgentProfileFloor.ForReader(built, minimumPeople));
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

        /// <summary>
        /// Final critique round 1's A4: a date SQL's <c>datetime</c> cannot hold, or one whose period works out to such a date,
        /// was a 500 (<c>agentProfileLoadFailed</c>). Every date given is checked before any other date is worked out from it.
        /// </summary>
        [DataTestMethod]
        [DataRow("0001-01-01", "0001-01-01", "to")]
        [DataRow(null, "0001-01-01", "to")]
        [DataRow(null, "9999-12-31", "to")]
        [DataRow("1752-12-31", "1753-03-01", "to")]
        [DataRow("1752-12-31", "2026-09-10", "from")]
        [DataRow("0001-01-01", null, "from")]
        [DataRow("1899-12-31", "1900-01-01", "from")]
        [DataRow("2026-09-01", "9001-01-01", "to")]
        public void ADateBefore1900OrAfter9000_IsABadRequest_BeforeAnyDateIsWorkedOutFromIt(string from, string to, string refused)
        {
            var now = new DateTime(2026, 9, 30, 8, 0, 0, DateTimeKind.Utc);

            var error = Assert.ThrowsException<ArgumentException>(() => AgentProfileController.ParseWindow(now, null, from, to));

            Assert.AreEqual(refused, error.ParamName);
            StringAssert.Contains(error.Message, "from 1900-01-01 to 9000-12-31");
        }

        [TestMethod]
        public void TheFirstAndLastDatesAccepted_GiveAPeriodSqlCanHold_EvenWhereItsOtherEndIsWorkedOut()
        {
            var now = new DateTime(2026, 9, 30, 8, 0, 0, DateTimeKind.Utc);
            var periods = new (string From, string To)[]
            {
                ("1900-01-01", "1900-01-01"),
                (null, "1900-01-01"),
                ("9000-12-31", "9000-12-31"),
                ("9000-12-31", null),
                ("1900-01-01", "9000-12-31"),
            };

            foreach (var (from, to) in periods)
            {
                var window = AgentProfileController.ParseWindow(now, null, from, to);
                Assert.IsTrue(window.From >= SqlDateTime.MinValue.Value && window.ToExclusive <= SqlDateTime.MaxValue.Value,
                    $"from={from} to={to} gave {window.Key}");
            }

            Assert.AreEqual("1899-12-05..1900-01-01", AgentProfileController.ParseWindow(now, null, null, "1900-01-01").Key,
                "28 dates ending on the first date accepted.");
            Assert.AreEqual(new DateTime(9001, 1, 1), AgentProfileController.ParseWindow(now, null, null, "9000-12-31").ToExclusive);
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
        /// The summary as the portal writes it on the wire. net10: Web API 2's <c>JsonMediaTypeFormatter</c> is ASP.NET
        /// Core's Newtonsoft formatter with the portal's settings (<c>AddWebApiCompatibleJson</c>).
        /// </summary>
        private static string Json(AgentProfileSummary summary) =>
            JsonConvert.SerializeObject(summary, WebApiCompatibleJson.Apply(new JsonSerializerSettings()));

        /// <summary>The summary as a <see cref="DataContractSerializer"/>, Web API 2's and ASP.NET Core's XML writer, writes it.</summary>
        private static string Xml(AgentProfileSummary summary)
        {
            using (var stream = new MemoryStream())
            {
                new DataContractSerializer(typeof(AgentProfileSummary)).WriteObject(stream, summary);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
        /// <summary>
        /// A built summary of <paramref name="users"/> people over the dates given: each date with 3 turns per person and the
        /// turns no person was found for as given, in date order, and one department of every person.
        /// </summary>
        private static AgentProfileSummary Dated(int users, params (DateTime Date, int People, long Unattributed)[] dates)
        {
            var trend = dates
                .OrderBy(d => d.Date)
                .Select(d => new AgentProfileDay { Date = d.Date, Users = d.People, Turns = d.People * 3L + d.Unattributed })
                .ToList();
            return new AgentProfileSummary
            {
                Agent = new AgentProfileAgent { AgentKey = DeclarativeKey, Name = "Contoso Travel Assistant" },
                From = trend.Count > 0 ? trend[0].Date : Day0,
                To = trend.Count > 0 ? trend[trend.Count - 1].Date : Day0,
                Turns = trend.Sum(d => d.Turns ?? 0),
                Users = users,
                UnattributedTurns = dates.Sum(d => d.Unattributed),
                ActiveDays = trend.Count,
                FirstActiveDate = trend.Count > 0 ? trend[0].Date : (DateTime?)null,
                LastActiveDate = trend.Count > 0 ? trend[trend.Count - 1].Date : (DateTime?)null,
                Trend = trend,
                Departments = new List<AgentProfileDepartment>
                {
                    new AgentProfileDepartment { Name = "Department 1", Users = users, Turns = users * 2L },
                },
            };
        }

        /// <summary>The Monday on or before <paramref name="date"/>: the week the weekly agent report counts it in.</summary>
        private static DateTime MondayOn(DateTime date)
        {
            var monday = date.Date;
            while (monday.DayOfWeek != DayOfWeek.Monday) monday = monday.AddDays(-1);
            return monday;
        }

        /// <summary>
        /// For each Monday-based week of <paramref name="built"/>, the week's turns as the weekly agent report gives them, less
        /// the turns of that week's dates <paramref name="shown"/> carries: what a reader of both works out.
        /// </summary>
        private static Dictionary<DateTime, long> WeeksLessTheDatesShown(AgentProfileSummary built, AgentProfileSummary shown) =>
            built.Trend
                .GroupBy(d => MondayOn(d.Date))
                .ToDictionary(
                    week => week.Key,
                    week => week.Sum(d => d.Turns ?? 0)
                        - shown.Trend.Where(d => !d.Withheld && MondayOn(d.Date) == week.Key).Sum(d => d.Turns ?? 0));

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
