using Common.Entities;
using Common.Entities.ActivityReports;
using Common.Entities.State;
using DataUtils;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Entities.Serialisation.UsageReports;
using WebJob.Office365ActivityImporter.Engine.Graph.UsageReports.Rules;

namespace WebJob.Office365ActivityImporter.Engine.Graph.UsageReports
{
    /// <summary>
    /// Generic Graph report loader. Recursively loads and saves any Graph activity report.
    /// </summary>
    /// <typeparam name="TReportDbType">Type of EF table</typeparam>
    /// <typeparam name="TUserActivityUserDetail">Type of report page</typeparam>
    public abstract class AbstractDailyActivityLoader<TReportDbType, TUserActivityUserDetail, TLookupType, CACHETYPE> : ActivityReportLoader
        where TReportDbType : AbstractUsageActivityLog, new()
        where TUserActivityUserDetail : AbstractActivityRecord<TLookupType>
        where TLookupType : AbstractEFEntity
        where CACHETYPE : DBLookupCache<TLookupType>
    {
        protected readonly ManualGraphCallClient _client;
        internal AbstractDailyActivityLoader(ManualGraphCallClient client, ILogger logger) : base(logger)
        {
            _client = client;
            SaveInstrumentation = AnalyticsUsageReportSaveInstrumentation.ForLogger(logger);
        }

        public abstract DbSet<TReportDbType> GetTable(AnalyticsEntitiesContext context);

        public Dictionary<DateTime, List<TUserActivityUserDetail>> LoadedReportPages { get; set; } = new Dictionary<DateTime, List<TUserActivityUserDetail>>();

        /// <summary>
        /// When <see cref="PopulateLoadedReportPagesFromGraph"/> asked Graph for each date in
        /// <see cref="LoadedReportPages"/>, so <see cref="SaveLoadedReportsToSql"/> judges coverage settlement at
        /// the request, as the import does. A page seeded without a request is judged at the save.
        /// </summary>
        private readonly Dictionary<DateTime, DateTime> _loadedReportPageRequestedUtc = new Dictionary<DateTime, DateTime>();

        /// <summary>
        /// How many usage-log rows to persist per EF SaveChanges (and per existence query). Kept small enough
        /// that EF6 never builds millions of insert/update command trees in a single call (which
        /// OutOfMemoryExceptions at large-tenant scale) and that the per-batch IN clause stays well under SQL
        /// Server's parameter limit. Settable so tests can exercise the batch boundary cheaply.
        /// </summary>
        public int SaveBatchSize { get; set; } = 1000;

        /// <summary>
        /// How many distinct lookup values (UPNs) the save resolves per SQL query before its row loop (#705). Capped
        /// at <see cref="DBLookupCache{T}.MaxKeysPerIdBatch"/>, which keeps each query far under SQL Server's
        /// 2,100-parameter limit. Settable so tests can exercise the batch boundary cheaply.
        /// </summary>
        public int LookupBatchSize { get; set; } = DBLookupCache<TLookupType>.MaxKeysPerIdBatch;

        /// <summary>
        /// Recent-day window (in days) during which Graph usage data can still change and therefore must be
        /// re-imported every run. Graph usage reports have a ~2-3 day latency and are stable once finalized, so
        /// a date can leave the refresh window only if a successful run fully read it at or beyond this age.
        /// </summary>
        public int RefreshableRecentDays { get; set; } = 3;

        /// <summary>
        /// Number of rows actually inserted/updated in SQL by the last <see cref="SaveLoadedReportsToSql"/> or
        /// <see cref="LoadAndSaveEachDateAsync"/> call.
        /// Unchanged rows are dirty-checked and skipped, so this is 0 when nothing changed. Exposed for tests and
        /// diagnostics.
        /// </summary>
        public int LastSaveDbWriteCount { get; private set; }

        private static int ClampDaysBack(int daysBackMax) => UsageReportRefreshPolicy.ClampDaysBack(daysBackMax);

        /// <summary>
        /// Storage-shape questions and columnstore maintenance. Injectable so the index-aware branch and the
        /// maintenance trigger can be exercised without SQL Server (#375); defaults to the SQL adapter over
        /// whichever context the caller passes in.
        /// </summary>
        public IUsageReportStorageInspector StorageInspector { get; set; }

        private IUsageReportStorageInspector InspectorFor(AnalyticsEntitiesContext db)
            => StorageInspector ?? new SqlUsageReportStorageInspector(db);

        /// <summary>
        /// Reads and writes for this report's table. Injectable so the whole finalized-date scan and the
        /// entire save loop - the upsert, the scope/lookup filters, the dirty check, the batch boundary -
        /// can be exercised without SQL Server (#375); defaults to the EF adapter over whichever context
        /// the caller passes in.
        /// </summary>
        public IUsageReportStore<TReportDbType> ReportStore { get; set; }

        // Note the `??`: when a store is injected, the right-hand side is never evaluated, so GetTable(db)
        // is not called and a null context is never dereferenced.
        private IUsageReportStore<TReportDbType> StoreFor(AnalyticsEntitiesContext db)
            => ReportStore ?? new SqlUsageReportStore<TReportDbType>(db, GetTable(db));

        /// <summary>
        /// Source of "now" for the import window and the finalized-date scan. Defaults to
        /// <see cref="SystemClock"/>, i.e. <c>DateTime.UtcNow</c>, so behaviour is unchanged; injectable
        /// (#368/#375) so a test asserting exact window bounds cannot disagree with the loader's own clock
        /// read when the two straddle UTC midnight.
        /// </summary>
        public IClock Clock { get; set; } = SystemClock.Instance;

        public UsageReportCoverageStore CoverageStore { get; set; }
        public string CoverageSource { get; set; }
        public bool CoverageWholeTenant { get; set; }
        internal DailyReportWindow PreviousWindow { get; set; }
        internal DailyReportWindow SavedWindow { get; private set; }
        // For the phase's wipe check only. False means every date was accounted for and retained no rows
        // (including rows deliberately filtered out); null means the report could not explain an empty SQL table.
        internal bool? LastRunHadRetainedRows { get; private set; }

        /// <summary>
        /// Opt-in, privacy-safe stage diagnostics for the daily usage-report save path. The default is a
        /// no-op unless <c>AI_USAGE_REPORT_SAVE_DIAGNOSTICS</c> is enabled and the logger can emit App
        /// Insights events, so the hot path keeps the pre-existing cost when diagnostics are disabled.
        /// </summary>
        public IUsageReportSaveInstrumentation SaveInstrumentation { get; set; }

        /// <summary>
        /// Dates within the look-back whose SQL facts match a finalized download: retained rows, or a known
        /// empty day with no rows. The importer supplies the exact mature dates of the previous successful run.
        /// The timestamp alone only sets an upper bound; a save can cross midnight after Graph answered.
        ///
        /// The window rule itself is <see cref="UsageReportRefreshPolicy"/>, which takes the instant as a
        /// parameter and so can be asserted without a database (#375).
        /// </summary>
        public async Task<HashSet<DateTime>> GetFinalizedStoredDatesToSkipAsync(
            AnalyticsEntitiesContext db,
            int daysBackMax,
            DateTime? lastSuccessfulImport)
        {
            var window = UsageReportRefreshPolicy.ResolveSkipWindow(
                daysBackMax, lastSuccessfulImport, RefreshableRecentDays, Clock.UtcNow);

            if (!window.CanSkipAnyDate)
            {
                // Existing rows could be from an interrupted import. Until a full usage-report
                // phase completes, no stored date is proven complete enough to skip safely.
                return new HashSet<DateTime>();
            }

            var candidates = UsageReportRefreshPolicy.EnumerateSkipCandidates(window)
                .Where(day => PreviousWindow == null || PreviousWindow.HasRows.ContainsKey(day)).ToList();
            if (candidates.Count == 0) return new HashSet<DateTime>();

            var store = StoreFor(db);
            var storedDates = new HashSet<DateTime>();
            if (await HasLeadingDateIndexAsync(db))
            {
                // The window contains at most 25 finalized dates. DISTINCT over an indexed range
                // still scans every user's row for every date (millions of rows at 200k users);
                // bounded existence seeks touch one index entry per candidate date instead.
                foreach (var date in candidates)
                {
                    if (await store.HasAnyRowForDateAsync(date))
                    {
                        storedDates.Add(date);
                    }
                }
            }
            else
            {
                // No date-leading index: a single range scan, not one scan per candidate.
                var scanned = await store.GetStoredDatesInRangeAsync(candidates[0], candidates[candidates.Count - 1].AddDays(1));
                storedDates.UnionWith(scanned.Select(date => date.Date));
            }
            return await KeepCoverageVerifiedAsync(candidates, storedDates);
        }

        /// <summary>
        /// Stored rows are not a coverage outcome (#899): a finalized day with no durable outcome (imported before
        /// the ledger existed), still marked in progress, or marked empty despite the stored rows is downloaded
        /// again. Days with a consistent final outcome - including the never-certifiable
        /// incomplete and scopeUnverified - stay skipped, so a filtered tenant keeps #375's skip window.
        /// Bounded by the skip window (at most 25 point reads). Without durable state the skip set is unchanged.
        /// </summary>
        private async Task<HashSet<DateTime>> KeepCoverageVerifiedAsync(List<DateTime> candidates, HashSet<DateTime> storedDates)
        {
            // SQL absence after a nonempty import is not a known empty day, nor may retained facts be
            // explained by an empty report. Never let either mismatch survive a database reset or restore.
            // A caller with only the legacy timestamp can check stored rows, never a rowless day.
            candidates.RemoveAll(day => (PreviousWindow?.HasRows[day] ?? true) != storedDates.Contains(day));
            if (CoverageStore == null || !CoverageStore.IsDurable)
                return new HashSet<DateTime>(candidates);

            var skip = new HashSet<DateTime>();
            var checkedDates = 0;
            try
            {
                foreach (var date in candidates)
                {
                    if (!await CoverageStore.NeedsReimportAsync(CoverageSource, date, CoverageWholeTenant, storedDates.Contains(date)))
                        skip.Add(date);
                    checkedDates++;
                }
            }
            catch (Exception ex)
            {
                Telemetry.LogWarning($"{GetType().Name}: could not read usage-report coverage outcomes ({ex.GetType().Name}); " +
                    "among the unread dates, only those with stored rows are skipped; their coverage is not certified.");
                // Keep outcomes already checked. For unread dates only retain the existing rows fallback;
                // a missing fact cannot be called successfully empty without a matching ledger outcome.
                skip.UnionWith(candidates.Skip(checkedDates).Where(storedDates.Contains));
                return skip;
            }

            var reimport = candidates.Count - skip.Count;
            if (reimport > 0)
            {
                Telemetry.LogInformation($"{GetType().Name}: re-downloading {reimport:N0} date(s) with no matching final coverage outcome.");
            }
            return skip;
        }

        internal Task<bool> HasLeadingDateIndexAsync(AnalyticsEntitiesContext db)
            => InspectorFor(db).HasLeadingDateIndexAsync(UsageReportTableName.Resolve(typeof(TReportDbType)));

        /// <summary>
        /// Compacts this report table's columnstore delta rowgroups, if it has a columnstore index. Skipped
        /// entirely for an entity that declares no table. See <see cref="SqlUsageReportStorageInspector"/>
        /// for why plain REORGANIZE, and why it runs outside a transaction.
        /// </summary>
        internal Task CompactColumnstoreAsync(AnalyticsEntitiesContext db)
        {
            var qualifiedTableName = UsageReportTableName.TryResolve(typeof(TReportDbType));
            if (qualifiedTableName == null)
            {
                return Task.CompletedTask;
            }

            return InspectorFor(db).CompactColumnstoreAsync(qualifiedTableName);
        }

        public async Task PopulateLoadedReportPagesFromGraph(int daysBackMax, ISet<DateTime> datesToSkip = null)
        {
            daysBackMax = ClampDaysBack(daysBackMax);

            LoadedReportPages.Clear();
            _loadedReportPageRequestedUtc.Clear();
            _unfinishedDownloads.Clear();
            var sawIdentifiableRow = false;
            var nowUtc = Clock.UtcNow;

            for (int daysBackIdx = 0; daysBackIdx < daysBackMax; daysBackIdx++)
            {
                var date = DateToLoad(nowUtc, daysBackIdx, datesToSkip);
                if (date == null)
                {
                    continue;
                }
                var dt = date.Value;

                var requestedUtc = Clock.UtcNow;
                var dayReports = await LoadReportPageForDateFromGraph(dt);

                if (LoadedReportPages.ContainsKey(dt))
                {
                    Telemetry.LogWarning($"Duplicate date {dt.ToString("dd-MM-yyyy")}");
                }
                else
                {
                    Telemetry.LogInformation($"Finished loading {this.GetType().Name} for date {dt.ToString("dd-MM-yyyy")}");
                    LoadedReportPages.Add(dt, dayReports);
                    _loadedReportPageRequestedUtc[dt] = requestedUtc;
                }

                // A tenant that conceals identities conceals every row of every date. Once a whole date has come back
                // concealed, and no earlier date carried a real identity, the save will refuse the report anyway
                // (ConcealedUsageReportException) - so stop rather than page through the rest of the window for rows
                // that cannot be used. A date with any real identity disables this for the rest of the download.
                if (!sawIdentifiableRow && dayReports != null)
                {
                    CountIdentities(dayReports, out var concealedRows, out var identifiableRows);
                    if (identifiableRows > 0)
                    {
                        sawIdentifiableRow = true;
                    }
                    else if (concealedRows > 0)
                    {
                        Telemetry.LogWarning($"{this.GetType().Name}: every identity Graph returned for {dt.ToString("dd-MM-yyyy")} is concealed (hashed), " +
                            "so the report cannot be imported; not downloading its remaining dates.");
                        break;
                    }
                }
            }
        }

        // Concealment is decided once per distinct identity value: the same user appears on every date of the window,
        // and the user rule parses the value as an e-mail address.
        private readonly Dictionary<string, bool> _concealedByLookupValue = new Dictionary<string, bool>(StringComparer.Ordinal);

        private bool IsConcealed(TUserActivityUserDetail row)
        {
            var value = row.LookupFieldValue;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            if (!_concealedByLookupValue.TryGetValue(value, out var concealed))
            {
                concealed = row.IsLookupIdentityConcealed;
                _concealedByLookupValue[value] = concealed;
            }
            return concealed;
        }

        private void CountIdentities(IEnumerable<TUserActivityUserDetail> rows, out int concealedRows, out int identifiableRows)
        {
            concealedRows = 0;
            identifiableRows = 0;
            foreach (var row in rows)
            {
                if (row == null || string.IsNullOrWhiteSpace(row.LookupFieldValue))
                {
                    continue;
                }

                if (IsConcealed(row))
                {
                    concealedRows++;
                }
                else
                {
                    identifiableRows++;
                }
            }
        }

        /// <summary>
        /// Fetch one day's report from Graph (all pages, with throttle retries). Virtual so tests can supply canned
        /// data with no HTTP, and so the date-skipping in <see cref="PopulateLoadedReportPagesFromGraph"/> can be
        /// verified without hitting Graph.
        /// </summary>
        /// <remarks>
        /// Uses STRICT paging. These reports have exactly the problem issue #285 described for the Copilot
        /// reports: a 403 from a missing <c>Reports.Read.All</c> grant, or a 5xx mid-paging, used to return
        /// the pages gathered so far without throwing - so a failed day was recorded as a successfully
        /// loaded EMPTY day, and the whole activity-report phase then stamped itself as complete for 24
        /// hours. A broken import looked healthy and idle.
        ///
        /// Throwing restores the contract the phase is already written around: see
        /// <c>GraphImporter.GetAndSaveActivityReportsMultiThreaded</c>, which deletes the "last imported"
        /// timestamp BEFORE loading and only re-saves it after every daily loader has completed, precisely so
        /// that "if this phase fails after a partial save, the next cycle must re-import". The exception
        /// propagates out of the <c>Task.WhenAll</c>, the timestamp is never re-saved, and the phase is
        /// retried next cycle with the real HTTP status recorded in Application Insights.
        ///
        /// A genuinely empty day requires direct HTTP 200 responses with explicit JSON value arrays,
        /// no rows across all pages, and a valid end to paging. Certification still waits for settlement.
        ///
        /// A 404 is still lenient, as it always was: the pager returns the rows gathered so far. Those rows are saved,
        /// but the coverage ledger certifies neither "complete" with later pages missing nor "empty" from
        /// a first-page 404. A missing continuation also withholds this report's and the phase's success stamps.
        /// </remarks>
        protected virtual Task<List<TUserActivityUserDetail>> LoadReportPageForDateFromGraph(DateTime date)
        {
            var requestUrl = FormattableString.Invariant($"{ReportGraphURL}(date={date:yyyy-MM-dd})?$format=application/json");
            return _client.LoadDailyReportPagesAsync<TUserActivityUserDetail>(requestUrl, Telemetry,
                (ex, page) => RecordUnfinishedDownload(date, page, ex));
        }

        /// <summary>
        /// Dates whose download ended before Graph's last page in the current download. Strict paging throws for every
        /// failure except a 404, which ends the download with the rows gathered so far; <see cref="SaveDateAsync"/> then
        /// saves those rows but leaves the day uncertified (see <see cref="UsageReportCoverageStore.RecordUnfinishedDownloadAsync"/>).
        /// </summary>
        private readonly Dictionary<DateTime, int> _unfinishedDownloads = new Dictionary<DateTime, int>();

        private void RecordUnfinishedDownload(DateTime date, int page, Exception reason)
        {
            _unfinishedDownloads[date.Date] = page;
            Telemetry.LogWarning($"{GetType().Name}: Graph ended the download of {date.ToString("yyyy-MM-dd")} on page {page} " +
                $"({reason?.GetType().Name ?? "unknown"}). The day is not final and will be requested again.");
        }

        internal void ThrowIfContinuationMissing()
        {
            foreach (var failure in _unfinishedDownloads)
                if (failure.Value > 1)
                    throw new InvalidOperationException($"{GetType().Name}: Graph returned HTTP 404 for continuation page {failure.Value} " +
                        $"of {failure.Key:yyyy-MM-dd}. The report is incomplete; received rows are retained");
        }

        /// <summary>
        /// Save to SQL. Needs a shared ConcurrentLookupDbIdsCache if running in parallel with other imports.
        /// </summary>
        /// <remarks>
        /// Saves every date <see cref="PopulateLoadedReportPagesFromGraph"/> downloaded. The import itself uses
        /// <see cref="LoadAndSaveEachDateAsync"/>, which saves each date as it is downloaded and holds no more than one.
        /// </remarks>
        public async Task SaveLoadedReportsToSql(ConcurrentLookupDbIdsCache userEmailToDbIdCache, CACHETYPE lookupCache)
        {
            var run = new SaveRun(this, lookupCache.DB);

            Telemetry.LogInformation($"Saving {run.LoaderType} for {LoadedReportPages.Keys.Count} dates");

            // Compute total once. The previous "LoadedReportPages.SelectMany(r => r.Value).Count()"
            // call ran on every 1000-row progress print, making progress O(n^2).
            run.InputRows = LoadedReportPages.Sum(kv => kv.Value.Count);
            TrackSaveStarted(run, LoadedReportPages.Keys.Count);

            // Persist one day at a time, committing in fixed-size batches. Previously every row across every date
            // was added to a single context and committed in ONE SaveChangesAsync, and every existing row across
            // the whole date range was pre-loaded and tracked. At ~200k users x up to 28 days EF6 builds an
            // insert/update command tree for every pending row at once and throws OutOfMemoryException on a small
            // App Service. Reading only one day at a time and flushing in batches keeps the command-tree build
            // bounded; auto change-detection is turned off so adding a day's rows stays O(n) instead of O(n^2).
            // AssociatedLookupId is [NotMapped] (it maps to UserID / YammerGroupID per subclass), so existing
            // rows can only be filtered in SQL by the mapped Date column - we key them by lookup id in memory.
            try
            {
                // This path also accepts caller-supplied pages. Invalidate them before validating the whole buffer:
                // a concealed report or a failed lookup can stop the save before it reaches any one date.
                if (CoverageStore != null)
                {
                    foreach (var date in LoadedReportPages.Keys)
                        await CoverageStore.BeginDayAsync(CoverageSource, date.Date);
                }
                // Concealed identities are dealt with before anything is resolved or written, so a pseudonym never
                // reaches the batched pre-resolution, the scope filter or the get-or-create path below. Every
                // identifiable row concealed means the tenant conceals identities: refuse the whole report rather
                // than invent one placeholder user per row. Some concealed: skip those, save the rest.
                CountIdentities(LoadedReportPages.Values.SelectMany(page => page), out var concealedRowCount, out var identifiableRowCount);
                RefuseOrReportConcealedRows(run.LoaderType, concealedRowCount, identifiableRowCount);

                await PreResolveAsync(run, LoadedReportPages.Values, userEmailToDbIdCache, lookupCache);

                using (run.Store.BeginBulkWrite())
                {
                    foreach (var dateTime in LoadedReportPages.Keys)
                    {
                        var requestedUtc = _loadedReportPageRequestedUtc.TryGetValue(dateTime, out var requested)
                            ? requested
                            : Clock.UtcNow;
                        await SaveDateAsync(run, dateTime, LoadedReportPages[dateTime], userEmailToDbIdCache, lookupCache, requestedUtc);
                    }
                }

                CompleteSave(run);
            }
            catch (Exception ex)
            {
                FailSave(run, ex);
                throw;
            }
        }

        /// <summary>
        /// Rows read from Graph by the last <see cref="LoadAndSaveEachDateAsync"/>, across every date it downloaded.
        /// </summary>
        public int LastLoadedRowCount { get; private set; }

        /// <summary>Dates the last <see cref="LoadAndSaveEachDateAsync"/> downloaded.</summary>
        public int LastLoadedDateCount { get; private set; }

        /// <summary>
        /// Downloads the report from Graph and saves it one date at a time, so no more than one date's rows are held: not
        /// the whole window, which at the 200,000-user baseline is up to 28 x 200,000 rows for each of the reports the
        /// phase runs at once.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Dates are downloaded in the same order, with the same skip list, strict paging and early stop for concealed
        /// identities as <see cref="PopulateLoadedReportPagesFromGraph"/>, and each is saved exactly as
        /// <see cref="SaveLoadedReportsToSql"/> saves it, so the rows written are the same. A report refused for concealed
        /// identities is refused at the first date that shows it, before any of its rows is written, as before.
        /// </para>
        /// <para>
        /// What changes is that a date is written before the next is downloaded. <paramref name="beforeFirstWrite"/> -
        /// which clears the report's completion stamp - therefore runs as soon as the first date has downloaded, before
        /// anything is written. A download that fails after that leaves the dates already saved and no stamp, so the next
        /// cycle downloads the whole window again rather than trusting a stamp for a window only partly written; one that
        /// fails on the first date has written nothing and leaves the stamp alone.
        /// </para>
        /// </remarks>
        public async Task LoadAndSaveEachDateAsync(int daysBackMax, ISet<DateTime> datesToSkip, Func<Task> beforeFirstWrite,
            ConcurrentLookupDbIdsCache userEmailToDbIdCache, CACHETYPE lookupCache)
        {
            daysBackMax = ClampDaysBack(daysBackMax);
            LoadedReportPages.Clear();
            _unfinishedDownloads.Clear();
            LastLoadedRowCount = 0;
            LastLoadedDateCount = 0;
            LastRunHadRetainedRows = null;
            bool? hadRetainedRows = false;

            var datesLoaded = new HashSet<DateTime>();
            var sawIdentifiableRow = false;
            int concealedRowCount = 0, identifiableRowCount = 0;
            SaveRun run = null;
            IDisposable bulkWrite = null;
            var nowUtc = Clock.UtcNow;
            SavedWindow = new DailyReportWindow();
            try
            {
                for (int daysBackIdx = 0; daysBackIdx < daysBackMax; daysBackIdx++)
                {
                    var dt = DateToLoad(nowUtc, daysBackIdx, datesToSkip);
                    if (dt == null)
                    {
                        var skipped = nowUtc.Date.AddDays(-1 - daysBackIdx);
                        if (PreviousWindow != null && PreviousWindow.HasRows.TryGetValue(skipped, out var hasRows))
                        {
                            SavedWindow.HasRows[skipped] = hasRows;
                            hadRetainedRows |= hasRows;
                        }
                        else if (hadRetainedRows == false)
                        {
                            hadRetainedRows = null;
                        }
                        continue;
                    }

                    // Taken before the request, so the coverage ledger never credits Graph with a day it could only
                    // have published after this moment (see SaveDateAsync).
                    if (CoverageStore != null)
                        await CoverageStore.BeginDayAsync(CoverageSource, dt.Value.Date);
                    var requestedUtc = Clock.UtcNow;
                    var dayReports = await LoadReportPageForDateFromGraph(dt.Value)
                        ?? throw new InvalidOperationException("The daily usage report returned no collection.");
                    if (!datesLoaded.Add(dt.Value.Date))
                    {
                        Telemetry.LogWarning($"Duplicate date {dt.Value.ToString("dd-MM-yyyy")}");
                        continue;
                    }
                    Telemetry.LogInformation($"Finished loading {this.GetType().Name} for date {dt.Value.ToString("dd-MM-yyyy")}");

                    if (run == null)
                    {
                        if (beforeFirstWrite != null)
                        {
                            await beforeFirstWrite();
                        }
                        run = new SaveRun(this, lookupCache.DB);
                        TrackSaveStarted(run, 0);
                        bulkWrite = run.Store.BeginBulkWrite();
                    }

                    LastLoadedDateCount++;
                    LastLoadedRowCount += dayReports.Count;
                    run.InputRows += dayReports.Count;

                    // A tenant that conceals identities conceals every row of every date. The first date with any identity
                    // decides: all of them concealed refuses the report, before anything of it is written; any real one
                    // means the report is saved, without the concealed rows.
                    CountIdentities(dayReports, out var concealedRows, out var identifiableRows);
                    concealedRowCount += concealedRows;
                    identifiableRowCount += identifiableRows;
                    if (!sawIdentifiableRow)
                    {
                        if (identifiableRows > 0)
                        {
                            sawIdentifiableRow = true;
                        }
                        else if (concealedRows > 0)
                        {
                            Telemetry.LogWarning($"{this.GetType().Name}: every identity Graph returned for {dt.Value.ToString("dd-MM-yyyy")} is concealed (hashed), " +
                                "so the report cannot be imported; not downloading its remaining dates.");
                            RefuseOrReportConcealedRows(run.LoaderType, concealedRowCount, identifiableRowCount);
                        }
                    }

                    await PreResolveAsync(run, new[] { dayReports }, userEmailToDbIdCache, lookupCache);
                    hadRetainedRows |= await SaveDateAsync(run, dt.Value, dayReports, userEmailToDbIdCache, lookupCache, requestedUtc, SavedWindow);
                }

                bulkWrite?.Dispose();
                bulkWrite = null;
                if (run != null)
                {
                    RefuseOrReportConcealedRows(run.LoaderType, concealedRowCount, identifiableRowCount);
                    CompleteSave(run);
                }
                LastRunHadRetainedRows = hadRetainedRows;
            }
            catch (Exception ex)
            {
                bulkWrite?.Dispose();
                bulkWrite = null;
                if (run != null)
                {
                    FailSave(run, ex);
                }
                throw;
            }
        }

        /// <summary>
        /// The date <paramref name="daysBackIdx"/> days before the day before <paramref name="nowUtc"/>, or null when the skip
        /// list says it is stored and finalized. Says which in the log.
        /// </summary>
        /// <param name="nowUtc">
        /// Read once per download, not per date: a download that runs past midnight UTC - hours, at 200,000 users - would
        /// otherwise request one date twice and never reach the window's oldest.
        /// </param>
        private DateTime? DateToLoad(DateTime nowUtc, int daysBackIdx, ISet<DateTime> datesToSkip)
        {
            // Go back one extra day always. Otherwise we risk asking for data too soon...
            // Example: Message: {"error":{"code":"InvalidArgument","message":"Invalid date value specified: $DateTime.Now. Only support data for the past 28 days."}}
            var daysBack = (daysBackIdx + 1) * -1;
            // Graph Usage Reports API operates in UTC; DateTime.Now on a non-UTC server
            // produces the wrong date bucket near midnight.
            var dt = nowUtc.AddDays(daysBack);

            // Finalized days we already hold don't change in Graph - skip the (often slow) paged download entirely.
            if (datesToSkip != null && datesToSkip.Contains(dt.Date))
            {
                Telemetry.LogInformation($"Skipping {this.GetType().Name} for date {dt.ToString("dd-MM-yyyy")} - finalized download matches the SQL outcome.");
                return null;
            }

            Telemetry.LogInformation($"Loading {this.GetType().Name} for date {dt.ToString("dd-MM-yyyy")}");
            return dt;
        }

        /// <summary>One report's save, across the dates it is given.</summary>
        private sealed class SaveRun
        {
            public SaveRun(AbstractDailyActivityLoader<TReportDbType, TUserActivityUserDetail, TLookupType, CACHETYPE> loader, AnalyticsEntitiesContext db)
            {
                Instrumentation = loader.SaveInstrumentation ?? NullUsageReportSaveInstrumentation.Instance;
                InstrumentationEnabled = Instrumentation.IsEnabled;
                LoaderType = loader.GetType().Name;
                ReportTable = InstrumentationEnabled ? (UsageReportTableName.TryResolve(typeof(TReportDbType)) ?? typeof(TReportDbType).Name) : null;
                SaveWatch = InstrumentationEnabled ? Stopwatch.StartNew() : null;
                Totals = InstrumentationEnabled ? new SaveLoopMetrics() : null;
                Store = loader.StoreFor(db);
            }

            public IUsageReportSaveInstrumentation Instrumentation { get; }
            public bool InstrumentationEnabled { get; }
            public string LoaderType { get; }
            public string ReportTable { get; }
            public Stopwatch SaveWatch { get; }
            public SaveLoopMetrics Totals { get; }
            public IUsageReportStore<TReportDbType> Store { get; }

            /// <summary>Rows given to the save so far: every row, when they are all given at once.</summary>
            public int InputRows { get; set; }
            public int RowIndex { get; set; }
            public int DbWrites { get; set; }
            public int DateIndex { get; set; }
        }

        private void TrackSaveStarted(SaveRun run, int dateCount)
        {
            if (run.InstrumentationEnabled)
            {
                TrackSaveStage(run.Instrumentation, UsageReportSaveStageIds.SaveStarted, run.LoaderType, run.ReportTable, "Started", m =>
                {
                    m["DateCount"] = dateCount;
                    m["InputRowCount"] = run.InputRows;
                    m["SaveBatchSize"] = SaveBatchSize;
                    UsageReportSaveInstrumentationRuntime.AddRuntimeMetrics(m);
                });
            }
        }

        /// <summary>
        /// Refuses a report whose every identifiable row is concealed (<see cref="ConcealedUsageReportException"/>), and
        /// otherwise says how many concealed rows are skipped.
        /// </summary>
        private void RefuseOrReportConcealedRows(string loaderType, int concealedRowCount, int identifiableRowCount)
        {
            if (concealedRowCount > 0 && identifiableRowCount == 0)
            {
                // The missing pages might contain identifiable rows. A partial read is retryable, not proof
                // of a tenant-wide privacy setting that should hold the phase back for a day.
                ThrowIfContinuationMissing();
                throw new ConcealedUsageReportException(loaderType, concealedRowCount);
            }
            if (concealedRowCount > 0)
            {
                Telemetry.LogWarning($"{loaderType}: skipping {concealedRowCount:N0} of {concealedRowCount + identifiableRowCount:N0} row(s) whose identity " +
                    "Graph returned concealed (hashed); they cannot be linked to a real user or group. The other rows are saved normally.");
            }
        }

        /// <summary>
        /// Resolves every user (or group) these rows name that already exists in SQL in set-based batches, BEFORE the row
        /// loop, instead of one query per user, per report, inside it (#705). The row loop is unchanged: pre-resolved values
        /// are cache hits, and anything left - a user not yet in SQL, or a lookup type with no batch query - takes the
        /// per-row get-or-create path as before.
        /// </summary>
        private async Task PreResolveAsync(SaveRun run, IEnumerable<List<TUserActivityUserDetail>> pages,
            ConcurrentLookupDbIdsCache userEmailToDbIdCache, CACHETYPE lookupCache)
        {
            var preResolveWatch = Stopwatch.StartNew();
            var preResolved = await PreResolveLookupIdsAsync(pages, userEmailToDbIdCache, lookupCache);
            preResolveWatch.Stop();
            if (preResolved.Batches > 0)
            {
                Telemetry.LogInformation($"{run.LoaderType}: resolved {preResolved.KeysResolved:N0} of {preResolved.DistinctKeys:N0} distinct lookups " +
                    $"in {preResolved.Batches:N0} batched quer{(preResolved.Batches == 1 ? "y" : "ies")} ({preResolveWatch.ElapsedMilliseconds:N0} ms) before saving.");
            }
            run.Totals?.Add(preResolved, preResolveWatch.ElapsedTicks);
        }

        private static readonly System.Globalization.CultureInfo EnUs = new System.Globalization.CultureInfo("en-US");

        // Only opt in for reports that import every identifiable row but cannot resolve a duplicate safely.
        protected virtual bool RejectDuplicateDailyLookupIds => false;

        private async Task<int[]> ResolveDistinctDailyLookupIdsAsync(
            DateTime date, List<TUserActivityUserDetail> rows, ConcurrentLookupDbIdsCache idCache, CACHETYPE lookupCache,
            SaveLoopMetrics dateMetrics, SaveLoopMetrics totals)
        {
            // Resolve before tracking any activity rows: lookup creation and the batch loop can both commit SQL.
            // Check the resolved IDs, not just the raw names, because the cache and SQL can match name variants.
            var ids = new int[rows.Count];
            var seen = new HashSet<int>();
            var stats = dateMetrics == null ? null : new LookupResolutionStats();
            var started = stats == null ? 0 : Stopwatch.GetTimestamp();
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (string.IsNullOrWhiteSpace(row.LookupFieldValue) || IsConcealed(row))
                    continue;

                var id = await ResolveLookupIdAsync(row, idCache, lookupCache, stats);
                if (!seen.Add(id))
                    throw new InvalidOperationException($"The report for {date:yyyy-MM-dd} contains multiple rows for the same community display-name key. No activity rows for this date were written.");

                ids[i] = id;
            }
            if (stats != null)
            {
                var elapsed = ElapsedTicksSince(started);
                dateMetrics.LookupResolveTicks += elapsed;
                totals.LookupResolveTicks += elapsed;
                dateMetrics.Add(stats);
                totals.Add(stats);
            }
            return ids;
        }

