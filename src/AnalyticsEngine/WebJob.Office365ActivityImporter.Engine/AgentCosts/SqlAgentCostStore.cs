using Common.Entities;
using Common.Entities.Entities.AgentCosts;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.AgentCosts
{
    /// <summary>
    /// Stores imported agent-cost data in SQL.
    ///
    /// Neither fact write appends. Azure re-estimates an open billing period several times a day and Microsoft restates
    /// Copilot Studio consumption as usage days settle, so both importers re-read a trailing window and replace what they
    /// stored for it: appending would multiply every restated day by the number of runs that have seen it.
    /// </summary>
    public class SqlAgentCostStore : IAgentCostStore
    {
        private readonly IAnalyticsDbContextFactory _dbContextFactory;
        private readonly ILogger _logger;

        public SqlAgentCostStore(IAnalyticsDbContextFactory dbContextFactory, ILogger logger)
        {
            _dbContextFactory = dbContextFactory ?? DefaultAnalyticsDbContextFactory.Instance;
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>
        /// Inserts or updates rows on (usage date, dimension hash), never deleting. Not what the importer uses - it replaces
        /// whole days with <see cref="ReplaceCopilotStudioCreditsAsync"/> - but kept for loading rows that are not a complete
        /// day, such as test fixtures.
        /// </summary>
        public async Task<int> UpsertCopilotStudioCreditsAsync(IReadOnlyList<CopilotStudioCreditDaily> rows)
        {
            if (rows == null || rows.Count == 0) return 0;

            using (var db = _dbContextFactory.Create())
            {
                // Manual change detection for the batch - see DisableAutoDetectChanges.
                DisableAutoDetectChanges(db);

                // Scoped to the usage-date range being written so the unique index on
                // (usage_date, dimension_hash) can seek. A lookup on the hash alone would have to scan,
                // because the hash is not the leading key column.
                var from = rows.Min(r => r.UsageDate).Date;
                var to = rows.Max(r => r.UsageDate).Date;

                var stored = await db.CopilotStudioCreditDaily
                    .Where(r => r.UsageDate >= from && r.UsageDate <= to)
                    .ToListAsync();

                var byHash = BuildIndex(stored, r => r.DimensionHash);
                var added = new List<CopilotStudioCreditDaily>();

                foreach (var row in rows)
                {
                    if (byHash.TryGetValue(row.DimensionHash, out var existing))
                    {
                        // Restated figures: overwrite the measures and the descriptive fields, but leave the
                        // identity (usage date + dimension hash) alone - it is what matched them.
                        existing.BilledCredits = row.BilledCredits;
                        existing.NonBilledCredits = row.NonBilledCredits;
                        existing.DistinctUsers = row.DistinctUsers;
                        existing.AgentName = row.AgentName;
                        existing.EnvironmentName = row.EnvironmentName;
                        existing.Harness = row.Harness;
                        existing.ImportedUtc = row.ImportedUtc;
                    }
                    else
                    {
                        added.Add(row);

                        // Indexed as well, so a duplicate within this same batch updates the pending row
                        // rather than adding a second one that would violate the unique index.
                        byHash[row.DimensionHash] = row;
                    }
                }

                db.CopilotStudioCreditDaily.AddRange(added);
                await SaveDetectedChangesAsync(db);
                return rows.Count;
            }
        }

        /// <summary>
        /// Replaces the stored Copilot Studio credit rows of every usage day that <paramref name="rows"/> holds, with exactly
        /// those rows, in one transaction. Days in the window that <paramref name="rows"/> has nothing for are not touched.
        /// </summary>
        /// <remarks>
        /// <para>Microsoft's usage report is authoritative for each day it has rows for, so such a day is replaced, not merged.
        /// That is what stops rows an earlier version derived from the deprecated per-user routes - whose feature names and
        /// slices need not match the report's - from surviving beside the report's rows for the same day and double-counting
        /// the spend.</para>
        /// <para><b>A day the report has no rows for keeps what is stored.</b> An empty report (<c>[]</c>, or a CSV with only
        /// its header) is a documented answer, but an empty answer from a preview API is not evidence enough to delete figures
        /// already imported, so it changes nothing. <paramref name="from"/> and <paramref name="to"/> only bound the rows: one
        /// outside them is a caller bug.</para>
        /// <para><b>Only ever reached with a complete report</b>: every condition under which a report is partial throws
        /// before this is called. The deletes and the inserts share one transaction, so a failure part-way leaves the
        /// previous figures in place.</para>
        /// <para><b>Cost.</b> One ranged DELETE per reported day on the (usage_date, dimension_hash) index, then the inserts.
        /// Rows scale with agents x features x days - not with users - so a 28-day window of a tenant with 500 active agents
        /// and 5 features is about 70,000 rows. Change detection runs once for the batch, never per row (see
        /// <see cref="DisableAutoDetectChanges"/>).</para>
        /// </remarks>
        public async Task<int> ReplaceCopilotStudioCreditsAsync(IReadOnlyList<CopilotStudioCreditDaily> rows, DateTime from, DateTime to)
        {
            var incoming = rows ?? new List<CopilotStudioCreditDaily>();
            var windowFrom = from.Date;
            var windowTo = to.Date;
            if (windowTo < windowFrom) throw new ArgumentException("The window ends before it starts.", nameof(to));
            if (incoming.Any(r => r.UsageDate.Date < windowFrom || r.UsageDate.Date > windowTo))
            {
                throw new ArgumentException("Every row must fall inside the window it replaces.", nameof(rows));
            }

            var days = incoming.Select(r => r.UsageDate.Date).Distinct().OrderBy(d => d).ToList();
            if (days.Count == 0)
            {
                _logger.LogInformation($"Copilot Studio credits: Microsoft's usage report had no rows for {windowFrom:yyyy-MM-dd}.."
                    + $"{windowTo:yyyy-MM-dd}, so nothing stored was changed.");
                return 0;
            }

            using (var db = _dbContextFactory.Create())
            {
                DisableAutoDetectChanges(db);
                db.Database.CommandTimeout = 600;

                using (var transaction = db.Database.BeginTransaction())
                {
                    var removed = 0;
                    foreach (var day in days)
                    {
                        removed += await db.Database.ExecuteSqlCommandAsync(
                            "DELETE FROM dbo.copilot_studio_credit_daily WHERE usage_date >= @p0 AND usage_date < @p1;",
                            day, day.AddDays(1));
                    }

                    db.CopilotStudioCreditDaily.AddRange(incoming);
                    await SaveDetectedChangesAsync(db);
                    transaction.Commit();

                    _logger.LogInformation($"Copilot Studio credits: replaced {removed:N0} stored row(s) on the {days.Count:N0} day(s) "
                        + $"Microsoft's usage report has for {windowFrom:yyyy-MM-dd}..{windowTo:yyyy-MM-dd} with {incoming.Count:N0} "
                        + "row(s); days it has nothing for keep what was stored.");
                }

                return incoming.Count;
            }
        }

        public async Task<int> UpsertAzureCostsAsync(IReadOnlyList<AzureCostDaily> rows)
        {
            return await ReplaceAzureCostsAsync(rows, scope: null, from: null, to: null);
        }

        /// <summary>
        /// Replaces the stored Azure costs for one scope and window with exactly what the query returned.
        /// </summary>
        /// <remarks>
        /// <para>A Cost Management query result is a <b>complete snapshot</b> of that scope and window, not a
        /// delta - so anything previously stored for the same scope and window that is no longer returned is
        /// no longer true, and leaving it behind overstates spend.</para>
        /// <para>This matters because the meter filter and the grouping are both configurable and are
        /// expected to change: the documented workflow is to import unfiltered, look at the data, then
        /// narrow the filter. Without a replace, narrowing the filter leaves the old wider rows in place, and
        /// changing the grouping re-imports the same money under different hashes - doubling the total. Both
        /// look like a real increase in spend.</para>
        /// <para><b>This deletes stored rows, so it must only ever be reached on a COMPLETE read.</b> Every
        /// partial-read condition in <c>AzureCostManagementSource</c> throws
        /// <c>AgentCostIncompleteReadException</c> rather than returning what it has, precisely so a
        /// truncated response can never reach this method and delete the rows its missing pages would have
        /// supplied.</para>
        /// <para>The deletion is scoped by <c>Scope</c> as well as the window, so one subscription's import
        /// can never remove another's rows. Passing a null scope skips the deletion and upserts only, which
        /// is what the interface's <see cref="UpsertAzureCostsAsync"/> does.</para>
        /// </remarks>
        public async Task<int> ReplaceAzureCostsAsync(IReadOnlyList<AzureCostDaily> rows, string scope, DateTime? from, DateTime? to)
        {
            var incoming = rows ?? new List<AzureCostDaily>();

            // NOT an early return on an empty list. "The query now matches nothing" is a real result that has
            // to remove what was there before, and returning early would leave the old rows for ever.
            if (incoming.Count == 0 && string.IsNullOrEmpty(scope)) return 0;

            using (var db = _dbContextFactory.Create())
            {
                // Manual change detection for the batch - see DisableAutoDetectChanges. This is the method
                // that meets the biggest batches: an unfiltered subscription import is one row per resource,
                // meter and day, easily 10^5 rows for a window.
                DisableAutoDetectChanges(db);

                DateTime windowFrom, windowTo;
                if (from.HasValue && to.HasValue)
                {
                    windowFrom = from.Value.Date;
                    windowTo = to.Value.Date;
                }
                else if (incoming.Count > 0)
                {
                    windowFrom = incoming.Min(r => r.UsageDate).Date;
                    windowTo = incoming.Max(r => r.UsageDate).Date;
                }
                else
                {
                    return 0;
                }

                var storedQuery = db.AzureCostDaily.Where(r => r.UsageDate >= windowFrom && r.UsageDate <= windowTo);
                if (!string.IsNullOrEmpty(scope))
                {
                    storedQuery = storedQuery.Where(r => r.Scope == scope);
                }

                var stored = await storedQuery.ToListAsync();
                var byHash = BuildIndex(stored, r => r.RowHash);
                var incomingHashes = new HashSet<string>(incoming.Select(r => r.RowHash), StringComparer.Ordinal);
                var added = new List<AzureCostDaily>();

                foreach (var row in incoming)
                {
                    if (byHash.TryGetValue(row.RowHash, out var existing))
                    {
                        existing.Cost = row.Cost;
                        existing.Quantity = row.Quantity;
                        existing.IsEstimated = row.IsEstimated;
                        existing.ImportedUtc = row.ImportedUtc;
                    }
                    else
                    {
                        added.Add(row);
                        byHash[row.RowHash] = row;
                    }
                }

                db.AzureCostDaily.AddRange(added);

                if (!string.IsNullOrEmpty(scope))
                {
                    var superseded = stored.Where(r => !incomingHashes.Contains(r.RowHash)).ToList();
                    if (superseded.Count > 0)
                    {
                        db.AzureCostDaily.RemoveRange(superseded);
                        _logger.LogInformation($"Azure costs for scope '{scope}': removed {superseded.Count:N0} row(s) "
                            + $"for {windowFrom:yyyy-MM-dd}..{windowTo:yyyy-MM-dd} that the latest query no longer "
                            + "returns. This is expected after a meter-filter or grouping change.");
                    }
                }

                await SaveDetectedChangesAsync(db);
                return incoming.Count;
            }
        }

        public async Task SaveCapacitySnapshotAsync(CopilotStudioCreditCapacity snapshot)
        {
            if (snapshot == null) return;

            using (var db = _dbContextFactory.Create())
            {
                db.CopilotStudioCreditCapacity.Add(snapshot);
                await db.SaveChangesAsync();
            }
        }

        public async Task SaveImportLogAsync(AgentCostImportLog log)
        {
            if (log == null) return;

            using (var db = _dbContextFactory.Create())
            {
                // Truncate defensively: Error carries an API response fragment, and an over-length value
                // would throw on SaveChanges - losing the very diagnostic the row exists to record.
                if (log.Error != null && log.Error.Length > 1000)
                {
                    log.Error = log.Error.Substring(0, 1000);
                }

                db.AgentCostImportLogs.Add(log);
                await db.SaveChangesAsync();
            }
        }

        /// <summary>
        /// Switches a batch write to manual change detection.
        /// </summary>
        /// <remarks>
        /// EF6 runs <c>DetectChanges</c> over EVERY tracked entity on each <c>Add</c> while
        /// <c>AutoDetectChangesEnabled</c> is on, so adding N rows on top of the tracked stored window costs
        /// O(N^2). That is invisible for a filtered Copilot import of a few hundred rows and minutes to hours
        /// for the documented unfiltered first run of a busy subscription, inside the importer cycle.
        /// Measured on LocalDB with synthetic Azure cost rows: 5,000 rows took 23.2 s before and 6.7 s after;
        /// 20,000 rows took 167 s before and 28 s after. The old add loop alone went from 15 s to 140 s for
        /// 4x the rows, which is the quadratic term.
        /// <see cref="SaveDetectedChangesAsync"/> runs detection exactly once, so the in-place updates to
        /// already-stored rows are still saved.
        /// </remarks>
        private static void DisableAutoDetectChanges(DbContext db)
        {
            db.Configuration.AutoDetectChangesEnabled = false;
        }

        /// <summary>
        /// Detects the batch's changes once, then saves. Required after <see cref="DisableAutoDetectChanges"/>:
        /// with automatic detection off, <c>SaveChanges</c> no longer looks for modified properties itself,
        /// and every restated figure would be silently dropped.
        /// </summary>
        private static Task<int> SaveDetectedChangesAsync(DbContext db)
        {
            db.ChangeTracker.DetectChanges();
            return db.SaveChangesAsync();
        }

        /// <summary>
        /// Indexes already-stored rows by their hash. Ordinal comparison, because the hash is hex produced by
        /// this product rather than user text. A duplicate hash keeps the first row: the unique index makes
        /// that impossible in a healthy database, and if one somehow exists, updating an arbitrary one of the
        /// pair is no better than updating the first consistently.
        /// </summary>
        private static Dictionary<string, T> BuildIndex<T>(IEnumerable<T> rows, Func<T, string> hashSelector)
        {
            var index = new Dictionary<string, T>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var hash = hashSelector(row);
                if (!string.IsNullOrEmpty(hash) && !index.ContainsKey(hash))
                {
                    index.Add(hash, row);
                }
            }
            return index;
        }
    }
}
