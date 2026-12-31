using Common.Entities;
using Common.Entities.Entities;
using Common.Entities.Entities.Teams;
using Common.Entities.State;
using Common.Entities.UserScope;
using Common.Entities.UserScope.Purge;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Graph.Models;
using Microsoft.Graph.Models.ODataErrors;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Migrations;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Tests.UnitTests.FakeLoaderClasses;
using WebJob.Office365ActivityImporter.Engine.Entities;
using WebJob.Office365ActivityImporter.Engine.Graph;
using WebJob.Office365ActivityImporter.Engine.Graph.Teams;
using Configuration = Common.Entities.Migrations.Configuration;
using StubGraphHandler = Tests.UnitTests.TeamsCrawlTests.StubGraphHandler;

namespace Tests.UnitTests
{
    /// <summary>
    /// The Teams crawl's SQL save against a throwaway database with every migration applied: what a channel read adds to the
    /// stored statistics when it is read again, and how many queries the per-Team logs cost.
    /// </summary>
    [TestClass]
    [TestCategory("SqlIntegration")]
    public class TeamsSaveScratchSqlTests
    {
        private static ScratchDatabase _database;
        private static string _catalog;

        [ClassInitialize]
        public static void CreateDatabase(TestContext context)
        {
            _database = ScratchDatabase.Create("TeamsSave");
            _catalog = new SqlConnectionStringBuilder(_database.ConnectionString).InitialCatalog;
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(_database.ConnectionString, "Microsoft.Data.SqlClient"),
            }).Update();
            _database.Execute(@"
CREATE USER contoso_runtime WITHOUT LOGIN;
ALTER ROLE db_datareader ADD MEMBER contoso_runtime;
ALTER ROLE db_datawriter ADD MEMBER contoso_runtime;");
        }

        [ClassCleanup]
        public static void DropDatabase()
        {
            SqlConnection.ClearAllPools();
            _database?.Dispose();
        }

        private static AnalyticsEntitiesContext NewContext() => new AnalyticsEntitiesContext(_database.ConnectionString, true, false);

        [TestMethod]
        public async Task GetOrCreateTeam_PropagatesTheLookupFailureWithoutAnAggregateWrapper()
        {
            using (var db = NewContext())
            {
                var lookup = new TeamsAndCallsDBLookupManager(db);
                var failure = new TeamLookupFailure(db);
                DbInterception.Add(failure);
                try
                {
                    var error = await Assert.ThrowsExceptionAsync<System.Data.Entity.Core.EntityCommandExecutionException>(
                        () => lookup.GetOrCreateTeam("contoso-failure", "Contoso"));
                    Assert.AreSame(failure.Error, error.InnerException);
                }
                finally
                {
                    DbInterception.Remove(failure);
                }
            }
        }

        private sealed class TeamLookupFailure : DbCommandInterceptor
        {
            private readonly AnalyticsEntitiesContext _db;
            public readonly Exception Error = new InvalidOperationException("Synthetic Team lookup failure.");

