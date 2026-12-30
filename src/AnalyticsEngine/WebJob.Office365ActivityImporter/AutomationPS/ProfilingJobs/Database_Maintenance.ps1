# Index and statistics maintenance for the database.
# Depends on the SPs created by this solution: https://ola.hallengren.com/sql-server-index-and-statistics-maintenance.html
#
# MaintenanceType:
#   weekly      - applies the database's history policy, then maintains indexes + statistics
#                 (core import tables incl. audit_events / users / sites and all
#                 copilot_* + event_meta_* tables, plus profiling + activity logs).
#                 This is the one to schedule weekly.
#   activitylog - legacy, targeted run for just the *_activity_log usage tables
#                 (kept for back-compat; 'weekly' already covers these).

param(
    [Parameter(Mandatory=$true)]
    [string]$MaintenanceType
)
$ErrorActionPreference = 'Stop'
$VerbosePreference = 'SilentlyContinue'

# A previous SQL login or profiling target may still exist after an upgrade. Neither authorises cleanup.
$targetJson = Get-AutomationVariable -Name "DatabaseMaintenanceTarget"
if (!$targetJson) { throw 'Missing DatabaseMaintenanceTarget. Run the updated installer before scheduling maintenance.' }
$target = ConvertFrom-Json -InputObject $targetJson
if ([string]::IsNullOrWhiteSpace($target.Server) -or [string]::IsNullOrWhiteSpace($target.Database) -or
    $target.UseManagedIdentity -isnot [bool]) {
    throw 'Invalid DatabaseMaintenanceTarget. Run the installer to refresh the SQL settings.'
}
$builder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new('MultipleActiveResultSets=True;Encrypt=True;Connection Timeout=60;Pooling=False')
$builder['Data Source'] = $target.Server
$builder['Initial Catalog'] = $target.Database
if (!$target.UseManagedIdentity) {
    $SqlCredential = Get-AutomationPSCredential -Name "SQLCredential"
    if (!$SqlCredential) { throw 'SQL login selected but SQLCredential is missing.' }
    $builder['User ID'] = $SqlCredential.UserName
    $builder['Password'] = $SqlCredential.GetNetworkCredential().Password
}
# Closing the job's connection must release its session-owned maintenance lock immediately.
$DatabaseConnection = [System.Data.SqlClient.SqlConnection]::new($builder.ConnectionString)
if ($target.UseManagedIdentity) {
    Connect-AzAccount -Identity | Out-Null
    $SqlAccessToken = Get-AzAccessToken -ResourceUrl "https://database.windows.net/"
    if ($SqlAccessToken.Token -is [System.Security.SecureString]) {
        # Newer Az modules return the token as a SecureString.
        $DatabaseConnection.AccessToken = [System.Net.NetworkCredential]::new('', $SqlAccessToken.Token).Password
    } else {
        $DatabaseConnection.AccessToken = $SqlAccessToken.Token
    }
}

$SqlCleanup = @'
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET DEADLOCK_PRIORITY LOW;
DECLARE @cutoff date, @revision int, @batch int = 2000, @removed int,
        @deadline datetime2 = DATEADD(second, 900, SYSUTCDATETIME());
SELECT @cutoff = DATEADD(day, -retention_days, CONVERT(date, SYSUTCDATETIME())), @revision = revision
FROM dbo.database_maintenance WHERE id = 1 AND cleanup_enabled = 1 AND retention_days BETWEEN 30 AND 3650;
IF @cutoff IS NULL BEGIN SELECT 'disabled'; RETURN; END;
SET LOCK_TIMEOUT 30000;

