/* =====================================================================================================
   ConversationContentBenchmark.sql

   Synthetic fixture for Invoke-ConversationContentBenchmark.ps1, which measures milestone 27 (governed
   capture of full Copilot prompts, responses and response summaries in the conversation_content schema).

   This file only creates generator procedures in a [bench] schema. The script drives them:

     bench.create_dbo_schema    the dbo tables M27 reads, joins and cascades from, with their production
                                DDL (copied from AddCopilotInteractionHistory.manual.sql and the later
                                migrations that changed them), plus __MigrationHistory with the M27
                                predecessor stamped so the real .manual.sql can be applied unchanged.
                                Interaction ids start as int, as they were then: M27's foreign keys
                                need that, and the script widens them to bigint with the real
                                WidenCopilotInteractionIds script before it measures the current schema.
    bench.build_pools          synthetic prompt, response and summary text, compressed exactly as the
                                importer sends it (COMPRESS of nvarchar = gzip of UTF-16LE).
     bench.build_dbo_data       users, sessions, interactions and copilot_chats, then every production index
                                and foreign key (indexes are built after the load, so the load is fast).
     bench.fill_content         bodies and summaries for the interactions inside the retention period,
                                as if capture had been on for that long.
     bench.drop_content         removes everything the migration created, so the migration can be applied
                                again (M0 repeats).

   bench.simulate_capture (one importer chunk through the real capture procedures and table-valued
   parameters) and the test-only candidate procedures live in ConversationContentBenchmark.Capture.sql,
   because they need the migration's table types; the script applies that file after every migration.

   DATA SHAPE (all synthetic, all Contoso)
     * About 16.5 interactions per user per day (1-3 sessions a day, 1-7 prompt/response pairs a session),
       which is what 10^8 interactions for 200,000 people over 30 days works out to. 1 user in 100 is a
       "power user" with four times as many sessions.
     * Interaction ids are assigned in (day, user, time) order, as a daily import would assign them.
     * Prompt length is log-normal (median ~150 characters, mean ~400, sigma 1.4, capped at 16,000);
       response length is log-normal (median ~1,500, mean ~2,500, sigma 1.0, capped at 40,000). Responses
       carry light HTML. 1 word in 23 is accented, so the text is not pure ASCII.
     * 15% of sessions use one of 39 agents, with a Zipf-like popularity (agent 1 is the most used).
     * copilot_chats has one row per prompt, thread_id = the session's session_ref, with the agent mix above.
       No timed statement reads it, since M27 has no agent-scoped read; it is there so M2 reports the content
       tables' size beside a realistically sized copilot_chats.
     * 1 user in 50 has no captured content (fill_content skips them), so purge with and without content
       can be compared on users of the same shape.
   ===================================================================================================== */
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
IF SCHEMA_ID(N'bench') IS NULL EXEC (N'CREATE SCHEMA bench AUTHORIZATION dbo;');
GO

