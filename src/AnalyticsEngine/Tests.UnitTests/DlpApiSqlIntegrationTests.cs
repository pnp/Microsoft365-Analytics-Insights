extern alias AnalyticsWeb;

using ActivityImporter.Engine.ActivityAPI.Copilot;
using Common.Entities;
using Common.Entities.Copilot;
using Common.Entities.Entities.AuditLog;
using Common.Entities.UserFilters;
using DataUtils.Sql;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Migrations;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnitTests.FakeLoaderClasses;
using WebJob.Office365ActivityImporter.Engine.ActivityAPI.Dlp;
using WebJob.Office365ActivityImporter.Engine.Entities.Serialisation;
using Configuration = Common.Entities.Migrations.Configuration;
using DlpAPIController = AnalyticsWeb::Web.AnalyticsWeb.Controllers.DlpAPIController;
using DlpImpactRow = AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp.DlpImpactRow;
using DlpSummary = AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp.DlpSummary;
using DlpTrendPoint = AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp.DlpTrendPoint;

namespace Tests.UnitTests
{
    /// <summary>
    /// Runs the DLP report's queries against a real, throwaway SQL Server database.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The controller's aggregates are EF LINQ, and EF6 decides at RUN TIME whether an expression can
    /// be translated to SQL. A <c>GroupBy</c> projecting into a class, <c>SqlFunctions.StringConvert</c>
    /// and <c>DbFunctions.TruncateTime</c> all compile happily and can still throw
    /// <c>NotSupportedException</c> the first time the page is opened - so compiling proves nothing
    /// here.
    /// </para>
    /// <para>
    /// This is the second defect of exactly that shape in this feature: the first was a JSON casing
    /// mismatch that also compiled cleanly and only failed in a browser (see
    /// <see cref="DlpApiContractTests"/>). Both were invisible to every other test, which is why this
    /// one pays the cost of building a real schema.
    /// </para>
    /// </remarks>
    [TestClass]
    [TestCategory("SqlIntegration")]
    public class DlpApiSqlIntegrationTests
    {
        private static string _database;
        private static string _connectionString;
        private static ScratchDatabase _scratch;

        [ClassInitialize]
        public static void CreateMigratedDatabase(TestContext context)
        {
            _scratch = ScratchDatabase.Create("DlpApi");
            var connection = new SqlConnectionStringBuilder(_scratch.ConnectionString) { MultipleActiveResultSets = true };
            _database = connection.InitialCatalog;
            _connectionString = connection.ConnectionString;

            // The full migration chain, so the queries run against the schema customers actually get
            // rather than a hand-built subset that could omit the very column a query needs.
            var migrationConfig = new Configuration
            {
                TargetDatabase = new System.Data.Entity.Infrastructure.DbConnectionInfo(_connectionString, "Microsoft.Data.SqlClient")
            };
            try
            {
                new DbMigrator(migrationConfig).Update();
            }
            catch
            {
                DropDatabase();
                throw;
            }
        }

        [ClassCleanup]
        public static void DropDatabase()
        {
            _scratch?.Dispose();
            _scratch = null;
        }

