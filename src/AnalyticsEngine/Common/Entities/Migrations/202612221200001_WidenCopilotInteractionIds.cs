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
    /// dropped and created again exactly as they were. The three narrow tables are first rebuilt with ROW compression,
    /// which makes the change of type itself metadata-only; creating the key again puts back the original compression.
    /// On 1M synthetic interactions that took 20% less time and 23% less log than altering the column directly, and on
    /// the keyword table 72% less time. <c>interaction_bodies</c> is altered directly, because compressing its large rows
    /// costs more than it saves.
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
        public const string Plan_Sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @target sysname = N'bigint', @problem nvarchar(1500), @message nvarchar(2048), @sql nvarchar(max);
IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
 THROW 51100, N'WidenCopilotInteractionIds: NOT applied - changing the Copilot interaction tables and the conversation_content types and procedures needs CONTROL on the database. Run the upgrade as dbo or as a member of db_owner. Nothing has been changed.', 1;

-- via_row: rebuild the table with ROW compression first, which makes the change of type metadata-only.
-- CATALOG_DEFAULT: on Azure SQL the names in the catalog can have another collation than the database.
DECLARE @columns TABLE (table_name nvarchar(300) COLLATE CATALOG_DEFAULT NOT NULL, column_name sysname COLLATE CATALOG_DEFAULT NOT NULL, via_row bit NOT NULL,
 object_id int NULL, column_id int NULL, type_name sysname COLLATE CATALOG_DEFAULT NULL, PRIMARY KEY (table_name, column_name));
INSERT @columns (table_name, column_name, via_row) VALUES
 (N'[dbo].[copilot_interactions]', N'id', 1),
 (N'[dbo].[copilot_interaction_keywords]', N'interaction_id', 1),
 (N'[dbo].[copilot_prompt_classifications]', N'interaction_id', 1),
 (N'[conversation_content].[interaction_bodies]', N'interaction_id', 0),
 (N'[conversation_content].[response_summaries]', N'interaction_id', 1),
 (N'[conversation_content].[read_audit]', N'cursor_in_interaction_id', 0),
 (N'[conversation_content].[read_audit]', N'cursor_out_interaction_id', 0);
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
IF @problem IS NULL
 SELECT TOP (1) @problem = N'the foreign key ' + QUOTENAME(fk.name) + N' on ' + QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + N'.'
   + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + N' is not part of this product and links one of these columns to a column this upgrade does not change. Drop it, change its column to ' + @target + N' after the upgrade, then create it again.'
 FROM sys.foreign_key_columns fc JOIN sys.foreign_keys fk ON fk.object_id = fc.constraint_object_id
 LEFT JOIN @columns p ON p.object_id = fc.parent_object_id AND p.column_id = fc.parent_column_id
 LEFT JOIN @columns r ON r.object_id = fc.referenced_object_id AND r.column_id = fc.referenced_column_id
 WHERE (p.object_id IS NULL AND r.object_id IS NOT NULL) OR (p.object_id IS NOT NULL AND r.object_id IS NULL)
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
 SELECT TOP (1) @problem = N'the ' + LOWER(i.type_desc) + N' index ' + QUOTENAME(i.name) + N' on ' + c.table_name + N' is not part of this product. Drop it, then create it again after the upgrade.'
 FROM sys.indexes i JOIN @columns c ON c.object_id = i.object_id WHERE i.type NOT IN (0, 1, 2) ORDER BY i.name;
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
IF @problem IS NOT NULL
BEGIN
 SET @message = N'WidenCopilotInteractionIds: NOT applied - ' + @problem + N' Then run the upgrade again. This run has changed nothing.';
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
  via_row bit NOT NULL DEFAULT (0),
  compression nvarchar(60) COLLATE CATALOG_DEFAULT NULL,
  create_sql nvarchar(max) COLLATE CATALOG_DEFAULT NULL,
  UNIQUE (table_name, kind, object_name));

INSERT dbo.copilot_interaction_id_upgrade (kind, table_name, object_name, via_row, compression)
SELECT 'TABLE', c.table_name, OBJECT_NAME(c.object_id), MAX(CAST(c.via_row AS int)), MAX(p.data_compression_desc)
FROM @columns c JOIN sys.partitions p ON p.object_id = c.object_id AND p.index_id IN (0, 1)
WHERE NOT EXISTS (SELECT 1 FROM dbo.copilot_interaction_id_upgrade w WHERE w.kind = 'TABLE' AND w.table_name = c.table_name)
GROUP BY c.table_name, c.object_id;

