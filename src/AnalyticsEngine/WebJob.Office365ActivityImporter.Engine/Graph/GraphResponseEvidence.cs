using Microsoft.Graph.Models.ODataErrors;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Serialization;
using Microsoft.Kiota.Http.HttpClientLibrary.Extensions;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace WebJob.Office365ActivityImporter.Engine.Graph
{
    /// <summary>Validates responses used as evidence for subscription, identity, licence or usage-report decisions.</summary>
    internal static class GraphResponseEvidence
    {
        private sealed class DirectResponseOption : IRequestOption
        {
            internal bool Collection { get; set; }
            internal Action<HttpStatusCode> ObserveStatus { get; set; }
        }
        internal static readonly IRequestOption RequireDirect = new DirectResponseOption();
        internal static readonly IRequestOption RequireCollection = new DirectResponseOption { Collection = true };
        internal static IRequestOption CaptureDirectStatus(Action<HttpStatusCode> observe) => new DirectResponseOption { ObserveStatus = observe };
        internal static void ReportDirectStatus(HttpRequestMessage request, HttpStatusCode status) =>
            request.GetRequestOption<DirectResponseOption>()?.ObserveStatus?.Invoke(status);
        internal static bool IsRequired(HttpRequestMessage request) => request.GetRequestOption<DirectResponseOption>() != null;
        internal static bool RequiresCollection(HttpRequestMessage request) => request.GetRequestOption<DirectResponseOption>()?.Collection == true;

        // Kiota can turn a non-array value into an empty List and a non-string nextLink into null.
        // Check the wire envelope before either conversion can authorize a reconciliation.
        internal static async Task CheckCollectionAsync(HttpContent buffered, Uri requestUri, int maxBytes, CancellationToken cancellationToken)
        {
            var stream = await buffered.ReadAsStreamAsync().ConfigureAwait(false);
            if (!stream.CanSeek || stream.Length > maxBytes)
                throw new InvalidOperationException("Graph collection response could not be checked within the page limit.");
            try
            {
                using (var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
                        throw new GraphCollectionEnvelopeException();
                    if (root.TryGetProperty("@odata.nextLink", out var next)
                        && (next.ValueKind != JsonValueKind.String || !Uri.TryCreate(next.GetString(), UriKind.Absolute, out var url)
                            || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 || url.Fragment.Length != 0
                            || !string.Equals(url.Authority, requestUri.Authority, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(url.AbsolutePath, requestUri.AbsolutePath, StringComparison.OrdinalIgnoreCase)
                            || url.Query.Length <= 1))
                        throw new GraphCollectionEnvelopeException();
                }
            }
            finally { stream.Position = 0; } // Kiota still decodes the original body and all its fields.
        }

        internal static void CheckDailyReportPage(HttpResponseMessage response, Uri requestUri, string body, int pageNumber)
        {
            if (response.StatusCode != HttpStatusCode.OK || !requestUri.Equals(response.RequestMessage?.RequestUri))
                throw new HttpRequestException($"Graph report page {pageNumber} did not return HTTP 200 from the requested endpoint (received HTTP {(int)response.StatusCode}).");

            try
            {
                using (var document = JsonDocument.Parse(body))
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                        throw new GraphPageWithoutValueException(pageNumber);

                    // The report's DTO defaults must not hide an ambiguous value array or turn a malformed
                    // next link into the end of the report. Graph omits the link on a true terminal page.
                    var sawValue = false;
                    var sawNextLink = false;
                    foreach (var member in document.RootElement.EnumerateObject())
                    {
                        if (string.Equals(member.Name, "value", StringComparison.OrdinalIgnoreCase))
                        {
                            if (sawValue || !member.NameEquals("value")) throw new GraphCollectionEnvelopeException();
                            if (member.Value.ValueKind != JsonValueKind.Array) throw new GraphPageWithoutValueException(pageNumber);
                            sawValue = true;
                        }
                        else if (string.Equals(member.Name, "@odata.nextLink", StringComparison.OrdinalIgnoreCase))
                        {
                            if (sawNextLink || !member.NameEquals("@odata.nextLink") || member.Value.ValueKind != JsonValueKind.String
                                || !Uri.TryCreate(member.Value.GetString(), UriKind.Absolute, out var next)
                                || next.Scheme != Uri.UriSchemeHttps || next.UserInfo.Length != 0 || next.Fragment.Length != 0
                                || !string.Equals(next.Authority, requestUri.Authority, StringComparison.OrdinalIgnoreCase))
                                throw new GraphCollectionEnvelopeException();
                            sawNextLink = true;
                        }
                        else if (string.Equals(member.Name, "error", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new GraphCollectionEnvelopeException();
                        }
                    }
                    if (!sawValue) throw new GraphPageWithoutValueException(pageNumber);
                }
            }
            catch (JsonException)
            {
                throw new GraphPageWithoutValueException(pageNumber);
            }
        }

        internal static void CheckSkuHolderContinuation(Uri uri, string filter, int pageSize)
        {
            // Graph's /users nextLink carries the original query and an opaque $skiptoken.
            // Verify the scope, then let Kiota send the original URL without rebuilding it.
            var query = HttpUtility.ParseQueryString(uri.Query);
            var token = query.GetValues("$skiptoken");
            if (token?.Length != 1 || string.IsNullOrWhiteSpace(token[0])
                || !Matches("$filter", filter, required: true)
                || !Matches("$select", "userPrincipalName", required: false)
                || !Matches("$top", pageSize.ToString(CultureInfo.InvariantCulture), required: false)
                || query.AllKeys.Any(key => key != "$skiptoken" && key != "$filter" && key != "$select" && key != "$top"))
                throw new GraphCollectionEnvelopeException();

            bool Matches(string key, string expected, bool required)
            {
                var values = query.GetValues(key);
                return values == null ? !required : values.Length == 1 && values[0] == expected;
            }
        }

        // Leave authentication challenges intact for the SDK/transport. The HTTP retry middleware
        // still receives every error response, with its original status and headers.
        internal static bool CheckErrorBody(int status) => status >= 400 && status < 600 && status != 401 && status != 407;

        internal const int MaxErrorBytes = 64 * 1024;

        internal static async Task<bool> HasStructuredErrorAsync(HttpContent buffered, CancellationToken cancellationToken)
        {
            // Use the SDK's own error model, not a MIME check or a second, more permissive JSON parser.
            // A small independent buffer leaves the stream and the full valid error intact for Kiota.
            // LoadIntoBufferAsync does not reapply its limit to content already buffered by the transport.
            if (buffered.Headers.ContentLength > MaxErrorBytes) return false;
            var source = await buffered.ReadAsStreamAsync().ConfigureAwait(false);
            if (!source.CanSeek || source.Length > MaxErrorBytes) return false;
            using (var stream = new MemoryStream(await buffered.ReadAsByteArrayAsync().ConfigureAwait(false), writable: false))
            {
                try
                {
                    var mediaType = buffered.Headers.ContentType.MediaType.ToLowerInvariant();
                    var node = await ParseNodeFactoryRegistry.DefaultInstance.GetRootParseNodeAsync(mediaType, stream, cancellationToken).ConfigureAwait(false);
                    var error = node.GetObjectValue(ODataError.CreateFromDiscriminatorValue);
                    return !string.IsNullOrWhiteSpace(error?.Error?.Code);
                }
                catch (Exception ex) when (ex is JsonException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
                {
                    return false;
                }
            }
        }

        internal static bool HasResourceNotFoundCode(ApiException ex)
        {
            var code = (ex as ODataError)?.Error?.Code;
            return string.Equals(code, "Request_ResourceNotFound", StringComparison.OrdinalIgnoreCase)
                || string.Equals(code, "ResourceNotFound", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool ConfirmsNotFound(ApiException ex) =>
            ex.ResponseStatusCode == (int)HttpStatusCode.NotFound && HasResourceNotFoundCode(ex);
    }

    internal sealed class GraphCollectionEnvelopeException : InvalidOperationException
    {
        internal GraphCollectionEnvelopeException() : base("Graph did not return a complete collection page with a value array and a usable continuation.") { }
    }

    internal sealed class GraphDecisionRedirectException : ApiException
    {
        internal GraphDecisionRedirectException(int status)
            : base($"HTTP {status}: a redirect is not an answer from the requested Graph endpoint. It was not followed.")
        {
            ResponseStatusCode = status;
        }
    }
}
