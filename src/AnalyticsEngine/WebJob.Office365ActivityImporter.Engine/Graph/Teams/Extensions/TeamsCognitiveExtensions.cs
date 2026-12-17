using Azure.AI.TextAnalytics;
using DataUtils;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Entities;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Teams
{
    public static class TeamsCognitiveExtensions
    {

        /// <summary>
        /// Loads Azure Cognitive data for a message
        /// </summary>
        /// <returns>Stats and whether they came from the cognitive result cache or not</returns>
        public static async Task<(MessageCognitiveStats, bool)> LoadCognitiveStatsFromCacheOrAI(this ChatMessage msg, CognitiveServicesClient client, ILogger logger, ChannelWithReactions parentChannel)
        {
            var stats = new MessageCognitiveStats(parentChannel, msg.CreatedDateTime.Value.DateTime);

            var languageBatchInput = CognitiveHelper.BuildTextAnalysisSampleList(msg);

            TeamsMessagesCognitiveStats results = null;
            var fromCache = false;

            // Have we analysed this exact text recently?
            var cache = CognitiveResultCache.Default;

            var cacheInput = languageBatchInput.Select(i => i.Id + i.Text).Aggregate((a, b) => a + b);
            var cachedResultsJson = await cache.GetAsync(cacheInput, logger);
            if (!string.IsNullOrEmpty(cachedResultsJson))
            {
                try
                {
                    results = JsonConvert.DeserializeObject<TeamsMessagesCognitiveStats>(cachedResultsJson);
                    fromCache = true;
                }
                catch (Exception)
                {
                    // Ignore
                }
            }

            // Analyse unless a usable result came back: an unreadable cached entry is a miss, not a result.
            if (results == null)
            {
                var (sentimentAndLang, analysisInputs) = await languageBatchInput.GetCognitiveDataStatsWithAnalysisInputs(client, logger);
                if (sentimentAndLang == null)
                {
                    // Message is an adaptive card or something not user generated
                    logger.LogDebug($"Return empty stats for ChatMessage {msg.Id}. Message contains no user-genereated data in message.");

                    return (stats, false);
                }

                var analysisInputsById = analysisInputs.ToDictionary(d => d.Id, StringComparer.Ordinal);
                // As before, try phrases with the default language if detection didn't supply one. Sentiment itself
                // still skips documents rejected by detection.
                var phraseInputs = languageBatchInput.Where(i => !string.IsNullOrEmpty(i.Text)).Select(i =>
                    analysisInputsById.TryGetValue(i.Id, out var input) ? input : new TextDocumentInput(i.Id, i.Text));
                var listProcessor = new ParallelCallsForSingleReturnListHander<TextDocumentInput, ExtractKeyPhrasesResult>();
                var keyPhrasesResponses = await listProcessor.CallAndCompileToSingleList(phraseInputs,
                    chunk => ExtractKeyPhrasesAsync(client, chunk), 10);

                var unsupportedLanguage = keyPhrasesResponses.Count(r => r.HasError && r.Error.ErrorCode == TextAnalyticsErrorCode.UnsupportedLanguageCode);
                if (unsupportedLanguage > 0)
                    logger.LogInformation($"Teams key phrase extraction: {unsupportedLanguage} message(s) left without phrases because key phrase extraction does not support their language.");

                results = new TeamsMessagesCognitiveStats
                {
                    SentimentAndLanguages = sentimentAndLang.Select(s => s.CognitiveStat).ToList(),
                    KeyPhrases = keyPhrasesResponses.Where(r => !r.HasError).SelectMany(k => k.KeyPhrases).ToList()
                };
                await cache.SetAsync(cacheInput, JsonConvert.SerializeObject(results), logger);
            }

            if (fromCache)
            {
                logger.LogInformation($"Loaded cognitive stats from cache for ChatMessage {msg.Id}");
            }
            else
            {
                logger.LogInformation($"Loaded cognitive stats from AI for ChatMessage {msg.Id}");
            }

            // Compile stats
            stats = CognitiveHelper.BuildChatStats(results, parentChannel, msg.CreatedDateTime.Value.DateTime);
            return (stats, fromCache);
        }

        public class TeamsMessagesCognitiveStats
        {
            public List<CognitiveStat> SentimentAndLanguages { get; set; }
            public List<string> KeyPhrases { get; set; } = new List<string>();
        }

        /// <summary>
        /// Extracts the key phrases of one chunk of message texts. A failure still propagates and fails the Team's save,
        /// but as a <see cref="CognitiveCallFailedException"/> that says only what failed: the Teams importer logs the
        /// message and the exception it catches, and the original's message carries the service's response content.
        /// </summary>
        /// <remarks>
        /// The wrap is outside <c>CognitiveServicesClient.ExecuteAsync</c>, so its RBAC fallback and the SDK's retries
        /// run as before. A cancellation passes through as the same instance, so the Teams crawl still recognises it.
        /// </remarks>
        internal static async Task<List<ExtractKeyPhrasesResult>> ExtractKeyPhrasesAsync(CognitiveServicesClient client, List<TextDocumentInput> chunk)
        {
            try
            {
                var result = await client.ExecuteAsync(c => c.ExtractKeyPhrasesBatchAsync(chunk, options: CognitiveRequestOptions.WithoutServiceLogs()));
                return result.Value.ToList();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CognitiveCallFailedException("key phrase extraction", ex);
            }
        }


        /// <summary>
        /// Loads Azure Cognitive data for a message
        /// </summary>
        public static async Task<MessageCognitiveStats> LoadSameDayCognitiveDataStats(this List<ChatMessage> msgsInChannel, CognitiveServicesClient client, ILogger logger, ChannelWithReactions parentChannel)
        {
            if (msgsInChannel != null && msgsInChannel.Count > 0)
            {
                var firstMsgDate = msgsInChannel[0].CreatedDateTime.Value.DateTime;
                var dayStats = new MessageCognitiveStats(parentChannel, firstMsgDate);
                dayStats.ChatsCount = msgsInChannel.Count;

                var allStats = new List<MessageCognitiveStats>();
                foreach (var msg in msgsInChannel)
                {
                    if (msg.CreatedDateTime.HasValue && msg.CreatedDateTime.Value.DateTime.Date == firstMsgDate.Date)
                    {
                        var (statsResult, fromCache) = await msg.LoadCognitiveStatsFromCacheOrAI(client, logger, parentChannel);
                        allStats.Add(statsResult);
                    }
                    else
                    {
                        throw new InvalidOperationException("Messages need to be on the same day");
                    }
                }

                dayStats.Concat(allStats);

                return dayStats;
            }

            return null;
        }

    }
}
