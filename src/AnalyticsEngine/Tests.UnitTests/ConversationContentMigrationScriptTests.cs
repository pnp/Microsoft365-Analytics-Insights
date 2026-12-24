extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent;
using AnalyticsWeb::Web.AnalyticsWeb.Security;
using Common.Entities.Config;
using Common.Entities.ConversationContent;
using Common.Entities.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Tests.UnitTests.FakeLoaderClasses;
using WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory;

namespace Tests.UnitTests
{
    /// <summary>
    /// The manual upgrade script for <see cref="AddCopilotConversationContent"/>, and the rules it puts on conversation
    /// content: report readers and ordinary writers cannot touch the content tables, members of
    /// conversation_content_reader read only through the audited procedure, only the service role stores, expires and
    /// reads for the portal, capture honours the switch and its epoch, reads honour retention, and an interrupted or
    /// drifted install is repaired or refused rather than stamped. Principals are users without login, impersonated with
    /// EXECUTE AS USER.
    /// </summary>
    [TestClass]
    public partial class ConversationContentMigrationScriptTests
    {
        private const string MigrationId = "202612041500001_AddCopilotConversationContent";
        private const string PredecessorId = "202612041400001_IndexAgentProfileLookups";
        private const string PredecessorModel = "0x1F8B0800AABBCCDD";
        private const string PortalUser = "@portal_user_upn = N'admin@contoso.com', @portal_user_object_id = '00000000-0000-0000-0000-000000000000'";

        private const string Window = "DECLARE @from datetime = DATEADD(DAY, -1, GETUTCDATE()), @to datetime = DATEADD(HOUR, 1, GETUTCDATE());\r\n";

        private const string ReadAsReader = Window +
            "EXEC conversation_content.read_conversations @reason_code = 1, @case_reference = N'CASE-0001', @from_utc = @from, @to_utc = @to;";

        private static string Script()
        {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null)
            {
                var candidate = Path.Combine(directory.FullName, "Common", "Entities", "Migrations", MigrationId + ".manual.sql");
                if (File.Exists(candidate)) return File.ReadAllText(candidate);
                directory = directory.Parent;
            }

            Assert.Fail($"Could not find {MigrationId}.manual.sql by walking up from the test assembly.");
            return null;
        }

