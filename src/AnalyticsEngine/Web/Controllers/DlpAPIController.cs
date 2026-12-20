using Common.Entities;
using Common.Entities.Config;
using Common.Entities.CopilotAdoption;
using Common.Entities.SpoWebActivity;
using Common.Entities.UserFilters;
using DataUtils.Sql;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.SqlServer;
using System.Globalization;
using System.Linq;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Http;
using Web.AnalyticsWeb.Models.Dlp;
using Web.AnalyticsWeb.Models.UserFilters;
using Web.AnalyticsWeb.Security;

namespace Web.AnalyticsWeb.Controllers
{
    /// <summary>
    /// Reporting API for "which Copilot actions and agents are being blocked by DLP policies, and how
    /// often".
    /// </summary>
    /// <remarks>
    /// <para>
    /// The agent-attributable figures all come from <c>copilot_dlp_events</c>, which is populated from
    /// the policy detail Microsoft embeds in each Copilot interaction record. That is the only source
    /// that names the agent: DLP policies scoped to the "Microsoft 365 Copilot and Copilot Chat"
    /// location do not emit records on the <c>DLP.All</c> feed, and the records that feed does emit
    /// carry the literal <c>UserKey = "DlpAgent"</c> with no agent identity.
    /// https://learn.microsoft.com/en-us/purview/audit-copilot
    /// </para>
    /// <para>
    /// The tenant-wide figures come from <c>dlp_rule_matches</c> and are returned in their own fields so
    /// the UI can keep them visually separate. They are deliberately never joined to Copilot
    /// interactions on user+time: that would invent agent attribution the audit data does not support.
    /// </para>
    /// <para>
    /// Every Copilot query filters on <c>copilot_chats.time_stamp</c> rather than joining back to
    /// <c>audit_events</c> - that is what the denormalised column added by
    /// <c>DenormaliseCopilotChatUserAndTime</c> exists for - and every aggregate is computed in SQL, so
    /// nothing here materialises a per-interaction row set into memory.
    /// </para>
    /// </remarks>
    [Authorize]
    [RoutePrefix("api/Dlp")]
    public class DlpAPIController : ApiController
    {
        /// <summary>Windows the UI offers. Anything else snaps to the nearest, so a hand-edited URL cannot force a huge scan.</summary>
        private static readonly int[] AllowedWindowDays = { 7, 28, 90, 180 };

        /// <summary>
        /// Rows returned per ranked table. Small - these are "top offenders" lists, not exports. Each table is read one
        /// row longer, so that a reader without See PII's floor can tell one that goes on past what it lists
        /// (<see cref="WithoutSmallGroups"/>); that row is never sent.
        /// </summary>
        internal const int TopN = 20;

        private readonly IAnalyticsDbContextFactory _contextFactory;
        private readonly ReportScopeResolver _scopes;
        private readonly Models.SharedComputation<DlpSummary> _summaries;
        private readonly Models.SharedComputation<DlpGovernanceSummary> _governance;
        private readonly Func<DateTime> _utcNow;

        /// <summary>
        /// SQL timeout for each statement behind the page. The default context has none (it is sized for importer
        /// work), so one slow aggregate on a large tenant could hold a request - and every request waiting on it -
        /// until App Service gave up on it.
        /// </summary>
        internal const int CommandTimeoutSeconds = 90;

        /// <summary>
        /// The summaries for every concurrent request with the same window, filter and permission, built once. Reused
        /// for a minute; a failure is reused for 30 seconds rather than retried by every reload of a struggling
        /// database; and nobody waits more than two and a half minutes, inside App Service's request limit.
        /// </summary>
        private static readonly Models.SharedComputation<DlpSummary> SharedSummaries =
            new Models.SharedComputation<DlpSummary>(MemoryCache.Default, "DlpSummary::",
                successTtl: TimeSpan.FromMinutes(1), failureTtl: TimeSpan.FromSeconds(30), deadline: TimeSpan.FromSeconds(150));

        /// <summary>The governance figures, shared and bounded the same way, and reused for <see cref="GovernanceCacheMinutes"/>.</summary>
        private static readonly Models.SharedComputation<DlpGovernanceSummary> SharedGovernance =
            new Models.SharedComputation<DlpGovernanceSummary>(MemoryCache.Default, "DlpGovernance::",
                successTtl: TimeSpan.FromMinutes(GovernanceCacheMinutes), failureTtl: TimeSpan.FromSeconds(30), deadline: TimeSpan.FromSeconds(150));

        public DlpAPIController()
            : this(DefaultAnalyticsDbContextFactory.Instance, ReportScopeResolver.Default)
        {
        }

