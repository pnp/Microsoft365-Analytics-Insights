extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using Common.Entities;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Tests.UnitTests
{
    /// <summary>
    /// The rounding a reader without See PII is given in every period but a report's default (#844, S3-3): what one period
    /// less another still says about one to four people. <see cref="PeriodRoundingApiTests"/> has the endpoints.
    /// </summary>
    [TestClass]
    public class PeriodRoundingTests
    {
        [DataTestMethod]
        [DataRow(0, 0)]
        [DataRow(1, 5)]
        [DataRow(4, 5)]
        [DataRow(5, 5)]
        [DataRow(7, 5)]
        [DataRow(8, 10)]
        [DataRow(23, 25)]
        [DataRow(200, 200)]
        [DataRow(1234, 1235)]
        public void People_AreGivenToTheNearestFive_AndNobodyOnlyWhenThereIsNobody(int people, int rounded) =>
            Assert.AreEqual(rounded, PeriodRounding.People(people));

        [DataTestMethod]
        [DataRow(0, 0)]
        [DataRow(960, 1000)]
        [DataRow(800, 800)]
        [DataRow(1101, 1200)]
        [DataRow(47, 50)]
        [DataRow(37_499, 40_000)]
        [DataRow(0.123, 0.12)]
        [DataRow(-960, -1000)]
        public void Amounts_AreGivenAsARoundNumber(double amount, double rounded) =>
            Assert.AreEqual(rounded, PeriodRounding.Amount(amount));

        [DataTestMethod]
        [DataRow(0, 0)]
        [DataRow(0.2, 1)]
        [DataRow(3.4, 3)]
        [DataRow(47, 45)]
        [DataRow(98, 100)]
        public void Shares_AreGivenToTheNearestFive_AndToTheNearestOneBelowFive(double percentage, double rounded) =>
            Assert.AreEqual(rounded, PeriodRounding.Percentage(percentage));

        [TestMethod]
        public void TheRest_IsWhatTheRoundedNumbersLeave_AndNeverNegative()
        {
            Assert.AreEqual(5, PeriodRounding.Rest(5));
            Assert.AreEqual(10, PeriodRounding.Rest(8));
            Assert.AreEqual(0, PeriodRounding.Rest(-5));
        }

        [TestMethod]
        public void AnAmountInProportionToARoundedOne_IsWorkedOutFromIt_SoThatNoneNarrowsItDown()
        {
            // 47 idle seats at 23.10 each: rounded on its own, 1,085.70 (1,000) and 47 (45) would leave fewer numbers of seats
            // than 45 alone does.
            Assert.AreEqual(1000, PeriodRounding.Scaled(1085.70, 47, 45));
            Assert.AreEqual(PeriodRounding.Scaled(1085.70, 47, 45), PeriodRounding.Scaled(48 * 23.10, 48, 45), "The same rounded number gives the same amount.");
        }

        [TestMethod]
        public void OnePeriodLessAnother_NeverTellsHowManyPeopleWereAdded()
        {
            // The default period gives the exact number, so the reader knows it; the longer one had one to four people more.
            for (var known = 0; known <= 250; known++)
            for (var added = 1; added < 5; added++)
            {
                var shown = PeriodRounding.People(known + added);
                var possible = Enumerable.Range(0, 11).Where(extra => PeriodRounding.People(known + extra) == shown).ToArray();
                Assert.IsTrue(possible.Length > 1, $"{known} people and then {shown}: only {possible[0]} more is possible.");
            }
        }

        [TestMethod]
        public void OnePeriodLessAnother_LeavesAnAmountKnownOnlyWithinASixthOfThePeriods()
        {
            // 800 messages in the default period and 960 in a longer one: one person's 160 must not come back as 160, give or take 5.
            var low = Enumerable.Range(0, 1000).First(extra => PeriodRounding.Amount(800 + extra) == PeriodRounding.Amount(960));
            var high = Enumerable.Range(0, 1000).Last(extra => PeriodRounding.Amount(800 + extra) == PeriodRounding.Amount(960));
            Assert.AreEqual(100, low);
            Assert.AreEqual(299, high);

            var rounded = Enumerable.Range(0, 20_000).Select(n => PeriodRounding.Amount(n)).ToArray();
            var ranges = rounded.Select((shown, n) => (shown, n)).Where(p => p.n >= 10 && p.n < 9_000).GroupBy(p => p.shown)
                .Select(g => (Shown: g.Key, Low: g.Min(p => p.n), High: Array.LastIndexOf(rounded, g.Key)));
            foreach (var range in ranges.Where(r => r.Low > 10))
                Assert.IsTrue(range.High - range.Low + 1 >= range.High / 6, $"{range.Shown} can only be {range.Low} to {range.High}.");
        }

        [TestMethod]
        public void AShare_IsWorkedOutFromTheRoundedCounts_SoItDoesNotGiveASmallCountBack()
        {
            // 7 of 20 people: 35% of a known 20 is 7. Of the 5 and 20 the reader is given, it is 25%.
            var rounded = PeriodRounding.Apply(new Sample { ActiveUsers = 7, KnownUsers = 20, ActivePct = 35 });

            Assert.AreEqual(5, rounded.ActiveUsers);
            Assert.AreEqual(25, rounded.ActivePct);
        }

        [TestMethod]
        public void TheDefaultPeriod_IsGivenAsItIs()
        {
            var report = new Sample { ActiveUsers = 7 };

            Assert.AreSame(report, PeriodRounding.ForPeriod(report, isDefaultPeriod: true));
            Assert.IsFalse(report.Rounded);
        }

        /// <summary>
        /// Every report this rounds, with a figure in everything it can hold: none is left as it was unless its property says
        /// so, whatever is added to a report later, and the report the readers share is not changed.
        /// </summary>
        [DataTestMethod]
        [DynamicData(nameof(Reports), DynamicDataSourceType.Method)]
        public void EveryReport_HasEveryFigureRounded_OnACopy(Type type)
        {
            var report = RoundedReports.Filled(type);
            var before = JsonConvert.SerializeObject(report);

            var rounded = Rounded(type, report);

            Assert.AreEqual(before, JsonConvert.SerializeObject(report), "The cached report is never edited.");
            Assert.IsTrue(((IPeriodRounded)rounded).Rounded);
            Assert.IsTrue(RoundedReports.AssertRounded(report, rounded) > 5, "The report has figures to round.");
        }

        private static IEnumerable<object[]> Reports() =>
            new[] { typeof(PeriodRounding).Assembly, typeof(ReportsAPIController).Assembly }
                .SelectMany(a => a.GetTypes())
                .Where(t => typeof(IPeriodRounded).IsAssignableFrom(t) && t.IsClass && !t.IsAbstract)
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .Select(t => new object[] { t });

        private static object Rounded(Type type, object report) =>
            typeof(PeriodRounding).GetMethod(nameof(PeriodRounding.Apply)).MakeGenericMethod(type).Invoke(null, new[] { report });

        private sealed class Sample : IPeriodRounded
        {
            public int ActiveUsers { get; set; }

            [RoundedAs(FigureKind.Exact)]
            public int KnownUsers { get; set; }

            [RoundedAs(FigureKind.Percentage, Of = nameof(ActiveUsers), Over = nameof(KnownUsers))]
            public double ActivePct { get; set; }

            public bool Rounded { get; set; }
        }
    }

    /// <summary>Checks that a report is another one rounded, and makes reports with a figure in every property.</summary>
    internal static class RoundedReports
    {
        private static readonly double[] RoundNumbers = { 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8 };

        /// <summary>The report whose money follows from its rounded people and days, to two figures.</summary>
        private const string WorkedOutAgain = nameof(Common.Entities.CopilotInvestment.CopilotInvestmentSummary);

        internal static T Filled<T>() => (T)Filled(typeof(T));

        /// <summary>
        /// A report whose every number is 47 (and a bit), in every list two rows: a number no rounding leaves as it is. So are
        /// the numbers of people it keeps to itself, or a floor would withhold it all.
        /// </summary>
        internal static object Filled(Type type) => Fill(type, new Stack<Type>());

        /// <summary>
        /// Fails when a figure of <paramref name="rounded"/> is not a round number, or one the report calls exact has changed.
        /// Shares and rests worked out from other figures are only checked to be whole numbers of percent, and the money of
        /// <see cref="WorkedOutAgain"/> to have two figures. Returns how many figures were rounded.
        /// </summary>
        internal static int AssertRounded(object exact, object rounded, string path = null)
        {
            if (exact == null || rounded == null || exact is string) return 0;
            var type = rounded.GetType();
            path = path ?? type.Name;

            if (exact is IDictionary was)
                return was.Keys.Cast<object>().Sum(key => AssertRounded(was[key], ((IDictionary)rounded)[key], path + "[" + key + "]"));
            if (exact is IEnumerable rows)
                return rows.Cast<object>().Zip(((IEnumerable)rounded).Cast<object>(), (a, b) => (a, b))
                    .Select((pair, i) => AssertRounded(pair.a, pair.b, path + "[" + i + "]")).Sum();
            if (type.IsValueType || type.GetCustomAttribute<RoundedAsAttribute>()?.Kind == FigureKind.Exact) return 0;

            var count = 0;
            foreach (var property in type.GetProperties().Where(p => p.CanWrite && p.GetIndexParameters().Length == 0))
            {
                var here = path + "." + property.Name;
                var a = property.GetValue(exact);
                var b = property.GetValue(rounded);
                var declared = property.GetCustomAttribute<RoundedAsAttribute>();
                var kind = PeriodRounding.KindOf(property, property.PropertyType);
                if (a is DateTime || a is int || a is long || a is double || a is decimal)
                {
                    if (kind == FigureKind.Exact)
                    {
                        Assert.AreEqual(a, b, here + " does not depend on who the figures are about.");
                        continue;
                    }

                    if (b == null) continue;
                    // Exact, or a number of people, as the report says for its whole period (IRoundedByContent).
                    if (kind == FigureKind.OfItsList && Convert.ToDouble(a) == Convert.ToDouble(b)) continue;
                    count++;
                    if (b is DateTime day) Assert.AreEqual(DayOfWeek.Monday, day.DayOfWeek, here);
                    else if (kind == FigureKind.Week) Assert.AreEqual(0, Convert.ToDouble(b) % 7, here);
                    else if (kind == FigureKind.Scaled || (kind == FigureKind.Amount && path.StartsWith(WorkedOutAgain, StringComparison.Ordinal))) Assert.AreEqual(PeriodRounding.TwoFigures(Convert.ToDouble(b)), Convert.ToDouble(b), here);
                    else if (declared?.Of == null && declared?.Over == null)
                        Assert.IsTrue(IsRound(Convert.ToDouble(b), kind), $"{here} is {b}, from {a}: not a round number.");
                    else
                        Assert.AreEqual(Math.Round(Convert.ToDouble(b), 2), Convert.ToDouble(b), here);
                }
                else if (kind != FigureKind.Exact)
                {
                    count += AssertRounded(a, b, here);
                }
            }
            return count;
        }

        private static bool IsRound(double value, FigureKind kind)
        {
            var size = Math.Abs(kind == FigureKind.Fraction ? value * 100 : value);
            if (size == 0 || Math.Abs(size % 5) < 1e-9) return true;
            if ((kind == FigureKind.Percentage || kind == FigureKind.Fraction) && size < 5) return Math.Abs(size - Math.Round(size)) < 1e-9;
            var mantissa = size / Math.Pow(10, Math.Floor(Math.Log10(size)));
            return RoundNumbers.Any(n => Math.Abs(n - mantissa) < 1e-9);
        }

        private static object Fill(Type type, Stack<Type> parents)
        {
            var value = Nullable.GetUnderlyingType(type) ?? type;
            if (value == typeof(string)) return "Contoso";
            if (value == typeof(bool)) return false;
            if (value == typeof(int)) return 47;
            if (value == typeof(long)) return 47L;
            if (value == typeof(double)) return 47.3;
            if (value == typeof(decimal)) return 47.3m;
            if (value == typeof(DateTime)) return new DateTime(2026, 6, 3, 9, 30, 0, DateTimeKind.Utc);
            if (value.IsEnum || value.IsValueType) return Activator.CreateInstance(value);
            if (parents.Contains(value)) return null;

            parents.Push(value);
            try
            {
                if (value.IsArray)
                {
                    var array = Array.CreateInstance(value.GetElementType(), 2);
                    for (var i = 0; i < 2; i++) array.SetValue(Fill(value.GetElementType(), parents), i);
                    return array;
                }

                if (value.IsGenericType && typeof(IEnumerable).IsAssignableFrom(value))
                {
                    var arguments = value.GetGenericArguments();
                    if (arguments.Length == 2)
                    {
                        var dictionary = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(arguments));
                        if (arguments[0] == typeof(string)) dictionary["Contoso"] = Fill(arguments[1], parents);
                        return dictionary;
                    }

                    var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(arguments));
                    for (var i = 0; i < 2; i++) if (Fill(arguments[0], parents) is object row) list.Add(row);
                    return list;
                }

                if (value.GetConstructor(Type.EmptyTypes) == null) return null;
                var filled = Activator.CreateInstance(value);
                foreach (var property in value.GetProperties().Where(p => p.CanWrite && p.GetIndexParameters().Length == 0 && p.Name != nameof(IPeriodRounded.Rounded)))
                {
                    var isFraction = (Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType) == typeof(double)
                        && PeriodRounding.KindOf(property, property.PropertyType) == FigureKind.Fraction;
                    property.SetValue(filled, isFraction ? 0.473 : Fill(property.PropertyType, parents));
                }
                foreach (var people in value.GetProperties(BindingFlags.Instance | BindingFlags.NonPublic).Where(p => p.CanWrite && p.PropertyType == typeof(long)))
                    people.SetValue(filled, 47L);
                return filled;
            }
            finally
            {
                parents.Pop();
            }
        }
    }
}
