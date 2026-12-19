using Microsoft.Graph.Models;
using System;
using System.Collections.Generic;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Teams
{
    /// <summary>
    /// Pure decision logic for "of everything Graph returned for a channel, what is actually new since
    /// the last delta read?". Extracted from <c>ChannelWithReactions.CalculateAndSetNewMessagesAndReactions</c>
    /// so the rule can be unit tested without Graph or storage. See issue #377.
    ///
    /// Why this is not simply "everything the delta returned": a delta response also re-serves the
    /// unchanged parent of a thread whose reply changed, and re-serves a message whose only change was
    /// a reaction. Without this filter the importer would re-count old messages every cycle.
    ///
    /// Argument null-checks are deliberately absent, matching the code this was extracted from: a null
    /// message list, or a message with null <c>Replies</c>/<c>Reactions</c>, threw a
    /// <see cref="NullReferenceException"/> before and still does.
    /// </summary>
    public static class ChannelMessageScopeRules
    {
        /// <summary>
        /// Select the messages and reactions that count as new.
        /// </summary>
        /// <param name="rootMsgs">Root messages from the channel delta read, with their replies already loaded.</param>
        /// <param name="newSince">
        /// The time of the channel's last committed checkpoint, or <c>null</c> when it has none (a first read) - in which
        /// case everything is new. A full read made because Graph rejected the checkpoint's token still passes that time:
        /// everything created before it was counted when the checkpoint was committed.
        /// </param>
        public static ChannelMessageScope SelectNewMessagesAndReactions(IEnumerable<ChatMessage> rootMsgs, DateTime? newSince)
        {
            var scope = new ChannelMessageScope();

            foreach (var rootMsg in rootMsgs)
            {
                if (MessageInScope(newSince, rootMsg))
                {
                    scope.NewMessages.Add(rootMsg);
                }
                foreach (var r in rootMsg.Reactions)
                {
                    if (ReactionInScope(newSince, r))
                    {
                        scope.AddReaction(r, null, rootMsg.Id);
                    }
                }

                scope.RepliesSeen += rootMsg.Replies.Count;
                foreach (var reply in rootMsg.Replies)
                {
                    if (MessageInScope(newSince, reply))
                    {
                        scope.NewMessages.Add(reply);
                        scope.ReplyParents[reply] = rootMsg.Id;
                    }
                    foreach (var r in reply.Reactions)
                    {
                        if (ReactionInScope(newSince, r))
                        {
                            scope.AddReaction(r, rootMsg.Id, reply.Id);
                        }
                    }
                }
            }

            return scope;
        }

        /// <summary>
        /// If we've done a delta read, only include messages created after the last refresh. This is
        /// because a thread's parent message appears in the delta results whenever a reply changes,
        /// even though the parent itself hasn't changed and we already have it.
        /// </summary>
        public static bool MessageInScope(DateTime? newSince, ChatMessage msg)
        {
            return (newSince == null || (newSince.HasValue && msg.CreatedDateTime > newSince.Value));
        }

        /// <summary>
        /// Same rule for a reaction: on a delta read only reactions added since the last refresh count.
        /// </summary>
        public static bool ReactionInScope(DateTime? newSince, ChatMessageReaction reaction)
        {
            return (newSince == null || (newSince.HasValue && reaction.CreatedDateTime > newSince.Value));
        }

        /// <summary>
        /// Removes the messages and reactions of people outside <c>UserGroupsFilter</c> from a channel, returning how
        /// many were removed. A message or reaction with no user identity - posted by an app or a bot - cannot be
        /// attributed to anyone in the scope, so it is removed too when the scope is filtered.
        /// </summary>
        public static int RestrictToUserScope(ChannelWithReactions channel, Common.Entities.UserScope.UserImportScope userScope)
        {
            if (channel == null || userScope == null || !userScope.IsFiltered)
            {
                return 0;
            }

            var removed = 0;
            if (channel.Messages != null)
            {
                removed += channel.Messages.RemoveAll(m => !userScope.IsInScope(m?.From?.User?.Id));
            }
            if (channel.Reactions != null)
            {
                removed += channel.Reactions.RemoveAll(r => !userScope.IsInScope(r?.User?.User?.Id));
            }
            return removed;
        }
    }

    /// <summary>
    /// What <see cref="ChannelMessageScopeRules.SelectNewMessagesAndReactions"/> decided was new.
    /// </summary>
    public class ChannelMessageScope
    {
        /// <summary>New root messages and new replies, in the order Graph returned them.</summary>
        public List<ChatMessage> NewMessages { get; } = new List<ChatMessage>();

        /// <summary>New reactions, from both root messages and replies.</summary>
        public List<ChatMessageReaction> NewReactions { get; } = new List<ChatMessageReaction>();

        internal Dictionary<ChatMessage, string> ReplyParents { get; } = new Dictionary<ChatMessage, string>();
        internal Dictionary<ChatMessageReaction, (string ParentId, string MessageId)> ReactionMessages { get; } =
            new Dictionary<ChatMessageReaction, (string, string)>();

        internal void AddReaction(ChatMessageReaction reaction, string parentId, string messageId)
        {
            NewReactions.Add(reaction);
            ReactionMessages[reaction] = (parentId, messageId);
        }

        /// <summary>
        /// Total replies walked, in or out of scope. Counted because the original code counted it;
        /// nothing consumes it yet.
        /// </summary>
        public int RepliesSeen { get; set; }
    }
}