        /// <summary>
        /// Testable entry point. The queries below are EF LINQ, so a translation failure (an unsupported
        /// expression, a bad navigation) only appears when they actually run - which is why the
        /// integration test points this at a real, migrated database rather than trusting a compile.
        /// No global filter unless <paramref name="scopes"/> supplies one, and the real clock unless <paramref name="utcNow"/>
        /// supplies one.
        /// </summary>
        internal DlpAPIController(IAnalyticsDbContextFactory contextFactory, ReportScopeResolver scopes = null,
            Models.SharedComputation<DlpSummary> summaries = null, Models.SharedComputation<DlpGovernanceSummary> governance = null,
            Func<DateTime> utcNow = null)
        {
            _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
            _scopes = scopes ?? new ReportScopeResolver(GlobalFilterProviders.None, CachedUserDirectorySource.Default);
            _summaries = summaries ?? SharedSummaries;
            _governance = governance ?? SharedGovernance;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>
        /// Inclusive start of the "Last N days" window that ends at <paramref name="nowUtc"/>: midnight N-1 days ago, so the
        /// window covers N calendar dates including today. It is Copilot Adoption's convention
        /// (<see cref="CopilotAdoptionScoring.WindowStartUtc"/>), so the same label means the same dates on both pages;
        /// midnight N days ago, as this page used to start, spans N+1 dates.
        /// </summary>
        internal static DateTime WindowStartUtc(DateTime nowUtc, int windowDays) =>
            CopilotAdoptionScoring.WindowStartUtc(nowUtc, windowDays);

        // GET: api/Dlp/availability
        [HttpGet]
        [Route("availability")]
        public IHttpActionResult Availability()
        {
            return Ok(BuildAvailability());
        }

        internal static DlpAvailability BuildAvailability()
        {
            var settings = new AppConfig().ImportJobSettings ?? new ImportTaskSettings();

            var model = new DlpAvailability
            {
                CopilotDlpAvailable = settings.Copilot,
                TenantDlpAvailable = settings.ImportDlp,
            };

            if (!model.CopilotDlpAvailable)
            {
                model.Reasons.Add(
                    "The Microsoft 365 Copilot audit import is switched off, so there is no per-agent DLP data. "
                    + "Enable 'Copilot interactions' in the installer. This does NOT need the DLP permission - "
                    + "Copilot DLP blocks are carried on the Copilot interaction records themselves.");
            }

            if (!model.TenantDlpAvailable)
            {
                model.Reasons.Add(
                    "The Data Loss Prevention import (DLP.All) is switched off, so tenant-wide policy activity "
                    + "for Exchange, SharePoint/OneDrive and Endpoint is not shown. Enable 'DLP policy events' in "
                    + "the installer and grant the runtime app the 'ActivityFeed.ReadDlp' application permission, "
                    + "which is separate from 'ActivityFeed.Read' and needs its own admin consent.");
            }

            return model;
        }

        /// <summary>
        /// The whole page in one call: KPIs, the ranked tables and the trend. The "top users" table names
        /// people, so a reader without the portal's See PII permission gets it empty (#661) - and the query
        /// behind it is not run for them at all. Such a reader's summary is built under its own cache key and
        /// also leaves out every agent, policy and label row of fewer than five people, together with the
        /// smallest row listed beside one, so the totals cannot give it back (#844, <see cref="WithoutSmallGroups"/>).
        /// </summary>
        // GET: api/Dlp/summary?days=28
        [HttpGet]
        [Route("summary")]
        public async Task<IHttpActionResult> Summary(CancellationToken cancellationToken, int days = 28)
        {
            // The administrator's global filter, resolved for this reader and enforced here whatever the page
            // sends. Everything below describes only the people it leaves them seeing.
            var scope = await _scopes.ResolveAsync(Request, User, null, CancellationToken.None);
            var includeIndividuals = PortalAccess.Evaluate(Request, User).SeePii;

            // Keyed by everything the answer depends on: the window, who it describes, and whether it names them.
            // The build gets the shared deadline's token, so the statements still to run stop when it is given up on,
            // rather than carrying on against a database that is already struggling.
            var key = SnapWindow(days).ToString(CultureInfo.InvariantCulture) + "::" + (includeIndividuals ? "named" : "anonymous") + "::" + scope.Key;
            return Ok(await _summaries.GetAsync(
                key,
                ct => BuildSummaryAsync(days, includeIndividuals, scope.IsRestricted ? scope.Sql : null, ct),
                cancellationToken));
        }

        /// <summary>
        /// The page's governance section (#648): Microsoft's prompt-safety and grounding signals for the Copilot
        /// interactions in the window. Its own call rather than part of <see cref="Summary"/>, because it reads
        /// the largest Copilot tables: the DLP figures render without waiting for it, and a failure here costs
        /// the section, not the page.
        /// </summary>
        /// <remarks>
        /// Aggregates only - no person, no prompt text - so it is open to every signed-in reader, narrowed by the
        /// administrator's global filter exactly as the rest of the page is.
        /// </remarks>
        // GET: api/Dlp/governance?days=28
        [HttpGet]
        [Route("governance")]
        public async Task<IHttpActionResult> Governance(CancellationToken cancellationToken, int days = 28)
        {
            var scope = await _scopes.ResolveAsync(Request, User, null, CancellationToken.None);

            // Keyed by window and by who the figures describe, so readers under different filters never share an
            // answer and readers under the same one do.
            var key = SnapWindow(days).ToString(CultureInfo.InvariantCulture) + "::" + scope.Key;
            return Ok(await _governance.GetAsync(
                key,
                ct => BuildGovernanceAsync(days, scope.IsRestricted ? scope.Sql : null, ct),
                cancellationToken));
        }

        /// <summary>
        /// How long a window's governance figures are reused. They read the largest Copilot tables, and a
        /// tenant-level rate does not move in minutes, so a reload or a second reader in that time costs nothing.
        /// </summary>
        private const int GovernanceCacheMinutes = 10;

        /// <summary>
        /// The query work behind <see cref="Summary"/>, separated so it can be executed against a real
        /// database in tests without an ASP.NET request pipeline.
        /// </summary>
        /// <param name="scope">
        /// The people the summary may describe - the administrator's global filter - or <c>null</c> for
        /// everyone. Narrowed in SQL through <see cref="BuildScopedSummaryAsync"/>; with no filter the summary
        /// is built exactly as before.
        /// </param>
        /// <param name="cancellationToken">
        /// Passed to every statement, so cancelling it stops the ones not yet run: the summary is a dozen or more
        /// sequential aggregates, each allowed <see cref="CommandTimeoutSeconds"/>.
        /// </param>
        internal async Task<DlpSummary> BuildSummaryAsync(int days, bool includeIndividuals = true, ReportUserScope scope = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (scope != null && scope.IsRestricted)
            {
                return await BuildScopedSummaryAsync(days, includeIndividuals, scope, cancellationToken);
            }

            var windowDays = SnapWindow(days);
            var toUtc = _utcNow();
            var fromUtc = WindowStartUtc(toUtc, windowDays);

            using (var db = _contextFactory.Create())
            {
                db.Database.CommandTimeout = CommandTimeoutSeconds;
                var summary = new DlpSummary { FromUtc = fromUtc, ToUtc = toUtc };

                var events = db.copilot_dlp_events
                    .Where(e => e.RelatedChat.TimeStampUtc >= fromUtc && e.RelatedChat.TimeStampUtc <= toUtc);

                var copilot = await events.GroupBy(e => 1).Select(g => new WindowMatchCounts
                {
                    Blocked = g.Count(e => e.IsBlocked),
                    Audited = g.Count(e => !e.IsBlocked),
                    People = includeIndividuals ? 0 : g.Where(e => e.RelatedChat.UserId != null)
                        .Select(e => e.RelatedChat.UserId).Distinct().Count(),
                }).SingleOrDefaultAsync(cancellationToken) ?? new WindowMatchCounts();
                summary.CopilotBlockedCount = copilot.Blocked;
                summary.CopilotAuditedCount = copilot.Audited;

                summary.UsersImpacted = await events
                    .Where(e => e.IsBlocked && e.RelatedChat.UserId != null)
                    .Select(e => e.RelatedChat.UserId).Distinct().CountAsync(cancellationToken);

                summary.AgentsImpacted = await events
                    .Where(e => e.IsBlocked && e.RelatedChat.AgentId != null)
                    .Select(e => e.RelatedChat.AgentId).Distinct().CountAsync(cancellationToken);

                summary.PoliciesInvolved = await events
                    .Where(e => e.DlpPolicyId != null)
                    .Select(e => e.DlpPolicyId).Distinct().CountAsync(cancellationToken);

                summary.TopAgents = ToRows(await events
                    .Where(e => e.RelatedChat.AgentId != null)
                    .GroupBy(e => new { Id = e.RelatedChat.Agent.AgentID, e.RelatedChat.Agent.Name })
                    .Select(g => new RankProjection
                    {
                        Id = g.Key.Id,
                        Name = g.Key.Name,
                        Blocked = g.Count(e => e.IsBlocked),
                        Audited = g.Count(e => !e.IsBlocked),
                        Users = g.Where(e => e.RelatedChat.UserId != null).Select(e => e.RelatedChat.UserId).Distinct().Count(),
                    })
                    .OrderByDescending(r => r.Blocked).ThenByDescending(r => r.Audited).ThenBy(r => r.Id)
                    .Take(TopN + 1).ToListAsync(cancellationToken), countUsers: true);

                // "Which policies blocked THIS agent" - the cross-tab the four independent tables
                // cannot answer on their own.
                await AttachAgentPolicyBreakdownAsync(events, Listed(summary.TopAgents), cancellationToken);

                summary.TopPolicies = ToRows(await events
                    .Where(e => e.DlpPolicyId != null)
                    .GroupBy(e => new { Id = e.Policy.PolicyId, e.Policy.Name })
                    .Select(g => new RankProjection
                    {
                        Id = g.Key.Id,
                        Name = g.Key.Name,
                        Blocked = g.Count(e => e.IsBlocked),
                        Audited = g.Count(e => !e.IsBlocked),
                        Users = g.Where(e => e.RelatedChat.UserId != null).Select(e => e.RelatedChat.UserId).Distinct().Count(),
                    })
                    .OrderByDescending(r => r.Blocked).ThenByDescending(r => r.Audited).ThenBy(r => r.Id)
                    .Take(TopN + 1).ToListAsync(cancellationToken), countUsers: true);

                summary.TopSensitivityLabels = ToRows(await events
                    .Where(e => e.SensitivityLabelId != null)
                    .GroupBy(e => e.SensitivityLabel.LabelId)
                    .Select(g => new RankProjection
                    {
                        Id = g.Key,
                        Name = g.Key,
                        Blocked = g.Count(e => e.IsBlocked),
                        Audited = g.Count(e => !e.IsBlocked),
                        Users = g.Where(e => e.RelatedChat.UserId != null).Select(e => e.RelatedChat.UserId).Distinct().Count(),
                    })
                    .OrderByDescending(r => r.Blocked).ThenByDescending(r => r.Audited).ThenBy(r => r.Id)
                    .Take(TopN + 1).ToListAsync(cancellationToken), countUsers: true);

                // copilot_chats carries only the user's integer id (there is no User navigation on it),
                // so the UPN is joined in here. The grouping is still done in SQL.
                if (includeIndividuals)
                {
                    summary.TopUsers = ToRows(await (from e in events
                                                     where e.RelatedChat.UserId != null
                                                     join u in db.users on e.RelatedChat.UserId equals u.ID
                                                     group e by new { Id = u.ID, u.UserPrincipalName } into g
                                                     select new RankProjection
                                                     {
                                                         Id = SqlFunctions.StringConvert((double)g.Key.Id),
                                                         Name = g.Key.UserPrincipalName,
                                                         Blocked = g.Count(e => e.IsBlocked),
                                                         Audited = g.Count(e => !e.IsBlocked),
                                                     })
                                              .OrderByDescending(r => r.Blocked).ThenByDescending(r => r.Audited)
                                              .Take(TopN).ToListAsync(cancellationToken), countUsers: false);

                    // "Which policies blocked THIS person", the same cross-tab as the agents table.
                    await AttachUserPolicyBreakdownAsync(events, summary.TopUsers, cancellationToken);
                }

                // Grouped by date part in SQL so the trend is one aggregate query rather than pulling
                // every matching row back to group in memory.
                var trend = await events
                    .GroupBy(e => DbFunctions.TruncateTime(e.RelatedChat.TimeStampUtc))
                    .Select(g => new
                    {
                        Date = g.Key,
                        Blocked = g.Count(e => e.IsBlocked),
                        Audited = g.Count(e => !e.IsBlocked),
                    })
                    .ToListAsync(cancellationToken);

                summary.Trend = trend
                    .Where(p => p.Date.HasValue)
                    .OrderBy(p => p.Date.Value)
                    .Select(p => new DlpTrendPoint
                    {
                        Date = p.Date.Value,
                        BlockedCount = p.Blocked,
                        AuditedCount = p.Audited,
                    })
                    .ToList();

                // Tenant-wide DLP.All activity. Separate query, separate fields, never joined to the
                // Copilot figures above.
                var tenantMatches = db.dlp_rule_matches
                    .Where(m => m.AuditEvent.TimeStamp >= fromUtc && m.AuditEvent.TimeStamp <= toUtc);

                var tenant = await tenantMatches.GroupBy(m => 1).Select(g => new WindowMatchCounts
                {
                    Blocked = g.Count(m => m.IsBlocked),
                    Audited = g.Count(m => !m.IsBlocked),
                    People = includeIndividuals ? 0 : g.Where(m => m.AuditEvent.UserId != null)
                        .Select(m => m.AuditEvent.UserId).Distinct().Count(),
                }).SingleOrDefaultAsync(cancellationToken) ?? new WindowMatchCounts();
                summary.TenantBlockedCount = tenant.Blocked;
                summary.TenantAuditedCount = tenant.Audited;

                summary.TenantTopPolicies = ToRows(await tenantMatches
                    .Where(m => m.DlpPolicyId != null)
                    .GroupBy(m => new { Id = m.Policy.PolicyId, m.Policy.Name })
                    .Select(g => new RankProjection
                    {
                        Id = g.Key.Id,
                        Name = g.Key.Name,
                        Blocked = g.Count(m => m.IsBlocked),
                        Audited = g.Count(m => !m.IsBlocked),
                        Users = g.Where(m => m.AuditEvent.UserId != null).Select(m => m.AuditEvent.UserId).Distinct().Count(),
                    })
                    .OrderByDescending(r => r.Blocked).ThenByDescending(r => r.Audited).ThenBy(r => r.Id)
                    .Take(TopN + 1).ToListAsync(cancellationToken), countUsers: false);

                ForReader(summary, includeIndividuals, copilot, tenant);
                return summary;
            }
        }

        /// <summary>Flat shape every ranked query projects into, so one mapper serves them all.</summary>
        private class RankProjection
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public int Blocked { get; set; }
            public int Audited { get; set; }
            public int Users { get; set; }
        }