INSERT dbo.copilot_interaction_id_upgrade (kind, table_name, object_name, create_sql)
SELECT 'COLUMN', c.table_name, c.column_name, CASE WHEN s.is_nullable = 1 THEN N' NULL' ELSE N' NOT NULL' END
FROM @columns c JOIN sys.columns s ON s.object_id = c.object_id AND s.column_id = c.column_id
WHERE NOT EXISTS (SELECT 1 FROM dbo.copilot_interaction_id_upgrade w WHERE w.kind = 'COLUMN' AND w.table_name = c.table_name AND w.object_name = c.column_name);

INSERT dbo.copilot_interaction_id_upgrade (kind, table_name, object_name, is_clustered, is_disabled, compression, create_sql)
SELECT k.kind, t.table_name, i.name, CASE WHEN i.type = 1 THEN 1 ELSE 0 END, i.is_disabled, p.data_compression_desc,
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
              WHERE ic.object_id = i.object_id AND (ic.index_id = i.index_id OR x.type = 1))
 AND NOT EXISTS (SELECT 1 FROM dbo.copilot_interaction_id_upgrade w WHERE w.kind = k.kind AND w.table_name = t.table_name AND w.object_name = i.name)
ORDER BY t.table_name, i.index_id;
-- The option is new in SQL Server 2019, so older versions must not see the column name.
IF COLUMNPROPERTY(OBJECT_ID(N'sys.indexes'), N'optimize_for_sequential_key', 'ColumnId') IS NOT NULL
 EXEC sys.sp_executesql N'UPDATE w SET create_sql = REPLACE(w.create_sql, N''/*more*/'', N'', OPTIMIZE_FOR_SEQUENTIAL_KEY = ON/*more*/'')
FROM dbo.copilot_interaction_id_upgrade w JOIN sys.indexes i ON i.object_id = OBJECT_ID(w.table_name) AND i.name = w.object_name
WHERE w.kind IN (''CONSTRAINT'', ''INDEX'') AND i.optimize_for_sequential_key = 1 AND w.create_sql NOT LIKE N''%OPTIMIZE_FOR_SEQUENTIAL_KEY%'';';

INSERT dbo.copilot_interaction_id_upgrade (kind, table_name, object_name, create_sql)
SELECT 'STATISTICS', t.table_name, st.name, N'CREATE STATISTICS ' + QUOTENAME(st.name) + N' ON ' + t.table_name + N' ('
 + STUFF((SELECT N', ' + QUOTENAME(COL_NAME(sc.object_id, sc.column_id)) FROM sys.stats_columns sc WHERE sc.object_id = st.object_id AND sc.stats_id = st.stats_id
          ORDER BY sc.stats_column_id FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'') + N')'
 + ISNULL(N' WHERE ' + st.filter_definition, N'') + CASE WHEN st.no_recompute = 1 THEN N' WITH NORECOMPUTE' ELSE N'' END
FROM (SELECT DISTINCT table_name, object_id FROM @columns) t JOIN sys.stats st ON st.object_id = t.object_id AND st.user_created = 1
WHERE EXISTS (SELECT 1 FROM sys.stats_columns sc JOIN @columns c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
              WHERE sc.object_id = st.object_id AND sc.stats_id = st.stats_id)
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

SELECT @message = N'WidenCopilotInteractionIds: changing the interaction IDs to ' + @target + N'. dbo.copilot_interactions has '
 + CAST(ISNULL(SUM(p.rows), 0) AS nvarchar(20)) + N' rows. Until this has finished the interaction tables cannot be written to, and for part of the time cannot be read. If it is interrupted, run it again: it carries on from where it stopped.'
FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'dbo.copilot_interactions') AND p.index_id IN (0, 1);
RAISERROR(N'%s', 0, 1, @message) WITH NOWAIT;
";

        public const string Compress_Sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @target sysname = N'bigint', @table nvarchar(300), @sql nvarchar(max), @done bit, @error nvarchar(1500);
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL OR @target <> N'bigint'
 RETURN;
