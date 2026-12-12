extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.SpoWebActivity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    /// <summary>
    /// The API answers in JSON and only in JSON, whatever the caller's <c>Accept</c> header asks for (#967).
    /// </summary>
    /// <remarks>
    /// net10: the ASP.NET Core counterpart of <c>WebApiJsonOnlyTests</c> on <c>main</c> (stable build 1867), which tests
    /// Web API 2's <c>WebApiConfig.Register</c> through an <c>HttpServer</c>. Neither exists on this host: Program
    /// registers MVC with <c>AddControllersWithViews(...).AddWebApiCompatibleJson()</c>, which never had an XML formatter
    /// to remove. So these tests pin what #967 guarantees, on this host's own registration: no formatter reads or writes
    /// XML, a caller that prefers XML (a browser navigation among them) gets JSON rather than a 406, and the JSON is
    /// written by the same Newtonsoft settings as the .NET Framework build, so <c>[JsonIgnore]</c>d members stay
    /// unpublished. All data is synthetic.
    /// </remarks>
    [TestClass]
    public class CoreJsonOnlyNegotiationTests
    {
        /// <summary>The Accept headers #967's tests send: XML by name, and a browser's navigation, which ranks XML above */*.</summary>
        private const string BrowserNavigation = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

        private static WebActivityNamedCount Probe() =>
            new WebActivityNamedCount { Name = "Contoso intranet", Count = 12, SharePct = 50, People = 3, Key = 42 };

        [AllowAnonymous]
        [Route("api/JsonOnlyProbe")]
        public sealed class JsonOnlyProbeController : ControllerBase
        {
            [HttpGet]
            public IActionResult Get() => Ok(Probe());

            [HttpGet, Route("refused")]
            public IActionResult Refused() => BadRequest(new { code = "probeRefused", message = "Synthetic refusal." });

            [HttpGet, Route("failed")]
            public IActionResult Failed() => StatusCode(500, new { code = "probeFailed", message = "Synthetic failure." });

            [HttpPost, Route("echo")]
            public IActionResult Echo([FromBody] WebActivityNamedCount body) =>
                body == null ? (IActionResult)BadRequest(new { code = "probeUnread" }) : Ok(body);
        }

        [TestMethod]
        public void TheProductionRegistration_IsTheOneTheseTestsBuild()
        {
            var program = File.ReadAllText(WebProjectFile("Program.cs"));
            StringAssert.Contains(program,
                "AddControllersWithViews(options => options.AddCrossSiteRequestDefence()).AddWebApiCompatibleJson()",
                "Program no longer registers MVC as these tests do: rebuild them from its registration.");
            foreach (var xml in new[] { "AddXmlSerializerFormatters", "AddXmlDataContractSerializerFormatters", "XmlSerializerOutputFormatter", "XmlDataContractSerializerOutputFormatter" })
            {
                Assert.IsFalse(program.Contains(xml), "Program registers an XML formatter (" + xml + "): the API must answer only in JSON.");
            }
            Assert.IsFalse(program.Contains("ReturnHttpNotAcceptable"), "A caller that prefers XML must get JSON, not a 406.");
            Assert.IsFalse(program.Contains("RespectBrowserAcceptHeader"), "A browser navigation must get JSON, not a negotiated XML or HTML body.");
        }

        [TestMethod]
        public void TheProductionFormatters_ReadAndWriteOnlyJson()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllersWithViews(options => options.AddCrossSiteRequestDefence()).AddWebApiCompatibleJson();
            using (var provider = services.BuildServiceProvider())
            {
                var options = provider.GetRequiredService<IOptions<MvcOptions>>().Value;

                var xmlWriters = options.OutputFormatters.OfType<OutputFormatter>()
                    .Where(f => f.SupportedMediaTypes.Any(m => m.IndexOf("xml", StringComparison.OrdinalIgnoreCase) >= 0))
                    .Select(f => f.GetType().Name).ToList();
                Assert.AreEqual(0, xmlWriters.Count, "XML writers: " + string.Join(", ", xmlWriters));
                var xmlReaders = options.InputFormatters.OfType<InputFormatter>()
                    .Where(f => f.SupportedMediaTypes.Any(m => m.IndexOf("xml", StringComparison.OrdinalIgnoreCase) >= 0))
                    .Select(f => f.GetType().Name).ToList();
                Assert.AreEqual(0, xmlReaders.Count, "XML readers: " + string.Join(", ", xmlReaders));

                // JSON is Newtonsoft's, configured as Web API 2's formatter was; System.Text.Json would ignore [JsonIgnore].
                Assert.AreEqual(1, options.OutputFormatters.OfType<NewtonsoftJsonOutputFormatter>().Count());
                Assert.AreEqual(0, options.OutputFormatters.OfType<SystemTextJsonOutputFormatter>().Count());
                Assert.AreEqual(1, options.InputFormatters.OfType<NewtonsoftJsonInputFormatter>().Count(f => !(f is NewtonsoftJsonPatchInputFormatter)));
                Assert.AreEqual(0, options.InputFormatters.OfType<SystemTextJsonInputFormatter>().Count());

                // An object reply that no formatter can write as asked still gets the first that can: JSON, never a 406.
                Assert.IsFalse(options.ReturnHttpNotAcceptable);
                Assert.IsFalse(options.RespectBrowserAcceptHeader);
                Assert.IsNull(options.FormatterMappings.GetMediaTypeMappingForFormat("xml"), "?format=xml must not select XML.");
            }
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("application/json")]
        [DataRow("application/xml")]
        [DataRow("text/xml")]
        [DataRow(BrowserNavigation)]
        public async Task AnObjectReply_IsJson_WhateverTheCallerAccepts(string accept)
        {
            using (var host = Host())
            {
                var (response, body) = await Get(host, "api/JsonOnlyProbe", accept);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
                Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType, body);
                var json = JObject.Parse(body);
                CollectionAssert.AreEquivalent(new[] { "name", "count", "sharePct" }, json.Properties().Select(p => p.Name).ToArray(), body);
                Assert.AreEqual("Contoso intranet", (string)json["name"]);
                Assert.AreEqual(12, (long)json["count"]);
                Assert.IsFalse(body.Contains("People") || body.Contains("people") || body.Contains("\"key\"") || body.Contains("\"Key\""),
                    "A [JsonIgnore]d member was published: " + body);
            }
        }

        [TestMethod]
        [DataRow("api/JsonOnlyProbe/refused", HttpStatusCode.BadRequest, "probeRefused")]
        [DataRow("api/JsonOnlyProbe/failed", HttpStatusCode.InternalServerError, "probeFailed")]
        public async Task ARefusal_IsJson_EvenToACallerThatPrefersXml(string url, HttpStatusCode status, string code)
        {
            using (var host = Host())
            {
                foreach (var accept in new[] { "application/xml", "text/xml", BrowserNavigation })
                {
                    var (response, body) = await Get(host, url, accept);

                    Assert.AreEqual(status, response.StatusCode, body);
                    Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType, accept + ": " + body);
                    Assert.AreEqual(code, (string)JObject.Parse(body)["code"], body);
                }
            }
        }

        [TestMethod]
        public async Task ARequestBody_IsReadAsJson_AndNeverAsXml()
        {
            using (var host = Host())
            {
                using (var json = await host.Client.SendAsync(Post("{\"name\":\"Contoso intranet\",\"count\":12}", "application/json")))
                {
                    var body = await json.Content.ReadAsStringAsync();
                    Assert.AreEqual(HttpStatusCode.OK, json.StatusCode, body);
                    Assert.AreEqual("Contoso intranet", (string)JObject.Parse(body)["name"]);
                }

                const string xmlBody = "<WebActivityNamedCount><Name>Contoso intranet</Name><Count>12</Count></WebActivityNamedCount>";
                foreach (var mediaType in new[] { "application/xml", "text/xml" })
                {
                    using (var xml = await host.Client.SendAsync(Post(xmlBody, mediaType)))
                    {
                        Assert.AreEqual(HttpStatusCode.UnsupportedMediaType, xml.StatusCode, mediaType + " was read.");
                    }
                }
            }
        }

        /// <summary>A POST as the portal's scripts send it, so the cross-site defence lets it through to the formatters.</summary>
        private static HttpRequestMessage Post(string body, string mediaType)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "api/JsonOnlyProbe/echo")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType),
            };
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            return request;
        }

        private static PortalTestHost Host() =>
            new PortalTestHost(new[] { typeof(JsonOnlyProbeController) }, PortalTestHost.SignedIn(), PortalAccessPolicy.Enforcing,
                crossSiteDefence: true);

        private static async Task<(HttpResponseMessage, string)> Get(PortalTestHost host, string url, string accept)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(accept)) request.Headers.TryAddWithoutValidation("Accept", accept);
            var response = await host.Client.SendAsync(request);
            return (response, await response.Content.ReadAsStringAsync());
        }

        private static string WebProjectFile(string name)
        {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null)
            {
                var candidate = Path.Combine(directory.FullName, "Web", name);
                if (File.Exists(candidate)) return candidate;
                directory = directory.Parent;
            }

            Assert.Fail(name + " was not found.");
            return null;
        }
    }
}
