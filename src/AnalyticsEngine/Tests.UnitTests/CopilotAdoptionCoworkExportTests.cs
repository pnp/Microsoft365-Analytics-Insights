extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.CopilotAdoption;
using Common.Entities.LeadershipCohort;
using Common.Entities.State;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using AdoptionCache = AnalyticsWeb::Web.AnalyticsWeb.Models.CopilotAdoption.ICopilotAdoptionAnalysisCache;
using AdoptionCoordinator = AnalyticsWeb::Web.AnalyticsWeb.Models.CopilotAdoption.CopilotAdoptionAnalysisCoordinator;
using AdoptionRunner = AnalyticsWeb::Web.AnalyticsWeb.Models.CopilotAdoption.ICopilotAdoptionAnalysisRunner;
using NullAnalysisTelemetry = AnalyticsWeb::Web.AnalyticsWeb.Models.CopilotAdoption.NullCopilotAdoptionAnalysisTelemetry;

namespace Tests.UnitTests
{
    /// <summary>
    /// Copilot Adoption CSV downloads through the real controller. Synthetic data only.
    /// </summary>
    [TestClass]
    public class CopilotAdoptionCoworkExportTests
    {
        [TestMethod]
        public async Task CoworkCsvDownload_SaysOnEveryRowWhenTheFiguresAreIncompleteAndWhy()
        {
            var analysis = CopilotAdoptionWorkbookTests.SyntheticAnalysis();
            analysis.Summary.FiguresIncomplete = true;
            analysis.Summary.IncompleteReasons.Add("Contoso test reason");
            var warnings = string.Join(" | ", new[] { "Figures incomplete: Contoso test reason" }.Concat(analysis.Summary.Warnings));
            Assert.IsTrue(analysis.CoworkReadiness.Count > 0, "The fixture must have Cowork rows to export.");

            var coordinator = new AdoptionCoordinator(
                new FixedRunner(analysis),
                new DictionaryCache(),
                (windowDays, hasOverride) => NullAnalysisTelemetry.Instance,
                TimeSpan.FromMinutes(10));
            var leadership = new LeadershipComparisonProvider(() => new LeadershipCohortStore(new InMemoryKeyValueStore(), isDurable: true));

            using (var host = new PortalTestHost(
                new[] { typeof(CopilotAdoptionAPIController) },
                PortalTestHost.SignedIn(PortalRoles.SeePii),
                PortalAccessPolicy.Enforcing,
                _ => new CopilotAdoptionAPIController(coordinator) { LeadershipComparisons = leadership }))
            {
                var response = await host.Client.GetAsync("api/CopilotAdoption/cowork/export");
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                var csv = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync());

                var header = csv.Substring(0, csv.IndexOf("\r\n", StringComparison.Ordinal));
                StringAssert.Contains(header, ",Figures incomplete,Figure warnings,", "The same columns, in the same place relative to each other, as the other per-user exports.");
                Assert.AreEqual(
                    analysis.CoworkReadiness.Count,
                    CountOf(csv, ",Yes," + warnings + ","),
                    "Every exported row says the figures are incomplete, and why.");
            }
        }

