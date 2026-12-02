using Common.Entities.Models;
using Common.Entities.State;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Graph.Models;
using Microsoft.Graph.Models.ODataErrors;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Graph;
using WebJob.Office365ActivityImporter.Engine.Graph.Teams;
using StubGraphHandler = Tests.UnitTests.TeamsCrawlTests.StubGraphHandler;

namespace Tests.UnitTests
{
    /// <summary>
    /// Real Graph SDK/deserialiser/PageIterator over synthetic HTTP, not a fake page reader.
    /// A service-issued empty-channel continuation can reject its own token. Recovery must prove
    /// an empty collection, retain all possible new messages and return only a real delta checkpoint.
    /// </summary>
    [TestClass]
    public class TeamsEmptyChannelDeltaTests
    {
        private const string Team = "team-1";
        private const string ChannelId = "channel-1";
        private const string DeltaUrl = "https://graph.microsoft.com/v1.0/teams/team-1/channels/channel-1/messages/delta";
        private const string RejectionMessage = "Parameter 'DeltaToken' not supported for this request.";
        private const string Rejection = "{\"error\":{\"code\":\"BadRequest\",\"message\":\"" + RejectionMessage + "\"}}";
        private const string EpochFilter = "$filter=lastModifiedDateTime gt 1970-01-01T00:00:00Z";
        private const string EncodedToken = "synthetic%2Bcheckpoint%3D%3D";

        private static ChannelWithReactions Channel() => new ChannelWithReactions
        {
            Id = ChannelId,
            DisplayName = "Contoso",
            MembershipType = ChannelMembershipType.Standard
        };

        private static string Page(string messages = "[]", string next = null, string token = null)
            => "{\"value\":" + messages
                + (next == null ? "" : ",\"@odata.nextLink\":\"" + DeltaUrl + "?$skiptoken=" + next + "\"")
                + (token == null ? "" : ",\"@odata.deltaLink\":\"" + DeltaUrl + "?$deltatoken=" + token + "\"")
                + "}";

        private static string Message(string id, string created = "2026-01-20T12:00:00Z")
            => "{\"id\":\"" + id + "\",\"createdDateTime\":\"" + created
                + "\",\"reactions\":[],\"body\":{\"contentType\":\"text\",\"content\":\"Contoso synthetic message\"}}";

        private static string Query(HttpRequestMessage request) => Uri.UnescapeDataString(request.RequestUri.Query);
        private static HttpResponseMessage Ok(string json) => StubGraphHandler.Response(HttpStatusCode.OK, json);
        private static HttpResponseMessage Broken() => StubGraphHandler.Response(HttpStatusCode.BadRequest, Rejection);

        private static StubGraphHandler BrokenBootstrap(string confirmation = "{\"value\":[]}",
            Func<HttpRequestMessage, HttpResponseMessage> fallback = null, string initialMessages = "[]")
            => new StubGraphHandler()
                .Route("/messages/delta", request =>
                {
                    var query = Query(request);
                    if (query.Contains("$filter="))
                    {
                        Assert.IsTrue(query.Contains(EpochFilter), "The fixed epoch is not a recent-date cutoff.");
                        return fallback == null ? Ok(Page(token: EncodedToken)) : fallback(request);
                    }
                    return query.Contains("$skiptoken=") ? Broken() : Ok(Page(initialMessages, next: "unfiltered"));
                })
                .Route("/messages", request =>
                {
                    Assert.AreEqual("?$top=1", Query(request), "One root suffices to disprove an empty channel.");
                    return Ok(confirmation);
                })
                .Json("/replies", "{\"value\":[]}");

        private static ChannelMessagesLoader Loader(StubGraphHandler handler, ITeamChannelDeltaTokenStore store)
            => new ChannelMessagesLoader(StubGraphHandler.Client(handler), store, NullLogger.Instance);

