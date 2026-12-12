/* =====================================================================================================
   MANUAL SQL UPGRADE SCRIPT
   Migration: 202612041500001_AddCopilotConversationContent
   Predecessor: 202612041400001_IndexAgentProfileLookups
   =====================================================================================================
   For operators / DBAs who upgrade the Analytics database BY HAND instead of running the installer. It
   applies the migration's SQL verbatim (AddCopilotConversationContent.Up_Security_Sql, Up_Tables_Sql,
   Up_ForeignKeys_Sql, one batch per procedure, Up_Grants_Sql and Up_Validate_Sql), then stamps
   __MigrationHistory so EF (DatabaseUpgrader / MigrateDatabaseToLatestVersion) and the web app Health
   page treat it as applied.

   RUN AS dbo OR AS A MEMBER OF db_owner
     The script creates a user without login, three database roles and a schema, which needs CONTROL on
     the database. Run by anyone else it changes nothing and stops with "NOT stamped".

   STOP THE OFFICE 365 IMPORTER FIRST
     Linking the new tables to dbo.copilot_interactions and dbo.copilot_interaction_user_watermarks needs
     a brief schema lock on each, which a running import or a long report query can hold. Each attempt
     limits its lock requests: for the first 10 seconds it takes a lock only if it is free, then it
     waits at most a second per request. While a request waits, later queries on that table queue
     behind it, and once it has the lock they wait until it commits, normally a moment. The step's
     check for the links still missing sets no lock time-out of its own: the first check uses the
     session's, and the ones after a failed attempt wait without limit. So run the script in a session
     with no LOCK_TIMEOUT set (the default; SELECT @@LOCK_TIMEOUT returns -1): with one set, the step can
     stop before its first attempt, while SQL Server compiles it or at that first check, with a plain
     1222 ("Lock request time out period exceeded") and no [51150] marker, and sqlcmd -b stops there. Run
     it with no command time-out too (sqlcmd and SSMS have none by default; don't pass sqlcmd -t, and
     leave SSMS's Execution time-out at 0): a client's time-out, or a cancel, ends a step that is waiting
     for a lock without an error the script can catch, and sqlcmd -b does not stop at its own time-out -
     it prints "Timeout expired", runs the next batch and can exit with 0. In a client that carries on
     after either, the check after the step stops the script and stamps nothing unless it confirms that
     all three links exist by then (another session can finish adding them). It says "NOT stamped - could
     not check that conversation content is linked" when it records an error reading the links, such as
     the same lock time-out, and "NOT stamped - the check that conversation content is linked ... did not
     finish" when it records no result, as when the client ends it. After either message, act on the
     first error before it, if there is one other than a client's time-out or cancel, and wait until any
     other session's change that held up the check has finished. Then run the script again in a new
     session, with no lock time-out and no command time-out.
     30 seconds is a retry budget, checked each time an attempt fails in a way
     it retries (a lock time-out, a deadlock, or error 1750). Past it, the script raises its [51150]
     marker (SQL Server reports error 50000), followed by SQL Server's own errors, which say why.
     sqlcmd -b stops there, with exit code 1. In a client that carries on past a failed batch (SSMS, or
     sqlcmd without -b), the check after the step then reports "NOT stamped" and stops the script,
     unless it confirms that all three links exist by then (another session can finish adding them):
     the run then carries on with the rest of the upgrade. It finds each link by its name and table
     only: one of the right name that is disabled, or does not cascade, lets the run carry on, and the
     validation at the end then refuses to stamp unless an enabled, cascading link that maps the same
     column to the same table and column exists, whatever its name. A run that finished ends with
     "stamped __MigrationHistory." or
     "__MigrationHistory is already stamped; nothing to do.", in output that shows informational
     messages: both are severity 0, which the ODBC sqlcmd hides at -m 1 or any higher level. Where they
     are hidden, look for this migration's row in __MigrationHistory. Either way, judge a re-run by its
     errors and exit code: a row that an earlier run wrote stays after a failed one, and "already
     stamped" says only that the row exists, not that this run's batches succeeded. If SQL Server's
     errors show lock contention ("Lock request time out period exceeded", or a deadlock), stop the
     Office 365 importer WebJob, let long queries finish and run the script again (everything already
     created is kept). If they show anything else, such as 1785 (a key that would cause cycles or
     multiple cascade paths), fix that first. Then deploy the matching binaries and start the importer.

   RUN IT OUTSIDE A TRANSACTION
     Each step commits on its own, and the step that links the new tables to dbo.copilot_interactions and
     dbo.copilot_interaction_user_watermarks rolls back its own work each time it has to wait for a lock,
     which would roll back an open transaction of yours with it. So, started inside a transaction
     (including one SSMS opened for you because SET IMPLICIT_TRANSACTIONS is on), the script changes
     nothing and stops with "NOT stamped": commit or roll back first (SELECT @@TRANCOUNT shows it). Run
     to its end in the same session (SSMS, or sqlcmd without -b), it leaves that transaction open, with
     your work in it, whether XACT_ABORT is on or off, in a session whose lock time-out is -1 (the
     default) or 0. A positive one is left as it is, and SQL Server can still end a deadlock by rolling
     the transaction back: run it from a new session at the default. A client that disconnects at the
     error, such as sqlcmd -b, ends the session, and SQL Server rolls the transaction back. One that
     stops at the error but keeps the session (SSMS's :on error exit) leaves NOEXEC on: run the script's
     last batch in that session before you end the transaction. For a command-line run, use a new
     connection with no transaction open. The script turns IMPLICIT_TRANSACTIONS off for its session.
     The step that links the new tables sets its own lock time-outs and puts the default, -1 (wait for
     ever), back when it ends, whatever the session had before. An error that ends the step before its
     first attempt keeps the session's own: a plain 1222 can, when SQL Server gives up compiling the
     step, or at its first check with XACT_ABORT on. A client that ends the step can leave 0 or 1000, and
     its transaction open (the check after the step rolls that back).

   RUN ORDER
     Run every manual script in migration-id order. The prerequisite is
     202612041400001_IndexAgentProfileLookups, which must already be stamped in __MigrationHistory.
     Without it this script creates nothing and stops with "NOT stamped", even where this migration's own
     row is already there.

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
       - Database role conversation_content_service, for the analytics service identity: it stores, expires
         and (for the web portal) reads content. db_datawriter is NOT enough.
       - conversation_content.user_reads: for each person, the period over which the importer has read
         their conversations while capture was on, so that a period with no conversations can be told from
         one nobody read. Deleting the person's Copilot interaction watermark (a user purge) deletes it.
       - Six empty tables (capture_state, interaction_bodies, response_summaries, capture_gaps, read_audit,
         user_reads), four table types and thirteen procedures.
       - Finally conversation_content.validate_install checks all of it; the script stamps only if it passes.
     dbo and members of db_owner, db_ddladmin and db_securityadmin administer this database and can lift
     these controls; they are trusted.

   AFTER THE UPGRADE (synthetic names)
     The installer adds the App Service's managed identity to conversation_content_service. If you upgrade
     by hand and do not run the installer afterwards, add it yourself. With SQL authentication, the
     installer's SQL login connects as the database's dbo and needs nothing; if the analytics service now
     connects with a less privileged login that isn't a db_owner member, add that login's database user
     to the role instead:
       ALTER ROLE conversation_content_service ADD MEMBER [contoso-analytics-web];
     Give someone audited read access to conversation content:
       ALTER ROLE conversation_content_reader ADD MEMBER [someone@contoso.com];

   CLASSIFICATION: PURELY ADDITIVE
     A new schema with new empty tables, their indexes, table types, procedures, a user without login and
     three roles. Nothing existing is altered, rebuilt or dropped, so there is no "before" query to measure
     and the benchmark gate for performance-motivated schema changes does not apply.

   UPGRADE TIME
     Seconds, on a tenant of any size and any SQL Server edition: creating empty tables does not depend
     on how much data the database already holds, and adding a foreign key from an empty table checks no
     rows. Each step commits on its own, so what sets the time is how fast the transaction log is written:
     a few seconds on a quiet server, up to about a minute when the log disk is saturated. The only other
     wait is the schema lock above.

   RETENTION
     The importer deletes conversation content older than its retention setting (30 days by default)
     every cycle, in small batches, and reads never return content older than that. Deleting a Copilot
     interaction (user purge, data clean-up) deletes its content with it.

   ROLLING BACK
     The migration has no automatic Down(): content and its access audit are never dropped by a rollback.
     A build without conversation content, such as any stable release before the first that includes
     PR #968, ignores the schema and doesn't expire content. So before you roll back to one, delete the
     content. Deleting it does not switch capture off, and a running importer can store content again
     straight after. So first stop the Office 365 importer WebJob, wait until it has stopped, and keep
     it stopped until that build is deployed. Or switch full capture and summaries off, wait for a
     cycle's maintenance line to say "full capture off" and "summaries off" (or for
     full_capture_enabled and summaries_enabled to be 0 in conversation_content.capture_state), and
     keep them off. Then, to delete all content at once, as dbo:
       DECLARE @more bit = 1;
       WHILE @more = 1 EXEC conversation_content.expire_content @retention_days = 0, @more_remaining = @more OUTPUT;
     A build that has conversation content keeps expiring it, so rolling back to one needs none of this.

   SAFE TO RE-RUN
     Every step is guarded or idempotent, and repairs what an interrupted run left missing. Re-running the
     script against an upgraded database keeps the content, the readers and the stamp, and applies the
     script's procedures and grants again. Judge a re-run by its errors and exit code: "already stamped"
     says only that the row exists.
   ===================================================================================================== */

SET NOCOUNT ON;
SET IMPLICIT_TRANSACTIONS OFF;
SET QUOTED_IDENTIFIER ON;

