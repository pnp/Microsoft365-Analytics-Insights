namespace Common.Entities.Migrations
{
    using System;
    using System.Data.Entity.Migrations;

    /// <summary>
    /// Indexes the agent profile's two single-agent reads (milestone 28): one agent's interactions in a window, from
    /// <c>dbo.copilot_chats</c>, and one agent's lines in the Copilot Studio credit ledger,
    /// <c>dbo.copilot_studio_credit_daily</c>.
    ///
    /// Shape:
    /// <code>
    /// copilot_chats                 IX_agent_id (widened)   (agent_id, time_stamp) INCLUDE (user_id, app_host)
    /// copilot_studio_credit_daily   IX_copilot_studio_credit_daily_agent_id_usage_date (new)
    ///                                                       (agent_id, usage_date)
    ///                                                       INCLUDE (environment_id, environment_name, billed_credits,
    ///                                                                distinct_users)
    /// copilot_studio_credit_daily   IX_usage_date_dimension_hash (widened, still UNIQUE)
    ///                                                       (usage_date, dimension_hash) INCLUDE (distinct_users)
    /// </code>
    ///
    /// Why: no existing index fitted a date-filtered read of one agent. <c>IX_agent_id</c> was the Entity Framework
    /// foreign-key index, keyed on the agent alone with nothing included, so the profile either sought every interaction
    /// the agent ever had and looked each one up in the clustered index, or read the whole window of the time-stamp
    /// index for every agent. The credit statement read the whole ledger twice: once for the months that hold a withheld
    /// line, which needs <c>distinct_users</c>, and once for the agent's lines.
    ///
    /// Why widen <c>IX_agent_id</c> rather than add a second index: <c>copilot_chats</c> takes a row per Copilot
    /// interaction, so every extra index is paid for on every insert. The widened index still leads on
    /// <c>agent_id</c>, so it still serves the foreign key and every query that seeks on the agent today.
    ///
    /// MEASURED IMPACT - synthetic bench: 6,000,000 interactions over 270 days, 200,000 users and a 240,000-line ledger,
    /// SQL Server 2019 LocalDB, warm cache, the real profile statements read out of the built assembly. Logical reads of
    /// the grain fill (the one read of <c>copilot_chats</c>), before and after:
    ///
    /// <code>
    /// agent (its interactions)    7 days            28 days           180 days
    /// busy   (~720,000)           1,065 ->   132    4,214 ->   510    26,963 -> 3,251
    /// medium (~60,000)            1,065 ->    15    4,214 ->    48    26,963 ->   277
    /// niche  (~300)               1,195 ->     4    1,195 ->     4     1,195 ->     6
    /// </code>
    ///
    /// Plan: a range of the time-stamp index (or a seek on the agent with a key lookup per interaction) becomes one
    /// <c>Index Seek</c> on <c>IX_agent_id</c>, so the cost follows the agent's own interactions in the window rather
    /// than everyone's. The credit statement goes from two scans of the ledger (30,054 reads) to two seeks (409 reads at
    /// 7 days, 2,218 at 180 days).
    ///
    /// Cost: measured offline on the bench, the widened <c>IX_agent_id</c> took 18 and 20 seconds to build in two runs
    /// (about 3 seconds per million interactions) and is about twice the size of the narrow one (316 MB against 151 MB
    /// at 6,000,000 rows, so 27 MB more per million). The two ledger indexes took between 2 and 20 seconds together at
    /// 240,000 lines across three runs on a shared machine. Budget offline: about 5 seconds at 1,000,000 interactions,
    /// 30 to 60 seconds at 10,000,000 and 5 to 10 minutes at 100,000,000. ONLINE builds take longer.
    ///
    /// This migration changes only the SQL schema, not the EF entity model, so its snapshot is byte-identical to the
    /// previous migration's and EF never raises <c>AutomaticDataLossException</c>.
    ///
    /// Safety: idempotent and guarded. Each index's table, columns and current definition are checked, so a database
    /// that already has the shape is skipped. Earlier migrations always create every table and column the two required
    /// builds need, so a missing one means the database has drifted from the migration chain: the Up then stops with an
    /// error (severity 16) naming the index, table and column(s), before anything is changed, and the migration is not
    /// recorded. Skipping instead would let the installer record it without its index, and EF never runs a recorded
    /// migration again. A missing <c>IX_usage_date_dimension_hash</c> is not recreated, and is the one index whose
    /// missing table or column is still only skipped: it belongs to the EF model, and a unique index can fail to
    /// build on rows that are already there. Uniqueness is never changed: a missing or non-unique
    /// <c>IX_usage_date_dimension_hash</c> gets a warning (severity 10) with a query for its duplicate pairs, and the
    /// upgrade carries on. Each build attempts <c>ONLINE</c> on capable editions (Enterprise 3 / Azure SQL DB 5 / MI 8)
    /// via <c>sp_executesql</c> inside <c>TRY/CATCH</c> - that error is only catchable when issued that way - and falls
    /// back to an offline build, which locks the table while it runs; each build's message ends "(online)" or
    /// "(offline)". The timings above were measured offline; online builds take longer. On every edition, stop the
    /// importer or at least plan a maintenance window: running alongside the importer is an option only where the
    /// messages say "(online)". Runs outside the EF transaction (<c>suppressTransaction: true</c>) so an interrupted
    /// upgrade converges on re-run.
    /// </summary>
    public sealed partial class IndexAgentProfileLookups : DbMigration
    {
        /// <summary>
        /// SQL executed by <see cref="Up"/>. Exposed as a constant so the unit tests and the manual upgrade script run
        /// exactly the same statements.
        /// </summary>
        public const string Up_Sql = @"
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
";

        /// <summary>
        /// SQL executed by <see cref="Down"/>. Returns <c>IX_agent_id</c> and <c>IX_usage_date_dimension_hash</c> to the
        /// shapes the Entity Framework model created, keeping their uniqueness, and drops the ledger's agent index.
        /// <c>IX_agent_id</c> is narrowed rather than dropped: it is the foreign key's index. Idempotent and guarded;
        /// offline.
        /// </summary>
        public const string Down_Sql = @"
SET NOCOUNT ON;

IF OBJECT_ID(N'dbo.copilot_chats', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.copilot_chats', N'agent_id') IS NOT NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.copilot_chats') AND name = N'IX_agent_id')
        CREATE NONCLUSTERED INDEX [IX_agent_id] ON [dbo].[copilot_chats] ([agent_id]);
    ELSE IF EXISTS (SELECT 1 FROM sys.indexes AS i
                    JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                    WHERE i.object_id = OBJECT_ID(N'dbo.copilot_chats') AND i.name = N'IX_agent_id'
                      AND (ic.key_ordinal > 1 OR ic.is_included_column = 1))
        CREATE NONCLUSTERED INDEX [IX_agent_id] ON [dbo].[copilot_chats] ([agent_id]) WITH (DROP_EXISTING = ON);
END

IF EXISTS (SELECT 1 FROM sys.indexes
           WHERE object_id = OBJECT_ID(N'dbo.copilot_studio_credit_daily')
             AND name = N'IX_copilot_studio_credit_daily_agent_id_usage_date')
    DROP INDEX [IX_copilot_studio_credit_daily_agent_id_usage_date] ON [dbo].[copilot_studio_credit_daily];

IF EXISTS (SELECT 1 FROM sys.indexes AS i
           JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
           WHERE i.object_id = OBJECT_ID(N'dbo.copilot_studio_credit_daily') AND i.name = N'IX_usage_date_dimension_hash'
             AND ic.is_included_column = 1)
BEGIN
    IF EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'dbo.copilot_studio_credit_daily') AND name = N'IX_usage_date_dimension_hash'
                 AND is_unique = 1)
        CREATE UNIQUE NONCLUSTERED INDEX [IX_usage_date_dimension_hash]
            ON [dbo].[copilot_studio_credit_daily] ([usage_date], [dimension_hash]) WITH (DROP_EXISTING = ON);
    ELSE
        CREATE NONCLUSTERED INDEX [IX_usage_date_dimension_hash]
            ON [dbo].[copilot_studio_credit_daily] ([usage_date], [dimension_hash]) WITH (DROP_EXISTING = ON);
END
";

        public override void Up()
        {
            Console.WriteLine("DB SCHEMA: Applying 'IndexAgentProfileLookups'. Widens IX_agent_id on dbo.copilot_chats to (agent_id, time_stamp) INCLUDE (user_id, app_host), adds IX_copilot_studio_credit_daily_agent_id_usage_date to the Copilot Studio credit ledger and adds distinct_users to its IX_usage_date_dimension_hash, so the agent profile reads one agent's interactions and credit lines with index seeks. dbo.copilot_chats holds one row per Copilot interaction and reaches tens of millions of rows on a large tenant. Each build tries ONLINE on Enterprise, Azure SQL Database and Managed Instance and otherwise locks its table while it runs, so stop the importer, or at least plan a maintenance window, on every edition. Check the SQL session for live progress (RAISERROR ... WITH NOWAIT).");
            Sql(Up_Sql, suppressTransaction: true);
        }

        public override void Down()
        {
            Console.WriteLine("DB SCHEMA: Reverting 'IndexAgentProfileLookups'.");
            Sql(Down_Sql, suppressTransaction: true);
        }
    }
}