        /// <summary>Upserts one date's rows, flushing every <see cref="SaveBatchSize"/> writes, then releases them.</summary>
        /// <param name="requestedUtc">
        /// When Graph was asked for <paramref name="dateTime"/>. The coverage ledger judges settlement at this
        /// instant, never at the end of the save: what Graph had published is fixed when it answered.
        /// </param>
        private async Task<bool?> SaveDateAsync(SaveRun run, DateTime dateTime, List<TUserActivityUserDetail> rows,
            ConcurrentLookupDbIdsCache userEmailToDbIdCache, CACHETYPE lookupCache, DateTime requestedUtc, DailyReportWindow window = null)
        {
            var downloadFinished = !_unfinishedDownloads.ContainsKey(dateTime.Date);
            var store = run.Store;
            var instrumentation = run.Instrumentation;
            var instrumentationEnabled = run.InstrumentationEnabled;
            var loaderType = run.LoaderType;
            var reportTable = run.ReportTable;
            var totals = run.Totals;
            var dateIndex = run.DateIndex;
            var dateMetrics = instrumentationEnabled ? new SaveLoopMetrics() : null;

            var checkedLookupIds = RejectDuplicateDailyLookupIds
                ? await ResolveDistinctDailyLookupIdsAsync(dateTime, rows, userEmailToDbIdCache, lookupCache, dateMetrics, totals)
                : null;

            var existingLoadWatch = instrumentationEnabled ? Stopwatch.StartNew() : null;
            var existingRows = await store.GetRowsForDateAsync(dateTime.Date);
            existingLoadWatch?.Stop();

            var existingByLookupId = new Dictionary<int, TReportDbType>();
            // Graph returns one row per lookup per date; last wins if the DB somehow has duplicates.
            foreach (var existingRow in existingRows)
            {
                existingByLookupId[existingRow.AssociatedLookupId] = existingRow;
            }

            // Lookups seen on this date, and lookups whose row is queued for an INSERT or UPDATE in the
            // current, not-yet-flushed batch. Graph is meant to send one row per lookup per date, but
            // does not always (OneDrive is keyed by owner UPN alone, so a re-hired owner can appear twice).
            var seenLookupIds = new HashSet<int>();
            var queuedLookupIds = new HashSet<int>();
            var duplicateRows = 0;
            var outOfScopeRows = 0;
            var missingLookupRows = 0;
            var concealedRows = 0;

            if (instrumentationEnabled)
            {
                totals.ExistingRowLoadTicks += existingLoadWatch.ElapsedTicks;
                TrackSaveStage(instrumentation, UsageReportSaveStageIds.ExistingRowsLoaded, loaderType, reportTable, "Completed", m =>
                {
                    m["DateIndex"] = dateIndex;
                    m["DurationMs"] = existingLoadWatch.ElapsedMilliseconds;
                    m["ExistingRowCount"] = existingRows.Count;
                    m["MaterializedLookupCount"] = existingByLookupId.Count;
                    m["TrackedEntityCount"] = store.TrackedEntityCount;
                });
            }

            var pendingChanges = 0;
            var pendingBatchRows = 0;
            for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            {
                var reportPage = rows[rowIndex];
                dateMetrics?.RecordInputRow();
                totals?.RecordInputRow();

                // A usage-report row with no user/group identifier (e.g. a Graph row with a null
                // userPrincipalName when report anonymisation is enabled on the tenant) can't be matched
                // to a DB lookup. Skip it rather than NRE / ArgumentNullException deeper in the loop.
                // Counted here and reported once for the date, below.
                if (string.IsNullOrWhiteSpace(reportPage.LookupFieldValue))
                {
                    dateMetrics?.RecordMissingLookupValue();
                    totals?.RecordMissingLookupValue();
                    missingLookupRows++;
                    continue;
                }

                // Counted and reported once for the whole report.
                if (IsConcealed(reportPage))
                {
                    concealedRows++;
                    dateMetrics?.RecordConcealedIdentity();
                    totals?.RecordConcealedIdentity();
                    continue;
                }

                // Usually an Entra ID group-membership check for a group filter.
                var scopeTicks = instrumentationEnabled ? Stopwatch.GetTimestamp() : 0;
                var inScope = await IdInScope(reportPage.LookupFieldValue);
                if (instrumentationEnabled)
                {
                    var elapsed = ElapsedTicksSince(scopeTicks);
                    dateMetrics.ScopeFilterTicks += elapsed;
                    totals.ScopeFilterTicks += elapsed;
                }
                if (!inScope)
                {
                    dateMetrics?.RecordOutOfScope();
                    totals?.RecordOutOfScope();
                    outOfScopeRows++;
                    continue;
                }

                var lookupStats = instrumentationEnabled && checkedLookupIds == null ? new LookupResolutionStats() : null;
                var lookupTicks = lookupStats == null ? 0 : Stopwatch.GetTimestamp();
                var lookupId = checkedLookupIds?[rowIndex] ??
                    await ResolveLookupIdAsync(reportPage, userEmailToDbIdCache, lookupCache, lookupStats);
                if (lookupStats != null)
                {
                    var elapsed = ElapsedTicksSince(lookupTicks);
                    dateMetrics.LookupResolveTicks += elapsed;
                    totals.LookupResolveTicks += elapsed;
                    dateMetrics.Add(lookupStats);
                    totals.Add(lookupStats);
                }

                if (run.RowIndex > 0 && run.RowIndex % 1000 == 0)
                {
                    Console.WriteLine($"{loaderType}: Saved {run.RowIndex} / {run.InputRows}");
                }

                if (!seenLookupIds.Add(lookupId))
                {
                    duplicateRows++;
                    dateMetrics?.RecordDuplicateLookup();
                    totals?.RecordDuplicateLookup();
                }

                var isNewLog = !existingByLookupId.TryGetValue(lookupId, out var dateRequestedLog);
                if (isNewLog)
                {
                    dateRequestedLog = new TReportDbType() { AssociatedLookupId = lookupId };
                    existingByLookupId[lookupId] = dateRequestedLog;
                }

                dateRequestedLog.Date = dateTime.Date;

                var parseTicks = instrumentationEnabled ? Stopwatch.GetTimestamp() : 0;
                var activityDate = DateTime.MinValue;
                if (!string.IsNullOrEmpty(reportPage.LastActivityDateString))
                {
                    if (DateTime.TryParseExact(reportPage.LastActivityDateString, "yyyy-MM-dd", EnUs, System.Globalization.DateTimeStyles.None, out activityDate))
                    {
                        dateRequestedLog.LastActivityDate = activityDate;
                    }
                    else
                    {
                        Telemetry.LogInformation($"Invalid LastActivity value: '{reportPage.LastActivityDateString}'");
                        dateRequestedLog.LastActivityDate = null;
                    }
                }
                if (instrumentationEnabled)
                {
                    var elapsed = ElapsedTicksSince(parseTicks);
                    dateMetrics.DateParseTicks += elapsed;
                    totals.DateParseTicks += elapsed;
                }

                var projectionTicks = instrumentationEnabled ? Stopwatch.GetTimestamp() : 0;
                PopulateReportSpecificMetadata(dateRequestedLog, reportPage);
                if (instrumentationEnabled)
                {
                    var elapsed = ElapsedTicksSince(projectionTicks);
                    dateMetrics.ProjectionTicks += elapsed;
                    totals.ProjectionTicks += elapsed;
                }

                // Auto-detect is off, so state the change explicitly. Only write when something actually
                // changed: existing rows for finalized days re-fetched by the recent-window rule are almost
                // always identical to what's stored, so dirty-checking skips the vast majority of UPDATEs -
                // the dominant cost of this import at large-tenant scale.
                bool willWrite;
                var dirtyTicks = instrumentationEnabled ? Stopwatch.GetTimestamp() : 0;
                if (isNewLog)
                {
                    store.AddRow(dateRequestedLog);
                    willWrite = true;
                    dateMetrics?.RecordAdded();
                    totals?.RecordAdded();
                }
                else if (queuedLookupIds.Contains(lookupId))
                {
                    // A further row for a lookup whose row is already queued in this batch. The projection
                    // above has just overwritten that queued entity in place, so the pending INSERT or UPDATE
                    // already carries this row's values - the last row wins - and there is nothing more to
                    // queue. Asking the store would also be wrong: EF6 cannot read OriginalValues for an
                    // entity still in the Added state, and that exception used to fail the whole report on
                    // every cycle.
                    willWrite = false;
                }
                else
                {
                    willWrite = store.MarkUpdatedIfChanged(dateRequestedLog);
                    if (willWrite)
                    {
                        dateMetrics?.RecordChanged();
                        totals?.RecordChanged();
                    }
                    else
                    {
                        dateMetrics?.RecordUnchanged();
                        totals?.RecordUnchanged();
                    }
                }
                if (instrumentationEnabled)
                {
                    var elapsed = ElapsedTicksSince(dirtyTicks);
                    dateMetrics.DirtyCheckTicks += elapsed;
                    totals.DirtyCheckTicks += elapsed;
                }

                run.RowIndex++;
                if (willWrite)
                {
                    queuedLookupIds.Add(lookupId);
                    run.DbWrites++;
                    pendingChanges++;
                    pendingBatchRows++;
                    if (pendingChanges >= SaveBatchSize)
                    {
                        await SavePendingBatchAsync(store, instrumentation, loaderType, reportTable, pendingBatchRows);
                        pendingChanges = 0;
                        pendingBatchRows = 0;
                        // Flushed rows are tracked as unchanged from here on, so a later duplicate is
                        // dirty-checked against what was just written.
                        queuedLookupIds.Clear();
                    }
                }
            }

            if (pendingChanges > 0)
            {
                await SavePendingBatchAsync(store, instrumentation, loaderType, reportTable, pendingBatchRows);
            }

            if (duplicateRows > 0)
            {
                Telemetry.LogWarning($"{loaderType}: Graph returned {duplicateRows:N0} extra row(s) for a user or group it had already " +
                    $"reported for {dateTime:yyyy-MM-dd}. Kept the last row for each; the report is otherwise unaffected.");
            }

            // One line per date for each kind of skipped row, never one per row, and never the identifier itself.
            if (missingLookupRows > 0)
            {
                Telemetry.LogWarning($"{loaderType}: skipped {missingLookupRows:N0} row(s) for {dateTime:yyyy-MM-dd} with no user or group identifier " +
                    "(null or empty); they cannot be linked to anyone.");
            }
            if (outOfScopeRows > 0)
            {
                Telemetry.LogInformation($"{loaderType}: skipped {outOfScopeRows:N0} of {rows.Count:N0} row(s) for {dateTime:yyyy-MM-dd} " +
                    "as outside the configured user scope (UserGroupsFilter).");
            }

            if (instrumentationEnabled)
            {
                TrackSaveStage(instrumentation, UsageReportSaveStageIds.RowsProcessed, loaderType, reportTable,
                    "Completed", m => dateMetrics.WriteTo(m, dateIndex), reportDateUtc: dateTime.Date);
            }

            var releaseTicks = instrumentationEnabled ? Stopwatch.GetTimestamp() : 0;
            var trackedBeforeRelease = instrumentationEnabled ? store.TrackedEntityCount : 0;
            store.ReleaseSavedRows();
            if (instrumentationEnabled)
            {
                TrackSaveStage(instrumentation, UsageReportSaveStageIds.RowsReleased, loaderType, reportTable, "Completed", m =>
                {
                    m["DateIndex"] = dateIndex;
                    m["DurationMs"] = TicksToMilliseconds(ElapsedTicksSince(releaseTicks));
                    m["TrackedEntityCountBeforeRelease"] = trackedBeforeRelease;
                    m["TrackedEntityCountAfterRelease"] = store.TrackedEntityCount;
                });
            }
            run.DateIndex++;
            if (CoverageStore != null && downloadFinished)
            {
                // The upsert never deletes, so rows from an earlier download that Graph no longer returns stay
                // stored. They are positive observations of the same day and leave no user unknown, so they do
                // not block "complete"; they do mean the day cannot be certified successfully empty.
                var allRowsSaved = missingLookupRows == 0 && concealedRows == 0 && outOfScopeRows == 0
                    && (rows.Count > 0 || existingRows.Count == 0);
                // RefreshableRecentDays (3) is also the analysis' default UsageReportLagDays; the store certifies
                // a day with rows one day before the analysis first reads it, and an empty day only once settled.
                //
                // Settlement is judged at requestedUtc - when Graph was ASKED for the day - not at the end of the
                // save. Pre-resolution and the upsert of a 200k-user day can take long enough to cross midnight
                // UTC; judged after the save, a day Graph had not yet published (an empty answer at age 2) would
                // be certified "empty" at age 3, a permanent and false "nobody used this workload".
                await CoverageStore.CompleteDayAsync(CoverageSource, dateTime.Date, CoverageWholeTenant,
                    allRowsSaved, rows.Count == 0, requestedUtc, RefreshableRecentDays);
            }
            if (window != null && downloadFinished && (requestedUtc.Date - dateTime.Date).Days >= RefreshableRecentDays
                && (existingByLookupId.Count > 0 || rows.Count == 0))
            {
                // D+2 may certify a dashboard, but only a mature, fully paged response can stop future downloads.
                // A day on which every returned row was filtered out is not a successful empty.
                window.HasRows[dateTime.Date] = existingByLookupId.Count > 0;
            }
            // Includes unchanged rows and older rows the upsert did not delete. Zero writes alone says
            // nothing about SQL presence; a missing first page or unusable identity cannot prove emptiness.
            if (existingByLookupId.Count > 0) return true;
            return downloadFinished && missingLookupRows == 0 && concealedRows == 0 ? false : (bool?)null;
        }