        private static void Execute(string connectionString, string sql)
        {
            using (var connection = new SqlConnection(connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = sql;
                command.CommandTimeout = 0;
                command.ExecuteNonQuery();
            }
        }

        private static DlpAPIController NewController() =>
            new DlpAPIController(new ConnectionStringAnalyticsDbContextFactory(_connectionString));

        [TestMethod]
        public async Task CopilotDlpMerge_LongUnicodeNamesResolveLikeTheResourceMerge_AndReplayChangesNothing()
        {
            var longName = "Contoso Καλημέρα 世界 \U0001F600 " + new string('Κ', 900);
            var boundaryName = new string('界', 850);
            var record = NewDlpReplayRecord(
                DlpResource(longName), DlpResource(boundaryName),
                DlpResource("Καλημέρα κόσμε.docx"), DlpResource(null));

            await ReplayDlp(record);
            var first = DlpRows(record);

            CollectionAssert.AreEquivalent(new[] { longName.Substring(0, 850), boundaryName, "Καλημέρα κόσμε.docx", null },
                first.Select(r => r.Name).ToArray(),
                "The DLP and accessed-resource merges must resolve the same Unicode dimension keys.");
            Assert.AreEqual(4, first.Length);
            Assert.IsTrue(first.All(r => r.Blocked));
            await ReplayDlp(record);
            CollectionAssert.AreEqual(first.Select(r => r.Id).ToArray(), DlpRows(record).Select(r => r.Id).ToArray(),
                "An unchanged replay must not insert, delete or move any match.");
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task CopilotDlpMerge_LegacyNullName_ReconcilesOnlyReplayedLongNameTuples(bool hasUnknownResource)
        {
            var resources = new List<AccessedResource>
            {
                DlpResource(new string('Κ', 900)),
                DlpResource(new string('界', 900)),
                DlpResource("Contoso short.docx"),
                DlpResource(new string('Κ', 900), policy: "other-policy"),
                DlpResource(new string('Κ', 900), rule: "other-rule"),
                DlpResource(new string('Κ', 900), action: "NotifyUser", blocked: false),
                DlpResource(new string('Κ', 900), type: "xlsx"),
                DlpResource(new string('Κ', 900), label: "other-label"),
                DlpResource(new string('Κ', 900), blocked: false)
            };
            if (hasUnknownResource) resources.Add(DlpResource(null));
            var record = NewDlpReplayRecord(resources.ToArray());
            var unrelated = NewDlpReplayRecord(DlpResource(new string('Κ', 900)));
            await ReplayDlp(record, unrelated);

            // Recreate what the previous production SQL stored: distinct long resources collapsed into
            // one NULL-name match per remaining tuple. No raw resource identity survives in those rows.
            Execute(_connectionString, $@"
UPDATE dbo.copilot_dlp_events SET resource_name_id = NULL
WHERE copilot_chat_id IN ('{record.Audit.Id}', '{unrelated.Audit.Id}')
  AND resource_name_id IN (SELECT id FROM dbo.copilot_event_accessed_resource_names WHERE LEN([name]) = 850);
WITH copies AS (
    SELECT id, ROW_NUMBER() OVER (
        PARTITION BY copilot_chat_id, dlp_policy_id, dlp_rule_id, dlp_action_id,
                     resource_name_id, resource_type_id, sensitivity_label_id, is_blocked ORDER BY id) AS n
    FROM dbo.copilot_dlp_events WHERE copilot_chat_id = '{record.Audit.Id}'
)
DELETE FROM copies WHERE n > 1;
INSERT dbo.copilot_dlp_events (copilot_chat_id, is_blocked) VALUES ('{record.Audit.Id}', 0);");
            var unrelatedId = DlpRows(unrelated).Single().Id;
            var shortId = DlpRows(record).Single(r => r.Name == "Contoso short.docx").Id;
            var otherUnknownId = DlpRows(record).Last().Id;

            await ReplayDlp(record);
            var repaired = DlpRows(record);
            Assert.AreEqual(resources.Count + 1, repaired.Length, "Replayed source evidence restores each distinct match, not a second legacy copy.");
            Assert.AreEqual(hasUnknownResource ? 2 : 1, repaired.Count(r => r.Name == null),
                "A genuinely unnamed resource stays unknown; NULL is not a wildcard for an overlong name.");
            Assert.AreEqual(7, repaired.Count(r => r.Name == new string('Κ', 850)),
                "Policy, rule, action, type, label and block verdict remain part of match identity.");
            Assert.AreEqual(1, repaired.Count(r => r.Name == new string('界', 850)));
            Assert.AreEqual(shortId, repaired.Single(r => r.Name == "Contoso short.docx").Id);
            Assert.IsTrue(repaired.Any(r => r.Id == otherUnknownId && r.Name == null),
                "A historical NULL row with a different match tuple must not be reattributed or removed.");
            Assert.AreEqual(unrelatedId, DlpRows(unrelated).Single().Id);
            Assert.IsNull(DlpRows(unrelated).Single().Name, "No attribution is guessed for an event whose payload was not replayed.");

            await ReplayDlp(record);
            CollectionAssert.AreEqual(repaired.Select(r => r.Id).ToArray(), DlpRows(record).Select(r => r.Id).ToArray());
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task CopilotDlpMerge_PairedLegacyReplay_KeepsDistinctAndUnknownMatches_AndOneCountedTurn(bool hasUnknownResource)
        {
            var shared = new string('Κ', 900);
            var common = new List<AccessedResource> { DlpResource(shared) };
            if (hasUnknownResource) common.Add(DlpResource(null));
            var runtime = NewDlpReplayRecord(common.Concat(new[] { DlpResource("Contoso runtime-only.docx") }).ToArray());
            var client = NewDlpReplayRecord(common.ToArray());
            await ReplayDlp(runtime, client);
            Execute(_connectionString, $@"
INSERT dbo.copilot_chat_duplicates (event_id, time_stamp, counted_event_id, reason)
SELECT event_id, time_stamp, '{client.Audit.Id}', 1 FROM dbo.copilot_chats WHERE event_id = '{runtime.Audit.Id}';
UPDATE dbo.copilot_dlp_events SET resource_name_id = NULL
WHERE copilot_chat_id = '{runtime.Audit.Id}' AND resource_name_id IN
    (SELECT id FROM dbo.copilot_event_accessed_resource_names WHERE [name] = REPLICATE(N'Κ', 850));
DELETE FROM dbo.copilot_dlp_events WHERE copilot_chat_id = '{client.Audit.Id}';
WITH copies AS (
    SELECT id, ROW_NUMBER() OVER (
        PARTITION BY resource_name_id ORDER BY id) AS n
    FROM dbo.copilot_dlp_events WHERE copilot_chat_id = '{runtime.Audit.Id}'
)
DELETE FROM copies WHERE n > 1;");

            await ReplayDlp(runtime, client);
            var rows = DlpRows(runtime, client);
            Assert.AreEqual(hasUnknownResource ? 3 : 2, rows.Length, "Shared long/unknown matches count once, and runtime-only evidence survives.");
            Assert.AreEqual(1, rows.Count(r => r.Name == new string('Κ', 850)));
            Assert.AreEqual(hasUnknownResource ? 1 : 0, rows.Count(r => r.Name == null));
            Assert.AreEqual(1, rows.Count(r => r.Name == "Contoso runtime-only.docx"));
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
                Assert.AreEqual(1, db.Database.SqlQuery<int>($@"
SELECT COUNT(*) FROM dbo.copilot_chats c
WHERE c.event_id IN ('{runtime.Audit.Id}', '{client.Audit.Id}') AND {CopilotTurnSql.CountedTurn("c")}").Single());

            await ReplayDlp(runtime);
            await ReplayDlp(client);
            CollectionAssert.AreEqual(rows.Select(r => r.Id).ToArray(), DlpRows(runtime, client).Select(r => r.Id).ToArray(),
                "Replaying either constituent must not multiply shared matches or move unrelated evidence.");
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task CopilotDlpMerge_NonReplayedMateStaysUnknown_UntilItsOwnPayloadDisambiguatesIt(bool mateWasUnnamed)
        {
            var shared = new string('Κ', 900);
            var runtime = NewDlpReplayRecord(DlpResource(shared));
            var client = NewDlpReplayRecord(DlpResource(mateWasUnnamed ? null : shared));
            await ReplayDlp(runtime, client);
            Execute(_connectionString, $@"
INSERT dbo.copilot_chat_duplicates (event_id, time_stamp, counted_event_id, reason)
SELECT event_id, time_stamp, '{client.Audit.Id}', 1 FROM dbo.copilot_chats WHERE event_id = '{runtime.Audit.Id}';
UPDATE dbo.copilot_dlp_events SET resource_name_id = NULL WHERE copilot_chat_id = '{client.Audit.Id}';
DELETE FROM dbo.copilot_dlp_events WHERE copilot_chat_id = '{runtime.Audit.Id}';");
            var legacyId = DlpRows(client).Single().Id;

            await ReplayDlp(runtime);
            var partial = DlpRows(runtime, client);
            Assert.AreEqual(2, partial.Length, "The non-replayed mate's NULL is not proof of this named resource.");
            Assert.IsTrue(partial.Any(r => r.Id == legacyId && r.Name == null));
            await ReplayDlp(runtime);
            CollectionAssert.AreEqual(partial.Select(r => r.Id).ToArray(), DlpRows(runtime, client).Select(r => r.Id).ToArray());

            await ReplayDlp(client);
            var complete = DlpRows(runtime, client);
            Assert.AreEqual(mateWasUnnamed ? 2 : 1, complete.Length,
                "Only the mate's own source can distinguish an unknown resource from an old copy of the named one.");
            Assert.AreEqual(mateWasUnnamed ? 1 : 0, complete.Count(r => r.Name == null));
            Assert.AreEqual(1, complete.Count(r => r.Name == new string('Κ', 850)));
            await ReplayDlp(runtime, client);
            CollectionAssert.AreEqual(complete.Select(r => r.Id).ToArray(), DlpRows(runtime, client).Select(r => r.Id).ToArray());
        }

        [TestMethod]
        public async Task CopilotDlpMerge_FailedLegacyReplacement_RollsBackBeforeRetry()
        {
            var record = NewDlpReplayRecord(DlpResource(new string('Κ', 900)));
            await ReplayDlp(record);
            Execute(_connectionString, $"UPDATE dbo.copilot_dlp_events SET resource_name_id = NULL WHERE copilot_chat_id = '{record.Audit.Id}';");
            var legacyId = DlpRows(record).Single().Id;
            Execute(_connectionString, $@"
CREATE TRIGGER dbo.contoso_dlp_insert_failure ON dbo.copilot_dlp_events AFTER INSERT AS
BEGIN
    IF EXISTS (SELECT 1 FROM inserted WHERE copilot_chat_id = '{record.Audit.Id}')
        THROW 50010, N'Synthetic DLP insert failure', 1;
END;");
            try
            {
                await Assert.ThrowsExceptionAsync<BatchSaveException>(() => ReplayDlp(record));
                Assert.AreEqual(legacyId, DlpRows(record).Single().Id);
                Assert.IsNull(DlpRows(record).Single().Name, "A failed replacement must not discard the old policy evidence.");
            }
            finally
            {
                Execute(_connectionString, "DROP TRIGGER dbo.contoso_dlp_insert_failure;");
            }
            await ReplayDlp(record);
            Assert.AreEqual(new string('Κ', 850), DlpRows(record).Single().Name);
        }

        private sealed class DlpReplayRecord
        {
            public CommonAuditEvent Audit { get; set; }
            public CopilotAuditLogContent Content { get; set; }
        }

        private sealed class DlpReplayRow
        {
            public int Id { get; set; }
            public string Name { get; set; }
            public bool Blocked { get; set; }
        }

        private static AccessedResource DlpResource(string name, string policy = "long-name-policy", string rule = "long-name-rule",
            string action = "BlockAccess", string type = "docx", string label = "long-name-label", bool blocked = true) =>
            new AccessedResource
            {
                Name = name, Type = type, SensitivityLabelId = label,
                PolicyDetails = new List<AccessedResourcePolicyDetail>
                {
                    new AccessedResourcePolicyDetail
                    {
                        PolicyId = policy, PolicyName = "Contoso policy",
                        Rules = new List<AccessedResourcePolicyRule>
                        {
                            new AccessedResourcePolicyRule
                            {
                                RuleId = rule, RuleName = "Contoso rule", RuleMode = blocked ? "Enforce" : "Audit only",
                                Actions = new List<string> { action }
                            }
                        }
                    }
                }
            };

        private static DlpReplayRecord NewDlpReplayRecord(params AccessedResource[] resources)
        {
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var audit = new CommonAuditEvent
                {
                    Id = Guid.NewGuid(), TimeStamp = new DateTime(2000, 1, 1),
                    User = new User { UserPrincipalName = $"dlp-replay-{Guid.NewGuid():N}@contoso.com" },
                    Operation = db.event_operations.SingleOrDefault(o => o.Name == "Contoso DLP replay")
                        ?? new EventOperation { Name = "Contoso DLP replay" }
                };
                db.AuditEventsCommon.Add(audit);
                db.SaveChanges();
                return new DlpReplayRecord
                {
                    Audit = audit,
                    Content = CopilotAuditLogContent.FromJson(JsonConvert.SerializeObject(new
                    {
                        Workload = "Copilot", Operation = "CopilotInteraction",
                        CopilotEventData = new { AppHost = "Word", AccessedResources = resources }
                    }))
                };
            }
        }

        private static async Task ReplayDlp(params DlpReplayRecord[] records)
        {
            using (var copilot = new CopilotAuditEventManager(_connectionString, new FakeCopilotMetadataLoader(),
                NullLogger.Instance, resolveResourceMetadata: false))
            using (var dlp = new DlpAuditEventManager(_connectionString, NullLogger.Instance))
            {
                foreach (var record in records)
                {
                    await copilot.SaveSingleCopilotEventToSqlStaging(record.Content, record.Audit);
                    await dlp.SaveCopilotDlpMatchesToSqlStaging(record.Content, record.Audit);
                }
                await copilot.CommitAllChanges();
                await dlp.CommitAllChanges();
            }
        }

        private static DlpReplayRow[] DlpRows(params DlpReplayRecord[] records)
        {
            var ids = string.Join(",", records.Select(r => $"'{r.Audit.Id}'"));
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
                return db.Database.SqlQuery<DlpReplayRow>($@"
SELECT x.id AS Id, n.[name] AS Name, x.is_blocked AS Blocked
FROM dbo.copilot_dlp_events x
LEFT JOIN dbo.copilot_event_accessed_resource_names n ON n.id = x.resource_name_id
WHERE x.copilot_chat_id IN ({ids}) ORDER BY x.id").ToArray();
        }

        /// <summary>
        /// Every aggregate in one pass, against seeded data whose expected answers are known.
        /// </summary>
        [TestMethod]
        public async Task SummaryExecutesEveryQueryAndCountsBlockedSeparatelyFromAudited()
        {
            var now = DateTime.UtcNow;

            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var user = new User { UserPrincipalName = "ada@contoso.com" };
                db.users.Add(user);

                var agent = new CopilotAgent { AgentID = "CopilotStudio.Declarative.demo", Name = "Contoso HR Agent" };
                db.CopilotAgents.Add(agent);

                // audit_events.operation_id is a real foreign key, so the operation has to exist.
                var operation = new EventOperation { Name = "CopilotInteraction" };
                db.event_operations.Add(operation);

                var policy = new DlpPolicy { PolicyId = "pol-1", Name = "Block Copilot on Confidential" };
                db.dlp_policies.Add(policy);
                var action = new DlpAction { Name = "BlockAccess" };
                db.dlp_actions.Add(action);
                var label = new SensitivityLabel { LabelId = "00000000-0000-0000-0000-00000000c001" };
                db.SensitivityLabels.Add(label);
                db.SaveChanges();

                var rule = new DlpRule
                {
                    RuleId = "rule-1",
                    Name = "Confidential label",
                    DlpPolicyId = policy.ID,
                    Severity = "High",
                    RuleMode = "Enforce",
                };
                db.dlp_rules.Add(rule);
                db.SaveChanges();

                // Two interactions in the window: one blocked, one audited-only.
                for (int i = 0; i < 2; i++)
                {
                    var eventId = Guid.NewGuid();
                    db.AuditEventsCommon.Add(new CommonAuditEvent
                    {
                        Id = eventId,
                        TimeStamp = now.AddDays(-1),
                        User = user,
                        Operation = operation,
                    });
                    db.CopilotChats.Add(new CopilotChat
                    {
                        EventID = eventId,
                        AppHost = "BizChat",
                        Agent = agent,
                        UserId = user.ID,
                        TimeStampUtc = now.AddDays(-1),
                    });
                    db.SaveChanges();

                    db.copilot_dlp_events.Add(new CopilotDlpEvent
                    {
                        ChatId = eventId,
                        DlpPolicyId = policy.ID,
                        DlpRuleId = rule.ID,
                        DlpActionId = action.ID,
                        SensitivityLabelId = label.ID,
                        IsBlocked = i == 0,
                    });
                    db.dlp_rule_matches.Add(new DlpRuleMatch
                    {
                        EventId = eventId,
                        DlpPolicyId = policy.ID,
                        DlpRuleId = rule.ID,
                        DlpActionId = action.ID,
                        IsBlocked = i == 0,
                    });
                }

                // Outside the 28-day window: must be excluded from every figure.
                var oldEventId = Guid.NewGuid();
                db.AuditEventsCommon.Add(new CommonAuditEvent { Id = oldEventId, TimeStamp = now.AddDays(-200), User = user, Operation = operation });
                db.CopilotChats.Add(new CopilotChat
                {
                    EventID = oldEventId,
                    Agent = agent,
                    UserId = user.ID,
                    TimeStampUtc = now.AddDays(-200),
                });
                db.SaveChanges();
                db.copilot_dlp_events.Add(new CopilotDlpEvent
                {
                    ChatId = oldEventId,
                    DlpPolicyId = policy.ID,
                    DlpRuleId = rule.ID,
                    IsBlocked = true,
                });
                db.SaveChanges();
            }

            var summary = await NewController().BuildSummaryAsync(28);

            Assert.AreEqual(1, summary.CopilotBlockedCount, "One blocked event falls inside the window.");
            Assert.AreEqual(1, summary.CopilotAuditedCount, "One audited-only event falls inside the window.");
            Assert.AreEqual(1, summary.UsersImpacted);
            Assert.AreEqual(1, summary.AgentsImpacted);
            Assert.AreEqual(1, summary.PoliciesInvolved);

            // The ranked tables - these are the GroupBy projections most at risk of not translating.
            Assert.AreEqual("Contoso HR Agent", summary.TopAgents.Single().Name);
            Assert.AreEqual(1, summary.TopAgents.Single().BlockedCount);
            Assert.AreEqual(1, summary.TopAgents.Single().AuditedCount);
            Assert.AreEqual(1, summary.TopAgents.Single().UsersAffected);

            // Per-agent policy attribution: "which policies blocked THIS agent". The separate Agents
            // and Policies tables cannot answer this, which is the whole reason the breakdown exists.
            var agentPolicies = summary.TopAgents.Single().Policies;
            Assert.IsNotNull(agentPolicies, "An agent row must carry its policy breakdown.");
            Assert.AreEqual(1, agentPolicies.Count);
            Assert.AreEqual("Block Copilot on Confidential", agentPolicies.Single().Name);
            Assert.AreEqual(1, agentPolicies.Single().BlockedCount, "One of this agent's two events was a block.");
            Assert.AreEqual(1, agentPolicies.Single().AuditedCount);

            // Exercises SqlFunctions.StringConvert, which EF only translates at run time.
            Assert.AreEqual("ada@contoso.com", summary.TopUsers.Single().Name);
            Assert.IsFalse(summary.TopUsers.Single().Id.Contains(" "), "The user id must be trimmed of STR() padding.");

            // Per-user policy attribution, matched back on the integer id rather than STR()'s formatting.
            var userPolicies = summary.TopUsers.Single().Policies;
            Assert.IsNotNull(userPolicies, "A person row must carry its policy breakdown.");
            Assert.AreEqual(1, userPolicies.Count);
            Assert.AreEqual("Block Copilot on Confidential", userPolicies.Single().Name);
            Assert.AreEqual(1, userPolicies.Single().BlockedCount, "One of this person's two events was a block.");
            Assert.AreEqual(1, userPolicies.Single().AuditedCount);

            Assert.AreEqual("Block Copilot on Confidential", summary.TopPolicies.Single().Name);
            Assert.AreEqual("00000000-0000-0000-0000-00000000c001", summary.TopSensitivityLabels.Single().Name);

            // Exercises DbFunctions.TruncateTime.
            Assert.AreEqual(1, summary.Trend.Count, "Both in-window events fall on the same day.");
            Assert.AreEqual(1, summary.Trend.Single().BlockedCount);
            Assert.AreEqual(1, summary.Trend.Single().AuditedCount);

            // Tenant-wide feed, reported separately and never merged with the Copilot figures.
            Assert.AreEqual(1, summary.TenantBlockedCount);
            Assert.AreEqual(1, summary.TenantAuditedCount);
            Assert.AreEqual("Block Copilot on Confidential", summary.TenantTopPolicies.Single().Name);
            Assert.IsNull(summary.TenantTopPolicies.Single().UsersAffected,
                "DLP.All records carry no user attribution worth ranking, so this stays null.");
            Assert.IsNull(summary.TopPolicies.Single().Policies,
                "Only agent rows carry a nested breakdown; a policy row nesting policies would be meaningless.");

            // Both sources describe one person, so neither gives figures to a reader without See PII.
            var aggregateOnly = await NewController().BuildSummaryAsync(28, includeIndividuals: false);
            Assert.AreEqual(0, aggregateOnly.TopUsers.Count, "The top-users rows are sign-in names.");
            Assert.IsNull(aggregateOnly.UsersImpacted);
            Assert.AreEqual(0, aggregateOnly.TopAgents.Count, "One person's agent is withheld.");
            Assert.AreEqual(0, aggregateOnly.TopPolicies.Count + aggregateOnly.TopSensitivityLabels.Count + aggregateOnly.TenantTopPolicies.Count);
            Assert.AreEqual(0, aggregateOnly.WithheldRows);
            Assert.AreEqual(5, aggregateOnly.MinimumGroupSize);
            Assert.IsNull(summary.MinimumGroupSize, "A See PII reader is shown every row, as before.");
            Assert.AreEqual(0, summary.WithheldRows);
        }

        /// <summary>
        /// The floor a reader without See PII is held to (#844). The release review's example: policies with 100, 25 and 7
        /// blocked matches, the 7 two people's, beside 132 blocked matches in all. Leaving out only the 7 gave it back as
        /// 132 - 100 - 25, so whenever a table leaves out a row of fewer than five people, the smallest row it still lists - by
        /// people, not by its place in the ranking - goes too, and the total less the rows listed always holds a row of five or
        /// more. The same in every table, including matches with nobody to count. A table with no small row is shown
        /// as it is, but without agent-level policy details.
        /// </summary>
        [TestMethod]
        public void WithoutSmallGroups_LeavesOutTheSmallestRowListedBesideASmallOne_SoNoTotalLessTheRowsListedIsOneSmallRow()
        {
            DlpImpactRow Row(string id, int blocked, int people, List<DlpImpactRow> policies = null) => new DlpImpactRow
            {
                Id = id,
                Name = "Contoso " + id,
                BlockedCount = blocked,
                UsersAffected = people,
                People = people,
                BlockedPeople = people,
                Policies = policies,
            };

            var summary = new DlpSummary
            {
                CopilotBlockedCount = 132,
                TenantBlockedCount = 132,
                TopAgents = new List<DlpImpactRow>
                {
                    Row("agent-busy", 132, 40, new List<DlpImpactRow> { Row("agent-policy-1", 100, 30), Row("agent-policy-2", 25, 8), Row("agent-policy-3", 7, 2) }),
                    Row("agent-quiet", 9, 6),
                },
                TopPolicies = new List<DlpImpactRow> { Row("policy-1", 100, 30), Row("policy-2", 25, 8), Row("policy-3", 7, 2) },
                // Ranked by blocked matches, but the fewest people are behind the first.
                TopSensitivityLabels = new List<DlpImpactRow> { Row("label-1", 100, 6), Row("label-2", 25, 30), Row("label-3", 7, 2) },
                TenantTopPolicies = new List<DlpImpactRow> { Row("tenant-policy-1", 100, 30), Row("tenant-policy-2", 25, 8), Row("tenant-policy-3", 7, 0) },
            };

            DlpAPIController.WithoutSmallGroups(summary, 5);

            CollectionAssert.AreEqual(new[] { "policy-1" }, summary.TopPolicies.Select(r => r.Id).ToArray(),
                "The 7 two people had is left out, and the 25, the smallest policy listed beside it, goes too.");
            Assert.AreEqual(32, summary.CopilotBlockedCount - summary.TopPolicies.Sum(r => r.BlockedCount),
                "132 less the policies listed is the 25 and the 7 together - never the 7 on its own.");

            CollectionAssert.AreEqual(new[] { "label-2" }, summary.TopSensitivityLabels.Select(r => r.Id).ToArray(),
                "The smallest label listed is the one with the fewest people, wherever it ranks.");
            Assert.AreEqual(107, summary.CopilotBlockedCount - summary.TopSensitivityLabels.Sum(r => r.BlockedCount));

            CollectionAssert.AreEqual(new[] { "tenant-policy-1" }, summary.TenantTopPolicies.Select(r => r.Id).ToArray(),
                "Matches with nobody to count are left out as a small row is - nothing says they are five people's - and take "
                + "the smallest policy listed with them.");
            Assert.AreEqual(32, summary.TenantBlockedCount - summary.TenantTopPolicies.Sum(r => r.BlockedCount));

            CollectionAssert.AreEqual(new[] { "agent-busy", "agent-quiet" }, summary.TopAgents.Select(r => r.Id).ToArray(),
                "A table with no row of fewer than five people, and nothing past the rows it lists, is shown as it is.");
            Assert.IsNull(summary.TopAgents[0].Policies, "Policy details by agent are not served without See PII.");

            Assert.AreEqual(6, summary.WithheldRows, "Two rows from each of the policy, label and tenant policy tables.");
            Assert.AreEqual("0|2|2|2", DescribeWithheld(summary.WithheldRowsByTable), "Table by table, so a table left empty can say so.");
            Assert.AreEqual(5, summary.MinimumGroupSize);
        }

        /// <summary>
        /// A table lists the first <see cref="DlpAPIController.TopN"/> rows of a ranking read one row longer. A row past them is
        /// in the totals but not in the table, as a row left out is, and can be one of fewer than five people: with exactly one
        /// such row past the cut and every row listed of five or more, the table still leaves out its smallest row listed, so
        /// the totals less the rows listed are never that row's alone. A table that ends within its rows loses nothing.
        /// </summary>
        [TestMethod]
        public void WithoutSmallGroups_ATableThatGoesOnPastTheRowsItLists_LeavesOutItsSmallestRowListed()
        {
            var top = DlpAPIController.TopN;

            // Ranked by blocked matches. Listed: rows of 11 to 30 people, but for the twelfth, of five. Past the cut: two people.
            List<DlpImpactRow> Ranked(string prefix, int rows) => Enumerable.Range(1, rows).Select(i => new DlpImpactRow
            {
                Id = prefix + "-" + i.ToString("D2", CultureInfo.InvariantCulture),
                Name = "Contoso " + prefix + " " + i.ToString(CultureInfo.InvariantCulture),
                BlockedCount = 100 - i,
                People = i > top ? 2 : i == 12 ? 5 : 10 + i,
                BlockedPeople = i > top ? 2 : i == 12 ? 5 : 10 + i,
            }).ToList();

            var summary = new DlpSummary
            {
                TopAgents = Ranked("agent", top + 1),
                TopPolicies = Ranked("policy", top + 1),
                TopSensitivityLabels = Ranked("label", top + 1),
                TenantTopPolicies = Ranked("tenant-policy", top),
            };

            DlpAPIController.WithoutSmallGroups(summary, 5);

            foreach (var (table, rows) in new[]
            {
                ("agents", summary.TopAgents),
                ("policies", summary.TopPolicies),
                ("labels", summary.TopSensitivityLabels),
            })
            {
                Assert.AreEqual(top - 1, rows.Count, table + ": the row past the cut counts as a row left out.");
                Assert.IsFalse(rows.Any(r => r.Id.EndsWith("-12", StringComparison.Ordinal)), table + ": the smallest row listed goes.");
                Assert.IsFalse(rows.Any(r => r.Id.EndsWith("-21", StringComparison.Ordinal)), table + ": a row past the cut is never shown.");
            }

            Assert.AreEqual(top, summary.TenantTopPolicies.Count, "A table that ends within its rows, none small, is shown as it is.");
            Assert.AreEqual(3, summary.WithheldRows, "One of the rows listed, from each table that goes on.");
            Assert.AreEqual("1|1|1|0", DescribeWithheld(summary.WithheldRowsByTable));
        }

        /// <summary>
        /// #844: a row of many people can hold one or two who were blocked, so each verdict is held to the floor on its own
        /// people. A count withheld is in the total beside the table, so the listed count with the fewest people goes with it
        /// unless five or more people are already behind what is withheld. The same for the matches with no agent, policy or
        /// label, which are in the totals and in no row, and for the days of the trend.
        /// </summary>
        [TestMethod]
        public void WithoutSmallGroups_WithholdsAVerdictOfFewPeople_InARowOfMany_AndWhatWouldGiveItBack()
        {
            DlpImpactRow Row(string id, int blocked, int blockedPeople, int audited, int auditedPeople) => new DlpImpactRow
            {
                Id = id,
                Name = "Contoso " + id,
                BlockedCount = blocked,
                BlockedPeople = blockedPeople,
                AuditedCount = audited,
                AuditedPeople = auditedPeople,
                UsersAffected = 40,
                People = 40,
            };
            string Describe(IEnumerable<DlpImpactRow> rows) => string.Join(" ", rows.Select(r => $"{r.Id}:{r.BlockedCount?.ToString() ?? "-"}/{r.AuditedCount?.ToString() ?? "-"}"));

            var summary = new DlpSummary
            {
                // Two people's nine blocks, beside rows of twelve and thirty blocked people.
                TopAgents = new List<DlpImpactRow> { Row("a", 90, 30, 50, 20), Row("b", 40, 12, 60, 25), Row("c", 9, 2, 70, 30) },
                // Two withheld counts of two and four people are six people's together, but either can be only one more
                // than the other's: the listed count of the fewest people goes with them all the same.
                TopPolicies = new List<DlpImpactRow> { Row("a", 90, 30, 5, 5), Row("b", 8, 4, 0, 0), Row("c", 7, 2, 6, 6) },
                // Every row is five people's or more; three people's audited matches have no label.
                TopSensitivityLabels = new List<DlpImpactRow> { Row("a", 90, 30, 50, 20), Row("b", 40, 12, 60, 25) },
                TenantTopPolicies = new List<DlpImpactRow> { Row("a", 90, 30, 0, 0), Row("b", 40, 12, 0, 0) },
                Trend = new List<DlpTrendPoint>
                {
                    new DlpTrendPoint { BlockedCount = 60, BlockedPeople = 30, AuditedCount = 0 },
                    new DlpTrendPoint { BlockedCount = 3, BlockedPeople = 1, AuditedCount = 9, AuditedPeople = 9 },
                    new DlpTrendPoint { BlockedCount = 20, BlockedPeople = 6, AuditedCount = 30, AuditedPeople = 12 },
                },
            };

            DlpAPIController.WithoutSmallGroups(summary, 5, new DlpAPIController.UnlistedPeople { NoLabelAudited = 3 });

            Assert.AreEqual("a:90/50 c:-/70 b:-/60", Describe(summary.TopAgents), "The nine go, and the forty of the fewest people with "
                + "them. A row with a withheld count is listed after the rest, by the figures it shows: its place would bound the hidden one.");
            Assert.AreEqual("a:-/5 b:-/0 c:-/6", Describe(summary.TopPolicies.OrderBy(r => r.Id)));
            Assert.AreEqual("b:40/60 a:90/-", Describe(summary.TopSensitivityLabels.OrderBy(r => r.AuditedCount == null)),
                "The audited total less the labels listed was three people's matches with no label.");
            Assert.AreEqual("a:90/0 b:40/0", Describe(summary.TenantTopPolicies), "Nothing is withheld where nothing is a few people's.");
            Assert.AreEqual("60/0 -/9 -/30", string.Join(" ", summary.Trend.Select(d => $"{d.BlockedCount?.ToString() ?? "-"}/{d.AuditedCount?.ToString() ?? "-"}")));

            Assert.AreEqual(0, summary.WithheldRows, "The rows themselves are all listed.");
        }

        /// <summary>
        /// #844 end to end, unfiltered and under a filter: 25 people each audited once, and 0, 1, 4, 5 or 20 of them also
        /// blocked, by the same policy, agent and label on both feeds. The blocked figures are the blocked people's alone, so
        /// one to four of them get them withheld everywhere they appear; the audited figures are 25 people's and stay.
        /// </summary>
        /// <remarks>On clocks before every other test's rows, so these figures are this test's alone.</remarks>
        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(4)]
        [DataRow(5)]
        [DataRow(20)]
        public async Task Summary_WithoutSeePii_WithholdsTheBlockedFigures_WhenOneToFourPeopleWereBlocked(int blockedPeople)
        {
            var now = new DateTime(1980 + blockedPeople, 5, 15, 12, 0, 0, DateTimeKind.Utc);
            var suffix = blockedPeople.ToString("D2", CultureInfo.InvariantCulture);
            int[] people;
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var operation = new EventOperation { Name = "ContosoDlpVerdict" + suffix };
                var agent = new CopilotAgent { AgentID = "contoso-verdict-" + suffix, Name = "Contoso Verdict Agent" };
                var policy = new DlpPolicy { PolicyId = "contoso-verdict-policy-" + suffix, Name = "Contoso Verdict Policy" };
                var label = new SensitivityLabel { LabelId = "00000000-0000-0000-0000-0000000844" + suffix };
                var users = Enumerable.Range(1, 25).Select(i => new User { UserPrincipalName = $"dlp-verdict-{suffix}-{i}@contoso.com" }).ToList();
                db.event_operations.Add(operation);
                db.CopilotAgents.Add(agent);
                db.dlp_policies.Add(policy);
                db.SensitivityLabels.Add(label);
                db.users.AddRange(users);
                db.SaveChanges();
                people = users.Select(u => u.ID).ToArray();

                SeedBlockedMatches(db, operation, users, agent, policy, label, users.Count, now.AddDays(-1));
                Execute(_connectionString, $@"
UPDATE e SET is_blocked = 0 FROM dbo.copilot_dlp_events AS e JOIN dbo.copilot_chats AS c ON c.event_id = e.copilot_chat_id WHERE c.user_id IN ({string.Join(",", people)});
UPDATE m SET is_blocked = 0 FROM dbo.dlp_rule_matches AS m JOIN dbo.audit_events AS ae ON ae.id = m.event_id WHERE ae.user_id IN ({string.Join(",", people)});");
                if (blockedPeople > 0) SeedBlockedMatches(db, operation, users.Take(blockedPeople).ToList(), agent, policy, label, blockedPeople * 2, now.AddDays(-1));
            }

            var withheld = blockedPeople >= 1 && blockedPeople <= 4;
            var controller = new DlpAPIController(new ConnectionStringAnalyticsDbContextFactory(_connectionString), utcNow: () => now);
            foreach (var scope in new[] { null, ReportUserScope.ForUsers(people) })
            {
                var because = scope == null ? " (unfiltered)" : " (under a filter)";
                var named = await controller.BuildSummaryAsync(7, includeIndividuals: true, scope: scope);
                var anonymous = await controller.BuildSummaryAsync(7, includeIndividuals: false, scope: scope);

                int? Blocked(int count) => withheld ? (int?)null : count;
                void Check(DlpSummary summary, Func<int, int?> blocked, string who)
                {
                    Assert.AreEqual(blocked(blockedPeople * 2), summary.CopilotBlockedCount, who + because);
                    Assert.AreEqual(blocked(blockedPeople), summary.UsersImpacted, who + because);
                    Assert.AreEqual(blocked(blockedPeople > 0 ? 1 : 0), summary.AgentsImpacted, who + because);
                    Assert.AreEqual(25, summary.CopilotAuditedCount, who + because);
                    Assert.AreEqual(1, summary.PoliciesInvolved, who + because);
                    Assert.AreEqual(blocked(blockedPeople * 2), summary.TenantBlockedCount, who + because);
                    Assert.AreEqual(25, summary.TenantAuditedCount, who + because);
                    foreach (var row in new[] { summary.TopAgents, summary.TopPolicies, summary.TopSensitivityLabels, summary.TenantTopPolicies }.Select(t => t.Single()))
                    {
                        Assert.AreEqual(blocked(blockedPeople * 2), row.BlockedCount, row.Name + who + because);
                        Assert.AreEqual(25, row.AuditedCount, row.Name + who + because);
                    }

                    Assert.AreEqual(blocked(blockedPeople * 2), summary.Trend.Single().BlockedCount, who + because);
                    Assert.AreEqual(25, summary.Trend.Single().AuditedCount, who + because);
                }

                Check(named, count => count, " with See PII");
                Check(anonymous, Blocked, " without See PII");
                Assert.IsNull(anonymous.CopilotWithheld, "The source itself is 25 people's" + because);
            }
        }

        /// <summary>
        /// The people behind the governance totals, end to end: 25 people each used Copilot once with every signal reported and
        /// clear, and 0, 1, 4, 5 or 20 of them once more with every signal raised.
        /// </summary>
        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(4)]
        [DataRow(5)]
        [DataRow(20)]
        public async Task Governance_WithoutSeePii_WithholdsTheSignalsOfOneToFourPeople(int raisedPeople)
        {
            var now = DateTime.UtcNow;
            var suffix = raisedPeople.ToString("D2", CultureInfo.InvariantCulture);
            int[] people;
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var operation = new EventOperation { Name = "ContosoGovernancePeople" + suffix };
                var label = new SensitivityLabel { LabelId = "00000000-0000-0000-0000-0000000845" + suffix };
                var model = new CopilotAIModel { Name = "contoso-people-model-" + suffix };
                var plugin = new CopilotAISystemPlugin { PluginId = "Contoso.People." + suffix };
                var users = Enumerable.Range(1, 25).Select(i => new User { UserPrincipalName = $"governance-people-{suffix}-{i}@contoso.com" }).ToList();
                db.event_operations.Add(operation);
                db.SensitivityLabels.Add(label);
                db.CopilotAIModels.Add(model);
                db.CopilotAISystemPlugins.Add(plugin);
                db.users.AddRange(users);
                db.SaveChanges();
                people = users.Select(u => u.ID).ToArray();

                void Interaction(User user, bool raised)
                {
                    var chat = Guid.NewGuid();
                    db.AuditEventsCommon.Add(new CommonAuditEvent { Id = chat, TimeStamp = now.AddDays(-2), User = user, Operation = operation });
                    db.CopilotChats.Add(new CopilotChat { EventID = chat, UserId = user.ID, TimeStampUtc = now.AddDays(-2) });
                    db.SaveChanges();
                    db.CopilotMessages.Add(new CopilotMessage { ChatId = chat, MessageId = chat.ToString("N"), IsPrompt = true, JailbreakDetected = raised });
                    db.CopilotEventAccessedResources.Add(new CopilotEventAccessedResource { ChatId = chat, XpiaDetected = raised, SensitivityLabelId = raised ? label.ID : (int?)null });
                    if (!raised) return;
                    db.CopilotEventAIModels.Add(new CopilotEventAIModel { ChatId = chat, ModelId = model.ID });
                    db.CopilotEventAISystemPlugins.Add(new CopilotEventAISystemPlugin { ChatId = chat, AISystemPluginId = plugin.ID });
                }

                foreach (var user in users) Interaction(user, raised: false);
                foreach (var user in users.Take(raisedPeople)) Interaction(user, raised: true);
                db.SaveChanges();
            }

            var named = await NewController().BuildGovernanceAsync(28, ReportUserScope.ForUsers(people));
            var anonymous = named.WithoutFewPeople(5);

            string Raised(int count) => raisedPeople >= 1 && raisedPeople <= 4 ? "" : count.ToString(CultureInfo.InvariantCulture);
            string Expected(string raised, int modelsListed)
            {
                var mix = string.Join(",", Enumerable.Repeat("contoso-people-model-" + suffix + "=" + raisedPeople, modelsListed));
                var plugins = string.Join(",", Enumerable.Repeat("Contoso.People." + suffix + "=" + raisedPeople, modelsListed));
                var all = 25 + raisedPeople;
                return $"{all};{raised}/{all};{raised}/{all};{raised}/{all}/{all};{raised}:{mix};{raised}:{plugins}";
            }

            Assert.AreEqual(Expected(raisedPeople.ToString(CultureInfo.InvariantCulture), raisedPeople > 0 ? 1 : 0), DescribeGovernance(named));
            Assert.AreEqual(Expected(Raised(raisedPeople), raisedPeople >= 5 ? 1 : 0), DescribeGovernance(anonymous));
        }

        /// <summary>
        /// The release review's example end to end, unfiltered and under a filter: one agent's 132 blocked matches, 100 of
        /// them under one policy and label from ten people, 25 under another from five and 7 under a third from two - and the
        /// same matches on the DLP.All feed. A reader without See PII is shown neither the 7 nor the 25 in any table and
        /// receives no agent policy breakdown. A reader with See PII is shown every row, as before.
        /// </summary>
        /// <remarks>On a clock fixed in March 2019, years before every other test's rows, so these figures are this test's alone.</remarks>
        [TestMethod]
        public async Task Summary_WithoutSeePii_NoTotalLessTheRowsListedIsOneSmallRow_AndWithSeePiiEveryRowIsListed()
        {
            var now = new DateTime(2019, 3, 15, 12, 0, 0, DateTimeKind.Utc);
            var people = new List<int>();

            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var operation = new EventOperation { Name = "CopilotInteractionBesideTheTotals" };
                db.event_operations.Add(operation);
                var agent = new CopilotAgent { AgentID = "CopilotStudio.Declarative.totals", Name = "Contoso Totals Agent" };
                db.CopilotAgents.Add(agent);
                db.SaveChanges();

                foreach (var (suffix, blocked, persons) in new[] { ("1", 100, 10), ("2", 25, 5), ("3", 7, 2) })
                {
                    var policy = new DlpPolicy { PolicyId = "pol-totals-" + suffix, Name = "Contoso totals policy " + suffix };
                    var label = new SensitivityLabel { LabelId = "00000000-0000-0000-0000-00000000d10" + suffix };
                    var users = Enumerable.Range(1, persons).Select(i => new User { UserPrincipalName = $"totals{suffix}-{i}@contoso.com" }).ToList();
                    db.dlp_policies.Add(policy);
                    db.SensitivityLabels.Add(label);
                    db.users.AddRange(users);
                    db.SaveChanges();
                    people.AddRange(users.Select(u => u.ID));

                    SeedBlockedMatches(db, operation, users, agent, policy, label, blocked, now.AddDays(-1));
                }
            }

            var controller = new DlpAPIController(new ConnectionStringAnalyticsDbContextFactory(_connectionString), utcNow: () => now);
            foreach (var scope in new[] { null, ReportUserScope.ForUsers(people) })
            {
                var because = scope == null ? " (unfiltered)" : " (under a filter)";

                var named = await controller.BuildSummaryAsync(7, includeIndividuals: true, scope: scope);
                Assert.AreEqual(132, named.CopilotBlockedCount, because);
                foreach (var (table, rows) in new[]
                {
                    ("policies", named.TopPolicies),
                    ("labels", named.TopSensitivityLabels),
                    ("tenant policies", named.TenantTopPolicies),
                    ("the agent's policies", named.TopAgents.Single().Policies),
                })
                {
                    CollectionAssert.AreEqual(new[] { 100, 25, 7 }, rows.Select(r => r.BlockedCount).ToArray(),
                        table + ": a reader with See PII is shown every row, as before" + because);
                }

                Assert.IsNull(named.MinimumGroupSize, because);
                Assert.AreEqual(0, named.WithheldRows, because);
                Assert.IsNull(named.WithheldRowsByTable, because);

                var anonymous = await controller.BuildSummaryAsync(7, includeIndividuals: false, scope: scope);
                Assert.AreEqual(132, anonymous.CopilotBlockedCount, "The totals stay" + because);
                Assert.AreEqual(132, anonymous.TenantBlockedCount, because);
                var agentRow = anonymous.TopAgents.Single();
                Assert.AreEqual(17, agentRow.UsersAffected, "Seventeen people's agent is listed" + because);
                Assert.IsNull(agentRow.Policies, "Even an otherwise publishable policy must not be attributed to this agent" + because);
                var agentJson = Newtonsoft.Json.Linq.JObject.FromObject(agentRow);
                Assert.IsNull(agentJson.Property("policies"), "The response must omit the breakdown, not send it as an empty list" + because);
                foreach (var (table, total, rows) in new[]
                {
                    ("policies", anonymous.CopilotBlockedCount, anonymous.TopPolicies),
                    ("labels", anonymous.CopilotBlockedCount, anonymous.TopSensitivityLabels),
                    ("tenant policies", anonymous.TenantBlockedCount, anonymous.TenantTopPolicies),
                })
                {
                    CollectionAssert.AreEqual(new[] { 100 }, rows.Select(r => r.BlockedCount).ToArray(),
                        table + ": the 7 two people had is left out, and the 25 listed beside it goes too" + because);
                    Assert.AreEqual(32, total - rows.Sum(r => r.BlockedCount),
                        table + ": the total less the rows listed is the 25 and the 7 together, never the 7" + because);
                }

                Assert.AreEqual(6, anonymous.WithheldRows, "Two rows from each of the policy, label and tenant policy tables" + because);
                Assert.AreEqual("0|2|2|2", DescribeWithheld(anonymous.WithheldRowsByTable), because);
                Assert.AreEqual(5, anonymous.MinimumGroupSize, because);
            }
        }

        /// <summary>
        /// A table cut at <see cref="DlpAPIController.TopN"/> rows, end to end, unfiltered and under a filter: twenty agents,
        /// policies and labels of five people each and, ranked after them, one of two people - exactly one small row past the
        /// cut. A reader with See PII is shown the first twenty, as before. A reader without it is not shown the row past the
        /// cut either, but the totals less the rows listed would be its figures alone, so the table also leaves out its
        /// smallest row listed: of twenty rows of five people, the first by id.
        /// </summary>
        /// <remarks>On a clock fixed in March 2018, years before every other test's rows, so these figures are this test's alone.</remarks>
        [TestMethod]
        public async Task Summary_WithoutSeePii_ATableWithOneSmallRowPastItsTwentyRows_LeavesOutItsSmallestRowListed()
        {
            var now = new DateTime(2018, 3, 15, 12, 0, 0, DateTimeKind.Utc);
            var top = DlpAPIController.TopN;
            List<int> people;

            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var operation = new EventOperation { Name = "CopilotInteractionPastTheCut" };
                db.event_operations.Add(operation);
                var users = Enumerable.Range(1, 5).Select(i => new User { UserPrincipalName = $"cut-{i}@contoso.com" }).ToList();
                db.users.AddRange(users);
                db.SaveChanges();
                people = users.Select(u => u.ID).ToList();

                for (var row = 1; row <= top + 1; row++)
                {
                    var id = row.ToString("D2", CultureInfo.InvariantCulture);
                    var agent = new CopilotAgent { AgentID = "CopilotStudio.Declarative.cut" + id, Name = "Contoso Cut Agent " + id };
                    var policy = new DlpPolicy { PolicyId = "pol-cut-" + id, Name = "Contoso cut policy " + id };
                    var label = new SensitivityLabel { LabelId = "00000000-0000-0000-0000-0000000e00" + id };
                    db.CopilotAgents.Add(agent);
                    db.dlp_policies.Add(policy);
                    db.SensitivityLabels.Add(label);
                    db.SaveChanges();

                    // A match for each of five people on every row listed; for two people on the row past the cut.
                    var who = row <= top ? users : users.Take(2).ToList();
                    SeedBlockedMatches(db, operation, who, agent, policy, label, who.Count, now.AddDays(-1));
                }
            }

            string[] Rows(int first, int last) =>
                Enumerable.Range(first, last - first + 1).Select(i => i.ToString("D2", CultureInfo.InvariantCulture)).ToArray();
            string[] Ids(IEnumerable<DlpImpactRow> rows) => rows.Select(r => r.Id.Substring(r.Id.Length - 2)).ToArray();

            var controller = new DlpAPIController(new ConnectionStringAnalyticsDbContextFactory(_connectionString), utcNow: () => now);
            foreach (var scope in new[] { null, ReportUserScope.ForUsers(people) })
            {
                var because = scope == null ? " (unfiltered)" : " (under a filter)";
                var named = await controller.BuildSummaryAsync(7, includeIndividuals: true, scope: scope);
                var anonymous = await controller.BuildSummaryAsync(7, includeIndividuals: false, scope: scope);

                foreach (var (table, listed, shown) in new[]
                {
                    ("agents", named.TopAgents, anonymous.TopAgents),
                    ("policies", named.TopPolicies, anonymous.TopPolicies),
                    ("labels", named.TopSensitivityLabels, anonymous.TopSensitivityLabels),
                    ("tenant policies", named.TenantTopPolicies, anonymous.TenantTopPolicies),
                })
                {
                    CollectionAssert.AreEquivalent(Rows(1, top), Ids(listed), table + ": a reader with See PII is shown the first twenty, as before" + because);
                    CollectionAssert.AreEquivalent(Rows(2, top), Ids(shown),
                        table + ": the row past the cut counts as one left out, so the smallest row listed goes too" + because);
                }

                Assert.AreEqual(102, anonymous.CopilotBlockedCount, because);
                Assert.AreEqual(7, anonymous.CopilotBlockedCount - anonymous.TopPolicies.Sum(r => r.BlockedCount),
                    "The total less the policies listed is the row past the cut with the first one's five - never its two alone" + because);
                Assert.IsTrue(anonymous.TopAgents.All(a => a.Policies == null), "Per-agent policy details are withheld even when each has five contributors" + because);
                Assert.AreEqual(4, anonymous.WithheldRows, "One of the rows listed, from each table" + because);
                Assert.AreEqual("1|1|1|1", DescribeWithheld(anonymous.WithheldRowsByTable), because);
                Assert.AreEqual(0, named.WithheldRows, because);
                Assert.IsNull(named.MinimumGroupSize, because);
            }
        }

        /// <summary>
        /// <paramref name="blocked"/> blocked Copilot interactions with <paramref name="agent"/> at <paramref name="when"/>,
        /// taken by each of <paramref name="users"/> in turn, each matched by <paramref name="policy"/> on content labelled
        /// <paramref name="label"/> - and the same matches on the DLP.All feed.
        /// </summary>
        private static void SeedBlockedMatches(AnalyticsEntitiesContext db, EventOperation operation, IReadOnlyList<User> users,
            CopilotAgent agent, DlpPolicy policy, SensitivityLabel label, int blocked, DateTime when)
        {
            var interactions = new List<Guid>();
            for (var i = 0; i < blocked; i++)
            {
                var user = users[i % users.Count];
                var eventId = Guid.NewGuid();
                db.AuditEventsCommon.Add(new CommonAuditEvent { Id = eventId, TimeStamp = when, User = user, Operation = operation });
                db.CopilotChats.Add(new CopilotChat { EventID = eventId, Agent = agent, UserId = user.ID, TimeStampUtc = when });
                interactions.Add(eventId);
            }

            db.SaveChanges();

            foreach (var eventId in interactions)
            {
                db.copilot_dlp_events.Add(new CopilotDlpEvent { ChatId = eventId, DlpPolicyId = policy.ID, SensitivityLabelId = label.ID, IsBlocked = true });
                db.dlp_rule_matches.Add(new DlpRuleMatch { EventId = eventId, DlpPolicyId = policy.ID, IsBlocked = true });
            }

            db.SaveChanges();
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(4)]
        [DataRow(5)]
        public async Task Summary_WithoutSeePii_WithholdsANonemptySourceWithFewerThanFiveDistinctPeople(int peopleCount)
        {
            var now = new DateTime(2010 + peopleCount, 8, 15, 12, 0, 0, DateTimeKind.Utc);
            var suffix = peopleCount.ToString(CultureInfo.InvariantCulture);
            int[] people;
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var operation = new EventOperation { Name = "ContosoDlpWindow" + suffix };
                var agent = new CopilotAgent { AgentID = "contoso-window-" + suffix, Name = "Contoso Window Agent" };
                var policy = new DlpPolicy { PolicyId = "contoso-window-policy-" + suffix, Name = "Contoso Window Policy" };
                var label = new SensitivityLabel { LabelId = "00000000-0000-0000-0000-00000000010" + suffix };
                var users = Enumerable.Range(1, Math.Max(peopleCount, 1))
                    .Select(i => new User { UserPrincipalName = $"dlp-window-{suffix}-{i}@contoso.com" }).ToList();
                db.event_operations.Add(operation);
                db.CopilotAgents.Add(agent);
                db.dlp_policies.Add(policy);
                db.SensitivityLabels.Add(label);
                db.users.AddRange(users);
                db.SaveChanges();
                people = users.Select(u => u.ID).ToArray();

                if (peopleCount > 0)
                {
                    SeedBlockedMatches(db, operation, users, agent, policy, label, 10, now.AddDays(-1));
                }
            }

            var controller = new DlpAPIController(new ConnectionStringAnalyticsDbContextFactory(_connectionString), utcNow: () => now);
            foreach (var scope in new[] { null, ReportUserScope.ForUsers(people) })
            {
                var named = await controller.BuildSummaryAsync(7, includeIndividuals: true, scope: scope);
                var anonymous = await controller.BuildSummaryAsync(7, includeIndividuals: false, scope: scope);
                Assert.AreEqual(peopleCount == 0 ? 0 : 10, named.CopilotBlockedCount);
                Assert.AreEqual(named.CopilotBlockedCount, named.TenantBlockedCount);

                if (peopleCount == 0 || peopleCount >= 5)
                {
                    Assert.AreEqual(named.CopilotBlockedCount, anonymous.CopilotBlockedCount);
                    Assert.AreEqual(named.TenantBlockedCount, anonymous.TenantBlockedCount);
                    Assert.AreEqual(named.Trend.Count, anonymous.Trend.Count);
                    Assert.AreEqual(named.TopAgents.Count, anonymous.TopAgents.Count);
                    Assert.IsNull(anonymous.CopilotWithheld ?? anonymous.TenantWithheld, "An empty source is a real zero.");
                    continue;
                }

                var payload = Newtonsoft.Json.Linq.JObject.FromObject(anonymous);
                foreach (var key in new[] { "copilotBlockedCount", "copilotAuditedCount", "usersImpacted",
                    "agentsImpacted", "policiesInvolved", "tenantBlockedCount", "tenantAuditedCount" })
                {
                    Assert.AreEqual(Newtonsoft.Json.Linq.JTokenType.Null, payload[key].Type, key);
                }
                Assert.AreEqual(0, anonymous.Trend.Count);
                Assert.AreEqual(0, anonymous.TopAgents.Count + anonymous.TopPolicies.Count + anonymous.TopSensitivityLabels.Count);
                Assert.AreEqual(0, anonymous.TenantTopPolicies.Count);
                Assert.AreEqual(0, anonymous.WithheldRows, "Do not send the size of the hidden tables.");
                Assert.AreEqual(true, (bool)payload["copilotWithheld"] && (bool)payload["tenantWithheld"]);
                Assert.IsFalse(payload.ToString().Contains("eople\":"), "How many people are behind a hidden figure is never sent.");
                Assert.IsNull(named.CopilotWithheld ?? named.TenantWithheld);
            }

            if (peopleCount == 5)
            {
                Execute(_connectionString, $@"
UPDATE m SET is_blocked = 0
FROM dbo.dlp_rule_matches AS m JOIN dbo.audit_events AS ae ON ae.id = m.event_id
WHERE ae.user_id IN ({string.Join(",", people)});
DELETE m FROM dbo.dlp_rule_matches AS m JOIN dbo.audit_events AS ae ON ae.id = m.event_id
WHERE ae.user_id = {people.Last()};");
                foreach (var scope in new[] { null, ReportUserScope.ForUsers(people) })
                {
                    var named = await controller.BuildSummaryAsync(7, includeIndividuals: true, scope: scope);
                    var anonymous = await controller.BuildSummaryAsync(7, includeIndividuals: false, scope: scope);
                    Assert.AreEqual(8, named.TenantAuditedCount);
                    Assert.AreEqual(10, anonymous.CopilotBlockedCount, "The five-person source is not hidden with the other one.");
                    Assert.IsNull(anonymous.CopilotWithheld);
                    Assert.AreEqual(true, anonymous.TenantWithheld);
                    Assert.IsNull(anonymous.TenantAuditedCount, "The floor applies to audited-only matches as well.");
                    Assert.AreEqual(0, anonymous.TenantTopPolicies.Count);
                }
            }
        }

        /// <summary>
        /// An empty database must return zeroes and empty arrays - never null, which is what the page
        /// calls .map() on.
        /// </summary>
        [TestMethod]
        public async Task SummaryOnAnEmptyPeriodReturnsEmptyCollectionsRatherThanNull()
        {
            // A 7-day window on data seeded a day ago still has rows, so use the narrowest window against
            // a period the other test's rows cannot reach: assert shape, not emptiness.
            var summary = await NewController().BuildSummaryAsync(7);

            Assert.IsNotNull(summary.TopAgents);
            Assert.IsNotNull(summary.TopUsers);
            Assert.IsNotNull(summary.TopPolicies);
            Assert.IsNotNull(summary.TopSensitivityLabels);
            Assert.IsNotNull(summary.Trend);
            Assert.IsNotNull(summary.TenantTopPolicies);
        }

        /// <summary>
        /// The summary is a dozen or more statements run one after another, each allowed 90 seconds. Once the shared
        /// deadline gives up on it, the statements not yet run must not still be sent to a database that is already
        /// struggling - with or without the administrator's filter.
        /// </summary>
        [TestMethod]
        public async Task Summary_OnceCancelled_SendsNoFurtherStatements()
        {
            foreach (var scope in new[] { null, ReportUserScope.ForUsers(new[] { 1, 2 }) })
            {
                var interceptor = new CancelAtStatement(_database, cancelAt: 2);
                DbInterception.Add(interceptor);
                try
                {
                    await NewController().BuildSummaryAsync(28, includeIndividuals: true, scope: scope, cancellationToken: interceptor.Token);
                    Assert.Fail("A cancelled summary must not run to completion" + (scope == null ? "." : " under a filter."));
                }
                catch (Exception ex) when (IsCancellation(ex))
                {
                }
                finally
                {
                    DbInterception.Remove(interceptor);
                }

                Assert.AreEqual(2, interceptor.StatementsBeforeCancellation, "It got as far as the statement that was cancelled.");
                Assert.AreEqual(0, interceptor.StatementsAfterCancellation, scope == null ? "unfiltered" : "under a filter");
            }
        }

        private static bool IsCancellation(Exception ex)
        {
            // EF wraps a query's cancelled command in EntityCommandExecutionException.
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is OperationCanceledException) return true;
            }

            return false;
        }

        /// <summary>Cancels its token as the summary's N-th statement starts, and counts any summary statement started after.</summary>
        private sealed class CancelAtStatement : IDbCommandInterceptor
        {
            private readonly string _database;
            private readonly int _cancelAt;
            private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();

            internal CancelAtStatement(string database, int cancelAt)
            {
                _database = database;
                _cancelAt = cancelAt;
            }

            internal CancellationToken Token => _cancellation.Token;
            internal int StatementsBeforeCancellation { get; private set; }
            internal int StatementsAfterCancellation { get; private set; }

            private void Starting(DbCommand command)
            {
                // Only the summary's own statements: every one reads a DLP table, and the session set-up for a filter
                // and EF's own model checks do not.
                if (!string.Equals(command.Connection?.Database, _database, StringComparison.OrdinalIgnoreCase)
                    || command.CommandText.IndexOf("dlp_", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return;
                }

                if (_cancellation.IsCancellationRequested)
                {
                    StatementsAfterCancellation++;
                    return;
                }

                if (++StatementsBeforeCancellation == _cancelAt) _cancellation.Cancel();
            }

            public void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> interceptionContext) => Starting(command);
            public void ScalarExecuting(DbCommand command, DbCommandInterceptionContext<object> interceptionContext) => Starting(command);
            public void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> interceptionContext) => Starting(command);
            public void ReaderExecuted(DbCommand command, DbCommandInterceptionContext<DbDataReader> interceptionContext) { }
            public void ScalarExecuted(DbCommand command, DbCommandInterceptionContext<object> interceptionContext) { }
            public void NonQueryExecuted(DbCommand command, DbCommandInterceptionContext<int> interceptionContext) { }
        }

        /// <summary>A hand-edited window snaps to an offered one rather than scanning years.</summary>
        [TestMethod]
        public void WindowsSnapToTheOfferedRanges()
        {
            Assert.AreEqual(7, DlpAPIController.SnapWindow(1));
            Assert.AreEqual(28, DlpAPIController.SnapWindow(30));
            Assert.AreEqual(180, DlpAPIController.SnapWindow(100000));
        }

        /// <summary>
        /// "Last 7 days" is seven calendar dates including today - Copilot Adoption's window - not midnight seven days ago,
        /// which spans eight (#851, R3-9). An interaction a second either side of each end shows exactly where the window
        /// stops, on every path that reads it: the summary, the summary under a filter, and the governance figures.
        /// </summary>
        /// <remarks>
        /// On a clock fixed in 2020, years before every other test's rows, so these counts are this test's alone whichever
        /// order the tests run in.
        /// </remarks>
        [TestMethod]
        public async Task Window_CoversNCalendarDatesIncludingToday_AsCopilotAdoptionDoes()
        {
            var now = new DateTime(2020, 6, 15, 10, 30, 0, DateTimeKind.Utc);
            var start = new DateTime(2020, 6, 9, 0, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual(start, Common.Entities.CopilotAdoption.CopilotAdoptionScoring.WindowStartUtc(now, 7),
                "The window the DLP page must match.");

            int frances;
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var operation = new EventOperation { Name = "CopilotInteractionAtTheWindowEdges" };
                db.event_operations.Add(operation);
                var user = new User { UserPrincipalName = "frances@contoso.com" };
                db.users.Add(user);
                var agent = new CopilotAgent { AgentID = "CopilotStudio.Declarative.edges", Name = "Contoso Edge Agent" };
                db.CopilotAgents.Add(agent);
                var policy = new DlpPolicy { PolicyId = "pol-edges", Name = "Block at the edges" };
                db.dlp_policies.Add(policy);
                db.SaveChanges();
                frances = user.ID;

                foreach (var when in new[] { start.AddSeconds(-1), start, now, now.AddSeconds(1) })
                {
                    var eventId = Guid.NewGuid();
                    db.AuditEventsCommon.Add(new CommonAuditEvent { Id = eventId, TimeStamp = when, User = user, Operation = operation });
                    db.CopilotChats.Add(new CopilotChat { EventID = eventId, Agent = agent, UserId = user.ID, TimeStampUtc = when });
                    db.SaveChanges();

                    db.copilot_dlp_events.Add(new CopilotDlpEvent { ChatId = eventId, DlpPolicyId = policy.ID, IsBlocked = true });
                    db.dlp_rule_matches.Add(new DlpRuleMatch { EventId = eventId, DlpPolicyId = policy.ID, IsBlocked = true });
                    db.SaveChanges();
                }
            }

            var controller = new DlpAPIController(new ConnectionStringAnalyticsDbContextFactory(_connectionString), utcNow: () => now);

            foreach (var scope in new[] { null, ReportUserScope.ForUsers(new[] { frances }) })
            {
                var because = scope == null ? "unfiltered" : "under a filter";
                var summary = await controller.BuildSummaryAsync(7, scope: scope);

                Assert.AreEqual(start, summary.FromUtc, because);
                Assert.AreEqual(now, summary.ToUtc, because);
                Assert.AreEqual(2, summary.CopilotBlockedCount,
                    "Midnight six days ago and now are inside; a second before that midnight and a second after now are not - " + because);
                Assert.AreEqual(2, summary.TenantBlockedCount, "The DLP.All figures use the same window - " + because);
                CollectionAssert.AreEqual(
                    new[] { start, now.Date },
                    summary.Trend.Select(p => p.Date).ToArray(),
                    "The trend has no point for the day before the window - " + because);
            }

            var governance = await controller.BuildGovernanceAsync(7);
            Assert.AreEqual(start, governance.FromUtc);
            Assert.AreEqual(now, governance.ToUtc);
            Assert.AreEqual(2, governance.Interactions, "The governance figures use the same window.");
        }

        /// <summary>
        /// Under the administrator's global filter every figure is narrowed in SQL, statement by statement. A
        /// scope holding everyone must give exactly the unfiltered summary; one person, only theirs; nobody,
        /// nothing.
        /// </summary>
        /// <remarks>
        /// Seeded 40-41 days back and read over 90 days, so neither this test nor the 28-day one above sees the
        /// other's rows in its assertions, whichever runs first.
        /// </remarks>
        [TestMethod]
        public async Task ScopedSummary_NarrowsEveryFigureInSql_AndMatchesTheUnfilteredSummaryForEveryone()
        {
            var now = DateTime.UtcNow;
            int grace;

            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var operation = new EventOperation { Name = "CopilotInteractionUnderAScope" };
                db.event_operations.Add(operation);
                var graceUser = new User { UserPrincipalName = "grace@contoso.com" };
                var alanUser = new User { UserPrincipalName = "alan@contoso.com" };
                db.users.Add(graceUser);
                db.users.Add(alanUser);
                var graceAgent = new CopilotAgent { AgentID = "CopilotStudio.Declarative.finance", Name = "Contoso Finance Agent" };
                var alanAgent = new CopilotAgent { AgentID = "CopilotStudio.Declarative.engineering", Name = "Contoso Engineering Agent" };
                db.CopilotAgents.Add(graceAgent);
                db.CopilotAgents.Add(alanAgent);
                var gracePolicy = new DlpPolicy { PolicyId = "pol-finance", Name = "Protect Καλημέρα κόσμε" };
                var alanPolicy = new DlpPolicy { PolicyId = "pol-engineering", Name = "Protect source code" };
                db.dlp_policies.Add(gracePolicy);
                db.dlp_policies.Add(alanPolicy);
                var label = new SensitivityLabel { LabelId = "00000000-0000-0000-0000-00000000c002" };
                db.SensitivityLabels.Add(label);
                db.SaveChanges();
                grace = graceUser.ID;

                void Interaction(User user, CopilotAgent agent, DlpPolicy policy, bool blocked, int daysAgo, bool alsoOnDlpAll)
                {
                    var eventId = Guid.NewGuid();
                    db.AuditEventsCommon.Add(new CommonAuditEvent { Id = eventId, TimeStamp = now.AddDays(-daysAgo), User = user, Operation = operation });
                    db.CopilotChats.Add(new CopilotChat { EventID = eventId, Agent = agent, UserId = user.ID, TimeStampUtc = now.AddDays(-daysAgo) });
                    db.SaveChanges();

                    db.copilot_dlp_events.Add(new CopilotDlpEvent { ChatId = eventId, DlpPolicyId = policy.ID, SensitivityLabelId = label.ID, IsBlocked = blocked });
                    if (alsoOnDlpAll)
                    {
                        db.dlp_rule_matches.Add(new DlpRuleMatch { EventId = eventId, DlpPolicyId = policy.ID, IsBlocked = blocked });
                    }

                    db.SaveChanges();
                }

                Interaction(graceUser, graceAgent, gracePolicy, blocked: true, daysAgo: 41, alsoOnDlpAll: false);
                Interaction(graceUser, graceAgent, gracePolicy, blocked: false, daysAgo: 41, alsoOnDlpAll: false);
                Interaction(graceUser, graceAgent, gracePolicy, blocked: true, daysAgo: 40, alsoOnDlpAll: true);
                Interaction(alanUser, alanAgent, alanPolicy, blocked: false, daysAgo: 40, alsoOnDlpAll: true);
            }

            int[] everyoneIds;
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                everyoneIds = db.users.Select(u => u.ID).ToArray();
            }

