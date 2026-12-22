extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.ConversationContent;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    // The manual upgrade script for AddConversationThreads and the two procedures it adds to the conversation content
    // store: list_threads lists the threads (Copilot sessions) that hold content and searches their prompts, responses and
    // summaries, and read_thread reads one thread. Both are governed as read_conversations is: the same roles and
    // refusals, an access-audit row (now with the kind of read, the thread and the search text) committed before anything
    // is read, and the same retention. The seed is seven threads, A to G (session ids 1 to 7):
    //   A (alex, Word): a1 prompt (text), a2 response (HTML, summarised), a3 prompt with accents, a4 response (envelope).
    //   B (alex, Teams): b1 and b2 expired 40 days ago; b3 prompt, b4 response (nothing to summarise) 2 days ago.
    //   C (bo, BizChat): fifteen "Question k" and "Answer k" turns a day ago.
    //   D (bo): one prompt without content, so it is never listed.
    //   E (alex): e1 prompt without content, e2 response kept only as a summary about kiwi fruit.
    //   F and G (bo, BizChat): "Summarise ..." prompts and HTML responses, about 9 MB each with big bodies.
    public partial class ConversationContentMigrationScriptTests
    {
        private const string ThreadsMigrationId = "202612141500001_AddConversationThreads";
        private const string SearchMigrationId = "202612161230001_SimplifyConversationReads";
        private const string AppContextMigrationId = "202612161500001_ExplainConversationAppMatches";
        private const string ThreadPagePredecessorId = "202612181000001_BoundConversationCaptureGapStatus";
        private const string ThreadPageMigrationId = "202612181430001_PinConversationThreadPages";
        private const string ThreadsPortalUpn = "reader@contoso.com";
        private const string BigBodySql = "CONCAT(N'<p>', REPLICATE(CAST(N'lorem ' AS nvarchar(max)), 750000), N'bigword</p>')";
        private const string SmallBodySql = "N'<p>lorem bigword</p>'";

        private const string ThreadsSetupSql = @"
SET NOCOUNT ON;
CREATE TABLE dbo.__MigrationHistory (
    MigrationId nvarchar(150) NOT NULL CONSTRAINT PK___MigrationHistory PRIMARY KEY,
    ContextKey nvarchar(300) NOT NULL,
    Model varbinary(max) NOT NULL,
    ProductVersion nvarchar(32) NOT NULL);
CREATE TABLE dbo.users (id int IDENTITY PRIMARY KEY, user_name nvarchar(450) NOT NULL);
CREATE TABLE dbo.copilot_interaction_types (id int IDENTITY PRIMARY KEY, name nvarchar(100) NOT NULL UNIQUE);
CREATE TABLE dbo.copilot_interaction_app_classes (id int IDENTITY PRIMARY KEY, name nvarchar(100) NULL UNIQUE);
CREATE TABLE dbo.copilot_interaction_sessions (id int IDENTITY PRIMARY KEY, session_ref nvarchar(450) NOT NULL,
    user_id int NOT NULL REFERENCES dbo.users (id) ON DELETE CASCADE);
CREATE TABLE dbo.copilot_interactions (id int IDENTITY PRIMARY KEY, graph_interaction_id nvarchar(200) NOT NULL,
    session_id int NOT NULL REFERENCES dbo.copilot_interaction_sessions (id) ON DELETE CASCADE,
    user_id int NOT NULL REFERENCES dbo.users (id), request_id nvarchar(200) NULL,
    interaction_type_id int NULL REFERENCES dbo.copilot_interaction_types (id),
    app_class_id int NULL REFERENCES dbo.copilot_interaction_app_classes (id), created_utc datetime NOT NULL);
CREATE UNIQUE INDEX IX_session_id_graph_interaction_id ON dbo.copilot_interactions (session_id, graph_interaction_id);
CREATE INDEX IX_user_id_created_utc ON dbo.copilot_interactions (user_id, created_utc);
CREATE TABLE dbo.copilot_interaction_user_watermarks (id int IDENTITY PRIMARY KEY,
    user_id int NOT NULL REFERENCES dbo.users (id) ON DELETE CASCADE, last_interaction_utc datetime NULL,
    last_run_utc datetime NULL, consecutive_empty_or_failed int NOT NULL DEFAULT (0), skip_until_utc datetime NULL,
    last_error nvarchar(500) NULL);
CREATE UNIQUE INDEX IX_user_id ON dbo.copilot_interaction_user_watermarks (user_id);
INSERT dbo.copilot_interaction_types (name) VALUES (N'userPrompt'), (N'aiResponse');
CREATE ROLE conversation_content_service AUTHORIZATION dbo;
CREATE USER u_runtime WITHOUT LOGIN;
ALTER ROLE db_datareader ADD MEMBER u_runtime;
ALTER ROLE db_datawriter ADD MEMBER u_runtime;
ALTER ROLE db_ddladmin ADD MEMBER u_runtime;
ALTER ROLE conversation_content_service ADD MEMBER u_runtime;
GRANT EXECUTE TO u_runtime;
CREATE USER u_service WITHOUT LOGIN;
ALTER ROLE conversation_content_service ADD MEMBER u_service;
CREATE USER u_writer WITHOUT LOGIN;
ALTER ROLE db_datareader ADD MEMBER u_writer;
ALTER ROLE db_datawriter ADD MEMBER u_writer;
GRANT EXECUTE TO u_writer;
CREATE USER u_datareader WITHOUT LOGIN;
ALTER ROLE db_datareader ADD MEMBER u_datareader;
CREATE USER u_reader WITHOUT LOGIN;
CREATE USER u_auditor WITHOUT LOGIN;
INSERT INTO dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion) VALUES (N'" + PredecessorId +
            "', N'Common.Entities.Migrations.Configuration', " + PredecessorModel + ", N'6.5.2');";

        // {BIG_BODY} is the body of f2, g2 and g4: see BigBodySql and SmallBodySql.
        private const string ThreadsSeedSql = @"
SET NOCOUNT ON;
DECLARE @now datetime = GETUTCDATE(), @e nchar(1) = NCHAR(233);
INSERT dbo.users (user_name) VALUES (N'alex@contoso.com'), (N'bo@contoso.com');
INSERT dbo.copilot_interaction_user_watermarks (user_id) VALUES (1), (2);
INSERT dbo.copilot_interaction_app_classes (name) VALUES (N'Word'), (N'Teams'), (N'BizChat');
INSERT dbo.copilot_interaction_sessions (session_ref, user_id) VALUES
 (N'thread-a', 1), (N'thread-b', 1), (N'thread-c', 2), (N'thread-d', 2), (N'thread-e', 1), (N'thread-f', 2), (N'thread-g', 2);
INSERT conversation_content.capture_state (singleton, full_capture_enabled, summaries_enabled, retention_days)
VALUES (1, 1, 1, 30);

DECLARE @big nvarchar(max) = {BIG_BODY};
DECLARE @m TABLE (g nvarchar(20) PRIMARY KEY, session_id int, user_id int, kind tinyint, app int NULL, at datetime,
  fmt tinyint NULL, body nvarchar(max) NULL, outcome tinyint NULL, summary nvarchar(1000) NULL);
INSERT @m VALUES
 (N'a1', 1, 1, 1, 1, DATEADD(DAY, -5, @now), 1, N'Draft a project plan for the Contoso launch', NULL, NULL),
 (N'a2', 1, 1, 2, 1, DATEADD(SECOND, 5, DATEADD(DAY, -5, @now)), 2, N'<p>Here is a <b>plan</b> for the Contoso &amp; Fabrikam launch</p>', 1, N'A launch plan with milestones'),
 (N'a3', 1, 1, 1, 1, DATEADD(SECOND, 300, DATEADD(DAY, -5, @now)), 1, CONCAT(N'Add a caf', @e, N' opening and a r', @e, N'sum', @e, N' review'), NULL, NULL),
 (N'a4', 1, 1, 2, 1, DATEADD(SECOND, 305, DATEADD(DAY, -5, @now)), 3, N'{""v"":1,""body"":{""contentType"":""html"",""content"":""<attachment id=\""att1\""></attachment>""},""attachments"":[{""attachmentId"":""att1"",""contentType"":""application/vnd.microsoft.card.adaptive"",""name"":null,""content"":""{\""type\"":\""AdaptiveCard\"",\""body\"":[{\""type\"":\""TextBlock\"",\""id\"":\""MessageTextField\"",\""text\"":\""Caf\\u00e9 opening: say \\\""welcome\\\"" and copy C:\\\\temp\\\\plan.docx\""}]}""}]}', NULL, NULL),
 (N'b1', 2, 1, 1, 2, DATEADD(DAY, -40, @now), 1, N'An expired prompt about the zebra project', NULL, NULL),
 (N'b2', 2, 1, 2, 2, DATEADD(SECOND, 5, DATEADD(DAY, -40, @now)), 1, N'An expired answer about zebra', NULL, NULL),
 (N'b3', 2, 1, 1, 2, DATEADD(DAY, -2, @now), 1, N'What is the budget for next year?', NULL, NULL),
 (N'b4', 2, 1, 2, 2, DATEADD(SECOND, 5, DATEADD(DAY, -2, @now)), 1, N'The budget is ten units', 2, NULL),
 (N'd1', 4, 2, 1, NULL, DATEADD(HOUR, -1, @now), NULL, NULL, NULL, NULL),
 (N'e1', 5, 1, 1, NULL, DATEADD(SECOND, -5, DATEADD(DAY, -3, @now)), NULL, NULL, NULL, NULL),
 (N'e2', 5, 1, 2, NULL, DATEADD(DAY, -3, @now), NULL, NULL, 1, N'A summary about kiwi fruit'),
 (N'f1', 6, 2, 1, 3, DATEADD(HOUR, -6, @now), 1, N'Summarise the big report', NULL, NULL),
 (N'f2', 6, 2, 2, 3, DATEADD(SECOND, 5, DATEADD(HOUR, -6, @now)), 2, @big, NULL, NULL),
 (N'g1', 7, 2, 1, 3, DATEADD(HOUR, -7, @now), 1, N'Summarise the other big report', NULL, NULL),
 (N'g2', 7, 2, 2, 3, DATEADD(SECOND, 5, DATEADD(HOUR, -7, @now)), 2, @big, NULL, NULL),
 (N'g3', 7, 2, 1, 3, DATEADD(SECOND, 10, DATEADD(HOUR, -7, @now)), 1, N'And the appendix', NULL, NULL),
 (N'g4', 7, 2, 2, 3, DATEADD(SECOND, 15, DATEADD(HOUR, -7, @now)), 2, @big, NULL, NULL);
DECLARE @k int = 1;
WHILE @k <= 15
BEGIN
 INSERT @m VALUES
  (CONCAT(N'c', 2 * @k - 1), 3, 2, 1, 3, DATEADD(SECOND, 20 * @k, DATEADD(DAY, -1, @now)), 1, CONCAT(N'Question ', @k), NULL, NULL),
  (CONCAT(N'c', 2 * @k), 3, 2, 2, 3, DATEADD(SECOND, 20 * @k + 5, DATEADD(DAY, -1, @now)), 1, CONCAT(N'Answer ', @k), NULL, NULL);
 SET @k += 1;
END;

INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, app_class_id, created_utc)
SELECT g, session_id, user_id, CONCAT(N'r-', g), kind, app, at FROM @m ORDER BY at, g;

INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT i.id, i.created_utc, m.kind, m.fmt, LEN(m.body), COMPRESS(m.body)
FROM @m m JOIN dbo.copilot_interactions i ON i.session_id = m.session_id AND i.graph_interaction_id = m.g
WHERE m.body IS NOT NULL;
INSERT conversation_content.response_summaries (interaction_id, created_utc, outcome, summary, model_deployment)
SELECT i.id, i.created_utc, m.outcome, m.summary, N'gpt-test'
FROM @m m JOIN dbo.copilot_interactions i ON i.session_id = m.session_id AND i.graph_interaction_id = m.g
WHERE m.outcome IS NOT NULL;
ALTER ROLE conversation_content_reader ADD MEMBER u_reader;
ALTER ROLE conversation_content_auditor ADD MEMBER u_auditor;";

        private static readonly Dictionary<string, string[]> ThreadProcedureOutputs = new Dictionary<string, string[]>
        {
            ["conversation_content.read_conversations"] = new[]
            {
                "audit_id", "more_available", "retained_from_utc", "resume_after_created_utc", "resume_after_interaction_id",
            },
            ["conversation_content.list_threads"] = new[]
            {
                "audit_id", "more_available", "retained_from_utc", "resume_after_created_utc", "resume_after_interaction_id", "scanned",
            },
            ["conversation_content.read_thread"] = new[]
            {
                "audit_id", "more_available", "retained_from_utc", "resume_after_created_utc", "resume_after_interaction_id",
                "thread_user_id", "thread_started_utc", "earlier_not_kept", "app_class",
            },
            ["conversation_content.read_access_audit"] = new string[0],
        };

        private sealed class ThreadProcedureCall
        {
            public int Number { get; set; }
            public string Message { get; set; }
            public DataTableCollection Tables { get; set; }
            public Dictionary<string, object> Outputs { get; set; }
            public int? TranCount { get; set; }
        }

        private static string ThreadsScript()
        {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null)
            {
                var candidate = Path.Combine(directory.FullName, "Common", "Entities", "Migrations", ThreadsMigrationId + ".manual.sql");
                if (File.Exists(candidate)) return File.ReadAllText(candidate);
                directory = directory.Parent;
            }

            Assert.Fail($"Could not find {ThreadsMigrationId}.manual.sql by walking up from the test assembly.");
            return null;
        }

        private static string SearchScript() => File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(FindThreadsScriptPath()), SearchMigrationId + ".manual.sql"));

        private static string AppContextScript() => File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(FindThreadsScriptPath()), AppContextMigrationId + ".manual.sql"));

        [TestMethod]
        public void AppContext_Upgrade_StampsReruns_AndExplainsMixedAppMatchesWithoutFilteringTheThread()
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.Execute(@"INSERT dbo.copilot_interaction_app_classes (name) VALUES (N'Outlook');
                    UPDATE dbo.copilot_interactions SET app_class_id = 3 WHERE graph_interaction_id IN (N'a1', N'a2');
                    UPDATE dbo.copilot_interactions SET app_class_id = 4 WHERE graph_interaction_id IN (N'a3', N'a4');");
                Assert.AreEqual(0, ListThreads(db, r => r.App = "Outlook").Matches.Count,
                    "The predecessor exposes no app-only preview: this is the regression being fixed.");
                var audits = Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit");
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: true);
                Assert.AreEqual(1, Count(db, $@"SELECT COUNT(*) FROM dbo.__MigrationHistory n
                    JOIN dbo.__MigrationHistory p ON p.MigrationId = N'{SearchMigrationId}'
                    WHERE n.MigrationId = N'{AppContextMigrationId}' AND n.Model = p.Model"));
                var result = ListThreads(db, r => { r.App = "Outlook"; r.FromUtc = ThreadCreatedUtc(db, "a3"); });
                Assert.AreEqual("A", Letters(result.Threads));
                var thread = result.Threads.Single();
                Assert.AreEqual("BizChat", thread.AppClass, "The historical first app is not the matching app.");
                CollectionAssert.AreEquivalent(new[] { "BizChat", "Outlook" }, thread.AppClasses.ToArray(),
                    "Apps outside the search dates still describe the complete retained conversation.");
                var match = result.Matches.Single();
                Assert.AreEqual("Outlook", match.AppClass);
                Assert.AreEqual(thread.ListedInteractionId, match.InteractionId);
                Assert.IsTrue(match.BodyText.Contains("attachments"), "The matching envelope is returned for safe plain-text rendering.");
                Assert.AreEqual("Outlook", ListThreads(db, r => { r.App = "Outlook"; r.Search = "plan"; }).Matches.Single().AppClass);
                var messages = ReadThread(db, 1).Rows;
                Assert.AreEqual(4, messages.Count);
                CollectionAssert.AreEqual(new[] { "BizChat", "BizChat", "Outlook", "Outlook" }, messages.Select(m => m.AppClass).ToArray());
                CollectionAssert.AreEqual(new string[] { null }, ListThreads(db).Threads.Single(t => t.SessionId == 5).AppClasses.ToArray(),
                    "Summary-only messages with an unknown app are not lost.");
                Assert.AreEqual(0, ListThreads(db, r => r.App = "Unknown synthetic app").Threads.Count);
                Assert.AreEqual(audits, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));

                foreach (var user in new[] { "u_reader", "u_service" })
                {
                    var call = ListThreadsRaw(db, Args("app", "Outlook"), user);
                    Assert.AreEqual(0, call.Number, call.Message);
                    Assert.AreEqual(3, call.Tables.Count);
                    Assert.AreEqual(2, call.Tables[2].Rows.Count);
                }
                Assert.AreEqual(51111, ListThreadsRaw(db, Args("app", "Outlook"), "u_writer").Number);
            }
        }

        [TestMethod]
        public void AppContext_Upgrade_RefusesBeforeItsPredecessor_AndExcludesExpiredAppLabels()
        {
            using (var db = ThreadsDatabase())
            {
                var previous = db.Scalar("SELECT OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.list_threads'))");
                Assert.ThrowsException<SqlException>(() => db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false));
                Assert.AreEqual(previous, db.Scalar("SELECT OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.list_threads'))"));
                Assert.AreEqual(0, Count(db, $"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{AppContextMigrationId}'"));
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                db.Execute("UPDATE dbo.copilot_interactions SET app_class_id = 1 WHERE graph_interaction_id IN (N'b1', N'b2');");
                CollectionAssert.AreEqual(new[] { "Teams" }, ListThreads(db).Threads.Single(t => t.SessionId == 2).AppClasses.ToArray());
                Assert.AreEqual("Teams", ReadThread(db, 2).Rows[0].AppClass);
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void CurrentSchema_ListOnlyOmitsOversizedDisplayPreviews_NotTheThreadOrKeywordCandidates(bool upgraded)
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                if (upgraded) UpgradeThreadPaging(db);
                // Make one HTML opening and one app-filtered envelope too large, with a keyword near the end.
                db.Execute(@"
                    DECLARE @html nvarchar(max) = N'<p>' + REPLICATE(CAST(N'α' AS nvarchar(max)), 12000) + N'</p>';
                    DECLARE @envelope nvarchar(max) = N'{""v"":1,""body"":{""contentType"":""text"",""content"":""'
                        + REPLICATE(CAST(N'β' AS nvarchar(max)), 12000) + N' zebraend""},""attachments"":[]}';
                    UPDATE b SET body = COMPRESS(CASE i.graph_interaction_id WHEN N'a1' THEN @html ELSE @envelope END),
                        char_count = CASE i.graph_interaction_id WHEN N'a1' THEN LEN(@html) ELSE 20 END,
                        content_format = CASE i.graph_interaction_id WHEN N'a1' THEN 2 ELSE 3 END
                    FROM conversation_content.interaction_bodies b JOIN dbo.copilot_interactions i ON i.id = b.interaction_id
                    WHERE i.graph_interaction_id IN (N'a1', N'a4');");

                var audits = Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit");
                var browse = ListThreads(db, r => { r.App = "Word"; r.MaxThreads = 1; });
                var opening = browse.Threads.Single();
                Assert.AreEqual(1, opening.SessionId);
                Assert.IsTrue(opening.PreviewOmitted);
                Assert.IsNull(opening.PreviewText);
                CollectionAssert.AreEqual(new[] { "Word" }, opening.AppClasses);
                Assert.IsTrue(browse.Matches.Single().PreviewOmitted);
                Assert.IsNull(browse.Matches.Single().BodyText);
                if (upgraded)
                {
                    var raw = ListThreadsRaw(db, Args("app", "Word"), "u_reader");
                    Assert.AreEqual(0, raw.Number, raw.Message);
                    Assert.AreEqual(DBNull.Value, raw.Tables[0].Rows[0]["preview_text"], "SQL must not transfer the long opening.");
                    Assert.AreEqual(DBNull.Value, raw.Tables[1].Rows[0]["body_text"],
                        "SQL must not transfer the long app preview even if a legacy row understates char_count.");
                    Assert.AreEqual(51111, ListThreadsRaw(db, Args("app", "Word"), "u_writer").Number);
                }
                var keyword = ListThreads(db, r => { r.App = "Word"; r.Search = "zebraend"; });
                Assert.AreEqual("A", Letters(keyword.Threads));
                Assert.IsFalse(keyword.Matches.Single().PreviewOmitted);
                StringAssert.Contains(keyword.Matches.Single().BodyText, "zebraend");
                var thread = ReadThread(db, 1);
                StringAssert.Contains(thread.Rows.Last().BodyText, "zebraend");
                Assert.AreEqual(audits, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void CurrentSchema_ThreadContinuationDoesNotSkipAnOlderThreadWhenNewContentArrives(bool personAndApp)
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                UpgradeThreadPaging(db);
                var now = DateTime.UtcNow;
                Action<ConversationThreadListRequest> scope = r =>
                {
                    r.FromUtc = now.AddDays(-7);
                    r.ToUtc = now;
                    if (personAndApp)
                    {
                        r.UserId = 2;
                        r.App = "BizChat";
                    }
                };
                var first = ListThreads(db, r => { scope(r); r.MaxThreads = 1; });
                Assert.AreEqual("F", Letters(first.Threads));
                Assert.IsTrue(first.MoreAvailable);
                Assert.AreEqual(0L, first.CaptureVersion);

                db.Execute(@"
DECLARE @created datetime = DATEADD(HOUR, -2, GETUTCDATE());
UPDATE conversation_content.capture_state SET full_capture_since_utc = DATEADD(DAY, -7, GETUTCDATE());
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, interaction_type_id, app_class_id, created_utc)
VALUES (N'c-late', 3, 2, 1, 3, @created);
DECLARE @bodies conversation_content.interaction_body_list;
INSERT @bodies (interaction_id, graph_created_utc, content_format, char_count, body)
VALUES (SCOPE_IDENTITY(), @created, 1, LEN(N'A late Copilot turn'), COMPRESS(N'A late Copilot turn'));
DECLARE @captured int;
EXEC conversation_content.capture_interaction_bodies @bodies, @captured OUTPUT;
IF @captured <> 1 THROW 50000, N'The late synthetic body was not captured.', 1;");

                var fresh = ListThreads(db, scope);
                Assert.AreEqual(personAndApp ? "C,F,G" : "C,F,G,B,E,A", Letters(fresh.Threads),
                    "A fresh listing starts with the newly captured turn.");
                var next = ListThreads(db, r =>
                {
                    scope(r);
                    r.AfterCreatedUtc = first.ResumeAfterCreatedUtc;
                    r.AfterInteractionId = first.ResumeAfterInteractionId;
                    r.CaptureVersion = first.CaptureVersion;
                });
                Assert.AreEqual(personAndApp ? "G,C" : "G,C,B,E,A", Letters(next.Threads),
                    "The existing listing still includes C at its pre-capture position.");
                Assert.AreEqual(30, next.Threads.Single(t => t.SessionId == 3).MessageCount);
                Assert.AreEqual(31, fresh.Threads.Single(t => t.SessionId == 3).MessageCount);
                Assert.AreEqual(first.CaptureVersion, next.CaptureVersion);
                Assert.AreEqual(1L, fresh.CaptureVersion);
            }
        }

        [TestMethod]
        public void CurrentSchema_ThreadContinuationSeesOnlyCommittedSummariesAtItsVersion_AndStillHonorsExpiry()
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                UpgradeThreadPaging(db, checkMissingPredecessor: true);
                db.Execute("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;", commandTimeoutSeconds: 60);
                db.Execute(@"
UPDATE conversation_content.capture_state SET summaries_since_utc = DATEADD(DAY, -7, GETUTCDATE());
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, interaction_type_id, app_class_id, created_utc)
VALUES (N'c-summary-late', 3, 2, 2, 3, DATEADD(HOUR, -2, GETUTCDATE()));");
                ConversationThreadListResult first;
                using (var writer = new SqlConnection(LikeSqlcmd(db)))
                {
                    writer.Open();
                    using (var command = writer.CreateCommand())
                    {
                        command.CommandText = @"
BEGIN TRANSACTION;
DECLARE @summaries conversation_content.response_summary_list;
INSERT @summaries (interaction_id, graph_created_utc, outcome, summary, model_deployment)
SELECT id, created_utc, 1,
 CASE graph_interaction_id WHEN N'c30' THEN N'Blueberry schedule' ELSE N'Contoso meeting' END, N'contoso-summary'
FROM dbo.copilot_interactions WHERE graph_interaction_id IN (N'c30', N'c-summary-late');
DECLARE @captured int;
EXEC conversation_content.capture_response_summaries @summaries, @captured OUTPUT;
IF @captured <> 2 THROW 50000, N'The pending synthetic summaries were not captured.', 1;";
                        command.ExecuteNonQuery();
                        first = ListThreads(db, r => r.MaxThreads = 1);
                        command.CommandText = "COMMIT;";
                        command.ExecuteNonQuery();
                    }
                }
                Assert.AreEqual(0L, first.CaptureVersion, "The version update was not committed when the first page was read.");
                Assert.AreEqual("F", Letters(first.Threads));
                Assert.AreEqual(1L, ListThreads(db).CaptureVersion);

                Action<ConversationThreadListRequest> resume = r =>
                {
                    r.CaptureVersion = first.CaptureVersion;
                    r.AfterCreatedUtc = first.ResumeAfterCreatedUtc;
                    r.AfterInteractionId = first.ResumeAfterInteractionId;
                };
                Assert.AreEqual("G,C,B,E,A", Letters(ListThreads(db, resume).Threads));
                Assert.AreEqual("C", Letters(ListThreads(db, r => r.Search = "blueberry").Threads));
                Assert.AreEqual("", Letters(ListThreads(db, r => { resume(r); r.Search = "blueberry"; }).Threads),
                    "An interaction already kept as a body must not gain a new searchable summary on an old listing.");
                Assert.AreEqual(ConversationContentStore.ThreadCursorRefused,
                    ListThreadsRaw(db, Args("capture_version", 2L), "u_reader").Number);

                db.Execute("EXEC conversation_content.expire_content @retention_days = 0;");
                Assert.AreEqual(0, ListThreads(db, resume).Threads.Count, "A cursor must not keep live-expired content readable.");
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ThreadContinuation_RejectsAnUnavailableCaptureVersionWithoutRestarting(bool upgraded)
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                if (upgraded) UpgradeThreadPaging(db);
                var now = DateTime.UtcNow;
                var source = new SqlConversationContentSource(db.ConnectionString);
                using (var host = new PortalTestHost(new[] { typeof(ConversationContentAPIController) },
                    ConversationContentApiTests.Viewer(PortalRoles.ConversationContent), PortalAccessPolicy.Enforcing,
                    _ => new ConversationContentAPIController(() => source, () => now)))
                {
                    var body = new JObject
                    {
                        ["from"] = now.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["to"] = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["cursor"] = ConversationCursor.FormatList(now.AddHours(-3), 1, 1)
                    };
                    using (var response = await host.Client.PostAsync("api/ConversationContent/threads",
                        new StringContent(body.ToString(), Encoding.UTF8, "application/json")))
                    {
                        var text = await response.Content.ReadAsStringAsync();
                        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, text);
                        Assert.AreEqual(ConversationContentErrors.CursorInvalidCode, (string)JObject.Parse(text)["code"]);
                    }
                }
            }
        }

        private static void UpgradeThreadPaging(ScratchDatabase db, bool checkMissingPredecessor = false)
        {
            var script = File.ReadAllText(Path.Combine(Path.GetDirectoryName(FindThreadsScriptPath()), ThreadPageMigrationId + ".manual.sql"));
            if (checkMissingPredecessor)
            {
                var error = Assert.ThrowsException<SqlException>(() => db.ExecuteScript(script, quotedIdentifierOn: false));
                StringAssert.Contains(error.Message, ThreadPagePredecessorId);
                Assert.IsNull(db.Scalar("SELECT COL_LENGTH(N'conversation_content.capture_state', N'capture_version');"));
            }
            db.Execute($@"INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
SELECT N'{ThreadPagePredecessorId}', ContextKey, Model, ProductVersion FROM dbo.__MigrationHistory
WHERE MigrationId = N'{AppContextMigrationId}';");
            db.ExecuteScript(script, quotedIdentifierOn: false);
            db.ExecuteScript(script, quotedIdentifierOn: true);
            Assert.AreEqual(1, Count(db, $@"SELECT COUNT(*) FROM dbo.__MigrationHistory n
JOIN dbo.__MigrationHistory p ON p.MigrationId = N'{ThreadPagePredecessorId}' AND p.ContextKey = n.ContextKey
WHERE n.MigrationId = N'{ThreadPageMigrationId}' AND n.Model = p.Model;"));
        }

        private static string FindThreadsScriptPath()
        {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null)
            {
                var candidate = Path.Combine(directory.FullName, "Common", "Entities", "Migrations", ThreadsMigrationId + ".manual.sql");
                if (File.Exists(candidate)) return candidate;
                directory = directory.Parent;
            }
            throw new FileNotFoundException(ThreadsMigrationId);
        }

        [TestMethod]
        public void SimplifiedReads_ManualUpgrade_PreservesHistory_StampsAndReruns_AndStopsEveryReadAudit()
        {
            using (var db = ThreadsDatabase())
            {
                ListThreads(db);
                var before = Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit");
                Assert.AreEqual(1, before);
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: true);
                Assert.AreEqual(1, Count(db, $"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{SearchMigrationId}'"));
                Assert.AreEqual(1, Count(db, $@"SELECT COUNT(*) FROM dbo.__MigrationHistory n
                    JOIN dbo.__MigrationHistory p ON p.MigrationId = N'{ThreadsMigrationId}'
                    WHERE n.MigrationId = N'{SearchMigrationId}' AND n.Model = p.Model"));

                var period = Args("from_utc", DateTime.UtcNow.AddDays(-400), "to_utc", DateTime.UtcNow.AddDays(1));
                foreach (var user in new[] { "u_reader", "u_service" })
                {
                    foreach (var procedure in new[] { "conversation_content.read_conversations", "conversation_content.list_threads", "conversation_content.read_thread" })
                    {
                        var args = procedure.EndsWith(".read_thread", StringComparison.Ordinal) ? Args("session_id", 1) : period;
                        var call = CallThreadsProcedure(db, procedure, args, user);
                        Assert.AreEqual(0, call.Number, user + " " + procedure + ": " + call.Message);
                        Assert.IsTrue(call.Tables[0].Rows.Count > 0, procedure);
                        Assert.IsNull(call.Outputs["audit_id"], procedure);
                    }
                }
                Assert.AreEqual(before, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"),
                    "Listing, searching and opening conversations must not create access records.");
                Assert.IsNull(ListThreads(db, r => r.Search = "plan").AuditId, "A keyword search is not audited either.");
                Assert.AreEqual(before, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));
            }
        }

        [TestMethod]
        public void SimplifiedReads_AppFilter_ComposesWithKeywordsAndPerson_AndKeepsBoundedPagination()
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                Assert.AreEqual("A", Letters(ListThreads(db, r => { r.App = "Word"; r.Search = "plan"; r.UserId = 1; }).Threads));
                Assert.AreEqual("", Letters(ListThreads(db, r => { r.App = "Teams"; r.Search = "plan"; }).Threads));
                Assert.AreEqual("", Letters(ListThreads(db, r => { r.App = "Word"; r.UserId = 2; }).Threads));
                Assert.AreEqual("", Letters(ListThreads(db, r => r.App = "Unknown synthetic app").Threads));

                var pages = ListThreadPages(db, r => { r.App = "Word"; r.MaxScanned = 3; }, maxPages: 30);
                Assert.IsTrue(pages.Any(p => p.Threads.Count == 0 && p.MoreAvailable),
                    "A rare app must return a resumable empty page instead of searching without a budget.");
                Assert.IsTrue(pages.All(p => p.Scanned <= 3));
                Assert.AreEqual("A", Letters(pages.SelectMany(p => p.Threads)));
                Assert.IsFalse(pages.Last().MoreAvailable);

                db.Execute(@"UPDATE dbo.copilot_interactions SET app_class_id = 2 WHERE graph_interaction_id = N'a4';");
                Assert.AreEqual("A", Letters(ListThreads(db, r => r.App = "Word").Threads),
                    "A newer message from another app must not hide a matching thread.");
                Assert.AreEqual(4, ReadThread(db, 1).Rows.Count,
                    "Opening a matching thread still returns its full retained conversation, across apps.");
            }
        }

        [TestMethod]
        public void SimplifiedReads_ManualUpgrade_RefusesBeforeItsPredecessorWithoutChangingReads()
        {
            using (var db = ThreadsBaseDatabase())
            {
                var previous = (string)db.Scalar("SELECT OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.read_conversations'))");
                Assert.ThrowsException<SqlException>(() => db.ExecuteScript(SearchScript(), quotedIdentifierOn: false));
                Assert.AreEqual(0, Count(db, $"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{SearchMigrationId}'"));
                Assert.AreEqual(previous, db.Scalar("SELECT OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.read_conversations'))"));
            }
        }

        [TestMethod]
        public void SimplifiedReads_LongRanges_StillHonourConfiguredRetention_AndNeverGrantOrdinaryReadersContent()
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.Execute(@"UPDATE i SET created_utc = DATEADD(DAY, -200, GETUTCDATE())
                    FROM dbo.copilot_interactions i WHERE graph_interaction_id IN (N'b1', N'b2');
                    UPDATE b SET created_utc = i.created_utc
                    FROM conversation_content.interaction_bodies b JOIN dbo.copilot_interactions i ON i.id = b.interaction_id
                    WHERE i.graph_interaction_id IN (N'b1', N'b2');
                    UPDATE conversation_content.capture_state SET retention_days = 365 WHERE singleton = 1;");
                var wide = ListThreads(db, r => { r.FromUtc = DateTime.UtcNow.AddDays(-400); r.Search = "zebra"; });
                Assert.AreEqual("B", Letters(wide.Threads), "Retained messages older than 92 days remain searchable.");
                db.Execute("UPDATE conversation_content.capture_state SET retention_days = 30 WHERE singleton = 1;");
                Assert.AreEqual("", Letters(ListThreads(db, r => { r.FromUtc = DateTime.UtcNow.AddDays(-400); r.Search = "zebra"; }).Threads));

                foreach (var procedure in new[] { "conversation_content.read_conversations", "conversation_content.list_threads", "conversation_content.read_thread" })
                {
                    var args = procedure.EndsWith(".read_thread", StringComparison.Ordinal)
                        ? Args("session_id", 1)
                        : Args("from_utc", DateTime.UtcNow.AddDays(-400), "to_utc", DateTime.UtcNow.AddDays(1));
                    var refused = CallThreadsProcedure(db, procedure, args, "u_writer");
                    Assert.AreEqual(51111, refused.Number, procedure + ": " + refused.Message);
                    Assert.AreEqual(0, refused.Tables.Count);
                }
            }
        }

        private static int ThreadsStampCount(ScratchDatabase db) =>
            Count(db, $"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{ThreadsMigrationId}'");

        /// <summary>The tables both scripts use, with the predecessor's script applied but not this one.</summary>
        private static ScratchDatabase ThreadsBaseDatabase(string collation = null)
        {
            var db = ScratchDatabase.Create("conversationthreads", collation);
            try
            {
                db.Execute(ThreadsSetupSql);
                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        /// <summary>Both scripts applied and the seven threads seeded, with capture on and 30 days' retention.</summary>
        private static ScratchDatabase ThreadsDatabase(bool bigBodies = false, string collation = null)
        {
            var db = ThreadsBaseDatabase(collation);
            try
            {
                db.ExecuteScript(ThreadsScript(), quotedIdentifierOn: false);
                db.Execute(ThreadsSeedSql.Replace("{BIG_BODY}", bigBodies ? BigBodySql : SmallBodySql), 300);
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        private static DataTable ThreadsQuery(ScratchDatabase db, string sql)
        {
            using (var connection = new SqlConnection(db.ConnectionString))
            using (var adapter = new SqlDataAdapter(sql, connection))
            {
                var table = new DataTable();
                adapter.Fill(table);
                return table;
            }
        }

        /// <summary>Each interaction's id, keyed to its seeded name (a1, b3 and so on).</summary>
        private static Dictionary<long, string> ThreadGraphIds(ScratchDatabase db) =>
            ThreadsQuery(db, "SELECT id, graph_interaction_id FROM dbo.copilot_interactions").Rows.Cast<DataRow>()
                .ToDictionary(row => Convert.ToInt64(row["id"]), row => (string)row["graph_interaction_id"]);

        private static DateTime ThreadCreatedUtc(ScratchDatabase db, string graphId) =>
            (DateTime)db.Scalar($"SELECT created_utc FROM dbo.copilot_interactions WHERE graph_interaction_id = N'{graphId}'");

        private static string Letter(int sessionId) => ((char)('A' + sessionId - 1)).ToString();

        private static string Letters(IEnumerable<ConversationThreadRow> threads) => string.Join(",", threads.Select(t => Letter(t.SessionId)));

        private static string MatchIds(Dictionary<long, string> ids, IEnumerable<ConversationThreadMatchRow> matches) =>
            string.Join(",", matches.Select(m => ids[m.InteractionId]));

        private static string RequestIds(IEnumerable<ConversationThreadMessageRow> rows) => string.Join(",", rows.Select(r => r.RequestId));

        private static string Turns(IEnumerable<int?> turns) => string.Join(",", turns.Select(t => t?.ToString() ?? "null"));

        /// <summary>The access-audit row, by column name, with NULL as null.</summary>
        private static Dictionary<string, object> ThreadsAuditRow(ScratchDatabase db, long? auditId)
        {
            Assert.IsTrue(auditId.HasValue, "The call returned no audit id.");
            var table = ThreadsQuery(db, $"SELECT * FROM conversation_content.read_audit WHERE id = {auditId.Value}");
            Assert.AreEqual(1, table.Rows.Count, $"There is no audit row {auditId}.");
            var row = table.Rows[0];
            return table.Columns.Cast<DataColumn>().ToDictionary(c => c.ColumnName, c => row[c] is DBNull ? null : row[c],
                StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>list_threads through the store, as dbo, over the last 60 days unless <paramref name="configure"/> says
        /// otherwise.</summary>
        private static ConversationThreadListResult ListThreads(ScratchDatabase db, Action<ConversationThreadListRequest> configure = null)
        {
            var request = new ConversationThreadListRequest
            {
                ReasonCode = ConversationReadReason.Investigation,
                FromUtc = DateTime.UtcNow.AddDays(-60),
                ToUtc = DateTime.UtcNow.AddHours(1),
            };
            configure?.Invoke(request);
            return ConversationContentStore.ListThreadsAsync(db.ConnectionString, request).GetAwaiter().GetResult();
        }

        private static ConversationThreadReadResult ReadThread(ScratchDatabase db, int sessionId, Action<ConversationThreadReadRequest> configure = null)
        {
            var request = new ConversationThreadReadRequest { ReasonCode = ConversationReadReason.Investigation, SessionId = sessionId };
            configure?.Invoke(request);
            return ConversationContentStore.ReadThreadAsync(db.ConnectionString, request).GetAwaiter().GetResult();
        }

        /// <summary>Every page of a listing, each resuming where the last said to, over one fixed period.</summary>
        private static List<ConversationThreadListResult> ListThreadPages(ScratchDatabase db, Action<ConversationThreadListRequest> configure,
            int maxPages = 10)
        {
            var now = DateTime.UtcNow;
            var pages = new List<ConversationThreadListResult>();
            DateTime? after = null;
            long? afterId = null;
            while (true)
            {
                var page = ListThreads(db, request =>
                {
                    request.FromUtc = now.AddDays(-60);
                    request.ToUtc = now.AddHours(1);
                    configure?.Invoke(request);
                    request.AfterCreatedUtc = after;
                    request.AfterInteractionId = afterId;
                });
                pages.Add(page);
                if (!page.MoreAvailable) return pages;
                Assert.IsTrue(pages.Count < maxPages, $"The listing did not finish within {maxPages} pages.");
                after = page.ResumeAfterCreatedUtc;
                afterId = page.ResumeAfterInteractionId;
            }
        }

        private static List<ConversationThreadReadResult> ReadThreadPages(ScratchDatabase db, int sessionId,
            Action<ConversationThreadReadRequest> configure = null, int maxPages = 10)
        {
            var pages = new List<ConversationThreadReadResult>();
            DateTime? after = null;
            long? afterId = null;
            while (true)
            {
                var page = ReadThread(db, sessionId, request =>
                {
                    configure?.Invoke(request);
                    request.AfterCreatedUtc = after;
                    request.AfterInteractionId = afterId;
                });
                pages.Add(page);
                if (!page.MoreAvailable) return pages;
                Assert.IsTrue(pages.Count < maxPages, $"Reading thread {sessionId} did not finish within {maxPages} pages.");
                after = page.ResumeAfterCreatedUtc;
                afterId = page.ResumeAfterInteractionId;
            }
        }

        private static Dictionary<string, object> Args(params object[] namesAndValues)
        {
            var args = new Dictionary<string, object>();
            for (var i = 0; i < namesAndValues.Length; i += 2) args[(string)namesAndValues[i]] = namesAndValues[i + 1];
            return args;
        }

        private static SqlParameter ThreadOutput(SqlCommand command, string name)
        {
            SqlParameter parameter;
            switch (name)
            {
                case "audit_id":
                case "resume_after_interaction_id":
                    parameter = command.Parameters.Add("@" + name, SqlDbType.BigInt);
                    break;
                case "more_available":
                case "earlier_not_kept":
                    parameter = command.Parameters.Add("@" + name, SqlDbType.Bit);
                    break;
                case "retained_from_utc":
                    parameter = command.Parameters.Add("@" + name, SqlDbType.DateTime2);
                    parameter.Scale = 7;
                    break;
                case "resume_after_created_utc":
                case "thread_started_utc":
                    parameter = command.Parameters.Add("@" + name, SqlDbType.DateTime);
                    break;
                case "app_class":
                    parameter = command.Parameters.Add("@" + name, SqlDbType.NVarChar, 100);
                    break;
                default:
                    parameter = command.Parameters.Add("@" + name, SqlDbType.Int);
                    break;
            }
            parameter.Direction = ParameterDirection.Output;
            return parameter;
        }

        /// <summary>
        /// Calls a procedure directly, as <paramref name="user"/> when given, inside a transaction when asked, and records
        /// what a refusal says instead of throwing. Unpooled and without MARS, as <see cref="AsUser{T}"/> is.
        /// </summary>
        private static ThreadProcedureCall CallThreadsProcedure(ScratchDatabase db, string procedure, Dictionary<string, object> args,
            string user = null, bool inTransaction = false)
        {
            var unpooled = new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false, MultipleActiveResultSets = false };
            using (var connection = new SqlConnection(unpooled.ConnectionString))
            {
                connection.Open();
                if (user != null) Execute(connection, $"EXECUTE AS USER = N'{user}';");
                var transaction = inTransaction ? connection.BeginTransaction() : null;
                try
                {
                    var call = new ThreadProcedureCall();
                    using (var command = new SqlCommand(procedure, connection, transaction) { CommandType = CommandType.StoredProcedure, CommandTimeout = 300 })
                    {
                        foreach (var arg in args) command.Parameters.AddWithValue("@" + arg.Key, arg.Value ?? DBNull.Value);
                        var outputs = ThreadProcedureOutputs[procedure].ToDictionary(name => name, name => ThreadOutput(command, name));
                        var data = new DataSet();
                        try
                        {
                            using (var adapter = new SqlDataAdapter(command)) adapter.Fill(data);
                        }
                        catch (SqlException ex)
                        {
                            call.Number = ex.Number;
                            call.Message = ex.Message;
                        }
                        call.Tables = data.Tables;
                        call.Outputs = outputs.ToDictionary(o => o.Key, o => o.Value.Value is DBNull ? null : o.Value.Value);
                    }

                    if (transaction != null)
                    {
                        using (var count = new SqlCommand("SELECT @@TRANCOUNT;", connection, transaction))
                        {
                            call.TranCount = Convert.ToInt32(count.ExecuteScalar());
                        }
                    }
                    return call;
                }
                finally
                {
                    if (transaction != null)
                    {
                        if (transaction.Connection != null) transaction.Rollback();
                        transaction.Dispose();
                    }
                }
            }
        }

        private static ThreadProcedureCall ListThreadsRaw(ScratchDatabase db, Dictionary<string, object> extra = null, string user = null,
            bool inTransaction = false)
        {
            var now = DateTime.UtcNow;
            var args = Args("reason_code", 1, "from_utc", now.AddDays(-60), "to_utc", now.AddHours(1));
            if (extra != null) foreach (var pair in extra) args[pair.Key] = pair.Value;
            return CallThreadsProcedure(db, "conversation_content.list_threads", args, user, inTransaction);
        }

        private static ThreadProcedureCall ReadThreadRaw(ScratchDatabase db, Dictionary<string, object> extra = null, string user = null,
            bool inTransaction = false)
        {
            var args = Args("reason_code", 1);
            if (extra != null) foreach (var pair in extra) args[pair.Key] = pair.Value;
            return CallThreadsProcedure(db, "conversation_content.read_thread", args, user, inTransaction);
        }

        private static string RawLetters(ThreadProcedureCall call) => call.Tables.Count == 0 ? "<no result>" :
            string.Join(",", call.Tables[0].Rows.Cast<DataRow>().Select(row => Letter(Convert.ToInt32(row["session_id"]))));

        [TestMethod]
        public void ListThreadsListsEachThreadWithContentOnce_NewestFirst_DescribedFromAllItHolds()
        {
            using (var db = ThreadsDatabase())
            {
                var ids = ThreadGraphIds(db);
                var now = DateTime.UtcNow;
                var all = ListThreads(db);

                Assert.AreEqual("F,G,C,B,E,A", Letters(all.Threads), "Newest first, by the message each is listed at. D holds no content.");
                Assert.AreEqual(0, all.Matches.Count, "Only a search returns matches.");
                Assert.IsFalse(all.MoreAvailable);

                var b = all.Threads.Single(t => t.SessionId == 2);
                Assert.IsTrue(b.EarlierNotKept, "B's opening turn expired.");
                Assert.AreEqual(2, b.MessageCount);
                Assert.AreEqual(1, b.PromptCount);
                Assert.AreEqual("b3", ids[b.PreviewInteractionId.Value], "The preview is the first prompt B still holds.");
                Assert.AreEqual("What is the budget for next year?", b.PreviewText);
                Assert.AreEqual(ConversationInteractionKind.Prompt, b.PreviewKind);
                Assert.AreEqual("Teams", b.AppClass);
                Assert.AreEqual(1, b.UserId);
                Assert.AreEqual(ThreadCreatedUtc(db, "b1"), b.ThreadStartedUtc, "A thread starts with its first message, kept or not.");

                var e = all.Threads.Single(t => t.SessionId == 5);
                Assert.IsTrue(e.EarlierNotKept, "E's prompt has no content.");
                Assert.AreEqual(ConversationInteractionKind.Response, e.PreviewKind, "With no prompt kept, the preview is the first message kept.");
                Assert.IsNull(e.PreviewText);
                Assert.IsNull(e.PreviewFormat);
                Assert.AreEqual("A summary about kiwi fruit", e.PreviewSummary);
                Assert.IsNull(e.AppClass);

                var a = all.Threads.Single(t => t.SessionId == 1);
                Assert.AreEqual(4, a.MessageCount);
                Assert.AreEqual(2, a.PromptCount);
                Assert.AreEqual("a1", ids[a.PreviewInteractionId.Value]);
                Assert.AreEqual(ConversationContentFormat.Text, a.PreviewFormat);
                Assert.AreEqual("Word", a.AppClass);
                Assert.IsFalse(a.EarlierNotKept);
                Assert.AreEqual("a4", ids[a.ListedInteractionId], "Listed at its newest message.");

                var c = all.Threads.Single(t => t.SessionId == 3);
                Assert.AreEqual(30, c.MessageCount);
                Assert.AreEqual(15, c.PromptCount);
                Assert.AreEqual("Question 1", c.PreviewText);
                Assert.AreEqual("BizChat", c.AppClass);
                Assert.AreEqual(2, c.UserId);

                var audit = ThreadsAuditRow(db, all.AuditId);
                Assert.AreEqual(1, Convert.ToInt32(audit["read_kind"]), "1 is list_threads.");
                Assert.IsNull(audit["search_text"]);
                Assert.IsNull(audit["scope_session_id"]);
                Assert.AreEqual(6, Convert.ToInt32(audit["rows_materialized"]));
                Assert.AreEqual(6, Convert.ToInt32(audit["content_items_materialized"]));
                Assert.IsNotNull(audit["materialized_utc"], "The audit row records that the read finished.");
                Assert.IsTrue(all.RetainedFromUtc.HasValue && Math.Abs((all.RetainedFromUtc.Value - now.AddDays(-30)).TotalMinutes) < 10,
                    $"Retention is 30 days, but content is kept from {all.RetainedFromUtc:o}.");

                Assert.AreEqual("B,E,A", Letters(ListThreads(db, r => r.UserId = 1).Threads));
                Assert.AreEqual("F,G,C", Letters(ListThreads(db, r => r.UserId = 2).Threads));

                var seeded = ThreadCreatedUtc(db, "a1").AddDays(5);
                Assert.AreEqual("B,E", Letters(ListThreads(db, r => { r.FromUtc = seeded.AddDays(-4); r.ToUtc = seeded.AddDays(-1.5); }).Threads));
                var cut = ListThreads(db, r => { r.FromUtc = seeded.AddDays(-1.5); r.ToUtc = seeded.AddDays(-1).AddSeconds(150); });
                Assert.AreEqual("C", Letters(cut.Threads));
                Assert.AreEqual("c14", ids[cut.Threads[0].ListedInteractionId], "Listed at its newest message before the period ends.");
                Assert.AreEqual(30, cut.Threads[0].MessageCount, "Described from all it holds, not only the period.");
            }
        }

        [TestMethod]
        public void ListThreadsPagesByThreadsOrByMessagesRead_ListingEachThreadOnce()
        {
            using (var db = ThreadsDatabase())
            {
                var byThreads = ListThreadPages(db, r => r.MaxThreads = 2);
                Assert.AreEqual("F,G|C,B|E,A", string.Join("|", byThreads.Select(p => Letters(p.Threads))));
                Assert.AreEqual("True,True,False", string.Join(",", byThreads.Select(p => p.MoreAvailable)));

                var byScanned = ListThreadPages(db, r => r.MaxScanned = 3, maxPages: 60);
                var listed = byScanned.SelectMany(p => p.Threads).Select(t => Letter(t.SessionId)).OrderBy(l => l, StringComparer.Ordinal);
                Assert.AreEqual("A,B,C,E,F,G", string.Join(",", listed), "Each thread once, wherever the pages fall.");
                Assert.IsTrue(byScanned.All(p => p.Scanned <= 3), "Scanned: " + string.Join(",", byScanned.Select(p => p.Scanned)));
            }
        }

        [TestMethod]
        public void SearchFindsTheThreadOfEachMatch_IgnoringCaseAndAccents_InEveryStoredForm()
        {
            using (var db = ThreadsDatabase())
            {
                var ids = ThreadGraphIds(db);
                // Matches come newest first, and each thread's end at its first certain one: a match in HTML or an
                // envelope may be in markup, so it is not certain.
                var cases = new (string Search, string Threads, string Matches, string Certain)[]
                {
                    ("contoso", "A", "a2,a1", "False,True"),
                    ("Contoso & Fabrikam", "A", "a2", "False"),
                    ("milestones", "A", "a2", "True"),
                    ("say \"welcome\"", "A", "a4", "False"),
                    (@"C:\temp", "A", "a4", "False"),
                    ("caf\u00e9", "A", "a4,a3", "False,True"),
                    ("CAFE", "A", "a3", "True"),
                    ("zebra", "", "", ""),
                    ("budget", "B", "b4", "True"),
                    ("kiwi", "E", "e2", "True"),
                    ("Question 1", "C", "c29", "True"),
                    ("[a-z]%", "", "", ""),
                };
                foreach (var (search, threads, matches, certain) in cases)
                {
                    var result = ListThreads(db, r => r.Search = search);
                    Assert.AreEqual(threads, Letters(result.Threads), $"Threads for '{search}'.");
                    Assert.AreEqual(matches, MatchIds(ids, result.Matches), $"Matches for '{search}'.");
                    Assert.AreEqual(certain, string.Join(",", result.Matches.Select(m => m.Certain)), $"Certain for '{search}'.");
                }

                var milestones = ListThreads(db, r => r.Search = "milestones").Matches.Single();
                Assert.IsFalse(milestones.InBody);
                Assert.IsTrue(milestones.InSummary);
                Assert.IsNull(milestones.BodyText, "Only the part that matched is returned.");
                Assert.AreEqual("A launch plan with milestones", milestones.SummaryText);
                Assert.AreEqual(1, milestones.Turn);

                var contoso = ListThreads(db, r => r.Search = "contoso").Matches;
                Assert.AreEqual("1,1", Turns(contoso.Select(m => m.Turn)));
                Assert.AreEqual("Html,Text", string.Join(",", contoso.Select(m => m.BodyFormat)));
                Assert.AreEqual("Draft a project plan for the Contoso launch", contoso[1].BodyText);

                Assert.AreEqual("2", Turns(ListThreads(db, r => r.Search = "budget").Matches.Select(m => m.Turn)),
                    "b4 answers B's second prompt: the expired first one still counts.");
                var kiwi = ListThreads(db, r => r.Search = "kiwi").Matches.Single();
                Assert.AreEqual(1, kiwi.Turn, "e1 has no content but is still E's first prompt.");
                Assert.IsTrue(kiwi.InSummary);

                var question = ListThreads(db, r => r.Search = "Question 1");
                Assert.AreEqual(15, question.Matches.Single().Turn, "c29 is \"Question 15\".");
                var audit = ThreadsAuditRow(db, question.AuditId);
                Assert.AreEqual(1, Convert.ToInt32(audit["read_kind"]));
                Assert.AreEqual("Question 1", audit["search_text"], "The audit records what was searched for.");
                Assert.AreEqual(2, Convert.ToInt32(audit["rows_materialized"]));
                Assert.AreEqual(2, Convert.ToInt32(audit["content_items_materialized"]));

                var padded = ListThreadsRaw(db, Args("search", "  kiwi  "));
                Assert.AreEqual(0, padded.Number, padded.Message);
                Assert.AreEqual("E", RawLetters(padded));
                Assert.AreEqual("kiwi", ThreadsAuditRow(db, (long?)padded.Outputs["audit_id"])["search_text"],
                    "The procedure trims the text before it searches for it and audits it.");

                Assert.AreEqual("", Letters(ListThreads(db, r => { r.Search = "question"; r.UserId = 1; }).Threads), "C is bo's.");

                var summarise = ListThreadPages(db, r => { r.Search = "summarise"; r.MaxThreads = 1; });
                Assert.AreEqual("F:f1|G:g1", string.Join("|", summarise.Select(p => Letters(p.Threads) + ":" + MatchIds(ids, p.Matches))));
                Assert.AreEqual("True,False", string.Join(",", summarise.Select(p => p.MoreAvailable)));
            }
        }

        [TestMethod]
        public void SearchAndReadThreadCutTheirPagesAtAbout16MbOfText()
        {
            using (var db = ThreadsDatabase(bigBodies: true))
            {
                var ids = ThreadGraphIds(db);

                var search = ListThreadPages(db, r => r.Search = "bigword");
                Assert.AreEqual("F:f2|G:g4|G:g2", string.Join("|", search.Select(p => Letters(p.Threads) + ":" + MatchIds(ids, p.Matches))),
                    "Each body is about 9 MB, so each page holds one, and G comes back on two pages.");
                Assert.AreEqual("True,True,False", string.Join(",", search.Select(p => p.MoreAvailable)));

                var read = ReadThreadPages(db, 7);
                Assert.AreEqual("r-g1,r-g2,r-g3|r-g4", string.Join("|", read.Select(p => RequestIds(p.Rows))));
                Assert.AreEqual("True,False", string.Join(",", read.Select(p => p.MoreAvailable)));
            }
        }

        [TestMethod]
        public void ReadThreadReadsOneThreadOldestFirst_WithItsTurnsItsAppAndWhetherItsStartExpired()
        {
            using (var db = ThreadsDatabase())
            {
                var c = ReadThreadPages(db, 3, r => r.MaxRows = 10);
                Assert.AreEqual("10,10,10", string.Join(",", c.Select(p => p.Rows.Count)));
                Assert.AreEqual("True,True,False", string.Join(",", c.Select(p => p.MoreAvailable)));
                var rows = c.SelectMany(p => p.Rows).ToList();
                Assert.AreEqual(string.Join(",", Enumerable.Range(1, 15).Select(k => $"{k},{k}")), Turns(rows.Select(r => r.Turn)));
                Assert.AreEqual(string.Join(",", Enumerable.Repeat("Prompt,Response", 15)), string.Join(",", rows.Select(r => r.Kind)));

                var b = ReadThread(db, 2);
                Assert.AreEqual("r-b3,r-b4", RequestIds(b.Rows));
                Assert.AreEqual("2,2", Turns(b.Rows.Select(r => r.Turn)));
                Assert.IsTrue(b.EarlierNotKept);
                Assert.AreEqual(1, b.ThreadUserId);
                Assert.AreEqual("Teams", b.AppClass);
                Assert.AreEqual(ThreadCreatedUtc(db, "b1"), b.ThreadStartedUtc);
                Assert.IsFalse(b.MoreAvailable);
                Assert.IsNull(b.Rows[0].SummaryOutcome);
                Assert.AreEqual(ResponseSummaryOutcome.NothingToSummarise, b.Rows[1].SummaryOutcome);
                Assert.IsTrue(b.Rows.All(r => r.SummaryText == null));

                var audited = ReadThread(db, 2, r => { r.Search = "budget"; r.CaseReference = "CASE-1"; });
                var audit = ThreadsAuditRow(db, audited.AuditId);
                Assert.AreEqual(2, Convert.ToInt32(audit["read_kind"]), "2 is read_thread.");
                Assert.AreEqual(2, Convert.ToInt32(audit["scope_session_id"]));
                Assert.AreEqual(1, Convert.ToInt32(audit["scope_user_id"]), "The audit records whose thread it was.");
                Assert.AreEqual("budget", audit["search_text"], "And the search that led to it.");
                Assert.AreEqual("CASE-1", audit["case_reference"]);
                Assert.AreEqual(2, Convert.ToInt32(audit["rows_materialized"]));
                Assert.AreEqual(2, Convert.ToInt32(audit["content_items_materialized"]));
                Assert.IsNotNull(audit["materialized_utc"]);

                var missing = ReadThread(db, 999);
                Assert.AreEqual(0, missing.Rows.Count);
                Assert.IsNull(missing.ThreadUserId);
                Assert.IsNull(missing.ThreadStartedUtc);
                Assert.IsNull(missing.AppClass);
                Assert.IsFalse(missing.EarlierNotKept);
                Assert.IsNull(missing.ResumeAfterCreatedUtc);

                var d = ReadThread(db, 4);
                Assert.AreEqual(0, d.Rows.Count, "D holds no content.");
                Assert.IsTrue(d.EarlierNotKept);
                Assert.AreEqual(2, d.ThreadUserId);
                Assert.IsNull(d.AppClass);

                var e = ReadThread(db, 5);
                Assert.AreEqual("r-e2", RequestIds(e.Rows));
                Assert.IsNull(e.Rows[0].BodyText);
                Assert.AreEqual("A summary about kiwi fruit", e.Rows[0].SummaryText);
                Assert.AreEqual(1, e.Rows[0].Turn);
                Assert.IsTrue(e.EarlierNotKept);
                Assert.IsNull(e.AppClass);

                var a = ReadThread(db, 1);
                Assert.AreEqual("r-a1,r-a2,r-a3,r-a4", RequestIds(a.Rows));
                Assert.AreEqual("Text,Html,Text,Envelope", string.Join(",", a.Rows.Select(r => r.BodyFormat)));
                Assert.AreEqual("1,1,2,2", Turns(a.Rows.Select(r => r.Turn)));
                Assert.AreEqual("none,Summary,none,none", string.Join(",", a.Rows.Select(r => r.SummaryOutcome?.ToString() ?? "none")));
                Assert.AreEqual("Add a caf\u00e9 opening and a r\u00e9sum\u00e9 review", a.Rows[2].BodyText);
                Assert.IsFalse(a.EarlierNotKept);
                Assert.AreEqual("Word", a.AppClass);
                var card = JObject.Parse((string)JObject.Parse(a.Rows[3].BodyText)["attachments"][0]["content"]);
                Assert.AreEqual("Caf\u00e9 opening: say \"welcome\" and copy C:\\temp\\plan.docx", (string)card["body"][0]["text"],
                    "The envelope comes back exactly as stored.");
            }
        }

        [TestMethod]
        public void ThreadProceduresRefuseWhatReadConversationsRefuses_WithoutAnAuditRow()
        {
            using (var db = ThreadsDatabase())
            {
                var auditRows = Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit");
                var now = DateTime.UtcNow;

                foreach (var call in new[] { ListThreadsRaw(db, inTransaction: true), ReadThreadRaw(db, Args("session_id", 1), inTransaction: true) })
                {
                    Assert.AreEqual(50000, call.Number, call.Message);
                    StringAssert.Contains(call.Message, "[51110]");
                    Assert.AreEqual(1, call.TranCount, "Refused with RAISERROR, so the caller's transaction is left as it was.");
                }

                var refusals = new (string Name, Func<ThreadProcedureCall> Call, int Number)[]
                {
                    ("list as an ordinary writer", () => ListThreadsRaw(db, user: "u_writer"), ConversationContentStore.NotAReader),
                    ("read as an ordinary writer", () => ReadThreadRaw(db, Args("session_id", 1), "u_writer"), ConversationContentStore.NotAReader),
                    ("list for a portal user as a writer",
                        () => ListThreadsRaw(db, Args("portal_user_upn", ThreadsPortalUpn, "portal_user_object_id", Guid.Empty), "u_writer"),
                        ConversationContentStore.PortalReadRefused),
                    ("read for a portal user without an object id",
                        () => ReadThreadRaw(db, Args("session_id", 1, "portal_user_upn", ThreadsPortalUpn), "u_service"),
                        ConversationContentStore.PortalReadRefused),
                    ("list for a blank portal user",
                        () => ListThreadsRaw(db, Args("portal_user_upn", "  ", "portal_user_object_id", Guid.Empty), "u_service"),
                        ConversationContentStore.PortalReadRefused),
                    ("list without a reason", () => ListThreadsRaw(db, Args("reason_code", 0)), ConversationContentStore.ReasonMissing),
                    ("read with an unknown reason", () => ReadThreadRaw(db, Args("session_id", 1, "reason_code", 6)), ConversationContentStore.ReasonMissing),
                    ("list with a long case reference", () => ListThreadsRaw(db, Args("case_reference", new string('x', 101))),
                        ConversationContentStore.CaseReferenceTooLong),
                    ("read with a long case reference", () => ReadThreadRaw(db, Args("session_id", 1, "case_reference", new string('x', 101))),
                        ConversationContentStore.CaseReferenceTooLong),
                    ("list a reversed period", () => ListThreadsRaw(db, Args("from_utc", now, "to_utc", now.AddDays(-1))),
                        ConversationContentStore.RangeRefused),
                    ("list 93 days", () => ListThreadsRaw(db, Args("from_utc", now.AddDays(-93), "to_utc", now)), ConversationContentStore.RangeRefused),
                    ("list no threads a page", () => ListThreadsRaw(db, Args("max_threads", 0)), 51116),
                    ("list 201 threads a page", () => ListThreadsRaw(db, Args("max_threads", 201)), 51116),
                    ("list scanning 100,001 messages", () => ListThreadsRaw(db, Args("max_scanned", 100001)), 51116),
                    ("read no rows a page", () => ReadThreadRaw(db, Args("session_id", 1, "max_rows", 0)), 51116),
                    ("read 1,001 rows a page", () => ReadThreadRaw(db, Args("session_id", 1, "max_rows", 1001)), 51116),
                    ("list from half a cursor", () => ListThreadsRaw(db, Args("after_created_utc", now)), 51117),
                    ("read from half a cursor", () => ReadThreadRaw(db, Args("session_id", 1, "after_interaction_id", 5)), 51117),
                    ("list a blank search", () => ListThreadsRaw(db, Args("search", "   ")), ConversationContentStore.SearchRefused),
                    ("list a search of 101 characters", () => ListThreadsRaw(db, Args("search", new string('x', 101))),
                        ConversationContentStore.SearchRefused),
                    ("read with an empty search", () => ReadThreadRaw(db, Args("session_id", 1, "search", "")), ConversationContentStore.SearchRefused),
                    ("read no thread", () => ReadThreadRaw(db, Args("session_id", null)), 51120),
                    ("list as a report reader", () => ListThreadsRaw(db, user: "u_datareader"), 229),
                    ("read as a report reader", () => ReadThreadRaw(db, Args("session_id", 1), "u_datareader"), 229),
                    ("list as an auditor", () => ListThreadsRaw(db, user: "u_auditor"), 229),
                };
                foreach (var (name, call, number) in refusals)
                {
                    var result = call();
                    Assert.AreEqual(number, result.Number, $"{name}: {result.Message}");
                }

                Assert.AreEqual(auditRows, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"), "A refusal is not audited as a read.");
                var longest = ListThreadsRaw(db, Args("search", new string('x', 100)));
                Assert.AreEqual(0, longest.Number, "A search of 100 characters is allowed: " + longest.Message);
            }
        }

        [TestMethod]
        public void TheServiceReadsThreadsForAPortalUser_ReadersReadThemDirectly_AndAuditorsSeeTheSearches()
        {
            using (var db = ThreadsDatabase())
            {
                var portal = ListThreadsRaw(db, Args("portal_user_upn", ThreadsPortalUpn, "portal_user_object_id", Guid.Empty), "u_service");
                Assert.AreEqual(0, portal.Number, portal.Message);
                Assert.AreEqual("F,G,C,B,E,A", RawLetters(portal));
                var audit = ThreadsAuditRow(db, (long?)portal.Outputs["audit_id"]);
                Assert.AreEqual(2, Convert.ToInt32(audit["access_path"]), "2 is a read by the service for a portal user.");
                Assert.AreEqual(ThreadsPortalUpn, audit["asserted_user_upn"]);
                Assert.AreEqual("u_service", audit["database_user"]);

                var portalRead = ReadThreadRaw(db, Args("session_id", 2, "portal_user_upn", ThreadsPortalUpn, "portal_user_object_id", Guid.Empty), "u_service");
                Assert.AreEqual(0, portalRead.Number, portalRead.Message);
                Assert.AreEqual(2, portalRead.Tables[0].Rows.Count);
                Assert.AreEqual("Teams", portalRead.Outputs["app_class"], "The service can read the app classes it is granted.");

                var readerSearch = ListThreadsRaw(db, Args("search", "kiwi"), "u_reader");
                Assert.AreEqual(0, readerSearch.Number, readerSearch.Message);
                Assert.AreEqual("E", RawLetters(readerSearch));
                var readerRead = ReadThreadRaw(db, Args("session_id", 1), "u_reader");
                Assert.AreEqual(0, readerRead.Number, readerRead.Message);
                Assert.AreEqual(4, readerRead.Tables[0].Rows.Count);
                Assert.AreEqual("Word", readerRead.Outputs["app_class"]);

                var now = DateTime.UtcNow;
                var audits = CallThreadsProcedure(db, "conversation_content.read_access_audit",
                    Args("from_utc", now.AddHours(-1), "to_utc", now.AddHours(1), "max_rows", 1000), "u_auditor");
                Assert.AreEqual(0, audits.Number, audits.Message);
                CollectionAssert.IsSubsetOf(new[] { "read_kind", "scope_session_id", "search_text" },
                    audits.Tables[0].Columns.Cast<DataColumn>().Select(column => column.ColumnName).ToList());
                Assert.IsTrue(audits.Tables[0].Rows.Cast<DataRow>().Any(row => Equals(row["search_text"], "kiwi")),
                    "The auditor sees what a reader searched for.");
            }
        }

        /// <summary>
        /// With its predecessor unstamped the script stops before it changes anything and, run as sqlcmd runs it, leaves the
        /// session usable. The batches it skips still compile, so "Invalid column name 'read_kind'" errors follow the first,
        /// as its header says.
        /// </summary>
        [TestMethod]
        public void WithoutItsPredecessorStampedTheThreadsScriptChangesNothing_AndLeavesTheSessionUsable()
        {
            using (var db = ThreadsBaseDatabase())
            {
                db.Execute($"DELETE dbo.__MigrationHistory WHERE MigrationId = N'{MigrationId}';");

                List<string> errors;
                bool laterStatementRan;
                using (var connection = new SqlConnection(db.ConnectionString))
                {
                    connection.Open();
                    errors = RunLikeSqlcmd(connection, ThreadsScript());
                    laterStatementRan = Equals(Scalar(connection, "SELECT 42;"), 42);
                }

                Assert.IsTrue(errors.Count > 0 && errors[0].Contains(MigrationId) && errors[0].Contains("NOT stamped"),
                    string.Join(Environment.NewLine, errors));
                Assert.IsTrue(laterStatementRan, "The script's last SET NOEXEC OFF must restore the session, so a later statement runs.");
                Assert.IsNull(db.Scalar("SELECT OBJECT_ID(N'conversation_content.list_threads')"));
                Assert.IsNull(db.Scalar("SELECT COL_LENGTH(N'conversation_content.read_audit', N'read_kind')"));
                Assert.AreEqual(0, ThreadsStampCount(db));
            }
        }

        /// <summary>
        /// Re-running the predecessor's script puts back its validate_install, which fails on the new audit columns, as this
        /// script's header warns. Running this script again repairs that and keeps the audit and the stamp.
        /// </summary>
        [TestMethod]
        public void TheThreadsScriptStampsAndValidates_AndRunningItAgainRepairsARerunOfItsPredecessor()
        {
            using (var db = ThreadsDatabase())
            {
                Assert.AreEqual(1, ThreadsStampCount(db));
                db.Execute("EXEC conversation_content.validate_install;");
                Assert.AreEqual(2, Count(db, "SELECT COUNT(*) FROM sys.procedures WHERE object_id IN " +
                    "(OBJECT_ID(N'conversation_content.list_threads'), OBJECT_ID(N'conversation_content.read_thread'))"));
                var columns = ThreadsQuery(db,
                    "SELECT c.name + N' ' + t.name + CASE WHEN t.name = N'nvarchar' THEN CONCAT(N'(', c.max_length / 2, N')') ELSE N'' END AS d " +
                    "FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id " +
                    "WHERE c.object_id = OBJECT_ID(N'conversation_content.read_audit') AND c.is_nullable = 1 " +
                    "AND c.name IN (N'read_kind', N'scope_session_id', N'search_text') ORDER BY c.name").Rows.Cast<DataRow>().Select(row => (string)row["d"]);
                Assert.AreEqual("read_kind tinyint,scope_session_id int,search_text nvarchar(100)", string.Join(",", columns));

                var listed = ListThreads(db);

                var predecessorErrors = RunLikeSqlcmd(db, Script());
                Assert.IsTrue(predecessorErrors.Any(error => error.Contains("read_kind")), string.Join(Environment.NewLine, predecessorErrors));
                var stale = Assert.ThrowsException<SqlException>(() => db.Execute("EXEC conversation_content.validate_install;"));
                StringAssert.Contains(stale.Message, "read_kind");

                db.ExecuteScript(ThreadsScript(), quotedIdentifierOn: false);

                Assert.AreEqual(1, ThreadsStampCount(db), "Already stamped, so the row is not duplicated.");
                db.Execute("EXEC conversation_content.validate_install;");
                Assert.AreEqual(1, Convert.ToInt32(ThreadsAuditRow(db, listed.AuditId)["read_kind"]), "The audit is kept.");
            }
        }

        [TestMethod]
        public void ThreadSearchIgnoresAccents_InADatabaseWhoseCollationIsNotTheServers()
        {
            using (var db = ThreadsDatabase(collation: ScratchDatabase.CollationUnlikeTheServers()))
            {
                var ids = ThreadGraphIds(db);

                var cafe = ListThreads(db, r => r.Search = "caf\u00e9");
                Assert.AreEqual("A", Letters(cafe.Threads));
                Assert.AreEqual("a4,a3", MatchIds(ids, cafe.Matches));
                Assert.AreEqual("a3", MatchIds(ids, ListThreads(db, r => r.Search = "CAFE").Matches));
                Assert.AreEqual(4, ReadThread(db, 1).Rows.Count);
            }
        }

        [TestMethod]
        public void CurrentSchema_SearchDoesNotShowBodyOrSummaryMatchesThatDropAUnicodeLetter()
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                db.Execute(@"
                        DECLARE @false nvarchar(max) = N'q' + NCHAR(2160) + N'z';
                        DECLARE @true nvarchar(max) = @false + N' Qź';
                        UPDATE b SET body = COMPRESS(CASE i.graph_interaction_id WHEN N'a3' THEN @false ELSE @true END),
                            char_count = CASE i.graph_interaction_id WHEN N'a3' THEN LEN(@false) ELSE LEN(@true) END
                        FROM conversation_content.interaction_bodies b JOIN dbo.copilot_interactions i ON i.id = b.interaction_id
                        WHERE i.graph_interaction_id IN (N'a3', N'b3');
                        UPDATE conversation_content.response_summaries SET summary = @false
                        WHERE interaction_id = (SELECT id FROM dbo.copilot_interactions WHERE graph_interaction_id = N'e2');");
                var result = ListThreads(db, r => r.Search = "qz");
                CollectionAssert.AreEquivalent(new[] { 1, 2, 5 }, result.Matches.Where(m => m.Certain).Select(m => m.SessionId).ToArray(),
                    "The released SQL collation can return these as certain candidates.");
                var verified = ConversationThreadText.Threads(result, "qz", null).Single();
                Assert.AreEqual(2, verified.ConversationId);
                Assert.AreEqual("Qź", verified.Match.Text, "The later visible match, not the intervening letter, is highlighted.");
            }
        }

        [DataTestMethod]
        [DataRow(1, "It's", "It's", false)]
        [DataRow(1, "quarterly forecast", "quarterly forecast", false)]
        [DataRow(1, "Δ/road", "Δ/road", false)]
        [DataRow(1, "café/trail", "café/trail", false)]
        [DataRow(2, "ab", "ÁB", false)]
        [DataRow(2, "a\u0870b", "a\u0870b", true)]
        public async Task CurrentSchema_KeywordSearchDoesNotCertifyAbsenceWhenVisibleTextWasNotACandidate(
            int threadId, string search, string visibleMatch, bool expectHit)
        {
            using (var db = ThreadsDatabase())
            {
                db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
                db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
                UpgradeThreadPaging(db);
                SeedVisibleSearchCounterexamples(db);
                db.Execute(@"
                    UPDATE conversation_content.capture_state
                    SET full_capture_since_utc = DATEADD(DAY, -10, SYSUTCDATETIME()),
                        summaries_since_utc = DATEADD(DAY, -10, SYSUTCDATETIME()),
                        covered_from_utc = DATEADD(DAY, -10, SYSUTCDATETIME()), last_cycle_utc = SYSUTCDATETIME();");
                var now = DateTime.UtcNow;
                var source = new SqlConversationContentSource(db.ConnectionString);
                var visible = ReadThread(db, threadId).Rows.Select(ConversationThreadText.Message);
                Assert.IsTrue(visible.Any(m => m.Text?.Contains(visibleMatch) == true));
                using (var host = new PortalTestHost(new[] { typeof(ConversationContentAPIController) },
                    ConversationContentApiTests.Viewer(PortalRoles.ConversationContent), PortalAccessPolicy.Enforcing,
                    _ => new ConversationContentAPIController(() => source, () => now)))
                {
                    var request = new
                    {
                        from = now.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        to = now.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        search,
                        app = threadId == 2 ? "Teams" : null,
                    };
                    using (var response = await host.Client.PostAsync("api/ConversationContent/threads",
                        new StringContent(JObject.FromObject(request).ToString(), Encoding.UTF8, "application/json")))
                    {
                        var text = await response.Content.ReadAsStringAsync();
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
                        var result = JObject.Parse(text);
                        Assert.AreEqual(ConversationCoverageStates.Covered, (string)result["coverage"]["text"]);
                        Assert.AreEqual(ConversationCoverageStates.Covered, (string)result["coverage"]["summaries"]);
                        Assert.IsFalse((bool)result["moreAvailable"]);
                        var hits = (JArray)result["threads"];
                        if (!expectHit && hits.Count == 0)
                            Assert.AreEqual(ConversationResultStates.Unavailable, (string)result["resultState"]);
                        else
                        {
                            var hit = hits.Single();
                            Assert.AreEqual(threadId, (int)hit["conversationId"]);
                            Assert.AreEqual(visibleMatch, (string)hit["match"]["text"]);
                        }
                    }
                }
            }
        }

        private static void SeedVisibleSearchCounterexamples(ScratchDatabase db) => db.Execute(@"
DECLARE @html nvarchar(max) = N'<p>' + REPLICATE(CAST(N'α ' AS nvarchar(max)), 5000)
    + N'It&#39;s the quarterly&nbsp;<b>forecast</b></p>';
DECLARE @envelope nvarchar(max) = N'{""v"":1,""body"":{""contentType"":""text"",""content"":""Contoso \u0394\/road""},'
    + N'""attachments"":[{""attachmentId"":""a"",""contentType"":""application/vnd.microsoft.card.adaptive"",'
    + N'""name"":""quarterly forecast"",""content"":""{\""type\"":\""TextBlock\"",\""text\"":\""caf\\u00e9\\/trail\""}""}]}';
UPDATE b SET body = COMPRESS(x.body), char_count = DATALENGTH(x.body) / 2
FROM conversation_content.interaction_bodies b JOIN dbo.copilot_interactions i ON i.id = b.interaction_id
JOIN (VALUES (N'a2', @html), (N'a4', @envelope), (N'b3', N'An ÁB example'), (N'b4', N'An a' + NCHAR(2160) + N'b example'))
    x(graph_id, body) ON i.graph_interaction_id = x.graph_id;");
    }
}
