extern alias AnalyticsWeb;

using Common.Entities;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Principal;
using System.Threading.Tasks;
using AgentProfileController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.AgentProfileAPIController;
using GlobalFilterProviders = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.GlobalFilterProviders;
using PortalAccessPolicy = AnalyticsWeb::Web.AnalyticsWeb.Security.PortalAccessPolicy;
using PortalPermissionDeniedModel = AnalyticsWeb::Web.AnalyticsWeb.Security.PortalPermissionDeniedModel;
using PortalRoles = AnalyticsWeb::Web.AnalyticsWeb.Security.PortalRoles;
using ReportScopeResolver = AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters.ReportScopeResolver;

namespace Tests.UnitTests
{
    /// <summary>
    /// <c>api/AgentProfile</c>'s routes and the refusals it makes before it reads the database, over the ASP.NET Core host.
    /// All data is synthetic.
    /// </summary>
    /// <remarks>
    /// net10: the controller is the Core port of <c>main</c>'s Web API 2 controller (stable build 1867), which routed with
    /// <c>[RoutePrefix("api/AgentProfile")]</c>. <c>AgentProfileSqlIntegrationTests</c> calls the actions directly against
    /// LocalDB; these tests send real requests, so they prove the three routes, sign-in, the See PII refusals and the 400s
    /// reach a caller as main's do. No request here gets as far as the database: the factory's connection string names
    /// none that exists.
    /// </remarks>
    [TestClass]
    public class AgentProfileCoreRoutingTests
    {
        private static readonly DateTime Now = new DateTime(2026, 9, 30, 9, 0, 0, DateTimeKind.Utc);
        private const string AgentKey = "T_00000000-0000-0000-0000-000000000001.contoso-agent";

        [TestMethod]
        public async Task EveryRoute_NeedsSignIn()
        {
            using (var host = Host(PortalTestHost.Anonymous()))
            {
                foreach (var route in new[] { "summary", "people", "costs" })
                {
                    using (var response = await host.Client.GetAsync("api/AgentProfile/" + route + "?agentKey=" + Uri.EscapeDataString(AgentKey)))
                        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, route);
                }
            }
        }

        [TestMethod]
        public async Task People_WithoutSeePii_IsRefusedBeforeItRuns()
        {
            using (var host = Host(PortalTestHost.SignedIn()))
            {
                await AssertSeePiiRefusal(await host.Client.GetAsync("api/AgentProfile/people?agentKey=" + Uri.EscapeDataString(AgentKey)));

                // A refusal is the same refusal whatever the caller accepts.
                var request = new HttpRequestMessage(HttpMethod.Get, "api/AgentProfile/people?agentKey=" + Uri.EscapeDataString(AgentKey));
                request.Headers.TryAddWithoutValidation("Accept", "application/xml");
                await AssertSeePiiRefusal(await host.Client.SendAsync(request));
            }
        }

        [TestMethod]
        public async Task Summary_WithExplicitDates_NeedsSeePii()
        {
            using (var host = Host(PortalTestHost.SignedIn()))
            {
                await AssertSeePiiRefusal(await host.Client.GetAsync(
                    "api/AgentProfile/summary?agentKey=" + Uri.EscapeDataString(AgentKey) + "&from=2026-09-01&to=2026-09-08"));
                await AssertSeePiiRefusal(await host.Client.GetAsync(
                    "api/AgentProfile/summary?agentKey=" + Uri.EscapeDataString(AgentKey) + "&to=2026-09-08"));
            }
        }

        [TestMethod]
        public async Task ABadParameter_IsA400_WithItsCode()
        {
            var tooLong = new string('a', 1025); // MaxAgentKeyLength is 1024
            using (var host = Host(PortalTestHost.SignedIn(PortalRoles.SeePii)))
            {
                foreach (var url in new[]
                {
                    "api/AgentProfile/summary",
                    "api/AgentProfile/summary?agentKey=%20",
                    "api/AgentProfile/summary?agentKey=" + tooLong,
                    "api/AgentProfile/people?agentKey=",
                    "api/AgentProfile/costs",
                    "api/AgentProfile/costs?agentKey=" + Uri.EscapeDataString(AgentKey) + "&to=not-a-date",
                    "api/AgentProfile/costs?agentKey=" + Uri.EscapeDataString(AgentKey) + "&from=0001-01-01",
                })
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                    using (var response = await host.Client.SendAsync(request))
                    {
                        var body = await response.Content.ReadAsStringAsync();
                        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, url + ": " + body);
                        Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType, url + ": " + body);
                        var json = JObject.Parse(body);
                        Assert.AreEqual("invalidRequest", (string)json["code"], url + ": " + body);
                        Assert.IsFalse(string.IsNullOrWhiteSpace((string)json["message"]), url);
                    }
                }
            }
        }

        [TestMethod]
        public async Task OnlyTheThreeRoutesExist_AndOnlyForGet()
        {
            using (var host = Host(PortalTestHost.SignedIn(PortalRoles.SeePii)))
            {
                using (var response = await host.Client.GetAsync("api/AgentProfile/other?agentKey=" + Uri.EscapeDataString(AgentKey)))
                    Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);

                var post = new HttpRequestMessage(HttpMethod.Post, "api/AgentProfile/summary?agentKey=" + Uri.EscapeDataString(AgentKey))
                {
                    Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
                };
                post.Headers.Add("X-Requested-With", "XMLHttpRequest");
                using (var response = await host.Client.SendAsync(post))
                    Assert.AreEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
            }
        }

        private static async Task AssertSeePiiRefusal(HttpResponseMessage response)
        {
            using (response)
            {
                var body = await response.Content.ReadAsStringAsync();

                Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, body);
                Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType, body);
                var json = JObject.Parse(body);
                Assert.AreEqual(PortalPermissionDeniedModel.ErrorCode, (string)json["code"], body);
                Assert.AreEqual("seePii", (string)json["permission"], body);
                Assert.AreEqual(PortalRoles.SeePii, (string)json["role"], body);
                var cache = response.Headers.CacheControl;
                Assert.IsTrue(cache != null && cache.NoStore && cache.Private, "Cache-Control is '" + cache + "'.");
            }
        }

        private static PortalTestHost Host(IPrincipal principal) =>
            new PortalTestHost(
                new[] { typeof(AgentProfileController) },
                principal,
                PortalAccessPolicy.Enforcing,
                _ => new AgentProfileController(
                    // Never opened: every request these tests send is answered before the database is read.
                    new ConnectionStringAnalyticsDbContextFactory(@"Server=(localdb)\NoSuchInstance;Database=Unused;Integrated Security=true;Connect Timeout=1"),
                    new ReportScopeResolver(GlobalFilterProviders.None, new CopilotSpendServiceTests.FixedDirectory(null)),
                    null,
                    () => Now),
                crossSiteDefence: true);
    }
}