            var unfiltered = await NewController().BuildSummaryAsync(90);
            var everyone = await NewController().BuildSummaryAsync(90, scope: ReportUserScope.ForUsers(everyoneIds));
            AssertSameFigures(unfiltered, everyone);

            var onlyGrace = await NewController().BuildSummaryAsync(90, scope: ReportUserScope.ForUsers(new[] { grace }));
            Assert.AreEqual(2, onlyGrace.CopilotBlockedCount);
            Assert.AreEqual(1, onlyGrace.CopilotAuditedCount);
            Assert.AreEqual(1, onlyGrace.UsersImpacted);
            Assert.AreEqual(1, onlyGrace.AgentsImpacted);
            Assert.AreEqual(1, onlyGrace.PoliciesInvolved);

            var financeAgent = onlyGrace.TopAgents.Single();
            Assert.AreEqual("Contoso Finance Agent", financeAgent.Name);
            Assert.AreEqual(2, financeAgent.BlockedCount);
            Assert.AreEqual(1, financeAgent.AuditedCount);
            Assert.AreEqual(1, financeAgent.UsersAffected);
            Assert.AreEqual("Protect Καλημέρα κόσμε", financeAgent.Policies.Single().Name, "Tenant text survives the SQL path.");
            Assert.AreEqual(2, financeAgent.Policies.Single().BlockedCount);

