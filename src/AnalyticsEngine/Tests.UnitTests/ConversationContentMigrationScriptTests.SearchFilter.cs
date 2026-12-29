extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent;
using Common.Entities.ConversationContent;
using Common.Entities.Migrations;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    public partial class ConversationContentMigrationScriptTests
    {
        [TestMethod]
        public async Task SearchFilters_PreserveVerifiedMatchesAcrossTiesPagesAndFormats()
        {
            using (var db = ScratchDatabase.CreateMigrated("SearchEquivalence"))
            {
                db.Execute(@"
INSERT dbo.users (user_name) VALUES (N'person@contoso.com');
INSERT dbo.copilot_interaction_sessions (session_ref, user_id) VALUES (N'first',1),(N'second',1),(N'third',1);
INSERT dbo.copilot_interaction_types (name) VALUES (N'aiResponse');
INSERT dbo.copilot_interaction_app_classes (name) VALUES (N'BizChat');
INSERT conversation_content.capture_state (singleton, full_capture_enabled, summaries_enabled, retention_days, full_capture_since_utc)
VALUES (1,1,1,30,DATEADD(DAY,-2,GETUTCDATE()));
DECLARE @at datetime = DATEADD(HOUR,-1,GETUTCDATE());
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, created_utc, interaction_type_id, app_class_id,
 body_char_count, body_word_count, attachment_count, link_count, mention_count, context_count)
SELECT CONCAT(N'synthetic-', n), s, 1, @at, 1, 1, 0, 0, 0, 0, 0, 0
FROM (VALUES (1,1),(2,2),(3,1),(4,3),(5,1),(6,2),(7,3),(8,3),(9,2)) x(n,s) ORDER BY n;
INSERT conversation_content.response_summaries (interaction_id, created_utc, outcome, summary, model_deployment)
VALUES (6,@at,1,N'Quarterly forecast in summary',N'contoso');");
                var created = (DateTime)db.Scalar("SELECT MIN(created_utc) FROM dbo.copilot_interactions");
                InteractionBodyRow Body(long id, ConversationContentFormat format, string original) => new InteractionBodyRow
                {
                    InteractionId = id, Format = format, CreatedUtc = created, CharCount = original.Length,
                    Body = ConversationContentCodec.Compress(original), SearchFilter = ConversationSearchFilter.Create(format, original)
                };
                var bodies = new[]
                {
                    Body(1, ConversationContentFormat.Text, "quarterly forecast older duplicate"),
                    Body(2, ConversationContentFormat.Html, "<p>Résumé Καλημέρα</p>"),
                    Body(3, ConversationContentFormat.Html, "<p>quar<b>ter</b>ly&nbsp;fore&#99;ast</p>"),
                    Body(4, ConversationContentFormat.Envelope,
                        @"{""v"":1,""body"":{""contentType"":""text"",""content"":""\u0071uarterly forecast""}}"),
                    Body(5, ConversationContentFormat.Html, "<p title=\"hidden term\">decoy</p>"),
                    Body(6, ConversationContentFormat.Html, "<p>other</p>"),
                    Body(7, ConversationContentFormat.Text, "a\u0870b"),
                    Body(8, ConversationContentFormat.Envelope,
                        @"{""v"":1,""body"":{""contentType"":""html"",""content"":""<attachment id=\""a\""></attachment>""},""attachments"":[{""attachmentId"":""a"",""contentType"":""application/vnd.microsoft.card.adaptive"",""content"":""{\""type\"":\""TextBlock\"",\""id\"":\""MessageTextField\"",\""text\"":\""card \\u006eeedle\""}""}]}"),
                    Body(9, ConversationContentFormat.Text, new string('x', 33000) + " legacy")
                };
                db.Execute(WidenCopilotInteractionIds.CaptureBodies_Sql);
                Assert.AreEqual(1, await ConversationContentStore.CaptureBodiesAsync(db.ConnectionString, bodies.Take(1).ToList()),
                    "An upgraded importer can still send a batch to the old procedure.");
                db.Execute(FilterConversationSearch.CaptureBodies_Sql);
                Assert.AreEqual(1, await ConversationContentStore.CaptureBodiesAsync(db.ConnectionString, bodies.Skip(1).Take(1).ToList()),
                    "A batch without filters uses SQL Server's implicit empty table parameter.");
                Assert.AreEqual(7, await ConversationContentStore.CaptureBodiesAsync(db.ConnectionString, bodies.Skip(2).ToList()));
                // The bounded renderer can time out (including on cold start); that row must use the old path.
                CollectionAssert.AreEquivalent(bodies.Skip(1).Where(b => b.SearchFilter != null).Select(b => b.InteractionId).ToArray(),
                    ThreadsQuery(db, "SELECT interaction_id FROM conversation_content.interaction_bodies WHERE search_filter_v1 IS NOT NULL")
                        .Rows.Cast<System.Data.DataRow>().Select(r => (long)r[0]).ToArray());

                string[] ReadAll(string term)
                {
                    var seen = new HashSet<int>();
                    var results = new List<string>();
                    ConversationThreadListResult page = null;
                    do
                    {
                        var previous = page;
                        page = ListThreads(db, r =>
                        {
                            r.ReasonCode = 0;
                            r.Search = term;
                            r.App = "BizChat";
                            r.UserId = 1;
                            r.MaxScanned = 2;
                            r.AfterCreatedUtc = previous?.ResumeAfterCreatedUtc;
                            r.AfterInteractionId = previous?.ResumeAfterInteractionId;
                            r.CaptureVersion = previous?.CaptureVersion;
                        });
                        Assert.IsTrue(!page.MoreAvailable || page.Scanned == 2);
                        if (previous != null) Assert.AreEqual(previous.CaptureVersion, page.CaptureVersion);
                        foreach (var row in ConversationThreadText.Threads(page, term, null, "BizChat"))
                            if (seen.Add(row.ConversationId))
                                results.Add($"{row.ConversationId}:{row.Match.InteractionId}:{row.Match.FoundIn}:{row.Match.Text}");
                    } while (page.MoreAvailable);
                    return results.ToArray();
                }

                var terms = new[] { "QUARTERLY FORECAST", "quárterly", "résumé", "resume", "καλημερα", "card needle",
                    "a", "ab", "qua", "uart", "d nee", "hidden term", "legacy", "absent", "quarterly forecasＴ" };
                db.Execute(WidenCopilotInteractionIds.ListThreads_Sql);
                var baseline = terms.ToDictionary(term => term, ReadAll);
                Assert.AreEqual(3, baseline[terms[0]].Length);
                Assert.AreEqual(1, baseline["card needle"].Length);
                Assert.AreEqual(0, baseline["hidden term"].Length);
                db.Execute(FilterConversationSearch.ListThreads_Sql);
                foreach (var term in terms) CollectionAssert.AreEqual(baseline[term], ReadAll(term), term);
                Assert.IsTrue(ListThreads(db, r => r.Search = "hidden term").Matches.Any(m => m.InteractionId == 5),
                    "Direct readers still see raw SQL matches, including markup.");
                var summary = ListThreads(db, r => { r.ReasonCode = 0; r.Search = terms[0]; }).Matches.Single(m => m.InteractionId == 6);
                Assert.IsTrue(summary.InSummary && !summary.InBody && summary.BodyText == null,
                    "A rejected original must not hide a matching summary or be returned with it.");
                var filtered = ListThreads(db, r => { r.ReasonCode = 0; r.Search = "absent"; });
                Assert.IsFalse(filtered.Matches.Any(m => m.InteractionId == 5), "Do not send a rejected HTML original for rendering.");
                Assert.IsTrue(filtered.Matches.Any(m => m.InteractionId == 2), "An unfiltered Unicode original still needs verification.");
                db.Execute("DELETE dbo.copilot_interactions WHERE id=8;");
                Assert.AreEqual(0, ReadAll("card needle").Length);
                db.Execute(@"
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, created_utc, interaction_type_id, app_class_id,
 body_char_count, body_word_count, attachment_count, link_count, mention_count, context_count)
SELECT TOP (501) CONCAT(N'common-',ROW_NUMBER() OVER (ORDER BY (SELECT NULL))),1,1,GETUTCDATE(),1,1,6,1,0,0,0,0
FROM sys.all_columns;
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT id, created_utc, 2, 1, 6, COMPRESS(N'common') FROM dbo.copilot_interactions WHERE id > 9;");
                var full = ListThreads(db, r => { r.ReasonCode = 0; r.Search = "common"; r.MaxThreads = 1; });
                Assert.AreEqual(500, full.Scanned, "Do not decompress the next chunk when the portal already has its thread quota.");
                Assert.IsTrue(full.MoreAvailable);
                var tail = ListThreads(db, r =>
                {
                    r.ReasonCode = 0;
                    r.Search = "common";
                    r.MaxThreads = 1;
                    r.AfterCreatedUtc = full.ResumeAfterCreatedUtc;
                    r.AfterInteractionId = full.ResumeAfterInteractionId;
                    r.CaptureVersion = full.CaptureVersion;
                });
                Assert.AreEqual(501, full.Matches.Concat(tail.Matches).Where(m => m.InteractionId > 9)
                    .Select(m => m.InteractionId).Distinct().Count(), "The first message beyond the chunk is not lost.");
                db.Execute("EXEC conversation_content.expire_content @retention_days=0;");
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies"));
                Assert.AreEqual(0, ReadAll(terms[0]).Length);
            }
        }

        [TestMethod]
        public void SearchFilters_KeepTheExistingAccessAndAuditPolicy_AndNeverExposeBitsToSqlReaders()
        {
            using (var db = ScratchDatabase.CreateMigrated("SearchRoles"))
            {
                db.Execute(@"
CREATE USER u_writer WITHOUT LOGIN; ALTER ROLE db_datareader ADD MEMBER u_writer; GRANT EXECUTE TO u_writer;
CREATE USER u_service WITHOUT LOGIN; ALTER ROLE conversation_content_service ADD MEMBER u_service;
CREATE USER u_reader WITHOUT LOGIN; ALTER ROLE conversation_content_reader ADD MEMBER u_reader;
INSERT dbo.users (user_name) VALUES (N'person@contoso.com');
INSERT dbo.copilot_interaction_sessions (session_ref,user_id) VALUES (N'thread',1);
INSERT dbo.copilot_interaction_types (name) VALUES (N'userPrompt');
DECLARE @at datetime = DATEADD(HOUR,-1,GETUTCDATE());
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, created_utc, interaction_type_id,
 body_char_count, body_word_count, attachment_count, link_count, mention_count, context_count)
VALUES (N'test',1,1,@at,1,1,1,0,0,0,0);
INSERT conversation_content.capture_state (singleton,full_capture_enabled,summaries_enabled,retention_days,full_capture_since_utc)
VALUES (1,1,0,30,DATEADD(DAY,-2,@at));
EXECUTE AS USER = 'u_service';
DECLARE @bodies conversation_content.interaction_body_list, @bits conversation_content.search_filter_list;
INSERT @bodies VALUES (1,@at,1,1,0x01);
INSERT @bits VALUES (1,CONVERT(binary(256),0));
EXEC conversation_content.capture_interaction_bodies @bodies, @filters_v1=@bits;
REVERT;");
                var args = Args("reason_code", 0, "search", "absent", "case_reference", "unused", "user_id", 1);
                foreach (var user in new[] { "u_writer", "u_service", "u_reader" })
                    Assert.AreEqual(229, Refused(db, user, "SELECT search_filter_v1 FROM conversation_content.interaction_bodies;").Number);
                Assert.AreEqual(51111, ListThreadsRaw(db, args, "u_writer").Number);
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));
                var rejected = ListThreadsRaw(db, args, "u_service");
                Assert.AreEqual(0, rejected.Number, rejected.Message);
                Assert.AreEqual(0, rejected.Tables[1].Rows.Count, "A rejected original was never decompressed, even though it is not valid gzip.");
                args["search"] = "ab"; // No trigram: the corrupt body must now be read.
                Assert.AreNotEqual(0, ListThreadsRaw(db, args, "u_reader").Number);
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"),
                    "Neither a filtered page nor a failed read should restart historical access logging.");
            }
        }
    }
}
