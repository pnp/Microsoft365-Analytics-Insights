using Common.Entities;
using Common.Entities.AgentProfile;
using Common.Entities.Copilot;
using Common.Entities.CopilotAdoption;
using Common.Entities.CopilotSpend;
using Common.Entities.UserFilters;
using DataUtils.Sql;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;
using Web.AnalyticsWeb.Models.UserFilters;
using Web.AnalyticsWeb.Security;

namespace Web.AnalyticsWeb.Controllers
{
    /// <summary>
    /// One agent's profile (milestone 28): how it was used in a period - counted turns, people, days and departments - who
    /// used it most, and what Microsoft billed for it where the bill names it.
    /// </summary>
    /// <remarks>
    /// <para><b>One agent is its stable key.</b> Every action takes <c>agentKey</c>, the <c>copilot_agents.agent_id</c> the
    /// agent inventory lists (and the Copilot interaction records carry), never a display name: a name can change and two
    /// agents can share one.</para>
    /// <para><b>Usage, people and cost are separate calls,</b> each independent of the others and of any conversation
    /// content: a reader without See PII never triggers the people query, and a failure in one section costs only that
    /// section.</para>
    /// <para><b>The privacy floor (#844).</b> A reader without See PII is given only figures about at least
    /// <see cref="ReportScopeResolver.MinimumPeopleWithoutSeePii"/> people (<see cref="AgentProfileFloor"/>), and no
    /// person's name; the people list is refused to them before any SQL runs.</para>
    /// <para><b>Never per person cost.</b> Copilot Studio bills per agent, environment and feature, and Azure per resource,
    /// so no figure here divides a cost between people.</para>
    /// <para><b>net10:</b> the ASP.NET Core port of the Web API 2 controller on <c>main</c> (stable build 1867), with the
    /// same routes, refusals and replies. <see cref="ApiReplyException"/> stands in for <c>HttpResponseException</c>: the
    /// global filter's 503 and too-few-people 403 travel in one and <see cref="ApiReplyExceptionFilterAttribute"/> sends
    /// them, and the See PII refusal is <see cref="PortalPermissionDenied.Result"/> rather than Web API 2's
    /// <c>PortalPermissionDenied.Response</c>. <c>AgentProfileCoreRoutingTests</c> pins the routes, sign-in and the refusals made
    /// before the database is read on this host's wire.</para>
    /// </remarks>
    [Authorize]
    [Route("api/AgentProfile")]
    [ApiReplyExceptionFilter]
    public class AgentProfileAPIController : ControllerBase
    {
        /// <summary>The rolling windows the page offers. Any other number of days snaps to the nearest.</summary>
        private static readonly int[] AllowedWindowDays = { 7, 28, 90, 180 };

        internal const int DefaultDays = 28;

        /// <summary>The widest period with explicit dates, in dates: as wide as the widest rolling window.</summary>
        internal const int MaxDays = 180;

        /// <summary>
        /// The first date a request may give. Far inside SQL's <c>datetime</c> (from 1753-01-01), so a date worked out up to
        /// <see cref="MaxDays"/> - 1 dates before it is too (<see cref="ParseWindow"/>).
        /// </summary>
        internal static readonly DateTime EarliestDate = new DateTime(1900, 1, 1);

        /// <summary>
        /// The last date a request may give. Far inside SQL's <c>datetime</c> and <see cref="DateTime"/> (to 9999-12-31), so
        /// the midnight after it is too (<see cref="AgentProfileWindow.ToExclusive"/>).
        /// </summary>
        internal static readonly DateTime LatestDate = new DateTime(9000, 12, 31);

        /// <summary>The longest agent key accepted. Real keys are far shorter; this only stops a hand-made URL.</summary>
        internal const int MaxAgentKeyLength = 1024;

        /// <summary>
        /// The width of <c>copilot_studio_credit_daily.agent_id</c>, which the importer cuts a billing resource id to. A key
        /// this long or longer is never matched against the ledger (<see cref="BuildCostsAsync"/>).
        /// </summary>
        internal const int LedgerAgentIdLength = 200;

        /// <summary>SQL timeout for each statement: the default context has none, sized as it is for importer work.</summary>
        internal const int CommandTimeoutSeconds = 90;