            Assert.AreEqual("Protect Καλημέρα κόσμε", onlyGrace.TopPolicies.Single().Name);
            Assert.AreEqual(3, onlyGrace.TopSensitivityLabels.Single().BlockedCount + onlyGrace.TopSensitivityLabels.Single().AuditedCount);
            Assert.AreEqual("grace@contoso.com", onlyGrace.TopUsers.Single().Name);
            Assert.AreEqual(grace.ToString(System.Globalization.CultureInfo.InvariantCulture), onlyGrace.TopUsers.Single().Id);
            Assert.AreEqual(2, onlyGrace.TopUsers.Single().BlockedCount);
            CollectionAssert.AreEqual(
                new[] { 2, 1 },
                onlyGrace.Trend.Select(t => t.BlockedCount + t.AuditedCount).ToArray(),
                "Two matches 41 days ago, one 40 days ago, oldest first.");

            Assert.AreEqual(1, onlyGrace.TenantBlockedCount);
            Assert.AreEqual(0, onlyGrace.TenantAuditedCount, "Alan's audited DLP.All match is outside the scope.");
            Assert.AreEqual("Protect Καλημέρα κόσμε", onlyGrace.TenantTopPolicies.Single().Name);
            Assert.IsNull(onlyGrace.TenantTopPolicies.Single().UsersAffected);