        [DataTestMethod]
        [DataRow("licensed-users", "copilot-licensed-users", "Adoption score (0-100)")]
        [DataRow("opportunities", "copilot-licence-opportunities", "Opportunity score (0-100)")]
        [DataRow("cowork", "copilot-cowork-readiness", "Coordination load (0-100)")]
        public async Task CsvDownload_KeepsStandardBytesAndRoundTripsExcel(string route, string name, string scoreColumn)
        {
            var analysis = CopilotAdoptionWorkbookTests.SyntheticAnalysis();
            const string upn = "csv-test@contoso.example";
            const string department = "=2+2;Καλημέρα, \"Contoso\"";
            const double score = 12.5;
            analysis.LicensedUsers.Add(new LicensedUserAdoptionRow { UserPrincipalName = upn, Department = department, AdoptionScore = score });
            analysis.Opportunities.Add(new LicenceOpportunityRow { UserPrincipalName = upn, Department = department, OpportunityScore = score });
            analysis.CoworkReadiness.Add(new CoworkReadinessRow { UserPrincipalName = upn, Department = department, CoordinationLoadScore = score });
            var warnings = string.Join(" | ", analysis.Summary.Warnings);
            var legacy = route == "licensed-users"
                ? CsvSerialiser.ToBytes(analysis.LicensedUsers.Where(r => r.UserPrincipalName == upn), CopilotAdoptionExports.LicensedUserColumns(false, warnings))
                : route == "opportunities"
                    ? CsvSerialiser.ToBytes(analysis.Opportunities.Where(r => r.UserPrincipalName == upn), CopilotAdoptionExports.LicenceOpportunityColumns(false, warnings))
                    : CsvSerialiser.ToBytes(analysis.CoworkReadiness.Where(r => r.UserPrincipalName == upn), CopilotAdoptionExports.CoworkReadinessColumns(false, warnings));

            var coordinator = new AdoptionCoordinator(new FixedRunner(analysis), new DictionaryCache(),
                (_, __) => NullAnalysisTelemetry.Instance, TimeSpan.FromMinutes(10));
            using (var host = new PortalTestHost(new[] { typeof(CopilotAdoptionAPIController) },
                PortalTestHost.SignedIn(PortalRoles.SeePii), PortalAccessPolicy.Enforcing, _ => new CopilotAdoptionAPIController(coordinator)))
            {
                host.Client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es-ES");
                var url = $"api/CopilotAdoption/{route}/export?search={Uri.EscapeDataString(upn)}";
                foreach (var locale in new[] { null, "fr-FR", "en-GB", "es-ES" })
                {
                    var excel = locale == "en-GB" || locale == "es-ES";
                    var spanish = locale == "es-ES";
                    using (var response = await host.Client.GetAsync(locale == null ? url : url + "&excelLocale=" + locale))
                    {
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                        Assert.AreEqual("text/csv; charset=utf-8", response.Content.Headers.ContentType.ToString());
                        Assert.AreEqual("attachment", response.Content.Headers.ContentDisposition.DispositionType);
                        Assert.AreEqual(CsvSerialiser.FileName(name + (excel ? "-excel" : ""), analysis.Summary.GeneratedUtc),
                            response.Content.Headers.ContentDisposition.FileName);
                        var bytes = await response.Content.ReadAsByteArrayAsync();
                        if (!spanish) CollectionAssert.AreEqual(legacy, bytes);
                        CollectionAssert.AreEqual(new UTF8Encoding(true).GetPreamble(), bytes.Take(3).ToArray());

                        var culture = CultureInfo.GetCultureInfo(spanish ? "es-ES" : "en-GB");
                        using (var reader = new StreamReader(new MemoryStream(bytes)))
                        using (var csv = new CsvReader(reader, new CsvConfiguration(culture) { Delimiter = spanish ? ";" : "," }))
                        {
                            Assert.IsTrue(csv.Read());
                            csv.ReadHeader();
                            Assert.IsTrue(csv.Read());
                            Assert.AreEqual(upn, csv.GetField("User principal name"));
                            Assert.AreEqual("'" + department, csv.GetField("Department"));
                            Assert.AreEqual(spanish ? "12,5" : "12.5", csv.GetField(scoreColumn));
                            Assert.AreEqual(score, csv.GetField<double>(scoreColumn));
                            Assert.IsFalse(csv.Read(), "The Excel option must respect the existing search.");
                        }
                    }
                }
            }
        }

        [DataTestMethod]
        [DataRow("licensed-users", "en-GB")]
        [DataRow("opportunities", "es-ES")]
        [DataRow("cowork", "es-ES")]
        public async Task ExcelCsvDownload_AdministrationWithoutSeePiiIsRefused(string route, string locale)
        {
            using (var host = new PortalTestHost(new[] { typeof(CopilotAdoptionAPIController) },
                PortalTestHost.SignedIn(PortalRoles.Administration), PortalAccessPolicy.Enforcing,
                context => new CopilotAdoptionAPIController(new AdoptionCoordinator(new FixedRunner(null), new DictionaryCache(),
                    (_, __) => NullAnalysisTelemetry.Instance, TimeSpan.FromMinutes(10)))))
            using (var response = await host.Client.GetAsync($"api/CopilotAdoption/{route}/export?excelLocale={locale}"))
            {
                Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.IsNull(response.Content.Headers.ContentDisposition);
            }
        }

        private static int CountOf(string text, string value)
        {
            var count = 0;
            for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
            {
                count++;
            }

            return count;
        }

        private sealed class FixedRunner : AdoptionRunner
        {
            private readonly CopilotAdoptionAnalysis _analysis;
            internal FixedRunner(CopilotAdoptionAnalysis analysis) { _analysis = analysis; }

            public Task<CopilotAdoptionAnalysis> RunAsync(int windowDays, DateTime? fromUtc, DateTime? toUtc, DateTime? toExclusiveUtc, bool usesExplicitDates,
                List<int> seatLicenceTypeIds, CopilotAdoptionEffectiveScoreSettings scoreSettings, ICopilotAdoptionRunTelemetry telemetry,
                CopilotAdoptionAnalysis previous = null) =>
                Task.FromResult(_analysis);
        }

        private sealed class DictionaryCache : AdoptionCache
        {
            private readonly Dictionary<string, CopilotAdoptionAnalysis> _entries = new Dictionary<string, CopilotAdoptionAnalysis>();

            public bool TryGet(string key, out CopilotAdoptionAnalysis analysis)
            {
                lock (_entries) return _entries.TryGetValue(key, out analysis);
            }

            public void Set(string key, CopilotAdoptionAnalysis analysis, TimeSpan ttl)
            {
                lock (_entries) _entries[key] = analysis;
            }
        }
    }
}
