using Common.Entities;
using Common.Entities.Config;
using Common.Entities.State;
using Common.Entities.UserFilters;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using Microsoft.Data.SqlClient;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Http;
using Web.AnalyticsWeb.Models;
using Web.AnalyticsWeb.Models.UserFilters;
using Web.AnalyticsWeb.Security;

namespace Web.AnalyticsWeb.Controllers
{
    /// <summary>
    /// Powers the SPA's "Reports" tab - a lightweight, in-app version of the Power BI reports that
    /// needs no extra deployment. Each report area maps to an import: the area is only offered when
    /// that import is enabled (<see cref="Areas"/>), and each area returns a small set of weekly
    /// time-series / bar charts over a configurable window (default 3 months).
    ///
    /// Design notes:
    /// - Queries hit the BASE tables directly (never the vw* views, which don't scale and are being
    ///   removed). All aggregation (weekly bucketing, distinct counts) happens in SQL.
    /// - Every chart runs on its own short-timeout context, in parallel, and degrades to a per-chart
    ///   error rather than failing the whole area - the heavy tables (hits, audit_events) have no
    ///   dedicated date index, so a weekly GROUP BY can scan on a large tenant. The result is cached
    ///   briefly (like the home-page counts) so reloads are instant.
    /// - Weeks are bucketed to their Monday (matching the C# spine) with day arithmetic:
    ///   DATEADD(DAY, -(DATEDIFF(DAY, 0, col) % 7), CAST(col AS date)). 1900-01-01 is a Monday,
    ///   so "days since then % 7" is 0 on Mondays; this is independent of DATEFIRST / language.
    ///   (SQL Server's DATEDIFF(WEEK, ...) instead splits weeks on Sunday, which would push each
    ///   Sunday's rows into the next week's bucket, so we avoid it.)
    /// </summary>
    [Authorize]
    [RoutePrefix("api/Reports")]
    public partial class ReportsAPIController : ApiController
    {
        // A single slow weekly scan would otherwise run until Azure App Service kills the HTTP
        // request (~230s) -> 500. Cap each query so it degrades to a per-chart error instead.
        private const int QueryTimeoutSecs = 25;

        private const int DefaultMonths = 3;

        // This is a "basic activity" view, not a full analytics tool, so the window is capped at 6
        // months. That keeps the charts light and, once the base-table date columns are indexed,
        // makes the window a real cost lever (a shorter period then reads proportionally less).
        private const int MaxMonths = 6;

        private const string CacheKeyPrefix = "Reports::Area::";

        // Microsoft 365 usage reports are published a couple of days in arrears, and Graph keeps
        // back-filling a report date for a short while after it first appears. Snapshots newer than
        // this many days are therefore ignored by the usage charts: including a half-populated
        // snapshot makes the most recent week look like a sudden collapse in activity.
        private const int UsageReportLagDays = 3;

        // The Copilot charts join copilot_chats to audit_events. Both are clustered on GUIDs, so an
        // INNER MERGE JOIN looks attractive for wide windows - but it was measured and it is not.
        //
        // Benchmarked at 4m audit_events rows (synthetic, 2 years), medians of 4 warm runs with the plan
        // cache cleared, comparing the natural join against a forced INNER MERGE JOIN:
        //
        //   window | natural reads | natural ms | forced MERGE reads | forced MERGE ms
        //   -------+---------------+------------+--------------------+----------------
        //    15d   |         4,206 |        729 |              4,206 |            959
        //    30d   |         5,210 |        816 |             73,857 |            952
        //    45d   |         6,009 |        945 |             73,857 |          1,051
        //    90d   |         7,884 |      1,134 |             73,857 |          1,177
        //   180d   |        10,639 |      1,454 |             73,857 |          1,182
        //   365d   |        14,799 |      1,899 |             73,857 |          1,372
        //
        // The forced merge join degrades to a FULL SCAN of audit_events at every window (a flat 73,857
        // reads), because a merge needs both inputs sorted on the join key and the index seek returns
        // time_stamp order, not GUID order. It buys at most ~0.5s of elapsed time beyond ~180 days and
        // costs 5-12x the logical reads to get it. Logical reads are the primary signal here (stable
        // across machines, and what actually bites under concurrent report load), so the hint loses.
        //
        // Hence: always use the natural join and let the optimiser pick, with OPTION (RECOMPILE) so the
        // real window drives the plan. Do not reintroduce a join hint without re-measuring.
        internal const string CopilotAuditNaturalJoin =
            "INNER JOIN dbo.audit_events AS au ON c.event_id = au.id";

        // Scope markers: where each chart is narrowed to the people the administrator's global filter leaves
        // the reader seeing. Comments, removed when no filter applies, so every query is then exactly what it
        // was (see Common.Entities.UserFilters.ReportScopeSql). Activity belongs to the person who did it: the
        // audit event's user, the mailbox owner, the call's organiser, the page view's visitor.
        internal const string AuditUserScope = "/*scope: AND au.user_id IN {scopeUsers}*/";
        internal const string InteractionUserScope = "/*scope: AND i.user_id IN {scopeUsers}*/";
        private const string UsageActivityScope = "/*scope: AND activity.user_id IN {scopeUsers}*/";
        private const string HitsTableScope =
            "/*scope: AND EXISTS (SELECT 1 FROM dbo.sessions AS scope_s WHERE scope_s.id = hits.session_id AND scope_s.user_id IN {scopeUsers})*/";
        private const string VisitorSessionScope = "/*scope: AND s.user_id IN {scopeUsers}*/";
        private const string CallOrganiserScope = "/*scope: AND organizer_id IN {scopeUsers}*/";
        private const string MailboxScope = "/*scope: AND user_id IN {scopeUsers}*/";

        /// <summary>
        /// The people this area's charts are narrowed to, for the request being answered. Set by
        /// <see cref="AreaAsync"/> for its own asynchronous flow and read by every query runner, so a chart
        /// definition cannot run a query that escapes it.
        /// </summary>
        private static readonly AsyncLocal<ReportUserScope> AreaScope = new AsyncLocal<ReportUserScope>();

        private static ReportUserScope CurrentScope => AreaScope.Value ?? ReportUserScope.Everyone;

        /// <summary>
        /// A chart's query narrowed to <see cref="CurrentScope"/>. Throws
        /// <see cref="ReportScopeNotAppliedException"/> for a query with no scope marker under a filter; every
        /// runner calls this inside its own error handling, so that becomes the chart's error rather than
        /// figures for people outside the scope.
        /// </summary>
        private static string Scoped(string body) => ReportScopeSql.Apply(body, CurrentScope);

        /// <summary>A query's parameters, with the scope's added when a filter applies.</summary>
        private static object[] ScopedParameters(params SqlParameter[] parameters) =>
            ReportScopeSql.WithScope(parameters, CurrentScope);

        private readonly ReportScopeResolver _scopes;
        private readonly Func<bool> _isCognitiveEnabled;
        private readonly IAnalyticsDbContextFactory _contexts;
        private readonly ObjectCache _cache;

        public ReportsAPIController() : this(ReportScopeResolver.Default)
        {
        }

        internal ReportsAPIController(ReportScopeResolver scopes, Func<bool> isCognitiveEnabled = null,
            IAnalyticsDbContextFactory contexts = null, ObjectCache cache = null)
        {
            _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
            _isCognitiveEnabled = isCognitiveEnabled ?? IsCognitiveEnabled;
            _contexts = contexts ?? DefaultAnalyticsDbContextFactory.Instance;
            _cache = cache ?? MemoryCache.Default;
        }

        // GET: api/Reports/areas
        // Which report areas are available, based on the enabled imports.
        [HttpGet]
        [Route("areas")]
        public IHttpActionResult Areas()
            => Ok(AvailableAreas(new AppConfig().ImportJobSettings));

        internal static ReportAreasModel AvailableAreas(ImportTaskSettings settings)
        {
            var s = settings ?? new ImportTaskSettings();

            return new ReportAreasModel
            {
                Copilot = s.Copilot,
                CopilotInteractionHistory = s.CopilotInteractionHistory,
                Usage = s.GraphUsageReports,
                SpoAudit = s.ActivityLog,
                WebTraffic = s.WebTraffic,
                Calls = s.Calls,
                Emails = s.SentEmails,
                // Same import as Usage: both are fed by the Graph usage-report loaders, and
                // getM365AppUserDetail is one of them. The Copilot overlay charts inside this area
                // need GraphCopilotUsageReports as well, but that is decided per-chart so the app
                // and platform charts still appear without it.
                OfficeApps = s.GraphUsageReports,
            };
        }

        // GET: api/Reports/copilot?months=3
        [HttpGet]
        [Route("copilot")]
        public Task<IHttpActionResult> Copilot(int months = DefaultMonths) => AreaAsync("copilot", months);

        // GET: api/Reports/copilot-agents?months=3
        [HttpGet]
        [Route("copilot-agents")]
        public Task<IHttpActionResult> CopilotAgents(
            int months = DefaultMonths,
            int top = 8,
            string agentName = null) => AreaAsync("copilot-agents", months, top, agentName);

        // GET: api/Reports/usage?months=3
        [HttpGet]
        [Route("usage")]
        public Task<IHttpActionResult> Usage(int months = DefaultMonths, CancellationToken cancellationToken = default) =>
            AreaAsync("usage", months, cancellationToken: cancellationToken);

        // GET: api/Reports/spo-audit?months=3
        [HttpGet]
        [Route("spo-audit")]
        public Task<IHttpActionResult> SpoAudit(int months = DefaultMonths) => AreaAsync("spo-audit", months);

        // GET: api/Reports/web-traffic?months=3
        [HttpGet]
        [Route("web-traffic")]
        public Task<IHttpActionResult> WebTraffic(int months = DefaultMonths) => AreaAsync("web-traffic", months);

        // GET: api/Reports/calls?months=3
        [HttpGet]
        [Route("calls")]
        public Task<IHttpActionResult> Calls(int months = DefaultMonths) => AreaAsync("calls", months);

        // GET: api/Reports/emails?months=3
        [HttpGet]
        [Route("emails")]
        public Task<IHttpActionResult> Emails(int months = DefaultMonths) => AreaAsync("emails", months);

        // GET: api/Reports/office-apps?months=3
        [HttpGet]
        [Route("office-apps")]
        public Task<IHttpActionResult> OfficeApps(int months = DefaultMonths) => AreaAsync("office-apps", months);