        private class WindowMatchCounts
        {
            public int Blocked { get; set; }
            public int Audited { get; set; }
            public int People { get; set; }

            public bool IsBelowFloor(int minimumPeople) =>
                (Blocked > 0 || Audited > 0) && People < minimumPeople;
        }

        /// <summary>The narrowed summary's whole-window Copilot figures.</summary>
        private sealed class ScopedTotalsRow : WindowMatchCounts
        {
            public int UsersImpacted { get; set; }
            public int AgentsImpacted { get; set; }
            public int PoliciesInvolved { get; set; }
        }

        /// <summary>One person's matches, for the narrowed top-users table.</summary>
        private sealed class ScopedUserRow
        {
            public int UserId { get; set; }
            public int Blocked { get; set; }
            public int Audited { get; set; }
        }

        /// <summary>One day of the narrowed trend.</summary>
        private sealed class ScopedDayRow
        {
            public DateTime Day { get; set; }
            public int Blocked { get; set; }
            public int Audited { get; set; }
        }

        /// <summary>One (agent, policy) pair of the narrowed agent breakdown.</summary>
        private sealed class ScopedAgentPolicyRow
        {
            public string AgentId { get; set; }
            public string PolicyId { get; set; }
            public string Name { get; set; }
            public int Blocked { get; set; }
            public int Audited { get; set; }
            public int Users { get; set; }
        }

        // The narrowed summary's statements. Each is the unfiltered summary's aggregate with the scope marker
        // on the person the match belongs to - the Copilot interaction's user, the DLP.All audit event's user -
        // so the narrowing happens in SQL, before anything is grouped or returned. A match with no user cannot
        // be attributed to anyone, so it is left out, as under every other report's filter.

        internal const string ScopedTotalsSql = @"
SELECT ISNULL(SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END), 0) AS Blocked,
       ISNULL(SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END), 0) AS Audited,
       COUNT(DISTINCT CASE WHEN @countPeople = 1 THEN c.user_id END) AS People,
       COUNT(DISTINCT CASE WHEN e.is_blocked = 1 THEN c.user_id END) AS UsersImpacted,
       COUNT(DISTINCT CASE WHEN e.is_blocked = 1 THEN c.agent_id END) AS AgentsImpacted,
       COUNT(DISTINCT e.dlp_policy_id) AS PoliciesInvolved
FROM dbo.copilot_dlp_events AS e
INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/;";

        internal const string ScopedAgentsSql = @"
SELECT a.agent_id AS Id, a.name AS Name,
       SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
       SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited,
       COUNT(DISTINCT c.user_id) AS Users
FROM dbo.copilot_dlp_events AS e
INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
INNER JOIN dbo.copilot_agents AS a ON a.id = c.agent_id
WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
GROUP BY a.agent_id, a.name;";

        /// <summary>The policies that affected each of the ranked agents; <c>{agentIds}</c> becomes their parameters.</summary>
        internal const string ScopedAgentPoliciesSql = @"
SELECT a.agent_id AS AgentId, p.policy_id AS PolicyId, p.name AS Name,
       SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
       SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited,
       COUNT(DISTINCT c.user_id) AS Users