        /// <summary>
        /// The tables the migration refers to, in the columns it uses, plus the predecessor stamp when asked for.
        /// Interaction 1 is a prompt from ten minutes ago; 2 and 3 are a prompt and its response from two minutes ago.
        /// u_runtime is the App Service identity as the installer sets it up, which adds it to
        /// conversation_content_service before the upgrade runs; u_service has nothing but that role; u_writer is an
        /// ordinary writer (db_datareader, db_datawriter and EXECUTE) and must get nowhere.
        /// </summary>
        private static ScratchDatabase NewDatabase(bool stampPredecessor = true)
        {
            var db = ScratchDatabase.Create("conversationcontent");
            try
            {
                db.Execute(@"
CREATE TABLE dbo.__MigrationHistory (
    MigrationId nvarchar(150) NOT NULL CONSTRAINT PK___MigrationHistory PRIMARY KEY,
    ContextKey nvarchar(300) NOT NULL,
    Model varbinary(max) NOT NULL,
    ProductVersion nvarchar(32) NOT NULL);
CREATE TABLE dbo.users (id int IDENTITY PRIMARY KEY, user_name nvarchar(450) NOT NULL);
CREATE TABLE dbo.copilot_interaction_types (id int IDENTITY PRIMARY KEY, name nvarchar(100) NOT NULL UNIQUE);
CREATE TABLE dbo.copilot_interaction_sessions (id int IDENTITY PRIMARY KEY, session_ref nvarchar(450) NOT NULL,
    user_id int NOT NULL REFERENCES dbo.users (id) ON DELETE CASCADE);
CREATE TABLE dbo.copilot_interactions (id int IDENTITY PRIMARY KEY, graph_interaction_id nvarchar(200) NOT NULL,
    session_id int NOT NULL REFERENCES dbo.copilot_interaction_sessions (id) ON DELETE CASCADE,
    user_id int NOT NULL REFERENCES dbo.users (id), request_id nvarchar(200) NULL,
    interaction_type_id int NULL REFERENCES dbo.copilot_interaction_types (id), created_utc datetime NOT NULL);
CREATE TABLE dbo.copilot_interaction_user_watermarks (id int IDENTITY PRIMARY KEY,
    user_id int NOT NULL REFERENCES dbo.users (id) ON DELETE CASCADE, last_interaction_utc datetime NULL,
    last_run_utc datetime NULL, consecutive_empty_or_failed int NOT NULL DEFAULT (0), skip_until_utc datetime NULL,
    last_error nvarchar(500) NULL);
CREATE UNIQUE INDEX IX_user_id ON dbo.copilot_interaction_user_watermarks (user_id);
INSERT dbo.users (user_name) VALUES (N'alex@contoso.com');
INSERT dbo.copilot_interaction_user_watermarks (user_id, last_interaction_utc) VALUES (1, DATEADD(MINUTE, -1, GETUTCDATE()));
INSERT dbo.copilot_interaction_types (name) VALUES (N'userPrompt'), (N'aiResponse');
INSERT dbo.copilot_interaction_sessions (session_ref, user_id) VALUES (N'contoso-thread', 1);
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc) VALUES
    (N'g1', 1, 1, N'r0', 1, DATEADD(MINUTE, -10, GETUTCDATE())),
    (N'g2', 1, 1, N'r1', 1, DATEADD(MINUTE, -2, GETUTCDATE())),
    (N'g3', 1, 1, N'r1', 2, DATEADD(MINUTE, -2, GETUTCDATE()));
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
ALTER ROLE db_datareader ADD MEMBER u_datareader;");
                if (stampPredecessor)
                {
                    db.Execute("INSERT INTO dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion) VALUES ("
                        + $"N'{PredecessorId}', N'Common.Entities.Migrations.Configuration', {PredecessorModel}, N'6.5.2');");
                }
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Applies the script, adds a reader and an auditor, switches capture and summaries on as the service, moves both
        /// epochs to five minutes ago, and offers all three messages and a summary of the response. Only the two created
        /// since the epoch are stored.
        /// </summary>
        private static ScratchDatabase UpgradedDatabaseWithContent()
        {
            var db = NewDatabase();
            try
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                db.Execute(@"CREATE USER u_reader WITHOUT LOGIN; ALTER ROLE conversation_content_reader ADD MEMBER u_reader;
CREATE USER u_auditor WITHOUT LOGIN; ALTER ROLE conversation_content_auditor ADD MEMBER u_auditor;");
                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 1, @summaries_enabled = 1, " +
                    "@retention_days = 30, @summary_model_deployment = N'contoso-summary', @audit_retention_days = 365;"));
                db.Execute("UPDATE conversation_content.capture_state SET full_capture_since_utc = DATEADD(MINUTE, -5, SYSUTCDATETIME()), " +
                    "summaries_since_utc = DATEADD(MINUTE, -5, SYSUTCDATETIME());");
                AsUser(db, "u_service", connection => Execute(connection, @"
DECLARE @bodies conversation_content.interaction_body_list;
INSERT @bodies (interaction_id, graph_created_utc, content_format, char_count, body) VALUES
    (1, DATEADD(MINUTE, -10, SYSUTCDATETIME()), 1, 22, COMPRESS(N'Contoso earlier prompt')),
    (2, DATEADD(MINUTE, -2, SYSUTCDATETIME()), 1, 24, COMPRESS(N'Contoso synthetic prompt')),
    (3, DATEADD(MINUTE, -2, SYSUTCDATETIME()), 1, 26, COMPRESS(N'Contoso synthetic response'));
DECLARE @captured int;
EXEC conversation_content.capture_interaction_bodies @bodies = @bodies, @captured = @captured OUTPUT;
IF @captured <> 2 THROW 50000, N'expected the two messages created since the epoch to be captured', 1;
DECLARE @summaries conversation_content.response_summary_list;
INSERT @summaries (interaction_id, graph_created_utc, outcome, summary, model_deployment)
VALUES (3, DATEADD(MINUTE, -2, SYSUTCDATETIME()), 1, N'Contoso summary', N'contoso-summary');
EXEC conversation_content.capture_response_summaries @summaries = @summaries, @captured = @captured OUTPUT;
IF @captured <> 1 THROW 50000, N'expected the summary to be captured', 1;"));
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Runs <paramref name="action"/> as a database user on a connection of its own. Not pooled: a pooled connection
        /// that is still impersonating cannot be reset for its next use. Without MARS: under MARS the impersonating batch
        /// and the next one can overlap on the server, which refuses the second with error 15408.
        /// </summary>
        private static T AsUser<T>(ScratchDatabase db, string user, Func<SqlConnection, T> action)
        {
            var unpooled = new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false, MultipleActiveResultSets = false };
            using (var connection = new SqlConnection(unpooled.ConnectionString))
            {
                connection.Open();
                Execute(connection, $"EXECUTE AS USER = N'{user}';");
                return action(connection);
            }
        }

        private static void AsUser(ScratchDatabase db, string user, Action<SqlConnection> action) =>
            AsUser(db, user, connection => { action(connection); return 0; });

        /// <summary>
        /// Runs <paramref name="sql"/> on <paramref name="connection"/>, giving up after <paramref name="commandTimeout"/>
        /// seconds (by default 30, SqlClient's own default), whatever the connection string says, so that no command a test
        /// runs itself, a rollback after a failure say, can hold the test up without end.
        /// </summary>
        private static int Execute(SqlConnection connection, string sql, int commandTimeout = 30)
        {
            using (var command = new SqlCommand(sql, connection) { CommandTimeout = commandTimeout })
            {
                return command.ExecuteNonQuery();
            }
        }

        /// <summary>Runs a scalar query on <paramref name="connection"/>, with a time-out as <see cref="Execute"/> has.</summary>
        private static object Scalar(SqlConnection connection, string sql, int commandTimeout = 30)
        {
            using (var command = new SqlCommand(sql, connection) { CommandTimeout = commandTimeout })
            {
                return command.ExecuteScalar();
            }
        }

        /// <summary>The interaction_id column of every result set the batch returns, in order.</summary>
        private static List<int> ReadIds(SqlConnection connection, string sql, int commandTimeout = 30)
        {
            var ids = new List<int>();
            using (var command = new SqlCommand(sql, connection) { CommandTimeout = commandTimeout })
            using (var reader = command.ExecuteReader())
            {
                do
                {
                    while (reader.Read()) ids.Add(Convert.ToInt32(reader["interaction_id"]));
                } while (reader.NextResult());
            }
            return ids;
        }

        private static int RowCount(SqlConnection connection, string sql)
        {
            var rows = 0;
            using (var command = new SqlCommand(sql, connection))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read()) rows++;
            }
            return rows;
        }

        private static object Status(ScratchDatabase db, string column) => AsUser(db, "u_service", connection =>
        {
            using (var command = new SqlCommand("EXEC conversation_content.get_content_status;", connection))
            using (var reader = command.ExecuteReader())
            {
                Assert.IsTrue(reader.Read(), "get_content_status always returns one row.");
                return reader[column];
            }
        });

        /// <summary>The store's status read, as <paramref name="user"/>.</summary>
        private static ConversationContentStatus StatusThroughTheStore(ScratchDatabase db, string user, DateTime? from = null, DateTime? to = null) =>
            AsUser(db, user, connection =>
                ConversationContentStore.ReadStatusAsync(connection, from, to, null, CancellationToken.None).GetAwaiter().GetResult());

        private static SqlException Refused(ScratchDatabase db, string user, string sql) =>
            Assert.ThrowsException<SqlException>(() => AsUser(db, user, connection => Execute(connection, sql)), $"{user}: {sql}");

        /// <summary>
        /// Runs a GO-separated script the way sqlcmd does by default: a failed batch is reported and the next one runs.
        /// </summary>
        private static List<string> RunLikeSqlcmd(ScratchDatabase db, string script)
        {
            using (var connection = new SqlConnection(db.ConnectionString))
            {
                connection.Open();
                return RunLikeSqlcmd(connection, script);
            }
        }

        /// <summary><see cref="RunLikeSqlcmd(ScratchDatabase, string)"/> on a connection the caller opened, in whatever
        /// state the caller left it.</summary>
        private static List<string> RunLikeSqlcmd(SqlConnection connection, string script) =>
            RunLikeSqlcmd(connection, script, commandTimeout: 0);

        /// <summary>
        /// <see cref="RunLikeSqlcmd(SqlConnection, string)"/> as a client with a command time-out of
        /// <paramref name="commandTimeout"/> seconds runs it (0 for none, as sqlcmd and SSMS have by default): the client
        /// cancels a batch still running then, which ends it without running a CATCH, and runs the next one. An error that
        /// leaves the connection closed is thrown instead of recorded: no later batch could run, and each would only say so.
        /// </summary>
        private static List<string> RunLikeSqlcmd(SqlConnection connection, string script, int commandTimeout)
        {
            var errors = new List<string>();
            Execute(connection, "SET QUOTED_IDENTIFIER OFF;");
            foreach (var batch in Regex.Split(script, @"^[ \t]*GO[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                try
                {
                    using (var command = new SqlCommand(batch, connection) { CommandTimeout = commandTimeout })
                    {
                        command.ExecuteNonQuery();
                    }
                }
                catch (SqlException ex) when (connection.State == ConnectionState.Open)
                {
                    errors.Add(ex.Message);
                }
            }
            return errors;
        }

        /// <summary>A session like sqlcmd's or SSMS's: its own, and without MARS, under which the server rolls back a
        /// transaction that a batch left open when the batch ends.</summary>
        private static string LikeSqlcmd(ScratchDatabase db) =>
            new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false, MultipleActiveResultSets = false }.ConnectionString;

        /// <summary>Opens a session like sqlcmd's (<see cref="LikeSqlcmd"/>) and runs <paramref name="setup"/> on it.</summary>
        private static SqlConnection OpenLikeSqlcmd(ScratchDatabase db, string setup)
        {
            var connection = new SqlConnection(LikeSqlcmd(db));
            try
            {
                connection.Open();
                Execute(connection, setup);
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        /// <summary>Where the manual script's linking step starts.</summary>
        private static int LinkingStep(string script)
        {
            var linking = script.IndexOf("-- AddCopilotConversationContent.Up_ForeignKeys_Sql", StringComparison.Ordinal);
            Assert.IsTrue(linking > 0, "The linking step was not found in the script.");
            return linking;
        }

        /// <summary>Where the manual script's check after the linking step starts.</summary>
        private static int LinkCheck(string script)
        {
            var check = script.IndexOf("/* Manual script only. sqlcmd and SSMS carry on past a failed batch", LinkingStep(script), StringComparison.Ordinal);
            Assert.IsTrue(check > 0, "The check after the linking step was not found in the script.");
            return check;
        }

        /// <summary>The read records' key to the watermarks, as the linking step adds it.</summary>
        private const string AddReadRecordKeySql = "ALTER TABLE conversation_content.user_reads WITH CHECK ADD CONSTRAINT " +
            "FK_conversation_content_user_reads_user FOREIGN KEY (user_id) " +
            "REFERENCES dbo.copilot_interaction_user_watermarks (user_id) ON DELETE CASCADE;";

        private static int Count(ScratchDatabase db, string sql) => Convert.ToInt32(db.Scalar(sql));

        private static int StampCount(ScratchDatabase db) =>
            Count(db, $"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{MigrationId}'");

        private static int DeniesToPublic(ScratchDatabase db) => Count(db,
            "SELECT COUNT(*) FROM sys.database_permissions WHERE class = 3 AND major_id = SCHEMA_ID(N'conversation_content') " +
            "AND grantee_principal_id = 0 AND state = 'D' AND permission_name IN (N'SELECT', N'INSERT', N'UPDATE', N'DELETE')");

        /// <summary>The conversation_content foreign keys that cascade from the interactions (content) or from the
        /// watermarks (read records): two and one once the upgrade has finished.</summary>
        private static int CascadingForeignKeys(ScratchDatabase db) => Count(db,
            "SELECT COUNT(*) FROM sys.foreign_keys WHERE referenced_object_id IN (OBJECT_ID(N'dbo.copilot_interactions'), " +
            "OBJECT_ID(N'dbo.copilot_interaction_user_watermarks')) " +
            "AND delete_referential_action = 1 AND is_disabled = 0 AND SCHEMA_NAME(schema_id) = N'conversation_content'");

        [TestMethod]
        public void RunningTheManualScriptCreatesTheGovernedStoreAndStampsIt()
        {
            using (var db = NewDatabase())
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                Assert.AreEqual("conversation_content_owner", db.Scalar(
                    "SELECT p.name FROM sys.schemas s JOIN sys.database_principals p ON p.principal_id = s.principal_id " +
                    "WHERE s.name = N'conversation_content' AND p.type = N'S' AND p.authentication_type = 0"),
                    "The schema must be owned by a user without login, so nothing in dbo can chain into it.");
                Assert.AreEqual(4, DeniesToPublic(db), "SELECT, INSERT, UPDATE and DELETE must be denied to public.");
                Assert.AreEqual(6, Count(db, "SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID(N'conversation_content')"));
                Assert.AreEqual(13, Count(db, "SELECT COUNT(*) FROM sys.procedures WHERE schema_id = SCHEMA_ID(N'conversation_content')"));
                Assert.AreEqual(3, Count(db, "SELECT COUNT(*) FROM sys.database_principals WHERE type = N'R' AND name IN " +
                    "(N'conversation_content_reader', N'conversation_content_auditor', N'conversation_content_service')"));
                Assert.AreEqual(3, CascadingForeignKeys(db));
                Assert.AreEqual(1, StampCount(db));
                Assert.AreEqual("yes", db.Scalar(
                    $"SELECT CASE WHEN (SELECT Model FROM dbo.__MigrationHistory WHERE MigrationId = N'{MigrationId}') = " +
                    $"(SELECT Model FROM dbo.__MigrationHistory WHERE MigrationId = N'{PredecessorId}') THEN 'yes' ELSE 'no' END"));
                db.Execute("EXEC conversation_content.validate_install;");
            }
        }

        [TestMethod]
        public void ReRunningTheManualScriptKeepsTheContentTheReadersAndTheStamp()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                Assert.AreEqual(1, StampCount(db), "The migration history row must not be duplicated.");
                Assert.AreEqual(2, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies"));
                Assert.AreEqual(1, Count(db, "SELECT IS_ROLEMEMBER(N'conversation_content_reader', N'u_reader')"));
                Assert.AreEqual(1, Count(db, "SELECT IS_ROLEMEMBER(N'conversation_content_service', N'u_runtime')"));
                Assert.AreEqual(4, DeniesToPublic(db));
            }
        }

        [TestMethod]
        public void WithoutItsPredecessorTheScriptChangesNothing()
        {
            using (var db = NewDatabase(stampPredecessor: false))
            {
                var error = Assert.ThrowsException<SqlException>(() => db.ExecuteScript(Script(), quotedIdentifierOn: false));

                StringAssert.Contains(error.Message, PredecessorId);
                StringAssert.Contains(error.Message, "NOT stamped");
                Assert.IsNull(db.Scalar("SELECT SCHEMA_ID(N'conversation_content')"));
                Assert.IsNull(db.Scalar("SELECT DATABASE_PRINCIPAL_ID(N'conversation_content_owner')"));
                Assert.AreEqual(0, StampCount(db));
            }
        }

        /// <summary>
        /// Stamped without its predecessor - a state only a hand edit of <c>__MigrationHistory</c> makes - the script must
        /// still stop before it changes anything, as the predecessor's own script does, and, run as sqlcmd runs it, leave the
        /// session usable (B-F1).
        /// </summary>
        [TestMethod]
        public void StampedWithoutItsPredecessorTheScriptStillChangesNothing()
        {
            using (var db = NewDatabase(stampPredecessor: false))
            {
                db.Execute("INSERT INTO dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion) VALUES ("
                    + $"N'{MigrationId}', N'Common.Entities.Migrations.Configuration', 0x1F8B0800AABBCCDD, N'6.5.2');");

                List<string> errors;
                bool laterStatementRan;
                using (var connection = new SqlConnection(db.ConnectionString))
                {
                    connection.Open();
                    errors = RunLikeSqlcmd(connection, Script());
                    laterStatementRan = Equals(Scalar(connection, "SELECT 42;"), 42);
                }

                Assert.IsTrue(errors.Count > 0 && errors[0].Contains(PredecessorId) && errors[0].Contains("NOT stamped"),
                    string.Join(Environment.NewLine, errors));
                Assert.IsTrue(laterStatementRan, "The script's last SET NOEXEC OFF must restore the session, so a later statement runs.");
                Assert.IsNull(db.Scalar("SELECT SCHEMA_ID(N'conversation_content')"), "Nothing may be created before the predecessor is stamped.");
                Assert.IsNull(db.Scalar("SELECT DATABASE_PRINCIPAL_ID(N'conversation_content_owner')"));
                Assert.AreEqual(1, StampCount(db), "Only the hand-made row.");
            }
        }

        /// <summary>
        /// The stamp batch checks the predecessor before it says "already stamped", so a stamp of this migration never hides
        /// a missing predecessor, even when the batch runs on its own, without the pre-flight. With the chain intact, the
        /// same batch on its own is a no-op.
        /// </summary>
        [TestMethod]
        public void TheStampBatchRefusesAMissingPredecessor_BeforeSayingAlreadyStamped()
        {
            using (var db = NewDatabase())
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                var batches = Regex.Split(Script(), @"^[ \t]*GO[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                var stampBatch = batches.Single(batch => batch.Contains("INSERT dbo.__MigrationHistory"));
                db.Execute($"DELETE dbo.__MigrationHistory WHERE MigrationId = N'{PredecessorId}';");

                var messages = new List<string>();
                SqlException error;
                using (var connection = new SqlConnection(db.ConnectionString))
                {
                    connection.Open();
                    connection.InfoMessage += (sender, e) => messages.Add(e.Message);
                    Execute(connection, "SET QUOTED_IDENTIFIER OFF;");
                    error = Assert.ThrowsException<SqlException>(() => Execute(connection, stampBatch));
                }

                StringAssert.Contains(error.Message, PredecessorId);
                StringAssert.Contains(error.Message, "NOT stamped");
                Assert.IsFalse(error.Message.Contains("already stamped") || messages.Any(m => m.Contains("already stamped")),
                    error.Message + Environment.NewLine + string.Join(Environment.NewLine, messages));
                Assert.AreEqual(1, StampCount(db), "The existing stamp is left as it is.");

                db.Execute("INSERT INTO dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion) VALUES ("
                    + $"N'{PredecessorId}', N'Common.Entities.Migrations.Configuration', {PredecessorModel}, N'6.5.2');");
                db.ExecuteScript(stampBatch, quotedIdentifierOn: false);
                Assert.AreEqual(1, StampCount(db), "With the chain intact, the batch on its own changes nothing.");
            }
        }

        [TestMethod]
        public void AnIdentityWithoutControlOnTheDatabaseChangesNothing()
        {
            using (var db = NewDatabase())
            {
                try
                {
                    // The importer's identity: everything the installer grants it, but not CONTROL.
                    var error = Assert.ThrowsException<SqlException>(() =>
                        db.ExecuteScript("EXECUTE AS USER = N'u_runtime';\r\nGO\r\n" + Script(), quotedIdentifierOn: false));
                    StringAssert.Contains(error.Message, "CONTROL");
                }
                finally
                {
                    // That connection went back to the pool still impersonating; it must not be reused.
                    SqlConnection.ClearPool(new SqlConnection(db.ConnectionString));
                }

                Assert.IsNull(db.Scalar("SELECT SCHEMA_ID(N'conversation_content')"));
                Assert.IsNull(db.Scalar("SELECT DATABASE_PRINCIPAL_ID(N'conversation_content_owner')"));
                Assert.AreEqual(0, StampCount(db));
            }
        }

        /// <summary>
        /// The foreign-key step rolls back its own work while it waits for its lock, which would take a caller's open
        /// transaction with it, so the script refuses to start inside one: an explicit one, or one SSMS opened because
        /// IMPLICIT_TRANSACTIONS is on. With XACT_ABORT on, the procedures it then compiles but does not run, whose parameter
        /// types it never created, would make SQL Server roll the caller's transaction back, so the refusal turns XACT_ABORT
        /// off, and records that for the script's last batch to put back.
        /// </summary>
        [TestMethod]
        public void InsideAnOpenTransactionTheScriptChangesNothingAndLeavesTheTransactionToItsOwner()
        {
            using (var db = NewDatabase())
            {
                foreach (var xactAbort in new[] { "OFF", "ON" })
                foreach (var opening in new[] { "BEGIN TRANSACTION;", "SET IMPLICIT_TRANSACTIONS ON; SELECT COUNT(*) FROM dbo.users;" })
                {
                    var caller = $"SET XACT_ABORT {xactAbort}; {opening}";
                    List<string> errors;
                    // Without MARS, like SSMS and sqlcmd: under MARS the server rolls back a transaction that a batch opened
                    // when that batch ends (error 3997), so the caller's transaction would be gone before the script ran.
                    using (var connection = new SqlConnection(LikeSqlcmd(db)))
                    {
                        connection.Open();
                        Execute(connection, caller + " INSERT dbo.users (user_name) VALUES (N'pending@contoso.com');");
                        Assert.AreEqual(1, Convert.ToInt32(Scalar(connection, "SELECT @@TRANCOUNT;")), caller);

                        errors = RunLikeSqlcmd(connection, Script());

                        var all = caller + Environment.NewLine + string.Join(Environment.NewLine, errors);
                        // Read as objects: with NOEXEC still on, a SELECT returns nothing.
                        Assert.AreEqual(1, Scalar(connection, "SELECT @@TRANCOUNT;"), "The caller's transaction is still open, for the caller to end. " + all);
                        Assert.AreEqual(1, Scalar(connection, "SELECT COUNT(*) FROM dbo.users WHERE user_name = N'pending@contoso.com';"),
                            "The caller's own change is still pending in it. " + all);
                        Assert.AreEqual(0, Scalar(connection, "SELECT COUNT(*) FROM sys.schemas WHERE name = N'conversation_content';"),
                            "Nothing may be created inside the caller's transaction. " + all);
                        Assert.AreEqual(42, Scalar(connection, "SELECT 42;"), "The script's last SET NOEXEC OFF must restore the session. " + all);
                        Assert.AreEqual(xactAbort == "ON" ? 16384 : 0, Scalar(connection, "SELECT @@OPTIONS & 16384;"),
                            "XACT_ABORT is left as the caller set it. " + all);
                        Assert.AreEqual(-1, Scalar(connection, "SELECT @@LOCK_TIMEOUT;"), "The lock time-out is put back as the caller had it. " + all);
                        Assert.AreEqual(DBNull.Value, Scalar(connection, "SELECT SESSION_CONTEXT(N'AddCopilotConversationContent.restore');"),
                            "The script clears what it recorded. " + all);
                        Execute(connection, "ROLLBACK;");
                    }

                    Assert.IsTrue(errors.Count > 0 && errors[0].Contains("run this script outside a transaction") && errors[0].Contains("NOT stamped"),
                        caller + Environment.NewLine + string.Join(Environment.NewLine, errors));
                    Assert.IsNull(db.Scalar("SELECT SCHEMA_ID(N'conversation_content')"), caller);
                    Assert.IsNull(db.Scalar("SELECT DATABASE_PRINCIPAL_ID(N'conversation_content_owner')"), caller);
                    Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM dbo.users WHERE user_name = N'pending@contoso.com'"), caller);
                    Assert.AreEqual(0, StampCount(db), caller);
                }
            }
        }

        /// <summary>
        /// The check for an open transaction is the script's first batch, which names no table. A batch that names a table
        /// has to lock it to compile, so in a session with a lock time-out, another session's unfinished schema change on
        /// __MigrationHistory fails the pre-flight's next batch before any of its checks runs. Had the transaction check been
        /// in that batch, the script would have carried on inside the caller's transaction, and the linking step, which rolls
        /// back its own work while it waits for its lock, would have rolled the caller's back with it. With XACT_ABORT on, the
        /// batches that then fail to compile would roll it back too, unless the refusal turns XACT_ABORT off.
        /// </summary>
        [TestMethod]
        public void InsideAnOpenTransactionWhileAnotherSessionChangesTheHistoryTheScriptStillChangesNothing()
        {
            foreach (var xactAbort in new[] { "OFF", "ON" })
            using (var db = NewDatabase())
            {
                using (var upgrade = new SqlConnection(LikeSqlcmd(db)))
                using (var holder = new SqlConnection(LikeSqlcmd(db)))
                {
                    upgrade.Open();
                    Execute(upgrade, $"SET XACT_ABORT {xactAbort}; BEGIN TRANSACTION; INSERT dbo.users (user_name) VALUES (N'pending@contoso.com'); SET LOCK_TIMEOUT 250;");
                    holder.Open();
                    List<string> errors;
                    using (var change = holder.BeginTransaction())
                    {
                        using (var alter = new SqlCommand("ALTER TABLE dbo.__MigrationHistory ADD held_by_another_session int NULL;", holder, change))
                        {
                            alter.ExecuteNonQuery();
                        }

                        // The time-out is a safety net only: no batch of the script should wait that long.
                        errors = RunLikeSqlcmd(upgrade, Script(), commandTimeout: 60);
                        change.Rollback();
                    }

                    var all = $"XACT_ABORT {xactAbort}" + Environment.NewLine + string.Join(Environment.NewLine, errors);
                    // Read as objects: with NOEXEC still on, a SELECT returns nothing.
                    Assert.AreEqual(1, Scalar(upgrade, "SELECT @@TRANCOUNT;"), "The caller's transaction is still open, for the caller to end. " + all);
                    Assert.AreEqual(42, Scalar(upgrade, "SELECT 42;"), "The script's last SET NOEXEC OFF must restore the session. " + all);
                    Assert.AreEqual(1, Scalar(upgrade, "SELECT COUNT(*) FROM dbo.users WHERE user_name = N'pending@contoso.com';"),
                        "The caller's own change is still pending in it. " + all);
                    Assert.AreEqual(0, Scalar(upgrade, "SELECT COUNT(*) FROM sys.schemas WHERE name = N'conversation_content';"),
                        "Nothing may be created inside the caller's transaction. " + all);
                    Assert.AreEqual(250, Scalar(upgrade, "SELECT @@LOCK_TIMEOUT;"), "The session's lock time-out is left as the caller set it. " + all);
                    Assert.AreEqual(xactAbort == "ON" ? 16384 : 0, Scalar(upgrade, "SELECT @@OPTIONS & 16384;"), "XACT_ABORT is left as the caller set it. " + all);
                    Assert.AreEqual(DBNull.Value, Scalar(upgrade, "SELECT SESSION_CONTEXT(N'AddCopilotConversationContent.restore');"),
                        "The script clears what it recorded. " + all);
                    Assert.IsTrue(errors.Count > 0 && errors[0].Contains("run this script outside a transaction") && errors[0].Contains("NOT stamped"), all);
                    Execute(upgrade, "ROLLBACK;");
                }

                Assert.IsNull(db.Scalar("SELECT SCHEMA_ID(N'conversation_content')"), xactAbort);
                Assert.IsNull(db.Scalar("SELECT DATABASE_PRINCIPAL_ID(N'conversation_content_owner')"), xactAbort);
                Assert.AreEqual(0, StampCount(db), xactAbort);

                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                Assert.AreEqual(1, StampCount(db), "Outside a transaction, with the history free, the script runs. " + xactAbort);
                db.Execute("EXEC conversation_content.validate_install;");
            }
        }

        /// <summary>
        /// The batches a refusal skips are still compiled, and compiling one waits for a lock on each table it names. Waiting
        /// for one that another session holds, while that session waits for the caller's transaction, is a deadlock, which
        /// SQL Server can end by rolling the caller's transaction back. The refusal sets a lock time-out of 0, so those
        /// batches fail to compile at once instead, and the last batch puts the caller's -1 back.
        /// </summary>
        [TestMethod]
        public void InsideAnOpenTransactionTheScriptDoesNotDeadlockWithASessionThatWaitsForTheCaller()
        {
            foreach (var xactAbort in new[] { "OFF", "ON" })
            using (var db = NewDatabase().DisposeWithin(30))
            {
                using (var upgrade = new SqlConnection(LikeSqlcmd(db)))
                {
                    upgrade.Open();
                    var upgradeSession = Convert.ToInt32(Scalar(upgrade, "SELECT @@SPID;"));
                    Execute(upgrade, $"SET XACT_ABORT {xactAbort}; BEGIN TRANSACTION; INSERT dbo.users (user_name) VALUES (N'pending@contoso.com');");
                    // The other session changes the history, then waits for the caller's row. Its deadlock priority makes the
                    // caller the session SQL Server would roll back. Once its wait ends, it rolls its own change back. The wait
                    // gives up after 120 seconds, a margin over WaitsFor (about 90 seconds at most; see there) and the
                    // script, whose batches should not wait at all, though each may take up to 30. It is not a guarantee: a
                    // wait that gives up too soon fails the test below, and can't make it pass.
                    var waiting = new SessionWork<object>(
                        OpenLikeSqlcmd(db, "SET DEADLOCK_PRIORITY HIGH; BEGIN TRANSACTION; ALTER TABLE dbo.__MigrationHistory ADD held_by_another_session int NULL;"),
                        holder =>
                        {
                            var count = Scalar(holder, "SELECT COUNT(*) FROM dbo.users WITH (READCOMMITTEDLOCK);", commandTimeout: 120);
                            Execute(holder, "ROLLBACK;");
                            return count;
                        });
                    Exception failure = null;
                    try
                    {
                        Assert.IsTrue(WaitsFor(db, waiting.Session, upgradeSession, waiting.Work), "The other session must be waiting for the caller. " + xactAbort);

                        // The time-out is a safety net only: no batch of the script should wait at all.
                        var errors = RunLikeSqlcmd(upgrade, Script(), commandTimeout: 30);

                        var all = $"XACT_ABORT {xactAbort}" + Environment.NewLine + string.Join(Environment.NewLine, errors);
                        Assert.IsFalse(errors.Any(e => e.Contains("deadlock")), "The caller must not become a deadlock victim. " + all);
                        Assert.IsTrue(errors.Count > 0 && errors[0].Contains("run this script outside a transaction"), all);
                        Assert.AreEqual(42, Scalar(upgrade, "SELECT 42;"), "The script's last SET NOEXEC OFF must restore the session. " + all);
                        Assert.AreEqual(1, Scalar(upgrade, "SELECT @@TRANCOUNT;"), "The caller's transaction is still open, for the caller to end. " + all);
                        Assert.AreEqual(1, Scalar(upgrade, "SELECT COUNT(*) FROM dbo.users WHERE user_name = N'pending@contoso.com';"),
                            "The caller's own change is still pending in it. " + all);
                        Assert.AreEqual(xactAbort == "ON" ? 16384 : 0, Scalar(upgrade, "SELECT @@OPTIONS & 16384;"), "XACT_ABORT is left as the caller set it. " + all);
                        Assert.AreEqual(-1, Scalar(upgrade, "SELECT @@LOCK_TIMEOUT;"), "The lock time-out is put back as the caller had it. " + all);
                        Assert.AreEqual(DBNull.Value, Scalar(upgrade, "SELECT SESSION_CONTEXT(N'AddCopilotConversationContent.restore');"),
                            "The script clears what it recorded. " + all);
                        Assert.IsFalse(waiting.Work.IsCompleted, "The other session still waits for the caller. " + all);

                        Execute(upgrade, "ROLLBACK;");
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }

                    // Once the caller has rolled back, the other session's wait ends. After a failure above, it can still be
                    // waiting for the caller's transaction, and the caller's session may be in no state to end it (NOEXEC on,
                    // say), so it is ended at once, by dropping the test's database.
                    var faults = new List<Exception>();
                    var joined = waiting.Join(db, failure == null ? 60 : 0, faults);
                    ThrowIfFailed(failure, faults, waiting.Work, joined);
                    Assert.IsTrue(joined, $"Once the caller rolls back, the other session's wait ends; it {Sentence(Outcome(waiting.Work))} XACT_ABORT {xactAbort}");
                    waiting.Work.GetAwaiter().GetResult();
                }

                Assert.IsNull(db.Scalar("SELECT SCHEMA_ID(N'conversation_content')"), xactAbort);
                Assert.AreEqual(0, StampCount(db), xactAbort);
            }
        }

        /// <summary>
        /// The refusal records in the session context what the last batch must put back. Where the session context is too
        /// full for that, the refusal still leaves the caller's transaction able to commit, and says what to run instead.
        /// </summary>
        [TestMethod]
        public void InsideAnOpenTransactionWithTheSessionContextFullTheScriptSaysWhatToPutBack()
        {
            using (var db = NewDatabase())
            using (var connection = new SqlConnection(LikeSqlcmd(db)))
            {
                connection.Open();
                FillSessionContext(connection);
                Execute(connection, "SET XACT_ABORT ON; BEGIN TRANSACTION; INSERT dbo.users (user_name) VALUES (N'pending@contoso.com');");

                var errors = RunLikeSqlcmd(connection, Script());

                var all = string.Join(Environment.NewLine, errors);
                StringAssert.Contains(all, "could not be recorded", all);
                StringAssert.Contains(all, "When the script ends, run this in the same session: SET XACT_ABORT ON; SET LOCK_TIMEOUT -1;", all);
                StringAssert.Contains(all, "run this script outside a transaction", all);
                Assert.AreEqual(42, Scalar(connection, "SELECT 42;"), "The script's last SET NOEXEC OFF must restore the session. " + all);
                Assert.AreEqual(1, Convert.ToInt32(Scalar(connection, "SELECT XACT_STATE();")), "The caller's transaction is still open, and can commit. " + all);
                Assert.AreEqual(1, Scalar(connection, "SELECT COUNT(*) FROM dbo.users WHERE user_name = N'pending@contoso.com';"), all);
                Assert.AreEqual(DBNull.Value, Scalar(connection, "SELECT SESSION_CONTEXT(N'AddCopilotConversationContent.restore');"), all);
                Execute(connection, "ROLLBACK;");
            }
        }

        /// <summary>
        /// A client that stops at the refusal but keeps the session (SSMS's :on error exit) leaves NOEXEC on, with
        /// XACT_ABORT turned off and a lock time-out of -1 turned into 0. The refusal says to run the script's last batch,
        /// which puts both back from the refusal's record, though not over a nonzero lock time-out that the session has
        /// set since (a 0 looks like the refusal's own, and becomes -1 too). Where only NOEXEC was turned off by hand, the
        /// script's next run in that session puts them back first.
        /// </summary>
        [TestMethod]
        public void WhenTheClientStopsAtTheRefusalTheLastBatchOrTheNextRunPutsTheSessionBack()
        {
            using (var db = NewDatabase())
            {
                var batches = Regex.Split(Script(), @"^[ \t]*GO[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    .Where(batch => !string.IsNullOrWhiteSpace(batch)).ToList();
                foreach (var recovery in new[] { "last batch", "own lock time-out", "next run" })
                using (var connection = new SqlConnection(LikeSqlcmd(db)))
                {
                    connection.Open();
                    Execute(connection, "SET QUOTED_IDENTIFIER OFF; SET XACT_ABORT ON; BEGIN TRANSACTION; INSERT dbo.users (user_name) VALUES (N'pending@contoso.com');");

                    var refusal = Assert.ThrowsException<SqlException>(() => Execute(connection, batches.First()), recovery);
                    StringAssert.Contains(refusal.Message, "first run the script's last batch", recovery);
                    Assert.IsNull(Scalar(connection, "SELECT 42;"), recovery + ": NOEXEC is still on, so a SELECT is skipped.");

                    if (recovery != "next run")
                    {
                        if (recovery == "own lock time-out")
                        {
                            Execute(connection, "SET NOEXEC OFF; SET LOCK_TIMEOUT 5000;");
                        }

                        Execute(connection, batches.Last());
                        Assert.AreEqual(1, Scalar(connection, "SELECT COUNT(*) FROM dbo.users WHERE user_name = N'pending@contoso.com';"),
                            recovery + ": the caller's transaction is still open, with its change.");
                        Execute(connection, "ROLLBACK;");
                    }
                    else
                    {
                        Execute(connection, "SET NOEXEC OFF; ROLLBACK;");
                        Assert.AreEqual(0, Scalar(connection, "SELECT @@OPTIONS & 16384;"), recovery + ": as the refusal left it.");
                        Assert.AreEqual(0, Scalar(connection, "SELECT @@LOCK_TIMEOUT;"), recovery + ": as the refusal left it.");
                        Execute(connection, batches.First());
                    }

                    Assert.AreEqual(16384, Scalar(connection, "SELECT @@OPTIONS & 16384;"), recovery + ": XACT_ABORT is put back.");
                    Assert.AreEqual(recovery == "own lock time-out" ? 5000 : -1, Scalar(connection, "SELECT @@LOCK_TIMEOUT;"),
                        recovery + ": the lock time-out is put back, unless the session has set a nonzero one of its own since.");
                    Assert.AreEqual(DBNull.Value, Scalar(connection, "SELECT SESSION_CONTEXT(N'AddCopilotConversationContent.restore');"), recovery);
                }
            }
        }

        /// <summary>Fills this session's context until not even a one-byte value fits.</summary>
        private static void FillSessionContext(SqlConnection connection)
        {
            var key = 0;
            foreach (var size in new[] { 8000, 1000, 100, 10, 1 })
            {
                while (true)
                {
                    try
                    {
                        Execute(connection, $"DECLARE @v varchar(8000) = REPLICATE('x', {size}); EXEC sys.sp_set_session_context @key = N'filler{key++}', @value = @v;");
                    }
                    catch (SqlException e) when (e.Number == 15665)
                    {
                        break;
                    }
                }
            }
        }

        /// <summary>
        /// Under READ UNCOMMITTED, another session's unfinished stamp of the predecessor would pass for one, and the stamp
        /// at the end would copy it, recording this migration without its predecessor once that session rolled back. Every
        /// read of the history is WITH (READCOMMITTEDLOCK), so the script waits for that session and then refuses.
        /// </summary>
        [TestMethod]
        public void UnderReadUncommittedAnotherSessionsUnfinishedPredecessorStampIsNotTakenForOne()
        {
            using (var db = NewDatabase(stampPredecessor: false).DisposeWithin(30))
            {
                bool waited = false, joined;
                Exception failure = null;
                var faults = new List<Exception>();
                SessionWork<List<string>> run;
                using (var holder = new SqlConnection(LikeSqlcmd(db)))
                {
                    holder.Open();
                    var holderSession = Convert.ToInt32(Scalar(holder, "SELECT @@SPID;"));
                    Execute(holder, "BEGIN TRANSACTION; INSERT INTO dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion) VALUES ("
                        + $"N'{PredecessorId}', N'Common.Entities.Migrations.Configuration', {PredecessorModel}, N'6.5.2');");

                    // The time-out is a safety net only.
                    run = new SessionWork<List<string>>(OpenLikeSqlcmd(db, "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;"),
                        upgrade => RunLikeSqlcmd(upgrade, Script(), commandTimeout: 120));
                    try
                    {
                        waited = WaitsFor(db, run.Session, holderSession, run.Work);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    try
                    {
                        Execute(holder, "IF @@TRANCOUNT > 0 ROLLBACK;");
                    }
                    catch (Exception ex)
                    {
                        faults.Add(ex);
                    }
                    // Even when watching or the rollback failed, the script gets to finish before the test goes on: once the
                    // other session has rolled back, it runs on to its refusal. Past 60 seconds, it is ended by dropping the
                    // test's database.
                    joined = run.Join(db, 60, faults);
                }

                ThrowIfFailed(failure, faults, run.Work, joined);
                Assert.IsTrue(joined, $"The script finishes once the other session rolls back; it {Sentence(Outcome(run.Work))}");
                var errors = run.Work.GetAwaiter().GetResult();

                var all = string.Join(Environment.NewLine, errors);
                Assert.IsTrue(waited, "The script must wait for the other session's unfinished stamp, not read it. " + all);
                Assert.IsTrue(errors.Count > 0 && errors[0].Contains(PredecessorId) && errors[0].Contains("NOT stamped"), all);
                Assert.IsNull(db.Scalar("SELECT SCHEMA_ID(N'conversation_content')"), "Nothing may be created without the predecessor. " + all);
                Assert.AreEqual(0, StampCount(db), all);
            }
        }

        /// <summary>
        /// Whether session <paramref name="waiter"/> comes to wait for <paramref name="blocker"/> before
        /// <paramref name="finished"/> completes. Looks start for 30 seconds from when its own connection is open, so that a
        /// slow open doesn't use up the time to look. That connection gives up after 30 seconds to open, whatever the
        /// configured connection string says, and each look after 30 seconds of its own, so a stuck open or look fails the
        /// test instead of holding it up. In all it can take about 90 seconds: 30 to open, 30 in which looks start, and up to
        /// 30 more for a look started just before those ran out. Work that has already finished wasn't seen waiting, and no
        /// connection is opened for it.
        /// </summary>
        private static bool WaitsFor(ScratchDatabase db, int waiter, int blocker, Task finished)
        {
            if (finished.IsCompleted)
            {
                return false;
            }

            using (var observer = db.OpenWithin(30))
            {
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < deadline && !finished.IsCompleted)
                {
                    using (var look = new SqlCommand($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {waiter} AND blocking_session_id = {blocker}", observer)
                        { CommandTimeout = 30 })
                    {
                        if (Convert.ToInt32(look.ExecuteScalar()) > 0)
                        {
                            return true;
                        }
                    }
                    Thread.Sleep(50);
                }
            }
            return false;
        }

        /// <summary>
        /// Work on a session of its own, on a connection that is the work's: its task closes the connection when the work
        /// ends, so no test closes it under a command still running on it. <see cref="Join"/> ends work that doesn't end by
        /// itself. A fault of the work is always observed, even one after the test has stopped waiting for it.
        /// </summary>
        private sealed class SessionWork<T>
        {
            /// <summary>Starts <paramref name="work"/> on <paramref name="connection"/>, which is the work's from now on.</summary>
            public SessionWork(SqlConnection connection, Func<SqlConnection, T> work)
            {
                try
                {
                    Session = Convert.ToInt32(Scalar(connection, "SELECT @@SPID;"));
                }
                catch
                {
                    connection.Dispose();
                    throw;
                }
                Work = Task.Run(() =>
                {
                    try
                    {
                        return work(connection);
                    }
                    finally
                    {
                        connection.Dispose();
                    }
                });
                Work.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            }

            /// <summary>The work's session ID, for <see cref="WaitsFor"/>.</summary>
            public int Session { get; }

            public Task<T> Work { get; }

            /// <summary>
            /// Waits up to <paramref name="seconds"/> for the work. If it is still running then, ends it by dropping
            /// <paramref name="db"/>, the test's own database, which ends the sessions in it, giving the drop 30 seconds to
            /// connect, whatever the configured connection string says, and 30 seconds for the command, and waits up to 30
            /// seconds more for the work. Adds what went wrong dropping the database to <paramref name="faults"/>; disposing it
            /// then does nothing, so the test can't hang there either. Returns whether the work ended by itself within its
            /// wait. How it stood after that is read only when a failure is reported (see <see cref="ThrowIfFailed"/>).
            /// </summary>
            public bool Join(ScratchDatabase db, int seconds, ICollection<Exception> faults)
            {
                if (Task.WaitAny(new Task[] { Work }, TimeSpan.FromSeconds(seconds)) == 0) return true;
                try
                {
                    db.Drop(timeoutSeconds: 30);
                }
                catch (Exception ex)
                {
                    faults.Add(ex);
                }
                Task.WaitAny(new Task[] { Work }, TimeSpan.FromSeconds(30));
                return false;
            }
        }

        /// <summary>
        /// Fails the test with <paramref name="failure"/>, its first failure, without losing what else went wrong: the
        /// <paramref name="faults"/> from ending <paramref name="work"/>, and the work's own fault, or that it was still
        /// running. Rethrows the failure unchanged only when it is all there is to report: the work ended by itself within
        /// its wait (<paramref name="joined"/>) and finished, and nothing went wrong ending it. Otherwise the message also
        /// says how the work stood when the failure was reported, which can be after its wait ended (closing a session that
        /// held it up can let it finish), and when it hadn't ended within its wait, says so. With nothing to report, returns;
        /// the caller's own check of <paramref name="joined"/> covers the rest. The work's status is read once, so that what
        /// the message says and the exceptions it carries agree.
        /// </summary>
        private static void ThrowIfFailed(Exception failure, IReadOnlyList<Exception> faults, Task work, bool joined)
        {
            if (failure == null && faults.Count == 0) return;
            var status = work.Status;
            if (joined && faults.Count == 0 && status == TaskStatus.RanToCompletion)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }

            var inner = new List<Exception>();
            if (failure != null) inner.Add(failure);
            inner.AddRange(faults);
            if (status == TaskStatus.Faulted) inner.Add(work.Exception.GetBaseException());
            var ending = string.Join(" ", faults.Select(fault => Sentence(fault.Message)));
            var message = failure == null ? "Ending the work failed: " + ending
                : faults.Count == 0 ? Sentence(failure.Message)
                : Sentence(failure.Message) + " Ending the work also failed: " + ending;
            var outcome = Sentence(Outcome(work, status));
            throw new AggregateException(message + (joined
                ? " The work " + outcome
                : " The work hadn't ended within its wait; when this was reported, it " + outcome), inner);
        }

        /// <summary>How <paramref name="work"/> ended, for a failure message. Reading its fault here observes it.</summary>
        private static string Outcome(Task work) => Outcome(work, work.Status);

        /// <summary>How <paramref name="work"/> had ended when its status was <paramref name="status"/>.</summary>
        private static string Outcome(Task work, TaskStatus status) =>
            status == TaskStatus.Faulted ? "failed: " + work.Exception.GetBaseException().Message
            : status == TaskStatus.Canceled ? "was cancelled"
            : status == TaskStatus.RanToCompletion ? "finished"
            : "was still running";

        /// <summary><paramref name="text"/> as a sentence for a failure message: trimmed, and ending with a full stop.</summary>
        private static string Sentence(string text)
        {
            text = text.TrimEnd();
            return text.EndsWith(".") ? text : text + ".";
        }

        /// <summary>
        /// The stamp says "stamped" only once its row is written. With XACT_ABORT off, as sqlcmd and SSMS run it, an INSERT
        /// that fails (here a DENY) ends only that statement, and the message after it used to say it had worked.
        /// </summary>
        [TestMethod]
        public void WhenTheStampItselfFailsTheScriptSaysNotStampedAndNeverStamped()
        {
            using (var db = NewDatabase())
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                db.Execute($"DELETE dbo.__MigrationHistory WHERE MigrationId = N'{MigrationId}';");
                db.Execute("CREATE USER u_stamper WITHOUT LOGIN; ALTER ROLE db_owner ADD MEMBER u_stamper; " +
                    "DENY INSERT ON dbo.__MigrationHistory TO u_stamper;");
                var stampBatch = Regex.Split(Script(), @"^[ \t]*GO[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    .Single(batch => batch.Contains("INSERT dbo.__MigrationHistory"));

                var messages = new List<string>();
                var error = Assert.ThrowsException<SqlException>(() => AsUser(db, "u_stamper", connection =>
                {
                    connection.InfoMessage += (sender, e) => messages.Add(e.Message);
                    Execute(connection, "SET QUOTED_IDENTIFIER OFF;");
                    Execute(connection, stampBatch);
                }));

                var all = error.Message + Environment.NewLine + string.Join(Environment.NewLine, messages);
                Assert.IsTrue(error.Errors.Cast<SqlError>().Any(e => e.Number == 229), "The DENY's own error reaches the client. " + all);
                StringAssert.Contains(error.Message, "NOT stamped - the upgrade is in place");
                Assert.IsFalse(all.Contains(": stamped __MigrationHistory."), all);
                Assert.AreEqual(0, StampCount(db), all);

                db.ExecuteScript(stampBatch, quotedIdentifierOn: false);
                Assert.AreEqual(1, StampCount(db), "Run again by someone who may write the history, the same batch stamps.");
            }
        }

        [TestMethod]
        public void NobodyButTheOwnerReadsOrChangesTheContentTablesDirectly()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                foreach (var user in new[] { "u_datareader", "u_writer", "u_runtime", "u_service", "u_reader", "u_auditor" })
                {
                    foreach (var table in new[] { "interaction_bodies", "response_summaries", "capture_gaps", "read_audit", "capture_state", "user_reads" })
                    {
                        var read = Refused(db, user, $"SELECT COUNT(*) FROM conversation_content.{table};");
                        Assert.AreEqual(229, read.Number, $"{user} read {table}: {read.Message}");
                    }
                    var delete = Refused(db, user, "DELETE conversation_content.read_audit;");
                    Assert.AreEqual(229, delete.Number, $"{user} deleted the access audit: {delete.Message}");
                }

                var procedure = Refused(db, "u_datareader", ReadAsReader);
                Assert.AreEqual(229, procedure.Number, "db_datareader must not be able to run read_conversations: " + procedure.Message);
            }
        }

