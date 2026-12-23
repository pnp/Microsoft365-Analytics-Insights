extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.ConversationContent;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    public partial class ConversationContentMigrationScriptTests
    {
        private const string VisibleKeywordId = "202612190930001_MatchRenderedConversationWords";
        private const string TeamsReplayPredecessorId = "202612190910001_AddTeamsChannelReplayProtection";

        private static void UpgradeTeamsReplayPredecessor(ScratchDatabase db)
        {
            db.ExecuteScript(KeywordScript(TeamsReplayPredecessorId), quotedIdentifierOn: false);
        }

        private static ScratchDatabase VisibleKeywordPredecessor()
        {
            var db = ThreadsDatabase();
            try
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                UpgradeThreadPaging(db);
                UpgradeKeywordPaging(db);
                db.ExecuteScript(KeywordScript(CandidatePagingId), quotedIdentifierOn: false);
                db.Execute(@"CREATE TABLE dbo.teams_channels (id int NOT NULL PRIMARY KEY);
CREATE TABLE dbo.teams_user_channel_reactions (id int NOT NULL PRIMARY KEY);");
                UpgradeTeamsReplayPredecessor(db);
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        [TestMethod]
        public void KeywordVisible_RecoversEncodedWordsButNeverCertifiesHiddenText()
        {
            using (var db = VisibleKeywordPredecessor())
            {
                var now = DateTime.UtcNow.AddMinutes(-5);
                var html = AddKeywordBody(db, "visible-html", now.AddSeconds(-1), ConversationContentFormat.Html,
                    "<p>It&#39;s the <b>quarter</b>ly&nbsp;fore<b>cast</b> &#x1f680;</p>");
                var json = AddKeywordBody(db, "visible-json", now.AddSeconds(-2), ConversationContentFormat.Envelope,
                    @"{""v"":1,""body"":{""contentType"":""text"",""content"":""contoso\/sample \u039Aαλημέρα \uD83D\uDE80""}}");
                var card = AddKeywordBody(db, "visible-card", now.AddSeconds(-3), ConversationContentFormat.Envelope,
                    @"{""v"":1,""body"":{""contentType"":""html"",""content"":""<p><attachment id=\""a\""></attachment></p>""},""attachments"":[{""attachmentId"":""a"",""contentType"":""application/vnd.microsoft.card.adaptive"",""name"":""hidden card label"",""content"":""{\""type\"":\""TextBlock\"",\""id\"":\""MessageTextField\"",\""text\"":\""\\u0394ελτίο καιρός\\/μέλλον\""}""}]}");
                AddKeywordBody(db, "visible-hidden", now, ConversationContentFormat.Html,
                    "<style>nothing visible here</style><p title=\"quarterly forecast\">Synthetic decoy</p>");
                var cases = new[]
                {
                    (Search: "it's", Text: "It's", Id: html),
                    (Search: "quarterly forecast", Text: "quarterly forecast", Id: html),
                    (Search: "forecast 🚀", Text: "forecast 🚀", Id: html),
                    (Search: "contoso/sample", Text: "contoso/sample", Id: json),
                    (Search: "καλημερα", Text: "Καλημέρα", Id: json),
                    (Search: "Καλημέρα 🚀", Text: "Καλημέρα 🚀", Id: json),
                    (Search: "δελτιο καιρος/μελλον", Text: "Δελτίο καιρός/μέλλον", Id: card)
                };
                ConversationThreadListResult Search(string term, bool portal) => ListThreads(db, r =>
                {
                    r.ReasonCode = portal ? 0 : ConversationReadReason.Investigation;
                    r.FromUtc = now.AddSeconds(-4);
                    r.ToUtc = now.AddSeconds(1);
                    r.Search = term;
                    r.UserId = 2;
                    r.App = "BizChat";
                });
                foreach (var item in cases)
                    Assert.AreEqual(0, ConversationThreadText.Threads(Search(item.Search, true), item.Search, null).Count,
                        "The predecessor cannot find " + item.Search);
                var beforeDirect = cases.Select(item => string.Join(",", Search(item.Search, false).Matches.Select(m => m.InteractionId))).ToArray();

                db.ExecuteScript(KeywordScript(VisibleKeywordId), quotedIdentifierOn: false);

                foreach (var item in cases)
                {
                    var page = Search(item.Search, true);
                    var match = ConversationThreadText.Threads(page, item.Search, null).Single().Match;
                    Assert.AreEqual(ConversationInteractionId.ToWire(item.Id), match.InteractionId, item.Search);
                    Assert.AreEqual(item.Text, match.Text, item.Search);
                    Assert.IsFalse(page.Matches.Single(m => m.InteractionId == item.Id).Certain);
                }
                Assert.AreEqual(0, ConversationThreadText.Threads(Search("hidden card label", true), "hidden card label", null).Count);
                Assert.AreEqual(0, ConversationThreadText.Threads(Search("nothing visible", true), "nothing visible", null).Count);
                CollectionAssert.AreEqual(beforeDirect,
                    cases.Select(item => string.Join(",", Search(item.Search, false).Matches.Select(m => m.InteractionId))).ToArray(),
                    "Direct SQL still searches the stored encoding, rather than marking fallback candidates as matches.");
                var args = Args("reason_code", 0, "search", "contoso/sample", "from_utc", now.AddSeconds(-4), "to_utc", now.AddSeconds(1),
                    "candidate_stream", true);
                var raw = ListThreadsRaw(db, args, "u_reader");
                Assert.AreEqual(0, raw.Number, raw.Message);
                Assert.AreEqual(0, raw.Tables[1].Rows.Count, "An explicit raw streaming caller also keeps its SQL search semantics.");
                args["candidate_stream"] = null;
                Assert.AreEqual(ConversationContentStore.NotAReader, ListThreadsRaw(db, args, "u_writer").Number);
            }
        }

        [TestMethod]
        public void KeywordVisible_BudgetsDecompressedOriginals_AndDoesNotSkipTheNextCandidate()
        {
            using (var db = VisibleKeywordPredecessor())
            {
                db.ExecuteScript(KeywordScript(VisibleKeywordId), quotedIdentifierOn: false);
                var now = DateTime.UtcNow.AddMinutes(-5);
                var big = "<p>" + new string('x', 4000000 - 7) + "</p>";
                var newest = AddKeywordBody(db, "visible-big-one", now, ConversationContentFormat.Html, big);
                var tied = AddKeywordBody(db, "visible-big-two", now, ConversationContentFormat.Html, big);
                var older = AddKeywordBody(db, "visible-big-next", now.AddSeconds(-1), ConversationContentFormat.Html,
                    "<p>contoso <b>needle</b></p>");
                Action<ConversationThreadListRequest> scope = r =>
                {
                    r.ReasonCode = 0;
                    r.FromUtc = now.AddSeconds(-2);
                    r.ToUtc = now.AddSeconds(1);
                    r.Search = "contoso needle";
                    r.UserId = 2;
                    r.App = "BizChat";
                };
                var first = ListThreads(db, scope);
                CollectionAssert.AreEqual(new[] { tied, newest }, first.Matches.Select(m => m.InteractionId).ToArray());
                Assert.AreEqual(16000000L, first.Matches.Sum(m => m.BodyText.Length * 2L),
                    "The budget is decompressed UTF-16 bytes, not compressed length or the intentionally understated char_count.");
                Assert.IsTrue(first.MoreAvailable);
                Assert.AreEqual(newest, first.ResumeAfterInteractionId);
                Assert.AreEqual(2, first.Scanned);
                var next = ListThreads(db, r =>
                {
                    scope(r);
                    r.AfterCreatedUtc = first.ResumeAfterCreatedUtc;
                    r.AfterInteractionId = first.ResumeAfterInteractionId;
                    r.CaptureVersion = first.CaptureVersion;
                });
                Assert.AreEqual(ConversationInteractionId.ToWire(older), ConversationThreadText.Threads(next, "contoso needle", null).Single().Match.InteractionId);
                Assert.IsFalse(next.MoreAvailable);
            }
        }

        [TestMethod]
        public async Task KeywordVisible_EmptyApiPageKeepsItsCursorThroughBackdatedCaptureAndExpiry()
        {
            using (var db = VisibleKeywordPredecessor())
            {
                db.ExecuteScript(KeywordScript(VisibleKeywordId), quotedIdentifierOn: false);
                var now = DateTime.UtcNow;
                var at = now.AddHours(-1);
                var older = AddKeywordBody(db, "visible-api-found", at, ConversationContentFormat.Html, "<p>contoso&nbsp;needle</p>");
                AddKeywordBody(db, "visible-api-other-app", at.AddSeconds(-1), ConversationContentFormat.Html,
                    "<p>contoso&nbsp;needle</p>", app: 2);
                AddKeywordBody(db, "visible-api-malformed", at.AddSeconds(3), ConversationContentFormat.Html, "<p>Unrelated <b>note</p>");
                // The visible match is on the next page although all 129 candidates belong to the same thread.
                db.Execute(@"
DECLARE @at datetime = (SELECT created_utc FROM dbo.copilot_interactions WHERE graph_interaction_id = N'visible-api-found');
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, interaction_type_id, app_class_id, created_utc)
SELECT TOP (127) CONCAT(N'visible-decoy-', object_id), 6, 2, 2, 3, DATEADD(SECOND, 2, @at)
FROM sys.all_objects ORDER BY object_id;
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT id, created_utc, 2, 2, 50, COMPRESS(N'<p title=""contoso needle"">Not a match</p>')
FROM dbo.copilot_interactions WHERE graph_interaction_id LIKE N'visible-decoy-%';");
                var source = new SqlConversationContentSource(db.ConnectionString);
                using (var host = new PortalTestHost(new[] { typeof(ConversationContentAPIController) },
                    ConversationContentApiTests.Viewer(PortalRoles.ConversationContent), PortalAccessPolicy.Enforcing,
                    _ => new ConversationContentAPIController(() => source, () => now)))
                {
                    async Task<JObject> Search(string after = null)
                    {
                        var request = new JObject
                        {
                            ["from"] = now.AddDays(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            ["to"] = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            ["search"] = "contoso needle",
                            ["app"] = "BizChat",
                            ["cursor"] = after,
                        };
                        using (var response = await host.Client.PostAsync("api/ConversationContent/threads",
                            new StringContent(request.ToString(), Encoding.UTF8, "application/json")))
                        {
                            var payload = await response.Content.ReadAsStringAsync();
                            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, payload);
                            Assert.IsTrue(response.Headers.CacheControl.NoStore);
                            return JObject.Parse(payload);
                        }
                    }

                    var first = await Search();
                    Assert.AreEqual("unavailable", (string)first["resultState"]);
                    Assert.AreEqual(0, ((JArray)first["threads"]).Count);
                    Assert.AreEqual(128, (int)first["scanned"]);
                    Assert.IsTrue((bool)first["moreAvailable"]);
                    var cursor = (string)first["nextCursor"];
                    Assert.IsTrue(ConversationCursor.TryParseList(cursor, out _, out _, out var version));
                    Assert.IsNotNull(version);

                    db.Execute(@"
DECLARE @at datetime = (SELECT DATEADD(SECOND, 1, created_utc) FROM dbo.copilot_interactions WHERE graph_interaction_id = N'visible-api-found');
UPDATE conversation_content.capture_state SET full_capture_since_utc = DATEADD(DAY, -1, GETUTCDATE());
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, interaction_type_id, app_class_id, created_utc)
VALUES (N'visible-api-late', 7, 2, 2, 3, @at);
DECLARE @bodies conversation_content.interaction_body_list;
INSERT @bodies (interaction_id, graph_created_utc, content_format, char_count, body)
VALUES (SCOPE_IDENTITY(), @at, 2, 25, COMPRESS(N'<p>contoso&nbsp;needle</p>'));
DECLARE @captured int;
EXEC conversation_content.capture_interaction_bodies @bodies, @captured OUTPUT;
IF @captured <> 1 THROW 50000, N'The backdated test body was not captured.', 1;");
                    var next = await Search(cursor);
                    var thread = ((JArray)next["threads"]).Single();
                    Assert.AreEqual(ConversationInteractionId.ToWire(older), (string)thread["match"]["interactionId"], "The newer, backdated capture is not in this search.");
                    Assert.AreEqual("contoso needle", (string)thread["match"]["text"]);
                    Assert.IsNull((string)thread["userPrincipalName"]);
                    Assert.IsFalse((bool)next["moreAvailable"]);
                    Assert.IsNull((string)next["nextCursor"]);

                    db.Execute("DELETE dbo.copilot_interactions WHERE graph_interaction_id = N'visible-api-found';");
                    Assert.AreEqual(0, ((JArray)(await Search(cursor))["threads"]).Count,
                        "Deleting the interaction also removes its retained searchable body.");

                    db.Execute("EXEC conversation_content.expire_content @retention_days = 0;");
                    var expired = await Search();
                    Assert.AreEqual("unavailable", (string)expired["resultState"]);
                    Assert.AreEqual(0, ((JArray)expired["threads"]).Count, "A cursor cannot recover expired originals.");
                }
            }
        }

        private static long AddKeywordBody(ScratchDatabase db, string graphId, DateTime at, ConversationContentFormat format,
            string body, int session = 6, int app = 3)
        {
            using (var connection = new SqlConnection(db.ConnectionString))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, interaction_type_id, app_class_id, created_utc)
VALUES (@graph, @session, 2, 2, @app, @at);
DECLARE @id bigint = SCOPE_IDENTITY();
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
VALUES (@id, @at, 2, @format, 1, COMPRESS(@body));
SELECT @id;";
                command.Parameters.Add("@graph", SqlDbType.NVarChar, 100).Value = graphId;
                command.Parameters.Add("@session", SqlDbType.Int).Value = session;
                command.Parameters.Add("@app", SqlDbType.Int).Value = app;
                command.Parameters.Add("@at", SqlDbType.DateTime).Value = at;
                command.Parameters.Add("@format", SqlDbType.TinyInt).Value = (byte)format;
                command.Parameters.Add("@body", SqlDbType.NVarChar, -1).Value = body;
                connection.Open();
                return (long)command.ExecuteScalar();
            }
        }
    }
}
