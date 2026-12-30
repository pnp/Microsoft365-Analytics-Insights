using namespace System.Data.SqlClient

function New-AnalyticsConnection($Config) {
    $builder = [SqlConnectionStringBuilder]::new(
        'Encrypt=True;TrustServerCertificate=False;Pooling=False;Enlist=False;ConnectRetryCount=0;Connect Timeout=60')
    $builder['Data Source'] = "tcp:$($Config.Server).database.windows.net,1433"
    $builder['Initial Catalog'] = $Config.Database
    if ($Config.SqlAuth -eq 'EntraId') {
        $token = Get-InstallerToken $Config 'database.windows.net'
        $connection = [SqlConnection]::new($builder.ConnectionString)
        $connection.AccessToken = $token
        return $connection
    }
    if (!$Config.SqlPassword -or $Config.SqlLogin -isnot [string] -or [string]::IsNullOrWhiteSpace($Config.SqlLogin)) {
        throw 'SqlLogin requires the saved SQL administrator name and encrypted password. No authentication fallback was attempted.'
    }
    $Config.SqlPassword.MakeReadOnly()
    $credential = [SqlCredential]::new($Config.SqlLogin, $Config.SqlPassword)
    return [SqlConnection]::new($builder.ConnectionString, $credential)
}

function Get-UpgradePosition($Connection, $Steps) {
    # Check the physical interaction ID upgrade as well as EF history (DefaultRuntimeHealth.ReadSchemaAsync).
    $cmd = $Connection.CreateCommand()
    $cmd.CommandText = @'
SELECT CONVERT(nvarchar(60), DATABASEPROPERTYEX(DB_NAME(), 'Updateability')),
       OBJECT_ID(N'dbo.copilot_interaction_id_upgrade', N'U'),
       (SELECT COUNT(*) FROM sys.columns WHERE user_type_id = TYPE_ID(N'bigint') AND (
          (object_id = OBJECT_ID(N'dbo.copilot_interactions', N'U') AND name = N'id')
       OR (object_id = OBJECT_ID(N'dbo.copilot_interaction_keywords', N'U') AND name IN (N'id', N'interaction_id'))
       OR (object_id = OBJECT_ID(N'dbo.copilot_prompt_classifications', N'U') AND name = N'interaction_id')));
IF OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NOT NULL
    SELECT MigrationId FROM dbo.__MigrationHistory WHERE ContextKey = N'Common.Entities.Migrations.Configuration';
'@
    try {
        $reader = $cmd.ExecuteReader()
        try {
            if (!$reader.Read() -or $reader.GetValue(0) -ne 'READ_WRITE') { throw 'A writable existing analytics database is required.' }
            $checkpoint = !$reader.IsDBNull(1)
            $wideColumns = $reader.GetInt32(2)
            if (!$reader.NextResult()) { throw 'Cannot read EF migration history. Check access; fresh databases cannot be initialised here.' }
            $applied = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            while ($reader.Read()) { $null = $applied.Add($reader.GetString(0)) }
        } finally { $reader.Dispose() }
    } finally { $cmd.Dispose() }

    $baseline = $Steps[0].Previous
    if (!$applied.Contains($baseline)) { throw "Missing prerequisite $baseline. Use the preceding release or the DBA route." }
    $position = 0
    while ($position -lt $Steps.Count -and $applied.Contains($Steps[$position].Id)) { $position++ }
    $expected = if ($position) { $Steps[$position - 1].Id } else { $baseline }
    foreach ($id in $applied) {
        if ([string]::CompareOrdinal($id, $expected) -gt 0 -or
            ([string]::CompareOrdinal($id, $baseline) -gt 0 -and $id -cnotin $Steps.Id)) {
            throw 'Database history is newer, out of order or not on this release chain. Do not downgrade or edit history.'
        }
    }
    $widen = '202612221200001_WidenCopilotInteractionIds'
    if (($checkpoint -and ($position -eq $Steps.Count -or $Steps[$position].Id -ne $widen)) -or
        ($applied.Contains($widen) -and $wideColumns -ne 4)) {
        throw 'Incomplete Copilot interaction ID upgrade. Check the schema and write guards with a DBA.'
    }
    return $position
}

