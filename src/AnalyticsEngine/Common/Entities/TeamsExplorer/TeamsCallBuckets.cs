using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Common.Entities.TeamsExplorer
{
    /// <summary>One bucket the Meetings tab groups calls into: its stable key, its English label and the last value in it.</summary>
    internal sealed class TeamsCallBucket
    {
        public string Key { get; set; }
        public string Label { get; set; }
        public long Max { get; set; }
    }

    /// <summary>
    /// The buckets of the Meetings tab's distributions, in order. Shared by the store, which groups the calls, and by
    /// <see cref="TeamsExplorerSql.CallPeople"/>, which counts the people behind each bucket (#844), so the two cannot disagree.
    /// </summary>
    internal static class TeamsCallBuckets
    {
        /// <summary>Recorded sessions per call.</summary>
        internal static readonly IReadOnlyList<TeamsCallBucket> Size = new[]
        {
            new TeamsCallBucket { Key = "1", Label = "0 or 1", Max = 1 },
            new TeamsCallBucket { Key = "2", Label = "2", Max = 2 },
            new TeamsCallBucket { Key = "3-5", Label = "3-5", Max = 5 },
            new TeamsCallBucket { Key = "6-10", Label = "6-10", Max = 10 },
            new TeamsCallBucket { Key = "11-25", Label = "11-25", Max = 25 },
            new TeamsCallBucket { Key = "26-50", Label = "26-50", Max = 50 },
            new TeamsCallBucket { Key = "50+", Label = "More than 50", Max = long.MaxValue },
        };

        /// <summary>Whole minutes a call lasted.</summary>
        internal static readonly IReadOnlyList<TeamsCallBucket> Duration = new[]
        {
            new TeamsCallBucket { Key = "<5", Label = "Under 5 minutes", Max = 4 },
            new TeamsCallBucket { Key = "5-15", Label = "5-15 minutes", Max = 15 },
            new TeamsCallBucket { Key = "15-30", Label = "15-30 minutes", Max = 30 },
            new TeamsCallBucket { Key = "30-60", Label = "30-60 minutes", Max = 60 },
            new TeamsCallBucket { Key = "60-120", Label = "1-2 hours", Max = 120 },
            new TeamsCallBucket { Key = "120+", Label = "More than 2 hours", Max = long.MaxValue },
        };

        /// <summary>The UTC hour a call started in.</summary>
        internal static readonly IReadOnlyList<TeamsCallBucket> Period = new[]
        {
            new TeamsCallBucket { Key = "early", Label = "Early morning (before 09:00)", Max = 8 },
            new TeamsCallBucket { Key = "late-morning", Label = "Late morning (09:00-12:00)", Max = 11 },
            new TeamsCallBucket { Key = "afternoon", Label = "Afternoon (12:00-17:00)", Max = 16 },
            new TeamsCallBucket { Key = "evening", Label = "Evening (17:00-21:00)", Max = 20 },
            new TeamsCallBucket { Key = "night", Label = "Night (after 21:00)", Max = 23 },
        };

        /// <summary>The last UTC hour before <see cref="Period"/>'s night, the one period wholly outside working hours.</summary>
        internal static long LastHourBeforeNight => Period[Period.Count - 2].Max;

        internal static string KeyOf(IReadOnlyList<TeamsCallBucket> buckets, long value) => buckets.First(b => value <= b.Max).Key;

        /// <summary>The SQL for the key of the bucket <paramref name="expression"/> falls in.</summary>
        internal static string KeySql(IReadOnlyList<TeamsCallBucket> buckets, string expression)
        {
            var sql = new StringBuilder("CASE");
            for (var i = 0; i < buckets.Count - 1; i++)
            {
                sql.AppendFormat(CultureInfo.InvariantCulture, " WHEN {0} <= {1} THEN N'{2}'", expression, buckets[i].Max, buckets[i].Key);
            }

            return sql.AppendFormat(CultureInfo.InvariantCulture, " ELSE N'{0}' END", buckets[buckets.Count - 1].Key).ToString();
        }
    }
}