            var nobody = await NewController().BuildSummaryAsync(90, scope: ReportUserScope.ForUsers(new int[0]));
            Assert.AreEqual(0, nobody.CopilotBlockedCount + nobody.CopilotAuditedCount + nobody.TenantBlockedCount + nobody.TenantAuditedCount);
            Assert.AreEqual(0, nobody.UsersImpacted + nobody.AgentsImpacted + nobody.PoliciesInvolved);
            Assert.AreEqual(
                0,
                nobody.TopAgents.Count + nobody.TopPolicies.Count + nobody.TopSensitivityLabels.Count
                + nobody.TopUsers.Count + nobody.Trend.Count + nobody.TenantTopPolicies.Count);

            // The source floor counts only people left by the filter.
            var aggregateOnly = await NewController().BuildSummaryAsync(90, includeIndividuals: false, scope: ReportUserScope.ForUsers(new[] { grace }));
            Assert.AreEqual(0, aggregateOnly.TopUsers.Count);
            Assert.IsNull(aggregateOnly.UsersImpacted);
        }

        /// <summary>
        /// The governance section (#648) against the real schema: every interaction counted once however many
        /// prompts or resources it has, a NULL flag in neither side of a rate, models and plugins counted per
        /// interaction, and the administrator's filter applied in SQL.
        /// </summary>
        /// <remarks>
        /// Asserted under a scope of the two people seeded here, because the other tests in this class share the
        /// database and seed interactions inside the same 28-day window. The unfiltered statements are then
        /// checked against a scope holding everyone, as the summary's are.
        /// </remarks>
        [TestMethod]
        public async Task Governance_CountsEachInteractionOnce_AndLeavesUnreportedFlagsOutOfBothSidesOfTheRate()
        {
            var now = DateTime.UtcNow;
            int nadia;
            int omar;

            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                var operation = new EventOperation { Name = "CopilotInteractionForGovernance" };
                db.event_operations.Add(operation);
                var nadiaUser = new User { UserPrincipalName = "nadia@contoso.com" };
                var omarUser = new User { UserPrincipalName = "omar@contoso.com" };
                db.users.Add(nadiaUser);
                db.users.Add(omarUser);
                var label = new SensitivityLabel { LabelId = "00000000-0000-0000-0000-00000000c648" };
                db.SensitivityLabels.Add(label);

                // One model under two versions, which must still count as one model per interaction.
                var deepReasoningV1 = new CopilotAIModel { Name = "DEEP_LEO", ProviderName = "Contoso AI", Version = "2026-01-01" };
                var deepReasoningV2 = new CopilotAIModel { Name = "DEEP_LEO", ProviderName = "Contoso AI", Version = "2026-06-01" };
                var otherModel = new CopilotAIModel { Name = "contoso-model" };
                db.CopilotAIModels.Add(deepReasoningV1);
                db.CopilotAIModels.Add(deepReasoningV2);
                db.CopilotAIModels.Add(otherModel);

                // A plugin with no id is named by its name, which is tenant-visible text and must survive as Unicode.
                var webSearch = new CopilotAISystemPlugin { PluginId = "BingWebSearch", Name = "BuiltIn" };
                var namedOnly = new CopilotAISystemPlugin { Name = "Καλημέρα κόσμε" };
                db.CopilotAISystemPlugins.Add(webSearch);
                db.CopilotAISystemPlugins.Add(namedOnly);
                db.SaveChanges();
                nadia = nadiaUser.ID;
                omar = omarUser.ID;

                Guid Interaction(User user, int daysAgo)
                {
                    var eventId = Guid.NewGuid();
                    db.AuditEventsCommon.Add(new CommonAuditEvent { Id = eventId, TimeStamp = now.AddDays(-daysAgo), User = user, Operation = operation });
                    db.CopilotChats.Add(new CopilotChat { EventID = eventId, AppHost = "BizChat", UserId = user.ID, TimeStampUtc = now.AddDays(-daysAgo) });
                    db.SaveChanges();
                    return eventId;
                }

                void Message(Guid chat, bool isPrompt, bool? jailbreak) => db.CopilotMessages.Add(new CopilotMessage
                {
                    ChatId = chat,
                    MessageId = Guid.NewGuid().ToString("N"),
                    IsPrompt = isPrompt,
                    JailbreakDetected = jailbreak,
                });

                void Resource(Guid chat, bool? xpia, bool labelled) => db.CopilotEventAccessedResources.Add(new CopilotEventAccessedResource
                {
                    ChatId = chat,
                    XpiaDetected = xpia,
                    SensitivityLabelId = labelled ? label.ID : (int?)null,
                });

                void Model(Guid chat, CopilotAIModel model) =>
                    db.CopilotEventAIModels.Add(new CopilotEventAIModel { ChatId = chat, ModelId = model.ID });

                void Plugin(Guid chat, CopilotAISystemPlugin plugin) =>
                    db.CopilotEventAISystemPlugins.Add(new CopilotEventAISystemPlugin { ChatId = chat, AISystemPluginId = plugin.ID });

                // A: a jailbreak reported and raised on its prompt (the response's NULL changes nothing); XPIA reported
                // clean on one resource and absent on the other; deep reasoning under both versions; web search.
                var a = Interaction(nadiaUser, 2);
                Message(a, isPrompt: true, jailbreak: true);
                Message(a, isPrompt: false, jailbreak: null);
                Resource(a, xpia: false, labelled: true);
                Resource(a, xpia: null, labelled: false);
                Model(a, deepReasoningV1);
                Model(a, deepReasoningV2);
                Plugin(a, webSearch);

                // B: a jailbreak reported and not raised; XPIA raised on one of its two resources.
                var b = Interaction(nadiaUser, 3);
                Message(b, isPrompt: true, jailbreak: false);
                Message(b, isPrompt: false, jailbreak: null);
                Resource(b, xpia: true, labelled: true);
                Resource(b, xpia: false, labelled: false);
                Model(b, deepReasoningV1);
                Model(b, otherModel);

                // C: every flag NULL. Not reported is not clean, so C is in neither side of either rate.
                var c = Interaction(omarUser, 4);
                Message(c, isPrompt: true, jailbreak: null);
                Message(c, isPrompt: false, jailbreak: null);
                Resource(c, xpia: null, labelled: false);
                Plugin(c, webSearch);
                Plugin(c, namedOnly);

                // D: an interaction with nothing recorded against it, which counts only as an interaction.
                Interaction(omarUser, 5);

                // E: everything raised, but outside every window the page offers.
                var e = Interaction(nadiaUser, 200);
                Message(e, isPrompt: true, jailbreak: true);
                Resource(e, xpia: true, labelled: true);
                Model(e, otherModel);
                Plugin(e, webSearch);

                db.SaveChanges();
            }

