/* =====================================================================================================
   MANUAL SQL UPGRADE SCRIPT
   Migration: 202612041400001_IndexAgentProfileLookups
   Predecessor: 202610230900001_AddCopilotCostPreview
   =====================================================================================================
   For operators / DBAs who upgrade the Analytics database BY HAND instead of running the installer. It
   applies the migration's SQL verbatim (IndexAgentProfileLookups.Up_Sql), then stamps __MigrationHistory
   so EF (DatabaseUpgrader / MigrateDatabaseToLatestVersion) and the web app Health page treat it as
   applied.

   RUN ORDER
     Run every manual script in migration-id order. This one runs straight after
     202610230900001_AddCopilotCostPreview.manual.sql: that migration must already be stamped in
     __MigrationHistory. Without it this script changes nothing and stops with "NOT stamped", even
     where this migration's own row is already there.

   RUN IT OUTSIDE A TRANSACTION
     Each index build commits on its own. Started inside a transaction (including one SSMS opened for you
     because SET IMPLICIT_TRANSACTIONS is on), the builds would hold their locks on dbo.copilot_chats and
     dbo.copilot_studio_credit_daily until that transaction ended, and roll back with it, so the script
     changes nothing and stops with "NOT stamped": commit or roll back first (SELECT @@TRANCOUNT shows
     it). Run to its end in the same session (SSMS, or sqlcmd without -b), it leaves that transaction
     open, with your work in it, whether XACT_ABORT is on or off, in a session whose lock time-out is -1
     (the default) or 0. A positive one is left as it is, and SQL Server can still end a deadlock by
     rolling the transaction back: run it from a new session at the default. A client that disconnects
     at the error, such as sqlcmd -b, ends the session, and SQL Server rolls the transaction back. One
     that stops at the error but keeps the session (SSMS's :on error exit) leaves NOEXEC on: run the
     script's last batch in that session before you end the transaction. For a command-line run, use a
     new connection with no transaction open. The script turns IMPLICIT_TRANSACTIONS off for its session.

   WHAT IT DOES
     Indexes the agent profile's two single-agent reads:

       dbo.copilot_chats                IX_agent_id, widened in place (DROP_EXISTING) from (agent_id) to
                                          (agent_id, time_stamp) INCLUDE (user_id, app_host)
       dbo.copilot_studio_credit_daily  IX_copilot_studio_credit_daily_agent_id_usage_date, new:
                                          (agent_id, usage_date) INCLUDE (environment_id, environment_name,
                                                                          billed_credits, distinct_users)
       dbo.copilot_studio_credit_daily  IX_usage_date_dimension_hash, widened in place and still UNIQUE:
                                          (usage_date, dimension_hash) INCLUDE (distinct_users)

     IX_agent_id is widened rather than joined by a second index because copilot_chats takes one row per
     Copilot interaction, and every index on it is paid for on every insert. It still leads on agent_id,
     so it still serves the foreign key and every query that seeks on the agent today.

   CLASSIFICATION: PERFORMANCE-MOTIVATED
     Two existing indexes are rebuilt wider and one is added, to make the agent profile's reads seek.
     Measured before and after on a synthetic bench (6,000,000 interactions over 270 days, 200,000 users,
     a 240,000-line ledger; the real statements, read out of the built assembly). Logical reads of the
     profile's one read of copilot_chats:

       agent                      7 days            28 days           180 days
       busy   (~720,000 turns)    1,065 ->   132    4,214 ->   510    26,963 -> 3,251
       medium (~60,000 turns)     1,065 ->    15    4,214 ->    48    26,963 ->   277
       niche  (~300 turns)        1,195 ->     4    1,195 ->     4     1,195 ->     6

     The credit statement goes from two scans of the ledger (30,054 reads) to two seeks (409 reads at 7
     days, 2,218 at 180 days). The queries that already seek on copilot_chats.agent_id were measured too;
     see the pull request for #955.

   UPGRADE TIME
     The copilot_chats rebuild decides it: it reads the whole table. Measured offline on SQL Server 2019
     LocalDB at 6,000,000 interactions: 18 and 20 seconds in two runs, about 3 seconds per million, and
     the index about doubles (151 MB -> 316 MB). Budget for that rebuild, offline:

       interactions in copilot_chats    1,000,000    10,000,000      100,000,000
       IX_agent_id rebuild              ~5 seconds   30-60 seconds   5-10 minutes
       extra space kept afterwards      ~27 MB       ~275 MB         ~2.7 GB

     While it runs, the old index stays until the new one is complete: allow free space of about the new
     index's size (about 53 MB per million interactions) in the data file and, under the FULL recovery
     model, in the log. ONLINE builds take longer than these figures, and on Azure SQL Database the
     service tier's log-rate limit can decide the time.

     The two ledger indexes took between 2 and 20 seconds together at 240,000 billing lines, across
     three runs on a shared machine: the ledger grows with agents x environments x billing features x
     days, never with people.

     ONLINE is only ever TRIED, and only on Enterprise, Azure SQL Database and Azure SQL Managed Instance:
     there each build first attempts ONLINE and, if that is refused, falls back to an offline build that
     locks its table while it runs. On Standard or Express every build is offline. Each build's message
     ends "(online)" or "(offline)", so the log says which happened. The timings above were measured
     offline on LocalDB (Express); online builds were not measured and take longer.
     On EVERY edition: STOP THE IMPORTER, or at least run this script in a MAINTENANCE WINDOW. Running it
     alongside the importer is an option only where the messages show "(online)".

   SAFE TO RE-RUN
     Every index is checked before it is touched: one that already has its shape is skipped, and the EF
     model's unique index is never recreated if it is missing, nor made unique if it is not: either case
     prints a WARNING with a query for the duplicate (usage_date, dimension_hash) pairs, and the script
     carries on. Re-running the script against an upgraded database changes nothing and leaves the stamp
     in place. No wrapping transaction (matches suppressTransaction: true); an interrupted run converges
     on re-run. Touches no rows.

   A MISSING TABLE OR COLUMN IS AN ERROR
     Earlier migrations always create every table and column the two required builds need. If one is
     missing, the database has drifted from the migration chain: the script prints "FAILED" naming the
     index, table and column(s), BEFORE anything is changed, and then "NOT stamped". Restore the missing
     schema, then run the script again. Only the unique ledger index above is still skipped with a
     message when a column it needs is missing, because the script never recreates that index.
   ===================================================================================================== */

