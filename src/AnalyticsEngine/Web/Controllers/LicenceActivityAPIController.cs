using Common.Entities.Config;
using Common.Entities.LicenceActivity;
using Common.Entities.Localisation;
using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Http;
using Web.AnalyticsWeb.Models.LicenceActivity;
using Web.AnalyticsWeb.Models.UserDiagnostics;
using Web.AnalyticsWeb.Models.UserFilters;
using Web.AnalyticsWeb.Security;

namespace Web.AnalyticsWeb.Controllers
{
    /// <summary>
    /// The Licence activity report. The overview and its totals-only workbook are for every signed-in
    /// reader; the people holding a licence, and a workbook that includes them, need the portal's See PII
    /// permission (#661).
    /// </summary>
    /// <remarks>
    /// A reader without See PII cannot single anybody out (#680): narrowing the overview to a department or a
    /// country is refused, as every reader-chosen narrowing is on Activity analysis, and their overview - on screen
    /// and in the workbook - shows no figure about fewer than <see cref="ReportScopeResolver.MinimumPeopleWithoutSeePii"/>
    /// people (see <see cref="LicenceActivityQuery.MinimumGroupSize"/>). Their overview is built and cached
    /// separately from a See PII reader's, so neither is ever served the other's.
    /// </remarks>
    [Authorize]
    [RoutePrefix("api/LicenceActivity")]
    public sealed class LicenceActivityAPIController : ApiController
    {
        private static readonly LicenceActivitySnapshotCache<LicenceActivityOverview> OverviewCache =
            new LicenceActivitySnapshotCache<LicenceActivityOverview>(16, TimeSpan.FromMinutes(5));
        private static readonly LicenceActivitySnapshotCache<LicenceActivityUsers> UsersCache =
            new LicenceActivitySnapshotCache<LicenceActivityUsers>(32, TimeSpan.FromMinutes(2));
        private static readonly LicenceActivitySnapshotCache<LicenceActivityView> ViewCache =
            new LicenceActivitySnapshotCache<LicenceActivityView>(48, TimeSpan.FromMinutes(5), new SemaphoreSlim(4, 4));
        private static readonly LicenceActivityReadModelCache ReadModelCache = new LicenceActivityReadModelCache();

        private readonly Func<LicenceActivityRequestContext> _context;
        private readonly LicenceActivitySnapshotCache<LicenceActivityOverview> _overviews;
        private readonly LicenceActivitySnapshotCache<LicenceActivityUsers> _users;
        private readonly LicenceActivitySnapshotCache<LicenceActivityView> _views;
        private readonly ReportScopeResolver _scopes;
        private readonly LicenceDataGenerationSource _licenceGeneration;

        public LicenceActivityAPIController() : this(CreateContext, OverviewCache, UsersCache, ReportScopeResolver.Default, LicenceDataGenerationSource.Production) { }

        /// <summary>For tests: no global filter unless <paramref name="scopes"/> supplies one.</summary>
        internal LicenceActivityAPIController(
            Func<LicenceActivityRequestContext> context,
            LicenceActivitySnapshotCache<LicenceActivityOverview> overviews,
            LicenceActivitySnapshotCache<LicenceActivityUsers> users,
            ReportScopeResolver scopes = null,
            LicenceDataGenerationSource licenceGeneration = null,
            LicenceActivitySnapshotCache<LicenceActivityView> views = null)
        {
            _context = context;
            _overviews = overviews;
            _users = users;
            _views = views ?? ViewCache;
            _scopes = scopes ?? new ReportScopeResolver(GlobalFilterProviders.None, CachedUserDirectorySource.Default);
            _licenceGeneration = licenceGeneration ?? LicenceDataGenerationSource.None;
        }

        [HttpGet, Route("availability")]
        public IHttpActionResult Availability()
        {
            var sources = _context().Sources;
            var result = new LicenceActivityAvailability { Available = sources.UserMetadata };
            if (!sources.UserMetadata)
                result.Messages.Add("This report needs the user details import turned on, so that licences can be matched to the people who hold them. Ask whoever installed the product to tick \"User Entra ID extended metadata\" in the installer. The tab stays visible in the meantime.");
            result.Messages.Add("People are identified by their sign-in address. Staff names are not collected, so search and the user lists show the sign-in address instead. Department and country come from your directory.");
            return Reply(HttpStatusCode.OK, result);
        }

