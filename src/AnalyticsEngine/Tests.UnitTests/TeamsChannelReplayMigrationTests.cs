using Common.Entities.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.Entity.Migrations.Infrastructure;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;

namespace Tests.UnitTests
{
    [TestClass]
    [TestCategory("SqlIntegration")]
    public class TeamsChannelReplayMigrationTests
    {
        private const string PredecessorId = "202612182125001_PreserveConversationKeywordCandidates";
        private static readonly IMigrationMetadata Migration = new AddTeamsChannelReplayProtection();

        [TestMethod]
        public void ManualUpgrade_FromPredecessor_IsIdempotent_AndDownPreservesLegacyFacts()
        {
            using (var db = ScratchDatabase.Create("TeamsReplayMigration"))
            {
                var migrator = new DbMigrator(new Configuration
                {
                    TargetDatabase = new DbConnectionInfo(db.ConnectionString, "Microsoft.Data.SqlClient"),
                });
                migrator.Update(PredecessorId);
                db.Execute(@"
INSERT dbo.teams (graph_id, [name], discovered, has_refresh_token)
VALUES (N'contoso-team', N'Contoso', '20260101', 1);
INSERT dbo.teams_channels (graph_id, [name], team_id) VALUES (N'contoso-channel', N'General', CONVERT(int, SCOPE_IDENTITY()));
INSERT dbo.teams_channel_stats_log (chats_count, [date], channel_id) VALUES (2, '20260101', CONVERT(int, SCOPE_IDENTITY()));");

                var script = ReadManualScript();
                db.ExecuteScript(script, quotedIdentifierOn: false);
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.teams_channel_import_boundaries;"));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.teams_channel_import_items;"));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.teams_channel_reaction_import_items;"));
                db.Execute(@"
INSERT dbo.teams_channel_import_boundaries (channel_id)
SELECT id FROM dbo.teams_channels WHERE graph_id = N'contoso-channel';
INSERT dbo.teams_channel_import_items (channel_id, item_key)
SELECT channel_id, CONVERT(binary(32), 1) FROM dbo.teams_channel_import_boundaries;");
                db.ExecuteScript(script, quotedIdentifierOn: false);
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.teams_channel_import_items;"));
                Assert.AreEqual(1, db.Scalar($"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{Migration.Id}';"));
                // The script copies the predecessor's row, which EF compressed on this runtime. .NET and .NET Framework write
                // different gzip bytes for the same model, so compare what they contain.
                CollectionAssert.AreEqual(Decompress(Convert.FromBase64String(Migration.Target)),
                    Decompress((byte[])db.Scalar($"SELECT Model FROM dbo.__MigrationHistory WHERE MigrationId = N'{Migration.Id}';")));

                migrator.Update(PredecessorId);
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM sys.tables WHERE name IN (N'teams_channel_import_boundaries', N'teams_channel_import_items', N'teams_channel_reaction_import_items');"));
                Assert.AreEqual(2, db.Scalar("SELECT chats_count FROM dbo.teams_channel_stats_log;"));
            }
        }

        [TestMethod]
        public void ManualUpgrade_MissingPredecessor_StopsLaterBatchesEvenIfTheClientContinues()
        {
            using (var db = ScratchDatabase.Create("TeamsReplayGuard"))
            {
                db.Execute(@"
CREATE TABLE dbo.teams_channels (id int NOT NULL PRIMARY KEY);
CREATE TABLE dbo.__MigrationHistory (MigrationId nvarchar(150) NOT NULL, ContextKey nvarchar(300) NOT NULL,
    Model varbinary(max) NOT NULL, ProductVersion nvarchar(32) NOT NULL);");
                var errors = new List<SqlException>();
                using (var connection = new SqlConnection(db.ConnectionString))
                using (var command = connection.CreateCommand())
                {
                    connection.Open();
                    foreach (var batch in Regex.Split(ReadManualScript(), @"(?im)^[ \t]*GO[ \t]*\r?$").Where(s => !string.IsNullOrWhiteSpace(s)))
                    {
                        command.CommandText = batch;
                        try { command.ExecuteNonQuery(); }
                        catch (SqlException ex) { errors.Add(ex); }
                    }
                }
                StringAssert.Contains(errors.Single().Message, "NOT stamped - run " + PredecessorId + " first");
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM sys.tables WHERE name IN (N'teams_channel_import_boundaries', N'teams_channel_import_items', N'teams_channel_reaction_import_items');"));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.__MigrationHistory;"));
            }
        }

        private static byte[] Decompress(byte[] model)
        {
            using (var gzip = new GZipStream(new MemoryStream(model), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                gzip.CopyTo(output);
                return output.ToArray();
            }
        }

        private static string ReadManualScript()
        {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "Common", "Entities", "Migrations")))
                directory = directory.Parent;
            Assert.IsNotNull(directory, "Run from a build within the AnalyticsEngine checkout.");
            return File.ReadAllText(Path.Combine(directory.FullName, "Common", "Entities", "Migrations", Migration.Id + ".manual.sql"));
        }
    }
}