-- The date is the date of the fact, not the last time the importer touched it.
-- Deliberately never infer deletion targets from column types or table names.
DECLARE @work TABLE (step int IDENTITY PRIMARY KEY, fact sysname, stamp sysname);
INSERT @work (fact, stamp) VALUES
 ('teams_user_activity_log','date'), ('teams_user_device_usage_log','date'),
 ('outlook_user_activity_log','date'), ('sharepoint_user_activity_log','date'),
 ('onedrive_user_activity_log','date'), ('onedrive_usage_activity_log','date'),
 ('platform_user_activity_log','date'), ('yammer_user_activity_log','date'),
 ('yammer_group_activity_log','date'), ('yammer_device_activity_log','date'),
 ('copilot_usage_user_activity_log','date'), ('cowork_usage_user_activity_log','date'),
 ('copilot_user_count_log','report_date'), ('sharepoint_sites_file_stats_log','week_ending'),
 ('team_membership_log','date'), ('teams_channel_tabs_log','date'),
 ('teams_user_channel_reactions','date'), ('teams_channel_stats_log','date'),
 ('azure_cost_daily','usage_date'), ('copilot_studio_credit_daily','usage_date'),
 ('copilot_studio_credit_user_daily','usage_date'), ('copilot_studio_credit_capacity','snapshot_utc'),
 ('copilot_cost_history','observation_date'), ('copilot_cost_observations','observation_date'),
 ('copilot_cost_context','observed_at'), ('user_license_history','valid_to_utc'),
 ('license_seat_count_history','observed_utc'), ('license_refresh_runs','completed_utc'),
 ('sent_emails','sent_date'), ('searches','date_time'), ('hits_clicked_elements','timestamp'),
 ('hits','hit_timestamp'), ('page_likes','created'), ('page_comments','created'),
 ('call_records','end'), ('audit_events','time_stamp'), ('ignored_audit_events','processed_timestamp'),
 ('copilot_interactions','created_utc'), ('import_log','time_stamp'),
 ('copilot_usage_report_import_log','imported_utc'), ('agent_cost_import_log','imported_utc'),
 ('copilot_interaction_import_log','run_finished_utc'), ('copilot_agent_catalog_import_log','completed_utc'),
 ('user_org_import_jobs','finished_utc'), ('sys_telemetry_reports','submitted');

-- The profiling extension is installed after the EF schema. Keep a whole week if any day is in scope.
IF OBJECT_ID(N'profiling.TraceLogs', N'U') IS NOT NULL INSERT @work VALUES ('TraceLogs','Datetime');
IF OBJECT_ID(N'profiling.ActivitiesWeekly', N'U') IS NOT NULL INSERT @work VALUES ('ActivitiesWeekly','MetricDate');
IF OBJECT_ID(N'profiling.ActivitiesWeeklyColumns', N'U') IS NOT NULL INSERT @work VALUES ('ActivitiesWeeklyColumns','date');
IF OBJECT_ID(N'profiling.UsageWeekly', N'U') IS NOT NULL INSERT @work VALUES ('UsageWeekly','date');

DECLARE @step int = 0, @fact sysname, @stamp sysname, @sql nvarchar(max);
CREATE TABLE #events (id uniqueidentifier PRIMARY KEY);
CREATE TABLE #ids (id int PRIMARY KEY);
CREATE TABLE #costs (observation_date date, object_id uniqueidentifier, PRIMARY KEY (observation_date, object_id));

