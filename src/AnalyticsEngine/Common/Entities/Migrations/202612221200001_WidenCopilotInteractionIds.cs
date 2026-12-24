using System;
using System.Data.Entity.Migrations;
using System.Text.RegularExpressions;

namespace Common.Entities.Migrations
{
    /// <summary>
    /// Widens <c>dbo.copilot_interactions.id</c>, and everything that stores it, from <c>int</c> to <c>bigint</c> (#964).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A capacity change, not a performance change: the identity stops accepting interactions at 2,147,483,647, which a
    /// very large tenant can reach.
    /// </para>
    /// <para>
    /// <b>In place.</b> The tables are never copied, so the identity value, permissions, triggers and object IDs stay as
    /// they are. SQL Server refuses to alter a column that a key, index, foreign key or statistic uses, so those are
    /// dropped and created again exactly as they were. Each table is first rebuilt with ROW compression, which makes the
    /// change of type itself metadata-only; creating the key again puts back the original compression. On 1M synthetic
    /// interactions that took 20% less time and 23% less log than altering the narrow tables directly. For
    /// <c>interaction_bodies</c> it saves space instead: altering its long rows directly left the database holding
    /// three copies of them (4.4 GB at the peak instead of 3.0 GB, for 1.4 GB of text). It also makes compressing the
    /// step that needs the most space, so a database that is too full stops the upgrade while nothing has been dropped.
    /// </para>
    /// <para>
    /// <b>The keyword rows' own ID</b> is widened too. A prompt has up to ten key phrases, so that identity can run out
    /// before the interactions' does, and widening it later would close the same tables a second time.
    /// </para>
    /// <para>
    /// <b>Offline.</b> Writes have to stop for the whole upgrade, so ONLINE = ON would only help readers, and it does not:
    /// on Azure SQL (P2, 1M synthetic interactions) it took 379 s instead of 140 s, wrote 4.7 GB of log instead of 1.8 GB
    /// and blocked reads of the interactions for 74 s instead of 36 s.
    /// </para>
    /// <para>
    /// <b>Resumable.</b> Before anything is dropped, <c>dbo.copilot_interaction_id_upgrade</c> records how to create it
    /// again, and it is only dropped when everything is back. Each step does what is still missing, so an interrupted
    /// run is finished by running the upgrade again. Until then a trigger on each table stops writes, because its unique
    /// keys and foreign keys may be missing.
    /// </para>
    /// </remarks>
    public sealed partial class WidenCopilotInteractionIds : DbMigration
    {
        public const string MigrationId = "202612221200001_WidenCopilotInteractionIds";

        /// <summary>
        /// What the upgrade needs, from the size of the tables. <c>202612221200001_WidenCopilotInteractionIds.sizing.sql</c>
        /// runs the same text, so that what an administrator reads beforehand is what the upgrade works with.
        /// </summary>
        public const string Estimate_Sql = @"-- What the upgrade needs, from the size of the tables and measurements on Azure SQL. Only catalog views: on the smallest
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
";

        /// <summary>The columns the upgrade changes, into <c>@columns</c>.</summary>
        public const string Columns_Sql = @"-- CATALOG_DEFAULT: on Azure SQL the names in the catalog can have another collation than the database.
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
";

        // The installer also looks for this field in the downloaded build before handing it the upgrade.
        public const string ProtectedInteractionChanges_Sql = @"-- Row rewrites need SELECT and UPDATE; restoring trusted foreign keys needs SELECT even after all columns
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
";

        /// <summary>
        /// What the upgrade could not put back, into <c>@problem</c>. The installer runs the same text before it stops
        /// anything (<c>InteractionIdsUpgradeEstimate</c>).
        /// </summary>
        public const string Problems_Sql = @"-- Refuse, before changing anything, whatever the steps below could not put back exactly as it was.
SELECT TOP (1) @problem = table_name + N'.' + QUOTENAME(column_name) + N' is ' + ISNULL(type_name, N'missing') + N', not int or bigint.'
FROM @columns WHERE type_name IS NULL OR type_name NOT IN (N'int', N'bigint') ORDER BY table_name;
" + ProtectedInteractionChanges_Sql + @"IF @problem IS NULL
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

";