/* ----------------------------------------------------------------------------------------------------
   dbo schema - the production DDL of every table M27 touches.
   ---------------------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE bench.create_dbo_schema
AS
BEGIN
 SET NOCOUNT ON;
 SET XACT_ABORT ON;

 IF OBJECT_ID(N'bench.n', N'U') IS NULL
 BEGIN
  CREATE TABLE bench.n (n int NOT NULL CONSTRAINT PK_bench_n PRIMARY KEY);
  ;WITH a AS (SELECT TOP (2000000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
              FROM sys.all_columns c1 CROSS JOIN sys.all_columns c2)
  INSERT bench.n WITH (TABLOCK) (n) SELECT n FROM a;
 END;

 CREATE TABLE dbo.__MigrationHistory (
  MigrationId nvarchar(150) NOT NULL,
  ContextKey nvarchar(300) NOT NULL,
  Model varbinary(max) NOT NULL,
  ProductVersion nvarchar(32) NOT NULL,
  CONSTRAINT [PK_dbo.__MigrationHistory] PRIMARY KEY (MigrationId, ContextKey));
 INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
 VALUES (N'202612041400001_IndexAgentProfileLookups', N'Common.Entities.Migrations.Configuration', 0x00, N'6.4.4');

 CREATE TABLE dbo.users (id int IDENTITY NOT NULL, user_name nvarchar(450) NOT NULL, CONSTRAINT [PK_dbo.users] PRIMARY KEY (id));
 CREATE TABLE dbo.languages (id int IDENTITY NOT NULL, name nvarchar(100) NULL, CONSTRAINT [PK_dbo.languages] PRIMARY KEY (id));
 CREATE TABLE dbo.keywords (id int IDENTITY NOT NULL, name nvarchar(450) NULL, CONSTRAINT [PK_dbo.keywords] PRIMARY KEY (id));

 CREATE TABLE dbo.copilot_interaction_app_classes (id int IDENTITY NOT NULL, name nvarchar(100), CONSTRAINT [PK_dbo.copilot_interaction_app_classes] PRIMARY KEY (id));
 CREATE TABLE dbo.copilot_interaction_conversation_types (id int IDENTITY NOT NULL, name nvarchar(100), CONSTRAINT [PK_dbo.copilot_interaction_conversation_types] PRIMARY KEY (id));
 CREATE TABLE dbo.copilot_interaction_devices (id int IDENTITY NOT NULL, name nvarchar(100), CONSTRAINT [PK_dbo.copilot_interaction_devices] PRIMARY KEY (id));
 CREATE TABLE dbo.copilot_interaction_types (id int IDENTITY NOT NULL, name nvarchar(100), CONSTRAINT [PK_dbo.copilot_interaction_types] PRIMARY KEY (id));
 CREATE TABLE dbo.copilot_interaction_locales (id int IDENTITY NOT NULL, name nvarchar(100), CONSTRAINT [PK_dbo.copilot_interaction_locales] PRIMARY KEY (id));
 CREATE TABLE dbo.copilot_interaction_sessions (
  id int IDENTITY NOT NULL,
  session_ref nvarchar(450) NOT NULL,
  user_id int NOT NULL,
  CONSTRAINT [PK_dbo.copilot_interaction_sessions] PRIMARY KEY (id));
 -- Interaction ids are int here and in the two tables below on purpose: this is the schema M27 was applied to.
 -- The later WidenCopilotInteractionIds script, which the benchmark runs, makes all of them bigint.
 CREATE TABLE dbo.copilot_interactions (
  id int IDENTITY NOT NULL,
  graph_interaction_id nvarchar(200) NOT NULL,
  session_id int NOT NULL,
  user_id int NOT NULL,
  request_id nvarchar(200),
  interaction_type_id int,
  app_class_id int,
  conversation_type_id int,
  locale_id int,
  device_id int,
  created_utc datetime NOT NULL,
  body_char_count int NOT NULL,
  body_word_count int NOT NULL,
  attachment_count int NOT NULL,
  link_count int NOT NULL,
  mention_count int NOT NULL,
  context_count int NOT NULL,
  response_latency_ms int,
  sentiment_score float,
  language_id int,
  CONSTRAINT [PK_dbo.copilot_interactions] PRIMARY KEY (id));
 CREATE TABLE dbo.copilot_interaction_keywords (
  id int IDENTITY NOT NULL,
  interaction_id int NOT NULL,
  keyword_id int NOT NULL,
  CONSTRAINT [PK_dbo.copilot_interaction_keywords] PRIMARY KEY (id));
 CREATE TABLE dbo.copilot_prompt_classifications (
  interaction_id int NOT NULL,
  category_id nvarchar(80) NOT NULL,
  taxonomy_version nvarchar(64) NOT NULL,
  human_mode tinyint NULL,
  CONSTRAINT [PK_dbo.copilot_prompt_classifications] PRIMARY KEY (interaction_id));
 CREATE TABLE dbo.copilot_interaction_user_watermarks (
  id int IDENTITY NOT NULL,
  user_id int NOT NULL,
  last_interaction_utc datetime,
  last_run_utc datetime,
  consecutive_empty_or_failed int NOT NULL,
  skip_until_utc datetime,
  last_error nvarchar(500),
  CONSTRAINT [PK_dbo.copilot_interaction_user_watermarks] PRIMARY KEY (id));
 CREATE TABLE dbo.copilot_interaction_import_log (
  id int IDENTITY NOT NULL,
  run_started_utc datetime NOT NULL,
  run_finished_utc datetime,
  users_in_scope int NOT NULL,
  users_scanned int NOT NULL,
  users_skipped int NOT NULL,
  users_failed int NOT NULL,
  interactions_read int NOT NULL,
  interactions_saved int NOT NULL,
  cognitive_docs_scored int NOT NULL,
  error nvarchar(1000),
  CONSTRAINT [PK_dbo.copilot_interaction_import_log] PRIMARY KEY (id));

 CREATE TABLE dbo.copilot_agents (id int IDENTITY NOT NULL, name nvarchar(450) NULL, CONSTRAINT [PK_dbo.copilot_agents] PRIMARY KEY (id));
 CREATE TABLE dbo.copilot_chats (
  event_id uniqueidentifier NOT NULL,
  app_host nvarchar(max),
  agent_id int,
  copilot_credit_estimate_total int,
  copilot_credit_estimate_json nvarchar(max),
  thread_id nvarchar(450),
  client_region nvarchar(50),
  copilot_log_version nvarchar(50),
  user_id int,
  time_stamp datetime,
  conversation_id nvarchar(450),
  CONSTRAINT [PK_dbo.copilot_chats] PRIMARY KEY (event_id));

 INSERT dbo.copilot_interaction_types (name) VALUES (N'userPrompt'), (N'aiResponse'), (N'unknownFutureValue');
 INSERT dbo.copilot_interaction_app_classes (name) VALUES
  (N'IPM.SkypeTeams.Message.Copilot.BizChat'), (N'IPM.SkypeTeams.Message.Copilot.Teams'), (N'IPM.SkypeTeams.Message.Copilot.Word'),
  (N'IPM.SkypeTeams.Message.Copilot.Outlook'), (N'IPM.SkypeTeams.Message.Copilot.Excel'), (N'IPM.SkypeTeams.Message.Copilot.PowerPoint'),
  (N'IPM.SkypeTeams.Message.Copilot.Loop'), (N'IPM.SkypeTeams.Message.Copilot.OneNote');
 INSERT dbo.copilot_interaction_conversation_types (name) VALUES (N'appchat'), (N'bizchat'), (N'unknownFutureValue');
 INSERT dbo.copilot_interaction_locales (name) VALUES (N'en-us'), (N'en-gb'), (N'es-es'), (N'fr-fr'), (N'de-de');
 INSERT dbo.copilot_interaction_devices (name) VALUES (N'Windows'), (N'Web'), (N'Mac'), (N'iOS'), (N'Android');
 INSERT dbo.languages (name) VALUES (N'English'), (N'Spanish'), (N'French'), (N'German'), (N'Italian'), (N'Portuguese'),
  (N'Dutch'), (N'Polish'), (N'Swedish'), (N'Japanese');
 INSERT dbo.copilot_agents (name) SELECT CONCAT(N'Contoso Agent ', RIGHT(CONCAT(N'0', n), 2)) FROM bench.n WHERE n <= 40;
END;
GO

/* ----------------------------------------------------------------------------------------------------
   Text pools. Bodies are assigned to interactions by (kind, id % slots), so the database holds the
   realistic number of DISTINCT bodies' worth of bytes without paying COMPRESS() per row at 10M rows.
   ---------------------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE bench.build_pools
 @slots int = 4096
AS
BEGIN
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 IF OBJECT_ID(N'bench.words', N'U') IS NOT NULL DROP TABLE bench.words;
 IF OBJECT_ID(N'bench.body_pool', N'U') IS NOT NULL DROP TABLE bench.body_pool;
 IF OBJECT_ID(N'bench.summary_pool', N'U') IS NOT NULL DROP TABLE bench.summary_pool;

 -- 2,000 words: 60 common English words at the head of the distribution, then synthetic two- and
 -- three-syllable words. 1 in 23 is accented.
 CREATE TABLE bench.words (id int NOT NULL PRIMARY KEY, w nvarchar(40) NOT NULL);
 DECLARE @common TABLE (id int IDENTITY(1, 1) PRIMARY KEY, w nvarchar(40));
 INSERT @common (w) VALUES (N'the'), (N'and'), (N'to'), (N'of'), (N'a'), (N'in'), (N'for'), (N'is'), (N'on'), (N'that'),
  (N'with'), (N'please'), (N'can'), (N'you'), (N'summarise'), (N'report'), (N'meeting'), (N'Contoso'), (N'draft'), (N'email'),
  (N'this'), (N'it'), (N'we'), (N'be'), (N'as'), (N'from'), (N'by'), (N'our'), (N'are'), (N'will'), (N'team'), (N'project'),
  (N'customer'), (N'sales'), (N'plan'), (N'next'), (N'week'), (N'update'), (N'notes'), (N'action'), (N'items'), (N'budget'),
  (N'review'), (N'document'), (N'slide'), (N'table'), (N'data'), (N'list'), (N'key'), (N'points'), (N'help'), (N'me'),
  (N'write'), (N'short'), (N'about'), (N'what'), (N'how'), (N'should'), (N'have'), (N'Fabrikam');
 DECLARE @syl TABLE (i int PRIMARY KEY, s nvarchar(4));
 INSERT @syl (i, s) VALUES (0, N'ka'), (1, N'lo'), (2, N'mi'), (3, N'ren'), (4, N'tas'), (5, N'vo'), (6, N'qui'), (7, N'dor'),
  (8, N'pel'), (9, N'sa'), (10, N'te'), (11, N'nu'), (12, N'gar'), (13, N'bis'), (14, N'fo'), (15, N'lin'), (16, N'mar'),
  (17, N'cos'), (18, N'ti'), (19, N'ber');
 INSERT bench.words (id, w)
 SELECT n.n,
  CASE WHEN n.n <= 60 THEN c.w
       ELSE CASE WHEN n.n % 23 = 0 THEN REPLACE(s1.s + s2.s + ISNULL(s3.s, N''), N'e', NCHAR(233)) ELSE s1.s + s2.s + ISNULL(s3.s, N'') END END
 FROM bench.n n
 LEFT JOIN @common c ON c.id = n.n
 JOIN @syl s1 ON s1.i = n.n % 20
 JOIN @syl s2 ON s2.i = (n.n / 20) % 20
 LEFT JOIN @syl s3 ON s3.i = (n.n / 400) % 20 AND n.n > 400
 WHERE n.n <= 2000;

 -- The pools use deterministic pseudo-random numbers (an MD5 of a salt), so every run and every scale
 -- point gets the same text, and there is no NEWID() for the optimiser to re-evaluate inside a join (a
 -- NEWID() rank pushed into the words join as a residual predicate is evaluated tokens x 2,000 times).
 -- Log-normal lengths (Box-Muller), clipped.
 SELECT k.kind, s.n AS slot,
  CAST(CASE WHEN v.len < k.min_len THEN k.min_len WHEN v.len > k.max_len THEN k.max_len ELSE v.len END AS int) AS target_len
 INTO #lens
 FROM (VALUES (1, 5.01, 1.40, 8, 16000), (2, 7.30, 1.02, 40, 40000)) k(kind, mu, sigma, min_len, max_len)
 JOIN bench.n s ON s.n <= @slots
 CROSS APPLY (SELECT
   ((CAST(CAST(HASHBYTES('MD5', CONCAT('u1.', k.kind, '.', s.n)) AS binary(4)) AS int) & 2147483647) % 999999 + 1) / 1000000.0 AS u1,
   ((CAST(CAST(HASHBYTES('MD5', CONCAT('u2.', k.kind, '.', s.n)) AS binary(4)) AS int) & 2147483647) % 1000000) / 1000000.0 AS u2) r
 CROSS APPLY (SELECT EXP(k.mu + k.sigma * SQRT(-2.0 * LOG(r.u1)) * COS(2.0 * PI() * r.u2)) AS len) v;

 -- One word per position, Zipf-like (rank = floor(2000^u)). Responses get paragraph HTML.
 SELECT l.kind, l.slot, p.n AS pos,
  CAST(FLOOR(POWER(CAST(2000 AS float),
   ((CAST(CAST(HASHBYTES('MD5', CONCAT('w.', l.kind, '.', l.slot, '.', p.n)) AS binary(4)) AS int) & 2147483647) % 1000000) / 1000000.0)) AS int) AS word_rank
 INTO #tok0
 FROM #lens l
 JOIN bench.n p ON p.n <= l.target_len / 5 + 2;

 SELECT t.kind, t.slot, t.pos,
  CASE WHEN t.kind = 2 AND t.pos % 37 = 1 THEN N'<p>' ELSE N'' END
  + w.w
  + CASE WHEN t.kind = 2 AND t.pos % 37 = 0 THEN N'.</p>' WHEN t.pos % 13 = 0 THEN N',' WHEN t.pos % 17 = 0 THEN N'.' ELSE N'' END AS token
 INTO #tokens
 FROM #tok0 t
 INNER HASH JOIN bench.words w ON w.id = t.word_rank;
 DROP TABLE #tok0;

 CREATE TABLE bench.body_pool (
  kind tinyint NOT NULL,
  slot int NOT NULL,
  content_format tinyint NOT NULL,
  char_count int NOT NULL,
  word_count int NOT NULL,
  body varbinary(max) NOT NULL,
  CONSTRAINT PK_bench_body_pool PRIMARY KEY (kind, slot));

 ;WITH t AS (
  SELECT l.kind, l.slot, l.target_len,
   STRING_AGG(CAST(tk.token AS nvarchar(max)), N' ') WITHIN GROUP (ORDER BY tk.pos) AS txt
  FROM #lens l JOIN #tokens tk ON tk.kind = l.kind AND tk.slot = l.slot
  GROUP BY l.kind, l.slot, l.target_len)
 INSERT bench.body_pool (kind, slot, content_format, char_count, word_count, body)
 SELECT t.kind, t.slot - 1, t.kind, LEN(x.txt), (LEN(x.txt) - LEN(REPLACE(x.txt, N' ', N''))) + 1, COMPRESS(x.txt)
 FROM t
 CROSS APPLY (SELECT CASE WHEN t.kind = 2 THEN LEFT(t.txt, t.target_len) + N'</p>' ELSE LEFT(t.txt, t.target_len) END AS txt) x;

 -- Summaries: plain text, 150-900 characters.
 CREATE TABLE bench.summary_pool (slot int NOT NULL PRIMARY KEY, summary nvarchar(1000) NOT NULL);
 ;WITH s AS (
  SELECT s.n AS slot, 150 + (CAST(CAST(HASHBYTES('MD5', CONCAT('sl.', s.n)) AS binary(4)) AS int) & 2147483647) % 751 AS target_len
  FROM bench.n s WHERE s.n <= @slots)
 SELECT s.slot, s.target_len, p.n AS pos,
  CAST(FLOOR(POWER(CAST(2000 AS float),
   ((CAST(CAST(HASHBYTES('MD5', CONCAT('sw.', s.slot, '.', p.n)) AS binary(4)) AS int) & 2147483647) % 1000000) / 1000000.0)) AS int) AS word_rank
 INTO #stok0
 FROM s
 JOIN bench.n p ON p.n <= s.target_len / 5 + 2;

 INSERT bench.summary_pool (slot, summary)
 SELECT t.slot - 1, LEFT(STRING_AGG(CAST(w.w AS nvarchar(max)), N' ') WITHIN GROUP (ORDER BY t.pos), MAX(t.target_len))
 FROM #stok0 t
 INNER HASH JOIN bench.words w ON w.id = t.word_rank
 GROUP BY t.slot;
 DROP TABLE #stok0;
END;
GO

/* ----------------------------------------------------------------------------------------------------
   Users, sessions, interactions and copilot_chats; then the production indexes and foreign keys.
   ---------------------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE bench.build_dbo_data
 @interactions int,
 @history_days int = 46
AS
BEGIN
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 DECLARE @slots int = (SELECT COUNT(*) FROM bench.body_pool WHERE kind = 1);
 DECLARE @users int = CEILING(@interactions / (@history_days * 16.48));
 DECLARE @start datetime = DATEADD(DAY, -@history_days, CAST(CAST(SYSUTCDATETIME() AS date) AS datetime));

 INSERT dbo.users WITH (TABLOCK) (user_name)
 SELECT CONCAT(N'user', n, N'@contoso.com') FROM bench.n WHERE n <= @users ORDER BY n;

 -- Sessions per user-day.
 SELECT u.id AS user_id, d.n - 1 AS day_no,
  CASE WHEN u.id % 100 = 0 THEN 4 ELSE 1 END * (1 + ABS(CHECKSUM(NEWID()) % 3)) AS sessions
 INTO #ud
 FROM dbo.users u CROSS JOIN bench.n d
 WHERE d.n <= @history_days;

 SELECT ud.user_id, ud.day_no, k.n AS k,
  420 + ABS(CHECKSUM(NEWID()) % 690) AS start_minute,
  1 + ABS(CHECKSUM(NEWID()) % 7) AS pairs,
  CASE WHEN ABS(CHECKSUM(NEWID()) % 100) < 15
       THEN CAST(FLOOR(POWER(39.999, (ABS(CHECKSUM(NEWID()) % 1000000)) / 1000000.0)) AS int) END AS agent_id,
  ABS(CHECKSUM(NEWID()) % 100) AS app_roll,
  1 + ABS(CHECKSUM(NEWID()) % 100) AS device_roll,
  LOWER(CONVERT(nvarchar(36), NEWID())) AS session_ref
 INTO #s0
 FROM #ud ud JOIN bench.n k ON k.n <= ud.sessions;

 SELECT ROW_NUMBER() OVER (ORDER BY day_no, user_id, start_minute, k) AS id, *
 INTO #s FROM #s0;
 DROP TABLE #s0;
 CREATE UNIQUE CLUSTERED INDEX cx ON #s (id);

 SET IDENTITY_INSERT dbo.copilot_interaction_sessions ON;
 INSERT dbo.copilot_interaction_sessions WITH (TABLOCK) (id, session_ref, user_id)
 SELECT id, session_ref, user_id FROM #s ORDER BY id;
 SET IDENTITY_INSERT dbo.copilot_interaction_sessions OFF;

 -- Prompt/response pairs: prompt every 1-4 minutes within the session, response 2-25 seconds later.
 SELECT s.id AS session_id, s.user_id, s.day_no, p.n AS pair_no,
  DATEADD(MILLISECOND, ABS(CHECKSUM(NEWID()) % 1000),
   DATEADD(SECOND, (p.n - 1) * 150 + ABS(CHECKSUM(NEWID()) % 90),
    DATEADD(MINUTE, s.start_minute, DATEADD(DAY, s.day_no, @start)))) AS prompt_utc,
  2000 + ABS(CHECKSUM(NEWID()) % 23000) AS latency_ms,
  LOWER(REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N'')) AS request_id,
  CASE WHEN s.app_roll < 45 THEN 1 WHEN s.app_roll < 65 THEN 2 WHEN s.app_roll < 75 THEN 3 WHEN s.app_roll < 85 THEN 4
       WHEN s.app_roll < 90 THEN 5 WHEN s.app_roll < 95 THEN 6 WHEN s.app_roll < 98 THEN 7 ELSE 8 END AS app_class_id,
  CASE WHEN s.device_roll <= 60 THEN 1 WHEN s.device_roll <= 85 THEN 2 WHEN s.device_roll <= 93 THEN 3 WHEN s.device_roll <= 97 THEN 4 ELSE 5 END AS device_id,
  ABS(CHECKSUM(NEWID()) % 1000) AS roll1,
  ABS(CHECKSUM(NEWID()) % 1000) AS roll2,
  ABS(CHECKSUM(NEWID()) % 1000) AS roll3
 INTO #p
 FROM #s s JOIN bench.n p ON p.n <= s.pairs;

 SELECT ROW_NUMBER() OVER (ORDER BY p.day_no, p.user_id, x.created_utc, t.type_id) AS id,
  p.session_id, p.user_id, p.request_id, t.type_id, p.app_class_id, p.device_id, x.created_utc,
  p.latency_ms, p.roll1, p.roll2, p.roll3
 INTO #i
 FROM #p p
 CROSS APPLY (VALUES (1), (2)) t(type_id)
 CROSS APPLY (SELECT CASE t.type_id WHEN 1 THEN p.prompt_utc ELSE DATEADD(MILLISECOND, p.latency_ms, p.prompt_utc) END AS created_utc) x;

 SET IDENTITY_INSERT dbo.copilot_interactions ON;
 INSERT dbo.copilot_interactions WITH (TABLOCK) (id, graph_interaction_id, session_id, user_id, request_id, interaction_type_id,
  app_class_id, conversation_type_id, locale_id, device_id, created_utc, body_char_count, body_word_count, attachment_count,
  link_count, mention_count, context_count, response_latency_ms, sentiment_score, language_id)
 SELECT i.id, CONVERT(nvarchar(200), CAST(1700000000000 + i.id AS bigint)), i.session_id, i.user_id, i.request_id, i.type_id,
  i.app_class_id, CASE WHEN i.app_class_id = 1 THEN 2 ELSE 1 END,
  CASE WHEN i.user_id % 20 < 14 THEN 1 WHEN i.user_id % 20 < 16 THEN 2 WHEN i.user_id % 20 = 16 THEN 3 WHEN i.user_id % 20 = 17 THEN 4 ELSE 5 END,
  i.device_id, i.created_utc, bp.char_count, bp.word_count,
  CASE WHEN i.type_id = 1 AND i.roll1 < 100 THEN 1 + i.roll1 % 3 ELSE 0 END,
  CASE WHEN i.type_id = 2 AND i.roll2 < 300 THEN 1 + i.roll2 % 5 WHEN i.type_id = 1 AND i.roll2 < 50 THEN 1 ELSE 0 END,
  CASE WHEN i.type_id = 1 AND i.roll3 < 50 THEN 1 + i.roll3 % 2 ELSE 0 END,
  CASE WHEN i.roll3 >= 800 THEN 1 + i.roll3 % 3 ELSE 0 END,
  CASE WHEN i.type_id = 2 THEN i.latency_ms END,
  CASE WHEN i.type_id = 1 AND i.roll1 < 700 THEN (i.roll2 % 1000) / 1000.0 END,
  CASE WHEN i.type_id = 1 AND i.roll1 < 700 THEN CASE WHEN i.roll3 < 850 THEN 1 ELSE 2 + i.roll3 % 9 END END
 FROM #i i
 JOIN bench.body_pool bp ON bp.kind = i.type_id AND bp.slot = i.id % @slots
 ORDER BY i.id;
 SET IDENTITY_INSERT dbo.copilot_interactions OFF;

 -- copilot_chats: one row per prompt, clustered on a random GUID as in production.
 INSERT dbo.copilot_chats WITH (TABLOCK) (event_id, app_host, agent_id, copilot_credit_estimate_total, copilot_credit_estimate_json,
  thread_id, client_region, copilot_log_version, user_id, time_stamp, conversation_id)
 SELECT x.event_id, CASE p.app_class_id WHEN 1 THEN N'Bizchat' WHEN 2 THEN N'Teams' WHEN 3 THEN N'Word' WHEN 4 THEN N'Outlook'
   WHEN 5 THEN N'Excel' WHEN 6 THEN N'PowerPoint' WHEN 7 THEN N'Loop' ELSE N'OneNote' END,
  s.agent_id, CASE WHEN s.agent_id IS NOT NULL THEN 1 + p.roll1 % 10 END, NULL,
  s.session_ref, N'EMEA', N'1.0.0.0', p.user_id, p.prompt_utc, NULL
 FROM #p p
 JOIN #s s ON s.id = p.session_id
 CROSS APPLY (SELECT NEWID() AS event_id) x
 ORDER BY x.event_id;

 DROP TABLE #i;
 DROP TABLE #p;
 DROP TABLE #s;
 DROP TABLE #ud;

 -- Production indexes (AddCopilotInteractionHistory, IndexCopilotInteractionsDedupWindow,
 -- DenormaliseCopilotChatUserAndTime and the copilot_chats agent index).
 CREATE UNIQUE INDEX [IX_name] ON dbo.copilot_interaction_app_classes (name);
 CREATE UNIQUE INDEX [IX_name] ON dbo.copilot_interaction_conversation_types (name);
 CREATE UNIQUE INDEX [IX_name] ON dbo.copilot_interaction_devices (name);
 CREATE UNIQUE INDEX [IX_name] ON dbo.copilot_interaction_types (name);
 CREATE UNIQUE INDEX [IX_name] ON dbo.copilot_interaction_locales (name);
 CREATE UNIQUE INDEX [IX_interaction_id_keyword_id] ON dbo.copilot_interaction_keywords (interaction_id, keyword_id);
 CREATE UNIQUE INDEX [IX_session_id_graph_interaction_id] ON dbo.copilot_interactions (session_id, graph_interaction_id);
 CREATE INDEX [IX_user_id_created_utc] ON dbo.copilot_interactions (user_id, created_utc);
 CREATE INDEX [IX_request_id] ON dbo.copilot_interactions (request_id);
 CREATE INDEX [IX_interaction_type_id] ON dbo.copilot_interactions (interaction_type_id);
 CREATE INDEX [IX_app_class_id] ON dbo.copilot_interactions (app_class_id);
 CREATE INDEX [IX_conversation_type_id] ON dbo.copilot_interactions (conversation_type_id);
 CREATE INDEX [IX_locale_id] ON dbo.copilot_interactions (locale_id);
 CREATE INDEX [IX_device_id] ON dbo.copilot_interactions (device_id);
 CREATE INDEX [IX_created_utc] ON dbo.copilot_interactions (created_utc);
 CREATE INDEX [IX_language_id] ON dbo.copilot_interactions (language_id);
 CREATE INDEX [IX_copilot_interactions_dedup_window] ON dbo.copilot_interactions (session_id, created_utc) INCLUDE (graph_interaction_id);
 CREATE UNIQUE INDEX [IX_user_id_session_ref] ON dbo.copilot_interaction_sessions (user_id, session_ref);
 CREATE INDEX [IX_session_ref] ON dbo.copilot_interaction_sessions (session_ref);
 CREATE UNIQUE INDEX [IX_user_id] ON dbo.copilot_interaction_user_watermarks (user_id);
 CREATE INDEX [IX_agent_id] ON dbo.copilot_chats (agent_id);
 CREATE INDEX [IX_copilot_chats_time_stamp_user_id] ON dbo.copilot_chats (time_stamp, user_id) INCLUDE (app_host, agent_id);

 ALTER TABLE dbo.copilot_interaction_keywords ADD CONSTRAINT [FK_dbo.copilot_interaction_keywords_dbo.copilot_interactions_interaction_id]
  FOREIGN KEY (interaction_id) REFERENCES dbo.copilot_interactions (id) ON DELETE CASCADE;
 ALTER TABLE dbo.copilot_interaction_keywords ADD CONSTRAINT [FK_dbo.copilot_interaction_keywords_dbo.keywords_keyword_id]
  FOREIGN KEY (keyword_id) REFERENCES dbo.keywords (id) ON DELETE CASCADE;
 ALTER TABLE dbo.copilot_prompt_classifications ADD CONSTRAINT [FK_dbo.copilot_prompt_classifications_dbo.copilot_interactions_interaction_id]
  FOREIGN KEY (interaction_id) REFERENCES dbo.copilot_interactions (id) ON DELETE CASCADE;
 ALTER TABLE dbo.copilot_interactions ADD CONSTRAINT [FK_dbo.copilot_interactions_dbo.copilot_interaction_app_classes_app_class_id]
  FOREIGN KEY (app_class_id) REFERENCES dbo.copilot_interaction_app_classes (id);
 ALTER TABLE dbo.copilot_interactions ADD CONSTRAINT [FK_dbo.copilot_interactions_dbo.copilot_interaction_conversation_types_conversation_type_id]
  FOREIGN KEY (conversation_type_id) REFERENCES dbo.copilot_interaction_conversation_types (id);
 ALTER TABLE dbo.copilot_interactions ADD CONSTRAINT [FK_dbo.copilot_interactions_dbo.copilot_interaction_devices_device_id]
  FOREIGN KEY (device_id) REFERENCES dbo.copilot_interaction_devices (id);
 ALTER TABLE dbo.copilot_interactions ADD CONSTRAINT [FK_dbo.copilot_interactions_dbo.copilot_interaction_types_interaction_type_id]
  FOREIGN KEY (interaction_type_id) REFERENCES dbo.copilot_interaction_types (id);
 ALTER TABLE dbo.copilot_interactions ADD CONSTRAINT [FK_dbo.copilot_interactions_dbo.languages_language_id]
  FOREIGN KEY (language_id) REFERENCES dbo.languages (id);
 ALTER TABLE dbo.copilot_interactions ADD CONSTRAINT [FK_dbo.copilot_interactions_dbo.copilot_interaction_locales_locale_id]
  FOREIGN KEY (locale_id) REFERENCES dbo.copilot_interaction_locales (id);
 ALTER TABLE dbo.copilot_interactions ADD CONSTRAINT [FK_dbo.copilot_interactions_dbo.copilot_interaction_sessions_session_id]
  FOREIGN KEY (session_id) REFERENCES dbo.copilot_interaction_sessions (id) ON DELETE CASCADE;
 ALTER TABLE dbo.copilot_interactions ADD CONSTRAINT [FK_dbo.copilot_interactions_dbo.users_user_id]
  FOREIGN KEY (user_id) REFERENCES dbo.users (id);
 ALTER TABLE dbo.copilot_interaction_sessions ADD CONSTRAINT [FK_dbo.copilot_interaction_sessions_dbo.users_user_id]
  FOREIGN KEY (user_id) REFERENCES dbo.users (id) ON DELETE CASCADE;
 ALTER TABLE dbo.copilot_interaction_user_watermarks ADD CONSTRAINT [FK_dbo.copilot_interaction_user_watermarks_dbo.users_user_id]
  FOREIGN KEY (user_id) REFERENCES dbo.users (id) ON DELETE CASCADE;
 ALTER TABLE dbo.copilot_chats ADD CONSTRAINT [FK_dbo.copilot_chats_dbo.copilot_agents_agent_id]
  FOREIGN KEY (agent_id) REFERENCES dbo.copilot_agents (id);

 INSERT dbo.copilot_interaction_user_watermarks (user_id, last_interaction_utc, last_run_utc, consecutive_empty_or_failed)
 SELECT id, DATEADD(DAY, -1, CAST(SYSUTCDATETIME() AS datetime)), SYSUTCDATETIME(), 0 FROM dbo.users;
 INSERT dbo.copilot_interaction_import_log (run_started_utc, run_finished_utc, users_in_scope, users_scanned, users_skipped,
  users_failed, interactions_read, interactions_saved, cognitive_docs_scored)
 VALUES (DATEADD(HOUR, -2, SYSUTCDATETIME()), DATEADD(HOUR, -1, SYSUTCDATETIME()), @users, @users, 0, 0, 0, 0, 0);
END;
GO

/* ----------------------------------------------------------------------------------------------------
   Content for the interactions inside the retention period, as if capture had been on that long.
   Users with user_id % @skip_modulus = @skip_modulus / 2 (25, 75, ...) get none (the "no content" comparison group;
   the power users, user_id % 100 = 0, keep theirs).
   ---------------------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE bench.fill_content
 @retention_days int = 30,
 @skip_modulus int = 50,
 @summary_failure_permille int = 30
AS
BEGIN
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 DECLARE @slots int = (SELECT COUNT(*) FROM bench.body_pool WHERE kind = 1);
 DECLARE @cutoff datetime = DATEADD(DAY, -@retention_days, SYSUTCDATETIME());
 EXEC conversation_content.record_capture_state @full_capture_enabled = 1, @summaries_enabled = 1,
  @retention_days = @retention_days, @summary_model_deployment = N'contoso-summary', @audit_retention_days = 365;
 -- Switching capture on starts an epoch at "now", and the capture procedures store nothing older; the fixture
 -- back-dates it so the simulated importer can store the back-dated synthetic history too.
 UPDATE conversation_content.capture_state
 SET full_capture_since_utc = DATEADD(DAY, -3650, SYSUTCDATETIME()), summaries_since_utc = DATEADD(DAY, -3650, SYSUTCDATETIME())
 WHERE singleton = 1;

 INSERT conversation_content.interaction_bodies WITH (TABLOCK)
  (interaction_id, created_utc, kind, content_format, char_count, body, captured_utc)
 SELECT i.id, i.created_utc, CAST(i.interaction_type_id AS tinyint), bp.content_format, bp.char_count, bp.body,
  DATEADD(MINUTE, 20, CAST(i.created_utc AS datetime2(0)))
 FROM dbo.copilot_interactions i
 JOIN bench.body_pool bp ON bp.kind = i.interaction_type_id AND bp.slot = i.id % @slots
 WHERE i.created_utc >= @cutoff AND i.interaction_type_id IN (1, 2) AND i.user_id % @skip_modulus <> @skip_modulus / 2
 ORDER BY i.id;

 INSERT conversation_content.response_summaries WITH (TABLOCK)
  (interaction_id, created_utc, outcome, summary, model_deployment, summarised_utc)
 SELECT i.id, i.created_utc,
  CASE WHEN i.id % 1000 < @summary_failure_permille THEN 2 ELSE 1 END,
  CASE WHEN i.id % 1000 < @summary_failure_permille THEN NULL ELSE sp.summary END,
  N'contoso-gpt-mini', DATEADD(MINUTE, 25, CAST(i.created_utc AS datetime2(0)))
 FROM dbo.copilot_interactions i
 JOIN bench.summary_pool sp ON sp.slot = i.id % @slots
 WHERE i.created_utc >= @cutoff AND i.interaction_type_id = 2 AND i.user_id % @skip_modulus <> @skip_modulus / 2
 ORDER BY i.id;
END;
GO

/* ----------------------------------------------------------------------------------------------------
   Undo the migration (benchmark databases only), so M0 can apply it again.
   ---------------------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE bench.drop_content
AS
BEGIN
 SET NOCOUNT ON;
 IF OBJECT_ID(N'bench.simulate_capture', N'P') IS NOT NULL DROP PROCEDURE bench.simulate_capture;
 IF OBJECT_ID(N'bench.expire_content_unordered', N'P') IS NOT NULL DROP PROCEDURE bench.expire_content_unordered;
 IF OBJECT_ID(N'bench.capture_interaction_bodies_keys_first', N'P') IS NOT NULL DROP PROCEDURE bench.capture_interaction_bodies_keys_first;
IF OBJECT_ID(N'bench.capture_interaction_bodies_shipped_copy', N'P') IS NOT NULL DROP PROCEDURE bench.capture_interaction_bodies_shipped_copy;
 DECLARE @sql nvarchar(max) = N'';
 SELECT @sql += N'DROP PROCEDURE conversation_content.' + QUOTENAME(name) + N';' FROM sys.procedures WHERE schema_id = SCHEMA_ID(N'conversation_content');
 SELECT @sql += N'DROP TABLE conversation_content.' + QUOTENAME(name) + N';' FROM sys.tables WHERE schema_id = SCHEMA_ID(N'conversation_content');
 SELECT @sql += N'DROP TYPE conversation_content.' + QUOTENAME(name) + N';' FROM sys.types WHERE schema_id = SCHEMA_ID(N'conversation_content') AND is_user_defined = 1;
 EXEC (@sql);
 IF SCHEMA_ID(N'conversation_content') IS NOT NULL DROP SCHEMA conversation_content;
 IF DATABASE_PRINCIPAL_ID(N'conversation_content_reader') IS NOT NULL DROP ROLE conversation_content_reader;
 IF DATABASE_PRINCIPAL_ID(N'conversation_content_auditor') IS NOT NULL DROP ROLE conversation_content_auditor;
 IF DATABASE_PRINCIPAL_ID(N'conversation_content_service') IS NOT NULL DROP ROLE conversation_content_service;
 IF DATABASE_PRINCIPAL_ID(N'conversation_content_owner') IS NOT NULL DROP USER conversation_content_owner;
 DELETE dbo.__MigrationHistory WHERE MigrationId = N'202612041500001_AddCopilotConversationContent';
END;
GO
