extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent;
using Common.Entities.ConversationContent;
using Common.Entities.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.IO;
using System.Linq;

namespace Tests.UnitTests
{
    public partial class ConversationContentMigrationScriptTests
    {
        private const string KeywordPagingId = "202612181930001_DeduplicateConversationKeywordPages";
        private const string KeywordPagingPredecessorId = "202612181900001_IndexSentEmailRecipientAddresses";
        private const string CandidatePagingId = "202612182125001_PreserveConversationKeywordCandidates";
        private const string RepairCheckpointId = "202612190940001_CheckpointCopilotTurnRepair";
        private const string WideInteractionIdsId = "202612221200001_WidenCopilotInteractionIds";
        private const string SentimentIndexId = "202612281700001_IndexCopilotPromptSentiment";

        private static string KeywordScript(string id) =>
            File.ReadAllText(Path.Combine(Path.GetDirectoryName(FindThreadsScriptPath()), id + ".manual.sql"));

        private static void UpgradeKeywordPaging(ScratchDatabase db)
        {
            db.Execute($@"INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
SELECT N'{KeywordPagingPredecessorId}', ContextKey, Model, ProductVersion
FROM dbo.__MigrationHistory WHERE MigrationId = N'{ThreadPageMigrationId}';");
            db.ExecuteScript(KeywordScript(KeywordPagingId), quotedIdentifierOn: false);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void KeywordCandidates_KeepAnOlderVisibleMatchAfterAnUnverifiedPlainTextOrSummaryMatch(bool summary)
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                UpgradeThreadPaging(db);
                UpgradeKeywordPaging(db);

                var now = DateTime.UtcNow;
                db.Execute($@"
DECLARE @at datetime = DATEADD(MINUTE, -15, GETUTCDATE());
DECLARE @false_match nvarchar(10) = N'a' + NCHAR(0x0870) + N'b';
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, interaction_type_id, app_class_id, created_utc)
VALUES (N'keyword-not-retained', 6, 2, 1, 3, DATEADD(SECOND, -2, @at)),
       (N'keyword-visible', 6, 2, 1, 3, DATEADD(SECOND, -1, @at)),
       (N'keyword-unverified', 6, 2, 2, 3, @at);
DECLARE @newest int = SCOPE_IDENTITY();
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT id, created_utc, 1, 1, 2, COMPRESS(N'ab') FROM dbo.copilot_interactions WHERE graph_interaction_id = N'keyword-visible';
IF {(summary ? 1 : 0)} = 1
 INSERT conversation_content.response_summaries (interaction_id, created_utc, outcome, summary, model_deployment)
 VALUES (@newest, @at, 1, @false_match, N'contoso-summary');
ELSE
 INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
 VALUES (@newest, @at, 2, 1, LEN(@false_match), COMPRESS(@false_match));");
                var ids = ThreadGraphIds(db);
                var older = ids.Single(i => i.Value == "keyword-visible").Key;
                Action<ConversationThreadListRequest> scope = r =>
                {
                    r.ReasonCode = 0;
                    r.FromUtc = now.AddMinutes(-20);
                    r.ToUtc = now;
                    r.Search = "ab";
                };
                var first = ListThreads(db, r => { scope(r); r.MaxScanned = 1; });
                Assert.AreEqual("keyword-unverified", ids[first.Matches.Single().InteractionId]);
                Assert.IsTrue(first.Matches.Single().Certain, "SQL finds a plain-text or summary match under CI_AI.");
                Assert.AreEqual(0, ConversationThreadText.Threads(first, "ab", null).Count, "The portal rejects that candidate.");

                var next = ListThreads(db, r =>
                {
                    scope(r);
                    r.AfterCreatedUtc = first.ResumeAfterCreatedUtc;
                    r.AfterInteractionId = first.ResumeAfterInteractionId;
                    r.CaptureVersion = first.CaptureVersion;
                });
                Assert.AreEqual(ConversationInteractionId.ToWire(older), ConversationThreadText.Threads(next, "ab", null).Single().Match.InteractionId,
                    "The predecessor can find the older genuine match when it is on another page.");

                db.ExecuteScript(KeywordScript(CandidatePagingId), quotedIdentifierOn: false);
                var samePage = ListThreads(db, scope);
                Assert.AreEqual("keyword-unverified,keyword-visible", MatchIds(ids, samePage.Matches),
                    "Putting both on one page must not prune the older raw match before the portal can check it.");
                Assert.AreEqual(ConversationInteractionId.ToWire(older), ConversationThreadText.Threads(samePage, "ab", null).Single().Match.InteractionId);
                Assert.AreEqual(3, next.Matches.Single().Turn, "Turn numbering includes the prompt without retained content.");
                Assert.AreEqual(first.Matches.Single().Turn, samePage.Matches.First().Turn);
                Assert.AreEqual(next.Matches.Single().Turn, samePage.Matches.Last().Turn);

                var args = Args("reason_code", 0, "from_utc", now.AddMinutes(-20), "to_utc", now, "search", "ab",
                    "candidate_stream", true);
                var explicitStream = ListThreadsRaw(db, args, "u_service");
                Assert.AreEqual(0, explicitStream.Number, explicitStream.Message);
                Assert.AreEqual(2, explicitStream.Tables[1].Rows.Count);
                Assert.IsNull(explicitStream.Outputs["audit_id"]);
                args["candidate_stream"] = false;
                var direct = ListThreadsRaw(db, args, "u_reader");
                Assert.AreEqual(0, direct.Number, direct.Message);
                Assert.AreEqual(first.Matches.Single().InteractionId, Convert.ToInt64(direct.Tables[1].Rows.Cast<DataRow>().Single()["interaction_id"]),
                    "An explicit direct SQL call still stops at the first SQL-certain match.");
                Assert.AreEqual(51111, ListThreadsRaw(db, args, "u_writer").Number);
            }
        }