        [HttpGet, Route("overview")]
        public Task<IHttpActionResult> Overview(
            string from = null, string to = null, int? departmentId = null, int? countryId = null,
            CancellationToken cancellationToken = default(CancellationToken)) =>
            ExecuteAsync(async () =>
            {
                // Narrowing by department or country is See PII's, as every narrowing the reader chooses is on
                // Activity analysis: two overviews that differ by one condition differ by the people it excludes,
                // so a department and country can leave exactly one person - whose licences and activity the
                // figures then are. Refused before anything is read.
                if ((departmentId.HasValue || countryId.HasValue) && !PortalAccess.Evaluate(Request, User).SeePii)
                    return ResponseMessage(PortalPermissionDenied.Response(Request, PortalPermission.SeePii));

                var context = _context();
                var query = LicenceActivityQuery.Create(from, to, context.Sources.NowUtc, departmentId, countryId)
                    .WithMinimumGroupSize(MinimumGroupSizeFor());
                if (!context.Sources.UserMetadata) return MissingMetadata();

                // The administrator's global filter narrows every figure - and is part of the cache key, so
                // two readers it treats differently never share an overview. Keyed on the hash of the people it
                // admits, not on when the directory was read, so a re-read that changes nobody keeps the figures.
                var scope = await _scopes.ResolveAsync(Request, User, null, cancellationToken).ConfigureAwait(false);
                if (scope.IsRestricted) query = query.WithPeopleScope(scope.Includes, scope.Sql.Key);

                // A licence change recorded since (a one-person refresh, or the import) moves this on, so figures read
                // before it are not served after it.
                var licenceGeneration = await _licenceGeneration.GetAsync().ConfigureAwait(false);
                var task = _overviews.GetAsync(context.Scope, query.CacheKey() + LicenceDataGenerationSource.KeySuffix(licenceGeneration), async (diagnostics, lifetime) =>
                {
                    var result = await context.Store.LoadOverviewAsync(query, context.Sources, diagnostics, lifetime).ConfigureAwait(false);
                    result.Query = query;
                    result.Messages.Add(LicenceActivityRules.AssignmentCaveat);
                    result.Messages.Add(LicenceActivityRules.InterpretationCaveat);
                    result.Messages.Add(LicenceActivityRules.Method);
                    return result;
                }, isCurrent: snapshot => !(context.Store is ILicenceActivitySnapshotValidator validator)
                    || validator.IsCurrent(snapshot, context.Sources));
                return Reply(HttpStatusCode.OK,
                    await LicenceActivitySnapshotCache<LicenceActivityOverview>.WaitForCallerAsync(task, cancellationToken));
            });

        [HttpGet, Route("users")]
        [RequirePortalPermission(PortalPermission.SeePii)]
        public Task<IHttpActionResult> Users(
            string overviewId, int? licenceTypeId = null, string workload = "teams", int top = 10, string search = null,
            string sort = "upn", string direction = "asc", int page = 1, int pageSize = 50,
            CancellationToken cancellationToken = default(CancellationToken)) =>
            ExecuteAsync(async () =>
            {
                var context = _context();
                if (!context.Sources.UserMetadata) return MissingMetadata();
                var overview = FindOverview(context, overviewId);
                await RequireSamePeopleScopeAsync(overview, cancellationToken).ConfigureAwait(false);
                // No licence = everyone holding any licence (the champions across the whole licensed population).
                if (licenceTypeId.HasValue && !overview.Licences.Any(sku => sku.LicenceTypeId == licenceTypeId.Value))
                    return Reply(HttpStatusCode.NotFound, Error("licenceNotOnScreen", "That licence is not part of the figures currently on screen. Refresh the report and try again."));
                var query = overview.Query.ForUsers(licenceTypeId, workload, search, sort, direction, top, page, pageSize, context.Sources.NowUtc);
                var task = _users.GetAsync(context.Scope, overviewId + "\n" + query.CacheKey(), async (diagnostics, lifetime) =>
                {
                    var result = await context.Store.LoadUsersAsync(overview, query, context.Sources, diagnostics, lifetime).ConfigureAwait(false);
                    result.OverviewId = overviewId;
                    result.Query = query;
                    return result;
                }, overview.ExpiresUtc);
                return Reply(HttpStatusCode.OK,
                    await LicenceActivitySnapshotCache<LicenceActivityUsers>.WaitForCallerAsync(task, cancellationToken));
            });

        [HttpGet, Route("view")]
        public Task<IHttpActionResult> View(
            string overviewId, int? licenceTypeId = null, int? compareWithId = null, string search = null,
            bool hideUnassigned = true, string sort = "people", string direction = "desc", string language = null,
            CancellationToken cancellationToken = default(CancellationToken)) =>
            ExecuteAsync(async () =>
            {
                var context = _context();
                if (!context.Sources.UserMetadata) return MissingMetadata();
                var overview = FindOverview(context, overviewId);
                await RequireSamePeopleScopeAsync(overview, cancellationToken).ConfigureAwait(false);
                var lang = PortalLanguages.Parse(language);
                var view = LicenceActivityView.Project(overview, licenceTypeId, compareWithId, search, hideUnassigned, sort, direction, lang);
                var task = _views.GetAsync(context.Scope, view.CacheKey(), (_, __) => Task.FromResult(view), overview.ExpiresUtc);
                return Reply(HttpStatusCode.OK,
                    await LicenceActivitySnapshotCache<LicenceActivityView>.WaitForCallerAsync(task, cancellationToken));
            });