        private void CompleteSave(SaveRun run)
        {
            LastSaveDbWriteCount = run.DbWrites;
            if (run.InstrumentationEnabled)
            {
                run.SaveWatch.Stop();
                TrackSaveStage(run.Instrumentation, UsageReportSaveStageIds.SaveCompleted, run.LoaderType, run.ReportTable, "Completed", m =>
                {
                    run.Totals.WriteTo(m, null);
                    m["DurationMs"] = run.SaveWatch.ElapsedMilliseconds;
                    m["InputRowCount"] = run.InputRows;
                    m["DbWriteCount"] = run.DbWrites;
                    UsageReportSaveInstrumentationRuntime.AddRuntimeMetrics(m);
                });
            }
        }

        private void FailSave(SaveRun run, Exception ex)
        {
            if (run.InstrumentationEnabled)
            {
                run.SaveWatch.Stop();
                TrackSaveStage(run.Instrumentation, UsageReportSaveStageIds.SaveFailed, run.LoaderType, run.ReportTable, "Failed", m =>
                {
                    m["DurationMs"] = run.SaveWatch.ElapsedMilliseconds;
                    m["InputRowCount"] = run.InputRows;
                    m["DbWriteCount"] = run.DbWrites;
                    UsageReportSaveInstrumentationRuntime.AddRuntimeMetrics(m);
                }, ex.GetType().Name);
            }
        }