FROM dbo.copilot_dlp_events AS e
INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
INNER JOIN dbo.copilot_agents AS a ON a.id = c.agent_id
INNER JOIN dbo.dlp_policies AS p ON p.id = e.dlp_policy_id
WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
  AND a.agent_id IN ({agentIds})
GROUP BY a.agent_id, p.policy_id, p.name;";

        internal const string ScopedPoliciesSql = @"
SELECT p.policy_id AS Id, p.name AS Name,
       SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
       SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited,
       COUNT(DISTINCT c.user_id) AS Users
FROM dbo.copilot_dlp_events AS e
INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
INNER JOIN dbo.dlp_policies AS p ON p.id = e.dlp_policy_id
WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
GROUP BY p.policy_id, p.name;";

        internal const string ScopedLabelsSql = @"
SELECT l.label_id AS Id, l.label_id AS Name,
       SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
       SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited,
       COUNT(DISTINCT c.user_id) AS Users
FROM dbo.copilot_dlp_events AS e
INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
INNER JOIN dbo.sensitivity_labels AS l ON l.id = e.sensitivity_label_id
WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
GROUP BY l.label_id;";

        internal const string ScopedTopUsersSql = @"
SELECT TOP (@top) c.user_id AS UserId,
       SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
       SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited
FROM dbo.copilot_dlp_events AS e
INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
GROUP BY c.user_id
ORDER BY Blocked DESC, Audited DESC, c.user_id;";

        internal const string ScopedTrendSql = @"
SELECT CAST(CAST(c.time_stamp AS date) AS datetime2) AS [Day],
       SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
       SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited
FROM dbo.copilot_dlp_events AS e
INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
GROUP BY CAST(c.time_stamp AS date)
ORDER BY [Day];";

        internal const string ScopedTenantTotalsSql = @"
SELECT ISNULL(SUM(CASE WHEN m.is_blocked = 1 THEN 1 ELSE 0 END), 0) AS Blocked,
       ISNULL(SUM(CASE WHEN m.is_blocked = 0 THEN 1 ELSE 0 END), 0) AS Audited,
       COUNT(DISTINCT CASE WHEN @countPeople = 1 THEN ae.user_id END) AS People
FROM dbo.dlp_rule_matches AS m
INNER JOIN dbo.audit_events AS ae ON ae.id = m.event_id
WHERE ae.time_stamp >= @from AND ae.time_stamp <= @to AND ae.user_id IS NOT NULL/*scope: AND ae.user_id IN {scopeUsers}*/;";

        internal const string ScopedTenantPoliciesSql = @"
