using Common.Entities.Config;
using Microsoft.Extensions.Logging;
using System;
using System.Net.Http;
using System.Threading.Tasks;
using UsageReporting;

namespace WebJob.Office365ActivityImporter.Engine.StatsUploader
{
    public class WebApiStatsUploader : IStatsUploader
    {
        // Shared HttpClient so the socket pool is reused across instances. Per-instance HttpClient
        // is the classic socket-exhaustion pattern; even though this class is rarely instantiated
        // there is no per-instance state on the client itself.
        private static readonly HttpClient _httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        private readonly string _url;
        private readonly TelemetrySigningKey _key;
        private readonly ILogger _logger;
        private readonly HttpClient _client;

        public WebApiStatsUploader(AppConfig config, ILogger logger)
            : this(config.StatsApiUrl, TelemetrySigningKey.ForConfig(config), logger, _httpClient)
        {
        }

        /// <summary>
        /// Test seam: lets unit tests supply a client with a stub handler so the non-2xx behaviour can be
        /// verified without a live endpoint. Production always uses the shared static client.
        /// </summary>
        internal WebApiStatsUploader(string url, TelemetrySigningKey key, ILogger logger, HttpClient client)
        {
            _url = url;
            _key = key;
            _logger = logger;
            _client = client;
        }

        public async Task UploadToServer(AnonUsageStatsModel stats)
        {
            if (!Uri.TryCreate(_url, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("Can't upload stats to API - invalid API configuration");

            using (var key = await _key.OpenAsync())
            using (var request = SignedTelemetry.CreateRequest(endpoint, stats, key))
            using (var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
            {
                // A refusal must not advance the once-a-day throttle. Never retry as legacy.
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"Telemetry upload refused (HTTP {(int)response.StatusCode}).");
                _logger.LogInformation($"{UsageStatsManager.LOG_PREFIX}anonymous telemetry client id for this install is '{stats.AnonClientId}'.");
            }
        }
    }
}
