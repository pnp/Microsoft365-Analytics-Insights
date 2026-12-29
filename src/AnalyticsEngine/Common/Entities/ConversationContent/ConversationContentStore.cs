using Common.Entities.Migrations;
using DataUtils.Sql;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity.Migrations.Infrastructure;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Common.Entities.ConversationContent
{
    /// <summary>The form a stored original is in: <c>conversation_content.interaction_bodies.content_format</c>.</summary>
    public enum ConversationContentFormat : byte
    {
        /// <summary>Graph <c>itemBody</c> of contentType text.</summary>
        Text = 1,

        /// <summary>Graph <c>itemBody</c> of contentType html. Converted to text for display, never rendered.</summary>
        Html = 2,

        /// <summary>A versioned JSON envelope of the body and every attachment with inline content: see
        /// <see cref="ConversationContentRendering"/>.</summary>
        Envelope = 3
    }

    public enum ConversationInteractionKind : byte
    {
        Prompt = 1,
        Response = 2
    }

    /// <summary>What a stored summary row records. Once a row is stored, whatever its outcome, the response isn't offered
    /// for a summary again, as when a summary gap covers it.</summary>
    public enum ResponseSummaryOutcome : byte
    {
        Summary = 1,

        /// <summary>No summary: the response's text was empty, so no model was called, or the model returned none or
        /// answered that there was nothing to summarise.</summary>
        NothingToSummarise = 2,

        /// <summary>The summary deployment refused the response: its content filter blocked the text sent or the summary
        /// written from it, or the model declined.</summary>
        Refused = 3
    }

    /// <summary>What <c>read_conversations</c> returns, added up in its <c>@kinds</c> parameter.</summary>
    [Flags]
    public enum ConversationContentKinds : byte
    {
        Prompts = 1,
        Responses = 2,
        Summaries = 4,
        All = 7
    }

    /// <summary>Historical <c>read_audit.reason_code</c> values. Upgraded read procedures ignore them.</summary>
    public enum ConversationReadReason : byte
    {
        Investigation = 1,
        LegalOrEDiscovery = 2,
        ComplianceReview = 3,
        UserRequest = 4,
        Other = 5
    }

    public enum CaptureGapKind : byte
    {
        Bodies = 1,
        Summaries = 2
    }

    public enum CaptureGapReason : byte
    {
        StorageFailed = 1,

        /// <summary>The per-cycle cap or time budget was reached first, or the database didn't confirm that response
        /// summaries are still switched on.</summary>
        NotAttempted = 2,
        ModelFailed = 3
    }

    /// <summary>
    /// The text as UTF-16LE, gzip-compressed by .NET's <see cref="GZipStream"/> and stored in <c>varbinary(max)</c>. SQL
    /// Server's <c>DECOMPRESS()</c> reads gzip, so <c>CAST(DECOMPRESS(body) AS nvarchar(max))</c> reads a stored body back.
    /// The bytes need not match what SQL Server's <c>COMPRESS()</c> would write for the same text.
    /// </summary>
    /// <remarks>Compressed here, not in SQL: it cuts what crosses the network and what the transaction log holds, and
    /// row or page compression would not compress a value stored off-row.</remarks>
    public static class ConversationContentCodec
    {
        public static byte[] Compress(string text)
        {
            var bytes = Encoding.Unicode.GetBytes(text ?? string.Empty);
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                {
                    gzip.Write(bytes, 0, bytes.Length);
                }
                return output.ToArray();
            }
        }

        public static string Decompress(byte[] compressed)
        {
            if (compressed == null) return null;
            using (var input = new MemoryStream(compressed))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                gzip.CopyTo(output);
                return Encoding.Unicode.GetString(output.ToArray());
            }
        }
    }

    public sealed class InteractionBodyRow
    {
        public long InteractionId { get; set; }
        public ConversationContentFormat Format { get; set; }

        /// <summary>Length of the stored original, in UTF-16 code units.</summary>
        public int CharCount { get; set; }

        /// <summary><see cref="ConversationContentCodec.Compress"/> of the original.</summary>
        public byte[] Body { get; set; }

        /// <summary>Optional negative filter built from the same original as <see cref="Body"/>.</summary>
        public byte[] SearchFilter { get; set; }

        /// <summary>When Graph says the message was created, to 100 ns. Sent with the body: the procedure compares it, not
        /// the rounded <c>dbo.copilot_interactions.created_utc</c>, with the capture epoch, so it decides as the importer did.
        /// Also used to record a capture gap if the batch fails.</summary>
        public DateTime CreatedUtc { get; set; }
    }

    public sealed class ResponseSummaryRow
    {
        public long InteractionId { get; set; }
        public ResponseSummaryOutcome Outcome { get; set; }
        public string Summary { get; set; }
        public string ModelDeployment { get; set; }

        /// <summary>When Graph says the response was created, to 100 ns. Sent with the summary and compared with the
        /// summaries epoch, as for <see cref="InteractionBodyRow.CreatedUtc"/>; also used to record a capture gap.</summary>
        public DateTime CreatedUtc { get; set; }
    }

    /// <summary>
    /// One person's read, for <c>record_user_reads</c>: the importer read every message they created from
    /// <see cref="WindowFromUtc"/> to <see cref="ReadToUtc"/>, and kept its content or recorded it as a gap.
    /// </summary>
    public sealed class UserReadRow
    {
        public int UserId { get; set; }
        public DateTime WindowFromUtc { get; set; }
        public DateTime ReadToUtc { get; set; }
    }

    /// <summary>
    /// An interaction the importer read again and dropped as already saved, for <c>find_uncaptured</c>: its id, and when
    /// Graph says it was created, to 100 ns, which the procedure compares with the capture epochs as the capture
    /// procedures do.
    /// </summary>
    public sealed class InteractionProbeRow
    {
        public long InteractionId { get; set; }
        public DateTime CreatedUtc { get; set; }
    }

    /// <summary>What <c>find_uncaptured</c> found missing for one interaction. Never content.</summary>
    public sealed class UncapturedInteraction
    {
        public long InteractionId { get; set; }
        public bool MissingBody { get; set; }
        public bool MissingSummary { get; set; }
    }

    public sealed class ConversationContentExpiryBatch
    {
        public int BodiesDeleted { get; set; }
        public int SummariesDeleted { get; set; }
        public int GapsDeleted { get; set; }
        public bool MoreRemaining { get; set; }
    }

    public sealed class ConversationAuditExpiryBatch
    {
        public int Deleted { get; set; }
        public bool MoreRemaining { get; set; }
    }

    /// <summary>What <c>get_content_status</c> reports: policy, coverage and expiry. Never any content.</summary>
    public sealed class ConversationContentStatus
    {
        /// <summary>False when the database has not been upgraded to a version with the governed store, including while the
        /// upgrade has not finished and been recorded in <c>__MigrationHistory</c>.</summary>
        public bool Installed { get; set; }
        public bool StateRecorded { get; set; }
        public bool FullCaptureEnabled { get; set; }
        public bool SummariesEnabled { get; set; }
        public int? RetentionDays { get; set; }
        public DateTime? FullCaptureSinceUtc { get; set; }
        public DateTime? SummariesSinceUtc { get; set; }
        public string SummaryModelDeployment { get; set; }
        public int? AuditRetentionDays { get; set; }
        /// <summary>Every message created before this has been read for everyone in scope, and its content kept or recorded as
        /// a gap. Moved only by a completed capture pass (<c>record_capture_pass</c>); null until the first.</summary>
        public DateTime? LastCycleUtc { get; set; }
        /// <summary>Everyone the last completed pass read has been read without a break from this to
        /// <see cref="LastCycleUtc"/>: the latest start among their read records. Set with it, by the same pass.</summary>
        public DateTime? CoveredFromUtc { get; set; }
        public DateTime? LastExpiryUtc { get; set; }
        public DateTime? LastAuditExpiryUtc { get; set; }
        public long FailedBodies { get; set; }
        public long FailedSummaries { get; set; }
        public DateTime? LastCaptureFailureUtc { get; set; }
        public DateTime? RetainedFromUtc { get; set; }
        public DateTime? OldestBodyUtc { get; set; }
        public DateTime? NewestBodyUtc { get; set; }
        public DateTime? OldestSummaryUtc { get; set; }
        public DateTime? NewestSummaryUtc { get; set; }
        public int ContentOverdueHours { get; set; }
        public DateTime? OldestAuditUtc { get; set; }
        public int AuditOverdueHours { get; set; }

        /// <summary>Capture gaps overlapping the period asked about; null when no period was given.</summary>
        public long? PeriodBodyGapItems { get; set; }
        public long? PeriodSummaryGapItems { get; set; }
        public bool PeriodGapItemsLowerBound { get; set; }

        /// <summary>For a status asked about one person: the period over which the importer has read their conversations
        /// without a break while capture was on (<c>conversation_content.user_reads</c>). Both null when it has not: they are
        /// outside its scope, were purged, or have not been reached yet. Null too when no person was asked about.</summary>
        public DateTime? UserReadFromUtc { get; set; }
        public DateTime? UserReadToUtc { get; set; }
        public bool CallerIsReader { get; set; }
        public bool CallerIsAuditor { get; set; }
        public bool CallerIsService { get; set; }
    }

    public sealed class ConversationReadRequest
    {
        public ConversationReadReason ReasonCode { get; set; }

        /// <summary>Legacy audit input, ignored by upgraded read procedures.</summary>
        public string CaseReference { get; set; }
        public DateTime FromUtc { get; set; }
        public DateTime ToUtc { get; set; }
        /// <summary>One person's messages, or everyone's in the period when null. There is no agent filter (issue #966).</summary>
        public int? UserId { get; set; }
        public ConversationContentKinds Kinds { get; set; } = ConversationContentKinds.All;
        public int MaxRows { get; set; } = 200;
        public DateTime? AfterCreatedUtc { get; set; }
        public long? AfterInteractionId { get; set; }

        /// <summary>The signed-in portal user, for a read on their behalf. Both or neither.</summary>
        public string PortalUserUpn { get; set; }
        public Guid? PortalUserObjectId { get; set; }
    }

    public sealed class ConversationContentRow
    {
        public long InteractionId { get; set; }
        public DateTime CreatedUtc { get; set; }
        public int UserId { get; set; }
        public int SessionId { get; set; }
        public string SessionRef { get; set; }
        public string RequestId { get; set; }
        public ConversationInteractionKind Kind { get; set; }
        public ConversationContentFormat? BodyFormat { get; set; }
        public int? BodyCharCount { get; set; }

        /// <summary>The stored original. Render it with <see cref="ConversationContentRendering.ToPlainText"/>.</summary>
        public string BodyText { get; set; }
        public ResponseSummaryOutcome? SummaryOutcome { get; set; }
        public string SummaryText { get; set; }
    }

    public sealed class ConversationReadResult
    {
        public long? AuditId { get; set; }
        public bool MoreAvailable { get; set; }

        /// <summary>
        /// The content floor in force once the rows were read: the later of the retention cutoff and the content-loss bound,
        /// the point before which content may already have been deleted (expiry raises the bound first, then deletes in
        /// batches). Classify the page against it, never against a status read before the read alone: expiry can raise the
        /// bound, and delete content, between the two.
        /// </summary>
        public DateTime? RetainedFromUtc { get; set; }

        /// <summary>
        /// The key the next page resumes after: the last message this page kept, which is the last row returned unless
        /// expiry or a purge deleted that message's content while the page was read. Page from it whenever
        /// <see cref="MoreAvailable"/> is true, even when <see cref="Rows"/> is empty. Null when the page kept nothing.
        /// </summary>
        public DateTime? ResumeAfterCreatedUtc { get; set; }

        /// <inheritdoc cref="ResumeAfterCreatedUtc"/>
        public long? ResumeAfterInteractionId { get; set; }
        public List<ConversationContentRow> Rows { get; set; } = new List<ConversationContentRow>();
    }

    /// <summary>What <c>list_threads</c> is asked for: the threads (Copilot sessions) that hold content in a period, newest
    /// first, or with <see cref="Search"/> only those with a message that contains the text.</summary>
    public sealed class ConversationThreadListRequest
    {
        public ConversationReadReason ReasonCode { get; set; }

        /// <inheritdoc cref="ConversationReadRequest.CaseReference"/>
        public string CaseReference { get; set; }
        public DateTime FromUtc { get; set; }
        public DateTime ToUtc { get; set; }
        public int? UserId { get; set; }

        /// <summary>Text to find in a prompt, a response or a response summary, at most 100 characters, ignoring case and
        /// accents. Null lists every thread.</summary>
        public string Search { get; set; }
        public string App { get; set; }
        public int MaxThreads { get; set; } = 50;
        public int MaxScanned { get; set; } = 20000;
        public DateTime? AfterCreatedUtc { get; set; }
        public long? AfterInteractionId { get; set; }
        public long? CaptureVersion { get; set; }

        /// <inheritdoc cref="ConversationReadRequest.PortalUserUpn"/>
        public string PortalUserUpn { get; set; }
        public Guid? PortalUserObjectId { get; set; }
    }

    /// <summary>One thread <c>list_threads</c> listed, described from every message it still holds.</summary>
    public sealed class ConversationThreadRow
    {
        public int SessionId { get; set; }
        public int? UserId { get; set; }

        /// <summary>When its first message was sent, kept or not.</summary>
        public DateTime? ThreadStartedUtc { get; set; }
        public DateTime? FirstKeptUtc { get; set; }
        public DateTime? LastKeptUtc { get; set; }
        public int MessageCount { get; set; }
        public int PromptCount { get; set; }

        /// <summary>Graph's <c>appClass</c> of its first message, such as <c>IPM.SkypeTeams.Message.Copilot.Word</c>.</summary>
        public string AppClass { get; set; }

        /// <summary>Distinct apps of retained messages with content, including an unknown app as null.</summary>
        public List<string> AppClasses { get; set; } = new List<string>();

        /// <summary>It started before the first message it still holds: its opening expired, was purged or wasn't captured.</summary>
        public bool EarlierNotKept { get; set; }

        /// <summary>The message it was listed at: its newest before the period's end, or with a search its newest match.</summary>
        public DateTime ListedCreatedUtc { get; set; }
        public long ListedInteractionId { get; set; }

        /// <summary>The message that opens it: its first kept prompt with text, or else its first kept message.</summary>
        public long? PreviewInteractionId { get; set; }
        public ConversationInteractionKind? PreviewKind { get; set; }
        public ConversationContentFormat? PreviewFormat { get; set; }

        /// <summary>The stored original for the preview. Plain text is cut to 2,000 characters;
        /// oversized structured originals are omitted.</summary>
        public string PreviewText { get; set; }
        public bool PreviewOmitted { get; set; }
        public string PreviewSummary { get; set; }
    }

    /// <summary>A message that may contain the search text. Each thread's candidates end at its first
    /// <see cref="Certain"/> one.</summary>
    public sealed class ConversationThreadMatchRow
    {
        public int SessionId { get; set; }
        public long InteractionId { get; set; }
        public string AppClass { get; set; }
        public DateTime CreatedUtc { get; set; }
        public ConversationInteractionKind Kind { get; set; }

        /// <summary>The number of prompts in the thread up to and including this message.</summary>
        public int? Turn { get; set; }
        public ConversationContentFormat? BodyFormat { get; set; }

        /// <summary>The stored original when <see cref="InBody"/>, unless an app-only preview was too large.</summary>
        public string BodyText { get; set; }
        public bool PreviewOmitted { get; set; }

        /// <summary>The response summary when <see cref="InSummary"/>, otherwise null.</summary>
        public string SummaryText { get; set; }
        public bool InBody { get; set; }
        public bool InSummary { get; set; }

        /// <summary>The text was found in plain text or a summary. A match in HTML or an envelope may be in markup nobody
        /// reads, so check it against the rendered text.</summary>
        public bool Certain { get; set; }
    }

    public sealed class ConversationThreadListResult
    {
        public long? AuditId { get; set; }
        public bool MoreAvailable { get; set; }

        /// <summary>Pass this version with the resume key; null on older database procedures.</summary>
        public long? CaptureVersion { get; set; }

        /// <inheritdoc cref="ConversationReadResult.RetainedFromUtc"/>
        public DateTime? RetainedFromUtc { get; set; }

        /// <summary>Where the next page starts. Page from it whenever <see cref="MoreAvailable"/> is true, even when
        /// <see cref="Threads"/> is empty: a search reads for about five seconds a page.</summary>
        public DateTime? ResumeAfterCreatedUtc { get; set; }

        /// <inheritdoc cref="ResumeAfterCreatedUtc"/>
        public long? ResumeAfterInteractionId { get; set; }

        /// <summary>How many messages this page read.</summary>
        public int Scanned { get; set; }
        public List<ConversationThreadRow> Threads { get; set; } = new List<ConversationThreadRow>();
        public List<ConversationThreadMatchRow> Matches { get; set; } = new List<ConversationThreadMatchRow>();
    }

    /// <summary>What <c>read_thread</c> is asked for: one thread, oldest message first.</summary>
    public sealed class ConversationThreadReadRequest
    {
        public ConversationReadReason ReasonCode { get; set; }

        /// <inheritdoc cref="ConversationReadRequest.CaseReference"/>
        public string CaseReference { get; set; }
        public int SessionId { get; set; }

        /// <summary>Legacy search context, accepted but not recorded by the thread read.</summary>
        public string Search { get; set; }
        public int MaxRows { get; set; } = 200;
        public DateTime? AfterCreatedUtc { get; set; }
        public long? AfterInteractionId { get; set; }

        /// <inheritdoc cref="ConversationReadRequest.PortalUserUpn"/>
        public string PortalUserUpn { get; set; }
        public Guid? PortalUserObjectId { get; set; }
    }

    public sealed class ConversationThreadMessageRow
    {
        public long InteractionId { get; set; }
        public string AppClass { get; set; }
        public DateTime CreatedUtc { get; set; }
        public string RequestId { get; set; }
        public ConversationInteractionKind Kind { get; set; }

        /// <inheritdoc cref="ConversationThreadMatchRow.Turn"/>
        public int? Turn { get; set; }
        public ConversationContentFormat? BodyFormat { get; set; }
        public int? BodyCharCount { get; set; }

        /// <inheritdoc cref="ConversationContentRow.BodyText"/>
        public string BodyText { get; set; }
        public ResponseSummaryOutcome? SummaryOutcome { get; set; }
        public string SummaryText { get; set; }
    }

    public sealed class ConversationThreadReadResult
    {
        public long? AuditId { get; set; }
        public bool MoreAvailable { get; set; }

        /// <inheritdoc cref="ConversationReadResult.RetainedFromUtc"/>
        public DateTime? RetainedFromUtc { get; set; }

        /// <inheritdoc cref="ConversationReadResult.ResumeAfterCreatedUtc"/>
        public DateTime? ResumeAfterCreatedUtc { get; set; }

        /// <inheritdoc cref="ConversationReadResult.ResumeAfterCreatedUtc"/>
        public long? ResumeAfterInteractionId { get; set; }

        /// <summary>Whose thread it is. Null, with <see cref="ThreadStartedUtc"/> and <see cref="AppClass"/>, when the
        /// thread does not exist.</summary>
        public int? ThreadUserId { get; set; }
        public DateTime? ThreadStartedUtc { get; set; }

        /// <inheritdoc cref="ConversationThreadRow.EarlierNotKept"/>
        public bool EarlierNotKept { get; set; }

        /// <inheritdoc cref="ConversationThreadRow.AppClass"/>
        public string AppClass { get; set; }
        public List<ConversationThreadMessageRow> Rows { get; set; } = new List<ConversationThreadMessageRow>();
    }

    /// <summary>
    /// The only code that talks to the <c>conversation_content</c> schema. Every call is one of its procedures, the only
    /// way in: the tables deny everyone but their owner.
    /// </summary>
    /// <remarks>
    /// <para>Every call opens a connection of its own through <see cref="AzureSqlTokenAuth"/>, with <c>Enlist=false</c>
    /// and MARS off, so it is never part of a caller's transaction: <c>read_conversations</c> and the expiry procedures
    /// refuse to run inside one, so retention reads use committed state and each expiry batch commits on its own.</para>
    /// <para>Nothing logged or thrown here carries content. Use <see cref="Classify"/> to describe a failure.</para>
    /// </remarks>
    public static class ConversationContentStore
    {
        private const int MaxDisplayPreviewChars = 8192;

        public const int ProcedureMissing = 2812;
        public const int TooManyProcedureArguments = 8144;
        public const int UnknownProcedureParameter = 8145;
        public const int BodiesNotAuthorised = 51101;
        public const int FullCaptureOff = 51102;
        public const int SummariesNotAuthorised = 51103;
        public const int SummariesOff = 51104;
        public const int ReadInsideTransaction = 51110;
        public const int NotAReader = 51111;
        public const int PortalReadRefused = 51112;
        public const int ReasonMissing = 51113;
        public const int RangeRefused = 51114;
        public const int ThreadCursorRefused = 51117;
        public const int CaseReferenceTooLong = 51118;
        public const int SearchRefused = 51119;
        public const int ExpiryNotAuthorised = 51121;
        public const int AuditExpiryNotAuthorised = 51125;
        public const int StateNotAuthorised = 51131;
        public const int StatusNotAuthorised = 51161;
        public const int GapNotAuthorised = 51171;
        public const int PassNotAuthorised = 51181;
        public const int ReadsNotAuthorised = 51151;
        public const int ProbeNotAuthorised = 51105;

        /// <summary>Rows and bytes per capture call, so each call's memory, network and log are bounded. Measured (#968
        /// performance gate, synthetic data): the call is superlinear in rows (about 34 / 89 / 370 ms for 500 / 1,000 /
        /// 2,000 rows), and a 2 MB cap held the send to a 648 ms median and 12 MB of client memory, against 1.95 s and
        /// 24 MB at 8 MB.</summary>
        public const int BodyBatchRows = 500;
        public const int BodyBatchBytes = 2 * 1024 * 1024;
        public const int SummaryBatchRows = 500;

        /// <summary>Ids per <c>find_uncaptured</c> call. Ids and a date only, so a call stays small; the steady state sends
        /// about one per person read.</summary>
        public const int ProbeBatchRows = 5000;

        /// <summary>Rows deleted per table in one <c>expire_content</c> or <c>expire_access_audit</c> call.</summary>
        public const int DefaultExpiryBatchSize = 2000;

        /// <summary><paramref name="connectionString"/> with <c>Enlist=false</c> and MARS off.</summary>
        public static string IsolatedConnectionString(string connectionString)
        {
            var builder = new SqlConnectionStringBuilder(connectionString) { Enlist = false, MultipleActiveResultSets = false };
            return builder.ConnectionString;
        }

        /// <summary>Records the configured policy. Switching full capture or summaries on starts its forward-only epoch;
        /// the procedure serialises with in-flight capture batches, so a switch is a commit boundary.</summary>
        public static async Task RecordCaptureStateAsync(string connectionString, bool fullCaptureEnabled, bool summariesEnabled,
            int retentionDays, string summaryModelDeployment, int auditRetentionDays,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.record_capture_state", 60))
            {
                Add(command, "@full_capture_enabled", SqlDbType.Bit, fullCaptureEnabled);
                Add(command, "@summaries_enabled", SqlDbType.Bit, summariesEnabled);
                Add(command, "@retention_days", SqlDbType.Int, retentionDays);
                Add(command, "@summary_model_deployment", SqlDbType.NVarChar, summariesEnabled ? summaryModelDeployment : null, 128);
                Add(command, "@audit_retention_days", SqlDbType.Int, auditRetentionDays);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Splits bodies into capture calls of at most <see cref="BodyBatchRows"/> rows and <see cref="BodyBatchBytes"/>
        /// bytes, dropping repeated ids. A single body larger than the byte cap goes in a call of its own: bodies are never
        /// truncated.
        /// </summary>
        public static IEnumerable<List<InteractionBodyRow>> BodyBatches(IReadOnlyList<InteractionBodyRow> bodies)
        {
            var seen = new HashSet<long>();
            var batch = new List<InteractionBodyRow>();
            long bytes = 0;
            foreach (var body in bodies)
            {
                if (!seen.Add(body.InteractionId)) continue;
                var size = (long)(body.Body?.Length ?? 0) + (body.SearchFilter?.Length ?? 0);
                if (batch.Count > 0 && (batch.Count >= BodyBatchRows || bytes + size > BodyBatchBytes))
                {
                    yield return batch;
                    batch = new List<InteractionBodyRow>();
                    bytes = 0;
                }
                batch.Add(body);
                bytes += size;
            }
            if (batch.Count > 0) yield return batch;
        }

        /// <summary>One <c>capture_interaction_bodies</c> call; split with <see cref="BodyBatches"/> first. Returns how many
        /// were stored: the procedure skips ids it already holds and messages created before the switch or past retention.</summary>
        public static async Task<int> CaptureBodiesAsync(string connectionString, IReadOnlyList<InteractionBodyRow> batch,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var table = new DataTable();
            table.Columns.Add("interaction_id", typeof(long));
            table.Columns.Add("graph_created_utc", typeof(DateTime));
            table.Columns.Add("content_format", typeof(byte));
            table.Columns.Add("char_count", typeof(int));
            table.Columns.Add("body", typeof(byte[]));
            var filters = new DataTable();
            filters.Columns.Add("interaction_id", typeof(long));
            filters.Columns.Add("bits", typeof(byte[]));
            foreach (var body in batch)
            {
                table.Rows.Add(body.InteractionId, body.CreatedUtc, (byte)body.Format, body.CharCount, body.Body ?? new byte[0]);
                if (body.SearchFilter?.Length == ConversationSearchFilter.Bytes)
                    filters.Rows.Add(body.InteractionId, body.SearchFilter);
            }
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.capture_interaction_bodies", 300))
            {
                command.Parameters.Add(new SqlParameter("@bodies", SqlDbType.Structured)
                { TypeName = "conversation_content.interaction_body_list", Value = table });
                // An older database still accepts the original batch. Never retry a failed capture as a schema probe.
                if (filters.Rows.Count > 0)
                {
                    using (var probe = new SqlCommand(@"SELECT 1 FROM sys.parameters
WHERE object_id = OBJECT_ID(N'conversation_content.capture_interaction_bodies') AND name = N'@filters_v1';", connection))
                        if (await probe.ExecuteScalarAsync(cancellationToken) != null)
                            command.Parameters.Add(new SqlParameter("@filters_v1", SqlDbType.Structured)
                            { TypeName = "conversation_content.search_filter_list", Value = filters });
                }
                var output = Output(command, "@captured", SqlDbType.Int);
                await command.ExecuteNonQueryAsync(cancellationToken);
                return output.Value is int n ? n : 0;
            }
        }

        /// <summary>One <c>capture_response_summaries</c> call of at most <see cref="SummaryBatchRows"/> rows.</summary>
        public static async Task<int> CaptureSummariesAsync(string connectionString, IReadOnlyList<ResponseSummaryRow> batch,
            CancellationToken cancellationToken = default(CancellationToken)) =>
            (await CaptureSummariesCoreAsync(connectionString, batch, cancellationToken)).Captured;

        /// <summary>
        /// When the database records response summaries as switched on since, or null when it records them as off. Asks
        /// <c>capture_response_summaries</c> with nothing to store, so the answer comes from the check that decides whether
        /// a summary is stored, under the same lock, and nothing is written. Any other failure throws, so a caller that
        /// cannot ask calls no model.
        /// </summary>
        public static async Task<DateTime?> SummariesSwitchedOnSinceAsync(string connectionString,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            try
            {
                var since = (await CaptureSummariesCoreAsync(connectionString, new ResponseSummaryRow[0], cancellationToken)).SinceUtc;
                if (since == null) throw new InvalidOperationException("capture_response_summaries did not return the summaries epoch.");
                return since;
            }
            catch (Exception ex) when (SqlErrorNumber(ex) == SummariesOff)
            {
                return null;
            }
        }

        private static async Task<(int Captured, DateTime? SinceUtc)> CaptureSummariesCoreAsync(string connectionString,
            IReadOnlyList<ResponseSummaryRow> batch, CancellationToken cancellationToken)
        {
            var table = new DataTable();
            table.Columns.Add("interaction_id", typeof(long));
            table.Columns.Add("graph_created_utc", typeof(DateTime));
            table.Columns.Add("outcome", typeof(byte));
            table.Columns.Add("summary", typeof(string));
            table.Columns.Add("model_deployment", typeof(string));
            var seen = new HashSet<long>();
            foreach (var summary in batch)
            {
                if (!seen.Add(summary.InteractionId)) continue;
                table.Rows.Add(summary.InteractionId, summary.CreatedUtc, (byte)summary.Outcome,
                    summary.Outcome == ResponseSummaryOutcome.Summary ? (object)summary.Summary : DBNull.Value,
                    summary.ModelDeployment ?? string.Empty);
            }
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.capture_response_summaries", 120))
            {
                command.Parameters.Add(new SqlParameter("@summaries", SqlDbType.Structured)
                { TypeName = "conversation_content.response_summary_list", Value = table });
                var output = Output(command, "@captured", SqlDbType.Int);
                var since = Output(command, "@summaries_since_utc", SqlDbType.DateTime2);
                since.Scale = 7;
                await command.ExecuteNonQueryAsync(cancellationToken);
                return (output.Value is int n ? n : 0,
                    since.Value is DateTime s ? DateTime.SpecifyKind(s, DateTimeKind.Utc) : (DateTime?)null);
            }
        }

        /// <summary>
        /// Records that everyone in scope has been read up to <paramref name="coveredToUtc"/>, with every message the pass
        /// could not keep recorded as a gap; a reader still reports a kind of content as partial for a period with a gap of
        /// that kind recorded. Only for a pass that read everyone in scope, with the switches it captured with: the
        /// procedure records nothing unless they match the recorded ones and the pass is the first one recorded or ends
        /// later than the recorded one, so it never moves the time back. Returns whether it moved.
        /// </summary>
        public static async Task<bool> RecordCapturePassAsync(string connectionString, DateTime coveredToUtc, bool fullCaptureEnabled,
            bool summariesEnabled, CancellationToken cancellationToken = default(CancellationToken))
        {
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.record_capture_pass", 60))
            {
                Add(command, "@covered_to_utc", SqlDbType.DateTime2, coveredToUtc);
                Add(command, "@full_capture_enabled", SqlDbType.Bit, fullCaptureEnabled);
                Add(command, "@summaries_enabled", SqlDbType.Bit, summariesEnabled);
                var recorded = Output(command, "@recorded", SqlDbType.Bit);
                await command.ExecuteNonQueryAsync(cancellationToken);
                return recorded.Value is bool r && r;
            }
        }

        /// <summary>
        /// Records the periods over which the importer has read these people's conversations, for those it read completely
        /// with every message it could not keep recorded as a gap; each needs the person's watermark saved first. With the
        /// switches it captured with: the procedure records nothing unless they match the recorded ones and one is on.
        /// With <paramref name="extendOnly"/>, which the procedure also assumes while a user scope purge holds its lock, it
        /// only extends records that exist and whose end the read's window reaches. Returns how many people's records it wrote.
        /// </summary>
        public static async Task<int> RecordUserReadsAsync(string connectionString, IReadOnlyList<UserReadRow> reads,
            bool fullCaptureEnabled, bool summariesEnabled, bool extendOnly = false,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var table = new DataTable();
            table.Columns.Add("user_id", typeof(int));
            table.Columns.Add("window_from_utc", typeof(DateTime));
            table.Columns.Add("read_to_utc", typeof(DateTime));
            var seen = new HashSet<int>();
            foreach (var read in reads)
            {
                if (seen.Add(read.UserId)) table.Rows.Add(read.UserId, read.WindowFromUtc, read.ReadToUtc);
            }
            if (table.Rows.Count == 0) return 0;
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.record_user_reads", 60))
            {
                command.Parameters.Add(new SqlParameter("@reads", SqlDbType.Structured)
                { TypeName = "conversation_content.user_read_list", Value = table });
                Add(command, "@full_capture_enabled", SqlDbType.Bit, fullCaptureEnabled);
                Add(command, "@summaries_enabled", SqlDbType.Bit, summariesEnabled);
                Add(command, "@extend_only", SqlDbType.Bit, extendOnly);
                var recorded = Output(command, "@recorded", SqlDbType.Int);
                await command.ExecuteNonQueryAsync(cancellationToken);
                return recorded.Value is int n ? n : 0;
            }
        }

        /// <summary>
        /// Of interactions the importer read again and dropped as already saved, those whose content of a kind that is
        /// switched on should be held but is neither stored nor recorded as a gap (<c>find_uncaptured</c>). Ids and flags
        /// only, never content. Send at most <see cref="ProbeBatchRows"/> per call.
        /// </summary>
        public static async Task<IReadOnlyList<UncapturedInteraction>> FindUncapturedAsync(string connectionString,
            IReadOnlyList<InteractionProbeRow> rows, CancellationToken cancellationToken = default(CancellationToken))
        {
            var table = new DataTable();
            table.Columns.Add("interaction_id", typeof(long));
            table.Columns.Add("graph_created_utc", typeof(DateTime));
            var seen = new HashSet<long>();
            foreach (var row in rows)
            {
                if (seen.Add(row.InteractionId)) table.Rows.Add(row.InteractionId, row.CreatedUtc);
            }
            var found = new List<UncapturedInteraction>();
            if (table.Rows.Count == 0) return found;
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.find_uncaptured", 60))
            {
                command.Parameters.Add(new SqlParameter("@ids", SqlDbType.Structured)
                { TypeName = "conversation_content.interaction_id_list", Value = table });
                using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                {
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        found.Add(new UncapturedInteraction
                        {
                            InteractionId = InteractionId(reader, "interaction_id"),
                            MissingBody = reader.GetBoolean(1),
                            MissingSummary = reader.GetBoolean(2)
                        });
                    }
                }
            }
            return found;
        }

        /// <summary>Records messages whose content should have been kept but was not. Dates and a count only.</summary>
        public static async Task RecordCaptureGapAsync(string connectionString, CaptureGapKind kind, CaptureGapReason reason,
            int items, DateTime oldestCreatedUtc, DateTime newestCreatedUtc, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (items < 1) return;
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.record_capture_gap", 60))
            {
                Add(command, "@content_kind", SqlDbType.TinyInt, (byte)kind);
                Add(command, "@reason", SqlDbType.TinyInt, (byte)reason);
                Add(command, "@items", SqlDbType.Int, items);
                Add(command, "@oldest_created_utc", SqlDbType.DateTime, oldestCreatedUtc);
                Add(command, "@newest_created_utc", SqlDbType.DateTime, newestCreatedUtc);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        /// <summary>One oldest-first batch of <c>expire_content</c>. Call again while
        /// <see cref="ConversationContentExpiryBatch.MoreRemaining"/>, checking a deadline between calls.</summary>
        public static async Task<ConversationContentExpiryBatch> ExpireContentBatchAsync(string connectionString, int retentionDays,
            int batchSize = DefaultExpiryBatchSize, CancellationToken cancellationToken = default(CancellationToken))
        {
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.expire_content", 300))
            {
                Add(command, "@retention_days", SqlDbType.Int, retentionDays);
                Add(command, "@batch_size", SqlDbType.Int, batchSize);
                var bodies = Output(command, "@bodies_deleted", SqlDbType.Int);
                var summaries = Output(command, "@summaries_deleted", SqlDbType.Int);
                var gaps = Output(command, "@gaps_deleted", SqlDbType.Int);
                var more = Output(command, "@more_remaining", SqlDbType.Bit);
                await command.ExecuteNonQueryAsync(cancellationToken);
                return new ConversationContentExpiryBatch
                {
                    BodiesDeleted = bodies.Value is int b ? b : 0,
                    SummariesDeleted = summaries.Value is int s ? s : 0,
                    GapsDeleted = gaps.Value is int g ? g : 0,
                    MoreRemaining = more.Value is bool m && m
                };
            }
        }

        /// <summary>One oldest-first batch of <c>expire_access_audit</c>; <paramref name="auditRetentionDays"/> 0 keeps
        /// the audit for ever and deletes nothing.</summary>
        public static async Task<ConversationAuditExpiryBatch> ExpireAccessAuditBatchAsync(string connectionString, int auditRetentionDays,
            int batchSize = DefaultExpiryBatchSize, CancellationToken cancellationToken = default(CancellationToken))
        {
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.expire_access_audit", 300))
            {
                Add(command, "@audit_retention_days", SqlDbType.Int, auditRetentionDays);
                Add(command, "@batch_size", SqlDbType.Int, batchSize);
                var deleted = Output(command, "@deleted", SqlDbType.Int);
                var more = Output(command, "@more_remaining", SqlDbType.Bit);
                await command.ExecuteNonQueryAsync(cancellationToken);
                return new ConversationAuditExpiryBatch
                {
                    Deleted = deleted.Value is int d ? d : 0,
                    MoreRemaining = more.Value is bool m && m
                };
            }
        }

        /// <summary><c>get_content_status</c>, optionally for a period and for one person. <see cref="ConversationContentStatus.Installed"/> is
        /// false when the database has no governed store yet, and also while its migration is not stamped in
        /// <c>__MigrationHistory</c>: see <see cref="IsStampedAsync"/>.</summary>
        public static async Task<ConversationContentStatus> GetStatusAsync(string connectionString, DateTime? fromUtc = null,
            DateTime? toUtc = null, int? userId = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            {
                return await ReadStatusAsync(connection, fromUtc, toUtc, userId, cancellationToken);
            }
        }

        /// <summary><see cref="GetStatusAsync"/> on a connection that is already open.</summary>
        internal static async Task<ConversationContentStatus> ReadStatusAsync(SqlConnection connection, DateTime? fromUtc, DateTime? toUtc,
            int? userId, CancellationToken cancellationToken)
        {
            try
            {
                if (!await IsStampedAsync(connection, cancellationToken)) return new ConversationContentStatus { Installed = false };
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = StatusBatch;
                    command.CommandTimeout = 60;
                    Add(command, "@from_utc", SqlDbType.DateTime, fromUtc);
                    Add(command, "@to_utc", SqlDbType.DateTime, toUtc);
                    Add(command, "@user_id", SqlDbType.Int, userId);
                    using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                    {
                        if (!await reader.ReadAsync(cancellationToken)) return new ConversationContentStatus { Installed = true };
                        var lowerBound = OptionalColumn(reader, "period_gap_items_lower_bound");
                        return new ConversationContentStatus
                        {
                            Installed = true,
                            StateRecorded = Value<bool>(reader, "state_recorded"),
                            FullCaptureEnabled = Value<bool>(reader, "full_capture_enabled"),
                            SummariesEnabled = Value<bool>(reader, "summaries_enabled"),
                            RetentionDays = Nullable<int>(reader, "retention_days"),
                            FullCaptureSinceUtc = Utc(reader, "full_capture_since_utc"),
                            SummariesSinceUtc = Utc(reader, "summaries_since_utc"),
                            SummaryModelDeployment = reader["summary_model_deployment"] as string,
                            AuditRetentionDays = Nullable<int>(reader, "audit_retention_days"),
                            LastCycleUtc = Utc(reader, "last_cycle_utc"),
                            CoveredFromUtc = Utc(reader, "covered_from_utc"),
                            LastExpiryUtc = Utc(reader, "last_expiry_utc"),
                            LastAuditExpiryUtc = Utc(reader, "last_audit_expiry_utc"),
                            FailedBodies = Convert.ToInt64(reader["failed_bodies"]),
                            FailedSummaries = Convert.ToInt64(reader["failed_summaries"]),
                            LastCaptureFailureUtc = Utc(reader, "last_capture_failure_utc"),
                            RetainedFromUtc = Utc(reader, "retained_from_utc"),
                            OldestBodyUtc = Utc(reader, "oldest_body_utc"),
                            NewestBodyUtc = Utc(reader, "newest_body_utc"),
                            OldestSummaryUtc = Utc(reader, "oldest_summary_utc"),
                            NewestSummaryUtc = Utc(reader, "newest_summary_utc"),
                            ContentOverdueHours = Convert.ToInt32(reader["content_overdue_hours"]),
                            OldestAuditUtc = Utc(reader, "oldest_audit_utc"),
                            AuditOverdueHours = Convert.ToInt32(reader["audit_overdue_hours"]),
                            PeriodBodyGapItems = reader["period_body_gap_items"] is DBNull ? (long?)null : Convert.ToInt64(reader["period_body_gap_items"]),
                            PeriodSummaryGapItems = reader["period_summary_gap_items"] is DBNull ? (long?)null : Convert.ToInt64(reader["period_summary_gap_items"]),
                            PeriodGapItemsLowerBound = lowerBound >= 0 && reader.GetBoolean(lowerBound),
                            UserReadFromUtc = Utc(reader, "user_read_from_utc"),
                            UserReadToUtc = Utc(reader, "user_read_to_utc"),
                            CallerIsReader = Value<bool>(reader, "caller_is_reader"),
                            CallerIsAuditor = Value<bool>(reader, "caller_is_auditor"),
                            CallerIsService = Value<bool>(reader, "caller_is_service"),
                        };
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == ProcedureMissing)
            {
                return new ConversationContentStatus { Installed = false };
            }
        }

        /// <summary>
        /// Runs <c>get_content_status</c>. SQL Server refuses an identity that is in none of the content roles and has no
        /// EXECUTE on the whole database before the procedure runs, with permission error 229, which reads as an
        /// unexplained SQL error. The batch turns that refusal into the procedure's own (51161), so the caller reports a
        /// missing content role. Every other error, a missing procedure (2812) included, is raised unchanged. The
        /// permission is checked only after the call fails, because HAS_PERMS_BY_NAME returns 0, not NULL, for a procedure
        /// that doesn't exist.
        /// </summary>
        private const string StatusBatch = @"
BEGIN TRY
    EXEC conversation_content.get_content_status @from_utc = @from_utc, @to_utc = @to_utc, @user_id = @user_id;
END TRY
BEGIN CATCH
    IF ERROR_NUMBER() = 229 AND HAS_PERMS_BY_NAME(N'conversation_content.get_content_status', N'OBJECT', N'EXECUTE') = 0
        THROW 51161, N'get_content_status: needs membership of conversation_content_reader, conversation_content_auditor or conversation_content_service.', 1;
    THROW;
END CATCH;";

        /// <summary>The migration that creates the governed store.</summary>
        public static readonly string MigrationId = ((IMigrationMetadata)new AddCopilotConversationContent()).Id;

        /// <summary>Whether the governed store's upgrade has finished and been recorded: see <see cref="IsStampedAsync"/>.
        /// Cheaper than <see cref="GetStatusAsync"/>, for a caller that must not touch the store before then.</summary>
        public static async Task<bool> IsInstalledAsync(string connectionString, CancellationToken cancellationToken = default(CancellationToken))
        {
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            {
                return await IsStampedAsync(connection, cancellationToken);
            }
        }

        /// <summary>
        /// Whether <see cref="MigrationId"/> is stamped in <c>__MigrationHistory</c>. Both upgrade paths stamp it only after
        /// <c>validate_install</c> has passed, which checks both cascading foreign keys, so a store whose upgrade stopped
        /// part-way (its procedures without the keys, for instance) never counts as installed: content captured there would
        /// outlive its interaction. A caller that cannot read <c>__MigrationHistory</c> gets the SQL error, not a guess.
        /// </summary>
        private static async Task<bool> IsStampedAsync(SqlConnection connection, CancellationToken cancellationToken)
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId = @migration_id) THEN 1 ELSE 0 END;";
                command.CommandTimeout = 30;
                Add(command, "@migration_id", SqlDbType.NVarChar, MigrationId, 150);
                return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
            }
        }

        /// <summary>Reads through the role-protected <c>read_conversations</c> procedure.</summary>
        public static async Task<ConversationReadResult> ReadAsync(string connectionString, ConversationReadRequest request,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.read_conversations", 120))
            {
                Add(command, "@reason_code", SqlDbType.TinyInt, (byte)request.ReasonCode);
                Add(command, "@from_utc", SqlDbType.DateTime, request.FromUtc);
                Add(command, "@to_utc", SqlDbType.DateTime, request.ToUtc);
                Add(command, "@case_reference", SqlDbType.NVarChar, string.IsNullOrWhiteSpace(request.CaseReference) ? null : request.CaseReference.Trim(), 200);
                Add(command, "@user_id", SqlDbType.Int, request.UserId);
                Add(command, "@kinds", SqlDbType.TinyInt, (byte)request.Kinds);
                Add(command, "@max_rows", SqlDbType.Int, request.MaxRows);
                Add(command, "@after_created_utc", SqlDbType.DateTime, request.AfterCreatedUtc);
                Add(command, "@after_interaction_id", SqlDbType.BigInt, request.AfterInteractionId);
                Add(command, "@portal_user_upn", SqlDbType.NVarChar, request.PortalUserUpn, 256);
                Add(command, "@portal_user_object_id", SqlDbType.UniqueIdentifier, request.PortalUserObjectId);
                var auditId = Output(command, "@audit_id", SqlDbType.BigInt);
                var more = Output(command, "@more_available", SqlDbType.Bit);
                var retainedFrom = Output(command, "@retained_from_utc", SqlDbType.DateTime2);
                retainedFrom.Scale = 7;
                var resumeCreated = Output(command, "@resume_after_created_utc", SqlDbType.DateTime);
                var resumeId = Output(command, "@resume_after_interaction_id", SqlDbType.BigInt);
                var result = new ConversationReadResult();
                using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                {
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        result.Rows.Add(new ConversationContentRow
                        {
                            InteractionId = InteractionId(reader, "interaction_id"),
                            CreatedUtc = DateTime.SpecifyKind(Value<DateTime>(reader, "created_utc"), DateTimeKind.Utc),
                            UserId = Value<int>(reader, "user_id"),
                            SessionId = Value<int>(reader, "session_id"),
                            SessionRef = reader["session_ref"] as string,
                            RequestId = reader["request_id"] as string,
                            Kind = (ConversationInteractionKind)Value<byte>(reader, "interaction_kind"),
                            BodyFormat = (ConversationContentFormat?)Nullable<byte>(reader, "body_format"),
                            BodyCharCount = Nullable<int>(reader, "body_char_count"),
                            BodyText = reader["body_text"] as string,
                            SummaryOutcome = (ResponseSummaryOutcome?)Nullable<byte>(reader, "summary_outcome"),
                            SummaryText = reader["summary_text"] as string,
                        });
                    }
                }
                result.AuditId = auditId.Value is long id ? id : (long?)null;
                result.MoreAvailable = more.Value is bool m && m;
                result.RetainedFromUtc = retainedFrom.Value is DateTime floor ? DateTime.SpecifyKind(floor, DateTimeKind.Utc) : (DateTime?)null;
                result.ResumeAfterCreatedUtc = resumeCreated.Value is DateTime resumeUtc ? DateTime.SpecifyKind(resumeUtc, DateTimeKind.Utc) : (DateTime?)null;
                result.ResumeAfterInteractionId = resumeId.Value is long resumeAfter ? resumeAfter : (long?)null;
                return result;
            }
        }

        /// <summary>
        /// Lists threads through <c>list_threads</c>. A database without <c>AddConversationThreads</c>
        /// fails with <see cref="ProcedureMissing"/>.
        /// </summary>
        public static async Task<ConversationThreadListResult> ListThreadsAsync(string connectionString, ConversationThreadListRequest request,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.list_threads", 120))
            {
                Add(command, "@reason_code", SqlDbType.TinyInt, (byte)request.ReasonCode);
                Add(command, "@from_utc", SqlDbType.DateTime, request.FromUtc);
                Add(command, "@to_utc", SqlDbType.DateTime, request.ToUtc);
                Add(command, "@case_reference", SqlDbType.NVarChar, string.IsNullOrWhiteSpace(request.CaseReference) ? null : request.CaseReference.Trim(), 200);
                Add(command, "@user_id", SqlDbType.Int, request.UserId);
                Add(command, "@search", SqlDbType.NVarChar, string.IsNullOrWhiteSpace(request.Search) ? null : request.Search.Trim(), 200);
                if (request.App != null) Add(command, "@app", SqlDbType.NVarChar, request.App, 200);
                Add(command, "@max_threads", SqlDbType.Int, request.MaxThreads);
                Add(command, "@max_scanned", SqlDbType.Int, request.MaxScanned);
                Add(command, "@after_created_utc", SqlDbType.DateTime, request.AfterCreatedUtc);
                Add(command, "@after_interaction_id", SqlDbType.BigInt, request.AfterInteractionId);
                if (request.CaptureVersion.HasValue)
                    Add(command, "@capture_version", SqlDbType.BigInt, request.CaptureVersion);
                Add(command, "@portal_user_upn", SqlDbType.NVarChar, request.PortalUserUpn, 256);
                Add(command, "@portal_user_object_id", SqlDbType.UniqueIdentifier, request.PortalUserObjectId);
                var auditId = Output(command, "@audit_id", SqlDbType.BigInt);
                var more = Output(command, "@more_available", SqlDbType.Bit);
                var retainedFrom = Output(command, "@retained_from_utc", SqlDbType.DateTime2);
                retainedFrom.Scale = 7;
                var resumeCreated = Output(command, "@resume_after_created_utc", SqlDbType.DateTime);
                var resumeId = Output(command, "@resume_after_interaction_id", SqlDbType.BigInt);
                var scanned = Output(command, "@scanned", SqlDbType.Int);
                var result = new ConversationThreadListResult();
                var previewBuffer = new char[MaxDisplayPreviewChars + 1];
                var keywordSearch = !string.IsNullOrWhiteSpace(request.Search);
                using (cancellationToken.Register(command.Cancel))
                using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken))
                {
                    var previewOmitted = OptionalColumn(reader, "preview_omitted");
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var thread = new ConversationThreadRow
                        {
                            SessionId = Value<int>(reader, "session_id"),
                            UserId = Nullable<int>(reader, "user_id"),
                            ThreadStartedUtc = Utc(reader, "thread_started_utc"),
                            FirstKeptUtc = Utc(reader, "first_created_utc"),
                            LastKeptUtc = Utc(reader, "last_created_utc"),
                            MessageCount = Value<int>(reader, "message_count"),
                            PromptCount = Value<int>(reader, "prompt_count"),
                            AppClass = reader["app_class"] as string,
                            EarlierNotKept = reader["earlier_not_kept"] is bool earlier && earlier,
                            ListedCreatedUtc = DateTime.SpecifyKind(Value<DateTime>(reader, "listed_created_utc"), DateTimeKind.Utc),
                            ListedInteractionId = InteractionId(reader, "listed_interaction_id"),
                            PreviewInteractionId = NullableInteractionId(reader, "preview_interaction_id"),
                            PreviewKind = (ConversationInteractionKind?)Nullable<byte>(reader, "preview_kind"),
                            PreviewFormat = (ConversationContentFormat?)Nullable<byte>(reader, "preview_format"),
                        };
                        (thread.PreviewText, thread.PreviewOmitted) = await ReadDisplayPreviewAsync(reader, "preview_text", previewBuffer);
                        thread.PreviewSummary = reader["preview_summary"] as string;
                        thread.PreviewOmitted |= previewOmitted >= 0 && reader.GetBoolean(previewOmitted);
                        result.Threads.Add(thread);
                    }

                    if (await reader.NextResultAsync(cancellationToken))
                    {
                        var appOrdinal = OptionalColumn(reader, "message_app_class");
                        var matchPreviewOmitted = OptionalColumn(reader, "preview_omitted");
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            var match = new ConversationThreadMatchRow
                            {
                                SessionId = Value<int>(reader, "session_id"),
                                InteractionId = InteractionId(reader, "interaction_id"),
                                CreatedUtc = DateTime.SpecifyKind(Value<DateTime>(reader, "created_utc"), DateTimeKind.Utc),
                                Kind = (ConversationInteractionKind)Value<byte>(reader, "interaction_kind"),
                                Turn = Nullable<int>(reader, "turn"),
                                BodyFormat = (ConversationContentFormat?)Nullable<byte>(reader, "body_format"),
                            };
                            // Keyword candidates need the whole text to verify a match, subject to the existing SQL page budget.
                            if (keywordSearch)
                                match.BodyText = reader["body_text"] as string;
                            else
                                (match.BodyText, match.PreviewOmitted) = await ReadDisplayPreviewAsync(reader, "body_text", previewBuffer);
                            match.SummaryText = reader["summary_text"] as string;
                            match.InBody = reader["in_body"] is bool inBody && inBody;
                            match.InSummary = reader["in_summary"] is bool inSummary && inSummary;
                            match.Certain = reader["certain"] is bool certain && certain;
                            match.AppClass = appOrdinal < 0 ? null : reader.GetValue(appOrdinal) as string;
                            match.PreviewOmitted |= matchPreviewOmitted >= 0 && reader.GetBoolean(matchPreviewOmitted);
                            result.Matches.Add(match);
                        }
                    }
                    if (await reader.NextResultAsync(cancellationToken))
                    {
                        var threadsById = new System.Collections.Generic.Dictionary<int, ConversationThreadRow>();
                        foreach (var thread in result.Threads) threadsById[thread.SessionId] = thread;
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            if (threadsById.TryGetValue(Value<int>(reader, "session_id"), out var thread))
                                thread.AppClasses.Add(reader["app_class"] as string);
                        }
                    }
                    if (await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
                        result.CaptureVersion = Nullable<long>(reader, "capture_version");
                }
                // Output parameters arrive once the reader is closed.
                result.AuditId = auditId.Value is long id ? id : (long?)null;
                result.MoreAvailable = more.Value is bool m && m;
                result.RetainedFromUtc = retainedFrom.Value is DateTime floor ? DateTime.SpecifyKind(floor, DateTimeKind.Utc) : (DateTime?)null;
                result.ResumeAfterCreatedUtc = resumeCreated.Value is DateTime resumeUtc ? DateTime.SpecifyKind(resumeUtc, DateTimeKind.Utc) : (DateTime?)null;
                result.ResumeAfterInteractionId = resumeId.Value is long resumeAfter ? resumeAfter : (long?)null;
                result.Scanned = scanned.Value is int read ? read : 0;
                return result;
            }
        }

        private static async Task<(string Text, bool Omitted)> ReadDisplayPreviewAsync(SqlDataReader reader, string column, char[] buffer)
        {
            var ordinal = reader.GetOrdinal(column);
            if (await reader.IsDBNullAsync(ordinal)) return (null, false);

            // Read only a fixed-size prefix from SqlClient. Rendering cut HTML/JSON can misread markup or attachment
            // references, so discard the prefix if the full original doesn't fit. SqlClient drains the rest on advance.
            using (var text = reader.GetTextReader(ordinal))
            {
                var count = await text.ReadBlockAsync(buffer, 0, buffer.Length);
                return count == buffer.Length ? (null, true) : (new string(buffer, 0, count), false);
            }
        }

        /// <summary>Reads one thread through the role-protected <c>read_thread</c> procedure.</summary>
        public static async Task<ConversationThreadReadResult> ReadThreadAsync(string connectionString, ConversationThreadReadRequest request,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            using (var connection = await OpenAsync(connectionString, cancellationToken))
            using (var command = Procedure(connection, "conversation_content.read_thread", 120))
            {
                Add(command, "@reason_code", SqlDbType.TinyInt, (byte)request.ReasonCode);
                Add(command, "@session_id", SqlDbType.Int, request.SessionId);
                Add(command, "@case_reference", SqlDbType.NVarChar, string.IsNullOrWhiteSpace(request.CaseReference) ? null : request.CaseReference.Trim(), 200);
                Add(command, "@search", SqlDbType.NVarChar, string.IsNullOrWhiteSpace(request.Search) ? null : request.Search.Trim(), 200);
                Add(command, "@max_rows", SqlDbType.Int, request.MaxRows);
                Add(command, "@after_created_utc", SqlDbType.DateTime, request.AfterCreatedUtc);
                Add(command, "@after_interaction_id", SqlDbType.BigInt, request.AfterInteractionId);
                Add(command, "@portal_user_upn", SqlDbType.NVarChar, request.PortalUserUpn, 256);
                Add(command, "@portal_user_object_id", SqlDbType.UniqueIdentifier, request.PortalUserObjectId);
                var auditId = Output(command, "@audit_id", SqlDbType.BigInt);
                var more = Output(command, "@more_available", SqlDbType.Bit);
                var retainedFrom = Output(command, "@retained_from_utc", SqlDbType.DateTime2);
                retainedFrom.Scale = 7;
                var resumeCreated = Output(command, "@resume_after_created_utc", SqlDbType.DateTime);
                var resumeId = Output(command, "@resume_after_interaction_id", SqlDbType.BigInt);
                var threadUser = Output(command, "@thread_user_id", SqlDbType.Int);
                var threadStarted = Output(command, "@thread_started_utc", SqlDbType.DateTime);
                var earlierNotKept = Output(command, "@earlier_not_kept", SqlDbType.Bit);
                var appClass = Output(command, "@app_class", SqlDbType.NVarChar);
                appClass.Size = 100;
                var result = new ConversationThreadReadResult();
                using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                {
                    var appOrdinal = OptionalColumn(reader, "message_app_class");
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        result.Rows.Add(new ConversationThreadMessageRow
                        {
                            InteractionId = InteractionId(reader, "interaction_id"),
                            AppClass = appOrdinal < 0 ? null : reader.GetValue(appOrdinal) as string,
                            CreatedUtc = DateTime.SpecifyKind(Value<DateTime>(reader, "created_utc"), DateTimeKind.Utc),
                            RequestId = reader["request_id"] as string,
                            Kind = (ConversationInteractionKind)Value<byte>(reader, "interaction_kind"),
                            Turn = Nullable<int>(reader, "turn"),
                            BodyFormat = (ConversationContentFormat?)Nullable<byte>(reader, "body_format"),
                            BodyCharCount = Nullable<int>(reader, "body_char_count"),
                            BodyText = reader["body_text"] as string,
                            SummaryOutcome = (ResponseSummaryOutcome?)Nullable<byte>(reader, "summary_outcome"),
                            SummaryText = reader["summary_text"] as string,
                        });
                    }
                }
                result.AuditId = auditId.Value is long id ? id : (long?)null;
                result.MoreAvailable = more.Value is bool m && m;
                result.RetainedFromUtc = retainedFrom.Value is DateTime floor ? DateTime.SpecifyKind(floor, DateTimeKind.Utc) : (DateTime?)null;
                result.ResumeAfterCreatedUtc = resumeCreated.Value is DateTime resumeUtc ? DateTime.SpecifyKind(resumeUtc, DateTimeKind.Utc) : (DateTime?)null;
                result.ResumeAfterInteractionId = resumeId.Value is long resumeAfter ? resumeAfter : (long?)null;
                result.ThreadUserId = threadUser.Value is int user ? user : (int?)null;
                result.ThreadStartedUtc = threadStarted.Value is DateTime started ? DateTime.SpecifyKind(started, DateTimeKind.Utc) : (DateTime?)null;
                result.EarlierNotKept = earlierNotKept.Value is bool earlier && earlier;
                result.AppClass = appClass.Value as string;
                return result;
            }
        }

        private static int OptionalColumn(SqlDataReader reader, string name)
        {
            for (var index = 0; index < reader.FieldCount; index++)
                if (reader.GetName(index) == name) return index;
            return -1;
        }

        /// <summary>The SQL error number behind <paramref name="ex"/>, if there is one. A transaction refusal raised with
        /// RAISERROR arrives as 50000 and is reported as its own number.</summary>
        public static int? SqlErrorNumber(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is SqlException sql)
                {
                    if (sql.Number == 50000)
                    {
                        if (sql.Message.Contains("[" + ReadInsideTransaction + "]")) return ReadInsideTransaction;
                        if (sql.Message.Contains("[51122]")) return 51122;
                        if (sql.Message.Contains("[51127]")) return 51127;
                    }
                    return sql.Number;
                }
            }
            return null;
        }

        /// <summary>
        /// A fixed, content-free description of a failure, safe to log and to return to a caller: never the exception's
        /// message, which for a SQL error can echo a parameter.
        /// </summary>
        public static string Classify(Exception ex)
        {
            switch (SqlErrorNumber(ex))
            {
                case null: return ex is OperationCanceledException || ex is TimeoutException ? "timeout" : "unexpected";
                case ProcedureMissing: return "not-installed";
                case BodiesNotAuthorised:
                case SummariesNotAuthorised:
                case ExpiryNotAuthorised:
                case AuditExpiryNotAuthorised:
                case StateNotAuthorised:
                case GapNotAuthorised:
                case PassNotAuthorised:
                case ReadsNotAuthorised:
                case ProbeNotAuthorised:
                case PortalReadRefused: return "service-role-missing";
                case NotAReader: return "not-a-reader";
                case StatusNotAuthorised: return "no-content-role";
                case FullCaptureOff:
                case SummariesOff: return "capture-off";
                case ReadInsideTransaction: return "in-transaction";
                case ReasonMissing: return "reason-missing";
                case RangeRefused: return "range-refused";
                case CaseReferenceTooLong: return "case-reference-too-long";
                case SearchRefused: return "search-refused";
                case -2: return "timeout";
                case 1205: return "deadlock";
                default: return "sql-error";
            }
        }

        private static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(connectionString)) throw new ArgumentNullException(nameof(connectionString));
            var connection = AzureSqlTokenAuth.CreateConnection(IsolatedConnectionString(connectionString), cancellationToken);
            try
            {
                await connection.OpenAsync(cancellationToken);
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private static SqlCommand Procedure(SqlConnection connection, string name, int timeoutSeconds)
        {
            var command = connection.CreateCommand();
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = name;
            command.CommandTimeout = timeoutSeconds;
            return command;
        }

        private static void Add(SqlCommand command, string name, SqlDbType type, object value, int size = 0)
        {
            var parameter = new SqlParameter(name, type) { Value = value ?? DBNull.Value };
            if (size > 0) parameter.Size = size;
            command.Parameters.Add(parameter);
        }

        private static SqlParameter Output(SqlCommand command, string name, SqlDbType type)
        {
            var parameter = new SqlParameter(name, type) { Direction = ParameterDirection.Output };
            command.Parameters.Add(parameter);
            return parameter;
        }

        private static T Value<T>(SqlDataReader reader, string column) => (T)reader[column];

        /// <summary>The procedures return a bigint, but an int until the database upgrade that widens the ID has run. The
        /// portal can meet both, so it reads either.</summary>
        private static long InteractionId(SqlDataReader reader, string column) => Convert.ToInt64(reader[column]);

        private static long? NullableInteractionId(SqlDataReader reader, string column)
        {
            // Read once: the readers are sequential.
            var value = reader[column];
            return value is DBNull ? (long?)null : Convert.ToInt64(value);
        }

        private static T? Nullable<T>(SqlDataReader reader, string column) where T : struct =>
            reader[column] is T value ? value : (T?)null;

        private static DateTime? Utc(SqlDataReader reader, string column) =>
            reader[column] is DateTime value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : (DateTime?)null;
    }
}