        [TestMethod]
        public void AnOrdinaryWriterCannotStoreExpireOrReadForThePortal()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                // db_datawriter, db_datareader and EXECUTE on the database: what any writer in this database has.
                var refusals = new Dictionary<string, int>
                {
                    ["EXEC conversation_content.record_capture_state @full_capture_enabled = 0, @summaries_enabled = 0, @retention_days = 30;"] = 51131,
                    ["DECLARE @b conversation_content.interaction_body_list; EXEC conversation_content.capture_interaction_bodies @bodies = @b;"] = 51101,
                    ["DECLARE @s conversation_content.response_summary_list; EXEC conversation_content.capture_response_summaries @summaries = @s;"] = 51103,
                    ["DECLARE @t datetime = GETUTCDATE(); EXEC conversation_content.record_capture_gap @content_kind = 1, @reason = 1, @items = 1, @oldest_created_utc = @t, @newest_created_utc = @t;"] = 51171,
                    ["DECLARE @t datetime2(7) = SYSUTCDATETIME(); EXEC conversation_content.record_capture_pass @covered_to_utc = @t, @full_capture_enabled = 1, @summaries_enabled = 1;"] = 51181,
                    ["DECLARE @r conversation_content.user_read_list; EXEC conversation_content.record_user_reads @reads = @r, @full_capture_enabled = 1, @summaries_enabled = 1;"] = 51151,
                    ["DECLARE @i conversation_content.interaction_id_list; EXEC conversation_content.find_uncaptured @ids = @i;"] = 51105,
                    ["EXEC conversation_content.expire_content @retention_days = 0;"] = 51121,
                    ["EXEC conversation_content.expire_access_audit @audit_retention_days = 30;"] = 51125,
                    [Window + "EXEC conversation_content.read_conversations @reason_code = 1, @from_utc = @from, @to_utc = @to, " + PortalUser + ";"] = 51112,
                    [Window + "EXEC conversation_content.read_conversations @reason_code = 1, @from_utc = @from, @to_utc = @to;"] = 51111,
                    ["EXEC conversation_content.read_access_audit @from_utc = '20000101', @to_utc = '21000101';"] = 51141,
                    ["EXEC conversation_content.get_content_status;"] = 51161,
                };
                foreach (var refusal in refusals)
                {
                    var error = Refused(db, "u_writer", refusal.Key);
                    Assert.AreEqual(refusal.Value, error.Number, $"{refusal.Key}: {error.Message}");
                }

