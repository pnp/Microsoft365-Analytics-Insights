extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models.LicenceActivity;
using AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.LicenceActivity;
using Common.Entities.UserFilters;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Http;
using System.Web.Http.Controllers;
using System.Web.Http.Dispatcher;
using System.Xml.Linq;

namespace Tests.UnitTests
{
    [TestClass]
    public class LicenceActivityApiTests
    {
        [TestMethod]
        public async Task AnonymousRequestsAreDenied_AndIndividualsNeedTheSeePiiPermission()
        {
            using (var app = new Harness())
            {
                app.Principal = new GenericPrincipal(new GenericIdentity(string.Empty), new string[0]);
                Assert.AreEqual(HttpStatusCode.Unauthorized, (await app.Client.GetAsync("api/LicenceActivity/availability")).StatusCode);

                // A reader holding no app role gets every aggregate. This test used to pin the opposite
                // decision - "everyone who can open the portal sees everything this report knows" - and
                // changed deliberately with the portal's See PII permission (#661).
                app.Principal = SignedIn();
                var availability = await app.Json("api/LicenceActivity/availability");
                Assert.AreEqual(true, (bool)availability["available"]);
                Assert.IsNull(availability["canViewUsers"], "The SPA learns permissions from api/PortalAccess, not from each report.");
                var overview = await app.Json("api/LicenceActivity/overview");
                Assert.IsNotNull(overview["snapshotId"]);
                Assert.AreEqual(HttpStatusCode.OK,
                    (await app.Client.GetAsync(await LicenceExportUrl(app.Client, (string)overview["snapshotId"]))).StatusCode,
                    "The totals-only workbook names nobody.");

                var refused = await app.Client.GetAsync("api/LicenceActivity/users?overviewId=" + overview["snapshotId"] + "&licenceTypeId=1");
                Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
                Assert.AreEqual("portalPermissionRequired", (string)JObject.Parse(await refused.Content.ReadAsStringAsync())["code"]);
                Assert.AreEqual(0, app.Store.UserCalls, "A refused request must not load the people.");

                app.Principal = SignedIn(PortalRoles.SeePii);
                var full = await app.Json("api/LicenceActivity/overview");
                var users = await app.Json("api/LicenceActivity/users?overviewId=" + full["snapshotId"] + "&licenceTypeId=1");
                Assert.AreEqual(1, app.Store.UserCalls);

                // The permission is re-checked on export, so a user list loaded while it was held cannot be
                // exported once it has gone.
                app.Principal = SignedIn();
                var export = await app.Client.GetAsync(ExportUrl((string)full["snapshotId"], "people") + "&usersId=" + users["snapshotId"]);
                Assert.AreEqual(HttpStatusCode.Forbidden, export.StatusCode);
            }
        }

