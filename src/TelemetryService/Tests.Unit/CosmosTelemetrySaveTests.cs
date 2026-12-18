using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Web.Storage;

namespace Tests.Unit;

[TestClass]
public class CosmosTelemetrySaveTests
{
    [TestMethod]
    public async Task SaveOrUpdate_PartitionsHistoryAndCurrentByTheSameAnonymousClient()
    {
        using var gateway = new CosmosGateway();
        using var client = CreateClient(gateway);
        var store = new CosmosTelemetrySaveAdaptor(client, new StorageConfig());
        var report = TestData.Client("contoso-install", new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        await store.SaveOrUpdate(report);

        CollectionAssert.AreEqual(new[] { "history", "current" }, gateway.Writes.Select(w => w.Container).ToArray());
        foreach (var write in gateway.Writes)
        {
            Assert.IsTrue(write.Body.TryGetProperty("AnonClientId", out var clientId),
                $"The {write.Container} document must have a root /AnonClientId.");
            Assert.AreEqual(report.AnonClientId, clientId.GetString());
            CollectionAssert.AreEqual(new[] { report.AnonClientId }, JsonSerializer.Deserialize<string[]>(write.PartitionKey));
        }
        var history = gateway.Writes[0].Body;
        Assert.AreEqual($"{report.AnonClientId}-{report.Generated!.Value.Ticks}", history.GetProperty("id").GetString());
        Assert.AreEqual(report.AnonClientId, history.GetProperty("Update").GetProperty("AnonClientId").GetString());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public async Task LoadAllCurrent_NonPositiveCapReturnsEmptyWithoutReadingDocuments(int maxItems)
    {
        using var gateway = new CosmosGateway();
        using var client = CreateClient(gateway);
        var store = new CosmosTelemetrySaveAdaptor(client, new StorageConfig());

        Assert.AreEqual(0, (await store.LoadAllCurrentAsync(maxItems)).Count);
    }

    private static CosmosClient CreateClient(CosmosGateway gateway) =>
        new(CosmosGateway.Endpoint, Convert.ToBase64String(new byte[64]), new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            HttpClientFactory = () => new HttpClient(gateway, disposeHandler: false),
        });

    private sealed class StorageConfig : IStatsServiceCosmosConfig
    {
        public string DatabaseName { get; set; } = "telemetry";
        public string ContainerNameHistory { get; set; } = "history";
        public string ContainerNameCurrent { get; set; } = "current";
    }

    private sealed class CosmosGateway : HttpMessageHandler
    {
        internal const string Endpoint = "https://cosmos.contoso.example/";
        internal readonly List<(string Container, string PartitionKey, JsonElement Body)> Writes = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (request.Method == HttpMethod.Get && path.Length == 0)
            {
                return Json($$"""
                    {"id":"contoso","userConsistencyPolicy":{"defaultConsistencyLevel":"Session"},
                     "readableLocations":[{"name":"Test","databaseAccountEndpoint":"{{Endpoint}}"}],
                     "writableLocations":[{"name":"Test","databaseAccountEndpoint":"{{Endpoint}}"}]}
                    """);
            }
            if (request.Method == HttpMethod.Get && path is ["dbs", "telemetry", "colls", var container])
            {
                return Json($$$"""
                    {"id":"{{{container}}}","_rid":"kAAAALxJAAA=","partitionKey":{"paths":["/AnonClientId"],"kind":"Hash","version":2}}
                    """);
            }
            if (request.Method == HttpMethod.Post && path is ["dbs", "telemetry", "colls", var target, "docs"])
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var document = JsonDocument.Parse(body);
                var partitionKey = request.Headers.GetValues("x-ms-documentdb-partitionkey").Single();
                Writes.Add((target, partitionKey, document.RootElement.Clone()));
                return Json(body);
            }
            throw new InvalidOperationException($"Unexpected Cosmos gateway request: {request.Method} {request.RequestUri.AbsolutePath}.");
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }
}