        /// <summary>
        /// Builds (or serves from cache) the charts for one area over the requested window.
        /// </summary>
        private async Task<IHttpActionResult> AreaAsync(
            string area,
            int months,
            int topAgents = 8,
            string agentName = null,
            CancellationToken cancellationToken = default)
        {
            if (months < 1) months = DefaultMonths;
            if (months > MaxMonths) months = MaxMonths;

            // The Office apps charts read a table that gains a row per user per day, and two of them
            // touch all 24 app-on-platform columns. Measured at the ~200k-user design point, a
            // six-month window puts those two past the per-chart timeout while three months does not.
            // Clamp rather than refuse, and report the window actually used so the UI can explain it.
            if (area == "office-apps" && months > OfficeAppsMaxMonths) months = OfficeAppsMaxMonths;

            if (topAgents < 1) topAgents = 1;
            if (topAgents > 20) topAgents = 20;

            var trimmedAgentName = agentName?.Trim();
            var normalizedAgentName = string.IsNullOrEmpty(trimmedAgentName)
                ? null
                : trimmedAgentName.Substring(0, Math.Min(trimmedAgentName.Length, 100));

            // The administrator's global filter, resolved for this reader and enforced here whatever the page
            // sends. Part of the cache key, so two readers it treats differently never share an area.
            var scope = await _scopes.ResolveAsync(Request, User, null, cancellationToken);
            var userScope = scope.IsRestricted ? scope.Sql : ReportUserScope.Everyone;

            // The scope is always in the key, and comes before the only free text in it - the agent name - so
            // no agent name can spell out another reader's scope and be served, or seed, their figures.
            var cacheKey = CacheKeyPrefix + area + "::" + months + "::scope=" + (userScope.IsRestricted ? userScope.Key : "all");
            if (area == "copilot-agents")
            {
                cacheKey += normalizedAgentName == null
                    ? $"::top={topAgents}::all-agents"
                    : $"::top={topAgents}::agent={normalizedAgentName}";
            }

            var seePii = PortalAccess.Evaluate(Request, User).SeePii;
            var cognitiveConfigured = _isCognitiveEnabled();
            var includePromptBreakdowns = area == "copilot" && cognitiveConfigured && seePii;
            // Only the privileged cache variant is allowed to contain the phrase and language queries' results.
            if (area == "copilot")
                cacheKey += $"::cognitive={cognitiveConfigured}::promptBreakdowns={includePromptBreakdowns}";

            // Counting the people behind each week of an amount of activity is a query of its own, run only for a reader who
            // is held to the small-group floor (#844): everyone else's charts cost what they always did.
            var countPeople = !seePii && (area == "copilot" || area == "spo-audit" || area == "calls" || area == "emails");
            if (countPeople) cacheKey += "::people";

            if (_cache.Get(cacheKey) is ReportAreaData cached)
            {
                return AreaResponse(cached, seePii);
            }

            // Every chart task below inherits this, and every query runner reads it.
            AreaScope.Value = userScope;

            // Monday-aligned window: the first week is the Monday on/before "months ago", and every
            // SQL bucket is Monday-aligned too, so the spine and the data line up exactly.
            var today = DateTime.UtcNow.Date;
            var firstMonday = MondayOf(today.AddMonths(-months));
            // Usage reports arrive a couple of days late, so the current week is always incomplete;
            // plotting it would draw a sharp fall to zero. UsageCharts also drops a week Graph has not
            // settled every day of yet, and CompleteMultiTimeSeries trims trailing weeks no workload has.
            var lastMonday = area == "usage" || area == "office-apps"
                ? MondayOf(today).AddDays(-7)
                : MondayOf(today);
            var weekSpine = WeekSpine(firstMonday, lastMonday);

            var model = new ReportAreaData
            {
                Area = area,
                Months = months,
                FromWeek = firstMonday,
                // Read once here rather than inside CopilotCharts, so the flag the UI receives and the
                // decision that actually omitted the charts can never disagree.
                CognitiveConfigured = cognitiveConfigured,
                PromptBreakdownsWithheld = area == "copilot" && cognitiveConfigured && !seePii,
            };

            List<Task<ReportChart>> chartTasks;
            switch (area)
            {
                case "copilot":
                    chartTasks = CopilotCharts(firstMonday, weekSpine, cognitiveConfigured, includePromptBreakdowns, countPeople);
                    break;
                case "copilot-agents":
                    chartTasks = CopilotAgentCharts(firstMonday, weekSpine, topAgents, normalizedAgentName);
                    break;
                case "usage":
                    chartTasks = UsageCharts(firstMonday, weekSpine, cancellationToken: cancellationToken);
                    break;
                case "spo-audit":
                    chartTasks = SpoAuditCharts(firstMonday, weekSpine, countPeople);
                    break;
                case "web-traffic":
                    chartTasks = WebTrafficCharts(firstMonday, weekSpine);
                    break;
                case "calls":
                    chartTasks = CallsCharts(firstMonday, weekSpine, countPeople);
                    break;
                case "emails":
                    chartTasks = EmailsCharts(firstMonday, weekSpine, countPeople);
                    break;
                case "office-apps":
                    chartTasks = OfficeAppsCharts(firstMonday, weekSpine);
                    break;
                default:
                    return NotFound();
            }

            await Task.WhenAll(chartTasks);
            model.Charts = chartTasks.Select(t => t.Result).ToList();

            // Cache even when some charts errored so reloads are instant rather than re-running the
            // heavy scans; the per-chart error is itself the diagnostic.
            _cache.Set(cacheKey, model, DateTimeOffset.UtcNow.AddSeconds(60));
            return AreaResponse(model, seePii);
        }

        /// <summary>
        /// Applies the small-group floor for readers without See PII, then rounds every period but the default one: the
        /// periods overlap, and one less another could be the figure of one person (<see cref="PeriodRounding"/>). An area whose people are counted for them
        /// (<c>countPeople</c>) has its own cache entry, and so has Copilot by access to prompt breakdowns. Copilot and
        /// Office apps responses must not be stored in HTTP caches.
        /// </summary>
        private IHttpActionResult AreaResponse(ReportAreaData model, bool seePii)
        {
            var visible = seePii
                ? model
                : PeriodRounding.ForPeriod(model.WithoutSmallGroups(ReportScopeResolver.MinimumPeopleWithoutSeePii),
                    model.Months == DefaultMonths);
            if (model.Area != "copilot" && model.Area != "office-apps")
                return Ok(visible);

            var response = Request.CreateResponse(HttpStatusCode.OK, visible);
            response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, Private = true };
            return ResponseMessage(response);
        }

        #region Per-area chart definitions

        // Copilot interactions are dated via the joined audit event's time_stamp (copilot_chats has
        // no date column of its own), mirroring the profiling compile.
        private List<Task<ReportChart>> CopilotCharts(DateTime from, List<DateTime> weekSpine,
            bool cognitiveConfigured, bool includePromptBreakdowns, bool countPeople)
        {
            var join = "FROM dbo.copilot_chats AS c "
                + SelectCopilotAuditJoin(from, hasAgentFilter: false)
                + " WHERE au.time_stamp >= @from" + AuditUserScope;

            // A turn is counted once (#699): the Copilot Studio runtime's record of a Microsoft 365 Copilot
            // turn with an agent is left out, so it counts once and only under 'Office', not 'm365copilot' too.
            var countedTurns = " AND " + Common.Entities.Copilot.CopilotTurnSql.CountedTurn("c");

            var wb = WeekBucket("au.time_stamp");

            var interactions =
                $"SELECT {wb} AS WeekStart, CAST(COUNT(*) AS float) AS Value\r\n" +
                join + countedTurns + "\r\n" +
                $"GROUP BY {wb} ORDER BY WeekStart\r\n" +
                "OPTION (RECOMPILE);";

            var users = BuildCopilotUsersQuery(from);

            // Maker testing in the Copilot Studio test pane is not where people use Copilot (#699).
            var hosts =
                "SELECT TOP 8 ISNULL(c.app_host, '(unknown)') AS Label, CAST(COUNT(*) AS float) AS Value\r\n" +
                join + countedTurns + " AND " + Common.Entities.Copilot.CopilotTurnSql.NotMakerTesting("c.app_host") + "\r\n" +
                "GROUP BY ISNULL(c.app_host, '(unknown)') ORDER BY Value DESC\r\n" +
                "OPTION (RECOMPILE);";

            var people = countPeople
                ? CountPeopleAsync("copilot-interactions", BuildWeeklyPeopleQuery(wb, "au.user_id", join + countedTurns, recompile: true), from, _contexts)
                : null;

            var charts = new List<Task<ReportChart>>
            {
                WithWeekPeople(RunTimeSeriesAsync("copilot-interactions", "Copilot interactions per week",
                    "Total Microsoft 365 Copilot interactions each week.", "Interactions", "Interactions", interactions, from, weekSpine, contexts: _contexts),
                    people, addUpToAShownTotal: true),
                WeeksOfPeople(RunTimeSeriesAsync("copilot-users", "Active Copilot users per week",
                    "Distinct users with at least one Copilot interaction each week.", "Users", "Active users", users, from, weekSpine, contexts: _contexts)),
                WithPeriodPeople(RunCategoryAsync("copilot-hosts", "Interactions by app",
                    "Where Copilot is being used across the window (top apps).", "Interactions", hosts, from, contexts: _contexts), people),
            };

            // The prompt-insight charts are driven by Azure AI Language enrichment of the Copilot
            // interaction-history import. Without a cognitive configuration those columns are never
            // populated, so the charts would be three permanently empty panels - don't offer them at all.
            // ReportAreaData.CognitiveConfigured carries the same decision to the UI, which explains the
            // absence rather than letting three charts silently vanish (issue #312).
            if (cognitiveConfigured)
                charts.AddRange(CopilotPromptInsightCharts(from, weekSpine, includePromptBreakdowns, countPeople));

            return charts;
        }