-- Rotate after each committed batch so a large initial backlog cannot consume every week's window.
WHILE EXISTS (SELECT 1 FROM @work) AND SYSUTCDATETIME() < @deadline
BEGIN
    IF NOT EXISTS (SELECT 1 FROM @work WHERE step > @step) SET @step = 0;
    SELECT TOP (1) @step = step, @fact = fact, @stamp = stamp FROM @work WHERE step > @step ORDER BY step;
    BEGIN TRANSACTION;
    IF NOT EXISTS (SELECT 1 FROM dbo.database_maintenance WITH (UPDLOCK, HOLDLOCK)
                   WHERE id = 1 AND cleanup_enabled = 1 AND revision = @revision)
    BEGIN
        ROLLBACK;
        BREAK;
    END;
    IF @fact = 'audit_events'
    BEGIN
        TRUNCATE TABLE #events;
        INSERT #events SELECT TOP (@batch) id FROM dbo.audit_events WITH (UPDLOCK)
            WHERE time_stamp < @cutoff ORDER BY time_stamp;
        SET @removed = @@ROWCOUNT;
        IF @removed > 0
        BEGIN
            -- These relationships do not cascade. A newer tool event can outlive its chat.
            UPDATE t SET copilot_chat_id = NULL FROM dbo.copilot_tool_executions t JOIN #events e ON e.id = t.copilot_chat_id;
            DELETE t FROM dbo.copilot_event_files t JOIN #events e ON e.id = t.copilot_chat_id;
            DELETE t FROM dbo.copilot_event_meetings t JOIN #events e ON e.id = t.copilot_chat_id;
            DELETE t FROM dbo.copilot_chats t JOIN #events e ON e.id = t.event_id;
            IF OBJECT_ID(N'dbo.audit_event_azure_ad_props', N'U') IS NOT NULL
                DELETE t FROM dbo.audit_event_azure_ad_props t JOIN #events e ON e.id = t.event_id;
            IF OBJECT_ID(N'dbo.audit_event_exchange_props', N'U') IS NOT NULL
                DELETE t FROM dbo.audit_event_exchange_props t JOIN #events e ON e.id = t.event_id;
            IF OBJECT_ID(N'dbo.event_meta_stream', N'U') IS NOT NULL
                DELETE t FROM dbo.event_meta_stream t JOIN #events e ON e.id = t.event_id;
            DELETE t FROM dbo.event_meta_azure_ad t JOIN #events e ON e.id = t.event_id;
            DELETE t FROM dbo.event_meta_exchange t JOIN #events e ON e.id = t.event_id;
            DELETE t FROM dbo.event_meta_general t JOIN #events e ON e.id = t.event_id;
            DELETE t FROM dbo.event_meta_sharepoint t JOIN #events e ON e.id = t.event_id;
            DELETE t FROM dbo.event_meta_copilot_studio t JOIN #events e ON e.id = t.event_id;
            DELETE t FROM dbo.event_meta_power_app t JOIN #events e ON e.id = t.event_id;
            DELETE t FROM dbo.event_meta_power_automate_flow t JOIN #events e ON e.id = t.event_id;
            DELETE t FROM dbo.event_meta_power_bi t JOIN #events e ON e.id = t.event_id;
            DELETE t FROM dbo.audit_events t JOIN #events e ON e.id = t.id;
        END;
    END
    ELSE IF @fact = 'copilot_interactions'
        EXEC conversation_content.prune_interaction_history @cutoff, @batch, @removed OUTPUT;
    ELSE IF @fact = 'teams_channel_stats_log'
    BEGIN
        TRUNCATE TABLE #ids;
        INSERT #ids SELECT TOP (@batch) id FROM dbo.teams_channel_stats_log WITH (UPDLOCK)
            WHERE [date] < @cutoff ORDER BY [date];
        DELETE t FROM dbo.teams_channel_stats_log_keywords t JOIN #ids i ON i.id = t.channel_stats_log_id;
        DELETE t FROM dbo.teams_channel_stats_log_langs t JOIN #ids i ON i.id = t.channel_stats_log_id;
        DELETE t FROM dbo.teams_channel_stats_log t JOIN #ids i ON i.id = t.id;
        SET @removed = @@ROWCOUNT;
    END
    ELSE IF @fact = 'call_records'
    BEGIN
        TRUNCATE TABLE #ids;
        INSERT #ids SELECT TOP (@batch) id FROM dbo.call_records r WITH (UPDLOCK)
            WHERE r.start < @cutoff AND r.[end] < @cutoff
              AND NOT EXISTS (SELECT 1 FROM dbo.call_sessions s WHERE s.call_record_id = r.id AND s.[end] >= @cutoff)
            ORDER BY r.start;
        DELETE m FROM dbo.call_session_call_modalities m JOIN dbo.call_sessions s ON s.id = m.call_session_id JOIN #ids i ON i.id = s.call_record_id;
        DELETE s FROM dbo.call_sessions s JOIN #ids i ON i.id = s.call_record_id;
        DELETE f FROM dbo.call_feedback f JOIN #ids i ON i.id = f.call_id;
        DELETE f FROM dbo.call_failures f JOIN #ids i ON i.id = f.call_id;
        DELETE r FROM dbo.call_records r JOIN #ids i ON i.id = r.id;
        SET @removed = @@ROWCOUNT;
    END
    ELSE IF @fact = 'page_comments'
    BEGIN
        TRUNCATE TABLE #ids;
        INSERT #ids SELECT TOP (@batch) id FROM dbo.page_comments WITH (UPDLOCK) WHERE created < @cutoff;
        UPDATE c SET parent_id = NULL FROM dbo.page_comments c JOIN #ids i ON i.id = c.parent_id;
        DELETE c FROM dbo.page_comments c JOIN #ids i ON i.id = c.id;
        SET @removed = @@ROWCOUNT;
    END
    ELSE IF @fact = 'copilot_cost_observations'
    BEGIN
        TRUNCATE TABLE #costs;
        INSERT #costs SELECT TOP (@batch) observation_date, object_id FROM dbo.copilot_cost_observations WITH (UPDLOCK)
            WHERE observation_date < @cutoff ORDER BY observation_date;
        DELETE t FROM dbo.copilot_cost_services t JOIN #costs i ON i.observation_date = t.observation_date AND i.object_id = t.object_id;
        DELETE t FROM dbo.copilot_cost_unevaluated t JOIN #costs i ON i.observation_date = t.observation_date AND i.object_id = t.object_id;
        DELETE t FROM dbo.copilot_cost_observations t JOIN #costs i ON i.observation_date = t.observation_date AND i.object_id = t.object_id;
        SET @removed = @@ROWCOUNT;
    END
    ELSE
    BEGIN
        SET @sql = N'DELETE TOP (@batch) t FROM '
            + CASE WHEN @fact IN ('TraceLogs','ActivitiesWeekly','ActivitiesWeeklyColumns','UsageWeekly') THEN N'profiling.' ELSE N'dbo.' END
            + QUOTENAME(@fact) + N' t WHERE t.' + QUOTENAME(@stamp)
            + CASE WHEN @fact IN ('ActivitiesWeekly','ActivitiesWeeklyColumns','UsageWeekly') THEN N' < DATEADD(day,-6,@cutoff)' ELSE N' < @cutoff' END
            + CASE @fact
                WHEN 'hits' THEN N' AND NOT EXISTS (SELECT 1 FROM dbo.hits_clicked_elements c WITH (HOLDLOCK) WHERE c.hit_id = t.id AND c.[timestamp] >= @cutoff)'
                WHEN 'copilot_agent_catalog_import_log' THEN N' AND NOT EXISTS (SELECT 1 FROM dbo.copilot_agent_packages p WHERE p.import_run_id = t.run_id)'
                -- Diagnostics and licence reconciliation use these bounds even when every run has expired.
                WHEN 'license_refresh_runs' THEN N' AND t.completed_utc > (SELECT MIN(completed_utc) FROM dbo.license_refresh_runs)
                    AND t.completed_utc < (SELECT MAX(completed_utc) FROM dbo.license_refresh_runs)
                    AND NOT EXISTS (SELECT 1 FROM dbo.user_license_history h WHERE h.from_refresh_run_id = t.id OR h.to_refresh_run_id = t.id)
                    AND NOT EXISTS (SELECT 1 FROM dbo.license_seat_count_history s WHERE s.refresh_run_id = t.id)'
                ELSE N'' END + N'; SET @removed = @@ROWCOUNT;';
        EXEC sys.sp_executesql @sql, N'@batch int, @cutoff date, @removed int OUTPUT', @batch, @cutoff, @removed OUTPUT;
    END;
    IF @removed > 0
        UPDATE dbo.database_maintenance SET pruned_before = @cutoff
            WHERE id = 1 AND (pruned_before IS NULL OR pruned_before < @cutoff);
    COMMIT;
    IF @removed < @batch DELETE FROM @work WHERE step = @step;
