using Azure.Core;
using Common.Entities.State;
using DataUtils.Http;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.AgentCosts
{
    /// <summary>Bearer injection without the optional raw HTTP message tracer: billing payloads stay private.</summary>
    public sealed class AgentCostDelegatedHttpClient : AutoThrottleHttpClient
    {
        public const string ReconnectDiagnostic = "agentCosts.import.reconnectNeeded";
        public const string TokenUnavailableDiagnostic = "agentCosts.import.tokenUnavailable";

        /// <summary>
        /// The delegated token was accepted, but the usage reports API refused it (HTTP 403): Microsoft requires the account
        /// to be a Global, Power Platform or Dynamics 365 administrator. Reconnecting the same account does not fix it, so
        /// it is reported separately from <see cref="ReconnectDiagnostic"/>.
        /// </summary>
        public const string AdminRoleRequiredDiagnostic = "agentCosts.import.adminRoleRequired";

        /// <summary>
        /// Written by versions before the usage reports API, when Microsoft refused the deprecated per-user routes (#914).
        /// Never written now; kept so the portal can still explain an import-log row an earlier version left behind.
        /// </summary>
        public const string LegacyRouteRefusedDiagnostic = "agentCosts.import.routeRefused";

        /// <summary>Microsoft's service protection refused a report request (HTTP 429); no report was started.</summary>
        public const string ReportsBusyDiagnostic = "agentCosts.import.reportsBusy";

        /// <summary>The usage reports API answered 404: licensing reports aren't available for the tenant.</summary>
        public const string ReportsUnavailableDiagnostic = "agentCosts.import.reportsUnavailable";

        /// <summary>
        /// Stored in the import log instead of an error when there is no delegated connection. Kept equal to
        /// <c>AgentCostImportNames.ConnectionRequired</c>, which the report store reads.
        /// </summary>
        public const string ConnectionRequiredDiagnostic = "agentCosts.import.connectionRequired";

        public AgentCostDelegatedHttpClient(ILogger logger, AgentCostDelegatedTokenProvider provider, string version)
            : base(false, logger, new BillingAuthHandler(provider, version))
        {
        }

        private sealed class BillingAuthHandler : DelegatingHandler
        {
            private readonly AgentCostDelegatedTokenProvider _provider;
            private readonly string _version;
            private readonly SemaphoreSlim _tokenGate = new SemaphoreSlim(1, 1);
            private AccessToken _token;

            public BillingAuthHandler(AgentCostDelegatedTokenProvider provider, string version)
            {
                _provider = provider;
                _version = version;
                InnerHandler = new HttpClientHandler();
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                // One caller renews the token while any others wait for it: concurrent redemptions of a rotating refresh
                // token could invalidate each other.
                string token;
                await _tokenGate.WaitAsync(cancellationToken);
                try
                {
                    if (_token.ExpiresOn < DateTimeOffset.UtcNow.AddMinutes(5))
                    {
                        try { _token = await _provider.AcquireAsync(_version); }
                        catch (AgentCostConnectionException ex)
                        {
                            if (ex.Code == "tokenUnavailable")
                                throw new InvalidOperationException(TokenUnavailableDiagnostic);
                            throw new AgentCostAuthorisationException(ReconnectDiagnostic);
                        }
                    }
                    token = _token.Token;
                }
                finally { _tokenGate.Release(); }
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return await base.SendAsync(request, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Consumption uses the selected billing connection; capacity keeps its independently working application identity.
    /// Records what Microsoft's answers mean for the connection.
    /// </summary>
    /// <remarks>
    /// A token Microsoft no longer accepts (HTTP 401, or a refresh that fails) means the connection must be renewed, so it
    /// is marked as needing a reconnect. A 403 from the usage reports API means the account lacks a Global, Power Platform
    /// or Dynamics 365 administrator role: the sign-in is valid, so that is recorded as its own state rather than sending the
    /// administrator round a reconnect loop, and the next accepted request clears it - together with any "route refused"
    /// marker an earlier version recorded when Microsoft withdrew the per-user routes.
    /// </remarks>
    public sealed class DelegatedAgentCostSource : ICopilotStudioCreditSource
    {
        private readonly ICopilotStudioCreditSource _consumption;
        private readonly ICopilotStudioCreditSource _capacity;
        private readonly AgentCostConnectionStore _store;
        private readonly string _version;
        private bool _answered;

        public DelegatedAgentCostSource(ICopilotStudioCreditSource consumption, ICopilotStudioCreditSource capacity,
            AgentCostConnectionStore store, string version)
        {
            _consumption = consumption;
            _capacity = capacity;
            _store = store;
            _version = version;
        }

        public bool CanReadConsumption => true;

        public Task<CopilotStudioCapacitySnapshot> GetCapacityAsync() => _capacity.GetCapacityAsync();
        public Task<IReadOnlyDictionary<string, string>> GetEnvironmentNamesAsync() => _consumption.GetEnvironmentNamesAsync();

        public Task<CopilotStudioReportSubmission> SubmitUsageReportAsync(DateTime startDate, DateTime endDate) =>
            WithConnectionStateAsync(() => _consumption.SubmitUsageReportAsync(startDate, endDate));

        public Task<CopilotStudioReportOperationStatus> GetUsageReportOperationAsync(string operationUrl) =>
            WithConnectionStateAsync(() => _consumption.GetUsageReportOperationAsync(operationUrl));

        public Task<int> ReadUsageReportAsync(string downloadUrl, Action<CopilotStudioReportRow> onRow) =>
            WithConnectionStateAsync(() => _consumption.ReadUsageReportAsync(downloadUrl, onRow));

        private async Task<T> WithConnectionStateAsync<T>(Func<Task<T>> read)
        {
            T result;
            try { result = await read(); }
            catch (AgentCostAdminRoleRequiredException ex)
            {
                await FailOpenAsync(() => _store.RequireAdminRoleAsync(_version));
                throw new AgentCostAdminRoleRequiredException(AgentCostDelegatedHttpClient.AdminRoleRequiredDiagnostic, ex);
            }
            catch (AgentCostAuthorisationException)
            {
                await _store.RequireReconnectAsync(_version);
                throw new AgentCostAuthorisationException(AgentCostDelegatedHttpClient.ReconnectDiagnostic);
            }

            if (!_answered)
            {
                _answered = true;
                await FailOpenAsync(() => _store.ClearAdminRoleRequiredAsync(_version));
            }
            return result;
        }

        /// <summary>
        /// The role state only guides the administrator, so a Storage outage must neither fail a read that worked nor hide
        /// the refusal behind a Storage error. The next run records it again.
        /// </summary>
        private static async Task FailOpenAsync(Func<Task> write)
        {
            try { await write(); }
            catch (Exception) { }
        }
    }
}