SET NOCOUNT ON;
SET IMPLICIT_TRANSACTIONS OFF;
SET QUOTED_IDENTIFIER ON;

/* =====================================================================================================
   PRE-FLIGHT - runs BEFORE anything is changed.

   sqlcmd and SSMS do NOT stop at an error: they abandon the failing batch and carry on with the next
   one. So a RAISERROR or THROW alone does not prevent an out-of-order run. SET NOEXEC ON is what makes
   the failure real: every following batch is compiled but not executed, and the SET NOEXEC OFF at the
   very end of the script restores the session.

   The check for an open transaction is a batch of its own, with the SET statements above, because it
   reads no table. A batch that names a table has to lock it to compile, so in a session with a
   LOCK_TIMEOUT, another session's schema change on __MigrationHistory fails the whole of the next batch
   before any of its checks runs. Had this check been in it, the index builds would have run inside the
   caller's transaction.

   When it refuses, this check also turns XACT_ABORT off, if it is on, and a lock time-out of -1 (wait for
   ever, the default) into 0. The batches it skips are still
   compiled, and compiling one locks the tables it names. With XACT_ABORT on, an error compiling one (such
   as that lock time-out) would make SQL Server roll back the caller's transaction, which the refusal
   leaves to its owner. Waiting for such a lock could deadlock with a session that waits for the caller,
   and SQL Server can end a deadlock by rolling back the caller's transaction. With a time-out of 0 the
   compile fails at once instead, with "Lock request time out period exceeded", which changes nothing.
   A positive time-out is left as it is (SET LOCK_TIMEOUT takes only a constant, so only -1 can be put
   back), and a deadlock can still end a wait in it: run the script from a new session at the default.
   What to put back is kept in the session context. If it is too full for that, the check says what to run
   when the script ends: neither the last batch nor the next run's first batch can put the settings back,
   so run that yourself once NOEXEC is off. After a refusal that turned -1 into 0 and recorded it, those
   batches put -1 back over a time-out of 0, even one the session set after the refusal: set a 0 of your
   own only after the last batch has run.

   A client that stops at the refusal and keeps the session (SSMS's :on error exit, for example) leaves
   NOEXEC on, and these settings changed: the refusal says to run the last batch on its own, which puts
   back what the refusal recorded. Until NOEXEC is off, SQL Server skips almost everything the session
   sends, even a COMMIT (SET NOEXEC OFF and a few other SET options, such as QUOTED_IDENTIFIER, still take
   effect), so a new run of the whole script there upgrades and stamps nothing, and can stop before its
   last batch: SQL Server still compiles each batch it skips, and such a client stops at an error doing
   so, such as a lock time-out. Once NOEXEC is off, the next run's first batch puts back what the refusal
   recorded before it does anything else.

   Every read of __MigrationHistory is WITH (READCOMMITTEDLOCK), whatever the session's isolation level.
   Under READ UNCOMMITTED, another session's unfinished stamp of the prerequisite would pass for one, and
   the stamp at the end would copy it: if that session then rolled back, this migration would be recorded
   without its prerequisite. The hint makes the read wait for that session instead.
   ===================================================================================================== */
