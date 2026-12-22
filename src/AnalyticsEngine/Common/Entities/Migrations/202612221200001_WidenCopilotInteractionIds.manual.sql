/*
202612221200001_WidenCopilotInteractionIds
Run as dbo or a member of db_owner, outside a transaction, after 202612190940001_CheckpointCopilotTurnRepair.manual.sql.

Changes dbo.copilot_interactions.id from int to bigint, with every column, table type and procedure that holds the same
ID, so that a very large tenant cannot run out of IDs at 2,147,483,647 interactions. A capacity change: no row is
added, removed or renumbered, and every key, index, foreign key, permission and compression setting is kept.

PLAN A MAINTENANCE WINDOW. Stop the web-jobs and the portal first, and start the matching new versions afterwards: the
versions before this one cannot read 64-bit IDs. For most of the run the interaction tables cannot be written to, and for part of it they
cannot be read.
Time: measured on Azure SQL with 1 million synthetic interactions (900 MB of tables and indexes), 36 minutes on S2 and
6 minutes on P2. Allow in proportion to the number of rows. The speed at which the tier may write its log sets the pace, so
a higher tier for the length of the upgrade shortens it. It wrote 4.6 GB of log and used up to half as much space again
as the tables. An empty or small database takes seconds.
If it stops part way, run it again: it carries on from where it stopped. Until it finishes, writes to the interaction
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
GO
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
GO

-- Step 2 of 17: compress the rows of the narrow tables.
GO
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
GO
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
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
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
GO

-- Step 4 of 17: change the columns.
GO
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
GO
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
GO

-- Step 5 of 17: create the keys and indexes again.
GO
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
GO
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
GO

-- Step 6 of 17: create the foreign keys again.
GO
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
GO
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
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
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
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
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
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
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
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
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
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
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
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
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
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
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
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
   + @problems + N' Run this upgrade again as dbo or a member of db_owner: it repairs its own procedures and types. If a grant is missing, run the 202612141500001_AddConversationThreads manual script again, then this one. If a table, key or procedure of the conversation content store itself is missing, run the 202612041500001_AddCopilotConversationContent manual script again, then this one.', 2048);
  THROW 51190, @message, 1;
 END;
END;
GO
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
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
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
GO

-- Step 16 of 17: check the result and allow writes.
GO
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
GO
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
GO

-- Step 17 of 17: check the conversation content objects.
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
EXEC conversation_content.validate_install;
GO
-- A step that failed must stop the ones after it.
IF @@ERROR <> 0 SET NOEXEC ON;
GO

IF OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NOT NULL
   OR EXISTS (SELECT 1 FROM (VALUES (N'dbo.copilot_interactions', N'id'), (N'dbo.copilot_interaction_keywords', N'interaction_id'),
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
    SET @model = @model + 0x1F8B0800000000000400ECBDDB72DC48B22DF83E66F30F323DCD8CED53AAAAEE6ADBBBAD6A8E512455C56EB1C9C3944AA79F60203298441309A001A428D6D87CD93CCC27CD2F4C44E01E111E775C524ADBD6BBA884BB8787FB0A8FBBC7FFF7FFFCBF3FFFF72FFBE4D56754947196FEF2FA87EFBE7FFD0AA551B68DD3DD2FAF0FD5C37FFBCFD7FFFDFFFC5FFF979F2FB7FB2FAF7E6FE9FE44E830675AFEF2FAB1AAF2BFBE7953468F681F96DFEDE3A8C8CAECA1FA2ECAF66FC26DF6E6C7EFBFFFAF373FFCF0066111AFB1AC57AF7EBE3BA455BC47F41FF89FE7591AA1BC3A84C975B64549D9FC8EBF6CA8D457FF08F7A8CCC308FDF2FA3CDBEFB3F4BB4B2CA08A51F9FAD5591287588D0D4A1E5EBF0AD334ABC20A2BF9D78F25DA544596EE3639FE214C3EBCE408D33D8449891AE5FFDA93EBD6E3FB1F493DDEF48CADA8E85056D9DE50E00F7F6A0CF38665B732EFEBCE70D874D4422FA4D6D47CBFBC3EDBA1B43ACFCAEA6A9F6745F53EDBBD7EC516FBD7F3A4202C9C9DFB3F3A31833F3B89FFF18AE1FB8F0E34185BE4FF30C521A90E05FA254587AA0893FF78757BB84FE2E8EFE8E543F684D25FD243920C6B82EB82BF8D7EC03FDD16598E8AEAE50E3D34F5BBBA78FDEACD98EF0DCBD8B10D78EAFA5EA5D59F7E7CFDEA1FB8F0F03E411D5006B6D95459817E45292AC20A6D6FC3AA4205F6F3D516515373A5B365512391BFDB32313E713B7BFDEA3AFCF21EA5BBEA11B7C0EF71CB7A177F41DBF697468F8F698C9B2566AA8A03D22B0A6D3F56515BD605D6F9434CCAE6AA2897F5294EB7D9F3BB22DBF3A274383F64A67C77D9737987C2ADCA356A299BF033721473591459217798B9C77E7ED3B74E799BCDF3DB24AC1EB2628FE359711655F1674C61DB763FA0708F9B2D28F4D47C55682EDB02DF665982C2D4184FD761E42C22BB8F13E42AE513BA77157173A8922C7B72D6242BB6AE322EBF44287115729B3DA3E2368BD3CAD93229FA475639FB88B6574F5EF2845FE22C4FA2A8CF3CC9EA5DE74960E3414FD2A8237D6956FBD3432021BEF42086FAD1839CDE871E8435FEF32089FACE87468DDFFC446FE23A2F926AEF79113570A01779AD0FBD08ABDDE847AF26A2BAF7A0349ABA8BA923A9BB9C4114F5303A6822A8BBA43A7ABACB21A35DF590512E834C629CE754EFC3B26A87DD62810CFF3FC2CFF18E0E6305557AFDEA0E25F463F918E7F5528864901FD43C6446779725D24906250D36D9A188888E991EFD87B0D8A1CA72C6532BA73FB721F4A7698B1CF3B778D61AC5799828161FF09F1E161FAEC33899BC10D2823EE65B6212D3E585B33F300ECEB657DBC9953C8BA2EC90569729F12D3FC551C5E2B20A93735C9844CF9F7CAC16E1C69387E90BF9C715BB5A22E7DC608CA21B8CAFEC33469829F77598863B1C91CDB808A0CF89598B1743CE9B87873842EFB388362CE362B1AE96BC17280F8B6A8F1BAC21E3DFB2FB0F7195280D0B760F03D70A7B091AAF47447DB7C07EE3FA018E4014F865DAF57681951BD230BAF59FC4AA0DBE9B6AD61A1ED6ABA760B46A3F8875EABE9A6AF41E43372D3102B3A7435E827A3564042C3529D7DBC3549D4E438D01D2B672BAEA376D1DB66747C098B3F95D6CCDF6A3A931C79100568AA563741B7F16ABC8D0986ACA445858558E90D195F92E56962532D5761424615D193246D3D157B19E6312732DBB1E44A6E38088D3B0FB06E9D713388D8647A1597F503C603B8D8DE1B226D88B339AE70CFB36B3194FCF79F2EF7AFDDB8F11CCBCDBF29D7CBB5EDF72E322532773024EDE86CBA22B778E3BF903831B8B520DCB0DC6E31D876A48DEFC221C61C0D43683A16966137A7ABBAF180E649AB4C101DBA9E5C1656DFEFEB12F6EB295B2A5A3393BD1330BE563EE139AD6E9676E86ACEF6486F5E4E1757A98B445666DC1AC218F984F5E5EA7979B85959BE20EED0C7DCCB09E3CBC560F13AF9C1DB67175F9D9707584E55DD4C75B0B1F7753935F0FF1D6FCA844BC47B8B7DAE7CE67146E72821C9B8D32E32D3DEA28AC68E87F9C096F01B4D5134E7E58140503F27EF2035371931F09A9B7191B57063B591312A855759FA2513903131A1C5D1F719E02365CD604673BF4AF29D0231517D459D7A80AB7B42DDB5C2E22A87B9FEDBE13495CD2FB54111B08748C26411D6CFBC33E5174E84B60B560C83338F42527E50F7D29E89DE203154E2E925D8471F2E27C2D6D24ED1433E0B2E87CC7CB89C64D94E5B2F0F3672FF7DA3687FB322AE27C3C2C99EC1ADD1D2A692B9016F59F5ECE60B545FD5A64875C52DA8F3FFDE4C38EA8F81C4748D165F8290B070B549C635CED32B2953E47691826F316388B213F843B1C3BA4C5FCC54F31BF87C9417AEAF0871FBD1C3B2CBB7B5617288AF761F2FAD56D81FF6A2EA3FFE7EB579B282421E82FC6F1E8FC5014288D64E6FAC147BBFD1F87B089B4BA1591CBBB2A2FCB0A4BA804E745CD2FC0FE16968F120BFCE5CF5A16302CD7FEF2B1F678E16D913D1B9E136F584EA301B8ACFBDA4441BAE04CE23C4C927778D886ED7F87C2324BCD37D799DBCE80C41310249183DA69F24DBF4D85479F939742FC6F7CE9073E508DA589175FC4300B6A86C11A8C848E5F8A9111BB1D2CC412EE50446F5E3B35AD5AC8A935C165DD14BB308DFF70BF7A46CC4D4FAF38CAF9B508F347E9A6BE9FE9136EDF45D577FD8E33CCCB746B2F4BDA9EEB9323409BAEF11DF474E3A6CC7C16B66096C6F8B47A0B2095920342A196DD77999A3D91F159755492162FBE9C404A680882DB108FCDAB36FC8C5515D17017134042D1B504A398687A8A4810114F278A56BCB3D803C7D1CB8D9493A3E1B2CE307DBA45C8C7B56BDA97F8E8439C65F4A1D2DFA8B2B5943272F684E2A8D97E1706788EC834C01321D7D9364CE86D6FF822DAA0B03179306A7FC22AC00CB25E40C2657A536DDC39F9EEC9647E117679AE616E6C193F416F2CF31402E5C1A2B5968FE17FE300BFF3D956418BB6DCB3EA36E6F627594B90B1D9C4AC2EE2CC17ABCC6AC74638EB46DFFBC3A99DB7624E4D1B2E6BE961EC3B84B6F761F4E4BA34DA8839B91A2EEB0E4B21EE9D78A5F203FA524D5E888FC1F89C4BAA0D3CC5EBA8C38FE2C5D31185BF937643D1DC293BF6A35C33F7D375E78F18EA28F910DEBBE5851DC939C50349430DEF579146AC7198C7A6580B14637E888EA0A31CE05E44C0635F4865DA3231FB057A88D3183EC13B2A87A187941E9129541FD33A3560D2FC3A83EA37DFBAD50E984F6D162ECBDFA68761239D609C281A3A847B7F61809E9B2477DE80E59D1A6D94401E0B58127E0907A0335DB4B9436154817B0FB4A1907EB62513A90C12714AC394A66A1349A0C65DF19468ACE8F01B17A738021FA38BD645EEE38B56D2295AC16561535525BDAD66968F8F4827596136112EBE1B5F64D8683A27780BB4BD462539136C51F6D18E686CE218303400E39DAEBA1883CF59B1952EAED7A271290D71C0B5504E7F98188AC8120ED320F73E4C77077AAF56A7522DB55EAD206A49B54016B7BD63D66CEE71B297758A94705958974F367B71E238D182C1555CA395288ABA86B2BE414C1F1C8030A7114E0C02DE2770A38D2BADA39655A221D250BEA5741A1F753A59B4F786F7D4BEE1B2165D66E73A0D2F51BD1576723B5C566BA3A5E3BAA768EC6954038734E540C874B4A65BA19E5E5A93EE0F8D2A747FB8A5057369B2A726BAEEC8CC2DC13804664ED6C9E97059AD8DB83267D875B45C1BF0B24E61B5C0E0B8EE285AD793AF509A2E976A6ADD93CBD4EEFE50EBDDFDE16D47962F83DD9615536828EBBE414B65B6F21C4F9873B24ED10A2E6BE92E6AB8E768E9F15EC4C9D17059EFE2A2AC2EE232CA3EA342F424906127F15B88DBD84381CA476A37D7ABD8E4B5A2469EF97B455FD9CEA5AA2785B7F0B437C4441B76C21D33ED1B58CF1898B062F567A15E834F42B586DF9D16A07B618E9D4B2DE4146CE0B2A8859C87A1FE8295DFCD7F5A3B15D41B2221D6E97F84E3AA1181F1911FD95EB9660B9428E5BE514E2430E78C9C1AE248D6A93DC2657D42F71F8BE99F1CFC9AFA61FD2570C3CB04E7A75B03D2B222728725953B74DA042BD8CA4F687B9920724EA43C4FC2B2245FEC860DB8E97D284292FEFE3B50F0090E7059674932F40008891FBF9FB4918F5CF7C1F4C922351A3E9C5E335A718827AEF2D3FC4F6D5DB6065E248679B1058DC858421B5C0C17EC7F8B2BD7198E432A72788D60102C45FB931484C1906AB02BC97EE4F722390AD349CA6DB843BFC7E859A65D4FC3E9D67E8234EBBE1B4F9EC0C76C1BC91FD8B76C87BF43EA7CB07AC9968ED5614DE8674E0FFC2BA405F9E43471C35837897E98FC14E6E0B21EE32A2087904B2FAF109428CAD26D196469900FB2C5E91D69261C4181FE7DC0CA04B1DBC30A545692855B5A39C3A3D5B777B51217873603BE2C14832D272439AE856D07633268BEF64DA7FB916B39FD17D3C61B41790288C888C904D0FE262C3FB2B9CD1F499EEDA542F9177B073F8BF590BCD32B53658B480A655093F6F35891FA57A11ECD27533592F615E45CF6443429404039568E2310EAC95399AA9C893B6F223C2B59A532BE9B6E7E362D96B6E00AEC0889D421C9588DFE8B509DC16753B54A49720A22BAE453500C7E166A534AD249C85439003D3391791877CBCD4FC2E20F40872C2BFA19DD8345D36FE3A2F14FC2A2C9EF8E0F6E3701C4F851A9D398002EAB8DB14B2E7C5D340159DFB135C7C9AF70594D9FB5A45B6F2D9E73BC3DBDE3A8746DD7BB2FE9DC9B9C3EFC94EE362F6585F6263E66584FAE86CBC263A9455B301E3B19AF39774C27C7C2653523D965DC4A8E4D5AA45A1DB09D5C0B9715C6DD28BF5FD898E1D9C483ECB9F8368DDD41F048FCF09BF069F81181D3189EAE201A20AE38254E9194F50E8B961FAFD07D01CB70C5AD7D65CEECF0A46CD9B99548BE88D720DEC5091A52117EFA1A12BB2C2D25E44EFAC9A99DCEFD81A2AD36F44069A716029725DAD833C4FABB18255B2F42546F77794A5518EEEA55F4E18ABAC24AF976F8AA9587CD405A5FC366DCF0E834644ACA75552A7A5FBB619E2291BEFACEDB6843D1D416F5A106C728D4493A4520B8AC258F8F7C22ABB3FA4EC6E4274FC26591B5F3FBB09479F3272F19E3A6981B0AB66FE30A0D2628AE67D3893861B4C4A80AEA8F7D606C7FE36260F7C129DC6D6871FAC027F427E4C365E1FEE7ED1CC0277E98E2ED60D9D69678B221052D3B85E0D06CB9BD953EC43B921CC208BB35DB7703EE1392E1B26A33FD6D8E2714C928FA2CCF93D8C335A281AC4F71F578F3F05022EEC99DF657B9A8ABB4ACC22441DBB72FF535EC89CDD0662D5CEC507D96C749565D24F9E5677A08C7E601FBC336AEDE67A4958D849D5A9AA4A53D86D515330B35457D92DF66D8562F86276B31DFDDC1F83C2EE63AABF36798F1B5CFC3937F59B2121643D60D4A7197137F268F9584F7C8F4F8F255F936C9C80166E3EBD3F0435970DA0AA6D904675CCA0A31057FAC544C667C1498A24A4BD5961456B5A650AADA9099A7034948F323AD494BDF113DACF4804CA9F990D65CFDBE7168EA3F649055A0A7D3A8C180D8B60AA49D1855A166505781D0695781121B57E1009D30674B;
    SET @model = @model + 0x392472950FA213E72222F3074AC7F14C4B5D9E09569DA555568363709A9276BD8BDB00A413731A7AC0652DB9E4D68D599CFD5C8B39F9192E8B1D1C8A2F677A98C32800F5E749AF00D661A9EED03DCC5D88A025414583AB0DB23A468719059E43FF9695D3BFE475462E7098DE076CFC5320ECB0CBB28AF7645E8F1D9DB88B9965C1E3C36381C2ADB439FE59F33882F2EE25228FB1EE6269ADFC94559B1337A0A6854C5D204DC768869CEE36E7C72AB23F847106DE601A448EE08CBDC9C47D840656030AD3C1218D61CDF28D4ABF0129A0644721D7B42773BCB540653676F310C0A9A4D3B040157C65C960FCC4BBABF29C7AB3712DB38EB2DE216A8BA328426589B6E319B70F800A049FF06A8D853956C75997D54B17136081B09FB0B0CEB8D02C9B3B4F5C8990938FE1B2C67B13C73469F5B745B3419F51416D35ED689AD8FA1A537B2FC7666FA1691B823D85F1176E5CCA7C763B1BC3AD99BA347756DAA9DDC36531FB740B0DFB3615F65DF636F33319E9A49D1C0F9785CDB37CBCFFF1A79F3C1472997E8E8B2CDD9B2F6FD134E01B84D233EEE08A7E701D142F5B09E850198C18B8F500211DB42A2026768AC5B7D9332ACEF27CA4A54BAB14083C354C43341F5303B50BFE7455AB3DC4EFB11B18C9FD66F71846D1DE308B94DE42A7C0DAF2754F39833CE0815CA68BB874C8615629CAA2551B12960DAA41C8BDACEA32CB1B3EB6F8A5A24FD1DC3ABE2EB1A64A02C10458B83A3D4BAA71AA52DAA5FF346DD666B1DFC8FD06C31BF0DA9868649F800197D5997FD9B5F62BB220E50904B5AC93D3E1B26E49B2A42D2A26E81DF8C2D46704FC94B386AEEEAACEDE749B1C76B1A721CF48E409D41250530BC9E7AC5ED67B6659549AE4648DF101BB2CADD097CADBCEE740DE09C9AB8E64746AC80EA7BC604028F98406B82C0F97C6FAD1FFFCF7B89A01E6D1DC02B3BAEFF63E2EAB2BDC4BE316F8EF83B999FF671E8717A8425125B87CE6EFAE99B0E9C117CF64E4D0C29294C774758CB5AA79DD78099AB56419CDEACB714F74C34D5CBAFCBA9B92C7ACAA3E2EC2D97876C8AB5DC796C5B48A1DDF5457FDE405D7DC86B5244C76F5A49CB635EDD6136C2BDB0930AC6FC36757E59679AA7B90F2D26B6EC3FA1226BBCA52CE29EF228A8BD7B898A8C768566BBF57164745795CB41A0A3C0D86E1B23C0C86A98D8D7317C2C3AE1605AAF650D3051D3D80FE31991CEB0CEDA4A38CA60C9DC1054FAA550DD550C2B2917A5F9213C83D35D9499BECD8D83EDBEE181CCA3630240F586EA835489814ED42C6396D631F15A5D5E6210E932A4E12019A45477F4DBF11786AF393B6F9C6CAB8CE92A550DD54DE5A4559AC3511CE304E87B753FDDDF0855F151D2ECB2B9A72431B8C78C46D58402A6DBC22FA29A3525B9E463812906A55659200D4A70676BD4804495D3214B54DDD341C790811A4EA975F2A32C1335EB125BC16ABDA1E72A78F137ABA0E6146365036A12168028655DC92600E698392B0998688D653E69593AD9B0989CDAA64B94EA61FF046256A443D885EBF5A2EABB91B28D93158DA8649262B25D4AFC406CA952CD35E67CD72548A648D92A5D357DD39A9FDE6960A659AB641D66701FF92BD8BE09D0665CFA2CEDFED6FA08BBAB096CA37ED273D4537F05A1DF3AC1C4E584F931AB82CC5B18C39CE498E22C635421555C2F790B211FC8D8E2A6FD204CFE81A1BF81BA88DC46A77350D7DC070CBFB1D2193562724E69C638CD3966530CC11B01855D2DB648F718E45731C4938C56049FB2E10E1FBF8E19CBF306BFC5E1BD3C2274B8AB482F37CD833D8E2F418CE599E9F2761595A01B511F71D2CF684DE6301C279967EC69EA135B33EE20B0382157F02C6B100C3FCE9790D389C5EA73F2E105CEDF3AC205304CF38E8E49EA0009775774837555890918E287DA9E9F1EF43FA2E4E63F21EAD4E36547665ACC45EB94A37519623B7956F2A6913613321C735F45AD2539CE75E24BD0BE3C455D000E2E51D0A3D4ADB849F5D953BCF76293904872EB2087B0063D351E0655164B277927E98E32AF1C048B8F13E6785DDCD72385635524F914A0BA8A3B592BFFCD91853B85A9FB0B5FD2DB90C7493AD43F00E0F469CDC2A849C015A835070992EB234D632AC58C7A553A986D8A0422D878FBDF3910FBC36EBA36ECFC286E5AF3DFF5A84F9A3B0513BE48032DD2147A57047DFA26B77957187FE7D40E51C99B00636B73888D4AEBE989F5F1ACDD14DAFBD655168FEA61C9D089A2ADAACFB79180DBFCDB62FE78F61719E1DFA14E576E820A248BCF320EAACAAC2E8714FCF22390B7B1FA74F1EC45C93904116729C2535E7AB3C48BA43658EFB3AF41EBB3F8D5EAE4B23186D488D8891E918B883528663BBDAA861BA3B843B2572E1D3C6DDC2AB56971DF4F4B2CEBA23D3E8A67B5AD3D106BF56A857079E4F5A17965CA74E1C8F69DDDAE52EBD1AB5D4D27AD4443ADA3794A63A33BD85AEF21C9BB4160CB54E755816E32BBF4D23D3AD504F2FAD494BA653858ED65877DA1B6A6BDE50CBF5A6445A5AD794E6D7FA4AD5C1C1D1D4A625976ADD50E9A8DD921A1FD7A2CF34EB295DD34A3526243AEA523ACF931BF2F17D963D1D72CFD39C5EF0514F78BEA955F7362A7805422DF404826301411765BDA2A0917A82015C566322F99D23DDDB3C73AC56F8E81FDB2E58DD4D0E29357ACB11B9E74E93C8FC847D5CECC3E2C9734319C93E3517CF90E506FCE5C8F6E6FB9344C2DDC186F39C2C244407B22F76B9CFAB979BC2C74620D996FC88ED9758D645B5B5F693DD72A38F50316A191A0183A7D7081B02261FC1E31A47233A51F4705ABA91758A0D92B6E52151476D6555CA6A0F6BEF9BF88FE1D106B2C5A258AC2FF10F3864A892B5316C7FC3E1E5BE40E19373B237CD23D68D0915A7AA0554503B1591FA689DF58304F503CDE7611E461462364D754797D0CBAAEBE145A24F2D57D218D2302F1FB3CAC75E0BE9610FB89D60B5CECA9B07D3EE907A67D0215FA028DE93B7BF6F0BFC1775D7EB1FFEF3F5AB0D99DFFEF2FA2F7AEAF89697F7CBA99238E5E305F524C133F9CA9FFE679F71400AE9DE871F81B7E1CB59F9CFECF06BE6DBD41B0CEE43E9D7C22E41EA025B6E8A0845E59EC2135CD647D2FF9000E21C9CE67DE96A509A62B5C94F02F1FAC5EFE9EB45CB99A546BF85458A4ACF31802FE61D0A49C35255C98BF1DEC609EEDEEA965FEA874A43A0FF234B2D0B529CE488CB2A4EA38A9EA1353B3842E6ECE8A1409667922FC8263E51F8B7B07C9478898CE4FD2FD5D547D86D4EA3B8F438C4CA53F53A9DEC53CF0397E5B3E7C186BBB9FF179E03CE10A185CB74A7AE71FA7ACD13DDB14AD5D47DE2B1C65B97754F617C84163D6162F9138C420E1F0B2A3458DD216238B79B5C03415DD721127EEA39E0B26A534DB0C90C15D58CADC49D958E009D47BBBC697B8B8A389385632F6539451156EFECD9C3252F22C5C3E5AEABF2639EDEDC3F1CCAD1E250B7A67C8C57BB688421C1903C1D4273B7FB0E5F8CF053F8D26BA517E10B3BD533C457BD73529E25C9599E9B4D1B1B56B2EBF02923FBFE96BCE8DEEC720581096A86FF5CF557144E49E5C8D4BAC5B54DFCFF80C27DE92A845C8A709571F9254289AB90DBEC1915B7599C3ADBE5E6502559F6E42C2645FFC82AE42AE67D96E5AE32DA66E4450EBA7715731D474556660FD59FFEF25313A89D21B4DD395B9A4E165D8578EEA2E98C5ED90128A6743E16328CED623D1B13F5D9D0640CA485E66230839FA918AA2F9BF91DC3F4424F6317B82C8DF990F10D3422D1A328C5D6F18FBE275AC663183C4E9B65EE7A9912DB6D45DB09A6B7299B119BB3A066D4B839DCEFE3AA1ACDD4D4A784CE3E63D0EE10244374ED503BB65C24F9DD2141D761153DBA9D691B4A3A4512093A3F8F568DAD8EB4615BDF66D8582FA677A66B1F997359BD667A55BE4DB2E8C9629C62F338E9107F82C748059FB96E5C44637AA38CB607EA630D2D07B490A61D8942DB9ECE54E31A496A6D5B3A40D3FAB35CCB86C63811EC01B80F39125E5301DA91BFE4BA510AA771DAE53E8C93B3EDB640965931A980EF86624E81142EABB334389CF072C5C6347B7A3D0C33CE9C4E3E9E32E4C36555B89C4593E35F7E891EC374874639A0DD864C42914B82A01E9B58B4FB8ED1615093D1830C412CDBC1B14CA46CDB5B0B1D0474DB2A5AAEF75132387546754B4B06C2DDB0CACBFB6681FAAF52BA04EF27D9F773563C2559B8A2C6C0230068095242AE19C8A9DDDA40911DF2F2BC089F93F32C7D88ED96CDE84EC6779CACD3D00C2E8B98ACCE00377D56FCAB344A0E5B6436C7D486D0D52E25594E1B8CEBA367C8B72452106D453683BB9ED32154E64556BFA31E907C596515EEF3A98EBA5A1D4F3A1D3BD268CD313552B06F6FBE4EDCA02392E42DAD64133B3F05EDC3E8314E27995508E62F18EA814D03E0453DC6C376A9B514276ECC729E128545F4282F49FF6D1BB21B9BC4588BB33CC78D26AC0C339308059C5A2D5C16672CC735E709B66E0C5E464217457B76C676FBB31EC7B1A24E1082CB22ECF58EF6F62A7DFB52A1E12E984566EE7A3B8DBC11C866F0B410E649CCB7740682C53E77F04148C0CDD8C4548E4F9FB522DD8F6AB2EDFC743E53B3B9FF1EA367B4BD292EF1EC9BDBA236CD5EF39246CE321EC382441E528B302117D6DCA591D7687D48FB36C386FCD8948C4E12447C1F97BA2976F4516583B125E538850609DC8BE46D584E3F4BBAFC12465573188559CFB1C58221104E2880CBCA8ADD449365302891220F45224E768EDD15F404834034F89D0F3CC38F6E81A63ECA4D87419E062D6289274CC2656D50CABD9B60D19FDFA108E1DEC88BA4D08742CDB3B2CD83155E64B5C9F15CC57D53631F718BE4C73E123A3E04C9889D4212BDA7425E67C8D2144515B980E7B2E9CB893B4522B8ACD658AEA94C3B63FB4BE33B808300E39C9783017D0F710919877019ADF9F9C45A96A6EE3DB94CF5F6170DCD3B52F796798BF57FC88ABDCFE6C9C93CB551B82CC522B69FBC20D496E52392DD7EF65312C91F8AF6F161EF67B6D4371D1F9DC609877059A36E62B2C431B3A05D98E3476B53F25D5C94D506A1F4ACB21FB90D8A977610C18890EF1A86DFC14E6144E465A0E6F134A950E4377B480F1C8D291B26F76CE464EDB3DEA22585D83F06273FB327C404706C4F450BB60AA303ACD2616A670F83CA0C995495E969352B33609864D83A2E4D367415536A56638A21ECC0ECFEC6B09DD0D3E0012E6BC993182D92E86EDA049D172FF78404B82C1F77492D3BCA7A3BF5535C3D5AE48524B16A02147BE82879FC297A4B2903189EE55C937435822265FD8D84DCA456D29E4756A731BE4C6BC6726BD56FCC64524B86D3C3CCE040226985DE25D9B3D7B55C91DC538485CB22863AD2055D91AB652BBB727AA03928984C5B3D91635AA59A47AB36E45F2615A1F47E5BB3E7467C6ABBBA6DF7B4CA36F92ADB0097F2E5368050DD347D2FC00D447B9FCC40B2BFD92539615FAA98281C265987739B25408E95CE143498D4F0F73663D0EF67C7452AFB5A9EDCB45613F4B9D32C56480B38F5CBAA58E2B66A61114BBECA150B2908750392CD1A8636FB74A14950AE323E013C569504239597750D79;
    SET @model = @model + 0xD9AA050E136EABCA7B5FF2787B7511968FF759586C3D44E781B4532886CBEA8CF4B5CC934822EA320F23D31C875E66495DE170B31EE032189033CD5748256EA662521FCD71A09E87E6D8493B354723F41E5373344598EF213923F19B9D68DB06C1E62926C3ECB07C1732C11916C6B5B2912D4C0A45506F63D7C10846B7220316453DFA38AF558D9EDC38DD2A85817E155A7A85FE35999EF20DADA9E65A1DF0B82459270C50EA55C16F67DCDAD8438CAC459DBA61FD38784C7D30549BFAA496EFC58BA31B7D378145D6EA5912A8B973744EED7C43B32D7D40C5DE287970C7756ACF70594D26AB8A1AD7EBD56543F79ABBF6E456B8AC3E44D8868C11300441A3F6413022EBE305FF950B150212D3314D591F4797EBD7900874A35F60BDEACF8E912BAD68CEFA3B14C5798CCC1265F67FD0E4F7BCB0530B80CBEAACE57A1DBBB3769354DF589E643231960CE098F57AC0F30DC1AD2417205ECD63BC96DFCAD4ADD480415A9BEE279D6AF4C47E9AB18FD67B6AB492467BA089EEE583711FA371E20D2F7916682AE7EB3AFDAB7456E4E5C10DD101CA5D1A93D4819B085BBEAB8EE0DD2BC1D402B733DBA0E623EF05BCCFD92B260F1FC188521037860470C01851992F0935D1463B7E9B87BA5627AD50D756D339C1472F92DD481D7F9118D67D03946EA6D2E7653D2E890342BF9D5571DB0567C070C09AB39A9A878E9AC5B4813EC4090AD0970AA5F0640128956555576DCCA15D3D86CDAA8A295D3133AD5DCDA55931426C5627CA615A9DB842FBA082EEBA42E50DB8D4D5E988B5ABD3739856A7207540DBE0993C8A6E50A1119FBA4A0372ED4A0D794CAB752880C13D5016A55757039369AB4F683DF52E1BECDF92244EFE84D053F2B2C19D8ADD4B75A3A784E5F24F5301B82C622FD7DB456D465BE2053A1EAF85D9BE092E4AAB6DFD72AE2761B7186C2439B10751BFC7654C3DB5F3A198EF04E98DBCB324C9E803EF7EB2AEA759FAB2CF0EE5FB387DF25069DC9CF3307DF1246D8322DCF289B07759F1EB0195956FA1D7687FDF3C72EE2615CB2271ED32DD0EDA99F9A23369F48A3E451447839A4FD4B780E4923E06E6F1D4D7F84BE50ECA3C752DB240774AE63EE9C28E6033CA79A16D8684A66063E2D73FA49492D0E23FA53B8903751827357189262329A7F871046D8278CDDFAA2B91266C171C38829AB46F0F620AAE1D0064A6134FB001F3F2D9862BA6D050D4BDA1FE9A64F76142BB6D22EC027D8E231FAF3649E59E9AB1B4196F3F91A5156656A8C115A7DBECB9BC7DCC5264C18E07DF872F167CE78F18C7E86663C17A65C575966E8B2CDEDAD6F33A8CEC8D6BCEB98E983CC33845DAE2B990A7A6E6DF1D56B3F80C85FE83E029FC69E4642FE2CF98F1FC31AC9AFD6B0F4F33100FF895788EE7301EDF8C709774B6FD2D8B1A71E519367ABA453E5EB518C9BD2976611AFFE145F004BA4EA1E6267A44DB438227E6290D9413A80D15314935EEC8421B59769EB2225C213EAB42F65CB38B4341C3CD064559BA2DDD7AD8DFE32DF22B71131508A57482ED55EE6D56B641CC718DF90EE5C98B1F511F719F9B7A52EB1B1E30E90E958C06491E87471F5082F6A82A5E1C6E3631324E03216903C516DA1CEEF77135580FB60674EBB5656E53D4DB77FBBDE159F301DB092B70599D65BD3A571414D3DD811C2965EBA63ED61A13052D4E83DEE22E34AD9A0A1A96EBA333F958381FD5675E84B36EC19BDCDFAA6AEB49F1CDBBBED5053DE1E0DA9DE03B7FE74E44649C2779E87DA5AE0CB558E1119154EB31A5F17230700E6958C2C7F1D923E69354B98FC01923AB91C848309B9D88F926D7CA3DB31019AFC44FC8B497203CA72EE2140B2D62A1ACA51258899A69FBBBB035741FBD36D05AAAA075761F24CA38B7CB7F86B885376BAE7E0E8900124F8D58DA8897D91B72DC72B9CAC3AD159B657937D52386CC69AF068C2740DBE3C28B8C8E8B3652620FC1E7D7223BE43E630F2BF0147AE0B2C8CA23BF7C6B7571997F6DDB420CE9D67CC8F176D67400A9AF2C8A0C6A2609266C630A466C6C489151038145CAE22BBC58C59401FF2984C06591FF2FBF433DDDFA63ED227F279C85F24ECE87CBFA5AFB8F6F6FD4A83A850C530181DDF9F4F1595966514CB51D542168AEBDD0B033AEFA65BA7D556BC012F62AD6618A54BBAEE0356EB8718E9B2A56E097D7FF07674E89CCEE9E7C2F73A81B23FAFBEFBEFB81938E1B3A22AB9171989C639FE0D011A7151F15E2348AF3305128C2F069C61362FFAE04F6CB05CAC92982B452D855A7E8011BB96AC76BD115C6C43B95917E7E33408A068070396151D1C564A9AF7B3A6FF0198814A0A73EFED629372D807855E6C20F6F579D927BAE65D1F3B7ECFE435C258AD8D35279434E2710C04DA7D6B4A861D5980B33AC3D75CA6D7916C5CBFB3842698988B7DE67D9139ED334BF48F103724178E2184C0106972800DC80982DE707D6353FDFA4172841157A45060378CCFCFA3C2CA370CB8F5CF03060EB09A7CADACC845BA51F75F4180859199469243343D578C038398847834E450C5E2B748775580CB743BFE928D13EEDB45C477D1DA6E14E81CF96C85B37DDCAD3849CE7DE99297DAECE9931A24EB10DCBB208B97978C0387F4F523C90844B52C78E69BDE185110BC08651745A1089559A0B4B623BEB943EE65C1659248B03BA29B0929F71E515730586D81BB658B90270B17A4E8B2C40A1B9A005D859A778867559703587BF75A2D688D41BB0C652819835D6725A6009159A0B56421BEB0D91068C4B43AAD92C2D5E5480EA083DC2A997295C53A59F6E8A3BB49B034A9C32F30189B3ADEE48BB615B0C4467797E9B84D54356EC85FB0890FF157C2288C12C26C053157C345346CD8ACC80614D5F6A4F1E85DACC80E57AB3779002F6264785BCAF8559440866A94D702B294900594AD2AB3F59E4546B3503FED44ED09A45B44C8BC552AE1ED2082AA49E1C752631724298CD1CE1A4B65EFDA2D8D91F87029D5D80A9B4C1AE52CE27ECA3052C5AB0D02F55BCF92E45B827146A6AA685472116F47B5C3DCFE8680224849F2BE48509795C202BB601F993EE2B81B188A71586BB8ECC28D009848B90D62AB9BAE1A0A402730448D8373AA5B73C6BC0619BDA42D2F30A882741622FFD68662532EDE7C521E71AAD4160CBB4281237CDA3704D2A177948648921246EDA27EACCA0C8893F2A2842DACF0445C8373AC5B73CCB4E89FB4A5C67DB30A1D37ABA2D4CBEB43FE9E053C2AE40EC98D312BFB2E2817EBEABDD9A91AD51AF79B1AEE167DD1141CBB752F4B701D50E7D6D685806FB6DE900F481BE62EDC8676AB538F0191FEBE2BE615B03EC9B9C19CD2856679C3064986828322A0240B078DCBD2A000BEB31F3C044E42D5D98D65C8BA2F45D18278702DDA1B0CCD241C39322156282D02AA037452E58E411A25755979910ACF2A22E8A97C52F42DBFB307AD200ED9012446A43640CCF91F063C4A4A802730151E499E3429F7C9F89A59C0C7DC7B5FF0EAA3E37EE8E6B8FFD314C5394D0C7AEC80181E6DF30FAC4F4420C8E498D600894220063937A9C2ABD3E4CCAEB310732E5FED28A8B35CBD210C5DAFF1DBD3CD32D0D06590A18C19C12D8F64C16C0959428EACDE50D65353056D76A3E40AB7D6A00ED96754510C7FFFD249DE2431C3340BA2D4900E556ED238030538B45A0CBF84C478786650550ED92CE9A876388550EDE3E55AE0D7AC1328F3B22ABAA352BAE557E3DCE98DCD5AA03A001DAF8FCCD13429BCB033DBC2A0E14B14A30B3155906C5ACEF74B418A6705F04B7DDD3147728A4FE53CEE9400E1166396213C8C2251DDBCC4E59931910ABF4DB31CCEEF84A74C0D24751F7C7F480EDFE00105BB604A26389FE4E60AB155B0480AC2374946879560441E902AC987C06E81DD77AAC5CFF45D079542BB344FD9BE714156540FF23C5E3901042624D630AC191E4A3029F48F399602772874ED194610D88A32F7D6BC062FCDEB747BC8D5E0867045FA087388D45F17455C01B56615EDC0DBDA25372FBA0FC62A8EBC6CE2AD80D0921DC01730615F046A28F1479A23ACC043D9167568FBD46E90FE1BDC1DEE7985AB2AE53135A2CE930251CDBDC585A8BF95672C47E3A8639F1B802F83F83B8A3079D11CF84101D970300755C8195C35558A3D9412BF49F56380DEF97832DF6E953199C276159925F4A18AC2CA510A294C8089B9C58D1DE0E2142DB4BF2506E5A95036DA7BB2E0FE93507AE20536B05C28E6B3150FD165741B8935D8BEF284420C21F4D10D4CB1220E76D913D6BA55530AC5E24BBB2D51278AA5C045DB0125CAC72AF982291D580C657F594D9ABBC57724BDFE392D6B126F154C54698A086F5CB60DE2B98B419D57255124521B5A76AF3720516D04F9F6868830CEECBEACF9E6A9909BBAC26154EBADBBC9415DA7BAF5D4EF6382B692EFD3199A7DA0E048A9C89BF6A66D237CCB2D7DEB639A8B2660F09A12C7B1697A738D1D6097C0C1D5D2AAE480E683CB9B8842F364A8CE754D1777182DA242CED90E6F73039A0E05D8C12F8489D824F641090C5C44CAA7205A61BB2502252F3F5CDAC346B36C32858D3B73A9A5086C57247C115218F289B436CF4C4F26CC01EBEDD3C8C08C50A57B3B46AB12884073ED4D183BC32BE147C4997709000B5F9EEA9F33968C3CCA9C3F984EE8332AEE0C1534B20AA167D6E5ABF5A9D28510E71A2C3EADA0FABF10C4D85B5B74E91943E5EB25D3C6324C8D08CBF7B6A174492003F02283AB58B66E9898CE37F8FD1B36A35B0A5F3BA16D80915D45760B9E59B0BA0F77C2B85AC1B744AC6965C7AD559FE14DC90C82BBEC0A7E0C6CBCC13BF082752663EC418BF0727B0CD72497EEB3AC846CF3D8957E8E80F82BD0365DE912B6FBFB50F53CFB33C4EB2EA22C9EBFCAD67F203C9627271EEE711A559EA676121A275E0243F131E37F599005AA6CC1C98929A5C4781CE4AAB41D96D861D2549DE27249F18654D216294350ACF86B2B1320BA06C6C724D94D54C4BA3ECFC31C4AD44BA91CA514AB045882C7035902DDCA2A344B59653A38A57653E40F126D6299B32AC0347EA64F5627243442952D303652C97915EAE9016BEDC12D1CBADAEA3C0C2F9E799807B8792B0425B8A0DDD2E6BC03371E7382C090E672260AF609D415D1747B858F7B202076ACD2A31FDD2D1715087926A4E37E6F4F1D4334D0EDD415192AE388A5059A2EDA83AB38DF7444A2E30EA13B945478D21DFEA80297FDA43C2341330C1173FC4C09CF6B6AD8E920B02D3F4798F21DF62C0C4B5B83B244835EB1D9389C0D75098808E11BACCEC56ACC40C30129BF4A866B37D1338C856FD05C45387AF83783B0000E98421EA30EF5680C4D49AC8222CABC1D506A565DCBC9B19DECB2E85291827C61B579CE85C005B97D9400869B7002021BFE8A8C2F22E8DD24D85A7F6D9DBAC0A2ED3CF7191A57B8D95182193049D1DBD053CC56589CEF866CFA838CBF3613DA646A754B9F99029F587D6D4BB675B07208D1FB4D4E25642D4E5714B3D0D165F50D4D36FBEF5453D8F1DCD72A3A83A24F059A086B46727C06A4757BE5C78B60CC6F289822BA8DBDCE115748E8E22987CE9C04AF567D73A348F23C878251815B259A0545ABCFEC2CE4C271974B49D0FBC;
    SET @model = @model + 0x3AAED3D1661D071CC4B5791F97D55585F61FD3F8DF0732F1B3C2132B653160738AE843FC8ACB973D13BC219D97063AE4541DBD58DE7582DF605F53296031C87F05DB9FDA15731CCBFA691747BC310A55A88B8096086CF9176C049D0A4710F1796D978EF5BC0B4D76B0D61BDFF5B7FFD5121607F71A4F09E86BBC16881FF3F90179CDC8CD43E90D0A03218B83BDD5431FEF6DF597853CA3F75A50CFB8D504F80DEBBAB1AF7390462D6171D4AFF1BC8DBEC66B01FB519EC491D6CC74235C4FCA62705FE57EB999AA4B63FD6BDA49AF6B78759D6D713D9AFFEA217CCCA3C47323DA16C64C6992382D2E68650B2EE2EACC0D6CB10B75B4A00CABC2AEF18222CF371386BF9A5543B83E8B2C16C20E3DAE35C2AB3AC9E16D72D8C56930FEA726B42512D4201F95678D75990AB2E82D2B7D6DF8D7A8E3EC215DC3F55A1BA723CE35360CF3800FB12FD224BE9E5E4055AD653A0395B38FAA4FC0B22AF4A50A9AFF6AAFB808F854606F486D512E2A5102EF417D6699634AD49B39524B5CA305CD9E6D5508358DCA02BE9910FAB50460497D9688BC12871E55C8EDB30B2724476E822EBF5464ED46F3D821CCAE82F790D316E392D245CB7DB794695CC959C2B15A4F1DCC8893565AA157ED361D85468CEB44B3F6BEBC9073110C437BF003F8CEB7EF2ED56EE6A184D445BA785DCD1EFBA836A6C30988D905B07A3768E4C59B0E30A6C5EB4A860A2A671DEF7861234B862DE59A3DB26E8E2A97B65635960CBF1BC3ACDB847E7DF8D53DCAC432CD8EDE637A4741A7124B42F7F8D2D38EEA708D1079212AB849933845CDBF8C502C94A00BE9B64047548B75103D8935AAE651805D5AB785902FF5B98E4E23C6553608DB31B480DFB131588CA4454AAC66302D516EC9F1B4C471C732A4BE4A2B5484F575CFB33CA7CFB0AAC02BE2910076406E11B48585C1C01C9077D5997A9D42A6E27CD156E6151D2D5A9E3521128BFC8C8A9252E9ECC5C97867412857A81652B96ACE895848E565900B794D73AB6EC4BB26245FC8DFEE05396641ED05F8D02F4FACFBF4AF47848ED55B0697636FE8E85073AC098383BF4D8329C33A0B2AD932B5E0493EBECFB2A7433E2B44015D97C12AE02C2D65C6AC6B42EFFB30DD1DC29D116C5B9E59F0DA1526006AA7FC9CA064155A068DAC0F74B468795685BF2C0AD51960798E79B05717A515229B8ACC8AC4917A0BE170E40D2D14528E1561B07DC9FDA3EC3579399B1E1A2D5E9A5714ABF9EEFC6AD65315F55804C2223F6A6D2060FA15A13868D16510DFDAAACF114BDBB2B48229D052D68863B662CB8461C6933A4A342C6B82B061043608BD8EE0350BB653F5F78B87CA638F917F472FCF59B11D4EE50CE026E0D6035FC3E8864151E95AB1F41882A8A4728B005DE26AC3F9FE0AD18FFFFB89C0D11C7B0DE702A86F4B1620BEADCE11C19CA9CDA210677CAAA34BC3B22268937EE65388FFB90F8B27D36104CFAC07F0119F1BCC052A1CF1D40EAECD224887FD7B2C43986B3C54276B7D064761042C125437D41620169573A4D7D12455D1018AC7E33012E7E968B286133075FAFEF3026DE38A34A18B304E5EB42233CCA97C988161B27E9A4158B866409EE84506994AF34555B56F8E25A47E240D8C2842620C4D6795EDB4E009324AD029E2B100275CF4B10D169435990FD24A7F6A237AA947709AA7F7AEC32A7A543D2D22A0953CC949C92CDEE51C89173FA638F5B320124D66C096C4CC3AA577F659FA71D7A602EA97C000FAE9B0E5F8B8D7D2715051192D88BA5D1B57784C7FC4BB0A88EA3D423CA49D0C9A6B789358A4C9DC61EF185F271E5540FA34314739199E167B9118D4626E241DDB5BC4975FA2C730DDA1D1AD169D5E54C528C29890C7F0E692B2DCE51ED0D4556D861E53D73B8E8B453300F45794A2224C0615D141A7944B044D9EC11097F2129703A5965E332052CB23EB87E34D8A2E8AF833A25371E53A8C905A043F96D0A40716177234CB2C52F567E8BEA53E5AFD824AAFBDC1F2A08C498E4EEB654169914788D545970375FCB77EE416BB20C3FF3B14097CDF7848244466617AF37D245194ECA1D809529A30D036A9E6A14AB2EC894617FD062A61129A414C6FD44065451E4F03D5A8C51C0D54C37FAB6FA0B7D9330E2F798EE5A428AAB222E8FE02812BE111E196233741ACAC2C016029F96D12560F59B1070B5C1EC21AD59A01C11A8ED4D1A2635A6C81A3AD4870997E8E8B2CDDCBA68D2262196E6DE03A920DE114D30DF59D6CDD4CA6D48C2813D95B6B2ED8B32D0EB0BE7D74E8D08F5C9D21A60F925D5112EC1D435464EBB1485064FDA6A344CBB338628DD77C558C32F4BAACF92ACB5D6E794D57B51956D874BDB3FE4536714DCE9318FF539AB742C5680D509D100B16AA1C8CF6159BBCA357293963145539496B7CD971AD2C9A6A8F01C46C3302D5663C30352E17ECDBE5FE38AAFE7DF31816E61BBB5ADC327CF28C362095177F9407A98CAA36E38041CBD3FAA38615C25E3B1A4B781781FC3A82B386623346680D1F1D7B98A63F6D3FC5D5A3749B405BC222D8655498FD4E8AB16ACB6258EC311D9DC69C0BE3F95065FBB042EF92ECD97CE340CE0CA358C4678E6245E947BFA7A057BFD95A819EB38F699761502383ED06804B0BED4E205FE14E8442BB25B079FC7B13C28646D163110FA9499608C4B46010A59236B1EAF03BACD5B29177E8581D4D08FD7A806DB9CCA121410BECEEBB1B3A9A2CBDCD61A0E36CCB17061E3C968D0FB04A66319BE77587B251EC16286013BF271C63C01A2E118B61871D5F3C76597BD615A305671FCB1BDA0A1DF1B2B4691D9708F05FD542B5BC5E66A11E10B09206B2C6C8AF507389F0AF70E257D107182D6C9B885A09D4D7B1E66DA3E34A10FF75AC82BFBDBA08CBC7FB2C2CB6C1A7AC782AF350F2F413CC02A27A406D0C617149507C7E7BD557605AD84AF59A0B9E5237E828D1312D8D40BBC137CC27C1A2F3EA87A4D485D73CD49ACD3510567BE648D637D88AF491CC08237D3BB504A646A0844A8483251896BD074B856EF3054C855B7414E998960E9A7728CF8A4ABFCF66E92558AC492D40C895B186AE1A526A3ED841A63FE24EBA818851506ACC30570C6C8A83212886F9C4D16FACD552A16FEC0A1D2D6A8E7581503BF6016CB341715D0151A1DB52983CD2F0B84161113D0665FD1F920F1F44234F2A42604D658239815C01CE6AAA0F444125C26CEA2F7F276D4CE6B9DEE01B68647D0578F5CCB1D26975B90FE3E40E61C0938B3D41F7D7D9765BE022259650F28ACDC3B299994A5DA8C07E94A5ADD034735703CD66884C06CED1EB35C7BC8B4D67BB7A05EF8A6CAF0DD121B5149456581C495F187D225DE6C49BC8D25AFB283DDB0AC025DD2A19934D00A7E34A0024D67B56CC1D55921F4168EEF162D0EFF5D59FA397ED4B130EC900BCAF089D92AA2CD31F73FED351A3635A0EBE64D3EF36C3FCC6DB1D6A562194C55C869B1E1A652FB7EFA1AFDC0C5B1FFA5E5AFFEE07549787384101FA52A1543ED9D3627700AD3408EB152E0AC7B794E31D26BCECEAE875DA28532DC5247616259C4B1893962BB723A9F72C268C2BB40F2A59C61525E7CC26ECCB854DA89769C583F98AFA4DBCE019DD1B1B70C03BB30987250B8CF80957660EE31D0AC90014E699D958A444D1E4884F21EBC9481B8CF09204814F083D252F9B2AACF0D416FFA8612C90576E34119B9DED600544AD95546A7D4378FDCACC3192D7F7ADD6801ED32FB7E6DFD5C52899B99C4D8E6C8784E68A628F67C144AB1EB342F9A8D39A7F40E1FE1AEDEF51513EC639519FFC02A2574C2E422D47698256A018014AC9EF17E8214E63D1A387CBE3555E9319702AF7988E02847E45F894465731F90CF83CAE282AD77F11541E55D4FC35C9EEC38454A2A46F35A3CF71A4F9C68E9A55F8DE938CCB04B91AC51F0D8AF5EB3203A2F5FD7A6CE8B6C2B529A23D60F9EB40F14AF07B9CC8BDC54A936D07B2CEFE3E4C7707FC6FF85CA08058781AB0A7333A0428122F4065A7E77447FE249ACC802C999D758A6F795681AADB90086DE1A0E3FB11C744F81A97213A5F0A97310DCE841ACD0C36A1E575741831AE02761F25ABCB0CDD4410FBA8BD72BC7C970AE83D33FC06BED0EA388BE5CE258CD496DE746708A702DB518DE020CDE7C6DBB18DD4DEC74F4819D95A220869E4BB29CC3A99C714D058A56742176BFF630865B5CEAA38D651F987D6D1852F4EED59D1754C81EB9F218EB6CDF28EF6A69F8C49843E80DE048CD2228F069B3AB59801AA3AFE3B12E4FE5A64877C5887C1CF0AFCCA586114B35CE62096962B80F2B0462B45B44E9566C3B58E5F759419B02D0C72A31319300B0C6A87931892E28E2C2C2F7C0243EDB79585E44BCC53BD609E0A73A0A251E02C0D93972A8E4AFA39462521405F300CA24349928FA5695651597FC5BA9E27054147F9CBEBAA38F06BDBA4800DAA5AD13BBA8C5556577B72711F9BA77CFDAA261A408CA712A097119CE7ED3312E3CD1B5EF89872D46614851C30BD48DFBA492898F1A4380FD317F20F918CC167A5A87A3B2F0F8B8A4CB3218D7A0A2D817FCBEE3FC45522546EF85D4BD87B3C2C494B4444BCCFB2A7430E49E50895E2071C22A183CF5A9ADE3C3C608EF75944010DA939A6520A268707D14D81DBF6671C3A847A32245ABA36A896AB3A22D240E521AD8A979BE20EED00A10C89BA2976374BCAFAC28D18EDCC4D1C8550446FAA905009569E0ABA69299412C33F0E050AC26D40450BC310A138BB608E3CAB6A4F9848ECBA08E3E405923A2050C8BB2FB26720ECBCAD3FA97D1C26C93B5C182E57E8DFFEF31D0ACB2CD56C8884EF0E4559B185A4D65FB50441CDB9FDA625A4C9A900C9E9522E6888BACEB66142BB05287A0D248E894DE4C760A55B997ADE45687B1F464F9077BBCF2A598FB86F47C987F01EE89947044A7164EFBEE110091B7C3611D51C9F8774A39F0DB5233C7F472FCF10966B2A2CB42152CAC6749F0061CD2753F5DA3D67B97EFDD6BDAA179588D316D29DCDC0712382C23247A427B6A586020347A4271690343CB0AB21E6E6391587E4E1470D39B81DF52543F246444AB1111854B482099ED13DA1ED6582E8C8F23C09CB121CB1C2B446A580A34E01999E6850985AB5C758185B7E8BD54394888E9300E3D76328A58C2D5DD01349A897FA940272C990537BACD90CB3D25D50BE941512B69A9B96664349D48A91333615E46AB2F2AEE7E012EEE34769955453B942D825D1BD36052BB923D40E07DBD9FBEF617210560C24362AE65D8C126167C21169CD1F9FD1BD4818BD98A8323FB925259ACED0BB66CAC946FA10EFE8CC47DC48BACF1A8D2D8F93AC0AB6490E0FE0CF6BA28B24D79B641061704786C59CE97560444E9E91C53171534EF25BF255231CD715C0FDBBAC7EE4B3AE28BAB4229145BF6B0B8B70A029D1F60E9574790B5EDB00C96D8B02E70B30B996DB8A833840619FDD1D34C2D386DCCF6F5694C27BF1B897A5D1067B59E1097316DC67320F6E28D1DB4CEDC59CE43B0CC21CB7A0FEA945617416BD6369A6B3AA8DD65A9B4DB5015F9F812D58CA605BDC9578CA0011DB164302EC4771A725E7D02EF00A4F39C5801D53E80BAC8706B7C961174BFD3122D40E8AF5A2B422100CA874;
    SET @model = @model + 0x055310B2C6941421A4372B4C69FA2199A1684D2708A88D0A6A0CAD2AA1DB4A3010DD0F7080790240ABB9A8D8666011456A61EA157DA929D02172A9482CAC718D10197EEB1AA4215716759326718A24C24704BA9A5F61AF17F5D00AF72374AA2873A580DCA2248CB5CF78261ECA9611D45C16055F80B33888D6A210E90E9A84DCA228D9D218446C518C9E7C0BC1FACE37D887E299C9A68B344271B41685C8D6B821628B62C85CFA534892368785783D45CEA25BE435D6105AD51C51E80AAC0792E705DAC6D5799887115DF6920F3B596AF392A0CD1E98D4BC0CBAA7AB5FCE805CAF2CBA71D824D4D7882D2272A3A298DD775551A69BF51D2F2AE8EA9BAA889E4C7BA218ECC32A7A94CD17AF098152DE30A3B050DA38E5B0D6F8A30262DE2885974AD297E8314C77089EBD5D36146613B71D4A71D0488290ECFFC2C27FADC906B29592E951AFF2BC089F937A35492496A751488D776986DB944ADFAB9A4C6FAD29A66D2648846754F41BD4CD9FFEF2D379427379E7E43816B83B2E24D4180DA28B22FEDC5D1B170F08C73406429501002055AF6017BB0058E2BD29763AB3622C01E056D7EF5025780C41EDA1AA9F98D460E926CAD214455526DC8E6A176ECE5B224DC17973404A437A7B96CAB408ACBB4C6393C52BA83D76CB5646C189B5006D3360381DDB80D26A85D65EFD92A46D525742F4F4AA5E19CD7BA1C103790B57032E83F7458D9D3A2C4BAB04AB4A288C05BD086F5596967B144FE46A157B1F07DBF61537B0A4D1FB78BA629FDBD768246207EFFCE88A95DB847BAC48576C41879412B9ED0359CA8DC2EEDD19F1227CFFEE8C9624F168AA791D46BD2BC0E40B07F605B82CEFBA82A5F2D43524A0CD49EA38D8AB600E50958AA30C8BD0E11D55B24CED4234061592F4851A67364649A2A0331B4C1E2FDD73346C16257EEC2ACFBAA4518E867DC044384AF1E4A44655BCDC814D9821519F7A2D92E63231746AA0BBD7AD9644AEF64162EA9B950A19C0A52B914CF0BE9C5611ECFD17B804FE2E937E010AA99AA2340005DC5061C40FEE280CDC462E4F8CCEC60FC806E73E463423B954F1F6AA0B4BDADDA7E9EAD69DF27F6320A5BD263390323EEECF54F5CDB8AEBA76189EE807CC302051E8DF533A186120446003EE9E821F33F43711002374040AED5B3A0703742280EA0F6E5578A93C775F22687E818C0133C86B06F2898C055DF950580F2E4360CDF1BD8F898C59DFE4D1B5247F894FA38AA36B7C53D87074714F8568DB36781DA6B8D7046DD57D57349F86CCA101B612A6AE307B0308A83743A6507E4CED60054610108CB8BB4E7E4CC35D65026CC3D229EAC4903B58879524300F7F63CB8F6D98DB588065C6548ADA8C881DAC3296034086BD72E6CB2ACD6E0B39120DDAA4A751D6A42375B2472F4538A0636FCA39DB02BE8A0A76442A16B88E0A4E91E1C04BB51253AA8A99304EB3970A83C16540DE92126AB8763093D07EFC4D4889E524B20546E32F44FAB71F044231A141CD40C0B9196C6A80892E840E5FCA13B557058BA421C93945E6E3AEB4CADAA942BCC08C4AEFD860AEBB261AF4573D058813904980C1538BCC35BAC02AC399409CA883E8AFB1FA34CB4DB10BD3F80FA0258AE8B46AD2917BB24C2F6FCA08DFDFB90DCEAA8A24C300E1C2D1C9ABC1924366E9CF5F29ECC2099CC72EE3BBC8C1F82AB1D452324EADAA4A0440D6E4AE59EB19555612D0328717AE27B67777EACED4DC2DA3AD0D5AC84D6EECB620C0D6501B716CF17512E436A980BCD58F68F51AEA90C55BEB1F0905CC05445A4B6B095239509F411603E9E51584D820CBF5092814960305CF63BD265582DC642322457586B4A07180040D0A69F35A049C0D70449A758066017616997C76394E2F1174992B041601482535117388ACC367C2905908902BB0D33859872F73F53933022E3F0768380993B2AA30AF8631FB8B0E6A9B4A0A925B577CA2C18785BBD4223A966D894D2ADAF04C67C9B6008105FB942A1E2DD7BDFE61044E904BA7AA10B3865107495BB4AC0A163537403B45FAD4325AF615BF98A3AA2DF774CE0416E5DECF19EE5442422D6CC865CF91F53B30315C379007B21E9BF047623758F6F4FD0F5F769F7F48C7721DB549F5BA3FA6B05DF707603C3665D2042684868000A549EDA0C1A0B3D9A61E17F6299F02FA1FC83E231A790586A4904DC459A6E4A2E6B1027DAE576E04FE455F48F1D163BE4E2618BDD7CB02CC9305BAF02631C18846AEF99054D199A9CD301236A11D4629023566490CA1B2171ED30BE78F4C164375CFCEC89C6D76D494CB647853996A4CAE5BB9119757B38D2503C66353DDB99B9026740B8669E70486E38824956269854612A69153C811ADD36827CF33B7CC6F7115843B6043B2FF08D7A0A31159A0CE9027A97FCF2DA8779FCED64B3523605BA3FB26573302B626B4EA1801BB0D91AF5D065A087C4A66F859A1297C3646AFA6F0A99841D2432FF5DD36E930C4D56DBECAB5AD89AC2BDBB00BEADA2567F452D3A43D79954BCECD8909E515E0E8AD4DC14B125825F778648E149A090379F345AE6F260CD95A55CD84515A9008D34B1DFB6498505D071472C57B42EBBA0F4488FC3B4CDCE9E5F85FBB3776901CB61ED1C0EAB3A4221B943A7B769CA009E74AC4E625BC473CFC2C775C09EFF76A39BE84B77121A35954174C811AD08CA52213A858E06A293845A692E5739518505592C0A8A294AE139A97A63930312EF7F2A56685878F614E69D8E10399C37659789993911671109BACFD246F4E07B119B49AE261D2AA7D42F7414933F4F275EBBEC10AB624A2DAD5B98425B5EB984551A6CE26ECC575CF247BB1D875E493DCFC98C2DA75845750379161ECA7B9E48EEAEF317A964C723B12E5D4B4A5749BE0765204951719CEBEF2E06DBFD177A5C2E05D3FFD3A8377FDC429ED7D190088E483AF4ACD8118AD5FF569832F93AA3B3803B76A004A89FE420691314449C5A5E7CF85824533C7616271EFB66A9389AB6DD550EA57A96698C0568D60C0567DF2745FC62239D2833368518C2752D6A4A71536AB51E276B55D06D284578F46B9DBFDDA447A7D01A0D4AC8FF4B2829D89E6BFA0C000F70E256185B675CE7D758B1B92EBB78E01D7046D6F281D469BD0315E0C38CCFEAF63C101BD49257BB6496C38102F69B2E2171226332A787F46466F5E6BE8468D27A382376CA46F41381BB5C9D929E94F190AB866634291A9068F4D482CC4C899ADBBEC5D720046DE223A034F1FC4237157001DC4A373D0D81E2CC4BFE6A1B616C7A35F459675022B724588EECBF3EF9CF8B26CF78049307A6F04B4AA985E595D219BCC9AA3D757D4E614CB172DB003CFB0F8B5A7C9A5553D464D0B985C60051E8DD135F6E297596165E87B3C4696261C56F526909BDAB6A40CE16EB0B2A9D89B55F8CE8A7AA140CAA6ACBC8C5B32AB81DE90515B5B5AA0FE98E8CCF76A8358AFF771595D5568FF318DFF7DA0AF1B19FA811360692056CE8CBEE18AD6F7D2959FEB0C32EDF4E6AB6A5E4BE32866B213B96491192EA44AFFF297B1F93B566B3BB41266357E57E8CA5A82D6C28306B3A361A0258989FDB1EC52855CB7EEAD3A4BB7B4FC8E266AC42CE09CB6647DFFF40F02CEE322C5D29206B3A389C0342ED37A66A1C528A96E066B0E9A022C8DA4B31A31917F165EA5A895AA5F640CBA9719156E60C8356B3EE6529AB87B4C52D7B28C7C09D601D19EAC68325415B098D5D664606A6BD10587A1A3873C03F65D4F957165CCBA2690C8501B9C79B454DBEEB24265B89696E7D71746280739AD0C6284792F2E58AE05340FCD06A30780E5E616B1E8D55AC0A93270FF5EAEA6654565484C3A7A1D7912CB1A0059C462566B03E85A5B7639B00E5F2D0E98D786E5969570EA551E16A0B233F32CB3A6B125E581594EFB179AA7B5BACECA8098C9B2EE3A2B019ECC0CCDFE07164E2798F18FF4308818209F45F50D62870763AF248A6C80E3DE72068BFA6E8083E19ECDBA99F8083958B0C6B214476F513F8D65270F569CE510EFA8D8E6A1F88079365ECFA06266B37A0B65E89ABA2137B7B6B85481E94704533BC122008B58ED4C6111869DCDBF48301EBC891E90C757C9DD7E89B985E4CAEA8AB824661D906B5953281EB6E080BCA5F6199587DAE0D1FA675494945031AB93B2199980E59EC8D25C315A1667B92632FC0578351F2636AAFD057871DF83692FC06BFD3CF185B78BFE0245067F1BC097E532AA3BC33C9185D952B44C3D215EA5B90625E4469596E51AF460D3B9D20C8A8ACEA2507AF657406C5637CA3395E16AE15A18AC69A731639B53007E4A45CA6152E721A39E55F5B299CB0B9AF43D1FCEADB2D4FA30B511726449F4DD7129CB9CAFED1F3FB6D487A439160D40686CC2F961D766271EFCA4673811A3495D05FC7A46D54BBFAC559E1652A7B5BB2CAFB592C9A6FE923CD7DE6D3D53CA6BAE7CD28C3EE1C971B10F0B49727F1D3E936AF3EC7A561EF199DA5A50E8F401E41A476F3274D35B7411512BAB28609258B3A1D6329E48F26C0B28F58D83F3026DE38ABE211DC6C98B0AA21226656D615E8939854CFA172A84A54D8F4AFA88A3EE6B934A1E655D41568961453C5AA0850B9BD0AECD15CDEBB08A1E25B7514464708504D4B24BA4C19E10EADD251DC99C3C57C5B850E9AD338854B746D29B650E969AFD1AD9A878E565E41199669DD4D792CDED34DB15E551A9D0FD649E48B31AD0CD647BC3CC7129F9F24BF418A63B6472CB53C903D74FC52A32206A78746E1E2AE5CFD4127F45291E4226033514369533C01596F289ACB9AB19829050E998545EC24CF6BC49D145117F46ED4BD2E0C0434C08D74E482FB21B4B28379A58EC848389BE40BD019A945EA75E7A0333805ED778F30EC86E8A5D90E1FFD5871A04361B7E97A83F2013D9047F53D47F2840945CB8D3D1BDCA872AC9B2270A532DD8C8E8253592B0096123A657984D56C884B0B9256918C8E67596A628AAB222E8FE129950460E574EC22532609F1A226AC9E4C693C907534FE4788AFF90157B49210EF65465F110D2A96BA8CADAD1994ECF608B25E9E03DD6FEA287BA8EDA04145DADA7C15C275E66489FC63319F62A79D4353519F60E80A31EA4290B98699C26D6E33C89F13FA1430B4A1ED36AF7AC13D9755080466CA4C441E5E9BC8258239DA60F7098565E2F0458DB76F610B0790C0BA3E9AF1EA3BADE527EB9754BC26A6263795933070781323AF895B15959400FC93E6CBD0650D39FB69FE2EA111ADCEB335B19612C637AA333E54D3E033854D93EACD0BB247B369A0A28F8547597B34BCCDC30060F98D36CC8A6287291F9C24027BD8903C4605079CDA9C4D0D086E65D7876217434F997219A298B15AAA81166C3302D0D36B3D4913E8C6C3E0CD161363085C57064E402ED88AD53E6ACC31250216DB80BD8ACAD60027B779B2F0D7BCB21B8B60403C3D80ECA471E311CBD6817BF54831068A5DD2A205E37A398B40FAFDE586153D11DD81B4971B392F6507F3A47CD3CFA7F7B7511968FF759586C834F59F154E6A1F8CA93845A516121136CDBFB38D8B6F41AE6144B07918EA53FB7541E8D68DC0948589415360FF3B8D6BAF094889F338CB36A744ED6B668CF6158E31E4F53D8B3972EC328DC02EC0D7A87F2;
    SET @model = @model + 0xACA8B45A3947AAAC24CB21B55D4189B58CC7C95DB665D7EA6863B02137844853E729D0D788961911708E2F0BEAC00FE230ACAC1E186D4DB9002437282CA2C7A0ACFF434EF78B8C28A082ABC6138B5F14269F15670005A284EFEC769FBD9A04BC26C75068E80F5E873333C31C4F0D6F30222FF7619CDCA128CEE9865DF7D7D9765B207122061D36590D95DC22EBF16C2A43AA8B115897B234DF3DB5BA468FE05D91ED75AC3A22D4A8E0905E6A394D838DE4CD6B22682AC750E854029A82195B63EA899400A8DD4F9AADAFA7376A0F7D1DA7696FBD7C71AE61C00F363624D3DEDB2C4E2B93A9940697A4BE4A66611F40B872C2A53372D02863A65915A4499B6A10CEBEA8C9696E84B180E98CCD943347D645A92A29907551CD6459F714C8BAE8D1BCE97CD916213DE20AEDE9712513DBF64CE615EF78A7B36D5F04685B5F07B420158AFA422CF4DCBC0E9B79BD07DCD3197758C874EFD943A51FC4691665E4E6553C88932CFAB1DF61D2DC8A7DA924136649B2397E42E82979D954615582E93E75D874AA0A720B875A23364AAB6951B89809537FF6C5EB5EBB5170E8D454F7EA0DC8A16BD2B9AFDF7C40E1FE1AEDEFB1B4C7382725925F44560428E14A89194456E328E5D602040BAC447E9FC64A10D6004A93CA40D872B6D2D458FA35C9EEC384DA9C264AA079F994970735B8E04AAA99214B0AE8E53732D525CD675A53A35A9A53CB9046814E5AC094DBC5B81C321B25634E59A641219D646D5D402EB2D3C72269C8146BF522791327131C96798BBB21F2C2C21E3CC50912EB556AC4E3CB5263A1027349843A1A0C4837CE92E8D503482A6E63926933878F4A828EBFB0349A8A0391C6CA08330495F7F11398747EF45DAE724B06549D7C56D7BB1332ADE7EB62246EEF0974F4851D6E52EB895DFDCF1043AAE9F475A61C527AB83E32369191007AB9D1A4854C6EC35F8BEC900F8B1DFC0C5B52CAA5AAAA8C19B62ACBA56354694902D30E3EFBB3B0EEB45842ADAAA7EE745848AD63C8A9A6C13FBFA999C92352619CA2A2FBF6F39B4DF488F661F3C3CF6F304984F2EA1026F57B82ED87EB30CFC92B073D67F3CBAB0D392AF1CBEBF3FFB679FDEACB3E49CB5F5E3F5655FED7376F4A2ABAFC6E1F474556660FD57751B67F136EB3373F7EFFFD7FBDF9E18737FB5AC69B68B4E7FA33A36D5752951538F4315F4966B52D7A171765751156E17D58626F9C6FF71CD9591A262F551C95F44B8CCAE64DADB1DF7FEEECDC165BA3EC6C47475B6575B527876DA847797F12567259B7E5257FB7A9EDC8AED0776DD9DFF1F25871BD8DDFE16A93BE9D5A000D779D348460319B284CC2E2B6C87254542F4D85AE2EB099B2E4B04FEB7FC75B1EA1126E5A60FD18D5480AFDBDD92F311587B61FAB48240F6D8303F9A22FF0539C6EB367B2A93E96F74C7F0F1EE80753711F32A1B02A331175973D977728DC8E4515F8D7A0A03F9B89DA849F91485659FFAE2FECB228C8D5C1A12054FFC4CBF8F90D834CB625BCE19A0213ABD856A6D706F3FCB6B9D7379C47BBB5C3B1CC41F8B5698F06C2A6699735504B114E053D102CE73A641AE23E346A7FD7D97D9C30B161DFFC66501BB28135AA09F9419FBFC9D3339691B53F1AE841333B8F14A1BF18B4AE2F11797B79D4BAEA9FF465D0338D74BD7C2C889E5CCCEBDF0D6C93A27F6415E3A22C4529FD515F4EB3DA3C94528916A035FC24046FE3AEC002C4C46DE2064192595B08A45E144AA4CEB411D93B5528B7F7AD8DF0C6C762BBD6AEB6114B5D2E144A3D6FA569ED652EECB4DE370C3FC4F39C2CEA754341D4E39CA4DADB86A27A4F73F2065E3614DA7898B75BE35D4371D4B39CB0DAABA69A351E1574049D53CD3B04E25781C4DAB5C6E26AEF0AE4350E361638F0B140EAD0CDC6A25B4F8BECD93ADB5868ED6F81C8C6E5E65A36919CEDB8BB286ED681D308CE0D0268F4361354476E565213B5CD440D22362B6F18AD0D472A4DA4E6ECD6466933717584668535D1D94C1419C8B26352B20011980D4CF1DC9C81D836341B68BC0FCBAA1D51F3D212FC95E604279F0348F64213977AC1C6659A225AA0D2989088D9A6997A90B26E8B388DE23C4CF895018A19D375816B7A1E7B3C0F898D06CD04351F738287AD003087F68BBEC0B33F0E053ADB5E31E242F273106E0D9BC559146587B4BA4CC3FB84D530ACBF05A8FD6812A3CA2A4CC8C2181BA0C8EF11FD5D5F1A06631EA62FE41F6CB5A3FA537D98D4ACEAE4E014BA21BF7EC6A0E12497E473901541DE10188ABF0ED3708743D796C50FFDD95018C1F6397146F1C25B80FE4C342DD08E9C5636137DF3F0104788BCEF46166E59E919FD1A24CD6763B5E90A8958F4813E9E6229F902E561519198C38ADD765F0C45FE2DBBFF10570907847F65F741453E00F2168AE98346E116DA07822C22BC947B9A40CFC77628AC2FE49AFAA8520B43F78EB79765D905CB047CC33E6A5BBCBB875A4996FE81D9BF61EFBCC71D4F5A2222F93D9EBA91CD5A573771222DFDA52167BA312EDF8F1A0F2706FAB3D292FA537D8364551DDE406937240C0459F85FCA3D8DD7377FFFC80A289F0E863E3F8A363F1E8CBA37F8B13CCBD6AE12F28DC66866FEE4E62C469885A79412BE51370D76AA7DB5AA9138CB46A590F18D3AAB99E3DF1477742AEF3AB11B09B39ADC29247CA36EE26FDB3B4EC0F1BFE104047AB3708508D0535B174F7D88F7E4EEE23E6716FAF1CF4159FF6EB01285FF215E846A3F58AC9A79182D538B92B37DCCE60DBD4BBDA5BFAF0699B5529DC1DC0208AD78E7150B58AA04CC153E7A00AD2C9074ABF6CD9D6A176FD51B0317A30BD73667C8B4C448DB0AEBBE1A94AB9A4CD25A9293ABF58BD4CE760745E95A5C2260AAA5043C00E3F731EB5579D3BDD14D94E58CA0B2FEC940C6E1BE8C8A3817F500E5E09B61F4BE43253D22CF8A2C9ADF2DC5355727841277F53783AAA382DC0BE10357597F30DFB744152ACEB1137759F1C26C40914F41D47D33148ABD24938B1D652F9BAF7F2DD4B4F61FC2DDDF11A35E15EE822764A41316F37B981CD8932958D0E7FA67931DCC92393419D15F0C241C8A02A51153ABA8FB555FD2FF388434F68C25FDBBFBD5E0D47C7959E2A11EBFB71D9701EABF181D28FF2D2C1FB9E3E4C123FD7586F3FC0B7547F7E4CCBCEB198DB7B5108B1E08E49CA6EB696ADBB4EBA19CF197D5B8E73C4C9277B873C6FDB4E394BC177487C2324BADB721B4254DE3C2BA4CB6FFAB7F333A82B1637BBCFA2783C0880DC1D605D325EB1A6F122DEF509491F4DCAE00AAE5586206629E062637C52E4CE33FF8137C59FBC170F845AA40B7AD441E97EC5941F27E2DC2FC9115B6233F9A9F262AC82201224B221CA40BA3BEFE32DD8A25A1746D9876DF8D6BA558E279CE7DB8D5AF4B12836CDA54D1AE4ED988D35F6BFA05E49EC6356755851B0742A2D3C261F32DB058FBDBD46DD7B5396B356359CCABC3B630EA15F4D3FABABBEB6C1B26F4F6A1FBE18D01A2C662DDD0A992350D5687C6117A74DF7CB4E81B9B8A09C5B6F9E5D78A94D8434FD2DAD5121730FB37DCA3BC43687B1F464FEE331F4090EE7407649F688E13565825668ED3FC667215E60BD381548284D132099E6EC01CC944E9314C53947C08EF9D535C8C44D9604ECE3F0DE87069AC802ABC9FFDB25353770E2FF5CFEB820CB96CD6E8EB069881200BB848B9A7018BB7D9AB7E3F0487B970CF019724885D2B54EA94CB1EE20B15E414616009130D401F437270E5C0267288C8EF41547F30D9BD4AC9818FB4DAE08908B781D57C0BCAFAA3D19E6281B6D778D04A726E0AD4A512B7C1BEA13057FC9B0D9304707F472FCFEECB91B53C8CDD469C7D2390C998A619E0E23E0926D54FB516A6A3AB7153861051D26CED49B63314DFE82A6805ADBA20FA17825BA3B11BBE1A2116A80239BFD1891CD3FAFB5CC67E9A3F94B6D9A8FDC342A6715A5B1E2B256993402F120296BA5EE305110E3898DBFB47D16469C2F63B44124BB8AEE973E22CE7380A1913ADC534E5B1528AE6779B93C11E96546C867FEEA3D125F1D83AC27DE38F13678B47B98C6F397838FBE7023DC469EC102C6402A6F14C9D8937C693C3CFA8600FA66D07BFEB8BFC2DC4187B2850F9F8217B42CCA997C790244EA55F83AAFE6C961DA6112DCC0FD3085EF99AD08210BF794E5D8FCDC16234310E314F836F5A1A779C86FC68DADF786D23C7B3FEF721BCEFA3923B7446E22C11A490310D903EA17BFA84C6680C541825B7FA76624DE4617BDA725B7AC6EDE8881C3A48395F0C7E5E8D43CE93387A42DBCB04D11C3BE7B8BB2CC917471FE94AD5719CBEAC69BC7996248342C71E25BF8B9FD75D8D4F3FB8A7E6110874762420E51B9D6650DB78709275039BAD35E1BE92BB4B5C98CEF105506285A2FA9B34E51C2CBE6DEEDC9244DFE00D65FE1673F7391F63D3DC7A927BE2E035F185108D2BE786676C300B300BB9A6413271DFC0F2AC67A54E81649628CAD26D19646990F3773AD88FFA72093D9E05FFFB8055A2981BCAE53E1ACA4DB2704BAB2B103BF866B0657D7B576B737168AEBC8FED9077DA6E3B82D500BF4E24EA3CCAAD5386D8271B996DACDBE44D150C77475F56E39F2D7D3BCECD3BF5FB7316CE8118A7F14D5D55816B461F56E399DC4B0AAC5BFBDC5730EB34FE692B2CF010F369353E6A5280A4BBA07C292BE4B8367ED34ADB5061162E534A98C6735929F059F7E36ABC45BBE0CA7D02489E2AB59DF64978A7F10DAD2F3B40AEC4EF5F2CE497D2C7E532B2F96A7FB94CCA3D8D63C27874776674B72C5EE7B51AFAF2B09393F8D793759C23E29A689FEF9024DCFAF503FE31305CC46E931C49F6E21E623C151F6EC889F74616F2F53BAC5D5B89B66E3471891B0240B116B83090B5E2D59B77314AB887371EC88F368204B9656A59C6D9653E84BB5F0F6C6422796A7607432B891E2A91BC51B202C05353FA033A1547575DDD402E91F38DAE143FA37B373791E7A4CC9D22E49AC60524A034CF3F3361A6FE759A9120B8221757881BAE743FAE06164423C7D4D158824DBE6821DB64BDCF5B2FC0204A73B9F156E7D3F32C7D88773421B7EB626227C86A4151C23D8DA3EB22FFC6A5468AE8EFC1BF0CF3239123A167799EC4DC191DF23655D87EB112F829AE1E6F1E1E4A54C1A283674C14640D9541FAB5943CF395A0EDDB17FA02DCD8A2EDC7E0FE85A6E4803A2A78C05E5FF81A8BDD77BFAEA61D44591E2759156C93DC4782D7F35ADC4592DBA789564898A8553C86DC335DAD6DC89D43D3836B497E9B2571C43D8546EC9CD32FE612EF0EFC562C91571C8C7761B1B4B34894C594C8B33AAEDE261D25FF02F398926664299766D482E45A64D5DAA014F74AF5DBF3E13DE2A65E65FF1D4FABEF8D8FCA5F956F938C6CA433A82C83FBF6F7D50481DEE98E5B372DAA6C766F60DE6F7436D2850AD7FDCE2E18D9B905E29DC62DE2B069153257EFE1A6AFA377DD7D74BB44907D972BE6868C6B9C451D1284C77ABF71A987B1C6C1A361FAE1B31DE29FDA0C77E61AB5F6281079ABA24912FC21C32342607C4009BB74C24155933A16281AA18BCB331DB27F782C50C82D1256F457F3C362D8BECDD32BCC692EF2A579EFD5C218EFB3DDEFA82879B98D11C8E5D4CF2D81E1AD3A;
    SET @model = @model + 0x76F5D0FC565D77588CCBDE2C7F5764D940435B8897484325D9871A807D9A1EA58E0B17EE71E1AA3C3F9455B6AFB567877511FD1684F5C7AFAF973A8B223C7D45DBE140DF0F9604821DA0A525ED1B1D520236F290211716ECCF95A7CBB3CCEC804CFC9DA7066455C16E6220E69CC61FA2B50F8B750F7DB7CEB7B2B3C1A3E622661FBB28BB5FCD8C749D6D91C04C7BFAF36AD0CBAEBE386EAF30D26CB65A9422A6C1B570ED49B6DEB4F03A71591DB67116DC677EC6911B2AEE6DE63096948898C665B828D661D81CB307A2CBF4735C64E95E30E945FD27E3531F45596D104ACF9801EE03F91094F84B10AE2985579E3DE3C91B592E1854DAF14026117996E70303DB1CCDD491320D402741C6EA07444C84F2B799550718D7370B4D844DBEE66614C2D6355739F3B04F2115ED6FBE72DACFD071E8956B7E4F48AC3F478A644D34CDB17B09725D1E2527803EBA1EEE96CBF6E75B50E0340E6E8BE38F470147C21776ED15994F7A72652DCBC1759080897622C935B1ADE8C9CFBCF962FCEAA77047C36217E36862FD557D75EC3639EC624F9DF648A40B98E47226C2142D8DDBDDA6BFCE3E833445E3C2BBE4594A5E25F1B6563D90E7B0672E13F26D8FF3E86485ED6DBD784E28D9DE879AE2A6F1A6E77387FDF85132825CD9C9BE6648048A6E4747DFC8C141F1B94CAB3399EFE3B2BAC27DDCC734FEF741808924264949304170A014E6D8F89F791C5EA00A45DC95AC2FF84BB0ED3EAD333A791CDD0E05BAC6A279C7B99E4310D59D9547B69F56B6A331B6B8F771AA40AE332C9618B17A46C7B8125C948B9BD417817448BC02C434033F7F5069043A6204947214E068B4BF430FDCD524F23BB9D96E214E340068255AF4FF446A18A7FC31C2A8FDB05ED4F6577F9DD35602521DF12B1735130C49E1975F2A328EE3076234CF026ABF5A48160DA3A9508B21B4979401C77161B3DEE66AADEF765CE496626DE4669B23235A6220ABB3D79ECD7CD60330E59603D86F6B7421D1CCF1CC4F6F7DBA22E2E43FB184B9D66F3A8BACC857A2A07C8D10C906E6BFE368047BEA3B406933751F37698247018D16DC44A8FE795DB175A4B163D6B9A1289B9C7372FE8986B10522E9633E7E38674050FF6E76F1DBC2EDC7BED47B8507D345BD427596E734C3B39FE1A540B07D90D012F66DAFD90F4C84A739642B28F4F390965ABE17BFAA859EFCDB98EAC243AA5E48AA175FCE9BCEF7083D78B5CFB382DC93F4EDC44EB0173F4AA44DE3CABB43BAA9C28274E8ECE5CCE29092BB99E45B70201F8DA4BE8BD398E455148A7D683E9ACA251752CBAB7483079C6CF225F2258853F22C796EB4B14F65E22F69CA25CAA332CBF693A9C8A738CF0191ED274391EF423CF9114A7C68BE98A4F4E940471E5C6427D883AF41413FDB89DE849FB9AC1E43D965FDDD644571479ED5FA8C2EB2A8AC9F946727230D41B0C514F533F56627C28B2263521CA1FAA715C7373FAFBF4362BDC4B6995F831F4655188176CFB6B302E54FCCAF0624BED1E1051673E1A17EDB0E0645F3CC9D35349A1CD6FC090759366959B8F79079A179BD843FD161F3C4CAC076A25DA2A1E52C768ADA5926B7CB99E741FDD891F1CED3687623D880EABEDBE8FB3EC3BF725213FAAB697E313A78E7AEC8D64F63D82DCEB083AE6671C674BCF536DBBE9C3F86057DCA85BD02B37D210B7E4510D51FCDA492280A49A5A1D458EA595585D1E39EEEEB7272C3EEA3B9E0F771FA241099E09FCD855D6315E8DC9B93B7AFBF988B6C766E0522DB8D5B639177A8CC717781DE63D0A4D1CB75C9C68FFA7390D4DF83BD304B231C295392F825ADE8F08D3B10567FAB076E66B783D3DD21DCF16DB2F97DEDBDF3140B4784F67D963D1D722F7DB54CDC69A9A13152DD33F8F6642DD58B172151270F3606DAF878150514EBC58733BF98D214C71D366A47B786878D0C87B7AB0106D1FB13EEF38A7D58B8BE922A17EE05240A89D340C5D3D485BCDE32AC0A3BA2A5AFB70CE71C86435BFA3ACC01904BD6280DE59D93015174200B4F97FBBC7AB92944AB75514F152042166485C5E21D595BFC883D9F70EA93A5C5E0403ED91844B0F445EDB1D2F5AF2E71B88786D8C8B26F77A08089B6E13D1F44AFB5E7B7E2E9CFC687E4FE6087F5F41783B58612FF80DB0763A132C89B9FF545FD0DB7AE7B3CFD7D125FBDF857FB79C5F72FEA3C1875C6D3F3300F234CEB2F59875CAE7E03D09336D1F8240DF3F231ABF878D87CB009E7078C3472FEA1BCE18F58B71F83B00C32A3B10F351CD731A0EE57531D455D4CFDAB556DE94900B0B6D58BD9E6DA594256C4B84617F63F1BC8FA8C9B6A78CF3EA413F63F1B5C2D0E5FCECA7F66875F33B111F3F08578F6253B04BB2CB0312979A6E4C0AC9B94CD6F6B8E2F17D89ADE838B50A85D6401444D3596C59D1F7963851DCE923E714B7F5F38D3D440283FD11E8A8526DD606BF395209C0AE275AB45996AF55B58A478483216F5D8FE6870B700E19658205EAD87FA83B1626F63F2024E0D5146BD7BFAA949446EA4E53FB2542237C5F1D85EF6455C56711A55F46001B3F3D07CA28FF918091D3DB9094CADDACFA63DF2055916268B0DBF85E523AB70F32978A4DF0CC699F4BC8D40D7B8F90069B99E804D1C3849D00605DB056E89B8A308DE5511DEDCFF0BCF10F8E08D3F0519FDB6CC36EF37DAB34C12733FA63133EB3CD05F4E81CA2650D1367887888A7E4F608A04DBC7293D69D384A9BA58BE8915F477E3D6558B6B3A613EFA35529B5ED8380CD6D285B9901AC91609BA6AA1B7A88833EEA00A9599379F66682EA08ED9B3E09864817F353E1E4944098E455259C6C721AFCA8F797A73FF702805D3ECB80C0E798ABBA6FEF3D7780C92B65ED295926C3034D58CCF20C308760C324A69530699BA895D842FDC798E4133C331E1C5A8C7AC576ACBB32439CB734672BD5C5B06619290BCD33672C942F7A7AC78120BA64BDDCFF4B39D64742F134CBE1A8C6C88635133EE648D1CD28F413BFC34B3F1247197D49FCCD85A3CF2BD0535029DB6850D8D718FF10185FB525E4A45481C8B21E7C9E4A5D053656E855C7E8950222F051112C7626836F4DB2C4E15DEA1E9DC7342E758E0CDA14AB2EC495E5A5613B91695A27F6415521495A214133916F53ECB727939B83EB963216D74D26847244AF9280DDDEB1486EE1DCBBA8EA3222BB387EA4F7FF9A97D664E5AEE1E1306DD8B736E0D6DBB534004610AC742E83C545E4A3D2B752B66BA111A5D3D60860516AB077CB58D5B9ABC9569996FE92124AA0F39FB1B3AF6025D868C3229530E15A79D408262EDC4F17B968D38D3EDCA2987C97870CC4FF2C9ED06D319FE654A763BB782857B547F315FB76F07AE9CC46ED06A28B019616F0EF7FBB8E2A25E3BC62EFBCF26DBC008B71A242F21AC8902AD92167E942ED88755F4E8E76DBA6B22CAFE813A807D9A40533FD0C2AE575B3CD0E2FF95B9C61C227916EFE875AFB58BE459DD35BB2ADF2659F424184DDCB7BFAF06E697FB304ECEB6DB0239273A198AB200B99C7D1A90B7C58DA353FBE36A9C5437BBCAF9064A9326CC324789941BB2B05B6E387AF32FE5FAE5C1CFEBF1D1173CB34B71A7E6E1B5AECB4696EB435D9A72E45DC0857B1730D87D1D2D24C836651772239E52E2B149128407FA2EBDBB2F7FAD050E5C60E1481D21937BF15F25BBB859FFA22F81ACB12419BB4DD3FFBA1A14FC5A6487BC3C2FC2E7E43C4B1F626E7A67060195341D04A8654CD3459215E2FA723EBB2346865ACDB57CC39BEA5172605FF68DDB1F578381789792DC24FE22C1552D90B6470B04C8D92163F70DDDB5F9E3C95AFDAE4840AE009755B8CFB979234FB01E77D2ADE520E1976ACC9CE8709C61F6C30B4D9D9B6B22A2ADF6FE9BBE547A6F3D65CFF4F4BFEA4BDA87D1639C8A4678E32F0603468CBC4080CDE1EFFAD21E63BEE9B4BFE94BF1D7044B1416D123276AF0F36A9ADB0DD99748625CDE599EE3397EE89EE14628D2262FAB9E9C699A245730774B8C1290EDF896E26BCBB47A93A28BA2DD89775ED167A55925EA558998060B448FFAD0C9F62A7DFB5221EE420AFD4ED677B7C17DFDDD74D598A40417655CA9578E69BA6EE3FC23804C3B61A76D329F2DCAE3292B40A853FB5AE474D5EF317A46DB9BE2128FE3D935D9CFF41BB9E68D9AAF06CDF7258D587965F39B8194C7B020EDBF42451A26C90B238F7EAD6FD2379F4D4593071D24A2D1171BD1A756EBDE6AB36247DE02746CA5C5CEEE0D6988719A36888B7A1B96EC5D8F2209EEE9AF2687BCB03BEB8D30E66417FEBDDEAB5B978B9DDD6BE7DBB91C4B40CC4FDFFA5F57E38AE6141D1DE3F9EB23C5426D5CA62B69A2A1284A4509FF10D9930B4AFCD1264B5D8470A70F4A2DEAEF368243585772DCDF26EF1F7DD3E2BC7D2463B414D1BC77D12669B415DEA6CB81E4C7DDF7D3207A890041CFEB927937492890A2083750B7E0400F0AE399FE792BCE222C68C8982620B405B3CB13BD958C13BED61510647AAD3FAC6BFDAAAE679E84D54356ECBD42E2B611EA8C0B0D41D380437F890984D7E13E216F0C305798F2FE6793E336B705DAC7873D77DC266F7F5F19ACE85D1B1FA1C521A2CC76C4868F21E6D1C31D70935CC27E171765B541283DE396C2F0073C6E4269100A3BF2A5E1E7633FB34592EB29154D39A0677D9D6FF0DDE5615140D67922CB2EF37CBD7D20CC985EEF1B4872A5AFA427EDF5F4D997767671EE4C259296EE4D178F1A74CDD067ECA04B94BE02888EB0695CE8EDB0B4EF18542F017F8AAB475132936609F8197F0E6CDEAFC812418EA6225BDF13B08DF90E55B6C793CEE021C99EFDCEF21AC9EFB060F7E99E9EB069904C0A656142CDF52D4CF74600F10C0B1F683832109C46EDD3452F6F7DF0005E7EFA617D81938FE83DE1F8EEC08DE0490AF2B50730DFA3B581633D0EDB0CA5AE7CFCE60971A761DB00D4F771B00DCBC7FB2C747D419122EEEDD5452BCD16B45211D320B42B90BBA5D87E98BD73268935CA3CE4DF467B6E3F7C1B1D33C66757632FF8EC0C6B8F4F898869F0E91D0C47B22A829DEFAB837D7BE5A547558A997CD8E51D0B4DEE47760C56277C98298E2E8DB2BAB65E60569BD31E5F10FF3491C5A3F3DDFB3CCF194D4E5D68737785BC82E578B79D0AFA80E5D85C6D97304F83EA41BD859779EA0F2B73936BFA012AC4DA3DF30DB52BF42166230539AD442F36AEC82BE4A9569A36E30E45711E3B0F43787956CE520B99C6715DC9AC18F26C6D509F0F34ED7B9A2A34894258C145FB3D689286AC6BF0D019C4132C5CD0301B080E34AB040380F6473330F1271829924C0F45D2EBF3C0136EF5057ABB87DCCEB35D1A937B5C82979AA3F69BF94BCDEF8A6C0FE0FD017F52401D926A784475A97E8E2CADD5495B3D4CEBE8321E4D15EB3AB3D396E46D72B754C8EA2ABA892B449EE9F2E50222AF2457173F21F494BC08451B79424FE044510E97CD2D0BE3DF4C5F11692E7F914AE14AB3576AEA8F741F817E5DE88AE87437596F71D025D703057273128FC9F54073A9BFC7C4155B225C20F873FD35A00518CB9EF6CE7023BD7B17505A44F74CA0C5DDE4344B5FF6D9A17C1FA74F22A7B6DF830413985B0947813C4C5F00E951FDD552F60645870211D1EFB2E2D7032A2B;
    SET @model = @model + 0x41112525AA4B78C88A6047E81CCBBA46FBFB26E1ACBCB03D25B4B8D79D1524945DA65B2E163CE3DF03D47C586167E1F5E63328D6A9BB38DD7E3EDD7E3E5DB7EADA2EC92B5647B4F231CE9DDB2C27CEA2AD6AC898A68DAE064FC402AC22E4FD8F75CD11E8A325F4C142F4398EC0B42D6639FA92EC3E4C34256B60C950DE64B8DA724FE8D091A1E1D33954509C6EB3E7F2F6314BB9371BE9699434C8EB6F6672F1E8E6F0452030A97F371376FE58647B74B311C88BE8A720337B6F908CB385E262734167E9B6C8E22D64C1B0FE6C2AF53A8C04C2F6A1D1036A03078B7D5B7F39C29076E45DA4D7812D1394FC85B7B903DB6D117FC6BE220FEE34EBAAA2197C4D54BF15663C19227593CBA71DA39DF0733CE2144D4CF1CFA57DF6025E60935BC042E6D9F6B72C6A0497675585E77E48947521DC3E6651D0951336948E05DE14BB308DFFD029316B49ADED26AB9E878AE9D4C9476D36D123DA1E123CD74BE9F6A546EDCA9625C03D124D91E9A1BE901EB2FA4B14F161913BB2404296308D6C52B45C5EADC2E9A2671781320E9639230F7F5F1C0A9A5F7283A22CDDB28F20108A60DB9004654B63B2F0B045F2323E130AA732365181504A67FAD2924A4A579F877729EF362BDB0E817D4A137F69B7F14CDF8E4C5EC4320BF2C94AE8C76247778944520FF49B9DD8D3A08EFF6E3CA84BD01E55C5CB9D87037D8C30AB350F85846906707569C0F350560F4F35FA0B4EE5ADC8F91F8B84B8D07963B9DE5AA2826C8E71CAB8A7F1775B1CBB0F53FF68D2F0D3DD811CA3B8609B7CFDBBE93D1B5C7C4C74109CA028DB6FE627286E713F93564D9D595573FA71DAD31370BFC09D8D2249180D7D29CA9216B53F1A183FE7CE6941D7DB976BAEEFE327D74B1D646A8CA558365431EBAAD7A14F283342D93F431C279A15626F4B3D80500B106A4BFA86D7B0A759D9BDCAD9A792EA95E75CFC56925C14A05A6C55DF9BEA917B8C948ACB9A0FA739C5FC11843E11E53980B032ADE3875AD0442BC5785E2E5C5AC9E9076FD967EDF2CE92CE5D242D21BFDB2C350227846C4F040D7CC7BAE1857E0A76E4DBA9AD5AB5556F0DD4AD559EF29C8D5CE375C74D28D2DA5D0B1D21FBA662E8693C62D090CECA328BE266DD9D694DBFC558C11D5DDF81DBC78088853CFE24687A5BC64A9D80E04358EC9068394CAB45D432C8AFAC15890DBA524D14DA64874298C3C1BA894A5539CFD26D4C3CF1EAAAFCC721497E79FD1026EC931B50357F7E2374A599B723EC3A95B36B1A7B5F137E475753119E3C4D65ADD1D14025FDF899C4D442EDEA96CCC1DBB508578737527CF9BC11B74AB78355F5E2F92D5D055239BEA5B2F77B2DC1D1ED8D104F5E6FA4ADD1E96045BDF89C5EF221FBE579917D8E53B5FB050CF648E08439828297E7091FBCE0354245A7FA5E50434EC7CA614228EC7191958E40C0023C791E4B5AA3AB8515F4E25B7A7311FB2C51868221A5BDAF7B298E3E1F08F2E4FB81C43562405A61672C90A972F3C201CD432943034FCBE26140A1810B569E2332A8080F98E0D45A232A80CA7A890DCDB316AAC0D091D94785F6010D37C7B7523CC58356DC1ADD0E57D58BE70F45A2F23A25B1F7383944E0D8CCB1044F9E26A2D6E8657115BD78986EB8CB3D4C49EC3D8CD91D3D4C2478F23011B5460F8BABE8ECE19B6217744F12CB9FA41DD0E93D2B2CB0F0508CA39989280F3E1F69E486C2691C2FAEA7B3E3EBEC7AC128F1A02A89DF985A2F5F9FC0E4BC30E7EEBC97E4011202FDD61811E4B5F60710E5D08EA57407C6CAC6788C5EEB04C364C33C200B599D7C89A4D2489500D1946099FF4CE431AD120D111633E7F21861C68EB556DB0C808649E0DCB1A8B4CBB4904CC3BD74894A8379262092C21CA35C2FC7479C532A7B0CC803AC3119E8E20AED9B1CE0E6A01B304F0FBAAE30C7C0D7CB9930E6F585AC1C74326B4C06BA022534099F6276AEC53E3DF006C539C6BBA1A40923DEB09895C34F6E91C900A858F893B24D0FB8D52C1ACA145C39B06CD714DBE383B8902A8C5354B024DDF9C4E697EEDF65FB439391F43ADBA2A4ECF9483A857D48ED419FC920B0DB22FAFAC50536EA7D58A29AE4F5AB5BB2D3BD45C52FAFAFE3A8C8CAECA1FA8ED07CB7F977523FF6DCD35C8769FC80CAEA43F684D25F5EFFF8FD0F3FBE7E7596C46149A67EC9C3EB575FF6495AFE353A94E4D9BA34CD2A5AFB5F5E3F5655FED7376F4A5A68F9DDBE2B2ACAF66FC26DF606CBFAD39B1F7E7883B6FB372C7B23564BCAF7FFD54A29CBED68A16D7030B901CAD98E5E432DABAB3DB908CD1D19FEF9EF8803440B943BF430E8F359CFB38C3F0BC6094411FC5777B6F357841110D2C4B815C9BA885BDA1651955FBF22D00BEF13D4C1EF8D5C3CADCF607CFFCBEBF433999987C5EB57D7E197F728DD558FBFBCFEE1FBEF87B2ABE2A0291A47D14315B5B2C9F1DAFAE907433DEBC45901499B2E93A5A35723AACA5C0515D9731990A3D6230F19568C0A29C3CFC8490A2A8AAC503950E1C1E111667963C8F3F68D77E939FAA36D145D96B6BA8CFBD8DC21346B9C037B761F27C845423788B563CF0E5592654F4E1A64C5D6851F7D8950E22280BEF8459F2070B2448A70EFE2E40B92DFCC094D8D37020FC0245EF121877AC787A0DE4B3EA435DEF2218A7ACD8B4E8DF71C6302F59CA38CDA6B8E42061E7394D47ACB514CED29575D5A2FB9875EEA2867318DAF9CE50CDDE52CACF398B3A4C669EE1AB5B1D1ADC3ABE3A29B8C2626BA0919C643C73EBC8D856E629A38E826A4BBF83718B6B193B7BF5EA55BF4E597D7FF17E5F9EBABABFFD93ECAFD1FAF6E0A3CA9FCEBABEF5FFDDFC645D757FA1CE71FA25B8226B307EDC13519517F25C368EA3CD1CCF27FDB875FFE77D3D9167DFACC8720EACA43BEADF3DFB84D01C33FC87B21E176006D27DDC288DE3B0A504A78A0E1B38E2472A3384CA26C2B9FD7FF643CAD6FDF7CA15B42E62D9A61875AB68E26B88238BA65457F05C35C1D910C179D7069E1CE2AD4F59C2EE5B7D7D6708D0AB46BB78A4D5DC4CB70D1297B7820B7AABA1B33E61AF1125CF439D017021DD4E104B868B345795854FB76CDD94C9311B38B16FFCAEE9BEB0DE64A0C79F575D0EE119B27A8C83FBE928E51BCDA0A5BFAAAFC98C6FF3E606B7FC0662486355999351A7A5C74803AD97A6A5BFF2DBBFF406F749D2C3DB1A5DFE3DE232D11F9F53D9E2BB2997A8ED6E496B3AAA436477BC0829B65FDF01F02E7984E98C665F856F17B6315B5013300CB570293F2E9E06B82B2E2467E430789EF9B51D957E2BA95DA9B3CD18B6E8ADB362FC1C9D81383BB7917E81BC0F624263CAFA7B437C51D9DD07ED5065C1CAFF5B935F2324A7D406B7E6B1F6835636AD78798DC91375DF3262FE79455B8CF9D578EC93FACD73D06BC6E2B1E53ACBEEB945C1FA6A3270FCD871FDA88A330BB698DF595B4EEDEF9966BE8FA077AC82AF6D985E4A0A89E11A193936A53F69C5003D6806B2BC460B7C8CC44E400E04518272F5F09C2EA754CF16696F6322861098AEC39780CCB4787F99960DA1265B97C80F067F35389E5E1BE8C8A386722B2AF438F052AE9096495E8FF34DF78E944D34CD152E93FFEF493B15D5041739F29076516B2F7A82239B3315076599BEDD0B774ECD7894B98C232D5FFDFDED73D478A23FBFE2B1BFB781F76EEECC79CF3307B22DC76F7ACCFB68F1D76CF74EC134151729935052C50767B4FDCFFFDEA0328815242020904ED871977A1949499FA29F59D191E826734C4F04F638A7D0993D3C0D91FB9936D7ABC54B697E9F6288A8F6142EE7CE37F95F4F2F68FFF89AD541492E27E32EEEF242E1F4A23B5367E34EE37FF3A85B57934E75BEB9E7319A0121B4DFE3C79CC1589C6869ACCE8B56C31B89DC7A9F4A73F8FBC363EEA6EB7F690FB815C8DDECC65881D93C6F95C8E04C4FD84E72878BA728FC2324B37B5E15D5091ACEC64E2D5DDC1CECD14126C78CC313BCBE662B64A40708F2272017B1BEDDE44681DB38AE5F34EBA48461B6CE479069F7712138722CC9FC0D9A5AB7D1FB0EB1495A1D907D67CA9F2FAD554FC6FE8FC66CE8D52AC39D077E46A9557479A46C1C84DB07EFE49BD77A99E233166051D23C69AB336B7AB21AC06E24DB60F13FAC06C433319AAC1632DD9D816E0F2B30F8DCBA24927E51266CF653BE3D5FCE281119E1A206D0442BE1EFF90150842FB5D183D6F44D3641F3E3D58592C54E85B65A5A0055F5478B8E079C235A3E44BB8DBCE2BE42ADC8D5032CBB5FC839988B5C81898B4395D20E50B0A8F355A368213D72BC299962890A90C8F637A00CBE6D0CC90DB4FE5760C0D6EABAA6CE2FB71F5981E20A5C450A45550E265410B86C7240BCDCB2225EC83239E218607349DB74D5BB41A94188F1847AFDBD9F37B66D28CD0F739E7B4694EDD6CE48D581924D96142D3F3654C62AA914DD525A6A00937FAD7ED6068CE9DB3B61B7E0ED3C3891C2E6C4387492DCE985BFCE7AC6BEF89FACF07B6D5FA33F62032352FC965E77B445EDA6F6607BAA8C519015A2EAB7FF73F7D9C355999FB9921B641EBFB81D358155EA1C7388D37D4E3F7315EC1BCA042ED6042ABA8A790F8187C2C50F91454C499E6942B46D4F5455DDA54D7171BD9763002EAED2B8648B9119066449831F729EA7CD3ACB2BD1EE2DF361181CA9770B739B3D6FAA79E7874F1BD998ECBED9C3946E40417529DD53B8C491C3DA3FDC70491FDC4F2120F5B2549D98AE58D8840548BA5B52EF0477BFE7DBBEA7F7751E1FEC49C287C2BE0262EEECD47E3A7B8A26E1E68E680CC03E8EB4BDD9B215A4F11199E47BB39EAE79FE4A6EB6C01C6AC8C3BB9A7F0C1D46EBBB16C5C396A4B1DF5346D88C33FBABB6824C4685D6D4F264A543483E9D5471465E9BE0CB294C67A9F743E48A3B11708B75EA97E356AC863CEFCBA850C32D38E30F396C1FDA97E973CFE003324F12768E410C3CBAB75BE49B68A4CF9CCABAEB3D9706638A2F236E734D77CF449A479F56DC629B5B7FE05F3C635A539235019935C39962398A099A6D44ABB251B76CD6BEF649EE46E940B076AC6C239E7A44DFC3A7690E11E3ECD35A5DE26089659BD2C97137790B46B6F648C6D0C95EB25F515B5481B515A6D5E5DEBEC6E5BDEADDA21C0B5DE6E73C42E4C3FBC95153A6E447D59E91E7078A8DAD2760B1D755D2A8C5C16D8D86BB518786733FD9DC0887903CBE66000FFB5D8CACDEB474C1E0087222A4F2F7A059398CBFC61AD69A402EDC6F8846B6A5C3E354CFC463D876CA389C6ED46D6FB468F314ABAB7482D6C6C3585DAE2C986B35E5628E83166DC23A7F0101C4E7A1B335A366C385AC7942D3BBE137C22AA209F37D2013C3DF2F88A761B5130E997244AAE3525FF65C44B9991132D609323AE46855161D95C5CA678C045BF43C51A547A0DECDCEF6EFA181FA8B7E88DB46144250AFE69CB0D1175D915E679125BB80AC51716BCC6D513899C5322C1E344F395F380F61FA68CC729093095E08A766F74B53072752C96DC3CFB727AC524CBE324ABAE927C2117C58EC049A52257A7277B53ED9535EDB65F92077996C4D1184F179DCC938E737041C569D4D93F97752A07A3DF0274324FE1A275244A7AECA84709DDFC5678A9DE46F9D5EAE79F76C093E2D1914578C4D9;
    SET @model = @model + 0x463D5A80CA98C2535C06BB2423D7B1F4EF7DEB1F0A24F9C5961EDAC06B1D27131BACBA3B6A9336A23AC13ADBB890680AF6C1F61BF4F76C3AFE5FE2C1EDFBF0740E6C35E779F0C4F9F39D16B8F4804605306CF24DBB2652CF540AB48FABD6196F50E16A930E4376CAB536F7AF9E0A04C68EED827E448C56BC0048AB3A7AA7B2F031F15F9956C80BDA175494F66B805E2B9AEE87E884EF986E3E2E0EDB593BF47BF02464E3690BEBFCAC834BE62E56C6049B9B15AC51A3082F40D1FEBE9E5A6E7C33D8C1AABAAF4142B1610DBA9B62DE9F367317A0B7F05EE7F4D2D79D8D124F088BF81CE2C0D2404CDBEC383584BCFE4EFF79EDFC992C9D3782FCFE56C23CA3D84375DAC7D9876C2BD3935D064D4EBC321F23E2BFA0F4252EB27464F4F76EEE2906E4312ECA2A28114A8350E99F7ACAEDB6EC15151779FEF1CCF546B009B7E23A313ACECE7C87A1E3864C946E2766B99C5C940727E3EF3BBE56D579BD1557798AC875332C11C92D8FED5C0CA5972CC679CB3056E4F50D9EA06F4571F48DC25E27D8DE087FC23ABB95238A5DC0065DB3971577C9E9106FC594E75498A175D28839B68B79BB8D8D6FE3B3AA2C25C103DE37D326E890CE53FB63CF46B4E9EBE51F6E6231E58247ACF2E7BCDA6B2FCD4C610A3F5C19EF5771DC5DC5197D71CBCAA5AD2426AE2EF0A01FB00E3DAE37C1A54CE1EB5B1E87C11E55289287BFB565B73735D5F5D55C93FDFE31DDADC9E724C44107051B9CFCFA0A06F21C956A3B10A6E7DAD64F2CC23544EA99F23B369C6223625A264F544D1EC0EADD3162458F9C89F4B24FBB5B965661DC75943BEE96D628249F5F258EBB082060C714DBBE828FBE90C66D4CE678A326654201D38ECF92D1CB0A3EEF54F740635F154F8B69EBDF93C13BDA7948A7F9D8B4F04606833362A1CD139BFBCB9C12C9878DE8AFED6D336CCD772CF80D423486E8BB11E71FFA519D8C596CB4395DD88FDB34C143FE8416F310F8518146B850D069B3491785E7DF02BEC673C3826DC95CE439F52DBE91268675B9B8AB0751EF787D460E50C2EF226A8E87FADF9433C0D568FDFA986745B59DB0B1C529256F6C0A5C5870AAA2C9230B298F044C21DEAE860AD47D465406714AE2D1E6A8A30A53BF1DB4A43222F1C864CF924C0A7A8EF3DC46418F219ECD4E2A273EC39384990AED1556862FD3588BB203099EF382827D16952CA8F0A402515164C5D05CC35DF7DF56705EAEADB9A9E02E3EE8CEE0BB0580217B2D38361B1F4378983F73C76B13D0333F6C9AB6B48D9C3AF813881F9DF19B3BDF6DFC64065099EA76925FB3D60C66D0F7D169EA0B7C886B1BE89F16F633A8978C642C9E7801A41FA841A79D27DF85E7153BF220012862D20D823CAF63B78C3846E3F24E3CD068D75E13CE578432A6463A18E596A7CD6821CAC388E77B4DC649ED71EE64E284776267FDF177FFEF7F47BD63D8BF91FDBDC234C8BCA4A831F1EA81CE535561F444DFD84C2E2B89D3E7E9A5105E480F985C50735E39B9A00295399E7C13DFC1154AA3B7E0584A8AD3BC84456088154E27DF4D49A3C2E1B80D226F75A24E123F67D9F329DFC85C7D353B249FA9397FD7FABC5ADF9603FD667E0DDE4A31184FB972542B89FE3CF5CF23BCBD4F9CA6439C9AAF1E2600884461F88A5BAF3886C5F3466064D62693576AD4D73FBFDAB0B0FFC9E2079CAC941591594574A2DB71E898576F415658D87E243BA1019EF3C48935818777F9069D269B76851BE6AF7623C8F7F7B200D5F2D03DBC512EB1FFDD8ED4CDAE97E156434902ECE17EA17D015E2CE39FB837EDF022EED9FD6D7AF666FF92BAB5BB0CF390846ADC087ACB34CCCB270C391B2752C4EA9D70AB12831C9641F638D54251A1389BB947517C243E0A3947DC3FFE27D60A9907FFF5F73F8D31D3A7A3EBF2F376DF67D2FB4760899FD07895EEF80F5F702723E4AE2AC8C3378294B7EC141CB2C0757394D8F09E8010F20E1FA1F2A6E30A2B732B76E344C716D2AF47EEC235D9833DD932A113F2A7B07CB2BA9F3FE46766DA7E395FFAE0B5AC116FA6650E26A7F2CDCA75C1312E22C5B30ECB56EE11E15E5BC0B750A7EA6217D3880CCC636D39C6EEE8ED6D60744FAF4A6B733E2EAB388D2ABADA9DB299D98DA66663B9D1EDE823371B86CCC6D0E1E54F7F363FBAA7F790465DDA99325A905D82F71163F611A32AC220DBFD132F281C98DE693B57538ECDDE8742A8DC99CCFF298D05AFF11307C577633A684C7F25F2DD2352DFE6AE9252A99C387DAA8BAE477E89BD1E55A49E3BA99185E34F71A6B60FE6654F002BC068F63AFDCA282D64F255D1B80C4E798A87B9C753D9D93F188E9503D8FE05AE89D2AE4D2648C43923F57FBCB5AECDF08CBBDF5B693A5BA016BD39EC128B6BADFB1F2DCC97D82E6E198449426E5C4D59703445D1BDEFD7AC78B65616DA4D288A9C2FBDA076B07C9B22A253434865A5ABB6B0EE14568C7785C263E9A05C7AC9C97EB1E85B841207E5E6C419739EE14677507876AA922C7B7651728AB0A5400E4AC60CE70E8A6D7BBFB3B2D1CE41D1C73FFDF497F6F4CE01AAF707176DC89655F6CBB53ABF18B966D61D056D84831FBDA9A1CBA48DAD8DA9CD6C3E4743C525B9A0B9B9B999EEDAC8A4CCD110AAF393D345004101573CBD124F968C5667805CFDA37621A6F00F768BCE8ED0A4D5E4A8D9F71479066C91EE9309785BC031EF7F1A688B115B112825B47BE55186DE55F8660E3FB19C6659519E76C7B8EA8C6B636EC1E0657C415615D262356E8E9B46C7BA09ABE86923E6D89F48167E44B57A8FD7DD4E3FDDC580FE780CE3E462BF2FD066FCA084B534B62EDF0FDFE93675AA45BE6C44D974708546689B0EB53E7EC325A607F41E6688EC81C84E736D6A9C2124E114FEBDAADB5AB467B20B8427406E9BADC84E79795984AFC965963EC69B59A992B1BC7E2F6FC7F1589C46C9E91CD9D2E2887A7D4889AB12DA757CEB34E60B04162A2320EBF7C180DA93B4B6B1236D76D61AD4AF16AC40963E134E2B616233AAB063183DC5E9E8A11B980868C55CD7D2DD532C04D2335C691B7404BD97D04431263CE9FB9AFCD34F7FB94C62CCD9459EE34553B8A1E87C11958BECAD34828D1CD127EFEA4DBF5962E03C145D15F10BA267FADBB167B869E8E6CE898C06BBB70A95E7A1B3BF5964B289451DF2761C1F8C2CCF5A416E2E354E3878F1F560E48CF42D5E5C7989D12B867A5604E432A56A6F54AFFFBCA5D1F442B0D9C23CD187C26998246F76CA234EC5AD94F7DE7574BB4E71D84EB453124360179676A691E81BD67F70A4DBFABAEF5FC552B07E83EB2B531CB25C0E9CCCE08237D2D6195691EBDDBE5B767D884EA0B637AE20B2E14E82D3EDADCC565871058A10994DD92C31B4C360E330BE715066B3CCC66386A562DF872FCD1E7A476E0F12EFF9599AA20877908DF44D7A2B92DE053047019F97BCFC668AB1EDD2932FD83E870E5DDA52C8DC2561F59815C7ADE1C6F4868AFA968FF97BB2FCB44B88DF74F5BB85110553C726E8189F8EDA93316323B2110C74ADC674143808443F0200F03B4B5D8BD3CD3D2DC25A81C7B612A134082BC7A3DAFB29B3C5A170AABF64D1D3B6ADC7B2F5EE34BDC030C2077227B783356377C0A4B56DE8DA88D511D3DEE67D63021EC8C6D8643BE0A1DEAD1A98A0DE3F7C8DAB27711564E3399E07460890D17818D4D19785CBD24526096EE8B4B79C88F815FA9464AF5B9BD73F6299C6847465D9FC5C052A9973BD00E4C1B24D8CBC4FFCD73AF1E7A0F9BE02986CFCA6B439715A3C75BE3FBEF1DFE77E5ECCFD9683DFFB8C4FDD593E5C5F85E5D32E0B3713CD6EDFC8B3C1819C5C3B2FF3705484233EEF2A06F10FD75F1B9637024DA8F9D6094DD3967C9F8479D27BEB77D2E60CB41927BDC1046CB3BED38C735E575BB41FAE994FBE8DD81BA1B1D7696CA482910DFB6993253F3BE91C43EC037D06F10515C78D80BD7ED7414217B9BCD0C6F4B6119D5177190C542620532A7FC45DCD6EEE49CBBDFA84710C0F4D4E0783CB036E1FFA38FF1E45711E8F7C4CE821804858C9805D323437979DCCE4DA23534D50BFF9B7BD090155E0906587DBEF2D9CB682A2137D063F34949B0783224D63E536267BAEAC0A5BE5CC1F057462744863FAE06A7A2CD7C7223B4EE80FBDEC939647B3DDD8D5EF6764C3EF8E38D67C5FBFA2FA551E795F94F66EF168A3A55FC0B44972BD5D3A62B0E7F34EF2E653A1E3E878F45CDE692BFA84DEC527CE43CD35D1CD3D850FF272C8BC7E96CBC594ABEDBB0F58D3E527DCE25F117A4EDE1E302F5BF18E5462D1C6CC6258B649C6A07967484F45E2F4A0EF7C43D295A70795973D421EE54E8F8CF3E4D9E8F4A25E62A2EF7D408B9C5C9AF5B7DB4D816DC03E3B2FC2D32C7D3B66A73248E2F479BAD85176CCC3F4CD526924FE6D8158618F59111C4EA8ACEC177B44C71D9E9C4C2EF7151BAE00A57BAE9BD9DE0D6AADE5FB03F0F707E033CFC7E17DA9F5BCA0FB82C2E30DEDEAE5539C6FA7D3AC1D00243CC408FEEB6C2E1694BF24D92E4C085E4A1A420FBDC4D1D69CCBD0890917D764C48B7F56449C06F95396A2A905E1E1F8F46D6A21D15391E1E562564E2D289E5E4498EE8B2CDE4F2DE6184616DA689FBD4E1468D53666B641A6673A366634F2227E216751340C8A8DE7FFD4885B2B2DC2D3A9D2A6B7033B8585FBA72C0ADA22492BE09E62C77F42AFECAC388469FC6FBB3E1F2CB3EC88D9327A42FB1371F68F0723EA19D10DFB8A7A5C095490052BD9BD712E1250935DA142129D38D89F0AE69B102FC5B3743F29A2C24BBC47764B2CA302A194AED3AC969B6765EB9D74EAC64D81F2E4CD5661A7824671B255DAFB5C4177419AA023AA8AB74DDD661342904C8C6BE4F296D01D86FB65763C6EE7A647544B63AE34A823A48753F7205DB7337359A7DD134A0972B06D9A7E849E63733EEA615D9B71D2B1DB7246919CDD8DA899E69A5471ED7E6CB21D2885B7E8969EC792B559FCBC95670BEF10F30F62FF08B139AE3710B7775CE3DD1EA2A52DB7380F2D946143A0AC7AE202CEBD6FDCB99B8CB39E4A83B96CAFA39295677F013F6ED5D9F7503AA694048FB9168AB1756CFF465B3E3890A61FD1557AD9BFCF2EB3917E9286B33DEB66CADBE6358E4D9A9BF7911446F6455966514CC5AF6B22A00E2ED94D30F2A587EA8FE9FE77F719A984A7A9797940C9E31F3ADF6F4E4915936836B8EEBFFEFEFFFEE10F3F0A929E4B2455778A621FBA65FC1FA100DC9B1059E4C72189E1565645889B57EC7A711AE1A9610270DFA3D5ECA844A96DA9FD942B94931DFEB4E245D3A9A7B983478C1970959D54DA96DDB31B437AF8F907AEB5354080EB098B0AD85EEBB61847D66F3B3EC95B24F418F5090CFB96AD85A1F0DFD9EE4B5C25726340A85AA27EC39D13BC06012CE4C210F867B60B2AC2D5B208F81C47282D11698CCF59F68C27CBF5172922B81C9D46EC7CEFB6E58F7D8DFC7C9B5EA10455E87717342E3436DB6119857B71B8C4C3DB5E8523817F0158008513A4F1F2CF043451349D8A1396EBFCF4C623F089DDC7D46E7C1758D3B6328B81AC9D972F37B6DD846978980A278DA18CE49D73389BABE1A95C3A751D99A2176EEEDBC7478CD4CF191838B4DB623DD27EDBF593BD9EDCA8C476870D;
    SET @model = @model + 0xAD7A32CA5A90645CC8D3E5F0419E2EA2DB02B3F9820595CF6FFA747C5B0A69DE424329EDC2B828096FE439515E73B73032EAEBC01A86A34BD96FCA5EAAB7D81079F5091D27EA25C213A341FE7749F6288B37C57E194DBF2DEED1A10F0B21CD5B50F439F5091211E38D988C8272B71C2A2EF2BC0945D23B25F077ED22E7B9C3918A6CD593598560FE2F65C845C82CBD38ED63E64725B8CD51A11EA928DD998C6FE37E929139EAB3D23F1DE8253AC14C4F8019D02308A635F56D38F40838D3EDD30AF031974D19858A652DC9C5BF4F05BAB8EA78630A6412D86A56155E2086BA231248A081C9B12787E64D3A75688224D4A957E6126B2EE31226C41D6356EC03F24F71D39BC74F43D0C14DFB719629D0995F818BE6B39B5935A81C3758E284D19A5463F285CF003814DDD6EFD9FC9C412F059FD9463333E8348F0F979C16638E1F6AAFB317ECD5A5FA107B49E8D48C0AD869BFAF1E3C8D243AD5D58F6451B0F0C2EACCF64DB60F13BA22A4879024A5F9A41CD55AA27EC39E13E6C658571419E2FA54CEC63E588DCE71D8934F7B383CD6F97C4525D8CDA6199BEF0E9226A66A7944F2519F9706647047DF5C4213852973A5CD0DBC86B3A999875F0AAB82CDBA1745D5A7304EF0EAF71E85659672466E15C802981798026936823848366DF42D0B3B84F6BB307A5E11D66A8E4580B5095B415523D0CAA0E4EDD1DF92F09973FD69049C85D79D4F619AA2847A5227C7C6F56F297C88D7BA86866FC1CEF779C0D4E5BC8BA77E9A1348F132CF81AC9E505A5689E5591C5F98DFBFA3B757BA43AF12C34EFBBA45DC591688273ED5CD383802067690C78966823D72C1AE0C126C5C3C4221FEFB55B56E6CD2F9166EBF7D476803F5E413CA9EEB06F5005B9F1B87565B30718D3012D49D93B767E45AD9566BE55A24C2A2F0EFE7A0669635EEC64167D4EECBA0ADE36E6F1190B56EABEF5148DB7C454B068177819F5EEA16960DA258AB5838883883F9EF376F4325DCF101528DEE13FA039EAE14DE42A8681ACE230C79BB35E607BAE6DA241B07A86577CA08CFB7AF292ACA80FEF116468C49013FCDE7D503A71644A7B68C907A0119F24FE5C075851E63120A18E8F97CD2A651D413D63F3CB561A81683533D715C1F9E0C5700AB4694C9EC7E5948D59C7E0977AB3CFC617C43BB054DCA1656705D9156B17AEBE20AFF9175C21EBABA947D8CF552BF13A429B4E70BDEAA70B720D6B0CE9FCBE03209CB927CE94704E7DA9250A2FD47125225AD4A2E47A75DE554660F10295F62D1AE664F72BEE7C00C934CCB3811C6A8E7C97239D0FC2DAE82F0A07A68F8A1C85EFB2BB9F69B1110FE16775F29D2DF4E20D0F0374383132174AAA14A0EAEAF166CE748F97242783101BC94F0A6812F677ABDA0DBBA44B8851B57CF1F0AE407C5DF5686645AB8A16BA7278BB6F59EC6489136350BA1D269A3E693A70D7D0508B46C3B33152FDBCCADB7A57CC83B1AE8166DA43FB4F95A7D4E3768BAED2EE87C590864F2497CED6E253D3CBC95153A76DA4C48F314017D3E3D0242562EDBF239B9DD5029BD8093986CA20B70EEABA7AD7EE6D0A3F63EEB7BB97667FE5DD9ABBE936BBF405C654251DB7802CF4BA2531D3D575DB4D397032F8947B49937BDDEB43566EAF7CD53DEC5DAFD539CA0C6C950C3DE6F617242C1A71825F29BD97C3E4A498AEBB4A5846296ED62A954520E7B544E30086B640634CA05D5A9FC91B0BADC1EA11CA1BF16F2433292D6B151C55C87627E624FD0958F486B82D32E36029EA621CA9FD16E9ED6D61DE548BB2E36C27D45BBA08C2B8573F7B8EAF64DF6611663F1F51C9297564D7FBB71FE2EA8C00D2688045A331FCCCFB29DFDB5CFA959BB78D3D975353E5367C76A5DAEB3D7A7D0648DFF5B8C5EA5EDABD13AAE6E32CC7C1EADDB6CF39D3C3FC54B3A2965005107B8EB9EE18B9B5C60FA8A6E25CCB6FD65800AC4585B3AFE5D8D8F894B0BCF5A7FA6E9A0416B2F3AD3BFCCF238C9AAAB24674ED02FD40F9A30DD85F81884FB6AE810BD5379EF44BC97E6E6B8B3E57C0E4CF444D2A9729FE4C1D28F96FA18B9CB702BC8EF3760BA9AA28791E6EBFA300249EC174672CAE1E218B97C0AB10D51DE62AB291911D09A75C2189090DAA122D97747176338A6E7C3079548A73A76D9CD0F582C184A610440D61D38C114274BC74BE80D31F728092BB417D99FD6A6AED6B18B8F51369BDBE95815B13C41442C8247702BB3531121F1100A18B8A2089525DA77F240E31848B7B2B98F4A164F674345CD23BDCFEF1FC4D4A16060758BD1615474DB80D86C5161A6406CD9F03098E7FB5382E65D8FD595F6CB62DFD6BFFE6A4459D9BAEB6C6604E6C7B59DF766C3A4A1165A9317A745776F7BC878406919D7913DC39DE24DB540D8390F161257861BB51AFC015079E6334808A38B23E9A1C22BD8EC039EBC7F4C5FE2224B8FAAA5FC5DF68A8A8B3CE7693B97A3A1F431586AD982C0C425BAB9400D48311FA0CED269ADF9CE3C7A82257F426DCAD992A36AC361371572AE673309C298D0576CD913135B65035F76175F6686645970EDB2E5A145B9EEAF5887CE4E250B5DE03C7580720CF2408EA14A2584732EFD673F918565D6A9DF93A359188F9FE3B2BAAED0F1D734FED7095D2B4292C1ED70BDD741E5B5E0E87D7B88ECEBCE533426B8C18318B77870A24D8E71E929345779BEE333621739F9198F54AF8E81641085FBFEBBDDDC9CDD6CF7F33DB6973E1F50AE0992331F5D5A00A517E7986A58920735AA6BC292B668B26980B325DD3A3E4155FA0E51FA80C9877BCC6A98FA79F6BE2674CE7C2A6F019ACB1ED12B61E9D3899C97205CF0AC6E3CF2FC3BB863B25CDF647BCC4CFD77D00CD66490E56B92E65F7BCB99EAA63B3589900267C0A241B547DAD25EC16EC51B3E3E806EC1ED1D03DC79B8AB73CDFCD9DD25A7439C06DD9FC336B0430D9AC22EC502E01C621124736B1FE53A96E0C62A5C8D6B0FE3A0A479829CA1C447E4AED97E7A07D125ADA9313CFD33AAB8AC0A7DAB82FAAFCEAA9A2785A0C9278F5EBED4A54821D6A63BC5964C2992E6B508AE463E3D54B136F46779DCA06ABD96CE0FFC2D66DBCCE0E79B513B3B234C88BFC7047DFC569195BCE242CFC31DCDD925EE6CCD8004A3ED1BCFA214645D2237DB32905833DBBA8E983A753F9276450DBB9E624E79BCC7A95D38D213D2B604B2258EECC6E1CB9FA3BA0EB49C0DA93341CAE665EA850749635C793E528AAE143DF126E9A54D9BC9EFE424C02DEB8C520A343F1D1CFB88B2056E0F1883CC9BBB020DE7370891E827C16D9AC429AA7F4901D7A5EAC47BE9A62C06428837259D9BA832726DCE074A93EA8F350CBCC4A627D3B889D0DAE064CE04615ECDE7AED30A15F51B968B3CA7015A87A0C5E569B3005000C9C6AC4AB98206EA71BBB10609349F45E3C5D4A935CCF38085B5F50963B8C8175494944AE7D880CB2B6455634124DF08F6D42AF40A8311C7AA1F070D3C16A148974A0400C13CE5441B41DB7CE1404762AC8E0EEA13B0B87F1BDA3842FE39CB9E4FF940FBF3841B411A2792BF688BB966F6CEA07D0ED3C3293CC801D712F04D7EFEB84A20C1427B059AA466D12FB06451A88AFA20E4A833A81BB9215A2594A4E2780C2DCAA04FC06A82A68A91454D83A6BADD2C13591E00DD3602B1CAE5D2DAB52561593D025B0032EFAEB16783A42F0670C628B1232D601334D62754DAB07DFE0F97CB99AC55DAAABFA3B7D7ACD80752396C36F16C86AA966A80BD966A26B3B50C2C1B294D17921E8214FFFD2A88C201A149E79BBDFDF61D4311D49B8FF87BAE1BDA23EC91F1E46B887F1EC3E2794DEB870EE303F0EBD16E6C60EE4AB79A51FA06CF21C9FECC2A5F1ED4CC43CCB4499B7B6FD048A653AF5707EECCE9E96581F671457ACB5518276F168C9D89FBD95EED7207B402E116CC152CDA6A6CD5AF04F7846F623AA8638CECE0FD6009310DC10EA6DB02EA40C9FC075D1D64E326ACA2A77943C3F23543F14AEA84F50785EDC8A3539F0F1161BBB870EEB7DF896D5A12614BF8F43706DAC25EFC3B185B22C4D552B667F6605766B667E988571D5CCC14EE6A6144CC15E86A141E968D72F5F11B5ED7A507E44F281990A34EE9128A2D059081455CC1A8F30B4A5111261CDF8B824964A7533494BC251801F2AD0043B729BA2AE21744177D5EAFCFFB9CF69EB2F51357BD1217C4F17FF97D667925FB3D128625B0DAD23E8F4CAA1580AC380419FEEF5424F2B75F98A8DB8885DEBBBE4E09FD67DACD27374F4F8B591E9CD632E8D444147D7DB5542B9FAA24CB9EA9F15B87298119EE024846B36E532291CA7F53D24443C5E5A428AAB22268FF25C518CD739784D563561CCFE442A8588064161C0A3281516CA55CD98C332BAA6006348A12EA541AB508581C8C9E442B6E4A008BDD5674E2562AADB59A0F518945C305CB30B63DB76F9B749B7B116B94935C017912BF38C2FCD9A70439828DDE76F729611157B0C704E3E93289F14FE5ABE3EE4CE24C2F9F707134A346BC890073328392E8C937904594CF859F1AC350B33B40AE0F4A330F78E6D8F168D07B780A8BD94FE89CCEB84489403442649BB950A2107245032880CD454C9B6F885AC2C88D4492DF968E7EDA7F8DAB27E7D7BC7DC5D25C3BA7137154D2960A5E7153053E6CA49EAAEC1856E85392BD6E6F4715120E40294CB6C93D5650D4556DB6721278B5EBCAF1A586D816F76179F156B6210B1A4051107BEDFD3D5A3C63802C6BEC1E8971F10797BEEDE7CA5853036DF33BBC525957B3529562CEA53D341D5D6D416E53F6CD1C709ED9B8AD6DDF294553A3F63BD8D0534BBB467B09E0D727A3E92D06FD309F2341E8BF0D9D7D63700D989B77AB703ACC3CDB33FC707D15964FBB2C2CF6C1D7AC782EF350E1E3BECE72261430D04934871CC70E543697E8CE80F122CC052C5E349D3A5F1B0E17878F67EBD91E431088B6BE76ED4BB89619581F4B921E61CB64E899A36968B26B96CC4CC45250DAB7E3C9D270BA477956547E0C6B8C17A8E026656B035A2DD79A47334884E94DBB3EC363D0944B599D82F575BFF0E385E5F109484BD821732C79608E1E5058444F41C9FE1007A9520831D22F84A413399BFB6C041B961128CB558CEB33A33380A216456BA57E56FE72CF705B20A8E356905D10285245E7BBD730E039F50D072C62C4821848AB8FC7304EEE11968D5EF06FFF75B1DF1748118395E66B883A3E853A09FAAB6C91991E46C4642778E9F03F0B6004C1F4E6254D93858CD725C7945A82E053911D97030E8C97ADC144EFCC0137844FC0F0D6B9C332E099EB6CC10C34CB9E1A00839184FDF1CDE71A440B0F5D66CDBDCCB855928645D4282C073572547697E1FCFE1C324878EA024946B3A5A30699903A552F7CDA20C3D5639CA0007DAB50AA5C6B3DDCD16C9F30F5C796B8D3FE2081D9EACB1ECC6C192D4828CF71D66D504F019762121DAC91A264306369DB41D8FF083AF1145CA4F116DC1890E02AAED091FA0018C295E0C8A1F37D1B789ACB69C3142CB50DE69F8D2A588CABE015EDA468FA8AD3F876A6BF578E9EAF7D79FD430DD734FED9A053DFC925BF93D0F3EB0938F55C1D5E749D7A2E8817DC243EE0E4015BBB928CF25F117A4EDE1EAAB02A03F2513E5A91C44ED3;
    SET @model = @model + 0xD20FF36C1A28F996000E267533CA098A730D3C5038AD3D059CD187016E35DEB1A52C4B60B72D0FD972B9FCDF25FD82C2E30D3AEE50513EC5390119F922051949BC428F711A0BF1D0FA49B3004F605F60A997EA04683DD167809C28994EA515CEE513D4BCB5677EC06A2EFB350E4CCBDAAD5F926C172684F392C63A452F71B482B0244AB6BB0170D494AB069C5AB6D5816F75B0D301DC36A1B62290DD614EC979193981FA1CA6879310169C6BE096806FD1F347B3EBB8E78ABBB770F9EF4E40018BE90618BC343AD525356F7E00E22E248582FC4F6B497D6C909266C687699BD983081556A7CA9C368C1F201176FACC76365D79AA58CCBCCCB4F3698A52B2DBE9075E7C9DBE2C0899B91EED9B6266F1A9C9E7F819796C61087B0256D8C7B5DB162AC52A0C0BC388CF56657698CC684FF471B2A831F94788CD5EBD07B08AC30E09C31D76A434AB46954CAAB580EC97223BE53CC6B8CF52A8F1346213D7DF67045E5F081953EE6127D59E4BF409B2E9D4FC46B3060792776910AEE65017641740DBB60E7361997CB3701F719EEA0DE7A9700E54D41C5C667BF4292ECAEA2AACC25D588AFB8524D703AA6AFA8B03DD442AABEB23714A401B8FD1708D0C113D444FE818FEF5F7FB5D860111EE88E2424217449830882965901052612BA9C7429E378EE9051C89AC28882196F29A98F92F0B6B722DBE583F1338609FA1BA4815E560B1788D9787E91BBB062D94DE49955582554CA9D87D6C1D3930FAC2A262AB6450229E405AEDBE251A169314FADFD9EE4B5C25909CDD64698DFFCC76414568F42AFC8C67256989483D9FB3EC990CCB60CD009D948584D1B22BAF09A51E6686AB0060A1930A55CCD7A927F9EDE323CEF3398B4276F50214BB4F249539A384585A4639CC02B958856E0B6C115FB09185641628A495978432C88A206F693514501FEB28E5EFD1483938113A03E92FB3535A156FB7C53D3AC0B50B148AAE4D2989FC454D3B6C507A4FC420ABD22301CD37490FE883A761996939B778FC9329BC4F00D5C81E57650DD170AD17FF3E15E8E2AA7749561C2540323907474C13842453100AA337CC04190EAFC238799355CF1180CAA6B5D1B172CFA8066AFD5064AFF088D4A640F5EC58A20688C324F98439C16CDDA3B0CC52A905955242F54798387864D47A4CDCA328232EF0C07A9B4469550525D0AB49629ECF49D25AF40C3329A8F5680256D3A64A6BAA3D7A18557693EDC384CE8A142D28A11D6224A03F8E2C57ACA984A612092BE76469ED86157E4268BF0BA367197ADB6439645B92A1EA9EC2344509CE0BCF587BE95085E4525E19448C30C0F3F6526B824AAE34D4A503F57652076BD5502B23A457A895929E2986652DE9857A1D61EBC271B97F476FAF120321D218B0103CB34CC3AAC0A57F85396853A07AB5CB3FCB71BEBFA110F64C64222DB9CDA031919533A0AEB6B92C315C457B33070F2691643201D0C86565F3A85AE0A2CEA0C94753BE64680068E47C34556B8E16FDDBD360E53C81B466ADAA6E5F533A2D00AB6912655504594DA05111CE3628568F46AE53621C87FB8F64A8910F319A230B5E973DA3FDC704D135F0651296254981B4A8A08538788A71B78C589E00B14CF837CE4417F9A6BCC996DD2095363F9A2B715A895427060A18AEEA6F31B4DCA15F6595E8AEE6E4AB38098668A20E8CD8E909507E930015BFA769C3852B96E0EAB577B3DA1EAEA25ED4A58787B7B24247A0268102AA306B8882925269C886C71319B2B934503AB2A237D849924FDB3BA95055DA33767A1D422CBF90CCD74E85C62C8DBC756B56BCCDFEF46F61728254A6A085EAA74E048ECD9BD9BCCE10BC901C668C7D8A51B2976C804AE8A40C3D129A60DF0E1EC39CD017DF42BDF42B54CB2BD21871D8234F71D38B7E0641421E266A98A2F4313ED0AD33D01C71A960256FD8A452229DAAF238C9AAAB24976F22F528602B4889827D92EBEE24E1022F64F33E2E0D348AB816DDE91D2EEA2EC3E30B64D8B93459353949D79A24300DE0E9B942892C55A5403C7FD51AAB28353DA091D75627ABAAA34737FAF545789C28D1FE1E95D9A98890F4304341ADE286EDCA85753E3C91661975A74270B5B2DD1E15F51826F566FB1872F72770246B5364502C4E3AA3D803F124549F8E853B708B402481C7B3960A2F1A775A7B054C450FD5691F671F320534391295AE4B4A16EC320D8C828195C5F9024405CE1C086110E6D89E9D490D5530B45FAD221ED8B5EE6A686CDF901AE001FA31FD43D7604BAABE06777EE4B463588C753669E02AC9900F4FEC86328C6194BA29D09A1836B55FDF647BD018F40994A3454C36640D2CC1C5355B09DC25A743ACC2598F6E8009B67008724AAD3F34676985BE55EAF1A04334DC341123D73D186079694FEFE341CE92847C046E0C391CC24C974A831F53F8D415E8610824D6626A1C9C687D355C06B86AA9B40165C6C579E104EFFE484987F9218B2D8D4907E84E529C788064F291AE718E6852BF644E2A500CD46A34E5EC68F60621B2BBA1D90E2DF570531C19A9C6464D9AC42992F3D14B07376928897E95B568D718BC051BE8F11C8B6E7ECAF50012ABD4109F33D08919DD27D56F25AE3EDC215F5051868A2D7F9D4CBACC465C4EB3A182AB5EBA7D2827D5E54F779351AC49757D5049ADCB9AC18542B13EC591A19C569733FD633DA12E2D86B43919C381F2AA9C9A5C573F63714E2E6AA98631805497A584D28F614A719D434EABCB96FE5D0FA12EB22BFD3524F17FC202BCF530944397477AB8FADAE4D366F5068B2639C7EE11E88C7F94D4700D7E59A07D5C5D867918498E0755D41A9B1311CD12446D1E73EE6417CAE4A4FA7CE9DD32036AA2D783F519E3C8F59963D78B4D38A4773959B03F8DB107A656F1C7EE8036A1FA8C071F5AE1F0757625F5307BE697DADB0A51414F3307D8E2A9D4EC345757B5B8A8B7386FC28AC4E892ED80D6C9AA6DD0E04868344C41371290506337195C12D0F81275FC1BFD95906452D94995AF40F486CE8FDFC86597433F84BD28244C37B0C188EA5C836CFC82523C4A245CE9000F10D10003079665B87EF2B4ABBC2CC2D7849D8C41D58B3450EDEC955844C8EA03B4C1DAAF0F69866D99ECF0AC9B0CD519338AC0E816B6CAF40D183A039B76FBA79FFE7299D0106E3979D425BBF22DA103D79598945CF7A03B2F67629D352DBA2AE217CE0F1AB0ACED93C02B5BB42754B52935B2A2E71A860CBC9472802553BB7E5B1CE05DE72601ACAF38E86D1EE342E0A2A5E56A9479AAC86B1ADA48033A9451827533E2112A6C4E84B06148515465D0557B80467D661435849AE756CDE3B6412600423927ED2B385376B0A80A2D0C086F705437307249E806068E961143D553AB2419B8A5943ACA67E64E6F506F44A69E8575F50311EB2A292849664DBE4E5586675EE85392BD0E77179858019D3A43F08873984396AB4E87256D4E46D4AFD76EF20C7A6DC73369CEA301C0067299736B82B90FD75761F9B4CB42701F4F2491B7EA2EC64BCD9A4EB3513B91CD65957324CACADB98DDDA956B358F40A6D51EBB589709B67C96D7DEA42B65670B6A9DDB2BE790E0E2EA894B846FACB4D1B0756B92D6A2AA41EF168E10A811A8492492DCC469021DB6B17A0D5850D53C54A14635B2102662A532CA01C0526391937C06CCC0E12D143CC11940EDB4FCD07B18253B30D47FD2A40886A0E04F6B25C1B1663E11069C9B0BFC0034D2B722C7964EABFA01B7D7E29A5E4D3FF04E881D79B54FBE8DD9D3674C9B25C3C6226F25AAE24D6A9E050AD955E1AA21D4B6D21DEF8BE2B8C0A74A2FE5478C42AF32E6970DAC892549AB4970F2701D52A75D4295524A8883DAF9508D35A3F695B973923024122AF861DB5C63D951F3305CB16E6B0C1B47099D8281E17EC679DDE9BE0C093A2E5A3832EE7D4887A6532E95928BFCDB770583EBEA7DFF419E9FF7504333B20F3D497EE88AA22B26EF1146222547A26652743FD3B2CB272D25EAD9118D44D09640CD60DFDF4DCBE83961211105873741FD4526B23C835C00C0E90D95A3F37D4001520F3EAD46000A472A62FAD7D50FE49DCCB4753D52477013A678DC942AA04DB72D32A9C1594FEF7B4092C8D62353330CBB5E6A59EF272F65E404074C12D9FB747276254E9F28E742DA5262F77C3E4984EE52A959053D4DB57CF7529713BB3EBA27CF95A5429F69549314D0B9553D51E9A52D20AEDC23A0D4800F65B169D286BD1BD27254649355D477FF15706EB944ED28A8E562C2EEC0A868FD2485B264AECC9A59712FD1BE62648881096DE2646ED1211769015F03D06D06B23812AEDB9D140EE058470209A623A5F53D169CDD83013801C8146AE9F92063EA683FAAD022F8496BF3369F6D8A7C5B1CC234FEB7A46F407456BBC64CC2D6F775838BAA22AE7AA50D2CD0D916B677C9B895B6FD6E53DCAE03B8A0EB8F4DA900554EB5807D7F70AD84E7043D15C19EEEFA0AEB5339565FDB4CA6DA6B325A4587BFAAAB4398357D58DDD93AB4166DC5429D0FF09F492120538394DEA52A14EE40DBA2401A3B2AAA3D30AAF5D22172AA8C9E4BC9B306649E22278A2D9D8B0A44B6C79F5944ED3A8B0C5A579580C01252B91080674C2A43E7BB4A09B0AF4BA6877E9A2D559CDD5606421D52A5283239110F2A47F4C9C997C4A73A5055EB715347450DB15CA49E6B4F2A48FBCD5355348E38CD6023CD35276EFAEE457BDA3A27BB50D7B9742D3DC942D3F2272090383221165789E054556584E5C4EECCB0D4336C5B4A2FD5814ACE85EBE8A4A51E100A72337B16AA9BEAB98264D31409A5CDB9CA32E233DFB801FD2313BC43635BE4AEE7DE56D65BD825EF2421C93F0764A4246A8645F7BF2DD37C920762D75649297787660EC10D4DE8F8C191F9A8D7988AF7089D4FC4BBCEF5F911B149B1AC829E3FEA214574C9D5EA00DD61B74AE9A5FAA11AEAB639E05D58030A118814AC0FF9D16662C8A9546AE9389F3E1764C342FC2DAE1D65420A3827CA99EBC570A1DCB5DF1442716EAE691EFADB8A3891649BB74D53685AD8C01DDAB8752886FCA89B4F1E3CE5864EB71712695FFBEE8125AA53E58C75BD0451DE9A4F8B88D344D3E2A27AC19289847276C1AB275A774EDC099A81E6B14E91332471AA4E9913D21611ECEC425D262047A168B3BE1377D668E7AFB30BC77974A717836517663A343627F55CE142467BC70EA4854AF9D1149F6C95D5195A50EAC93EA02EE4217187B2C845507AB2A7424928146A1974DB2F94DBA372A842EA3EC0448124830241457729407F7BAD1AD2334EB0129A247BE2BAE9205FD18EBE51836468D3E44CF1E10D2857EC83420C2EC802CD407F5B6989575212DC122469124B33B444BD4E22E3DD6F317A552CA55A92492CCEB638AAB9963EA4E8A4EBAE0DC5890298BEACC81203C9A5DA330F4EC5E906F8082EA41BDF124AC56AA41FE3832D48CE5F953723C1C824F512AD97665D094D5C906125D4944A25742390344A68BEFAA60412A524B8906D78884483EC77E294F0BCD709C30AE0C3AAF005B0EF7605575E869550AA04B07507765655B4F0BE474958A13D2B7DB837F0E4564559BE5B7032F2016D7474C2D10F771645909D4EDF01E9BC579AF40AB58ADE5869E2F56A159D374AAB3D602A46;
    SET @model = @model + 0x9F1E859B51A717A4A8C9C9BED947C649327384E8AC30ED51B71063310D2B42C8A358C149A241B1D59C90E89B9ADA305141275E93544530BD6253521E338A6D4F42E9C34A120260F15AE212EDAAC9E44D8F5EC61967358A8059A2F2ACBFF2916B83B69391FE480E4708F155716084A2E175A4329BF1900F2C3407288795AB8CD4C457212174ABE0CF71595D57E8F86B1AFFEB44839E19AA5A28C058E9D77B1D855F0F5CA25D83B2F5D641C3799D2F8A7C57E31912C65A6CB3BEE374504B038B538DCC8BAF54D7A1E83690E3485D37F98DD5DD0B39A9D2784BBA15A50FEC2268645E7C4BC16F451BAC4B350B987191EA976A5980CCA00D9439A0C81EF9304EBB613A3BD06C927455262FAA9BEE444126332C20CB4C13AB8554C487350DFA514E8794A5CAAC812F28FE6A17665D0A6D550E150C92B954AC1104A539E742E2F2EAAB03DB069DA8C96ABD4159861526866EEEE88D4FD6545F2F72AFA0B736DD89C20C800665990761CBA8888F501CF44205AB35A5C8A9987C284217B3090848A0A9422832B3A0C72E915B65EA2C0BE14C5A2A14968042DA1A1567D05BA5F9E6E9B25EA9ED4172F3509D418133E3EB88DEAA4663C340A0B7789BCC43B5D4E1C8835E70723D1DC199E50A0023A453A97B29864A844A54D23955E508B305659DD7722DA6422E4672708E472F551B483E282A18F35E9414241B562410625C52AA1BB55D7271EE07D602CA6C26828A752A0517C9FD57EB95F449A09CD84428E0CDA09CC87F75F5E2D66BEAAD9FCB444C899F7635A1FF8A543ACA5190CB059BE028C713956451A8BCAD06109B08D594AF14AD21F25E5DCDCB49B97B65650EC58477849F654955037AB1E8FE510488CA63A89C7A36213D44940194E6C0D0122A689CDA75EAD1510894D1A1B003A581FEF2E4540E15A972253898492EF26897821EAA8A748DAF2109AC19160A0FA53AF9DC76C84E85030AEBD1DA52DB0D36A6C42182DEEA1BA276BEE0AE2B858A6893EC5EAABD2CD03EA6312CAFC238791B8290229303FC80B5C92FD10A84B6544563C8E8063319CCE340515065909E603A5BAF636EC22A7A52DC2E86C8E4A24D79A2CAD704BD3BA9132C0BAEBCD82F2355B5ADADABFC8BA863F0A954874CC9FCD4F752F30A2E7B3625120D326EFC666A2E813F7E8B9EC2F4D08D383FD00306F3CCD11540263AC5492826ABEC1794E2094EC2153BA02F758639942572D0290B4A9EACA6DB145D15F14B1B305A3ACEC2843607D77E0DBDF3A87EA245D1F5661A4A7A378A90CF30A434D3D5521C820CFF772A12F0DCA793AE10A2E8315CA88F11717AFFF8B6F9345DA4539564D933C58E564BABE8ADB6345C51570B329AC96A695E755E66698AA22A23719BEB7F415A5191CB45A4B99AD87E5CF99C84321285E2045EC0E7AAD2B226286BE8052E48372C88AD97B70D3D588813CC9C0BD7814C4B6D49044F506132311BCC33C75C036402469EE589192CFE6512E39FB273CAC13CBAF687AB456A80389A152950A71B4A72B8EC8ACBA9E7E1292C8C164C7A19E7EC9C2227A0062132976AD4819A2A9B4BBC79AA32FA69FF35AE9E64734EFDCC3627A0FEA8ED5465C7B0429F92ECD5683E3A906F998929C414A05098CCBE42F5E6ACB20C734F5E393ED43A738B3D568311EC681667E2F98F33F3D15627F37C23AE8C1BB54A9DDBC3AE66B47109645B089B3E2973E4B450BB8445D0AA357C0FD0CFA26A6DF0CAF22E84E0D5285877A269548AFD19A797AAFD707D15964FBB2C2CF6C1D7AC782EF310BE6EAEA01E10FCC33557705FCA4EE2900AB9EAA192B8445BCA31369A8A2CB359C91E0F90AA1C61A92B3BD71E9ADA3AE77084049F94758FF2ACA8B47A9D403A6397637543C534296ED0D394AE099D9ADCBA383E21A62BB10E70643966C4CFECCA7A4061113D0525FB43EE78420A02A8E4A230E22FB4284E00FEB342118C0CC8695358E96B821E857A5E3325CE935B31D3EAE3318C937B14C53939AC08DA7F5DECF70582DF6BEA64535CE42139DBD239B1BA094A95F4EBEFA9474CB6A7AAE053911D7594D3219C451DB016AC0A2F5B0AF4286C4EF36714EF8C67AE782DFC9FE9AD09B23CE4C9F2E82E8BD3CA64BEAE916B8E29BB848DAED66434CE54F7483C4F2095F71DCD9C0AC1AD7BDFF15895A9C4F7CE70262D054EF2BDE3A7DAE20A1D834A72396238D3A0DA841B119DEFAB5357C11E11C962E5E964938B6C1A47CF4F1549023AAAC815D30343BF3BBEA884F84D2A8959F88AD073F2F650855529F5D6A4934D21B2B1CF26757D125DC1A41655A67B597A2087D5A9A6AC2A898EEC5F99FE82C2E30D3AEE50513EC53911927C81D422A1940B4792AFD0639CC6557F4AD04F52A848A85628A897EA402532A448286D22647EF17F49B25D9890924BFA40923A8D197C63A191CBA65A94D5759F9EA8296DABCB5451B3A948473916D54242E092F51359ABAA9CD0807472A1C67B9FE12AEAEE5EF2DFAD8A7D87AD36F1B07A94DE5D92125B1543969FF030932A24BE12FB24F6A669F3B7B6F4CCBA4F63F5447A36313FC7CF5297979D74BB6D488A1524631F2D8AA568BA3381ED767329DA3F42DCF6F558A733E555D2DB145C5251A710298D25B5FC5264A79C9792FB2C578E32D790C075D98290F5F74185F52B9715E5425DBACB2605B57D04A9964B120A6D75FCFC032B8CF8460FE314156DDACF3F3C444FE818D61FF0CF2A2B70AFA5F1224AFAF5E71FEE4F38F711B15F57A88C0FE7227EAEEFB0E23ACF853634D7E963765764392AA8203C470D49935C3750B3B3705154F16318553899C441A13E557F0B93133DEDD9A1FD757A7BAAF2538545C68B85AEBF939F7F50D7FFF30F02CF3FDFE6E457694304CC668C4540B7E987539CEC5BBE3F8549D9B384B2222EB1F6D90373DA9615FE8B0E6F6D49FF93A59A05D5EABB42394AF7640B111D73B2AD56DEA60FE10B1AC31B46E1677408A337FCFD25DE136CCB0A196E88AEDA7FBE8AC3438167EE7519E7FCF827C6F0FEF8EDBFFE3F30F6374090210A00;
    INSERT INTO dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
    SELECT N'202612221200001_WidenCopilotInteractionIds', ContextKey, @model, ProductVersion
    FROM dbo.__MigrationHistory
    WHERE MigrationId = N'202612190940001_CheckpointCopilotTurnRepair'
      AND ContextKey = N'Common.Entities.Migrations.Configuration';
    RAISERROR(N'WidenCopilotInteractionIds: recorded as applied.', 0, 1) WITH NOWAIT;
END;
GO
SET NOEXEC OFF;