        private readonly IAnalyticsDbContextFactory _contextFactory;
        private readonly ReportScopeResolver _scopes;
        private readonly Models.SharedComputation<AgentProfileSummary> _summaries;
        private readonly Func<DateTime> _utcNow;

        /// <summary>
        /// The summaries for every concurrent request for the same agent, period and global filter, built once and finished
        /// for each reader (<see cref="AgentProfileFloor.ForReader"/>). Reused for a minute; a failure for 30 seconds; and
        /// nobody waits more than two and a half minutes, inside App Service's request limit.
        /// </summary>
        private static readonly Models.SharedComputation<AgentProfileSummary> SharedSummaries =
            new Models.SharedComputation<AgentProfileSummary>(MemoryCache.Default, "AgentProfileSummary::",
                successTtl: TimeSpan.FromMinutes(1), failureTtl: TimeSpan.FromSeconds(30), deadline: TimeSpan.FromSeconds(150));

        public AgentProfileAPIController()
            : this(DefaultAnalyticsDbContextFactory.Instance, ReportScopeResolver.Default)
        {
        }

        /// <summary>
        /// Testable entry point: a real, migrated database in the integration tests. No global filter unless
        /// <paramref name="scopes"/> supplies one, and the real clock unless <paramref name="utcNow"/> supplies one.
        /// </summary>
        internal AgentProfileAPIController(IAnalyticsDbContextFactory contextFactory, ReportScopeResolver scopes = null,
            Models.SharedComputation<AgentProfileSummary> summaries = null, Func<DateTime> utcNow = null)
        {
            _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
            _scopes = scopes ?? new ReportScopeResolver(GlobalFilterProviders.None, CachedUserDirectorySource.Default);
            _summaries = summaries ?? SharedSummaries;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>
        /// The agent's usage in the period: counted turns, people, active dates, the daily trend and the departments of the
        /// people who used it. Aggregates only - no person is named - so open to every signed-in reader, narrowed by the
        /// administrator's global filter and, for a reader without See PII, held to the privacy floor. 404 with code
        /// <c>agentNotFound</c> when no Copilot interaction record has carried the key.
        /// </summary>
        /// <remarks>
        /// Explicit dates (<c>from</c>, <c>to</c>) need See PII. Two periods of the reader's choosing can differ by any one
        /// date, so their totals less each other would give back a date the floor withholds; a reader without See PII gets
        /// the rolling windows every report offers, which all end today (#844 S3-3).
        /// </remarks>
        // GET: api/AgentProfile/summary?agentKey=...&days=28 | &from=2026-09-01&to=2026-09-30
        [HttpGet]
        [Route("summary")]
        public Task<IActionResult> Summary(CancellationToken cancellationToken, string agentKey = null, int? days = null,
            string from = null, string to = null)
            => Execute(async () =>
            {
                var seePii = PortalAccess.Evaluate(Request, User).SeePii;
                if (!seePii && (!string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to)))
                {
                    return PortalPermissionDenied.Result(Request, PortalPermission.SeePii);
                }

                var key = ParseAgentKey(agentKey);
                var window = ParseWindow(_utcNow(), days, from, to);
                var scope = await _scopes.ResolveAsync(Request, User, null, CancellationToken.None);

                // The build does not depend on who reads it, only on the people it may describe: it is finished for each
                // reader afterwards, on a copy.
                var cacheKey = window.Key + "::" + scope.Key + "::" + key;
                var built = await _summaries.GetAsync(
                    cacheKey,
                    ct => BuildSummaryAsync(key, window, scope.IsRestricted ? scope.Sql : null, ct),
                    cancellationToken);
                if (built == null) return AgentNotFound();

                return Ok(AgentProfileFloor.ForReader(built, seePii ? (int?)null : ReportScopeResolver.MinimumPeopleWithoutSeePii));
            });

        /// <summary>
        /// The people who used the agent most in the period, with their counted turns and active dates. Names people, so
        /// refused to a reader without See PII before it runs. Never a cost: nothing Microsoft bills for an agent is per person.
        /// </summary>
        // GET: api/AgentProfile/people?agentKey=...&days=28
        [HttpGet]
        [Route("people")]
        [RequirePortalPermission(PortalPermission.SeePii)]
        public Task<IActionResult> People(CancellationToken cancellationToken, string agentKey = null, int? days = null,
            string from = null, string to = null)
            => Execute(async () =>
            {
                var key = ParseAgentKey(agentKey);
                var window = ParseWindow(_utcNow(), days, from, to);
                var scope = await _scopes.ResolveAsync(Request, User, null, CancellationToken.None);

                var people = await BuildPeopleAsync(key, window, scope.IsRestricted ? scope.Sql : null, cancellationToken);
                return people == null ? AgentNotFound() : Ok(people);
            });

