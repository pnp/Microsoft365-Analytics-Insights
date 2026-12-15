using Common.Entities.Localisation;
using Common.Entities.UserFilters;
using Common.Entities.Xlsx;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Common.Entities.LicenceActivity
{
    public enum LicenceActivityTab { Licences, People, ByDemographic }

    public static class LicenceActivityWorkbook
    {
        public static bool TryParseTab(string token, out LicenceActivityTab tab)
        {
            switch (token)
            {
                case "licences": tab = LicenceActivityTab.Licences; return true;
                case "people": tab = LicenceActivityTab.People; return true;
                case "byDemographic": tab = LicenceActivityTab.ByDemographic; return true;
                default: tab = default; return false;
            }
        }

        public static byte[] Build(LicenceActivityOverview overview, LicenceActivityTab tab, PortalLanguage language,
            LicenceActivityView view = null, LicenceActivityUsers users = null,
            GlobalFilterEcho globalFilter = null, bool globalFilterBypassed = false)
        {
            if (overview == null) throw new ArgumentNullException(nameof(overview));
            if (tab == LicenceActivityTab.People)
            {
                if (overview.Query.MinimumGroupSize.HasValue || users == null || users.OverviewId != overview.SnapshotId
                    || users.MostActive.Count > users.Query.Top || users.LeastActive.Count > users.Query.Top
                    || users.Users.Count > users.Query.PageSize || users.Query.Top > LicenceActivityQuery.MaximumRows
                    || users.Query.PageSize > LicenceActivityQuery.MaximumRows)
                    throw new ArgumentException("The people export requires a matching, bounded people snapshot.", nameof(users));
            }
            else if (users != null) throw new ArgumentException("People are only exported from the People tab.", nameof(users));
            if (tab == LicenceActivityTab.Licences && !overview.Suppressed)
            {
                if (view == null || view.OverviewId != overview.SnapshotId || view.Language != language
                    || view.VisibleLicenceIds.Count > LicenceActivityView.MaximumComparisonRows)
                    throw new ArgumentException("The licences export requires a matching, bounded view snapshot.", nameof(view));
            }
            else if (view != null) throw new ArgumentException("A comparison view is only used for the Licences tab.", nameof(view));

            using (var book = new XlsxWriter())
            {
                var export = new Report(book, overview, language);
                export.Summary(tab, globalFilter, globalFilterBypassed);
                export.Coverage();
                if (!overview.Suppressed)
                {
                    switch (tab)
                    {
                        case LicenceActivityTab.Licences: export.Licences(view); break;
                        case LicenceActivityTab.People: export.People(users); break;
                        case LicenceActivityTab.ByDemographic: export.Demographics(); break;
                        default: throw new ArgumentOutOfRangeException(nameof(tab));
                    }
                }
                return book.ToArray();
            }
        }

        private sealed class Report
        {
            private static readonly string[] DistributionHeaders =
            {
                "common.service", "workbook.activeShare", "band.high", "band.moderate", "band.low", "band.zero",
                "workbook.peopleNotMeasured", "common.data", "workbook.reason"
            };
            private static readonly string[] LicenceHeaders =
            {
                "common.licence", "workbook.licenceCode", "common.peopleAssigned", "compare.adoptionScore", "workbook.scoreReason"
            };

            private readonly XlsxWriter _book;
            private readonly LicenceActivityOverview _overview;
            private readonly PortalCatalog _text;
            private XlsxSheet _summary;

            internal Report(XlsxWriter book, LicenceActivityOverview overview, PortalLanguage language)
            {
                _book = book;
                _overview = overview;
                _text = PortalCatalog.For("licenceActivity", language);
            }

            internal void Summary(LicenceActivityTab tab, GlobalFilterEcho globalFilter, bool globalFilterBypassed)
            {
                _summary = _book.AddSheet(T("workbook.summary")).SetColumnWidths(36, 46, 90);
                _summary.AddTitle(T("page.title"));
                _summary.AddHeaderRow(T("workbook.property"), T("workbook.value"), T("workbook.reason"));
                Property("workbook.tab", T(tab == LicenceActivityTab.People ? "page.tabPeople"
                    : tab == LicenceActivityTab.ByDemographic ? "page.tabByDemographic" : "page.tabLicences"));
                Property("workbook.prepared", Timestamp(_overview.GeneratedUtc), T("workbook.snapshot"));
                Property("workbook.from", IsoDate(_overview.Query.From));
                Property("workbook.to", IsoDate(_overview.Query.To), T("workbook.inclusive"));
                Property("common.department", FilterValue(_overview.Query.DepartmentId, _overview.Departments, "page.allDepartments"));
                Property("common.country", FilterValue(_overview.Query.CountryId, _overview.Countries, "page.allCountries"));
                if (globalFilter != null || _overview.Query.PeopleScopeKey != null || globalFilterBypassed)
                {
                    var filterText = PortalCatalog.For("globalFilter", _text.Language);
                    // Do not put the filter's directory counts (or a count of redacted sign-in names) into this workbook.
                    var safeDescription = globalFilter?.Clauses.Any(c => c.HiddenValues > 0 || c.ViewerValueHidden) != true
                        ? FilterWording.Describe(globalFilter, _text.Language) : null;
                    _summary.AddRow(filterText.Text("globalFilter.print.heading"), XlsxCell.Wrapped(safeDescription),
                        XlsxCell.Wrapped(globalFilterBypassed ? filterText.Text("globalFilter.print.bypassed") : T("workbook.globalApplied")));
                }
                if (_overview.Query.MinimumGroupSize.HasValue)
                    Property("workbook.minimumGroup", _overview.Query.MinimumGroupSize, T("withheld.privacy"));
                if (_overview.Suppressed)
                    Property("overview.peopleWithLicence", null, T("suppressed.body"));
                Property("workbook.notes", null, T("note.assignmentCaveat"));
                Property("workbook.notes", null, T("note.interpretationCaveat"));
                Property("workbook.notes", null, T("note.activityMethod"));
                var importWarning = T("note.usageReportsGroupFiltered");
                if (_overview.Messages.Contains(PortalCatalog.For("licenceActivity", PortalLanguage.English)
                    .Text("licenceActivity.note.usageReportsGroupFiltered")))
                    Property("workbook.notes", null, importWarning);
            }

            internal void Coverage()
            {
                var headers = new[]
                {
                    "common.service", "common.data", "workbook.source", "workbook.measure", "workbook.granularity",
                    "workbook.from", "workbook.to", "workbook.lastImported", "workbook.lagDays", "workbook.reportDays",
                    "workbook.sampleCount", "workbook.expectedSamples", "workbook.unmatched", "workbook.sampleDates", "workbook.reason"
                };
                WriteTable("workbook.coverage", headers, sheet =>
                {
                    foreach (var source in _overview.Coverage)
                    {
                        var reason = CoverageReason(source);
                        if (source.UnmatchedUsersWithheld)
                            reason = reason + " " + T("workbook.unmatchedWithheld");
                        // The importer can count unmatched identities even when no activity samples can be used.
                        var unmatched = source.UnmatchedUsers > 0 || source.ObservedSamples > 0 ? source.UnmatchedUsers : null;
                        sheet.AddRow(Workload(source.Workload), Status(source.Status),
                            Lookup("source.", source.Source, source.Source), Lookup("measure.", source.MeasureKey, source.Measure),
                            Lookup("granularity.", source.Granularity, source.Granularity),
                            Date(source.EffectiveFromUtc), Date(source.EffectiveToUtc), Date(source.LatestImportUtc),
                            source.EffectiveToUtc.HasValue ? (int?)source.LagDays : null,
                            source.ReportPeriodDays, source.ExpectedSamples > 0 ? (int?)source.ObservedSamples : null,
                            source.ExpectedSamples > 0 ? (int?)source.ExpectedSamples : null,
                            unmatched,
                            string.Join(", ", source.SnapshotDates.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))),
                            XlsxCell.Wrapped(reason));
                    }
                }, _overview.Coverage.Count == 0 ? T("coverage.noSourceInfo") : null);
            }

            internal void Licences(LicenceActivityView view)
            {
                var all = _overview.AllLicences;
                var baselineName = T("scope.allLicensedUsers");
                Property("overview.peopleWithLicence", _overview.DistinctAssignedUsers, T("overview.countingEachPersonOnce"));
                var assignmentsWithheld = _overview.Licences.Any(s => !s.AssignedUsers.HasValue);
                Property("overview.licencesHeld", assignmentsWithheld ? (int?)null : _overview.Licences.Count(s => s.AssignedUsers > 0),
                    assignmentsWithheld ? T("withheld.privacy") : null);
                if (all != null)
                    Property("compare.adoptionScore", all.AdoptionScore, ScoreReason(all.AdoptionScore, all.AdoptionScoreWithheld));
                Property("common.search", view.Search);
                Property("workbook.hideUnassigned", view.HideUnassigned);
                Property("workbook.sort", ComparisonSort(view.Sort),
                    T(view.Direction == "asc" ? "workbook.ascending" : "workbook.descending"));
                Property("workbook.notes", null, T("workbook.comparisonGrain"));
                if (view.Truncated)
                    Property("workbook.rowLimit", LicenceActivityView.MaximumComparisonRows, T("compare.capped"));
                var byId = _overview.Licences.ToDictionary(s => s.LicenceTypeId);
                var selected = view.LicenceTypeId.HasValue ? byId[view.LicenceTypeId.Value] : null;
                var comparison = view.CompareWithId.HasValue ? byId[view.CompareWithId.Value] : null;
                Property("workbook.selectedLicence", selected == null ? baselineName : Name(selected));
                if (selected != null) Property("compare.compareWith", comparison == null ? baselineName : Name(comparison));

                WriteTable("page.tabLicences", LicenceHeaders.Concat(DistributionHeaders).ToArray(), sheet =>
                {
                    if (all != null && _overview.Licences.Count != 0)
                        WriteLicence(sheet, baselineName, null, all.AssignedUsers, all.AdoptionScore, all.AdoptionScoreWithheld, all.Workloads);
                    foreach (var id in view.VisibleLicenceIds)
                    {
                        var sku = byId[id];
                        WriteLicence(sheet, Name(sku), sku.SkuId, sku.AssignedUsers, sku.AdoptionScore, sku.AdoptionScoreWithheld,
                            sku.Workloads, WithheldReason(sku, false));
                    }
                }, view.VisibleLicenceIds.Count == 0 ? T("workbook.noMatchingLicences") : null);

                var detailHeaders = LicenceHeaders.Concat(DistributionHeaders).Concat(new[]
                {
                    "workbook.population", "workbook.rank", "workbook.rankOutOf", "workbook.pointsDifference"
                }).ToArray();
                WriteTable("workbook.serviceDetail", detailHeaders, sheet =>
                {
                    if (selected == null)
                    {
                        if (all != null) WriteLicence(sheet, baselineName, null, all.AssignedUsers, all.AdoptionScore, all.AdoptionScoreWithheld,
                            all.Workloads, detail: T("workbook.selected"));
                        return;
                    }
                    var compareDistributions = comparison == null ? all?.Workloads : comparison.Workloads;
                    WriteLicence(sheet, Name(selected), selected.SkuId, selected.AssignedUsers, selected.AdoptionScore,
                        selected.AdoptionScoreWithheld, selected.Workloads, WithheldReason(selected, true), T("workbook.selected"), view.WorkloadRanks,
                        compareDistributions);
                    if (!selected.Withheld && compareDistributions?.Count > 0)
                        WriteLicence(sheet, comparison == null ? baselineName : Name(comparison), comparison?.SkuId,
                            null, null, false, compareDistributions.Where(d =>
                                selected.Workloads.Any(s => s.Workload == d.Workload && !s.Withheld)).ToList(),
                            detail: T("workbook.comparison"), includeScore: false);
                    if (view.ScoreRank.HasValue)
                    {
                        Property("workbook.scoreRank", view.ScoreRank);
                        Property("workbook.rankOutOf", view.ScoreRankOf);
                    }
                });
            }

            internal void Demographics()
            {
                if (_overview.DemographicsTruncated) Property("workbook.rowLimit", null, T("note.demographicsCapped"));
                WriteGroups("page.byDepartment", "common.department", _overview.Departments, _overview.OtherDepartments);
                WriteGroups("page.byCountry", "common.country", _overview.Countries, _overview.OtherCountries);
            }

            internal void People(LicenceActivityUsers users)
            {
                var query = users.Query;
                var licence = _overview.Licences.FirstOrDefault(s => s.LicenceTypeId == query.LicenceTypeId);
                var rankedWorkload = Workload(query.Workload);
                Property("workbook.selectedLicence", licence == null ? T("scope.allLicensedUsers") : Name(licence));
                Property("common.peopleAssigned", licence == null ? _overview.DistinctAssignedUsers : licence.AssignedUsers);
                Property("workbook.peoplePrepared", Timestamp(users.GeneratedUtc), T("workbook.peopleScope"));
                Property("common.service", rankedWorkload);
                Property("workbook.listLimit", query.Top);
                Property("workbook.page", query.Page);
                Property("workbook.pageSize", query.PageSize);
                Property("workbook.matchingPeople", users.TotalUsers);
                Property("common.search", query.Search);
                Property("workbook.sort", PeopleSort(query.Sort, query.Direction));
                Property("workbook.notes", null, T("note.rankingMethod"));
                var coverage = _overview.Coverage.FirstOrDefault(c => c.Workload == query.Workload);
                var rankEmpty = coverage != null && coverage.Status != LicenceActivitySql.Available
                    ? T("users.rankUnavailableIncomplete", ("workload", rankedWorkload)) : T("users.rankUnavailableEmpty");
                WritePeople("users.mostActive", users.MostActive, rankEmpty, query.Workload, true);
                WritePeople("users.leastActive", users.LeastActive, rankEmpty, query.Workload, true);
                WritePeople("workbook.peoplePage", users.Users, T(string.IsNullOrEmpty(query.Search)
                    ? "users.nobodyToShow" : "users.noSearchMatches"), query.Workload, false);
            }

            private void WriteGroups(string sheetName, string groupLabel, List<LicenceActivityDemographic> groups, int otherGroups)
            {
                var headers = new[] { groupLabel, "common.peopleAssigned" }.Concat(DistributionHeaders).ToArray();
                WriteTable(sheetName, headers, sheet =>
                {
                    foreach (var group in groups)
                    {
                        var name = group.Other
                            ? T(otherGroups == 1 ? "demographics.otherRow.one" : "demographics.otherRow.other", ("count", FormatCount(otherGroups)))
                            : group.Id == 0 ? T("demographics.unknownBucket") : group.Name;
                        var prefix = new object[] { name, group.Withheld ? null : group.AssignedUsers };
                        if (group.Withheld)
                        {
                            sheet.AddRow(prefix.Concat(Distribution(null, T("withheld.privacy"))).ToArray());
                            continue;
                        }
                        foreach (var d in group.Workloads) sheet.AddRow(prefix.Concat(Distribution(d)).ToArray());
                    }
                }, groups.Count == 0 ? T("page.noDemographicBreakdown") : null);
            }

            private void WriteLicence(XlsxSheet sheet, string name, string code, int? assigned, double? score,
                bool scoreWithheld, List<LicenceActivityDistribution> distributions, string withheldReason = null, string detail = null,
                Dictionary<string, LicenceActivityRank> ranks = null, List<LicenceActivityDistribution> comparison = null, bool includeScore = true)
            {
                var prefix = new object[] { name, code, withheldReason == null ? assigned : null,
                    withheldReason == null && !scoreWithheld ? score : null,
                    includeScore ? withheldReason ?? ScoreReason(score, scoreWithheld) : null };
                if (distributions.Count == 0 || withheldReason != null)
                {
                    var row = prefix.Concat(Distribution(null, withheldReason));
                    if (detail != null) row = row.Concat(new[] { detail });
                    sheet.AddRow(row.ToArray());
                    return;
                }
                foreach (var d in distributions)
                {
                    var row = prefix.Concat(Distribution(d));
                    if (detail != null)
                    {
                        LicenceActivityRank rank = null;
                        ranks?.TryGetValue(d.Workload, out rank);
                        var other = comparison?.FirstOrDefault(c => c.Workload == d.Workload);
                        row = row.Concat(new object[] { detail, other == null ? null : rank?.Rank, other == null ? null : rank?.Of,
                            LicenceActivityView.ActiveRate(d) - LicenceActivityView.ActiveRate(other) });
                    }
                    sheet.AddRow(row.ToArray());
                }
            }

            private void WritePeople(string sheetName, List<LicenceActivityUser> users, string empty, string workload, bool ranked)
            {
                var headers = new[]
                {
                    "workbook.rank", "workbook.signIn", "common.department", "workbook.account", "common.service", "common.data",
                    "common.activity", "workbook.source", "workbook.measure", "workbook.activeSamples", "workbook.sampleCount",
                    "workbook.expectedSamples", "users.averageActions", "workbook.lastActive", "workbook.activeFrequency", "workbook.reason"
                };
                WriteTable(sheetName, headers, sheet =>
                {
                    for (var i = 0; i < users.Count; i++)
                    {
                        var user = users[i];
                        foreach (var e in user.Workloads.OrderByDescending(evidence => evidence.Workload == workload))
                        {
                            var bandKnown = !string.IsNullOrEmpty(e.Band) && e.Band != "unknown";
                            var activeSamples = (bandKnown && e.ObservedSamples > 0) || e.ActiveSamples > 0 ? (int?)e.ActiveSamples : null;
                            sheet.AddRow(ranked ? (int?)(i + 1) : null, user.UserPrincipalName, user.Department,
                                user.AccountEnabled == false ? T("users.accountDisabled") : null,
                                Workload(e.Workload), Status(e.Status), bandKnown ? Lookup("band.", e.Band, e.Band) : null,
                                Lookup("source.", e.Source, e.Source), Lookup("measure.", e.MeasureKey, e.Measure),
                                activeSamples,
                                e.ObservedSamples, e.ExpectedSamples > 0 ? (int?)e.ExpectedSamples : null,
                                bandKnown || e.AverageActions > 0 ? e.AverageActions : null, Date(e.LastActivityUtc),
                                e.Workload == workload && e.ObservedSamples > 0 && activeSamples.HasValue
                                    ? (object)XlsxCell.Percent((double)activeSamples.Value / e.ObservedSamples) : null,
                                XlsxCell.Wrapped(StatusReason(e.Status)));
                        }
                    }
                }, users.Count == 0 ? empty : null);
            }

            private object[] Distribution(LicenceActivityDistribution d, string withheldReason = null)
            {
                if (d?.Withheld == true || withheldReason != null)
                    return new object[] { Workload(d?.Workload), null, null, null, null, null, null,
                        T("withheld.label"), XlsxCell.Wrapped(withheldReason ?? T("withheld.privacy")) };
                var coverage = _overview.Coverage.FirstOrDefault(c => c.Workload == d?.Workload);
                var rate = LicenceActivityView.ActiveRate(d);
                var status = coverage == null ? T("common.notMeasured") : Status(coverage.Status);
                var reason = coverage == null ? T("common.notMeasured") : CoverageReason(coverage);
                if (coverage?.Status == LicenceActivitySql.Available)
                {
                    if (d?.Unknown > 0) reason = T("workbook.unmeasuredHolders");
                    else if (!rate.HasValue) reason = T("common.notMeasured");
                }
                return new object[] { Workload(d?.Workload), rate.HasValue ? (object)XlsxCell.Percent(rate.Value / 100d) : null,
                    d?.High, d?.Moderate, d?.Low, d?.Zero, d?.Unknown, status, XlsxCell.Wrapped(reason) };
            }

            private object FilterValue(int? id, IEnumerable<LicenceActivityDemographic> rows, string allLabel)
            {
                if (!id.HasValue) return T(allLabel);
                if (id == 0) return T("demographics.unknownBucket");
                return (object)rows.FirstOrDefault(r => r.Id == id && !r.Other)?.Name ?? id.Value;
            }

            private string Name(LicenceActivitySku sku) => LicenceActivityView.NameOf(sku, _text);

            private string ComparisonSort(string sort) => sort == "name" ? T("common.licence") : sort == "people"
                ? T("common.peopleAssigned") : sort == "score" ? T("compare.adoptionScore") : Workload(sort);

            private string PeopleSort(string sort, string direction)
            {
                var descending = direction == "desc";
                switch (sort)
                {
                    case "activity": return T(descending ? "users.sort.mostActive" : "users.sort.leastActive");
                    case "lastActivity": return T(descending ? "users.sort.mostRecentlyActive" : "users.sort.longestSinceActive");
                    default: return T(descending ? "users.sort.upnDesc" : "users.sort.upnAsc");
                }
            }

            private string ScoreReason(double? score, bool withheld) => withheld ? T("withheld.score")
                : score.HasValue ? null : T("common.notMeasured");
            private string WithheldReason(LicenceActivitySku licence, bool detail)
            {
                if (!licence.Withheld) return null;
                var minimum = _overview.Query.MinimumGroupSize;
                if (!minimum.HasValue) return T("withheld.privacy");
                var count = ("count", FormatCount(minimum.Value));
                switch (licence.WithheldReason)
                {
                    case LicenceActivityWithheldReasons.FewHolders: return T(detail ? "withheld.detail" : "withheld.cell", count);
                    case LicenceActivityWithheldReasons.RevealsFewPeople:
                        return T(detail ? "withheld.revealsFewPeople.detail" : "withheld.revealsFewPeople.cell", count);
                    default: return T("withheld.privacy");
                }
            }
            private string Workload(string workload) => LicenceActivityRules.WorkloadLabel(workload);
            private string Status(string status) => Lookup("status.", (status ?? "unknown") + ".label", status);
            private string StatusReason(string status) => Lookup("status.", (status ?? "unknown") + ".explanation");
            private string CoverageReason(LicenceActivityCoverage source) =>
                Lookup("coverageMessage.", source.MessageKey, source.Message ?? StatusReason(source.Status));
            private string FormatCount(int count) => count.ToString("0", _text.Culture);
            // Excel's calendar starts in 1900 and includes a fictitious leap day. Keep early dates as ISO text.
            private static object Date(DateTime? value) => !value.HasValue ? null
                : value.Value < new DateTime(1900, 3, 1)
                    ? (object)value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : value.Value.Date;
            private static object IsoDate(string value) => Date(DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture));
            private static string Timestamp(DateTime date) => date.ToString("O", CultureInfo.InvariantCulture);
            private string T(string key, params (string Name, string Value)[] values) => _text.Text("licenceActivity." + key, values);
            private string Lookup(string prefix, string key, string fallback = null) =>
                !string.IsNullOrEmpty(key) && _text.Has("licenceActivity." + prefix + key) ? T(prefix + key) : fallback;

            private void Property(string key, object value, string reason = null) =>
                _summary.AddRow(T(key), value, XlsxCell.Wrapped(reason));

            private void WriteTable(string name, string[] headers, Action<XlsxSheet> write, string note = null)
            {
                var sheet = _book.AddSheet(T(name));
                sheet.AddHeaderRow(headers.Select(key => T(key)).ToArray());
                write(sheet);
                sheet.FreezeTopRows(1);
                sheet.AddAutoFilter(1, sheet.CurrentRow, 1, headers.Length);
                if (note != null) Property("workbook.notes", T(name), note);
            }
        }
    }
}
