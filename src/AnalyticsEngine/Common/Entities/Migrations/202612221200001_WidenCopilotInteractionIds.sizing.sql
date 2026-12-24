/*
Sizing script for migration 202612221200001_WidenCopilotInteractionIds (64-bit Copilot interaction IDs)

PURPOSE
  Works out, for this database, how long the migration should take, how much transaction log it writes and how much free
  space it needs. Run it before you schedule the upgrade, on the tier the upgrade will run on: scale up first, then run
  this again to see the difference. The installer works with the same figures.

SAFETY
  100% READ-ONLY: only catalog views, so it takes no locks on the tables and finishes at once, whatever their size.
  Run it with the account that will run the upgrade. SQL Server hides tables an account has no rights to, and the figures
  would leave them out; the status says so when that can be the case.
  On Azure SQL the time needs VIEW DATABASE STATE, or the server administrator on Basic, S0, S1 and elastic pools. Without
  that, on a Managed Instance and on SQL Server, it says to time the upgrade on a copy of the database.

ACCURACY
  Measured on synthetic data, on Azure SQL from Basic to Business Critical, up to 10 million interactions. Two things it
  can't see: how much of an elastic pool's storage the other databases in the pool have left, and how much slower the log
  is written while a geo-replica or a failover group keeps up with it. Look at the pool's storage yourself, and allow more
  time when the database is replicated. For an exact time, run the manual script on a copy: CREATE DATABASE ... AS COPY
  OF ... (SERVICE_OBJECTIVE = ...). The copy holds the same personal data, so protect it and delete it afterwards.

*** DATA HANDLING - READ BEFORE SHARING RESULTS ***
  Only totals and sizes come out: no names, no text, no IDs. Even so, round the figures before you put them in a public
  issue.
*/
SET NOCOUNT ON;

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

-- 1. The answer.
DECLARE @status nvarchar(200);
SELECT @status = CASE WHEN HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'VIEW DEFINITION') = 0 THEN N'DON''T USE THESE FIGURES - this account may not see every table; run this with the account that will run the upgrade'
   WHEN OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U') IS NOT NULL THEN N'STARTED, NOT FINISHED - run the upgrade again; the figures are for a whole run'
   WHEN c.type_name = N'bigint' THEN N'DONE - nothing left to do; the figures are for a whole run' WHEN c.type_name = N'int' THEN N'TO DO'
   ELSE N'NO TABLE - this database is older than the Copilot interaction tables, so the upgrade takes seconds' END
FROM (SELECT (SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.copilot_interactions', N'U') AND name = N'id') AS type_name) c;
SELECT status = @status, service_objective = CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), N'ServiceObjective')), interactions = @rows, tables_mb = @size_mb, long_texts_mb = @kept_mb,
 log_written_mb = @log_mb, log_mb_per_second = CAST(@log_rate AS decimal(9, 1)), minutes_from = @minutes_from, minutes_to = @minutes_to,
 free_mb_needed = @need_mb, free_mb = @free_mb,
 space = CASE WHEN @too_full = 1 THEN N'TOO FULL - the upgrade will refuse to start' WHEN @free_mb < @need_mb THEN N'TIGHT - raise the maximum size first' ELSE N'OK' END,
 teams_calls = CASE WHEN @minutes_to > 240 THEN N'MORE THAN 4 HOURS - the installer stops the site while it upgrades, and Microsoft Graph gives up on a call notification after 4 hours. If you import Teams calls, scale up, or run the manual scripts with the site running'
   WHEN @minutes_to IS NULL THEN N'UNKNOWN' ELSE N'OK' END;

-- 2. The same in one sentence, as the installer logs it. The status is repeated because this line is easily read on its own.
SELECT estimate = @estimate, status = @status;

-- 3. Which tables the time goes to.
SELECT table_name = t.name, status = CASE WHEN OBJECT_ID(t.name, N'U') IS NULL THEN N'MISSING, or this account cannot see it' ELSE N'OK' END, row_count = CAST(ISNULL(s.row_count, 0) AS bigint),
 data_mb = CAST(ISNULL(s.data_pages, 0) / 128.0 AS decimal(18, 1)), index_mb = CAST(ISNULL(s.index_pages, 0) / 128.0 AS decimal(18, 1)), long_texts_mb = CAST(ISNULL(s.kept_pages, 0) / 128.0 AS decimal(18, 1))
FROM (VALUES (N'dbo.copilot_interactions'), (N'dbo.copilot_interaction_keywords'), (N'dbo.copilot_prompt_classifications'),
 (N'conversation_content.interaction_bodies'), (N'conversation_content.response_summaries'), (N'conversation_content.read_audit')) t (name)
OUTER APPLY (SELECT row_count = SUM(CASE WHEN p.index_id IN (0, 1) AND a.type = 1 THEN p.rows ELSE 0 END), data_pages = SUM(CASE WHEN p.index_id IN (0, 1) AND a.type <> 2 THEN a.used_pages ELSE 0 END),
  index_pages = SUM(CASE WHEN p.index_id > 1 THEN a.used_pages ELSE 0 END), kept_pages = SUM(CASE WHEN p.index_id IN (0, 1) AND a.type = 2 THEN a.used_pages ELSE 0 END)
 FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = CASE a.type WHEN 2 THEN p.partition_id ELSE p.hobt_id END WHERE p.object_id = OBJECT_ID(t.name, N'U')) s
ORDER BY data_mb DESC, table_name;
