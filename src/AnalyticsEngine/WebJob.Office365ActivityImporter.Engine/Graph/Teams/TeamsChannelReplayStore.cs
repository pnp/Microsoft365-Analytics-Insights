using Common.Entities;
using Common.Entities.Entities.Teams;
using Common.Entities.Teams;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Graph.Models;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Entities;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Teams
{
    /// <summary>Filters already committed items before analysis, then claims the new keys in the fact transaction.</summary>
    internal sealed class TeamsChannelReplayStore
    {
        private const int KeyBatchSize = 4000;
        private readonly AnalyticsEntitiesContext _db;
        private readonly List<PreparedChannel> _prepared = new List<PreparedChannel>();

        public TeamsChannelReplayStore(AnalyticsEntitiesContext db) => _db = db;

        public async Task Prepare(O365Team team, IReadOnlyDictionary<string, TeamChannel> sqlChannels, ILogger logger)
        {
            _prepared.Clear();
            var channels = team.Channels.Where(c => c.HasImportRead).ToList();
            if (channels.Count == 0) return;

            // Only metadata is pending here. New channels need their durable SQL IDs before replay lookup.
            if (channels.Any(c => !sqlChannels[c.Id].IsSavedToDB))
                await _db.SaveChangesAsync();

            var reactions = team.AllReactions.ToLookup(r => r.ChannelId, StringComparer.Ordinal);
            var discardedReactions = new HashSet<UserReaction>();
            foreach (var channel in channels)
            {
                var channelId = sqlChannels[channel.Id].ID;
                var boundary = await _db.Database.SqlQuery<ReplayBoundary>(@"
SELECT CAST(CASE WHEN b.channel_id IS NULL THEN 0 ELSE 1 END AS bit) AS Established,
       b.legacy_counted_through_utc AS LegacyFloor,
       CAST(CASE WHEN b.channel_id IS NULL AND @floor IS NULL AND
           (EXISTS (SELECT 1 FROM dbo.teams_channel_stats_log AS s WHERE s.channel_id = @channel)
            OR EXISTS (SELECT 1 FROM dbo.teams_user_channel_reactions AS r WHERE r.channel_id = @channel))
           THEN 1 ELSE 0 END AS bit) AS UnverifiedHistory
FROM (VALUES (@channel)) AS c(id)
LEFT JOIN dbo.teams_channel_import_boundaries AS b ON b.channel_id = c.id;",
                    ChannelParam(channelId), FloorParam(channel.ReadFromCheckpointUtc)).SingleAsync();
                var floor = boundary.Established ? boundary.LegacyFloor : channel.ReadFromCheckpointUtc;
                if (boundary.UnverifiedHistory)
                    logger.LogWarning("TeamsChannelReplayLegacyHistoryUnverified: existing aggregates have no legacy checkpoint. Historical overlap cannot be identified; unseen source items will be imported and protected on subsequent retries.");

                var candidates = new HashSet<string>(StringComparer.Ordinal);
                var messages = new List<(ChatMessage Item, string Key)>();
                foreach (var message in channel.Messages)
                {
                    // Do not claim a tombstone or other undated result as a counted message.
                    if (!message.CreatedDateTime.HasValue || message.CreatedDateTime.Value.UtcDateTime <= floor) continue;
                    channel.ImportScope.ReplyParents.TryGetValue(message, out var parentId);
                    var key = TeamsChannelReplayKey.Message(parentId, message.Id);
                    if (candidates.Add(key)) messages.Add((message, key));
                }

                var channelReactions = new List<UserReaction>();
                foreach (var reaction in reactions[channel.Id])
                {
                    if (reaction.ReplayKey == null)
                        throw new InvalidOperationException("A Teams channel reaction has no source replay identity.");
                    if (reaction.ReplayCreatedUtc <= floor || !candidates.Add(reaction.ReplayKey))
                        discardedReactions.Add(reaction);
                    else
                        channelReactions.Add(reaction);
                }

                var reactionKeys = new HashSet<string>(channelReactions.Select(r => r.ReplayKey), StringComparer.Ordinal);
                foreach (var batch in Batches(candidates.ToList()))
                {
                    var seen = await _db.Database.SqlQuery<byte[]>(@"
SELECT i.item_key
FROM OPENJSON(@messageKeys) AS k
INNER LOOP JOIN dbo.teams_channel_import_items AS i
  ON i.channel_id = @channel AND i.item_key = CONVERT(binary(32), k.value, 2)
UNION ALL
SELECT i.item_key
FROM OPENJSON(@reactionKeys) AS k
INNER LOOP JOIN dbo.teams_channel_reaction_import_items AS i
  ON i.channel_id = @channel AND i.item_key = CONVERT(binary(32), k.value, 2);",
                        ChannelParam(channelId),
                        KeyParam("@messageKeys", batch.Where(key => !reactionKeys.Contains(key))),
                        KeyParam("@reactionKeys", batch.Where(reactionKeys.Contains))).ToListAsync();
                    foreach (var key in seen) candidates.Remove(TeamsChannelReplayKey.ToHex(key));
                }

                channel.Messages = messages.Where(m => candidates.Contains(m.Key)).Select(m => m.Item).ToList();
                foreach (var reaction in channelReactions)
                    if (!candidates.Contains(reaction.ReplayKey)) discardedReactions.Add(reaction);
                _prepared.Add(new PreparedChannel(channelId, floor, messages.Where(m => candidates.Contains(m.Key)).Select(m => m.Key).ToList()));
            }
            team.AllReactions.RemoveAll(discardedReactions.Contains);
        }

        internal async Task ClaimReactions(List<(TeamsUserReaction Fact, string Key)> claims)
        {
            if (claims.Count == 0) return;
            if (_db.Database.CurrentTransaction == null)
                throw new InvalidOperationException("Teams reaction replay claims require the fact transaction.");

            // Claim after EF assigns fact IDs, under the same channel locks. An overlapping claim fails the
            // unique key and rolls back both fact writes and message claims, before publishing the checkpoint.
            for (var start = 0; start < claims.Count; start += KeyBatchSize)
            {
                var batch = claims.Skip(start).Take(KeyBatchSize).Select(item => new
                {
                    fact = item.Fact.ID,
                    key = item.Key
                });
                var inserted = await _db.Database.SqlQuery<int>(@"
INSERT dbo.teams_channel_reaction_import_items (channel_id, item_key, reaction_fact_id)
SELECT r.channel_id, CONVERT(binary(32), k.item_key, 2), r.id
FROM OPENJSON(@keys) WITH (fact_id int '$.fact', item_key varchar(64) '$.key') AS k
INNER LOOP JOIN dbo.teams_user_channel_reactions AS r ON r.id = k.fact_id;
SELECT @@ROWCOUNT;",
                    new SqlParameter("@keys", SqlDbType.NVarChar, -1) { Value = JsonConvert.SerializeObject(batch) }).SingleAsync();
                if (inserted != Math.Min(KeyBatchSize, claims.Count - start))
                    throw new InvalidOperationException("Teams reaction replay claims did not match the persisted facts.");
            }
        }

        public async Task<ITeamsActivityTransaction> Begin()
        {
            if (_prepared.Count == 0) return null;

            // Never hold SQL locks during Graph or AI calls. If another save claimed anything after
            // preparation, fail this save and let the next crawl compute its aggregates from the remaining items.
            var transaction = _db.Database.BeginTransaction();
            try
            {
                foreach (var channel in _prepared.OrderBy(c => c.Id))
                {
                    await _db.Database.ExecuteSqlCommandAsync(@"
DECLARE @locked int;
SELECT @locked = id FROM dbo.teams_channels WITH (UPDLOCK, HOLDLOCK) WHERE id = @channel;
IF @locked IS NULL THROW 51000, 'Teams channel activity could not lock the channel for saving.', 1;

IF NOT EXISTS (SELECT 1 FROM dbo.teams_channel_import_boundaries WHERE channel_id = @channel)
    INSERT dbo.teams_channel_import_boundaries (channel_id, legacy_counted_through_utc) VALUES (@channel, @floor);
ELSE IF NOT EXISTS (
    SELECT 1 FROM dbo.teams_channel_import_boundaries WHERE channel_id = @channel
    AND (legacy_counted_through_utc = @floor OR (legacy_counted_through_utc IS NULL AND @floor IS NULL))
)
    THROW 51000, 'Teams channel replay boundary changed during analysis. Retry the channel read.', 1;",
                        ChannelParam(channel.Id), FloorParam(channel.Floor));

                    foreach (var batch in Batches(channel.Keys))
                    {
                        var saved = await _db.Database.SqlQuery<int>(@"
INSERT dbo.teams_channel_import_items (channel_id, item_key)
SELECT @channel, CONVERT(binary(32), k.value, 2)
FROM OPENJSON(@keys) AS k
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.teams_channel_import_items AS i
    WHERE i.channel_id = @channel AND i.item_key = CONVERT(binary(32), k.value, 2)
);
SELECT @@ROWCOUNT;",
                            ChannelParam(channel.Id), KeyParam("@keys", batch)).SingleAsync();
                        if (saved != batch.Count)
                            throw new InvalidOperationException("Teams channel replay items changed during analysis. Retry the channel read.");
                    }
                }

                return new FactTransaction(transaction);
            }
            catch
            {
                transaction.Dispose();
                throw;
            }
        }

        private static SqlParameter ChannelParam(int id) => new SqlParameter("@channel", id);
        private static SqlParameter FloorParam(DateTime? utc) => new SqlParameter("@floor", SqlDbType.DateTime2) { Scale = 7, Value = (object)utc ?? DBNull.Value };
        private static SqlParameter KeyParam(string parameter, IEnumerable<string> keys)
            => new SqlParameter(parameter, SqlDbType.NVarChar, -1) { Value = JsonConvert.SerializeObject(keys) };

        private static IEnumerable<List<string>> Batches(List<string> keys)
        {
            for (var start = 0; start < keys.Count; start += KeyBatchSize)
                yield return keys.GetRange(start, Math.Min(KeyBatchSize, keys.Count - start));
        }

        private sealed class ReplayBoundary
        {
            public bool Established { get; set; }
            public bool UnverifiedHistory { get; set; }
            public DateTime? LegacyFloor { get; set; }
        }

        private sealed class PreparedChannel
        {
            public PreparedChannel(int id, DateTime? floor, List<string> keys) { Id = id; Floor = floor; Keys = keys; }
            public int Id { get; }
            public DateTime? Floor { get; }
            public List<string> Keys { get; }
        }

        private sealed class FactTransaction : ITeamsActivityTransaction
        {
            private readonly DbContextTransaction _transaction;
            public FactTransaction(DbContextTransaction transaction) => _transaction = transaction;
            public void Commit() => _transaction.Commit();
            public void Dispose() => _transaction.Dispose();
        }
    }
}
