using App.ControlPanel.Engine;
using App.ControlPanel.Engine.InstallerTasks;
using App.ControlPanel.Engine.Entities;
using App.ControlPanel.Engine.Models;
using Common.Entities;
using Common.Entities.Config;
using Common.Entities.ConversationContent;
using Common.Entities.Entities.Copilot;
using Common.Entities.Installer;
using Common.Entities.PromptCategories;
using Common.Entities.State;
using DataUtils;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Migrations;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory;
using MigrationConfiguration = Common.Entities.Migrations.Configuration;
using FilterConversationSearch = Common.Entities.Migrations.FilterConversationSearch;
using WidenCopilotInteractionIds = Common.Entities.Migrations.WidenCopilotInteractionIds;

namespace Tests.UnitTests
{
    /// <summary>
    /// 202612221200001_WidenCopilotInteractionIds (issue #964): the interaction ID goes from int to bigint on a database
    /// with data in every table that holds it, by both routes, and the product then works with IDs that neither an int nor
    /// a JavaScript number can hold.
    ///
    /// NO CUSTOMER DATA - every value is generated (Contoso, zeroed GUIDs).
    /// </summary>
    [TestClass]
    public class WidenCopilotInteractionIdsTests
    {
        private const string MigrationId = "202612221200001_WidenCopilotInteractionIds";
        private const string SentimentIndexId = "202612281700001_IndexCopilotPromptSentiment";
        private const string PredecessorId = "202612190940001_CheckpointCopilotTurnRepair";
        private const string SeveralBehindId = "202612190910001_AddTeamsChannelReplayProtection";

        /// <summary>2^53 + 1: JavaScript and SQL Server's float both read it as its neighbour.</summary>
        private const long WideId = 9007199254740993;

        private static readonly string[] Tables =
        {
            "dbo.copilot_interactions", "dbo.copilot_interaction_keywords", "dbo.copilot_prompt_classifications",
            "conversation_content.interaction_bodies", "conversation_content.response_summaries", "conversation_content.read_audit"
        };