                Assert.AreEqual(2, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));
            }
        }

        /// <summary>
        /// SQL Server refuses an identity without EXECUTE on the database, and in none of the content roles, before
        /// get_content_status runs (229), so the procedure's own refusal (51161) never comes. The store's status read
        /// reports it as a missing content role all the same, so the importer gives its ALTER ROLE advice and the portal
        /// its 412. Once the identity is in conversation_content_service, the same read reports it as the service. Any
        /// other refusal is still a SQL error, and a missing procedure still means the store is not installed.
        /// </summary>
        [TestMethod]
        public void AStatusReadByAnIdentityWithoutExecuteOrAContentRoleIsReportedAsAMissingRole()
        {
            using (var db = NewDatabase())
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                var refused = Assert.ThrowsException<SqlException>(() => StatusThroughTheStore(db, "u_datareader"));
                Assert.AreEqual("no-content-role", ConversationContentStore.Classify(refused), refused.Message);

                db.Execute("ALTER ROLE conversation_content_service ADD MEMBER u_datareader;");
                var status = StatusThroughTheStore(db, "u_datareader");
                Assert.IsTrue(status.Installed && status.CallerIsService, "A member of conversation_content_service reads the status.");

                db.Execute("DENY SELECT ON OBJECT::dbo.__MigrationHistory TO u_writer;");
                var unreadable = Assert.ThrowsException<SqlException>(() => StatusThroughTheStore(db, "u_writer"));
                Assert.AreEqual(229, unreadable.Number, unreadable.Message);
                Assert.AreEqual("sql-error", ConversationContentStore.Classify(unreadable), "Any other refusal is still a SQL error.");

                db.Execute("ALTER ROLE conversation_content_service DROP MEMBER u_datareader; DROP PROCEDURE conversation_content.get_content_status;");
                Assert.IsFalse(StatusThroughTheStore(db, "u_datareader").Installed,
                    "A missing procedure is still not installed, although HAS_PERMS_BY_NAME is 0 for it as well.");
            }
        }

        [TestMethod]
        public void CaptureStoresOnlyMessagesCreatedSinceTheSwitchWasTurnedOnAndStopsWhenItIsOff()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies WHERE interaction_id = 1"),
                    "A message created before full capture was switched on must never be stored.");

                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 0, @summaries_enabled = 1, @retention_days = 30, " +
                    "@summary_model_deployment = N'contoso-summary';"));
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.capture_state WHERE full_capture_since_utc IS NULL " +
                    "AND summaries_since_utc IS NOT NULL"));

                var off = Refused(db, "u_service", @"DECLARE @b conversation_content.interaction_body_list;
INSERT @b VALUES (1, SYSUTCDATETIME(), 1, 22, COMPRESS(N'Contoso earlier prompt'));
EXEC conversation_content.capture_interaction_bodies @bodies = @b;");
                Assert.AreEqual(51102, off.Number, off.Message);
                Assert.AreEqual(2, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies"));

                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 1, @summaries_enabled = 1, @retention_days = 30, " +
                    "@summary_model_deployment = N'contoso-summary';"));
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.capture_state " +
                    "WHERE full_capture_since_utc > DATEADD(MINUTE, -1, SYSUTCDATETIME())"),
                    "Switching full capture on again starts a new epoch.");
            }
        }

        [TestMethod]
        public void AMessageCreatedLessThanASecondBeforeTheSwitchWasRecordedIsNeverStored()
        {
            using (var db = NewDatabase())
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                // Switch on early in a second, where an epoch rounded to the whole second would fall before the switch
                // and let in a message created between the two.
                var recorded = AsUser(db, "u_service", connection =>
                {
                    var waited = Stopwatch.StartNew();
                    while (true)
                    {
                        var now = (DateTime)Scalar(connection, "SELECT SYSUTCDATETIME();");
                        if (now.Millisecond >= 50 && now.Millisecond < 250)
                        {
                            Execute(connection, "EXEC conversation_content.record_capture_state @full_capture_enabled = 1, " +
                                "@summaries_enabled = 0, @retention_days = 30;");
                            return now;
                        }
                        Assert.IsTrue(waited.Elapsed < TimeSpan.FromSeconds(30), "The clock never came round to the start of a second.");
                        Thread.Sleep(now.Millisecond < 50 ? 60 - now.Millisecond : 1060 - now.Millisecond);
                    }
                });
                var epoch = (DateTime)Status(db, "full_capture_since_utc");
                Assert.IsTrue(epoch >= recorded, $"The epoch {epoch:O} is earlier than the switch, which was recorded after {recorded:O}.");

                // Interactions 4 and 5: prompts created 2 ms and 45 ms before the switch. 6: one created just after it.
                db.Execute("INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc) VALUES " +
                    $"(N'g4', 1, 1, N'r4', 1, DATEADD(MILLISECOND, -2, {Literal(recorded)})), " +
                    $"(N'g5', 1, 1, N'r5', 1, DATEADD(MILLISECOND, -45, {Literal(recorded)})), " +
                    $"(N'g6', 1, 1, N'r6', 1, DATEADD(MILLISECOND, 5, {Literal(epoch)}));");
                var captured = AsUser(db, "u_service", connection => Convert.ToInt32(Scalar(connection, $@"
DECLARE @b conversation_content.interaction_body_list;
INSERT @b (interaction_id, graph_created_utc, content_format, char_count, body)
SELECT v.id, v.created, 1, LEN(v.body), COMPRESS(v.body) FROM (VALUES
    (4, DATEADD(MILLISECOND, -2, {Literal(recorded)}), N'Contoso prompt'),
    (5, DATEADD(MILLISECOND, -45, {Literal(recorded)}), N'Contoso prompt'),
    (6, DATEADD(MILLISECOND, 5, {Literal(epoch)}), N'Contoso prompt')) AS v (id, created, body);
DECLARE @captured int;
EXEC conversation_content.capture_interaction_bodies @bodies = @b, @captured = @captured OUTPUT;
SELECT @captured;")));

                Assert.AreEqual(1, captured, "Only the message created after the switch may be stored.");
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies WHERE interaction_id = 6"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies WHERE interaction_id IN (4, 5)"),
                    "A message created a few milliseconds before the switch was recorded must never be stored.");
            }
        }

        /// <summary>
        /// dbo.copilot_interactions keeps created_utc as datetime, rounded to 1/300 s, which near an epoch can land on the
        /// other side of it: 2.0 ms is stored as 3.3 ms and 1.0 ms as 0.0 ms. The importer decides on the time Graph gave,
        /// so the procedures must too, from the TVP, at full precision through SqlClient.
        /// </summary>
        [TestMethod]
        public async Task TheEpochIsComparedWithTheCreationTimeGraphGave_NotTheRoundedOne()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                var now = DateTime.UtcNow.AddMinutes(-30);
                var second = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
                DateTime At(long ticks) => second.AddTicks(ticks);
                var graphTimes = new Dictionary<string, (int Type, DateTime Created)>
                {
                    ["prompt-2.0ms"] = (1, At(20000)), ["response-2.0ms"] = (2, At(20000)),
                    ["prompt-1.0ms"] = (1, At(10000)), ["response-1.0ms"] = (2, At(10000)),
                    ["prompt-tick-before"] = (1, At(40003)), ["prompt-at-epoch"] = (1, At(40004)),
                    ["response-tick-before"] = (2, At(40003)), ["response-at-epoch"] = (2, At(40004))
                };
                db.Execute("INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc) VALUES " +
                    string.Join(", ", graphTimes.Select(m => $"(N'{m.Key}', 1, 1, N'{m.Key}', {m.Value.Type}, {Literal(m.Value.Created)})")) + ";");
                int Id(string message) => Count(db, $"SELECT id FROM dbo.copilot_interactions WHERE graph_interaction_id = N'{message}'");

                Assert.AreEqual(2, Count(db, "SELECT COUNT(*) FROM dbo.copilot_interactions " +
                    $"WHERE graph_interaction_id IN (N'prompt-2.0ms', N'response-2.0ms') AND created_utc > {Literal(At(25000))}"),
                    "Premise: datetime rounds 2.0 ms up past 2.5 ms.");
                Assert.AreEqual(2, Count(db, "SELECT COUNT(*) FROM dbo.copilot_interactions " +
                    $"WHERE graph_interaction_id IN (N'prompt-1.0ms', N'response-1.0ms') AND created_utc < {Literal(At(8000))}"),
                    "Premise: datetime rounds 1.0 ms down below 0.8 ms.");

                void Epochs(DateTime since) => db.Execute(
                    $"UPDATE conversation_content.capture_state SET full_capture_since_utc = {Literal(since)}, summaries_since_utc = {Literal(since)};");
                Task<int> Bodies(params string[] messages) => ConversationContentStore.CaptureBodiesAsync(db.ConnectionString,
                    messages.Select(m => new InteractionBodyRow
                    {
                        InteractionId = Id(m), Format = ConversationContentFormat.Text, CharCount = 14,
                        Body = ConversationContentCodec.Compress("Contoso prompt"), CreatedUtc = graphTimes[m].Created
                    }).ToList());
                Task<int> Summaries(params string[] messages) => ConversationContentStore.CaptureSummariesAsync(db.ConnectionString,
                    messages.Select(m => new ResponseSummaryRow
                    {
                        InteractionId = Id(m), Outcome = ResponseSummaryOutcome.Summary, Summary = "Contoso summary",
                        ModelDeployment = "contoso-summary", CreatedUtc = graphTimes[m].Created
                    }).ToList());

                Epochs(At(25000));
                Assert.AreEqual(0, await Bodies("prompt-2.0ms", "response-2.0ms"), "Created at 2.0 ms, before an epoch at 2.5 ms.");
                Assert.AreEqual(0, await Summaries("response-2.0ms"), "Created at 2.0 ms, before an epoch at 2.5 ms.");

                Epochs(At(8000));
                Assert.AreEqual(2, await Bodies("prompt-1.0ms", "response-1.0ms"), "Created at 1.0 ms, after an epoch at 0.8 ms.");
                Assert.AreEqual(1, await Summaries("response-1.0ms"), "Created at 1.0 ms, after an epoch at 0.8 ms.");

                Epochs(At(40004));
                Assert.AreEqual(1, await Bodies("prompt-tick-before", "prompt-at-epoch"), "The TVP must carry the time to 100 ns.");
                Assert.AreEqual(1, await Summaries("response-tick-before", "response-at-epoch"), "The TVP must carry the time to 100 ns.");
                Assert.AreEqual(2, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies b " +
                    "JOIN dbo.copilot_interactions i ON i.id = b.interaction_id WHERE i.graph_interaction_id IN (N'prompt-at-epoch', N'prompt-1.0ms')"));
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.response_summaries s " +
                    "JOIN dbo.copilot_interactions i ON i.id = s.interaction_id WHERE i.graph_interaction_id = N'response-at-epoch'"));
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies b " +
                    "JOIN dbo.copilot_interactions i ON i.id = b.interaction_id WHERE i.graph_interaction_id = N'prompt-1.0ms' AND b.created_utc = i.created_utc"),
                    "The stored row keeps the interaction's own created_utc, which every other table uses.");
            }
        }

        [TestMethod]
        public void AnEpochIsNeverEarlierThanTheBatchBeingStoredWhenTheSwitchWasRecorded()
        {
            using (var db = NewDatabase())
            using (var holder = new SqlConnection(db.ConnectionString))
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 0, @summaries_enabled = 1, @retention_days = 30, " +
                    "@summary_model_deployment = N'contoso-summary';"));

                // A batch of summaries being stored keeps its shared lock on the switch until it commits.
                holder.Open();
                var batch = holder.BeginTransaction(IsolationLevel.RepeatableRead);
                int holderSession;
                using (var read = new SqlCommand("SELECT summaries_since_utc FROM conversation_content.capture_state WHERE singleton = 1;", holder, batch))
                {
                    read.ExecuteScalar();
                }
                using (var session = new SqlCommand("SELECT @@SPID;", holder, batch))
                {
                    holderSession = Convert.ToInt32(session.ExecuteScalar());
                }

                var switchOn = Task.Run(() => AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 1, @summaries_enabled = 1, @retention_days = 30, " +
                    "@summary_model_deployment = N'contoso-summary';")));
                var waiting = Stopwatch.StartNew();
                while (Count(db, $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {holderSession}") == 0)
                {
                    if (switchOn.IsCompleted)
                    {
                        switchOn.Wait();
                        Assert.Fail("Switching full capture on did not wait for the batch being stored.");
                    }
                    Assert.IsTrue(waiting.Elapsed < TimeSpan.FromSeconds(30), "Switching full capture on never reached the batch's lock.");
                    Thread.Sleep(20);
                }

                Thread.Sleep(TimeSpan.FromSeconds(1));
                DateTime committed;
                using (var clock = new SqlCommand("SELECT SYSUTCDATETIME();", holder, batch))
                {
                    committed = (DateTime)clock.ExecuteScalar();
                }
                batch.Commit();
                Assert.IsTrue(switchOn.Wait(TimeSpan.FromSeconds(30)), "Switching full capture on did not finish once the batch had committed.");

                var epoch = (DateTime)Status(db, "full_capture_since_utc");
                Assert.IsTrue(epoch >= committed,
                    $"The epoch {epoch:O} is earlier than {committed:O}, when the batch that the switch waited for committed.");
            }
        }

        /// <summary>
        /// How far everyone has been read moves only when the importer records a pass that read everyone in scope. Recording
        /// the switches never moves it, a pass made with other switches than the recorded ones is refused, and it never
        /// moves back or past the present.
        /// </summary>
        [TestMethod]
        public void OnlyACompletedPassWithTheRecordedSwitchesMovesTheCompletePeriodForward()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                Assert.AreEqual(DBNull.Value, Status(db, "last_cycle_utc"), "Recording the switches says nothing about what has been read.");
                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 1, @summaries_enabled = 1, " +
                    "@retention_days = 30, @summary_model_deployment = N'contoso-summary', @audit_retention_days = 365;"));
                Assert.AreEqual(DBNull.Value, Status(db, "last_cycle_utc"), "Nor does recording them again.");

                Func<string, int, int, bool> pass = (coveredTo, full, summaries) => AsUser(db, "u_service", connection => (bool)Scalar(connection,
                    $"DECLARE @t datetime2(7) = {coveredTo}; DECLARE @r bit; " +
                    $"EXEC conversation_content.record_capture_pass @covered_to_utc = @t, @full_capture_enabled = {full}, " +
                    $"@summaries_enabled = {summaries}, @recorded = @r OUTPUT; SELECT @r;"));

                Assert.IsFalse(pass("DATEADD(MINUTE, -10, SYSUTCDATETIME())", 1, 0), "A pass that summarised nothing can't vouch for summaries.");
                Assert.AreEqual(DBNull.Value, Status(db, "last_cycle_utc"));

                var covered = DateTime.UtcNow.AddMinutes(-10);
                Assert.IsTrue(pass(Literal(covered), 1, 1));
                Assert.AreEqual(covered, (DateTime)Status(db, "last_cycle_utc"), "Kept to the 100 ns.");

                Assert.IsFalse(pass(Literal(covered.AddMinutes(-1)), 1, 1), "It never moves back.");
                Assert.AreEqual(covered, (DateTime)Status(db, "last_cycle_utc"));

                Assert.IsTrue(pass("DATEADD(DAY, 1, SYSUTCDATETIME())", 1, 1));
                Assert.IsTrue((DateTime)Status(db, "last_cycle_utc") <= DateTime.UtcNow.AddSeconds(5), "Never past the present.");
            }
        }

        /// <summary>A datetime2(7) literal, to the 100 ns.</summary>
        private static string Literal(DateTime utc) =>
            "CAST(N'" + utc.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "' AS datetime2(7))";

        /// <summary>One row of a conversation_content.user_read_list, as a VALUES tuple.</summary>
        private static string Read(int userId, DateTime windowFrom, DateTime readTo) =>
            $"({userId}, {Literal(windowFrom)}, {Literal(readTo)})";

        /// <summary>Records what the importer read, as the service, and returns how many people's records it wrote.</summary>
        private static int RecordReads(ScratchDatabase db, int full, int summaries, params string[] reads) =>
            RecordReadsCore(db, full, summaries, null, reads);

        /// <summary>As <see cref="RecordReads"/> with both switches on, passing <paramref name="extendOnly"/> as
        /// <c>@extend_only</c>.</summary>
        private static int RecordReadsWithExtendOnly(ScratchDatabase db, string extendOnly, params string[] reads) =>
            RecordReadsCore(db, 1, 1, extendOnly, reads);

        private static int RecordReadsCore(ScratchDatabase db, int full, int summaries, string extendOnly, string[] reads) =>
            AsUser(db, "u_service", connection => Convert.ToInt32(Scalar(connection,
                "DECLARE @reads conversation_content.user_read_list; " +
                (reads.Length == 0 ? "" : "INSERT @reads (user_id, window_from_utc, read_to_utc) VALUES " + string.Join(", ", reads) + "; ") +
                $"DECLARE @recorded int; EXEC conversation_content.record_user_reads @reads = @reads, @full_capture_enabled = {full}, " +
                $"@summaries_enabled = {summaries}, @recorded = @recorded OUTPUT" +
                (extendOnly == null ? "" : $", @extend_only = {extendOnly}") + "; SELECT @recorded;")));

        private static bool RecordPass(ScratchDatabase db, DateTime coveredTo) => AsUser(db, "u_service", connection => (bool)Scalar(connection,
            $"DECLARE @t datetime2(7) = {Literal(coveredTo)}; DECLARE @r bit; " +
            "EXEC conversation_content.record_capture_pass @covered_to_utc = @t, @full_capture_enabled = 1, " +
            "@summaries_enabled = 1, @recorded = @r OUTPUT; SELECT @r;"));

        private static object PersonStatus(ScratchDatabase db, int userId, string column) => AsUser(db, "u_service", connection =>
        {
            using (var command = new SqlCommand($"EXEC conversation_content.get_content_status @user_id = {userId};", connection))
            using (var reader = command.ExecuteReader())
            {
                Assert.IsTrue(reader.Read(), "get_content_status always returns one row.");
                return reader[column];
            }
        });

        /// <summary>
        /// A person's read record says over which period the importer has read their conversations without a break. A
        /// window that starts within the record extends it; one that starts after its end leaves a period nobody read, so
        /// the record starts again. It never ends in the future, and never moves back.
        /// </summary>
        [TestMethod]
        public void APersonsReadRecordChainsAcrossWindowsAndStartsAgainAfterAGap()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                Assert.AreEqual(DBNull.Value, PersonStatus(db, 1, "user_read_from_utc"), "Nobody has been read yet.");
                var t0 = DateTime.UtcNow.AddDays(-3);

                Assert.AreEqual(1, RecordReads(db, 1, 1, Read(1, t0, t0.AddDays(1))));
                Assert.AreEqual(t0, (DateTime)PersonStatus(db, 1, "user_read_from_utc"), "Kept to the 100 ns.");
                Assert.AreEqual(t0.AddDays(1), (DateTime)PersonStatus(db, 1, "user_read_to_utc"));

                Assert.AreEqual(1, RecordReads(db, 1, 1, Read(1, t0.AddDays(1).AddMinutes(-5), t0.AddDays(2))),
                    "The next window starts five minutes before the last one ended, as the importer's overlap does.");
                Assert.AreEqual(t0, (DateTime)PersonStatus(db, 1, "user_read_from_utc"));
                Assert.AreEqual(t0.AddDays(2), (DateTime)PersonStatus(db, 1, "user_read_to_utc"));

                RecordReads(db, 1, 1, Read(1, t0.AddHours(1), t0.AddDays(1)));
                Assert.AreEqual(t0, (DateTime)PersonStatus(db, 1, "user_read_from_utc"));
                Assert.AreEqual(t0.AddDays(2), (DateTime)PersonStatus(db, 1, "user_read_to_utc"), "An earlier end never moves it back.");

                var restart = t0.AddDays(2).AddTicks(1);
                Assert.AreEqual(1, RecordReads(db, 1, 1, Read(1, restart, t0.AddDays(2.5))));
                Assert.AreEqual(restart, (DateTime)PersonStatus(db, 1, "user_read_from_utc"), "Nothing vouches for the 100 ns between the two.");
                Assert.AreEqual(t0.AddDays(2.5), (DateTime)PersonStatus(db, 1, "user_read_to_utc"));

                RecordReads(db, 1, 1, Read(1, t0.AddDays(2.5), DateTime.UtcNow.AddDays(1)));
                var end = (DateTime)PersonStatus(db, 1, "user_read_to_utc");
                Assert.IsTrue(end <= DateTime.UtcNow.AddSeconds(5), "Never past the present.");
                Assert.AreEqual(restart, (DateTime)PersonStatus(db, 1, "user_read_from_utc"));

                Assert.AreEqual(0, RecordReads(db, 1, 1, Read(1, DateTime.UtcNow.AddDays(2), DateTime.UtcNow.AddDays(3))),
                    "A window that starts after the present has been read by nobody.");
                Assert.AreEqual(end, (DateTime)PersonStatus(db, 1, "user_read_to_utc"));
                Assert.AreEqual(restart, (DateTime)PersonStatus(db, 1, "user_read_from_utc"));
            }
        }

        /// <summary>
        /// A read made with other switches than the recorded ones, or with both off, vouches for nothing. A read needs the
        /// person's watermark, which the importer saves before it records the read.
        /// </summary>
        [TestMethod]
        public void AReadIsRecordedOnlyWithTheRecordedSwitchesOneOfThemOnAndThePersonsWatermark()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                var t0 = DateTime.UtcNow.AddDays(-1);
                Assert.AreEqual(0, RecordReads(db, 1, 0, Read(1, t0, t0.AddHours(1))), "The recorded switches are both on.");
                Assert.AreEqual(DBNull.Value, PersonStatus(db, 1, "user_read_from_utc"));

                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 0, @summaries_enabled = 0, @retention_days = 30;"));
                Assert.AreEqual(0, RecordReads(db, 0, 0, Read(1, t0, t0.AddHours(1))), "With both switches off nothing is captured.");
                Assert.AreEqual(DBNull.Value, PersonStatus(db, 1, "user_read_from_utc"));

                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 0, @summaries_enabled = 1, " +
                    "@retention_days = 30, @summary_model_deployment = N'contoso-summary';"));
                Assert.AreEqual(1, RecordReads(db, 0, 1, Read(1, t0, t0.AddHours(1))), "Summaries on their own are captured content.");
                Assert.AreEqual(t0, (DateTime)PersonStatus(db, 1, "user_read_from_utc"));

                db.Execute("INSERT dbo.users (user_name) VALUES (N'sam@contoso.com');");
                var noWatermark = Assert.ThrowsException<SqlException>(() => RecordReads(db, 0, 1, Read(2, t0, t0.AddHours(1))));
                Assert.AreEqual(547, noWatermark.Number, noWatermark.Message);
                Assert.AreEqual(DBNull.Value, PersonStatus(db, 2, "user_read_from_utc"));
            }
        }

        /// <summary>
        /// A user scope purge deletes a person's watermark, and their read record with it, before it deletes their
        /// conversations, and the import saves a watermark that is missing. A record started in between would vouch for
        /// conversations the purge then deletes, so a read that may overlap a purge only extends a record that exists and
        /// whose end its window reaches. NULL is taken as a read that may.
        /// </summary>
        [TestMethod]
        public void AReadThatMayOverlapAUserScopePurgeOnlyExtendsARecordThatExists()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                db.Execute("INSERT dbo.users (user_name) VALUES (N'sam@contoso.com'); " +
                    "INSERT dbo.copilot_interaction_user_watermarks (user_id) VALUES (2);");
                var t0 = DateTime.UtcNow.AddDays(-3);
                Assert.AreEqual(1, RecordReads(db, 1, 1, Read(1, t0, t0.AddDays(1))));

                Assert.AreEqual(1, RecordReadsWithExtendOnly(db, "1", Read(1, t0.AddDays(1).AddMinutes(-5), t0.AddDays(2)), Read(2, t0, t0.AddDays(1))),
                    "Only the record that exists is extended.");
                Assert.AreEqual(t0, (DateTime)PersonStatus(db, 1, "user_read_from_utc"));
                Assert.AreEqual(t0.AddDays(2), (DateTime)PersonStatus(db, 1, "user_read_to_utc"));
                Assert.AreEqual(DBNull.Value, PersonStatus(db, 2, "user_read_from_utc"), "Nobody's record is started.");

                Assert.AreEqual(0, RecordReadsWithExtendOnly(db, "1", Read(1, t0.AddDays(2).AddTicks(1), t0.AddDays(2.5))),
                    "A window that starts after the record's end would start it again.");
                Assert.AreEqual(t0, (DateTime)PersonStatus(db, 1, "user_read_from_utc"));
                Assert.AreEqual(t0.AddDays(2), (DateTime)PersonStatus(db, 1, "user_read_to_utc"));

                Assert.AreEqual(0, RecordReadsWithExtendOnly(db, "NULL", Read(2, t0, t0.AddDays(1))));
                Assert.AreEqual(DBNull.Value, PersonStatus(db, 2, "user_read_from_utc"));

                Assert.AreEqual(1, RecordReadsWithExtendOnly(db, "0", Read(2, t0, t0.AddDays(1))), "A read that cannot overlap a purge starts one.");
                Assert.AreEqual(t0, (DateTime)PersonStatus(db, 2, "user_read_from_utc"));
            }
        }

        /// <summary>
        /// While a user scope purge holds its lock the procedure assumes a read may overlap it, whatever the import asked for,
        /// and starts recording again once the purge lets go.
        /// </summary>
        [TestMethod]
        public void WhileAUserScopePurgeHoldsItsLockAReadOnlyExtendsARecordThatExists()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                db.Execute("INSERT dbo.users (user_name) VALUES (N'sam@contoso.com'); " +
                    "INSERT dbo.copilot_interaction_user_watermarks (user_id) VALUES (2);");
                var t0 = DateTime.UtcNow.AddDays(-3);
                Assert.AreEqual(1, RecordReads(db, 1, 1, Read(1, t0, t0.AddDays(1))));

                var unpooled = new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false, MultipleActiveResultSets = false };
                using (var purge = new SqlConnection(unpooled.ConnectionString))
                {
                    purge.Open();
                    Assert.IsTrue(Convert.ToInt32(Scalar(purge, "DECLARE @result int; EXEC @result = sp_getapplock @Resource = N'" +
                        Common.Entities.UserScope.Purge.UserScopePurgeDatabase.LockResource +
                        "', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @result;")) >= 0);

                    Assert.AreEqual(1, RecordReadsWithExtendOnly(db, "0", Read(1, t0.AddDays(1).AddMinutes(-5), t0.AddDays(2)), Read(2, t0, t0.AddDays(1))));
                    Assert.AreEqual(t0.AddDays(2), (DateTime)PersonStatus(db, 1, "user_read_to_utc"));
                    Assert.AreEqual(DBNull.Value, PersonStatus(db, 2, "user_read_from_utc"));
                    Assert.AreEqual(0, RecordReads(db, 1, 1, Read(1, t0.AddDays(2).AddTicks(1), t0.AddDays(2.5))));
                    Assert.AreEqual(t0, (DateTime)PersonStatus(db, 1, "user_read_from_utc"));
                }

                Assert.AreEqual(1, RecordReads(db, 1, 1, Read(2, t0, t0.AddDays(1))), "The purge's session has ended.");
                Assert.AreEqual(t0, (DateTime)PersonStatus(db, 2, "user_read_from_utc"));
            }
        }

        /// <summary>
        /// A pass vouches for everyone from the latest start among the read records that reach it, which are those of the
        /// people it read; someone read only up to an earlier time is not among them. A pass that read nobody vouches for
        /// nothing before its own end.
        /// </summary>
        [TestMethod]
        public void APassVouchesForEveryoneFromTheLatestStartAmongThePeopleItRead()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                db.Execute("INSERT dbo.users (user_name) VALUES (N'sam@contoso.com'), (N'kim@contoso.com'); " +
                    "INSERT dbo.copilot_interaction_user_watermarks (user_id) VALUES (2), (3);");
                var coveredTo = DateTime.UtcNow.AddMinutes(-10);
                var t0 = DateTime.UtcNow.AddDays(-20);
                Assert.AreEqual(3, RecordReads(db, 1, 1, Read(1, t0, coveredTo.AddMinutes(4)), Read(2, t0.AddDays(5), coveredTo),
                    Read(3, t0.AddDays(10), coveredTo.AddHours(-1))));
                Assert.AreEqual(DBNull.Value, Status(db, "covered_from_utc"), "Reads alone vouch for nobody.");

                Assert.IsTrue(RecordPass(db, coveredTo));
                Assert.AreEqual(t0.AddDays(5), (DateTime)Status(db, "covered_from_utc"),
                    "The second person was first read on day 5; the third was not read by this pass.");
                Assert.AreEqual(coveredTo, (DateTime)Status(db, "last_cycle_utc"));

                var later = coveredTo.AddMinutes(5);
                Assert.IsTrue(RecordPass(db, later));
                Assert.AreEqual(later, (DateTime)Status(db, "covered_from_utc"), "It is overwritten, not kept at its maximum.");
            }
        }

        /// <summary>
        /// Deleting a person's watermark, as the user purge and CleanDataByUser do, deletes their read record by cascade,
        /// even for an identity the content tables are denied to, so the record never vouches for content that is gone.
        /// </summary>
        [TestMethod]
        public void DeletingAPersonsWatermarkDeletesTheirReadRecord()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                var t0 = DateTime.UtcNow.AddDays(-2);
                Assert.AreEqual(1, RecordReads(db, 1, 1, Read(1, t0, t0.AddDays(1))));

                AsUser(db, "u_runtime", connection => Execute(connection, "DELETE dbo.copilot_interaction_user_watermarks WHERE user_id = 1;"));

                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.user_reads"));
                Assert.AreEqual(DBNull.Value, PersonStatus(db, 1, "user_read_from_utc"));
                Assert.AreEqual(DBNull.Value, PersonStatus(db, 1, "user_read_to_utc"));
            }
        }

        [TestMethod]
        public void AReaderReadsThroughTheProcedureAndTheReadIsAuditedWithoutItsText()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                var rows = AsUser(db, "u_reader", connection =>
                {
                    var read = new List<string>();
                    using (var command = new SqlCommand(ReadAsReader, connection))
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read()) read.Add($"{reader["body_text"]}|{reader["summary_text"]}");
                    }
                    return read;
                });

                CollectionAssert.AreEqual(new[] { "Contoso synthetic prompt|", "Contoso synthetic response|Contoso summary" }, rows);
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit WHERE database_user = N'u_reader' " +
                    "AND access_path = 1 AND reason_code = 1 AND case_reference = N'CASE-0001' AND rows_materialized = 2 " +
                    "AND content_items_materialized = 3 AND materialized_utc IS NOT NULL AND cursor_out_interaction_id = 3 " +
                    "AND cursor_in_interaction_id IS NULL AND asserted_user_upn IS NULL"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit " +
                    "WHERE CONCAT(case_reference, original_login, database_user, client_app, client_host) LIKE N'%synthetic%'"),
                    "The access audit must never hold message text.");

                var noReason = Refused(db, "u_reader", Window + "EXEC conversation_content.read_conversations @reason_code = 9, @from_utc = @from, @to_utc = @to;");
                Assert.AreEqual(51113, noReason.Number, noReason.Message);
                var longReference = Refused(db, "u_reader", Window + "EXEC conversation_content.read_conversations @reason_code = 5, " +
                    "@case_reference = N'" + new string('x', 101) + "', @from_utc = @from, @to_utc = @to;");
                Assert.AreEqual(51118, longReference.Number, longReference.Message);
            }
        }

        [TestMethod]
        public void AReadWhoseAuditCannotBeWrittenReturnsNoContent()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                db.Execute("CREATE TRIGGER conversation_content.synthetic_audit_insert_failure ON conversation_content.read_audit " +
                    "INSTEAD OF INSERT AS THROW 50001, N'synthetic audit insert failure', 1;");
                var (insertFailure, readBeforeInsertFailed) = ReadAsReaderCatching(db);
                Assert.IsNotNull(insertFailure, "A read whose audit row cannot be inserted must fail.");
                StringAssert.Contains(insertFailure.Message, "synthetic audit insert failure");
                Assert.AreEqual(0, readBeforeInsertFailed.Count, "No content may be returned without its audit row.");
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));
                db.Execute("DROP TRIGGER conversation_content.synthetic_audit_insert_failure;");

                db.Execute("CREATE TRIGGER conversation_content.synthetic_audit_completion_failure ON conversation_content.read_audit " +
                    "INSTEAD OF UPDATE AS THROW 50002, N'synthetic audit completion failure', 1;");
                var (completionFailure, readBeforeCompletionFailed) = ReadAsReaderCatching(db);
                Assert.IsNotNull(completionFailure, "A read whose audit row cannot be completed must fail.");
                StringAssert.Contains(completionFailure.Message, "synthetic audit completion failure");
                Assert.AreEqual(0, readBeforeCompletionFailed.Count, "No content may leave before the audit records what was read.");
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit WHERE materialized_utc IS NULL"),
                    "The attempt stays in the audit, committed before anything was read.");
                db.Execute("DROP TRIGGER conversation_content.synthetic_audit_completion_failure;");

                var (noFailure, read) = ReadAsReaderCatching(db);
                Assert.IsNull(noFailure, noFailure?.Message);
                CollectionAssert.AreEqual(new[] { "Contoso synthetic prompt", "Contoso synthetic response" }, read,
                    "Once the audit can be written, the same read returns the content.");
            }
        }

        /// <summary>Reads as u_reader, keeping every row that arrived before a failure.</summary>
        private static (SqlException Failure, List<string> Bodies) ReadAsReaderCatching(ScratchDatabase db)
        {
            var bodies = new List<string>();
            var failure = AsUser(db, "u_reader", connection =>
            {
                try
                {
                    using (var command = new SqlCommand(ReadAsReader, connection))
                    using (var reader = command.ExecuteReader())
                    {
                        do
                        {
                            while (reader.Read()) bodies.Add(Convert.ToString(reader["body_text"], CultureInfo.InvariantCulture));
                        } while (reader.NextResult());
                    }
                    return null;
                }
                catch (SqlException ex)
                {
                    return ex;
                }
            });
            return (failure, bodies);
        }

        [TestMethod]
        public void PagesFollowTheCursorAndEachPageIsAuditedWithItsBoundaries()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                var pages = AsUser(db, "u_reader", connection =>
                {
                    var first = ReadIds(connection, Window + "DECLARE @m bit; EXEC conversation_content.read_conversations @reason_code = 1, " +
                        "@from_utc = @from, @to_utc = @to, @max_rows = 1, @more_available = @m OUTPUT; SELECT CAST(@m AS int) AS interaction_id;");
                    var cursor = Scalar(connection, "SELECT CONVERT(nvarchar(30), created_utc, 126) FROM dbo.copilot_interactions WHERE id = 2;");
                    var second = ReadIds(connection, Window + $"DECLARE @m bit; EXEC conversation_content.read_conversations @reason_code = 1, " +
                        $"@from_utc = @from, @to_utc = @to, @max_rows = 1, @after_created_utc = '{cursor}', @after_interaction_id = 2, " +
                        "@more_available = @m OUTPUT; SELECT CAST(@m AS int) AS interaction_id;");
                    return new[] { first, second };
                });

                // Each read returns its page, then a second result holding @more_available.
                CollectionAssert.AreEqual(new[] { 2, 1 }, pages[0]);
                CollectionAssert.AreEqual(new[] { 3, 0 }, pages[1]);
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit WHERE cursor_in_interaction_id IS NULL " +
                    "AND cursor_out_interaction_id = 2 AND rows_materialized = 1"));
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit WHERE cursor_in_interaction_id = 2 " +
                    "AND cursor_out_interaction_id = 3 AND rows_materialized = 1"));
            }
        }

        /// <summary>
        /// Expiry or a purge can delete a message's content between the statement that picks a page's keys and the one
        /// that reads its rows. That race cannot be staged here, so the statement that reads the rows is pinned to drop a
        /// message with no content left, and the page is pinned to hand out the last key it kept, which moves the next page
        /// on even when every row it picked went. Content deleted before a read is never picked, and the cursor passes it.
        /// </summary>
        [TestMethod]
        public void APageHandsOutTheLastKeyItKeptAndOnlyMessagesThatStillHoldContent()
        {
            var procedure = AddCopilotConversationContent.ReadConversations_Sql.Replace("\r\n", "\n");
            StringAssert.Contains(procedure, " @resume_after_created_utc datetime = NULL OUTPUT,\n @resume_after_interaction_id int = NULL OUTPUT\nAS\n",
                "The resume key must be two OUTPUT parameters with NULL defaults at the end, so existing callers keep working.");
            var materialise = procedure.IndexOf("INSERT @result", StringComparison.Ordinal);
            var audited = procedure.IndexOf("UPDATE conversation_content.read_audit", materialise, StringComparison.Ordinal);
            StringAssert.Contains(procedure.Substring(materialise, audited - materialise), "WHERE b.interaction_id IS NOT NULL OR r.interaction_id IS NOT NULL",
                "The rows read must still hold content of a requested kind.");
            var trimmed = procedure.IndexOf("DELETE FROM ranked", StringComparison.Ordinal);
            var resume = procedure.IndexOf("SELECT TOP (1) @resume_after_created_utc = created_utc, @resume_after_interaction_id = interaction_id\n FROM @page\n" +
                " ORDER BY created_utc DESC, interaction_id DESC;", StringComparison.Ordinal);
            Assert.IsTrue(trimmed > 0 && resume > trimmed && resume < materialise, "The resume key must be the last key the page kept, after the trim.");
            StringAssert.Contains(procedure.Substring(audited), "cursor_out_created_utc = @resume_after_created_utc,\n     cursor_out_interaction_id = @resume_after_interaction_id\n");

            using (var db = UpgradedDatabaseWithContent())
            {
                var first = AsUser(db, "u_reader", connection => ReadPage(connection, 3, ""));
                CollectionAssert.AreEqual(new[] { 2 }, first.Ids);
                Assert.IsTrue(first.More);
                Assert.AreEqual(2, first.ResumeId);
                Assert.AreEqual(Convert.ToString(db.Scalar("SELECT CONVERT(nvarchar(30), created_utc, 126) FROM dbo.copilot_interactions WHERE id = 2;")),
                    first.ResumeCreated);

                var second = AsUser(db, "u_reader", connection => ReadPage(connection, 3,
                    $", @after_created_utc = '{first.ResumeCreated}', @after_interaction_id = {first.ResumeId}"));
                CollectionAssert.AreEqual(new[] { 3 }, second.Ids);
                Assert.IsFalse(second.More);
                Assert.AreEqual(3, second.ResumeId);
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit WHERE cursor_in_interaction_id = 2 " +
                    "AND cursor_out_interaction_id = 3 AND rows_materialized = 1"));

                // The prompt's content goes: the first page skips it and hands out the response's key.
                db.Execute("DELETE FROM conversation_content.interaction_bodies WHERE interaction_id = 2;");
                var afterExpiry = AsUser(db, "u_reader", connection => ReadPage(connection, 3, ""));
                CollectionAssert.AreEqual(new[] { 3 }, afterExpiry.Ids);
                Assert.AreEqual(0, afterExpiry.WithoutContent);
                Assert.IsFalse(afterExpiry.More);
                Assert.AreEqual(3, afterExpiry.ResumeId);

                // Nothing of a requested kind is left: no rows, nothing more, and no key to hand out.
                db.Execute("DELETE FROM conversation_content.interaction_bodies WHERE interaction_id = 3;");
                var empty = AsUser(db, "u_reader", connection => ReadPage(connection, 3, ""));
                Assert.AreEqual(0, empty.Ids.Count);
                Assert.IsFalse(empty.More);
                Assert.IsNull(empty.ResumeId);
                Assert.IsNull(empty.ResumeCreated);
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit WHERE cursor_in_interaction_id IS NULL " +
                    "AND cursor_out_interaction_id IS NULL AND cursor_out_created_utc IS NULL AND rows_materialized = 0"));
            }
        }

        /// <summary>A page of at most one message as the reader: its ids, how many hold no content, and its outputs.</summary>
        private static (List<int> Ids, int WithoutContent, bool More, string ResumeCreated, int? ResumeId) ReadPage(
            SqlConnection connection, int kinds, string after)
        {
            var sql = Window + "DECLARE @m bit, @rc datetime, @ri int;\r\n" +
                $"EXEC conversation_content.read_conversations @reason_code = 1, @from_utc = @from, @to_utc = @to, @kinds = {kinds}, @max_rows = 1{after}, " +
                "@more_available = @m OUTPUT, @resume_after_created_utc = @rc OUTPUT, @resume_after_interaction_id = @ri OUTPUT;\r\n" +
                "SELECT CAST(@m AS int), CONVERT(nvarchar(30), @rc, 126), @ri;";
            var ids = new List<int>();
            var withoutContent = 0;
            using (var command = new SqlCommand(sql, connection))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    ids.Add(Convert.ToInt32(reader["interaction_id"]));
                    if (reader["body_text"] is DBNull && reader["summary_text"] is DBNull) withoutContent++;
                }
                Assert.IsTrue(reader.NextResult() && reader.Read(), "The outputs were not returned.");
                return (ids, withoutContent, reader.GetInt32(0) == 1, reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? (int?)null : reader.GetInt32(2));
            }
        }

        [TestMethod]
        public void APortalReadRecordsTheAssertedUserBesideTheSqlIdentity()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                var ids = AsUser(db, "u_service", connection => ReadIds(connection, Window +
                    "EXEC conversation_content.read_conversations @reason_code = 3, @from_utc = @from, @to_utc = @to, @kinds = 4, " + PortalUser + ";"));

                CollectionAssert.AreEqual(new[] { 3 }, ids, "Only the response has a summary.");
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit WHERE access_path = 2 " +
                    "AND database_user = N'u_service' AND asserted_user_upn = N'admin@contoso.com' " +
                    "AND asserted_user_object_id = '00000000-0000-0000-0000-000000000000' AND reason_code = 3"));

                var anonymous = Refused(db, "u_service", Window + "EXEC conversation_content.read_conversations @reason_code = 3, " +
                    "@from_utc = @from, @to_utc = @to, @portal_user_upn = N'admin@contoso.com';");
                Assert.AreEqual(51112, anonymous.Number, anonymous.Message);
            }
        }

        [TestMethod]
        public void AReadInsideATransactionIsRefusedAndTheCallersTransactionStaysUsable()
        {
            const string Read = "DECLARE @from datetime = DATEADD(DAY, -1, GETUTCDATE()), @to datetime = DATEADD(HOUR, 1, GETUTCDATE());\r\n" +
                "EXEC @r = conversation_content.read_conversations @reason_code = 1, @from_utc = @from, @to_utc = @to;\r\n";

            // XACT_ABORT OFF (the SqlClient and SSMS default), caught by the caller's TRY...CATCH.
            using (var db = UpgradedDatabaseWithContent())
            {
                var outcome = db.Scalar(@"SET XACT_ABORT OFF;
DECLARE @r int = NULL, @state int, @message nvarchar(2048);
BEGIN TRANSACTION;
INSERT dbo.users (user_name) VALUES (N'kept@contoso.com');
BEGIN TRY
" + Read + @"END TRY
BEGIN CATCH
    SET @message = ERROR_MESSAGE();
END CATCH;
SET @state = XACT_STATE();
IF @state = 1 COMMIT; ELSE IF @state = -1 ROLLBACK;
SELECT CONCAT(@state, N'|', @message);") as string;

                StringAssert.StartsWith(outcome, "1|read_conversations [51110]", outcome);
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM dbo.users WHERE user_name = N'kept@contoso.com'"), "The caller's own work commits.");
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"), "Nothing was read.");
            }

            // XACT_ABORT ON without a TRY block: RAISERROR does not honour XACT_ABORT, so the caller's batch
            // carries on with its transaction intact. (Inside the caller's own TRY block, SQL Server dooms the
            // transaction for any error with XACT_ABORT ON, which is the caller's choice and no callee can prevent.)
            using (var db = UpgradedDatabaseWithContent())
            {
                db.Execute("CREATE TABLE dbo.transaction_probe (transaction_state int, open_transactions int, return_code int);");
                Assert.ThrowsException<SqlException>(() => db.Execute(@"SET XACT_ABORT ON;
DECLARE @r int = NULL, @state int, @open int;
BEGIN TRANSACTION;
INSERT dbo.users (user_name) VALUES (N'kept@contoso.com');
" + Read + @"SELECT @state = XACT_STATE(), @open = @@TRANCOUNT;
IF @state = 1 COMMIT; ELSE IF @state = -1 ROLLBACK;
INSERT dbo.transaction_probe VALUES (@state, @open, @r);"), "The refusal is an error the caller sees.");

                Assert.AreEqual("1|1|51110", db.Scalar(
                    "SELECT CONCAT(transaction_state, N'|', open_transactions, N'|', return_code) FROM dbo.transaction_probe;") as string);
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM dbo.users WHERE user_name = N'kept@contoso.com'"), "The caller's own work commits.");
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"), "Nothing was read.");
            }
        }

        [TestMethod]
        public void ReadsNeverReturnContentOlderThanTheRetentionPeriodEvenWithCaptureOff()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                // Content expiry has not reached yet: written straight into the tables as the owner.
                db.Execute(@"INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc)
VALUES (N'g4', 1, 1, N'r4', 2, DATEADD(DAY, -40, GETUTCDATE()));
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT id, created_utc, 2, 1, 18, COMPRESS(N'Contoso old answer') FROM dbo.copilot_interactions WHERE id = 4;
INSERT conversation_content.response_summaries (interaction_id, created_utc, outcome, summary, model_deployment)
SELECT id, created_utc, 1, N'Contoso old summary', N'contoso-summary' FROM dbo.copilot_interactions WHERE id = 4;");
                const string ninetyDays = "DECLARE @from datetime = DATEADD(DAY, -90, GETUTCDATE()), @to datetime = DATEADD(HOUR, 1, GETUTCDATE());\r\n" +
                    "EXEC conversation_content.read_conversations @reason_code = 1, @from_utc = @from, @to_utc = @to;";

                CollectionAssert.AreEqual(new[] { 2, 3 }, AsUser(db, "u_reader", connection => ReadIds(connection, ninetyDays)));

                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 0, @summaries_enabled = 0, @retention_days = 30;"));
                CollectionAssert.AreEqual(new[] { 2, 3 }, AsUser(db, "u_reader", connection => ReadIds(connection, ninetyDays)),
                    "Switching capture off keeps what is still inside the retention period readable.");

                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 0, @summaries_enabled = 0, @retention_days = 3650;"));
                CollectionAssert.AreEqual(new[] { 4, 2, 3 }, AsUser(db, "u_reader", connection => ReadIds(connection, ninetyDays)),
                    "The 40-day-old message was hidden by the retention period, not by anything else.");
            }
        }

        /// <summary>
        /// A reader whose session is at READ UNCOMMITTED still gets only the committed retention period: another session's
        /// change to it that has not committed, and here is rolled back, never decides what a read returns. The procedure
        /// reads at READ COMMITTED, so with locking it waits for that session, and SQL Server puts the reader's own
        /// isolation level back when it returns.
        /// </summary>
        [TestMethod]
        public void UnderReadUncommittedAReadWaitsForAnotherSessionsUnfinishedRetentionChangeRatherThanUseIt() =>
            ReadsOnlyTheCommittedRetentionPeriodUnderReadUncommitted(readCommittedSnapshot: false);

        /// <summary>
        /// As <see cref="UnderReadUncommittedAReadWaitsForAnotherSessionsUnfinishedRetentionChangeRatherThanUseIt"/>, on a
        /// database with READ_COMMITTED_SNAPSHOT on, as Azure SQL Database has by default: the read takes the last committed
        /// retention period without waiting.
        /// </summary>
        [TestMethod]
        public void UnderReadUncommittedWithReadCommittedSnapshotAReadUsesTheCommittedRetentionPeriodWithoutWaiting() =>
            ReadsOnlyTheCommittedRetentionPeriodUnderReadUncommitted(readCommittedSnapshot: true);

        private static void ReadsOnlyTheCommittedRetentionPeriodUnderReadUncommitted(bool readCommittedSnapshot)
        {
            using (var db = UpgradedDatabaseWithContent().DisposeWithin(30))
            {
                // Set either way: a new database takes the option from model, which a test server can have changed. The option
                // needs the database to itself, and a connection pool can keep an idle session of the test's own in it, so the
                // change ends any other session at once, and has a time-out of its own.
                db.Execute("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT " + (readCommittedSnapshot ? "ON" : "OFF") + " WITH ROLLBACK IMMEDIATE;",
                    commandTimeoutSeconds: 60);

                // Outside the 30-day retention period and not yet expired: written straight into the tables as the owner.
                db.Execute(@"INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc)
VALUES (N'g4', 1, 1, N'r4', 2, DATEADD(DAY, -40, GETUTCDATE()));
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT id, created_utc, 2, 1, 18, COMPRESS(N'Contoso old answer') FROM dbo.copilot_interactions WHERE id = 4;
INSERT conversation_content.response_summaries (interaction_id, created_utc, outcome, summary, model_deployment)
SELECT id, created_utc, 1, N'Contoso old summary', N'contoso-summary' FROM dbo.copilot_interactions WHERE id = 4;");
                const string ninetyDays = "DECLARE @from datetime = DATEADD(DAY, -90, GETUTCDATE()), @to datetime = DATEADD(HOUR, 1, GETUTCDATE());\r\n" +
                    "EXEC conversation_content.read_conversations @reason_code = 1, @from_utc = @from, @to_utc = @to;";

                bool waited = false, finishedWhileChangeOpen = false, finished;
                Exception failure = null;
                var faults = new List<Exception>();
                SessionWork<(List<int> Ids, int Isolation)> run;
                using (var writer = new SqlConnection(LikeSqlcmd(db)))
                {
                    writer.Open();
                    var writerSession = Convert.ToInt32(Scalar(writer, "SELECT @@SPID;"));
                    // Ten years, not yet committed: under READ UNCOMMITTED it would bring the 40-day-old message back.
                    Execute(writer, "BEGIN TRANSACTION; UPDATE conversation_content.capture_state SET retention_days = 3650 WHERE singleton = 1;");

                    // The read's time-out, 120 seconds, outlasts WaitsFor (about 90 seconds at most; see there), so only
                    // what WaitsFor sees decides whether it waited.
                    // And a read that finishes only after the rollback proves nothing, so the change stays open until the read
                    // has finished or was seen waiting. Then, on the same session and with a time-out of its own, the task reads
                    // the session's isolation level; REVERT doesn't change it.
                    run = new SessionWork<(List<int> Ids, int Isolation)>(
                        OpenLikeSqlcmd(db, "EXECUTE AS USER = N'u_reader'; SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;"),
                        reader =>
                        {
                            var read = ReadIds(reader, ninetyDays, commandTimeout: 120);
                            using (var isolation = new SqlCommand(
                                "REVERT; SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID;", reader)
                                { CommandTimeout = 30 })
                            {
                                return (Ids: read, Isolation: Convert.ToInt32(isolation.ExecuteScalar()));
                            }
                        });
                    try
                    {
                        waited = WaitsFor(db, run.Session, writerSession, run.Work);
                        finishedWhileChangeOpen = !waited && Task.WaitAny(new Task[] { run.Work }, TimeSpan.FromSeconds(30)) == 0;
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    try
                    {
                        Execute(writer, "ROLLBACK;");
                    }
                    catch (Exception ex)
                    {
                        faults.Add(ex);
                    }
                    // Even when watching or the rollback failed, the test goes on only once the read has ended: its own command
                    // times out after 120 seconds, and past 150 it is ended by dropping the test's database.
                    finished = run.Join(db, 150, faults);
                }

                ThrowIfFailed(failure, faults, run.Work, finished);
                Assert.IsTrue(finished, $"The read finishes once the other session's change is rolled back; it {Sentence(Outcome(run.Work))}");
                var (ids, isolationAfter) = run.Work.GetAwaiter().GetResult();

                CollectionAssert.AreEqual(new[] { 2, 3 }, ids,
                    "The committed retention period is 30 days; another session's unfinished change to it must not bring back older content");
                Assert.AreEqual(!readCommittedSnapshot, waited, readCommittedSnapshot
                    ? "With READ_COMMITTED_SNAPSHOT on, the read takes the last committed retention period without waiting."
                    : "With locking READ COMMITTED, the read waits for the other session's unfinished change.");
                if (readCommittedSnapshot)
                {
                    Assert.IsTrue(finishedWhileChangeOpen,
                        "With READ_COMMITTED_SNAPSHOT on, the read finishes while the other session's change is still unfinished.");
                }
                Assert.AreEqual(1, isolationAfter, "The reader's own isolation level, READ UNCOMMITTED, is back when the procedure returns.");
            }
        }

        [TestMethod]
        public void ExpiryDeletesOneOldestFirstBatchPerCallAndNeverTheAccessAudit()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                db.Execute(@"INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc)
VALUES (N'g4', 1, 1, N'r4', 1, DATEADD(DAY, -42, GETUTCDATE())), (N'g5', 1, 1, N'r5', 1, DATEADD(DAY, -41, GETUTCDATE())),
       (N'g6', 1, 1, N'r6', 1, DATEADD(DAY, -40, GETUTCDATE()));
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT id, created_utc, 1, 1, 18, COMPRESS(N'Contoso old prompt') FROM dbo.copilot_interactions WHERE id IN (4, 5, 6);");
                AsUser(db, "u_reader", connection => Execute(connection, ReadAsReader));
                Assert.IsTrue(Convert.ToInt32(Status(db, "content_overdue_hours")) >= 239,
                    "The oldest message passed out of the retention period about 12 days ago.");

                const string expireTwo = @"DECLARE @b int, @s int, @g int, @more bit;
EXEC conversation_content.expire_content @retention_days = 30, @batch_size = 2, @bodies_deleted = @b OUTPUT,
    @summaries_deleted = @s OUTPUT, @gaps_deleted = @g OUTPUT, @more_remaining = @more OUTPUT;
SELECT CONCAT(@b, N'|', CAST(@more AS int));";
                Assert.AreEqual("2|1", AsUser(db, "u_service", connection => Scalar(connection, expireTwo)));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies WHERE interaction_id IN (4, 5)"),
                    "The oldest go first.");
                Assert.AreEqual("1|0", AsUser(db, "u_service", connection => Scalar(connection, expireTwo)));
                Assert.AreEqual(2, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies"));

                // The documented immediate delete: all content, none of the audit.
                AsUser(db, "u_service", connection => Execute(connection, @"DECLARE @more bit = 1;
WHILE @more = 1 EXEC conversation_content.expire_content @retention_days = 0, @more_remaining = @more OUTPUT;"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.response_summaries"));
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));
                Assert.AreEqual(3, Count(db, "SELECT COUNT(*) FROM dbo.copilot_interactions WHERE id <= 3"),
                    "Expiry deletes content, never the interactions the reports count.");

                var inATransaction = db.Scalar(@"BEGIN TRANSACTION;
DECLARE @r int = NULL, @message nvarchar(2048);
BEGIN TRY
    EXEC @r = conversation_content.expire_content @retention_days = 0;
END TRY
BEGIN CATCH
    SET @message = ERROR_MESSAGE();
END CATCH;
DECLARE @state int = XACT_STATE(), @open int = @@TRANCOUNT;
ROLLBACK;
SELECT CONCAT(@state, N'|', @open, N'|', @message);") as string;
                StringAssert.StartsWith(inATransaction, "1|1|expire_content [51122]", inATransaction);
            }
        }

        [TestMethod]
        public void TheAccessAuditExpiresOnlyAfterItsOwnPeriod()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                AsUser(db, "u_reader", connection => Execute(connection, ReadAsReader));
                db.Execute(@"INSERT conversation_content.read_audit (requested_utc, access_path, original_login, database_user, reason_code,
    scope_from_utc, scope_to_utc, kinds, max_rows)
VALUES (DATEADD(DAY, -400, SYSUTCDATETIME()), 1, N'contoso\old', N'u_reader', 1,
    DATEADD(DAY, -401, GETUTCDATE()), DATEADD(DAY, -400, GETUTCDATE()), 7, 200);");

                const string expire = @"DECLARE @d int, @more bit;
EXEC conversation_content.expire_access_audit @audit_retention_days = {0}, @deleted = @d OUTPUT, @more_remaining = @more OUTPUT;
SELECT @d;";
                Assert.AreEqual(0, Convert.ToInt32(AsUser(db, "u_service", connection => Scalar(connection, string.Format(expire, 0)))),
                    "0 keeps the access audit for ever.");
                Assert.AreEqual(1, Convert.ToInt32(AsUser(db, "u_service", connection => Scalar(connection, string.Format(expire, 365)))));
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit WHERE original_login = N'contoso\\old'"));

                var tooShort = Refused(db, "u_service", "EXEC conversation_content.expire_access_audit @audit_retention_days = 7;");
                Assert.AreEqual(51126, tooShort.Number, tooShort.Message);

                Assert.AreEqual(1, AsUser(db, "u_auditor", connection => RowCount(connection,
                    "EXEC conversation_content.read_access_audit @from_utc = '20000101', @to_utc = '21000101';")),
                    "The auditor sees the read that is still inside the audit's retention period.");
            }
        }

        [TestMethod]
        public void DeletingAnInteractionDeletesItsContentForAnIdentityDeniedTheContentTables()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                AsUser(db, "u_runtime", connection => Execute(connection, "DELETE dbo.copilot_interactions WHERE id = 3;"));

                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies WHERE interaction_id = 3"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.response_summaries"));
            }
        }

        [TestMethod]
        public void ARerunRepairsAMissingGrantAndForeignKey()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                db.Execute("REVOKE EXECUTE ON OBJECT::conversation_content.read_conversations FROM conversation_content_reader; " +
                    "ALTER TABLE conversation_content.response_summaries DROP CONSTRAINT FK_conversation_content_response_summaries_interaction;");

                var broken = Assert.ThrowsException<SqlException>(() => db.Execute("EXEC conversation_content.validate_install;"));
                Assert.AreEqual(51190, broken.Number, broken.Message);
                StringAssert.Contains(broken.Message, "ON DELETE CASCADE");
                StringAssert.Contains(broken.Message, "EXECUTE on conversation_content.read_conversations to conversation_content_reader");

                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                db.Execute("EXEC conversation_content.validate_install;");
                Assert.AreEqual(3, CascadingForeignKeys(db));
                Assert.AreEqual(1, StampCount(db));
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.response_summaries"));
            }
        }

        /// <summary>
        /// get_content_status reads content_kind, oldest_created_utc and items from every gap in the period. When the index
        /// held newest_created_utc alone, a plan compiled for a one-day window looked up each gap in the table: about
        /// 325,000 reads for 92 days at 210,000 synthetic gaps. Those columns have to be in the index, and a re-run has to
        /// rebuild an index created without them.
        /// </summary>
        [TestMethod]
        public void TheGapIndexHoldsEverythingTheStatusReadsFromIt()
        {
            using (var db = NewDatabase())
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                Assert.AreEqual(3, GapIndexIncludedColumns(db));

                db.Execute("CREATE INDEX IX_conversation_content_capture_gaps_newest_created_utc ON conversation_content.capture_gaps " +
                    "(newest_created_utc) WITH (DROP_EXISTING = ON);");
                Assert.AreEqual(0, GapIndexIncludedColumns(db));

                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                Assert.AreEqual(3, GapIndexIncludedColumns(db), "A re-run must rebuild the index with the columns the status reads.");
                db.Execute("EXEC conversation_content.validate_install;");
            }
        }

        private const string BoundedStatusId = "202612181000001_BoundConversationCaptureGapStatus";
        private const string BoundedStatusPredecessorId = "202612180900001_AddTeamsScoredMessageCount";
        private static string BoundedStatusScript() => BoundedStatusChainScript(BoundedStatusId);
        private static string BoundedStatusChainScript(string migrationId) => File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(FindThreadsScriptPath()), migrationId + ".manual.sql"));

        private static void ApplyBoundedStatusPredecessor(ScratchDatabase db)
        {
            db.ExecuteScript(SearchScript(), quotedIdentifierOn: false);
            db.ExecuteScript(AppContextScript(), quotedIdentifierOn: false);
            db.Execute("CREATE TABLE dbo.teams_channel_stats_log (id int NOT NULL PRIMARY KEY);");
            db.ExecuteScript(BoundedStatusChainScript(BoundedStatusPredecessorId), quotedIdentifierOn: false);
        }

        [TestMethod]
        public void BoundedStatusPreservesExactSparseCountsAndMarksAnIncompleteZeroAsALowerBound()
        {
            using (var db = ThreadsDatabase())
            {
                var from = new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc);
                var to = from.AddDays(1);
                db.Execute(@"
INSERT conversation_content.capture_gaps (content_kind, reason, items, oldest_created_utc, newest_created_utc)
VALUES (1, 1, 9, '20260130', '20260201 23:59'), (1, 1, 2147483647, '20260201', '20260202'),
       (1, 1, 2, '20260202', '20260202'), (2, 3, 5, '20260202', '20260203'),
       (2, 3, 17, '20260203', '20260203');");
                var before = StatusThroughTheStore(db, "u_runtime", from, to);
                Assert.AreEqual(2147483649L, before.PeriodBodyGapItems);
                Assert.AreEqual(5L, before.PeriodSummaryGapItems);
                Assert.IsFalse(before.PeriodGapItemsLowerBound, "The new store still reads the predecessor's result shape.");
                ApplyBoundedStatusPredecessor(db);
                db.ExecuteScript(BoundedStatusScript(), quotedIdentifierOn: false);
                db.ExecuteScript(BoundedStatusScript(), quotedIdentifierOn: true);
                Assert.AreEqual(1, Count(db, $@"SELECT COUNT(*) FROM dbo.__MigrationHistory n
                    JOIN dbo.__MigrationHistory p ON p.MigrationId = N'{BoundedStatusPredecessorId}'
                    WHERE n.MigrationId = N'{BoundedStatusId}' AND n.Model = p.Model"));

                var exact = StatusThroughTheStore(db, "u_runtime", from, to);
                Assert.AreEqual(before.PeriodBodyGapItems, exact.PeriodBodyGapItems);
                Assert.AreEqual(before.PeriodSummaryGapItems, exact.PeriodSummaryGapItems);
                Assert.IsFalse(exact.PeriodGapItemsLowerBound);

                db.Execute(@"
WITH digits(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) d(n))
INSERT conversation_content.capture_gaps (content_kind, reason, items, oldest_created_utc, newest_created_utc)
SELECT TOP (5000) 1, 1, 1, '20260501', '20260501'
FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits d;");
                var capped = StatusThroughTheStore(db, "u_runtime", from.AddDays(2), from.AddDays(3));
                Assert.AreEqual(0L, capped.PeriodBodyGapItems);
                Assert.AreEqual(0L, capped.PeriodSummaryGapItems);
                Assert.IsTrue(capped.PeriodGapItemsLowerBound);
                var wide = StatusThroughTheStore(db, "u_runtime", from, from.AddYears(1));
                Assert.IsTrue(wide.PeriodGapItemsLowerBound);
                Assert.IsTrue(wide.PeriodBodyGapItems > exact.PeriodBodyGapItems && wide.PeriodBodyGapItems < exact.PeriodBodyGapItems + 5000);
                Assert.AreEqual(22L, wide.PeriodSummaryGapItems);

                var dateless = StatusThroughTheStore(db, "u_runtime");
                Assert.IsTrue(dateless.CallerIsService);
                Assert.IsNull(dateless.PeriodBodyGapItems);
                Assert.IsFalse(dateless.PeriodGapItemsLowerBound);
                Assert.AreEqual(true, Status(db, "caller_is_service"));
                Assert.AreEqual(51161, Refused(db, "u_writer", "EXEC conversation_content.get_content_status;").Number);
            }
        }

        [TestMethod]
        public void BoundedStatusRefusesWithoutItsPredecessorOrCoveringIndex()
        {
            using (var db = ThreadsDatabase())
            {
                const string definition = "SELECT OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.get_content_status'))";
                var previous = db.Scalar(definition);
                var errors = RunLikeSqlcmd(db, BoundedStatusScript());
                StringAssert.Contains(string.Join("\n", errors), "apply " + BoundedStatusPredecessorId + " first");
                Assert.AreEqual(previous, db.Scalar(definition));

                ApplyBoundedStatusPredecessor(db);
                db.Execute("CREATE INDEX IX_conversation_content_capture_gaps_newest_created_utc ON conversation_content.capture_gaps " +
                    "(newest_created_utc DESC) INCLUDE (content_kind, oldest_created_utc, items) WITH (DROP_EXISTING = ON);");
                errors = RunLikeSqlcmd(db, BoundedStatusScript());
                StringAssert.Contains(string.Join("\n", errors), "covering index is missing or has changed");
                Assert.AreEqual(previous, db.Scalar(definition));
                Assert.AreEqual(0, Count(db, $"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{BoundedStatusId}'"));

                db.Execute("DROP TABLE dbo.__MigrationHistory;");
                errors = RunLikeSqlcmd(db, BoundedStatusScript());
                StringAssert.Contains(string.Join("\n", errors), "on an upgraded analytics database");
                Assert.AreEqual(previous, db.Scalar(definition));
            }
        }

        /// <summary>
        /// Before each chunk's model calls the capture asks when summaries were switched on, with a summary batch that holds
        /// nothing: the procedure answers with the epoch it stores under, read under the same lock, and writes nothing.
        /// </summary>
        [TestMethod]
        public async Task AnEmptySummaryBatchSaysWhenSummariesWereSwitchedOn_AndStoresNothing()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                var stored = Count(db, "SELECT COUNT(*) FROM conversation_content.response_summaries");
                var recorded = (DateTime)db.Scalar("SELECT summaries_since_utc FROM conversation_content.capture_state WHERE singleton = 1;");
                Assert.AreEqual(recorded, await ConversationContentStore.SummariesSwitchedOnSinceAsync(db.ConnectionString),
                    "The epoch the procedure stores under, at full precision.");

                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 1, @summaries_enabled = 0, @retention_days = 30;"));

                Assert.IsNull(await ConversationContentStore.SummariesSwitchedOnSinceAsync(db.ConnectionString));
                Assert.AreEqual(stored, Count(db, "SELECT COUNT(*) FROM conversation_content.response_summaries"));
            }
        }

        private static int GapIndexIncludedColumns(ScratchDatabase db) => Count(db,
            "SELECT COUNT(*) FROM sys.index_columns ic " +
            "JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id " +
            "JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id " +
            "WHERE i.object_id = OBJECT_ID(N'conversation_content.capture_gaps') " +
            "AND i.name = N'IX_conversation_content_capture_gaps_newest_created_utc' AND ic.is_included_column = 1 " +
            "AND c.name IN (N'content_kind', N'oldest_created_utc', N'items')");

        /// <summary>
        /// Opens a transaction that has read <paramref name="table"/> under REPEATABLE READ, so it keeps the locks that a
        /// running import or a long report query holds, and that a foreign key's schema lock has to wait for.
        /// </summary>
        private static SqlTransaction HoldTable(SqlConnection holder, string table)
        {
            holder.Open();
            var hold = holder.BeginTransaction(IsolationLevel.RepeatableRead);
            using (var read = new SqlCommand($"SELECT COUNT(*) FROM {table};", holder, hold))
            {
                read.ExecuteScalar();
            }
            return hold;
        }

        private const string InteractionsTable = "dbo.copilot_interactions";
        private const string WatermarksTable = "dbo.copilot_interaction_user_watermarks";

        private static SqlTransaction HoldInteractions(SqlConnection holder) => HoldTable(holder, InteractionsTable);

        [TestMethod]
        public void WaitingForABusyInteractionsTableDoesNotHoldUpItsOtherQueries() =>
            WaitingForABusyTableDoesNotHoldUpItsOtherQueries(InteractionsTable);

        /// <summary>The read records' key refers to the watermarks, which the importer writes for every chunk.</summary>
        [TestMethod]
        public void WaitingForABusyWatermarksTableDoesNotHoldUpItsOtherQueries() =>
            WaitingForABusyTableDoesNotHoldUpItsOtherQueries(WatermarksTable);

        /// <summary>
        /// The table stays busy past the switch from attempts that never wait to attempts that wait up to a second, at 10
        /// seconds, while queries on both tables the keys refer to keep running. A queued request for a schema lock holds up
        /// every later query on its table, so the 2-second bound on the slowest query is what proves each timed attempt is
        /// short: an attempt that waited several seconds would fail it.
        /// </summary>
        private static void WaitingForABusyTableDoesNotHoldUpItsOtherQueries(string table)
        {
            using (var db = NewDatabase())
            using (var holder = new SqlConnection(db.ConnectionString))
            using (var reader = new SqlConnection(db.ConnectionString))
            {
                var hold = HoldTable(holder, table);
                var upgrade = Task.Run(() => RunLikeSqlcmd(db, Script()));

                var waitForForeignKeys = Stopwatch.StartNew();
                while (Count(db, "SELECT COUNT(*) FROM sys.dm_exec_requests AS r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS t " +
                    "WHERE r.session_id <> @@SPID AND r.database_id = DB_ID() AND t.text LIKE N'%ADD CONSTRAINT FK[_]conversation[_]content[_]interaction[_]bodies[_]interaction%'") == 0)
                {
                    if (upgrade.IsCompleted) Assert.Fail("The upgrade ended before it reached its foreign keys: " + string.Join(Environment.NewLine, upgrade.Result));
                    Assert.IsTrue(waitForForeignKeys.Elapsed < TimeSpan.FromMinutes(2), "The upgrade did not reach its foreign keys.");
                    Thread.Sleep(50);
                }

                // The upgrade is now asking for its schema lock: without waiting for 10 seconds, then waiting up to a second
                // per attempt. The table stays busy for 15 seconds, so the upgrade makes about five timed attempts first.
                var sinceForeignKeys = Stopwatch.StartNew();
                var waitingWhenReleased = false;
                var release = Task.Run(() =>
                {
                    Thread.Sleep(TimeSpan.FromSeconds(15));
                    waitingWhenReleased = !upgrade.IsCompleted;
                    hold.Commit();
                });
                var slowest = new Dictionary<string, TimeSpan> { [InteractionsTable] = TimeSpan.Zero, [WatermarksTable] = TimeSpan.Zero };
                var queriesDuringTimedAttempts = 0;
                reader.Open();
                while (!upgrade.IsCompleted)
                {
                    foreach (var queried in slowest.Keys.ToList())
                    {
                        var query = Stopwatch.StartNew();
                        Scalar(reader, $"SELECT COUNT(*) FROM {queried};");
                        if (query.Elapsed > slowest[queried]) slowest[queried] = query.Elapsed;
                    }
                    if (sinceForeignKeys.Elapsed > TimeSpan.FromSeconds(11) && !release.IsCompleted) queriesDuringTimedAttempts++;
                    Thread.Sleep(20);
                }
                release.Wait();

                var errors = upgrade.Result;
                Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors));
                foreach (var queried in slowest)
                    Assert.IsTrue(queried.Value < TimeSpan.FromSeconds(2),
                        $"A query on {queried.Key} waited {queried.Value.TotalSeconds:N1} s while the upgrade asked for its schema lock on {table}.");
                Assert.IsTrue(waitingWhenReleased, "The upgrade finished before the table was released, so it never made a timed attempt.");
                Assert.IsTrue(queriesDuringTimedAttempts > 0, "No query ran while the upgrade made its timed attempts.");
                Assert.AreEqual(3, CascadingForeignKeys(db));
                Assert.AreEqual(1, StampCount(db));
            }
        }

        [TestMethod]
        public void WhenTheInteractionsTableStaysBusyTheUpgradeStopsAndSaysWhyAndARerunFinishesIt() =>
            WhenATableStaysBusyTheUpgradeStopsAndSaysWhyAndARerunFinishesIt(InteractionsTable, keysAddedMeanwhile: 0);

        /// <summary>
        /// The two keys to the interactions commit on their own before the key to the watermarks is tried, so they are
        /// kept, and the re-run adds only the missing one.
        /// </summary>
        [TestMethod]
        public void WhenTheWatermarksTableStaysBusyTheUpgradeStopsAndSaysWhyAndARerunFinishesIt() =>
            WhenATableStaysBusyTheUpgradeStopsAndSaysWhyAndARerunFinishesIt(WatermarksTable, keysAddedMeanwhile: 2);

        private static void WhenATableStaysBusyTheUpgradeStopsAndSaysWhyAndARerunFinishesIt(string table, int keysAddedMeanwhile)
        {
            using (var db = NewDatabase())
            {
                List<string> errors;
                var timer = Stopwatch.StartNew();
                using (var holder = new SqlConnection(db.ConnectionString))
                using (var hold = HoldTable(holder, table))
                {
                    // The last batch checks that the lock time-out and transaction count are put back on every path.
                    errors = RunLikeSqlcmd(db, Script() + "\r\nGO\r\nDECLARE @lock_timeout int = @@LOCK_TIMEOUT, @trancount int = @@TRANCOUNT;\r\n" +
                        "IF @lock_timeout <> -1 OR @trancount <> 0 RAISERROR(N'session left with LOCK_TIMEOUT %d and TRANCOUNT %d', 16, 1, @lock_timeout, @trancount);\r\n");
                    hold.Commit();
                }
                timer.Stop();

                var lockError = errors.SingleOrDefault(e => e.Contains("[51150]"));
                Assert.IsNotNull(lockError, string.Join(Environment.NewLine, errors));
                StringAssert.Contains(lockError, "Lock request time out period exceeded");
                StringAssert.Contains(lockError, "Stop the Office 365 importer WebJob");
                StringAssert.Contains(lockError, table);
                Assert.IsFalse(errors.Any(e => e.Contains("session left with")), string.Join(Environment.NewLine, errors));
                Assert.IsTrue(errors.Last().Contains("NOT stamped"), errors.Last());
                StringAssert.Contains(errors.Last(), "not linked to dbo.copilot_interactions and dbo.copilot_interaction_user_watermarks");
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM sys.procedures WHERE schema_id = SCHEMA_ID(N'conversation_content')"),
                    "Nothing that could store content or a read record may exist before all three keys do.");
                Assert.AreEqual(0, StampCount(db));
                Assert.AreEqual(keysAddedMeanwhile, CascadingForeignKeys(db));
                Assert.IsTrue(timer.Elapsed >= TimeSpan.FromSeconds(30), $"It gave up after {timer.Elapsed.TotalSeconds:N1} s.");

                db.ExecuteScript(Script(), quotedIdentifierOn: false);

                Assert.AreEqual(3, CascadingForeignKeys(db));
                Assert.AreEqual(1, StampCount(db));
                db.Execute("EXEC conversation_content.validate_install;");
            }
        }

        /// <summary>
        /// A manual run in a session that has set a LOCK_TIMEOUT, while another session's schema change on one of the
        /// tables is unfinished (here, the same key being added by a second run): the linking step fails with a plain
        /// 1222 before its first attempt. When the step is compiled afresh, as here in a new database, SQL Server gives
        /// up compiling it before any of it runs, so it never puts the default lock time-out back, and the check after
        /// the step, which keeps that lock time-out, times out as well, because the change stays unfinished. That check
        /// has to stop the script, or a client that carries on after an error (SSMS, sqlcmd without -b) creates the
        /// procedures without the keys.
        /// </summary>
        [TestMethod]
        public void WhenTheLinkCheckCannotReadTheKeysTheManualScriptCreatesNothingAfterIt()
        {
            using (var db = NewDatabase())
            using (var upgrade = new SqlConnection(db.ConnectionString))
            using (var holder = new SqlConnection(db.ConnectionString))
            {
                var script = Script();
                var linking = LinkingStep(script);
                upgrade.Open();
                var errors = RunLikeSqlcmd(upgrade, script.Substring(0, linking));
                Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors));

                holder.Open();
                using (var change = holder.BeginTransaction())
                {
                    using (var addKey = new SqlCommand(AddReadRecordKeySql, holder, change))
                    {
                        addKey.ExecuteNonQuery();
                    }
                    Execute(upgrade, "SET LOCK_TIMEOUT 250;");
                    errors = RunLikeSqlcmd(upgrade, script.Substring(linking));
                    change.Rollback();
                }

                // Batches after the check may repeat the time-out while they are compiled, but no upgrade step after it runs.
                var all = string.Join(Environment.NewLine, errors);
                Assert.IsTrue(errors.Count >= 2, all);
                StringAssert.Contains(errors[0], "Lock request time out period exceeded");
                Assert.IsFalse(errors.Any(e => e.Contains("[51150]")), all);
                StringAssert.Contains(errors[1], "NOT stamped - could not check that conversation content is linked");
                StringAssert.Contains(errors[1], "Lock request time out period exceeded");
                // Read as objects: with NOEXEC still on, a SELECT returns nothing.
                Assert.AreEqual(0, Scalar(upgrade, "SELECT @@TRANCOUNT;"), "No transaction may be left open.");
                Assert.AreEqual(250, Scalar(upgrade, "SELECT @@LOCK_TIMEOUT;"),
                    "SQL Server gave up compiling the step, before any of it ran, so the session's lock time-out stays.");
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM sys.procedures WHERE schema_id = SCHEMA_ID(N'conversation_content')"),
                    "Nothing that could store content or a read record may exist before all three keys do.");
                Assert.AreEqual(0, CascadingForeignKeys(db));
                Assert.AreEqual(0, StampCount(db));

                db.ExecuteScript(script, quotedIdentifierOn: false);

                Assert.AreEqual(3, CascadingForeignKeys(db));
                Assert.AreEqual(1, StampCount(db));
                db.Execute("EXEC conversation_content.validate_install;");
            }
        }

        /// <summary>
        /// A client with a command time-out that carries on after an error, in a session with no lock time-out, while another
        /// session's schema change on one of the tables is unfinished: the linking step waits for that change, here
        /// while SQL Server compiles it, and so does the check after the step, until the client cancels each of them. A
        /// cancel ends a batch without running its CATCH, so the check has to stop the script all the same, or the
        /// procedures are created without the keys.
        /// </summary>
        [TestMethod]
        public void WhenAClientTimeOutEndsTheLinkCheckTheManualScriptCreatesNothingAfterIt()
        {
            using (var db = NewDatabase())
            using (var upgrade = new SqlConnection(LikeSqlcmd(db)))
            using (var holder = new SqlConnection(db.ConnectionString))
            {
                var script = Script();
                var linking = LinkingStep(script);
                upgrade.Open();
                var errors = RunLikeSqlcmd(upgrade, script.Substring(0, linking));
                Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors));

                holder.Open();
                using (var change = holder.BeginTransaction())
                {
                    using (var addKey = new SqlCommand(AddReadRecordKeySql, holder, change))
                    {
                        addKey.ExecuteNonQuery();
                    }
                    errors = RunLikeSqlcmd(upgrade, script.Substring(linking), commandTimeout: 1);
                    change.Rollback();
                }

                // Batches after the check may time out too while they are compiled, but no upgrade step after it runs.
                var all = string.Join(Environment.NewLine, errors);
                // Read as objects: with NOEXEC still on, a SELECT returns nothing.
                Assert.AreEqual(0, Scalar(upgrade, "SELECT @@TRANCOUNT;"), "No transaction may be left open. " + all);
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM sys.procedures WHERE schema_id = SCHEMA_ID(N'conversation_content')"),
                    "Nothing that could store content or a read record may exist before all three keys do. " + all);
                Assert.AreEqual(0, CascadingForeignKeys(db), all);
                Assert.AreEqual(0, StampCount(db), all);
                Assert.IsTrue(errors.Count >= 3, all);
                StringAssert.Contains(errors[0], "Execution Timeout Expired");
                StringAssert.Contains(errors[1], "Execution Timeout Expired");
                StringAssert.Contains(errors[2], "NOT stamped - the check that conversation content is linked");
                StringAssert.Contains(errors[2], "did not finish");
                Assert.IsFalse(errors.Any(e => e.Contains("[51150]")), all);
                Assert.AreEqual(-1, Scalar(upgrade, "SELECT @@LOCK_TIMEOUT;"), "The step was cancelled before it set a lock time-out.");
                Assert.AreEqual(DBNull.Value, Scalar(upgrade, "SELECT SESSION_CONTEXT(N'AddCopilotConversationContent.links');"),
                    "The check's record is cleared once it has been acted on.");

                db.ExecuteScript(script, quotedIdentifierOn: false);

                Assert.AreEqual(3, CascadingForeignKeys(db));
                Assert.AreEqual(1, StampCount(db));
                db.Execute("EXEC conversation_content.validate_install;");
            }
        }

        /// <summary>
        /// A cancel can also end the linking step inside its own transaction: here, just before it commits the read records'
        /// key, the content's two being committed. The check after the step must not count a key that is not committed, nor
        /// leave that transaction open: everything the run went on to create inside it, the stamp included, would be rolled
        /// back when the session ended.
        /// </summary>
        [TestMethod]
        public void TheLinkCheckRollsBackWhatACancelledLinkingStepLeftOpenAndCountsOnlyCommittedKeys()
        {
            using (var db = NewDatabase())
            using (var upgrade = new SqlConnection(LikeSqlcmd(db)))
            {
                var script = Script();
                var check = LinkCheck(script);
                upgrade.Open();
                var errors = RunLikeSqlcmd(upgrade, script.Substring(0, check));
                Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors));
                Assert.AreEqual(3, CascadingForeignKeys(db));

                Execute(upgrade, "ALTER TABLE conversation_content.user_reads DROP CONSTRAINT FK_conversation_content_user_reads_user;");
                Execute(upgrade, "BEGIN TRANSACTION; " + AddReadRecordKeySql);
                Assert.AreEqual(1, Scalar(upgrade, "SELECT @@TRANCOUNT;"));

                errors = RunLikeSqlcmd(upgrade, script.Substring(check));

                // On the upgrade's own connection first: another would wait for its locks if the transaction were still open.
                var trancount = Scalar(upgrade, "SELECT @@TRANCOUNT;");
                if (!Equals(trancount, 0)) Execute(upgrade, "IF @@TRANCOUNT > 0 ROLLBACK;");
                var all = string.Join(Environment.NewLine, errors);
                Assert.AreEqual(0, trancount, "The run left the cancelled step's transaction open. " + all);
                Assert.IsTrue(errors.Count >= 1, all);
                StringAssert.Contains(errors[0], "NOT stamped - conversation content is not linked to dbo.copilot_interactions and dbo.copilot_interaction_user_watermarks");
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM sys.procedures WHERE schema_id = SCHEMA_ID(N'conversation_content')"),
                    "Nothing that could store content or a read record may exist before all three keys do.");
                Assert.AreEqual(2, CascadingForeignKeys(db));
                Assert.AreEqual(0, StampCount(db));

                db.ExecuteScript(script, quotedIdentifierOn: false);

                Assert.AreEqual(3, CascadingForeignKeys(db));
                Assert.AreEqual(1, StampCount(db));
                db.Execute("EXEC conversation_content.validate_install;");
            }
        }

        /// <summary>
        /// The decision after the link check carries on only on exactly what that check records when all three keys are
        /// there. = ignores trailing spaces under any collation, and case under the database's, so a value the check did
        /// not write must not pass for N'linked'. Nor may a value of another type that converts to the same text: varchar
        /// 'linked', or the bytes of N'linked' as varbinary. The check records only nvarchar.
        /// </summary>
        [TestMethod]
        public void TheLinkDecisionCarriesOnOnlyOnExactlyLinked()
        {
            var script = Script();
            var start = script.IndexOf("-- Manual script only: the decision.", LinkCheck(script), StringComparison.Ordinal);
            Assert.IsTrue(start > 0, "The decision after the link check was not found in the script.");
            var decision = Regex.Split(script.Substring(start), @"^[ \t]*GO[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)[0];

            using (var db = NewDatabase())
            using (var connection = new SqlConnection(LikeSqlcmd(db)))
            {
                connection.Open();
                foreach (var value in new[] { "N'linked '", "N'LINKED'", "N'Linked'", "'linked'", "0x6C0069006E006B0065006400" })
                {
                    Execute(connection, $"EXEC sys.sp_set_session_context @key = N'AddCopilotConversationContent.links', @value = {value};");
                    var error = Assert.ThrowsException<SqlException>(() => Execute(connection, decision), value);
                    StringAssert.Contains(error.Message, "NOT stamped - the check that conversation content is linked", value);
                    StringAssert.Contains(error.Message, "did not finish", value);
                    // Read as an object: with NOEXEC on, a SELECT returns nothing.
                    Assert.IsNull(Scalar(connection, "SELECT 42;"), value + ": the decision must stop the script.");
                    Execute(connection, "SET NOEXEC OFF;");
                }

                Execute(connection, "EXEC sys.sp_set_session_context @key = N'AddCopilotConversationContent.links', @value = N'linked';");
                Execute(connection, decision);
                Assert.AreEqual(42, Scalar(connection, "SELECT 42;"), "Exactly what the check records carries on.");
                Assert.AreEqual(DBNull.Value, Scalar(connection, "SELECT SESSION_CONTEXT(N'AddCopilotConversationContent.links');"),
                    "The decision clears the record once it has acted on it.");
            }
        }

        /// <summary>
        /// With the session context full, the check after the linking step has no room to record what it found, and even
        /// clearing a key that is not there fails (15665). So the decision clears the record only when there is one: with
        /// XACT_ABORT on, that error would end it before it stops the script. And the check first clears any record that an
        /// earlier run in the session left, or an old N'linked' would stand in for the record it has no room to write.
        /// </summary>
        [TestMethod]
        public void WithTheSessionContextFullTheLinkCheckStillStopsTheScript()
        {
            var script = Script();
            var batches = Regex.Split(script.Substring(LinkCheck(script)), @"^[ \t]*GO[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            StringAssert.StartsWith(batches[1].TrimStart(), "-- Manual script only: the decision.");
            var checkThenMore = batches[0] + "\r\nGO\r\n" + batches[1] + "\r\nGO\r\nCREATE TABLE #created_after_the_check (id int);";

            using (var db = NewDatabase())
            {
                foreach (var xactAbort in new[] { "ON", "OFF" })
                {
                    foreach (var earlierLinked in new[] { false, true })
                    {
                        var what = $"XACT_ABORT {xactAbort}, " + (earlierLinked ? "an earlier run's N'linked' in the session" : "no earlier record");
                        using (var connection = new SqlConnection(LikeSqlcmd(db)))
                        {
                            connection.Open();
                            if (earlierLinked)
                            {
                                Execute(connection, "EXEC sys.sp_set_session_context @key = N'AddCopilotConversationContent.links', @value = N'linked';");
                            }
                            FillSessionContext(connection);
                            Execute(connection, $"SET XACT_ABORT {xactAbort};");

                            var errors = RunLikeSqlcmd(connection, checkThenMore);

                            // The new database has no conversation content tables, so the most the check can record is that the keys are missing.
                            var all = what + ":" + Environment.NewLine + string.Join(Environment.NewLine, errors);
                            Assert.IsTrue(errors.Any(e => e.Contains("AddCopilotConversationContent: NOT stamped")), all);
                            if (!earlierLinked)
                            {
                                Assert.IsTrue(errors.Any(e => e.Contains("did not finish")), "With no room for any record. " + all);
                            }
                            Execute(connection, "SET NOEXEC OFF;");
                            Assert.AreEqual(DBNull.Value, Scalar(connection, "SELECT OBJECT_ID(N'tempdb..#created_after_the_check');"),
                                "Nothing after the check may run. " + all);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// The importer and the portal go by the migration's record, not by whether a procedure answers: both upgrade paths
        /// run step by step, so one that stopped part-way can leave procedures without the foreign keys that delete content
        /// with its interaction. Until the record exists the importer records no switch (a switch-on recorded before capture
        /// can run would read as a period kept) and captures nothing, and the portal reports the store as not installed.
        /// </summary>
        [TestMethod]
        public async Task UntilTheUpgradeIsRecordedTheImporterRecordsAndCapturesNothing()
        {
            using (var db = NewDatabase())
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                Assert.AreEqual(MigrationId, ConversationContentStore.MigrationId);
                Assert.IsTrue(await ConversationContentStore.IsInstalledAsync(db.ConnectionString));

                db.Execute("ALTER TABLE conversation_content.interaction_bodies DROP CONSTRAINT FK_conversation_content_interaction_bodies_interaction; " +
                    $"DELETE dbo.__MigrationHistory WHERE MigrationId = N'{MigrationId}';");

                Assert.IsFalse(await ConversationContentStore.IsInstalledAsync(db.ConnectionString));
                Assert.IsFalse((await ConversationContentStore.GetStatusAsync(db.ConnectionString)).Installed,
                    "Its procedures answer, but the step that links content to its interactions never finished.");

                var log = new RecordingLogger();
                var values = new Dictionary<string, string> { [ConversationContentSettings.FullCaptureEnabledName] = "true" };
                await ConversationContentMaintenance.RunAsync(new AppConfig
                {
                    ConnectionStrings = new AppConnectionStrings { DatabaseConnectionString = db.ConnectionString },
                    ConversationContent = ConversationContentSettings.Read(name => values.TryGetValue(name, out var value) ? value : null)
                }, log);

                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.capture_state"),
                    "A switch-on recorded now would date the start of capture before anything can be kept.");
                Assert.IsTrue(log.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("or that upgrade has not finished")),
                    string.Join(Environment.NewLine, log.Entries.Select(e => e.Message)));
            }
        }

        /// <summary>
        /// datetime2(6) and datetime2(7) are both 8 bytes, so a check of type and length alone accepts a table type that
        /// rounds what the importer sends to the microsecond. Validation compares precision and scale as well.
        /// </summary>
        [TestMethod]
        public void ATableTypeOfTheWrongScaleFailsValidationAndIsNotStamped()
        {
            using (var db = NewDatabase())
            {
                db.Execute("EXEC ('CREATE SCHEMA conversation_content');");
                db.Execute("CREATE TYPE conversation_content.user_read_list AS TABLE (user_id int NOT NULL PRIMARY KEY, " +
                    "window_from_utc datetime2(6) NOT NULL, read_to_utc datetime2(7) NOT NULL);");

                var errors = RunLikeSqlcmd(db, Script());

                Assert.IsTrue(errors.Any(e => e.Contains("conversation_content.user_read_list.window_from_utc is missing or has the wrong type")),
                    string.Join(Environment.NewLine, errors));
                Assert.IsTrue(errors.Last().Contains("NOT stamped"), errors.Last());
                Assert.AreEqual(0, StampCount(db));
                var validation = Assert.ThrowsException<SqlException>(() => db.Execute("EXEC conversation_content.validate_install;"));
                Assert.AreEqual(51190, validation.Number, validation.Message);
            }
        }

        /// <summary>
        /// Expiry raises a loss bound before deleting, and the status never reports anything earlier as retained. A
        /// retention period that is shortened, expired and lengthened again, or a deletion of all content, therefore never
        /// leaves a period whose content and gaps were deleted looking complete, and a search over it never says that
        /// nothing happened.
        /// </summary>
        [TestMethod]
        public async Task APeriodWhoseContentExpiryDeletedIsNeverCoveredAgain()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                db.Execute(@"UPDATE conversation_content.capture_state SET full_capture_since_utc = DATEADD(DAY, -20, SYSUTCDATETIME()),
    summaries_since_utc = DATEADD(DAY, -20, SYSUTCDATETIME()), covered_from_utc = DATEADD(DAY, -20, SYSUTCDATETIME()),
    last_cycle_utc = DATEADD(MINUTE, -1, SYSUTCDATETIME());
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc)
VALUES (N'g4', 1, 1, N'r4', 1, DATEADD(DAY, -10, GETUTCDATE()));");
                var tenDaysAgo = (DateTime)db.Scalar("SELECT created_utc FROM dbo.copilot_interactions WHERE id = 4");
                AsUser(db, "u_service", connection => Execute(connection, $@"
DECLARE @bodies conversation_content.interaction_body_list;
INSERT @bodies (interaction_id, graph_created_utc, content_format, char_count, body)
VALUES (4, {Literal(tenDaysAgo)}, 1, 22, COMPRESS(N'Contoso ten-day prompt'));
DECLARE @captured int;
EXEC conversation_content.capture_interaction_bodies @bodies = @bodies, @captured = @captured OUTPUT;
IF @captured <> 1 THROW 50000, N'expected the ten-day-old prompt to be captured', 1;"));

                Func<DateTime, DateTime, Task<ConversationCoverageModel>> coverage = async (from, to) => ConversationContentCoverage.Evaluate(
                    await ConversationContentStore.GetStatusAsync(db.ConnectionString, from, to), from, to, DateTime.UtcNow);
                var now = DateTime.UtcNow;
                var kept = await coverage(now.AddDays(-11), now.AddDays(-9));
                Assert.AreEqual(ConversationCoverageStates.Covered, kept.Text, "Precondition: the period was read with capture on, and kept.");
                Assert.AreEqual(ConversationResultStates.NoActivity, ConversationContentCoverage.ResultState(0, kept),
                    "Precondition: a covered period with no rows reads as no activity.");

                const string expire = @"DECLARE @more bit = 1;
WHILE @more = 1 EXEC conversation_content.expire_content @retention_days = {0}, @more_remaining = @more OUTPUT;";
                const string state = "EXEC conversation_content.record_capture_state @full_capture_enabled = 1, @summaries_enabled = 1, " +
                    "@retention_days = {0}, @summary_model_deployment = N'contoso-summary', @audit_retention_days = 365;";
                AsUser(db, "u_service", connection => Execute(connection, string.Format(state, 3)));
                AsUser(db, "u_service", connection => Execute(connection, string.Format(expire, 3)));
                AsUser(db, "u_service", connection => Execute(connection, string.Format(state, 30)));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies WHERE interaction_id = 4"),
                    "Precondition: the three-day retention period expired it.");
                var bound = (DateTime)db.Scalar("SELECT content_lost_before_utc FROM conversation_content.capture_state");
                Assert.IsTrue(bound > DateTime.UtcNow.AddDays(-3).AddMinutes(-5) && bound < DateTime.UtcNow.AddDays(-3).AddMinutes(5), bound.ToString("O"));

                var expired = await coverage(now.AddDays(-11), now.AddDays(-9));
                Assert.AreEqual(ConversationCoverageStates.NotCovered, expired.Text,
                    "Lengthening the retention period again does not bring back what expiry deleted.");
                CollectionAssert.Contains(expired.Reasons, ConversationCoverageReasons.Expired);
                Assert.AreEqual(ConversationResultStates.Unavailable, ConversationContentCoverage.ResultState(0, expired));
                var across = await coverage(bound.AddHours(-1), bound.AddHours(1));
                Assert.AreEqual(ConversationCoverageStates.Partial, across.Text, "Nothing earlier than the bound is covered.");
                CollectionAssert.Contains(across.Reasons, ConversationCoverageReasons.Expired);
                Assert.AreEqual(ConversationResultStates.Unavailable, ConversationContentCoverage.ResultState(0, across));
                Assert.AreEqual(ConversationCoverageStates.Covered, (await coverage(bound.AddMinutes(1), bound.AddHours(1))).Text,
                    "After the bound, what was read and kept is still covered.");

                AsUser(db, "u_service", connection => Execute(connection, string.Format(expire, 0)));
                var cleared = (DateTime)db.Scalar("SELECT content_lost_before_utc FROM conversation_content.capture_state");
                Assert.IsTrue(cleared > DateTime.UtcNow.AddMinutes(-5), "Deleting all content moves the bound to the present.");
                var afterClearing = await coverage(DateTime.UtcNow.AddDays(-2), DateTime.UtcNow.AddDays(-1));
                Assert.AreEqual(ConversationCoverageStates.NotCovered, afterClearing.Text);
                CollectionAssert.Contains(afterClearing.Reasons, ConversationCoverageReasons.Expired);
                Assert.AreEqual(ConversationResultStates.Unavailable, ConversationContentCoverage.ResultState(0, afterClearing));

                AsUser(db, "u_service", connection => Execute(connection, string.Format(expire, 30)));
                Assert.AreEqual(cleared, (DateTime)db.Scalar("SELECT content_lost_before_utc FROM conversation_content.capture_state"),
                    "The bound never moves back.");
            }
        }

        private const string ClearAll = @"DECLARE @more bit = 1;
WHILE @more = 1 EXEC conversation_content.expire_content @retention_days = 0, @more_remaining = @more OUTPUT;";

        /// <summary>
        /// The portal reads the status, then the content. Expiry can delete content between the two: all of it, or what a
        /// retention period cut from 30 days to 3 no longer keeps. The status said the period was covered, and the read
        /// then found nothing because expiry had deleted it, so the search must say the content is unavailable, never that
        /// nothing happened, for one person and for everyone (R4-1).
        /// </summary>
        [TestMethod]
        public async Task ASearchThatExpiryOvertakesIsUnavailable_NeverNoActivity()
        {
            const string shrink = "EXEC conversation_content.record_capture_state @full_capture_enabled = 1, @summaries_enabled = 1, " +
                "@retention_days = 3, @summary_model_deployment = N'contoso-summary', @audit_retention_days = 365;\r\n" + @"DECLARE @more bit = 1;
WHILE @more = 1 EXEC conversation_content.expire_content @retention_days = 3, @more_remaining = @more OUTPUT;";
            foreach (var (expiry, sql) in new[] { ("all content deleted", ClearAll), ("retention cut to three days", shrink) })
            foreach (var person in new[] { "alex@contoso.com", null })
            using (var db = DatabaseWithATenDayOldPromptReadForEveryone())
            {
                var scope = expiry + (person == null ? ", everyone" : ", one person");
                var body = new
                {
                    reason = "investigation",
                    from = DateTime.UtcNow.AddDays(-11).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    to = DateTime.UtcNow.AddDays(-9).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    userPrincipalName = person,
                };

                var undisturbed = await Search(db, body, beforeRead: null);
                Assert.AreEqual(ConversationResultStates.Content, (string)undisturbed["resultState"], scope + ": precondition, the ten-day-old prompt is found.");
                Assert.AreEqual(ConversationCoverageStates.Covered, (string)undisturbed["coverage"]["text"], scope + ": precondition, the period was read with capture on.");

                var overtaken = await Search(db, body, beforeRead: () => AsUser(db, "u_service", connection => Execute(connection, sql)));
                Assert.AreEqual(0, ((JArray)overtaken["messages"]).Count, scope + ": precondition, expiry deleted it before the read.");
                Assert.AreEqual(ConversationResultStates.Unavailable, (string)overtaken["resultState"], scope);
                Assert.AreNotEqual(ConversationCoverageStates.Covered, (string)overtaken["coverage"]["text"], scope);
                CollectionAssert.Contains(overtaken["coverage"]["reasons"].Select(r => (string)r).ToList(), ConversationCoverageReasons.Expired, scope);
            }
        }

        /// <summary>
        /// The read reports the content floor in force once its rows were read: the retention cutoff while nothing was
        /// deleted early, and the content-loss bound, the point before which content may already have been deleted, once
        /// that is later (R4-1).
        /// </summary>
        [TestMethod]
        public void AReadReportsTheContentFloorInForceOnceItsRowsWereRead()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                var (before, floor, after) = ReadFloor(db);
                Assert.IsTrue(floor >= before.AddDays(-30), $"{floor:O} is earlier than the 30-day cutoff when the read started, {before.AddDays(-30):O}.");
                Assert.IsTrue(floor <= after.AddDays(-30).AddMilliseconds(3),
                    $"{floor:O} is later than the 30-day cutoff when the read ended, {after.AddDays(-30):O}, by more than rounding up to a datetime.");

                AsUser(db, "u_service", connection => Execute(connection, ClearAll));
                var lost = (DateTime)db.Scalar("SELECT content_lost_before_utc FROM conversation_content.capture_state");
                Assert.IsTrue(lost > before, "Precondition: deleting all content moved the bound to the present.");
                Assert.AreEqual(lost, ReadFloor(db).Floor, "Nothing earlier than what expiry deleted is reported as retained.");
            }
        }

        /// <summary>Reads everyone's last day as a reader; returns the floor it reports and the server's clock either side.</summary>
        private static (DateTime Before, DateTime Floor, DateTime After) ReadFloor(ScratchDatabase db) => AsUser(db, "u_reader", connection =>
        {
            using (var command = new SqlCommand(Window + @"DECLARE @before datetime2(7) = SYSUTCDATETIME(), @floor datetime2(7);
EXEC conversation_content.read_conversations @reason_code = 1, @from_utc = @from, @to_utc = @to, @retained_from_utc = @floor OUTPUT;
SELECT @before AS before_utc, @floor AS floor_utc, SYSUTCDATETIME() AS after_utc;", connection))
            using (var reader = command.ExecuteReader())
            {
                do
                {
                    if (reader.FieldCount == 3 && reader.GetName(1) == "floor_utc")
                    {
                        Assert.IsTrue(reader.Read());
                        Assert.IsFalse(reader.IsDBNull(1), "The read always reports its floor.");
                        return (reader.GetDateTime(0), reader.GetDateTime(1), reader.GetDateTime(2));
                    }
                } while (reader.NextResult());
            }
            Assert.Fail("The batch ends with the floor the read reported.");
            return default((DateTime, DateTime, DateTime));
        });

        /// <summary>
        /// <see cref="UpgradedDatabaseWithContent"/>, read for twenty days with both switches on, by a complete pass for
        /// everyone and by the person's own read record, with a prompt of theirs from ten days ago stored (interaction 4).
        /// </summary>
        private static ScratchDatabase DatabaseWithATenDayOldPromptReadForEveryone()
        {
            var db = UpgradedDatabaseWithContent();
            try
            {
                db.Execute(@"UPDATE conversation_content.capture_state SET full_capture_since_utc = DATEADD(DAY, -20, SYSUTCDATETIME()),
    summaries_since_utc = DATEADD(DAY, -20, SYSUTCDATETIME()), covered_from_utc = DATEADD(DAY, -20, SYSUTCDATETIME()),
    last_cycle_utc = DATEADD(MINUTE, -1, SYSUTCDATETIME());
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc)
VALUES (N'g4', 1, 1, N'r4', 1, DATEADD(DAY, -10, GETUTCDATE()));");
                var tenDaysAgo = (DateTime)db.Scalar("SELECT created_utc FROM dbo.copilot_interactions WHERE id = 4");
                AsUser(db, "u_service", connection => Execute(connection, $@"
DECLARE @bodies conversation_content.interaction_body_list;
INSERT @bodies (interaction_id, graph_created_utc, content_format, char_count, body)
VALUES (4, {Literal(tenDaysAgo)}, 1, 22, COMPRESS(N'Contoso ten-day prompt'));
DECLARE @captured int;
EXEC conversation_content.capture_interaction_bodies @bodies = @bodies, @captured = @captured OUTPUT;
IF @captured <> 1 THROW 50000, N'expected the ten-day-old prompt to be captured', 1;"));
                Assert.AreEqual(1, RecordReads(db, 1, 1, Read(1, DateTime.UtcNow.AddDays(-20), DateTime.UtcNow.AddMinutes(-1))));
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        /// <summary>One search through the portal's API, as a viewer who may choose a person, over the real store.</summary>
        private static async Task<JObject> Search(ScratchDatabase db, object body, Action beforeRead)
        {
            db.Execute(SimplifyConversationReads.ReadConversations_Sql);
            var source = new RacingSource(new SqlConversationContentSource(db.ConnectionString), beforeRead);
            using (var host = new PortalTestHost(new[] { typeof(ConversationContentAPIController) },
                ConversationContentApiTests.Viewer(PortalRoles.ConversationContent, PortalRoles.SeePii), PortalAccessPolicy.Enforcing,
                _ => new ConversationContentAPIController(() => source, () => DateTime.UtcNow)))
            {
                var response = await host.Client.PostAsync("api/ConversationContent/read",
                    new StringContent(JObject.FromObject(body).ToString(), Encoding.UTF8, "application/json"));
                var text = await response.Content.ReadAsStringAsync();
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
                Assert.AreEqual(1, source.Reads, "One content read per search.");
                return JObject.Parse(text);
            }
        }

        /// <summary>The real store, with something run just before the content read: after the controller read the status.</summary>
        private sealed class RacingSource : IConversationContentSource
        {
            public Task<IReadOnlyList<string>> AppsAsync(CancellationToken cancellationToken) =>
                _store.AppsAsync(cancellationToken);

            private readonly IConversationContentSource _store;
            private readonly Action _beforeRead;

            internal RacingSource(IConversationContentSource store, Action beforeRead)
            {
                _store = store;
                _beforeRead = beforeRead;
            }

            internal int Reads { get; private set; }

            public Task<ConversationContentStatus> GetStatusAsync(DateTime? fromUtc, DateTime? toUtc, int? userId, CancellationToken cancellationToken) =>
                _store.GetStatusAsync(fromUtc, toUtc, userId, cancellationToken);

            public Task<ConversationReadResult> ReadAsync(ConversationReadRequest request, CancellationToken cancellationToken)
            {
                Reads++;
                _beforeRead?.Invoke();
                return _store.ReadAsync(request, cancellationToken);
            }

            public Task<ConversationThreadListResult> ListThreadsAsync(ConversationThreadListRequest request, CancellationToken cancellationToken)
            {
                Reads++;
                _beforeRead?.Invoke();
                return _store.ListThreadsAsync(request, cancellationToken);
            }

            public Task<ConversationThreadReadResult> ReadThreadAsync(ConversationThreadReadRequest request, CancellationToken cancellationToken)
            {
                Reads++;
                _beforeRead?.Invoke();
                return _store.ReadThreadAsync(request, cancellationToken);
            }

            public Task<int?> FindUserIdAsync(string userPrincipalName, CancellationToken cancellationToken) =>
                _store.FindUserIdAsync(userPrincipalName, cancellationToken);

            public Task<IReadOnlyDictionary<int, string>> UserPrincipalNamesAsync(IReadOnlyCollection<int> userIds, CancellationToken cancellationToken) =>
                _store.UserPrincipalNamesAsync(userIds, cancellationToken);
        }

        /// <summary>Calls find_uncaptured as <paramref name="user"/> for every interaction, each with its own creation time
        /// as Graph's, and returns "id:missing_body:missing_summary" for each row it returns.</summary>
        private static List<string> Uncaptured(ScratchDatabase db, string user = "u_service")
        {
            var rows = new List<string>();
            using (var connection = new SqlConnection(db.ConnectionString))
            using (var command = new SqlCommand("SELECT id, created_utc FROM dbo.copilot_interactions ORDER BY id;", connection))
            {
                connection.Open();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read()) rows.Add($"({reader.GetInt32(0)}, {Literal(reader.GetDateTime(1))})");
                }
            }
            return AsUser(db, user, connection =>
            {
                var found = new List<string>();
                using (var command = new SqlCommand("DECLARE @ids conversation_content.interaction_id_list; " +
                    "INSERT @ids (interaction_id, graph_created_utc) VALUES " + string.Join(", ", rows) + "; " +
                    "EXEC conversation_content.find_uncaptured @ids = @ids;", connection))
                using (var reader = command.ExecuteReader())
                {
                    CollectionAssert.AreEqual(new[] { "interaction_id", "missing_body", "missing_summary" },
                        Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray(), "Ids and flags, never content.");
                    while (reader.Read())
                    {
                        found.Add($"{reader.GetInt32(0)}:{(reader.GetBoolean(1) ? 1 : 0)}:{(reader.GetBoolean(2) ? 1 : 0)}");
                    }
                }
                return found;
            });
        }

        /// <summary>
        /// The importer asks which of the messages it read again, and dropped as already saved, still lack content they
        /// should have: content of a kind that is switched on, neither stored nor recorded as a gap, for a message created
        /// since that kind was switched on, inside the retention period and not before the content-loss bound, the point
        /// before which content may already have been deleted.
        /// </summary>
        [TestMethod]
        public async Task FindUncapturedReturnsOnlyEligibleMessagesThatLackContentAndHaveNoGap()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                db.Execute(@"INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc)
VALUES (N'g4', 1, 1, N'r4', 1, DATEADD(SECOND, -60, GETUTCDATE())), (N'g5', 1, 1, N'r4', 2, DATEADD(SECOND, -50, GETUTCDATE())),
       (N'g6', 1, 1, N'r6', 2, DATEADD(SECOND, -40, GETUTCDATE())), (N'g7', 1, 1, N'r7', 1, DATEADD(DAY, -40, GETUTCDATE())),
       (N'g8', 1, 1, N'r8', 1, DATEADD(SECOND, -30, GETUTCDATE())), (N'g9', 1, 1, N'r8', 2, DATEADD(SECOND, -20, GETUTCDATE()));
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT id, created_utc, 2, 1, 16, COMPRESS(N'Contoso response') FROM dbo.copilot_interactions WHERE id IN (6, 9);
INSERT conversation_content.capture_gaps (content_kind, reason, items, oldest_created_utc, newest_created_utc)
SELECT CASE id WHEN 8 THEN 1 ELSE 2 END, 1, 1, created_utc, created_utc FROM dbo.copilot_interactions WHERE id IN (8, 9);");

                CollectionAssert.AreEqual(new[] { "4:1:0", "5:1:1", "6:0:1" }, Uncaptured(db),
                    "1 and 7 were created before the epoch, 2 and 3 are kept, and 8 and 9 have gaps of the missing kind.");

                db.Execute("UPDATE conversation_content.capture_state SET full_capture_since_utc = DATEADD(DAY, -60, SYSUTCDATETIME()), " +
                    "summaries_since_utc = DATEADD(DAY, -60, SYSUTCDATETIME());");
                CollectionAssert.AreEqual(new[] { "1:1:0", "4:1:0", "5:1:1", "6:0:1" }, Uncaptured(db),
                    "7 is past the retention period.");

                var viaStore = await ConversationContentStore.FindUncapturedAsync(db.ConnectionString, new[]
                {
                    new InteractionProbeRow { InteractionId = 5, CreatedUtc = DateTime.UtcNow.AddSeconds(-50) },
                    new InteractionProbeRow { InteractionId = 3, CreatedUtc = DateTime.UtcNow.AddMinutes(-2) },
                });
                Assert.AreEqual("5:True:True", string.Join(",", viaStore.Select(u => $"{u.InteractionId}:{u.MissingBody}:{u.MissingSummary}")));

                AsUser(db, "u_service", connection => Execute(connection,
                    "EXEC conversation_content.record_capture_state @full_capture_enabled = 1, @summaries_enabled = 0, @retention_days = 30;"));
                CollectionAssert.AreEqual(new[] { "1:1:0", "4:1:0", "5:1:0" }, Uncaptured(db), "Summaries are off.");

                db.Execute("UPDATE conversation_content.capture_state SET content_lost_before_utc = SYSUTCDATETIME();");
                CollectionAssert.AreEqual(new string[0], Uncaptured(db), "Nothing before the content-loss bound is asked for.");

                var refused = Refused(db, "u_writer",
                    "DECLARE @i conversation_content.interaction_id_list; EXEC conversation_content.find_uncaptured @ids = @i;");
                Assert.AreEqual(51105, refused.Number, refused.Message);

                db.Execute("REVOKE EXECUTE ON OBJECT::conversation_content.find_uncaptured FROM conversation_content_service; " +
                    "REVOKE EXECUTE ON TYPE::conversation_content.interaction_id_list FROM conversation_content_service;");
                var broken = Assert.ThrowsException<SqlException>(() => db.Execute("EXEC conversation_content.validate_install;"));
                Assert.AreEqual(51190, broken.Number, broken.Message);
                StringAssert.Contains(broken.Message, "EXECUTE on conversation_content.find_uncaptured to conversation_content_service");
                db.Execute("GRANT EXECUTE ON OBJECT::conversation_content.find_uncaptured TO conversation_content_service;");
                var type = Assert.ThrowsException<SqlException>(() => db.Execute("EXEC conversation_content.validate_install;"));
                StringAssert.Contains(type.Message, "EXECUTE on conversation_content.interaction_id_list to conversation_content_service");
                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                db.Execute("EXEC conversation_content.validate_install;");
            }
        }

        /// <summary>Calls find_uncaptured as the service for the interactions that match <paramref name="where"/>, each with
        /// its own creation time as Graph's. Returns "id:missing_body:missing_summary" for each row it returns, and the
        /// logical reads it made on capture_gaps, from STATISTICS IO.</summary>
        private static (List<string> Rows, int GapReads) UncapturedWithGapReads(ScratchDatabase db, string where)
        {
            var values = new List<string>();
            using (var connection = new SqlConnection(db.ConnectionString))
            using (var command = new SqlCommand($"SELECT id, created_utc FROM dbo.copilot_interactions WHERE {where} ORDER BY id;", connection))
            {
                connection.Open();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read()) values.Add($"({reader.GetInt32(0)}, {Literal(reader.GetDateTime(1))})");
                }
            }
            return AsUser(db, "u_service", connection =>
            {
                var messages = new List<string>();
                connection.InfoMessage += (sender, e) => messages.Add(e.Message);
                var found = new List<string>();
                using (var command = new SqlCommand("DECLARE @ids conversation_content.interaction_id_list; " +
                    "INSERT @ids (interaction_id, graph_created_utc) VALUES " + string.Join(", ", values) + "; " +
                    "SET STATISTICS IO ON; EXEC conversation_content.find_uncaptured @ids = @ids; SET STATISTICS IO OFF;", connection))
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        found.Add($"{reader.GetInt32(0)}:{(reader.GetBoolean(1) ? 1 : 0)}:{(reader.GetBoolean(2) ? 1 : 0)}");
                    }
                    // The messages that follow the result set are raised only while the reader moves on; closing it drops them.
                    while (reader.NextResult()) { }
                }
                Assert.IsTrue(messages.Any(m => m.Contains("Table 'copilot_interactions'")),
                    "STATISTICS IO reported no reads at all, so the reads of capture_gaps cannot be counted: " + string.Join(" | ", messages));
                var gapReads = messages
                    .SelectMany(m => Regex.Matches(m, @"Table 'capture_gaps'\. Scan count \d+, logical reads (\d+)").Cast<Match>())
                    .Sum(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
                return (found, gapReads);
            });
        }

        /// <summary>
        /// Held content is the steady state, so checking it must not cost more as the gap history grows: a probe of
        /// messages whose content is all held reads no page of capture_gaps, however many gaps there are. Messages that
        /// lack content are matched to the gaps in one pass per kind, never with one scan per message. A message is covered
        /// by any gap of its kind that starts at or before it and ends at or after it, including a gap that starts before a
        /// shorter, later one.
        /// </summary>
        [TestMethod]
        public void FindUncapturedReadsNoGapsWhenContentIsHeldAndNeverScansThemPerMessage()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                db.Execute(@"INSERT conversation_content.capture_gaps (content_kind, reason, items, oldest_created_utc, newest_created_utc)
SELECT CAST(1 + n % 2 AS tinyint), 1, 1, DATEADD(SECOND, -n * 500, GETUTCDATE()), DATEADD(SECOND, -n * 500 + 2, GETUTCDATE())
FROM (SELECT TOP (5000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) + 10 AS n
      FROM sys.all_columns a CROSS JOIN sys.all_columns b) x;");
                Assert.AreEqual(5000, Count(db, "SELECT COUNT(*) FROM conversation_content.capture_gaps"));

                var held = UncapturedWithGapReads(db, "id IN (1, 2, 3)");
                CollectionAssert.AreEqual(new string[0], held.Rows, "1 was created before the epoch; 2 and 3 are held.");
                Assert.AreEqual(0, held.GapReads, "With the content of every message held, no gap is read.");

                db.Execute(@"INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc)
SELECT CONCAT(N'm', n), 1, 1, CONCAT(N'q', n), 1, DATEADD(MILLISECOND, -n * 200, GETUTCDATE())
FROM (SELECT TOP (200) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS n FROM sys.all_columns) x;");
                var missing = UncapturedWithGapReads(db, "graph_interaction_id LIKE N'm%'");
                Assert.AreEqual(200, missing.Rows.Count, "None of the 200 prompts has a body or a gap.");
                Assert.IsTrue(missing.Rows.All(r => r.EndsWith(":1:0", StringComparison.Ordinal)), string.Join(", ", missing.Rows));
                Assert.IsTrue(missing.GapReads < 100,
                    $"At most one pass per kind, never one scan per message: {missing.GapReads} reads for 200 messages.");

                db.Execute(@"INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc) VALUES
    (N'c1', 1, 1, N'c1', 1, DATEADD(SECOND, -50, GETUTCDATE())), (N'c2', 1, 1, N'c2', 1, DATEADD(SECOND, -40, GETUTCDATE())),
    (N'c3', 1, 1, N'c3', 1, DATEADD(SECOND, -30, GETUTCDATE())), (N'c4', 1, 1, N'c4', 1, DATEADD(SECOND, -20, GETUTCDATE())),
    (N'c5', 1, 1, N'c5', 1, DATEADD(SECOND, -10, GETUTCDATE()));
DECLARE @c1 datetime = (SELECT created_utc FROM dbo.copilot_interactions WHERE graph_interaction_id = N'c1'),
    @c2 datetime = (SELECT created_utc FROM dbo.copilot_interactions WHERE graph_interaction_id = N'c2'),
    @c3 datetime = (SELECT created_utc FROM dbo.copilot_interactions WHERE graph_interaction_id = N'c3'),
    @c4 datetime = (SELECT created_utc FROM dbo.copilot_interactions WHERE graph_interaction_id = N'c4'),
    @c5 datetime = (SELECT created_utc FROM dbo.copilot_interactions WHERE graph_interaction_id = N'c5');
INSERT conversation_content.capture_gaps (content_kind, reason, items, oldest_created_utc, newest_created_utc) VALUES
    (1, 1, 2, DATEADD(SECOND, -5, @c1), DATEADD(SECOND, 5, @c2)),
    (1, 1, 1, DATEADD(SECOND, 5, @c1), DATEADD(SECOND, 6, @c1)),
    (1, 1, 1, DATEADD(SECOND, -3, @c3), @c3),
    (1, 1, 1, @c4, DATEADD(SECOND, 1, @c4)),
    (2, 1, 1, DATEADD(SECOND, -5, @c5), DATEADD(SECOND, 5, @c5));");
                var c5 = Count(db, "SELECT id FROM dbo.copilot_interactions WHERE graph_interaction_id = N'c5'");
                CollectionAssert.AreEqual(new[] { $"{c5}:1:0" }, UncapturedWithGapReads(db, "graph_interaction_id LIKE N'c%'").Rows,
                    "c1 and c2 are inside the first gap, although the second starts later and ends before c2; c3 is the end of " +
                    "a gap and c4 the start of one; c5 has a gap only of the other kind.");
            }
        }

        [TestMethod]
        public void ATableOfTheWrongShapeFailsValidationAndIsNotStamped()
        {
            using (var db = NewDatabase())
            {
                db.Execute("EXEC ('CREATE SCHEMA conversation_content');");
                db.Execute(@"CREATE TABLE conversation_content.interaction_bodies (
    interaction_id int NOT NULL PRIMARY KEY, created_utc datetime NOT NULL, kind tinyint NOT NULL, content_format tinyint NOT NULL,
    char_count bigint NOT NULL, body varbinary(max) NOT NULL, captured_utc datetime2(0) NOT NULL DEFAULT (SYSUTCDATETIME()));");

                var errors = RunLikeSqlcmd(db, Script());

                Assert.IsTrue(errors.Any(e => e.Contains("conversation_content.interaction_bodies.char_count is missing or has the wrong type")),
                    string.Join(Environment.NewLine, errors));
                Assert.IsTrue(errors.Last().Contains("NOT stamped"), errors.Last());
                Assert.AreEqual(0, StampCount(db));
            }
        }
    }
}
