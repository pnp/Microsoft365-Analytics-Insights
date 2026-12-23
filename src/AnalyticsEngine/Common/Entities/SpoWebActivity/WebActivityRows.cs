using System;

namespace Common.Entities.SpoWebActivity
{
    /// <summary>
    /// The shapes EF materialises the raw web-activity queries into.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Kept separate from the API models on purpose. These mirror the SQL result sets exactly -
    /// including the aggregate types, which matters: EF's store-query shaper reads a column with a
    /// typed getter, so a <c>COUNT_BIG</c> (bigint) read into an <c>int</c> property throws at
    /// runtime rather than converting. Every property type here is chosen to match the SQL type the
    /// corresponding statement in <see cref="WebActivitySql"/> actually returns.
    /// </para>
    /// <para>
    /// They are public because EF6's <c>Database.SqlQuery&lt;T&gt;</c> materialises by reflection over
    /// public settable properties.
    /// </para>
    /// </remarks>
    public static class WebActivityRows
    {
        public class OverviewKpiRow
        {
            public long PageViews { get; set; }

            /// <summary>
            /// Page views belonging to a visit. Smaller than <see cref="PageViews"/> wherever hits
            /// arrived without a session id, and the only correct numerator for a per-visit ratio.
            /// </summary>
            public long VisitPageViews { get; set; }

            public long UniquePageViews { get; set; }
            public long Visits { get; set; }
            public int Visitors { get; set; }

            /// <summary>
            /// Visitors who are in the enabled directory population - the numerator of reach.
            /// </summary>
            /// <remarks>
            /// Separate from <see cref="Visitors"/> so reach cannot exceed 100%. A user who visited
            /// and was then disabled is a real visitor but is not in the denominator, so counting
            /// them in both would produce "104% of the organisation visited".
            /// </remarks>
            public int EnabledVisitors { get; set; }

            public int KnownUsers { get; set; }
            public int UniquePages { get; set; }
            public int Sites { get; set; }
            public long Bounces { get; set; }
            public double? AverageSecondsOnPage { get; set; }
            public double? AverageLoadSeconds { get; set; }
        }

        public class VisitorHalvesRow
        {
            public int NewVisitors { get; set; }
            public int ReturningVisitors { get; set; }
            public int LapsedVisitors { get; set; }
        }

        /// <summary>The different people behind one figure of a tab (<see cref="WebActivitySql.PeopleCounts"/>, #844).</summary>
        public class PeopleCountRow
        {
            public string Kind { get; set; }
            public int Key { get; set; }
            public int People { get; set; }
        }

        public class TrendRow
        {
            public DateTime WeekStart { get; set; }
            public long PageViews { get; set; }
            public long Visits { get; set; }
            public int Visitors { get; set; }
            public long Bounces { get; set; }
            public long Searches { get; set; }
        }

        public class ActiveDaysRow
        {
            public int ActiveDays { get; set; }
            public long Visitors { get; set; }
        }

        public class VisitDepthRow
        {
            /// <summary>Pages seen in the visit.</summary>
            public long Pages { get; set; }

            public long Visits { get; set; }

            /// <summary>
            /// Total dwell seconds across those visits, or null when none of them reported one.
            /// </summary>
            /// <remarks>
            /// Deliberately NOT coalesced to zero in SQL. "No visit in this band had a measurable dwell
            /// time" and "those visits took no time at all" are different statements, and the second
            /// is one the data cannot support.
            /// </remarks>
            public double? Seconds { get; set; }

            /// <summary>
            /// How many of those visits reported a dwell time - the visits <see cref="Seconds"/> was summed from, and so the
            /// only right denominator for an average of it.
            /// </summary>
            public long MeasuredVisits { get; set; }
        }

        public class HeatCellRow
        {
            public int Day { get; set; }
            public int Hour { get; set; }
            public long PageViews { get; set; }
            public long Visits { get; set; }
        }

        public class SiteRow
        {
            public string Name { get; set; }
            public string Url { get; set; }
            public long PageViews { get; set; }
            public long VisitPageViews { get; set; }
            public long UniquePageViews { get; set; }
            public long Visits { get; set; }
            public int Visitors { get; set; }

            /// <summary>The site's web id, so its series over time can be matched to it by more than its title (#844).</summary>
            public int WebId { get; set; }
        }

        public class VisitKpiRow
        {
            public long Visits { get; set; }
            public int Visitors { get; set; }
            public int UniquePages { get; set; }
            public int? EarliestVisitHour { get; set; }
            public int? LatestVisitHour { get; set; }
            public long OutOfHoursVisits { get; set; }
        }

        /// <summary>A generic "name and count" result, used by several leaderboards.</summary>
        public class NamedCountRow
        {
            public string Name { get; set; }
            public long Count { get; set; }
        }

        /// <summary>A "name and count" leaderboard row with the distinct people behind it (#844).</summary>
        public class NamedPeopleCountRow : NamedCountRow
        {
            /// <summary><see cref="WebActivitySql.PeopleOfHits"/>: <c>COUNT(DISTINCT ...)</c>, an int.</summary>
            public int People { get; set; }
        }

        /// <summary>A weekly value for one named series.</summary>
        public class StackRow
        {
            public DateTime WeekStart { get; set; }
            public string Name { get; set; }
            public long Count { get; set; }
        }

