using Common.Entities.Config;
using Common.Entities.Models;
using Common.Entities.State;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Graph.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Graph.Teams;
using StubGraphHandler = Tests.UnitTests.TeamsCrawlTests.StubGraphHandler;

namespace Tests.UnitTests
{
    [TestClass]
    public class TeamsChannelPageBudgetTests
    {
        private const string Team = "contoso";
        private const string Messages = "https://graph.microsoft.com/v1.0/teams/contoso/channels/a/messages";
        private const string Key = "contoso|a";
        private readonly InMemoryKeyValueStore _pages = new InMemoryKeyValueStore();
        private readonly InMemoryKeyValueStore _schedule = new InMemoryKeyValueStore();
        private readonly InMemoryTeamChannelDeltaTokenStore _tokens = new InMemoryTeamChannelDeltaTokenStore();
        private readonly RecordingLog _log = new RecordingLog();

        [TestMethod]
        [DoNotParallelize]
        public void AppServiceOverride_DefaultZeroAndInvalidValues_DoNotChangeChannelLimit()
        {
            const string key = "APPSETTING_TeamsMaxPagesPerTeamPerCycle";
            var original = Environment.GetEnvironmentVariable(key);
            try
            {
                Environment.SetEnvironmentVariable(key, " ");
                var config = new AppConfig();
                Assert.IsTrue(config.TeamsMaxPagesPerTeamPerCycle > 0);
                foreach (var limit in new[] { 0, 1, int.MaxValue })
                {
                    Environment.SetEnvironmentVariable(key, limit.ToString());
                    var changed = new AppConfig();
                    Assert.AreEqual(limit, changed.TeamsMaxPagesPerTeamPerCycle);
                    Assert.AreEqual(config.TeamsMaxChannelsPerTeamPerCycle, changed.TeamsMaxChannelsPerTeamPerCycle);
                }
                foreach (var bad in new[] { "-1", "1x", "2147483648" })
                {
                    Environment.SetEnvironmentVariable(key, bad);
                    Assert.ThrowsException<ConfigurationErrorsException>(() => new AppConfig());
                }
            }
            finally { Environment.SetEnvironmentVariable(key, original); }
        }

        [TestMethod]
        public async Task MixedPages_ShareOneAllowance_RotatePastPausedChannel_AndResumeExactLinks()
        {
            var graph = new StubGraphHandler()
                .Route("/a/messages/delta", r => r.RequestUri.Query == ""
                    ? Page(new[] { "one", "two" }, next: Messages + "/delta?$skiptoken=next%2Broot")
                    : Page(new[] { "three" }, token: "finished"))
                .Route("/one/replies", r => r.RequestUri.Query == ""
                    ? Page(new[] { "reply-one" }, next: Messages + "/one/replies?$skiptoken=next%2Breplies")
                    : Page(new[] { "reply-two" }))
                .Route("/replies", r => Page())
                .Route("/delta", r => Page(token: "quiet"));

            var first = await Visit(graph, 2, "c", "a", "b");
            Assert.AreEqual(2, graph.Requests.Count);
            Assert.AreEqual(3, first.ChannelCrawlStats.ChannelsDeferred);
            Assert.IsFalse(O365Team.CrawlRefreshedTheTeam(first.ChannelCrawlStats));
            Assert.AreEqual(0, first.ChannelCrawlStats.ChannelsFailed);
            Assert.AreEqual(0, first.PendingChannelDeltaTokenCommits.Count);
            Assert.IsNull(await _pages.GetStringAsync(Key), "An interrupted read must not publish progress.");
            var retry = await Visit(graph, 2, "a", "b", "c");
            Assert.AreEqual(graph.Requests[0], graph.Requests[2]);
            await Commit(retry);
            Assert.IsNotNull(await _pages.GetStringAsync(Key));
            Assert.IsNull(await _tokens.GetDeltaToken(Team, "a"));
            Assert.IsTrue(_log.Messages.Any(m => m.Contains("TeamsChannelPageBudgetExhausted") && m.Contains("messagePages=1; replyPages=1")));
            Assert.IsFalse(_log.Messages.Any(m => m.Contains("ReadFailed") || m.Contains("ReadIncomplete")
                || m.Contains("next%") || m.Contains(Team) || m.Contains("synthetic-content")));

            var second = await Visit(graph, 2, "a", "c", "b");
            CollectionAssert.AreEqual(new[] { "b", "c" }, second.PendingChannelDeltaTokenCommits.Select(c => c.ChannelId).ToArray());
            Assert.AreEqual(1, second.ChannelCrawlStats.ChannelsDeferred);
            await Commit(second);
            var final = await Visit(graph, 4, "a", "b", "c");
            Assert.AreEqual("?$skiptoken=next%2Breplies", graph.Requests[6].Query);
            Assert.IsTrue(graph.Requests[7].AbsolutePath.EndsWith("/two/replies"));
            Assert.AreEqual("?$skiptoken=next%2Broot", graph.Requests[8].Query);
            Assert.AreEqual("finished", final.PendingChannelDeltaTokenCommits.Single().DeltaTokenInfo.Token);
            Assert.IsNull(await _tokens.GetDeltaToken(Team, "a"));
            await Commit(final);
            Assert.IsNull(await _pages.GetStringAsync(Key));
            Assert.AreEqual("finished", (await _tokens.GetDeltaToken(Team, "a")).Token);
            Assert.AreEqual(10, graph.Requests.Count);
        }

