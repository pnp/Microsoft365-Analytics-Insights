using Common.Entities;
using Common.Entities.Config;
using Common.Entities.Entities.Email;
using Common.Entities.UserScope;
using DataUtils;
using DataUtils.Http;
using DataUtils.Sql;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.Entity;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.ActivityAPI;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Email
{
    internal enum SentEmailPersistenceFailurePhase
    {
        None,
        PhaseA,
        PhaseB
    }

    /// <summary>
    /// Orchestrates the sent-emails import: pulls messages from an
    /// <see cref="ISentEmailSourceLoader"/>, optionally scores sentiment,
    /// and persists one <see cref="SentEmail"/> row per message with a
    /// <see cref="SentEmailRecipient"/> child per recipient.
    /// </summary>
    /// <remarks>
    /// The importer parallelises Graph load and sentiment scoring across small user chunks
    /// but writes are serialised on a single connection using multi-row <c>INSERT ... VALUES</c>
    /// statements. Email address inserts in particular must remain single-threaded because
    /// concurrent threads would each see "does not exist" and race to insert the same row,
    /// hitting the unique index on <c>email_addresses.address</c>.
    /// </remarks>
    public class SentEmailImporter : AbstractApiLoader
    {
        // Tunables - kept conservative to avoid hammering Graph throttling limits and SQL.
        private const int DefaultUserChunkSize = 25;
        private const int DefaultGraphLoadParallelism = 8;

        private readonly ISentEmailSourceLoader _sourceLoader;
        private readonly ISentEmailDeltaTokenCommitter _deltaTokenCommitter;
        private readonly ISentEmailSentimentScorer _sentimentScorer;
        private readonly IAnalyticsDbContextFactory _dbContextFactory;
        private readonly int _userChunkSize;
        private readonly int _graphLoadParallelism;
        private readonly ISentEmailMailboxSkipList _mailboxSkipList;
        private readonly int _noMailboxRetryHours;
        private readonly IUserImportScopeProvider _userScopeProvider;
        private readonly SentEmailMailboxQuarantine _mailboxQuarantine;
        private readonly SentEmailTimeLimit _timeLimit;
        private readonly SentEmailImportPosition _importPosition;

        private enum UnreadReason
        {
            NotStarted,
            ThrottledPastLimit,
            CutOff
        }

        // Mailboxes this run did not read because its time was up, by user ID. They have not failed: their checkpoints are
        // unchanged and a later cycle reads them.
        private readonly ConcurrentDictionary<int, UnreadReason> _unreadMailboxes = new ConcurrentDictionary<int, UnreadReason>();

        // UPNs discovered during this run to have no mailbox at all (Graph 404). Concurrent because the
        // Graph load phase populates it from parallel worker threads.
        private readonly ConcurrentDictionary<string, byte> _noMailboxUpns =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        // Stats collected across the whole run. All updated via Interlocked from worker threads.
        private int _mailboxesScanned;
        private int _mailboxesFailed;
        private int _mailboxesNotFound;
        private int _mailboxesSkipped;
        private int _mailboxesQuarantinedSkipped;
        private int _mailboxesNewlyQuarantined;
        private int _messagesSkippedNoSentDate;
        private int _messagesSeen;
        private int _messagesInserted;
        private int _recipientsInserted;
        private int _duplicateMessageIdsSkippedInChunk;
        private int _duplicateMessageIdsSkippedOnRetry;
        private int _deltaTokenReads;
        private int _deltaTokenWrites;
        private int _mailboxesContinuingNextCycle;
        private int _mailboxCheckpointsReset;
        private readonly ConcurrentDictionary<string, int> _mailboxFailureBuckets =
            new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        internal Func<System.Data.Common.DbConnection, string, Task> BeforeSentEmailBatchInsertAsync { get; set; }

        internal SentEmailPersistenceFailurePhase FailureInjectionPhase { get; set; }

        public SentEmailImporter(
            AnalyticsLogger logger,
            AppConfig settings,
            ISentEmailSourceLoader sourceLoader,
            ISentEmailSentimentScorer sentimentScorer,
            IAnalyticsDbContextFactory dbContextFactory = null,
            int userChunkSize = DefaultUserChunkSize,
            int graphLoadParallelism = DefaultGraphLoadParallelism,
            ISentEmailMailboxSkipList mailboxSkipList = null,
            int noMailboxRetryHours = 0,
            ISentEmailDeltaTokenCommitter deltaTokenCommitter = null,
            IUserImportScopeProvider userScopeProvider = null,
            SentEmailMailboxQuarantine mailboxQuarantine = null,
            SentEmailTimeLimit timeLimit = null,
            SentEmailImportPosition importPosition = null)
            : base(logger, settings)
        {
            _sourceLoader = sourceLoader ?? throw new ArgumentNullException(nameof(sourceLoader));
            _deltaTokenCommitter = deltaTokenCommitter ?? sourceLoader as ISentEmailDeltaTokenCommitter;
            _sentimentScorer = sentimentScorer ?? NullSentEmailSentimentScorer.Instance;
            _dbContextFactory = dbContextFactory ?? DefaultAnalyticsDbContextFactory.Instance;
            _userChunkSize = userChunkSize > 0 ? userChunkSize : DefaultUserChunkSize;
            _graphLoadParallelism = graphLoadParallelism > 0 ? graphLoadParallelism : DefaultGraphLoadParallelism;
            _mailboxSkipList = mailboxSkipList;
            _noMailboxRetryHours = noMailboxRetryHours;
            _userScopeProvider = userScopeProvider;
            _mailboxQuarantine = mailboxQuarantine;
            _timeLimit = timeLimit ?? new SentEmailTimeLimit(0);
            _importPosition = importPosition;
        }

        /// <summary>
        /// Backward-compatible constructor that wires the default Graph-backed loader and the
        /// default Azure AI Language sentiment scorer (or a no-op when not configured).
        /// </summary>
        public SentEmailImporter(
            AnalyticsLogger logger,
            AppConfig settings,
            ManualGraphCallClient httpClient,
            IDeltaTokenStore deltaTokenStore,
            DataUtils.Http.ImportAppIndentityOAuthContext appIdentity,
            ISentEmailMailboxSkipList mailboxSkipList = null)
            : this(
                logger,
                settings,
                new GraphSentEmailSourceLoader(httpClient, deltaTokenStore, appIdentity, logger),
                SentEmailSentimentScorerFactory.Create(settings, logger),
                mailboxSkipList: mailboxSkipList,
                noMailboxRetryHours: settings?.SentEmailNoMailboxRetryHours ?? 0)
        {
        }

        public async Task ImportSentEmails()
        {
            _logger.LogInformation("Starting sent emails import...");
            var swTotal = Stopwatch.StartNew();

            if (!await _sourceLoader.HasMailReadAccessAsync())
            {
                _logger.LogWarning(
                    "Skipping sent emails import: the configured identity has no Graph mail read permission. " +
                    (_sentimentScorer.IsEnabled
                        ? "Grant Mail.Read (application), which sentiment scoring needs to read message bodies, to the app registration to enable this import."
                        : "Grant Mail.ReadBasic.All (application) to the app registration to enable this import; Mail.Read is needed only for sentiment scoring."));
                return;
            }

            var users = await LoadUsersWithMailAsync();
            if (users.Count == 0)
            {
                _logger.LogWarning("No users found with email addresses to scan for sent items.");
                return;
            }

            // UserGroupsFilter: never read the mailbox of someone outside the scope. Filtered here, before the
            // mailbox skip list and the chunking, so an out-of-scope mailbox costs no Graph call and its message
            // bodies are never sent for sentiment scoring.
            var userScope = _userScopeProvider == null ? UserImportScope.Unfiltered : await _userScopeProvider.GetScopeAsync();
            if (userScope.IsFiltered)
            {
                var allUsersWithMail = users.Count;
                users = SelectUsersInScope(users, userScope);
                _logger.LogInformation($"Sent emails: {users.Count:N0} of {allUsersWithMail:N0} users with a mail address are in UserGroupsFilter; " +
                    "the other mailboxes are not read.");
                if (users.Count == 0)
                {
                    _logger.LogWarning("Sent emails: no user with a mail address is in UserGroupsFilter, so there is nothing to import.");
                    return;
                }
            }

            // Users with no Exchange mailbox (unlicensed, on-premises, inactive, or guest accounts) 404 on
            // every call, forever. Skip the ones we already know about, and re-sweep the whole directory
            // periodically so a newly-licensed user is picked up. A retry interval of 0 disables the cache.
            var skipList = _mailboxSkipList != null ? await _mailboxSkipList.LoadAsync() : MailboxSkipList.Empty();
            var fullSweepDue = ImportCadenceGate.ShouldRun(skipList.GeneratedUtc, _noMailboxRetryHours, force: false, nowUtc: DateTime.UtcNow);

            var knownNoMailbox = fullSweepDue ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : skipList.UpnSet;
            if (fullSweepDue && _mailboxSkipList != null && _noMailboxRetryHours > 0)
            {
                _logger.LogInformation(
                    $"Sent emails: re-checking every mailbox (last full sweep {skipList.GeneratedUtc?.ToString("u") ?? "never"}, " +
                    $"interval {_noMailboxRetryHours}h).");
            }

            var usersToScan = knownNoMailbox.Count == 0
                ? users
                : users.Where(u => string.IsNullOrEmpty(u.UserPrincipalName) || !knownNoMailbox.Contains(u.UserPrincipalName)).ToList();

            _mailboxesSkipped = users.Count - usersToScan.Count;
            if (_mailboxesSkipped > 0)
            {
                _logger.LogInformation(
                    $"Sent emails: skipping {_mailboxesSkipped} of {users.Count} users already known to have no mailbox. " +
                    $"They'll be re-checked after {skipList.GeneratedUtc?.AddHours(_noMailboxRetryHours):u} UTC.");
            }

            // A mailbox that could not be saved on several cycles in a row sits out its quarantine; see SentEmailMailboxQuarantine.
            if (_mailboxQuarantine != null)
            {
                await _mailboxQuarantine.LoadAsync();
                var beforeQuarantine = usersToScan.Count;
                usersToScan = usersToScan.Where(u => !_mailboxQuarantine.IsQuarantined(u.ID)).ToList();
                _mailboxesQuarantinedSkipped = beforeQuarantine - usersToScan.Count;
                if (_mailboxesQuarantinedSkipped > 0)
                {
                    _logger.LogWarning(
                        $"SentEmailQuarantine: {_mailboxesQuarantinedSkipped:N0} mailbox(es) are not read this run: their save failed {SentEmailMailboxQuarantine.QuarantineAfterConsecutiveFailures} cycles in a row. " +
                        "Their checkpoints are unchanged and each is tried again when its quarantine ends.");
                }
            }

            if (usersToScan.Count == 0)
            {
                _logger.LogInformation("No users left to scan for sent items once mailbox-less users are excluded.");
                return;
            }

            var usePosition = _timeLimit.Enabled && _importPosition != null;
            if (usePosition)
            {
                usersToScan = StartAfter(usersToScan, await _importPosition.LoadAsync());
            }

            _logger.LogInformation(
                $"Found {usersToScan.Count} users with email addresses to scan for sent items. " +
                $"Processing in chunks of {_userChunkSize} (Graph load parallelism: {_graphLoadParallelism}; " +
                $"persistence uses single-connection multi-row SQL inserts to avoid unique-index deadlocks).");

            List<Exception> failures;
            try
            {
                failures = await ProcessUserChunksAsync(usersToScan);
            }
            finally
            {
                if (_mailboxQuarantine != null)
                {
                    await _mailboxQuarantine.SaveAsync();
                }
            }
            await PersistMailboxSkipListAsync(skipList, knownNoMailbox, fullSweepDue);
            if (usePosition)
            {
                await _importPosition.SaveAsync(NextPosition(usersToScan));
            }

            swTotal.Stop();
            LogRunSummary(swTotal.Elapsed);
            LogTimeLimit(usersToScan.Count);
            CommitFailures.Rethrow(failures, "sent-email mailbox chunks");
        }

        /// <summary>The mailboxes in the order to read them: the users after the one the last run got to, then the others.</summary>
        private List<Common.Entities.User> StartAfter(List<Common.Entities.User> users, int afterUserId)
        {
            if (afterUserId <= 0) return users;

            var notReachedLastTime = users.Where(u => u.ID > afterUserId).ToList();
            _logger.LogInformation(
                $"Sent emails: an earlier run stopped at its time limit, so this one carries on after user ID {afterUserId}: " +
                $"{notReachedLastTime.Count} mailbox(es) from there, then the other {users.Count - notReachedLastTime.Count} from the start of the list.");
            return notReachedLastTime.Concat(users.Where(u => u.ID <= afterUserId)).ToList();
        }

        /// <summary>
        /// The user after whom the next run starts: the one before the first mailbox still to be read, or 0 when there is none.
        /// A mailbox whose read had to be cut off is passed over until its turn comes round again, and so is one that Graph
        /// throttled at the very start, so no single mailbox can hold every run at the same place.
        /// </summary>
        private int NextPosition(List<Common.Entities.User> scanned)
        {
            var firstToRead = scanned.FindIndex(u => _unreadMailboxes.TryGetValue(u.ID, out var reason) && reason != UnreadReason.CutOff);
            return firstToRead < 0 ? 0 : scanned[Math.Max(firstToRead, 1) - 1].ID;
        }

        private async Task<List<Exception>> ProcessUserChunksAsync(List<Common.Entities.User> usersToScan)
        {
            var failures = new List<Exception>();
            var chunkCount = (usersToScan.Count + _userChunkSize - 1) / _userChunkSize;
            _timeLimit.Start();
            for (int i = 0; i < usersToScan.Count; i += _userChunkSize)
            {
                if (_timeLimit.Reached)
                {
                    foreach (var user in usersToScan.Skip(i))
                        _unreadMailboxes[user.ID] = UnreadReason.NotStarted;
                    break;
                }

                // GetRange instead of Skip().Take() - Skip() on a List walks past every
                // prior element, so chunking N users in slices of K costs O(N^2/K). At
                // 200k users with K=25 that's ~800M wasted iterations just for slicing.
                var chunk = usersToScan.GetRange(i, Math.Min(_userChunkSize, usersToScan.Count - i));

                try
                {
                    await ProcessUserChunkAsync(chunk, (i / _userChunkSize) + 1, chunkCount);
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                    _logger.LogError(ex,
                        "Sent emails: a chunk completed with failures. Successful mailboxes keep their committed rows and checkpoints; " +
                        "failed mailboxes retain their previous checkpoints for retry. Continuing with the next chunk.");
                }
            }

            return failures;
        }

        /// <summary>
        /// Writes back the no-mailbox negative cache. A full sweep replaces the set outright (so users who
        /// have since been licensed drop out of it); an incremental run only adds newly-discovered entries
        /// and keeps the original sweep timestamp, so the next full sweep still happens on schedule.
        /// A full sweep that runs out of time needs nothing more: the users it did not reach are no longer in the set, so
        /// each is checked when a following cycle gets to it.
        /// </summary>
        private async Task PersistMailboxSkipListAsync(MailboxSkipList previous, HashSet<string> skippedThisRun, bool fullSweepDue)
        {
            if (_mailboxSkipList == null || _noMailboxRetryHours <= 0)
                return;

            var updated = BuildUpdatedSkipList(previous, _noMailboxUpns.Keys, skippedThisRun, fullSweepDue, DateTime.UtcNow);
            await _mailboxSkipList.SaveAsync(updated);
        }

        /// <summary>
        /// Pure decision logic for the no-mailbox negative cache, factored out so it can be unit tested
        /// without storage or a database (mirrors <see cref="ImportCadenceGate"/>).
        /// </summary>
        /// <param name="previous">The skip list as loaded at the start of the run.</param>
        /// <param name="discoveredNoMailbox">UPNs that returned a Graph 404 during this run.</param>
        /// <param name="skippedThisRun">UPNs that weren't checked because they were already in the list.</param>
        /// <param name="fullSweepDue">True when every user was checked, so the set can be rebuilt outright.</param>
        internal static MailboxSkipList BuildUpdatedSkipList(
            MailboxSkipList previous,
            IEnumerable<string> discoveredNoMailbox,
            HashSet<string> skippedThisRun,
            bool fullSweepDue,
            DateTime nowUtc)
        {
            var updated = new HashSet<string>(discoveredNoMailbox ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

            if (!fullSweepDue && skippedThisRun != null)
            {
                // Incremental run: the users we skipped weren't re-checked, so carry them forward.
                updated.UnionWith(skippedThisRun);
            }

            return new MailboxSkipList
            {
                // Only a full sweep moves the timestamp - otherwise an incremental run every 10 minutes
                // would keep pushing the next sweep out and users would never get re-checked.
                GeneratedUtc = fullSweepDue ? nowUtc : previous?.GeneratedUtc ?? nowUtc,
                Upns = updated.ToList(),
            };
        }

        /// <summary>
        /// Per-user processing path retained for unit tests and ad-hoc callers. Internally this
        /// just dispatches the user as a one-element chunk so the same parallel pipeline runs.
        /// </summary>
        internal Task ImportSentEmailsForUser(Common.Entities.User user)
        {
            return ProcessUserChunkAsync(new List<Common.Entities.User> { user });
        }

        internal async Task ImportSentEmailsForUsersForTest(List<Common.Entities.User> users)
        {
            CommitFailures.Rethrow(await ProcessUserChunksAsync(users), "sent-email mailbox chunks");
        }

        // For test-only access to the HTML stripper - kept on this class for backwards compatibility.
        internal static string StripHtml(string html) => AzureLanguageSentEmailSentimentScorer.StripHtml(html);

        #region Chunk pipeline

        /// <summary>
        /// Run the full pipeline for a chunk of users:
        ///   1. Parallel Graph load (per-user, throttled).
        ///   2. Single-threaded bulk address lookup-table reconciliation (avoids unique-index races).
        ///   3. Single-threaded bulk existing-key check across the chunk.
        ///   4. Parallel sentiment scoring (no DB writes).
        ///   5. Single-connection two-phase multi-row INSERTs of SentEmail and SentEmailRecipient rows.
        /// </summary>
        private async Task ProcessUserChunkAsync(List<Common.Entities.User> users, int chunkNumber = 0, int chunkCount = 0)
        {
            var stats = new ChunkStats { Users = users.Count };
            var total = Stopwatch.StartNew();
            try
            {
                await ProcessUserChunkCoreAsync(users, stats);
            }
            catch
            {
                stats.Aborted = true;
                throw;
            }
            finally
            {
                stats.TotalMs = total.ElapsedMilliseconds;
                LogChunk(stats, chunkNumber, chunkCount);
            }
        }

        private async Task ProcessUserChunkCoreAsync(List<Common.Entities.User> users, ChunkStats stats)
        {
            // ---- 1. Parallel Graph load -------------------------------------------------
            var swPhase = Stopwatch.StartNew();
            var loaded = await LoadChunkInParallelAsync(users);
            swPhase.Stop();
            stats.Loaded = loaded.Count;
            stats.LoadMs = swPhase.ElapsedMilliseconds;
            if (loaded.Count == 0)
                return;

            // Build candidates for the whole chunk and collect distinct addresses.
            loaded = loaded.OrderBy(l => l.User.ID).ToList();
            var perUser = new List<UserChunkResult>(loaded.Count);
            var allDistinctAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in loaded)
            {
                if (entry.Messages.Count == 0)
                    continue;

                Interlocked.Add(ref _messagesSeen, entry.Messages.Count);

                var candidates = BuildCandidates(entry.Messages, out var distinctAddresses, out var skippedNoSentDate);
                stats.SkippedNoSentDate += skippedNoSentDate;
                Interlocked.Add(ref _messagesSkippedNoSentDate, skippedNoSentDate);
                if (candidates.Count == 0)
                    continue;

                foreach (var addr in distinctAddresses)
                    allDistinctAddresses.Add(addr);

                perUser.Add(new UserChunkResult
                {
                    User = entry.User,
                    Candidates = candidates
                });
            }

            if (perUser.Count == 0)
            {
                await PersistMailboxesAsync(loaded, perUser, null, null, stats);
                return;
            }

            stats.Candidates = perUser.Sum(u => u.Candidates.Count);

            // ---- 2. Bulk address resolution (single-threaded) --------------------------
            // Doing this on one connection avoids races: parallel inserts of the same
            // address would each see "doesn't exist" and then collide on the unique index.
            swPhase.Restart();
            Dictionary<string, int> addressIds;
            using (var db = _dbContextFactory.Create())
            {
                db.Configuration.AutoDetectChangesEnabled = false;
                db.Configuration.ValidateOnSaveEnabled = false;
                addressIds = await BulkResolveAddressIdsAsync(db, allDistinctAddresses);
            }
            swPhase.Stop();
            stats.AddressMs = swPhase.ElapsedMilliseconds;

            // ---- 3. Bulk existing-key check across the chunk ---------------------------
            swPhase.Restart();
            var allKeys = perUser
                .SelectMany(u => u.Candidates.Select(c => c.GraphMessageId))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            Dictionary<string, ExistingEmailState> existingByKey;
            using (var db = _dbContextFactory.Create())
            {
                db.Configuration.AutoDetectChangesEnabled = false;
                existingByKey = await FindExistingEmailStateAsync(db, allKeys);
            }
            swPhase.Stop();
            stats.ExistingKeyMs = swPhase.ElapsedMilliseconds;

            // Filter each user's candidate list to the genuinely-new ones.
            foreach (var u in perUser)
            {
                u.ToInsert = u.Candidates
                    .Where(c => !existingByKey.ContainsKey(c.GraphMessageId))
                    .ToList();

                u.OrphanRecipientRepairs = u.Candidates
                    .Where(c => existingByKey.TryGetValue(c.GraphMessageId, out var existing)
                        && existing.UserId == u.User.ID && !existing.HasRecipients)
                    .Select(c => new ExistingRecipientRepair
                    {
                        SentEmailId = existingByKey[c.GraphMessageId].SentEmailId,
                        Candidate = c
                    })
                    .ToList();
            }

            // ---- 4. Sentiment scoring (parallel-safe; no DB writes) --------------------
            swPhase.Restart();
            var sentimentByMessageId = await ScoreSentimentAcrossChunkAsync(perUser);
            swPhase.Stop();
            stats.ScoreMs = swPhase.ElapsedMilliseconds;

            // ---- 5. Single-connection persistence of SentEmail + recipient rows -------
            // (serial multi-row INSERTs on one connection to avoid unique-index races)
            await PersistMailboxesAsync(loaded, perUser, addressIds, sentimentByMessageId, stats);
        }

        /// <summary>
        /// One line per chunk of mailboxes - not several per mailbox - so a 200,000-mailbox cycle is thousands of lines, not
        /// millions: how many mailboxes were read, saved, failed or quarantined, how many messages and recipient rows went in,
        /// and how long each phase took. A mailbox that fails is logged on its own, by user id, where it fails.
        /// </summary>
        private void LogChunk(ChunkStats stats, int chunkNumber, int chunkCount)
        {
            var degraded = stats.Aborted || stats.MailboxesFailed > 0 || stats.SkippedNoSentDate > 0;
            var message = $"SentEmailChunk: chunk={chunkNumber}/{chunkCount}; mailboxes={stats.Users}; loaded={stats.Loaded}; committed={stats.MailboxesCommitted}; " +
                $"failed={stats.MailboxesFailed}; quarantined={stats.MailboxesQuarantined}; messages={stats.Candidates}; inserted={stats.MessagesInserted}; " +
                $"recipients={stats.RecipientsInserted}; skippedNoSentDate={stats.SkippedNoSentDate}; aborted={stats.Aborted}; " +
                $"loadMs={stats.LoadMs}; addressMs={stats.AddressMs}; existingMs={stats.ExistingKeyMs}; scoreMs={stats.ScoreMs}; persistMs={stats.PersistMs}; " +
                $"checkpointMs={stats.CheckpointMs}; totalMs={stats.TotalMs}.";
            if (degraded)
            {
                _logger.LogWarning(message);
            }
            else
            {
                _logger.LogInformation(message);
            }
        }

        private sealed class ChunkStats
        {
            public int Users, Loaded, Candidates, MailboxesCommitted, MailboxesFailed, MailboxesQuarantined, MessagesInserted, RecipientsInserted, SkippedNoSentDate;
            public bool Aborted;
            public long LoadMs, AddressMs, ExistingKeyMs, ScoreMs, PersistMs, CheckpointMs, TotalMs;
        }

        private async Task PersistMailboxesAsync(List<LoadedUser> loaded, List<UserChunkResult> perUser,
            Dictionary<string, int> addressIds, Dictionary<string, double?> sentimentByMessageId, ChunkStats stats)
        {
            var workByUserId = perUser.ToDictionary(u => u.User.ID);
            var savedMessages = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var repairedParents = new HashSet<int>();
            var failures = new List<MailboxFailure>();
            var saved = new List<LoadedUser>(loaded.Count);

            // Each mailbox's parents and recipients are committed to SQL on their own. Checkpoints are written afterwards, for the
            // mailboxes that saved, in one batch.
            var swPersist = Stopwatch.StartNew();
            foreach (var mailbox in loaded)
            {
                try
                {
                    if (workByUserId.TryGetValue(mailbox.User.ID, out var work))
                    {
                        work.ToInsert = work.ToInsert.Where(candidate =>
                        {
                            if (!savedMessages.TryGetValue(candidate.GraphMessageId, out var firstUserId))
                                return true;
                            Interlocked.Increment(ref _duplicateMessageIdsSkippedInChunk);
                            _logger.LogWarning(
                                $"Sent emails: duplicate graph_message_id found within one user chunk for user IDs " +
                                $"{firstUserId} and {work.User.ID}; keeping the first row (user ID {firstUserId}) " +
                                $"and skipping user ID {work.User.ID}.");
                            return false;
                        }).ToList();
                        work.OrphanRecipientRepairs = work.OrphanRecipientRepairs
                            .Where(repair => !repairedParents.Contains(repair.SentEmailId)).ToList();

                        // Keep the chunk-wide lookups and Graph concurrency, but commit one mailbox's parents and
                        // recipients together. A later mailbox cannot roll this one back or withhold its checkpoint.
                        var persisted = await PersistChunkAsync(new List<UserChunkResult> { work }, addressIds, sentimentByMessageId);
                        stats.MessagesInserted += persisted.Parents;
                        stats.RecipientsInserted += persisted.Recipients;
                        foreach (var candidate in work.ToInsert)
                            savedMessages[candidate.GraphMessageId] = work.User.ID;
                        foreach (var repair in work.OrphanRecipientRepairs)
                            repairedParents.Add(repair.SentEmailId);
                    }
                    else
                    {
                        Interlocked.Increment(ref _mailboxesScanned);
                    }
                    saved.Add(mailbox);
                }
                catch (Exception ex)
                {
                    failures.Add(new MailboxFailure(mailbox, ex));
                }
            }
            stats.PersistMs = swPersist.ElapsedMilliseconds;

            var swCheckpoints = Stopwatch.StartNew();
            failures.AddRange(await CommitCheckpointsAsync(saved));
            stats.CheckpointMs = swCheckpoints.ElapsedMilliseconds;

            foreach (var failure in failures)
            {
                RecordMailboxFailure(failure.Failure);
                _logger.LogError(failure.Failure,
                    $"Sent emails: persistence or checkpoint failed for user ID {failure.Mailbox.User.ID} " +
                    $"({FailureClassification.Describe(failure.Failure)}); its previous checkpoint is retained for replay. Continuing with the other mailboxes.");
            }

            var failedIds = new HashSet<int>(failures.Select(f => f.Mailbox.User.ID));
            var committed = loaded.Where(l => !failedIds.Contains(l.User.ID)).ToList();
            stats.MailboxesCommitted = committed.Count;
            stats.MailboxesFailed = failures.Count;
            if (_mailboxQuarantine != null)
            {
                foreach (var mailbox in committed)
                    _mailboxQuarantine.RecordSuccess(mailbox.User.ID);
            }

            CommitFailures.Rethrow(ApplyQuarantine(failures, committed.Count, stats), "sent-email mailbox commits");
        }

        /// <summary>
        /// Counts each failed mailbox towards its quarantine, and returns the failures that still fail the run. A mailbox that has now
        /// failed <see cref="SentEmailMailboxQuarantine.QuarantineAfterConsecutiveFailures"/> cycles in a row is quarantined with an
        /// Error instead and no longer fails the section, so one mailbox that can never be saved stops failing the
        /// import on every cycle. When every mailbox in a chunk of at least two failed, that is the database or storage failing, not
        /// the mailboxes, so nothing is counted against any of them.
        /// </summary>
        private List<Exception> ApplyQuarantine(List<MailboxFailure> failures, int succeeded, ChunkStats stats)
        {
            if (_mailboxQuarantine == null || (failures.Count >= 2 && succeeded == 0))
                return failures.Select(f => f.Failure).ToList();

            var stillFailing = new List<Exception>();
            foreach (var failure in failures)
            {
                var decision = _mailboxQuarantine.RecordFailure(failure.Mailbox.User.ID, failure.Failure);
                if (!decision.Quarantined)
                {
                    stillFailing.Add(failure.Failure);
                    continue;
                }

                stats.MailboxesQuarantined++;
                Interlocked.Increment(ref _mailboxesNewlyQuarantined);
                _logger.LogError(
                    "SentEmailMailboxQuarantined: userId={UserId}; consecutiveFailures={Failures}; failure={Failure}; sqlError={SqlError}; " +
                    "retryAfterUtc={RetryAfter:u}. The mailbox is not read until then and its checkpoint is unchanged; the import carries on for every other mailbox.",
                    failure.Mailbox.User.ID, decision.ConsecutiveFailures, FailureClassification.Describe(failure.Failure),
                    FailureClassification.SqlErrorNumber(failure.Failure)?.ToString() ?? "none", decision.UntilUtc);
            }

            return stillFailing;
        }

        private sealed class MailboxFailure
        {
            public MailboxFailure(LoadedUser mailbox, Exception failure)
            {
                Mailbox = mailbox;
                Failure = failure;
            }

            public LoadedUser Mailbox { get; }

            public Exception Failure { get; }
        }

        private async Task<List<LoadedUser>> LoadChunkInParallelAsync(List<Common.Entities.User> users)
        {
            var includeBody = _sentimentScorer.IsEnabled;
            var loaded = new ConcurrentBag<LoadedUser>();

            using (var sem = new SemaphoreSlim(_graphLoadParallelism))
            {
                var tasks = users.Select(async user =>
                {
                    await sem.WaitAsync();
                    try
                    {
                        if (_timeLimit.Reached)
                        {
                            _unreadMailboxes[user.ID] = UnreadReason.NotStarted;
                            return;
                        }

                        var load = await _sourceLoader.LoadSentEmailsForUserAsync(user, includeBody);
                        Interlocked.Add(ref _deltaTokenReads, load.DeltaTokenReads);
                        Interlocked.Add(ref _deltaTokenWrites, load.DeltaTokenWrites);
                        if (!string.IsNullOrEmpty(load.NextPageLink))
                            Interlocked.Increment(ref _mailboxesContinuingNextCycle);
                        if (load.CheckpointWasReset)
                            Interlocked.Increment(ref _mailboxCheckpointsReset);
                        loaded.Add(new LoadedUser
                        {
                            User = user,
                            Messages = load.Messages ?? Array.Empty<GraphSentMessage>(),
                            NextDeltaToken = load.NextDeltaToken,
                            NextPageLink = load.NextPageLink
                        });
                    }
                    catch (GraphResourceNotFoundException ex)
                    {
                        // The mailbox genuinely doesn't exist - the user is unlicensed, on-premises,
                        // inactive, or an external/guest account. Permanent, so record it and stop
                        // re-checking every cycle. Not an error: nothing is wrong and nothing is lost.
                        Interlocked.Increment(ref _mailboxesNotFound);
                        if (!string.IsNullOrEmpty(user.UserPrincipalName))
                            _noMailboxUpns[user.UserPrincipalName] = 0;

                        _logger.LogDebug(
                            $"User ID {user.ID} has no mailbox ({ex.GraphErrorCode ?? "unknown"}); " +
                            "skipping and adding to the no-mailbox list.");
                    }
                    catch (HttpCallTimeLimitException ex) when (ex.WasWaitingToRetry)
                    {
                        _timeLimit.StopForThrottling();
                        _unreadMailboxes[user.ID] = UnreadReason.ThrottledPastLimit;
                    }
                    catch (HttpCallTimeLimitException)
                    {
                        _unreadMailboxes[user.ID] = UnreadReason.CutOff;
                        _logger.LogInformation(
                            $"Sent emails: the mailbox of user ID {user.ID} was still being read {SentEmailTimeLimit.InFlightGrace.TotalMinutes:0} minutes after the time limit, " +
                            "so the read was abandoned. Its checkpoint is unchanged and it is read again when its turn comes round.");
                    }
                    catch (GraphHttpException ex)
                    {
                        RecordMailboxFailure(ex);
                        _logger.LogWarning(
                            $"Could not access sent items for user ID {user.ID} ({FailureClassification.Describe(ex)}): {ex.Message}");
                    }
                    catch (System.Net.Http.HttpRequestException ex)
                    {
                        RecordMailboxFailure(ex);
                        _logger.LogWarning(
                            $"Could not access sent items for user ID {user.ID} ({FailureClassification.Describe(ex)}): {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        RecordMailboxFailure(ex);
                        _logger.LogError(ex,
                            $"Error loading sent emails for user ID {user.ID} ({FailureClassification.Describe(ex)}): {ex.Message}");
                    }
                    finally
                    {
                        sem.Release();
                    }
                }).ToList();

                await Task.WhenAll(tasks);
            }

            return loaded.ToList();
        }

        private void RecordMailboxFailure(Exception ex)
        {
            Interlocked.Increment(ref _mailboxesFailed);
            _mailboxFailureBuckets.AddOrUpdate(BuildMailboxFailureBucket(ex), 1, (_, count) => count + 1);
        }

        private async Task<Dictionary<string, double?>> ScoreSentimentAcrossChunkAsync(List<UserChunkResult> perUser)
        {
            if (!_sentimentScorer.IsEnabled)
                return null;

            // Deduplicate messages across the whole chunk: a message is identified by GraphSentMessage.Id.
            var uniqueMessagesWithBody = perUser
                .SelectMany(u => u.ToInsert.Select(c => c.Message))
                .Where(m => !string.IsNullOrEmpty(m.Body?.Content))
                .GroupBy(m => m.Id)
                .Select(g => g.First())
                .ToList();

            if (uniqueMessagesWithBody.Count == 0)
                return null;

            return await _sentimentScorer.ScoreAsync(uniqueMessagesWithBody);
        }

        /// <summary>
        /// Persist all <see cref="SentEmail"/> rows for the chunk in two deterministic phases on
        /// a single connection, using multi-row <c>INSERT ... VALUES (...), (...), ...</c> SQL so
        /// each round-trip writes hundreds of rows instead of one. EF6's normal SaveChanges path
        /// issues one INSERT per row, which is fine for small workloads but ~200 rows/sec for
        /// many thousands of rows. Multi-row inserts get us closer to 5-10k rows/sec on the same
        /// connection.
        ///
        /// Phase A also returns the generated <c>id</c> for each row via <c>OUTPUT INSERTED.id</c>
        /// keyed on the unique <c>graph_message_id</c>, so phase B can set
        /// <c>SentEmailRecipient.SentEmailID</c> without an extra round-trip per row.
        /// </summary>
        private async Task<(int Parents, int Recipients)> PersistChunkAsync(
            List<UserChunkResult> perUser,
            Dictionary<string, int> addressIds,
            Dictionary<string, double?> sentimentByMessageId)
        {
            // SQL Server allows up to 2100 parameters per command. Parents have 6 params/row, so
            // 300 rows = 1800 params (safe margin). Recipients have 2 params/row, so 1000 rows
            // = 2000 params.
            const int parentBatchSize = 300;
            const int recipientBatchSize = 1000;

            // Flatten work to a single ordered list so we can batch and report progress.
            // Keep the first row seen for a Graph message ID: the order is the chunk's
            // deterministic user/id order, and SQL Server's unique index is case-insensitive too.
            var work = new List<(Common.Entities.User User, Candidate Candidate, SentEmail Row)>();
            var workByGraphMessageId = new Dictionary<string, (Common.Entities.User User, Candidate Candidate, SentEmail Row)>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var u in perUser)
            {
                if (u.ToInsert.Count == 0)
                {
                    Interlocked.Increment(ref _mailboxesScanned);
                    continue;
                }

                foreach (var c in u.ToInsert)
                {
                    var row = BuildSentEmailRow(u.User, c, addressIds, sentimentByMessageId);
                    var item = (u.User, c, row);
                    if (workByGraphMessageId.TryGetValue(c.GraphMessageId, out var existing))
                    {
                        Interlocked.Increment(ref _duplicateMessageIdsSkippedInChunk);
                        _logger.LogWarning(
                            $"Sent emails: duplicate graph_message_id found within one user chunk for user IDs " +
                            $"{existing.User.ID} and {u.User.ID}; keeping the first row (user ID {existing.User.ID}) " +
                            $"and skipping user ID {u.User.ID}.");
                        continue;
                    }

                    workByGraphMessageId.Add(c.GraphMessageId, item);
                    work.Add(item);
                }
                Interlocked.Increment(ref _mailboxesScanned);
            }

            if (work.Count == 0 && perUser.All(u => u.OrphanRecipientRepairs.Count == 0))
                return (0, 0);

            (int Parents, int Recipients) persisted = (0, 0);
            using (var db = _dbContextFactory.Create())
            {
                var conn = db.Database.Connection;
                if (conn.State != System.Data.ConnectionState.Open)
                {
                    // Not conn.OpenAsync(): opening EF's connection directly bypasses its Entra token
                    // interceptor, so an Entra-only Azure SQL install could never save a chunk (#609).
                    await AzureSqlTokenAuth.OpenAsync(conn);
                }

                using (var transaction = conn.BeginTransaction())
                {
                    try
                    {
                        // ---- Phase A: SentEmail parents ----------------------------------------
                        var swA = Stopwatch.StartNew();
                        int parentsSaved = 0;
                        for (int i = 0; i < work.Count; i += parentBatchSize)
                        {
                            int take = Math.Min(parentBatchSize, work.Count - i);
                            try
                            {
                                if (FailureInjectionPhase == SentEmailPersistenceFailurePhase.PhaseA)
                                    throw new InvalidOperationException("Injected sent-email phase A failure.");

                                if (BeforeSentEmailBatchInsertAsync != null)
                                    await BeforeSentEmailBatchInsertAsync(conn, work[i].Row.GraphMessageId);

                                parentsSaved += await BulkInsertSentEmailsAsync(conn, work, i, take, transaction);
                            }
                            catch (Exception ex)
                            {
                                if (!IsUniqueConstraintViolation(ex))
                                {
                                    _logger.LogError(ex,
                                        $"  [persist] phase A failed at batch starting {i} (size {take}): {ex.GetBaseException().Message}");
                                    throw;
                                }

                                _logger.LogWarning(
                                    $"  [persist] phase A hit a duplicate key at batch starting {i} (size {take}); " +
                                    "retrying that batch row by row and skipping duplicates.");
                                parentsSaved += await RetrySentEmailBatchRowByRowAsync(conn, work, i, take, transaction);
                            }
                        }
                        swA.Stop();

                        // ---- Phase B: SentEmailRecipient rows ----------------------------------
                        var swB = Stopwatch.StartNew();
                        int recipientsSaved = 0;

                        // Flatten recipient pairs (sentEmailId, recipientAddressId).
                        var repairRecipientCount = perUser.Sum(u => u.OrphanRecipientRepairs.Sum(r => r.Candidate.RecipientAddresses.Count));
                        var recipientPairs = new List<(int SentEmailId, int RecipientAddressId)>(
                            work.Sum(w => w.Candidate.RecipientAddresses.Count) + repairRecipientCount);
                        var recipientPairSet = new HashSet<(int SentEmailId, int RecipientAddressId)>();
                        foreach (var w in work)
                        {
                            if (w.Row.ID == 0)
                                continue;

                            foreach (var addr in w.Candidate.RecipientAddresses)
                            {
                                if (!addressIds.TryGetValue(addr, out var addrId))
                                    continue;
                                AddDistinctRecipientPair(recipientPairs, recipientPairSet, w.Row.ID, addrId);
                            }
                        }
                        foreach (var u in perUser)
                        {
                            foreach (var repair in u.OrphanRecipientRepairs)
                            {
                                foreach (var addr in repair.Candidate.RecipientAddresses)
                                {
                                    if (!addressIds.TryGetValue(addr, out var addrId))
                                        continue;
                                    AddDistinctRecipientPair(recipientPairs, recipientPairSet, repair.SentEmailId, addrId);
                                }
                            }
                        }

                        int totalRecipients = recipientPairs.Count;
                        for (int i = 0; i < recipientPairs.Count; i += recipientBatchSize)
                        {
                            int take = Math.Min(recipientBatchSize, recipientPairs.Count - i);
                            try
                            {
                                if (FailureInjectionPhase == SentEmailPersistenceFailurePhase.PhaseB)
                                    throw new InvalidOperationException("Injected sent-email phase B failure.");

                                await BulkInsertSentEmailRecipientsAsync(conn, recipientPairs, i, take, transaction);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex,
                                    $"  [persist] phase B failed at batch starting {i} (size {take}): {ex.GetBaseException().Message}");
                                throw;
                            }

                            recipientsSaved += take;
                        }
                        swB.Stop();

                        transaction.Commit();
                        Interlocked.Add(ref _messagesInserted, parentsSaved);
                        Interlocked.Add(ref _recipientsInserted, recipientsSaved);
                        persisted = (parentsSaved, recipientsSaved);
                    }
                    catch
                    {
                        transaction.Rollback();
                        throw;
                    }
                }
            }

            return persisted;
        }

        internal static bool AddDistinctRecipientPair(
            List<(int SentEmailId, int RecipientAddressId)> pairs,
            HashSet<(int SentEmailId, int RecipientAddressId)> seen,
            int sentEmailId,
            int recipientAddressId)
        {
            if (!seen.Add((sentEmailId, recipientAddressId)))
                return false;

            pairs.Add((sentEmailId, recipientAddressId));
            return true;
        }

        /// <summary>
        /// Multi-row insert of <see cref="SentEmail"/> rows. Uses
        /// <c>OUTPUT INSERTED.id, INSERTED.graph_message_id</c> to map the generated identity
        /// back onto each in-memory row in a single round-trip.
        /// </summary>
        private async Task<int> RetrySentEmailBatchRowByRowAsync(
            DbConnection conn,
            List<(Common.Entities.User User, Candidate Candidate, SentEmail Row)> work,
            int offset,
            int count,
            DbTransaction transaction = null)
        {
            int inserted = 0;
            for (int j = 0; j < count; j++)
            {
                var item = work[offset + j];
                try
                {
                    inserted += await BulkInsertSentEmailsAsync(conn, work, offset + j, 1, transaction);
                }
                catch (Exception ex)
                {
                    if (!IsUniqueConstraintViolation(ex))
                        throw;

                    item.Row.ID = 0;
                    Interlocked.Increment(ref _duplicateMessageIdsSkippedOnRetry);
                    _logger.LogWarning(
                        $"  [persist] phase A skipped a duplicate sent-email row for user ID {item.User.ID} " +
                        "after row-by-row retry.");
                }
            }

            return inserted;
        }

        private static async Task<int> BulkInsertSentEmailsAsync(
            DbConnection conn,
            List<(Common.Entities.User User, Candidate Candidate, SentEmail Row)> work,
            int offset,
            int count,
            DbTransaction transaction = null)
        {
            using (var cmd = conn.CreateCommand())
            {
                if (transaction != null)
                    cmd.Transaction = transaction;
                cmd.CommandTimeout = 0;
                cmd.CommandText = BuildSentEmailsInsertSql(count);

                int p = 0;
                for (int j = 0; j < count; j++)
                {
                    var row = work[offset + j].Row;
                    AddParam(cmd, "@p" + p++, (object)row.Subject ?? DBNull.Value);
                    AddParam(cmd, "@p" + p++, row.SentDate);
                    AddParam(cmd, "@p" + p++, row.GraphMessageId);
                    AddParam(cmd, "@p" + p++,
                        row.CognitiveScore.HasValue ? (object)row.CognitiveScore.Value : DBNull.Value);
                    AddParam(cmd, "@p" + p++, row.FromAddressID);
                    AddParam(cmd, "@p" + p++, row.UserID);
                }

                // Map the OUTPUT clause back onto each row by GraphMessageId.
                var idsByKey = new Dictionary<string, int>(count, StringComparer.OrdinalIgnoreCase);
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        int id = reader.GetInt32(0);
                        string key = reader.GetString(1);
                        idsByKey[key] = id;
                    }
                }

                for (int j = 0; j < count; j++)
                {
                    var row = work[offset + j].Row;
                    if (idsByKey.TryGetValue(row.GraphMessageId, out var id))
                        row.ID = id;
                }

                return idsByKey.Count;
            }
        }

        private static bool IsUniqueConstraintViolation(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (HasSqlErrorNumber(current, 2601) || HasSqlErrorNumber(current, 2627))
                    return true;
            }

            return false;
        }

        private static bool HasSqlErrorNumber(Exception ex, int expected)
        {
            if (ex == null)
                return false;

            var numberProperty = ex.GetType().GetProperty("Number");
            if (numberProperty != null && numberProperty.PropertyType == typeof(int))
            {
                if ((int)numberProperty.GetValue(ex) == expected)
                    return true;
            }

            var errorsProperty = ex.GetType().GetProperty("Errors");
            var errors = errorsProperty?.GetValue(ex) as System.Collections.IEnumerable;
            if (errors == null)
                return false;

            foreach (var error in errors)
            {
                var errorNumberProperty = error.GetType().GetProperty("Number");
                if (errorNumberProperty != null
                    && errorNumberProperty.PropertyType == typeof(int)
                    && (int)errorNumberProperty.GetValue(error) == expected)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Multi-row insert of <see cref="SentEmailRecipient"/> rows with explicit FKs.
        /// </summary>
        private static async Task BulkInsertSentEmailRecipientsAsync(
            DbConnection conn,
            List<(int SentEmailId, int RecipientAddressId)> pairs,
            int offset,
            int count,
            DbTransaction transaction = null)
        {
            using (var cmd = conn.CreateCommand())
            {
                if (transaction != null)
                    cmd.Transaction = transaction;
                cmd.CommandTimeout = 0;
                cmd.CommandText = BuildSentEmailRecipientsInsertSql(count);

                int p = 0;
                for (int j = 0; j < count; j++)
                {
                    AddParam(cmd, "@p" + p++, pairs[offset + j].SentEmailId);
                    AddParam(cmd, "@p" + p++, pairs[offset + j].RecipientAddressId);
                }

                await cmd.ExecuteNonQueryAsync();
            }
        }
        /// <summary>
        /// Build the parameterised multi-row INSERT SQL for <c>sent_emails</c>. Pure function so
        /// it is unit-testable in isolation.
        /// </summary>
        internal static string BuildSentEmailsInsertSql(int count)
        {
            if (count <= 0)
                throw new ArgumentOutOfRangeException(nameof(count), "count must be > 0");

            var sb = new StringBuilder(count * 60 + 256);
            sb.Append(
                "INSERT INTO sent_emails " +
                "(subject, sent_date, graph_message_id, cognitive_score, from_address_id, user_id) " +
                "OUTPUT INSERTED.id, INSERTED.graph_message_id VALUES ");

            int p = 0;
            for (int j = 0; j < count; j++)
            {
                if (j > 0) sb.Append(',');
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "(@p{0},@p{1},@p{2},@p{3},@p{4},@p{5})",
                    p, p + 1, p + 2, p + 3, p + 4, p + 5);
                p += 6;
            }
            return sb.ToString();
        }

        /// <summary>
        /// Build the parameterised multi-row INSERT SQL for <c>sent_email_recipients</c>. Pure
        /// function so it is unit-testable in isolation.
        /// </summary>
        internal static string BuildSentEmailRecipientsInsertSql(int count)
        {
            if (count <= 0)
                throw new ArgumentOutOfRangeException(nameof(count), "count must be > 0");

            var sb = new StringBuilder(count * 24 + 128);
            sb.Append("INSERT INTO sent_email_recipients (sent_email_id, recipient_address_id) VALUES ");

            int p = 0;
            for (int j = 0; j < count; j++)
            {
                if (j > 0) sb.Append(',');
                sb.AppendFormat(CultureInfo.InvariantCulture, "(@p{0},@p{1})", p, p + 1);
                p += 2;
            }
            return sb.ToString();
        }

        private static void AddParam(System.Data.Common.DbCommand cmd, string name, object value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        #endregion

        #region Private helpers

        private async Task<List<Common.Entities.User>> LoadUsersWithMailAsync()
        {
            using (var db = _dbContextFactory.Create())
            {
                return await UsersWithAMailbox(db.users)
                    .OrderBy(u => u.ID)
                    .ToListAsync();
            }
        }

        /// <summary>
        /// The users whose mailbox the import reads: everyone with a mail address, whether or not their account can sign in.
        /// </summary>
        /// <remarks>
        /// <c>account_enabled</c> is deliberately not a condition. An Exchange shared mailbox's account is disabled by design, and so
        /// is a leaver's whose mailbox is kept, yet mail is still sent from both. A mailbox that no longer exists (a deleted account,
        /// or one without an Exchange licence) is kept out by the no-mailbox skip list instead: its Graph 404 is recorded, and it is
        /// only asked for again on the next full sweep, every <see cref="AppConfig.SentEmailNoMailboxRetryHours"/>.
        /// UserGroupsFilter and the mailbox quarantine are applied on top of this.
        /// </remarks>
        internal static IQueryable<Common.Entities.User> UsersWithAMailbox(IQueryable<Common.Entities.User> users)
            => users.Where(u => u.Mail != null && u.Mail != "");

        /// <summary>
        /// The users whose mailbox may be read: matched on UPN, mail address or Entra object id, so a user whose UPN
        /// was renamed since they were imported is still recognised by their object id.
        /// </summary>
        internal static List<Common.Entities.User> SelectUsersInScope(List<Common.Entities.User> users, UserImportScope userScope)
        {
            if (userScope == null || !userScope.IsFiltered)
            {
                return users;
            }
            return users.Where(u => userScope.IsAnyInScope(u.UserPrincipalName, u.Mail, u.AzureAdId)).ToList();
        }

        private void LogRunSummary(TimeSpan elapsed)
        {
            var failureSummary = FormatMailboxFailureSummary(_mailboxesFailed, _mailboxFailureBuckets);

            _logger.LogInformation(
                $"Finished sent emails import in {elapsed:hh\\:mm\\:ss}. " +
                $"Mailboxes scanned: {_mailboxesScanned} (failed: {failureSummary}, " +
                $"no mailbox: {_mailboxesNotFound}, skipped as already known to have no mailbox: {_mailboxesSkipped}). " +
                $"Messages seen: {_messagesSeen}. Messages inserted: {_messagesInserted} " +
                $"(duplicates skipped in chunk: {_duplicateMessageIdsSkippedInChunk}, " +
                $"duplicates skipped on retry: {_duplicateMessageIdsSkippedOnRetry}) " +
                $"(recipient rows: {_recipientsInserted}). " +
                $"Delta tokens read: {_deltaTokenReads}, written: {_deltaTokenWrites}. " +
                $"Mailboxes continuing a long read next cycle: {_mailboxesContinuingNextCycle}; " +
                $"rejected sync checkpoints discarded and re-read from the start: {_mailboxCheckpointsReset}; " +
                $"mailboxes not read (quarantined): {_mailboxesQuarantinedSkipped}, newly quarantined: {_mailboxesNewlyQuarantined}; " +
                $"messages skipped for want of a usable sent date: {_messagesSkippedNoSentDate}.");
        }

        private void LogTimeLimit(int toRead)
        {
            if (_unreadMailboxes.IsEmpty) return;

            var remaining = _unreadMailboxes.Count;
            var reason = _timeLimit.StoppedByThrottling ? "throttledPastLimit" : "limitReached";
            _logger.LogInformation(
                $"SentEmailTimeLimit: read={toRead - remaining}; remaining={remaining}; toRead={toRead}; limitMinutes={_timeLimit.Minutes}; reason={reason}. " +
                "The sent-email import stopped because of its time limit (SentEmailMaxMinutesPerCycle). This is not an error: everything read is saved, and the next cycle carries on with the mailboxes that remain.");
        }

        internal static string FormatMailboxFailureSummary(
            int totalFailures,
            IEnumerable<KeyValuePair<string, int>> failureBuckets,
            int maxBuckets = 5)
        {
            if (totalFailures <= 0)
                return "0";

            var buckets = (failureBuckets ?? Enumerable.Empty<KeyValuePair<string, int>>())
                .Where(kv => kv.Value > 0)
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (buckets.Count == 0)
                return totalFailures.ToString(CultureInfo.InvariantCulture);

            var shown = buckets
                .Take(maxBuckets)
                .Select(kv => $"{kv.Key} x{kv.Value.ToString(CultureInfo.InvariantCulture)}")
                .ToList();

            var remainingBuckets = buckets.Count - shown.Count;
            if (remainingBuckets > 0)
            {
                shown.Add($"{remainingBuckets.ToString(CultureInfo.InvariantCulture)} more");
            }

            return $"{totalFailures.ToString(CultureInfo.InvariantCulture)} ({string.Join(", ", shown)})";
        }

        private static string BuildMailboxFailureBucket(Exception ex)
        {
            if (ex is GraphHttpException graphEx)
            {
                var code = string.IsNullOrWhiteSpace(graphEx.GraphErrorCode)
                    ? graphEx.StatusCode.ToString()
                    : graphEx.GraphErrorCode;
                return $"{(int)graphEx.StatusCode} {code}";
            }

            return ex?.GetType().Name ?? "UnknownException";
        }

        internal static List<Candidate> BuildCandidates(
            IReadOnlyList<GraphSentMessage> messages,
            out HashSet<string> distinctAddresses)
            => BuildCandidates(messages, out distinctAddresses, out _);

        /// <summary>
        /// <see cref="SentEmail.SentDate"/> is a SQL <c>datetime</c>, which starts in 1753. A message with no usable
        /// <c>sentDateTime</c> used to be stored as <see cref="DateTime.MinValue"/>, which overflows it and failed that mailbox's
        /// save on every cycle, for good. The date isn't invented and no other date stands in for it: the read asks for
        /// <c>sentDateTime</c> only, and widening the <c>$select</c> of a stored delta token's query is not safe. So the message is
        /// skipped and counted - the caller reports the count once per chunk.
        /// </summary>
        internal static bool HasStorableSentDate(DateTime? sentDateTime)
            => sentDateTime.HasValue
               && sentDateTime.Value >= System.Data.SqlTypes.SqlDateTime.MinValue.Value
               && sentDateTime.Value <= System.Data.SqlTypes.SqlDateTime.MaxValue.Value;

        internal static List<Candidate> BuildCandidates(
            IReadOnlyList<GraphSentMessage> messages,
            out HashSet<string> distinctAddresses,
            out int skippedNoSentDate)
        {
            var candidates = new List<Candidate>(messages.Count);
            var seenMessageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            distinctAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            skippedNoSentDate = 0;

            foreach (var msg in messages)
            {
                if (string.IsNullOrEmpty(msg.Id))
                    continue;

                var fromAddr = msg.From?.EmailAddress?.Address;
                if (string.IsNullOrEmpty(fromAddr))
                    continue;

                var toRecipients = msg.ToRecipients;
                if (toRecipients == null || toRecipients.Count == 0)
                    continue;

                if (!HasStorableSentDate(msg.SentDateTime))
                {
                    skippedNoSentDate++;
                    continue;
                }

                // Deduplicate the recipient list per message (the same mailbox may appear
                // multiple times in a Graph payload).
                var recipientAddresses = new List<string>(toRecipients.Count);
                var recipientSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var recipient in toRecipients)
                {
                    var toAddr = recipient?.EmailAddress?.Address;
                    if (string.IsNullOrEmpty(toAddr))
                        continue;

                    toAddr = toAddr.ToLowerInvariant();
                    if (recipientSet.Add(toAddr))
                    {
                        recipientAddresses.Add(toAddr);
                        distinctAddresses.Add(toAddr);
                    }
                }

                if (recipientAddresses.Count == 0)
                    continue;

                // Skip the same Graph message ID showing up twice within the same load.
                if (!seenMessageIds.Add(msg.Id))
                    continue;

                fromAddr = fromAddr.ToLowerInvariant();
                distinctAddresses.Add(fromAddr);

                candidates.Add(new Candidate
                {
                    Message = msg,
                    FromAddress = fromAddr,
                    RecipientAddresses = recipientAddresses,
                    GraphMessageId = msg.Id
                });
            }

            return candidates;
        }

        /// <summary>
        /// Writes the checkpoints of the mailboxes whose messages are saved, and returns the mailboxes whose checkpoint could not be
        /// written. A committer that can batch (<see cref="ISentEmailBatchCheckpointCommitter"/>) writes the whole chunk's in one
        /// storage round trip instead of one write per mailbox - ~10 ms each at 200,000 mailboxes is over half an hour a cycle. If the
        /// batch fails, each mailbox is committed on its own, so one mailbox's failure never withholds another's checkpoint.
        /// </summary>
        private async Task<List<MailboxFailure>> CommitCheckpointsAsync(List<LoadedUser> saved)
        {
            var failures = new List<MailboxFailure>();
            if (_deltaTokenCommitter == null || saved.Count == 0)
                return failures;

            var continuationCommitter = _deltaTokenCommitter as ISentEmailSyncContinuationCommitter;
            var toCommit = saved.Where(l => !string.IsNullOrEmpty(l.NextDeltaToken)
                || (!string.IsNullOrEmpty(l.NextPageLink) && continuationCommitter != null)).ToList();
            if (toCommit.Count == 0)
                return failures;

            if (_deltaTokenCommitter is ISentEmailBatchCheckpointCommitter batchCommitter)
            {
                try
                {
                    await batchCommitter.CommitCheckpointsAsync(
                        toCommit.Select(l => new SentEmailCheckpoint(l.User, l.NextDeltaToken, l.NextPageLink)).ToList());
                    Interlocked.Add(ref _deltaTokenWrites, toCommit.Count);
                    return failures;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        "SentEmailCheckpointBatchFailed: mailboxes={Mailboxes}; failure={Failure}. Committing them one at a time.",
                        toCommit.Count, FailureClassification.Describe(ex));
                }
            }

            foreach (var mailbox in toCommit)
            {
                try
                {
                    if (!string.IsNullOrEmpty(mailbox.NextDeltaToken))
                    {
                        await _deltaTokenCommitter.CommitDeltaTokenAsync(mailbox.User, mailbox.NextDeltaToken);
                    }
                    else
                    {
                        // The read stopped at its per-cycle bound and this chunk has now saved what it read, so the next
                        // cycle can continue after it rather than from the start of the round.
                        await continuationCommitter.CommitContinuationAsync(mailbox.User, mailbox.NextPageLink);
                    }
                    Interlocked.Increment(ref _deltaTokenWrites);
                }
                catch (Exception ex)
                {
                    failures.Add(new MailboxFailure(mailbox, ex));
                }
            }

            return failures;
        }

        private static async Task<Dictionary<string, ExistingEmailState>> FindExistingEmailStateAsync(
            AnalyticsEntitiesContext db, List<string> allKeys)
        {
            var existingByKey = new Dictionary<string, ExistingEmailState>(StringComparer.OrdinalIgnoreCase);
            if (allKeys.Count == 0)
                return existingByKey;

            foreach (var batch in Chunk(allKeys, 1000))
            {
                var hits = await db.SentEmails
                    .Where(s => batch.Contains(s.GraphMessageId))
                    .Select(s => new
                    {
                        s.ID,
                        s.UserID,
                        s.GraphMessageId,
                        HasRecipients = s.Recipients.Any()
                    })
                    .ToListAsync();

                foreach (var h in hits)
                {
                    existingByKey[h.GraphMessageId] = new ExistingEmailState
                    {
                        SentEmailId = h.ID,
                        UserId = h.UserID,
                        HasRecipients = h.HasRecipients
                    };
                }
            }

            return existingByKey;
        }

        /// <summary>
        /// Resolve all distinct addresses to <c>email_addresses.ID</c> in bulk: query existing
        /// rows in IN-clause batches, then insert any missing rows in a single SaveChanges.
        /// Must run on a single thread/context because parallel insert of the same address
        /// would race the unique index on <c>address</c>.
        /// </summary>
        private static async Task<Dictionary<string, int>> BulkResolveAddressIdsAsync(
            AnalyticsEntitiesContext db, HashSet<string> distinctAddresses)
        {
            var addressIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (distinctAddresses.Count == 0)
                return addressIds;

            var pending = new List<string>(distinctAddresses);

            // 1) Look up the addresses we already have, in IN-clause-friendly chunks.
            foreach (var batch in Chunk(pending, 1000))
            {
                var hits = await db.EmailAddresses
                    .Where(e => batch.Contains(e.Address))
                    .Select(e => new { e.ID, e.Address })
                    .ToListAsync();

                foreach (var h in hits)
                    addressIds[h.Address] = h.ID;
            }

            // 2) Insert the missing ones in a single SaveChanges per chunk.
            var missing = pending.Where(a => !addressIds.ContainsKey(a)).ToList();
            if (missing.Count == 0)
                return addressIds;

            foreach (var batch in Chunk(missing, 1000))
            {
                var newEntities = batch.Select(a => new EmailAddress { Address = a }).ToList();
                db.EmailAddresses.AddRange(newEntities);

                try
                {
                    await db.SaveChangesAsync();
                }
                catch (System.Data.Entity.Infrastructure.DbUpdateException)
                {
                    // Another importer instance / process inserted some of these in parallel.
                    // Detach the failed batch and re-query to populate the dictionary with whichever
                    // IDs the database now holds.
                    foreach (var e in newEntities)
                        db.Entry(e).State = EntityState.Detached;

                    var reread = await db.EmailAddresses
                        .Where(e => batch.Contains(e.Address))
                        .Select(e => new { e.ID, e.Address })
                        .ToListAsync();

                    foreach (var h in reread)
                        addressIds[h.Address] = h.ID;

                    // SaveChanges is all-or-nothing, so one address SQL refused also rolled back every other
                    // new address in the batch - and a message whose sender is left unresolved fails its whole
                    // chunk. Because delta tokens now advance only once a chunk saves (#629), a refusal that
                    // repeats (an address SQL's collation equates with a stored one, e.g. by trailing blanks,
                    // or one longer than the column) would fail that chunk, and every chunk and Graph section
                    // after it, on every cycle. So insert the remainder one at a time, and map an address SQL
                    // considers equal to a stored one onto that row.
                    await ResolveRemainingAddressesOneByOneAsync(db, batch, addressIds);
                    continue;
                }

                foreach (var e in newEntities)
                    addressIds[e.Address] = e.ID;
            }

            return addressIds;
        }

        /// <summary>
        /// Slow path for <see cref="BulkResolveAddressIdsAsync"/> after a batch insert failed: resolves each
        /// still-missing address on its own, so one address the database refuses cannot leave the others
        /// unresolved.
        /// </summary>
        /// <remarks>
        /// Only the two refusals that are permanent are tolerated. A duplicate (SQL 2601/2627) is an address SQL
        /// already holds under its own comparison, so it maps onto that row. A value too long for the column
        /// (8152/2628) can never be stored, so it stays unresolved and recipient pairs skip it, as they always
        /// have. Anything else - a timeout, a deadlock, a dropped connection - may well succeed next cycle, so it
        /// propagates and fails the chunk: that keeps the chunk's delta tokens uncommitted (#629) instead of
        /// saving the message without this recipient and never reading it again.
        /// </remarks>
        private static async Task ResolveRemainingAddressesOneByOneAsync(
            AnalyticsEntitiesContext db, List<string> batch, Dictionary<string, int> addressIds)
        {
            foreach (var address in batch)
            {
                if (addressIds.ContainsKey(address))
                    continue;

                var entity = new EmailAddress { Address = address };
                db.EmailAddresses.Add(entity);
                try
                {
                    await db.SaveChangesAsync();
                    addressIds[address] = entity.ID;
                    continue;
                }
                catch (System.Data.Entity.Infrastructure.DbUpdateException ex)
                {
                    db.Entry(entity).State = EntityState.Detached;

                    if (IsValueTooLongForColumn(ex))
                        continue;

                    if (!IsUniqueConstraintViolation(ex))
                        throw;
                }

                // Compared in SQL, so its collation decides - the same comparison the unique index made when it
                // refused the insert.
                var storedId = await db.EmailAddresses
                    .Where(e => e.Address == address)
                    .Select(e => (int?)e.ID)
                    .FirstOrDefaultAsync();
                if (storedId.HasValue)
                    addressIds[address] = storedId.Value;
            }
        }

        /// <summary>SQL 8152 ("String or binary data would be truncated") or its SQL 2019+ form, 2628.</summary>
        private static bool IsValueTooLongForColumn(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (HasSqlErrorNumber(current, 8152) || HasSqlErrorNumber(current, 2628))
                    return true;
            }

            return false;
        }

        internal static SentEmail BuildSentEmailRow(
            Common.Entities.User user,
            Candidate c,
            Dictionary<string, int> addressIds,
            Dictionary<string, double?> sentimentByMessageId)
        {
            var msg = c.Message;
            var row = new SentEmail
            {
                GraphMessageId = c.GraphMessageId,
                Subject = msg.Subject?.Length > 1000 ? msg.Subject.Substring(0, 1000) : msg.Subject,
                SentDate = msg.SentDateTime.Value,
                FromAddressID = addressIds[c.FromAddress],
                UserID = user.ID
            };

            // Recipients are persisted in a separate phase via explicit FKs - see PersistUserAsync.
            // Do not populate row.Recipients here: with AutoDetectChangesEnabled = false EF6 will
            // not fix up the child FK reliably and parallel writers can deadlock on the unique
            // index over (sent_email_id, recipient_address_id).

            if (sentimentByMessageId != null
                && sentimentByMessageId.TryGetValue(msg.Id, out var score))
            {
                row.CognitiveScore = score;
            }

            return row;
        }

        private static IEnumerable<List<T>> Chunk<T>(List<T> source, int size)
        {
            for (int i = 0; i < source.Count; i += size)
                yield return source.GetRange(i, Math.Min(size, source.Count - i));
        }

        private sealed class LoadedUser
        {
            public Common.Entities.User User;
            public IReadOnlyList<GraphSentMessage> Messages;
            public string NextDeltaToken;
            public string NextPageLink;
        }

        private sealed class UserChunkResult
        {
            public Common.Entities.User User;
            public List<Candidate> Candidates;
            public List<Candidate> ToInsert = new List<Candidate>();
            public List<ExistingRecipientRepair> OrphanRecipientRepairs = new List<ExistingRecipientRepair>();
        }

        private sealed class ExistingEmailState
        {
            public int SentEmailId;
            public int UserId;
            public bool HasRecipients;
        }

        private sealed class ExistingRecipientRepair
        {
            public int SentEmailId;
            public Candidate Candidate;
        }

        internal sealed class Candidate
        {
            public GraphSentMessage Message;
            public string FromAddress;
            public List<string> RecipientAddresses;
            public string GraphMessageId;
        }

        #endregion
    }
}
