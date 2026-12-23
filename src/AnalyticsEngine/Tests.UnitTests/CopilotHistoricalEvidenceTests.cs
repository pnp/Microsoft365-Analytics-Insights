using Common.Entities;
using DataUtils;
using Common.Entities.Copilot;
using Common.Entities.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ActivityImporter.Engine.ActivityAPI.Copilot;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.UnitTests
{
    [TestClass]
    public class CopilotHistoricalEvidenceTests
    {
        [ClassInitialize]
        public static void Initialise(TestContext context)
        {
            var config = new TestsAppConfig();
            using (var db = new AnalyticsEntitiesContext(config.ConnectionStrings.DatabaseConnectionString, true, true))
                db.Database.Initialize(true);
        }

        [TestMethod]
        public async Task Repair_OnlyClassifiesProvenStoredIdentities_AndResumesPastUnknownRows()
        {
            using (var db = new AnalyticsEntitiesContext())
            using (var transaction = db.Database.BeginTransaction())
            {
                var suffix = Guid.NewGuid().ToString("N");
                var ids = new[] { "Contoso.Unknown." + suffix, "SPO_" + suffix, Guid.NewGuid().ToString(),
                    "CopilotStudio.CustomEngine." + suffix, "Copilot.M365Copilot." + suffix,
                    "CopilotStudio.Declarative." + suffix };
                foreach (var id in ids)
                    await db.Database.ExecuteSqlCommandAsync(
                        "INSERT dbo.copilot_agents (agent_id, name, is_custom_agent) VALUES (@id, N'Καλημέρα κόσμε', NULL)",
                        new SqlParameter("@id", id));
                // More than the production batch limit: persisted flags are the restart checkpoint.
                await db.Database.ExecuteSqlCommandAsync(@"
INSERT dbo.copilot_agents (agent_id, name)
SELECT TOP (1001) N'CopilotStudio.Future.' + CONVERT(nvarchar(36), NEWID()), N'Contoso'
FROM sys.all_objects a CROSS JOIN sys.all_objects b;");
                var first = await Repair(db);
                Assert.AreEqual(1000, first.ClassifiedAgents);
                var second = await Repair(db);
                Assert.IsTrue(second.ClassifiedAgents > 0);
                Assert.AreEqual(0, (await Repair(db)).ClassifiedAgents);
                foreach (var id in ids)
                {
                    var row = await db.CopilotAgents.AsNoTracking().SingleAsync(a => a.AgentID == id);
                    Assert.AreEqual(CopilotAgentClassifier.ClassifyStoredAgentId(id).IsCustomAgentFlag, row.IsCustomAgent);
                    Assert.AreEqual("Καλημέρα κόσμε", row.Name, "The real nvarchar(100) customer-name boundary is unchanged.");
                }
            }
        }

        [DataTestMethod]
        [DataRow(1)]
        [DataRow(2)]
        public async Task Repair_BoundsScannedMappings_AndRevisitsLegacyWritesBehindItsCursor(int firstPageReason)
        {
            using (var db = NewTurnRepairDatabase())
            {
                db.Execute($@"
INSERT dbo.copilot_chats (event_id)
SELECT TOP (50001) CONVERT(uniqueidentifier, CONVERT(binary(16), ROW_NUMBER() OVER (ORDER BY (SELECT NULL))))
FROM sys.all_objects a CROSS JOIN sys.all_objects b;
INSERT dbo.copilot_chat_duplicates (event_id, time_stamp, counted_event_id, reason)
SELECT event_id, '20260105', '00000000-0000-0000-0000-000000000000',
    CASE WHEN event_id = '00000000-0000-0000-0000-00000000C351' THEN 2 ELSE {firstPageReason} END
FROM dbo.copilot_chats;");
                var first = await RepairTurnPage(db);
                Assert.AreEqual(50000, first.ScannedTurnMappings);
                Assert.AreEqual(firstPageReason == 2 ? 50000 : 0, first.RestoredTurns);

                // An older importer can write with an arbitrarily old timestamp and a key below the cursor.
                db.Execute(@"
INSERT dbo.copilot_chats (event_id) VALUES
    ('00000000-0000-0000-0000-000000000000'), ('00000000-0000-0000-0000-00000000C352');
INSERT dbo.copilot_chat_duplicates (event_id, time_stamp, counted_event_id, reason) VALUES
    ('00000000-0000-0000-0000-000000000000', '20000101', '00000000-0000-0000-0000-000000000001', 2),
    ('00000000-0000-0000-0000-00000000C352', '20000101', '00000000-0000-0000-0000-000000000001', 1);");
                var second = await RepairTurnPage(db);
                Assert.AreEqual(1, second.ScannedTurnMappings, "The pass must end at its original upper key.");
                Assert.AreEqual(1, second.RestoredTurns);
                Assert.AreEqual(0, (await RepairTurnPage(db)).ScannedTurnMappings, "A quiet pass must not rescan the mappings.");
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.copilot_chat_duplicates WHERE reason = 2"));

                db.Execute("UPDATE dbo.copilot_turn_repair_checkpoint SET next_sweep_utc = '20000101'");
                Assert.AreEqual(1, (await RepairTurnPage(db)).RestoredTurns, "A new pass must revisit the late older write.");
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.copilot_chat_duplicates WHERE reason = 2"));
                Assert.AreEqual(firstPageReason == 2 ? 1 : 50001,
                    db.Scalar("SELECT COUNT(*) FROM dbo.copilot_chat_duplicates WHERE reason = 1"));
                Assert.AreEqual(50003, db.Scalar("SELECT COUNT(*) FROM dbo.copilot_chats"));
            }
        }

        [TestMethod]
        public async Task Repair_LeavesThePageForRetry_IfAnotherRepairOwnsItOrTheDeleteFails()
        {
            using (var db = NewTurnRepairDatabase())
            {
                db.Execute(@"
INSERT dbo.copilot_chats (event_id) VALUES ('00000000-0000-0000-0000-000000000001');
INSERT dbo.copilot_chat_duplicates (event_id, time_stamp, counted_event_id, reason) VALUES
    ('00000000-0000-0000-0000-000000000001', '20000101', '00000000-0000-0000-0000-000000000000', 2);");
                using (var other = db.OpenWithin(10))
                using (var transaction = other.BeginTransaction())
                using (var claim = new SqlCommand(@"
EXEC sys.sp_getapplock @Resource=N'HistoricalCopilotTurnRepair', @LockMode='Exclusive', @LockOwner='Transaction';",
                    other, transaction))
                {
                    await claim.ExecuteNonQueryAsync();
                    Assert.AreEqual(0, (await RepairTurnPage(db)).ScannedTurnMappings);
                }

                db.Execute(@"CREATE TRIGGER dbo.ContosoMappingRepairFailure ON dbo.copilot_chat_duplicates
AFTER DELETE AS THROW 51000, 'Contoso repair failure', 1;");
                await Assert.ThrowsExceptionAsync<SqlException>(() => RepairTurnPage(db));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.copilot_turn_repair_checkpoint"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.copilot_chat_duplicates"));

                db.Execute("DROP TRIGGER dbo.ContosoMappingRepairFailure;");
                var results = await Task.WhenAll(RepairTurnPage(db), RepairTurnPage(db));
                Assert.AreEqual(1, results.Sum(page => page.RestoredTurns));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.copilot_chat_duplicates"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.copilot_chats"));
            }
        }

        private static ScratchDatabase NewTurnRepairDatabase()
        {
            var db = ScratchDatabase.Create("CopilotTurnRepair");
            try
            {
                db.Execute("CREATE TABLE dbo.copilot_chats (event_id uniqueidentifier NOT NULL PRIMARY KEY);");
                db.Execute(CopilotTurnPairing.Up_Sql);
                db.Execute(CheckpointCopilotTurnRepair.Up_Sql);
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        private static async Task<RepairResult> RepairTurnPage(ScratchDatabase db)
        {
            using (var connection = db.OpenWithin(10))
            using (var command = new SqlCommand(RepairSql(), connection))
            using (var reader = await command.ExecuteReaderAsync())
            {
                Assert.IsTrue(await reader.ReadAsync());
                return new RepairResult
                {
                    ClassifiedAgents = (int)reader["ClassifiedAgents"],
                    RestoredTurns = (int)reader["RestoredTurns"],
                    ScannedTurnMappings = (int)reader["ScannedTurnMappings"]
                };
            }
        }

        [TestMethod]
        public async Task RetainedEventData_RepairsProvenCredits_NotUnknownKind_AndReplaysSafelyWithHistoricalWriters()
        {
            var from = new DateTime(2001, 1, 5, 0, 0, 0, DateTimeKind.Utc).AddSeconds(
                Math.Abs((long)Guid.NewGuid().GetHashCode()));
            var raw = @"{""AppHost"":""Office"",""ConversationId"":""contoso-history"",
""Messages"":[{""Id"":""response"",""isPrompt"":false}],
""AccessedResources"":[{""Id"":""https://contoso.sharepoint.com/sites/example/Καλημέρα.pdf"",
""Name"":""Καλημέρα κόσμε.pdf"",""Type"":""docx"",""Action"":""Read""}]}";
            var proven = await AddHistorical(from.AddSeconds(10), "CopilotStudio.CustomEngine." + Guid.NewGuid(), raw);
            var unknown = await AddHistorical(from.AddSeconds(20), Guid.NewGuid().ToString(), raw);
            var malformed = await AddHistorical(from.AddSeconds(30), "Contoso.Unknown." + Guid.NewGuid(), "not-json");
            var future = await AddHistorical(from.AddSeconds(40), "CopilotStudio.CustomEngine." + Guid.NewGuid(), raw, "9.0.0.0");
            var first = await CopilotHistoricalRepair.RunBatchAsync(_Connection(), from, from.AddMinutes(1), null, null, 1, NullLogger.Instance);
            Assert.AreEqual(1, first.Scanned);
            Assert.AreEqual(12, await Credit(proven));
            // Another writer inserts behind the committed timestamp while the repair is paginating.
            var late = await AddHistorical(from.AddSeconds(1), "CopilotStudio.CustomEngine." + Guid.NewGuid(), raw);
            var next = first;
            var skipped = 0;
            do
            {
                var batch = await CopilotHistoricalRepair.RunBatchAsync(_Connection(), from, from.AddMinutes(1),
                    next.AfterTime, next.AfterEventId, 1, NullLogger.Instance, next.AfterUserId);
                skipped += batch.Unrecoverable;
                if (batch.Scanned == 0) break;
                next = batch;
            } while (true);
            Assert.AreEqual(1, skipped, "Malformed retained data is explicitly reported, not guessed.");
            Assert.AreEqual(0, await Credit(late), "A watermark cannot promise to catch historical inserts behind it.");
            await CopilotHistoricalRepair.RunBatchAsync(_Connection(), from, from.AddMinutes(1), null, null, 500, NullLogger.Instance);
            await CopilotHistoricalRepair.RunBatchAsync(_Connection(), from, from.AddMinutes(1), null, null, 500, NullLogger.Instance);
            Assert.AreEqual(12, await Credit(proven));
            Assert.AreEqual(12, await Credit(late), "A fresh window pass catches the older concurrent insertion.");
            Assert.AreEqual(0, await Credit(unknown), "A bare GUID without retained kind evidence cannot be priced.");
            Assert.AreEqual(0, await Credit(malformed));
            Assert.AreEqual(0, await Credit(future), "Never overwrite an unrecognised cost model.");
            using (var db = new AnalyticsEntitiesContext())
            {
                Assert.AreEqual(1, await db.Database.SqlQuery<int>(
                    "SELECT COUNT(*) FROM dbo.copilot_event_accessed_resources WHERE copilot_chat_id = @id",
                    new SqlParameter("@id", proven)).SingleAsync(), "Reruns do not duplicate attributed resources.");
                Assert.AreEqual("Καλημέρα κόσμε.pdf", await db.Database.SqlQuery<string>(@"
SELECT n.name FROM dbo.copilot_event_accessed_resources r
JOIN dbo.copilot_event_accessed_resource_names n ON n.id = r.resource_name_id
WHERE r.copilot_chat_id = @id", new SqlParameter("@id", proven)).SingleAsync());
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        [DoNotParallelize]
        public async Task RetainedReplay_PreservesAnotherWritersLoadedStagingRows(bool concurrentRepairs)
        {
            var at = new DateTime(2003, 1, 5, 0, 0, 0, DateTimeKind.Utc).AddSeconds(
                Math.Abs((long)Guid.NewGuid().GetHashCode()));
            var id = await AddHistorical(at, "Contoso.Unknown." + Guid.NewGuid(),
                "{\"AppHost\":\"Office\",\"ConversationId\":\"contoso-isolated-repair\",\"AccessedResources\":[]}");
            var second = concurrentRepairs
                ? await AddHistorical(at.AddDays(1), "Contoso.Unknown." + Guid.NewGuid(),
                    "{\"AppHost\":\"Office\",\"ConversationId\":\"contoso-second-repair\",\"AccessedResources\":[]}")
                : Guid.Empty;
            var table = WebJob.Office365ActivityImporter.Engine.ActivityImportConstants.STAGING_TABLE_COPILOT_CHATONLY;
            using (var owner = new SqlConnection(_Connection()))
            {
                await owner.OpenAsync();
                // Its own batch: SQL Server compiles a batch whole, so a leftover table of another shape fails the INSERT (213) before a DROP in it runs.
                using (var drop = new SqlCommand($"DROP TABLE IF EXISTS [{table}]", owner))
                    await drop.ExecuteNonQueryAsync();
                using (var create = new SqlCommand(
                    $"CREATE TABLE [{table}] (sentinel int NOT NULL); INSERT [{table}] VALUES (42);", owner))
                    await create.ExecuteNonQueryAsync();
                try
                {
                    var repair = CopilotHistoricalRepair.RunBatchAsync(_Connection(), at, at.AddSeconds(1),
                        null, null, 1, NullLogger.Instance);
                    if (concurrentRepairs)
                    {
                        var results = await Task.WhenAll(repair, CopilotHistoricalRepair.RunBatchAsync(
                            _Connection(), at.AddDays(1), at.AddDays(1).AddSeconds(1), null, null, 1, NullLogger.Instance));
                        Assert.IsTrue(results.All(r => r.Replayed == 1));
                    }
                    else Assert.AreEqual(1, (await repair).Replayed);
                    using (var read = new SqlCommand($"SELECT sentinel FROM [{table}]", owner))
                        Assert.AreEqual(42, Convert.ToInt32(await read.ExecuteScalarAsync()),
                            "Repair must not drop or replace a live writer's already-loaded staging table.");
                    using (var db = new AnalyticsEntitiesContext())
                    {
                        Assert.AreEqual("contoso-isolated-repair",
                            await db.Database.SqlQuery<string>(
                                "SELECT conversation_id FROM dbo.copilot_chats WHERE event_id = @id",
                                new SqlParameter("@id", id)).SingleAsync());
                        if (concurrentRepairs)
                            Assert.AreEqual("contoso-second-repair",
                                await db.Database.SqlQuery<string>(
                                    "SELECT conversation_id FROM dbo.copilot_chats WHERE event_id = @id",
                                    new SqlParameter("@id", second)).SingleAsync());
                    }
                }
                finally
                {
                    using (var drop = new SqlCommand($"DROP TABLE IF EXISTS [{table}]", owner))
                        await drop.ExecuteNonQueryAsync();
                }
            }
        }

        [TestMethod]
        public async Task Replay_BoundsPayloads_AndSkipsUnknownShapesWithoutInventingCredits()
        {
            var at = new DateTime(2005, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(
                new Random(Guid.NewGuid().GetHashCode()).Next(1, 10000000));
            var ids = new List<Guid>();
            var invalid = new[] { "[]", "{\"AppHost\":{}}", "{\"AppHost\":\"Office\",\"Messages\":\"unknown shape\"}",
                "{\"AppHost\":\"Office\",\"Padding\":\"" + new string('λ', 600000) + "\"}" };
            for (var i = 0; i < invalid.Length; i++)
                ids.Add(await AddHistorical(at.AddSeconds(i), "CopilotStudio.CustomEngine." + Guid.NewGuid(), invalid[i]));
            var large = "{\"AppHost\":\"Contoso unknown host\",\"Padding\":\"" + new string('λ', 500000) + "\"}";
            for (var i = 0; i < 9; i++)
                ids.Add(await AddHistorical(at.AddSeconds(10 + i), "Contoso.Unknown." + Guid.NewGuid(), large));

            var first = await CopilotHistoricalRepair.RunBatchAsync(_Connection(), at, at.AddMinutes(1),
                null, null, 500, NullLogger.Instance);
            Assert.AreEqual(12, first.Scanned, "The ninth large retained payload must wait for the next 8 MB batch.");
            Assert.AreEqual(4, first.Unrecoverable, "Unknown shapes and oversized data must be reported, not coerced.");
            var second = await CopilotHistoricalRepair.RunBatchAsync(_Connection(), at, at.AddMinutes(1),
                first.AfterTime, first.AfterEventId, 500, NullLogger.Instance, first.AfterUserId);
            Assert.AreEqual(1, second.Scanned, "The buffered-text limit must not skip its unread checkpoint row.");
            foreach (var id in ids) Assert.AreEqual(0, await Credit(id));
        }

        [DataTestMethod]
        [DataRow("Messages")]
        [DataRow("AccessedResources")]
        [DataRow("ModelTransparencyDetails")]
        public async Task Replay_SkipsNullEvidenceItems_AndResumesToAPricedRecord(string collection)
        {
            var at = new DateTime(2007, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(
                new Random(Guid.NewGuid().GetHashCode()).Next(1, 10000000));
            const string valid = @"{""AppHost"":""Office"",""Messages"":[{""Id"":""response"",""isPrompt"":false}]}";
            var malformed = Newtonsoft.Json.Linq.JObject.Parse(valid);
            malformed[collection] = Newtonsoft.Json.Linq.JArray.Parse("[null]");
            var skipped = await AddHistorical(at, "CopilotStudio.CustomEngine." + Guid.NewGuid(), malformed.ToString());
            var recoverable = await AddHistorical(at.AddSeconds(1), "CopilotStudio.CustomEngine." + Guid.NewGuid(), valid);

            var first = await CopilotHistoricalRepair.RunBatchAsync(_Connection(), at, at.AddMinutes(1),
                null, null, 1, NullLogger.Instance);
            Assert.AreEqual(1, first.Unrecoverable, $"A null {collection} item is not evidence.");
            Assert.AreEqual(0, first.Replayed);
            Assert.AreEqual(skipped, first.AfterEventId);
            Assert.AreEqual(0, await Credit(skipped));

            var second = await CopilotHistoricalRepair.RunBatchAsync(_Connection(), at, at.AddMinutes(1),
                first.AfterTime, first.AfterEventId, 1, NullLogger.Instance, first.AfterUserId);
            Assert.AreEqual(1, second.Replayed);
            Assert.AreEqual(recoverable, second.AfterEventId);
            Assert.AreEqual(2, await Credit(recoverable), "A malformed neighbor must not block a supported estimate.");
        }

        [TestMethod]
        public async Task Replay_KeysetRetainsAllUsersAtTheSameTimestampIncludingNullUser()
        {
            var at = new DateTime(2004, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(
                new Random(Guid.NewGuid().GetHashCode()).Next(1, 10000000));
            var ids = new HashSet<Guid>();
            for (var i = 0; i < 6; i++)
                ids.Add(await AddHistorical(at, "Contoso.Unknown." + Guid.NewGuid().ToString("N"),
                    "{\"AppHost\":\"Contoso unknown host\"}"));
            using (var db = new AnalyticsEntitiesContext())
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.copilot_chats SET user_id = NULL WHERE event_id = @id",
                    new SqlParameter("@id", ids.First()));

            DateTime? afterTime = null;
            Guid? afterId = null;
            int? afterUserId = null;
            var visited = new HashSet<Guid>();
            for (var i = 0; i < 7; i++)
            {
                var page = await CopilotHistoricalRepair.RunBatchAsync(_Connection(), at, at.AddSeconds(1),
                    afterTime, afterId, 1, NullLogger.Instance, afterUserId);
                if (page.Scanned == 0) break;
                Assert.IsTrue(visited.Add(page.AfterEventId.Value), "A checkpoint must not revisit an earlier user.");
                afterTime = page.AfterTime;
                afterId = page.AfterEventId;
                afterUserId = page.AfterUserId;
                if (i == 0)
                    using (var db = new AnalyticsEntitiesContext())
                        await db.Database.ExecuteSqlCommandAsync(
                            "DELETE dbo.copilot_chats WHERE event_id = @id", new SqlParameter("@id", afterId));
            }
            CollectionAssert.AreEquivalent(ids.ToList(), visited.ToList());
        }

        private static string _Connection() => new TestsAppConfig().ConnectionStrings.DatabaseConnectionString;
        private static async Task<int?> Credit(Guid id)
        {
            using (var db = new AnalyticsEntitiesContext())
                return await db.CopilotChats.Where(c => c.EventID == id).Select(c => c.CopilotCreditEstimateTotal).SingleAsync();
        }

        private static async Task<Guid> AddHistorical(DateTime at, string identity, string data, string version = "1.1.0.0")
        {
            using (var db = new AnalyticsEntitiesContext())
            {
                var audit = new CommonAuditEvent
                {
                    Id = Guid.NewGuid(),
                    TimeStamp = at,
                    EventData = data,
                    Operation = new EventOperation { Name = "Contoso history " + Guid.NewGuid().ToString("N") },
                    User = new User { UserPrincipalName = "history." + Guid.NewGuid().ToString("N") + "@contoso.com" }
                };
                db.AuditEventsCommon.Add(audit);
                await db.SaveChangesAsync();
                db.CopilotChats.Add(new Common.Entities.Entities.AuditLog.CopilotChat
                {
                    AuditEvent = audit,
                    TimeStampUtc = at,
                    UserId = audit.UserId,
                    AppHost = "Office",
                    Agent = new Common.Entities.Entities.AuditLog.CopilotAgent { AgentID = identity, Name = "Καλημέρα κόσμε" },
                    CopilotCreditEstimateTotal = 0,
                    CopilotCreditEstimateJson = "{\"CostModelVersion\":\"" + version + "\",\"TotalCredits\":0}"
                });
                await db.SaveChangesAsync();
                return audit.Id;
            }
        }

        [TestMethod]
        public async Task TemplateOrigins_MatchTheSharedClassifier()
        {
            var root = ReportDirectory();
            using (var db = new AnalyticsEntitiesContext())
            using (var transaction = db.Database.BeginTransaction())
            {
                var ids = new[] { "CopilotStudio.Declarative.Contoso", "Copilot.M365Copilot.Contoso",
                    "SPO_Contoso", "BuiltIn_Contoso", Guid.NewGuid().ToString(), "Contoso.Unknown" };
                foreach (var id in ids)
                    foreach (var flag in new bool?[] { null, false, true })
                    {
                        var key = await db.Database.SqlQuery<int>(@"
INSERT dbo.copilot_agents (agent_id, name, is_custom_agent)
OUTPUT INSERTED.id VALUES (@id, N'Καλημέρα κόσμε', @flag)",
                            new SqlParameter("@id", id), new SqlParameter("@flag", (object)flag ?? DBNull.Value)).SingleAsync();
                        var sql = File.ReadAllText(Path.Combine(root, "agents.sql")) + " WHERE a.id = @id";
                        var row = await db.Database.SqlQuery<OriginRow>(sql.Replace("[Agent origin]", "Origin"),
                            new SqlParameter("@id", key)).SingleAsync();
                        var origin = CopilotAgentClassifier.ResolveStoredOrigin(id, flag);
                        Assert.AreEqual(origin == CopilotAgentOrigin.CustomerBuilt ? "Customer-built" : origin.ToString(), row.Origin);
                    }
            }
        }

        [DataTestMethod]
        [DataRow(24, "{\"CostModelVersion\":\"1.1.0.0\",\"TotalCredits\":24}", 24, "Legacy audit estimate (not billed)")]
        [DataRow(0, "{\"CostModelVersion\":\"1.1.0.0\",\"TotalCredits\":0}", null, "Historical evidence unavailable")]
        [DataRow(24, "{\"AgentCreditBasis\":\"NotAssessed\"}", null, "Not assessed")]
        [DataRow(24, "{\"AgentCreditBasis\":\"CustomEngine\"}", 24, "Audit estimate (not billed)")]
        [DataRow(0, "{\"AgentCreditBasis\":\"NoMessages\"}", 0, "No response evidence")]
        [DataRow(null, null, null, "Historical evidence unavailable")]
        public async Task LegacyTemplate_PreservesPositiveEstimates_AndExposesUnassessedGaps(
            int? total, string json, int? expected, string status)
        {
            var id = await AddHistorical(new DateTime(2006, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                "Contoso.Unknown." + Guid.NewGuid(), "{}");
            using (var db = new AnalyticsEntitiesContext())
            {
                await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.copilot_chats SET copilot_credit_estimate_total = @total, copilot_credit_estimate_json = @json
WHERE event_id = @id", new SqlParameter("@total", (object)total ?? DBNull.Value),
                    new SqlParameter("@json", (object)json ?? DBNull.Value), new SqlParameter("@id", id));
                var sql = File.ReadAllText(Path.Combine(ReportDirectory(), "chats.sql"))
                    .Replace("[Audit credit estimate]", "Estimate").Replace("[Estimate status]", "Status");
                var row = await db.Database.SqlQuery<EstimateRow>(sql + " AND c.event_id = @id",
                    new SqlParameter("@id", id)).SingleAsync();
                Assert.AreEqual(expected, row.Estimate);
                Assert.AreEqual(status, row.Status);
            }
        }

        internal static string ReportDirectory()
        {
            for (var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); directory != null; directory = directory.Parent)
            {
                var path = Path.Combine(directory.FullName, "reports", "Copilot");
                if (Directory.Exists(path)) return path;
            }
            throw new DirectoryNotFoundException("Repository Copilot report sources not found.");
        }

        private static string RepairSql()
            => new ProjectResourceReader(typeof(CopilotAuditEventManager).Assembly).ReadResourceString(
                "WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.SQL.repair_historical_copilot_evidence.sql");

        private static Task<RepairResult> Repair(AnalyticsEntitiesContext db)
            => db.Database.SqlQuery<RepairResult>(RepairSql()).SingleAsync();

        public class RepairResult
        {
            public int ClassifiedAgents { get; set; }
            public int RestoredTurns { get; set; }
            public int ScannedTurnMappings { get; set; }
        }
        public class OriginRow { public string Origin { get; set; } }
        public class EstimateRow
        {
            public int? Estimate { get; set; }
            public string Status { get; set; }
        }
    }
}
