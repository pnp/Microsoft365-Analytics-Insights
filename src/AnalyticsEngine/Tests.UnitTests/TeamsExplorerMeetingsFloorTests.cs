extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.TeamsExplorer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Caching;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    /// <summary>
    /// The Teams Explorer meetings tab's weekly trend for a reader without See PII (#844). A week whose calls one to four
    /// people attended is withheld; the tab also publishes the calls and call hours (and the mean length) for the whole
    /// window, which the weeks add up to, so the week with the fewest attendees still shown is withheld with it. The
    /// totals less the weeks shown are then always two weeks or more together, never one withheld week's.
    /// </summary>
    /// <remarks>
    /// The synthetic tenant: four weeks of calls, one of which three people attended. A reader with See PII is served
    /// every week, as before.
    /// </remarks>
    [TestClass]
    public class TeamsExplorerMeetingsFloorTests
    {
        private const int Floor = 5;

        private static readonly DateTime Week1 = new DateTime(2026, 10, 5);
        private static readonly DateTime Week2 = new DateTime(2026, 10, 12);
        private static readonly DateTime Week3 = new DateTime(2026, 10, 19);
        private static readonly DateTime Week4 = new DateTime(2026, 10, 26);

        [TestMethod]
        public async Task Meetings_WithoutSeePii_NoTotalLessTheWeeksShown_IsASingleWithheldWeek()
        {
            var store = new MeetingsStore();
            using (var cache = new MemoryCache("meetings-floor"))
            using (var host = Host(store, cache))
            {
                JObject json;
                using (var response = await host.Client.GetAsync("api/TeamsExplorer/meetings?days=28"))
                {
                    Assert.IsTrue(response.Headers.CacheControl?.Private == true && response.Headers.CacheControl.NoStore);
                    json = JObject.Parse(await response.Content.ReadAsStringAsync());
                }
                var kpis = json["kpis"];
                var trend = json["trend"];

                // Week 2 (three attendees) is withheld, and so is the quietest week shown, week 3 (eight attendees).
                CollectionAssert.AreEqual(new bool?[] { null, true, true, null }, trend.Select(p => (bool?)p["withheld"]).ToArray());
                foreach (var withheld in trend.Where(p => (bool?)p["withheld"] == true))
                {
                    foreach (var field in new[] { "calls", "minutes", "attendees" })
                    {
                        Assert.AreEqual(JTokenType.Null, withheld[field].Type, field + ": withheld, never 0.");
                    }
                }

                var shown = trend.Where(p => (bool?)p["withheld"] != true).ToList();
                Assert.IsTrue(shown.All(p => (int)p["attendees"] >= Floor), "No week shown describes one to four people.");

                // Every total the tab publishes beside the weeks, less the weeks shown, is weeks 2 and 3 together.
                var callsLeft = (long)kpis["calls"] - shown.Sum(p => (long)p["calls"]);
                var minutesLeft = (double)kpis["callHours"] * 60 - shown.Sum(p => (double)p["minutes"]);
                var minutesLeftByMean = (double)kpis["meanDurationMinutes"] * (long)kpis["calls"] - shown.Sum(p => (double)p["minutes"]);
                Assert.AreEqual(6 + 18, callsLeft);
                Assert.AreEqual(180 + 540, minutesLeft, 1e-6);
                Assert.AreEqual(180 + 540, minutesLeftByMean, 1e-6);
                foreach (var week in MeetingsStore.Meetings().Trend.Where(w => w.WeekStart == Week2 || w.WeekStart == Week3))
                {
                    Assert.AreNotEqual(week.Calls, callsLeft, "The calls less the weeks shown are never one withheld week's.");
                    Assert.AreNotEqual(week.Minutes.Value, minutesLeft, 1e-6, "Nor are the call hours.");
                }

                // The attendees are distinct people, per week and over the window, so the window's 30 is not the weeks'
                // sum (51) and no week's count can be taken from it. The calls by type are window totals with no weekly series.
                Assert.AreEqual(30, (int)kpis["attendees"]);
                Assert.AreEqual((long)kpis["calls"], (long)kpis["groupCalls"] + (long)kpis["peerToPeerCalls"]);

                // Nine people met outside working hours, and five at the weekend; four did on a weekday, whose calls would be the
                // difference of the two shares. A tenth of twelve organisers is two people.
                Assert.AreEqual(10d, (double)kpis["afterHoursPct"]);
                Assert.AreEqual(JTokenType.Null, kpis["weekendPct"].Type);
                Assert.AreEqual(JTokenType.Null, kpis["organiserConcentrationPct"].Type);
                Assert.AreEqual(0, ((JArray)json["topOrganisers"]).Count + ((JArray)json["topAttendees"]).Count);
            }
        }

        [TestMethod]
        public async Task Meetings_ASeePiiReader_IsServedEveryWeekAsItWas_AndTheCachedSectionIsNeverTrimmed_InEitherOrder()
        {
            foreach (var seePiiFirst in new[] { false, true })
            {
                var store = new MeetingsStore();
                using (var cache = new MemoryCache("meetings-floor-order-" + seePiiFirst))
                using (var host = Host(store, cache))
                {
                    var order = seePiiFirst ? new[] { true, false, true } : new[] { false, true, false };
                    foreach (var seePii in order)
                    {
                        host.Principal = seePii ? PortalTestHost.SignedIn(PortalRoles.SeePii) : PortalTestHost.SignedIn();
                        var json = JObject.Parse(await host.Client.GetStringAsync("api/TeamsExplorer/meetings?days=28"));
                        var because = (seePiiFirst ? "See PII first" : "without See PII first") + ", then a reader " + (seePii ? "with" : "without") + " it";

                        if (seePii)
                        {
                            Assert.IsTrue(JToken.DeepEquals(JObject.FromObject(MeetingsStore.Meetings()), json),
                                because + ": a See PII reader's meetings are the store's section, unchanged:" + Environment.NewLine + json);
                        }
                        else
                        {
                            Assert.AreEqual(2, json["trend"].Count(p => (bool?)p["withheld"] == true), because);
                            Assert.IsNull(json["people"], "The people behind each figure only decide; they are never sent.");
                            Assert.IsNull(json["organisers"]);
                        }
                    }

                    CollectionAssert.AreEquivalent(new[] { true, false }, store.Populations.ToArray(),
                        "One cached section for each kind of reader: only one is read with the people behind each figure.");
                }
            }
        }

        [DataTestMethod]
        [DataRow(6, 4, true)]
        [DataRow(6, 0, true)]
        [DataRow(6, 5, false)]
        [DataRow(0, 0, false)]
        public async Task Meetings_HeadlinePrivacyUsesTheWholeAttendeePopulation_NotTheNumberOfCalls(int calls, int attendees, bool withheld)
        {
            var model = new TeamsMeetings { Kpis = new TeamsCallKpis { Calls = calls, Attendees = attendees } };
            if (calls > 0) model.Trend.Add(Point(Week1, calls, attendees));
            var store = new MeetingsStore(model);
            using (var cache = new MemoryCache("meetings-headline-floor"))
            using (var host = Host(store, cache))
            {
                var json = JObject.Parse(await host.Client.GetStringAsync("api/TeamsExplorer/meetings?days=28"));
                Assert.AreEqual(withheld, (bool)json["distributionsWithheld"]);
                if (withheld)
                {
                    Assert.AreEqual(JTokenType.Null, json["kpis"].Type);
                    Assert.AreEqual(JTokenType.Null, json["quality"].Type);
                    Assert.AreEqual(0, ((JArray)json["trend"]).Count);
                }
                else
                {
                    Assert.AreEqual((long)calls, (long)json["kpis"]["calls"]);
                }

                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                using (var response = await host.Client.GetAsync("api/TeamsExplorer/meetings?days=28"))
                {
                    response.EnsureSuccessStatusCode();
                    Assert.IsTrue(response.Headers.CacheControl?.Private == true && response.Headers.CacheControl.NoStore);
                    json = JObject.Parse(await response.Content.ReadAsStringAsync());
                }
                Assert.AreEqual((long)calls, (long)json["kpis"]["calls"]);
                Assert.AreEqual(attendees, (int)json["kpis"]["attendees"]);
                Assert.AreEqual(calls > 0 ? 1 : 0, ((JArray)json["trend"]).Count);
                CollectionAssert.AreEqual(new[] { true, false }, store.Populations.ToArray());
            }
        }

        [TestMethod]
        public async Task Meetings_ZeroHeadlineDoesNotPublishDetailsFromIndependentReads()
        {
            var model = MeetingsStore.Meetings();
            model.Kpis = new TeamsCallKpis { OrganiserConcentrationPct = 100 };
            model.Quality.FeedbackCount = 1;
            using (var cache = new MemoryCache("meetings-zero-headline"))
            using (var host = Host(new MeetingsStore(model), cache))
            {
                var reader = JObject.Parse(await host.Client.GetStringAsync("api/TeamsExplorer/meetings?days=28"));
                Assert.AreEqual(0L, (long)reader["kpis"]["calls"]);
                Assert.AreEqual(0d, (double)reader["kpis"]["organiserConcentrationPct"]);
                Assert.AreEqual(0, ((JArray)reader["trend"]).Count);
                Assert.AreEqual(0, ((JArray)reader["sizeDistribution"]).Count);
                Assert.AreEqual(0L, (long)reader["quality"]["feedbackCount"]);

                host.Principal = PortalTestHost.SignedIn(PortalRoles.SeePii);
                var privileged = JObject.Parse(await host.Client.GetStringAsync("api/TeamsExplorer/meetings?days=28"));
                Assert.AreEqual(100d, (double)privileged["kpis"]["organiserConcentrationPct"]);
                Assert.AreEqual(4, ((JArray)privileged["trend"]).Count);
                Assert.AreEqual(1L, (long)privileged["quality"]["feedbackCount"]);
            }
        }

        [TestMethod]
        public void Meetings_MissingHeadlineProofDoesNotPublishOtherwiseSuccessfulQueries()
        {
            var model = MeetingsStore.Meetings();
            model.Kpis = null;
            var reader = model.WithoutIndividualData().WithoutSmallGroups(Floor);

            Assert.IsTrue(reader.DistributionsWithheld);
            Assert.IsNull(reader.Kpis);
            Assert.IsNull(reader.Quality);
            Assert.AreEqual(0, reader.Trend.Count + reader.SizeDistribution.Count);
            Assert.AreEqual(4, model.Trend.Count);
            Assert.AreEqual(1, model.SizeDistribution.Count);
        }

        [TestMethod]
        public void WithoutSmallCallWeeks_WithholdsTheQuietestWeekShown_WheneverAWeekIsWithheld()
        {
            // No small week: every week is shown, as it was.
            var busy = new List<TeamsCallTrendPoint> { Point(Week1, 10, 6), Point(Week2, 20, 9) };
            var kept = TeamsSmallGroups.WithoutSmallCallWeeks(busy, Floor);
            Assert.IsFalse(kept.Any(p => p.Withheld));
            CollectionAssert.AreEqual(new long?[] { 10, 20 }, kept.Select(p => p.Calls).ToArray());

            // A small week takes the week with the fewest attendees shown with it; between two such weeks, the earlier.
            var tied = TeamsSmallGroups.WithoutSmallCallWeeks(
                new List<TeamsCallTrendPoint> { Point(Week1, 30, 12), Point(Week2, 4, 2), Point(Week3, 8, 7), Point(Week4, 9, 7) }, Floor);
            CollectionAssert.AreEqual(new[] { false, true, true, false }, tied.Select(p => p.Withheld).ToArray());

            // A week whose attendees were not counted is treated as small; a week without calls is nobody's, and is neither
            // withheld nor the one that goes with a small week.
            var uncounted = TeamsSmallGroups.WithoutSmallCallWeeks(
                new List<TeamsCallTrendPoint> { Point(Week1, 3, 0), Point(Week2, 0, 0), Point(Week3, 12, 6), Point(Week4, 40, 20) }, Floor);
            CollectionAssert.AreEqual(new[] { true, false, true, false }, uncounted.Select(p => p.Withheld).ToArray());
            Assert.AreEqual(0L, uncounted[1].Calls);

            // When no week has enough attendees to go with a small one, every week with calls is withheld.
            var allSmall = TeamsSmallGroups.WithoutSmallCallWeeks(
                new List<TeamsCallTrendPoint> { Point(Week1, 3, 2), Point(Week2, 5, 4) }, Floor);
            Assert.IsTrue(allSmall.All(p => p.Withheld && p.Calls == null && p.Minutes == null && p.Attendees == null));

            // The cached trend is never edited.
            var cached = new List<TeamsCallTrendPoint> { Point(Week1, 4, 2), Point(Week2, 9, 7) };
            TeamsSmallGroups.WithoutSmallCallWeeks(cached, Floor);
            Assert.IsFalse(cached.Any(p => p.Withheld));
            Assert.AreEqual(4L, cached[0].Calls);

            // Any trend: no week shown describes one to four people, and the totals less the weeks shown are either nothing
            // or two weeks or more - one of them of at least five attendees whenever such a week exists - never one week's.
            var random = new Random(844);
            for (var trial = 0; trial < 500; trial++)
            {
                var weeks = Enumerable.Range(0, random.Next(1, 9))
                    .Select(i => Point(Week1.AddDays(7 * i), random.Next(1, 40), random.Next(0, 3) == 0 ? random.Next(0, 5) : random.Next(0, 30)))
                    .ToList();
                var result = TeamsSmallGroups.WithoutSmallCallWeeks(weeks, Floor);
                var because = "trial " + trial + ": " + string.Join(", ", weeks.Select(w => w.Calls + " calls/" + w.Attendees + " people"));

                Assert.IsTrue(result.Where(p => !p.Withheld).All(p => p.Attendees >= Floor), because);
                var withheld = weeks.Where((w, i) => result[i].Withheld).ToList();
                if (withheld.Count == 0) continue;

                Assert.IsTrue(withheld.Count >= 2 || weeks.Count == 1, because + ": a single week withheld beside weeks shown is the totals less them.");
                if (weeks.Any(w => w.Attendees >= Floor))
                {
                    Assert.IsTrue(withheld.Any(w => w.Attendees >= Floor), because + ": the withheld weeks include one of at least five attendees.");
                }
                foreach (var shownWeek in weeks.Where((w, i) => !result[i].Withheld))
                {
                    Assert.AreSame(shownWeek, result[weeks.IndexOf(shownWeek)], because + ": a week shown is the cached point.");
                }
            }
        }

        [DataTestMethod]
        [DataRow(0, false)]
        [DataRow(1, true)]
        [DataRow(4, true)]
        [DataRow(5, false)]
        [DataRow(20, false)]
        public void Meetings_AFigureOfFewerThanFivePeople_IsWithheld_AndOneOfNobodyIsStillZero(int few, bool withheld)
        {
            var model = Counted(few);
            var reader = model.WithoutSmallGroups(Floor);

            Assert.AreEqual(withheld ? (double?)null : model.Kpis.AfterHoursPct, reader.Kpis.AfterHoursPct);
            Assert.AreEqual(withheld ? (double?)null : model.Kpis.WeekendPct, reader.Kpis.WeekendPct);
            Assert.AreEqual(withheld ? (long?)null : model.Kpis.GroupCalls, reader.Kpis.GroupCalls);
            Assert.AreEqual(withheld ? (long?)null : model.Kpis.PeerToPeerCalls, reader.Kpis.PeerToPeerCalls);
            Assert.AreEqual(withheld ? (long?)null : few * 2, reader.Quality.FeedbackCount);
            Assert.AreEqual(withheld ? (long?)null : few * 2, reader.Quality.FailureCount);
            Assert.AreEqual(withheld || few == 0 ? 0 : 1, reader.Quality.Ratings.Count);
            Assert.AreEqual(withheld || few == 0 ? 0 : 1, reader.Quality.FailureReasons.Count + reader.Quality.FailureStages.Count);
            Assert.AreEqual(model.Kpis.Calls, reader.Kpis.Calls, "The whole window has forty attendees.");
            Assert.AreEqual(model.Kpis.Attendees, reader.Kpis.Attendees);

            foreach (var rows in new[] { reader.SizeDistribution, reader.PeriodOfDay })
            {
                Assert.AreEqual(withheld, rows.Any(r => r.Other));
                Assert.AreEqual(model.Kpis.Calls, rows.Sum(r => r.Count), "The buckets still add up to the calls.");
                Assert.IsTrue(rows.Where(r => r.Other).All(r => r.Count > few * 2), "The rest is never only the few people's.");
            }
            Assert.AreEqual(withheld, reader.WithheldCells > 0);
            Assert.AreEqual(model.Heatmap.Count, reader.Heatmap.Count + reader.WithheldCells);

            var json = JObject.FromObject(reader);
            Assert.AreEqual(withheld, json["withheldCells"] != null, "Sent only when there are any.");
            Assert.AreEqual(few * 2, model.Quality.FeedbackCount, "The cached section is never edited.");
            Assert.IsTrue(model.SizeDistribution.All(r => r.People == null));

            model.People = null;
            var uncounted = model.WithoutSmallGroups(Floor);
            Assert.IsNull(uncounted.Kpis.AfterHoursPct);
            Assert.IsNull(uncounted.Kpis.GroupCalls);
            Assert.AreEqual(0, uncounted.Heatmap.Count + uncounted.SizeDistribution.Count + uncounted.PeriodOfDay.Count,
                "Without the counts, nothing is known to be of five people.");
        }

        [TestMethod]
        public void Meetings_NoTotalLessTheHoursShown_IsFewerThanFivePeoples()
        {
            var random = new Random(8441);
            for (var trial = 0; trial < 1000; trial++)
            {
                var hours = Enumerable.Range(0, random.Next(1, 14)).Select(_ => random.Next(0, 168)).Distinct().ToList();
                var model = new TeamsMeetings { Organisers = 50, People = new TeamsCallPeople() };
                foreach (var hour in hours)
                {
                    model.Heatmap.Add(new TeamsHeatCell { DayOfWeek = hour / 24, Hour = hour % 24, Calls = 1 << model.Heatmap.Count });
                    model.People.Set(TeamsCallPeople.Cell, hour.ToString(), random.Next(0, 3) == 0 ? random.Next(1, 5) : random.Next(5, 40));
                }

                // The least people each figure can be of: those of its busiest hour.
                int Behind(IEnumerable<TeamsHeatCell> cells) => cells.Select(c => model.People.Behind(c)).DefaultIfEmpty(0).Max();
                bool OutOfHours(TeamsHeatCell c) => c.DayOfWeek >= 5 || c.Hour < 8 || c.Hour >= 18;
                bool Weekend(TeamsHeatCell c) => c.DayOfWeek >= 5;
                void When(string when, Func<TeamsHeatCell, bool> of) => model.People.Set(TeamsCallPeople.When, when, Behind(model.Heatmap.Where(of)));
                When(TeamsCallPeople.OutOfHours, OutOfHours);
                When(TeamsCallPeople.InHours, c => !OutOfHours(c));
                When(TeamsCallPeople.Weekend, Weekend);
                When(TeamsCallPeople.Weekday, c => !Weekend(c));
                When(TeamsCallPeople.WeekdayOutOfHours, c => OutOfHours(c) && !Weekend(c));
                When(TeamsCallPeople.OutOfHoursBeforeNight, c => OutOfHours(c) && c.Hour <= 20);
                var total = model.Heatmap.Sum(c => c.Calls);
                foreach (var period in TeamsCallBuckets.Period)
                {
                    var cells = model.Heatmap.Where(c => TeamsCallBuckets.KeyOf(TeamsCallBuckets.Period, c.Hour) == period.Key).ToList();
                    model.PeriodOfDay.Add(new TeamsBucketRow { Key = period.Key, Label = period.Label, Count = cells.Sum(c => c.Calls) });
                    model.People.Set(TeamsCallPeople.Period, period.Key, Behind(cells));
                }
                model.Kpis = new TeamsCallKpis
                {
                    Calls = total, Attendees = 60,
                    AfterHoursPct = 100.0 * model.Heatmap.Where(OutOfHours).Sum(c => c.Calls) / total,
                    WeekendPct = 100.0 * model.Heatmap.Where(Weekend).Sum(c => c.Calls) / total,
                };

                var reader = model.WithoutSmallGroups(Floor);
                var because = "trial " + trial + ": " + string.Join(", ", model.Heatmap.Select(c =>
                    c.DayOfWeek + "/" + c.Hour + "h " + model.People.Behind(c) + " people" + (reader.Heatmap.Contains(c) ? "" : " (withheld)")));
                Assert.IsTrue(reader.Heatmap.All(c => model.People.Behind(c) >= Floor), because);

                // Each total the reader has, and the hours it is made of.
                var totals = new List<Func<TeamsHeatCell, bool>> { c => true };
                if (reader.Kpis.AfterHoursPct != null) { totals.Add(OutOfHours); totals.Add(c => !OutOfHours(c)); }
                if (reader.Kpis.WeekendPct != null) { totals.Add(Weekend); totals.Add(c => !Weekend(c)); }
                if (reader.Kpis.AfterHoursPct != null && reader.Kpis.WeekendPct != null) totals.Add(c => OutOfHours(c) && !Weekend(c));
                foreach (var shown in reader.PeriodOfDay.Where(p => !p.Other && p.Count > 0))
                {
                    totals.Add(c => TeamsCallBuckets.KeyOf(TeamsCallBuckets.Period, c.Hour) == shown.Key);
                }
                foreach (var of in totals)
                {
                    var left = model.Heatmap.Where(of).Where(c => !reader.Heatmap.Contains(c)).ToList();
                    if (left.Count == model.Heatmap.Count(of)) continue; // The total itself, which its own people decide.
                    Assert.IsTrue(left.Count != 1 || model.People.Behind(left[0]) >= Floor, because + ": one withheld hour is left of a total.");
                    Assert.IsTrue(left.Count == 0 || Behind(left) >= Floor, because + ": only hours of a few people are left of a total.");
                }
            }
        }

        /// <summary>
        /// A window of forty attendees in which <paramref name="few"/> people made all the calls of two, at the weekend and on a
        /// weekday evening, one to one, and left the feedback and were on the calls that failed.
        /// </summary>
        private static TeamsMeetings Counted(int few)
        {
            var calls = few * 2;
            var meetings = new TeamsMeetings
            {
                Organisers = 60,
                Kpis = new TeamsCallKpis
                {
                    Calls = 200 + 2 * calls, Attendees = 40, GroupCalls = 200, PeerToPeerCalls = 2 * calls,
                    AfterHoursPct = 200.0 * calls / (200 + 2 * calls), WeekendPct = 100.0 * calls / (200 + 2 * calls), OrganiserConcentrationPct = 30,
                },
                People = new TeamsCallPeople(),
            };
            void Cell(int day, int hour, long count, int people)
            {
                if (count == 0) return;
                meetings.Heatmap.Add(new TeamsHeatCell { DayOfWeek = day, Hour = hour, Calls = count });
                meetings.People.Set(TeamsCallPeople.Cell, (day * 24 + hour).ToString(), people);
            }
            Cell(0, 10, 80, 40);
            Cell(1, 10, 60, 30);
            Cell(2, 14, 40, 25);
            Cell(3, 14, 20, 20);
            Cell(4, 19, calls, few);
            Cell(5, 11, calls, few);

            void Row(List<TeamsBucketRow> rows, string kind, string key, long count, int people)
            {
                rows.Add(new TeamsBucketRow { Key = key, Label = key, Count = count });
                if (count > 0) meetings.People.Set(kind, key, people);
            }
            Row(meetings.SizeDistribution, TeamsCallPeople.Size, "1", 0, 0);
            Row(meetings.SizeDistribution, TeamsCallPeople.Size, "2", 2 * calls, few);
            Row(meetings.SizeDistribution, TeamsCallPeople.Size, "3-5", 150, 40);
            Row(meetings.SizeDistribution, TeamsCallPeople.Size, "6-10", 50, 22);
            Row(meetings.PeriodOfDay, TeamsCallPeople.Period, "early", 0, 0);
            Row(meetings.PeriodOfDay, TeamsCallPeople.Period, "late-morning", 140 + calls, 40);
            Row(meetings.PeriodOfDay, TeamsCallPeople.Period, "afternoon", 60, 33);
            Row(meetings.PeriodOfDay, TeamsCallPeople.Period, "evening", calls, few);
            Row(meetings.PeriodOfDay, TeamsCallPeople.Period, "night", 0, 0);
            if (few > 0)
            {
                Row(meetings.Quality.Ratings, TeamsCallPeople.Rating, "poor", calls, few);
                Row(meetings.Quality.FailureReasons, TeamsCallPeople.FailureReason, "MediaTimeout", calls, few);
                meetings.Quality.FeedbackCount = calls;
                meetings.Quality.FailureCount = calls;
                meetings.People.Set(TeamsCallPeople.Feedback, string.Empty, few).Set(TeamsCallPeople.Failure, string.Empty, few);
            }

            meetings.People
                .Set(TeamsCallPeople.Type, TeamsCallPeople.Group, 40)
                .Set(TeamsCallPeople.Type, TeamsCallPeople.Peer, few)
                .Set(TeamsCallPeople.When, TeamsCallPeople.InHours, 40)
                .Set(TeamsCallPeople.When, TeamsCallPeople.Weekday, 40);
            foreach (var when in new[] { TeamsCallPeople.OutOfHours, TeamsCallPeople.Weekend, TeamsCallPeople.WeekdayOutOfHours, TeamsCallPeople.OutOfHoursBeforeNight })
            {
                meetings.People.Set(TeamsCallPeople.When, when, few);
            }
            return meetings;
        }

        private static TeamsCallTrendPoint Point(DateTime weekStart, long calls, int attendees) =>
            new TeamsCallTrendPoint { WeekStart = weekStart, Calls = calls, Minutes = calls * 30, Attendees = attendees };

        private static PortalTestHost Host(ITeamsExplorerStore store, ObjectCache cache, params string[] roles) =>
            new PortalTestHost(
                new[] { typeof(TeamsExplorerAPIController) },
                PortalTestHost.SignedIn(roles),
                PortalAccessPolicy.Enforcing,
                _ => new TeamsExplorerAPIController(store, () => new TeamsExplorerSources { UsageReports = true, Calls = true, TeamsAnalytics = true }, null, null, cache));

        /// <summary>Four weeks of calls in a synthetic tenant, one of which three people attended.</summary>
        private sealed class MeetingsStore : ITeamsExplorerStore
        {
            private readonly TeamsMeetings _model;

            internal MeetingsStore(TeamsMeetings model = null) => _model = model;

            /// <summary>For each read, whether it was the one with the people behind each figure.</summary>
            internal ConcurrentQueue<bool> Populations { get; } = new ConcurrentQueue<bool>();

            public Task<TeamsMeetings> GetMeetingsAsync(TeamsExplorerQuery query)
            {
                Populations.Enqueue(query.DirectoryPopulation);
                return Task.FromResult(_model ?? Meetings());
            }

            internal static TeamsMeetings Meetings()
            {
                var meetings = new TeamsMeetings
                {
                    WorkingDayStartHour = 8,
                    WorkingDayEndHour = 18,
                    Organisers = 12,
                    People = new TeamsCallPeople()
                        .Set(TeamsCallPeople.Size, "3-5", 30)
                        .Set(TeamsCallPeople.Type, TeamsCallPeople.Group, 28)
                        .Set(TeamsCallPeople.Type, TeamsCallPeople.Peer, 16)
                        .Set(TeamsCallPeople.When, TeamsCallPeople.OutOfHours, 9)
                        .Set(TeamsCallPeople.When, TeamsCallPeople.InHours, 30)
                        .Set(TeamsCallPeople.When, TeamsCallPeople.Weekend, 5)
                        .Set(TeamsCallPeople.When, TeamsCallPeople.Weekday, 30)
                        .Set(TeamsCallPeople.When, TeamsCallPeople.WeekdayOutOfHours, 4),
                    Kpis = new TeamsCallKpis
                    {
                        Calls = 94,
                        GroupCalls = 60,
                        PeerToPeerCalls = 34,
                        Attendees = 30,
                        CallHours = 47,
                        AttendeeHours = 120,
                        MeanDurationMinutes = 30,
                        MeanAttendees = 4.2,
                        AfterHoursPct = 10,
                        WeekendPct = 2,
                        OrganiserConcentrationPct = 40,
                        AttendeeEngagementPct = 80,
                    },
                };
                meetings.Trend.AddRange(new[]
                {
                    new TeamsCallTrendPoint { WeekStart = Week1, Calls = 40, Minutes = 1200, Attendees = 25 },
                    new TeamsCallTrendPoint { WeekStart = Week2, Calls = 6, Minutes = 180, Attendees = 3 },
                    new TeamsCallTrendPoint { WeekStart = Week3, Calls = 18, Minutes = 540, Attendees = 8 },
                    new TeamsCallTrendPoint { WeekStart = Week4, Calls = 30, Minutes = 900, Attendees = 15 },
                });
                meetings.SizeDistribution.Add(new TeamsBucketRow { Key = "3-5", Label = "3-5", Count = 94, SharePct = 100 });
                meetings.TopOrganisers.Add(new TeamsNamedCountRow { Name = "organiser@contoso.com", Count = 12 });
                meetings.TopAttendees.Add(new TeamsNamedCountRow { Name = "attendee@contoso.com", Count = 20 });
                return meetings;
            }

            public Task<Tuple<int, int>> GetTeamCountsAsync() => Task.FromResult(Tuple.Create(30, 30));
            public Task<TeamsOverview> GetOverviewAsync(TeamsExplorerQuery query, TeamsExplorerSources sources) => Task.FromResult(new TeamsOverview());
            public Task<TeamsAdoption> GetAdoptionAsync(TeamsExplorerQuery query) => Task.FromResult(new TeamsAdoption());
            public Task<TeamsCollaboration> GetCollaborationAsync(TeamsExplorerQuery query) => Task.FromResult(new TeamsCollaboration());
            public Task<TeamsConversations> GetConversationsAsync(TeamsExplorerQuery query, bool cognitiveAvailable) => Task.FromResult(new TeamsConversations());
            public Task<TeamsPeople> GetPeopleAsync(TeamsExplorerQuery query) => Task.FromResult(new TeamsPeople());
        }
    }
}
