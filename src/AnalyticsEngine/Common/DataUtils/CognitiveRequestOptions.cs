using Azure.AI.TextAnalytics;

namespace DataUtils
{
    /// <summary>
    /// Options for every request that sends tenant content to Azure AI Language: Copilot prompts, Teams messages, page
    /// comments and sent emails. Each request turns off the service's own logging of its input, which by default keeps
    /// the text for 48 hours for troubleshooting.
    /// </summary>
    /// <remarks>A new instance per call: the options are mutable, so a shared one could be changed under another caller.</remarks>
    public static class CognitiveRequestOptions
    {
        /// <summary>For language detection and key phrase extraction.</summary>
        public static TextAnalyticsRequestOptions WithoutServiceLogs() =>
            new TextAnalyticsRequestOptions { DisableServiceLogs = true };

        /// <summary>For sentiment analysis.</summary>
        public static AnalyzeSentimentOptions SentimentWithoutServiceLogs() =>
            new AnalyzeSentimentOptions { DisableServiceLogs = true };
    }
}
