using Common.Entities.Localisation;
using Common.Entities.UserFilters;
using Common.Entities.Xlsx;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Common.Entities.ActivityAnalysis
{
    public static class ActivityAnalysisWorkbook
    {
        public static byte[] Build(ActivityAnalysisReport report, ActivityAnalysisQuery query, PortalLanguage language,
            GlobalFilterEcho globalFilter = null, bool globalFilterBypassed = false)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            if (query == null) throw new ArgumentNullException(nameof(query));

            using (var book = new XlsxWriter())
            {
                var export = new Report(book, report, query, language);
                export.Summary(globalFilter, globalFilterBypassed);
                if (!report.Suppressed)
                {
                    export.Weekly();
                    export.Groups(report.ByCompany, company: true);
                    export.Groups(report.ByDepartment, company: false);
                    export.Departments();
                }
                return book.ToArray();
            }
        }

        private sealed class Report
        {
            private readonly XlsxWriter _book;
            private readonly ActivityAnalysisReport _report;
            private readonly ActivityAnalysisQuery _query;
            private readonly PortalCatalog _text;

            internal Report(XlsxWriter book, ActivityAnalysisReport report, ActivityAnalysisQuery query, PortalLanguage language)
            {
                _book = book;
                _report = report;
                _query = query;
                _text = PortalCatalog.For("activityAnalysis", language);
            }

            internal void Summary(GlobalFilterEcho globalFilter, bool globalFilterBypassed)
            {
                var sheet = _book.AddSheet(T("workbook.summary")).SetColumnWidths(32, 100);
                sheet.AddTitle(T("page.title"));
                sheet.AddHeaderRow(T("workbook.property"), T("workbook.value"));
                sheet.AddRow(T("period.from"), _report.From);
                sheet.AddRow(T("period.to"), _report.To);
                sheet.AddRow(T("workbook.generatedUtc"), _report.GeneratedUtc.ToString("u", CultureInfo.InvariantCulture));
                sheet.AddRow(T("slicer.title"), XlsxCell.Wrapped(string.Join(", ", _query.Metrics.Select(m => Label(m, withUnit: true)))));
                sheet.AddRow(T("workbook.populationPeople"), _report.PopulationPeople);
                sheet.AddRow(T("workbook.matchingPeople"), _report.MatchingPeople);
                if (!_report.Suppressed) sheet.AddRow(T("chart.activePeople"), _report.ActivePeople);
                sheet.AddRow(T("filters.people.heading"), XlsxCell.Wrapped(
                    _report.UserFilter == null ? T("workbook.noFilters") : FilterWording.Describe(_report.UserFilter, _text.Language)));
                var licences = _report.Licences.ToDictionary(l => l.Id);
                sheet.AddRow(T("filters.licences.heading"), XlsxCell.Wrapped(_query.LicenceTypeIds.Count == 0
                    ? T("workbook.noFilters")
                    : string.Join(", ", _query.LicenceTypeIds.Select(id => licences.TryGetValue(id, out var licence)
                        ? licence.Name : T("filters.licences.unknown", ("id", id.ToString(_text.Culture)))))));
                sheet.AddRow(T("filters.ranges.heading"), XlsxCell.Wrapped(_query.Ranges.Count == 0
                    ? T("workbook.noFilters") : string.Join("; ", _query.Ranges.Select(DescribeRange))));

                var global = PortalCatalog.For("globalFilter", _text.Language);
                // A redacted filter echo can carry counts of hidden names; those are not activity-report figures.
                var globalDescription = globalFilter?.Clauses.Any(c => c.HiddenValues > 0 || c.ViewerValueHidden) == true
                    ? T("workbook.globalApplied") : FilterWording.Describe(globalFilter, _text.Language);
                sheet.AddRow(global.Text("globalFilter.print.heading"), XlsxCell.Wrapped(globalFilterBypassed
                    ? global.Text("globalFilter.print.bypassed")
                    : globalFilter == null ? T("workbook.noFilters") : globalDescription));
                sheet.AddRow(T("workbook.scope"), XlsxCell.Wrapped(T("workbook.aggregateOnly")));
                sheet.AddRow(T("workbook.source"), XlsxCell.Wrapped(T("page.source")));
                if (_report.Suppressed) sheet.AddRow(T("suppressed.title"), XlsxCell.Wrapped(T("suppressed.body")));
                if (HasWithheldSums) sheet.AddRow(T("withheld.value"), XlsxCell.Wrapped(T("withheld.workbook")));
                sheet.FreezeTopRows(2);
            }

            private bool HasWithheldSums =>
                _report.Series.Any(s => s.Sum.Any(v => v == null))
                || _report.Departments.SelectMany(d => d.Values).Concat(_report.Total.Values).Any(v => v.Sum == null);

            internal void Weekly()
            {
                var headers = new List<string> { T("workbook.week") };
                foreach (var metric in _query.Metrics)
                {
                    headers.Add(Label(metric, withUnit: true) + " - " + T("matrix.sum"));
                    headers.Add(Label(metric) + " - " + T("chart.activePeople"));
                }
                var sheet = Table("workbook.weekly", "chart.timeline.title", headers.ToArray());
                var series = _report.Series.ToDictionary(s => s.Metric);
                for (var week = 0; week < _report.WeekStarts.Count; week++)
                {
                    var row = new List<object> { _report.WeekStarts[week] };
                    foreach (var metric in _query.Metrics)
                    {
                        row.Add(Sum(metric, series[metric.Key].Sum[week]));
                        row.Add(series[metric.Key].ActivePeople[week]);
                    }
                    sheet.AddRow(row.ToArray());
                }
                sheet.AddAutoFilter(2, sheet.CurrentRow, 1, headers.Count);
            }

            internal void Groups(ActivityAnalysisGroupChart groups, bool company)
            {
                var sheet = Table(company ? "workbook.companies" : "workbook.departments",
                    company ? "chart.byCompany.title" : "chart.byDepartment.title",
                    T(company ? "workbook.company" : "matrix.department"), T("chart.activePeople"));
                foreach (var group in groups.Rows)
                    sheet.AddRow(group.Other
                        ? T("chart.other", ("count", groups.OtherGroups.ToString(_text.Culture)))
                        : group.Name ?? T(company ? "group.noCompany" : "group.noDepartment"), group.ActivePeople);
                sheet.AddAutoFilter(2, sheet.CurrentRow, 1, 2);
            }

            internal void Departments()
            {
                var headers = new List<string> { T("matrix.department"), T("matrix.people") };
                foreach (var metric in _query.Metrics)
                {
                    headers.Add(Label(metric, withUnit: true) + " - " + T("matrix.sum"));
                    headers.Add(Label(metric) + " - " + T("matrix.unique"));
                }
                var sheet = Table("workbook.results", "matrix.title", headers.ToArray());
                foreach (var department in _report.Departments)
                    Department(sheet, department.Other ? T("matrix.other") : department.Name ?? T("group.noDepartment"),
                        department.People, department.Values);
                sheet.AddAutoFilter(2, sheet.CurrentRow, 1, headers.Count);
                Department(sheet, T("matrix.total"), _report.Total.People, _report.Total.Values);
            }

            private void Department(XlsxSheet sheet, string name, int people, IEnumerable<ActivityAnalysisMetricValue> values)
            {
                var byMetric = values.ToDictionary(v => v.Metric);
                var row = new List<object> { name, people };
                foreach (var metric in _query.Metrics)
                {
                    var value = byMetric[metric.Key];
                    row.Add(Sum(metric, value.Sum));
                    row.Add(value.Unique);
                }
                sheet.AddRow(row.ToArray());
            }

            private XlsxSheet Table(string nameKey, string titleKey, params string[] headers)
            {
                var sheet = _book.AddSheet(T(nameKey))
                    .SetColumnWidths(headers.Select((_, index) => index == 0 ? 36d : 24d).ToArray());
                sheet.AddTitle(T(titleKey));
                sheet.AddHeaderRow(headers);
                sheet.FreezeTopRows(2);
                return sheet;
            }

            private string DescribeRange(ActivityAnalysisRange range)
            {
                string Bound(long? value)
                {
                    if (!value.HasValue) return string.Empty;
                    var text = Convert.ToDouble(Value(range.Metric, value.Value), CultureInfo.InvariantCulture)
                        .ToString("0.###############", _text.Culture);
                    return range.Metric.Unit == ActivityAnalysisUnits.Seconds ? T("filters.summary.hours", ("value", text)) : text;
                }
                return T(range.Minimum.HasValue && range.Maximum.HasValue ? "filters.summary.between"
                    : range.Minimum.HasValue ? "filters.summary.atLeast" : "filters.summary.atMost",
                    ("metric", Label(range.Metric)), ("min", Bound(range.Minimum)), ("max", Bound(range.Maximum)));
            }

            private string Label(ActivityAnalysisMetric metric, bool withUnit = false)
            {
                var label = T("metric." + metric.Key);
                return withUnit && metric.Unit == ActivityAnalysisUnits.Seconds ? T("unit.withHours", ("metric", label)) : label;
            }

            /// <summary>A withheld sum says so: an empty cell would read as no activity.</summary>
            private object Sum(ActivityAnalysisMetric metric, long? value) =>
                value.HasValue ? Value(metric, value.Value) : T("withheld.value");

            private static object Value(ActivityAnalysisMetric metric, long value) =>
                metric.Unit == ActivityAnalysisUnits.Seconds ? (object)(value / 3600d) : value;

            private string T(string key, params (string Name, string Value)[] values) => _text.Text("activityAnalysis." + key, values);
        }
    }
}