        private async Task SavePendingBatchAsync(
            IUsageReportStore<TReportDbType> store,
            IUsageReportSaveInstrumentation instrumentation,
            string loaderType,
            string reportTable,
            int batchRows)
        {
            if (instrumentation == null || !instrumentation.IsEnabled)
            {
                await store.SaveChangesAsync();
                return;
            }

            var trackedBeforeSave = store.TrackedEntityCount;
            var saveWatch = Stopwatch.StartNew();
            await store.SaveChangesAsync();
            saveWatch.Stop();
            TrackSaveStage(instrumentation, UsageReportSaveStageIds.SaveBatch, loaderType, reportTable, "Completed", m =>
            {
                m["DurationMs"] = saveWatch.ElapsedMilliseconds;
                m["BatchRowCount"] = batchRows;
                m["TrackedEntityCountBeforeSave"] = trackedBeforeSave;
                m["TrackedEntityCountAfterSave"] = store.TrackedEntityCount;
            });
        }

        // Resolve the DB id for a report row's user/group lookup, using the shared cross-thread id cache and
        // only hitting the DB (via GetOrCreateLookup) on a cache miss. Resolution happens OUTSIDE the cache lock:
        // the previous .Result-inside-lock pattern held a shared mutex through a full DB round-trip, starving all
        // parallel import threads on the same cache.
        private async Task<int> ResolveLookupIdAsync(
            TUserActivityUserDetail reportPage,
            ConcurrentLookupDbIdsCache userEmailToDbIdCache,
            CACHETYPE lookupCache,
            LookupResolutionStats stats = null)
        {
            int? lookupId;
            var lockStart = stats == null ? 0 : Stopwatch.GetTimestamp();
            Monitor.Enter(userEmailToDbIdCache);
            try
            {
                stats?.AddSynchronizationWait(ElapsedTicksSince(lockStart));
                // Keyed by the LOOKUP type (User / YammerGroup), not the report table, so a user resolved by one
                // loader is reused by every other loader in the phase (#705). A value maps to the same record
                // whichever report it came from: every user-keyed report resolves it with the same GetOrCreateLookup.
                lookupId = userEmailToDbIdCache.GetCachedIdForName<TLookupType>(reportPage.LookupFieldValue);
            }
            finally
            {
                Monitor.Exit(userEmailToDbIdCache);
            }
            if (lookupId != null)
            {
                stats?.RecordHit();
                return lookupId.Value;
            }

            stats?.RecordMiss();
            var dbCallStart = stats == null ? 0 : Stopwatch.GetTimestamp();
            var lookup = await reportPage.GetOrCreateLookup(lookupCache);
            stats?.RecordDatabaseCall(ElapsedTicksSince(dbCallStart));
            if (!lookup.IsSavedToDB)
            {
                throw new InvalidOperationException("Cannot use unsaved lookups for activity records");
            }

            lockStart = stats == null ? 0 : Stopwatch.GetTimestamp();
            Monitor.Enter(userEmailToDbIdCache);
            try
            {
                stats?.AddSynchronizationWait(ElapsedTicksSince(lockStart));
                // Re-check in case another thread populated it while we were resolving.
                lookupId = userEmailToDbIdCache.GetCachedIdForName<TLookupType>(reportPage.LookupFieldValue);
                if (lookupId == null)
                {
                    lookupId = lookup.ID;
                    userEmailToDbIdCache.AddOrUpdateForName<TLookupType>(reportPage.LookupFieldValue, lookupId.Value);
                }
                else
                {
                    stats?.RecordDuplicateConcurrentMiss();
                }
            }
            finally
            {
                Monitor.Exit(userEmailToDbIdCache);
            }
            return lookupId.Value;
        }