/* =====================================================================================================
   PRE-FLIGHT - runs BEFORE anything is created.

   sqlcmd and SSMS do NOT stop at an error: they abandon the failing batch and carry on with the next
   one. So a RAISERROR or THROW alone does not prevent an out-of-order run. SET NOEXEC ON is what makes
   the failure real: every following batch is compiled but not executed, and the SET NOEXEC OFF at the
   very end of the script restores the session.

   Because those batches are still compiled, a refused run can also print
   'Cannot find data type conversation_content.interaction_body_list' (or response_summary_list,
   user_read_list or interaction_id_list) and 'Must declare the table variable "@bodies"' (or
   "@summaries", "@reads" or "@ids") after the first error. They come from compiling four procedures
   whose parameter types were never created.
   Nothing has been changed: act on the FIRST error, then run the script again.

   The check for an open transaction is a batch of its own, with the SET statements above, because it
   reads no table. A batch that names a table has to lock it to compile, so in a session with a
   LOCK_TIMEOUT, another session's schema change on __MigrationHistory fails the whole of the next batch
   before any of its checks runs. Had this check been in it, the script would have carried on inside
   the caller's transaction.

   When it refuses, this check also turns XACT_ABORT off, if it is on, and a lock time-out of -1 (wait for
   ever, the default) into 0. The batches it skips are still
   compiled, and compiling one locks the tables it names. With XACT_ABORT on, an error compiling one (the
   missing types above, or a lock time-out) would make SQL Server roll back the caller's transaction, which
   the refusal leaves to its owner. Waiting for such a lock could deadlock with a session that waits for
   the caller, and SQL Server can end a deadlock by rolling back the caller's transaction. With a time-out
   of 0 the compile fails at once instead, with "Lock request time out period exceeded", which changes
   nothing. A positive time-out is left as it is (SET LOCK_TIMEOUT takes only a constant, so only -1 can
   be put back), and a deadlock can still end a wait in it: run the script from a new session at the
   default. What to put back is kept in the session context. If it is too full for that, the check says
   what to run when the script ends: neither the last batch nor the next run's first batch can put the
   settings back, so run that yourself once NOEXEC is off. After a refusal that turned -1 into 0 and
   recorded it, those batches put -1 back over a time-out of 0, even one the session set after the
   refusal: set a 0 of your own only after the last batch has run.

   A client that stops at the refusal and keeps the session (SSMS's :on error exit, for example) leaves
   NOEXEC on, and these settings changed: the refusal says to run the last batch on its own, which puts
   back what the refusal recorded. Until NOEXEC is off, SQL Server skips almost everything the session
   sends, even a COMMIT (SET NOEXEC OFF and a few other SET options, such as QUOTED_IDENTIFIER, still take
   effect), so a new run of the whole script there upgrades and stamps nothing, and can stop before its
   last batch: SQL Server still compiles each batch it skips, and such a client stops at an error doing so
   (the missing types above, or a lock time-out). Once NOEXEC is off, the next run's first batch puts back
   what the refusal recorded before it does anything else.

   Every read of __MigrationHistory is WITH (READCOMMITTEDLOCK), whatever the session's isolation level.
   Under READ UNCOMMITTED, another session's unfinished stamp of the prerequisite would pass for one, and
   the stamp at the end would copy it: if that session then rolled back, this migration would be recorded
   without its prerequisite. The hint makes the read wait for that session instead.
   ===================================================================================================== */
DECLARE @restore nvarchar(40) = CONVERT(nvarchar(40), SESSION_CONTEXT(N'AddCopilotConversationContent.restore'));
IF @restore IS NOT NULL
BEGIN
    -- An earlier run refused a transaction in this session, and its client stopped before the last batch.
    EXEC sys.sp_set_session_context @key = N'AddCopilotConversationContent.restore', @value = NULL;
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
            EXEC sys.sp_set_session_context @key = N'AddCopilotConversationContent.restore', @value = @restore;
        END TRY
        BEGIN CATCH
            DECLARE @why nvarchar(2048) = ERROR_MESSAGE();
            RAISERROR('AddCopilotConversationContent: this session''s settings could not be recorded for the script''s last batch to put back (%s). When the script ends, run this in the same session: %s', 16, 1, @why, @restore) WITH NOWAIT;
        END CATCH;
    END
    RAISERROR('AddCopilotConversationContent: NOT stamped - run this script outside a transaction. This session has a transaction open (SELECT @@TRANCOUNT shows it), and a step of this upgrade that has to wait for a lock rolls back its own work, which would roll back yours with it. Commit or roll back that transaction, then run the script again. Nothing has been changed. If your client stopped at this error, first run the script''s last batch (from SET NOEXEC OFF; to the end) on its own in this session: until then SQL Server skips almost everything you run in it, even a COMMIT. Running the whole script again there upgrades and stamps nothing, and an error compiling a batch it skips can stop your client before that last batch.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END
GO

IF OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - dbo.__MigrationHistory does not exist, so this does not look like an Analytics database. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId = N'202612041400001_IndexAgentProfileLookups')
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - prerequisite migration 202612041400001_IndexAgentProfileLookups is not stamped in __MigrationHistory. Run the manual scripts in migration-id order. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END

IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - this upgrade creates a schema, its owner and three database roles, which needs CONTROL on the database. Run it as dbo or as a member of db_owner. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END

IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'conversation_content_owner' AND NOT (type = N'S' AND authentication_type = 0))
   OR EXISTS (SELECT 1 FROM sys.database_principals WHERE name IN (N'conversation_content_reader', N'conversation_content_auditor', N'conversation_content_service') AND type <> N'R')
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - a database principal called conversation_content_owner, conversation_content_reader, conversation_content_auditor or conversation_content_service already exists with the wrong type. The owner must be a user without login and the other three database roles. Rename or drop it, then re-run this script. Nothing has been changed.', 16, 1) WITH NOWAIT;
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
           WHERE name IN (N'conversation_content_reader', N'conversation_content_auditor', N'conversation_content_service')
           AND type <> N'R')
 THROW 51100, N'AddCopilotConversationContent: NOT applied - conversation_content_reader, conversation_content_auditor or conversation_content_service already exists and is not a database role. Rename or drop it, then run the upgrade again. Nothing has been changed.', 1;
IF DATABASE_PRINCIPAL_ID(N'conversation_content_owner') IS NULL
 CREATE USER conversation_content_owner WITHOUT LOGIN;
IF DATABASE_PRINCIPAL_ID(N'conversation_content_reader') IS NULL
 CREATE ROLE conversation_content_reader AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'conversation_content_auditor') IS NULL
 CREATE ROLE conversation_content_auditor AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'conversation_content_service') IS NULL
 CREATE ROLE conversation_content_service AUTHORIZATION dbo;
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
  full_capture_since_utc datetime2(7) NULL,
  summaries_since_utc datetime2(7) NULL,
  summary_model_deployment nvarchar(128) NULL,
  audit_retention_days int NULL,
  last_cycle_utc datetime2(7) NULL,
  covered_from_utc datetime2(7) NULL,
  last_expiry_utc datetime2(0) NULL,
  last_audit_expiry_utc datetime2(0) NULL,
  failed_bodies bigint NOT NULL CONSTRAINT DF_conversation_content_capture_state_failed_bodies DEFAULT (0),
  failed_summaries bigint NOT NULL CONSTRAINT DF_conversation_content_capture_state_failed_summaries DEFAULT (0),
  last_capture_failure_utc datetime2(0) NULL,
  content_lost_before_utc datetime2(7) NULL,
  CONSTRAINT PK_conversation_content_capture_state PRIMARY KEY CLUSTERED (singleton),
  CONSTRAINT CK_conversation_content_capture_state_singleton CHECK (singleton = 1),
  CONSTRAINT CK_conversation_content_capture_state_retention CHECK (retention_days BETWEEN 1 AND 3650),
  CONSTRAINT CK_conversation_content_capture_state_audit_retention
   CHECK (audit_retention_days IS NULL OR audit_retention_days = 0 OR audit_retention_days BETWEEN 30 AND 3650));
-- A capture_state of the earlier shape, without the content-loss bound (the point before which content may already
-- have been deleted), gets it.
IF COL_LENGTH(N'conversation_content.capture_state', N'content_lost_before_utc') IS NULL
 ALTER TABLE conversation_content.capture_state ADD content_lost_before_utc datetime2(7) NULL;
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
  CONSTRAINT CK_conversation_content_interaction_bodies_kind CHECK (kind IN (1, 2)),
  CONSTRAINT CK_conversation_content_interaction_bodies_format CHECK (content_format IN (1, 2, 3)),
  CONSTRAINT CK_conversation_content_interaction_bodies_chars CHECK (char_count >= 0));
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'conversation_content.interaction_bodies')
               AND name = N'IX_conversation_content_interaction_bodies_created_utc')
 CREATE INDEX IX_conversation_content_interaction_bodies_created_utc ON conversation_content.interaction_bodies (created_utc)
  INCLUDE (kind);
IF OBJECT_ID(N'conversation_content.response_summaries', N'U') IS NULL
 CREATE TABLE conversation_content.response_summaries (
  interaction_id int NOT NULL,
  created_utc datetime NOT NULL,
  outcome tinyint NOT NULL,
  summary nvarchar(1000) NULL,
  model_deployment nvarchar(128) NOT NULL,
  summarised_utc datetime2(0) NOT NULL CONSTRAINT DF_conversation_content_response_summaries_summarised_utc DEFAULT (SYSUTCDATETIME()),
  CONSTRAINT PK_conversation_content_response_summaries PRIMARY KEY CLUSTERED (interaction_id) WITH (DATA_COMPRESSION = ROW),
  CONSTRAINT CK_conversation_content_response_summaries_outcome
   CHECK ((outcome = 1 AND summary IS NOT NULL) OR (outcome IN (2, 3) AND summary IS NULL)));
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'conversation_content.response_summaries')
               AND name = N'IX_conversation_content_response_summaries_created_utc')
 CREATE INDEX IX_conversation_content_response_summaries_created_utc ON conversation_content.response_summaries (created_utc)
  WITH (DATA_COMPRESSION = ROW);
IF OBJECT_ID(N'conversation_content.capture_gaps', N'U') IS NULL
 CREATE TABLE conversation_content.capture_gaps (
  id bigint IDENTITY(1, 1) NOT NULL,
  recorded_utc datetime2(0) NOT NULL CONSTRAINT DF_conversation_content_capture_gaps_recorded_utc DEFAULT (SYSUTCDATETIME()),
  content_kind tinyint NOT NULL,
  reason tinyint NOT NULL,
  items int NOT NULL,
  oldest_created_utc datetime NOT NULL,
  newest_created_utc datetime NOT NULL,
  CONSTRAINT PK_conversation_content_capture_gaps PRIMARY KEY CLUSTERED (id),
  CONSTRAINT CK_conversation_content_capture_gaps_kind CHECK (content_kind IN (1, 2)),
  CONSTRAINT CK_conversation_content_capture_gaps_reason CHECK (reason IN (1, 2, 3)),
  CONSTRAINT CK_conversation_content_capture_gaps_items CHECK (items > 0),
  CONSTRAINT CK_conversation_content_capture_gaps_range CHECK (oldest_created_utc <= newest_created_utc));
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'conversation_content.capture_gaps')
               AND name = N'IX_conversation_content_capture_gaps_newest_created_utc')
 CREATE INDEX IX_conversation_content_capture_gaps_newest_created_utc ON conversation_content.capture_gaps (newest_created_utc)
  INCLUDE (content_kind, oldest_created_utc, items);
