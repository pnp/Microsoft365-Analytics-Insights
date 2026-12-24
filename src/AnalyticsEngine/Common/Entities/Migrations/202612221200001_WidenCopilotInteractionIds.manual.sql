/*
202612221200001_WidenCopilotInteractionIds
Run as dbo or a member of db_owner, outside a transaction, after 202612190940001_CheckpointCopilotTurnRepair.manual.sql.
The conversation_content column and product foreign key changes run as dbo for those statements only. If the account cannot use that
context, have a DBA run the script as dbo. Do not remove the schema DENY or disable the upgrade write guards.

Changes dbo.copilot_interactions.id from int to bigint, with every column, table type and procedure that holds the same
ID, so that a very large tenant cannot run out of IDs at 2,147,483,647 interactions. A capacity change: no row is
added, removed or renumbered, and every key, index, foreign key, permission and compression setting is kept.

PLAN A MAINTENANCE WINDOW. Stop the web-jobs and the portal first, and start the matching new versions afterwards: the
versions before this one cannot read 64-bit IDs. For most of the run the interaction tables cannot be written to, and for part of it they
cannot be read.
Time: run 202612221200001_WidenCopilotInteractionIds.sizing.sql first. It changes nothing, and works out the time, the
transaction log and the free space for this database. The speed at which the tier may write its log sets the pace, so a
higher tier for the length of the upgrade shortens it: with 1 million synthetic interactions (900 MB of tables and
indexes) it took 15 minutes on S2 and 2.5 minutes on P2, and wrote 1.8 GB of log. It needs free space of about 1.2 times
the largest of the tables, or up to 1.9 times if that is conversation_content.interaction_bodies. An empty or small
database takes seconds.
If it stops part way, close the SQL session to release its lock, fix the cause and run it again in a new session:
it carries on from where it stopped. Until it finishes, writes to the interaction
tables fail with a message that names this upgrade. Safe to re-run after it has finished.
*/
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
IF @@TRANCOUNT > 0 OR OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
    RAISERROR(N'WidenCopilotInteractionIds: NOT stamped - run outside a transaction on an upgraded analytics database.', 16, 1);
    SET NOEXEC ON;
END;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612190940001_CheckpointCopilotTurnRepair'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    RAISERROR(N'WidenCopilotInteractionIds: NOT stamped - apply 202612190940001_CheckpointCopilotTurnRepair first.', 16, 1);
    SET NOEXEC ON;
END;
GO

-- Step 1 of 17: record what has to be created again.
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @target sysname = N'bigint', @problem nvarchar(1500), @message nvarchar(2048), @sql nvarchar(max), @resumed bit;
IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
 THROW 51100, N'WidenCopilotInteractionIds: NOT applied - changing the Copilot interaction tables and the conversation_content types and procedures needs CONTROL on the database. Run the upgrade as dbo or as a member of db_owner. Nothing has been changed.', 1;

-- One run at a time: a lost connection can leave its last statement running, and a retry must not work beside it.
DECLARE @lock int = 0;
IF APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock'
BEGIN
 EXEC @lock = sys.sp_getapplock @Resource = N'WidenCopilotInteractionIds', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 0;
 IF @lock < 0
 BEGIN
  RAISERROR(N'WidenCopilotInteractionIds: another run of this upgrade is still working on this database. Waiting up to an hour for it to finish.', 0, 1) WITH NOWAIT;
  EXEC @lock = sys.sp_getapplock @Resource = N'WidenCopilotInteractionIds', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 3600000;
 END;
END;
IF @lock < 0
 THROW 51234, N'WidenCopilotInteractionIds: NOT applied - another run of this upgrade is still working on this database. Wait until it has finished, then run the upgrade again: it does whatever is left. This run has changed nothing.', 1;

-- CATALOG_DEFAULT: on Azure SQL the names in the catalog can have another collation than the database.
DECLARE @columns TABLE (table_name nvarchar(300) COLLATE CATALOG_DEFAULT NOT NULL, column_name sysname COLLATE CATALOG_DEFAULT NOT NULL,
 object_id int NULL, column_id int NULL, type_name sysname COLLATE CATALOG_DEFAULT NULL, PRIMARY KEY (table_name, column_name));
INSERT @columns (table_name, column_name) VALUES
 (N'[dbo].[copilot_interactions]', N'id'),
 (N'[dbo].[copilot_interaction_keywords]', N'id'),
 (N'[dbo].[copilot_interaction_keywords]', N'interaction_id'),
 (N'[dbo].[copilot_prompt_classifications]', N'interaction_id'),
 (N'[conversation_content].[interaction_bodies]', N'interaction_id'),
 (N'[conversation_content].[response_summaries]', N'interaction_id'),
 (N'[conversation_content].[read_audit]', N'cursor_in_interaction_id'),
 (N'[conversation_content].[read_audit]', N'cursor_out_interaction_id');
UPDATE c SET object_id = s.object_id, column_id = s.column_id, type_name = TYPE_NAME(s.user_type_id)
FROM @columns c JOIN sys.columns s ON s.object_id = OBJECT_ID(c.table_name, N'U') AND s.name = c.column_name;

IF NOT EXISTS (SELECT 1 FROM @columns WHERE ISNULL(type_name, N'') <> @target)
   AND OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL
BEGIN
 RAISERROR(N'WidenCopilotInteractionIds: every interaction ID column is already %s.', 0, 1, @target) WITH NOWAIT;
 RETURN;
END;

-- Refuse, before changing anything, whatever the steps below could not put back exactly as it was.
SELECT TOP (1) @problem = table_name + N'.' + QUOTENAME(column_name) + N' is ' + ISNULL(type_name, N'missing') + N', not int or bigint.'
FROM @columns WHERE type_name IS NULL OR type_name NOT IN (N'int', N'bigint') ORDER BY table_name;
-- Row rewrites need SELECT and UPDATE; restoring trusted foreign keys needs SELECT even after all columns
-- have changed. The public DENY applies to contained db_owner members too.
IF @problem IS NULL AND USER_NAME() <> N'dbo'
BEGIN
 BEGIN TRY
  EXEC (N'SET NOCOUNT ON;') AS USER = 'dbo';
 END TRY
 BEGIN CATCH
  SET @problem = N'the upgrade account cannot run the conversation_content column and foreign key changes as dbo. Have a DBA run this migration as dbo in the maintenance window. Keep the schema DENY and any upgrade write guards in place.';
 END CATCH;
END;
IF @problem IS NULL
 SELECT TOP (1) @problem = N'the foreign key ' + QUOTENAME(fk.name) + N' on ' + QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + N'.'
   + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + N' is not part of this product and depends on a column or key that this upgrade changes. Drop it, change its column to ' + @target + N' after the upgrade if it holds one of these IDs, then create it again.'
 FROM sys.foreign_key_columns fc JOIN sys.foreign_keys fk ON fk.object_id = fc.constraint_object_id
 LEFT JOIN @columns p ON p.object_id = fc.parent_object_id AND p.column_id = fc.parent_column_id
 LEFT JOIN @columns r ON r.object_id = fc.referenced_object_id AND r.column_id = fc.referenced_column_id
 WHERE (p.object_id IS NULL AND r.object_id IS NOT NULL) OR (p.object_id IS NOT NULL AND r.object_id IS NULL)
  OR (r.object_id IS NULL AND fc.referenced_object_id IN (SELECT object_id FROM @columns WHERE column_name IN (N'id', N'interaction_id')))
 ORDER BY fk.name;
IF @problem IS NULL
 SELECT TOP (1) @problem = QUOTENAME(OBJECT_SCHEMA_NAME(d.referencing_id)) + N'.' + QUOTENAME(OBJECT_NAME(d.referencing_id))
   + N' is bound to ' + c.table_name + N'.' + QUOTENAME(c.column_name) + N' (a check constraint, computed column, or an object created WITH SCHEMABINDING). Drop it, then create it again after the upgrade.'
 FROM sys.sql_expression_dependencies d JOIN @columns c ON c.object_id = d.referenced_id AND c.column_id = d.referenced_minor_id
 WHERE d.is_schema_bound_reference = 1 AND d.referencing_class = 1 ORDER BY d.referencing_id;
IF @problem IS NULL
 SELECT TOP (1) @problem = N'the default ' + QUOTENAME(dc.name) + N' on ' + c.table_name + N' is not part of this product. Drop it.'
 FROM sys.default_constraints dc JOIN @columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id;
IF @problem IS NULL
 SELECT TOP (1) @problem = c.table_name + N'.' + QUOTENAME(c.column_name) + N' is masked or encrypted. Turn that off for the upgrade, then turn it on again.'
 FROM @columns c JOIN sys.columns s ON s.object_id = c.object_id AND s.column_id = c.column_id WHERE s.is_masked = 1 OR s.encryption_type IS NOT NULL;
IF @problem IS NULL
 SELECT TOP (1) @problem = N'the ' + CASE WHEN i.is_disabled = 1 THEN N'disabled ' ELSE N'' END + LOWER(i.type_desc) + N' index ' + QUOTENAME(i.name) + N' on ' + c.table_name
   + N' could not be put back as it is. Drop it, then create it again after the upgrade.'
 FROM sys.indexes i JOIN @columns c ON c.object_id = i.object_id WHERE i.type NOT IN (0, 1, 2) OR (i.is_disabled = 1 AND (i.is_unique = 1 OR i.type = 1)) ORDER BY i.name;
IF @problem IS NULL
 SELECT TOP (1) @problem = c.table_name + N' is partitioned, temporal, memory-optimised, replicated, full-text indexed, or tracked by change tracking or change data capture. Turn that off for the upgrade, then turn it on again.'
 FROM @columns c JOIN sys.tables t ON t.object_id = c.object_id
 WHERE t.temporal_type <> 0 OR t.is_memory_optimized = 1 OR t.is_tracked_by_cdc = 1 OR t.is_replicated = 1 OR t.is_merge_published = 1
  OR EXISTS (SELECT 1 FROM sys.change_tracking_tables x WHERE x.object_id = t.object_id)
  OR EXISTS (SELECT 1 FROM sys.fulltext_indexes x WHERE x.object_id = t.object_id)
  OR EXISTS (SELECT 1 FROM sys.indexes x JOIN sys.data_spaces ds ON ds.data_space_id = x.data_space_id WHERE x.object_id = t.object_id AND ds.type <> 'FG')
 ORDER BY c.table_name;
IF @problem IS NULL
 SELECT TOP (1) @problem = QUOTENAME(OBJECT_SCHEMA_NAME(d.referencing_id)) + N'.' + QUOTENAME(OBJECT_NAME(d.referencing_id))
   + N' is not part of this product and uses the table type conversation_content.' + TYPE_NAME(d.referenced_id) + N', which the upgrade replaces. Drop it, then create it again after the upgrade.'
 FROM sys.sql_expression_dependencies d
 WHERE d.referenced_class = 6
  AND d.referenced_id IN (TYPE_ID(N'conversation_content.interaction_body_list'), TYPE_ID(N'conversation_content.response_summary_list'), TYPE_ID(N'conversation_content.interaction_id_list'))
  AND d.referencing_id NOT IN (ISNULL(OBJECT_ID(N'conversation_content.capture_interaction_bodies'), 0), ISNULL(OBJECT_ID(N'conversation_content.capture_response_summaries'), 0),
                               ISNULL(OBJECT_ID(N'conversation_content.find_uncaptured'), 0))
 ORDER BY d.referencing_id;

-- What the upgrade needs, from the size of the tables and measurements on Azure SQL. Only catalog views: on the smallest
-- tiers the views with the same figures need a server administrator, and an estimate must not stop the upgrade.
DECLARE @rows bigint, @size_mb bigint, @kept_mb bigint, @log_mb bigint, @need_mb bigint, @least_mb bigint, @free_mb bigint, @too_full bit, @log_rate float, @minutes_from int, @minutes_to int, @estimate nvarchar(1200);
SELECT @rows = SUM(p.rows) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'dbo.copilot_interactions', N'U') AND p.index_id IN (0, 1);
-- Texts too long for a row (type 2) are on pages of their own, which are neither copied nor logged. Sorting rows that nearly
-- fill a page, which only the message texts have, takes more room than sorting short ones.
SELECT @size_mb = CEILING(SUM(s.data_mb + s.index_mb)), @kept_mb = CEILING(SUM(s.kept_mb)), @log_mb = CEILING(SUM(2.6 * s.data_mb + 1.3 * s.index_mb)),
 @need_mb = CEILING(MAX(s.data_mb * CASE s.name WHEN N'conversation_content.interaction_bodies' THEN 1.9 ELSE 1.2 END)), @least_mb = 0.6 * MAX(s.data_mb)
FROM (SELECT t.name, SUM(CASE WHEN p.index_id IN (0, 1) AND a.type <> 2 THEN a.used_pages ELSE 0 END) / 128.0 AS data_mb,
        SUM(CASE WHEN p.index_id > 1 THEN a.used_pages ELSE 0 END) / 128.0 AS index_mb, SUM(CASE WHEN p.index_id IN (0, 1) AND a.type = 2 THEN a.used_pages ELSE 0 END) / 128.0 AS kept_mb
      FROM (VALUES (N'dbo.copilot_interactions'), (N'dbo.copilot_interaction_keywords'), (N'dbo.copilot_prompt_classifications'),
       (N'conversation_content.interaction_bodies'), (N'conversation_content.response_summaries'), (N'conversation_content.read_audit')) t (name)
      JOIN sys.partitions p ON p.object_id = OBJECT_ID(t.name, N'U')
      JOIN sys.allocation_units a ON a.container_id = CASE a.type WHEN 2 THEN p.partition_id ELSE p.hobt_id END
      GROUP BY t.name) s;
-- NULL when nothing but the disk limits the data files. The first number is the limit of an Azure SQL database.
SELECT @free_mb = CASE WHEN CAST(DATABASEPROPERTYEX(DB_NAME(), N'MaxSizeInBytes') AS bigint) > 0 THEN CAST(DATABASEPROPERTYEX(DB_NAME(), N'MaxSizeInBytes') AS bigint) / 1048576
  WHEN CAST(SERVERPROPERTY(N'EngineEdition') AS int) = 5 OR MAX(CASE WHEN f.max_size = -1 AND f.growth > 0 THEN 1 ELSE 0 END) = 1 THEN NULL
  ELSE SUM(CAST(CASE WHEN f.max_size IN (-1, 0) OR f.growth = 0 THEN f.size ELSE f.max_size END AS bigint)) / 128 END
 - SUM(CAST(FILEPROPERTY(f.name, N'SpaceUsed') AS bigint)) / 128
FROM sys.database_files f WHERE f.type = 0;
-- The estimate leaves room to spare. With less than @least_mb the largest table cannot be copied, so the upgrade does not start.
SET @too_full = CASE WHEN @free_mb < @least_mb THEN 1 ELSE 0 END;
-- How fast the tier can write its log decides how long this takes, up to about 25 MB a second. Only Azure SQL has the view.
IF CAST(SERVERPROPERTY(N'EngineEdition') AS int) = 5
BEGIN TRY
 EXEC sys.sp_executesql N'SELECT @log_rate = MAX(g.primary_max_log_rate) / 1048576.0 FROM sys.dm_user_db_resource_governance g WHERE g.database_id = DB_ID();', N'@log_rate float OUTPUT', @log_rate OUTPUT;
END TRY
BEGIN CATCH
 SET @log_rate = NULL;
END CATCH;
IF @log_rate > 0
 SELECT @minutes_from = CEILING(0.8 * m.minutes), @minutes_to = CEILING(1.5 * m.minutes) + 1 FROM (SELECT @log_mb / CASE WHEN @log_rate > 25 THEN 25 ELSE @log_rate END / 60 AS minutes) m;
SET @estimate = CASE WHEN @rows IS NULL THEN N'This account can see no table dbo.copilot_interactions. A database from before the Copilot interaction tables has nothing to change yet, so there the upgrade takes seconds.'
 ELSE CONCAT(N'dbo.copilot_interactions has ', @rows, N' rows, and the tables to change use ', @size_mb, N' MB', CASE WHEN @kept_mb > 0 THEN CONCAT(N', not counting ', @kept_mb, N' MB of long texts that stay where they are') ELSE N'' END, N'. The upgrade writes about ', @log_mb, N' MB of transaction log and needs about ', @need_mb,
 N' MB of free space while it runs. ', CASE WHEN @minutes_to > 0 THEN CONCAT(N'This tier can write ', CAST(@log_rate AS decimal(9, 1)), N' MB of log a second, so allow ', @minutes_from, N' to ', @minutes_to, N' minutes.')
  ELSE N'How long that takes depends on the server: time it on a copy of the database.' END,
 CASE WHEN @free_mb < @need_mb THEN CONCAT(N' Warning: the database has room for only ', @free_mb, N' MB more before it reaches its maximum size. Raise that size first if you can.') ELSE N'' END) END;

SET @resumed = CASE WHEN OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL THEN 0 ELSE 1 END;
IF @problem IS NULL AND @resumed = 0 AND @too_full = 1
 SET @problem = CONCAT(N'the database has room for only ', @free_mb, N' MB more before it reaches its maximum size, and rebuilding the tables needs about ', @need_mb,
  N' MB. Raise its maximum size for the upgrade. On Azure SQL that can need a higher tier: Basic cannot go above 2 GB.');
IF @problem IS NOT NULL
BEGIN
 SET @message = N'WidenCopilotInteractionIds: NOT applied - ' + @problem + N' Then run the upgrade again. This run has changed nothing.';
 -- Whoever fixes it must not have to wait for this session to end.
IF APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') <> N'NoLock'
 EXEC sys.sp_releaseapplock @Resource = N'WidenCopilotInteractionIds', @LockOwner = N'Session';
 THROW 51230, @message, 1;
END;

-- Record how to put back everything that has to be dropped. One transaction, so if the table exists the record is
-- complete. A second run adds only what is new: what is already recorded may be half rebuilt by now.
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL
 CREATE TABLE dbo.copilot_interaction_id_upgrade (
  seq int IDENTITY(1,1) NOT NULL PRIMARY KEY,
  kind varchar(10) NOT NULL,
  table_name nvarchar(300) COLLATE CATALOG_DEFAULT NOT NULL,
  object_name sysname COLLATE CATALOG_DEFAULT NOT NULL,
  is_clustered bit NOT NULL DEFAULT (0),
  is_disabled bit NOT NULL DEFAULT (0),
  compression nvarchar(60) COLLATE CATALOG_DEFAULT NULL,
  pages bigint NULL,
  create_sql nvarchar(max) COLLATE CATALOG_DEFAULT NULL,
  UNIQUE (table_name, kind, object_name));

INSERT dbo.copilot_interaction_id_upgrade (kind, table_name, object_name, compression, pages)
SELECT 'TABLE', c.table_name, OBJECT_NAME(c.object_id), MAX(p.data_compression_desc),
 (SELECT SUM(a.used_pages) FROM sys.partitions q JOIN sys.allocation_units a ON a.container_id = q.hobt_id AND a.type <> 2 WHERE q.object_id = c.object_id AND q.index_id IN (0, 1))
FROM @columns c JOIN sys.partitions p ON p.object_id = c.object_id AND p.index_id IN (0, 1)
WHERE NOT EXISTS (SELECT 1 FROM dbo.copilot_interaction_id_upgrade w WHERE w.kind = 'TABLE' AND w.table_name = c.table_name)
GROUP BY c.table_name, c.object_id;

INSERT dbo.copilot_interaction_id_upgrade (kind, table_name, object_name, create_sql)
SELECT 'COLUMN', c.table_name, c.column_name, CASE WHEN s.is_nullable = 1 THEN N' NULL' ELSE N' NOT NULL' END
FROM @columns c JOIN sys.columns s ON s.object_id = c.object_id AND s.column_id = c.column_id
WHERE NOT EXISTS (SELECT 1 FROM dbo.copilot_interaction_id_upgrade w WHERE w.kind = 'COLUMN' AND w.table_name = c.table_name AND w.object_name = c.column_name);

INSERT dbo.copilot_interaction_id_upgrade (kind, table_name, object_name, is_clustered, is_disabled, compression, pages, create_sql)
SELECT k.kind, t.table_name, i.name, CASE WHEN i.type = 1 THEN 1 ELSE 0 END, i.is_disabled, p.data_compression_desc,
 (SELECT SUM(a.used_pages) FROM sys.partitions q JOIN sys.allocation_units a ON a.container_id = q.hobt_id AND a.type <> 2 WHERE q.object_id = i.object_id AND q.index_id = i.index_id),
 CASE WHEN k.kind = 'CONSTRAINT'
  THEN N'ALTER TABLE ' + t.table_name + N' ADD CONSTRAINT ' + QUOTENAME(i.name) + CASE WHEN i.is_primary_key = 1 THEN N' PRIMARY KEY ' ELSE N' UNIQUE ' END + i.type_desc
  ELSE N'CREATE ' + CASE WHEN i.is_unique = 1 THEN N'UNIQUE ' ELSE N'' END + i.type_desc + N' INDEX ' + QUOTENAME(i.name) + N' ON ' + t.table_name END
 + N' (' + STUFF((SELECT N', ' + QUOTENAME(COL_NAME(ic.object_id, ic.column_id)) + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N'' END
                  FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
                  ORDER BY ic.key_ordinal FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'') + N')'
 + ISNULL(N' INCLUDE (' + STUFF((SELECT N', ' + QUOTENAME(COL_NAME(ic.object_id, ic.column_id))
                  FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
                  ORDER BY ic.index_column_id FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'') + N')', N'')
 + ISNULL(N' WHERE ' + i.filter_definition, N'')
 + N' WITH (PAD_INDEX = ' + CASE WHEN i.is_padded = 1 THEN N'ON' ELSE N'OFF' END
 + CASE WHEN i.fill_factor > 0 THEN N', FILLFACTOR = ' + CAST(i.fill_factor AS nvarchar(3)) ELSE N'' END
 + N', IGNORE_DUP_KEY = ' + CASE WHEN i.ignore_dup_key = 1 THEN N'ON' ELSE N'OFF' END
 + N', STATISTICS_NORECOMPUTE = ' + CASE WHEN st.no_recompute = 1 THEN N'ON' ELSE N'OFF' END
 + N', ALLOW_ROW_LOCKS = ' + CASE WHEN i.allow_row_locks = 1 THEN N'ON' ELSE N'OFF' END
 + N', ALLOW_PAGE_LOCKS = ' + CASE WHEN i.allow_page_locks = 1 THEN N'ON' ELSE N'OFF' END
 + N', DATA_COMPRESSION = ' + ISNULL(p.data_compression_desc, N'NONE') + N'/*more*/) ON ' + QUOTENAME(ds.name)
FROM (SELECT DISTINCT table_name, object_id FROM @columns) t
JOIN sys.indexes i ON i.object_id = t.object_id AND i.type IN (1, 2) AND i.is_hypothetical = 0
CROSS APPLY (SELECT CASE WHEN i.is_primary_key = 1 OR i.is_unique_constraint = 1 THEN 'CONSTRAINT' ELSE 'INDEX' END AS kind) k
JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
LEFT JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id
LEFT JOIN sys.stats st ON st.object_id = i.object_id AND st.stats_id = i.index_id
WHERE EXISTS (SELECT 1 FROM sys.index_columns ic JOIN @columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              JOIN sys.indexes x ON x.object_id = ic.object_id AND x.index_id = ic.index_id
              WHERE ic.object_id = i.object_id AND (ic.index_id = i.index_id OR x.type = 1)
              UNION ALL SELECT 1 FROM sys.sql_expression_dependencies d JOIN @columns c ON c.object_id = d.referenced_id AND c.column_id = d.referenced_minor_id
              WHERE d.referencing_class = 7 AND d.referencing_id = i.object_id AND d.referencing_minor_id = i.index_id)
 AND NOT EXISTS (SELECT 1 FROM dbo.copilot_interaction_id_upgrade w WHERE w.kind = k.kind AND w.table_name = t.table_name AND w.object_name = i.name)
ORDER BY t.table_name, i.index_id;
-- The option is new in SQL Server 2019, so older versions must not see the column name.
IF COLUMNPROPERTY(OBJECT_ID(N'sys.indexes'), N'optimize_for_sequential_key', 'ColumnId') IS NOT NULL
 EXEC sys.sp_executesql N'UPDATE w SET create_sql = REPLACE(w.create_sql, N''/*more*/'', N'', OPTIMIZE_FOR_SEQUENTIAL_KEY = ON'')
FROM dbo.copilot_interaction_id_upgrade w JOIN sys.indexes i ON i.object_id = OBJECT_ID(w.table_name) AND i.name = w.object_name
WHERE w.kind IN (''CONSTRAINT'', ''INDEX'') AND i.optimize_for_sequential_key = 1 AND w.create_sql NOT LIKE N''%OPTIMIZE_FOR_SEQUENTIAL_KEY%'';';

INSERT dbo.copilot_interaction_id_upgrade (kind, table_name, object_name, create_sql)
SELECT 'STATISTICS', t.table_name, st.name, N'CREATE STATISTICS ' + QUOTENAME(st.name) + N' ON ' + t.table_name + N' ('
 + STUFF((SELECT N', ' + QUOTENAME(COL_NAME(sc.object_id, sc.column_id)) FROM sys.stats_columns sc WHERE sc.object_id = st.object_id AND sc.stats_id = st.stats_id
          ORDER BY sc.stats_column_id FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'') + N')'
 + ISNULL(N' WHERE ' + st.filter_definition, N'') + CASE WHEN st.no_recompute = 1 THEN N' WITH NORECOMPUTE' ELSE N'' END
FROM (SELECT DISTINCT table_name, object_id FROM @columns) t JOIN sys.stats st ON st.object_id = t.object_id AND st.user_created = 1
WHERE EXISTS (SELECT 1 FROM sys.stats_columns sc JOIN @columns c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
              WHERE sc.object_id = st.object_id AND sc.stats_id = st.stats_id
              UNION ALL SELECT 1 FROM sys.sql_expression_dependencies d JOIN @columns c ON c.object_id = d.referenced_id AND c.column_id = d.referenced_minor_id
              WHERE d.referencing_class = 9 AND d.referencing_id = st.object_id AND d.referencing_minor_id = st.stats_id)
 AND NOT EXISTS (SELECT 1 FROM dbo.copilot_interaction_id_upgrade w WHERE w.kind = 'STATISTICS' AND w.table_name = t.table_name AND w.object_name = st.name);

INSERT dbo.copilot_interaction_id_upgrade (kind, table_name, object_name, is_disabled, create_sql)
SELECT 'FOREIGNKEY', p.table_name, fk.name, fk.is_disabled,
 N'ALTER TABLE ' + p.table_name + CASE WHEN fk.is_not_trusted = 1 THEN N' WITH NOCHECK' ELSE N' WITH CHECK' END + N' ADD CONSTRAINT ' + QUOTENAME(fk.name)
 + N' FOREIGN KEY (' + QUOTENAME(p.column_name) + N') REFERENCES ' + r.table_name + N' (' + QUOTENAME(r.column_name) + N') ON DELETE '
 + REPLACE(fk.delete_referential_action_desc COLLATE DATABASE_DEFAULT, N'_', N' ') + N' ON UPDATE ' + REPLACE(fk.update_referential_action_desc COLLATE DATABASE_DEFAULT, N'_', N' ')
 + CASE WHEN fk.is_not_for_replication = 1 THEN N' NOT FOR REPLICATION' ELSE N'' END
 + CASE WHEN fk.is_disabled = 1 THEN N'; ALTER TABLE ' + p.table_name + N' NOCHECK CONSTRAINT ' + QUOTENAME(fk.name) ELSE N'' END
FROM sys.foreign_keys fk JOIN sys.foreign_key_columns fc ON fc.constraint_object_id = fk.object_id
JOIN @columns p ON p.object_id = fc.parent_object_id AND p.column_id = fc.parent_column_id
JOIN @columns r ON r.object_id = fc.referenced_object_id AND r.column_id = fc.referenced_column_id
WHERE NOT EXISTS (SELECT 1 FROM dbo.copilot_interaction_id_upgrade w WHERE w.kind = 'FOREIGNKEY' AND w.table_name = p.table_name AND w.object_name = fk.name);
COMMIT;

SET @message = N'WidenCopilotInteractionIds: changing the interaction IDs to ' + @target + N'. ' + CASE WHEN @resumed = 1 THEN N'Carrying on from where the last run stopped.' ELSE @estimate END
 + N' Until this has finished the interaction tables cannot be written to, and for part of the time cannot be read. If it is interrupted, run it again: it carries on from where it stopped.';
RAISERROR(N'%s', 0, 1, @message) WITH NOWAIT;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 2 of 17: compress the rows of the narrow tables.
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @target sysname = N'bigint', @table nvarchar(300), @sql nvarchar(max), @error nvarchar(1500), @message nvarchar(2048),
 @total bigint, @done bigint, @first bigint, @started datetime2(0) = SYSUTCDATETIME();
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL OR @target <> N'bigint'
 RETURN;
-- The pages of a table are written twice, here and with its clustered key, and those of its other indexes once.
SELECT @total = SUM(pages) FROM dbo.copilot_interaction_id_upgrade;
-- Changing int to bigint in a table with ROW compression is metadata-only. A table that cannot be compressed has its rows
-- rewritten by the change of type instead. Any other error, such as a full database, stops the upgrade here, where
-- nothing has been dropped yet.
DECLARE compress CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR
 SELECT w.table_name FROM dbo.copilot_interaction_id_upgrade w
 WHERE w.kind = 'TABLE'
  AND EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(w.table_name) AND p.index_id IN (0, 1) AND p.data_compression = 0)
  AND EXISTS (SELECT 1 FROM dbo.copilot_interaction_id_upgrade c JOIN sys.columns s ON s.object_id = OBJECT_ID(c.table_name) AND s.name = c.object_name
              WHERE c.kind = 'COLUMN' AND c.table_name = w.table_name AND TYPE_NAME(s.user_type_id) <> @target)
 ORDER BY w.seq;
OPEN compress;
WHILE 1 = 1
BEGIN
 FETCH NEXT FROM compress INTO @table;
 IF @@FETCH_STATUS <> 0 BREAK;
 SELECT @done = ISNULL(SUM(w.pages), 0) FROM dbo.copilot_interaction_id_upgrade w
 WHERE w.kind = 'TABLE' AND NOT EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(w.table_name) AND p.index_id IN (0, 1) AND p.data_compression = 0);
 SELECT @first = ISNULL(@first, @done),
  @message = CONCAT(N'WidenCopilotInteractionIds: compressing the rows of ', @table, N'.', CASE WHEN @done < @total THEN CONCAT(N' The upgrade is about ', 100 * @done / @total, N'% done',
    CASE WHEN @done > @first AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) >= 60
     THEN CONCAT(N', with about ', 1 + DATEDIFF(SECOND, @started, SYSUTCDATETIME()) * (@total - @done) / (@done - @first) / 60, N' minutes left') END, N'.') END);
 RAISERROR(N'%s', 0, 1, @message) WITH NOWAIT;
 BEGIN TRY
  SET @sql = N'ALTER TABLE ' + @table + N' REBUILD WITH (DATA_COMPRESSION = ROW);';
  EXEC sys.sp_executesql @sql;
 END TRY
 BEGIN CATCH
  -- The rows are too wide (511, 1701, 1730, 1975), a column is sparse (10622, 11418) or the edition has no compression (7738).
  IF ERROR_NUMBER() NOT IN (511, 1701, 1730, 1975, 7738, 10622, 11418) THROW;
  SET @error = ERROR_MESSAGE();
  RAISERROR(N'WidenCopilotInteractionIds: could not compress the rows (%s), so the next step will take longer.', 0, 1, @error) WITH NOWAIT;
 END CATCH;