            var governance = await NewController().BuildGovernanceAsync(28, ReportUserScope.ForUsers(new[] { nadia, omar }));

            Assert.AreEqual(4, governance.Interactions, "A, B, C and D; E is outside the window.");

            Assert.AreEqual(2, governance.Jailbreak.ReportedInteractions, "A and B reported the flag; C reported nothing.");
            Assert.AreEqual(1, governance.Jailbreak.FlaggedInteractions);
            Assert.AreEqual(5000.0, governance.Jailbreak.RatePer10000.Value, 1e-9, "1 of the 2 that reported it - not 1 of 4.");

            Assert.AreEqual(2, governance.Xpia.ReportedInteractions, "A (one clean resource) and B; C's only resource reported nothing.");
            Assert.AreEqual(1, governance.Xpia.FlaggedInteractions, "B, counted once although only one of its resources was flagged.");

            Assert.AreEqual(5, governance.SensitivityLabels.Resources, "A's two, B's two and C's one.");
            Assert.AreEqual(2, governance.SensitivityLabels.LabelledResources);
            Assert.AreEqual(3, governance.SensitivityLabels.InteractionsWithResources);
            Assert.AreEqual(0.4, governance.SensitivityLabels.Share.Value, 1e-9);

            Assert.AreEqual(2, governance.InteractionsWithModel);
            Assert.AreEqual(
                "DEEP_LEO:2|contoso-model:1",
                string.Join("|", governance.Models.Select(m => m.Name + ":" + m.Interactions)),
                "A used deep reasoning under two versions and still counts once.");
            Assert.AreEqual(0.5, governance.Models[0].Share.Value, 1e-9, "A share of all 4 interactions.");