END;
SET LOCK_TIMEOUT -1;
SELECT CASE WHEN EXISTS (SELECT 1 FROM @work) THEN 'partial' ELSE 'completed' END;
'@

$SqlCmdWeekly = @"
-- Keep the session lock, but never run IndexOptimize inside an interrupted cleanup batch.
IF @@TRANCOUNT > 0 ROLLBACK;
SET LOCK_TIMEOUT -1;
SET DEADLOCK_PRIORITY NORMAL;
SET XACT_ABORT OFF;

-- Maintain EVERY index + all statistics across the database. Ola's IndexOptimize
-- only touches indexes above the fragmentation thresholds, so after the first
-- pass the weekly run is cheap. @TimeLimit stops it gracefully within the
-- maintenance window (below the SqlCommand timeout) and it resumes next week.
DECLARE @result int, @database nvarchar(258) = QUOTENAME(DB_NAME());
EXECUTE @result = dbo.IndexOptimize
@Databases = @database,
@Indexes = 'ALL_INDEXES',
@FragmentationLow = NULL,
@FragmentationMedium = 'INDEX_REORGANIZE,INDEX_REBUILD_ONLINE,INDEX_REBUILD_OFFLINE',
@FragmentationHigh = 'INDEX_REBUILD_ONLINE,INDEX_REBUILD_OFFLINE',
@FragmentationLevel1 = 5,
@FragmentationLevel2 = 30,
@UpdateStatistics = 'ALL',
@TimeLimit = 8700,
@MaxDOP = 0;
IF @result <> 0 THROW 51000, 'IndexOptimize failed; check the maintenance job output.', 1;
"@

