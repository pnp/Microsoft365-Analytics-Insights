using Common.Entities.Entities.AgentCosts;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;

namespace Common.Entities.AgentCosts
{
    /// <summary>
    /// EF-backed <see cref="IAgentCostReportStore"/>.
    ///
    /// Every query is bounded by the usage-date window first, which the unique indexes on
    /// <c>(usage_date, dimension_hash)</c> and <c>(usage_date, row_hash)</c> let SQL Server seek. Aggregation
    /// happens in SQL rather than in memory: on a busy tenant the granular table gains thousands of rows a
    /// day, and materialising a year of them to sum in C# would be the one thing that makes this page slow.
    /// </summary>
    public class SqlAgentCostReportStore : IAgentCostReportStore
    {
        /// <summary>
        /// Hard ceiling on a page of granular rows. The detail grid is meant for drilling into a filtered
        /// slice, not for exporting the whole table through the browser.
        /// </summary>
        public const int MaxPageSize = 500;

        /// <summary>The most agents, environments and features the report's pickers offer: the biggest spenders in the window.</summary>
        internal const int MaxAgentOptions = 500;

        internal const int MaxEnvironmentOptions = 500;

        internal const int MaxFeatureOptions = 200;

        private readonly IAnalyticsDbContextFactory _dbContextFactory;

        public SqlAgentCostReportStore(IAnalyticsDbContextFactory dbContextFactory = null)
        {
            _dbContextFactory = dbContextFactory ?? DefaultAnalyticsDbContextFactory.Instance;
        }

        public async Task<AgentCostAvailability> GetAvailabilityAsync(bool copilotStudioCreditsEnabled, bool azureCostsEnabled)
        {
            var result = new AgentCostAvailability
            {
                CopilotStudioCreditsEnabled = copilotStudioCreditsEnabled,
                AzureCostsEnabled = azureCostsEnabled,
            };

            using (var db = _dbContextFactory.Create())
            {
                result.HasCopilotStudioCreditData = await db.CopilotStudioCreditDaily.AnyAsync();
                result.HasPerUserCreditData = await db.CopilotStudioCreditUserDaily.AnyAsync();
                result.HasAzureCostData = await db.AzureCostDaily.AnyAsync();

                if (result.HasAzureCostData)
                {
                    // Which Azure dimensions were actually captured depends on the configured grouping, and
                    // Cost Management only allows two of them per query - so the rest are null and a pivot on
                    // them would be a dead end. Read it from the data rather than assuming.
                    result.AzureDimensionsWithData = await GetPopulatedAzureDimensionsAsync(db);
                }

                if (result.HasCopilotStudioCreditData)
                {
                    result.EarliestUsageDate = await db.CopilotStudioCreditDaily.MinAsync(r => (DateTime?)r.UsageDate);
                    result.LatestUsageDate = await db.CopilotStudioCreditDaily.MaxAsync(r => (DateTime?)r.UsageDate);

                    // Same reasoning as the Azure dimensions: Microsoft fills the per-agent metadata
                    // sparsely, so which pivots can answer anything has to be read from the data.
                    result.CreditDimensionsWithData = await GetPopulatedCreditDimensionsAsync(db);
                }

                var creditLog = await LatestLogAsync(db, AgentCostImportNames.CopilotStudioCredits);
                if (creditLog != null)
                {
                    result.CopilotStudioCreditsLastImportUtc = creditLog.ImportedUtc;

                    // "No delegated connection" is a state to act on, not a failure.
                    if (creditLog.Error == AgentCostImportNames.ConnectionRequired)
                    {
                        result.CopilotStudioConnectionRequired = true;
                    }
                    else
                    {
                        result.CopilotStudioCreditsLastError = creditLog.Error;
                        result.CopilotStudioCreditsHasRunCleanly = string.IsNullOrEmpty(creditLog.Error);
                    }
                }

                // The per-user and capacity imports are separate runs with their own failure modes: the
                // per-user read can fail while the per-agent derivation succeeds, or the reverse. Reading only
                // one log would leave that invisible and let stale rows look current.
                var userLog = await LatestLogAsync(db, AgentCostImportNames.CopilotStudioUserCredits);
                if (userLog != null)
                {
                    result.PerUserCreditsLastImportUtc = userLog.ImportedUtc;
                    result.PerUserCreditsLastError = userLog.Error == AgentCostImportNames.ConnectionRequired ? null : userLog.Error;
                }

                var capacityLog = await LatestLogAsync(db, AgentCostImportNames.CopilotStudioCapacity);
                if (capacityLog != null)
                {
                    result.CapacityLastError = capacityLog.Error;
                }

                var azureLog = await LatestLogAsync(db, AgentCostImportNames.AzureCostManagement);
                if (azureLog != null)
                {
                    result.AzureCostsLastImportUtc = azureLog.ImportedUtc;
                    result.AzureCostsLastError = azureLog.Error;
                    result.AzureCostsHaveRunCleanly = string.IsNullOrEmpty(azureLog.Error);
                }
            }

            AddMessages(result);
            return result;
        }

