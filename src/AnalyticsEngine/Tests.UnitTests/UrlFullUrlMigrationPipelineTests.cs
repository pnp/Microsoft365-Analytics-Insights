using Common.Entities;
using Common.Entities.Migrations;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using Microsoft.Data.SqlClient;

namespace Tests.UnitTests
{
    /// <summary>
    /// End-to-end tests of the actual EF6 migration pipeline (<see cref="DbMigrator"/>, the same
    /// engine <c>DatabaseUpgrader.CheckDbUpgraded</c> / the installer use) for the two published
    /// upgrade-from states, proving each reaches <c>nvarchar(850)</c> without losing data:
    ///
    ///   * State B - previous stable release (last migration
    ///     <c>202606011010001_RemoveDataverseTables</c>, <c>full_url</c> still <c>(n)varchar(max)</c>):
    ///     a Greek URL seeded *before* the upgrade must survive intact. This is the scenario the
    ///     Greek bank in issue #122 hit; they were previously blocked by the old varchar lossy check.
    ///   * State C - current stable release (last migration
    ///     <c>202606011739254_UrlFullUrlVarcharMapping</c>, <c>full_url</c> = <c>varchar(1700)</c>):
    ///     only the new <see cref="UrlFullUrlNvarchar"/> migration runs, converting
    ///     <c>varchar(1700) -> nvarchar(850)</c> losslessly.
    ///
    /// Unlike <see cref="ShrinkUrlsFullUrlColumnMigrationTests"/> (which runs the raw SQL script),
    /// these drive <see cref="DbMigrator"/> so the model-snapshot validation runs for real - i.e.
    /// reaching the latest migration must NOT throw <c>AutomaticDataLossException</c>.
    ///
    /// Seeding / verification use a raw <see cref="SqlConnection"/> rather than
    /// <see cref="AnalyticsEntitiesContext"/> so the DEBUG auto-migrate initializer
    /// (<c>MigrateDatabaseToLatestVersion</c>) does not fire and silently jump the DB to latest
    /// before we have asserted the intermediate state.
    /// Each test starts with an empty scratch database, so preparing an old state never rolls back
    /// unrelated later migrations that deliberately refuse to discard retained data.
    /// </summary>
    [TestClass]
    public class UrlFullUrlMigrationPipelineTests
    {
        private const string RemoveDataverseTablesId = "202606011010001_RemoveDataverseTables";
        private const string VarcharMappingId = "202606011739254_UrlFullUrlVarcharMapping";
        // The most recent migration - updated whenever a newer one is added, since these pipeline tests
        // assert the DB reaches the true latest migration after MigrateToLatest(). UrlFullUrlNvarchar (which
        // performs the urls.full_url nvarchar(850) conversion asserted below) still runs as part of the path;
        // IndexAuditEventsTimeStamp, IndexSitesSiteId, CoverCopilotAccessedResourceDedup,
        // IndexUsageReportSnapshots and IndexReportDateQueries are later, unrelated schema-only index
        // migrations, AddCopilotUsageReports adds the Copilot usage-report tables,
        // DeprecateTeamsAddons drops the Teams add-on tables when they are empty,
        // AddCopilotInteractionHistory adds the Copilot interaction-history tables, and
        // WidenCopilotAccessedResourceDedupIndex / IndexCopilotInteractionKeywordsByKeyword /
        // IndexCopilotInteractionsDedupWindow are three further schema-only index migrations,
        // DenormaliseCopilotChatUserAndTime adds the denormalised user_id / time_stamp columns to
        // copilot_chats, ColumnstoreUsageReportMetrics is a schema-only index migration over the
        // per-user usage-report tables, AgentCostTables / AgentCostUserCredits add the agent-cost
        // tables, DlpCopilotImpact adds the DLP-impact tables, RetireUnusedAuditYammerStreamTables
        // drops the unused audit extended-property, Yammer and Stream tables,
        // UniqueUrlsFullUrlIndex de-duplicates dbo.urls and makes IX_urls_full_url UNIQUE, and
        // RetireImportDbHacks brings IX_PageRequestID and IX_ai_session_id under the migration chain.
        // CopilotReclaimEligibilityInputs adds users.created_utc and the reclaim-exclusion table. It is
        // raw-SQL, additive, and reuses the RetireImportDbHacks model snapshot verbatim.
        // CopilotPromptSafetyFields then adds the two Copilot prompt-safety flag columns
        // (copilot_event_messages.jailbreak_detected, copilot_event_accessed_resources.xpia_detected).
        // It DOES change the entity model, so unlike its predecessor its snapshot is freshly scaffolded.
        // IndexTeamsExplorerQueries then adds date indexes for the Teams Explorer report and widens
        // IX_date on teams_user_device_usage_log. Raw-SQL, additive, and reuses the
        // CopilotPromptSafetyFields model snapshot verbatim.
        // CopilotAdoptionPeriodFacts then adds the raw period-fact history tables
        // (copilot_adoption_user_period, copilot_adoption_period_run). Raw-SQL, purely additive, and
        // reuses the preceding model snapshot verbatim - the new tables are not exposed as DbSets, so
        // the entity model is unchanged.
        // GraphCopilotUsageApiV2 then adds the report_version column carrying the Graph usage-report
        // schema version each snapshot came from. It DOES change the entity model, so its snapshot is
        // freshly scaffolded rather than reused.
        // CopilotSubscribedSkuCapacity adds nullable subscribed SKU capacity columns to
        // license_types. Raw-SQL, additive, and reuses the predecessor snapshot verbatim.
        // CoworkUsageReportTables then adds the first-party Cowork usage-report tables. Raw-SQL,
        // purely additive, and reuses the preceding model snapshot verbatim - the new activity-log
        // type is not exposed as a DbSet, so the entity model is unchanged.
        // CopilotAdoptionTargets then adds the customer-defined adoption target tables. Raw-SQL,
        // purely additive, and reuses the GraphCopilotUsageApiV2 model snapshot verbatim.
        // CopilotAdoptionCohorts and CopilotAdoptionInterventions then add the adoption cohort and
        // intervention tables. They are raw-SQL, additive, and reuse the GraphCopilotUsageApiV2
        // model snapshot verbatim because the new tables are not exposed as DbSets.
        // CopilotAdoptionDigest then adds the scheduled digest send-state table. It is raw-SQL,
        // additive, and reuses the GraphCopilotUsageApiV2 model snapshot verbatim.
        // AzureCostTagColumns then adds azure_cost_daily.tag_key / .tag_value so the Azure cost import can
        // record the tag it grouped by - the only discriminator between Copilot Cowork, Work IQ API and
        // Copilot Studio spend, which Microsoft bills through one shared meter. It changes the entity
        // model, so its snapshot is freshly scaffolded.
        // DropUnreportedCopilotStudioCreditColumns then removes the four credit columns Microsoft's API
        // never populates (channel_id, llm_model, tool_invoked, knowledge_sources). It is a model change,
        // so its snapshot is freshly scaffolded.
        // IndexPlatformUserActivityLogDate then adds the covering IX_date index that the portal's Office
        // apps report area needs. Raw-SQL, and reuses the DropUnreportedCopilotStudioCreditColumns model
        // snapshot verbatim.
        // DropCopilotAdoptionPeriodTables then REMOVES the seven Copilot Adoption closed-period tables
        // added above (period_run, user_period, targets, cohort, cohort_member, intervention,
        // digest_run), because comparison over time was taken out of the product - two exported Excel
        // workbooks are diffed instead. It is raw-SQL and reuses the IndexPlatformUserActivityLogDate
        // snapshot verbatim: none of those tables was ever exposed as a DbSet, so removing them does not
        // touch the entity model.
        // UserOrganisations then adds the configurable user-organisation tables, raw-SQL and additive.
        // PortalGlobalFilter then adds dbo.portal_global_filters, the administrator's global report filter.
        // It is raw-SQL, additive, and reuses the predecessor snapshot verbatim.
        // LicenceHistory then adds licence assignment-history, completed-refresh and per-refresh
        // seat-count tables. It is raw-SQL, additive, and reuses the predecessor snapshot verbatim.
        // Agent365PackageCatalog then adds the Agent 365 catalog snapshot tables. Raw-SQL, additive, and
        // reuses the predecessor snapshot verbatim because the tables are not exposed as DbSets.
        // CopilotTurnPairing then adds copilot_chats.conversation_id and the copilot_chat_duplicates table
        // (issue #699). It is raw-SQL, additive, and reuses the predecessor snapshot verbatim: neither is in
        // the EF model.
        // AddPromptCategories then adds the prompt taxonomy and classification tables. Raw-SQL, additive,
        // and reuses the predecessor snapshot verbatim.
        // CopilotAgentNameAndFlagRecency then adds three NULLable columns to copilot_agents, and
        // EventFileExtensionUnicode converts event_file_ext.extension_name to nvarchar. Both are raw-SQL and
        // reuse the predecessor snapshot verbatim: the new columns are not in the EF model, and the model
        // already maps extension_name as Unicode. UniqueOnlineMeetingIds then removes duplicate online_meetings
        // rows and makes meeting_id a UNIQUE nvarchar(850); also raw-SQL with the model unchanged, so it reuses
        // the same snapshot. AddCopilotCostPreview then adds the Copilot credit history preview tables,
        // IndexAgentProfileLookups widens IX_agent_id on copilot_chats and indexes the Copilot Studio credit
        // ledger for the agent profile, and AddCopilotConversationContent adds the governed conversation_content
        // schema (milestone 27: full prompts, responses and response summaries, read only through audited
        // procedures). All three are raw-SQL and reuse the predecessor snapshot verbatim: none of their tables
        // or indexes is in the EF model. AddConversationThreads then adds the list_threads and read_thread
        // procedures and three NULLable read_audit columns for the conversation browser; also raw-SQL with the
        // predecessor snapshot verbatim. SimplifyConversationReads then replaces the read procedures without
        // changing the model. ExplainConversationAppMatches adds read metadata with the same unchanged snapshot.
        // AddTeamsScoredMessageCount adds the nullable Teams channel-day sentiment denominator and a new EF snapshot.
        // BoundConversationCaptureGapStatus changes only a stored procedure and reuses that snapshot.
        // PinConversationThreadPages adds nullable metadata outside the EF model and also reuses that snapshot.
        // RecordInstallLogOffset adds a nullable DateTimeOffset on the mapped install-history entity.
        // IndexSentEmailRecipientAddresses reuses that snapshot.
        // DeduplicateConversationKeywordPages alters list_threads without changing that snapshot.
        // PreserveConversationKeywordCandidates alters list_threads without changing that snapshot.
        // AddTeamsChannelReplayProtection adds importer-owned tables outside the EF model.
        // MatchRenderedConversationWords alters list_threads without changing that snapshot.
        // CheckpointCopilotTurnRepair adds an unmapped repair checkpoint table and reuses that snapshot.
        // WidenCopilotInteractionIds makes the Copilot interaction ID a bigint, with a new EF snapshot.
        // IndexCopilotPromptSentiment adds only a physical index and reuses that snapshot.
        // FilterConversationSearch adds a nullable column outside the model, reusing the snapshot.
        private const string LatestId = "202612282000001_FilterConversationSearch";
        private const string IndexName = "IX_urls_full_url";

