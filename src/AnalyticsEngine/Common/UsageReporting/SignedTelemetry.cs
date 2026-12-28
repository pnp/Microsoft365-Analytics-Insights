using Newtonsoft.Json;
using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace UsageReporting
{
    /// <summary>
    /// V2 uses a single public key format: an unsigned, big-endian RSA-2048 modulus with
    /// exponent 65537. The ID namespace is disjoint from both hexadecimal legacy formats.
    /// </summary>
    public static class SignedTelemetry
    {
        public const int Version = 2;
        public const int KeyBits = 2048;
        public const string KeyHeader = "X-Telemetry-Public-Key";
        public const string SignatureHeader = "X-Telemetry-Signature";
        private static readonly byte[] Exponent = { 1, 0, 1 };

        public static HttpRequestMessage CreateRequest(Uri endpoint, AnonUsageStatsModel report, RSA key)
        {
            var parameters = key.ExportParameters(false);
            if (key.KeySize != KeyBits || !parameters.Exponent.SequenceEqual(Exponent))
                throw new CryptographicException("Unexpected telemetry key format.");

            report.UploadProtocolVersion = Version;
            report.AnonClientId = ClientId(parameters.Modulus);
            report.Generated = DateTime.UtcNow;
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new TelemetryPayload { StatsModel = report }));
            var signature = key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(bytes) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            request.Headers.Add(KeyHeader, Convert.ToBase64String(parameters.Modulus));
            request.Headers.Add(SignatureHeader, Convert.ToBase64String(signature));
            return request;
        }

        public static bool Verify(string clientId, byte[] body, string publicKey, string signature)
        {
            // Reject malformed or duplicate headers before allocating a crypto provider.
            if (publicKey?.Length != 344 || signature?.Length != 344) return false;
            try
            {
                var modulus = Convert.FromBase64String(publicKey);
                var proof = Convert.FromBase64String(signature);
                if (modulus.Length != KeyBits / 8 || proof.Length != KeyBits / 8
                    || modulus[0] < 128 || (modulus[modulus.Length - 1] & 1) == 0
                    || clientId != ClientId(modulus)) return false;

                using (var rsa = RSA.Create())
                {
                    rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = Exponent });
                    return rsa.VerifyData(body, proof, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                }
            }
            catch (FormatException) { return false; }
            catch (CryptographicException) { return false; }
        }

        private static string ClientId(byte[] modulus)
        {
            using (var hash = SHA256.Create())
                return "v2-" + BitConverter.ToString(hash.ComputeHash(modulus)).Replace("-", "").ToLowerInvariant();
        }
    }
}