            Assert.AreEqual(2, governance.InteractionsWithPlugin);
            Assert.AreEqual(
                "BingWebSearch:2|Καλημέρα κόσμε:1",
                string.Join("|", governance.Plugins.Select(p => p.Name + ":" + p.Interactions)),
                "Named by plugin id, or by name when there is no id - as Microsoft reported it.");

            // One person in scope: only theirs, and with nothing reported the rates are unknown, never zero.
            var onlyOmar = await NewController().BuildGovernanceAsync(28, ReportUserScope.ForUsers(new[] { omar }));
            Assert.AreEqual(2, onlyOmar.Interactions);
            Assert.AreEqual(0, onlyOmar.Jailbreak.ReportedInteractions);
            Assert.IsNull(onlyOmar.Jailbreak.RatePer10000);
            Assert.AreEqual(0, onlyOmar.Xpia.ReportedInteractions);
            Assert.IsNull(onlyOmar.Xpia.RatePer10000);
            Assert.AreEqual(1, onlyOmar.SensitivityLabels.Resources);
            Assert.AreEqual(0, onlyOmar.InteractionsWithModel);
            Assert.AreEqual(0, onlyOmar.Models.Count);
            Assert.AreEqual(1, onlyOmar.InteractionsWithPlugin);

            var nobody = await NewController().BuildGovernanceAsync(28, ReportUserScope.ForUsers(new int[0]));
            Assert.AreEqual(0, nobody.Interactions);
            Assert.IsNull(nobody.Jailbreak.RatePer10000);
            Assert.IsNull(nobody.Xpia.RatePer10000);
            Assert.IsNull(nobody.SensitivityLabels.Share);
            Assert.AreEqual(0, nobody.InteractionsWithModel + nobody.InteractionsWithPlugin + nobody.Models.Count + nobody.Plugins.Count);

