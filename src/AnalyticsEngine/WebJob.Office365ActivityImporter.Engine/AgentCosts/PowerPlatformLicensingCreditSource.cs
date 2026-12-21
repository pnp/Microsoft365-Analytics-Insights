using DataUtils.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.AgentCosts
{
    /// <summary>
    /// Reads Copilot Studio consumption from Microsoft's Copilot Credit usage reports API (public preview), and the tenant's
    /// Copilot Credits capacity from the Power Platform licensing API.
    /// </summary>
    /// <remarks>
    /// <para><b>Consumption.</b> <c>POST /copilotstudio/licensing/reports/FeatureDetailsPerResource</c> starts a report
    /// (202, with <c>Location</c> and <c>Retry-After</c>); <c>GET</c> on that Location returns its status (200 with
    /// <c>status</c> Running, Succeeded or Failed - a 200 does not mean ready); on success its Location is the download,
    /// a gzip-compressed file. Microsoft documents delegated user tokens only, from a Global, Power Platform or Dynamics 365
    /// administrator, so these calls need the billing connection. The Entitlement Insight per-user routes
    /// (<c>/licensing/entitlements/MCSMessages/users</c>) are not called: Microsoft marks them deprecated, and where they were tested they refuse every identity (HTTP 403).
    /// See https://learn.microsoft.com/rest/api/power-platform/copilotstudio/licensing-reports/generate-licensing-report and
    /// https://learn.microsoft.com/power-platform/admin/programmability-tutorial-download-copilot-credit-usage-reports.</para>
    /// <para><b>Requests are never retried here.</b> A 429 on submission means "wait at least Retry-After"; resubmitting in
    /// a loop is exactly what Microsoft's tenant-wide service protection asks clients not to do. Each answer is returned to
    /// the importer, which records when to ask again and returns, so the import cycle never waits for a report.</para>
    /// <para><b>Location URLs are used unchanged</b>, but only when they point at the Power Platform API over HTTPS: the
    /// client attaches the billing administrator's token to every request, so an unexpected host is refused rather than
    /// followed.</para>
    /// <para><b>Capacity</b> (<c>/licensing/entitlements/MCSMessages</c>) still answers to the application identity, so an
    /// application-only instance (<c>delegated: false</c>) reads capacity and environment names only.</para>
    /// </remarks>
    public class PowerPlatformLicensingCreditSource : ICopilotStudioCreditSource
    {
        /// <summary>
        /// The entitlement that Copilot Studio Copilot Credits are billed under, read for capacity only.
        /// </summary>
        public const string EntitlementId = "MCSMessages";

        public const string ApiVersion = "2024-10-01";

        /// <summary>The usage report the importer reads: credits per agent, environment, product and feature.</summary>
        public const string UsageReportName = "FeatureDetailsPerResource";

        public const string BaseUrl = "https://api.powerplatform.com";

        /// <summary>Microsoft's documented default for the first Retry-After, used when a response carries none.</summary>
        public static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromMinutes(5);

        private readonly AutoThrottleHttpClient _httpClient;
        private readonly ILogger _logger;
        private readonly bool _delegated;

        public PowerPlatformLicensingCreditSource(AutoThrottleHttpClient httpClient, ILogger logger, bool delegated = false)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _delegated = delegated;
        }

        public bool CanReadConsumption => _delegated;

        /// <summary>The submission URL for <see cref="UsageReportName"/>.</summary>
        public static string ReportSubmissionUrl(string reportName = UsageReportName) =>
            $"{BaseUrl}/copilotstudio/licensing/reports/{reportName}?api-version={ApiVersion}";

        /// <summary>The JSON body of a report request. Dates are inclusive UTC days in the invariant calendar.</summary>
        public static string ReportRequestBody(DateTime startDate, DateTime endDate, string granularity, bool json) =>
            JsonConvert.SerializeObject(json
                ? (object)new { startDate = QueryDate(startDate), endDate = QueryDate(endDate), granularity, format = "json" }
                : new { startDate = QueryDate(startDate), endDate = QueryDate(endDate), granularity });

        public async Task<CopilotStudioReportSubmission> SubmitUsageReportAsync(DateTime startDate, DateTime endDate)
        {
            RequireDelegated();

            var url = ReportSubmissionUrl();
            using (var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(ReportRequestBody(startDate, endDate, "Daily", json: true), Encoding.UTF8, "application/json"),
            })
            using (var response = await _httpClient.SendAsync(request))
            {
                var retryAfter = RetryAfterOf(response);
                switch ((int)response.StatusCode)
                {
                    case 202:
                    case 200:
                        var operation = TrustedLocation(response, request.RequestUri, "the report request");
                        if (operation == null)
                        {
                            throw new AgentCostIncompleteReadException(
                                "Microsoft accepted the Copilot Credit usage report request but did not say where to follow it (no Location header). "
                                + "Nothing was stored; a new report will be requested later.");
                        }
                        return new CopilotStudioReportSubmission
                        {
                            Status = CopilotStudioReportSubmissionStatus.Accepted,
                            OperationUrl = operation,
                            RetryAfter = retryAfter,
                        };
                    case 429:
                        return new CopilotStudioReportSubmission { Status = CopilotStudioReportSubmissionStatus.Throttled, RetryAfter = retryAfter };
                    case 404:
                        return new CopilotStudioReportSubmission { Status = CopilotStudioReportSubmissionStatus.NotAvailable, RetryAfter = retryAfter };
                    case 400:
                        throw new AgentCostConfigurationException(
                            "Microsoft rejected the Copilot Credit usage report request as invalid (HTTP 400)"
                            + await ErrorDetailAsync(response)
                            + ". Microsoft keeps 30 days of report history by default; the request asked for "
                            + $"{QueryDate(startDate)} to {QueryDate(endDate)}.");
                    default:
                        ThrowIfRefused(response, "requesting the Copilot Credit usage report");
                        throw new HttpRequestException(
                            $"The Copilot Credit usage report request returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
                }
            }
        }

        public async Task<CopilotStudioReportOperationStatus> GetUsageReportOperationAsync(string operationUrl)
        {
            RequireDelegated();
            var url = RequireTrusted(operationUrl, "the report operation");

            using (var response = await _httpClient.GetAsync(url))
            {
                var status = new CopilotStudioReportOperationStatus
                {
                    HttpStatus = (int)response.StatusCode,
                    RetryAfter = RetryAfterOf(response),
                };

                switch ((int)response.StatusCode)
                {
                    case 200:
                    case 202:
                        break;
                    case 404:
                        status.State = CopilotStudioReportOperationState.NotFound;
                        return status;
                    case 429:
                    case 500:
                    case 502:
                    case 503:
                    case 504:
                        status.State = CopilotStudioReportOperationState.TryLater;
                        return status;
                    default:
                        ThrowIfRefused(response, "checking the Copilot Credit usage report");
                        throw new HttpRequestException(
                            $"Checking the Copilot Credit usage report returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
                }

                var content = response.Content == null ? null : await response.Content.ReadAsStringAsync();
                JObject body;
                try { body = string.IsNullOrWhiteSpace(content) ? null : JObject.Parse(content); }
                catch (JsonReaderException) { body = null; }

                var state = body?.GetValue("status", StringComparison.OrdinalIgnoreCase)?.ToString();
                if (string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase)
                    || (body == null && response.StatusCode == HttpStatusCode.Accepted))
                {
                    status.State = CopilotStudioReportOperationState.Running;
                    return status;
                }

                if (string.Equals(state, "Failed", StringComparison.OrdinalIgnoreCase))
                {
                    status.State = CopilotStudioReportOperationState.Failed;
                    status.Error = body.GetValue("error", StringComparison.OrdinalIgnoreCase)?.ToString();
                    return status;
                }

                if (string.Equals(state, "Succeeded", StringComparison.OrdinalIgnoreCase))
                {
                    status.State = CopilotStudioReportOperationState.Succeeded;
                    status.FileName = body.GetValue("fileName", StringComparison.OrdinalIgnoreCase)?.ToString();
                    status.DownloadUrl = TrustedLocation(response, new Uri(url), "the report download")
                        ?? (string.IsNullOrWhiteSpace(status.FileName)
                            ? null
                            : $"{BaseUrl}/copilotstudio/licensing/reports/{UsageReportName}/files/{Uri.EscapeDataString(status.FileName)}?api-version={ApiVersion}");
                    if (status.DownloadUrl == null)
                    {
                        throw new AgentCostIncompleteReadException(
                            "Microsoft reported the Copilot Credit usage report as generated but gave neither a download location nor a file name.");
                    }
                    return status;
                }

                // A 200 whose status is missing or unknown is not "still running": what it means is unknown.
                throw new AgentCostIncompleteReadException(
                    "Checking the Copilot Credit usage report returned HTTP 200 without a status the importer recognises, so it is "
                    + "not known whether the report is ready.");
            }
        }

        public async Task<int> ReadUsageReportAsync(string downloadUrl, Action<CopilotStudioReportRow> onRow)
        {
            RequireDelegated();
            var url = RequireTrusted(downloadUrl, "the report download");

            using (var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    throw new AgentCostIncompleteReadException(
                        "The generated Copilot Credit usage report file was not found when it was downloaded (HTTP 404).");
                }

                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    throw new AgentCostIncompleteReadException(
                        "The Copilot Credit usage report download returned partial content (HTTP 206). Nothing was stored.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    ThrowIfRefused(response, "downloading the Copilot Credit usage report");
                    throw new HttpRequestException(
                        $"Downloading the Copilot Credit usage report returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
                }

                using (var body = await response.Content.ReadAsStreamAsync())
                {
                    return CopilotStudioCreditReportParser.Read(body, onRow);
                }
            }
        }

        public async Task<CopilotStudioCapacitySnapshot> GetCapacityAsync()
        {
            var url = $"{BaseUrl}/licensing/entitlements/{EntitlementId}?api-version={ApiVersion}";
            var json = await GetJsonAsync(url, "Copilot Studio credit entitlement");
            return CopilotStudioCreditParser.ParseCapacity(json);
        }

        private void RequireDelegated()
        {
            if (!_delegated)
            {
                throw new InvalidOperationException(
                    "Copilot Studio consumption can only be read with a delegated administrator connection.");
            }
        }

        /// <summary>
        /// A date as the API expects it, in the invariant culture. An interpolated <c>{date:yyyy-MM-dd}</c> uses the
        /// CURRENT culture's calendar, so a th-TH host would ask for 2569.
        /// </summary>
        internal static string QueryDate(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        /// <summary>
        /// Whether a URL may be sent the billing administrator's token: HTTPS, on the Power Platform API host or one of its
        /// subdomains, with no credentials of its own.
        /// </summary>
        public static bool IsTrustedPowerPlatformUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort) return false;
            var host = uri.Host;
            return host.Equals("api.powerplatform.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".api.powerplatform.com", StringComparison.OrdinalIgnoreCase);
        }

        private static string RequireTrusted(string url, string what)
        {
            if (!IsTrustedPowerPlatformUrl(url))
            {
                throw new AgentCostIncompleteReadException(
                    $"Microsoft pointed {what} at an address outside https://api.powerplatform.com, so it was not followed: the "
                    + "billing administrator's sign-in token is only ever sent to the Power Platform API. Nothing was stored.");
            }
            return url;
        }

        /// <summary>The response's Location, resolved against the request and checked with <see cref="RequireTrusted"/>; null when absent.</summary>
        private static string TrustedLocation(HttpResponseMessage response, Uri requestUri, string what)
        {
            var location = response.Headers.Location;
            if (location == null) return null;
            var absolute = location.IsAbsoluteUri ? location : new Uri(requestUri, location);
            return RequireTrusted(absolute.AbsoluteUri, what);
        }

        /// <summary>The Retry-After the service sent, as a delay from now; null when none was sent.</summary>
        internal static TimeSpan? RetryAfterOf(HttpResponseMessage response)
        {
            var header = response.Headers.RetryAfter;
            if (header == null) return null;
            if (header.Delta.HasValue) return header.Delta.Value < TimeSpan.Zero ? TimeSpan.Zero : header.Delta.Value;
            if (header.Date.HasValue)
            {
                var delay = header.Date.Value - DateTimeOffset.UtcNow;
                return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
            }
            return null;
        }

        /// <summary>
        /// A 401 means the connected account's token was not accepted - it must reconnect. A 403 means it was accepted but the
        /// account is not a Global, Power Platform or Dynamics 365 administrator, which is what the reports API requires.
        /// </summary>
        private void ThrowIfRefused(HttpResponseMessage response, string what)
        {
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new AgentCostAdminRoleRequiredException(
                    $"Microsoft refused {what} (HTTP 403): the connected billing administrator must be a Global Administrator, Power "
                    + "Platform Administrator or Dynamics 365 Administrator. Give the account one of those roles, or reconnect with an "
                    + "account that has one. Azure costs and Copilot Credits capacity are unaffected.");
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new AgentCostAuthorisationException(
                    $"Microsoft didn't accept the connected billing administrator's sign-in token when {what} (HTTP 401). "
                    + "The sign-in may have expired or been revoked: reconnect in Administration > Copilot Studio billing connection. "
                    + "Azure costs and Copilot Credits capacity are unaffected.");
            }
        }

        /// <summary>A short, single-line excerpt of an error body, which Microsoft uses to name, for example, the earliest permitted date.</summary>
        private static async Task<string> ErrorDetailAsync(HttpResponseMessage response)
        {
            try
            {
                var content = response.Content == null ? null : await response.Content.ReadAsStringAsync();
                if (string.IsNullOrWhiteSpace(content)) return string.Empty;
                string message = null;
                try
                {
                    var json = JObject.Parse(content);
                    message = (json.SelectToken("error.message") ?? json.SelectToken("message") ?? json.SelectToken("error"))?.ToString();
                }
                catch (JsonReaderException) { }
                message = (message ?? content).Replace('\r', ' ').Replace('\n', ' ').Trim();
                return message.Length == 0 ? string.Empty : ": " + (message.Length > 300 ? message.Substring(0, 300) : message);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// Environment id =&gt; display name. Never throws: an environment name only makes a report easier to
        /// read, so failing to resolve one must not cost the customer the billing data it decorates. The usage report
        /// carries environment names itself, so this is only asked for rows that arrive without one.
        /// </summary>
        public async Task<IReadOnlyDictionary<string, string>> GetEnvironmentNamesAsync()
        {
            if (!_delegated) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                var url = $"{BaseUrl}/environmentmanagement/environments?api-version={ApiVersion}";
                var json = await GetJsonAsync(url, "Power Platform environments");
                return CopilotStudioCreditParser.ParseEnvironmentNames(json);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Couldn't resolve Power Platform environment names ({ex.Message}). "
                    + "Copilot Studio credit rows without a name in the usage report will be stored with environment IDs only.");
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// One licensing API read (capacity, environments). A 200 whose body is blank or is not a JSON object throws
        /// <see cref="AgentCostIncompleteReadException"/> (#812, #847): its content is unknown, which is not the same as empty.
        /// </summary>
        private async Task<JObject> GetJsonAsync(string url, string what)
        {
            using (var response = await _httpClient.GetAsyncWithThrottleRetries(url, _logger))
            {
                // 204 No Content is a documented response and simply means there is nothing to report.
                if (response.StatusCode == HttpStatusCode.NoContent)
                {
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                {
                    if (_delegated) ThrowIfRefused(response, $"reading {what}");

                    // Capacity is read with the application identity.
                    throw new AgentCostAuthorisationException(
                        $"The Power Platform licensing API refused the request for {what} with HTTP {(int)response.StatusCode} ({response.StatusCode}). "
                        + (response.StatusCode == HttpStatusCode.Unauthorized
                            ? "The API did not accept authentication. Check the runtime app's tenant and token audience (https://api.powerplatform.com). "
                            : "This does not prove that a role is missing. Verify that the Power Platform reader role is assigned at tenant scope to the enterprise application the importer actually uses; "
                              + "New-PowerAppManagementApp is the legacy, broader alternative, not an extra requirement. ")
                        + "If the assignment is already verified, do not recreate it or grant a broader role blindly: test the failing endpoint with the same runtime app identity "
                        + "and retain the API response and request/correlation ID privately for Microsoft support. "
                        + "Other imports are unaffected.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"The Power Platform licensing API returned HTTP {(int)response.StatusCode} ({response.StatusCode}) for {what}.");
                }

                var content = response.Content == null ? null : await response.Content.ReadAsStringAsync();
                if (string.IsNullOrWhiteSpace(content))
                {
                    // Not the documented 204: a 200 that lost its body. Neither the message nor the log carries the body.
                    throw new AgentCostIncompleteReadException(
                        $"The Power Platform licensing API answered the {what} request with HTTP 200 and an empty body, so what it "
                        + "holds is unknown. This is a failed read, not an empty one; it will be retried on the next cycle.");
                }

                try
                {
                    return JObject.Parse(content);
                }
                catch (JsonReaderException)
                {
                    throw new AgentCostIncompleteReadException(
                        $"The Power Platform licensing API answered the {what} request with HTTP 200 and a body that is not a JSON "
                        + "object, so what it holds is unknown. This is a failed read, not an empty one; it will be retried on the next cycle.");
                }
            }
        }
    }

    /// <summary>
    /// Thrown when a cost API rejects authentication or authorisation. Typed separately so the importer
    /// preserves actionable guidance without treating a refused read as an empty successful import.
    /// </summary>
    public class AgentCostAuthorisationException : Exception
    {
        public AgentCostAuthorisationException(string message) : base(message) { }
        public AgentCostAuthorisationException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>
    /// The usage reports API answered HTTP 403: the connected account's token was accepted, but the account is not a
    /// Global, Power Platform or Dynamics 365 administrator, which Microsoft requires. Unlike a 401 or a failed token
    /// refresh, signing the same account in again does not help, so the connection is not marked as needing a reconnect;
    /// it is recorded as its own state, which the next accepted request clears. Still an authorisation failure everywhere
    /// else: never retried, never read as an empty import.
    /// </summary>
    public class AgentCostAdminRoleRequiredException : AgentCostAuthorisationException
    {
        public AgentCostAdminRoleRequiredException(string message) : base(message) { }
        public AgentCostAdminRoleRequiredException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>
    /// Thrown when a read could not complete, so only part of what was asked for is known.
    /// </summary>
    /// <remarks>
    /// A partial read must never be stored as if it were the whole window: the Copilot Studio import replaces each day the
    /// report has rows for, so a report truncated part-way through a day would replace that day with only some of its
    /// figures, and the report would show a fall in spend that never happened. Failing the run keeps the last good figures.
    /// </remarks>
    public class AgentCostIncompleteReadException : Exception
    {
        public AgentCostIncompleteReadException(string message) : base(message) { }
    }

    /// <summary>
    /// Thrown when a cost API rejects the request itself as invalid - an HTTP 400 for a grouping, filter or date range it does
    /// not accept, or a 404 for a scope that does not exist (a mistyped path, a cancelled subscription).
    /// </summary>
    /// <remarks>
    /// Typed separately because, like a refusal, sending the same request again cannot succeed: retrying it every
    /// cycle only re-reads every healthy scope alongside it and writes the same error row again. The fix is a
    /// setting, so a changed configuration is retried straight away.
    /// </remarks>
    public class AgentCostConfigurationException : Exception
    {
        public AgentCostConfigurationException(string message) : base(message) { }
    }
}
