using Common.Entities.State;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System;
using System.Globalization;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.AgentCosts
{
    /// <summary>
    /// Remembers the Copilot Credit usage report the importer is waiting for, so a later cycle resumes polling it instead of
    /// requesting another one.
    /// </summary>
    /// <remarks>
    /// <para>Microsoft generates the report asynchronously (minutes, with a first Retry-After of five minutes by default), its
    /// service protection limits are tenant-wide, and its guidance is to resume a pending operation rather than resubmit. So
    /// the importer never waits inside a cycle: it records where to poll, returns, and checks again on a later cycle.</para>
    /// <para>Stored in the ImportSchedule partition of the <c>AnalyticsState</c> table under
    /// <see cref="KeyPrefix"/><c>_{connection generation}</c>, so a reconnect never resumes another connection's report.
    /// The value is a small JSON document holding the operation URL exactly as Microsoft returned it, the requested window,
    /// when it was requested and when to poll next. Deleting the row makes the next due run request a new report.</para>
    /// <para><b>Reads fail closed:</b> if the store cannot be read, the importer does not request a report, because it cannot
    /// tell whether one is already pending. <b>Writes are mirrored</b> in a process-lifetime in-memory store, so a Storage
    /// write that fails cannot turn every cycle into a new submission.</para>
    /// </remarks>
    public class CopilotStudioCreditReportOperationStore
    {
        /// <summary>Row key prefix in the ImportSchedule partition; the connection generation follows it.</summary>
        public const string KeyPrefix = "CopilotStudioCreditsReportOperation";

        /// <summary>A pending report is abandoned well before this, so the row never needs to outlive it.</summary>
        private static readonly TimeSpan Lifetime = TimeSpan.FromDays(2);

        private readonly IKeyValueStore _store;
        private readonly IKeyValueStore _mirror;
        private readonly ILogger _logger;

        public CopilotStudioCreditReportOperationStore(IKeyValueStore store, string connectionVersion, ILogger logger, IKeyValueStore mirror = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _mirror = mirror;
            _logger = logger;
            Key = KeyPrefix + (string.IsNullOrEmpty(connectionVersion) ? string.Empty : "_" + connectionVersion);
        }

        /// <summary>Where the pending operation is kept.</summary>
        public string Key { get; }

        /// <summary>The pending operation, or null when there is none. Throws when the store cannot be read.</summary>
        public async Task<PendingCopilotStudioReport> GetAsync()
        {
            var raw = await _store.GetStringAsync(Key).ConfigureAwait(false);
            if (string.IsNullOrEmpty(raw) && _mirror != null && !ReferenceEquals(_mirror, _store))
            {
                raw = await _mirror.GetStringAsync(Key).ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(raw)) return null;

            try
            {
                var pending = JsonConvert.DeserializeObject<PendingCopilotStudioReport>(raw);
                return pending?.IsUsable == true ? pending : null;
            }
            catch (JsonException)
            {
                // Unreadable state is not a pending report: treat it as none, and the next request replaces it.
                _logger?.LogWarning($"Copilot Studio credits: the pending report record '{Key}' could not be read and is ignored.");
                return null;
            }
        }

        /// <summary>Records the pending operation. Never throws: the in-memory mirror always holds it.</summary>
        public async Task SaveAsync(PendingCopilotStudioReport pending)
        {
            var value = JsonConvert.SerializeObject(pending);
            if (_mirror != null) await _mirror.SetStringAsync(Key, value, Lifetime).ConfigureAwait(false);
            if (ReferenceEquals(_mirror, _store)) return;

            try
            {
                await _store.SetStringAsync(Key, value, Lifetime).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning($"Copilot Studio credits: could not save the pending report record '{Key}' ({ex.Message}). "
                    + "This process remembers it, so no second report is requested while it runs.");
            }
        }

        /// <summary>Forgets the operation once it has finished, failed or been abandoned. Never throws.</summary>
        public async Task ClearAsync()
        {
            try
            {
                if (_mirror != null) await _mirror.DeleteAsync(Key).ConfigureAwait(false);
                if (!ReferenceEquals(_mirror, _store)) await _store.DeleteAsync(Key).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Harmless if it lingers: it expires, and a finished operation is not polled again once its window has moved on.
                _logger?.LogWarning($"Copilot Studio credits: could not clear the pending report record '{Key}' ({ex.Message}).");
            }
        }
    }

    /// <summary>The report the importer is waiting for.</summary>
    public sealed class PendingCopilotStudioReport
    {
        private const string DayFormat = "yyyy-MM-dd";

        /// <summary>The <c>Location</c> URL Microsoft returned on submission, used unchanged.</summary>
        public string OperationUrl { get; set; }

        /// <summary>First requested day, <c>yyyy-MM-dd</c>.</summary>
        public string WindowFrom { get; set; }

        /// <summary>Last requested day, <c>yyyy-MM-dd</c>.</summary>
        public string WindowTo { get; set; }

        public DateTime SubmittedUtc { get; set; }

        public DateTime NextPollUtc { get; set; }

        /// <summary>Failed attempts to download and store the generated report; it is abandoned after a bounded number.</summary>
        public int DownloadAttempts { get; set; }

        [JsonIgnore]
        public DateTime From => DateTime.ParseExact(WindowFrom, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None);

        [JsonIgnore]
        public DateTime To => DateTime.ParseExact(WindowTo, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None);

        [JsonIgnore]
        internal bool IsUsable => !string.IsNullOrWhiteSpace(OperationUrl)
            && DateTime.TryParseExact(WindowFrom, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
            && DateTime.TryParseExact(WindowTo, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)
            && from <= to;

        public static string Day(DateTime day) => day.Date.ToString(DayFormat, CultureInfo.InvariantCulture);
    }
}
