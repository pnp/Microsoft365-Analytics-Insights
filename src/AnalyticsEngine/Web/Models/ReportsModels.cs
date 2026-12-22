using Common.Entities;
using Common.Entities.CopilotInvestment;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Web.AnalyticsWeb.Models
{
    /// <summary>
    /// Which "lite report" areas are available for this deployment, based on the enabled imports
    /// (<c>config.ImportJobSettings</c>). The SPA renders a sub-tab per area, but only for the
    /// areas flagged <c>true</c> here - there's no point charting Copilot usage on a deployment
    /// that never imports Copilot data, for example.
    /// </summary>
    public class ReportAreasModel
    {
        /// <summary>Microsoft 365 Copilot interactions (Audit.General import).</summary>
        [JsonProperty("copilot")]
        public bool Copilot { get; set; }

        /// <summary>Graph interaction history, which feeds prompt categories independently of the audit import.</summary>
        [JsonProperty("copilotInteractionHistory")]
        public bool CopilotInteractionHistory { get; set; }

        /// <summary>Microsoft 365 usage reports (Graph usage-report import: Teams/Outlook/OneDrive/SharePoint/Viva Engage).</summary>
        [JsonProperty("usage")]
        public bool Usage { get; set; }

        /// <summary>SharePoint &amp; OneDrive file activity (Audit.SharePoint import).</summary>
        [JsonProperty("spoAudit")]
        public bool SpoAudit { get; set; }

        /// <summary>Website traffic captured by the SharePoint page tracker (WebTraffic import).</summary>
        [JsonProperty("webTraffic")]
        public bool WebTraffic { get; set; }

        /// <summary>Teams calls (call-records import).</summary>
        [JsonProperty("calls")]
        public bool Calls { get; set; }

        /// <summary>Sent emails (mailbox import).</summary>
        [JsonProperty("emails")]
        public bool Emails { get; set; }

        /// <summary>
        /// Microsoft 365 apps (Word/Excel/PowerPoint/Outlook/OneNote/Teams) and the platforms they
        /// are used on, from the Graph <c>getM365AppUserDetail</c> report.
        /// </summary>
        /// <remarks>
        /// Gated by the SAME import as <see cref="Usage"/> (<c>GraphUsageReports</c>) because both
        /// are fed by the Graph usage-report loaders. The Copilot overlay charts in this area need
        /// the separate Copilot usage-report import as well, which is reported per-chart rather than
        /// hiding the whole area - the app and platform charts are useful without it.
        /// </remarks>
        [JsonProperty("officeApps")]
        public bool OfficeApps { get; set; }
    }

    /// <summary>One cell of a <c>matrix</c> chart: a row, a column and the value where they meet.</summary>
    public class ReportMatrixCell
    {
        [JsonProperty("row")]
        public string Row { get; set; }

        [JsonProperty("column")]
        public string Column { get; set; }

        /// <summary>Null when <see cref="Withheld"/>.</summary>
        [JsonProperty("value")]
        [RoundedAs(FigureKind.OfItsList)]
        public double? Value { get; set; }

        /// <summary>
        /// True when, for a reader without See PII, <see cref="Value"/> is null: one to four people are behind the cell, so
        /// it is withheld rather than shown - and never shown as zero, which is what an absent cell means (#844). Sent only
        /// when true.
        /// </summary>
        [JsonProperty("withheld", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool Withheld { get; set; }
    }

    /// <summary>
    /// A two-dimensional categorical chart - "which app, in which department" - rendered as a
    /// shaded grid.
    /// </summary>
    /// <remarks>
    /// This exists because the questions this report area answers are genuinely 2-D, and flattening
    /// them into a bar chart destroys the finding. "Excel is the most used app" and "Excel is the
    /// most used app <em>in Finance, but barely used in Field Operations</em>" are different
    /// statements, and only the second one tells an adoption analyst where to go. Encoding the
    /// second dimension as a combined "Finance - Excel" bar label technically fits a bar chart, but
    /// with 6 apps and 20 departments that is 120 bars in one ranked list, which no reader can
    /// scan by either dimension.
    /// <para>
    /// <see cref="Rows"/> and <see cref="Columns"/> are sent explicitly rather than inferred from
    /// <see cref="Cells"/> so the grid keeps a deliberate order (apps in a fixed order, departments
    /// ranked by size) and so a row or column that is genuinely all-zero still renders. Inferring
    /// them from the cells would silently drop exactly the empty row an analyst is looking for.
    /// </para>
    /// </remarks>
    public class ReportMatrix
    {
        /// <summary>What the rows are, e.g. "App". Used as the grid's corner heading.</summary>
        [JsonProperty("rowLabel")]
        public string RowLabel { get; set; }

        /// <summary>What the columns are, e.g. "Department".</summary>
        [JsonProperty("columnLabel")]
        public string ColumnLabel { get; set; }

        /// <summary>Row headings, in display order.</summary>
        [JsonProperty("rows")]
        public List<string> Rows { get; set; } = new List<string>();

        /// <summary>Column headings, in display order.</summary>
        [JsonProperty("columns")]
        public List<string> Columns { get; set; } = new List<string>();

        /// <summary>
        /// The populated cells. Cells absent from this list are rendered as zero, so a sparse
        /// matrix does not have to send a value for every intersection.
        /// </summary>
        [JsonProperty("cells")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<ReportMatrixCell> Cells { get; set; } = new List<ReportMatrixCell>();

        /// <summary>
        /// When true the UI shades each cell against the maximum of its OWN ROW rather than the
        /// whole grid.
        /// </summary>
        /// <remarks>
        /// Needed whenever the rows have wildly different magnitudes. Outlook is used by nearly
        /// everyone and OneNote by a small minority, so shading the whole grid on one scale leaves
        /// the entire OneNote row blank and hides which departments use OneNote most - which is the
        /// only thing that row is there to say.
        /// </remarks>
        [JsonProperty("shadeByRow")]
        public bool ShadeByRow { get; set; }

        /// <summary>
        /// The distinct people behind each column, where the query counts them (the department and email-domain grids);
        /// null otherwise. Only decides what a reader without See PII is shown; internal, so never sent.
        /// </summary>
        internal Dictionary<string, int> ColumnPeople { get; set; }

        /// <summary>A shallow copy, so a reader's copy can replace the columns and cells without editing the cached grid.</summary>
        internal ReportMatrix Copy() => (ReportMatrix)MemberwiseClone();
    }

    /// <summary>
    /// One point of a weekly time series: the (Monday) start of the week and its value.
    /// <see cref="Value"/> is null when the week's value is genuinely unknown rather than zero -
    /// e.g. a Microsoft 365 usage week whose activity report never arrived. Charting those weeks as
    /// zero would draw a sharp (and false) drop, so they are rendered as a gap in the line instead.
    /// </summary>
    public class ReportTimePoint
    {
        [JsonProperty("weekStart")]
        public DateTime WeekStart { get; set; }

        [JsonProperty("value")]
        [RoundedAs(FigureKind.OfItsList)]
        public double? Value { get; set; }

        /// <summary>
        /// True when at least one day's report is missing, partial or unverified. <see cref="Value"/>
        /// counts the observed activity, a lower bound rather than a verified weekly total. Sent only when true.
        /// </summary>
        [JsonProperty("incomplete", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool Incomplete { get; set; }

        /// <summary>
        /// True when, for a reader without See PII, <see cref="Value"/> is null because one to four people are behind the
        /// week, or because it would give such a week away (#844): not a gap in the data, and never zero. Sent only when true.
        /// </summary>
        [JsonProperty("withheld", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool Withheld { get; set; }

        /// <summary>
        /// The distinct people behind the week's value, on a chart that counts them apart (<see cref="ReportWeekPeople.Counted"/>);
        /// null when they could not be counted. Internal, so never sent.
        /// </summary>
        internal int? People { get; set; }
    }

    /// <summary>How a weekly chart knows how many people are behind each of its weeks (#844).</summary>
    internal enum ReportWeekPeople
    {
        /// <summary>It doesn't: the weeks are not floored.</summary>
        NotCounted,

        /// <summary>The week's value is itself a number of people.</summary>
        IsTheValue,

        /// <summary>The value is an amount of activity, and each point carries its people (<see cref="ReportTimePoint.People"/>).</summary>
        Counted,
    }

    /// <summary>A named line in a time-series chart (e.g. one workload, or "Page views").</summary>
    public class ReportSeries
    {
        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("points")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<ReportTimePoint> Points { get; set; } = new List<ReportTimePoint>();

        /// <summary>
        /// The distinct people behind the whole line across the window, where the query counts them (the Copilot agents);
        /// null otherwise. Only decides what a reader without See PII is shown; internal, so never sent.
        /// </summary>
        internal int? People { get; set; }
    }

    /// <summary>Structured reason for a workload series that could not be fully charted.</summary>
    [RoundedAs(FigureKind.Exact)]
    public class ReportSeriesWarning
    {
        [JsonProperty("series")]
        public string Series { get; set; }

        [JsonProperty("reason")]
        public string Reason { get; set; }

        [JsonProperty("week")]
        public DateTime? Week { get; set; }

        /// <summary>How many weeks the warning covers, for <c>incompleteWeeks</c>; null otherwise.</summary>
        [JsonProperty("count", NullValueHandling = NullValueHandling.Ignore)]
        public int? Count { get; set; }

        [JsonProperty("error")]
        public string Error { get; set; }

        /// <summary>For <c>loadFailed</c>: the failure's stable reason (<see cref="Common.Entities.ReportQueryFailure.Reason"/>).</summary>
        [JsonProperty("errorReason", NullValueHandling = NullValueHandling.Ignore)]
        public string ErrorReason { get; set; }

        /// <summary>For <c>loadFailed</c>: the error reference the server log carries.</summary>
        [JsonProperty("errorReference", NullValueHandling = NullValueHandling.Ignore)]
        public string ErrorReference { get; set; }
    }

    /// <summary>One bar of a categorical chart (e.g. an app host, or an operation type).</summary>
    public class ReportCategory
    {
        [JsonProperty("label")]
        public string Label { get; set; }

        [JsonProperty("value")]
        [RoundedAs(FigureKind.OfItsList)]
        public double Value { get; set; }

        /// <summary>
        /// The distinct people behind the bar, where the query counts them (the prompt key phrases and languages, the
        /// Copilot agents); null otherwise. Only decides what a reader without See PII is shown; internal, so never sent.
        /// </summary>
        internal int? People { get; set; }
    }

    /// <summary>
    /// A single chart in a report area. It is either a weekly <c>timeseries</c> (populated
    /// <see cref="Series"/>) or a categorical <c>bar</c> chart (populated <see cref="Categories"/>).
    /// <see cref="Sql"/> is the query behind it (shown in the same SQL popover the other admin
    /// pages use) and <see cref="Error"/> is set when the query failed or timed out, so one heavy
    /// chart degrades to a message rather than failing the whole area (mirrors ProfilingStatus).
    /// </summary>
    public class ReportChart : IRoundedByContent
    {
        /// <summary>Stable identifier (used as a React key).</summary>
        [JsonProperty("key")]
        public string Key { get; set; }

        /// <summary>Chart heading shown to the admin.</summary>
        [JsonProperty("title")]
        public string Title { get; set; }

        /// <summary>Short description of what the chart shows.</summary>
        [JsonProperty("description")]
        public string Description { get; set; }

        /// <summary><c>timeseries</c>, <c>bar</c>, <c>wordcloud</c> or <c>matrix</c>.</summary>
        [JsonProperty("type")]
        public string Type { get; set; }

        /// <summary>Unit label for the value axis / tooltip, e.g. "Interactions".</summary>
        [JsonProperty("valueLabel")]
        public string ValueLabel { get; set; }

        /// <summary>The series (one or more) for a <c>timeseries</c> chart; null for a bar chart.</summary>
        [JsonProperty("series")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<ReportSeries> Series { get; set; }

        /// <summary>The bars for a <c>bar</c> chart; null for a time-series chart.</summary>
        [JsonProperty("categories")]
        [RoundedAs(FigureKind.OfItsList)]
        public List<ReportCategory> Categories { get; set; }

        /// <summary>The grid for a <c>matrix</c> chart; null for every other type.</summary>
        [JsonProperty("matrix")]
        [RoundedAs(FigureKind.OfItsList)]
        public ReportMatrix Matrix { get; set; }

        /// <summary>
        /// For a <c>bar</c> chart, whether each bar's share of the total is meaningful and should be
        /// shown next to it.
        /// </summary>
        /// <remarks>
        /// Off by default because it is only true when the bars are parts of one whole. "Users per
        /// app" bars are NOT: a person who uses both Word and Excel is counted in both, so the bars
        /// sum to more than the number of people and a share would be nonsense. Rates (adoption %
        /// by department) are not parts of a whole either.
        /// </remarks>
        [JsonProperty("showShare")]
        public bool ShowShare { get; set; }

        /// <summary>
        /// Unit suffix appended to each value when rendered, e.g. "%". Null for a plain count.
        /// </summary>
        [JsonProperty("valueSuffix")]
        public string ValueSuffix { get; set; }

        /// <summary>The SQL that produced this chart, for the admin to copy and run.</summary>
        [JsonProperty("sql")]
        public string Sql { get; set; }

        /// <summary>
        /// Set when the query failed/timed out; the chart data is then empty. For a query failure it is the reason and an
        /// error reference in English (<see cref="Common.Entities.ReportQueryFailure"/>), never the exception's text.
        /// </summary>
        [JsonProperty("error")]
        public string Error { get; set; }

        /// <summary>Stable key for a chart-level error the SPA can translate.</summary>
        [JsonProperty("errorKey")]
        public string ErrorKey { get; set; }

        /// <summary>
        /// For a chart of a score that not every record carries (Copilot prompt sentiment), how many records in the period
        /// have one, out of all of them. Facts only: the SPA writes the sentence. Null for every other chart.
        /// </summary>
        [JsonProperty("coverage", NullValueHandling = NullValueHandling.Ignore)]
        public ReportChartCoverage Coverage { get; set; }

        /// <summary>For <see cref="ErrorKey"/> <c>queryFailed</c>: the failure's stable reason, which the SPA words.</summary>
        [JsonProperty("errorReason", NullValueHandling = NullValueHandling.Ignore)]
        public string ErrorReason { get; set; }

        /// <summary>For <see cref="ErrorKey"/> <c>queryFailed</c>: the error reference the server log carries.</summary>
        [JsonProperty("errorReference", NullValueHandling = NullValueHandling.Ignore)]
        public string ErrorReference { get; set; }

        /// <summary>Set when part of a chart could not load but other series remain usable.</summary>
        [JsonProperty("warning")]
        public string Warning { get; set; }

        /// <summary>
        /// Stable key for a <see cref="Warning"/> built from <see cref="SeriesWarnings"/>, which the SPA words:
        /// <c>seriesUnavailable</c>, <c>incompleteWeeks</c> (every series is charted, but some weeks are missing a
        /// day of reports) or <c>seriesUnavailableAndIncompleteWeeks</c>. Absent for any other warning.
        /// </summary>
        [JsonProperty("warningKey", NullValueHandling = NullValueHandling.Ignore)]
        public string WarningKey { get; set; }

        /// <summary>Structured partial-data warnings behind <see cref="Warning"/>.</summary>
        [JsonProperty("seriesWarnings")]
        public List<ReportSeriesWarning> SeriesWarnings { get; set; }

        /// <summary>
        /// For a reader without See PII, the fewest people a bar, word, line or matrix column and cell of this chart describes
        /// (#844); null when nothing is held back for the reader. The SPA says so beside the chart.
        /// </summary>
        [JsonProperty("minimumGroupSize", NullValueHandling = NullValueHandling.Ignore)]
        public int? MinimumGroupSize { get; set; }

        /// <summary>
        /// How many bars or words (or, for a matrix, columns) were left out for a reader without See PII. Sent only when
        /// some were, and never for a chart of the most-used N (see <see cref="WithoutSmallGroups"/>).
        /// </summary>
        [JsonProperty("withheldItems", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int WithheldItems { get; set; }

        /// <summary>
        /// True when a reader without See PII is given none of the chart's period figures - its bars, or its
        /// <see cref="Coverage"/> - because one to four people are behind the whole of them (#844). Sent only when true.
        /// </summary>
        [JsonProperty("periodWithheld", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool PeriodWithheld { get; set; }

        /// <summary>
        /// True when the figures were withheld from a reader without See PII because the people behind them could not be
        /// counted this time, not because they are few. Sent only when true.
        /// </summary>
        [JsonProperty("peopleUnchecked", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool PeopleUnchecked { get; set; }

        /// <summary>
        /// What the chart's bars, points and cells are, which decides how they are rounded for a reader without See PII
        /// (<see cref="PeriodRounding"/>).
        /// </summary>
        FigureKind IRoundedByContent.FigureKind =>
            ValueSuffix == "%" ? FigureKind.Percentage
            : Key == "copilot-sentiment" ? FigureKind.Fraction
            : LabelsOfPeople.Contains(ValueLabel) ? FigureKind.People
            : FigureKind.Count;

        private static readonly HashSet<string> LabelsOfPeople =
            new HashSet<string>(StringComparer.Ordinal) { "People", "Users", "Active users", "Visitors" };

        /// <summary>How <see cref="WithoutSmallGroups"/> knows the people behind each week of <see cref="Series"/>.</summary>
        internal ReportWeekPeople WeekPeople { get; set; }

        /// <summary>
        /// The area also gives the total the weeks add up to, so a single withheld week would be that total less the weeks
        /// shown: another week is then withheld with it.
        /// </summary>
        internal bool WeeksAddUpToAShownTotal { get; set; }

        /// <summary>
        /// The bars, or the <see cref="Coverage"/>, describe everyone in the period together, and are withheld when
        /// <see cref="PeriodPeople"/> is small or unknown.
        /// </summary>
        internal bool FlooredOnPeriodPeople { get; set; }

        /// <summary>The distinct people behind the whole period; null when they could not be counted. Internal, so never sent.</summary>
        internal int? PeriodPeople { get; set; }

        /// <summary>
        /// For a chart of the most-used N (the top Copilot agents), the bars that rank just below its
        /// <see cref="Categories"/>, each used by at least the minimum number of people: a reader without See PII is shown
        /// them in place of the bars left out, so their chart is the top N of what they may see. Empty when nothing ranks
        /// below; null for any other chart. Internal, so never sent.
        /// </summary>
        internal List<ReportCategory> CategoriesBelowTheTop { get; set; }

        /// <summary>The lines that rank just below <see cref="Series"/>, as <see cref="CategoriesBelowTheTop"/> for bars.</summary>
        internal List<ReportSeries> SeriesBelowTheTop { get; set; }

        /// <summary>
        /// This chart for a reader who does not hold the portal's See PII permission, when it counts the people behind its
        /// parts (#844): a bar, word or line fewer than <paramref name="minimumPeople"/> people are behind is left out; a
        /// matrix column of fewer people is left out, and a cell of one to four people withheld. A week one to four people are
        /// behind is withheld (<see cref="WeekPeople"/>), and so are the period's figures when the whole period is that few
        /// (<see cref="FlooredOnPeriodPeople"/>). A chart that counts nobody is returned as it is. A copy: areas are cached
        /// and shared between readers.
        /// </summary>
        /// <remarks>
        /// A chart of the most-used N (<see cref="CategoriesBelowTheTop"/> or <see cref="SeriesBelowTheTop"/> set) becomes
        /// the top N of the parts this reader may see, and says neither how many were left out nor whether any were: a count
        /// that changes with N would tell where a left-out part ranks, between the totals of two that are shown, and one
        /// that changes with a name filter would say whether a small part by that name exists. So it is floored even when
        /// it is empty, and reads the same whether the parts left out are none or many.
        /// </remarks>
        internal ReportChart WithoutSmallGroups(int minimumPeople) =>
            WithoutSmallParts(minimumPeople).WithoutSmallWeeks(minimumPeople).WithoutSmallPeriod(minimumPeople);

        private ReportChart WithoutSmallParts(int minimumPeople)
        {
            if (Matrix != null && Matrix.ColumnPeople == null)
            {
                if (!Matrix.Cells.Any(cell => IsSmall(cell.Value, minimumPeople))) return this;

                var grid = (ReportChart)MemberwiseClone();
                grid.Matrix = Matrix.Copy();
                grid.Matrix.Cells = WithoutSmallCells(Matrix.Cells, minimumPeople);
                grid.MinimumGroupSize = minimumPeople;
                return grid;
            }

            if (Matrix != null)
            {
                var columns = Matrix.Columns
                    .Where(c => Matrix.ColumnPeople.TryGetValue(c, out var people) && people >= minimumPeople)
                    .ToList();
                var shown = new HashSet<string>(columns, StringComparer.Ordinal);
                var matrix = Matrix.Copy();
                matrix.Columns = columns;
                matrix.Cells = WithoutSmallCells(Matrix.Cells.Where(cell => shown.Contains(cell.Column)), minimumPeople);

                var copy = (ReportChart)MemberwiseClone();
                copy.Matrix = matrix;
                copy.MinimumGroupSize = minimumPeople;
                copy.WithheldItems = Matrix.Columns.Count - columns.Count;
                return copy;
            }

            var rankedTop = CategoriesBelowTheTop != null || SeriesBelowTheTop != null;
            var categories = Categories?.Concat(CategoriesBelowTheTop ?? Enumerable.Empty<ReportCategory>()).ToList();
            var series = Series?.Concat(SeriesBelowTheTop ?? Enumerable.Empty<ReportSeries>()).ToList();
            var categoriesCountPeople = categories != null && (rankedTop || categories.Any(c => c.People.HasValue));
            var seriesCountPeople = series != null && (rankedTop || series.Any(s => s.People.HasValue));
            if (!categoriesCountPeople && !seriesCountPeople) return this;

            var trimmed = (ReportChart)MemberwiseClone();
            var leftOut = 0;
            if (categoriesCountPeople)
            {
                // A bar of nothing with nobody behind it is a true zero, and stays.
                bool Shown(ReportCategory c) => (c.People ?? 0) >= minimumPeople || (c.People == 0 && c.Value == 0);
                trimmed.Categories = categories.Where(Shown).ToList();
                leftOut += Categories.Count(c => !Shown(c));
                if (ShowShare && leftOut > 0)
                {
                    // The bars split the people between them, so one left out would be everyone less the bars shown,
                    // and a share worked out from the bars that are left would be of the wrong total.
                    var people = categories.Select(c => new[] { c.People ?? 0 }).ToList();
                    var withheld = categories.Select(c => !Shown(c)).ToArray();
                    SmallPopulations.WithholdComplements(people, withheld, minimumPeople);
                    trimmed.Categories = categories.Where((c, i) => !withheld[i]).ToList();
                    leftOut = withheld.Count(w => w);
                    trimmed.ShowShare = false;
                }
            }

            if (seriesCountPeople)
            {
                trimmed.Series = series.Where(s => (s.People ?? 0) >= minimumPeople).ToList();
                leftOut += Series.Count(s => (s.People ?? 0) < minimumPeople);
            }

            trimmed.CategoriesBelowTheTop = null;
            trimmed.SeriesBelowTheTop = null;
            trimmed.MinimumGroupSize = minimumPeople;
            trimmed.WithheldItems = rankedTop ? 0 : leftOut;
            return trimmed;
        }

        private static bool IsSmall(double? people, int minimumPeople) => people > 0 && people < minimumPeople;

        private static List<ReportMatrixCell> WithoutSmallCells(IEnumerable<ReportMatrixCell> cells, int minimumPeople) => cells
            .Select(cell => IsSmall(cell.Value, minimumPeople)
                ? new ReportMatrixCell { Row = cell.Row, Column = cell.Column, Value = null, Withheld = true }
                : cell)
            .ToList();

        /// <summary>
        /// The weekly lines without the weeks one to four people are behind. A week nothing happened in, or whose activity
        /// belongs to nobody the import could identify, is shown; a week whose people could not be counted is not.
        /// </summary>
        private ReportChart WithoutSmallWeeks(int minimumPeople)
        {
            if (WeekPeople == ReportWeekPeople.NotCounted || Series == null) return this;

            var anyWithheld = false;
            var anyUnchecked = false;
            var series = Series.Select(line =>
            {
                var people = line.Points.Select(p => !p.Value.HasValue ? 0
                    : WeekPeople == ReportWeekPeople.IsTheValue ? (int)Math.Ceiling(p.Value.Value)
                    : p.People ?? 0).ToList();
                var uncounted = line.Points
                    .Select(p => WeekPeople == ReportWeekPeople.Counted && p.Value.HasValue && !p.People.HasValue).ToList();
                var withheld = people.Select((count, i) => uncounted[i] || SmallPopulations.IsSmall(count, minimumPeople)).ToArray();
                anyUnchecked |= uncounted.Contains(true);
                if (WeeksAddUpToAShownTotal) SmallPopulations.WithholdOverlappingComplement(people, withheld, minimumPeople);
                if (!withheld.Any(w => w)) return line;

                anyWithheld = true;
                return new ReportSeries
                {
                    Name = line.Name,
                    People = line.People,
                    Points = line.Points
                        .Select((p, i) => withheld[i] ? new ReportTimePoint { WeekStart = p.WeekStart, Withheld = true } : p)
                        .ToList(),
                };
            }).ToList();
            if (!anyWithheld) return this;

            var copy = (ReportChart)MemberwiseClone();
            copy.Series = series;
            copy.PeopleUnchecked = anyUnchecked;
            copy.MinimumGroupSize = minimumPeople;
            return copy;
        }

        private ReportChart WithoutSmallPeriod(int minimumPeople)
        {
            var hasFigures = (Categories != null && Categories.Count > 0) || (Coverage != null && Coverage.Total > 0);
            if (!FlooredOnPeriodPeople || !hasFigures
                || (PeriodPeople.HasValue && !SmallPopulations.IsSmall(PeriodPeople.Value, minimumPeople))) return this;

            var copy = (ReportChart)MemberwiseClone();
            copy.Categories = Categories == null ? null : new List<ReportCategory>();
            copy.Coverage = null;
            copy.PeriodWithheld = true;
            copy.PeopleUnchecked = PeopleUnchecked || !PeriodPeople.HasValue;
            copy.MinimumGroupSize = minimumPeople;
            return copy;
        }

        internal ReportChart WithoutRevealingMatrixGroups(int minimumPeople, ReportChart department, ReportChart domain)
        {
            if (Categories == null) return this;

            var copy = (ReportChart)MemberwiseClone();
            // Only repeat totals that the reader already has in each breakdown. A remainder could
            // include suppressed cells or columns beyond the cap, and the queries can disagree.
            copy.Categories = Categories.Where(app => app.Value >= minimumPeople
                && MatrixPublishesTotal(department, app)
                && MatrixPublishesTotal(domain, app)).ToList();
            copy.MinimumGroupSize = minimumPeople;
            copy.WithheldItems = 0;
            return copy;
        }

        private static bool MatrixPublishesTotal(ReportChart breakdown, ReportCategory app)
        {
            var matrix = breakdown?.Matrix;
            if (matrix == null || breakdown.Error != null || !breakdown.MinimumGroupSize.HasValue
                || !matrix.Rows.Contains(app.Label)) return false;

            var shown = 0d;
            foreach (var cell in matrix.Cells.Where(c => c.Row == app.Label))
            {
                if (cell.Withheld || !cell.Value.HasValue) return false;
                shown += cell.Value.Value;
            }
            return shown == app.Value;
        }
    }

    /// <summary>How many of a period's records carry the score a chart averages (<see cref="ReportChart.Coverage"/>).</summary>
    /// <remarks>
    /// Counts of records, not of people: a reader is told how much of the period the line stands for. Records without a
    /// score are left out of the chart's mean, so a line drawn from a few scored prompts must not read as the whole picture.
    /// </remarks>
    public class ReportChartCoverage
    {
        /// <summary>Records in the period that have a score and so are in the chart's mean.</summary>
        [JsonProperty("scored")]
        public long Scored { get; set; }

        /// <summary>All records in the period the score could apply to, scored or not.</summary>
        [JsonProperty("total")]
        public long Total { get; set; }
    }

    /// <summary>The set of charts for one report area over the requested window.</summary>
    public class ReportAreaData : IPeriodRounded
    {
        /// <summary>The area key, e.g. "copilot".</summary>
        [JsonProperty("area")]
        public string Area { get; set; }

        /// <summary>The window in months these charts cover.</summary>
        [JsonProperty("months")]
        [RoundedAs(FigureKind.Exact)]
        public int Months { get; set; }

        /// <summary>The (Monday) start of the earliest week charted.</summary>
        [JsonProperty("fromWeek")]
        [RoundedAs(FigureKind.Exact)]
        public DateTime FromWeek { get; set; }

        [JsonProperty("charts")]
        public List<ReportChart> Charts { get; set; } = new List<ReportChart>();

        /// <summary>
        /// True when, for a reader without See PII, the figures are rounded because the period is not the default one
        /// (<see cref="PeriodRounding"/>). Sent only when true.
        /// </summary>
        [JsonProperty("rounded", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool Rounded { get; set; }

        /// <summary>
        /// Whether the app has a usable Azure AI Language (cognitive) configuration.
        /// <para>
        /// Only meaningful for the "copilot" area. The three prompt-insight charts (key phrases,
        /// prompt sentiment, prompt language) are built from cognitive enrichment, so without a
        /// configuration they are omitted rather than shown permanently empty. Sending the flag lets
        /// the UI say *why* they are missing instead of leaving the admin to wonder - issue #312.
        /// </para>
        /// </summary>
        [JsonProperty("cognitiveConfigured")]
        public bool CognitiveConfigured { get; set; }

        /// <summary>Permission, not the presence or size of any phrase or language group, withheld both charts.</summary>
        [JsonProperty("promptBreakdownsWithheld", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool PromptBreakdownsWithheld { get; set; }

        /// <summary>
        /// This area for a reader who does not hold the portal's See PII permission (#844): every chart that counts the
        /// people behind its parts held to <paramref name="minimumPeople"/> (see <see cref="ReportChart.WithoutSmallGroups"/>).
        /// A copy: the area is cached and shared between readers, so the instance itself is never edited for one of them.
        /// </summary>
        internal ReportAreaData WithoutSmallGroups(int minimumPeople)
        {
            var copy = (ReportAreaData)MemberwiseClone();
            copy.Charts = (Charts ?? new List<ReportChart>()).Select(c => c?.WithoutSmallGroups(minimumPeople)).ToList();
            if (Area == "office-apps")
            {
                var popularity = copy.Charts.FindIndex(c => c?.Key == "office-apps-popularity");
                if (popularity >= 0)
                {
                    copy.Charts[popularity] = copy.Charts[popularity].WithoutRevealingMatrixGroups(minimumPeople,
                        copy.Charts.Find(c => c?.Key == "office-apps-by-department"),
                        copy.Charts.Find(c => c?.Key == "office-apps-by-domain"));
                }
            }
            return copy;
        }
    }
}