        // The save diagnostics keep elapsed time as raw Stopwatch ticks, sum it as ticks and turn it into
        // milliseconds once, when a metric is written. Truncating every interval to whole milliseconds first, as this
        // loop used to, reported any stage that costs well under a millisecond per row - most of them - as about 0
        // however many rows it ran for.
        private static long ElapsedTicksSince(long startTimestamp)
            => startTimestamp == 0 ? 0 : Stopwatch.GetTimestamp() - startTimestamp;

        private static double TicksToMilliseconds(long stopwatchTicks)
            => stopwatchTicks * 1000.0 / Stopwatch.Frequency;

        /// <summary>
        /// Resolves, before the row loop, every lookup in <see cref="LoadedReportPages"/> that already exists in SQL,
        /// in set-based batches of at most <see cref="LookupBatchSize"/> distinct keys per query, and adds the ids to
        /// the shared cache - keyed by LOOKUP type, so the phase's other loaders reuse them (#705).
        /// </summary>
        /// <remarks>
        /// <para>
        /// Read-only. Keys with no record are left alone: the row loop's per-row get-or-create path creates them
        /// exactly as before, and only for rows that pass the scope filter. Resolving an out-of-scope user here only
        /// caches an id that no out-of-scope row ever reads. A lookup cache with no batch query (Yammer groups)
        /// answers null and the whole report resolves per row, as it always has.
        /// </para>
        /// <para>
        /// Each batch first drops keys another loader resolved since this one started, so loaders that save at the
        /// same time do not re-query each other's users. Chunked with <see cref="List{T}.GetRange"/>, not
        /// Skip/Take, which would walk the list from the start for every chunk.
        /// </para>
        /// <para>
        /// Before this, a cold phase sent one query per distinct user, per report: up to ~9 x 200,000 = 1.8 million
        /// point queries a day at the 200k-user baseline. It is now about distinct users / 1,000 batches per phase,
        /// plus one per-row query for each user not yet in SQL.
        /// </para>
        /// <para>
        /// Measured with <c>UsageReportLookupBenchmarkTests</c> (SQL Server LocalDB, 200,000 synthetic users, cold
        /// cache, an unchanged Outlook day re-saved through this method; medians of two runs after a discarded first).
        /// SQL CPU is the session's <c>sys.dm_exec_sessions.cpu_time</c> delta, from a second, shorter run of the
        /// same builds on the same databases:
        /// <list type="table">
        /// <listheader><term>users.user_name collation / report rows</term><description>before -> after: elapsed, user-lookup queries, logical reads, SQL CPU</description></listheader>
        /// <item><term>SQL_Latin1_General_CP1_CI_AS (Azure SQL default) / 5,000</term><description>90.8 s, 5,000, 7.30M, 89.6 s -> 0.47 s, 5, 7,559, 0.31 s</description></item>
        /// <item><term>SQL_Latin1_General_CP1_CI_AS / 20,000</term><description>346.7 s, 20,000, 29.2M, CPU not re-run -> 1.72 s, 20, 29,414, 1.26 s</description></item>
        /// <item><term>SQL_Latin1_General_CP1_CI_AS / 100,000</term><description>not run (~29 min a run by extrapolation) -> 8.9 s, 100, 148,323, CPU not re-run</description></item>
        /// <item><term>Latin1_General_CI_AS / 20,000</term><description>10.3 s, 20,000, 120,385, 1.03 s -> 0.70 s, 20, 2,437, 0.14 s</description></item>
        /// <item><term>Latin1_General_CI_AS / 100,000</term><description>50.9 s, 100,000, 602,038, CPU not re-run -> 3.68 s, 100, 29,574, 1.04 s</description></item>
        /// </list>
        /// Actual plans (SET STATISTICS XML, one warm execution each): under the SQL collation EF's <c>nvarchar</c>
        /// parameter against the <c>varchar</c> column makes each per-user query an Index Scan of <c>IX_users</c>
        /// plus a key lookup (1,460 reads, 19 ms CPU); the batch is one Index Scan and a Hash Match per 1,000 keys
        /// (1,457 reads, ~64 ms CPU, for contiguous and spread keys alike). Under the Windows collation the per-user
        /// query is an Index Seek plus a key lookup (6 reads, under 1 ms CPU) and the batch is a Merge Join over one
        /// ordered Index Scan (15 reads and 1 ms for 1,000 contiguous keys; 1,100 reads and 29 ms for 1,000 keys
        /// spread across the index). The rows the "after" runs re-saved were written by the old code and every one
        /// was matched (0 added), so both paths resolved every user to the same id.
        /// </para>
        /// </remarks>
        private async Task<LookupPreResolution> PreResolveLookupIdsAsync(IEnumerable<List<TUserActivityUserDetail>> pages,
            ConcurrentLookupDbIdsCache cache, CACHETYPE lookupCache)
        {
            var result = new LookupPreResolution();

            // Distinct normalised keys (what GetOrCreateLookup would look up), each with the raw report values that
            // map to it - the shared cache is keyed by the raw value, as the per-row path keys it.
            var valuesByKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var seenValues = new HashSet<string>(StringComparer.Ordinal);
            foreach (var page in pages)
            {
                foreach (var row in page)
                {
                    var value = row.LookupFieldValue;
                    if (string.IsNullOrWhiteSpace(value) || !seenValues.Add(value))
                    {
                        continue;
                    }

                    // A pseudonym is never looked up: the row loop skips it.
                    if (IsConcealed(row))
                    {
                        continue;
                    }

                    // DBLookupCache trims the key before it reaches SQL; do the same so both paths ask for one key.
                    var key = row.LookupKey?.Trim();
                    if (string.IsNullOrEmpty(key))
                    {
                        continue;
                    }

                    if (!valuesByKey.TryGetValue(key, out var values))
                    {
                        values = new List<string>(1);
                        valuesByKey.Add(key, values);
                    }
                    values.Add(value);
                }
            }

            result.DistinctKeys = valuesByKey.Count;
            if (valuesByKey.Count == 0)
            {
                return result;
            }

            var keys = new List<string>(valuesByKey.Keys);
            var batchSize = Math.Max(1, Math.Min(LookupBatchSize, DBLookupCache<TLookupType>.MaxKeysPerIdBatch));
            for (var start = 0; start < keys.Count; start += batchSize)
            {
                var chunk = keys.GetRange(start, Math.Min(batchSize, keys.Count - start));

                var pending = new List<string>(chunk.Count);
                lock (cache)
                {
                    foreach (var key in chunk)
                    {
                        foreach (var value in valuesByKey[key])
                        {
                            if (cache.GetCachedIdForName<TLookupType>(value) == null)
                            {
                                pending.Add(key);
                                break;
                            }
                        }
                    }
                }
                if (pending.Count == 0)
                {
                    continue;
                }

                var batchWatch = Stopwatch.StartNew();
                var found = await lookupCache.LoadExistingIdsAsync(pending);
                batchWatch.Stop();
                if (found == null)
                {
                    // No set-based lookup for this type: leave the whole report to the per-row path.
                    break;
                }

                result.Batches++;
                result.BatchTicks += batchWatch.ElapsedTicks;
                result.KeysRequested += pending.Count;
                lock (cache)
                {
                    foreach (var key in pending)
                    {
                        if (!found.TryGetValue(key, out var id))
                        {
                            continue;
                        }

                        result.KeysResolved++;
                        foreach (var value in valuesByKey[key])
                        {
                            cache.AddOrUpdateForName<TLookupType>(value, id);
                        }
                    }
                }
            }

            return result;
        }