        [TestMethod]
        public async Task OnePage_RecoversFromExpiredDeltaAndEmptyBootstrap_WithoutExtraRequests()
        {
            var old = new TeamChannelDeltaTokenInfo { Token = "old", LastUpdated = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
            await _tokens.SetDeltaToken(Team, "a", old);
            var graph = new StubGraphHandler()
                .Route("/delta", r =>
                {
                    var query = Uri.UnescapeDataString(r.RequestUri.Query);
                    if (query.Contains("$deltatoken=")) return Gone();
                    if (query.Contains("$filter=")) return Page(token: "recovered");
                    return StubGraphHandler.Response(HttpStatusCode.BadRequest, JsonConvert.SerializeObject(new
                    {
                        error = new { code = "BadRequest", message = GraphChannelMessagesPageReader.EmptyBootstrapError }
                    }));
                }).Route("/messages", r => Page());
            for (int cycle = 1; cycle <= 4; cycle++)
            {
                var result = await Visit(graph, 1, "a");
                Assert.AreEqual(cycle, graph.Requests.Count);
                Assert.AreSame(old, await _tokens.GetDeltaToken(Team, "a"));
                Assert.AreEqual(cycle == 4 ? 1 : 0, result.PendingChannelDeltaTokenCommits.Count);
                await Commit(result);
            }
            Assert.AreEqual("recovered", (await _tokens.GetDeltaToken(Team, "a")).Token);
            Assert.AreEqual(3, _log.Messages.Count(m => m.Contains("TeamsChannelPageBudgetExhausted")));
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task RejectedContinuation_RestartsOnlyItsOwnStream(bool replies)
        {
            int rootReads = 0, replyReads = 0;
            var graph = new StubGraphHandler()
                .Route("/delta", r => ++rootReads == 1
                    ? replies ? Page(new[] { "thread" }, token: "finished") : Page(next: Messages + "/delta?$skiptoken=expired")
                    : r.RequestUri.Query != "" ? Gone() : Page(token: "finished"))
                .Route("/replies", r => ++replyReads == 1
                    ? Page(next: Messages + "/thread/replies?$skiptoken=expired")
                    : r.RequestUri.Query != "" ? Gone() : Page());
            await Commit(await Visit(graph, replies ? 2 : 1, "a"));
            var retry = await Visit(graph, 2, "a");
            Assert.AreEqual("finished", retry.PendingChannelDeltaTokenCommits.Single().DeltaTokenInfo.Token);
            Assert.AreEqual(replies ? 1 : 3, rootReads);
            Assert.AreEqual(replies ? 3 : 0, replyReads);
            Assert.IsTrue(_log.Messages.Any(m => m.Contains("TeamsChannelPageRejected")));
        }

        [TestMethod]
        public async Task AccessTokenRenewal_RetryAlsoConsumesTheTeamsRemainingAllowance()
        {
            var calls = 0;
            var graph = new StubGraphHandler().Route("/delta", request => ++calls == 1
                ? StubGraphHandler.Response(HttpStatusCode.Unauthorized, StubGraphHandler.Error("Unauthorized"))
                : Page(new[] { "one" }, token: "done")).Route("/replies", request => Page());
            RefreshOAuthToken Token() => new RefreshOAuthToken { AccessToken = "synthetic", ExpiresIn = 3600 };
            var pages = new TeamsChannelPageBudget(_pages, 2, _log);
            using (var client = new HttpClient(graph, disposeHandler: false))
            {
                var source = new GraphChannelMessagesSourceLoader(Token(), () => Task.FromResult(Token()), _tokens, _log, client, pages: pages);
                var channel = new ChannelWithReactions { Id = "a" };
                Assert.IsNull(await source.LoadMessagesAndReactions(channel, Team));
                Assert.AreEqual("one", channel.Messages.Single().Id);
                Assert.AreEqual(2, graph.Requests.Count);
                await pages.CommitAfterPersistence(Team);
            }
            var complete = await Visit(graph, 1, "a");
            Assert.IsTrue(graph.Requests.Last().AbsolutePath.EndsWith("/one/replies"));
            Assert.AreEqual("done", complete.PendingChannelDeltaTokenCommits.Single().DeltaTokenInfo.Token);
        }

        [DataTestMethod]
        [DataRow("{\"value\":[]}")]
        [DataRow("{\"value\":null}")]
        [DataRow("{\"value\":[],\"@odata.nextLink\":\"https://contoso.example/next\"}")]
        public async Task InvalidRootPage_IsNotAPauseOrACheckpoint(string json)
        {
            var graph = new StubGraphHandler().Json("/delta", json);
            var failed = await Visit(graph, 1, "a");
            Assert.AreEqual(1, failed.ChannelCrawlStats.ChannelsFailed);
            Assert.AreEqual(0, failed.ChannelCrawlStats.ChannelsDeferred);
            await Commit(failed);
            Assert.IsNull(await _tokens.GetDeltaToken(Team, "a"));
            Assert.IsNull(await _pages.GetStringAsync(Key));
        }

        [TestMethod]
        public async Task FailedReply_PreservesProgress_AndAStalePositionCannotOverrideCommittedDelta()
        {
            var graph = new StubGraphHandler().Route("/delta", r => r.RequestUri.Query == ""
                ? Page(new[] { "thread" }, token: "first") : Page(token: "second"))
                .Json("/replies", "{\"value\":null}");
            await Commit(await Visit(graph, 1, "a"));
            var saved = await _pages.GetStringAsync(Key);
            _log.Messages.Clear();
            var failed = await Visit(graph, 1, "a");
            Assert.AreEqual(1, failed.ChannelCrawlStats.ChannelsFailed);
            Assert.AreEqual(0, failed.ChannelCrawlStats.ChannelsDeferred);
            Assert.IsFalse(_log.Messages.Any(m => m.Contains("BudgetExhausted")));
            await Commit(failed);
            Assert.AreEqual(saved, await _pages.GetStringAsync(Key));
            graph.Route("/replies", r => Page());
            var retry = await Visit(graph, 1, "a");
            // Simulate interruption after the committed token but before deleting its page position.
            await TeamChannelDeltaTokenCommitter.CommitPendingTokens(_tokens, Team, retry.PendingChannelDeltaTokenCommits);
            await Commit(await Visit(graph, 1, "a"));
            Assert.AreEqual("?$deltatoken=first", graph.Requests.Last().Query);
            Assert.AreEqual("second", (await _tokens.GetDeltaToken(Team, "a")).Token);
            Assert.IsNull(await _pages.GetStringAsync(Key));
        }

        [TestMethod]
        public async Task ActivityArrivingDuringAPause_RemainsInScopeForTheNextDelta()
        {
            var graph = new StubGraphHandler().Route("/delta", r => Page(new[] { "one" }, token: "first"))
                .Route("/replies", r => Page());
            await Commit(await Visit(graph, 1, "a"));
            await Task.Delay(25);
            var arrived = DateTimeOffset.UtcNow;
            await Commit(await Visit(graph, 1, "a"));
            graph.Route("/delta", r => StubGraphHandler.Response(HttpStatusCode.OK,
                "{\"value\":[{\"id\":\"during\",\"createdDateTime\":\"" + arrived.ToString("O")
                + "\",\"reactions\":[]}],\"@odata.deltaLink\":\"" + Messages + "/delta?$deltatoken=next\"}"));
            var next = await Visit(graph, 2, "a");
            Assert.AreEqual("during", next.Channels.Single().Messages.Single().Id);
        }

        [TestMethod]
        public async Task CancellationOnContinuation_DoesNotMoveThreadPositionOrCheckpoint()
        {
            var graph = new StubGraphHandler().Route("/delta", r => Page(new[] { "thread" }, token: "done"))
                .Route("/replies", r => throw new OperationCanceledException());
            await Commit(await Visit(graph, 1, "a"));
            var saved = await _pages.GetStringAsync(Key);
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => Visit(graph, 1, "a"));
            Assert.AreEqual(saved, await _pages.GetStringAsync(Key));
            Assert.IsNull(await _tokens.GetDeltaToken(Team, "a"));
            graph.Route("/replies", r => Page(new[] { "reply" }));
            var retry = await Visit(graph, 1, "a");
            Assert.AreEqual("reply", retry.Channels.Single().Messages.Single().Id);
            Assert.AreEqual("done", retry.PendingChannelDeltaTokenCommits.Single().DeltaTokenInfo.Token);
        }

        [TestMethod]
        public async Task ReplySafetyLimit_LeavesNextPageForLater_WithoutPinningTheThread()
        {
            const int size = 50;
            int calls = 0;
            var graph = new StubGraphHandler().Route("/delta", r => Page(new[] { "one" }, token: "done"))
                .Route("/replies", r =>
                {
                    var offset = calls++ * size;
                    return Page(Enumerable.Range(offset, size).Select(i => $"r{i}"),
                        offset < TeamsCrawlPagingPolicy.MaxRepliesPerMessage ? Messages + "/one/replies?$skiptoken=" + calls : null);
                });
            var first = await Visit(graph, 1000, "a");
            Assert.AreEqual(TeamsCrawlPagingPolicy.MaxRepliesPerMessage / size, calls);
            Assert.AreEqual(0, first.PendingChannelDeltaTokenCommits.Count);
            await Commit(first);
            var last = await Visit(graph, 1, "a");
            Assert.AreEqual(size, last.Channels.Single().Messages.Count);
            Assert.AreEqual("done", last.PendingChannelDeltaTokenCommits.Single().DeltaTokenInfo.Token);
        }

        [TestMethod]
        public async Task BothLimits_AndZeroPageOptOut_KeepChannelRotation()
        {
            var graph = new StubGraphHandler().Route("/delta", r => Page(new[] { "root" }, token: "done"))
                .Route("/replies", r => Page());
            var first = await Visit(graph, 4, new[] { "a", "b", "c" }, 1);
            Assert.AreEqual(2, graph.Requests.Count);
            await Commit(first);
            var second = await Visit(graph, 0, new[] { "a", "b", "c" }, 2);
            CollectionAssert.AreEqual(new[] { "b", "c" }, second.PendingChannelDeltaTokenCommits.Select(c => c.ChannelId).ToArray());
            Assert.AreEqual(6, graph.Requests.Count);
        }

        [DataTestMethod]
        [TestCategory("SyntheticScale")]
        [DataRow(0, 1000)]
        [DataRow(64, 1000)]
        [DataRow(256, 1000)]
        [DataRow(512, 1000)]
        [DataRow(0, 1)]
        [DataRow(64, 1)]
        [DataRow(256, 1)]
        [DataRow(512, 1)]
        public async Task SyntheticLoad_TimeToNextTeamAndSection_ThroughFirstCompleteSweep(int limit, int channelCount)
        {
            if (Environment.GetEnvironmentVariable("TEAMS_PAGE_SCALE") != "1")
                Assert.Inconclusive("Set TEAMS_PAGE_SCALE=1 for the synthetic 200k-message comparison.");

            // Both shapes deliver 200,000 messages via the Graph SDK. The single channel starts
            // with one 10,000-reply thread. Already drained channels still incur an empty delta poll.
            const int total = 200000;
            const int longThread = 10000;
            int roots = channelCount == 1 ? 3800 : 4;
            var channels = Enumerable.Range(0, channelCount).Select(i => $"c{i:D4}").ToArray();
            var groups = Enumerable.Range(0, 100).Select(i => new Group { Id = $"t{i}" }).ToList();
            var graph = new StubGraphHandler()
                .Route("/delta", request =>
                {
                    var url = request.RequestUri;
                    if (!url.AbsolutePath.Contains("/teams/t0/") || url.Query.Contains("$deltatoken=")) return Page(token: "quiet");
                    var start = Offset(url);
                    var count = Math.Min(20, roots - start);
                    var next = start + count;
                    return Page(Enumerable.Range(start, count).Select(i => $"m{i}"),
                        next < roots ? Link(url, next) : null, next < roots ? null : "done");
                })
                .Route("/replies", request =>
                {
                    var url = request.RequestUri;
                    bool large = channelCount == 1 && url.AbsolutePath.EndsWith("/m0/replies");
                    // One extra reply on each of 49 other threads offsets the 49 replaced by the large list.
                    int thread = int.Parse(url.Segments[url.Segments.Length - 2].TrimEnd('/').Substring(1));
                    var length = large ? longThread : channelCount == 1 && thread < 50 ? 50 : 49;
                    var start = Offset(url);
                    var count = Math.Min(50, length - start);
                    return Page(Enumerable.Range(start, count).Select(i => $"r{i}"),
                        start + count < length ? Link(url, start + count) : null);
                });

            int received = 0, cycle = 0, backlog = 0, firstPages = 0, sectionPages = 0;
            long nextTeamMs = 0, nextSectionMs = 0;
            var completed = new Dictionary<string, int>();
            var identities = new HashSet<(string Channel, string Parent, string Message)>();
            var timer = Stopwatch.StartNew();
            do
            {
                cycle++;
                var before = graph.Requests.Count;
                var summary = new TeamsCrawlSummary();
                await TeamsChunkCrawler.CrawlChunk(groups, () => new HttpClient(graph, disposeHandler: false), async (http, group) =>
                {
                    var busy = group.Id == "t0";
                    var team = await Read(http, group.Id, busy ? channels : new[] { "quiet" }, limit, 0,
                        _schedule, _pages, _tokens, NullLogger.Instance);
                    if (team.ChannelCrawlStats.ChannelsFailed != 0) return false;
                    await Commit(team);
                    if (busy)
                    {
                        var pages = graph.Requests.Count - before;
                        if (limit > 0 && pages > limit) return false;
                        foreach (var channel in team.Channels)
                        {
                            foreach (var item in channel.Messages)
                            {
                                channel.ImportScope.ReplyParents.TryGetValue(item, out var parent);
                                identities.Add((channel.Id, parent, item.Id));
                                received++;
                            }
                        }
                        foreach (var saved in team.PendingChannelDeltaTokenCommits)
                            if (!completed.ContainsKey(saved.ChannelId)) completed.Add(saved.ChannelId, cycle);
                        if (cycle == 1)
                        {
                            firstPages = pages;
                            nextTeamMs = timer.ElapsedMilliseconds;
                            backlog = total - received;
                        }
                    }
                    return true;
                }, summary, NullLogger.Instance);
                if (cycle == 1)
                {
                    sectionPages = graph.Requests.Count;
                    nextSectionMs = timer.ElapsedMilliseconds;
                }
                Assert.AreEqual(100, summary.TeamsSaved);
                Assert.IsTrue(cycle < 200, "The noisy Team must drain.");
            }
            while (completed.Count != channelCount);

            Assert.AreEqual(total, received);
            Assert.AreEqual(total, identities.Count, "A repeat must not hide a skipped page.");
            Assert.AreEqual(firstPages + 99, sectionPages, "Every other Team gets a turn in this chunk.");
            var p95 = completed.Values.OrderBy(i => i).ElementAt((int)Math.Ceiling(channelCount * .95) - 1);
            Console.WriteLine($"Teams synthetic: channels={channelCount}; limit={limit}; firstCycleBacklog={backlog}; " +
                $"p95CompleteCycle={p95}; drainCycles={cycle}; beforeNextTeam={firstPages} pages/{nextTeamMs}ms; " +
                $"beforeNextSection={sectionPages} pages/{nextSectionMs}ms; total={timer.ElapsedMilliseconds}ms. " +
                "Local SDK + in-memory state, no network latency, metadata, SQL or AI.");

            int Offset(Uri url) => url.Query.Length == 0 ? 0 : int.Parse(url.Query.Split('=')[1]);
            string Link(Uri url, int offset) => url.GetLeftPart(UriPartial.Path) + "?$skiptoken=" + offset;
        }

        private static HttpResponseMessage Gone() => StubGraphHandler.Response(HttpStatusCode.Gone, StubGraphHandler.Error("syncStateNotFound"));

        private static HttpResponseMessage Page(IEnumerable<string> ids = null, string next = null, string token = null)
        {
            var page = new Dictionary<string, object> { ["value"] = (ids ?? Array.Empty<string>()).Select(id => new
            {
                id, createdDateTime = "2026-01-02T12:00:00Z", reactions = Array.Empty<object>(),
                body = new { content = "synthetic-content", contentType = "text" }
            }) };
            if (next != null) page.Add("@odata.nextLink", next);
            if (token != null) page.Add("@odata.deltaLink", Messages + "/delta?$deltatoken=" + token);
            return StubGraphHandler.Response(HttpStatusCode.OK, JsonConvert.SerializeObject(page));
        }

        private Task<O365Team> Visit(StubGraphHandler graph, int limit, params string[] channels) =>
            Visit(graph, limit, channels, 0);

        private async Task<O365Team> Visit(StubGraphHandler graph, int limit, string[] channels, int channelLimit)
        {
            using (var http = new HttpClient(graph, disposeHandler: false))
                return await Read(http, Team, channels, limit, channelLimit, _schedule, _pages, _tokens, _log);
        }

        private static async Task<O365Team> Read(HttpClient http, string teamId, string[] channels, int limit, int channelLimit,
            IKeyValueStore schedule, IKeyValueStore state, ITeamChannelDeltaTokenStore tokens, ILogger log)
        {
            var pages = limit == 0 ? null : new TeamsChannelPageBudget(state, limit, log);
            var budget = pages == null && channelLimit == 0 ? null : new TeamsChannelBudgetProgress(schedule, channelLimit, log, pages);
            var source = new GraphChannelMessagesSourceLoader(new RefreshOAuthToken { AccessToken = "synthetic", ExpiresIn = 3600 },
                null, tokens, log, http, pages: pages);
            var team = new O365Team
            {
                Id = teamId, Channels = channels.Select(id => new ChannelWithReactions { Id = id }).ToList(),
                ChannelBudgetProgress = budget, ChannelCrawlStats = new TeamsChannelCrawlStats()
            };
            var crawler = new TeamsChannelCrawler(source, budget, new TeamsChannelFailureLedger(schedule, log), team.ChannelCrawlStats, log);
            await crawler.PopulateNewMessagesAndReactions(team.Channels, team.Id, team.PendingChannelDeltaTokenCommits);
            return team;
        }

        private async Task Commit(O365Team team)
        {
            await TeamChannelDeltaTokenCommitter.CommitPendingTokens(_tokens, team.Id, team.PendingChannelDeltaTokenCommits);
            if (team.ChannelBudgetProgress != null) await team.ChannelBudgetProgress.CommitAfterPersistence();
        }

        private sealed class RecordingLog : ILogger
        {
            public List<string> Messages { get; } = new List<string>();
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter) => Messages.Add(formatter(state, exception));
        }
    }
}
