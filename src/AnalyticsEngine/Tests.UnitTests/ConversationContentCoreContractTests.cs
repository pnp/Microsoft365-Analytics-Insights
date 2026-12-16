extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.ConversationContent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    /// <summary>
    /// The wire contract of <c>api/ConversationContent</c> on the ASP.NET Core host: the headers and status codes of every
    /// answer the controller writes, of the permission refusals it leaves to the shared helper, and of the refusals the
    /// pipeline makes before the action runs. All data is synthetic.
    /// </summary>
    /// <remarks>
    /// net10: the controller is the Core port of <c>main</c>'s Web API 2 controller (stable build 1867), whose replies
    /// were <c>HttpResponseMessage</c>s built by its <c>Reply</c> helper. <c>ConversationContentApiTests</c> covers what
    /// the answers say; these tests pin what main's helper put on the wire, so a later port cannot quietly drop it:
    /// <list type="bullet">
    ///   <item>every answer the controller writes is JSON with <c>Cache-Control: no-store, no-cache, private</c> and
    ///   <c>Pragma: no-cache</c>, keeps its status code and error code, and a busy database answers 503 with
    ///   <c>Retry-After: 5</c>;</item>
    ///   <item>the permission refusals - <c>[RequirePortalPermission]</c>'s and the read's See PII check - stay
    ///   <c>PortalPermissionDenied</c>'s: a 403 with <c>Cache-Control: no-store, private</c>, JSON for a script and
    ///   plain text for a document navigation;</item>
    ///   <item>the global cross-site defence refuses a read that is not the portal's own script with a bare 403, and a
    ///   caller who is not signed in gets a 401, before the action or the store is reached.</item>
    /// </list>
    /// </remarks>
    [TestClass]
    public class ConversationContentCoreContractTests
    {
        private static readonly DateTime Now = new DateTime(2026, 3, 2, 9, 0, 0, DateTimeKind.Utc);
        private const string Status = "api/ConversationContent/status?from=2026-02-02&to=2026-02-08";
        private const string ReadUrl = "api/ConversationContent/read";
        private static readonly object Investigation = new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" };

        #region Every answer the controller writes

        [TestMethod]
        public async Task Status_EveryAnswer_IsUncachedJson()
        {
            using (var harness = new Harness(ConversationContentApiTests.Viewer(PortalRoles.SeePii)))
            {
                await AssertReply(await harness.Get(Status), HttpStatusCode.OK, code: null);
                Assert.AreEqual(0, harness.Source.StatusCalls, "Not entitled: the store must not be asked.");

                harness.Host.Principal = ConversationContentApiTests.Viewer(PortalRoles.ConversationContent);
                var entitled = await AssertReply(await harness.Get(Status), HttpStatusCode.OK, code: null);
                Assert.IsTrue((bool)entitled["entitled"]);
                CollectionAssert.AreEqual(new[] { "Word" }, entitled["apps"].ToObject<string[]>(),
                    "The app-filter choices must survive the Core JSON response.");

                await AssertReply(await harness.Get("api/ConversationContent/status?from=2026-02-08&to=2026-02-02"),
                    HttpStatusCode.BadRequest, ConversationContentErrors.RangeInvalidCode);

                harness.Source.StatusFailure = new TimeoutException("synthetic timeout");
                await AssertReply(await harness.Get(Status), HttpStatusCode.ServiceUnavailable, ConversationContentErrors.BusyCode);

                harness.Source.StatusFailure = new InvalidOperationException("synthetic failure");
                await AssertReply(await harness.Get(Status), HttpStatusCode.InternalServerError, ConversationContentErrors.FailedCode);
            }
        }

        [TestMethod]
        public async Task Read_APage_IsUncachedJson_WithoutAnAuditId()
        {
            using (var harness = new Harness(ConversationContentApiTests.Viewer(PortalRoles.ConversationContent)))
            {
                var json = await AssertReply(await harness.Post(Investigation), HttpStatusCode.OK, code: null);
                Assert.IsNull((long?)json["auditId"], "Current readers return no new product audit ID.");
                Assert.AreEqual(1, harness.Source.Reads);
            }
        }

        [DataTestMethod]
        [DataRow("threads")]
        [DataRow("thread")]
        public async Task ThreadRoutes_KeepCoreBindingHeadersAndPipelineRefusals(string route)
        {
            var body = JObject.FromObject(new
            {
                reason = "investigation", from = "2026-02-02", to = "2026-02-08",
                conversationId = 7, search = "synthetic",
            }).ToString();
            var url = "api/ConversationContent/" + route;
            using (var harness = new Harness(ConversationContentApiTests.Viewer(PortalRoles.ConversationContent)))
            {
                var accepted = await AssertReply(await harness.Host.Client.SendAsync(harness.ReadRequest(body, url: url)),
                    HttpStatusCode.OK, null, route);
                Assert.IsNull((long?)accepted["auditId"], "Current thread readers return no new product audit ID.");
                Assert.AreEqual(1, harness.Source.Reads);

                await AssertReply(await harness.Host.Client.SendAsync(harness.ReadRequest("{\"reason\":", url: url)),
                    HttpStatusCode.BadRequest, ConversationContentErrors.RequestInvalidCode, route + " malformed body");

                harness.Source.ReadFailure = new TimeoutException("synthetic busy");
                await AssertReply(await harness.Host.Client.SendAsync(harness.ReadRequest(body, url: url)),
                    HttpStatusCode.ServiceUnavailable, ConversationContentErrors.BusyCode, route + " busy");
                var reads = harness.Source.Reads;

                using (var crossSite = await harness.Host.Client.SendAsync(harness.ReadRequest(body, portalScript: false, url: url)))
                {
                    Assert.AreEqual(HttpStatusCode.Forbidden, crossSite.StatusCode);
                    Assert.AreEqual(string.Empty, await crossSite.Content.ReadAsStringAsync());
                }

                harness.Host.Principal = ConversationContentApiTests.Viewer(PortalRoles.SeePii);
                await AssertPermissionRefusal(await harness.Host.Client.SendAsync(harness.ReadRequest(body, url: url)),
                    "conversationContent", PortalRoles.ConversationContent);

                harness.Host.Principal = PortalTestHost.Anonymous();
                using (var anonymous = await harness.Host.Client.SendAsync(harness.ReadRequest(body, url: url)))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
                Assert.AreEqual(reads, harness.Source.Reads, "A pipeline refusal reached the thread store.");
            }
        }

        [TestMethod]
        public async Task Read_EveryRefusal_KeepsItsStatusAndCode_AndIsUncachedJson()
        {
            var viewer = ConversationContentApiTests.Viewer(PortalRoles.ConversationContent);
            var cases = new List<(string Name, IPrincipal Principal, Action<FakeSource> Arrange, Func<Harness, Task<HttpResponseMessage>> Send, HttpStatusCode Status, string Code)>
            {
                ("empty body", viewer, null, h => h.PostRaw(string.Empty),
                    HttpStatusCode.BadRequest, ConversationContentErrors.RequestInvalidCode),
                ("malformed body", viewer, null, h => h.PostRaw("{\"reason\":"),
                    HttpStatusCode.BadRequest, ConversationContentErrors.RequestInvalidCode),
                ("range", viewer, null, h => h.Post(new { reason = "investigation", from = "2026-02-08", to = "2026-02-02" }),
                    HttpStatusCode.BadRequest, ConversationContentErrors.RangeInvalidCode),
                ("cursor", viewer, null, h => h.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08", cursor = "not-a-cursor" }),
                    HttpStatusCode.BadRequest, ConversationContentErrors.CursorInvalidCode),
                ("unknown person", ConversationContentApiTests.Viewer(PortalRoles.ConversationContent, PortalRoles.SeePii), null,
                    h => h.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08", userPrincipalName = "nobody@contoso.com" }),
                    HttpStatusCode.NotFound, ConversationContentErrors.UserNotFoundCode),
                ("not installed", viewer, s => s.Status = new ConversationContentStatus { Installed = false }, h => h.Post(Investigation),
                    HttpStatusCode.PreconditionFailed, ConversationContentErrors.NotInstalledCode),
                ("service role missing", viewer, s => s.Status = new ConversationContentStatus { Installed = true, CallerIsService = false }, h => h.Post(Investigation),
                    HttpStatusCode.PreconditionFailed, ConversationContentErrors.ServiceRoleMissingCode),
                ("failure", viewer, s => s.ReadFailure = new InvalidOperationException("synthetic failure naming person1@contoso.com"), h => h.Post(Investigation),
                    HttpStatusCode.InternalServerError, ConversationContentErrors.FailedCode),
                ("busy", viewer, s => s.ReadFailure = new TimeoutException("synthetic timeout"), h => h.Post(Investigation),
                    HttpStatusCode.ServiceUnavailable, ConversationContentErrors.BusyCode),
            };

            foreach (var c in cases)
            using (var harness = new Harness(c.Principal))
            {
                c.Arrange?.Invoke(harness.Source);
                var json = await AssertReply(await c.Send(harness), c.Status, c.Code, c.Name);
                Assert.IsFalse(json.ToString().Contains("person1@contoso.com"), c.Name + ": a failure's message was echoed.");
            }
        }

        [DataTestMethod]
        [DataRow("no audit context")]
        [DataRow("legacy oversized context")]
        [DataRow("authenticated unnamed viewer")]
        public async Task Read_LegacyAuditContextIsNotRequired_AndNoAuditIdIsReturned(string scenario)
        {
            var principal = scenario == "authenticated unnamed viewer"
                ? PortalTestHost.SignedIn(PortalRoles.ConversationContent)
                : ConversationContentApiTests.Viewer(PortalRoles.ConversationContent);
            var body = JObject.FromObject(new { from = "2026-02-02", to = "2026-02-08" });
            if (scenario == "legacy oversized context")
            {
                body["reason"] = new string('R', 1001);
                body["caseReference"] = new string('C', 101);
            }

            using (var harness = new Harness(principal))
            {
                var json = await AssertReply(await harness.PostRaw(body.ToString()), HttpStatusCode.OK, null, scenario);
                Assert.IsNull((long?)json["auditId"], scenario);
                Assert.AreEqual(1, harness.Source.Reads, scenario);
            }
        }

        [TestMethod]
        public async Task EveryAnswer_IsJson_WhateverTheCallerAccepts()
        {
            using (var harness = new Harness(ConversationContentApiTests.Viewer(PortalRoles.ConversationContent)))
            {
                foreach (var accept in new[] { "application/xml", "text/xml", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8" })
                {
                    var get = new HttpRequestMessage(HttpMethod.Get, Status);
                    get.Headers.TryAddWithoutValidation("Accept", accept);
                    await AssertReply(await harness.Host.Client.SendAsync(get), HttpStatusCode.OK, null, "status, " + accept);

                    var refused = harness.ReadRequest(JObject.FromObject(new { from = "2026-02-08", to = "2026-02-02" }).ToString());
                    refused.Headers.TryAddWithoutValidation("Accept", accept);
                    await AssertReply(await harness.Host.Client.SendAsync(refused), HttpStatusCode.BadRequest,
                        ConversationContentErrors.RangeInvalidCode, "refused read, " + accept);
                }
            }
        }

        #endregion

        #region Permission refusals stay the shared helper's

        [TestMethod]
        public async Task Read_WithoutTheRole_IsThePermissionRefusal_NotTheControllersReply()
        {
            using (var harness = new Harness(ConversationContentApiTests.Viewer(PortalRoles.SeePii, PortalRoles.Administration)))
            {
                await AssertPermissionRefusal(await harness.Post(Investigation), "conversationContent", PortalRoles.ConversationContent);

                var navigation = harness.ReadRequest(JObject.FromObject(Investigation).ToString());
                navigation.Headers.Add("Sec-Fetch-Mode", "navigate");
                await AssertPlainTextPermissionRefusal(await harness.Host.Client.SendAsync(navigation),
                    PortalPermissionDeniedModel.ConversationContentMessage);

                Assert.AreEqual(0, harness.Source.Reads);
                Assert.AreEqual(0, harness.Source.StatusCalls);
            }
        }

        [TestMethod]
        public async Task Read_NamingAPersonWithoutSeePii_IsThePermissionRefusal_NotTheControllersReply()
        {
            var namingAPerson = new { reason = "investigation", from = "2026-02-02", to = "2026-02-08", userPrincipalName = "person1@contoso.com" };
            using (var harness = new Harness(ConversationContentApiTests.Viewer(PortalRoles.ConversationContent)))
            {
                await AssertPermissionRefusal(await harness.Post(namingAPerson), "seePii", PortalRoles.SeePii);

                var navigation = harness.ReadRequest(JObject.FromObject(namingAPerson).ToString());
                navigation.Headers.Add("Sec-Fetch-Dest", "document");
                await AssertPlainTextPermissionRefusal(await harness.Host.Client.SendAsync(navigation),
                    PortalPermissionDeniedModel.SeePiiMessage);

                Assert.AreEqual(0, harness.Source.Reads);
                Assert.AreEqual(0, harness.Source.UserLookups, "A reader without See PII must not learn whether the person exists.");
            }
        }

        #endregion

        #region Refusals before the action runs

        [TestMethod]
        public async Task Read_FromAnotherSite_IsRefusedBeforeTheAction()
        {
            using (var harness = new Harness(ConversationContentApiTests.Viewer(PortalRoles.ConversationContent, PortalRoles.SeePii)))
            {
                // A form post or a no-cors fetch from another site cannot add the portal's header.
                using (var response = await harness.Host.Client.SendAsync(harness.ReadRequest(JObject.FromObject(Investigation).ToString(), portalScript: false)))
                {
                    Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
                    Assert.AreEqual(string.Empty, await response.Content.ReadAsStringAsync(), "A bare 403, from the filter, not the action.");
                }

                // A browser says where a request came from, and a page cannot change it.
                foreach (var site in new[] { "cross-site", "same-site", "none" })
                {
                    var request = harness.ReadRequest(JObject.FromObject(Investigation).ToString());
                    request.Headers.Add("Sec-Fetch-Site", site);
                    using (var response = await harness.Host.Client.SendAsync(request))
                        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, "A read from Sec-Fetch-Site '" + site + "' ran.");
                }

                Assert.AreEqual(0, harness.Source.Reads, "The store was read for a cross-site request.");
                Assert.AreEqual(0, harness.Source.StatusCalls);

                // The portal's own script, from its own origin, is let through.
                var own = harness.ReadRequest(JObject.FromObject(Investigation).ToString());
                own.Headers.Add("Sec-Fetch-Site", "same-origin");
                await AssertReply(await harness.Host.Client.SendAsync(own), HttpStatusCode.OK, null, "same-origin read");
                Assert.AreEqual(1, harness.Source.Reads);
            }
        }

        [TestMethod]
        public async Task EveryRefusalBeforeTheAction_StillDenies()
        {
            // Not signed in: the authorization middleware answers before any filter.
            using (var harness = new Harness(PortalTestHost.Anonymous()))
            {
                using (var response = await harness.Post(Investigation))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
                using (var response = await harness.Host.Client.SendAsync(harness.ReadRequest(JObject.FromObject(Investigation).ToString(), portalScript: false)))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
                using (var response = await harness.Get(Status))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
                Assert.AreEqual(0, harness.Source.StatusCalls + harness.Source.Reads);
            }

            // Signed in without the role, and cross-site: whichever refusal comes first, it is a refusal.
            using (var harness = new Harness(ConversationContentApiTests.Viewer(PortalRoles.SeePii)))
            {
                using (var response = await harness.Host.Client.SendAsync(harness.ReadRequest(JObject.FromObject(Investigation).ToString(), portalScript: false)))
                    Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.AreEqual(0, harness.Source.StatusCalls + harness.Source.Reads);
            }
        }

        #endregion

        #region Assertions

        /// <summary>An answer the controller's own <c>Reply</c> wrote: JSON, never stored, and its code.</summary>
        private static async Task<JObject> AssertReply(HttpResponseMessage response, HttpStatusCode status, string code, string because = null)
        {
            using (response)
            {
                var body = await response.Content.ReadAsStringAsync();
                var context = (because == null ? string.Empty : because + ": ") + (int)response.StatusCode + " " + body;

                Assert.AreEqual(status, response.StatusCode, context);
                Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType, context);
                var cache = response.Headers.CacheControl;
                Assert.IsNotNull(cache, context + ": no Cache-Control.");
                Assert.IsTrue(cache.NoStore && cache.NoCache && cache.Private, context + ": Cache-Control is '" + cache + "'.");
                CollectionAssert.AreEqual(new[] { "no-cache" }, response.Headers.Pragma.Select(p => p.ToString()).ToArray(), context);
                CollectionAssert.AreEqual(new[] { "no-store", "no-cache", "private" },
                    response.Headers.GetValues("Cache-Control").SelectMany(v => v.Split(',')).Select(v => v.Trim()).ToArray(), context);

                if (status == HttpStatusCode.ServiceUnavailable)
                {
                    Assert.AreEqual(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta, context + ": a busy database must say when to retry.");
                }
                else
                {
                    Assert.IsNull(response.Headers.RetryAfter, context + ": only a busy database says when to retry.");
                }

                var json = JObject.Parse(body);
                if (code != null)
                {
                    Assert.AreEqual(code, (string)json["code"], context);
                    Assert.IsFalse(string.IsNullOrWhiteSpace((string)json["message"]), context + ": no English fallback.");
                }

                return json;
            }
        }

        /// <summary>A permission refusal for a script: the shared helper's JSON 403, with its headers and not the controller's.</summary>
        private static async Task AssertPermissionRefusal(HttpResponseMessage response, string permission, string role)
        {
            using (response)
            {
                var body = await response.Content.ReadAsStringAsync();

                Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, body);
                Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType, body);
                var json = JObject.Parse(body);
                Assert.AreEqual(PortalPermissionDeniedModel.ErrorCode, (string)json["code"], body);
                Assert.AreEqual(permission, (string)json["permission"], body);
                Assert.AreEqual(role, (string)json["role"], body);
                AssertPermissionHeaders(response, body);
            }
        }

        /// <summary>A permission refusal for a document navigation: the English sentence, which the person who clicked can read.</summary>
        private static async Task AssertPlainTextPermissionRefusal(HttpResponseMessage response, string message)
        {
            using (response)
            {
                var body = await response.Content.ReadAsStringAsync();

                Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, body);
                Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType, body);
                Assert.AreEqual(message, body);
                AssertPermissionHeaders(response, body);
            }
        }

        private static void AssertPermissionHeaders(HttpResponseMessage response, string body)
        {
            var cache = response.Headers.CacheControl;
            Assert.IsNotNull(cache, body);
            Assert.IsTrue(cache.NoStore && cache.Private, "Cache-Control is '" + cache + "'.");
            Assert.IsFalse(cache.NoCache, "The permission refusal is the shared helper's, not the controller's: '" + cache + "'.");
            Assert.AreEqual(0, response.Headers.Pragma.Count, "The permission refusal carries no Pragma.");
            Assert.IsNull(response.Headers.RetryAfter);
        }

        #endregion

        #region Harness

        private sealed class Harness : IDisposable
        {
            internal Harness(IPrincipal viewer)
            {
                Host = new PortalTestHost(
                    new[] { typeof(ConversationContentAPIController) },
                    viewer,
                    PortalAccessPolicy.Enforcing,
                    _ => new ConversationContentAPIController(() => Source, () => Now, (ex, context) => { }),
                    crossSiteDefence: true);
            }

            internal FakeSource Source { get; } = new FakeSource();

            internal PortalTestHost Host { get; }

            internal Task<HttpResponseMessage> Get(string url) => Host.Client.GetAsync(url);

            internal Task<HttpResponseMessage> Post(object body) => PostRaw(JObject.FromObject(body).ToString());

            internal Task<HttpResponseMessage> PostRaw(string body) => Host.Client.SendAsync(ReadRequest(body));

            /// <summary>A read as the portal's scripts send it, or, with <paramref name="portalScript"/> false, as another site's form would.</summary>
            internal HttpRequestMessage ReadRequest(string body, bool portalScript = true, string url = ReadUrl)
            {
                var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                if (portalScript) request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                return request;
            }

            public void Dispose() => Host.Dispose();
        }

        private sealed class FakeSource : IConversationContentSource
        {
            internal ConversationContentStatus Status { get; set; } = new ConversationContentStatus
            {
                Installed = true,
                StateRecorded = true,
                CallerIsService = true,
                FullCaptureEnabled = true,
                FullCaptureSinceUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                SummariesEnabled = true,
                SummariesSinceUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                RetentionDays = 30,
                RetainedFromUtc = Now.AddDays(-30),
                LastCycleUtc = Now.AddHours(-1),
                CoveredFromUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                PeriodBodyGapItems = 0,
                PeriodSummaryGapItems = 0,
            };

            internal Exception StatusFailure { get; set; }
            internal Exception ReadFailure { get; set; }
            internal int Reads { get; private set; }
            internal int StatusCalls { get; private set; }
            internal int UserLookups { get; private set; }

            public Task<ConversationContentStatus> GetStatusAsync(DateTime? fromUtc, DateTime? toUtc, int? userId, CancellationToken cancellationToken)
            {
                StatusCalls++;
                if (StatusFailure != null) throw StatusFailure;
                return Task.FromResult(Status);
            }

            public Task<ConversationReadResult> ReadAsync(ConversationReadRequest request, CancellationToken cancellationToken)
            {
                Reads++;
                if (ReadFailure != null) throw ReadFailure;
                return Task.FromResult(new ConversationReadResult { AuditId = null, Rows = new List<ConversationContentRow>() });
            }

            public Task<ConversationThreadListResult> ListThreadsAsync(ConversationThreadListRequest request, CancellationToken cancellationToken)
            {
                Reads++;
                if (ReadFailure != null) throw ReadFailure;
                return Task.FromResult(new ConversationThreadListResult { AuditId = null });
            }

            public Task<ConversationThreadReadResult> ReadThreadAsync(ConversationThreadReadRequest request, CancellationToken cancellationToken)
            {
                Reads++;
                if (ReadFailure != null) throw ReadFailure;
                return Task.FromResult(new ConversationThreadReadResult { AuditId = null, ThreadStartedUtc = Now.AddDays(-2) });
            }

            public Task<IReadOnlyList<string>> AppsAsync(CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyList<string>>(new[] { "Word" });

            public Task<int?> FindUserIdAsync(string userPrincipalName, CancellationToken cancellationToken)
            {
                UserLookups++;
                return Task.FromResult(string.Equals(userPrincipalName, "person1@contoso.com", StringComparison.OrdinalIgnoreCase) ? 7 : (int?)null);
            }

            public Task<IReadOnlyDictionary<int, string>> UserPrincipalNamesAsync(IReadOnlyCollection<int> userIds, CancellationToken cancellationToken)
            {
                IReadOnlyDictionary<int, string> names = new Dictionary<int, string>();
                return Task.FromResult(names);
            }
        }

        #endregion
    }
}