        /// <summary>
        /// What the agent cost in the period, where a source attributes the cost to it explicitly: billed Copilot Studio
        /// credits from the ledger lines whose agent id is the key (equal under the database's collation and of equal length;
        /// never by name), and why no Azure spend can be. Never per person.
        /// Billing names no person, so the administrator's global filter cannot narrow it: it is the agent's whole bill. For a
        /// reader without See PII, held to the ledger's privacy floor (<see cref="AgentProfileFloor.Credits"/>).
        /// </summary>
        /// <remarks>
        /// Unlike the summary, explicit dates are open to every reader: the floor shows or withholds a ledger line by its
        /// calendar month across the whole ledger, never by the period asked for, so two periods differ only by lines the
        /// reader is shown.
        /// </remarks>
        // GET: api/AgentProfile/costs?agentKey=...&days=28
        [HttpGet]
        [Route("costs")]
        public Task<IActionResult> Costs(CancellationToken cancellationToken, string agentKey = null, int? days = null,
            string from = null, string to = null)
            => Execute(async () =>
            {
                var key = ParseAgentKey(agentKey);
                var window = ParseWindow(_utcNow(), days, from, to);
                var seePii = PortalAccess.Evaluate(Request, User).SeePii;
                return Ok(await BuildCostsAsync(key, window, seePii, cancellationToken));
            });

        /// <summary>
        /// The summary for every reader, before <see cref="AgentProfileFloor.ForReader"/>; null when no
        /// <c>copilot_agents</c> row carries the key. <paramref name="scope"/> is the administrator's global filter, or null
        /// for everyone. Its departments are read one row longer than any reader is shown, to tell a list that goes on.
        /// </summary>
        internal async Task<AgentProfileSummary> BuildSummaryAsync(string agentKey, AgentProfileWindow window, ReportUserScope scope,
            CancellationToken cancellationToken)
        {
            var restricted = scope != null && scope.IsRestricted;
            var effectiveScope = restricted ? scope : ReportUserScope.Everyone;

            using (var db = _contextFactory.Create())
            {
                db.Database.CommandTimeout = CommandTimeoutSeconds;

                // Opened here, not by EF, so the temporary tables live for every statement below.
                await AzureSqlTokenAuth.OpenAsync(db.Database.Connection);

                var rows = await ResolveAgentAsync(db, agentKey, cancellationToken);
                if (rows.Count == 0) return null;

                await OpenScopeAsync(db, scope, cancellationToken);

                // Created by a command with no parameters, which runs as a plain batch: a temporary table created inside
                // sp_executesql is gone when it returns.
                await db.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction, AgentProfileSql.GrainCreateSql, cancellationToken);
                await db.Database.ExecuteSqlCommandAsync(
                    TransactionalBehavior.DoNotEnsureTransaction,
                    ReportScopeSql.ApplyInSession(AgentProfileSql.GrainFillSql(rows.Count), effectiveScope),
                    cancellationToken,
                    UsageParameters(rows, window).Cast<object>().ToArray());

                // The grain holds only the people the reader may see, so the statements below read it whole.
                var totals = (await db.Database.SqlQuery<TotalsRow>(AgentProfileSql.TotalsSql).ToListAsync(cancellationToken)).Single();
                var trend = await db.Database.SqlQuery<AgentProfileDay>(AgentProfileSql.TrendSql).ToListAsync(cancellationToken);
                var departments = await db.Database.SqlQuery<AgentProfileDepartment>(
                    AgentProfileSql.DepartmentsSql, new SqlParameter("@top", AgentProfileSql.TopDepartments + 1)).ToListAsync(cancellationToken);

                return new AgentProfileSummary
                {
                    Agent = Describe(agentKey, rows),
                    From = window.From,
                    To = window.To,
                    Scoped = restricted,
                    Turns = totals.Turns,
                    Users = totals.Users,
                    UnattributedTurns = totals.UnattributedTurns,
                    ActiveDays = trend.Count,
                    FirstActiveDate = trend.Count > 0 ? trend.First().Date : (DateTime?)null,
                    LastActiveDate = trend.Count > 0 ? trend.Last().Date : (DateTime?)null,
                    Trend = trend,
                    Departments = departments,
                };
            }
        }