        [HttpGet, Route("export")]
        public Task<IHttpActionResult> Export(
            string overviewId, string usersId = null, string viewId = null, string tab = "licences", string language = null,
            CancellationToken cancellationToken = default(CancellationToken)) =>
            ExecuteAsync(async () =>
            {
                if ((usersId != null || tab == "people") && !PortalAccess.Evaluate(Request, User).SeePii)
                    return ResponseMessage(PortalPermissionDenied.Response(Request, PortalPermission.SeePii));
                if (!LicenceActivityWorkbook.TryParseTab(tab, out var selectedTab)
                    || (usersId != null && selectedTab != LicenceActivityTab.People)
                    || (viewId != null && selectedTab != LicenceActivityTab.Licences))
                    return InvalidRequest();

                var context = _context();
                if (!context.Sources.UserMetadata) return MissingMetadata();
                var overview = FindOverview(context, overviewId);
                var scope = await RequireSamePeopleScopeAsync(overview, cancellationToken).ConfigureAwait(false);
                if (overview.Suppressed && (selectedTab != LicenceActivityTab.Licences || viewId != null))
                    return InvalidRequest();
                var lang = PortalLanguages.Parse(language);
                var view = selectedTab == LicenceActivityTab.Licences && !overview.Suppressed
                    ? _views.Find(context.Scope, viewId) : null;
                var users = selectedTab == LicenceActivityTab.People ? _users.Find(context.Scope, usersId) : null;
                if (view != null && (view.OverviewId != overviewId || view.Language != lang))
                    throw new LicenceActivityExpiredException();
                if (users != null && users.OverviewId != overviewId)
                    return Reply(HttpStatusCode.Conflict, Error("summaryUsersMismatch", "The summary and the user list are no longer from the same set of figures. Refresh the report before exporting."));

                cancellationToken.ThrowIfCancellationRequested();
                var response = Request.CreateResponse(HttpStatusCode.OK);
                response.Content = new ByteArrayContent(LicenceActivityWorkbook.Build(
                    overview, selectedTab, lang, view, users, scope.GlobalEcho, scope.Global?.Bypassed == true));
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
                response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                {
                    FileName = "licence-activity-" + overview.GeneratedUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".xlsx"
                };
                response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, Private = true };
                return (IHttpActionResult)ResponseMessage(response);
            });

        private LicenceActivityOverview FindOverview(LicenceActivityRequestContext context, string overviewId)
        {
            var overview = _overviews.Find(context.Scope, overviewId);
            if (context.Store is ILicenceActivitySnapshotValidator validator && !validator.IsCurrent(overview, context.Sources))
                throw new LicenceActivityExpiredException();
            return overview;
        }

        /// <summary>
        /// Refuses figures held for a different people scope from the one that applies to this request now -
        /// prepared for a reader the global filter treats differently, or before the filter or the directory
        /// changed who it admits - and figures that show groups this reader may not see: prepared for a reader with
        /// See PII, or before the permission was withdrawn. Answered as expired figures, which the page already
        /// handles by refreshing the report. Returns the scope that applies now.
        /// </summary>
        private async Task<ReportScope> RequireSamePeopleScopeAsync(LicenceActivityOverview overview, CancellationToken cancellationToken)
        {
            var scope = await _scopes.ResolveAsync(Request, User, null, cancellationToken).ConfigureAwait(false);
            var current = scope.IsRestricted ? scope.Sql.Key : null;
            if (!string.Equals(overview?.Query?.PeopleScopeKey, current, StringComparison.Ordinal))
                throw new LicenceActivityExpiredException();
            if (overview.Query.MinimumGroupSize != MinimumGroupSizeFor())
                throw new LicenceActivityExpiredException();
            return scope;
        }

        /// <summary>
        /// The fewest people a figure may describe for this reader: <see cref="ReportScopeResolver.MinimumPeopleWithoutSeePii"/>
        /// without See PII, and no minimum with it.
        /// </summary>
        private int? MinimumGroupSizeFor() =>
            PortalAccess.Evaluate(Request, User).SeePii ? (int?)null : ReportScopeResolver.MinimumPeopleWithoutSeePii;