        [TestMethod]
        public void TheInstallersUpgrade_WidensEveryId_KeepsEverythingElse_AndDownRestoresIt()
        {
            using (var db = PredecessorWithData("WidenIdsEf"))
            {
                var before = Definitions(db);
                var data = Data(db);
                var preflight = Preflight(db);
                Assert.AreEqual(1, preflight.Count);
                StringAssert.Contains(preflight[0], "Information: ");
                StringAssert.Contains(preflight[0], "dbo.copilot_interactions has 30 rows");

                Migrator(db).Update();

                Assert.AreEqual(0, Preflight(db).Count, "There is nothing left to estimate.");
                Assert.AreEqual(0, Migrator(db).GetPendingMigrations().Count());
                AssertWidened(db, before, data);

                db.Execute($@"SET IDENTITY_INSERT dbo.copilot_interactions ON;
INSERT dbo.copilot_interactions (id, graph_interaction_id, session_id, user_id, created_utc, body_char_count, body_word_count, attachment_count, link_count, mention_count, context_count)
VALUES ({WideId}, N'synthetic-wide', 1, 1, '20260102', 1, 1, 0, 0, 0, 0);
SET IDENTITY_INSERT dbo.copilot_interactions OFF;");
                AssertDownIsRefused(db);
                db.Execute($"DELETE dbo.copilot_interactions WHERE id = {WideId}; DBCC CHECKIDENT ('dbo.copilot_interactions', RESEED, {SeededIdentity}) WITH NO_INFOMSGS;");

                var keywords = Convert.ToInt64(db.Scalar("SELECT IDENT_CURRENT(N'dbo.copilot_interaction_keywords')"));
                db.Execute($"DBCC CHECKIDENT ('dbo.copilot_interaction_keywords', RESEED, {WideId}) WITH NO_INFOMSGS; INSERT dbo.keywords (name) VALUES (N'synthetic three'); INSERT dbo.copilot_interaction_keywords (interaction_id, keyword_id) VALUES (30, 3);");
                using (var context = new UpnBatchLookupTests.FixtureContext(db.ConnectionString))
                    Assert.AreEqual(WideId + 1, context.Set<CopilotInteractionKeyword>().Max(k => k.ID), "The key phrases run out of IDs before the interactions do.");
                db.Execute($"DELETE dbo.copilot_interaction_keywords WHERE id > {WideId};");
                AssertDownIsRefused(db);
                db.Execute($"DBCC CHECKIDENT ('dbo.copilot_interaction_keywords', RESEED, {keywords}) WITH NO_INFOMSGS;");

                Migrator(db).Update(PredecessorId);
                CollectionAssert.AreEqual(before, Definitions(db));
                CollectionAssert.AreEqual(data, Data(db));
            }
        }

        [TestMethod]
        public void TheManualScript_StoppedAgainAndAgain_RefusesWritesUntilARunFinishesTheUpgrade()
        {
            using (var db = PredecessorWithData("WidenIdsManual"))
            {
                var before = Definitions(db);
                var data = Data(db);

                db.Execute($"UPDATE dbo.__MigrationHistory SET MigrationId = N'x' + MigrationId WHERE MigrationId = N'{PredecessorId}';");
                StringAssert.Contains(RunManualScript(db).First(), $"NOT stamped - apply {PredecessorId} first");
                CollectionAssert.AreEqual(before, Definitions(db), "Without its predecessor the script changes nothing.");
                db.Execute($"UPDATE dbo.__MigrationHistory SET MigrationId = N'{PredecessorId}' WHERE MigrationId = N'x{PredecessorId}';");

                // Every nineteenth change to the schema fails: more than a resumed run repeats, so each run gets further than the last.
                db.Execute("CREATE SEQUENCE dbo.synthetic_changes AS int START WITH 1;");
                db.Execute(@"CREATE TRIGGER synthetic_interruption ON DATABASE FOR DDL_DATABASE_LEVEL_EVENTS AS
IF NEXT VALUE FOR dbo.synthetic_changes % 19 = 0 THROW 59999, N'synthetic interruption', 1;");
                var runs = 0;
                var refusals = 0;
                List<string> errors;
                while ((errors = RunManualScript(db)).Count > 0)
                {
                    Assert.IsTrue(++runs < 20, "Every run must get further than the one before: " + string.Join(" | ", errors));
                    StringAssert.Contains(string.Join(" | ", errors), "synthetic interruption");
                    Assert.AreEqual(0, Stamps(db), "An unfinished upgrade is never recorded as applied.");
                    if (WriteIsRefused(db)) refusals++;
                    else
                        CollectionAssert.AreEqual(KeysAndIndexes(before), KeysAndIndexes(Definitions(db)),
                            "Writes are open only while every key and index is in place.");
                }
                Assert.IsTrue(runs >= 5 && refusals >= 5, $"The interruptions must reach the middle of the upgrade: {runs} runs, {refusals} refusals.");
                db.Execute("DROP TRIGGER synthetic_interruption ON DATABASE; DROP SEQUENCE dbo.synthetic_changes;");

                AssertWidened(db, before, data);
                Assert.AreEqual(1, Stamps(db));

                Assert.AreEqual(0, RunManualScript(db).Count, "Running it again is harmless...");
                Assert.AreEqual(1, Stamps(db), "...and records nothing twice.");
                AssertWidened(db, before, data);
                CollectionAssert.AreEqual(new[] { SentimentIndexId, FilterConversationSearch.MigrationId }, Migrator(db).GetPendingMigrations().ToArray(),
                    "Only migrations after the manual widening script should remain.");
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void AContainedDbOwner_ResumesTheUpgradeWithoutDirectAccessToConversationData(bool installer)
        {
            using (var db = PredecessorWithData("WidenIdsOwner"))
            {
                if (installer) RunInstallerScripts(db);
                // Force a row rewrite even on engines where compression makes ALTER COLUMN metadata-only.
                db.Execute(@"CREATE USER contoso_installer WITHOUT LOGIN;
ALTER ROLE db_owner ADD MEMBER contoso_installer;
ALTER TABLE conversation_content.read_audit ALTER COLUMN case_reference ADD SPARSE;");
                var before = Definitions(db);
                var data = Data(db);
                const string asInstaller = "EXECUTE AS USER = 'contoso_installer';\r\n";
                const string permissions = asInstaller + @"SELECT CONCAT(HAS_PERMS_BY_NAME(NULL, 'DATABASE', 'CONTROL'),
 HAS_PERMS_BY_NAME('conversation_content.read_audit', 'OBJECT', 'SELECT'),
 HAS_PERMS_BY_NAME('conversation_content.read_audit', 'OBJECT', 'UPDATE')); REVERT;";
                Assert.AreEqual("100", db.Scalar(permissions));

                // Interrupt the upgrade at the first audit column, with the keys already down and writes guarded.
                db.Execute(@"CREATE TRIGGER synthetic_interruption ON DATABASE FOR ALTER_TABLE AS
IF EVENTDATA().value('(/EVENT_INSTANCE/TSQLCommand/CommandText)[1]', 'nvarchar(max)') LIKE N'%ALTER COLUMN%cursor_in_interaction_id%'
 THROW 59999, N'synthetic interruption', 1;");
                StringAssert.Contains(RunManualScript(db).Single(), "synthetic interruption");
                db.Execute("DROP TRIGGER synthetic_interruption ON DATABASE;");
                Assert.IsTrue(WriteIsRefused(db));
                Assert.AreEqual(0, Stamps(db));
                var checkpoint = Preflight(db).Single();
                StringAssert.Contains(checkpoint, "outcome=CheckpointFound");
                StringAssert.StartsWith(checkpoint, "Information: ", "A warning is repeated in the install summary, after this run has finished the upgrade.");
                using (var connection = new SqlConnection(Unpooled(db)))
                {
                    connection.Open();
                    using (var alter = new SqlCommand(asInstaller +
                        "ALTER TABLE conversation_content.read_audit ALTER COLUMN cursor_in_interaction_id bigint NULL;", connection))
                    {
                        var denied = Assert.ThrowsException<SqlException>(() => alter.ExecuteNonQuery());
                        Assert.AreEqual(229, denied.Number, denied.Message);
                    }
                }

                db.Execute("DENY IMPERSONATE ON USER::dbo TO contoso_installer;");
                using (var connection = new SqlConnection(Unpooled(db)))
                {
                    connection.Open();
                    using (var change = new SqlCommand(asInstaller, connection)) change.ExecuteNonQuery();
                    var estimate = InteractionIdsUpgradeEstimate.ReadAsync(connection, CancellationToken.None).GetAwaiter().GetResult();
                    StringAssert.Contains(estimate.Refusal(false), "writes may still be blocked");
                    StringAssert.Contains(estimate.RefusalForOlderInstaller(false), "writes may still be blocked");
                }
                StringAssert.Contains(RunManualScript(db, script => asInstaller + "GO\r\n" + script).Single(), "as dbo");
                Assert.AreEqual(0, LocksLeft(db));
                Assert.IsTrue(WriteIsRefused(db));
                Assert.AreEqual(0, Stamps(db));
                db.Execute("REVOKE IMPERSONATE ON USER::dbo FROM contoso_installer;");

                if (installer)
                {
                    using (var identity = new ContainedInstaller(db))
                    {
                        Assert.AreEqual(0, InitDb(db, out var output, pooling: false), string.Join("\n", output));
                        Assert.IsTrue(identity.RanWiden);
                        Assert.IsTrue(output.Any(line => line.Contains("MigrationSchema: stage=before outcome=Pending") && line.Contains("sqlUpgradeUnfinished")));
                        Assert.IsTrue(output.Any(line => line.Contains("MigrationSchema: stage=after outcome=Current pending=0")));
                        Assert.IsTrue(output.Any(line => line.Contains("changed [conversation_content].[read_audit].[cursor_in_interaction_id] to bigint")));
                    }
                }
                else
                {
                    var errors = RunManualScript(db, script => asInstaller + "GO\r\n" + script);
                    Assert.AreEqual(0, errors.Count, string.Join(" | ", errors));
                }
                Assert.AreEqual("100", db.Scalar(permissions));
                Assert.AreEqual(1, Stamps(db));
                Assert.IsFalse(WriteIsRefused(db));
                AssertWidened(db, before, data);
            }
        }

        [TestMethod]
        public void AContainedDbOwner_CanApplyAndReverseTheMigrationWithTheShippedDeny()
        {
            using (var db = PredecessorWithData("WidenIdsOwnerEf"))
            {
                db.Execute("CREATE USER contoso_installer WITHOUT LOGIN; ALTER ROLE db_owner ADD MEMBER contoso_installer;");
                var before = Definitions(db);
                var data = Data(db);
                using (var identity = new ContainedInstaller(db))
                {
                    Migrator(db, pooling: false).Update(MigrationId);
                    Assert.IsTrue(identity.RanWiden);
                    AssertWidened(db, before, data);
                    Migrator(db, pooling: false).Update(PredecessorId);
                }
                CollectionAssert.AreEqual(before, Definitions(db));
                CollectionAssert.AreEqual(data, Data(db));
            }
        }

        // EF opens its own connections. Switch only the fixture's migration sessions, before the progress
        // interceptor can execute the command, so the real installer batches run under the schema DENY.
        private sealed class ContainedInstaller : DbCommandInterceptor, IDisposable
        {
            private readonly string _catalog;
            public bool RanWiden { get; private set; }

            public ContainedInstaller(ScratchDatabase db)
            {
                _catalog = new SqlConnectionStringBuilder(db.ConnectionString).InitialCatalog;
                DbInterception.Add(this);
            }

            public override void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> interceptionContext)
            {
                if (!(command.Connection is SqlConnection connection) || connection.Database != _catalog) return;
                using (var change = new SqlCommand("IF USER_NAME() = N'dbo' EXECUTE AS USER = 'contoso_installer'; SELECT USER_NAME();",
                    connection, (SqlTransaction)command.Transaction))
                    Assert.AreEqual("contoso_installer", change.ExecuteScalar());
                if (command.CommandText.Trim() == WidenCopilotInteractionIds.Widen_Sql.Trim()) RanWiden = true;
            }

            public void Dispose() => DbInterception.Remove(this);
        }

        [TestMethod]
        public void AnUnavailableDboContext_StopsTheUpgradeBeforeCheckpointOrGuards()
        {
            using (var db = PredecessorWithData("WidenIdsDenied"))
            {
                db.Execute(@"CREATE USER contoso_installer WITHOUT LOGIN;
ALTER ROLE db_owner ADD MEMBER contoso_installer;
DENY IMPERSONATE ON USER::dbo TO contoso_installer;");
                var before = Definitions(db);
                var errors = RunManualScript(db, script => "EXECUTE AS USER = 'contoso_installer';\r\nGO\r\n" + script);
                StringAssert.Contains(errors.Single(), "as dbo");
                Assert.AreEqual(0, Stamps(db));
                Assert.AreEqual(0, LocksLeft(db));
                CollectionAssert.AreEqual(before, Definitions(db));
                Assert.IsFalse(WriteIsRefused(db));
            }
        }

        [TestMethod]
        public void WhatTheUpgradeCouldNotPutBack_StopsItBeforeItChangesAnything()
        {
            using (var db = PredecessorWithData("WidenIdsRefused"))
            {
                foreach (var (name, add, remove) in new[]
                {
                    ("FK_contoso_notes", @"CREATE TABLE dbo.contoso_notes (id int IDENTITY PRIMARY KEY, interaction_id int NOT NULL
CONSTRAINT FK_contoso_notes FOREIGN KEY REFERENCES dbo.copilot_interactions (id));", "DROP TABLE dbo.contoso_notes;"),
                    // Its columns keep their type, but the key it refers to is dropped with the others.
                    ("FK_contoso_graph", @"CREATE TABLE dbo.contoso_notes (session_id int NOT NULL, graph_id nvarchar(200) NOT NULL,
CONSTRAINT FK_contoso_graph FOREIGN KEY (session_id, graph_id) REFERENCES dbo.copilot_interactions (session_id, graph_interaction_id));", "DROP TABLE dbo.contoso_notes;"),
                    ("[cursor_in_interaction_id] is masked", "ALTER TABLE conversation_content.read_audit ALTER COLUMN cursor_in_interaction_id ADD MASKED WITH (FUNCTION = 'default()');",
                        "ALTER TABLE conversation_content.read_audit ALTER COLUMN cursor_in_interaction_id DROP MASKED;"),
                    ("disabled nonclustered index [IX_contoso_off]", "CREATE UNIQUE INDEX IX_contoso_off ON dbo.copilot_interactions (id, user_id); ALTER INDEX IX_contoso_off ON dbo.copilot_interactions DISABLE;",
                        "DROP INDEX IX_contoso_off ON dbo.copilot_interactions;")
                })
                {
                    db.Execute(add);
                    var before = Definitions(db);

                    var early = Assert.ThrowsException<UnexpectedInstallException>(() => Preflight(db), name);
                    StringAssert.Contains(early.Message, name, "The installer finds it before it stops anything.");
                    StringAssert.Contains(early.Message, "This run has not paused or stopped anything");

                    var refused = Assert.ThrowsException<SqlException>(() => Migrator(db).Update(), name);

                    Assert.AreEqual(51230, refused.Number, name);
                    StringAssert.Contains(refused.Message, name, "The message names what is in the way.");
                    Assert.AreEqual(0, LocksLeft(db), "Whoever puts it right must not have to wait for a lock that this run left behind.");

                    StringAssert.Contains(RunManualScript(db).Single(), name, "In the manual script, none of the steps after the refusal runs.");
                    Assert.AreEqual(0, Stamps(db));
                    CollectionAssert.AreEqual(before, Definitions(db));
                    Assert.IsFalse(WriteIsRefused(db), "Nothing was started, so imports carry on.");
                    db.Execute(remove);
                }

                Migrator(db).Update();
                Assert.AreEqual("bigint", IdType(db), "With those gone there is nothing left to refuse.");
            }
        }

        /// <summary>The migrations in between create what is still missing.</summary>
        [TestMethod]
        public async Task ADatabaseSeveralReleasesBehind_ChecksTheFutureContentTablesBeforeStoppingAnything()
        {
            using (var db = ScratchDatabase.Create("WidenIdsOlder"))
            {
                Migrator(db).Update("202612041400001_IndexAgentProfileLookups");
                Assert.IsNull(db.Scalar("SELECT OBJECT_ID(N'conversation_content.interaction_bodies')"));

                StringAssert.StartsWith(Preflight(db).Single(), "Information: ");
                db.Execute(@"CREATE USER contoso_installer WITHOUT LOGIN;
ALTER ROLE db_owner ADD MEMBER contoso_installer;
DENY IMPERSONATE ON USER::dbo TO contoso_installer;");
                using (var connection = new SqlConnection(Unpooled(db)))
                {
                    await connection.OpenAsync();
                    using (var change = new SqlCommand("EXECUTE AS USER = 'contoso_installer';", connection))
                        await change.ExecuteNonQueryAsync();
                    var logger = new ListLogger();
                    var installer = new SqlInstallerTasks(new SolutionInstallConfig(), null, null, logger, "Synthetic operator", null);
                    Task Unexpected() => throw new AssertFailedException("No deployment stage should run.");
                    var refusal = await Assert.ThrowsExceptionAsync<UnexpectedInstallException>(() =>
                        ConfigureAzureComponentsTasks.RunUpgradeDeploymentAsync(true, true,
                            Unexpected, Unexpected, Unexpected, Unexpected, Unexpected, Unexpected, logger,
                            preflight: async () => installer.CheckUpgradeEstimate(await InteractionIdsUpgradeEstimate.ReadAsync(connection, CancellationToken.None))));
                    StringAssert.Contains(refusal.Message, "as dbo");
                    Assert.IsNull(db.Scalar("SELECT OBJECT_ID(N'dbo.copilot_interaction_id_upgrade')"));
                }
            }
        }

        /// <summary>A database that fills up used to be noticed only after the keys had been dropped.</summary>
        [TestMethod]
        public void TooLittleSpace_OrAFailureWhileCompressing_StopsTheUpgradeWhileWritesStillWork()
        {
            using (var db = PredecessorWithData("WidenIdsSpace"))
            {
                db.Execute(@"INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, created_utc, body_char_count, body_word_count, attachment_count, link_count, mention_count, context_count)
SELECT CONCAT(N'synthetic-space-', n), 1, 1, '20260101', 1, 1, 0, 0, 0, 0 FROM (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_columns) x;
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT id, created_utc, 1, 1, 9, CRYPT_GEN_RANDOM(7000) FROM dbo.copilot_interactions WHERE graph_interaction_id LIKE N'synthetic-space-%';");
                var before = Definitions(db);
                Assert.AreEqual(1, Preflight(db).Count, "With room to grow, nothing is refused.");
                db.Execute(@"DECLARE @file sysname = (SELECT name FROM sys.database_files WHERE type = 0), @sql nvarchar(max);
DBCC SHRINKFILE (@file, 1) WITH NO_INFOMSGS;
SET @sql = CONCAT(N'ALTER DATABASE CURRENT MODIFY FILE (NAME = ', QUOTENAME(@file), N', FILEGROWTH = 1MB)');
EXEC (@sql);
SELECT @sql = CONCAT(N'ALTER DATABASE CURRENT MODIFY FILE (NAME = ', QUOTENAME(@file), N', MAXSIZE = ', size * 8 + 1024, N'KB)') FROM sys.database_files WHERE type = 0;
EXEC (@sql);");
                StringAssert.Contains(Assert.ThrowsException<UnexpectedInstallException>(() => Preflight(db)).Message, "too full", "The installer says so before it stops anything.");
                var full = Assert.ThrowsException<SqlException>(() => Migrator(db).Update());
                Assert.AreEqual(51230, full.Number);
                StringAssert.Contains(full.Message, "maximum size");
                Assert.AreEqual(1, InitDb(db, out var output));
                StringAssert.Contains(output.Last(), "too full", "An older installer shows the operator the last line it was sent...");
                Assert.AreEqual(1, output.Count(line => line.Contains("too full")), "...and says it once.");
                CollectionAssert.AreEqual(before, Definitions(db));
                db.Execute("DECLARE @sql nvarchar(max) = (SELECT CONCAT(N'ALTER DATABASE CURRENT MODIFY FILE (NAME = ', QUOTENAME(name), N', MAXSIZE = UNLIMITED)') FROM sys.database_files WHERE type = 0); EXEC (@sql);");

                db.Execute(@"CREATE TRIGGER synthetic_failure ON DATABASE FOR ALTER_TABLE AS
IF EVENTDATA().value('(/EVENT_INSTANCE/TSQLCommand/CommandText)[1]', 'nvarchar(max)') LIKE N'%DATA_COMPRESSION = ROW%' THROW 59998, N'synthetic failure', 1;");
                Assert.AreEqual(1, InitDb(db, out output));
                StringAssert.StartsWith(output.Last(), "synthetic failure");
                Assert.AreEqual(0, LocksLeft(db), "The next run must not have to wait for a lock that this one left behind.");
                CollectionAssert.AreEqual(KeysAndIndexes(before), KeysAndIndexes(Definitions(db)), "Every key is still in place...");
                Assert.IsFalse(WriteIsRefused(db), "...so imports carry on.");

                // A table that can never be compressed is changed the slower way.
                db.Execute("DROP TRIGGER synthetic_failure ON DATABASE; ALTER TABLE dbo.copilot_interaction_keywords ADD contoso_note int SPARSE NULL;");
                Migrator(db).Update();
                Assert.AreEqual("bigint", IdType(db));
                Assert.IsFalse(WriteIsRefused(db));
            }
        }

        /// <summary>SQL Server leaves texts too long for a row where they are, so they need no room and must not cause a refusal.</summary>
        [TestMethod]
        public void TextsTooLongForARow_NeedNoSpace_SoTheyNeverStopTheUpgrade()
        {
            using (var db = PredecessorWithData("WidenIdsLongTexts"))
            {
                db.Execute(@"INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, created_utc, body_char_count, body_word_count, attachment_count, link_count, mention_count, context_count)
SELECT CONCAT(N'synthetic-long-', n), 1, 1, '20260101', 1, 1, 0, 0, 0, 0 FROM (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_columns) x;
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT id, created_utc, 1, 1, 9, CAST(CRYPT_GEN_RANDOM(8000) AS varbinary(max)) + CRYPT_GEN_RANDOM(8000) FROM dbo.copilot_interactions WHERE graph_interaction_id LIKE N'synthetic-long-%';
DECLARE @file sysname = (SELECT name FROM sys.database_files WHERE type = 0), @sql nvarchar(max);
SET @sql = CONCAT(N'ALTER DATABASE CURRENT MODIFY FILE (NAME = ', QUOTENAME(@file), N', FILEGROWTH = 1MB)');
EXEC (@sql);
DBCC SHRINKFILE (@file, 1) WITH NO_INFOMSGS;
SELECT @sql = CONCAT(N'ALTER DATABASE CURRENT MODIFY FILE (NAME = ', QUOTENAME(@file), N', MAXSIZE = ', size * 8 + 10240, N'KB)') FROM sys.database_files WHERE type = 0;
EXEC (@sql);");
                const string texts = "SELECT CONCAT(COUNT_BIG(*), N'/', SUM(DATALENGTH(body)), N'/', CHECKSUM_AGG(CHECKSUM(HASHBYTES('SHA2_256', body)))) FROM conversation_content.interaction_bodies";
                var before = db.Scalar(texts);

                StringAssert.Contains(Preflight(db).Single(), "MB of long texts that stay where they are");
                Migrator(db).Update();

                Assert.AreEqual("bigint", IdType(db));
                Assert.AreEqual(before, db.Scalar(texts));
            }
        }

        /// <summary>Calls are imported from notifications that Microsoft Graph retries for 4 hours, and the site that receives
        /// them is stopped while the schema is upgraded.</summary>
        [DataTestMethod]
        [DataRow(true, 241, true)]
        [DataRow(true, 240, false)]
        [DataRow(true, null, false)]
        [DataRow(false, 100000, false)]
        public void AnUpgradeLongEnoughToLoseTeamsCalls_IsRefusedOnlyWhenCallsAreImported(bool calls, int? minutes, bool refused)
        {
            var refusal = new InteractionIdsUpgradeEstimate { Text = "Synthetic estimate.", MinutesTo = minutes }.Refusal(calls);

            Assert.AreEqual(refused, refusal != null, refusal);
            if (refused) StringAssert.Contains(refusal, "Synthetic estimate.");
        }

        /// <summary>A Managed Instance and SQL Server don't say how fast they are, so there nothing can be refused.</summary>
        [DataTestMethod]
        [DataRow(true, null, 2000000L, true)]
        [DataRow(true, null, 100000L, false)]
        [DataRow(true, 30, 2000000L, false)]
        [DataRow(false, null, 2000000L, false)]
        public void AnUpgradeOfUnknownLength_IsWarnedAboutOnlyWhenItCouldLoseTeamsCalls(bool calls, int? minutes, long interactions, bool warned)
        {
            var warning = new InteractionIdsUpgradeEstimate { Text = "Synthetic estimate.", MinutesTo = minutes, Interactions = interactions }.UnknownLengthWarning(calls);

            Assert.AreEqual(warned, warning != null, warning);
            if (warned) StringAssert.Contains(warning, "Time the upgrade on a copy of the database first");
        }

        /// <summary>The installer can be newer than the build it downloads, which is the one that makes the upgrade.</summary>
        [TestMethod]
        public async Task Preflight_RejectsUnpatchedPackagesAndAnOlderBuildAfterAnInterruptedUpgrade()
        {
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "WidenIds-" + Guid.NewGuid()));
            try
            {
                var assembly = Path.Combine(folder.FullName, "Common.Entities.dll");
                var tasks = new SqlInstallerTasks(new SolutionInstallConfig(), new FileInfo(Path.Combine(folder.FullName, "Contoso.exe")),
                    null, new ListLogger(), "Synthetic operator", null);
                using (var db = ScratchDatabase.Create("WidenBuild"))
                {
                    File.WriteAllText(assembly, "\0Common.Entities.Migrations\0CheckpointCopilotTurnRepair\0");
                    await tasks.CheckDatabaseSizeBeforeUpgradeAsync(db.ConnectionString);
                    db.Execute("CREATE TABLE dbo.copilot_interaction_id_upgrade (seq int);");
                    var old = await Assert.ThrowsExceptionAsync<UnexpectedInstallException>(() => tasks.CheckDatabaseSizeBeforeUpgradeAsync(db.ConnectionString));
                    StringAssert.Contains(old.Message, "too old");

                    File.WriteAllText(assembly, "\0Common.Entities.Migrations\0WidenCopilotInteractionIds\0");
                    var unpatched = await Assert.ThrowsExceptionAsync<UnexpectedInstallException>(() => tasks.CheckDatabaseSizeBeforeUpgradeAsync(db.ConnectionString));
                    StringAssert.Contains(unpatched.Message, "SQL error 229");

                    File.Copy(typeof(WidenCopilotInteractionIds).Assembly.Location, assembly, true);
                    db.Execute("DROP TABLE dbo.copilot_interaction_id_upgrade;");
                    await tasks.CheckDatabaseSizeBeforeUpgradeAsync(db.ConnectionString);
                    var unreadable = await Assert.ThrowsExceptionAsync<UnexpectedInstallException>(() =>
                        tasks.CheckDatabaseSizeBeforeUpgradeAsync("ContosoInvalidSetting=invalid"));
                    StringAssert.Contains(unreadable.Message, "Nothing was paused or stopped");
                    Assert.IsFalse(unreadable.Message.Contains("ContosoInvalidSetting"));
                }
            }
            finally
            {
                folder.Delete(true);
            }
        }

        [TestMethod]
        public void DownloadedUpgrader_DoesNotStartWhenTheReadinessCheckFails()
        {
            var lines = new List<string>();
            var refusal = Assert.ThrowsException<UnexpectedInstallException>(() =>
                DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo(), lines.Add,
                    () => throw new InvalidOperationException("synthetic connection details")));
            StringAssert.Contains(refusal.Message, "stage=preflight outcome=Failed");
            Assert.IsFalse(lines.Any(line => line.Contains("synthetic connection details") || line.Contains("MigrationStarting:")));
        }

        [TestMethod]
        public void Installer_RefusesANewerDatabaseAndDoesNotReportSuccessIfTheFinalCheckFails()
        {
            using (var db = ScratchDatabase.CreateMigrated("WidenSchemaProof"))
            {
                db.Execute($@"INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
SELECT '299901010000001_ContosoFuture', ContextKey, Model, ProductVersion FROM dbo.__MigrationHistory WHERE MigrationId = '{MigrationId}';");
                Assert.AreEqual(1, InitDb(db, out var output));
                Assert.IsTrue(output.Any(line => line.Contains("stage=before outcome=Failed") && line.Contains("sqlSchemaNewer")));
                Assert.IsFalse(output.Any(line => line.Contains("MigrationStarting:")));
                db.Execute("DELETE dbo.__MigrationHistory WHERE MigrationId = '299901010000001_ContosoFuture';");

                output.Clear();
                Assert.ThrowsException<UnexpectedInstallException>(() =>
                    DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString }, line =>
                    {
                        output.Add(line);
                        if (line.Contains("migration=ModelValidation stage=apply outcome=Succeeded"))
                            db.Execute("CREATE TABLE dbo.copilot_interaction_id_upgrade (seq int);");
                    }));
                Assert.IsTrue(output.Any(line => line.Contains("stage=after outcome=Failed") && line.Contains("sqlUpgradeUnfinished")));
                Assert.IsFalse(output.Any(line => line.Contains("Database initialised successfully")));
            }
        }

        [TestMethod]
        public void TheSizingScript_GivesTheUpgradesOwnEstimate_AndChangesNothing()
        {
            var script = File.ReadAllText(ScriptPath().Replace(".manual.sql", ".sizing.sql")).Replace("\r\n", "\n");
            StringAssert.Contains(script, WidenCopilotInteractionIds.Estimate_Sql.Replace("\r\n", "\n").Trim());
            using (var db = PredecessorWithData("WidenIdsSizing"))
            {
                var before = Definitions(db);
                using (var connection = new SqlConnection(db.ConnectionString))
                using (var command = new SqlCommand(script, connection))
                {
                    connection.Open();
                    using (var reader = command.ExecuteReader())
                    {
                        Assert.IsTrue(reader.Read());
                        Assert.AreEqual("TO DO", reader["status"]);
                        Assert.AreEqual(30L, reader["interactions"]);
                        Assert.AreEqual("OK", reader["space"]);
                        Assert.IsTrue(reader.NextResult() && reader.Read());
                        StringAssert.Contains((string)reader["estimate"], "has 30 rows");
                        Assert.IsTrue(reader.NextResult());
                        var rows = 0L;
                        while (reader.Read()) rows += (long)reader["row_count"];
                        Assert.AreEqual(Tables.Sum(t => Convert.ToInt64(db.Scalar($"SELECT COUNT(*) FROM {t}"))), rows);
                    }
                }
                var all = SizingStatuses(db, script);
                CollectionAssert.AreEqual(new[] { "TO DO", "TO DO" }, all.Take(2).ToList());
                CollectionAssert.AreEqual(Enumerable.Repeat("OK", Tables.Length).ToList(), all.Skip(2).ToList());
                var limited = SizingStatuses(db, $"EXECUTE AS USER = N'contoso_reader';\n{script}\nREVERT;");
                Assert.IsTrue(limited.Take(2).All(status => status.StartsWith("DON'T USE THESE FIGURES")), "Both summaries say so when the account can't see every table...");
                Assert.IsTrue(limited.Skip(2).Any(status => status.StartsWith("MISSING")), "...and the list says which ones.");
                Assert.AreEqual(2 + Tables.Length, limited.Count, "No table is left out without a word.");
                CollectionAssert.AreEqual(before, Definitions(db));
            }
        }

        /// <summary>The status column of every row of the three result sets.</summary>
        private static List<string> SizingStatuses(ScratchDatabase db, string script)
        {
            var statuses = new List<string>();
            using (var connection = new SqlConnection(db.ConnectionString))
            using (var command = new SqlCommand(script, connection))
            {
                connection.Open();
                using (var reader = command.ExecuteReader())
                    do
                    {
                        while (reader.Read()) statuses.Add((string)reader["status"]);
                    } while (reader.NextResult());
            }
            return statuses;
        }

        [TestMethod]
        public async Task ASecondRun_WaitsForTheFirst_AndGivesUpWithoutTouchingAnything()
        {
            using (var db = PredecessorWithData("WidenIdsTwice"))
            using (var first = new SqlConnection(new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString))
            {
                var before = Definitions(db);
                var data = Data(db);
                first.Open();
                using (var take = new SqlCommand("EXEC sys.sp_getapplock @Resource = N'WidenCopilotInteractionIds', @LockMode = N'Exclusive', @LockOwner = N'Session';", first))
                    take.ExecuteNonQuery();

                var errors = RunManualScript(db, script => script.Replace("@LockTimeout = 3600000", "@LockTimeout = 500"));
                StringAssert.Contains(errors.First(), "another run of this upgrade is still working");
                Assert.AreEqual(0, Stamps(db));
                CollectionAssert.AreEqual(before, Definitions(db));

                db.Execute(@"CREATE TRIGGER synthetic_check_lock ON dbo.__MigrationHistory AFTER INSERT AS
IF APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') <> N'Exclusive'
 THROW 59999, N'The upgrade must still hold its lock when it stamps history.', 1;");
                var second = Task.Run(() => RunManualScript(db));
                for (var i = 0; i < 300 && Convert.ToInt32(db.Scalar("SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()")) == 0; i++)
                    await Task.Delay(100);
                Assert.IsFalse(second.IsCompleted, "The second run waits.");
                CollectionAssert.AreEqual(before, Definitions(db));

                first.Close();
                Assert.AreEqual(0, (await second).Count, "The second run finishes the upgrade once the first is gone.");
                db.Execute("DROP TRIGGER dbo.synthetic_check_lock;");
                AssertWidened(db, before, data);
                Assert.AreEqual(1, Stamps(db));
                Assert.AreEqual(0, Convert.ToInt32(db.Scalar("SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID()")), "The lock is given back.");
            }
        }

        /// <summary>A second run through the installer used to wait for the first and then fail, because the change it was about
        /// to record had been recorded by then: the new version was never deployed. Both then reach the installer's own scripts,
        /// which drop and create what they install, at the same moment.</summary>
        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task TheInstallersUpgrade_CarriesOn_WhenAnotherRunFinishesItFirst(bool manualScriptFirst)
        {
            using (var db = PredecessorWithData("WidenIdsOvertaken"))
            using (var holder = new SqlConnection(new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString))
            {
                RunInstallerScripts(db);
                var before = Definitions(db);
                var data = Data(db);
                holder.Open();
                using (var take = new SqlCommand("EXEC sys.sp_getapplock @Resource = N'WidenCopilotInteractionIds', @LockMode = N'Exclusive', @LockOwner = N'Session';", holder))
                    take.ExecuteNonQuery();

                var firstLog = new ConcurrentQueue<string>();
                var secondLog = new ConcurrentQueue<string>();
                var first = Task.Run(() =>
                {
                    if (manualScriptFirst) Assert.AreEqual(0, RunManualScript(db).Count);
                    else DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString }, firstLog.Enqueue);
                });
                await WaitForRunsHeldUp(db, 1, first);
                var second = Task.Run(() => DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString }, secondLog.Enqueue));
                await WaitForRunsHeldUp(db, 2, first, second);

                holder.Close();
                await Task.WhenAll(first, second);

                Assert.AreEqual(manualScriptFirst ? 1 : 0, firstLog.Concat(secondLog).Count(m => m.Contains(MigrationId) && m.Contains("outcome=AppliedByAnotherRun")),
                    "Two installers take turns. The manual script does not know about that turn, only about the migration's own lock.");
                foreach (var log in manualScriptFirst ? new[] { secondLog } : new[] { firstLog, secondLog })
                {
                    Assert.IsTrue(log.Any(m => m.Contains("migration=ModelValidation") && m.Contains("outcome=Succeeded")));
                    StringAssert.Contains(log.Last(), "Database initialised successfully");
                    Assert.IsFalse(log.Any(m => m.Contains("outcome=Failed")));
                }
                AssertWidened(db, before, data);
                Assert.AreEqual(1, Stamps(db));
            }
        }

        /// <summary>Several changes behind, as an upgrade from the last stable release is, a run that kept to the list it started
        /// with took the database back to the next change on it once another run had finished them all, undoing the later ones.</summary>
        [TestMethod]
        public void TheInstallersUpgrade_NeverGoesBackwards_WhenAnotherRunGetsAhead()
        {
            using (var db = ScratchDatabase.Create("WidenIdsNoWayBack"))
            {
                Migrator(db).Update(SeveralBehindId);
                var log = new List<string>();
                var overtaken = false;
                const string turn = "FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID() AND resource_description LIKE '%AnalyticsDatabaseUpgrade%'";
                var turnsHeldAtTheEnd = 0;
                DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString }, line =>
                {
                    log.Add(line);
                    if (line.Contains("MigrationStarting: migration=ModelValidation")) turnsHeldAtTheEnd = Convert.ToInt32(db.Scalar("SELECT COUNT(*) " + turn));
                    if (overtaken || !line.Contains("outcome=Succeeded")) return;
                    overtaken = true;
                    // The connection that holds this run's turn drops, which is how another run gets in.
                    db.Execute($"DECLARE @kill nvarchar(20) = CONCAT(N'KILL ', (SELECT request_session_id {turn})); EXEC (@kill);");
                    Migrator(db).Update();
                    // Undoing the last change refuses to lose this ID, so going back cannot pass unnoticed.
                    db.Execute($"DBCC CHECKIDENT ('dbo.copilot_interactions', RESEED, {WideId}) WITH NO_INFOMSGS;");
                });

                Assert.IsTrue(overtaken);
                Assert.AreEqual(1, turnsHeldAtTheEnd, "It takes its turn again.");
                Assert.IsFalse(log.Any(m => m.Contains("is now int")), string.Join("\n", log));
                Assert.AreEqual("bigint", IdType(db));
                Assert.AreEqual(0, Migrator(db).GetPendingMigrations().Count());
                StringAssert.Contains(log.Last(), "Database initialised successfully");
            }
        }

        [TestMethod]
        public async Task TwoInstallerUpgradesAtOnce_TakeTurns_AndApplyEachChangeOnce()
        {
            using (var db = ScratchDatabase.Create("WidenIdsTurns"))
            {
                Migrator(db).Update(SeveralBehindId);
                var pending = Migrator(db).GetPendingMigrations().ToList();
                Assert.IsTrue(pending.Count >= 3);
                var logs = new[] { new ConcurrentQueue<string>(), new ConcurrentQueue<string>() };
                await Task.WhenAll(logs.Select(log => Task.Run(() =>
                    DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString }, log.Enqueue))));

                CollectionAssert.AreEqual(pending, logs.SelectMany(l => l).Select(m => Regex.Match(m, @"MigrationOutcome: migration=(\d{15}_\w+) stage=apply outcome=Succeeded"))
                    .Where(m => m.Success).Select(m => m.Groups[1].Value).ToList());
                Assert.AreEqual(1, logs.Count(l => l.Any(m => m.Contains("another run of this upgrade is working on this database"))), "The one that waits says so.");
                foreach (var log in logs) StringAssert.Contains(log.Last(), "Database initialised successfully");
                Assert.AreEqual("bigint", IdType(db));
                db.Execute("EXEC conversation_content.validate_install;");
            }
        }

