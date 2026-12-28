extern alias AnalyticsWeb;

using Common.Entities.Migrations;
using Common.Entities.UserFilters;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.Linq;
using ReportsAPIController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.ReportsAPIController;

namespace Tests.UnitTests
{
    /// <summary>
    /// Reports → Copilot prompt sentiment against a real, throwaway SQL Server database. The weekly mean is of scored user
    /// prompts only, and the coverage beside it counts every user prompt in the period, but never Copilot's responses,
    /// which are never scored.
    /// </summary>
    [TestClass]
    [TestCategory("SqlIntegration")]
    public class CopilotSentimentReportSqlTests
    {
        /// <summary>A Monday, so the week buckets below are exact.</summary>
        private static readonly DateTime From = new DateTime(2026, 6, 1);

        private sealed class RawSqlContext : DbContext
        {
            static RawSqlContext()
            {
                Database.SetInitializer<RawSqlContext>(null);
            }

            public RawSqlContext(string connectionString) : base(connectionString)
            {
            }
        }

        [TestMethod]
        public void TheSentimentQuery_AveragesScoredPromptsOnly_AndCountsEveryPromptForItsCoverage()
        {
            using (var db = ScratchDatabase.Create("CopilotSentimentReport"))
            {
                Seed(db);
                db.Execute(IndexCopilotPromptSentiment.Up_Sql);

                var rows = Query(db, ReportUserScope.Everyone);

                CollectionAssert.AreEqual(new[] { new DateTime(2026, 6, 1), new DateTime(2026, 6, 8) }, rows.Select(r => r.WeekStart).ToArray());
                Assert.AreEqual(0.5, rows[0].Value.Value, 1e-9, "The mean of 0.9 and 0.1: unscored prompts are left out, not averaged in as zero.");
                Assert.AreEqual(2L, rows[0].Scored);
                Assert.AreEqual(4L, rows[0].Prompts, "Every user prompt of the week, Sunday's included; Copilot's responses are not counted.");
                Assert.IsNull(rows[1].Value, "A week with no scored prompt has no mean.");
                Assert.AreEqual(0L, rows[1].Scored);
                Assert.AreEqual(2L, rows[1].Prompts);

                var coverage = ReportsAPIController.SentimentCoverage(rows);
                Assert.AreEqual(2L, coverage.Scored);
                Assert.AreEqual(6L, coverage.Total, "The prompt before the window is in neither the mean nor the coverage.");

                // Under the administrator's global filter, the coverage is of the reader's scope, like the mean.
                var scoped = Query(db, ReportUserScope.ForUsers(new[] { 1, 3 }));
                Assert.AreEqual(0.9, scoped[0].Value.Value, 1e-9);
                Assert.AreEqual(1L, scoped[0].Scored);
                Assert.AreEqual(2L, scoped[0].Prompts);
                Assert.AreEqual(1L, scoped[1].Prompts);
            }
        }

