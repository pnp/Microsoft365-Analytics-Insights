using Common.Entities;
using Common.Entities.AgentCosts;
using Common.Entities.Config;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Web.AnalyticsWeb.Models.UserFilters;
using Web.AnalyticsWeb.Security;

namespace Web.AnalyticsWeb.Controllers
{
    /// <summary>
    /// Powers the "Agent costs" tab - what Microsoft actually charged for Copilot Studio agents, and what
    /// agent workloads cost in Azure.
    ///
    /// <para>Written for an M365 admin who has been asked "why has our Copilot bill gone up?". The answer
    /// they need is not a single number but a path: which agent, on which day, doing what - so the API
    /// exposes the full billing tuple (agent x environment x harness x feature)     rather than a fixed set of pre-canned charts.</para>
    ///
    /// <para><b>Per-user attribution is available for Copilot Studio only, and comes from Microsoft.</b>
    /// The per-user entitlement routes Microsoft added in July 2026 report a user's billed credits directly;
    /// nothing here is apportioned or inferred. <b>Azure spend has no per-user view and cannot have one</b> -
    /// Azure billing is resource-scoped and no Cost Management surface, including the full cost-details
    /// export, carries a user identity.</para>
    ///
    /// <para><b>A reader without See PII is held to the privacy floor (#844)</b> on every Copilot Studio figure: the
    /// summary, trend, breakdowns, billed lines and pickers add up only the slices Microsoft reports five or more people
    /// on (<see cref="ForReader"/>). An agent or a developer's own environment that one to four people use is one row
    /// without a name or figures, and narrowing to it gets its figures withheld - never shown as zero.</para>
    /// </summary>
    [Authorize]
    [Route("api/AgentCosts")]
    [ApiReplyExceptionFilter]
    public class AgentCostsAPIController  : ControllerBase
    {
        /// <summary>Default window. A month is the unit Microsoft bills in, so it is the natural default.</summary>
        private const int DefaultDays = 30;

        /// <summary>
        /// Widest window the page will load. The Power Platform licensing API only retains around 180 days,
        /// so a longer request could not be answered completely anyway.
        /// </summary>
        private const int MaxDays = 180;

        private readonly IAgentCostReportStore _store;
        private readonly Func<ImportTaskSettings> _importSettings;
        private readonly ReportScopeResolver _scopes;

        public AgentCostsAPIController()
            : this(new SqlAgentCostReportStore(), () => new AppConfig().ImportJobSettings, ReportScopeResolver.Default)
        {
        }

        /// <summary>For tests: no global filter unless <paramref name="scopes"/> supplies one.</summary>
        internal AgentCostsAPIController(
            IAgentCostReportStore store, Func<ImportTaskSettings> importSettings, ReportScopeResolver scopes = null)
        {
            _store = store;
            _importSettings = importSettings;
            _scopes = scopes ?? new ReportScopeResolver(GlobalFilterProviders.None, CachedUserDirectorySource.Default);
        }

        /// <summary>
        /// Whether the imports are on, when they last ran, and what to do about it if they are not working.
        /// The page calls this first so it can explain an empty report instead of just showing zeroes.
        /// </summary>
        [HttpGet, Route("availability")]
        public async Task<IActionResult> Availability()
        {
            var settings = _importSettings();
            var result = await _store.GetAvailabilityAsync(settings.CopilotStudioCredits, settings.AzureCostManagement);
            return Ok(result);
        }

        [HttpGet, Route("summary")]
        public Task<IActionResult> Summary(string from = null, string to = null, string agentId = null,
            string environmentId = null, string harness = null, string feature = null,
            string search = null)
            => Execute(async () =>
            {
                var query = ForReader(BuildQuery(from, to, agentId, environmentId, harness, feature, search));
                return Ok(await _store.GetSummaryAsync(query));
            });

        [HttpGet, Route("trend")]
        public Task<IActionResult> Trend(string from = null, string to = null, string agentId = null,
            string environmentId = null, string harness = null, string feature = null,
            string search = null)
            => Execute(async () =>
            {
                var query = ForReader(BuildQuery(from, to, agentId, environmentId, harness, feature, search));
                return Ok(await _store.GetDailyTrendAsync(query));
            });