        private static async Task AssertOriginalFailure(StubGraphHandler handler)
        {
            var store = new InMemoryTeamChannelDeltaTokenStore();
            var error = await Assert.ThrowsExceptionAsync<ODataError>(() =>
                Loader(handler, store).LoadTeamMessagesAndReplies(Channel(), Team));
            Assert.AreEqual(400, error.ResponseStatusCode);
            Assert.AreEqual("BadRequest", error.Error?.Code);
            Assert.AreEqual(RejectionMessage, error.Error?.Message,
                "Optional recovery failures must not replace the original channel error with an auth-revocation verdict.");
            Assert.IsNull(await store.GetDeltaToken(Team, ChannelId));
        }

        [TestMethod]
        public async Task EmptyBootstrap_MapsPageTwoError_ConfirmsEmpty_PagesRaceMessages_CommitsAfterSql_AndResumes()
        {
            var confirmedEmpty = false;
            var handler = BrokenBootstrap(fallback: request =>
            {
                Assert.IsTrue(confirmedEmpty);
                return Ok(Page("[" + Message("arrived-after-confirmation") + "]", next: "filtered"));
            });
            handler.Route("/messages", request =>
            {
                Assert.AreEqual("?$top=1", Query(request));
                confirmedEmpty = true;
                return Ok("{\"value\":[]}");
            });
            handler.Route("/messages/delta", request =>
            {
                var query = Query(request);
                if (query.Contains("$deltatoken="))
                {
                    Assert.AreEqual("?$deltatoken=" + EncodedToken, request.RequestUri.Query,
                        "Keep the literal Graph token encoding and the existing checkpoint format.");
                    return Ok(Page(token: "synthetic-resumed"));
                }
                if (query.Contains("$filter="))
                {
                    Assert.IsTrue(confirmedEmpty);
                    Assert.IsTrue(query.Contains(EpochFilter));
                    return Ok(Page("[" + Message("arrived-after-confirmation") + "]", next: "filtered"));
                }
                if (query.Contains("$skiptoken=filtered"))
                    return Ok(Page("[" + Message("second-page") + "]", token: EncodedToken));
                return query.Contains("$skiptoken=") ? Broken() : Ok(Page(next: "unfiltered"));
            });
            var store = new InMemoryTeamChannelDeltaTokenStore();
            var channel = Channel();

            var pending = await Loader(handler, store).LoadTeamMessagesAndReplies(channel, Team);

            CollectionAssert.AreEquivalent(new[] { "arrived-after-confirmation", "second-page" }, channel.Messages.Select(m => m.Id).ToArray());
            Assert.AreEqual(EncodedToken, pending?.Token);
            Assert.IsNull(await store.GetDeltaToken(Team, ChannelId), "A successful read is not a successful SQL save.");
            Assert.AreEqual(1, handler.Requests.Count(u => u.AbsolutePath.EndsWith("/messages")));
            Assert.AreEqual(1, handler.Requests.Count(u => Uri.UnescapeDataString(u.Query).Contains("$filter=")));
            Assert.IsTrue(handler.Requests.Any(u => u.Query == "?$skiptoken=filtered"), "Follow the nextLink opaquely; do not re-add the filter.");

            await TeamChannelDeltaTokenCommitter.CommitPendingTokens(store, Team,
                new[] { new TeamChannelDeltaTokenCommit(ChannelId, pending) });
            var requestsBeforeResume = handler.Requests.Count;
            var resumed = await Loader(handler, store).LoadTeamMessagesAndReplies(Channel(), Team);
            Assert.AreEqual("synthetic-resumed", resumed?.Token);
            Assert.AreEqual(requestsBeforeResume + 1, handler.Requests.Count, "A stored checkpoint needs no empty-list probe.");
        }

