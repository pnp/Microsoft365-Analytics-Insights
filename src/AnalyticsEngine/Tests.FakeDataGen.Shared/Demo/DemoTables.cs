using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace Tests.FakeDataGen.Demo
{
    internal sealed class DemoColumn
    {
        public string Name { get; }
        public SqlDbType Type { get; }
        public int Size { get; }

        /// <summary>
        /// Declared precision and scale for a <see cref="SqlDbType.Decimal"/> column. Stated rather than
        /// left to ADO.NET inference because a decimal parameter whose scale is narrower than the value
        /// silently truncates, and a money figure that quietly loses its fractional part is exactly the
        /// kind of wrong number nobody notices on a cost report.
        /// </summary>
        public byte Precision { get; }
        public byte Scale { get; }

        public DemoColumn(string name, SqlDbType type, int size = 0, byte precision = 0, byte scale = 0)
        {
            Name = name; Type = type; Size = size; Precision = precision; Scale = scale;
        }
    }

    internal sealed class DemoTable
    {
        public string Name { get; }
        public string Schema { get; }
        public string SqlName => "[" + Schema + "].[" + Name + "]";
        public bool SupplyIdentity { get; }
        public IReadOnlyList<DemoColumn> Columns { get; }

        /// <summary>The DemoTables file that declared it, in dependency order; see <see cref="DemoTables.All"/>.</summary>
        internal int Block { get; set; }
        private readonly int[] _textColumns;
        private readonly int[] _decimalColumns;
        public DemoTable(string name, bool identity, params DemoColumn[] columns)
            : this("dbo", name, identity, columns) { }

        public DemoTable(string schema, string name, bool identity, params DemoColumn[] columns)
        {
            Schema = schema; Name = name; SupplyIdentity = identity; Columns = columns;
            _textColumns = Enumerable.Range(0, columns.Length).Where(i =>
                columns[i].Type == SqlDbType.VarChar || columns[i].Type == SqlDbType.NVarChar).ToArray();
            _decimalColumns = Enumerable.Range(0, columns.Length).Where(i => columns[i].Type == SqlDbType.Decimal).ToArray();
        }
        public int BatchLimit(int requested) => Math.Min(requested, 2000 / Columns.Count);

        public void ValidateValues(object[] values)
        {
            if (values.Length != Columns.Count) throw new InvalidOperationException("Wrong row width for " + Name);
            foreach (int i in _textColumns)
            {
                if (!(values[i] is string text)) continue;
                if (Columns[i].Size > 0 && text.Length > Columns[i].Size)
                    throw new InvalidOperationException("Generated text exceeds the declared column width: " + Name + "." + Columns[i].Name);
                if (Columns[i].Type == SqlDbType.VarChar && text.Any(c => c > 127))
                    throw new InvalidOperationException("Non-ASCII synthetic text cannot be stored safely in " + Name + "." + Columns[i].Name);
            }
            foreach (int i in _decimalColumns)
            {
                if (values[i] == null) continue;
                if (!(values[i] is decimal number))
                    throw new InvalidOperationException("A decimal column needs a decimal value: " + Name + "." + Columns[i].Name);
                if (decimal.Round(number, Columns[i].Scale) != number)
                    throw new InvalidOperationException("Generated value would be truncated by the column's scale: "
                        + Name + "." + Columns[i].Name);
            }
        }
    }

    internal interface IDemoSink : IDisposable
    {
        void Write(DemoTable table, params object[] values);
        void Flush();
    }

    internal static partial class DemoTables
    {
        // Dependency order is also the SQL buffer-flush order: a child table's rows must reach SQL after
        // the parent rows their foreign keys point at.
        //
        // Declaration order is only dependency order WITHIN a file. DemoTables is split across three files
        // (this one, DemoCollaborationTables.cs and DemoPowerPlatformTables.cs), and C# runs a partial
        // class's static field initialisers part by part in compile order - which for this SDK-style
        // project is whatever order the file glob returns: alphabetical on Windows, so the collaboration
        // tables used to register before the hits they reference, and arbitrary on Linux. Every demo with
        // web activity then failed on its first flush with "The INSERT statement conflicted with the
        // FOREIGN KEY constraint FK_dbo.hits_clicked_elements_dbo.hits_hit_id", and only the test project,
        // which links the files in a hand-picked order, never saw it. So each file opens with Block(n),
        // and All orders by that block first: the cross-file order is stated, not inherited.
        private static List<DemoTable> _tables;
        private static List<DemoTable> Tables => _tables ?? (_tables = new List<DemoTable>());
        // Deliberately no initialiser: it must read 0 until a file's Block(n) runs, whichever part runs first.
        private static int _block;
        internal const int CoreBlock = 1, CollaborationBlock = 2, PowerPlatformBlock = 3;

        /// <summary>Every table, parents before children. A stable sort, so each file keeps its own order.</summary>
        public static IReadOnlyList<DemoTable> All => Tables.OrderBy(t => t.Block).ToList();

        private static int Block(int block) => _block = block;
        private static DemoColumn I(string name) => new DemoColumn(name, SqlDbType.Int);
        private static DemoColumn Y(string name) => new DemoColumn(name, SqlDbType.TinyInt);
        private static DemoColumn L(string name) => new DemoColumn(name, SqlDbType.BigInt);
        private static DemoColumn B(string name) => new DemoColumn(name, SqlDbType.Bit);
        private static DemoColumn D(string name) => new DemoColumn(name, SqlDbType.DateTime);
        private static DemoColumn N(string name, int size = 100) => new DemoColumn(name, SqlDbType.NVarChar, size);
        private static DemoColumn A(string name, int size) => new DemoColumn(name, SqlDbType.VarChar, size);
        private static DemoColumn G(string name) => new DemoColumn(name, SqlDbType.UniqueIdentifier);
        private static DemoColumn F(string name) => new DemoColumn(name, SqlDbType.Float);
        private static DemoColumn O(string name) => new DemoColumn(name, SqlDbType.DateTimeOffset);
        private static DemoColumn H(string name, int size) => new DemoColumn(name, SqlDbType.Binary, size);

        /// <summary>A money / credit column. Every agent-cost decimal in the schema is decimal(18,6).</summary>
        private static DemoColumn M(string name) => new DemoColumn(name, SqlDbType.Decimal, 0, 18, 6);
        private static DemoTable T(string name, bool identity, params DemoColumn[] columns) =>
            T("dbo", name, identity, columns);

        private static DemoTable T(string schema, string name, bool identity, params DemoColumn[] columns)
        {
            if (_block == 0)
                throw new InvalidOperationException("A DemoTables file must open with Block(n) before it declares a table: " + name);
            var table = new DemoTable(schema, name, identity, columns) { Block = _block };
            Tables.Add(table);
            return table;
        }
        private static DemoTable Named(string table) => T(table, true, I("id"), N("name"));
        private static DemoTable Content(string name, params DemoColumn[] columns) =>
            T("conversation_content", name, false, columns);
        private static DemoTable Daily(string table, params DemoColumn[] columns) =>
            T(table, false, new[] { I("user_id"), D("date"), D("last_activity_date") }.Concat(columns).ToArray());

        private static readonly int DeclaredCoreBlock = Block(CoreBlock);
        public static readonly DemoTable Departments = Named("user_departments");
        public static readonly DemoTable Jobs = Named("user_job_titles");
        public static readonly DemoTable Companies = Named("user_company_name");
        public static readonly DemoTable States = Named("user_state_or_province");
        public static readonly DemoTable Countries = Named("user_country_or_region");
        public static readonly DemoTable Offices = Named("user_office_locations");
        public static readonly DemoTable UsageLocations = Named("user_usage_locations");
        public static readonly DemoTable Licences = T("license_types", true, I("id"), N("name"), N("sku_id", 400));
        public static readonly DemoTable UserOrgTypes = T("user_org_types", true, I("id"), N("name"), Y("source_kind"),
            N("entra_attribute_name", 200), B("is_enabled"), I("source_generation"), D("last_refreshed_utc"));
        public static readonly DemoTable UserOrgValues = T("user_org_values", true, I("id"), I("org_type_id"), N("name", 848));
        public static readonly DemoTable Operations = T("event_operations", true, I("id"), A("operation_name", 250));
        public static readonly DemoTable Agents = T("copilot_agents", true, I("id"), N("name"), N("agent_id", 400), B("is_custom_agent"));
        public static readonly DemoTable Sites = T("sites", true, I("id"), N("url_base", 500), N("site_id"));
        public static readonly DemoTable Webs = T("webs", true, I("id"), N("url_base", 500), N("title", 250), I("site_id"));
        public static readonly DemoTable Urls = T("urls", true, I("id"), N("full_url", 850));
        public static readonly DemoTable Titles = T("page_titles", true, I("id"), N("title", 250));
        public static readonly DemoTable Extensions = T("event_file_ext", true, I("id"), A("extension_name", 250));
        public static readonly DemoTable FileNames = T("event_file_names", true, I("id"), N("file_name", 250));
        public static readonly DemoTable ItemTypes = T("event_types", true, I("id"), A("type_name", 250));
        public static readonly DemoTable Browsers = T("browsers", true, I("id"), A("browser_name", 250));
        public static readonly DemoTable Devices = T("devices", true, I("id"), A("device_name", 200));
        public static readonly DemoTable OperatingSystems = T("operating_systems", true, I("id"), A("os_name", 200));
        public static readonly DemoTable WebCountries = T("countries", true, I("id"), A("country_name", 250));
        public static readonly DemoTable WebCities = T("cities", true, I("id"), A("city_name", 250));
        public static readonly DemoTable WebProvinces = T("provinces", true, I("id"), N("province_name", 250));
        public static readonly DemoTable ResourceNames = T("copilot_event_accessed_resource_names", true, I("id"), N("name", 850));
        public static readonly DemoTable ResourceSites = T("copilot_event_accessed_resource_site_urls", true, I("id"), N("site_url", 850));
        public static readonly DemoTable ResourceTypes = Named("copilot_event_accessed_resource_types");
        public static readonly DemoTable InteractionTypes = Named("copilot_interaction_types");
        public static readonly DemoTable InteractionApps = Named("copilot_interaction_app_classes");
        public static readonly DemoTable ConversationTypes = Named("copilot_interaction_conversation_types");
        public static readonly DemoTable Keywords = Named("keywords");
        public static readonly DemoTable Languages = Named("languages");
        public static readonly DemoTable Users = T("users", true, I("id"), A("user_name", 250), N("mail", 400),
            N("azure_ad_id", 400), B("account_enabled"), D("last_updated"), N("postalcode", 50), I("department_id"),
            I("company_name_id"), I("job_title_id"), I("state_or_province_id"), I("country_or_region_id"),
            I("office_location_id"), I("usage_location_id"), I("manager_id"));
        public static readonly DemoTable Assignments = T("user_license_type_lookups", false, I("user_id"), I("license_type_id"));
        public static readonly DemoTable UserOrgAssignments = T("user_org_assignments", false,
            I("user_id"), I("org_type_id"), I("org_value_id"), D("last_updated_utc"));
        public static readonly DemoTable Sessions = T("sessions", true, I("id"), A("ai_session_id", 50), I("user_id"));
        public static readonly DemoTable InteractionSessions = T("copilot_interaction_sessions", true,
            I("id"), N("session_ref", 450), I("user_id"));
        public static readonly DemoTable Audit = T("audit_events", false, G("id"), I("user_id"), I("operation_id"), D("time_stamp"));
        // The credit estimate is what the importer's CopilotCreditEstimation works out for the turn: a total on
        // every row, and its JSON breakdown on agent turns (see DemoCopilotPersonas.Chat).
        public static readonly DemoTable Chats = T("copilot_chats", false, G("event_id"), N("app_host"), I("agent_id"),
            N("thread_id", 450), N("client_region", 50), N("copilot_log_version", 50), I("user_id"), D("time_stamp"),
            I("copilot_credit_estimate_total"), N("copilot_credit_estimate_json", -1));
        public static readonly DemoTable Resources = T("copilot_event_accessed_resources", false,
            G("copilot_chat_id"), I("resource_name_id"), I("resource_site_url_id"), I("resource_type_id"));
        // DLP. Declared after Chats/ResourceNames/ResourceTypes because dependency order is also the
        // SQL buffer-flush order, and copilot_dlp_events has foreign keys into all of them.
        public static readonly DemoTable SensitivityLabels = T("sensitivity_labels", true, I("id"), N("label_id", 100));
        public static readonly DemoTable DlpPolicies = T("dlp_policies", true, I("id"), N("policy_id", 200), N("name", 400));
        public static readonly DemoTable DlpRules = T("dlp_rules", true, I("id"), N("rule_id", 200), N("name", 400),
            I("dlp_policy_id"), N("severity", 50), N("rule_mode", 50));
        public static readonly DemoTable DlpActions = T("dlp_actions", true, I("id"), N("name", 100));
        public static readonly DemoTable CopilotDlpEvents = T("copilot_dlp_events", false,
            G("copilot_chat_id"), I("dlp_policy_id"), I("dlp_rule_id"), I("dlp_action_id"),
            I("resource_name_id"), I("resource_type_id"), I("sensitivity_label_id"), B("is_blocked"));
        public static readonly DemoTable DlpRuleMatches = T("dlp_rule_matches", false,
            G("event_id"), I("dlp_policy_id"), I("dlp_rule_id"), I("dlp_action_id"), B("is_blocked"));
        public static readonly DemoTable SharePointAudit = T("event_meta_sharepoint", false, G("event_id"), I("url_id"),
            I("file_extension_id"), I("file_name_id"), I("related_web_id"), I("item_type_id"));
        public static readonly DemoTable Hits = T("hits", true, I("url_id"), D("hit_timestamp"), I("session_id"),
            I("page_title_id"), I("web_id"), I("agent_id"), I("device_id"), I("os_id"),
            F("seconds_on_page"), F("page_load_time"), G("page_request_id"), I("country_id"), I("city_id"),
            I("location_province_id"), I("id"));
        public static readonly DemoTable Interactions = T("copilot_interactions", true,
            N("graph_interaction_id", 200), I("session_id"), I("user_id"), N("request_id", 200),
            I("interaction_type_id"), I("app_class_id"), I("conversation_type_id"), D("created_utc"),
            I("body_char_count"), I("body_word_count"), I("attachment_count"), I("link_count"),
            I("mention_count"), I("context_count"), I("response_latency_ms"), I("language_id"), F("sentiment_score"), L("id"));
        public static readonly DemoTable PromptTaxonomies = T("copilot_prompt_taxonomies", false,
            N("version", 64), N("categories_json", -1));
        public static readonly DemoTable PromptClassifications = T("copilot_prompt_classifications", false,
            L("interaction_id"), N("category_id", 40), N("taxonomy_version", 64), N("human_mode", 20));
        // Key phrases Azure AI Language extracted from a user prompt. The table's own identity id is left to SQL.
        public static readonly DemoTable InteractionKeywords = T("copilot_interaction_keywords", false,
            L("interaction_id"), I("keyword_id"));
        public static readonly DemoTable InteractionWatermarks = T("copilot_interaction_user_watermarks", false,
            I("user_id"), D("last_interaction_utc"), D("last_run_utc"), I("consecutive_empty_or_failed"),
            D("skip_until_utc"), N("last_error", 500));
        public static readonly DemoTable InteractionBodies = Content("interaction_bodies",
            L("interaction_id"), D("created_utc"), Y("kind"), Y("content_format"), I("char_count"),
            new DemoColumn("body", SqlDbType.VarBinary, -1), new DemoColumn("captured_utc", SqlDbType.DateTime2));
        public static readonly DemoTable ResponseSummaries = Content("response_summaries",
            L("interaction_id"), D("created_utc"), Y("outcome"), N("summary", 1000), N("model_deployment", 128),
            new DemoColumn("summarised_utc", SqlDbType.DateTime2));
        public static readonly DemoTable ConversationUserReads = Content("user_reads", I("user_id"),
            new DemoColumn("read_from_utc", SqlDbType.DateTime2), new DemoColumn("read_to_utc", SqlDbType.DateTime2));
        public static readonly DemoTable ConversationCaptureState = Content("capture_state",
            Y("singleton"), B("full_capture_enabled"), B("summaries_enabled"), I("retention_days"),
            new DemoColumn("full_capture_since_utc", SqlDbType.DateTime2),
            new DemoColumn("summaries_since_utc", SqlDbType.DateTime2), N("summary_model_deployment", 128),
            I("audit_retention_days"), new DemoColumn("last_cycle_utc", SqlDbType.DateTime2),
            new DemoColumn("covered_from_utc", SqlDbType.DateTime2));
        public static readonly DemoTable Teams = Daily("teams_user_activity_log", L("private_chat_count"), L("team_chat_count"),
            L("post_messages"), L("reply_messages"), L("urgent_messages"), L("calls_count"), L("meetings_count"),
            L("adhoc_meetings_attended_count"), L("adhoc_meetings_organized_count"), L("meetings_attended_count"),
            L("meetings_organized_count"), L("scheduled_onetime_meetings_attended_count"), L("scheduled_onetime_meetings_organized_count"),
            L("scheduled_recurring_meetings_attended_count"), L("scheduled_recurring_meetings_organized_count"),
            I("audio_duration_seconds"), I("video_duration_seconds"), I("screenshare_duration_seconds"));
        public static readonly DemoTable Outlook = Daily("outlook_user_activity_log", L("email_send_count"),
            L("email_receive_count"), L("email_read_count"), L("meeting_created_count"), L("meeting_interacted_count"));
        public static readonly DemoTable SharePoint = Daily("sharepoint_user_activity_log",
            L("viewed_or_edited"), L("synced"), L("shared_internally"), L("shared_externally"));
        public static readonly DemoTable OneDrive = Daily("onedrive_user_activity_log",
            L("viewed_or_edited"), L("synced"), L("shared_internally"), L("shared_externally"));
        public static readonly DemoTable Engage = Daily("yammer_user_activity_log", I("posted_count"), I("read_count"), I("liked_count"));
        public static readonly DemoTable TeamsDevices = Daily("teams_user_device_usage_log", B("used_web"), B("used_win_phone"),
            B("used_linux"), B("used_chrome_os"), B("used_ios"), B("used_android"), B("used_mac"), B("used_windows"));
        public static readonly DemoTable EngageDevices = Daily("yammer_device_activity_log", B("used_web"), B("used_win_phone"),
            B("used_android"), B("used_ipad"), B("used_iphone"), B("used_others"));
        public static readonly DemoTable Platforms = Daily("platform_user_activity_log",
            new[] { "windows", "mac", "mobile", "web", "outlook", "word", "excel", "powerpoint", "onenote", "teams",
                "outlook_windows", "word_windows", "excel_windows", "powerpoint_windows", "onenote_windows", "teams_windows",
                "outlook_mac", "word_mac", "excel_mac", "powerpoint_mac", "onenote_mac", "teams_mac",
                "outlook_mobile", "word_mobile", "excel_mobile", "powerpoint_mobile", "onenote_mobile", "teams_mobile",
                "outlook_web", "word_web", "excel_web", "powerpoint_web", "onenote_web", "teams_web" }.Select(B).ToArray());
        public static readonly DemoTable CopilotUsage = Daily("copilot_usage_user_activity_log", I("report_period_days"),
            I("prompts_all_apps"), I("prompts_chat_work"), I("prompts_chat_web"), I("active_usage_days"),
            D("chat_last_activity_date"), D("teams_last_activity_date"), D("word_last_activity_date"),
            D("outlook_last_activity_date"), D("excel_last_activity_date"), D("powerpoint_last_activity_date"),
            D("onenote_last_activity_date"), D("chat_work_last_activity_date"), D("agent_last_activity_date"),
            B("is_upn_obfuscated"));
        public static readonly DemoTable CopilotCounts = T("copilot_user_count_log", false,
            D("report_refresh_date"), D("report_date"), N("report_type", 20), I("report_period_days"), N("app_name"),
            I("enabled_users"), I("active_users"), L("prompts_submitted"), F("average_prompts_submitted"));
        public static readonly DemoTable CopilotModels = T("copilot_ai_models", true,
            I("id"), N("name"), N("provider_name"), N("version"));
        public static readonly DemoTable CopilotPlugins = T("copilot_ai_system_plugins", true,
            I("id"), N("plugin_id", 255), N("name", 255), N("version", 50));
        public static readonly DemoTable CopilotEventModels = T("copilot_event_ai_models", false,
            G("copilot_chat_id"), I("model_id"));
        public static readonly DemoTable CopilotEventPlugins = T("copilot_event_ai_system_plugins", false,
            G("copilot_chat_id"), I("ai_system_plugin_id"));
        public static readonly DemoTable CopilotMeetings = T("online_meetings", true,
            I("id"), D("created"), N("meeting_id", 200), N("name"));
        public static readonly DemoTable CopilotFileContexts = T("copilot_event_files", false,
            G("copilot_chat_id"), I("file_name_id"), I("file_extension_id"), I("url_id"), I("site_id"));
        public static readonly DemoTable CopilotMeetingContexts = T("copilot_event_meetings", false,
            G("copilot_chat_id"), I("meeting_id"));

        // Agent costs. Declared last because copilot_studio_credit_user_daily has a foreign key into
        // dbo.users, and the declaration order is also the SQL buffer-flush order.
        //
        // The identity columns are deliberately NOT supplied: unlike the dimension tables nothing references
        // these rows by id, so letting SQL Server assign them keeps the generator out of the way of the real
        // importers' own numbering.
        public static readonly DemoTable StudioCredits = T("copilot_studio_credit_daily", false,
            D("usage_date"), N("environment_id", 200), N("environment_name", 255), N("agent_id", 200),
            N("agent_name", 255), N("harness", 50), N("feature_name", 200),
            M("billed_credits"), M("non_billed_credits"), I("distinct_users"), D("last_refreshed_utc"),
            N("dimension_hash", 64), D("imported_utc"));
        public static readonly DemoTable StudioUserCredits = T("copilot_studio_credit_user_daily", false,
            D("usage_date"), N("entra_object_id", 200), I("user_id"), N("environment_id", 200),
            N("environment_name", 255), N("agent_id", 200), M("billed_credits"), N("unit", 50),
            N("dimension_hash", 64), D("imported_utc"));
        public static readonly DemoTable StudioCapacity = T("copilot_studio_credit_capacity", false,
            D("snapshot_utc"), D("consumption_as_of"), M("entitled"), M("consumed"), N("consumption_type", 50),
            M("allocated"), M("available"), M("pay_as_you_go_consumed"), N("status", 50));
        public static readonly DemoTable AzureCosts = T("azure_cost_daily", false,
            D("usage_date"), N("scope", 400), N("subscription_id", 100), N("resource_id", 850),
            N("resource_group", 255), N("service_name", 255), N("meter_category", 255),
            N("meter_sub_category", 255), N("meter_name", 255), M("cost"), N("currency", 10),
            M("quantity"), B("is_estimated"), N("tag_key", 256), N("tag_value", 512),
            N("row_hash", 64), D("imported_utc"));
        public static readonly DemoTable AgentCostImports = T("agent_cost_import_log", false,
            N("import_name", 100), D("imported_utc"), D("window_from"), D("window_to"),
            I("rows_read"), I("rows_saved"), N("error", 1000));

        // Copilot credit history (preview). The collector's own tables, in foreign-key order: a sweep (run)
        // before its work rows, an observation before its service and unevaluated rows. No identity is
        // supplied; history and context ids are SQL Server's own, as the live collector leaves them.
        public static readonly DemoTable CostControl = T("copilot_cost_control", false,
            I("singleton"), A("generation", 32), B("blocked"));
        public static readonly DemoTable CostRuns = T("copilot_cost_runs", false,
            G("run_id"), A("generation", 32), D("inventory_date"), B("inventory_complete"), I("inventory_pages"),
            L("fence"), O("last_served"), O("last_attempt"), O("last_completed"), A("outcome", 40), I("context_phase"));
        public static readonly DemoTable CostWork = T("copilot_cost_work", false,
            G("run_id"), G("object_id"), I("user_id"), I("attempts"), O("next_attempt"), B("completed"), B("observed"),
            B("measured"), B("empty"), B("partial"), I("unevaluated"), A("outcome", 40));
        public static readonly DemoTable CostObservations = T("copilot_cost_observations", false,
            D("observation_date"), G("object_id"), I("user_id"), O("observed_at"), Y("quality"), A("period_status", 40),
            N("selection_status", -1));
        public static readonly DemoTable CostServices = T("copilot_cost_services", false,
            D("observation_date"), G("object_id"), H("category_hash", 32), N("category", -1), N("policy_id", -1),
            F("consumed_quantity"), N("unit", -1), B("allowed"), N("decision_reason", -1), O("source_modified"),
            N("period_limit", -1), N("per_user_limit", -1), N("capacity", -1), N("remaining", -1), N("data_status", -1));
        public static readonly DemoTable CostUnevaluated = T("copilot_cost_unevaluated", false,
            D("observation_date"), G("object_id"), I("ordinal"), N("category", -1), N("reason", -1));
        public static readonly DemoTable CostHistory = T("copilot_cost_history", false,
            G("run_id"), G("publication_id"), D("observation_date"), G("object_id"), O("observed_at"), Y("quality"), N("bundle", -1));
        public static readonly DemoTable CostContext = T("copilot_cost_context", false,
            G("run_id"), O("observed_at"), A("kind", 20), N("source_url", 4000), N("document", -1));
    }
}