        [TestMethod]
        public void KeywordCandidates_AccountForEveryReturnedBody_AndResumeBeforeTheFirstOverflow()
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                UpgradeThreadPaging(db);
                UpgradeKeywordPaging(db);
                db.ExecuteScript(KeywordScript(CandidatePagingId), quotedIdentifierOn: false);

                var now = DateTime.UtcNow;
                db.Execute(@"
DECLARE @at datetime = DATEADD(MINUTE, -15, GETUTCDATE());
DECLARE @long nvarchar(max) = N'budgetneedle' + REPLICATE(CAST(N' ' AS nvarchar(max)), 4000000 - LEN(N'budgetneedle'));
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, interaction_type_id, app_class_id, created_utc)
VALUES (N'budget-next', 6, 2, 1, 3, @at),
       (N'budget-middle', 6, 2, 1, 3, DATEADD(SECOND, 1, @at)),
       (N'budget-newest', 6, 2, 1, 3, DATEADD(SECOND, 2, @at));
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT id, created_utc, 1, 1, LEN(N'budgetneedle'),
       COMPRESS(CASE WHEN graph_interaction_id = N'budget-next' THEN N'budgetneedle' ELSE @long END)
FROM dbo.copilot_interactions WHERE graph_interaction_id IN (N'budget-next', N'budget-middle', N'budget-newest');");
                Action<ConversationThreadListRequest> scope = r =>
                {
                    r.ReasonCode = 0;
                    r.FromUtc = now.AddMinutes(-20);
                    r.ToUtc = now;
                    r.Search = "budgetneedle";
                };
                var ids = ThreadGraphIds(db);
                var first = ListThreads(db, scope);
                Assert.AreEqual("budget-newest,budget-middle", MatchIds(ids, first.Matches));
                Assert.AreEqual(16000000L, first.Matches.Sum(row => row.BodyText.Length * 2L));
                Assert.IsTrue(first.MoreAvailable);
                Assert.AreEqual(2, first.Scanned);
                Assert.AreEqual(first.Matches.Last().InteractionId, first.ResumeAfterInteractionId);

