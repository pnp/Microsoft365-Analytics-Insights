/* =====================================================================================================
   MANUAL SQL UPGRADE SCRIPT
   Migration: 202612141500001_AddConversationThreads
   Predecessor: 202612041500001_AddCopilotConversationContent
   =====================================================================================================
   For operators / DBAs who upgrade the Analytics database BY HAND instead of running the installer. It
   applies the migration's SQL verbatim (AddConversationThreads.Up_Security_Sql, Up_AuditColumns_Sql,
   one batch per procedure, Up_Grants_Sql and Up_Validate_Sql), then stamps __MigrationHistory so EF
   (DatabaseUpgrader / MigrateDatabaseToLatestVersion) and the web app Health page treat it as applied.

   WHAT IT DOES
     Adds conversation threads to the conversation content store. conversation_content.list_threads
     lists threads (Copilot sessions) and searches their prompts, responses and response summaries;
     conversation_content.read_thread reads one thread. Both are governed like read_conversations: the
     same roles, the same refusals, an access-audit row committed before anything is read, and the same
     retention. Three nullable columns on conversation_content.read_audit record what kind of read it was
     (read_kind), the thread read (scope_session_id) and the text searched for (search_text). It also
     replaces read_access_audit, which returns the new columns, and validate_install, which checks them,
     and grants the reader and service roles EXECUTE on the new procedures and SELECT on
     dbo.copilot_interaction_app_classes, the app each thread was held in.

   CLASSIFICATION AND UPGRADE TIME
     Purely additive. Adding a nullable column changes only metadata, whatever the size of read_audit, and
     no index is created or rebuilt, so the script takes seconds on any edition and needs no maintenance
     window. It is not performance-motivated, so there is no benchmark to run.

   RUN AS dbo OR AS A MEMBER OF db_owner
     Changing the conversation_content schema and granting on it needs CONTROL on the database. Run by
     anyone else it changes nothing and stops with "NOT stamped".

   RUN IT OUTSIDE A TRANSACTION
     Adding the columns takes a schema lock on read_audit, which every read of conversation content
     writes to. Inside a transaction that lock would be held until the transaction ended, and every read
     of conversation content would wait for it. The script refuses to run in one and changes nothing.

   RUN ORDER
     Run it after 202612041500001_AddCopilotConversationContent.manual.sql: it refuses, changing nothing,
     unless that migration is stamped in __MigrationHistory and its conversation_content store exists.

   RUNNING THE PREDECESSOR'S SCRIPT AGAIN
     Running 202612041500001_AddCopilotConversationContent.manual.sql again after this script puts back
     that migration's read_access_audit and validate_install, which do not know the new columns. Its last
     check then fails with "conversation_content.read_audit.read_kind is not expected ... A table with the
     wrong shape must be renamed or dropped" and "NOT stamped" (its row stays in __MigrationHistory). Do
     NOT rename or drop read_audit: it is the access audit. Run this script again instead; it puts back
     the current versions and passes. The installer never does this: EF does not re-run a migration it has
     recorded.

   REFUSED RUNS
     After a refusal SQL Server still compiles the batches it skips, so a refused run can also print
     errors such as "Invalid column name 'read_kind'" (or 'scope_session_id' or 'search_text'), from
     compiling procedures that use the columns a skipped batch would have added. Nothing has been
     changed: act on the FIRST error, then run the script again. If your client stopped at the refusal
     and kept the session, first run the script's last batch (from SET NOEXEC OFF; to the end) on its own
     in that session.

   ROLLBACK
     None automatic. The new columns hold the record of who searched for what, so no rollback drops them.
     Binaries older than this release ignore the columns and the procedures.

   SAFE TO RE-RUN
     Every step is guarded or idempotent. Re-running the script against an upgraded database keeps the
     audit and the stamp, and applies the procedures and grants again. Judge a re-run by its errors and
     exit code: "already stamped" says only that the row exists. A run that finished ends with "stamped
     __MigrationHistory." or "__MigrationHistory is already stamped; nothing to do.", in output that shows
     informational messages: both are severity 0, which the ODBC sqlcmd hides at -m 1 or any higher level.
   ===================================================================================================== */

