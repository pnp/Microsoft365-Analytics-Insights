/* =====================================================================================================
   MANUAL SQL UPGRADE SCRIPT
   Migration: 202612041500001_AddCopilotConversationContent
   Predecessor: 202610230900001_AddCopilotCostPreview
   =====================================================================================================
   For operators / DBAs who upgrade the Analytics database BY HAND instead of running the installer. It
   applies the migration's SQL verbatim (AddCopilotConversationContent.Up_Security_Sql, Up_Tables_Sql,
   one batch per procedure, then Up_Grants_Sql), then stamps __MigrationHistory so EF (DatabaseUpgrader /
   MigrateDatabaseToLatestVersion) and the web app Health page treat it as applied.

   RUN AS dbo OR AS A MEMBER OF db_owner
     The script creates a user without login, two database roles and a schema, which needs CONTROL on the
     database. Run by anyone else it changes nothing and stops with "NOT stamped".

   RUN ORDER
     Run every manual script in migration-id order. The prerequisite is
     202610230900001_AddCopilotCostPreview, which must already be stamped in __MigrationHistory. Without
     it this script creates nothing and stops with "NOT stamped".

   WHAT IT DOES
     Creates the governed store for Copilot conversation content: the full text of user prompts and
     Copilot responses, and model-written response summaries. The importer fills it only when an
     administrator switches full capture or response summaries on; both are off by default.
       - Schema conversation_content, owned by conversation_content_owner, a user without login.
       - DENY SELECT, INSERT, UPDATE, DELETE ON SCHEMA::conversation_content TO public. A DENY overrides the
         database-wide SELECT of db_datareader, so people who report straight from this database (Power BI,
         SSMS) cannot read conversation content.
       - Database role conversation_content_reader. Its members read content only through
         conversation_content.read_conversations, which records who read what, when and why in
         conversation_content.read_audit before it returns anything. The audit never holds message text.
       - Database role conversation_content_auditor. Its members read that audit through
         conversation_content.read_access_audit.
       - Four empty tables (capture_state, interaction_bodies, response_summaries, read_audit), two table
         types and seven procedures.
     dbo and members of db_owner, db_ddladmin and db_securityadmin administer this database and can lift
     these controls; they are trusted. Give someone read access to conversation content (synthetic name):
       ALTER ROLE conversation_content_reader ADD MEMBER [someone@contoso.com];

   CLASSIFICATION: PURELY ADDITIVE
     A new schema with new empty tables, their indexes, table types, procedures, a user without login and
     two roles. Nothing existing is altered, rebuilt or dropped, so there is no "before" query to measure
     and the benchmark gate for performance-motivated schema changes does not apply.

   UPGRADE TIME
     Seconds, on a tenant of any size and any SQL Server edition: creating empty tables does not depend
     on how much data the database already holds. Stop the importer for a manual upgrade, and deploy the
     matching binaries before restarting it.

   RETENTION
     The importer deletes conversation content older than its retention setting (30 days by default)
     every cycle, in small batches. Deleting a Copilot interaction (user purge, data clean-up) deletes its
     content with it.

   SAFE TO RE-RUN
     Every step is guarded. Re-running the script against an upgraded database changes nothing and leaves
     the stamp in place.
   ===================================================================================================== */

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

/* =====================================================================================================
   PRE-FLIGHT - runs BEFORE anything is created.

   sqlcmd and SSMS do NOT stop at an error: they abandon the failing batch and carry on with the next
   one. So a RAISERROR or THROW alone does not prevent an out-of-order run. SET NOEXEC ON is what makes
   the failure real: every following batch is compiled but not executed, and the SET NOEXEC OFF at the
   very end of the script restores the session.

   Because those batches are still compiled, a refused run can also print
   'Cannot find data type conversation_content.interaction_body_list' (or response_summary_list) and
   'Must declare the table variable "@bodies"' (or "@summaries") after the first error. They come from
   compiling two procedures whose parameter types were never created. Nothing has been changed: act on
   the FIRST error, then run the script again.
   ===================================================================================================== */
IF OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - dbo.__MigrationHistory does not exist, so this does not look like an Analytics database. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId = N'202610230900001_AddCopilotCostPreview')
   AND NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId = N'202612041500001_AddCopilotConversationContent')
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - prerequisite migration 202610230900001_AddCopilotCostPreview is not stamped in __MigrationHistory. Run the manual scripts in migration-id order. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END

IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - this upgrade creates a schema, its owner and two database roles, which needs CONTROL on the database. Run it as dbo or as a member of db_owner. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END

IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'conversation_content_owner' AND NOT (type = N'S' AND authentication_type = 0))
   OR EXISTS (SELECT 1 FROM sys.database_principals WHERE name IN (N'conversation_content_reader', N'conversation_content_auditor') AND type <> N'R')
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - a database principal called conversation_content_owner, conversation_content_reader or conversation_content_auditor already exists with the wrong type. The owner must be a user without login and the other two database roles. Rename or drop it, then re-run this script. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END
GO

