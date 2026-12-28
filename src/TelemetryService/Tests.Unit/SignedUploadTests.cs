using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using UsageReporting;
using Web.Auth;
using Web.Config;
using Web.Dashboard;

namespace Tests.Unit;

[TestClass]
public class SignedUploadTests
{
    private static readonly Uri Endpoint = new("/api/Telemetry", UriKind.Relative);

    [TestMethod]
    public async Task SignedUpload_AcceptsWithoutSharedSecret_RejectsConcurrentReplay_LabelsOldAndNewRows()
    {
        using var factory = new TelemetryWebAppFactory();
        using var client = factory.CreateApiClient();
        var config = factory.Services.GetRequiredService<WebAppConfig>();
        config.TelemetrySecret = null;
        config.TelemetryRolloutUtc = null;
        var oldId = Guid.Empty.ToString("N");
        factory.Store.Seed(TestData.Client(oldId, DateTime.UtcNow.AddDays(-1)));
        using var key = RSA.Create(2048);
        var model = TestData.Client(oldId, build: "Καλημέρα");
        using var original = SignedTelemetry.CreateRequest(Endpoint, model, key);
        using var replay = await Copy(original);
        var responses = await Task.WhenAll(client.SendAsync(original), client.SendAsync(replay));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict },
            responses.Select(r => r.StatusCode).ToArray());
        Assert.HasCount(1, factory.Store.SavedModels);
        Assert.AreEqual("Καλημέρα", factory.Store.SavedModels.Single().BuildVersionLabel);
        Assert.AreNotEqual(oldId, model.AnonClientId);

        using var dashboard = await client.SendAsync(TestRequests.Get("/api/Telemetry/clients",
            roles: DashboardAuthorization.RequiredRole, scopes: DashboardAuthorization.RequiredScope));
        var rows = await dashboard.Content.ReadFromJsonAsync<ClientSummary[]>();
        Assert.AreEqual(1, rows!.Single(c => c.AnonClientId == oldId).UploadProtocolVersion);
        Assert.AreEqual(2, rows!.Single(c => c.AnonClientId == model.AnonClientId).UploadProtocolVersion);
    }

    [TestMethod]
    public async Task DetachedProof_CoversEveryByte_AndCannotClaimAnotherKeyOrUseLegacyFallback()
    {
        using var factory = new TelemetryWebAppFactory();
        using var client = factory.CreateApiClient();
        using var key = RSA.Create(2048);
        using var other = RSA.Create(2048);
        var report = TestData.Client("unused", aiDataPoints: 100);
        using var original = SignedTelemetry.CreateRequest(Endpoint, report, key);
        var bytes = await original.Content!.ReadAsByteArrayAsync();
        var body = Encoding.UTF8.GetString(bytes);
        foreach (var modified in new[]
        {
            body + " ",
            body.Replace(":100,", ":200,"),
            body.Replace(report.AnonClientId, "v2-" + new string('0', 64)),
            body.Replace(JsonConvert.SerializeObject(report.Generated), JsonConvert.SerializeObject(DateTime.UtcNow.AddMinutes(-1))),
        })
        {
            Assert.AreNotEqual(body, modified);
            using var changed = await Copy(original, modified);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.SendAsync(changed)).StatusCode);
        }

        using var substituted = await Copy(original);
        substituted.Headers.Remove(SignedTelemetry.KeyHeader);
        substituted.Headers.Remove(SignedTelemetry.SignatureHeader);
        substituted.Headers.Add(SignedTelemetry.KeyHeader, Convert.ToBase64String(other.ExportParameters(false).Modulus!));
        substituted.Headers.Add(SignedTelemetry.SignatureHeader,
            Convert.ToBase64String(other.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.SendAsync(substituted)).StatusCode);
        using var malformed = await Copy(original);
        malformed.Headers.Add(SignedTelemetry.KeyHeader, "duplicate");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.SendAsync(malformed)).StatusCode);

        var legacy = new TelemetryPayload(report, TelemetryWebAppFactory.SharedSecret);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Endpoint, legacy)).StatusCode);
        report.UploadProtocolVersion = null;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Endpoint, legacy)).StatusCode);
        Assert.IsEmpty(factory.Store.SavedModels);
    }

    [TestMethod]
    [DataRow(-16)]
    [DataRow(16)]
    public async Task BothProtocols_RejectOutOfWindowEvenWithValidProof(int minutes)
    {
        using var factory = new TelemetryWebAppFactory();
        using var client = factory.CreateApiClient();
        using var key = RSA.Create(2048);
        var report = TestData.Client(Guid.Empty.ToString("N"), DateTime.UtcNow.AddMinutes(minutes));
        var legacy = new TelemetryPayload(report, TelemetryWebAppFactory.SharedSecret);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Endpoint, legacy)).StatusCode);
        using var original = SignedTelemetry.CreateRequest(Endpoint, report, key);
        report.Generated = DateTime.UtcNow.AddMinutes(minutes);
        var json = JsonConvert.SerializeObject(new TelemetryPayload { StatsModel = report });
        using var signed = await Copy(original, json);
        signed.Headers.Remove(SignedTelemetry.SignatureHeader);
        signed.Headers.Add(SignedTelemetry.SignatureHeader, Convert.ToBase64String(
            key.SignData(Encoding.UTF8.GetBytes(json), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.SendAsync(signed)).StatusCode);
        Assert.IsEmpty(factory.Store.SavedModels);
    }

    [TestMethod]
    public async Task Legacy_RejectsReplayAndClosesAfterCutoffButSignedStillWorks()
    {
        using var factory = new TelemetryWebAppFactory();
        using var client = factory.CreateApiClient();
        var config = factory.Services.GetRequiredService<WebAppConfig>();
        var report = TestData.Client(Guid.Empty.ToString("N"));
        var legacy = new TelemetryPayload(report, TelemetryWebAppFactory.SharedSecret);
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync(Endpoint, legacy)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Endpoint, legacy)).StatusCode);
        config.TelemetryRolloutUtc = "2000-01-01T00:00:00Z";
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Endpoint, legacy)).StatusCode);
        using var key = RSA.Create(2048);
        using var signed = SignedTelemetry.CreateRequest(Endpoint, report, key);
        Assert.AreEqual(HttpStatusCode.OK, (await client.SendAsync(signed)).StatusCode);
    }

    private static async Task<HttpRequestMessage> Copy(HttpRequestMessage source, string? body = null)
    {
        var copy = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(body ?? await source.Content!.ReadAsStringAsync(), Encoding.UTF8, "application/json"),
        };
        foreach (var header in source.Headers) copy.Headers.Add(header.Key, header.Value);
        return copy;
    }
}