ELSE IF (SELECT COUNT(*) FROM sys.index_columns ic
         JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
         JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
         WHERE i.object_id = OBJECT_ID(N'conversation_content.capture_gaps')
           AND i.name = N'IX_conversation_content_capture_gaps_newest_created_utc' AND ic.is_included_column = 1
           AND c.name IN (N'content_kind', N'oldest_created_utc', N'items')) < 3
 -- An index of the earlier shape, without the columns get_content_status reads, is rebuilt with them.
 CREATE INDEX IX_conversation_content_capture_gaps_newest_created_utc ON conversation_content.capture_gaps (newest_created_utc)
  INCLUDE (content_kind, oldest_created_utc, items) WITH (DROP_EXISTING = ON);
IF OBJECT_ID(N'conversation_content.read_audit', N'U') IS NULL
 CREATE TABLE conversation_content.read_audit (
  id bigint IDENTITY(1, 1) NOT NULL,
  requested_utc datetime2(3) NOT NULL CONSTRAINT DF_conversation_content_read_audit_requested_utc DEFAULT (SYSUTCDATETIME()),
  access_path tinyint NOT NULL,
  original_login nvarchar(256) NOT NULL,
  database_user nvarchar(256) NOT NULL,
  asserted_user_upn nvarchar(256) NULL,
  asserted_user_object_id uniqueidentifier NULL,
  client_app nvarchar(256) NULL,
  client_host nvarchar(256) NULL,
  reason_code tinyint NOT NULL,
  case_reference nvarchar(100) NULL,
  scope_user_id int NULL,
  scope_from_utc datetime NOT NULL,
  scope_to_utc datetime NOT NULL,
  kinds tinyint NOT NULL,
  max_rows int NOT NULL,
  cursor_in_created_utc datetime NULL,
  cursor_in_interaction_id int NULL,
  materialized_utc datetime2(3) NULL,
  rows_materialized int NULL,
  content_items_materialized int NULL,
  cursor_out_created_utc datetime NULL,
  cursor_out_interaction_id int NULL,
  CONSTRAINT PK_conversation_content_read_audit PRIMARY KEY CLUSTERED (id),
  CONSTRAINT CK_conversation_content_read_audit_path CHECK (access_path IN (1, 2)),
  CONSTRAINT CK_conversation_content_read_audit_reason CHECK (reason_code BETWEEN 1 AND 5),
  CONSTRAINT CK_conversation_content_read_audit_asserted_user
   CHECK (access_path = 1 OR (asserted_user_upn IS NOT NULL AND asserted_user_object_id IS NOT NULL)));
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'conversation_content.read_audit')
               AND name = N'IX_conversation_content_read_audit_requested_utc')
 CREATE INDEX IX_conversation_content_read_audit_requested_utc ON conversation_content.read_audit (requested_utc);
IF OBJECT_ID(N'conversation_content.user_reads', N'U') IS NULL
 CREATE TABLE conversation_content.user_reads (
  user_id int NOT NULL,
  read_from_utc datetime2(7) NOT NULL,
  read_to_utc datetime2(7) NOT NULL,
  CONSTRAINT PK_conversation_content_user_reads PRIMARY KEY CLUSTERED (user_id),
  CONSTRAINT CK_conversation_content_user_reads_range CHECK (read_from_utc <= read_to_utc));
IF TYPE_ID(N'conversation_content.interaction_body_list') IS NULL
 CREATE TYPE conversation_content.interaction_body_list AS TABLE (
  interaction_id int NOT NULL PRIMARY KEY,
  graph_created_utc datetime2(7) NOT NULL,
  content_format tinyint NOT NULL,
  char_count int NOT NULL,
  body varbinary(max) NOT NULL);
IF TYPE_ID(N'conversation_content.response_summary_list') IS NULL
 CREATE TYPE conversation_content.response_summary_list AS TABLE (
  interaction_id int NOT NULL PRIMARY KEY,
  graph_created_utc datetime2(7) NOT NULL,
  outcome tinyint NOT NULL,
  summary nvarchar(1000) NULL,
  model_deployment nvarchar(128) NOT NULL);
IF TYPE_ID(N'conversation_content.user_read_list') IS NULL
 CREATE TYPE conversation_content.user_read_list AS TABLE (
  user_id int NOT NULL PRIMARY KEY,
  window_from_utc datetime2(7) NOT NULL,
  read_to_utc datetime2(7) NOT NULL);
IF TYPE_ID(N'conversation_content.interaction_id_list') IS NULL
 CREATE TYPE conversation_content.interaction_id_list AS TABLE (
  interaction_id int NOT NULL PRIMARY KEY,
  graph_created_utc datetime2(7) NOT NULL);
GO

-- AddCopilotConversationContent.Up_ForeignKeys_Sql
SET NOCOUNT ON;
-- Adding a foreign key needs a schema-modification lock on the table it refers to: dbo.copilot_interactions for the
-- content, dbo.copilot_interaction_user_watermarks for the record of whose conversations have been read. An import or
-- a report query on that table holds a lock the schema lock has to wait for, and while such a lock request waits,
-- every later query on the table queues behind it. So this batch never waits long: for 10 seconds it takes a lock
-- only if it is free (retrying every 100 ms), then for 20 seconds it waits at most 1 second per attempt, with a
-- 1 second pause between attempts. The two keys to dbo.copilot_interactions go in one transaction, so that lock is
-- taken once; the key to the watermarks has a transaction of its own, so no lock on one table is held while waiting
-- for the other. 30 seconds is a retry budget, checked when an attempt fails in a way it retries (a lock time-out,
-- a deadlock, or 1750, which a lock time-out raises and so does a key that cannot be created): past it, the batch
-- raises its [51150] marker (SQL Server reports error 50000) and re-raises SQL Server's own error, which says why.
-- A re-run adds whichever key is still missing.
DECLARE @started datetime2(3) = SYSUTCDATETIME();
WHILE NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_interaction_bodies_interaction'
                  AND parent_object_id = OBJECT_ID(N'conversation_content.interaction_bodies'))
   OR NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_response_summaries_interaction'
                  AND parent_object_id = OBJECT_ID(N'conversation_content.response_summaries'))
   OR NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_user_reads_user'
                  AND parent_object_id = OBJECT_ID(N'conversation_content.user_reads'))
BEGIN
 IF SYSUTCDATETIME() < DATEADD(SECOND, 10, @started) SET LOCK_TIMEOUT 0; ELSE SET LOCK_TIMEOUT 1000;
 BEGIN TRY
  IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_interaction_bodies_interaction'
                 AND parent_object_id = OBJECT_ID(N'conversation_content.interaction_bodies'))
     OR NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_response_summaries_interaction'
                    AND parent_object_id = OBJECT_ID(N'conversation_content.response_summaries'))
  BEGIN
   BEGIN TRANSACTION;
   IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_interaction_bodies_interaction'
                  AND parent_object_id = OBJECT_ID(N'conversation_content.interaction_bodies'))
    ALTER TABLE conversation_content.interaction_bodies WITH CHECK
     ADD CONSTRAINT FK_conversation_content_interaction_bodies_interaction FOREIGN KEY (interaction_id)
     REFERENCES dbo.copilot_interactions (id) ON DELETE CASCADE;
   IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_response_summaries_interaction'
                  AND parent_object_id = OBJECT_ID(N'conversation_content.response_summaries'))
    ALTER TABLE conversation_content.response_summaries WITH CHECK
     ADD CONSTRAINT FK_conversation_content_response_summaries_interaction FOREIGN KEY (interaction_id)
     REFERENCES dbo.copilot_interactions (id) ON DELETE CASCADE;
   COMMIT;
  END;
  IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_user_reads_user'
                 AND parent_object_id = OBJECT_ID(N'conversation_content.user_reads'))
  BEGIN
   BEGIN TRANSACTION;
   ALTER TABLE conversation_content.user_reads WITH CHECK
    ADD CONSTRAINT FK_conversation_content_user_reads_user FOREIGN KEY (user_id)
    REFERENCES dbo.copilot_interaction_user_watermarks (user_id) ON DELETE CASCADE;
   COMMIT;
  END;
 END TRY
 BEGIN CATCH
  IF @@TRANCOUNT > 0 ROLLBACK;
  SET LOCK_TIMEOUT -1;
  -- ALTER TABLE reports a lock time-out (1222) as 1750, could not create the constraint; 1205 is a deadlock.
  IF ERROR_NUMBER() NOT IN (1205, 1222, 1750) THROW;
  IF SYSUTCDATETIME() >= DATEADD(SECOND, 30, @started)
  BEGIN
   RAISERROR(N'AddCopilotConversationContent [51150]: NOT finished - linking conversation content to dbo.copilot_interactions and dbo.copilot_interaction_user_watermarks could not get a brief lock on one of those tables in 30 seconds. SQL Server''s errors follow: "Lock request time out period exceeded" means the table stayed busy, with a running import or a long query such as a Power BI refresh or an export. Stop the Office 365 importer WebJob, let long queries finish, then run the upgrade again. Everything already created is kept, and the re-run carries on from here.', 16, 1);
   THROW;
  END;
  IF SYSUTCDATETIME() < DATEADD(SECOND, 10, @started) WAITFOR DELAY '00:00:00.100'; ELSE WAITFOR DELAY '00:00:01';
 END CATCH;
END;
SET LOCK_TIMEOUT -1;
GO

/* Manual script only. sqlcmd and SSMS carry on past a failed batch, so stop here unless all three foreign keys exist
   by now, each by its expected name on its expected table, whichever session added them: the content tables' to
   dbo.copilot_interactions, and user_reads' to dbo.copilot_interaction_user_watermarks. Without them, content or a
   read record could be stored that deleting its interaction or purging its person (a user purge, data clean-up) would
   leave behind. When this check stops the script, nothing after this point is created. Like the step above, it finds
   each key by its name and table only: a key of the right name that is disabled, or does not cascade, passes it, so
   the procedures and grants after it are created, and validate_install then refuses to stamp unless an enabled,
   cascading key that maps the same column to the same table and column exists, whatever its name. It is a batch of
   its own because SET NOEXEC ON inside the step above would stop that step re-raising SQL Server's own error. The
   installer needs no such check: it stops at the first step that fails.
   The check fails closed, in two batches: this one reads the keys and records what it found in the session context,
   and the next, which reads no table, stops the script unless that record says all three are there.
   - In a session that has set a LOCK_TIMEOUT, while another session's schema change on one of these tables is
     unfinished, the step above can fail with a plain 1222 before its first attempt: while SQL Server compiles it, or at
     its first check. When that error ends the step before it puts the default lock time-out back, as it does when SQL
     Server gives up compiling the step, or at the first check with XACT_ABORT on, this one keeps the session's lock
     time-out too, which limits each wait on its own: if that change is still unfinished when this one's wait runs out,
     it records the lock time-out where the session context has room for it, and if the change finishes first, it reads
     the keys that change left. Otherwise this one waits for that change, as in the next point.
   - With no lock time-out set, this one waits for that change instead, and a client's command time-out or a cancel
     ends it without running its CATCH. So the first thing it records is that the check has not finished.
   - The next batch goes by the record alone. So this one first clears any record that an earlier run in this session
     left, which needs no room in the session context: in a full one, an old N'linked' could otherwise stand in for a
     record this one has no room to write. Where there is no room even for N'unchecked', there is then no record, and
     the next batch says the check did not finish, unless this one still has room to record what it found.
   - A cancel can also end the step above inside its transaction, and this check would then see keys that are not
     committed. So it rolls back an open transaction before it reads them. Only that step can have left one: the
     script's first batch, which reads no table and so cannot be held up by a lock, refuses to start inside a
     transaction and turns IMPLICIT_TRANSACTIONS off. */
