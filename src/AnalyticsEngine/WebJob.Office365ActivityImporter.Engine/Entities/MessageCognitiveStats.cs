using Common.Entities;
using Common.Entities.Entities.Teams;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Graph.Teams;

namespace WebJob.Office365ActivityImporter.Engine.Entities
{
    /// <summary>
    /// Stats model about a series of chat messages. Usually a Teams channel. 
    /// </summary>
    public class MessageCognitiveStats
    {
        #region Constructors

        public MessageCognitiveStats(ChannelWithReactions channel, DateTime forDate)
        {
            this.KeyWords = new Dictionary<string, int>();
            this.Languages = new List<string>();
            this.Channel = channel;
            this.ForDate = forDate;
        }

        #endregion

        #region Props

        public int ChatsCount { get; set; }
        public int ScoredMessagesCount { get; set; }

        public Dictionary<string, int> KeyWords { get; set; }
        public double? Sentiment { get; set; }

        public List<string> Languages { get; set; }

        public ChannelWithReactions Channel { get; set; }

        public DateTime ForDate { get; set; }

        #endregion


        public override string ToString()
        {
            var s = $"Sentiment: {Sentiment}. ";

            if (KeyWords.Count > 0)
            {
                s += "Keywords & count: ";
                foreach (var kp in KeyWords.Keys)
                {
                    s += $"[{KeyWords[kp]}]{kp},";
                }
                s = s.TrimEnd(",".ToCharArray()) + ". ";
            }
            else
            {
                s += "No keywords. ";
            }

            if (Languages.Count > 0)
            {
                s += "Languages: ";
                foreach (var lang in Languages)
                {
                    s += $"{lang},";
                }
                s = s.TrimEnd(",".ToCharArray()) + ". ";
            }
            else
            {
                s += "No languages.";
            }

            return s;
        }

        public void IncrementMessageStatsWithThis(ChannelStatsLog existingLog)
        {
            // A partial import cannot recover an older day's denominator. Keep its legacy mean unchanged.
            if (existingLog.ScoredMessagesCount.HasValue && ScoredMessagesCount > 0)
            {
                var existingCount = existingLog.ScoredMessagesCount.Value;
                existingLog.SentimentScore = MergeSentiment(existingLog.SentimentScore, existingCount, Sentiment, ScoredMessagesCount);
                existingLog.ScoredMessagesCount = existingCount + ScoredMessagesCount;
            }

            existingLog.ChatsCount += this.ChatsCount;
        }

        private static double? MergeSentiment(double? previous, int previousCount, double? incoming, int incomingCount)
        {
            if (incomingCount == 0) return previous;
            if (previousCount == 0) return incoming;
            return (previous * previousCount + incoming * incomingCount) / (previousCount + incomingCount);
        }

        internal async Task InsertOrAppendSqlStats(TeamsAndCallsDBLookupManager lookupManager, Common.Entities.Entities.TeamDefinition dbTeam)
        {
            using (var store = new SqlTeamsPersistenceStore(lookupManager))
            {
                await store.SaveStats(this, dbTeam);
            }
        }

        internal void Concat(List<MessageCognitiveStats> otherStats)
        {
            if (otherStats == null) return;

            foreach (var otherStat in otherStats)
            {
                // Sanity. MessageStats are just for a single date & channel.
                if (otherStat.Channel?.Id != this.Channel?.Id)
                {
                    throw new ArgumentOutOfRangeException("Cannot concat messages from another channel");
                }
                if (otherStat.ForDate.Date != this.ForDate.Date)
                {
                    throw new ArgumentOutOfRangeException("Cannot concat messages from another date");
                }

                this.Concat(otherStat);
            }
        }


        void Concat(MessageCognitiveStats otherStats)
        {
            if (otherStats is null) throw new ArgumentNullException(nameof(otherStats));

            this.ChatsCount += otherStats.ChatsCount;
            this.Sentiment = MergeSentiment(this.Sentiment, this.ScoredMessagesCount, otherStats.Sentiment, otherStats.ScoredMessagesCount);
            this.ScoredMessagesCount += otherStats.ScoredMessagesCount;

            // Add keywords
            foreach (string keyphrase in otherStats.KeyWords.Keys)
            {
                if (!this.KeyWords.ContainsKey(keyphrase))
                {
                    this.KeyWords.Add(keyphrase, 1);
                }
                else
                {
                    this.KeyWords[keyphrase] = this.KeyWords[keyphrase] + 1;
                }
            }

            // Add langs
            foreach (var lang in otherStats.Languages)
            {
                if (!this.Languages.Contains(lang))
                {
                    this.Languages.Add(lang);
                }
            }
        }
    }

}