$SqlCmdActivityLog = @"
EXECUTE dbo.IndexOptimize
@Databases = 'USER_DATABASES',
@Indexes = '%.dbo.%_activity_log.%',
@FragmentationLow = NULL,
@FragmentationMedium = 'INDEX_REORGANIZE,INDEX_REBUILD_ONLINE,INDEX_REBUILD_OFFLINE',
@FragmentationHigh = 'INDEX_REBUILD_ONLINE,INDEX_REBUILD_OFFLINE',
@FragmentationLevel1 = 5,
@FragmentationLevel2 = 30,
@UpdateStatistics = 'ALL',
@MaxDOP = 0;
EXECUTE dbo.IndexOptimize
@Databases = 'USER_DATABASES',
@Indexes = '%.dbo.teams_user_device_usage_log.%',
@FragmentationLow = NULL,
@FragmentationMedium = 'INDEX_REORGANIZE,INDEX_REBUILD_ONLINE,INDEX_REBUILD_OFFLINE',
@FragmentationHigh = 'INDEX_REBUILD_ONLINE,INDEX_REBUILD_OFFLINE',
@FragmentationLevel1 = 5,
@FragmentationLevel2 = 30,
@UpdateStatistics = 'ALL',
@MaxDOP = 0;
"@

switch ($MaintenanceType.ToLower()) {
    "weekly" { $SqlCmd = $SqlCmdWeekly }
    "activitylog" { $SqlCmd = $SqlCmdActivityLog }
    Default {
        throw "Invalid maintenance type: $MaintenanceType"
    }
}

function Get-MaintenanceFailure($Exception) {
    while ($Exception) {
        if ($Exception -is [System.Data.SqlClient.SqlException]) { return "SQL error $($Exception.Number)" }
        $Exception = $Exception.InnerException
    }
    return 'command failure'
}

