using Common.Entities;
using Common.Entities.Config;
using Common.Entities.PromptCategories;
using Common.Entities.State;
using DataUtils;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using UnitTests.FakeLoaderClasses;
using WebJob.Office365ActivityImporter.Engine.Graph;
using WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory;

namespace Tests.UnitTests
{
    /// <summary>
    /// Copilot interaction history pages its own reads, all-or-nothing, because a partial read that looks complete
    /// advances the user's watermark past interactions it never saw. A 200 page without its <c>value</c> collection is
    /// such a partial read: its interactions are unknown, not absent.
    /// </summary>
    [TestClass]
    public class GraphAiInteractionPageValueTests
    {
        private const string PromptText = "synthetic prompt text";
        private static readonly DateTime WindowEndUtc = new DateTime(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc);

        private static readonly Common.Entities.User PilotUser = new Common.Entities.User
        {
            AzureAdId = "00000000-0000-0000-0000-000000000001",
            UserPrincipalName = "pilot@contoso.com",
        };

        [TestMethod]
        public async Task APageWithoutItsValueCollection_FailsTheWholeUser_AndReturnsNoInteractions()
        {
            var handler = new ScriptedHandler(PageOne(), "{\"@odata.nextLink\":null}");

            var result = await Load(handler);

            Assert.AreEqual("Graph returned page 2 without its 'value' collection.", result.Error);
            Assert.IsFalse(result.IsCompleteSuccess, "The importer leaves the watermark alone for a failed user, so nothing is committed.");
            Assert.AreEqual(0, result.Interactions.Count, "Page 1's interactions are not returned either: the read is all-or-nothing.");
            Assert.AreEqual(2, handler.Requests);
        }

        [TestMethod]
        public async Task ValueNull_IsAFailedPageToo_AndTheErrorCarriesNoPromptText()
        {
            var handler = new ScriptedHandler(PageOne(), "{\"value\":null}");

            var result = await Load(handler);

            Assert.AreEqual("Graph returned page 2 without its 'value' collection.", result.Error);
            Assert.IsFalse(result.Error.Contains(PromptText) || result.Error.Contains("graph.microsoft.com"),
                "The error is persisted to last_error and logged: no body, no URL.");
            Assert.AreEqual(0, result.Interactions.Count);
        }

        [TestMethod]
        public async Task NormalPages_AreStillReadInFull()
        {
            var handler = new ScriptedHandler(PageOne(), "{\"@odata.nextLink\":null,\"value\":[" + Interaction("2") + "]}");

            var result = await Load(handler);

            Assert.IsTrue(result.IsCompleteSuccess);
            Assert.AreEqual(2, result.Interactions.Count);
        }

        [DataTestMethod]
        [DataRow("ordered", true, false)]
        [DataRow("older", true, true)]
        [DataRow("undated", true, true)]
        [DataRow("older", false, false)]
        public async Task APageCappedWindow_CanOnlyResumeFromDatedInteractionsInOrder(string secondPage, bool hasMore, bool failed)
        {
            var handler = CappedWindow(secondPage, hasMore);
            var result = await Load(handler);

            Assert.AreEqual(GraphAiInteractionSourceLoader.MaxPagesPerUser, handler.Requests);
            Assert.AreEqual(hasMore && !failed, result.Truncated);
            Assert.AreEqual(!hasMore, result.IsCompleteSuccess);
            Assert.AreEqual(failed ? 0 : handler.Requests, result.Interactions.Count,
                "A failed window returns no partial interactions; a complete window does not depend on ordering.");
            if (failed)
            {
                Assert.AreEqual(UnorderedWindowError, result.Error);
                Assert.IsFalse(result.Error.Contains(PromptText) || result.Error.Contains("graph.microsoft.com"));
            }
        }

        [DataTestMethod]
        [DataRow(2)]
        [DataRow(GraphAiInteractionSourceLoader.MaxPagesPerUser)]
        public async Task ARepeatedContinuation_FailsTheWholeWindowBeforeResendingOrResuming(int lastUniquePage)
        {
            var handler = CappedWindow("ordered", hasMore: true, loopAfterPage: lastUniquePage);
            var result = await Load(handler);

            Assert.AreEqual(lastUniquePage, handler.Requests, "Do not send a request to a page already read.");
            Assert.AreEqual(RepeatedLinkError(lastUniquePage + 1), result.Error);
            Assert.IsFalse(result.Truncated, "Even a timestamp-ordered prefix cannot resume when its paging loops.");
            Assert.AreEqual(0, result.Interactions.Count);
        }