-- AddCopilotConversationContent.Up_Security_Sql
SET NOCOUNT ON;
IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
 THROW 51100, N'AddCopilotConversationContent: NOT applied - creating the conversation_content schema, its owner and its roles needs CONTROL on the database. Run the upgrade as dbo or as a member of db_owner. Nothing has been changed.', 1;
IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'conversation_content_owner'
           AND NOT (type = N'S' AND authentication_type = 0))
 THROW 51100, N'AddCopilotConversationContent: NOT applied - a database principal called conversation_content_owner already exists and is not a user without login. The owner of conversation content must not be able to sign in. Rename or drop that principal, then run the upgrade again. Nothing has been changed.', 1;
IF EXISTS (SELECT 1 FROM sys.database_principals
           WHERE name IN (N'conversation_content_reader', N'conversation_content_auditor') AND type <> N'R')
 THROW 51100, N'AddCopilotConversationContent: NOT applied - conversation_content_reader or conversation_content_auditor already exists and is not a database role. Rename or drop it, then run the upgrade again. Nothing has been changed.', 1;
IF DATABASE_PRINCIPAL_ID(N'conversation_content_owner') IS NULL
 CREATE USER conversation_content_owner WITHOUT LOGIN;
IF DATABASE_PRINCIPAL_ID(N'conversation_content_reader') IS NULL
 CREATE ROLE conversation_content_reader AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'conversation_content_auditor') IS NULL
 CREATE ROLE conversation_content_auditor AUTHORIZATION dbo;
IF SCHEMA_ID(N'conversation_content') IS NULL
 EXEC (N'CREATE SCHEMA conversation_content AUTHORIZATION conversation_content_owner;');
IF NOT EXISTS (SELECT 1 FROM sys.schemas
               WHERE name = N'conversation_content' AND principal_id = DATABASE_PRINCIPAL_ID(N'conversation_content_owner'))
 ALTER AUTHORIZATION ON SCHEMA::conversation_content TO conversation_content_owner;
DENY SELECT, INSERT, UPDATE, DELETE ON SCHEMA::conversation_content TO public;
GO

-- AddCopilotConversationContent.Up_Tables_Sql
SET NOCOUNT ON;
IF OBJECT_ID(N'conversation_content.capture_state', N'U') IS NULL
 CREATE TABLE conversation_content.capture_state (
  singleton tinyint NOT NULL,
  full_capture_enabled bit NOT NULL,
  summaries_enabled bit NOT NULL,
  retention_days int NOT NULL,
  full_capture_since_utc datetime2(0) NULL,
  summaries_since_utc datetime2(0) NULL,
  summary_model_deployment nvarchar(128) NULL,
  last_cycle_utc datetime2(0) NOT NULL,
  last_expiry_utc datetime2(0) NULL,
  last_expired_bodies int NULL,
  last_expired_summaries int NULL,
  audit_retention_days int NULL,
  last_expired_audit_rows int NULL,
  CONSTRAINT PK_conversation_content_capture_state PRIMARY KEY CLUSTERED (singleton),
  CONSTRAINT CK_conversation_content_capture_state_singleton CHECK (singleton = 1),
  CONSTRAINT CK_conversation_content_capture_state_retention CHECK (retention_days BETWEEN 1 AND 3650),
  CONSTRAINT CK_conversation_content_capture_state_audit_retention
   CHECK (audit_retention_days IS NULL OR audit_retention_days = 0 OR audit_retention_days BETWEEN 30 AND 3650));
IF OBJECT_ID(N'conversation_content.interaction_bodies', N'U') IS NULL
 CREATE TABLE conversation_content.interaction_bodies (
  interaction_id int NOT NULL,
  created_utc datetime NOT NULL,
  kind tinyint NOT NULL,
  content_format tinyint NOT NULL,
  char_count int NOT NULL,
  body varbinary(max) NOT NULL,
  captured_utc datetime2(0) NOT NULL CONSTRAINT DF_conversation_content_interaction_bodies_captured_utc DEFAULT (SYSUTCDATETIME()),
  CONSTRAINT PK_conversation_content_interaction_bodies PRIMARY KEY CLUSTERED (interaction_id),
  CONSTRAINT FK_conversation_content_interaction_bodies_interaction FOREIGN KEY (interaction_id)
   REFERENCES dbo.copilot_interactions (id) ON DELETE CASCADE,
  CONSTRAINT CK_conversation_content_interaction_bodies_kind CHECK (kind IN (1, 2)),
  CONSTRAINT CK_conversation_content_interaction_bodies_format CHECK (content_format IN (1, 2)),
  CONSTRAINT CK_conversation_content_interaction_bodies_chars CHECK (char_count >= 0));
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'conversation_content.interaction_bodies')
               AND name = N'IX_conversation_content_interaction_bodies_created_utc')
 CREATE INDEX IX_conversation_content_interaction_bodies_created_utc ON conversation_content.interaction_bodies (created_utc);