IF SESSION_CONTEXT(N'AddCopilotConversationContent.links') IS NOT NULL
    EXEC sys.sp_set_session_context @key = N'AddCopilotConversationContent.links', @value = NULL;
EXEC sys.sp_set_session_context @key = N'AddCopilotConversationContent.links', @value = N'unchecked';
IF @@TRANCOUNT > 0 ROLLBACK;
DECLARE @links nvarchar(2048) = N'missing';
BEGIN TRY
    IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_interaction_bodies_interaction'
               AND parent_object_id = OBJECT_ID(N'conversation_content.interaction_bodies'))
       AND EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_response_summaries_interaction'
                   AND parent_object_id = OBJECT_ID(N'conversation_content.response_summaries'))
       AND EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_conversation_content_user_reads_user'
                   AND parent_object_id = OBJECT_ID(N'conversation_content.user_reads'))
        SET @links = N'linked';
END TRY
BEGIN CATCH
    SET @links = N'failed: ' + ERROR_MESSAGE();
END CATCH;
EXEC sys.sp_set_session_context @key = N'AddCopilotConversationContent.links', @value = @links;
GO

-- Manual script only: the decision. It reads no table, so nothing can hold it up. It clears the record first, but only
-- when there is one: in a full session context, even clearing a key that is not there fails, and with XACT_ABORT on,
-- that error would end this batch before it could stop the script.
-- It compares exactly: = ignores trailing spaces under any collation, and case under the database's, so a value the
-- check above did not write, such as N'LINKED' or N'linked ', is never taken for one it did. Nor is a value of
-- another type, such as varchar 'linked' or the bytes of N'linked' as varbinary, which converts to the same text:
-- the check above records only nvarchar, so anything else reads as no record at all.
DECLARE @record sql_variant = SESSION_CONTEXT(N'AddCopilotConversationContent.links');
IF @record IS NOT NULL
    EXEC sys.sp_set_session_context @key = N'AddCopilotConversationContent.links', @value = NULL;
DECLARE @links nvarchar(2048) =
    CASE WHEN CONVERT(sysname, SQL_VARIANT_PROPERTY(@record, 'BaseType')) = N'nvarchar' COLLATE Latin1_General_BIN2
         THEN CONVERT(nvarchar(2048), @record) END;
IF DATALENGTH(@links) = DATALENGTH(N'missing') AND @links = N'missing' COLLATE Latin1_General_BIN2
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - conversation content is not linked to dbo.copilot_interactions and dbo.copilot_interaction_user_watermarks, because the step that links it failed (its error is above). Nothing after that step has been created, so nothing can be stored that deleting its interaction or purging its person would leave behind. Act on that error, then run the script again; everything already created is kept.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END
ELSE IF @links LIKE N'failed: %' COLLATE Latin1_General_BIN2
BEGIN
    SET @links = STUFF(@links, 1, 8, N'');
    RAISERROR('AddCopilotConversationContent: NOT stamped - could not check that conversation content is linked to dbo.copilot_interactions and dbo.copilot_interaction_user_watermarks (%s), so nothing after the step that links it has been created. "Lock request time out period exceeded" means this session has a lock time-out and another session is changing one of those tables: run the script again in a session without one (SELECT @@LOCK_TIMEOUT returns -1). Everything already created is kept.', 16, 1, @links) WITH NOWAIT;
    SET NOEXEC ON;
END
ELSE IF @links IS NULL OR DATALENGTH(@links) <> DATALENGTH(N'linked') OR @links <> N'linked' COLLATE Latin1_General_BIN2
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - the check that conversation content is linked to dbo.copilot_interactions and dbo.copilot_interaction_user_watermarks did not finish, so nothing after the step that links it has been created. A client''s command time-out, or a cancel, ends that check without an error, and it waits while another session is changing one of those tables. Once that change has finished, run the script again in a new session with no command time-out (sqlcmd and SSMS have none by default). Everything already created is kept.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END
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
 -- The importer records its conversation-content settings here at the start of every cycle, so that a reader can
 -- tell content that was never captured from a conversation that never happened. It does not move last_cycle_utc:
 -- only record_capture_pass does, after a pass that read everyone in scope. Switching full capture or
 -- summaries on starts an epoch (full_capture_since_utc, summaries_since_utc): only messages created at or after
 -- it are ever stored. The capture procedures read the switch under a shared lock held to their commit. This
 -- procedure locks the row exclusively before it reads the clock, so it waits for any batch being stored, nothing is
 -- stored after a switch-off commits, and an epoch is never earlier than the moment the switch was recorded. Epochs
 -- are kept to 100 ns, not rounded to the second.
 -- @audit_retention_days: how long the access audit is kept; 0 keeps it for ever.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51131, N'record_capture_state: only the analytics service identity (conversation_content_service) or a database owner can record the capture state.', 1;
 IF @full_capture_enabled IS NULL OR @summaries_enabled IS NULL
  THROW 51132, N'record_capture_state: say whether full capture and response summaries are switched on.', 1;
 IF @retention_days IS NULL OR @retention_days NOT BETWEEN 1 AND 3650
  THROW 51133, N'record_capture_state: @retention_days must be between 1 and 3650.', 1;
 IF @audit_retention_days IS NOT NULL AND @audit_retention_days <> 0 AND @audit_retention_days NOT BETWEEN 30 AND 3650
  THROW 51134, N'record_capture_state: @audit_retention_days must be 0 (keep the access audit for ever) or between 30 and 3650.', 1;
 DECLARE @now datetime2(7), @held tinyint;
 DECLARE @deployment nvarchar(128) =
  CASE WHEN @summaries_enabled = 1 THEN NULLIF(LTRIM(RTRIM(@summary_model_deployment)), N'') END;
 BEGIN TRANSACTION;
 SELECT @held = singleton FROM conversation_content.capture_state WITH (XLOCK, ROWLOCK, HOLDLOCK) WHERE singleton = 1;
 SET @now = SYSUTCDATETIME();
 UPDATE conversation_content.capture_state WITH (UPDLOCK, HOLDLOCK)
 SET full_capture_since_utc = CASE WHEN @full_capture_enabled = 0 THEN NULL
                                   WHEN full_capture_enabled = 1 THEN full_capture_since_utc ELSE @now END,
     summaries_since_utc = CASE WHEN @summaries_enabled = 0 THEN NULL
                                WHEN summaries_enabled = 1 THEN summaries_since_utc ELSE @now END,
     full_capture_enabled = @full_capture_enabled,
     summaries_enabled = @summaries_enabled,
     retention_days = @retention_days,
     summary_model_deployment = @deployment,
     audit_retention_days = @audit_retention_days
 WHERE singleton = 1;
 IF @@ROWCOUNT = 0
  INSERT conversation_content.capture_state (singleton, full_capture_enabled, summaries_enabled, retention_days,
   full_capture_since_utc, summaries_since_utc, summary_model_deployment, audit_retention_days)
  VALUES (1, @full_capture_enabled, @summaries_enabled, @retention_days,
   CASE WHEN @full_capture_enabled = 1 THEN @now END, CASE WHEN @summaries_enabled = 1 THEN @now END, @deployment,
   @audit_retention_days);
 COMMIT;
END;
GO

-- AddCopilotConversationContent.RecordCapturePass_Sql
CREATE OR ALTER PROCEDURE conversation_content.record_capture_pass
 @covered_to_utc datetime2(7),
 @full_capture_enabled bit,
 @summaries_enabled bit,
 @recorded bit = NULL OUTPUT
AS
BEGIN
 -- The interaction import calls this only after a pass that read everyone in scope: nobody past the per-cycle cap,
 -- backed off, deferred, failed or cut short by a page cap, and every message it could not keep recorded as a gap.
 -- last_cycle_utc then says that everyone in scope has been read from covered_from_utc (below) up to it. That makes
 -- a period between the two read, not complete: a reader still reports a kind of content there as partial when a
 -- gap of that kind is recorded in it (capture_gaps), and its other checks can rule the period out first. Anything
 -- before covered_from_utc is earlier than the importer has read and anything later is not imported yet, unless
 -- those checks rule the period out
 -- first. Nothing else moves last_cycle_utc, so a pass that falls short leaves it where it was, and a period nobody
 -- has read is never reported as having no activity.
 -- @full_capture_enabled and @summaries_enabled are what the pass captured. Unless they match the recorded switches
 -- nothing is recorded: a pass that ran with a switch off cannot vouch for a period while it was on. The value
 -- only moves forward, and never past the present. covered_from_utc moves with it, to the latest start of the read
 -- intervals (user_reads) that reach @covered_to_utc, which are those of everyone the pass read: each of them has
 -- been read without a break from covered_from_utc to last_cycle_utc. It is overwritten, not kept at its maximum,
 -- and is @covered_to_utc itself when the pass read nobody, so it then vouches for nothing.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 SET @recorded = 0;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51181, N'record_capture_pass: only the analytics service identity (conversation_content_service) or a database owner can record a capture pass.', 1;
 IF @covered_to_utc IS NULL OR @full_capture_enabled IS NULL OR @summaries_enabled IS NULL
  THROW 51182, N'record_capture_pass: give @covered_to_utc, and say whether the pass captured full text and response summaries.', 1;
 DECLARE @now datetime2(7) = SYSUTCDATETIME();
 IF @covered_to_utc > @now SET @covered_to_utc = @now;
 UPDATE conversation_content.capture_state
 SET last_cycle_utc = @covered_to_utc,
     covered_from_utc = ISNULL((SELECT MAX(r.read_from_utc) FROM conversation_content.user_reads r
                                WHERE r.read_to_utc >= @covered_to_utc), @covered_to_utc)
 WHERE singleton = 1
  AND full_capture_enabled = @full_capture_enabled
  AND summaries_enabled = @summaries_enabled
  AND (last_cycle_utc IS NULL OR last_cycle_utc < @covered_to_utc);
 IF @@ROWCOUNT = 1 SET @recorded = 1;
END;
GO