        /// <summary>The people list; null when no <c>copilot_agents</c> row carries the key. For a reader with See PII only.</summary>
        internal async Task<AgentProfilePeople> BuildPeopleAsync(string agentKey, AgentProfileWindow window, ReportUserScope scope,
            CancellationToken cancellationToken)
        {
            var restricted = scope != null && scope.IsRestricted;
            var effectiveScope = restricted ? scope : ReportUserScope.Everyone;

            using (var db = _contextFactory.Create())
            {
                db.Database.CommandTimeout = CommandTimeoutSeconds;
                await AzureSqlTokenAuth.OpenAsync(db.Database.Connection);

                var rows = await ResolveAgentAsync(db, agentKey, cancellationToken);
                if (rows.Count == 0) return null;

                await OpenScopeAsync(db, scope, cancellationToken);

                var parameters = UsageParameters(rows, window)
                    .Concat(new[] { new SqlParameter("@top", AgentProfileSql.TopPeople + 1) })
                    .Cast<object>()
                    .ToArray();
                var people = await db.Database.SqlQuery<AgentProfilePerson>(
                    ReportScopeSql.ApplyInSession(AgentProfileSql.PeopleSql(rows.Count), effectiveScope), parameters).ToListAsync(cancellationToken);

                return new AgentProfilePeople
                {
                    AgentKey = agentKey,
                    From = window.From,
                    To = window.To,
                    Scoped = restricted,
                    People = people.Take(AgentProfileSql.TopPeople).ToList(),
                    MorePeople = people.Count > AgentProfileSql.TopPeople,
                };
            }
        }

        /// <summary>The agent's costs for its reader. Never null: a key the ledger does not carry has nothing billed under it.</summary>
        internal async Task<AgentProfileCosts> BuildCostsAsync(string agentKey, AgentProfileWindow window, bool seePii,
            CancellationToken cancellationToken)
        {
            using (var db = _contextFactory.Create())
            {
                db.Database.CommandTimeout = CommandTimeoutSeconds;

                // The importer stores a ledger line's agent id cut to the column's width (Fit(ResourceId, 200)), so a stored id
                // of the full width may be the start of a longer one. A key that long can't be told from another key with the
                // same start, so it matches no line rather than another agent's.
                var lines = agentKey.Length >= LedgerAgentIdLength
                    ? new List<AgentProfileCreditLine>()
                    : await db.Database.SqlQuery<AgentProfileCreditLine>(
                        AgentProfileSql.CreditLinesSql,
                        new SqlParameter("@ledgerFrom", window.From),
                        new SqlParameter("@toExclusive", window.ToExclusive),
                        new SqlParameter("@minPeople", ReportScopeResolver.MinimumPeopleWithoutSeePii),
                        new SqlParameter("@agentKey", agentKey)).ToListAsync(cancellationToken);

                var anyLedgerLines = lines.Count > 0 || (await db.Database.SqlQuery<int>(
                    AgentProfileSql.AnyLedgerLinesSql,
                    new SqlParameter("@ledgerFrom", window.From),
                    new SqlParameter("@toExclusive", window.ToExclusive)).ToListAsync(cancellationToken)).Single() == 1;

                return new AgentProfileCosts
                {
                    AgentKey = agentKey,
                    From = window.From,
                    To = window.To,
                    MinPeople = seePii ? (int?)null : ReportScopeResolver.MinimumPeopleWithoutSeePii,
                    StudioCredits = AgentProfileFloor.Credits(lines, anyLedgerLines, seePii),
                    AzureSpend = new AgentProfileAzureSpend { State = AgentProfileAzureStates.NotAttributable },
                };
            }
        }

        private static async Task<List<AgentRow>> ResolveAgentAsync(AnalyticsEntitiesContext db, string agentKey, CancellationToken cancellationToken)
        {
            var rows = await db.Database.SqlQuery<AgentRow>(
                ReportScopeSql.ApplyInSession(AgentProfileSql.ResolveAgentSql, ReportUserScope.Everyone),
                new SqlParameter("@agentKey", agentKey)).ToListAsync(cancellationToken);
            if (rows.Count > AgentProfileSql.MaxAgentRows)
            {
                throw new InvalidOperationException(
                    "The agent key is stored on more copilot_agents rows than the profile reads. Run repair_split_copilot_agents.sql.");
            }

            return rows;
        }