        /// <summary>
        /// The plain-English notes shown above the report. Separate and pure so the wording - which is the
        /// part an admin actually reads - can be asserted in a test.
        /// </summary>
        internal static void AddMessages(AgentCostAvailability result)
        {
            if (!result.CopilotStudioCreditsEnabled && !result.AzureCostsEnabled)
            {
                result.Messages.Add("Neither agent cost import is switched on. Ask whoever installed the product to tick "
                    + "\"Copilot Studio credits\" and/or \"Azure costs\" in the installer.");
            }

            if (result.CopilotStudioCreditsEnabled && result.CopilotStudioConnectionRequired)
            {
                result.Messages.Add("Copilot Studio usage isn't being imported because no billing administrator is connected. "
                    + "Microsoft only lets a signed-in administrator read it. Connect one in Administration > "
                    + "Copilot Studio billing connection. Capacity figures are unaffected.");
            }
            else if (result.CopilotStudioCreditsEnabled && !result.HasCopilotStudioCreditData)
            {
                if (!string.IsNullOrEmpty(result.CopilotStudioCreditsLastError))
                {
                    result.Messages.Add("The Copilot Studio credit import is switched on but is failing. If the error says "
                        + "access was refused, reconnect the administrator in Administration > Copilot Studio billing "
                        + "connection. The error was: "
                        + result.CopilotStudioCreditsLastError);
                }
                else if (result.CopilotStudioCreditsHasRunCleanly)
                {
                    // A tenant with no Copilot Studio agents gets a perfectly successful, empty result. Without
                    // this branch it would be told to "allow a cycle" for ever.
                    result.Messages.Add("The Copilot Studio credit import ran successfully but found no billed agent "
                        + "usage. That is the expected result for a tenant with no Copilot Studio agents, or none that "
                        + "have consumed credits yet.");
                }
                else
                {
                    result.Messages.Add("The Copilot Studio credit import is switched on but has not stored anything "
                        + "yet. It runs once a day, so allow a cycle before expecting figures.");
                }
            }

            if (result.AzureCostsEnabled && !result.HasAzureCostData)            {
                if (!string.IsNullOrEmpty(result.AzureCostsLastError))
                {
                    result.Messages.Add("The Azure cost import is switched on but is failing: " + result.AzureCostsLastError);
                }
                else if (result.AzureCostsHaveRunCleanly)
                {
                    result.Messages.Add("The Azure cost import ran successfully but the query matched no spend. Check "
                        + "the meter filter against a cost export from the same scope - a filter that matches nothing "
                        + "looks exactly like having no spend.");
                }
                else
                {
                    result.Messages.Add("The Azure cost import is switched on but has not stored anything yet. Check "
                        + "that a scope is set and allow a cycle before expecting figures.");
                }
            }

            // The per-user read is a separate run and fails separately. Surfaced only when the per-agent side
            // is working, so an authorisation problem that stops everything is reported once, not twice.
            if (result.CopilotStudioCreditsEnabled
                && string.IsNullOrEmpty(result.CopilotStudioCreditsLastError)
                && !string.IsNullOrEmpty(result.PerUserCreditsLastError))
            {
                result.Messages.Add("The per-person Copilot Studio figures are not updating: "
                    + result.PerUserCreditsLastError
                    + " The per-agent figures above are unaffected, but anything shown per person may be out of date.");
            }

            if (result.CopilotStudioCreditsEnabled
                && string.IsNullOrEmpty(result.CopilotStudioCreditsLastError)
                && !string.IsNullOrEmpty(result.CapacityLastError))
            {
                result.Messages.Add("The Copilot Credits capacity snapshot is not updating: " + result.CapacityLastError
                    + " Any remaining-capacity figure shown may be out of date.");
            }

            // The most important caveat on this page, and the reason the two credit views do not add up.
            result.Messages.Add("Copilot Studio per-agent figures are built from each person's own consumption, which is "
                + "what Microsoft's permitted APIs expose, so they cover only consumption Microsoft attributes to a "
                + "person. The tenant's total consumed credits on the capacity view is the authoritative total. The "
                + "per-agent user counts are how many different people used an agent - those cannot be added together, "
                + "because the same person appears under every agent they used.");

            result.Messages.Add("Azure costs cannot be attributed to individual people. Azure bills by resource, and no "
                + "Azure billing report - including the full cost export - records who caused a charge.");

            result.Messages.Add("Azure costs are estimates until Microsoft closes the billing period, which can take a "
                + "few days after month end. Figures marked as estimates can still change.");
        }

        private static async Task<AgentCostImportLog> LatestLogAsync(AnalyticsEntitiesContext db, string importName)
        {
            return await db.AgentCostImportLogs
                .Where(l => l.ImportName == importName)
                .OrderByDescending(l => l.ImportedUtc)
                .FirstOrDefaultAsync();
        }