        public const string Plan_Sql = @"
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

" + Columns_Sql + @"
IF NOT EXISTS (SELECT 1 FROM @columns WHERE ISNULL(type_name, N'') <> @target)
   AND OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL
BEGIN
 RAISERROR(N'WidenCopilotInteractionIds: every interaction ID column is already %s.', 0, 1, @target) WITH NOWAIT;
 RETURN;
END;

" + Problems_Sql + Estimate_Sql + @"
SET @resumed = CASE WHEN OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL THEN 0 ELSE 1 END;
IF @problem IS NULL AND @resumed = 0 AND @too_full = 1
 SET @problem = CONCAT(N'the database has room for only ', @free_mb, N' MB more before it reaches its maximum size, and rebuilding the tables needs about ', @need_mb,
  N' MB. Raise its maximum size for the upgrade. On Azure SQL that can need a higher tier: Basic cannot go above 2 GB.');
IF @problem IS NOT NULL
BEGIN
 SET @message = N'WidenCopilotInteractionIds: NOT applied - ' + @problem + N' Then run the upgrade again. This run has changed nothing.';
 -- Whoever fixes it must not have to wait for this session to end.
" + ReleaseLock_Sql + @" THROW 51230, @message, 1;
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
";

        public const string Compress_Sql = @"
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
";

        public const string Guard_Sql = @"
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
";

        public const string Widen_Sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @target sysname = N'bigint', @kind varchar(10), @table nvarchar(300), @name sysname, @nullability nvarchar(10), @sql nvarchar(max), @message nvarchar(2048);
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL
 RETURN;
-- Build the ALTER statements only from the fixed migration list and live metadata, never checkpoint SQL.
" + Columns_Sql + @"DELETE FROM @columns WHERE type_name = @target;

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
";

        public const string Rebuild_Sql = @"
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
";

        public const string ForeignKeys_Sql = @"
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
";

        public const string Types_Sql = @"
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
";

        // The procedures are unchanged except for the type of the interaction ID, so they are made from the text the
        // earlier migrations installed. The manual script has them in full.
        public static readonly string FindUncaptured_Sql = WidenIds(AddCopilotConversationContent.FindUncaptured_Sql, 3);
        public static readonly string CaptureBodies_Sql = PinConversationThreadPages.CaptureBodies_Sql;
        public static readonly string CaptureSummaries_Sql = PinConversationThreadPages.CaptureSummaries_Sql;
        public static readonly string ReadConversations_Sql = WidenIds(SimplifyConversationReads.ReadConversations_Sql, 4);
        public static readonly string ListThreads_Sql = WidenIds(MatchRenderedConversationWords.ListThreads_Sql, 9);
        public static readonly string ReadThread_Sql = WidenIds(ExplainConversationAppMatches.ReadThread_Sql, 4);

        /// <summary>
        /// Also adds the three <c>capture_version</c> columns from PinConversationThreadPages, which the previous
        /// version reported as unexpected.
        /// </summary>
        public static readonly string ValidateInstall_Sql = Replace(Replace(Replace(Replace(
            Regex.Replace(AddConversationThreads.ValidateInstall_Sql,
                @"(N'(?:cursor_in_|cursor_out_)?interaction_id'), N'int', 4,", "$1, N'bigint', 8,"),
            "(N'capture_state', N'retention_days', N'int', 4, 0, NULL, NULL),",
            "(N'capture_state', N'retention_days', N'int', 4, 0, NULL, NULL), (N'capture_state', N'capture_version', N'bigint', 8, 1, NULL, NULL), " +
            "(N'interaction_bodies', N'capture_version', N'bigint', 8, 1, NULL, NULL), (N'response_summaries', N'capture_version', N'bigint', 8, 1, NULL, NULL),"),
            "N'AddConversationThreads: NOT finished", "N'WidenCopilotInteractionIds: NOT finished"),
            "it repairs its own procedures and every grant. If a table",
            "it repairs its own procedures and types. If a grant is missing, run the 202612141500001_AddConversationThreads manual script again. If a table"),
            "AddCopilotConversationContent manual script again, then this one.",
            "AddCopilotConversationContent manual script again. After either, run every later conversation script again in order, this one last: an older script puts older procedures back.");

        public const string DropOldTypes_Sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @sql nvarchar(max) = N'';
SELECT @sql += N'DROP TYPE conversation_content.' + QUOTENAME(t.name) + N'; '
FROM sys.table_types t
WHERE t.schema_id = SCHEMA_ID(N'conversation_content')
 AND t.name IN (N'interaction_body_list_int', N'response_summary_list_int', N'interaction_id_list_int',
                N'interaction_body_list_bigint', N'response_summary_list_bigint', N'interaction_id_list_bigint');
EXEC sys.sp_executesql @sql;
";

