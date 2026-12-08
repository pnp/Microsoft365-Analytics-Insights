using Common.Entities.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Tests.UnitTests
{
    /// <summary>
    /// Covers <see cref="IndexAgentProfileLookups"/>, which widens <c>IX_agent_id</c> on <c>dbo.copilot_chats</c> and
    /// indexes the Copilot Studio credit ledger for the agent profile's single-agent reads.
    /// </summary>
    /// <remarks>
    /// The tables are created exactly as the migration chain leaves them before this migration: the EF foreign-key
    /// index <c>IX_agent_id</c> on the agent alone, the time-stamp index the importer's turn pairing reads, and the EF
    /// model's UNIQUE <c>IX_usage_date_dimension_hash</c> on the ledger.
    /// </remarks>
    [TestClass]
    public class IndexAgentProfileLookupsMigrationTests
    {
        private const string Chats = "copilot_chats";
        private const string Ledger = "copilot_studio_credit_daily";
        private const string AgentIndex = "IX_agent_id";
        private const string LedgerAgentIndex = "IX_copilot_studio_credit_daily_agent_id_usage_date";
        private const string LedgerUniqueIndex = "IX_usage_date_dimension_hash";
        private const string MigrationId = "202612041400001_IndexAgentProfileLookups";
        private const string PredecessorId = "202610230900001_AddCopilotCostPreview";

        private const string PriorSchemaSql = @"
CREATE TABLE dbo.copilot_agents (id int IDENTITY(1,1) NOT NULL CONSTRAINT [PK_dbo.copilot_agents] PRIMARY KEY);
CREATE TABLE dbo.copilot_chats (
    event_id uniqueidentifier NOT NULL CONSTRAINT [PK_dbo.copilot_chats] PRIMARY KEY,
    agent_id int NULL CONSTRAINT [FK_dbo.copilot_chats_dbo.copilot_agents_agent_id] REFERENCES dbo.copilot_agents (id),
    app_host nvarchar(max) NULL,
    user_id int NULL,
    time_stamp datetime NULL);
CREATE INDEX [IX_agent_id] ON dbo.copilot_chats (agent_id);
CREATE INDEX [IX_copilot_chats_time_stamp_user_id] ON dbo.copilot_chats (time_stamp, user_id) INCLUDE (app_host, agent_id);
CREATE TABLE dbo.copilot_studio_credit_daily (
    id int IDENTITY(1,1) NOT NULL CONSTRAINT [PK_dbo.copilot_studio_credit_daily] PRIMARY KEY,
    usage_date datetime NOT NULL,
    environment_id nvarchar(200) NULL,
    environment_name nvarchar(255) NULL,
    agent_id nvarchar(200) NULL,
    agent_name nvarchar(255) NULL,
    billed_credits decimal(18, 6) NOT NULL,
    distinct_users int NULL,
    dimension_hash nvarchar(64) NOT NULL);
CREATE UNIQUE INDEX [IX_usage_date_dimension_hash] ON dbo.copilot_studio_credit_daily (usage_date, dimension_hash);";

        private const string MigrationHistorySql = @"
CREATE TABLE dbo.__MigrationHistory (
    MigrationId nvarchar(150) NOT NULL, ContextKey nvarchar(300) NOT NULL, Model varbinary(max) NOT NULL,
    ProductVersion nvarchar(32) NOT NULL,
    CONSTRAINT [PK_dbo.__MigrationHistory] PRIMARY KEY (MigrationId, ContextKey));";

        private static ScratchDatabase CreatePriorSchema(string purpose)
        {
            var db = ScratchDatabase.Create(purpose);
            try
            {
                db.Execute(PriorSchemaSql);
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        private static void AssertWidenedAgentIndex(ScratchDatabase db)
        {
            Assert.IsTrue(db.IndexHasColumn(Chats, AgentIndex, "agent_id", 1, false), "agent_id must lead, so the foreign key and every agent seek keep it.");
            Assert.IsTrue(db.IndexHasColumn(Chats, AgentIndex, "time_stamp", 2, false), "time_stamp must be the second key, so one agent's window is a range seek.");
            Assert.IsTrue(db.IndexHasColumn(Chats, AgentIndex, "user_id", 0, true), "user_id must be included, or the profile looks up every interaction.");
            Assert.IsTrue(db.IndexHasColumn(Chats, AgentIndex, "app_host", 0, true), "app_host must be included, for the maker-testing filter.");
            Assert.AreEqual(4, db.IndexColumnCount(Chats, AgentIndex), "IX_agent_id should be exactly (agent_id, time_stamp) INCLUDE (user_id, app_host).");
            Assert.AreEqual(2, db.NonClusteredIndexCount(Chats), "IX_agent_id must be widened in place, not joined by a second agent index on an insert-heavy table.");
        }

        private static void AssertLedgerAgentIndex(ScratchDatabase db)
        {
            Assert.IsTrue(db.IndexHasColumn(Ledger, LedgerAgentIndex, "agent_id", 1, false));
            Assert.IsTrue(db.IndexHasColumn(Ledger, LedgerAgentIndex, "usage_date", 2, false));
            foreach (var column in new[] { "environment_id", "environment_name", "billed_credits", "distinct_users" })
            {
                Assert.IsTrue(db.IndexHasColumn(Ledger, LedgerAgentIndex, column, 0, true), $"[{column}] must be included, so the agent's credit lines need no lookups.");
            }
            Assert.AreEqual(6, db.IndexColumnCount(Ledger, LedgerAgentIndex));
        }

        private static void AssertWidenedUniqueIndex(ScratchDatabase db)
        {
            Assert.IsTrue(db.IndexHasColumn(Ledger, LedgerUniqueIndex, "usage_date", 1, false));
            Assert.IsTrue(db.IndexHasColumn(Ledger, LedgerUniqueIndex, "dimension_hash", 2, false));
            Assert.IsTrue(db.IndexHasColumn(Ledger, LedgerUniqueIndex, "distinct_users", 0, true), "distinct_users must be included, so the withheld-month check reads the index alone.");
            Assert.AreEqual(3, db.IndexColumnCount(Ledger, LedgerUniqueIndex));
            Assert.AreEqual(true, db.Scalar("SELECT is_unique FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.copilot_studio_credit_daily') AND name = N'IX_usage_date_dimension_hash';"),
                "The ledger's de-duplication index must stay UNIQUE.");
        }

        [TestMethod]
        public void UpSql_WidensBothExistingIndexesInPlaceAndAddsTheLedgerAgentIndex()
        {
            using (var db = CreatePriorSchema("AgentProfileIx"))
            {
                Assert.AreEqual(1, db.IndexColumnCount(Chats, AgentIndex), "Precondition: the EF foreign-key index on the agent alone.");

                db.Execute(IndexAgentProfileLookups.Up_Sql);

                AssertWidenedAgentIndex(db);
                AssertLedgerAgentIndex(db);
                AssertWidenedUniqueIndex(db);
            }
        }

        /// <summary>
        /// A re-run must recognise every index as already done and rebuild nothing: on a large tenant a needless
        /// rebuild of <c>IX_agent_id</c> reads the whole of <c>copilot_chats</c> again.
        /// </summary>
        [TestMethod]
        public void UpSql_ReRunRecognisesEveryIndexAndRebuildsNothing()
        {
            using (var db = CreatePriorSchema("AgentProfileIxRerun"))
            {
                var first = RunCapturingMessages(db, IndexAgentProfileLookups.Up_Sql);
                StringAssert.Contains(first, "widening [IX_agent_id]");
                StringAssert.Contains(first, "creating [" + LedgerAgentIndex + "]");
                StringAssert.Contains(first, "widening [IX_usage_date_dimension_hash]");
                Assert.IsFalse(first.Contains("WARNING"), "The model's unique index is there and unique: " + first);

                var second = RunCapturingMessages(db, IndexAgentProfileLookups.Up_Sql);
                Assert.AreEqual(3, Regex.Matches(second, "already has this shape; skipping").Count, second);
                Assert.IsFalse(second.Contains("widening") || second.Contains("creating"), second);

                AssertWidenedAgentIndex(db);
                AssertLedgerAgentIndex(db);
                AssertWidenedUniqueIndex(db);
            }
        }

        /// <summary>
        /// A missing foreign-key index is recreated in its new shape, but a missing UNIQUE index is not: it belongs to
        /// the EF model, and creating a unique index can fail on rows that are already there.
        /// </summary>
        [TestMethod]
        public void UpSql_CreatesAMissingAgentIndexButNeverRecreatesTheUniqueLedgerIndex()
        {
            using (var db = CreatePriorSchema("AgentProfileIxMissing"))
            {
                db.Execute("DROP INDEX [IX_agent_id] ON dbo.copilot_chats; DROP INDEX [IX_usage_date_dimension_hash] ON dbo.copilot_studio_credit_daily;");

                db.Execute(IndexAgentProfileLookups.Up_Sql);

                AssertWidenedAgentIndex(db);
                AssertLedgerAgentIndex(db);
                Assert.IsFalse(db.IndexExists(Ledger, LedgerUniqueIndex), "The migration must not recreate the EF model's unique index.");
            }
        }

        /// <summary>
        /// The EF model expects <c>IX_usage_date_dimension_hash</c> to be UNIQUE, and the migration neither creates it nor
        /// makes it unique, so it warns - informational, never an error - and carries on.
        /// </summary>
        [TestMethod]
        public void UpSql_WarnsWhenTheUniqueLedgerIndexIsNotUniqueOrMissing_AndCarriesOn()
        {
            using (var db = CreatePriorSchema("AgentProfileIxWarn"))
            {
                db.Execute("DROP INDEX [IX_usage_date_dimension_hash] ON dbo.copilot_studio_credit_daily;"
                    + " CREATE INDEX [IX_usage_date_dimension_hash] ON dbo.copilot_studio_credit_daily (usage_date, dimension_hash);");

                var notUnique = RunCapturingMessages(db, IndexAgentProfileLookups.Up_Sql);

                StringAssert.Contains(notUnique, "WARNING - [IX_usage_date_dimension_hash] on copilot_studio_credit_daily is not UNIQUE");
                StringAssert.Contains(notUnique, "expects a UNIQUE index on (usage_date, dimension_hash)");
                StringAssert.Contains(notUnique, "GROUP BY usage_date, dimension_hash HAVING COUNT(*) > 1");
                Assert.IsTrue(db.IndexHasColumn(Ledger, LedgerUniqueIndex, "distinct_users", 0, true), "It is still widened.");
                Assert.AreEqual(false, db.Scalar("SELECT is_unique FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.copilot_studio_credit_daily') AND name = N'IX_usage_date_dimension_hash';"),
                    "Uniqueness is never changed.");
                AssertWidenedAgentIndex(db);
                AssertLedgerAgentIndex(db);

                db.Execute("DROP INDEX [IX_usage_date_dimension_hash] ON dbo.copilot_studio_credit_daily;");
                var missing = RunCapturingMessages(db, IndexAgentProfileLookups.Up_Sql);

                StringAssert.Contains(missing, "WARNING - [IX_usage_date_dimension_hash] on copilot_studio_credit_daily is missing");
                Assert.IsFalse(db.IndexExists(Ledger, LedgerUniqueIndex));
            }
        }

        /// <summary>
        /// Earlier migrations always create the tables the two required builds need, so a missing one is drift. The Up
        /// must stop with an error naming it, before it changes anything, rather than skip the build and let the
        /// installer record the migration without its index.
        /// </summary>
        [TestMethod]
        public void UpSql_FailsOnAMissingTable_NamingIt_AndChangesNothing()
        {
            using (var db = ScratchDatabase.Create("AgentProfileIxBare"))
            {
                var bare = Assert.ThrowsException<SqlException>(() => db.Execute(IndexAgentProfileLookups.Up_Sql));

                StringAssert.Contains(bare.Message, "FAILED - [IX_agent_id] needs table dbo.copilot_chats, which does not exist");
                StringAssert.Contains(bare.Message, "drifted from the migration chain");
                Assert.IsNull(db.Scalar("SELECT OBJECT_ID(N'dbo.copilot_chats');"));
            }

            using (var db = CreatePriorSchema("AgentProfileIxNoLedger"))
            {
                db.Execute("DROP TABLE dbo.copilot_studio_credit_daily;");

                var noLedger = Assert.ThrowsException<SqlException>(() => db.Execute(IndexAgentProfileLookups.Up_Sql));

                StringAssert.Contains(noLedger.Message, "[" + LedgerAgentIndex + "] needs table dbo.copilot_studio_credit_daily, which does not exist");
                StringAssert.Contains(noLedger.Message, "Nothing has been changed and this migration is not recorded");
                Assert.AreEqual(1, db.IndexColumnCount(Chats, AgentIndex),
                    "IX_agent_id is built first: the check must run before any build, or a failed upgrade leaves it half done.");
            }
        }

        /// <summary>
        /// The same for a missing column: the error names the index and the column, and nothing is changed - not even
        /// <c>IX_agent_id</c>, which is built before the ledger's index.
        /// </summary>
        [TestMethod]
        public void UpSql_FailsOnAMissingRequiredColumn_BeforeChangingAnything()
        {
            using (var db = CreatePriorSchema("AgentProfileIxNoColumn"))
            {
                db.Execute("ALTER TABLE dbo.copilot_studio_credit_daily DROP COLUMN environment_name;");

                var error = Assert.ThrowsException<SqlException>(() => db.Execute(IndexAgentProfileLookups.Up_Sql));

                StringAssert.Contains(error.Message, "FAILED - [" + LedgerAgentIndex + "] needs column(s) [environment_name] of dbo.copilot_studio_credit_daily");
                StringAssert.Contains(error.Message, "drifted from the migration chain");
                Assert.AreEqual(16, error.Class, "Severity 16, so the installer's ExecuteNonQuery throws and EF records nothing.");
                Assert.AreEqual(1, db.IndexColumnCount(Chats, AgentIndex), "Nothing may be changed before the check passes.");
                Assert.IsFalse(db.IndexExists(Ledger, LedgerAgentIndex));
                Assert.AreEqual(2, db.IndexColumnCount(Ledger, LedgerUniqueIndex));
            }
        }

        /// <summary>
        /// The EF model's unique ledger index is never recreated, so a column only it uses being missing is still only
        /// skipped with a message, and the two required builds carry on.
        /// </summary>
        [TestMethod]
        public void UpSql_StillOnlySkipsTheUniqueLedgerIndex_WhenAColumnOnlyItUsesIsMissing()
        {
            using (var db = CreatePriorSchema("AgentProfileIxNoHash"))
            {
                db.Execute("DROP INDEX [IX_usage_date_dimension_hash] ON dbo.copilot_studio_credit_daily;");
                db.Execute("ALTER TABLE dbo.copilot_studio_credit_daily DROP COLUMN dimension_hash;");

                var messages = RunCapturingMessages(db, IndexAgentProfileLookups.Up_Sql);

                StringAssert.Contains(messages, "WARNING - [IX_usage_date_dimension_hash] on copilot_studio_credit_daily is missing");
                StringAssert.Contains(messages, "is missing a column [IX_usage_date_dimension_hash] needs; skipping it.");
                Assert.IsFalse(messages.Contains("FAILED"), messages);
                AssertWidenedAgentIndex(db);
                AssertLedgerAgentIndex(db);
            }
        }

        /// <summary>
        /// Through Entity Framework, as the installer runs it: a drifted database fails the upgrade and the migration is
        /// not recorded, so it runs again once the missing column is restored.
        /// </summary>
        [TestMethod]
        public void Migrator_DoesNotRecordTheMigration_OnADriftedDatabase_AndAppliesItOnceTheColumnIsBack()
        {
            using (var db = ScratchDatabase.Create("AgentProfileIxDrift"))
            {
                var migrator = new System.Data.Entity.Migrations.DbMigrator(new Configuration
                {
                    TargetDatabase = new System.Data.Entity.Infrastructure.DbConnectionInfo(db.ConnectionString, "Microsoft.Data.SqlClient")
                });
                migrator.Update(PredecessorId);
                var chatIndexes = db.NonClusteredIndexCount(Chats);
                db.Execute("ALTER TABLE dbo.copilot_studio_credit_daily DROP COLUMN environment_name;");

                var failure = Assert.ThrowsException<SqlException>(() =>
                {
                    try
                    {
                        migrator.Update(MigrationId);
                    }
                    catch (Exception e) when (!(e is SqlException) && InnerSqlException(e) != null)
                    {
                        throw InnerSqlException(e);
                    }
                });

                StringAssert.Contains(failure.Message, "[environment_name] of dbo.copilot_studio_credit_daily");
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId + "';"),
                    "EF must not record a migration whose Up failed, or it never runs it again.");
                Assert.AreEqual(1, db.IndexColumnCount(Chats, AgentIndex));

                db.Execute("ALTER TABLE dbo.copilot_studio_credit_daily ADD environment_name nvarchar(255) NULL;");
                migrator.Update(MigrationId);

                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId + "';"));
                Assert.IsTrue(db.IndexHasColumn(Chats, AgentIndex, "time_stamp", 2, false));
                Assert.AreEqual(4, db.IndexColumnCount(Chats, AgentIndex), "IX_agent_id should be exactly (agent_id, time_stamp) INCLUDE (user_id, app_host).");
                Assert.AreEqual(chatIndexes, db.NonClusteredIndexCount(Chats), "Widened in place, not joined by another index.");
                AssertLedgerAgentIndex(db);
            }
        }

        private static SqlException InnerSqlException(Exception e)
        {
            for (var current = e; current != null; current = current.InnerException)
            {
                if (current is SqlException sql) return sql;
            }
            return null;
        }

        [TestMethod]
        public void DownSql_RestoresTheModelShapesAndUpRoundTrips()
        {
            using (var db = CreatePriorSchema("AgentProfileIxDown"))
            {
                db.Execute(IndexAgentProfileLookups.Up_Sql);
                db.Execute(IndexAgentProfileLookups.Down_Sql);

                Assert.AreEqual(1, db.IndexColumnCount(Chats, AgentIndex), "IX_agent_id is the foreign key's index: Down narrows it back, never drops it.");
                Assert.IsTrue(db.IndexHasColumn(Chats, AgentIndex, "agent_id", 1, false));
                Assert.IsFalse(db.IndexExists(Ledger, LedgerAgentIndex));
                Assert.AreEqual(2, db.IndexColumnCount(Ledger, LedgerUniqueIndex));
                Assert.AreEqual(true, db.Scalar("SELECT is_unique FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.copilot_studio_credit_daily') AND name = N'IX_usage_date_dimension_hash';"));

                db.Execute(IndexAgentProfileLookups.Up_Sql);
                AssertWidenedAgentIndex(db);
                AssertLedgerAgentIndex(db);
                AssertWidenedUniqueIndex(db);
            }
        }

        #region Manual upgrade script

        /// <summary>
        /// The by-hand script applies the indexes from the prior state, stamps <c>__MigrationHistory</c> once with the
        /// predecessor's model, and is a no-op on a second run. Run with <c>QUOTED_IDENTIFIER OFF</c>, as sqlcmd runs it.
        /// </summary>
        [TestMethod]
        public void ManualScript_AppliesStampsFromThePredecessorAndReRunsAsANoOp()
        {
            using (var db = CreatePriorSchema("AgentProfileIxManual"))
            {
                db.Execute(MigrationHistorySql);
                db.Execute("INSERT dbo.__MigrationHistory VALUES (N'" + PredecessorId + "', N'SyntheticContext', 0x010203, N'6.5.2');");

                db.ExecuteScript(ManualScript(), quotedIdentifierOn: false);
                db.ExecuteScript(ManualScript(), quotedIdentifierOn: false);

                AssertWidenedAgentIndex(db);
                AssertLedgerAgentIndex(db);
                AssertWidenedUniqueIndex(db);
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId
                    + "' AND ContextKey = N'SyntheticContext' AND Model = 0x010203 AND ProductVersion = N'6.5.2';"),
                    "The script must stamp exactly once, copying the predecessor's row.");
            }
        }

        /// <summary>
        /// Out of order, the script must change nothing and say it did not stamp.
        /// </summary>
        [TestMethod]
        public void ManualScript_WithoutThePredecessorChangesNothingAndSaysNotStamped()
        {
            using (var db = CreatePriorSchema("AgentProfileIxOrder"))
            {
                db.Execute(MigrationHistorySql);

                var error = Assert.ThrowsException<SqlException>(() => db.ExecuteScript(ManualScript(), quotedIdentifierOn: false));

                StringAssert.Contains(error.Message, "NOT stamped");
                StringAssert.Contains(error.Message, PredecessorId);
                Assert.AreEqual(1, db.IndexColumnCount(Chats, AgentIndex), "Nothing may be changed before the predecessor is stamped.");
                Assert.IsFalse(db.IndexExists(Ledger, LedgerAgentIndex));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory;"));
            }
        }

        /// <summary>
        /// Stamped without its predecessor - a state only a hand edit of <c>__MigrationHistory</c> makes - the script must
        /// still stop before it changes anything. Run across its GO batches as sqlcmd and SSMS run it, carrying on past the
        /// failed one, it must also leave the session as it found it.
        /// </summary>
        [TestMethod]
        public void ManualScript_StampedWithoutThePredecessor_StillStops_AndLeavesTheSessionUsable()
        {
            using (var db = CreatePriorSchema("AgentProfileIxOwnStamp"))
            {
                db.Execute(MigrationHistorySql);
                db.Execute("INSERT dbo.__MigrationHistory VALUES (N'" + MigrationId + "', N'SyntheticContext', 0x010203, N'6.5.2');");

                var run = RunLikeSqlcmd(db, ManualScript());

                StringAssert.Contains(run.Errors, "NOT stamped");
                StringAssert.Contains(run.Errors, PredecessorId);
                Assert.IsTrue(run.LaterStatementRan, "The script's last SET NOEXEC OFF must restore the session, so a later statement runs.");
                Assert.AreEqual(1, db.IndexColumnCount(Chats, AgentIndex), "Nothing may be changed before the predecessor is stamped.");
                Assert.IsFalse(db.IndexExists(Ledger, LedgerAgentIndex));
                Assert.AreEqual(2, db.IndexColumnCount(Ledger, LedgerUniqueIndex));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory;"), "Only the hand-made row.");
            }
        }

        /// <summary>
        /// On a drifted database the script must say why it failed and not stamp, as the installer's path does not, and
        /// run as sqlcmd runs it, it must still leave the session usable.
        /// </summary>
        [TestMethod]
        public void ManualScript_OnADriftedDatabase_FailsNamingTheColumn_DoesNotStamp_AndLeavesTheSessionUsable()
        {
            using (var db = CreatePriorSchema("AgentProfileIxManualDrift"))
            {
                db.Execute(MigrationHistorySql);
                db.Execute("INSERT dbo.__MigrationHistory VALUES (N'" + PredecessorId + "', N'SyntheticContext', 0x010203, N'6.5.2');");
                db.Execute("ALTER TABLE dbo.copilot_studio_credit_daily DROP COLUMN environment_name;");

                var run = RunLikeSqlcmd(db, ManualScript());

                StringAssert.Contains(run.Errors, "needs column(s) [environment_name] of dbo.copilot_studio_credit_daily");
                StringAssert.Contains(run.Errors, "drifted from the migration chain");
                StringAssert.Contains(run.Errors, "NOT stamped");
                Assert.IsTrue(run.LaterStatementRan, "The script's last SET NOEXEC OFF must restore the session, so a later statement runs.");
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId + "';"));
                Assert.AreEqual(1, db.IndexColumnCount(Chats, AgentIndex), "Nothing may be changed on a drifted database.");
            }
        }

        /// <summary>
        /// The stamp holds back when an index has more key columns than its shape, as the migration's own test of
        /// "current" does: an <c>IX_agent_id</c> with an extra key column is not the widened index.
        /// </summary>
        [TestMethod]
        public void ManualScript_DoesNotStamp_AnAgentIndexWithAnExtraKeyColumn()
        {
            using (var db = CreatePriorSchema("AgentProfileIxExtraKey"))
            {
                db.Execute(MigrationHistorySql);
                db.Execute("INSERT dbo.__MigrationHistory VALUES (N'" + PredecessorId + "', N'SyntheticContext', 0x010203, N'6.5.2');");
                db.Execute(IndexAgentProfileLookups.Up_Sql);
                db.Execute("ALTER TABLE dbo.copilot_chats ADD extra_key int NULL;");
                db.Execute("CREATE INDEX [IX_agent_id] ON dbo.copilot_chats (agent_id, time_stamp, extra_key) INCLUDE (user_id, app_host) WITH (DROP_EXISTING = ON);");
                var stampBatch = StampBatch();

                var error = Assert.ThrowsException<SqlException>(() => db.ExecuteScript(stampBatch, quotedIdentifierOn: false));

                StringAssert.Contains(error.Message, "NOT stamped");
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId + "';"));

                db.Execute("CREATE INDEX [IX_agent_id] ON dbo.copilot_chats (agent_id, time_stamp) INCLUDE (user_id, app_host) WITH (DROP_EXISTING = ON);");
                db.ExecuteScript(stampBatch, quotedIdentifierOn: false);
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId + "';"),
                    "With exactly its key columns, the same batch stamps.");
            }
        }

        /// <summary>
        /// The stamp batch checks the predecessor before it says "already stamped", so a stamp of this migration never hides
        /// a missing predecessor, even when the batch runs on its own, without the pre-flight.
        /// </summary>
        [TestMethod]
        public void ManualScript_StampBatch_RefusesAMissingPredecessor_BeforeSayingAlreadyStamped()
        {
            using (var db = CreatePriorSchema("AgentProfileIxStampOrder"))
            {
                db.Execute(MigrationHistorySql);
                db.Execute(IndexAgentProfileLookups.Up_Sql);
                db.Execute("INSERT dbo.__MigrationHistory VALUES (N'" + MigrationId + "', N'SyntheticContext', 0x010203, N'6.5.2');");

                var error = Assert.ThrowsException<SqlException>(() => db.ExecuteScript(StampBatch(), quotedIdentifierOn: false));

                StringAssert.Contains(error.Message, "NOT stamped");
                StringAssert.Contains(error.Message, PredecessorId);
                Assert.IsFalse(error.Message.Contains("already stamped"), error.Message);
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory;"), "Only the hand-made row.");
            }
        }

        /// <summary>
        /// sqlcmd and SSMS carry on past a failed batch, so the pre-flight must turn <c>NOEXEC</c> on, and the script
        /// must turn it off again at the very end.
        /// </summary>
        [TestMethod]
        public void ManualScript_StopsWithNoExecAndRestoresTheSession()
        {
            var script = ManualScript().Replace("\r\n", "\n");
            var upSql = IndexAgentProfileLookups.Up_Sql.Replace("\r\n", "\n").Trim();
            var preflight = script.Substring(0, script.IndexOf(upSql, StringComparison.Ordinal));

            StringAssert.Contains(preflight, "SET NOEXEC ON;");
            StringAssert.Contains(preflight, PredecessorId);
            StringAssert.Contains(preflight, "SET IMPLICIT_TRANSACTIONS OFF;");
            Assert.IsTrue(script.TrimEnd().EndsWith("SET NOEXEC OFF;", StringComparison.Ordinal), "The script must end by restoring the session.");
        }

        /// <summary>
        /// Each index build commits on its own, so inside a caller's open transaction - an explicit one, or one SSMS opened
        /// because IMPLICIT_TRANSACTIONS is on - the builds would hold their locks until it ended and roll back with it. The
        /// script must refuse to start, change nothing and leave the transaction to its owner, as the next script does (B-F2).
        /// </summary>
        [TestMethod]
        public void ManualScript_InsideAnOpenTransactionChangesNothingAndLeavesTheTransactionToItsOwner()
        {
            using (var db = CreatePriorSchema("AgentProfileIxOpenTran"))
            {
                db.Execute(MigrationHistorySql);
                db.Execute("INSERT dbo.__MigrationHistory VALUES (N'" + PredecessorId + "', N'SyntheticContext', 0x010203, N'6.5.2');");

                foreach (var opening in new[] { "BEGIN TRANSACTION;", "SET IMPLICIT_TRANSACTIONS ON; SELECT COUNT(*) FROM dbo.copilot_chats;" })
                {
                    // Without MARS, like SSMS and sqlcmd: under MARS the server rolls back a transaction that a batch opened
                    // when that batch ends, so the caller's transaction would be gone before the script ran.
                    var unpooled = new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false, MultipleActiveResultSets = false };
                    using (var connection = new SqlConnection(unpooled.ConnectionString))
                    {
                        connection.Open();
                        Execute(connection, opening);
                        Assert.AreEqual(1, Convert.ToInt32(Scalar(connection, "SELECT @@TRANCOUNT;")), opening);

                        var run = RunLikeSqlcmd(connection, ManualScript());

                        StringAssert.Contains(run.Errors, "run this script outside a transaction", opening);
                        StringAssert.Contains(run.Errors, "NOT stamped", opening);
                        Assert.IsTrue(run.LaterStatementRan, opening + ": the script's last SET NOEXEC OFF must restore the session.");
                        Assert.AreEqual(1, Convert.ToInt32(Scalar(connection, "SELECT @@TRANCOUNT;")),
                            opening + ": the caller's transaction is still open, for the caller to end.");
                        // On the caller's connection: another would wait for the caller's locks.
                        Assert.AreEqual(1, Convert.ToInt32(Scalar(connection, AgentIndexKeyColumnsSql)), opening + ": nothing may be changed inside the caller's transaction.");
                        Assert.AreEqual(0, Convert.ToInt32(Scalar(connection,
                            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo." + Ledger + "') AND name = N'" + LedgerAgentIndex + "';")), opening);
                        Assert.AreEqual(0, Convert.ToInt32(Scalar(connection,
                            "SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId + "';")), opening);
                        Execute(connection, "ROLLBACK;");
                    }

                    Assert.AreEqual(1, db.IndexColumnCount(Chats, AgentIndex), opening);
                    Assert.IsFalse(db.IndexExists(Ledger, LedgerAgentIndex), opening);
                    Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId + "';"), opening);
                }
            }
        }

        private const string AgentIndexKeyColumnsSql =
            "SELECT COUNT(*) FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id "
            + "WHERE i.object_id = OBJECT_ID(N'dbo." + Chats + "') AND i.name = N'" + AgentIndex + "' AND ic.is_included_column = 0;";

        /// <summary>
        /// The check for an open transaction is a batch of its own, which names no table. A batch that names a table has to
        /// lock it to compile, so in a session with a lock time-out, another session's unfinished schema change on
        /// <c>__MigrationHistory</c> fails the next batch before any of its checks runs. Had the transaction check been in
        /// that batch, the index builds would have run inside the caller's transaction.
        /// </summary>
        [TestMethod]
        public void ManualScript_InsideAnOpenTransaction_WhileAnotherSessionChangesTheHistory_StillChangesNothing()
        {
            using (var db = CreatePriorSchema("AgentProfileIxTranLocked"))
            {
                db.Execute(MigrationHistorySql);
                db.Execute("INSERT dbo.__MigrationHistory VALUES (N'" + PredecessorId + "', N'SyntheticContext', 0x010203, N'6.5.2');");

                // Without MARS, like SSMS and sqlcmd, and unpooled, so that closing either connection ends its transaction.
                var unpooled = new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false, MultipleActiveResultSets = false }.ConnectionString;
                using (var connection = new SqlConnection(unpooled))
                using (var holder = new SqlConnection(unpooled))
                {
                    connection.Open();
                    Execute(connection, "BEGIN TRANSACTION; INSERT dbo.copilot_agents DEFAULT VALUES; SET LOCK_TIMEOUT 250;");
                    holder.Open();
                    (string Errors, bool LaterStatementRan) run;
                    using (var change = holder.BeginTransaction())
                    {
                        using (var alter = new SqlCommand("ALTER TABLE dbo.__MigrationHistory ADD held_by_another_session int NULL;", holder, change))
                        {
                            alter.ExecuteNonQuery();
                        }

                        // The time-out is a safety net only: no batch of the script should wait that long.
                        run = RunLikeSqlcmd(connection, ManualScript(), commandTimeout: 60);
                        change.Rollback();
                    }

                    StringAssert.Contains(run.Errors, "run this script outside a transaction");
                    StringAssert.Contains(run.Errors, "NOT stamped");
                    Assert.IsTrue(run.LaterStatementRan, "The script's last SET NOEXEC OFF must restore the session. " + run.Errors);
                    Assert.AreEqual(1, Convert.ToInt32(Scalar(connection, "SELECT @@TRANCOUNT;")),
                        "The caller's transaction is still open, for the caller to end. " + run.Errors);
                    Assert.AreEqual(1, Convert.ToInt32(Scalar(connection, "SELECT COUNT(*) FROM dbo.copilot_agents;")),
                        "The caller's own change is still pending in it. " + run.Errors);
                    // On the caller's connection: another would wait for the caller's locks.
                    Assert.AreEqual(1, Convert.ToInt32(Scalar(connection, AgentIndexKeyColumnsSql)),
                        "Nothing may be changed inside the caller's transaction. " + run.Errors);
                    Assert.AreEqual(0, Convert.ToInt32(Scalar(connection,
                        "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo." + Ledger + "') AND name = N'" + LedgerAgentIndex + "';")), run.Errors);
                    Execute(connection, "ROLLBACK;");
                }

                Assert.AreEqual(1, db.IndexColumnCount(Chats, AgentIndex));
                Assert.IsFalse(db.IndexExists(Ledger, LedgerAgentIndex));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId + "';"));

                db.ExecuteScript(ManualScript(), quotedIdentifierOn: false);

                Assert.AreEqual(4, db.IndexColumnCount(Chats, AgentIndex), "Outside a transaction, with the history free, the script runs.");
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'" + MigrationId + "';"));
            }
        }

        private static void Execute(SqlConnection connection, string sql)
        {
            using (var command = new SqlCommand(sql, connection))
            {
                command.ExecuteNonQuery();
            }
        }

        private static object Scalar(SqlConnection connection, string sql)
        {
            using (var command = new SqlCommand(sql, connection))
            {
                return command.ExecuteScalar();
            }
        }

        private static string RunCapturingMessages(ScratchDatabase db, string sql)
        {
            var messages = new StringBuilder();
            using (var connection = new SqlConnection(db.ConnectionString))
            {
                connection.InfoMessage += (sender, e) => messages.AppendLine(e.Message);
                connection.Open();
                using (var command = new SqlCommand(sql, connection) { CommandTimeout = 0 })
                {
                    command.ExecuteNonQuery();
                }
            }
            return messages.ToString();
        }

        /// <summary>
        /// Runs a GO-separated script as sqlcmd and SSMS do: one connection, batch by batch, <c>QUOTED_IDENTIFIER</c> OFF,
        /// carrying on past a batch that fails. Then runs one more statement on the same connection, which only returns its
        /// value when <c>NOEXEC</c> is off.
        /// </summary>
        private static (string Errors, bool LaterStatementRan) RunLikeSqlcmd(ScratchDatabase db, string script)
        {
            using (var connection = new SqlConnection(db.ConnectionString))
            {
                connection.Open();
                return RunLikeSqlcmd(connection, script);
            }
        }

        /// <summary><see cref="RunLikeSqlcmd(ScratchDatabase, string)"/> on a connection the caller opened, in whatever
        /// state the caller left it.</summary>
        private static (string Errors, bool LaterStatementRan) RunLikeSqlcmd(SqlConnection connection, string script) =>
            RunLikeSqlcmd(connection, script, commandTimeout: 0);

        /// <summary><see cref="RunLikeSqlcmd(SqlConnection, string)"/> with a command time-out of
        /// <paramref name="commandTimeout"/> seconds for each batch (0 for none, as sqlcmd and SSMS have by default).</summary>
        private static (string Errors, bool LaterStatementRan) RunLikeSqlcmd(SqlConnection connection, string script, int commandTimeout)
        {
            var errors = new StringBuilder();
            using (var session = new SqlCommand("SET QUOTED_IDENTIFIER OFF;", connection))
            {
                session.ExecuteNonQuery();
            }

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
                catch (SqlException e)
                {
                    errors.AppendLine(e.Message);
                }
            }

            using (var later = new SqlCommand("SELECT 42;", connection))
            {
                return (errors.ToString(), Equals(later.ExecuteScalar(), 42));
            }
        }

        /// <summary>The manual script's batch with the guarded <c>__MigrationHistory</c> stamp.</summary>
        private static string StampBatch()
        {
            var batches = Regex.Split(ManualScript(), @"^[ \t]*GO[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return batches.Single(batch => batch.Contains("INSERT dbo.__MigrationHistory"));
        }

        private static string ManualScript() =>
            File.ReadAllText(Path.Combine(MigrationsDirectory(), MigrationId + ".manual.sql"));

        private static string MigrationsDirectory()
        {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null &&
                   !Directory.Exists(Path.Combine(directory.FullName, "Common", "Entities", "Migrations")))
            {
                directory = directory.Parent;
            }

            Assert.IsNotNull(directory, "Could not locate the Migrations directory from the test output folder.");
            return Path.Combine(directory.FullName, "Common", "Entities", "Migrations");
        }

        #endregion
    }
}