        /// <summary>
        /// The Azure breakdown dimensions that have at least one non-null value stored.
        /// </summary>
        private static async Task<List<string>> GetPopulatedAzureDimensionsAsync(AnalyticsEntitiesContext db)
        {
            var populated = new List<string>();
            var rows = db.AzureCostDaily;

            if (await rows.AnyAsync(r => r.MeterName != null)) populated.Add(AzureCostDimensions.Meter);
            if (await rows.AnyAsync(r => r.ServiceName != null)) populated.Add(AzureCostDimensions.Service);
            if (await rows.AnyAsync(r => r.MeterCategory != null)) populated.Add(AzureCostDimensions.MeterCategory);
            if (await rows.AnyAsync(r => r.ResourceId != null)) populated.Add(AzureCostDimensions.Resource);
            if (await rows.AnyAsync(r => r.ResourceGroup != null)) populated.Add(AzureCostDimensions.ResourceGroup);
            if (await rows.AnyAsync(r => r.SubscriptionId != null)) populated.Add(AzureCostDimensions.Subscription);
            if (await rows.AnyAsync(r => r.TagValue != null)) populated.Add(AzureCostDimensions.Tag);

            return populated;
        }

        /// <summary>
        /// The credit breakdown dimensions that have at least one non-null value stored.
        /// </summary>
        /// <remarks>
        /// Harness is treated as present only when something was actually classified: every row carries a
        /// harness string, but <c>NotAssessed</c> and <c>Unknown</c> both mean "could not tell", and a pivot
        /// whose only bucket is "we could not tell" is a dead end dressed up as an answer.
        /// </remarks>
        private static async Task<List<string>> GetPopulatedCreditDimensionsAsync(AnalyticsEntitiesContext db)
        {
            var populated = new List<string>();
            var rows = db.CopilotStudioCreditDaily;

            if (await rows.AnyAsync(r => r.AgentId != null)) populated.Add(AgentCostDimensions.Agent);
            if (await rows.AnyAsync(r => r.EnvironmentId != null)) populated.Add(AgentCostDimensions.Environment);
            if (await rows.AnyAsync(r => r.FeatureName != null)) populated.Add(AgentCostDimensions.Feature);

            if (await rows.AnyAsync(r => r.Harness != null
                    && r.Harness != CopilotStudioHarness.NotAssessed
                    && r.Harness != CopilotStudioHarness.Unknown))
            {
                populated.Add(AgentCostDimensions.Harness);
            }

            return populated;
        }

        public async Task<AgentCostSummary> GetSummaryAsync(AgentCostQuery query)
        {
            var summary = new AgentCostSummary { MinPeoplePerSlice = query.MinPeoplePerSlice };

            using (var db = _dbContextFactory.Create())
            using (db.Database.BeginTransaction(System.Data.IsolationLevel.Serializable))
            {
                var credits = Filter(db.CopilotStudioCreditDaily, query);
                summary.SmallSlicesWithheld = await AnySlicesWithheldAsync(db, query);

                if (await credits.AnyAsync())
                {
                    // One round trip for the additive measures. The nullable Sum overloads matter: EF
                    // translates Sum over an empty set to SQL NULL, and the non-nullable overload throws
                    // rather than returning zero.
                    summary.BilledCredits = await credits.SumAsync(r => (decimal?)r.BilledCredits) ?? 0m;
                    summary.NonBilledCredits = await credits.SumAsync(r => r.NonBilledCredits) ?? 0m;

                    // A row with no agent or no environment is not one more agent or environment: DISTINCT counts NULL
                    // as a value of its own, so it is left out before counting.
                    summary.DistinctAgents = await credits.Where(r => r.AgentId != null).Select(r => r.AgentId).Distinct().CountAsync();
                    summary.DistinctEnvironments = await credits.Where(r => r.EnvironmentId != null).Select(r => r.EnvironmentId).Distinct().CountAsync();
                    summary.DaysWithUsage = await credits.Select(r => r.UsageDate).Distinct().CountAsync();

                    // MAX, never SUM - the counts overlap across slices. See the model docs.
                    summary.PeakDistinctUsersOnASlice = await credits.MaxAsync(r => r.DistinctUsers);

                    summary.UnclassifiedHarnessCredits = await credits
                        .Where(r => r.Harness == CopilotStudioHarness.Unknown || r.Harness == CopilotStudioHarness.NotAssessed)
                        .SumAsync(r => (decimal?)r.BilledCredits) ?? 0m;
                }
                else if (summary.SmallSlicesWithheld)
                {
                    // Something was billed, but only on slices of too few people: withheld, which a zero would hide.
                    summary.Withheld = true;
                    summary.BilledCredits = null;
                    summary.NonBilledCredits = null;
                    summary.DistinctAgents = null;
                    summary.DistinctEnvironments = null;
                    summary.DaysWithUsage = null;
                    summary.UnclassifiedHarnessCredits = null;
                }

                // Latest capacity snapshot regardless of the window: it is a point-in-time tenant total, and
                // an admin wants today's headroom, not headroom as at the end of an arbitrary report window.
                var capacity = await db.CopilotStudioCreditCapacity
                    .OrderByDescending(c => c.SnapshotUtc)
                    .FirstOrDefaultAsync();

                if (capacity != null)
                {
                    summary.Capacity = new CopilotCapacitySnapshot
                    {
                        SnapshotUtc = capacity.SnapshotUtc,
                        ConsumptionAsOf = capacity.ConsumptionAsOf,
                        Entitled = capacity.Entitled,
                        Consumed = capacity.Consumed,
                        ConsumptionType = capacity.ConsumptionType,
                        Allocated = capacity.Allocated,
                        Available = capacity.Available,
                        PayAsYouGoConsumed = capacity.PayAsYouGoConsumed,
                        Status = capacity.Status,
                    };
                }

                summary.AzureCostsWithheld = await HasAmbiguousAzureScopesAsync(db, query);
                if (summary.AzureCostsWithheld) return summary;

                // Grouped by currency and never added up: a tenant billed in more than one currency has no
                // meaningful single total without an exchange rate we do not hold.
                //
                // Grouped by meter and tag as well, purely so the quantity can be judged. Quantities of
                // different meters are different UNITS - credits, GB, hours, operations - so summing them
                // produces a number that means nothing. Measured on a real subscription the naive sum came to
                // "5,342,761 metered units", which is worse than showing nothing at all.
                var azureRaw = await db.AzureCostDaily
                    .Where(r => r.UsageDate >= query.FromUtc && r.UsageDate <= query.ToUtc)
                    .GroupBy(r => new { r.Currency, r.MeterName, r.TagValue })
                    .Select(g => new
                    {
                        g.Key.Currency,
                        Cost = g.Sum(r => (decimal?)r.Cost),
                        Quantity = g.Sum(r => r.Quantity),
                        AnyEstimated = g.Any(r => r.IsEstimated),
                    })
                    .ToListAsync();

                summary.AzureCost = azureRaw
                    .GroupBy(a => a.Currency, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new AzureCostByCurrency
                    {
                        Currency = g.Key,
                        Cost = g.Sum(a => a.Cost ?? 0m),

                        // Only when a single meter/tag combination contributes, so the unit is unambiguous.
                        // On an unfiltered subscription import that is null; on an import narrowed to the
                        // Copilot Credits meter it is the credit count, which is the figure worth showing.
                        Quantity = g.Count() == 1 ? g.First().Quantity : null,
                        IncludesEstimates = g.Any(a => a.AnyEstimated),
                    })
                    .OrderByDescending(a => a.Cost)
                    .ToList();
            }

            return summary;
        }