-- AddCopilotConversationContent.RecordUserReads_Sql
CREATE OR ALTER PROCEDURE conversation_content.record_user_reads
 @reads conversation_content.user_read_list READONLY,
 @full_capture_enabled bit,
 @summaries_enabled bit,
 @recorded int = NULL OUTPUT,
 @extend_only bit = 0
AS
BEGIN
 -- The interaction import calls this once it has saved the watermarks of a chunk of people, for those whose
 -- conversations it read completely, with every message it could not keep recorded as a gap. A row says that the
 -- person's messages created from window_from_utc to read_to_utc have been read. If that window starts no later than
 -- the end of the person's recorded interval, the interval is extended; otherwise something between the two was never
 -- read, so the interval starts again at window_from_utc. A reader uses the interval to tell a person with no
 -- conversations from a person the importer has not read. @full_capture_enabled and @summaries_enabled are what the
 -- import captured: unless they match the recorded switches, and one of them is on, nothing is recorded. read_to_utc
 -- is never later than the present. A row needs the person's watermark, and deleting the watermark (a user purge,
 -- CleanDataByUser) deletes the interval with it. With @extend_only, or while a user scope purge holds its lock, a read
 -- only extends an interval whose end its window reaches: it never starts or restarts one, because a purge deletes the
 -- watermark, and the interval with it, before it deletes the person's conversations, so an interval started in between
 -- could vouch for conversations the purge then deletes. The import asks for it when a purge may have run while it read.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 SET @recorded = 0;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51151, N'record_user_reads: only the analytics service identity (conversation_content_service) or a database owner can record what the importer has read.', 1;
 IF @full_capture_enabled IS NULL OR @summaries_enabled IS NULL
  THROW 51152, N'record_user_reads: say whether the import captured full text and response summaries.', 1;
 DECLARE @now datetime2(7) = SYSUTCDATETIME();
 BEGIN TRANSACTION;
 IF NOT EXISTS (SELECT 1 FROM conversation_content.capture_state WITH (REPEATABLEREAD)
                WHERE singleton = 1 AND full_capture_enabled = @full_capture_enabled
                AND summaries_enabled = @summaries_enabled AND (full_capture_enabled = 1 OR summaries_enabled = 1))
 BEGIN
  ROLLBACK;
  RETURN;
 END;
 IF @extend_only IS NULL OR APPLOCK_TEST(N'public', N'AnalyticsInsights.UserScopePurge', N'Exclusive', N'Session') = 0
  SET @extend_only = 1;
 UPDATE u
 SET read_from_utc = CASE WHEN r.window_from_utc <= u.read_to_utc THEN u.read_from_utc ELSE r.window_from_utc END,
     read_to_utc = CASE WHEN r.window_from_utc > u.read_to_utc OR r.read_to_utc > u.read_to_utc THEN r.read_to_utc
                        ELSE u.read_to_utc END
 FROM conversation_content.user_reads u WITH (UPDLOCK, HOLDLOCK)
 JOIN (SELECT user_id, window_from_utc, CASE WHEN read_to_utc > @now THEN @now ELSE read_to_utc END AS read_to_utc
       FROM @reads) r ON r.user_id = u.user_id
 WHERE r.window_from_utc <= r.read_to_utc
  AND (@extend_only = 0 OR r.window_from_utc <= u.read_to_utc);
 SET @recorded = @@ROWCOUNT;
 IF @extend_only = 0
 BEGIN
  INSERT conversation_content.user_reads (user_id, read_from_utc, read_to_utc)
  SELECT r.user_id, r.window_from_utc, r.read_to_utc
  FROM (SELECT user_id, window_from_utc, CASE WHEN read_to_utc > @now THEN @now ELSE read_to_utc END AS read_to_utc
        FROM @reads) r
  WHERE r.window_from_utc <= r.read_to_utc
   AND NOT EXISTS (SELECT 1 FROM conversation_content.user_reads x WITH (UPDLOCK, HOLDLOCK) WHERE x.user_id = r.user_id);
  SET @recorded += @@ROWCOUNT;
 END;
 COMMIT;
END;
GO

-- AddCopilotConversationContent.CaptureBodies_Sql
CREATE OR ALTER PROCEDURE conversation_content.capture_interaction_bodies
 @bodies conversation_content.interaction_body_list READONLY,
 @captured int = NULL OUTPUT
AS
BEGIN
 -- Stores the full text of prompts and responses the importer has just saved to dbo.copilot_interactions. Bodies
 -- arrive gzip-compressed UTF-16LE, which DECOMPRESS() reads back. The switch is read in the same transaction as
 -- the insert, under a shared lock held to commit. Only messages created since full capture was switched on, and
 -- still inside the retention period, are stored; anything else in the batch is skipped. The epoch is compared
 -- with graph_created_utc, when Graph says the message was created, to 100 ns, as the importer compares it:
 -- dbo.copilot_interactions keeps created_utc as datetime, rounded to 1/300 s, which within 2 ms of an epoch can
 -- fall on the other side of it. The row is stored with that created_utc, which every other table uses.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 SET @captured = 0;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51101, N'capture_interaction_bodies: only the analytics service identity (conversation_content_service) can store conversation content.', 1;
 DECLARE @since datetime2(7), @retention_days int;
 BEGIN TRANSACTION;
 SELECT @since = full_capture_since_utc, @retention_days = retention_days
 FROM conversation_content.capture_state WITH (REPEATABLEREAD)
 WHERE singleton = 1 AND full_capture_enabled = 1;
 IF @since IS NULL
 BEGIN
  ROLLBACK;
  THROW 51102, N'capture_interaction_bodies: full capture is not switched on in conversation_content.capture_state, so nothing was stored.', 1;
 END;
 DECLARE @from datetime2(7) = DATEADD(DAY, -@retention_days, SYSUTCDATETIME());
 IF @from < @since SET @from = @since;
 INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
 SELECT b.interaction_id, i.created_utc, CASE t.name WHEN N'userPrompt' THEN 1 ELSE 2 END,
  b.content_format, b.char_count, b.body
 FROM @bodies b
 JOIN dbo.copilot_interactions i ON i.id = b.interaction_id
 JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id
 WHERE t.name IN (N'userPrompt', N'aiResponse')
  AND b.graph_created_utc >= @from
  AND NOT EXISTS (SELECT 1 FROM conversation_content.interaction_bodies x WHERE x.interaction_id = b.interaction_id);
 SET @captured = @@ROWCOUNT;
 COMMIT;
END;
GO

-- AddCopilotConversationContent.CaptureSummaries_Sql
CREATE OR ALTER PROCEDURE conversation_content.capture_response_summaries
 @summaries conversation_content.response_summary_list READONLY,
 @captured int = NULL OUTPUT,
 @summaries_since_utc datetime2(7) = NULL OUTPUT
AS
BEGIN
 -- Stores model-written summaries of Copilot responses: outcome 1 a summary, 2 nothing to summarise, 3 refused by the
 -- summary deployment. Independent of full capture: an organisation can keep summaries without keeping full
 -- text. Read under the same commit boundary as capture_interaction_bodies, for aiResponse messages created since
 -- summaries were switched on (compared on graph_created_utc, as there) and still inside the retention period.
 -- @summaries_since_utc returns the epoch it stored under, read under the same lock. The importer asks with an empty
 -- batch before each chunk's model calls, and sends no response created before that epoch to a model.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 SET @captured = 0;
 SET @summaries_since_utc = NULL;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51103, N'capture_response_summaries: only the analytics service identity (conversation_content_service) can store conversation content.', 1;
 DECLARE @since datetime2(7), @retention_days int;
 BEGIN TRANSACTION;
 SELECT @since = summaries_since_utc, @retention_days = retention_days
 FROM conversation_content.capture_state WITH (REPEATABLEREAD)
 WHERE singleton = 1 AND summaries_enabled = 1;
 IF @since IS NULL
 BEGIN
  ROLLBACK;
  THROW 51104, N'capture_response_summaries: response summaries are not switched on in conversation_content.capture_state, so nothing was stored.', 1;
 END;
 SET @summaries_since_utc = @since;
 DECLARE @from datetime2(7) = DATEADD(DAY, -@retention_days, SYSUTCDATETIME());
 IF @from < @since SET @from = @since;
 INSERT conversation_content.response_summaries (interaction_id, created_utc, outcome, summary, model_deployment)
 SELECT s.interaction_id, i.created_utc, s.outcome, s.summary, s.model_deployment
 FROM @summaries s
 JOIN dbo.copilot_interactions i ON i.id = s.interaction_id
 JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id
 WHERE t.name = N'aiResponse'
  AND s.graph_created_utc >= @from
  AND NOT EXISTS (SELECT 1 FROM conversation_content.response_summaries x WHERE x.interaction_id = s.interaction_id);
 SET @captured = @@ROWCOUNT;
 COMMIT;
END;
GO

-- AddCopilotConversationContent.RecordCaptureGap_Sql
CREATE OR ALTER PROCEDURE conversation_content.record_capture_gap
 @content_kind tinyint,
 @reason tinyint,
 @items int,
 @oldest_created_utc datetime,
 @newest_created_utc datetime
AS
BEGIN
 -- Records messages whose content should have been captured but was not. @content_kind: 1 prompts and responses,
 -- 2 response summaries. A kind 1 gap means a reader is never told a period it overlaps had no conversations; a
 -- kind 2 gap marks only that period's summaries as incomplete. @reason: 1 storing failed, 2 not attempted (the
 -- per-cycle cap or time budget was reached, or the summaries switch could not be confirmed), 3 the summary model
 -- failed. Holds dates and a count only, never content.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51171, N'record_capture_gap: only the analytics service identity (conversation_content_service) can record a capture gap.', 1;
 IF @content_kind IS NULL OR @content_kind NOT IN (1, 2) OR @reason IS NULL OR @reason NOT IN (1, 2, 3)
    OR @items IS NULL OR @items < 1 OR @oldest_created_utc IS NULL OR @newest_created_utc IS NULL
    OR @newest_created_utc < @oldest_created_utc
  THROW 51172, N'record_capture_gap: give @content_kind 1 or 2, @reason 1, 2 or 3, a positive @items and @oldest_created_utc no later than @newest_created_utc.', 1;
 BEGIN TRANSACTION;
 INSERT conversation_content.capture_gaps (content_kind, reason, items, oldest_created_utc, newest_created_utc)
 VALUES (@content_kind, @reason, @items, @oldest_created_utc, @newest_created_utc);
 IF @reason IN (1, 3)
  UPDATE conversation_content.capture_state
  SET failed_bodies = failed_bodies + CASE WHEN @content_kind = 1 THEN @items ELSE 0 END,
      failed_summaries = failed_summaries + CASE WHEN @content_kind = 2 THEN @items ELSE 0 END,
      last_capture_failure_utc = SYSUTCDATETIME()
  WHERE singleton = 1;
 COMMIT;
END;
GO

