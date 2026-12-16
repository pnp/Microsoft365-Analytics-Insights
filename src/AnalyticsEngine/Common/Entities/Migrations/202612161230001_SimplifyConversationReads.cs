namespace Common.Entities.Migrations
{
    using System.Data.Entity.Migrations;

    /// <summary>
    /// Stops new conversation-access audit writes, removes the search-window cap and adds an app filter.
    /// </summary>
    /// <remarks>
    /// Procedure-only behavioural change: no table, column, index or EF model change, no backfill or content deletion.
    /// Existing access-audit history remains readable and expires under its existing policy. Legacy procedure parameters
    /// remain accepted but are ignored, and audit_id is always NULL. Reader/service database roles, committed-state reads,
    /// content retention, keyset cursors and page/scan/text budgets are preserved. App filtering is applied to bounded
    /// chunks before text decompression, including when a page finds no matching app. CONTROL is required for the upgrade;
    /// existing grants survive CREATE OR ALTER. The upgrade takes seconds, independent of the number of retained messages.
    /// This is not a performance-motivated schema change and creates no index to benchmark.
    /// </remarks>
    public sealed partial class SimplifyConversationReads : DbMigration
    {
        public const string Up_Security_Sql = @"
SET NOCOUNT ON;
IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
 THROW 51100, N'SimplifyConversationReads: NOT applied - run this upgrade as dbo or a member of db_owner. Nothing has been changed.', 1;
IF OBJECT_ID(N'conversation_content.list_threads', N'P') IS NULL OR OBJECT_ID(N'conversation_content.read_thread', N'P') IS NULL
 THROW 51100, N'SimplifyConversationReads: NOT applied - apply AddConversationThreads first. Nothing has been changed.', 1;
";

        public const string ReadConversations_Sql = @"
CREATE OR ALTER PROCEDURE conversation_content.read_conversations
 @reason_code tinyint = NULL,
 @from_utc datetime,
 @to_utc datetime,
 @case_reference nvarchar(200) = NULL,
 @user_id int = NULL,
 @kinds tinyint = 7,
 @max_rows int = 200,
 @after_created_utc datetime = NULL,
 @after_interaction_id int = NULL,
 @portal_user_upn nvarchar(256) = NULL,
 @portal_user_object_id uniqueidentifier = NULL,
 @audit_id bigint = NULL OUTPUT,
 @more_available bit = NULL OUTPUT,
 @retained_from_utc datetime2(7) = NULL OUTPUT,
 @resume_after_created_utc datetime = NULL OUTPUT,
 @resume_after_interaction_id int = NULL OUTPUT
AS
BEGIN
 -- The only way to read conversation content. Pages over messages that hold content of a requested kind, in
 -- (created_utc, interaction_id) order, so a page can end between a prompt and its response: while @more_available
 -- is 1, pass @resume_after_created_utc and @resume_after_interaction_id as @after_created_utc and
 -- @after_interaction_id for the next page. They are the last key the page kept, which is the last row returned
 -- unless expiry or a purge deleted that row's content while the page was read: a page can even come back empty
 -- with more to read. Content older than the retention period recorded in capture_state is never returned, even
 -- before expiry has deleted it.
 -- @kinds adds up what to return: 1 prompts, 2 responses, 4 response summaries.
 -- @user_id: one person's messages; leave it NULL for everyone's in the date range. There is no agent filter in this
 -- release: thread-level attribution was imprecise and its cost was not bounded by the page (see issue #966).
 -- @retained_from_utc returns the content floor in force once the rows were read, the later of the retention cutoff
 -- and content_lost_before_utc: classify an empty or short page against it, never against an earlier status read.
 -- Legacy reason, case, viewer and audit parameters are accepted but never recorded.
 SET NOCOUNT ON;
 SET @audit_id = NULL;
 SET @more_available = 0;
 SET @retained_from_utc = NULL;
 SET @resume_after_created_utc = NULL;
 SET @resume_after_interaction_id = NULL;
 IF @@TRANCOUNT > 0
 BEGIN
  -- RAISERROR rather than THROW, before XACT_ABORT: the caller is refused but its transaction is left as it was.
  RAISERROR(N'read_conversations [51110]: call this outside a transaction so retention reads use committed state. Nothing was read, and your transaction is unchanged.', 16, 1);
  RETURN 51110;
 END;
 SET XACT_ABORT ON;
 SET IMPLICIT_TRANSACTIONS OFF;
 -- Only committed data, whatever the caller's isolation level: under READ UNCOMMITTED, the retention period and the
 -- content read here could be another session's change that has not committed and may yet be rolled back. SQL Server
 -- puts the caller's isolation level back when this procedure returns.
 SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
 IF ISNULL(IS_MEMBER(N'conversation_content_reader'), 0) <> 1
    AND ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1
    AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1 AND DATABASE_PRINCIPAL_ID() <> 1
  THROW 51111, N'Conversation content requires the conversation_content_reader or conversation_content_service database role.', 1;
 IF @from_utc IS NULL OR @to_utc IS NULL OR @to_utc <= @from_utc
  THROW 51114, N'read_conversations: give a date range, with @from_utc before @to_utc.', 1;
 IF @kinds IS NULL OR @kinds NOT BETWEEN 1 AND 7
  THROW 51115, N'read_conversations: @kinds adds up what to return: 1 prompts, 2 responses, 4 response summaries.', 1;
 IF @max_rows IS NULL OR @max_rows NOT BETWEEN 1 AND 1000
  THROW 51116, N'read_conversations: @max_rows must be between 1 and 1000.', 1;
 IF (@after_created_utc IS NULL AND @after_interaction_id IS NOT NULL)
    OR (@after_created_utc IS NOT NULL AND @after_interaction_id IS NULL)
  THROW 51117, N'read_conversations: for the next page, pass both @after_created_utc and @after_interaction_id: the @resume_after_created_utc and @resume_after_interaction_id the previous page returned.', 1;


 -- The retention period applies to reads too, so lowering it or a stalled expiry hides old content at once.
 DECLARE @now datetime2(3) = SYSUTCDATETIME(), @retention_days int;
 SELECT @retention_days = retention_days FROM conversation_content.capture_state WHERE singleton = 1;
 DECLARE @retained_from datetime = CASE WHEN @retention_days IS NULL THEN @now ELSE DATEADD(DAY, -@retention_days, @now) END;
 DECLARE @from datetime = CASE WHEN @from_utc > @retained_from THEN @from_utc ELSE @retained_from END;

 DECLARE @page TABLE (interaction_id int NOT NULL PRIMARY KEY, created_utc datetime NOT NULL);

 -- Narrow keys first: at most one row more than a page, so we know whether there is another.
 IF @user_id IS NOT NULL
  INSERT @page (interaction_id, created_utc)
  SELECT TOP (@max_rows + 1) i.id, i.created_utc
  FROM dbo.copilot_interactions i
  WHERE i.user_id = @user_id AND i.created_utc >= @from AND i.created_utc < @to_utc
   AND (@after_created_utc IS NULL OR i.created_utc > @after_created_utc
        OR (i.created_utc = @after_created_utc AND i.id > @after_interaction_id))
   AND (EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = i.id
                AND ((b.kind = 1 AND (@kinds & 1) = 1) OR (b.kind = 2 AND (@kinds & 2) = 2)))
        OR ((@kinds & 4) = 4 AND EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = i.id)))
  ORDER BY i.created_utc, i.id
  OPTION (RECOMPILE);
 ELSE
  INSERT @page (interaction_id, created_utc)
  SELECT TOP (@max_rows + 1) k.interaction_id, k.created_utc
  FROM (
   SELECT b.interaction_id, b.created_utc
   FROM conversation_content.interaction_bodies b
   WHERE ((b.kind = 1 AND (@kinds & 1) = 1) OR (b.kind = 2 AND (@kinds & 2) = 2))
    AND b.created_utc >= @from AND b.created_utc < @to_utc
    AND (@after_created_utc IS NULL OR b.created_utc > @after_created_utc
         OR (b.created_utc = @after_created_utc AND b.interaction_id > @after_interaction_id))
   UNION
   SELECT r.interaction_id, r.created_utc
   FROM conversation_content.response_summaries r
   WHERE (@kinds & 4) = 4
    AND r.created_utc >= @from AND r.created_utc < @to_utc
    AND (@after_created_utc IS NULL OR r.created_utc > @after_created_utc
         OR (r.created_utc = @after_created_utc AND r.interaction_id > @after_interaction_id))
  ) k
  ORDER BY k.created_utc, k.interaction_id
  OPTION (RECOMPILE);

 -- Keep at most @max_rows, and stop early once the page holds about 16 MB of text; the first message is always
 -- returned whole, however long.
 DECLARE @keep int;
 SELECT @keep = MAX(s.n)
 FROM (
  SELECT ROW_NUMBER() OVER (ORDER BY p.created_utc, p.interaction_id) AS n,
   SUM(CAST(ISNULL(b.char_count, 0) AS bigint)) OVER (ORDER BY p.created_utc, p.interaction_id ROWS UNBOUNDED PRECEDING) AS running
  FROM @page p
  LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = p.interaction_id
   AND ((b.kind = 1 AND (@kinds & 1) = 1) OR (b.kind = 2 AND (@kinds & 2) = 2))
 ) s
 WHERE s.n <= @max_rows AND (s.n = 1 OR s.running <= 8000000);
 IF (SELECT COUNT(*) FROM @page) > ISNULL(@keep, 0)
 BEGIN
  SET @more_available = 1;
  WITH ranked AS (SELECT ROW_NUMBER() OVER (ORDER BY created_utc, interaction_id) AS n FROM @page)
  DELETE FROM ranked WHERE n > ISNULL(@keep, 0);
 END;

 -- The next page resumes after the last key this page kept, even when the content behind it is gone by the time the
 -- rows are read below: a page that expiry or a purge emptied still moves the cursor on. NULL when nothing was kept.
 SELECT TOP (1) @resume_after_created_utc = created_utc, @resume_after_interaction_id = interaction_id
 FROM @page
 ORDER BY created_utc DESC, interaction_id DESC;

 DECLARE @result TABLE (
  interaction_id int NOT NULL PRIMARY KEY,
  created_utc datetime NOT NULL,
  user_id int NOT NULL,
  session_id int NOT NULL,
  session_ref nvarchar(450) NOT NULL,
  request_id nvarchar(200) NULL,
  interaction_kind tinyint NOT NULL,
  body_format tinyint NULL,
  body_char_count int NULL,
  body_text nvarchar(max) NULL,
  summary_outcome tinyint NULL,
  summary_text nvarchar(1000) NULL);
 INSERT @result (interaction_id, created_utc, user_id, session_id, session_ref, request_id, interaction_kind,
  body_format, body_char_count, body_text, summary_outcome, summary_text)
 SELECT p.interaction_id, i.created_utc, i.user_id, i.session_id, s.session_ref, i.request_id,
  CAST(CASE t.name WHEN N'userPrompt' THEN 1 ELSE 2 END AS tinyint),
  b.content_format, b.char_count, CAST(DECOMPRESS(b.body) AS nvarchar(max)),
  r.outcome, r.summary
 FROM @page p
 JOIN dbo.copilot_interactions i ON i.id = p.interaction_id
 JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id
 JOIN dbo.copilot_interaction_sessions s ON s.id = i.session_id
 LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = p.interaction_id
  AND ((b.kind = 1 AND (@kinds & 1) = 1) OR (b.kind = 2 AND (@kinds & 2) = 2))
 LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = p.interaction_id AND (@kinds & 4) = 4
 -- Only messages that still hold content of a requested kind: expiry can delete it after the keys were chosen.
 WHERE b.interaction_id IS NOT NULL OR r.interaction_id IS NOT NULL
 OPTION (RECOMPILE);


 -- The content floor in force once the rows were read. This procedure runs outside any transaction (51110), and
 -- expire_content commits its raise of content_lost_before_utc before it deletes anything, so the floor read here,
 -- after the rows were materialized, has seen every deletion that could have removed one of them, under locking
 -- READ COMMITTED and RCSI alike. It is the later of the floor this read applied, the retention cutoff now and
 -- content_lost_before_utc, in datetime2(7). The floor applied is a datetime, which converts to datetime2 up to a
 -- third of a millisecond early below compatibility level 130, so it is rounded up by that much: the floor reported
 -- is never earlier than the real one.
 DECLARE @retention_after int, @lost_before datetime2(7);
 SELECT @retention_after = retention_days, @lost_before = content_lost_before_utc
 FROM conversation_content.capture_state WHERE singleton = 1;
 SET @retained_from_utc = DATEADD(MICROSECOND, 334, CAST(@retained_from AS datetime2(7)));
 DECLARE @cutoff_after datetime2(7) = CASE WHEN @retention_after IS NULL THEN SYSUTCDATETIME()
                                           ELSE DATEADD(DAY, -@retention_after, SYSUTCDATETIME()) END;
 IF @cutoff_after > @retained_from_utc SET @retained_from_utc = @cutoff_after;
 IF @lost_before > @retained_from_utc SET @retained_from_utc = @lost_before;

 SELECT interaction_id, created_utc, user_id, session_id, session_ref, request_id, interaction_kind,
  body_format, body_char_count, body_text, summary_outcome, summary_text
 FROM @result
 ORDER BY created_utc, interaction_id;
END;
";

        public const string ListThreads_Sql = @"
CREATE OR ALTER PROCEDURE conversation_content.list_threads
 @reason_code tinyint = NULL,
 @from_utc datetime,
 @to_utc datetime,
 @case_reference nvarchar(200) = NULL,
 @user_id int = NULL,
 @search nvarchar(200) = NULL,
 @max_threads int = 50,
 @max_scanned int = 20000,
 @after_created_utc datetime = NULL,
 @after_interaction_id int = NULL,
 @portal_user_upn nvarchar(256) = NULL,
 @portal_user_object_id uniqueidentifier = NULL,
 @audit_id bigint = NULL OUTPUT,
 @more_available bit = NULL OUTPUT,
 @retained_from_utc datetime2(7) = NULL OUTPUT,
 @resume_after_created_utc datetime = NULL OUTPUT,
 @resume_after_interaction_id int = NULL OUTPUT,
 @scanned int = NULL OUTPUT,
 @app nvarchar(200) = NULL
AS
BEGIN
 -- Lists conversation threads (Copilot sessions) that hold content in the date range, newest first. One row per
 -- thread: when it started, the app it was held in, how many messages it still holds and the message that opens it
 -- (its first retained prompt). Each thread is described whole, from every message it still holds, in or out of the
 -- range. With @search, lists only the threads with a message whose prompt, response or response summary contains
 -- the text, and returns those messages in a second result set, so a match in a later reply still leads to its
 -- thread. Without @search the second result set is empty.
 -- It reads message keys newest first: at most @max_scanned of them, for about five seconds. While @more_available
 -- is 1, pass @resume_after_created_utc and @resume_after_interaction_id as @after_created_utc and
 -- @after_interaction_id for the next page. A page can hold fewer than @max_threads threads, or none, and still have
 -- more to read. @scanned is how many message keys this page read.
 -- Without @search a thread is listed once, at its newest message before @to_utc, so no page lists it twice. With
 -- @search it is listed at its newest matching message, and a later page can list it again for an older match.
 -- Matching ignores case and accents. Content is kept as captured: plain text (format 1), HTML (2), or the JSON
 -- envelope of a message with attachments (3). HTML and JSON are searched as stored, for the text and for the text
 -- as those formats escape it, so a match there can be in markup that no reader sees: certain is 0, and the caller
 -- must check the message against its rendered text. A match in plain text or in a response summary is certain.
 -- Each thread's matches end at its first certain one.
 -- Legacy reason, case, viewer and audit parameters are accepted but never recorded.
 SET NOCOUNT ON;
 SET @audit_id = NULL;
 SET @more_available = 0;
 SET @retained_from_utc = NULL;
 SET @resume_after_created_utc = NULL;
 SET @resume_after_interaction_id = NULL;
 SET @scanned = 0;
 IF @@TRANCOUNT > 0
 BEGIN
  -- RAISERROR rather than THROW, before XACT_ABORT: the caller is refused but its transaction is left as it was.
  RAISERROR(N'list_threads [51110]: call this outside a transaction so retention reads use committed state. Nothing was read, and your transaction is unchanged.', 16, 1);
  RETURN 51110;
 END;
 SET XACT_ABORT ON;
 SET IMPLICIT_TRANSACTIONS OFF;
 -- Only committed data, whatever the caller's isolation level, as in read_conversations.
 SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
 IF ISNULL(IS_MEMBER(N'conversation_content_reader'), 0) <> 1
    AND ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1
    AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1 AND DATABASE_PRINCIPAL_ID() <> 1
  THROW 51111, N'Conversation content requires the conversation_content_reader or conversation_content_service database role.', 1;
 IF @from_utc IS NULL OR @to_utc IS NULL OR @to_utc <= @from_utc
  THROW 51114, N'list_threads: give a date range, with @from_utc before @to_utc.', 1;
 IF @max_threads IS NULL OR @max_threads NOT BETWEEN 1 AND 200 OR @max_scanned IS NULL OR @max_scanned NOT BETWEEN 1 AND 100000
  THROW 51116, N'list_threads: @max_threads must be between 1 and 200, and @max_scanned between 1 and 100000.', 1;
 IF (@after_created_utc IS NULL AND @after_interaction_id IS NOT NULL)
    OR (@after_created_utc IS NOT NULL AND @after_interaction_id IS NULL)
  THROW 51117, N'list_threads: for the next page, pass both @after_created_utc and @after_interaction_id: the @resume_after_created_utc and @resume_after_interaction_id the previous page returned.', 1;
 SET @app = NULLIF(LTRIM(RTRIM(@app)), N'');
 IF DATALENGTH(@app) > 200
  THROW 51121, N'list_threads: @app must be at most 100 characters.', 1;
 DECLARE @filter_app_id int;
 SELECT @filter_app_id = id FROM dbo.copilot_interaction_app_classes WHERE name = @app;

 DECLARE @needle nvarchar(200) = NULLIF(LTRIM(RTRIM(@search)), N'');
 IF (@search IS NOT NULL AND @needle IS NULL) OR DATALENGTH(@needle) > 200
  THROW 51119, N'list_threads: @search is the text to look for, from 1 to 100 characters, or NULL to list every thread.', 1;


 DECLARE @now datetime2(3) = SYSUTCDATETIME(), @retention_days int;
 SELECT @retention_days = retention_days FROM conversation_content.capture_state WHERE singleton = 1;
 DECLARE @retained_from datetime = CASE WHEN @retention_days IS NULL THEN @now ELSE DATEADD(DAY, -@retention_days, @now) END;
 DECLARE @from datetime = CASE WHEN @from_utc > @retained_from THEN @from_utc ELSE @retained_from END;

 -- The search text as stored content can hold it. HTML writes an ampersand, angle brackets and double quotes as
 -- entities. JSON puts a backslash before a backslash or a double quote. An attachment's card is JSON held as a string
 -- inside the envelope, so it is escaped twice, and holds any character beyond ASCII that its own JSON escaped as a
 -- backslash, u and four hex digits. Each form is NULL when it is the text itself. The replacements compare code
 -- points, so that a collation that ignores width does not escape a full-width ampersand or backslash too.
 DECLARE @needle_html nvarchar(800), @needle_json nvarchar(800), @needle_json2 nvarchar(800), @needle_u2 nvarchar(800),
  @units varbinary(1600), @at int = 1, @unit binary(2), @beyond bit = 0;
 IF @needle IS NOT NULL
 BEGIN
  SET @needle_html = REPLACE(REPLACE(REPLACE(REPLACE(@needle COLLATE Latin1_General_100_BIN2, N'&', N'&amp;'), N'<', N'&lt;'), N'>', N'&gt;'), NCHAR(34), N'&quot;');
  SET @needle_json = REPLACE(REPLACE(@needle COLLATE Latin1_General_100_BIN2, N'\', N'\\'), NCHAR(34), N'\' + NCHAR(34));
  SET @needle_json2 = REPLACE(REPLACE(@needle COLLATE Latin1_General_100_BIN2, N'\', N'\\\\'), NCHAR(34), N'\\\' + NCHAR(34));
  SET @units = CAST(@needle_json2 AS varbinary(1600));
  SET @needle_u2 = N'';
  WHILE @at < DATALENGTH(@units)
  BEGIN
   -- nvarchar holds UTF-16 little-endian, so the second byte of each pair is the high one.
   SET @unit = SUBSTRING(@units, @at + 1, 1) + SUBSTRING(@units, @at, 1);
   IF @unit > 0x007F
   BEGIN
    SET @needle_u2 += N'\\u' + CONVERT(nchar(4), @unit, 2);
    SET @beyond = 1;
   END
   ELSE
    SET @needle_u2 += NCHAR(CAST(@unit AS int));
   SET @at += 2;
  END;
  IF @beyond = 0 SET @needle_u2 = NULL;
  -- Every escape lengthens the text, so a form of the same length is the text itself.
  IF DATALENGTH(@needle_html) = DATALENGTH(@needle) SET @needle_html = NULL;
  IF DATALENGTH(@needle_json) = DATALENGTH(@needle) SET @needle_json = NULL;
  IF DATALENGTH(@needle_json2) = DATALENGTH(@needle) SET @needle_json2 = NULL;
 END;

 DECLARE @chunk TABLE (interaction_id int NOT NULL PRIMARY KEY, created_utc datetime NOT NULL);
 DECLARE @scan TABLE (seq int NOT NULL PRIMARY KEY, interaction_id int NOT NULL, created_utc datetime NOT NULL,
  session_id int NULL, body_format tinyint NULL, chars bigint NOT NULL DEFAULT (0), in_body bit NOT NULL DEFAULT (0),
  in_summary bit NOT NULL DEFAULT (0), certain bit NOT NULL DEFAULT (0), matched bit NOT NULL DEFAULT (0));
 DECLARE @listed TABLE (seq int NOT NULL PRIMARY KEY, session_id int NOT NULL UNIQUE);
 DECLARE @cursor_created datetime = @after_created_utc, @cursor_id int = @after_interaction_id,
  @take int, @got int, @cut int, @cut_size int, @started datetime2(3) = SYSUTCDATETIME();

 WHILE 1 = 1
 BEGIN
  SET @cut = NULL;
  SET @take = CASE WHEN @max_scanned - @scanned < 500 THEN @max_scanned - @scanned ELSE 500 END;
  -- The next keys, newest first, of messages that hold content: a body, or a summary of any outcome.
  IF @user_id IS NOT NULL
   INSERT @chunk (interaction_id, created_utc)
   SELECT TOP (@take) i.id, i.created_utc
   FROM dbo.copilot_interactions i
   WHERE i.user_id = @user_id AND i.created_utc >= @from AND i.created_utc < @to_utc
    AND (@cursor_created IS NULL OR i.created_utc < @cursor_created
         OR (i.created_utc = @cursor_created AND i.id < @cursor_id))
    AND (EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = i.id)
         OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = i.id))
   ORDER BY i.created_utc DESC, i.id DESC
   OPTION (RECOMPILE);
  ELSE
  BEGIN
   -- The newest @take keys of bodies and summaries together are all among the newest @take bodies and the newest
   -- @take summaries of messages without one of those bodies.
   INSERT @chunk (interaction_id, created_utc)
   SELECT TOP (@take) b.interaction_id, b.created_utc
   FROM conversation_content.interaction_bodies b
   WHERE b.created_utc >= @from AND b.created_utc < @to_utc
    AND (@cursor_created IS NULL OR b.created_utc < @cursor_created
         OR (b.created_utc = @cursor_created AND b.interaction_id < @cursor_id))
   ORDER BY b.created_utc DESC, b.interaction_id DESC
   OPTION (RECOMPILE);
   INSERT @chunk (interaction_id, created_utc)
   SELECT TOP (@take) r.interaction_id, r.created_utc
   FROM conversation_content.response_summaries r
   WHERE r.created_utc >= @from AND r.created_utc < @to_utc
    AND (@cursor_created IS NULL OR r.created_utc < @cursor_created
         OR (r.created_utc = @cursor_created AND r.interaction_id < @cursor_id))
    AND NOT EXISTS (SELECT 1 FROM @chunk c WHERE c.interaction_id = r.interaction_id)
   ORDER BY r.created_utc DESC, r.interaction_id DESC
   OPTION (RECOMPILE);
   WITH ranked AS (SELECT ROW_NUMBER() OVER (ORDER BY created_utc DESC, interaction_id DESC) AS n FROM @chunk)
   DELETE FROM ranked WHERE n > @take;
  END;
  SET @got = (SELECT COUNT(*) FROM @chunk);
  -- Filter only this bounded chunk of keys, before decompressing/searching any text. Non-matching apps still
  -- advance the cursor and consume the scan budget, so a rare app cannot turn a page into an unbounded scan.
  INSERT @scan (seq, interaction_id, created_utc, session_id)
  SELECT @scanned + ROW_NUMBER() OVER (ORDER BY c.created_utc DESC, c.interaction_id DESC), c.interaction_id,
   c.created_utc, CASE WHEN @app IS NULL OR i.app_class_id = @filter_app_id THEN i.session_id END
  FROM @chunk c
  LEFT JOIN dbo.copilot_interactions i ON i.id = c.interaction_id;
  SELECT TOP (1) @cursor_created = created_utc, @cursor_id = interaction_id FROM @chunk ORDER BY created_utc, interaction_id;
  DELETE @chunk;

  IF @needle IS NULL
  BEGIN
   -- A thread is listed at its newest message before @to_utc, so a later page, which starts below this one, never
   -- lists it again. The newest message read of a thread not listed yet is that message unless the thread has a
   -- later one, which an earlier page read.
   INSERT @listed (seq, session_id)
   SELECT f.seq, f.session_id
   FROM (SELECT MIN(s.seq) AS seq, s.session_id
         FROM @scan s
         WHERE s.seq > @scanned AND s.session_id IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM @listed l WHERE l.session_id = s.session_id)
         GROUP BY s.session_id) f
   JOIN @scan s ON s.seq = f.seq
   WHERE NOT EXISTS (SELECT 1 FROM dbo.copilot_interactions j
                     WHERE j.session_id = s.session_id AND j.created_utc < @to_utc
                      AND (@app IS NULL OR j.app_class_id = @filter_app_id)
                      AND (j.created_utc > s.created_utc OR (j.created_utc = s.created_utc AND j.id > s.interaction_id))
                      AND (EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = j.id)
                           OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = j.id)))
   OPTION (RECOMPILE);
   IF (SELECT COUNT(*) FROM @listed) > @max_threads
   BEGIN
    SELECT @cut = x.seq FROM (SELECT seq, ROW_NUMBER() OVER (ORDER BY seq) AS n FROM @listed) x WHERE x.n = @max_threads + 1;
    DELETE @listed WHERE seq >= @cut;
   END;
  END
  ELSE
  BEGIN
   UPDATE s
   SET body_format = m.body_format, in_body = m.in_body, in_summary = m.in_summary,
       chars = CASE WHEN m.in_body = 1 THEN m.char_count ELSE 0 END,
       certain = CASE WHEN (m.body_format = 1 AND m.in_body = 1) OR m.in_summary = 1 THEN 1 ELSE 0 END,
       matched = CASE WHEN m.in_body = 1 OR m.in_summary = 1 THEN 1 ELSE 0 END
   FROM @scan s
   CROSS APPLY (
    SELECT b.content_format AS body_format, CAST(ISNULL(b.char_count, 0) AS bigint) AS char_count,
     CASE WHEN b.interaction_id IS NULL THEN 0
          WHEN CHARINDEX(@needle, t.txt) > 0 THEN 1
          WHEN b.content_format = 1 THEN 0
          WHEN CHARINDEX(@needle_html, t.txt) > 0 THEN 1
          WHEN b.content_format <> 3 THEN 0
          WHEN CHARINDEX(@needle_json, t.txt) > 0 OR CHARINDEX(@needle_json2, t.txt) > 0
               OR CHARINDEX(@needle_u2, t.txt) > 0 THEN 1
          ELSE 0 END AS in_body,
     CASE WHEN r.outcome = 1 AND CHARINDEX(@needle, r.summary COLLATE Latin1_General_100_CI_AI) > 0 THEN 1 ELSE 0 END AS in_summary
    FROM (SELECT s.interaction_id AS interaction_id) k
    LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = k.interaction_id
    OUTER APPLY (SELECT CAST(DECOMPRESS(b.body) AS nvarchar(max)) COLLATE Latin1_General_100_CI_AI AS txt) t
    LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = k.interaction_id) m
   WHERE s.seq > @scanned AND s.session_id IS NOT NULL
   OPTION (RECOMPILE);
   -- At most @max_threads threads: stop before the first match of the next thread.
   SELECT @cut = f.first_seq
   FROM (SELECT g.first_seq, ROW_NUMBER() OVER (ORDER BY g.first_seq) AS n
         FROM (SELECT MIN(seq) AS first_seq FROM @scan WHERE matched = 1 GROUP BY session_id) g) f
   WHERE f.n = @max_threads + 1;
   -- And about 16 MB of message text to return, counting each thread's matches up to its first certain one, which
   -- are the ones returned. The first is returned whole, however long.
   SET @cut_size = NULL;
   SELECT @cut_size = MIN(x.seq)
   FROM (SELECT y.seq, ROW_NUMBER() OVER (ORDER BY y.seq) AS n,
          SUM(y.chars) OVER (ORDER BY y.seq ROWS UNBOUNDED PRECEDING) AS running
         FROM (SELECT seq, chars,
                MAX(CAST(certain AS tinyint)) OVER (PARTITION BY session_id ORDER BY seq
                 ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS certain_before
               FROM @scan WHERE matched = 1) y
         WHERE ISNULL(y.certain_before, 0) = 0) x
   WHERE x.n > 1 AND x.running > 8000000;
   IF @cut IS NULL OR @cut_size < @cut SET @cut = @cut_size;
   IF @cut IS NOT NULL UPDATE @scan SET matched = 0 WHERE seq >= @cut;
  END;

  IF @cut IS NOT NULL
  BEGIN
   -- The page ends before the key it cut at, which the next page starts with.
   SET @more_available = 1;
   SELECT @resume_after_created_utc = created_utc, @resume_after_interaction_id = interaction_id FROM @scan WHERE seq = @cut - 1;
   SET @scanned = @cut - 1;
   BREAK;
  END;
  SET @scanned += @got;
  IF @got < @take BREAK;
  IF @scanned >= @max_scanned OR DATEDIFF(MILLISECOND, @started, SYSUTCDATETIME()) > 5000
  BEGIN
   SET @more_available = 1;
   SET @resume_after_created_utc = @cursor_created;
   SET @resume_after_interaction_id = @cursor_id;
   BREAK;
  END;
 END;

 IF @needle IS NOT NULL
 BEGIN
  -- Each thread's matches end at its first certain one: the caller needs no more to show the thread.
  UPDATE s SET matched = 0
  FROM @scan s
  WHERE s.matched = 1
   AND EXISTS (SELECT 1 FROM @scan e WHERE e.session_id = s.session_id AND e.seq < s.seq AND e.matched = 1 AND e.certain = 1);
  INSERT @listed (seq, session_id)
  SELECT MIN(seq), session_id FROM @scan WHERE matched = 1 GROUP BY session_id;
 END;

 DECLARE @threads TABLE (session_id int NOT NULL PRIMARY KEY, listed_created_utc datetime NOT NULL,
  listed_interaction_id int NOT NULL, user_id int NULL, thread_started_utc datetime NULL, first_created_utc datetime NULL,
  last_created_utc datetime NULL, message_count int NOT NULL DEFAULT (0), prompt_count int NOT NULL DEFAULT (0),
  app_class nvarchar(100) NULL, preview_interaction_id int NULL, preview_kind tinyint NULL, preview_format tinyint NULL,
  preview_text nvarchar(max) NULL, preview_summary nvarchar(1000) NULL);
 INSERT @threads (session_id, listed_created_utc, listed_interaction_id, user_id)
 SELECT l.session_id, s.created_utc, s.interaction_id, ses.user_id
 FROM @listed l
 JOIN @scan s ON s.seq = l.seq
 LEFT JOIN dbo.copilot_interaction_sessions ses ON ses.id = l.session_id;

 UPDATE t
 SET message_count = x.message_count, prompt_count = x.prompt_count,
     first_created_utc = x.first_created_utc, last_created_utc = x.last_created_utc
 FROM @threads t
 CROSS APPLY (
  SELECT COUNT(*) AS message_count, ISNULL(SUM(CASE WHEN ty.name = N'userPrompt' THEN 1 ELSE 0 END), 0) AS prompt_count,
   MIN(i.created_utc) AS first_created_utc, MAX(i.created_utc) AS last_created_utc
  FROM dbo.copilot_interactions i
  LEFT JOIN dbo.copilot_interaction_types ty ON ty.id = i.interaction_type_id
  WHERE i.session_id = t.session_id AND i.created_utc >= @retained_from
   AND (EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = i.id)
        OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = i.id))) x
 OPTION (RECOMPILE);
 -- Expiry or a purge can delete a thread's content after it was listed.
 DELETE @threads WHERE message_count = 0;

 -- The message that opens the thread: its first retained prompt with text, or else its first retained message.
 UPDATE t
 SET thread_started_utc = (SELECT MIN(i.created_utc) FROM dbo.copilot_interactions i WHERE i.session_id = t.session_id),
     app_class = (SELECT TOP (1) a.name FROM dbo.copilot_interactions i
                  JOIN dbo.copilot_interaction_app_classes a ON a.id = i.app_class_id
                  WHERE i.session_id = t.session_id ORDER BY i.created_utc, i.id),
     preview_interaction_id = (SELECT TOP (1) i.id FROM dbo.copilot_interactions i
                               LEFT JOIN dbo.copilot_interaction_types ty ON ty.id = i.interaction_type_id
                               LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = i.id
                               WHERE i.session_id = t.session_id AND i.created_utc >= @retained_from
                                AND (b.interaction_id IS NOT NULL
                                     OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = i.id))
                               ORDER BY CASE WHEN ty.name = N'userPrompt' AND b.interaction_id IS NOT NULL THEN 0 ELSE 1 END,
                                i.created_utc, i.id)
 FROM @threads t
 OPTION (RECOMPILE);
 -- Plain text is cut to 2000 characters here; the caller renders HTML and envelopes before it shortens them.
 UPDATE t
 SET preview_kind = CAST(CASE ty.name WHEN N'userPrompt' THEN 1 ELSE 2 END AS tinyint), preview_format = b.content_format,
     preview_text = CASE WHEN b.content_format = 1 THEN LEFT(CAST(DECOMPRESS(b.body) AS nvarchar(max)), 2000)
                         ELSE CAST(DECOMPRESS(b.body) AS nvarchar(max)) END,
     preview_summary = r.summary
 FROM @threads t
 JOIN dbo.copilot_interactions i ON i.id = t.preview_interaction_id
 LEFT JOIN dbo.copilot_interaction_types ty ON ty.id = i.interaction_type_id
 LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = t.preview_interaction_id
 LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = t.preview_interaction_id AND r.outcome = 1;

 DECLARE @matches TABLE (seq int NOT NULL PRIMARY KEY, session_id int NOT NULL, interaction_id int NOT NULL,
  created_utc datetime NOT NULL, interaction_kind tinyint NOT NULL, turn int NULL, body_format tinyint NULL,
  body_text nvarchar(max) NULL, summary_text nvarchar(1000) NULL, in_body bit NOT NULL, in_summary bit NOT NULL,
  certain bit NOT NULL);
 -- turn is the number of prompts in the thread up to and including the message, as read_thread numbers them.
 INSERT @matches (seq, session_id, interaction_id, created_utc, interaction_kind, turn, body_format, body_text,
  summary_text, in_body, in_summary, certain)
 SELECT s.seq, s.session_id, s.interaction_id, s.created_utc,
  CAST(CASE ty.name WHEN N'userPrompt' THEN 1 ELSE 2 END AS tinyint),
  (SELECT NULLIF(COUNT(*), 0) FROM dbo.copilot_interactions j
   JOIN dbo.copilot_interaction_types jt ON jt.id = j.interaction_type_id
   WHERE j.session_id = s.session_id AND jt.name = N'userPrompt'
    AND (j.created_utc < s.created_utc OR (j.created_utc = s.created_utc AND j.id <= s.interaction_id))),
  b.content_format,
  CASE WHEN s.in_body = 1 THEN CAST(DECOMPRESS(b.body) AS nvarchar(max)) END,
  CASE WHEN s.in_summary = 1 THEN r.summary END,
  s.in_body, s.in_summary, s.certain
 FROM @scan s
 JOIN @threads t ON t.session_id = s.session_id
 JOIN dbo.copilot_interactions i ON i.id = s.interaction_id
 LEFT JOIN dbo.copilot_interaction_types ty ON ty.id = i.interaction_type_id
 LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = s.interaction_id
 LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = s.interaction_id AND r.outcome = 1
 WHERE s.matched = 1
 OPTION (RECOMPILE);


 -- The content floor in force once the rows were read, worked out as read_conversations does.
 DECLARE @retention_after int, @lost_before datetime2(7);
 SELECT @retention_after = retention_days, @lost_before = content_lost_before_utc
 FROM conversation_content.capture_state WHERE singleton = 1;
 SET @retained_from_utc = DATEADD(MICROSECOND, 334, CAST(@retained_from AS datetime2(7)));
 DECLARE @cutoff_after datetime2(7) = CASE WHEN @retention_after IS NULL THEN SYSUTCDATETIME()
                                           ELSE DATEADD(DAY, -@retention_after, SYSUTCDATETIME()) END;
 IF @cutoff_after > @retained_from_utc SET @retained_from_utc = @cutoff_after;
 IF @lost_before > @retained_from_utc SET @retained_from_utc = @lost_before;

 SELECT session_id, user_id, thread_started_utc, first_created_utc, last_created_utc, message_count, prompt_count,
  app_class, CAST(CASE WHEN thread_started_utc < first_created_utc THEN 1 ELSE 0 END AS bit) AS earlier_not_kept,
  listed_created_utc, listed_interaction_id, preview_interaction_id, preview_kind, preview_format, preview_text,
  preview_summary
 FROM @threads
 ORDER BY listed_created_utc DESC, listed_interaction_id DESC;
 SELECT session_id, interaction_id, created_utc, interaction_kind, turn, body_format, body_text, summary_text,
  in_body, in_summary, certain
 FROM @matches
 ORDER BY seq;
