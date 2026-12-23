using Common.Entities.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.Entity.Migrations.Infrastructure;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Tests.UnitTests
{
    [TestClass]
    [TestCategory("SqlIntegration")]
    public class TeamsScoredMessageCountMigrationTests
    {
        private const string PredecessorId = "202612161500001_ExplainConversationAppMatches";
        private static readonly IMigrationMetadata Migration = new AddTeamsScoredMessageCount();

        [TestMethod]
        public void ManualUpgrade_FromRealPredecessor_PreservesHistoryStampsNewModelAndReruns()
        {
            using (var db = ScratchDatabase.Create("TeamsScoredMessages"))
            {
                var migrator = new DbMigrator(new Configuration
                {
                    TargetDatabase = new DbConnectionInfo(db.ConnectionString, "Microsoft.Data.SqlClient"),
                });
                migrator.Update(PredecessorId);
                db.Execute(@"
INSERT dbo.teams (graph_id, [name], discovered, has_refresh_token)
VALUES (N'contoso-team', N'Contoso', '20260101', 1);
INSERT dbo.teams_channels (graph_id, [name], team_id)
SELECT N'contoso-channel', N'General', id FROM dbo.teams WHERE graph_id = N'contoso-team';
INSERT dbo.teams_channel_stats_log (chats_count, sentiment_score, [date], channel_id)
SELECT 30, 0.8, '20260101', id FROM dbo.teams_channels WHERE graph_id = N'contoso-channel';");

                AssertScriptSucceeds(db);
                Assert.AreEqual(1, db.Scalar(@"SELECT COUNT(*) FROM dbo.teams_channel_stats_log
WHERE chats_count = 30 AND sentiment_score = 0.8 AND scored_messages_count IS NULL;"));

                db.Execute(@"
INSERT dbo.teams_channel_stats_log (chats_count, sentiment_score, [date], channel_id, scored_messages_count)
SELECT 10, 0.0, '20260102', id, 1 FROM dbo.teams_channels WHERE graph_id = N'contoso-channel';");
                AssertScriptSucceeds(db);
                Assert.AreEqual(1, db.Scalar(@"SELECT COUNT(*) FROM dbo.teams_channel_stats_log
WHERE chats_count = 10 AND sentiment_score = 0.0 AND scored_messages_count = 1;"));

                Assert.AreEqual(1, db.Scalar($"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{Migration.Id}'"));
                var recordedModel = (byte[])db.Scalar($"SELECT Model FROM dbo.__MigrationHistory WHERE MigrationId = N'{Migration.Id}'");
                CollectionAssert.AreEqual(Convert.FromBase64String(Migration.Target), recordedModel,
                    "The manual stamp must contain the new EF model, not the predecessor's model.");
                var expectedHistory = migrator.GetDatabaseMigrations().Concat(migrator.GetPendingMigrations()).ToArray();
                migrator.Update();
                CollectionAssert.AreEquivalent(expectedHistory, migrator.GetDatabaseMigrations().ToArray(),
                    "The next EF upgrade should only append explicit successor migrations after the manual upgrade.");
            }
        }

        [TestMethod]
        public void ManualUpgrade_MissingPredecessor_PreventsDdlEvenIfClientContinuesAfterError()
        {
            using (var db = ScratchDatabase.Create("TeamsScoredMessagesGuard"))
            {
                db.Execute(@"
CREATE TABLE dbo.teams_channel_stats_log (id int NOT NULL PRIMARY KEY);
CREATE TABLE dbo.__MigrationHistory (MigrationId nvarchar(150) NOT NULL, ContextKey nvarchar(300) NOT NULL,
    Model varbinary(max) NOT NULL, ProductVersion nvarchar(32) NOT NULL);");
                var errors = RunManualScript(db);
                StringAssert.Contains(errors.Single().Message, "NOT stamped - apply " + PredecessorId + " first");
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM sys.columns WHERE name = N'scored_messages_count';"));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory;"));
            }
        }

        private static void AssertScriptSucceeds(ScratchDatabase db)
        {
            var errors = RunManualScript(db);
            Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors.Select(e => e.Message)));
        }

        private static List<SqlException> RunManualScript(ScratchDatabase db)
        {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "Common", "Entities", "Migrations")))
                directory = directory.Parent;
            Assert.IsNotNull(directory, "Run from a build within the AnalyticsEngine checkout.");

            var path = Path.Combine(directory.FullName, "Common", "Entities", "Migrations", Migration.Id + ".manual.sql");
            var errors = new List<SqlException>();
            using (var connection = new SqlConnection(db.ConnectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                // SSMS and sqlcmd (without -b) continue after a failing batch on the same connection.
                foreach (var batch in Regex.Split(File.ReadAllText(path), @"(?im)^[ \t]*GO[ \t]*\r?$"))
                {
                    command.CommandText = batch;
                    try { command.ExecuteNonQuery(); }
                    catch (SqlException ex) { errors.Add(ex); }
                }
            }
            return errors;
        }
    }
}