-- AddCopilotConversationContent.FindUncaptured_Sql
CREATE OR ALTER PROCEDURE conversation_content.find_uncaptured
 @ids conversation_content.interaction_id_list READONLY
AS
BEGIN
 -- Of interactions the importer read again and dropped as already saved, returns those whose content of a kind that
 -- is switched on should be held but is not: neither stored nor recorded as a capture gap of that kind. A message is
 -- eligible as the capture procedures decide it, created (graph_created_utc) since its kind was switched on and inside
 -- the retention period, and also not before content_lost_before_utc. Capture itself does not apply that floor, but
 -- content below it is not expected: get_content_status never reports it as retained. Returns ids and two flags, never
 -- content. The importer re-offers what it returns through the normal capture paths before it records
 -- that it read the person, so a message saved by a run that stopped before storing its content can still get it,
 -- if a later read returns that message again and its capture succeeds. Nothing guarantees that.
 -- Held content is the steady state, so its cost must not grow with the gap history: the messages that lack content
 -- are found first, by primary key, and capture_gaps is read only for those. When every message's content is held, no
 -- gap row is read. Otherwise, for each kind, the gaps that could cover one of them are read once, in one range seek
 -- of IX_conversation_content_capture_gaps_newest_created_utc, and matched to all of them in one ordered pass: a
 -- message is covered when the latest end of the gaps that start at or before it is at or after it.
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51105, N'find_uncaptured: only the analytics service identity (conversation_content_service) can check which conversation content is missing.', 1;
 DECLARE @full bit, @summaries bit, @full_since datetime2(7), @summaries_since datetime2(7), @retention_days int,
  @lost_before datetime2(7), @oldest datetime, @newest datetime;
 DECLARE @missing TABLE (
  interaction_id int NOT NULL PRIMARY KEY,
  created_utc datetime NOT NULL,
  missing_body bit NOT NULL,
  missing_summary bit NOT NULL);
 BEGIN TRANSACTION;
 SELECT @full = full_capture_enabled, @summaries = summaries_enabled, @full_since = full_capture_since_utc,
  @summaries_since = summaries_since_utc, @retention_days = retention_days, @lost_before = content_lost_before_utc
 FROM conversation_content.capture_state WITH (REPEATABLEREAD)
 WHERE singleton = 1;
 DECLARE @retained datetime2(7) = DATEADD(DAY, -@retention_days, SYSUTCDATETIME());
 IF @lost_before > @retained SET @retained = @lost_before;
 DECLARE @bodies_from datetime2(7) = CASE WHEN @full = 1 AND @full_since IS NOT NULL
  THEN CASE WHEN @full_since > @retained THEN @full_since ELSE @retained END END;
 DECLARE @summaries_from datetime2(7) = CASE WHEN @summaries = 1 AND @summaries_since IS NOT NULL
  THEN CASE WHEN @summaries_since > @retained THEN @summaries_since ELSE @retained END END;
 INSERT @missing (interaction_id, created_utc, missing_body, missing_summary)
 SELECT x.interaction_id, x.created_utc, x.missing_body, x.missing_summary
 FROM (
  SELECT u.interaction_id, i.created_utc,
   CAST(CASE WHEN u.graph_created_utc >= @bodies_from AND t.name IN (N'userPrompt', N'aiResponse')
              AND NOT EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WHERE b.interaction_id = u.interaction_id)
             THEN 1 ELSE 0 END AS bit) AS missing_body,
   CAST(CASE WHEN u.graph_created_utc >= @summaries_from AND t.name = N'aiResponse'
              AND NOT EXISTS (SELECT 1 FROM conversation_content.response_summaries s WHERE s.interaction_id = u.interaction_id)
             THEN 1 ELSE 0 END AS bit) AS missing_summary
  FROM @ids u
  JOIN dbo.copilot_interactions i ON i.id = u.interaction_id
  JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id) AS x
 WHERE x.missing_body = 1 OR x.missing_summary = 1;
 IF @@ROWCOUNT > 0
 BEGIN
  SELECT @oldest = MIN(created_utc), @newest = MAX(created_utc) FROM @missing WHERE missing_body = 1;
  IF @oldest IS NOT NULL
   UPDATE m SET missing_body = 0
   FROM @missing m
   JOIN (SELECT p.interaction_id, p.at_utc,
          MAX(p.reach_utc) OVER (ORDER BY p.at_utc, p.is_message ROWS UNBOUNDED PRECEDING) AS covered_to_utc
         FROM (SELECT g.oldest_created_utc AS at_utc, 0 AS is_message, g.newest_created_utc AS reach_utc,
                CAST(NULL AS int) AS interaction_id
               FROM conversation_content.capture_gaps g
               WHERE g.newest_created_utc >= @oldest AND g.content_kind = 1 AND g.oldest_created_utc <= @newest
               UNION ALL
               SELECT c.created_utc, 1, CAST(NULL AS datetime), c.interaction_id
               FROM @missing c WHERE c.missing_body = 1) AS p) AS r
    ON r.interaction_id = m.interaction_id
   WHERE r.covered_to_utc >= r.at_utc
   OPTION (RECOMPILE);
  SELECT @oldest = MIN(created_utc), @newest = MAX(created_utc) FROM @missing WHERE missing_summary = 1;
  IF @oldest IS NOT NULL
   UPDATE m SET missing_summary = 0
   FROM @missing m
   JOIN (SELECT p.interaction_id, p.at_utc,
          MAX(p.reach_utc) OVER (ORDER BY p.at_utc, p.is_message ROWS UNBOUNDED PRECEDING) AS covered_to_utc
         FROM (SELECT g.oldest_created_utc AS at_utc, 0 AS is_message, g.newest_created_utc AS reach_utc,
                CAST(NULL AS int) AS interaction_id
               FROM conversation_content.capture_gaps g
               WHERE g.newest_created_utc >= @oldest AND g.content_kind = 2 AND g.oldest_created_utc <= @newest
               UNION ALL
               SELECT c.created_utc, 1, CAST(NULL AS datetime), c.interaction_id
               FROM @missing c WHERE c.missing_summary = 1) AS p) AS r
    ON r.interaction_id = m.interaction_id
   WHERE r.covered_to_utc >= r.at_utc
   OPTION (RECOMPILE);
 END;
 SELECT interaction_id, missing_body, missing_summary
 FROM @missing
 WHERE missing_body = 1 OR missing_summary = 1
 ORDER BY interaction_id;
 COMMIT;
END;
GO

