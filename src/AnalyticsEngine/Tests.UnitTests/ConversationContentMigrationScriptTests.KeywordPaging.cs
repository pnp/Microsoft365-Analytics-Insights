extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent;
using Common.Entities.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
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

        private static string KeywordScript(string id) =>
            File.ReadAllText(Path.Combine(Path.GetDirectoryName(FindThreadsScriptPath()), id + ".manual.sql"));

        private static void UpgradeKeywordPaging(ScratchDatabase db)
        {
            db.Execute($@"INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
SELECT N'{KeywordPagingPredecessorId}', ContextKey, Model, ProductVersion
FROM dbo.__MigrationHistory WHERE MigrationId = N'{ThreadPageMigrationId}';");
            db.ExecuteScript(KeywordScript(KeywordPagingId), quotedIdentifierOn: false);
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
                using (var connection = new SqlConnection(db.ConnectionString))
                {
                    connection.Open();
                    var errors = RunLikeSqlcmd(connection, script);
                    Assert.IsTrue(errors.Count > 0, "The script must refuse to apply before its predecessor.");
                    StringAssert.Contains(errors[0], KeywordPagingPredecessorId);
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
                Assert.IsFalse(migrator.GetPendingMigrations().Any(), "EF must accept both manual migration stamps.");
                migrator.Update();
                Assert.AreEqual(modified, db.Scalar(modifiedDate));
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
                Assert.AreEqual(newestId, first.Tables[1].Rows[1]["interaction_id"]);
                Assert.AreEqual(false, first.Tables[1].Rows[1]["certain"]);
                Assert.AreEqual(true, first.Outputs["more_available"]);
                var version = (long)first.Tables[3].Rows[0]["capture_version"];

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
                Assert.AreEqual("keyword-other", graphIds[(int)next.Tables[1].Rows[0]["interaction_id"]]);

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
