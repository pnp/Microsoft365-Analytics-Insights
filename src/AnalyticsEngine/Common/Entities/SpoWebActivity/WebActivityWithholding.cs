using Common.Entities.CopilotInvestment;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Common.Entities.SpoWebActivity
{
    /// <summary>
    /// The different people behind the figures of a section that name no group - its weeks, hours, days and visit depths -
    /// counted (<see cref="WebActivitySql.PeopleCounts"/>) for the reader without See PII they are floored for (#844), and
    /// never sent.
    /// </summary>
    [RoundedAs(FigureKind.Exact)]
    public sealed class WebActivityPeopleCounts
    {
        /// <summary>Everyone with a page view in the period.</summary>
        internal const string All = "all";

        /// <summary>People with a page view in a week (<see cref="WeekKey"/>).</summary>
        internal const string Week = "week";

        /// <summary>People with a page view in an hour of a day of the week (day x 24 + hour).</summary>
        internal const string Cell = "cell";

        /// <summary>People with a page view in a week and a period of the day (week x 10 + the period's place in <see cref="WebActivityScoring.PeriodsOfDay"/>).</summary>
        internal const string WeekPeriod = "weekPeriod";

        /// <summary>People with a visit that started in a week, on a day of the week, at an hour or in a period of the day.</summary>
        internal const string VisitWeek = "visitWeek";
        internal const string VisitDay = "visitDay";
        internal const string VisitHour = "visitHour";
        internal const string VisitPeriod = "visitPeriod";

        /// <summary>People with a visit that started outside working hours (1) or within them (0).</summary>
        internal const string VisitOutOfHours = "visitOutOfHours";

        /// <summary>People with a one-page visit that started in a week.</summary>
        internal const string BounceWeek = "bounceWeek";

        /// <summary>People with a visit in a depth band (its place in <see cref="WebActivityScoring.DepthBands"/>).</summary>
        internal const string Depth = "depth";

        /// <summary>Everyone who searched in the period, and those who searched in a week, on a day of the week or in a period of the day.</summary>
        internal const string Searchers = "searchers";
        internal const string SearchWeek = "searchWeek";
        internal const string SearchDay = "searchDay";
        internal const string SearchPeriod = "searchPeriod";

        private readonly Dictionary<string, int> _people = new Dictionary<string, int>(StringComparer.Ordinal);

        internal WebActivityPeopleCounts Set(string kind, int key, int people)
        {
            _people[kind + "|" + key] = people;
            return this;
        }

        internal static WebActivityPeopleCounts From(IEnumerable<WebActivityRows.PeopleCountRow> rows)
        {
            var counts = new WebActivityPeopleCounts();
            foreach (var row in rows) counts.Set(row.Kind, row.Key, row.People);
            return counts;
        }

        /// <summary>A week's key, counted from 1900-01-01 as the SQL counts it.</summary>
        internal static int WeekKey(DateTime weekStart) => (weekStart.Date - new DateTime(1900, 1, 1)).Days / 7;

        internal int Counted(string kind, int key) => _people.TryGetValue(kind + "|" + key, out var people) ? people : 0;

        /// <summary>
        /// The people behind a figure: nobody when there is no figure, and at least one when there is, so a figure whose
        /// people were not counted - no visit to count them by, or the count failed - is treated as a small one.
        /// </summary>
        internal int Behind(string kind, int key, bool anyFigure) => anyFigure ? Math.Max(1, Counted(kind, key)) : 0;

        /// <summary>
        /// The people behind a week. Its page views are of everyone who viewed a page in it, and its visits and visitors of
        /// those whose visit started in it, who can be fewer: the smaller of the two decides, on every tab, so no tab shows
        /// a week that another withholds.
        /// </summary>
        internal int BehindWeek(DateTime weekStart, bool anyPageViews)
        {
            if (!anyPageViews) return 0;
            var week = WeekKey(weekStart);
            var viewed = Counted(Week, week);
            var started = Counted(VisitWeek, week);
            return Math.Max(1, started > 0 ? Math.Min(viewed, started) : viewed);
        }
    }

    /// <summary>
    /// Which of a section's figures over the reader's whole scope - weeks, hours, days, visit depths - a reader without See
    /// PII is not shown, because fewer than the minimum of people are behind them or because another one's could be worked
    /// out from them (#844). Every method returns new objects: the section is cached and shared between readers.
    /// </summary>
    internal static class WebActivityWithholding
    {
        /// <summary>
        /// True when the section's totals are of fewer than <paramref name="minimumPeople"/> people: then nothing on it can be
        /// shown. Totals whose people could not be counted are treated as small; a section with no figures is nobody's.
        /// </summary>
        internal static bool TotalsAreSmall(int people, bool anyFigure, int minimumPeople) =>
            SmallPopulations.IsSmall(anyFigure ? Math.Max(1, people) : people, minimumPeople);

        /// <summary>
        /// Which figures are withheld when all of them add up to one total the reader has, and to the totals of
        /// <paramref name="alsoAddUp"/>. Those are parts of the whole, so they come first: a figure withheld within one covers
        /// the whole as well, and the other way round it might have to be covered twice.
        /// </summary>
        internal static bool[] Withheld(IReadOnlyList<int> people, int minimumPeople, params IReadOnlyList<int>[] alsoAddUp)
        {
            var withheld = people.Select(p => SmallPopulations.IsSmall(p, minimumPeople)).ToArray();
            var lines = alsoAddUp.Concat(new[] { (IReadOnlyList<int>)Enumerable.Range(0, people.Count).ToList() }).ToList();
            SmallPopulations.WithholdAcrossTotals(people, withheld, lines, minimumPeople);
            return withheld;
        }

        /// <summary>The weeks whose figures are withheld: the same ones on every tab, whichever figures of a week it shows.</summary>
        private static HashSet<DateTime> WithheldWeeks(IEnumerable<KeyValuePair<DateTime, long>> pageViews, WebActivityPeopleCounts people, int minimumPeople)
        {
            var weeks = pageViews.GroupBy(w => w.Key).OrderBy(g => g.Key).ToList();
            var withheld = Withheld(weeks.Select(g => people.BehindWeek(g.Key, g.Sum(w => w.Value) > 0)).ToList(), minimumPeople);
            return new HashSet<DateTime>(weeks.Where((g, i) => withheld[i]).Select(g => g.Key));
        }

        /// <summary>
        /// The weekly page views, visits, visitors and one-page visits, without the figures of a week of too few people. The
        /// week stays, marked, so the chart does not join the weeks on either side of it. <see cref="WebActivityTrendPoint.Searches"/>
        /// is not shown on these tabs and is not sent.
        /// </summary>
        /// <param name="withBounces">False when the period's own one-page visits are withheld, or the tab does not show them.</param>
        internal static List<WebActivityTrendPoint> Trend(
            List<WebActivityTrendPoint> trend, WebActivityPeopleCounts people, int minimumPeople, bool withBounces, out int withheldWeeks)
        {
            var hidden = WithheldWeeks(trend.Select(p => new KeyValuePair<DateTime, long>(p.WeekStart, p.PageViews ?? 0)), people, minimumPeople);
            var bouncers = trend.Select(p => people.Behind(WebActivityPeopleCounts.BounceWeek, WebActivityPeopleCounts.WeekKey(p.WeekStart), p.Bounces > 0)).ToList();
            var bouncesHidden = trend.Select((p, i) => hidden.Contains(p.WeekStart) || SmallPopulations.IsSmall(bouncers[i], minimumPeople)).ToArray();
            SmallPopulations.WithholdAcrossTotals(bouncers, bouncesHidden, new[] { Enumerable.Range(0, trend.Count).ToList() }, minimumPeople);

            withheldWeeks = hidden.Count;
            return trend.Select((p, i) =>
            {
                var point = WebActivityTrendPoint.Blank(p.WeekStart, hidden.Contains(p.WeekStart));
                if (point.Withheld) return point;
                point.PageViews = p.PageViews;
                point.Visits = p.Visits;
                point.Visitors = p.Visitors;
                if (withBounces && !bouncesHidden[i]) point.Bounces = p.Bounces;
                return point;
            }).ToList();
        }

        /// <summary>The weekly searches, the only weekly figure the Search tab shows, without those of a week of too few searchers.</summary>
        internal static List<WebActivityTrendPoint> SearchTrend(
            List<WebActivityTrendPoint> trend, WebActivityPeopleCounts people, int minimumPeople, out int withheldWeeks)
        {
            var hidden = Withheld(
                trend.Select(p => people.Behind(WebActivityPeopleCounts.SearchWeek, WebActivityPeopleCounts.WeekKey(p.WeekStart), p.Searches > 0)).ToList(),
                minimumPeople);
            withheldWeeks = hidden.Count(h => h);
            return trend.Select((p, i) =>
            {
                var point = WebActivityTrendPoint.Blank(p.WeekStart, hidden[i]);
                if (!hidden[i]) point.Searches = p.Searches;
                return point;
            }).ToList();
        }

        /// <summary>Weekly series that stack to each week's page views, without those of a week the trend withholds. The points stay, marked.</summary>
        internal static List<WebActivityStackPoint> Stack(
            List<WebActivityStackPoint> points, WebActivityPeopleCounts people, int minimumPeople, out int withheldWeeks)
        {
            var hidden = WithheldWeeks(points.Select(p => new KeyValuePair<DateTime, long>(p.WeekStart, p.Count ?? 0)), people, minimumPeople);
            withheldWeeks = hidden.Count;
            return points.Select(p => hidden.Contains(p.WeekStart)
                ? new WebActivityStackPoint { WeekStart = p.WeekStart, Name = p.Name, Key = p.Key, Withheld = true }
                : p).ToList();
        }

        /// <summary>
        /// The weekly page views by period of the day, for <see cref="Stack"/>, with the periods that have too few people in
        /// some week shown folded into <see cref="OtherPeriods"/>: whole periods, because a stacked chart cannot leave out one
        /// band of one week. While the folded periods have someone in a week but no period of at least
        /// <paramref name="minimumPeople"/> people in it, the shown period with the fewest people that week is folded too, so
        /// that band is never a few people's own page views.
        /// </summary>
        internal static List<WebActivityStackPoint> PeriodsOverTime(List<WebActivityStackPoint> points, WebActivityPeopleCounts people, int minimumPeople)
        {
            var hidden = WithheldWeeks(points.Select(p => new KeyValuePair<DateTime, long>(p.WeekStart, p.Count ?? 0)), people, minimumPeople);
            var weeks = points.Where(p => !hidden.Contains(p.WeekStart)).GroupBy(p => p.WeekStart)
                .Select(g => g.ToDictionary(p => p.Name, p => PeopleInPeriod(p, people), StringComparer.Ordinal))
                .ToList();
            var folded = new HashSet<string>(
                weeks.SelectMany(w => w.Where(p => SmallPopulations.IsSmall(p.Value, minimumPeople)).Select(p => p.Key)), StringComparer.Ordinal);
            if (folded.Count == 0) return points;

            bool added;
            do
            {
                added = false;
                foreach (var week in weeks)
                {
                    var inBand = week.Where(p => folded.Contains(p.Key) && p.Value > 0).ToList();
                    if (inBand.Count == 0 || inBand.Any(p => p.Value >= minimumPeople)) continue;

                    var next = week.Where(p => !folded.Contains(p.Key) && p.Value > 0)
                        .OrderBy(p => p.Value).ThenByDescending(p => p.Key, StringComparer.Ordinal).Select(p => p.Key).FirstOrDefault();
                    if (next == null) continue;
                    folded.Add(next);
                    added = true;
                }
            } while (added);

            return points
                .GroupBy(p => new { p.WeekStart, Name = folded.Contains(p.Name) ? OtherPeriods : p.Name })
                .Select(g => new WebActivityStackPoint { WeekStart = g.Key.WeekStart, Name = g.Key.Name, Count = g.Sum(p => p.Count) })
                .OrderBy(p => p.WeekStart)
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>The band the periods of the day of too few people are folded into.</summary>
        internal const string OtherPeriods = "(other times of day)";

        private static int PeopleInPeriod(WebActivityStackPoint point, WebActivityPeopleCounts people)
        {
            var period = WebActivityScoring.PeriodsOfDay.TakeWhile(p => p.Label != point.Name).Count();
            return people.Behind(WebActivityPeopleCounts.WeekPeriod, WebActivityPeopleCounts.WeekKey(point.WeekStart) * 10 + period, point.Count > 0);
        }

        /// <summary>
        /// The buckets a total is split into, without those of too few people. An empty bucket stays: it is nobody's.
        /// </summary>
        internal static List<WebActivityBucket> Buckets(
            List<WebActivityBucket> buckets, WebActivityPeopleCounts people, string kind, int minimumPeople, out int leftOut)
        {
            var hidden = Withheld(buckets.Select(b => people.Behind(kind, KeyOf(kind, b.Key), b.Count > 0)).ToList(), minimumPeople);
            leftOut = hidden.Count(h => h);
            return buckets.Where((b, i) => !hidden[i]).ToList();
        }

        /// <summary>
        /// True when the visits that saw one page, which the bounce rate repeats, can be shown: they are not of too few people,
        /// and not left out of the visit depths shown.
        /// </summary>
        internal static bool SinglePageVisitsShown(
            List<WebActivityBucket> depths, List<WebActivityBucket> shown, WebActivityPeopleCounts people, bool anyBounce, int minimumPeople)
        {
            var band = WebActivityScoring.DepthBands[0].Item2;
            return !SmallPopulations.IsSmall(people.Behind(WebActivityPeopleCounts.Depth, 0, anyBounce), minimumPeople)
                && (depths.All(b => b.Key != band) || shown.Any(b => b.Key == band));
        }

        /// <summary>The key a bucket's people are counted under: a period's or band's place among them, or the day or hour it is.</summary>
        private static int KeyOf(string kind, string bucketKey)
        {
            switch (kind)
            {
                case WebActivityPeopleCounts.Depth:
                    return WebActivityScoring.DepthBands.TakeWhile(b => b.Item2 != bucketKey).Count();
                case WebActivityPeopleCounts.VisitPeriod:
                case WebActivityPeopleCounts.SearchPeriod:
                    return WebActivityScoring.PeriodsOfDay.TakeWhile(p => p.Key != bucketKey).Count();
                default:
                    return int.TryParse(bucketKey, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1;
            }
        }

        /// <summary>
        /// The visits by period of the day and by hour, floored together: a period's visits are its hours' added up, so one
        /// list would give back what the other leaves out.
        /// </summary>
        internal static void PeriodsAndHours(
            List<WebActivityBucket> periods,
            List<WebActivityBucket> hours,
            WebActivityPeopleCounts people,
            int minimumPeople,
            out List<WebActivityBucket> shownPeriods,
            out List<WebActivityBucket> shownHours)
        {
            var hourOf = hours.Select(h => KeyOf(WebActivityPeopleCounts.VisitHour, h.Key)).ToList();
            var behind = periods.Select(p => people.Behind(WebActivityPeopleCounts.VisitPeriod, KeyOf(WebActivityPeopleCounts.VisitPeriod, p.Key), p.Count > 0))
                .Concat(hours.Select((h, i) => people.Behind(WebActivityPeopleCounts.VisitHour, hourOf[i], h.Count > 0)))
                .ToList();
            var withheld = behind.Select(p => SmallPopulations.IsSmall(p, minimumPeople)).ToArray();
            var lines = new List<IReadOnlyList<int>> { Enumerable.Range(0, periods.Count).ToList() };
            lines.AddRange(periods.Select((p, i) => (IReadOnlyList<int>)new[] { i }
                .Concat(Enumerable.Range(0, hours.Count)
                    .Where(h => WebActivityScoring.PeriodsOfDay.Any(d => d.Key == p.Key && hourOf[h] >= d.FirstHour && hourOf[h] <= d.LastHour))
                    .Select(h => periods.Count + h))
                .ToList()));
            SmallPopulations.WithholdAcrossTotals(behind, withheld, lines, minimumPeople);

            shownPeriods = periods.Where((p, i) => !withheld[i]).ToList();
            shownHours = hours.Where((h, i) => !withheld[periods.Count + i]).ToList();
        }

        /// <summary>
        /// The page views by hour and day of the week, without the cells of too few people, over the whole grid and within
        /// each period of the day, whose page views the Page views tab gives. A cell's visits are not shown and are not sent.
        /// </summary>
        internal static List<WebActivityHeatCell> Heatmap(List<WebActivityHeatCell> cells, WebActivityPeopleCounts people, int minimumPeople, out int leftOut)
        {
            var hidden = Withheld(
                cells.Select(c => people.Behind(WebActivityPeopleCounts.Cell, c.Day * 24 + c.Hour, c.PageViews > 0)).ToList(),
                minimumPeople,
                WebActivityScoring.PeriodsOfDay
                    .Select(p => (IReadOnlyList<int>)Enumerable.Range(0, cells.Count).Where(i => cells[i].Hour >= p.FirstHour && cells[i].Hour <= p.LastHour).ToList())
                    .ToArray());
            leftOut = hidden.Count(h => h);
            return cells.Where((c, i) => !hidden[i])
                .Select(c => new WebActivityHeatCell { Day = c.Day, Hour = c.Hour, PageViews = c.PageViews })
                .ToList();
        }
    }
}