        [TestMethod]
        public async Task EmptyBootstrap_RejectedCheckpointFullRead_KeepsOldCountingWatermarkUntilSqlCommit()
        {
            var watermark = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
            var store = new InMemoryTeamChannelDeltaTokenStore();
            await store.SetDeltaToken(Team, ChannelId, new TeamChannelDeltaTokenInfo { Token = "synthetic-old", LastUpdated = watermark });
            var handler = BrokenBootstrap();
            handler.Route("/messages/delta", request =>
            {
                var query = Query(request);
                if (query.Contains("$deltatoken="))
                    return StubGraphHandler.Response(HttpStatusCode.Gone, StubGraphHandler.Error("syncStateNotFound"));
                if (query.Contains("$filter="))
                    return Ok(Page("[" + Message("old-root", "2026-01-01T12:00:00Z") + "," + Message("new-root") + "]", token: EncodedToken));
                return query.Contains("$skiptoken=") ? Broken() : Ok(Page(next: "unfiltered"));
            });
            handler.Json("/old-root/replies", Page("[" + Message("old-reply", "2026-01-01T12:00:00Z") + "," + Message("new-reply") + "]"));
            var channel = Channel();

            var pending = await Loader(handler, store).LoadTeamMessagesAndReplies(channel, Team);

            Assert.IsTrue(channel.DeltaTokenWasReset);
            CollectionAssert.AreEquivalent(new[] { "new-root", "new-reply" }, channel.Messages.Select(m => m.Id).ToArray(),
                "A reset/bootstrap must not re-count history or re-send old text for analysis.");
            var unchanged = await store.GetDeltaToken(Team, ChannelId);
            Assert.AreEqual("synthetic-old", unchanged.Token, "If SQL fails, no new checkpoint is committed.");
            Assert.AreEqual(watermark, unchanged.LastUpdated);
            await TeamChannelDeltaTokenCommitter.CommitPendingTokens(store, Team,
                new[] { new TeamChannelDeltaTokenCommit(ChannelId, pending) });
            Assert.AreEqual(EncodedToken, (await store.GetDeltaToken(Team, ChannelId)).Token);
        }

        [DataTestMethod]
        [DataRow("{\"value\":[{\"id\":\"existing-root\"}]}")]
        [DataRow("{\"value\":[],\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/teams/team-1/channels/channel-1/messages?$skiptoken=more\"}")]
        [DataRow("{}")]
        [DataRow("{\"value\":null}")]
        public async Task EmptyBootstrap_NonemptyIncompleteOrMissingList_IsNotProofOfEmpty(string confirmation)
        {
            var handler = BrokenBootstrap(confirmation);
            await AssertOriginalFailure(handler);
            Assert.AreEqual(3, handler.Requests.Count, "No filtered retry without a complete, explicitly empty value.");
        }

        [TestMethod]
        public async Task EmptyBootstrap_AlreadyCollectedRootMessages_DisablesRecovery()
        {
            var handler = BrokenBootstrap(initialMessages: "[" + Message("existing-root") + "]");
            await AssertOriginalFailure(handler);
            Assert.AreEqual(2, handler.Requests.Count, "Never discard an already collected root to take this workaround.");
        }

        [DataTestMethod]
        [DataRow(400, "BadRequest", "Resource not found for the segment 'delta'.")]
        [DataRow(400, "BadRequest", "Synthetic unrelated bad request.")]
        [DataRow(400, "UnknownError", RejectionMessage)]
        [DataRow(400, null, RejectionMessage)]
        [DataRow(401, "BadRequest", RejectionMessage)]
        [DataRow(403, "BadRequest", RejectionMessage)]
        [DataRow(429, "BadRequest", RejectionMessage)]
        [DataRow(500, "BadRequest", RejectionMessage)]
        [DataRow(503, "BadRequest", RejectionMessage)]
        public async Task EmptyBootstrap_UnrecognizedError_IsNeverRetried(int status, string code, string message)
        {
            var error = Newtonsoft.Json.JsonConvert.SerializeObject(new { error = new { code, message } });
            var handler = new StubGraphHandler().Json("/messages/delta", error, (HttpStatusCode)status);

            var failure = await Assert.ThrowsExceptionAsync<ODataError>(() =>
                Loader(handler, new InMemoryTeamChannelDeltaTokenStore()).LoadTeamMessagesAndReplies(Channel(), Team));

            Assert.AreEqual(status, failure.ResponseStatusCode);
            Assert.AreEqual(1, handler.Requests.Count);
        }