            int[] everyoneIds;
            using (var db = new AnalyticsEntitiesContext(_connectionString, true, false))
            {
                everyoneIds = db.users.Select(u => u.ID).ToArray();
            }

            var unfiltered = await NewController().BuildGovernanceAsync(28);
            var everyone = await NewController().BuildGovernanceAsync(28, ReportUserScope.ForUsers(everyoneIds));
            Assert.AreEqual(DescribeGovernance(unfiltered), DescribeGovernance(everyone),
                "A scope holding everyone must give exactly the unfiltered figures.");
            Assert.IsTrue(unfiltered.Interactions >= governance.Interactions);
        }

        private static string DescribeGovernance(AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp.DlpGovernanceSummary g)
        {
            return string.Join(";",
                g.Interactions,
                g.Jailbreak.FlaggedInteractions + "/" + g.Jailbreak.ReportedInteractions,
                g.Xpia.FlaggedInteractions + "/" + g.Xpia.ReportedInteractions,
                g.SensitivityLabels.LabelledResources + "/" + g.SensitivityLabels.Resources + "/" + g.SensitivityLabels.InteractionsWithResources,
                g.InteractionsWithModel + ":" + string.Join(",", g.Models.Select(m => m.Name + "=" + m.Interactions)),
                g.InteractionsWithPlugin + ":" + string.Join(",", g.Plugins.Select(p => p.Name + "=" + p.Interactions)));
        }

        private static void AssertSameFigures(DlpSummary expected, DlpSummary actual)
        {
            Assert.AreEqual(expected.CopilotBlockedCount, actual.CopilotBlockedCount, "CopilotBlockedCount");
            Assert.AreEqual(expected.CopilotAuditedCount, actual.CopilotAuditedCount, "CopilotAuditedCount");
            Assert.AreEqual(expected.UsersImpacted, actual.UsersImpacted, "UsersImpacted");
            Assert.AreEqual(expected.AgentsImpacted, actual.AgentsImpacted, "AgentsImpacted");
            Assert.AreEqual(expected.PoliciesInvolved, actual.PoliciesInvolved, "PoliciesInvolved");
            Assert.AreEqual(expected.TenantBlockedCount, actual.TenantBlockedCount, "TenantBlockedCount");
            Assert.AreEqual(expected.TenantAuditedCount, actual.TenantAuditedCount, "TenantAuditedCount");

            // Equal rows can rank in either order in the unfiltered SQL, so the tables are compared as sets.
            CollectionAssert.AreEquivalent(expected.TopAgents.Select(Describe).ToList(), actual.TopAgents.Select(Describe).ToList(), "TopAgents");
            CollectionAssert.AreEquivalent(expected.TopPolicies.Select(Describe).ToList(), actual.TopPolicies.Select(Describe).ToList(), "TopPolicies");
            CollectionAssert.AreEquivalent(
                expected.TopSensitivityLabels.Select(Describe).ToList(), actual.TopSensitivityLabels.Select(Describe).ToList(), "TopSensitivityLabels");
            CollectionAssert.AreEquivalent(expected.TopUsers.Select(Describe).ToList(), actual.TopUsers.Select(Describe).ToList(), "TopUsers");
            CollectionAssert.AreEquivalent(
                expected.TenantTopPolicies.Select(Describe).ToList(), actual.TenantTopPolicies.Select(Describe).ToList(), "TenantTopPolicies");
            CollectionAssert.AreEqual(
                expected.Trend.Select(p => $"{p.Date:yyyy-MM-dd}|{p.BlockedCount}|{p.AuditedCount}").ToList(),
                actual.Trend.Select(p => $"{p.Date:yyyy-MM-dd}|{p.BlockedCount}|{p.AuditedCount}").ToList(),
                "Trend");
        }

        private static string Describe(DlpImpactRow row)
        {
            var policies = row.Policies == null
                ? "-"
                : string.Join(";", row.Policies
                    .Select(p => $"{p.Id}:{p.Name}:{p.BlockedCount}:{p.AuditedCount}")
                    .OrderBy(s => s, StringComparer.Ordinal));
            return $"{row.Id}|{row.Name}|{row.BlockedCount}|{row.AuditedCount}|{row.UsersAffected}|{policies}";
        }

        /// <summary>Rows left out of the agents, policies, labels and tenant policies tables, in that order.</summary>
        private static string DescribeWithheld(AnalyticsWeb::Web.AnalyticsWeb.Models.Dlp.DlpWithheldRows withheld) =>
            withheld == null ? "-" : $"{withheld.Agents}|{withheld.Policies}|{withheld.SensitivityLabels}|{withheld.TenantPolicies}";
    }
}