        [DataTestMethod]
        [DataRow(false, "missing value")]
        [DataRow(true, "missing value")]
        [DataRow(true, "out of order")]
        [DataRow(true, "paging loop")]
        public async Task Import_AnIncompleteWindow_PreservesTheWatermark_AndFailsTheRunOnlyIfAllReadsFailed(
            bool withSuccessfulUser, string failure)
        {
            var connection = System.Configuration.ConfigurationManager.ConnectionStrings["SPOInsightsEntities"]?.ConnectionString;
            if (connection == null || new SqlConnectionStringBuilder(connection).DataSource.IndexOf("(localdb)", StringComparison.OrdinalIgnoreCase) < 0)
                Assert.Inconclusive("An isolated synthetic LocalDB test database is required.");

            var upn = "interaction-page-value-" + Guid.NewGuid().ToString("N") + "@contoso.com";
            var successfulUpn = "interaction-page-success-" + Guid.NewGuid().ToString("N") + "@contoso.com";
            var userId = 0;
            var successfulUserId = 0;
            var runId = 0;
            try
            {
                var pilot = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { upn };
                using (var db = new AnalyticsEntitiesContext())
                {
                    var user = new Common.Entities.User { UserPrincipalName = upn, AccountEnabled = true };
                    db.users.Add(user);
                    var successfulUser = new Common.Entities.User { UserPrincipalName = successfulUpn, AccountEnabled = true };
                    if (withSuccessfulUser)
                    {
                        db.users.Add(successfulUser);
                        pilot.Add(successfulUpn);
                    }
                    await db.SaveChangesAsync();
                    userId = user.ID;
                    successfulUserId = successfulUser.ID;
                }

                var expectedRequests = GraphAiInteractionSourceLoader.MaxPagesPerUser;
                ScriptedHandler handler;
                string expectedError;
                switch (failure)
                {
                    case "out of order":
                        handler = CappedWindow("older", hasMore: true);
                        expectedError = UnorderedWindowError;
                        break;
                    case "paging loop":
                        handler = CappedWindow("ordered", hasMore: true, loopAfterPage: expectedRequests);
                        expectedError = RepeatedLinkError(expectedRequests + 1);
                        break;
                    default:
                        handler = new ScriptedHandler(PageOne(), "{\"@odata.nextLink\":null}");
                        expectedError = "Graph returned page 2 without its 'value' collection.";
                        expectedRequests = 2;
                        break;
                }
                var importer = new CopilotInteractionHistoryImporter(AnalyticsLogger.ConsoleOnlyTracer(),
                    new AppConfig { CopilotInteractionHistoryMaxUsersPerCycle = pilot.Count },
                    new ReadAccessGranted(NewLoader(handler), successfulUpn), NullInteractionCognitiveEnricher.Instance,
                    new Pilot(pilot), new UserGroupsFilterModel("Contoso synthetic pilot"),
                    clock: new FixedClock(WindowEndUtc),
                    promptClassifier: new PromptCategoryClassifier(PromptCategoryConfiguration.Defaults(), null),
                    promptRunStore: new PromptCategoryRunStore(new InMemoryKeyValueStore()));

                var run = await importer.ImportAsync();
                runId = run.ID;

                Assert.AreEqual(expectedRequests, handler.Requests);
                using (var db = new AnalyticsEntitiesContext())
                {
                    var watermark = await db.CopilotInteractionUserWatermarks.SingleAsync(w => w.UserId == userId);
                    Assert.IsNull(watermark.LastInteractionUtc, "The watermark must not move past interactions that were never read.");
                    Assert.AreEqual(expectedError, watermark.LastError);
                    Assert.AreEqual(0, await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.copilot_interactions WHERE user_id=@id",
                        new SqlParameter("@id", userId)).SingleAsync(), "Page 1's interaction must not be saved either.");
                    if (withSuccessfulUser)
                    {
                        var successfulWatermark = await db.CopilotInteractionUserWatermarks.SingleAsync(w => w.UserId == successfulUserId);
                        Assert.IsNotNull(successfulWatermark.LastInteractionUtc, "A complete, empty read still advances its user watermark.");
                    }
                    var savedRun = await db.CopilotInteractionImportLogs.SingleAsync(r => r.ID == runId);
                    Assert.AreEqual(run.Error, savedRun.Error, "The run outcome must be persisted as well as returned to the cadence gate.");
                }
                Assert.AreEqual(pilot.Count, run.UsersScanned);
                Assert.AreEqual(1, run.UsersFailed);
                Assert.AreEqual(0, run.InteractionsSaved);
                if (withSuccessfulUser)
                    Assert.IsNull(run.Error, "A partial success keeps the usual cadence.");
                else
                    StringAssert.Contains(run.Error ?? "", "failed for every user attempted");
            }
            finally
            {
                if (userId > 0)
                    using (var db = new AnalyticsEntitiesContext())
                    {
                        await db.Database.ExecuteSqlCommandAsync(
                            @"DELETE dbo.copilot_interactions WHERE user_id IN (@id, @successfulId);
                              DELETE dbo.copilot_interaction_sessions WHERE user_id IN (@id, @successfulId);
                              DELETE dbo.copilot_interaction_user_watermarks WHERE user_id IN (@id, @successfulId);
                              DELETE dbo.users WHERE id IN (@id, @successfulId);",
                            new SqlParameter("@id", userId), new SqlParameter("@successfulId", successfulUserId));
                        if (runId > 0)
                            await db.Database.ExecuteSqlCommandAsync("DELETE dbo.copilot_interaction_import_log WHERE id=@id", new SqlParameter("@id", runId));
                    }
            }
        }

