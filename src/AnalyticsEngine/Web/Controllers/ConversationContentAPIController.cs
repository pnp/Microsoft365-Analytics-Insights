using Common.Entities.Config;
using Common.Entities.ConversationContent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Web.AnalyticsWeb.Models.ConversationContent;
using Web.AnalyticsWeb.Models.UserFilters;
using Web.AnalyticsWeb.Security;

namespace Web.AnalyticsWeb.Controllers
{
    /// <summary>
    /// The text of Copilot conversations - full prompts, responses and response summaries - for holders of the
    /// <c>Portal.ConversationContent</c> app role, read only through the governed <c>conversation_content</c> procedures,
    /// which write the access audit before they read. Milestone 27.
    /// </summary>
    /// <remarks>
    /// <para><b>Who sees what.</b> The text needs the Conversation content permission and names - user principal names,
    /// and choosing a person by one - also need See PII: without it, people are labelled pseudonymously
    /// (<see cref="ConversationPseudonyms"/>). Both come from <see cref="PortalAccess.Evaluate"/>, so switching role
    /// checks off (<c>EnforcePortalRoles=false</c>) gives every signed-in user the text and the names.</para>
    /// <para><b>Nothing leaks into logs.</b> The read is a POST, so the reason, the case reference and the person chosen
    /// travel in the body and never in a URL a request log records. Every answer is <c>no-store</c>, and a failure is
    /// logged as a fixed classification (<see cref="ConversationContentStore.Classify"/>), never an exception message,
    /// which for a SQL error can echo a parameter.</para>
    /// <para><b>No activity versus nothing kept.</b> A read with no rows says "no activity" only when full capture covered
    /// the whole period with no gap in the captured text recorded for it and nothing expired or still to import
    /// (<see cref="ConversationContentCoverage"/>); otherwise it says why content cannot speak for the period. A gap in
    /// the response summaries marks only the summaries as incomplete.</para>
    /// <para><b>net10:</b> the ASP.NET Core port of the Web API 2 controller on <c>main</c> (stable build 1867), with the
    /// same routes, refusals and replies. <see cref="Reply"/> writes its JSON through the host's Newtonsoft formatter
    /// (<c>AddWebApiCompatibleJson</c>) and sets the headers on the response, where Web API 2 built an
    /// <c>HttpResponseMessage</c>. The permission refusals - <see cref="RequirePortalPermissionAttribute"/>'s and the
    /// read's See PII check - stay <see cref="PortalPermissionDenied.Result"/>'s, with its own headers, and the global
    /// <see cref="SameOriginStateChangeFilter"/> still refuses a cross-site read with a bare 403 before the action runs.
    /// <c>ConversationContentCoreContractTests</c> pins all three on this host's wire.</para>
    /// </remarks>
    [Authorize]
    [Route("api/ConversationContent")]
    [ApiReplyExceptionFilter]
    public sealed class ConversationContentAPIController : ControllerBase
    {
        /// <summary>Rows per page. A page can end between a prompt and its response.</summary>
        internal const int PageSize = 100;

        /// <summary>Longest period one read covers, in days, counting both the first and the last day.</summary>
        internal const int MaximumDays = 92;

        internal const int MaximumCaseReference = 100;

        private readonly Func<IConversationContentSource> _source;
        private readonly Func<DateTime> _utcNow;
        private readonly Action<Exception, string> _report;

        public ConversationContentAPIController() : this(CreateSource) { }

        /// <summary>For tests.</summary>
        internal ConversationContentAPIController(Func<IConversationContentSource> source, Func<DateTime> utcNow = null,
            Action<Exception, string> report = null)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _report = report ?? WebExceptionTelemetry.Report;
        }