        private sealed class LookupPreResolution
        {
            public long DistinctKeys;
            public long Batches;
            public long BatchTicks;
            public long KeysRequested;
            public long KeysResolved;
        }

        private static void TrackSaveStage(
            IUsageReportSaveInstrumentation instrumentation,
            string stage,
            string loaderType,
            string reportTable,
            string outcome,
            Action<Dictionary<string, double>> populateMetrics,
            string exceptionType = null,
            DateTime? reportDateUtc = null)
        {
            var point = new UsageReportSaveTelemetryPoint
            {
                Stage = stage,
                ReportId = loaderType,
                LoaderType = loaderType,
                ReportTable = reportTable,
                Outcome = outcome,
                ExceptionType = exceptionType,
                ReportDateUtc = reportDateUtc,
            };
            populateMetrics?.Invoke(point.Metrics);
            instrumentation.Track(point);
        }

        // Times are Stopwatch ticks, converted to milliseconds only by SaveLoopMetrics.WriteTo.
        private sealed class LookupResolutionStats
        {
            public long CacheHits;
            public long CacheMisses;
            public long DatabaseCalls;
            public long DuplicateConcurrentMisses;
            public long SynchronizationWaitTicks;
            public long DatabaseCallTicks;

            public void RecordHit() => CacheHits++;
            public void RecordMiss() => CacheMisses++;
            public void RecordDuplicateConcurrentMiss() => DuplicateConcurrentMisses++;
            public void AddSynchronizationWait(long ticks) => SynchronizationWaitTicks += ticks;
            public void RecordDatabaseCall(long ticks)
            {
                DatabaseCalls++;
                DatabaseCallTicks += ticks;
            }
        }

