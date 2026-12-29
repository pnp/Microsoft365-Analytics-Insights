/*
202612282000001_FilterConversationSearch
Run as dbo/db_owner, outside a transaction, after 202612281700001_IndexCopilotPromptSentiment.manual.sql.
Pause capture and portal reads while upgrading the procedures. No body rewrite or backfill.
New optional 256-byte search filters are sensitive and live only on the protected body rows.
Legacy, large and non-ASCII originals still use the existing bounded verification path.
The existing read permissions and access-audit policy are unchanged.
*/
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
IF @@TRANCOUNT > 0 OR OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
 RAISERROR(N'FilterConversationSearch: NOT stamped - run outside a transaction on an upgraded analytics database.', 16, 1);
 SET NOEXEC ON;
END;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
 WHERE MigrationId = N'202612281700001_IndexCopilotPromptSentiment' AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
 RAISERROR(N'FilterConversationSearch: NOT stamped - apply 202612281700001_IndexCopilotPromptSentiment first.', 16, 1);
 SET NOEXEC ON;
END;
GO

IF EXISTS (SELECT 1 FROM dbo.__MigrationHistory
 WHERE MigrationId = N'202612282000001_FilterConversationSearch' AND ContextKey = N'Common.Entities.Migrations.Configuration')
 SET NOEXEC ON;
GO

IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
 OR OBJECT_ID(N'conversation_content.capture_interaction_bodies', N'P') IS NULL
 OR OBJECT_ID(N'conversation_content.list_threads', N'P') IS NULL
 OR OBJECT_ID(N'conversation_content.validate_install', N'P') IS NULL
BEGIN
 RAISERROR(N'FilterConversationSearch: NOT stamped - run as dbo or db_owner after IndexCopilotPromptSentiment.', 16, 1);
 SET NOEXEC ON;
END;
GO

RAISERROR(N'FilterConversationSearch: adding the optional search filter without rewriting retained messages.', 0, 1) WITH NOWAIT;
IF COL_LENGTH(N'conversation_content.interaction_bodies', N'search_filter_v1') IS NULL
 EXEC (N'ALTER TABLE conversation_content.interaction_bodies ADD search_filter_v1 varbinary(256) NULL;') AS USER = 'dbo';
IF TYPE_ID(N'conversation_content.search_filter_list') IS NULL
 EXEC (N'CREATE TYPE conversation_content.search_filter_list AS TABLE
  (interaction_id bigint NOT NULL PRIMARY KEY, bits binary(256) NOT NULL);');
GRANT EXECUTE, REFERENCES ON TYPE::conversation_content.search_filter_list TO conversation_content_service;
GO

CREATE OR ALTER PROCEDURE conversation_content.capture_interaction_bodies
 @bodies conversation_content.interaction_body_list READONLY,
 @captured int = NULL OUTPUT,
 @filters_v1 conversation_content.search_filter_list READONLY
AS
BEGIN
 -- Stores the full text of prompts and responses the importer has just saved to dbo.copilot_interactions. Bodies
 -- arrive gzip-compressed UTF-16LE, which DECOMPRESS() reads back. The switch is read in the same transaction as
 -- the insert, under the capture-state update lock held to commit. Only messages created since full capture was switched on, and
 -- still inside the retention period, are stored; anything else in the batch is skipped. The epoch is compared
 -- with graph_created_utc, when Graph says the message was created, to 100 ns, as the importer compares it:
 -- dbo.copilot_interactions keeps created_utc as datetime, rounded to 1/300 s, which within 2 ms of an epoch can
 -- fall on the other side of it. The row is stored with that created_utc, which every other table uses.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 SET @captured = 0;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51101, N'capture_interaction_bodies: only the analytics service identity (conversation_content_service) can store conversation content.', 1;
 DECLARE @since datetime2(7), @retention_days int, @capture_version bigint;
 BEGIN TRANSACTION;
 SELECT @since = full_capture_since_utc, @retention_days = retention_days, @capture_version = ISNULL(capture_version, 0) + 1
 FROM conversation_content.capture_state WITH (UPDLOCK)
 WHERE singleton = 1 AND full_capture_enabled = 1;
 IF @since IS NULL
 BEGIN
  ROLLBACK;
  THROW 51102, N'capture_interaction_bodies: full capture is not switched on in conversation_content.capture_state, so nothing was stored.', 1;
 END;
 DECLARE @from datetime2(7) = DATEADD(DAY, -@retention_days, SYSUTCDATETIME());
 IF @from < @since SET @from = @since;
 INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body, capture_version, search_filter_v1)
 SELECT b.interaction_id, i.created_utc, CASE t.name WHEN N'userPrompt' THEN 1 ELSE 2 END,
  b.content_format, b.char_count, b.body, @capture_version, f.bits
 FROM @bodies b
 LEFT JOIN @filters_v1 f ON f.interaction_id = b.interaction_id
 JOIN dbo.copilot_interactions i ON i.id = b.interaction_id
 JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id
 WHERE t.name IN (N'userPrompt', N'aiResponse')
  AND b.graph_created_utc >= @from
  AND NOT EXISTS (SELECT 1 FROM conversation_content.interaction_bodies x WHERE x.interaction_id = b.interaction_id);
 SET @captured = @@ROWCOUNT;
 -- Publish the batch's version in the same transaction as its rows. UPDLOCK serializes allocation.
 IF @captured > 0 UPDATE conversation_content.capture_state SET capture_version = @capture_version WHERE singleton = 1;
 COMMIT;
END;
GO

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
 @after_interaction_id bigint = NULL,
 @portal_user_upn nvarchar(256) = NULL,
 @portal_user_object_id uniqueidentifier = NULL,
 @audit_id bigint = NULL OUTPUT,
 @more_available bit = NULL OUTPUT,
 @retained_from_utc datetime2(7) = NULL OUTPUT,
 @resume_after_created_utc datetime = NULL OUTPUT,
 @resume_after_interaction_id bigint = NULL OUTPUT,
 @scanned int = NULL OUTPUT,
 @app nvarchar(200) = NULL,
 @capture_version bigint = NULL,
 @candidate_stream bit = NULL