        public const string Finish_Sql = @"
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
";

        /// <summary>
        /// Last, so that a missing grant stops the upgrade from being recorded but does not keep the interaction tables
        /// closed for writing.
        /// </summary>
        public const string Validate_Sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
EXEC conversation_content.validate_install;
" + ReleaseLock_Sql;

        /// <summary>Kept until the last step: a second run let in earlier replaces the procedures under the first one.</summary>
        private const string ReleaseLock_Sql = @"IF APPLOCK_MODE(N'public', N'WidenCopilotInteractionIds', N'Session') <> N'NoLock'
 EXEC sys.sp_releaseapplock @Resource = N'WidenCopilotInteractionIds', @LockOwner = N'Session';
";

        public const string DownRange_Sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF EXISTS (SELECT 1 FROM dbo.copilot_interactions WHERE id > 2147483647) OR IDENT_CURRENT(N'dbo.copilot_interactions') > 2147483647
   OR EXISTS (SELECT 1 FROM dbo.copilot_interaction_keywords WHERE id > 2147483647) OR IDENT_CURRENT(N'dbo.copilot_interaction_keywords') > 2147483647
 THROW 51233, N'WidenCopilotInteractionIds: NOT removed - an interaction ID is already larger than 2,147,483,647, so the IDs no longer fit in an int. Nothing has been changed.', 1;
EXEC (N'IF EXISTS (SELECT 1 FROM conversation_content.read_audit WHERE cursor_in_interaction_id > 2147483647 OR cursor_out_interaction_id > 2147483647)
 THROW 51233, N''WidenCopilotInteractionIds: NOT removed - an audit cursor no longer fits in an int. Nothing has been changed.'', 1;') AS USER = 'dbo';
";

        public override void Up()
        {
            Run(Plan_Sql);
            Run(Compress_Sql);
            Run(Guard_Sql);
            Run(Widen_Sql);
            Run(Rebuild_Sql);
            Run(ForeignKeys_Sql);
            Run(Types_Sql);
            Run(FindUncaptured_Sql);
            Run(CaptureBodies_Sql);
            Run(CaptureSummaries_Sql);
            Run(ReadConversations_Sql);
            Run(ListThreads_Sql);
            Run(ReadThread_Sql);
            Run(ValidateInstall_Sql);
            Run(DropOldTypes_Sql);
            Run(Finish_Sql);
            Run(Validate_Sql);
        }

        public override void Down()
        {
            Run(DownRange_Sql);
            Run(ToInt(Plan_Sql));
            Run(Guard_Sql);
            Run(ToInt(Widen_Sql));
            Run(Rebuild_Sql);
            Run(ForeignKeys_Sql);
            Run(ToInt(Types_Sql));
            Run(AddCopilotConversationContent.FindUncaptured_Sql);
            Run(CaptureBodies_Sql);
            Run(CaptureSummaries_Sql);
            Run(SimplifyConversationReads.ReadConversations_Sql);
            Run(MatchRenderedConversationWords.ListThreads_Sql);
            Run(ExplainConversationAppMatches.ReadThread_Sql);
            Run(AddConversationThreads.ValidateInstall_Sql);
            Run(DropOldTypes_Sql);
            Run(ToInt(Finish_Sql));
            Run(ReleaseLock_Sql);
        }

        private void Run(string sql) => Sql(sql, suppressTransaction: true);

        private static string ToInt(string sql) => Replace(sql, "@target sysname = N'bigint'", "@target sysname = N'int'");

        private static string WidenIds(string sql, int expected)
        {
            var found = 0;
            var widened = Regex.Replace(sql, @"(?<=(?:interaction_id|@cursor_id) )int\b|(?<=CAST\(NULL AS )int(?=\) AS interaction_id\b)", _ =>
            {
                found++;
                return "bigint";
            });
            return found == expected ? widened : throw new InvalidOperationException($"Expected {expected} interaction IDs to widen, but found {found}.");
        }

        private static string Replace(string text, string find, string replacement)
        {
            if (text.Split(new[] { find }, StringSplitOptions.None).Length != 2)
            {
                throw new InvalidOperationException($"Expected to find this text once: {find}");
            }
            return text.Replace(find, replacement);
        }
    }
}