        private async Task<IHttpActionResult> ExecuteAsync(Func<Task<IHttpActionResult>> action)
        {
            if (!ModelState.IsValid) return InvalidRequest();
            try { return await action(); }
            catch (ArgumentException ex)
            {
                var code = ValidationErrorCode(ex.Message);
                return code == null ? InvalidRequest() : Reply(HttpStatusCode.BadRequest, Error(code, ex.Message));
            }
            catch (LicenceActivityExpiredException)
            {
                return Reply(HttpStatusCode.Gone, Error("figuresExpiredForAction", "These figures are no longer being held. Refresh the report to bring back an up-to-date set before continuing or exporting."));
            }
            catch (LicenceActivityReadModelExpiredException)
            {
                return Reply(HttpStatusCode.Gone, Error("figuresExpired", "These figures are no longer being held. Refresh the report to bring back an up-to-date set."));
            }
            catch (LicenceActivityReadModelBusyException)
            {
                return Reply(HttpStatusCode.ServiceUnavailable, Error("anotherReportPreparing", "Another licence report is being prepared right now. Try again in a few seconds."), true);
            }
            catch (LicenceActivityBusyException)
            {
                return Reply(HttpStatusCode.ServiceUnavailable, Error("licenceReportingBusy", "Licence reporting is busy. Try again in a few seconds."), true);
            }
            catch (LicenceActivityFailedException ex)
            {
                return Reply(HttpStatusCode.ServiceUnavailable, new { code = "loadFailed", message = ex.Message, reference = ex.RunId }, true);
            }
        }

        private IHttpActionResult InvalidRequest() =>
            Reply(HttpStatusCode.BadRequest, Error("invalidRequest", "That request wasn't valid. Check the selected dates and filters."));

        private IHttpActionResult MissingMetadata() =>
            Reply(HttpStatusCode.PreconditionFailed, Error("userDetailsImportOff", "This report needs the user details import turned on, so that licences can be matched to the people who hold them."));

        private static object Error(string code, string message) => new { code, message };

        private static string ValidationErrorCode(string message)
        {
            switch (message)
            {
                case "Supply both from and to dates in YYYY-MM-DD format.": return "supplyBothDates";
                case "Choose 7 to 180 inclusive UTC dates, ending before today. Custom ranges are never rounded.": return "dateRange";
                case "The earliest supported date is 1753-01-01.": return "earliestDate";
                case "Licence IDs must be positive; demographic IDs must be zero (unknown) or positive.": return "invalidIds";
                case "Choose teams, outlook, onedrive, sharepoint or copilot.": return "invalidWorkload";
                case "Choose a supported sort and asc or desc direction.": return "invalidSort";
                case "Top and pageSize must be 1 to 100; page must be 1 to 10000.": return "invalidPaging";
                case "Search must contain at most 100 characters and no control characters.": return "invalidSearch";
                case "Dates must use YYYY-MM-DD format.": return "dateFormat";
                default: return null;
            }
        }

        private IHttpActionResult Reply(HttpStatusCode status, object body, bool retry = false)
        {
            var response = Request.CreateResponse(status, body);
            response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, Private = true };
            if (retry) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
            return ResponseMessage(response);
        }

        private static LicenceActivityRequestContext CreateContext()
        {
            var config = new AppConfig();
            var settings = config.ImportJobSettings ?? new Common.Entities.ImportTaskSettings();
            var sources = new LicenceActivitySources
            {
                UserMetadata = settings.GraphUsersMetadata, UsageReports = settings.GraphUsageReports,
                CopilotUsageReports = settings.GraphCopilotUsageReports, CopilotAudit = settings.Copilot,
                CopilotInteractions = settings.CopilotInteractionHistory,
                // A match-everything filter ('*') narrows nothing, so it is not a group filter.
                UsageReportsGroupFiltered = new Common.Entities.Config.UserGroupsFilterModel(config.UserGroupsFilter).IsNarrowing,
                NowUtc = DateTime.UtcNow
            };
            string scope;
            using (var sha = SHA256.Create())
                scope = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(
                    config.TenantGUID + "\n" + config.ConnectionStrings.DatabaseConnectionString + "\n" + sources.CacheKey)));
            return new LicenceActivityRequestContext(scope, sources,
                new CachedLicenceActivityStore(
                    new SqlLicenceActivityStore(config.ConnectionStrings.DatabaseConnectionString), ReadModelCache, scope));
        }
    }

    internal sealed class LicenceActivityRequestContext
    {
        internal LicenceActivityRequestContext(string scope, LicenceActivitySources sources, ILicenceActivityStore store)
        {
            Scope = scope; Sources = sources; Store = store;
        }
        internal string Scope { get; }
        internal LicenceActivitySources Sources { get; }
        internal ILicenceActivityStore Store { get; }
    }
}