DECLARE @restore nvarchar(40) = CONVERT(nvarchar(40), SESSION_CONTEXT(N'IndexAgentProfileLookups.restore'));
IF @restore IS NOT NULL
BEGIN
    -- An earlier run refused a transaction in this session, and its client stopped before the last batch.
    EXEC sys.sp_set_session_context @key = N'IndexAgentProfileLookups.restore', @value = NULL;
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
            EXEC sys.sp_set_session_context @key = N'IndexAgentProfileLookups.restore', @value = @restore;
        END TRY
        BEGIN CATCH
            DECLARE @why nvarchar(2048) = ERROR_MESSAGE();
            RAISERROR('IndexAgentProfileLookups: this session''s settings could not be recorded for the script''s last batch to put back (%s). When the script ends, run this in the same session: %s', 16, 1, @why, @restore) WITH NOWAIT;
        END CATCH;
    END
    RAISERROR('IndexAgentProfileLookups: NOT stamped - run this script outside a transaction. This session has a transaction open (SELECT @@TRANCOUNT shows it), and the index builds would hold their locks on dbo.copilot_chats and dbo.copilot_studio_credit_daily until it ends, and roll back with it. Commit or roll back that transaction, then run the script again. Nothing has been changed. If your client stopped at this error, first run the script''s last batch (from SET NOEXEC OFF; to the end) on its own in this session: until then SQL Server skips almost everything you run in it, even a COMMIT. Running the whole script again there upgrades and stamps nothing, and an error compiling a batch it skips can stop your client before that last batch.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END
GO

IF OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
    RAISERROR('IndexAgentProfileLookups: NOT stamped - dbo.__MigrationHistory does not exist, so this does not look like an Analytics database. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId = N'202610230900001_AddCopilotCostPreview')
BEGIN
    RAISERROR('IndexAgentProfileLookups: NOT stamped - prerequisite migration 202610230900001_AddCopilotCostPreview is not stamped in __MigrationHistory. Run the manual scripts in migration-id order. Nothing has been changed.', 16, 1) WITH NOWAIT;
    SET NOEXEC ON;
END
GO
SET NOCOUNT ON;

DECLARE @migration nvarchar(100) = N'IndexAgentProfileLookups';
DECLARE @start datetime2(3) = SYSUTCDATETIME();
DECLARE @stepStart datetime2(3);
DECLARE @msg nvarchar(2000);
DECLARE @edition int = CAST(SERVERPROPERTY('EngineEdition') AS int);
DECLARE @canOnline bit;
DECLARE @sql nvarchar(max);
DECLARE @onlineSql nvarchar(max);
DECLARE @onlineDone bit;
DECLARE @step int = 0;
DECLARE @table sysname;
DECLARE @index sysname;
DECLARE @keys nvarchar(400);
DECLARE @include nvarchar(400);
DECLARE @createIfMissing bit;
DECLARE @objectId int;
DECLARE @indexId int;
DECLARE @isUnique bit;
DECLARE @isCurrent bit;
DECLARE @rowCount bigint;
DECLARE @missing nvarchar(400);

-- The three indexes, in build order. key_ordinal 0 in @targetColumn is an INCLUDE column. An index is widened in
-- place (DROP_EXISTING) when it exists in another shape, created when it is missing and create_if_missing is 1,
-- and left alone when it already has this shape.
DECLARE @target TABLE (step int NOT NULL PRIMARY KEY, table_name sysname NOT NULL, index_name sysname NOT NULL,
    key_list nvarchar(400) NOT NULL, include_list nvarchar(400) NOT NULL, create_if_missing bit NOT NULL);
DECLARE @targetColumn TABLE (step int NOT NULL, column_name sysname NOT NULL, key_ordinal int NOT NULL);

INSERT INTO @target (step, table_name, index_name, key_list, include_list, create_if_missing) VALUES
    (1, N'copilot_chats', N'IX_agent_id',
        N'[agent_id], [time_stamp]', N'[user_id], [app_host]', 1),
    (2, N'copilot_studio_credit_daily', N'IX_copilot_studio_credit_daily_agent_id_usage_date',
        N'[agent_id], [usage_date]', N'[environment_id], [environment_name], [billed_credits], [distinct_users]', 1),
    (3, N'copilot_studio_credit_daily', N'IX_usage_date_dimension_hash',
        N'[usage_date], [dimension_hash]', N'[distinct_users]', 0);

INSERT INTO @targetColumn (step, column_name, key_ordinal) VALUES
    (1, N'agent_id', 1), (1, N'time_stamp', 2), (1, N'user_id', 0), (1, N'app_host', 0),
    (2, N'agent_id', 1), (2, N'usage_date', 2), (2, N'environment_id', 0), (2, N'environment_name', 0),
    (2, N'billed_credits', 0), (2, N'distinct_users', 0),
    (3, N'usage_date', 1), (3, N'dimension_hash', 2), (3, N'distinct_users', 0);

-- ONLINE index operations exist only on Enterprise (3), Azure SQL DB (5) and Azure SQL MI (8).
-- Express / Standard / LocalDB reject them; the attempt runs through sp_executesql inside
-- TRY/CATCH so that rejection is catchable and we can fall back to an offline build.
SET @canOnline = CASE WHEN @edition IN (3, 5, 8) THEN 1 ELSE 0 END;

SET @msg = @migration + N': starting at ' + CONVERT(nvarchar(30), @start, 121) + N' UTC; EngineEdition='
    + CAST(@edition AS nvarchar(10))
    + CASE WHEN @canOnline = 1
        THEN N'; ONLINE index builds will be attempted (with offline fallback).'
        ELSE N'; ONLINE index builds are not supported on this edition, so each build locks its table while it runs - run this with the importer stopped, in a maintenance window.' END;
RAISERROR(@msg, 0, 1) WITH NOWAIT;

-- Earlier migrations create every table and column the two required builds need, unconditionally, so one that is
-- missing means this database has drifted from the migration chain. Skipping that build would let the upgrade record
-- this migration without its index, and Entity Framework never runs a recorded migration again, so the upgrade stops
-- here instead, before anything is changed. Only IX_usage_date_dimension_hash (create_if_missing 0) is still skipped
-- with a message, in the loop below.
WHILE 1 = 1
BEGIN
    SELECT TOP (1) @step = step, @table = table_name, @index = index_name
    FROM @target
    WHERE step > @step AND create_if_missing = 1
    ORDER BY step;
    IF @@ROWCOUNT = 0 BREAK;

    SET @objectId = OBJECT_ID(N'dbo.' + @table, N'U');
    SET @missing = NULL;
    SELECT @missing = ISNULL(@missing + N', ', N'') + QUOTENAME(t.column_name)
    FROM @targetColumn AS t
    WHERE t.step = @step
      AND NOT EXISTS (SELECT 1 FROM sys.columns AS c WHERE c.object_id = @objectId AND c.name = t.column_name);

    IF @objectId IS NULL OR @missing IS NOT NULL
    BEGIN
        SET @msg = @migration + N': FAILED - [' + @index + N'] needs '
            + CASE WHEN @objectId IS NULL
                   THEN N'table dbo.' + @table + N', which does not exist'
                   ELSE N'column(s) ' + @missing + N' of dbo.' + @table + N', missing from this database' END
            + N'. Earlier migrations always create every table and column this migration needs, so this database has'
            + N' drifted from the migration chain. Nothing has been changed and this migration is not recorded:'
            + N' restore the missing schema, then run the upgrade again.';
        RAISERROR(@msg, 16, 1) WITH NOWAIT;
        RETURN;
    END
END
SET @step = 0;

-- The Entity Framework model expects IX_usage_date_dimension_hash to be UNIQUE. This migration widens it where it
-- exists, keeping its uniqueness, and never creates it or makes it unique: that can fail on rows already there. So
-- a database where it is missing or not unique is warned, and the upgrade carries on.
IF OBJECT_ID(N'dbo.copilot_studio_credit_daily', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE object_id = OBJECT_ID(N'dbo.copilot_studio_credit_daily')
                     AND name = N'IX_usage_date_dimension_hash' AND is_unique = 1)
BEGIN
    SET @msg = @migration + N': WARNING - [IX_usage_date_dimension_hash] on copilot_studio_credit_daily is '
        + CASE WHEN EXISTS (SELECT 1 FROM sys.indexes
                            WHERE object_id = OBJECT_ID(N'dbo.copilot_studio_credit_daily')
                              AND name = N'IX_usage_date_dimension_hash')
               THEN N'not UNIQUE' ELSE N'missing' END
        + N'. The Entity Framework model expects a UNIQUE index on (usage_date, dimension_hash). This migration neither'
        + N' creates it nor changes its uniqueness, and carries on. Before recreating it as UNIQUE, find the duplicate'
        + N' (usage_date, dimension_hash) pairs with: SELECT usage_date, dimension_hash, COUNT(*) AS lines'
        + N' FROM dbo.copilot_studio_credit_daily GROUP BY usage_date, dimension_hash HAVING COUNT(*) > 1;';
    RAISERROR(@msg, 10, 1) WITH NOWAIT;
END

WHILE 1 = 1
BEGIN
    SELECT TOP (1) @step = step, @table = table_name, @index = index_name, @keys = key_list,
           @include = include_list, @createIfMissing = create_if_missing
    FROM @target
    WHERE step > @step
    ORDER BY step;
    IF @@ROWCOUNT = 0 BREAK;

    SET @objectId = OBJECT_ID(N'dbo.' + @table, N'U');
    SET @indexId = NULL;
    SET @isUnique = 0;
    SET @isCurrent = 0;
    SET @onlineDone = 0;

    -- Only IX_usage_date_dimension_hash can reach these two skips: the check above has already stopped the upgrade
    -- for a required build's missing table or column.
    IF @objectId IS NULL
    BEGIN
        SET @msg = @migration + N': dbo.' + @table + N' does not exist; skipping [' + @index + N'].';
        RAISERROR(@msg, 0, 1) WITH NOWAIT;
        CONTINUE;
    END

    IF EXISTS (SELECT 1 FROM @targetColumn AS t
               WHERE t.step = @step
                 AND NOT EXISTS (SELECT 1 FROM sys.columns AS c WHERE c.object_id = @objectId AND c.name = t.column_name))
    BEGIN
        SET @msg = @migration + N': dbo.' + @table + N' is missing a column [' + @index + N'] needs; skipping it.';
        RAISERROR(@msg, 0, 1) WITH NOWAIT;
        CONTINUE;
    END

    SELECT @indexId = i.index_id, @isUnique = i.is_unique
    FROM sys.indexes AS i
    WHERE i.object_id = @objectId AND i.name = @index;

    -- Current means: enabled, unfiltered, exactly these key columns in this order, and every INCLUDE column
    -- present. The INCLUDE list is the reason for this migration, so a missing one is never treated as current.
    IF @indexId IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM sys.indexes AS i
                       WHERE i.object_id = @objectId AND i.index_id = @indexId
                         AND (i.has_filter = 1 OR i.is_disabled = 1))
       AND NOT EXISTS (SELECT 1 FROM @targetColumn AS t
                       WHERE t.step = @step
                         AND NOT EXISTS (SELECT 1 FROM sys.index_columns AS ic
                                         JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                                         WHERE ic.object_id = @objectId AND ic.index_id = @indexId
                                           AND c.name = t.column_name
                                           AND ic.key_ordinal = t.key_ordinal
                                           AND ic.is_included_column = CASE WHEN t.key_ordinal = 0 THEN 1 ELSE 0 END))
       AND (SELECT COUNT(*) FROM sys.index_columns AS ic
            WHERE ic.object_id = @objectId AND ic.index_id = @indexId AND ic.key_ordinal > 0)
         = (SELECT COUNT(*) FROM @targetColumn AS t WHERE t.step = @step AND t.key_ordinal > 0)
        SET @isCurrent = 1;

    IF @isCurrent = 1
    BEGIN
        SET @msg = @migration + N': [' + @index + N'] on ' + @table + N' already has this shape; skipping.';
        RAISERROR(@msg, 0, 1) WITH NOWAIT;
        CONTINUE;
    END

    IF @indexId IS NULL AND @createIfMissing = 0
    BEGIN
        SET @msg = @migration + N': [' + @index + N'] on ' + @table + N' does not exist. It belongs to the Entity Framework model and a unique index can fail to build on the rows already there, so it is not recreated here (see the warning above); skipping.';
        RAISERROR(@msg, 0, 1) WITH NOWAIT;
        CONTINUE;
    END

    SET @rowCount = (SELECT ISNULL(SUM(p.rows), 0) FROM sys.partitions AS p
                     WHERE p.object_id = @objectId AND p.index_id IN (0, 1));
    SET @stepStart = SYSUTCDATETIME();
    SET @msg = @migration
        + CASE WHEN @indexId IS NULL THEN N': creating [' ELSE N': widening [' END
        + @index + N'] on ' + @table + N' to (' + @keys + N') INCLUDE (' + @include + N'); row estimate '
        + CAST(@rowCount AS nvarchar(20)) + N'.';
    RAISERROR(@msg, 0, 1) WITH NOWAIT;

    -- Uniqueness is kept as it is. DROP_EXISTING replaces the index in one atomic statement, so the table is never
    -- left without it, and the foreign key on copilot_chats.agent_id keeps an index to check against throughout.
    SET @sql = N'CREATE ' + CASE WHEN @isUnique = 1 THEN N'UNIQUE ' ELSE N'' END + N'NONCLUSTERED INDEX '
        + QUOTENAME(@index) + N' ON [dbo].' + QUOTENAME(@table) + N' (' + @keys + N') INCLUDE (' + @include + N')';

    IF @canOnline = 1
    BEGIN
        BEGIN TRY
            SET @onlineSql = @sql + N' WITH ('
                + CASE WHEN @indexId IS NULL THEN N'' ELSE N'DROP_EXISTING = ON, ' END
                + N'ONLINE = ON);';
            EXEC sp_executesql @onlineSql;
            SET @onlineDone = 1;
        END TRY
        BEGIN CATCH
            SET @msg = @migration + N': ONLINE build of [' + @index + N'] on ' + @table
                + N' unavailable (' + ERROR_MESSAGE() + N'); retrying offline.';
            RAISERROR(@msg, 0, 1) WITH NOWAIT;
        END CATCH
    END

    IF @onlineDone = 0
    BEGIN
        SET @sql = @sql + CASE WHEN @indexId IS NULL THEN N';' ELSE N' WITH (DROP_EXISTING = ON);' END;
        EXEC sp_executesql @sql;
    END

    SET @msg = @migration + N': [' + @index + N'] on ' + @table + N' ready in '
        + CAST(DATEDIFF(MILLISECOND, @stepStart, SYSUTCDATETIME()) AS nvarchar(20))
        + N'ms (' + CASE WHEN @onlineDone = 1 THEN N'online' ELSE N'offline' END + N').';
    RAISERROR(@msg, 0, 1) WITH NOWAIT;
END

SET @msg = @migration + N': finished in '
    + CAST(DATEDIFF(MILLISECOND, @start, SYSUTCDATETIME()) AS nvarchar(20)) + N'ms.';
RAISERROR(@msg, 0, 1) WITH NOWAIT;

GO

/* =====================================================================================================
   Record the migration in __MigrationHistory.

   The guard checks SCHEMA only - that every index this script builds has its new shape - and never any
   data. It is reached on every path, including a re-run against a database that is already up to date.
   It checks the SHAPE, not just the name: CREATE INDEX ... WITH (DROP_EXISTING = ON) is atomic, so a
   widening that fails leaves the narrow index in place under the same name, and a guard that only asked
   whether IX_agent_id exists would stamp a failed apply as complete, after which EF never retries it.
   The shape is the one the migration itself treats as current: enabled, unfiltered, exactly its key
   columns in order (no more, no fewer) and every INCLUDE column present.
   IX_usage_date_dimension_hash is checked only where it exists, because the migration widens it where it
   exists and does not recreate it; a missing or non-unique one gets the warning above and is no reason
   to hold the stamp back, because the installer's path stamps the same Up whenever it succeeds.

   The model blob is copied from the predecessor's row, because this migration does not change the EF
   model: its .resx snapshot is byte-identical to the predecessor's.
   The prerequisite is checked before "already stamped", so a stamp of this migration never hides a
   missing predecessor: the pre-flight refuses that state too, and this batch can run on its own. Its
   reads of __MigrationHistory are WITH (READCOMMITTEDLOCK), as the pre-flight's are.
   ===================================================================================================== */
IF EXISTS (
    SELECT 1
    FROM (VALUES
        (N'copilot_chats', N'IX_agent_id', N'agent_id', 1),
        (N'copilot_chats', N'IX_agent_id', N'time_stamp', 2),
        (N'copilot_chats', N'IX_agent_id', N'user_id', 0),
        (N'copilot_chats', N'IX_agent_id', N'app_host', 0),
        (N'copilot_studio_credit_daily', N'IX_copilot_studio_credit_daily_agent_id_usage_date', N'agent_id', 1),
        (N'copilot_studio_credit_daily', N'IX_copilot_studio_credit_daily_agent_id_usage_date', N'usage_date', 2),
        (N'copilot_studio_credit_daily', N'IX_copilot_studio_credit_daily_agent_id_usage_date', N'environment_id', 0),
        (N'copilot_studio_credit_daily', N'IX_copilot_studio_credit_daily_agent_id_usage_date', N'environment_name', 0),
        (N'copilot_studio_credit_daily', N'IX_copilot_studio_credit_daily_agent_id_usage_date', N'billed_credits', 0),
        (N'copilot_studio_credit_daily', N'IX_copilot_studio_credit_daily_agent_id_usage_date', N'distinct_users', 0),
        (N'copilot_studio_credit_daily', N'IX_usage_date_dimension_hash', N'usage_date', 1),
        (N'copilot_studio_credit_daily', N'IX_usage_date_dimension_hash', N'dimension_hash', 2),
        (N'copilot_studio_credit_daily', N'IX_usage_date_dimension_hash', N'distinct_users', 0)
    ) AS t (table_name, index_name, column_name, key_ordinal)
    WHERE NOT EXISTS (SELECT 1 FROM sys.indexes AS i
                      JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                      JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                      WHERE i.object_id = OBJECT_ID(N'dbo.' + t.table_name) AND i.name = t.index_name
                        AND i.is_disabled = 0 AND i.has_filter = 0
                        AND c.name = t.column_name
                        AND ic.key_ordinal = t.key_ordinal
                        AND ic.is_included_column = CASE WHEN t.key_ordinal = 0 THEN 1 ELSE 0 END)
      AND NOT (t.index_name = N'IX_usage_date_dimension_hash'
               AND NOT EXISTS (SELECT 1 FROM sys.indexes
                               WHERE object_id = OBJECT_ID(N'dbo.copilot_studio_credit_daily')
                                 AND name = N'IX_usage_date_dimension_hash')))
   OR EXISTS (
    SELECT 1
    FROM (VALUES
        (N'copilot_chats', N'IX_agent_id', 2),
        (N'copilot_studio_credit_daily', N'IX_copilot_studio_credit_daily_agent_id_usage_date', 2),
        (N'copilot_studio_credit_daily', N'IX_usage_date_dimension_hash', 2)
    ) AS k (table_name, index_name, key_columns)
    JOIN sys.indexes AS i ON i.object_id = OBJECT_ID(N'dbo.' + k.table_name) AND i.name = k.index_name
    WHERE (SELECT COUNT(*) FROM sys.index_columns AS ic
           WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0) <> k.key_columns)
BEGIN
    RAISERROR('IndexAgentProfileLookups: NOT stamped - an index this script builds is missing or does not have its new shape yet: IX_agent_id on dbo.copilot_chats, IX_copilot_studio_credit_daily_agent_id_usage_date or IX_usage_date_dimension_hash on dbo.copilot_studio_credit_daily. Read the messages above (sqlcmd and SSMS carry on past a failed batch, so the first error may be further up), then re-run this script; every step is guarded.', 16, 1) WITH NOWAIT;
END
ELSE IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId = N'202610230900001_AddCopilotCostPreview')
BEGIN
    RAISERROR('IndexAgentProfileLookups: NOT stamped - prerequisite migration 202610230900001_AddCopilotCostPreview is not stamped in __MigrationHistory. Run the manual scripts in migration-id order, then re-run this script.', 16, 1) WITH NOWAIT;