SELECT p.policy_id AS Id, p.name AS Name,
       SUM(CASE WHEN m.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
       SUM(CASE WHEN m.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited,
       COUNT(DISTINCT ae.user_id) AS Users
FROM dbo.dlp_rule_matches AS m
INNER JOIN dbo.audit_events AS ae ON ae.id = m.event_id
INNER JOIN dbo.dlp_policies AS p ON p.id = m.dlp_policy_id
WHERE ae.time_stamp >= @from AND ae.time_stamp <= @to AND ae.user_id IS NOT NULL/*scope: AND ae.user_id IN {scopeUsers}*/
GROUP BY p.policy_id, p.name;";

        /// <summary>
        /// The summary narrowed to the people the administrator's global filter leaves this reader seeing.
        /// </summary>
        /// <remarks>
        /// <para><b>Narrowed in SQL.</b> Every figure and ranking is the one <see cref="BuildSummaryAsync"/>
        /// computes, from the same tables, with the scope applied in each statement's WHERE clause - the same
        /// marker and temporary table every other SQL report uses (<see cref="ReportScopeSql"/>). Nothing per
        /// person or per interaction comes back: each statement returns one row, one per day, or one per agent,
        /// policy or label, so a filter covering most of a 200,000-person tenant costs what the unfiltered
        /// summary does, not a row per person and value.</para>
        /// <para><b>One session.</b> The scope's ids are sent and indexed once, on a connection held open for
        /// every statement, rather than once per statement.</para>
        /// <para><b>Fails closed.</b> A match with no user cannot be attributed to anyone, so a filtered summary
        /// leaves it out - the same rule as every other report under a filter.</para>
        /// </remarks>
        private async Task<DlpSummary> BuildScopedSummaryAsync(int days, bool includeIndividuals, ReportUserScope scope,
            CancellationToken cancellationToken)
        {
            var windowDays = SnapWindow(days);
            var toUtc = _utcNow();
            var fromUtc = WindowStartUtc(toUtc, windowDays);

            using (var db = _contextFactory.Create())
            {
                db.Database.CommandTimeout = CommandTimeoutSeconds;

                // Opened here, not by EF, so the temporary table lives for every statement below. Created by a
                // command with no parameters, which runs as a plain batch: one with parameters runs inside
                // sp_executesql, and a temporary table created there is gone when it returns.
                await AzureSqlTokenAuth.OpenAsync(db.Database.Connection);
                await db.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction, ReportScopeSql.SessionCreateSql, cancellationToken);
                await db.Database.ExecuteSqlCommandAsync(
                    TransactionalBehavior.DoNotEnsureTransaction, ReportScopeSql.SessionFillSql, cancellationToken, ReportScopeSql.CreateParameter(scope));

                Task<List<T>> QueryAsync<T>(string sql, params SqlParameter[] extra)
                {
                    var parameters = new object[] { new SqlParameter("@from", fromUtc), new SqlParameter("@to", toUtc) }
                        .Concat(extra)
                        .ToArray();
                    return db.Database.SqlQuery<T>(ReportScopeSql.ApplyInSession(sql, scope), parameters).ToListAsync(cancellationToken);
                }

                var summary = new DlpSummary { FromUtc = fromUtc, ToUtc = toUtc };

                var totals = (await QueryAsync<ScopedTotalsRow>(ScopedTotalsSql,
                    new SqlParameter("@countPeople", !includeIndividuals))).Single();
                summary.CopilotBlockedCount = totals.Blocked;
                summary.CopilotAuditedCount = totals.Audited;
                summary.UsersImpacted = totals.UsersImpacted;
                summary.AgentsImpacted = totals.AgentsImpacted;
                summary.PoliciesInvolved = totals.PoliciesInvolved;

                summary.TopAgents = Rank(await QueryAsync<RankProjection>(ScopedAgentsSql), countUsers: true);

                // Which policies affected each ranked agent - the same cross-tab as the unfiltered summary's,
                // counted over the matches of people in scope only.
                var listedAgents = Listed(summary.TopAgents);
                var agentIds = listedAgents.Select(a => a.Id).Where(id => !string.IsNullOrEmpty(id)).ToList();
                if (agentIds.Count > 0)
                {
                    var agentParameters = agentIds
                        .Select((id, i) => new SqlParameter("@agent" + i.ToString(CultureInfo.InvariantCulture), id))
                        .ToArray();
                    var breakdown = await QueryAsync<ScopedAgentPolicyRow>(
                        ScopedAgentPoliciesSql.Replace("{agentIds}", string.Join(", ", agentParameters.Select(p => p.ParameterName))),
                        agentParameters);

                    AttachPolicies(listedAgents, breakdown.Select(r => new PolicyBreakdownRow
                    {
                        Key = r.AgentId,
                        PolicyId = r.PolicyId,
                        Name = r.Name,
                        Blocked = r.Blocked,
                        Audited = r.Audited,
                        Users = r.Users,
                    }));
                }

                summary.TopPolicies = Rank(await QueryAsync<RankProjection>(ScopedPoliciesSql), countUsers: true);
                summary.TopSensitivityLabels = Rank(await QueryAsync<RankProjection>(ScopedLabelsSql), countUsers: true);

                if (includeIndividuals)
                {
                    var ranked = await QueryAsync<ScopedUserRow>(ScopedTopUsersSql, new SqlParameter("@top", TopN));
                    var ids = ranked.Select(r => r.UserId).ToList();
                    var names = ids.Count == 0
                        ? new Dictionary<int, string>()
                        : await db.users.Where(u => ids.Contains(u.ID)).ToDictionaryAsync(u => u.ID, u => u.UserPrincipalName, cancellationToken);

                    summary.TopUsers = ToRows(ranked.Select(r => new RankProjection
                    {
                        Id = r.UserId.ToString(CultureInfo.InvariantCulture),
                        Name = names.TryGetValue(r.UserId, out var upn) ? upn : null,
                        Blocked = r.Blocked,
                        Audited = r.Audited,
                    }).ToList(), countUsers: false);

                    // Every person listed is in scope, so their own breakdown needs no further narrowing.
                    var events = db.copilot_dlp_events
                        .Where(e => e.RelatedChat.TimeStampUtc >= fromUtc && e.RelatedChat.TimeStampUtc <= toUtc
                                    && e.RelatedChat.UserId != null);
                    await AttachUserPolicyBreakdownAsync(events, summary.TopUsers, cancellationToken);
                }

                summary.Trend = (await QueryAsync<ScopedDayRow>(ScopedTrendSql))
                    .OrderBy(d => d.Day)
                    .Select(d => new DlpTrendPoint { Date = d.Day, BlockedCount = d.Blocked, AuditedCount = d.Audited })
                    .ToList();

                // Tenant-wide DLP.All activity, narrowed the same way through the audit event's user. Separate
                // statements, separate fields, never joined to the Copilot figures above.
                var tenant = (await QueryAsync<WindowMatchCounts>(ScopedTenantTotalsSql,
                    new SqlParameter("@countPeople", !includeIndividuals))).Single();
                summary.TenantBlockedCount = tenant.Blocked;
                summary.TenantAuditedCount = tenant.Audited;
                summary.TenantTopPolicies = Rank(await QueryAsync<RankProjection>(ScopedTenantPoliciesSql), countUsers: false);

                ForReader(summary, includeIndividuals, totals, tenant);
                return summary;
            }
        }

        /// <summary>
        /// Finishes a summary for its reader. Each ranked table was read one row longer than it lists: a reader with See PII
        /// is shown the first <see cref="TopN"/> rows of each, as before, and a reader without it what
        /// <see cref="WithoutSmallGroups"/> leaves of them.
        /// </summary>
        private static void ForReader(DlpSummary summary, bool includeIndividuals, WindowMatchCounts copilot, WindowMatchCounts tenant)
        {
            if (!includeIndividuals)
            {
                var minimumPeople = ReportScopeResolver.MinimumPeopleWithoutSeePii;
                WithholdSmallSources(summary, copilot.IsBelowFloor(minimumPeople), tenant.IsBelowFloor(minimumPeople));
                WithoutSmallGroups(summary, minimumPeople);
                return;
            }

            summary.TopAgents = Listed(summary.TopAgents);
            summary.TopPolicies = Listed(summary.TopPolicies);
            summary.TopSensitivityLabels = Listed(summary.TopSensitivityLabels);
            summary.TenantTopPolicies = Listed(summary.TenantTopPolicies);
        }

        internal static void WithholdSmallSources(DlpSummary summary, bool copilot, bool tenant)
        {
            if (copilot)
            {
                summary.CopilotBlockedCount = summary.CopilotAuditedCount = summary.UsersImpacted
                    = summary.AgentsImpacted = summary.PoliciesInvolved = null;
                summary.TopAgents.Clear();
                summary.TopPolicies.Clear();
                summary.TopSensitivityLabels.Clear();
                summary.Trend.Clear();
            }

            if (tenant)
            {
                summary.TenantBlockedCount = summary.TenantAuditedCount = null;
                summary.TenantTopPolicies.Clear();
            }
        }

        /// <summary>The rows a ranked table lists: its first <see cref="TopN"/>. A new list of the same rows.</summary>
        private static List<DlpImpactRow> Listed(List<DlpImpactRow> ranked) =>
            (ranked ?? new List<DlpImpactRow>()).Take(TopN).ToList();

        /// <summary>
        /// The summary for a reader who does not hold the portal's See PII permission (#844). An agent, policy, sensitivity
        /// label or tenant-wide policy that affected fewer than <paramref name="minimumPeople"/> people is left out of its
        /// table - its counts would be those few people's own. The KPI totals beside each table, less the rows it lists, are
        /// the rows it leaves out, together; so whenever a table leaves a row out, or ranks more rows than the
        /// <see cref="TopN"/> it lists (those can be a small one's too), its smallest row still listed - by people, then id -
        /// is left out as well. The totals less the rows listed then always include a row of at least
        /// <paramref name="minimumPeople"/> people, never one small row's figures: the rule of
        /// <see cref="WebActivitySmallGroups.WithoutSmallRows{T}"/>. The policies under each listed agent are held the same way
        /// against that agent's own figures. The top-users table is never built for such a reader. Edits
        /// <paramref name="summary"/>: it was built for readers without the permission alone, under its own cache key, so no
        /// reader with it is ever served this object.
        /// </summary>
        /// <remarks>
        /// Each table arrives as ranked, up to <see cref="TopN"/> + 1 rows long: a row past <see cref="TopN"/> only says that
        /// the table goes on, and is never shown. Every policy under an agent is read, so an agent's policies never go on past
        /// what they list. One person can be behind several rows, so their people are never added up: the row left out with a
        /// small one holds the minimum on its own.
        /// </remarks>
        internal static void WithoutSmallGroups(DlpSummary summary, int minimumPeople)
        {
            List<DlpImpactRow> Floor(List<DlpImpactRow> ranked, out int leftOut)
            {
                var listed = Listed(ranked);
                var shown = WithoutSmallRows(listed, goesOnPastTheList: ranked != null && ranked.Count > TopN, minimumPeople);
                leftOut = listed.Count - shown.Count;
                return shown;
            }

            summary.TopAgents = Floor(summary.TopAgents, out var agents);
            foreach (var agent in summary.TopAgents)
            {
                if (agent.Policies != null) agent.Policies = WithoutSmallRows(agent.Policies, goesOnPastTheList: false, minimumPeople);
            }

            summary.TopPolicies = Floor(summary.TopPolicies, out var policies);
            summary.TopSensitivityLabels = Floor(summary.TopSensitivityLabels, out var labels);
            summary.TenantTopPolicies = Floor(summary.TenantTopPolicies, out var tenantPolicies);
            summary.MinimumGroupSize = minimumPeople;
            summary.WithheldRowsByTable = new DlpWithheldRows
            {
                Agents = agents,
                Policies = policies,
                SensitivityLabels = labels,
                TenantPolicies = tenantPolicies,
            };
            summary.WithheldRows = agents + policies + labels + tenantPolicies;
        }

        /// <summary>
        /// The rows of one table, or of one agent's policies, that <see cref="WithoutSmallGroups"/> shows: none of fewer than
        /// <paramref name="minimumPeople"/> people and, whenever one is left out or the table
        /// <paramref name="goesOnPastTheList"/>, not the smallest row shown either. A new list, in the table's order.
        /// </summary>
        private static List<DlpImpactRow> WithoutSmallRows(List<DlpImpactRow> rows, bool goesOnPastTheList, int minimumPeople)
        {
            var shown = WebActivitySmallGroups.WithoutSmallRows(rows, r => r.People, SmallestRowName, minimumPeople, out var leftOut);
            if (leftOut == 0 && goesOnPastTheList && shown.Count > 0)
            {
                shown.Remove(shown.OrderBy(r => r.People).ThenBy(SmallestRowName, StringComparer.Ordinal).First());
            }

            return shown;
        }

        /// <summary>What tells two rows of as many people apart when the smallest is chosen: the id, then the name.</summary>
        private static string SmallestRowName(DlpImpactRow row) => (row.Id ?? string.Empty) + "\u0000" + (row.Name ?? string.Empty);

        /// <summary>
        /// The narrowed equivalent of a ranked query: every agent, policy or label's figures - grouped in SQL,
        /// so one row each - ranked by blocked, then audited, then id, so equal rows always come in the same order.
        /// The first <see cref="TopN"/> + 1, as the unfiltered summary reads them (<see cref="ForReader"/>).
        /// </summary>
        private static List<DlpImpactRow> Rank(List<RankProjection> rows, bool countUsers)
        {
            return ToRows(rows
                .OrderByDescending(r => r.Blocked).ThenByDescending(r => r.Audited).ThenBy(r => r.Id, StringComparer.Ordinal)
                .Take(TopN + 1)
                .ToList(), countUsers);
        }

        /// <summary>One (subject, policy) pair with its counts, before it is attached to a ranked row.</summary>
        private class PolicyBreakdownRow
        {
            /// <summary>The ranked row this belongs to, matched against <see cref="DlpImpactRow.Id"/>.</summary>
            public string Key { get; set; }
            public string PolicyId { get; set; }
            public string Name { get; set; }
            public int Blocked { get; set; }
            public int Audited { get; set; }

            /// <summary>Distinct people behind the pair; 0 where nobody asks (the people's own breakdown).</summary>
            public int Users { get; set; }
        }

        /// <summary>
        /// Fills in, for each agent already ranked, the policies that affected it.
        /// </summary>
        /// <remarks>
        /// One grouped query for all of them rather than one per agent - a per-row query would be
        /// N+1 against the largest tables in the schema. It is scoped to the agents actually being
        /// displayed (at most <see cref="TopN"/>), so the IN clause stays far below SQL Server's
        /// parameter limit and the result set is bounded by agents x policies, not by interactions.
        /// </remarks>
        private static async Task AttachAgentPolicyBreakdownAsync(
            IQueryable<Common.Entities.Entities.AuditLog.CopilotDlpEvent> events,
            List<DlpImpactRow> agents,
            CancellationToken cancellationToken)
        {
            var agentIds = agents.Select(a => a.Id).Where(id => !string.IsNullOrEmpty(id)).ToList();
            if (agentIds.Count == 0)
            {
                return;
            }

            var breakdown = await events
                .Where(e => e.RelatedChat.AgentId != null
                            && e.DlpPolicyId != null
                            && agentIds.Contains(e.RelatedChat.Agent.AgentID))
                .GroupBy(e => new
                {
                    AgentId = e.RelatedChat.Agent.AgentID,
                    PolicyId = e.Policy.PolicyId,
                    e.Policy.Name,
                })
                .Select(g => new
                {
                    g.Key.AgentId,
                    g.Key.PolicyId,
                    g.Key.Name,
                    Blocked = g.Count(e => e.IsBlocked),
                    Audited = g.Count(e => !e.IsBlocked),
                    Users = g.Where(e => e.RelatedChat.UserId != null).Select(e => e.RelatedChat.UserId).Distinct().Count(),
                })
                .ToListAsync(cancellationToken);

            AttachPolicies(agents, breakdown.Select(r => new PolicyBreakdownRow
            {
                Key = r.AgentId,
                PolicyId = r.PolicyId,
                Name = r.Name,
                Blocked = r.Blocked,
                Audited = r.Audited,
                Users = r.Users,
            }));
        }

        /// <summary>
        /// Fills in, for each person already ranked, the policies that affected them.
        /// </summary>
        /// <remarks>
        /// Same one-query-for-all shape as the agent breakdown. Users are keyed by their integer id
        /// rather than a string, so the grouping is done on the id and only converted to the ranked
        /// row's string form when matching - the ranked ids come from SQL's STR(), so comparing the
        /// integers avoids depending on that formatting.
        /// </remarks>
        private static async Task AttachUserPolicyBreakdownAsync(
            IQueryable<Common.Entities.Entities.AuditLog.CopilotDlpEvent> events,
            List<DlpImpactRow> users,
            CancellationToken cancellationToken)
        {
            var userIds = new List<int?>();
            foreach (var user in users)
            {
                int parsed;
                if (int.TryParse(user.Id, out parsed))
                {
                    userIds.Add(parsed);
                }
            }

            if (userIds.Count == 0)
            {
                return;
            }

            var breakdown = await events
                .Where(e => e.RelatedChat.UserId != null
                            && e.DlpPolicyId != null
                            && userIds.Contains(e.RelatedChat.UserId))
                .GroupBy(e => new
                {
                    UserId = e.RelatedChat.UserId,
                    PolicyId = e.Policy.PolicyId,
                    e.Policy.Name,
                })
                .Select(g => new
                {
                    g.Key.UserId,
                    g.Key.PolicyId,
                    g.Key.Name,
                    Blocked = g.Count(e => e.IsBlocked),
                    Audited = g.Count(e => !e.IsBlocked),
                })
                .ToListAsync(cancellationToken);

            AttachPolicies(users, breakdown.Select(r => new PolicyBreakdownRow
            {
                Key = r.UserId.HasValue ? r.UserId.Value.ToString(CultureInfo.InvariantCulture) : null,
                PolicyId = r.PolicyId,
                Name = r.Name,
                Blocked = r.Blocked,
                Audited = r.Audited,
            }));
        }

        /// <summary>
        /// Hangs each ranked row's policies off it, ordered the same way as every other table.
        /// </summary>
        private static void AttachPolicies(List<DlpImpactRow> rows, IEnumerable<PolicyBreakdownRow> breakdown)
        {
            var byKey = breakdown
                .Where(r => r.Key != null)
                .GroupBy(r => r.Key)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var row in rows)
            {
                List<PolicyBreakdownRow> matches;
                if (row.Id == null || !byKey.TryGetValue(row.Id, out matches))
                {
                    // No policy detail for this row: an empty list, not null, so the UI can tell
                    // "expanded and there is nothing" apart from "this row has no breakdown".
                    row.Policies = new List<DlpImpactRow>();
                    continue;
                }

                row.Policies = matches
                    .OrderByDescending(r => r.Blocked).ThenByDescending(r => r.Audited)
                    .Select(r => new DlpImpactRow
                    {
                        Id = r.PolicyId,
                        Name = string.IsNullOrEmpty(r.Name) ? r.PolicyId : r.Name,
                        BlockedCount = r.Blocked,
                        AuditedCount = r.Audited,
                        People = r.Users,
                    })
                    .ToList();
            }
        }

        private static List<DlpImpactRow> ToRows(List<RankProjection> projections, bool countUsers)
        {
            return projections.Select(p => new DlpImpactRow
            {
                Id = p.Id == null ? null : p.Id.Trim(),
                // Agents, policies and labels can arrive with an id but no friendly name; showing the id
                // beats showing a blank row the admin cannot act on.
                Name = string.IsNullOrEmpty(p.Name) ? p.Id : p.Name,
                BlockedCount = p.Blocked,
                AuditedCount = p.Audited,
                UsersAffected = countUsers ? (int?)p.Users : null,
                People = p.Users,
            }).ToList();
        }

        // ---------------------------------------------------------------------------------------------------
        // Governance signals (#648)
        //
        // One statement per detail table. Each starts from the window's counted turns, read through
        // IX_copilot_chats_time_stamp_user_id and narrowed by the same scope marker as the rest of the page.
        // The NOT EXISTS matches CopilotTurnSql.CountedTurn on (time_stamp, event_id). A turn expands to its
        // constituent audit records through IX_copilot_chat_duplicates_counted_event_id: none of their
        // signal evidence is discarded, even when a constituent sits just outside the window boundary.
        // Only aggregates leave SQL. Keep the statements self-contained constants for the benchmark reader.
        // OPTION (RECOMPILE) because the windows differ by 25x in size: a plan compiled for 7 days must not be
        // reused for 180, nor the reverse.
        //
        // No index carries the two flags. The original raw-record queries' scans and semi-joins were measured at
        // synthetic 200,000-user scale (4M interactions over 180 days, 8.4M messages, 7M accessed resources) by
        // Benchmarks/Invoke-CopilotGovernanceBenchmark.ps1, which reads these constants out of this file - keep
        // their names starting with "Governance". The rejected shape matters most: reducing each interaction with
        // OUTER APPLY ("aggregate per interaction, seek through the time_stamp index") made the optimiser spool
        // both tables and probe the spool once per interaction - 54M logical reads and 52 s at 28 days, against
        // 251k reads and about 4 s for the original two statements. Those measurements predate turn pairing:
        // distinct turn counts and the resource-identity aggregate below also retain every twin's evidence.
        // ---------------------------------------------------------------------------------------------------

        /// <summary>
        /// The window's interactions, and the jailbreak flag (<c>copilot_event_messages.jailbreak_detected</c>) as
        /// reported and flagged interaction counts.
        /// </summary>
        /// <remarks>
        /// <para><b>A NULL flag is not reported, not clean.</b> An interaction is in the denominator only if at least
        /// one of its messages carries the flag, true or false, and in the numerator only if one carries it true.
        /// One whose messages are all NULL - every row imported before #570, and any payload that omits the field -
        /// is in neither.</para>
        /// <para>Reduce reported messages to one nullable flag per canonical turn in one pass. A flag on any
        /// constituent belongs to the turn; the left join preserves turns with no reported message.
        /// Reusing the expanded turn set in three distinct-count semi-joins caused millions of message
        /// lookups at synthetic scale, so the final counts share this one aggregate.</para>
        /// </remarks>
        internal const string GovernanceMessagesSql = @"
