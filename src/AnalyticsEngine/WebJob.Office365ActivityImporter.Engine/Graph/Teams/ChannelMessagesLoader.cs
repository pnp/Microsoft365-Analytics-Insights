using DataUtils;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Graph.Models.ODataErrors;
using Microsoft.Graph.Teams.Item.Channels.Item.Messages.Delta;
using Microsoft.Kiota.Abstractions.Serialization;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Teams
{
    /// <summary>
    /// Teams Channel messages loader
    /// </summary>
    public class ChannelMessagesLoader
    {
        private readonly IChannelMessagesPageReader _pageReader;
        private readonly ITeamChannelDeltaTokenStore _deltaTokenStore;
        private readonly ILogger _logger;
        private readonly Func<ChannelWithReactions, string, Task<TeamChannelDeltaTokenInfo>> _readWithBudget;

        /// <summary>
        /// Production constructor. The delta-token store is a port (the runtime state table in production), so the token
        /// handling can be exercised without Graph or storage. See issue #377.
        /// </summary>
        public ChannelMessagesLoader(GraphServiceClient client, ITeamChannelDeltaTokenStore deltaTokenStore, ILogger logger)
            : this(new GraphChannelMessagesPageReader(client), deltaTokenStore, logger) { }

        internal ChannelMessagesLoader(GraphChannelMessagesPageReader reader, ITeamChannelDeltaTokenStore store,
            ILogger logger, TeamsChannelPageBudget pages) : this(reader, store, logger)
        {
            if (pages != null)
                _readWithBudget = (channel, teamId) => pages.ReadChannel(reader, store, channel, teamId);
        }

        internal ChannelMessagesLoader(IChannelMessagesPageReader pageReader, ITeamChannelDeltaTokenStore deltaTokenStore, ILogger logger)
        {
            this._pageReader = pageReader ?? throw new ArgumentNullException(nameof(pageReader));
            this._deltaTokenStore = deltaTokenStore ?? throw new ArgumentNullException(nameof(deltaTokenStore));
            this._logger = logger;
        }

        /// <summary>
        /// Load message & replies for a channel. Uses cached delta code if found for message loading
        /// </summary>
        /// <remarks>
        /// The stored checkpoint does two jobs: its token makes the read incremental, and its <see cref="TeamChannelDeltaTokenInfo.LastUpdated"/>
        /// marks how far the channel's messages and reactions have been counted. When Graph rejects the token the channel is read in
        /// full, but only the token is dead: content created before the checkpoint's time was counted when it was committed, so it is
        /// not counted - or sent to Azure AI Language - again. The checkpoint is left in the store until the full read's new token
        /// replaces it, after SQL has saved the read; a save that fails, or a read whose token is withheld at a paging cap, keeps the
        /// old time as the next attempt's starting point instead of re-counting the channel's whole history.
        /// </remarks>
        public async Task<TeamChannelDeltaTokenInfo> LoadTeamMessagesAndReplies(ChannelWithReactions channel, string teamId)
        {
            if (string.IsNullOrEmpty(teamId)) throw new ArgumentException($"'{nameof(teamId)}' cannot be null or empty", nameof(teamId));

            if (_readWithBudget != null)
                return await _readWithBudget(channel, teamId);

            var channelDeltaInfo = await _deltaTokenStore.GetDeltaToken(teamId, channel.Id);

            // Null only when the channel has no checkpoint at all: a first read, in which everything is new.
            var countedUpTo = channelDeltaInfo?.LastUpdated;

            var rootMsgs = new List<ChatMessage>();
            TeamChannelDeltaTokenInfo newDelta = null;
            var channelReadComplete = true;

            ChannelRootMessagesPageResult rootMessagesResult = null;
            try
            {
                rootMessagesResult = await _pageReader.LoadRootMessages(teamId, channel.Id, channelDeltaInfo);
            }
            catch (Exception ex) when (channelDeltaInfo != null && ChannelReadFailureRules.IsInvalidDeltaToken(ex, requestCarriedToken: true))
            {
                // Graph refused the stored token: expired, the channel's sync state reset, or - Graph's persistent bare 400 - a
                // token it won't take. Read the channel in full, once; if this read fails too, that failure is the channel's,
                // classified like any other. The stored checkpoint stays put either way: see the remarks above.
                _logger.LogWarning("TeamsChannelDeltaTokenRejected: stage=channelMessages; {Failure}. Reading the channel in full instead; only messages and reactions created since the channel's last checkpoint are counted.",
                    FailureClassification.Describe(ex));
                rootMessagesResult = await _pageReader.LoadRootMessages(teamId, channel.Id, null);
                channel.DeltaTokenWasReset = true;
            }

            if (rootMessagesResult != null)
            {
                rootMsgs = rootMessagesResult.Messages;
                channelReadComplete = rootMessagesResult.Completed;

                if (!rootMessagesResult.Completed)
                {
                    _logger.LogWarning($"Channel '{channel.DisplayName}' on Team '{teamId}': hit MAX_MESSAGES_PER_CHANNEL ({TeamsCrawlPagingPolicy.MaxMessagesPerChannel:N0}). Returning partial set of {rootMsgs.Count:N0} root messages.");
                }

                var token = StringUtils.ExtractCodeFromGraphUrl(rootMessagesResult.Deltalink ?? "");
                if (!string.IsNullOrWhiteSpace(token))
                {
                    newDelta = new TeamChannelDeltaTokenInfo
                    {
                        Token = token,
                        LastUpdated = DateTime.Now
                    };
                }
            }

            // Load all replies for each root message
            foreach (var rootMsg in rootMsgs)
            {
                var repliesResult = await LoadAllRepliesForMessage(teamId, channel.Id, rootMsg.Id);
                rootMsg.Replies = repliesResult.Replies;

                if (!repliesResult.Completed)
                {
                    channelReadComplete = false;
                }
            }

            if (!channelReadComplete && newDelta != null)
            {
                // Persist the items we have, but never certify the unread part of the channel.
                _logger.LogWarning($"Withholding Teams channel delta token for Team '{teamId}', channel '{channel.Id}' because at least one message or reply page hit a paging cap. The next import cycle will re-read from the previous token; SQL checks replayed items.");
                newDelta = null;
            }

            if (channel.DeltaTokenWasReset)
            {
                _logger.LogInformation($"Loaded channel messages (all, after a rejected delta token) for channel '{channel.DisplayName}' on Team '{teamId}'...");
            }
            else if (channelDeltaInfo != null)
            {
                _logger.LogInformation($"Loaded channel messages with last delta token for channel '{channel.DisplayName}' on Team '{teamId}'...");
            }
            else
            {
                _logger.LogInformation($"Loaded channel messages (all) for channel '{channel.DisplayName}' on Team '{teamId}'...");
            }

            // Set new msg & reaction data on channel
            channel.CalculateAndSetNewMessagesAndReactions(rootMsgs, countedUpTo, _logger);
            if (rootMessagesResult != null) channel.MarkRead(channelDeltaInfo);

            return newDelta;
        }

        /// <summary>
        /// Walk all reply pages for a single message via <see cref="PageIterator{TEntity, TCollectionPage}"/>.
        /// </summary>
        internal async Task<ChannelRepliesPageResult> LoadAllRepliesForMessage(string teamId, string channelId, string messageId)
        {
            var repliesResult = await _pageReader.LoadReplies(teamId, channelId, messageId);
            if (!repliesResult.Completed)
            {
                _logger.LogWarning($"Channel {channelId} msg {messageId}: hit MAX_REPLIES_PER_MESSAGE ({TeamsCrawlPagingPolicy.MaxRepliesPerMessage:N0}). Returning partial reply list of {repliesResult.Replies.Count:N0}.");
            }

            return repliesResult;
        }
    }

    internal interface IChannelMessagesPageReader
    {
        Task<ChannelRootMessagesPageResult> LoadRootMessages(
            string teamId,
            string channelId,
            TeamChannelDeltaTokenInfo channelDeltaInfo);

        Task<ChannelRepliesPageResult> LoadReplies(string teamId, string channelId, string messageId);
    }

    internal class ChannelRootMessagesPageResult
    {
        public List<ChatMessage> Messages { get; set; } = new List<ChatMessage>();

        public string Deltalink { get; set; }

        public bool Completed { get; set; }
    }

    internal class ChannelRepliesPageResult
    {
        public List<ChatMessage> Replies { get; set; } = new List<ChatMessage>();

        public bool Completed { get; set; }
    }

    internal class GraphChannelMessagesPageReader : IChannelMessagesPageReader
    {
        private readonly GraphServiceClient _client;

        // A fixed floor before Teams existed, not a rolling cutoff. This changes neither the delta
        // API's retention nor which valid Teams messages a full delta read can return.
        private const string BootstrapFilter = "lastModifiedDateTime gt 1970-01-01T00:00:00Z";
        internal const string EmptyBootstrapError = "Parameter 'DeltaToken' not supported for this request.";

        public GraphChannelMessagesPageReader(GraphServiceClient client)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
        }

        internal static bool IsEmptyBootstrapError(ODataError failure) => failure.ResponseStatusCode == 400
            && string.Equals(failure.Error?.Code, "BadRequest", StringComparison.OrdinalIgnoreCase)
            && string.Equals(failure.Error?.Message, EmptyBootstrapError, StringComparison.Ordinal);

        internal async Task<bool> ConfirmEmpty(string teamId, string channelId)
        {
            var probe = await _client.Teams[teamId].Channels[channelId].Messages.GetAsync(request => request.QueryParameters.Top = 1);
            return probe?.Value?.Count == 0 && string.IsNullOrEmpty(probe.OdataNextLink);
        }

        private string DeltaUrl(string teamId, string channelId, string token, bool filtered)
        {
            var url = $"{_client.RequestAdapter.BaseUrl}/teams/{teamId}/channels/{channelId}/messages/delta";
            if (filtered) return $"{url}?$filter={Uri.EscapeDataString(BootstrapFilter)}";
            return token == null ? url : $"{url}?$deltatoken={token}";
        }

        internal Task<DeltaGetResponse> ReadRoots(string teamId, string channelId, string token, bool filtered, string next)
            => new DeltaRequestBuilder(next == null ? DeltaUrl(teamId, channelId, token, filtered) : Continuation(next),
                _client.RequestAdapter).GetAsDeltaGetResponseAsync();

        internal Task<ChatMessageCollectionResponse> ReadReplies(string teamId, string channelId, string parentId, string next)
        {
            var builder = _client.Teams[teamId].Channels[channelId].Messages[parentId].Replies;
            return (next == null ? builder : builder.WithUrl(Continuation(next))).GetAsync();
        }

        internal string Next(string current, string next)
        {
            if (string.IsNullOrEmpty(next)) return null;
            if (next == current) throw new InvalidOperationException("Graph repeated a Teams continuation.");
            return Continuation(next);
        }

        private string Continuation(string link)
        {
            // The delegated client adds a bearer header. Only follow same-origin Graph links from state.
            var graph = new Uri(_client.RequestAdapter.BaseUrl);
            if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || uri.Authority != graph.Authority || uri.UserInfo.Length != 0)
                throw new InvalidOperationException("Invalid Teams channel page continuation.");
            return link;
        }

        public async Task<ChannelRootMessagesPageResult> LoadRootMessages(
            string teamId,
            string channelId,
            TeamChannelDeltaTokenInfo channelDeltaInfo)
        {
            // v5+ removed QueryOption / $deltatoken support on the typed Delta request builder. To
            // keep using the SDK serialiser for ChatMessage we construct the full URL ourselves
            // (with $deltatoken appended when we have one) and instantiate a DeltaRequestBuilder
            // against the existing RequestAdapter, then walk pages via PageIterator.
            var initialUrl = DeltaUrl(teamId, channelId, channelDeltaInfo?.Token, false);
            var rootMsgs = new List<ChatMessage>();

            try
            {
                return await LoadDelta(initialUrl, rootMsgs);
            }
            catch (ODataError failure) when (channelDeltaInfo == null && rootMsgs.Count == 0
                && IsEmptyBootstrapError(failure))
            {
                // Graph can reject its own continuation for an empty initial channel view. Only
                // attempt recovery after the ordinary list proves the WHOLE collection is empty.
                // A message arriving after that proof is still covered by the fixed epoch filter.
                // Both requests use the same delegated client; no token or checkpoint is written here.
                try
                {
                    if (await ConfirmEmpty(teamId, channelId))
                    {
                        var recovered = await LoadDelta(DeltaUrl(teamId, channelId, null, true),
                            new List<ChatMessage>());
                        if (recovered?.Completed == true
                            && !string.IsNullOrEmpty(StringUtils.ExtractCodeFromGraphUrl(recovered.Deltalink ?? "")))
                        {
                            return recovered;
                        }
                    }
                }
                catch (Exception optionalFailure) when (!(optionalFailure is OperationCanceledException))
                {
                    // A failed optional probe/retry says nothing new about the Team's authorisation.
                    // In particular, surfacing its standard-channel 403 would revoke valid saved auth.
                    // Cancellation still propagates; every other failure keeps the original verdict.
                }

                // Includes incomplete/capped recovery or a missing real deltaLink. Never fabricate
                // a checkpoint, return success for unread history, or replace the original failure.
                throw;
            }
        }

        private async Task<ChannelRootMessagesPageResult> LoadDelta(string initialUrl, List<ChatMessage> rootMsgs)
        {
            var deltaBuilder = new DeltaRequestBuilder(initialUrl, _client.RequestAdapter);

            var firstPage = await deltaBuilder.GetAsDeltaGetResponseAsync();
            if (firstPage?.Value == null) throw new GraphPageWithoutValueException(1);

            var (completed, deltaLink) = await ReadBoundedPages(firstPage, rootMsgs, TeamsCrawlPagingPolicy.MaxMessagesPerChannel,
                new Dictionary<string, ParsableFactory<IParsable>>
                {
                    // PageIterator otherwise turns the service body into an untyped ServiceException.
                    // Keep the precise OData error on continuation pages, not just the first request.
                    { "4XX", ODataError.CreateFromDiscriminatorValue },
                    { "5XX", ODataError.CreateFromDiscriminatorValue }
                });

            return new ChannelRootMessagesPageResult
            {
                Messages = rootMsgs,
                Deltalink = deltaLink,
                Completed = completed
            };
        }

        public async Task<ChannelRepliesPageResult> LoadReplies(string teamId, string channelId, string messageId)
        {
            var allReplies = new List<ChatMessage>();

            var firstPage = await _client.Teams[teamId].Channels[channelId].Messages[messageId].Replies.GetAsync();
            if (firstPage?.Value == null) throw new GraphPageWithoutValueException(1);

            var (completed, _) = await ReadBoundedPages(firstPage, allReplies, TeamsCrawlPagingPolicy.MaxRepliesPerMessage);
            return new ChannelRepliesPageResult
            {
                Replies = allReplies,
                Completed = completed
            };
        }

        private async Task<(bool Completed, string DeltaLink)> ReadBoundedPages<TPage>(TPage firstPage,
            List<ChatMessage> messages, int limit, Dictionary<string, ParsableFactory<IParsable>> errorMapping = null)
            where TPage : IParsable, IAdditionalDataHolder, new()
        {
            // Let the SDK inspect the page's links after the last allowed item. Returning false on that
            // item itself hides the terminal link even when nothing is unread, causing a replay.
            var iterator = PageIterator<ChatMessage, TPage>.CreatePageIterator(_client, firstPage, message =>
            {
                if (messages.Count >= limit) return false; // Another item on this page is still unread.
                messages.Add(message);
                return true;
            }, requestConfigurator: request => messages.Count < limit ? request : throw new ContinuationAtPageLimitException(),
                errorMapping: errorMapping);

            try
            {
                await iterator.IterateAsync();
            }
            catch (ContinuationAtPageLimitException)
            {
                // The SDK found a continuation, but has not sent it. Preserve the cap without probing another page.
                return (false, null);
            }

            var completed = iterator.State == PagingState.Complete || iterator.State == PagingState.Delta;
            return (completed, completed ? iterator.Deltalink : null);
        }

        private sealed class ContinuationAtPageLimitException : Exception { }
    }
}