        /// <summary>The migration holds a lock for its session, and SqlClient can't bring such a session back.</summary>
        [TestMethod]
        public void AConnectionLostBetweenTwoStatements_IsReplaced_AndTheUpgradeCarriesOn()
        {
            using (var db = PredecessorWithData("WidenIdsLostConnection"))
            {
                RunInstallerScripts(db);
                var before = Definitions(db);
                var data = Data(db);
                var log = new List<string>();
                using (new ConnectionLoss(db, WidenCopilotInteractionIds.Compress_Sql))
                    DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString }, log.Add);

                Assert.AreEqual(1, log.Count(m => m.Contains(MigrationId) && m.Contains("outcome=ConnectionLost")), string.Join("\n", log));
                Assert.IsFalse(log.Any(m => m.Contains("outcome=Failed")));
                Assert.IsTrue(log.Any(m => m.Contains("Carrying on from where the last run stopped")));
                var progress = log.Select(m => Regex.Match(m, @"The upgrade is about (\d+)% done")).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value)).ToList();
                Assert.IsTrue(progress.First() < 10 && progress.Last() > 50 && progress.Last() < 100, string.Join(", ", progress));
                CollectionAssert.AreEqual(progress.OrderBy(p => p).ToList(), progress, "What the first connection did is not counted again.");
                StringAssert.Contains(log.Last(), "Database initialised successfully");
                AssertWidened(db, before, data);
                Assert.AreEqual(1, Stamps(db));
            }
        }

        [TestMethod]
        public async Task AConnectionLostWhileWaitingForAnotherRun_IsReplaced_AndTheRunGoesOnWaiting()
        {
            using (var db = PredecessorWithData("WidenIdsLostWait"))
            using (var other = db.OpenWithin(60))
            {
                var before = Definitions(db);
                using (var take = new SqlCommand("EXEC sys.sp_getapplock @Resource = N'AnalyticsDatabaseUpgrade', @LockMode = N'Exclusive', @LockOwner = N'Session';", other))
                    take.ExecuteNonQuery();
                var log = new ConcurrentQueue<string>();
                var run = Task.Run(() => DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString }, log.Enqueue));
                await WaitForRunsHeldUp(db, 1, run);

                db.Execute("DECLARE @kill nvarchar(20) = CONCAT(N'KILL ', (SELECT request_session_id FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID())); EXEC (@kill);");
                for (var i = 0; i < 300 && !run.IsCompleted && !log.Any(m => m.Contains("the connection dropped while waiting for the other run")); i++) await Task.Delay(100);
                await WaitForRunsHeldUp(db, 1, run);
                CollectionAssert.AreEqual(before, Definitions(db), "Not seeing the other run any more doesn't mean that it has finished.");

                other.Close();
                await run;
                StringAssert.Contains(log.Last(), "Database initialised successfully");
                Assert.AreEqual("bigint", IdType(db));
            }
        }

        /// <summary>Ends the session that has just run a statement for the first time, as a dropped connection does.</summary>
        private sealed class ConnectionLoss : DbCommandInterceptor, IDisposable
        {
            private readonly ScratchDatabase _db;
            private string _after;

            public ConnectionLoss(ScratchDatabase db, string after)
            {
                _db = db;
                _after = after;
                DbInterception.Add(this);
            }

            public override void NonQueryExecuted(DbCommand command, DbCommandInterceptionContext<int> interceptionContext)
            {
                if (_after == null || command.CommandText.Trim() != _after.Trim() || !(command.Connection is SqlConnection connection)) return;
                _after = null;
                _db.Execute($@"KILL {connection.ServerProcessId};
WHILE EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE session_id = {connection.ServerProcessId}) WAITFOR DELAY '00:00:00.1';");
            }

            public void Dispose() => DbInterception.Remove(this);
        }

        /// <summary>What the last install left behind.</summary>
        private static void RunInstallerScripts(ScratchDatabase db)
        {
            var resources = new ProjectResourceReader(typeof(DatabaseUpgrader).Assembly);
            foreach (var name in resources.GetResourceNamesMatchingPathRoot("App.ControlPanel.Engine.SqlExtentions").OrderBy(n => n, StringComparer.Ordinal))
                foreach (var statement in StringUtils.SplitSqlStatements(resources.ReadResourceString(name))) db.Execute(statement);
        }

        private static async Task WaitForRunsHeldUp(ScratchDatabase db, int count, params Task[] runs)
        {
            for (var i = 0; i < 1200; i++)
            {
                if (Convert.ToInt32(db.Scalar("SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()")) == count) return;
                foreach (var run in runs.Where(r => r.IsCompleted)) await run;
                await Task.Delay(100);
            }
            Assert.Fail($"{count} run(s) should be waiting for the lock.");
        }

        /// <summary>An older installer downloads this build and runs its upgrade with the site already stopped, and has no check
        /// of its own for an upgrade long enough to lose Teams calls.</summary>
        [TestMethod]
        public void AnOlderInstaller_IsRefusedAnUpgradeThatWouldLoseTeamsCallsOrNotFit_BeforeAnythingChanges()
        {
            using (var db = PredecessorWithData("WidenIdsOldInstaller"))
            {
                var before = Definitions(db);
                var log = new List<string>();
                var asked = 0;
                void Upgrade(bool lengthChecked, bool tooFull = false)
                {
                    log.Clear();
                    DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString, UpgradeLengthChecked = lengthChecked }, log.Add,
                        () => { asked++; return new InteractionIdsUpgradeEstimate { Text = "Synthetic estimate.", MinutesTo = 241, TooFull = tooFull }; });
                }
                void UpgradeFromAWebJob(bool tooFull = false)
                {
                    Environment.SetEnvironmentVariable("WEBJOBS_NAME", "DbUpgrade");
                    try { Upgrade(lengthChecked: false, tooFull: tooFull); }
                    finally { Environment.SetEnvironmentVariable("WEBJOBS_NAME", null); }
                }
                void SaveInstall(bool calls)
                {
                    var config = new SolutionInstallConfig();
                    config.SolutionConfig.ImportTaskSettings.Calls = calls;
                    db.Execute($"INSERT dbo.sys_configs (date_applied, config_json) VALUES ('20260101', N'{config.ToDatabaseSnapshotJson().Replace("'", "''")}');");
                }

                SaveInstall(calls: false);
                SaveInstall(calls: true);
                db.Execute("INSERT dbo.sys_configs (date_applied, config_json) VALUES ('20260102', N'');"); // Says nothing about what is imported.
                var refused = Assert.ThrowsException<UnexpectedInstallException>(() => Upgrade(lengthChecked: false));
                StringAssert.Contains(refused.Message, "Synthetic estimate.");
                StringAssert.Contains(refused.Message, "the database has not been changed");
                Assert.AreEqual(refused.Message, log.Last(), "The older installer shows the last line it was sent.");
                StringAssert.Contains(Assert.ThrowsException<UnexpectedInstallException>(() => UpgradeFromAWebJob(tooFull: true)).Message, "too full",
                    "A database without room for the upgrade is no better off with the site running.");
                Assert.AreEqual(0, Stamps(db));
                CollectionAssert.AreEqual(before, Definitions(db));

                Upgrade(lengthChecked: true);
                Assert.AreEqual(2, asked, "This release's installer has checked already, with the configuration being installed.");
                Assert.AreEqual("bigint", IdType(db));

                UpgradeFromAWebJob();
                StringAssert.Contains(log.Last(), "Database initialised successfully", "Deploy-AppServiceContent.ps1 upgrades from a WebJob while the site runs, so no call is lost.");

                SaveInstall(calls: false);
                Upgrade(lengthChecked: false);
                Assert.AreEqual(4, asked);
                StringAssert.Contains(log.Last(), "Database initialised successfully");
            }
        }

        /// <summary>The importer, the classifier, capture and the governed reads, against the real schema, with the next ID
        /// just past what a JavaScript number can count.</summary>
        [TestMethod]
        public async Task IdsPastBothLimits_AreImportedOnce_Classified_Captured_PagedAndExpiredWithoutLosingAMessage()
        {
            using (var db = ScratchDatabase.CreateMigrated("WideIds"))
            {
                const string upn = "wide-ids@contoso.com";
                db.Execute($"INSERT dbo.users (user_name, account_enabled) VALUES (N'{upn}', 1); DBCC CHECKIDENT ('dbo.copilot_interactions', RESEED, {WideId}) WITH NO_INFOMSGS;");
                var userId = Convert.ToInt32(db.Scalar($"SELECT id FROM dbo.users WHERE user_name = N'{upn}'"));

                var settings = new AppConfig
                {
                    CopilotInteractionHistoryMaxUsersPerCycle = 1,
                    ConnectionStrings = new AppConnectionStrings { DatabaseConnectionString = db.ConnectionString },
                    ConversationContent = ConversationContentSettings.Read(name =>
                        name == ConversationContentSettings.FullCaptureEnabledName || name == ConversationContentSettings.SummariesEnabledName ? "true"
                        : name == ConversationContentSettings.SummaryEndpointName ? "https://contoso.openai.azure.com/"
                        : name == ConversationContentSettings.SummaryDeploymentName ? "contoso-summary" : null)
                };
                await ConversationContentMaintenance.RunAsync(settings, AnalyticsLogger.ConsoleOnlyTracer());
                var epoch = (await ConversationContentStore.GetStatusAsync(db.ConnectionString)).FullCaptureSinceUtc.Value;
                await Task.Delay(1100);

                var taxonomy = PromptCategoryConfiguration.Defaults();
                taxonomy.Enabled = true;
                taxonomy.ValidateAndVersion();
                var source = new Source(epoch.AddSeconds(1));
                Task<Common.Entities.Entities.Copilot.CopilotInteractionImportLog> Import() =>
                    new CopilotInteractionHistoryImporter(AnalyticsLogger.ConsoleOnlyTracer(), settings, source, new Phrases(), new Pilot(upn),
                        new UserGroupsFilterModel("Contoso synthetic pilot"), dbContextFactory: new ContextFactory(db.ConnectionString),
                        promptClassifier: new PromptCategoryClassifier(taxonomy, new Classifier()),
                        promptRunStore: new PromptCategoryRunStore(new InMemoryKeyValueStore()))
                    {
                        ResponseSummaryBackend = new Summariser(),
                        ScopePurgeMayOverlap = (since, token) => Task.FromResult(false)
                    }.ImportAsync();

                var first = await Import();
                Assert.IsNull(first.Error);
                Assert.AreEqual(Source.Messages, first.InteractionsSaved);
                var second = await Import();
                Assert.IsNull(second.Error);
                Assert.AreEqual(0, second.InteractionsSaved, "The overlap is recognised by its Graph IDs, whatever the size of ours.");

                long Rows(string sql) => Convert.ToInt64(db.Scalar(sql));
                var expected = Enumerable.Range(0, Source.Messages).Select(n => WideId + n).ToArray();
                Assert.AreEqual(expected.First(), Rows("SELECT MIN(id) FROM dbo.copilot_interactions"));
                Assert.AreEqual(expected.Last(), Rows("SELECT MAX(id) FROM dbo.copilot_interactions"));
                foreach (var (table, messages, rows) in new[]
                {
                    ("dbo.copilot_interaction_keywords", "N'userPrompt'", Source.Messages / 2),
                    ("dbo.copilot_prompt_classifications", "N'userPrompt'", Source.Messages / 2),
                    ("conversation_content.interaction_bodies", "N'userPrompt', N'aiResponse'", Source.Messages),
                    ("conversation_content.response_summaries", "N'aiResponse'", Source.Messages / 2)
                })
                    Assert.AreEqual(rows, Rows($@"SELECT COUNT(DISTINCT c.interaction_id) FROM {table} c JOIN dbo.copilot_interactions i ON i.id = c.interaction_id
JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id WHERE t.name IN ({messages})"), table + ": each row belongs to its own message.");

                // Every message has the same creation time, so only the ID in the cursor separates one page from the next.
                var read = new List<long>();
                var request = new ConversationReadRequest { ReasonCode = ConversationReadReason.Investigation, FromUtc = epoch.AddDays(-1), ToUtc = epoch.AddDays(1), UserId = userId, MaxRows = 1 };
                ConversationReadResult page;
                do
                {
                    page = await ConversationContentStore.ReadAsync(db.ConnectionString, request);
                    read.AddRange(page.Rows.Select(r => r.InteractionId));
                    request.AfterCreatedUtc = page.ResumeAfterCreatedUtc;
                    request.AfterInteractionId = page.ResumeAfterInteractionId;
                } while (page.MoreAvailable && read.Count <= expected.Length);
                CollectionAssert.AreEquivalent(expected, read, "read_conversations");

                var threads = new List<ConversationThreadRow>();
                var matches = new List<long>();
                var listing = new ConversationThreadListRequest
                {
                    ReasonCode = ConversationReadReason.Investigation, FromUtc = epoch.AddDays(-1), ToUtc = epoch.AddDays(1), Search = "synthetic", MaxThreads = 1
                };
                ConversationThreadListResult list;
                do
                {
                    list = await ConversationContentStore.ListThreadsAsync(db.ConnectionString, listing);
                    threads.AddRange(list.Threads);
                    matches.AddRange(list.Matches.Select(m => m.InteractionId));
                    listing.AfterCreatedUtc = list.ResumeAfterCreatedUtc;
                    listing.AfterInteractionId = list.ResumeAfterInteractionId;
                    listing.CaptureVersion = list.CaptureVersion;
                } while (list.MoreAvailable && threads.Count <= Source.Threads);
                Assert.AreEqual(Source.Threads, threads.Select(t => t.SessionId).Distinct().Count(), "list_threads");
                Assert.AreEqual(Source.Threads, threads.Count, "No thread is listed twice.");
                Assert.IsTrue(threads.All(t => expected.Contains(t.ListedInteractionId)));
                Assert.IsTrue(matches.Count > 0 && matches.All(expected.Contains));

                var opened = new List<long>();
                foreach (var thread in threads)
                {
                    var open = new ConversationThreadReadRequest { ReasonCode = ConversationReadReason.Investigation, SessionId = thread.SessionId, MaxRows = 1 };
                    ConversationThreadReadResult part;
                    do
                    {
                        part = await ConversationContentStore.ReadThreadAsync(db.ConnectionString, open);
                        opened.AddRange(part.Rows.Select(m => m.InteractionId));
                        open.AfterCreatedUtc = part.ResumeAfterCreatedUtc;
                        open.AfterInteractionId = part.ResumeAfterInteractionId;
                    } while (part.MoreAvailable && opened.Count <= expected.Length);
                }
                CollectionAssert.AreEquivalent(expected, opened, "read_thread");

                // Neighbouring IDs above 2^53 become the same number as soon as anything rounds them.
                db.Execute($"UPDATE conversation_content.interaction_bodies SET created_utc = DATEADD(DAY, -40, created_utc) WHERE interaction_id = {WideId + 1};");
                var expired = await ConversationContentStore.ExpireContentBatchAsync(db.ConnectionString, retentionDays: 30);
                Assert.AreEqual(1, expired.BodiesDeleted, "expire_content");
                Assert.AreEqual(0, Rows($"SELECT COUNT(*) FROM conversation_content.interaction_bodies WHERE interaction_id = {WideId + 1}"));
                Assert.AreEqual(Source.Messages - 1, Rows("SELECT COUNT(*) FROM conversation_content.interaction_bodies"), "Only the message that is too old goes.");
            }
        }

        #region Database

        private const long SeededIdentity = 40;

        /// <summary>A database as the previous version leaves it, with rows in every table that holds the ID, an identity
        /// further on than its last row, and a customer's own index, trigger and grants.</summary>
        private static ScratchDatabase PredecessorWithData(string purpose)
        {
            var db = ScratchDatabase.Create(purpose);
            try
            {
                Migrator(db).Update(PredecessorId);
                db.Execute($@"
INSERT dbo.users (user_name) VALUES (N'wide-ids@contoso.com');
INSERT dbo.keywords (name) VALUES (N'synthetic one'), (N'synthetic two');
INSERT dbo.copilot_prompt_taxonomies (version, categories_json) VALUES (N'synthetic-v1', N'[]');
INSERT dbo.copilot_interaction_sessions (session_ref, user_id) VALUES (N'synthetic-thread', 1);
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, created_utc, body_char_count, body_word_count, attachment_count, link_count, mention_count, context_count)
SELECT CONCAT(N'synthetic-', n), 1, 1, DATEADD(MINUTE, n, '20260101'), n, n, 0, 0, 0, 0 FROM (SELECT TOP (40) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_columns) x ORDER BY x.n;
DELETE dbo.copilot_interactions WHERE id > 30;
INSERT dbo.copilot_interaction_keywords (interaction_id, keyword_id) SELECT id, k FROM dbo.copilot_interactions CROSS JOIN (VALUES (1), (2)) v (k);
INSERT dbo.copilot_prompt_classifications (interaction_id, category_id, taxonomy_version, human_mode) SELECT id, N'synthetic', N'synthetic-v1', N'directing' FROM dbo.copilot_interactions WHERE id % 2 = 1;
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body) SELECT id, created_utc, 1 + (id + 1) % 2, 1, 9, 0x01 FROM dbo.copilot_interactions;
INSERT conversation_content.response_summaries (interaction_id, created_utc, outcome, summary, model_deployment) SELECT id, created_utc, 1, N'Synthetic.', N'contoso' FROM dbo.copilot_interactions WHERE id % 2 = 0;
INSERT conversation_content.read_audit (access_path, original_login, database_user, asserted_user_upn, asserted_user_object_id, reason_code, scope_from_utc, scope_to_utc, kinds, max_rows, cursor_in_created_utc, cursor_in_interaction_id, rows_materialized, cursor_out_created_utc, cursor_out_interaction_id)
VALUES (2, N'synthetic', N'synthetic', N'reader@contoso.com', '00000000-0000-0000-0000-000000000000', 1, '20260101', '20260201', 3, 50, NULL, NULL, 10, '20260101', 10), (2, N'synthetic', N'synthetic', N'reader@contoso.com', '00000000-0000-0000-0000-000000000000', 1, '20260101', '20260201', 3, 50, '20260101', 10, 10, '20260101', 20);
CREATE INDEX IX_contoso ON dbo.copilot_interactions (created_utc DESC, id) INCLUDE (session_id) WHERE body_char_count > 5 WITH (DATA_COMPRESSION = PAGE, FILLFACTOR = 80);
CREATE INDEX IX_contoso_recent ON dbo.copilot_interactions (language_id) WHERE id > 5;
CREATE STATISTICS ST_contoso_recent ON dbo.copilot_interactions (user_id) WHERE id > 5;
CREATE ROLE contoso_readers;
CREATE USER contoso_reader WITHOUT LOGIN;
ALTER ROLE contoso_readers ADD MEMBER contoso_reader;
ALTER ROLE conversation_content_reader ADD MEMBER contoso_reader;
GRANT SELECT ON dbo.copilot_interactions (id, user_id) TO contoso_readers;
GRANT EXECUTE ON TYPE::conversation_content.interaction_id_list TO contoso_readers;
DENY REFERENCES ON TYPE::conversation_content.interaction_body_list TO contoso_readers;
GRANT EXECUTE ON conversation_content.read_thread TO contoso_readers;");
                db.Execute("CREATE TRIGGER dbo.TR_contoso ON dbo.copilot_interactions AFTER DELETE AS SET NOCOUNT ON;");
                Assert.AreEqual(SeededIdentity, Convert.ToInt64(db.Scalar("SELECT IDENT_CURRENT(N'dbo.copilot_interactions')")));
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        private static DbMigrator Migrator(ScratchDatabase db, bool pooling = true) => new DbMigrator(new MigrationConfiguration
        {
            TargetDatabase = new DbConnectionInfo(pooling ? db.ConnectionString : Unpooled(db), "Microsoft.Data.SqlClient")
        });

        private static string Unpooled(ScratchDatabase db) => new SqlConnectionStringBuilder(db.ConnectionString)
            { Pooling = false, MultipleActiveResultSets = false }.ConnectionString;

        /// <summary>What the installer's check before the upgrade logs for this database.</summary>
        private static List<string> Preflight(ScratchDatabase db)
        {
            var log = new ListLogger();
            new SqlInstallerTasks(new SolutionInstallConfig(), null, null, log, "Synthetic operator", null)
                .CheckDatabaseSizeBeforeUpgradeAsync(db.ConnectionString).GetAwaiter().GetResult();
            return log.Lines;
        }

        private sealed class ListLogger : ILogger
        {
            public List<string> Lines { get; } = new List<string>();
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                Lines.Add(logLevel + ": " + formatter(state, exception));
        }

        private static void AssertDownIsRefused(ScratchDatabase db)
        {
            var refused = Assert.ThrowsException<SqlException>(() => Migrator(db).Update(PredecessorId));
            Assert.AreEqual(51233, refused.Number, "An ID that does not fit an int must stop the way back, not be lost.");
            Assert.AreEqual("bigint", IdType(db));
        }

        private static void AssertWidened(ScratchDatabase db, List<string> before, List<string> data)
        {
            var changed = new Regex(@"^(column .*\binteraction_id|column .*\bcursor_(in|out)_interaction_id|column dbo\.copilot_interactions\.id|column dbo\.copilot_interaction_keywords\.id|type .*\binteraction_id)=int ");
            var expected = before.Select(d => changed.Replace(d, "$1=bigint ")).ToList();
            var after = Definitions(db);
            // Installer runs also apply later migrations. The manual widening script alone does not.
            if ((int)db.Scalar($"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{SentimentIndexId}'") == 1)
                expected.Add("index dbo.copilot_interactions.IX_copilot_interactions_sentiment NONCLUSTERED unique=0 pk=0 fill=0 where= compression=NONE interaction_type_id:100 user_id:200 created_utc:300 sentiment_score:001");
            if ((int)db.Scalar($"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{FilterConversationSearch.MigrationId}'") == 1)
            {
                expected.AddRange(new[]
                {
                    "column conversation_content.interaction_bodies.search_filter_v1=varbinary null=1 identity=0",
                    "type search_filter_list.interaction_id=bigint null=0 key=1 unique=1",
                    "type search_filter_list.bits=binary null=0 key= unique=1",
                    "grant TYPE search_filter_list. GRANT EXECUTE conversation_content_service",
                    "grant TYPE search_filter_list. GRANT REFERENCES conversation_content_service"
                });
            }
            expected.Sort(StringComparer.Ordinal);
            CollectionAssert.AreEqual(expected, after, "Only the type of the IDs changes. Missing: " + string.Join("; ", expected.Except(after))
                + ". Added: " + string.Join("; ", after.Except(expected)));
            Assert.AreEqual(11, after.Count(d => !d.StartsWith("type search_filter_list.") && d.Contains("=bigint ") && d.Contains("interaction")
                && Regex.IsMatch(d, @"(interaction_id|copilot_interactions\.id|copilot_interaction_keywords\.id)=")), "Eight columns and three table types.");
            CollectionAssert.AreEqual(data, Data(db), "No row is added, lost or renumbered.");
            Assert.AreEqual(SeededIdentity, Convert.ToInt64(db.Scalar("SELECT IDENT_CURRENT(N'dbo.copilot_interactions')")), "The next ID carries on from where it was.");
            db.Execute("EXEC conversation_content.validate_install;");
        }

        private static List<string> KeysAndIndexes(IEnumerable<string> definitions) => definitions
            .Where(d => d.StartsWith("key ") || d.StartsWith("index ")).Select(d => Regex.Replace(d, @" compression=\w+", "")).ToList();

        /// <summary>Sessions that hold the migration's own lock, even one that is back in the connection pool: using that one
        /// again would release it.</summary>
        private static int LocksLeft(ScratchDatabase db)
        {
            using (var connection = db.OpenWithin(60))
            using (var command = new SqlCommand("SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID() AND resource_description LIKE '%WidenCopilotInteractionIds%';", connection))
                return (int)command.ExecuteScalar();
        }

        /// <summary>The upgrade as an installer runs it in the build it downloaded: its exit code and its output.</summary>
        private static int InitDb(ScratchDatabase db, out List<string> output, bool pooling = true)
        {
            var lines = output = new List<string>();
            return InitDbCommand.Run(new DatabaseUpgradeInfo { ConnectionString = pooling ? db.ConnectionString : Unpooled(db) }.ToBase64(), (line, isError) => lines.Add(line));
        }

        private static string IdType(ScratchDatabase db) =>
            (string)db.Scalar("SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.copilot_interactions') AND name = N'id'");

        private static int Stamps(ScratchDatabase db) =>
            Convert.ToInt32(db.Scalar($"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{MigrationId}'"));

        /// <summary>False when an insert is accepted (and rolled back), true when the unfinished upgrade refuses it.</summary>
        private static bool WriteIsRefused(ScratchDatabase db)
        {
            var next = Convert.ToInt64(db.Scalar("SELECT IDENT_CURRENT(N'dbo.copilot_interactions')"));
            using (var connection = new SqlConnection(db.ConnectionString))
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction())
                using (var insert = new SqlCommand(@"INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, created_utc, body_char_count, body_word_count, attachment_count, link_count, mention_count, context_count)
VALUES (N'synthetic-write', 1, 1, '20260102', 1, 1, 0, 0, 0, 0);", connection, transaction))
                {
                    try
                    {
                        insert.ExecuteNonQuery();
                        return false;
                    }
                    catch (SqlException ex) when (ex.Number == 51232)
                    {
                        return true;
                    }
                    finally
                    {
                        // A rolled-back insert still uses up an ID.
                        if (transaction.Connection != null) transaction.Rollback();
                        using (var reseed = new SqlCommand($"DBCC CHECKIDENT ('dbo.copilot_interactions', RESEED, {next}) WITH NO_INFOMSGS;", connection))
                            reseed.ExecuteNonQuery();
                    }
                }
            }
        }

        private static string ScriptPath()
        {
            for (var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); directory != null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "Common", "Entities", "Migrations", MigrationId + ".manual.sql");
                if (File.Exists(candidate)) return candidate;
            }
            throw new FileNotFoundException("The manual script was not found above the test assembly.");
        }

        /// <summary>Runs the shipped script as sqlcmd does: batch by batch on one connection, past any error. Returns the errors.</summary>
        private static List<string> RunManualScript(ScratchDatabase db, Func<string, string> change = null)
        {
            var script = File.ReadAllText(ScriptPath());
            if (change != null)
            {
                var changed = change(script);
                Assert.AreNotEqual(script, changed);
                script = changed;
            }
            var errors = new List<string>();
            using (var connection = new SqlConnection(Unpooled(db)))
            {
                connection.Open();
                foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline).Where(b => !string.IsNullOrWhiteSpace(b)))
                    using (var command = new SqlCommand(batch, connection) { CommandTimeout = 0 })
                        try
                        {
                            command.ExecuteNonQuery();
                        }
                        catch (SqlException ex)
                        {
                            errors.Add(ex.Message);
                        }
            }
            return errors;
        }

        /// <summary>One line for each thing the upgrade has to leave as it found it, apart from the ID's type.</summary>
        private static List<string> Definitions(ScratchDatabase db) => Lines(db, $@"
DECLARE @t TABLE (id int PRIMARY KEY, name nvarchar(300));
INSERT @t SELECT OBJECT_ID(value), value FROM (VALUES {string.Join(", ", Tables.Select(t => $"(N'{t}')"))}) v (value);
SELECT CONCAT(N'column ', t.name, N'.', c.name, N'=', TYPE_NAME(c.user_type_id), N' null=', c.is_nullable, N' identity=', c.is_identity) line
FROM @t t JOIN sys.columns c ON c.object_id = t.id
UNION ALL SELECT CONCAT(N'type ', y.name, N'.', c.name, N'=', TYPE_NAME(c.user_type_id), N' null=', c.is_nullable, N' key=', ic.key_ordinal, N' unique=', i.is_unique)
FROM sys.table_types y JOIN sys.columns c ON c.object_id = y.type_table_object_id LEFT JOIN sys.indexes i ON i.object_id = c.object_id AND i.index_id = 1
LEFT JOIN sys.index_columns ic ON ic.object_id = c.object_id AND ic.index_id = i.index_id AND ic.column_id = c.column_id
UNION ALL SELECT CONCAT(N'index ', t.name, N'.', i.name, N' ', i.type_desc COLLATE DATABASE_DEFAULT, N' unique=', i.is_unique, N' pk=', i.is_primary_key, N' fill=', i.fill_factor, N' where=', i.filter_definition,
 N' compression=', p.data_compression_desc COLLATE DATABASE_DEFAULT, (SELECT CONCAT(N' ', COL_NAME(ic.object_id, ic.column_id), N':', ic.key_ordinal, ic.is_descending_key, ic.is_included_column)
  FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id ORDER BY ic.is_included_column, ic.key_ordinal, COL_NAME(ic.object_id, ic.column_id) FOR XML PATH(N'')))
FROM @t t JOIN sys.indexes i ON i.object_id = t.id JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id
UNION ALL SELECT CONCAT(N'statistics ', t.name, N'.', s.name, N' where=', s.filter_definition) FROM @t t JOIN sys.stats s ON s.object_id = t.id AND s.user_created = 1
UNION ALL SELECT CONCAT(N'key ', OBJECT_NAME(f.parent_object_id), N'.', f.name, N' ', f.delete_referential_action_desc COLLATE DATABASE_DEFAULT, N' disabled=', f.is_disabled, N' untrusted=', f.is_not_trusted,
 N' ', COL_NAME(c.parent_object_id, c.parent_column_id), N'>', OBJECT_NAME(c.referenced_object_id), N'.', COL_NAME(c.referenced_object_id, c.referenced_column_id))
FROM sys.foreign_keys f JOIN sys.foreign_key_columns c ON c.constraint_object_id = f.object_id WHERE f.parent_object_id IN (SELECT id FROM @t) OR f.referenced_object_id IN (SELECT id FROM @t)
UNION ALL SELECT CONCAT(N'check ', k.name, N' ', k.definition, N' untrusted=', k.is_not_trusted) FROM sys.check_constraints k WHERE k.parent_object_id IN (SELECT id FROM @t)
UNION ALL SELECT CONCAT(N'default ', OBJECT_NAME(d.parent_object_id), N'.', COL_NAME(d.parent_object_id, d.parent_column_id), N' ', d.definition) FROM sys.default_constraints d WHERE d.parent_object_id IN (SELECT id FROM @t)
UNION ALL SELECT CONCAT(N'object ', SCHEMA_NAME(o.schema_id), N'.', o.name, N' ', o.type_desc COLLATE DATABASE_DEFAULT) FROM sys.objects o WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'P', 'TR', 'FN', 'IF', 'TF', 'V')
UNION ALL SELECT CONCAT(N'grant ', p.class_desc COLLATE DATABASE_DEFAULT, N' ', CASE p.class WHEN 1 THEN OBJECT_NAME(p.major_id) WHEN 6 THEN TYPE_NAME(p.major_id) ELSE CONVERT(nvarchar(20), p.major_id) END, N'.',
 CASE p.class WHEN 1 THEN COL_NAME(p.major_id, p.minor_id) END, N' ', p.state_desc COLLATE DATABASE_DEFAULT, N' ', p.permission_name COLLATE DATABASE_DEFAULT, N' ', USER_NAME(p.grantee_principal_id)) FROM sys.database_permissions p WHERE p.major_id >= 0