AS
BEGIN
 -- App context contract v1; capture version contract v1.
 -- Direct keyword paging contract v1.
 -- Unpruned keyword candidates contract v1.
 -- Rendered keyword candidates contract v1.
 -- Lists conversation threads (Copilot sessions) that hold content in the date range, newest first. One row per
 -- thread: when it started, the app it was held in, how many messages it still holds and the message that opens it
 -- (its first retained prompt). Each thread is described whole, from every message it still holds, in or out of the
 -- range. With @search, lists only the threads with a message whose prompt, response or response summary contains
 -- the text, and returns those messages in a second result set, so a match in a later reply still leads to its
 -- thread. An app-only filter returns its qualifying message there too; an unfiltered list has no matches.
 -- The third result set lists the apps of retained messages with content in each returned thread.
 -- The fourth supplies capture_version. Keep it with the resume key, keeping the same dates and filters.
 -- A continuation excludes bodies and summaries committed after that version. Retention and deletions still apply.
 -- It advances through at most @max_scanned message keys in descending order, checking a five-second budget
 -- between chunks. Direct keyword continuations also check the consumed prefix of selected threads. While @more_available
 -- is 1, pass @resume_after_created_utc and @resume_after_interaction_id as @after_created_utc and
 -- @after_interaction_id for the next page. A page can hold fewer than @max_threads threads, or none, and still have
 -- more to read (including a page with only repeats in the raw candidates). @scanned is how many forward keys this page read.
 -- Without @search a thread is listed at its newest qualifying message before @to_utc. With @search, SQL readers
 -- get one listing at the newest raw match in the pinned range. Pass @candidate_stream = 1 when verifying rendered
 -- text: the same thread can then recur on a later page so the caller can check its older candidates.
 -- The portal call shape (@reason_code = 0, @candidate_stream omitted) also supplies HTML and envelopes
 -- without a raw match. Only the portal verifies what readers see. An explicit @candidate_stream choice
 -- preserves the direct SQL behavior, including the raw candidate stream.
 -- Keep the mode, capture version, and filters unchanged over the whole search.
 -- Matching ignores case and accents. Content is kept as captured: plain text (format 1), HTML (2), or the JSON
 -- envelope of a message with attachments (3). The direct SQL modes search HTML and JSON as stored, for the text
 -- and for the text as those formats escape it. A hit there can be in markup no reader sees: certain is 0, and the caller
 -- must check the message against its rendered text. A match in plain text or a summary is certain only for
 -- direct SQL readers, whose matches end at the first one of these per thread. Candidate readers must verify even
 -- these matches: SQL collation and rendered-text matching differ.
 -- Legacy reason, case, viewer and audit parameters are accepted but never recorded. The released portal already
 -- sends reason 0 (not a historical read reason); preserve its candidate stream on mixed versions.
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

 DECLARE @now datetime2(3) = SYSUTCDATETIME(), @retention_days int, @latest_version bigint = 0;
 SELECT @retention_days = retention_days, @latest_version = ISNULL(capture_version, 0)
 FROM conversation_content.capture_state WHERE singleton = 1;
 IF @capture_version < 0 OR @capture_version > @latest_version
  THROW 51117, N'list_threads: the capture version is no longer available; start a new listing.', 1;
 SET @capture_version = ISNULL(@capture_version, @latest_version);
 DECLARE @retained_from datetime = CASE WHEN @retention_days IS NULL THEN @now ELSE DATEADD(DAY, -@retention_days, @now) END;
 DECLARE @from datetime = CASE WHEN @from_utc > @retained_from THEN @from_utc ELSE @retained_from END;
 DECLARE @render_candidates bit = CASE WHEN @needle IS NOT NULL AND @reason_code = 0 AND @candidate_stream IS NULL THEN 1 ELSE 0 END;
 SET @candidate_stream = ISNULL(@candidate_stream, CASE WHEN @reason_code = 0 THEN 1 ELSE 0 END);


 -- Search filter contract v1. Only this portal candidate mode uses the derived bits.
 -- ConversationSearchFilter projects ASCII onto the letters a=1..z=26, ignoring everything else.
 -- Probe up to four trigrams, but check the ENTIRE term for non-ASCII before enabling any rejection.
 DECLARE @first int = 0, @second int = 0, @letter int, @pos int = 1, @gram int, @grams int = 0,
  @g1 int = NULL, @g2 int = NULL, @g3 int = NULL, @g4 int = NULL;
 IF @render_candidates = 1
 WHILE @pos <= DATALENGTH(@needle) / 2
 BEGIN
  SET @letter = UNICODE(SUBSTRING(@needle COLLATE Latin1_General_100_BIN2, @pos, 1));
  IF @letter > 127
  BEGIN
   SET @g1 = NULL;
   BREAK;
  END;
  SET @pos += 1;
  SET @letter = (@letter | 32) - 96;
  IF @letter NOT BETWEEN 1 AND 26 CONTINUE;
  IF @first <> 0 AND @grams < 4
  BEGIN
   SET @gram = ((@first * 31 + @second) * 31 + @letter) % 2048;
   SET @grams += 1;
   IF @grams = 1 SET @g1 = @gram;
   IF @grams = 2 SET @g2 = @gram;
   IF @grams = 3 SET @g3 = @gram;
   IF @grams = 4 SET @g4 = @gram;
  END;
  SELECT @first = @second, @second = @letter;
 END;

 -- The search text as stored content can hold it. HTML writes an ampersand, angle brackets and double quotes as
 -- entities. JSON puts a backslash before a backslash or a double quote. An attachment's card is JSON held as a string
 -- inside the envelope, so it is escaped twice, and holds any character beyond ASCII that its own JSON escaped as a
 -- backslash, u and four hex digits. Each form is NULL when it is the text itself. The replacements compare code
 -- points, so that a collation that ignores width does not escape a full-width ampersand or backslash too.
 DECLARE @needle_html nvarchar(800), @needle_json nvarchar(800), @needle_json2 nvarchar(800), @needle_u2 nvarchar(800),
  @units varbinary(1600), @at int = 1, @unit binary(2), @beyond bit = 0;
 IF @needle IS NOT NULL AND @render_candidates = 0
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

 DECLARE @chunk TABLE (interaction_id bigint NOT NULL PRIMARY KEY, created_utc datetime NOT NULL);
 DECLARE @scan TABLE (seq int NOT NULL PRIMARY KEY, interaction_id bigint NOT NULL, created_utc datetime NOT NULL,
  session_id int NULL, body_format tinyint NULL, body_bytes bigint NOT NULL DEFAULT (0), in_body bit NOT NULL DEFAULT (0),
  in_summary bit NOT NULL DEFAULT (0), certain bit NOT NULL DEFAULT (0), matched bit NOT NULL DEFAULT (0));
 DECLARE @listed TABLE (seq int NOT NULL PRIMARY KEY, session_id int NOT NULL UNIQUE);
 DECLARE @cursor_created datetime = @after_created_utc, @cursor_id bigint = @after_interaction_id,
  @take int, @got int, @cut int, @cut_size int, @cut_render int, @started datetime2(3) = SYSUTCDATETIME();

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
  -- New captures also count against the budget: filter them after selecting the bounded keys, not before TOP.
  INSERT @scan (seq, interaction_id, created_utc, session_id)
  SELECT @scanned + ROW_NUMBER() OVER (ORDER BY c.created_utc DESC, c.interaction_id DESC), c.interaction_id,
   c.created_utc, CASE WHEN (@app IS NULL OR i.app_class_id = @filter_app_id)
    AND (EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = i.id AND (b.capture_version IS NULL OR b.capture_version <= @capture_version))
        OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = i.id AND (r.capture_version IS NULL OR r.capture_version <= @capture_version))) THEN i.session_id END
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
                      AND (EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = j.id AND (b.capture_version IS NULL OR b.capture_version <= @capture_version))
                           OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = j.id AND (r.capture_version IS NULL OR r.capture_version <= @capture_version))))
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
       body_bytes = CASE WHEN m.in_body = 1 THEN m.body_bytes ELSE 0 END,
       certain = CASE WHEN (m.body_format = 1 AND m.in_body = 1) OR m.in_summary = 1 THEN 1 ELSE 0 END,
       matched = CASE WHEN m.in_body = 1 OR m.in_summary = 1 THEN 1 ELSE 0 END
   FROM @scan s
   CROSS APPLY (SELECT s.interaction_id) k(interaction_id)
   CROSS APPLY (
    SELECT b.content_format AS body_format,
     CASE WHEN @candidate_stream = 1 THEN ISNULL(DATALENGTH(t.txt), 0)
          ELSE CAST(ISNULL(b.char_count, 0) AS bigint) * 2 END AS body_bytes,
     CASE WHEN b.interaction_id IS NULL OR probe.rejected = 1 THEN 0
          WHEN @render_candidates = 1 AND b.content_format IN (2, 3) THEN 1
          WHEN CHARINDEX(@needle, t.txt) > 0 THEN 1
          WHEN b.content_format = 1 THEN 0
          WHEN CHARINDEX(@needle_html, t.txt) > 0 THEN 1
          WHEN b.content_format <> 3 THEN 0
          WHEN CHARINDEX(@needle_json, t.txt) > 0 OR CHARINDEX(@needle_json2, t.txt) > 0
               OR CHARINDEX(@needle_u2, t.txt) > 0 THEN 1
          ELSE 0 END AS in_body,
     CASE WHEN r.outcome = 1 AND CHARINDEX(@needle, r.summary COLLATE Latin1_General_100_CI_AI) > 0 THEN 1 ELSE 0 END AS in_summary
    FROM (SELECT k.interaction_id AS interaction_id) held
    LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = held.interaction_id AND (b.capture_version IS NULL OR b.capture_version <= @capture_version)

    OUTER APPLY (SELECT CASE WHEN @g1 IS NOT NULL AND DATALENGTH(b.search_filter_v1) = 256 AND
      ((CONVERT(int, SUBSTRING(b.search_filter_v1, @g1 / 8 + 1, 1)) & POWER(2, @g1 % 8)) = 0
       OR (CONVERT(int, SUBSTRING(b.search_filter_v1, @g2 / 8 + 1, 1)) & POWER(2, @g2 % 8)) = 0
       OR (CONVERT(int, SUBSTRING(b.search_filter_v1, @g3 / 8 + 1, 1)) & POWER(2, @g3 % 8)) = 0
       OR (CONVERT(int, SUBSTRING(b.search_filter_v1, @g4 / 8 + 1, 1)) & POWER(2, @g4 % 8)) = 0)
      THEN 1 ELSE 0 END AS rejected) probe
    OUTER APPLY (SELECT CASE WHEN probe.rejected = 0 AND (@render_candidates = 0 OR b.content_format NOT IN (2, 3))
       THEN CAST(DECOMPRESS(b.body) AS nvarchar(max)) COLLATE Latin1_General_100_CI_AI END AS txt) t
    LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = held.interaction_id AND (r.capture_version IS NULL OR r.capture_version <= @capture_version)) m
   WHERE s.seq > @scanned AND s.session_id IS NOT NULL
   OPTION (RECOMPILE);
   -- At most @max_threads threads: stop before the first match of the next thread.
   -- Do not probe another chunk just to find thread 51 when this candidate page is already full.
   -- As at the scan limit, resume after the last key; the next page can be empty or contain repeats.
   SELECT @cut = MIN(CASE WHEN f.n > @max_threads THEN f.first_seq ELSE @scanned + @got + 1 END)
   FROM (SELECT g.first_seq, ROW_NUMBER() OVER (ORDER BY g.first_seq) AS n
         FROM (SELECT MIN(seq) AS first_seq FROM @scan WHERE matched = 1 GROUP BY session_id) g) f
   WHERE f.n = @max_threads + 1
      OR (@g1 IS NOT NULL AND @got = @take AND f.n = @max_threads);
   IF @render_candidates = 1
   BEGIN
    -- Allow at most 128 structured originals for rendering, even in one thread. Only decompress those
    -- before the thread/row cut for the subsequent exact byte check.
    SET @cut_render = NULL;
    SELECT @cut_render = x.seq
    FROM (SELECT seq, ROW_NUMBER() OVER (ORDER BY seq) AS n
          FROM @scan WHERE in_body = 1 AND body_format IN (2, 3)) x
    WHERE x.n = 129;
    IF @cut IS NULL OR @cut_render < @cut SET @cut = @cut_render;
    UPDATE s SET body_bytes = ISNULL(DATALENGTH(DECOMPRESS(b.body)), 0)
    FROM @scan s
    JOIN conversation_content.interaction_bodies b ON b.interaction_id = s.interaction_id
       AND (b.capture_version IS NULL OR b.capture_version <= @capture_version)
    WHERE s.seq > @scanned AND (@cut IS NULL OR s.seq < @cut)
      AND s.in_body = 1 AND s.body_format IN (2, 3)
    OPTION (RECOMPILE);
   END;
   -- Limit the matching originals to 16 MB per page, except that the first candidate is returned whole.
   -- The candidate stream budgets every returned body by its decompressed UTF-16 length. Direct SQL retains
   -- its existing estimate from char_count and charges only the matches up to the first SQL-certain hit.
   SET @cut_size = NULL;
   IF @candidate_stream = 1
    SELECT @cut_size = MIN(x.seq)
    FROM (SELECT seq, ROW_NUMBER() OVER (ORDER BY seq) AS n,
           SUM(body_bytes) OVER (ORDER BY seq ROWS UNBOUNDED PRECEDING) AS running
          FROM @scan WHERE matched = 1 AND (@cut IS NULL OR seq < @cut)) x
    WHERE x.n > 1 AND x.running > 16000000;
   ELSE
    SELECT @cut_size = MIN(x.seq)
    FROM (SELECT y.seq, ROW_NUMBER() OVER (ORDER BY y.seq) AS n,
           SUM(y.body_bytes) OVER (ORDER BY y.seq ROWS UNBOUNDED PRECEDING) AS running
          FROM (SELECT seq, body_bytes,
                 MAX(CAST(certain AS tinyint)) OVER (PARTITION BY session_id ORDER BY seq
                  ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS certain_before
                FROM @scan WHERE matched = 1) y
          WHERE ISNULL(y.certain_before, 0) = 0) x
    WHERE x.n > 1 AND x.running > 16000000;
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
  IF @candidate_stream = 0
   UPDATE s SET matched = 0
   FROM @scan s
   WHERE s.matched = 1
    AND EXISTS (SELECT 1 FROM @scan e WHERE e.session_id = s.session_id AND e.seq < s.seq AND e.matched = 1 AND e.certain = 1);
  INSERT @listed (seq, session_id)
  SELECT MIN(seq), session_id FROM @scan WHERE matched = 1 GROUP BY session_id;

  IF @candidate_stream = 0 AND @after_created_utc IS NOT NULL
  BEGIN
   -- Keep the raw page cut and resume key. Only the selected sessions need a prefix seek, and a duplicate-only
   -- page still advances. The incoming cursor key was already consumed, even when it shares a timestamp.
   DECLARE @prefix_from datetime = CASE WHEN @after_created_utc > @from THEN @after_created_utc ELSE @from END;
   DELETE l
   FROM @listed l
   CROSS APPLY (
    SELECT TOP (1) i.id
    FROM dbo.copilot_interactions i
    CROSS APPLY (SELECT i.id) k(interaction_id)
    CROSS APPLY (
    SELECT b.content_format AS body_format,
     CASE WHEN @candidate_stream = 1 THEN ISNULL(DATALENGTH(t.txt), 0)
          ELSE CAST(ISNULL(b.char_count, 0) AS bigint) * 2 END AS body_bytes,
     CASE WHEN b.interaction_id IS NULL OR probe.rejected = 1 THEN 0
          WHEN @render_candidates = 1 AND b.content_format IN (2, 3) THEN 1
          WHEN CHARINDEX(@needle, t.txt) > 0 THEN 1
          WHEN b.content_format = 1 THEN 0
          WHEN CHARINDEX(@needle_html, t.txt) > 0 THEN 1
          WHEN b.content_format <> 3 THEN 0
          WHEN CHARINDEX(@needle_json, t.txt) > 0 OR CHARINDEX(@needle_json2, t.txt) > 0
               OR CHARINDEX(@needle_u2, t.txt) > 0 THEN 1
          ELSE 0 END AS in_body,
     CASE WHEN r.outcome = 1 AND CHARINDEX(@needle, r.summary COLLATE Latin1_General_100_CI_AI) > 0 THEN 1 ELSE 0 END AS in_summary
    FROM (SELECT k.interaction_id AS interaction_id) held
    LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = held.interaction_id AND (b.capture_version IS NULL OR b.capture_version <= @capture_version)

    OUTER APPLY (SELECT CASE WHEN @g1 IS NOT NULL AND DATALENGTH(b.search_filter_v1) = 256 AND
      ((CONVERT(int, SUBSTRING(b.search_filter_v1, @g1 / 8 + 1, 1)) & POWER(2, @g1 % 8)) = 0
       OR (CONVERT(int, SUBSTRING(b.search_filter_v1, @g2 / 8 + 1, 1)) & POWER(2, @g2 % 8)) = 0
       OR (CONVERT(int, SUBSTRING(b.search_filter_v1, @g3 / 8 + 1, 1)) & POWER(2, @g3 % 8)) = 0
       OR (CONVERT(int, SUBSTRING(b.search_filter_v1, @g4 / 8 + 1, 1)) & POWER(2, @g4 % 8)) = 0)
      THEN 1 ELSE 0 END AS rejected) probe
    OUTER APPLY (SELECT CASE WHEN probe.rejected = 0 AND (@render_candidates = 0 OR b.content_format NOT IN (2, 3))
       THEN CAST(DECOMPRESS(b.body) AS nvarchar(max)) COLLATE Latin1_General_100_CI_AI END AS txt) t
    LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = held.interaction_id AND (r.capture_version IS NULL OR r.capture_version <= @capture_version)) m
    WHERE i.session_id = l.session_id AND i.created_utc >= @prefix_from AND i.created_utc < @to_utc
     AND (i.created_utc > @after_created_utc OR (i.created_utc = @after_created_utc AND i.id >= @after_interaction_id))
     AND (@user_id IS NULL OR i.user_id = @user_id)
     AND (@app IS NULL OR i.app_class_id = @filter_app_id)
     AND (m.in_body = 1 OR m.in_summary = 1)
    ORDER BY i.created_utc DESC, i.id DESC) prior
   OPTION (RECOMPILE);
  END;
 END;

 DECLARE @threads TABLE (session_id int NOT NULL PRIMARY KEY, listed_created_utc datetime NOT NULL,
  listed_interaction_id bigint NOT NULL, user_id int NULL, thread_started_utc datetime NULL, first_created_utc datetime NULL,
  last_created_utc datetime NULL, message_count int NOT NULL DEFAULT (0), prompt_count int NOT NULL DEFAULT (0),
  app_class nvarchar(100) NULL, preview_interaction_id bigint NULL, preview_kind tinyint NULL, preview_format tinyint NULL,
  preview_text nvarchar(max) NULL, preview_summary nvarchar(1000) NULL, preview_omitted bit NOT NULL DEFAULT (0));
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
   AND (EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = i.id AND (b.capture_version IS NULL OR b.capture_version <= @capture_version))
        OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = i.id AND (r.capture_version IS NULL OR r.capture_version <= @capture_version)))) x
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
                               LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = i.id AND (b.capture_version IS NULL OR b.capture_version <= @capture_version)
                               WHERE i.session_id = t.session_id AND i.created_utc >= @retained_from
                                AND (b.interaction_id IS NOT NULL
                                     OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = i.id AND (r.capture_version IS NULL OR r.capture_version <= @capture_version)))
                               ORDER BY CASE WHEN ty.name = N'userPrompt' AND b.interaction_id IS NOT NULL THEN 0 ELSE 1 END,
                                i.created_utc, i.id)
 FROM @threads t
 OPTION (RECOMPILE);
 -- Plain text can be cut; omit rather than cut a large structured original, so SQL does not transfer it for display.
 UPDATE t
 SET preview_kind = CAST(CASE ty.name WHEN N'userPrompt' THEN 1 ELSE 2 END AS tinyint), preview_format = b.content_format,
     preview_text = CASE WHEN b.content_format = 1 THEN LEFT(p.txt, 2000)
                         WHEN DATALENGTH(p.txt) <= 16384 THEN p.txt END,
     preview_summary = r.summary,
     preview_omitted = CASE WHEN b.content_format <> 1 AND (b.char_count > 8192 OR DATALENGTH(p.txt) > 16384) THEN 1 ELSE 0 END
 FROM @threads t
 JOIN dbo.copilot_interactions i ON i.id = t.preview_interaction_id
 LEFT JOIN dbo.copilot_interaction_types ty ON ty.id = i.interaction_type_id
 LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = t.preview_interaction_id AND (b.capture_version IS NULL OR b.capture_version <= @capture_version)
 LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = t.preview_interaction_id AND r.outcome = 1 AND (r.capture_version IS NULL OR r.capture_version <= @capture_version)
 OUTER APPLY (SELECT CASE WHEN b.content_format = 1 OR b.char_count <= 8192 THEN CAST(DECOMPRESS(b.body) AS nvarchar(max)) END AS txt) p;

 -- An app-only search also returns the message that qualified the thread, not its unrelated opening.
 IF @needle IS NULL AND @app IS NOT NULL
  UPDATE s SET matched = 1,
   in_body = CASE WHEN b.interaction_id IS NOT NULL THEN 1 ELSE 0 END,
   in_summary = CASE WHEN r.outcome = 1 THEN 1 ELSE 0 END,
   certain = 1
  FROM @scan s
  JOIN @threads t ON t.listed_interaction_id = s.interaction_id
  LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = s.interaction_id AND (b.capture_version IS NULL OR b.capture_version <= @capture_version)
  LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = s.interaction_id AND (r.capture_version IS NULL OR r.capture_version <= @capture_version);

 DECLARE @candidate_turns TABLE (interaction_id bigint NOT NULL PRIMARY KEY, turn int NULL);
 IF @candidate_stream = 1 AND @needle IS NOT NULL
 BEGIN
  -- The stream can now have many candidates from one thread. Number its prompt turns in one pass, rather than
  -- seeking and counting from the start for every matching row. This is thread metadata, not just retained prompts.
  DECLARE @prompt_type_id int = (SELECT id FROM dbo.copilot_interaction_types WHERE name = N'userPrompt');
  INSERT @candidate_turns (interaction_id, turn)
  SELECT n.id, NULLIF(n.turn, 0)
  FROM @threads t
  CROSS APPLY (
   SELECT j.id, SUM(CASE WHEN j.interaction_type_id = @prompt_type_id THEN 1 ELSE 0 END)
      OVER (ORDER BY j.created_utc, j.id ROWS UNBOUNDED PRECEDING) AS turn
   FROM dbo.copilot_interactions j
   WHERE j.session_id = t.session_id AND j.created_utc <= t.listed_created_utc
     AND (j.created_utc < t.listed_created_utc OR j.id <= t.listed_interaction_id)) n
  JOIN @scan s ON s.interaction_id = n.id AND s.matched = 1
  OPTION (RECOMPILE);
 END;

 DECLARE @matches TABLE (seq int NOT NULL PRIMARY KEY, session_id int NOT NULL, interaction_id bigint NOT NULL,
  created_utc datetime NOT NULL, interaction_kind tinyint NOT NULL, turn int NULL, body_format tinyint NULL,
  body_text nvarchar(max) NULL, summary_text nvarchar(1000) NULL, in_body bit NOT NULL, in_summary bit NOT NULL,
  certain bit NOT NULL, preview_omitted bit NOT NULL);
 -- turn is the number of prompts in the thread up to and including the message, as read_thread numbers them.
 INSERT @matches (seq, session_id, interaction_id, created_utc, interaction_kind, turn, body_format, body_text,
  summary_text, in_body, in_summary, certain, preview_omitted)
 SELECT s.seq, s.session_id, s.interaction_id, s.created_utc,
  CAST(CASE ty.name WHEN N'userPrompt' THEN 1 ELSE 2 END AS tinyint),
  CASE WHEN @candidate_stream = 1 AND @needle IS NOT NULL THEN candidate_turn.turn
  ELSE (SELECT NULLIF(COUNT(*), 0) FROM dbo.copilot_interactions j
   JOIN dbo.copilot_interaction_types jt ON jt.id = j.interaction_type_id
   WHERE j.session_id = s.session_id AND jt.name = N'userPrompt'
    AND (j.created_utc < s.created_utc OR (j.created_utc = s.created_utc AND j.id <= s.interaction_id))) END,
  b.content_format,
  CASE WHEN @needle IS NULL AND b.content_format = 1 THEN LEFT(p.txt, 2000)
       WHEN @needle IS NOT NULL OR DATALENGTH(p.txt) <= 16384 THEN p.txt END,
  CASE WHEN s.in_summary = 1 THEN r.summary END,
  s.in_body, s.in_summary, s.certain,
  CASE WHEN @needle IS NULL AND s.in_body = 1 AND b.content_format <> 1
        AND (b.char_count > 8192 OR DATALENGTH(p.txt) > 16384) THEN 1 ELSE 0 END
 FROM @scan s
 JOIN @threads t ON t.session_id = s.session_id
 JOIN dbo.copilot_interactions i ON i.id = s.interaction_id
 LEFT JOIN @candidate_turns candidate_turn ON candidate_turn.interaction_id = s.interaction_id
 LEFT JOIN dbo.copilot_interaction_types ty ON ty.id = i.interaction_type_id
 LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = s.interaction_id AND (b.capture_version IS NULL OR b.capture_version <= @capture_version)
 LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = s.interaction_id AND r.outcome = 1 AND (r.capture_version IS NULL OR r.capture_version <= @capture_version)
 OUTER APPLY (SELECT CASE WHEN s.in_body = 1 AND (@needle IS NOT NULL OR b.content_format = 1 OR b.char_count <= 8192)
                          THEN CAST(DECOMPRESS(b.body) AS nvarchar(max)) END AS txt) p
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
  preview_summary, preview_omitted
 FROM @threads
 ORDER BY listed_created_utc DESC, listed_interaction_id DESC;
 SELECT m.session_id, m.interaction_id, m.created_utc, m.interaction_kind, m.turn, m.body_format, m.body_text, m.summary_text,
  m.in_body, m.in_summary, m.certain, a.name AS message_app_class, m.preview_omitted
 FROM @matches m
 LEFT JOIN dbo.copilot_interactions i ON i.id = m.interaction_id
 LEFT JOIN dbo.copilot_interaction_app_classes a ON a.id = i.app_class_id
 ORDER BY m.seq;

 -- Only retained messages with content contribute app badges, including messages outside the search period.
 SELECT DISTINCT t.session_id, a.name AS app_class
 FROM @threads t
 JOIN dbo.copilot_interactions i ON i.session_id = t.session_id
 LEFT JOIN dbo.copilot_interaction_app_classes a ON a.id = i.app_class_id
 WHERE i.created_utc >= @retained_from
  AND (EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = i.id AND (b.capture_version IS NULL OR b.capture_version <= @capture_version))
       OR EXISTS (SELECT 1 FROM conversation_content.response_summaries r WHERE r.interaction_id = i.id AND (r.capture_version IS NULL OR r.capture_version <= @capture_version)))
 ORDER BY t.session_id, a.name
 OPTION (RECOMPILE);
 SELECT @capture_version AS capture_version;
