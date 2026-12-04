extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb;
using Common.Entities.SpoWebActivity;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Formatting;
using System.Threading.Tasks;
using System.Web.Http;
using System.Web.Http.Dispatcher;
using System.Web.Http.ModelBinding;

namespace Tests.UnitTests
{
    /// <summary>
    /// The Web API answers in JSON only. Server-only members - such as the people count behind a row, which decides what a
    /// reader without See PII is shown - are kept out of a response by Newtonsoft's <see cref="JsonIgnoreAttribute"/>. Web
    /// API's default XML formatter serialises with DataContractSerializer, which does not read that attribute.
    /// </summary>
    [TestClass]
    public class WebApiJsonOnlyTests
    {
        private const string BrowserNavigationAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

        private const string WhyJsonOnly =
            "Server-only members are kept out of a response by [JsonIgnore], which only Newtonsoft JSON reads; any other " +
            "response formatter may ignore it. Prove that a new formatter honours [JsonIgnore] before adding it here.";

        public sealed class JsonOnlyProbeController : ApiController
        {
            [HttpGet, Route("api/JsonOnlyProbe")]
            public WebActivityNamedCount Read() => Model();
        }

        [TestMethod]
        public void TheProductionConfiguration_WritesResponsesWithNewtonsoftJsonOnly()
        {
            using (var config = new HttpConfiguration())
            {
                WebApiConfig.Register(config);

                var expected = new[] { typeof(JsonMediaTypeFormatter), typeof(FormUrlEncodedMediaTypeFormatter), typeof(JQueryMvcFormUrlEncodedFormatter) };
                var actual = config.Formatters.Select(f => f.GetType()).ToList();
                CollectionAssert.AreEquivalent(expected, actual, $"Formatters: {Names(actual)}. {WhyJsonOnly}");

                foreach (var type in new[] { typeof(WebActivityNamedCount), typeof(HttpError) })
                {
                    var writers = config.Formatters.Where(f => f.CanWriteType(type)).Select(f => f.GetType()).ToList();
                    CollectionAssert.AreEqual(new[] { typeof(JsonMediaTypeFormatter) }, writers, $"Writers of {type.Name}: {Names(writers)}. {WhyJsonOnly}");
                }
            }
        }

        [DataTestMethod]
        [DataRow("application/xml")]
        [DataRow("text/xml")]
        [DataRow(BrowserNavigationAccept)]
        public void ACallerAskingForXml_IsAnsweredInJson(string accept)
        {
            using (var config = new HttpConfiguration())
            using (var request = Request(accept))
            {
                WebApiConfig.Register(config);

                var result = config.Services.GetContentNegotiator().Negotiate(typeof(WebActivityNamedCount), request, config.Formatters);

                Assert.IsNotNull(result, $"Nothing could answer {accept}.");
                Assert.IsInstanceOfType(result.Formatter, typeof(JsonMediaTypeFormatter));
                Assert.AreEqual("application/json", result.MediaType.MediaType);
            }
        }

        [TestMethod]
        public async Task AModelSentToACallerAskingForXml_LeavesOutItsServerOnlyMembers()
        {
            using (var config = new HttpConfiguration())
            using (var request = Request("application/xml"))
            {
                WebApiConfig.Register(config);
                var result = config.Services.GetContentNegotiator().Negotiate(typeof(WebActivityNamedCount), request, config.Formatters);

                using (var content = new ObjectContent(typeof(WebActivityNamedCount), Model(), result.Formatter, result.MediaType))
                {
                    AssertNoServerOnlyMembers(await content.ReadAsStringAsync());
                }
            }
        }

        [DataTestMethod]
        [DataRow("application/xml")]
        [DataRow(BrowserNavigationAccept)]
        public async Task ARequestThroughTheProductionPipeline_IsAnsweredInJson_WithoutServerOnlyMembers(string accept)
        {
            using (var config = new HttpConfiguration())
            {
                WebApiConfig.Register(config);

                // Attribute routes are built from the resolved controller types on the first request, so the
                // resolver is replaced after Register and before that request.
                config.Services.Replace(typeof(IHttpControllerTypeResolver), new ProbeControllerOnly());

                using (var client = new HttpClient(new HttpServer(config)))
                using (var request = Request(accept))
                using (var response = await client.SendAsync(request))
                {
                    var body = await response.Content.ReadAsStringAsync();

                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
                    Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType, body);
                    Assert.AreEqual(JTokenType.Object, JToken.Parse(body).Type, body);
                    AssertNoServerOnlyMembers(body);
                }
            }
        }

        private static WebActivityNamedCount Model() =>
            new WebActivityNamedCount { Name = "Contoso intranet", Count = 12, SharePct = 50, People = 3, Key = 42 };

        private static void AssertNoServerOnlyMembers(string body)
        {
            var serverOnly = typeof(WebActivityNamedCount).GetProperties()
                .Where(p => p.IsDefined(typeof(JsonIgnoreAttribute), true))
                .Select(p => p.Name)
                .ToList();
            Assert.IsTrue(serverOnly.Count > 0, "The model has no [JsonIgnore] member left to prove anything with.");

            StringAssert.Contains(body, "Contoso intranet", "The model was not written at all.");
            foreach (var name in serverOnly)
            {
                Assert.IsFalse(body.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0, $"{name} was sent: {body}");
            }
        }

        private static HttpRequestMessage Request(string accept)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/api/JsonOnlyProbe");
            request.Headers.Accept.ParseAdd(accept);
            return request;
        }

        private static string Names(IEnumerable<Type> types) => string.Join(", ", types.Select(t => t.Name));

        private sealed class ProbeControllerOnly : IHttpControllerTypeResolver
        {
            public ICollection<Type> GetControllerTypes(IAssembliesResolver assembliesResolver) => new[] { typeof(JsonOnlyProbeController) };
        }
    }
}
