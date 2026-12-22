using Common.Entities.Copilot;
using Common.Entities.CopilotAdoption;
using Common.Entities.State;
using Common.Entities.Xlsx;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.Packaging;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Tests.UnitTests
{
    /// <summary>
    /// Tests for the Excel export of the Copilot adoption report.
    ///
    /// The workbook is written by hand as OpenXML rather than through a library, so "it compiles" says
    /// nothing about whether Excel will open it. These tests do what a person would otherwise have to
    /// do by hand every time: generate a real workbook from synthetic data, unzip it, and prove that
    /// every part is well-formed XML and every relationship resolves. A malformed part shows up to a
    /// customer as "Excel found unreadable content", with no clue which part is at fault.
    ///
    /// The export exists to be a point-in-time snapshot that can be compared with another taken months
    /// later, so the run metadata and the thresholds used are asserted too - a snapshot that does not
    /// record the rules it was scored by cannot honestly be diffed against anything.
    /// </summary>
    [TestClass]
    public class CopilotAdoptionWorkbookTests
    {
        private static readonly DateTime Now = new DateTime(2026, 8, 23, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// Deliberately includes Greek and an ampersand. SharePoint file names, user display names and
        /// department names routinely contain both, and either one written unescaped produces a file
        /// that Excel refuses to open.
        /// </summary>
        private const string GreekDepartment = "Καλημέρα κόσμε";
        private const string AmpersandDepartment = "Fish & Chips <Ltd>";

        #region Package validity

        [TestMethod]
        public void MeetingWorkflowSheet_UsesTheSameRedactionAsTheSummary()
        {
            var analysis = SyntheticAnalysis();
            var people = Enumerable.Range(1, 12).Select(id => new LicensedUserAdoptionRow { UserId = id }).ToArray();
            var snapshot = CopilotMeetingWorkloadTests.Window(people.Take(6).Select(person => new MeetingWorkloadRow
            {
                UserId = person.UserId, Organiser = true, HasMeetingContext = person.UserId <= 5, RecurringOrganised = 10,
            }).ToArray());
            analysis.Summary.MeetingWorkload = CopilotMeetingWorkload.Build(snapshot, people);
            var unredacted = SheetCellElements(CopilotAdoptionWorkbook.Build(analysis), "Meeting workflow");
            var redacted = SheetCellElements(CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false), "Meeting workflow");

            var countLabel = unredacted.Single(cell => cell.Value == "People with retained meeting context");
            var countCell = countLabel.Attribute("r").Value.Replace("A", "B");
            Assert.AreEqual("5", unredacted.Single(cell => cell.Attribute("r").Value == countCell).Value);
            Assert.AreEqual("Withheld", redacted.Single(cell => cell.Attribute("r").Value == countCell).Value);
            CollectionAssert.Contains(redacted.Select(cell => cell.Value).ToList(), "60");
        }

        [TestMethod]
        public void Workbook_CarriesPerSourceCoverageAndBlankUnknownScores()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.DataSources.WorkloadCoverage = UsageReportCoverageStore.Sources.Select(source => new UsageReportCoverage
            {
                Source = source, Status = source == "teams" ? "complete" : "unverified",
                FromUtc = Now.AddDays(-28), ThroughUtc = Now.AddDays(-3), ExpectedDays = 26,
                VerifiedDays = source == "teams" ? 26 : 0, Reason = source == "teams" ? null : "outcomesMissing",
            }).ToList();
            analysis.Summary.DataSources.M365UsageReportsAvailable = false;
            analysis.Opportunities.Clear();
            analysis.Opportunities.Add(CopilotAdoptionWorkloadEvidence.Apply(
                CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
                {
                    UserPrincipalName = "coverage@contoso.com", TeamsMessages = 20,
                }), analysis.Summary.DataSources.WorkloadCoverage));
            var bytes = CopilotAdoptionWorkbook.Build(analysis);
            var report = SheetCells(bytes, "Report");
            CollectionAssert.Contains(report, "teams daily import coverage");
            CollectionAssert.Contains(report, "outlook daily import coverage");
            Assert.IsTrue(report.Any(c => c.Contains("Missing values are unknown, not zero")));
            var cells = SheetCellElements(bytes, "Licence opportunities");
            var scoreColumn = Regex.Replace((string)cells.Single(c => c.Value == "Opportunity score (0-100)").Attribute("r"), "[0-9]", "");
            var dataRow = Regex.Replace((string)cells.Single(c => c.Value == "coverage@contoso.com").Attribute("r"), "[A-Z]", "");
            var scoreCell = cells.SingleOrDefault(c => (string)c.Attribute("r") == scoreColumn + dataRow);
            Assert.IsTrue(scoreCell == null || string.IsNullOrEmpty(scoreCell.Value), "Unknown is a blank spreadsheet cell, never numeric zero.");
            Assert.IsTrue(cells.Any(c => c.Value == "workloadCoverageUnverified"));
        }

        [TestMethod]
        public void Workbook_IsAValidPackageWithWellFormedParts()
        {
            var bytes = CopilotAdoptionWorkbook.Build(SyntheticAnalysis());
            Assert.IsTrue(bytes.Length > 0, "The workbook must not be empty.");

            var malformed = new List<string>();

            using (var stream = new MemoryStream(bytes))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                var names = zip.Entries.Select(e => e.FullName).ToList();

                CollectionAssert.Contains(names, "[Content_Types].xml");
                CollectionAssert.Contains(names, "_rels/.rels");
                CollectionAssert.Contains(names, "xl/workbook.xml");
                CollectionAssert.Contains(names, "xl/styles.xml");

                Assert.IsTrue(names.Any(n => n.StartsWith("xl/worksheets/", StringComparison.Ordinal)),
                    "The workbook must contain at least one worksheet part.");
                Assert.IsTrue(names.Any(n => n.StartsWith("xl/charts/", StringComparison.Ordinal)),
                    "The whole point of this export is that the charts come with it.");

                // Every worksheet references workbookViewId="0", which must resolve against a declared
                // workbook view or the document is not conformant.
                using (var reader = new StreamReader(zip.GetEntry("xl/workbook.xml").Open(), Encoding.UTF8))
                {
                    StringAssert.Contains(reader.ReadToEnd(), "<workbookView",
                        "workbook.xml must declare a workbook view for the sheets' workbookViewId to reference.");
                }

                foreach (var entry in zip.Entries)
                {
                    if (!entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                        && !entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        using (var part = entry.Open())
                        {
                            XDocument.Load(part);
                        }
                    }
                    catch (Exception ex)
                    {
                        malformed.Add($"{entry.FullName}: {ex.Message}");
                    }
                }
            }

            Assert.AreEqual(0, malformed.Count,
                "Every part must be well-formed XML, or Excel reports unreadable content: "
                + string.Join("; ", malformed));
        }

        [TestMethod]
        public void Workbook_HasNoBrokenRelationships()
        {
            // A relationship pointing at a part that is not in the package is the single most common
            // way a hand-built xlsx triggers Excel's repair prompt, and it is invisible to an XML
            // well-formedness check.
            var bytes = CopilotAdoptionWorkbook.Build(SyntheticAnalysis());
            var broken = new List<string>();

            using (var stream = new MemoryStream(bytes))
            using (var package = Package.Open(stream, FileMode.Open, FileAccess.Read))
            {
                foreach (var relationship in package.GetRelationships())
                {
                    var target = PackUriHelper.ResolvePartUri(new Uri("/", UriKind.Relative), relationship.TargetUri);
                    if (!package.PartExists(target)) broken.Add($"(root) -> {target}");
                }

                foreach (var part in package.GetParts())
                {
                    // Relationship parts cannot themselves own relationships, and asking throws.
                    if (PackUriHelper.IsRelationshipPartUri(part.Uri)) continue;

                    foreach (var relationship in part.GetRelationships())
                    {
                        if (relationship.TargetMode != TargetMode.Internal) continue;

                        var target = PackUriHelper.ResolvePartUri(part.Uri, relationship.TargetUri);
                        if (!package.PartExists(target)) broken.Add($"{part.Uri} -> {target}");
                    }
                }
            }

            Assert.AreEqual(0, broken.Count,
                "Every internal relationship must resolve: " + string.Join("; ", broken));
        }

        [TestMethod]
        public void Workbook_ChartsAreLiveAndBoundToCells()
        {
            // Charts as pictures would defeat the purpose: the reader is expected to open two snapshots
            // and re-plot them side by side, which needs the underlying ranges to still be there.
            var bytes = CopilotAdoptionWorkbook.Build(SyntheticAnalysis());

            using (var stream = new MemoryStream(bytes))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                var charts = zip.Entries.Where(e => e.FullName.StartsWith("xl/charts/chart", StringComparison.Ordinal)).ToList();
                Assert.IsTrue(charts.Count >= 4, $"Expected several charts, found {charts.Count}.");

                Assert.IsFalse(
                    zip.Entries.Any(e => e.FullName.StartsWith("xl/media/", StringComparison.Ordinal)),
                    "Charts must be native Excel charts, not embedded images.");

                foreach (var chart in charts)
                {
                    using (var reader = new StreamReader(chart.Open(), Encoding.UTF8))
                    {
                        var xml = reader.ReadToEnd();
                        StringAssert.Contains(xml, "!$",
                            $"{chart.FullName} does not reference a sheet range, so its data is not live.");
                    }
                }
            }
        }

        [TestMethod]
        public void Workbook_UsesLineChartForVolumeTrendWhenCoverageHasGaps()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.WeeklyVolumeTrend.Single().Points[3].Value = null;

            var volumeChart = ChartXmls(CopilotAdoptionWorkbook.Build(analysis))
                .Single(xml => xml.Contains("Weekly Copilot volume"));

            StringAssert.Contains(volumeChart, "<c:lineChart>",
                "A stacked area collapses blank cells to the baseline; the workbook must use a line chart when gaps exist.");
            Assert.IsFalse(volumeChart.Contains("<c:areaChart>"),
                "The gapped volume trend must not be emitted as any area chart.");
        }

        #endregion

        #region Content

        [TestMethod]
        public void Workbook_RecordsTheRulesItWasScoredBy()
        {
            // A snapshot that does not carry its own thresholds cannot honestly be compared with
            // another one: the tuning is adjustable, so "adoption went up" could mean "the bar moved".
            var text = SheetText(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()));

            StringAssert.Contains(text, "Champion at");
            StringAssert.Contains(text, "Established at");
            StringAssert.Contains(text, "Period covered");
            StringAssert.Contains(text, "Generated");
            StringAssert.Contains(text, "Licence recommendation at");
            StringAssert.Contains(text, "Agent retire after");
            StringAssert.Contains(text, "Microsoft guidance catalogue");
            StringAssert.Contains(text, CopilotAdoptionGuidanceCatalogue.Version);
            StringAssert.Contains(text, "https://aka.ms/ScenarioLibrary");
            StringAssert.Contains(text, "https://aka.ms/Copilot/ImplementationSummaryGuide");
        }

        [TestMethod]
        public void Workbook_CarriesEveryMajorSectionOfTheReport()
        {
            var bytes = CopilotAdoptionWorkbook.Build(SyntheticAnalysis());
            var sheetNames = WorkbookSheetNames(bytes);

            foreach (var expected in new[]
            {
                "Report", "Headline figures", "Adoption funnel", "Engagement", "Weekly trend",
                "Departments and apps", "Agents", "Unlicensed usage", "Enablement plan",
                "Licensed users", "Licence opportunities", "How this is calculated",
                "Snapshot facts", "Settings",
            })
            {
                CollectionAssert.Contains(sheetNames, expected,
                    $"The workbook is meant to be the whole report; '{expected}' is missing.");
            }
        }

        #endregion

        #region Snapshot comparability

        /// <summary>
        /// The build that produced the file has to be on the file.
        ///
        /// Two snapshots exist to be subtracted. A figure can move because adoption moved or because the
        /// product changed how it counts, and without the build on the file those two are
        /// indistinguishable - which is how an enablement programme ends up credited with a bug fix.
        /// </summary>
        [TestMethod]
        public void Workbook_RecordsTheBuildItWasGeneratedBy()
        {
            var text = SheetText(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()));

            StringAssert.Contains(text, "Product build",
                "The Report sheet must name the build that produced the snapshot.");
            StringAssert.Contains(text, Common.Entities.BuildConstants.BuildLabel,
                "The build label itself must be written, not just its heading.");
        }

        /// <summary>
        /// Comparison lives in the files, so two exports taken on different dates have to line up
        /// row for row on the Snapshot facts sheet - same keys, same order, nothing conditional.
        ///
        /// This is the test that replaces the in-product period comparison. There is no stored
        /// history any more: an admin who wants to know what moved exports the workbook twice and
        /// diffs the two files by key. That only works if the key list is a function of the MODEL and
        /// not of the DATA - the moment a row appears only when a figure is non-null, the two files
        /// stop aligning and every lookup written against them silently returns the wrong row.
        /// </summary>
        [TestMethod]
        public void Workbook_TwoSnapshotsFromDifferentDatesDiffByKeyLookup()
        {
            // Deliberately different in date, population and - critically - in which figures are
            // measurable at all. The later snapshot has no Cowork adoption percentage and no usage
            // report, which is exactly the case that would tempt a writer into omitting rows.
            var earlier = SyntheticAnalysis();
            earlier.Summary.CoworkAdoptionPct = 12.5;

            var later = SyntheticAnalysis();
            later.Summary.GeneratedUtc = Now.AddDays(90);
            later.Summary.FromUtc = Now.AddDays(90 - later.Summary.WindowDays);
            later.Summary.ToUtc = Now.AddDays(90);
            later.Summary.CoworkAdoptionPct = null;
            later.Summary.DataSources.CopilotUsageReportAvailable = false;
            later.Summary.ScoredUsers = earlier.Summary.ScoredUsers + 25;
            later.Summary.AdoptionRatePct = earlier.Summary.AdoptionRatePct + 6.5;

            // #640: a whole nested section measured in one export and missing from the other. Its keys
            // come from the TYPE, so the later file must still carry every agents.* row - blank - or each
            // lookup below the first missing row resolves against its neighbour.
            Assert.IsTrue(earlier.Summary.Agents.KnownAgents > 0, "The control: the earlier export really has an agent estate.");
            later.Summary.Agents = null;

            // Run diagnostics are the one part of the file whose keys legitimately vary with the run -
            // a step only appears if it reported. They live on their own sheet for exactly this reason,
            // and this is the case that proves they stay off Snapshot facts: two runs that timed
            // different steps must still produce identical Snapshot fact keys.
            earlier.Summary.Diagnostics = null;
            later.Summary.Diagnostics = new CopilotAdoptionDiagnostics
            {
                TotalMs = 1234,
                Steps = new List<CopilotAdoptionStepTiming>
                {
                    new CopilotAdoptionStepTiming { Step = CopilotAdoptionSteps.LicensedUsers, DurationMs = 900 },
                    new CopilotAdoptionStepTiming { Step = CopilotAdoptionSteps.CoworkReadiness, DurationMs = 334, Failed = true },
                },
            };

            var earlierFacts = SnapshotFactKeys(CopilotAdoptionWorkbook.Build(earlier));
            var laterFacts = SnapshotFactKeys(CopilotAdoptionWorkbook.Build(later));

            CollectionAssert.AreEqual(earlierFacts, laterFacts,
                "Two exports must carry the same Snapshot fact keys in the same order, whatever the data "
                + "says. A key that appears in one file and not the other cannot be diffed by lookup.");

            // The nested keys are really there in both, and the missing section reads as unknown rather
            // than as a measured collapse to zero.
            var earlierValues = SnapshotFactValues(CopilotAdoptionWorkbook.Build(earlier));
            var laterValues = SnapshotFactValues(CopilotAdoptionWorkbook.Build(later));
            var agentKeys = laterFacts.Where(k => k.StartsWith("agents.", StringComparison.Ordinal)).ToList();
            CollectionAssert.IsSubsetOf(
                new[] { "agents.activeAgents", "agents.knownAgents", "agents.agentUsers", "agents.healthBreakdown.count", "agents.healthBreakdown.Retire" },
                agentKeys,
                "Every agent figure must reach Snapshot facts, in both exports.");
            Assert.AreEqual(
                earlier.Summary.Agents.KnownAgents.ToString(CultureInfo.InvariantCulture),
                earlierValues["agents.knownAgents"]);
            foreach (var key in agentKeys)
            {
                Assert.AreEqual(string.Empty, laterValues[key],
                    $"'{key}' must be blank when the agent estate is missing - unknown, never zero or 'No'.");
            }

            // The WHOLE key column, not just the cells that happen to match a reflected summary
            // property. Filtering by the expected key list is exactly the blind spot that let the run
            // diagnostics sit on this sheet emitting run-dependent rows: they were discarded by the
            // filter, so the assertion above could never have seen them. Any row anywhere on the sheet
            // that appears in one export and not the other shifts every row below it.
            var earlierColumnA = SheetKeyColumn(CopilotAdoptionWorkbook.Build(earlier));
            var laterColumnA = SheetKeyColumn(CopilotAdoptionWorkbook.Build(later));

            CollectionAssert.AreEqual(earlierColumnA, laterColumnA,
                "Every row of the Snapshot facts sheet must be identical between two exports, not just the "
                + "reflected metric rows. Run diagnostics were the original offender - their keys depend on "
                + "which steps reported, so they live on their own sheet now.");

            Assert.IsFalse(earlierColumnA.Concat(laterColumnA).Any(c => c.StartsWith("diagnostics", StringComparison.Ordinal)),
                "Run diagnostics are run-dependent and belong on their own sheet, not on the sheet built to be diffed.");

            // They must still be IN the file - moving them off Snapshot facts must not lose them.
            var diagnosticCells = SheetCells(CopilotAdoptionWorkbook.Build(later), "Run diagnostics");
            CollectionAssert.Contains(diagnosticCells, "diagnostics.step." + CopilotAdoptionSteps.CoworkReadiness,
                "The run diagnostics must still be exported, just not on the sheet built for diffing.");

            // A null list must still produce its .count row, blank rather than absent. An absent row is
            // the same row-shift bug in a different disguise.
            var nulledCollections = SyntheticAnalysis();
            nulledCollections.Summary.Warnings = null;
            CollectionAssert.AreEqual(
                earlierColumnA,
                SheetKeyColumn(CopilotAdoptionWorkbook.Build(nulledCollections)),
                "A null collection must still write its '.count' key with a blank value. Dropping the row "
                + "instead shifts every row below it and misaligns the diff.");

            // And the row order is the one a diff can rely on, not reflection order.
            CollectionAssert.AreEqual(
                earlierFacts.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                earlierFacts,
                "Snapshot fact keys must be ordinally sorted so the two files align row for row.");

            // The comparison must be answerable from the files alone. Nothing on either sheet may
            // point at server-side state that no longer exists.
            var earlierText = SheetText(CopilotAdoptionWorkbook.Build(earlier));
            foreach (var goneFromTheProduct in new[] { "Period movement", "Closed-period movement", "Cohort transitions" })
            {
                Assert.IsFalse(earlierText.Contains(goneFromTheProduct),
                    $"'{goneFromTheProduct}' describes stored period history, which the product no longer keeps.");
            }
        }

        /// <summary>
        /// Both files must agree on the rules and the build, and the workbook has to say so - the
        /// reader doing the diff has no product UI to consult.
        /// </summary>
        [TestMethod]
        public void Workbook_ExplainsHowToCompareTwoExports()
        {
            var text = SheetText(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()));

            StringAssert.Contains(text, "Comparing two exports",
                "The method sheet must tell the reader how a comparison is done now that the product does not do one.");
            StringAssert.Contains(text, "Snapshot facts",
                "It must name the sheet to diff.");
            StringAssert.Contains(text, "Settings",
                "It must say the settings have to match for the comparison to be fair.");
            StringAssert.Contains(text, "Product build",
                "It must say the build has to match for the comparison to be fair.");
            StringAssert.Contains(text, "a key added in a later build has no value in an earlier export",
                "It must say that a key added by a later build has no value in an earlier file (#640), so a "
                + "key found in one file only is read as a product change rather than as a change in adoption.");
            StringAssert.Contains(text, "agents.activeAgents",
                "It must say how a figure inside a section is keyed.");
            StringAssert.Contains(text, "Compare-CopilotAdoptionWorkbooks.ps1",
                "It must point at the script that makes the four checks (#644).");
        }

        /// <summary>
        /// Every scalar measure in the analysis must reach the Snapshot facts sheet, at every depth.
        ///
        /// Reflected rather than listed, because a hand-written expectation is precisely what failed
        /// before: twenty-four measures - among them every Cowork usage-report metric - existed in the
        /// summary for months without ever reaching the workbook, and no test noticed because no test
        /// knew they existed. This one cannot be out of date.
        ///
        /// Checked against the sheet's own key column rather than the whole workbook's text: a key that
        /// happened to appear in a sentence on another sheet must not stand in for a missing row.
        /// </summary>
        [TestMethod]
        public void Workbook_SnapshotFactsCarryEveryScalarSummaryMetric()
        {
            var keys = new HashSet<string>(SheetKeyColumn(CopilotAdoptionWorkbook.Build(SyntheticAnalysis())), StringComparer.Ordinal);
            var expected = ExpectedSnapshotFactKeys();

            // The control: the mirror really does recurse. If it stopped at the top level again, every
            // assertion below would pass with the nested figures missing, which is exactly how #640 hid.
            CollectionAssert.IsSubsetOf(
                new[]
                {
                    "agents.activeAgents", "agents.interactionsPerAgentUser", "agents.healthBreakdown.Keep",
                    "unlicensed.activeUsers", "unlicensed.interactionsPerUserPerMonth",
                    "dataSources.auditAvailable", "dataSources.copilotUsageReportDate",
                    "coworkCreditPosition.available", "licenceOpportunityEstimate.addressableMeetings",
                    "seatHolderTimeSavedEstimate.credits.outlookMinutesPerAction", "bandBreakdown.NeverUsed",
                    "coworkValueEstimate.activities.sendEmail",
                },
                expected,
                "The expected key list must include the nested figures.");

            var missing = expected.Where(key => !keys.Contains(key)).ToList();

            Assert.AreEqual(0, missing.Count,
                "Every scalar figure must reach the Snapshot facts sheet so two snapshots can be diffed. "
                + "Missing: " + string.Join(", ", missing));

            Assert.IsFalse(
                keys.Any(k => k.StartsWith("options", StringComparison.Ordinal) || k.StartsWith("diagnostics", StringComparison.Ordinal)),
                "The options have the Settings sheet and the run diagnostics their own sheet; neither belongs on Snapshot facts.");
        }

        [TestMethod]
        public void Workbook_ReportSheetExplainsFormerSeatHolderReclaimHoldback()
        {
            var cells = SheetCells(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()), "Headline figures");

            Assert.IsTrue(cells.Contains("Held back - no longer held"),
                "The Report sheet must name the former-seat-holder reconciliation term separately from review/exclusion.");
            Assert.IsTrue(cells.Any(c => c.Contains("no longer hold a Copilot seat today")));
        }

        /// <summary>
        /// Every tuning option must reach the Settings sheet, for the same reason: "were both files
        /// scored by the same rules?" has to be answerable by lookup, not by reading prose.
        /// </summary>
        [TestMethod]
        public void Workbook_SettingsSheetCarriesEveryOption()
        {
            var keys = SettingKeys(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()))
                .SkipWhile(k => k != "Setting")
                .Skip(1)
                .ToList();

            // Exactly the options, in ordinal order: every option is there, and nothing else is. The
            // options are all scalars today, so this also pins that the flattening #640 added to the
            // shared writer left every existing Settings key exactly as it was.
            CollectionAssert.AreEqual(
                ExpectedFactKeys(typeof(CopilotAdoptionOptions)).OrderBy(k => k, StringComparer.Ordinal).ToList(),
                keys,
                "Every option must reach the Settings sheet, once, under its serialised name.");
        }

        /// <summary>
        /// Every serialised field of the leadership comparison (#654) reaches its sheet, whatever the status - a field
        /// added to the comparison later cannot be left out of the export, and a suppressed comparison is blank, not
        /// missing, so two files always line up.
        /// </summary>
        [TestMethod]
        public void Workbook_LeadershipSheetCarriesEveryComparisonFieldWhateverTheStatus()
        {
            var expected = ExpectedFactKeys(typeof(Common.Entities.LeadershipCohort.LeadershipAdoptionComparison))
                .Select(k => CopilotAdoptionWorkbook.LeadershipKeyPrefix + k)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            Assert.IsTrue(expected.Count >= 15, "The reflection must see the comparison's fields.");

            var ok = new Common.Entities.LeadershipCohort.LeadershipAdoptionComparison
            {
                Status = Common.Entities.LeadershipCohort.LeadershipComparisonStatuses.Ok,
                MinimumCohort = 10,
                LicensedLeaders = 12,
                ActiveLeaders = 9,
                HabitualLeaders = 4,
                LeaderAdoptionRatePct = 75,
                TenantAdoptionRatePct = 50,
                AdoptionGapPts = 25,
            };
            var suppressed = Common.Entities.LeadershipCohort.LeadershipAdoptionComparison.WithStatus(
                Common.Entities.LeadershipCohort.LeadershipComparisonStatuses.Suppressed);

            var complement = Common.Entities.LeadershipCohort.LeadershipAdoptionComparison.WithStatus(
                Common.Entities.LeadershipCohort.LeadershipComparisonStatuses.Suppressed,
                Common.Entities.LeadershipCohort.LeadershipComparisonReasons.ComplementTooSmall);

            foreach (var comparison in new[] { ok, suppressed, complement, null })
            {
                var cells = SheetCells(CopilotAdoptionWorkbook.Build(SyntheticAnalysis(), leadership: comparison), "Leadership comparison");
                var keys = cells.Where(c => c.StartsWith(CopilotAdoptionWorkbook.LeadershipKeyPrefix, StringComparison.Ordinal)).ToList();
                CollectionAssert.AreEqual(expected, keys, "Leadership keys must be every field, sorted, for status " + (comparison?.Status ?? "null"));
            }

            var okCells = SheetCells(CopilotAdoptionWorkbook.Build(SyntheticAnalysis(), leadership: ok), "Leadership comparison");
            AssertFollowedBy(okCells, "leadership.licensedLeaders", "12");
            AssertFollowedBy(okCells, "leadership.adoptionGapPts", "25");

            var suppressedCells = SheetCells(CopilotAdoptionWorkbook.Build(SyntheticAnalysis(), leadership: suppressed), "Leadership comparison");
            Assert.IsTrue(suppressedCells.Any(c => c.Contains("fewer than 10 licensed leaders")));
            var licensedIndex = suppressedCells.IndexOf("leadership.licensedLeaders");
            var next = suppressedCells[licensedIndex + 1];
            Assert.IsTrue(next == string.Empty || next == "LicensedLeaders",
                "A suppressed comparison must leave the leader count blank, not '" + next + "'.");

            var complementCells = SheetCells(CopilotAdoptionWorkbook.Build(SyntheticAnalysis(), leadership: complement), "Leadership comparison");
            Assert.IsTrue(complementCells.Any(c => c.Contains("fewer than 10 licensed users are outside the leadership group")));
            foreach (var key in new[] { "leadership.licensedLeaders", "leadership.activeLeaders", "leadership.tenantAdoptionRatePct", "leadership.adoptionGapPts" })
            {
                var value = complementCells[complementCells.IndexOf(key) + 1];
                Assert.IsTrue(value == string.Empty || !value.Any(char.IsDigit),
                    "A complement-suppressed comparison must leave " + key + " blank, not '" + value + "'.");
            }
        }

        /// <summary>
        /// The leadership comparison is an object on the summary, so it must not add keys to Snapshot facts (it has its
        /// own sheet), and the cached summary that the workbook reads never carries it.
        /// </summary>
        [TestMethod]
        public void Workbook_LeadershipComparisonDoesNotAddSnapshotFactKeys()
        {
            var keys = SheetKeyColumn(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()));
            Assert.IsFalse(keys.Any(k => k.StartsWith("leadership", StringComparison.Ordinal)),
                "Snapshot facts must not carry leadership rows: " + string.Join(", ", keys.Where(k => k.StartsWith("leadership", StringComparison.Ordinal))));
        }

        /// <summary>
        /// The facts sheet is sorted and unconditional so a lookup against the other snapshot always
        /// resolves. A run that emitted keys in reflection order would shift rows between files and
        /// quietly break every formula written against it.
        ///
        /// The whole key column, not a filtered one: the nested keys (#640) and the enum breakdown rows
        /// are on it too, and a dotted key sorted by its parts rather than ordinally would misalign.
        /// </summary>
        [TestMethod]
        public void Workbook_SnapshotFactKeysAreSortedAndUnique()
        {
            var keys = SnapshotFactKeyColumn(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()));

            Assert.IsTrue(keys.Count(k => k.IndexOf('.') >= 0 && !k.EndsWith(".count", StringComparison.Ordinal)) > 50,
                "The control: the nested figures are on the sheet, so their order is being tested.");
            CollectionAssert.AllItemsAreUnique(keys, "A key written twice makes a lookup ambiguous.");
            CollectionAssert.AreEqual(
                keys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                keys,
                "Snapshot fact keys must be in a stable sort order, or two files will not line up.");
            CollectionAssert.AreEquivalent(ExpectedSnapshotFactKeys(), keys,
                "The sheet must carry exactly the keys the model defines - no more, no fewer.");
        }

        /// <summary>
        /// A null must never be written as a zero. Across this report a null means "not reported" or
        /// "not attributable", and in a file built for comparison a zero reads as a measured decline.
        ///
        /// Covers the nested figures too (#640): a section that was not measured at all writes every one
        /// of its keys blank - including its flags, which must not turn into a confident "No".
        /// </summary>
        [TestMethod]
        public void Workbook_SnapshotFactsLeaveUnknownValuesEmptyRatherThanZero()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.CoworkAdoptionPct = null;
            analysis.Summary.Agents = null;
            analysis.Summary.Unlicensed = null;
            analysis.Summary.CoworkCreditPosition = null;

            var bytes = CopilotAdoptionWorkbook.Build(analysis);
            var cells = SheetCells(bytes, "Snapshot facts");
            var index = cells.IndexOf("coworkAdoptionPct");

            Assert.AreNotEqual(-1, index, "The key is missing from the Snapshot facts sheet.");
            Assert.AreNotEqual("0", cells.ElementAtOrDefault(index + 1),
                "An unreported measure must be blank, never zero - zero would read as a measured fall to nothing.");

            var values = SnapshotFactValues(bytes);
            var nested = values.Keys
                .Where(k => k.StartsWith("agents.", StringComparison.Ordinal)
                         || k.StartsWith("unlicensed.", StringComparison.Ordinal)
                         || k.StartsWith("coworkCreditPosition.", StringComparison.Ordinal))
                .ToList();

            CollectionAssert.IsSubsetOf(
                new[] { "agents.activeAgents", "agents.healthBreakdown.Retire", "agents.agents.count", "unlicensed.truncated", "coworkCreditPosition.available" },
                nested,
                "A section that was not measured must still write every one of its keys.");
            foreach (var key in nested)
            {
                Assert.AreEqual(string.Empty, values[key],
                    $"'{key}' belongs to a section that was not measured, so it must be blank - not 0, not 'No'.");
            }

            // The control: a measured zero inside a section that WAS measured is still written as 0.
            var measured = SyntheticAnalysis();
            measured.Summary.Agents.CustomAgents = 0;
            Assert.AreEqual("0", SnapshotFactValues(CopilotAdoptionWorkbook.Build(measured))["agents.customAgents"]);
        }

        [TestMethod]
        public void SnapshotFacts_PartialLicenceEstimatesRemainWhileCoworkForecastsAreBlank()
        {
            var analysis = SyntheticAnalysis();
            analysis.OpportunitiesCapped = true;
            analysis.Opportunities[0].EmailsSentPerActiveDay = 10;
            analysis.SeatHolderTimeSavedAssessed = true;
            analysis.SeatHolderTimeSavedRows.Add(new SeatHolderTimeSavedUserRow { UserId = 1, OutlookActions = 200 });
            var service = new CopilotAdoptionService(analysis.Summary.Options);
            service.FinaliseSummary(analysis);
            var healthy = SnapshotFactValues(CopilotAdoptionWorkbook.Build(analysis));

            var coverage = analysis.Summary.DataSources.WorkloadCoverage;
            coverage.Single(c => c.Source == "outlook").Status = "unverified";
            analysis.Summary.DataSources.M365UsageReportsAvailable = CopilotAdoptionWorkloadEvidence.Complete(coverage);
            foreach (var row in analysis.Opportunities) CopilotAdoptionWorkloadEvidence.Apply(row, coverage);
            service.FinaliseSummary(analysis);
            var book = CopilotAdoptionWorkbook.Build(analysis);
            var withheld = SnapshotFactValues(book);
            var cell = SnapshotValueCell(book, "coworkValueEstimate.hoursPerMonthHigh");
            Assert.IsTrue(cell == null || !cell.HasElements, "A withheld value must be blank to Excel, not an empty string.");

            foreach (var prefix in new[] { "licenceOpportunityEstimate", "licenceChatUsersEstimate", "licenceAllCandidatesEstimate" })
            {
                Assert.IsTrue(double.Parse(withheld[prefix + ".hoursPerMonthHigh"], CultureInfo.InvariantCulture) > 0, prefix);
                var people = prefix == "licenceAllCandidatesEstimate"
                    ? analysis.Opportunities.Count
                    : analysis.Opportunities.Count(r => r.Recommended
                        && (prefix != "licenceChatUsersEstimate" || r.UnlicensedCopilotInteractions > 0));
                Assert.AreEqual(people.ToString(CultureInfo.InvariantCulture), withheld[prefix + ".cohortUsers"], prefix);
                Assert.AreEqual("Yes", withheld[prefix + ".partialData"], prefix);
                Assert.AreEqual("Yes", withheld[prefix + ".candidatesCapped"], prefix);
            }
            foreach (var prefix in new[] { "coworkValueEstimate", "coworkFullRolloutEstimate", "coworkWithoutLicenceEstimate",
                "coworkNewAdoptionEstimate", "coworkNonUserCeilingEstimate" })
            {
                Assert.IsTrue(double.Parse(healthy[prefix + ".hoursPerMonthHigh"], CultureInfo.InvariantCulture) > 0, prefix);
                foreach (var key in healthy.Keys.Where(k => k.StartsWith(prefix + ".", StringComparison.Ordinal)))
                {
                    Assert.AreEqual(key.EndsWith(".candidatesCapped", StringComparison.Ordinal) ? "Yes" : string.Empty,
                        withheld[key], key);
                }
            }
            foreach (var independent in new[] { "coworkObservedUsage.interactions", "seatHolderTimeSavedEstimate.hoursPerMonthHigh" })
            {
                Assert.IsTrue(double.Parse(healthy[independent], CultureInfo.InvariantCulture) > 0, independent);
                Assert.AreEqual(healthy[independent], withheld[independent], independent);
            }
        }

        [TestMethod]
        public void SnapshotFacts_VerifiedEmptyCohortsAndModelledZeroHoursStayNumeric()
        {
            var analysis = SyntheticAnalysis();
            analysis.Opportunities.Clear();
            analysis.Opportunities.Add(CopilotAdoptionScoring.ScoreOpportunity(new UnlicensedUserSignalRow
            {
                UserPrincipalName = "candidate@contoso.com",
                UnlicensedCopilotInteractions = 60, UnlicensedCopilotActiveDays = 12,
            }));
            analysis.CoworkSignals.Clear();
            analysis.CoworkReadiness.Clear();
            analysis.CoworkAssessedForWholePopulation = true;
            new CopilotAdoptionService(analysis.Summary.Options).FinaliseSummary(analysis);
            var book = CopilotAdoptionWorkbook.Build(analysis);
            var facts = SnapshotFactValues(book);
            Assert.AreEqual("1", facts["licenceOpportunityEstimate.cohortUsers"], "An assessed candidate with no workload volume.");
            Assert.AreEqual("0", facts["licenceOpportunityEstimate.addressableMeetings"]);
            var zero = SnapshotValueCell(book, "licenceOpportunityEstimate.hoursPerMonthHigh");
            Assert.IsNotNull(zero);
            Assert.AreEqual("0", (string)zero.Element(zero.Name.Namespace + "v"));
            Assert.AreEqual("n", (string)zero.Attribute("t") ?? "n", "Excel must be able to subtract this zero.");
            foreach (var prefix in new[] { "coworkValueEstimate", "coworkFullRolloutEstimate", "coworkNewAdoptionEstimate", "coworkNonUserCeilingEstimate" })
            {
                Assert.AreEqual("0", facts[prefix + ".cohortUsers"], prefix);
                Assert.AreEqual("0", facts[prefix + ".hoursPerMonthHigh"], prefix);
            }
        }

        /// <summary>
        /// #640: the figures inside nested sections reach the sheet with their values, under dotted keys
        /// made of the serialised names - the agent baselines the 2026 Work Trend Index asks a tenant to
        /// take first among them.
        /// </summary>
        [TestMethod]
        public void Workbook_SnapshotFactsFlattenNestedSectionsIntoDottedKeys()
        {
            var analysis = SyntheticAnalysis();
            var summary = analysis.Summary;
            summary.Unlicensed.ActiveUsers = 37;
            summary.SeatHolderTimeSavedEstimate.Credits.OutlookMinutesPerAction = 6.5;

            var values = SnapshotFactValues(CopilotAdoptionWorkbook.Build(analysis));

            Assert.AreEqual(summary.Agents.ActiveAgents.Value.ToString(CultureInfo.InvariantCulture), values["agents.activeAgents"]);
            Assert.AreEqual(summary.Agents.KnownAgents.ToString(CultureInfo.InvariantCulture), values["agents.knownAgents"]);
            Assert.AreEqual(summary.Agents.AgentInteractions.Value.ToString(CultureInfo.InvariantCulture), values["agents.agentInteractions"]);
            Assert.AreEqual(summary.Agents.Agents.Count.ToString(CultureInfo.InvariantCulture), values["agents.agents.count"],
                "A list inside a section is written as its row count, like a top-level one.");
            Assert.AreEqual("37", values["unlicensed.activeUsers"]);
            Assert.AreEqual("Yes", values["dataSources.auditAvailable"]);
            Assert.AreEqual("28", values["dataSources.copilotUsageReportPeriodDays"]);
            Assert.AreEqual("6.5", values["seatHolderTimeSavedEstimate.credits.outlookMinutesPerAction"],
                "Flattening must follow a section inside a section.");
            Assert.IsFalse(values.ContainsKey("options.windowDays"), "The options belong on the Settings sheet.");
            Assert.IsFalse(values.Keys.Any(k => k.StartsWith("diagnostics", StringComparison.Ordinal)),
                "Run diagnostics belong on their own sheet - their keys vary from run to run.");
        }

        /// <summary>
        /// A small, fixed breakdown the product defines gets a row per member, keyed by the member's stable
        /// NAME - never by its display label, which can be reworded between builds, and never by a value.
        /// </summary>
        [TestMethod]
        public void Workbook_FixedBreakdownsHaveARowPerMemberKeyedByName()
        {
            var analysis = SyntheticAnalysis();
            var summary = analysis.Summary;
            var bytes = CopilotAdoptionWorkbook.Build(analysis);
            var values = SnapshotFactValues(bytes);

            // Expected values read through the display label, not the Key the writer uses, so a breakdown
            // whose Key named the wrong member would fail here rather than agree with itself.
            foreach (AdoptionBand band in Enum.GetValues(typeof(AdoptionBand)))
            {
                var expected = summary.BandBreakdown.Single(b => b.Label == CopilotAdoptionScoring.BandDisplayName(band)).Value;
                Assert.AreEqual(expected.ToString(CultureInfo.InvariantCulture), values["bandBreakdown." + band],
                    $"bandBreakdown.{band} must carry the number of licensed users in that band.");
            }

            Assert.IsTrue(summary.Agents.HealthBreakdown.Sum(h => h.Value) > 0, "The control: the fixture has agents with verdicts.");
            foreach (AgentHealth health in Enum.GetValues(typeof(AgentHealth)))
            {
                var expected = summary.Agents.HealthBreakdown.Single(h => h.Label == CopilotAdoptionScoring.AgentHealthDisplayName(health)).Value;
                Assert.AreEqual(expected.ToString(CultureInfo.InvariantCulture), values["agents.healthBreakdown." + health]);
            }

            // A set keyed by string constants rather than an enum: the observed volumes the modelled Cowork
            // hours rest on, one row per kind of work, in each of the three Cowork estimates.
            Assert.IsTrue(summary.CoworkValueEstimate.Activities.Sum(a => a.VolumePerMonth) > 0, "The control: the fixture models Cowork work.");
            foreach (var activity in CoworkActivities.All)
            {
                var expected = summary.CoworkValueEstimate.Activities.Single(a => a.Activity == activity.Key).VolumePerMonth;
                Assert.AreEqual(expected.ToString(CultureInfo.InvariantCulture), values["coworkValueEstimate.activities." + activity.Key]);
                Assert.IsTrue(values.ContainsKey("coworkFullRolloutEstimate.activities." + activity.Key));
                Assert.IsTrue(values.ContainsKey("coworkWithoutLicenceEstimate.activities." + activity.Key));
            }

            // Keyed by the member, not by the label: rewording a label must not move a single key.
            var reworded = SyntheticAnalysis();
            foreach (var band in reworded.Summary.BandBreakdown) band.Label = "Reworded " + band.Label;
            CollectionAssert.AreEqual(SnapshotFactKeyColumn(bytes), SnapshotFactKeyColumn(CopilotAdoptionWorkbook.Build(reworded)));

            // A member with no row is unknown, not zero, and still has its key.
            var partial = SyntheticAnalysis();
            partial.Summary.BandBreakdown = partial.Summary.BandBreakdown.Where(b => b.Key != nameof(AdoptionBand.Champion)).ToList();
            var partialValues = SnapshotFactValues(CopilotAdoptionWorkbook.Build(partial));
            Assert.AreEqual(string.Empty, partialValues["bandBreakdown." + nameof(AdoptionBand.Champion)]);
            Assert.IsTrue(summary.BandBreakdown.All(b => b.Key != null), "Every band row must say which band it counts.");
        }

        /// <summary>
        /// Tenant data must never become a key. Department, app and agent names are values in lists that
        /// are only ever counted, and every key is made of serialised property names and enum member
        /// names - so a key is always plain identifier text, whatever the tenant's data contains.
        /// </summary>
        [TestMethod]
        public void Workbook_SnapshotFactKeysAreNeverTenantData()
        {
            var keys = SnapshotFactKeyColumn(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()));

            var notIdentifiers = keys
                .Where(k => !Regex.IsMatch(k, @"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)*$"))
                .ToList();
            Assert.AreEqual(0, notIdentifiers.Count, "Keys must be identifiers: " + string.Join(", ", notIdentifiers));

            foreach (var tenantText in new[] { GreekDepartment, AmpersandDepartment, "Finance", "Legal", "Contoso", "CITATION", "Never used" })
            {
                Assert.IsFalse(keys.Any(k => k.IndexOf(tenantText, StringComparison.OrdinalIgnoreCase) >= 0),
                    $"'{tenantText}' is tenant data or a display label and must never be part of a key.");
            }
        }

        /// <summary>
        /// The flattener follows nested objects only so far, and never round a reference cycle - decided
        /// by TYPE, so the same keys come out whatever the data looks like, including a null.
        /// </summary>
        [TestMethod]
        public void ScalarFacts_StopsAtTheDepthLimitAndAtReferenceCycles()
        {
            var deep = CopilotAdoptionWorkbook.ScalarFacts(new DepthLevel0(), typeof(DepthLevel0), null).Select(f => f.Key).ToList();
            CollectionAssert.AreEqual(
                new[] { "a.b.c.d.x", "a.b.c.x", "a.b.x", "a.x", "x" },
                deep,
                $"Nested objects are followed {CopilotAdoptionWorkbook.MaxFactNesting} levels deep and no further.");

            var empty = CopilotAdoptionWorkbook.ScalarFacts(null, typeof(DepthLevel0), null);
            CollectionAssert.AreEqual(deep, empty.Select(f => f.Key).ToList(), "The keys come from the type, not the data.");
            Assert.IsTrue(empty.All(f => string.Empty.Equals(f.Value)), "Nothing to read means every value is blank.");

            var node = new CycleNode { Name = "Contoso", Child = new CycleChild { Value = 3 } };
            node.Next = node;
            node.Child.Parent = node;
            var cycle = CopilotAdoptionWorkbook.ScalarFacts(node, typeof(CycleNode), null);
            CollectionAssert.AreEqual(new[] { "child.value", "name" }, cycle.Select(f => f.Key).ToList(),
                "A type already being flattened further up the path must not be entered again.");
            Assert.AreEqual(3, cycle.Single(f => f.Key == "child.value").Value);

            var awkward = CopilotAdoptionWorkbook.ScalarFacts(new AwkwardSection(), typeof(AwkwardSection), new[] { "skipped" });
            CollectionAssert.AreEqual(new[] { "boom", "items.count", "ok" }, awkward.Select(f => f.Key).ToList(),
                "A throwing getter keeps its key, a framework type is not crawled, a non-ICollection sequence is "
                + "counted, and an excluded key goes with everything beneath it.");
            Assert.AreEqual(string.Empty, awkward.Single(f => f.Key == "boom").Value);
            Assert.AreEqual(2, awkward.Single(f => f.Key == "items.count").Value);
        }

        private class DepthLevel0
        {
            [JsonProperty("x")] public int X { get; set; }
            [JsonProperty("a")] public DepthLevel1 A { get; set; } = new DepthLevel1();
        }

        private class DepthLevel1
        {
            [JsonProperty("x")] public int X { get; set; }
            [JsonProperty("b")] public DepthLevel2 B { get; set; } = new DepthLevel2();
        }

        private class DepthLevel2
        {
            [JsonProperty("x")] public int X { get; set; }
            [JsonProperty("c")] public DepthLevel3 C { get; set; } = new DepthLevel3();
        }

        private class DepthLevel3
        {
            [JsonProperty("x")] public int X { get; set; }
            [JsonProperty("d")] public DepthLevel4 D { get; set; } = new DepthLevel4();
        }

        private class DepthLevel4
        {
            [JsonProperty("x")] public int X { get; set; }
            [JsonProperty("e")] public DepthLevel5 E { get; set; } = new DepthLevel5();
        }

        private class DepthLevel5
        {
            [JsonProperty("x")] public int X { get; set; }
        }

        private class CycleNode
        {
            [JsonProperty("name")] public string Name { get; set; }
            [JsonProperty("next")] public CycleNode Next { get; set; }
            [JsonProperty("child")] public CycleChild Child { get; set; }
        }

        private class CycleChild
        {
            [JsonProperty("value")] public int Value { get; set; }
            [JsonProperty("parent")] public CycleNode Parent { get; set; }
        }

        private class AwkwardSection
        {
            [JsonProperty("ok")] public int Ok => 1;
            [JsonProperty("boom")] public int Boom => throw new InvalidOperationException("Synthetic getter failure.");
            [JsonProperty("link")] public Uri Link { get; set; } = new Uri("https://contoso.example/");
            [JsonProperty("items")] public IEnumerable<int> Items { get; set; } = Enumerable.Range(1, 2);
            [JsonProperty("skipped")] public DepthLevel1 Skipped { get; set; } = new DepthLevel1();
        }

        #endregion

        #region Per-user sheet parity

        /// <summary>
        /// Every column of the CSV export must also be in the corresponding workbook sheet.
        ///
        /// The workbook used to declare its own headers while the CSV declared its own, and the two
        /// drifted: the Licensed users sheet ended up missing twenty-eight columns the CSV already had,
        /// including the reclaim eligibility that a headline figure on the first sheet is counted from.
        /// The email-domain change is the clean example - it added a column to all three CSVs and to
        /// none of the sheets, and nothing failed. Both now come from one definition, and this test is
        /// what keeps it that way.
        /// </summary>
        [TestMethod]
        public void Workbook_PerUserSheetsCarryEveryCsvColumn()
        {
            var bytes = CopilotAdoptionWorkbook.Build(SyntheticAnalysis());

            AssertSheetHasColumns(bytes, "Licensed users",
                CopilotAdoptionExports.LicensedUserColumns().Select(c => c.Header));
            AssertSheetHasColumns(bytes, "Licence opportunities",
                CopilotAdoptionExports.LicenceOpportunityColumns().Select(c => c.Header));
            AssertSheetHasColumns(bytes, "Cowork readiness",
                CopilotAdoptionExports.CoworkReadinessColumns().Select(c => c.Header));
        }

        /// <summary>
        /// The Cowork readiness CSV and sheet carry the run's "Figures incomplete" and "Figure warnings" on every row, under
        /// the same headers and with the same values as the licensed-user and licence-opportunity exports (#851, R3-7). The
        /// Cowork file is pasted into a spending policy; without them it read as complete after a source query had failed.
        /// </summary>
        [TestMethod]
        public void CoworkReadiness_CarriesTheRunsFigureWarningsOnEveryRow_AsTheOtherPerUserExportsDo()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.FiguresIncomplete = true;
            analysis.Summary.IncompleteReasons.Add("Contoso test reason");
            var warnings = string.Join(" | ", new[] { "Figures incomplete: Contoso test reason" }.Concat(analysis.Summary.Warnings));
            Assert.IsTrue(analysis.CoworkReadiness.Count > 0, "The fixture must have Cowork rows to carry the warnings.");

            var coworkColumns = CopilotAdoptionExports.CoworkReadinessColumns(true, warnings);
            foreach (var header in new[] { "Figures incomplete", "Figure warnings" })
            {
                Assert.IsTrue(CopilotAdoptionExports.LicensedUserColumns(true, warnings).Any(c => c.Header == header), header);
                Assert.IsTrue(CopilotAdoptionExports.LicenceOpportunityColumns(true, warnings).Any(c => c.Header == header), header);
                Assert.AreEqual(1, coworkColumns.Count(c => c.Header == header), "The Cowork readiness CSV must carry '" + header + "' too.");
            }

            var incomplete = coworkColumns.Single(c => c.Header == "Figures incomplete");
            var figureWarnings = coworkColumns.Single(c => c.Header == "Figure warnings");
            foreach (var row in analysis.CoworkReadiness)
            {
                Assert.AreEqual(true, incomplete.Value(row), "Every CSV row says the figures are incomplete...");
                Assert.AreEqual(warnings, figureWarnings.Value(row), "...and why.");
            }

            var bytes = CopilotAdoptionWorkbook.Build(analysis);
            Assert.IsTrue(SheetCells(bytes, "Licensed users").Contains(warnings), "The licensed-user sheet is the behaviour to match.");
            Assert.AreEqual(
                analysis.CoworkReadiness.Count,
                SheetCells(bytes, "Cowork readiness").Count(cell => cell == warnings),
                "Every row of the Cowork readiness sheet carries the run's warnings.");
        }

        /// <summary>
        /// The governance columns specifically. These are the ones an admin exports the workbook for -
        /// the reclaim verdict per person, and who excluded a seat from reclaim - and they were the
        /// most damaging of the twenty-eight omissions, because the Report sheet counts them in a
        /// headline while the per-user sheet could not say which people they were.
        /// </summary>
        [TestMethod]
        public void Workbook_LicensedUsersCarryTheReclaimVerdictPerPerson()
        {
            var cells = SheetCells(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()), "Licensed users");

            foreach (var expected in new[]
            {
                "Reclaim eligibility", "Reclaim eligibility reason", "Reclaim excluded by",
                "Email domain", "Country", "Copilot licences", "Too new to judge",
                "Frequency score", "Depth score", "Breadth score",
            })
            {
                CollectionAssert.Contains(cells, expected,
                    $"'{expected}' is counted in a headline figure but absent from the per-user sheet.");
            }
        }

        [TestMethod]
        public void RecordedTenureAndStaleReports_AgreeAcrossHeadlineDrillthroughCsvAndWorkbook()
        {
            var options = new CopilotAdoptionOptions { WindowDays = 7 };
            var inputs = new[]
            {
                new LicensedUserUsageRow { UserId = 1, UserPrincipalName = "recent@contoso.com",
                    SeatObservedFromUtc = Now.AddDays(-5), SeatObservationSource = 1 },
                new LicensedUserUsageRow { UserId = 2, UserPrincipalName = "mature@contoso.com",
                    SeatObservedFromUtc = Now.AddDays(-120), SeatObservationSource = 0 },
                new LicensedUserUsageRow { UserId = 3, UserPrincipalName = "historical@contoso.com",
                    ReportActiveDays = 10, ReportPrompts = 60, ReportLastActivityUtc = Now.AddDays(-15) },
            };
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.Options = options;
            analysis.Summary.WindowDays = 7;
            analysis.Summary.LicensedUsers = 3;
            analysis.Summary.DataSources.CopilotUsageReportPeriodDays = 28;
            foreach (var input in inputs)
            {
                input.AccountEnabled = true;
                input.AccountCreatedUtc = Now.AddDays(-1000);
                input.HoldsSeatToday = true;
                analysis.LicensedUsers.Add(CopilotAdoptionScoring.Score(input, Now.AddDays(-6), Now, true, options));
            }
            new CopilotAdoptionService(options).FinaliseSummary(analysis);
            var reclaim = CopilotAdoptionExports.Apply(analysis.LicensedUsers,
                new LicensedUserQuery { Actions = new List<string> { "reclaim" } });
            Assert.AreEqual(1, analysis.Summary.ReclaimableSeats);
            CollectionAssert.AreEqual(new[] { 2 }, reclaim.Select(r => r.UserId).ToArray());
            Assert.AreEqual(0, CopilotAdoptionExports.Apply(analysis.LicensedUsers,
                new LicensedUserQuery { Bands = new List<AdoptionBand> { AdoptionBand.Champion } }).Count);
            var columns = CopilotAdoptionExports.LicensedUserColumns();
            var csv = CsvSerialiser.ToCsv(analysis.LicensedUsers, columns);
            var cells = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Licensed users");
            foreach (var row in analysis.LicensedUsers)
            {
                StringAssert.Contains(csv, row.ReclaimEligibilityReason);
                CollectionAssert.Contains(cells, row.ReclaimEligibilityReason);
            }
            Assert.AreEqual(Now.AddDays(-120),
                columns.Single(c => c.Header == "Seat observed from (UTC lower bound)").Value(reclaim.Single()));
            CollectionAssert.Contains(cells, "seatObservedLowerBound");
            CollectionAssert.Contains(cells, "Dormant");
            StringAssert.Contains(csv, "Seat observation source (0 initial / 1 tenant refresh / 2 user refresh)");
            Assert.AreEqual(0, analysis.Summary.ActiveUsers);
            Assert.AreEqual(0, analysis.Summary.HabitualUsers);
        }

        /// <summary>
        /// Dates must stay dates. Written as text they sort alphabetically under the auto-filter, which
        /// puts 2026-01 after 2025-12 but also puts every "-" placeholder in the middle of the range.
        /// </summary>
        [TestMethod]
        public void Workbook_PerUserDatesAreWrittenAsDatesNotText()
        {
            var bytes = CopilotAdoptionWorkbook.Build(SyntheticAnalysis());

            var dateStyled = SheetCellElements(bytes, "Licensed users")
                .Any(c => (string)c.Attribute("t") == null && (string)c.Attribute("s") != null);

            Assert.IsTrue(dateStyled,
                "At least one cell on the Licensed users sheet must be a styled numeric (a date), "
                + "not a string - otherwise the sheet cannot be sorted chronologically.");
        }

        #endregion

        #region Row cap

        /// <summary>
        /// The row cap comes from options rather than from a constant, so a tenant that wants its whole
        /// population in one file can have it without a rebuild. Asserted in both directions: the cap
        /// must bite, and it must say that it did.
        /// </summary>
        [TestMethod]
        public void Workbook_RespectsAConfiguredRowCap()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.Options.MaxWorkbookUserRows = 2;

            var text = SheetText(CopilotAdoptionWorkbook.Build(analysis));
            Assert.IsTrue(analysis.LicensedUsers.Count > 2, "The fixture must have more rows than the cap to prove anything.");
            StringAssert.Contains(text, "Licensed users - TRUNCATED",
                "A sheet that stops at a cap must say so where it cannot be missed.");

            var cells = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Licensed users");
            var listed = analysis.LicensedUsers.Count(u => cells.Contains(u.UserPrincipalName));
            Assert.AreEqual(2, listed, "The configured cap must actually limit the rows written.");
        }

        /// <summary>
        /// A cap of zero means "unset", not "write nothing". A blank or mistyped configuration value
        /// must not silently produce an empty sheet in a file someone is about to quote from.
        /// </summary>
        [TestMethod]
        public void Workbook_TreatsAnUnsetRowCapAsTheDefault()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.Options.MaxWorkbookUserRows = 0;

            var cells = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Licensed users");
            var listed = analysis.LicensedUsers.Count(u => cells.Contains(u.UserPrincipalName));

            Assert.AreEqual(analysis.LicensedUsers.Count, listed,
                "An unset cap must fall back to the default, not write an empty sheet.");
        }

        #endregion

        #region Presentation

        [TestMethod]
        public void Workbook_SurvivesGreekAndAmpersandsInTenantText()
        {
            // Department names, user names and file titles come from the customer's tenant. Greek is
            // the canonical non-Latin case in this codebase; an unescaped ampersand is the canonical
            // way to produce a file Excel refuses to open.
            var text = SheetText(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()));

            StringAssert.Contains(text, GreekDepartment,
                "Non-Latin department names must survive the export verbatim.");
            StringAssert.Contains(text, AmpersandDepartment,
                "An ampersand and angle brackets must be escaped on write and decode back to the original.");
        }

        [TestMethod]
        public void Workbook_ComparesEmailDomainsOnceThereIsMoreThanOne()
        {
            // On the single-domain tenant the other tests use, this sheet is deliberately absent - a
            // table comparing an organisation with itself is noise in a board pack.
            CollectionAssert.DoesNotContain(
                WorkbookSheetNames(CopilotAdoptionWorkbook.Build(SyntheticAnalysis())),
                "Email domains");

            var multiDomain = SyntheticAnalysis();
            for (var i = 0; i < 20; i++)
            {
                multiDomain.LicensedUsers[i].UserPrincipalName = "user" + i + "@fabrikam.example";
                multiDomain.LicensedUsers[i].EmailDomain = "fabrikam.example";
            }

            new CopilotAdoptionService(multiDomain.Summary.Options).FinaliseSummary(multiDomain);
            var bytes = CopilotAdoptionWorkbook.Build(multiDomain);

            CollectionAssert.Contains(WorkbookSheetNames(bytes), "Email domains");

            var text = SheetText(bytes);
            StringAssert.Contains(text, "Adoption by email domain");
            StringAssert.Contains(text, "fabrikam.example");
            StringAssert.Contains(text, "contoso.com");
            StringAssert.Contains(text, "Licence candidates");
        }

        [TestMethod]
        public void EmailDomainSheet_WithoutSeePii_LeavesAFewPeoplesFiguresBlank_AsTheScreenDoes_AndWithItWritesThem()
        {
            // #844: each population on a domain row is floored on its own for a reader without See PII, and an export is
            // never less redacted than the screen. Twenty seat holders and three of the twenty unlicensed Copilot Chat users
            // are on fabrikam.example: its Chat count is about three people. Contoso's seventeen go too, because the
            // tenant's unlicensed total less them would be fabrikam's three.
            var analysis = SyntheticAnalysis();
            for (var i = 0; i < 20; i++)
            {
                analysis.LicensedUsers[i].UserPrincipalName = "user" + i + "@fabrikam.example";
                analysis.LicensedUsers[i].EmailDomain = "fabrikam.example";
            }

            for (var i = 0; i < 3; i++)
            {
                analysis.UnlicensedUsers[i].UserPrincipalName = "unlicensed" + i + "@fabrikam.example";
                analysis.UnlicensedUsers[i].EmailDomain = "fabrikam.example";
            }

            new CopilotAdoptionService(analysis.Summary.Options).FinaliseSummary(analysis);
            analysis.Summary.CoworkReadinessAvailable = true;
            analysis.Summary.CoworkScoredUsers = 40;
            analysis.Summary.CoworkEstablishedUsers = 10;
            analysis.Summary.CoworkTriallingUsers = 10;
            analysis.Summary.CoworkPrimeCandidates = 8;
            analysis.Summary.CoworkRecommendedForPolicy = 20;
            analysis.Summary.CoworkTiers = new List<CoworkTierSummary> { new CoworkTierSummary { Users = 40 } };
            analysis.Summary.CoworkByDepartment = new List<CoworkSegmentRow>();
            analysis.Summary.CoworkNewAdoptionEstimate = null;
            analysis.Summary.CoworkNonUserCeilingEstimate = null;
            analysis.Summary.EmailDomains.Single(d => d.Segment == "fabrikam.example").CoworkPrimeCandidates = 3;
            analysis.Summary.EmailDomains.Single(d => d.Segment == "contoso.com").CoworkPrimeCandidates = 5;

            Dictionary<string, string> Row(byte[] workbook, string domain)
            {
                string Text(XElement c) => string.Concat(c.Descendants().Where(d => !d.HasElements).Select(d => d.Value));
                string RowOf(XElement c) => Regex.Match((string)c.Attribute("r"), @"\d+$").Value;
                var cells = SheetCellElements(workbook, "Email domains");
                var row = RowOf(cells.First(c => Text(c) == domain));
                return cells.Where(c => RowOf(c) == row)
                    .ToDictionary(c => Regex.Match((string)c.Attribute("r"), "^[A-Z]+").Value, Text);
            }

            Dictionary<string, string> CoworkRow(byte[] workbook, string domain)
            {
                string Text(XElement c) => string.Concat(c.Descendants().Where(d => !d.HasElements).Select(d => d.Value));
                string RowOf(XElement c) => Regex.Match((string)c.Attribute("r"), @"\d+$").Value;
                var cells = SheetCellElements(workbook, "Email domains");
                var row = RowOf(cells.Last(c => Text(c) == domain));
                return cells.Where(c => RowOf(c) == row)
                    .ToDictionary(c => Regex.Match((string)c.Attribute("r"), "^[A-Z]+").Value, Text);
            }

            // Columns: A domain, B seats, C active, ..., J unlicensed users, K licence candidates, L external.
            var trimmed = CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false);
            var fabrikam = Row(trimmed, "fabrikam.example");
            Assert.IsFalse(fabrikam.ContainsKey("J"), "Three Chat users: blank, never 0.");
            Assert.AreEqual("20", fabrikam["B"], "Twenty seat holders are enough on their own.");
            Assert.IsFalse(Row(trimmed, "contoso.com").ContainsKey("J"), "The count that would give the three back is blank too.");
            Assert.IsTrue(SheetCells(trimmed, "Email domains").Any(c => c.Contains("a group of fewer than 5 people has its figures left blank")));
            Assert.IsFalse(CoworkRow(trimmed, "fabrikam.example").ContainsKey("C"), "Three Cowork candidates: blank, never 0.");
            Assert.IsFalse(CoworkRow(trimmed, "contoso.com").ContainsKey("C"), "The complement that would give the three back is blank too.");

            // The file says exactly what the screen does: blank wherever the summary served without See PII is null.
            var screen = analysis.Summary.WithoutIndividualData().EmailDomains;
            foreach (var domain in screen)
            {
                var cells = Row(trimmed, domain.Segment);
                foreach (var (column, value) in new[] { ("B", domain.LicensedUsers), ("J", domain.UnlicensedActiveUsers), ("K", domain.RecommendedForLicence) })
                {
                    Assert.AreEqual(value?.ToString(CultureInfo.InvariantCulture), cells.TryGetValue(column, out var cell) ? cell : null,
                        $"{domain.Segment}, column {column}: the workbook and the screen must agree.");
                }
                Assert.AreEqual(domain.CoworkPrimeCandidates?.ToString(CultureInfo.InvariantCulture),
                    CoworkRow(trimmed, domain.Segment).TryGetValue("C", out var cowork) ? cowork : null,
                    $"{domain.Segment}, Cowork column: the workbook and the screen must agree.");
            }

            var full = CopilotAdoptionWorkbook.Build(analysis);
            string Cell(Dictionary<string, string> row, string column) => row.TryGetValue(column, out var cell) ? cell : null;
            Assert.AreEqual("3", Cell(Row(full, "fabrikam.example"), "J"), "With See PII every figure is written, as before.");
            Assert.AreEqual("17", Cell(Row(full, "contoso.com"), "J"));
            Assert.AreEqual("3", Cell(CoworkRow(full, "fabrikam.example"), "C"));
            Assert.AreEqual("5", Cell(CoworkRow(full, "contoso.com"), "C"));
            Assert.IsFalse(SheetCells(full, "Email domains").Any(c => c.Contains("left blank")));
            Assert.AreEqual(3, analysis.Summary.EmailDomains.Single(d => d.Segment == "fabrikam.example").UnlicensedActiveUsers,
                "The cached analysis must never be edited for one reader.");
        }

        [TestMethod]
        public void DepartmentSheet_WithoutSeePii_LeavesOutTheDepartmentTheScreenDoes_AndSaysWhy_AndWithItWritesEveryOne()
        {
            // #844: three of Finance's fifteen seat holders move to a department of their own, too small to list, so the
            // tenant's sixty less the departments listed would be their three. For a reader without See PII the smallest
            // listed department, Finance's twelve, goes from every table too - in the file exactly as on screen.
            var analysis = SyntheticAnalysis();
            foreach (var user in analysis.LicensedUsers.Where(u => u.Department == "Finance").Take(3).ToList())
            {
                user.Department = "Tiny";
            }

            new CopilotAdoptionService(analysis.Summary.Options).FinaliseSummary(analysis);
            var screen = analysis.Summary.WithoutIndividualData();
            Assert.IsFalse(screen.AdoptionByDepartment.Any(r => r.Segment == "Finance"));
            CollectionAssert.Contains(screen.SmallestGroupsWithheld, CopilotAdoptionWithheldBreakdowns.Departments);

            // Every row of the sheet, keyed by column letter, for the rows whose first column names a department.
            List<Dictionary<string, string>> Rows(byte[] workbook, string department)
            {
                string Text(XElement c) => string.Concat(c.Descendants().Where(d => !d.HasElements).Select(d => d.Value));
                string RowOf(XElement c) => Regex.Match((string)c.Attribute("r"), @"\d+$").Value;
                var cells = SheetCellElements(workbook, "Departments and apps");
                return cells.Where(c => Text(c) == department && ((string)c.Attribute("r")).StartsWith("A", StringComparison.Ordinal))
                    .Select(c => cells.Where(other => RowOf(other) == RowOf(c))
                        .ToDictionary(other => Regex.Match((string)other.Attribute("r"), "^[A-Z]+").Value, Text))
                    .ToList();
            }

            var trimmed = CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false);
            var finance = Rows(trimmed, "Finance").Where(r => r.Count >= 3).ToList();
            Assert.AreEqual(1, finance.Count, "Only the side-by-side table still names Finance, for its unlicensed side.");
            Assert.IsFalse(finance.Single().ContainsKey("B"), "Its seat-holder columns are blank, never 0.");
            foreach (var department in screen.AdoptionByDepartment)
            {
                Assert.IsTrue(Rows(trimmed, department.Segment).Any(r => r.TryGetValue("B", out var seats)
                        && seats == department.LicensedUsers.ToString(CultureInfo.InvariantCulture)),
                    $"{department.Segment}: the workbook lists every department the screen does.");
            }

            var text = SheetCells(trimmed, "Departments and apps");
            Assert.IsTrue(text.Any(c => c.Contains("the smallest department it lists is left out too")), "The sheet says why.");

            var full = CopilotAdoptionWorkbook.Build(analysis);
            Assert.IsTrue(Rows(full, "Finance").Any(r => r.TryGetValue("B", out var seats) && seats == "12"),
                "With See PII every department is written, as before.");
            Assert.IsFalse(SheetCells(full, "Departments and apps").Any(c => c.Contains("is left out too")));
            Assert.IsTrue(analysis.Summary.AdoptionByDepartment.Any(r => r.Segment == "Finance"),
                "The cached analysis must never be edited for one reader.");
        }

        [TestMethod]
        public void CoworkSheet_WithoutSeePii_ListsOnlyTheDepartmentsTheScreenDoes_AndSaysWhy_AndWithItListsEveryOne()
        {
            // #844, found in the final review of #884: the Cowork sheet read the cached summary instead of the reader's, so the
            // department the screen leaves out came back in the export. Three of Finance's seat holders move to a department of
            // their own, too small to list, in the licence and the Cowork data alike: 30 seat holders scored for Cowork - Legal
            // 8, the Greek and ampersand departments 7 each, Finance 5, Tiny 3. For a reader without See PII, Finance - the
            // smallest department listed - goes from every view, so 30 less the 22 shown hold Finance's five and Tiny's three;
            // with Finance in the file they would be Tiny's three alone.
            var analysis = SyntheticAnalysis();
            var moved = new HashSet<int>(analysis.LicensedUsers.Where(u => u.Department == "Finance").Take(3).Select(u => u.UserId));
            foreach (var user in analysis.LicensedUsers.Where(u => moved.Contains(u.UserId))) user.Department = "Tiny";
            foreach (var signal in analysis.CoworkSignals.Where(s => moved.Contains(s.UserId))) signal.Department = "Tiny";

            new CopilotAdoptionService(analysis.Summary.Options).FinaliseSummary(analysis);
            var cached = analysis.Summary;
            var screen = cached.WithoutIndividualData();
            Assert.AreEqual(5, cached.CoworkByDepartment.Single(r => r.Segment == "Finance").LicensedUsers, "The control: the cached summary lists Finance.");
            Assert.IsTrue(screen.CoworkReadinessWithheld,
                "The full readiness breakdown is withheld when a small department and its complement can be reconstructed.");
            Assert.IsNull(screen.CoworkScoredUsers);
            Assert.AreEqual(0, screen.CoworkByDepartment.Count);
            Assert.AreEqual(0, screen.CoworkQuadrant.Count);

            // The workbook keeps the sheet and its explanation, but not any part of the withheld breakdown.
            var trimmed = CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false);
            var withheld = SheetCells(trimmed, "Cowork readiness");
            CollectionAssert.Contains(withheld,
                "Readiness figures are withheld because a cohort or its complement could identify fewer than five people. This is not zero potential or zero use.");
            Assert.IsFalse(withheld.Any(c => c == "Finance" || c == "Tiny"));
            Assert.IsFalse(withheld.Contains("Seat holders scored"));

            // With See PII nothing changes: Finance and Tiny remain available in the full breakdown.
            var full = CopilotAdoptionWorkbook.Build(analysis);
            var fullSheet = SheetCells(full, "Cowork readiness");
            Assert.IsTrue(fullSheet.Contains("Finance"));
            Assert.IsTrue(fullSheet.Contains("Tiny"));
            Assert.IsFalse(fullSheet.Any(c => c.Contains("Readiness figures are withheld")));
            Assert.AreEqual(5, cached.CoworkByDepartment.Single(r => r.Segment == "Finance").LicensedUsers,
                "The cached analysis must never be edited for one reader.");
        }

        [TestMethod]
        public void CoworkSheet_WithoutSeePii_WithholdsSmallReadinessFiguresAndExplainsWhy()
        {
            var analysis = CopilotAdoptionCoworkTests.CoworkObservationPopulationAnalysis(0, 0);
            analysis.Summary.CoworkEstablishedUsers = 3;

            var workbook = CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false);
            var cells = SheetCells(workbook, "Cowork readiness");

            Assert.IsTrue(cells.Any(cell => cell.Contains(
                "Readiness figures are withheld because a cohort or its complement could identify fewer than five people.")));
            Assert.IsFalse(cells.Any(cell => cell.Contains("Seat holders scored")));
            Assert.IsFalse(cells.Any(cell => cell == "Established"));
        }

        [TestMethod]
        public void Workbook_SaysWhenItHasBeenNarrowedToOneEmailDomain()
        {
            // A spreadsheet outlives the screen it came from and gets forwarded without that context.
            // A file narrowed to one of several organisations must say so on its own first sheet, or
            // it gets quoted in a licence negotiation as the whole tenant's position.
            var analysis = SyntheticAnalysis();
            var service = new CopilotAdoptionService(analysis.Summary.Options);
            service.FinaliseSummary(analysis);

            var tenantText = SheetText(CopilotAdoptionWorkbook.Build(analysis));
            StringAssert.Contains(tenantText, "Whole tenant");
            Assert.IsFalse(tenantText.Contains("NARROWED TO ONE EMAIL DOMAIN"),
                "An unnarrowed workbook must not carry a scope warning.");

            var scoped = CopilotAdoptionScopeFilter.Apply(
                analysis,
                CopilotAdoptionScope.ForEmailDomain("contoso.com"),
                service.FinaliseSummary);

            var scopedText = SheetText(CopilotAdoptionWorkbook.Build(scoped));

            StringAssert.Contains(scopedText, "NARROWED TO ONE EMAIL DOMAIN: contoso.com");
            StringAssert.Contains(scopedText, "must not be quoted as a "
                + "tenant-wide figure");
            StringAssert.Contains(scopedText, "the agent inventory",
                "The sections that stayed tenant-wide have to be named, not merely counted.");
            StringAssert.Contains(scopedText, "Email domain contoso.com");
        }

        [TestMethod]
        public void Workbook_DoesNotClaimAFilteredViewWasFullyAnalysedWhenItsLicenceHoldersWereBeyondTheCap()
        {
            // The licensed-user analysis stops at its cap by user id, and a filter can select people past it.
            // The view's own warning says how many; the headline sheet said "every licensed user matching the
            // filter was analysed" beside it.
            var analysis = SyntheticAnalysis();
            var summary = analysis.Summary;
            summary.UserFilterDescription = "Department is Sales";
            summary.ScoredUsers = summary.LicensedUsers;
            CopilotAdoptionWarnings.Add(
                summary,
                CopilotAdoptionWarningKeys.ScopedLicensedUsersNotAnalysed,
                new Dictionary<string, object> { { "count", 12 }, { "maxUsers", 50000 } });

            var cells = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Headline figures");

            Assert.IsFalse(cells.Any(c => c.Contains("Every licensed user matching the filter was analysed")));
            Assert.IsTrue(cells.Any(c => c.StartsWith("FEWER THAN THE LICENCE HOLDERS THIS FILTER SELECTS: 12 more")));
            Assert.IsTrue(cells.Any(c => c.Contains("it counts only the licence holders the analysis reached: 12 more")));

            // And the first sheet, which is the one read on its own.
            var report = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Report");
            Assert.IsFalse(report.Any(c => c.StartsWith("Every licensed user")), "The cover sheet must not claim a complete analysis either.");
            Assert.IsTrue(report.Any(c => c.StartsWith("Fewer than the licence holders this filter selects: 12 more")));

            // Nor may its Population row count only the analysed people as the filter's members.
            summary.UnscopedLicensedUsers = summary.LicensedUsers + 500;
            var population = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Report")
                .Single(c => c.StartsWith("Only the people matching the filter"));
            StringAssert.Contains(population, string.Format(
                CultureInfo.InvariantCulture,
                " {0:N0} of the tenant's {1:N0} Copilot licence holders are in it. 12 of them are beyond the analysis limit",
                summary.LicensedUsers + 12,
                summary.LicensedUsers + 500));
        }

        [TestMethod]
        public void Workbook_StillSaysAFilteredViewWasFullyAnalysedWhenItWas()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.UserFilterDescription = "Department is Sales";
            analysis.Summary.ScoredUsers = analysis.Summary.LicensedUsers;

            var cells = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Headline figures");

            Assert.IsTrue(cells.Any(c => c.StartsWith("Every licensed user matching the filter was analysed")));
            Assert.IsFalse(cells.Any(c => c.Contains("beyond the analysis limit")));

            // Complete, but of the filter's people - which the cover sheet says rather than implying the tenant.
            var report = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Report");
            Assert.IsTrue(report.Contains("Every licensed user matching the filter was analysed - not the whole tenant."));
            Assert.IsFalse(report.Contains("Every licensed user was analysed."));
        }

        [TestMethod]
        public void Workbook_CoverSheetSaysEveryoneWasAnalysedOnlyForTheWholeTenant()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.ScoredUsers = analysis.Summary.LicensedUsers;

            var report = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Report");

            Assert.IsTrue(report.Contains("Every licensed user was analysed."));
        }

        [TestMethod]
        public void Workbook_IncludesTheAccountabilityRollup()
        {
            var text = SheetText(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()));

            StringAssert.Contains(text, "Accountability roll-up");
            StringAssert.Contains(text, "Action opportunity");
            StringAssert.Contains(text, "manager@contoso.com");
        }

        /// <summary>
        /// The manager-modelling figures (#641): per department on the department sheet, defined on the
        /// method sheet with the caveat that they are an association and not a cause, and on Snapshot
        /// facts as top-level keys - never keyed by a department name, which is tenant data.
        /// </summary>
        [TestMethod]
        public void Workbook_CarriesManagerModellingByDepartment_WithItsDefinitionsAndCaveat()
        {
            var analysis = SyntheticAnalysis();
            // Ten of the sixty synthetic seat holders manage the other fifty, five each. The fixture
            // names a manager on every row by sign-in name only, so give each row a manager by id.
            foreach (var user in analysis.LicensedUsers)
            {
                user.ManagerUserId = user.UserId < 10 ? (int?)null : user.UserId % 10;
                user.ManagerAccountEnabled = user.ManagerUserId.HasValue ? (bool?)true : null;
            }
            new CopilotAdoptionService(analysis.Summary.Options).FinaliseSummary(analysis);
            Assert.IsNotNull(analysis.Summary.ManagersActivePct, "The control: the fixture has enough managers to publish the figure.");

            var bytes = CopilotAdoptionWorkbook.Build(analysis);

            var departments = SheetCells(bytes, "Departments and apps");
            CollectionAssert.Contains(departments, "Managers using Copilot %");
            CollectionAssert.Contains(departments, "Active % - manager does not");
            CollectionAssert.Contains(departments, "Habit % - uses Copilot, no seat");
            Assert.IsTrue(departments.Any(c => c.Contains("association, not a cause")));

            var firstTable = departments
                .SkipWhile(c => c != "Managers using Copilot %")
                .TakeWhile(c => !c.StartsWith("The same comparison, split by whether the manager holds a Copilot seat", StringComparison.Ordinal))
                .ToList();
            CollectionAssert.Contains(firstTable, "Whole tenant", "The whole population heads the department rows.");
            CollectionAssert.Contains(firstTable, GreekDepartment,
                "The Greek department name must reach the manager table verbatim, as on every other table.");

            var method = string.Join("\n", SheetCells(bytes, "How this is calculated"));
            StringAssert.Contains(method, "Do managers use Copilot themselves?");
            StringAssert.Contains(method, "Managers and their teams: an association, not a cause");
            StringAssert.Contains(method, "managersActivePct = managersActive / managersStatusKnown x 100");
            StringAssert.Contains(method, "Disabled accounts are left out on both sides");
            StringAssert.Contains(method, "Unknown is never counted as not active");

            var facts = SheetCells(bytes, "Snapshot facts");
            foreach (var key in new[] { "managersActivePct", "managersStatusUnknown", "reportsActiveRatePctManagerInactive", "reportsHabitRatePctManagerActiveLicensed", "managerModellingByDepartment.count" })
            {
                CollectionAssert.Contains(facts, key);
            }

            var keys = SheetKeyColumn(bytes);
            Assert.IsFalse(keys.Any(k => k.Contains(GreekDepartment) || k.Contains("Fish & Chips")),
                "A department name is tenant data and must never become a Snapshot facts key.");
        }

        [TestMethod]
        public void Workbook_LeavesSuppressedManagerFiguresBlank_NeverZero()
        {
            // The fixture records no manager by id at all, so nothing can be said about any manager.
            var bytes = CopilotAdoptionWorkbook.Build(SyntheticAnalysis());

            var cells = SheetCells(bytes, "Snapshot facts");
            var index = cells.IndexOf("managersActivePct");
            Assert.AreNotEqual(-1, index);
            Assert.AreNotEqual("0", cells.ElementAtOrDefault(index + 1),
                "With no manager whose use is known the figure is unknown - blank, never a measured 0%.");
        }

        [TestMethod]
        public void SnapshotFacts_WriteTheSectionsTheGlobalFilterWithholdsBlank_NeverZero()
        {
            // Under the administrator's global filter the tenant-wide sections are left out and hold zeros and empty lists
            // (CopilotAdoptionScopeFilter.WithholdTenantSections). Written as they are, a filtered snapshot diffed against
            // an unfiltered one reads as a collapse to zero (#844).
            var analysis = SyntheticAnalysis();
            var unfiltered = SnapshotFactValues(CopilotAdoptionWorkbook.Build(analysis));
            Assert.AreNotEqual(string.Empty, unfiltered["usageByApp.count"], "The control: unfiltered, the section has a figure.");
            Assert.AreNotEqual(string.Empty, unfiltered["agents.knownAgents"]);

            analysis.Summary.WithheldSections = new List<string>
            {
                CopilotAdoptionUnscopedSections.UsageByApp,
                CopilotAdoptionUnscopedSections.TopResourceTypes,
                CopilotAdoptionUnscopedSections.WeeklyTrend,
                CopilotAdoptionUnscopedSections.Agents,
                CopilotAdoptionUnscopedSections.PurchasedSeats,
                CopilotAdoptionUnscopedSections.CoworkCredits,
                CopilotAdoptionUnscopedSections.MicrosoftReport,
            };
            analysis.Summary.UsageByApp = new List<AdoptionCategory>();
            analysis.Summary.TopResourceTypes = new List<AdoptionResourceTypeRow>();
            analysis.Summary.WeeklyTrend = new List<AdoptionSeries>();
            analysis.Summary.WeeklyVolumeTrend = new List<AdoptionSeries>();
            analysis.Summary.Agents = new AgentEstateSummary { HistoryDays = 90 };
            analysis.Summary.CoworkCreditPosition = new CoworkCreditPosition { PerUserCreditsAvailable = true };
            analysis.Summary.SubscribedSkusAvailable = false;
            var filtered = SnapshotFactValues(CopilotAdoptionWorkbook.Build(analysis));

            CollectionAssert.AreEqual(unfiltered.Keys.ToList(), filtered.Keys.ToList(), "The same keys, so the two files still diff.");
            var blanked = filtered.Keys.Where(k => CopilotAdoptionWorkbook.IsWithheldFact(k, analysis.Summary.WithheldSections)).ToList();
            CollectionAssert.IsSubsetOf(
                new[] { "usageByApp.count", "topResourceTypes.count", "weeklyTrend.count", "weeklyVolumeTrend.count", "agents.knownAgents", "agents.activeAgents", "subscribedSkusAvailable", "unlicensed.usageByApp.count" },
                blanked);
            Assert.IsTrue(blanked.Any(k => k.StartsWith("coworkCreditPosition.", StringComparison.Ordinal)));
            foreach (var key in blanked)
            {
                Assert.AreEqual(string.Empty, filtered[key], $"'{key}' is withheld under the global filter: blank, never 0.");
            }

            Assert.AreEqual("90", filtered["agents.historyDays"], "A setting is as true of the narrowed view as of the tenant.");
            Assert.AreNotEqual(string.Empty, filtered["coworkCreditPosition.perUserCreditsAvailable"]);
            Assert.AreEqual(unfiltered["licensedUsers"], filtered["licensedUsers"], "A narrowed figure is written as before.");
        }

        [TestMethod]
        public void Workbook_WithoutIndividualData_NamesNobody_ButKeepsEveryAggregate()
        {
            // The workbook a reader without the portal's See PII permission downloads (#661). An export
            // must never be less redacted than the screen it came from.
            var analysis = SyntheticAnalysis();
            var full = CopilotAdoptionWorkbook.Build(analysis);
            var trimmed = CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false);

            // The control: the fixture really does name people, so the absence below means something.
            StringAssert.Contains(SheetText(full), "user1@contoso.com");
            StringAssert.Contains(SheetText(full), "candidate@contoso.com");

            var text = SheetText(trimmed);
            Assert.IsFalse(text.Contains("@contoso.com"), "No sign-in name, email address or manager may reach this file.");

            var names = WorkbookSheetNames(trimmed);
            CollectionAssert.DoesNotContain(names, "Licensed users");
            CollectionAssert.DoesNotContain(names, "Licence opportunities");
            var missingAggregates = WorkbookSheetNames(full)
                .Except(new[] { "Licensed users", "Licence opportunities" })
                .Except(names)
                .ToArray();
            Assert.AreEqual(0, missingAggregates.Length,
                "Only per-person sheets may be left out: " + string.Join(", ", missingAggregates));

            // Cowork keeps its aggregate sections unless their population floor withholds them, and says why.
            var cowork = SheetCells(trimmed, "Cowork readiness");
            if (analysis.Summary.WithoutIndividualData().CoworkReadinessWithheld)
            {
                CollectionAssert.Contains(cowork,
                    "Readiness figures are withheld because a cohort or its complement could identify fewer than five people. This is not zero potential or zero use.");
                CollectionAssert.DoesNotContain(cowork, "Rollout order by department");
            }
            else
            {
                CollectionAssert.Contains(cowork, "Rollout order by department");
                Assert.IsTrue(cowork.Any(c => c.Contains("needs the See PII permission")));
            }

            // The cover sheet says so, so a reader comparing it with a colleague's full export does not
            // take the missing sheets for missing data.
            Assert.IsTrue(SheetCells(trimmed, "Report").Any(c => c.Contains("not included (needs the See PII permission)")));
            Assert.IsFalse(text.Contains("Accountability roll-up"), "The roll-up's rows are managers when it is grouped by manager.");

            // The method sheet must not send the reader to a sheet this file leaves out...
            var method = SheetCells(trimmed, "How this is calculated");
            Assert.IsTrue(SheetCells(full, "How this is calculated").Any(c => c.Contains("'Licensed users' sheet on")),
                "The control: the full file's method sheet does point at the per-user sheet.");
            foreach (var omitted in new[] { "Licensed users", "Licence opportunities" })
            {
                Assert.IsFalse(method.Any(c => c.Contains(omitted + " sheet shows") || c.Contains("'" + omitted + "' sheet on")),
                    "The method sheet points at the " + omitted + " sheet, which this file leaves out.");
            }

            // ...and what it says about comparing this file with a full export has to hold.
            StringAssert.Contains(string.Join("\n", method), "accountabilityRollup.count");
            var fullFacts = SnapshotFactValues(full);
            var trimmedFacts = SnapshotFactValues(trimmed);
            CollectionAssert.AreEqual(SnapshotFactKeyColumn(full), SnapshotFactKeyColumn(trimmed),
                "Every Snapshot fact key must still be there, in the same order.");
            // The two licence candidates, and the three agent users without a seat, are too few people for a figure (#844).
            bool FewPeople(string key) => Regex.IsMatch(key, @"^licence\w+Estimate(\.|$)|^licenceEstimatesWithheld")
                || new[] { "agents.licensedAgentUsers", "agents.licensedSplitWithheld", "unlicensed.agentUsers", "unlicensed.agentUsersWithheld" }.Contains(key);
            Assert.AreEqual(string.Empty, trimmedFacts["licenceOpportunityEstimate.cohortUsers"]);
            Assert.AreEqual(string.Empty, trimmedFacts["agents.licensedAgentUsers"]);
            var changed = new List<string>();
            foreach (var key in fullFacts.Keys)
            {
                if (key == "accountabilityRollup.count"
                    || key.StartsWith("cowork", StringComparison.Ordinal)
                    || FewPeople(key))
                {
                    continue;
                }
                if (fullFacts[key] != trimmedFacts[key]) changed.Add(key);
            }
            Assert.AreEqual("", string.Join(", ", changed), "An unrelated aggregate changed.");
            Assert.AreEqual("0", trimmedFacts["accountabilityRollup.count"]);
            Assert.AreEqual(SmallGroupWithheldReasons.FewPeople, trimmedFacts["coworkWithoutLicenceWithheld"]);
            Assert.AreEqual(string.Empty, trimmedFacts["coworkWithoutLicenceEstimate.hoursPerMonthHigh"]);
            var reader = analysis.Summary.WithoutIndividualData();
            foreach (var estimate in new[]
            {
                (Key: "coworkNewAdoptionEstimate", Value: reader.CoworkNewAdoptionEstimate),
                (Key: "coworkNonUserCeilingEstimate", Value: reader.CoworkNonUserCeilingEstimate),
            })
            {
                Assert.AreEqual(estimate.Value == null ? string.Empty : fullFacts[estimate.Key + ".hoursPerMonthHigh"],
                    trimmedFacts[estimate.Key + ".hoursPerMonthHigh"]);
            }

            Assert.IsTrue(analysis.Summary.AccountabilityRollup.Count > 0, "The cached analysis must never be edited for one reader.");
        }

        [TestMethod]
        public void LicenceClassification_WithoutSeePii_SaysWhyASmallSeatsIdleCountIsNotShown_NeverZero()
        {
            // #844 G4: the workbook's licence classification is the SKU table on screen, and an export is never less
            // redacted than the screen.
            var analysis = SyntheticAnalysis();
            analysis.Summary.SeatLicenceTypes = new List<LicenceTypeClassification>
            {
                new LicenceTypeClassification { Id = 1, Name = "Microsoft 365 Copilot", SkuPartNumber = "Microsoft_365_Copilot", AssignedUsers = 40, AssignedIdleUsers = 7, IsCopilotSeat = true },
                new LicenceTypeClassification { Id = 2, Name = "Contoso Copilot pilot", SkuPartNumber = "CONTOSO_COPILOT_PILOT", AssignedUsers = 3, AssignedIdleUsers = 2, IsCopilotSeat = true },
                new LicenceTypeClassification { Id = 3, Name = "Microsoft 365 Copilot EDU", SkuPartNumber = "Microsoft_365_Copilot_EDU", AssignedUsers = 9, AssignedIdleUsers = 6, IsCopilotSeat = true },
            };
            string Idle(byte[] workbook, string sku)
            {
                var cells = SheetCells(workbook, "How this is calculated");
                var at = cells.IndexOf(sku);
                Assert.AreNotEqual(-1, at, sku + " is missing from the licence classification.");
                return cells[at + 4]; // SKU, then assigned, purchased, unassigned, and assigned idle.
            }

            var trimmed = CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false);
            Assert.AreEqual("Not shown: fewer than 5 people hold this licence", Idle(trimmed, "CONTOSO_COPILOT_PILOT"));
            Assert.AreEqual("Not shown: with the reclaimable total, it would reveal the figure for a licence fewer than 5 people hold",
                Idle(trimmed, "Microsoft_365_Copilot_EDU"));
            Assert.AreEqual("7", Idle(trimmed, "Microsoft_365_Copilot"));
            Assert.IsTrue(SheetCells(trimmed, "How this is calculated").Any(c => c.Contains("exported without the See PII permission, so 'Assigned idle' is not shown")));

            Assert.AreEqual("2", Idle(CopilotAdoptionWorkbook.Build(analysis), "CONTOSO_COPILOT_PILOT"));
            Assert.AreEqual("2", Idle(CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false, readerSeesPii: true), "CONTOSO_COPILOT_PILOT"),
                "A reader with See PII whose named lists are left out for a past period still has every figure.");
            Assert.AreEqual(2, analysis.Summary.SeatLicenceTypes[1].AssignedIdleUsers, "The cached analysis must never be edited for one reader.");
        }

        [TestMethod]
        public void Workbook_SaysWhatEachResourceTypeValueActuallyDescribes()
        {
            // Issue #468: the workbook used to introduce these rows as "what Copilot grounded its
            // answers in", which is false for CITATION - the value that is usually the biggest row.
            // The exported sheet has to carry the same classification the portal shows, or the two
            // deliverables tell an admin different things about the same numbers.
            //
            // The expected labels are written out literally rather than read back from KindLabel:
            // deriving them from the same method production uses would make this test pass even if
            // the two kinds' labels were swapped.
            var lines = SheetText(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()))
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .ToList();

            // Scope the search to the resource-type table. Searching the whole flattened workbook
            // would still pass today, but would silently start checking the wrong cell the moment
            // another table gained a "Kind" header or a "docx" row.
            var tableStart = lines.IndexOf("Resource type");
            Assert.AreNotEqual(-1, tableStart, "The resource-type table is missing from the workbook.");
            var table = lines.Skip(tableStart).ToList();

            AssertFollowedBy(table, "Resource type", "Kind");
            AssertFollowedBy(table, "Kind", "References");
            AssertFollowedBy(table, "CITATION", "How it was used");
            AssertFollowedBy(table, "docx", "Tenant content");
        }

        /// <summary>
        /// The workbook, like the page, reports seats and people rather than money.
        /// </summary>
        /// <remarks>
        /// It used to carry an "Idle spend exposure" row and the seat prices behind it, derived from
        /// prices typed into the page header. Those were withdrawn: a typed-in price is not a source of
        /// truth about what a tenant pays, and a workbook cell is exactly where such a figure gets
        /// re-used as though it were. The time-saved estimates - licence and Cowork, both in hours - are
        /// the only value estimates this report makes.
        /// </remarks>
        [TestMethod]
        public void Workbook_QuotesNoMoney()
        {
            var text = SheetText(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()));

            foreach (var banned in new[] { "Idle spend", "Seat price used", "reducible at renewal", "Currency" })
            {
                Assert.IsFalse(
                    text.IndexOf(banned, StringComparison.OrdinalIgnoreCase) >= 0,
                    $"The Copilot Adoption workbook must not contain '{banned}'.");
            }

            // The seat inventory itself is still reported - those are counts, not prices.
            StringAssert.Contains(text, "Purchased Copilot seats");
        }

        [TestMethod]
        public void Workbook_SeatHolderAssumptionsDescribeMeetingContextsNotRecapActions()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.SeatHolderTimeSavedEstimate =
                CopilotAdoptionScoring.ModelSeatHolderTimeSaved(12, 0, 0, 0, 4, 0, analysis.Summary.Options);
            var text = string.Join(" ", SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Seat holders time saved"));

            StringAssert.Contains(text, "meetings with Copilot context, counted once per person");
            StringAssert.Contains(text, "does not identify a recap or summarisation action");
            StringAssert.Contains(text, "Teams meeting contexts a month");
            StringAssert.Contains(text, "Minutes per person-meeting context");
            Assert.IsFalse(text.Contains("Teams meeting recap or summarise actions"));
            Assert.IsFalse(text.Contains("Teams meeting actions a month"));
        }

        [TestMethod]
        public void Workbook_SeatHolderEstimateIsAggregateOnly()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.SeatHolderTimeSavedEstimate = CopilotAdoptionScoring.ModelSeatHolderTimeSaved(12, 2, 100, 30, 3, 50, analysis.Summary.Options);
            analysis.Summary.SeatHolderTimeSavedEstimate.ByDepartment.Add(new SeatHolderTimeSavedSegment
            {
                Segment = "Finance",
                CohortUsers = 12,
                HoursPerMonthHigh = 14,
            });

            var cells = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Seat holders time saved");
            Assert.IsFalse(cells.Any(c => c.IndexOf("@contoso.com", StringComparison.OrdinalIgnoreCase) >= 0),
                "The realised-value estimate sheet must not name people.");
            Assert.IsFalse(cells.Any(c => c.IndexOf("User principal name", StringComparison.OrdinalIgnoreCase) >= 0
                                      || c.IndexOf("User ID", StringComparison.OrdinalIgnoreCase) >= 0),
                "The realised-value estimate sheet must not carry per-person identifiers.");

            var licensedCsv = CsvSerialiser.ToCsv(analysis.LicensedUsers, CopilotAdoptionExports.LicensedUserColumns(false, string.Empty));
            var opportunityCsv = CsvSerialiser.ToCsv(analysis.Opportunities, CopilotAdoptionExports.LicenceOpportunityColumns(false, string.Empty));
            var coworkCsv = CsvSerialiser.ToCsv(analysis.CoworkReadiness, CopilotAdoptionExports.CoworkReadinessColumns());
            foreach (var csv in new[] { licensedCsv, opportunityCsv, coworkCsv })
            {
                Assert.IsFalse(csv.IndexOf("Modelled hours", StringComparison.OrdinalIgnoreCase) >= 0
                            || csv.IndexOf("time saved", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Per-person CSV exports must not grow a per-user modelled-hours column.");
            }
        }

        /// <summary>
        /// The Cowork tab's headline quotes two cohorts - the people ready for Cowork now and every Copilot
        /// seat holder - so the workbook has to carry both, with the working that turns the work people
        /// already do into hours: kind by kind, as the calculator on the tab shows it.
        /// </summary>
        [TestMethod]
        public void Workbook_CoworkEstimateCarriesBothCohortsAndItsWorking()
        {
            var analysis = SyntheticAnalysis();
            var cells = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Cowork estimate (modelled)");

            var expectedRows = new List<string>
            {
                "Ready candidates - no observed use", "All eligible non-users", "People covered", "People modelled from their own work",
                "Pieces of work handed to Cowork a month",
                "CHECKING THE SHARES AFTER A PILOT", "Pieces of work handed to Cowork a month per person",
                "Cowork hours a month (low)", "Cowork hours a month (high)",
            };
            foreach (var activity in CoworkActivities.All)
            {
                expectedRows.Add(activity.Label + " - done by hand a month (observed)");
                expectedRows.Add(activity.Label + " - share handed to Cowork (assumption)");
                expectedRows.Add(activity.Label + " - minutes saved on each (assumption)");
                expectedRows.Add(activity.Label + " - handed to Cowork a month");
                expectedRows.Add(activity.Label + " - hours a month (high)");
            }

            foreach (var expected in expectedRows)
            {
                CollectionAssert.Contains(cells, expected, $"The estimate sheet is missing '{expected}'.");
            }

            CollectionAssert.DoesNotContain(cells, "Cowork tasks a month for each person projected",
                "The flat tasks-a-person projection is gone: everyone is modelled from their own work.");

            // #692: Cowork task counts are not available to this product, so nothing on the sheet is an
            // observed task, and the pilot check names Microsoft's report only as something to read by hand.
            foreach (var retired in new[]
            {
                "People with Cowork tasks (observed)", "Cowork tasks a month (observed)",
                "Minutes saved per Cowork task (assumption)", "Hours a month from these tasks (high)",
                "Cowork tasks a month per person already running them (observed)",
            })
            {
                CollectionAssert.DoesNotContain(cells, retired, $"'{retired}' needs Cowork task counts the product cannot read.");
            }

            var pilotCheck = cells.Single(c => c.StartsWith("MODELLED. After a pilot", StringComparison.Ordinal));
            StringAssert.Contains(pilotCheck, "Microsoft 365 admin centre (Copilot > Cowork > Usage)");
            StringAssert.Contains(pilotCheck, "This product does not import that report.");

            var ready = analysis.Summary.CoworkNewAdoptionEstimate;
            var full = analysis.Summary.CoworkNonUserCeilingEstimate;
            Assert.IsTrue(full.CohortUsers > 0, "The synthetic analysis must exercise the full-adoption cohort.");
            Assert.IsTrue(analysis.Summary.CoworkEstablishedUsers + analysis.Summary.CoworkTriallingUsers > 0,
                "The synthetic analysis includes existing users so their exclusion is exercised.");
            AssertFollowedBy(cells, "People covered", ready.CohortUsers.ToString(CultureInfo.InvariantCulture));
            AssertFollowedBy(cells, "People modelled from their own work", ready.CohortUsers.ToString(CultureInfo.InvariantCulture));
            AssertFollowedBy(cells, "Cowork hours a month (high)", ready.HoursPerMonthHigh.ToString(CultureInfo.InvariantCulture));

            // Kind by kind, the hours add up to the headline - the same split the portal draws.
            var byActivity = CopilotAdoptionScoring.CoworkHoursByActivity(full, analysis.Summary.Options);
            Assert.AreEqual(full.HoursPerMonthHigh, byActivity.Sum(), "The parts must add up to the total.");
            AssertFollowedBy(cells, "Send email - done by hand a month (observed)",
                CopilotAdoptionScoring.CoworkVolume(ready, CoworkActivities.SendEmail).ToString(CultureInfo.InvariantCulture));
            Assert.IsTrue(cells.Any(c => c.StartsWith("Assumptions: the product defaults", StringComparison.Ordinal)),
                "An uncustomised export must say its assumptions are the product defaults.");
        }

        /// <summary>
        /// #692: the product never reads Microsoft's Cowork usage report, so no sheet may carry a figure only
        /// that report has - tasks, the scheduled/user-initiated split, automation, retention - and where a
        /// sheet names the report at all, it is as something to read by hand in the Microsoft 365 admin centre.
        /// </summary>
        [TestMethod]
        public void Workbook_CarriesNoReportSourcedCoworkFigure()
        {
            var bytes = CopilotAdoptionWorkbook.Build(SyntheticAnalysis());

            foreach (var sheet in WorkbookSheetNames(bytes))
            {
                foreach (var cell in SheetCells(bytes, sheet))
                {
                    // Guidance on what an admin can read for themselves in the admin centre may name these
                    // figures, provided it says the product does not import them; nothing else may.
                    var manualGuidance = cell.IndexOf("does not import", StringComparison.OrdinalIgnoreCase) >= 0;

                    foreach (var banned in new[]
                    {
                        "Scheduled tasks", "User-initiated tasks", "Automation %", "Retention %", "Retained users",
                        "COWORK TASKS ALREADY RUNNING", "People with Cowork tasks", "Credits per Cowork task",
                        "Cowork tasks in Microsoft's report", "retained only for reconciliation",
                    })
                    {
                        Assert.IsFalse(!manualGuidance && cell.IndexOf(banned, StringComparison.OrdinalIgnoreCase) >= 0,
                            $"Sheet '{sheet}' carries the report-sourced '{banned}': {cell}");
                    }

                    if (cell.IndexOf("Cowork usage report", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        StringAssert.Contains(cell, "Microsoft 365 admin centre (Copilot > Cowork > Usage)",
                            $"Sheet '{sheet}' names the Cowork usage report without saying where to read it by hand.");
                        StringAssert.Contains(cell, "does not import",
                            $"Sheet '{sheet}' names the Cowork usage report without saying the product does not import it.");
                    }
                }
            }
        }

        /// <summary>
        /// The Cowork sheet justifies Copilot Credits, and nothing on it may be Copilot's: its people
        /// already hold a licence, and the time the licence gives back is not Cowork's to claim.
        /// </summary>
        [TestMethod]
        public void Workbook_CoworkEstimateIsCoworkOnly_AndSaysItIsUnmeasured()
        {
            var cells = SheetCells(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()), "Cowork estimate (modelled)");

            foreach (var copilotRow in new[]
            {
                "Meetings a month (observed)", "Minutes saved per meeting (assumption)",
                "Minutes saved per email (assumption)", "Minutes saved per document (assumption)",
                "Copilot hours a month (high)", "TOTAL - Copilot plus Cowork",
            })
            {
                CollectionAssert.DoesNotContain(cells, copilotRow,
                    $"'{copilotRow}' is Copilot's, and belongs on the licence estimate, not the Cowork one.");
            }

            Assert.IsTrue(cells.Any(c => c.StartsWith("ASSUMPTION - NO PUBLISHED STUDY", StringComparison.Ordinal)),
                "The minutes and shares must be labelled as resting on no published study.");
            Assert.IsTrue(cells.Any(c => c.IndexOf("Cowork's increment over Copilot alone", StringComparison.Ordinal) >= 0),
                "The sheet must say the minutes are what Cowork adds on top of Copilot.");
            Assert.IsFalse(cells.Any(c => c.IndexOf("Copilot and Cowork together", StringComparison.Ordinal) >= 0),
                "Copilot's evidence must not be presented as Cowork's.");
        }

        /// <summary>
        /// The licence estimate sizes the purchase the "Licence opportunities" sheet lists, so it sits
        /// beside it, covers the recommended candidates, and sets the ones already using Copilot Chat
        /// apart.
        /// </summary>
        [TestMethod]
        public void Workbook_LicenceEstimateSizesTheRecommendedCandidates()
        {
            var analysis = SyntheticAnalysis();
            var bytes = CopilotAdoptionWorkbook.Build(analysis);
            var names = WorkbookSheetNames(bytes);

            Assert.AreEqual(names.IndexOf("Licence opportunities") + 1, names.IndexOf("Licence estimate (modelled)"),
                "The estimate belongs directly after the list it sizes.");

            var cells = SheetCells(bytes, "Licence estimate (modelled)");
            foreach (var expected in new[]
            {
                "Recommended for a licence", "Already using Copilot Chat", "Every licence candidate", "People covered",
                "Meetings a month (observed)", "Emails a month (observed)", "Document touches a month (observed)",
                "Minutes saved per meeting (assumption)", "Minutes saved per email (assumption)",
                "Minutes saved per document (assumption)", "Hours a month - meetings", "Hours a month - email",
                "Hours a month - documents", "Modelled hours a month (low)", "Modelled hours a month (high)",
            })
            {
                CollectionAssert.Contains(cells, expected, $"The licence estimate sheet is missing '{expected}'.");
            }

            var recommended = analysis.Summary.LicenceOpportunityEstimate;
            var chatUsers = analysis.Summary.LicenceChatUsersEstimate;
            var allCandidates = analysis.Summary.LicenceAllCandidatesEstimate;
            Assert.AreEqual(2, recommended.CohortUsers, "The synthetic analysis recommends two candidates.");
            Assert.AreEqual(1, chatUsers.CohortUsers, "Only one of them already uses Copilot Chat.");
            Assert.AreEqual(2, allCandidates.CohortUsers, "Both of its candidates are recommended.");
            AssertFollowedBy(cells, "People covered", "2");
            var covered = cells.IndexOf("People covered");
            Assert.AreEqual("1", cells[covered + 2], "The second column is the candidates already using Copilot Chat.");
            Assert.AreEqual("2", cells[covered + 3], "The third column is every licence candidate.");
            CollectionAssert.Contains(cells, recommended.HoursPerMonthHigh.ToString(CultureInfo.InvariantCulture));
            Assert.IsTrue(cells.Any(c => c.StartsWith("Assumptions: the product defaults", StringComparison.Ordinal)));
            Assert.IsTrue(cells.Any(c => c.StartsWith("Assumes Microsoft 365 Copilot saves", StringComparison.Ordinal)),
                "The Copilot minutes are stated beside the hours they produce.");
        }

        [TestMethod]
        public void Workbook_PartialActivityKeepsEveryCohort_AndTheCaveatUnderCustomAssumptions()
        {
            var analysis = SyntheticAnalysis();
            analysis.Opportunities.Single(c => c.UnlicensedCopilotInteractions == 0).EmailsRead = null;
            new CopilotAdoptionService(analysis.Summary.Options).FinaliseSummary(analysis);
            var book = CopilotAdoptionWorkbook.Build(analysis, new TimeSavedOverrides { MinutesSavedPerMeeting = 0 });
            CollectionAssert.Contains(WorkbookSheetNames(book), "Licence estimate (modelled)");
            var cells = SheetCellElements(book, "Licence estimate (modelled)");
            foreach (var label in new[] { "People covered", "Meetings a month (observed)", "Minutes saved per meeting (assumption)",
                "Lower bound (share of every assumption)", "Hours a month - meetings", "Modelled hours a month (high)" })
            {
                var row = cells.Single(c => c.Value == label).Parent;
                XElement Column(string column) => row.Elements().SingleOrDefault(c => ((string)c.Attribute("r"))?.StartsWith(column) == true);
                foreach (var partial in new[] { "B", "D" })
                {
                    var cell = Column(partial);
                    var partialValue = (string)cell?.Element(cell.Name.Namespace + "v");
                    Assert.IsNotNull(partialValue, label + " " + partial);
                    if (label == "People covered") Assert.AreEqual("2", partialValue);
                    if (label == "Minutes saved per meeting (assumption)" || label == "Hours a month - meetings")
                        Assert.AreEqual("0", partialValue, label);
                }
                var chat = Column("C");
                var value = (string)chat?.Element(chat.Name.Namespace + "v");
                Assert.IsNotNull(value, label);
                if (label == "People covered") Assert.AreEqual("1", value);
                if (label == "Minutes saved per meeting (assumption)" || label == "Hours a month - meetings")
                    Assert.AreEqual("0", value, label);
            }
            Assert.IsTrue(cells.Any(c => c.Value.StartsWith("Assumes Microsoft 365 Copilot saves 0 minutes per meeting")));
            Assert.IsTrue(cells.Any(c => c.Value == CopilotAdoptionScoring.PartialLicenceEstimateAssumption),
                "The partial-data caveat must survive restating under custom assumptions.");
        }

        [TestMethod]
        public void Workbook_WritesNoLicenceEstimate_WhenThereAreNoCandidates()
        {
            var analysis = SyntheticAnalysis();
            analysis.Opportunities.Clear();
            new CopilotAdoptionService().FinaliseSummary(analysis);

            CollectionAssert.DoesNotContain(
                WorkbookSheetNames(CopilotAdoptionWorkbook.Build(analysis)),
                "Licence estimate (modelled)",
                "An empty cohort is not a finding, and must not be written as a modelled zero.");
        }

        /// <summary>
        /// The customer the portal's "all candidates" option exists for: nobody uses Microsoft 365 heavily
        /// enough to be recommended. The portal still models every candidate, so the workbook downloaded
        /// from it has to carry the same figure - it used to leave the licence estimate out altogether.
        /// </summary>
        [TestMethod]
        public void Workbook_LicenceEstimateModelsEveryCandidate_WhenNobodyIsRecommended()
        {
            var analysis = SyntheticAnalysis();
            analysis.Opportunities.Clear();
            analysis.Opportunities.Add(CopilotAdoptionScoring.ScoreOpportunity(
                new UnlicensedUserSignalRow
                {
                    UserId = 5100,
                    UserPrincipalName = "light.user@contoso.com",
                    Department = GreekDepartment,
                    TeamsMessages = 4,
                    TeamsMeetings = 1,
                    EmailsSent = 2,
                    EmailsRead = 5,
                    FilesViewedOrEdited = 1,
                },
                analysis.Summary.Options));
            new CopilotAdoptionService().FinaliseSummary(analysis);

            Assert.AreEqual(0, analysis.Summary.RecommendedForLicence, "The fixture must recommend nobody.");
            var allCandidates = analysis.Summary.LicenceAllCandidatesEstimate;
            Assert.AreEqual(1, allCandidates.CohortUsers);
            Assert.IsTrue(allCandidates.HoursPerMonthHigh > 0, "The fixture must model some time.");

            var bytes = CopilotAdoptionWorkbook.Build(analysis);
            CollectionAssert.Contains(WorkbookSheetNames(bytes), "Licence estimate (modelled)",
                "Nobody recommended must no longer mean no licence estimate: every candidate is still modelled.");

            var cells = SheetCells(bytes, "Licence estimate (modelled)");
            var covered = cells.IndexOf("People covered");
            Assert.AreEqual("0", cells[covered + 1], "Nobody is recommended.");
            Assert.AreEqual("0", cells[covered + 2], "So nobody recommended already uses Copilot Chat.");
            Assert.AreEqual("1", cells[covered + 3], "Every licence candidate.");

            var high = cells.IndexOf("Modelled hours a month (high)");
            Assert.AreEqual(allCandidates.HoursPerMonthHigh.ToString(CultureInfo.InvariantCulture), cells[high + 3]);
            var low = cells.IndexOf("Modelled hours a month (low)");
            Assert.AreEqual(allCandidates.HoursPerMonthLow.ToString(CultureInfo.InvariantCulture), cells[low + 3]);

            Assert.IsTrue(cells.Any(c => c.Contains(
                    "licence candidate - everyone without a licence who used Microsoft 365 or Copilot Chat in the period, recommended or not -")),
                "The assumptions must describe every candidate as such, not as recommended.");
            Assert.IsFalse(cells.Any(c => c.Contains("recommended licence candidate")),
                "Nobody is recommended, so no assumption may describe the volumes as the recommended people's.");
        }

        /// <summary>
        /// A reader's own time-saved figures live in their browser only, so an export from a customised page
        /// has to carry them - or the workbook models different hours from the screen it came from.
        /// </summary>
        [TestMethod]
        public void Workbook_AppliesThePortalsTimeSavedFigures_WithoutTouchingTheCachedAnalysis()
        {
            var analysis = SyntheticAnalysis();
            var cachedCoworkHours = analysis.Summary.CoworkNonUserCeilingEstimate.HoursPerMonthHigh;
            var cachedLicenceHours = analysis.Summary.LicenceOpportunityEstimate.HoursPerMonthHigh;
            var overrides = new TimeSavedOverrides { MinutesSavedPerMeeting = 50 };
            overrides.CoworkShares[CoworkActivities.SendEmail] = 0.5;
            overrides.CoworkMinutes[CoworkActivities.SendEmail] = 20;

            var standard = CopilotAdoptionWorkbook.Build(analysis);
            var customised = CopilotAdoptionWorkbook.Build(analysis, overrides);
            var model = overrides.ApplyTo(analysis.Summary.Options);

            // The Copilot minutes restate the licence estimate...
            var licence = analysis.Summary.LicenceOpportunityEstimate;
            var expectedLicence = CopilotAdoptionScoring.ModelLicenceValue(
                licence.CohortUsers, licence.AddressableMeetings, licence.AddressableMailThreads,
                licence.AddressableDocuments, model);
            Assert.AreNotEqual(cachedLicenceHours, expectedLicence.HoursPerMonthHigh, "The test must change the licence hours.");

            var licenceCells = SheetCells(customised, "Licence estimate (modelled)");
            CollectionAssert.Contains(licenceCells, expectedLicence.HoursPerMonthHigh.ToString(CultureInfo.InvariantCulture),
                "The licence estimate must be restated under the reader's minutes.");
            Assert.IsTrue(licenceCells.Any(c => c.StartsWith("ASSUMPTIONS ENTERED IN THE PORTAL", StringComparison.Ordinal)));

            // ...and the email share and minutes restate the Cowork estimate, from its published inputs.
            var full = analysis.Summary.CoworkNonUserCeilingEstimate;
            var inputs = new CoworkTaskInputs();
            foreach (var activity in CoworkActivities.All)
            {
                inputs.ActivityVolumes[activity.Key] = CopilotAdoptionScoring.CoworkVolume(full, activity.Key);
            }

            var expectedCowork = CopilotAdoptionScoring.ModelCoworkValue(full.CohortUsers, model, inputs);
            Assert.AreNotEqual(cachedCoworkHours, expectedCowork.HoursPerMonthHigh, "The test must change the Cowork hours.");

            var coworkCells = SheetCells(customised, "Cowork estimate (modelled)");
            AssertFollowedBy(coworkCells, "Cowork hours a month (high)",
                CopilotAdoptionScoring.ModelCoworkValue(
                    analysis.Summary.CoworkNewAdoptionEstimate.CohortUsers,
                    model,
                    InputsOf(analysis.Summary.CoworkNewAdoptionEstimate)).HoursPerMonthHigh.ToString(CultureInfo.InvariantCulture));
            CollectionAssert.Contains(coworkCells, expectedCowork.HoursPerMonthHigh.ToString(CultureInfo.InvariantCulture),
                "The Cowork estimate must be restated under the reader's share and minutes.");
            Assert.IsTrue(coworkCells.Any(c => c.StartsWith("ASSUMPTIONS ENTERED IN THE PORTAL", StringComparison.Ordinal)),
                "A customised export must say its figures came from the portal, not from the product.");

            // Nothing the next caller reads may have moved: the analysis is cached and shared.
            Assert.AreEqual(5d, analysis.Summary.Options.CopilotMinutesSavedPerMeeting);
            Assert.AreEqual(0.05d, analysis.Summary.Options.CoworkSendEmailShare);
            Assert.AreEqual(cachedCoworkHours, analysis.Summary.CoworkNonUserCeilingEstimate.HoursPerMonthHigh);
            Assert.AreEqual(cachedLicenceHours, analysis.Summary.LicenceOpportunityEstimate.HoursPerMonthHigh);

            // The Settings sheet records the reader's figure against the same key, on the same row, so two
            // exports still line up for a lookup.
            var settings = SheetCells(customised, "Settings");
            Assert.IsTrue(settings.Any(c => c.EndsWith("entered in the portal for this export; the product default is 5", StringComparison.Ordinal)));
            AssertFollowedBy(settings, "copilotMinutesSavedPerMeeting", "50");
            AssertFollowedBy(settings, "coworkSendEmailShare", "0.5");
            AssertFollowedBy(settings, "coworkSendEmailMinutes", "20");
            CollectionAssert.AreEqual(SettingKeys(standard), SettingKeys(customised),
                "A customised export must have exactly the same Settings rows, in the same order.");
        }

        private static CoworkTaskInputs InputsOf(CoworkValueEstimate estimate)
        {
            var inputs = new CoworkTaskInputs();
            foreach (var activity in CoworkActivities.All)
            {
                inputs.ActivityVolumes[activity.Key] = CopilotAdoptionScoring.CoworkVolume(estimate, activity.Key);
            }
            return inputs;
        }

        [TestMethod]
        public void Workbook_NewAdoptionUnavailable_DoesNotSubstituteLegacyHours_AndKeepsObservedFacts()
        {
            var analysis = SyntheticAnalysis();
            analysis.Summary.DataSources.AuditHistoryStartUtc = null;
            new CopilotAdoptionService().FinaliseSummary(analysis);
            Assert.IsTrue(analysis.Summary.CoworkValueEstimate.HoursPerMonthHigh > 0, "The legacy forecast is a nonzero control.");
            var bytes = CopilotAdoptionWorkbook.Build(analysis);
            var forecast = SheetCells(bytes, "Cowork estimate (modelled)");
            CollectionAssert.Contains(forecast, "Unavailable");
            CollectionAssert.DoesNotContain(forecast, "Cowork hours a month (high)");
            var observed = SheetCells(bytes, "Cowork observed use");
            AssertFollowedBy(observed, "People with observed Cowork use",
                analysis.Summary.CoworkObservedUsage.Users.Value.ToString(CultureInfo.InvariantCulture));
            AssertFollowedBy(observed, "Existing-user assisted hours", "Not estimated");
            Assert.IsTrue(observed.Any(c => c.Contains("Conversation/task coverage")));
        }

        [TestMethod]
        public void Workbook_NewAdoptionPrivacyFloor_LeavesWithheldHoursBlank_NotZero()
        {
            var analysis = CopilotAdoptionCoworkTests.JointCoworkCohortAnalysis(
                0, 0, readyCandidates: 4, otherNonUsers: 6);
            var cached = analysis.Summary.CoworkNewAdoptionEstimate;
            var bytes = CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false);
            var facts = SnapshotFactValues(bytes);
            Assert.AreEqual(string.Empty, facts["coworkNewAdoptionEstimate.hoursPerMonthHigh"]);
            Assert.AreEqual(string.Empty, facts["coworkNonUserCeilingEstimate.hoursPerMonthHigh"],
                "Both new forecasts are withheld so the remaining one cannot reconstruct the small cohort.");
            var cells = SheetCells(bytes, "Cowork estimate (modelled)");
            CollectionAssert.Contains(cells, "Unavailable");
            CollectionAssert.DoesNotContain(cells, "Cowork hours a month (high)");
            Assert.AreSame(cached, analysis.Summary.CoworkNewAdoptionEstimate, "The cached estimate cannot be replaced.");
            Assert.AreEqual(4, cached.CohortUsers);
        }

        [DataTestMethod]
        [DataRow(1, 0, 5)]
        [DataRow(0, 0, 1)]
        [DataRow(4, 1, 5)]
        public void Workbook_JointCoworkForecastsCannotReconstructWithheldPopulations(
            int disabledNonUsers, int disabledObserved, int readyCandidates)
        {
            var analysis = CopilotAdoptionCoworkTests.JointCoworkCohortAnalysis(
                disabledNonUsers, disabledObserved, readyCandidates: readyCandidates, disabledNonUsersReady: false);
            var cached = analysis.Summary.CoworkNonUserCeilingEstimate;
            var full = CopilotAdoptionWorkbook.Build(analysis);
            var trimmed = CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false);
            var fullFacts = SnapshotFactValues(full);
            var facts = SnapshotFactValues(trimmed);
            const string volume = ".activities.sendEmail";
            Assert.AreNotEqual(string.Empty, fullFacts["coworkNonUserCeilingEstimate" + volume]);
            Assert.AreEqual(string.Empty, facts["coworkNonUserCeilingEstimate" + volume],
                "Snapshot facts must not bypass the joint-cohort privacy floor.");
            Assert.AreEqual(string.Empty, facts["coworkNonUserCeilingEstimate.hoursPerMonthHigh"]);
            Assert.AreEqual(string.Empty, facts["coworkValueEstimate" + volume],
                "The legacy estimate is withheld with readiness figures when the same cohorts could reconstruct a small group.");
            Assert.AreEqual(string.Empty, facts["coworkFullRolloutEstimate" + volume],
                "The full-rollout estimate is withheld with readiness figures when the same cohorts could reconstruct a small group.");
            Assert.AreEqual(string.Empty, facts["coworkNewAdoptionEstimate" + volume]);
            Assert.AreEqual(string.Empty, facts["coworkNewAdoptionEstimate.hoursPerMonthHigh"]);
            var cells = SheetCells(trimmed, "Cowork estimate (modelled)");
            CollectionAssert.Contains(cells, "Unavailable");
            CollectionAssert.DoesNotContain(cells, "Cowork hours a month (high)");
            Assert.AreSame(cached, analysis.Summary.CoworkNonUserCeilingEstimate,
                "A See PII reader must still get the unmodified forecast.");
        }

        [DataTestMethod]
        [DataRow(1, 0)]
        [DataRow(1, 1)]
        public void Workbook_CoworkObservationsCannotExposeAFewUnmatchedLicensedAuditUsers(
            int excludedUsers, int assessedOnlyUsers)
        {
            var analysis = CopilotAdoptionCoworkTests.CoworkObservationPopulationAnalysis(excludedUsers, assessedOnlyUsers);
            var full = SnapshotFactValues(CopilotAdoptionWorkbook.Build(analysis));
            var bytes = CopilotAdoptionWorkbook.Build(analysis, includeIndividualData: false);
            var facts = SnapshotFactValues(bytes);
            Assert.AreNotEqual(string.Empty, full["coworkInteractions"],
                "The control: the full export contains the audit total.");
            Assert.AreEqual(string.Empty, facts["coworkInteractions"],
                "The legacy audit total is withheld when unmatched users could identify a small group.");
            Assert.AreEqual(string.Empty, facts["coworkObservedUsage.users"]);
            Assert.AreEqual(string.Empty, facts["coworkObservedUsage.interactions"]);
            Assert.IsFalse(facts.Keys.Any(key => key.IndexOf("auditPopulationParts", StringComparison.OrdinalIgnoreCase) >= 0));
            var cells = SheetCells(bytes, "Cowork observed use");
            CollectionAssert.Contains(cells, "Unavailable");
            CollectionAssert.DoesNotContain(cells, "Cowork audit interactions");
            Assert.IsTrue(analysis.Summary.CoworkObservedUsage.Available);
        }

        [TestMethod]
        public void Workbook_SeparateLicensingScenarioUsesThePortalsOwnCoworkAssumptions()
        {
            var analysis = SyntheticAnalysis();
            var inputs = new CoworkTaskInputs { ActivityVolumes = { [CoworkActivities.SendEmail] = 1000 } };
            analysis.Summary.CoworkWithoutLicenceEstimate = CopilotAdoptionScoring.ModelCoworkValue(
                10, analysis.Summary.Options, inputs, CoworkEstimateCohort.WithoutLicence);
            var own = new TimeSavedOverrides();
            own.CoworkShares[CoworkActivities.SendEmail] = 0.5;
            own.CoworkMinutes[CoworkActivities.SendEmail] = 12;
            var cells = SheetCells(CopilotAdoptionWorkbook.Build(analysis, own), "Cowork licensing scenario");
            AssertFollowedBy(cells, "Cowork hours a month (high)", "100");
            Assert.IsTrue(cells.Any(c => c.Contains("not the observed-use adoption split")));
            Assert.IsTrue(cells.Any(c => c.Contains("Unknown Cowork spend is not zero")));
        }

        /// <summary>
        /// Each estimate sheet says it was customised only when the figures IT uses were changed. A reader
        /// who changed only a Cowork share has not touched the case for a licence, and a sheet that
        /// claimed otherwise would send a reviewer hunting for a change that is not there.
        /// </summary>
        [TestMethod]
        public void Workbook_OnlyTheEstimateWhoseFiguresChangedSaysItWasCustomised()
        {
            var analysis = SyntheticAnalysis();
            var coworkFigures = new TimeSavedOverrides();
            coworkFigures.CoworkShares[CoworkActivities.OrganiseMeetings] = 0.4;
            var coworkOnly = CopilotAdoptionWorkbook.Build(analysis, coworkFigures);

            Assert.IsTrue(SheetCells(coworkOnly, "Cowork estimate (modelled)")
                .Any(c => c.StartsWith("ASSUMPTIONS ENTERED IN THE PORTAL", StringComparison.Ordinal)));
            Assert.IsTrue(SheetCells(coworkOnly, "Licence estimate (modelled)")
                .Any(c => c.StartsWith("Assumptions: the product defaults", StringComparison.Ordinal)));

            var licenceOnly = CopilotAdoptionWorkbook.Build(analysis, new TimeSavedOverrides { MinutesSavedPerDocument = 3 });

            Assert.IsTrue(SheetCells(licenceOnly, "Licence estimate (modelled)")
                .Any(c => c.StartsWith("ASSUMPTIONS ENTERED IN THE PORTAL", StringComparison.Ordinal)));
            Assert.IsTrue(SheetCells(licenceOnly, "Cowork estimate (modelled)")
                .Any(c => c.StartsWith("Assumptions: the product defaults", StringComparison.Ordinal)));
        }

        /// <summary>
        /// The export is restated from the published inputs. Under the product defaults that must give
        /// back exactly the published hours for both cohorts - the property that lets an uncustomised page
        /// and its workbook agree to the hour.
        /// </summary>
        [TestMethod]
        public void Workbook_RestatesTheCoworkEstimateToThePublishedHour_UnderTheDefaults()
        {
            var analysis = SyntheticAnalysis();
            var cells = SheetCells(CopilotAdoptionWorkbook.Build(analysis), "Cowork estimate (modelled)");
            var ready = analysis.Summary.CoworkNewAdoptionEstimate;
            var full = analysis.Summary.CoworkNonUserCeilingEstimate;

            var high = cells.IndexOf("Cowork hours a month (high)");
            Assert.IsTrue(high >= 0);
            Assert.AreEqual(ready.HoursPerMonthHigh.ToString(CultureInfo.InvariantCulture), cells[high + 1]);
            Assert.AreEqual(full.HoursPerMonthHigh.ToString(CultureInfo.InvariantCulture), cells[high + 2]);

            var low = cells.IndexOf("Cowork hours a month (low)");
            Assert.AreEqual(ready.HoursPerMonthLow.ToString(CultureInfo.InvariantCulture), cells[low + 1]);
            Assert.AreEqual(full.HoursPerMonthLow.ToString(CultureInfo.InvariantCulture), cells[low + 2]);
        }

        private static List<string> SettingKeys(byte[] bytes)
        {
            return SheetCellElements(bytes, "Settings")
                .Where(c => ((string)c.Attribute("r") ?? string.Empty).StartsWith("A", StringComparison.Ordinal))
                .Select(c => string.Concat(c.Descendants().Where(d => !d.HasElements).Select(d => d.Value)))
                .ToList();
        }

        /// <summary>
        /// Asserts that a cell holding <paramref name="value"/> is immediately followed by one holding
        /// <paramref name="expectedNext"/>. Cells come back in document order, so this pins the value
        /// to its own row rather than merely finding both somewhere in the workbook.
        /// </summary>
        private static void AssertFollowedBy(List<string> cells, string value, string expectedNext)
        {
            var index = cells.IndexOf(value);
            Assert.AreNotEqual(-1, index, $"'{value}' is missing from the workbook.");
            Assert.IsTrue(index + 1 < cells.Count, $"'{value}' is the last cell in the workbook.");
            Assert.AreEqual(expectedNext, cells[index + 1],
                $"'{value}' should be followed by '{expectedNext}', not '{cells[index + 1]}'.");
        }

        [TestMethod]
        public void Workbook_CarriesMethodologyPositionAndDualSourceComparison()
        {
            var text = SheetText(CopilotAdoptionWorkbook.Build(SyntheticAnalysis()));

            StringAssert.Contains(text, "Why our figures differ from Microsoft's");
            StringAssert.Contains(text, "unlicensed Copilot Chat usage is not available through Microsoft Graph reports APIs");
            StringAssert.Contains(text, "https://learn.microsoft.com/en-us/microsoft-365/admin/activity-reports/microsoft-365-copilot-usage");
            StringAssert.Contains(text, "https://learn.microsoft.com/en-us/microsoft-365/copilot/extensibility/api/admin-settings/reports/copilotreportroot-getmicrosoft365copilotusageuserdetail");
            StringAssert.Contains(text, "Do not average or silently reconcile them into one number");
            StringAssert.Contains(text, "Audit log (selected D28): 12 interactions, 4 active days, 2 apps");
            StringAssert.Contains(text, "Microsoft Copilot usage report (D28, snapshot 2026-08-20): 18 prompts, 5 active days");
        }

        [TestMethod]
        public void Workbook_UsesInvariantNumberFormatting()
        {
            // A European decimal comma inside a cell value produces a corrupt workbook. This is the
            // single most likely regression in a hand-built writer, and it only shows up on machines
            // whose locale differs from the developer's.
            var previous = System.Threading.Thread.CurrentThread.CurrentCulture;
            try
            {
                System.Threading.Thread.CurrentThread.CurrentCulture =
                    new System.Globalization.CultureInfo("de-DE");

                var bytes = CopilotAdoptionWorkbook.Build(SyntheticAnalysis());

                using (var stream = new MemoryStream(bytes))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal)))
                    {
                        using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
                        {
                            var xml = reader.ReadToEnd();
                            Assert.IsFalse(
                                System.Text.RegularExpressions.Regex.IsMatch(xml, @"<v>-?\d+,\d+</v>"),
                                $"{entry.FullName} contains a comma decimal separator, which corrupts the workbook.");
                        }
                    }

                    // And the document must still be readable at all under a non-invariant culture.
                    foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".xml", StringComparison.Ordinal)))
                    {
                        using (var part = entry.Open())
                        {
                            XDocument.Load(part);
                        }
                    }
                }
            }
            finally
            {
                System.Threading.Thread.CurrentThread.CurrentCulture = previous;
            }
        }

        [TestMethod]
        public void Workbook_HandlesAnEmptyTenantWithoutFallingOver()
        {
            // A deployment whose imports have not run yet must get an explanatory workbook, not an
            // exception - the export is reachable from the page before any data exists.
            var analysis = new CopilotAdoptionAnalysis();
            analysis.Summary.Options = CopilotAdoptionOptions.Default;
            analysis.Summary.GeneratedUtc = Now;
            new CopilotAdoptionService().FinaliseSummary(analysis);

            var bytes = CopilotAdoptionWorkbook.Build(analysis);

            Assert.IsTrue(bytes.Length > 0);
            CollectionAssert.Contains(WorkbookSheetNames(bytes), "Report");
        }

        [TestMethod]
        public void WorkbookFileName_CarriesThePeriodAndRunDate()
        {
            // Two snapshots of the same tenant must not collide in a downloads folder, and the reader
            // has to be able to tell which is which without opening them.
            var summary = new CopilotAdoptionSummary
            {
                WindowDays = 28,
                GeneratedUtc = new DateTime(2026, 8, 23, 11, 30, 0, DateTimeKind.Utc),
            };

            Assert.AreEqual("copilot-adoption-28d-2026-08-23.xlsx", CopilotAdoptionWorkbook.FileName(summary));
        }

        [TestMethod]
        public void Workbook_BandPercentagesUseTheAnalysedDenominator()
        {
            // The bands partition the SCORED population. Dividing them by the seat count made the
            // column sum to well under 100% on a capped tenant, and contradicted both the workbook's
            // own funnel and the doughnut on screen. The uncapped fixture cannot catch this, because
            // the two denominators are equal - so this test caps it deliberately.
            var analysis = SyntheticAnalysis();
            analysis.Summary.LicensedUsers = analysis.LicensedUsers.Count * 4;

            new CopilotAdoptionService().FinaliseSummary(analysis);

            var scored = analysis.Summary.ScoredUsers;
            Assert.IsTrue(scored < analysis.Summary.LicensedUsers, "The fixture must actually be capped.");

            var expected = analysis.Summary.BandBreakdown
                .Select(b => Math.Round(b.Value / (double)scored * 100d, 1, MidpointRounding.AwayFromZero))
                .Where(v => v > 0)
                .ToList();

            var text = SheetText(CopilotAdoptionWorkbook.Build(analysis));

            StringAssert.Contains(text, "% of analysed",
                "The column must say which denominator it used once it differs from the seat count.");

            foreach (var pct in expected)
            {
                StringAssert.Contains(text, pct.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    $"Band share {pct}% (of the analysed population) is missing from the workbook.");
            }
        }

        #endregion

        #region Writer primitives

        [TestMethod]
        public void ColumnNames_AreCorrectPastZ()
        {
            // Bijective base-26, which is the classic off-by-one: 26 is Z, not AA, and 27 is AA, not AB.
            // Every chart range in the workbook is built from this, so an error here silently points
            // charts at the wrong data rather than failing loudly.
            Assert.AreEqual("A", XlsxSheet.ColumnName(1));
            Assert.AreEqual("Z", XlsxSheet.ColumnName(26));
            Assert.AreEqual("AA", XlsxSheet.ColumnName(27));
            Assert.AreEqual("AZ", XlsxSheet.ColumnName(52));
            Assert.AreEqual("BA", XlsxSheet.ColumnName(53));
            Assert.AreEqual("ZZ", XlsxSheet.ColumnName(702));
            Assert.AreEqual("AAA", XlsxSheet.ColumnName(703));
        }

        [TestMethod]
        public void SheetNames_AreSanitisedAndMadeUnique()
        {
            // Excel rejects several characters outright and caps names at 31 chars; a duplicate name
            // makes the whole workbook unopenable. Department and agent names reach these paths.
            using (var workbook = new XlsxWriter())
            {
                var a = workbook.AddSheet("Report");
                var b = workbook.AddSheet("Report");
                var c = workbook.AddSheet("Bad/Name:With*Chars?[here]");
                var d = workbook.AddSheet(new string('x', 60));
                // Truncation can expose an apostrophe that was safely mid-name. Excel rejects a sheet
                // name that starts or ends with one, so the trim has to happen after the cut as well.
                var e = workbook.AddSheet(new string('a', 30) + "'x");

                var names = new[] { a.Name, b.Name, c.Name, d.Name, e.Name };

                Assert.AreEqual(5, names.Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    "Duplicate sheet names make the workbook unopenable.");

                foreach (var name in names)
                {
                    Assert.IsTrue(name.Length <= 31, $"'{name}' exceeds Excel's 31-character limit.");
                    Assert.IsTrue(name.IndexOfAny(new[] { '\\', '/', '?', '*', '[', ']', ':' }) < 0,
                        $"'{name}' contains a character Excel rejects.");
                    Assert.IsFalse(name.StartsWith("'", StringComparison.Ordinal), $"'{name}' starts with an apostrophe.");
                    Assert.IsFalse(name.EndsWith("'", StringComparison.Ordinal), $"'{name}' ends with an apostrophe.");
                    Assert.IsFalse(string.IsNullOrWhiteSpace(name));
                }
            }
        }

        [TestMethod]
        public void Save_LeavesTheCallersStreamOpen()
        {
            // The controller writes into a response stream it does not own. Closing it would truncate
            // the download in a way that only shows up under load.
            using (var stream = new MemoryStream())
            {
                using (var workbook = new XlsxWriter())
                {
                    workbook.AddSheet("Data").AddRow("Contoso", 1);
                    workbook.Save(stream);
                }

                Assert.IsTrue(stream.CanWrite, "Save() must not close or dispose the caller's stream.");
                Assert.IsTrue(stream.Length > 0);
            }
        }

        [TestMethod]
        public void NonFiniteNumbers_AreWrittenAsBlankCells()
        {
            // A ratio over a zero denominator is NaN or infinite. SpreadsheetML has no form for either,
            // and "NaN" in a cell or a chart cache makes Excel report the whole workbook as damaged.
            byte[] bytes;
            using (var workbook = new XlsxWriter())
            {
                var sheet = workbook.AddSheet("Data")
                    .SetColumnWidths(double.NaN, 12)
                    .AddRow("Contoso", double.NaN, double.PositiveInfinity, double.NegativeInfinity, float.NaN, 1.5);
                sheet.AddChart(new XlsxChart { Type = XlsxChartType.Column, CategoryRange = "'Data'!$A$1:$A$1" }
                    .AddSeries("Ratio", "'Data'!$B$1:$F$1"));
                bytes = workbook.ToArray();
            }

            var cells = SheetCellElements(bytes, "Data");
            Assert.AreEqual(6, cells.Count, "A blank is still written, so the columns after it stay in place.");
            foreach (var blank in cells.Skip(1).Take(4))
            {
                Assert.IsFalse(blank.HasElements, $"{blank.Attribute("r")} should be blank: {blank}");
            }
            Assert.AreEqual("1.5", cells[5].Value);

            var chart = ChartXmls(bytes).Single();
            StringAssert.Contains(chart, "<c:v>1.5</c:v>");
            foreach (var xml in new[] { SheetXml(bytes, "Data"), chart })
            {
                Assert.IsFalse(xml.Contains("NaN") || xml.Contains("Infinity") || xml.Contains("\u221E"),
                    "A non-finite value reached the package: " + xml);
            }
        }

        private static string SheetXml(byte[] bytes, string sheetName)
        {
            var index = WorkbookSheetNames(bytes).IndexOf(sheetName);
            using (var stream = new MemoryStream(bytes))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            using (var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet" + (index + 1) + ".xml").Open(), Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        #endregion

        #region Helpers

        /// <summary>
        /// The keys the reflection-driven sheets are expected to write for a type: the serialised name
        /// of every readable, non-ignored property, with collections keyed by their row count, nested
        /// objects of the model flattened into dotted keys (<c>agents.activeAgents</c>), and a breakdown
        /// marked <see cref="SnapshotFactsBreakdownAttribute"/> given a key per enum member.
        ///
        /// Mirrors the writer deliberately rather than sharing code with it. A test that called the
        /// production flattener would pass even if that flattener skipped half the model, which is the
        /// failure this is here to catch - and did: before #640 both this and the writer stopped at the
        /// top level, so every agent figure was missing from the sheet while the guard stayed green.
        /// </summary>
        /// <param name="type">The root type: <see cref="CopilotAdoptionSummary"/> or <see cref="CopilotAdoptionOptions"/>.</param>
        /// <param name="excludedKeys">Full keys the sheet leaves out on purpose, with everything beneath them.</param>
        private static List<string> ExpectedFactKeys(Type type, params string[] excludedKeys)
        {
            var keys = new List<string>();
            CollectExpectedFactKeys(type, string.Empty, 0, new List<Type> { type }, new HashSet<string>(excludedKeys), type.Assembly, keys);
            return keys;
        }

        /// <summary>
        /// The Snapshot facts keys: the whole summary, less the parts that have sheets of their own and the flag for rounded
        /// figures, which the workbook says in words and which is no figure to compare.
        /// </summary>
        private static List<string> ExpectedSnapshotFactKeys()
        {
            return ExpectedFactKeys(typeof(CopilotAdoptionSummary), "options", "diagnostics", "leadershipComparison", "rounded");
        }

        private static void CollectExpectedFactKeys(
            Type type, string prefix, int depth, List<Type> ancestors, HashSet<string> excludedKeys, Assembly model, List<string> keys)
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanRead || property.GetIndexParameters().Length > 0) continue;
                if (property.GetCustomAttribute<JsonIgnoreAttribute>() != null) continue;

                var name = prefix + (property.GetCustomAttribute<JsonPropertyAttribute>()?.PropertyName ?? property.Name);
                if (excludedKeys.Contains(name)) continue;

                var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

                if (propertyType.IsPrimitive || propertyType.IsEnum || propertyType == typeof(string)
                    || propertyType == typeof(decimal) || propertyType == typeof(DateTime))
                {
                    keys.Add(name);
                }
                else if (typeof(IEnumerable).IsAssignableFrom(propertyType))
                {
                    keys.Add(name + ".count");

                    var breakdown = property.GetCustomAttribute<SnapshotFactsBreakdownAttribute>();
                    if (breakdown != null)
                    {
                        // An enum's member names, or a static class's string constants (CoworkActivities).
                        var members = breakdown.Members.IsEnum
                            ? Enum.GetNames(breakdown.Members)
                            : breakdown.Members.GetFields(BindingFlags.Public | BindingFlags.Static)
                                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                                .Select(f => (string)f.GetRawConstantValue())
                                .ToArray();
                        keys.AddRange(members.Select(member => name + "." + member));
                    }
                }
                else if (propertyType.IsClass && propertyType.Assembly == model && depth < 4 && !ancestors.Contains(propertyType))
                {
                    ancestors.Add(propertyType);
                    CollectExpectedFactKeys(propertyType, name + ".", depth + 1, ancestors, excludedKeys, model, keys);
                    ancestors.Remove(propertyType);
                }
            }
        }

        private static void AssertSheetHasColumns(byte[] bytes, string sheetName, IEnumerable<string> headers)
        {
            var cells = SheetCells(bytes, sheetName);

            var missing = headers.Where(h => !cells.Contains(h)).ToList();

            Assert.AreEqual(0, missing.Count,
                $"The '{sheetName}' sheet must carry every column its CSV export does, or the workbook is "
                + "a lesser snapshot than the CSV it sits beside. Missing: " + string.Join(", ", missing));
        }

        /// <summary>
        /// Column A of the <c>Snapshot facts</c> sheet, every row of it.
        ///
        /// <para>Deliberately NOT filtered to the reflected key list. Filtering is what hid the run
        /// diagnostics: they were on this sheet emitting rows whose keys depended on which steps
        /// reported, and every assertion written against a filtered view discarded them before it
        /// could notice. Any row that appears in one export and not the other shifts every row below
        /// it, so the assertion has to see all of them.</para>
        /// </summary>
        private static List<string> SheetKeyColumn(byte[] bytes)
        {
            return SheetCellElements(bytes, "Snapshot facts")
                .Where(c => ((string)c.Attribute("r") ?? string.Empty).StartsWith("A", StringComparison.Ordinal))
                .Select(c => string.Concat(c.Descendants().Where(d => !d.HasElements).Select(d => d.Value)))
                .ToList();
        }

        /// <summary>
        /// The Snapshot fact KEYS only, in sheet order. The keys are whatever the reflection over
        /// <see cref="CopilotAdoptionSummary"/> produces, so this filters the sheet's cells down to
        /// them rather than assuming a column layout.
        /// </summary>
        private static List<string> SnapshotFactKeys(byte[] bytes)
        {
            var expected = new HashSet<string>(ExpectedSnapshotFactKeys(), StringComparer.Ordinal);
            return SheetCells(bytes, "Snapshot facts").Where(expected.Contains).ToList();
        }

        /// <summary>Column A of the <c>Snapshot facts</c> sheet below its header row: every key, in sheet order.</summary>
        private static List<string> SnapshotFactKeyColumn(byte[] bytes)
        {
            return SheetKeyColumn(bytes).SkipWhile(k => k != "Key").Skip(1).ToList();
        }

        internal static XElement SnapshotValueCell(byte[] bytes, string key)
        {
            var keyCell = SheetCellElements(bytes, "Snapshot facts").Single(c => c.Value == key
                && ((string)c.Attribute("r")).StartsWith("A", StringComparison.Ordinal));
            return keyCell.Parent.Elements(keyCell.Name).SingleOrDefault(c =>
                ((string)c.Attribute("r")).StartsWith("B", StringComparison.Ordinal));
        }

        /// <summary>
        /// Each Snapshot fact's value as written - column B of the key's own row, empty when blank - keyed
        /// by the fact's key. Read by row number, so a blank value can never be mistaken for the next row.
        /// </summary>
        internal static Dictionary<string, string> SnapshotFactValues(byte[] bytes)
        {
            var rows = new Dictionary<int, Dictionary<string, string>>();
            foreach (var cell in SheetCellElements(bytes, "Snapshot facts"))
            {
                var reference = Regex.Match((string)cell.Attribute("r") ?? string.Empty, "^([A-Z]+)([0-9]+)$");
                if (!reference.Success) continue;

                var row = int.Parse(reference.Groups[2].Value, CultureInfo.InvariantCulture);
                if (!rows.TryGetValue(row, out var columns))
                {
                    columns = new Dictionary<string, string>(StringComparer.Ordinal);
                    rows.Add(row, columns);
                }

                columns[reference.Groups[1].Value] = string.Concat(cell.Descendants().Where(d => !d.HasElements).Select(d => d.Value));
            }

            var header = rows.Single(r => r.Value.TryGetValue("A", out var a) && a == "Key").Key;
            return rows
                .Where(r => r.Key > header && r.Value.ContainsKey("A"))
                .ToDictionary(r => r.Value["A"], r => r.Value.TryGetValue("B", out var b) ? b : string.Empty, StringComparer.Ordinal);
        }

        /// <summary>The decoded text of every cell on one named sheet, in document order.</summary>
        private static List<string> SheetCells(byte[] bytes, string sheetName)
        {
            return SheetCellElements(bytes, sheetName)
                .Select(c => string.Concat(c.Descendants().Where(d => !d.HasElements).Select(d => d.Value)))
                .ToList();
        }

        /// <summary>
        /// The raw <c>c</c> elements of one named sheet. Sheets are written as
        /// <c>xl/worksheets/sheetN.xml</c> in the same order they appear in <c>xl/workbook.xml</c>.
        /// </summary>
        private static List<XElement> SheetCellElements(byte[] bytes, string sheetName)
        {
            var index = WorkbookSheetNames(bytes).IndexOf(sheetName);
            Assert.AreNotEqual(-1, index, $"Sheet '{sheetName}' is missing from the workbook.");

            using (var stream = new MemoryStream(bytes))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                var entry = zip.GetEntry("xl/worksheets/sheet" + (index + 1) + ".xml");
                Assert.IsNotNull(entry, $"The worksheet part for '{sheetName}' is missing.");

                using (var part = entry.Open())
                {
                    XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                    return XDocument.Load(part).Descendants(ns + "c").ToList();
                }
            }
        }

        private static List<string> WorkbookSheetNames(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                var entry = zip.GetEntry("xl/workbook.xml");
                Assert.IsNotNull(entry, "xl/workbook.xml is missing.");

                using (var part = entry.Open())
                {
                    var doc = XDocument.Load(part);
                    XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                    return doc.Descendants(ns + "sheet")
                        .Select(s => (string)s.Attribute("name"))
                        .ToList();
                }
            }
        }

        private static List<string> ChartXmls(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                return zip.Entries
                    .Where(e => e.FullName.StartsWith("xl/charts/chart", StringComparison.Ordinal)
                             && e.FullName.EndsWith(".xml", StringComparison.Ordinal))
                    .Select(e =>
                    {
                        using (var reader = new StreamReader(e.Open(), Encoding.UTF8))
                        {
                            return reader.ReadToEnd();
                        }
                    })
                    .ToList();
            }
        }

        /// <summary>All worksheet XML concatenated and XML-decoded, for asserting on visible content.</summary>
        internal static string SheetText(byte[] bytes)
        {
            var builder = new StringBuilder();

            using (var stream = new MemoryStream(bytes))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal)
                                                          && e.FullName.EndsWith(".xml", StringComparison.Ordinal)))
                {
                    using (var part = entry.Open())
                    {
                        var doc = XDocument.Load(part);
                        foreach (var text in doc.Descendants().Where(e => !e.HasElements))
                        {
                            builder.AppendLine(text.Value);
                        }
                    }
                }
            }

            return builder.ToString();
        }

        /// <summary>
        /// A complete analysis built entirely from synthetic values - no tenant data of any kind.
        /// Covers every section the workbook writes, so a section that throws is caught here rather
        /// than by a customer. Shared with <see cref="CopilotAdoptionWorkbookComparisonScriptTests"/>,
        /// which compares real workbooks built from it.
        /// </summary>
        internal static CopilotAdoptionAnalysis SyntheticAnalysis()
        {
            var options = CopilotAdoptionOptions.Default;
            var analysis = new CopilotAdoptionAnalysis { OpportunitiesCapped = false };
            var summary = analysis.Summary;

            summary.GeneratedUtc = Now;
            summary.WindowDays = options.WindowDays;
            summary.FromUtc = Now.AddDays(-options.WindowDays);
            summary.ToUtc = Now;
            summary.Options = options;
            summary.DataSources.AuditAvailable = true;
            summary.DataSources.AuditHistoryStartUtc = Now.AddDays(-365);
            analysis.CoworkAuditAssessed = true;
            summary.DataSources.CopilotUsageReportAvailable = true;
            summary.DataSources.CopilotUsageReportDate = new DateTime(2026, 8, 20, 0, 0, 0, DateTimeKind.Utc);
            summary.DataSources.CopilotUsageReportPeriodDays = 28;
            summary.DataSources.UserMetadataAvailable = true;
            // The licence estimate multiplies the Microsoft 365 usage-report volumes, and is only modelled
            // when they exist.
            summary.DataSources.M365UsageReportsAvailable = true;
            summary.DataSources.WorkloadCoverage = UsageReportCoverageStore.Sources
                .Select(source => new UsageReportCoverage { Source = source, Status = "complete" }).ToList();
            summary.DataSources.M365UsageReportDate = Now.AddDays(-2).Date;
            summary.Warnings.Add("Synthetic warning containing an ampersand & an <element>.");

            summary.SeatLicenceTypes.Add(new LicenceTypeClassification
            {
                Id = 1,
                Name = "Microsoft 365 Copilot",
                SkuPartNumber = "Microsoft_365_Copilot",
                AssignedUsers = 60,
                IsCopilotSeat = true,
            });

            var departments = new[] { "Finance", "Legal", GreekDepartment, AmpersandDepartment };
            var random = new Random(7);

            for (var i = 0; i < 60; i++)
            {
                var activeDays = i % 6 == 0 ? 0 : random.Next(1, 18);

                var row = CopilotAdoptionScoring.Score(
                    new LicensedUserUsageRow
                    {
                        UserId = i,
                        UserPrincipalName = "user" + i + "@contoso.com",
                        Department = departments[i % departments.Length],
                        JobTitle = "Analyst",
                        ManagerUserPrincipalName = "manager@contoso.com",
                        Interactions = activeDays * random.Next(1, 8),
                        ActiveDays = activeDays,
                        AppsUsed = activeDays == 0 ? 0 : random.Next(1, 4),
                        AgentsUsed = i % 4 == 0 ? 1 : 0,
                        LastInteractionUtc = activeDays == 0 ? (DateTime?)null : Now.AddDays(-random.Next(1, 20)),
                        FirstInteractionUtc = activeDays == 0 ? (DateTime?)null : Now.AddDays(-90),
                    },
                    summary.FromUtc,
                    Now,
                    true,
                    options);

                if (i == 1)
                {
                    row.ReportPrompts = 18;
                    row.ReportActiveDays = 5;
                    row.ReportLastActivityUtc = Now.AddDays(-3);
                    row.AuditInteractions = 12;
                    row.AuditActiveDays = 4;
                    row.AuditAppsUsed = 2;
                    row.SourceComparisonAvailable = true;
                }

                analysis.LicensedUsers.Add(row);
            }

            summary.LicensedUsers = analysis.LicensedUsers.Count;

            for (var i = 0; i < 20; i++)
            {
                analysis.UnlicensedUsers.Add(new UnlicensedUsageQueryRow
                {
                    UserId = 900 + i,
                    // The unlicensed query selects the UPN so this population can be grouped and
                    // filtered by email domain like every other one.
                    UserPrincipalName = "unlicensed" + i + "@contoso.com",
                    EmailDomain = "contoso.com",
                    Department = departments[i % departments.Length],
                    Interactions = random.Next(1, 120),
                    ActiveDays = random.Next(1, 20),
                    AppsUsed = 2,
                    AgentsUsed = i % 3 == 0 ? 1 : 0,
                    LastInteractionUtc = Now.AddDays(-random.Next(1, 12)),
                });
            }

            analysis.Opportunities.Add(CopilotAdoptionScoring.ScoreOpportunity(
                new UnlicensedUserSignalRow
                {
                    UserId = 5000,
                    UserPrincipalName = "candidate@contoso.com",
                    Department = AmpersandDepartment,
                    JobTitle = "Counsel",
                    UnlicensedCopilotInteractions = 60,
                    UnlicensedCopilotActiveDays = 12,
                    TeamsMessages = 400,
                    EmailsSent = 90,
                    EmailsRead = 300,
                    FilesViewedOrEdited = 120,
                },
                options));

            // A second recommended candidate, recommended on workload alone and never seen in Copilot Chat,
            // so the licence estimate's two columns - every recommended candidate, and those already using
            // Copilot Chat - describe different people.
            analysis.Opportunities.Add(CopilotAdoptionScoring.ScoreOpportunity(
                new UnlicensedUserSignalRow
                {
                    UserId = 5001,
                    UserPrincipalName = "busy.candidate@contoso.com",
                    Department = GreekDepartment,
                    JobTitle = "Analyst",
                    TeamsMessages = 300,
                    TeamsMeetings = 8,
                    EmailsSent = 60,
                    EmailsRead = 200,
                    FilesViewedOrEdited = 80,
                },
                options));

            foreach (var name in new[] { "Contoso Expenses Agent", GreekDepartment + " agent", AmpersandDepartment + " agent" })
            {
                analysis.Agents.Add(CopilotAdoptionScoring.ScoreAgent(
                    new AgentUsageQueryRow
                    {
                        AgentId = Math.Abs(name.GetHashCode()),
                        Name = name,
                        AgentKey = "Contoso.Agent." + Math.Abs(name.GetHashCode()),
                        IsCustomAgent = true,
                        Interactions = random.Next(10, 600),
                        Users = random.Next(1, 30),
                        LicensedUsers = random.Next(1, 15),
                        ActiveDays = random.Next(1, 20),
                        AppsUsed = random.Next(1, 4),
                        FirstUsedUtc = Now.AddDays(-random.Next(40, 300)),
                        LastUsedUtc = Now.AddDays(-random.Next(1, 120)),
                    },
                    Now,
                    options));
            }
            analysis.AgentPeriodUsage = new AgentPeriodUsage
                { ActiveAgents = 2, AgentUsers = 8, LicensedAgentUsers = 5, Interactions = 120 };

            summary.UsageByApp.Add(new AdoptionCategory { Label = "Teams", Value = 1988 });
            summary.UsageByApp.Add(new AdoptionCategory { Label = AmpersandDepartment, Value = 534 });
            summary.TopResourceTypes.Add(new AdoptionResourceTypeRow
            {
                Label = "docx",
                Value = 480,
                Kind = CopilotAccessedResourceTaxonomy.Classify("docx"),
            });
            summary.TopResourceTypes.Add(new AdoptionResourceTypeRow
            {
                Label = "CITATION",
                Value = 1200,
                Kind = CopilotAccessedResourceTaxonomy.Classify("CITATION"),
            });

            var users = new AdoptionSeries { Name = "Active licensed users" };
            var volume = new AdoptionSeries { Name = "Licensed interactions" };
            for (var w = 0; w < 10; w++)
            {
                var week = Now.AddDays(-7 * (10 - w)).Date;
                users.Points.Add(new AdoptionTimePoint { WeekStart = week, Value = random.Next(10, 60) });
                volume.Points.Add(new AdoptionTimePoint { WeekStart = week, Value = random.Next(100, 2500) });
            }
            summary.WeeklyTrend.Add(users);
            summary.WeeklyVolumeTrend.Add(volume);

            // Cowork readiness signals. Without these the Cowork sheet is never written, so until now
            // no test built it at all - the sheet with the widest per-user table in the workbook was
            // the one sheet nothing exercised.
            for (var i = 0; i < 30; i++)
            {
                var usesCowork = i % 5 == 0;
                var coworkInteractions = usesCowork ? random.Next(5, 60) : 0;
                var coworkActiveDays = usesCowork ? random.Next(1, 12) : 0;
                var lastCoworkInteraction = usesCowork ? Now.AddDays(-random.Next(1, 14)) : (DateTime?)null;
                if (usesCowork)
                {
                    // The five draws the retired Cowork usage-report fields took (#692), still spent so that
                    // no other figure in this fixture moves.
                    for (var draw = 0; draw < 5; draw++) random.Next();
                }

                analysis.CoworkSignals.Add(new CoworkReadinessSignalRow
                {
                    UserId = i,
                    UserPrincipalName = "user" + i + "@contoso.com",
                    Mail = "user" + i + "@contoso.com",
                    EmailDomain = "contoso.com",
                    Department = departments[i % departments.Length],
                    JobTitle = "Analyst",
                    ManagerUserPrincipalName = "manager@contoso.com",
                    Country = "Ruritania",
                    OfficeLocation = GreekDepartment,
                    CompanyName = "Contoso",
                    AccountEnabled = true,
                    CoworkInteractions = coworkInteractions,
                    CoworkActiveDays = coworkActiveDays,
                    LastCoworkInteractionUtc = lastCoworkInteraction,
                    TeamsMessages = random.Next(40, 600),
                    TeamsMeetings = random.Next(1, 30),
                    EmailsSent = random.Next(10, 200),
                    EmailsRead = random.Next(40, 700),
                    FilesViewedOrEdited = random.Next(5, 250),
                    LastM365ActivityUtc = Now.AddDays(-random.Next(1, 20)),
                    // The Cowork estimate's unrounded volumes, derived from i rather than drawn from the
                    // shared Random so adding them moved no other figure in this fixture.
                    MeetingsOrganisedPerActiveDay = (i % 4) * 0.5,
                    MeetingsAttendedPerActiveDay = 1 + i % 5,
                    ChatAndChannelMessagesPerActiveDay = 20 + i,
                    EmailsSentPerActiveDay = 5.25 + i % 7,
                    FilesPerActiveDay = 3 + i % 9,
                });
            }

            new CopilotAdoptionService().FinaliseSummary(analysis);
            return analysis;
        }

        #endregion
    }
}
