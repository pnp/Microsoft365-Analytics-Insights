/* ====================================================================================================
   Conversation content benchmark (M27): helpers that need the migration's objects.

   Run by Invoke-ConversationContentBenchmark.ps1 once the database has the current schema (64-bit
   interaction ids), because bench.simulate_capture declares variables of the content table types, and a
   type cannot be dropped while a procedure uses it (bench.drop_content drops this procedure first).

     bench.simulate_capture               one importer chunk: new interactions, then the capture of their
                                          bodies and summaries through the real procedures and TVPs.
     bench.capture_interaction_bodies_keys_first  TEST-ONLY candidate (design review F14): the capture
                                          without the eager spool of bodies, with a seek-only de-dup.
     bench.expire_content_unordered       TEST-ONLY comparison point: the previous, unordered expiry
                                          statement shape, with the shipped one-batch-per-call contract
                                          (design review F12).

   Benchmark databases only. Synthetic Contoso data only.
   ==================================================================================================== */
SET NOCOUNT ON;
GO

/* ----------------------------------------------------------------------------------------------------
   One importer chunk: @pairs new prompt/response pairs for "now" (EF6 saves them row by row; the
   fixture saves them set-based, which is the cheaper side, so the capture share is overstated), then
   the capture of their bodies and summaries through the real procedures and table-valued parameters.
   Returns the timings so a concurrent writer can log them.
   ---------------------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE bench.simulate_capture
 @pairs int = 500,
 @capture bit = 1,
 @tvp_rows int = 1000,
 @insert_ms int = NULL OUTPUT,
 @capture_ms int = NULL OUTPUT,
 @captured int = NULL OUTPUT
AS
BEGIN
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 DECLARE @slots int = (SELECT COUNT(*) FROM bench.body_pool WHERE kind = 1);
 DECLARE @t0 datetime2(7) = SYSUTCDATETIME();
 DECLARE @now datetime = DATEADD(MINUTE, -5, CAST(SYSUTCDATETIME() AS datetime));
 DECLARE @user int = 1 + ABS(CHECKSUM(NEWID()) % (SELECT MAX(id) FROM dbo.users));
 DECLARE @ref nvarchar(450) = LOWER(CONVERT(nvarchar(36), NEWID()));
 DECLARE @new TABLE (id bigint PRIMARY KEY, interaction_type_id int, created_utc datetime);
 DECLARE @session int;

 BEGIN TRANSACTION;
 INSERT dbo.copilot_interaction_sessions (session_ref, user_id) VALUES (@ref, @user);
 SET @session = SCOPE_IDENTITY();
 INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, app_class_id,
  conversation_type_id, locale_id, device_id, created_utc, body_char_count, body_word_count, attachment_count, link_count,
  mention_count, context_count, response_latency_ms, sentiment_score, language_id)
 OUTPUT inserted.id, inserted.interaction_type_id, inserted.created_utc INTO @new (id, interaction_type_id, created_utc)
 SELECT CONVERT(nvarchar(200), NEWID()), @session, @user, CONVERT(nvarchar(200), p.n), t.type_id, 1, 2, 1, 1,
  DATEADD(MILLISECOND, p.n * 10 + t.type_id, @now), 400, 70, 0, 0, 0, 0, CASE WHEN t.type_id = 2 THEN 5000 END,
  CASE WHEN t.type_id = 1 THEN 0.5 END, CASE WHEN t.type_id = 1 THEN 1 END
 FROM bench.n p CROSS JOIN (VALUES (1), (2)) t(type_id)
 WHERE p.n <= @pairs;
 COMMIT;
 SET @insert_ms = DATEDIFF(MILLISECOND, @t0, SYSUTCDATETIME());
 SET @captured = 0;
 SET @capture_ms = 0;
 IF @capture = 0 RETURN;

 SET @t0 = SYSUTCDATETIME();
 DECLARE @b conversation_content.interaction_body_list;
 DECLARE @s conversation_content.response_summary_list;
 DECLARE @from bigint = (SELECT MIN(id) FROM @new), @to bigint, @c int;
 WHILE @from IS NOT NULL
 BEGIN
  DELETE @b;
  INSERT @b (interaction_id, graph_created_utc, content_format, char_count, body)
  SELECT TOP (@tvp_rows) n.id, n.created_utc, bp.content_format, bp.char_count, bp.body
  FROM @new n JOIN bench.body_pool bp ON bp.kind = n.interaction_type_id AND bp.slot = n.id % @slots
  WHERE n.id >= @from ORDER BY n.id;
  SET @to = (SELECT MAX(interaction_id) FROM @b);
  EXEC conversation_content.capture_interaction_bodies @bodies = @b, @captured = @c OUTPUT;
  SET @captured += @c;
  SET @from = (SELECT MIN(id) FROM @new WHERE id > @to);
 END;
 -- Summaries in batches of 500, as the importer sends them.
 SET @from = (SELECT MIN(id) FROM @new WHERE interaction_type_id = 2);
 WHILE @from IS NOT NULL
 BEGIN
  DELETE @s;
  INSERT @s (interaction_id, graph_created_utc, outcome, summary, model_deployment)
  SELECT TOP (500) n.id, n.created_utc, 1, sp.summary, N'contoso-gpt-mini'
  FROM @new n JOIN bench.summary_pool sp ON sp.slot = n.id % @slots
  WHERE n.id >= @from AND n.interaction_type_id = 2 ORDER BY n.id;
  SET @to = (SELECT MAX(interaction_id) FROM @s);
  EXEC conversation_content.capture_response_summaries @summaries = @s, @captured = @c OUTPUT;
  SET @captured += @c;
  SET @from = (SELECT MIN(id) FROM @new WHERE id > @to AND interaction_type_id = 2);
 END;
 SET @capture_ms = DATEDIFF(MILLISECOND, @t0, SYSUTCDATETIME());
END;
GO

/* ----------------------------------------------------------------------------------------------------
   TEST-ONLY comparison point (design review F12): the PREVIOUS expiry statement shape, an unordered
   DELETE TOP (@batch_size) ... WHERE created_utc < @cutoff, with the shipped contract (one batch per
   table per call, refuses an ambient transaction). The shipped procedure deletes oldest first through
   the created_utc index instead.
   ---------------------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE bench.expire_content_unordered
 @retention_days int,
 @batch_size int = 2000,
 @bodies_deleted int = NULL OUTPUT,
 @summaries_deleted int = NULL OUTPUT,
 @gaps_deleted int = NULL OUTPUT,
 @more_remaining bit = NULL OUTPUT
AS
BEGIN
 SET NOCOUNT ON;
 SELECT @bodies_deleted = 0, @summaries_deleted = 0, @gaps_deleted = 0, @more_remaining = 0;
 IF @@TRANCOUNT > 0
 BEGIN
  RAISERROR(N'expire_content_unordered: call this outside a transaction.', 16, 1);
  RETURN 51122;
 END;
 SET XACT_ABORT ON;
 IF @retention_days IS NULL OR @retention_days NOT BETWEEN 0 AND 3650 OR @batch_size IS NULL OR @batch_size NOT BETWEEN 1 AND 5000
  THROW 51123, N'expire_content_unordered: bad arguments.', 1;
 DECLARE @cutoff datetime = CASE WHEN @retention_days = 0 THEN CONVERT(datetime, '99991231', 112)
                                 ELSE DATEADD(DAY, -@retention_days, SYSUTCDATETIME()) END;
 DELETE TOP (@batch_size) FROM conversation_content.interaction_bodies WHERE created_utc < @cutoff OPTION (RECOMPILE);
 SET @bodies_deleted = @@ROWCOUNT;
 DELETE TOP (@batch_size) FROM conversation_content.response_summaries WHERE created_utc < @cutoff OPTION (RECOMPILE);
 SET @summaries_deleted = @@ROWCOUNT;
 DELETE TOP (@batch_size) FROM conversation_content.capture_gaps WHERE newest_created_utc < @cutoff OPTION (RECOMPILE);
 SET @gaps_deleted = @@ROWCOUNT;
 IF EXISTS (SELECT 1 FROM conversation_content.interaction_bodies WHERE created_utc < @cutoff)
    OR EXISTS (SELECT 1 FROM conversation_content.response_summaries WHERE created_utc < @cutoff)
    OR EXISTS (SELECT 1 FROM conversation_content.capture_gaps WHERE newest_created_utc < @cutoff)
  SET @more_remaining = 1;
 UPDATE conversation_content.capture_state SET last_expiry_utc = SYSUTCDATETIME() WHERE singleton = 1;
END;
GO

/* ----------------------------------------------------------------------------------------------------
   TEST-ONLY candidate (design review F14): capture_interaction_bodies with the same contract, gates and
   filters, but in two statements. The shipped single INSERT reads its own target in the NOT EXISTS
   de-duplication, so the plan adds an eager spool (Halloween protection) that copies every body,
   varbinary(max) included, into tempdb before the insert. Here the narrow keys that pass the filters go
   into a table variable first (FORCESEEK keeps the per-key PK seek whatever the TVP's size, where a plan
   compiled for a large TVP otherwise hash-joins against a full scan of the created_utc index), then the
   bodies are inserted from the TVP joined to those keys, which does not read the target.
   ---------------------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE bench.capture_interaction_bodies_keys_first
 @bodies conversation_content.interaction_body_list READONLY,
 @captured int = NULL OUTPUT
AS
BEGIN
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 SET @captured = 0;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51101, N'capture_interaction_bodies_keys_first: only the analytics service identity can store conversation content.', 1;
 DECLARE @since datetime2(7), @retention_days int, @capture_version bigint;
 DECLARE @keys TABLE (interaction_id bigint NOT NULL PRIMARY KEY, created_utc datetime NOT NULL, kind tinyint NOT NULL);
 BEGIN TRANSACTION;
 SELECT @since = full_capture_since_utc, @retention_days = retention_days, @capture_version = ISNULL(capture_version, 0) + 1
 FROM conversation_content.capture_state WITH (UPDLOCK)
 WHERE singleton = 1 AND full_capture_enabled = 1;
 IF @since IS NULL
 BEGIN
  ROLLBACK;
  THROW 51102, N'capture_interaction_bodies_keys_first: full capture is not switched on.', 1;
 END;
 DECLARE @from datetime2(7) = DATEADD(DAY, -@retention_days, SYSUTCDATETIME());
 IF @from < @since SET @from = @since;
 INSERT @keys (interaction_id, created_utc, kind)
 SELECT b.interaction_id, i.created_utc, CASE t.name WHEN N'userPrompt' THEN 1 ELSE 2 END
 FROM @bodies b
 JOIN dbo.copilot_interactions i ON i.id = b.interaction_id
 JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id
 WHERE t.name IN (N'userPrompt', N'aiResponse')
  AND b.graph_created_utc >= @from
  AND NOT EXISTS (SELECT 1 FROM conversation_content.interaction_bodies x WITH (FORCESEEK) WHERE x.interaction_id = b.interaction_id);
 INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body, capture_version)
 SELECT k.interaction_id, k.created_utc, k.kind, b.content_format, b.char_count, b.body, @capture_version
 FROM @keys k
 JOIN @bodies b ON b.interaction_id = k.interaction_id;
 SET @captured = @@ROWCOUNT;
 IF @captured > 0 UPDATE conversation_content.capture_state SET capture_version = @capture_version WHERE singleton = 1;
 COMMIT;
END;
GO
