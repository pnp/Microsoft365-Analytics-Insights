extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb;
using Common.Entities.SpoWebActivity;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Formatting;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using System.Web.Http;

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
        private static readonly string[] XmlMediaTypes = { "application/xml", "text/xml" };

        [TestMethod]
        public void TheProductionConfiguration_HasNoFormatterThatWritesXml()
        {
            using (var config = new HttpConfiguration())
            {
                WebApiConfig.Register(config);

                foreach (var mediaType in XmlMediaTypes)
                {
                    var writer = config.Formatters.FindWriter(typeof(WebActivityNamedCount), new MediaTypeHeaderValue(mediaType));
                    Assert.IsNull(writer, $"{writer?.GetType().Name} still writes {mediaType}.");
                }

                var xmlFormatters = config.Formatters
                    .Where(f => f.SupportedMediaTypes.Any(m => XmlMediaTypes.Contains(m.MediaType, StringComparer.OrdinalIgnoreCase)))
                    .Select(f => f.GetType().Name)
                    .ToList();
                Assert.AreEqual(0, xmlFormatters.Count, "Formatters still handling XML: " + string.Join(", ", xmlFormatters));
            }
        }

        [DataTestMethod]
        [DataRow("application/xml")]
        [DataRow("text/xml")]
        [DataRow("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8")] // A browser opening an API URL.
        public void ACallerAskingForXml_IsAnsweredInJson(string accept)
        {
            using (var config = new HttpConfiguration())
            using (var request = Request(accept))
            {
                WebApiConfig.Register(config);

                var result = new DefaultContentNegotiator().Negotiate(typeof(WebActivityNamedCount), request, config.Formatters);

                Assert.IsNotNull(result, $"Nothing could answer {accept}.");
                Assert.IsInstanceOfType(result.Formatter, typeof(JsonMediaTypeFormatter));
                Assert.AreEqual("application/json", result.MediaType.MediaType);
            }
        }

        [TestMethod]
        public async Task AModelSentToACallerAskingForXml_LeavesOutItsServerOnlyMembers()
        {
            var serverOnly = typeof(WebActivityNamedCount).GetProperties()
                .Where(p => p.IsDefined(typeof(JsonIgnoreAttribute), true))
                .Select(p => p.Name)
                .ToList();
            Assert.IsTrue(serverOnly.Count > 0, "The model has no [JsonIgnore] member left to prove anything with.");

            var model = new WebActivityNamedCount { Name = "Contoso intranet", Count = 12, SharePct = 50, People = 3, Key = 42 };
            using (var config = new HttpConfiguration())
            using (var request = Request("application/xml"))
            {
                WebApiConfig.Register(config);
                var result = new DefaultContentNegotiator().Negotiate(typeof(WebActivityNamedCount), request, config.Formatters);

                using (var content = new ObjectContent(typeof(WebActivityNamedCount), model, result.Formatter, result.MediaType))
                {
                    var body = await content.ReadAsStringAsync();

                    StringAssert.Contains(body, "Contoso intranet", "The model was not written at all.");
                    foreach (var name in serverOnly)
                    {
                        Assert.IsFalse(body.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0, $"{name} was sent: {body}");
                    }
                }
            }
        }

        private static HttpRequestMessage Request(string accept)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/api/WebActivity");
            request.Headers.Accept.ParseAdd(accept);
            return request;
        }
    }
}
