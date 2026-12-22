using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Common.Entities
{
    /// <summary>How <see cref="PeriodRounding"/> treats a figure.</summary>
    public enum FigureKind
    {
        /// <summary>Not a figure about people: a date of the period, a setting, an identifier, how many rows were left out. Kept.</summary>
        Exact,

        /// <summary>A number of people: the nearest 5, and never 0 when there is somebody.</summary>
        People,

        /// <summary>A number of things done or used: below 10 as <see cref="People"/>, and from there as <see cref="Amount"/>.</summary>
        Count,

        /// <summary>An amount: credits, money, hours, an average. The nearest of 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8 and their tens.</summary>
        Amount,

        /// <summary>
        /// A share or a score from 0 to 100: the nearest 5, or the nearest 1 below 5. A share of people says which counts it
        /// comes from (<see cref="RoundedAsAttribute.Of"/>, <see cref="RoundedAsAttribute.Over"/>).
        /// </summary>
        Percentage,

        /// <summary>As <see cref="Percentage"/>, from 0 to 1.</summary>
        Fraction,

        /// <summary>The day somebody did something: the Monday of its week. For a number of days, whole weeks.</summary>
        Week,

        /// <summary>
        /// The people left of <see cref="RoundedAsAttribute.Over"/> without <see cref="RoundedAsAttribute.Of"/>, worked out from
        /// those two once rounded, to the nearest 5. Rounded on its own it would narrow the other part down: of 31 people, 18
        /// (20) and 13 (15) can only be 18 and 13.
        /// </summary>
        Rest,

        /// <summary>
        /// An amount that is <see cref="RoundedAsAttribute.Of"/> times something known, such as a price: what it is for the
        /// rounded one, to two figures. Rounded on its own, each such amount would narrow down the number they all come from.
        /// </summary>
        Scaled,

        /// <summary>The value of a row that several lists share: what the property holding the list says, or its name.</summary>
        OfItsList,
    }

    /// <summary>
    /// How <see cref="PeriodRounding"/> treats a figure whose name does not say it (<see cref="PeriodRounding.KindOf"/>). On a
    /// class, <see cref="FigureKind.Exact"/> keeps every figure inside it; on a list, it is what <see cref="FigureKind.OfItsList"/>
    /// means for its rows.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Class)]
    public sealed class RoundedAsAttribute : Attribute
    {
        public RoundedAsAttribute(FigureKind kind)
        {
            Kind = kind;
        }

        public FigureKind Kind { get; }

        /// <summary>
        /// For a share: the property of the same object it is the share of. The share is worked out again from the rounded
        /// counts; naming one of the two is enough, and the other is then what the share says it is.
        /// </summary>
        public string Of { get; set; }

        /// <summary>For a share: the property of the same object it is a share out of.</summary>
        public string Over { get; set; }
    }

    /// <summary>A report that says when its figures were rounded for the reader, so that the page and the files can explain it.</summary>
    public interface IPeriodRounded
    {
        /// <summary>True when the figures are rounded (<see cref="PeriodRounding"/>). Sent only when true.</summary>
        bool Rounded { get; set; }
    }

    /// <summary>A part of a report whose lists hold different figures from one instance to the next, such as a chart.</summary>
    public interface IRoundedByContent
    {
        /// <summary>What <see cref="FigureKind.OfItsList"/> means in everything inside it.</summary>
        FigureKind FigureKind { get; }
    }

    /// <summary>A report that carries sentences with figures in them, which it words again once its figures are rounded.</summary>
    internal interface IWordedFromFigures
    {
        /// <param name="exact">The report as it was before it was rounded.</param>
        void WordAgain(object exact);
    }

    /// <summary>
    /// The rounding of every period but a report's default, for a reader without the portal's See PII permission (#844, S3-3).
    /// </summary>
    /// <remarks>
    /// <para>The periods a reader can choose all end today, so they overlap: one less another is what happened in the days
    /// between, which can be one person's. Each report is floored within one period only. So one period, the default, has exact
    /// figures, and every other is rounded coarsely enough that what is left when they are subtracted says little.</para>
    /// <para>Two significant figures are not coarse enough. 800 messages in 28 days and 960 in 90 would leave 160, give or take
    /// 5. Here an amount stands for a range about a fifth of its size: 960 reads 1,000, which is anything from 900 to 1,100, so
    /// what is left is anything from 100 to 300. A number of people, and any count below 10, goes to the nearest 5 instead:
    /// one person more and four more read the same.</para>
    /// <para>A share is worked out again from the rounded numbers it comes from, because a share rounded on its own can give a
    /// small count back: 35% of 20 people is 7. A figure that nothing here recognises is rounded as an amount, so a new one is
    /// never exact by omission.</para>
    /// <para>What this cannot do: a period <b>shorter</b> than the default is a small part of an exact figure, so the default
    /// less the shorter period is known about as well as the default is, however coarsely the small part is rounded.</para>
    /// <para>Applied last, to what the privacy floor left of a report, and before anything is worded or exported from it. The
    /// figures are rounded one by one, so they need not add up.</para>
    /// </remarks>
    public static class PeriodRounding
    {
        /// <summary>What a CSV of rounded figures carries in its name: a CSV has no room for a note, and it outlives the page.</summary>
        public const string FileNameSuffix = "-rounded";

        /// <summary>What a workbook of rounded figures says on its first sheet.</summary>
        public const string WorkbookNote =
            "The figures in this file are rounded, so rows may not add up to their total. In every period but the default one, a "
            + "reader who can't see personal data is given rounded figures, because subtracting two overlapping periods could "
            + "otherwise show what a few people did.";

        private const int PeopleStep = 5;
        private const double PercentageStep = 5;

        private static readonly double[] RoundNumbers = { 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10 };

        private static readonly Regex SaysExact = new Regex(@"^(Id|.+Id|Withheld.*|Folded.*|Minimum.*|Min[A-Z].*|.*(From|To|Generated|Through)Utc|Window.*Days|WindowDays|WeekStart)$");
        private static readonly Regex SaysPercentage = new Regex(@"(Pct|Score)$");
        private static readonly Regex SaysPeople = new Regex(
            @"(People|Users|Visitors|Attendees|Organisers|Searchers|Holders|Consumers|Contributors|Members|Owners|Leaders|Managers|Seats|Candidates|Builders)");
        private static readonly Regex SaysAnAverage = new Regex(@"Per[A-Z]");
        private static readonly Regex BackingField = new Regex(@"^<(.+)>k__BackingField$");

        private static readonly ConcurrentDictionary<Type, FieldPlan[]> Plans = new ConcurrentDictionary<Type, FieldPlan[]>();

        /// <summary><paramref name="report"/> as it is when it is of the report's default period, and rounded otherwise.</summary>
        public static T ForPeriod<T>(T report, bool isDefaultPeriod) where T : class, IPeriodRounded =>
            isDefaultPeriod ? report : Apply(report);

        /// <summary>
        /// <paramref name="report"/> with every figure rounded, marked as <see cref="IPeriodRounded.Rounded"/>. A deep copy: a
        /// report is cached and shared between readers.
        /// </summary>
        public static T Apply<T>(T report) where T : class, IPeriodRounded
        {
            if (report == null) return null;

            var rounded = (T)Copy(report, FigureKind.Count);
            rounded.Rounded = true;
            (rounded as IWordedFromFigures)?.WordAgain(report);
            return rounded;
        }

        /// <summary>The nearest 5 people, and 5 when there are fewer.</summary>
        public static double People(double people)
        {
            if (people == 0) return 0;
            var size = Math.Max(PeopleStep, PeopleStep * Math.Round(Math.Abs(people) / PeopleStep, MidpointRounding.AwayFromZero));
            return people < 0 ? -size : size;
        }

        /// <summary>The nearest round number: at most 15% from <paramref name="amount"/>, and standing for a range a fifth of its size or more.</summary>
        public static double Amount(double amount)
        {
            if (amount == 0 || double.IsNaN(amount) || double.IsInfinity(amount)) return amount;

            var size = Math.Abs(amount);
            var power = Math.Floor(Math.Log10(size));
            var unit = Math.Pow(10, power);
            var nearest = RoundNumbers.OrderBy(n => Math.Abs(n * unit - size)).ThenByDescending(n => n).First();
            // Through decimal, so that 1.2 x 0.1 is 0.12 and not the binary fraction next to it.
            var rounded = power >= -20 && power <= 20 ? (double)((decimal)nearest * PowerOfTen((int)power)) : nearest * unit;
            return amount < 0 ? -rounded : rounded;
        }

        /// <summary>A share or a score from 0 to 100 to the nearest 5, or the nearest 1 below 5, and never 0 when it is not.</summary>
        public static double Percentage(double percentage)
        {
            var size = Math.Abs(percentage);
            if (size == 0) return 0;
            var rounded = size < PercentageStep
                ? Math.Max(1, Math.Round(size, MidpointRounding.AwayFromZero))
                : PercentageStep * Math.Round(size / PercentageStep, MidpointRounding.AwayFromZero);
            return percentage < 0 ? -rounded : rounded;
        }

        /// <summary>See <see cref="FigureKind.Rest"/>: what is left of two rounded numbers of people, to the nearest 5, and 0 when nothing is.</summary>
        internal static double Rest(double left) => left <= 0 ? 0 : PeopleStep * Math.Round(left / PeopleStep, MidpointRounding.AwayFromZero);

        /// <summary>See <see cref="FigureKind.Scaled"/>: an amount in proportion to <paramref name="exact"/>, for <paramref name="rounded"/> instead.</summary>
        internal static double Scaled(double amount, double exact, double rounded) =>
            exact == 0 ? Amount(amount) : TwoFigures(amount * rounded / exact);

        /// <summary>An amount worked out from rounded ones to two figures, so that it does not look more exact than they are.</summary>
        internal static double TwoFigures(double amount)
        {
            if (amount == 0 || double.IsNaN(amount) || double.IsInfinity(amount)) return amount;
            var digits = 1 - (int)Math.Floor(Math.Log10(Math.Abs(amount)));
            if (digits > 15 || digits < -20) return amount;
            return digits >= 0
                ? Math.Round(amount, digits, MidpointRounding.AwayFromZero)
                : (double)(Math.Round((decimal)amount / PowerOfTen(-digits), 0, MidpointRounding.AwayFromZero) * PowerOfTen(-digits));
        }

        /// <summary>The Monday of the week of <paramref name="date"/>.</summary>
        public static DateTime Week(DateTime date) => date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

        /// <summary>
        /// How a figure is rounded: as its <see cref="RoundedAsAttribute"/> says, or else by what its name says it is. A number
        /// whose name says nothing is a count or an amount, and a date is the day somebody did something.
        /// </summary>
        internal static FigureKind KindOf(MemberInfo member, Type type)
        {
            var declared = member.GetCustomAttribute<RoundedAsAttribute>();
            if (declared != null) return declared.Kind;

            var name = member.Name.TrimStart('_');
            var number = Nullable.GetUnderlyingType(type) ?? type;
            if (SaysExact.IsMatch(name)) return FigureKind.Exact;
            if (number == typeof(DateTime)) return FigureKind.Week;
            if (SaysPercentage.IsMatch(name)) return FigureKind.Percentage;
            if (SaysPeople.IsMatch(name) && !SaysAnAverage.IsMatch(name)) return FigureKind.People;
            return number == typeof(double) || number == typeof(decimal) || number == typeof(float) ? FigureKind.Amount : FigureKind.Count;
        }

        private static decimal PowerOfTen(int power)
        {
            var result = 1m;
            for (var i = 0; i < Math.Abs(power); i++) result = power > 0 ? result * 10 : result / 10;
            return result;
        }

        private static double Round(double value, FigureKind kind)
        {
            switch (kind)
            {
                case FigureKind.Exact: return value;
                case FigureKind.People: return People(value);
                case FigureKind.Count: return Math.Abs(value) < 10 ? People(value) : Amount(value);
                case FigureKind.Percentage: return Percentage(value);
                case FigureKind.Fraction: return Percentage(value * 100) / 100;
                case FigureKind.Week: return value < 0 ? value : 7 * Math.Floor(value / 7);
                default: return Amount(value);
            }
        }

        private static object Copy(object value, FigureKind kind)
        {
            if (value == null || value is string) return value;

            var type = value.GetType();
            if (type.IsValueType) return kind == FigureKind.Exact ? value : RoundValue(value, kind);
            if (IsExact(type)) return value;

            if (value is Array array)
            {
                var copy = (Array)array.Clone();
                for (var i = 0; i < copy.Length; i++) copy.SetValue(Copy(array.GetValue(i), kind), i);
                return copy;
            }

            if (value is IDictionary dictionary && type.IsGenericType)
            {
                var copy = (IDictionary)Activator.CreateInstance(type, type.GetProperty("Comparer").GetValue(value));
                foreach (DictionaryEntry entry in dictionary) copy.Add(entry.Key, Copy(entry.Value, kind));
                return copy;
            }

            if (value is IList list && type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                var copy = (IList)Activator.CreateInstance(type);
                foreach (var item in list) copy.Add(Copy(item, kind));
                return copy;
            }

            // Only known collections: figures inside one this cannot copy would otherwise reach the reader as they are.
            if (value is IEnumerable) throw new NotSupportedException($"{type} cannot be rounded.");
            return CopyObject(value, type, kind);
        }

        private static object CopyObject(object source, Type type, FigureKind kindOfItsList)
        {
            if (source is IRoundedByContent content) kindOfItsList = content.FigureKind;

            var copy = Clone.Invoke(source, null);
            foreach (var plan in Plans.GetOrAdd(type, PlansOf))
            {
                var value = plan.Field.GetValue(source);
                if (value == null) continue;
                var kind = plan.Kind == FigureKind.OfItsList ? kindOfItsList : plan.Kind;
                plan.Field.SetValue(copy, plan.Of == null && plan.Over == null ? Copy(value, kind) : RoundShare(source, value, plan, kindOfItsList));
            }
            return copy;
        }

        /// <summary>
        /// A share worked out again from the rounded numbers it comes from. When the object holds only one of them, the other
        /// is what the share says it is, rounded in the same way.
        /// </summary>
        private static object RoundShare(object source, object value, FieldPlan plan, FigureKind kindOfItsList)
        {
            var whole = plan.Kind == FigureKind.Fraction ? 1d : 100d;
            var share = Convert.ToDouble(value);
            if (share == 0 && plan.Kind != FigureKind.Rest) return value;

            var part = Number(plan.Of, source);
            var total = Number(plan.Over, source);
            if (plan.Kind == FigureKind.Rest)
            {
                var left = Round(total ?? 0, KindOf(plan.Over, plan.Over.PropertyType)) - Round(part ?? 0, KindOf(plan.Of, plan.Of.PropertyType));
                return ConvertTo(Rest(left), value.GetType());
            }
            if (plan.Kind == FigureKind.Scaled)
            {
                return ConvertTo(part == null ? Amount(share) : Scaled(share, part.Value, Round(part.Value, KindOf(plan.Of, plan.Of.PropertyType))), value.GetType());
            }
            if (part == null && total == null) return ConvertTo(Round(share, plan.Kind), value.GetType());

            FigureKind KindOfCount(PropertyInfo count, PropertyInfo other)
            {
                var kind = KindOf(count ?? other, (count ?? other).PropertyType);
                if (kind == FigureKind.OfItsList) return kindOfItsList;
                // The count that is only implied by the other one and the share is not exact because the other one is.
                return kind == FigureKind.Exact && count == null ? FigureKind.People : kind;
            }
            var ofKind = KindOfCount(part == null ? null : plan.Of, plan.Over);
            var overKind = KindOfCount(total == null ? null : plan.Over, plan.Of);
            var again = whole * Round(part ?? total.Value * share / whole, ofKind) / Round(total ?? part.Value * whole / share, overKind);
            if (share <= whole) again = Math.Min(again, whole);
            return ConvertTo(Math.Round(again, plan.Kind == FigureKind.Fraction ? 2 : 0, MidpointRounding.AwayFromZero), value.GetType());
        }

        private static double? Number(PropertyInfo property, object source)
        {
            var value = property?.GetValue(source);
            return value == null || Convert.ToDouble(value) == 0 ? (double?)null : Convert.ToDouble(value);
        }

        private static object RoundValue(object value, FigureKind kind)
        {
            switch (Type.GetTypeCode(value.GetType()))
            {
                case TypeCode.DateTime:
                    return kind == FigureKind.Week ? Week((DateTime)value) : value;
                case TypeCode.Int16:
                case TypeCode.Int32:
                case TypeCode.Int64:
                case TypeCode.Single:
                case TypeCode.Double:
                case TypeCode.Decimal:
                    return value.GetType().IsEnum ? value : ConvertTo(Round(Convert.ToDouble(value), kind), value.GetType());
                case TypeCode.Object:
                    // A structure could hold figures.
                    if (value is Guid) return value;
                    throw new NotSupportedException($"{value.GetType()} cannot be rounded.");
                default:
                    return value;
            }
        }

        private static object ConvertTo(double value, Type type) =>
            type == typeof(double) ? value : Convert.ChangeType(value, type);

        private static bool IsExact(Type type) => type.GetCustomAttribute<RoundedAsAttribute>()?.Kind == FigureKind.Exact;

        private static readonly MethodInfo Clone =
            typeof(object).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic);

        private static FieldPlan[] PlansOf(Type type)
        {
            const BindingFlags declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var plans = new List<FieldPlan>();
            for (var level = type; level != null && level != typeof(object); level = level.BaseType)
            {
                foreach (var field in level.GetFields(declared))
                {
                    var name = BackingField.Match(field.Name);
                    var member = name.Success ? (MemberInfo)level.GetProperty(name.Groups[1].Value, declared) : field;
                    var attribute = member.GetCustomAttribute<RoundedAsAttribute>();
                    var kind = KindOf(member, field.FieldType);
                    if (kind == FigureKind.Exact) continue;

                    PropertyInfo Named(string count) => count == null ? null : level.GetProperty(count, declared)
                        ?? throw new InvalidOperationException($"{level}.{member.Name} is rounded with {count}, which {level} does not have.");
                    plans.Add(new FieldPlan { Field = field, Kind = kind, Of = Named(attribute?.Of), Over = Named(attribute?.Over) });
                }
            }
            return plans.ToArray();
        }

        private sealed class FieldPlan
        {
            public FieldInfo Field;
            public FigureKind Kind;
            public PropertyInfo Of;
            public PropertyInfo Over;
        }
    }
}