END;
";

        public const string ReadThread_Sql = @"
CREATE OR ALTER PROCEDURE conversation_content.read_thread
 @reason_code tinyint = NULL,
 @session_id int,
 @case_reference nvarchar(200) = NULL,
 @search nvarchar(200) = NULL,
 @max_rows int = 200,
 @after_created_utc datetime = NULL,
 @after_interaction_id int = NULL,
 @portal_user_upn nvarchar(256) = NULL,
 @portal_user_object_id uniqueidentifier = NULL,
 @audit_id bigint = NULL OUTPUT,
 @more_available bit = NULL OUTPUT,
 @retained_from_utc datetime2(7) = NULL OUTPUT,
 @resume_after_created_utc datetime = NULL OUTPUT,
 @resume_after_interaction_id int = NULL OUTPUT,
 @thread_user_id int = NULL OUTPUT,
 @thread_started_utc datetime = NULL OUTPUT,
 @earlier_not_kept bit = NULL OUTPUT,
 @app_class nvarchar(100) = NULL OUTPUT
AS
BEGIN
 -- Reads one conversation thread (a Copilot session), oldest message first: every message it still holds, whatever
 -- its date. turn is the number of prompts in the thread up to and including the message, counted over every message
 -- the thread has had, kept or not, as list_threads counts it. While @more_available is 1, pass
 -- @resume_after_created_utc and @resume_after_interaction_id as @after_created_utc and @after_interaction_id for the
 -- next page. They are the last key the page kept, as in read_conversations.
 -- @thread_user_id is whose thread it is, @thread_started_utc when its first message was sent and @app_class the app it
 -- was held in. @earlier_not_kept is 1 when the thread started before the first message it still holds: its opening
 -- has expired, was purged or was never captured. For a thread that does not exist, no rows come back, the first three
 -- are NULL and @earlier_not_kept is 0.
 -- @search is a legacy parameter; it changes nothing that is read.
 -- Legacy reason, case, viewer and audit parameters are accepted but never recorded.
 SET NOCOUNT ON;
 SET @audit_id = NULL;
 SET @more_available = 0;
 SET @retained_from_utc = NULL;
 SET @resume_after_created_utc = NULL;
 SET @resume_after_interaction_id = NULL;
 SET @thread_user_id = NULL;
 SET @thread_started_utc = NULL;
 SET @earlier_not_kept = 0;
 SET @app_class = NULL;
 IF @@TRANCOUNT > 0
 BEGIN
  -- RAISERROR rather than THROW, before XACT_ABORT: the caller is refused but its transaction is left as it was.
  RAISERROR(N'read_thread [51110]: call this outside a transaction so retention reads use committed state. Nothing was read, and your transaction is unchanged.', 16, 1);
  RETURN 51110;
 END;
 SET XACT_ABORT ON;
 SET IMPLICIT_TRANSACTIONS OFF;
 -- Only committed data, whatever the caller's isolation level, as in read_conversations.
 SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
 IF ISNULL(IS_MEMBER(N'conversation_content_reader'), 0) <> 1
    AND ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1
    AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1 AND DATABASE_PRINCIPAL_ID() <> 1
  THROW 51111, N'Conversation content requires the conversation_content_reader or conversation_content_service database role.', 1;
 IF @session_id IS NULL
  THROW 51120, N'read_thread: give @session_id, the thread to read.', 1;
 IF @max_rows IS NULL OR @max_rows NOT BETWEEN 1 AND 1000
  THROW 51116, N'read_thread: @max_rows must be between 1 and 1000.', 1;
 IF (@after_created_utc IS NULL AND @after_interaction_id IS NOT NULL)
    OR (@after_created_utc IS NOT NULL AND @after_interaction_id IS NULL)
  THROW 51117, N'read_thread: for the next page, pass both @after_created_utc and @after_interaction_id: the @resume_after_created_utc and @resume_after_interaction_id the previous page returned.', 1;
 DECLARE @needle nvarchar(200) = NULLIF(LTRIM(RTRIM(@search)), N'');
 IF (@search IS NOT NULL AND @needle IS NULL) OR DATALENGTH(@needle) > 200
  THROW 51119, N'read_thread: @search is the text the reader is looking for, from 1 to 100 characters, or NULL.', 1;

 -- Only content still inside the deployment's retention period can be read.
 DECLARE @now datetime2(3) = SYSUTCDATETIME(), @retention_days int;
 SELECT @retention_days = retention_days FROM conversation_content.capture_state WHERE singleton = 1;
 DECLARE @retained_from datetime = CASE WHEN @retention_days IS NULL THEN @now ELSE DATEADD(DAY, -@retention_days, @now) END;
 SELECT @thread_user_id = user_id FROM dbo.copilot_interaction_sessions WHERE id = @session_id;


 DECLARE @page TABLE (n int NOT NULL PRIMARY KEY, interaction_id int NOT NULL UNIQUE, created_utc datetime NOT NULL,
  turn int NULL, interaction_kind tinyint NOT NULL);

 -- Narrow keys first: at most one row more than a page, so we know whether there is another. Turns are counted over
 -- every message of the thread before the retained ones are chosen.
 INSERT @page (n, interaction_id, created_utc, turn, interaction_kind)
 SELECT TOP (@max_rows + 1) ROW_NUMBER() OVER (ORDER BY a.created_utc, a.id), a.id, a.created_utc, NULLIF(a.turn, 0),
  a.interaction_kind
 FROM (
  SELECT i.id, i.created_utc,
   SUM(CASE WHEN ty.name = N'userPrompt' THEN 1 ELSE 0 END) OVER (ORDER BY i.created_utc, i.id ROWS UNBOUNDED PRECEDING) AS turn,
   CAST(CASE ty.name WHEN N'userPrompt' THEN 1 ELSE 2 END AS tinyint) AS interaction_kind
  FROM dbo.copilot_interactions i
  LEFT JOIN dbo.copilot_interaction_types ty ON ty.id = i.interaction_type_id
  WHERE i.session_id = @session_id
 ) a
 WHERE a.created_utc >= @retained_from
  AND (@after_created_utc IS NULL OR a.created_utc > @after_created_utc
       OR (a.created_utc = @after_created_utc AND a.id > @after_interaction_id))
  AND (EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = a.id)
       OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = a.id))
 ORDER BY a.created_utc, a.id
 OPTION (RECOMPILE);

 -- Keep at most @max_rows, and stop early once the page holds about 16 MB of text; the first message is always
 -- returned whole, however long.
 DECLARE @keep int;
 SELECT @keep = MAX(s.n)
 FROM (
  SELECT p.n, SUM(CAST(ISNULL(b.char_count, 0) AS bigint)) OVER (ORDER BY p.n ROWS UNBOUNDED PRECEDING) AS running
  FROM @page p
  LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = p.interaction_id
 ) s
 WHERE s.n <= @max_rows AND (s.n = 1 OR s.running <= 8000000);
 IF (SELECT COUNT(*) FROM @page) > ISNULL(@keep, 0)
 BEGIN
  SET @more_available = 1;
  DELETE @page WHERE n > ISNULL(@keep, 0);
 END;

 -- The next page resumes after the last key this page kept, even when the content behind it is gone by the time the
 -- rows are read below. NULL when nothing was kept.
 SELECT TOP (1) @resume_after_created_utc = created_utc, @resume_after_interaction_id = interaction_id
 FROM @page
 ORDER BY n DESC;

 DECLARE @result TABLE (
  interaction_id int NOT NULL PRIMARY KEY,
  created_utc datetime NOT NULL,
  request_id nvarchar(200) NULL,
  interaction_kind tinyint NOT NULL,
  turn int NULL,
  body_format tinyint NULL,
  body_char_count int NULL,
  body_text nvarchar(max) NULL,
  summary_outcome tinyint NULL,
  summary_text nvarchar(1000) NULL);
 INSERT @result (interaction_id, created_utc, request_id, interaction_kind, turn, body_format, body_char_count,
  body_text, summary_outcome, summary_text)
 SELECT p.interaction_id, p.created_utc, i.request_id, p.interaction_kind, p.turn,
  b.content_format, b.char_count, CAST(DECOMPRESS(b.body) AS nvarchar(max)), r.outcome, r.summary
 FROM @page p
 JOIN dbo.copilot_interactions i ON i.id = p.interaction_id
 LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = p.interaction_id
 LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = p.interaction_id
 -- Only messages that still hold content: expiry can delete it after the keys were chosen.
 WHERE b.interaction_id IS NOT NULL OR r.interaction_id IS NOT NULL
 OPTION (RECOMPILE);

 -- What the thread is, which holds no message text: when it started, the app it was held in, and whether its first
 -- message is still kept.
 DECLARE @first_kept datetime;
 SELECT @thread_started_utc = MIN(i.created_utc) FROM dbo.copilot_interactions i WHERE i.session_id = @session_id;
 SELECT TOP (1) @app_class = a.name
 FROM dbo.copilot_interactions i
 JOIN dbo.copilot_interaction_app_classes a ON a.id = i.app_class_id
 WHERE i.session_id = @session_id
 ORDER BY i.created_utc, i.id;
 SELECT @first_kept = MIN(i.created_utc)
 FROM dbo.copilot_interactions i
 WHERE i.session_id = @session_id AND i.created_utc >= @retained_from
  AND (EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = i.id)
       OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = i.id));
 SET @earlier_not_kept = CASE WHEN @thread_started_utc IS NOT NULL
                               AND (@first_kept IS NULL OR @thread_started_utc < @first_kept) THEN 1 ELSE 0 END;


 -- The content floor in force once the rows were read, worked out as read_conversations does.
 DECLARE @retention_after int, @lost_before datetime2(7);
 SELECT @retention_after = retention_days, @lost_before = content_lost_before_utc
 FROM conversation_content.capture_state WHERE singleton = 1;
 SET @retained_from_utc = DATEADD(MICROSECOND, 334, CAST(@retained_from AS datetime2(7)));
 DECLARE @cutoff_after datetime2(7) = CASE WHEN @retention_after IS NULL THEN SYSUTCDATETIME()
                                           ELSE DATEADD(DAY, -@retention_after, SYSUTCDATETIME()) END;
 IF @cutoff_after > @retained_from_utc SET @retained_from_utc = @cutoff_after;
 IF @lost_before > @retained_from_utc SET @retained_from_utc = @lost_before;

 SELECT interaction_id, created_utc, request_id, interaction_kind, turn, body_format, body_char_count, body_text,
  summary_outcome, summary_text
 FROM @result
 ORDER BY created_utc, interaction_id;