            public TeamLookupFailure(AnalyticsEntitiesContext db) { _db = db; }

            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> interceptionContext)
            {
                if (interceptionContext.DbContexts.Contains(_db) && IsSelectFrom(command.CommandText, "teams"))
                    throw Error;
            }
        }

        #region A channel read again after Graph rejected its delta token (R8-4)

        private static readonly DateTimeOffset LastWeek = DateTimeOffset.UtcNow.AddDays(-7);
        private static readonly DateTimeOffset LastWeekNextDay = LastWeek.AddDays(1);

        /// <summary>
        /// Regression: when Graph rejected a channel's delta token, the full read that replaced it added the channel's whole history
        /// to the statistics already stored - every message to the per-day counts, every reaction as a new row - and sent it all to
        /// Azure AI Language again. A reset after a normal import must leave the same totals, and count only what is new since.
        /// </summary>
        [TestMethod]
        public async Task ARejectedDeltaToken_AfterANormalImport_LeavesTheSameTotals_AndCountsOnlyWhatIsNew()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var teamId = "team-" + suffix;
            var channelId = "channel-" + suffix;
            var tokens = new InMemoryTeamChannelDeltaTokenStore();

            var history = new List<ChatMessage>
            {
                Message("old-1", LastWeek, Reaction(LastWeek)),
                Message("old-2", LastWeekNextDay, Reaction(LastWeekNextDay)),
            };
            var historyReplies = new List<ChatMessage> { Message("old-reply", LastWeekNextDay) };

            // Cycle 1: no checkpoint yet, so the whole channel is new.
            var firstRead = new ScriptedChannel(info => info == null ? Read(history, "token-1") : throw new AssertFailedException("No token stored yet."));
            firstRead.Replies["old-2"] = historyReplies;
            var analysedFirst = await CrawlAndSave(teamId, channelId, firstRead, tokens);
            var afterNormalImport = await Totals(channelId);
            Assert.AreEqual(3, afterNormalImport.Chats);
            Assert.AreEqual(2, afterNormalImport.Reactions);
            Assert.AreEqual(3, analysedFirst.Count);
            Assert.AreEqual("token-1", (await tokens.GetDeltaToken(teamId, channelId)).Token);

            // Cycle 2: Graph rejects that token, and the channel is read in full - its history and one thread started since.
            var created = DateTimeOffset.UtcNow.AddHours(1);
            var reset = new ScriptedChannel(info => info != null
                ? throw new ODataError { ResponseStatusCode = 400, Error = new MainError { Code = "UnknownError" } }
                : Read(history.Concat(new[] { Message("new-1", created, Reaction(created)) }).ToList(), "token-2"));
            reset.Replies["old-2"] = historyReplies;
            var analysedAfterReset = await CrawlAndSave(teamId, channelId, reset, tokens);

            var afterReset = await Totals(channelId);
            Assert.AreEqual(afterNormalImport.Chats + 1, afterReset.Chats, "Only the message created since the checkpoint is counted.");
            Assert.AreEqual(afterNormalImport.Reactions + 1, afterReset.Reactions, "Only the reaction added since the checkpoint is stored.");
            CollectionAssert.AreEqual(new[] { "new-1" }, analysedAfterReset.ToArray(), "Text already analysed is not sent to Azure AI Language again.");
            Assert.AreEqual(afterNormalImport.ChatsByDay[LastWeek.Date], afterReset.ChatsByDay[LastWeek.Date]);
            Assert.AreEqual(afterNormalImport.ChatsByDay[LastWeekNextDay.Date], afterReset.ChatsByDay[LastWeekNextDay.Date]);
            Assert.AreEqual("token-2", (await tokens.GetDeltaToken(teamId, channelId)).Token, "The full read's token replaced the rejected one.");
        }

        [TestMethod]
        public async Task ChannelPaging_ExactlyTheReplyCap_DoesNotReplaySavedActivityOnTheNextCycle()
        {
            const string teamId = "contoso-reply-cap";
            const string channelId = "channel-reply-cap";
            const int limit = TeamsCrawlPagingPolicy.MaxRepliesPerMessage;
            const int pageSize = 50;
            var deltaUrl = $"https://graph.microsoft.com/v1.0/teams/{teamId}/channels/{channelId}/messages/delta";
            var repliesUrl = $"https://graph.microsoft.com/v1.0/teams/{teamId}/channels/{channelId}/messages/thread/replies";
            var tokens = new InMemoryTeamChannelDeltaTokenStore();
            await tokens.SetDeltaToken(teamId, channelId, new TeamChannelDeltaTokenInfo
            {
                Token = "previous",
                LastUpdated = LastWeek.UtcDateTime
            });

            var oldThread = GraphMessage("thread", LastWeek.AddDays(-1), false);
            var newRoot = GraphMessage("next-root", DateTimeOffset.UtcNow.AddMinutes(10), true);
            var replyPagesRead = 0;
            var secondCycle = false;
            var handler = new StubGraphHandler()
                .Route("/messages/delta", request =>
                {
                    if (request.RequestUri.Query == "?$deltatoken=finished-thread")
                        return Page(new[] { newRoot }, "@odata.deltaLink", deltaUrl + "?$deltatoken=finished-next");

                    Assert.AreEqual("?$deltatoken=previous", request.RequestUri.Query);
                    return Page(secondCycle ? new[] { oldThread, newRoot } : new[] { oldThread },
                        "@odata.deltaLink", deltaUrl + "?$deltatoken=finished-thread");
                })
                .Route("/thread/replies", request =>
                {
                    const string marker = "?$skiptoken=reply-";
                    var query = request.RequestUri.Query;
                    var start = query.Length == 0 ? 0 : int.Parse(query.Substring(marker.Length));
                    var size = Math.Min(pageSize, limit - start);
                    var next = start + size;
                    replyPagesRead++;
                    return Page(Enumerable.Range(start, size).Select(i => GraphMessage("reply-" + i, LastWeekNextDay, i < 2)),
                        "@odata.nextLink", next < limit ? repliesUrl + marker + next : null);
                })
                .Json("/next-root/replies", "{\"value\":[]}");
            var reader = new GraphChannelMessagesPageReader(StubGraphHandler.Client(handler));

            var firstAnalyse = await CrawlAndSave(teamId, channelId, reader, tokens);
            var firstTotals = await Totals(channelId);
            var firstToken = (await tokens.GetDeltaToken(teamId, channelId)).Token;
            secondCycle = true;
            var secondAnalyse = await CrawlAndSave(teamId, channelId, reader, tokens);
            var secondTotals = await Totals(channelId);

            Assert.AreEqual((limit, 2), (firstTotals.Chats, firstTotals.Reactions),
                "Two reactions with identical user, type and time belong to different replies and both count.");
            Assert.AreEqual((limit + 1, 3), (secondTotals.Chats, secondTotals.Reactions), "Only the unseen message and reaction may be added.");
            Assert.AreEqual(limit, firstAnalyse.Distinct().Count());
            CollectionAssert.AreEqual(new[] { "next-root" }, secondAnalyse);
            Assert.AreEqual("finished-thread", firstToken);
            Assert.AreEqual("finished-next", (await tokens.GetDeltaToken(teamId, channelId)).Token);
            Assert.AreEqual((limit + pageSize - 1) / pageSize, replyPagesRead, "Do not reread the completed thread.");

            object GraphMessage(string id, DateTimeOffset created, bool hasReaction) => new
            {
                id,
                createdDateTime = created,
                body = new { contentType = "text", content = "Contoso Καλημέρα" },
                reactions = hasReaction ? new object[] { new {
                    reactionType = "like", createdDateTime = created,
                    user = new { user = new { id = "00000000-0000-0000-0000-000000000000" } }
                } } : Array.Empty<object>()
            };

            System.Net.Http.HttpResponseMessage Page(IEnumerable<object> items, string linkProperty, string link)
            {
                var payload = new Dictionary<string, object> { ["value"] = items };
                if (link != null) payload[linkProperty] = link;
                return StubGraphHandler.Response(HttpStatusCode.OK, JsonConvert.SerializeObject(payload));
            }
        }

        [TestMethod]
        public async Task OnePagePerCycle_RestartsAfterSqlAndStateInterruptions_ClaimsEachThreadAndReactionOnce()
        {
            const string team = "contoso-paged";
            const string channel = "channel-paged";
            const string key = team + "|" + channel;
            const string messages = "https://graph.microsoft.com/v1.0/teams/contoso-paged/channels/channel-paged/messages";
            var tokens = new FailingCheckpointStore();
            var pages = new InterruptedPages();
            var schedule = new InMemoryKeyValueStore();
            var handler = new StubGraphHandler()
                .Route("/delta", request => JsonPage(new[] { "thread-a", "thread-b" }, "@odata.deltaLink", messages + "/delta?$deltatoken=done"))
                .Route("/thread-a/replies", request => request.RequestUri.Query == ""
                    ? JsonPage(new[] { "same" }, "@odata.nextLink", messages + "/thread-a/replies?$skiptoken=more")
                    : JsonPage(new[] { "last" }))
                .Route("/thread-b/replies", request => JsonPage(new[] { "same" }));
            var reader = new GraphChannelMessagesPageReader(StubGraphHandler.Client(handler));
            Task<List<string>> Cycle(bool saved = true) => CrawlAndSave(team, channel, reader, tokens,
                expectSaved: saved, budget: new TeamsChannelBudgetProgress(schedule, 0, NullLogger.Instance,
                    new TeamsChannelPageBudget(pages, 1, NullLogger.Instance)));

            // SQL committed the roots. A crash before the page write retries the *whole* page.
            pages.Fail = true;
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => Cycle());
            Assert.IsNull(await schedule.GetStringAsync("budget|" + team));
            Assert.IsNull(await pages.GetStringAsync(key));
            Assert.IsNull(await tokens.GetDeltaToken(team, channel));
            pages.Fail = false;
            Assert.AreEqual(0, (await Cycle()).Count, "Saved root text must not go back to analysis.");
            var firstPage = await pages.GetStringAsync(key);
            Assert.IsFalse(firstPage.Contains("Καλημέρα") || firstPage.Contains(PilotId));
            Assert.IsNull(await tokens.GetDeltaToken(team, channel), "The terminal root page still has outstanding threads.");

            _database.Execute(@"
CREATE TRIGGER dbo.test_reject_paged_reaction ON dbo.teams_user_channel_reactions AFTER INSERT AS
BEGIN
    THROW 51000, 'Synthetic SQL activity failure.', 1;
END;");
            try
            {
                await Cycle(saved: false);
                Assert.AreEqual(firstPage, await pages.GetStringAsync(key), "A failed SQL transaction cannot advance the page.");
            }
            finally { _database.Execute("DROP TRIGGER dbo.test_reject_paged_reaction;"); }
            CollectionAssert.AreEqual(new[] { "same" }, await Cycle());
            CollectionAssert.AreEqual(new[] { "last" }, await Cycle());
            Assert.IsNull(await tokens.GetDeltaToken(team, channel));

            tokens.FailWrites = true;
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => Cycle());
            Assert.IsNull(await tokens.GetDeltaToken(team, channel));
            tokens.FailWrites = false;
            Assert.AreEqual(0, (await Cycle()).Count, "A retry after the last fact commit must not repeat its text.");
            Assert.AreEqual("done", (await tokens.GetDeltaToken(team, channel)).Token);
            Assert.IsNull(await pages.GetStringAsync(key));
            var totals = await Totals(channel);
            Assert.AreEqual((5, 5), (totals.Chats, totals.Reactions), "Two threads reused one reply ID and reaction time.");
            Assert.AreEqual(7, handler.Requests.Count);

            System.Net.Http.HttpResponseMessage JsonPage(string[] ids, string linkProperty = null, string link = null)
            {
                var items = ids.Select(id => new
                {
                    id, createdDateTime = LastWeek, body = new { contentType = "text", content = "Contoso Καλημέρα" },
                    reactions = new[] { new { reactionType = "like", createdDateTime = LastWeek, user = new { user = new { id = PilotId } } } }
                });
                var payload = new Dictionary<string, object> { ["value"] = items };
                if (linkProperty != null) payload.Add(linkProperty, link);
                return StubGraphHandler.Response(HttpStatusCode.OK, JsonConvert.SerializeObject(payload));
            }
        }

        private sealed class InterruptedPages : IKeyValueStore
        {
            private readonly InMemoryKeyValueStore _inner = new InMemoryKeyValueStore();
            public bool Fail { get; set; }
            public string Description => _inner.Description;
            public Task<string> GetStringAsync(string key, CancellationToken cancellationToken = default) => _inner.GetStringAsync(key);
            public Task SetStringAsync(string key, string value, TimeSpan? timeToLive = null, CancellationToken cancellationToken = default)
                => Fail ? throw new InvalidOperationException("Synthetic state failure.") : _inner.SetStringAsync(key, value);
            public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => _inner.DeleteAsync(key);
            public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => _inner.ExistsAsync(key);
        }

        [TestMethod]
        public async Task InterruptedRead_AndThenLostCheckpoint_OnlyAddUnseenMessagesAndReactions()
        {
            const string teamId = "contoso-replay";
            const string channelId = "channel-replay";
            var tokens = new InMemoryTeamChannelDeltaTokenStore();
            var time = LastWeekNextDay;
            var thread = Message("thread-a", time, Reaction(time));
            var first = new ScriptedChannel(info => Read(new List<ChatMessage> { thread }, "incomplete"));
            first.Replies["thread-a"] = new List<ChatMessage> { Message("reply", time, Reaction(time)) };
            first.IncompleteReplies.Add("thread-a");

            CollectionAssert.AreEqual(new[] { "thread-a", "reply" }, await CrawlAndSave(teamId, channelId, first, tokens));
            Assert.IsNull(await tokens.GetDeltaToken(teamId, channelId), "Replies still had a continuation.");

            var complete = new ScriptedChannel(info => Read(new List<ChatMessage>
            {
                Message("thread-a", time, Reaction(time), Reaction(time.AddMinutes(1))),
                Message("thread-b", time, Reaction(time)),
            }, "complete"));
            complete.Replies["thread-a"] = new List<ChatMessage> { Message("reply", time, Reaction(time)) };
            complete.Replies["thread-b"] = new List<ChatMessage> { Message("reply", time, Reaction(time)) };
            var afterInterruption = await CrawlAndSave(teamId, channelId, complete, tokens);
            Assert.AreEqual("complete", (await tokens.GetDeltaToken(teamId, channelId)).Token);

            await tokens.RemoveDeltaToken(teamId, channelId);
            var afterLoss = await CrawlAndSave(teamId, channelId, complete, tokens);
            var saved = await Totals(channelId);
            Assert.AreEqual((4, 5), (saved.Chats, saved.Reactions),
                "Reactions on different messages (even same actor, time and type), and a later reaction on an old message, must count.");
            CollectionAssert.AreEqual(new[] { "thread-b", "reply" }, afterInterruption);
            Assert.AreEqual(0, afterLoss.Count, "No previously analysed text should be submitted again after token loss.");
        }

        [TestMethod]
        public async Task CheckpointWriteFailsAfterSqlCommit_RetryKeepsFactsAndAddsLateItems()
        {
            const string teamId = "contoso-checkpoint-failure";
            const string channelId = "channel-checkpoint-failure";
            var tokens = new FailingCheckpointStore();
            var current = LastWeekNextDay;
            var message = Message("committed", current, Reaction(current));
            await tokens.SetDeltaToken(teamId, channelId, new TeamChannelDeltaTokenInfo
            {
                Token = "before",
                LastUpdated = LastWeek.UtcDateTime
            });
            tokens.FailWrites = true;

            var first = new ScriptedChannel(info => Read(new List<ChatMessage> { message }, "unwritten"));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => CrawlAndSave(teamId, channelId, first, tokens));
            var committed = await Totals(channelId);
            Assert.AreEqual((1, 1), (committed.Chats, committed.Reactions), "The injected error occurs after SQL commits.");
            Assert.AreEqual("before", (await tokens.GetDeltaToken(teamId, channelId)).Token);

            tokens.FailWrites = false;
            var retry = new ScriptedChannel(info =>
            {
                Assert.AreEqual("before", info.Token);
                return Read(new List<ChatMessage> { Message("unseen", current, Reaction(current)), message }, "after");
            });
            var analysed = await CrawlAndSave(teamId, channelId, retry, tokens);
            var saved = await Totals(channelId);
            Assert.AreEqual((2, 2), (saved.Chats, saved.Reactions));
            CollectionAssert.AreEqual(new[] { "unseen" }, analysed);
            Assert.AreEqual("after", (await tokens.GetDeltaToken(teamId, channelId)).Token);
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task Upgrade_LegacyCheckpointIsKeptOnlyWhenKnown_ButDoesNotBlockNewItems(bool legacyCheckpointAvailable)
        {
            var teamId = "contoso-upgrade-" + legacyCheckpointAvailable;
            var channelId = "channel-upgrade-" + legacyCheckpointAvailable;
            var tokens = new InMemoryTeamChannelDeltaTokenStore();
            var old = Message("legacy", LastWeek);
            var current = Message("post-upgrade", LastWeek.AddMinutes(2), Reaction(LastWeek.AddMinutes(2)));

            // Model an old writer by seeding aggregate facts without a replay boundary or per-item keys.
            using (var db = NewContext())
                await db.Database.ExecuteSqlCommandAsync(@"
INSERT dbo.teams (graph_id, [name], discovered, has_refresh_token)
VALUES (@team, N'Contoso', '20260101', 1);
INSERT dbo.teams_channels (graph_id, [name], team_id) VALUES (@channel, N'General', CONVERT(int, SCOPE_IDENTITY()));
INSERT dbo.teams_channel_stats_log (chats_count, [date], channel_id)
VALUES (1, @date, CONVERT(int, SCOPE_IDENTITY()));",
                    new SqlParameter("@team", teamId), new SqlParameter("@channel", channelId), new SqlParameter("@date", LastWeek.Date));
            if (legacyCheckpointAvailable)
            {
                await tokens.SetDeltaToken(teamId, channelId, new TeamChannelDeltaTokenInfo
                {
                    Token = "legacy",
                    LastUpdated = LastWeek.AddMinutes(1).UtcDateTime
                });
            }

            var history = new ScriptedChannel(info => Read(new List<ChatMessage> { old, current }, "protected"));
            var log = new FakeLoaderClasses.RecordingLogger();
            var first = await CrawlAndSave(teamId, channelId, history, tokens, logger: log);
            Assert.AreEqual(!legacyCheckpointAvailable, log.Entries.Any(e => e.Message.Contains("TeamsChannelReplayLegacyHistoryUnverified")));
            CollectionAssert.AreEqual(legacyCheckpointAvailable ? new[] { "post-upgrade" } : new[] { "legacy", "post-upgrade" }, first);

            await tokens.RemoveDeltaToken(teamId, channelId);
            var complete = new ScriptedChannel(info => Read(new List<ChatMessage>
                { old, current, Message("late", LastWeek.AddMinutes(2)) }, "after-loss"));
            CollectionAssert.AreEqual(new[] { "late" }, await CrawlAndSave(teamId, channelId, complete, tokens));
            var totals = await Totals(channelId);
            Assert.AreEqual(legacyCheckpointAvailable ? 3 : 4, totals.Chats,
                "Where no legacy checkpoint survived, keep the known aggregate and don't invent which historical item it represents.");
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task SqlFactWriteFails_RollsBackReplayClaimsAndKeepsCheckpointUnchanged(bool failMarkerWrite)
        {
            var teamId = failMarkerWrite ? "contoso-marker-rollback" : "contoso-replay-rollback";
            var channelId = failMarkerWrite ? "channel-marker-rollback" : "channel-replay-rollback";
            var tokens = new InMemoryTeamChannelDeltaTokenStore();
            var graph = new ScriptedChannel(info => Read(new List<ChatMessage>
                { Message("retry-after-sql", LastWeek, Reaction(LastWeek)) }, "saved"));

            var table = failMarkerWrite ? "teams_channel_reaction_import_items" : "teams_user_channel_reactions";
            _database.Execute($@"
CREATE TRIGGER dbo.test_reject_replay_reaction ON dbo.{table} AFTER INSERT AS
BEGIN
    IF EXISTS (SELECT 1 FROM inserted AS i INNER JOIN dbo.teams_channels AS c ON c.id = i.channel_id
               WHERE c.graph_id = N'{channelId}')
        THROW 51000, 'Synthetic SQL activity failure.', 1;
END;");
            try
            {
                if (failMarkerWrite)
                {
                    var failure = await Assert.ThrowsExceptionAsync<SqlException>(() => CrawlAndSave(teamId, channelId, graph, tokens));
                    Assert.AreEqual(51000, failure.Number, "The new marker insert fails after EF wrote the facts.");
                }
                else
                {
                    await CrawlAndSave(teamId, channelId, graph, tokens, expectSaved: false);
                }
                var failed = await Totals(channelId);
                Assert.AreEqual((0, 0), (failed.Chats, failed.Reactions));
                Assert.IsNull(await tokens.GetDeltaToken(teamId, channelId));
            }
            finally
            {
                _database.Execute("DROP TRIGGER dbo.test_reject_replay_reaction;");
            }

            CollectionAssert.AreEqual(new[] { "retry-after-sql" }, await CrawlAndSave(teamId, channelId, graph, tokens));
            var saved = await Totals(channelId);
            Assert.AreEqual((1, 1), (saved.Chats, saved.Reactions));
            Assert.AreEqual("saved", (await tokens.GetDeltaToken(teamId, channelId)).Token);
        }

        [TestMethod]
        public async Task AnotherSaveCommitsWhileAnalysisRuns_StaleAggregateDoesNotAdvanceCheckpoint()
        {
            const string teamId = "contoso-overlapping-save";
            const string channelId = "channel-overlapping-save";
            var tokens = new InMemoryTeamChannelDeltaTokenStore();
            // Both writers must meet the same existing SQL channel, not race to create its metadata.
            await CrawlAndSave(teamId, channelId, new ScriptedChannel(info => Read(new List<ChatMessage>(), "empty")), tokens);
            await tokens.RemoveDeltaToken(teamId, channelId);
            var otherTokens = new InMemoryTeamChannelDeltaTokenStore();
            var shared = Message("shared", LastWeek, Reaction(LastWeek));
            var newItem = Message("remaining", LastWeek, Reaction(LastWeek));
            var first = new ScriptedChannel(info => Read(new List<ChatMessage> { shared, newItem }, "first"));
            var prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var inFlight = CrawlAndSave(teamId, channelId, first, tokens, beforeAnalysis: async () =>
            {
                prepared.SetResult(true);
                await resume.Task;
            });

            try
            {
                if (await Task.WhenAny(prepared.Task, inFlight) == inFlight) await inFlight;
                await CrawlAndSave(teamId, channelId, new ScriptedChannel(info =>
                    Read(new List<ChatMessage> { Message("shared", LastWeek, Reaction(LastWeek)) }, "other")), otherTokens);
            }
            finally
            {
                resume.SetResult(true);
            }
            var error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => inFlight);
            StringAssert.Contains(error.Message, "replay items changed during analysis");
            Assert.IsNull(await tokens.GetDeltaToken(teamId, channelId));
            var beforeRetry = await Totals(channelId);
            Assert.AreEqual((1, 1), (beforeRetry.Chats, beforeRetry.Reactions));

            CollectionAssert.AreEqual(new[] { "remaining" }, await CrawlAndSave(teamId, channelId, first, tokens));
            var afterRetry = await Totals(channelId);
            Assert.AreEqual((2, 2), (afterRetry.Chats, afterRetry.Reactions));
        }

        private const string PilotId = "00000000-0000-0000-0000-000000000000";
        private const string OutsiderId = "00000000-0000-0000-0000-000000000001";
        private const string UnresolvedId = "00000000-0000-0000-0000-000000000002";
        private const string PilotUpn = "teams-pilot@contoso.example";
        private const string OutsiderUpn = "teams-outsider@contoso.example";

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ReactionPurge_ErasesOnlyTheOwnersMarkers_AndScopedReplayDoesNotRestoreThem(bool useDbaProcedure)
        {
            var teamId = "contoso-purge-" + Guid.NewGuid().ToString("N");
            var channelId = teamId + "-channel";
            var tokens = new InMemoryTeamChannelDeltaTokenStore();
            var graph = new ScriptedChannel(_ => Read(new List<ChatMessage>
            {
                Message("purge-thread", LastWeek, Reaction(LastWeek), Reaction(LastWeek, OutsiderId), Reaction(LastWeek, UnresolvedId))
            }, "purge-token"));

            await CrawlAndSave(teamId, channelId, graph, tokens);
            var before = await Totals(channelId);
            Assert.AreEqual((1, 2), (before.Chats, before.Reactions),
                "Two resolvable users' actions count; an unresolved actor leaves no fact or marker.");
            var pilotKey = TeamsChannelReplayKey.Reaction(null, "purge-thread", PilotId, "like", LastWeek);
            var outsiderKey = TeamsChannelReplayKey.Reaction(null, "purge-thread", OutsiderId, "like", LastWeek);
            string CountMarkers(string key = null) => $@"
SELECT COUNT(*) FROM dbo.teams_channel_reaction_import_items m
JOIN dbo.teams_channels c ON c.id=m.channel_id WHERE c.graph_id=N'{channelId}'
{(key == null ? "" : $"AND m.item_key = 0x{key}")};";
            Assert.AreEqual(2, _database.Scalar(CountMarkers()));
            Assert.AreEqual(1, _database.Scalar(CountMarkers(outsiderKey)));
            var outsider = (int)_database.Scalar($"SELECT id FROM dbo.users WHERE user_name = '{OutsiderUpn}';");
            if (useDbaProcedure)
            {
                _database.ExecuteScript(ResourceProxy.CreateOrUpdateClean_Data_By_User_StoredProc, quotedIdentifierOn: true);
                _database.Execute($"EXEC dbo.CleanDataByUser @UserId = {outsider};");
            }
            else
            {
                var step = UserScopePurgePlan.Steps.Single(s => s.Table == "teams_user_channel_reactions");
                _database.Execute($@"CREATE TABLE #purge_candidates (user_id int NOT NULL PRIMARY KEY);
INSERT #purge_candidates VALUES ({outsider});
DECLARE @window int = 20000, @batch int = 4000;
{UserScopePurgeEngine.BuildWindowSql(step, "int", hasAfter: false)}");
            }

            Assert.AreEqual(0, _database.Scalar(CountMarkers(outsiderKey)), "Purging the reaction erases its digest.");
            Assert.AreEqual(1, _database.Scalar(CountMarkers(pilotKey)), "Another user's replay marker remains.");
            var afterPurge = await Totals(channelId);
            Assert.AreEqual((1, 1), (afterPurge.Chats, afterPurge.Reactions));
            Assert.AreEqual(before.ChatsByDay[LastWeek.Date], afterPurge.ChatsByDay[LastWeek.Date]);

            await tokens.RemoveDeltaToken(teamId, channelId);
            var pilotScope = TestUserScopes.OfMembers((PilotId, PilotUpn, PilotUpn));
            Assert.AreEqual(0, (await CrawlAndSave(teamId, channelId, graph, tokens, scope: pilotScope)).Count,
                "The independent message marker also survived purge.");
            Assert.AreEqual(1, (await Totals(channelId)).Reactions, "Full replay while out of scope restores nothing.");
            Assert.AreEqual(0, _database.Scalar(CountMarkers(outsiderKey)));

            await tokens.RemoveDeltaToken(teamId, channelId);
            await CrawlAndSave(teamId, channelId, graph, tokens);
            var afterReinclusion = await Totals(channelId);
            Assert.AreEqual((1, 2), (afterReinclusion.Chats, afterReinclusion.Reactions),
                "An eligible full read after re-inclusion may import the erased reaction as a new fact.");
            await tokens.RemoveDeltaToken(teamId, channelId);
            await CrawlAndSave(teamId, channelId, graph, tokens);
            Assert.AreEqual(2, (await Totals(channelId)).Reactions, "The new fact is protected on subsequent retries.");
        }

        private static ChatMessage Message(string id, DateTimeOffset created, params ChatMessageReaction[] reactions) => new ChatMessage
        {
            Id = id,
            CreatedDateTime = created,
            From = new ChatMessageFromIdentitySet { User = new Identity { Id = PilotId } },
            Body = new ItemBody { Content = "Synthetic message text", ContentType = BodyType.Text },
            Replies = new List<ChatMessage>(),
            Reactions = reactions.ToList(),
        };

        private static ChatMessageReaction Reaction(DateTimeOffset created, string actorId = PilotId) => new ChatMessageReaction
        {
            ReactionType = "like",
            CreatedDateTime = created,
            User = new ChatMessageReactionIdentitySet { User = new Identity { Id = actorId } },
        };

        private static ChannelRootMessagesPageResult Read(List<ChatMessage> messages, string token) => new ChannelRootMessagesPageResult
        {
            Messages = messages,
            Deltalink = $"https://graph.microsoft.com/v1.0/teams/t/channels/c/messages/delta?$deltatoken={token}",
            Completed = true,
        };

        /// <summary>One cycle of the crawl for one channel, as <c>O365Team.LoadTeamFull</c> and the Teams importer run it.</summary>
        /// <returns>The messages whose text was handed to Azure AI Language.</returns>
        private static async Task<List<string>> CrawlAndSave(string teamId, string channelId, IChannelMessagesPageReader graph,
            ITeamChannelDeltaTokenStore tokens, bool expectSaved = true, ILogger logger = null, Func<Task> beforeAnalysis = null,
            UserImportScope scope = null, TeamsChannelBudgetProgress budget = null)
        {
            var channel = new ChannelWithReactions { Id = channelId, DisplayName = "Contoso Καλημέρα" };
            var team = new O365Team { Id = teamId, DisplayName = "Contoso", HasRefreshToken = true, Channels = new List<ChannelWithReactions> { channel } };

            team.ChannelBudgetProgress = budget;
            var source = new ChannelReadThroughLoader(graph, tokens, budget?.Pages);
            await new TeamsChannelCrawler(source, budget).PopulateNewMessagesAndReactions(team.Channels, team.Id, team.PendingChannelDeltaTokenCommits);

            var users = new StubGraphHandler()
                .Json("/users/" + PilotId, JsonConvert.SerializeObject(new { id = PilotId, userPrincipalName = PilotUpn }))
                .Json("/users/" + OutsiderId, JsonConvert.SerializeObject(new { id = OutsiderId, userPrincipalName = OutsiderUpn }));
            var context = new TeamsLoadContext(StubGraphHandler.Client(users)) { UserScope = scope ?? UserImportScope.Unfiltered };
            ChannelMessageScopeRules.RestrictToUserScope(channel, context.UserScope);
            await team.ProcessAllReactionsFromMessages(context, channel);

            var cognitive = new AnalysedMessages(beforeAnalysis);
            using (var db = NewContext())
            {
                await db.Database.Connection.OpenAsync();
                try
                {
                    await db.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction, "EXECUTE AS USER = N'contoso_runtime';");
                    using (var store = new SqlTeamsPersistenceStore(new TeamsAndCallsDBLookupManager(db)))
                    {
                        Assert.AreEqual(expectSaved, await team.SaveToSQL(store, cognitive, tokens, logger ?? NullLogger.Instance) != null);
                    }
                }
                finally
                {
                    await db.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction, "REVERT;");
                }
            }
            return cognitive.MessageIds;
        }

        private static async Task<(int Chats, int Reactions, Dictionary<DateTime, int> ChatsByDay)> Totals(string channelId)
        {
            using (var db = NewContext())
            {
                var channel = await db.TeamChannels.AsNoTracking().SingleAsync(c => c.GraphID == channelId);
                var stats = await db.TeamChannelStats.AsNoTracking().Where(s => s.ChannelID == channel.ID).ToListAsync();
                var reactions = await db.TeamsUserReactions.CountAsync(r => r.ChannelID == channel.ID);
                return (stats.Sum(s => s.ChatsCount ?? 0), reactions, stats.GroupBy(s => s.Date.Date).ToDictionary(g => g.Key, g => g.Sum(s => s.ChatsCount ?? 0)));
            }
        }

        private sealed class ScriptedChannel : IChannelMessagesPageReader
        {
            private readonly Func<TeamChannelDeltaTokenInfo, ChannelRootMessagesPageResult> _root;

            public ScriptedChannel(Func<TeamChannelDeltaTokenInfo, ChannelRootMessagesPageResult> root) { _root = root; }

            public Dictionary<string, List<ChatMessage>> Replies { get; } = new Dictionary<string, List<ChatMessage>>(StringComparer.Ordinal);
            public HashSet<string> IncompleteReplies { get; } = new HashSet<string>(StringComparer.Ordinal);

            public Task<ChannelRootMessagesPageResult> LoadRootMessages(string teamId, string channelId, TeamChannelDeltaTokenInfo channelDeltaInfo)
                => Task.FromResult(_root(channelDeltaInfo));

            public Task<ChannelRepliesPageResult> LoadReplies(string teamId, string channelId, string messageId)
                => Task.FromResult(new ChannelRepliesPageResult
                {
                    Replies = Replies.TryGetValue(messageId, out var replies) ? replies.ToList() : new List<ChatMessage>(),
                    Completed = !IncompleteReplies.Contains(messageId),
                });
        }

        private sealed class FailingCheckpointStore : ITeamChannelDeltaTokenStore
        {
            private readonly InMemoryTeamChannelDeltaTokenStore _inner = new InMemoryTeamChannelDeltaTokenStore();
            public bool FailWrites { get; set; }

            public Task<TeamChannelDeltaTokenInfo> GetDeltaToken(string teamId, string channelId) => _inner.GetDeltaToken(teamId, channelId);
            public Task RemoveDeltaToken(string teamId, string channelId) => _inner.RemoveDeltaToken(teamId, channelId);
            public Task SetDeltaToken(string teamId, string channelId, TeamChannelDeltaTokenInfo info) => FailWrites
                ? throw new InvalidOperationException("Synthetic state write failure.")
                : _inner.SetDeltaToken(teamId, channelId, info);
        }

        private sealed class ChannelReadThroughLoader : IChannelMessagesSourceLoader
        {
            private readonly ChannelMessagesLoader _loader;

            public ChannelReadThroughLoader(IChannelMessagesPageReader graph, ITeamChannelDeltaTokenStore tokens, TeamsChannelPageBudget pages = null)
            {
                _loader = pages == null ? new ChannelMessagesLoader(graph, tokens, NullLogger.Instance)
                    : new ChannelMessagesLoader((GraphChannelMessagesPageReader)graph, tokens, NullLogger.Instance, pages);
            }

            public Task<TeamChannelDeltaTokenInfo> LoadMessagesAndReactions(ChannelWithReactions channel, string teamId)
                => _loader.LoadTeamMessagesAndReplies(channel, teamId);
        }

        /// <summary>Daily counts as the real loader makes them, recording each message it would send to Azure AI Language.</summary>
        private sealed class AnalysedMessages : ITeamsCognitiveStatsLoader
        {
            private readonly Func<Task> _beforeAnalysis;
            public AnalysedMessages(Func<Task> beforeAnalysis) => _beforeAnalysis = beforeAnalysis;
            public List<string> MessageIds { get; } = new List<string>();

            public async Task<List<MessageCognitiveStats>> LoadStats(ChannelWithReactions channel, ILogger logger)
            {
                if (_beforeAnalysis != null) await _beforeAnalysis();
                MessageIds.AddRange(channel.Messages.Select(m => m.Id));
                return channel.Messages.GetUniqueDates()
                    .Select(day =>
                    {
                        var messages = channel.Messages.GetByDate(day).Count;
                        return new MessageCognitiveStats(channel, day) { ChatsCount = messages, ScoredMessagesCount = messages, Sentiment = 0.5 };
                    })
                    .ToList();
            }
        }

        #endregion

        #region Per-Team logs: one query each, not one per person (R8-5)

        /// <summary>
        /// Regression: whether each member was already logged today was one query per member, comparing the date's year, month and
        /// day - which no index can seek - so each read the member's whole membership history. Now it is one query per Team, and a
        /// person is still logged once a day: on a repeat crawl, when listed twice, and when SQL meets them for the first time.
        /// </summary>
        [TestMethod]
        public async Task SaveMembers_ReadsTodaysMembershipOnceForTheTeam_AndLogsEachPersonOncePerDay()
        {
            var suffix = Guid.NewGuid().ToString("N");
            string Upn(string who) => $"{who}.{suffix}@contoso.com";
            var source = new O365Team { Id = "team-" + suffix, DisplayName = "Contoso Καλημέρα" };
            var today = DateTime.UtcNow.Date;

            int teamDbId;
            using (var db = NewContext())
            {
                var team = new TeamDefinition { GraphID = source.Id, Name = source.DisplayName, FirstDiscovered = today.AddDays(-30) };
                var known = new[] { "logged-today", "not-yet-today", "history-only" }.Select(who => new Common.Entities.User { UserPrincipalName = Upn(who) }).ToList();
                db.Teams.Add(team);
                db.users.AddRange(known);
                await db.SaveChangesAsync();
                foreach (var daysAgo in Enumerable.Range(1, 30))
                {
                    db.TeamMembershipLogs.AddRange(known.Select(u => new TeamMembershipLog { TeamID = team.ID, UserID = u.ID, Date = today.AddDays(-daysAgo) }));
                }

                // A crawl earlier today already logged this one.
                db.TeamMembershipLogs.Add(new TeamMembershipLog { TeamID = team.ID, UserID = known[0].ID, Date = today });
                await db.SaveChangesAsync();
                teamDbId = team.ID;
            }

            var members = new[] { "logged-today", "not-yet-today", "history-only", "not-yet-today", "new-to-sql" }
                .Select(who => new BaseUser { UserPrincipalName = Upn(who) }).ToList();
            for (var crawl = 1; crawl <= 2; crawl++)
            {
                var queries = await RecordQueries(async db =>
                {
                    using (var store = new SqlTeamsPersistenceStore(new TeamsAndCallsDBLookupManager(db)))
                    {
                        var team = await store.GetOrCreateTeam(source);
                        await store.SaveMembers(members, source);
                        await store.SaveChanges(source, team);
                    }
                });
                Assert.AreEqual(1, queries.Count(q => IsSelectFrom(q, "team_membership_log")), $"Crawl {crawl}: one membership query for the Team, not one per member.");
            }

            using (var db = NewContext())
            {
                var loggedToday = await db.TeamMembershipLogs.Where(m => m.TeamID == teamDbId && m.Date == today).Select(m => m.User.UserPrincipalName).ToListAsync();
                CollectionAssert.AreEquivalent(new[] { Upn("logged-today"), Upn("not-yet-today"), Upn("history-only"), Upn("new-to-sql") }, loggedToday,
                    "Everyone is logged today exactly once, after two crawls and one person listed twice.");
                Assert.AreEqual(90, await db.TeamMembershipLogs.CountAsync(m => m.TeamID == teamDbId && m.Date < today), "Earlier days are untouched.");
            }
        }

        [TestMethod]
        public async Task SaveMembers_BoundsColdLookupsAndReusesTheChunkCache()
        {
            var suffix = Guid.NewGuid().ToString("N");
            string Upn(int i) => $"batched-{i}-{suffix}@contoso.example";
            var source = new O365Team { Id = "team-" + suffix, DisplayName = "Contoso" };
            const int count = 276;
            List<int> ids;
            using (var db = NewContext())
            {
                var users = Enumerable.Range(0, count)
                    .Select(i => new Common.Entities.User { UserPrincipalName = Upn(i), AccountEnabled = i != 0 }).ToList();
                db.users.AddRange(users);
                await db.SaveChangesAsync();
                ids = users.Select(user => user.ID).ToList();
            }

            var members = Enumerable.Range(0, count).Select(i => new BaseUser { UserPrincipalName = Upn(i) }).ToList();
            members.Add(new BaseUser { UserPrincipalName = " " + Upn(0).ToUpperInvariant() + " " });
            int teamId = 0;
            var queries = await RecordQueries(async db =>
            {
                using (var store = new SqlTeamsPersistenceStore(new TeamsAndCallsDBLookupManager(db)))
                {
                    var team = await store.GetOrCreateTeam(source);
                    teamId = team.ID;
                    await store.SaveMembers(members, source);
                    await store.SaveChanges(source, team);
                    members.Reverse();
                    await store.SaveMembers(members, source);
                    await store.SaveChanges(source, team);
                }
            });

            var userQueries = queries.Where(sql => IsSelectFrom(sql, "users")).ToList();
            Assert.IsTrue(userQueries.Count > 0 && userQueries.Count <= 9,
                $"Cold names require at most nine user reads and a warm repeat requires none; got {userQueries.Count}.");
            Assert.IsFalse(userQueries.Any(sql => sql.Contains(suffix)), "UPNs must be passed as parameters, not embedded in SQL text.");
            using (var db = NewContext())
            {
                var saved = await db.TeamMembershipLogs.Where(row => row.TeamID == teamId).Select(row => row.UserID).ToListAsync();
                CollectionAssert.AreEquivalent(ids, saved, "Membership keeps the mapped rows, including a disabled user, and does not duplicate case/space variants.");
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task SaveMembers_DoesNotUseLookaheadPastAnImplicitSave(bool failSpeculativeRead)
        {
            var suffix = Guid.NewGuid().ToString("N");
            string Upn(string alias) => $"{alias}-{suffix}@contoso.example";
            var source = new O365Team { Id = "team-" + suffix, DisplayName = "Contoso" };
            var existing = Enumerable.Range(0, 18).Select(i => new Common.Entities.User { UserPrincipalName = Upn("known" + i) }).ToList();
            var original = new Common.Entities.User { UserPrincipalName = Upn("target") };
            var replacement = new Common.Entities.User { UserPrincipalName = Upn("replacement") };
            using (var db = NewContext())
            {
                db.users.AddRange(existing.Concat(new[] { original, replacement }));
                await db.SaveChangesAsync();
            }

            using (var db = NewContext())
            using (var store = new SqlTeamsPersistenceStore(new TeamsAndCallsDBLookupManager(db)))
            {
                var team = await store.GetOrCreateTeam(source);
                var members = existing.Select(user => new BaseUser { UserPrincipalName = user.UserPrincipalName }).ToList();
                members.Add(new BaseUser { UserPrincipalName = Upn("not-in-sql") });
                members.Add(new BaseUser { UserPrincipalName = Upn("target") });

                var context = ((IObjectContextAdapter)db).ObjectContext;
                void ExchangeNames(object sender, EventArgs args)
                {
                    context.SavingChanges -= ExchangeNames;
                    using (var writer = NewContext())
                    {
                        writer.Database.ExecuteSqlCommand(
                            "UPDATE dbo.users SET user_name = @p0 WHERE id = @p1; UPDATE dbo.users SET user_name = @p2 WHERE id = @p3;",
                            Upn("retired"), original.ID, Upn("target"), replacement.ID);
                    }
                }

                context.SavingChanges += ExchangeNames;
                var failure = new MemberBatchFailure(_catalog);
                if (failSpeculativeRead) DbInterception.Add(failure);
                try
                {
                    await store.SaveMembers(members, source);
                }
                finally
                {
                    if (failSpeculativeRead) DbInterception.Remove(failure);
                }
                if (failSpeculativeRead) Assert.AreEqual(1, failure.Count, "The batched read failed, not the individual fallbacks.");
                Assert.AreEqual(existing.Count, await db.TeamMembershipLogs.CountAsync(row => row.TeamID == team.ID),
                    "The newly created user still flushes only the earlier membership rows.");
                await store.SaveChanges(source, team);
                var ids = await db.TeamMembershipLogs.Where(row => row.TeamID == team.ID).Select(row => row.UserID).ToListAsync();
                Assert.IsTrue(ids.Contains(replacement.ID), "The lookup after the implicit save observes the concurrent rename.");
                Assert.IsFalse(ids.Contains(original.ID), "It must not use a result read before the save.");
            }
        }

        [TestMethod]
        public async Task SaveMembers_StillResolvesLegacyDuplicatesToLowestId()
        {
            var suffix = Guid.NewGuid().ToString("N");
            string Upn(string alias) => $"{alias}-{suffix}@contoso.example";
            var source = new O365Team { Id = "team-" + suffix, DisplayName = "Contoso" };
            using (var db = NewContext())
            using (var transaction = db.Database.BeginTransaction())
            using (var store = new SqlTeamsPersistenceStore(new TeamsAndCallsDBLookupManager(db)))
            {
                // Emulate a legacy database where the unique index is missing, only inside this rolled-back fixture.
                await UpnLookupVarcharParameterTests.DropUniqueUserNameIndexAsync(db);
                Task<int> Insert(string upn) => db.Database.SqlQuery<int>(
                    "INSERT INTO dbo.users (user_name) OUTPUT INSERTED.id VALUES (@p0)", upn).SingleAsync();
                var firstExact = await Insert(Upn("exact"));
                var laterExact = await Insert(Upn("exact"));
                var firstVariant = await Insert(Upn("variant").ToUpperInvariant());
                var laterVariant = await Insert(Upn("variant"));
                var members = new List<BaseUser> { new BaseUser { UserPrincipalName = Upn("exact") } };
                for (var i = 0; i < 18; i++)
                {
                    var upn = Upn("known" + i);
                    await Insert(upn);
                    members.Add(new BaseUser { UserPrincipalName = upn });
                }
                members.Add(new BaseUser { UserPrincipalName = Upn("variant") });

                var team = await store.GetOrCreateTeam(source);
                await store.SaveMembers(members, source);
                await store.SaveChanges(source, team);
                var ids = await db.TeamMembershipLogs.Where(row => row.TeamID == team.ID).Select(row => row.UserID).ToListAsync();
                CollectionAssert.Contains(ids, firstExact);
                CollectionAssert.Contains(ids, firstVariant);
                CollectionAssert.DoesNotContain(ids, laterExact);
                CollectionAssert.DoesNotContain(ids, laterVariant);
                transaction.Rollback();
            }
        }

        /// <summary>
        /// Owners and each channel's tabs follow the same rule: one query for the Team's owners and one for a channel's tabs logged
        /// today - not one per owner and per tab - and nothing is recorded twice when the Team is saved again.
        /// </summary>
        [TestMethod]
        public async Task SaveOwnersAndChannelTabs_ReadWhatIsRecordedOnceForTheTeamOrChannel_AndRecordNothingTwice()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var source = new O365Team { Id = "team-" + suffix, DisplayName = "Contoso" };
            var owners = Enumerable.Range(1, 3).Select(i => new Microsoft.Graph.Models.User { UserPrincipalName = $"owner{i}.{suffix}@contoso.com" }).ToList();
            owners.Add(owners[0]);
            var channel = new ChannelWithReactions
            {
                Id = "channel-" + suffix,
                DisplayName = "Καλημέρα κόσμε",
                Tabs = Enumerable.Range(1, 3).Select(i => new TeamsTab { Id = $"tab{i}-{suffix}", DisplayName = "Contoso Καλημέρα " + i, WebUrl = "https://contoso.example/" + i }).ToList(),
            };

            for (var save = 1; save <= 2; save++)
            {
                var queries = await RecordQueries(async db =>
                {
                    using (var store = new SqlTeamsPersistenceStore(new TeamsAndCallsDBLookupManager(db)))
                    {
                        var team = await store.GetOrCreateTeam(source);
                        await store.SaveOwners(owners, team);
                        await store.SaveChannel(channel, team);
                        await store.SaveChanges(source, team);
                    }
                });
                Assert.AreEqual(1, queries.Count(q => IsSelectFrom(q, "team_owners")), $"Save {save}: one owners query for the Team.");
                Assert.AreEqual(save == 1 ? 0 : 1, queries.Count(q => IsSelectFrom(q, "teams_channel_tabs_log")),
                    $"Save {save}: a channel new to SQL has no tabs logged; a known one costs one query, not one per tab.");
            }

            using (var db = NewContext())
            {
                var team = await db.Teams.AsNoTracking().SingleAsync(t => t.GraphID == source.Id);
                var savedChannel = await db.TeamChannels.AsNoTracking().SingleAsync(c => c.GraphID == channel.Id);
                Assert.AreEqual(3, await db.TeamOwners.CountAsync(o => o.TeamID == team.ID), "Each owner once, though listed twice and saved twice.");
                Assert.AreEqual(3, await db.ChannelTabLogs.CountAsync(t => t.ChannelID == savedChannel.ID), "Each tab once today, though saved twice.");
            }
        }

        private static bool IsSelectFrom(string sql, string table)
            => sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && sql.IndexOf($"[dbo].[{table}]", StringComparison.OrdinalIgnoreCase) >= 0;

        private sealed class MemberBatchFailure : DbCommandInterceptor
        {
            private readonly string _catalog;

            public MemberBatchFailure(string catalog) { _catalog = catalog; }

            public int Count { get; private set; }

            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> interceptionContext)
            {
                if (string.Equals(command.Connection?.Database, _catalog, StringComparison.OrdinalIgnoreCase)
                    && command.Parameters.Count > 1 && IsSelectFrom(command.CommandText, "users"))
                {
                    Count++;
                    interceptionContext.Exception = new RetryLimitExceededException("Synthetic retry limit for member read-ahead.");
                }
            }
        }

        /// <summary>Runs <paramref name="work"/> on a new context and returns every reader command it sent to this test's database.</summary>
        private static async Task<List<string>> RecordQueries(Func<AnalyticsEntitiesContext, Task> work)
        {
            var recorder = new CommandRecorder(_catalog);
            DbInterception.Add(recorder);
            try
            {
                using (var db = NewContext())
                {
                    await work(db);
                }
            }
            finally
            {
                DbInterception.Remove(recorder);
            }
            return recorder.Commands;
        }

        private sealed class CommandRecorder : DbCommandInterceptor
        {
            private readonly string _catalog;

            public CommandRecorder(string catalog) { _catalog = catalog; }

            public List<string> Commands { get; } = new List<string>();

            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> interceptionContext)
            {
                if (string.Equals(command.Connection?.Database, _catalog, StringComparison.OrdinalIgnoreCase))
                {
                    lock (Commands)
                    {
                        Commands.Add(command.CommandText);
                    }
                }
            }
        }

        #endregion
    }
}