        [DataTestMethod]
        [DataRow(false, 401)]
        [DataRow(false, 403)]
        [DataRow(false, 429)]
        [DataRow(false, 500)]
        [DataRow(true, 400)]
        [DataRow(true, 401)]
        [DataRow(true, 403)]
        [DataRow(true, 429)]
        [DataRow(true, 500)]
        public async Task EmptyBootstrap_OptionalProbeOrFallbackFailure_PreservesOriginalFailureAuthAndCheckpoint(bool failingFallback, int status)
        {
            var handler = BrokenBootstrap(fallback: _ => StubGraphHandler.Response((HttpStatusCode)status, StubGraphHandler.Error("Synthetic")));
            if (!failingFallback)
                handler.Json("/messages", StubGraphHandler.Error("Synthetic"), (HttpStatusCode)status);
            var checkpoints = new InMemoryTeamChannelDeltaTokenStore();
            var authorisations = new TeamsTokenStore(new InMemoryKeyValueStore());
            await authorisations.SetRefreshTokenAsync(Team, "synthetic-refresh");
            var team = new O365Team { Id = Team, DisplayName = "Contoso" };
            var manager = new TeamTokenManager(team, authorisations, checkpoints,
                _ => Task.FromResult(new RefreshOAuthToken { AccessToken = "synthetic-access", ExpiresIn = 3600 }));
            var access = await manager.GetRefreshToken(NullLogger.Instance);
            var remints = 0;
            var source = new GraphChannelMessagesSourceLoader(access, () =>
            {
                remints++;
                return Task.FromResult(access);
            }, checkpoints, NullLogger.Instance, new HttpClient(handler));
            var pending = new List<TeamChannelDeltaTokenCommit>();

            var failure = await Assert.ThrowsExceptionAsync<ChannelMessagesReadException>(() =>
                source.LoadMessagesAndReactions(Channel(), Team));

            Assert.AreEqual(ChannelReadFailureKind.ChannelFailed, failure.Kind, "An optional endpoint refusal must not revoke valid Team authorisation.");
            Assert.AreEqual(400, ((ODataError)failure.InnerException).ResponseStatusCode);
            Assert.AreEqual(RejectionMessage, ((ODataError)failure.InnerException).Error.Message);
            await O365Team.RecordChannelReadFailure(team, failure, manager, NullLogger.Instance);
            await new TeamsChannelCrawler(source).PopulateNewMessagesAndReactions(new List<ChannelWithReactions> { Channel() }, Team, pending);
            await TeamChannelDeltaTokenCommitter.CommitPendingTokens(checkpoints, Team, pending);
            Assert.AreEqual("synthetic-refresh", await authorisations.GetRefreshTokenAsync(Team));
            Assert.AreEqual(0, remints);
            Assert.AreEqual(0, pending.Count);
            Assert.IsNull(await checkpoints.GetDeltaToken(Team, ChannelId));
        }

        [DataTestMethod]
        [DataRow("{\"value\":[]}")]
        [DataRow("{\"value\":[],\"@odata.deltaLink\":\"https://graph.microsoft.com/v1.0/teams/team-1/channels/channel-1/messages/delta\"}")]
        [DataRow("{\"value\":[],\"@odata.deltaLink\":\"https://graph.microsoft.com/v1.0/teams/team-1/channels/channel-1/messages/delta?$deltatoken=\"}")]
        public async Task EmptyBootstrap_RequiresAnActualUsableDeltaLink(string finalPage)
        {
            await AssertOriginalFailure(BrokenBootstrap(fallback: _ => Ok(finalPage)));
        }

        [TestMethod]
        public async Task EmptyBootstrap_FilteredReadCap_StillFailsAndLeavesCheckpointUntouched()
        {
            var messages = "[" + string.Join(",", Enumerable.Range(0, TeamsCrawlPagingPolicy.MaxMessagesPerChannel + 1)
                .Select(i => "{\"id\":\"synthetic-" + i + "\"}")) + "]";
            var handler = BrokenBootstrap(fallback: _ => Ok(Page(messages, next: "must-not-be-read")));
            await AssertOriginalFailure(handler);
            Assert.AreEqual(4, handler.Requests.Count, "The existing message cap must stop even a filtered retry.");
        }