WITH turn_records AS (
    SELECT c.event_id AS counted_event_id, turn_record.event_id
    FROM dbo.copilot_chats AS c
    CROSS APPLY (
        SELECT c.event_id
        UNION ALL
        SELECT constituent.event_id FROM dbo.copilot_chat_duplicates AS constituent
        WHERE constituent.counted_event_id = c.event_id
    ) AS turn_record
    WHERE c.time_stamp >= @from AND c.time_stamp <= @to/*scope: AND c.user_id IN {scopeUsers}*/
      AND NOT EXISTS (SELECT 1 FROM dbo.copilot_chat_duplicates AS turn_dup WHERE turn_dup.time_stamp = c.time_stamp AND turn_dup.event_id = c.event_id)
), turn_flags AS (
    SELECT c.counted_event_id,
           MAX(CAST(m.jailbreak_detected AS int)) AS JailbreakFlag
    FROM turn_records AS c
    LEFT JOIN dbo.copilot_event_messages AS m
        ON m.copilot_chat_id = c.event_id AND m.jailbreak_detected IS NOT NULL
    GROUP BY c.counted_event_id
)
SELECT COUNT_BIG(*) AS Interactions,
       COUNT_BIG(JailbreakFlag) AS JailbreakReported,
       ISNULL(SUM(CAST(JailbreakFlag AS bigint)), 0) AS JailbreakFlagged