        public async Task<List<AgentCostDailyPoint>> GetDailyTrendAsync(AgentCostQuery query)
        {
            using (var db = _dbContextFactory.Create())
            {
                var rows = await Filter(db.CopilotStudioCreditDaily, query)
                    .GroupBy(r => r.UsageDate)
                    .Select(g => new
                    {
                        Date = g.Key,
                        Billed = g.Sum(r => (decimal?)r.BilledCredits),
                        NonBilled = g.Sum(r => r.NonBilledCredits),
                    })
                    .ToListAsync();

                return rows
                    .Select(r => new AgentCostDailyPoint
                    {
                        Date = r.Date,
                        BilledCredits = r.Billed ?? 0m,
                        NonBilledCredits = r.NonBilled ?? 0m,
                    })
                    .OrderBy(r => r.Date)
                    .ToList();
            }
        }

        public async Task<List<AgentCostBreakdownRow>> GetBreakdownAsync(AgentCostQuery query, string dimension, int top)
        {
            if (!AgentCostDimensions.IsValid(dimension))
            {
                throw new ArgumentException($"'{dimension}' is not a supported breakdown dimension.", nameof(dimension));
            }

            top = top <= 0 ? 20 : Math.Min(top, 200);

            using (var db = _dbContextFactory.Create())
            {
                var keyed = Keyed(Filter(db.CopilotStudioCreditDaily, query), dimension, out var named);

                var grouped = await keyed
                    .GroupBy(k => k.Key)
                    .Select(g => new
                    {
                        Key = g.Key,
                        Billed = g.Sum(k => (decimal?)k.Row.BilledCredits),
                        NonBilled = g.Sum(k => k.Row.NonBilledCredits),
                        ActiveDays = g.Select(k => k.Row.UsageDate).Distinct().Count(),
                        PeakUsers = g.Max(k => k.Row.DistinctUsers),
                    })
                    .OrderByDescending(g => g.Billed)
                    .ThenBy(g => g.Key)
                    .Take(top)
                    .ToListAsync();

                var labels = named
                    ? await LatestLabelsAsync(keyed, grouped.Select(g => g.Key).ToList())
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                var rows = grouped
                    .Select(g => new AgentCostBreakdownRow
                    {
                        Key = g.Key,
                        Label = g.Key != null && labels.TryGetValue(g.Key, out var label) ? label : g.Key,
                        BilledCredits = g.Billed ?? 0m,
                        NonBilledCredits = g.NonBilled ?? 0m,
                        ActiveDays = g.ActiveDays,
                        PeakDistinctUsers = g.PeakUsers,
                    })
                    .ToList();

                if (query.MinPeoplePerSlice.HasValue)
                {
                    // The groups none of whose slices has enough people are in no row above - their slices were left out
                    // before grouping - so they are counted here, by the busiest slice of each, and given one row without
                    // figures. MAX skips a slice with no count, so a group of only such slices counts too.
                    var min = query.MinPeoplePerSlice.Value;
                    var withheld = await Keyed(Narrowed(db.CopilotStudioCreditDaily, query), dimension, out _)
                        .GroupBy(k => k.Key)
                        .Select(g => g.Max(k => k.Row.DistinctUsers))
                        .CountAsync(peak => peak == null || peak < min);
                    if (withheld > 0) rows.Add(AgentCostBreakdownRow.WithheldGroups(withheld));
                }

                return rows;
            }
        }