END;
CLOSE compress;
DEALLOCATE compress;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 3 of 17: stop writes until the last step.
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @table nvarchar(300), @name sysname, @sql nvarchar(max);
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL
 RETURN;
-- From here until the last step, unique keys and foreign keys may be missing. Fail every write that could then add a
-- duplicate or leave rows behind; deleting old content is still safe. The last step drops these triggers.
DECLARE guard CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR
 SELECT table_name, object_name FROM dbo.copilot_interaction_id_upgrade WHERE kind = 'TABLE' AND object_name <> N'read_audit' ORDER BY seq;
OPEN guard;
WHILE 1 = 1
BEGIN
 FETCH NEXT FROM guard INTO @table, @name;
 IF @@FETCH_STATUS <> 0 BREAK;
 -- Said first, because this and the drops below wait for as long as another session is using the table.
 RAISERROR(N'WidenCopilotInteractionIds: stopping writes to %s.', 0, 1, @table) WITH NOWAIT;
 SET @sql = N'CREATE OR ALTER TRIGGER ' + PARSENAME(@table, 2) + N'.' + QUOTENAME(N'TR_' + @name + N'_id_upgrade') + N' ON ' + @table
  + N' AFTER INSERT, UPDATE' + CASE WHEN @name = N'copilot_interactions' THEN N', DELETE' ELSE N'' END + N' AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)
  THROW 51232, N''The upgrade to 64-bit Copilot interaction IDs (WidenCopilotInteractionIds) is running or was interrupted, so the Copilot interaction tables cannot be changed. If it is not running, run the database upgrade again to finish it.'', 1;
END;';
 EXEC sys.sp_executesql @sql;
END;
CLOSE guard;
DEALLOCATE guard;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 4 of 17: change the columns.
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @target sysname = N'bigint', @kind varchar(10), @table nvarchar(300), @name sysname, @nullability nvarchar(10), @sql nvarchar(max), @message nvarchar(2048);
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL
 RETURN;
-- Build the ALTER statements only from the fixed migration list and live metadata, never checkpoint SQL.
-- CATALOG_DEFAULT: on Azure SQL the names in the catalog can have another collation than the database.
DECLARE @columns TABLE (table_name nvarchar(300) COLLATE CATALOG_DEFAULT NOT NULL, column_name sysname COLLATE CATALOG_DEFAULT NOT NULL,
 object_id int NULL, column_id int NULL, type_name sysname COLLATE CATALOG_DEFAULT NULL, PRIMARY KEY (table_name, column_name));
INSERT @columns (table_name, column_name) VALUES
 (N'[dbo].[copilot_interactions]', N'id'),
 (N'[dbo].[copilot_interaction_keywords]', N'id'),
 (N'[dbo].[copilot_interaction_keywords]', N'interaction_id'),
 (N'[dbo].[copilot_prompt_classifications]', N'interaction_id'),
 (N'[conversation_content].[interaction_bodies]', N'interaction_id'),
 (N'[conversation_content].[response_summaries]', N'interaction_id'),
 (N'[conversation_content].[read_audit]', N'cursor_in_interaction_id'),
 (N'[conversation_content].[read_audit]', N'cursor_out_interaction_id');
UPDATE c SET object_id = s.object_id, column_id = s.column_id, type_name = TYPE_NAME(s.user_type_id)
FROM @columns c JOIN sys.columns s ON s.object_id = OBJECT_ID(c.table_name, N'U') AND s.name = c.column_name;
DELETE FROM @columns WHERE type_name = @target;

-- Only what is recorded is dropped, and only on a table that is not finished: a second run must not drop what the first rebuilt.
DECLARE drops CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR
 SELECT w.kind, w.table_name, w.object_name
 FROM dbo.copilot_interaction_id_upgrade w
 WHERE (w.kind = 'FOREIGNKEY' AND EXISTS (SELECT 1 FROM sys.foreign_keys fk WHERE fk.parent_object_id = OBJECT_ID(w.table_name) AND fk.name = w.object_name
          AND EXISTS (SELECT 1 FROM @columns t WHERE t.object_id IN (fk.parent_object_id, fk.referenced_object_id))))
  OR (w.table_name IN (SELECT table_name FROM @columns)
      AND ((w.kind = 'STATISTICS' AND EXISTS (SELECT 1 FROM sys.stats s WHERE s.object_id = OBJECT_ID(w.table_name) AND s.name = w.object_name))
        OR (w.kind IN ('CONSTRAINT', 'INDEX') AND EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID(w.table_name) AND i.name = w.object_name))))
 ORDER BY CASE w.kind WHEN 'FOREIGNKEY' THEN 0 ELSE 1 END, w.table_name, w.is_clustered, w.seq DESC;
OPEN drops;
WHILE 1 = 1
BEGIN
 FETCH NEXT FROM drops INTO @kind, @table, @name;
 IF @@FETCH_STATUS <> 0 BREAK;
 SET @sql = CASE @kind WHEN 'STATISTICS' THEN N'DROP STATISTICS ' + @table + N'.' + QUOTENAME(@name)
                       WHEN 'INDEX' THEN N'DROP INDEX ' + QUOTENAME(@name) + N' ON ' + @table
                       ELSE N'ALTER TABLE ' + @table + N' DROP CONSTRAINT ' + QUOTENAME(@name) END;
 SET @message = N'WidenCopilotInteractionIds: dropping ' + QUOTENAME(@name) + N' on ' + @table + N', to create it again later.';
 RAISERROR(N'%s', 0, 1, @message) WITH NOWAIT;
 EXEC sys.sp_executesql @sql;
END;
CLOSE drops;
DEALLOCATE drops;

DECLARE alters CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR
 SELECT c.table_name, c.column_name, CASE WHEN s.is_nullable = 1 THEN N' NULL' ELSE N' NOT NULL' END
 FROM @columns c JOIN sys.columns s ON s.object_id = c.object_id AND s.column_id = c.column_id
 ORDER BY c.table_name, c.column_name;
OPEN alters;
WHILE 1 = 1
BEGIN
 FETCH NEXT FROM alters INTO @table, @name, @nullability;
 IF @@FETCH_STATUS <> 0 BREAK;
 SET @message = N'WidenCopilotInteractionIds: changing ' + @table + N'.' + QUOTENAME(@name) + N' to ' + @target + N'.';
 RAISERROR(N'%s', 0, 1, @message) WITH NOWAIT;
 SET @sql = N'ALTER TABLE ' + @table + N' ALTER COLUMN ' + QUOTENAME(@name) + N' ' + @target + @nullability;
 IF PARSENAME(@table, 2) = N'conversation_content' AND USER_NAME() <> N'dbo'
  EXEC (@sql) AS USER = 'dbo';
 ELSE
  EXEC sys.sp_executesql @sql;
 SET @message = N'WidenCopilotInteractionIds: changed ' + @table + N'.' + QUOTENAME(@name) + N' to ' + @target + N'.';
 RAISERROR(N'%s', 0, 1, @message) WITH NOWAIT;
END;
CLOSE alters;
DEALLOCATE alters;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 5 of 17: create the keys and indexes again.
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @kind varchar(10), @table nvarchar(300), @name sysname, @compression nvarchar(60), @disabled bit, @create nvarchar(max), @sql nvarchar(max),
 @step int, @message nvarchar(2048), @total bigint, @done bigint, @first bigint, @started datetime2(0) = SYSUTCDATETIME();
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL
 RETURN;
SELECT @total = SUM(pages) FROM dbo.copilot_interaction_id_upgrade;
-- Clustered keys first, then the original compression of the tables that kept theirs, then the other indexes.
DECLARE rebuilds CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR
 SELECT o.step, w.kind, w.table_name, w.object_name, w.compression, w.is_disabled, w.create_sql
 FROM dbo.copilot_interaction_id_upgrade w
 CROSS APPLY (SELECT CASE WHEN w.is_clustered = 1 THEN 1 WHEN w.kind = 'TABLE' THEN 2 WHEN w.kind = 'STATISTICS' THEN 4 ELSE 3 END AS step) o
 WHERE w.kind IN ('TABLE', 'CONSTRAINT', 'INDEX', 'STATISTICS')
 ORDER BY o.step, w.seq;
OPEN rebuilds;
WHILE 1 = 1
BEGIN
 FETCH NEXT FROM rebuilds INTO @step, @kind, @table, @name, @compression, @disabled, @create;
 IF @@FETCH_STATUS <> 0 BREAK;
 SET @sql = NULL;
 IF @kind = 'TABLE' AND EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(@table) AND p.index_id IN (0, 1) AND p.data_compression_desc <> @compression)
  SELECT @sql = N'ALTER TABLE ' + @table + N' REBUILD WITH (DATA_COMPRESSION = ' + @compression + N')', @message = N'restoring the ' + @compression + N' compression of ' + @table;
 IF @kind IN ('CONSTRAINT', 'INDEX') AND NOT EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID(@table) AND i.name = @name)
  SELECT @sql = @create, @message = N'creating ' + QUOTENAME(@name) + N' on ' + @table;
 IF @kind = 'STATISTICS' AND NOT EXISTS (SELECT 1 FROM sys.stats s WHERE s.object_id = OBJECT_ID(@table) AND s.name = @name)
  SELECT @sql = @create, @message = N'creating the statistics ' + QUOTENAME(@name) + N' on ' + @table;
 IF @sql IS NOT NULL
 BEGIN
  SELECT @done = ISNULL(SUM(w.pages), 0) FROM dbo.copilot_interaction_id_upgrade w
  WHERE w.kind = 'TABLE' OR (w.kind IN ('CONSTRAINT', 'INDEX') AND EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID(w.table_name) AND i.name = w.object_name));
  SELECT @first = ISNULL(@first, @done),
   @message = CONCAT(N'WidenCopilotInteractionIds: ', @message, N'.', CASE WHEN @done < @total THEN CONCAT(N' The upgrade is about ', 100 * @done / @total, N'% done',
    CASE WHEN @done > @first AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) >= 60
     THEN CONCAT(N', with about ', 1 + DATEDIFF(SECOND, @started, SYSUTCDATETIME()) * (@total - @done) / (@done - @first) / 60, N' minutes left') END, N'.') END);
  RAISERROR(N'%s', 0, 1, @message) WITH NOWAIT;
  EXEC sys.sp_executesql @sql;
 END;
 IF @disabled = 1 AND EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID(@table) AND i.name = @name AND i.is_disabled = 0)
 BEGIN
  SET @sql = N'ALTER INDEX ' + QUOTENAME(@name) + N' ON ' + @table + N' DISABLE';
  EXEC sys.sp_executesql @sql;
 END;
END;
CLOSE rebuilds;
DEALLOCATE rebuilds;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 6 of 17: create the foreign keys again.
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @table nvarchar(300), @name sysname, @sql nvarchar(max), @message nvarchar(2048), @contentKey nvarchar(max);
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL
 RETURN;
DECLARE links CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR
 SELECT w.table_name, w.object_name, w.create_sql FROM dbo.copilot_interaction_id_upgrade w
 WHERE w.kind = 'FOREIGNKEY' AND NOT EXISTS (SELECT 1 FROM sys.foreign_keys fk WHERE fk.parent_object_id = OBJECT_ID(w.table_name) AND fk.name = w.object_name)
 ORDER BY w.seq;
OPEN links;
WHILE 1 = 1
BEGIN
 FETCH NEXT FROM links INTO @table, @name, @sql;
 IF @@FETCH_STATUS <> 0 BREAK;
 SET @message = N'WidenCopilotInteractionIds: creating the foreign key ' + QUOTENAME(@name) + N' on ' + @table + N'.';
 RAISERROR(N'%s', 0, 1, @message) WITH NOWAIT;
 -- Only the two product definitions may run as dbo, never SQL read from the checkpoint.
 SET @contentKey = N'ALTER TABLE ' + CASE @table
  WHEN N'[conversation_content].[interaction_bodies]' THEN N'[conversation_content].[interaction_bodies]'
  WHEN N'[conversation_content].[response_summaries]' THEN N'[conversation_content].[response_summaries]' END
  + N' WITH CHECK ADD CONSTRAINT ' + QUOTENAME(@name)
  + N' FOREIGN KEY ([interaction_id]) REFERENCES [dbo].[copilot_interactions] ([id]) ON DELETE CASCADE ON UPDATE NO ACTION';
 IF USER_NAME() <> N'dbo' AND @sql COLLATE Latin1_General_100_BIN2 = @contentKey
  EXEC (@contentKey) AS USER = 'dbo';
 ELSE
  EXEC sys.sp_executesql @sql;
END;
CLOSE links;
DEALLOCATE links;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 7 of 17: replace the table types.
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @target sysname = N'bigint', @name sysname, @rest nvarchar(400), @current sysname, @type_id int, @old_name sysname, @full_name nvarchar(300), @grants nvarchar(max), @sql nvarchar(max);
-- A table type cannot be altered or dropped while a procedure uses it. So rename it, create the new one with the same
-- permissions, and let the procedures below move to it. A later step drops the renamed ones.
DECLARE list_types CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR
 SELECT v.name, v.rest FROM (VALUES
  (N'interaction_body_list', N'graph_created_utc datetime2(7) NOT NULL, content_format tinyint NOT NULL, char_count int NOT NULL, body varbinary(max) NOT NULL'),
  (N'response_summary_list', N'graph_created_utc datetime2(7) NOT NULL, outcome tinyint NOT NULL, summary nvarchar(1000) NULL, model_deployment nvarchar(128) NOT NULL'),
  (N'interaction_id_list', N'graph_created_utc datetime2(7) NOT NULL')) v (name, rest);
OPEN list_types;
WHILE 1 = 1
BEGIN
 FETCH NEXT FROM list_types INTO @name, @rest;
 IF @@FETCH_STATUS <> 0 BREAK;
 SELECT @type_id = NULL, @current = NULL, @grants = NULL;
 SELECT @type_id = t.user_type_id, @current = TYPE_NAME(c.user_type_id)
 FROM sys.table_types t JOIN sys.columns c ON c.object_id = t.type_table_object_id AND c.name = N'interaction_id'
 WHERE t.schema_id = SCHEMA_ID(N'conversation_content') AND t.name = @name;
 IF @current = @target CONTINUE;
 BEGIN TRANSACTION;
 IF @type_id IS NOT NULL
 BEGIN
  SET @grants = (SELECT CASE p.state WHEN 'D' THEN N'DENY ' ELSE N'GRANT ' END + p.permission_name COLLATE DATABASE_DEFAULT + N' ON TYPE::conversation_content.' + QUOTENAME(@name)
                  + N' TO ' + QUOTENAME(USER_NAME(p.grantee_principal_id)) + CASE p.state WHEN 'W' THEN N' WITH GRANT OPTION; ' ELSE N'; ' END
                 FROM sys.database_permissions p WHERE p.class = 6 AND p.major_id = @type_id AND p.state IN ('D', 'G', 'W')
                 ORDER BY p.grantee_principal_id, p.permission_name FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)');
  SELECT @full_name = N'conversation_content.' + QUOTENAME(@name), @old_name = @name + N'_' + @current;
  EXEC sys.sp_rename @full_name, @old_name, N'USERDATATYPE';
 END;
 SET @sql = N'CREATE TYPE conversation_content.' + QUOTENAME(@name) + N' AS TABLE (interaction_id ' + @target + N' NOT NULL PRIMARY KEY, ' + @rest + N')';
 EXEC sys.sp_executesql @sql;
 IF @type_id IS NULL
  SET @grants = N'GRANT EXECUTE ON TYPE::conversation_content.' + QUOTENAME(@name) + N' TO conversation_content_service;';
 IF @grants IS NOT NULL
  EXEC sys.sp_executesql @grants;
 COMMIT;
END;
CLOSE list_types;
DEALLOCATE list_types;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 8 of 17: find_uncaptured.
GO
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
  interaction_id bigint NOT NULL PRIMARY KEY,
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
                CAST(NULL AS bigint) AS interaction_id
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
                CAST(NULL AS bigint) AS interaction_id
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
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 9 of 17: capture_interaction_bodies.
GO
CREATE OR ALTER PROCEDURE conversation_content.capture_interaction_bodies
 @bodies conversation_content.interaction_body_list READONLY,
 @captured int = NULL OUTPUT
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
 INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body, capture_version)
 SELECT b.interaction_id, i.created_utc, CASE t.name WHEN N'userPrompt' THEN 1 ELSE 2 END,
  b.content_format, b.char_count, b.body, @capture_version
 FROM @bodies b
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
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 10 of 17: capture_response_summaries.
GO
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
 DECLARE @since datetime2(7), @retention_days int, @capture_version bigint;
 BEGIN TRANSACTION;
 SELECT @since = summaries_since_utc, @retention_days = retention_days, @capture_version = ISNULL(capture_version, 0) + 1
 FROM conversation_content.capture_state WITH (UPDLOCK)
 WHERE singleton = 1 AND summaries_enabled = 1;
 IF @since IS NULL
 BEGIN
  ROLLBACK;
  THROW 51104, N'capture_response_summaries: response summaries are not switched on in conversation_content.capture_state, so nothing was stored.', 1;
 END;
 SET @summaries_since_utc = @since;
 DECLARE @from datetime2(7) = DATEADD(DAY, -@retention_days, SYSUTCDATETIME());
 IF @from < @since SET @from = @since;
 INSERT conversation_content.response_summaries (interaction_id, created_utc, outcome, summary, model_deployment, capture_version)
 SELECT s.interaction_id, i.created_utc, s.outcome, s.summary, s.model_deployment, @capture_version
 FROM @summaries s
 JOIN dbo.copilot_interactions i ON i.id = s.interaction_id
 JOIN dbo.copilot_interaction_types t ON t.id = i.interaction_type_id
 WHERE t.name = N'aiResponse'
  AND s.graph_created_utc >= @from
  AND NOT EXISTS (SELECT 1 FROM conversation_content.response_summaries x WHERE x.interaction_id = s.interaction_id);
 SET @captured = @@ROWCOUNT;
 -- Publish the batch's version in the same transaction as its rows. UPDLOCK serializes allocation.
 IF @captured > 0 UPDATE conversation_content.capture_state SET capture_version = @capture_version WHERE singleton = 1;
 COMMIT;