function Invoke-ReleaseMigrations($Connection, $Steps, [switch] $Apply) {
    if ($Apply) {
        # Share the Windows upgrader's session lock. No pooling or reconnect: losing this session must stop the run.
        $lock = $Connection.CreateCommand()
        $lock.CommandText = @'
DECLARE @turn int;
EXEC @turn = sys.sp_getapplock @Resource=N'AnalyticsDatabaseUpgrade', @LockMode=N'Exclusive',
    @LockOwner=N'Session', @LockTimeout=0;
SELECT @turn;
'@
        try {
            if ($lock.ExecuteScalar() -lt 0) { throw 'Another database upgrade holds the installer lock. Wait and check again.' }
        } finally { $lock.Dispose() }
    }
    $position = Get-UpgradePosition $Connection $Steps
    Write-Host "  Incremental SQL: $position of $($Steps.Count) already recorded."
    if ($position -lt $Steps.Count) {
        Write-Host "  Next unverified migration: $($Steps[$position].Id). An interrupted script may have committed changes."
    }
    if (!$Apply) {
        Write-Host '  History and schema read. This does not prove DDL permissions or that writers have stopped.'
        return
    }
    while ($position -lt $Steps.Count) {
        $step = $Steps[$position]
        $batches = @([regex]::Split($step.Sql, '(?im)^[ \t]*GO[ \t]*\r?$') | Where-Object { ![string]::IsNullOrWhiteSpace($_) })
        $stage = 'starting'
        # Informational SQL can include an entire server error. Only emit fixed labels.
        $progress = [SqlInfoMessageEventHandler]{
            param($sender, $eventArgs)
            switch -Regex ($eventArgs.Message) {
                ': building online\.$'  { Write-Host '    Building an index online.' }
                ': building offline\.$' { Write-Host '    Building an index offline. Keep writers paused.' }
                default { Write-Host '    SQL progress received; waiting for verification.' }
            }
        }
        $Connection.add_InfoMessage($progress)
        try {
            for ($i = 0; $i -lt $batches.Count; $i++) {
                $stage = "batch $($i + 1) of $($batches.Count)"
                Write-Host "  Applying $($step.Id): $stage ..."
                $cmd = $Connection.CreateCommand()
                try {
                    $cmd.CommandText = $batches[$i]
                    $cmd.CommandTimeout = 0
                    $null = $cmd.ExecuteNonQuery()
                } finally { $cmd.Dispose() }
            }
            $stage = 'verifying the history stamp'
            if ((Get-UpgradePosition $Connection $Steps) -ne ($position + 1)) { throw 'Unexpected migration position.' }
        } catch {
            $cause = $_.Exception
            while ($cause.InnerException -and $cause -isnot [SqlException]) { $cause = $cause.InnerException }
            $reason = if ($cause -is [SqlException]) { "SQL error $($cause.Number)" } else { 'Upgrade interrupted' }
            throw "$reason at $($step.Id) ($stage). Keep writers paused; committed changes are not rolled back. Run TestDatabase with the same approved release. Have the DBA verify the schema and history before rerunning UpgradeDatabase. Never edit migration history."
        } finally { $Connection.remove_InfoMessage($progress) }
        Write-Host "  Verified $($step.Id)."
        $position++
    }
    Write-Host '  Release migration stamps verified. Keep writers paused until matching content and settings are verified.'
}

function Invoke-AnalyticsDatabase($Config, $Steps, [switch] $Apply) {
    $connection = New-AnalyticsConnection $Config
    try {
        $connection.Open()
        Invoke-ReleaseMigrations $connection $Steps -Apply:$Apply
    } catch [SqlException] {
        throw "SQL error $($_.Exception.Number). Check connectivity, the configured identity, permissions and migration history. If a batch failed, keep writers paused; committed changes are not rolled back."
    } finally { $connection.Dispose() }
}