-- Changing int to bigint in a table with ROW compression is metadata-only. This step only saves time, so a failure is
-- reported and the change of type then rewrites the rows instead.
DECLARE compress CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR
 SELECT w.table_name FROM dbo.copilot_interaction_id_upgrade w
 WHERE w.kind = 'TABLE' AND w.via_row = 1
  AND EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = OBJECT_ID(w.table_name) AND p.index_id IN (0, 1) AND p.data_compression = 0)
  AND EXISTS (SELECT 1 FROM dbo.copilot_interaction_id_upgrade c JOIN sys.columns s ON s.object_id = OBJECT_ID(c.table_name) AND s.name = c.object_name
              WHERE c.kind = 'COLUMN' AND c.table_name = w.table_name AND TYPE_NAME(s.user_type_id) <> @target)
 ORDER BY w.seq;
OPEN compress;
WHILE 1 = 1
BEGIN
 FETCH NEXT FROM compress INTO @table;
 IF @@FETCH_STATUS <> 0 BREAK;
 RAISERROR(N'WidenCopilotInteractionIds: compressing the rows of %s.', 0, 1, @table) WITH NOWAIT;
 SET @done = 0;
 IF CAST(SERVERPROPERTY(N'EngineEdition') AS int) IN (3, 5, 8)
 BEGIN TRY
  SET @sql = N'ALTER TABLE ' + @table + N' REBUILD WITH (DATA_COMPRESSION = ROW, ONLINE = ON);';
  EXEC sys.sp_executesql @sql;
  SET @done = 1;
 END TRY
 BEGIN CATCH
  SET @error = ERROR_MESSAGE();
  RAISERROR(N'WidenCopilotInteractionIds: not possible online (%s), so doing it offline.', 0, 1, @error) WITH NOWAIT;
 END CATCH;
 IF @done = 0
 BEGIN TRY
  SET @sql = N'ALTER TABLE ' + @table + N' REBUILD WITH (DATA_COMPRESSION = ROW);';
  EXEC sys.sp_executesql @sql;
 END TRY
 BEGIN CATCH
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
DECLARE @todo TABLE (table_name nvarchar(300) COLLATE CATALOG_DEFAULT NOT NULL, object_id int NOT NULL, column_name sysname COLLATE CATALOG_DEFAULT NOT NULL, nullability nvarchar(10) NOT NULL);
INSERT @todo (table_name, object_id, column_name, nullability)
SELECT w.table_name, s.object_id, w.object_name, w.create_sql
FROM dbo.copilot_interaction_id_upgrade w JOIN sys.columns s ON s.object_id = OBJECT_ID(w.table_name) AND s.name = w.object_name
WHERE w.kind = 'COLUMN' AND TYPE_NAME(s.user_type_id) <> @target;