        private static GraphAiInteractionSourceLoader NewLoader(ScriptedHandler handler)
            => new GraphAiInteractionSourceLoader(new ManualGraphCallClient(handler, NullLogger.Instance), null, NullLogger.Instance);

        private static Task<AiInteractionLoadResult> Load(ScriptedHandler handler)
            => NewLoader(handler).LoadInteractionsForUserAsync(PilotUser, WindowEndUtc.AddDays(-1), WindowEndUtc);

        private static string PageOne()
            => "{\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/copilot/users/00000000-0000-0000-0000-000000000001/interactionHistory/getAllEnterpriseInteractions?$skiptoken=page-2\"," +
               "\"value\":[" + Interaction("1") + "]}";

        private const string UnorderedWindowError = "Graph returned undated or out-of-order interactions in a page-capped window; cannot safely resume.";

        private static string RepeatedLinkError(int page)
            => $"Graph linked page {page} of the interaction-history window back to a page it had already returned.";

        private static ScriptedHandler CappedWindow(string secondPage, bool hasMore, int? loopAfterPage = null)
            => new ScriptedHandler(Enumerable.Range(1, GraphAiInteractionSourceLoader.MaxPagesPerUser).Select(page =>
            {
                var repeats = loopAfterPage.HasValue && page >= loopAfterPage.Value;
                var next = page < GraphAiInteractionSourceLoader.MaxPagesPerUser || hasMore
                    ? "\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/copilot/users/00000000-0000-0000-0000-000000000001/interactionHistory/getAllEnterpriseInteractions?$skiptoken=page-" + (repeats ? 2 : page + 1) + "\","
                    : "";
                var timestamp = page != 2 ? "2026-10-01T10:00:00Z" :
                    secondPage == "older" ? "2026-10-01T09:00:00Z" : secondPage == "undated" ? null : "2026-10-01T10:00:00Z";
                var interactionPage = loopAfterPage == 2 && repeats ? 2 : page;
                return "{" + next + "\"value\":[" + Interaction(interactionPage.ToString(), timestamp) + "]}";
            }).ToArray());

        private static string Interaction(string id, string timestamp = "2026-10-01T10:00:00Z")
            => "{\"id\":\"" + id + "\",\"sessionId\":\"session-1\",\"requestId\":\"request-" + id + "\",\"interactionType\":\"userPrompt\"," +
               "\"createdDateTime\":" + (timestamp == null ? "null" : "\"" + timestamp + "\"") +
               ",\"body\":{\"contentType\":\"text\",\"content\":\"" + PromptText + "\"}}";

        /// <summary>The real loader, minus the token-based permission probe this test has no token for.</summary>
        private sealed class ReadAccessGranted : IAiInteractionSourceLoader
        {
            private readonly IAiInteractionSourceLoader _inner;
            private readonly string _successfulUpn;

            public ReadAccessGranted(IAiInteractionSourceLoader inner, string successfulUpn)
            {
                _inner = inner;
                _successfulUpn = successfulUpn;
            }

            public Task<bool> HasInteractionReadAccessAsync() => Task.FromResult(true);

            public Task<AiInteractionLoadResult> LoadInteractionsForUserAsync(Common.Entities.User user, DateTime fromUtc, DateTime toUtc)
                => user.UserPrincipalName == _successfulUpn
                    ? Task.FromResult(new AiInteractionLoadResult())
                    : _inner.LoadInteractionsForUserAsync(user, fromUtc, toUtc);
        }

        private sealed class Pilot : IPilotGroupMemberResolver
        {
            private readonly HashSet<string> _upns;

            public Pilot(HashSet<string> upns)
            {
                _upns = upns;
            }

            public Task<PilotGroupResolution> GetMemberUpnsAsync(UserGroupsFilterModel filter)
                => Task.FromResult(new PilotGroupResolution(_upns));
        }

        /// <summary>Answers each request with the next scripted 200 body, and counts the requests.</summary>
        private sealed class ScriptedHandler : HttpMessageHandler
        {
            private readonly Queue<string> _bodies;

            public ScriptedHandler(params string[] bodies)
            {
                _bodies = new Queue<string>(bodies);
            }

            public int Requests { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests++;
                if (_bodies.Count == 0)
                {
                    return Task.FromException<HttpResponseMessage>(new InvalidOperationException("Unscripted request."));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_bodies.Dequeue()),
                    RequestMessage = request,
                });
            }
        }
    }
}