        // Every *Ticks field is a sum of Stopwatch ticks; WriteTo reports it in milliseconds under the metric's
        // existing *Ms name.
        private sealed class SaveLoopMetrics
        {
            public long InputRows;
            public long MissingLookupValueRows;
            public long ConcealedIdentityRows;
            public long DuplicateLookupRows;
            public long OutOfScopeRows;
            public long AddedRows;
            public long ChangedRows;
            public long UnchangedRows;
            public long ExistingRowLoadTicks;
            public long ScopeFilterTicks;
            public long LookupResolveTicks;
            public long DateParseTicks;
            public long ProjectionTicks;
            public long DirtyCheckTicks;
            public long LookupCacheHits;
            public long LookupCacheMisses;
            public long LookupDatabaseCalls;
            public long DuplicateConcurrentMisses;
            public long LookupSynchronizationWaitTicks;
            public long LookupDatabaseCallTicks;
            public long LookupBatchCount;
            public long LookupBatchTicks;
            public long LookupBatchKeyCount;
            public long LookupBatchResolvedCount;

            public void RecordInputRow() => InputRows++;
            public void RecordMissingLookupValue() => MissingLookupValueRows++;
            public void RecordConcealedIdentity() => ConcealedIdentityRows++;
            public void RecordDuplicateLookup() => DuplicateLookupRows++;
            public void RecordOutOfScope() => OutOfScopeRows++;
            public void RecordAdded() => AddedRows++;
            public void RecordChanged() => ChangedRows++;
            public void RecordUnchanged() => UnchangedRows++;