SET NOCOUNT ON;
SET IMPLICIT_TRANSACTIONS OFF;
SET QUOTED_IDENTIFIER ON;

/* =====================================================================================================
   PRE-FLIGHT - runs BEFORE anything is changed.

   sqlcmd and SSMS do NOT stop at an error: they abandon the failing batch and carry on with the next
   one. SET NOEXEC ON is what makes a refusal real: every following batch is compiled but not executed,
   and the SET NOEXEC OFF at the very end of the script restores the session.

   The check for an open transaction is a batch of its own, which reads no table, so that a lock time-out
   compiling a batch that names a table cannot skip it. When it refuses, it also turns XACT_ABORT off, if
   it is on, and a lock time-out of -1 into 0, so that compiling the batches it skips can neither roll
   back nor deadlock the caller's transaction, and keeps what to put back in the session context, which
   the last batch, or else the next run's first batch, puts back. It is the same check as the one in
   202612041500001_AddCopilotConversationContent.manual.sql, whose header explains it in full.

   Every read of __MigrationHistory is WITH (READCOMMITTEDLOCK), whatever the session's isolation level,
   so that another session's unfinished stamp of the prerequisite never passes for one.
   ===================================================================================================== */
DECLARE @restore nvarchar(40) = CONVERT(nvarchar(40), SESSION_CONTEXT(N'AddConversationThreads.restore'));
IF @restore IS NOT NULL
BEGIN
    -- An earlier run refused a transaction in this session, and its client stopped before the last batch.
    EXEC sys.sp_set_session_context @key = N'AddConversationThreads.restore', @value = NULL;
    IF @restore LIKE N'%XACT_ABORT ON%' SET XACT_ABORT ON;
    IF @restore LIKE N'%LOCK_TIMEOUT -1%' AND @@LOCK_TIMEOUT = 0 SET LOCK_TIMEOUT -1;
END

