using Common.Entities.Config;
using Common.Entities.State;
using DataUtils;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Security.Cryptography;
using System.Threading.Tasks;
using UsageReporting;

namespace WebJob.Office365ActivityImporter.Engine.StatsUploader
{
    internal sealed class TelemetrySigningKey
    {
        internal const string Row = "v2";
        private const string Purpose = "AnalyticsState.TelemetrySigning.v2";
        private readonly IConditionalKeyValueStore _store;
        private readonly Func<Task<AgentCostTokenProtection>> _protection;

        public TelemetrySigningKey(IConditionalKeyValueStore store, Func<Task<AgentCostTokenProtection>> protection)
        {
            _store = store;
            _protection = protection;
        }

        public static TelemetrySigningKey ForConfig(AppConfig config)
        {
            var store = StateStore.TryOpen(config, StatePartitions.TelemetrySigning) as IConditionalKeyValueStore;
            return new TelemetrySigningKey(store, async () =>
            {
                var certificate = config.UseClientCertificate
                    ? await AuthHelper.RetrieveKeyVaultCertificate(AuthHelper.CertificateName, config.KeyVaultUrl, NullLogger.Instance)
                    : null;
                if (config.UseClientCertificate && certificate?.HasPrivateKey != true)
                    throw new InvalidOperationException("Runtime certificate unavailable.");
                return new AgentCostTokenProtection(config.ClientSecret, certificate, Purpose);
            });
        }

        public async Task<RSA> OpenAsync()
        {
            if (_store == null)
                throw new InvalidOperationException("Anonymous reporting requires durable AnalyticsState storage.");
            try
            {
                var protection = await _protection();
                var entry = await _store.GetVersionedAsync(Row);
                if (entry.Value == null)
                {
                    string envelope;
                    using (var generated = new RSACng(SignedTelemetry.KeyBits))
                    {
                        var bytes = generated.Key.Export(CngKeyBlobFormat.Pkcs8PrivateBlob);
                        try { envelope = protection.Protect(bytes); }
                        finally { Array.Clear(bytes, 0, bytes.Length); }
                    }
                    // Concurrent first starts must sign with the same durable winner, never a losing key.
                    await _store.TrySetStringAsync(Row, envelope, entry.VersionToken);
                    entry = await _store.GetVersionedAsync(Row);
                }

                var plaintext = protection.Unprotect(entry.Value);
                try
                {
                    using (var key = CngKey.Import(plaintext, CngKeyBlobFormat.Pkcs8PrivateBlob))
                        return new RSACng(key);
                }
                finally { Array.Clear(plaintext, 0, plaintext.Length); }
            }
            catch (Exception)
            {
                // Do not propagate storage, certificate or envelope details to the importer's error log.
                // An unavailable or unreadable row is NOT evidence that a key was lost.
                throw new InvalidOperationException("Cannot open the protected telemetry signing key. Check runtime credentials and AnalyticsState access.");
            }
        }
    }
}