END;
GO

CREATE OR ALTER PROCEDURE conversation_content.validate_install
AS
BEGIN
 -- Checks that the conversation_content store is complete and has the shape this release expects: the schema
 -- owner, the roles, the DENY to public, every column of every table and table type (with the precision and scale
 -- of every date and time column), the indexes, the three
 -- cascading foreign keys, every procedure and every grant. The upgrade runs it last and is not recorded as applied unless it
 -- passes. It reads only metadata, so run it as dbo or a member of db_owner, who can see all of it.
 SET NOCOUNT ON;
 DECLARE @problems nvarchar(max) = N'', @first nvarchar(600), @count int;
 IF NOT EXISTS (SELECT 1 FROM sys.schemas s JOIN sys.database_principals p ON p.principal_id = s.principal_id
                WHERE s.name = N'conversation_content' AND p.name = N'conversation_content_owner'
                AND p.type = N'S' AND p.authentication_type = 0)
  SET @problems += N' The schema conversation_content is not owned by conversation_content_owner, a user without login.';
 IF (SELECT COUNT(*) FROM sys.database_principals WHERE type = N'R'
     AND name IN (N'conversation_content_reader', N'conversation_content_auditor', N'conversation_content_service')) <> 3
  SET @problems += N' A database role is missing: conversation_content_reader, conversation_content_auditor and conversation_content_service must all exist.';
 IF (SELECT COUNT(*) FROM sys.database_permissions WHERE class = 3 AND major_id = SCHEMA_ID(N'conversation_content')
     AND grantee_principal_id = 0 AND state = 'D' AND permission_name IN (N'SELECT', N'INSERT', N'UPDATE', N'DELETE')) <> 4
  SET @problems += N' SELECT, INSERT, UPDATE and DELETE on the schema conversation_content are not all denied to public.';

 DECLARE @expected TABLE (object_name sysname NOT NULL, column_name sysname NOT NULL, type_name sysname NOT NULL,
  max_length smallint NOT NULL, is_nullable bit NOT NULL, precision tinyint NULL, scale tinyint NULL,
  PRIMARY KEY (object_name, column_name));
 INSERT @expected (object_name, column_name, type_name, max_length, is_nullable, precision, scale) VALUES
  (N'capture_state', N'singleton', N'tinyint', 1, 0, NULL, NULL),
  (N'capture_state', N'full_capture_enabled', N'bit', 1, 0, NULL, NULL),
  (N'capture_state', N'summaries_enabled', N'bit', 1, 0, NULL, NULL),
  (N'capture_state', N'retention_days', N'int', 4, 0, NULL, NULL), (N'capture_state', N'capture_version', N'bigint', 8, 1, NULL, NULL), (N'interaction_bodies', N'search_filter_v1', N'varbinary', 256, 1, NULL, NULL),
  (N'search_filter_list', N'interaction_id', N'bigint', 8, 0, NULL, NULL),
  (N'search_filter_list', N'bits', N'binary', 256, 0, NULL, NULL),
  (N'interaction_bodies', N'capture_version', N'bigint', 8, 1, NULL, NULL), (N'response_summaries', N'capture_version', N'bigint', 8, 1, NULL, NULL),
  (N'capture_state', N'full_capture_since_utc', N'datetime2', 8, 1, 27, 7),
  (N'capture_state', N'summaries_since_utc', N'datetime2', 8, 1, 27, 7),
  (N'capture_state', N'summary_model_deployment', N'nvarchar', 256, 1, NULL, NULL),
  (N'capture_state', N'audit_retention_days', N'int', 4, 1, NULL, NULL),
  (N'capture_state', N'last_cycle_utc', N'datetime2', 8, 1, 27, 7),
  (N'capture_state', N'covered_from_utc', N'datetime2', 8, 1, 27, 7),
  (N'capture_state', N'last_expiry_utc', N'datetime2', 6, 1, 19, 0),
  (N'capture_state', N'last_audit_expiry_utc', N'datetime2', 6, 1, 19, 0),
  (N'capture_state', N'failed_bodies', N'bigint', 8, 0, NULL, NULL),
  (N'capture_state', N'failed_summaries', N'bigint', 8, 0, NULL, NULL),
  (N'capture_state', N'last_capture_failure_utc', N'datetime2', 6, 1, 19, 0),
  (N'capture_state', N'content_lost_before_utc', N'datetime2', 8, 1, 27, 7),
  (N'interaction_bodies', N'interaction_id', N'bigint', 8, 0, NULL, NULL),
  (N'interaction_bodies', N'created_utc', N'datetime', 8, 0, 23, 3),
  (N'interaction_bodies', N'kind', N'tinyint', 1, 0, NULL, NULL),
  (N'interaction_bodies', N'content_format', N'tinyint', 1, 0, NULL, NULL),
  (N'interaction_bodies', N'char_count', N'int', 4, 0, NULL, NULL),
  (N'interaction_bodies', N'body', N'varbinary', -1, 0, NULL, NULL),
  (N'interaction_bodies', N'captured_utc', N'datetime2', 6, 0, 19, 0),
  (N'response_summaries', N'interaction_id', N'bigint', 8, 0, NULL, NULL),
  (N'response_summaries', N'created_utc', N'datetime', 8, 0, 23, 3),
  (N'response_summaries', N'outcome', N'tinyint', 1, 0, NULL, NULL),
  (N'response_summaries', N'summary', N'nvarchar', 2000, 1, NULL, NULL),
  (N'response_summaries', N'model_deployment', N'nvarchar', 256, 0, NULL, NULL),
  (N'response_summaries', N'summarised_utc', N'datetime2', 6, 0, 19, 0),
  (N'capture_gaps', N'id', N'bigint', 8, 0, NULL, NULL),
  (N'capture_gaps', N'recorded_utc', N'datetime2', 6, 0, 19, 0),
  (N'capture_gaps', N'content_kind', N'tinyint', 1, 0, NULL, NULL),
  (N'capture_gaps', N'reason', N'tinyint', 1, 0, NULL, NULL),
  (N'capture_gaps', N'items', N'int', 4, 0, NULL, NULL),
  (N'capture_gaps', N'oldest_created_utc', N'datetime', 8, 0, 23, 3),
  (N'capture_gaps', N'newest_created_utc', N'datetime', 8, 0, 23, 3),
  (N'read_audit', N'id', N'bigint', 8, 0, NULL, NULL),
  (N'read_audit', N'requested_utc', N'datetime2', 7, 0, 23, 3),
  (N'read_audit', N'access_path', N'tinyint', 1, 0, NULL, NULL),
  (N'read_audit', N'original_login', N'nvarchar', 512, 0, NULL, NULL),
  (N'read_audit', N'database_user', N'nvarchar', 512, 0, NULL, NULL),
  (N'read_audit', N'asserted_user_upn', N'nvarchar', 512, 1, NULL, NULL),
  (N'read_audit', N'asserted_user_object_id', N'uniqueidentifier', 16, 1, NULL, NULL),
  (N'read_audit', N'client_app', N'nvarchar', 512, 1, NULL, NULL),
  (N'read_audit', N'client_host', N'nvarchar', 512, 1, NULL, NULL),
  (N'read_audit', N'reason_code', N'tinyint', 1, 0, NULL, NULL),
  (N'read_audit', N'case_reference', N'nvarchar', 200, 1, NULL, NULL),
  (N'read_audit', N'scope_user_id', N'int', 4, 1, NULL, NULL),
  (N'read_audit', N'scope_from_utc', N'datetime', 8, 0, 23, 3),
  (N'read_audit', N'scope_to_utc', N'datetime', 8, 0, 23, 3),
  (N'read_audit', N'kinds', N'tinyint', 1, 0, NULL, NULL),
  (N'read_audit', N'max_rows', N'int', 4, 0, NULL, NULL),
  (N'read_audit', N'cursor_in_created_utc', N'datetime', 8, 1, 23, 3),
  (N'read_audit', N'cursor_in_interaction_id', N'bigint', 8, 1, NULL, NULL),
  (N'read_audit', N'materialized_utc', N'datetime2', 7, 1, 23, 3),
  (N'read_audit', N'rows_materialized', N'int', 4, 1, NULL, NULL),
  (N'read_audit', N'content_items_materialized', N'int', 4, 1, NULL, NULL),
  (N'read_audit', N'cursor_out_created_utc', N'datetime', 8, 1, 23, 3),
  (N'read_audit', N'cursor_out_interaction_id', N'bigint', 8, 1, NULL, NULL),
  (N'read_audit', N'read_kind', N'tinyint', 1, 1, NULL, NULL),
  (N'read_audit', N'scope_session_id', N'int', 4, 1, NULL, NULL),
  (N'read_audit', N'search_text', N'nvarchar', 200, 1, NULL, NULL),
  (N'user_reads', N'user_id', N'int', 4, 0, NULL, NULL),
  (N'user_reads', N'read_from_utc', N'datetime2', 8, 0, 27, 7),
  (N'user_reads', N'read_to_utc', N'datetime2', 8, 0, 27, 7),
  (N'interaction_body_list', N'interaction_id', N'bigint', 8, 0, NULL, NULL),
  (N'interaction_body_list', N'graph_created_utc', N'datetime2', 8, 0, 27, 7),
  (N'interaction_body_list', N'content_format', N'tinyint', 1, 0, NULL, NULL),
  (N'interaction_body_list', N'char_count', N'int', 4, 0, NULL, NULL),
  (N'interaction_body_list', N'body', N'varbinary', -1, 0, NULL, NULL),
  (N'response_summary_list', N'interaction_id', N'bigint', 8, 0, NULL, NULL),
  (N'response_summary_list', N'graph_created_utc', N'datetime2', 8, 0, 27, 7),
  (N'response_summary_list', N'outcome', N'tinyint', 1, 0, NULL, NULL),
  (N'response_summary_list', N'summary', N'nvarchar', 2000, 1, NULL, NULL),
  (N'response_summary_list', N'model_deployment', N'nvarchar', 256, 0, NULL, NULL),
  (N'user_read_list', N'user_id', N'int', 4, 0, NULL, NULL),
  (N'user_read_list', N'window_from_utc', N'datetime2', 8, 0, 27, 7),
  (N'user_read_list', N'read_to_utc', N'datetime2', 8, 0, 27, 7),
  (N'interaction_id_list', N'interaction_id', N'bigint', 8, 0, NULL, NULL),
  (N'interaction_id_list', N'graph_created_utc', N'datetime2', 8, 0, 27, 7);
 DECLARE @actual TABLE (object_name sysname NOT NULL, column_name sysname NOT NULL, type_name sysname NOT NULL,
  max_length smallint NOT NULL, is_nullable bit NOT NULL, precision tinyint NULL, scale tinyint NULL);
 INSERT @actual (object_name, column_name, type_name, max_length, is_nullable, precision, scale)
 SELECT o.name, c.name, ty.name, c.max_length, c.is_nullable,
  CASE WHEN ty.name IN (N'datetime2', N'datetime', N'time', N'datetimeoffset') THEN c.precision END,
  CASE WHEN ty.name IN (N'datetime2', N'datetime', N'time', N'datetimeoffset') THEN c.scale END
 FROM sys.objects o
 JOIN sys.columns c ON c.object_id = o.object_id
 JOIN sys.types ty ON ty.user_type_id = c.user_type_id
 WHERE o.schema_id = SCHEMA_ID(N'conversation_content') AND o.type = N'U'
 UNION ALL
 SELECT tt.name, c.name, ty.name, c.max_length, c.is_nullable,
  CASE WHEN ty.name IN (N'datetime2', N'datetime', N'time', N'datetimeoffset') THEN c.precision END,
  CASE WHEN ty.name IN (N'datetime2', N'datetime', N'time', N'datetimeoffset') THEN c.scale END
 FROM sys.table_types tt
 JOIN sys.columns c ON c.object_id = tt.type_table_object_id
 JOIN sys.types ty ON ty.user_type_id = c.user_type_id
 WHERE tt.schema_id = SCHEMA_ID(N'conversation_content');
 DECLARE @drift TABLE (object_name sysname NOT NULL, column_name sysname NOT NULL, problem nvarchar(40) NOT NULL);
 INSERT @drift (object_name, column_name, problem)
 SELECT d.object_name, d.column_name, N'is missing or has the wrong type'
 FROM (SELECT object_name, column_name, type_name, max_length, is_nullable, precision, scale FROM @expected
       EXCEPT SELECT object_name, column_name, type_name, max_length, is_nullable, precision, scale FROM @actual) d
 UNION ALL
 SELECT d.object_name, d.column_name, N'is not expected'
 FROM (SELECT object_name, column_name FROM @actual EXCEPT SELECT object_name, column_name FROM @expected) d;
 SELECT @count = COUNT(*) FROM @drift;
 IF @count > 0
 BEGIN
  SELECT TOP (1) @first = N'conversation_content.' + object_name + N'.' + column_name + N' ' + problem
  FROM @drift ORDER BY object_name, column_name;
  SET @problems += N' ' + CAST(@count AS nvarchar(10))
   + N' column(s) of the tables and table types do not have the expected name, type, length, precision, scale or nullability, starting with '
   + @first + N'. A table with the wrong shape must be renamed or dropped before the upgrade can create it.';
 END;

 IF (SELECT COUNT(*) FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id
     WHERE o.schema_id = SCHEMA_ID(N'conversation_content') AND i.name IN (
      N'PK_conversation_content_capture_state', N'PK_conversation_content_interaction_bodies',
      N'IX_conversation_content_interaction_bodies_created_utc', N'PK_conversation_content_response_summaries',
      N'IX_conversation_content_response_summaries_created_utc', N'PK_conversation_content_capture_gaps',
      N'IX_conversation_content_capture_gaps_newest_created_utc', N'PK_conversation_content_read_audit',
      N'IX_conversation_content_read_audit_requested_utc', N'PK_conversation_content_user_reads')) <> 10
  SET @problems += N' A primary key or index of the conversation_content tables is missing.';

 IF (SELECT COUNT(DISTINCT fk.parent_object_id)
     FROM sys.foreign_keys fk
     JOIN sys.foreign_key_columns fc ON fc.constraint_object_id = fk.object_id
     WHERE fk.parent_object_id IN (OBJECT_ID(N'conversation_content.interaction_bodies'),
                                   OBJECT_ID(N'conversation_content.response_summaries'))
      AND fk.referenced_object_id = OBJECT_ID(N'dbo.copilot_interactions')
      AND fk.delete_referential_action = 1 AND fk.is_disabled = 0
      AND COL_NAME(fc.parent_object_id, fc.parent_column_id) = N'interaction_id'
      AND COL_NAME(fc.referenced_object_id, fc.referenced_column_id) = N'id') <> 2
  SET @problems += N' interaction_bodies and response_summaries must each have an enabled foreign key on interaction_id to dbo.copilot_interactions (id) with ON DELETE CASCADE; without it, deleting an interaction or purging a user leaves its content behind.';
 IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys fk
     JOIN sys.foreign_key_columns fc ON fc.constraint_object_id = fk.object_id
     WHERE fk.parent_object_id = OBJECT_ID(N'conversation_content.user_reads')
      AND fk.referenced_object_id = OBJECT_ID(N'dbo.copilot_interaction_user_watermarks')
      AND fk.delete_referential_action = 1 AND fk.is_disabled = 0
      AND COL_NAME(fc.parent_object_id, fc.parent_column_id) = N'user_id'
      AND COL_NAME(fc.referenced_object_id, fc.referenced_column_id) = N'user_id')
  SET @problems += N' user_reads must have an enabled foreign key on user_id to dbo.copilot_interaction_user_watermarks (user_id) with ON DELETE CASCADE; without it, purging a user leaves behind the record that their conversations were read.';

 DECLARE @procedures TABLE (name sysname NOT NULL PRIMARY KEY);
 INSERT @procedures (name) VALUES (N'record_capture_state'), (N'record_capture_pass'), (N'record_user_reads'),
  (N'capture_interaction_bodies'), (N'capture_response_summaries'), (N'record_capture_gap'), (N'read_conversations'), (N'expire_content'),
  (N'expire_access_audit'), (N'get_content_status'), (N'read_access_audit'), (N'find_uncaptured'), (N'validate_install'),
  (N'list_threads'), (N'read_thread');
 SET @first = NULL;
 SELECT TOP (1) @first = p.name FROM @procedures p
 WHERE OBJECT_ID(N'conversation_content.' + p.name, N'P') IS NULL ORDER BY p.name;
 IF @first IS NOT NULL
  SET @problems += N' The procedure conversation_content.' + @first + N' is missing.';

 DECLARE @grants TABLE (class tinyint NOT NULL, securable nvarchar(300) NOT NULL, grantee sysname NOT NULL,
  permission_name nvarchar(128) NOT NULL);
 INSERT @grants (class, securable, grantee, permission_name) VALUES
  (6, N'conversation_content.search_filter_list', N'conversation_content_service', N'EXECUTE'),
  (6, N'conversation_content.search_filter_list', N'conversation_content_service', N'REFERENCES'),
  (1, N'conversation_content.read_conversations', N'conversation_content_reader', N'EXECUTE'),
  (1, N'conversation_content.get_content_status', N'conversation_content_reader', N'EXECUTE'),
  (1, N'dbo.copilot_interactions', N'conversation_content_reader', N'SELECT'),
  (1, N'dbo.copilot_interaction_types', N'conversation_content_reader', N'SELECT'),
  (1, N'dbo.copilot_interaction_sessions', N'conversation_content_reader', N'SELECT'),
  (1, N'dbo.copilot_interaction_app_classes', N'conversation_content_reader', N'SELECT'),
  (1, N'conversation_content.list_threads', N'conversation_content_reader', N'EXECUTE'),
  (1, N'conversation_content.read_thread', N'conversation_content_reader', N'EXECUTE'),
  (1, N'conversation_content.read_access_audit', N'conversation_content_auditor', N'EXECUTE'),
  (1, N'conversation_content.get_content_status', N'conversation_content_auditor', N'EXECUTE'),
  (1, N'conversation_content.record_capture_state', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.record_capture_pass', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.record_user_reads', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.capture_interaction_bodies', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.capture_response_summaries', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.record_capture_gap', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.find_uncaptured', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.read_conversations', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.expire_content', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.expire_access_audit', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.get_content_status', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.read_access_audit', N'conversation_content_service', N'EXECUTE'),
  (1, N'dbo.copilot_interactions', N'conversation_content_service', N'SELECT'),
  (1, N'dbo.copilot_interaction_types', N'conversation_content_service', N'SELECT'),
  (1, N'dbo.copilot_interaction_sessions', N'conversation_content_service', N'SELECT'),
  (1, N'dbo.copilot_interaction_app_classes', N'conversation_content_service', N'SELECT'),
  (1, N'conversation_content.list_threads', N'conversation_content_service', N'EXECUTE'),
  (1, N'conversation_content.read_thread', N'conversation_content_service', N'EXECUTE'),
  (6, N'conversation_content.interaction_body_list', N'conversation_content_service', N'EXECUTE'),
  (6, N'conversation_content.response_summary_list', N'conversation_content_service', N'EXECUTE'),
  (6, N'conversation_content.user_read_list', N'conversation_content_service', N'EXECUTE'),
  (6, N'conversation_content.interaction_id_list', N'conversation_content_service', N'EXECUTE');
 SET @first = NULL;
 SELECT TOP (1) @first = g.permission_name + N' on ' + g.securable + N' to ' + g.grantee
 FROM @grants g
 WHERE NOT EXISTS (SELECT 1 FROM sys.database_permissions p
                   WHERE p.class = g.class AND p.minor_id = 0 AND p.state IN ('G', 'W')
                   AND p.major_id = CASE g.class WHEN 6 THEN TYPE_ID(g.securable) ELSE OBJECT_ID(g.securable) END
                   AND p.grantee_principal_id = DATABASE_PRINCIPAL_ID(g.grantee)
                   AND p.permission_name COLLATE DATABASE_DEFAULT = g.permission_name)
 ORDER BY g.grantee, g.securable;
 IF @first IS NOT NULL
  SET @problems += N' A grant is missing, starting with ' + @first + N'.';

 IF LEN(@problems) > 0
 BEGIN
  DECLARE @message nvarchar(2048) = LEFT(N'FilterConversationSearch: NOT finished - the conversation_content store failed validation, so the upgrade is not recorded as applied.'
   + @problems + N' Run this upgrade again as dbo or a member of db_owner: it repairs its own procedures and types. If a grant is missing, run the 202612141500001_AddConversationThreads manual script again. If a table, key or procedure of the conversation content store itself is missing, run the 202612041500001_AddCopilotConversationContent manual script again. After either, run every later conversation script again in order, this one last: an older script puts older procedures back.', 2048);
  THROW 51190, @message, 1;
 END;
END;
GO

IF ISNULL(CHARINDEX(N'Search filter contract v1.', OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.list_threads'))), 0) = 0
 OR ISNULL(CHARINDEX(N'search_filter_v1', OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.capture_interaction_bodies'))), 0) = 0
 OR ISNULL(CHARINDEX(N'search_filter_v1', OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.validate_install'))), 0) = 0
 THROW 51240, N'FilterConversationSearch: NOT stamped - incomplete procedure upgrade.', 1;
EXEC conversation_content.validate_install;

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
 WHERE MigrationId = N'202612282000001_FilterConversationSearch' AND ContextKey = N'Common.Entities.Migrations.Configuration')
 INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
 SELECT N'202612282000001_FilterConversationSearch', ContextKey, Model, ProductVersion
 FROM dbo.__MigrationHistory
 WHERE MigrationId = N'202612281700001_IndexCopilotPromptSentiment' AND ContextKey = N'Common.Entities.Migrations.Configuration';
GO
SET NOEXEC OFF;
GO