        /// <summary>
        /// Whether content is kept and since when, and how far it covers a period. Open to every signed-in user, so the
        /// portal can tell one without the role that they lack it: they get <c>{"entitled":false}</c> and nothing else.
        /// </summary>
        // GET: api/ConversationContent/status?from=yyyy-MM-dd&to=yyyy-MM-dd
        [HttpGet, Route("status")]
        public Task<IActionResult> Status(string from = null, string to = null, CancellationToken cancellationToken = default(CancellationToken)) =>
            ExecuteAsync("status", async () =>
            {
                if (!PortalAccess.Evaluate(Request, User).ConversationContent)
                {
                    return Reply(HttpStatusCode.OK, ConversationStatusModel.NotEntitled());
                }

                DateTime? fromUtc = null, toUtc = null;
                if (from != null || to != null)
                {
                    if (!TryParseRange(from, to, out var first, out var end))
                    {
                        return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.RangeInvalidCode, ConversationContentErrors.RangeInvalidMessage);
                    }
                    fromUtc = first;
                    toUtc = end;
                }

                var status = await ReadStatusAsync(fromUtc, toUtc, cancellationToken);
                var model = new ConversationStatusModel
                {
                    Entitled = true,
                    NamesVisible = NamesVisible(),
                    Installed = status.Installed,
                    Ready = status.Installed && status.CallerIsService,
                };
                if (status.Installed && status.CallerIsService) model.Policy = ConversationPolicyModel.From(status);
                if (fromUtc.HasValue) model.Coverage = ConversationContentCoverage.Evaluate(status, fromUtc.Value, toUtc.Value, _utcNow());
                return Reply(HttpStatusCode.OK, model);
            });

        /// <summary>
        /// One page of conversation content for a period, optionally for one person. Every call - every page - writes an
        /// access-audit row first, recording the signed-in user, the reason, the case reference and the scope.
        /// </summary>
        // POST: api/ConversationContent/read
        [HttpPost, Route("read")]
        [RequirePortalPermission(PortalPermission.ConversationContent)]
        public Task<IActionResult> Read([FromBody] ConversationReadBody body, CancellationToken cancellationToken = default(CancellationToken)) =>
            ExecuteAsync("read", async () =>
            {
                if (body == null)
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.RequestInvalidCode, ConversationContentErrors.RequestInvalidMessage);
                }

                if (string.IsNullOrWhiteSpace(body.Reason) || !ConversationReadReasons.ByName.TryGetValue(body.Reason.Trim(), out var reason))
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.ReasonRequiredCode, ConversationContentErrors.ReasonRequiredMessage);
                }

                var caseReference = string.IsNullOrWhiteSpace(body.CaseReference) ? null : body.CaseReference.Trim();
                if (caseReference != null && caseReference.Length > MaximumCaseReference)
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.CaseReferenceTooLongCode, ConversationContentErrors.CaseReferenceTooLongMessage);
                }

                if (!TryParseRange(body.From, body.To, out var fromUtc, out var toUtc))
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.RangeInvalidCode, ConversationContentErrors.RangeInvalidMessage);
                }

                if (!ConversationCursor.TryParse(body.Cursor, out var afterCreatedUtc, out var afterInteractionId))
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.CursorInvalidCode, ConversationContentErrors.CursorInvalidMessage);
                }

                var namesVisible = NamesVisible();
                var person = string.IsNullOrWhiteSpace(body.UserPrincipalName) ? null : body.UserPrincipalName.Trim();
                if (person != null && !namesVisible)
                {
                    return PortalPermissionDenied.Result(Request, PortalPermission.SeePii);
                }

                // The access audit records who asked, as the service asserts it beside the SQL identity.
                var viewerUpn = PortalViewer.UserPrincipalNameOf(User);
                var viewerObjectId = PortalViewer.ObjectIdOf(User);
                if (viewerUpn == null || viewerObjectId == null)
                {
                    return Refuse(HttpStatusCode.Forbidden, ConversationContentErrors.IdentityUnavailableCode, ConversationContentErrors.IdentityUnavailableMessage);
                }

                // The person first, so that one status read carries their read record. A person the database does not know
                // is refused only after the store's own refusals, as before.
                var source = _source();
                int? userId = null;
                if (person != null) userId = await source.FindUserIdAsync(person, cancellationToken);

                var status = await ReadStatusAsync(fromUtc, toUtc, cancellationToken, source, userId);
                if (!status.Installed)
                {
                    return Refuse(HttpStatusCode.PreconditionFailed, ConversationContentErrors.NotInstalledCode, ConversationContentErrors.NotInstalledMessage);
                }
                if (!status.CallerIsService)
                {
                    return Refuse(HttpStatusCode.PreconditionFailed, ConversationContentErrors.ServiceRoleMissingCode, ConversationContentErrors.ServiceRoleMissingMessage);
                }
                if (person != null && userId == null)
                {
                    return Refuse(HttpStatusCode.NotFound, ConversationContentErrors.UserNotFoundCode, ConversationContentErrors.UserNotFoundMessage);
                }

                var result = await source.ReadAsync(new ConversationReadRequest
                {
                    ReasonCode = reason,
                    CaseReference = caseReference,
                    FromUtc = fromUtc,
                    ToUtc = toUtc,
                    UserId = userId,
                    Kinds = ConversationContentKinds.All,
                    MaxRows = PageSize,
                    AfterCreatedUtc = afterCreatedUtc,
                    AfterInteractionId = afterInteractionId,
                    PortalUserUpn = viewerUpn,
                    PortalUserObjectId = viewerObjectId,
                }, cancellationToken);

                // A purge can revoke the person's read record, then delete their content, while the page is read: their
                // coverage rests only on what the records before and after the read both vouch for. Accepted limit: a purge
                // and a re-capture of the same person that both complete inside this one request are not detected.
                var personStatusAfterRead = userId.HasValue
                    ? await ReadPersonStatusAfterReadAsync(userId.Value, source, cancellationToken)
                    : null;

                var names = namesVisible && result.Rows.Count > 0
                    ? await source.UserPrincipalNamesAsync(result.Rows.Select(r => r.UserId).Distinct().ToList(), cancellationToken)
                    : null;
                // Coverage records come from the status read before the audited read, which a later status could overstate;
                // the content floor is the later of the two, because expiry can delete content between them.
                var coverage = ConversationContentCoverage.Evaluate(status, fromUtc, toUtc, _utcNow(), forPerson: userId.HasValue,
                    readRetainedFromUtc: result.RetainedFromUtc, personStatusAfterRead: personStatusAfterRead);
                return Reply(HttpStatusCode.OK, new ConversationReadModel
                {
                    AuditId = result.AuditId,
                    NamesVisible = namesVisible,
                    ResultState = ConversationContentCoverage.ResultState(result.Rows.Count, coverage,
                        readComplete: afterCreatedUtc == null && !result.MoreAvailable),
                    Coverage = coverage,
                    MoreAvailable = result.MoreAvailable,
                    // From the last key the page kept, not its last row: expiry or a purge can empty the end of a page, or
                    // all of it, while there is still more to read.
                    NextCursor = result.MoreAvailable && result.ResumeAfterCreatedUtc.HasValue && result.ResumeAfterInteractionId.HasValue
                        ? ConversationCursor.Format(result.ResumeAfterCreatedUtc.Value, result.ResumeAfterInteractionId.Value)
                        : null,
                    Messages = result.Rows.Select(r => Message(r, names)).ToList(),
                });
            });

        /// <summary>See PII as the policy grants it: the app role, or every signed-in user when role checks are off.</summary>
        private bool NamesVisible() => PortalAccess.Evaluate(Request, User).SeePii;

        /// <summary>Threads per page of a list or a search.</summary>
        internal const int ThreadsPageSize = 50;

        /// <summary>Messages per page of one thread.</summary>
        internal const int ThreadPageSize = 100;

        /// <summary>
        /// One page of threads - conversations - for a period, newest activity first, optionally for one person and optionally
        /// only those with a prompt, a response or a response summary that holds some text. Each thread comes with its
        /// opening line and, in a search, the words around its newest match, however late in the thread that is. Every call
        /// - every page - writes an access-audit row first, recording the search text with the reason and the scope.
        /// </summary>
        // POST: api/ConversationContent/threads
        [HttpPost, Route("threads")]
        [RequirePortalPermission(PortalPermission.ConversationContent)]
        public Task<IActionResult> ListThreads([FromBody] ConversationThreadsBody body, CancellationToken cancellationToken = default(CancellationToken)) =>
            ExecuteAsync("threads", async () =>
            {
                if (body == null)
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.RequestInvalidCode, ConversationContentErrors.RequestInvalidMessage);
                }

                if (string.IsNullOrWhiteSpace(body.Reason) || !ConversationReadReasons.ByName.TryGetValue(body.Reason.Trim(), out var reason))
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.ReasonRequiredCode, ConversationContentErrors.ReasonRequiredMessage);
                }

                var caseReference = string.IsNullOrWhiteSpace(body.CaseReference) ? null : body.CaseReference.Trim();
                if (caseReference != null && caseReference.Length > MaximumCaseReference)
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.CaseReferenceTooLongCode, ConversationContentErrors.CaseReferenceTooLongMessage);
                }

                if (!TryParseRange(body.From, body.To, out var fromUtc, out var toUtc))
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.RangeInvalidCode, ConversationContentErrors.RangeInvalidMessage);
                }

                if (!ConversationThreadText.TryNormaliseSearch(body.Search, out var search))
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.SearchInvalidCode, ConversationContentErrors.SearchInvalidMessage);
                }

                if (!ConversationCursor.TryParse(body.Cursor, out var afterCreatedUtc, out var afterInteractionId))
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.CursorInvalidCode, ConversationContentErrors.CursorInvalidMessage);
                }

                var namesVisible = NamesVisible();
                var person = string.IsNullOrWhiteSpace(body.UserPrincipalName) ? null : body.UserPrincipalName.Trim();
                if (person != null && !namesVisible)
                {
                    return PortalPermissionDenied.Result(Request, PortalPermission.SeePii);
                }

                var viewerUpn = PortalViewer.UserPrincipalNameOf(User);
                var viewerObjectId = PortalViewer.ObjectIdOf(User);
                if (viewerUpn == null || viewerObjectId == null)
                {
                    return Refuse(HttpStatusCode.Forbidden, ConversationContentErrors.IdentityUnavailableCode, ConversationContentErrors.IdentityUnavailableMessage);
                }

                var source = _source();
                int? userId = null;
                if (person != null) userId = await source.FindUserIdAsync(person, cancellationToken);

                var status = await ReadStatusAsync(fromUtc, toUtc, cancellationToken, source, userId);
                if (!status.Installed)
                {
                    return Refuse(HttpStatusCode.PreconditionFailed, ConversationContentErrors.NotInstalledCode, ConversationContentErrors.NotInstalledMessage);
                }
                if (!status.CallerIsService)
                {
                    return Refuse(HttpStatusCode.PreconditionFailed, ConversationContentErrors.ServiceRoleMissingCode, ConversationContentErrors.ServiceRoleMissingMessage);
                }
                if (person != null && userId == null)
                {
                    return Refuse(HttpStatusCode.NotFound, ConversationContentErrors.UserNotFoundCode, ConversationContentErrors.UserNotFoundMessage);
                }

                ConversationThreadListResult result;
                try
                {
                    result = await source.ListThreadsAsync(new ConversationThreadListRequest
                    {
                        ReasonCode = reason,
                        CaseReference = caseReference,
                        FromUtc = fromUtc,
                        ToUtc = toUtc,
                        UserId = userId,
                        Search = search,
                        MaxThreads = ThreadsPageSize,
                        AfterCreatedUtc = afterCreatedUtc,
                        AfterInteractionId = afterInteractionId,
                        PortalUserUpn = viewerUpn,
                        PortalUserObjectId = viewerObjectId,
                    }, cancellationToken);
                }
                catch (Exception ex) when (ConversationContentStore.SqlErrorNumber(ex) == ConversationContentStore.ProcedureMissing)
                {
                    return ThreadsNotInstalled("threads", ex);
                }

                // As for a read: the person's coverage rests only on what their read records before and after both vouch for.
                var personStatusAfterRead = userId.HasValue
                    ? await ReadPersonStatusAfterReadAsync(userId.Value, source, cancellationToken)
                    : null;

                var userIds = result.Threads.Where(t => t.UserId.HasValue).Select(t => t.UserId.Value).Distinct().ToList();
                var names = namesVisible && userIds.Count > 0
                    ? await source.UserPrincipalNamesAsync(userIds, cancellationToken)
                    : null;
                var threads = ConversationThreadText.Threads(result, search, names);
                var coverage = ConversationContentCoverage.Evaluate(status, fromUtc, toUtc, _utcNow(), forPerson: userId.HasValue,
                    readRetainedFromUtc: result.RetainedFromUtc, personStatusAfterRead: personStatusAfterRead);
                var state = ConversationContentCoverage.ResultState(threads.Count, coverage,
                    readComplete: afterCreatedUtc == null && !result.MoreAvailable);
                if (search != null && state == ConversationResultStates.NoActivity) state = ConversationResultStates.NoMatches;
                return Reply(HttpStatusCode.OK, new ConversationThreadsModel
                {
                    AuditId = result.AuditId,
                    NamesVisible = namesVisible,
                    Searched = search != null,
                    ResultState = state,
                    Coverage = coverage,
                    MoreAvailable = result.MoreAvailable,
                    NextCursor = result.MoreAvailable && result.ResumeAfterCreatedUtc.HasValue && result.ResumeAfterInteractionId.HasValue
                        ? ConversationCursor.Format(result.ResumeAfterCreatedUtc.Value, result.ResumeAfterInteractionId.Value)
                        : null,
                    Scanned = result.Scanned,
                    Threads = threads,
                });
            });

        /// <summary>
        /// One page of a thread, oldest message first: every message it still holds, whatever its date. Every call writes an
        /// access-audit row first, recording the thread, and the search that led to it if any.
        /// </summary>
        // POST: api/ConversationContent/thread
        [HttpPost, Route("thread")]
        [RequirePortalPermission(PortalPermission.ConversationContent)]
        public Task<IActionResult> ReadThread([FromBody] ConversationThreadBody body, CancellationToken cancellationToken = default(CancellationToken)) =>
            ExecuteAsync("thread", async () =>
            {
                if (body == null || !body.ConversationId.HasValue || body.ConversationId.Value <= 0)
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.RequestInvalidCode, ConversationContentErrors.RequestInvalidMessage);
                }

                if (string.IsNullOrWhiteSpace(body.Reason) || !ConversationReadReasons.ByName.TryGetValue(body.Reason.Trim(), out var reason))
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.ReasonRequiredCode, ConversationContentErrors.ReasonRequiredMessage);
                }

                var caseReference = string.IsNullOrWhiteSpace(body.CaseReference) ? null : body.CaseReference.Trim();
                if (caseReference != null && caseReference.Length > MaximumCaseReference)
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.CaseReferenceTooLongCode, ConversationContentErrors.CaseReferenceTooLongMessage);
                }

                if (!ConversationThreadText.TryNormaliseSearch(body.Search, out var search))
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.SearchInvalidCode, ConversationContentErrors.SearchInvalidMessage);
                }

                if (!ConversationCursor.TryParse(body.Cursor, out var afterCreatedUtc, out var afterInteractionId))
                {
                    return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.CursorInvalidCode, ConversationContentErrors.CursorInvalidMessage);
                }

                var viewerUpn = PortalViewer.UserPrincipalNameOf(User);
                var viewerObjectId = PortalViewer.ObjectIdOf(User);
                if (viewerUpn == null || viewerObjectId == null)
                {
                    return Refuse(HttpStatusCode.Forbidden, ConversationContentErrors.IdentityUnavailableCode, ConversationContentErrors.IdentityUnavailableMessage);
                }

                var source = _source();
                var status = await ReadStatusAsync(null, null, cancellationToken, source);
                if (!status.Installed)
                {
                    return Refuse(HttpStatusCode.PreconditionFailed, ConversationContentErrors.NotInstalledCode, ConversationContentErrors.NotInstalledMessage);
                }
                if (!status.CallerIsService)
                {
                    return Refuse(HttpStatusCode.PreconditionFailed, ConversationContentErrors.ServiceRoleMissingCode, ConversationContentErrors.ServiceRoleMissingMessage);
                }

                ConversationThreadReadResult result;
                try
                {
                    result = await source.ReadThreadAsync(new ConversationThreadReadRequest
                    {
                        ReasonCode = reason,
                        CaseReference = caseReference,
                        SessionId = body.ConversationId.Value,
                        Search = search,
                        MaxRows = ThreadPageSize,
                        AfterCreatedUtc = afterCreatedUtc,
                        AfterInteractionId = afterInteractionId,
                        PortalUserUpn = viewerUpn,
                        PortalUserObjectId = viewerObjectId,
                    }, cancellationToken);
                }
                catch (Exception ex) when (ConversationContentStore.SqlErrorNumber(ex) == ConversationContentStore.ProcedureMissing)
                {
                    return ThreadsNotInstalled("thread", ex);
                }

                // A thread with no message at all, kept or not, is one this database does not have.
                if (result.Rows.Count == 0 && !result.ThreadStartedUtc.HasValue)
                {
                    return Refuse(HttpStatusCode.NotFound, ConversationContentErrors.ThreadNotFoundCode, ConversationContentErrors.ThreadNotFoundMessage);
                }

                var namesVisible = NamesVisible();
                var names = namesVisible && result.ThreadUserId.HasValue
                    ? await source.UserPrincipalNamesAsync(new[] { result.ThreadUserId.Value }, cancellationToken)
                    : null;
                string upn = null;
                if (names != null && result.ThreadUserId.HasValue && names.TryGetValue(result.ThreadUserId.Value, out var name)) upn = name;
                return Reply(HttpStatusCode.OK, new ConversationThreadReadModel
                {
                    AuditId = result.AuditId,
                    NamesVisible = namesVisible,
                    ConversationId = body.ConversationId.Value,
                    PersonKey = result.ThreadUserId.HasValue ? ConversationPseudonyms.For(result.ThreadUserId.Value) : null,
                    UserPrincipalName = upn,
                    App = result.AppClass,
                    StartedUtc = result.ThreadStartedUtc,
                    EarlierNotKept = result.EarlierNotKept,
                    MoreAvailable = result.MoreAvailable,
                    NextCursor = result.MoreAvailable && result.ResumeAfterCreatedUtc.HasValue && result.ResumeAfterInteractionId.HasValue
                        ? ConversationCursor.Format(result.ResumeAfterCreatedUtc.Value, result.ResumeAfterInteractionId.Value)
                        : null,
                    Messages = result.Rows.Select(ConversationThreadText.Message).ToList(),
                });
            });

        /// <summary>The content schema is there - the status read said so - but not the upgrade that lists and reads threads.</summary>
        private IActionResult ThreadsNotInstalled(string action, Exception ex)
        {
            ReportFailure(action, ex);
            return Refuse(HttpStatusCode.PreconditionFailed, ConversationContentErrors.ThreadsNotInstalledCode, ConversationContentErrors.ThreadsNotInstalledMessage);
        }

        private async Task<ConversationContentStatus> ReadStatusAsync(DateTime? fromUtc, DateTime? toUtc, CancellationToken cancellationToken,
            IConversationContentSource source = null, int? userId = null)
        {
            try
            {
                return await (source ?? _source()).GetStatusAsync(fromUtc, toUtc, userId, cancellationToken);
            }
            catch (Exception ex) when (ConversationContentStore.SqlErrorNumber(ex) == ConversationContentStore.StatusNotAuthorised)
            {
                // The web app's identity holds none of the content roles: content exists or not, this portal cannot say.
                return new ConversationContentStatus { Installed = true, CallerIsService = false };
            }
        }

        /// <summary>
        /// The person's status again, once their page has been read. Only their read record is used from it, so it passes
        /// no dates: the procedure then skips the two gap sums the first status read already gave, and still checks the
        /// caller's roles and returns the person's read record. A read that fails vouches for nothing: it is logged,
        /// and the person's read record is taken as absent rather than failing a page that was already read and audited.
        /// A role refusal is logged too: unlike the first status read, nothing here turns it into an answer the caller sees.
        /// </summary>
        private async Task<ConversationContentStatus> ReadPersonStatusAfterReadAsync(int userId,
            IConversationContentSource source, CancellationToken cancellationToken)
        {
            try
            {
                return await source.GetStatusAsync(null, null, userId, cancellationToken);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                ReportFailure("read status after the read", ex);
                return new ConversationContentStatus();
            }
        }

        private static ConversationMessageModel Message(ConversationContentRow row, IReadOnlyDictionary<int, string> names)
        {
            string upn = null;
            if (names != null && names.TryGetValue(row.UserId, out var name)) upn = name;
            return new ConversationMessageModel
            {
                InteractionId = row.InteractionId,
                CreatedUtc = DateTime.SpecifyKind(row.CreatedUtc, DateTimeKind.Utc),
                ConversationId = row.SessionId,
                PersonKey = ConversationPseudonyms.For(row.UserId),
                UserPrincipalName = upn,
                Kind = ConversationWireNames.Kind(row.Kind),
                OriginalFormat = row.BodyText == null ? null : ConversationWireNames.Format(row.BodyFormat),
                CharCount = row.BodyText == null ? null : row.BodyCharCount,
                Text = row.BodyText == null || !row.BodyFormat.HasValue
                    ? null
                    : ConversationContentRendering.ToPlainText(row.BodyFormat.Value, row.BodyText),
                Summary = row.SummaryOutcome.HasValue
                    ? new ConversationSummaryModel { Outcome = ConversationWireNames.Outcome(row.SummaryOutcome.Value), Text = row.SummaryText }
                    : null,
            };
        }

        /// <summary>Whole UTC days, <paramref name="to"/> included: [from 00:00, to + 1 day 00:00), at most <see cref="MaximumDays"/>.</summary>
        internal static bool TryParseRange(string from, string to, out DateTime fromUtc, out DateTime toUtc)
        {
            fromUtc = default(DateTime);
            toUtc = default(DateTime);
            if (!TryParseDay(from, out var first) || !TryParseDay(to, out var last) || last < first) return false;
            if ((last - first).TotalDays + 1 > MaximumDays) return false;

            fromUtc = first;
            toUtc = last.AddDays(1);
            return true;
        }

        private static bool TryParseDay(string value, out DateTime day)
        {
            var parsed = DateTime.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out day);
            if (parsed && (day.Year < 2000 || day.Year > 2999)) parsed = false;
            day = DateTime.SpecifyKind(day, DateTimeKind.Utc);
            return parsed;
        }

        private async Task<IActionResult> ExecuteAsync(string action, Func<Task<IActionResult>> run)
        {
            if (!ModelState.IsValid)
            {
                return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.RequestInvalidCode, ConversationContentErrors.RequestInvalidMessage);
            }

            try
            {
                return await run();
            }
            catch (ApiReplyException)
            {
                // net10: a deliberate reply, sent by ApiReplyExceptionFilter as Web API 2 sends an HttpResponseException.
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var classification = ReportFailure(action, ex);
                switch (classification)
                {
                    case "not-installed":
                        return Refuse(HttpStatusCode.PreconditionFailed, ConversationContentErrors.NotInstalledCode, ConversationContentErrors.NotInstalledMessage);
                    case "service-role-missing":
                    case "no-content-role":
                        return Refuse(HttpStatusCode.PreconditionFailed, ConversationContentErrors.ServiceRoleMissingCode, ConversationContentErrors.ServiceRoleMissingMessage);
                    case "reason-missing":
                        return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.ReasonRequiredCode, ConversationContentErrors.ReasonRequiredMessage);
                    case "range-refused":
                        return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.RangeInvalidCode, ConversationContentErrors.RangeInvalidMessage);
                    case "case-reference-too-long":
                        return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.CaseReferenceTooLongCode, ConversationContentErrors.CaseReferenceTooLongMessage);
                    case "search-refused":
                        return Refuse(HttpStatusCode.BadRequest, ConversationContentErrors.SearchInvalidCode, ConversationContentErrors.SearchInvalidMessage);
                    case "timeout":
                    case "deadlock":
                        return Refuse(HttpStatusCode.ServiceUnavailable, ConversationContentErrors.BusyCode, ConversationContentErrors.BusyMessage, retry: true);
                    default:
                        return Refuse(HttpStatusCode.InternalServerError, ConversationContentErrors.FailedCode, ConversationContentErrors.FailedMessage);
                }
            }
        }

        private IActionResult Refuse(HttpStatusCode status, string code, string message, bool retry = false) =>
            Reply(status, new ConversationContentError { Code = code, Message = message }, retry);

        /// <summary>Logs a failure and returns its classification.</summary>
        private string ReportFailure(string action, Exception ex)
        {
            // A fixed classification, never the message: a SQL error can echo a parameter, and this one may be a user
            // principal name or a case reference.
            var classification = ConversationContentStore.Classify(ex);
            var number = classification == "sql-error" ? ConversationContentStore.SqlErrorNumber(ex) : null;
            _report(new InvalidOperationException(
                "Conversation content " + action + " failed (" + classification
                + (number.HasValue ? ", SQL error " + number.Value.ToString(CultureInfo.InvariantCulture) : string.Empty) + ")."),
                "ConversationContent");
            return classification;
        }

        /// <summary>Always JSON, never stored by a browser or a proxy: it is conversation text, or about it.</summary>
        /// <remarks>
        /// net10: a <see cref="JsonResult"/> is written by the host's JSON formatter whatever the caller's <c>Accept</c>,
        /// as main's reply is by the configured JSON formatter, and the headers are main's: <c>Cache-Control: no-store,
        /// no-cache, private</c> (the order <c>CacheControlHeaderValue</c> writes them in), <c>Pragma: no-cache</c>, and
        /// <c>Retry-After: 5</c> when the database was busy.
        /// </remarks>
        private IActionResult Reply(HttpStatusCode status, object body, bool retry = false)
        {
            Response.Headers.CacheControl = "no-store, no-cache, private";
            Response.Headers.Pragma = "no-cache";
            if (retry) Response.Headers.RetryAfter = "5";
            return new JsonResult(body) { StatusCode = (int)status };
        }

        private static IConversationContentSource CreateSource() =>
            new SqlConversationContentSource(new AppConfig().ConnectionStrings.DatabaseConnectionString);
    }

    /// <summary>
    /// The refusals of <c>api/ConversationContent</c>: a stable code the portal words, and English for anyone else.
    /// <c>serverAuthoredText.test.ts</c> fails if a code has no sentence in the portal or its English drifts.
    /// </summary>
    internal static class ConversationContentErrors
    {
        internal const string RequestInvalidCode = "conversationRequestInvalid";
        internal const string RequestInvalidMessage = "That request wasn't valid. Check the dates, the reason and the other fields.";

        internal const string ReasonRequiredCode = "conversationReasonRequired";
        internal const string ReasonRequiredMessage = "Choose why you are reading this content. The reason is recorded in the access audit.";

        internal const string CaseReferenceTooLongCode = "conversationCaseReferenceTooLong";
        internal const string CaseReferenceTooLongMessage = "The case reference can be at most 100 characters. Give a case or ticket number, never message text.";

        internal const string RangeInvalidCode = "conversationRangeInvalid";
        internal const string RangeInvalidMessage = "Choose a period of at most 92 days, with the first day on or before the last.";

        internal const string CursorInvalidCode = "conversationCursorInvalid";
        internal const string CursorInvalidMessage = "That page of results is no longer valid. Search again.";

        internal const string SearchInvalidCode = "conversationSearchInvalid";
        internal const string SearchInvalidMessage = "Search for at most 100 characters of text.";

        internal const string ThreadNotFoundCode = "conversationThreadNotFound";
        internal const string ThreadNotFoundMessage = "This database has no conversation with that ID.";

        internal const string ThreadsNotInstalledCode = "conversationThreadsNotInstalled";
        internal const string ThreadsNotInstalledMessage = "This database has not been upgraded to the version that lists and searches conversations. Upgrade the database, or run the manual upgrade scripts in order.";

        internal const string IdentityUnavailableCode = "conversationIdentityUnavailable";
        internal const string IdentityUnavailableMessage = "Your sign-in did not include the user principal name and object ID that the access audit records, so conversation content cannot be read.";

        internal const string UserNotFoundCode = "conversationUserNotFound";
        internal const string UserNotFoundMessage = "This database knows no user with that user principal name.";

        internal const string NotInstalledCode = "conversationContentNotInstalled";
        internal const string NotInstalledMessage = "This database has not been upgraded to a version that can keep Copilot conversation content.";

        internal const string ServiceRoleMissingCode = "conversationServiceRoleMissing";
        internal const string ServiceRoleMissingMessage = "The portal's database identity is not a member of the conversation_content_service database role, so it cannot read conversation content. A database administrator needs to add it.";

        internal const string BusyCode = "conversationContentBusy";
        internal const string BusyMessage = "The database is busy. Try again shortly.";

        internal const string FailedCode = "conversationContentFailed";
        internal const string FailedMessage = "Conversation content could not be read. The failure has been logged. Try again shortly.";
    }

    /// <summary><c>{ "code": "&lt;stableKey&gt;", "message": "&lt;English&gt;" }</c> - the portal words the code.</summary>
    internal sealed class ConversationContentError
    {
        [Newtonsoft.Json.JsonProperty("code")]
        public string Code { get; set; }

        [Newtonsoft.Json.JsonProperty("message")]
        public string Message { get; set; }
    }
}