        /// <summary>
        /// True when the app has a usable Azure AI Language (cognitive) configuration. Never throws:
        /// a report page must not fail because configuration could not be read, and the safe answer is
        /// "don't show the cognitive charts".
        /// </summary>
        private static bool IsCognitiveEnabled()
        {
            try
            {
                return new AppConfig().IsValidCognitiveConfig;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Charts over the cognitive enrichment of Copilot prompt history: extracted key phrases,
        /// sentiment and detected language. Only added when cognitive services are configured.
        /// </summary>
        /// <remarks>
        /// These read <c>copilot_interactions</c> (the opt-in Graph AI interaction-history import), NOT
        /// <c>copilot_chats</c> (the audit-log import that backs the rest of this tab). Both can be
        /// enabled independently, so all three carry an explicit "no data" warning rather than rendering
        /// an empty panel that looks broken.
        ///
        /// Scale note: at ten key phrases per scored prompt a million prompts is ~10M rows in
        /// <c>copilot_interaction_keywords</c>, so the phrase query is a SQL-side TOP N aggregate and
        /// never a client-side count. It is bounded by <c>created_utc</c> on the interaction, which is
        /// also what <c>IX_copilot_interactions_dedup_window</c> leads on after the session id.
        ///
        /// MEASURED at synthetic scale (issue #312 asks for the plans to be verified, because a
        /// date-filtered top-N over a large link table is the shape that goes quadratic if written
        /// naively). Benchmark: 1,000,000 interactions over 400 days, 200,000 users, 10,000,000 link
        /// rows, 50,000 distinct phrases with a Zipf-like spread (the hottest 1% of phrases hold ~21%
        /// of all links). True medians (PERCENTILE_CONT) of seven runs, warm cache, after a discarded
        /// cold run; interquartile spread was under 2% on every row:
        ///
        ///   Query          1 month    3 months   6 months
        ///   key phrases    1,923 ms   2,375 ms   2,969 ms
        ///   sentiment        156 ms     220 ms     313 ms
        ///   languages        281 ms     469 ms     234 ms
        ///
        /// It is NOT quadratic - cost grows sub-linearly with the window. What the plan does do is read
        /// the whole of IX_copilot_interaction_keywords_keyword_id (22,321 logical reads) whatever the
        /// window, then hash-join to the date-filtered interactions, so the phrase query's cost tracks
        /// the SIZE OF THE LINK TABLE rather than the window. That is bounded by the retention purge in
        /// "Clean Old Data Data.sql", which deletes keyword links with their interactions, and every
        /// result is cached for 60 s - so the worst case is one ~3 s query per window per minute.
        ///
        /// The obvious "optimisation" was measured and REJECTED. Forcing a loop join so the link table
        /// is seeked per interaction instead of scanned (same methodology, medians of seven):
        ///
        ///   Window     shipped      forced loop   verdict
        ///   1 month    1,923 ms     1,500 ms      22% faster, but 11x the logical reads
        ///   3 months   2,375 ms     4,361 ms      1.8x SLOWER
        ///   6 months   2,969 ms     9,252 ms      3.1x SLOWER, 65x the logical reads
        ///
        /// The crossover sits between the 1- and 3-month windows, so a join hint would help only the
        /// narrowest of the three windows the UI offers and hurt the other two - exactly the trap the
        /// repo's schema-performance guidance describes, and what CopilotQueries_NeverForceAJoinHint
        /// guards. The optimiser's unhinted choice is right at every window, so no hint and no extra
        /// index are shipped.
        /// </remarks>
        private IEnumerable<Task<ReportChart>> CopilotPromptInsightCharts(DateTime from, List<DateTime> weekSpine,
            bool includePromptBreakdowns, bool countPeople)
        {
            const string NoDataWarning =
                "No cognitive data in this period. This needs the Copilot AI interaction-history import "
                + "enabled with cognitive enrichment turned on, and at least one import cycle to have run.";

            // Gate the whole pair by permission, not by the contents of the ranking or by its window.
            // An unprivileged request never runs either query and returns no chart-level metadata about them.
            if (includePromptBreakdowns)
                yield return RunCategoryAsync("copilot-key-phrases", "Most common prompt phrases",
                    "Key phrases extracted from Copilot prompts by Azure AI Language, sized by how often they appear.",
                    "Mentions", BuildCopilotKeyPhrasesQuery(), from, chartType: "wordcloud", emptyWarning: NoDataWarning,
                    countsPeople: true, contexts: _contexts);

            var sentiment = CopilotSentimentChartAsync(BuildCopilotSentimentQuery(), from, weekSpine);
            yield return countPeople
                ? WithSentimentPeople(sentiment, CountPeopleAsync("copilot-sentiment", BuildCopilotSentimentPeopleQuery(), from, _contexts))
                : sentiment;

            if (includePromptBreakdowns)
                yield return RunCategoryAsync("copilot-languages", "Prompt languages",
                    "Languages detected in Copilot prompts across the window.",
                    "Prompts", BuildCopilotLanguagesQuery(), from, emptyWarning: NoDataWarning, countsPeople: true, contexts: _contexts);
        }

        /// <summary>
        /// Top extracted key phrases in the window. Only run for readers with See PII: the labels can contain text
        /// from what people asked (#844). TOP N in SQL - the link table is large.
        /// </summary>
        internal static string BuildCopilotKeyPhrasesQuery(int top = 40)
        {
            return
                $"SELECT TOP {top} k.[name] AS Label, CAST(COUNT_BIG(*) AS float) AS Value, COUNT(DISTINCT i.user_id) AS People\r\n" +
                "FROM dbo.copilot_interaction_keywords AS ck\r\n" +
                "INNER JOIN dbo.keywords AS k ON k.id = ck.keyword_id\r\n" +
                "INNER JOIN dbo.copilot_interactions AS i ON i.id = ck.interaction_id\r\n" +
                "WHERE i.created_utc >= @from" + InteractionUserScope + "\r\n" +
                "GROUP BY k.[name] ORDER BY Value DESC\r\n" +
                "OPTION (RECOMPILE);";
        }

        /// <summary>
        /// Weekly mean prompt sentiment, with how many of the week's prompts were scored. Rows with no score are left out of
        /// the mean rather than counted as zero - the score is Azure AI Language's confidence (0.0-1.0) that the wording is
        /// POSITIVE, so 0 means "not positively worded" (a plain instruction scores near 0 too), not "not scored". Averaging
        /// NULLs in as zero would drag every week down in proportion to how much of the data was never enriched.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <c>Scored</c> and <c>Prompts</c> come from the same pass as the mean - one read of the window, not a second query.
        /// Only user prompts are ever scored (the enricher skips Copilot's responses), so the denominator is user prompts:
        /// counting responses would halve the coverage of a tenant that scores every prompt. The prompt type's id is looked
        /// up once, in the same batch, from the small type table (its name is unique, <c>IX_name</c>), so the large table
        /// is filtered on <c>interaction_type_id</c> directly instead of being hash-joined to the type table row by row.
        /// </para>
        /// <para>
        /// MEASURED on LocalDB 2019 against 10,000,000 synthetic interactions over 400 days (200,000 users, half of them
        /// prompts, 2.4 GB), medians of seven runs after a discarded one, the three queries alternating run by run, table in
        /// memory. "Before" is the query this replaced, which read only the scored prompts; "joined" is this query's first
        /// form, which picked the prompts by joining the type table:
        ///
        ///   Window (share of prompts scored)   logical reads, before / joined / now   CPU ms, before / joined / now
        ///   1 month (60%)                      244,761 / 244,763 / 244,763              562 /   672 /   594
        ///   3 months (60%)                     244,761 / 244,763 / 244,763              735 / 1,078 /   938
        ///   6 months (60%)                     244,761 / 244,763 / 244,763              922 / 1,563 / 1,234
        ///   6 months (none: scoring off)       244,761 / 244,763 / 244,763              469 / 1,468 / 1,031
        ///   6 months (all)                     244,761 / 244,763 / 244,763            1,219 / 1,687 / 1,219
        ///
        /// All three are the same clustered scan with a residual filter: no index covers the score, and at these windows a
        /// key lookup per row would cost more than the scan. The reads are the same; the two extra pages are the type
        /// lookup. Dropping the join saved 12-30% of the CPU. What is left over "before" (none when every prompt is scored,
        /// +6% to +34% at 60%, +120% when nothing is) is sorting the unscored prompts into their weeks, which is what
        /// counting them costs. Elapsed time followed CPU in memory; with the table read from disk (a busier run) it was
        /// the scan, about 10 s for all three alike. The scan of the whole table, whatever the window, is older than this
        /// query (#957).
        /// </para>
        /// </remarks>
        internal static string BuildCopilotSentimentQuery()
        {
            var wb = WeekBucket("i.created_utc");
            return
                "DECLARE @promptType int = (SELECT t.id FROM dbo.copilot_interaction_types AS t WHERE t.[name] = N'"
                    + Common.Entities.CopilotSpend.CopilotSpendSql.PromptInteractionType + "');\r\n" +
                $"SELECT {wb} AS WeekStart, AVG(i.sentiment_score) AS Value,\r\n" +
                "  COUNT_BIG(i.sentiment_score) AS Scored, COUNT_BIG(*) AS Prompts\r\n" +
                "FROM dbo.copilot_interactions AS i\r\n" +
                "WHERE i.created_utc >= @from AND i.interaction_type_id = @promptType" + InteractionUserScope + "\r\n" +
                $"GROUP BY {wb} ORDER BY WeekStart\r\n" +
                "OPTION (RECOMPILE);";
        }

        /// <summary>
        /// The people behind <see cref="BuildCopilotSentimentQuery"/>'s weeks: those with a scored prompt, and those with any
        /// prompt at all. Run only for a reader without See PII (see <see cref="BuildWeeklyPeopleQuery"/>), over the same rows.
        /// </summary>
        internal static string BuildCopilotSentimentPeopleQuery()
        {
            var wb = WeekBucket("i.created_utc");
            return
                "DECLARE @promptType int = (SELECT t.id FROM dbo.copilot_interaction_types AS t WHERE t.[name] = N'"
                    + Common.Entities.CopilotSpend.CopilotSpendSql.PromptInteractionType + "');\r\n" +
                "WITH PersonWeeks AS (\r\n" +
                $"    SELECT {wb} AS WeekStart, i.user_id AS PersonId, COUNT(i.sentiment_score) AS Scored\r\n" +
                "    FROM dbo.copilot_interactions AS i\r\n" +
                "    WHERE i.created_utc >= @from AND i.interaction_type_id = @promptType" + InteractionUserScope + "\r\n" +
                $"    GROUP BY {wb}, i.user_id\r\n" +
                "),\r\n" +
                "Ranked AS (\r\n" +
                "    SELECT WeekStart, PersonId, Scored,\r\n" +
                "           ROW_NUMBER() OVER (PARTITION BY PersonId ORDER BY CASE WHEN Scored > 0 THEN 0 ELSE 1 END, WeekStart) AS PersonWeek\r\n" +
                "    FROM PersonWeeks\r\n" +
                ")\r\n" +
                "SELECT WeekStart,\r\n" +
                "       COUNT(CASE WHEN Scored > 0 THEN PersonId END) AS People,\r\n" +
                "       COUNT(CASE WHEN Scored > 0 AND PersonWeek = 1 THEN PersonId END) AS FirstTimePeople,\r\n" +
                "       COUNT(CASE WHEN PersonWeek = 1 THEN PersonId END) AS FirstTimePeopleOfAnyRecord\r\n" +
                "FROM Ranked\r\n" +
                "GROUP BY WeekStart\r\n" +
                "OPTION (RECOMPILE);";
        }

        /// <summary>Detected prompt languages in the window, with the distinct people behind each (see <see cref="BuildCopilotKeyPhrasesQuery"/>).</summary>
        internal static string BuildCopilotLanguagesQuery(int top = 8)
        {
            return
                $"SELECT TOP {top} l.[name] AS Label, CAST(COUNT_BIG(*) AS float) AS Value, COUNT(DISTINCT i.user_id) AS People\r\n" +
                "FROM dbo.copilot_interactions AS i\r\n" +
                "INNER JOIN dbo.languages AS l ON l.id = i.language_id\r\n" +
                "WHERE i.created_utc >= @from AND i.language_id IS NOT NULL" + InteractionUserScope + "\r\n" +
                "GROUP BY l.[name] ORDER BY Value DESC\r\n" +
                "OPTION (RECOMPILE);";
        }

        internal static string BuildCopilotUsersQuery(DateTime from, DateTime? today = null)
        {
            var wb = WeekBucket("au.time_stamp");
            return
                $"SELECT {wb} AS WeekStart, CAST(COUNT(DISTINCT au.user_id) AS float) AS Value\r\n" +
                "FROM dbo.copilot_chats AS c "
                + SelectCopilotAuditJoin(from, hasAgentFilter: false, today)
                + " WHERE au.time_stamp >= @from" + AuditUserScope + "\r\n" +
                $"GROUP BY {wb} ORDER BY WeekStart\r\n" +
                "OPTION (RECOMPILE);";
        }

        internal static string SelectCopilotAuditJoin(
            DateTime from,
            bool hasAgentFilter,
            DateTime? today = null)
        {
            // Always the natural join - see the measurements on CopilotAuditNaturalJoin. The parameters
            // are kept so callers (and tests) still express intent, and so a future, re-measured rule
            // has somewhere to live.
            return CopilotAuditNaturalJoin;
        }

        private static List<Task<ReportChart>> CopilotAgentCharts(
            DateTime from,
            List<DateTime> weekSpine,
            int topAgents,
            string agentName)
        {
            var agents = BuildCopilotAgentsQuery(from, topAgents, hasAgentFilter: !string.IsNullOrEmpty(agentName));
            var displaySql = DisplaySql(agents, from, agentName);
            var rowsTask = QueryNamedWeeksAsync(agents, from, agentName, 60);

            return new List<Task<ReportChart>>
            {
                RunGroupedCategoryAsync("copilot-agent-totals", "Top Copilot agents by total executions",
                    "Total executions for each selected agent across the reporting period.",
                    "Executions", rowsTask, displaySql),
                RunGroupedTimeSeriesAsync("copilot-agent-interactions", "Copilot agent interactions per week",
                    "Weekly interactions for the most-used Copilot agents matching the current filters.",
                    "Interactions", rowsTask, displaySql, weekSpine),
            };
        }

        /// <summary>
        /// The Copilot agents area's one query: each charted agent's executions per week, and the distinct people who used
        /// it across the window (<c>People</c>), so that a reader without See PII is shown only agents five or more people
        /// used (#844) - a personal agent's figures are one person's use.
        /// </summary>
        /// <remarks>
        /// <para>It returns the <paramref name="topAgents"/> most-used agents (<c>InTop</c>, today's chart for a reader with
        /// See PII) and, beside them, the most-used agents of <c>@minimumPeople</c> or more people, so a reader without the
        /// permission gets the top N of the agents they may see (<see cref="ReportChart.CategoriesBelowTheTop"/>). Agents
        /// used by fewer people are ranked apart and never returned below the top N, so changing N or the name filter tells
        /// that reader nothing about them.</para>
        /// <para>People are counted in the same pass: the rows are grouped by agent, week and person, and a person's first
        /// week with the agent in the window counts them once (<c>ROW_NUMBER() ... = 1</c>), so the weeks' sum is the
        /// distinct people. An audit event with no user adds executions but nobody. A second aggregate over the join
        /// would read <c>audit_events</c> twice. The same groups give each week's own people (<c>WeekPeople</c>), which
        /// decide whether that reader is given the week.</para>
        /// <para>MEASURED at the 200k-user design point (synthetic: 200,000 people, 3,000 agents of which 1,500 personal
        /// and 500 team agents, 4,000,000 <c>copilot_chats</c> a year of which 1,600,000 agent turns, 6,000,000
        /// <c>audit_events</c>; production indexes; medians of 9 warm runs after a discarded cold one, before -> after):</para>
        /// <code>
        ///   window                    logical reads          elapsed ms        CPU ms
        ///   1 month                   105,808 -> 105,875     1,378 -> 1,479    1,407 -> 1,484
        ///   3 months                  153,371 -> 153,371     2,230 -> 2,567    2,125 -> 2,515
        ///   6 months                  236,431 -> 236,431     2,376 -> 3,002    2,390 -> 2,954
        ///   6 months, name filter      66,509 ->  66,509     1,616 -> 1,593    1,625 -> 1,594
        /// </code>
        /// <para>The plan reads the same pages through the same operators; it adds one in-memory sort of the agent, week
        /// and person groups (656,076 rows at 6 months), using 91 MB rather than 47 MB, with no spill. The query's memory
        /// grant comes from an existing over-estimate of the join (2.2 GB granted for 47 MB used) and grows with it, to
        /// 2.9 GB. The cost grows with the agent turns in the window, and every answer is cached for 60 seconds.</para>
        /// </remarks>
        internal static string BuildCopilotAgentsQuery(DateTime from, int topAgents, bool hasAgentFilter)
        {
            var wb = WeekBucket("au.time_stamp");
            var auditJoin = SelectCopilotAuditJoin(from, hasAgentFilter);
            return
                "WITH EligibleAgents AS (\r\n" +
                "    SELECT id\r\n" +
                "    FROM dbo.copilot_agents\r\n" +
                "    WHERE @agentName IS NULL OR CHARINDEX(@agentName, ISNULL(name, '')) > 0\r\n" +
                "),\r\n" +
                "AgentPersonWeeks AS (\r\n" +
                "    SELECT c.agent_id AS AgentKey,\r\n" +
                $"           {wb} AS WeekStart,\r\n" +
                "           COUNT_BIG(*) AS InteractionCount,\r\n" +
                "           CASE WHEN au.user_id IS NOT NULL THEN 1 ELSE 0 END AS IsPerson,\r\n" +
                "           CASE WHEN au.user_id IS NOT NULL\r\n" +
                $"                 AND ROW_NUMBER() OVER (PARTITION BY c.agent_id, au.user_id ORDER BY {wb}) = 1\r\n" +
                "                THEN 1 ELSE 0 END AS FirstWeekOfPerson\r\n" +
                "    FROM dbo.copilot_chats AS c\r\n" +
                "    " + auditJoin + "\r\n" +
                "    JOIN EligibleAgents AS eligible ON c.agent_id = eligible.id\r\n" +
                "    WHERE au.time_stamp >= @from" + AuditUserScope + "\r\n" +
                // One turn, one execution, and maker testing in the Copilot Studio test pane is not agent use (#699).
                "      AND " + Common.Entities.Copilot.CopilotTurnSql.CountedTurn("c") + "\r\n" +
                "      AND " + Common.Entities.Copilot.CopilotTurnSql.NotMakerTesting("c.app_host") + "\r\n" +
                $"    GROUP BY c.agent_id, {wb}, au.user_id\r\n" +
                "),\r\n" +
                "AgentWeeks AS (\r\n" +
                "    SELECT AgentKey, WeekStart,\r\n" +
                "           SUM(InteractionCount) AS InteractionCount,\r\n" +
                "           SUM(IsPerson) AS WeekPeople,\r\n" +
                "           SUM(FirstWeekOfPerson) AS FirstTimePeople\r\n" +
                "    FROM AgentPersonWeeks\r\n" +
                "    GROUP BY AgentKey, WeekStart\r\n" +
                "),\r\n" +
                "AgentWeeksWithTotals AS (\r\n" +
                "    SELECT AgentKey, WeekStart, InteractionCount, WeekPeople,\r\n" +
                "           SUM(InteractionCount) OVER (PARTITION BY AgentKey) AS TotalInteractions,\r\n" +
                "           SUM(FirstTimePeople) OVER (PARTITION BY AgentKey) AS People\r\n" +
                "    FROM AgentWeeks\r\n" +
                "),\r\n" +
                "RankedAgentWeeks AS (\r\n" +
                "    SELECT AgentKey, WeekStart, InteractionCount, WeekPeople, People,\r\n" +
                "           DENSE_RANK() OVER (ORDER BY TotalInteractions DESC, AgentKey) AS PopularityRank,\r\n" +
                "           DENSE_RANK() OVER (PARTITION BY CASE WHEN People >= @minimumPeople THEN 1 ELSE 0 END\r\n" +
                "                              ORDER BY TotalInteractions DESC, AgentKey) AS RankAmongItsSize\r\n" +
                "    FROM AgentWeeksWithTotals\r\n" +
                ")\r\n" +
                "SELECT ranked.AgentKey AS SeriesKey,\r\n" +
                "       COALESCE(NULLIF(LTRIM(RTRIM(agent.name)), ''), NULLIF(LTRIM(RTRIM(agent.agent_id)), ''), '(unnamed agent)') AS SeriesName,\r\n" +
                "       ranked.WeekStart,\r\n" +
                "       CAST(ranked.InteractionCount AS float) AS Value,\r\n" +
                "       CAST(ranked.WeekPeople AS int) AS WeekPeople,\r\n" +
                "       CAST(ranked.People AS int) AS People,\r\n" +
                $"       CAST(CASE WHEN ranked.PopularityRank <= {topAgents} THEN 1 ELSE 0 END AS bit) AS InTop\r\n" +
                "FROM RankedAgentWeeks AS ranked\r\n" +
                "JOIN dbo.copilot_agents AS agent ON ranked.AgentKey = agent.id\r\n" +
                $"WHERE ranked.PopularityRank <= {topAgents}\r\n" +
                $"   OR (ranked.People >= @minimumPeople AND ranked.RankAmongItsSize <= {topAgents})\r\n" +
                "ORDER BY SeriesName, WeekStart\r\n" +
                "OPTION (RECOMPILE);";
        }

        // One line per workload, each counting the distinct people active on ANY day of the week.
        //
        // The importer asks Graph for each workload's user-detail report one date at a time
        // ("(date=yyyy-MM-dd)", AbstractDailyActivityLoader), and Microsoft documents that form as
        // returning the users who performed activity on that date. A report date is therefore
        // POSITIVE-ONLY: it lists that day's active people and nobody else. Reading one date per week
        // counted only that day's people as the week's - someone active on Monday alone vanished from
        // a week charted from its Sunday - so every imported day of the week is read.
        //
        // A day with no rows is a hole unless the importer's durable provenance ledger records a
        // successfully empty report AND SQL agrees. A confirmed key miss keeps the historical
        // row-presence rule; contradictory facts, scoped/partial saves and unavailable state cannot verify a week.
        internal static List<Task<ReportChart>> UsageCharts(DateTime from, List<DateTime> weekSpine,
            UsageReportCoverageStore coverage = null, Func<string, Task<List<UsageWeekRow>>> queryWeeks = null,
            CancellationToken cancellationToken = default)
        {
            var workloads = new[]
            {
                new { Table = "dbo.teams_user_activity_log", Name = "Teams", CoverageSource = "teams" },
                new { Table = "dbo.outlook_user_activity_log", Name = "Outlook", CoverageSource = "outlook" },
                new { Table = "dbo.onedrive_user_activity_log", Name = "OneDrive", CoverageSource = "onedrive" },
                new { Table = "dbo.sharepoint_user_activity_log", Name = "SharePoint", CoverageSource = "sharepoint" },
                new { Table = "dbo.yammer_user_activity_log", Name = "Viva Engage", CoverageSource = "yammer" },
            };

            var series = workloads.Select(w => new SeriesQuery
            {
                Name = w.Name,
                Body = UsageWeeklyActiveUsersQuery(w.Table),
                CoverageSource = w.CoverageSource,
            }).ToList();

            // Only weeks whose every day Graph has settled: a week still inside the report lag would be
            // short of days for a reason that is not a missed import, and read as one.
            var settled = SettledThrough();
            var settledWeeks = weekSpine.Where(week => week.AddDays(6) <= settled).ToList();

            return new List<Task<ReportChart>>
            {
                WeeksOfPeople(RunMultiTimeSeriesAsync("usage-active-users", "Weekly active users by workload",
                    "Distinct users active in each completed week. Weeks with no usage report yet are left blank rather than shown as zero.",
                    "Active users", series, from, settledWeeks, settled, coverage, queryWeeks, cancellationToken)),
            };
        }

        /// <summary>
        /// One workload's weekly active users: the distinct people with a report row - and Microsoft's last
        /// activity date inside the week - on ANY day of each week from <c>@from</c> to the week starting
        /// <c>@through</c>, plus whether each individual date has any report rows.
        /// </summary>
        /// <remarks>
        /// Shaped like Licence activity's weekly scoring (<c>LicenceActivitySql</c>): one pass over the window
        /// collapses the rows to one per (week, person) and only then counts them, with the week derived from
        /// each row's own date. A range join from a week list into the report table would rescan it once per
        /// week, and a <c>COUNT(DISTINCT ...)</c> over the raw rows is the form Licence activity measured at
        /// 141.6 s, against 7.9 s for one pinned day per week, at 300k users over 180 days. Every column read
        /// is in <c>IX_date</c> (<c>[date], [last_activity_date]</c> INCLUDE <c>[user_id]</c>), so the activity
        /// read is one index-only range seek. Row presence is one <c>TOP (1)</c> seek per day,
        /// deliberately NOT narrowed to the reader's scope: whether a day has stored rows is a fact about
        /// the import, and a scope with nobody active that day must not make the day look missing.
        /// </remarks>
        internal static string UsageWeeklyActiveUsersQuery(string table)
        {
            var rowWeek = "DATEADD(DAY, -(DATEDIFF(DAY, 0, activity.[date]) % 7), CAST(activity.[date] AS date))";

            return
                "WITH WeekStarts AS (\r\n" +
                "    SELECT @from AS WeekStart\r\n" +
                "    UNION ALL\r\n" +
                "    SELECT DATEADD(DAY, 7, WeekStart)\r\n" +
                "    FROM WeekStarts\r\n" +
                "    WHERE WeekStart < @through\r\n" +
                "),\r\n" +
                "-- Whether each settled date has any report rows. Durable empty-day provenance is merged\r\n" +
                "-- by the caller so an empty Graph report is distinct from a missing import.\r\n" +
                "CoverageDays AS (\r\n" +
                "    SELECT weeks.WeekStart,\r\n" +
                "           DATEADD(DAY, week_days.n, weeks.WeekStart) AS CoverageDate,\r\n" +
                "           CAST(CASE WHEN present.Imported IS NULL THEN 0 ELSE 1 END AS bit) AS HasRows\r\n" +
                "    FROM WeekStarts AS weeks\r\n" +
                "    CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6)) AS week_days (n)\r\n" +
                "    OUTER APPLY (\r\n" +
                "        SELECT TOP (1) 1 AS Imported\r\n" +
                $"        FROM {table} AS available\r\n" +
                "        WHERE available.[date] >= DATEADD(DAY, week_days.n, weeks.WeekStart)\r\n" +
                "          AND available.[date] < DATEADD(DAY, week_days.n + 1, weeks.WeekStart)\r\n" +
                "          AND available.[date] < DATEADD(DAY, 1, @settled)\r\n" +
                "    ) AS present\r\n" +
                "),\r\n" +
                "-- Everyone active on any day of the week, once per week.\r\n" +
                "PerUserWeek AS (\r\n" +
                $"    SELECT {rowWeek} AS WeekStart, activity.user_id\r\n" +
                $"    FROM {table} AS activity\r\n" +
                "    WHERE activity.[date] >= @from\r\n" +
                "      AND activity.[date] < DATEADD(DAY, 7, @through)\r\n" +
                "      AND activity.[date] < DATEADD(DAY, 1, @settled)\r\n" +
                $"      AND activity.last_activity_date >= {rowWeek}\r\n" +
                $"      AND activity.last_activity_date < DATEADD(DAY, 7, {rowWeek})" + UsageActivityScope + "\r\n" +
                $"    GROUP BY {rowWeek}, activity.user_id\r\n" +
                "),\r\n" +
                "WeeklyActive AS (\r\n" +
                "    SELECT WeekStart, COUNT_BIG(*) AS Users\r\n" +
                "    FROM PerUserWeek\r\n" +
                "    GROUP BY WeekStart\r\n" +
                ")\r\n" +
                "SELECT coverage.WeekStart,\r\n" +
                "       CAST(ISNULL(active.Users, 0) AS float) AS Value,\r\n" +
                "       coverage.CoverageDate,\r\n" +
                "       coverage.HasRows\r\n" +
                "FROM CoverageDays AS coverage\r\n" +
                "LEFT JOIN WeeklyActive AS active ON active.WeekStart = coverage.WeekStart\r\n" +
                "ORDER BY coverage.WeekStart, coverage.CoverageDate\r\n" +
                // The recursion is bounded by the @through predicate above, so no arbitrary
                // depth cap is needed (a cap silently errors if the window is ever widened).
                "OPTION (MAXRECURSION 0);";
        }

        // SharePoint / OneDrive audit events = audit_events joined to event_meta_sharepoint (which is
        // what makes an audit event a SharePoint one; audit_events also holds other workloads).
        private List<Task<ReportChart>> SpoAuditCharts(DateTime from, List<DateTime> weekSpine, bool countPeople)
        {
            const string join = "FROM dbo.audit_events AS au JOIN dbo.event_meta_sharepoint AS sp ON au.id = sp.event_id WHERE au.time_stamp >= @from" + AuditUserScope;

            var wb = WeekBucket("au.time_stamp");
            var ops =
                $"SELECT {wb} AS WeekStart, CAST(COUNT(*) AS float) AS Value\r\n" +
                join + "\r\n" +
                $"GROUP BY {wb} ORDER BY WeekStart;";

            // Aggregate by the operation FOREIGN KEY first, then resolve the ten winning names from
            // the small lookup table. Joining event_operations up-front instead would resolve a name
            // for every audit event in the window (millions of lookups) just to group them again.
            var byType =
                "WITH OperationTotals AS (\r\n" +
                "    SELECT TOP 10 au.operation_id, COUNT_BIG(*) AS Operations\r\n" +
                "    FROM dbo.audit_events AS au\r\n" +
                "    JOIN dbo.event_meta_sharepoint AS sp ON au.id = sp.event_id\r\n" +
                "    WHERE au.time_stamp >= @from" + AuditUserScope + "\r\n" +
                "    GROUP BY au.operation_id\r\n" +
                "    ORDER BY Operations DESC\r\n" +
                ")\r\n" +
                "SELECT ISNULL(eo.operation_name, '(unknown)') AS Label, CAST(totals.Operations AS float) AS Value\r\n" +
                "FROM OperationTotals AS totals\r\n" +
                "LEFT JOIN dbo.event_operations AS eo ON totals.operation_id = eo.id\r\n" +
                "ORDER BY Value DESC;";

            var people = countPeople ? CountPeopleAsync("spo-operations", BuildWeeklyPeopleQuery(wb, "au.user_id", join), from, _contexts) : null;

            return new List<Task<ReportChart>>
            {
                WithWeekPeople(RunTimeSeriesAsync("spo-operations", "File activity per week",
                    "SharePoint & OneDrive audit operations each week.", "Operations", "Operations", ops, from, weekSpine, contexts: _contexts),
                    people, addUpToAShownTotal: true),
                WithPeriodPeople(RunCategoryAsync("spo-by-type", "Activity by operation",
                    "The most common SharePoint & OneDrive operations across the window.", "Operations", byType, from, contexts: _contexts), people),
            };
        }

        // Web traffic captured by the page tracker: hits (page views), joined to sessions -> users
        // for distinct visitors.
        private List<Task<ReportChart>> WebTrafficCharts(DateTime from, List<DateTime> weekSpine)
        {
            var wbHits = WeekBucket("hit_timestamp");
            var views =
                $"SELECT {wbHits} AS WeekStart, CAST(COUNT(*) AS float) AS Value\r\n" +
                "FROM dbo.hits WHERE hit_timestamp >= @from" + HitsTableScope + "\r\n" +
                $"GROUP BY {wbHits} ORDER BY WeekStart;";

            var wbH = WeekBucket("h.hit_timestamp");
            var visitors =
                $"SELECT {wbH} AS WeekStart, CAST(COUNT(DISTINCT s.user_id) AS float) AS Value\r\n" +
                "FROM dbo.hits AS h JOIN dbo.sessions AS s ON h.session_id = s.id WHERE h.hit_timestamp >= @from" + VisitorSessionScope + "\r\n" +
                $"GROUP BY {wbH} ORDER BY WeekStart;";

            var visitorsChart = WeeksOfPeople(RunTimeSeriesAsync("web-visitors", "Unique visitors per week",
                "Distinct users seen on tracked pages each week.", "Visitors", "Unique visitors", visitors, from, weekSpine, contexts: _contexts));

            return new List<Task<ReportChart>>
            {
                // The visitors of a week are the people behind its page views, so they are not counted again.
                WithWeekPeople(RunTimeSeriesAsync("web-page-views", "Page views per week",
                    "Total tracked page views each week.", "Page views", "Page views", views, from, weekSpine, contexts: _contexts),
                    PeopleOfChartAsync(visitorsChart), addUpToAShownTotal: false),
                visitorsChart,
            };
        }

        private List<Task<ReportChart>> CallsCharts(DateTime from, List<DateTime> weekSpine, bool countPeople)
        {
            var wb = WeekBucket("[start]");
            var calls =
                $"SELECT {wb} AS WeekStart, CAST(COUNT(*) AS float) AS Value\r\n" +
                "FROM dbo.call_records WHERE [start] >= @from" + CallOrganiserScope + "\r\n" +
                $"GROUP BY {wb} ORDER BY WeekStart;";

            var minutes =
                $"SELECT {wb} AS WeekStart, CAST(SUM(CAST(DATEDIFF(SECOND, [start], [end]) AS bigint)) / 60.0 AS float) AS Value\r\n" +
                "FROM dbo.call_records WHERE [start] >= @from" + CallOrganiserScope + "\r\n" +
                $"GROUP BY {wb} ORDER BY WeekStart;";

            // A call is counted by its organiser, the person the import and the global filter attribute it to.
            var people = countPeople
                ? CountPeopleAsync("calls-count", BuildWeeklyPeopleQuery(wb, "organizer_id",
                    "FROM dbo.call_records WHERE [start] >= @from" + CallOrganiserScope), from, _contexts)
                : null;

            return new List<Task<ReportChart>>
            {
                WithWeekPeople(RunTimeSeriesAsync("calls-count", "Teams calls per week",
                    "Number of Teams calls started each week.", "Calls", "Calls", calls, from, weekSpine, contexts: _contexts), people, addUpToAShownTotal: false),
                WithWeekPeople(RunTimeSeriesAsync("calls-minutes", "Call minutes per week",
                    "Total Teams call duration each week (minutes).", "Minutes", "Minutes", minutes, from, weekSpine, contexts: _contexts), people, addUpToAShownTotal: false),
            };
        }

        private List<Task<ReportChart>> EmailsCharts(DateTime from, List<DateTime> weekSpine, bool countPeople)
        {
            var wb = WeekBucket("sent_date");
            var emails =
                $"SELECT {wb} AS WeekStart, CAST(COUNT(*) AS float) AS Value\r\n" +
                "FROM dbo.sent_emails WHERE sent_date >= @from" + MailboxScope + "\r\n" +
                $"GROUP BY {wb} ORDER BY WeekStart;";

            var people = countPeople
                ? CountPeopleAsync("emails-sent", BuildWeeklyPeopleQuery(wb, "user_id",
                    "FROM dbo.sent_emails WHERE sent_date >= @from" + MailboxScope), from, _contexts)
                : null;

            return new List<Task<ReportChart>>
            {
                WithWeekPeople(RunTimeSeriesAsync("emails-sent", "Emails sent per week",
                    "Sent emails imported from mailboxes each week.", "Emails", "Emails sent", emails, from, weekSpine, contexts: _contexts), people, addUpToAShownTotal: false),
            };
        }

        #endregion

        #region People behind the figures, for a reader without See PII

        /// <summary>
        /// The distinct people behind each week of an activity count, and - added up over the weeks - behind the whole
        /// period (#844). Run beside a chart only for a reader without See PII, over the same rows and the same scope.
        /// </summary>
        /// <remarks>
        /// One pass collapses the rows to one per (week, person), and only those are counted: a person's first week counts
        /// them for the period, so nothing is read twice. Activity by nobody the import could identify keeps its week in the
        /// answer with no people, which is how it is told apart from a week that wasn't counted.
        /// </remarks>
        /// <param name="week">The week expression, over a compile-time column name (<see cref="WeekBucket"/>).</param>
        /// <param name="person">The compile-time name of the column holding the person.</param>
        /// <param name="source">The chart's own <c>FROM ... WHERE</c>, scope marker included.</param>
        internal static string BuildWeeklyPeopleQuery(string week, string person, string source, bool recompile = false)
        {
            return
                "WITH PersonWeeks AS (\r\n" +
                $"    SELECT {week} AS WeekStart, {person} AS PersonId,\r\n" +
                $"           ROW_NUMBER() OVER (PARTITION BY {person} ORDER BY {week}) AS PersonWeek\r\n" +
                "    " + source + "\r\n" +
                $"    GROUP BY {week}, {person}\r\n" +
                ")\r\n" +
                "SELECT WeekStart, COUNT(PersonId) AS People,\r\n" +
                "       COUNT(CASE WHEN PersonWeek = 1 THEN PersonId END) AS FirstTimePeople\r\n" +
                "FROM PersonWeeks\r\n" +
                "GROUP BY WeekStart" + (recompile ? "\r\nOPTION (RECOMPILE);" : ";");
        }

        /// <summary>Runs a people query. Null when it failed: the chart then withholds what it could not check.</summary>
        private static async Task<List<WeekPeopleRow>> CountPeopleAsync(string chartKey, string body, DateTime from,
            IAnalyticsDbContextFactory contexts = null)
        {
            try
            {
                using (var db = (contexts ?? DefaultAnalyticsDbContextFactory.Instance).Create())
                {
                    db.Database.CommandTimeout = QueryTimeoutSecs;
                    return await db.Database
                        .SqlQuery<WeekPeopleRow>(Scoped(body), ScopedParameters(new SqlParameter("@from", from)))
                        .ToListAsync();
                }
            }
            catch (Exception ex)
            {
                LogQueryFailure(ReportQueryFailure.From(ex), chartKey + "/people");
                return null;
            }
        }

        /// <summary>The weekly people a headcount chart has already counted; null when it failed.</summary>
        private static async Task<List<WeekPeopleRow>> PeopleOfChartAsync(Task<ReportChart> headcount)
        {
            var points = (await headcount).Series?.FirstOrDefault()?.Points;
            return points?.Select(p => new WeekPeopleRow { WeekStart = p.WeekStart, People = (int)(p.Value ?? 0) }).ToList();
        }

        /// <summary>A chart whose weeks each count people, so a week of one to four is withheld from a reader without See PII.</summary>
        private static async Task<ReportChart> WeeksOfPeople(Task<ReportChart> task)
        {
            var chart = await task;
            chart.WeekPeople = ReportWeekPeople.IsTheValue;
            return chart;
        }

        /// <summary>Gives an activity chart the people behind each of its weeks. A null task leaves the chart as it is.</summary>
        private static async Task<ReportChart> WithWeekPeople(Task<ReportChart> task, Task<List<WeekPeopleRow>> peopleTask,
            bool addUpToAShownTotal)
        {
            var chart = await task;
            if (peopleTask != null) SetWeekPeople(chart, await peopleTask, addUpToAShownTotal);
            return chart;
        }

        internal static void SetWeekPeople(ReportChart chart, List<WeekPeopleRow> people, bool addUpToAShownTotal)
        {
            chart.WeekPeople = ReportWeekPeople.Counted;
            chart.WeeksAddUpToAShownTotal = addUpToAShownTotal;
            foreach (var point in (chart.Series ?? new List<ReportSeries>()).SelectMany(line => line.Points))
            {
                // No activity needs nobody. Otherwise a week that is missing from the count was not checked.
                point.People = people?.Find(row => row.WeekStart.Date == point.WeekStart)?.People ?? (point.Value == 0 ? 0 : (int?)null);
            }
        }

        /// <summary>Holds a chart of the whole period to the people behind it. A null task leaves the chart as it is.</summary>
        private static async Task<ReportChart> WithPeriodPeople(Task<ReportChart> task, Task<List<WeekPeopleRow>> peopleTask)
        {
            var chart = await task;
            if (peopleTask == null) return chart;
            chart.FlooredOnPeriodPeople = true;
            chart.PeriodPeople = (await peopleTask)?.Sum(row => row.FirstTimePeople);
            return chart;
        }

        private static async Task<ReportChart> WithSentimentPeople(Task<ReportChart> task, Task<List<WeekPeopleRow>> peopleTask)
        {
            var chart = await task;
            SetSentimentPeople(chart, await peopleTask);
            return chart;
        }

        internal static void SetSentimentPeople(ReportChart chart, List<WeekPeopleRow> people)
        {
            // Every week with a mean is one with people behind it, even when the mean is zero.
            chart.WeekPeople = ReportWeekPeople.Counted;
            foreach (var point in (chart.Series ?? new List<ReportSeries>()).SelectMany(line => line.Points))
                point.People = people?.Find(row => row.WeekStart.Date == point.WeekStart)?.People;

            // The coverage counts scored prompts and all prompts: when somebody's were scored, theirs is the smaller group.
            chart.FlooredOnPeriodPeople = true;
            var scored = people?.Sum(row => row.FirstTimePeople);
            chart.PeriodPeople = scored > 0 ? scored : people?.Sum(row => row.FirstTimePeopleOfAnyRecord ?? 0);
        }

        #endregion

        #region Query runners

        /// <summary>
        /// Runs a single-series weekly query and gap-fills missing weeks with <paramref name="missingValue"/>
        /// (zero by default, since most of these charts count events and "no rows" really is "nothing
        /// happened"). Pass null for averages, where a week with no rows means "not measured" rather than
        /// zero - drawing an unscored week as 0 sentiment would read as "neutral", which is a different
        /// and wrong answer.
        /// </summary>
        private static async Task<ReportChart> RunTimeSeriesAsync(string key, string title, string description,
            string valueLabel, string seriesName, string body, DateTime from, List<DateTime> weekSpine,
            double? missingValue = 0, IAnalyticsDbContextFactory contexts = null)
        {
            var chart = new ReportChart
            {
                Key = key,
                Title = title,
                Description = description,
                Type = "timeseries",
                ValueLabel = valueLabel,
                Sql = DisplaySql(body, from),
            };

            try
            {
                var rows = await QueryWeeksAsync(body, from, contexts);
                chart.Series = new List<ReportSeries>
                {
                    new ReportSeries { Name = seriesName, Points = FillWeeks(weekSpine, rows, missingValue) },
                };
            }
            catch (Exception ex)
            {
                MarkQueryFailed(chart, ex);
            }

            return chart;
        }

        /// <summary>
        /// The weekly prompt-sentiment line, plus how many of the period's prompts were scored at all. The mean alone
        /// cannot say whether it stands for every prompt or a sliver of them - sentiment can be switched off, and short,
        /// old, deferred or unsupported-language prompts are never scored - so the chart carries the
        /// <see cref="ReportChart.Coverage"/> the SPA states beside it. Both come from the one query.
        /// </summary>
        private async Task<ReportChart> CopilotSentimentChartAsync(string body, DateTime from, List<DateTime> weekSpine)
        {
            const string key = "copilot-sentiment";
            var chart = new ReportChart
            {
                Key = key,
                Title = "Prompt sentiment over time",
                Description = "Weekly average of Azure AI Language's confidence (0 to 1) that each scored Copilot prompt is worded "
                    + "positively. It is not satisfaction or prompt quality: neutral instructions score near 0, so low averages are "
                    + "normal. Weeks with no scored prompts are left as gaps, not zero.",
                Type = "timeseries",
                ValueLabel = "Sentiment",
                Sql = DisplaySql(body, from),
            };

            try
            {
                List<SentimentWeekRow> rows;
                using (var db = _contexts.Create())
                {
                    db.Database.CommandTimeout = QueryTimeoutSecs;
                    rows = await db.Database
                        .SqlQuery<SentimentWeekRow>(Scoped(body), ScopedParameters(new SqlParameter("@from", from)))
                        .ToListAsync();
                }

                // A week whose prompts were all left unscored has no mean: a gap, never a zero (see BuildCopilotSentimentQuery).
                var means = rows
                    .Where(r => r.Value.HasValue)
                    .Select(r => new WeekValueRow { WeekStart = r.WeekStart, Value = r.Value.Value })
                    .ToList();
                chart.Series = new List<ReportSeries>
                {
                    new ReportSeries { Name = "Average sentiment", Points = FillWeeks(weekSpine, means, missingValue: null) },
                };
                chart.Coverage = SentimentCoverage(rows);
            }
            catch (Exception ex)
            {
                MarkQueryFailed(chart, ex);
            }

            return chart;
        }

        /// <summary>How many of the period's prompts have a sentiment score, out of all of them.</summary>
        internal static ReportChartCoverage SentimentCoverage(IEnumerable<SentimentWeekRow> rows)
        {
            var coverage = new ReportChartCoverage();
            foreach (var row in rows)
            {
                coverage.Scored += row.Scored;
                coverage.Total += row.Prompts;
            }
            return coverage;
        }

        /// <summary>Runs one weekly query per series and combines them into a single multi-line chart.</summary>
        private static async Task<ReportChart> RunMultiTimeSeriesAsync(string key, string title, string description,
            string valueLabel, List<SeriesQuery> series, DateTime from, List<DateTime> weekSpine, DateTime settled,
            UsageReportCoverageStore coverage, Func<string, Task<List<UsageWeekRow>>> queryWeeks, CancellationToken cancellationToken)
        {
            var chart = new ReportChart
            {
                Key = key,
                Title = title,
                Description = description,
                Type = "timeseries",
                ValueLabel = valueLabel,
            };

            if (weekSpine.Count == 0)
            {
                chart.Series = series.Select(s => new ReportSeries { Name = s.Name }).ToList();
                return chart;
            }

            var lastWeek = weekSpine[weekSpine.Count - 1];
            queryWeeks = queryWeeks ?? (sql => QueryUsageWeeksAsync(sql, from, lastWeek, settled, cancellationToken: cancellationToken));

            // Show one representative query; each series uses the same shape against its own table.
            chart.Sql = "-- One query per workload (below is representative); the chart runs one per series.\r\n" +
                        DisplaySql(series.First().Body, from, lastWeek, settled);

            var rowsBySeries = new List<KeyValuePair<string, List<WeekValueRow>>>();
            var incompleteWeeksBySeries = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);
            var warnings = new List<string>();
            var warningFacts = new List<ReportSeriesWarning>();
            var fetched = new List<(SeriesQuery Query, List<UsageWeekRow> Rows)>();
            var coverageRead = await UsageReportCoverageStore.BeginPublicationAsync(UsageReportCoverageStore.WeeklySources,
                from, lastWeek.AddDays(6), () => coverage ?? UsageReportCoverageStore.Open(new AppConfig(), readTimeout: TimeSpan.FromSeconds(3)),
                cancellationToken);
            async Task ProjectFetchedAsync(int sourcesStillToQuery = 0)
            {
                if (fetched.Count == 0) return;
                // Each successful source has one closing range read after its facts. A timeout may
                // require an early projection to decide whether we have enough to draw; never reread it.
                var outcomesBySource = await coverageRead.ReadStableOutcomesAsync(
                    fetched.Select(item => item.Query.CoverageSource).ToArray(), sourcesStillToQuery, cancellationToken);
                foreach (var item in fetched)
                {
                    var outcomes = outcomesBySource[item.Query.CoverageSource];
                    var aggregated = AggregateUsageWeekRows(item.Rows, outcomes);
                    rowsBySeries.Add(new KeyValuePair<string, List<WeekValueRow>>(item.Query.Name, aggregated.WeeklyRows));
                    incompleteWeeksBySeries[item.Query.Name] = aggregated.IncompleteWeeks;
                }
                fetched.Clear();
            }

            // Sequentially per series keeps a bounded number of concurrent contexts (the area itself
            // already runs in parallel with other areas' charts); each is one index-only range seek
            // plus a seek per day for the import coverage.
            for (var i = 0; i < series.Count; i++)
            {
                var sq = series[i];
                try
                {
                    fetched.Add((sq, await queryWeeks(sq.Body)));
                }
                catch (Exception ex)
                {
                    // Every reader sees this: the reason and an error reference, never SqlClient's text.
                    cancellationToken.ThrowIfCancellationRequested();
                    var failure = ReportQueryFailure.From(ex);
                    LogQueryFailure(failure, key + "/" + sq.Name);
                    warnings.Add($"{sq.Name}: {failure.EnglishText}");
                    warningFacts.Add(new ReportSeriesWarning
                    {
                        Series = sq.Name,
                        Reason = "loadFailed",
                        Error = failure.EnglishText,
                        ErrorReason = failure.Reason,
                        ErrorReference = failure.Reference,
                    });

                    // Give up on the rest only once we already have something to draw. Bailing out on
                    // the very first timeout would blank the whole chart - the exact failure this
                    // partial-rendering behaviour exists to prevent - because the workloads are queried
                    // in a fixed order and the first one is not special. Once at least one series has
                    // data we stop, so a struggling database costs one extra timeout, not one per
                    // remaining workload.
                    if (IsQueryTimeout(ex))
                    {
                        // HasRows describes the tenant, not the reader's scope. Only a positive scoped
                        // count can justify stopping without verification; reserve time for later sources otherwise.
                        var hasScopedActivity = fetched.Any(item => item.Rows.Any(day => day.Value > 0));
                        await ProjectFetchedAsync(hasScopedActivity ? 0 : series.Count - i - 1);
                    }
                    if (ShouldStopAfterSeriesFailure(ex, rowsBySeries, incompleteWeeksBySeries))
                    {
                        warnings.Add("Remaining workloads were not attempted after the database timeout");
                        warningFacts.AddRange(series
                            .Skip(i + 1)
                            .Select(remaining => new ReportSeriesWarning
                            {
                                Series = remaining.Name,
                                Reason = "notAttempted",
                            }));
                        break;
                    }
                }
            }

            await ProjectFetchedAsync();
            return CompleteMultiTimeSeries(chart, rowsBySeries, warnings, weekSpine, warningFacts, incompleteWeeksBySeries);
        }

        internal static UsageWeekAggregation AggregateUsageWeekRows(
            IEnumerable<UsageWeekRow> dailyRows,
            IDictionary<DateTime, string> outcomes)
        {
            var result = new UsageWeekAggregation();
            foreach (var week in dailyRows.GroupBy(row => row.WeekStart.Date))
            {
                var days = week.ToList();
                var hasRows = days.Any(day => day.HasRows);
                var fullyCovered = days.All(day => IsUsageDayCovered(day, outcomes));

                // A week with no activity rows is a real zero only when all seven days are proven.
                // If some rows exist, keep charting them but flag the lower-bound week as incomplete.
                if (hasRows || fullyCovered)
                {
                    result.WeeklyRows.Add(new WeekValueRow
                    {
                        WeekStart = week.Key,
                        Value = days[0].Value,
                    });
                }
                if (hasRows && !fullyCovered) result.IncompleteWeeks.Add(week.Key);
            }
            return result;
        }

        private static bool IsUsageDayCovered(UsageWeekRow day, IDictionary<DateTime, string> outcomes)
        {
            if (outcomes == null || !outcomes.TryGetValue(day.CoverageDate.Date, out var outcome)) return false;
            if (outcome == null) return day.HasRows; // A confirmed miss at both ends of this read.
            outcome = UsageReportCoverageStore.ReconcileWithStoredRows(outcome, day.HasRows);
            return outcome == UsageReportCoverageStore.Complete || outcome == UsageReportCoverageStore.Empty;
        }

        /// <summary>
        /// Whether to abandon the remaining workloads after one has failed.
        ///
        /// Only a database timeout is worth giving up for (a workload-specific error says nothing about
        /// the others), and only once at least one series already has data. Stopping on the very first
        /// timeout would blank the entire chart - the exact failure partial rendering exists to prevent -
        /// because the workloads run in a fixed order and the first is not special. This way a struggling
        /// database costs one extra timeout rather than one per remaining workload.
        /// </summary>
        internal static bool ShouldStopAfterSeriesFailure(
            Exception ex,
            List<KeyValuePair<string, List<WeekValueRow>>> rowsSoFar,
            IDictionary<string, List<DateTime>> incompleteWeeksBySeries = null)
        {
            return IsQueryTimeout(ex)
                && rowsSoFar != null
                && rowsSoFar.Any(s => s.Value != null && s.Value.Any(row => row.Value > 0
                    || incompleteWeeksBySeries == null || !incompleteWeeksBySeries.TryGetValue(s.Key, out var incomplete)
                    || !incomplete.Contains(row.WeekStart)));
        }

        /// <param name="incompleteWeeksBySeries">
        /// Per series, the weeks with some observed activity but incomplete or unverified daily reports.
        /// Draw the retained lower bound with <see cref="ReportTimePoint.Incomplete"/> and an <c>incompleteWeeks</c> warning.
        /// </param>
        internal static ReportChart CompleteMultiTimeSeries(
            ReportChart chart,
            List<KeyValuePair<string, List<WeekValueRow>>> rowsBySeries,
            List<string> warnings,
            List<DateTime> weekSpine,
            List<ReportSeriesWarning> warningFacts = null,
            IDictionary<string, List<DateTime>> incompleteWeeksBySeries = null)
        {
            warningFacts = warningFacts ?? new List<ReportSeriesWarning>();
            var populatedSeries = rowsBySeries
                .Where(seriesRows => seriesRows.Value.Count > 0)
                .ToList();

            foreach (var emptySeries in rowsBySeries.Where(seriesRows => seriesRows.Value.Count == 0))
            {
                warnings.Add($"{emptySeries.Key}: no settled usage data");
                warningFacts.Add(new ReportSeriesWarning
                {
                    Series = emptySeries.Key,
                    Reason = "noSettledData",
                });
            }

            if (populatedSeries.Count == 0)
            {
                chart.Error = warnings.Count == 0
                    ? "No completed usage-report weeks are available."
                    : "No workload series could be loaded. " + string.Join("; ", warnings);
                chart.ErrorKey = warnings.Count == 0
                    ? "noCompletedUsageWeeks"
                    : "noWorkloadSeriesLoaded";
                chart.SeriesWarnings = warningFacts.Count == 0 ? null : warningFacts;
                return chart;
            }

            // Trailing weeks are trimmed once, across every workload, so the chart ends at the most
            // recent week ANY populated workload has settled data for. Requiring every workload to
            // have that week instead let a single stale table - historic rows present, recent rows
            // absent, e.g. a loader failing persistently against a tenant that does not use that
            // workload - silently cut months off every other workload's line. Interior and trailing
            // weeks a workload is missing keep their place on the spine and render as a null (a gap
            // in that line) rather than a zero, which would draw a false collapse.
            var lastCompleteWeekIndex = weekSpine.Count - 1;
            while (lastCompleteWeekIndex >= 0)
            {
                var week = weekSpine[lastCompleteWeekIndex];
                if (populatedSeries.Any(s => s.Value.Any(r => r.WeekStart.Date == week)))
                {
                    break;
                }
                lastCompleteWeekIndex--;
            }

            if (lastCompleteWeekIndex < 0)
            {
                chart.Error = "No completed usage-report weeks are available for workloads with data.";
                chart.ErrorKey = "noCompletedUsageWeeksWithData";
                chart.SeriesWarnings = warningFacts.Count == 0 ? null : warningFacts;
                return chart;
            }

            var completeWeekSpine = weekSpine.Take(lastCompleteWeekIndex + 1).ToList();

            // A workload that has stopped producing rows still draws its history, but say so: a line
            // that simply stops part-way is otherwise indistinguishable from real inactivity.
            var lastChartedWeek = completeWeekSpine[completeWeekSpine.Count - 1];
            foreach (var staleSeries in populatedSeries.Where(s => !s.Value.Any(r => r.WeekStart.Date == lastChartedWeek)))
            {
                warnings.Add($"{staleSeries.Key}: no settled usage data for the week of {lastChartedWeek:yyyy-MM-dd}");
                warningFacts.Add(new ReportSeriesWarning
                {
                    Series = staleSeries.Key,
                    Reason = "noSettledDataForWeek",
                    Week = lastChartedWeek,
                });
            }

            chart.Series = populatedSeries
                .Select(s => new ReportSeries
                {
                    Name = s.Key,
                    Points = FillWeeks(completeWeekSpine, s.Value, missingValue: null),
                })
                .ToList();

            var incompleteWeekWarnings = new List<string>();
            foreach (var series in chart.Series)
            {
                List<DateTime> weeks = null;
                if (incompleteWeeksBySeries == null
                    || !incompleteWeeksBySeries.TryGetValue(series.Name, out weeks)
                    || weeks == null
                    || weeks.Count == 0)
                {
                    continue;
                }

                var incomplete = new HashSet<DateTime>(weeks.Select(week => week.Date));
                var flagged = series.Points
                    .Where(point => point.Value.HasValue && incomplete.Contains(point.WeekStart.Date))
                    .ToList();
                if (flagged.Count == 0) continue;

                foreach (var point in flagged) point.Incomplete = true;

                var latest = flagged.Max(point => point.WeekStart);
                incompleteWeekWarnings.Add($"{series.Name}: {flagged.Count} of the charted weeks have incomplete or unverified usage reports " +
                             $"(most recently the week of {latest:yyyy-MM-dd}). Counts for those weeks may be too low");
                warningFacts.Add(new ReportSeriesWarning
                {
                    Series = series.Name,
                    Reason = "incompleteWeeks",
                    Week = latest,
                    Count = flagged.Count,
                });
            }

            // A series charted from the days that were imported is not "unavailable", so incomplete
            // weeks get their own sentence and key rather than being listed as a missing workload.
            var sentences = new List<string>();
            if (warnings.Count > 0) sentences.Add("Some workload series are unavailable: " + string.Join("; ", warnings) + ".");
            if (incompleteWeekWarnings.Count > 0) sentences.Add("Some weeks are incomplete: " + string.Join("; ", incompleteWeekWarnings) + ".");

            if (sentences.Count > 0)
            {
                chart.Warning = string.Join(" ", sentences);
                chart.WarningKey = warnings.Count == 0
                    ? "incompleteWeeks"
                    : incompleteWeekWarnings.Count == 0 ? "seriesUnavailable" : "seriesUnavailableAndIncompleteWeeks";
                chart.SeriesWarnings = warningFacts.Count == 0 ? null : warningFacts;
            }

            return chart;
        }

        /// <summary>Runs one query that returns multiple named weekly series.</summary>
        private static async Task<ReportChart> RunGroupedTimeSeriesAsync(string key, string title, string description,
            string valueLabel, Task<List<NamedWeekValueRow>> rowsTask, string sql, List<DateTime> weekSpine,
            Action<ReportChart, IEnumerable<NamedWeekValueRow>, List<DateTime>> setSeries = null)
        {
            var chart = new ReportChart
            {
                Key = key,
                Title = title,
                Description = description,
                Type = "timeseries",
                ValueLabel = valueLabel,
                Sql = sql,
            };

            try
            {
                (setSeries ?? SetAgentSeries)(chart, await rowsTask, weekSpine);
            }
            catch (Exception ex)
            {
                MarkQueryFailed(chart, ex);
            }

            return chart;
        }

        /// <summary>Builds a categorical totals chart from the same shared weekly query result.</summary>
        private static async Task<ReportChart> RunGroupedCategoryAsync(string key, string title, string description,
            string valueLabel, Task<List<NamedWeekValueRow>> rowsTask, string sql)
        {
            var chart = new ReportChart
            {
                Key = key,
                Title = title,
                Description = description,
                Type = "bar",
                ValueLabel = valueLabel,
                Sql = sql,
            };

            try
            {
                SetAgentTotals(chart, await rowsTask);
            }
            catch (Exception ex)
            {
                MarkQueryFailed(chart, ex);
            }

            return chart;
        }

        /// <summary>
        /// One line per agent of <see cref="BuildCopilotAgentsQuery"/>'s rows, most executions first, each carrying the
        /// agent's people: the top agents as <see cref="ReportChart.Series"/>, and the agents ranked below them for a reader
        /// without See PII as <see cref="ReportChart.SeriesBelowTheTop"/>.
        /// </summary>
        internal static void SetAgentSeries(ReportChart chart, IEnumerable<NamedWeekValueRow> rows, List<DateTime> weekSpine)
        {
            var agents = rows
                .GroupBy(r => new { r.SeriesKey, r.SeriesName })
                .OrderByDescending(g => g.Sum(r => r.Value))
                .Select(g => new
                {
                    g.First().InTop,
                    Series = NamedSeries(g.Key.SeriesName, g.ToList(), weekSpine, g.First().People),
                })
                .ToList();
            chart.WeekPeople = ReportWeekPeople.Counted;
            chart.WeeksAddUpToAShownTotal = true;
            chart.Series = agents.Where(a => a.InTop).Select(a => a.Series).ToList();
            chart.SeriesBelowTheTop = agents.Where(a => !a.InTop).Select(a => a.Series).ToList();
        }

        /// <summary>One line per app or platform, largest first, each week a number of people.</summary>
        internal static void SetHeadcountSeries(ReportChart chart, IEnumerable<NamedWeekValueRow> rows, List<DateTime> weekSpine)
        {
            chart.WeekPeople = ReportWeekPeople.IsTheValue;
            chart.Series = rows
                .GroupBy(r => new { r.SeriesKey, r.SeriesName })
                .OrderByDescending(g => g.Sum(r => r.Value))
                .Select(g => NamedSeries(g.Key.SeriesName, g.ToList(), weekSpine, people: null))
                .ToList();
        }

        private static ReportSeries NamedSeries(string name, List<NamedWeekValueRow> rows, List<DateTime> weekSpine, int? people)
        {
            var points = FillWeeks(weekSpine, rows.Select(r => new WeekValueRow { WeekStart = r.WeekStart, Value = r.Value }).ToList());
            foreach (var point in points)
                point.People = rows.Find(r => r.WeekStart.Date == point.WeekStart)?.WeekPeople ?? 0;
            return new ReportSeries { Name = name, Points = points, People = people };
        }

        /// <summary>One bar per agent: the executions across the window, as <see cref="SetAgentSeries"/> does lines.</summary>
        internal static void SetAgentTotals(ReportChart chart, IEnumerable<NamedWeekValueRow> rows)
        {
            var agents = rows
                .GroupBy(r => new { r.SeriesKey, r.SeriesName })
                .Select(g => new
                {
                    g.First().InTop,
                    Category = new ReportCategory
                    {
                        Label = g.Key.SeriesName,
                        Value = g.Sum(r => r.Value),
                        People = g.First().People,
                    },
                })
                .OrderByDescending(a => a.Category.Value)
                .ToList();
            chart.Categories = agents.Where(a => a.InTop).Select(a => a.Category).ToList();
            chart.CategoriesBelowTheTop = agents.Where(a => !a.InTop).Select(a => a.Category).ToList();
        }

        private static async Task<List<NamedWeekValueRow>> QueryNamedWeeksAsync(
            string body,
            DateTime from,
            string agentName,
            int queryTimeoutSecs)
        {
            using (var db = new AnalyticsEntitiesContext())
            {
                db.Database.CommandTimeout = queryTimeoutSecs;
                return await db.Database
                    .SqlQuery<NamedWeekValueRow>(Scoped(body), ScopedParameters(CopilotAgentsParameters(from, agentName)))
                    .ToListAsync();
            }
        }

        /// <summary>The parameters of <see cref="BuildCopilotAgentsQuery"/>, before the scope's.</summary>
        internal static SqlParameter[] CopilotAgentsParameters(DateTime from, string agentName) => new[]
        {
            new SqlParameter("@from", from),
            new SqlParameter("@agentName", System.Data.SqlDbType.NVarChar, 100)
            {
                Value = (object)agentName ?? DBNull.Value,
            },
            new SqlParameter("@minimumPeople", System.Data.SqlDbType.Int)
            {
                Value = ReportScopeResolver.MinimumPeopleWithoutSeePii,
            },
        };

        /// <summary>Runs a categorical (bar) query - label + value rows, already ordered by the query.</summary>
        /// <param name="countsPeople">
        /// The query also returns a <c>People</c> column - the distinct people behind each bar - which decides what a reader
        /// without See PII is shown (<see cref="ReportChart.WithoutSmallGroups"/>). It is never sent.
        /// </param>
        /// <param name="barsCountPeople">Each bar's value is itself a number of people, and decides the same.</param>
        private static async Task<ReportChart> RunCategoryAsync(string key, string title, string description,
            string valueLabel, string body, DateTime from, string chartType = "bar", string emptyWarning = null,
            bool countsPeople = false, IAnalyticsDbContextFactory contexts = null, bool barsCountPeople = false)
        {
            var chart = new ReportChart
            {
                Key = key,
                Title = title,
                Description = description,
                Type = chartType,
                ValueLabel = valueLabel,
                Sql = DisplaySql(body, from),
            };

            try
            {
                using (var db = (contexts ?? DefaultAnalyticsDbContextFactory.Instance).Create())
                {
                    db.Database.CommandTimeout = QueryTimeoutSecs;
                    if (countsPeople)
                    {
                        var rows = await db.Database
                            .SqlQuery<CategoryPeopleRow>(Scoped(body), ScopedParameters(new SqlParameter("@from", from)))
                            .ToListAsync();
                        chart.Categories = rows
                            .Select(r => new ReportCategory { Label = r.Label, Value = r.Value, People = r.People })
                            .ToList();
                    }
                    else
                    {
                        var rows = await db.Database
                            .SqlQuery<CategoryRow>(Scoped(body), ScopedParameters(new SqlParameter("@from", from)))
                            .ToListAsync();
                        chart.Categories = rows
                            .Select(r => new ReportCategory { Label = r.Label, Value = r.Value, People = barsCountPeople ? (int?)r.Value : null })
                            .ToList();
                    }

                    // "Nothing came back" is ambiguous for the cognitive charts - the import may simply be
                    // off - so let the caller explain it rather than leaving an empty panel.
                    if (chart.Categories.Count == 0 && !string.IsNullOrEmpty(emptyWarning))
                        chart.Warning = emptyWarning;
                }
            }
            catch (Exception ex)
            {
                MarkQueryFailed(chart, ex);
            }

            return chart;
        }

        /// <summary>Executes a weekly (WeekStart, Value) query on its own short-timeout context.</summary>
        private static async Task<List<WeekValueRow>> QueryWeeksAsync(string body, DateTime from, IAnalyticsDbContextFactory contexts = null)
        {
            using (var db = (contexts ?? DefaultAnalyticsDbContextFactory.Instance).Create())
            {
                db.Database.CommandTimeout = QueryTimeoutSecs;
                return await db.Database
                    .SqlQuery<WeekValueRow>(Scoped(body), ScopedParameters(new SqlParameter("@from", from)))
                    .ToListAsync();
            }
        }

        /// <summary>Executes one workload's weekly active-user query (<see cref="UsageWeeklyActiveUsersQuery"/>).</summary>
        internal static async Task<List<UsageWeekRow>> QueryUsageWeeksAsync(
            string body,
            DateTime from,
            DateTime through,
            DateTime settled, IAnalyticsDbContextFactory contextFactory = null, CancellationToken cancellationToken = default)
        {
            using (var db = (contextFactory ?? DefaultAnalyticsDbContextFactory.Instance).Create())
            {
                db.Database.CommandTimeout = QueryTimeoutSecs;
                return await db.Database
                    .SqlQuery<UsageWeekRow>(
                        Scoped(body),
                        ScopedParameters(
                            DateParameter("@from", from),
                            DateParameter("@through", through),
                            DateParameter("@settled", settled)))
                    .ToListAsync(cancellationToken);
            }
        }

        /// <summary>
        /// A date-only parameter. The usage tables store report dates at midnight, so comparing them
        /// against a <c>date</c> keeps the predicate an index seek and matches the SQL shown in the
        /// popover (which declares these as <c>date</c>).
        /// </summary>
        private static SqlParameter DateParameter(string name, DateTime value)
        {
            return new SqlParameter(name, System.Data.SqlDbType.Date) { Value = value.Date };
        }

        #endregion

        #region Helpers

        /// <summary>
        /// SQL expression that buckets a datetime column to the Monday on/before it (matching the
        /// C# <see cref="MondayOf"/> spine). Uses day arithmetic, not DATEDIFF(WEEK, ...), because
        /// SQL Server's week grouping starts on Sunday and would push Sunday rows into the next
        /// week. 1900-01-01 is a Monday, so DATEDIFF(DAY, 0, col) % 7 == 0 exactly on Mondays.
        /// The column name is a compile-time constant, so there is no injection surface.
        /// </summary>
        private static string WeekBucket(string col)
        {
            return $"DATEADD(DAY, -(DATEDIFF(DAY, 0, {col}) % 7), CAST({col} AS date))";
        }

        /// <summary>The Monday of the week containing <paramref name="d"/> (weeks start Monday).</summary>
        private static DateTime MondayOf(DateTime d)
        {
            // DayOfWeek: Sunday=0..Saturday=6. (+6)%7 maps Monday->0, Sunday->6, so we step back to Monday.
            return d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7));
        }

        /// <summary>All Mondays from <paramref name="firstMonday"/> to <paramref name="lastMonday"/> inclusive.</summary>
        private static List<DateTime> WeekSpine(DateTime firstMonday, DateTime lastMonday)
        {
            var weeks = new List<DateTime>();
            for (var w = firstMonday; w <= lastMonday; w = w.AddDays(7))
            {
                weeks.Add(w);
            }
            return weeks;
        }

        /// <summary>Projects query rows onto the full week spine, filling gaps with zero.</summary>
        private static List<ReportTimePoint> FillWeeks(List<DateTime> weekSpine, List<WeekValueRow> rows)
        {
            return FillWeeks(weekSpine, rows, missingValue: 0);
        }

        /// <summary>
        /// Projects query rows onto the full week spine. <paramref name="missingValue"/> is what a
        /// week with no row means: zero for charts that count events (no rows really is "nothing
        /// happened"), or null for the usage snapshot charts, where a missing week means the report
        /// never arrived and the value is unknown.
        /// </summary>
        private static List<ReportTimePoint> FillWeeks(
            List<DateTime> weekSpine,
            List<WeekValueRow> rows,
            double? missingValue)
        {
            var byWeek = new Dictionary<DateTime, double>();
            foreach (var r in rows)
            {
                byWeek[r.WeekStart.Date] = r.Value;
            }

            return weekSpine
                .Select(w => new ReportTimePoint
                {
                    WeekStart = w,
                    Value = byWeek.TryGetValue(w, out var v) ? v : missingValue,
                })
                .ToList();
        }

        /// <summary>
        /// The most recent report date Graph can be trusted to have finished populating. The usage
        /// reports lag real time by a couple of days, so a snapshot newer than this may exist but be
        /// half-filled - counting it would understate that week's active users.
        /// </summary>
        private static DateTime SettledThrough()
        {
            return DateTime.UtcNow.Date.AddDays(-UsageReportLagDays);
        }

        /// <summary>
        /// Wraps the executed query body with a runnable <c>DECLARE @from</c> so the SQL shown in the
        /// popover can be pasted straight into SSMS. The executed query uses a SqlParameter, not this
        /// string, so there is no injection surface (the body is built from compile-time constants).
        /// Under the administrator's global filter it shows the narrowed statement that actually ran.
        /// </summary>
        private static string DisplaySql(string body, DateTime from)
        {
            var scoped = DisplayBody(body);
            return $"DECLARE @from datetime = '{from:yyyy-MM-dd}';\r\n" + ScopeDeclarations(scoped) + scoped;
        }

        private static string DisplaySql(string body, DateTime from, DateTime through, DateTime settled)
        {
            var scoped = DisplayBody(body);
            return $"DECLARE @from date = '{from:yyyy-MM-dd}';\r\n" +
                   $"DECLARE @through date = '{through:yyyy-MM-dd}';\r\n" +
                   $"DECLARE @settled date = '{settled:yyyy-MM-dd}';\r\n" +
                   ScopeDeclarations(scoped) +
                   scoped;
        }

        private static string DisplaySql(string body, DateTime from, string agentName)
        {
            var agentNameSql = agentName == null
                ? "NULL"
                : $"N'{agentName.Replace("'", "''")}'";
            var scoped = DisplayBody(body);
            return $"DECLARE @from datetime = '{from:yyyy-MM-dd}';\r\n" +
                   $"DECLARE @agentName nvarchar(100) = {agentNameSql};\r\n" +
                   $"DECLARE @minimumPeople int = {ReportScopeResolver.MinimumPeopleWithoutSeePii};\r\n" +
                   ScopeDeclarations(scoped) +
                   scoped;
        }

        /// <summary>
        /// The body as it runs under the current scope. Never throws: this is only the text shown beside a
        /// chart, and a query that cannot be narrowed is refused - with its error - by the runner itself.
        /// </summary>
        private static string DisplayBody(string body)
        {
            try
            {
                return Scoped(body);
            }
            catch (ReportScopeNotAppliedException)
            {
                return body;
            }
        }

        /// <summary>The scope's declarations, for a statement that uses it - none for a tenant-wide one.</summary>
        private static string ScopeDeclarations(string scopedBody)
        {
            var lines = ReportScopeSql.DescribeScope(CurrentScope, scopedBody).ToList();
            return lines.Count == 0 ? string.Empty : string.Join("\r\n", lines) + "\r\n";
        }

        /// <summary>The <see cref="ReportChart.ErrorKey"/> of a chart whose query failed.</summary>
        internal const string QueryFailedErrorKey = "queryFailed";

        /// <summary>Where a failed chart query's classification and error reference go.</summary>
        private static readonly Lazy<DataUtils.AnalyticsLogger> FailureLogger = new Lazy<DataUtils.AnalyticsLogger>(
            () => new DataUtils.AnalyticsLogger(new AppConfig().AppInsightsConnectionString, "Reports"));

        /// <summary>
        /// A chart whose query failed. Every signed-in reader sees the chart, so it carries the failure's reason and an
        /// error reference (<see cref="ReportQueryFailure"/>), never the exception's text, which names servers,
        /// databases, logins and objects. The reference is logged with the classification.
        /// </summary>
        internal static void MarkQueryFailed(ReportChart chart, Exception ex)
        {
            var failure = ReportQueryFailure.From(ex);
            chart.Error = failure.EnglishText;
            chart.ErrorKey = QueryFailedErrorKey;
            chart.ErrorReason = failure.Reason;
            chart.ErrorReference = failure.Reference;
            LogQueryFailure(failure, chart.Key);
        }

        private static void LogQueryFailure(ReportQueryFailure failure, string key)
        {
            try
            {
                failure.Log(FailureLogger.Value, "Reports", key);
            }
            catch (Exception)
            {
                // A logger that can't be built must not turn a degraded chart into a failed page.
            }
        }

        internal static bool IsQueryTimeout(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is TimeoutException)
                {
                    return true;
                }
                if (current is SqlException sqlException && sqlException.Number == -2)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>A named series and the weekly query that produces it (used by the usage chart).</summary>
        private sealed class SeriesQuery
        {
            public string Name { get; set; }
            public string Body { get; set; }
            public string CoverageSource { get; set; }
        }

        /// <summary>Shape for a weekly (WeekStart, Value) raw SQL result.</summary>
        internal sealed class WeekValueRow
        {
            public DateTime WeekStart { get; set; }
            public double Value { get; set; }
        }

        /// <summary>
        /// One week of <see cref="BuildCopilotSentimentQuery"/>: the mean score (null when none of the week's prompts was
        /// scored), and how many prompts were scored out of how many there were.
        /// </summary>
        internal sealed class SentimentWeekRow
        {
            public DateTime WeekStart { get; set; }
            public double? Value { get; set; }
            public long Scored { get; set; }
            public long Prompts { get; set; }
        }

        /// <summary>
        /// One date of a usage workload: its week's activity count and whether the daily report had rows.
        /// </summary>
        internal sealed class UsageWeekRow
        {
            public DateTime WeekStart { get; set; }
            public double Value { get; set; }
            public DateTime CoverageDate { get; set; }
            public bool HasRows { get; set; }
        }

        internal sealed class UsageWeekAggregation
        {
            public List<WeekValueRow> WeeklyRows { get; } = new List<WeekValueRow>();
            public List<DateTime> IncompleteWeeks { get; } = new List<DateTime>();
        }

        /// <summary>
        /// One row of <see cref="BuildCopilotAgentsQuery"/>: an agent's executions in a week, the distinct people who used
        /// the agent that week and across the window, and whether it is one of the top agents or ranks below them. The Office
        /// apps trends return the first four columns only.
        /// </summary>
        internal sealed class NamedWeekValueRow
        {
            public int SeriesKey { get; set; }
            public string SeriesName { get; set; }
            public DateTime WeekStart { get; set; }
            public double Value { get; set; }
            public int WeekPeople { get; set; }
            public int People { get; set; }
            public bool InTop { get; set; }
        }

        /// <summary>
        /// One week of <see cref="BuildWeeklyPeopleQuery"/>: its distinct people, and those of them not seen in an earlier
        /// week, which add up to the period's. <see cref="FirstTimePeopleOfAnyRecord"/> is the sentiment query's alone.
        /// </summary>
        internal sealed class WeekPeopleRow
        {
            public DateTime WeekStart { get; set; }
            public int People { get; set; }
            public int FirstTimePeople { get; set; }
            public int? FirstTimePeopleOfAnyRecord { get; set; }
        }

        /// <summary>Shape for a categorical (Label, Value) raw SQL result.</summary>
        private sealed class CategoryRow
        {
            public string Label { get; set; }
            public double Value { get; set; }
        }

        /// <summary>A <see cref="CategoryRow"/> with the distinct people behind it.</summary>
        private sealed class CategoryPeopleRow
        {
            public string Label { get; set; }
            public double Value { get; set; }
            public int People { get; set; }
        }

        #endregion
    }
}