IF OBJECT_ID(N'conversation_content.response_summaries', N'U') IS NULL
 CREATE TABLE conversation_content.response_summaries (
  interaction_id int NOT NULL,
  created_utc datetime NOT NULL,
  outcome tinyint NOT NULL,
  summary nvarchar(1000) NULL,
  model_deployment nvarchar(128) NOT NULL,
  summarised_utc datetime2(0) NOT NULL CONSTRAINT DF_conversation_content_response_summaries_summarised_utc DEFAULT (SYSUTCDATETIME()),
  CONSTRAINT PK_conversation_content_response_summaries PRIMARY KEY CLUSTERED (interaction_id) WITH (DATA_COMPRESSION = ROW),
  CONSTRAINT FK_conversation_content_response_summaries_interaction FOREIGN KEY (interaction_id)
   REFERENCES dbo.copilot_interactions (id) ON DELETE CASCADE,
  CONSTRAINT CK_conversation_content_response_summaries_outcome
   CHECK ((outcome = 1 AND summary IS NOT NULL) OR (outcome = 2 AND summary IS NULL)));
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'conversation_content.response_summaries')
               AND name = N'IX_conversation_content_response_summaries_created_utc')
 CREATE INDEX IX_conversation_content_response_summaries_created_utc ON conversation_content.response_summaries (created_utc)
  WITH (DATA_COMPRESSION = ROW);
IF OBJECT_ID(N'conversation_content.read_audit', N'U') IS NULL
 CREATE TABLE conversation_content.read_audit (
  id bigint IDENTITY(1, 1) NOT NULL,
  read_utc datetime2(3) NOT NULL CONSTRAINT DF_conversation_content_read_audit_read_utc DEFAULT (SYSUTCDATETIME()),
  completed_utc datetime2(3) NULL,
  access_path tinyint NOT NULL,
  original_login nvarchar(256) NOT NULL,
  database_user nvarchar(256) NOT NULL,
  portal_user_upn nvarchar(256) NULL,
  portal_user_object_id uniqueidentifier NULL,
  client_app nvarchar(256) NULL,
  client_host nvarchar(256) NULL,
  purpose nvarchar(400) NOT NULL,
  scope_user_id int NULL,
  scope_agent_id int NULL,
  scope_from_utc datetime NOT NULL,
  scope_to_utc datetime NOT NULL,
  kinds tinyint NOT NULL,
  max_rows int NOT NULL,
  rows_returned int NULL,
  content_items_returned int NULL,
  CONSTRAINT PK_conversation_content_read_audit PRIMARY KEY CLUSTERED (id),
  CONSTRAINT CK_conversation_content_read_audit_path CHECK (access_path IN (1, 2)),
  CONSTRAINT CK_conversation_content_read_audit_portal_user
   CHECK (access_path = 1 OR (portal_user_upn IS NOT NULL AND portal_user_object_id IS NOT NULL)));
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'conversation_content.read_audit')
               AND name = N'IX_conversation_content_read_audit_read_utc')
 CREATE INDEX IX_conversation_content_read_audit_read_utc ON conversation_content.read_audit (read_utc);
IF TYPE_ID(N'conversation_content.interaction_body_list') IS NULL
 CREATE TYPE conversation_content.interaction_body_list AS TABLE (
  interaction_id int NOT NULL PRIMARY KEY,
  content_format tinyint NOT NULL,
  char_count int NOT NULL,
  body varbinary(max) NOT NULL);
IF TYPE_ID(N'conversation_content.response_summary_list') IS NULL
 CREATE TYPE conversation_content.response_summary_list AS TABLE (
  interaction_id int NOT NULL PRIMARY KEY,
  outcome tinyint NOT NULL,
  summary nvarchar(1000) NULL,
  model_deployment nvarchar(128) NOT NULL);
GO

-- AddCopilotConversationContent.RecordCaptureState_Sql
CREATE OR ALTER PROCEDURE conversation_content.record_capture_state
 @full_capture_enabled bit,
 @summaries_enabled bit,
 @retention_days int,
 @summary_model_deployment nvarchar(128) = NULL,
 @audit_retention_days int = NULL
