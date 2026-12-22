using Common.Entities.ConversationContent;
using DataUtils.Sql;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Web.AnalyticsWeb.Models.ConversationContent
{
    /// <summary>What the portal reads about conversation content. One implementation reads SQL; tests supply their own.</summary>
    internal interface IConversationContentSource
    {
        /// <summary>The store's status, for a period when one is given, and with the read record of one person when
        /// <paramref name="userId"/> is given.</summary>
        Task<ConversationContentStatus> GetStatusAsync(DateTime? fromUtc, DateTime? toUtc, int? userId, CancellationToken cancellationToken);

        Task<ConversationReadResult> ReadAsync(ConversationReadRequest request, CancellationToken cancellationToken);

        /// <summary>A page of threads: see <see cref="ConversationContentStore.ListThreadsAsync"/>.</summary>
        Task<ConversationThreadListResult> ListThreadsAsync(ConversationThreadListRequest request, CancellationToken cancellationToken);

        /// <summary>A page of one thread: see <see cref="ConversationContentStore.ReadThreadAsync"/>.</summary>
        Task<ConversationThreadReadResult> ReadThreadAsync(ConversationThreadReadRequest request, CancellationToken cancellationToken);

        Task<IReadOnlyList<string>> AppsAsync(CancellationToken cancellationToken);

        /// <summary>The <c>users.id</c> of a user principal name, or null when the database does not know it.</summary>
        Task<int?> FindUserIdAsync(string userPrincipalName, CancellationToken cancellationToken);

        /// <summary>The user principal names of <paramref name="userIds"/>. Only called for a reader with See PII.</summary>
        Task<IReadOnlyDictionary<int, string>> UserPrincipalNamesAsync(IReadOnlyCollection<int> userIds, CancellationToken cancellationToken);
    }

    /// <summary>The governed procedures through <see cref="ConversationContentStore"/>, and two lookups in <c>dbo.users</c>.</summary>
    internal sealed class SqlConversationContentSource : IConversationContentSource
    {
        private readonly string _connectionString;

        internal SqlConversationContentSource(string connectionString)
        {
            _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        }

        public Task<ConversationContentStatus> GetStatusAsync(DateTime? fromUtc, DateTime? toUtc, int? userId, CancellationToken cancellationToken) =>
            ConversationContentStore.GetStatusAsync(_connectionString, fromUtc, toUtc, userId, cancellationToken);

        public Task<ConversationReadResult> ReadAsync(ConversationReadRequest request, CancellationToken cancellationToken) =>
            ConversationContentStore.ReadAsync(_connectionString, request, cancellationToken);

        public Task<ConversationThreadListResult> ListThreadsAsync(ConversationThreadListRequest request, CancellationToken cancellationToken) =>
            ConversationContentStore.ListThreadsAsync(_connectionString, request, cancellationToken);

        public Task<ConversationThreadReadResult> ReadThreadAsync(ConversationThreadReadRequest request, CancellationToken cancellationToken) =>
            ConversationContentStore.ReadThreadAsync(_connectionString, request, cancellationToken);

        public async Task<IReadOnlyList<string>> AppsAsync(CancellationToken cancellationToken)
        {
            var apps = new List<string>();
            using (var connection = AzureSqlTokenAuth.CreateConnection(_connectionString, cancellationToken))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT DISTINCT name FROM dbo.copilot_interaction_app_classes WHERE name IS NOT NULL AND name <> N'' ORDER BY name;";
                    using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                    {
                        while (await reader.ReadAsync(cancellationToken)) apps.Add(reader.GetString(0));
                    }
                }
            }
            return apps;
        }

        public async Task<int?> FindUserIdAsync(string userPrincipalName, CancellationToken cancellationToken)
        {
            // users.user_name is varchar(250). A longer name can't be stored, and sending it would be cut to 250 and match a
            // different person.
            if (userPrincipalName == null || userPrincipalName.Length > UserNameMaxLength) return null;

            using (var connection = AzureSqlTokenAuth.CreateConnection(_connectionString, cancellationToken))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT TOP (1) id FROM dbo.users WHERE user_name = @upn ORDER BY id;";
                    // The column's own type, so the lookup seeks IX_users rather than converting every row to nvarchar.
                    command.Parameters.Add("@upn", SqlDbType.VarChar, UserNameMaxLength).Value = userPrincipalName;
                    var id = await command.ExecuteScalarAsync(cancellationToken);
                    return id is int value ? value : (int?)null;
                }
            }
        }

        internal const int UserNameMaxLength = 250;

        public async Task<IReadOnlyDictionary<int, string>> UserPrincipalNamesAsync(IReadOnlyCollection<int> userIds, CancellationToken cancellationToken)
        {
            var names = new Dictionary<int, string>();
            if (userIds == null || userIds.Count == 0) return names;

            using (var connection = AzureSqlTokenAuth.CreateConnection(_connectionString, cancellationToken))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    var parameters = new List<string>();
                    foreach (var id in userIds.Distinct())
                    {
                        var name = "@u" + parameters.Count.ToString(CultureInfo.InvariantCulture);
                        command.Parameters.Add(name, SqlDbType.Int).Value = id;
                        parameters.Add(name);
                    }

                    command.CommandText = "SELECT id, user_name FROM dbo.users WHERE id IN (" + string.Join(", ", parameters) + ");";
                    using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            names[reader.GetInt32(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
                        }
                    }
                }
            }

            return names;
        }
    }

    /// <summary>Why a period's content is not fully covered. Stable keys: the portal words each one.</summary>
    internal static class ConversationCoverageReasons
    {
        internal const string NotInstalled = "notInstalled";
        internal const string ServiceRoleMissing = "serviceRoleMissing";
        internal const string NotRecorded = "notRecorded";
        internal const string FullCaptureOff = "fullCaptureOff";
        internal const string BeforeFullCapture = "beforeFullCapture";
        internal const string SummariesOff = "summariesOff";
        internal const string BeforeSummaries = "beforeSummaries";
        internal const string Expired = "expired";
        internal const string CaptureFailures = "captureFailures";
        internal const string SummaryGaps = "summaryGaps";
        internal const string CaptureGapsNotRechecked = "captureGapsNotRechecked";
        internal const string CaptureGapsLowerBound = "captureGapsLowerBound";
        internal const string PendingImport = "pendingImport";
        /// <summary>Asked about one person, who has no read record: outside the import's scope, purged, or not reached.</summary>
        internal const string PersonNotRead = "personNotRead";
        /// <summary>Part of the period is earlier than the read records the claim rests on begin.</summary>
        internal const string BeforeRead = "beforeRead";
    }

    internal static class ConversationCoverageStates
    {
        internal const string Covered = "covered";
        internal const string Partial = "partial";
        internal const string NotCovered = "notCovered";
    }

    /// <summary>What one read found: content, a period with no activity at all, or a period content cannot speak for.</summary>
    internal static class ConversationResultStates
    {
        internal const string Content = "content";
        internal const string NoActivity = "noActivity";
        /// <summary>A search found nothing, and the stored content covers the whole period.</summary>
        internal const string NoMatches = "noMatches";
        internal const string Unavailable = "unavailable";
    }

    /// <summary>
    /// How far the stored content can speak for a period: the difference between "nobody used Copilot" and "nothing was
    /// kept". Text (prompts and responses) and response summaries are judged separately, because each has its own switch.
    /// </summary>
    /// <remarks>
    /// A claim rests on read records: a period is covered only where everyone the claim is about was read, with capture on,
    /// without a break across it. For everyone, that is the latest completed pass: each person it read was read from
    /// <see cref="ConversationContentStatus.CoveredFromUtc"/> to <see cref="ConversationContentStatus.LastCycleUtc"/>.
    /// For one person, it is their own record, from <see cref="ConversationContentStatus.UserReadFromUtc"/> to
    /// <see cref="ConversationContentStatus.UserReadToUtc"/>, which a pass that fell short for someone else does not hold back.
    /// <para>Content expiry can delete rows between the status read and the content read, so a read is classified
    /// against the later of the status's floor and the floor the read reports
    /// (<see cref="ConversationReadResult.RetainedFromUtc"/>), never the status's alone.</para>
    /// <para>A purge can revoke a person's read record while their page is read, so a person's read is classified
    /// against the part of their period that the records before and after it both vouch for
    /// (<see cref="TryIntersectReadRecords"/>).</para>
    /// </remarks>
    internal static class ConversationContentCoverage
    {
        /// <param name="personStatusAfterRead">For one person: the status read again after the content read, whose read
        /// record is intersected with <paramref name="status"/>'s. One without a record - a failed read is passed as an
        /// empty status - leaves the person unread. Null when there was no second read.</param>
        internal static ConversationCoverageModel Evaluate(ConversationContentStatus status, DateTime fromUtc, DateTime toUtc, DateTime nowUtc,
            bool forPerson = false, DateTime? readRetainedFromUtc = null, ConversationContentStatus personStatusAfterRead = null,
            bool captureGapsChecked = true)
        {
            if (status == null || !status.Installed) return NotCoveredAtAll(ConversationCoverageReasons.NotInstalled);
            if (!status.CallerIsService) return NotCoveredAtAll(ConversationCoverageReasons.ServiceRoleMissing);
            if (!status.StateRecorded) return NotCoveredAtAll(ConversationCoverageReasons.NotRecorded);

            var end = toUtc > nowUtc ? nowUtc : toUtc;
            var retainedFrom = status.RetainedFromUtc
                ?? (status.RetentionDays.HasValue ? nowUtc.AddDays(-status.RetentionDays.Value) : nowUtc);
            if (readRetainedFromUtc.HasValue && readRetainedFromUtc.Value > retainedFrom) retainedFrom = readRetainedFromUtc.Value;
            var read = forPerson
                ? PersonReadRecord(status, personStatusAfterRead)
                : new ReadRecord(status.CoveredFromUtc, status.LastCycleUtc, ConversationCoverageReasons.PendingImport);

            var textReasons = new List<string>();
            var text = status.FullCaptureEnabled && status.FullCaptureSinceUtc.HasValue
                ? Window(fromUtc, end, status.FullCaptureSinceUtc.Value, retainedFrom, read, status.PeriodBodyGapItems,
                    ConversationCoverageReasons.BeforeFullCapture, ConversationCoverageReasons.CaptureFailures, textReasons)
                : Off(ConversationCoverageReasons.FullCaptureOff, textReasons);

            var summaryReasons = new List<string>();
            var summaries = status.SummariesEnabled && status.SummariesSinceUtc.HasValue
                ? Window(fromUtc, end, status.SummariesSinceUtc.Value, retainedFrom, read, status.PeriodSummaryGapItems,
                    ConversationCoverageReasons.BeforeSummaries, ConversationCoverageReasons.SummaryGaps, summaryReasons)
                : Off(ConversationCoverageReasons.SummariesOff, summaryReasons);

            if ((!captureGapsChecked || status.PeriodGapItemsLowerBound)
                && (text != ConversationCoverageStates.NotCovered || summaries != ConversationCoverageStates.NotCovered))
            {
                if (text == ConversationCoverageStates.Covered) text = ConversationCoverageStates.Partial;
                if (summaries == ConversationCoverageStates.Covered) summaries = ConversationCoverageStates.Partial;
                textReasons.Add(captureGapsChecked ? ConversationCoverageReasons.CaptureGapsLowerBound
                    : ConversationCoverageReasons.CaptureGapsNotRechecked);
            }

            return new ConversationCoverageModel
            {
                Text = text,
                Summaries = summaries,
                Reasons = textReasons.Concat(summaryReasons).Distinct(StringComparer.Ordinal).ToList(),
            };
        }

        /// <summary>The read's result: content when there is any, and "no activity" only when the text covered the whole
        /// period with nothing failed, pending or expired, and <paramref name="readComplete"/>: the read started at the
        /// beginning of the period and nothing is left to read. An empty page with more to read, or one that resumes a
        /// read, can't say the period had no activity, because expiry or a purge can empty a page that still had a key.</summary>
        internal static string ResultState(int rows, ConversationCoverageModel coverage, bool readComplete = true)
        {
            if (rows > 0) return ConversationResultStates.Content;
            return readComplete && coverage?.Text == ConversationCoverageStates.Covered
                ? ConversationResultStates.NoActivity : ConversationResultStates.Unavailable;
        }

        /// <summary>
        /// The part of a person's period that two read records both vouch for: the later start and the earlier end. False
        /// when either record is absent or they do not overlap - a record a purge revoked, or one that restarted after the
        /// other ended.
        /// </summary>
        internal static bool TryIntersectReadRecords(DateTime? firstFromUtc, DateTime? firstToUtc, DateTime? secondFromUtc, DateTime? secondToUtc,
            out DateTime fromUtc, out DateTime toUtc)
        {
            fromUtc = default(DateTime);
            toUtc = default(DateTime);
            if (!firstFromUtc.HasValue || !firstToUtc.HasValue || !secondFromUtc.HasValue || !secondToUtc.HasValue) return false;

            var from = firstFromUtc.Value > secondFromUtc.Value ? firstFromUtc.Value : secondFromUtc.Value;
            var to = firstToUtc.Value < secondToUtc.Value ? firstToUtc.Value : secondToUtc.Value;
            if (to <= from) return false;

            fromUtc = from;
            toUtc = to;
            return true;
        }

        private static ReadRecord PersonReadRecord(ConversationContentStatus status, ConversationContentStatus afterRead)
        {
            if (afterRead == null) return new ReadRecord(status.UserReadFromUtc, status.UserReadToUtc, ConversationCoverageReasons.PersonNotRead);
            return TryIntersectReadRecords(status.UserReadFromUtc, status.UserReadToUtc, afterRead.UserReadFromUtc, afterRead.UserReadToUtc,
                    out var fromUtc, out var toUtc)
                ? new ReadRecord(fromUtc, toUtc, ConversationCoverageReasons.PersonNotRead)
                : new ReadRecord(null, null, ConversationCoverageReasons.PersonNotRead);
        }

        private static string Window(DateTime from, DateTime end, DateTime since, DateTime retainedFrom, ReadRecord read, long? gapItems,
            string beforeReason, string gapReason, List<string> reasons)
        {
            if (end <= from)
            {
                reasons.Add(ConversationCoverageReasons.PendingImport);
                return ConversationCoverageStates.NotCovered;
            }
            if (end <= since)
            {
                reasons.Add(beforeReason);
                return ConversationCoverageStates.NotCovered;
            }
            if (end <= retainedFrom)
            {
                reasons.Add(ConversationCoverageReasons.Expired);
                return ConversationCoverageStates.NotCovered;
            }
            if (!read.FromUtc.HasValue || !read.ToUtc.HasValue)
            {
                reasons.Add(read.MissingReason);
                return ConversationCoverageStates.NotCovered;
            }
            if (end <= read.FromUtc.Value)
            {
                reasons.Add(ConversationCoverageReasons.BeforeRead);
                return ConversationCoverageStates.NotCovered;
            }

            var coveredFrom = new[] { from, since, retainedFrom, read.FromUtc.Value }.Max();
            if (read.ToUtc.Value <= coveredFrom)
            {
                reasons.Add(ConversationCoverageReasons.PendingImport);
                return ConversationCoverageStates.NotCovered;
            }

            if (from < since) reasons.Add(beforeReason);
            if (from < retainedFrom) reasons.Add(ConversationCoverageReasons.Expired);
            if (from < read.FromUtc.Value) reasons.Add(ConversationCoverageReasons.BeforeRead);
            if (end > read.ToUtc.Value) reasons.Add(ConversationCoverageReasons.PendingImport);
            if (gapItems.GetValueOrDefault() > 0) reasons.Add(gapReason);
            return reasons.Count == 0 ? ConversationCoverageStates.Covered : ConversationCoverageStates.Partial;
        }

        private static string Off(string reason, List<string> reasons)
        {
            reasons.Add(reason);
            return ConversationCoverageStates.NotCovered;
        }

        private static ConversationCoverageModel NotCoveredAtAll(string reason) => new ConversationCoverageModel
        {
            Text = ConversationCoverageStates.NotCovered,
            Summaries = ConversationCoverageStates.NotCovered,
            Reasons = new List<string> { reason },
        };

        /// <summary>The period a claim's read records vouch for, and the reason to give when there are none.</summary>
        private struct ReadRecord
        {
            internal ReadRecord(DateTime? fromUtc, DateTime? toUtc, string missingReason)
            {
                FromUtc = fromUtc;
                ToUtc = toUtc;
                MissingReason = missingReason;
            }

            internal DateTime? FromUtc { get; }
            internal DateTime? ToUtc { get; }
            internal string MissingReason { get; }
        }
    }

    /// <summary>
    /// A label for a person that a reader without See PII can follow down a page but not turn back into a name: a keyed
    /// hash of <c>users.id</c> with a key made when the web app starts, so the same person keeps the same label until it
    /// restarts and nobody can compute it from outside.
    /// </summary>
    internal static class ConversationPseudonyms
    {
        private static readonly byte[] Key = NewKey();

        internal static string For(int userId) => For(userId, Key);

        internal static string For(int userId, byte[] key)
        {
            using (var hmac = new HMACSHA256(key))
            {
                // 64 bits: with 32, two of 200,000 people would almost certainly share a label somewhere in the tenant.
                var hash = hmac.ComputeHash(BitConverter.GetBytes(userId));
                return BitConverter.ToString(hash, 0, 8).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        private static byte[] NewKey()
        {
            var key = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(key);
            return key;
        }
    }

    /// <summary>
    /// The interaction ID as the browser gets it: text, because it is a 64-bit number and JavaScript rounds numbers above
    /// 2^53. Compare it, or show it; never calculate with it.
    /// </summary>
    internal static class ConversationInteractionId
    {
        internal static string ToWire(long interactionId) => interactionId.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Page boundary: the <c>created_utc</c> ticks and interaction id of the last message a page kept
    /// (<see cref="ConversationReadResult.ResumeAfterCreatedUtc"/>).</summary>
    internal static class ConversationCursor
    {
        /// <summary>SQL Server <c>datetime</c> runs from 1753 to 9999-12-31 23:59:59.997, and the store binds the cursor as one:
        /// a cursor outside that range could never have come from a page.</summary>
        private static readonly long MinimumTicks = new DateTime(1753, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        private static readonly long MaximumTicks = new DateTime(9999, 12, 31, 23, 59, 59, 997, DateTimeKind.Utc).Ticks;

        /// <summary>Three 19-digit numbers and the two dots between them.</summary>
        private const int MaximumLength = 59;

        internal static string Format(DateTime createdUtc, long interactionId) =>
            createdUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "." + interactionId.ToString(CultureInfo.InvariantCulture);

        internal static string FormatList(DateTime createdUtc, long interactionId, long? captureVersion) =>
            Format(createdUtc, interactionId) + (captureVersion.HasValue
                ? "." + captureVersion.Value.ToString(CultureInfo.InvariantCulture)
                : string.Empty);

        internal static bool TryParseList(string cursor, out DateTime? createdUtc, out long? interactionId, out long? captureVersion)
        {
            createdUtc = null;
            interactionId = null;
            captureVersion = null;
            if (string.IsNullOrWhiteSpace(cursor)) return true;
            cursor = cursor.Trim();
            if (cursor.Length > MaximumLength) return false;
            var separator = cursor.LastIndexOf('.');
            if (separator <= 0 || cursor.IndexOf('.') == separator)
                return TryParse(cursor, out createdUtc, out interactionId);
            if (!long.TryParse(cursor.Substring(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var version)
                || !TryParse(cursor.Substring(0, separator), out createdUtc, out interactionId))
                return false;
            captureVersion = version;
            return true;
        }

        internal static bool TryParse(string cursor, out DateTime? createdUtc, out long? interactionId)
        {
            createdUtc = null;
            interactionId = null;
            if (string.IsNullOrWhiteSpace(cursor)) return true;

            var parts = cursor.Trim().Split('.');
            if (parts.Length != 2
                || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || ticks < MinimumTicks || ticks > MaximumTicks || id <= 0)
            {
                return false;
            }

            createdUtc = new DateTime(ticks, DateTimeKind.Utc);
            interactionId = id;
            return true;
        }
    }

    /// <summary>The wire names of <see cref="ConversationReadReason"/>; the portal words each one.</summary>
    internal static class ConversationReadReasons
    {
        internal static readonly IReadOnlyDictionary<string, ConversationReadReason> ByName =
            new Dictionary<string, ConversationReadReason>(StringComparer.Ordinal)
            {
                ["investigation"] = ConversationReadReason.Investigation,
                ["legal"] = ConversationReadReason.LegalOrEDiscovery,
                ["compliance"] = ConversationReadReason.ComplianceReview,
                ["userRequest"] = ConversationReadReason.UserRequest,
                ["other"] = ConversationReadReason.Other,
            };
    }

    /// <summary>Body of <c>POST api/ConversationContent/read</c>. In the body, never the URL: request logs record URLs.</summary>
    public sealed class ConversationReadBody
    {
        /// <summary>Legacy input, ignored. Access is controlled by the Conversation content role.</summary>
        [JsonProperty("reason")]
        public string Reason { get; set; }

        /// <summary>Legacy input, ignored.</summary>
        [JsonProperty("caseReference")]
        public string CaseReference { get; set; }

        /// <summary>First day, <c>yyyy-MM-dd</c>, UTC.</summary>
        [JsonProperty("from")]
        public string From { get; set; }

        /// <summary>Last day, inclusive, <c>yyyy-MM-dd</c>, UTC.</summary>
        [JsonProperty("to")]
        public string To { get; set; }

        /// <summary>One person's content, by user principal name. Needs the See PII app role.</summary>
        [JsonProperty("userPrincipalName")]
        public string UserPrincipalName { get; set; }

        /// <summary>The previous page's <c>nextCursor</c>.</summary>
        [JsonProperty("cursor")]
        public string Cursor { get; set; }
    }

    /// <summary>Body of <c>POST api/ConversationContent/threads</c>. In the body, never the URL: request logs record URLs.</summary>
    public sealed class ConversationThreadsBody
    {
        /// <summary>Legacy input, ignored.</summary>
        [JsonProperty("reason")]
        public string Reason { get; set; }

        /// <summary>Legacy input, ignored.</summary>
        [JsonProperty("caseReference")]
        public string CaseReference { get; set; }

        /// <summary>First day, <c>yyyy-MM-dd</c>, UTC.</summary>
        [JsonProperty("from")]
        public string From { get; set; }

        /// <summary>Last day, inclusive, <c>yyyy-MM-dd</c>, UTC.</summary>
        [JsonProperty("to")]
        public string To { get; set; }

        /// <summary>One person's threads, by user principal name. Needs the See PII app role.</summary>
        [JsonProperty("userPrincipalName")]
        public string UserPrincipalName { get; set; }

        /// <summary>Only threads with a prompt, a response or a response summary holding this text, at most 100 characters,
        /// ignoring case and accents.</summary>
        [JsonProperty("search")]
        public string Search { get; set; }

        /// <summary>Graph's app class, as returned by status; null searches all apps.</summary>
        [JsonProperty("app")]
        public string App { get; set; }

        /// <summary>The previous page's <c>nextCursor</c>.</summary>
        [JsonProperty("cursor")]
        public string Cursor { get; set; }
    }

    /// <summary>Body of <c>POST api/ConversationContent/thread</c>.</summary>
    public sealed class ConversationThreadBody
    {
        /// <summary>Legacy input, ignored.</summary>
        [JsonProperty("reason")]
        public string Reason { get; set; }

        [JsonProperty("caseReference")]
        public string CaseReference { get; set; }

        /// <summary>The thread's <c>conversationId</c>, from a list of threads.</summary>
        [JsonProperty("conversationId")]
        public int? ConversationId { get; set; }

        /// <summary>The search that led to the thread, if any; it changes nothing that is read.</summary>
        [JsonProperty("search")]
        public string Search { get; set; }

        /// <summary>The previous page's <c>nextCursor</c>.</summary>
        [JsonProperty("cursor")]
        public string Cursor { get; set; }
    }

    internal sealed class ConversationCoverageModel
    {
        /// <summary>Prompts and responses: covered, partial or notCovered.</summary>
        [JsonProperty("text")]
        public string Text { get; set; }

        [JsonProperty("summaries")]
        public string Summaries { get; set; }

        [JsonProperty("reasons")]
        public List<string> Reasons { get; set; } = new List<string>();
    }

    internal sealed class ConversationPolicyModel
    {
        [JsonProperty("fullCapture")]
        public bool FullCapture { get; set; }

        [JsonProperty("fullCaptureSinceUtc")]
        public DateTime? FullCaptureSinceUtc { get; set; }

        [JsonProperty("summaries")]
        public bool Summaries { get; set; }

        [JsonProperty("summariesSinceUtc")]
        public DateTime? SummariesSinceUtc { get; set; }

        [JsonProperty("retentionDays")]
        public int? RetentionDays { get; set; }

        [JsonProperty("retainedFromUtc")]
        public DateTime? RetainedFromUtc { get; set; }

        [JsonProperty("lastImportUtc")]
        public DateTime? LastImportUtc { get; set; }

        internal static ConversationPolicyModel From(ConversationContentStatus status) => new ConversationPolicyModel
        {
            FullCapture = status.FullCaptureEnabled,
            FullCaptureSinceUtc = status.FullCaptureSinceUtc,
            Summaries = status.SummariesEnabled,
            SummariesSinceUtc = status.SummariesSinceUtc,
            RetentionDays = status.RetentionDays,
            RetainedFromUtc = status.RetainedFromUtc,
            LastImportUtc = status.LastCycleUtc,
        };
    }

    /// <summary>
    /// <c>api/ConversationContent/status</c>. A caller without the Conversation content app role gets
    /// <c>{"entitled":false}</c> and nothing else: no dates, no counts.
    /// </summary>
    internal sealed class ConversationStatusModel
    {
        [JsonProperty("entitled")]
        public bool Entitled { get; set; }

        [JsonProperty("namesVisible", NullValueHandling = NullValueHandling.Ignore)]
        public bool? NamesVisible { get; set; }

        [JsonProperty("installed", NullValueHandling = NullValueHandling.Ignore)]
        public bool? Installed { get; set; }

        /// <summary>False when the portal cannot read content at all: not installed, or its database identity is not in
        /// <c>conversation_content_service</c>.</summary>
        [JsonProperty("ready", NullValueHandling = NullValueHandling.Ignore)]
        public bool? Ready { get; set; }

        [JsonProperty("policy", NullValueHandling = NullValueHandling.Ignore)]
        public ConversationPolicyModel Policy { get; set; }

        [JsonProperty("apps", NullValueHandling = NullValueHandling.Ignore)]
        public IReadOnlyList<string> Apps { get; set; }

        /// <summary>For the period asked about, when one was.</summary>
        [JsonProperty("coverage", NullValueHandling = NullValueHandling.Ignore)]
        public ConversationCoverageModel Coverage { get; set; }

        internal static ConversationStatusModel NotEntitled() => new ConversationStatusModel { Entitled = false };
    }

    internal sealed class ConversationSummaryModel
    {
        /// <summary>summary, nothingToSummarise or refused.</summary>
        [JsonProperty("outcome")]
        public string Outcome { get; set; }

        /// <summary>The model's summary, as plain text. Untrusted: render it as text, never as markup.</summary>
        [JsonProperty("text")]
        public string Text { get; set; }
    }

    internal sealed class ConversationMessageModel
    {
        [JsonProperty("interactionId")]
        public string InteractionId { get; set; }

        [JsonProperty("createdUtc")]
        public DateTime CreatedUtc { get; set; }

        /// <summary>The conversation (Copilot session) it belongs to, to group a page by.</summary>
        [JsonProperty("conversationId")]
        public int ConversationId { get; set; }

        /// <summary>Pseudonymous label: the same person has the same key until the web app restarts.</summary>
        [JsonProperty("personKey")]
        public string PersonKey { get; set; }

        /// <summary>Only for a reader with See PII.</summary>
        [JsonProperty("userPrincipalName", NullValueHandling = NullValueHandling.Ignore)]
        public string UserPrincipalName { get; set; }

        /// <summary>prompt or response.</summary>
        [JsonProperty("kind")]
        public string Kind { get; set; }

        /// <summary>The stored original's form: text, html or envelope. Null when only a summary is held.</summary>
        [JsonProperty("originalFormat")]
        public string OriginalFormat { get; set; }

        [JsonProperty("charCount")]
        public int? CharCount { get; set; }

        /// <summary>The message as plain text, converted on the server. Never markup.</summary>
        [JsonProperty("text")]
        public string Text { get; set; }

        [JsonProperty("summary")]
        public ConversationSummaryModel Summary { get; set; }
    }

    internal sealed class ConversationReadModel
    {
        /// <summary>Legacy response field; upgraded procedures return null.</summary>
        [JsonProperty("auditId")]
        public long? AuditId { get; set; }

        [JsonProperty("namesVisible")]
        public bool NamesVisible { get; set; }

        /// <summary>content, noActivity or unavailable.</summary>
        [JsonProperty("resultState")]
        public string ResultState { get; set; }

        [JsonProperty("coverage")]
        public ConversationCoverageModel Coverage { get; set; }

        [JsonProperty("moreAvailable")]
        public bool MoreAvailable { get; set; }

        [JsonProperty("nextCursor")]
        public string NextCursor { get; set; }

        [JsonProperty("messages")]
        public List<ConversationMessageModel> Messages { get; set; } = new List<ConversationMessageModel>();
    }

    /// <summary>The message a thread opens with, as one short line: its first kept prompt with text, or else its first kept message.</summary>
    internal sealed class ConversationOpeningModel
    {
        [JsonProperty("interactionId")]
        public string InteractionId { get; set; }

        /// <summary>prompt or response.</summary>
        [JsonProperty("kind")]
        public string Kind { get; set; }

        /// <summary>Plain text, whitespace collapsed, at most <see cref="ConversationThreadText.OpeningLength"/> characters.
        /// Null when only a response summary is kept, or the stored original cannot be read.</summary>
        [JsonProperty("text")]
        public string Text { get; set; }

        /// <summary>The text or summary was shortened.</summary>
        [JsonProperty("clipped")]
        public bool Clipped { get; set; }

        /// <summary>The response summary, shortened as the text is, when it is all that is kept of the message. Untrusted:
        /// render it as text.</summary>
        [JsonProperty("summary")]
        public string Summary { get; set; }
    }

    /// <summary>
    /// Where a thread holds the search text: one message, and the words around the match. <c>text</c> is the match as it
    /// appears in the message, between <c>before</c> and <c>after</c>; it is empty when the database found the text but this
    /// server could not place it, in which case <c>after</c> is the start of the message.
    /// </summary>
    internal sealed class ConversationMatchModel
    {
        [JsonProperty("app")]
        public string App { get; set; }

        [JsonProperty("interactionId")]
        public string InteractionId { get; set; }

        [JsonProperty("createdUtc")]
        public DateTime CreatedUtc { get; set; }

        /// <summary>prompt or response.</summary>
        [JsonProperty("kind")]
        public string Kind { get; set; }

        /// <summary>The number of prompts in the thread up to and including this message. Null before the first prompt.</summary>
        [JsonProperty("turn")]
        public int? Turn { get; set; }

        /// <summary>message, or summary when it was the response summary that held the text.</summary>
        [JsonProperty("foundIn")]
        public string FoundIn { get; set; }

        [JsonProperty("before")]
        public string Before { get; set; }

        [JsonProperty("text")]
        public string Text { get; set; }

        [JsonProperty("after")]
        public string After { get; set; }

        /// <summary>The message goes on before <c>before</c>.</summary>
        [JsonProperty("clippedStart")]
        public bool ClippedStart { get; set; }

        /// <summary>The message goes on after <c>after</c>.</summary>
        [JsonProperty("clippedEnd")]
        public bool ClippedEnd { get; set; }
    }

    /// <summary>One conversation (a Copilot session) in a list of threads.</summary>
    internal sealed class ConversationThreadModel
    {
        /// <summary>Opens the thread: <c>POST api/ConversationContent/thread</c>.</summary>
        [JsonProperty("conversationId")]
        public int ConversationId { get; set; }

        /// <summary>Pseudonymous label: the same person has the same key until the web app restarts.</summary>
        [JsonProperty("personKey")]
        public string PersonKey { get; set; }

        /// <summary>Only for a reader with See PII.</summary>
        [JsonProperty("userPrincipalName", NullValueHandling = NullValueHandling.Ignore)]
        public string UserPrincipalName { get; set; }

        /// <summary>The app the thread was held in, as Graph names it (for example <c>IPM.SkypeTeams.Message.Copilot.Word</c>).
        /// Null when unknown.</summary>
        [JsonProperty("app")]
        public string App { get; set; }

        /// <summary>Apps in retained messages with content, not just the first message's app.</summary>
        [JsonProperty("apps")]
        public List<string> Apps { get; set; } = new List<string>();

        [JsonProperty("matchedApp", NullValueHandling = NullValueHandling.Ignore)]
        public string MatchedApp { get; set; }

        /// <summary>When its first message was sent, kept or not.</summary>
        [JsonProperty("startedUtc")]
        public DateTime? StartedUtc { get; set; }

        [JsonProperty("firstKeptUtc")]
        public DateTime? FirstKeptUtc { get; set; }

        [JsonProperty("lastKeptUtc")]
        public DateTime? LastKeptUtc { get; set; }

        /// <summary>Messages kept, prompts and responses.</summary>
        [JsonProperty("messageCount")]
        public int MessageCount { get; set; }

        /// <summary>Prompts kept.</summary>
        [JsonProperty("promptCount")]
        public int PromptCount { get; set; }

        /// <summary>The thread started before the first message it still holds: its opening expired, was purged or was never captured.</summary>
        [JsonProperty("earlierNotKept")]
        public bool EarlierNotKept { get; set; }

        [JsonProperty("opening")]
        public ConversationOpeningModel Opening { get; set; }

        /// <summary>The newest matching message for a keyword or app filter.</summary>
        [JsonProperty("match", NullValueHandling = NullValueHandling.Ignore)]
        public ConversationMatchModel Match { get; set; }
    }

    /// <summary><c>api/ConversationContent/threads</c>: a page of threads, newest activity first.</summary>
    internal sealed class ConversationThreadsModel
    {
        [JsonProperty("auditId")]
        public long? AuditId { get; set; }

        [JsonProperty("namesVisible")]
        public bool NamesVisible { get; set; }

        /// <summary>Whether this was a search: then every thread has a <c>match</c>.</summary>
        [JsonProperty("searched")]
        public bool Searched { get; set; }

        /// <summary>content, noActivity, noMatches (a search the whole period was covered for) or unavailable. Only the first
        /// page of a list or search can say noActivity or noMatches; for later pages, every page and its coverage decide.</summary>
        [JsonProperty("resultState")]
        public string ResultState { get; set; }

        [JsonProperty("coverage")]
        public ConversationCoverageModel Coverage { get; set; }

        /// <summary>The period is not finished: ask again with <c>nextCursor</c>. A search can stop on time or on the messages
        /// it may read in one call before it has found a thread, so a page can be empty while more is available.</summary>
        [JsonProperty("moreAvailable")]
        public bool MoreAvailable { get; set; }

        [JsonProperty("nextCursor")]
        public string NextCursor { get; set; }

        /// <summary>Messages this call looked through.</summary>
        [JsonProperty("scanned")]
        public int Scanned { get; set; }

        [JsonProperty("threads")]
        public List<ConversationThreadModel> Threads { get; set; } = new List<ConversationThreadModel>();
    }

    internal sealed class ConversationThreadMessageModel
    {
        [JsonProperty("app")]
        public string App { get; set; }

        [JsonProperty("interactionId")]
        public string InteractionId { get; set; }

        [JsonProperty("createdUtc")]
        public DateTime CreatedUtc { get; set; }

        /// <summary>prompt or response.</summary>
        [JsonProperty("kind")]
        public string Kind { get; set; }

        /// <summary>The number of prompts in the thread up to and including this message, counted over every message the
        /// thread has had: a jump of more than one between two messages means messages between them are not kept.</summary>
        [JsonProperty("turn")]
        public int? Turn { get; set; }

        /// <summary>The stored original's form: text, html or envelope. Null when only a summary is held.</summary>
        [JsonProperty("originalFormat")]
        public string OriginalFormat { get; set; }

        [JsonProperty("charCount")]
        public int? CharCount { get; set; }

        /// <summary>The message as plain text, converted on the server. Never markup.</summary>
        [JsonProperty("text")]
        public string Text { get; set; }

        [JsonProperty("summary")]
        public ConversationSummaryModel Summary { get; set; }
    }

    /// <summary><c>api/ConversationContent/thread</c>: a page of one thread, oldest message first.</summary>
    internal sealed class ConversationThreadReadModel
    {
        [JsonProperty("auditId")]
        public long? AuditId { get; set; }

        [JsonProperty("namesVisible")]
        public bool NamesVisible { get; set; }

        [JsonProperty("conversationId")]
        public int ConversationId { get; set; }

        [JsonProperty("personKey")]
        public string PersonKey { get; set; }

        /// <summary>Only for a reader with See PII.</summary>
        [JsonProperty("userPrincipalName", NullValueHandling = NullValueHandling.Ignore)]
        public string UserPrincipalName { get; set; }

        [JsonProperty("app")]
        public string App { get; set; }

        [JsonProperty("startedUtc")]
        public DateTime? StartedUtc { get; set; }

        [JsonProperty("earlierNotKept")]
        public bool EarlierNotKept { get; set; }

        [JsonProperty("moreAvailable")]
        public bool MoreAvailable { get; set; }

        [JsonProperty("nextCursor")]
        public string NextCursor { get; set; }

        [JsonProperty("messages")]
        public List<ConversationThreadMessageModel> Messages { get; set; } = new List<ConversationThreadMessageModel>();
    }

    internal static class ConversationWireNames
    {
        internal static string Kind(ConversationInteractionKind kind) =>
            kind == ConversationInteractionKind.Prompt ? "prompt" : "response";

        internal static string Format(ConversationContentFormat? format)
        {
            switch (format)
            {
                case ConversationContentFormat.Text: return "text";
                case ConversationContentFormat.Html: return "html";
                case ConversationContentFormat.Envelope: return "envelope";
                default: return null;
            }
        }

        internal static string Outcome(ResponseSummaryOutcome outcome)
        {
            switch (outcome)
            {
                case ResponseSummaryOutcome.Summary: return "summary";
                case ResponseSummaryOutcome.NothingToSummarise: return "nothingToSummarise";
                case ResponseSummaryOutcome.Refused: return "refused";
                default: return "unknown";
            }
        }
    }
}
