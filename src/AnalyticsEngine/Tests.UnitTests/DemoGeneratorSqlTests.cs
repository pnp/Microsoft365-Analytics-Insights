using Common.Entities.CopilotAdoption;
using Common.Entities.PromptCategories;
using Common.Entities.ConversationContent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data.Entity;
using Microsoft.Data.SqlClient;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using Tests.FakeDataGen.Demo;
using Tests.FakeDataGen.Copilot;

namespace Tests.UnitTests
{
    [TestClass]
    [TestCategory("DemoGenerator")]
    [TestCategory("Integration")]
    [DoNotParallelize]
    public class DemoGeneratorSqlTests
    {
        [TestMethod]
        public void NewDemoDatabase_UsesTheConfiguredTestServer()
        {
            var options = DemoOptions.Parse(new[] { "--database", "ContosoDemo_Routing" }, new DateTime(2026, 9, 1));
            var configured = new SqlConnectionStringBuilder(LocalDbTestSql.LocalDbConnectionStringOrInconclusive());
            using (var database = DemoSqlTestDatabase.Create(options))
                Assert.AreEqual(configured.DataSource, new SqlConnectionStringBuilder(database.ConnectionString).DataSource,
                    "The demo fixture must use the SQL test runner's configured server.");
        }

        [TestMethod]
        public void RealSchema_GenerationReportingRerunsAndRefusalsAreSafe()
        {
            string name = "ContosoDemo_Test_" + Guid.NewGuid().ToString("N");
            var options = DemoOptions.Parse(new[] { "--database", name, "--users", "30", "--days", "35",
                "--as-of", "2026-09-01", "--batch-size", "1000" }, DateTime.UtcNow);
            try
            {
                using (var database = DemoSqlTestDatabase.Create(options))
                {
                    database.Open(null);
                    var summary = DemoCommand.NewSummary(options);
                    using (var sink = new CountingDemoSink(summary, database.CreateSink()))
                        new DemoGenerator(options).Generate(sink, summary, null);
                    database.ValidateAndComplete(summary, null);
                    Assert.IsTrue(summary.CompletedProfileWeeks > 0);
                    Assert.ThrowsException<InvalidOperationException>(() => database.CreateSink());
                }
                using (var connection = new SqlConnection(DemoSqlTestDatabase.ConnectionString(name)))
                {
                    connection.Open();
                    Assert.AreEqual(30L, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.users;"));
                    Assert.AreEqual(30L * 33, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.teams_user_activity_log;"));
                    Assert.AreEqual(0L, Scalar(connection, @"SELECT COUNT_BIG(*) FROM dbo.copilot_chats c
JOIN dbo.audit_events a ON a.id=c.event_id WHERE a.user_id<>c.user_id OR a.time_stamp<>c.time_stamp;"));
                    Assert.AreEqual(0L, Scalar(connection, @"SELECT COUNT_BIG(*) FROM dbo.audit_events
WHERE DATEDIFF(day,'19000101',time_stamp)%7 IN (5,6);"));
                    Assert.AreEqual(1L, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.user_state_or_province WHERE name=N'Αττική';"));
                    Assert.AreEqual(3L, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.user_org_types WHERE source_kind=2 AND is_enabled=1 AND last_refreshed_utc='2026-09-01';"));
                    Assert.AreEqual(31L, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.user_org_values;"));
                    Assert.AreEqual(80L, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.user_org_assignments;"));
                    Assert.IsTrue(Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.user_org_values WHERE name LIKE N'%Αθήνα%';") > 0);
                    Assert.AreEqual(0L, Scalar(connection, @"SELECT COUNT_BIG(*) FROM (
SELECT user_id,org_type_id FROM dbo.user_org_assignments GROUP BY user_id,org_type_id HAVING COUNT_BIG(*)>1) d;"));
                    Assert.AreEqual(0L, Scalar(connection, @"SELECT COUNT_BIG(*) FROM dbo.user_org_assignments a
JOIN dbo.user_org_values v ON v.id=a.org_value_id WHERE v.org_type_id<>a.org_type_id;"));
                    Assert.AreEqual((long)DemoWebCatalogue.UnicodeUrlCount,
                        Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.urls WHERE full_url LIKE N'%Καλημέρα%';"));
                    Assert.AreEqual(0L, Scalar(connection, @"SELECT COUNT_BIG(*) FROM (
SELECT user_id,license_type_id FROM dbo.user_license_type_lookups GROUP BY user_id,license_type_id HAVING COUNT_BIG(*)>1) d;"));

                    // Agent costs. These land on tables created only by migrations, carry decimal(18,6)
                    // money columns, a real foreign key to dbo.users and two unique upsert indexes - none of
                    // which an in-memory stream can prove.
                    Assert.IsTrue(Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.copilot_studio_credit_daily;") > 0);
                    Assert.AreEqual(0L, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.copilot_studio_credit_user_daily;"),
                        "No supported source attributes Copilot Studio credits to a person, so the demo writes none.");
                    Assert.AreEqual(0L, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.copilot_studio_credit_daily WHERE distinct_users IS NOT NULL;"),
                        "The usage reports give no number of people.");
                    Assert.IsTrue(Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.azure_cost_daily;") > 0);
                    Assert.AreEqual(3L, Scalar(connection, "SELECT COUNT_BIG(DISTINCT import_name) FROM dbo.agent_cost_import_log;"));
                    Assert.AreEqual(0L, Scalar(connection, @"SELECT COUNT_BIG(*) FROM dbo.copilot_studio_credit_daily
WHERE billed_credits <= 0 OR billed_credits <> ROUND(billed_credits,2);"),
                        "A decimal parameter with the wrong scale silently truncates the money column.");
                    Assert.IsTrue(Scalar(connection, @"SELECT COUNT_BIG(*) FROM dbo.copilot_studio_credit_daily
WHERE agent_name LIKE N'%Καλημέρα%';") > 0, "nvarchar agent names must survive the round trip.");

                    // What a person uses Copilot for: key phrases on analysed prompts only, Greek phrases and
                    // file names through the real nvarchar columns, and the importer's estimate on agent turns.
                    Assert.IsTrue(Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.copilot_interaction_keywords;") > 0);
                    Assert.AreEqual(0L, Scalar(connection, @"SELECT COUNT_BIG(*) FROM dbo.copilot_interaction_keywords k
JOIN dbo.copilot_interactions i ON i.id = k.interaction_id
JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id
WHERE t.name <> 'userPrompt' OR i.language_id IS NULL;"));
                    Assert.AreEqual(1L, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.keywords WHERE name = N'Προϋπολογισμός 2027';"));
                    Assert.AreEqual(1L, Scalar(connection,
                        "SELECT COUNT_BIG(*) FROM dbo.copilot_event_accessed_resource_names WHERE name = N'Προσφορά πελάτη – Contoso.docx';"));
                    Assert.IsTrue(Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.copilot_chats WHERE copilot_credit_estimate_total > 0;") > 0);
                    Assert.AreEqual(0L, Scalar(connection, @"SELECT COUNT_BIG(*) FROM dbo.copilot_chats
WHERE copilot_credit_estimate_total IS NULL OR (agent_id IS NULL AND copilot_credit_estimate_total <> 0);"));
                }
                using (var raw = new RawContext(DemoSqlTestDatabase.ConnectionString(name)))
                {
                    var rows = raw.Database.SqlQuery<LicensedUserUsageRow>(
                        CopilotAdoptionSql.LicensedUsersSql(new[] { 2 }, new[] { 5 }, includeCopilotReport: true),
                        new SqlParameter("@from", options.AsOf.AddDays(-28)),
                        new SqlParameter("@toExclusive", options.AsOf.AddDays(1)),
                        new SqlParameter("@historyFrom", options.AsOf.AddDays(-365)),
                        new SqlParameter("@maxRows", 1000),
                        new SqlParameter("@copilotReportDate", options.ReportEnd),
                        new SqlParameter("@copilotReportPeriodDays", 28)).ToList();
                    Assert.AreEqual(18, rows.Count);
                    Assert.AreEqual(rows.Count, rows.Select(r => r.UserId).Distinct().Count());
                }
                using (var rerun = DemoSqlTestDatabase.Create(options))
                {
                    rerun.Open(null);
                    Assert.IsTrue(rerun.AlreadyComplete);
                    Assert.ThrowsException<InvalidOperationException>(() => rerun.CreateSink());
                }
                var changed = DemoOptions.Parse(new[] { "--database", name, "--users", "30", "--days", "35",
                    "--as-of", "2026-09-01", "--seed", "43" }, DateTime.UtcNow);
                using (var refused = DemoSqlTestDatabase.Create(changed))
                {
                    Assert.ThrowsException<InvalidOperationException>(() => refused.Open(null));
                    Assert.ThrowsException<InvalidOperationException>(() => refused.CreateSink());
                }
                using (var connection = new SqlConnection(DemoSqlTestDatabase.ConnectionString(name)))
                {
                    connection.Open();
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText = "EXEC sys.sp_updateextendedproperty @name=N'M365AnalyticsSyntheticDemoState', @value=N'building';";
                        command.ExecuteNonQuery();
                    }
                }
                using (var refused = DemoSqlTestDatabase.Create(options))
                    Assert.ThrowsException<InvalidOperationException>(() => refused.Open(null));
                using (var connection = new SqlConnection(DemoSqlTestDatabase.ConnectionString(name)))
                {
                    connection.Open();
                    Assert.AreEqual(30L, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.users;"));
                }
            }
            finally { DropOwnedScratch(name); }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void PromptCategories_RealReportQueriesReturnDefaultMixAndWeeklyTrend(bool dedicatedHistoryGenerator)
        {
            string name = "ContosoDemo_Categories_" + Guid.NewGuid().ToString("N");
            var options = DemoOptions.Parse(new[] { "--database", name, "--users", "200", "--days", "35",
                "--as-of", "2026-09-01", "--areas", "copilot-history", "--no-profiles" }, DateTime.UtcNow);
            try
            {
                using (var database = DemoSqlTestDatabase.Create(options))
                {
                    database.Open(null);
                    if (dedicatedHistoryGenerator)
                    {
                        using (var users = new RawContext(DemoSqlTestDatabase.ConnectionString(name)))
                            users.Database.ExecuteSqlCommand(@"DECLARE @n int=1;
                                WHILE @n<=200 BEGIN
                                    INSERT dbo.users(user_name,account_enabled)
                                    VALUES(CONCAT('category-fixture-',@n,'@contoso.example'),1);
                                    SET @n+=1;
                                END;");
                        new CopilotInteractionHistoryGenerator(DemoSqlTestDatabase.ConnectionString(name))
                            .GenerateInteractionHistory(userCount: 200, sessionsPerUser: 4, turnsPerSession: 8,
                                daysBack: 28, cognitivePercentage: 0, sharedThreadPercentage: 0,
                                windowEndUtc: options.AsOf.AddDays(-1));
                    }
                    else
                    {
                        var summary = DemoCommand.NewSummary(options);
                        using (var sink = new CountingDemoSink(summary, database.CreateSink()))
                            new DemoGenerator(options).Generate(sink, summary, null);
                        database.ValidateAndComplete(summary, null);
                    }
                }
                using (var raw = new RawContext(DemoSqlTestDatabase.ConnectionString(name)))
                {
                    var taxonomy = PromptCategoryConfiguration.Defaults();
                    taxonomy.ValidateAndVersion();
                    var versions = raw.Database.SqlQuery<string>(PromptCategoryReportSql.Versions,
                        new SqlParameter("@from", options.AsOf.AddDays(-28))).ToList();
                    CollectionAssert.AreEqual(new[] { taxonomy.Version }, versions);
                    var mix = raw.Database.SqlQuery<CategoryMixRow>(PromptCategoryReportSql.Mix,
                        new SqlParameter("@from", options.AsOf.AddDays(-28)),
                        new SqlParameter("@version", taxonomy.Version)).ToList();
                    CollectionAssert.AreEquivalent(taxonomy.Categories.Select(c => c.Id).ToArray(),
                        mix.Select(r => r.CategoryId).ToArray(),
                        "Generate report-visible categories, not merely a taxonomy definition.");
                    Assert.IsTrue(mix.All(r => r.Prompts > 0));
                    var trend = raw.Database.SqlQuery<CategoryTrendRow>(PromptCategoryReportSql.Trend,
                        new SqlParameter("@from", options.AsOf.AddDays(-28)),
                        new SqlParameter("@version", taxonomy.Version)).ToList();
                    CollectionAssert.AreEquivalent(taxonomy.Categories.Select(c => c.Id).ToArray(),
                        trend.Select(r => r.CategoryId).Distinct().ToArray(),
                        "Every category must clear the weekly privacy threshold too.");
                    Assert.AreEqual(0, raw.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.copilot_interactions i
LEFT JOIN dbo.copilot_prompt_classifications c ON c.interaction_id=i.id
WHERE (i.interaction_type_id=1 AND c.interaction_id IS NULL)
 OR (i.interaction_type_id=2 AND c.interaction_id IS NOT NULL)").Single());
                    Assert.AreEqual(0, raw.Database.SqlQuery<CategoryMixRow>(PromptCategoryReportSql.Mix,
                        new SqlParameter("@from", options.AsOf),
                        new SqlParameter("@version", taxonomy.Version)).Count(),
                        "A period with no activity must stay empty.");
                }
            }
            finally { DropOwnedScratch(name); }
        }

        [TestMethod]
        public void ExistingUnmarkedLocalTarget_IsNeverClaimedOrUpgraded()
        {
            string name = "ContosoDemo_Refusal_" + Guid.NewGuid().ToString("N");
            try
            {
                using (var connection = new SqlConnection(DemoSqlTestDatabase.ConnectionString("master")))
                {
                    connection.Open();
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText = ScratchDatabase.CreateDatabaseSql(name);
                        command.ExecuteNonQuery();
                    }
                }
                using (var connection = new SqlConnection(DemoSqlTestDatabase.ConnectionString(name)))
                {
                    connection.Open();
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText = "CREATE TABLE dbo.ContosoSentinel (id int NOT NULL); INSERT dbo.ContosoSentinel VALUES (1);";
                        command.ExecuteNonQuery();
                    }
                }
                var options = DemoOptions.Parse(new[] { "--database", name }, new DateTime(2026, 9, 1));
                using (var refused = DemoSqlTestDatabase.Create(options))
                {
                    Assert.ThrowsException<InvalidOperationException>(() => refused.Open(null));
                    Assert.ThrowsException<InvalidOperationException>(() => refused.CreateSink());
                }
                using (var connection = new SqlConnection(DemoSqlTestDatabase.ConnectionString(name)))
                {
                    connection.Open();
                    Assert.AreEqual(1L, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.ContosoSentinel;"));
                    Assert.AreEqual(0L, Scalar(connection, "SELECT COUNT_BIG(*) FROM sys.tables WHERE name='users';"));
                    Assert.AreEqual(0L, Scalar(connection, "SELECT COUNT_BIG(*) FROM sys.extended_properties WHERE class=0;"));
                }
            }
            finally { DropOwnedScratch(name); }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ConversationContent_GeneratorsReadWithoutNewAuditRowsAndAppendPreservesPolicy(bool dedicatedHistoryGenerator)
        {
            string name = "ContosoDemo_Content_" + Guid.NewGuid().ToString("N");
            string asOf = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var args = new[] { "--users", "30", "--days", "35", "--as-of", asOf, "--areas", "copilot-history",
                "--full-content", "--response-summaries", "--no-profiles", "--batch-size", "40" };
            var options = DemoOptions.Parse(new[] { "--database", name }.Concat(args).ToArray(), DateTime.UtcNow);
            string connectionString = DemoSqlTestDatabase.ConnectionString(name);
            try
            {
                using (var database = DemoSqlTestDatabase.Create(options))
                {
                    database.Open(null);
                    if (dedicatedHistoryGenerator)
                        new CopilotInteractionHistoryGenerator(connectionString).GenerateInteractionHistory(
                            userCount: 30, sessionsPerUser: 3, turnsPerSession: 6, daysBack: 34,
                            cognitivePercentage: 70, sharedThreadPercentage: 20, windowEndUtc: options.AsOf.AddDays(-1),
                            fullContent: true, responseSummaries: true);
                    else
                    {
                        var summary = DemoCommand.NewSummary(options);
                        using (var sink = new CountingDemoSink(summary, database.CreateSink()))
                            new DemoGenerator(options).Generate(sink, summary, null);
                        database.ValidateAndComplete(summary, null);
                    }
                }
                var population = new DemoPopulation(options);
                int scopedUser = dedicatedHistoryGenerator ? 1
                    : Enumerable.Range(1, options.Users).First(id => population.User(id).CopilotLicensed);
                var status = ConversationContentStore.GetStatusAsync(connectionString, options.Start, options.AsOf, userId: scopedUser)
                    .GetAwaiter().GetResult();
                Assert.IsTrue(status.Installed && status.StateRecorded && status.FullCaptureEnabled && status.SummariesEnabled);
                Assert.AreEqual(SyntheticConversationContent.ModelDeployment, status.SummaryModelDeployment);
                Assert.AreEqual(options.Start, status.UserReadFromUtc, "Every licensed user's seeded window is covered.");
                Assert.AreEqual(dedicatedHistoryGenerator ? options.AsOf.AddDays(-1) : options.AsOf, status.UserReadToUtc);
                if (dedicatedHistoryGenerator) Assert.IsNull(status.LastCycleUtc, "A population append is not a tenant-wide capture pass.");
                else Assert.AreEqual(options.AsOf, status.LastCycleUtc);
                var rows = new List<ConversationContentRow>();
                var request = new ConversationReadRequest
                {
                    ReasonCode = ConversationReadReason.ComplianceReview, CaseReference = "CONTOSO-SYNTHETIC",
                    FromUtc = options.Start, ToUtc = options.AsOf, MaxRows = 37
                };
                long auditRowsBeforeReads;
                using (var connection = new SqlConnection(connectionString))
                {
                    connection.Open();
                    auditRowsBeforeReads = Scalar(connection, "SELECT COUNT_BIG(*) FROM conversation_content.read_audit;");
                }
                int pages = 0;
                while (true)
                {
                    var page = ConversationContentStore.ReadAsync(connectionString, request).GetAwaiter().GetResult();
                    Assert.IsNull(page.AuditId, "Current-schema content pages return no access-audit ID.");
                    rows.AddRange(page.Rows);
                    pages++;
                    if (!page.MoreAvailable) break;
                    Assert.IsTrue(pages < 1000, "A seeded conversation reader must advance its cursor.");
                    request.AfterCreatedUtc = page.ResumeAfterCreatedUtc;
                    request.AfterInteractionId = page.ResumeAfterInteractionId;
                }
                Assert.IsTrue(rows.Count > 100 && pages > 1);
                Assert.AreEqual(rows.Count, rows.Select(r => r.InteractionId).Distinct().Count());
                CollectionAssert.AreEquivalent(new[] { ConversationContentFormat.Text, ConversationContentFormat.Html,
                    ConversationContentFormat.Envelope }, rows.Select(r => r.BodyFormat.Value).Distinct().ToArray());
                Assert.IsTrue(rows.Any(r => r.BodyText.Contains("Προϋπολογισμός")));
                foreach (var row in rows)
                {
                    Assert.AreEqual(row.BodyText.Length, row.BodyCharCount);
                    var text = ConversationContentRendering.ToPlainText(row.BodyFormat.Value, row.BodyText);
                    Assert.IsNotNull(text);
                    if (row.Kind == ConversationInteractionKind.Prompt) Assert.IsNull(row.SummaryOutcome);
                    else
                    {
                        Assert.IsNotNull(row.SummaryOutcome);
                        if (row.SummaryOutcome == ResponseSummaryOutcome.Summary)
                            StringAssert.Contains(row.SummaryText, "Contoso");
                        else Assert.IsNull(row.SummaryText);
                    }
                }
                using (var connection = new SqlConnection(connectionString))
                {
                    connection.Open();
                    Assert.AreEqual((long)rows.Count, Scalar(connection, "SELECT COUNT_BIG(*) FROM dbo.copilot_interactions;"));
                    Assert.AreEqual(auditRowsBeforeReads, Scalar(connection, "SELECT COUNT_BIG(*) FROM conversation_content.read_audit;"),
                        "Paging through seeded content must not append access-audit rows or remove historical ones.");
                    Assert.AreEqual(0L, Scalar(connection, @"SELECT COUNT_BIG(*) FROM conversation_content.interaction_bodies b
JOIN dbo.copilot_interactions i ON i.id=b.interaction_id
JOIN dbo.copilot_interaction_types t ON t.id=i.interaction_type_id
WHERE b.created_utc<>i.created_utc OR b.kind<>CASE WHEN t.name=N'userPrompt' THEN 1 ELSE 2 END;"));
                    if (dedicatedHistoryGenerator)
                    {
                        Assert.IsTrue(Scalar(connection, @"SELECT COUNT_BIG(*) FROM dbo.copilot_interactions i
JOIN dbo.copilot_interaction_locales loc ON loc.id=i.locale_id
JOIN dbo.languages l ON l.id=i.language_id
WHERE loc.name NOT IN (N'en-us',N'en-gb') AND l.name=N'English';") > 0,
                            "Detect the text's language, not the non-English client locale.");
                        Assert.AreEqual(0L, Scalar(connection, @"SELECT COUNT_BIG(*) FROM dbo.copilot_interactions i
JOIN dbo.languages l ON l.id=i.language_id WHERE l.name<>N'English';"));
                    }
                }
                request.AfterCreatedUtc = null;
                request.AfterInteractionId = null;
                request.Kinds = ConversationContentKinds.Summaries;
                var summariesOnly = ConversationContentStore.ReadAsync(connectionString, request).GetAwaiter().GetResult();
                Assert.IsNull(summariesOnly.AuditId, "Summary-only reads also return no access-audit ID.");
                Assert.IsTrue(summariesOnly.Rows.Count > 0);
                Assert.IsTrue(summariesOnly.Rows.All(r => r.Kind == ConversationInteractionKind.Response
                    && r.BodyText == null && r.SummaryOutcome.HasValue));

                // Appending adds content for the new, remapped population, not a new tenant-wide capture policy.
                ConversationContentStore.RecordCaptureStateAsync(connectionString, false, false, 3650, null, 365)
                    .GetAwaiter().GetResult();
                string policy;
                using (var raw = new RawContext(connectionString))
                    policy = raw.Database.SqlQuery<string>("SELECT (SELECT * FROM conversation_content.capture_state FOR JSON PATH);").Single();
                if (dedicatedHistoryGenerator)
                    new CopilotInteractionHistoryGenerator(connectionString).GenerateInteractionHistory(
                        userCount: 1, sessionsPerUser: 1, turnsPerSession: 1, daysBack: 1,
                        windowEndUtc: options.AsOf.AddDays(-1), fullContent: true);
                var appendOptions = DemoOptions.Parse(args, DateTime.UtcNow, existingTarget: true);
                using (var database = new SqlExistingDemoDatabase(connectionString, appendOptions, CancellationToken.None))
                {
                    database.Open(null);
                    var summary = DemoCommand.NewSummary(appendOptions);
                    using (var sink = new CountingDemoSink(summary, database.CreateSink()))
                        new DemoGenerator(appendOptions).Generate(sink, summary, null);
                    database.Complete(summary, null);
                    Assert.AreEqual(0L, summary.Rows[DemoTables.ConversationCaptureState.Name]);
                }
                using (var raw = new RawContext(connectionString))
                    Assert.AreEqual(policy, raw.Database.SqlQuery<string>(
                        "SELECT (SELECT * FROM conversation_content.capture_state FOR JSON PATH);").Single());
                using (var connection = new SqlConnection(connectionString))
                {
                    connection.Open();
                    Assert.AreEqual(auditRowsBeforeReads, Scalar(connection, "SELECT COUNT_BIG(*) FROM conversation_content.read_audit;"),
                        "Summary-only reads and population append must leave existing access-audit history unchanged.");
                    Assert.IsTrue(Scalar(connection, @"SELECT COUNT_BIG(*) FROM conversation_content.interaction_bodies b
JOIN dbo.copilot_interactions i ON i.id=b.interaction_id WHERE i.user_id>30;") > 0);
                    Assert.IsTrue(Scalar(connection, "SELECT COUNT_BIG(*) FROM conversation_content.user_reads WHERE user_id>30;") > 0);
                }
            }
            finally { DropOwnedScratch(name); }
        }

        private static long Scalar(SqlConnection connection, string sql)
        {
            using (var command = connection.CreateCommand()) { command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar()); }
        }

        private static void DropOwnedScratch(string name)
        {
            using (var connection = new SqlConnection(DemoSqlTestDatabase.ConnectionString("master")))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "IF DB_ID(@name) IS NOT NULL BEGIN ALTER DATABASE [" + name
                        + "] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [" + name + "]; END;";
                    command.Parameters.AddWithValue("@name", name);
                    command.ExecuteNonQuery();
                }
            }
        }

        private sealed class RawContext : DbContext
        {
            static RawContext() { Database.SetInitializer<RawContext>(null); }
            public RawContext(string connection) : base(connection) { }
        }

        private sealed class CategoryMixRow
        {
            public string CategoryId { get; set; }
            public long Prompts { get; set; }
        }

        private sealed class CategoryTrendRow
        {
            public string CategoryId { get; set; }
            public DateTime WeekStart { get; set; }
            public long Prompts { get; set; }
        }
    }
}