        // "Καλημέρα κόσμε" - the classic Greek charset sample (synthetic; no customer data).
        private const string GreekUrl =
            "https://contoso.sharepoint.com/sites/example/Shared Documents/" +
            "\u039A\u03B1\u03BB\u03B7\u03BC\u03AD\u03C1\u03B1 \u03BA\u03CC\u03C3\u03BC\u03B5.pdf";

        private ScratchDatabase _database;

        [TestInitialize]
        public void CreateDatabase() => _database = ScratchDatabase.Create("UrlMigrationPipeline");

        [TestCleanup]
        public void DropDatabase() => _database?.Dispose();

        private string ConnStr() => _database.ConnectionString;

        private void ExecRaw(string sql)
        {
            using (var c = new SqlConnection(ConnStr()))
            {
                c.Open();
                using (var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 })
                    cmd.ExecuteNonQuery();
            }
        }

        private T ScalarRaw<T>(string sql)
        {
            using (var c = new SqlConnection(ConnStr()))
            {
                c.Open();
                using (var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 })
                {
                    var o = cmd.ExecuteScalar();
                    return (o == null || o == DBNull.Value) ? default(T) : (T)o;
                }
            }
        }

        private int InsertUrlRaw(string url)
        {
            using (var c = new SqlConnection(ConnStr()))
            {
                c.Open();
                using (var cmd = new SqlCommand(
                    "INSERT INTO dbo.urls (full_url) OUTPUT INSERTED.id VALUES (@u)", c))
                {
                    // Explicit NVarChar so the value is sent as Unicode (preserves Greek when the
                    // target column is (n)varchar(max)).
                    cmd.Parameters.Add(new SqlParameter("@u", SqlDbType.NVarChar, -1) { Value = url });
                    return (int)cmd.ExecuteScalar();
                }
            }
        }

        private string GetUrlRaw(int id)
        {
            using (var c = new SqlConnection(ConnStr()))
            {
                c.Open();
                using (var cmd = new SqlCommand("SELECT full_url FROM dbo.urls WHERE id = @id", c))
                {
                    cmd.Parameters.Add(new SqlParameter("@id", SqlDbType.Int) { Value = id });
                    return (string)cmd.ExecuteScalar();
                }
            }
        }

        private void DeleteUrlRaw(int id)
        {
            using (var c = new SqlConnection(ConnStr()))
            {
                c.Open();
                using (var cmd = new SqlCommand("DELETE FROM dbo.urls WHERE id = @id", c))
                {
                    cmd.Parameters.Add(new SqlParameter("@id", SqlDbType.Int) { Value = id });
                    cmd.ExecuteNonQuery();
                }
            }
        }

        private string LastMigrationId()
            => ScalarRaw<string>("SELECT TOP 1 MigrationId FROM dbo.__MigrationHistory ORDER BY LEFT(MigrationId, 15) DESC");

        /// <summary>True when full_url is exactly nvarchar(850) (= 1700 bytes).</summary>
        private bool ColumnIsNvarchar850()
            => ScalarRaw<int>(
                @"SELECT COUNT(*) FROM sys.columns c
                  INNER JOIN sys.types t ON c.user_type_id = t.user_type_id
                  WHERE c.object_id = OBJECT_ID(N'dbo.urls') AND c.name = N'full_url'
                    AND t.name = N'nvarchar' AND c.max_length = 1700") > 0;

        /// <summary>Human-readable current full_url type, for assertion messages.</summary>
        private string ColumnType()
            => ScalarRaw<string>(
                @"SELECT t.name + N'(' +
                    CASE WHEN c.max_length = -1 THEN N'max'
                         WHEN t.name LIKE N'n%' THEN CAST(c.max_length / 2 AS nvarchar(10))
                         ELSE CAST(c.max_length AS nvarchar(10)) END + N')'
                  FROM sys.columns c
                  INNER JOIN sys.types t ON c.user_type_id = t.user_type_id
                  WHERE c.object_id = OBJECT_ID(N'dbo.urls') AND c.name = N'full_url'");

        private bool IndexExists()
            => ScalarRaw<int>(
                "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.urls') AND name = N'" + IndexName + "'") > 0;

        private DbMigrator NewMigrator() => new DbMigrator(new Configuration
        {
            TargetDatabase = new DbConnectionInfo(ConnStr(), "Microsoft.Data.SqlClient")
        });

        private void MigrateTo(string migrationId) => NewMigrator().Update(migrationId);
        private void MigrateToLatest() => NewMigrator().Update();

        /// <summary>
        /// State B: a database whose last migration is <c>RemoveDataverseTables</c> (the previous
        /// stable release), with a Greek URL already stored, upgrades all the way to the latest fix
        /// without corrupting it. This is the exact scenario from issue #122.
        /// </summary>
        [TestMethod]
        public void StateB_RemoveDataverseTables_UpgradesToLatest_PreservingGreekUrl()
        {
            int seededId = -1;
            try
            {
                // 1. Put the DB in State B: history at RemoveDataverseTables, full_url (n)varchar(max).
                MigrateTo(RemoveDataverseTablesId);
                Assert.AreEqual(RemoveDataverseTablesId, LastMigrationId(),
                    "Pre-condition: DB should be sitting at RemoveDataverseTables (State B).");
                Assert.IsFalse(ColumnIsNvarchar850(),
                    "Pre-condition: full_url should still be (n)varchar(max), not nvarchar(850). Actual: " + ColumnType());
                Assert.IsFalse(IndexExists(), "Pre-condition: IX_urls_full_url should not exist yet.");

                // 2. Seed a Greek URL while still on the old schema, like a real customer's data.
                seededId = InsertUrlRaw(GreekUrl);
                Assert.AreEqual(GreekUrl, GetUrlRaw(seededId),
                    "Sanity: the Greek URL is stored intact in the (n)varchar(max) column.");

                // 3. Upgrade to latest - exactly what DatabaseUpgrader.CheckDbUpgraded / the installer runs.
                //    Must NOT throw AutomaticDataLossException (the model snapshot must match).
                MigrateToLatest();

                // 4. Verify the upgrade completed and is lossless.
                Assert.AreEqual(LatestId, LastMigrationId(),
                    "DB should now be at the latest migration.");
                Assert.IsTrue(ColumnIsNvarchar850(),
                    "full_url should now be nvarchar(850). Actual: " + ColumnType());
                Assert.IsTrue(IndexExists(), "IX_urls_full_url should exist after the upgrade.");
                Assert.AreEqual(GreekUrl, GetUrlRaw(seededId),
                    "The Greek URL must survive the RemoveDataverseTables -> latest upgrade byte-for-byte.");
            }
            finally
            {
                if (seededId > 0) { try { DeleteUrlRaw(seededId); } catch { /* best effort */ } }
            }
        }

        /// <summary>
        /// State C: a database on the current stable release (<c>full_url</c> already
        /// <c>varchar(1700)</c>, history at <c>UrlFullUrlVarcharMapping</c>) upgrades via the new
        /// <see cref="UrlFullUrlNvarchar"/> migration, converting <c>varchar(1700) -> nvarchar(850)</c>
        /// without losing data. (An ASCII URL is used: on a Latin test collation varchar can't hold
        /// Greek anyway, and any DB that legitimately reached State C only contains representable
        /// data - see the PR description.)
        /// </summary>
        [TestMethod]
        public void StateC_VarcharMapping_UpgradesToLatest_PreservingData()
        {
            const string asciiUrl = "https://contoso.sharepoint.com/sites/example/Shared Documents/state-c.docx";
            int seededId = -1;
            try
            {
                // 1. History at VarcharMapping...
                MigrateTo(VarcharMappingId);
                Assert.AreEqual(VarcharMappingId, LastMigrationId(),
                    "Pre-condition: DB should be at UrlFullUrlVarcharMapping.");

                // ...then force the column into the *old published* shape (varchar(1700) + index),
                // which this release actually produced but the corrected ShrinkUrlsFullUrlColumn no
                // longer creates. This faithfully reproduces a State C customer's on-disk schema.
                ExecRaw(
                    @"IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.urls') AND name = N'" + IndexName + @"')
                          DROP INDEX [" + IndexName + @"] ON [dbo].[urls];
                      ALTER TABLE [dbo].[urls] ALTER COLUMN [full_url] varchar(1700) NOT NULL;
                      CREATE NONCLUSTERED INDEX [" + IndexName + @"] ON [dbo].[urls] ([full_url]);");
                Assert.IsFalse(ColumnIsNvarchar850(),
                    "Pre-condition: full_url should be varchar(1700) (State C), not nvarchar(850). Actual: " + ColumnType());
                Assert.IsTrue(IndexExists(), "Pre-condition: State C already has IX_urls_full_url.");

                // 2. Seed a URL while on the varchar(1700) schema.
                seededId = InsertUrlRaw(asciiUrl);

                // 3. Upgrade to latest - only UrlFullUrlNvarchar is pending; it converts varchar(1700) -> nvarchar(850).
                MigrateToLatest();

                // 4. Verify.
                Assert.AreEqual(LatestId, LastMigrationId(), "DB should now be at the latest migration.");
                Assert.IsTrue(ColumnIsNvarchar850(),
                    "full_url should now be nvarchar(850). Actual: " + ColumnType());
                Assert.IsTrue(IndexExists(), "IX_urls_full_url should still exist after the conversion.");
                Assert.AreEqual(asciiUrl, GetUrlRaw(seededId),
                    "The URL must survive the varchar(1700) -> nvarchar(850) upgrade.");
            }
            finally
            {
                if (seededId > 0) { try { DeleteUrlRaw(seededId); } catch { /* best effort */ } }
            }
        }

        /// <summary>
        /// State C, Greek-collation case: a Greek customer who reached the current stable release
        /// stored Greek in <c>varchar(1700)</c> faithfully (their DB's Greek code page, CP1253).
        /// Converting that column to <c>nvarchar(850)</c> - exactly what <see cref="UrlFullUrlNvarchar"/>
        /// does - must keep the Greek byte-for-byte. Uses a self-contained temp table with an
        /// explicit <c>Greek_CI_AS</c> collation so the result is independent of the test database's
        /// own (Latin) collation. This is the permanent CI proof that the State C upgrade cannot
        /// corrupt Greek that was representable to begin with.
        /// </summary>
        [TestMethod]
        public void StateC_VarcharGreekCollation_ConvertsToNvarchar850_PreservingGreekUrl()
        {
            using (var c = new SqlConnection(ConnStr()))
            {
                c.Open();

                void Exec(string sql, string val = null)
                {
                    using (var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 })
                    {
                        if (val != null)
                            cmd.Parameters.Add(new SqlParameter("@u", SqlDbType.NVarChar, -1) { Value = val });
                        cmd.ExecuteNonQuery();
                    }
                }
                string Read()
                {
                    using (var cmd = new SqlCommand("SELECT full_url FROM #c", c))
                        return (string)cmd.ExecuteScalar();
                }

                // varchar(1700) under a Greek collation = how a Greek-collation State C DB holds full_url.
                Exec(@"IF OBJECT_ID('tempdb..#c') IS NOT NULL DROP TABLE #c;
                       CREATE TABLE #c (full_url varchar(1700) COLLATE Greek_CI_AS NOT NULL);");
                Exec("INSERT INTO #c (full_url) VALUES (@u);", GreekUrl);

                Assert.AreEqual(GreekUrl, Read(),
                    "Sanity: Greek is stored intact in varchar(1700) under a Greek collation (CP1253).");

                // The conversion UrlFullUrlNvarchar performs.
                Exec("ALTER TABLE #c ALTER COLUMN full_url nvarchar(850) NOT NULL;");

                Assert.AreEqual(GreekUrl, Read(),
                    "The Greek URL must survive varchar(1700) [Greek_CI_AS] -> nvarchar(850) byte-for-byte.");
            }
        }
    }
}