-- AddCopilotConversationContent.ReadConversations_Sql
CREATE OR ALTER PROCEDURE conversation_content.read_conversations
 @reason_code tinyint,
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
 -- The access-audit row is committed before anything is read, and completed with what was materialised before the
 -- rows leave. The audit records a reason code and an optional case reference, never message text.
 -- @kinds adds up what to return: 1 prompts, 2 responses, 4 response summaries.
 -- @reason_code: 1 investigation, 2 legal or eDiscovery, 3 compliance review, 4 request from the user, 5 other.
 -- @user_id: one person's messages; leave it NULL for everyone's in the date range. There is no agent filter in this
 -- release: thread-level attribution was imprecise and its cost was not bounded by the page (see issue #966).
 -- @retained_from_utc returns the content floor in force once the rows were read, the later of the retention cutoff
 -- and content_lost_before_utc: classify an empty or short page against it, never against an earlier status read.
 SET NOCOUNT ON;
 SET @audit_id = NULL;
 SET @more_available = 0;
 SET @retained_from_utc = NULL;
 SET @resume_after_created_utc = NULL;
 SET @resume_after_interaction_id = NULL;
 IF @@TRANCOUNT > 0
 BEGIN
  -- RAISERROR rather than THROW, before XACT_ABORT: the caller is refused but its transaction is left as it was.
  RAISERROR(N'read_conversations [51110]: call this outside a transaction, so that the access audit it writes is committed and cannot be rolled back. Nothing was read, and your transaction is unchanged.', 16, 1);
  RETURN 51110;
 END;
 SET XACT_ABORT ON;
 SET IMPLICIT_TRANSACTIONS OFF;
 -- Only committed data, whatever the caller's isolation level: under READ UNCOMMITTED, the retention period and the
 -- content read here could be another session's change that has not committed and may yet be rolled back. SQL Server
 -- puts the caller's isolation level back when this procedure returns.
 SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
 DECLARE @access_path tinyint = CASE WHEN @portal_user_upn IS NULL AND @portal_user_object_id IS NULL THEN 1 ELSE 2 END;
 -- dbo cannot be made a member of a role, and reads every table anyway; letting it in here at least audits it.
 IF @access_path = 1 AND ISNULL(IS_MEMBER(N'conversation_content_reader'), 0) <> 1 AND DATABASE_PRINCIPAL_ID() <> 1
  THROW 51111, N'read_conversations: reading conversation content needs membership of the conversation_content_reader database role.', 1;
 IF @access_path = 2 AND (NULLIF(LTRIM(RTRIM(@portal_user_upn)), N'') IS NULL OR @portal_user_object_id IS NULL
     OR (ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1))
  THROW 51112, N'read_conversations: a read on behalf of a portal user must come from the analytics service identity (conversation_content_service) and name the signed-in user by user principal name and object id.', 1;
 IF @reason_code IS NULL OR @reason_code NOT BETWEEN 1 AND 5
  THROW 51113, N'read_conversations: give @reason_code, which is recorded in the access audit: 1 investigation, 2 legal or eDiscovery, 3 compliance review, 4 request from the user, 5 other.', 1;
 IF LEN(@case_reference) > 100
  THROW 51118, N'read_conversations: @case_reference is at most 100 characters. Give a case or ticket number, never message text.', 1;
 IF @from_utc IS NULL OR @to_utc IS NULL OR @to_utc <= @from_utc OR @to_utc > DATEADD(DAY, 92, @from_utc)
  THROW 51114, N'read_conversations: give a date range of at most 92 days, with @from_utc before @to_utc.', 1;
 IF @kinds IS NULL OR @kinds NOT BETWEEN 1 AND 7
  THROW 51115, N'read_conversations: @kinds adds up what to return: 1 prompts, 2 responses, 4 response summaries.', 1;
 IF @max_rows IS NULL OR @max_rows NOT BETWEEN 1 AND 1000
  THROW 51116, N'read_conversations: @max_rows must be between 1 and 1000.', 1;
 IF (@after_created_utc IS NULL AND @after_interaction_id IS NOT NULL)
    OR (@after_created_utc IS NOT NULL AND @after_interaction_id IS NULL)
  THROW 51117, N'read_conversations: for the next page, pass both @after_created_utc and @after_interaction_id: the @resume_after_created_utc and @resume_after_interaction_id the previous page returned.', 1;

 INSERT conversation_content.read_audit (access_path, original_login, database_user, asserted_user_upn,
  asserted_user_object_id, client_app, client_host, reason_code, case_reference, scope_user_id,
  scope_from_utc, scope_to_utc, kinds, max_rows, cursor_in_created_utc, cursor_in_interaction_id)
 VALUES (@access_path, ORIGINAL_LOGIN(), USER_NAME(), NULLIF(LTRIM(RTRIM(@portal_user_upn)), N''), @portal_user_object_id,
  APP_NAME(), HOST_NAME(), @reason_code, NULLIF(LTRIM(RTRIM(@case_reference)), N''), @user_id,
  @from_utc, @to_utc, @kinds, @max_rows, @after_created_utc, @after_interaction_id);
 SET @audit_id = SCOPE_IDENTITY();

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

 UPDATE conversation_content.read_audit
 SET materialized_utc = SYSUTCDATETIME(),
     rows_materialized = (SELECT COUNT(*) FROM @result),
     content_items_materialized = (SELECT ISNULL(SUM(CASE WHEN body_text IS NULL THEN 0 ELSE 1 END
                                              + CASE WHEN summary_text IS NULL THEN 0 ELSE 1 END), 0) FROM @result),
     cursor_out_created_utc = @resume_after_created_utc,
     cursor_out_interaction_id = @resume_after_interaction_id
 WHERE id = @audit_id;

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
GO

-- AddCopilotConversationContent.ExpireContent_Sql
CREATE OR ALTER PROCEDURE conversation_content.expire_content
 @retention_days int,
 @batch_size int = 2000,
 @bodies_deleted int = NULL OUTPUT,
 @summaries_deleted int = NULL OUTPUT,
 @gaps_deleted int = NULL OUTPUT,
 @more_remaining bit = NULL OUTPUT
AS
BEGIN
 -- Deletes ONE batch of the oldest content past the retention period: up to @batch_size prompts and responses, as
 -- many summaries and as many capture-gap records, each in its own short transaction. Call it again while
 -- @more_remaining = 1; the importer does, checking its time budget between calls. @retention_days = 0 deletes all
 -- content. Never touches the access audit, which expire_access_audit expires on its own schedule. Before deleting
 -- anything it raises capture_state.content_lost_before_utc to the cutoff (now, for @retention_days = 0), and never
 -- lowers it: get_content_status reports nothing before it as retained, so a shorter retention that is later
 -- lengthened, or a deletion of all content, never makes a period whose content and gaps were deleted look complete.
 SET NOCOUNT ON;
 SELECT @bodies_deleted = 0, @summaries_deleted = 0, @gaps_deleted = 0, @more_remaining = 0;
 IF @@TRANCOUNT > 0
 BEGIN
  RAISERROR(N'expire_content [51122]: call this outside a transaction, so that each batch commits on its own and the log stays small. Nothing was deleted, and your transaction is unchanged.', 16, 1);
  RETURN 51122;
 END;
 SET XACT_ABORT ON;
 SET IMPLICIT_TRANSACTIONS OFF;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51121, N'expire_content: only the analytics service identity (conversation_content_service) or a database owner can expire conversation content.', 1;
 IF @retention_days IS NULL OR @retention_days NOT BETWEEN 0 AND 3650
  THROW 51123, N'expire_content: @retention_days must be between 0 (delete all content) and 3650.', 1;
 IF @batch_size IS NULL OR @batch_size NOT BETWEEN 1 AND 4000
  THROW 51124, N'expire_content: @batch_size must be between 1 and 4000, which keeps each batch below lock escalation.', 1;
 DECLARE @cutoff datetime = CASE WHEN @retention_days = 0 THEN CONVERT(datetime, '99991231', 112)
                                 ELSE DATEADD(DAY, -@retention_days, SYSUTCDATETIME()) END;
 DECLARE @lost_before datetime2(7) = SYSUTCDATETIME();
 IF @lost_before > @cutoff SET @lost_before = @cutoff;
 UPDATE conversation_content.capture_state SET content_lost_before_utc = @lost_before
 WHERE singleton = 1 AND (content_lost_before_utc IS NULL OR content_lost_before_utc < @lost_before);
 WITH oldest AS (
  SELECT TOP (@batch_size) interaction_id FROM conversation_content.interaction_bodies
  WHERE created_utc < @cutoff ORDER BY created_utc, interaction_id)
 DELETE FROM oldest OPTION (RECOMPILE);
 SET @bodies_deleted = @@ROWCOUNT;
 WITH oldest AS (
  SELECT TOP (@batch_size) interaction_id FROM conversation_content.response_summaries
  WHERE created_utc < @cutoff ORDER BY created_utc, interaction_id)
 DELETE FROM oldest OPTION (RECOMPILE);
 SET @summaries_deleted = @@ROWCOUNT;
 WITH oldest AS (
  SELECT TOP (@batch_size) id FROM conversation_content.capture_gaps
  WHERE newest_created_utc < @cutoff ORDER BY newest_created_utc, id)
 DELETE FROM oldest OPTION (RECOMPILE);
 SET @gaps_deleted = @@ROWCOUNT;
 IF EXISTS (SELECT 1 FROM conversation_content.interaction_bodies WHERE created_utc < @cutoff)
    OR EXISTS (SELECT 1 FROM conversation_content.response_summaries WHERE created_utc < @cutoff)
    OR EXISTS (SELECT 1 FROM conversation_content.capture_gaps WHERE newest_created_utc < @cutoff)
  SET @more_remaining = 1;
 UPDATE conversation_content.capture_state SET last_expiry_utc = SYSUTCDATETIME() WHERE singleton = 1;
END;
GO

-- AddCopilotConversationContent.ExpireAccessAudit_Sql
CREATE OR ALTER PROCEDURE conversation_content.expire_access_audit
 @audit_retention_days int,
 @batch_size int = 2000,
 @deleted int = NULL OUTPUT,
 @more_remaining bit = NULL OUTPUT
AS
BEGIN
 -- Deletes ONE batch of the oldest access-audit rows past their own retention period, which is at least 30 days
 -- and independent of the content's. @audit_retention_days = 0 keeps the audit for ever and deletes nothing.
 SET NOCOUNT ON;
 SELECT @deleted = 0, @more_remaining = 0;
 IF @@TRANCOUNT > 0
 BEGIN
  RAISERROR(N'expire_access_audit [51127]: call this outside a transaction, so that each batch commits on its own. Nothing was deleted, and your transaction is unchanged.', 16, 1);
  RETURN 51127;
 END;
 SET XACT_ABORT ON;
 SET IMPLICIT_TRANSACTIONS OFF;
 IF ISNULL(IS_MEMBER(N'conversation_content_service'), 0) <> 1 AND ISNULL(IS_MEMBER(N'db_owner'), 0) <> 1
  THROW 51125, N'expire_access_audit: only the analytics service identity (conversation_content_service) or a database owner can expire the access audit.', 1;
 IF @audit_retention_days IS NULL OR (@audit_retention_days <> 0 AND @audit_retention_days NOT BETWEEN 30 AND 3650)
  THROW 51126, N'expire_access_audit: @audit_retention_days must be 0 (keep the access audit for ever) or between 30 and 3650.', 1;
 IF @batch_size IS NULL OR @batch_size NOT BETWEEN 1 AND 4000
  THROW 51124, N'expire_access_audit: @batch_size must be between 1 and 4000, which keeps each batch below lock escalation.', 1;
 IF @audit_retention_days = 0 RETURN 0;
 DECLARE @cutoff datetime2(3) = DATEADD(DAY, -@audit_retention_days, SYSUTCDATETIME());
 WITH oldest AS (
  SELECT TOP (@batch_size) id FROM conversation_content.read_audit
  WHERE requested_utc < @cutoff ORDER BY requested_utc, id)
 DELETE FROM oldest OPTION (RECOMPILE);
 SET @deleted = @@ROWCOUNT;
 IF EXISTS (SELECT 1 FROM conversation_content.read_audit WHERE requested_utc < @cutoff)
  SET @more_remaining = 1;
 UPDATE conversation_content.capture_state SET last_audit_expiry_utc = SYSUTCDATETIME() WHERE singleton = 1;
END;
GO

-- AddCopilotConversationContent.ContentStatus_Sql
CREATE OR ALTER PROCEDURE conversation_content.get_content_status
 @from_utc datetime = NULL,
 @to_utc datetime = NULL,
 @user_id int = NULL
AS
BEGIN
 -- Whether content is captured and since when, how far expiry is behind, the capture failures recorded and, for a
 -- period, the capture gaps that overlap it. Never any content. Overdue hours are how long ago the oldest row held
 -- passed out of its retention period; up to one importer cycle is normal. With @user_id it also returns the
 -- period over which the importer has read that person's conversations while capture was on (user_reads), or NULLs
 -- when it has not: the person is outside its scope, was purged, or has not been reached yet. retained_from_utc is
 -- the later of the retention cutoff and content_lost_before_utc, the content-loss bound: the point before which
 -- content may already have been deleted. Expiry raises the bound first and then deletes in batches.
 SET NOCOUNT ON;
 DECLARE @is_reader bit = CASE WHEN ISNULL(IS_MEMBER(N'conversation_content_reader'), 0) = 1
                                 OR DATABASE_PRINCIPAL_ID() = 1 THEN 1 ELSE 0 END;
 DECLARE @is_auditor bit = CASE WHEN ISNULL(IS_MEMBER(N'conversation_content_auditor'), 0) = 1 THEN 1 ELSE 0 END;
 DECLARE @is_service bit = CASE WHEN ISNULL(IS_MEMBER(N'conversation_content_service'), 0) = 1
                                  OR ISNULL(IS_MEMBER(N'db_owner'), 0) = 1 THEN 1 ELSE 0 END;
 IF @is_reader = 0 AND @is_auditor = 0 AND @is_service = 0
  THROW 51161, N'get_content_status: needs membership of conversation_content_reader, conversation_content_auditor or conversation_content_service.', 1;
 IF (@from_utc IS NULL AND @to_utc IS NOT NULL) OR (@from_utc IS NOT NULL AND (@to_utc IS NULL OR @to_utc <= @from_utc))
  THROW 51162, N'get_content_status: give both @from_utc and @to_utc, with @from_utc first, or neither.', 1;
 DECLARE @now datetime2(0) = SYSUTCDATETIME();
 DECLARE @oldest_body datetime = (SELECT MIN(created_utc) FROM conversation_content.interaction_bodies);
 DECLARE @oldest_summary datetime = (SELECT MIN(created_utc) FROM conversation_content.response_summaries);
 DECLARE @oldest_content datetime = CASE WHEN @oldest_body IS NULL OR @oldest_summary < @oldest_body
                                         THEN @oldest_summary ELSE @oldest_body END;
 DECLARE @oldest_audit datetime2(3) = (SELECT MIN(requested_utc) FROM conversation_content.read_audit);
 SELECT
  CAST(CASE WHEN c.singleton IS NULL THEN 0 ELSE 1 END AS bit) AS state_recorded,
  CAST(ISNULL(c.full_capture_enabled, 0) AS bit) AS full_capture_enabled,
  CAST(ISNULL(c.summaries_enabled, 0) AS bit) AS summaries_enabled,
  c.retention_days, c.full_capture_since_utc, c.summaries_since_utc, c.summary_model_deployment,
  c.audit_retention_days, c.last_cycle_utc, c.covered_from_utc, c.last_expiry_utc, c.last_audit_expiry_utc,
  ISNULL(c.failed_bodies, 0) AS failed_bodies, ISNULL(c.failed_summaries, 0) AS failed_summaries,
  c.last_capture_failure_utc,
  CASE WHEN c.content_lost_before_utc > DATEADD(DAY, -c.retention_days, @now) THEN c.content_lost_before_utc
       ELSE CAST(DATEADD(DAY, -c.retention_days, @now) AS datetime2(7)) END AS retained_from_utc,
  @oldest_body AS oldest_body_utc,
  (SELECT MAX(created_utc) FROM conversation_content.interaction_bodies) AS newest_body_utc,
  @oldest_summary AS oldest_summary_utc,
  (SELECT MAX(created_utc) FROM conversation_content.response_summaries) AS newest_summary_utc,
  CASE WHEN c.retention_days IS NULL OR @oldest_content IS NULL
            OR @oldest_content >= DATEADD(DAY, -c.retention_days, @now) THEN 0
       ELSE DATEDIFF(HOUR, @oldest_content, DATEADD(DAY, -c.retention_days, @now)) END AS content_overdue_hours,
  @oldest_audit AS oldest_audit_utc,
  CASE WHEN ISNULL(c.audit_retention_days, 0) = 0 OR @oldest_audit IS NULL
            OR @oldest_audit >= DATEADD(DAY, -c.audit_retention_days, @now) THEN 0
       ELSE DATEDIFF(HOUR, @oldest_audit, DATEADD(DAY, -c.audit_retention_days, @now)) END AS audit_overdue_hours,
  CASE WHEN @from_utc IS NULL THEN NULL ELSE ISNULL((SELECT SUM(CAST(g.items AS bigint))
   FROM conversation_content.capture_gaps g WHERE g.content_kind = 1
   AND g.oldest_created_utc < @to_utc AND g.newest_created_utc >= @from_utc), 0) END AS period_body_gap_items,
  CASE WHEN @from_utc IS NULL THEN NULL ELSE ISNULL((SELECT SUM(CAST(g.items AS bigint))
   FROM conversation_content.capture_gaps g WHERE g.content_kind = 2
   AND g.oldest_created_utc < @to_utc AND g.newest_created_utc >= @from_utc), 0) END AS period_summary_gap_items,
  ur.read_from_utc AS user_read_from_utc, ur.read_to_utc AS user_read_to_utc,
  @is_reader AS caller_is_reader, @is_auditor AS caller_is_auditor, @is_service AS caller_is_service
 FROM (SELECT 1 AS one) AS o
 LEFT JOIN conversation_content.capture_state c ON c.singleton = 1
 LEFT JOIN conversation_content.user_reads ur ON ur.user_id = @user_id;
END;
GO

-- AddCopilotConversationContent.ReadAccessAudit_Sql
CREATE OR ALTER PROCEDURE conversation_content.read_access_audit
 @from_utc datetime2(3),
 @to_utc datetime2(3),
 @max_rows int = 1000
AS
BEGIN
 -- Who read conversation content, when, why, about whom, which page and how much. Holds no message text. For a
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
  cursor_out_created_utc, cursor_out_interaction_id
 FROM conversation_content.read_audit
 WHERE requested_utc >= @from_utc AND requested_utc < @to_utc
 ORDER BY requested_utc DESC, id DESC
 OPTION (RECOMPILE);
END;
GO

-- AddCopilotConversationContent.ValidateInstall_Sql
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
  (N'expire_access_audit'), (N'get_content_status'), (N'read_access_audit'), (N'find_uncaptured'), (N'validate_install');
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
  DECLARE @message nvarchar(2048) = LEFT(N'AddCopilotConversationContent: NOT finished - the conversation_content store failed validation, so the upgrade is not recorded as applied.'
   + @problems + N' Run the upgrade again as dbo or a member of db_owner: every step repairs what is missing.', 2048);
  THROW 51190, @message, 1;
 END;
END;
GO

-- AddCopilotConversationContent.Up_Grants_Sql
SET NOCOUNT ON;
GRANT EXECUTE ON OBJECT::conversation_content.read_conversations TO conversation_content_reader;
GRANT EXECUTE ON OBJECT::conversation_content.get_content_status TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_interactions TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_types TO conversation_content_reader;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_sessions TO conversation_content_reader;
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
GRANT EXECUTE ON OBJECT::conversation_content.expire_content TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.expire_access_audit TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.get_content_status TO conversation_content_service;
GRANT EXECUTE ON OBJECT::conversation_content.read_access_audit TO conversation_content_service;
GRANT SELECT ON OBJECT::dbo.copilot_interactions TO conversation_content_service;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_types TO conversation_content_service;
GRANT SELECT ON OBJECT::dbo.copilot_interaction_sessions TO conversation_content_service;
GRANT EXECUTE ON TYPE::conversation_content.interaction_body_list TO conversation_content_service;
GRANT EXECUTE ON TYPE::conversation_content.response_summary_list TO conversation_content_service;
GRANT EXECUTE ON TYPE::conversation_content.user_read_list TO conversation_content_service;
GRANT EXECUTE ON TYPE::conversation_content.interaction_id_list TO conversation_content_service;
GO

-- AddCopilotConversationContent.Up_Validate_Sql
SET NOCOUNT ON;
EXEC conversation_content.validate_install;
GO

/* =====================================================================================================
   Record the migration in __MigrationHistory - only if the store passes validation.

   conversation_content.validate_install checks the schema owner, the roles, the DENY to public, every
   column of every table and table type, the indexes, the three cascading foreign keys, that every
   procedure exists (not its definition) and every grant. It runs again here because sqlcmd and SSMS
   carry on past a failed batch, so the validation batch above failing does not by itself stop this
   one. It never checks data, and it is reached on every path, including a re-run against a database
   that is already up to date. A re-run in which a CREATE OR ALTER failed, leaving the old definition,
   can still pass it and end "already stamped": that line says only that the row exists. The model
   blob is copied from the predecessor's row, because this migration does not change the EF model: its
   .resx snapshot is byte-identical to the predecessor's.
   The prerequisite is checked before "already stamped", so a stamp of this migration never hides a
   missing predecessor: the pre-flight refuses that state too, and this batch can run on its own. Its
   reads of __MigrationHistory are WITH (READCOMMITTEDLOCK), as the pre-flight's are.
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
    RAISERROR('AddCopilotConversationContent: NOT stamped - %s Read the errors above (sqlcmd and SSMS carry on past a failed batch, so the first error may be further up), then re-run this script as dbo or a member of db_owner; every step repairs what is missing.', 16, 1, @problem) WITH NOWAIT;
END
ELSE IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId = N'202612041400001_IndexAgentProfileLookups')
BEGIN
    RAISERROR('AddCopilotConversationContent: NOT stamped - prerequisite migration 202612041400001_IndexAgentProfileLookups is not stamped in __MigrationHistory. Run the manual scripts in migration-id order, then re-run this script.', 16, 1) WITH NOWAIT;
END
ELSE IF EXISTS (SELECT 1 FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId = N'202612041500001_AddCopilotConversationContent')
BEGIN
    RAISERROR('AddCopilotConversationContent: __MigrationHistory is already stamped; nothing to do.', 0, 1) WITH NOWAIT;
END
ELSE
BEGIN
    -- Says "stamped" only once the row is written: with XACT_ABORT off, a failed INSERT (a DENY, say) would
    -- otherwise be followed by the message as if it had worked. An error compiling this batch (a renamed history
    -- column, say) stops it before it runs, so it prints neither: in output that shows informational messages, a
    -- run that ends without "stamped" or "already stamped" did not stamp. Both are severity 0, which the ODBC sqlcmd
    -- hides at -m 1 or any higher level; then look for the row itself, though a row an earlier run wrote stays after
    -- a failed re-run.
    DECLARE @stamped int = 0;
    BEGIN TRY
        INSERT dbo.__MigrationHistory(MigrationId,ContextKey,Model,ProductVersion)
        SELECT '202612041500001_AddCopilotConversationContent',ContextKey,Model,ProductVersion
        FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId='202612041400001_IndexAgentProfileLookups';
        SET @stamped = @@ROWCOUNT;
    END TRY
    BEGIN CATCH
        RAISERROR('AddCopilotConversationContent: NOT stamped - the upgrade is in place, but this run could not record it in __MigrationHistory, for the reason in the error that follows. If that is a duplicate key, another run recorded it at the same time, and running the script again confirms it ("already stamped"). Otherwise act on that error, then run the script again: it keeps what is already there, applies the procedures and grants again, and records the upgrade.', 16, 1) WITH NOWAIT;
        THROW;
    END CATCH;
    IF @stamped > 0
        RAISERROR('AddCopilotConversationContent: stamped __MigrationHistory.', 0, 1) WITH NOWAIT;
    ELSE
        RAISERROR('AddCopilotConversationContent: NOT stamped - prerequisite migration 202612041400001_IndexAgentProfileLookups is no longer stamped in __MigrationHistory: another session removed it while this script ran. Run the manual scripts in migration-id order, then re-run this script.', 16, 1) WITH NOWAIT;
END
GO

-- Restore the session. SET NOEXEC OFF still executes under NOEXEC, so when a client sends this batch, it runs
-- even after the pre-flight above turned NOEXEC on and skipped everything in between, and what follows it in this
-- batch runs too. It is a batch of its own, which reads no table, so that a lock time-out compiling the stamp batch
-- above fails only that batch, not this one. Then it puts back what the first batch recorded when it refused a
-- caller's transaction: XACT_ABORT ON if the refusal turned it off, and a lock time-out of -1 if the refusal
-- turned -1 into 0 and the session's is 0.
SET NOEXEC OFF;
DECLARE @restore nvarchar(40) = CONVERT(nvarchar(40), SESSION_CONTEXT(N'AddCopilotConversationContent.restore'));
IF @restore IS NOT NULL
BEGIN
    EXEC sys.sp_set_session_context @key = N'AddCopilotConversationContent.restore', @value = NULL;
    IF @restore LIKE N'%XACT_ABORT ON%' SET XACT_ABORT ON;
    IF @restore LIKE N'%LOCK_TIMEOUT -1%' AND @@LOCK_TIMEOUT = 0 SET LOCK_TIMEOUT -1;
END
