using Microsoft.Azure.Cosmos;
using System.Net;
using UsageReporting;

namespace Web.Storage
{
    public interface IStatsServiceCosmosConfig
    {
        string DatabaseName { get; set; }
        string ContainerNameHistory { get; set; }
        string ContainerNameCurrent { get; set; }
    }

    /// <summary>
    /// Cosmos DB store for the anonymous usage statistics the importers upload.
    /// </summary>
    /// <remarks>
    /// Lives here, with its only consumer, rather than in <c>UsageReporting</c>: that project is
    /// referenced by the importer engine, so a Cosmos DB SDK dependency there was copied into the
    /// importer, web site and installer release packages - about 4.6 MB each - none of which ever
    /// talk to Cosmos.
    /// </remarks>
    public class CosmosTelemetrySaveAdaptor : ITelemetrySaveAdaptor, ITelemetryQueryAdaptor
    {
        /// <summary>Partition key of both telemetry containers. <c>infra/TelemetryService</c> provisions them with it.</summary>
        internal const string PartitionKeyPath = "/" + nameof(AnonUsageStatsModel.AnonClientId);

        private readonly Container _historyStatsContainer;
        private readonly Container _currentStatsContainer;
        private readonly CosmosClient _cosmosClient;
        private readonly IStatsServiceCosmosConfig _webAppConfig;

        public CosmosTelemetrySaveAdaptor(CosmosClient cosmosClient, IStatsServiceCosmosConfig webAppConfig)
        {
            _historyStatsContainer = cosmosClient.GetContainer(webAppConfig.DatabaseName, webAppConfig.ContainerNameHistory);
            _currentStatsContainer = cosmosClient.GetContainer(webAppConfig.DatabaseName, webAppConfig.ContainerNameCurrent);
            _cosmosClient = cosmosClient;
            _webAppConfig = webAppConfig;
        }

        public async Task<(AnonUsageStatsModel? Report, string? Version)> LoadCurrentRecordByClientId(AnonUsageStatsModel model)
        {
            try
            {
                var result = await _currentStatsContainer.ReadItemAsync<AnonUsageStatsModel>(model.AnonClientId, new PartitionKey(model.AnonClientId));
                return (result.Resource, result.ETag);
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return (null, null);
            }
        }
        public async Task<bool> SaveOrUpdate(AnonUsageStatsModel model, string? expectedVersion)
        {
            var partition = new PartitionKey(model.AnonClientId);
            try
            {
                // Only the winner can advance the timestamp and append history. An out-of-date
                // read on another instance cannot overwrite the winner or add a rejected report.
                if (expectedVersion == null)
                    await _currentStatsContainer.CreateItemAsync(model, partition);
                else
                    await _currentStatsContainer.ReplaceItemAsync(model, model.id, partition,
                        new ItemRequestOptions { IfMatchEtag = expectedVersion });
            }
            catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
            {
                // Replay or concurrent current update. The importer will build a fresh report next cycle.
                return false;
            }
            await _historyStatsContainer.CreateItemAsync(new PartitionedHistoricalUpdate(model), partition);
            return true;
        }

        private sealed class PartitionedHistoricalUpdate : HistoricalUpdate
        {
            public PartitionedHistoricalUpdate(AnonUsageStatsModel update) : base(update) { }

            public string AnonClientId => Update.AnonClientId;
        }

        /// <summary>
        /// Reads latest records from the "current" container. A capped read selects by anonymous
        /// client ID across partitions, rather than taking whichever documents Cosmos returns first.
        /// </summary>
        public async Task<IReadOnlyList<AnonUsageStatsModel>> LoadAllCurrentAsync(int? maxItems = null)
        {
            if (maxItems <= 0) return Array.Empty<AnonUsageStatsModel>();

            var results = new List<AnonUsageStatsModel>();
            var query = maxItems is int limit
                ? new QueryDefinition("SELECT TOP @limit * FROM c ORDER BY c.AnonClientId ASC").WithParameter("@limit", limit)
                : new QueryDefinition("SELECT * FROM c");
            using (var iterator = _currentStatsContainer.GetItemQueryIterator<AnonUsageStatsModel>(query))
            {
                while (iterator.HasMoreResults)
                {
                    var page = await iterator.ReadNextAsync();
                    foreach (var item in page)
                    {
                        if (item == null)
                        {
                            continue;
                        }
                        results.Add(item);
                    }
                }
            }

            return results;
        }


        /// <summary>
        /// Checks the history and current containers exist with <see cref="PartitionKeyPath"/>, and returns what
        /// is wrong. Never creates them - see <see cref="CosmosSchema"/>.
        /// </summary>
        public async Task<IReadOnlyList<string>> VerifySchemaAsync(CancellationToken cancellationToken)
        {
            var problems = new List<string>();
            foreach (var containerName in new[] { _webAppConfig.ContainerNameHistory, _webAppConfig.ContainerNameCurrent })
            {
                var problem = await CosmosSchema.CheckContainerAsync(
                    _cosmosClient, _webAppConfig.DatabaseName, containerName, PartitionKeyPath, cancellationToken);
                if (problem != null) problems.Add(problem);
            }

            return problems;
        }
    }
}
