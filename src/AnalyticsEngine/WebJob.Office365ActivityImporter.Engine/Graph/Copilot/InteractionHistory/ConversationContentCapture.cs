using Common.Entities.Config;
using Common.Entities.ConversationContent;
using Common.Entities.Entities.Copilot;
using DataUtils;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory
{
    /// <summary>Where captured content goes. Production is <see cref="SqlConversationContentSink"/>; tests use a fake.</summary>
    public interface IConversationContentSink
    {
        Task<ConversationContentStatus> GetStatusAsync(CancellationToken cancellationToken);
        Task<int> CaptureBodiesAsync(IReadOnlyList<InteractionBodyRow> batch, CancellationToken cancellationToken);
        Task<int> CaptureSummariesAsync(IReadOnlyList<ResponseSummaryRow> batch, CancellationToken cancellationToken);
        /// <summary>When the database records response summaries as switched on since, or null when it records them as off.</summary>
        Task<DateTime?> SummariesSwitchedOnSinceAsync(CancellationToken cancellationToken);
        Task RecordCaptureGapAsync(CaptureGapKind kind, CaptureGapReason reason, int items, DateTime oldestCreatedUtc,
            DateTime newestCreatedUtc, CancellationToken cancellationToken);
        Task<bool> RecordCapturePassAsync(DateTime coveredToUtc, bool fullCaptureEnabled, bool summariesEnabled,
            CancellationToken cancellationToken);
        /// <summary>How many of these people's read records the database wrote. With <paramref name="extendOnly"/> it only
        /// extends records that exist and whose end the read's window reaches.</summary>
        Task<int> RecordUserReadsAsync(IReadOnlyList<UserReadRow> reads, bool fullCaptureEnabled, bool summariesEnabled,
            bool extendOnly, CancellationToken cancellationToken);
        /// <summary>Of messages read again and dropped as already saved, those whose content of a kind that is switched on
        /// is neither stored nor recorded as a gap. Ids and flags only.</summary>
        Task<IReadOnlyList<UncapturedInteraction>> FindUncapturedAsync(IReadOnlyList<InteractionProbeRow> rows, CancellationToken cancellationToken);
    }

    public sealed class SqlConversationContentSink : IConversationContentSink
    {
        private readonly string _connectionString;

        public SqlConversationContentSink(string connectionString) => _connectionString = connectionString;

        public Task<ConversationContentStatus> GetStatusAsync(CancellationToken cancellationToken) =>
            ConversationContentStore.GetStatusAsync(_connectionString, null, null, null, cancellationToken);

        public Task<int> CaptureBodiesAsync(IReadOnlyList<InteractionBodyRow> batch, CancellationToken cancellationToken) =>
            ConversationContentStore.CaptureBodiesAsync(_connectionString, batch, cancellationToken);

        public Task<int> CaptureSummariesAsync(IReadOnlyList<ResponseSummaryRow> batch, CancellationToken cancellationToken) =>
            ConversationContentStore.CaptureSummariesAsync(_connectionString, batch, cancellationToken);

        public Task<DateTime?> SummariesSwitchedOnSinceAsync(CancellationToken cancellationToken) =>
            ConversationContentStore.SummariesSwitchedOnSinceAsync(_connectionString, cancellationToken);

        public Task RecordCaptureGapAsync(CaptureGapKind kind, CaptureGapReason reason, int items, DateTime oldestCreatedUtc,
            DateTime newestCreatedUtc, CancellationToken cancellationToken) =>
            ConversationContentStore.RecordCaptureGapAsync(_connectionString, kind, reason, items, oldestCreatedUtc, newestCreatedUtc, cancellationToken);

        public Task<bool> RecordCapturePassAsync(DateTime coveredToUtc, bool fullCaptureEnabled, bool summariesEnabled,
            CancellationToken cancellationToken) =>
            ConversationContentStore.RecordCapturePassAsync(_connectionString, coveredToUtc, fullCaptureEnabled, summariesEnabled, cancellationToken);

        public Task<int> RecordUserReadsAsync(IReadOnlyList<UserReadRow> reads, bool fullCaptureEnabled, bool summariesEnabled,
            bool extendOnly, CancellationToken cancellationToken) =>
            ConversationContentStore.RecordUserReadsAsync(_connectionString, reads, fullCaptureEnabled, summariesEnabled, extendOnly,
                cancellationToken);

        public Task<IReadOnlyList<UncapturedInteraction>> FindUncapturedAsync(IReadOnlyList<InteractionProbeRow> rows, CancellationToken cancellationToken) =>
            ConversationContentStore.FindUncapturedAsync(_connectionString, rows, cancellationToken);
    }

    /// <summary>
    /// Captures the full text of Copilot prompts and responses, and model-written summaries of responses, for the
    /// governed <c>conversation_content</c> store. Created for one import cycle by <see cref="StartAsync"/>, which returns
    /// null (and so costs nothing) unless a switch is on and the database agrees.
    /// </summary>
    /// <remarks>
    /// <para>The flow follows the importer's chunks. <see cref="Collect"/> runs as each user's interactions load, and
    /// keeps a compressed copy of every message the policy covers, tied to the stats object the importer saves it from.
    /// <see cref="Track"/> ties that copy to the entity saved for it, and <see cref="FlushChunkAsync"/>, after the save,
    /// stores bodies by the saved ids and summarises responses. Nothing is kept from one chunk to the next.</para>
    /// <para>A message read again and dropped as already saved is tied to its saved id by <see cref="TrackExisting"/>. The
    /// flush asks the database which of those lack content they should have and have no gap for it (a run that stopped
    /// between saving them and storing their content leaves them so), and offers those again through the same paths, so
    /// a chunk's read records never vouch for content that is neither held nor recorded as a gap.</para>
    /// <para>Forward-only: only messages created at or after the database's epoch for each switch, and inside the
    /// retention period, are taken. The capture procedures apply the same rule, and they decide.</para>
    /// <para>Never fatal: a failure is counted and logged as a fixed classification, and content it leaves unkept is
    /// recorded as a capture gap (dates and a count) if that can be done. If it can't, or it is unclear what was kept,
    /// the chunk's read records are withheld and the cycle records no pass. No text from a message, a model or an
    /// exception message is ever logged.</para>
    /// </remarks>
    public sealed class ConversationContentCapture : IDisposable
    {
        /// <summary>Most compressed content held for one chunk before the chunk is ended early and saved.</summary>
        /// <remarks>
        /// A soft cap, with a bounded overshoot. It is checked before each user starts loading
        /// (<c>CopilotInteractionHistoryImporter.LoadChunkInParallelAsync</c>), and a user who has started is collected in
        /// full. At most the import's Graph load parallelism (4) users are past the check at once, and each is limited to
        /// <c>GraphAiInteractionSourceLoader.MaxPagesPerUser</c> × <c>GraphPageSize</c> (50 × 100 = 5,000) messages a cycle.
        /// So a chunk holds at most this cap plus the compressed text of 4 × 5,000 messages. That is less than the
        /// uncompressed Graph payloads the loader already holds for the same users while it reads them.
        /// </remarks>
        public const long DefaultChunkBudgetBytes = 64L * 1024 * 1024;

        internal const int SummaryParallelism = 4;

        private readonly ILogger _logger;
        private readonly IConversationContentSink _sink;
        private readonly IResponseSummaryBackend _summariser;
        private readonly bool _ownsSummariser;
        private readonly string _summaryDeployment;
        private readonly int _summaryCap;
        private readonly TimeSpan _summaryBudget;
        private readonly long _chunkBudgetBytes;
        private readonly ConcurrentDictionary<InteractionStats, Pending> _pending = new ConcurrentDictionary<InteractionStats, Pending>(ReferenceComparer.Instance);
        private readonly List<KeyValuePair<CopilotInteraction, Pending>> _tracked = new List<KeyValuePair<CopilotInteraction, Pending>>();
        private readonly List<Item> _existing = new List<Item>();
        private readonly Stopwatch _summaryTime = new Stopwatch();
        private readonly Func<TimeSpan> _summaryElapsed;
        private readonly Func<TimeSpan, CancellationTokenSource> _newSummaryBudget;
        private readonly Stopwatch _storeTime = new Stopwatch();
        private long _chunkBytes;
        private volatile bool _bodiesStopped;
        private volatile bool _summariesStopped;
        private volatile bool _passIncomplete;
        private volatile bool _chunkIncomplete;
        private bool _chunkReadsVouched;
        private bool _extendOnlyExplained;
        private int _summaryRequests;
        private int _summaryPolicyFailures;

        /// <summary>Messages created at or after this are stored in full; null when full capture is not active.</summary>
        public DateTime? BodiesFromUtc { get; }

        /// <summary>Responses created at or after this are summarised; null when summaries are not active.</summary>
        public DateTime? SummariesFromUtc { get; }

        /// <summary>True once this cycle has let content go without recording it as a gap, or stopped keeping a kind of
        /// content part-way. The pass then cannot vouch for the period it read, so <see cref="RecordPassAsync"/> records
        /// nothing.</summary>
        public bool PassIncomplete => _passIncomplete;

        public ConversationContentCounters Counters { get; } = new ConversationContentCounters();

        /// <param name="summaryElapsed">The summary work time spent so far; by default, the time measured around each set
        /// of summary calls. A test supplies its own to spend the budget without depending on real time.</param>
        /// <param name="newSummaryBudget">Creates the cancellation source that ends a set's calls when the budget runs out,
        /// from the time left; by default, one that cancels after that time. A test can keep the token live, to prove the
        /// admission check doesn't depend on when a timer fires.</param>
        internal ConversationContentCapture(ILogger logger, IConversationContentSink sink, DateTime? bodiesFromUtc,
            DateTime? summariesFromUtc, IResponseSummaryBackend summariser, bool ownsSummariser, string summaryDeployment,
            int summaryCap, TimeSpan summaryBudget, long chunkBudgetBytes = DefaultChunkBudgetBytes,
            Func<TimeSpan> summaryElapsed = null, Func<TimeSpan, CancellationTokenSource> newSummaryBudget = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            BodiesFromUtc = bodiesFromUtc;
            SummariesFromUtc = summariser != null ? summariesFromUtc : null;
            _summariser = summariser;
            _ownsSummariser = ownsSummariser;
            _summaryDeployment = string.IsNullOrWhiteSpace(summaryDeployment) ? "unknown" : summaryDeployment;
            _summaryCap = summaryCap;
            _summaryBudget = summaryBudget;
            _chunkBudgetBytes = chunkBudgetBytes > 0 ? chunkBudgetBytes : DefaultChunkBudgetBytes;
            _summaryElapsed = summaryElapsed ?? (() => _summaryTime.Elapsed);
            _newSummaryBudget = newSummaryBudget ?? (left => new CancellationTokenSource(left));
        }

        /// <summary>
        /// The capture for this cycle, or null when nothing is to be captured: both switches off (no database call is
        /// made), the database not upgraded, the importer's identity outside <c>conversation_content_service</c>, or the
        /// database not yet recording a switch as on.
        /// </summary>
        public static async Task<ConversationContentCapture> StartAsync(AppConfig appConfig, ILogger logger, IClock clock,
            IConversationContentSink sink = null, IResponseSummaryBackend summariser = null, long chunkBudgetBytes = DefaultChunkBudgetBytes)
        {
            var settings = appConfig?.ConversationContent;
            if (settings == null || (!settings.FullCaptureEnabled && !settings.SummariesEnabled)) return null;

            var summariesWanted = settings.SummariesEnabled;
            if (summariesWanted && summariser == null && !settings.SummaryModelConfigured)
            {
                logger.LogWarning("Copilot conversation content: response summaries are switched on, but " +
                    $"{ConversationContentSettings.SummaryEndpointName} or {ConversationContentSettings.SummaryDeploymentName} is missing " +
                    "or invalid, so no response is summarised. The prompt-categorisation model is never used instead.");
                summariesWanted = false;
            }
            if (!settings.FullCaptureEnabled && !summariesWanted) return null;

            sink = sink ?? new SqlConversationContentSink(appConfig.ConnectionStrings?.DatabaseConnectionString);
            ConversationContentStatus status;
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                    status = await sink.GetStatusAsync(timeout.Token);
            }
            catch (Exception ex)
            {
                var reason = ConversationContentStore.Classify(ex);
                logger.LogWarning($"Copilot conversation content: nothing is captured this cycle because the content store could not be read ({reason})." +
                    (reason == "no-content-role" || reason == "service-role-missing" ? " " + ServiceRoleAdvice : ""));
                return null;
            }

            if (!status.Installed)
            {
                logger.LogWarning("Copilot conversation content: switched on in settings, but the database has not been upgraded to a " +
                    "version with the conversation_content schema, or that upgrade has not finished, so nothing is captured. Run the database upgrade.");
                return null;
            }
            if (!status.CallerIsService)
            {
                logger.LogWarning("Copilot conversation content: nothing is captured this cycle because the importer's database identity " +
                    "is not a member of conversation_content_service. " + ServiceRoleAdvice);
                return null;
            }

            var retainedFrom = clock.UtcNow.AddDays(-(status.RetentionDays ?? settings.RetentionDays));
            DateTime? bodiesFrom = null;
            if (settings.FullCaptureEnabled)
            {
                if (status.FullCaptureEnabled && status.FullCaptureSinceUtc != null)
                    bodiesFrom = Max(status.FullCaptureSinceUtc.Value, retainedFrom);
                else
                    logger.LogWarning("Copilot conversation content: full capture is switched on in settings but the database does not " +
                        "record it as on yet (the ConversationContent stage records it at the start of each cycle), so no text is kept this cycle.");
            }
            DateTime? summariesFrom = null;
            if (summariesWanted)
            {
                if (status.SummariesEnabled && status.SummariesSinceUtc != null)
                    summariesFrom = Max(status.SummariesSinceUtc.Value, retainedFrom);
                else
                    logger.LogWarning("Copilot conversation content: response summaries are switched on in settings but the database does " +
                        "not record them as on yet, so no response is summarised this cycle.");
            }
            if (bodiesFrom == null && summariesFrom == null) return null;

            var ownsSummariser = false;
            if (summariesFrom != null && summariser == null)
            {
                summariser = new AzureFoundryResponseSummaryBackend(appConfig);
                ownsSummariser = true;
            }

            var capture = new ConversationContentCapture(logger, sink, bodiesFrom, summariesFrom, summariser, ownsSummariser,
                settings.SummaryDeployment, settings.SummariesMaxPerCycle, TimeSpan.FromSeconds(settings.SummariesBudgetSeconds), chunkBudgetBytes);
            logger.LogInformation("Copilot conversation content: " +
                (bodiesFrom != null ? $"keeping the full text of prompts and responses created since {bodiesFrom:u}" : "full text is not kept") + "; " +
                (summariesFrom != null ? $"summarising responses created since {summariesFrom:u} (at most {settings.SummariesMaxPerCycle} a cycle)" : "responses are not summarised") + ".");
            return capture;
        }

        internal const string ServiceRoleAdvice =
            "Re-run the installer, or ask a DBA to run: ALTER ROLE conversation_content_service ADD MEMBER [<importer identity>];";

        /// <summary>True once the content held for this chunk reaches its budget; the importer then loads no more users
        /// into the chunk, saves it, and carries the rest over.</summary>
        public bool ChunkBudgetExhausted => Interlocked.Read(ref _chunkBytes) >= _chunkBudgetBytes;

        /// <summary>
        /// Keeps a compressed copy of each message the policy covers, tied to the <paramref name="stats"/> object the
        /// importer will save it from. Safe to call from parallel loads.
        /// </summary>
        public void Collect(IReadOnlyList<AiInteraction> interactions, IReadOnlyList<InteractionStats> stats)
        {
            if (interactions == null || stats == null || stats.Count == 0) return;
            var bodies = BodiesFromUtc != null && !_bodiesStopped;
            var summaries = SummariesFromUtc != null && !_summariesStopped;
            if (!bodies && !summaries) return;

            // Keyed on the untruncated session and interaction ids, as the stats were made from them.
            var payloads = new Dictionary<string, AiInteraction>(StringComparer.Ordinal);
            foreach (var interaction in interactions)
            {
                if (interaction?.Id != null && interaction.SessionId != null)
                    payloads[interaction.SessionId + "|" + interaction.Id] = interaction;
            }

            foreach (var s in stats)
            {
                var keepBody = bodies && (s.IsUserPrompt || s.IsAiResponse) && s.CreatedUtc >= BodiesFromUtc.Value;
                var summarise = summaries && s.IsAiResponse && s.CreatedUtc >= SummariesFromUtc.Value;
                if (!keepBody && !summarise) continue;
                if (!payloads.TryGetValue(s.SessionRef + "|" + s.GraphInteractionId, out var payload)) continue;

                var original = ConversationContentRendering.BuildOriginal(payload.Body?.ContentType, payload.Body?.Content, payload.Attachments);
                var compressed = ConversationContentCodec.Compress(original.Text);
                var pending = new Pending
                {
                    CreatedUtc = s.CreatedUtc,
                    Format = original.Format,
                    CharCount = original.Text.Length,
                    Compressed = compressed,
                    SearchFilter = keepBody ? ConversationSearchFilter.Create(original.Format, original.Text) : null,
                    KeepBody = keepBody,
                    Summarise = summarise
                };
                _pending[s] = pending;
                Interlocked.Add(ref _chunkBytes, compressed.Length + (pending.SearchFilter?.Length ?? 0));
            }
        }

        /// <summary>Ties the content collected for <paramref name="stats"/> to the entity saved for it. Call before the
        /// save, from one thread.</summary>
        public void Track(CopilotInteraction entity, InteractionStats stats)
        {
            if (entity != null && stats != null && _pending.TryGetValue(stats, out var pending))
                _tracked.Add(new KeyValuePair<CopilotInteraction, Pending>(entity, pending));
        }

        /// <summary>Ties the content collected for <paramref name="stats"/> to the message the database already holds for
        /// it: the importer read it again and dropped it as saved. The flush offers it again only if the database lacks
        /// its content and has no gap for it. Call from one thread.</summary>
        public void TrackExisting(long interactionId, InteractionStats stats)
        {
            if (interactionId > 0 && stats != null && _pending.TryGetValue(stats, out var pending))
                _existing.Add(new Item(interactionId, pending));
        }

        /// <summary>Stores the chunk's bodies by the ids the save gave them, summarises its responses, offers again the
        /// content of messages read again that the database lacks, and lets go of everything held for the chunk. Never
        /// throws.</summary>
        public async Task FlushChunkAsync()
        {
            try
            {
                if (_tracked.Count == 0 && _existing.Count == 0) return;
                if (ChunkBudgetExhausted) Counters.ChunksEndedEarly++;
                var saved = _tracked.Where(t => t.Key.ID > 0).Select(t => new Item(t.Key.ID, t.Value)).ToList();
                var missing = await ReconcileAsync();
                await StoreBodiesAsync(saved, false);
                await StoreBodiesAsync(missing.Bodies, true);
                await SummariseAsync(saved, false);
                await SummariseAsync(missing.Summaries, true);
            }
            catch (Exception ex)
            {
                MarkIncomplete();
                _logger.LogWarning($"Copilot conversation content: storing this chunk's content stopped early ({ConversationContentStore.Classify(ex)}). Interaction statistics are kept.");
            }
            finally
            {
                // The chunk's verdict for its people's read records, taken before the next chunk can change anything.
                _chunkReadsVouched = !_chunkIncomplete && !_bodiesStopped && !_summariesStopped;
                _chunkIncomplete = false;
                ResetChunk();
            }
        }

        /// <summary>
        /// Records how far the importer has now read each of these people, once their watermarks are saved, so a search
        /// for one person can tell "no conversations" from "not read". Only when nothing in the chunk just flushed went
        /// unaccounted for and no kind of content stopped being kept this cycle: a chunk that falls short leaves its people's
        /// records where they were. A person's next recorded read then starts their record again if its window begins after
        /// the record's end, and otherwise extends it. With <paramref name="extendOnly"/>, which the importer asks for when a
        /// user scope purge may have run while the chunk was read, the database only extends records that exist and whose end
        /// the window reaches; it assumes the same while a purge holds its lock. Never throws; a failure, or a record the
        /// database does not take, means no pass is recorded this cycle.
        /// </summary>
        public async Task RecordReadsAsync(IReadOnlyList<UserReadRow> reads, bool extendOnly = false)
        {
            var vouched = _chunkReadsVouched;
            _chunkReadsVouched = false;
            if (reads == null || reads.Count == 0) return;
            var people = reads.Select(r => r.UserId).Distinct().Count();
            if (!vouched)
            {
                Counters.ReadsWithheld += people;
                return;
            }
            try
            {
                int recorded;
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                    recorded = await _sink.RecordUserReadsAsync(reads, BodiesFromUtc != null, SummariesFromUtc != null, extendOnly, timeout.Token);
                Counters.ReadsRecorded += recorded;
                if (extendOnly && !_extendOnlyExplained)
                {
                    _extendOnlyExplained = true;
                    _logger.LogInformation("Copilot conversation content: a user scope purge may have run while this cycle was reading, " +
                        "so the database only extended read records that already existed. People without one, or whose record would " +
                        "have to start again, get no record for this cycle's window, and nothing retries it: a later read records only " +
                        "its own window, so until a recorded read covers this one, searches for them can't report it as having no " +
                        "activity. They report it as not read or not imported yet, unless an earlier coverage reason applies, such as " +
                        "capture being off or the content having expired.");
                }
                if (recorded < people)
                {
                    Counters.ReadsWithheld += people - recorded;
                    _passIncomplete = true;
                    _logger.LogInformation("Copilot conversation content: the database did not record how far some people have been read " +
                        "(it records other switches than this cycle captured with, or a user scope purge may have run while it read them), " +
                        "so no completed pass is recorded this cycle.");
                }
            }
            catch (Exception ex)
            {
                Counters.ReadsWithheld += people;
                _passIncomplete = true;
                _logger.LogWarning($"Copilot conversation content: how far {people} people have been read could not be recorded " +
                    $"({ConversationContentStore.Classify(ex)}): the database did not confirm their read records, so no completed " +
                    "pass is recorded this cycle. A later read records only its own window, so searches for them may report this " +
                    "cycle's window as not read unless that read reaches back to where their record ends.");
            }
        }

        /// <summary>
        /// Records that everyone in scope has been read up to <paramref name="coveredToUtc"/>, with every message this pass
        /// could not keep recorded as a gap. That makes the period read, not complete: among its other checks, the portal
        /// says a period without content had no activity only when no gap in the captured text is recorded in it; a summary
        /// gap makes only the summaries partial. The importer calls it only after a pass that read everyone in scope, and
        /// not when <see cref="PassIncomplete"/>; the database records the pass only when its switches match the ones this
        /// cycle captured with, and the pass is the first one it records or ends later than the one it already records.
        /// Never throws.
        /// </summary>
        public async Task<bool> RecordPassAsync(DateTime coveredToUtc)
        {
            if (_passIncomplete) return false;
            try
            {
                bool recorded;
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                    recorded = await _sink.RecordCapturePassAsync(coveredToUtc, BodiesFromUtc != null, SummariesFromUtc != null, timeout.Token);
                _logger.LogInformation(recorded
                    ? $"Copilot conversation content: everyone in scope has been read up to messages created before {coveredToUtc:u}, and the pass is recorded."
                    : "Copilot conversation content: the database did not record this pass. It records a pass only when its switches " +
                      "match the ones this cycle captured with, and the pass is the first one recorded or ends later than the one " +
                      "already recorded.");
                return recorded;
            }
            catch (Exception ex)
            {
                // The pass is written before the database answers, so a lost answer can leave it recorded.
                _logger.LogWarning($"Copilot conversation content: the database did not confirm this completed pass ({ConversationContentStore.Classify(ex)}), " +
                    "so it may or may not have been recorded. The portal's conversation content page shows the latest pass recorded; " +
                    "dates after it may still show as not imported yet until a later pass is recorded.");
                return false;
            }
        }

        /// <summary>The cycle's content line, logged separately from the import's own summary line.</summary>
        public void LogCycle()
        {
            var c = Counters;
            _logger.LogInformation(
                "Copilot conversation content: " +
                (BodiesFromUtc != null
                    ? $"{c.BodiesCaptured} bodies captured of {c.BodiesOffered} offered ({c.BytesBeforeCompression / 1048576.0:N1} MB before compression, " +
                      $"{c.BytesAfterCompression / 1048576.0:N1} MB after), {c.BodiesFailed} failed"
                    : "full text not kept") + "; " +
                (SummariesFromUtc != null
                    ? $"summaries: {c.Summarised} written, {c.NothingToSummarise} with nothing to summarise, {c.Refused} refused by the summary model, " +
                      $"{c.SummariesFailed} failed, {c.SummariesCapped} not attempted (cap {_summaryCap} a cycle, {_summaryBudget.TotalSeconds:N0}s budget), " +
                      $"{c.SummariesBeforeSwitchOn} created before summaries were last switched on"
                    : "responses not summarised") +
                $"; {c.ChunksEndedEarly} chunk(s) ended early at the {_chunkBudgetBytes / 1048576} MB memory cap; " +
                $"read records: {c.ReadsRecorded} people recorded, {c.ReadsWithheld} withheld; " +
                $"messages read again: {c.BodiesRestored} bodies and {c.SummariesRestored} summaries restored; " +
                $"{_storeTime.Elapsed.TotalSeconds:N1}s storing, {_summaryTime.Elapsed.TotalSeconds:N1}s summarising." +
                (c.LastFailure != null ? $" Last failure: {c.LastFailure}." : ""));
        }

        public void Dispose()
        {
            ResetChunk();
            if (_ownsSummariser) (_summariser as IDisposable)?.Dispose();
        }

        /// <summary>
        /// Of the messages this chunk read again and dropped as already saved, those whose content of a kind this cycle
        /// keeps is neither stored nor recorded as a gap, to be offered again through the normal paths. A run that stopped
        /// between saving messages and storing their content, or a chunk that could neither store nor record a gap for
        /// some, leaves them so; their watermark may have moved on, and the overlap reads them again. When the database
        /// cannot be asked, or reports content this cycle cannot offer, the chunk's people are not recorded as read.
        /// </summary>
        private async Task<(List<Item> Bodies, List<Item> Summaries)> ReconcileAsync()
        {
            var bodies = new List<Item>();
            var summaries = new List<Item>();
            var keepBodies = BodiesFromUtc != null && !_bodiesStopped;
            var keepSummaries = SummariesFromUtc != null && !_summariesStopped;
            var candidates = new Dictionary<long, Pending>();
            foreach (var item in _existing)
            {
                if ((keepBodies && item.Pending.KeepBody) || (keepSummaries && item.Pending.Summarise))
                    candidates[item.InteractionId] = item.Pending;
            }
            if (candidates.Count == 0) return (bodies, summaries);

            var probe = candidates.Select(c => new InteractionProbeRow { InteractionId = c.Key, CreatedUtc = c.Value.CreatedUtc }).ToList();
            var missing = new List<UncapturedInteraction>();
            _storeTime.Start();
            try
            {
                for (var start = 0; start < probe.Count; start += ConversationContentStore.ProbeBatchRows)
                {
                    var batch = probe.GetRange(start, Math.Min(ConversationContentStore.ProbeBatchRows, probe.Count - start));
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                        missing.AddRange(await _sink.FindUncapturedAsync(batch, timeout.Token));
                }
            }
            catch (Exception ex)
            {
                var reason = ConversationContentStore.Classify(ex);
                MarkIncomplete();
                Counters.LastFailure = "reconcile-" + reason;
                _logger.LogWarning($"Copilot conversation content: could not check whether {candidates.Count} message(s) read again have their " +
                    $"content ({reason}), so this chunk's people are not recorded as read this cycle. Interaction statistics are kept.");
                return (bodies, summaries);
            }
            finally
            {
                _storeTime.Stop();
            }

            foreach (var found in missing)
            {
                if (!candidates.TryGetValue(found.InteractionId, out var pending)) continue;
                if (found.MissingBody)
                {
                    if (keepBodies && pending.KeepBody) bodies.Add(new Item(found.InteractionId, pending));
                    else MarkIncomplete();
                }
                if (found.MissingSummary)
                {
                    if (keepSummaries && pending.Summarise) summaries.Add(new Item(found.InteractionId, pending));
                    else MarkIncomplete();
                }
            }
            return (bodies, summaries);
        }

        private async Task StoreBodiesAsync(IReadOnlyList<Item> items, bool restoring)
        {
            if (BodiesFromUtc == null || _bodiesStopped) return;
            var rows = items
                .Where(i => i.Pending.KeepBody)
                .Select(i => new InteractionBodyRow
                {
                    InteractionId = i.InteractionId,
                    Format = i.Pending.Format,
                    CharCount = i.Pending.CharCount,
                    Body = i.Pending.Compressed,
                    SearchFilter = i.Pending.SearchFilter,
                    CreatedUtc = i.Pending.CreatedUtc
                })
                .ToList();
            if (rows.Count == 0) return;

            _storeTime.Start();
            try
            {
                foreach (var batch in ConversationContentStore.BodyBatches(rows))
                {
                    if (_bodiesStopped) return;
                    Counters.BodiesOffered += batch.Count;
                    foreach (var row in batch)
                    {
                        Counters.BytesBeforeCompression += row.CharCount * 2L;
                        Counters.BytesAfterCompression += row.Body.Length;
                    }
                    try
                    {
                        int captured;
                        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
                            captured = await _sink.CaptureBodiesAsync(batch, timeout.Token);
                        Counters.BodiesCaptured += captured;
                        if (restoring) Counters.BodiesRestored += captured;
                    }
                    catch (Exception ex) when (ConversationContentStore.SqlErrorNumber(ex) == ConversationContentStore.FullCaptureOff)
                    {
                        // Switched off since the cycle started: the database is the authority, so nothing more is kept.
                        _bodiesStopped = true;
                        MarkIncomplete();
                        _logger.LogInformation("Copilot conversation content: full capture was switched off during this cycle, so no more text is kept.");
                    }
                    catch (Exception ex)
                    {
                        Counters.BodiesFailed += batch.Count;
                        Counters.LastFailure = ConversationContentStore.Classify(ex);
                        await RecordGapAsync(CaptureGapKind.Bodies, CaptureGapReason.StorageFailed, batch.Select(b => b.CreatedUtc).ToList());
                    }
                }
            }
            finally
            {
                _storeTime.Stop();
            }
        }

        private async Task SummariseAsync(IReadOnlyList<Item> items, bool restoring)
        {
            if (SummariesFromUtc == null || _summariesStopped) return;
            var candidates = items.Where(i => i.Pending.Summarise).ToList();
            if (candidates.Count == 0) return;

            // Asked before each set of model calls (a chunk's new responses, then those of messages read again that still
            // lack a summary), so a switch-off recorded during the cycle stops the next set's calls; the summaries of calls
            // already made are refused when stored. No model is called for a set unless the database confirms, and none for
            // a response created before the epoch it confirms: summaries switched off and on again during the cycle move the
            // epoch past responses this cycle collected under the old one.
            var policy = await SummariesSwitchedOnSinceAsync();
            if (policy.Asked && policy.SinceUtc == null)
            {
                _summariesStopped = true;
                MarkIncomplete();
                _logger.LogInformation("Copilot conversation content: response summaries were switched off during this cycle, so no more responses are summarised.");
                return;
            }
            if (!policy.Asked)
            {
                Counters.SummariesCapped += candidates.Count;
                await RecordGapAsync(CaptureGapKind.Summaries, CaptureGapReason.NotAttempted, candidates.Select(c => c.Pending.CreatedUtc).ToList());
                return;
            }
            var epoch = policy.SinceUtc.Value;
            var beforeEpoch = candidates.Count(c => c.Pending.CreatedUtc < epoch);
            if (beforeEpoch > 0)
            {
                // Outside the summaries' coverage by definition, so neither summarised nor a gap.
                Counters.SummariesBeforeSwitchOn += beforeEpoch;
                candidates = candidates.Where(c => c.Pending.CreatedUtc >= epoch).ToList();
                if (candidates.Count == 0) return;
            }

            var results = new ConcurrentBag<ResponseSummaryRow>();
            var failed = new ConcurrentBag<DateTime>();
            var capped = new ConcurrentBag<DateTime>();
            var remaining = _summaryBudget - _summaryElapsed();

            _summaryTime.Start();
            try
            {
                using (var budget = _newSummaryBudget(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
                using (var throttle = new SemaphoreSlim(SummaryParallelism))
                {
                    var calls = new List<Task>();
                    foreach (var candidate in candidates)
                    {
                        await throttle.WaitAsync();
                        // The elapsed time is checked as well as the token: on .NET Framework a source created with no time
                        // left cancels later, on a timer thread, so a set started after the budget was spent would still call.
                        if (_summariesStopped || budget.IsCancellationRequested || _summaryElapsed() >= _summaryBudget ||
                            _summaryRequests >= _summaryCap)
                        {
                            throttle.Release();
                            capped.Add(candidate.Pending.CreatedUtc);
                            continue;
                        }
                        _summaryRequests++;
                        calls.Add(SummariseOneAsync(candidate.InteractionId, candidate.Pending, budget.Token, results, failed, capped)
                            .ContinueWith(_ => throttle.Release(), TaskScheduler.Default));
                    }
                    await Task.WhenAll(calls);
                }
            }
            finally
            {
                _summaryTime.Stop();
            }

            Counters.SummariesCapped += capped.Count;
            Counters.SummariesFailed += failed.Count;
            await RecordGapAsync(CaptureGapKind.Summaries, CaptureGapReason.NotAttempted, capped.ToList());
            await RecordGapAsync(CaptureGapKind.Summaries, CaptureGapReason.ModelFailed, failed.ToList());

            var rows = results.ToList();
            _storeTime.Start();
            try
            {
                for (var start = 0; start < rows.Count && !_summariesStopped; start += ConversationContentStore.SummaryBatchRows)
                {
                    var batch = rows.GetRange(start, Math.Min(ConversationContentStore.SummaryBatchRows, rows.Count - start));
                    try
                    {
                        int stored;
                        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
                            stored = await _sink.CaptureSummariesAsync(batch, timeout.Token);
                        Counters.SummariesStored += stored;
                        if (restoring) Counters.SummariesRestored += stored;
                    }
                    catch (Exception ex) when (ConversationContentStore.SqlErrorNumber(ex) == ConversationContentStore.SummariesOff)
                    {
                        _summariesStopped = true;
                        MarkIncomplete();
                        _logger.LogInformation("Copilot conversation content: response summaries were switched off during this cycle, so no more are kept.");
                    }
                    catch (Exception ex)
                    {
                        Counters.SummariesFailed += batch.Count;
                        Counters.LastFailure = ConversationContentStore.Classify(ex);
                        await RecordGapAsync(CaptureGapKind.Summaries, CaptureGapReason.StorageFailed, batch.Select(b => b.CreatedUtc).ToList());
                    }
                }
            }
            finally
            {
                _storeTime.Stop();
            }
        }

        private async Task SummariseOneAsync(long interactionId, Pending pending, CancellationToken budget,
            ConcurrentBag<ResponseSummaryRow> results, ConcurrentBag<DateTime> failed, ConcurrentBag<DateTime> capped)
        {
            try
            {
                var text = ConversationContentRendering.ToPlainText(pending.Format, ConversationContentCodec.Decompress(pending.Compressed));
                if (string.IsNullOrWhiteSpace(text))
                {
                    // Nothing to send: queued to be stored as that outcome, without calling the model.
                    Interlocked.Increment(ref Counters.NothingToSummariseCount);
                    results.Add(Row(interactionId, pending, ResponseSummaryOutcome.NothingToSummarise, null));
                    return;
                }

                var result = await _summariser.SummariseAsync(text, budget);
                if (result == null || (result.Failure != null && result.Failure != "refused"))
                {
                    if (budget.IsCancellationRequested && result?.Failure == "timeout") capped.Add(pending.CreatedUtc);
                    else
                    {
                        failed.Add(pending.CreatedUtc);
                        Counters.LastFailure = "summary-" + (result?.Failure ?? "invalid-response");
                    }
                    return;
                }
                if (result.Failure == "refused")
                {
                    Interlocked.Increment(ref Counters.RefusedCount);
                    results.Add(Row(interactionId, pending, ResponseSummaryOutcome.Refused, null));
                }
                else if (result.Summary == null)
                {
                    Interlocked.Increment(ref Counters.NothingToSummariseCount);
                    results.Add(Row(interactionId, pending, ResponseSummaryOutcome.NothingToSummarise, null));
                }
                else
                {
                    Interlocked.Increment(ref Counters.SummarisedCount);
                    results.Add(Row(interactionId, pending, ResponseSummaryOutcome.Summary, result.Summary));
                }
            }
            catch (Exception ex)
            {
                failed.Add(pending.CreatedUtc);
                Counters.LastFailure = "summary-" + (ex is OperationCanceledException ? "timeout" : "unexpected");
            }
        }

        private ResponseSummaryRow Row(long interactionId, Pending pending, ResponseSummaryOutcome outcome, string summary) =>
            new ResponseSummaryRow
            {
                InteractionId = interactionId,
                Outcome = outcome,
                Summary = summary,
                ModelDeployment = _summaryDeployment,
                CreatedUtc = pending.CreatedUtc
            };

        /// <summary>When the database records summaries as on since (null when off), or Asked false when it could not be
        /// asked. Never throws.</summary>
        private async Task<(bool Asked, DateTime? SinceUtc)> SummariesSwitchedOnSinceAsync()
        {
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                    return (true, await _sink.SummariesSwitchedOnSinceAsync(timeout.Token));
            }
            catch (Exception ex)
            {
                var reason = ConversationContentStore.Classify(ex);
                Counters.LastFailure = "summary-policy-" + reason;
                if (Interlocked.Increment(ref _summaryPolicyFailures) == 1)
                    _logger.LogWarning($"Copilot conversation content: could not confirm that response summaries are still switched on ({reason}), " +
                        "so no model is called for the responses about to be summarised, and the importer tries to record them as a capture gap. " +
                        "It asks again before summarising any more, in this chunk or a later one.");
                return (false, null);
            }
        }

        /// <summary>Records content that should have been kept but was not: a count and the dates it covers. Never throws.</summary>
        private async Task RecordGapAsync(CaptureGapKind kind, CaptureGapReason reason, IReadOnlyCollection<DateTime> created)
        {
            if (created.Count == 0) return;
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                    await _sink.RecordCaptureGapAsync(kind, reason, created.Count, created.Min(), created.Max(), timeout.Token);
            }
            catch (Exception ex)
            {
                MarkIncomplete();
                _logger.LogWarning($"Copilot conversation content: a capture gap of {created.Count} item(s) could not be recorded " +
                    $"({ConversationContentStore.Classify(ex)}), so the portal may not show that period as incomplete.");
            }
        }

        /// <summary>Content of the current chunk was let go without being kept or recorded as a gap: neither the cycle's
        /// pass nor the chunk's read records can vouch for it.</summary>
        private void MarkIncomplete()
        {
            _passIncomplete = true;
            _chunkIncomplete = true;
        }

        private void ResetChunk()
        {
            _pending.Clear();
            _tracked.Clear();
            _existing.Clear();
            Interlocked.Exchange(ref _chunkBytes, 0);
        }

        private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

        /// <summary>Stats objects by identity: two interactions can carry equal values but are never the same message.</summary>
        private sealed class ReferenceComparer : IEqualityComparer<InteractionStats>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();
            public bool Equals(InteractionStats x, InteractionStats y) => ReferenceEquals(x, y);
            public int GetHashCode(InteractionStats obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        private sealed class Pending
        {
            public DateTime CreatedUtc;
            public ConversationContentFormat Format;
            public int CharCount;
            public byte[] Compressed;
            public byte[] SearchFilter;
            public bool KeepBody;
            public bool Summarise;
        }

        /// <summary>Content held for a message, with the id the database holds the message under.</summary>
        private struct Item
        {
            public readonly long InteractionId;
            public readonly Pending Pending;
            public Item(long interactionId, Pending pending) { InteractionId = interactionId; Pending = pending; }
        }
    }

    /// <summary>What one cycle's capture did. Counts and classifications only.</summary>
    public sealed class ConversationContentCounters
    {
        public long BodiesOffered;
        public long BodiesCaptured;
        public long BodiesFailed;
        public long BytesBeforeCompression;
        public long BytesAfterCompression;
        public int SummarisedCount;
        public int NothingToSummariseCount;
        public int RefusedCount;
        public int SummariesFailed;
        public int SummariesCapped;
        public int SummariesStored;
        /// <summary>Responses collected under the cycle's summaries epoch but created before the one the database confirmed
        /// before the model calls: summaries were switched off and on again during the cycle. No model sees them.</summary>
        public int SummariesBeforeSwitchOn;
        public int ChunksEndedEarly;
        /// <summary>Bodies stored for messages read again and dropped as already saved, which the database lacked with no
        /// gap: a run stopped between saving them and storing their text, or could neither store nor record a gap.</summary>
        public long BodiesRestored;
        /// <summary>Summaries stored for responses read again and dropped as already saved, which the database lacked with
        /// no gap.</summary>
        public int SummariesRestored;
        /// <summary>People whose read records were extended or started this cycle.</summary>
        public int ReadsRecorded;
        /// <summary>People read this cycle whose read records were left alone: their chunk let content go without a gap,
        /// a kind of content stopped being kept, or the record could not be written.</summary>
        public int ReadsWithheld;
        public volatile string LastFailure;

        public int Summarised => SummarisedCount;
        public int NothingToSummarise => NothingToSummariseCount;
        public int Refused => RefusedCount;
    }
}