        [TestMethod]
        public void ManualUpgrade_RequiresThePredecessorAndAUserSeekableCover_BeforeStamping()
        {
            const string migration = "202612281700001_IndexCopilotPromptSentiment";
            const string predecessor = "202612221200001_WidenCopilotInteractionIds";
            const string index = "IX_copilot_interactions_sentiment";
            const string table = "copilot_interactions";
            const string context = "Common.Entities.Migrations.Configuration";
            var script = ReadManualScript(migration);
            using (var db = ScratchDatabase.Create("CopilotSentimentIndex"))
            {
                Seed(db);
                db.Execute($@"CREATE TABLE dbo.__MigrationHistory (
                    MigrationId nvarchar(150) NOT NULL, ContextKey nvarchar(300) NOT NULL,
                    Model varbinary(max) NOT NULL, ProductVersion nvarchar(32) NOT NULL,
                    PRIMARY KEY (MigrationId, ContextKey));
                    INSERT dbo.__MigrationHistory VALUES (N'{predecessor}', N'Contoso.Other', 0x01, N'6.5.2');");
                var missing = Assert.ThrowsException<SqlException>(() => db.ExecuteScript(script, quotedIdentifierOn: false));
                StringAssert.Contains(missing.Message, predecessor);
                Assert.AreEqual(0, db.IndexColumnCount(table, index));

                // The rejected type/date cover also contains user_id, but cannot seek one user's window.
                db.Execute($@"INSERT dbo.__MigrationHistory VALUES (N'{predecessor}', N'{context}', 0x1234, N'6.5.2');
                    CREATE INDEX {index} ON dbo.{table}(interaction_type_id, created_utc) INCLUDE (user_id, sentiment_score);");
                var wrong = Assert.ThrowsException<SqlException>(() => db.ExecuteScript(script, quotedIdentifierOn: false));
                StringAssert.Contains(wrong.Message, "IndexCopilotPromptSentiment");
                Assert.AreEqual(0, db.Scalar($"SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'{migration}'"));

                db.Execute($"DROP INDEX {index} ON dbo.{table};");
                db.ExecuteScript(script, quotedIdentifierOn: false);
                Assert.IsTrue(db.IndexHasColumn(table, index, "interaction_type_id", 1, false));
                Assert.IsTrue(db.IndexHasColumn(table, index, "user_id", 2, false));
                Assert.IsTrue(db.IndexHasColumn(table, index, "created_utc", 3, false));
                Assert.IsTrue(db.IndexHasColumn(table, index, "sentiment_score", 0, true));
                db.ExecuteScript(script, quotedIdentifierOn: true);
                Assert.AreEqual(1, db.Scalar($@"SELECT COUNT(*) FROM dbo.__MigrationHistory
                    WHERE MigrationId = N'{migration}' AND ContextKey = N'{context}' AND Model = 0x1234 AND ProductVersion = N'6.5.2'"));
            }
        }

        private static string ReadManualScript(string migration)
        {
            for (var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var path = Path.Combine(dir.FullName, "Common", "Entities", "Migrations", migration + ".manual.sql");
                if (File.Exists(path)) return File.ReadAllText(path);
            }
            throw new FileNotFoundException(migration + ".manual.sql");
        }

        private static List<ReportsAPIController.SentimentWeekRow> Query(ScratchDatabase db, ReportUserScope scope)
        {
            var sql = ReportScopeSql.Apply(ReportsAPIController.BuildCopilotSentimentQuery(), scope);
            using (var context = new RawSqlContext(db.ConnectionString))
            {
                return context.Database
                    .SqlQuery<ReportsAPIController.SentimentWeekRow>(
                        sql, ReportScopeSql.WithScope(new[] { new SqlParameter("@from", From) }, scope))
                    .ToList();
            }
        }

        /// <summary>
        /// The week of 1 June: prompts scored 0.9 and 0.1, two unscored ones (one late on Sunday) and two of Copilot's
        /// responses. The week of 8 June: two prompts, neither scored. One scored prompt the day before the window. The
        /// response type is created first, so the prompt type's id is 2: the query must look it up by name.
        /// </summary>
        private static void Seed(ScratchDatabase db)
        {
            db.Execute(
                @"CREATE TABLE dbo.copilot_interaction_types (
                      id int NOT NULL IDENTITY PRIMARY KEY,
                      [name] nvarchar(100) NULL);
                  CREATE TABLE dbo.copilot_interactions (
                      id bigint NOT NULL IDENTITY PRIMARY KEY,
                      user_id int NOT NULL,
                      interaction_type_id int NULL,
                      created_utc datetime NOT NULL,
                      sentiment_score float NULL);
                  CREATE NONCLUSTERED INDEX IX_created_utc ON dbo.copilot_interactions (created_utc);
                  CREATE NONCLUSTERED INDEX IX_user_id_created_utc ON dbo.copilot_interactions (user_id, created_utc);");
            db.Execute(
                @"INSERT INTO dbo.copilot_interaction_types ([name]) VALUES (N'aiResponse'), (N'userPrompt');
                  INSERT INTO dbo.copilot_interactions (user_id, interaction_type_id, created_utc, sentiment_score) VALUES
                      (1, 2, '2026-06-01T09:00:00', 0.9),
                      (2, 2, '2026-06-02T09:00:00', 0.1),
                      (3, 2, '2026-06-03T09:00:00', NULL),
                      (4, 2, '2026-06-07T23:59:00', NULL),
                      (1, 1, '2026-06-01T09:00:05', NULL),
                      (2, 1, '2026-06-02T09:00:05', NULL),
                      (1, 2, '2026-06-08T10:00:00', NULL),
                      (2, 2, '2026-06-09T10:00:00', NULL),
                      (1, 2, '2026-05-31T23:59:00', 0.5);");
        }
    }
}