-- Only what is recorded is dropped, and only on a table that is not finished: a second run must not drop what the first rebuilt.
DECLARE drops CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR
 SELECT w.kind, w.table_name, w.object_name
 FROM dbo.copilot_interaction_id_upgrade w
 WHERE (w.kind = 'FOREIGNKEY' AND EXISTS (SELECT 1 FROM sys.foreign_keys fk WHERE fk.parent_object_id = OBJECT_ID(w.table_name) AND fk.name = w.object_name
          AND EXISTS (SELECT 1 FROM @todo t WHERE t.object_id IN (fk.parent_object_id, fk.referenced_object_id))))
  OR (w.table_name IN (SELECT table_name FROM @todo)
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
 EXEC sys.sp_executesql @sql;
END;
CLOSE drops;
DEALLOCATE drops;

DECLARE alters CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR SELECT table_name, column_name, nullability FROM @todo ORDER BY table_name, column_name;
OPEN alters;
WHILE 1 = 1
BEGIN
 FETCH NEXT FROM alters INTO @table, @name, @nullability;
 IF @@FETCH_STATUS <> 0 BREAK;
 SET @message = N'WidenCopilotInteractionIds: changing ' + @table + N'.' + QUOTENAME(@name) + N' to ' + @target + N'.';
 RAISERROR(N'%s', 0, 1, @message) WITH NOWAIT;
 SET @sql = N'ALTER TABLE ' + @table + N' ALTER COLUMN ' + QUOTENAME(@name) + N' ' + @target + @nullability;
 EXEC sys.sp_executesql @sql;
END;
CLOSE alters;
DEALLOCATE alters;
";

        public const string Rebuild_Sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @kind varchar(10), @table nvarchar(300), @name sysname, @compression nvarchar(60), @disabled bit, @create nvarchar(max), @sql nvarchar(max),
 @step int, @done bit, @message nvarchar(2048), @error nvarchar(1500);
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL
 RETURN;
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
  SELECT @sql = N'ALTER TABLE ' + @table + N' REBUILD WITH (DATA_COMPRESSION = ' + @compression + N'/*more*/)', @message = N'restoring the ' + @compression + N' compression of ' + @table;
 IF @kind IN ('CONSTRAINT', 'INDEX') AND NOT EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID(@table) AND i.name = @name)
  SELECT @sql = @create, @message = N'creating ' + QUOTENAME(@name) + N' on ' + @table;
 IF @kind = 'STATISTICS' AND NOT EXISTS (SELECT 1 FROM sys.stats s WHERE s.object_id = OBJECT_ID(@table) AND s.name = @name)
  SELECT @sql = @create, @message = N'creating the statistics ' + QUOTENAME(@name) + N' on ' + @table;
 IF @sql IS NOT NULL
 BEGIN
  SET @message = N'WidenCopilotInteractionIds: ' + @message + N'.';
  RAISERROR(N'%s', 0, 1, @message) WITH NOWAIT;
  SET @done = 0;
  IF @step < 4 AND CAST(SERVERPROPERTY(N'EngineEdition') AS int) IN (3, 5, 8)
  BEGIN TRY
   SET @create = REPLACE(@sql, N'/*more*/', N', ONLINE = ON');
   EXEC sys.sp_executesql @create;
   SET @done = 1;
  END TRY
  BEGIN CATCH
   SET @error = ERROR_MESSAGE();
   RAISERROR(N'WidenCopilotInteractionIds: not possible online (%s), so doing it offline.', 0, 1, @error) WITH NOWAIT;
  END CATCH;
  IF @done = 0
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
DECLARE @table nvarchar(300), @name sysname, @sql nvarchar(max), @message nvarchar(2048);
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
        public static readonly string ValidateInstall_Sql = Replace(Replace(Replace(
            Regex.Replace(AddConversationThreads.ValidateInstall_Sql,
                @"(N'(?:cursor_in_|cursor_out_)?interaction_id'), N'int', 4,", "$1, N'bigint', 8,"),
            "(N'capture_state', N'retention_days', N'int', 4, 0, NULL, NULL),",
            "(N'capture_state', N'retention_days', N'int', 4, 0, NULL, NULL), (N'capture_state', N'capture_version', N'bigint', 8, 1, NULL, NULL), " +
            "(N'interaction_bodies', N'capture_version', N'bigint', 8, 1, NULL, NULL), (N'response_summaries', N'capture_version', N'bigint', 8, 1, NULL, NULL),"),
            "N'AddConversationThreads: NOT finished", "N'WidenCopilotInteractionIds: NOT finished"),
            "it repairs its own procedures and every grant. If a table",
            "it repairs its own procedures and types. If a grant is missing, run the 202612141500001_AddConversationThreads manual script again, then this one. If a table");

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
FROM (VALUES (N'dbo.copilot_interactions', N'id'), (N'dbo.copilot_interaction_keywords', N'interaction_id'),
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
IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NULL
 RETURN;
SELECT @sql += N'DROP TRIGGER ' + QUOTENAME(OBJECT_SCHEMA_NAME(t.object_id)) + N'.' + QUOTENAME(t.name) + N'; '
FROM sys.triggers t JOIN dbo.copilot_interaction_id_upgrade w ON w.kind = 'TABLE' AND OBJECT_ID(w.table_name) = t.parent_id AND t.name = N'TR_' + w.object_name + N'_id_upgrade';
BEGIN TRANSACTION;
EXEC sys.sp_executesql @sql;
DROP TABLE dbo.copilot_interaction_id_upgrade;
COMMIT;
RAISERROR(N'WidenCopilotInteractionIds: finished. Every interaction ID is now %s.', 0, 1, @target) WITH NOWAIT;
";

        /// <summary>
        /// Last, so that a missing grant stops the upgrade from being recorded but does not keep the interaction tables
        /// closed for writing.
        /// </summary>
        public const string Validate_Sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
EXEC conversation_content.validate_install;
";

        public const string DownRange_Sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF EXISTS (SELECT 1 FROM dbo.copilot_interactions WHERE id > 2147483647) OR IDENT_CURRENT(N'dbo.copilot_interactions') > 2147483647
   OR EXISTS (SELECT 1 FROM conversation_content.read_audit WHERE cursor_in_interaction_id > 2147483647 OR cursor_out_interaction_id > 2147483647)
 THROW 51233, N'WidenCopilotInteractionIds: NOT removed - an interaction ID is already larger than 2,147,483,647, so the IDs no longer fit in an int. Nothing has been changed.', 1;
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