        private static async Task OpenScopeAsync(AnalyticsEntitiesContext db, ReportUserScope scope, CancellationToken cancellationToken)
        {
            if (scope == null || !scope.IsRestricted) return;

            await db.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction, ReportScopeSql.SessionCreateSql, cancellationToken);
            await db.Database.ExecuteSqlCommandAsync(
                TransactionalBehavior.DoNotEnsureTransaction, ReportScopeSql.SessionFillSql, cancellationToken, ReportScopeSql.CreateParameter(scope));
        }

        private static IEnumerable<SqlParameter> UsageParameters(IReadOnlyList<AgentRow> rows, AgentProfileWindow window)
        {
            yield return new SqlParameter("@from", window.From);
            yield return new SqlParameter("@toExclusive", window.ToExclusive);
            for (var i = 0; i < rows.Count; i++)
            {
                yield return new SqlParameter(AgentProfileSql.AgentParameterName(i), rows[i].Id);
            }
        }

        /// <summary>
        /// What the stored rows say about the agent. The name shown is the newest display name the importer recorded - a
        /// display name before a Copilot Studio schema-name fallback, then the most recently seen, then the newest row - and
        /// the others are listed. Its origin and kind are read from the key, as the agent inventory reads them.
        /// </summary>
        internal static AgentProfileAgent Describe(string agentKey, IReadOnlyList<AgentRow> rows)
        {
            var named = rows
                .Where(r => !string.IsNullOrWhiteSpace(r.Name))
                .OrderBy(r => r.NameIsFallback == true ? 1 : 0)
                .ThenByDescending(r => r.NameSeenUtc ?? DateTime.MinValue)
                .ThenByDescending(r => r.Id)
                .Select(r => r.Name.Trim())
                .ToList();
            var name = named.FirstOrDefault();

            var isCustom = rows.Any(r => r.IsCustomAgent == true) ? true : (bool?)null;
            return new AgentProfileAgent
            {
                AgentKey = agentKey,
                Name = name,
                OtherNames = named.Skip(1).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(n => !string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                OriginKey = CopilotAgentOriginKeys.For(CopilotAgentClassifier.ResolveStoredOrigin(agentKey, isCustom)),
                KindKey = CopilotSpendAgentKindKeys.For(CopilotAgentClassifier.ClassifyStoredAgentId(agentKey).Kind),
            };
        }

        /// <summary>The key, or an <see cref="ArgumentException"/> (a 400) for a missing or absurd one.</summary>
        internal static string ParseAgentKey(string agentKey)
        {
            if (string.IsNullOrWhiteSpace(agentKey))
            {
                throw new ArgumentException("Name the agent with agentKey, the agent id the agent inventory lists.", nameof(agentKey));
            }

            if (agentKey.Length > MaxAgentKeyLength)
            {
                throw new ArgumentException("agentKey is longer than any agent id.", nameof(agentKey));
            }

            return agentKey;
        }

        /// <summary>
        /// The period a request asks for. Explicit dates (<c>from</c>, <c>to</c>, both inclusive UTC dates) win: either
        /// may be left out, a reversed pair is swapped, and a period wider than <see cref="MaxDays"/> dates is cut to the
        /// latest <see cref="MaxDays"/>. Otherwise a rolling window of <c>days</c> snapped to the nearest offered, ending
        /// today and starting as Copilot Adoption's does (<see cref="CopilotAdoptionScoring.WindowStartUtc"/>).
        /// </summary>
        /// <remarks>
        /// Each date given must be from <see cref="EarliestDate"/> to <see cref="LatestDate"/>, or the request is an
        /// <see cref="ArgumentException"/> (a 400), checked before any other date is worked out from it. A date worked out
        /// from one given is at most <see cref="MaxDays"/> - 1 dates before it, or the midnight after it, so it fits both SQL's
        /// <c>datetime</c> (1753-01-01 to 9999-12-31) and <see cref="DateTime"/>: a date such as 0001-01-01 or 9999-12-31 used
        /// to fail the request with a 500 (final critique round 1, A4).
        /// </remarks>
        internal static AgentProfileWindow ParseWindow(DateTime nowUtc, int? days, string from, string to)
        {
            var today = nowUtc.Date;
            if (!string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to))
            {
                var toDate = ParseDate(to, nameof(to)) ?? today;
                var fromDate = ParseDate(from, nameof(from)) ?? toDate.AddDays(-(DefaultDays - 1));
                if (fromDate > toDate)
                {
                    var swap = fromDate;
                    fromDate = toDate;
                    toDate = swap;
                }

                if ((toDate - fromDate).TotalDays + 1 > MaxDays)
                {
                    fromDate = toDate.AddDays(-(MaxDays - 1));
                }

                return new AgentProfileWindow(fromDate, toDate);
            }

            var snapped = SnapWindow(days ?? DefaultDays);
            return new AgentProfileWindow(CopilotAdoptionScoring.WindowStartUtc(nowUtc, snapped).Date, today);
        }

        /// <summary>Snaps an arbitrary day count to the nearest offered window, the shorter on a tie.</summary>
        internal static int SnapWindow(int days)
        {
            var snapped = AllowedWindowDays[0];
            var bestDistance = int.MaxValue;
            foreach (var allowed in AllowedWindowDays)
            {
                var distance = Math.Abs((long)allowed - days);
                if (distance < bestDistance)
                {
                    bestDistance = (int)distance;
                    snapped = allowed;
                }
            }

            return snapped;
        }

        /// <summary>
        /// A query-string date, null when absent; an <see cref="ArgumentException"/> when present but not a date, or not from
        /// <see cref="EarliestDate"/> to <see cref="LatestDate"/>.
        /// </summary>
        private static DateTime? ParseDate(string value, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;

            if (!DateTime.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
            {
                throw new ArgumentException(
                    $"'{value}' is not a date this report understands. Use the form yyyy-MM-dd, for example 2026-09-01.",
                    parameterName);
            }

            if (parsed.Date < EarliestDate || parsed.Date > LatestDate)
            {
                throw new ArgumentException(
                    $"'{value}' is outside the dates this report covers. Use a date from "
                    + EarliestDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " to "
                    + LatestDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".",
                    parameterName);
            }

            return parsed.Date;
        }

        private IActionResult AgentNotFound() => NotFound(new
        {
            code = "agentNotFound",
            message = "No Copilot interaction record has named an agent with this id.",
        });

        /// <summary>
        /// Runs a handler, turning a bad parameter into a 400 and an unexpected failure into a 500 whose detail goes to
        /// Application Insights rather than the browser: it can name the SQL server, a table or a query.
        /// </summary>
        private async Task<IActionResult> Execute(Func<Task<IActionResult>> handler)
        {
            try
            {
                return await handler();
            }
            catch (ApiReplyException)
            {
                // A deliberate response: the global filter could not be evaluated, so the report is refused.
                // net10: ApiReplyExceptionFilter sends it, as Web API 2 sends an HttpResponseException on main.
                throw;
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { code = "invalidRequest", message = ex.Message });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                WebExceptionTelemetry.Report(ex, "AgentProfile");
                return StatusCode((int)HttpStatusCode.InternalServerError, new
                {
                    code = "agentProfileLoadFailed",
                    message = "The agent profile could not be loaded. If this keeps happening, check the database is reachable.",
                });
            }
        }

        /// <summary>One <c>copilot_agents</c> row the key is stored on.</summary>
        internal sealed class AgentRow
        {
            public int Id { get; set; }
            public string Name { get; set; }
            public bool? IsCustomAgent { get; set; }
            public DateTime? NameSeenUtc { get; set; }
            public bool? NameIsFallback { get; set; }
        }

        private sealed class TotalsRow
        {
            public long Turns { get; set; }
            public int Users { get; set; }
            public long UnattributedTurns { get; set; }
        }
    }

    /// <summary>A profile's period: whole UTC dates, both ends inclusive.</summary>
    internal sealed class AgentProfileWindow
    {
        internal AgentProfileWindow(DateTime from, DateTime to)
        {
            From = from.Date;
            To = to.Date;
        }

        internal DateTime From { get; }

        internal DateTime To { get; }

        /// <summary>Midnight after <see cref="To"/>: the exclusive end every statement compares with.</summary>
        internal DateTime ToExclusive => To.AddDays(1);

        /// <summary>What a cached build for the period is keyed on.</summary>
        internal string Key => From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".." + To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
