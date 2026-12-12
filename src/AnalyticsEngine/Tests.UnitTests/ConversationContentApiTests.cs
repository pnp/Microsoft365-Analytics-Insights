extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent;
using AnalyticsWeb::Web.AnalyticsWeb.Models.UserFilters;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.ConversationContent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    /// <summary>
    /// The conversation content API over HTTP, in memory (milestone 27): who may read the text, what a reader without
    /// See PII is told about people, what reaches the audited read, and when an empty page may say "no activity".
    /// All data is synthetic.
    /// </summary>
    [TestClass]
    public class ConversationContentApiTests
    {
        private static readonly DateTime Now = new DateTime(2026, 3, 2, 9, 0, 0, DateTimeKind.Utc);
        private static readonly Guid ViewerObjectId = new Guid("00000000-0000-0000-0000-000000000001");
        private const string ViewerUpn = "reviewer@contoso.com";
        private const string Read = "api/ConversationContent/read";

        #region Status

        [TestMethod]
        public async Task Status_WithoutTheRole_SaysOnlyThatTheCallerIsNotEntitled()
        {
            foreach (var policy in new[] { PortalAccessPolicy.Enforcing, PortalAccessPolicy.NotEnforcing })
            using (var harness = new Harness(Viewer(PortalRoles.Administration, PortalRoles.SeePii), policy))
            {
                var response = await harness.Host.Client.GetAsync("api/ConversationContent/status?from=2026-02-02&to=2026-02-08");
                var body = await response.Content.ReadAsStringAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
                var json = JObject.Parse(body);
                CollectionAssert.AreEqual(new[] { "entitled" }, json.Properties().Select(p => p.Name).ToArray(), body);
                Assert.IsFalse((bool)json["entitled"]);
                Assert.AreEqual(0, harness.Source.StatusCalls, "A caller without the role must learn nothing about the store, not even whether it is installed.");
                Assert.IsTrue(response.Headers.CacheControl.NoStore);
            }
        }

        [TestMethod]
        public async Task Status_ForAReader_GivesThePolicyAndThePeriodsCoverage()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                var json = await harness.Json(await harness.Host.Client.GetAsync("api/ConversationContent/status?from=2026-02-02&to=2026-02-08"));

                Assert.IsTrue((bool)json["entitled"]);
                Assert.IsFalse((bool)json["namesVisible"]);
                Assert.IsTrue((bool)json["installed"] && (bool)json["ready"]);
                Assert.IsTrue((bool)json["policy"]["fullCapture"]);
                Assert.AreEqual(30, (int)json["policy"]["retentionDays"]);
                Assert.AreEqual(ConversationCoverageStates.Covered, (string)json["coverage"]["text"]);
                Assert.AreEqual(new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc), harness.Source.StatusFrom);
                Assert.AreEqual(new DateTime(2026, 2, 9, 0, 0, 0, DateTimeKind.Utc), harness.Source.StatusTo, "The last day is included.");
            }
        }

        [TestMethod]
        public async Task Status_WhenThePortalsIdentityHoldsNoContentRole_SaysItIsNotReady()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                harness.Source.Status = new ConversationContentStatus { Installed = true, CallerIsService = false };
                var json = await harness.Json(await harness.Host.Client.GetAsync("api/ConversationContent/status"));

                Assert.IsTrue((bool)json["installed"]);
                Assert.IsFalse((bool)json["ready"]);
                Assert.IsNull(json["policy"], "Without the service role the portal cannot know the policy; it must not guess.");
            }
        }

        #endregion

        #region Who may read

        [TestMethod]
        public async Task Read_WithRoleChecksOff_StillNeedsTheConversationContentRole()
        {
            using (var harness = new Harness(Viewer(), PortalAccessPolicy.NotEnforcing))
            {
                var response = await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" });
                var json = JObject.Parse(await response.Content.ReadAsStringAsync());

                Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.AreEqual(PortalPermissionDeniedModel.ErrorCode, (string)json["code"]);
                Assert.AreEqual("conversationContent", (string)json["permission"]);
                Assert.AreEqual(PortalRoles.ConversationContent, (string)json["role"]);
                Assert.AreEqual(0, harness.Source.Reads);
            }
        }

        [TestMethod]
        public async Task Read_WithoutSeePii_LabelsPeoplePseudonymously_AndNeverNamesThem()
        {
            // Switching role checks off grants See PII to everyone for the reports, but not here: names need the role itself.
            foreach (var policy in new[] { PortalAccessPolicy.Enforcing, PortalAccessPolicy.NotEnforcing })
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent), policy))
            {
                harness.Source.Result = Page(Row(101, 7, ConversationInteractionKind.Prompt), Row(102, 7, ConversationInteractionKind.Response), Row(103, 8, ConversationInteractionKind.Prompt));
                var response = await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" });
                var body = await response.Content.ReadAsStringAsync();
                var json = await harness.Json(response);

                Assert.IsFalse((bool)json["namesVisible"]);
                var messages = (JArray)json["messages"];
                Assert.AreEqual(3, messages.Count);
                Assert.IsTrue(messages.All(m => m["userPrincipalName"] == null), body);
                Assert.IsTrue(messages.All(m => System.Text.RegularExpressions.Regex.IsMatch((string)m["personKey"], "^[0-9a-f]{16}$")), body);
                Assert.AreEqual((string)messages[0]["personKey"], (string)messages[1]["personKey"], "One person keeps one label.");
                Assert.AreNotEqual((string)messages[0]["personKey"], (string)messages[2]["personKey"]);
                Assert.IsFalse(body.Contains("person1@") || body.Contains("person2@"), body);
                Assert.AreEqual(0, harness.Source.NameLookups, "Names must not even be looked up for a reader who may not see them.");
            }
        }

        [TestMethod]
        public async Task Read_ChoosingAPerson_NeedsTheSeePiiRoleItself()
        {
            foreach (var policy in new[] { PortalAccessPolicy.Enforcing, PortalAccessPolicy.NotEnforcing })
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent), policy))
            {
                var response = await harness.Post(new { reason = "userRequest", from = "2026-02-02", to = "2026-02-08", userPrincipalName = "person1@contoso.com" });
                var json = JObject.Parse(await response.Content.ReadAsStringAsync());

                Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, policy.Enforced.ToString());
                Assert.AreEqual("seePii", (string)json["permission"]);
                Assert.AreEqual(0, harness.Source.Reads + harness.Source.UserLookups);
            }

            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent, PortalRoles.SeePii)))
            {
                harness.Source.Result = Page(Row(101, 7, ConversationInteractionKind.Prompt));
                var json = await harness.Json(await harness.Post(new { reason = "userRequest", from = "2026-02-02", to = "2026-02-08", userPrincipalName = " person1@contoso.com " }));

                Assert.AreEqual(7, harness.Source.LastRequest.UserId);
                Assert.IsTrue((bool)json["namesVisible"]);
                Assert.AreEqual("person1@contoso.com", (string)json["messages"][0]["userPrincipalName"]);
            }
        }

        [TestMethod]
        public async Task Read_APersonTheDatabaseDoesNotKnow_IsNotFound()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent, PortalRoles.SeePii)))
            {
                var response = await harness.Post(new { reason = "userRequest", from = "2026-02-02", to = "2026-02-08", userPrincipalName = "nobody@contoso.com" });

                Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
                Assert.AreEqual(ConversationContentErrors.UserNotFoundCode, (string)JObject.Parse(await response.Content.ReadAsStringAsync())["code"]);
                Assert.AreEqual(0, harness.Source.Reads);
            }
        }

        [TestMethod]
        public async Task Read_WithoutTheViewersObjectId_IsRefused_BecauseTheAuditCouldNotSayWhoRead()
        {
            var identity = new ClaimsIdentity("synthetic-test");
            identity.AddClaim(new Claim(ClaimTypes.Upn, ViewerUpn));
            identity.AddClaim(new Claim("roles", PortalRoles.ConversationContent));
            using (var harness = new Harness(new ClaimsPrincipal(identity)))
            {
                var response = await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" });

                Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.AreEqual(ConversationContentErrors.IdentityUnavailableCode, (string)JObject.Parse(await response.Content.ReadAsStringAsync())["code"]);
                Assert.AreEqual(0, harness.Source.Reads);
            }
        }

        #endregion

        #region What reaches the audited read

        [TestMethod]
        public async Task Read_PassesTheViewerTheReasonAndThePeriod_ToTheAuditedRead_AndPagesByCursor()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                harness.Source.Result = Page(Row(101, 7, ConversationInteractionKind.Prompt), Row(102, 7, ConversationInteractionKind.Response));
                harness.Source.Result.MoreAvailable = true;
                harness.Source.Result.ResumeAfterCreatedUtc = Created(102);
                harness.Source.Result.ResumeAfterInteractionId = 102;
                var first = await harness.Json(await harness.Post(new { reason = "legal", caseReference = "  CASE-0001  ", from = "2026-02-02", to = "2026-02-08" }));

                var request = harness.Source.LastRequest;
                Assert.AreEqual(ConversationReadReason.LegalOrEDiscovery, request.ReasonCode);
                Assert.AreEqual("CASE-0001", request.CaseReference);
                Assert.AreEqual(ViewerUpn, request.PortalUserUpn);
                Assert.AreEqual(ViewerObjectId, request.PortalUserObjectId);
                Assert.AreEqual(new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc), request.FromUtc);
                Assert.AreEqual(new DateTime(2026, 2, 9, 0, 0, 0, DateTimeKind.Utc), request.ToUtc, "The last day is included.");
                Assert.AreEqual(ConversationContentKinds.All, request.Kinds);
                Assert.AreEqual(ConversationContentAPIController.PageSize, request.MaxRows);
                Assert.IsNull(request.AfterCreatedUtc);
                Assert.AreEqual(42L, (long)first["auditId"]);

                Assert.IsTrue((bool)first["moreAvailable"]);
                var cursor = (string)first["nextCursor"];
                Assert.IsFalse(string.IsNullOrEmpty(cursor));

                harness.Source.Result = Page();
                await harness.Json(await harness.Post(new { reason = "legal", from = "2026-02-02", to = "2026-02-08", cursor }));
                Assert.AreEqual(Created(102), harness.Source.LastRequest.AfterCreatedUtc);
                Assert.AreEqual(102, harness.Source.LastRequest.AfterInteractionId);
                Assert.AreEqual(2, harness.Source.Reads, "Every page is its own audited read.");
            }
        }

        /// <summary>
        /// Expiry or a purge can delete the content behind the end of a page, or behind all of it, after the page chose its
        /// keys: the next page resumes after the last key the page kept, so an empty page with more to read still moves
        /// on instead of ending the search (A2).
        /// </summary>
        [TestMethod]
        public async Task Read_PagesOnFromTheLastKeyThePageKept_EvenWhenExpiryEmptiedThePage()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                harness.Source.Result = Page();
                harness.Source.Result.MoreAvailable = true;
                harness.Source.Result.ResumeAfterCreatedUtc = Created(150);
                harness.Source.Result.ResumeAfterInteractionId = 150;
                var empty = await harness.Json(await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" }));

                Assert.IsTrue((bool)empty["moreAvailable"]);
                Assert.AreEqual(0, ((JArray)empty["messages"]).Count);
                Assert.AreEqual(ConversationCursor.Format(Created(150), 150), (string)empty["nextCursor"], "An emptied page must still give the next page.");
                Assert.AreEqual(ConversationResultStates.Unavailable, (string)empty["resultState"],
                    "Covered, but with more to read: an empty page can't say the period had no activity.");

                harness.Source.Result = Page(Row(101, 7, ConversationInteractionKind.Prompt));
                harness.Source.Result.MoreAvailable = true;
                harness.Source.Result.ResumeAfterCreatedUtc = Created(160);
                harness.Source.Result.ResumeAfterInteractionId = 160;
                var shortened = await harness.Json(await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08", cursor = (string)empty["nextCursor"] }));
                Assert.AreEqual(Created(150), harness.Source.LastRequest.AfterCreatedUtc);
                Assert.AreEqual(150, harness.Source.LastRequest.AfterInteractionId);
                Assert.AreEqual(ConversationCursor.Format(Created(160), 160), (string)shortened["nextCursor"],
                    "The cursor is the last key kept, not the last row returned, so the keys after that row are not read again.");

                harness.Source.Result = Page(Row(170, 7, ConversationInteractionKind.Prompt));
                harness.Source.Result.ResumeAfterCreatedUtc = Created(170);
                harness.Source.Result.ResumeAfterInteractionId = 170;
                var last = await harness.Json(await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08", cursor = (string)shortened["nextCursor"] }));
                Assert.IsFalse((bool)last["moreAvailable"]);
                Assert.IsNull((string)last["nextCursor"], "Nothing more to read, no next page.");

                harness.Source.Result = Page();
                var resumedEmpty = await harness.Json(await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08", cursor = (string)shortened["nextCursor"] }));
                Assert.IsFalse((bool)resumedEmpty["moreAvailable"]);
                Assert.AreEqual(ConversationResultStates.Unavailable, (string)resumedEmpty["resultState"],
                    "A page that resumes a read didn't read the start of the period, so it can't say the period had no activity.");

                harness.Source.Result = Page();
                var exhausted = await harness.Json(await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" }));
                Assert.AreEqual(ConversationResultStates.NoActivity, (string)exhausted["resultState"],
                    "A first page with nothing more to read still certifies the covered period.");
            }
        }

        [DataTestMethod]
        [DataRow(null, null, "2026-02-02", "2026-02-08", null, ConversationContentErrors.ReasonRequiredCode)]
        [DataRow("curiosity", null, "2026-02-02", "2026-02-08", null, ConversationContentErrors.ReasonRequiredCode)]
        [DataRow("investigation", "x101", "2026-02-02", "2026-02-08", null, ConversationContentErrors.CaseReferenceTooLongCode)]
        [DataRow("investigation", null, "2026-02-08", "2026-02-02", null, ConversationContentErrors.RangeInvalidCode)]
        [DataRow("investigation", null, "2026-01-01", "2026-04-03", null, ConversationContentErrors.RangeInvalidCode)]
        [DataRow("investigation", null, "02/02/2026", "2026-02-08", null, ConversationContentErrors.RangeInvalidCode)]
        [DataRow("investigation", null, null, "2026-02-08", null, ConversationContentErrors.RangeInvalidCode)]
        [DataRow("investigation", null, "2026-02-02", "2026-02-08", "not-a-cursor", ConversationContentErrors.CursorInvalidCode)]
        [DataRow("investigation", null, "2026-02-02", "2026-02-08", "638000000000000000.0", ConversationContentErrors.CursorInvalidCode)]
        [DataRow("investigation", null, "2026-02-02", "2026-02-08", "3155378975999999999.1", ConversationContentErrors.CursorInvalidCode)]
        public async Task Read_RefusesABadRequest_BeforeAnythingIsRead(string reason, string caseReference, string from, string to, string cursor, string code)
        {
            if (caseReference == "x101") caseReference = new string('x', 101);
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                var response = await harness.Post(new { reason, caseReference, from, to, cursor });
                var body = await response.Content.ReadAsStringAsync();

                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, body);
                Assert.AreEqual(code, (string)JObject.Parse(body)["code"], body);
                Assert.AreEqual(0, harness.Source.Reads + harness.Source.StatusCalls);
                Assert.IsTrue(response.Headers.CacheControl.NoStore);
            }
        }

        [TestMethod]
        public async Task Read_AcceptsNinetyTwoDays_AndAHundredCharacterCaseReference()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                await harness.Json(await harness.Post(new { reason = "other", caseReference = new string('x', 100), from = "2026-01-01", to = "2026-04-02" }));
                Assert.AreEqual(TimeSpan.FromDays(ConversationContentAPIController.MaximumDays), harness.Source.LastRequest.ToUtc - harness.Source.LastRequest.FromUtc);
            }
        }

        #endregion

        #region What a page says

        [TestMethod]
        public async Task Read_RendersHtmlAsText_AndCarriesTheSummary()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                var row = Row(102, 7, ConversationInteractionKind.Response);
                row.BodyFormat = ConversationContentFormat.Html;
                row.BodyText = "<p>Contoso <b>quarterly</b> plan<script>alert(1)</script></p>";
                row.SummaryOutcome = ResponseSummaryOutcome.Summary;
                row.SummaryText = "A synthetic summary.";
                harness.Source.Result = Page(row);

                var message = (await harness.Json(await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" })))["messages"][0];

                Assert.AreEqual("response", (string)message["kind"]);
                Assert.AreEqual("html", (string)message["originalFormat"]);
                StringAssert.Contains((string)message["text"], "Contoso quarterly plan");
                Assert.IsFalse(((string)message["text"]).Contains("<"), (string)message["text"]);
                Assert.AreEqual("summary", (string)message["summary"]["outcome"]);
                Assert.AreEqual("A synthetic summary.", (string)message["summary"]["text"]);
            }
        }

        [TestMethod]
        public async Task Read_SaysNoActivity_OnlyWhenThePeriodIsFullyCovered()
        {
            var cases = new (string Name, Action<ConversationContentStatus> Change, string From, string To, string State, string Reason)[]
            {
                ("covered", s => { }, "2026-02-02", "2026-02-08", ConversationResultStates.NoActivity, null),
                ("capture failures", s => s.PeriodBodyGapItems = 3, "2026-02-02", "2026-02-08", ConversationResultStates.Unavailable, ConversationCoverageReasons.CaptureFailures),
                ("capture off", s => s.FullCaptureEnabled = false, "2026-02-02", "2026-02-08", ConversationResultStates.Unavailable, ConversationCoverageReasons.FullCaptureOff),
                ("before opt-in", s => s.FullCaptureSinceUtc = new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc), "2026-02-02", "2026-02-08", ConversationResultStates.Unavailable, ConversationCoverageReasons.BeforeFullCapture),
                ("expired", s => { }, "2026-01-02", "2026-01-08", ConversationResultStates.Unavailable, ConversationCoverageReasons.Expired),
                ("not yet imported", s => s.LastCycleUtc = new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc), "2026-02-02", "2026-02-08", ConversationResultStates.Unavailable, ConversationCoverageReasons.PendingImport),
                ("no complete pass yet", s => s.LastCycleUtc = null, "2026-02-02", "2026-02-08", ConversationResultStates.Unavailable, ConversationCoverageReasons.PendingImport),
                ("after the last complete pass", s => s.LastCycleUtc = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), "2026-02-02", "2026-02-08", ConversationResultStates.Unavailable, ConversationCoverageReasons.PendingImport),
            };

            foreach (var c in cases)
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                c.Change(harness.Source.Status);
                harness.Source.Result = Page();
                var json = await harness.Json(await harness.Post(new { reason = "investigation", from = c.From, to = c.To }));

                Assert.AreEqual(c.State, (string)json["resultState"], c.Name);
                if (c.Reason != null) CollectionAssert.Contains(json["coverage"]["reasons"].Select(r => (string)r).ToList(), c.Reason, c.Name);
            }
        }

        /// <summary>
        /// A retained day earlier than the person's first read (their first window only looked back so far) has not been
        /// read for them, so an empty search there is not "no activity". The person's read record arrives with the status
        /// read, which is taken again once the page has been read.
        /// </summary>
        [TestMethod]
        public async Task Read_ForAPerson_ADayBeforeTheirFirstReadIsUnavailable_NotNoActivity()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent, PortalRoles.SeePii)))
            {
                harness.Source.Status.UserReadFromUtc = new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc);
                harness.Source.Status.UserReadToUtc = Now.AddHours(-1);
                var json = await harness.Json(await harness.Post(new { reason = "userRequest", from = "2026-02-02", to = "2026-02-03", userPrincipalName = "person1@contoso.com" }));

                Assert.AreEqual(ConversationResultStates.Unavailable, (string)json["resultState"]);
                CollectionAssert.Contains(json["coverage"]["reasons"].Select(r => (string)r).ToList(), ConversationCoverageReasons.BeforeRead);
                Assert.AreEqual(2, harness.Source.StatusCalls, "Once before the read and once after it.");
                Assert.AreEqual(7, harness.Source.StatusUserId, "The status read carries the person.");
                Assert.IsNull(harness.Source.StatusFrom,
                    "The read after the page uses only the person's read record, so it passes no dates and the procedure skips the gap sums.");
                Assert.IsNull(harness.Source.StatusTo);

                json = await harness.Json(await harness.Post(new { reason = "userRequest", from = "2026-02-05", to = "2026-02-08", userPrincipalName = "person1@contoso.com" }));
                Assert.AreEqual(ConversationResultStates.NoActivity, (string)json["resultState"], "From their first read on, an empty search is no activity.");
            }
        }

        /// <summary>
        /// A person the importer has no read record for gets "not read" from an empty search instead of "no activity",
        /// however complete the passes over everyone it does read.
        /// </summary>
        [TestMethod]
        public async Task Read_ForAPersonTheImporterHasNotRead_IsUnavailable_WithPersonNotRead()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent, PortalRoles.SeePii)))
            {
                var json = await harness.Json(await harness.Post(new { reason = "userRequest", from = "2026-02-02", to = "2026-02-08", userPrincipalName = "person2@contoso.com" }));

                Assert.AreEqual(ConversationResultStates.Unavailable, (string)json["resultState"]);
                CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.PersonNotRead }, json["coverage"]["reasons"].Select(r => (string)r).ToList());
                Assert.AreEqual(2, harness.Source.StatusCalls);
                Assert.AreEqual(8, harness.Source.StatusUserId);

                json = await harness.Json(await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" }));
                Assert.AreEqual(ConversationResultStates.NoActivity, (string)json["resultState"], "Everyone's coverage stands on the complete passes.");
                Assert.IsNull(harness.Source.StatusUserId);
                Assert.AreEqual(3, harness.Source.StatusCalls, "A read of everyone reads the status once.");
            }
        }

        /// <summary>
        /// A purge deletes a person's read record, then their content, and can do both while their page is read: an empty
        /// page then says nothing about their activity. The record is read again after the page, and coverage rests on
        /// what both reads vouch for (A10). A second read that fails vouches for nothing, and is logged.
        /// </summary>
        [TestMethod]
        public async Task Read_ForAPersonWhoseReadRecordWasRevokedDuringTheRead_IsUnavailable_NotNoActivity()
        {
            await AssertTheSecondStatusReadVouchesForNothing("revoked", s => s.StatusAfterRead = Ready(), null);
            await AssertTheSecondStatusReadVouchesForNothing("second status read failed",
                s => s.StatusAfterReadFailure = new InvalidOperationException("Synthetic status failure."),
                "Conversation content read status after the read failed (unexpected).");

            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent, PortalRoles.SeePii)))
            {
                harness.Source.Status.UserReadFromUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                harness.Source.Status.UserReadToUtc = Now.AddHours(-1);
                var json = await harness.Json(await harness.Post(new { reason = "userRequest", from = "2026-02-02", to = "2026-02-08", userPrincipalName = "person1@contoso.com" }));
                Assert.AreEqual(ConversationResultStates.NoActivity, (string)json["resultState"], "A record that stood throughout still vouches for the period.");
            }
        }

        /// <summary>
        /// The second read vouches for nothing even when it fails with the role refusal that the first status read turns
        /// into an answer. A real SQL error, raised by the configured LocalDB test database.
        /// </summary>
        [TestMethod]
        public async Task Read_WhenTheRoleGuardRefusesTheSecondStatusRead_IsUnavailable_AndLogged()
        {
            var refusal = await LocalDbTestSql.SqlErrorAsync(ConversationContentStore.StatusNotAuthorised);
            await AssertTheSecondStatusReadVouchesForNothing("second status read refused by the role guard",
                s => s.StatusAfterReadFailure = refusal, "Conversation content read status after the read failed (no-content-role).");
        }

        /// <summary>One read of person1's page, with <paramref name="change"/> made to the source first: the period is
        /// unavailable, the status is read twice, and <paramref name="report"/> is the only thing logged.</summary>
        private static async Task AssertTheSecondStatusReadVouchesForNothing(string name, Action<FakeSource> change, string report)
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent, PortalRoles.SeePii)))
            {
                harness.Source.Status.UserReadFromUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                harness.Source.Status.UserReadToUtc = Now.AddHours(-1);
                change(harness.Source);
                var json = await harness.Json(await harness.Post(new { reason = "userRequest", from = "2026-02-02", to = "2026-02-08", userPrincipalName = "person1@contoso.com" }));

                Assert.AreEqual(ConversationResultStates.Unavailable, (string)json["resultState"], name);
                CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.PersonNotRead }, json["coverage"]["reasons"].Select(r => (string)r).ToList(), name);
                Assert.AreEqual(2, harness.Source.StatusCalls, name);
                Assert.AreEqual(1, harness.Source.Reads, name);
                CollectionAssert.AreEqual(report == null ? new string[0] : new[] { report }, harness.Reports, name);
            }
        }

        [TestMethod]
        public async Task Read_WhenTheStoreIsMissingOrThePortalCannotReadIt_SaysWhich()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                harness.Source.Status = new ConversationContentStatus { Installed = false };
                var response = await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" });
                Assert.AreEqual(HttpStatusCode.PreconditionFailed, response.StatusCode);
                Assert.AreEqual(ConversationContentErrors.NotInstalledCode, (string)JObject.Parse(await response.Content.ReadAsStringAsync())["code"]);

                harness.Source.Status = new ConversationContentStatus { Installed = true, CallerIsService = false };
                response = await harness.Post(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" });
                Assert.AreEqual(HttpStatusCode.PreconditionFailed, response.StatusCode);
                Assert.AreEqual(ConversationContentErrors.ServiceRoleMissingCode, (string)JObject.Parse(await response.Content.ReadAsStringAsync())["code"]);
                Assert.AreEqual(0, harness.Source.Reads);
            }
        }

        [TestMethod]
        public async Task Read_AFailure_NeverEchoesItsMessage()
        {
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                harness.Source.ReadFailure = new InvalidOperationException("synthetic failure naming person1@contoso.com and CASE-0001");
                var response = await harness.Post(new { reason = "investigation", caseReference = "CASE-0001", from = "2026-02-02", to = "2026-02-08" });
                var body = await response.Content.ReadAsStringAsync();

                Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode, body);
                Assert.AreEqual(ConversationContentErrors.FailedCode, (string)JObject.Parse(body)["code"]);
                Assert.IsFalse(body.Contains("person1") || body.Contains("CASE-0001"), body);
                Assert.IsTrue(response.Headers.CacheControl.NoStore);
            }
        }

        [TestMethod]
        [DataRow("application/xml")]
        [DataRow("text/xml")]
        public async Task EveryReply_IsJson_EvenToACallerThatPrefersXml(string accept)
        {
            // net10: this host has no XML formatter (CoreJsonOnlyNegotiationTests), as production has none; these
            // replies are JsonResults and must not depend on that either. (main's test host keeps Web API's XML formatter.)
            using (var harness = new Harness(Viewer(PortalRoles.ConversationContent)))
            {
                harness.Source.Result = Page(Row(101, 7, ConversationInteractionKind.Prompt));
                var requests = new Func<HttpRequestMessage>[]
                {
                    () => new HttpRequestMessage(HttpMethod.Get, "api/ConversationContent/status?from=2026-02-02&to=2026-02-08"),
                    () => ReadRequest(new { reason = "investigation", from = "2026-02-02", to = "2026-02-08" }),
                    () => ReadRequest(new { from = "2026-02-02", to = "2026-02-08" }),
                };

                foreach (var build in requests)
                {
                    var request = build();
                    request.Headers.Accept.ParseAdd(accept);
                    var response = await harness.Host.Client.SendAsync(request);
                    var body = await response.Content.ReadAsStringAsync();

                    Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType, $"{request.Method} {request.RequestUri} ({response.StatusCode}): {body}");
                    Assert.IsNotNull(JObject.Parse(body));
                    Assert.IsTrue(response.Headers.CacheControl.NoStore);
                }
            }
        }

        private static HttpRequestMessage ReadRequest(object body) => new HttpRequestMessage(HttpMethod.Post, Read)
        {
            Content = new StringContent(JObject.FromObject(body).ToString(), Encoding.UTF8, "application/json"),
        };

        #endregion

        #region Coverage, cursors and labels

        [TestMethod]
        public void Coverage_JudgesTextAndSummariesSeparately()
        {
            var status = Ready();
            status.SummariesSinceUtc = new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc);
            var coverage = ConversationContentCoverage.Evaluate(status, new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 2, 9, 0, 0, 0, DateTimeKind.Utc), Now);

            Assert.AreEqual(ConversationCoverageStates.Covered, coverage.Text);
            Assert.AreEqual(ConversationCoverageStates.Partial, coverage.Summaries);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.BeforeSummaries }, coverage.Reasons);
        }

        [TestMethod]
        public void Coverage_OfAPeriodPartlyExpired_IsPartial_AndOfOneWhollyBeforeTheRetentionCutoff_NotCovered()
        {
            var status = Ready();
            var partly = ConversationContentCoverage.Evaluate(status, new DateTime(2026, 1, 25, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc), Now);
            Assert.AreEqual(ConversationCoverageStates.Partial, partly.Text);
            CollectionAssert.Contains(partly.Reasons, ConversationCoverageReasons.Expired);

            var wholly = ConversationContentCoverage.Evaluate(status, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 9, 0, 0, 0, DateTimeKind.Utc), Now);
            Assert.AreEqual(ConversationCoverageStates.NotCovered, wholly.Text);
            Assert.AreEqual(ConversationResultStates.Unavailable, ConversationContentCoverage.ResultState(0, wholly));
        }

        [TestMethod]
        public void Coverage_BeforeTheStoreSaysAnything_IsNotCovered()
        {
            var from = new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc);
            var to = new DateTime(2026, 2, 9, 0, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual(ConversationCoverageReasons.NotInstalled, ConversationContentCoverage.Evaluate(new ConversationContentStatus(), from, to, Now).Reasons.Single());
            Assert.AreEqual(ConversationCoverageReasons.ServiceRoleMissing, ConversationContentCoverage.Evaluate(new ConversationContentStatus { Installed = true }, from, to, Now).Reasons.Single());
            Assert.AreEqual(ConversationCoverageReasons.NotRecorded,
                ConversationContentCoverage.Evaluate(new ConversationContentStatus { Installed = true, CallerIsService = true }, from, to, Now).Reasons.Single());
        }

        /// <summary>
        /// A person's coverage stands on their own read record, never on the complete passes: backed-off users and the
        /// per-cycle cap mean a real tenant may rarely complete one (amendment A).
        /// </summary>
        [TestMethod]
        public void Coverage_ForAPerson_StandsOnTheirReadRecord_EvenWithoutACompletePass()
        {
            var status = Ready();
            status.LastCycleUtc = null;
            status.CoveredFromUtc = null;
            status.UserReadFromUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            status.UserReadToUtc = Now.AddHours(-1);

            var person = ConversationContentCoverage.Evaluate(status, Day(2), Day(9), Now, forPerson: true);
            Assert.AreEqual(ConversationCoverageStates.Covered, person.Text);
            Assert.AreEqual(ConversationCoverageStates.Covered, person.Summaries);
            Assert.AreEqual(0, person.Reasons.Count, string.Join(",", person.Reasons));

            var everyone = ConversationContentCoverage.Evaluate(status, Day(2), Day(9), Now);
            Assert.AreEqual(ConversationCoverageStates.NotCovered, everyone.Text, "Everyone's coverage still needs a complete pass.");
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.PendingImport }, everyone.Reasons);
        }

        [TestMethod]
        public void Coverage_ForAPersonWithNoReadRecord_IsNotCovered_WithPersonNotRead()
        {
            var coverage = ConversationContentCoverage.Evaluate(Ready(), Day(2), Day(9), Now, forPerson: true);

            Assert.AreEqual(ConversationCoverageStates.NotCovered, coverage.Text);
            Assert.AreEqual(ConversationCoverageStates.NotCovered, coverage.Summaries);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.PersonNotRead }, coverage.Reasons);
            Assert.AreEqual(ConversationResultStates.Unavailable, ConversationContentCoverage.ResultState(0, coverage));
        }

        [TestMethod]
        public void Coverage_ForAPersonFirstReadAfterThePeriodStarts_IsPartial_WithBeforeRead()
        {
            var status = Ready();
            status.UserReadFromUtc = Day(4);
            status.UserReadToUtc = Now.AddHours(-1);

            var partly = ConversationContentCoverage.Evaluate(status, Day(2), Day(9), Now, forPerson: true);
            Assert.AreEqual(ConversationCoverageStates.Partial, partly.Text);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.BeforeRead }, partly.Reasons);
            Assert.AreEqual(ConversationResultStates.Unavailable, ConversationContentCoverage.ResultState(0, partly));

            var wholly = ConversationContentCoverage.Evaluate(status, Day(2), Day(4), Now, forPerson: true);
            Assert.AreEqual(ConversationCoverageStates.NotCovered, wholly.Text);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.BeforeRead }, wholly.Reasons);
        }

        /// <summary>A person no longer read (they left the scope) is covered up to their last read and no further.</summary>
        [TestMethod]
        public void Coverage_ForAPersonLastReadBeforeThePeriodEnds_IsPendingImportAfterThatRead()
        {
            var status = Ready();
            status.UserReadFromUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            status.UserReadToUtc = Day(5);

            var partly = ConversationContentCoverage.Evaluate(status, Day(2), Day(9), Now, forPerson: true);
            Assert.AreEqual(ConversationCoverageStates.Partial, partly.Text);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.PendingImport }, partly.Reasons);

            var after = ConversationContentCoverage.Evaluate(status, Day(6), Day(9), Now, forPerson: true);
            Assert.AreEqual(ConversationCoverageStates.NotCovered, after.Text);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.PendingImport }, after.Reasons);
        }

        /// <summary>
        /// Everyone's coverage starts where the latest complete pass's people were all read from, and says nothing while
        /// no pass has said where that is.
        /// </summary>
        [TestMethod]
        public void Coverage_ForEveryone_IsBoundByWhereTheLatestCompletePassReadFrom()
        {
            var status = Ready();
            status.CoveredFromUtc = Day(4);
            var partly = ConversationContentCoverage.Evaluate(status, Day(2), Day(9), Now);
            Assert.AreEqual(ConversationCoverageStates.Partial, partly.Text);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.BeforeRead }, partly.Reasons);

            status.CoveredFromUtc = null;
            var unknown = ConversationContentCoverage.Evaluate(status, Day(2), Day(9), Now);
            Assert.AreEqual(ConversationCoverageStates.NotCovered, unknown.Text);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.PendingImport }, unknown.Reasons);
        }

        /// <summary>
        /// Expiry can delete content between the status read and the audited read, so a read is judged against the later of
        /// the status's floor and the one the read reports, never the status's alone, and an earlier read floor changes
        /// nothing (R4-1).
        /// </summary>
        [TestMethod]
        public void Coverage_StandsOnTheLaterOfTheStatusFloorAndTheReadFloor()
        {
            var status = Ready();
            var raised = ConversationContentCoverage.Evaluate(status, Day(2), Day(9), Now, readRetainedFromUtc: Day(5));
            Assert.AreEqual(ConversationCoverageStates.Partial, raised.Text);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.Expired }, raised.Reasons);
            Assert.AreEqual(ConversationResultStates.Unavailable, ConversationContentCoverage.ResultState(0, raised));

            status.UserReadFromUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            status.UserReadToUtc = Now.AddHours(-1);
            var person = ConversationContentCoverage.Evaluate(status, Day(2), Day(4), Now, forPerson: true, readRetainedFromUtc: Now.AddMinutes(-1));
            Assert.AreEqual(ConversationCoverageStates.NotCovered, person.Text, "All content deleted after the status was read.");
            CollectionAssert.Contains(person.Reasons, ConversationCoverageReasons.Expired);
            Assert.AreEqual(ConversationResultStates.Unavailable, ConversationContentCoverage.ResultState(0, person));

            var earlier = ConversationContentCoverage.Evaluate(Ready(), Day(2), Day(9), Now, readRetainedFromUtc: Now.AddDays(-40));
            Assert.AreEqual(ConversationCoverageStates.Covered, earlier.Text, "The status's own floor still applies.");
            Assert.AreEqual(ConversationResultStates.NoActivity, ConversationContentCoverage.ResultState(0, earlier));
        }

        /// <summary>
        /// A person's read is judged on what the read records before and after it both vouch for: the later start and the
        /// earlier end, and nothing when either is gone or they no longer meet (A10).
        /// </summary>
        [TestMethod]
        public void Coverage_IntersectsAPersonsReadRecords_FromBeforeAndAfterTheRead()
        {
            var cases = new (string Name, DateTime? SecondFrom, DateTime? SecondTo, DateTime? From, DateTime? To)[]
            {
                ("overlap", Day(3), Day(12), Day(3), Day(10)),
                ("second absent", null, null, null, null),
                ("second ends missing", Day(1), null, null, null),
                ("second extended", Day(1), Day(12), Day(1), Day(10)),
                ("second restarted later", Day(5), Day(11), Day(5), Day(10)),
                ("disjoint", Day(11), Day(12), null, null),
                ("restarted where the first ended", Day(10), Day(12), null, null),
            };

            foreach (var c in cases)
            {
                var met = ConversationContentCoverage.TryIntersectReadRecords(Day(1), Day(10), c.SecondFrom, c.SecondTo, out var from, out var to);
                Assert.AreEqual(c.From.HasValue, met, c.Name);
                if (!met) continue;
                Assert.AreEqual(c.From.Value, from, c.Name);
                Assert.AreEqual(c.To.Value, to, c.Name);
            }

            Assert.IsFalse(ConversationContentCoverage.TryIntersectReadRecords(null, null, Day(1), Day(10), out _, out _), "first absent");
        }

        [TestMethod]
        public void Coverage_ForAPerson_RestsOnTheRecordAfterTheReadToo()
        {
            var status = Ready();
            status.UserReadFromUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            status.UserReadToUtc = Now.AddHours(-1);

            var unchanged = ConversationContentCoverage.Evaluate(status, Day(2), Day(9), Now, forPerson: true, personStatusAfterRead: status);
            Assert.AreEqual(ConversationCoverageStates.Covered, unchanged.Text);

            var restarted = Ready();
            restarted.UserReadFromUtc = Day(5);
            restarted.UserReadToUtc = Now.AddMinutes(-1);
            var shrunk = ConversationContentCoverage.Evaluate(status, Day(2), Day(9), Now, forPerson: true, personStatusAfterRead: restarted);
            Assert.AreEqual(ConversationCoverageStates.Partial, shrunk.Text);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.BeforeRead }, shrunk.Reasons);

            var revoked = ConversationContentCoverage.Evaluate(status, Day(2), Day(9), Now, forPerson: true, personStatusAfterRead: new ConversationContentStatus());
            Assert.AreEqual(ConversationCoverageStates.NotCovered, revoked.Text);
            CollectionAssert.AreEqual(new[] { ConversationCoverageReasons.PersonNotRead }, revoked.Reasons);
            Assert.AreEqual(ConversationResultStates.Unavailable, ConversationContentCoverage.ResultState(0, revoked));

            var everyone = ConversationContentCoverage.Evaluate(Ready(), Day(2), Day(9), Now, personStatusAfterRead: new ConversationContentStatus());
            Assert.AreEqual(ConversationCoverageStates.Covered, everyone.Text, "Everyone's coverage does not rest on a person's record.");
        }

        private static DateTime Day(int february) => new DateTime(2026, 2, february, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public void Cursors_RoundTrip_AndAnythingElseIsRefused()
        {
            var created = new DateTime(2026, 2, 3, 10, 11, 12, 133, DateTimeKind.Utc);
            Assert.IsTrue(ConversationCursor.TryParse(ConversationCursor.Format(created, 12345), out var at, out var id));
            Assert.AreEqual(created, at);
            Assert.AreEqual(12345, id);

            Assert.IsTrue(ConversationCursor.TryParse(null, out at, out id));
            Assert.IsNull(at);
            Assert.IsNull(id);

            foreach (var bad in new[] { "1.2.3", "-5.1", "5.-1", "5.0", "abc.1", "99999999999999999999.1", "5", "5.1" })
            {
                Assert.IsFalse(ConversationCursor.TryParse(bad, out _, out _), bad);
            }

            // The store binds the cursor as a SQL Server datetime, whose last value is 9999-12-31 23:59:59.997.
            var last = new DateTime(9999, 12, 31, 23, 59, 59, 997, DateTimeKind.Utc);
            Assert.IsTrue(ConversationCursor.TryParse(ConversationCursor.Format(last, 1), out at, out _));
            Assert.AreEqual(last, at);
            Assert.IsFalse(ConversationCursor.TryParse(ConversationCursor.Format(last.AddTicks(1), 1), out _, out _));
            Assert.IsFalse(ConversationCursor.TryParse(ConversationCursor.Format(DateTime.MaxValue, 1), out _, out _));
        }

        [TestMethod]
        public void Pseudonyms_AreStableUnderOneKey_AndUnlinkableAcrossKeys()
        {
            var keyA = Enumerable.Repeat((byte)1, 32).ToArray();
            var keyB = Enumerable.Repeat((byte)2, 32).ToArray();

            Assert.AreEqual(ConversationPseudonyms.For(7, keyA), ConversationPseudonyms.For(7, keyA));
            Assert.AreNotEqual(ConversationPseudonyms.For(7, keyA), ConversationPseudonyms.For(8, keyA));
            Assert.AreNotEqual(ConversationPseudonyms.For(7, keyA), ConversationPseudonyms.For(7, keyB));
            Assert.AreEqual(ConversationPseudonyms.For(7), ConversationPseudonyms.For(7));
        }

        /// <summary>
        /// Labels keep 64 bits of the hash. Under an all-zero key these two ids share their first 32 bits, so with the
        /// old 8-character label two different people were shown as the same person.
        /// </summary>
        [TestMethod]
        public void Pseudonyms_KeepEnoughOfTheHashThatTwoPeopleDoNotShareALabel()
        {
            var zeroKey = new byte[32];

            var first = ConversationPseudonyms.For(45386, zeroKey);
            var second = ConversationPseudonyms.For(55630, zeroKey);

            Assert.AreNotEqual(first, second);
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(first, "^[0-9a-f]{16}$"), first);
        }

        /// <summary>
        /// The person search finds a user through the unique index on <c>users.user_name</c>, a <c>varchar(250)</c>. An
        /// <c>nvarchar</c> parameter makes SQL Server convert the column, and under a SQL collation (the Azure SQL Database
        /// default) that scans the index instead of seeking it. A name longer than the column can't be anyone's, and must
        /// not be cut down to a name that is.
        /// </summary>
        [TestMethod]
        public async Task PersonSearch_SeeksTheUserNameIndex_AndNeverMatchesACutDownName()
        {
            using (var db = ScratchDatabase.Create("personsearch", "SQL_Latin1_General_CP1_CI_AS"))
            {
                var longName = new string('a', SqlConversationContentSource.UserNameMaxLength - "@contoso.com".Length) + "@contoso.com";
                db.Execute(@"
CREATE TABLE dbo.users (id int IDENTITY PRIMARY KEY, user_name varchar(250) NOT NULL);
CREATE UNIQUE NONCLUSTERED INDEX IX_users ON dbo.users (user_name);
WITH n AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b)
INSERT dbo.users (user_name) SELECT 'person' + RIGHT('0000' + CAST(i AS varchar(4)), 4) + '@contoso.com' FROM n ORDER BY i;
INSERT dbo.users (user_name) VALUES ('" + longName + "');");
                var source = new SqlConversationContentSource(db.ConnectionString);

                Assert.AreEqual(1500, await source.FindUserIdAsync("person1500@contoso.com", CancellationToken.None));
                Assert.AreEqual(1500, await source.FindUserIdAsync("PERSON1500@CONTOSO.COM", CancellationToken.None));
                Assert.IsNull(await source.FindUserIdAsync("nobody@contoso.com", CancellationToken.None));
                Assert.AreEqual(2001, await source.FindUserIdAsync(longName, CancellationToken.None));
                Assert.IsNull(await source.FindUserIdAsync(longName + "b", CancellationToken.None),
                    "A name one character longer than users.user_name allows is nobody's, not the user it starts with.");

                // dm_exec_sql_text has no dbid for a prepared statement, so the plan's own dbid attribute picks this database.
                var cached = (string)db.Scalar(@"
SELECT TOP (1) LEFT(t.text, 30) + N'|' + CAST(p.query_plan AS nvarchar(max))
FROM sys.dm_exec_query_stats AS s
CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS t
CROSS APPLY sys.dm_exec_query_plan(s.plan_handle) AS p
CROSS APPLY sys.dm_exec_plan_attributes(s.plan_handle) AS a
WHERE a.attribute = N'dbid' AND CONVERT(int, a.value) = DB_ID()
  AND t.text LIKE N'%FROM dbo.users WHERE user_name = @upn%' AND t.text NOT LIKE N'%dm[_]exec%';");
                Assert.IsNotNull(cached, "The lookup's plan should be in the plan cache.");
                StringAssert.Contains(cached, "PhysicalOp=\"Index Seek\"", cached);
                StringAssert.Contains(cached, "Index=\"[IX_users]\"", cached);
                Assert.IsFalse(cached.Contains("Index Scan\""), "The lookup must seek IX_users, not scan it: " + cached);
                StringAssert.StartsWith(cached, "(@upn varchar(250))", "The name must be sent in the column's own type.");
            }
        }

        #endregion

        #region Harness

        internal static IPrincipal Viewer(params string[] roles)
        {
            var identity = new ClaimsIdentity("synthetic-test");
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, "synthetic-portal-user"));
            identity.AddClaim(new Claim(PortalViewer.ObjectIdClaimType, ViewerObjectId.ToString()));
            identity.AddClaim(new Claim(ClaimTypes.Upn, ViewerUpn));
            foreach (var role in roles) identity.AddClaim(new Claim("roles", role));
            return new ClaimsPrincipal(identity);
        }

        private static ConversationContentStatus Ready() => new ConversationContentStatus
        {
            Installed = true,
            StateRecorded = true,
            CallerIsService = true,
            FullCaptureEnabled = true,
            FullCaptureSinceUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            SummariesEnabled = true,
            SummariesSinceUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            RetentionDays = 30,
            RetainedFromUtc = Now.AddDays(-30),
            LastCycleUtc = Now.AddHours(-1),
            CoveredFromUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            PeriodBodyGapItems = 0,
            PeriodSummaryGapItems = 0,
        };

        private static DateTime Created(int interactionId) => new DateTime(2026, 2, 3, 9, 0, 0, DateTimeKind.Utc).AddMinutes(interactionId);

        private static ConversationContentRow Row(int interactionId, int userId, ConversationInteractionKind kind) => new ConversationContentRow
        {
            InteractionId = interactionId,
            CreatedUtc = Created(interactionId),
            UserId = userId,
            SessionId = 1,
            Kind = kind,
            BodyFormat = ConversationContentFormat.Text,
            BodyCharCount = 20,
            BodyText = "Synthetic Contoso text",
        };

        private static ConversationReadResult Page(params ConversationContentRow[] rows) =>
            new ConversationReadResult { AuditId = 42, Rows = rows.ToList() };

        private sealed class Harness : IDisposable
        {
            internal Harness(IPrincipal viewer, PortalAccessPolicy policy = null)
            {
                Host = new PortalTestHost(
                    new[] { typeof(ConversationContentAPIController) },
                    viewer,
                    policy ?? PortalAccessPolicy.Enforcing,
                    _ => new ConversationContentAPIController(() => Source, () => Now, (ex, context) => Reports.Add(ex.Message)));
            }

            internal FakeSource Source { get; } = new FakeSource();

            /// <summary>What the controller sent to Application Insights.</summary>
            internal List<string> Reports { get; } = new List<string>();

            internal PortalTestHost Host { get; }

            internal Task<HttpResponseMessage> Post(object body) =>
                Host.Client.PostAsync(Read, new StringContent(JObject.FromObject(body).ToString(), Encoding.UTF8, "application/json"));

            internal async Task<JObject> Json(HttpResponseMessage response)
            {
                var body = await response.Content.ReadAsStringAsync();
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
                Assert.IsTrue(response.Headers.CacheControl.NoStore, "Conversation content must never be stored by a browser or a proxy.");
                return JObject.Parse(body);
            }

            public void Dispose() => Host.Dispose();
        }

        private sealed class FakeSource : IConversationContentSource
        {
            internal ConversationContentStatus Status { get; set; } = Ready();
            /// <summary>When set, the status read once the page has been read: what a purge during the read leaves.</summary>
            internal ConversationContentStatus StatusAfterRead { get; set; }
            internal Exception StatusAfterReadFailure { get; set; }
            internal ConversationReadResult Result { get; set; } = Page();
            internal Exception ReadFailure { get; set; }
            internal ConversationReadRequest LastRequest { get; private set; }
            internal int Reads { get; private set; }
            internal int StatusCalls { get; private set; }
            internal int UserLookups { get; private set; }
            internal int NameLookups { get; private set; }
            internal DateTime? StatusFrom { get; private set; }
            internal DateTime? StatusTo { get; private set; }
            internal int? StatusUserId { get; private set; }

            private readonly Dictionary<string, int> _users = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["person1@contoso.com"] = 7,
                ["person2@contoso.com"] = 8,
            };

            public Task<ConversationContentStatus> GetStatusAsync(DateTime? fromUtc, DateTime? toUtc, int? userId, CancellationToken cancellationToken)
            {
                StatusCalls++;
                StatusFrom = fromUtc;
                StatusTo = toUtc;
                StatusUserId = userId;
                if (Reads > 0 && StatusAfterReadFailure != null) throw StatusAfterReadFailure;
                return Task.FromResult(Reads > 0 && StatusAfterRead != null ? StatusAfterRead : Status);
            }

            public Task<ConversationReadResult> ReadAsync(ConversationReadRequest request, CancellationToken cancellationToken)
            {
                Reads++;
                LastRequest = request;
                if (ReadFailure != null) throw ReadFailure;
                return Task.FromResult(Result);
            }

            public Task<int?> FindUserIdAsync(string userPrincipalName, CancellationToken cancellationToken)
            {
                UserLookups++;
                return Task.FromResult(_users.TryGetValue(userPrincipalName, out var id) ? id : (int?)null);
            }

            public Task<IReadOnlyDictionary<int, string>> UserPrincipalNamesAsync(IReadOnlyCollection<int> userIds, CancellationToken cancellationToken)
            {
                NameLookups++;
                IReadOnlyDictionary<int, string> names = _users.Where(u => userIds.Contains(u.Value)).ToDictionary(u => u.Value, u => u.Key);
                return Task.FromResult(names);
            }
        }

        #endregion
    }
}