END
ELSE IF EXISTS (SELECT 1 FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId = N'202612041400001_IndexAgentProfileLookups')
BEGIN
    RAISERROR('IndexAgentProfileLookups: __MigrationHistory is already stamped; nothing to do.', 0, 1) WITH NOWAIT;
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
        SELECT '202612041400001_IndexAgentProfileLookups',ContextKey,Model,ProductVersion
        FROM dbo.__MigrationHistory WITH (READCOMMITTEDLOCK) WHERE MigrationId='202610230900001_AddCopilotCostPreview';
        SET @stamped = @@ROWCOUNT;
    END TRY
    BEGIN CATCH
        RAISERROR('IndexAgentProfileLookups: NOT stamped - the indexes are in place, but this run could not record the upgrade in __MigrationHistory, for the reason in the error that follows. If that is a duplicate key, another run recorded it at the same time, and running the script again confirms it ("already stamped"). Otherwise act on that error, then run the script again: it skips every index that already has its shape, and records the upgrade.', 16, 1) WITH NOWAIT;
        THROW;
    END CATCH;
    IF @stamped > 0
        RAISERROR('IndexAgentProfileLookups: stamped __MigrationHistory.', 0, 1) WITH NOWAIT;
    ELSE
        RAISERROR('IndexAgentProfileLookups: NOT stamped - prerequisite migration 202610230900001_AddCopilotCostPreview is no longer stamped in __MigrationHistory: another session removed it while this script ran. Run the manual scripts in migration-id order, then re-run this script.', 16, 1) WITH NOWAIT;
END
GO

-- Restore the session. SET NOEXEC OFF still executes under NOEXEC, so when a client sends this batch, it runs
-- even after the pre-flight above turned NOEXEC on and skipped everything in between, and what follows it in this
-- batch runs too. It is a batch of its own, which reads no table, so that a lock time-out compiling the stamp batch
-- above fails only that batch, not this one. Then it puts back what the first batch recorded when it refused a
-- caller's transaction: XACT_ABORT ON if the refusal turned it off, and a lock time-out of -1 if the refusal
-- turned -1 into 0 and the session's is 0.
SET NOEXEC OFF;
DECLARE @restore nvarchar(40) = CONVERT(nvarchar(40), SESSION_CONTEXT(N'IndexAgentProfileLookups.restore'));
IF @restore IS NOT NULL
BEGIN
    EXEC sys.sp_set_session_context @key = N'IndexAgentProfileLookups.restore', @value = NULL;
    IF @restore LIKE N'%XACT_ABORT ON%' SET XACT_ABORT ON;
    IF @restore LIKE N'%LOCK_TIMEOUT -1%' AND @@LOCK_TIMEOUT = 0 SET LOCK_TIMEOUT -1;
END