AS
BEGIN
 -- The importer records its conversation-content settings here at the start of every cycle, so that a reader
 -- can tell content that was never captured from a conversation that never happened.
 -- @audit_retention_days: how long the access audit is kept; 0 keeps it for ever.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 IF ISNULL(IS_MEMBER(N'db_datawriter'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51131, N'record_capture_state: only the importer identity (db_datawriter) or a database owner can record the capture state.', 1;
 IF @full_capture_enabled IS NULL OR @summaries_enabled IS NULL
  THROW 51132, N'record_capture_state: say whether full capture and response summaries are switched on.', 1;
 IF @retention_days IS NULL OR @retention_days NOT BETWEEN 1 AND 3650
  THROW 51133, N'record_capture_state: @retention_days must be between 1 and 3650.', 1;
 IF @audit_retention_days IS NOT NULL AND @audit_retention_days <> 0 AND @audit_retention_days NOT BETWEEN 30 AND 3650
  THROW 51134, N'record_capture_state: @audit_retention_days must be 0 (keep the access audit for ever) or between 30 and 3650.', 1;
 DECLARE @now datetime2(0) = SYSUTCDATETIME();
 DECLARE @deployment nvarchar(128) =
  CASE WHEN @summaries_enabled = 1 THEN NULLIF(LTRIM(RTRIM(@summary_model_deployment)), N'') END;
 BEGIN TRANSACTION;
 UPDATE conversation_content.capture_state WITH (UPDLOCK, HOLDLOCK)
 SET full_capture_since_utc = CASE WHEN @full_capture_enabled = 0 THEN NULL
                                   WHEN full_capture_enabled = 1 THEN full_capture_since_utc ELSE @now END,
     summaries_since_utc = CASE WHEN @summaries_enabled = 0 THEN NULL
                                WHEN summaries_enabled = 1 THEN summaries_since_utc ELSE @now END,
     full_capture_enabled = @full_capture_enabled,
     summaries_enabled = @summaries_enabled,
     retention_days = @retention_days,
     summary_model_deployment = @deployment,
     audit_retention_days = @audit_retention_days,
     last_cycle_utc = @now
 WHERE singleton = 1;
 IF @@ROWCOUNT = 0
  INSERT conversation_content.capture_state (singleton, full_capture_enabled, summaries_enabled, retention_days,
   full_capture_since_utc, summaries_since_utc, summary_model_deployment, audit_retention_days, last_cycle_utc)
  VALUES (1, @full_capture_enabled, @summaries_enabled, @retention_days,
   CASE WHEN @full_capture_enabled = 1 THEN @now END, CASE WHEN @summaries_enabled = 1 THEN @now END, @deployment,
   @audit_retention_days, @now);
 COMMIT;
END;
GO

-- AddCopilotConversationContent.CaptureBodies_Sql
CREATE OR ALTER PROCEDURE conversation_content.capture_interaction_bodies
 @bodies conversation_content.interaction_body_list READONLY,
 @captured int = NULL OUTPUT
AS
BEGIN
 -- Stores the full text of prompts and responses the importer has just saved to dbo.copilot_interactions.
 -- Bodies arrive gzip-compressed UTF-16LE, which DECOMPRESS() reads back. Only while full capture is on, and
 -- never for an interaction already older than the retention period.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 SET @captured = 0;
 IF ISNULL(IS_MEMBER(N'db_datawriter'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51101, N'capture_interaction_bodies: only the importer identity (db_datawriter) can store conversation content.', 1;
 DECLARE @retention_days int;
 SELECT @retention_days = retention_days FROM conversation_content.capture_state
 WHERE singleton = 1 AND full_capture_enabled = 1;
 IF @retention_days IS NULL
  THROW 51102, N'capture_interaction_bodies: full capture is not switched on in conversation_content.capture_state, so nothing was stored.', 1;
 DECLARE @cutoff datetime = DATEADD(DAY, -@retention_days, SYSUTCDATETIME());
 INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
 SELECT b.interaction_id, i.created_utc, CASE t.name WHEN N'userPrompt' THEN 1 ELSE 2 END,
  b.content_format, b.char_count, b.body
 FROM @bodies b
 JOIN dbo.copilot_interactions i ON i.id = b.interaction_id
 JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id
 WHERE t.name IN (N'userPrompt', N'aiResponse')
  AND i.created_utc >= @cutoff
  AND NOT EXISTS (SELECT 1 FROM conversation_content.interaction_bodies x WHERE x.interaction_id = b.interaction_id);
 SET @captured = @@ROWCOUNT;
END;
GO

-- AddCopilotConversationContent.CaptureSummaries_Sql
CREATE OR ALTER PROCEDURE conversation_content.capture_response_summaries
 @summaries conversation_content.response_summary_list READONLY,
 @captured int = NULL OUTPUT
AS
BEGIN
 -- Stores model-written summaries of Copilot responses. Independent of full capture: an organisation can keep
 -- summaries without keeping full text. Only while summaries are on, and only for aiResponse interactions.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 SET @captured = 0;
 IF ISNULL(IS_MEMBER(N'db_datawriter'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51103, N'capture_response_summaries: only the importer identity (db_datawriter) can store conversation content.', 1;
 DECLARE @retention_days int;
 SELECT @retention_days = retention_days FROM conversation_content.capture_state
 WHERE singleton = 1 AND summaries_enabled = 1;
 IF @retention_days IS NULL
  THROW 51104, N'capture_response_summaries: response summaries are not switched on in conversation_content.capture_state, so nothing was stored.', 1;
 DECLARE @cutoff datetime = DATEADD(DAY, -@retention_days, SYSUTCDATETIME());
 INSERT conversation_content.response_summaries (interaction_id, created_utc, outcome, summary, model_deployment)
 SELECT s.interaction_id, i.created_utc, s.outcome, s.summary, s.model_deployment
 FROM @summaries s
 JOIN dbo.copilot_interactions i ON i.id = s.interaction_id
 JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id
 WHERE t.name = N'aiResponse'
  AND i.created_utc >= @cutoff
  AND NOT EXISTS (SELECT 1 FROM conversation_content.response_summaries x WHERE x.interaction_id = s.interaction_id);
 SET @captured = @@ROWCOUNT;
END;
GO

-- AddCopilotConversationContent.ReadConversations_Sql
CREATE OR ALTER PROCEDURE conversation_content.read_conversations
 @purpose nvarchar(400),
 @from_utc datetime,
 @to_utc datetime,
 @user_id int = NULL,
 @agent_id int = NULL,
 @kinds tinyint = 7,
 @max_rows int = 200,
 @after_created_utc datetime = NULL,
 @after_interaction_id int = NULL,
 @portal_user_upn nvarchar(256) = NULL,
 @portal_user_object_id uniqueidentifier = NULL,
 @audit_id bigint = NULL OUTPUT
AS
BEGIN
 -- The only way to read conversation content. The access-audit row is committed before anything is read, and
 -- completed with what was returned before the rows leave. The audit never holds message text.
 -- @kinds adds up what to return: 1 prompts, 2 responses, 4 response summaries.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 SET IMPLICIT_TRANSACTIONS OFF;
 SET @audit_id = NULL;
 IF @@TRANCOUNT > 0
  THROW 51110, N'read_conversations: call this outside a transaction, so that the access audit it writes is committed and cannot be rolled back.', 1;
 DECLARE @access_path tinyint = CASE WHEN @portal_user_upn IS NULL AND @portal_user_object_id IS NULL THEN 1 ELSE 2 END;
 -- dbo cannot be made a member of a role, and reads every table anyway; letting it in here at least audits it.
 IF @access_path = 1 AND ISNULL(IS_MEMBER(N'conversation_content_reader'), 0) <> 1 AND DATABASE_PRINCIPAL_ID() <> 1
  THROW 51111, N'read_conversations: reading conversation content needs membership of the conversation_content_reader database role.', 1;
 IF @access_path = 2 AND (NULLIF(LTRIM(RTRIM(@portal_user_upn)), N'') IS NULL OR @portal_user_object_id IS NULL
     OR (ISNULL(IS_MEMBER(N'db_datawriter'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1))
  THROW 51112, N'read_conversations: a portal read must come from the portal identity and name the signed-in user by user principal name and object id.', 1;
 IF NULLIF(LTRIM(RTRIM(@purpose)), N'') IS NULL
  THROW 51113, N'read_conversations: say why you are reading in @purpose. It is recorded in the access audit.', 1;
 IF @from_utc IS NULL OR @to_utc IS NULL OR @to_utc <= @from_utc OR @to_utc > DATEADD(DAY, 92, @from_utc)
  THROW 51114, N'read_conversations: give a date range of at most 92 days, with @from_utc before @to_utc.', 1;
 IF @kinds IS NULL OR @kinds NOT BETWEEN 1 AND 7
  THROW 51115, N'read_conversations: @kinds adds up what to return: 1 prompts, 2 responses, 4 response summaries.', 1;
 IF @max_rows IS NULL OR @max_rows NOT BETWEEN 1 AND 1000
  THROW 51116, N'read_conversations: @max_rows must be between 1 and 1000.', 1;
 IF (@after_created_utc IS NULL AND @after_interaction_id IS NOT NULL)
    OR (@after_created_utc IS NOT NULL AND @after_interaction_id IS NULL)
  THROW 51117, N'read_conversations: for the next page, pass both @after_created_utc and @after_interaction_id from the last row of the previous one.', 1;

 INSERT conversation_content.read_audit (access_path, original_login, database_user, portal_user_upn, portal_user_object_id,
  client_app, client_host, purpose, scope_user_id, scope_agent_id, scope_from_utc, scope_to_utc, kinds, max_rows)
 VALUES (@access_path, ORIGINAL_LOGIN(), USER_NAME(), NULLIF(LTRIM(RTRIM(@portal_user_upn)), N''), @portal_user_object_id,
  APP_NAME(), HOST_NAME(), LTRIM(RTRIM(@purpose)), @user_id, @agent_id, @from_utc, @to_utc, @kinds, @max_rows);
 SET @audit_id = SCOPE_IDENTITY();

 CREATE TABLE #threads (thread_id nvarchar(450) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY);
 IF @agent_id IS NOT NULL
  INSERT #threads (thread_id)
  SELECT DISTINCT c.thread_id
  FROM dbo.copilot_chats c
  WHERE c.agent_id = @agent_id AND c.thread_id IS NOT NULL
   AND c.time_stamp >= DATEADD(DAY, -1, @from_utc) AND c.time_stamp < DATEADD(DAY, 1, @to_utc)
   AND (@user_id IS NULL OR c.user_id = @user_id)
  OPTION (RECOMPILE);

 SELECT TOP (@max_rows)
  i.id AS interaction_id, i.created_utc, i.user_id, i.session_id, s.session_ref, i.request_id,
  CAST(CASE t.name WHEN N'userPrompt' THEN 1 ELSE 2 END AS tinyint) AS interaction_kind,
  CAST(CASE WHEN b.interaction_id IS NULL THEN 0 ELSE 1 END AS bit) AS body_captured,
  b.content_format AS body_format, b.char_count AS body_char_count,
  CASE WHEN (t.name = N'userPrompt' AND (@kinds & 1) = 1) OR (t.name = N'aiResponse' AND (@kinds & 2) = 2)
   THEN CAST(DECOMPRESS(b.body) AS nvarchar(max)) END AS body_text,
  CAST(CASE WHEN r.interaction_id IS NULL THEN 0 ELSE 1 END AS bit) AS summary_recorded,
  r.outcome AS summary_outcome,
  CASE WHEN (@kinds & 4) = 4 THEN r.summary END AS summary_text
 INTO #result
 FROM dbo.copilot_interactions i
 JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id
 JOIN dbo.copilot_interaction_sessions s ON s.id = i.session_id
 LEFT JOIN conversation_content.interaction_bodies b ON b.interaction_id = i.id
 LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = i.id
 WHERE i.created_utc >= @from_utc AND i.created_utc < @to_utc
  AND (@user_id IS NULL OR i.user_id = @user_id)
  AND (@agent_id IS NULL OR EXISTS (SELECT 1 FROM #threads x WHERE x.thread_id = s.session_ref))
  AND ((t.name = N'userPrompt' AND (@kinds & 1) = 1) OR (t.name = N'aiResponse' AND (@kinds & 6) <> 0))
  AND (@after_created_utc IS NULL OR i.created_utc > @after_created_utc
       OR (i.created_utc = @after_created_utc AND i.id > @after_interaction_id))
 ORDER BY i.created_utc, i.id
 OPTION (RECOMPILE);
 DECLARE @rows int = @@ROWCOUNT;

 UPDATE conversation_content.read_audit
 SET rows_returned = @rows,
     content_items_returned = (SELECT COUNT(*) FROM #result WHERE body_text IS NOT NULL)
                            + (SELECT COUNT(*) FROM #result WHERE summary_text IS NOT NULL),
     completed_utc = SYSUTCDATETIME()
 WHERE id = @audit_id;

 SELECT interaction_id, created_utc, user_id, session_id, session_ref, request_id, interaction_kind,
  body_captured, body_format, body_char_count, body_text, summary_recorded, summary_outcome, summary_text
 FROM #result
 ORDER BY created_utc, interaction_id;
END;
GO

-- AddCopilotConversationContent.ExpireContent_Sql
CREATE OR ALTER PROCEDURE conversation_content.expire_content
 @retention_days int,
 @batch_size int = 2000,
 @max_batches int = 25,
 @bodies_deleted int = NULL OUTPUT,
 @summaries_deleted int = NULL OUTPUT,
 @more_remaining bit = NULL OUTPUT,
 @audit_retention_days int = NULL,
 @audit_deleted int = NULL OUTPUT
AS
BEGIN
 -- Deletes content older than the retention period, in small batches that each commit on their own, so the
 -- log only ever holds one batch. Call it again while @more_remaining = 1. @retention_days = 0 deletes it all.
 -- The access audit is expired only when @audit_retention_days names a period: NULL or 0 keeps all of it, so
 -- deleting content at once never deletes the record of who read it.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 SET IMPLICIT_TRANSACTIONS OFF;
 SELECT @bodies_deleted = 0, @summaries_deleted = 0, @more_remaining = 0, @audit_deleted = 0;
 IF ISNULL(IS_MEMBER(N'db_datawriter'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51121, N'expire_content: only the importer identity (db_datawriter) or a database owner can expire conversation content.', 1;
 IF @@TRANCOUNT > 0
  THROW 51122, N'expire_content: call this outside a transaction, so that each batch commits on its own and the log stays small.', 1;
 IF @retention_days IS NULL OR @retention_days NOT BETWEEN 0 AND 3650
  THROW 51123, N'expire_content: @retention_days must be between 0 (delete everything) and 3650.', 1;
 IF @batch_size IS NULL OR @batch_size NOT BETWEEN 1 AND 4000
  THROW 51124, N'expire_content: @batch_size must be between 1 and 4000, which keeps each batch below lock escalation.', 1;
 IF @max_batches IS NULL OR @max_batches NOT BETWEEN 1 AND 1000
  THROW 51125, N'expire_content: @max_batches must be between 1 and 1000.', 1;
 IF @audit_retention_days IS NOT NULL AND @audit_retention_days <> 0 AND @audit_retention_days NOT BETWEEN 30 AND 3650
  THROW 51126, N'expire_content: @audit_retention_days must be 0 or NULL (keep the access audit) or between 30 and 3650.', 1;
 DECLARE @cutoff datetime = CASE WHEN @retention_days = 0 THEN CONVERT(datetime, '99991231', 112)
                                 ELSE DATEADD(DAY, -@retention_days, SYSUTCDATETIME()) END;
 DECLARE @audit_cutoff datetime2(3) = CASE WHEN ISNULL(@audit_retention_days, 0) = 0 THEN NULL
                                           ELSE DATEADD(DAY, -@audit_retention_days, SYSUTCDATETIME()) END;
 DECLARE @batch int = 0, @b int, @s int, @a int;
 WHILE @batch < @max_batches
 BEGIN
  SET @batch += 1;
  DELETE TOP (@batch_size) FROM conversation_content.interaction_bodies WHERE created_utc < @cutoff OPTION (RECOMPILE);
  SET @b = @@ROWCOUNT;
  DELETE TOP (@batch_size) FROM conversation_content.response_summaries WHERE created_utc < @cutoff OPTION (RECOMPILE);
  SET @s = @@ROWCOUNT;
  SET @a = 0;
  IF @audit_cutoff IS NOT NULL
  BEGIN
   DELETE TOP (@batch_size) FROM conversation_content.read_audit WHERE read_utc < @audit_cutoff OPTION (RECOMPILE);
   SET @a = @@ROWCOUNT;
  END;
  SET @bodies_deleted += @b;
  SET @summaries_deleted += @s;
  SET @audit_deleted += @a;
  IF @b < @batch_size AND @s < @batch_size AND @a < @batch_size BREAK;
 END;
 IF EXISTS (SELECT 1 FROM conversation_content.interaction_bodies WHERE created_utc < @cutoff)
    OR EXISTS (SELECT 1 FROM conversation_content.response_summaries WHERE created_utc < @cutoff)
    OR (@audit_cutoff IS NOT NULL AND EXISTS (SELECT 1 FROM conversation_content.read_audit WHERE read_utc < @audit_cutoff))
  SET @more_remaining = 1;
 UPDATE conversation_content.capture_state
 SET last_expiry_utc = SYSUTCDATETIME(), last_expired_bodies = @bodies_deleted, last_expired_summaries = @summaries_deleted,
     last_expired_audit_rows = @audit_deleted
 WHERE singleton = 1;
END;
GO

-- AddCopilotConversationContent.ContentStatus_Sql
CREATE OR ALTER PROCEDURE conversation_content.get_content_status
AS
BEGIN
 -- Whether content is being captured, since when, and the oldest and newest content held. Never any content.
 SET NOCOUNT ON;
 SELECT
  CAST(ISNULL(c.full_capture_enabled, 0) AS bit) AS full_capture_enabled,
  CAST(ISNULL(c.summaries_enabled, 0) AS bit) AS summaries_enabled,
  c.retention_days, c.full_capture_since_utc, c.summaries_since_utc, c.summary_model_deployment,
  c.last_cycle_utc, c.last_expiry_utc, c.last_expired_bodies, c.last_expired_summaries,
  c.audit_retention_days, c.last_expired_audit_rows,
  (SELECT MIN(created_utc) FROM conversation_content.interaction_bodies) AS oldest_body_utc,
  (SELECT MAX(created_utc) FROM conversation_content.interaction_bodies) AS newest_body_utc,
  (SELECT MIN(created_utc) FROM conversation_content.response_summaries) AS oldest_summary_utc,
  (SELECT MAX(created_utc) FROM conversation_content.response_summaries) AS newest_summary_utc,
  CAST(CASE WHEN IS_MEMBER(N'conversation_content_reader') = 1 OR DATABASE_PRINCIPAL_ID() = 1 THEN 1 ELSE 0 END AS bit) AS caller_is_reader
 FROM (SELECT 1 AS one) AS o
 LEFT JOIN conversation_content.capture_state c ON c.singleton = 1;
END;
GO

-- AddCopilotConversationContent.ReadAccessAudit_Sql
CREATE OR ALTER PROCEDURE conversation_content.read_access_audit
 @from_utc datetime2(3),
 @to_utc datetime2(3),
 @max_rows int = 1000
AS
BEGIN
 -- Who read conversation content, when, why, about whom and how much. Holds no message text.
 SET NOCOUNT ON;
 IF ISNULL(IS_MEMBER(N'conversation_content_auditor'), 0) <> 1
    AND ISNULL(IS_MEMBER(N'db_datawriter'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51141, N'read_access_audit: reading the access audit needs membership of the conversation_content_auditor database role.', 1;
 IF @from_utc IS NULL OR @to_utc IS NULL OR @to_utc <= @from_utc
  THROW 51142, N'read_access_audit: give a date range, with @from_utc before @to_utc.', 1;
 IF @max_rows IS NULL OR @max_rows NOT BETWEEN 1 AND 10000
  THROW 51143, N'read_access_audit: @max_rows must be between 1 and 10000.', 1;
 SELECT TOP (@max_rows) id AS audit_id, read_utc, completed_utc, access_path, original_login, database_user,
  portal_user_upn, portal_user_object_id, client_app, client_host, purpose, scope_user_id, scope_agent_id,
  scope_from_utc, scope_to_utc, kinds, max_rows, rows_returned, content_items_returned
 FROM conversation_content.read_audit
 WHERE read_utc >= @from_utc AND read_utc < @to_utc
 ORDER BY read_utc DESC, id DESC
 OPTION (RECOMPILE);
END;
GO

-- AddCopilotConversationContent.Up_Grants_Sql
SET NOCOUNT ON;
GRANT EXECUTE ON OBJECT::conversation_content.read_conversations TO conversation_content_reader;
GRANT EXECUTE ON OBJECT::conversation_content.get_content_status TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_interactions TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_types TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_sessions TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_chats TO conversation_content_reader;
GRANT EXECUTE ON OBJECT::conversation_content.read_access_audit TO conversation_content_auditor;
GRANT EXECUTE ON OBJECT::conversation_content.get_content_status TO conversation_content_auditor;
GO

/* =====================================================================================================
   Record the migration in __MigrationHistory.

   The guard checks SCHEMA only: the schema and its owner, both roles, the DENY to public, every table,
   index, table type and procedure the migration creates, and the grants to the two roles must exist,
   and the predecessor must be stamped. It never checks data. It is reached on every path, including a
   re-run against a database that is already up to date. The model blob is copied from the
   predecessor's row, because this migration does not change the EF model: its .resx snapshot is
   byte-identical to the predecessor's.
   ===================================================================================================== */
IF NOT EXISTS (SELECT 1 FROM sys.schemas AS s JOIN sys.database_principals AS p ON p.principal_id = s.principal_id
               WHERE s.name = N'conversation_content' AND p.name = N'conversation_content_owner'
               AND p.type = N'S' AND p.authentication_type = 0)
 OR NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'conversation_content_reader' AND type = N'R')
 OR NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'conversation_content_auditor' AND type = N'R')
 OR (SELECT COUNT(*) FROM sys.database_permissions
     WHERE class = 3 AND major_id = SCHEMA_ID(N'conversation_content') AND grantee_principal_id = 0 AND state = 'D'
     AND permission_name IN (N'SELECT', N'INSERT', N'UPDATE', N'DELETE')) <> 4
 OR OBJECT_ID(N'conversation_content.capture_state', N'U') IS NULL
 OR OBJECT_ID(N'conversation_content.interaction_bodies', N'U') IS NULL
 OR OBJECT_ID(N'conversation_content.response_summaries', N'U') IS NULL
 OR OBJECT_ID(N'conversation_content.read_audit', N'U') IS NULL
 OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'conversation_content.interaction_bodies') AND name = N'IX_conversation_content_interaction_bodies_created_utc')
 OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'conversation_content.response_summaries') AND name = N'IX_conversation_content_response_summaries_created_utc')
 OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'conversation_content.read_audit') AND name = N'IX_conversation_content_read_audit_read_utc')
 OR TYPE_ID(N'conversation_content.interaction_body_list') IS NULL
 OR TYPE_ID(N'conversation_content.response_summary_list') IS NULL
 OR OBJECT_ID(N'conversation_content.record_capture_state', N'P') IS NULL
 OR OBJECT_ID(N'conversation_content.capture_interaction_bodies', N'P') IS NULL
 OR OBJECT_ID(N'conversation_content.capture_response_summaries', N'P') IS NULL
 OR OBJECT_ID(N'conversation_content.read_conversations', N'P') IS NULL
 OR OBJECT_ID(N'conversation_content.expire_content', N'P') IS NULL
 OR OBJECT_ID(N'conversation_content.get_content_status', N'P') IS NULL
 OR OBJECT_ID(N'conversation_content.read_access_audit', N'P') IS NULL
 OR NOT EXISTS (SELECT 1 FROM sys.database_permissions
                WHERE class = 1 AND major_id = OBJECT_ID(N'conversation_content.read_conversations') AND state = 'G'
                AND permission_name = N'EXECUTE' AND grantee_principal_id = DATABASE_PRINCIPAL_ID(N'conversation_content_reader'))
 OR NOT EXISTS (SELECT 1 FROM sys.database_permissions
                WHERE class = 1 AND major_id = OBJECT_ID(N'conversation_content.read_access_audit') AND state = 'G'
                AND permission_name = N'EXECUTE' AND grantee_principal_id = DATABASE_PRINCIPAL_ID(N'conversation_content_auditor'))
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - the conversation_content schema is incomplete: its owner, a role, the DENY to public, a table, index, table type, procedure or grant is missing. Read the errors above (sqlcmd and SSMS carry on past a failed batch, so the first error may be further up), then re-run this script as dbo or a member of db_owner; every step is guarded.', 16, 1) WITH NOWAIT;
END
ELSE IF EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId = N'202612041500001_AddCopilotConversationContent')
BEGIN
    RAISERROR('AddCopilotConversationContent: __MigrationHistory is already stamped; nothing to do.', 0, 1) WITH NOWAIT;
END
ELSE IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId = N'202610230900001_AddCopilotCostPreview')
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - prerequisite migration 202610230900001_AddCopilotCostPreview is not stamped in __MigrationHistory. Run the manual scripts in migration-id order, then re-run this script.', 16, 1) WITH NOWAIT;
END
ELSE
BEGIN
    INSERT dbo.__MigrationHistory(MigrationId,ContextKey,Model,ProductVersion)
    SELECT '202612041500001_AddCopilotConversationContent',ContextKey,Model,ProductVersion
    FROM dbo.__MigrationHistory WHERE MigrationId='202610230900001_AddCopilotCostPreview';
    RAISERROR('AddCopilotConversationContent: stamped __MigrationHistory.', 0, 1) WITH NOWAIT;
END

-- Restore the session. SET NOEXEC OFF still executes under NOEXEC, so this is reached even when the
-- pre-flight above turned NOEXEC on and skipped everything in between.
SET NOEXEC OFF;