END;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 11 of 17: read_conversations.
GO
CREATE OR ALTER PROCEDURE conversation_content.read_conversations
 @reason_code tinyint = NULL,
 @from_utc datetime,
 @to_utc datetime,
 @case_reference nvarchar(200) = NULL,
 @user_id int = NULL,
 @kinds tinyint = 7,
 @max_rows int = 200,
 @after_created_utc datetime = NULL,
 @after_interaction_id bigint = NULL,
 @portal_user_upn nvarchar(256) = NULL,
 @portal_user_object_id uniqueidentifier = NULL,
 @audit_id bigint = NULL OUTPUT,
 @more_available bit = NULL OUTPUT,
 @retained_from_utc datetime2(7) = NULL OUTPUT,
 @resume_after_created_utc datetime = NULL OUTPUT,
 @resume_after_interaction_id bigint = NULL OUTPUT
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

 DECLARE @page TABLE (interaction_id bigint NOT NULL PRIMARY KEY, created_utc datetime NOT NULL);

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
  interaction_id bigint NOT NULL PRIMARY KEY,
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
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 12 of 17: list_threads.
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
     CASE WHEN b.interaction_id IS NULL THEN 0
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
    OUTER APPLY (SELECT CASE WHEN @render_candidates = 0 OR b.content_format NOT IN (2, 3)
       THEN CAST(DECOMPRESS(b.body) AS nvarchar(max)) COLLATE Latin1_General_100_CI_AI END AS txt) t
    LEFT JOIN conversation_content.response_summaries r ON r.interaction_id = held.interaction_id AND (r.capture_version IS NULL OR r.capture_version <= @capture_version)) m
   WHERE s.seq > @scanned AND s.session_id IS NOT NULL
   OPTION (RECOMPILE);
   -- At most @max_threads threads: stop before the first match of the next thread.
   SELECT @cut = f.first_seq
   FROM (SELECT g.first_seq, ROW_NUMBER() OVER (ORDER BY g.first_seq) AS n
         FROM (SELECT MIN(seq) AS first_seq FROM @scan WHERE matched = 1 GROUP BY session_id) g) f
   WHERE f.n = @max_threads + 1;
   IF @render_candidates = 1
   BEGIN
    -- Allow at most 128 structured originals for rendering, even in one thread. Only decompress those
    -- before the thread/row cut for the subsequent exact byte check.
    SET @cut_render = NULL;
    SELECT @cut_render = x.seq
    FROM (SELECT seq, ROW_NUMBER() OVER (ORDER BY seq) AS n
          FROM @scan WHERE matched = 1 AND body_format IN (2, 3)) x
    WHERE x.n = 129;
    IF @cut IS NULL OR @cut_render < @cut SET @cut = @cut_render;
    UPDATE s SET body_bytes = ISNULL(DATALENGTH(DECOMPRESS(b.body)), 0)
    FROM @scan s
    JOIN conversation_content.interaction_bodies b ON b.interaction_id = s.interaction_id
       AND (b.capture_version IS NULL OR b.capture_version <= @capture_version)
    WHERE s.seq > @scanned AND (@cut IS NULL OR s.seq < @cut)
      AND s.matched = 1 AND s.body_format IN (2, 3)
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
     CASE WHEN b.interaction_id IS NULL THEN 0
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
    OUTER APPLY (SELECT CASE WHEN @render_candidates = 0 OR b.content_format NOT IN (2, 3)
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
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 13 of 17: read_thread.
GO
CREATE OR ALTER PROCEDURE conversation_content.read_thread
 @reason_code tinyint = NULL,
 @session_id int,
 @case_reference nvarchar(200) = NULL,
 @search nvarchar(200) = NULL,
 @max_rows int = 200,
 @after_created_utc datetime = NULL,
 @after_interaction_id bigint = NULL,
 @portal_user_upn nvarchar(256) = NULL,
 @portal_user_object_id uniqueidentifier = NULL,
 @audit_id bigint = NULL OUTPUT,
 @more_available bit = NULL OUTPUT,
 @retained_from_utc datetime2(7) = NULL OUTPUT,
 @resume_after_created_utc datetime = NULL OUTPUT,
 @resume_after_interaction_id bigint = NULL OUTPUT,
 @thread_user_id int = NULL OUTPUT,
 @thread_started_utc datetime = NULL OUTPUT,
 @earlier_not_kept bit = NULL OUTPUT,
 @app_class nvarchar(100) = NULL OUTPUT
AS
BEGIN
 -- App context contract v1.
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


 DECLARE @page TABLE (n int NOT NULL PRIMARY KEY, interaction_id bigint NOT NULL UNIQUE, created_utc datetime NOT NULL,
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
  interaction_id bigint NOT NULL PRIMARY KEY,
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

 SELECT r.interaction_id, r.created_utc, r.request_id, r.interaction_kind, r.turn, r.body_format, r.body_char_count, r.body_text,
  r.summary_outcome, r.summary_text, a.name AS message_app_class
 FROM @result r
 LEFT JOIN dbo.copilot_interactions i ON i.id = r.interaction_id
 LEFT JOIN dbo.copilot_interaction_app_classes a ON a.id = i.app_class_id
 ORDER BY r.created_utc, r.interaction_id;
END;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 14 of 17: validate_install.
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
  (N'capture_state', N'retention_days', N'int', 4, 0, NULL, NULL), (N'capture_state', N'capture_version', N'bigint', 8, 1, NULL, NULL), (N'interaction_bodies', N'capture_version', N'bigint', 8, 1, NULL, NULL), (N'response_summaries', N'capture_version', N'bigint', 8, 1, NULL, NULL),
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
  DECLARE @message nvarchar(2048) = LEFT(N'WidenCopilotInteractionIds: NOT finished - the conversation_content store failed validation, so the upgrade is not recorded as applied.'
   + @problems + N' Run this upgrade again as dbo or a member of db_owner: it repairs its own procedures and types. If a grant is missing, run the 202612141500001_AddConversationThreads manual script again. If a table, key or procedure of the conversation content store itself is missing, run the 202612041500001_AddCopilotConversationContent manual script again. After either, run every later conversation script again in order, this one last: an older script puts older procedures back.', 2048);
  THROW 51190, @message, 1;
 END;
END;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 15 of 17: drop the old table types.
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @sql nvarchar(max) = N'';
SELECT @sql += N'DROP TYPE conversation_content.' + QUOTENAME(t.name) + N'; '
FROM sys.table_types t
WHERE t.schema_id = SCHEMA_ID(N'conversation_content')
 AND t.name IN (N'interaction_body_list_int', N'response_summary_list_int', N'interaction_id_list_int',
                N'interaction_body_list_bigint', N'response_summary_list_bigint', N'interaction_id_list_bigint');
EXEC sys.sp_executesql @sql;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 16 of 17: check the result and allow writes.
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @target sysname = N'bigint', @problem nvarchar(1500), @message nvarchar(2048), @sql nvarchar(max) = N'';
SELECT TOP (1) @problem = v.table_name + N'.' + v.column_name + N' is not ' + @target
FROM (VALUES (N'dbo.copilot_interactions', N'id'), (N'dbo.copilot_interaction_keywords', N'id'), (N'dbo.copilot_interaction_keywords', N'interaction_id'),
 (N'dbo.copilot_prompt_classifications', N'interaction_id'), (N'conversation_content.interaction_bodies', N'interaction_id'),
 (N'conversation_content.response_summaries', N'interaction_id'), (N'conversation_content.read_audit', N'cursor_in_interaction_id'),
 (N'conversation_content.read_audit', N'cursor_out_interaction_id')) v (table_name, column_name)
WHERE NOT EXISTS (SELECT 1 FROM sys.columns s WHERE s.object_id = OBJECT_ID(v.table_name, N'U') AND s.name = v.column_name AND TYPE_NAME(s.user_type_id) = @target);
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NOT NULL
BEGIN
 IF @problem IS NULL
  SELECT TOP (1) @problem = QUOTENAME(w.object_name) + N' on ' + w.table_name + N' has not been created again'
  FROM dbo.copilot_interaction_id_upgrade w
  WHERE (w.kind IN ('CONSTRAINT', 'INDEX') AND NOT EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID(w.table_name) AND i.name = w.object_name))
   OR (w.kind = 'FOREIGNKEY' AND NOT EXISTS (SELECT 1 FROM sys.foreign_keys fk WHERE fk.parent_object_id = OBJECT_ID(w.table_name) AND fk.name = w.object_name))
   OR (w.kind = 'STATISTICS' AND NOT EXISTS (SELECT 1 FROM sys.stats s WHERE s.object_id = OBJECT_ID(w.table_name) AND s.name = w.object_name));
END;
IF @problem IS NOT NULL
BEGIN
 SET @message = N'WidenCopilotInteractionIds: NOT finished - ' + @problem + N'. Run the upgrade again: it carries on from where it stopped.';
 THROW 51231, @message, 1;
END;
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NOT NULL
BEGIN
SELECT @sql += N'DROP TRIGGER ' + QUOTENAME(OBJECT_SCHEMA_NAME(t.object_id)) + N'.' + QUOTENAME(t.name) + N'; '
FROM sys.triggers t JOIN dbo.copilot_interaction_id_upgrade w ON w.kind = 'TABLE' AND OBJECT_ID(w.table_name) = t.parent_id AND t.name = N'TR_' + w.object_name + N'_id_upgrade';
BEGIN TRANSACTION;
EXEC sys.sp_executesql @sql;
DROP TABLE dbo.copilot_interaction_id_upgrade;
COMMIT;
RAISERROR(N'WidenCopilotInteractionIds: finished. Every interaction ID is now %s.', 0, 1, @target) WITH NOWAIT;
END;
GO
-- A step that failed must stop the ones after it. If the client has hidden that error, the missing lock still shows it.
IF @@ERROR <> 0 OR APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') = N'NoLock' SET NOEXEC ON;
GO

-- Step 17 of 17: check the conversation content objects.
-- EF's last batch releases one reference. Keep a second one until this script has stamped history.
DECLARE @hold int;
EXEC @hold = sys.sp_getapplock @Resource = N'WidenCopilotInteractionIds', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 0;
IF @hold < 0
BEGIN
    RAISERROR(N'WidenCopilotInteractionIds: NOT stamped - could not retain the upgrade lock.', 16, 1);
    SET NOEXEC ON;
END;
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
EXEC conversation_content.validate_install;
IF APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') <> N'NoLock'
 EXEC sys.sp_releaseapplock @Resource = N'WidenCopilotInteractionIds', @LockOwner = N'Session';
GO
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
GO

IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NOT NULL
   OR EXISTS (SELECT 1 FROM (VALUES (N'dbo.copilot_interactions', N'id'), (N'dbo.copilot_interaction_keywords', N'id'), (N'dbo.copilot_interaction_keywords', N'interaction_id'),
                (N'dbo.copilot_prompt_classifications', N'interaction_id'), (N'conversation_content.interaction_bodies', N'interaction_id'),
                (N'conversation_content.response_summaries', N'interaction_id'), (N'conversation_content.read_audit', N'cursor_in_interaction_id'),
                (N'conversation_content.read_audit', N'cursor_out_interaction_id')) v (table_name, column_name)
              WHERE NOT EXISTS (SELECT 1 FROM sys.columns s WHERE s.object_id = OBJECT_ID(v.table_name, N'U')
                                AND s.name = v.column_name AND s.user_type_id = TYPE_ID(N'bigint')))
BEGIN
    RAISERROR(N'WidenCopilotInteractionIds: NOT stamped - the change has not finished. Fix the error above, then run this script again: it carries on from where it stopped.', 16, 1);
    SET NOEXEC ON;
END;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612221200001_WidenCopilotInteractionIds'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    -- The model changes, so this is the gzipped EDMX from this migration's Target, not the predecessor's Model.
    DECLARE @model varbinary(max) = 0x;
    SET @model = @model + 0x1F8B08000000000002FFECBDDB72DC489228F8BE66FB0F323DEDB6CD11ABAABB6A7BCAAAF61845522A768B4D1EA5549A7E82818960124D24900D2049B1D6CE979D87FDA4FD85F508DC0281B847E09254DA584F5109770FBF85C7DDFDFFFB5FFFEF2FFFFDEB3679F588F222CED25F5F7FFFE6BBD7AF50BACEA238DDFCFA7A5FDEFDB7BFBEFEEFFFF7FFFEBFFD72116DBFBEFABD81FB338603CCB4F8F5F57D59EE7E3E3929D6F7681B166FB6F13ACF8AECAE7CB3CEB62761949DFCF0DD77FF79F2FDF7270848BC065AAF5EFDF2719F96F116917FC03FCFB2748D76E53E4CAEB2082545FD3B7C5911AAAFFE116E51B10BD7E8D7D767D9769BA56F2E804019A3E2F5ABD3240E818D154AEE5EBF0AD3342BC31298FCF9738156659EA59BD50E7E08934FCF3B0470776152A09AF99F3B705D39BEFB01CB71D22136A4D6FBA2CCB68604BFFF73AD981316DD4ABDAF5BC581EA88869EB1D4447DBFBE3EDDA0B43CCB8AF272BBCBF2F243B679FD8A6DF6E7B324C728033D777FB464A83F5B8AFFF18AC1FB8FD669C0B7F0FF01C43E29F739FA3545FB320F93FF7875B3BF4DE2F5DFD1F3A7EC01A5BFA6FB24A1250159E05BEF07F8E926CF76282F9F3FA2BB5ABECBF3D7AF4EFA78272C628B46E154F25EA6E59F7F78FDEA1FD078789BA0D65128DDACCA2C47EF518AF2B044D14D589628073B5F4688A87AD03ADB165112FEBB6913FC13FAD9EB5757E1D70F28DD94F7D003BF839EF52EFE8AA2E6979A8FCF690CDD1290CA7C8FF49A42D1E772DDB4750E3C7F8A71DB0311E5B4BEC469943DBDCBB3ED90940EE6A7CC14EF63F6547C4461A4328D9ACA2A7C448E642EF23CCBE50633B7D82F275DEF94F7D9DDEE2609CBBB2CDF423CCB4FD765FC0810B67DF7130AB7D06D85448FDD57E5CD45D3E0DB2C4B50981AFBD355B8762691DDC60972A5F205DDBA92B8DE9749963D387392E5912B8D8BAF6B94B812B9C99E507E93C569E9AC9914FD232B9D6D44FAAB272B79F25F6C2C4FA488CD3CD1EA4CE789606D414FD488217D7156D9D34320C1B6F44086D8D1039DCE861E88D5F6F34089D8CE0747B5DDFC446F6C3A2F942AEB79214519D00BBDC6865E885566F4C3571D51DD4750124DDDC95491D49D0E15453DCC0EEA08EA4EA98A9EEE74F06C573D6594D3C08B18E735D587B0289B69379F2083FF8FF031DE90692C47A4D7AF3EA2847C2CEEE35DB5152299E407150E5ED17DCC12E922838006AB6C9FAF318F991EFCA730DFA0D272C55331A7BFB6C1F0C7658BDCE76F60D5BA8E7761A2D87C803F3D6C3E5C8571327A23B8077DDE455825A6DB0BA77F801F9C4697D1E84C9EAED719EC745EA4D8B6C3258E2A161765989C4163123E7FF4B15B049D6717A6CFF81F97EC6E891C73053E8AAEC1BFB247F03053ECAB300D371091CDB0B0439F61B5E6CF8698D77777F11A7DC8D6A46319370BBC5AE29EA35D98975BE8B086887FCB6E3FC565A254AC7078A04CCB1D2548BCEE0175C302FB6D300E0C0078815FC65DA7173173340CC35BF789CF1AF5DD94B346F162BE3A0886ABE6039FA7F6AB29471FC075D3023C307BD8EF0A215F351876960A7430DA8BA15A9E688E05A08D70BAECD77D5DACCF16805167FD3B5F9BCD475365F623819829168EE1ADFF99CF220363CA291361C5AC0E00195E99EF7C665920536E7B4152CC2B03C670DAFBCAE7B30F62CE653B82C878A480061CB6DF44FC75004EB3E15E68D69F145368C7B9B1B8AD11CEE28CD639F4D866B6E2E9308FF65DAE7DBB398299751BBCA36D976BDBC1BCC8D4C80302476B2B76EE1C4FF229851B93524DCB0DE6E32D866A4A5EFFC29D6188A16D2643E3AC26F4F876DF31A4689AF4410AEDD8F3245B3C7FFFDC3537DA4ED9DCD19C5DE89985F23EF6D19B9669E7C10A59DFC80CEAD1C2CBEDC9CCDE825947EE211FADBC4C2BD71B2BD7F947B431B431837AB4F0522D8CAD72BA8FE2F2E2D1707784C59DD5C691858DDBA5C9FB7D1C995F9580035018ADB63BE73B0AD73BEC39360765C6477AC450C068E87F9E293E0268C4E32E7E582F0A28F06EF123861A2C7E24A0DE566C8336D8C51A1740CDAAFB128DD0A154687075BD87790CD8D601DBA6FFE83F5320572ACE89B1AE501946A42FDB3C2EC25E071789DEF028CE697DC2888D0BB48826415DD8F7E9319177E98BA3B580C6A12E7DC9418797BE14F04EF18110C70FC9CEE1EED0B3F3B3B41EB563CC505C6AF172A371B5CE76B2F0F3172FEFDA56FBDB629DC7BBFEB464B467741F51417A81B4A9BFFEE8B3A9F779B6DF495AFBE1C71F7DE811E58FB063A51832FCB405C1020EC3C1AF36193E4A9FA2357093691B9C44919FC20DC40E69333FF969E6F730D94B6F1D7EFF83976B8745FBCEEA1CADE36D08D7466F72F8AB7E8CFED7D7AF56EB1087A09F8CE3D1D93ECFE121FBB334467810E27FECC33AD2EA0AA278B95B5C14F0349EBED76A7BDB1D1EC0FE1616F7120DFCF4172D0D18B66BFFF8587BBEF03687775466F7C46B94E36C40DCD66DA5A2209D7125711626C93B98B681FEE1097891A5E687EBCC6B6701C5A323C82623584FA31FFAC13ED566FCE708D8FEC68F7EC417AA811A7FF385EF66418540EDC148E0865B313260B78B8540E1235A9397D74E5DAB2272EC4D928DD47C13A6F11FEE4FCFB0BAC9ED15473AEFF370772F3DD4F7B37C82FE9D97DDD0EFB8C2BC48237B5AD2FE5CDD1C11F4E9CABF830EAEDF9599CFDC1ECCC218DF566F1C48C52405C8E5B2FD2E63B30332BEAB8E0ADCE30B219B35407013C2DCBC6CC24F9F551ECCE061821090F72CC128269ADE22E244C4E38DA2059F2C768EE368E59ACAD1D092E78F009F4608F978764DC6121F6388338D2E54FA9B55369A5246CE0E901F359BEFDC003F00320DF0980864E80B13F2DA5BFC108D6AAC0F1EF4FA1F570431826C14906099BE54EB0F4EBE4732995DB8439E6B98EB6BC64FD0EBD33C864079B068B4E563FA5F1BC0EF7AB661D0A22F77A8BA9DB9F949D61364683631AB8D38D3C52A33E9D80867DDE93B7B38F5F386CCB16B2F771AFB0EA1E8365C3FB86E8DD6648EA696EC8702156CDE91772A3FA1AFE5E88DF8988C4FB9A55ABB277F1F95FEC8DF3CED41F8BB6947931EDCB2633FCA3973BF5D77760FAE8E924FE1AD5B5ED81E9D633C901D91DF2E228D586D308F5DB122C8F779DA3B821692F27B1EC0D0F7B950A63D13D0CFD15D9CC6E21BBCBD76187811D33D3005EB7D58A70E8CBB5FAB50FDEE5BF55A0AF9D867A738F430ECA493247CC74EE02F0C907B93F8CD5B21EB5A04401E0B5890E1168E00CE74D3064E47D7A5F0EC8174143CCE36603C96854003A6C590A66C634A428EDBE609509F51FADB204E0D007CCC2E1A13B9CF2F1A4AC768251DD9CB82BC5633CBC787485D95B484EBB87937BFC840693A377873145DC14E04DCCAB068FB60673436714C303510C63B5D76C1079F60F757BAB95E9186566AE060D04307FC8B8145115982611AE43E84E9664FDED5EA08D540EB49258296882544713B3B66D5E61E273B5AC748296E0B78F9627316C78F138D33B892ABB9E24551D750D67588F1838320CC6984138380F74578D03668AD85960951036930DF403ACD8F5A9E2CFA7B8D7BECDF0BDD661F0C1A5EA27A43EC6876597EEF4A4773C7754FD1D8D3AC461CD2941321D3D99AAE401DBC5492F60F0D11DA3FDCD282B974D963175D76641E6CC13804E601ADA3D1A54F43888E066D4E70EA68B937E0659FC26A83C171DF91B7AF27DFA134DD2ED5E4BA0397B1DDFEA1E6BBFDC3DB89ECB00DF658960FA1C1ACFB012DA1D9D073BC613EA0758C56CB1DA2E833474B8B77248E8616B7F52ECE21DD475CAC33A8658EDC2F79C3C369103E47C53DD19BEB536C5CADA8A6675EAFE8859D5CAA46D2C2FD408C7760C73D31D37E81F5048E2966ACFACCE58BFAC4658BFEEEB401DD11731C5C2A22C7602379D08935E43C0DF517ACFC1EFE13E954AE5E03717D9DFC873BAFEA01185FF9919D956BF6400953EE07E5980273CFC8A923F6681DFBA3B492F9E77CFC92832F691CD6DF02377C4C70767C35206D6B8DDFB0CC9A6005B4FC80A28B04E17B22C559121605FE62376D80AEF7290F71FAFB3742C24777903C914D12DA02E2D45EDF8DDAC97BA6332E59A4F6866335A32587786C2A3FDDFFD8D7657BE0796298179BD3898C2934C1C570C3FEB7B8745DE138A42217EF1150C192773E499C30A0A1A85349F6E3F02C720061BA48B98133C3DF63F424E3AE8319F0D67C1271D67E375E3C098BD9D69407B56CE9DF45ECD855B22573753127E4F3800FF855C405FEE4B470035F37897E007E0C73E2B6EEE332C097900B2F55080AC88690464500E7303B2A5B9CDE95668C11E4E8DF7B602688DD0A2B105A4916464438C3ABD5371F2B26CEF74D067CAB6ADEE14694F81B7C32A8BF765DA7FD71D073BA2FA69D772DCA138049AE994C00CD6FDCF6D736AFF9D792B2BD84E8B0622FF5339F0F499D5E192B11C22994859C349FFB8C54BF72F9A83F99B29134559077B212D1B8010E649FB9010097CF219429CB5921E4312B58A6B282CB45663E36931E5C0A07424C9506E9B3D17DE1B2437D3665AB9024A7C0A48B610A0AEA672E3785249D848C95BD6064C634F7FD61B9FE89DBFC3E37BF91F0846E854D936FFDA6E1276ED3F877C782DB7500312E2A759C134876BDEA183BE7C6D7791D90F50D5B611CED2A6EAB1EB3E634AB4D39C7631D47B569DBD17D4EE3D6859FD2CDEAB928D1D6C4C60CEAD1D4E2B6602E356B0F86B993F19E738B7434ACB8AD7A263B8F59F1B5498B54AB14DAD1B4E2B6C2B89DE5C7D1846513F7B272F14D1ABB3DA7483CFD8D5B1ABE07E03487273B88061E971F13A7C8AE560269F9F50ADD0A58863B6E4D9539B3CB93B26DE78622FEC2DF837817278886C2F8A41A12BB2D2D051CDCF493433BDDFB1392B63AD013523BF610B3833D435F7F17A324F2424455BBCB53AAC27053EDA2D33BEA0A2DED22BAAA9587C34022AF6137AE71743A32011D0C552A785FA7619E22913EFBCEC7683469A28BEA528363146A291D23D032AF8F7CC1BBB3FA4606F0A325C56DE1BDF3DBB090565FF492316E8CB521E7F8362E11B54071BD9B8EC971A3257855507DEC0263F3DB2006B61F9CC2DD8A34A7EFF818FEE8F9D259D4DB291C1FDB618CDAC1B2A3ADC2DC69D925C4C09B2D8FB7D2BB7883934320B3232E8CF686C23E7AB2ACB02D56D3DFA628A18867D1A7BB5D127B784644D1FA1297F7D77777051A94DC697E5594804DE1F64F92A0E8ED73F50C7B643534590B67BB549FEDE2242BCF93DDC523B9846353C07E1FC525A44179C3103BF634799ACC4BB77B5DA0E69B0C74F56C78B316F03EEE8DEFE302D6E9BA5FBD5E0BAF290F8FFF65894A2A4746A6E94461C8891F71B192F016995E5FBE2CDEC265A1078B4AD6E24259E2B4154CB7094E07292BF810C36BA57C30E3ABC0C4ABB4586D40C5AC56104A566B30F3742009EE7EB83769F1DB8317334D812939A761CDD9EF3A8726FF34824C800E4E43020AD85604712952416B839AA412386D11ACAA94E268A8C7FA3E91B3BC4F3458DD5B5CB563E39916BB432431EB2CAC528C0182D392B41D5DDC26202D99E3D463995B6EED9CC5D9CE1599A39DC5;
    SET @model = @model + 0x6DB19343FEE34C0F6B188543FD65D427805558AA06740F6B174C684EA722C1D5C6B35A44871505ACA17FCB8AF12B799DE2071CA6EF016BFB40DA91B8BC28E0290B5ED783A1137732936C787CBACF511849BBE35F7EF4D11DE1711929C6BA89A552F969AB522774A0BA878CDD2049C768E639ED6BCECFE5DAFE12C6A9F0051315398253F625D3E0A368624541984E0E490CABB76F54FC51A002265B0839A71D98E3AB0542B3D69B87004E281DA705AAE07B3E7ABCBB2CCE88356BD332FB280B4E2A50FBD17A0D5BB328EAAFB87D382887F0D15FAD7D618ADD71D664D6895055BE70CC8ABAE8A56BB5FFE3B870C5448E3696ECFAF7CE260E69D1EAEF88668520BF22D1D5B8B369AC6BA8988EBCB76373B650F70DCE9942FFCB605ECA7C76BB1B33D83375E9EE2CB563BF97651AEE9DD3CD34ED5B9560BBEC6DE66731D2523B1A5EDC16A867FE78FFC38F3F7A68E4227D8CF32CDD9A6F6F9134E02B84D2D3D27E8F826A5EB613D07A65D04318EC0770E144BB027C60A7587C933DA11CF6247B5CBAF44A0EC163C734F4E643EAA076C19FEC6A3597F83D0E033DBADFEC19432FDA1B6691D2DBE8E4685BBEEF294790073C2196E9262E997298094550B4A4C161D9400C0CEE655797D9DEF071C42F257D8CE607B5A77A198DE20B97C7B2A41AB72AA543FA8FDFCDE00EF87D83E10B786D9FA8691F1D43FEBCC47F350263A7B8C41B529E9CA0A27534BAE492104E9614A17C9C8A494C63EA3B02DF4FB1949864A8BBACB237DD24FB4DEC69CAD32379746A8953130DC9D7AC5EF67B26D9541AE5668DF105BB2C2DD1D7D2DBC92745EFE8C98B8E646469C84EA7BCF80097F2D11B467D34D6CDFEA77FC7554F300FE61598D57BB70F71515EC2280D3D1012A71BABF9BF7671788E4AB42E398FCFFCBD35E3763DF1C33319B86863498A63BA3BC66AD55CB621054D295944337907D823BD70E3B72E7FEEA6C43113D5C743381BCBD2B8DA323628A622B678633DF593372C78F7A746B293D3E94560BB9F602B6C4BC050DE1ACF4EE40679AC7790F2D6058F22D54876C25A3D9734798BC86F5EE361A21EA299D47E9F2CF69AF2B86945133C4E86479D0C131D5F7ACBF1D47A81AA3F5470410B2FF0FE3E98DCD719D8516719751B3A938B21A89618AAA9846527F5BE25C7A17BECB2A376D9BEB27DF6DDBE7328FB000D1EB0D8A2DE204152F40B19E6B89DBDD794569F17619888384A04A8371DFD75FD9AE0B1CF8FDAE76B2D83CC1E52796B3565B1D78431C338A55FA7FA7BE12BAE2A4A6FCB2BBA720D1BF470F87D98032AEDBC3CF831A352D39E4638E2806A89324A00EA5203271EB7D069AA7386A2A6AB9B86230F21028B7EF1B5C40B3CE31D5B8C6BB1ABED21777A3FA1A7EB14A6A7036517A29D266050F93D498C21ED501234D310D158CA5C38D9BE1917D84C24CB7D32FD80D76B5123EA89E0F5C572D9CD5D89921D0B5B5B31C964A580FA42AC44B992ADAA3C8B5A91EC51B270FAAC3B27B55FDD10A24CD736C8FACCC19F7374892D461675FE6E7F135DD486B5394B92515633CD58C0A01E17358BCE49D08B185708958409DF53CA9AF0373AABBC4E1358D1D53AF03751EB91D51E6A6AF880C1968F3B5C24AD41888F39C51CA769CB609AC3413112D2DB628F318E4577EC5138C66049FF86746A80F7F9D39973FEF8410F1F2D29D202EEF3816540E3E41A0E3C853D4BC2A2B072D49ADC1B31D9A3F71E8A23C0A617241C298864D6577CC50EC1923F3AC6A1388679E9790D773856A73F2C27B8DCEEB21C2F113CFB414BF7E80AB2144D29242FCDF14C8797BED4F4FAF73E7D17A731AE47AB930D95937CB5B84C57EB6C87DC76BE09A5D51AD484221F941EE2DDCE0BA577216C7F3812A25CBCF808397FFD515B858FAECC9D659B145F8243E7D91A2C00BEE948F022CFB35C1EAC268D56D0799FB23CF21CAB6AAA071DA97EFACBA8918A8EEC91AA59392910EB0B68DBDF960BC59B6C1F6268F0A08739D885902388F6201458A69B2CB5B60C056BB17484AA810D046A307C9C9DF76CE0B55B1FFBB3B8ADF779B8BBE7766A871C50A627E470839B77A26F31B4BBD2F888E0014F3145262C4AE71617919ADD17F3FB4BBD35BAE9B3B76C1D9AD794230B415346EB7D3F0FB3E1B759F40C7BBEF959B6EF5294DB79072685E39D0752A76519AEEFB7E42E9233B10F71FAE081CC150E197823C799527DBFCA032578D7B183B10E7D00F3A7EBE7ABC2F46D2814FF80FF47E6C0AD2B6510DBD54A0DD3CD1EAA76DA27326B375EB586ECA083970DD62D98C630DDC19ACE36867B857A320CF1A4B2B0E03A320D704C656BB6BBF4246AA0A57254403ADCD790A63C33A3852EF30334A9140CB48E382C8AF193DFBA93E90AD4C14B2569C0744468618D7927A3A136E735B49C6F02A4C5750569FEACAF28F49747410B2EE5BA86D261BB0135BEAE45CA34EB315DC14A39C6203AEC1238CF8B1BFCF143963DEC779E97391DE1E356EBA1ECBA3751C1AB2354448F4E70284ED04659AF5E50533DBA8172E341FEE648F735CF14BB153EC6C76608560F9334A4C668D903F73C68629A5FC0C6F936CC1F3C77941EED6377197783ED4358F4746F7E3E8929C009A705E619DE4858EFF1B9D8C576573E5FE73E0E02F1B1E467D05F62298BEA68EDC7EFFCBE26340815BD9EA1113086F01A618383E423785C4134220B450FB7A56B5AC7D8306EA28E4ACBAA94D51EF6DE57F11F8839625195B9841F20641856B8FC1B84975BD8C97E704EF6A679C5BA56A1E25635074AD44F79A03E7A675590A02AD07C16EEC23571319BAEBA215BE84559BC91903EF65C496748C35D719F953ECE5AF008BB877E82EF0717D777A6C321B10E35209FA33594EE8677773739FC45CCF5FAFBBFBE7EB5C2EBDB5F5FFFA4C78E6F7ABB6E3B75DCC27DA749022BF9D21FFFA78F10904272F6E187E04DF87C5AFC33DBBFCF7CAB1AAEC395FB62DE74C874243907CD8D11A108DD6378922D3A60FCC101C439384D5BE98A6A6D9204E255C5EFF1E522ED4C22D16F619EA2A2183BCABE839B06D0B154227951DEDB3881E1ADEAF9857EA83474F47F64A965438A9B1C90E6364ED725B9436B767104AFD9D15D8E2CEF249FE3437CCCF06F61712FB1129EC9FBDFAAABAEB0DBDC46711971B096C71A755ADAC791679A910714777DFB2F58034E10A1B9DB74C7A1317A21D11D582AC71E130F35DEBAEC7B72E3A368D3530C2C2FC1C8C5F0B1A14282D5478415E7F6928B22D40E1D3CE2C791437669112B69926A5B5553F5DC8A3F58E910D029DAE58DDB1B94C75934765B4E5184E53B7BF2F0C80B53F1F0B8EBB2F8BC4BAF6FEFF6456F73A8DD533EC4A75D24C2E060884B8790DCEDBEC31743FC18BEF47AE979F85CB8B96B757252C06626DC46365B36D6A8F8D401AEDD3F58E3A25BE392408FA89EFE3F1786858C260CA75838BCB46EFCDA26FE7F42E1B67025821F45B8D2B8F8BA46892B919BEC09E537599C3AEBE57A5F267099D2994C8AFE9195C8950CDCEBDCB9D268BA91173AE8D695CC55BCCEB322BB2BFFFCD38F75A07676A168E3AC69B2587425E27988262BFA73B730EC6523C3582FD6AB31DE982D5A8C0961456B3131829FA518AA1E9BF99DC374448F7317A7F590F10B344CD12329C5D1F10FBE175AC6731898A74DB276BD48B1EE22DE7182E96BCA7AC6E64CA89E35AEF6B7DBB82C5164744BE814DEA541CF15D1E03D3BD48E2DE7C9EEE33E415761B9BE77BBD346533A461289773EF6768DADAEB481AE6F3250D6B3E99BE9CA46E65856D54C2F8BB770D1E4C1629E62539C94F63F4E3152CEE7C130CE83317D5146FA03B1B1069714AC88D31644C16D0767CA71E5496A6E1B3801A7D5673997358C7122D8BDE03D648F780525E00EFF25E78D4038CDD32EB6B0F77E1A4539B2CC8A4908BCA1C91C03A964586C343DEE131BD3ECE9A6293029B463867C715B257E063E67727CD847BA8727DDA89703DA6DCAC42539A7135473138B7EDF223A4C6A32729121884748A46C3B5A730D2418B655B083D14789E03418553D2DA188BBF9EA90DE37EBA8FF2AA45BF07E927D431EB487240B17D419861E20E80952C041379043BBF5813CDBEF8AB33C7C4AE01EF95D6CB76D464E32DE0C681DA766F2C39F2A03DCF859F12FD375B28F90D91A53DB852E3729CE725AFBB8BEF7D078737A0A22BDC86672D7613A84CA5D9E5575D4039C2FAB28C3ED6EACABAE56D7938ED78E347A734C94146C9B97AF2377E8354EF29696C5E80D6D21531E944B196355C159BF80AB07361D6048EA3EA6FBA5D6561CBF33CB710A14E6B02F226D49BFB60D3E8D4D625CAB79B7834E139AE663E51238F65AC9713AAB2CC73DE73973DBC06D87F3BCB93B637BFC59CDE358524717923D96CCF2EA443BBA4CDF3E97A870CBCC5D1DA7E11A816C064F0B629EC87C4B772058DF1F5C7CE0020C566C7C28C7D2670D49F7AB9A6C3F3FDECFD4ECEEBFC7E80945D7F905ACBE916312FED573BA76A601D99571E4C15284097EB0E64E0D57A3F541EDDB0C1BF26B5332384910F17D5DEA3ADF90A2CA06734B82710C0DD27AF56FC362FC55D2C55748DE545F4691A4B431F1054347387A81E48426DF8CB458160625DCE43E4FF8C9CEC15C4107400522EAF761E0A13FBA059AEA2A379906799AB4F0291E7D529A8A3FF2B00CF888D60846232F94421F0CD56565EB82155E6835C9F15CC97D53731F7E8F1CCE7D2470C3102403760A49E49D0AAECE904171BC75891FE0B91CFA0EC81D2391E28D1028EBD2B9C85EAD6C7F697C2977E0F8F8C0CA0105DFB9B8046CE0E13258F3FB89152D4DDE3B7019EBCD2F1A9CB7A0EE3DF306F8BFCBF2ADCFEE39A079ECA3D69BD87EF282105D4246A27CF49670FE50B48DF75B3FABA5AEEBF818348E7E287D0A3341E29849BC9D9BE347EB50F25D9C17E50AA1F4B4B49FB951CD4B0788A007381C1AE8EFC241A107E465A2E6F1362997E4377B494F381B5376CC41D9C8D1FA677544AB5330D1F6CE1ED72704D7F654B0C25E617481553A4D6DF561200C8DA412A683D51486421865DADA6F4D3675E5436A8A31C6149652BBBF396C4BF4387958E64D8CC693C869DA0883D790EED113C67D4B6A395056C7A95FE2F2DE222F248E55E33C05771D2887FEA7182DA508C2F02CC71A65A8E134291B6F24E0265249471E6945C99E7F994AC6626BC9D747329192C1F4B032D8E3485AA27749F6E4752F9747F71861256B5450D4816EE8F24C2DDBD995C30BBA8302C9B4D7633AA62255385AD2E07F990842E0FDF666CF9DF8D87775FBEE71976DF45D36CA2FE5DB6D024075D7F4BD014791F6BE9811D1FE66B7E4B863A962A1B01F651FCE6D952032AC74A5A081A4767F6F2B06FD71B6DFA472AC1D829B4A35C2983BCE6685B481E3B83CEEAE85452C79913B165227D40D48367B18DAE8E385264EBBCAF824C0B1125218A9BCEC6BC8DB566D7098605B09EF7DCBE3EDE5391405B9CDC23CF2109D296AC7502CBB86592BE9A5AC937022EA028AB3A23956496DE3E26E4DF965408133DD970BC5EFA67C501FDD9162CF43776CA91DBBA391F71E527734F530DF537286E237BBD0B60D82752926C3ECB0C32164843B2C8C6965335B31A828827A9BBB5233185D412814851C5D;
    SET @model = @model + 0x9CD712A303374EB74ADC405F84065EC17F05A6C77C0D6BCAB9D600DC6F4936080B20F544F03B18373AF610232B52C761583F0E1EF69458AB3A809FCCFBCB9F7DD78145D6EB591051771FC039F5F315C9B6F409E55BA3E4C12DD6B13F2B33599544B9F3640FAE0C656EDAA359E56F48AB10611B327A8EC1091A950D821E58172F865F07A18203623AA729AAEBE872FE6A100E6FE48B98AFEAB363E44A4B92B31EDE50C7BBD830512693FC7E48ECD803A48FDF2B6DB93EC76EB55D27D537A627594CF4290BFC98B57A30C4A39D5B09CEF178358EF15E7E435357280A412A4DFB938E181DB09F6EECA3F71E3BADA4D3EE49A27BDFA571F9D1C14B9E0592CAF9AA4AFF2A5D157929B8C1BB40B981E2F4909E63B506CDCBEA5E719616D0CF6C839A8FBC17E273CE8E3179F8087A909CB841038803460FCA7C4BA88E36C578A1AEE1492BD435623A27F8E848B207A9FD2F12C5BA1F8092C354525ED6E396B880E8B7B32B6EBBE12C509C60CF590D3D741D358A6907BD836CA80182E486A978B120689545558BD6C7D0168F41B312B14A3F662A5D85A529180636938960988A033936B741297AEB2A6A8FC2528BD3026B8BD361988A93631920CFFF132E8A6E20500F4F2D1205AE2D148D632AD63E4F8CC421F06A31004C9B7D0CEB697459817D0B9C38F90B420FC9F30A0695C2BD94B09CFE71292099A183BE5C5F1735196DB115C87CDCAD26382FADB675E55C4FC46EC0D97072620FA47E8F8B98586AE38331DF09D26B7AA709D44DC50EE527EB7A9AA5CFDB6C5F7C88D3070F424377DE85E9B3276A2BB4869E8F89BDCBF2F77BA811E39BE815DADED645CEDDA8022D1CD72ED288EA67E69BCEB8D32BC6145E1C0D2A3CDED82204978C31621C4F638DBF54EE429AC7A1E598CCFD98CCDD70BF43D49986FB1F52484968F19FD21DC7812A8C63495CA2498FCA317E1C409FC056F3B7EB8AA971FBC5C039820AB4EB0F7C88413F1080992E3C851D78489FEDB87C080D46DD3BEAFB24BB0D13326C6362E7E8315EFBA8DA24A57BECC6D26E1C7DC15B2B92FCA002AC388DB2A7E2E63E4B91053A4CBEF75F2DF0CEEEC18FD1F5CA02F5D20AEB348DF22C8E6CE5BC0AD7F6CA35C7FC66E629D21E3F08796AE861DD61358ACF50E83F081EC39F464E762831048867F761599F5F7B28CD802DE097E219AC613CD68C70A7741AFD96AD6B72C529283D8D50E49B2E546209D3F80FE4B15C864F5EC76073B5BE47D13E8185794A02E5086C8B9A18458C8F78A30D6F3B8F29C8A0119FA2E033D7EC7C9F937003FB86591A15AE5BCC11F24B71B5CEE16E3C59607BA57B93154D102B5C8BDEEC92673FA43EC3989B7A62EB1B9E30E94E958C26491EA7479F5082B6A8CC9F1D5E3631348E1321D52320B87AB88D4B6A3FD8DAA11BABCDF39AA23ABEDB6E0DEF9A5368475F911EF0559A1DB9D8E38730DDECF195D273B33C3E580ACCA0C56DD01B1842D3B216D0B05D1F8309D4D17425C15484B3EEC1AB9DBF5DD5C692FC97775DAF0B3A40EAD91DE7FBF0CD1D0FC8384F326D7D25AF0C349FE11E9094EB3EA4F176B0E01E12DDC2E7FEDD23E69394B9CF823B465633911E61363B11F34DCE957B66213C5F891F90E92881718E43C431165AC442594FC56EC5EBA6CDEFDCDED07EF4DA412BAA9CDED97E9030E3DC2FFF19420FAFF75CFD5C1211503C76E2059E0D391EB95CEEC2C80ACDB2BDEB126AF91DCF6AC4F144D0F706E1450637883652600FC1E77D9EED773E630F4BF0187AE43B8FC3ED5BAB87CBA10F327858F341C7DB5D53CAA55E5814A124930413B633053D3436A4C8A00581458AE22BBC58C5140AFF1842965905AD3291BF1BCE5C7A47E37F7BE3C7B7376B54DD4216430902BBF3EDE3D3A2C8D631E1961221A89FBD90B0D3171D1E84BCAA3860013B16AB3085C5AE04BC828E1BEFA0AB0203BFBEFED3409D129AED3BF98E26CD1B43FABB376FBE1F50878E8EF06E641CC2B593B480D001D7B68751214EE1E17D98281861F034E309D67FDB02FBE51CEDF02D82B454E855A7690A0D3FB51B72D136C6C43B95927E39A13C45C381A09D302FC966B2D4D61D9C37F7A14872BCA7BAFED63237AE030D5999CA7F867AD569B9C39AD77BFE96DD7E8ACB44117B1A286F9ED31214F84DCBD6B85EC3B23195CFB0FAD469B7C199D55F3EC0AE495A206CAD0F59F6006B9AFA17A9FF08B144FE3440307530718B1C87A380D976BE674DF3CB757A0ED7434AF40A4F0660CE0C972C8B75180D672E300D883CF9A9529A89FC5669471D3E28220B736512C9CCBCAA3F611CDD897B934E450C5EAAEBD232CCE6B7B4DD7498684A3BCD37505F85299C93C9FDB301F2364C37F4345DCEF3E8CCB43ED5E0CC2851A7D91A655E0FB9BEBB033FFF80533CE0844B52C3F661BDF90B4356E0360CA3E33A119FA5A97C89AF679DD6FB98F37A16CEE280AE7360F2118457AC1518606FBEC5D2E53817CBE7B89E2560682AD712E859A77906755EE7AA2F7FEB44AD1EA837C7EA5315C4AC3E97E33A1697A1A9DC8AAB63BD29128538B74BD587A5F9B3CAA15A408FEED4D1E4EEA9924FD7F947B499C29506CC4CE74803DDEACEB46BB4D99CE874B7BB817385BB2CDF72CF1144F657E0F15C4C8C62E278AA860F66C9A829C8043EAC694BEDC5E3F94CBE5C1DF6522960AF7728978FB562149E07B3D0267E2B6989E3B204A4637FB4C8A9E66A02FF531B416B15D120CD164B0772482328177A74AF33899123BAD9C4114EAAEBC56F8A9DFE0117544ECF85A9B48543A51C8F3B467350B4DC42BF55FEE1BBD4C33D79A126675AFE18B98DB87A96D1E14490107EAA9007693720B940063532F19FE45C49188B86B0DC70D78219053A0E719EA7354C2E6E3A2811608A0029B68DD60D911A67097ED8A4B6C8751CB1051EC5133BEA07B32A91713FAD1F0E4CA335096C9066F5C4555D14AE4EE5220F892CB0C813574D893A33571C903F285714713F912B8A6CA3D37C8333EF92B813E22A8BC2842CEBC9B130FED2FCA4E39F127485C7F6312DFD57D6BC609C6FA55BB2676BC835ADAF6BD8597746D0E02DD4FB9B806AE77D2BB62EE8A4BEBF62CA8EEA8D154BF77C46AAD91D9FB1B1AEDFD7688B9882543933EA59ACCE3C814618692AD26B42E0C1FC79F7B226253C39269E98F0ACA5EBA615D6AC5EFA0E8AFFC14E083C212AB294EA78524F152189BC95036FEAB9C2260FD07B55B24CE4C12A2BEA7AF1BCFE8B50741BAE1F349C9686147A6A0D64EC9E3DE287E8933C01A672449E650ECBFBE4E74C2CE468DE7758E7EF42D6A7F6BBC33A63BF8727C82821C5AEF00581FADF62EFE3C3737DB00F6AE486825638CE58A71E274C2FCF27E5724CE199727B69C5C50A656E1705EEE1BDFD1339D2603C4BE146624C89DB7648168E2B6991379ACB3BCA62DC582DD5740EADB6A9816B37A80B7271F8EF17E9125F8431814B372D715CB961FB005C98916216D7656CA6C3438DB200576D93CE9A876311AADC79BB54B936DE2B6CF3B023B24AAC49FD5A65D7C38CC9AD54AD031A78DB307FF388AE3DC8034D3F151734B14867660599C78B59DB69BD11A752B8CFE2B76D690AD88A23F653AEE984183C9F1D009BB8ACB8A5435BD9292599C06395763B84D5DD5088D6B1F4BDA8FD637C876DFF10786CD100F0AE25FABB81AD666C1607640DA1C34483B32017946EC0F2C12770BDC3DA8F95F33F8B771ED4CE2C66FFFA09D2411601F98FD41F694091275630A62ED8A37C50CEC7E37C22B7E39943EBBA2B465882C7914ADF1A6ED1AFF7EDD1DF7A15C219C2E7E82E4EE3729117A204224CEB77B455745A6E0ACACFE675EDDC59E57634A0C8EF046B0695E3F5481FA8E7F16498C8F5789659BCEFD54C7F0A6F0DCE3EFBD0927D9D0AD0624B8769E1404F3DF9524CB793C3B7D3019D78D602C07FA8B8A3E73A3D9C115DB4DF8EC051FB022CDC5DB9124DEEB45CFB6985D3F0763EB7059B3E14C159121605FEA5103B2B0BC975510264E49B03B2BCB31D0C84A20B5C28372D0B8ADBF19ECB8BF89AC2AF44AAD60A842DD66C4EF55B5C06E146F62CBE85E039117C34F1A08E16C773DEE650E14B27AD82A1786BD993AD06C093706BD1032BCEC32A77C11489AC28185FE229B35779173222F5B8A43256209E44AC897124AC2A837917306932AAED544914B9D09EC41ED2E568403F7DA2A10EB2422A7456789232E30E59752A9C74B37A86222F5BEFD2EDF0196729CDA5DF07F3242D4590674CF8AA9949DF30CB5EF3DA66AFCA9A4D038AB2EC593C9E1A90B64EE06368E842F1449282F164E242FCB051A23C2741DFC5096A92B034539ADFC3648F8277314AC457EA14783C8508514CD4A46A97A33A1A8500F1EADCCCBFB2D2946C8259B0A66D75382108B3E58E120B828B289BBB58AFC4F2648E4DD76EA623429E1C92135352CCEAC2940DB54E35A1CA7834E36A6E2F71D4FABBA7C167AFED664E030E548C0E8AB8144F9E1A009E58A4DCB4BE582D295E0E71CCC3E2FA0FCBF1045D85D5B74E93043E9EB35F3C8127C8BC19BE7BEA179812C77F38AEE8D42FEAAD273C8FFF3D464FAADDC006CEEB5E604B94232F47730BD88DE6F33DDD4E216B069D96419373EF3ACB4BC1D1405EFD4B580AAEBFCD3C7245381E33D3798C713D388E6EE64BF25BC9209B3D77205E5DE7B3C3ECC4D151A69DB90EF5B7F469EA59B68B93AC3C4F7655FED6D3B522EB380F9C9FFBB9076996FA99DB086F1F38D99DAEC7CE332E6366920CD032956B95316DB4B4182FBBC9C050CFDA5E56818FEC6575237C2FAB199ECCCBFACCCCE0657D956B7A598534B797C1FD02E825D283D401A4C4B73090855F51B4B9477404A8E2726CAF1AB2329D430D55AC9581743367CDE51EEBEA64F57C70438F52A4A617B4315F467A39431324A2976BFD00F2CF3301F7238242362822BEA13B645138230F8E744BE270C673EC05EC33A865717417EB51966340CD5B9BE562E6721F514138270773FAFED4218DEEBA545392A178BD86135A14F5C4996CBEC7637286591FCF2C7A0F1B3BBCC539A6BCB487046922C71456FCE03BE6B8AF6D75989CD1314DCB7BD078B3392648F1710FFB868A556F1F8CE77C358489D33144E759DDF29998C08DF82A3DA8D56CD705F6894118DB27A387AF3DFF3840E0A42386A87D326B68DA9B1D09D4FA598C5FAD500A27C255DDCCF056F6284C8138B2BF0D9AE3DD0B606599CC0945DCCDE09022BB68151D6770E7F6D255094BFBEC6D560617E9639C67E9566327868B24F1CE16DEC23DF96DF1EEF8664F50A076B7A3E518DB3BA5CC4DE799527B682DBD3BB46538A471414B2D6CA58BBA14B7D4E360F60D453DFEA6DB5FD4B3D8C16C37F2C4C181CFC26B707F7672D83FD9792B6E57BC5A16C6F29182AB90B7A9C3ABD0383A8C00F8DC8195F0CFEE75685E4790E14A7C948B66E1A5D2E6F5377626BAC9A0C3ED74CEAB633AAD13C3455C70E04BF3212ECA4B78CDF6398DFFBDC70B3F2B7F62A9CCE6D80346F45DFC329AC9BD453CCFEDE822A36AE55F657097E9FC06E79A4A02B3B9FC0B38FED4166CE2B3506DA31FCAC1A848A036025A7A60833F632768593880883FE476EE583F34A1C909D672E3BBFEF1BF9AC2ECCEBDC45B02FA1C2FC5C50FF9FE805C32FCF250FA82C280;
    SET @model = @model + 0xC8ECCEDEF0A1EFEF8DF8F3BA3CC3F752BC9E31AB89E3D7A8CBF67D9D8B346A0AB37BFD12EFDBE873BC14673FC89B3852C94C0FC2F5A8CCE6EE8B3C2F3763756E5F7F4927E995849757590472D4FFD5F3F03E8ED29F6BD2B66ECCB42689D3FC8616B6E1C217676AC7E69B50870B82B028DF35DE501CE24DE4C32F66D7502CCF2C9B8562831ED61EE16595E4F026D96FE234E8FF53D3B52514D44EDE6BCFDAD7652CC8A2B7ACF5A5F9BF868C9387740DD36B1D9CF63097D831CC03BE087D962EF17246019558F30C062A631FD49800B44AF4B50CEAFF6AEFB870F054CE5E83DA7A39AF45897B53F24CB2C694B03771A4969846CB353BB44579A86954E6E04DE4A12F25004BE49923F24A0C7A5021B7CB2E9CE01CB909BAF85AE2BD1BCD6B876274957BD398B63E2E699DB7DD774390FA424E128ED57CEAF84C1C79F35EB5D9F432245388CBF466ED73792EE62C3E2C3A83A7DC77BA73772977134F25A426D2F5D7C59CB1F7A4319D4E88905D1C56EF058DBC79D309C6B8FEBA90A982CA58873B5F58C992614BB1268FACAB83CAA5AD25C69CE1776598751BC32FCF7F75AF32B148937BEF21D551D011624ED73DBCF4B43D19AE10C215A282EB34895354FFCBC88BB914745DBA69D0D1ABF93CF04A62F5C43C086797CA3693E74B6DAE55B19E465C6487B09D4373F01D3B83C54C9AC7C46226D312E6E69C4F4B0C772853EA4BD844CCC3EAB92764C720655855CECBC391382C056E11B4B98D891D93026FC5197B9F42C6E274D1566615AD83E81A67491E09241F515E10289DB33819EE241E3A6854CB5307624EE9B12296E7F15C91D5348FEA7AB84BF2E47379ED5E21C6245E7B2E2CF43B04D62DFDEBD143FBECCDE3977D6B68E59923184BF241EA6FD360CAA04EE2956C9B5AEE893F7EC8B287FD6E521715F03A8FAF0A8CA5C54C1F7549DEFB214C377BA81866E2B60DCE24FEDA36C671D496F9299D9265681E6F646DA0955AA3C65994FF4159F8C4CCFB08C634BE5735A515226B4126F5C41E7B33F961CF1A5A5E483016E4834D25F7CFB26AF272343D6FB4A834AF6856B3EEFC62F6531572CCE2C23C3B6A1D2000FC922269E35D06F1AD117D8A58DAB4A5154C053D65897ECC0A364F18662CA9F794B358C2FD2E5A0AC3086C107A1D9DD72CD88E35DECF1E2A0F3D46FE1D3D3F6579442FE50CDC8D83ADE77C35A29B0FF25AD78AA587104425C2CDE2E812531BAEF717E8FDF0DF2FD81DCD7DAFC69CC1EB9B96391EDF8873406ECE4833AB8B3336D5E1A54659906BE371E60B1C16E7DB307F309D460C91F51CBC87E7E6E61C160E7869279666164F17DBF750A630573055C77B7D065761382812AFAEA12D9C98D7CE813E47938832F1751889F10EE5064C95BEFF2C4750540277A1F3304E9EB522B3185359988141B22ECDC06D5C33208F549141C6D2D4451964B6399490FA197730CC088E31249D55B6D1724F21A2C43B793816CE296EFAD0260B4A49A67369A53DB53DFA7CDE429C5761B9BE579516E1C04A4A7212308BBA9C3DF2FC628A6397059170325D854E9E9A358B29CE5CF9A32F80BA1298007E3CDF722CEE35771C54083341253085C5F467BC8B7051BD22C434EC68AEB9849AC43C4EA60E7B87589DB82780B434F10072347F9AAD22B1908BA93DE9D06A115F7C5DDFC3552B645C4F5385C8F3312E8EE1CB2565BBF315D0D4656D821153D73ACB2F9BF91EA5B0399A5082E878A7148BE79A430443BF94B7389F536AF13581476A5964F9EE789DA2F33C7E446429AEDC87E142F3DC8F05341981F98D1CCC368B94FD09866FA98D16BFA1D2716FB03D2843927BA7F5B6A0B4C903F4D559B70375ECB77CCFCD374106FFDBE789F8BD310DC4F5CCDCF4E57B8F222FD943BEE1A434615CDB44CC7D99C06B24125DF43BA80489AB063EBC5107953579381D54438A293AA886FD16DF416FB227082FF0263C4B53B42EB33C68FF123AAE0487E7B70370138F95B5C57158027E0387D47759BE153638BF0B6B883581076B1852F341768534DB0647234870913EC679966E65CB461EB0CC6F6DDCB5475BE4A70047F33BDABE998CA909BD8CA76FADB5608736BB8375FDA3F50EFDC8D52A62FC20D93625F1BD43888AAC1CB30445D66E3A4C3438B37BACF19EAF0A51E6BD2E7BBECA76E7DB5ED3656D821D365DEB2C7F938D2FC95912C33FA5792B5488D60EFA2763EFA41A554E463BC1461FE8554C4E18455546D29A5FB6580B8BA6DA73003EDA848E6A331F18DB2F671CDBE5F638A8F17D751FE6C87A909762CBFC738868E3A4F2E60FF222959168134E18B42CBDFC4B561271B4A3B1047716975F4670D6606CC208AD61A3430FD3E4A7E84B5CDE4B8F09B429CCE2BB0C0B93BF4931666D5E1FE65B4C2B3B460F73667FDE97D9161E82BD4BB227F3830339B2D88B7978E65EAC68FDE0CF14F4E49BAC17E819FB904E1928890C8E1B04585ADEEEE4E40B3C89507037876F1EFED904B7A311EFB188874425730462D2B0D04B257D62D1E197966ADEC84B1B56AB921DC02FC7B12DB73934286839BBFBE9860E27731F7318F038D9F68581050FE5E043289259CC1EE2BABBF29FECFDD83A7E8F38C7107338472C161BECF0E2B1CBDEB32E192D77F6B1BDA1CDD0016F4B9BCA3847807F511BD572B9CC42BD80C0423AC81223BF82CD39C2BFC2882F620C30DAD83621B510575FC69EB70D8F0BF1F897B10BFEF6F23C2CEE6FB310925542FAC9876217AE15B796B82842AFA6A08D5D98DF92283EBFBDEC0418D76DA57C4DE59E5233E830D122CDED8176936F319EC4179D773F24ADCEBCE7A1E66CAA89B0DA3207B2BFC10AD24532231FE9FAA9A563FEC9D42BBB16C5C1521896BD074B056FD3054C8559B4B2A034487307CD8F6897E5A5FE98CDC24B7CB102B570C2411B4B18AA454C4DE77622D51FF0205DBB885150AAD530550CAC9B13BB20DFCD478E7E7DAEE60A7D7D53E87051612CCB09B5639F006D32575C564054F036974F1E68785CA130876C6A45F51F9C0F5FE88D43509E075650263EC7A1CBF1B30AEA136650E96136F2CBEBA4F5C13CCB2DAC8186F7570455CF1C854ECB8B2DA4E9FE88C0E1F1C39EA0FDEB348A726852A209252E5F3D2C9A99AAD48D72F447501A81C659BB1A7036416432308EDEA8D9C79D6D39DBCA15BCCBB3ADB68BD2D052A7B4F2C51EF599BD8FC7CB94FEC6D3B4D6394A87B600E7921E95F4C14670A7C34A00C4E77B529F3BA8243F9CD0DCF98BC1B8D7893FC528DBB5C69D9209FC7D41DE2911659EF178603FBDB2AC35D27CEE8B0FFD6E32C0373EEE50A3725D998F6578E8A1D1F67CE71EFACC4D70F4A16FA5E59F7E8864B98B216738FA5AA254BED8D3427770DA3F59782CD3382F1CDF108C770078D1CAE875D928632D05103B8D62CC399449DA95EB11CB3D890AE3126D83529671458939B10ABB76C52AD4CBB4E2417D7955132F7842B7C60AA470275621DD3247895F4098299407095A8D950638132B0BB7C85B1C0D53C87A52D20A3CBCC041E00B420FC9F3AA0C4B58DAC28F1ACA12E2CA95C643B3D39D98015E6FC5422D6F0AAF2FCC1433797DDB6A4DE8017EBE3DFF5616A364E67234B9673B243457347B381B265A724CEACA079DD6FC130AB757687B8BF2E23EDE61F6F12F42EFE583F3BC760069E2AD8266385E8A7F3F4777711AF38A1ECEEFAF724926F053B9C57418C0F00BF24F6974E5834FE09F871545E5FCCFE295071535DF27D96D9860210A52AB193DC66BCD1A3B6A546EBD27199689E76A347F305EAC2FCB041EAD6FD743F36E2BBF36F5680FBEFC32BC7821FE7B989E7B034CE36307BCCFFE010A0AEEE1DFE27B811C60EE6DC00ECEE812208F3CC72B5B3EC7BBF227E1648A8B7E123DEB34DFE02CC2AB6E424CB471071DDBF73046F2AF7E1BBCFBA5E236C6F1332E47133B1B57F35AB93669C445B8DD67C9EE320337928B7DD6DE395E408A083EDF13BB1F650BAD81334F96E16AD297EE0CE058CE7650333811E753FBDBA1CDD43EC40F4819D91A2091A7E1EFA66ED6D23CA480C6323D9177B1FA3F845056F1AC8A632D947FD73AB8F035607B52EF3AA4C0F5CF10A26DBDBDA37DE82743E2799F00DEC419A54D1E8C6FEA483181ABEAD8EF403CF77D9EED77B40CD4CF0AFF95A18ABD98C532776269BB1C57A6255AA847EB8834995FEBD85587190A6D662737BA912146113BB5C34D0C497307169667BE81A1B6DBC242F205E094CF80530206CA6B064ED330792EE375413EC7A8C0007045F9F5ABF5BEC0C9C7D2342B09AD9F81D7B324C7DE51FCFABACCF7C3BD6DDCC00A950DE90DD9C62ACACB2D7EB80FEA818B701510E56243288EF7328477BBA68C44FFF06648BC0FD9EB338A46F600CFE3B7EA120A645814EFC2F419FF834783FAAC24551DE7EDC2BCC4CB6C11471D8416C1BF65B79FE232412272CD772D621F605A92160893F80075DCF73B11D501A0923C85C1234A7DD6E2F4FAEE0E303E646BE2D02236FB504AC2F8F220BACEA16F3F42E8E0F2C98068F15A7BB59CD51E908657EED3327FBECE3FA28D802803A2EE8AEDCB92A27A70C3F776E6258E8228222F5570A8140A4F085D37104A8AE11FFB1C05611410D2DC3084214ECF992BCF2AE931128E5DE7F0ACEB5944950250D0BBCDB32741D8795B7D52DB384C9277D018B4CBB56FF7F9230A8B2CD5EC88180FDEBF657924A25A7DD52224EACECD372D22754E05119D36E58206A9AB2C0A13322C88A21745B10F6C423F160ADDD0D4B32E42D16DB87E1059B7FDACA2750F633B4A3E85B78291B907A02487CFEE6B0C1E31EAB309A9FAFABC8837F2D9903B8CF377F4FC24F2E50A0A88D6404ADA00F74540ACFE64CA5E73E62CE7AF3BBA578DA21272DA44DABB191037D6A2B03C00D223DB408B02C300488FAC80127D615783CCF553CA0FC9F4470D3AD08FBA9645F47A404AB26B6150D10A26B0A27B40D14582C8CCF22C098B42386315C31AB5229C7572C0F4480B89A959BB8FB9B1E5B7583D455993799240F9D51C4A4923221B7A3C0AD5569F92C04E32E5D49E6BD6D3AC741314CF05BC07E411BB6E60560444CD18BE63538A4C8D77DEF50C5C88C7F85E5A25D5522EE70E49E4AC4D818ADF0835D3C166F5FE7B98ECB98209818D9A7917A324529127405AEB477898C823461E26AAD48F5F49F19633E4AD9972B191DEC51BB2F2E17792F6B34667DBC549560651B2134FE0CF2AA0F364A7B7C8C0C4C403199039D51BC0309D5D8637C79080D00DFEAA118E2B01607C97C9873FEB92225B2B125AE4BB36B135049A02451F5141B6B7C47B1B4270DBA684EB0531B896D9F27D22B2D9C7BD46785AE1F7F9F58E5278CB9FF7B230DACE5E94B060CE82DB4C66C115017A9BA9ADB8C3F90E8310AA3EA3AED422373AF3EA589AF1ACEAA315D7664B6D81AD4F853D588A60DBDC6564D0D46564DB0C0EB09FF983961C43BBC14B587222690315843EC16A6A7093EC37B1D41E3D40EDA0586D4A2B020105A54B983821AB4C49135C78B3C694AAA7C10C496B1A81036DD450AD68550BED518201E96E829328ED40C36A6E2A36195878919A9B7A459F6A2A181007A9482CB47185109E7EEB2AA4065736759D2670142421DE03D0E5FC12AC9E57532B1847C85251664A0EB8454BE06B8FB012;
    SET @model = @model + 0x0F65DB086A2C8B86CF85AB3811AC4523D2133409B84553B2AD3111B045337AF42D08EB1BDFE01C6A888C0F5D12CD862A588B46647BDC22608B66F05AFA4B88933687F9835E633D14DD26AF8043D1AE660F42976035913C834A56717916420E6EB2ED259F76B2D0E62D890E7BC4A0E66D90335DFD762870BDB6C8C1619D505F23B6F0C08D9A624EDF554D991ED6B7B82827BB6FAA263A30ED85620075D8D6F7B2F5E2150650D2A3330A73A9F5530E6BCD3F4A41CCEBA5F05251FABA869305D8B713AEDE2E6A08B3851BEC3140D04882109FFF8A89BFAFC028DA4ACAE4AA577196874F49B59BC4233B8451508D3769067D4AC5EF6505A6B7D714933E1324DC3B2AFA1DEAFACF3FFD085BDB78EEBEC3D7B184A7E35C408DD9203ACFE3C7F6D9387F42D8873120AA0C000250F50E76BE09045BBCD7F94667550C1404D86AF9F665027308A20F957C7C5083AD9B7506477FEB32CB651B37670D9026E15D7D414A837A7397CAB409E05DC6B1C9E6D5A36ADBCA2838B11A207D46184EFB3A20B05AA1B563BFC0699BD442F04AAFEAB551D70B0DEE702D5C0D77A1EA8B1A1B956E4BAB052B2114CA125584B76A4BCB3C8A12B95ACDDEC641D4547113B6D4AB8FA74BF6A9A94623214BD5F9D1252BD7C9A058912ED99C4C2925749B0259CA83C2B6EE0C7F13BEAB3BA3450989A9E89C0A30F9C205E702832CEFBA84A5F4D41262A7DDE1D47162AB0A7380AA58EC6558145DDE5125CBD46E44635221495FA87167A397244A746783C9E3A57B8F86CDA2349CBBCAB32E69B4A3A11F61221C25797C5303AE397C14766106447DEB354FEAC7C4A25B03EDBB6E3525FCB44F44A67A59A9A0217874C5A3297C2FA7D504FBFE45DCC2F02D937E030AAA9AA4341C4AF04285214FBD51E85F7B0E7A77E32930EADE470F867D38D13D756141DBF734AD6CED2DFF13032ACD33198A4AFFBA3FFBE8A52FABAE1EE81BFD023550200AFE3B4807255044383A18BC53F0A386EE258240092D8082FB06CE41012D0981F8D4AB0A2FC20FDE4B04F52F22658811E49209F178CA123DF938B16D83A3CDFEBB8F919459BDE4D1D5E4F0119F8688BD677C63E8B0F7704FE5D1B67DF02A4C61D414EAAAFDAEE83E359843076C288C2D30FB0248203703A660BE0FEDA005869020180DDE3AF951CDE0299340372C9C422606DC413B2C258E7A862FB6FCE886798D25D04C1F4A214D0FD8412B7D3A0297619F9CF9D24A7DDA82AF440B75D2C1282569419DF4D151E14EE8D89772CEBA103F45150E442A14B18C0A4C9EE2848F6A4FEC9B19314EB38F0A03EA31E050931268B1746224AEFE862F214FAC687394367C10E95F7F2227E4031A4826743837858DED60BC07A174A53C5E7F55A0483A921C93A7BEC193D6137BF21C352AAD63E373ED33D1A07BEAC9F1380E98C43186D03C75F51EB09E9891E30D10DD33569F6A8113C7308DFF10F4441E9C96242DB827CD74F4C68CF0DD9BDBE0B42C71320CA1BB0CE0E462B0E022B574F7AF4E0C094EA397FE5BE4A0FF9458AA2919A696A81202226D0E9E599F38B724E899F483EB91F5DDDEBA3355778368AB83C6E5465776D39040D7A23EE2D8E3AB24C84D520179AFEFC1EA75541AC55BEFEF1115A84B10692DB5C549E5406C26D298105E2EA0084DA4B92E01C58925E169B457A74A90ABAC07A4108786152A4790A041416D5A8D08570303204D1944AB003B8D8CBEBAECA79708DACC151C8D08402592F03178DA1966C23831A7CBD1533F59872F7575393382417E0EA1E224484A51C5B81ACAEC1E3A9CB83424D72EFF46830F0DB7A9457434DB009B085AE38CA7C9A6018E06BB942A1E35D756FF30724E21968EA822640DA552495B4E9C9A9ADA415B46BAD4325AFAE557CC51493B289D33824607F573E8934A11510B1D0EB2E7C8C61D31B05836218E487B6CC29F131BDAE38F3FC3B6BBFC433A9A6BA14DC46BFF184377ED1F02E5B129934650A1680A288034914E34197456DBD8F3C22EE55340FE23D24F0F462E000D2AD2093FCB949CD4345A20E57AE54A1856F41531DE2BE6EBA4825EBD5ED6C13C69A00D6F1215F460E49CD3A08AC14CAD861EB111F5D04B11A8B14A620095A3701F9EBB7E64B2189E98D29C6C7554B7CB647853A9AA0FAE2B5C0FCBABDAFA9405CA6353DDB9AB9024740BE8B4731CC50D802442B1B05C2571D3C829E8F0F669B493E7996B0692D505E1467020D97D144BD0C2F0345065C83BD1C1E6C8DDA5B3F522E65A70ACD17E93B3B9161C4D68C9B8169C36AC7D9D329046C4B764E8CF0A4EC57763F42415DF8AA1921E7A9137AAD361F0C5ADBFCAB9AD80AC85ADD139B2B6C919BD489A3437AF76927B737C40B90003786B550C2971B4B2F378650E379A152245648542F2ACB01635E346694E224C2F3276C93045B2521072C63B406BD929123CFBD2893BBD5CFF6BCEC6F692CBD63D18F9C53D1A94A78342E7CC6E4068C4B512D679213E23A63FCB0D5788CF7BB50C5F888F710B7F47B8C214A801C958CA53810A452C960293A72A593ED713FB96384AE5A5741D51BD24CD81897207952F3505A68B618EA958BA4026DD2FF3C457B7DCF355D67C9277A73D5F0D5A5D713FAA6890D937284886DEA16CED3731830D084FBA2A97F08906322FCA54D984BD98EE09672FE69B0E7F92AB1F20AC4D877139B2F11463BFCCC56F547F8FD1936491DB822897A60DA4DB02B7A5C2119EA7387BE185AFFD7ADF950C0BDFFAE9CB2C7CEBC74F69EF4B0182484E7D55722E88D1FAA28F1B7C9954DDC1E95A7C6F9F0B29BB26CE43E029839754FCC498306FE5482716F7AEAB2699B85A5735A4BE4815C208BAAA090B74D5254FF7A52C9C233D38156D8A0D81949274B0DC6ED54BDC7E62428DFBF4A897BBDDAF4EA4CF1704909AF2481F2BD8A968FA070A8CE37E44F0BA094555CE7D758FA3C1F57B07853542DFA3A98BBD8D6B182F0AA4B3FFEB6890823711B2431B458714794997E55748184DA9C2F733327873A9452F6A3C2955F8C2465A0BC259A975CE4EC978CA408825EB03F25445159B38D1A633D970D999649FE839D43E3172A47D328A03EDF9B373A1B23D686858CD43ADAD018EBE882CEA085A1C34C17B2F3FAC73E24BB36D0193A0576F44A8553EBC525C2E9A4C9BBDEA2B2796F4791BEC82322C7EF569F268550F515303260F580545634E5C9B9A76AEC86386D4E331D234C6B0921BBBDCD8BAC56D704F83955DC55EADDC3A2BEA8D02299A527819B6645523AA2173E2D6A0FE9CE8D4F76E039FAF0F3114698783D1CF69FCEF3DA96E64688701014B05B17426B4CDA0697D2B5D46A35B486FBDAAC6B5548E62253B92496659E18A58E92A7F19ABBF45B5D643436152E5B78D2EAC27686D3C68203B2A46B42531B23DE6DDAA90F3D6D6AAB3344B83EFA8A29ACC0CC6695AD6B74F5710701A1329B69634901D55244CE332AE6566DA8C92F266B0E7A049C052493ABB1123D967E65D0ABA2263D0566654988101D794BC8FA554715B4CF2C48EBEC4D705A43D69D164AACA413193D664626AABD119A7A1BD429E015BD753A55C19B2AE0A2434D40A678A969EF86854E6D7D2F6FCDAC2C8CB8598560A31F2792F2698AF07D48566835E0160B9BA79287A527330550AEEEAE59ED8B7215169AF3AF2289A3570641E8A99D406AE6BADD9F99C95AE5A1C30D586E59A9560EA092F26A0D2335396F9C4B93D6196D3AE42F3B85AD7D919E02359CAAEB313E049CDA2D5FFB05AF5783A368818423C0BF10D628707652F248AAC04D7BDE50816F2AE0417C33DAB7535F2157261C31ADB5203780BF934B69D3C6871924BBCBCBAF30153365E4FA17C6433B9B93474555D839B6B9BDF2A47F53D80B18D60118079A876AAB008C3CEEA9F25185335D1035C7C15BFED97A89B0BAE14978725512B05AEA54D2E79B10629F0061A8DA45198AD3FC23BCCB0C974A4A9D9019A910A58EC91343D68464BE32CD6488A3F173ECD17031B497F2E7CB8EF41B5E7C267FD43E0736F0FFD398C507F1BB82F8B65243B833C9286D956B4543DA2BF4A730D4AC08D8496E51AF4A0D3A9D20CF29A86E40F89B6F22A6033D908CE588AAB886BF960053B8E1A9B9C02E2522A520C139969443DADEA65339737346A3D9F815965A9F5C5D0469E234BA2EFEE97B2CCF9DAF6F1A34B7D9734F74503273456E1F46ED76427A67ED2531C0FD144560EBE9E52F5D22F6BB5A7E5A9E3EA5D96D75A896423BF24CFB5775D4F94F27AD03EEE465F60719C6FC3FCC1201870F04CC41EA2EB69B98767AA6B4EA3E307902B88DE78EAA6B7E9C283568AC8419268B386D6521E8FF2641B28D58B83B31CC1130D52431A4A823CAB5C5482A4F9C481872B51271749FF4105B7B5F1BD921471D4AD36A9C451CA2A4495289687A3E5B4E2C646D46BFD44F32A2CD7F792D7283C30E5BB4F1A5AF68834D86240BDB7A43D9AA3E7AAE8372A7D752602D59548FAB2CC4153933F23EB35AF7C8CDC03D39449FD2CD95C4F933D51EEB52A7A9F3C04D21443F432D95E31533C4ABEF8BA8694CC1B64F2CA538923964F85CA5320AA71745E1E2AE94FD413DF23481D1F26141B0A9DCA11C4024BF178DADC54084188A174542A6F61227D5EA7E83C8F1F5153495A38F1E0038AA5E3C2F3F4C602CA95C6273BE264A26B506F822685D7914B6F622680D755DEB41332A8441B64F0BFEA52034767F47709FB14184F27F04D213F4D80975CB8E5D15DE47D9940A544E2A65A6E238397482441E3BA0D1F5EA136592323BACD0D4EC3800FAF33286DB02EB33C68FFE2A950062E164E82C55360971A62DD80C99527A32F4C3DB18325FE5D966F258D38E85395C5830BA7965095B5A3559D9EC2664BD231B458F38B9ED7B5D0264ED14A3D8ECFB5E4658AF4A93C9369AF12472DA9C9B497721CF5244DD9C044F3343E1F900814E736155C5A50E2988ADDA18EA457AA018DD8488083D2D37D053E473A5D5F80612ABC5E08B0D6EDE42160750F95B66DE2801C512DB7145FAEDD02A39AE858DED6C4C181C38C8EFFCAD0AC34A0E7C93E74BD04A7263F455FE2F25E34B9D747B652429FC6F84A67DA1B7D05B02F33D8E243EF92ECC96829A0C053C92E4797A8B9460CEE00D36CCAA6687296F502C593DEC241846020BCE6528256B4A17A675E5D700D8DFF65E8CD04C5CAAB881226F361D29A58CD5243FA50B2F9344407D9401516D3919E09B423B64E9B934E4B840C69BB3B07CD5A0B266EEFAEF3B9DDDE720AAE4DC14031B693F29E450C672FDACDCFD521385C69F70A11AE9B524CFA87576B2CB0ABE84EEC8DA8B869497BAA3F9EA1269EFDBFBD3C0F8BFBDB2C840B9970F5F2A1D8856BF16E171F5A21301749ACDBDB38881A780D75F2A90B3D1DA83F35501E95683C08485094029B8779905AD73D25E4A70CE32C1BAD91B535DA61184ADCF9D318FAECA8CB7C54DC03EC15FA11EDB2BCD4EAE50350A5902C8654773901D652DE80EEBC3DBB6247DB076B704317A9651EC3FB6AD232250A8CE34B833AEE27C2301456CF196D5539834BAE5098C3FDBAA2FA0FBEDDCF5322074A2CDA10985F51187F56DC01E490E2D6D96D3F7B5589F0991C03A1C1BFF0399C991AA628350CF93ECB8B2D5CA7FF88D6F12EAE6A0AD57F9D46518EF8891874D06412;
    SET @model = @model + 0x2AB179DA1BA2A914A96E86A35D82527F475E751CBCCBB3AD8E567B801A02D2F052CD692AAC476F5A158996720C848E10A22598B136C65E48711CB5FD49B3F775F046FDA193719CFED6D1E7E71A16D8C1468778D97B93C56969B294D2C092C8AB44E68E01186B87B174660E1A6D4CB4AA1271D2A41A14675FD4C43457429FC078CA66DA9922EBA29495549075518D64297B2AC8BAE851BDE974D916457C405EBC2DB9AE64A2DB0EC95CF016773CDD764D0875EBEB82968885BC7A102B2A37AF83662E37853D9E72E946C6AB672F6A7DCF4FB32803371771CF4FB2E8477FFB51732B76ADE24C9805CEE6F805A187E47955C2DB6B61BA4F1D341D5185D8DCA9560F8DC06A6A54DCCC88A93FBBE6759FDD28307424D57D7A23C4D055E9D4CF6F3EA1707B85B6B740ED3EDEE116F12F3C2D0A20C542F111785A1B40CAB52520CCD112FE7D1C2D897C4D0069228CC8B79CB534B62FBD4FB2DB30213A278912485E3EE5E3410D2CC93B4925B248931C78F98B4C754BD3A9D654A996EAD452A451A0933630E67131B48357A378CE29CB34C88593ECAD73C0797A8244CE359862AF9E476FE46482749B37300CE10A0B5BE12D4E21B09E503D1C5F9AEA13E5A84B42D451618274E32C889E1C82A4E2362A19377378AF25D1F5171646937141A4B152C20441E543FC80645ED07E97B3DC800944C79FD572B744C6B57CD58CC4EC1D800EBF62839B483DB2A9FF19824BD583BECE92430A2F964786C65392005EAE346923A3EBF07D9EED7774B3D4CF624D4AB154A2CA90C55A65B174942A6D89A35AEAB33F0DEB2E8B25D02A397597C35C681D458EB50CFEE5A442C645A442A8E490B7DF7E3959C1E9F836AC7FF8E50440D66857EEC3A4AA27D87CB882871FB8CA418759FFF26A85AF4A407AB3FFB67AFDEAEB36498B5F5FDF97E5EEE7939382902EDE6CE3759E15D95DF9669D6D4FC2283BF9E1BBEFFEF3E4FBEF4FB6158D9375EFCCF51786DBB625783701A18FF98A33AB45E85D9C17E5396C71DD860558E32CDA0EC04ED330792EE37541BE409EA7BAA656DFEEBFB47A6E9AADBCEC7443665B50467D8B2FDB108B0EED8951F163DD0617FFDDA4B6C3A7426F9AB6DF0CE9B1E43A1DBF03B1F1D84E3480E853270D22406605B9A3C3FC26CF76282F9F6B812ECF414D59B2DFA6D5BFE368E8A1126CD260558CAA4785FC5E9F97989243D1E772CDA3073BBE7BFC459FE097388DB2277CA8DEA7F7447E0FEEC80753729F322EB1323321F511AE6B7F4461D42795C3AFB0BB1D46A6A456E123E2D12AAADFF5895DE4397E3A481342D54F431ABF9C309EC9F684934157606215DBCBF4FAE06E7753BFEBA3D7D16EFDB04F930ABF36FDD180D838FDB272D482E7A785099DAB90E988DBD0A8FF5D65B771C2C4866DFD9B8134F800AB2709FE411FBFCED3D3A791353F1AF041323BF71821BF18F4AEAF6B5C7BB9D7BBAA9FF469903B8D64BFBC4F88DC5CDC55BF1BE82645FFC84AC644598A52F2A33E9D7AB799A652F236A035ECC475DEDA5C81851363B3F13B044E666D419058914B9118D3866467542EDDCEB636C46B1BF3F55A99DA862C31399728B1BC15A795950761A7B1BE61F8C1961FD022563724442C3EA05459DB905467E9013DCACA86446B0B0FF5565BD7901CB1EC8058655553CE6A8B720682D6A8E60302B62B8762655A6372957539F46A031B13A46CCCA14A9BD9987463699E3E1B631B13ADECCD21599BDC9CCB3A92B303771BC5CD067012C107930012BDCD0855919BA554476D335254C466E9D1D1DA70A65247EA81DE9A286D46AE8AD02CB13A3A9B91C21359764E8A372002B38929ACCD19178B42B389C687B0289B19F5901A94F32B494E70FC3910D19E69E1526DD8B82C53781B541A0B123EDA384B0FDCD64D1EA77013394C863B03C4674CF705AEC87DECFE3A244E4CBDE6F30EFB43C471987DF3459FE0E91FFB1C9D46970CB910FF1C849161B7385DAFB33DDCD24AC3DB84E530ACBE41BE95FAA3498C2ACA30C11B636C80C2BFAFC9EFFAD4C0197761FA8CFFC18ABDAE3E559749CD44C717A7D035FEF5119C6640B9C09F21396DB0AB010CC95F85296C0FE42CD96DF57360EEDB67D818F9F35003E467CC698E36F8B6B219E9EBBB3B3892C0F5DDF0C62D4B3D235F83A4FE6CCC36D921E193DE93E2299694CFD12ECC4B1C7358B251FBC590E4DFB2DB4F71990C1CE15FD96D50E20F027A33C574AA53B885768A90458497628F13E887B15D14D667324D7555A97143F781B7A3653904CB087CC3366A7ABCBB851A4A96F611A37FC3D6F900034F5A204CF9032CDDF061ADAB9906242DEDA54167BC39EE701C359E4E50FCB3D492EA53F5826451031EC5B49B2750842CEC2FC51EC7EAABBF7F6609140FFBE005F6F9FE64D4BDC3F7E959F67615916F344633EB27376331C42C2CA5A4F00D0FA5BD75987BAFEA91B3EC540A1ADFA8B1EA35FE75FE912CE55D17763D62568B3B05856FD44CC3D7F68E0B70F8B7380181DE2A5C414268A9C8C5529FE22D7EBBB8DD311BFDF0735054BF1BEC44C13FF89B50CD876096D932D128BEDBC71CDE90B7D411F97D319E5931D52ACC2D8010C15BAB58B8A58AC054E1A373A085059276D7BE7E53ED74938C1C0C9CF71E5CDBDC21D32223ED2BACF92AA75CD4629248896FAE5615A99DF52E24A5AB710981B1B6126002363CC7AC76E54DCF4657EB6CC7102AAA9F0C68EC6F8B751EEF782340417D338CDE1F5141AEC8B324F3FA774B72F5D3092EC54DF5CD407494E37721C3C055541FCCCF2D1164CB3B03236EB2FC993980C29F8275FBCD9028584946170C654F7B287F45D454FA4FE1E6EF8861AF0C37C1037A3624F37B98ECD190D063F5B3C9096651B2C77685D175C9B37D0EEF2DD78C54EBF6577D4AFF631F92D8D3A7F4EFF657835BF3C5450153BDE1D9765C04A8FB6274A1FC3748633BB84E1EDC935F27B8CF3FD370748BEFCCBBDED1785B11B118818498E30C3DB5B475BFA6E9F4BF2C67591E26C93B189C619C765C927784E00D4691A5D6C710DA94C63161D5263BFE55BF195DC1D8A0C1B58B8D59680545B0B2005CB2B0D37AE008922466383DB7AB0355742C7D46843C8E9B407DE7308DFF18DEE0CB9A0F86D32F2C0239B6E2595C726625A2F73E0F77F72CB10DFED1FC36518E370910DE1219B8746E34D6C3BB4C3E25942ECDA7DD4FE31A2A96FE3CE539DCF2B78F4121AB2655B4AB5156FCF4D79A7611628F639AD31272754608F16E0B87F5B7C062EF6F55F55DD7EEACD58D6531AF0ADBDCA897934FCB1BEEE001779890D787EE9737288FEA9375F34E15AD717C95560ED7A2DBFAA3C5D8580BC625DBE4975FAAA7C41E469246AF967E2146FF864794770845B7E1FAC17DE52320A4BBDC11A28FB4C681238374C3AC71EADF4C9EC27C2DD967305FCB195EC01CC842E93E8412A5C9A7F0D639C5458F948DCFC9F1C7713A688D25004945267FEC54CB3EF097EAE765B90C7E6C56F3EBE63014210B7791628FE32CDE56AFFAE390ECC5DFC0717182D8A5BA4A9572D9437C21849C228C98C24813D0FB105F5CD9B3891CD6F8F7605D7D3039BD4AF1850FC84C0D0B91C10156FD2D28AA8F46678A50D6F20A26AD38E726875D42119E5DD710E68C7FB361123B1C9C903DB96F4756F4C0776B72F69D4046639C6E00CD7DE12CAA1F2A2E02E33E457765914714245B7B02C9D5AC78E5F482865DA1F7CFE46E35C76EFE5513B1F02A21E637BA90637A7F97CBD84FF717A56D36EAFF6222E318AD698FA5923449A0670901733DAFF1E2110E7E30B5F50FA2CB9284ED70D8BA76BFCD392067B9C651D018EDBC99B4C752C9EBDF6D6E067BD852B199FEB9CF46E7F4C7C610EE077F0372B6FE28A7F12D070F67FB9CA3BB388D1D82858CC03896A932F1C6B0387C44397B312DA27ED7270977D23EA23BB8FB73FF297B40CCAD17B89A064770E42B6462259FCDB2C3D4A4B9F9616AC20BDF139AD1C5AF9F52D76B7362329A3E2E421EE94A0D6E6D709D06FF683ADE78ED2387B3FF073BEC5D5472779D1E394B0F52D01829552FBA2525347A73A03C39C61A9EE3AC3D1C4F5B1E4B4F781CBDC6970E86B772A99F97734E08892A1E507491209263E70C86CBC2432E245DAA3A86D3A735D29DA824A11AED5B14FFCE2FAFBB189B7A48CDC321E86CC863A29E81C93C18C9BA834DD69B60AC1CBC25CE4DD7F81C576289A2EA9B34E59C987CD3DD075B125D8737A4F95B3C78CF791F9BE6D693BC13173E139FC9A34138377F0685593833176B1C4FC6E6A334CF5A566A1411CD022EA1A65111C04EDC6EF8A683FDA84F17C3C32AF8DF7B6089F85C2F9B28FBD1906E92C1CBEB7270CB9EFD6670647DF3B1E2E67C5F3F79EFEB61D7721BB500CB99E292641FCEB3DC2A65887DB291C9E6BA75DE54CE74B7F76531F68948ED3837EB54F5E72C8C23421CC73695A81CD3F43E2CC6323B2F29B01C725F4D9DF4AA4D893CB410F3693136AA5380A49BA0782E4AE4B8377EDD505B11621626535218C77259C1B159FBE3727A141E824BF705202E556ABBEC93E08E631B222F3B412E9325D9A5F0F1B80C1FBEDA3F2E93628F639830EEBD9DE9BD2D8B97F9AC86541E7632526E73079A8B35D239DF3E4906FBD777F06360B889DD2439929CC5DD41159A803E90434BB2F53BE0AE11A2918D242E71F30021590BBF30A0B5E0DD9B77314A068537EEF08F368438B9652A5AC6D9652051CDFB3D1B99709E9ACDDE504BBC4225921A250B7078A24A7F8E4EC8599642D0A4F38DEE1443D9273733E17252E646E1628D63021C50EAF2CF4C98A97E1D672628DC918B4B3498AEB43F2E6746091C39A68E060A36F9A2B968A38D3E6FBD380666FA72F13685C2E677F18624E476DD4C6C09596D284AB0477A59459AFCDB2035D29AFC1EFCCB303F12BE120A359D9378704707D7A60A9B2F5604BFC4E53D64B62F5029260D9554CBFB20ABA10CD2AFA5B8CC17D40C7BFB4C2AC0F535DA7C0C6E9F494A0EF3E486D5832F365560F3EB8276D4777192C1667FB2F391E0F5AC22779EECECD3442B288CF7DE7058B6ACD20D7E73687A712DD9DD6470903A288586F5BC235FCC297EDC0F8F6231BD7C6F7C0A0BD44ED7BC2CA6989ED575F526E928AF025E9B75D4A2045E43975708A6A56B91550B5E84C2A854D59E0F6FD160E95574DF61597D6B7C55FEB2780B75E31E3869276F9BDF97736CD31ADDF1E8A6F12A9BD31B31EE37BA1A694385EB79671B8CECCC22C21DC72CFCB06915320FA094061960C85B771FC32E26643FE4F2B1BD6551175E01DCED7E1BA41E068E837BC3F4C3A71B4EA9CD7063CE51A30FB85E0EB52AEA24C19F3298110AE60704B04D270C4F2C08A86383BC193ABF3DD329FBA77B789236D8242CC9AFE697C540BF75E915E63617FE52D77BB55006BC4EFD1D9E2CC42225E0C7A98F0DC0E4F536DACB6283ECCDF2BA22F3061AD243BC441A42C93ED408D047BA63BCE1442A9BB870599CED8B32DB56DCB3D3BA35F91684D5C797374A41196E58BEA2889EE8FBF1250E6107D7D2A2F6CDD6EEE2EAC843865C31617FA63C3E9E65560778E1EFBC34C0BB0A760B033EE6488FEB397B1F16FB1EEE49C4FCEFECAC60D69C0F8A5D14EDAF664A82F4A088A3A62DF97939853999DD17C7;
    SET @model = @model + 0xE315869ACD518B92C458F95D387B4FB2FDA699F7898B120AF865C16DE6671EB922E4DE660E73490989714C064DB10603754C1E882ED2C738CFD22D67D18BBA4F814566821542E969C95EFB800F708F0CA541B8A4145EBBEC09166F78BB8012DAF142262609BB1294826DAE66EA5019C74147F18CE53F7FEE47287F8759558071AD5968426CF43D37A310B6ACB5CAA987730A29697FEB95E379868E412FA3518C7919F933E465345D0E31AB4A90CBB228BE01F4D9F572B79CB63FDB0A098E63E0A6B9E1F528C195F0994D7B89D7939E4C59D172309D88C0482791F89958C42BF9B9ABBF1857FDE49E68589C621C4CACBFAC9E8EDD24FB4DEC69D0EE91747126399D917C8AB43638DD26BF4EBE8234F5C6994FC9B3145725F1B6574DD17338339711F9B6E77964B1C28EB65E2CC7A56C6F434D720771EFB09B3F4A66900BBBD9574F8984A49BD9D1377271907F2FD3EA4EE687B8282F618CFB9CC690D263E813498C93920040B02710E6BEF15FBB383C8702E8EBC193ACAFF02588DA4FCB8C4E1E67B73441D75834ED3CD7730822BCB3F4F0F153B2C8C56BAD71EFF3540E5D67B79863C6EAD93BFA425C729EAA93CF81744ABC008FA9277EFE5CA526E8E823422A07E11C35F7F0C27DF03409FF8E5FB65B90E34D001A8A16E33FA61AC6E9F01AE1BAF9B05CAFED9EFE261EA7E2345547FF95939AC80D71E3175F4B3C8F1B4EC4489E05D47CB5A0CC9B4613A21653682F29030EE3C16675CCD568DFEDBAC80DF1B59E996DAE8C689111699D7DF66C66B3CE0187A992D86F4B3461EA7C7994D2BEE585512585A9F66F5A8D2C7CD4B842086703F33F70D4843D8D1D426A130D1FD76902B3809A8BC142A8FA7959B1B5C7B163D6399A944DCE3939FE48D35878F902BB149F3F9D314E50FD6EF6F0DBC2EC87BED57B0993E9BCDAA1821B4F24C3B39FE92587B07D90D022F66DEFD9532A82650E3E0A0AFD14D252D3F7625735D1A37D6B559D7B48D52BA2EAC596D3A6F33D400B5E6E77598EDF49FA36624BD88B1D25D4C67A2A92C2D3CC1C0FE8ECE3CC7C9FE2B799F85BB0C71F8DA8BE83EA4738AF2297EC5DFDD1942E7E905A5CA650497C8786CF52A112428ACB92EF90314DF802151E231ECDA2F9644AF221DEED04249B4F8624DF85B0F8E152BCABBF98A4F4699D0E175C6417D8D4D720279FED48AFC24724A35D54DF4D761437B8ACD6233ACFD64555529E5D8CD40041041055997AB31BE1799E31298E50F5D382E39B9FEAEF22B25E62DBC4D5E0E9A82AF640BBB2ED2C417989F9C538896FEFF0E21653F94355DB4EEC1475993B6BD7A873580F6F381485653D63F7CC0B75F592E18D0E9B122B94EE78A744B4E62C4E8A9A55E6E094135E2B55C58E8C4F9E7AAB1BCE0154FBDD86DF0F19FC3AA09A905F4DF38B91C9FBE0896C551AC36E73869D74D59B33A6F3ADB759F40C1B7E3929E5C23E81899EF1865F1EACAB8F66547114155125A1D498EA695986EBFB2D39D71DD00DDB8FE6843FC4E90387246CBD3D9813BB0216C8DA7B406F5B7D3127599FDC72483607B7C624E13AD80E860BF4019C265D3F5F15831B61E4335CD922DF836D6178290C277E494B327D1B5C08ABBE551337B3D7C1E9660F1945860F84ABDF973E3A8FB17184613F64D9C37EE765AC96913B6E35D44AAA4606DF96ACA87AB1A288D4D182B582563EAAA208C97AB1E1C41553EAE606978D9AD9ADE16523C3E9ED621C03F3FD05C6BC7C1BE60FBEDDA347DC8B9328288E941BDDCFD205576FA1456167B4A47A0BBDE6309CDA92EA307B015DBC476948EF0C4F88D67BBCF174B1DD95CFD7396FB76EDD4105088305596EB17987F7163F83E59301FB786B112EA8C3271B8570B6BE883E16BAFFD5260EF7D0116B5AF6FD4E48E0302EA257DC0F8FE2C9CFC697E4FE60A7F5E41793EC81F003F48F41E2C05DFDB33EA9BF41EFBA85E5EF03FFE9C5BF9ACF0B7E7F51E5C1A8329E9E85BB708D535D794BD621A76B9AAD43456DA4F9491AEE8AFBAC1CC6C3FA834D38DF83A7E1FB0FC5F5F08A75F33108A10CF29D59C21952FA65906BA6F9D59447DE1053FD6A252DB9092094B67C363B5C3B4DF08ED8A0D385DDCF06B41EA1AB86B76C219DB0FBD9E06971F87C5AFC33DBBFCFF84ADC85CFD8B2CFD93ED864818D4A7199923DB36F52D4BF2D39BE9C8336BD07172E51BBC8222035D65C16063F5C63859DCEE2313122BFCF9C698A223A5C68D3644DDFBB7B4B104E080D79AB489972F55B98A73025618ADC373F1ABC2D80EDF07D8E38D78BAB0FC68CBD8D71059CCA4519F66EC9A73A11B91197FFC85209DD14E2B13DED7378CE0A759D4B72B1803979A83F91623E85F1A2AAA9A829585A359F4D47E473BC2D8C371B7E0B8B7B96E1FA53704FBE19CC33C97D1B0EAF71FD41C4E572023636E028415B48D82E704BC81D44F02EF3F0FAF65FB04218066FF81464E4DB3CC7BCDFE8C8324ACC85E7FFCCAA734F7E39062A9B4045FAE0478459F47B039347D83E4EE9511B2B8B1D6E70D8C572F2BB71EFAAC8D583F030FAD554EB51D8380C56D4B9B9906ACA1609BA2AA23790C13B8BB83477F5A709BA8B90C7EC89734D32875F8DAF4762529C6B918496F175C8CBE2F32EBDBEBDDB179C6536EC97ED77290C4DDDE797780D92F45E3C94E26C3024D58CCF20C310760C324A6A630699AA8B9D87CF85A49B414C782E0C53FFC1EE50015B3D7087AB1824FFC3DF02D8F0C179A76DE8E28D6EB82DF4C0274CB6BA9FC8673BCA504E5A42187F35CB46F488EA7927ABE4907C0C9AE9A7998E4789BB587EBC626BFC71385A102590655B58C3188F189F50B82DE4AD9418C4B1197C9F4CDE0AB955E6D6C8C5D7354AE4AD200CE2D80CC9867E93C1E1A6BC2D92CE7D87E11C1BBCDE9709DCEA91B7965540AE4DA5E81F5989144DA5280520C7A6E0A2D24EDE0EC8B3736CA4894E1AFD0847291FADA15B9DC6D0AD635B57F13ACF8AECAEFCF34F3F3665E6A4ED6E0130682BCEB975B468A3701104108E8D9075A8BC956A55EAD6CC783334B27B70EEBC7B3014DBB8A7C97B9996FAE69E42A2EA92B3BFA96347D065CA28A332E65471DC05A490AC1DB9E199654DCEF4B872CC69324C8E39A720F0BAC1BC960D3EED8C381BF7A8FA62BE6FDF4C5C0714DB49AB21C17A86BDDADF6EE37210F59A3976D17D363906862B5F1B246F21AC8002AD96662E4A17405DDAF5BD9FDA745798947D813A01FA4895771E79FBD516055AFC5799ABD5C1A3675147AFADD6CEA367F5D6ECB2780B17281E38B389DBE6F7C5B8F9C5160E7D4EA32847CE894E6852164E2E471FA99E6EDD5C3F3A353F2E2CDB58E9FC02A54E136699A3448A3D4E6E38F2F26F98168EFA793936FA0A2BBB1406350FD5BA2E6A5AAE85BA34E98C5EA38B3A7DED6D24C80E656732232C29616E02DBA17B5297DEDD96EF2B8294092C0CA94364742BFEAB603737AB5FF429E03D9624638F69BA5F17E305EFF36CBF2BCEF2F029811B8877F1C6CD0554D4743C404D639C2112EF10578FF379258BEB67F9862FD5D7C99EADEC1B373F2EC607E24D8A7393F88B04971541D21F2D3C408E2ECCAEDA7674D7EE0F8BB5AAAE48809F00C365D9ED6EB06E1C022CC79CE468394832B7BEEC729D61F2CB0BB5CCF53311DE517BF74D9F2A79B79EB2777ABA5FF5296DE1D53FA4C8E4CCF0FA5F0C268CE07901C737E9DFF5A9DDC7C3AED3FC763243172C5098AFEF07A4A89F979387159F4B2431AEF5B0DBC11A3F74CF70C325699397558FCE480FC3D88607AFC408003E8E6F205E5AA65538643CCF9B9378E71D7D969A55A25E1589919E45011FD5A593E8327DFB5CA2C18314F21DEFEF46C16DF5DD74D718A704E7655CA9768E49BA6EE3FC23029A76C48EC7643E7B94C75B5602A24EFD6B96DB55BFC7E80945D7F905CCE3D93DD947F20D3FF346F55783EEFB9CAE597A45FD9B0115781F83FB3F3C954FE11ED633438F7CAD5ED2D79F4D49E3820E12D2E8AB0DE963AF75EFB559BEC1B5001D7B69BEB1AB212D421CE9B5479EBC0D0B34ACEF724B7E35B9E405E6AC0EC2989B5DF07B7556B72C133B9BD7CEB65319163BF170F9D6FDBA9C31B2BA2047E678FEC6483E511B93E9521A2B8350CA4BF887F0995C0059DF229B2C756B0483BE906A5E7DB7211C4612AA616493F78FD4B4386B8A64F0EA5D34491A6D8937E97244F4E3F6FB71123D478020F7750392D0348394E26BE8A06EC1815C14C689531B7216614183C648D5DDEB8607F5DD5B2D19277CAD04E0647AAD3E2C6BFFAA9273072934EFB27CEBD5256E6AA2CE7EA14168EEA48142F7DADF26B8C600F38469D7FD6C968D086DE3FD96938EA8FE7D7941C64F68718828935DB119C610F3E8E1EE70A33CC27E17E745B942283D1D6C85C107983721C840542E728CF3709ED97892EB2D154D3AA3DF6FF03DE4012941D6794CCB2EF37C757CC0CD985E9D1B4872A52F6424EDF8F43996B67A711E4C2594BED114BC5D07207B863E6307D9A2F4154074882DFCB2B4EF18546D017F89CB7B5E32937A0BF8093E0736F52BB28493A329CF965702B656DFBECC6087108EBD92ECC9EF2AAFA6FC0E08BB2FF7F4888DE3C9B8D141496FACAE6F61B9D77310CF6EE1C31B0ECC098EB3F6F1A297B73198722F3FE3B03EC1D167F49EFC1812910F2FBFA68B0F60BE676B94613D4EDB0CA92E7CFEE6C9E38ED336CAA96F63382A28EE6FB3D0B58222F1B8B797E70D355BA7959218C743DB0607AF149B0F930FCE38B1460189C4075B114FCD876F636006FF6C25F6E29FAD62EDFD5342621CFFF4EE0C07B22B02C6F735C0BEBDF432A22AC98C3EEDF2EE0B75EE477EFAC189E2E8DC5E5649EBC5CD2A75DAFB97087FCC8C275E8CEF3EE679CE68721C42EBB72BB80A96E3DB7642E813D0B179DA2E411EC7AB29B9B98F79AA0F0B3313F261226BF34C37D52ED1A778CBB909451E362EC82AB8542B499B0177EDE25DEC3C0D19D2B332969AC8689718AB965932B86C6D50DD0F341D7B6A11EA44212CE1BCF91ED449439635796815E2C92D5CBC613227D893AC128C03343F9A39D3F00623F124D34B91E4F9BCA0845BF580DEAE90DB59B681E4F770879653A979DD7C33AFD4FC0EB27209FCFD0E3E295CDDD315D5B9C639BCB556256DF5B0AC23DB782455ACEBCA4E9B92B7C5DD5C21AB157405EFB170992E5F26C0F40AFC74F10B420FC93397B49125F4088E14E5A0EDC1B630FC665A45A47EFC858502A1D92735D547728E40BECEF44474BC97AC371074F1F3400EDD1D8EC7F879A039D5DF636C8A0813E7107EACBE06A40163DAE3BE19AEA9B77501A54DB465022DDE264375ACE76DB62F3EC4E903CFA8CDF7200100732D4114D885E9B380FABAFA6A497B051582738449BFCBF2F77B4874C269A22040550B70AB2CD86038C7B6AED0F6B64E382B6F6C4B002DDE7567390E6517693488054FF07B80EA0F0B1C2CBCBE7C1692751A2E8EAF9F8FAF9F8FCFADDABE8BF38A5511ADB88F77CE7D7640CEA2AF6AD018AB16DE42FC096B806504D7FF58D61A81142D21050BD163BC16A66D31CBD19764B761A24959275F9F19BDD1FC2A1A94D0213343C3D23984509C46702BF2E61EEA7FF028C669B0ABBE99D185D9CDFE2B876052FD6E46ECEC1E7628D0F58A436F4D3E055961;
    SET @model = @model + 0x4AF3924B2E3627749A46791647220D86D56753AA57E19A436C1BAE2D0DCCB76DF5E538444E1DE7BC4E6C99A0E42FBC4D1DD86E209D10D80A17DCA9F755792BF80AA8AA1566BC18C2B2C9E99381D18EF819CC38790B53F8B9B0CF5E302458E716B0A0791AFD96AD6BC2C529D4664823C4CBBA1046F7D93A68DB096B48C70621814998C67FE8B49835A0D67A9389E741301D997C48B382F3D90872F246906E0B1F5F6A48573428018C482445A60779457CC8E49730E243231FF10609DEC234D249DE6079D5CA80173DBD709871D0CC292EFC7DBECF497E49D864CAD2882D82802182A806818B23358CC9C64384E46D3C6208A73656909405A564A52F6DA92070D57D7897F66EB2A21910D8529AF0A539C633AD1D993CF369E6F89315D1CFF9869C12F1A8EEC9373BB2C7499D87495D82B6A8CC9F3F7AB8D0C710B3DAF3505018F3529FA03C9455E1A99A7FCEADBC05191FD2E06113BADF1726335242C8E61AA70C7BA4B4C77573EC394CF5A349C74F377B7C8DE29CEDF2D5EF81F98DA118F3C0B9415134DFCC6F50DCC0389396B5CC2CAB3BF23198658710FC6F402537BD14C5CD92B66E7E3450FE6E704F6BB7AC8D4650D787F801B9F7554CC5B2A3F25117BD0F7DF432232FFB670871A2DE21F6B6D523206AE184DA94BEE13DEC7176762F776CA9A46AE779175A9012B0165BC97B5DDE0F8A91127259FDE1B8A6983E829012519E03084BD33A7EA8098D95C7B228B95B2B3BF2C15BF659BBBCB37870E7514BF0EF365B8D821B42B6378228DBB16678269FA000187C3BF655ABBEEAAD83BAF5CA639EB39E69BC9EB871495A9B6BA62B64DF540C3DCE470C3AD2695164EBB8DE77677AD36F50282DDC90FD1D71FFA0805897874F9CAE17315A6A09049F42D8D8E66D8769F5888A06FEF584A3A3B655138656D93EE7E670B0EEA2525620E51A5CE2044BBCBA2CFEB14F12B86D1F266CC90D9198BF9C704D6966ED35984E65EC0AC6DED618DFD1D48484274B135A4B34B440483F76C63135579BBA0173B07645C2D5E035155F36AFC92DD2EC4251BD583E22BB402AC33750F676AF28389ABD26E2C9EA35B5251A5D28A8179B93473EF8BC1CEAFB3E429966A5F93908F69E3020E6E814437A9EFC63487889AEA223BE17AFC1B763E56E8221ECFD222B1C1D010878B23C505AA2A9B9027AB12D79B908364B94A18086B4B77547C5D1E614214FB6A7282ED107A4023BFB025E2AD7150E481E4A99370C61597FA02034FC82A5E7E8198484079F18B0B544AF1008EB2536D4652D5481A105B38F0A4D010D37C337543CC58386DC12CD2E16D58BE5E1885F657502626F717C89C0B19B03054F96C6A416D9B9B9227AB1303970975B9880D85B18D01D2D8C2978B23026B5440BF34574B630DC430FDA92C4F292B4149C5E59618E8669328E6AC6A43CD8BCC7919B178E6378BE9CCE86AFB2EB05BDC483AA247E7D68BD7C7D1C950F89390FE71D250F2EC1E16F9923BB4C6A7F0EA29CDAB190EE8EB1B0391EC3D73736CD136421AB922FE1541AA9D241342958E63FE3594CAB45430F8B234E5EAB8E98B161ADD9367340C32470EEBEA8D4CBB82E59DD2FB1F4C60A792247C48D3946B98E8E8F38A764F6103C4FA08DD19C0E72286DEB1CE0E64E47218FEF746D638E81AFA33362CCEB1A59B8D3C9B4319AD3E5282149F814AB732DF4F11D8F6ACE31DED194468C7874330B773FB946467340C5C69F146D7C875BCCA6A18CC1853B96ED9E62737D101A29C33845390BD2DE4FAC7F69FF5D343FD41949AFB20825458787D3296C43A20F522603BB5D8448F50BB82B19DE8605AA405EBFBAC127DD11CAE17A7CBCCEB322BB2BDF609837AB7F2755B1E70EE60A122ADC41A6CE4FD9034A7F7DFDC377DFFFF0FAD5691287055EFA2577AF5F7DDD2669F1F37A5FE0B275699A9544FA5F5FDF97E5EEE7939382345ABCD9B64DC123D79330CA4E80D69F4FBEFFFE0445DB1316BD26AB45E5BBFF6CA81445D4DB68A32E2637691E36E4196A515E6EF143E8C195E15FFE8E060ED138CA4774F74AB44CFDE58445FC85334FC08CC05FEDDDCEF7083C202489714B9C75117A5A8408CBAF5F61D70B6F13D4BADF899C3C91879ADFC35DF247BC320FE160F12AFCFA01A59BF2FED7D7DF7FF71D4DBBCCF79AA4218AEECB75431B5FAFAD4A3F18F25925CE0A70DA74192D1DBE6A5265E64A2887077001BE6ADDB390A1608448113E22272A28CFB35C65408505E92BCCF2CEB0DB3535DEA5F7E80FB653B459DAAA366E63738390AC710EE8D96D9C20170AED24D60E3DDB9749963D387190E5910B3EFABA46890B0152F18B942070D2448A607471B205CE6F5678B046E0C131B1557CD021D6F141A8B3920F6AB5B57C902256F3C2536D3DC798402CE748A3B29A2311CA628E941A6B3992A92CE5CA4B6325F7D04B0CE54CA6B695331DDA5CCEC45A8B3953AA8DE6CE51131BDD06BC2A2EBAD1A863A21B113A1E3A8EE14D2C742353C7413722EDC33F6ADAC62EDE7EBE848C805F7F7DFDFF109C9F5F5DFE575394FB3F5E5DE7B0A8FCF9D577AFFEA771D3D5933EC7F507EF95A0C9EA417B728D67D42F641A4D8CC75B59FE1FDBF0EBFF69BADA22A5CF7C1022A6DCEFA22AFF8DDB1230FC03D70B0923CAB59D780BD7E4DD111408C138A2E9B30E25FCA2384CD6B097235D16FE68BCAC6F6ABE902321F31ECDA08B7AB60E2720204437A8B9D13EC130678747C38527680D36D96C425D87E9D27EF36C0D24CAD1A6392A3635D190860B4FD9DD1D7E55D5BE9831E76848C1859F3DA910E8C0CE80800B3711823C76E5B6D97336E3A487ECC2C5BFB2DBFA7983391334AE3E0FDA23625D828A24BD781903237FB755ACE9CBE2731AFF7B0FDAFE046AC48A35D999359A7A9CB70E75D4F5D8BAFE5B76FB89BCE83A6A7A644D7F80D1232D10FEF503AC15D94C3D873DC3360FD849A58EE682C56095F5FD7F708C63BA60EAB7E19BC5EF8C59D47618CA595E889B140F7B5F0B940577F26B3249FC50CFCA8E41754C7DE312BDE83ABF69F2121C953DB273D77581BE01DF1E458567D592F63AFF4816B4477F1DD35FAB7B6BB8324A75416B7A6DEF899831D1EB5D8CDFC89BEE79E3CA39B037B4DD39EF1CE37F58EF7B50B86E3B1E63ECBEEBB45C5DA623370FCDA71FDA1E47DCECBA51D60BE9DD9DF12DF7D0F52FF4E05DECD373C945513D258A6E4EAA55D9618A3AB086BB36440C4E8BCC54842F009EC331C4F38B593EE27D4CFE6196F636284609E0165B701F16F70EEB33CEB2659DEDE41384BF98DF4A84923850C32ADE3111D9D7A5C71C15E406B28AF45F7FB4274D32454BA9FFF0E38FC67A4139C97DA69C9459D086B24838673638CA266BB21DFAA60E761DB985313453869BE001A918FEC986EC6398EC15677FF84EB6E9F152D15EA68BD03ADE8609BEF30D7F15E4F2F6F77F85280537EDE1F34FC6FD1DD7E543E9FA59D1274D79FEF73EACC3A339DF5AF79C8B002EBA03C91239DD776C62A8C98C5E2B1673B7F32895FEF417CB6BE35677BBB587DCB7F86AF48BB90C715B4933FA5C0E17C47D07731498AE4072F0224B5FD486774E44F2B29309ABBB8D9F9B29B8D8B0CD317B8536C66C153B019447C517B05FC85AA8AED06AB38AA5719D2E921183599E67D0B84E4C6CF27077CF9D5D8EB5EFC3ED3A79E9BC3102F57FC71A3AB0FFBFA0F39B29374A4173DCDC9107ABBCBAD2340A2C37C1587CA7DE3B57CF1104B39C8C11B6E1ACC51E6B08AB1D119EAC86097960F68266324483DB5A325B0B50F8D50F4DCA22A7937201B31DEDD178FD7EBC537DEC4F8D231D8F7F463DFEC12B1084A2DB70FDF052961DA0C974E365B1504212272F84667C51B1C005CF3DB48C924FE1EDCB79850CC9172C945C61CDFF60665D59C4C64D5ACC313CE513BC66AABDE585F8C9D82BC2899628FC8767363DA0421B31CCE0DB4FC5CB093460ABB268EAFB717350E81D20A53850C0092C9CDBE5AD33DC2559684E0B538037B43043844D3A77DE5E7444AB9D12FC11FCE8E9E5ECF93D54D258E8BBC3749BE6D466C36FC40A78EEB371303D4DC389A94636599770F12630FA9797E34353EE9CB5DDF043986EF6F870E165E830A9C5B1B9C5DFA11E7A4FD47F3EF0B2AC3F610FC253F3025F768683CBF50BBAC897D7E258382D85BABCFB9F4B9C357999FB99796CE3ADC703275B159EA3BB388D5F508F8F6258C13CA21CB99FD3C04D1E88027770F90FCA52E0649A2E578C48EA8B9A9A6BEA8B17B2ED60E4A8D74FE022C54BB9538185B1B94F51E3B945657F3D6479DB44D855602BFAC585B5363FB5E3D1C5B7163ACE5ECE99E31A9FE08E7E87115E7F3FA0E82241783FB1388361AB2009AA5F8A12B140448B85B72EF083BFFCBE7DF51F53548C7F628E155EBC9C41C26234BE8F4B92E6812007781E405E5FEADE0CD17A8A58F9B3759A2316DF294D5717016C56C63D6C173E2AB5FB36968F2B472D55ABA7692A0E7F18EFA2D1A046EBC1F664AC4489194CAF3EC26DC1342A02D8CCDA5137EFADCE074935F61C81F50AF9AB51D3DCAB555EB7B07219B723CC5DCB60B4AFDF25DB1F6086B8FE04A91C627879B5C6738A5578CA67DE748DE62399A145E32DA65B6A3EF224D2BCF916D1A5F536BF609B9AD29C111E0DA7548E85051304C9A555D22DAB61D7BCF51EB253BA51AA1CA86192D116D36913BFAE1D64B8874FB05CDA6D8A6099B55B618D920E9274ED97B214AC03D5D84BEA7312915ECAF63A123E55F7A9B31796DDAA1D02C6D65B9D8825DDAC9E0BA8E3F852B6CB8BF11D0E86AA97B4DD4246DD3115862F0BBCB0D76A31E79D8DFB3B018B79438536C200FE397F2937AFEF003CE01C8AC832BDE811C63597E9C35AD34A05DAC678072D35299F1A267E279943BEE5DDC87ADF08F61092C8F75BBA86A82F9EBEF7C61337638CDD2327C83FB3D9EB6DCC68C53075B50E972D3BBA13BCC3AA38E69A1FFBC8E30B94137A39110657C9F5A6E41F2D5ECA584EB4389B1C5079DDA68C4A8536C6658A15903EBA8A3757610C3C7ADEDDF42EDE906CD12F66C3064B14FCCB571A2292B20B4A7543FD6CF7AB503431A85C59DEE3CA39051A649C687EA532A0FD5FC669CF525C600A8A5405B7CF64B5E0AFD257FDEC6BD42B26D92E4EB2F23CD9CD94A27824E72452E1ABD3CED954195A6EB7FD925DB0CBE096834DA68B1EB2D3710E10CAF75667FF14AA2B07D66F017AC82E5CB489442D4BB8B1F85E78B1CCABC5E2BB1DF0A4303A56151E01CDEAD1028F860B4F905CF2160EF11E4C524BEA1F0A24BBD3F5B1A080A5EA6E484C7A2987036C74F67121D14F7119937CCFA6E33F3CDA2CBF8D4CE79CADE6DD2EB8A7F2F9BA152EDDD815306CF0DCAE89D43315784D0057969A64BCF05CA60C13874B3722BADEE6FEE53DBCEF8B54ABB1BF58D4688505405AD6D53BBDD77FADB4F2FFB7F775CF91E3469EFF8AC38F17176ECF79EDB887D98B504BDD63EDB6568AD68C3BFCC4605541122D56B1966449ADB9B8FFFD12E04701440204488004D97A985117910032133F24BE33E90B5A78C051B8AF017BAD68BB1F6212BE63BCF9B8785CCFDAA1DB8347211BA62D55E7AF3AF88838C6930609AA1A75BB850528D97DADA7962BDF0CF6B0AAEE6AF0FD65ECC029E6D7D36AEE027416DECB;
    SET @model = @model + 0x9C5E86BAB351C08430E7421C381A88599BEDC7869037DFE93FAF9DBFD0A5F36AFCA7885B09D38C62F725C45FCB3E666B999E6CB23274F33120FE0B39BC2479761818FD5DCC3DC6803C24395C362908394471E969CE7C97BD92FCE278FC74E67A25D8C45B7199181D66677EC0D0717D26CAB41357B9BC5C944727E3EF3BBE4ED579BD5B8D972A65E4BA099688F496C77A2E86B24B16C3BC65582BF21ABCDAAF66AECCDE28EC4C82ED0DF0276CB25BF9938731D7BD0DBAAE5E56DCA5A7C7642DA6FCC884E95B270D9863FB98B7BBD8F8B63EABCA0E3478C0FB66DA081DB2796A77EC79BFFCE3F5F20F37B11873C123D9ADF1DA4B335318C30F57C6FB551C7F5771065FDC7272692B4DA8AB0B18F4A3AA430FEB4D782963F8FA7E4C62F0775092AD3AFCAD2BBBBDAAA96EA8E69AEEF70FE96E4D3E2F210E0414AC70F21B2A18E87354A6ED489A9E1B5B3FB908DF10A967CAEFD8F08A8D6DA565FA44D5E601ACD91DA3AAE8A1C176C5ECE3EE961DCA38111DE50EBBA53508C9E75789C32E0248D8B1C576A8E0632FA4A18DE91C6FD0A44C2A60DCF1593A7859C1E71DEB1E68E8ABE271316DC37B3278C73A0FED349F9A165ECB51638B58DF77B93825AEE8065CDBDB26D89A172CF80D212C86E8BB11E71FFA319D0C596CB4397DD88FDB430A43FE88160B71160957CD4B074F4CE5361B755178FA2DE06B981BE6D5960C5C4661BEC5DF5D3D78F56E2DE91DD667F40025FE21A2E604A8FF5539035C8CD6AFF7C72C2FD71336363F1DE81B9B1C0A8B4EE576F4C842CBA30153A8B7ABBE024D9F11817FF4038D477B24E6A1325525155B1A8F6CE7A0A0E7E4787451D0430CB3D951E5246778D23053B1BBC28AF8651C6BDBEC9106CF7921D12EDB165550E15105923CCFF2BEB986BFEE3F5B70DE4DF2E8A5FF73CD1DC9B5194CE2C502D0A8BD0E7C9B0D0F23DCCFDF4FFEC208C8005A0F72EAF84F287E4C8670C9B136B40E56A6BE9DD437AD0DE3191403B71E4DB97681FE71913FA37AD54887E3917740BAB11A4CDA79F475785EB103CF129022465D228047F755F8960127695CDE91671AEDF26BC4118B54C6D86007833CF3B4191D047A18F082AFC938AA3DCE9D6C50B01B5D67FDE90FFFEFFF0E7ACAB07BA35B7CB96D9C7945514342D6239DA72CE3ED137B6633BA2CD8E17B1E5F0AE585F680D105354796A30B825B5847987F53F7C17052002F4BF7C508470A05958F299CCDBF4745C4F11B47DEE95C9D267EC9B2E7D3F17D9364DA4D922FCC9CBF6B7D5AADAFCB877E33BF462FA6588CA75C39BA9544779EFA6F031CBE8F9CA6639CFE79CAB5290DC4F00D5A2FDFC7F9F35ABCF55AB5C9E8951A73F7CFAF361C6C815621044E4ECADAD259C5F6C476E4C8FE0897AAB3DCC10E24DD0C85CBC865923A13B87FA3EFAFAE6DE94DE5B2F6FDC6A1E7FB024CCB7D57F10679C5FE9D7477BDAC3D5EC1E345E817237C5DFD0B7AD3061671CFFE2FD457CFF62F9967BBCBF8186FD713A2BC38C4C7E20920E7E2508A5ABD13B42A35C831042F7D186BA198509CCDDC8107EE3D7553C8F9E2FEE97F8356E83CF8DFFFF8B72166FAB4F75DFEB1DDF771EC72083C8AD39095FEF88F5FA09351725F151CE3378A94B7EC143D6691EFE68003D8F2544CFA0E95371D57A0CCB7D5CCF7E8D842FBF5C05DB8267BB4A35B266C42FE14174F4EF7F3FB5CCD8CDB2FE74BF7F16C5AE563722CDF55B93E3886220E30EB706CE51E60A3F69413038EED75B149585086CA696D31C4EE98ED6D00BAC75765B4390F6F16216E65C956BB633633C5806A2E961B62471FB8D9D06736FA0E2FFFF66FF647F7EC2AD2A07B3B63460BBA4BF03E624C3E6294791C659B7FC182C283E91DB77335E6D8EC7D289CD1FCC35E40E978507C37A6BDC6F4372ADF5742EB5BDD6D52269517BF4F75D1F5C8AFB0D7838A34F32835B070F894643BC7658F002BC268F63AFED6282B64F46D51D87E3B1D0F30CC3D9C0A61FFA03F5C4E18374559D7A61324EA9F91B9405E5BD7AEF00CDDEFADB0BE66432D7A73D82517D75AF7FFE560BE54EDE21611EC44D11B5763161C4D516CEF1BAEC03C3B2B0BA2A70E2F8A9E2FBD9076B07C1B23A25743C86465ABB6B8EE144E8C7749E27DE1A15C76C9C97DB1E4FB161CABB82FF748FD311F3368740F8567A732850B343E4A3E10B014C443C9C0F0D143B16DEFF75636D978287AFF97BFFDB53DBDF380EADDA38F36AC9655EECB753ABF18B866361D055D44841FBCA961CAA48BAD8DB1CD6C3F4723F925BDA0B9BAB999E9DAC8A6CCC110AAF3B35BE5328222AE7876259E2E199DCE00B9FA07ED428CE1FFCFBD2F5546AD2607CDBEC7C8D3638B4C9F4CD8DEA474C2FB5FFEE7C81B99D8AE22A5DD698F32CCAEC23773F891E534CB8AE2B4D927A530AE0DB90503CBF89CAE2A94C51ADC1CB70D90751397DBA7B5B8F7092698C57BC8EE9042767B0D03FD690F677217BB5D4E56E30A25AEA57175F9BEFF4EB7AD5FAD15F93D6183AB6F9F5A9FBE43898747F21E6988EE81A84E735D6ABC4248CA29FC4755B7B380CF74170826407E9B2DCF4EC7E2328F5F53F0B3F4903CAE298068FD5EDE5190E2C3363DED888711F5FAF140BD95B0AE135AA7B15F2054D13222BA7EEF8DA93D4A6B2B3BD2AECE5AA3FAD58213C8B267C287B27052D81E1E53839FC3A143F7D0B0EB46BA7B4ACA7121E06D3A82D94B68AA181B9ECCDD4DC24EFB659A50DFF6C7232C9AE21505E8DB32B9E8DE4A23D8C0117DF4AEDE849E266F0FE42A87ED1976A6BF1E7B064DC336774E7434D8BC95A4506F16D96C62319FBC82E38381E5392BC8CFA5C611072FA11E8C9C91BEC68B2B2F097905A8C33B577A9952B7376AD67FDE0EDBF18580D9029ED843E103DC517973531EF52BEEA4BCF7AE63DA75F2C7F5043CA561043671E1661A49BE83FEA33DDBD61FFE9816F41B5D5FD9E2B0CAE5C1C90C14BC92B6CE4045BE77FB6EABEB436C02B5BE7185D00D771A9F6EE764B652150717FB099D4DB92C3176C360E333BE7150E6B2CCC66386A362DF872FC31E7A476F0F5207FA193845DE4207594B18622A17BB0B608F023E2F7DF95D29C6B54B4FBE60F71C7A7469CB2073077EE91EB27CBF36DC38F5F535E03DD9F1B449A9EBF4DCF54335E6D884EC93D3DEBD3392C688ACE5D459B01AE351E02116FD0000E0EF2C4D2D8E987B5C90B51CC6B68210F0C4527A1ED5DE4F991D0E8563FD25CB9EB65D3D96AD77A787FA4016727B58338A0326ABED3D5C8E6FEF988D09B8A71B63A3EDC0DAEF1846F5FEE16B523EC9AB2017CFF1023042888CD6C3A089BE1C5C96CEB39444131E7555BDE544C52FC9E7347B5DDBBC1E2E2CBF0E89EA5A650B7315A865CEF7029007CB3A31F23EF15FEAC49F83E6FB0A60B4F11BD3E6D469F1D8F9FEF0C67F9FFB0531F79B0F7EEF333E7D67F9787D055E9536593C47403B2F3D63D7C8B3C2819C5E3B2FC0C7F3904D0E3EEF2206F18FD7DF1A9657024DACF996094DDB967C9F8405D27BEB77D2F60CB41947BDC1446CB3B9D38C735E5F5BB41FAF2B9F7CEBF209B1BE7150EBD861DCC3FE1F6588BD67CF207E85403FAB0916C5DE75D0D0453E2FB4557A5BCD5C19DC6554A01AE7558953FE80BB9A62EE51CBBDFA8471080F4D4E0F83CB3DB40F7B9CFF159CF61E93818F0983EC74302DAA2E190E099FCC65A6D71E2BD544F59B7FD79B1058051E59F6B8FDDEC2692D283AB167F0231DB52AD0E9E43666F55C5917B6CA9B3F0AECC4E8119C76D32BC2E363B93E807F9F11FDA1937DD4F268B21BBBE6FD8C6EF8DD51C79AEFEBD7E6551E7D5F74288679D1910A183749AEB74B070CF67CDE51DE7C4AB21F1C8F9ECB3B6E459FB2BBF8D479A8BD26C4DC63F8A02F87ECEBAF72F99872B57DF71E345D7C8616FF46C873FA760FBCACC53B5201A20D99C554D9461983E69D213B1581F71B63DCA8CACF7D9D3E421EE44E8F8EF3F4D9E8F8A25E12AAEF5DC48A1C5D9AF3B7DB4D816DC03E372FC221ACD4DB3E3B817BEEE4F03C5EEC2DB8218C0F6F8E4AA3F16F216A172B0CAE64468F277088E2BED83DD96F607232BADC57305C700D63C77533D7BB41ADB57C7F00FEFE00FCFD059D55E7F915C210DCB0AE5E3C25C7F5749AA50380868718C07F9DCDC782F29734DBC429C54BC142E8919764BB36E7326C62C2C53519F0E2BF2A223944C727081231B620188E4FDFC716B27D829D0E1265C5D88292F145C4875D9E25BBB1C580D730076DB483A84FE38A791F6406988E95198D23F81EA267512C0C8A8BE7FFCC883B2B0D822BA6854B6F076E0A8B774FD9366A8BA4AD003D65E7A36CF015121F92DFDDFA7C70CCB227668B2D04193E5167FF301831CF887ED8D7D4E34BA09C2E58E9EE8D7791909ADC0A15D3E8C4D1EE9457BE0961299E1D76C5B87D9B1D715B62017E5360EF9BAED39C967BCC8AD63BE9D88D1BB85A93BEB92AEC94B3284EAE4A7B9F2B982E4853B22765FEB6AADB6C52089291718D7CDE12BA03B85F66FBFD7A6E7A6C6B695CF8854BC1FFFF493C4837EDCC5CD671F7840E1439609BC61FA11FC19C0F7A58D7661C75EC369F51A46777036A66B946555CBB1F1B6D078AA3DA0DF4A8E7B1746D963C93F77DC077887982D83F6330C7F506E2FA8E6B82DB4374B4E5961C630765B810282B9FB88073EF1B77FE26E3554F65C15CD6D751E9CAB3BB801FB6EA8C1D9492C298EBA01857C7F66FACE521D40D34FD80AED2C9FE63769955BBC8F2F2ACBB52DE3AAF71ACD2DCBC8FA438B22F8A22DB264CFCBA260AEAE8B2BA0946BF7450FDE9B0FBC3D72C6561BECF34352FF7247DF893F0FDE69496098D660375FFFB1FFFFCA73FFD24497A2E91562D14557D10CBF81F5201D09B085DE427318DE15694790CCD2B773D08600653C314E1BE436BD851A952DB52BB2957E44877F80F252F9A493DCD1D3C76711AAFB42DBB6337FAF4F0F307AEB50D4000F5C479896CAF892DC69175DB8E4F0A16091D464302C3AE656B6628FC47B6F9352953A205424BD46DB87342D020C0859C1902FFCA36F078B44C6736065F600BE45010DA185F20D4044C96EB2F4A447039844614BE8B6DF95357233FDF1EAEE098A5247FB86071A1C16CC7C536DEC9C3250C6F3B1D8E24FE256021145E90C6CB3F11D064D14C2A4EAB5CE7A73701814FEE3EB676E387C09AB195990D64EDBC7CBEB1ED263EC051C24838190C6534EF94C3D9540DCFE432A96B5F297AE6E6BE7D7800A47EC9D0C0A1628B7548BB6DD74D0E7A72A3137BE6294EC6588BD28C0B793A1F3EE8D345729B039B2F20A87A7ED3A5E3DB524A0B161A5A6967C6454179A3CF898E35773323A3BE0E6C603844CA6E53765283361B1A996746C789798908C468D0FF5DD23DCAFC4DB35FC6D26FF3AFE4B10B0B292DE07D3391D3B0F6CE186FD464E48CBBF9500121319A50249D538270D72E6A9E058E74648B9ECC6A040B7F29432F4266870BB8A05DF951896E8F24D78F548CEE4CC6B77137C9CA1C7559E99E0E7412BD60A623C004E89104339AFA361C06049CF1F66901F898CAA60C42C5BC96E4E277F0AF70712578638A5412B86A561D5E3086C411092530C0E4D09343FB261D3B3461129AD4AB728935957181377DE08E310387C2F49F483C360E3F0D81809BF6E32453A0;
    SET @model = @model + 0x33BF1217CD673FB36A54399E4CD25918A3493590CF7C06C0A1E8B67ECF16E60C7A2EF84C369AD941A7797C98CF0B9DFBDAEBEC45F5EA92040B9D9A51093BEDF7C583A791C4A4BAFA912C89665E589DD9BEC97671CA5684EC1092A6349FB4A35A4BD46DD873C2D41813455121AE4BE56DECC3D5E81D871DF98C87C37D9D2F5454A2DD6C9CB1F9E1206963AAE647241FF579F681F68EBDB9C4260A63E64AAB1B782D6753130FBF0C567935EB9E15559FC1073BAC7EBF92B8C80E9C915B04B210E625A6509A95200E93CD187DF3C28E90DD26DE3E2F086B35C732C0DA84B5A0AA116861500AF6E86F4EF84CB9FEB402CECCEBCE2778994452E6499D1E1BD7BF95F0A15EEB1A1ABE0585EFD38049E45CC45337CD0BA47899A74056472823AB54E5991D5FC02FBC377C653BF43A31DCB4AF5FC49D65C178E253FD8C830360E006799C6836D8A317ECC0773C18978050087FBFE9D68D4D3ADFC2EDB71F086DA89E4242D973DDA00160EB4BE3D06A0D26AE114681BA73F2FA8C5C2BDB62AD5C8B445C14FEFD1CD6CCAAC65D39E8ACDA7D1EB409EEF6660159EBB61A365B589B2F68C920F12EF1D3495DC3B241166B110B07196738FFDDE66DA8A43B3E48AAD57DC270C0234A112C84F2A6E102C250B05B6361A06BAA4DB261809A77A78CF27CFB0AFE8F8A88FD0916461593127E9ACF8B074E2D88D1D5304A1A0464E83FB503D7157948682860A4E7F349AB465147D8F0F0D486A19A0D4EF5C4717978B25C012C1A5136B3FB79215573FA6BBC59E4E14FC537B65BD0A4ACE8E0A7166949C73E35AEE08FAA1376D025527631D649FD4190A6D15E28782BE3CD8C58039D3F17D12538AF2CE89742BDDF4E29C9EE130DA972280B2E87D0AE6A2ABB07888C2FB9685FB32735DF5360A692CCC83851C698E7C9623ED0FC3D0147A78FBA87861F730887D859C9B5DFAC80F0F7447CA5C87E7B8140C3DF040D4E85307A5FC1C2465D5FCDD8CE5BEDCB09E9C504F252229806BE9CE8F58269EB52E1666E5C337F28981F94705B199369E686AE9D9ECCDAD63B162345D9D4550815A18D9A4F8136F41522D0BCED5CA978DE666EBD2D1DFBBCA3A16ED106FA439BAED5A7748366DAEE92CEE78540A69EC4D7EE560E8FF76F1041602FB49994162802BA7C060484AC98B7E58FF47643A9F5024E63B2C92EC0B9AFA1F6FB96C380DAFBACEFF9DABDF2EF5ABDEA3B159338C9955FE209DF57E02ED7FC0D1E3B579DB5D3173D2F8907B45930BDDEB63526EAF7CD53DED9DAFD739292C6C950C3DE3FE2F444A2CF0949D537B3F97C8C520A0DA3A09864BB58299592C30E95170CE21A99008D6A414D2A7FA0ACCEB747A846E86FB9FA908CA609362A4F7F68EC49BA0A11694D70DAD946C0D338448533DA4DD3DAA6A31C6DD7D946B86F64131549A971EE9E941D8FEEECC324C6E2DB39242FAB9AFDF6E3FC5D52811F4C50098C663EC0CFBC9DFDB5CBA95DBB04D3D94D353E516707B5CED7D9EB5368BAC6FF47425EFF38A2757CDD6498F83CDAB4D9A63B797E4ACAD9AF29E803DC8967F8F226179ABEA05B09936D7F59A08254ACCD1DFFAEC6C76F5E278253B7FE44D3418BD69E75A67F991D93342BAFD263E504FD42FFA009E82EE4C720DC574B87E842E59D13F14E9A9FE3CE96F3497CA28B22199D7EA6C768EE474B5D8CDC65D00A6F3A8CD4141D8C345F9787114CE2B03072641CCE8E11B8A80936E451EF2E9F515644486BD6094340426BC78AACBE7BBA18C3313D1D3E9844E697DDC280C58CA114060064D981136C713277BC84CE10F395404022B293D91FD7A6BED6B1B38F512E9BDBEB58B5ADF2445B6A1102825B919DF22D910FA190816BBB85834AB213F260E3184AB7B0B98F4E9640674379CD23BBCF1F1EC4F4A1607075CBD1617474EB80D8645161C6406CDEF030C0F3D7136C104DBA1EAB2BED96557D5BFEFAAB116561EBAEB3993969F6722DDA6E09AB72E3869A694D9E9FD28006A07B728073C62AB267BCD1BCA9960885F360297161B8D1AB211C0015673EA394323A3B92EE4B58C1661F61F2FEE9F092E4D961AF5BCADF65AF104AF678E46985CBD158FA102CB56C6160E212FD5CA046A4980E5067E98CD67C671E03C15238A136D56CA951B5E2B09B1A3997B39984614CEA2BAEEC898DAD72812FB78B2F3B43322FB836D9FCD0625C7757AC7D67A78A852E729EDA4339047928C758A50AC22997FE939FC8E2321B1DAF8471348BE3F14B5294D7F098EFB743F2DF2772BDB345E6F5CE0495D7BBF523F27AB70834A6D0E011DC25DD4727D6E480CB40A1B9C8F39D90113BCBC9CF70A406750CA48228DEF7DFEDE6EAEC66BB9F1FB0BD0CF9807249909CF8E8D201288338C7D4C3923EA8D15D1356B44593CD009C2DE9DAF189AA327488B2074C21DC63D6C334CCB3F725A173E2537907D09CF7885E0BCB904EE48204E18C6775C39117DEC15D25CBF54DB60366EABFBD66B026C32C5F9334FDDA5BCD9498EED524620A9C008B16D5EE594B0705BB056FF88400BA19B7772C7017E0AECE75E5CFEE2E3D3D268748FCD96F03056AD4148A143380B38F4594CCAF7D54EB780A33695D7B9C4405CB131D2B948488DC25DBCFE0203AA735B58667784615CA2AC9F732AAFF9AACAA79520C9A7CF2E0E54B5D8A12626DBA576CA994E2DFF635F299A1AA6AC37096C70DAA966BE9C2C0DF6CB6CD0E7EA119B5B333C294FA7B4CC9A7EF255DC96B2EF4DCDFB19C22B1B03583120CB66F3C8B4A9089447EB66530B126B6758298669E1BA15D49C36EA098D31EEF716A978EF4A4B435816C8E23BB61F80AE7A84E8096B721752248B9BC4C3DF320698DABC047CAFB50BD490669D326F23B390A70F33AA354022D4C07C721A26C86DB03D6200BE6AE40C3F90D2134FA49747B489303A97FA923BE085442BC173165361062BC69E9FC4495516B733A50DA54BFAF611024360399C68D84D60A277336080B6A3E770D3B3679FD86055EB1B200AD7DD0E2F2B4591028A0644356A55C413DF5F8DD58C3049ACEA2F1621A1D6A1D8F5115D636248C41912F242F1895C9B1019757CAAAC7824CBE12ECE955181406B71CAB611C34F058BCD287EE947320C13CD5442B41DB74E1400762AC8E0E1A12B0B87F5BDA384AFE25CB9E4FC79EF6E7095782344EA470D19670CD1C9C41FB121F1E4FE0EF5509B896806FF2F3C7450209173A28D0A4358B618105A2EBA636B6A9CEA06FE48668253609535258D0620C8604AC2668EA6FA383A6FADD2C9359EE01DD3A02B1AAE5320ECB1A9215BBEF89D2EAB8B1278364280670C228B1032D601334362454BAB07DE10F97F399AC45DAAAFF246FAF59BE8B9472B86CE2C90C552D550F7B2DD544666B1E583652DA2E24030429FCFD2689C201A149E79BBDFDF6034311D55B88F87BAE1B3A20ECD1F1E41B9C6FE6FB387F5ED2FA4160BC077E1DDA950DCCA2748B19A56F600E49F76716F9F2A0661E63A64D5ADD7B8346B2C51DB8574E4F2F7302DE7C696FB98A93F4CD81B1B3713FDBA95DED8056225C83B9C2455B8CADFA8DE29EF24D4D07738C913D063F58624C63B0C3E9D6803A54B2F0415707D9B889CBEDD3B4A161F99AB1782575C2F283C20AF22C2522AC880BEF7EFBBDD8A6391136874F7F6BA0CDECC55FC0D81C21AEE6B23D9307BBB2B33D7347BC12703151B8AB99113155A0AB41789837CAD5A7EFB0AE3B3C927042C9A01C09A52B28D6144006177101A3CE2FE400BB5929C7F7AC6092D9118AC692D7042344BE0560E8F640AEF2E485B0455FD0EBF32EA79DA76CDDC445AFC42571C25F7E9F595EC87E8F826105ACD6B4CFA3926A0120CB1FA30CFE8327B9EAB75F40243662FE683985861CDD67DACD273F4F4FF3491E9CD63298D444157D7D35572B9FCA146ED733E3B70C5382332C024845B36C53A2902A7C53D2444385720E645B6679D4FE4B1F27F60E0E5E1FB27C7F269742C5222493E05092098D62ABE4CA659C59590513A05196D0F0E95F8D80D9C11848B4E2A604B4D87545276EA55A4C5462D970E1320C6DCFF5DB26D3E69EC51A1D69AE883E899F1D61E1EC53A21CE1466FBDFB94B8880BD863C2F1749926F053FBEA589C499CE9D5132E8E66D0883712605E66500A3D8506B22DE373E6A7C638D4DC0E90CB83D2C4039E3D76021AF4EE9FE27CF2133AAF332E5922148D18D96A2E9468845CD0008A607316D3161AA2E63072039114B6A5639F76DF92F2C9FB35EF50B134D5CEE9481C15ACA5A25768AA28848DD45399EDE141CAE7347B5DDF8E2A261C82529C6C957BACA8A88BDA6CE524086AD795E34B0FB135EEC3F2E22D6C43163580B220EEDAFB47B478D60099D7D83D50E3120E2E43DBCF55B1A607DAEA777895B22E66A5AAC49C4F7B683BBABA82DCAAEC9B3DE002B3716BDBBED38AA647ED0FB0A1A7977689F612C16F484633580C86613E0782307C1B3AF9C6E0123037ED56E1789805B667F8F1FA2A2E9E36590CBE9DC013D573718CB73D77013E5E9F09250C0889F690E3D8C1CAE612FD19305E84A980C58B6652E76BC3E1ECF0096C3DDB610803D1DAD7AE5D09973203EB6249D1235C990C3373340E4D6ECD929D89980B4ABB763C991B4E5FC931CBCB3086B58A17ACE026656D035A2DD79247334C84F14DBB3CC363D19473599DBCEAEB61E12708CB131290E6B043F6580AC01CDD9338076F3545F5873A4855C7CC6634BF5212217236F7D90A365546A42C5F31AECF8C4E008A5A14B34801ADF2E77B86DB02411FB782EE8260912A84EF41C380E734341C54112366C4C0A1FCB407B7A35F09C8C62EF8B7FFBAD8ED72A289C1CAF23544824F2121C17C952D33D3C1889CEC052F02FF93004612CC6C5ED234595CF13AE798524B107DCEB3FD7CC0C1F1B23698989D39404384048C609D3BCC039EA9CE16EC4033EFA901321829D81FDE7CBE4134F3D065D7DCF38C5B056D58C28CC27C50A347657719E40FE79041C193082415CD9A8E1A54422EE0B44185AB87041C9392EF253968D75AF7772CDB67A0FED4120BED8F12D8ADBEDCC1CC95D1C2840A1C676283060AB8039098608D16A5825995B61E84FD97A49340C1451B6FC68D0105AE9292EC990F803E5C498E1C84EFEBC0D3544E1BC660A96DB0F06C545EC5B88A5EC94689A66F90C6B733FBBD70F47CEBCA1B1E6AB8A609CF069D72F572B0EBD71371EAB938BC983AF59C112FD02421E0E41EAC5D4147F96F843CA76FF7655C1611FDA81EAD68A2D0B4ECC3349B065ABE1580C349FD8C7292E27C030F15CE684F01328630C02DC63BB6926505ECD6E5215B2D57F8BBA4BF92787F43F61B92174FC991828C7E51828C265E9187E49048F1D0BA4993004F625F62A993EA05681DD127809C2C9949A525E40A096AC1DAB330603595FD1A06A679EDD62F69B68953CA79C1629D929764BB80B0245AB6C500387ACA45034E2FDBE2C0B738D899006E9D505B10C8EE80537A5E464FA0BE40C4B19314169C6BE096806FD1F347BBEBB8E78AC55BB8FC772FA0C0C5F474E99693C6A4BAB4E62D0C40DCC5B45094FF712D698E0D5AD2C4F8B06D33771061C21A796C640D1306487E1BB7B3E9CB53C56CE665A29D4F5B94D2DDCE30F012EAF46546C84CF568DF1633B34F4DBE24CF24600B43D993B0527D5CBA6D61;
    SET @model = @model + 0x522CC2B0541809D9AA4C0E9309ED89394E663526FF8CC1ECD57B008B38EC50302CB0A3A45934AA54522D0564BFE4D9E9C8638CFBFC477D7357347213D7DF27045E57081553FE61A7D49E4FF449B299D4FCC6B2468F34EFDC205CCCA12ECA2E82B6751DE6E2328566E13E419EF20DF2949083E4350797D98E7C4EF2A2BC829B369BB890F70B69AE7B52D6F4178F6C13A928AFF7D429016BBC8A866B648CE87EFB044F2EC085CA260340C41BAAB898D2455B208C124619A594F4430F0BC763E3985EC291CC8A861863E9581357FECBE29ADC88AFAA9F491C549FB1BA6815456FB1B0C63BC687B7EA1AB454BA90AAAA0454CCA8AAFBD8267200FAE2BCAC56C9A8443C81B2DA5D4B5418D5FA1FD9E6D7A44C89A2CE73B2B2C67F659BA8A43466157E8159C9A120B49E2F1065980ECB68CD089D9285B4A2ADAEBCA68CBA9F19AE0284052115AB98AFD34CF2DB8707C8F325DBC6D5D50B54EC2E9152E68C1182B415653F0BF46215B9CDC122BE8091C56496289495179412A2B647C796D64001F5B18E56FE0E8D928313A5B390FE323B1DCAFCED36FF4A1EF1DA250A4DD7669454FEBCA6ED37289D27629855E990A0E69BA647ECC153BFCCAC9C5B18FF540AEF126035568FABB286A8BFD68BDF4F39B9B8EA5C92954709944CCDC11E68A298668217CE664CD0E1F00A9E1CBEA9AAE7085065B3DAD858B9ABA87A6AFD9867AFF888D4A660F56CAA440310C769FA193801B6BE92B8C80E4A0BAAA4C4EADF0271F450519B31018F3F33EA020FADB7495456953302B39A14E6F99CA4ACC5CC30D3825A8F2668356DAAB2A6DAA387556537D92E4ED9AC48D3820ADA3E4622F6635FE54A0C95D054A260E59CACACDDB2C2CF84EC36F1F65985DE36590DD996A4AFBAA718427CA490179FB176D2B10AE9A5BC22DA568411CCDB0BA3092ABDD250978ED42BA4F6D65A98CAC9AE506B253D53F4CB5AB00BF526C2D68543B9FF49DE5E150642A6B160217AAE32F5AB024AFF8673D0A660F51A977F96E37C7F4323EC99C8465A7A9BC16022AB66405F6D7359A2308231BB990383C95631994068D4B256F3A85AE0BCCE60C84753BE62684068D47C34551B8E16DDDBD368E53C81B266A3AA6E5F0F6C5A8056D324AAAA88B29AC0A022C8D62B568746AD536A1CFBFB8F62A8510F3186230BACCB9EC9EE534AD81AF8328D8B82A6605AD4D0621C3C25D02DB7559E885499E03764628B7C5BDE54CB6E94CA981FC39538AB44A9130B05F457F5F7045BEEB0AFAA4A4C5773EA559C02432CD10446D5E909527E938015BF6369FD856B96E0FAB577B3DAEEAFA25ED41D1EEFDF0A780C8CD424516015660D5154302A03D9603C51219B4B43A5A32B7A8B9D24F5B45D48C5AA329EB1B3EB1072F9B962BE0667F9FD65D2B76ECD8AB7D99FFE479C9E30956968B1FA9913817DF366F65867885E680E3BC63E2724DD29364015744A861E280DEC4C3683473F27ECC5B7542FFB8AD5022F960DF6BFD8234F79D38B7D4641421F261A98A2C343F2C8B6CE5073C4A5A295BC8149654426551D93342BAFD2A37A13A943815B414614EDD2A3E94E121478A19AF77169A851845A4CA77750D45D06E3CB1B5E4D93A6AAE648D38D26099506607AAE516295AA5320CC5F4BE3CAD8018DBAB63A59571D3BBA31AF6F0BE34441765F49919DF22D511E6668A875DC54BB72719D0F26D25546D3A9105EAD6AB747473D8449B3D93E40EEEB091DC9DA141514F393C928764F3D09D5A763F106DD229049F0F1ACA58245E3C668AFA052D17D093BCAD9C74C034D8E44A7EB8291459BCC00A368606579BE8051A133074A18C547B06767524B15F4ED57EB887B76AD450D0DED1B4A03DC433FA47F981A6C45D5D73B7336AF77C3584C7683D9A3433E3EB1EBCB308451E6A6C06862D8D47E0D9BAD44C75E43A01D2D12BA214B6CAAAD560277E9E931D1E1AC43D7C344B570888E8CDA7C68863B13E0694D3F1E0844FD4DB3ADC84D0F06AABCACA777F1A06649413E0037961CF66146A432E0C7163E7505661842898D981A0627565F0D971EAE5A2A6340D971715E38A57D381249FBF9A18B2D834907EA4E529E78A064EA91AE718E6853BF624E2A51F4D46A35E514347B4308DDDD306C8796BABF29F615A9C146CD2185AB616A3E3AE9E8260D2331AFB216ED1AC09B57033DCCB1D8E6A75A0F28B14E0DC939039B98B17D52328439E8902FB08F1D6BB6FC4D329932BBE572DA0D155CF5CAED4335A9297FA69B8C724DBAEB835A6A53D62C2E14CAF5698E0CD5B4A69C991FEB4975193164CCC9100EB457E5F4E4A6FA198A737A512B35C379436ACA52CAE88730A5B9CEA1A63565CBFCAE875417DD95FE16D3F83F71FE6CC45D2787298FEC70F5B5C967CCEA0D88A638C7EE10988C7F8CD4720D7E09A18C93F2328660598AE3411DB5C1E6C4966581FB314D1E7BEE5417CAD4A4E67C99DD32436A62D783CD19E3C8CD99ABAE17DB70C8EE7256C1FE0CC61E9C5AC75F7507B409D5673DF8B00AFBAFB36BA9FBD9B3BFD4DE564872769AD9C3164FA567A7B9BA6AC445BDC57913973446976A07B44ED66D83467B4A63600AC44840F2655521195D12B0F81275FC1BF39590625229A4AA57206643E7A7EFF4B2CB23E9DB6554D0F56C30923A572F1BBF10B81212A75CE9080F18510F038F5596FEFAE9D3AEE2328F5FD3EA640CAB5EA6C16AAF5E896D29597D80D65BFBF5E321035BA63A3C1393B13A938A22B2BA85AD337D3D86CEC2A6DDFEE56F7F85BB1B745BE5481F75A9AE7C2BE8D0752590D2EB1E6CE7E54C6CB2A6255779F2C2F9414396B55D127C654B7694AA36A55656F45C439F815752F6B0646BD76FF3477CD7B94940EBCB1FCD368FA110BC6865B906659E4AFA9A8635528F0E559468DD15F1001536274260180E645B66B9E6D488A3D19F196D1B42C373ABE6715B2F1308A19A93F6159C2D3B20AA460B3DC25B1CD5F58C5C0ABA9E81A365C452F5CC2A29066E25A589F22B736736A8372233CFC2A6FAC1884D95141534B3215FA732839917F99C66AFFDDD0527D640A7CE103D400E7BC872D599B064CCC980FACDDA4D9DC1ACED7826ED79B400584F2E7B6E6D30F7F1FA2A2E9E36598CEEE3C924EA56DD24B0D4ACE90AD3CAB9C8E6AACA39126DE56DCC6EE3CA8D9A4722336A8F4D62CA44B57C56D7DEA46B65AF16D426B757CE21C1917B2BE744FCC64A1B0DDBB426652DBA1ACC6EE148811AB17B381291E2264E13E8B08DD56BC182AEE6BE0A0DAA518530912B5551F60096198B23CD67C10C1EDE42C3139E01D54ECB0FBB8751540786E64F9A34C11034FC19AD2438D6EC27C2887373F4D1468746F95664DFD21955DFE3F65A5ED3EBE97BDE0955475EED936F6BF6CC193366C9B2B1E85B097895A034CF1285EAAA70D9101A5B69C1FB227A25BF4D555ECADF56146695557ED9D09AAA2465352924F7D7A174DA2555A9A4C438A89D0FD558B36A5F953B27054332A1869F6A9B6B283B7A1EFA2B366D8D7EE3A8A0D330D0DFCF38AF3BE2CB904870D1C29171EF43049AAE2B2021F26FD7150CD4D5F9FE419D9FF750C332561FBA0E9E44514CC5E43DC228A4E448F44CCAEE675A76F9A4B9443D3BA25108DA12E819ECFABB69193D27CC24A2E4F026AABFA8445667500B8038BD617208DF7B14A0F4E0D36A04A1F0A4A24AFFA6FAC1BC93D9B66E40EA886EE2038C9B4A05B4E9AE45AE9CCA7BEAE95D0F480AD93A647A8671D74B2DEBDDE4B98C9CE48049217B974ECDAEC2E913E35C4A9B4BEC8ECF2785D022959E55D4D354CB7727753EB1EBA37BFA5C5929F499463749419D5BD513954EDA0CE2AA3D022A0D785F169726ADDFBB212B4747365A455DF75F11E7964BD68E865A2D26EE0E8C89D64DFAA09D10A3AECC9A597127D1BD625488C1095DE2646AD1311769115F03D26D7AB278124EEC4E1A077055474209C623A5F53D169DDD83213841C8346AE9F820ABD4D17EFCA0CF29FA496BF3369F5D8A0C27FDF121F95DD137303AA75D632261EBFBBAD145595257BDCA0696E85C0BDBB964DC4ADB7E7729AEE8002E12FDB16915A0CBA917B0EB0FAE95F09C60A622DCD35D57615D2ACFEA6B9BC9567B4D46A7E80857757508B3A60FEB3B9B40EBD056CCD4F910FF990C022A3528E97DAA42E30EB42D0AA571A3A2DA03A35E2F02915765745C4A9E35A0F21439526CE55C5422723DFE4C22AAE82C326A5D5522022B48D542209E31990CC2779D12705F97951EBA69AE5471765B1949752895A2C9E4453CAC1CD927275F129FEA4155ADC74D131535C46A913AAE3D9920EDB74055D138E2B4838D32D794B8E9BA17ED68EB9CEC435DE7D28DF4A40A4D8BC6E0E58F3F1442CCAE12C9A9AACE08AB89FD9961A567D8B6944EAA07959C0B37D1494BDD2314E666F62C94981AB88254D31405A5CBB9CA3CE257BE7123F64725B840E35A64D1736F2BEB2DEE92779490F49F3D3232123DC3B2FBDF96693E2900B16BABA4955BA09942704B133A7C70AC7CD41B4CC53B84DE27E2A2737D7E446C521CABA0E38FBA4F1122B95E1DA83BEC56299DD43054C3DC3647BC0B6B4421129186F53E3FDA95186AAA0F3D652305B9B010E057BA72948929E09CA866AE13C38571D77ED308C5B9B96679D86F27E26C15DBBC6D9A46D3D2066EDFC6AD4731D447DD7C72EF293776BA3D9348BBDA770F2E519DAA664CF412C4786B3ECD224E134D8B8BEA854B2613AAD945AF9E18DD39F1276856A824CB743651E1549D3127A5CD22D8D985BA4A408E42D3665D27EE55A39DBF4E2E1CE7D19D5D0C565D981168DC5F7B938F1D84EF4EDAB0501F4DF1C94E599DA005959EEC23E6421E13B72F8B5A04AD277B269482E2835999A8DB7EA9DC0E95471532F701360AA4193408CAC5A500FB1DB46A68CF38E14A6892DC89EBA783407403F6460D93A14DD3DCF4E4C21B54D73BD9078D185C90059681FD76D212AFB424BC2568D228962668897A9D44C7BB7F24E455B3946A4946B138D9E2A8E65AF9904248375D1BCA1305347D5E911506924B75671EBC8A2306F8882EB6EA2BA228A56635D28DF1512D48CE5FB53723D1C824F512AD93E65C094D5C907E25D4945A258811481A25345F4353028D52125DA8363C64A25EF68538253CEF7542BF02F8B02A7C01D577B7826B2FC32A28A7B8033BA92A5A787F25703F9DECAAD2FB7B034FEE5494806C8318D0C644271C7D7F67D104D911FA0E4A17BCD29457A875F4D64A93AF57EBE882515AED015333FA7428FC8C3A9D20454DCEEA9B7B649C5233449CB433480BA603EA16722CA67E454879342B384534A86A35272586A6A6364C5424C46B52AA08A7D76C4AAA634655DB93587ABF92A40058BC96B844B76AB279D3639671C2598D266096AC3CE7AF7CD4DA60ED64A53F9AC3134242551C1AA1A87F1DA9CD663DE4230BCD1ECA7EE56A2335F1552808FD2AF84B5294D77030F4DB21F9EF130B7A66A96AA9006BA55FEF4C147EBD5BBEB2CDD641FD79BD2F8A4257E31912D65A6CB3BEE3B4574B3D8B5383CCB3AF5497A1E83690E3405D37F9ADD5DD0939A9D3784BBA16A5F7EC2218649E7D4B216C455BAC4B0D0B9870911A966AAB0099511B28B347911DF27E9C8A613A05683649A62A531725A67B5190CD0C0BC932D1C46A26;
    SET @model = @model + 0x15F1614DA36E94D33E65E9321BE00B8BBF2AC24CA43056655FC128994FC55A415099732A24CEAFBE3AB06D24444DD6EB0DCBD2AF303974B3A0373ED9507D9DC8BD92DEDA742F0AB3001A96651A84CDA3223E4271D40915ACD79426A766F2A1095D5C4D4050024315629199253D8A447E9569B22CC43319A9505A024A694B549C456F55E69BA6CB06A5B67BC5CD437D0697D71183558DC1868144EFF03659806AA9C391479DE0E4663AC2336B5E5D6011D2AB3717628AA512B112B5745E5539C06C6159A7B55CB3A9908B911C9DE3D12BD58692F78A8AC6BC972545C93ED894DE53AA1FB55D7271EE7BD602DA6C3682CA756A0597C9C357EB95F249A09AD84628E4CDA09A287C7575E2D61BEAAD9BCB464C859F763D61F88AD43ACAD1907B719413884AE0956A6AAC908AD846A8A67CAD680D51F0EA6A5E4EAADD2B6B73B8F5B3ACA8AA472F0EDD3FCA00D1790C55534F2664881DD01C4A5360680E15344EED847A4C148265F4286C4F69A8BF3C35954745EA5C09F666F2E052304055D1AEF12DA68135E3FCD9A20F22F9FC7648A1C21E8575685DA9ED068C29758860B6FAC6A8BD2FB8EB4AB122DA24B7976A2F7302B78159E02F701CFCD607214D260FF8416B535FA295085DA98AC590310D66D29BC783A2B0CA303DE174AE5EC7DCC42544F955DF2EC6C8FC3C51E56BC2DE9DD4098E05D75EEC57914E71957F1675F43E9512C8BCBE979A5670D5B32999C8FD9BA9A904FEF47D0B4EED1E89CDD396DE3C5374059409313C124E315A65BF10F08B19A75CB13DFAD2679842593207425958F26835DD1EC8559EBCB401A395E32C4EE87270EDD6D0398FEA263A14DD6CA6A1A5F7A308F50C4349335E2DF96394C17FE0D7073DF711D23542E41D8673FD3122A4778F6F9B4FE3453A9529EC3633EC18B5B48EDE694BE315895A50D18C564BF3AA13CE820E645B66346E73FD2F4C2B3AF29EA7A54D6C3FAEFCEEEB5284E443FF83554D8162AA3365F5BDC045E9A67B79DBD0A38578C1CCB97013C8B4D48E440804153613B3DE3C53CC35502670E4399E98E1E2831727EACF4A714ED99BC7D4FE70B5280D1047B320059A7443450E9F5D713EF5DC3F41C8B421FD529F71CACE2973826A1023F3A94613A8E9B2F9C45BA02A639F76DF92F24935E734CFEC72021A8EDA4E65B6879DFFCF69F66A351FEDC937CFC414630A51284EE65EA16673565586A927AF1C1F7A9DF9C55E558315EC58166FE2858F33FBD1D624F37423AE8A1BBD4ABDDB435133C6B844B2CD84CD909439705A685CC22C68351ABE7BE82751B5317855796742F062146C3AD1B42AC5FD8C3348D57EBCBE8A8BA74D16C3BD26B89EF45C1CE3AD7A3B02A7EE11FCE3355770574A21F1436F496DF558495CA22BE5581B4D4D96C9AC6487074C559EB024CACEB587A1B6CE393C212124657D25C72C2F8D7A9D443A6197ABEAC68A6952FCA0A729DD103A35B97371C2ED5E26C051E598103F932BEB9EC4395C7F29AA3FF48E27A620844AE7A58852FDCA8A12FC139D3F7FE8CB8DE47429ACF2354187C25F9C27BF621ECA4F7BB872F9956C9363523909AFFF75B1DBE5047FAF69924D739187E66C4BE7EFEF08095A9574EBEFFAB79292DDA92AFA9C677B13E5088493A803D78253E1554B810E85CB69FE84E29DF1CC156F84FF33BD3341E6873C5D1EDD65C9A1B499AF1BE49A62CAAE6043D49A8AC69BEA1EA8E709A2F3BE6398734AEF3B01ABF2A0F0BDD39FC9BFEF9D30D506FE5DF651A9B81CD19FA9576DD28D08E1FBE2D495578F8854B1F24CB2B98BA317A68A14011D75E4EEFCEE84A212EA37A9A066E11B21CFE9DB7D199785D25B934936973E9BF4F5297485933A5499E965E99E1C4EA79AAAAA143A727F65FA5712EF6FC87E030E559E922315927EC1D4A2A0540B4793AFC8437248A4B759DDA40FFA52846AA5823AA91E54A2428A82D22542A617FF9734DBC4292DB9600F2499D398DE371606B95CAA455B9DF8F4444FE95A5DB68A9A4C4526CA71A8161A0297AE9FE85A55E78406A5F3E17D86AB480A5FDF7E772AF61D586DEA6175AFBCBBA424762A862A3FE5612255287C257649DC4DD3A66F6DE5997597C6E989F464627E499E89AE19DB74B76D488B9524AB3E3A144BD3746702D7EDE653B47FC6D0F6F5586732E5D5D2BB145C5191508892C6915A7EC9B3D3919792FBAC568E36579FC075D99290F5F70F46F9F5FA92491CA9CB74D9A4A1768F20DD72494161AC8E9F3F548551DFE8317892CDDBB49F3FDC6F9FC83EAE3FC04FB88D0ABD96C58B28D8D79F3F7C3D41EE3DA97E5D9122793C17F1737D8715EA3C17DAD05C1F1EB2BB3C3B929C09C273D49034C97503353B0B1779993C80471C48A67150984FD57FC4E9899DF66CC8EEFA002F318FA7124486C582E8EFE4E70FFAFA7FFE20F1FCF3ED91FE2A5C88006C262002B93D7C3C25E9AEE5FB739C161D4BA82AE212B45F3D30676D59C25FF2F8D696F45FD9C1B0A05A7D57E4480E3BBA8548F647BAAD56DC1EEEE31732843740E117F2186FDFE0FB4BB2A3D85615D2DF10A2DA7FBE4AE2C71C66EE7519E7FCF01330BCDB7FFF3FFF1FDB2C4A5193210A00;
    INSERT INTO dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
    SELECT N'202612221200001_WidenCopilotInteractionIds', ContextKey, @model, ProductVersion
    FROM dbo.__MigrationHistory
    WHERE MigrationId = N'202612190940001_CheckpointCopilotTurnRepair'
      AND ContextKey = N'Common.Entities.Migrations.Configuration';
    RAISERROR(N'WidenCopilotInteractionIds: recorded as applied.', 0, 1) WITH NOWAIT;
END;
GO
SET NOEXEC OFF;
GO
-- Validation may have failed before releasing its reference.
IF APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') <> N'NoLock'
    EXEC sys.sp_releaseapplock @Resource = N'WidenCopilotInteractionIds', @LockOwner = N'Session';
IF APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') <> N'NoLock'
    EXEC sys.sp_releaseapplock @Resource = N'WidenCopilotInteractionIds', @LockOwner = N'Session';
