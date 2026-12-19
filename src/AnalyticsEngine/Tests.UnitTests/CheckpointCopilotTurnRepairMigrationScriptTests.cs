using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;

namespace Tests.UnitTests
{
    [TestClass]
    public class CheckpointCopilotTurnRepairMigrationScriptTests
    {
        private const string MigrationId = "202612190940001_CheckpointCopilotTurnRepair";
        private const string PredecessorId = "202612182125001_PreserveConversationKeywordCandidates";
        private const string ContextKey = "Common.Entities.Migrations.Configuration";

        [TestMethod]
        public void ManualUpgrade_RequiresPredecessor_AndPreservesActiveCheckpointOnRerun()
        {
            using (var db = ScratchDatabase.Create("TurnRepairManual"))
            {
                var script = ReadScript();
                db.Execute(@"CREATE TABLE dbo.__MigrationHistory
(
    MigrationId nvarchar(150) NOT NULL,
    ContextKey nvarchar(300) NOT NULL,
    Model varbinary(max) NOT NULL,
    ProductVersion nvarchar(32) NOT NULL,
    PRIMARY KEY (MigrationId, ContextKey)
);");
                db.Execute($@"INSERT dbo.__MigrationHistory VALUES
    (N'{PredecessorId}', N'Contoso.OtherContext', 0x01, N'6.5.2');");
                var error = Assert.ThrowsException<SqlException>(() => db.ExecuteScript(script, quotedIdentifierOn: false));
                StringAssert.Contains(error.Message, PredecessorId);
                Assert.AreEqual(0, db.Scalar($"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{MigrationId}'"));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM sys.tables WHERE name = 'copilot_turn_repair_checkpoint'"));

                db.Execute($@"INSERT dbo.__MigrationHistory VALUES
    (N'{PredecessorId}', N'{ContextKey}', 0x12345678, N'6.5.2');");
                db.ExecuteScript(script, quotedIdentifierOn: false);
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.copilot_turn_repair_checkpoint"));
                db.Execute(@"INSERT dbo.copilot_turn_repair_checkpoint (id, after_event_id, through_event_id) VALUES
    (1, '00000000-0000-0000-0000-000000000001', '00000000-0000-0000-0000-000000000002');");
                db.ExecuteScript(script, quotedIdentifierOn: false);

                Assert.AreEqual(1, db.Scalar($@"SELECT COUNT(*) FROM dbo.__MigrationHistory
WHERE MigrationId = N'{MigrationId}' AND ContextKey = N'{ContextKey}' AND Model = 0x12345678 AND ProductVersion = N'6.5.2';"));
                Assert.AreEqual(1, db.Scalar(@"SELECT COUNT(*) FROM dbo.copilot_turn_repair_checkpoint
WHERE id = 1 AND after_event_id = '00000000-0000-0000-0000-000000000001'
  AND through_event_id = '00000000-0000-0000-0000-000000000002';"));
            }
        }

        private static string ReadScript()
        {
            for (var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "Common", "Entities", "Migrations", MigrationId + ".manual.sql");
                if (File.Exists(candidate)) return File.ReadAllText(candidate);
            }
            throw new FileNotFoundException(MigrationId + ".manual.sql was not found.");
        }
    }
}