IF @@TRANCOUNT > 0
BEGIN
    SET @restore = CONCAT(CASE WHEN (@@OPTIONS & 16384) = 16384 THEN N'SET XACT_ABORT ON; ' END,
                          CASE WHEN @@LOCK_TIMEOUT = -1 THEN N'SET LOCK_TIMEOUT -1;' END);
    SET XACT_ABORT OFF;
    IF @@LOCK_TIMEOUT = -1 SET LOCK_TIMEOUT 0;
    IF @restore <> N''
    BEGIN
        BEGIN TRY
            EXEC sys.sp_set_session_context @key = N'AddConversationThreads.restore', @value = @restore;
        END TRY
        BEGIN CATCH
            DECLARE @why nvarchar(2048) = ERROR_MESSAGE();
            RAISERROR('AddConversationThreads: this session''s settings could not be recorded for the script''s last batch to put back (%s). When the script ends, run this in the same session: %s', 16, 1, @why, @restore) WITH NOWAIT;
        END CATCH;
    END
    RAISERROR('AddConversationThreads: NOT stamped - run this script outside a transaction. This session has a transaction open (SELECT @@TRANCOUNT shows it), and adding the audit columns would hold a schema lock on conversation_content.read_audit until your transaction ended, so every read of conversation content would wait for it. Commit or roll back that transaction, then run the script again. Nothing has been changed. If your client stopped at this error, first run the script''s last batch (from SET NOEXEC OFF; to the end) on its own in this session: until then SQL Server skips almost everything you run in it, even a COMMIT. Running the whole script again there upgrades and stamps nothing, and an error compiling a batch it skips can stop your client before that last batch.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END
GO

IF OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
    RAISERROR('AddConversationThreads: NOT stamped - dbo.__MigrationHistory does not exist, so this does not look like an Analytics database. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId = N'202612041500001_AddCopilotConversationContent')
BEGIN
    RAISERROR('AddConversationThreads: NOT stamped - prerequisite migration 202612041500001_AddCopilotConversationContent is not stamped in __MigrationHistory. Run the manual scripts in migration-id order. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END

IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
BEGIN
    RAISERROR('AddConversationThreads: NOT stamped - this upgrade changes the conversation_content schema and grants on it, which needs CONTROL on the database. Run it as dbo or as a member of db_owner. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END

IF SCHEMA_ID(N'conversation_content') IS NULL OR OBJECT_ID(N'conversation_content.read_audit', N'U') IS NULL
BEGIN
    RAISERROR('AddConversationThreads: NOT stamped - the conversation_content store is not installed, although its migration may be stamped. Run 202612041500001_AddCopilotConversationContent.manual.sql again, then this script. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END
GO

-- AddConversationThreads.Up_Security_Sql
SET NOCOUNT ON;
IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
 THROW 51100, N'AddConversationThreads: NOT applied - adding the conversation thread procedures and their grants needs CONTROL on the database. Run the upgrade as dbo or as a member of db_owner. Nothing has been changed.', 1;
IF SCHEMA_ID(N'conversation_content') IS NULL OR OBJECT_ID(N'conversation_content.read_audit', N'U') IS NULL
 THROW 51100, N'AddConversationThreads: NOT applied - the conversation_content store is not installed. Apply 202612041500001_AddCopilotConversationContent first, then this upgrade. Nothing has been changed.', 1;
GO

-- AddConversationThreads.Up_AuditColumns_Sql
SET NOCOUNT ON;
-- What kind of read each access-audit row records: NULL for read_conversations, 1 for list_threads, 2 for read_thread.
-- scope_session_id is the thread read_thread read. search_text is the text a reader searched for, which can be words
-- from a conversation: like the rest of the audit, it is read only through read_access_audit and expires with its row.
-- Adding a nullable column changes only metadata, so no row is rewritten.
IF COL_LENGTH(N'conversation_content.read_audit', N'read_kind') IS NULL
 ALTER TABLE conversation_content.read_audit ADD read_kind tinyint NULL;
IF COL_LENGTH(N'conversation_content.read_audit', N'scope_session_id') IS NULL
 ALTER TABLE conversation_content.read_audit ADD scope_session_id int NULL;
IF COL_LENGTH(N'conversation_content.read_audit', N'search_text') IS NULL
 ALTER TABLE conversation_content.read_audit ADD search_text nvarchar(100) NULL;
GO

-- AddConversationThreads.ListThreads_Sql
CREATE OR ALTER PROCEDURE conversation_content.list_threads
 @reason_code tinyint,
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
 @scanned int = NULL OUTPUT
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
 -- The access-audit row, with the search text, is committed before anything is read, and completed with what was
 -- materialised before the rows leave. Retention and the content floor apply as in read_conversations.
 -- @reason_code: 1 investigation, 2 legal or eDiscovery, 3 compliance review, 4 request from the user, 5 other.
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
  RAISERROR(N'list_threads [51110]: call this outside a transaction, so that the access audit it writes is committed and cannot be rolled back. Nothing was read, and your transaction is unchanged.', 16, 1);
  RETURN 51110;
 END;
 SET XACT_ABORT ON;
 SET IMPLICIT_TRANSACTIONS OFF;
 -- Only committed data, whatever the caller's isolation level, as in read_conversations.
 SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
 DECLARE @access_path tinyint = CASE WHEN @portal_user_upn IS NULL AND @portal_user_object_id IS NULL THEN 1 ELSE 2 END;
 -- dbo cannot be made a member of a role, and reads every table anyway; letting it in here at least audits it.
 IF @access_path = 1 AND ISNULL(IS_MEMBER(N'conversation_content_reader'), 0) <> 1 AND DATABASE_PRINCIPAL_ID() <> 1
  THROW 51111, N'list_threads: reading conversation content needs membership of the conversation_content_reader database role.', 1;
 IF @access_path = 2 AND (NULLIF(LTRIM(RTRIM(@portal_user_upn)), N'') IS NULL OR @portal_user_object_id IS NULL
     OR (ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1))
  THROW 51112, N'list_threads: a read on behalf of a portal user must come from the analytics service identity (conversation_content_service) and name the signed-in user by user principal name and object id.', 1;
 IF @reason_code IS NULL OR @reason_code NOT BETWEEN 1 AND 5
  THROW 51113, N'list_threads: give @reason_code, which is recorded in the access audit: 1 investigation, 2 legal or eDiscovery, 3 compliance review, 4 request from the user, 5 other.', 1;
 IF LEN(@case_reference) > 100
  THROW 51118, N'list_threads: @case_reference is at most 100 characters. Give a case or ticket number, never message text.', 1;
 IF @from_utc IS NULL OR @to_utc IS NULL OR @to_utc <= @from_utc OR @to_utc > DATEADD(DAY, 92, @from_utc)
  THROW 51114, N'list_threads: give a date range of at most 92 days, with @from_utc before @to_utc.', 1;
 IF @max_threads IS NULL OR @max_threads NOT BETWEEN 1 AND 200 OR @max_scanned IS NULL OR @max_scanned NOT BETWEEN 1 AND 100000
  THROW 51116, N'list_threads: @max_threads must be between 1 and 200, and @max_scanned between 1 and 100000.', 1;
 IF (@after_created_utc IS NULL AND @after_interaction_id IS NOT NULL)
    OR (@after_created_utc IS NOT NULL AND @after_interaction_id IS NULL)
  THROW 51117, N'list_threads: for the next page, pass both @after_created_utc and @after_interaction_id: the @resume_after_created_utc and @resume_after_interaction_id the previous page returned.', 1;
 DECLARE @needle nvarchar(200) = NULLIF(LTRIM(RTRIM(@search)), N'');
 IF (@search IS NOT NULL AND @needle IS NULL) OR DATALENGTH(@needle) > 200
  THROW 51119, N'list_threads: @search is the text to look for, from 1 to 100 characters, or NULL to list every thread.', 1;

 INSERT conversation_content.read_audit (access_path, original_login, database_user, asserted_user_upn,
  asserted_user_object_id, client_app, client_host, reason_code, case_reference, scope_user_id,
  scope_from_utc, scope_to_utc, kinds, max_rows, cursor_in_created_utc, cursor_in_interaction_id,
  read_kind, search_text)
 VALUES (@access_path, ORIGINAL_LOGIN(), USER_NAME(), NULLIF(LTRIM(RTRIM(@portal_user_upn)), N''), @portal_user_object_id,
  APP_NAME(), HOST_NAME(), @reason_code, NULLIF(LTRIM(RTRIM(@case_reference)), N''), @user_id,
  @from_utc, @to_utc, 7, @max_threads, @after_created_utc, @after_interaction_id,
  1, @needle);
 SET @audit_id = SCOPE_IDENTITY();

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
  INSERT @scan (seq, interaction_id, created_utc, session_id)
  SELECT @scanned + ROW_NUMBER() OVER (ORDER BY c.created_utc DESC, c.interaction_id DESC), c.interaction_id,
   c.created_utc, i.session_id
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

 UPDATE conversation_content.read_audit
 SET materialized_utc = SYSUTCDATETIME(),
     rows_materialized = (SELECT COUNT(*) FROM @threads) + (SELECT COUNT(*) FROM @matches),
     content_items_materialized =
      (SELECT ISNULL(SUM(CASE WHEN preview_text IS NULL THEN 0 ELSE 1 END
                       + CASE WHEN preview_summary IS NULL THEN 0 ELSE 1 END), 0) FROM @threads)
      + (SELECT ISNULL(SUM(CASE WHEN body_text IS NULL THEN 0 ELSE 1 END
                         + CASE WHEN summary_text IS NULL THEN 0 ELSE 1 END), 0) FROM @matches),
     cursor_out_created_utc = @resume_after_created_utc,
     cursor_out_interaction_id = @resume_after_interaction_id
 WHERE id = @audit_id;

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
GO

-- AddConversationThreads.ReadThread_Sql
CREATE OR ALTER PROCEDURE conversation_content.read_thread
 @reason_code tinyint,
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
 -- @search is the text the reader is looking for, recorded in the access audit; it changes nothing that is read.
 -- The access-audit row is committed before anything is read, and completed with what was materialised before the
 -- rows leave. Retention and the content floor apply as in read_conversations.
 -- @reason_code: 1 investigation, 2 legal or eDiscovery, 3 compliance review, 4 request from the user, 5 other.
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
  RAISERROR(N'read_thread [51110]: call this outside a transaction, so that the access audit it writes is committed and cannot be rolled back. Nothing was read, and your transaction is unchanged.', 16, 1);
  RETURN 51110;
 END;
 SET XACT_ABORT ON;
 SET IMPLICIT_TRANSACTIONS OFF;
 -- Only committed data, whatever the caller's isolation level, as in read_conversations.
 SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
 DECLARE @access_path tinyint = CASE WHEN @portal_user_upn IS NULL AND @portal_user_object_id IS NULL THEN 1 ELSE 2 END;
 -- dbo cannot be made a member of a role, and reads every table anyway; letting it in here at least audits it.
 IF @access_path = 1 AND ISNULL(IS_MEMBER(N'conversation_content_reader'), 0) <> 1 AND DATABASE_PRINCIPAL_ID() <> 1
  THROW 51111, N'read_thread: reading conversation content needs membership of the conversation_content_reader database role.', 1;
 IF @access_path = 2 AND (NULLIF(LTRIM(RTRIM(@portal_user_upn)), N'') IS NULL OR @portal_user_object_id IS NULL
     OR (ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1))
  THROW 51112, N'read_thread: a read on behalf of a portal user must come from the analytics service identity (conversation_content_service) and name the signed-in user by user principal name and object id.', 1;
 IF @reason_code IS NULL OR @reason_code NOT BETWEEN 1 AND 5
  THROW 51113, N'read_thread: give @reason_code, which is recorded in the access audit: 1 investigation, 2 legal or eDiscovery, 3 compliance review, 4 request from the user, 5 other.', 1;
 IF LEN(@case_reference) > 100
  THROW 51118, N'read_thread: @case_reference is at most 100 characters. Give a case or ticket number, never message text.', 1;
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

 -- The audit records whose thread this is and the period that can be read, the retention period up to now.
 DECLARE @now datetime2(3) = SYSUTCDATETIME(), @retention_days int;
 SELECT @retention_days = retention_days FROM conversation_content.capture_state WHERE singleton = 1;
 DECLARE @retained_from datetime = CASE WHEN @retention_days IS NULL THEN @now ELSE DATEADD(DAY, -@retention_days, @now) END;
 SELECT @thread_user_id = user_id FROM dbo.copilot_interaction_sessions WHERE id = @session_id;

 INSERT conversation_content.read_audit (access_path, original_login, database_user, asserted_user_upn,
  asserted_user_object_id, client_app, client_host, reason_code, case_reference, scope_user_id,
  scope_from_utc, scope_to_utc, kinds, max_rows, cursor_in_created_utc, cursor_in_interaction_id,
  read_kind, scope_session_id, search_text)
 VALUES (@access_path, ORIGINAL_LOGIN(), USER_NAME(), NULLIF(LTRIM(RTRIM(@portal_user_upn)), N''), @portal_user_object_id,
  APP_NAME(), HOST_NAME(), @reason_code, NULLIF(LTRIM(RTRIM(@case_reference)), N''), @thread_user_id,
  @retained_from, @now, 7, @max_rows, @after_created_utc, @after_interaction_id,
  2, @session_id, @needle);
 SET @audit_id = SCOPE_IDENTITY();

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

 UPDATE conversation_content.read_audit
 SET materialized_utc = SYSUTCDATETIME(),
     rows_materialized = (SELECT COUNT(*) FROM @result),
     content_items_materialized = (SELECT ISNULL(SUM(CASE WHEN body_text IS NULL THEN 0 ELSE 1 END
                                              + CASE WHEN summary_text IS NULL THEN 0 ELSE 1 END), 0) FROM @result),
     cursor_out_created_utc = @resume_after_created_utc,
     cursor_out_interaction_id = @resume_after_interaction_id
 WHERE id = @audit_id;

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
GO

-- AddConversationThreads.ReadAccessAudit_Sql
CREATE OR ALTER PROCEDURE conversation_content.read_access_audit
 @from_utc datetime2(3),
 @to_utc datetime2(3),
 @max_rows int = 1000
AS
BEGIN
 -- Who read conversation content, when, why, about whom, which page and how much. Holds no message text, but
 -- search_text is the text a reader searched for, which can be words from a conversation. read_kind is NULL for
 -- read_conversations, 1 for list_threads and 2 for read_thread; scope_session_id is the thread read_thread read. For a
 -- portal read, asserted_user_upn and asserted_user_object_id are what the analytics service said about the
 -- signed-in user; original_login and database_user are what SQL Server knows.
 SET NOCOUNT ON;
 IF ISNULL(IS_MEMBER(N'conversation_content_auditor'), 0) <> 1
    AND ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51141, N'read_access_audit: reading the access audit needs membership of the conversation_content_auditor database role.', 1;
 IF @from_utc IS NULL OR @to_utc IS NULL OR @to_utc <= @from_utc
  THROW 51142, N'read_access_audit: give a date range, with @from_utc before @to_utc.', 1;
 IF @max_rows IS NULL OR @max_rows NOT BETWEEN 1 AND 10000
  THROW 51143, N'read_access_audit: @max_rows must be between 1 and 10000.', 1;
 SELECT TOP (@max_rows) id AS audit_id, requested_utc, access_path, original_login, database_user,
  asserted_user_upn, asserted_user_object_id, client_app, client_host, reason_code, case_reference,
  scope_user_id, scope_from_utc, scope_to_utc, kinds, max_rows,
  cursor_in_created_utc, cursor_in_interaction_id, materialized_utc, rows_materialized, content_items_materialized,
  cursor_out_created_utc, cursor_out_interaction_id, read_kind, scope_session_id, search_text
 FROM conversation_content.read_audit
 WHERE requested_utc >= @from_utc AND requested_utc < @to_utc
 ORDER BY requested_utc DESC, id DESC
 OPTION (RECOMPILE);
END;
GO

-- AddConversationThreads.ValidateInstall_Sql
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
  (N'capture_state', N'retention_days', N'int', 4, 0, NULL, NULL),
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
  (N'interaction_bodies', N'interaction_id', N'int', 4, 0, NULL, NULL),
  (N'interaction_bodies', N'created_utc', N'datetime', 8, 0, 23, 3),
  (N'interaction_bodies', N'kind', N'tinyint', 1, 0, NULL, NULL),
  (N'interaction_bodies', N'content_format', N'tinyint', 1, 0, NULL, NULL),
  (N'interaction_bodies', N'char_count', N'int', 4, 0, NULL, NULL),
  (N'interaction_bodies', N'body', N'varbinary', -1, 0, NULL, NULL),
  (N'interaction_bodies', N'captured_utc', N'datetime2', 6, 0, 19, 0),
  (N'response_summaries', N'interaction_id', N'int', 4, 0, NULL, NULL),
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
  (N'read_audit', N'cursor_in_interaction_id', N'int', 4, 1, NULL, NULL),
  (N'read_audit', N'materialized_utc', N'datetime2', 7, 1, 23, 3),
  (N'read_audit', N'rows_materialized', N'int', 4, 1, NULL, NULL),
  (N'read_audit', N'content_items_materialized', N'int', 4, 1, NULL, NULL),
  (N'read_audit', N'cursor_out_created_utc', N'datetime', 8, 1, 23, 3),
  (N'read_audit', N'cursor_out_interaction_id', N'int', 4, 1, NULL, NULL),
  (N'read_audit', N'read_kind', N'tinyint', 1, 1, NULL, NULL),
  (N'read_audit', N'scope_session_id', N'int', 4, 1, NULL, NULL),
  (N'read_audit', N'search_text', N'nvarchar', 200, 1, NULL, NULL),
  (N'user_reads', N'user_id', N'int', 4, 0, NULL, NULL),
  (N'user_reads', N'read_from_utc', N'datetime2', 8, 0, 27, 7),
  (N'user_reads', N'read_to_utc', N'datetime2', 8, 0, 27, 7),
  (N'interaction_body_list', N'interaction_id', N'int', 4, 0, NULL, NULL),
  (N'interaction_body_list', N'graph_created_utc', N'datetime2', 8, 0, 27, 7),
  (N'interaction_body_list', N'content_format', N'tinyint', 1, 0, NULL, NULL),
  (N'interaction_body_list', N'char_count', N'int', 4, 0, NULL, NULL),
  (N'interaction_body_list', N'body', N'varbinary', -1, 0, NULL, NULL),
  (N'response_summary_list', N'interaction_id', N'int', 4, 0, NULL, NULL),
  (N'response_summary_list', N'graph_created_utc', N'datetime2', 8, 0, 27, 7),
  (N'response_summary_list', N'outcome', N'tinyint', 1, 0, NULL, NULL),
  (N'response_summary_list', N'summary', N'nvarchar', 2000, 1, NULL, NULL),
  (N'response_summary_list', N'model_deployment', N'nvarchar', 256, 0, NULL, NULL),
  (N'user_read_list', N'user_id', N'int', 4, 0, NULL, NULL),
  (N'user_read_list', N'window_from_utc', N'datetime2', 8, 0, 27, 7),
  (N'user_read_list', N'read_to_utc', N'datetime2', 8, 0, 27, 7),
  (N'interaction_id_list', N'interaction_id', N'int', 4, 0, NULL, NULL),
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
  DECLARE @message nvarchar(2048) = LEFT(N'AddConversationThreads: NOT finished - the conversation_content store failed validation, so the upgrade is not recorded as applied.'
   + @problems + N' Run this upgrade again as dbo or a member of db_owner: it repairs its own procedures and every grant. If a table, key or procedure of the conversation content store itself is missing, run the 202612041500001_AddCopilotConversationContent manual script again, then this one.', 2048);
  THROW 51190, @message, 1;
 END;
END;
GO

-- AddConversationThreads.Up_Grants_Sql
SET NOCOUNT ON;
GRANT EXECUTE ON OBJECT::conversation_content.read_conversations TO conversation_content_reader;
GRANT EXECUTE ON OBJECT::conversation_content.list_threads TO conversation_content_reader;
GRANT EXECUTE ON OBJECT::conversation_content.read_thread TO conversation_content_reader;
GRANT EXECUTE ON OBJECT::conversation_content.get_content_status TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_interactions TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_types TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_sessions TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_app_classes TO conversation_content_reader;
GRANT EXECUTE ON OBJECT::conversation_content.read_access_audit TO conversation_content_auditor;
GRANT EXECUTE ON OBJECT::conversation_content.get_content_status TO conversation_content_auditor;
GRANT EXECUTE ON OBJECT::conversation_content.record_capture_state TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.record_capture_pass TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.record_user_reads TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.capture_interaction_bodies TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.capture_response_summaries TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.record_capture_gap TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.find_uncaptured TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.read_conversations TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.list_threads TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.read_thread TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.expire_content TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.expire_access_audit TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.get_content_status TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.read_access_audit TO conversation_content_service;
GRANT SELECT ON OBJECT::dbo.copilot_interactions TO conversation_content_service;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_types TO conversation_content_service;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_sessions TO conversation_content_service;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_app_classes TO conversation_content_service;
GRANT EXECUTE ON TYPE::conversation_content.interaction_body_list TO conversation_content_service;
GRANT EXECUTE ON TYPE::conversation_content.response_summary_list TO conversation_content_service;
GRANT EXECUTE ON TYPE::conversation_content.user_read_list TO conversation_content_service;
GRANT EXECUTE ON TYPE::conversation_content.interaction_id_list TO conversation_content_service;
GO

-- AddConversationThreads.Up_Validate_Sql
SET NOCOUNT ON;
EXEC conversation_content.validate_install;
GO

/* =====================================================================================================
   Record the migration in __MigrationHistory - only if the store passes validation.

   conversation_content.validate_install runs again here because sqlcmd and SSMS carry on past a failed
   batch, so the validation batch above failing does not by itself stop this one. A re-run in which a
   CREATE OR ALTER failed, leaving the old definition, can still pass it and end "already stamped": that
   line says only that the row exists. The model blob is copied from the predecessor's row, because this
   migration does not change the EF model: its .resx snapshot is byte-identical to the predecessor's. The
   prerequisite is checked before "already stamped", so a stamp of this migration never hides a missing
   predecessor.
   ===================================================================================================== */
DECLARE @problem nvarchar(2048) = NULL;
IF OBJECT_ID(N'conversation_content.validate_install', N'P') IS NULL
BEGIN
    SET @problem = N'the procedure conversation_content.validate_install does not exist, so an earlier batch failed.';
END
ELSE
BEGIN
    BEGIN TRY
        EXEC conversation_content.validate_install;
    END TRY
    BEGIN CATCH
        SET @problem = ERROR_MESSAGE();
    END CATCH;
END

IF @problem IS NOT NULL
BEGIN
    RAISERROR('AddConversationThreads: NOT stamped - %s Read the errors above (sqlcmd and SSMS carry on past a failed batch, so the first error may be further up), then re-run this script as dbo or a member of db_owner.', 16, 1, @problem) WITH NOWAIT;
END
ELSE IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId = N'202612041500001_AddCopilotConversationContent')
BEGIN
    RAISERROR('AddConversationThreads: NOT stamped - prerequisite migration 202612041500001_AddCopilotConversationContent is not stamped in __MigrationHistory. Run the manual scripts in migration-id order, then re-run this script.', 16, 1) WITH NOWAIT;
END
ELSE IF EXISTS (SELECT 1 FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId = N'202612141500001_AddConversationThreads')
BEGIN
    RAISERROR('AddConversationThreads: __MigrationHistory is already stamped; nothing to do.', 0, 1) WITH NOWAIT;
END
ELSE
BEGIN
    -- Says "stamped" only once the row is written: with XACT_ABORT off, a failed INSERT (a DENY, say) would
    -- otherwise be followed by the message as if it had worked.
    DECLARE @stamped int = 0;
    BEGIN TRY
        INSERT dbo.__MigrationHistory(MigrationId,ContextKey,Model,ProductVersion)
        SELECT '202612141500001_AddConversationThreads',ContextKey,Model,ProductVersion
        FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId='202612041500001_AddCopilotConversationContent';
        SET @stamped = @@ROWCOUNT;
    END TRY
    BEGIN CATCH
        RAISERROR('AddConversationThreads: NOT stamped - the upgrade is in place, but this run could not record it in __MigrationHistory, for the reason in the error that follows. If that is a duplicate key, another run recorded it at the same time, and running the script again confirms it ("already stamped"). Otherwise act on that error, then run the script again.', 16, 1) WITH NOWAIT;
        THROW;
    END CATCH;
    IF @stamped > 0
        RAISERROR('AddConversationThreads: stamped __MigrationHistory.', 0, 1) WITH NOWAIT;
    ELSE
        RAISERROR('AddConversationThreads: NOT stamped - prerequisite migration 202612041500001_AddCopilotConversationContent is no longer stamped in __MigrationHistory: another session removed it while this script ran. Run the manual scripts in migration-id order, then re-run this script.', 16, 1) WITH NOWAIT;
END
GO

-- Restore the session. SET NOEXEC OFF still executes under NOEXEC, so when a client sends this batch, it runs
-- even after the pre-flight above turned NOEXEC on and skipped everything in between, and what follows it in this
-- batch runs too. It is a batch of its own, which reads no table, so that a lock time-out compiling the stamp batch
-- above fails only that batch, not this one. Then it puts back what the first batch recorded when it refused a
-- caller's transaction: XACT_ABORT ON if the refusal turned it off, and a lock time-out of -1 if the refusal
-- turned -1 into 0 and the session's is 0.
SET NOEXEC OFF;
DECLARE @restore nvarchar(40) = CONVERT(nvarchar(40), SESSION_CONTEXT(N'AddConversationThreads.restore'));
IF @restore IS NOT NULL
BEGIN
    EXEC sys.sp_set_session_context @key = N'AddConversationThreads.restore', @value = NULL;
    IF @restore LIKE N'%XACT_ABORT ON%' SET XACT_ABORT ON;
    IF @restore LIKE N'%LOCK_TIMEOUT -1%' AND @@LOCK_TIMEOUT = 0 SET LOCK_TIMEOUT -1;
END