        /// <summary>
        /// The slices projected to (key, label) for one breakdown dimension, so the grouping is one expression per dimension
        /// rather than four near-identical GroupBy blocks. The label is only meaningful for the two dimensions that have a
        /// display name (<paramref name="named"/>); elsewhere it repeats the key.
        /// </summary>
        private static IQueryable<KeyedRow> Keyed(IQueryable<CopilotStudioCreditDaily> slices, string dimension, out bool named)
        {
            switch (dimension.ToLowerInvariant())
            {
                case AgentCostDimensions.Environment:
                    named = true;
                    return slices.Select(r => new KeyedRow { Key = r.EnvironmentId, Label = r.EnvironmentName, Row = r });
                case AgentCostDimensions.Harness:
                    named = false;
                    return slices.Select(r => new KeyedRow { Key = r.Harness, Label = r.Harness, Row = r });
                case AgentCostDimensions.Feature:
                    named = false;
                    return slices.Select(r => new KeyedRow { Key = r.FeatureName, Label = r.FeatureName, Row = r });
                default:
                    named = true;
                    return slices.Select(r => new KeyedRow { Key = r.AgentId, Label = r.AgentName, Row = r });
            }
        }

        public async Task<AgentCostDetailPage> GetDetailAsync(AgentCostQuery query)
        {
            var page = Math.Max(1, query.Page);
            var pageSize = query.PageSize <= 0 ? 50 : Math.Min(query.PageSize, MaxPageSize);

            using (var db = _dbContextFactory.Create())
            {
                var filtered = Filter(db.CopilotStudioCreditDaily, query);

                var total = await filtered.CountAsync();
                var ascending = string.Equals(query.Direction, "asc", StringComparison.OrdinalIgnoreCase);

                IOrderedQueryable<CopilotStudioCreditDaily> ordered;
                switch ((query.Sort ?? "credits").ToLowerInvariant())
                {
                    case "date":
                        ordered = ascending ? filtered.OrderBy(r => r.UsageDate) : filtered.OrderByDescending(r => r.UsageDate);
                        break;
                    case "agent":
                        ordered = ascending ? filtered.OrderBy(r => r.AgentName) : filtered.OrderByDescending(r => r.AgentName);
                        break;
                    case "feature":
                        ordered = ascending ? filtered.OrderBy(r => r.FeatureName) : filtered.OrderByDescending(r => r.FeatureName);
                        break;
                    case "users":
                        ordered = ascending ? filtered.OrderBy(r => r.DistinctUsers) : filtered.OrderByDescending(r => r.DistinctUsers);
                        break;
                    default:
                        ordered = ascending ? filtered.OrderBy(r => r.BilledCredits) : filtered.OrderByDescending(r => r.BilledCredits);
                        break;
                }

                // Id is the tie-breaker on every sort. Without it SQL Server may return a different ordering
                // for equal keys on each call, which makes paging drop and repeat rows.
                var rows = await ordered.ThenBy(r => r.ID)
                    .Skip((page - 1) * pageSize)
                    .Take(pageSize)
                    .Select(r => new AgentCostDetailRow
                    {
                        UsageDate = r.UsageDate,
                        EnvironmentId = r.EnvironmentId,
                        EnvironmentName = r.EnvironmentName,
                        AgentId = r.AgentId,
                        AgentName = r.AgentName,
                        Harness = r.Harness,
                        FeatureName = r.FeatureName,
                        BilledCredits = r.BilledCredits,
                        NonBilledCredits = r.NonBilledCredits,
                        DistinctUsers = r.DistinctUsers,
                    })
                    .ToListAsync();

                return new AgentCostDetailPage
                {
                    Rows = rows,
                    TotalRows = total,
                    Page = page,
                    PageSize = pageSize,
                    MinPeoplePerSlice = query.MinPeoplePerSlice,
                    SmallSlicesWithheld = await AnySlicesWithheldAsync(db, query),
                };
            }
        }