            public void Add(LookupResolutionStats stats)
            {
                if (stats == null) return;
                LookupCacheHits += stats.CacheHits;
                LookupCacheMisses += stats.CacheMisses;
                LookupDatabaseCalls += stats.DatabaseCalls;
                DuplicateConcurrentMisses += stats.DuplicateConcurrentMisses;
                LookupSynchronizationWaitTicks += stats.SynchronizationWaitTicks;
                LookupDatabaseCallTicks += stats.DatabaseCallTicks;
            }

            // The batches are lookup database calls too, so LookupDatabaseCallCount / LookupDatabaseCallMs and
            // LookupResolveMs stay the totals for the save; the LookupBatch* metrics say how much of it was batched.
            public void Add(LookupPreResolution preResolution, long elapsedTicks)
            {
                if (preResolution == null) return;
                LookupBatchCount += preResolution.Batches;
                LookupBatchTicks += preResolution.BatchTicks;
                LookupBatchKeyCount += preResolution.KeysRequested;
                LookupBatchResolvedCount += preResolution.KeysResolved;
                LookupDatabaseCalls += preResolution.Batches;
                LookupDatabaseCallTicks += preResolution.BatchTicks;
                LookupResolveTicks += elapsedTicks;
            }

            public void WriteTo(Dictionary<string, double> metrics, int? dateIndex)
            {
                if (dateIndex.HasValue) metrics["DateIndex"] = dateIndex.Value;
                metrics["InputRowCount"] = InputRows;
                metrics["MissingLookupValueRowCount"] = MissingLookupValueRows;
                metrics["ConcealedIdentityRowCount"] = ConcealedIdentityRows;
                metrics["DuplicateLookupRowCount"] = DuplicateLookupRows;
                metrics["OutOfScopeRowCount"] = OutOfScopeRows;
                metrics["AddedRowCount"] = AddedRows;
                metrics["ChangedRowCount"] = ChangedRows;
                metrics["UnchangedRowCount"] = UnchangedRows;
                metrics["ExistingRowLoadMs"] = TicksToMilliseconds(ExistingRowLoadTicks);
                metrics["ScopeFilterMs"] = TicksToMilliseconds(ScopeFilterTicks);
                metrics["LookupResolveMs"] = TicksToMilliseconds(LookupResolveTicks);
                metrics["DateParseMs"] = TicksToMilliseconds(DateParseTicks);
                metrics["ProjectionMs"] = TicksToMilliseconds(ProjectionTicks);
                metrics["DirtyCheckMs"] = TicksToMilliseconds(DirtyCheckTicks);
                metrics["LookupCacheHitCount"] = LookupCacheHits;
                metrics["LookupCacheMissCount"] = LookupCacheMisses;
                metrics["LookupDatabaseCallCount"] = LookupDatabaseCalls;
                metrics["DuplicateConcurrentMissCount"] = DuplicateConcurrentMisses;
                metrics["LookupSynchronizationWaitMs"] = TicksToMilliseconds(LookupSynchronizationWaitTicks);
                metrics["LookupDatabaseCallMs"] = TicksToMilliseconds(LookupDatabaseCallTicks);
                if (!dateIndex.HasValue)
                {
                    // Pre-resolution is not part of a date's row loop, so only the save totals carry it.
                    metrics["LookupBatchCount"] = LookupBatchCount;
                    metrics["LookupBatchMs"] = TicksToMilliseconds(LookupBatchTicks);
                    metrics["LookupBatchKeyCount"] = LookupBatchKeyCount;
                    metrics["LookupBatchResolvedCount"] = LookupBatchResolvedCount;
                }
            }
        }

        protected virtual Task<bool> IdInScope(string lookupId)
        {
            // Default implementation assumes all IDs are in scope
            // Override this method to filter out IDs that should not be processed
            return Task.FromResult(true);
        }

        protected abstract long CountActivity(TUserActivityUserDetail activityPage);
        protected abstract void PopulateReportSpecificMetadata(TReportDbType newRecord, TUserActivityUserDetail activityPage);

        protected int GetOptionalInt(int? i)
        {
            if (i.HasValue)
            {
                return i.Value;
            }
            return 0;
        }
    }

}
