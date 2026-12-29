using Common.Entities;
using Common.Entities.Config;
using Common.Entities.CopilotAdoption;
using Common.Entities.CopilotInvestment;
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
        /// The whole page in one call: KPIs, the ranked tables and the trend. The top-users table and each
        /// agent's policy breakdown are loaded only for readers with See PII. Other readers use a separate cache key
        /// and their summary leaves out every agent, policy and label row of fewer than five people, together with the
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
        /// administrator's global filter exactly as the rest of the page is. A reader without See PII is not given a
        /// figure about fewer than five people (<see cref="DlpGovernanceSummary.WithoutFewPeople"/>, #844).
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
            var governance = await _governance.GetAsync(
                key,
                ct => BuildGovernanceAsync(days, scope.IsRestricted ? scope.Sql : null, ct),
                cancellationToken);

            // The answer is shared by every reader of the same window and people, so the figures about fewer than five
            // people are taken out of a copy, for the readers who may not see them.
            return Ok(PortalAccess.Evaluate(Request, User).SeePii
                ? governance
                : governance.WithoutFewPeople(ReportScopeResolver.MinimumPeopleWithoutSeePii));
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

                var copilot = await TotalsAsync(events
                    .GroupBy(e => e.RelatedChat.UserId)
                    .Select(g => new PersonTotals
                    {
                        UserId = g.Key,
                        Blocked = g.Sum(e => e.IsBlocked ? 1 : 0),
                        Audited = g.Sum(e => e.IsBlocked ? 0 : 1),
                        NoAgentBlocked = g.Sum(e => e.RelatedChat.AgentId == null && e.IsBlocked ? 1 : 0),
                        NoAgentAudited = g.Sum(e => e.RelatedChat.AgentId == null && !e.IsBlocked ? 1 : 0),
                        NoPolicyBlocked = g.Sum(e => e.DlpPolicyId == null && e.IsBlocked ? 1 : 0),
                        NoPolicyAudited = g.Sum(e => e.DlpPolicyId == null && !e.IsBlocked ? 1 : 0),
                        NoLabelBlocked = g.Sum(e => e.SensitivityLabelId == null && e.IsBlocked ? 1 : 0),
                        NoLabelAudited = g.Sum(e => e.SensitivityLabelId == null && !e.IsBlocked ? 1 : 0),
                    }), cancellationToken);
                summary.CopilotBlockedCount = copilot.Blocked;
                summary.CopilotAuditedCount = copilot.Audited;
                summary.UsersImpacted = copilot.BlockedPeople;

                summary.AgentsImpacted = await events
                    .Where(e => e.IsBlocked && e.RelatedChat.AgentId != null)
                    .Select(e => e.RelatedChat.AgentId).Distinct().CountAsync(cancellationToken);

                summary.PoliciesInvolved = await events
                    .Where(e => e.DlpPolicyId != null)
                    .Select(e => e.DlpPolicyId).Distinct().CountAsync(cancellationToken);

                summary.TopAgents = ToRows(await RankedAsync(events
                    .Where(e => e.RelatedChat.AgentId != null)
                    .GroupBy(e => new { Id = e.RelatedChat.Agent.AgentID, e.RelatedChat.Agent.Name, e.RelatedChat.UserId })
                    .Select(g => new PersonMatches
                    {
                        Id = g.Key.Id,
                        Name = g.Key.Name,
                        UserId = g.Key.UserId,
                        Blocked = g.Sum(e => e.IsBlocked ? 1 : 0),
                        Audited = g.Sum(e => e.IsBlocked ? 0 : 1),
                    }), cancellationToken), countUsers: true);

                if (includeIndividuals)
                {
                    await AttachAgentPolicyBreakdownAsync(events, Listed(summary.TopAgents), cancellationToken);
                }

                summary.TopPolicies = ToRows(await RankedAsync(events
                    .Where(e => e.DlpPolicyId != null)
                    .GroupBy(e => new { Id = e.Policy.PolicyId, e.Policy.Name, e.RelatedChat.UserId })
                    .Select(g => new PersonMatches
                    {
                        Id = g.Key.Id,
                        Name = g.Key.Name,
                        UserId = g.Key.UserId,
                        Blocked = g.Sum(e => e.IsBlocked ? 1 : 0),
                        Audited = g.Sum(e => e.IsBlocked ? 0 : 1),
                    }), cancellationToken), countUsers: true);

                summary.TopSensitivityLabels = ToRows(await RankedAsync(events
                    .Where(e => e.SensitivityLabelId != null)
                    .GroupBy(e => new { Id = e.SensitivityLabel.LabelId, e.RelatedChat.UserId })
                    .Select(g => new PersonMatches
                    {
                        Id = g.Key.Id,
                        Name = g.Key.Id,
                        UserId = g.Key.UserId,
                        Blocked = g.Sum(e => e.IsBlocked ? 1 : 0),
                        Audited = g.Sum(e => e.IsBlocked ? 0 : 1),
                    }), cancellationToken), countUsers: true);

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
                    .GroupBy(e => new { Date = DbFunctions.TruncateTime(e.RelatedChat.TimeStampUtc), e.RelatedChat.UserId })
                    .Select(g => new
                    {
                        g.Key.Date,
                        g.Key.UserId,
                        Blocked = g.Sum(e => e.IsBlocked ? 1 : 0),
                        Audited = g.Sum(e => e.IsBlocked ? 0 : 1),
                    })
                    .GroupBy(p => p.Date)
                    .Select(g => new
                    {
                        Date = g.Key,
                        Blocked = g.Sum(p => p.Blocked),
                        Audited = g.Sum(p => p.Audited),
                        BlockedPeople = g.Sum(p => p.UserId != null && p.Blocked > 0 ? 1 : 0),
                        AuditedPeople = g.Sum(p => p.UserId != null && p.Audited > 0 ? 1 : 0),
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
                        BlockedPeople = p.BlockedPeople,
                        AuditedPeople = p.AuditedPeople,
                    })
                    .ToList();

                // Tenant-wide DLP.All activity. Separate query, separate fields, never joined to the
                // Copilot figures above.
                var tenantMatches = db.dlp_rule_matches
                    .Where(m => m.AuditEvent.TimeStamp >= fromUtc && m.AuditEvent.TimeStamp <= toUtc);

                var tenant = await TotalsAsync(tenantMatches
                    .GroupBy(m => m.AuditEvent.UserId)
                    .Select(g => new PersonTotals
                    {
                        UserId = g.Key,
                        Blocked = g.Sum(m => m.IsBlocked ? 1 : 0),
                        Audited = g.Sum(m => m.IsBlocked ? 0 : 1),
                        NoAgentBlocked = 0,
                        NoAgentAudited = 0,
                        NoPolicyBlocked = g.Sum(m => m.DlpPolicyId == null && m.IsBlocked ? 1 : 0),
                        NoPolicyAudited = g.Sum(m => m.DlpPolicyId == null && !m.IsBlocked ? 1 : 0),
                        NoLabelBlocked = 0,
                        NoLabelAudited = 0,
                    }), cancellationToken);
                summary.TenantBlockedCount = tenant.Blocked;
                summary.TenantAuditedCount = tenant.Audited;

                summary.TenantTopPolicies = ToRows(await RankedAsync(tenantMatches
                    .Where(m => m.DlpPolicyId != null)
                    .GroupBy(m => new { Id = m.Policy.PolicyId, m.Policy.Name, m.AuditEvent.UserId })
                    .Select(g => new PersonMatches
                    {
                        Id = g.Key.Id,
                        Name = g.Key.Name,
                        UserId = g.Key.UserId,
                        Blocked = g.Sum(m => m.IsBlocked ? 1 : 0),
                        Audited = g.Sum(m => m.IsBlocked ? 0 : 1),
                    }), cancellationToken), countUsers: false);

                ForReader(summary, includeIndividuals, copilot, tenant);
                return summary;
            }
        }

        /// <summary>
        /// One person's matches under one agent, policy or label. Every query groups by person first and then adds the people
        /// up, so a figure and the people behind it come out of one pass over the matches: EF turns a distinct count inside a
        /// group into a correlated query of its own, one for each count.
        /// </summary>
        private sealed class PersonMatches
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public int? UserId { get; set; }
            public int Blocked { get; set; }
            public int Audited { get; set; }
        }

        /// <summary>One person's matches in the whole window, and those no row of a table can name.</summary>
        private sealed class PersonTotals
        {
            public int? UserId { get; set; }
            public int Blocked { get; set; }
            public int Audited { get; set; }
            public int NoAgentBlocked { get; set; }
            public int NoAgentAudited { get; set; }
            public int NoPolicyBlocked { get; set; }
            public int NoPolicyAudited { get; set; }
            public int NoLabelBlocked { get; set; }
            public int NoLabelAudited { get; set; }
        }

        /// <summary>Matches by verdict, and the distinct people behind them. Matches with no user are counted; nobody is behind them.</summary>
        private class MatchCounts
        {
            public int Blocked { get; set; }
            public int Audited { get; set; }
            public int People { get; set; }
            public int BlockedPeople { get; set; }
            public int AuditedPeople { get; set; }
        }

        /// <summary>Flat shape every ranked query projects into, so one mapper serves them all.</summary>
        private sealed class RankProjection : MatchCounts
        {
            public string Id { get; set; }
            public string Name { get; set; }
        }

        /// <summary>
        /// A source's whole window, with the matches that belong to no row of a table - no agent, policy or label was named -
        /// and the people behind those. They are in the totals beside a table and never in the table itself.
        /// </summary>
        private sealed class WindowMatchCounts : MatchCounts
        {
            public int NoAgentBlocked { get; set; }
            public int NoAgentAudited { get; set; }
            public int NoAgentBlockedPeople { get; set; }
            public int NoAgentAuditedPeople { get; set; }
            public int NoPolicyBlocked { get; set; }
            public int NoPolicyAudited { get; set; }
            public int NoPolicyBlockedPeople { get; set; }
            public int NoPolicyAuditedPeople { get; set; }
            public int NoLabelBlocked { get; set; }
            public int NoLabelAudited { get; set; }
            public int NoLabelBlockedPeople { get; set; }
            public int NoLabelAuditedPeople { get; set; }

            public bool IsBelowFloor(int minimumPeople) => People < minimumPeople && (Blocked > 0 || Audited > 0);

            public UnlistedPeople Unlisted() => new UnlistedPeople
            {
                NoAgentBlocked = Behind(NoAgentBlocked, NoAgentBlockedPeople),
                NoAgentAudited = Behind(NoAgentAudited, NoAgentAuditedPeople),
                NoPolicyBlocked = Behind(NoPolicyBlocked, NoPolicyBlockedPeople),
                NoPolicyAudited = Behind(NoPolicyAudited, NoPolicyAuditedPeople),
                NoLabelBlocked = Behind(NoLabelBlocked, NoLabelBlockedPeople),
                NoLabelAudited = Behind(NoLabelAudited, NoLabelAuditedPeople),
            };
        }

        /// <summary>People behind the matches a table cannot name, by verdict: in effect a row of the table that is never listed.</summary>
        internal struct UnlistedPeople
        {
            public int NoAgentBlocked;
            public int NoAgentAudited;
            public int NoPolicyBlocked;
            public int NoPolicyAudited;
            public int NoLabelBlocked;
            public int NoLabelAudited;
        }

        /// <summary>
        /// The people a count is taken to be about. A count with nobody identified behind it is treated as one person's:
        /// nothing says it is about more.
        /// </summary>
        private static int Behind(int? count, int people) => count > 0 ? Math.Max(people, 1) : 0;

        /// <summary>The top rows of one table, one more than it lists, from each person's matches under each row.</summary>
        private static Task<List<RankProjection>> RankedAsync(IQueryable<PersonMatches> matches, CancellationToken cancellationToken) =>
            matches
                .GroupBy(m => new { m.Id, m.Name })
                .Select(g => new RankProjection
                {
                    Id = g.Key.Id,
                    Name = g.Key.Name,
                    Blocked = g.Sum(m => m.Blocked),
                    Audited = g.Sum(m => m.Audited),
                    People = g.Sum(m => m.UserId != null ? 1 : 0),
                    BlockedPeople = g.Sum(m => m.UserId != null && m.Blocked > 0 ? 1 : 0),
                    AuditedPeople = g.Sum(m => m.UserId != null && m.Audited > 0 ? 1 : 0),
                })
                .OrderByDescending(r => r.Blocked).ThenByDescending(r => r.Audited).ThenBy(r => r.Id)
                .Take(TopN + 1).ToListAsync(cancellationToken);

        /// <summary>A source's whole window, from each person's matches in it.</summary>
        private static async Task<WindowMatchCounts> TotalsAsync(IQueryable<PersonTotals> people, CancellationToken cancellationToken) =>
            await people
                .GroupBy(p => 1)
                .Select(g => new WindowMatchCounts
                {
                    Blocked = g.Sum(p => p.Blocked),
                    Audited = g.Sum(p => p.Audited),
                    People = g.Sum(p => p.UserId != null ? 1 : 0),
                    BlockedPeople = g.Sum(p => p.UserId != null && p.Blocked > 0 ? 1 : 0),
                    AuditedPeople = g.Sum(p => p.UserId != null && p.Audited > 0 ? 1 : 0),
                    NoAgentBlocked = g.Sum(p => p.NoAgentBlocked),
                    NoAgentAudited = g.Sum(p => p.NoAgentAudited),
                    NoAgentBlockedPeople = g.Sum(p => p.UserId != null && p.NoAgentBlocked > 0 ? 1 : 0),
                    NoAgentAuditedPeople = g.Sum(p => p.UserId != null && p.NoAgentAudited > 0 ? 1 : 0),
                    NoPolicyBlocked = g.Sum(p => p.NoPolicyBlocked),
                    NoPolicyAudited = g.Sum(p => p.NoPolicyAudited),
                    NoPolicyBlockedPeople = g.Sum(p => p.UserId != null && p.NoPolicyBlocked > 0 ? 1 : 0),
                    NoPolicyAuditedPeople = g.Sum(p => p.UserId != null && p.NoPolicyAudited > 0 ? 1 : 0),
                    NoLabelBlocked = g.Sum(p => p.NoLabelBlocked),
                    NoLabelAudited = g.Sum(p => p.NoLabelAudited),
                    NoLabelBlockedPeople = g.Sum(p => p.UserId != null && p.NoLabelBlocked > 0 ? 1 : 0),
                    NoLabelAuditedPeople = g.Sum(p => p.UserId != null && p.NoLabelAudited > 0 ? 1 : 0),
                })
                .SingleOrDefaultAsync(cancellationToken) ?? new WindowMatchCounts();

        /// <summary>The narrowed summary's distinct agents and policies in the window.</summary>
        private sealed class ScopedBreadthRow
        {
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
        private sealed class ScopedDayRow : MatchCounts
        {
            public DateTime Day { get; set; }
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
        // be attributed to anyone, so it is left out, as under every other report's filter. As in the unfiltered
        // summary, each groups by person first and then adds the people up.

        /// <summary>The matches and the people behind them, from one row <c>x</c> per person.</summary>
        private const string VerdictCountsSql = @"
       ISNULL(SUM(x.Blocked), 0) AS Blocked, ISNULL(SUM(x.Audited), 0) AS Audited,
       COUNT(*) AS People,
       COUNT(CASE WHEN x.Blocked > 0 THEN 1 END) AS BlockedPeople,
       COUNT(CASE WHEN x.Audited > 0 THEN 1 END) AS AuditedPeople";

        internal const string ScopedTotalsSql = @"
SELECT" + VerdictCountsSql + @",
       ISNULL(SUM(x.NoAgentBlocked), 0) AS NoAgentBlocked, ISNULL(SUM(x.NoAgentAudited), 0) AS NoAgentAudited,
       COUNT(CASE WHEN x.NoAgentBlocked > 0 THEN 1 END) AS NoAgentBlockedPeople,
       COUNT(CASE WHEN x.NoAgentAudited > 0 THEN 1 END) AS NoAgentAuditedPeople,
       ISNULL(SUM(x.NoPolicyBlocked), 0) AS NoPolicyBlocked, ISNULL(SUM(x.NoPolicyAudited), 0) AS NoPolicyAudited,
       COUNT(CASE WHEN x.NoPolicyBlocked > 0 THEN 1 END) AS NoPolicyBlockedPeople,
       COUNT(CASE WHEN x.NoPolicyAudited > 0 THEN 1 END) AS NoPolicyAuditedPeople,
       ISNULL(SUM(x.NoLabelBlocked), 0) AS NoLabelBlocked, ISNULL(SUM(x.NoLabelAudited), 0) AS NoLabelAudited,
       COUNT(CASE WHEN x.NoLabelBlocked > 0 THEN 1 END) AS NoLabelBlockedPeople,
       COUNT(CASE WHEN x.NoLabelAudited > 0 THEN 1 END) AS NoLabelAuditedPeople
FROM (
    SELECT c.user_id,
           SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
           SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited,
           SUM(CASE WHEN c.agent_id IS NULL AND e.is_blocked = 1 THEN 1 ELSE 0 END) AS NoAgentBlocked,
           SUM(CASE WHEN c.agent_id IS NULL AND e.is_blocked = 0 THEN 1 ELSE 0 END) AS NoAgentAudited,
           SUM(CASE WHEN e.dlp_policy_id IS NULL AND e.is_blocked = 1 THEN 1 ELSE 0 END) AS NoPolicyBlocked,
           SUM(CASE WHEN e.dlp_policy_id IS NULL AND e.is_blocked = 0 THEN 1 ELSE 0 END) AS NoPolicyAudited,
           SUM(CASE WHEN e.sensitivity_label_id IS NULL AND e.is_blocked = 1 THEN 1 ELSE 0 END) AS NoLabelBlocked,
           SUM(CASE WHEN e.sensitivity_label_id IS NULL AND e.is_blocked = 0 THEN 1 ELSE 0 END) AS NoLabelAudited
    FROM dbo.copilot_dlp_events AS e
    INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
    WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
    GROUP BY c.user_id
) AS x;";

        internal const string ScopedBreadthSql = @"
SELECT COUNT(DISTINCT CASE WHEN e.is_blocked = 1 THEN c.agent_id END) AS AgentsImpacted,
       COUNT(DISTINCT e.dlp_policy_id) AS PoliciesInvolved
FROM dbo.copilot_dlp_events AS e
INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/;";

        internal const string ScopedAgentsSql = @"
SELECT x.Id, x.Name," + VerdictCountsSql + @"
FROM (
    SELECT a.agent_id AS Id, a.name AS Name, c.user_id,
           SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
           SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited
    FROM dbo.copilot_dlp_events AS e
    INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
    INNER JOIN dbo.copilot_agents AS a ON a.id = c.agent_id
    WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
    GROUP BY a.agent_id, a.name, c.user_id
) AS x
GROUP BY x.Id, x.Name;";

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
SELECT x.Id, x.Name," + VerdictCountsSql + @"
FROM (
    SELECT p.policy_id AS Id, p.name AS Name, c.user_id,
           SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
           SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited
    FROM dbo.copilot_dlp_events AS e
    INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
    INNER JOIN dbo.dlp_policies AS p ON p.id = e.dlp_policy_id
    WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
    GROUP BY p.policy_id, p.name, c.user_id
) AS x
GROUP BY x.Id, x.Name;";

        internal const string ScopedLabelsSql = @"
SELECT x.Id, x.Id AS Name," + VerdictCountsSql + @"
FROM (
    SELECT l.label_id AS Id, c.user_id,
           SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
           SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited
    FROM dbo.copilot_dlp_events AS e
    INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
    INNER JOIN dbo.sensitivity_labels AS l ON l.id = e.sensitivity_label_id
    WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
    GROUP BY l.label_id, c.user_id
) AS x
GROUP BY x.Id;";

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
SELECT CAST(x.[Day] AS datetime2) AS [Day]," + VerdictCountsSql + @"
FROM (
    SELECT CAST(c.time_stamp AS date) AS [Day], c.user_id,
           SUM(CASE WHEN e.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
           SUM(CASE WHEN e.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited
    FROM dbo.copilot_dlp_events AS e
    INNER JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id
    WHERE c.time_stamp >= @from AND c.time_stamp <= @to AND c.user_id IS NOT NULL/*scope: AND c.user_id IN {scopeUsers}*/
    GROUP BY CAST(c.time_stamp AS date), c.user_id
) AS x
GROUP BY x.[Day]
ORDER BY x.[Day];";

        internal const string ScopedTenantTotalsSql = @"
SELECT" + VerdictCountsSql + @",
       0 AS NoAgentBlocked, 0 AS NoAgentAudited, 0 AS NoAgentBlockedPeople, 0 AS NoAgentAuditedPeople,
       ISNULL(SUM(x.NoPolicyBlocked), 0) AS NoPolicyBlocked, ISNULL(SUM(x.NoPolicyAudited), 0) AS NoPolicyAudited,
       COUNT(CASE WHEN x.NoPolicyBlocked > 0 THEN 1 END) AS NoPolicyBlockedPeople,
       COUNT(CASE WHEN x.NoPolicyAudited > 0 THEN 1 END) AS NoPolicyAuditedPeople,
       0 AS NoLabelBlocked, 0 AS NoLabelAudited, 0 AS NoLabelBlockedPeople, 0 AS NoLabelAuditedPeople
FROM (
    SELECT ae.user_id,
           SUM(CASE WHEN m.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
           SUM(CASE WHEN m.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited,
           SUM(CASE WHEN m.dlp_policy_id IS NULL AND m.is_blocked = 1 THEN 1 ELSE 0 END) AS NoPolicyBlocked,
           SUM(CASE WHEN m.dlp_policy_id IS NULL AND m.is_blocked = 0 THEN 1 ELSE 0 END) AS NoPolicyAudited
    FROM dbo.dlp_rule_matches AS m
    INNER JOIN dbo.audit_events AS ae ON ae.id = m.event_id
    WHERE ae.time_stamp >= @from AND ae.time_stamp <= @to AND ae.user_id IS NOT NULL/*scope: AND ae.user_id IN {scopeUsers}*/
    GROUP BY ae.user_id
) AS x;";

        internal const string ScopedTenantPoliciesSql = @"
SELECT x.Id, x.Name," + VerdictCountsSql + @"
FROM (
    SELECT p.policy_id AS Id, p.name AS Name, ae.user_id,
           SUM(CASE WHEN m.is_blocked = 1 THEN 1 ELSE 0 END) AS Blocked,
           SUM(CASE WHEN m.is_blocked = 0 THEN 1 ELSE 0 END) AS Audited
    FROM dbo.dlp_rule_matches AS m
    INNER JOIN dbo.audit_events AS ae ON ae.id = m.event_id
    INNER JOIN dbo.dlp_policies AS p ON p.id = m.dlp_policy_id
    WHERE ae.time_stamp >= @from AND ae.time_stamp <= @to AND ae.user_id IS NOT NULL/*scope: AND ae.user_id IN {scopeUsers}*/
    GROUP BY p.policy_id, p.name, ae.user_id
) AS x
GROUP BY x.Id, x.Name;";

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

                var totals = (await QueryAsync<WindowMatchCounts>(ScopedTotalsSql)).Single();
                summary.CopilotBlockedCount = totals.Blocked;
                summary.CopilotAuditedCount = totals.Audited;
                summary.UsersImpacted = totals.BlockedPeople;

                var breadth = (await QueryAsync<ScopedBreadthRow>(ScopedBreadthSql)).Single();
                summary.AgentsImpacted = breadth.AgentsImpacted;
                summary.PoliciesInvolved = breadth.PoliciesInvolved;

                summary.TopAgents = Rank(await QueryAsync<RankProjection>(ScopedAgentsSql), countUsers: true);

                if (includeIndividuals)
                {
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
                    .Select(d => new DlpTrendPoint
                    {
                        Date = d.Day,
                        BlockedCount = d.Blocked,
                        AuditedCount = d.Audited,
                        BlockedPeople = d.BlockedPeople,
                        AuditedPeople = d.AuditedPeople,
                    })
                    .ToList();

                // Tenant-wide DLP.All activity, narrowed the same way through the audit event's user. Separate
                // statements, separate fields, never joined to the Copilot figures above.
                var tenant = (await QueryAsync<WindowMatchCounts>(ScopedTenantTotalsSql)).Single();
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
                WithholdSmallTotals(summary, copilot, tenant, minimumPeople);
                WithoutSmallGroups(summary, minimumPeople, copilot.Unlisted(), tenant.Unlisted());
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
                summary.CopilotWithheld = true;
                summary.CopilotBlockedCount = summary.CopilotAuditedCount = summary.UsersImpacted
                    = summary.AgentsImpacted = summary.PoliciesInvolved = null;
                summary.TopAgents.Clear();
                summary.TopPolicies.Clear();
                summary.TopSensitivityLabels.Clear();
                summary.Trend.Clear();
            }

            if (tenant)
            {
                summary.TenantWithheld = true;
                summary.TenantBlockedCount = summary.TenantAuditedCount = null;
                summary.TenantTopPolicies.Clear();
            }
        }

        /// <summary>
        /// Withholds a verdict's total when fewer than <paramref name="minimumPeople"/> people are behind it (#844): a source
        /// can hold hundreds of people who were only audited and one who was blocked, and "blocked: 9" would be theirs. The
        /// people and agents blocked go with the blocked total. No total of the two verdicts together is served, so one of
        /// them withheld cannot be worked out from the other.
        /// </summary>
        private static void WithholdSmallTotals(DlpSummary summary, MatchCounts copilot, MatchCounts tenant, int minimumPeople)
        {
            bool Few(int count, int people) => SmallPopulations.IsSmall(Behind(count, people), minimumPeople);

            if (Few(copilot.Blocked, copilot.BlockedPeople))
            {
                summary.CopilotBlockedCount = summary.UsersImpacted = summary.AgentsImpacted = null;
            }

            if (Few(copilot.Audited, copilot.AuditedPeople)) summary.CopilotAuditedCount = null;
            if (Few(tenant.Blocked, tenant.BlockedPeople)) summary.TenantBlockedCount = null;
            if (Few(tenant.Audited, tenant.AuditedPeople)) summary.TenantAuditedCount = null;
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
        /// <see cref="WebActivitySmallGroups.WithoutSmallRows{T}"/>. The top-users table is never built for such a reader.
        /// Per-agent policy breakdowns are also withheld: the policy table and the breakdowns group the same matches
        /// in different ways, so filtering each breakdown independently is not enough to protect small groups. Edits
        /// <paramref name="summary"/>: it was built for readers without the permission alone, under its own cache key, so no
        /// reader with it is ever served this object.
        /// </summary>
        /// <remarks>
        /// Each table arrives as ranked, up to <see cref="TopN"/> + 1 rows long: a row past <see cref="TopN"/> only says that
        /// the table goes on, and is never shown. One person can be behind several rows, so their people are never added up:
        /// the row left out with a small one holds the minimum on its own.
        /// <para>A row listed can still hold one or two blocked people among many audited ones, so each verdict of the rows
        /// listed, and of the trend's days, is then held to the same rule on its own people:
        /// <see cref="WithoutSmallVerdicts"/>.</para>
        /// </remarks>
        internal static void WithoutSmallGroups(DlpSummary summary, int minimumPeople,
            UnlistedPeople copilot = default(UnlistedPeople), UnlistedPeople tenant = default(UnlistedPeople))
        {
            List<DlpImpactRow> Floor(List<DlpImpactRow> ranked, int unlistedBlocked, int unlistedAudited, out int leftOut)
            {
                var listed = Listed(ranked);
                var goesOn = ranked != null && ranked.Count > TopN;
                var shown = WithoutSmallRows(listed, goesOn, minimumPeople);
                leftOut = listed.Count - shown.Count;
                return WithoutSmallVerdicts(ranked, shown, goesOn, unlistedBlocked, unlistedAudited, minimumPeople);
            }

            summary.TopAgents = Floor(summary.TopAgents, copilot.NoAgentBlocked, copilot.NoAgentAudited, out var agents);
            foreach (var agent in summary.TopAgents)
            {
                agent.Policies = null;
            }

            summary.TopPolicies = Floor(summary.TopPolicies, copilot.NoPolicyBlocked, copilot.NoPolicyAudited, out var policies);
            summary.TopSensitivityLabels = Floor(summary.TopSensitivityLabels, copilot.NoLabelBlocked, copilot.NoLabelAudited, out var labels);
            summary.TenantTopPolicies = Floor(summary.TenantTopPolicies, tenant.NoPolicyBlocked, tenant.NoPolicyAudited, out var tenantPolicies);
            WithoutSmallVerdictDays(summary.Trend, minimumPeople);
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
        /// The rows of one table that <see cref="WithoutSmallGroups"/> shows: none of fewer than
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

        /// <summary>
        /// Withholds, in the rows a table shows, every blocked or audited count of fewer than <paramref name="minimumPeople"/>
        /// people. Within each verdict, the total beside the table less the counts listed is then the counts that are not:
        /// those withheld, those of the rows left out, of the rows past the list, and of the matches with nothing to list them
        /// under. When any of those is a few people's and none is <paramref name="minimumPeople"/> people's or more, the
        /// listed count with the fewest people goes too (<see cref="SmallPopulations.WithholdOverlappingComplement"/>).
        /// </summary>
        /// <returns>
        /// The rows, those with a withheld count after the rest and by the figures they still show: in its place in the
        /// ranking, a withheld count would lie between its neighbours'.
        /// </returns>
        private static List<DlpImpactRow> WithoutSmallVerdicts(List<DlpImpactRow> ranked, List<DlpImpactRow> shown, bool goesOnPastTheList,
            int unlistedBlocked, int unlistedAudited, int minimumPeople)
        {
            if (shown.Count == 0) return shown;

            var isShown = new HashSet<DlpImpactRow>(shown);
            bool[] Withheld(Func<DlpImpactRow, int> behind, int unlisted)
            {
                var people = ranked.Select(behind).ToList();
                var withheld = ranked.Select((r, i) => !isShown.Contains(r) || SmallPopulations.IsSmall(people[i], minimumPeople)).ToList();
                people.Add(unlisted);
                withheld.Add(true);
                if (goesOnPastTheList)
                {
                    // Nothing says how few people are behind the rows that were never read.
                    people.Add(1);
                    withheld.Add(true);
                }

                var result = withheld.ToArray();
                SmallPopulations.WithholdOverlappingComplement(people, result, minimumPeople);
                return result;
            }

            var blocked = Withheld(r => Behind(r.BlockedCount, r.BlockedPeople), unlistedBlocked);
            var audited = Withheld(r => Behind(r.AuditedCount, r.AuditedPeople), unlistedAudited);
            var any = false;
            for (var i = 0; i < ranked.Count; i++)
            {
                if (!isShown.Contains(ranked[i])) continue;
                if (blocked[i]) ranked[i].BlockedCount = null;
                if (audited[i]) ranked[i].AuditedCount = null;
                any = any || blocked[i] || audited[i];
            }

            return !any
                ? shown
                : shown
                    .OrderBy(r => r.BlockedCount == null).ThenByDescending(r => r.BlockedCount)
                    .ThenBy(r => r.AuditedCount == null).ThenByDescending(r => r.AuditedCount)
                    .ThenBy(SmallestRowName, StringComparer.Ordinal)
                    .ToList();
        }

        /// <summary>
        /// The same for the trend, whose days hold every match between them: a day's count of a few people's matches is
        /// withheld and, unless a withheld day holds enough people, so is the day with the fewest of those that do.
        /// </summary>
        private static void WithoutSmallVerdictDays(List<DlpTrendPoint> days, int minimumPeople)
        {
            bool[] Withheld(Func<DlpTrendPoint, int> behind)
            {
                var people = days.Select(behind).ToList();
                var withheld = people.Select(p => SmallPopulations.IsSmall(p, minimumPeople)).ToArray();
                SmallPopulations.WithholdOverlappingComplement(people, withheld, minimumPeople);
                return withheld;
            }

            var blocked = Withheld(d => Behind(d.BlockedCount, d.BlockedPeople));
            var audited = Withheld(d => Behind(d.AuditedCount, d.AuditedPeople));
            for (var i = 0; i < days.Count; i++)
            {
                if (blocked[i]) days[i].BlockedCount = null;
                if (audited[i]) days[i].AuditedCount = null;
            }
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
                UsersAffected = countUsers ? (int?)p.People : null,
                People = p.People,
                BlockedPeople = p.BlockedPeople,
                AuditedPeople = p.AuditedPeople,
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
        /// <para>The turns are added up per person before they are added up at all, so the distinct people behind each
        /// count come out of the same pass: a reader without See PII is not given a count about fewer than five.</para>
        /// </remarks>
        internal const string GovernanceMessagesSql = @"
WITH turn_records AS (
    SELECT c.event_id AS counted_event_id, c.user_id, turn_record.event_id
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
    SELECT c.counted_event_id, c.user_id,
           MAX(CAST(m.jailbreak_detected AS int)) AS JailbreakFlag
    FROM turn_records AS c
    LEFT JOIN dbo.copilot_event_messages AS m
        ON m.copilot_chat_id = c.event_id AND m.jailbreak_detected IS NOT NULL
    GROUP BY c.counted_event_id, c.user_id
), person_flags AS (
    SELECT user_id,
           COUNT_BIG(*) AS Interactions,
           COUNT_BIG(JailbreakFlag) AS JailbreakReported,
           ISNULL(SUM(CAST(JailbreakFlag AS bigint)), 0) AS JailbreakFlagged
    FROM turn_flags
    GROUP BY user_id
)
SELECT ISNULL(SUM(Interactions), 0) AS Interactions,
       ISNULL(SUM(JailbreakReported), 0) AS JailbreakReported,
       ISNULL(SUM(JailbreakFlagged), 0) AS JailbreakFlagged,
       COUNT_BIG(user_id) AS People,
       COUNT_BIG(CASE WHEN JailbreakReported > 0 THEN user_id END) AS JailbreakReportedPeople,
       COUNT_BIG(CASE WHEN JailbreakFlagged > 0 THEN user_id END) AS JailbreakFlaggedPeople,
       COUNT_BIG(CASE WHEN JailbreakReported > JailbreakFlagged THEN user_id END) AS JailbreakCleanPeople,
       COUNT_BIG(CASE WHEN Interactions > JailbreakReported THEN user_id END) AS JailbreakUnknownPeople
FROM person_flags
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
        /// Keep turns without a resource for the coverage complements. A left-join placeholder is not a
        /// resource, even alongside real resources from another constituent of the same turn.
        /// </remarks>
        internal const string GovernanceResourcesSql = @"
WITH turn_records AS (
    SELECT c.event_id AS counted_event_id, c.user_id, turn_record.event_id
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
    SELECT c.counted_event_id, c.user_id,
           a.resource_id_id, a.resource_name_id, a.resource_site_url_id, a.resource_type_id,
           a.sensitivity_label_id, a.action_id, a.list_item_unique_id_id,
           MAX(CAST(a.xpia_detected AS int)) AS XpiaFlagged,
           MAX(CASE WHEN a.copilot_chat_id IS NULL THEN 0 ELSE 1 END) AS HasResource
    FROM turn_records AS c
    LEFT JOIN dbo.copilot_event_accessed_resources AS a ON a.copilot_chat_id = c.event_id
    GROUP BY c.counted_event_id, c.user_id,
             a.resource_id_id, a.resource_name_id, a.resource_site_url_id, a.resource_type_id,
             a.sensitivity_label_id, a.action_id, a.list_item_unique_id_id
), turn_totals AS (
    SELECT a.counted_event_id, a.user_id,
           SUM(CAST(a.HasResource AS bigint)) AS Resources,
           COUNT_BIG(a.sensitivity_label_id) AS Labelled,
           MAX(a.XpiaFlagged) AS XpiaFlagged
    FROM turn_resources AS a
    GROUP BY a.counted_event_id, a.user_id
), person_totals AS (
    SELECT x.user_id,
           COUNT_BIG(*) AS Interactions,
           COUNT_BIG(CASE WHEN x.Resources > 0 THEN 1 END) AS InteractionsWithResources,
           SUM(x.Resources) AS Resources,
           SUM(x.Labelled) AS LabelledResources,
           COUNT_BIG(x.XpiaFlagged) AS XpiaReported,
           ISNULL(SUM(CAST(x.XpiaFlagged AS bigint)), 0) AS XpiaFlagged
    FROM turn_totals AS x
    GROUP BY x.user_id
)
SELECT ISNULL(SUM(InteractionsWithResources), 0) AS InteractionsWithResources,
       ISNULL(SUM(Resources), 0) AS Resources,
       ISNULL(SUM(LabelledResources), 0) AS LabelledResources,
       ISNULL(SUM(XpiaReported), 0) AS XpiaReported,
       ISNULL(SUM(XpiaFlagged), 0) AS XpiaFlagged,
       COUNT_BIG(CASE WHEN InteractionsWithResources > 0 THEN user_id END) AS People,
       COUNT_BIG(CASE WHEN LabelledResources > 0 THEN user_id END) AS LabelledPeople,
       COUNT_BIG(CASE WHEN XpiaReported > 0 THEN user_id END) AS XpiaReportedPeople,
       COUNT_BIG(CASE WHEN XpiaFlagged > 0 THEN user_id END) AS XpiaFlaggedPeople,
       COUNT_BIG(CASE WHEN XpiaReported > XpiaFlagged THEN user_id END) AS XpiaCleanPeople,
       COUNT_BIG(CASE WHEN Interactions > XpiaReported THEN user_id END) AS XpiaUnknownPeople,
       COUNT_BIG(CASE WHEN InteractionsWithResources > XpiaReported THEN user_id END) AS ResourceUnknownPeople,
       COUNT_BIG(CASE WHEN Resources > LabelledResources THEN user_id END) AS UnlabelledPeople,
       COUNT_BIG(CASE WHEN Interactions > InteractionsWithResources THEN user_id END) AS WithoutResourcePeople
FROM person_totals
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
        /// A turn is one person's, so the turns are counted per person and added up: that gives the people behind each
        /// count without a second distinct count. No row at all means no interaction named a model.
        /// </remarks>
        internal const string GovernanceModelsSql = @"
WITH turn_records AS (
    SELECT c.event_id AS counted_event_id, c.user_id, turn_record.event_id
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
SELECT y.Name, y.IsTotal, SUM(y.Interactions) AS Interactions, COUNT_BIG(y.user_id) AS People
FROM (
    SELECT x.Name, x.user_id,
           CAST(GROUPING(x.Name) AS bit) AS IsTotal,
           COUNT_BIG(DISTINCT x.counted_event_id) AS Interactions
    FROM (
        SELECT c.counted_event_id, c.user_id, m.[name] AS Name
        FROM turn_records AS c
        INNER JOIN dbo.copilot_event_ai_models AS em ON em.copilot_chat_id = c.event_id
        INNER JOIN dbo.copilot_ai_models AS m ON m.id = em.model_id
    ) AS x
    GROUP BY GROUPING SETS ((x.Name, x.user_id), (x.user_id))
) AS y
GROUP BY y.Name, y.IsTotal
OPTION (RECOMPILE);";

        /// <summary>
        /// Interactions per AI system plugin, and - on the grand-total row - interactions with any plugin. A
        /// plugin is named by its id ("BingWebSearch"), falling back to its name when the payload had no id.
        /// </summary>
        internal const string GovernancePluginsSql = @"
WITH turn_records AS (
    SELECT c.event_id AS counted_event_id, c.user_id, turn_record.event_id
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
SELECT y.Name, y.IsTotal, SUM(y.Interactions) AS Interactions, COUNT_BIG(y.user_id) AS People
FROM (
    SELECT x.Name, x.user_id,
           CAST(GROUPING(x.Name) AS bit) AS IsTotal,
           COUNT_BIG(DISTINCT x.counted_event_id) AS Interactions
    FROM (
        SELECT c.counted_event_id, c.user_id, COALESCE(p.plugin_id, p.[name]) AS Name
        FROM turn_records AS c
        INNER JOIN dbo.copilot_event_ai_system_plugins AS ep ON ep.copilot_chat_id = c.event_id
        INNER JOIN dbo.copilot_ai_system_plugins AS p ON p.id = ep.ai_system_plugin_id
    ) AS x
    GROUP BY GROUPING SETS ((x.Name, x.user_id), (x.user_id))
) AS y
GROUP BY y.Name, y.IsTotal
OPTION (RECOMPILE);";

        /// <summary>One row of <see cref="GovernanceMessagesSql"/>.</summary>
        private sealed class GovernanceMessagesRow
        {
            public long Interactions { get; set; }
            public long JailbreakReported { get; set; }
            public long JailbreakFlagged { get; set; }
            public long People { get; set; }
            public long JailbreakReportedPeople { get; set; }
            public long JailbreakFlaggedPeople { get; set; }
            public long JailbreakCleanPeople { get; set; }
            public long JailbreakUnknownPeople { get; set; }
        }

        /// <summary>One row of <see cref="GovernanceResourcesSql"/>.</summary>
        private sealed class GovernanceResourcesRow
        {
            public long InteractionsWithResources { get; set; }
            public long Resources { get; set; }
            public long LabelledResources { get; set; }
            public long XpiaReported { get; set; }
            public long XpiaFlagged { get; set; }
            public long People { get; set; }
            public long LabelledPeople { get; set; }
            public long XpiaReportedPeople { get; set; }
            public long XpiaFlaggedPeople { get; set; }
            public long XpiaCleanPeople { get; set; }
            public long XpiaUnknownPeople { get; set; }
            public long ResourceUnknownPeople { get; set; }
            public long UnlabelledPeople { get; set; }
            public long WithoutResourcePeople { get; set; }
        }

        /// <summary>One row of <see cref="GovernanceModelsSql"/> or <see cref="GovernancePluginsSql"/>.</summary>
        private sealed class GovernanceMixQueryRow
        {
            public string Name { get; set; }
            public bool IsTotal { get; set; }
            public long Interactions { get; set; }
            public long People { get; set; }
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
                var anyModel = models.SingleOrDefault(r => r.IsTotal);
                var anyPlugin = plugins.SingleOrDefault(r => r.IsTotal);

                return new DlpGovernanceSummary
                {
                    FromUtc = fromUtc,
                    ToUtc = toUtc,
                    Interactions = messages.Interactions,
                    People = messages.People,
                    Jailbreak = new DlpGovernanceRate
                    {
                        FlaggedInteractions = messages.JailbreakFlagged,
                        ReportedInteractions = messages.JailbreakReported,
                        FlaggedPeople = messages.JailbreakFlaggedPeople,
                        ReportedPeople = messages.JailbreakReportedPeople,
                        CleanPeople = messages.JailbreakCleanPeople,
                        UnknownPeople = messages.JailbreakUnknownPeople,
                    },
                    Xpia = new DlpGovernanceRate
                    {
                        FlaggedInteractions = resources.XpiaFlagged,
                        ReportedInteractions = resources.XpiaReported,
                        FlaggedPeople = resources.XpiaFlaggedPeople,
                        ReportedPeople = resources.XpiaReportedPeople,
                        CleanPeople = resources.XpiaCleanPeople,
                        UnknownPeople = resources.XpiaUnknownPeople,
                        ResourceUnknownPeople = resources.ResourceUnknownPeople,
                    },
                    SensitivityLabels = new DlpGovernanceLabelShare
                    {
                        LabelledResources = resources.LabelledResources,
                        Resources = resources.Resources,
                        InteractionsWithResources = resources.InteractionsWithResources,
                        LabelledPeople = resources.LabelledPeople,
                        UnlabelledPeople = resources.UnlabelledPeople,
                        WithoutResourcePeople = resources.WithoutResourcePeople,
                        People = resources.People,
                    },
                    InteractionsWithModel = anyModel?.Interactions ?? 0,
                    PeopleWithModel = anyModel?.People ?? 0,
                    Models = DlpGovernanceMaths.Mix(MixRows(models), messages.Interactions),
                    InteractionsWithPlugin = anyPlugin?.Interactions ?? 0,
                    PeopleWithPlugin = anyPlugin?.People ?? 0,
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