        private static async Task<bool> HasAmbiguousAzureScopesAsync(AnalyticsEntitiesContext db, AgentCostQuery query)
        {
            // Callers hold a serializable read transaction so an import cannot add overlapping scopes before the SUM.
            // Read scope/day metadata, not charge rows. Binary comparison plus length preserves legacy case,
            // slash and whitespace aliases that a case-insensitive SQL DISTINCT would silently collapse.
            var scopeDays = await db.Database.SqlQuery<AzureScopeDay>(@"
SELECT DISTINCT usage_date AS UsageDate, scope COLLATE Latin1_General_100_BIN2 AS Scope,
       DATALENGTH(scope) AS ScopeLength
FROM dbo.azure_cost_daily
WHERE usage_date >= @p0 AND usage_date <= @p1", query.FromUtc, query.ToUtc).ToListAsync();

            return scopeDays.GroupBy(r => r.UsageDate.Date)
                .Any(day => AzureCostScopePolicy.HasAmbiguousScopes(day.Select(r => r.Scope)));
        }

        private sealed class AzureScopeDay
        {
            public DateTime UsageDate { get; set; }
            public string Scope { get; set; }
            public int? ScopeLength { get; set; }
        }

        public async Task<List<AzureCostBreakdownRow>> GetAzureBreakdownAsync(AgentCostQuery query, string dimension, int top)
        {
            if (!AzureCostDimensions.IsValid(dimension))
            {
                throw new ArgumentException($"'{dimension}' is not a supported Azure breakdown dimension.", nameof(dimension));
            }

            top = top <= 0 ? 20 : Math.Min(top, 200);

            using (var db = _dbContextFactory.Create())
            using (db.Database.BeginTransaction(System.Data.IsolationLevel.Serializable))
            {
                if (await HasAmbiguousAzureScopesAsync(db, query)) throw new AzureCostScopeConflictException();
                var filtered = db.AzureCostDaily.Where(r => r.UsageDate >= query.FromUtc && r.UsageDate <= query.ToUtc);

                IQueryable<AzureKeyedRow> keyed;
                switch (dimension.ToLowerInvariant())
                {
                    case AzureCostDimensions.Service:
                        keyed = filtered.Select(r => new AzureKeyedRow { Key = r.ServiceName, Row = r });
                        break;
                    case AzureCostDimensions.MeterCategory:
                        keyed = filtered.Select(r => new AzureKeyedRow { Key = r.MeterCategory, Row = r });
                        break;
                    case AzureCostDimensions.Resource:
                        keyed = filtered.Select(r => new AzureKeyedRow { Key = r.ResourceId, Row = r });
                        break;
                    case AzureCostDimensions.ResourceGroup:
                        keyed = filtered.Select(r => new AzureKeyedRow { Key = r.ResourceGroup, Row = r });
                        break;
                    case AzureCostDimensions.Subscription:
                        keyed = filtered.Select(r => new AzureKeyedRow { Key = r.SubscriptionId, Row = r });
                        break;
                    case AzureCostDimensions.Tag:
                        keyed = filtered.Select(r => new AzureKeyedRow { Key = r.TagValue, Row = r });
                        break;
                    default:
                        keyed = filtered.Select(r => new AzureKeyedRow { Key = r.MeterName, Row = r });
                        break;
                }

                // Currency is part of the grouping key, not an aggregate: costs in different currencies are
                // different quantities and adding them would produce a number that means nothing.
                var grouped = await keyed
                    .GroupBy(k => new { k.Key, k.Row.Currency })
                    .Select(g => new
                    {
                        g.Key.Key,
                        g.Key.Currency,
                        Cost = g.Sum(k => (decimal?)k.Row.Cost),
                        Quantity = g.Sum(k => k.Row.Quantity),
                        AnyEstimated = g.Any(k => k.Row.IsEstimated),
                    })
                    .ToListAsync();

                // Top N is taken PER CURRENCY, in memory, rather than by ordering the whole set by raw cost.
                // Ordering across currencies compares numbers that are not comparable: on a tenant billed in
                // both JPY and USD, a trivial yen charge outranks a large dollar one purely because the
                // number is bigger, and the "top" list becomes nonsense. There are only ever a handful of
                // billing currencies, so grouping them here is cheap.
                return grouped
                    .GroupBy(g => g.Currency, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(currencyGroup => currencyGroup.Sum(g => g.Cost ?? 0m))
                    .SelectMany(currencyGroup => currencyGroup
                        .OrderByDescending(g => g.Cost ?? 0m)
                        .Take(top))
                    .Select(g => new AzureCostBreakdownRow
                    {
                        Key = g.Key,
                        Label = g.Key,
                        Currency = g.Currency,
                        Cost = g.Cost ?? 0m,
                        Quantity = g.Quantity,
                        IncludesEstimates = g.AnyEstimated,
                    })
                    .ToList();
            }
        }

        public async Task<AgentCostFilterOptions> GetFilterOptionsAsync(AgentCostQuery query)
        {
            using (var db = _dbContextFactory.Create())
            {
                // Deliberately NOT narrowed by the dimension filters themselves - only by the date window.
                // Otherwise selecting an agent would remove every other agent from the picker, and the user
                // could not change their mind without clearing the filter first.
                //
                // For a reader without See PII, only by the slices the floor lets count, too: a value all of whose slices
                // are small - a personal agent, a developer's own environment - would only ever answer "withheld", and its
                // name is often the person's.
                var inWindow = Floored(db.CopilotStudioCreditDaily
                    .Where(r => r.UsageDate >= query.FromUtc && r.UsageDate <= query.ToUtc), query);

                // Each picker is capped, so WHICH values make the cut is decided here: the biggest spenders in the window,
                // then by id. Without an order SQL Server is free to return any 500, and on a tenant with more than that
                // the agent behind most of the bill could be the one the picker leaves out.
                var agents = await inWindow
                    .Where(r => r.AgentId != null)
                    .GroupBy(r => r.AgentId)
                    .Select(g => new { Id = g.Key, Billed = g.Sum(r => (decimal?)r.BilledCredits) })
                    .OrderByDescending(g => g.Billed)
                    .ThenBy(g => g.Id)
                    .Take(MaxAgentOptions)
                    .ToListAsync();

                var environments = await inWindow
                    .Where(r => r.EnvironmentId != null)
                    .GroupBy(r => r.EnvironmentId)
                    .Select(g => new { Id = g.Key, Billed = g.Sum(r => (decimal?)r.BilledCredits) })
                    .OrderByDescending(g => g.Billed)
                    .ThenBy(g => g.Id)
                    .Take(MaxEnvironmentOptions)
                    .ToListAsync();

                var agentLabels = await LatestLabelsAsync(
                    inWindow.Select(r => new KeyedRow { Key = r.AgentId, Label = r.AgentName, Row = r }),
                    agents.Select(a => a.Id).ToList());
                var environmentLabels = await LatestLabelsAsync(
                    inWindow.Select(r => new KeyedRow { Key = r.EnvironmentId, Label = r.EnvironmentName, Row = r }),
                    environments.Select(e => e.Id).ToList());

                var harnesses = await inWindow.Where(r => r.Harness != null).Select(r => r.Harness).Distinct().ToListAsync();
                var features = await inWindow
                    .Where(r => r.FeatureName != null)
                    .GroupBy(r => r.FeatureName)
                    .Select(g => new { Name = g.Key, Billed = g.Sum(r => (decimal?)r.BilledCredits) })
                    .OrderByDescending(g => g.Billed)
                    .ThenBy(g => g.Name)
                    .Take(MaxFeatureOptions)
                    .Select(g => g.Name)
                    .ToListAsync();

                return new AgentCostFilterOptions
                {
                    Agents = agents
                        .Select(a => new AgentCostFilterOption { Id = a.Id, Label = agentLabels.TryGetValue(a.Id, out var label) ? label : a.Id })
                        .OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase)
                        .ToList(),
                    Environments = environments
                        .Select(e => new AgentCostFilterOption { Id = e.Id, Label = environmentLabels.TryGetValue(e.Id, out var label) ? label : e.Id })
                        .OrderBy(e => e.Label, StringComparer.CurrentCultureIgnoreCase)
                        .ToList(),
                    Harnesses = harnesses.OrderBy(h => h, StringComparer.Ordinal).ToList(),
                    Features = features.OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase).ToList(),
                };
            }
        }