        [TestMethod]
        public async Task DisabledPrerequisite_IsExplicitAndDoesNotQueryStorage()
        {
            using (var app = new Harness())
            {
                app.Sources.UserMetadata = false;
                var availability = await app.Json("api/LicenceActivity/availability");
                Assert.AreEqual(false, (bool)availability["available"]);
                var messages = availability["messages"].ToString();
                StringAssert.Contains(messages, "user details import");
                Assert.IsFalse(messages.Contains("GraphUsersMetadata"),
                    "This report is read by business leaders and M365 admins, so it must not quote internal setting names.");
                Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await app.Client.GetAsync("api/LicenceActivity/overview")).StatusCode);
                Assert.AreEqual(0, app.Store.OverviewCalls);
            }
        }

        [TestMethod]
        public async Task ConcurrentSameCookieRequests_ShareOneColdQueryAndReturnWithoutPolling()
        {
            using (var app = new Harness())
            {
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                app.Store.OverviewLoader = async () =>
                {
                    entered.TrySetResult(true);
                    await release.Task;
                    return LicenceActivityTests.SampleOverview();
                };
                var first = app.Client.GetAsync("api/LicenceActivity/overview");
                await entered.Task;
                var second = app.Client.GetAsync("api/LicenceActivity/overview");
                var third = app.Client.GetAsync("api/LicenceActivity/overview");
                release.TrySetResult(true);
                foreach (var response in await Task.WhenAll(first, second, third))
                {
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    Assert.IsTrue(response.Headers.CacheControl.NoStore);
                }
                Assert.AreEqual(1, app.Store.OverviewCalls);
            }
        }

        [TestMethod]
        public async Task InvalidQueriesFailBeforeSql_CustomScopeIsInheritedByUsers()
        {
            using (var app = new Harness())
            {
                Assert.AreEqual(HttpStatusCode.BadRequest,
                    (await app.Client.GetAsync("api/LicenceActivity/overview?from=2000-06-29&to=2000-06-30")).StatusCode);
                Assert.AreEqual(HttpStatusCode.BadRequest,
                    (await app.Client.GetAsync("api/LicenceActivity/overview?departmentId=not-an-integer")).StatusCode);
                Assert.AreEqual(0, app.Store.OverviewCalls);
                var overview = await app.Json("api/LicenceActivity/overview?from=2000-05-02&to=2000-06-22&departmentId=7&countryId=0");
                var id = (string)overview["snapshotId"];
                var users = await app.Json("api/LicenceActivity/users?overviewId=" + id + "&licenceTypeId=1&workload=outlook&top=25&search=Contoso&page=2&pageSize=10&sort=activity&direction=desc");
                Assert.AreEqual("2000-05-02", (string)users["query"]["from"]);
                Assert.AreEqual("2000-06-22", (string)users["query"]["to"]);
                Assert.AreEqual(7, (int)users["query"]["departmentId"]);
                Assert.AreEqual(0, (int)users["query"]["countryId"]);
                Assert.AreEqual(25, (int)users["query"]["top"]);
                Assert.AreEqual("Contoso", (string)users["query"]["search"]);
                Assert.AreEqual(HttpStatusCode.BadRequest,
                    (await app.Client.GetAsync("api/LicenceActivity/users?overviewId=" + id + "&licenceTypeId=1&pageSize=101")).StatusCode);
                Assert.AreEqual(HttpStatusCode.NotFound,
                    (await app.Client.GetAsync("api/LicenceActivity/users?overviewId=" + id + "&licenceTypeId=999")).StatusCode);
                Assert.AreEqual(1, app.Store.UserCalls);
            }
        }

        [TestMethod]
        public async Task Excel_IsTheCachedCurrentReport_AndRefusesExpiry()
        {
            using (var app = new Harness())
            {
                var overview = await app.Json("api/LicenceActivity/overview");
                var id = (string)overview["snapshotId"];
                var users = await app.Json("api/LicenceActivity/users?overviewId=" + id + "&licenceTypeId=1");
                var exportUrl = ExportUrl(id, "people") + "&usersId=" + users["snapshotId"];
                var export = await app.Client.GetAsync(exportUrl);
                Assert.AreEqual(HttpStatusCode.OK, export.StatusCode);
                Assert.AreEqual("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", export.Content.Headers.ContentType.MediaType);
                Assert.IsTrue(export.Content.Headers.ContentDisposition.FileName.EndsWith(".xlsx"));
                Assert.IsTrue(export.Headers.CacheControl.NoStore && export.Headers.CacheControl.Private);
                using (var zip = new ZipArchive(new MemoryStream(await export.Content.ReadAsByteArrayAsync())))
                    Assert.IsNotNull(zip.GetEntry("xl/workbook.xml"));
                Assert.AreEqual(1, app.Store.OverviewCalls, "Export must not run a fresh overview query.");
                Assert.AreEqual(1, app.Store.UserCalls, "Export must not run a fresh user query.");
                var licenceUrl = await LicenceExportUrl(app.Client, id);
                Assert.AreEqual(HttpStatusCode.OK, (await app.Client.GetAsync(licenceUrl)).StatusCode);
                app.Now = app.Now.AddMinutes(6);
                Assert.AreEqual(HttpStatusCode.Gone, (await app.Client.GetAsync(licenceUrl)).StatusCode);
                Assert.AreEqual(1, app.Store.OverviewCalls);
            }
        }

        [TestMethod]
        public async Task ExpiredUserSnapshot_CanReloadUnderTheSameOverview_AndMismatchedExportIsRejected()
        {
            using (var app = new Harness())
            {
                var overview = await app.Json("api/LicenceActivity/overview");
                var overviewId = (string)overview["snapshotId"];
                var usersUrl = "api/LicenceActivity/users?overviewId=" + overviewId + "&licenceTypeId=1";
                var firstUsers = await app.Json(usersUrl);
                var firstUsersId = (string)firstUsers["snapshotId"];
                var licenceUrl = await LicenceExportUrl(app.Client, overviewId);
                var peopleUrl = ExportUrl(overviewId, "people") + "&usersId=";

                // Users expire sooner than their overview. Refreshing the overview alone returns
                // the same snapshot, so the browser must explicitly reload the current user query.
                app.Now = app.Now.AddMinutes(2).AddSeconds(1);
                var sameOverview = await app.Json("api/LicenceActivity/overview");
                Assert.AreEqual(overviewId, (string)sameOverview["snapshotId"]);
                Assert.AreEqual(HttpStatusCode.OK,
                    (await app.Client.GetAsync(licenceUrl)).StatusCode);
                Assert.AreEqual(HttpStatusCode.Gone,
                    (await app.Client.GetAsync(peopleUrl + firstUsersId)).StatusCode);

                var freshUsers = await app.Json(usersUrl);
                var freshUsersId = (string)freshUsers["snapshotId"];
                Assert.AreNotEqual(firstUsersId, freshUsersId);
                Assert.AreEqual(HttpStatusCode.OK,
                    (await app.Client.GetAsync(peopleUrl + freshUsersId)).StatusCode);
                Assert.AreEqual(1, app.Store.OverviewCalls, "Reloading an expired user page must not require a different overview.");
                Assert.AreEqual(2, app.Store.UserCalls);

                var otherOverview = await app.Json("api/LicenceActivity/overview?departmentId=7");
                Assert.AreEqual(HttpStatusCode.Conflict,
                    (await app.Client.GetAsync(ExportUrl((string)otherOverview["snapshotId"], "people") + "&usersId=" + freshUsersId)).StatusCode);
                Assert.AreEqual(HttpStatusCode.OK,
                    (await app.Client.GetAsync(peopleUrl + freshUsersId)).StatusCode);
                Assert.AreEqual(2, app.Store.OverviewCalls);
                Assert.AreEqual(2, app.Store.UserCalls, "Neither a refused export nor a valid export may query storage.");
            }
        }

        [TestMethod]
        public async Task LicenceExport_UsesTheSameOrderedComparisonAndSelectedDetail_AndRejectsAStaleOrForeignView()
        {
            using (var app = new Harness())
            {
                app.Store.OverviewLoader = () =>
                {
                    var sample = LicenceActivityTests.SampleOverview();
                    sample.Licences.Add(new LicenceActivitySku { LicenceTypeId = 2, Name = "Contoso Plus", AssignedUsers = 10 });
                    sample.Licences.Add(new LicenceActivitySku { LicenceTypeId = 3, Name = "Contoso Unassigned", AssignedUsers = 0 });
                    sample.Licences.Add(new LicenceActivitySku { LicenceTypeId = 4, Name = "Fabrikam Selected", AssignedUsers = 7,
                        Workloads =
                        {
                            new LicenceActivityDistribution { Workload = "teams", High = 0, Moderate = 0, Low = 0, Zero = 7, Unknown = 0 },
                            new LicenceActivityDistribution { Workload = "outlook", Unknown = 7 }
                        }
                    });
                    sample.Coverage.Add(new LicenceActivityCoverage { Workload = "outlook", Status = "notImported",
                        Message = "Collection is switched on for this service, but no report has arrived yet." });
                    return Task.FromResult(sample);
                };
                var overview = await app.Json("api/LicenceActivity/overview?from=2000-06-05&to=2000-06-25");
                var id = (string)overview["snapshotId"];
                var viewUrl = $"api/LicenceActivity/view?overviewId={id}&search=cOnToSo&sort=name&direction=desc"
                    + "&licenceTypeId=4&compareWithId=1&language=es";
                var view = await app.Json(viewUrl);
                CollectionAssert.AreEqual(new[] { 2, 1 }, view["visibleLicenceIds"].Values<int>().ToArray());
                var unassigned = await app.Json(viewUrl + "&hideUnassigned=false");
                CollectionAssert.AreEqual(new[] { 3, 2, 1 }, unassigned["visibleLicenceIds"].Values<int>().ToArray());

                var export = ExportUrl(id, "licences", "es") + "&viewId=" + view["snapshotId"];
                var book = await app.Client.GetByteArrayAsync(export);
                using (var zip = new ZipArchive(new MemoryStream(book)))
                    CollectionAssert.AreEqual(new[] { "Resumen", "Cobertura de datos", "Licencias", "Detalle por servicio" }, Names(zip));
                var rows = SheetRows(book, "Licencias");
                Assert.AreEqual("Personas asignadas", Text(rows[0][2]));
                CollectionAssert.AreEqual(new[] { "Contoso Plus", "Contoso licence" }, rows.Skip(1).Select(r => Text(r[0])).ToArray());
                var detail = SheetRows(book, "Detalle por servicio");
                Assert.AreEqual("Fabrikam Selected", Text(detail[1][0]));
                Assert.AreEqual("Contoso licence", Text(detail[3][0]));
                Assert.AreEqual("0", Value(detail[1][6]), "A measured zero is a number, not an empty cell.");
                Assert.IsNull(detail[1][6].Attribute("t"), "The cell uses the default numeric type.");
                Assert.IsNull(Value(detail[2][6]), "No measurements is not zero activity.");
                Assert.IsNull(Value(detail[2][10]), "No measurements does not establish a zero band.");
                Assert.AreEqual("7", Value(detail[2][11]));
                StringAssert.Contains(Text(detail[2][13]), "aún no ha llegado ningún informe");
                var from = SheetRows(book, "Resumen").Single(row => Text(row[0]) == "Desde (UTC)")[1];
                Assert.AreEqual(new DateTime(2000, 6, 5).ToOADate(), double.Parse(Value(from), System.Globalization.CultureInfo.InvariantCulture));
                var styles = Worksheets(book);
                StringAssert.Contains(styles, @"yyyy\-mm\-dd");

                Assert.AreEqual(HttpStatusCode.Gone, (await app.Client.GetAsync(ExportUrl(id, "licences", "es"))).StatusCode);
                Assert.AreEqual(HttpStatusCode.Gone, (await app.Client.GetAsync(export.Replace("language=es", "language=en"))).StatusCode);
                var foreign = await app.Json("api/LicenceActivity/overview?departmentId=7");
                Assert.AreEqual(HttpStatusCode.Gone, (await app.Client.GetAsync(export.Replace(id, (string)foreign["snapshotId"]))).StatusCode);
                Assert.AreEqual(2, app.Store.OverviewCalls, "Only the two overview requests load report data.");
                Assert.AreEqual(0, app.Store.UserCalls);
            }
        }

        [TestMethod]
        public async Task AnEmptyLicenceSearch_DownloadsOnlyTheBaselineAndSaysWhyThereAreNoMatchingRows()
        {
            using (var app = new Harness())
            {
                var sample = LicenceActivityTests.SampleOverview();
                sample.AllLicences = new LicenceActivityAllLicences { AssignedUsers = sample.DistinctAssignedUsers };
                app.Store.OverviewLoader = () => Task.FromResult(sample);
                var overview = await app.Json("api/LicenceActivity/overview");
                var url = await LicenceExportUrl(app.Client, (string)overview["snapshotId"], "&search=DoesNotMatch");
                var workbook = await app.Client.GetByteArrayAsync(url);
                var rows = SheetRows(workbook, "Licences");
                Assert.AreEqual(2, rows.Length, "A failed search must not export hidden licence rows.");
                Assert.AreEqual("Everyone holding a licence", Text(rows[1][0]));
                StringAssert.Contains(Worksheets(workbook), "No licence rows match this view.");
                Assert.AreEqual(1, app.Store.OverviewCalls);
                Assert.AreEqual(0, app.Store.UserCalls);
            }
        }

        [TestMethod]
        public async Task LicenceExport_UsesTheSameCappedListAndExplainsTheLimit()
        {
            using (var app = new Harness())
            {
                app.Store.OverviewLoader = () =>
                {
                    var sample = LicenceActivityTests.SampleOverview();
                    sample.Licences = Enumerable.Range(1, 502).Select(skuId => new LicenceActivitySku
                    {
                        LicenceTypeId = skuId, Name = "Contoso Plan " + skuId, AssignedUsers = 5
                    }).ToList();
                    return Task.FromResult(sample);
                };
                var overview = await app.Json("api/LicenceActivity/overview");
                var id = (string)overview["snapshotId"];
                var view = await app.Json("api/LicenceActivity/view?sort=name&direction=asc&overviewId=" + id);
                Assert.IsTrue((bool)view["truncated"]);
                var ids = view["visibleLicenceIds"].Values<int>().ToArray();
                CollectionAssert.AreEqual(Enumerable.Range(1, 500).ToArray(), ids, "Plan 2 sorts before Plan 10.");
                var workbook = await app.Client.GetByteArrayAsync(ExportUrl(id, "licences") + "&viewId=" + view["snapshotId"]);
                CollectionAssert.AreEqual(ids.Select(i => "Contoso Plan " + i).ToArray(),
                    SheetRows(workbook, "Licences").Skip(1).Select(row => Text(row[0])).ToArray());
                StringAssert.Contains(Worksheets(workbook), "The comparison is limited to the first matching licence rows");
                Assert.AreEqual("500", Value(SheetRows(workbook, "Summary").Single(row => Text(row[0]) == "Row limit")[1]));
                Assert.AreEqual(1, app.Store.OverviewCalls);
            }
        }

        [TestMethod]
        public async Task PeopleExport_IntersectsReaderAndAdministratorFilters_AndRefusesAfterTheLockedScopeChanges()
        {
            const string filter = "[{\"d\":\"officeLocation\",\"v\":[\"Contoso North\"]}]";
            var provider = new ChangingFilter(filter);
            var directory = new UserDirectorySnapshotBuilder();
            for (var i = 1; i <= 20; i++)
                directory.AddUser(new UserDirectoryEntry
                {
                    UserId = i, UserPrincipalName = $"user{i}@contoso.example",
                    OfficeLocation = new[] { 6, 7, 11 }.Contains(i) ? "Contoso North" : "Contoso South"
                });
            var scopes = new ReportScopeResolver(provider, new FixedDirectory(directory.Build(LicenceActivityTests.Now)));
            var sources = new LicenceActivitySources { UserMetadata = true, UsageReports = true, NowUtc = LicenceActivityTests.Now };
            var loader = new SmallGroupsLoader();
            var store = new CachedLicenceActivityStore(loader,
                new LicenceActivityReadModelCache(utcNow: () => LicenceActivityTests.Now), "synthetic-scope");
            using (var host = new LicenceActivityHttpHost(store, sources, () => LicenceActivityTests.Now, scopes: scopes))
            {
                var overview = JObject.Parse(await host.Client.GetStringAsync(
                    "api/LicenceActivity/overview?from=2000-05-01&to=2000-06-25&departmentId=3&countryId=3"));
                Assert.AreEqual(2, (int)overview["distinctAssignedUsers"]);
                var id = (string)overview["snapshotId"];
                var users = JObject.Parse(await host.Client.GetStringAsync($"api/LicenceActivity/users?overviewId={id}"
                    + "&licenceTypeId=4&workload=outlook&top=1&page=2&pageSize=1&sort=upn&direction=asc"));
                Assert.AreEqual(2, (int)users["totalUsers"]);
                var usersId = (string)users["snapshotId"];
                var export = ExportUrl(id, "people", "es") + "&usersId=" + usersId;
                var bytes = await host.Client.GetByteArrayAsync(export);
                var rows = SheetRows(bytes, "Página actual de personas");
                Assert.AreEqual("Dirección de inicio de sesión", Text(rows[0][1]));
                Assert.IsTrue(rows.Skip(1).All(r => Text(r[1]) == (string)users["users"][0]["userPrincipalName"]));
                Assert.AreEqual("user7@contoso.example", Text(rows[1][1]));
                Assert.AreEqual(6, rows.Length, "Five service detail rows for the one person on page 2.");
                var text = Worksheets(bytes);
                StringAssert.Contains(text, "Contoso North");
                StringAssert.Contains(text, "Contoso Five Team");
                StringAssert.Contains(text, "Contoso Five Land");
                Assert.IsFalse(text.Contains("user11@contoso.example"), "Admitted by the administrator but excluded by the reader's choices.");
                Assert.IsFalse(text.Contains("user8@contoso.example"), "Admitted by the reader's choices but excluded by the administrator.");
                using (var zip = new ZipArchive(new MemoryStream(bytes)))
                    Assert.IsFalse(Names(zip).Contains("Licencias"), "An unrelated tab cannot ride along in a People workbook.");
                Assert.AreEqual(HttpStatusCode.BadRequest,
                    (await host.Client.GetAsync(ExportUrl(id, "byDemographic") + "&usersId=" + usersId)).StatusCode);

                provider.Replace(filter.Replace("Contoso North", "Contoso South"), 2);
                Assert.AreEqual(HttpStatusCode.Gone, (await host.Client.GetAsync(export)).StatusCode);
                Assert.AreEqual(HttpStatusCode.Gone, (await host.Client.GetAsync($"api/LicenceActivity/view?overviewId={id}")).StatusCode);
                Assert.AreEqual(1, loader.Loads, "Export does not refresh either analytics snapshot.");
            }
        }

        [TestMethod]
        public async Task WithoutSeePii_DepartmentAndCountryNarrowingIsRefused_AndTheOverviewWithholdsSmallGroups()
        {
            using (var app = new Harness())
            {
                // A department and a country can leave one person, whose licences and activity the figures then are.
                app.Principal = SignedIn();
                foreach (var url in new[] { "api/LicenceActivity/overview?departmentId=7", "api/LicenceActivity/overview?countryId=0",
                    "api/LicenceActivity/overview?departmentId=7&countryId=3" })
                {
                    var refused = await app.Client.GetAsync(url);
                    Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode, url);
                    var body = JObject.Parse(await refused.Content.ReadAsStringAsync());
                    Assert.AreEqual("portalPermissionRequired", (string)body["code"], url);
                    Assert.AreEqual("seePii", (string)body["permission"], url);
                }
                Assert.AreEqual(0, app.Store.OverviewCalls, "A refused request must not read anything.");

                // Everyone the administrator's filter admits stays open - built with the small-group floor.
                var withoutSeePii = await app.Json("api/LicenceActivity/overview");
                Assert.AreEqual(5, app.Store.LastQuery.MinimumGroupSize);
                Assert.AreEqual(5, (int)withoutSeePii["query"]["minimumGroupSize"]);

                // A See PII reader is never served that overview, nor its reader theirs: they are cached apart.
                app.Principal = SignedIn(PortalRoles.SeePii);
                var withSeePii = await app.Json("api/LicenceActivity/overview");
                Assert.IsNull(app.Store.LastQuery.MinimumGroupSize);
                Assert.AreNotEqual((string)withoutSeePii["snapshotId"], (string)withSeePii["snapshotId"]);
                Assert.AreEqual(2, app.Store.OverviewCalls);
                await app.Json("api/LicenceActivity/overview?departmentId=7&countryId=0");
                Assert.AreEqual(7, app.Store.LastQuery.DepartmentId);
                Assert.IsNull(app.Store.LastQuery.MinimumGroupSize, "See PII narrows and sees every group, as before.");

                // Figures prepared for a See PII reader are never exported to a reader without it: they are expired,
                // and the page fetches the reader's own.
                app.Principal = SignedIn();
                Assert.AreEqual(HttpStatusCode.Gone,
                    (await app.Client.GetAsync(ExportUrl((string)withSeePii["snapshotId"], "byDemographic"))).StatusCode);
                Assert.AreEqual(HttpStatusCode.OK,
                    (await app.Client.GetAsync(ExportUrl((string)withoutSeePii["snapshotId"], "byDemographic"))).StatusCode);
            }
        }

        [TestMethod]
        public async Task WithoutSeePii_TheScreenAndTheWorkbookFoldTheSameSmallGroups_AndSeePiiSeesThemAll()
        {
            var sources = new LicenceActivitySources { UserMetadata = true, UsageReports = true, NowUtc = LicenceActivityTests.Now };
            var store = new CachedLicenceActivityStore(
                new SmallGroupsLoader(), new LicenceActivityReadModelCache(utcNow: () => LicenceActivityTests.Now), "synthetic-scope");
            IPrincipal principal = SignedIn();
            using (var host = new LicenceActivityHttpHost(store, sources, () => LicenceActivityTests.Now, () => principal))
            {
                const string url = "api/LicenceActivity/overview?from=2000-05-01&to=2000-06-25";
                var hidden = new[] { "Contoso One Team", "Contoso Four Team", "Contoso One Land", "Contoso Four Land" };

                var overview = await host.Client.GetStringAsync(url);
                var json = JObject.Parse(overview);
                Assert.AreEqual(2, (int)json["otherDepartments"]);
                Assert.IsTrue((bool)json["departments"].Last["other"]);
                Assert.IsTrue((bool)json["licences"].Single(sku => (int)sku["licenceTypeId"] == 2)["withheld"]);
                var export = await host.Client.GetAsync(ExportUrl((string)json["snapshotId"], "byDemographic"));
                Assert.AreEqual(HttpStatusCode.OK, export.StatusCode);
                var workbook = Worksheets(await export.Content.ReadAsByteArrayAsync());
                StringAssert.Contains(workbook, "2 smaller groups, combined");
                foreach (var name in hidden)
                {
                    Assert.IsFalse(overview.Contains(name), name + " on screen");
                    Assert.IsFalse(workbook.Contains(name), name + " in the workbook");
                }

                principal = SignedIn(PortalRoles.SeePii);
                var full = await host.Client.GetStringAsync(url);
                var fullJson = JObject.Parse(full);
                Assert.AreEqual(0, (int)fullJson["otherDepartments"]);
                Assert.IsFalse((bool)fullJson["licences"].Single(sku => (int)sku["licenceTypeId"] == 2)["withheld"]);
                var fullWorkbook = Worksheets(await (await host.Client.GetAsync(
                    ExportUrl((string)fullJson["snapshotId"], "byDemographic"))).Content.ReadAsByteArrayAsync());
                foreach (var name in hidden)
                {
                    StringAssert.Contains(full, name);
                    StringAssert.Contains(fullWorkbook, name);
                }
            }
        }

        private static string Worksheets(byte[] workbook)
        {
            using (var zip = new ZipArchive(new MemoryStream(workbook)))
                return string.Join("\n", zip.Entries
                    .Where(e => e.FullName.StartsWith("xl/", StringComparison.Ordinal) && e.FullName.EndsWith(".xml", StringComparison.Ordinal))
                    .Select(e => new StreamReader(e.Open()).ReadToEnd()));
        }

        [TestMethod]
        public async Task WithoutSeePii_ALicenceThatWouldGiveASmallOneBack_IsWithheldOnScreenAndInTheWorkbook_AndSeePiiSeesIt()
        {
            var sources = new LicenceActivitySources { UserMetadata = true, UsageReports = true, NowUtc = LicenceActivityTests.Now };
            var store = new CachedLicenceActivityStore(
                new ComplementLoader(), new LicenceActivityReadModelCache(utcNow: () => LicenceActivityTests.Now), "synthetic-scope");
            IPrincipal principal = SignedIn();
            using (var host = new LicenceActivityHttpHost(store, sources, () => LicenceActivityTests.Now, () => principal))
            {
                const string url = "api/LicenceActivity/overview?from=2000-05-01&to=2000-06-25";
                JToken Licence(JObject overview, string name) => overview["licences"].Single(sku => (string)sku["name"] == name);

                var json = JObject.Parse(await host.Client.GetStringAsync(url));
                Assert.AreEqual("fewHolders", (string)Licence(json, "Contoso B")["withheldReason"]);
                var c = Licence(json, "Contoso C");
                Assert.IsTrue((bool)c["withheld"]);
                Assert.AreEqual("revealsFewPeople", (string)c["withheldReason"]);
                Assert.AreEqual(0, c["workloads"].Count(), "Withheld, never 0.");
                Assert.AreEqual(JTokenType.Null, c["adoptionScore"].Type);
                Assert.AreEqual(JTokenType.Null, c["assignedUsers"].Type);
                Assert.IsFalse((bool)Licence(json, "Contoso A")["withheld"]);
                Assert.AreEqual(5, json["allLicences"]["workloads"].Count(), "Everyone holding a licence stays.");

                var exportUrl = await LicenceExportUrl(host.Client, (string)json["snapshotId"]);
                var workbook = await host.Client.GetByteArrayAsync(exportUrl);
                var rows = SheetRows(workbook, "Licences");
                foreach (var name in new[] { "Contoso B", "Contoso C" })
                {
                    var withheld = rows.Single(row => Text(row[0]) == name);
                    Assert.IsNull(Value(withheld[2]), "Assignment count");
                    Assert.IsNull(Value(withheld[3]), "Adoption score");
                    Assert.IsNull(Value(withheld[7]), "High activity band");
                    Assert.AreEqual("Withheld", Text(withheld[12]));
                }
                var baselineTeams = rows.Single(row => Text(row[0]) == "Everyone holding a licence" && Text(row[5]) == "Teams");
                Assert.IsNull(Value(baselineTeams[7]), "A small baseline activity band is also withheld.");
                Assert.AreEqual("Withheld", Text(baselineTeams[12]));

                principal = SignedIn(PortalRoles.SeePii);
                var full = JObject.Parse(await host.Client.GetStringAsync(url));
                foreach (var name in new[] { "Contoso A", "Contoso B", "Contoso C" })
                {
                    Assert.IsFalse((bool)Licence(full, name)["withheld"], name);
                    Assert.AreEqual(JTokenType.Null, Licence(full, name)["withheldReason"].Type, name);
                    Assert.AreEqual(5, Licence(full, name)["workloads"].Count(), name);
                }
                var fullWorkbook = await host.Client.GetByteArrayAsync(await LicenceExportUrl(host.Client, (string)full["snapshotId"]));
                var fullTeams = SheetRows(fullWorkbook, "Licences").Single(row => Text(row[0]) == "Contoso B" && Text(row[5]) == "Teams");
                Assert.AreEqual("3", Value(fullTeams[2]));
                Assert.AreEqual("3", Value(fullTeams[7]));
            }
        }

        private static string ExportUrl(string overviewId, string tab, string language = "en") =>
            $"api/LicenceActivity/export?overviewId={overviewId}&tab={tab}&language={language}";

        private static async Task<string> LicenceExportUrl(HttpClient client, string overviewId, string selection = "", string language = "en")
        {
            var view = JObject.Parse(await client.GetStringAsync($"api/LicenceActivity/view?overviewId={overviewId}&language={language}{selection}"));
            return ExportUrl(overviewId, "licences", language) + "&viewId=" + view["snapshotId"];
        }

        private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        private static XElement[][] SheetRows(byte[] workbook, string name)
        {
            using (var zip = new ZipArchive(new MemoryStream(workbook)))
            {
                var sheets = Names(zip);
                var ordinal = Array.IndexOf(sheets, name) + 1;
                Assert.IsTrue(ordinal > 0, "Missing worksheet: " + name);
                using (var stream = zip.GetEntry($"xl/worksheets/sheet{ordinal}.xml").Open())
                {
                    var rows = XDocument.Load(stream).Descendants(Spreadsheet + "row").ToArray();
                    int Column(XElement cell) => ((string)cell.Attribute("r")).TakeWhile(char.IsLetter)
                        .Aggregate(0, (column, letter) => 26 * column + letter - 'A' + 1) - 1;
                    var columns = 1 + rows.SelectMany(r => r.Elements(Spreadsheet + "c")).Max(Column);
                    return rows.Select(row =>
                    {
                        var cells = new XElement[columns];
                        foreach (var cell in row.Elements(Spreadsheet + "c")) cells[Column(cell)] = cell;
                        return cells;
                    }).ToArray();
                }
            }
        }

        private static string[] Names(ZipArchive zip)
        {
            using (var stream = zip.GetEntry("xl/workbook.xml").Open())
                return XDocument.Load(stream).Descendants(Spreadsheet + "sheet").Select(s => (string)s.Attribute("name")).ToArray();
        }

        private static string Text(XElement cell) => (string)cell?.Descendants(Spreadsheet + "t").SingleOrDefault();
        private static string Value(XElement cell) => (string)cell?.Element(Spreadsheet + "v");

        private sealed class ComplementLoader : ILicenceActivityReadModelLoader
        {
            public Task<LicenceActivityReadModel> LoadReadModelAsync(
                LicenceActivityQuery range, LicenceActivitySources sources,
                ILicenceActivityDiagnostics diagnostics, CancellationToken cancellationToken) =>
                Task.FromResult(LicenceActivityReadModelTests.ComplementModel(range));
        }

        private sealed class SmallGroupsLoader : ILicenceActivityReadModelLoader
        {
            internal int Loads { get; private set; }
            public Task<LicenceActivityReadModel> LoadReadModelAsync(
                LicenceActivityQuery range, LicenceActivitySources sources,
                ILicenceActivityDiagnostics diagnostics, CancellationToken cancellationToken)
            {
                Loads++;
                return Task.FromResult(LicenceActivityReadModelTests.SmallGroupsModel(range));
            }
        }

        private sealed class ChangingFilter : IGlobalFilterProvider
        {
            private IGlobalFilterProvider _current;
            internal ChangingFilter(string filter) => Replace(filter, 1);
            internal void Replace(string filter, int revision) => _current = GlobalFilterProviders.Fixed(
                new GlobalFilterRecord { StorageAvailable = true, FilterJson = filter, Revision = revision });
            public IGlobalFilterStore Store => throw new NotSupportedException();
            public void Invalidate() { }
            public Task<GlobalFilterState> GetAsync(CancellationToken cancellationToken) => _current.GetAsync(cancellationToken);
        }

        private sealed class FixedDirectory : IUserDirectorySource
        {
            private readonly UserDirectorySnapshot _snapshot;
            internal FixedDirectory(UserDirectorySnapshot snapshot) => _snapshot = snapshot;
            public Task<UserDirectorySnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(_snapshot);
            public void Prefetch() { }
            public void Invalidate() { }
        }

        [TestMethod]
        public async Task FailedRun_IsTerminalAndRetryable_NotAnEmptySuccessfulReport()
        {
            using (var app = new Harness())
            {
                app.Store.OverviewLoader = () => Task.FromException<LicenceActivityOverview>(new InvalidOperationException("private filter"));
                var failed = await app.Client.GetAsync("api/LicenceActivity/overview");
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
                Assert.AreEqual(TimeSpan.FromSeconds(5), failed.Headers.RetryAfter.Delta);
                Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("private filter"));
                app.Store.OverviewLoader = () => Task.FromResult(LicenceActivityTests.SampleOverview());
                Assert.AreEqual(HttpStatusCode.OK, (await app.Client.GetAsync("api/LicenceActivity/overview")).StatusCode);
                Assert.AreEqual(2, app.Store.OverviewCalls);
            }
        }

        private static IPrincipal SignedIn(params string[] roles)
        {
            var identity = new ClaimsIdentity("synthetic-test");
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, "synthetic-reader"));
            foreach (var role in roles) identity.AddClaim(new Claim(ClaimTypes.Role, role));
            return new ClaimsPrincipal(identity);
        }

        private sealed class Harness : IDisposable
        {
            private readonly LicenceActivityHttpHost _host;
            internal DateTime Now = LicenceActivityTests.Now;
            // The report's full reader. Tests of what a reader WITHOUT the permission sees set SignedIn().
            internal IPrincipal Principal = SignedIn(PortalRoles.SeePii);
            internal readonly FakeStore Store = new FakeStore();
            internal readonly LicenceActivitySources Sources = new LicenceActivitySources
            {
                UserMetadata = true, UsageReports = true, NowUtc = LicenceActivityTests.Now
            };
            internal HttpClient Client => _host.Client;

            internal Harness()
            {
                _host = new LicenceActivityHttpHost(Store, Sources, () => Now, () => Principal);
            }

            internal async Task<JObject> Json(string url)
            {
                var response = await Client.GetAsync(url);
                var body = await response.Content.ReadAsStringAsync();
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
                return JObject.Parse(body);
            }
            public void Dispose() => _host.Dispose();
        }

        private sealed class FakeStore : ILicenceActivityStore
        {
            internal int OverviewCalls;
            internal int UserCalls;
            internal LicenceActivityQuery LastQuery;
            internal Func<Task<LicenceActivityOverview>> OverviewLoader = () => Task.FromResult(LicenceActivityTests.SampleOverview());
            public Task<LicenceActivityOverview> LoadOverviewAsync(LicenceActivityQuery query, LicenceActivitySources sources,
                ILicenceActivityDiagnostics diagnostics, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref OverviewCalls);
                LastQuery = query;
                return OverviewLoader();
            }
            public Task<LicenceActivityUsers> LoadUsersAsync(LicenceActivityOverview overview, LicenceActivityQuery query,
                LicenceActivitySources sources, ILicenceActivityDiagnostics diagnostics, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref UserCalls);
                return Task.FromResult(new LicenceActivityUsers { TotalUsers = 3, RankedUsers = 2 });
            }
        }

    }
}