FROM turn_flags
OPTION (RECOMPILE);";

        /// <summary>
        /// The resources Copilot used in the window: the XPIA flag
        /// (<c>copilot_event_accessed_resources.xpia_detected</c>) as reported and flagged interaction counts, and
        /// how many of the resources carried a sensitivity label.
        /// </summary>
        /// <remarks>
        /// Each turn's resources are reduced on the importer's full seven-column resource identity first,
        /// then to one row per turn. Identical accesses count once, but their flags are combined before any
        /// evidence is lost. <c>MAX</c> ignores NULLs, so a turn whose resources all left the flag out
        /// gets a NULL maximum, which <c>COUNT_BIG</c> skips: not reported, so in neither side of the rate. The label
        /// share counts every resource, because an absent <c>SensitivityLabelId</c> means the content carried no label.
        /// </remarks>
        internal const string GovernanceResourcesSql = @"
WITH turn_records AS (
    SELECT c.event_id AS counted_event_id, turn_record.event_id
    FROM dbo.copilot_chats AS c
    CROSS APPLY (
        SELECT c.event_id
        UNION ALL
        SELECT constituent.event_id FROM dbo.copilot_chat_duplicates AS constituent
        WHERE constituent.counted_event_id = c.event_id
    ) AS turn_record
    WHERE c.time_stamp >= @from AND c.time_stamp <= @to/*scope: AND c.user_id IN {scopeUsers}*/
      AND NOT EXISTS (SELECT 1 FROM dbo.copilot_chat_duplicates AS turn_dup WHERE turn_dup.time_stamp = c.time_stamp AND turn_dup.event_id = c.event_id)
), turn_resources AS (
    SELECT c.counted_event_id,
           a.resource_id_id, a.resource_name_id, a.resource_site_url_id, a.resource_type_id,
           a.sensitivity_label_id, a.action_id, a.list_item_unique_id_id,
           MAX(CAST(a.xpia_detected AS int)) AS XpiaFlagged
    FROM turn_records AS c
    INNER JOIN dbo.copilot_event_accessed_resources AS a ON a.copilot_chat_id = c.event_id
    GROUP BY c.counted_event_id,
             a.resource_id_id, a.resource_name_id, a.resource_site_url_id, a.resource_type_id,
             a.sensitivity_label_id, a.action_id, a.list_item_unique_id_id
)
SELECT COUNT_BIG(*) AS InteractionsWithResources,
       ISNULL(SUM(x.Resources), 0) AS Resources,
       ISNULL(SUM(x.Labelled), 0) AS LabelledResources,
       COUNT_BIG(x.XpiaFlagged) AS XpiaReported,
       ISNULL(SUM(CAST(x.XpiaFlagged AS bigint)), 0) AS XpiaFlagged
FROM (
    SELECT a.counted_event_id,
           COUNT_BIG(*) AS Resources,
           COUNT_BIG(a.sensitivity_label_id) AS Labelled,
           MAX(a.XpiaFlagged) AS XpiaFlagged
    FROM turn_resources AS a
    GROUP BY a.counted_event_id
) AS x
OPTION (RECOMPILE);";

        /// <summary>
        /// Interactions per AI model name, and - on the grand-total row - interactions with any model at all.
        /// Grouped by name, so a model reported under several versions or providers is one row.
        /// </summary>
        /// <remarks>
        /// The junction tables are small - Microsoft names a model on few interactions - so the cost is the hash
        /// join with the window. <c>GROUPING SETS</c> computes both distinct counts from one pass over it, through
        /// an in-memory spool. A <c>DISTINCT</c>-first rewrite has no spool and read 15-23 times fewer pages, but it
        /// joins the window twice: in an interleaved A/B it was 13-41% slower here and 24-34% slower for plugins.
        /// </remarks>
        internal const string GovernanceModelsSql = @"