        /// <summary>
        /// Credits grouped by one billing dimension. The dimension is validated against a closed list rather
        /// than passed through, because it selects a grouping expression.
        /// </summary>
        [HttpGet, Route("breakdown")]
        public Task<IActionResult> Breakdown(string dimension, string from = null, string to = null,
            string agentId = null, string environmentId = null, string harness = null, string feature = null,
            string search = null, int top = 20)
            => Execute(async () =>
            {
                if (!AgentCostDimensions.IsValid(dimension))
                {
                    return StatusCode((int)HttpStatusCode.BadRequest, new
                    {
                        message = $"'{dimension}' is not something these figures can be broken down by.",
                        supported = AgentCostDimensions.All,
                    });
                }

                var query = ForReader(BuildQuery(from, to, agentId, environmentId, harness, feature, search));
                return Ok(await _store.GetBreakdownAsync(query, dimension, top));
            });

        /// <summary>The full billing tuple, paged. The deepest view the source data supports.</summary>
        [HttpGet, Route("detail")]
        public Task<IActionResult> Detail(string from = null, string to = null, string agentId = null,
            string environmentId = null, string harness = null, string feature = null,
            string search = null,
            int page = 1, int pageSize = 50, string sort = "credits", string direction = "desc")
            => Execute(async () =>
            {
                var query = ForReader(BuildQuery(from, to, agentId, environmentId, harness, feature, search));
                query.Page = page;
                query.PageSize = pageSize;
                query.Sort = sort;
                query.Direction = direction;
                return Ok(await _store.GetDetailAsync(query));
            });

        [HttpGet, Route("azure")]
        public Task<IActionResult> Azure(string dimension = AzureCostDimensions.Meter, string from = null,
            string to = null, int top = 20)
            => Execute(async () =>
            {
                if (!AzureCostDimensions.IsValid(dimension))
                {
                    return StatusCode((int)HttpStatusCode.BadRequest, new
                    {
                        message = $"'{dimension}' is not something Azure costs can be broken down by.",
                        supported = AzureCostDimensions.All,
                    });
                }

                var query = BuildQuery(from, to, null, null, null, null, null);
                return Ok(await _store.GetAzureBreakdownAsync(query, dimension, top));
            });

        /// <summary>Filter values that actually occur in the window, so a picker never offers a dead end.</summary>
        [HttpGet, Route("filters")]
        public Task<IActionResult> Filters(string from = null, string to = null)
            => Execute(async () =>
            {
                var query = ForReader(BuildQuery(from, to, null, null, null, null, null));
                return Ok(await _store.GetFilterOptionsAsync(query));
            });

        /// <summary>
        /// The biggest per-user credit consumers in the window. Needs the portal's See PII permission (#661):
        /// every row is a named person.
        /// </summary>
        /// <remarks>
        /// Only Copilot Studio has this. Azure spend is resource-scoped and carries no user identity on any
        /// Cost Management surface, so there is no equivalent endpoint for it and there cannot be one.
        /// </remarks>
        [HttpGet, Route("users")]
        [RequirePortalPermission(PortalPermission.SeePii)]
        public Task<IActionResult> Users(string from = null, string to = null, string environmentId = null, int top = 20)
            => Execute(async () =>
            {
                var query = BuildQuery(from, to, null, environmentId, null, null, null);

                // The one per-person figure on this page, so the one the administrator's global filter narrows.
                var scope = await _scopes.ResolveAsync(Request, User, null, CancellationToken.None);
                if (scope.IsRestricted) query.PeopleScope = scope.Includes;

                return Ok(await _store.GetTopUsersAsync(query, top));
            });

        /// <summary>
        /// The privacy floor (#844), for a reader without See PII: only the slices Microsoft reports at least
        /// <see cref="ReportScopeResolver.MinimumPeopleWithoutSeePii"/> people on count towards any credit figure, picker
        /// value or billed line (<see cref="AgentCostQuery.MinPeoplePerSlice"/>). The narrowing parameters stay open to that
        /// reader because of it: an agent, environment, harness, feature or search whose slices are all smaller has no
        /// figures to give, so narrowing to it gets them withheld. A reader with See PII is answered from every slice.
        /// </summary>
        internal AgentCostQuery ForReader(AgentCostQuery query)
        {
            if (!PortalAccess.Evaluate(Request, User).SeePii)
            {
                query.MinPeoplePerSlice = ReportScopeResolver.MinimumPeopleWithoutSeePii;
            }
            return query;
        }