$stage = 'SQL connection'
$started = $false
$cleanupError = $null
try {
    $DatabaseConnection.Open()
    $Cmd = New-Object system.Data.SqlClient.SqlCommand
    $Cmd.Connection = $DatabaseConnection
    $Cmd.CommandTimeout = 9600
    if ($MaintenanceType -eq 'weekly') {
        $stage = 'Weekly maintenance lock and schema check'
        $Cmd.CommandText = @'
DECLARE @lock int;
EXEC @lock = sys.sp_getapplock @Resource = 'AnalyticsWeeklyMaintenance', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
IF @lock < 0 THROW 51000, 'Weekly maintenance is already running.', 1;
SELECT COUNT(*) FROM dbo.__MigrationHistory
WHERE ContextKey = N'Common.Entities.Migrations.Configuration' AND MigrationId = N'202612281500001_DatabaseMaintenance';
'@
        # Keep policy SQL in a separate batch: a deferred upgrade may not have the table yet.
        if ($Cmd.ExecuteScalar() -eq 0) {
            Write-Warning 'History cleanup skipped until the DBA applies 202612281500001_DatabaseMaintenance. Running index and statistics maintenance only.'
        } else {
            $stage = 'Maintenance policy check'
            $Cmd.CommandText = @'
UPDATE dbo.database_maintenance SET last_started_utc = SYSUTCDATETIME(), last_result = 'running' WHERE id = 1;
IF @@ROWCOUNT <> 1 THROW 51000, 'Missing database maintenance policy.', 1;
'@
            $Cmd.ExecuteNonQuery() | Out-Null
            $started = $true
            $stage = 'History cleanup'
            $Cmd.CommandTimeout = 1020
            $Cmd.CommandText = $SqlCleanup
            try {
                $cleanup = $Cmd.ExecuteScalar()
                Write-Output "History cleanup: $cleanup"
            }
            catch {
                if ($DatabaseConnection.State -ne 'Open') { throw }
                $cleanupError = Get-MaintenanceFailure $_.Exception
                Write-Warning "History cleanup failed ($cleanupError). Continuing with index and statistics maintenance."
            }
        }
        $Cmd.CommandTimeout = 9400
    }

    $stage = 'Index maintenance'
    $Cmd.CommandText = $SqlCmd
    $Cmd.ExecuteNonQuery() | Out-Null
    if ($started) {
        $stage = 'Maintenance result update'
        if (!$cleanupError) {
            $Cmd.CommandText = "UPDATE dbo.database_maintenance SET last_completed_utc = SYSUTCDATETIME(), last_result = @result WHERE id = 1"
            $Cmd.Parameters.Add('@result', [System.Data.SqlDbType]::VarChar, 20).Value = $cleanup
            $Cmd.ExecuteNonQuery() | Out-Null
        } else {
            $Cmd.CommandText = "UPDATE dbo.database_maintenance SET last_result = 'failed' WHERE id = 1"
            $Cmd.ExecuteNonQuery() | Out-Null
        }
    }

    Write-Output "Index maintenance $MaintenanceType completed"
}
catch {
    $failure = "$stage failed ($(Get-MaintenanceFailure $_.Exception))."
    if ($cleanupError) { $failure = "History cleanup failed ($cleanupError). $failure" }
    if ($started -and $DatabaseConnection.State -eq 'Open') {
        $Cmd.CommandText = "IF @@TRANCOUNT > 0 ROLLBACK; UPDATE dbo.database_maintenance SET last_result = 'failed' WHERE id = 1"
        try { $Cmd.ExecuteNonQuery() | Out-Null }
        catch { Write-Warning "Could not record the failed result ($(Get-MaintenanceFailure $_.Exception))." }
    }
    throw $failure
}
finally {
    $DatabaseConnection.Close()
    $DatabaseConnection.Dispose()
}
if ($cleanupError) { throw "History cleanup failed ($cleanupError). Index maintenance completed." }
