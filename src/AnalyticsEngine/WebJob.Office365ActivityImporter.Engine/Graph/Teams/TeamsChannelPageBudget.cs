using Common.Entities.State;
using DataUtils;
using Microsoft.Extensions.Logging;
using Microsoft.Graph.Models.ODataErrors;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Teams
{
    /// <summary>
    /// One allowance for one Team's sequential channel walk. A root page is saved as activity immediately
    /// with this cycle's replies. Only its outstanding thread IDs and Graph links need to cross cycles.
    /// </summary>
    internal sealed class TeamsChannelPageBudget
    {
        private readonly IKeyValueStore _store;
        private readonly ILogger _logger;
        private readonly Dictionary<string, Position> _paused = new Dictionary<string, Position>(StringComparer.Ordinal);
        private readonly List<string> _finished = new List<string>();

        internal TeamsChannelPageBudget(IKeyValueStore store, int limit, ILogger logger)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            Limit = limit > 0 ? limit : throw new ArgumentOutOfRangeException(nameof(limit));
        }

        internal int Limit { get; }
        internal int MessagePages { get; private set; }
        internal int ReplyPages { get; private set; }
        internal int PausedCount => _paused.Count;
        internal bool Exhausted => MessagePages + ReplyPages >= Limit;
        internal bool Deferred(string channelId) => _paused.ContainsKey(channelId);

        internal async Task<TeamChannelDeltaTokenInfo> ReadChannel(GraphChannelMessagesPageReader graph,
            ITeamChannelDeltaTokenStore tokens, ChannelWithReactions channel, string teamId)
        {
            var key = PersistedTeamChannelDeltaTokenStore.KeyFor(teamId, channel.Id);
            var checkpointRead = tokens.GetDeltaToken(teamId, channel.Id);
            var progressRead = _store.GetStringAsync(key);
            await Task.WhenAll(checkpointRead, progressRead);
            var checkpoint = await checkpointRead;
            var raw = await progressRead;
            var position = Resume(raw, checkpoint);

            var scope = new ChannelMessageScope();
            var roots = 0;
            var replies = 0;
            var storedRoot = position.NextRoot;
            var storedReply = position.NextReply;
            while (!Exhausted && !position.Complete)
            {
                // Charge attempts, not just successes. A rejected token, probe, fallback or a remint
                // retry cannot bypass the limit. The SDK's own transport retries are one page request.
                if (position.Parents.Count != 0)
                {
                    if (replies == TeamsCrawlPagingPolicy.MaxRepliesPerMessage) break;
                    string parent = position.Parents.Peek();
                    ReplyPages++;
                    try
                    {
                        var page = await graph.ReadReplies(teamId, channel.Id, parent, position.NextReply);
                        if (page?.Value == null) throw new GraphPageWithoutValueException(ReplyPages);
                        if (!Fits(replies, page.Value.Count, TeamsCrawlPagingPolicy.MaxRepliesPerMessage)) break;
                        foreach (var reply in page.Value)
                            ChannelMessageScopeRules.AddMessage(scope, reply, parent, checkpoint?.LastUpdated);
                        replies += page.Value.Count;
                        position.NextReply = graph.Next(position.NextReply, page.OdataNextLink);
                        if (position.NextReply == null)
                        {
                            position.Parents.Dequeue();
                            replies = 0;
                        }
                    }
                    catch (ODataError error) when (storedReply != null && position.NextReply == storedReply && Rejected(error))
                    {
                        _logger.LogWarning("TeamsChannelPageRejected: section=channelReplies; restarting this thread. SQL checks replayed items.");
                        position.NextReply = null;
                        storedReply = null;
                    }
                    catch (ODataError error) when (raw != null && error.ResponseStatusCode == 404)
                    {
                        // A pending parent can disappear. Let the next delta list the surviving threads.
                        _finished.Add(key);
                        throw;
                    }
                }
                else
                {
                    if (roots == TeamsCrawlPagingPolicy.MaxMessagesPerChannel) break;
                    MessagePages++;
                    try
                    {
                        if (position.Probe)
                        {
                            if (!await graph.ConfirmEmpty(teamId, channel.Id)) throw BootstrapFailure();
                            position.Probe = false;
                            position.Filtered = true;
                            continue;
                        }

                        var page = await graph.ReadRoots(teamId, channel.Id, position.FullRead ? null : checkpoint?.Token,
                            position.Filtered, position.NextRoot);
                        if (page?.Value == null) throw new GraphPageWithoutValueException(MessagePages);
                        if (!Fits(roots, page.Value.Count, TeamsCrawlPagingPolicy.MaxMessagesPerChannel)) break;
                        position.NextRoot = graph.Next(position.NextRoot, page.OdataNextLink);
                        if (position.NextRoot == null)
                        {
                            position.FinalToken = StringUtils.ExtractCodeFromGraphUrl(page.OdataDeltaLink ?? "");
                            if (string.IsNullOrWhiteSpace(position.FinalToken))
                                throw new InvalidOperationException("Teams channel message page ended without a usable delta link.");
                        }
                        foreach (var root in page.Value)
                        {
                            if (string.IsNullOrEmpty(root.Id)) throw new InvalidOperationException("Missing Teams thread identity.");
                            ChannelMessageScopeRules.AddMessage(scope, root, null, checkpoint?.LastUpdated);
                            position.Parents.Enqueue(root.Id);
                        }
                        roots += page.Value.Count;
                        position.SawRoots |= page.Value.Count != 0;
                    }
                    catch (Exception ex) when ((position.Probe || position.Filtered) && !TeamsCrawlRules.IsCancellation(ex))
                    {
                        // An optional empty-channel recovery failure cannot revoke the Team's authorisation.
                        if (raw != null) _finished.Add(key);
                        throw BootstrapFailure();
                    }
                    catch (ODataError error) when ((checkpoint == null || position.FullRead) && !position.SawRoots
                        && GraphChannelMessagesPageReader.IsEmptyBootstrapError(error))
                    {
                        position.NextRoot = null;
                        position.Probe = true;
                    }
                    catch (ODataError error) when (storedRoot != null && position.NextRoot == storedRoot && Rejected(error))
                    {
                        _logger.LogWarning("TeamsChannelPageRejected: section=channelMessages; restarting from the committed checkpoint. SQL checks replayed items.");
                        position.NextRoot = null;
                        position.SawRoots = false;
                        storedRoot = null;
                    }
                    catch (ODataError error) when (checkpoint != null && !position.FullRead && position.NextRoot == null && Rejected(error))
                    {
                        _logger.LogWarning("TeamsChannelDeltaTokenRejected: stage=channelMessages; retrying a full read with the original counting boundary.");
                        channel.DeltaTokenWasReset = true;
                        position.FullRead = true;
                    }
                }
            }

            channel.SetImportScope(scope, _logger);
            channel.MarkRead(checkpoint);
            if (!position.Complete)
            {
                _paused.Add(channel.Id, position);
                if (!Exhausted)
                    _logger.LogWarning("TeamsChannelItemBudgetExhausted: section=channelMessages; pausing before the next whole page. Graph checkpoint unchanged.");
                return null;
            }

            if (raw != null) _finished.Add(key);
            // Do not filter out activity that arrived while later pages/replies were being drained.
            return new TeamChannelDeltaTokenInfo { Token = position.FinalToken, LastUpdated = position.StartedUtc };
        }

        private Position Resume(string raw, TeamChannelDeltaTokenInfo checkpoint)
        {
            // The delta write can succeed just before a crash deleting the old continuation. Never
            // follow a stale skip token against a different checkpoint (including a manual reset).
            if (raw != null)
            {
                try
                {
                    var position = JsonConvert.DeserializeObject<Position>(raw);
                    if (position != null && position.Matches(checkpoint) && !position.Complete)
                        return position;
                }
                catch (JsonException)
                {
                    _logger.LogWarning("TeamsChannelPageInvalid: unreadable continuation; restarting from the committed checkpoint.");
                }
            }
            return new Position { Checkpoint = checkpoint, StartedUtc = DateTime.UtcNow };
        }

        private static bool Rejected(ODataError error) =>
            !(error.Error?.Message?.IndexOf("Resource not found for the segment", StringComparison.OrdinalIgnoreCase) >= 0)
            && ChannelReadFailureRules.IsInvalidDeltaToken(error, requestCarriedToken: true);

        private static ODataError BootstrapFailure() => new ODataError
        {
            ResponseStatusCode = 400,
            Error = new MainError { Code = "BadRequest", Message = GraphChannelMessagesPageReader.EmptyBootstrapError }
        };

        private static bool Fits(int taken, int count, int limit)
        {
            // Stop before a page that would straddle the safety cap. Never resume by index in a mutable page.
            if (count > limit) throw new InvalidOperationException("A single Teams page exceeded the item safety limit.");
            return count <= limit - taken;
        }

        internal async Task CommitAfterPersistence(string teamId)
        {
            foreach (var pair in _paused)
                await _store.SetStringAsync(PersistedTeamChannelDeltaTokenStore.KeyFor(teamId, pair.Key), JsonConvert.SerializeObject(pair.Value));
            foreach (var key in _finished)
                await _store.DeleteAsync(key);
        }

        // One row per paused channel, independent of the size of the Team or the thread. No content,
        // reactions, authors or access tokens. Next links are opaque and must not appear in diagnostics.
        private sealed class Position
        {
            public TeamChannelDeltaTokenInfo Checkpoint { get; set; }
            [JsonProperty(Required = Required.Always)]
            public DateTime StartedUtc { get; set; }
            public string NextRoot { get; set; }
            [JsonProperty(Required = Required.Always)]
            public Queue<string> Parents { get; set; } = new Queue<string>();
            public string NextReply { get; set; }
            public string FinalToken { get; set; }
            public bool FullRead { get; set; }
            public bool SawRoots { get; set; }
            public bool Probe { get; set; }
            public bool Filtered { get; set; }
            internal bool Complete => FinalToken != null && Parents.Count == 0;
            internal bool Matches(TeamChannelDeltaTokenInfo checkpoint) =>
                Checkpoint?.Token == checkpoint?.Token && Checkpoint?.LastUpdated == checkpoint?.LastUpdated;
        }
    }
}