END;
";

        public const string Up_Validate_Sql = @"
SET NOCOUNT ON;
EXEC conversation_content.validate_install;
IF NOT EXISTS (SELECT 1 FROM sys.parameters
               WHERE object_id = OBJECT_ID(N'conversation_content.list_threads') AND name = N'@app')
 OR EXISTS (SELECT 1 FROM sys.sql_modules
            WHERE object_id IN (OBJECT_ID(N'conversation_content.read_conversations'),
                                OBJECT_ID(N'conversation_content.list_threads'),
                                OBJECT_ID(N'conversation_content.read_thread'))
             AND (definition LIKE N'%INSERT conversation_content.read_audit%'
                  OR definition LIKE N'%DATEADD(DAY, 92,%'))
 THROW 51190, N'SimplifyConversationReads: NOT applied - a read procedure was not upgraded. Re-run this script; existing content and historical access audit rows are preserved.', 1;
";

        public override void Up()
        {
            Sql(Up_Security_Sql, suppressTransaction: true);
            Sql(ReadConversations_Sql, suppressTransaction: true);
            Sql(ListThreads_Sql, suppressTransaction: true);
            Sql(ReadThread_Sql, suppressTransaction: true);
            Sql(Up_Validate_Sql, suppressTransaction: true);
        }

        public override void Down()
        {
            throw new System.NotSupportedException("Conversation read policy cannot be rolled back automatically. Restore a reviewed procedure version explicitly.");
        }
    }
}
