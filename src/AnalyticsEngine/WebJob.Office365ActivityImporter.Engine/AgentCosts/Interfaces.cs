using Common.Entities.Entities.AgentCosts;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.AgentCosts
{
    /// <summary>
    /// One row of Microsoft's Copilot Credit usage report (<c>FeatureDetailsPerResource</c>), before it is turned into a
    /// <see cref="CopilotStudioCreditDaily"/>. Separate from the EF entity so parsing can be tested without a database.
    /// </summary>
    /// <remarks>
    /// Only the columns the product stores are kept. The report also breaks consumption down by channel, knowledge
    /// source, tool, model, scenario and harness; <c>copilot_studio_credit_daily</c> has no columns for those, so rows that
    /// differ only by them are summed into one slice by the importer. There is no person column in this report.
    /// </remarks>
    public class CopilotStudioReportRow
    {
        /// <summary>The usage day (UTC). Null when the row carried no date, which a Daily report must not do.</summary>
        public DateTime? ConsumptionDate { get; set; }

        public string EnvironmentId { get; set; }
        public string EnvironmentName { get; set; }

        /// <summary>The agent the credits were billed against (<c>ResourceID</c>).</summary>
        public string ResourceId { get; set; }

        /// <summary>The agent's display name (<c>ResourceName</c>). Tenant data: stored as reported, never translated.</summary>
        public string ResourceName { get; set; }

        /// <summary>The billing feature (<c>Feature</c>), e.g. "Generative answer".</summary>
        public string Feature { get; set; }

        public decimal BilledCredits { get; set; }
        public decimal NonBilledCredits { get; set; }
    }

    /// <summary>What happened when a Copilot Credit usage report was requested.</summary>
    public enum CopilotStudioReportSubmissionStatus
    {
        /// <summary>HTTP 202: Microsoft started generating the report. <see cref="CopilotStudioReportSubmission.OperationUrl"/> is where to poll.</summary>
        Accepted,

        /// <summary>HTTP 429: service protection refused the request. No report was started; wait at least the Retry-After.</summary>
        Throttled,

        /// <summary>HTTP 404: the report isn't supported, or licensing reports aren't available for the tenant.</summary>
        NotAvailable,
    }

    /// <summary>The answer to a report submission.</summary>
    public sealed class CopilotStudioReportSubmission
    {
        public CopilotStudioReportSubmissionStatus Status { get; set; }

        /// <summary>The operation URL from the <c>Location</c> header, exactly as Microsoft returned it.</summary>
        public string OperationUrl { get; set; }

        /// <summary>The <c>Retry-After</c> the service sent, when it sent one.</summary>
        public TimeSpan? RetryAfter { get; set; }
    }

    /// <summary>The state of a report generation operation.</summary>
    public enum CopilotStudioReportOperationState
    {
        /// <summary>Still generating. HTTP 200 with <c>status: Running</c>: a 200 does not mean the report is ready.</summary>
        Running,

        /// <summary>Generated: <see cref="CopilotStudioReportOperationStatus.DownloadUrl"/> is where to download it.</summary>
        Succeeded,

        /// <summary>Generation failed. A failed operation cannot be resumed; a new report has to be requested later.</summary>
        Failed,

        /// <summary>HTTP 404: the operation no longer exists (or reports are no longer available for the tenant).</summary>
        NotFound,

        /// <summary>HTTP 429, or a 5xx the service may recover from: ask again later, the operation is kept.</summary>
        TryLater,
    }

    /// <summary>The answer to one poll of a report generation operation.</summary>
    public sealed class CopilotStudioReportOperationStatus
    {
        public CopilotStudioReportOperationState State { get; set; }

        /// <summary>On success: the download URL from the <c>Location</c> header, exactly as returned.</summary>
        public string DownloadUrl { get; set; }

        /// <summary>On success: the generated file's name.</summary>
        public string FileName { get; set; }

        /// <summary>On failure: Microsoft's reason. Not a secret, but not ours to translate either.</summary>
        public string Error { get; set; }

        /// <summary>The <c>Retry-After</c> the service sent, when it sent one.</summary>
        public TimeSpan? RetryAfter { get; set; }

        /// <summary>The HTTP status, for logs.</summary>
        public int HttpStatus { get; set; }
    }

    /// <summary>Tenant-wide Copilot Credits entitlement figures.</summary>
    public class CopilotStudioCapacitySnapshot
    {
        public decimal? Entitled { get; set; }
        public decimal? Consumed { get; set; }
        public string ConsumptionType { get; set; }
        public DateTime? ConsumedLastUpdatedOn { get; set; }
        public decimal? Allocated { get; set; }
        public decimal? Available { get; set; }
        public decimal? PayAsYouGoConsumed { get; set; }
        public string Status { get; set; }
    }

    /// <summary>
    /// The result of one agent-cost import run: the log row that was written, plus whether the failure (if
    /// any) was an <b>authorisation</b> one.
    /// </summary>
    /// <remarks>
    /// The distinction drives the cadence gate. A transient failure should be retried on the next cycle, so
    /// the gate is deliberately not stamped for it. An authorisation failure is different in kind: no amount
    /// of retrying fixes a missing role assignment, and retrying every cycle would send a failing request to
    /// Microsoft every few minutes, indefinitely, while filling the import log with identical rows. Those runs
    /// stamp the gate so the retry happens at the normal interval instead.
    /// </remarks>
    public class AgentCostImportOutcome
    {
        public AgentCostImportOutcome(AgentCostImportLog log, bool isAuthorisationFailure = false, bool isConnectionRequired = false,
            bool isConfigurationFailure = false, TimeSpan? retryAfter = null)
        {
            Log = log;
            IsAuthorisationFailure = isAuthorisationFailure;
            IsConnectionRequired = isConnectionRequired;
            IsConfigurationFailure = isConfigurationFailure;
            RetryAfter = retryAfter;
        }

        /// <summary>
        /// A Copilot Credit usage report is being generated: nothing has been read or recorded yet, and the import is
        /// neither finished nor failed. The importer checks on it again on a later cycle.
        /// </summary>
        public static AgentCostImportOutcome Pending(DateTime nextCheckUtc, bool submittedNow) =>
            new AgentCostImportOutcome(null) { IsPending = true, NextCheckUtc = nextCheckUtc, SubmittedNow = submittedNow };

        public AgentCostImportLog Log { get; }

        public bool IsAuthorisationFailure { get; }

        /// <summary>See <see cref="Pending"/>. Never counts as success or failure.</summary>
        public bool IsPending { get; private set; }

        /// <summary>When a pending report is next checked.</summary>
        public DateTime? NextCheckUtc { get; private set; }

        /// <summary>True when the pending report was requested on this cycle.</summary>
        public bool SubmittedNow { get; private set; }

        /// <summary>
        /// The least time Microsoft asked the product to wait before asking again (a 429's Retry-After), when it did.
        /// </summary>
        public TimeSpan? RetryAfter { get; }

        /// <summary>
        /// Every failing part was rejected as misconfigured - a scope that does not exist, a grouping or filter the
        /// API will not accept. Like a refusal, retrying the same request cannot fix it; unlike a refusal, the fix is
        /// a setting, so a changed configuration should be tried straight away.
        /// </summary>
        public bool IsConfigurationFailure { get; }

        /// <summary>
        /// Consumption was not attempted because no delegated administrator connection exists. A state to
        /// act on, not a failure: nothing was refused, so there is nothing to retry until a connection is made
        /// (which gets its own cadence gate).
        /// </summary>
        public bool IsConnectionRequired { get; }

        public bool Succeeded => !IsPending && Log != null && (string.IsNullOrEmpty(Log.Error) || IsConnectionRequired);


        /// <summary>
        /// Failed for a reason that retrying might fix - a timeout, a 500, an incomplete read.
        /// </summary>
        /// <remarks>
        /// The complement of <see cref="IsAuthorisationFailure"/> and <see cref="IsConfigurationFailure"/> among
        /// failures, and the reason they are tracked separately: a run made of several parts must only back off if
        /// <b>every</b> failing part was refused or rejected. If one part is permanently unauthorised and another
        /// merely timed out, treating the whole run as "refused" would suppress the retry the timeout deserves for a
        /// full interval.
        /// </remarks>
        public bool IsTransientFailure => !IsPending && !Succeeded && !IsAuthorisationFailure && !IsConfigurationFailure;
    }

    /// <summary>
    /// Reads billed Copilot Studio consumption from Microsoft's Copilot Credit usage reports API (preview), plus the
    /// tenant's capacity from the licensing API. An interface so the importer's submit, resume, poll and write logic can be
    /// tested against a fake without HTTP.
    /// </summary>
    /// <remarks>
    /// Reports are asynchronous: <see cref="SubmitUsageReportAsync"/> starts one and returns where to poll, and it takes
    /// minutes to generate. Microsoft documents delegated (signed-in administrator) tokens only, so every consumption
    /// method needs the billing connection.
    /// </remarks>
    public interface ICopilotStudioCreditSource
    {
        /// <summary>
        /// Whether consumption can be read at all: false without a delegated administrator connection. When false the
        /// importer calls no consumption route and records a "connection required" state.
        /// </summary>
        bool CanReadConsumption { get; }

        /// <summary>
        /// Requests a Daily <c>FeatureDetailsPerResource</c> report for the inclusive UTC dates. Throws
        /// <see cref="AgentCostAuthorisationException"/> on a 401 or 403, <see cref="AgentCostConfigurationException"/>
        /// on a 400; never retries a 429 itself.
        /// </summary>
        Task<CopilotStudioReportSubmission> SubmitUsageReportAsync(DateTime startDate, DateTime endDate);

        /// <summary>One poll of the operation URL a submission returned, used unchanged.</summary>
        Task<CopilotStudioReportOperationStatus> GetUsageReportOperationAsync(string operationUrl);

        /// <summary>
        /// Downloads a generated report and hands each row to <paramref name="onRow"/> as it is read, so a large report is
        /// never held in memory whole. Returns how many rows were read. Throws
        /// <see cref="AgentCostIncompleteReadException"/> for a body it cannot read completely.
        /// </summary>
        Task<int> ReadUsageReportAsync(string downloadUrl, Action<CopilotStudioReportRow> onRow);

        /// <summary>The tenant's current entitlement/consumption totals, or null if unavailable.</summary>
        Task<CopilotStudioCapacitySnapshot> GetCapacityAsync();

        /// <summary>
        /// Environment id =&gt; display name. Used only for report rows that carry no environment name. Implementations
        /// must return an empty map rather than throwing when the lookup is unavailable: an environment name is a nicety,
        /// and losing it must not cost the customer their billing data.
        /// </summary>
        Task<IReadOnlyDictionary<string, string>> GetEnvironmentNamesAsync();
    }

    /// <summary>A daily Azure cost row as returned by Cost Management, before mapping to the EF entity.</summary>
    public class AzureCostRow
    {
        public DateTime UsageDate { get; set; }
        public string SubscriptionId { get; set; }
        public string ResourceId { get; set; }
        public string ResourceGroup { get; set; }
        public string ServiceName { get; set; }
        public string MeterCategory { get; set; }
        public string MeterSubCategory { get; set; }
        public string MeterName { get; set; }
        public decimal Cost { get; set; }
        public string Currency { get; set; }
        public decimal? Quantity { get; set; }

        /// <summary>The tag name grouped by, when a tag grouping was requested. See <see cref="TagValue"/>.</summary>
        public string TagKey { get; set; }

        /// <summary>
        /// The row's value for <see cref="TagKey"/>. Null when untagged or when no tag grouping was requested.
        /// </summary>
        public string TagValue { get; set; }
    }

    /// <summary>
    /// Reads daily Azure spend. An interface for the same reason as
    /// <see cref="ICopilotStudioCreditSource"/>: the Cost Management response is a columnar
    /// (<c>columns[]</c> + <c>rows[][]</c>) shape whose column order is not guaranteed, and the importer
    /// should not have to know that to be testable.
    /// </summary>
    public interface IAzureCostSource
    {
        /// <summary>
        /// Daily costs for the inclusive date range at the given Cost Management scope. Implementations
        /// follow <c>nextLink</c> paging internally and return the whole window.
        /// </summary>
        Task<IReadOnlyList<AzureCostRow>> GetDailyCostsAsync(string scope, DateTime fromDate, DateTime toDate);
    }

    /// <summary>
    /// Persists imported agent-cost data. Both sources restate history, so both importers re-read a trailing window and
    /// replace what they stored for it rather than appending.
    /// </summary>
    public interface IAgentCostStore
    {
        /// <summary>
        /// Replaces the stored Copilot Studio credit rows of every usage day <paramref name="rows"/> holds with exactly those
        /// rows, in one transaction. Days of the inclusive window that <paramref name="rows"/> has nothing for keep what is
        /// stored, so an empty report changes nothing. Returns how many rows were written.
        /// </summary>
        /// <remarks>
        /// Microsoft's usage report is authoritative for each day it has rows for, so such a day's rows are replaced, not
        /// merged: rows an earlier version of the product derived from the deprecated per-user routes, or a slice Microsoft
        /// has since restated away, cannot survive next to the report's figures and double-count them.
        /// </remarks>
        Task<int> ReplaceCopilotStudioCreditsAsync(IReadOnlyList<CopilotStudioCreditDaily> rows, DateTime from, DateTime to);

        /// <summary>Inserts or updates the given rows. Returns how many rows were written.</summary>
        Task<int> UpsertAzureCostsAsync(IReadOnlyList<AzureCostDaily> rows);

        /// <summary>
        /// Replaces the stored Azure costs for one scope and window with exactly what was returned, removing
        /// anything the latest query no longer reports.
        /// </summary>
        /// <remarks>
        /// A Cost Management query result is a complete snapshot of its scope and window, not a delta. The
        /// meter filter and grouping are both configurable and expected to change, so an upsert-only write
        /// would leave superseded rows behind - narrowing a filter would keep the old wider rows, and
        /// changing the grouping would store the same money twice under different hashes.
        /// </remarks>
        Task<int> ReplaceAzureCostsAsync(IReadOnlyList<AzureCostDaily> rows, string scope, DateTime? from, DateTime? to);

        Task SaveCapacitySnapshotAsync(CopilotStudioCreditCapacity snapshot);

        Task SaveImportLogAsync(AgentCostImportLog log);
    }
}
