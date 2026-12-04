using Common.Entities.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;

namespace Tests.UnitTests
{
    /// <summary>
    /// The manual upgrade script for <see cref="AddCopilotConversationContent"/>, and the access rules it puts on conversation
    /// content: report readers (db_datareader) and the importer identity cannot read the content tables, members of
    /// conversation_content_reader read only through the audited procedure, and deleting an interaction still deletes its
    /// content. Principals are users without login, impersonated with EXECUTE AS USER.
    /// </summary>
    [TestClass]
    public class ConversationContentMigrationScriptTests
    {
        private const string MigrationId = "202612041500001_AddCopilotConversationContent";
        private const string PredecessorId = "202610230900001_AddCopilotCostPreview";
        private const string PredecessorModel = "0x1F8B0800AABBCCDD";

        private const string ReadAsReader = @"
DECLARE @from datetime = DATEADD(DAY, -1, GETUTCDATE()), @to datetime = DATEADD(HOUR, 1, GETUTCDATE());
EXEC conversation_content.read_conversations @purpose = N'Contoso test investigation', @from_utc = @from, @to_utc = @to;";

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
        /// The tables the migration refers to, in the columns it uses, plus the predecessor stamp when asked for. The
        /// importer's own identity is created as the installer creates it: reader, writer, DDL admin and EXECUTE.
        /// </summary>
        private static ScratchDatabase NewDatabase(bool stampPredecessor = true)
        {
            var db = ScratchDatabase.Create("conversationcontent");
            try
            {
                CreateMinimalSchema(db, stampPredecessor);
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        private static void CreateMinimalSchema(ScratchDatabase db, bool stampPredecessor)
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
CREATE TABLE dbo.copilot_chats (id int IDENTITY PRIMARY KEY, agent_id int NULL, thread_id nvarchar(450) NULL,
    user_id int NULL, time_stamp datetime NULL);
INSERT dbo.users (user_name) VALUES (N'alex@contoso.com');
INSERT dbo.copilot_interaction_types (name) VALUES (N'userPrompt'), (N'aiResponse');
INSERT dbo.copilot_interaction_sessions (session_ref, user_id) VALUES (N'contoso-thread', 1);
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, created_utc) VALUES
    (N'g1', 1, 1, N'r1', 1, DATEADD(MINUTE, -10, GETUTCDATE())),
    (N'g2', 1, 1, N'r1', 2, DATEADD(MINUTE, -10, GETUTCDATE()));
CREATE USER u_runtime WITHOUT LOGIN;
ALTER ROLE db_datareader ADD MEMBER u_runtime;
ALTER ROLE db_datawriter ADD MEMBER u_runtime;
ALTER ROLE db_ddladmin ADD MEMBER u_runtime;
GRANT EXECUTE TO u_runtime;
CREATE USER u_datareader WITHOUT LOGIN;
ALTER ROLE db_datareader ADD MEMBER u_datareader;");
            if (stampPredecessor)
            {
                db.Execute("INSERT INTO dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion) VALUES ("
                    + $"N'{PredecessorId}', N'Common.Entities.Migrations.Configuration', {PredecessorModel}, N'6.5.2');");
            }
        }

        /// <summary>Applies the script, adds a member of conversation_content_reader, and captures both bodies as the importer.</summary>
        private static ScratchDatabase UpgradedDatabaseWithContent()
        {
            var db = NewDatabase();
            try
            {
                db.ExecuteScript(Script(), quotedIdentifierOn: false);
                db.Execute("CREATE USER u_reader WITHOUT LOGIN; ALTER ROLE conversation_content_reader ADD MEMBER u_reader;");
                AsUser(db, "u_runtime", connection => Execute(connection, @"
EXEC conversation_content.record_capture_state @full_capture_enabled = 1, @summaries_enabled = 0, @retention_days = 30;
DECLARE @bodies conversation_content.interaction_body_list;
INSERT @bodies (interaction_id, content_format, char_count, body) VALUES
    (1, 1, 24, COMPRESS(N'Contoso synthetic prompt')), (2, 1, 26, COMPRESS(N'Contoso synthetic response'));
DECLARE @captured int;
EXEC conversation_content.capture_interaction_bodies @bodies = @bodies, @captured = @captured OUTPUT;
IF @captured <> 2 THROW 50000, N'expected both bodies to be captured', 1;"));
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

        private static int Execute(SqlConnection connection, string sql)
        {
            using (var command = new SqlCommand(sql, connection))
            {
                return command.ExecuteNonQuery();
            }
        }

        private static int Count(ScratchDatabase db, string sql) => Convert.ToInt32(db.Scalar(sql));

        private static int StampCount(ScratchDatabase db) =>
            Count(db, $"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{MigrationId}'");

        private static int DeniesToPublic(ScratchDatabase db) => Count(db,
            "SELECT COUNT(*) FROM sys.database_permissions WHERE class = 3 AND major_id = SCHEMA_ID(N'conversation_content') " +
            "AND grantee_principal_id = 0 AND state = 'D' AND permission_name IN (N'SELECT', N'INSERT', N'UPDATE', N'DELETE')");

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
                Assert.AreEqual(4, Count(db, "SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID(N'conversation_content')"));
                Assert.AreEqual(7, Count(db, "SELECT COUNT(*) FROM sys.procedures WHERE schema_id = SCHEMA_ID(N'conversation_content')"));
                Assert.AreEqual(2, Count(db, "SELECT COUNT(*) FROM sys.database_principals WHERE type = N'R' " +
                    "AND name IN (N'conversation_content_reader', N'conversation_content_auditor')"));
                Assert.AreEqual(1, StampCount(db));
                Assert.AreEqual("yes", db.Scalar(
                    $"SELECT CASE WHEN (SELECT Model FROM dbo.__MigrationHistory WHERE MigrationId = N'{MigrationId}') = " +
                    $"(SELECT Model FROM dbo.__MigrationHistory WHERE MigrationId = N'{PredecessorId}') THEN 'yes' ELSE 'no' END"));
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

        [TestMethod]
        public void ReportReadersAndTheImporterIdentityCannotReadContentDirectly()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                foreach (var user in new[] { "u_datareader", "u_runtime", "u_reader" })
                {
                    foreach (var table in new[] { "interaction_bodies", "response_summaries", "read_audit", "capture_state" })
                    {
                        var error = Assert.ThrowsException<SqlException>(() => AsUser(db, user, connection =>
                            Execute(connection, $"SELECT COUNT(*) FROM conversation_content.{table};")), $"{user} read {table}");
                        Assert.AreEqual(229, error.Number, $"{user} on {table}: {error.Message}");
                    }
                }

                var procedure = Assert.ThrowsException<SqlException>(() => AsUser(db, "u_datareader", connection =>
                    Execute(connection, ReadAsReader)));
                Assert.AreEqual(229, procedure.Number, "db_datareader must not be able to run read_conversations: " + procedure.Message);
            }
        }

        [TestMethod]
        public void AReaderReadsThroughTheProcedureAndTheReadIsAuditedWithoutItsText()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                var bodies = AsUser(db, "u_reader", connection =>
                {
                    var text = new List<string>();
                    using (var command = new SqlCommand(ReadAsReader, connection))
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read()) text.Add(reader["body_text"] as string);
                    }
                    return text;
                });