        /// <summary>A weekly value for one site's series, with the site's web id; NULL for the catch-all bands (#844).</summary>
        public class SiteStackRow : StackRow
        {
            public int? WebId { get; set; }
        }

        /// <summary>A weekly value bucketed by hour of day, stacked into periods of the day in C#.</summary>
        public class WeekHourRow
        {
            public DateTime WeekStart { get; set; }
            public int Hour { get; set; }
            public long Count { get; set; }
        }

        public class DayHourRow
        {
            public int Day { get; set; }
            public int Hour { get; set; }
            public long Count { get; set; }
        }

        public class PageRow
        {
            public string Title { get; set; }
            public string Url { get; set; }
            public string Site { get; set; }
            public long PageViews { get; set; }
            public long UniquePageViews { get; set; }
            public int Visitors { get; set; }
            public double? AverageSecondsOnPage { get; set; }
            public double? AverageLoadSeconds { get; set; }
            public long Entries { get; set; }
            public long Exits { get; set; }
            public long Bounces { get; set; }

            /// <summary>The distinct people behind the row (#844), unlike <see cref="Visitors"/>, which is a constant zero.</summary>
            public int People { get; set; }
        }

        public class PageViewDistributionRow
        {
            /// <summary>Page views a page received.</summary>
            public long Views { get; set; }

            /// <summary>How many pages received exactly that many views.</summary>
            public long Pages { get; set; }
        }

        public class TransitionRow
        {
            public string FromTitle { get; set; }
            public string FromUrl { get; set; }
            public string ToTitle { get; set; }
            public string ToUrl { get; set; }
            public long Count { get; set; }
            public double? SharePct { get; set; }

            /// <summary>The distinct people who took the step (#844).</summary>
            public int People { get; set; }
        }

        public class StartEndFlowRow
        {
            public string StartTitle { get; set; }
            public string StartUrl { get; set; }
            public string EndTitle { get; set; }
            public string EndUrl { get; set; }
            public long Visits { get; set; }
            public long SinglePageVisits { get; set; }
            public double? AveragePages { get; set; }
            public double? SharePct { get; set; }

            /// <summary>The distinct people whose visits made the flow (#844).</summary>
            public int People { get; set; }
        }

        public class ClickCountRow
        {
            public long Clicks { get; set; }
        }

        public class PlaceRow
        {
            public string Name { get; set; }
            public string Country { get; set; }
            public long PageViews { get; set; }
            public long Visits { get; set; }
            public int Visitors { get; set; }
        }

        public class GeographyKpiRow
        {
            public int Countries { get; set; }

            /// <summary>
            /// Distinct (city, country) pairs, not distinct city rows.
            /// </summary>
            /// <remarks>
            /// <c>dbo.cities</c> is keyed on the name alone, so London, UK and London, Ontario share
            /// one row. The leaderboard splits them by country, so the count has to as well or it
            /// would disagree with the list beneath it.
            /// </remarks>
            public long Cities { get; set; }

            /// <summary>Distinct (region, country) pairs, for the same reason as <see cref="Cities"/>.</summary>
            public long Provinces { get; set; }

            /// <summary>Page views that resolved to a country - the denominator of the country shares.</summary>
            public long CountryPageViews { get; set; }

            /// <summary>Page views that resolved to a city.</summary>
            public long CityPageViews { get; set; }

            /// <summary>Page views that resolved to a state, province or region.</summary>
            public long ProvincePageViews { get; set; }

            public long UnknownLocationPageViews { get; set; }
            public long PageViews { get; set; }
            public long Visits { get; set; }
            public int Visitors { get; set; }
        }

        public class SearchKpiRow
        {
            public long Searches { get; set; }
            public long Visits { get; set; }
            public int Terms { get; set; }
            public int Searchers { get; set; }
            public long SessionsWithSearch { get; set; }
            public long HitVisitsWithSearch { get; set; }
            public long StrugglingVisits { get; set; }
            public long DeadEndSearches { get; set; }
        }

        public class SearchTermRow
        {
            public string Term { get; set; }
            public long Searches { get; set; }
            public int Searchers { get; set; }
            public long DeadEnds { get; set; }
        }

        public class TechnologyKpiRow
        {
            public int Browsers { get; set; }
            public int OperatingSystems { get; set; }
            public int Devices { get; set; }
            public long UnknownBrowserPageViews { get; set; }
            public long PageViews { get; set; }
            public double? AverageLoadSeconds { get; set; }
        }

        public class PlatformRow
        {
            public string Name { get; set; }
            public long PageViews { get; set; }
            public long Visits { get; set; }
            public int Visitors { get; set; }
            public double? AverageLoadSeconds { get; set; }
            public double? AverageSecondsOnPage { get; set; }
        }

        public class LoadBucketRow
        {
            public int Bucket { get; set; }
            public long Count { get; set; }
        }

        public class TechnologyDetailRow
        {
            public string Browser { get; set; }
            public string Device { get; set; }
            public string OperatingSystem { get; set; }
            public string City { get; set; }
            public long Visits { get; set; }
            public int Visitors { get; set; }
            public long PageViews { get; set; }
            public long VisitPageViews { get; set; }
            public double? AverageSecondsOnPage { get; set; }
            public double? AverageLoadSeconds { get; set; }
        }

        public class LatestHitRow
        {
            public DateTime? LastHitUtc { get; set; }
        }

        public class OptionalFeatureRow
        {
            public long AnySearches { get; set; }
            public long AnyClicks { get; set; }
        }
    }
}