                var next = ListThreads(db, r =>
                {
                    scope(r);
                    r.AfterCreatedUtc = first.ResumeAfterCreatedUtc;
                    r.AfterInteractionId = first.ResumeAfterInteractionId;
                    r.CaptureVersion = first.CaptureVersion;
                });
                Assert.AreEqual("budget-next", MatchIds(ids, next.Matches));
                Assert.IsFalse(next.MoreAvailable);
                Assert.AreEqual(first.CaptureVersion, next.CaptureVersion);
            }
        }

        [TestMethod]
        public void KeywordPaging_ManualUpgrade_RequiresItsRealPredecessor_AndRerunsWithoutAlteringTheProcedure()
        {
            using (var db = ScratchDatabase.Create("ConversationKeywordUpgrade"))
            {
                var migrator = new DbMigrator(new Configuration
                {
                    TargetDatabase = new DbConnectionInfo(db.ConnectionString, "Microsoft.Data.SqlClient")
                });
                migrator.Update("202612181720001_RecordInstallLogOffset");
                var script = KeywordScript(KeywordPagingId);
                const string procedure = "SELECT OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.list_threads'));";
                const string modifiedDate = "SELECT modify_date FROM sys.procedures WHERE object_id = OBJECT_ID(N'conversation_content.list_threads');";
                var previous = db.Scalar(procedure);
                var candidateScript = KeywordScript(CandidatePagingId);
                var visibleScript = KeywordScript(VisibleKeywordId);
                using (var connection = new SqlConnection(db.ConnectionString))
                {
                    connection.Open();
                    var errors = RunLikeSqlcmd(connection, script);
                    Assert.IsTrue(errors.Count > 0, "The script must refuse to apply before its predecessor.");
                    StringAssert.Contains(errors[0], KeywordPagingPredecessorId);
                    errors = RunLikeSqlcmd(connection, candidateScript);
                    Assert.IsTrue(errors.Count > 0);
                    StringAssert.Contains(errors[0], KeywordPagingId);
                    errors = RunLikeSqlcmd(connection, visibleScript);
                    Assert.IsTrue(errors.Count > 0);
                    StringAssert.Contains(errors[0], TeamsReplayPredecessorId);
                    errors = RunLikeSqlcmd(connection, KeywordScript(FilterConversationSearch.MigrationId));
                    Assert.IsTrue(errors.Count > 0);
                    StringAssert.Contains(errors[0], SentimentIndexId);
                    Assert.AreEqual(42, Scalar(connection, "SELECT 42;"), "The missing-predecessor guard must leave the session usable.");
                }
                Assert.AreEqual(previous, db.Scalar(procedure));
                Assert.AreEqual(0, Count(db, $"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{KeywordPagingId}';"));

                db.ExecuteScript(KeywordScript(KeywordPagingPredecessorId), quotedIdentifierOn: false);
                db.ExecuteScript(script, quotedIdentifierOn: false);
                var modified = db.Scalar(modifiedDate);
                db.ExecuteScript(script, quotedIdentifierOn: true);
                Assert.AreEqual(modified, db.Scalar(modifiedDate));
                Assert.AreEqual(1, Count(db, $@"SELECT COUNT(*) FROM dbo.__MigrationHistory n
JOIN dbo.__MigrationHistory p ON p.MigrationId = N'{KeywordPagingPredecessorId}' AND p.ContextKey = n.ContextKey
WHERE n.MigrationId = N'{KeywordPagingId}' AND n.Model = p.Model;"));
                CollectionAssert.AreEqual(new[] { CandidatePagingId, TeamsReplayPredecessorId, VisibleKeywordId, RepairCheckpointId,
                    WideInteractionIdsId, SentimentIndexId, FilterConversationSearch.MigrationId },
                    migrator.GetPendingMigrations().ToArray());

                string Definition() => ((string)db.Scalar(procedure)).Replace("\r\n", "\n").Trim();
                const string compiledAsSqlcmdDefaults = "SELECT COUNT(*) FROM sys.sql_modules WHERE uses_quoted_identifier = 0 AND OBJECT_SCHEMA_NAME(object_id) = N'conversation_content';";
                Assert.AreEqual(0, Count(db, compiledAsSqlcmdDefaults), "sqlcmd turns QUOTED_IDENTIFIER off, and a procedure keeps what was in force when it was created.");
                var baseline = Definition();
                db.ExecuteScript(candidateScript, quotedIdentifierOn: false);
                var updated = Definition();
                Assert.AreNotEqual(baseline, updated);
                modified = db.Scalar(modifiedDate);
                db.ExecuteScript(candidateScript, quotedIdentifierOn: true);
                Assert.AreEqual(modified, db.Scalar(modifiedDate));
                Assert.AreEqual(1, Count(db, $@"SELECT COUNT(*) FROM dbo.__MigrationHistory n
JOIN dbo.__MigrationHistory p ON p.MigrationId = N'{KeywordPagingId}' AND p.ContextKey = n.ContextKey
WHERE n.MigrationId = N'{CandidatePagingId}' AND n.Model = p.Model;"));
                UpgradeTeamsReplayPredecessor(db);
                db.ExecuteScript(visibleScript, quotedIdentifierOn: false);
                var visible = Definition();
                Assert.AreNotEqual(updated, visible);
                modified = db.Scalar(modifiedDate);
                db.ExecuteScript(visibleScript, quotedIdentifierOn: true);
                Assert.AreEqual(1, Count(db, $@"SELECT COUNT(*) FROM dbo.__MigrationHistory n
JOIN dbo.__MigrationHistory p ON p.MigrationId = N'{TeamsReplayPredecessorId}' AND p.ContextKey = n.ContextKey
WHERE n.MigrationId = N'{VisibleKeywordId}' AND n.Model = p.Model;"));
                db.ExecuteScript(KeywordScript(RepairCheckpointId), quotedIdentifierOn: false);
                db.ExecuteScript(KeywordScript(WideInteractionIdsId), quotedIdentifierOn: false);
                var wide = Definition();
                Assert.AreEqual(visible, wide.Replace("interaction_id bigint", "interaction_id int").Replace("@cursor_id bigint", "@cursor_id int"), "Widening the ID changes only its type.");
                db.ExecuteScript(KeywordScript(SentimentIndexId), quotedIdentifierOn: false);
                db.ExecuteScript(KeywordScript(FilterConversationSearch.MigrationId), quotedIdentifierOn: false);
                Assert.AreNotEqual(wide, Definition());
                Assert.AreEqual(1, Count(db, $@"SELECT COUNT(*) FROM dbo.__MigrationHistory n
JOIN dbo.__MigrationHistory p ON p.MigrationId = N'{SentimentIndexId}' AND p.ContextKey = n.ContextKey
WHERE n.MigrationId = N'{FilterConversationSearch.MigrationId}' AND n.Model = p.Model;"));
                Assert.AreEqual(0, Count(db, compiledAsSqlcmdDefaults));
                modified = db.Scalar(modifiedDate);
                db.ExecuteScript(KeywordScript(FilterConversationSearch.MigrationId), quotedIdentifierOn: false);
                Assert.AreEqual(modified, db.Scalar(modifiedDate));
                db.ExecuteScript(KeywordScript(ThreadPageMigrationId), quotedIdentifierOn: false);
                Assert.AreEqual(modified, db.Scalar(modifiedDate), "An earlier script run again must not put back its older version of the procedure.");
                Assert.IsFalse(migrator.GetPendingMigrations().Any(), "EF must accept all manual migration stamps.");
                migrator.Update();
                Assert.AreEqual(modified, db.Scalar(modifiedDate));
                migrator.Update(TeamsReplayPredecessorId);
                Assert.AreEqual(updated, Definition());
                migrator.Update(VisibleKeywordId);
                Assert.AreEqual(visible, Definition());
                migrator.Update(KeywordPagingId);
                Assert.AreEqual(baseline, Definition());
                migrator.Update(CandidatePagingId);
                Assert.AreEqual(updated, Definition());
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void KeywordPaging_ListsEachRawMatchThreadOnce_WithoutStarvingPortalCandidates(bool personAndApp)
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                UpgradeThreadPaging(db);
                UpgradeKeywordPaging(db);

                var now = DateTime.UtcNow;
                db.Execute($@"
DECLARE @at datetime = DATEADD(MINUTE, -30, GETUTCDATE());
DECLARE @messages TABLE (ref nvarchar(20), session_id int, app int, at datetime, format tinyint, body nvarchar(100));
INSERT @messages VALUES
 (N'keyword-older', 6, 3, @at, 1, N'Contoso keyword in visible text'),
 (N'keyword-newest', 6, 3, @at, 2, N'<p title=""Contoso keyword"">Other text</p>'),
 (N'keyword-leading', 3, 3, @at, 1, N'Contoso keyword in the first conversation'),
 (N'keyword-other', 7, 3, @at, 1, N'Contoso keyword in another conversation');
IF {(personAndApp ? 1 : 0)} = 1
 INSERT @messages VALUES (N'keyword-wrong-app', 7, 2, DATEADD(MINUTE, 1, @at), 1, N'Contoso keyword in the wrong app');

INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, interaction_type_id, app_class_id, created_utc)
SELECT ref, session_id, 2, 1, app, at FROM @messages ORDER BY at, ref DESC;
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT i.id, m.at, 1, m.format, LEN(m.body), COMPRESS(m.body)
FROM @messages m JOIN dbo.copilot_interactions i ON i.graph_interaction_id = m.ref;");
                var graphIds = ThreadGraphIds(db);
                var newestId = graphIds.Single(i => i.Value == "keyword-newest").Key;
                var olderId = graphIds.Single(i => i.Value == "keyword-older").Key;
                Assert.AreEqual(ThreadCreatedUtc(db, "keyword-newest"), ThreadCreatedUtc(db, "keyword-older"));
                Assert.IsTrue(newestId > olderId, "The fixture puts the hidden match first at the same timestamp.");
                var first = ListThreadsRaw(db, Args("from_utc", now.AddHours(-1), "to_utc", now,
                    "search", "Contoso keyword", "max_threads", 2, "max_scanned", personAndApp ? 3 : 2,
                    "user_id", personAndApp ? (int?)2 : null, "app", personAndApp ? "BizChat" : null), "u_reader");
                Assert.AreEqual(0, first.Number, first.Message);
                Assert.AreEqual("C,F", RawLetters(first));
                Assert.AreEqual(newestId, first.Outputs["resume_after_interaction_id"]);
                Assert.AreEqual(newestId, Convert.ToInt64(first.Tables[1].Rows[1]["interaction_id"]));
                Assert.AreEqual(false, first.Tables[1].Rows[1]["certain"]);
                Assert.AreEqual(true, first.Outputs["more_available"]);
                var version = (long)first.Tables[3].Rows[0]["capture_version"];
                db.ExecuteScript(KeywordScript(CandidatePagingId), quotedIdentifierOn: false);

                // A later capture before the cursor must not hide G's earlier match on this pinned search.
                db.Execute(@"
DECLARE @at datetime = DATEADD(MINUTE, -20, GETUTCDATE());
UPDATE conversation_content.capture_state SET full_capture_since_utc = DATEADD(DAY, -1, GETUTCDATE());
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, interaction_type_id, app_class_id, created_utc)
VALUES (N'keyword-backdated', 7, 2, 1, 3, @at);
DECLARE @bodies conversation_content.interaction_body_list;
INSERT @bodies (interaction_id, graph_created_utc, content_format, char_count, body)
VALUES (SCOPE_IDENTITY(), @at, 1, LEN(N'Contoso keyword, newly captured'), COMPRESS(N'Contoso keyword, newly captured'));
DECLARE @captured int;
EXEC conversation_content.capture_interaction_bodies @bodies, @captured OUTPUT;
IF @captured <> 1 THROW 50000, N'The backdated synthetic body was not captured.', 1;");

                var next = ListThreadsRaw(db, Args("from_utc", now.AddHours(-1), "to_utc", now,
                    "search", "Contoso keyword", "max_threads", 2,
                    "user_id", personAndApp ? (int?)2 : null, "app", personAndApp ? "BizChat" : null,
                    "after_created_utc", first.Outputs["resume_after_created_utc"], "after_interaction_id", newestId,
                    "capture_version", version), "u_reader");
                Assert.AreEqual(0, next.Number, next.Message);
                Assert.AreEqual("G", RawLetters(next), "Skip F's second raw match, not G's first pinned match.");
                Assert.AreEqual(false, next.Outputs["more_available"]);
                Assert.AreEqual(version, next.Tables[3].Rows[0]["capture_version"]);
                Assert.AreEqual("keyword-other", graphIds[Convert.ToInt64(next.Tables[1].Rows[0]["interaction_id"])]);

                var capped = ListThreadsRaw(db, Args("from_utc", now.AddHours(-1), "to_utc", now,
                    "search", "Contoso keyword", "max_scanned", 1,
                    "user_id", personAndApp ? (int?)2 : null, "app", personAndApp ? "BizChat" : null,
                    "after_created_utc", first.Outputs["resume_after_created_utc"], "after_interaction_id", newestId,
                    "capture_version", version), "u_reader");
                Assert.AreEqual(0, capped.Number, capped.Message);
                Assert.AreEqual("", RawLetters(capped));
                Assert.AreEqual(true, capped.Outputs["more_available"], "A capped duplicate-only page must be resumable.");
                Assert.AreEqual(olderId, capped.Outputs["resume_after_interaction_id"]);
                Assert.AreEqual(1, capped.Outputs["scanned"]);
                var afterCap = ListThreadsRaw(db, Args("from_utc", now.AddHours(-1), "to_utc", now,
                    "search", "Contoso keyword", "max_threads", 2,
                    "user_id", personAndApp ? (int?)2 : null, "app", personAndApp ? "BizChat" : null,
                    "after_created_utc", capped.Outputs["resume_after_created_utc"], "after_interaction_id", olderId,
                    "capture_version", version), "u_reader");
                Assert.AreEqual(0, afterCap.Number, afterCap.Message);
                Assert.AreEqual("G", RawLetters(afterCap), "Resuming a duplicate-only page must not skip the next new thread.");

                var candidate = ListThreadsRaw(db, Args("from_utc", now.AddHours(-1), "to_utc", now,
                    "search", "Contoso keyword", "max_threads", 1, "candidate_stream", true,
                    "user_id", personAndApp ? (int?)2 : null, "app", personAndApp ? "BizChat" : null,
                    "after_created_utc", first.Outputs["resume_after_created_utc"], "after_interaction_id", newestId,
                    "capture_version", version), "u_reader");
                Assert.AreEqual(0, candidate.Number, candidate.Message);
                Assert.AreEqual("F", RawLetters(candidate), "A caller that verifies rendered text can still ask for all candidates.");

                var denied = ListThreadsRaw(db, Args("search", "Contoso keyword", "candidate_stream", true), "u_writer");
                Assert.AreEqual(51111, denied.Number, denied.Message);

                var portalPage = ListThreads(db, r =>
                {
                    r.ReasonCode = 0; // The released portal's call shape.
                    r.FromUtc = now.AddHours(-1);
                    r.ToUtc = now;
                    r.Search = "Contoso keyword";
                    r.UserId = personAndApp ? (int?)2 : null;
                    r.App = personAndApp ? "BizChat" : null;
                    r.MaxThreads = 1;
                    r.AfterCreatedUtc = (DateTime)first.Outputs["resume_after_created_utc"];
                    r.AfterInteractionId = newestId;
                    r.CaptureVersion = version;
                });
                Assert.AreEqual(olderId, portalPage.Matches.Single().InteractionId);
                Assert.AreEqual(6, ConversationThreadText.Threads(portalPage, "Contoso keyword", null).Single().ConversationId,
                    "The portal needs the visible original after rejecting the newer markup-only candidate.");
                Assert.IsTrue(portalPage.MoreAvailable, "Only the portal candidate stream still has G on a later page.");
            }
        }
    }
}