        [TestMethod]
        public async Task EmptyBootstrap_ReplyCap_WithholdsRealDeltaCheckpoint()
        {
            var handler = BrokenBootstrap(fallback: _ => Ok(Page("[" + Message("root") + "]", token: EncodedToken)));
            var replies = "[" + string.Join(",", Enumerable.Range(0, TeamsCrawlPagingPolicy.MaxRepliesPerMessage + 1)
                .Select(i => Message("reply-" + i))) + "]";
            handler.Json("/replies", Page(replies, next: "must-not-be-read"));
            var store = new InMemoryTeamChannelDeltaTokenStore();

            var pending = await Loader(handler, store).LoadTeamMessagesAndReplies(Channel(), Team);

            Assert.IsNull(pending, "A real root deltaLink cannot advance past unread replies.");
            Assert.IsNull(await store.GetDeltaToken(Team, ChannelId));
            Assert.AreEqual(5, handler.Requests.Count);
        }

        [TestMethod]
        public async Task EmptyBootstrap_PreciseFirstPageFailure_CanRecoverToo()
        {
            var handler = BrokenBootstrap();
            handler.Route("/messages/delta", request => Query(request).Contains("$filter=")
                ? Ok(Page(token: EncodedToken)) : Broken());
            var pending = await Loader(handler, new InMemoryTeamChannelDeltaTokenStore()).LoadTeamMessagesAndReplies(Channel(), Team);
            Assert.AreEqual(EncodedToken, pending?.Token);
            Assert.AreEqual(3, handler.Requests.Count);
        }

        [TestMethod]
        public async Task EmptyBootstrap_FailedRecoveryAfterReset_PreservesOldCheckpointAndWatermark()
        {
            var watermark = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
            var store = new InMemoryTeamChannelDeltaTokenStore();
            await store.SetDeltaToken(Team, ChannelId, new TeamChannelDeltaTokenInfo { Token = "synthetic-old", LastUpdated = watermark });
            var handler = BrokenBootstrap(fallback: _ => StubGraphHandler.Response(HttpStatusCode.Forbidden, StubGraphHandler.Error("Forbidden")));
            var failure = await Assert.ThrowsExceptionAsync<ODataError>(() => Loader(handler, store).LoadTeamMessagesAndReplies(Channel(), Team));
            Assert.AreEqual(RejectionMessage, failure.Error.Message);
            var unchanged = await store.GetDeltaToken(Team, ChannelId);
            Assert.AreEqual("synthetic-old", unchanged.Token);
            Assert.AreEqual(watermark, unchanged.LastUpdated);
        }

        [TestMethod]
        public async Task EmptyBootstrap_DirectStoredTokenRead_DoesNotUseEmptyWorkaround()
        {
            var handler = new StubGraphHandler().Json("/messages/delta", Rejection, HttpStatusCode.BadRequest);
            var reader = new GraphChannelMessagesPageReader(StubGraphHandler.Client(handler));
            await Assert.ThrowsExceptionAsync<ODataError>(() =>
                reader.LoadRootMessages(Team, ChannelId, new TeamChannelDeltaTokenInfo { Token = "synthetic-old" }));
            Assert.AreEqual(1, handler.Requests.Count, "Only the existing loader reset policy can opt into a full read.");
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task EmptyBootstrap_CancellationIsNotSwallowed(bool duringFallback)
        {
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                var original = new OperationCanceledException(cancellation.Token);
                var handler = BrokenBootstrap(fallback: _ => throw original);
                if (!duringFallback)
                    handler.Route("/messages", _ => throw original);
                var reader = new GraphChannelMessagesPageReader(StubGraphHandler.Client(handler));

                var failure = await Assert.ThrowsExceptionAsync<OperationCanceledException>(() =>
                    reader.LoadRootMessages(Team, ChannelId, null));
                Assert.AreSame(original, failure);
            }
        }

        [TestMethod]
        public async Task EmptyBootstrap_HealthyDeltaDoesNotProbeOrChangeItsQuery()
        {
            var handler = new StubGraphHandler().Json("/messages/delta", Page(token: "synthetic-normal"));
            var pending = await Loader(handler, new InMemoryTeamChannelDeltaTokenStore()).LoadTeamMessagesAndReplies(Channel(), Team);
            Assert.AreEqual("synthetic-normal", pending?.Token);
            Assert.AreEqual(1, handler.Requests.Count);
            Assert.AreEqual("", handler.Requests.Single().Query);
        }
    }
}