        /// <summary>
        /// Parses the window and filters. Dates are read as UTC dates: the underlying data has a daily grain
        /// stamped in UTC, so interpreting a query-string date in the server's local zone would shift the
        /// whole report by a day for anyone not on UTC.
        /// </summary>
        private static AgentCostQuery BuildQuery(string from, string to, string agentId, string environmentId,
            string harness, string feature, string search)
        {
            var today = DateTime.UtcNow.Date;

            // An unparseable date is rejected rather than treated as absent. Silently substituting the
            // default window would answer a request for a period the caller never asked for, with
            // perfectly plausible-looking figures - the worst kind of wrong answer for a cost report.
            var toDate = ParseDate(to, nameof(to)) ?? today;
            var fromDate = ParseDate(from, nameof(from)) ?? toDate.AddDays(-(DefaultDays - 1));

            if (fromDate > toDate)
            {
                var swap = fromDate;
                fromDate = toDate;
                toDate = swap;
            }

            // Clamped rather than rejected: a too-wide window is a reasonable thing for someone to ask for,
            // and silently answering the widest supported window beats an error page. Both ends are inclusive
            // dates, so the window spans (to - from) + 1 of them: 2026-01-01 to 2026-06-30 is 181 dates, not 180.
            if ((toDate - fromDate).TotalDays + 1 > MaxDays)
            {
                fromDate = toDate.AddDays(-(MaxDays - 1));
            }

            return new AgentCostQuery
            {
                FromUtc = fromDate,
                ToUtc = toDate,
                AgentId = Trimmed(agentId),
                EnvironmentId = Trimmed(environmentId),
                Harness = Trimmed(harness),
                FeatureName = Trimmed(feature),
                Search = Trimmed(search),
            };
        }

        private static string Trimmed(string value)
            => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>
        /// Parses a query-string date, or returns null when the parameter was not supplied at all.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// Thrown when a value WAS supplied but could not be parsed. Absent and invalid must not be
        /// conflated: treating a typo as "use the default period" answers a different question than the one
        /// asked, and the caller has no way to tell.
        /// </exception>
        private static DateTime? ParseDate(string value, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;

            if (!DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                    out var parsed))
            {
                throw new ArgumentException(
                    $"'{value}' is not a date this report understands. Use the form yyyy-MM-dd, for example 2026-09-01.",
                    parameterName);
            }

            return parsed.Date;
        }

        /// <summary>
        /// Runs a handler, turning an unexpected failure into a message an admin can act on rather than a
        /// blank 500. The report is read-only, so there is nothing to roll back.
        /// </summary>
        private async Task<IActionResult> Execute(Func<Task<IActionResult>> handler)
        {
            try
            {
                return await handler();
            }
            catch (ApiReplyException)
            {
                // A deliberate response - the global filter could not be evaluated, so the report is refused.
                throw;
            }
            catch (AzureCostScopeConflictException)
            {
                return StatusCode((int)HttpStatusCode.Conflict, new
                {
                    code = "azureCostScopesOverlap",
                    message = "Azure costs are withheld because billing scopes may overlap. An administrator must review AzureCostScopes "
                        + "and the stored billing history. No stored billing data has been deleted. Copilot Studio figures are unaffected.",
                });
            }
            catch (ArgumentException ex)
            {
                return StatusCode((int)HttpStatusCode.BadRequest, new { message = ex.Message });
            }
            catch (Exception ex)
            {
                // The exception goes to Application Insights, not to the browser: its message can name the SQL
                // server, a table or a query, and the reply is the same for every signed-in reader.
                WebExceptionTelemetry.Report(ex, "AgentCosts");
                return StatusCode((int)HttpStatusCode.InternalServerError, new
                {
                    code = "agentCostsLoadFailed",
                    message = "The agent cost figures could not be loaded. If this keeps happening, check the "
                        + "database is reachable and that the agent cost imports have run at least once.",
                });
            }
        }
    }
}