                CollectionAssert.AreEqual(new[] { "Contoso synthetic prompt", "Contoso synthetic response" }, bodies);
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit WHERE database_user = N'u_reader' " +
                    "AND access_path = 1 AND purpose = N'Contoso test investigation' AND rows_returned = 2 " +
                    "AND content_items_returned = 2 AND completed_utc IS NOT NULL"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit " +
                    "WHERE CONCAT(purpose, original_login, database_user, client_app, client_host) LIKE N'%synthetic%'"),
                    "The access audit must never hold message text.");
            }
        }

        [TestMethod]
        public void AReadInsideATransactionIsRefusedSoItsAuditCannotBeRolledBack()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                var error = Assert.ThrowsException<SqlException>(() => AsUser(db, "u_reader", connection =>
                    Execute(connection, "BEGIN TRANSACTION;" + ReadAsReader)));

                Assert.AreEqual(51110, error.Number, error.Message);
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));
            }
        }

        [TestMethod]
        public void DeletingAnInteractionDeletesItsContentForAnIdentityDeniedTheContentTables()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                AsUser(db, "u_runtime", connection => Execute(connection, "DELETE dbo.copilot_interactions WHERE id = 1;"));

                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies WHERE interaction_id = 1"));
            }
        }

        [TestMethod]
        public void DeletingContentAtOnceKeepsTheAccessAuditWhichExpiresOnlyAfterItsOwnPeriod()
        {
            using (var db = UpgradedDatabaseWithContent())
            {
                AsUser(db, "u_reader", connection => Execute(connection, ReadAsReader));
                db.Execute(@"INSERT conversation_content.read_audit (read_utc, access_path, original_login, database_user, purpose,
    scope_from_utc, scope_to_utc, kinds, max_rows)
VALUES (DATEADD(DAY, -400, SYSUTCDATETIME()), 1, N'contoso\old', N'u_reader', N'Contoso old investigation',
    DATEADD(DAY, -401, GETUTCDATE()), DATEADD(DAY, -400, GETUTCDATE()), 7, 200);");

                // The documented immediate delete: all content, none of the audit.
                AsUser(db, "u_runtime", connection => Execute(connection,
                    "EXEC conversation_content.expire_content @retention_days = 0, @max_batches = 1000;"));
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.interaction_bodies"));
                Assert.AreEqual(2, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));

                var deleted = AsUser(db, "u_runtime", connection =>
                {
                    using (var command = new SqlCommand(@"DECLARE @a int;
EXEC conversation_content.expire_content @retention_days = 30, @audit_retention_days = 365, @audit_deleted = @a OUTPUT;
SELECT @a;", connection))
                    {
                        return Convert.ToInt32(command.ExecuteScalar());
                    }
                });
                Assert.AreEqual(1, deleted);
                Assert.AreEqual(0, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit WHERE purpose = N'Contoso old investigation'"));
                Assert.AreEqual(1, Count(db, "SELECT COUNT(*) FROM conversation_content.read_audit"));
                Assert.AreEqual(1, Count(db, "SELECT last_expired_audit_rows FROM conversation_content.capture_state"));

                var tooShort = Assert.ThrowsException<SqlException>(() => AsUser(db, "u_runtime", connection => Execute(connection,
                    "EXEC conversation_content.expire_content @retention_days = 30, @audit_retention_days = 7;")));
                Assert.AreEqual(51126, tooShort.Number, tooShort.Message);
            }
        }
    }
}