UNION ALL SELECT CONCAT(N'member ', USER_NAME(m.role_principal_id), N' ', USER_NAME(m.member_principal_id)) FROM sys.database_role_members m;").Where(d => !d.Contains("synthetic_")).OrderBy(d => d, StringComparer.Ordinal).ToList();

        private static List<string> Data(ScratchDatabase db) => Tables.SelectMany(t => Lines(db,
            $"SELECT CONCAT(N'{t} ', (SELECT x.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)) line FROM {t} x ORDER BY line;")).ToList();

        private static List<string> Lines(ScratchDatabase db, string sql)
        {
            var lines = new List<string>();
            using (var connection = new SqlConnection(db.ConnectionString))
            using (var command = new SqlCommand(sql, connection) { CommandTimeout = 120 })
            {
                connection.Open();
                using (var reader = command.ExecuteReader())
                    while (reader.Read()) lines.Add(reader.GetString(0));
            }
            return lines;
        }

        #endregion

        #region Synthetic import

        private sealed class ContextFactory : IAnalyticsDbContextFactory
        {
            private readonly string _connectionString;
            public ContextFactory(string connectionString) { _connectionString = connectionString; }
            public AnalyticsEntitiesContext Create() => new UpnBatchLookupTests.FixtureContext(_connectionString);
        }

        private sealed class Source : IAiInteractionSourceLoader
        {
            public const int Threads = 3, Messages = Threads * 4;
            private readonly DateTime _created;
            public Source(DateTime created) { _created = created; }
            public Task<bool> HasInteractionReadAccessAsync() => Task.FromResult(true);
            public Task<AiInteractionLoadResult> LoadInteractionsForUserAsync(User user, DateTime fromUtc, DateTime toUtc) =>
                Task.FromResult(new AiInteractionLoadResult
                {
                    Interactions = Enumerable.Range(0, Messages).Select(n => new AiInteraction
                    {
                        Id = "synthetic-" + n, SessionId = "synthetic-thread-" + n % Threads, RequestId = $"synthetic-request-{n % Threads}-{n / (2 * Threads)}",
                        InteractionType = n / Threads % 2 == 0 ? InteractionTypes.UserPrompt : InteractionTypes.AiResponse, CreatedDateTime = _created,
                        Body = new AiInteractionBody { ContentType = "text", Content = "Contoso synthetic message Καλημέρα " + n }
                    }).ToArray()
                });
        }

        private sealed class Phrases : IInteractionCognitiveEnricher
        {
            public bool IsEnabled => true;
            public Task<int> EnrichAsync(IReadOnlyList<InteractionStats> stats, IReadOnlyList<string> bodies)
            {
                foreach (var s in stats.Where(s => s.InteractionType == InteractionTypes.UserPrompt)) s.KeyPhrases = new List<string> { "contoso synthetic phrase" };
                return Task.FromResult(stats.Count);
            }
        }

        private sealed class Classifier : IPromptCategoryBackend
        {
            public Task<PromptCategoryBatchResult> ClassifyAsync(PromptCategoryConfiguration taxonomy, IReadOnlyList<string> prompts, CancellationToken cancellationToken) =>
                Task.FromResult(new PromptCategoryBatchResult { Categories = prompts.Select(_ => "meeting-summary").ToArray() });
        }

        private sealed class Summariser : IResponseSummaryBackend
        {
            public Task<ResponseSummaryResult> SummariseAsync(string text, CancellationToken cancellationToken) =>
                Task.FromResult(new ResponseSummaryResult { Summary = "Contoso synthetic summary." });
        }

        private sealed class Pilot : IPilotGroupMemberResolver
        {
            private readonly string _upn;
            public Pilot(string upn) { _upn = upn; }
            public Task<PilotGroupResolution> GetMemberUpnsAsync(UserGroupsFilterModel filter) =>
                Task.FromResult(new PilotGroupResolution(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _upn }));
        }

        #endregion
    }
}