        public async Task<List<AgentCostUserRow>> GetTopUsersAsync(AgentCostQuery query, int top)
        {
            top = top <= 0 ? 20 : Math.Min(top, 200);

            using (var db = _dbContextFactory.Create())
            {
                var rows = db.CopilotStudioCreditUserDaily
                    .Where(r => r.UsageDate >= query.FromUtc && r.UsageDate <= query.ToUtc);

                // Only the environment filter applies here. The per-user endpoint reports a user's
                // consumption per environment and does not carry the agent, feature, model or tool
                // dimensions, so applying those filters would silently return everything as though the
                // filter had matched - worse than not offering it.
                if (!string.IsNullOrWhiteSpace(query.EnvironmentId))
                {
                    rows = rows.Where(r => r.EnvironmentId == query.EnvironmentId);
                }

                // Grouped by the Entra object id ALONE, not by (object id, user id).
                //
                // The object id is the person's identity in the billing feed, and it is stable. The link to
                // dbo.users is not: a row is stored unlinked when its user cannot be resolved and is linked
                // later by the re-attribution pass. Including the link in the group key would therefore
                // split one person into two rows - "Alice, 4 credits" next to "Unresolved, 9 credits" -
                // for the whole window between those two events, on a page whose entire job is to say who
                // spent what. Grouping on the identity and aggregating the link keeps them as one person.
                var groupedQuery = rows
                    .GroupBy(r => r.EntraObjectId)
                    .Select(g => new
                    {
                        EntraObjectId = g.Key,
                        UserId = g.Max(r => r.UserId),
                        Credits = g.Sum(r => (decimal?)r.BilledCredits),
                        ActiveDays = g.Select(r => r.UsageDate).Distinct().Count(),
                    })
                    .OrderByDescending(g => g.Credits);

                // Narrowed to the people the administrator's global filter covers BEFORE the top N is taken, so
                // the list is the biggest consumers in scope rather than the tenant's top N with gaps. The
                // grouped set has one row per person billed, so it is filtered in memory; someone not yet
                // linked to a directory user cannot be shown to be in scope, and is left out.
                var grouped = query.PeopleScope == null
                    ? await groupedQuery.Take(top).ToListAsync()
                    : (await groupedQuery.ToListAsync())
                        .Where(g => g.UserId.HasValue && query.PeopleScope(g.UserId.Value))
                        .Take(top)
                        .ToList();

                // The names come from a second, bounded query rather than a navigation property reached
                // through the group. It is at most `top` (<= 200) ids, and it keeps the aggregation itself
                // to a shape SQL can always translate.
                var userIds = grouped.Where(g => g.UserId.HasValue).Select(g => g.UserId.Value).Distinct().ToList();
                var namesById = userIds.Count == 0
                    ? new Dictionary<int, string>()
                    : await db.users
                        .Where(u => userIds.Contains(u.ID))
                        .Select(u => new { u.ID, u.UserPrincipalName })
                        .ToDictionaryAsync(u => u.ID, u => u.UserPrincipalName);

                return grouped
                    .Select(g => new AgentCostUserRow
                    {
                        UserId = g.UserId,
                        EntraObjectId = g.EntraObjectId,
                        UserPrincipalName = g.UserId.HasValue && namesById.TryGetValue(g.UserId.Value, out var upn) ? upn : null,
                        BilledCredits = g.Credits ?? 0m,
                        ActiveDays = g.ActiveDays,
                    })
                    .ToList();
            }
        }