WITH turn_records AS (
    SELECT c.event_id AS counted_event_id, turn_record.event_id
    FROM dbo.copilot_chats AS c
    CROSS APPLY (
        SELECT c.event_id
        UNION ALL
        SELECT constituent.event_id FROM dbo.copilot_chat_duplicates AS constituent
        WHERE constituent.counted_event_id = c.event_id
    ) AS turn_record
    WHERE c.time_stamp >= @from AND c.time_stamp <= @to/*scope: AND c.user_id IN {scopeUsers}*/
      AND NOT EXISTS (SELECT 1 FROM dbo.copilot_chat_duplicates AS turn_dup WHERE turn_dup.time_stamp = c.time_stamp AND turn_dup.event_id = c.event_id)
)
SELECT x.Name,
       CAST(GROUPING(x.Name) AS bit) AS IsTotal,
       COUNT_BIG(DISTINCT x.counted_event_id) AS Interactions
FROM (
    SELECT c.counted_event_id, m.[name] AS Name
    FROM turn_records AS c
    INNER JOIN dbo.copilot_event_ai_models AS em ON em.copilot_chat_id = c.event_id
    INNER JOIN dbo.copilot_ai_models AS m ON m.id = em.model_id
) AS x
GROUP BY GROUPING SETS ((x.Name), ())
OPTION (RECOMPILE);";

        /// <summary>
        /// Interactions per AI system plugin, and - on the grand-total row - interactions with any plugin. A
        /// plugin is named by its id ("BingWebSearch"), falling back to its name when the payload had no id.
        /// </summary>
        internal const string GovernancePluginsSql = @"
WITH turn_records AS (
    SELECT c.event_id AS counted_event_id, turn_record.event_id
    FROM dbo.copilot_chats AS c
    CROSS APPLY (
        SELECT c.event_id
        UNION ALL
        SELECT constituent.event_id FROM dbo.copilot_chat_duplicates AS constituent
        WHERE constituent.counted_event_id = c.event_id
    ) AS turn_record
    WHERE c.time_stamp >= @from AND c.time_stamp <= @to/*scope: AND c.user_id IN {scopeUsers}*/
      AND NOT EXISTS (SELECT 1 FROM dbo.copilot_chat_duplicates AS turn_dup WHERE turn_dup.time_stamp = c.time_stamp AND turn_dup.event_id = c.event_id)
)
SELECT x.Name,
       CAST(GROUPING(x.Name) AS bit) AS IsTotal,
       COUNT_BIG(DISTINCT x.counted_event_id) AS Interactions
FROM (
    SELECT c.counted_event_id, COALESCE(p.plugin_id, p.[name]) AS Name
    FROM turn_records AS c
    INNER JOIN dbo.copilot_event_ai_system_plugins AS ep ON ep.copilot_chat_id = c.event_id
    INNER JOIN dbo.copilot_ai_system_plugins AS p ON p.id = ep.ai_system_plugin_id
) AS x
GROUP BY GROUPING SETS ((x.Name), ())
OPTION (RECOMPILE);";

        /// <summary>One row of <see cref="GovernanceMessagesSql"/>.</summary>
        private sealed class GovernanceMessagesRow
        {
            public long Interactions { get; set; }
            public long JailbreakReported { get; set; }
            public long JailbreakFlagged { get; set; }
        }

        /// <summary>One row of <see cref="GovernanceResourcesSql"/>.</summary>
        private sealed class GovernanceResourcesRow
        {
            public long InteractionsWithResources { get; set; }
            public long Resources { get; set; }
            public long LabelledResources { get; set; }
            public long XpiaReported { get; set; }
            public long XpiaFlagged { get; set; }
        }

        /// <summary>One row of <see cref="GovernanceModelsSql"/> or <see cref="GovernancePluginsSql"/>.</summary>
        private sealed class GovernanceMixQueryRow
        {
            public string Name { get; set; }
            public bool IsTotal { get; set; }
            public long Interactions { get; set; }
        }

        /// <summary>
        /// The query work behind <see cref="Governance"/>, separated so it can run against a real database in
        /// tests. <paramref name="scope"/> is the administrator's global filter, or <c>null</c> for everyone.
        /// </summary>
        internal async Task<DlpGovernanceSummary> BuildGovernanceAsync(int days, ReportUserScope scope = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var windowDays = SnapWindow(days);
            var toUtc = _utcNow();
            var fromUtc = WindowStartUtc(toUtc, windowDays);
            var restricted = scope != null && scope.IsRestricted;
            var effectiveScope = restricted ? scope : ReportUserScope.Everyone;

            using (var db = _contextFactory.Create())
            {
                db.Database.CommandTimeout = CommandTimeoutSeconds;

                // Opened here, not by EF, so a scope's temporary table lives for every statement below - the same
                // session pattern as BuildScopedSummaryAsync.
                await AzureSqlTokenAuth.OpenAsync(db.Database.Connection);
                if (restricted)
                {
                    await db.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction, ReportScopeSql.SessionCreateSql, cancellationToken);
                    await db.Database.ExecuteSqlCommandAsync(
                        TransactionalBehavior.DoNotEnsureTransaction, ReportScopeSql.SessionFillSql, cancellationToken, ReportScopeSql.CreateParameter(scope));
                }

                Task<List<T>> QueryAsync<T>(string sql)
                {
                    return db.Database.SqlQuery<T>(
                        ReportScopeSql.ApplyInSession(sql, effectiveScope),
                        new SqlParameter("@from", fromUtc),
                        new SqlParameter("@to", toUtc)).ToListAsync(cancellationToken);
                }

                var messages = (await QueryAsync<GovernanceMessagesRow>(GovernanceMessagesSql)).Single();
                var resources = (await QueryAsync<GovernanceResourcesRow>(GovernanceResourcesSql)).Single();
                var models = await QueryAsync<GovernanceMixQueryRow>(GovernanceModelsSql);
                var plugins = await QueryAsync<GovernanceMixQueryRow>(GovernancePluginsSql);

                return new DlpGovernanceSummary
                {
                    FromUtc = fromUtc,
                    ToUtc = toUtc,
                    Interactions = messages.Interactions,
                    Jailbreak = new DlpGovernanceRate
                    {
                        FlaggedInteractions = messages.JailbreakFlagged,
                        ReportedInteractions = messages.JailbreakReported,
                    },
                    Xpia = new DlpGovernanceRate
                    {
                        FlaggedInteractions = resources.XpiaFlagged,
                        ReportedInteractions = resources.XpiaReported,
                    },
                    SensitivityLabels = new DlpGovernanceLabelShare
                    {
                        LabelledResources = resources.LabelledResources,
                        Resources = resources.Resources,
                        InteractionsWithResources = resources.InteractionsWithResources,
                    },
                    InteractionsWithModel = models.Where(r => r.IsTotal).Select(r => r.Interactions).SingleOrDefault(),
                    Models = DlpGovernanceMaths.Mix(MixRows(models), messages.Interactions),
                    InteractionsWithPlugin = plugins.Where(r => r.IsTotal).Select(r => r.Interactions).SingleOrDefault(),
                    Plugins = DlpGovernanceMaths.Mix(MixRows(plugins), messages.Interactions),
                };
            }
        }

        private static IEnumerable<DlpGovernanceMixRow> MixRows(IEnumerable<GovernanceMixQueryRow> rows)
        {
            return rows
                .Where(r => !r.IsTotal)
                .Select(r => new DlpGovernanceMixRow { Name = r.Name, Interactions = r.Interactions });
        }

        /// <summary>Snaps an arbitrary day count to the nearest offered window.</summary>
        internal static int SnapWindow(int days)
        {
            var snapped = AllowedWindowDays[0];
            var bestDistance = int.MaxValue;

            foreach (var allowed in AllowedWindowDays)
            {
                var distance = Math.Abs(allowed - days);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    snapped = allowed;
                }
            }

            return snapped;
        }
    }
}