        /// <summary>
        /// The name each of <paramref name="keys"/> was last reported with in the window - the latest usage date's, then the
        /// latest-imported row's - skipping rows that carried no name. Not the alphabetically greatest: MAX kept an agent
        /// renamed from "Zeta helper" to "Alpha helper" under its old name for as long as the old rows were in the window.
        /// </summary>
        /// <remarks>
        /// One grouped statement over at most a few hundred keys, returning one row per (key, name) pair - a handful per
        /// agent, however many days it ran - rather than a per-key TOP (1) subquery. Keyed case-insensitively, as the
        /// database groups them.
        /// </remarks>
        private static async Task<Dictionary<string, string>> LatestLabelsAsync(IQueryable<KeyedRow> keyed, List<string> keys)
        {
            var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            keys = keys.Where(k => k != null).ToList();
            if (keys.Count == 0) return labels;

            var names = await keyed
                .Where(k => k.Key != null && keys.Contains(k.Key) && k.Label != null && k.Label != "")
                .GroupBy(k => new { k.Key, k.Label })
                .Select(g => new
                {
                    g.Key.Key,
                    g.Key.Label,
                    LastSeen = g.Max(k => k.Row.UsageDate),
                    LastRow = g.Max(k => k.Row.ID),
                })
                .ToListAsync();

            foreach (var latest in names
                .GroupBy(n => n.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(n => n.LastSeen).ThenByDescending(n => n.LastRow).First()))
            {
                labels[latest.Key] = latest.Label;
            }

            return labels;
        }

        /// <summary>
        /// Applies the date window and any dimension filters, then the privacy floor (<see cref="Floored"/>): the slices
        /// every credit figure is added up from.
        /// </summary>
        private static IQueryable<CopilotStudioCreditDaily> Filter(IQueryable<CopilotStudioCreditDaily> source, AgentCostQuery query)
            => Floored(Narrowed(source, query), query);

        /// <summary>
        /// The privacy floor (#844): for a reader without See PII (<see cref="AgentCostQuery.MinPeoplePerSlice"/> set),
        /// only the slices Microsoft reports at least that many people on. A slice with no count is left out with the
        /// small ones: SQL's NULL compares false. Every slice for a reader with See PII.
        /// </summary>
        internal static IQueryable<CopilotStudioCreditDaily> Floored(IQueryable<CopilotStudioCreditDaily> slices, AgentCostQuery query)
        {
            if (!query.MinPeoplePerSlice.HasValue) return slices;
            var min = query.MinPeoplePerSlice.Value;
            return slices.Where(r => r.DistinctUsers >= min);
        }

        /// <summary>
        /// Whether the floor left out any slice of the selection: one of fewer people, or with no count. Only that it did -
        /// never how many, which in a view narrowed to a small agent would be its number of active days.
        /// </summary>
        private static async Task<bool> AnySlicesWithheldAsync(AnalyticsEntitiesContext db, AgentCostQuery query)
        {
            if (!query.MinPeoplePerSlice.HasValue) return false;
            var min = query.MinPeoplePerSlice.Value;
            return await Narrowed(db.CopilotStudioCreditDaily, query).AnyAsync(r => r.DistinctUsers == null || r.DistinctUsers < min);
        }

        /// <summary>
        /// Applies the date window and any dimension filters.
        /// </summary>
        /// <remarks>
        /// No <c>ToLower()</c> anywhere: the database collation is already case-insensitive, and wrapping an
        /// indexed column in <c>LOWER()</c> makes the predicate non-SARGable so the date-window seek is lost.
        /// </remarks>
        private static IQueryable<CopilotStudioCreditDaily> Narrowed(IQueryable<CopilotStudioCreditDaily> source, AgentCostQuery query)
        {
            var filtered = source.Where(r => r.UsageDate >= query.FromUtc && r.UsageDate <= query.ToUtc);

            if (!string.IsNullOrWhiteSpace(query.AgentId)) filtered = filtered.Where(r => r.AgentId == query.AgentId);
            if (!string.IsNullOrWhiteSpace(query.EnvironmentId)) filtered = filtered.Where(r => r.EnvironmentId == query.EnvironmentId);
            if (!string.IsNullOrWhiteSpace(query.Harness)) filtered = filtered.Where(r => r.Harness == query.Harness);
            if (!string.IsNullOrWhiteSpace(query.FeatureName)) filtered = filtered.Where(r => r.FeatureName == query.FeatureName);

            if (!string.IsNullOrWhiteSpace(query.Search))
            {
                var search = query.Search.Trim();
                filtered = filtered.Where(r => r.AgentName.Contains(search) || r.AgentId.Contains(search));
            }

            return filtered;
        }

        /// <summary>Projection shape for the generic credit breakdown. Named so EF can translate it.</summary>
        private class KeyedRow
        {
            public string Key { get; set; }
            public string Label { get; set; }
            public CopilotStudioCreditDaily Row { get; set; }
        }

        /// <summary>Projection shape for the generic Azure breakdown.</summary>
        private class AzureKeyedRow
        {
            public string Key { get; set; }
            public AzureCostDaily Row { get; set; }
        }
    }
}
