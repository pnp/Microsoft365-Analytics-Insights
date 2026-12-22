<#
.SYNOPSIS
    Performance benchmark for milestone 27: governed capture of full Copilot prompts, responses and
    response summaries in the conversation_content schema.

.DESCRIPTION
    Builds a synthetic Contoso tenant in its own database (ConversationContentBenchmark.sql), applies the
    REAL migration script (202612041500001_AddCopilotConversationContent.manual.sql) and measures what
    capture costs, with capture off and on.

    M0, F11 and F7 states (a) to (c) measure that migration, so they run on the schema of its day, where
    interaction ids are int. The script then upgrades the filled database with the REAL later scripts that
    touch the content schema, the last being WidenCopilotInteractionIds (bigint interaction ids), and every
    other measurement runs on that current schema. Migrations that don't touch it are only recorded.

      M0  applying the migration to a database with millions of interactions while a writer inserts, with
          and without a long-running reader (lock modes, blocking, duration);
      M1  importer throughput: the capture table-valued-parameter calls in batches of 500/1000/2000 bodies
          against an EF6-style row-by-row save of the same chunk, and .NET gzip throughput;
      M2  storage per body and per summary (in-row / LOB / row-overflow), against two alternative layouts
          (large value types out of row; uncompressed nvarchar(max));
      M3  log generated per capture batch, per expiry batch and per purge window;
      M4  the portal's real aggregate queries over copilot_interactions with capture off and on (reads and
          plan shape must not change);
      M5  conversation_content.read_conversations at several selectivities and pages;
      M6  expire_content throughput, log and blocking, alone and with concurrent capture;
      M7  user purge (UserScopePurgeEngine windows, "Clean Data By User") and "Clean Old Data", with and
          without content, under concurrent capture.

    and the design-review additions (where a shape is compared, the comparison point is a TEST-ONLY
    procedure in ConversationContentBenchmark.Capture.sql or an inline statement, never a shipped object):

      F7  the M4 aggregates and the purge paths (Clean Data By User for a heavy user, Clean Old Data's
          interaction delete) in four states: (a) before the migration, (b) migrated with empty content
          tables, (c) migrated with content, (d) the same content on the current schema. The parent deletes
          gain two cascading foreign keys, so (a) vs (b) vs (c) shows the FK-check and cascade operators and
          what they cost; (c) vs (d) shows what the later migrations change, 64-bit ids above all;
      F11 upgrade lock behaviour: a REPEATABLE READ reader holding locks on copilot_interactions while the
          migration runs (the Sch-M wait and the readers queued behind it), once shorter and once longer
          than the foreign key batch's 30 s limit (51150 / 1222, what is left behind), then a re-run;
      F12 expiry statement shapes: the previous unordered DELETE TOP (n) against the shipped oldest-first
          batch at 1,000-5,000 rows: locks held, escalation, plan, log, time per batch alone and with
          concurrent capture, a back-filled tail, and an expiry day of each shape
          (bench.expire_content_unordered keeps the previous shape for comparison);
      F13 read_conversations (which pages the narrow keys first), on the user and all-users paths: sparse
          and empty capture, a deep keyset page and four concurrent readers. (M27 removed the agent-scoped
          read, so there are no agent scenarios and no candidate copilot_chats indexes);
      F14 byte-budgeted capture TVP batches (2/8/32/64 MB) with a long-tail body distribution: rows/s,
          MB/s, client memory, tempdb, log, and the capture plan without column statistics;
      STATUS conversation_content.get_content_status, which the portal's Read action runs before every
          read_conversations page: narrow and wide periods, against no, a realistic and three large
          capture-gap histories (up to a year of gaps every 10 minutes), with the cached plan compiled
          first for a narrow and then for a wide period. The procedure is made to match its current
          definition first (or -MigrationScript's, when that is given) and capture_gaps' indexes to match
          -MigrationScript's, so a changed definition is measured by the same command.

    Reading the report: every table states its method. "Reads" are logical reads (in-row + LOB) from
    STATISTICS IO, the stable signal; "ms" is client elapsed time (median of warm runs; the cold run is
    discarded), indicative on a shared machine; "Plan" lists the operators per table from the actual plan
    ("(lookup)" marks key lookups, "parallel" a parallel plan). A section with "Same rows as shipped = NO"
    means a candidate returned a different page than the shipped procedure: treat that as a bug, not a
    speed-up.

    Method (src/AnalyticsEngine/.github/copilot-instructions.md, "Prove every schema change improves
    performance"): STATISTICS IO and TIME, the median of -Repeats warm runs with the first (cold) run
    discarded, OPTION (RECOMPILE) where the shipped statement has it, more than one selectivity, and the
    plan operators from the actual plan. Log bytes come from sys.dm_tran_database_transactions inside a
    transaction where the code allows one, and otherwise from the growth of sys.dm_io_virtual_file_stats
    for the log file (which includes sector padding, so it slightly overstates small transactions).

    The database is created with READ_COMMITTED_SNAPSHOT and ALLOW_SNAPSHOT_ISOLATION on, as Azure SQL
    Database creates them, and in SIMPLE recovery (log GENERATED per operation is the same as in FULL for
    every measured statement; only the bulk fixture load is minimally logged).

.PARAMETER ServerInstance
    A dedicated instance is strongly recommended, e.g. "sqllocaldb create M27Perf -s" then
    "(localdb)\M27Perf". SQL Server 2025 LocalDB (Express) allows 50 GB per database, enough for 10M
    interactions with content; SQL Server 2019 LocalDB allows 10 GB.

.PARAMETER DatabaseName
    The fixture database. A fresh run creates it, and stops before changing anything if a database by that
    name already exists ("already exists ... Nothing was changed"): it never replaces one. At the end it
    drops only the database it created itself, identified by the database_id and create_date it recorded
    when it created it, so a database restored or recreated under that name in the meantime is left alone.
    It also marks the database with the database extended property m27_bench_fixture, and -SkipFixture uses
    only a database that carries it ("not a benchmark fixture; refusing to drop or use it").

.PARAMETER Interactions
    Interactions to generate (half prompts, half responses), spread over -HistoryDays days. Content
    exists for the newest -RetentionDays days.

.PARAMETER Measurements
    Which of M0..M7 and F7, F11..F14 to run. F7 state (a) and F11 need a database without the migration
    (a fresh fixture, or one after bench.drop_content). M7 is destructive (it purges users), so it always
    runs last. COD (not in the default list) compares Clean Old Data's interaction delete as it shipped
    with the batched loop #968 replaces it with; it deletes and commits four days of history with content.
    STATUS (not in the default list) times get_content_status; it seeds synthetic capture gaps and deletes
    them again, and first makes the procedure and capture_gaps' indexes match the scripts (see above).

.PARAMETER NoAdr
    Create the database without accelerated database recovery. Azure SQL Database always has it on, so
    the default matches production; use this only to compare.

.PARAMETER SkipFixture
    Reuse the database built by an earlier run (with -KeepDatabase). It must carry the fixture mark. This run
    didn't create it, so it never drops it, with or without -KeepDatabase. One that is still on the older
    schema is upgraded first; one that is already upgraded keeps its content, so M0 only probes locks.

.PARAMETER CompareReadProc
    A second read procedure with read_conversations' parameters (e.g. an earlier build's body installed
    under a bench name). M5 and F13 run it beside the shipped one on the same data and compare the rows.

.EXAMPLE
    .\Invoke-ConversationContentBenchmark.ps1 -Interactions 1000000 -KeepDatabase

.EXAMPLE
    .\Invoke-ConversationContentBenchmark.ps1 -Interactions 1000000 -SkipFixture -Measurements M5

.NOTES
    Output: a markdown report in Benchmarks\artifacts\ (git-ignored), one section per measurement, written
    as each one finishes, plus the raw samples as JSON. Read "reads" as the stable signal and elapsed times
    as indicative: on a shared machine they are noisy, which is why every figure is a median.
    Synthetic data only. Never paste real names, counts or plans into a PR or a release note.
#>
param(
    [string]$ServerInstance = "(localdb)\M27Perf",
    [string]$DatabaseName = "ConversationContentBench_m27perf",
    [int]$Interactions = 1000000,
    [int]$HistoryDays = 46,
    [int]$RetentionDays = 30,
    [int]$Repeats = 5,
    [string[]]$Measurements = @('M0', 'F11', 'M4', 'F7', 'M2', 'M5', 'F13', 'M3', 'M6', 'F12', 'M1', 'F14', 'M7'),
    [string]$SqlcmdPath = "C:\Program Files\Microsoft SQL Server\Client SDK\ODBC\170\Tools\Binn\SQLCMD.EXE",
    [string]$MigrationScript,
    [string]$OutputPath,
    [switch]$SkipFixture,
    [switch]$KeepDatabase,
    [string]$CompareReadProc,
    # Azure SQL Database always runs with accelerated database recovery; turn it off only to compare.
    [switch]$NoAdr
)

$ErrorActionPreference = "Stop"
# pwsh -File passes "-Measurements M5,F13" as one string: accept commas as well as an array.
$Measurements = @($Measurements | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
if ($DatabaseName -notmatch '^[A-Za-z0-9_]+$') { throw "Use a simple database name: letters, digits and underscores." }

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$fixturePath = Join-Path $scriptRoot "ConversationContentBenchmark.sql"
$capturePath = Join-Path $scriptRoot "ConversationContentBenchmark.Capture.sql"
$migrationsRoot = (Resolve-Path (Join-Path $scriptRoot "..\Common\Entities\Migrations")).Path
$contentMigration = '202612041500001_AddCopilotConversationContent'
# STATUS measures the current get_content_status, which a later migration replaced, unless a script is given.
$statusScript = $MigrationScript
if (-not $MigrationScript) {
    $MigrationScript = Join-Path $migrationsRoot "$contentMigration.manual.sql"
    $statusScript = Join-Path $migrationsRoot "202612181000001_BoundConversationCaptureGapStatus.manual.sql"
}
$MigrationScript = (Resolve-Path $MigrationScript).Path
$statusScript = (Resolve-Path $statusScript).Path
$artifactRoot = Join-Path $scriptRoot "artifacts"
New-Item -ItemType Directory -Path $artifactRoot -Force | Out-Null
$stamp = (Get-Date).ToUniversalTime().ToString("yyyyMMdd-HHmmss")
if (-not $OutputPath) { $OutputPath = Join-Path $artifactRoot ("ConversationContent-{0}-{1}.md" -f $Interactions, $stamp) }
$jsonPath = [System.IO.Path]::ChangeExtension($OutputPath, ".json")
$raw = [ordered]@{}

$cs = "Data Source=$ServerInstance;Initial Catalog=$DatabaseName;Integrated Security=true;TrustServerCertificate=True;Connect Timeout=60;Application Name=M27Bench;Pooling=false"
$csMaster = "Data Source=$ServerInstance;Initial Catalog=master;Integrated Security=true;TrustServerCertificate=True;Connect Timeout=60;Pooling=false"

# ------------------------------------------------------------------------------------------------
# Plumbing
# ------------------------------------------------------------------------------------------------
function Write-Report([string]$Text) {
    Add-Content -Path $OutputPath -Value $Text -Encoding utf8
    Write-Host $Text
}
function Save-Raw { $raw | ConvertTo-Json -Depth 8 | Set-Content -Path $jsonPath -Encoding utf8 }
function Log([string]$m) { Write-Host ("[{0:HH:mm:ss}] {1}" -f (Get-Date).ToUniversalTime(), $m) }

function Open-Conn([string]$c = $cs) {
    $x = New-Object System.Data.SqlClient.SqlConnection $c
    $x.Open()
    return $x
}

function New-Cmd($Conn, [string]$Sql, [hashtable]$Params = @{}, $Tran = $null) {
    $cmd = $Conn.CreateCommand()
    $cmd.CommandText = $Sql
    $cmd.CommandTimeout = 0
    if ($Tran) { $cmd.Transaction = $Tran }
    foreach ($k in $Params.Keys) {
        $v = $Params[$k]
        if ($v -is [datetime]) {
            # The columns are datetime; send datetime, as the application does.
            $p = $cmd.Parameters.Add("@$k", [System.Data.SqlDbType]::DateTime); $p.Value = $v
        }
        elseif ($null -eq $v) { [void]$cmd.Parameters.AddWithValue("@$k", [DBNull]::Value) }
        else { [void]$cmd.Parameters.AddWithValue("@$k", $v) }
    }
    return $cmd
}

function Invoke-NonQuery($Conn, [string]$Sql, [hashtable]$Params = @{}, $Tran = $null) {
    $cmd = New-Cmd $Conn $Sql $Params $Tran
    [void]$cmd.ExecuteNonQuery()
    $cmd.Dispose()
}

function Invoke-Scalar($Conn, [string]$Sql, [hashtable]$Params = @{}, $Tran = $null) {
    $cmd = New-Cmd $Conn $Sql $Params $Tran
    $v = $cmd.ExecuteScalar()
    $cmd.Dispose()
    return $v
}

function Invoke-Rows($Conn, [string]$Sql, [hashtable]$Params = @{}, $Tran = $null) {
    $cmd = New-Cmd $Conn $Sql $Params $Tran
    $table = New-Object System.Data.DataTable
    $reader = $cmd.ExecuteReader()
    $table.Load($reader)
    $reader.Close()
    $cmd.Dispose()
    return , $table
}

function Get-Median([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    $count = $sorted.Count
    if ($count -eq 0) { return 0 }
    if ($count % 2 -eq 1) { return $sorted[[int](($count - 1) / 2)] }
    return ($sorted[$count / 2 - 1] + $sorted[$count / 2]) / 2
}

function Get-Percentile([double[]]$Values, [double]$P) {
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count -eq 0) { return 0 }
    $i = [Math]::Min($sorted.Count - 1, [Math]::Max(0, [int][Math]::Ceiling($P * $sorted.Count) - 1))
    return $sorted[$i]
}

function Get-LogBytesWritten($Conn) {
    return [int64](Invoke-Scalar $Conn "SELECT num_of_bytes_written FROM sys.dm_io_virtual_file_stats(DB_ID(), 2);")
}

function Get-TranLogBytes($Conn, $Tran) {
    return [int64](Invoke-Scalar $Conn "SELECT ISNULL(SUM(database_transaction_log_bytes_used), 0) FROM sys.dm_tran_database_transactions dt JOIN sys.dm_tran_session_transactions st ON st.transaction_id = dt.transaction_id WHERE st.session_id = @@SPID AND dt.database_id = DB_ID();" @{} $Tran)
}

<#
    Runs a command with STATISTICS IO and TIME and returns logical reads (in-row + LOB), physical reads,
    per-table reads, server CPU, client elapsed and rows returned. Every result set is read to the end,
    so the cost of sending body text to the client is included in the elapsed time.
#>
function Measure-Command2($Conn, [string]$Sql, [hashtable]$Params = @{}, [switch]$Plan, [string]$PlanMarker, [switch]$LastRow) {
    $messages = New-Object System.Collections.ArrayList
    $handler = [System.Data.SqlClient.SqlInfoMessageEventHandler] { param($s, $e) foreach ($err in $e.Errors) { [void]$messages.Add($err.Message) } }
    $Conn.add_InfoMessage($handler)
    $plans = New-Object System.Collections.Generic.List[string]
    $rows = 0; $last = $null
    $sw = New-Object System.Diagnostics.Stopwatch
    try {
        Invoke-NonQuery $Conn ("SET STATISTICS IO ON; SET STATISTICS TIME ON;" + $(if ($Plan) { " SET STATISTICS XML ON;" } else { "" }))
        $cmd = New-Cmd $Conn $Sql $Params
        $sw.Start()
        $reader = $cmd.ExecuteReader()
        do {
            $isPlan = $reader.FieldCount -eq 1 -and $reader.GetName(0) -like '*Showplan*'
            while ($reader.Read()) {
                if ($isPlan) { $plans.Add([string]$reader.GetValue(0)) }
                elseif ($LastRow) { $rows++; $last = @{}; for ($f = 0; $f -lt $reader.FieldCount; $f++) { $last[$reader.GetName($f)] = $reader.GetValue($f) } }
                else { $rows++; for ($f = 0; $f -lt $reader.FieldCount; $f++) { [void]$reader.GetValue($f) } }
            }
        } while ($reader.NextResult())
        $reader.Close()
        $sw.Stop()
        $cmd.Dispose()
        Invoke-NonQuery $Conn "SET STATISTICS IO OFF; SET STATISTICS TIME OFF; SET STATISTICS XML OFF;"
    }
    finally { $Conn.remove_InfoMessage($handler) }

    $reads = 0; $lob = 0; $physical = 0; $cpu = 0; $perTable = @{}
    foreach ($message in $messages) {
        foreach ($m in [regex]::Matches($message, "Table '([^']+)'\. Scan count \d+, logical reads (\d+), physical reads (\d+)(?:, page server reads \d+)?, read-ahead reads (\d+)(?:, page server read-ahead reads \d+)?, lob logical reads (\d+), lob physical reads (\d+)")) {
            $table = $m.Groups[1].Value -replace '_{5,}[0-9A-F]+$', ''
            $value = [int64]$m.Groups[2].Value + [int64]$m.Groups[5].Value
            $reads += [int64]$m.Groups[2].Value
            $lob += [int64]$m.Groups[5].Value
            $physical += [int64]$m.Groups[3].Value + [int64]$m.Groups[4].Value + [int64]$m.Groups[6].Value
            if ($perTable.ContainsKey($table)) { $perTable[$table] += $value } else { $perTable[$table] = $value }
        }
        foreach ($m in [regex]::Matches($message, 'CPU time = (\d+) ms')) { $cpu += [int]$m.Groups[1].Value }
    }
    $ops = $null
    if ($Plan) { $ops = Get-PlanSummary -Plans $plans -Marker $PlanMarker }
    return [pscustomobject]@{
        Reads = $reads + $lob; LobReads = $lob; PhysicalReads = $physical; CpuMs = $cpu
        ElapsedMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 1); Rows = $rows; PerTable = $perTable; Plan = $ops; LastRow = $last
    }
}

<# Operators per table (and the joins) of the plan(s) whose statement text contains $Marker. #>
function Get-PlanSummary([System.Collections.Generic.List[string]]$Plans, [string]$Marker) {
    $out = New-Object System.Collections.Generic.List[string]
    foreach ($planText in $Plans) {
        $xml = [xml]$planText
        $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
        $ns.AddNamespace("p", "http://schemas.microsoft.com/sqlserver/2004/07/showplan")
        foreach ($stmt in $xml.SelectNodes("//p:StmtSimple", $ns)) {
            $text = $stmt.GetAttribute("StatementText")
            if ($Marker -and $text -notlike "*$Marker*") { continue }
            $operators = New-Object System.Collections.Generic.List[string]
            foreach ($relOp in $stmt.SelectNodes(".//p:RelOp", $ns)) {
                $object = $relOp.SelectSingleNode("./*/p:Object", $ns)
                $physicalOp = $relOp.GetAttribute('PhysicalOp')
                if ($object -eq $null) {
                    if ($physicalOp -in @('Hash Match', 'Nested Loops', 'Merge Join', 'Adaptive Join', 'Sort', 'Top', 'Table Spool', 'Index Spool')) {
                        $entry = "$physicalOp($($relOp.GetAttribute('LogicalOp')))"
                        if (-not $operators.Contains($entry)) { $operators.Add($entry) }
                    }
                    continue
                }
                $table = $object.GetAttribute("Table").Trim('[', ']')
                $index = $object.GetAttribute("Index").Trim('[', ']')
                $lookup = if ($relOp.SelectSingleNode("./p:IndexScan[@Lookup='1']", $ns) -or $relOp.SelectSingleNode("./*[@Lookup='1']", $ns)) { " (lookup)" } else { "" }
                $entry = "$physicalOp $table" + $(if ($index) { ".$index" } else { "" }) + $lookup
                if (-not $operators.Contains($entry)) { $operators.Add($entry) }
            }
            $dop = $stmt.SelectSingleNode(".//p:QueryPlan", $ns)
            $par = if ($dop -and [int]("0" + $dop.GetAttribute("DegreeOfParallelism")) -gt 1) { "parallel" } else { "serial" }
            $out.Add(($operators -join '; ') + " | $par")
        }
    }
    return ($out -join ' || ')
}

function Get-Summary([object[]]$Samples) {
    $perTable = @{}
    foreach ($t in ($Samples | ForEach-Object { $_.PerTable.Keys } | Sort-Object -Unique)) {
        $perTable[$t] = Get-Median ($Samples | ForEach-Object { if ($_.PerTable.ContainsKey($t)) { $_.PerTable[$t] } else { 0 } })
    }
    return [pscustomobject]@{
        Reads = Get-Median ($Samples | ForEach-Object { $_.Reads })
        LobReads = Get-Median ($Samples | ForEach-Object { $_.LobReads })
        PhysicalReads = Get-Median ($Samples | ForEach-Object { $_.PhysicalReads })
        CpuMs = Get-Median ($Samples | ForEach-Object { $_.CpuMs })
        ElapsedMs = Get-Median ($Samples | ForEach-Object { $_.ElapsedMs })
        MinMs = ($Samples | Measure-Object -Property ElapsedMs -Minimum).Minimum
        MaxMs = ($Samples | Measure-Object -Property ElapsedMs -Maximum).Maximum
        Rows = Get-Median ($Samples | ForEach-Object { $_.Rows })
        PerTable = $perTable
    }
}

<# Cold run discarded, then the median of $Repeats warm runs; the plan comes from one extra run. #>
function Measure-Repeated($Conn, [string]$Sql, [hashtable]$Params = @{}, [string]$PlanMarker, [int]$Runs = $Repeats) {
    $samples = @()
    for ($r = 0; $r -le $Runs; $r++) {
        $s = Measure-Command2 $Conn $Sql $Params
        if ($r -gt 0) { $samples += $s }
    }
    $summary = Get-Summary $samples
    $planRun = Measure-Command2 $Conn $Sql $Params -Plan -PlanMarker $PlanMarker
    $summary | Add-Member -NotePropertyName Plan -NotePropertyValue $planRun.Plan
    return $summary
}

function Format-Tables([hashtable]$PerTable) {
    return (($PerTable.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name -replace '^dbo\.|^conversation_content\.', '') $([int64]$_.Value)" }) -join ', ')
}

function Invoke-SqlcmdFile([string]$Path, [string]$Database = $DatabaseName) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $output = & $SqlcmdPath -S $ServerInstance -d $Database -E -I -C -b -i $Path 2>&1
    $code = $LASTEXITCODE
    $sw.Stop()
    return [pscustomobject]@{ ExitCode = $code; ElapsedMs = $sw.Elapsed.TotalMilliseconds; Output = ($output | Out-String) }
}

function Get-Storage($Conn, [string[]]$Tables) {
    $list = ($Tables | ForEach-Object { "OBJECT_ID(N'$_')" }) -join ', '
    return Invoke-Rows $Conn @"
SELECT OBJECT_SCHEMA_NAME(p.object_id) + N'.' + OBJECT_NAME(p.object_id) AS tbl, ISNULL(i.name, N'(heap)') AS idx, i.index_id,
       au.type_desc, SUM(au.total_pages) AS total_pages, SUM(au.used_pages) AS used_pages, SUM(au.data_pages) AS data_pages,
       MAX(p.rows) AS row_count, INDEXPROPERTY(p.object_id, i.name, 'IndexDepth') AS depth
FROM sys.partitions p
JOIN sys.allocation_units au ON au.container_id = CASE WHEN au.type IN (1, 3) THEN p.hobt_id ELSE p.partition_id END
JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
WHERE p.object_id IN ($list)
GROUP BY p.object_id, i.name, i.index_id, au.type_desc
ORDER BY tbl, i.index_id, au.type_desc;
"@
}

# Background workers (thread jobs share this process, so a synchronized hashtable is the stop signal).
$writerScript = {
    param([string]$ConnString, $State, [string]$Sql, [int]$PauseMs)
    $samples = New-Object System.Collections.Generic.List[object]
    $conn = New-Object System.Data.SqlClient.SqlConnection $ConnString
    $conn.Open()
    while (-not $State.Stop) {
        $cmd = $conn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 0
        $start = [DateTime]::UtcNow
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $err = $null
        try { [void]$cmd.ExecuteNonQuery() } catch { $err = $_.Exception.Message; if ($conn.State -ne 'Open') { $conn = New-Object System.Data.SqlClient.SqlConnection $ConnString; $conn.Open() } }
        $sw.Stop()
        $samples.Add([pscustomobject]@{ StartUtc = $start; Ms = $sw.Elapsed.TotalMilliseconds; Error = $err })
        if ($PauseMs -gt 0) { Start-Sleep -Milliseconds $PauseMs }
    }
    $conn.Close()
    return $samples
}

$monitorScript = {
    param([string]$ConnString, $State)
    $waits = @{}
    $conn = New-Object System.Data.SqlClient.SqlConnection $ConnString
    $conn.Open()
    $cmd = $conn.CreateCommand()
    $cmd.CommandText = @"
SELECT r.session_id, r.blocking_session_id, r.wait_type, r.wait_time, r.wait_resource, LEFT(REPLACE(REPLACE(t.text, CHAR(13), ' '), CHAR(10), ' '), 60) AS txt
FROM sys.dm_exec_requests r OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
WHERE r.database_id = DB_ID() AND r.session_id <> @@SPID AND r.wait_type LIKE N'LCK%';
"@
    $escalations = 0
    while (-not $State.Stop) {
        $reader = $cmd.ExecuteReader()
        while ($reader.Read()) {
            $key = "{0}|{1}|{2}" -f $reader.GetValue(2), $reader.GetValue(4), $reader.GetValue(5)
            $w = [int]$reader.GetValue(3)
            if (-not $waits.ContainsKey($key) -or $waits[$key] -lt $w) { $waits[$key] = $w }
        }
        $reader.Close()
        Start-Sleep -Milliseconds 50
    }
    $conn.Close()
    return $waits
}

function Start-Worker([scriptblock]$Script, [object[]]$Arguments) {
    return Start-ThreadJob -ScriptBlock $Script -ArgumentList $Arguments
}

function Format-Latency($Samples, [datetime]$From = [datetime]::MinValue, [datetime]$To = [datetime]::MaxValue) {
    $sel = @($Samples | Where-Object { $_.StartUtc -ge $From -and $_.StartUtc -lt $To })
    if ($sel.Count -eq 0) { return "n=0" }
    $ms = @($sel | ForEach-Object { $_.Ms })
    $errs = @($sel | Where-Object { $_.Error }).Count
    return ("n={0}, p50={1:N0} ms, p95={2:N0} ms, max={3:N0} ms, errors={4}" -f $sel.Count, (Get-Median $ms), (Get-Percentile $ms 0.95), ($ms | Measure-Object -Maximum).Maximum, $errs)
}

# ------------------------------------------------------------------------------------------------
# Fixture
# ------------------------------------------------------------------------------------------------
# A fresh run creates its database and drops it at the end unless -KeepDatabase, and M7 deletes from it. So it
# never replaces a database: it refuses to start if one by that name exists. It drops only the database it created,
# identified by the database_id and create_date it recorded then, so a mistyped -DatabaseName or -ServerInstance, or
# a database restored under that name during the run, cannot cost a real database. It also marks what it creates,
# and -SkipFixture, which never drops, uses only a database with the mark.
$fixtureMarker = 'm27_bench_fixture'
$notAFixture = "[$DatabaseName] on $ServerInstance is not a benchmark fixture; refusing to drop or use it. The harness only drops or uses a database it created itself, which carries the database extended property $fixtureMarker. A fixture kept from a run before that mark existed can be marked by hand: EXEC [$DatabaseName].sys.sp_addextendedproperty @name = N'$fixtureMarker', @value = N'1';"
function Get-FixtureState {
    # 'absent': no database by that name; 'fixture': it carries the mark; 'foreign': it does not.
    $m = Open-Conn $csMaster
    try {
        if ([int](Invoke-Scalar $m "SELECT CASE WHEN DB_ID(@db) IS NULL THEN 0 ELSE 1 END;" @{ db = $DatabaseName }) -eq 0) { return 'absent' }
        $marked = Invoke-Scalar $m "SELECT COUNT(*) FROM [$DatabaseName].sys.extended_properties WHERE class = 0 AND name = @mark;" @{ mark = $fixtureMarker }
        if ([int]$marked -eq 1) { return 'fixture' }
        return 'foreign'
    }
    finally { $m.Close() }
}
$fixtureState = Get-FixtureState
if ($SkipFixture) {
    if ($fixtureState -eq 'absent') { throw "[$DatabaseName] does not exist on $ServerInstance, so -SkipFixture has nothing to reuse. Run without -SkipFixture to build it." }
    if ($fixtureState -eq 'foreign') { throw $notAFixture }
}
elseif ($fixtureState -ne 'absent') {
    throw "[$DatabaseName] already exists on $ServerInstance. A fresh run never replaces a database, even a fixture an earlier run left behind (-KeepDatabase, or a run that stopped part-way). Reuse a fixture with -SkipFixture, drop it by hand if you no longer need it, or choose another -DatabaseName. Nothing was changed."
}
# The database this run created, as sys.databases identified it then; only that database is dropped at the end.
$createdDb = $null

$machine = "{0} logical CPUs; {1}" -f [Environment]::ProcessorCount, (& $SqlcmdPath -S $ServerInstance -E -h -1 -W -Q "SET NOCOUNT ON; SELECT CONCAT(CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), N' ', CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')))" | Select-Object -First 1)
Set-Content -Path $OutputPath -Encoding utf8 -Value @"
# Conversation content benchmark (M27) - $Interactions interactions

- Run: $stamp UTC on $ServerInstance ($machine). Shared machine: elapsed times are indicative, reads and log bytes are the stable signal.
- Fixture: $Interactions interactions over $HistoryDays days, content for the newest $RetentionDays days, $Repeats warm runs per figure (cold run discarded).
- Migration script: $(Split-Path -Leaf $MigrationScript)

"@

if (-not $SkipFixture) {
    Log "Creating database $DatabaseName"
    $master = Open-Conn $csMaster
    $dataMb = [Math]::Max(1024, [int]($Interactions / 1000000.0 * 2600))
    Invoke-NonQuery $master "CREATE DATABASE [$DatabaseName];"
    $createdRow = (Invoke-Rows $master "SELECT database_id, create_date FROM sys.databases WHERE name = @db;" @{ db = $DatabaseName }).Rows[0]
    $createdDb = @{ Id = [int]$createdRow.database_id; CreateDate = [datetime]$createdRow.create_date }
    Log ("Created database {0} (database_id {1}, created {2:yyyy-MM-dd HH:mm:ss.fff})" -f $DatabaseName, $createdDb.Id, $createdDb.CreateDate)
    Invoke-NonQuery $master @"
ALTER DATABASE [$DatabaseName] MODIFY FILE (NAME = N'$DatabaseName', SIZE = ${dataMb}MB, FILEGROWTH = 1024MB);
ALTER DATABASE [$DatabaseName] MODIFY FILE (NAME = N'${DatabaseName}_log', SIZE = 2048MB, FILEGROWTH = 1024MB);
ALTER DATABASE [$DatabaseName] SET RECOVERY SIMPLE;
ALTER DATABASE [$DatabaseName] SET READ_COMMITTED_SNAPSHOT ON;
ALTER DATABASE [$DatabaseName] SET ALLOW_SNAPSHOT_ISOLATION ON;
"@
    Invoke-NonQuery $master "EXEC [$DatabaseName].sys.sp_addextendedproperty @name = @mark, @value = N'Synthetic fixture built by Invoke-ConversationContentBenchmark.ps1';" @{ mark = $fixtureMarker }
    if (-not $NoAdr) {
        # Azure SQL Database always runs with ADR. Express (LocalDB) cannot enable it: say so in the report.
        try { Invoke-NonQuery $master "ALTER DATABASE [$DatabaseName] SET ACCELERATED_DATABASE_RECOVERY = ON;" }
        catch { Log "ADR not available here: $($_.Exception.InnerException.Message)" }
    }
    $master.Close()

    $r = Invoke-SqlcmdFile $fixturePath
    if ($r.ExitCode -ne 0) { throw "Fixture script failed: $($r.Output)" }
    $conn = Open-Conn
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    Log "create_dbo_schema"; Invoke-NonQuery $conn "EXEC bench.create_dbo_schema;"
    Log "build_pools"; Invoke-NonQuery $conn "EXEC bench.build_pools;"
    Log "build_dbo_data"; Invoke-NonQuery $conn "EXEC bench.build_dbo_data @interactions = @n, @history_days = @d;" @{ n = $Interactions; d = $HistoryDays }
    Invoke-NonQuery $conn "CHECKPOINT;"
    Log ("dbo fixture built in {0:N0} s" -f $sw.Elapsed.TotalSeconds)
    $conn.Close()
}

$conn = Open-Conn
$counts = Invoke-Rows $conn @"
SELECT (SELECT COUNT_BIG(*) FROM dbo.copilot_interactions) AS interactions, (SELECT COUNT(*) FROM dbo.users) AS users,
       (SELECT COUNT(*) FROM dbo.copilot_interaction_sessions) AS sessions, (SELECT COUNT_BIG(*) FROM dbo.copilot_chats) AS chats,
       (SELECT MIN(created_utc) FROM dbo.copilot_interactions) AS oldest, (SELECT MAX(created_utc) FROM dbo.copilot_interactions) AS newest,
       (SELECT AVG(CAST(char_count AS float)) FROM bench.body_pool WHERE kind = 1) AS prompt_chars,
       (SELECT AVG(CAST(char_count AS float)) FROM bench.body_pool WHERE kind = 2) AS response_chars,
       (SELECT AVG(CAST(DATALENGTH(body) AS float)) FROM bench.body_pool WHERE kind = 1) AS prompt_bytes,
       (SELECT AVG(CAST(DATALENGTH(body) AS float)) FROM bench.body_pool WHERE kind = 2) AS response_bytes;
"@
$c0 = $counts.Rows[0]
$userCount = [int]$c0.users
Write-Report ("- Fixture: {0:N0} interactions, {1:N0} users, {2:N0} sessions, {3:N0} copilot_chats rows, {4:yyyy-MM-dd} to {5:yyyy-MM-dd}. Body pool: prompts avg {6:N0} chars / {7:N0} bytes compressed, responses avg {8:N0} chars / {9:N0} bytes compressed.`n" -f `
        [int64]$c0.interactions, $userCount, [int]$c0.sessions, [int64]$c0.chats, $c0.oldest, $c0.newest, $c0.prompt_chars, $c0.prompt_bytes, $c0.response_chars, $c0.response_bytes)
$raw.fixture = @{ interactions = [int64]$c0.interactions; users = $userCount; sessions = [int]$c0.sessions; chats = [int64]$c0.chats }
$dbState = (Invoke-Rows $conn "SELECT is_accelerated_database_recovery_on AS adr, compatibility_level AS compat, recovery_model_desc AS recovery, is_read_committed_snapshot_on AS rcsi FROM sys.databases WHERE database_id = DB_ID();").Rows[0]
Write-Report ("- Database: compatibility level {0}, {1} recovery, READ_COMMITTED_SNAPSHOT {2}, accelerated database recovery {3}{4}.`n" -f $dbState.compat, $dbState.recovery, $(if ($dbState.rcsi) { 'on' } else { 'off' }), $(if ($dbState.adr) { 'on' } else { 'off' }), $(if (-not $dbState.adr) { ' (Azure SQL Database always has it on; Express cannot enable it, so log and version-store figures here are without it)' } else { '' }))

$contentExists = [int](Invoke-Scalar $conn "SELECT CASE WHEN OBJECT_ID(N'conversation_content.interaction_bodies') IS NULL THEN 0 ELSE 1 END") -eq 1
# A reused database that already has later migrations (or some, if an upgrade stopped part-way) can't go back to before M27.
$laterMigrationsApplied = [int](Invoke-Scalar $conn "SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId > @m" @{ m = $contentMigration }) -gt 0
$nowUtc = [DateTime]::UtcNow

function Get-InteractionIdType {
    return [string](Invoke-Scalar $conn "SELECT TYPE_NAME(system_type_id) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.copilot_interactions') AND name = N'id'")
}

<# Brings the database from M27's schema to the current one: runs the real script of every later migration that
   touches conversation_content, in order, and only records the others, whose tables the fixture doesn't have. #>
function Update-ToCurrentSchema {
    $done = @((Invoke-Rows $conn "SELECT MigrationId FROM dbo.__MigrationHistory").Rows | ForEach-Object { [string]$_.MigrationId })
    $later = @(Get-ChildItem -Path $migrationsRoot -Filter '*.Designer.cs' | ForEach-Object { $_.Name -replace '\.Designer\.cs$', '' } |
        Where-Object { $_ -match '^\d{15}_' -and $_ -gt $contentMigration -and $_ -notin $done } | Sort-Object)
    if ($later.Count -gt 0) {
        # The helpers use the content table types, which the widening replaces; they are created again afterwards.
        Invoke-NonQuery $conn "DROP PROCEDURE IF EXISTS bench.simulate_capture, bench.expire_content_unordered, bench.capture_interaction_bodies_keys_first, bench.capture_interaction_bodies_shipped_copy;"
    }
    $ran = @()
    foreach ($id in $later) {
        $script = Join-Path $migrationsRoot "$id.manual.sql"
        if ((Test-Path $script) -and (Select-String -Path $script -SimpleMatch 'conversation_content.' -Quiet)) {
            Log "  applying $id"
            $r = Invoke-SqlcmdFile $script
            if ($r.ExitCode -ne 0) { throw "$id failed: $($r.Output)" }
            if ([int](Invoke-Scalar $conn "SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = @m" @{ m = $id }) -ne 1) { throw "$id did not record itself: $($r.Output)" }
            $ran += [pscustomobject]@{ Migration = $id; Seconds = [Math]::Round($r.ElapsedMs / 1000, 1) }
        }
        else {
            Invoke-NonQuery $conn "INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion) VALUES (@m, N'Common.Entities.Migrations.Configuration', 0x00, N'6.4.4');" @{ m = $id }
        }
    }
    $idType = Get-InteractionIdType
    if ($idType -ne 'bigint') { throw "dbo.copilot_interactions.id is $idType after the upgrade; the measurements from here on need bigint." }
    return , $ran
}

# ------------------------------------------------------------------------------------------------
# M4 - the portal's aggregate queries over copilot_interactions (real SQL, copied from the sources named).
# ------------------------------------------------------------------------------------------------
$typicalUser = 7
$powerUser = 100
$noContentUser = 25
# A smoke run has too few users for the fixture's power-user group (user_id % 100 = 0): use the busiest user instead.
if ([int](Invoke-Scalar $conn "SELECT COUNT(*) FROM dbo.users WHERE id = 100") -eq 0) {
    $powerUser = [int](Invoke-Scalar $conn "SELECT TOP (1) user_id FROM dbo.copilot_interactions WHERE user_id % 50 <> 25 GROUP BY user_id ORDER BY COUNT(*) DESC")
}
$aggregates = @(
    [pscustomobject]@{ Key = 'Sentiment'; Source = 'ReportsAPIController.BuildCopilotSentimentQuery'; User = $false; Sql = @"
SELECT DATEADD(DAY, -(DATEDIFF(DAY, 0, i.created_utc) % 7), CAST(i.created_utc AS date)) AS WeekStart, AVG(i.sentiment_score) AS Value
FROM dbo.copilot_interactions AS i
WHERE i.created_utc >= @from AND i.sentiment_score IS NOT NULL/*scope: AND i.user_id IN {scopeUsers}*/
GROUP BY DATEADD(DAY, -(DATEDIFF(DAY, 0, i.created_utc) % 7), CAST(i.created_utc AS date)) ORDER BY WeekStart
OPTION (RECOMPILE);
"@ },
    [pscustomobject]@{ Key = 'Languages'; Source = 'ReportsAPIController.BuildCopilotLanguagesQuery'; User = $false; Sql = @"
SELECT TOP 8 l.[name] AS Label, CAST(COUNT_BIG(*) AS float) AS Value, COUNT(DISTINCT i.user_id) AS People
FROM dbo.copilot_interactions AS i
INNER JOIN dbo.languages AS l ON l.id = i.language_id
WHERE i.created_utc >= @from AND i.language_id IS NOT NULL/*scope: AND i.user_id IN {scopeUsers}*/
GROUP BY l.[name] ORDER BY Value DESC
OPTION (RECOMPILE);
"@ },
    [pscustomobject]@{ Key = 'PersonPromptTotals'; Source = 'CopilotSpendFacts.PersonPromptTotalsSql'; User = $true; Sql = @"
SELECT COUNT_BIG(*) AS Prompts, COUNT(DISTINCT i.session_id) AS Conversations,
       COUNT(DISTINCT CAST(i.created_utc AS date)) AS Days, AVG(CAST(i.body_word_count AS float)) AS AverageWords,
       SUM(CASE WHEN i.attachment_count > 0 THEN 1 ELSE 0 END) AS WithAttachments,
       SUM(CASE WHEN i.link_count > 0 THEN 1 ELSE 0 END) AS WithLinks,
       SUM(CASE WHEN i.mention_count > 0 THEN 1 ELSE 0 END) AS WithMentions,
       SUM(CASE WHEN i.context_count > 0 THEN 1 ELSE 0 END) AS WithContext,
       MIN(i.created_utc) AS FirstUtc, MAX(i.created_utc) AS LastUtc
FROM dbo.copilot_interactions AS i
JOIN dbo.copilot_interaction_types AS t ON t.id = i.interaction_type_id
WHERE i.user_id = @userId AND i.created_utc >= @from AND i.created_utc < @toExclusive
  AND t.name = N'userPrompt'
OPTION (RECOMPILE);
"@ },
    [pscustomobject]@{ Key = 'PersonPrompts'; Source = 'CopilotInvestmentFacts.PersonPromptsSql'; User = $true; Sql = @"
SELECT ISNULL(ac.name, N'') AS AppClass, ISNULL(t.name, N'') AS InteractionType,
       COUNT_BIG(*) AS Interactions, COUNT(DISTINCT CAST(i.created_utc AS date)) AS Days
FROM dbo.copilot_interactions AS i
LEFT JOIN dbo.copilot_interaction_types AS t ON t.id = i.interaction_type_id
LEFT JOIN dbo.copilot_interaction_app_classes AS ac ON ac.id = i.app_class_id
WHERE i.user_id = @userId AND i.created_utc >= @from AND i.created_utc < @toExclusive
GROUP BY ac.name, t.name
OPTION (RECOMPILE);
"@ },
    [pscustomobject]@{ Key = 'LicenceActivityEventWeeks'; Source = 'LicenceActivitySql.CopilotInteractionUsers'; User = $false; Sql = @"
CREATE TABLE #ActivityScope (user_id int NOT NULL PRIMARY KEY);
INSERT #ActivityScope (user_id) SELECT id FROM dbo.users;
CREATE TABLE #Scores (workload int, user_id int, active_samples int, observed_samples int, frequency_known bit, average_actions float, last_activity_utc datetime);
DECLARE @endExclusive datetime = @toExclusive;
;WITH EventWeeks AS
(
    SELECT interactions.user_id,
           DATEADD(DAY,
               -(((DATEDIFF(DAY, CONVERT(date, '19000101', 112), CAST(interactions.created_utc AS date)) % 7) + 7) % 7),
               CAST(interactions.created_utc AS date)) AS week_start,
           COUNT_BIG(*) AS actions,
           MAX(interactions.created_utc) AS last_activity_utc
    FROM dbo.copilot_interactions AS interactions
    JOIN #ActivityScope AS eligible ON eligible.user_id = interactions.user_id
    WHERE interactions.created_utc >= @from
      AND interactions.created_utc < @endExclusive
    GROUP BY interactions.user_id,
             DATEADD(DAY,
                -(((DATEDIFF(DAY, CONVERT(date, '19000101', 112), CAST(interactions.created_utc AS date)) % 7) + 7) % 7),
                CAST(interactions.created_utc AS date))
)
INSERT #Scores
    (workload, user_id, active_samples, observed_samples, frequency_known, average_actions, last_activity_utc)
SELECT 5, user_id, COUNT(*), 0, 0, AVG(CAST(actions AS float)), MAX(last_activity_utc)
FROM EventWeeks
GROUP BY user_id
OPTION (RECOMPILE);
DROP TABLE #Scores; DROP TABLE #ActivityScope;
"@ }
)

function Measure-Aggregates([string]$Label) {
    $results = @()
    foreach ($window in @(7, 28)) {
        $from = $nowUtc.Date.AddDays(-$window)
        foreach ($q in $aggregates) {
            $users = if ($q.User) { @($typicalUser, $powerUser) } else { @($null) }
            foreach ($u in $users) {
                $p = @{ from = $from; toExclusive = $nowUtc.Date.AddDays(1) }
                if ($q.User) { $p.userId = $u }
                $s = Measure-Repeated $conn $q.Sql $p -PlanMarker 'copilot_interactions'
                $results += [pscustomobject]@{ Phase = $Label; Query = $q.Key + $(if ($u) { " (user $u)" } else { "" }); Window = $window; Reads = $s.Reads; Physical = $s.PhysicalReads; Ms = $s.ElapsedMs; Cpu = $s.CpuMs; Tables = (Format-Tables $s.PerTable); Plan = $s.Plan }
            }
        }
    }
    return $results
}

# F7: the purge paths whose parent deletes gain two cascading foreign keys. Exact statements from
# "src/Clean Data By User StoredProc.sql" (copilot block; @UserId is a procedure parameter) and
# "src/Clean Old Data Data.sql" (copilot block; @archiveDateMax is a local variable, default one month).
# Each run is inside a transaction that is rolled back, so the same rows are measured in every state.
$cleanByUserSql = @"
CREATE TABLE #ReleasedKeywords (Id INT PRIMARY KEY);
INSERT INTO #ReleasedKeywords (Id)
SELECT DISTINCT k.keyword_id
FROM dbo.copilot_interaction_keywords k INNER JOIN dbo.copilot_interactions i ON i.id = k.interaction_id
WHERE i.user_id = @UserId AND k.keyword_id IS NOT NULL;
DELETE k
FROM dbo.copilot_interaction_keywords k INNER JOIN dbo.copilot_interactions i ON i.id = k.interaction_id
WHERE i.user_id = @UserId;
DELETE p
FROM dbo.copilot_prompt_classifications p INNER JOIN dbo.copilot_interactions i ON i.id = p.interaction_id
WHERE i.user_id = @UserId;
DELETE FROM dbo.copilot_interactions WHERE user_id = @UserId;
DELETE FROM dbo.copilot_interaction_sessions WHERE user_id = @UserId;
DELETE FROM dbo.copilot_interaction_user_watermarks WHERE user_id = @UserId;
DROP TABLE #ReleasedKeywords;
"@
$cleanOldSql = @"
declare @archiveDateMax datetime
set @archiveDateMax = @cut
delete k from copilot_interaction_keywords k
    inner join copilot_interactions i on i.id = k.interaction_id
    where i.created_utc < @archiveDateMax
delete c from dbo.copilot_prompt_classifications c
    inner join dbo.copilot_interactions i on i.id = c.interaction_id
    where i.created_utc < @archiveDateMax
delete from copilot_interactions where created_utc < @archiveDateMax
delete s from copilot_interaction_sessions s
    where not exists (select 1 from copilot_interactions i where i.session_id = s.id)
"@
# The same interaction delete restricted to one day that still holds content (what Clean Old Data does when the
# content retention is longer than its own archive period).
$cleanOldContentDaySql = @"
declare @archiveDateMax datetime
set @archiveDateMax = @cut
delete k from copilot_interaction_keywords k
    inner join copilot_interactions i on i.id = k.interaction_id
    where i.created_utc < @archiveDateMax and i.created_utc >= @fromDay
delete from copilot_interactions where created_utc < @archiveDateMax and created_utc >= @fromDay
"@

function Measure-InRollback([string]$Sql, [hashtable]$Params, [int]$Runs = 3) {
    $samples = @(); $logs = @(); $plan = $null
    for ($r = 0; $r -le $Runs + 1; $r++) {
        $withPlan = $r -eq $Runs + 1
        Invoke-NonQuery $conn "BEGIN TRANSACTION;"
        try {
            $s = Measure-Command2 $conn $Sql $Params -Plan:$withPlan -PlanMarker 'copilot_interactions'
            $lb = [int64](Invoke-Scalar $conn "SELECT ISNULL(SUM(dt.database_transaction_log_bytes_used), 0) FROM sys.dm_tran_database_transactions dt JOIN sys.dm_tran_session_transactions st ON st.transaction_id = dt.transaction_id WHERE st.session_id = @@SPID AND dt.database_id = DB_ID();")
        }
        finally { Invoke-NonQuery $conn "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;" }
        if ($withPlan) { $plan = $s.Plan }
        elseif ($r -gt 0) { $samples += $s; $logs += $lb }
    }
    $summary = Get-Summary $samples
    $summary | Add-Member -NotePropertyName Plan -NotePropertyValue $plan
    $summary | Add-Member -NotePropertyName LogBytes -NotePropertyValue ([int64](Get-Median $logs))
    return $summary
}

function Measure-PurgePaths([string]$Label) {
    $results = @()
    $oldestDay = ([datetime](Invoke-Scalar $conn "SELECT MIN(created_utc) FROM dbo.copilot_interactions")).Date
    $heavyRows = [int](Invoke-Scalar $conn "SELECT COUNT(*) FROM dbo.copilot_interactions WHERE user_id = @u" @{ u = $powerUser })
    $cases = @(
        @{ Name = "Clean Data By User, heavy user ($heavyRows interactions)"; Sql = $cleanByUserSql; Params = @{ UserId = $powerUser } },
        @{ Name = "Clean Old Data, oldest day (no content)"; Sql = $cleanOldSql; Params = @{ cut = $oldestDay.AddDays(1) } }
    )
    if ([int](Invoke-Scalar $conn "SELECT CASE WHEN OBJECT_ID(N'conversation_content.interaction_bodies') IS NOT NULL THEN 1 ELSE 0 END") -eq 1 -and
        [int64](Invoke-Scalar $conn "SELECT COUNT_BIG(*) FROM conversation_content.interaction_bodies") -gt 0) {
        $contentDay = ([datetime](Invoke-Scalar $conn "SELECT MIN(created_utc) FROM conversation_content.interaction_bodies")).Date.AddDays(2)
        $cases += @{ Name = "Clean Old Data's interaction delete, one day WITH content"; Sql = $cleanOldContentDaySql; Params = @{ cut = $contentDay.AddDays(1); fromDay = $contentDay } }
    }
    else {
        $contentDay = $nowUtc.Date.AddDays(-($RetentionDays - 2))
        $cases += @{ Name = "Clean Old Data's interaction delete, one day WITH content"; Sql = $cleanOldContentDaySql; Params = @{ cut = $contentDay.AddDays(1); fromDay = $contentDay } }
    }
    foreach ($case in $cases) {
        $s = Measure-InRollback $case.Sql $case.Params 3
        $deleted = [int](Invoke-Scalar $conn $(if ($case.Name -like 'Clean Data By User*') { "SELECT COUNT(*) FROM dbo.copilot_interactions WHERE user_id = @UserId" } elseif ($case.Params.ContainsKey('fromDay')) { "SELECT COUNT(*) FROM dbo.copilot_interactions WHERE created_utc < @cut AND created_utc >= @fromDay" } else { "SELECT COUNT(*) FROM dbo.copilot_interactions WHERE created_utc < @cut" }) $case.Params)
        $results += [pscustomobject]@{ State = $Label; Query = $case.Name; Interactions = $deleted; Reads = $s.Reads; Ms = $s.ElapsedMs; Cpu = $s.CpuMs; LogBytes = $s.LogBytes; LogPerRow = [Math]::Round($s.LogBytes / [Math]::Max(1, $deleted), 0); Tables = (Format-Tables $s.PerTable); Plan = $s.Plan }
        Log ("  {0}: {1} rows, reads {2:N0}, {3:N0} ms, log {4:N0}" -f $case.Name, $deleted, $s.Reads, $s.ElapsedMs, $s.LogBytes)
    }
    return $results
}

$stateResults = @()
function Measure-State([string]$Label) {
    if ('M4' -in $Measurements -or 'F7' -in $Measurements) {
        Log "F7/M4 state: $Label"
        $agg = Measure-Aggregates $Label
        $purge = Measure-PurgePaths $Label
        $script:stateResults += [pscustomobject]@{ State = $Label; Aggregates = $agg; Purge = $purge }
        $raw.states = $script:stateResults; Save-Raw
    }
}

if (-not $contentExists) { Measure-State '(a) pre-migration' }

# ------------------------------------------------------------------------------------------------
# M0 - apply the migration while a writer inserts (and, in a second pass, while a long reader runs).
# ------------------------------------------------------------------------------------------------
$writerSql = @"
SET NOCOUNT ON; SET XACT_ABORT ON;
DECLARE @s int, @u int;
SELECT TOP (1) @s = id, @u = user_id FROM dbo.copilot_interaction_sessions ORDER BY id DESC;
BEGIN TRANSACTION;
DECLARE @k int = 0;
WHILE @k < 20
BEGIN
    INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, app_class_id,
        conversation_type_id, locale_id, device_id, created_utc, body_char_count, body_word_count, attachment_count, link_count,
        mention_count, context_count, response_latency_ms, sentiment_score, language_id)
    VALUES (CONVERT(nvarchar(200), NEWID()), @s, @u, CONVERT(nvarchar(200), NEWID()), 1 + @k % 2, 1, 2, 1, 1, GETUTCDATE(), 400, 70, 0, 0, 0, 0, NULL, 0.5, 1);
    SET @k += 1;
END;
COMMIT;
"@
$readerSql = @"
SET NOCOUNT ON;
DECLARE @u int = 1 + ABS(CHECKSUM(NEWID())) % (SELECT MAX(id) FROM dbo.users);
SELECT COUNT_BIG(*), MAX(i.created_utc) FROM dbo.copilot_interactions AS i
JOIN dbo.copilot_interaction_types AS t ON t.id = i.interaction_type_id
WHERE i.user_id = @u AND i.created_utc >= DATEADD(DAY, -28, GETUTCDATE()) AND t.name = N'userPrompt' OPTION (RECOMPILE);
"@

function Invoke-M0Pass([string]$Label, [int]$LongReaderSeconds) {
    if ([int](Invoke-Scalar $conn "SELECT CASE WHEN SCHEMA_ID(N'conversation_content') IS NULL THEN 0 ELSE 1 END") -eq 1) {
        Invoke-NonQuery $conn "EXEC bench.drop_content;"
    }
    $state = [hashtable]::Synchronized(@{ Stop = $false })
    $monitor = Start-Worker $monitorScript @($cs, $state)
    $writer = Start-Worker $writerScript @($cs, $state, $writerSql, 20)
    $reader = Start-Worker $writerScript @($cs, $state, $readerSql, 20)
    Start-Sleep -Seconds 3
    $longJob = $null
    if ($LongReaderSeconds -gt 0) {
        # A client that streams a whole table slowly, as a Power BI import refresh or an export does. It holds
        # a schema-stability lock on copilot_interactions until it finishes.
        $longJob = Start-ThreadJob -ArgumentList $cs, $LongReaderSeconds -ScriptBlock {
            param($ConnString, $Seconds)
            $c = New-Object System.Data.SqlClient.SqlConnection $ConnString; $c.Open()
            $cmd = $c.CreateCommand(); $cmd.CommandTimeout = 0
            $cmd.CommandText = "SELECT * FROM dbo.copilot_interactions;"
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $r = $cmd.ExecuteReader(); $n = 0
            while ($sw.Elapsed.TotalSeconds -lt $Seconds -and $r.Read()) { $n++; if ($n % 2000 -eq 0) { Start-Sleep -Milliseconds 20 } }
            $cmd.Cancel(); $r.Close(); $c.Close()
            return $n
        }
        Start-Sleep -Seconds 1
    }
    $t0 = [DateTime]::UtcNow
    $apply = Invoke-SqlcmdFile $MigrationScript
    $t1 = [DateTime]::UtcNow
    Start-Sleep -Seconds 3
    $state.Stop = $true
    $writerSamples = Receive-Job $writer -Wait -AutoRemoveJob
    $readerSamples = Receive-Job $reader -Wait -AutoRemoveJob
    $waits = Receive-Job $monitor -Wait -AutoRemoveJob
    if ($longJob) { [void](Receive-Job $longJob -Wait -AutoRemoveJob) }
    $stamped = [int](Invoke-Scalar $conn "SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'202612041500001_AddCopilotConversationContent'")
    $waitText = (($waits.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 6 | ForEach-Object { "$($_.Name) max $($_.Value) ms" }) -join '; ')
    return [pscustomobject]@{
        Pass = $Label; ApplyMs = [Math]::Round($apply.ElapsedMs); ExitCode = $apply.ExitCode; Stamped = $stamped
        WriterBefore = Format-Latency $writerSamples ([datetime]::MinValue) $t0
        WriterDuring = Format-Latency $writerSamples $t0.AddMilliseconds(-200) $t1
        ReaderDuring = Format-Latency $readerSamples $t0.AddMilliseconds(-200) $t1
        WriterAfter = Format-Latency $writerSamples $t1 ([datetime]::MaxValue)
        LockWaits = $waitText
        Output = ($apply.Output -split "`n" | Where-Object { $_ -match 'stamped|NOT|error|Msg' } | Select-Object -First 4) -join ' / '
    }
}

if ('M0' -in $Measurements) {
    Log "M0: lock modes taken by the content tables' foreign keys"
    if (-not $laterMigrationsApplied -and [int](Invoke-Scalar $conn "SELECT CASE WHEN SCHEMA_ID(N'conversation_content') IS NULL THEN 0 ELSE 1 END") -eq 1) { Invoke-NonQuery $conn "EXEC bench.drop_content;" }
    # A foreign key needs its parent's type: int before the ids are widened, bigint in a reused, upgraded database.
    $idType = Get-InteractionIdType
    $tran = $conn.BeginTransaction()
    Invoke-NonQuery $conn "CREATE TABLE bench.fk_probe (interaction_id $idType NOT NULL PRIMARY KEY, CONSTRAINT FK_bench_fk_probe FOREIGN KEY (interaction_id) REFERENCES dbo.copilot_interactions (id) ON DELETE CASCADE);" @{} $tran
    $locks = Invoke-Rows $conn "SELECT OBJECT_SCHEMA_NAME(o.id) + '.' + OBJECT_NAME(o.id) AS obj, o.request_mode, o.request_status FROM (SELECT CASE WHEN resource_type = N'OBJECT' THEN CONVERT(int, resource_associated_entity_id) END AS id, request_mode, request_status FROM sys.dm_tran_locks WHERE request_session_id = @@SPID AND resource_database_id = DB_ID()) AS o WHERE o.id IS NOT NULL AND OBJECT_NAME(o.id) IN (N'copilot_interactions', N'fk_probe');" @{} $tran
    $tran.Rollback()
    $lockText = (($locks.Rows | ForEach-Object { "$($_.obj): $($_.request_mode)" }) -join '; ')

    $passes = @()
    $preContent = -not $contentExists
    if ($preContent) {
        foreach ($i in 1..3) { Log "M0 pass $i (writer only)"; $passes += Invoke-M0Pass "writer + short readers #$i" 0 }
        Log "M0 pass (long reader 8 s)"; $passes += Invoke-M0Pass "writer + short readers + 8 s streaming reader" 8
    }
    $raw.m0 = @{ locks = $lockText; passes = $passes }; Save-Raw
    Write-Report "## M0 - applying the migration under load`n"
    Write-Report "Locks the content tables' foreign key takes on the parent while it is created (inside a probe transaction): **$lockText**.`n"
    if ($passes.Count -gt 0) {
        Write-Report "| Pass | Apply (sqlcmd, ms) | Stamped | Writer before | Writer during | Short readers during | Writer after | Longest lock waits seen (type, resource, statement) |"
        Write-Report "|---|---|---|---|---|---|---|---|"
        foreach ($p in $passes) { Write-Report "| $($p.Pass) | $($p.ApplyMs) | $($p.Stamped) | $($p.WriterBefore) | $($p.WriterDuring) | $($p.ReaderDuring) | $($p.WriterAfter) | $($p.LockWaits) |" }
        Write-Report ""
    }
    else { Write-Report "_Skipped the timed passes: content already exists in this database (run without -SkipFixture)._`n" }
}

# ------------------------------------------------------------------------------------------------
# F11 - upgrade lock behaviour: a REPEATABLE READ reader holding locks on copilot_interactions while the
# migration runs, once shorter and once longer than the foreign key batch's 30 s limit; then a clean re-run.
# ------------------------------------------------------------------------------------------------
function Get-ContentObjects {
    $t = Invoke-Rows $conn @"
SELECT (SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID(N'conversation_content')) AS tables,
       (SELECT COUNT(*) FROM sys.foreign_keys WHERE referenced_object_id = OBJECT_ID(N'dbo.copilot_interactions') AND OBJECT_SCHEMA_NAME(parent_object_id) = N'conversation_content') AS fks,
       (SELECT COUNT(*) FROM sys.foreign_keys WHERE referenced_object_id = OBJECT_ID(N'dbo.copilot_interaction_user_watermarks') AND OBJECT_SCHEMA_NAME(parent_object_id) = N'conversation_content') AS watermark_fks,
       (SELECT COUNT(*) FROM sys.types WHERE schema_id = SCHEMA_ID(N'conversation_content')) AS types,
       (SELECT COUNT(*) FROM sys.procedures WHERE schema_id = SCHEMA_ID(N'conversation_content')) AS procs,
       (SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'202612041500001_AddCopilotConversationContent') AS stamped;
"@
    $r = $t.Rows[0]
    return "schema $(if ([int](Invoke-Scalar $conn "SELECT CASE WHEN SCHEMA_ID(N'conversation_content') IS NULL THEN 0 ELSE 1 END") -eq 1) { 'yes' } else { 'no' }), $($r.tables) tables, $($r.fks) FKs to copilot_interactions, $($r.watermark_fks) to copilot_interaction_user_watermarks, $($r.types) table types, $($r.procs) procedures, stamped $($r.stamped)"
}

function Get-F11LockWaits {
    $waiting = Invoke-Rows $conn @"
SELECT r.session_id, r.wait_type, r.wait_time, r.blocking_session_id, LEFT(LTRIM(t.text), 30) AS txt
FROM sys.dm_exec_requests r OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
WHERE r.database_id = DB_ID() AND r.session_id <> @@SPID AND r.wait_type LIKE N'LCK%' ORDER BY r.wait_time DESC;
"@
    $list = @($waiting.Rows | ForEach-Object { "session $($_.session_id) $($_.wait_type) $($_.wait_time) ms behind $($_.blocking_session_id) [$(($_.txt -replace '\s+', ' ').Trim())]" })
    if ($list.Count -eq 0) { return 'none' }
    return ($list -join '; ')
}

function Start-F11Readers([int]$Count, [int]$Offset) {
    $jobs = @()
    foreach ($k in 1..$Count) {
        $jobs += Start-ThreadJob -ArgumentList $cs, ($k + $Offset) -ScriptBlock {
            param($ConnString, $K)
            $c = New-Object System.Data.SqlClient.SqlConnection $ConnString; $c.Open()
            $cmd = $c.CreateCommand(); $cmd.CommandTimeout = 0
            $cmd.CommandText = "SELECT COUNT_BIG(*) FROM dbo.copilot_interactions WHERE user_id = $(7 + $K) AND created_utc >= DATEADD(DAY, -7, GETUTCDATE());"
            $start = [DateTime]::UtcNow
            $sw = [System.Diagnostics.Stopwatch]::StartNew(); $err = $null
            try { [void]$cmd.ExecuteScalar() } catch { $err = $_.Exception.Message }
            $sw.Stop(); $c.Close()
            return [pscustomobject]@{ StartUtc = $start; Ms = $sw.Elapsed.TotalMilliseconds; Error = $err }
        }
    }
    return $jobs
}

function Invoke-F11Pass([string]$Label, [int]$HoldSeconds, [int]$SecondWaveAt = 0) {
    if ([int](Invoke-Scalar $conn "SELECT CASE WHEN SCHEMA_ID(N'conversation_content') IS NULL THEN 0 ELSE 1 END") -eq 1) { Invoke-NonQuery $conn "EXEC bench.drop_content;" }
    $events = New-Object System.Collections.Generic.List[string]
    $t0 = [DateTime]::UtcNow
    function Mark([string]$what) { $events.Add(("+{0,6:N1} s  {1}" -f ([DateTime]::UtcNow - $t0).TotalSeconds, $what)) }
    function Wait-Until([double]$Seconds) { $left = $Seconds - ([DateTime]::UtcNow - $t0).TotalSeconds; if ($left -gt 0) { Start-Sleep -Milliseconds ([int]($left * 1000)) } }
    # The long reader: REPEATABLE READ keeps its shared locks (and the table's intent-shared lock) until it commits.
    $holder = Open-Conn
    Invoke-NonQuery $holder "SET TRANSACTION ISOLATION LEVEL REPEATABLE READ; BEGIN TRANSACTION; SELECT COUNT(*) FROM dbo.copilot_interactions WITH (INDEX(1)) WHERE id <= 1000;"
    Mark "reader transaction (REPEATABLE READ) holds S row locks + IS on dbo.copilot_interactions for $HoldSeconds s"
    $mig = Start-ThreadJob -ArgumentList $SqlcmdPath, $ServerInstance, $DatabaseName, $MigrationScript -ScriptBlock {
        param($Sqlcmd, $Server, $Db, $Script)
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        # No -b: sqlcmd carries on past a failed batch, as it (and SSMS) does for an admin running the manual script.
        $out = & $Sqlcmd -S $Server -d $Db -E -I -C -i $Script 2>&1
        $code = $LASTEXITCODE
        $sw.Stop()
        return [pscustomobject]@{ Ms = $sw.Elapsed.TotalMilliseconds; Code = $code; Out = ($out | Out-String); EndUtc = [DateTime]::UtcNow }
    }
    Mark "migration started (sqlcmd without -b; its foreign key batch gives up after 30 s)"
    Wait-Until 3
    $readers = @(Start-F11Readers 3 0)
    Mark "3 new short readers started (READ COMMITTED SNAPSHOT)"
    Wait-Until 6
    Mark "lock waits: $(Get-F11LockWaits)"
    if ($SecondWaveAt -gt 0) {
        Wait-Until ($SecondWaveAt - 3)
        Mark "lock waits: $(Get-F11LockWaits)"
        Wait-Until $SecondWaveAt
        $readers += @(Start-F11Readers 3 3)
        Mark "3 more short readers started"
        Wait-Until ($SecondWaveAt + 3)
        Mark "lock waits: $(Get-F11LockWaits)"
    }
    Wait-Until $HoldSeconds
    $migState = (Get-Job -Id $mig.Id).State
    Mark "reader commits (migration job: $migState)"
    Invoke-NonQuery $holder "COMMIT;"; $holder.Close()
    $migResult = Receive-Job $mig -Wait -AutoRemoveJob
    $readerResults = @($readers | ForEach-Object { Receive-Job $_ -Wait -AutoRemoveJob })
    $msgs = (($migResult.Out -split "`n") | Where-Object { $_ -match 'Msg \d+|AddCopilotConversationContent:' } | Select-Object -First 6 | ForEach-Object { $_.Trim().Substring(0, [Math]::Min(170, $_.Trim().Length)) }) -join ' / '
    $events.Add(("+{0,6:N1} s  migration finished: exit {1}, {2:N1} s; messages: {3}" -f ($migResult.EndUtc - $t0).TotalSeconds, $migResult.Code, ($migResult.Ms / 1000), $msgs))
    foreach ($rr in $readerResults) { $events.Add(("        reader started at +{0:N1} s waited {1:N1} s{2}" -f ($rr.StartUtc - $t0).TotalSeconds, ($rr.Ms / 1000), $(if ($rr.Error) { " ERROR: $($rr.Error)" } else { "" }))) }
    $after = Get-ContentObjects
    $events.Add("        objects afterwards: $after")
    return [pscustomobject]@{ Pass = $Label; Events = $events; MigrationMs = $migResult.Ms; ExitCode = $migResult.Code; Objects = $after; ReaderMs = @($readerResults | ForEach-Object { $_.Ms }) }
}

if ('F11' -in $Measurements -and -not $contentExists) {
    Log "F11: upgrade lock behaviour"
    $f11 = @()
    $f11 += Invoke-F11Pass "reader holds 15 s (shorter than the 30 s limit)" 15
    $f11 += Invoke-F11Pass "reader holds 50 s (longer than the 30 s limit)" 50 38
    # Re-run on the partial install left by the timeout.
    $rerunState = [hashtable]::Synchronized(@{ Stop = $false })
    $rerunMonitor = Start-Worker $monitorScript @($cs, $rerunState)
    $rerun = Invoke-SqlcmdFile $MigrationScript
    $rerunState.Stop = $true
    $rerunWaits = Receive-Job $rerunMonitor -Wait -AutoRemoveJob
    $rerunWaitText = $(if ($rerunWaits.Count) { (($rerunWaits.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 4 | ForEach-Object { "$($_.Name) max $($_.Value) ms" }) -join '; ') } else { 'none' })
    $rerunObjects = Get-ContentObjects
    $raw.f11 = @{ passes = $f11; rerun = @{ exit = $rerun.ExitCode; ms = $rerun.ElapsedMs; objects = $rerunObjects; waits = $rerunWaitText } }; Save-Raw
    Write-Report "## F11 - upgrade lock behaviour (REPEATABLE READ reader open on dbo.copilot_interactions)`n"
    foreach ($p in $f11) {
        Write-Report "**$($p.Pass)**`n"
        Write-Report '```'
        foreach ($e in $p.Events) { Write-Report $e }
        Write-Report '```'
        Write-Report ""
    }
    Write-Report ("Re-run of the migration after the timeout, with no reader: exit {0}, {1:N1} s; objects: {2}; lock waits during the re-run: {3}.`n" -f $rerun.ExitCode, ($rerun.ElapsedMs / 1000), $rerunObjects, $rerunWaitText)
}

# Make sure the migration is applied (when M0 did not run) and content exists.
if ([int](Invoke-Scalar $conn "SELECT CASE WHEN SCHEMA_ID(N'conversation_content') IS NULL THEN 0 ELSE 1 END") -eq 0 -or
    [int](Invoke-Scalar $conn "SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE MigrationId = N'202612041500001_AddCopilotConversationContent'") -eq 0) {
    Log "Applying the migration"
    $apply = Invoke-SqlcmdFile $MigrationScript
    if ($apply.ExitCode -ne 0) { throw "Migration failed: $($apply.Output)" }
}
if ([int64](Invoke-Scalar $conn "SELECT COUNT_BIG(*) FROM conversation_content.interaction_bodies") -eq 0) {
    Measure-State '(b) migrated, capture off, empty content tables'
    Log "Filling content (bench.fill_content)"
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    Invoke-NonQuery $conn "EXEC bench.fill_content @retention_days = @r;" @{ r = $RetentionDays }
    Invoke-NonQuery $conn "CHECKPOINT;"
    Log ("Content filled in {0:N0} s" -f $sw.Elapsed.TotalSeconds)
}
if (-not $laterMigrationsApplied) { Measure-State '(c) migrated, content held' }

Log "Upgrading to the current schema"
$upgrade = Update-ToCurrentSchema
# So that the measurements don't pay for writing out what the upgrade rebuilt.
Invoke-NonQuery $conn "CHECKPOINT;"
$raw.upgrade = $upgrade; Save-Raw
if ($upgrade.Count) { Write-Report "- Upgraded with content held, seconds per script: $(($upgrade | ForEach-Object { "$($_.Migration) $($_.Seconds)" }) -join '; ')." }
Write-Report "- Measured from here on: the current schema, with $(Get-InteractionIdType) interaction ids."
$helpers = Invoke-SqlcmdFile $capturePath
if ($helpers.ExitCode -ne 0) { throw "Capture helpers failed: $($helpers.Output)" }
Measure-State '(d) current schema, content held'
$bodyCount = [int64](Invoke-Scalar $conn "SELECT COUNT_BIG(*) FROM conversation_content.interaction_bodies")
$summaryCount = [int64](Invoke-Scalar $conn "SELECT COUNT_BIG(*) FROM conversation_content.response_summaries")
Write-Report ("- Content: {0:N0} bodies, {1:N0} summaries.`n" -f $bodyCount, $summaryCount)

# ------------------------------------------------------------------------------------------------
# M2 - storage per body and summary, and alternative layouts.
# ------------------------------------------------------------------------------------------------
if ('M2' -in $Measurements -or 'M3' -in $Measurements) {
    Log "M2: storage"
    $st = Get-Storage $conn @('conversation_content.interaction_bodies', 'conversation_content.response_summaries', 'dbo.copilot_interactions', 'dbo.copilot_interaction_sessions', 'dbo.copilot_chats')
    $bodyStats = (Invoke-Rows $conn @"
SELECT kind, COUNT_BIG(*) AS n, AVG(CAST(char_count AS float)) AS chars, AVG(CAST(DATALENGTH(body) AS float)) AS bytes,
       SUM(CASE WHEN DATALENGTH(body) > 8000 THEN 1 ELSE 0 END) AS over_8000
FROM conversation_content.interaction_bodies GROUP BY kind ORDER BY kind;
"@)
    Write-Report "## M2 - storage`n"
    Write-Report "| Table | Index | Allocation unit | Rows | Used pages | MB | Bytes/row | Depth |"
    Write-Report "|---|---|---|---|---|---|---|---|"
    $storageRows = @()
    foreach ($row in $st.Rows) {
        $mb = [double]$row.used_pages * 8 / 1024
        $bpr = if ([int64]$row.row_count -gt 0) { [double]$row.used_pages * 8192 / [int64]$row.row_count } else { 0 }
        $storageRows += [pscustomobject]@{ Table = $row.tbl; Index = $row.idx; Unit = $row.type_desc; Rows = [int64]$row.row_count; UsedPages = [int64]$row.used_pages; MB = [Math]::Round($mb, 1); BytesPerRow = [Math]::Round($bpr, 1); Depth = $row.depth }
        Write-Report ("| {0} | {1} | {2} | {3:N0} | {4:N0} | {5:N1} | {6:N1} | {7} |" -f $row.tbl, $row.idx, $row.type_desc, [int64]$row.row_count, [int64]$row.used_pages, $mb, $bpr, $row.depth)
    }
    Write-Report ""
    Write-Report "| Kind | Bodies | Avg chars | Avg compressed bytes | Bytes/char | Compressed vs UTF-16 | Bodies > 8,000 bytes (LOB) |"
    Write-Report "|---|---|---|---|---|---|---|"
    foreach ($row in $bodyStats.Rows) {
        Write-Report ("| {0} | {1:N0} | {2:N0} | {3:N0} | {4:N2} | {5:P0} | {6:N0} ({7:P2}) |" -f $(if ($row.kind -eq 1) { 'prompt' } else { 'response' }), [int64]$row.n, $row.chars, $row.bytes, ($row.bytes / $row.chars), ($row.bytes / (2 * $row.chars)), [int64]$row.over_8000, ([double]$row.over_8000 / [double]$row.n))
    }
    Write-Report ""
    $raw.m2_storage = $storageRows

    # Alternative layouts, on the same sample of 200,000 bodies (or all, if fewer).
    Log "M2: layout variants"
    Invoke-NonQuery $conn @"
IF OBJECT_ID(N'bench.v_inrow') IS NOT NULL DROP TABLE bench.v_inrow;
IF OBJECT_ID(N'bench.v_outrow') IS NOT NULL DROP TABLE bench.v_outrow;
IF OBJECT_ID(N'bench.v_text') IS NOT NULL DROP TABLE bench.v_text;
CREATE TABLE bench.v_inrow (interaction_id bigint NOT NULL PRIMARY KEY, created_utc datetime NOT NULL, kind tinyint NOT NULL, content_format tinyint NOT NULL, char_count int NOT NULL, body varbinary(max) NOT NULL, captured_utc datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(), capture_version bigint NULL);
CREATE INDEX IX_created_utc ON bench.v_inrow (created_utc);
CREATE TABLE bench.v_outrow (interaction_id bigint NOT NULL PRIMARY KEY, created_utc datetime NOT NULL, kind tinyint NOT NULL, content_format tinyint NOT NULL, char_count int NOT NULL, body varbinary(max) NOT NULL, captured_utc datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(), capture_version bigint NULL);
CREATE INDEX IX_created_utc ON bench.v_outrow (created_utc);
EXEC sp_tableoption N'bench.v_outrow', 'large value types out of row', 1;
CREATE TABLE bench.v_text (interaction_id bigint NOT NULL PRIMARY KEY, created_utc datetime NOT NULL, kind tinyint NOT NULL, content_format tinyint NOT NULL, char_count int NOT NULL, body nvarchar(max) NOT NULL, captured_utc datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(), capture_version bigint NULL);
CREATE INDEX IX_created_utc ON bench.v_text (created_utc);
"@
    $variantResults = @()
    foreach ($v in @('v_inrow', 'v_outrow', 'v_text')) {
        $bodyExpr = if ($v -eq 'v_text') { "CAST(DECOMPRESS(b.body) AS nvarchar(max))" } else { "b.body" }
        # Load the sample in 2,000-row transactions (as capture does) and measure the log of each.
        $logs = @(); $ms = @()
        $ids = Invoke-Rows $conn "SELECT MIN(interaction_id) AS lo, MAX(interaction_id) AS hi FROM (SELECT TOP (200000) interaction_id FROM conversation_content.interaction_bodies ORDER BY interaction_id) x;"
        $lo = [long]$ids.Rows[0].lo; $hi = [long]$ids.Rows[0].hi
        $cursor = $lo - 1
        while ($cursor -lt $hi) {
            $tran = $conn.BeginTransaction()
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $cmd = New-Cmd $conn "INSERT bench.$v (interaction_id, created_utc, kind, content_format, char_count, body) SELECT TOP (2000) b.interaction_id, b.created_utc, b.kind, b.content_format, b.char_count, $bodyExpr FROM conversation_content.interaction_bodies b WHERE b.interaction_id > @c AND b.interaction_id <= @hi ORDER BY b.interaction_id; SELECT MAX(interaction_id) FROM bench.$v;" @{ c = $cursor; hi = $hi } $tran
            $cursor = [long]$cmd.ExecuteScalar(); $cmd.Dispose()
            $sw.Stop()
            $logs += Get-TranLogBytes $conn $tran
            $ms += $sw.Elapsed.TotalMilliseconds
            $tran.Commit()
        }
        $vs = Get-Storage $conn @("bench.$v")
        $rowsV = [int64](Invoke-Scalar $conn "SELECT COUNT_BIG(*) FROM bench.$v")
        $inRow = 0; $lobPages = 0; $overflow = 0; $ixPages = 0
        foreach ($row in $vs.Rows) {
            if ($row.index_id -eq 1 -and $row.type_desc -eq 'IN_ROW_DATA') { $inRow += [int64]$row.used_pages }
            elseif ($row.type_desc -eq 'LOB_DATA') { $lobPages += [int64]$row.used_pages }
            elseif ($row.type_desc -eq 'ROW_OVERFLOW_DATA') { $overflow += [int64]$row.used_pages }
            else { $ixPages += [int64]$row.used_pages }
        }
        # Read: 200 consecutive interactions joined to their bodies with DECOMPRESS (the read_conversations shape).
        $readExpr = if ($v -eq 'v_text') { "b.body" } else { "CAST(DECOMPRESS(b.body) AS nvarchar(max))" }
        $mid = [long](Invoke-Scalar $conn "SELECT interaction_id FROM bench.$v ORDER BY interaction_id OFFSET (SELECT COUNT(*) / 2 FROM bench.$v) ROWS FETCH NEXT 1 ROWS ONLY;")
        $read = Measure-Repeated $conn "SELECT TOP (200) i.id, $readExpr AS txt FROM dbo.copilot_interactions i LEFT JOIN bench.$v b ON b.interaction_id = i.id WHERE i.id >= @mid ORDER BY i.id OPTION (RECOMPILE);" @{ mid = $mid } -PlanMarker "bench"
        # Expiry: delete 2,000 of the oldest rows, by created_utc, as expire_content does; log and time per batch.
        $dlogs = @(); $dms = @()
        foreach ($k in 1..5) {
            $tran = $conn.BeginTransaction()
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            Invoke-NonQuery $conn "DECLARE @cut datetime = (SELECT MAX(created_utc) FROM (SELECT TOP (2000) created_utc FROM bench.$v ORDER BY created_utc) x); DELETE TOP (2000) FROM bench.$v WHERE created_utc <= @cut OPTION (RECOMPILE);" @{} $tran
            $sw.Stop()
            $dlogs += Get-TranLogBytes $conn $tran
            $dms += $sw.Elapsed.TotalMilliseconds
            $tran.Commit()
        }
        $variantResults += [pscustomobject]@{
            Layout = $v; Rows = $rowsV; InRowPages = $inRow; LobPages = $lobPages; OverflowPages = $overflow; NciPages = $ixPages
            BytesPerRow = [Math]::Round(($inRow + $lobPages + $overflow + $ixPages) * 8192.0 / $rowsV, 1)
            InsertLogPer2000 = [int64](Get-Median $logs); InsertMsPer2000 = [Math]::Round((Get-Median $ms), 1)
            DeleteLogPer2000 = [int64](Get-Median $dlogs); DeleteMsPer2000 = [Math]::Round((Get-Median $dms), 1)
            Read200Reads = $read.Reads; Read200LobReads = $read.LobReads; Read200Ms = $read.ElapsedMs
        }
    }
    $raw.m2_variants = $variantResults; Save-Raw
    Write-Report "Layout variants on the same sample (inserted in 2,000-row transactions; delete = 2,000 oldest rows by created_utc; read = 200 consecutive interactions LEFT JOIN body with DECOMPRESS):`n"
    Write-Report "| Layout | Rows | In-row pages | LOB pages | Overflow pages | NCI pages | Bytes/row (all) | Log per 2,000 inserted | ms | Log per 2,000 deleted | ms | Read 200: reads (LOB) | ms |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|---|---|---|"
    foreach ($r in $variantResults) {
        Write-Report ("| {0} | {1:N0} | {2:N0} | {3:N0} | {4:N0} | {5:N0} | {6:N0} | {7:N0} | {8:N0} | {9:N0} | {10:N0} | {11:N0} ({12:N0}) | {13:N1} |" -f $r.Layout, $r.Rows, $r.InRowPages, $r.LobPages, $r.OverflowPages, $r.NciPages, $r.BytesPerRow, $r.InsertLogPer2000, $r.InsertMsPer2000, $r.DeleteLogPer2000, $r.DeleteMsPer2000, $r.Read200Reads, $r.Read200LobReads, $r.Read200Ms)
    }
    Write-Report ""
    Invoke-NonQuery $conn "DROP TABLE bench.v_inrow; DROP TABLE bench.v_outrow; DROP TABLE bench.v_text;"
}

# ------------------------------------------------------------------------------------------------
# M4 + F7 - the portal aggregates and the purge paths in four states: (a) before the migration, (b) migrated
# with empty content tables, (c) migrated with content held, (d) the same content on the current schema.
# ------------------------------------------------------------------------------------------------
if (('M4' -in $Measurements -or 'F7' -in $Measurements) -and $stateResults.Count -gt 0) {
    $states = @($stateResults | ForEach-Object { $_.State })
    Write-Report "## M4 - portal aggregates over copilot_interactions in each state (F7)`n"
    Write-Report "| Query | Window (days) | State | Reads | Physical | ms (median) | CPU ms | Reads per table | Plan |"
    Write-Report "|---|---|---|---|---|---|---|---|---|"
    $allAgg = @($stateResults | ForEach-Object { $_.Aggregates }) | Where-Object { $_ }
    foreach ($r in $allAgg | Sort-Object Query, Window, Phase) {
        Write-Report ("| {0} | {1} | {2} | {3:N0} | {4:N0} | {5:N1} | {6:N0} | {7} | {8} |" -f $r.Query, $r.Window, $r.Phase, $r.Reads, $r.Physical, $r.Ms, $r.Cpu, $r.Tables, $r.Plan)
    }
    Write-Report ""
    $base = $stateResults[0]
    foreach ($other in $stateResults | Select-Object -Skip 1) {
        $diffs = @()
        foreach ($on in $other.Aggregates) {
            $off = $base.Aggregates | Where-Object { $_.Query -eq $on.Query -and $_.Window -eq $on.Window } | Select-Object -First 1
            if ($off -and ($off.Reads -ne $on.Reads -or $off.Plan -ne $on.Plan)) { $diffs += "$($on.Query) @ $($on.Window) d: reads $($off.Reads) -> $($on.Reads); plan same: $($off.Plan -eq $on.Plan)" }
        }
        Write-Report ("Reads and plan identical, {0} vs {1}: **{2}**{3}`n" -f $base.State, $other.State, $(if ($diffs.Count -eq 0) { 'yes, for every query and window' } else { 'NO' }), $(if ($diffs.Count) { " - " + ($diffs -join '; ') } else { '' }))
    }
    Write-Report "## F7 - purge paths in each state (inside a transaction that is rolled back; median of 3 warm runs)`n"
    Write-Report "| Path | State | Interactions | Reads | ms (median) | CPU ms | Log bytes | Log bytes per interaction | Reads per table | Plan (statements on copilot_interactions) |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|"
    $allPurge = @($stateResults | ForEach-Object { $_.Purge }) | Where-Object { $_ }
    foreach ($r in $allPurge | Sort-Object Query, State) {
        Write-Report ("| {0} | {1} | {2:N0} | {3:N0} | {4:N1} | {5:N0} | {6:N0} | {7:N0} | {8} | {9} |" -f $r.Query, $r.State, $r.Interactions, $r.Reads, $r.Ms, $r.Cpu, $r.LogBytes, $r.LogPerRow, $r.Tables, $r.Plan)
    }
    Write-Report ""
}

# ------------------------------------------------------------------------------------------------
# M5 + F13 - read_conversations. The shipped procedure already pages the narrow keys first (F13), so it is
# measured on its own; a test-only candidate can be added to $readProcs and is compared row for row.
# ------------------------------------------------------------------------------------------------
$readProcs = [ordered]@{ 'shipped' = 'conversation_content.read_conversations' }
if ($CompareReadProc) {
    if ($CompareReadProc -notmatch '^[A-Za-z0-9_]+\.[A-Za-z0-9_]+$') { throw "Use a schema-qualified name for -CompareReadProc." }
    $readProcs['compared'] = $CompareReadProc
}
function Get-ReadSql([string]$Proc) {
    return @"
DECLARE @audit bigint, @more bit;
EXEC $Proc @reason_code = 1, @case_reference = N'BENCH-0001', @from_utc = @from, @to_utc = @to,
    @user_id = @user, @kinds = @kinds, @max_rows = @max,
    @after_created_utc = @afterUtc, @after_interaction_id = @afterId, @audit_id = @audit OUTPUT, @more_available = @more OUTPUT;
"@
}
function Get-ReadParams($Sc) {
    $p = @{ from = $Sc.From; to = $Sc.To; user = $Sc.User; kinds = [byte]$(if ($Sc.Kinds) { $Sc.Kinds } else { 7 }); max = $Sc.Max; afterUtc = $null; afterId = $null }
    if ($Sc.After) { $p.afterUtc = [datetime]$Sc.After.utc; $p.afterId = [long]$Sc.After.id }
    return $p
}
function Get-KeysetAfter([datetime]$From, [datetime]$To, $User, [int]$Skip) {
    $t = Invoke-Rows $conn "SELECT created_utc, id FROM dbo.copilot_interactions i WHERE created_utc >= @from AND created_utc < @to AND (@user IS NULL OR user_id = @user) AND interaction_type_id IN (1, 2) ORDER BY created_utc, id OFFSET @skip ROWS FETCH NEXT 1 ROWS ONLY;" @{ from = $From; to = $To; user = $User; skip = $Skip }
    if ($t.Rows.Count -eq 0) { return $null }
    return @{ utc = [datetime]$t.Rows[0].created_utc; id = [long]$t.Rows[0].id }
}
# The ids returned, in order, and how many rows carry content: to prove two procedures return the same page.
function Get-ResultIds([string]$Sql, [hashtable]$Params) {
    $cmd = New-Cmd $conn $Sql $Params
    $r = $cmd.ExecuteReader(); $sb = New-Object System.Text.StringBuilder; $n = 0; $content = 0
    while ($r.Read()) {
        [void]$sb.Append($r.GetInt64(0)).Append(','); $n++
        if (-not $r.IsDBNull(9) -or -not $r.IsDBNull(11)) { $content++ }
    }
    $r.Close(); $cmd.Dispose()
    return [pscustomobject]@{ N = $n; Content = $content; Key = $sb.ToString() }
}
<# Like Measure-Repeated, with a time budget: slow statements get fewer warm runs (at least one). #>
function Measure-Adaptive($Conn, [string]$Sql, [hashtable]$Params, [string]$PlanMarker, [int]$Runs = $Repeats, [double]$BudgetMs = 20000) {
    $cold = Measure-Command2 $Conn $Sql $Params
    $samples = @(); $spent = 0.0; $plan = $null
    if ($cold.ElapsedMs -gt 10000) {
        $s = Measure-Command2 $Conn $Sql $Params -Plan -PlanMarker $PlanMarker
        $samples += $s; $plan = $s.Plan
    }
    else {
        for ($r = 1; $r -le $Runs; $r++) {
            $s = Measure-Command2 $Conn $Sql $Params
            $samples += $s; $spent += $s.ElapsedMs
            if ($r -ge 2 -and $spent -gt $BudgetMs) { break }
        }
        $plan = (Measure-Command2 $Conn $Sql $Params -Plan -PlanMarker $PlanMarker).Plan
    }
    $summary = Get-Summary $samples
    $summary | Add-Member -NotePropertyName Plan -NotePropertyValue $plan
    $summary | Add-Member -NotePropertyName Runs -NotePropertyValue $samples.Count
    $summary | Add-Member -NotePropertyName ColdMs -NotePropertyValue $cold.ElapsedMs
    return $summary
}

$concurrentReadScript = {
    param([string]$ConnString, [string]$Sql, [datetime]$From, [datetime]$To, $User, [int]$Max, [int]$Calls)
    $c = New-Object System.Data.SqlClient.SqlConnection $ConnString; $c.Open()
    $out = New-Object System.Collections.Generic.List[double]
    for ($k = 0; $k -lt $Calls; $k++) {
        $cmd = $c.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 0
        $p = $cmd.Parameters.Add('@from', [System.Data.SqlDbType]::DateTime); $p.Value = $From
        $p = $cmd.Parameters.Add('@to', [System.Data.SqlDbType]::DateTime); $p.Value = $To
        $p = $cmd.Parameters.Add('@user', [System.Data.SqlDbType]::Int); $p.Value = $(if ($null -eq $User) { [DBNull]::Value } else { [int]$User + $k * 3 })
        $p = $cmd.Parameters.Add('@kinds', [System.Data.SqlDbType]::TinyInt); $p.Value = 7
        $p = $cmd.Parameters.Add('@max', [System.Data.SqlDbType]::Int); $p.Value = $Max
        $p = $cmd.Parameters.Add('@afterUtc', [System.Data.SqlDbType]::DateTime); $p.Value = [DBNull]::Value
        $p = $cmd.Parameters.Add('@afterId', [System.Data.SqlDbType]::BigInt); $p.Value = [DBNull]::Value
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $r = $cmd.ExecuteReader()
        do { while ($r.Read()) { for ($f = 0; $f -lt $r.FieldCount; $f++) { [void]$r.GetValue($f) } } } while ($r.NextResult())
        $r.Close(); $sw.Stop(); $cmd.Dispose()
        $out.Add($sw.Elapsed.TotalMilliseconds)
    }
    $c.Close()
    return , $out.ToArray()
}

if ('M5' -in $Measurements -or 'F13' -in $Measurements) {
    $today = $nowUtc.Date.AddDays(1)

    $scenarios = @(
        @{ Name = 'one user x 7 d, max 200'; From = $today.AddDays(-7); To = $today; User = $typicalUser; Max = 200 },
        @{ Name = 'one user x 92 d, max 200'; From = $today.AddDays(-92); To = $today; User = $typicalUser; Max = 200 },
        @{ Name = 'one user x 92 d, max 1000'; From = $today.AddDays(-92); To = $today; User = $typicalUser; Max = 1000 },
        @{ Name = 'power user x 92 d, max 1000'; From = $today.AddDays(-92); To = $today; User = $powerUser; Max = 1000 },
        @{ Name = 'all users x 1 d, max 200'; From = $today.AddDays(-2); To = $today.AddDays(-1); User = $null; Max = 200 },
        @{ Name = 'all users x 1 d, max 1000'; From = $today.AddDays(-2); To = $today.AddDays(-1); User = $null; Max = 1000 },
        @{ Name = 'all users x 92 d, max 200 (first page)'; From = $today.AddDays(-92); To = $today; User = $null; Max = 200 },
        @{ Name = 'all users x 1 d, summaries only (kinds 4), max 1000'; From = $today.AddDays(-2); To = $today.AddDays(-1); User = $null; Max = 1000; Kinds = 4 }
    )
    $deep500 = Get-KeysetAfter $today.AddDays(-7) $today $null 99800
    if ($deep500) { $scenarios += @{ Name = 'all users x 7 d, page 500 (after row 99,800), max 200'; From = $today.AddDays(-7); To = $today; User = $null; Max = 200; After = $deep500 } }
    $cnt7 = [int64](Invoke-Scalar $conn "SELECT COUNT_BIG(*) FROM dbo.copilot_interactions WHERE created_utc >= @f AND created_utc < @t AND interaction_type_id IN (1, 2)" @{ f = $today.AddDays(-7); t = $today })
    $deepLast = Get-KeysetAfter $today.AddDays(-7) $today $null ([Math]::Max(0, $cnt7 - 1500))
    if ($deepLast) { $scenarios += @{ Name = "all users x 7 d, last page (after row $($cnt7 - 1500)), max 1000"; From = $today.AddDays(-7); To = $today; User = $null; Max = 1000; After = $deepLast } }
    $deepUser = Get-KeysetAfter $today.AddDays(-92) $today $powerUser 2000
    if ($deepUser) { $scenarios += @{ Name = 'power user x 92 d, page 11 (after row 2,000), max 200'; From = $today.AddDays(-92); To = $today; User = $powerUser; Max = 200; After = $deepUser } }

    Log "M5/F13: read_conversations"
    $m5 = @()
    foreach ($sc in $scenarios) {
        $p = Get-ReadParams $sc
        $keys = @{}
        foreach ($proc in $readProcs.Keys) {
            $sql = Get-ReadSql $readProcs[$proc]
            $s = Measure-Adaptive $conn $sql $p 'copilot_interactions'
            $ids = Get-ResultIds $sql $p
            $keys[$proc] = $ids.Key
            $m5 += [pscustomobject]@{ Scenario = $sc.Name; Proc = $proc; Rows = $ids.N; ContentRows = $ids.Content; Reads = $s.Reads; LobReads = $s.LobReads; Physical = $s.PhysicalReads; Ms = $s.ElapsedMs; MinMs = $s.MinMs; MaxMs = $s.MaxMs; ColdMs = $s.ColdMs; Runs = $s.Runs; Cpu = $s.CpuMs; Tables = (Format-Tables $s.PerTable); Plan = $s.Plan; Same = $null }
            Log ("  {0} [{1}]: rows {2}, reads {3:N0}, {4:N1} ms" -f $sc.Name, $proc, $ids.N, $s.Reads, $s.ElapsedMs)
        }
        $same = $true
        foreach ($proc in $readProcs.Keys) { if ($keys[$proc] -ne $keys['shipped']) { $same = $false } }
        $m5 | Where-Object { $_.Scenario -eq $sc.Name } | ForEach-Object { $_.Same = $same }
    }
    $raw.m5 = $m5; Save-Raw
    Write-Report "## M5 - read_conversations (client time includes DECOMPRESS and streaming every body; the procedure reads at most the retention period, $RetentionDays days, whatever range is asked for)`n"
    Write-Report "| Scenario | Procedure | Rows (with content) | Same rows as shipped | Reads (LOB) | Physical | ms median (min-max) [warm runs] | Cold ms | CPU ms | Reads per table | Plan (statements on copilot_interactions) |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|---|"
    foreach ($r in $m5) { Write-Report ("| {0} | {1} | {2} ({3}) | {4} | {5:N0} ({6:N0}) | {7:N0} | {8:N1} ({9:N0}-{10:N0}) [{11}] | {12:N0} | {13:N0} | {14} | {15} |" -f $r.Scenario, $r.Proc, $r.Rows, $r.ContentRows, $(if ($r.Same) { 'yes' } else { '**NO**' }), $r.Reads, $r.LobReads, $r.Physical, $r.Ms, $r.MinMs, $r.MaxMs, $r.Runs, $r.ColdMs, $r.Cpu, $r.Tables, $r.Plan) }
    Write-Report ""

    # F13: four concurrent readers, each making 6 calls (heaviest common page: all users x 1 day x 1,000 rows,
    # and one user x 92 days x 1,000 rows with a different user per call).
    Log "F13: concurrent readers"
    $f13Conc = @()
    foreach ($proc in $readProcs.Keys) {
        $sql = Get-ReadSql $readProcs[$proc]
        $jobs = @()
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        foreach ($k in 1..4) {
            if ($k % 2 -eq 1) { $jobs += Start-ThreadJob -ScriptBlock $concurrentReadScript -ArgumentList $cs, $sql, $today.AddDays(-2), $today.AddDays(-1), $null, 1000, 6 }
            else { $jobs += Start-ThreadJob -ScriptBlock $concurrentReadScript -ArgumentList $cs, $sql, $today.AddDays(-92), $today, ($typicalUser + $k), 1000, 6 }
        }
        $all = @(); $allUsers = @(); $oneUser = @(); $k = 0
        foreach ($j in $jobs) { $k++; $v = @((Receive-Job $j -Wait -AutoRemoveJob) | ForEach-Object { $_ } | ForEach-Object { [double]$_ }); $all += $v; if ($k % 2 -eq 1) { $allUsers += $v } else { $oneUser += $v } }
        $sw.Stop()
        $solo1 = ($m5 | Where-Object { $_.Scenario -eq 'all users x 1 d, max 1000' -and $_.Proc -eq $proc } | Select-Object -First 1).Ms
        $solo2 = ($m5 | Where-Object { $_.Scenario -eq 'one user x 92 d, max 1000' -and $_.Proc -eq $proc } | Select-Object -First 1).Ms
        $f13Conc += [pscustomobject]@{ Proc = $proc; Calls = $all.Count; WallS = [Math]::Round($sw.Elapsed.TotalSeconds, 1); CallsPerS = [Math]::Round($all.Count / $sw.Elapsed.TotalSeconds, 2)
            AllUsersP50 = [Math]::Round((Get-Median $allUsers), 0); AllUsersP95 = [Math]::Round((Get-Percentile $allUsers 0.95), 0); AllUsersSolo = $solo1
            OneUserP50 = [Math]::Round((Get-Median $oneUser), 0); OneUserP95 = [Math]::Round((Get-Percentile $oneUser 0.95), 0); OneUserSolo = $solo2 }
    }
    $raw.f13_concurrency = $f13Conc; Save-Raw
    Write-Report "F13 - four concurrent readers x 6 calls (two on all users x 1 d x 1,000 rows, two on one user x 92 d x 1,000 rows, a different user each call):`n"
    Write-Report "| Procedure | Calls | Wall s | Calls/s | all users p50 / p95 ms (alone) | one user p50 / p95 ms (alone) |"
    Write-Report "|---|---|---|---|---|---|"
    foreach ($r in $f13Conc) { Write-Report ("| {0} | {1} | {2} | {3} | {4:N0} / {5:N0} ({6:N0}) | {7:N0} / {8:N0} ({9:N0}) |" -f $r.Proc, $r.Calls, $r.WallS, $r.CallsPerS, $r.AllUsersP50, $r.AllUsersP95, $r.AllUsersSolo, $r.OneUserP50, $r.OneUserP95, $r.OneUserSolo) }
    Write-Report ""

    # F13: sparse capture (content on ~1% of interactions, days 8-14 ago) and empty capture (days 35-42 ago,
    # older than the retention, so no content at all).
    Log "F13: sparse and empty capture"
    $sparseFrom = $today.AddDays(-14); $sparseTo = $today.AddDays(-7)
    if ([int64](Invoke-Scalar $conn "SELECT COUNT_BIG(*) FROM conversation_content.interaction_bodies WHERE created_utc >= @f AND created_utc < @t AND interaction_id % 100 <> 0" @{ f = $sparseFrom; t = $sparseTo }) -gt 0) {
        foreach ($d in 0..6) {
            Invoke-NonQuery $conn "DELETE FROM conversation_content.interaction_bodies WHERE created_utc >= @f AND created_utc < @t AND interaction_id % 100 <> 0; DELETE FROM conversation_content.response_summaries WHERE created_utc >= @f AND created_utc < @t AND interaction_id % 100 <> 0; CHECKPOINT;" @{ f = $sparseFrom.AddDays($d); t = $sparseFrom.AddDays($d + 1) }
        }
    }
    $sparseUser = $powerUser
    $f13Sparse = @()
    $sparseScenarios = @(
        @{ Name = 'sparse 1%: all users x 7 d, max 200'; From = $sparseFrom; To = $sparseTo; User = $null; Max = 200 },
        @{ Name = 'sparse 1%: power user x 7 d, max 200'; From = $sparseFrom; To = $sparseTo; User = $sparseUser; Max = 200 },
        @{ Name = 'empty: no-content user x 30 d, max 200'; From = $today.AddDays(-30); To = $today; User = $noContentUser; Max = 200 },
        @{ Name = 'outside retention: all users x 7 d (35-42 d ago), max 200'; From = $today.AddDays(-42); To = $today.AddDays(-35); User = $null; Max = 200 },
        @{ Name = 'dense: all users x 1 d, max 200'; From = $today.AddDays(-2); To = $today.AddDays(-1); User = $null; Max = 200 }
    )
    foreach ($sc in $sparseScenarios) {
        $p = Get-ReadParams $sc
        $keys = @{}
        foreach ($proc in $readProcs.Keys) {
            $variant = @{ Name = $proc; Sql = (Get-ReadSql $readProcs[$proc]) }
            $s = Measure-Adaptive $conn $variant.Sql $p 'copilot_interactions'
            $ids = Get-ResultIds $variant.Sql $p
            $keys[$proc] = $ids.Key
            $f13Sparse += [pscustomobject]@{ Scenario = $sc.Name; Variant = $variant.Name; Rows = $ids.N; ContentRows = $ids.Content; Reads = $s.Reads; LobReads = $s.LobReads; Ms = $s.ElapsedMs; Cpu = $s.CpuMs; Tables = (Format-Tables $s.PerTable); Plan = $s.Plan; Same = $null }
            Log ("  {0} [{1}]: rows {2} ({3} with content), reads {4:N0}, {5:N1} ms" -f $sc.Name, $variant.Name, $ids.N, $ids.Content, $s.Reads, $s.ElapsedMs)
        }
        $same = $true
        foreach ($proc in $readProcs.Keys) { if ($keys[$proc] -ne $keys['shipped']) { $same = $false } }
        $f13Sparse | Where-Object { $_.Scenario -eq $sc.Name } | ForEach-Object { $_.Same = $same }
    }
    $raw.f13_sparse = $f13Sparse; Save-Raw
    Write-Report "F13 - sparse capture (1% of interactions keep content, days 8-14 ago), a user with no content, a window older than the retention, and a dense day:`n"
    Write-Report "| Scenario | Variant | Rows (with content) | Same rows as shipped | Reads (LOB) | ms | CPU ms | Reads per table | Plan |"
    Write-Report "|---|---|---|---|---|---|---|---|---|"
    foreach ($r in $f13Sparse) { Write-Report ("| {0} | {1} | {2} ({3}) | {4} | {5:N0} ({6:N0}) | {7:N1} | {8:N0} | {9} | {10} |" -f $r.Scenario, $r.Variant, $r.Rows, $r.ContentRows, $(if ($r.Same) { 'yes' } else { '**NO**' }), $r.Reads, $r.LobReads, $r.Ms, $r.Cpu, $r.Tables, $r.Plan) }
    Write-Report ""
}

# ------------------------------------------------------------------------------------------------
# M3 - log per capture batch (TVP), expiry batch.
# ------------------------------------------------------------------------------------------------
if ('M3' -in $Measurements) {
    Log "M3: log per capture batch"
    $m3 = @()
    foreach ($size in @(500, 1000, 2000)) {
        $logs = @(); $mss = @()
        foreach ($k in 1..5) {
            # New interactions first (not measured), then one capture call inside a transaction.
            $ids = Invoke-Rows $conn "DECLARE @i int, @c int, @n int; EXEC bench.simulate_capture @pairs = @p, @capture = 0, @insert_ms = @i OUTPUT, @capture_ms = @c OUTPUT, @captured = @n OUTPUT; SELECT TOP (@size) id, interaction_type_id FROM dbo.copilot_interactions ORDER BY id DESC;" @{ p = [int]($size / 2); size = $size }
            $tran = $conn.BeginTransaction()
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            Invoke-NonQuery $conn @"
DECLARE @b conversation_content.interaction_body_list, @c int;
DECLARE @slots int = (SELECT COUNT(*) FROM bench.body_pool WHERE kind = 1);
INSERT @b (interaction_id, graph_created_utc, content_format, char_count, body)
SELECT i.id, i.created_utc, bp.content_format, bp.char_count, bp.body
FROM (SELECT TOP (@size) id, interaction_type_id, created_utc FROM dbo.copilot_interactions ORDER BY id DESC) i
JOIN bench.body_pool bp ON bp.kind = i.interaction_type_id AND bp.slot = i.id % @slots;
EXEC conversation_content.capture_interaction_bodies @bodies = @b, @captured = @c OUTPUT;
"@ @{ size = $size } $tran
            $sw.Stop()
            $logs += Get-TranLogBytes $conn $tran
            $mss += $sw.Elapsed.TotalMilliseconds
            $tran.Commit()
        }
        $m3 += [pscustomobject]@{ Operation = "capture_interaction_bodies, $size bodies (TVP filled server-side)"; LogBytes = [int64](Get-Median $logs); PerRow = [Math]::Round((Get-Median $logs) / $size, 0); Ms = [Math]::Round((Get-Median $mss), 1) }
    }
    # Expiry: one oldest-first batch of 2,000 bodies and one of summaries, exactly as expire_content runs them.
    Log "M3: log per expiry batch"
    foreach ($tbl in @('interaction_bodies', 'response_summaries')) {
        $logs = @(); $mss = @()
        foreach ($k in 1..5) {
            $tran = $conn.BeginTransaction()
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            Invoke-NonQuery $conn "DECLARE @cutoff datetime = DATEADD(DAY, -@r, SYSUTCDATETIME()); WITH oldest AS (SELECT TOP (2000) interaction_id FROM conversation_content.$tbl WHERE created_utc < @cutoff ORDER BY created_utc, interaction_id) DELETE FROM oldest OPTION (RECOMPILE);" @{ r = $RetentionDays - 3 } $tran
            $sw.Stop()
            $logs += Get-TranLogBytes $conn $tran
            $mss += $sw.Elapsed.TotalMilliseconds
            $tran.Commit()
        }
        $m3 += [pscustomobject]@{ Operation = "expiry batch (oldest-first TOP (2000)) from $tbl"; LogBytes = [int64](Get-Median $logs); PerRow = [Math]::Round((Get-Median $logs) / 2000, 0); Ms = [Math]::Round((Get-Median $mss), 1) }
    }
    $raw.m3 = $m3; Save-Raw
    Write-Report "## M3 - log generated per operation (median of 5, sys.dm_tran_database_transactions)`n"
    Write-Report "| Operation | Log bytes | Log bytes per row | ms |"
    Write-Report "|---|---|---|---|"
    foreach ($r in $m3) { Write-Report ("| {0} | {1:N0} | {2:N0} | {3:N1} |" -f $r.Operation, $r.LogBytes, $r.PerRow, $r.Ms) }
    Write-Report ""
}

# ------------------------------------------------------------------------------------------------
# M6 - expiry throughput, alone and with concurrent capture.
# ------------------------------------------------------------------------------------------------
$expireSql = @"
DECLARE @b int, @s int, @g int, @m bit, @a int = 0, @am bit = 0;
EXEC conversation_content.expire_content @retention_days = @r, @batch_size = @batch,
    @bodies_deleted = @b OUTPUT, @summaries_deleted = @s OUTPUT, @gaps_deleted = @g OUTPUT, @more_remaining = @m OUTPUT;
IF @ar IS NOT NULL
    EXEC conversation_content.expire_access_audit @audit_retention_days = @ar, @batch_size = @batch, @deleted = @a OUTPUT, @more_remaining = @am OUTPUT;
SELECT @b AS bodies, @s AS summaries, CAST(CASE WHEN @m = 1 OR @am = 1 THEN 1 ELSE 0 END AS bit) AS more, @a AS audit;
"@
function Invoke-ExpiryDay([int]$Retention, $AuditRetention, [string]$Sql = $expireSql, [int]$Batch = 2000) {
    $calls = @()
    $log0 = Get-LogBytesWritten $conn
    $ops0 = Invoke-Rows $conn "SELECT SUM(index_lock_promotion_count) AS esc, SUM(row_lock_wait_count + page_lock_wait_count) AS waits FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) WHERE object_id IN (OBJECT_ID(N'conversation_content.interaction_bodies'), OBJECT_ID(N'conversation_content.response_summaries'), OBJECT_ID(N'dbo.copilot_interactions'));"
    $total = [System.Diagnostics.Stopwatch]::StartNew()
    do {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $t = Invoke-Rows $conn $Sql @{ r = $Retention; ar = $AuditRetention; batch = $Batch }
        $sw.Stop()
        $row = $t.Rows[0]
        $calls += [pscustomobject]@{ Ms = $sw.Elapsed.TotalMilliseconds; Bodies = [int]$row.bodies; Summaries = [int]$row.summaries; Audit = [int]$row.audit; More = [bool]$row.more }
    } while ([bool]$row.more)
    $total.Stop()
    $log1 = Get-LogBytesWritten $conn
    $ops1 = Invoke-Rows $conn "SELECT SUM(index_lock_promotion_count) AS esc, SUM(row_lock_wait_count + page_lock_wait_count) AS waits FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) WHERE object_id IN (OBJECT_ID(N'conversation_content.interaction_bodies'), OBJECT_ID(N'conversation_content.response_summaries'), OBJECT_ID(N'dbo.copilot_interactions'));"
    $bodies = ($calls | Measure-Object -Property Bodies -Sum).Sum
    $summaries = ($calls | Measure-Object -Property Summaries -Sum).Sum
    $audit = ($calls | Measure-Object -Property Audit -Sum).Sum
    return [pscustomobject]@{
        Retention = $Retention; Calls = $calls.Count; Bodies = $bodies; Summaries = $summaries; Audit = $audit
        Seconds = [Math]::Round($total.Elapsed.TotalSeconds, 2)
        RowsPerSec = [Math]::Round(($bodies + $summaries + $audit) / [Math]::Max(0.001, $total.Elapsed.TotalSeconds), 0)
        MaxCallMs = [Math]::Round(($calls | Measure-Object -Property Ms -Maximum).Maximum, 0)
        LogMB = [Math]::Round(($log1 - $log0) / 1MB, 1)
        LogPerBodyAndSummary = [Math]::Round(($log1 - $log0) / [Math]::Max(1, $bodies + $summaries), 0)
        Escalations = [int64]$ops1.Rows[0].esc - [int64]$ops0.Rows[0].esc
        LockWaits = [int64]$ops1.Rows[0].waits - [int64]$ops0.Rows[0].waits
    }
}
if ('M6' -in $Measurements) {
    Log "M6: expiry"
    # A year of synthetic access-audit rows (the audit leg of the maintenance stage).
    Invoke-NonQuery $conn @"
IF NOT EXISTS (SELECT 1 FROM conversation_content.read_audit WHERE case_reference = N'bench audit seed')
INSERT conversation_content.read_audit (requested_utc, access_path, original_login, database_user, asserted_user_upn, asserted_user_object_id,
    client_app, client_host, reason_code, case_reference, scope_user_id, scope_from_utc, scope_to_utc, kinds, max_rows,
    materialized_utc, rows_materialized, content_items_materialized)
SELECT DATEADD(MINUTE, -n.n * 10, SYSUTCDATETIME()), 2, N'CONTOSO\portal', N'portal',
    N'auditor@contoso.com', '00000000-0000-0000-0000-000000000000', N'Contoso portal', N'web', 1, N'bench audit seed', n.n % 1000,
    DATEADD(DAY, -7, SYSUTCDATETIME()), SYSUTCDATETIME(), 7, 200, DATEADD(MINUTE, -n.n * 10, SYSUTCDATETIME()), 200, 400
FROM bench.n n WHERE n.n <= 60000;
"@
    $dailyIngest = [int64](Invoke-Scalar $conn "SELECT COUNT_BIG(*) FROM conversation_content.interaction_bodies WHERE created_utc >= DATEADD(DAY, -2, CAST(CAST(GETUTCDATE() AS date) AS datetime)) AND created_utc < DATEADD(DAY, -1, CAST(CAST(GETUTCDATE() AS date) AS datetime))")
    $m6 = @()
    # Day 1: alone. Day 2: with a concurrent capture writer (500-pair chunks, bodies in TVPs of 1,000, summaries of 500).
    $m6 += (Invoke-ExpiryDay ($RetentionDays - 1) 365) | Add-Member -NotePropertyName Load -NotePropertyValue 'alone' -PassThru
    $state = [hashtable]::Synchronized(@{ Stop = $false })
    $captureSql = "DECLARE @i int, @c int, @n int; EXEC bench.simulate_capture @pairs = 500, @capture = 1, @tvp_rows = 1000, @insert_ms = @i OUTPUT, @capture_ms = @c OUTPUT, @captured = @n OUTPUT;"
    $monitor = Start-Worker $monitorScript @($cs, $state)
    $writer = Start-Worker $writerScript @($cs, $state, $captureSql, 0)
    Start-Sleep -Seconds 5
    $tExp0 = [DateTime]::UtcNow
    $m6 += (Invoke-ExpiryDay ($RetentionDays - 2) 365) | Add-Member -NotePropertyName Load -NotePropertyValue 'with concurrent capture' -PassThru
    $tExp1 = [DateTime]::UtcNow
    Start-Sleep -Seconds 5
    $state.Stop = $true
    $wSamples = Receive-Job $writer -Wait -AutoRemoveJob
    $waits = Receive-Job $monitor -Wait -AutoRemoveJob
    $raw.m6 = @{ runs = $m6; writer_before = (Format-Latency $wSamples ([datetime]::MinValue) $tExp0); writer_during = (Format-Latency $wSamples $tExp0 $tExp1); waits = $waits }; Save-Raw
    Write-Report "## M6 - expiry (shipped expire_content: one oldest-first batch of 2,000 per table per call, then expire_access_audit (365 days), called until neither has more_remaining)`n"
    Write-Report ("One day of content here is {0:N0} bodies (the daily ingest of this fixture).`n" -f $dailyIngest)
    Write-Report "| Load | Retention | Calls | Bodies | Summaries | Audit rows | Seconds | Rows/s | Longest call ms | Log MB (file) | Log bytes per body+summary | Lock escalations | Row/page lock waits |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|---|---|---|"
    foreach ($r in $m6) { Write-Report ("| {0} | {1} | {2} | {3:N0} | {4:N0} | {5:N0} | {6:N1} | {7:N0} | {8:N0} | {9:N1} | {10:N0} | {11} | {12} |" -f $r.Load, $r.Retention, $r.Calls, $r.Bodies, $r.Summaries, $r.Audit, $r.Seconds, $r.RowsPerSec, $r.MaxCallMs, $r.LogMB, $r.LogPerBodyAndSummary, $r.Escalations, $r.LockWaits) }
    Write-Report ""
    Write-Report ("Concurrent capture chunks (500 pairs, then capture): before expiry {0}; during expiry {1}." -f $raw.m6.writer_before, $raw.m6.writer_during)
    Write-Report ("Lock waits seen by the monitor: {0}`n" -f $(if ($waits.Count) { (($waits.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 6 | ForEach-Object { "$($_.Name) max $($_.Value) ms" }) -join '; ') } else { 'none' }))
}

# ------------------------------------------------------------------------------------------------
# F12 - expiry statement shapes (design review F12): the previous unordered DELETE TOP (n) against the shipped
# oldest-first batch keyed on the created_utc index, at 1,000 / 2,000 / 4,000 / 5,000 rows. Locks held and
# escalation, plan, log per batch, log space and reuse, and time per batch alone and with a concurrent
# capture writer. Then the previous shape's expiry day (M6 measures the shipped procedure's), the
# cost of a call with nothing to expire, and a back-filled tail (old rows that arrived late, so new ids).
# ------------------------------------------------------------------------------------------------
$expireUnorderedSql = $expireSql.Replace('conversation_content.expire_content', 'bench.expire_content_unordered')
$f12Shapes = [ordered]@{
    'previous (unordered TOP)' = "DELETE TOP (@n) FROM conversation_content.interaction_bodies WHERE created_utc < @cutoff OPTION (RECOMPILE);"
    'shipped (oldest first)'   = "WITH oldest AS (SELECT TOP (@n) interaction_id FROM conversation_content.interaction_bodies WHERE created_utc < @cutoff ORDER BY created_utc, interaction_id) DELETE FROM oldest OPTION (RECOMPILE);"
}
function Get-F12BatchSql([string]$Shape, [switch]$Rollback) {
    return "BEGIN TRANSACTION; $Shape DECLARE @deleted int = @@ROWCOUNT; SELECT @deleted AS deleted, (SELECT SUM(dt.database_transaction_log_bytes_used) FROM sys.dm_tran_database_transactions dt JOIN sys.dm_tran_current_transaction ct ON ct.transaction_id = dt.transaction_id WHERE dt.database_id = DB_ID()) AS log_bytes; $(if ($Rollback) { 'ROLLBACK;' } else { 'COMMIT;' })"
}
# The locks the DELETE holds when it finishes (inside a transaction that is then rolled back).
$f12LockSql = @"
SELECT l.resource_type, l.request_mode,
       COALESCE(i.name, OBJECT_NAME(CONVERT(int, CASE WHEN l.resource_type = N'OBJECT' THEN l.resource_associated_entity_id END)), N'') AS what, COUNT_BIG(*) AS locks
FROM sys.dm_tran_locks l
LEFT JOIN sys.partitions p ON l.resource_type IN (N'KEY', N'PAGE', N'RID', N'HOBT') AND p.hobt_id = l.resource_associated_entity_id
LEFT JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
WHERE l.request_session_id = @@SPID AND l.resource_database_id = DB_ID() AND l.resource_type NOT IN (N'DATABASE', N'METADATA')
GROUP BY l.resource_type, l.request_mode, COALESCE(i.name, OBJECT_NAME(CONVERT(int, CASE WHEN l.resource_type = N'OBJECT' THEN l.resource_associated_entity_id END)), N'');
"@
function Get-F12Locks([string]$Shape, [datetime]$Cutoff, [int]$N) {
    $t = Invoke-Rows $conn ("BEGIN TRANSACTION; $Shape " + $f12LockSql + " ROLLBACK;") @{ n = $N; cutoff = $Cutoff }
    $parts = @(); $escalated = $false
    foreach ($row in ($t.Rows | Sort-Object resource_type, request_mode, what)) {
        $what = ([string]$row.what) -replace '^IX_conversation_content_interaction_bodies_', 'IX_' -replace '^PK_conversation_content_interaction_bodies$', 'PK'
        $parts += "{0} {1} {2}: {3:N0}" -f $row.resource_type, $row.request_mode, $what, [int64]$row.locks
        if ($row.resource_type -in @('OBJECT', 'HOBT') -and $row.request_mode -eq 'X') { $escalated = $true }
    }
    return [pscustomobject]@{ Text = ($parts -join '; '); Escalated = $escalated }
}
function Get-Escalations {
    $t = Invoke-Rows $conn "SELECT ISNULL(SUM(index_lock_promotion_attempt_count), 0) AS attempts, ISNULL(SUM(index_lock_promotion_count), 0) AS promotions FROM sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID(N'conversation_content.interaction_bodies'), NULL, NULL);"
    return [pscustomobject]@{ Attempts = [int64]$t.Rows[0].attempts; Promotions = [int64]$t.Rows[0].promotions }
}
function Get-LogState([string]$Label) {
    $t = Invoke-Rows $conn @"
SELECT CAST(ls.total_log_size_in_bytes / 1048576.0 AS decimal(12, 1)) AS size_mb, CAST(ls.used_log_space_in_bytes / 1048576.0 AS decimal(12, 1)) AS used_mb,
       d.log_reuse_wait_desc AS reuse_wait, d.recovery_model_desc AS recovery, d.is_accelerated_database_recovery_on AS adr,
       (SELECT CAST(SUM(persistent_version_store_size_kb) / 1024.0 AS decimal(12, 1)) FROM sys.dm_tran_persistent_version_store_stats WHERE database_id = DB_ID()) AS pvs_mb
FROM sys.dm_db_log_space_usage ls CROSS JOIN sys.databases d WHERE d.database_id = DB_ID();
"@
    $r = $t.Rows[0]
    return [pscustomobject]@{ Point = $Label; LogSizeMB = $r.size_mb; LogUsedMB = $r.used_mb; ReuseWait = $r.reuse_wait; Recovery = $r.recovery; Adr = $r.adr; PvsMB = $(if ($r.pvs_mb -is [DBNull]) { $null } else { $r.pvs_mb }) }
}
function Invoke-F12Batches([string]$ShapeName, [int]$N, [datetime]$Cutoff, [int]$Batches, [string]$Load) {
    $shape = $f12Shapes[$ShapeName]
    $e0 = Get-Escalations
    $locks = $null; $plan = $null
    if ($Load -eq 'alone') {
        $locks = Get-F12Locks $shape $Cutoff $N
        $plan = (Measure-Command2 $conn (Get-F12BatchSql $shape -Rollback) @{ n = $N; cutoff = $Cutoff } -Plan -PlanMarker 'DELETE').Plan
    }
    $samples = @(); $logs = @(); $deleted = @()
    $t0 = [DateTime]::UtcNow
    for ($k = 1; $k -le $Batches; $k++) {
        $s = Measure-Command2 $conn (Get-F12BatchSql $shape) @{ n = $N; cutoff = $Cutoff } -LastRow
        $samples += $s
        $deleted += [int]$s.LastRow.deleted
        $logs += $(if ($s.LastRow.log_bytes -is [DBNull]) { 0 } else { [int64]$s.LastRow.log_bytes })
    }
    $t1 = [DateTime]::UtcNow
    $e1 = Get-Escalations
    $sum = Get-Summary $samples
    $medDeleted = Get-Median $deleted
    return [pscustomobject]@{
        Shape = $ShapeName; Batch = $N; Load = $Load; Batches = $Batches; Deleted = [int]$medDeleted
        Locks = $(if ($locks) { $locks.Text } else { '' }); EscalatedInLockRun = $(if ($locks) { $locks.Escalated } else { $null })
        EscalationAttempts = $e1.Attempts - $e0.Attempts; Escalations = $e1.Promotions - $e0.Promotions
        Reads = $sum.Reads; Ms = $sum.ElapsedMs; MaxMs = $sum.MaxMs; Cpu = $sum.CpuMs
        LogKB = [Math]::Round((Get-Median $logs) / 1KB, 0); LogPerRow = [Math]::Round((Get-Median $logs) / [Math]::Max(1, $medDeleted), 0)
        Plan = $plan; From = $t0; To = $t1; Writer = ''
    }
}

if ('F12' -in $Measurements) {
    Log "F12: expiry shapes"
    $f12 = @(); $f12Log = @(); $f12Days = @(); $f12Other = @()
    $f12Cutoff = $nowUtc.AddDays(-[Math]::Floor($RetentionDays / 2))
    $f12Backlog = [int64](Invoke-Scalar $conn "SELECT COUNT_BIG(*) FROM conversation_content.interaction_bodies WHERE created_utc < @c" @{ c = $f12Cutoff })
    Invoke-NonQuery $conn "CHECKPOINT;"
    $f12Log += Get-LogState 'start (after CHECKPOINT)'

    # The previous (unordered) shape's expiry day, alone (compare with M6's shipped procedure).
    $f12Days += (Invoke-ExpiryDay ($RetentionDays - 3) 365 $expireUnorderedSql) | Add-Member -NotePropertyName Load -NotePropertyValue 'previous unordered shape, alone' -PassThru

    # Nothing to expire: the call every importer cycle makes once the backlog is gone.
    foreach ($name in $f12Shapes.Keys) {
        $s = Measure-Repeated $conn (Get-F12BatchSql $f12Shapes[$name] -Rollback) @{ n = 2000; cutoff = $nowUtc.AddDays(-3650) } 'DELETE'
        $f12Other += [pscustomobject]@{ Case = 'nothing to expire (cutoff older than all content), batch 2,000'; Shape = $name; Deleted = 0; Reads = $s.Reads; Ms = $s.ElapsedMs; Cpu = $s.CpuMs; Plan = $s.Plan }
    }

    foreach ($n in @(1000, 2000, 4000, 5000)) {
        foreach ($name in $f12Shapes.Keys) {
            $r = Invoke-F12Batches $name $n $f12Cutoff 4 'alone'
            $f12 += $r
            Log ("  {0} x {1} alone: {2:N0} reads, {3:N1} ms, log {4:N0} KB, escalations {5}" -f $name, $n, $r.Reads, $r.Ms, $r.LogKB, $r.Escalations)
        }
    }
    $f12Log += Get-LogState 'after the batches alone'

    # With a concurrent capture writer (500-pair chunks, bodies in TVPs of 1,000, summaries in TVPs of 500).
    $state = [hashtable]::Synchronized(@{ Stop = $false })
    $captureSql = "DECLARE @i int, @c int, @n int; EXEC bench.simulate_capture @pairs = 500, @capture = 1, @tvp_rows = 1000, @insert_ms = @i OUTPUT, @capture_ms = @c OUTPUT, @captured = @n OUTPUT;"
    $monitor = Start-Worker $monitorScript @($cs, $state)
    $writer = Start-Worker $writerScript @($cs, $state, $captureSql, 0)
    Start-Sleep -Seconds 5
    $tBase0 = [DateTime]::UtcNow.AddSeconds(-5)
    $concurrent = @()
    foreach ($n in @(1000, 2000, 4000, 5000)) {
        foreach ($name in $f12Shapes.Keys) {
            $concurrent += Invoke-F12Batches $name $n $f12Cutoff 4 'with concurrent capture'
            Start-Sleep -Milliseconds 1500
        }
    }
    $tDay0 = [DateTime]::UtcNow
    $f12Days += (Invoke-ExpiryDay ($RetentionDays - 4) 365 $expireUnorderedSql) | Add-Member -NotePropertyName Load -NotePropertyValue 'previous unordered shape, with concurrent capture' -PassThru
    $tDay1 = [DateTime]::UtcNow
    Start-Sleep -Seconds 3
    $state.Stop = $true
    $wSamples = Receive-Job $writer -Wait -AutoRemoveJob
    $waits = Receive-Job $monitor -Wait -AutoRemoveJob
    foreach ($r in $concurrent) { $r.Writer = Format-Latency $wSamples $r.From $r.To.AddSeconds(1) }
    $f12 += $concurrent
    $f12Log += Get-LogState 'after the batches with concurrent capture'
    Invoke-NonQuery $conn "CHECKPOINT;"
    $f12Log += Get-LogState 'after CHECKPOINT'

    # A back-filled tail: 10,000 bodies whose interactions arrived late (new, high ids) but were created a day
    # before the oldest content. The cutoff selects only them, so the unordered shape must find them.
    $bf = Invoke-Rows $conn @"
DECLARE @oldest datetime = (SELECT MIN(created_utc) FROM conversation_content.interaction_bodies);
DECLARE @slots int = (SELECT COUNT(*) FROM bench.body_pool WHERE kind = 1);
DECLARE @ref nvarchar(450) = LOWER(CONVERT(nvarchar(36), NEWID()));
INSERT dbo.copilot_interaction_sessions (session_ref, user_id) VALUES (@ref, 1);
DECLARE @session int = SCOPE_IDENTITY();
DECLARE @new TABLE (id bigint PRIMARY KEY, interaction_type_id int, created_utc datetime);
INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, request_id, interaction_type_id, app_class_id,
  conversation_type_id, locale_id, device_id, created_utc, body_char_count, body_word_count, attachment_count, link_count,
  mention_count, context_count, response_latency_ms, sentiment_score, language_id)
OUTPUT inserted.id, inserted.interaction_type_id, inserted.created_utc INTO @new (id, interaction_type_id, created_utc)
SELECT CONVERT(nvarchar(200), NEWID()), @session, 1, CONVERT(nvarchar(200), p.n), t.type_id, 1, 2, 1, 1,
  DATEADD(SECOND, -p.n, DATEADD(DAY, -1, @oldest)), 400, 70, 0, 0, 0, 0, CASE WHEN t.type_id = 2 THEN 5000 END,
  CASE WHEN t.type_id = 1 THEN 0.5 END, CASE WHEN t.type_id = 1 THEN 1 END
FROM bench.n p CROSS JOIN (VALUES (1), (2)) t(type_id) WHERE p.n <= 5000;
INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body)
SELECT n.id, n.created_utc, n.interaction_type_id, bp.content_format, bp.char_count, bp.body
FROM @new n JOIN bench.body_pool bp ON bp.kind = n.interaction_type_id AND bp.slot = n.id % @slots;
SELECT @oldest AS oldest, @session AS session_id;
"@
    $bfCutoff = [datetime]$bf.Rows[0].oldest; $bfSession = [int]$bf.Rows[0].session_id
    foreach ($statsState in @('statistics as left by the inserts', 'after UPDATE STATISTICS')) {
        if ($statsState -like 'after*') { Invoke-NonQuery $conn "UPDATE STATISTICS conversation_content.interaction_bodies;" }
        foreach ($name in $f12Shapes.Keys) {
            $s = Measure-Repeated $conn (Get-F12BatchSql $f12Shapes[$name] -Rollback) @{ n = 2000; cutoff = $bfCutoff } 'DELETE' -Runs 3
            $f12Other += [pscustomobject]@{ Case = "back-filled tail: 10,000 old bodies with the newest ids, batch 2,000 ($statsState)"; Shape = $name; Deleted = 2000; Reads = $s.Reads; Ms = $s.ElapsedMs; Cpu = $s.CpuMs; Plan = $s.Plan }
        }
    }
    do { $gone = [int](Invoke-Scalar $conn "DELETE TOP (5000) FROM dbo.copilot_interactions WHERE session_id = @s; SELECT @@ROWCOUNT;" @{ s = $bfSession }) } while ($gone -gt 0)
    Invoke-NonQuery $conn "DELETE dbo.copilot_interaction_sessions WHERE id = @s; CHECKPOINT;" @{ s = $bfSession }

    $raw.f12 = @{ batches = $f12; log = $f12Log; days = $f12Days; other = $f12Other; backlog = $f12Backlog; writer_day = (Format-Latency $wSamples $tDay0 $tDay1); waits = $waits }; Save-Raw
    Write-Report "## F12 - expiry statement shapes: the previous unordered DELETE TOP (n) vs the shipped oldest-first batch (interaction_bodies)`n"
    Write-Report ("Cutoff {0:yyyy-MM-dd HH:mm} ({1:N0} bodies older than it at the start). 4 committed batches per row (median); locks from one extra run in a rolled-back transaction, read at the end of the statement; escalation from sys.dm_db_index_operational_stats (attempts / promotions) over the row's runs.`n" -f $f12Cutoff, $f12Backlog)
    Write-Report "| Shape | Batch | Load | Deleted | Locks held at end of statement | Escalation attempts / escalations | Reads | ms median (max) | CPU ms | Log KB per batch | Log bytes per row | Concurrent writer in the window | Plan |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|---|---|---|"
    foreach ($r in $f12) { Write-Report ("| {0} | {1:N0} | {2} | {3:N0} | {4} | {5} / {6} | {7:N0} | {8:N1} ({9:N0}) | {10:N0} | {11:N0} | {12:N0} | {13} | {14} |" -f $r.Shape, $r.Batch, $r.Load, $r.Deleted, $r.Locks, $r.EscalationAttempts, $r.Escalations, $r.Reads, $r.Ms, $r.MaxMs, $r.Cpu, $r.LogKB, $r.LogPerRow, $r.Writer, $r.Plan) }
    Write-Report ""
    Write-Report "| Case | Shape | Reads | ms | CPU ms | Plan |"
    Write-Report "|---|---|---|---|---|---|"
    foreach ($r in $f12Other) { Write-Report ("| {0} | {1} | {2:N0} | {3:N1} | {4:N0} | {5} |" -f $r.Case, $r.Shape, $r.Reads, $r.Ms, $r.Cpu, $r.Plan) }
    Write-Report ""
    Write-Report "Expiry day with the previous unordered shape (bench.expire_content_unordered: one unordered DELETE TOP (2,000) per table per call, called until more_remaining = 0; compare with M6, which runs the shipped procedure):`n"
    Write-Report "| Load | Retention | Calls | Bodies | Summaries | Audit rows | Seconds | Rows/s | Longest call ms | Log MB (file) | Log bytes per body+summary | Lock escalations | Row/page lock waits |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|---|---|---|"
    foreach ($r in $f12Days) { Write-Report ("| {0} | {1} | {2} | {3:N0} | {4:N0} | {5:N0} | {6:N1} | {7:N0} | {8:N0} | {9:N1} | {10:N0} | {11} | {12} |" -f $r.Load, $r.Retention, $r.Calls, $r.Bodies, $r.Summaries, $r.Audit, $r.Seconds, $r.RowsPerSec, $r.MaxCallMs, $r.LogMB, $r.LogPerBodyAndSummary, $r.Escalations, $r.LockWaits) }
    Write-Report ""
    Write-Report ("Concurrent capture chunks while the unordered expiry day ran: {0}. Lock waits seen by the monitor: {1}`n" -f $raw.f12.writer_day, $(if ($waits.Count) { (($waits.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 6 | ForEach-Object { "$($_.Name) max $($_.Value) ms" }) -join '; ') } else { 'none' }))
    Write-Report "| Log space | Size MB | Used MB | log_reuse_wait_desc | Recovery | ADR | Version store MB |"
    Write-Report "|---|---|---|---|---|---|---|"
    foreach ($r in $f12Log) { Write-Report ("| {0} | {1} | {2} | {3} | {4} | {5} | {6} |" -f $r.Point, $r.LogSizeMB, $r.LogUsedMB, $r.ReuseWait, $r.Recovery, $r.Adr, $r.PvsMB) }
    Write-Report ""
}

# ------------------------------------------------------------------------------------------------
# M1 - importer throughput: TVP capture calls from the client, and .NET gzip.
# ------------------------------------------------------------------------------------------------
if ('M1' -in $Measurements) {
    Log "M1: gzip and TVP"
    # Synthetic texts with the fixture's length distribution, built from its own word list.
    $words = @((Invoke-Rows $conn "SELECT w FROM bench.words ORDER BY id").Rows | ForEach-Object { $_.w })
    $rng = New-Object System.Random 42
    function New-Text([double]$Mu, [double]$Sigma, [int]$Min, [int]$Max) {
        $u1 = 1.0 - $rng.NextDouble(); $u2 = $rng.NextDouble()
        $len = [Math]::Exp($Mu + $Sigma * [Math]::Sqrt(-2 * [Math]::Log($u1)) * [Math]::Cos(2 * [Math]::PI * $u2))
        $len = [int][Math]::Min($Max, [Math]::Max($Min, $len))
        $sb = New-Object System.Text.StringBuilder
        while ($sb.Length -lt $len) { [void]$sb.Append($words[[int][Math]::Floor([Math]::Pow(2000, $rng.NextDouble())) - 1]).Append(' ') }
        return $sb.ToString(0, $len)
    }
    # gzip is timed in compiled C#, as the importer runs it: a PowerShell loop would time the interpreter.
    $gzipSource = @'
using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
public static class CcbGzip
{
    public static byte[] Compress(string text, CompressionLevel level)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(text);
        using (var ms = new MemoryStream(bytes.Length / 3 + 64))
        {
            using (var gz = new GZipStream(ms, level, true)) { gz.Write(bytes, 0, bytes.Length); }
            return ms.ToArray();
        }
    }
    public static long CompressAll(string[] texts, CompressionLevel level, int threads, out double elapsedMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long total = 0;
        if (threads <= 1)
        {
            foreach (var t in texts) total += Compress(t, level).Length;
        }
        else
        {
            var lengths = new long[texts.Length];
            Parallel.For(0, texts.Length, new ParallelOptions { MaxDegreeOfParallelism = threads }, i => { lengths[i] = Compress(texts[i], level).Length; });
            foreach (var l in lengths) total += l;
        }
        sw.Stop();
        elapsedMs = sw.Elapsed.TotalMilliseconds;
        return total;
    }
}
'@
    if (-not ('CcbGzip' -as [type])) { Add-Type -TypeDefinition $gzipSource -Language CSharp }
    function Compress-Utf16([string]$Text, [System.IO.Compression.CompressionLevel]$Level) { return , [CcbGzip]::Compress($Text, $Level) }
    $texts = @(); foreach ($k in 1..2000) { $texts += New-Text 5.01 1.40 8 16000; $texts += New-Text 7.30 1.02 40 40000 }
    $textArray = [string[]]$texts
    $inputBytes = ($texts | ForEach-Object { 2 * $_.Length } | Measure-Object -Sum).Sum
    $gzThreads = [Math]::Min(4, [Environment]::ProcessorCount)
    function Measure-Gzip([string]$Runtime, [string]$Level, [int]$Threads, [double[]]$Ms, [long]$Out) {
        $m = Get-Median $Ms
        return [pscustomobject]@{ Runtime = $Runtime; Level = $Level; Threads = $Threads; Texts = $texts.Count; InputMB = [Math]::Round($inputBytes / 1MB, 1); OutputMB = [Math]::Round($Out / 1MB, 2); Ratio = [Math]::Round($Out / $inputBytes, 3); MBps = [Math]::Round(($inputBytes / 1MB) / ($m / 1000), 1); MBpsPerThread = [Math]::Round(($inputBytes / 1MB) / ($m / 1000) / $Threads, 1); MsPer1000 = [Math]::Round($m / $texts.Count * 1000, 1) }
    }
    $gzip = @()
    $runtimeName = [System.Runtime.InteropServices.RuntimeInformation]::FrameworkDescription
    foreach ($level in @([System.IO.Compression.CompressionLevel]::Optimal, [System.IO.Compression.CompressionLevel]::Fastest)) {
        foreach ($threads in @(1, $gzThreads)) {
            $samples = @(); $out = 0
            foreach ($k in 0..3) { $ms = 0.0; $out = [CcbGzip]::CompressAll($textArray, $level, $threads, [ref]$ms); if ($k -gt 0) { $samples += $ms } }
            $gzip += Measure-Gzip $runtimeName "$level" $threads $samples $out
        }
    }
    # The importer runs on .NET Framework 4.8, whose zlib differs from modern .NET's: time it there too.
    $netfx = Get-Command powershell.exe -ErrorAction SilentlyContinue
    if ($netfx) {
        $textsFile = Join-Path $artifactRoot "m1-texts-$stamp.txt"
        [System.IO.File]::WriteAllLines($textsFile, $textArray)
        try {
            $fx = & $netfx.Source -NoProfile -NonInteractive -Command {
                param($Source, $Path, $Threads)
                Add-Type -TypeDefinition $Source -Language CSharp
                $t = [System.IO.File]::ReadAllLines($Path)
                foreach ($level in @([System.IO.Compression.CompressionLevel]::Optimal, [System.IO.Compression.CompressionLevel]::Fastest)) {
                    foreach ($th in @(1, $Threads)) {
                        $samples = @(); $out = 0
                        foreach ($k in 0..3) { $ms = 0.0; $out = [CcbGzip]::CompressAll($t, $level, $th, [ref]$ms); if ($k -gt 0) { $samples += $ms } }
                        [pscustomobject]@{ Runtime = [System.Runtime.InteropServices.RuntimeInformation]::FrameworkDescription; Level = "$level"; Threads = $th; Out = $out; Samples = ($samples -join ';') }
                    }
                }
            } -args $gzipSource, $textsFile, $gzThreads
            foreach ($r in @($fx)) {
                $gzip += Measure-Gzip ([string]$r.Runtime) ([string]$r.Level) ([int]$r.Threads) ([double[]](([string]$r.Samples) -split ';')) ([long]$r.Out)
            }
        }
        catch { Log "  .NET Framework gzip run failed: $($_.Exception.Message)" }
        finally { Remove-Item $textsFile -ErrorAction SilentlyContinue }
    }
    # The server must read what .NET writes.
    $probe = Compress-Utf16 $texts[1] ([System.IO.Compression.CompressionLevel]::Optimal)
    $roundTrip = [string](Invoke-Scalar $conn "SELECT CAST(DECOMPRESS(@b) AS nvarchar(max));" @{ b = $probe })
    $roundTripOk = $roundTrip -eq $texts[1]

    # TVP calls: EF6-style row-by-row save of N interactions (the importer's existing cost), then the capture call.
    $tvp = @()
    $sessionRow = Invoke-Rows $conn "SELECT TOP (1) id, user_id FROM dbo.copilot_interaction_sessions ORDER BY id DESC"
    $sid = [int]$sessionRow.Rows[0].id; $uid = [int]$sessionRow.Rows[0].user_id
    $efInsert = "INSERT [dbo].[copilot_interactions]([graph_interaction_id], [session_id], [user_id], [request_id], [interaction_type_id], [app_class_id], [conversation_type_id], [locale_id], [device_id], [created_utc], [body_char_count], [body_word_count], [attachment_count], [link_count], [mention_count], [context_count], [response_latency_ms], [sentiment_score], [language_id]) VALUES (@0, @1, @2, @3, @4, 1, 2, 1, 1, @5, @6, 10, 0, 0, 0, 0, NULL, NULL, 1); SELECT [id] FROM [dbo].[copilot_interactions] WHERE @@ROWCOUNT > 0 AND [id] = scope_identity()"
    foreach ($size in @(500, 1000, 2000)) {
        $efMs = @(); $capMs = @(); $gzMs = @(); $logs = @()
        foreach ($k in 0..5) {
            # EF6 SaveChanges: one INSERT round trip per entity, inside one transaction.
            $ids = New-Object System.Collections.Generic.List[long]
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $tran = $conn.BeginTransaction()
            $cmd = $conn.CreateCommand(); $cmd.Transaction = $tran; $cmd.CommandText = $efInsert
            $p0 = $cmd.Parameters.Add("@0", [System.Data.SqlDbType]::NVarChar, 200); $p1 = $cmd.Parameters.Add("@1", [System.Data.SqlDbType]::Int); $p2 = $cmd.Parameters.Add("@2", [System.Data.SqlDbType]::Int)
            $p3 = $cmd.Parameters.Add("@3", [System.Data.SqlDbType]::NVarChar, 200); $p4 = $cmd.Parameters.Add("@4", [System.Data.SqlDbType]::Int); $p5 = $cmd.Parameters.Add("@5", [System.Data.SqlDbType]::DateTime); $p6 = $cmd.Parameters.Add("@6", [System.Data.SqlDbType]::Int)
            for ($j = 0; $j -lt $size; $j++) {
                $p0.Value = [guid]::NewGuid().ToString(); $p1.Value = $sid; $p2.Value = $uid; $p3.Value = "r$k-$j"; $p4.Value = 1 + ($j % 2); $p5.Value = [DateTime]::UtcNow.AddMinutes(-10); $p6.Value = $texts[$j % $texts.Count].Length
                $ids.Add([long]$cmd.ExecuteScalar())
            }
            $tran.Commit(); $sw.Stop()
            $efMs += $sw.Elapsed.TotalMilliseconds
            # gzip for the chunk (compiled, one thread, as the importer would), then one capture call with a TVP of $size rows.
            $chunkTexts = [string[]]@(for ($j = 0; $j -lt $size; $j++) { $texts[$j % $texts.Count] })
            $gzOne = 0.0; $null = [CcbGzip]::CompressAll($chunkTexts, [System.IO.Compression.CompressionLevel]::Optimal, 1, [ref]$gzOne)
            $gzMs += $gzOne
            $dt = New-Object System.Data.DataTable
            [void]$dt.Columns.Add("interaction_id", [long]); [void]$dt.Columns.Add("graph_created_utc", [DateTime]); [void]$dt.Columns.Add("content_format", [byte]); [void]$dt.Columns.Add("char_count", [int]); [void]$dt.Columns.Add("body", [byte[]])
            $created = [DateTime]::UtcNow.AddMinutes(-10)
            for ($j = 0; $j -lt $size; $j++) {
                $text = $chunkTexts[$j]
                [void]$dt.Rows.Add($ids[$j], $created, [byte](1 + ($j % 2)), $text.Length, (Compress-Utf16 $text ([System.IO.Compression.CompressionLevel]::Optimal)))
            }
            $log0 = Get-LogBytesWritten $conn
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $cap = $conn.CreateCommand(); $cap.CommandType = [System.Data.CommandType]::StoredProcedure; $cap.CommandText = "conversation_content.capture_interaction_bodies"; $cap.CommandTimeout = 0
            $tp = $cap.Parameters.AddWithValue("@bodies", $dt); $tp.SqlDbType = [System.Data.SqlDbType]::Structured; $tp.TypeName = "conversation_content.interaction_body_list"
            $outp = $cap.Parameters.Add("@captured", [System.Data.SqlDbType]::Int); $outp.Direction = [System.Data.ParameterDirection]::Output
            [void]$cap.ExecuteNonQuery()
            $sw.Stop()
            $log1 = Get-LogBytesWritten $conn
            if ($k -gt 0) { $capMs += $sw.Elapsed.TotalMilliseconds; $logs += ($log1 - $log0) }
            if ([int]$outp.Value -ne $size) { Log "  warning: captured $($outp.Value) of $size" }
        }
        $ef = Get-Median ($efMs | Select-Object -Skip 1); $cap = Get-Median $capMs; $gz = Get-Median ($gzMs | Select-Object -Skip 1)
        $tvp += [pscustomobject]@{ Batch = $size; EfSaveMs = [Math]::Round($ef, 0); GzipMs = [Math]::Round($gz, 0); CaptureCallMs = [Math]::Round($cap, 0); RowsPerSec = [Math]::Round($size / ($cap / 1000), 0); LogKB = [Math]::Round((Get-Median $logs) / 1KB, 0); Overhead = [Math]::Round(($gz + $cap) / $ef, 3) }
    }
    $raw.m1 = @{ gzip = $gzip; tvp = $tvp; roundtrip = $roundTripOk }; Save-Raw
    Write-Report "## M1 - importer throughput`n"
    Write-Report "gzip (System.IO.Compression.GZipStream over UTF-16LE, compiled C#; $($texts.Count) synthetic texts with the fixture's length distribution; median of 3 warm passes). SQL DECOMPRESS reads .NET output back exactly: **$roundTripOk**.`n"
    Write-Report "| Runtime | Level | Threads | Input MB | Output MB | Ratio | MB/s | MB/s per thread | ms per 1,000 bodies |"
    Write-Report "|---|---|---|---|---|---|---|---|---|"
    foreach ($g in $gzip) { Write-Report ("| {0} | {1} | {2} | {3} | {4} | {5} | {6} | {7} | {8} |" -f $g.Runtime, $g.Level, $g.Threads, $g.InputMB, $g.OutputMB, $g.Ratio, $g.MBps, $g.MBpsPerThread, $g.MsPer1000) }
    Write-Report ""
    Write-Report "Per chunk: the importer's existing EF6 save, emulated as one parameterised INSERT round trip per interaction in one transaction (no change tracking, so faster than real EF6 and the ratio is pessimistic), against what capture adds: gzip of the chunk (compiled, one thread) + one capture_interaction_bodies call with a TVP of the same rows. Local instance: no network latency, which flatters the row-by-row save more than the single TVP call.`n"
    Write-Report "| Bodies | EF6 save ms | gzip ms | capture call ms | capture rows/s | log KB per call | capture / EF6 save |"
    Write-Report "|---|---|---|---|---|---|---|"
    foreach ($t in $tvp) { Write-Report ("| {0} | {1} | {2} | {3} | {4:N0} | {5:N0} | {6:P1} |" -f $t.Batch, $t.EfSaveMs, $t.GzipMs, $t.CaptureCallMs, $t.RowsPerSec, $t.LogKB, $t.Overhead) }
    Write-Report ""
}

# ------------------------------------------------------------------------------------------------
# F14 - byte-budgeted TVP batches with a long-tail body distribution (design review F14): rows/s, MB/s,
# client memory, tempdb, log and the capture plan without column statistics on the TVP.
# ------------------------------------------------------------------------------------------------
function Get-TvpPlanFacts([System.Collections.Generic.List[string]]$Plans) {
    foreach ($planText in $Plans) {
        $xml = [xml]$planText
        $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
        $ns.AddNamespace("p", "http://schemas.microsoft.com/sqlserver/2004/07/showplan")
        foreach ($stmt in $xml.SelectNodes("//p:StmtSimple", $ns)) {
            if ($stmt.GetAttribute("StatementText") -notlike '*INSERT conversation_content.interaction_bodies*') { continue }
            $est = $null; $act = $null
            foreach ($relOp in $stmt.SelectNodes(".//p:RelOp", $ns)) {
                $obj = $relOp.SelectSingleNode("./*/p:Object", $ns)
                if ($obj -and $obj.GetAttribute("Table") -eq '[@bodies]') {
                    $est = [double]$relOp.GetAttribute("EstimateRows")
                    $act = [int64]0
                    foreach ($c in $relOp.SelectNodes("./p:RunTimeInformation/p:RunTimeCountersPerThread", $ns)) { $act += [int64]$c.GetAttribute("ActualRows") }
                    break
                }
            }
            $mg = $stmt.SelectSingleNode(".//p:QueryPlan/p:MemoryGrantInfo", $ns)
            $warn = @($stmt.SelectNodes(".//p:Warnings/*", $ns) | ForEach-Object { $_.LocalName } | Sort-Object -Unique)
            $list = New-Object System.Collections.Generic.List[string]; $list.Add($planText)
            return [pscustomobject]@{
                EstimateRows = $est; ActualRows = $act
                GrantKB = $(if ($mg) { [int64]("0" + $mg.GetAttribute("GrantedMemory")) } else { 0 })
                UsedKB = $(if ($mg) { [int64]("0" + $mg.GetAttribute("MaxUsedMemory")) } else { 0 })
                Warnings = $(if ($warn.Count) { $warn -join ', ' } else { 'none' })
                Ops = (Get-PlanSummary -Plans $list -Marker 'INSERT conversation_content.interaction_bodies')
            }
        }
    }
    return $null
}

if ('F14' -in $Measurements) {
    Log "F14: byte-budgeted TVP batches"
    # Fresh interactions to capture (the capture procedure only stores bodies for recent prompts and responses).
    Invoke-NonQuery $conn "DECLARE @i int, @c int, @n int; EXEC bench.simulate_capture @pairs = 110000, @capture = 0, @insert_ms = @i OUTPUT, @capture_ms = @c OUTPUT, @captured = @n OUTPUT;"
    $f14Session = [int](Invoke-Scalar $conn "SELECT MAX(id) FROM dbo.copilot_interaction_sessions")
    $f14Ids = New-Object 'System.Collections.Generic.List[long]'
    foreach ($row in (Invoke-Rows $conn "SELECT id FROM dbo.copilot_interactions WHERE session_id = @s ORDER BY id" @{ s = $f14Session }).Rows) { $f14Ids.Add([long]$row.id) }
    # Compressed body sizes: 98.9% 0.5-4 KB, 1% 50-200 KB, 0.1% 1-2 MB. Random bytes (gzip output does not compress further).
    $rng14 = New-Object System.Random 14
    function New-BytePool([int]$Count, [int]$Min, [int]$Max) {
        $pool = New-Object 'System.Collections.Generic.List[byte[]]'
        for ($k = 0; $k -lt $Count; $k++) { $b = New-Object byte[] ($rng14.Next($Min, $Max + 1)); $rng14.NextBytes($b); $pool.Add($b) }
        return , $pool
    }
    $smallPool = New-BytePool 1500 512 4096; $mediumPool = New-BytePool 40 51200 204800; $largePool = New-BytePool 6 1048576 2097152
    $compat = [int](Invoke-Scalar $conn "SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()")
    $hostProc = [System.Diagnostics.Process]::GetCurrentProcess()
    $next = 0
    $f14 = @(); $f14Plans = @()
    function Invoke-TvpBudget([int]$BudgetMb, [switch]$Plan, [string]$Proc = "conversation_content.capture_interaction_bodies") {
        [GC]::Collect(); [GC]::WaitForPendingFinalizers(); [GC]::Collect()
        $hostProc.Refresh(); $priv0 = $hostProc.PrivateMemorySize64
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $dt = New-Object System.Data.DataTable
        [void]$dt.Columns.Add("interaction_id", [long]); [void]$dt.Columns.Add("graph_created_utc", [DateTime]); [void]$dt.Columns.Add("content_format", [byte]); [void]$dt.Columns.Add("char_count", [int]); [void]$dt.Columns.Add("body", [byte[]])
        $created = [DateTime]::UtcNow.AddMinutes(-5)
        $bytes = [int64]0; $budget = [int64]$BudgetMb * 1MB; $big = 0; $largest = 0
        while ($script:next -lt $f14Ids.Count) {
            $roll = $rng14.NextDouble()
            $src = if ($roll -lt 0.001) { $largePool[$rng14.Next($largePool.Count)] } elseif ($roll -lt 0.011) { $mediumPool[$rng14.Next($mediumPool.Count)] } else { $smallPool[$rng14.Next($smallPool.Count)] }
            if ($bytes + $src.Length -gt $budget -and $dt.Rows.Count -gt 0) { break }
            $body = [byte[]]$src.Clone()
            [void]$dt.Rows.Add($f14Ids[$script:next], $created, [byte]1, [int]($body.Length * 3), $body)
            $bytes += $body.Length; $script:next++
            if ($body.Length -ge 51200) { $big++ }
            if ($body.Length -gt $largest) { $largest = $body.Length }
        }
        $sw.Stop(); $buildMs = $sw.Elapsed.TotalMilliseconds
        $hostProc.Refresh(); $priv1 = $hostProc.PrivateMemorySize64
        $sp0 = (Invoke-Rows $conn "SELECT user_objects_alloc_page_count AS u, internal_objects_alloc_page_count AS i FROM sys.dm_db_session_space_usage WHERE session_id = @@SPID").Rows[0]
        $log0 = Get-LogBytesWritten $conn
        if ($Plan) { Invoke-NonQuery $conn "SET STATISTICS XML ON;" }
        $cap = $conn.CreateCommand(); $cap.CommandType = [System.Data.CommandType]::StoredProcedure; $cap.CommandText = $Proc; $cap.CommandTimeout = 0
        $tp = $cap.Parameters.Add("@bodies", [System.Data.SqlDbType]::Structured); $tp.TypeName = "conversation_content.interaction_body_list"; $tp.Value = $dt
        $outp = $cap.Parameters.Add("@captured", [System.Data.SqlDbType]::Int); $outp.Direction = [System.Data.ParameterDirection]::Output
        $plans = New-Object System.Collections.Generic.List[string]
        $reads0 = [int64](Invoke-Scalar $conn "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID")
        $alloc0 = [GC]::GetTotalAllocatedBytes($true)
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $reader = $cap.ExecuteReader()
        do { while ($reader.Read()) { if ($reader.FieldCount -eq 1 -and $reader.GetName(0) -like '*Showplan*') { $plans.Add([string]$reader.GetValue(0)) } } } while ($reader.NextResult())
        $reader.Close()
        $sw.Stop(); $sendMs = $sw.Elapsed.TotalMilliseconds
        $alloc1 = [GC]::GetTotalAllocatedBytes($true)
        $reads1 = [int64](Invoke-Scalar $conn "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID")
        $hostProc.Refresh(); $priv2 = $hostProc.PrivateMemorySize64
        if ($Plan) { Invoke-NonQuery $conn "SET STATISTICS XML OFF;" }
        $log1 = Get-LogBytesWritten $conn
        $sp1 = (Invoke-Rows $conn "SELECT user_objects_alloc_page_count AS u, internal_objects_alloc_page_count AS i FROM sys.dm_db_session_space_usage WHERE session_id = @@SPID").Rows[0]
        $captured = [int]$outp.Value
        $rows = $dt.Rows.Count
        $cap.Dispose(); $dt.Dispose()
        return [pscustomobject]@{
            BudgetMB = $BudgetMb; Rows = $rows; Captured = $captured; Big = $big; LargestKB = [Math]::Round($largest / 1KB, 0); BodyMB = [Math]::Round($bytes / 1MB, 1)
            BuildMs = [Math]::Round($buildMs, 0); SendMs = [Math]::Round($sendMs, 0)
            RowsPerSec = [Math]::Round($rows / [Math]::Max(0.001, $sendMs / 1000), 0); MBps = [Math]::Round(($bytes / 1MB) / [Math]::Max(0.001, $sendMs / 1000), 1)
            ClientBuildMB = [Math]::Round(($priv1 - $priv0) / 1MB, 0); ClientSendMB = [Math]::Round(($priv2 - $priv1) / 1MB, 0); SendAllocMB = [Math]::Round(($alloc1 - $alloc0) / 1MB, 1)
            TempdbUserMB = [Math]::Round(([int64]$sp1.u - [int64]$sp0.u) * 8 / 1024.0, 1); TempdbInternalMB = [Math]::Round(([int64]$sp1.i - [int64]$sp0.i) * 8 / 1024.0, 1)
            LogMB = [Math]::Round(($log1 - $log0) / 1MB, 1); Reads = ($reads1 - $reads0); Plan = $(if ($Plan) { Get-TvpPlanFacts $plans } else { $null })
        }
    }
    foreach ($budgetMb in @(2, 8, 32, 64)) {
        $runs = @()
        foreach ($rep in 1..4) {
            $r = Invoke-TvpBudget $budgetMb -Plan:($rep -eq 4)
            if ($rep -lt 4) { $runs += $r } else { $f14Plans += [pscustomobject]@{ Case = "$budgetMb MB budget (plan compiled by the first call, 2 MB)"; Rows = $r.Rows; Facts = $r.Plan } }
            Log ("  {0} MB budget #{1}: {2:N0} rows, {3:N1} MB, send {4:N0} ms ({5:N1} MB/s)" -f $budgetMb, $rep, $r.Rows, $r.BodyMB, $r.SendMs, $r.MBps)
        }
        $f14 += [pscustomobject]@{
            BudgetMB = $budgetMb; Rows = [int](Get-Median ($runs | ForEach-Object { $_.Rows })); Captured = ($runs | ForEach-Object { "$($_.Captured)/$($_.Rows)" }) -join ' '
            Big = [int](Get-Median ($runs | ForEach-Object { $_.Big })); LargestKB = ($runs | Measure-Object -Property LargestKB -Maximum).Maximum; BodyMB = Get-Median ($runs | ForEach-Object { $_.BodyMB })
            BuildMs = Get-Median ($runs | ForEach-Object { $_.BuildMs }); SendMs = Get-Median ($runs | ForEach-Object { $_.SendMs }); MaxSendMs = ($runs | Measure-Object -Property SendMs -Maximum).Maximum
            RowsPerSec = Get-Median ($runs | ForEach-Object { $_.RowsPerSec }); MBps = Get-Median ($runs | ForEach-Object { $_.MBps })
            ClientBuildMB = Get-Median ($runs | ForEach-Object { $_.ClientBuildMB }); ClientSendMB = Get-Median ($runs | ForEach-Object { $_.ClientSendMB }); SendAllocMB = Get-Median ($runs | ForEach-Object { $_.SendAllocMB })
            TempdbUserMB = Get-Median ($runs | ForEach-Object { $_.TempdbUserMB }); TempdbInternalMB = Get-Median ($runs | ForEach-Object { $_.TempdbInternalMB }); LogMB = Get-Median ($runs | ForEach-Object { $_.LogMB })
            Reads = Get-Median ($runs | ForEach-Object { $_.Reads })
        }
    }
    # The same largest batch with a plan compiled for it (what OPTION (RECOMPILE) on the INSERT would give).
    Invoke-NonQuery $conn "EXEC sp_recompile N'conversation_content.capture_interaction_bodies';"
    $r = Invoke-TvpBudget 64 -Plan
    $f14Plans += [pscustomobject]@{ Case = '64 MB budget after sp_recompile (plan compiled for this call)'; Rows = $r.Rows; Facts = $r.Plan }
    # A/B: the shipped single INSERT against the test-only keys-first candidate. The shipped procedure's plan
    # depends on the batch that compiles it, so it runs twice: a byte-identical copy (bench schema) compiled
    # by a 2 MB call (~550 rows, the importer's chunk size: nested loops + eager spool of the bodies), and the
    # procedure itself compiled by an 8 MB call (~2,000 rows). Batches alternate so machine noise hits all alike.
    $f14Ab = @()
    $copyProc = 'bench.capture_interaction_bodies_shipped_copy'
    $def = [string](Invoke-Scalar $conn "SELECT OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.capture_interaction_bodies'))")
    $hdr = [regex]'(?i)PROCEDURE\s+\[?conversation_content\]?\.\[?capture_interaction_bodies\]?'
    $hasCopy = $false
    if ($hdr.IsMatch($def)) { Invoke-NonQuery $conn ($hdr.Replace($def, "PROCEDURE $copyProc", 1)); $hasCopy = $true }
    if ([int](Invoke-Scalar $conn "SELECT CASE WHEN OBJECT_ID(N'bench.capture_interaction_bodies_keys_first', N'P') IS NULL THEN 0 ELSE 1 END") -eq 1) {
        $abArms = @()
        if ($hasCopy) { $abArms += @{ Label = 'shipped, plan compiled by a 2 MB call'; Proc = $copyProc; WarmMb = 2 } }
        $abArms += @{ Label = 'shipped, plan compiled by an 8 MB call'; Proc = 'conversation_content.capture_interaction_bodies'; WarmMb = 8 }
        $abArms += @{ Label = 'keys-first (TEST-ONLY), plan compiled by an 8 MB call'; Proc = 'bench.capture_interaction_bodies_keys_first'; WarmMb = 8 }
        foreach ($a in $abArms) { Invoke-NonQuery $conn "EXEC sp_recompile @o;" @{ o = $a.Proc }; $null = Invoke-TvpBudget $a.WarmMb -Proc $a.Proc }
        foreach ($budgetMb in @(8, 32)) {
            $abRuns = @{}; foreach ($a in $abArms) { $abRuns[$a.Label] = @() }
            foreach ($rep in 1..3) { foreach ($a in $abArms) { $abRuns[$a.Label] += Invoke-TvpBudget $budgetMb -Proc $a.Proc -Plan:($rep -eq 3) } }
            foreach ($a in $abArms) {
                $runs = $abRuns[$a.Label]
                $f14Ab += [pscustomobject]@{
                    Proc = $a.Label; BudgetMB = $budgetMb; Rows = [int](Get-Median ($runs | ForEach-Object { $_.Rows })); Captured = ($runs | ForEach-Object { "$($_.Captured)/$($_.Rows)" }) -join ' '
                    SendMs = Get-Median ($runs | ForEach-Object { $_.SendMs }); MBps = Get-Median ($runs | ForEach-Object { $_.MBps }); Reads = Get-Median ($runs | ForEach-Object { $_.Reads })
                    TempdbUserMB = Get-Median ($runs | ForEach-Object { $_.TempdbUserMB }); TempdbInternalMB = Get-Median ($runs | ForEach-Object { $_.TempdbInternalMB }); LogMB = Get-Median ($runs | ForEach-Object { $_.LogMB })
                    GrantKB = $(if ($runs[-1].Plan) { $runs[-1].Plan.GrantKB } else { $null })
                    Ops = $(if ($runs[-1].Plan) { $runs[-1].Plan.Ops } else { '' })
                }
                Log ("  A/B {0} MB {1}: send {2:N0} ms, reads {3:N0}, tempdb internal {4:N1} MB" -f $budgetMb, $a.Label, $f14Ab[-1].SendMs, $f14Ab[-1].Reads, $f14Ab[-1].TempdbInternalMB)
            }
        }
    }
    Invoke-NonQuery $conn "DROP PROCEDURE IF EXISTS $copyProc;"
    $hostProc.Refresh(); $peakMb = [Math]::Round($hostProc.PeakWorkingSet64 / 1MB, 0)
    $smallPool = $null; $mediumPool = $null; $largePool = $null; [GC]::Collect()
    do { $gone = [int](Invoke-Scalar $conn "DELETE TOP (5000) FROM dbo.copilot_interactions WHERE session_id = @s; SELECT @@ROWCOUNT;" @{ s = $f14Session }) } while ($gone -gt 0)
    Invoke-NonQuery $conn "DELETE dbo.copilot_interaction_sessions WHERE id = @s; CHECKPOINT;" @{ s = $f14Session }

    $raw.f14 = @{ budgets = $f14; plans = $f14Plans; ab = $f14Ab; compat = $compat; peak_ws_mb = $peakMb }; Save-Raw
    Write-Report "## F14 - byte-budgeted capture TVP batches, long-tail bodies (98.9% 0.5-4 KB, 1% 50-200 KB, 0.1% 1-2 MB compressed)`n"
    Write-Report ("One capture_interaction_bodies call per batch from System.Data.SqlClient (DataTable TVP), median of 3 batches per budget. Database compatibility level {0}. Client figures are this PowerShell process (private bytes; build time is PowerShell, so slower than the importer's C#); tempdb from sys.dm_db_session_space_usage. Peak working set of the process over the whole run: {1:N0} MB.`n" -f $compat, $peakMb)
    Write-Report "| Budget MB | Rows per batch | of which >= 50 KB | Largest KB | Body MB | Captured | Build ms | Send ms median (max) | Rows/s | MB/s | Logical reads | Client private MB: build / send | Allocated during send MB | tempdb user / internal MB | Log MB |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|"
    foreach ($r in $f14) { Write-Report ("| {0} | {1:N0} | {2} | {3:N0} | {4:N1} | {5} | {6:N0} | {7:N0} ({8:N0}) | {9:N0} | {10:N1} | {17:N0} | {11:N0} / {12:N0} | {13:N1} | {14:N1} / {15:N1} | {16:N1} |" -f $r.BudgetMB, $r.Rows, $r.Big, $r.LargestKB, $r.BodyMB, $r.Captured, $r.BuildMs, $r.SendMs, $r.MaxSendMs, $r.RowsPerSec, $r.MBps, $r.ClientBuildMB, $r.ClientSendMB, $r.SendAllocMB, $r.TempdbUserMB, $r.TempdbInternalMB, $r.LogMB, $r.Reads) }
    Write-Report ""
    Write-Report "Capture INSERT plan (actual plan of one call per budget; the TVP has no column statistics):`n"
    Write-Report "| Case | Rows | TVP estimate | TVP actual | Memory grant KB | Max used KB | Warnings | Plan |"
    Write-Report "|---|---|---|---|---|---|---|---|"
    foreach ($p in $f14Plans) { $f = $p.Facts; Write-Report ("| {0} | {1:N0} | {2:N0} | {3:N0} | {4:N0} | {5:N0} | {6} | {7} |" -f $p.Case, $p.Rows, $f.EstimateRows, $f.ActualRows, $f.GrantKB, $f.UsedKB, $f.Warnings, $f.Ops) }
    Write-Report ""
    if ($f14Ab.Count) {
        Write-Report "A/B: the shipped capture_interaction_bodies (one INSERT that de-duplicates against its own target) with the plan a ~550-row call compiles (nested loops with an eager spool of every body, for Halloween protection) and the plan an 8 MB (~2,000-row) call compiles (hash anti-semi-join over a full scan of the created_utc index), against the TEST-ONLY bench.capture_interaction_bodies_keys_first (narrow keys into a table variable with a FORCESEEK de-dup, then the bodies: no spool and no scan whatever the batch). The 2 MB arm runs a byte-identical copy of the shipped procedure so each arm keeps its own cached plan. Batches alternated; median of 3; logical reads from sys.dm_exec_sessions:`n"
        Write-Report "| Arm | Budget MB | Rows per batch | Captured | Send ms | MB/s | Logical reads | Grant KB | tempdb user / internal MB | Log MB | Plan (body INSERT) |"
        Write-Report "|---|---|---|---|---|---|---|---|---|---|---|"
        foreach ($r in $f14Ab) { Write-Report ("| {0} | {1} | {2:N0} | {3} | {4:N0} | {5:N1} | {10:N0} | {11:N0} | {6:N1} / {7:N1} | {8:N1} | {9} |" -f $r.Proc, $r.BudgetMB, $r.Rows, $r.Captured, $r.SendMs, $r.MBps, $r.TempdbUserMB, $r.TempdbInternalMB, $r.LogMB, $r.Ops, $r.Reads, $r.GrantKB) }
        Write-Report ""
    }
}

# ------------------------------------------------------------------------------------------------
# COD - Clean Old Data's copilot_interactions delete as it shipped (one unbatched statement) against the loop
# #968 replaces it with (DELETE TOP (@interactionBatch = 2000) until a short batch), each on its own day of
# history that still holds content, under concurrent capture. The statements are the script's, with a lower
# bound added so that each run covers exactly one day. Destructive: every run deletes and COMMITS its day, so the
# runs go unbatched, batched, batched, unbatched over four consecutive days, and drift on a shared machine
# favours neither. The keyword and classification deletes that precede it in the script are unchanged by #968:
# they run first for the day, unmeasured.
# ------------------------------------------------------------------------------------------------
$codPreludeSql = @"
declare @archiveDateMax datetime
set @archiveDateMax = @cut
delete k from copilot_interaction_keywords k
    inner join copilot_interactions i on i.id = k.interaction_id
    where i.created_utc < @archiveDateMax and i.created_utc >= @fromDay
delete c from dbo.copilot_prompt_classifications c
    inner join dbo.copilot_interactions i on i.id = c.interaction_id
    where i.created_utc < @archiveDateMax and i.created_utc >= @fromDay
"@
# The explicit transactions only let each statement's own log be read; each holds one statement, as autocommit does.
$codUnbatchedSql = @"
declare @archiveDateMax datetime
set @archiveDateMax = @cut
declare @n int, @log bigint
begin transaction
delete from copilot_interactions where created_utc < @archiveDateMax and created_utc >= @fromDay
set @n = @@ROWCOUNT
select @log = isnull(sum(database_transaction_log_bytes_used), 0) from sys.dm_tran_database_transactions where transaction_id = CURRENT_TRANSACTION_ID() and database_id = DB_ID()
commit transaction
select @n as deleted, 1 as statements, @log as log_bytes, @log as max_statement_log_bytes
"@
$codBatchedSql = @"
declare @archiveDateMax datetime
set @archiveDateMax = @cut
declare @interactionBatch int = 2000
declare @interactionsDeleted int
declare @total int = 0, @statements int = 0, @log bigint = 0, @maxLog bigint = 0, @b bigint
set @interactionsDeleted = @interactionBatch
while @interactionsDeleted = @interactionBatch
begin
	begin transaction
	delete top (@interactionBatch) from copilot_interactions where created_utc < @archiveDateMax and created_utc >= @fromDay
	set @interactionsDeleted = @@ROWCOUNT
	select @b = isnull(sum(database_transaction_log_bytes_used), 0) from sys.dm_tran_database_transactions where transaction_id = CURRENT_TRANSACTION_ID() and database_id = DB_ID()
	commit transaction
	set @total += @interactionsDeleted; set @statements += 1; set @log += @b; if @b > @maxLog set @maxLog = @b
end
select @total as deleted, @statements as statements, @log as log_bytes, @maxLog as max_statement_log_bytes
"@
$codEscalationSql = @"
SELECT OBJECT_SCHEMA_NAME(s.object_id) + N'.' + OBJECT_NAME(s.object_id) AS tbl, SUM(s.index_lock_promotion_attempt_count) AS attempts, SUM(s.index_lock_promotion_count) AS escalations
FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) s
WHERE s.object_id IN (OBJECT_ID(N'dbo.copilot_interactions'), OBJECT_ID(N'conversation_content.interaction_bodies'), OBJECT_ID(N'conversation_content.response_summaries'))
GROUP BY s.object_id;
"@
function Get-CodEscalations {
    $map = @{}
    foreach ($row in (Invoke-Rows $conn $codEscalationSql).Rows) { $map[[string]$row.tbl] = @([int64]$row.attempts, [int64]$row.escalations) }
    return $map
}
if ('COD' -in $Measurements) {
    Log "COD: Clean Old Data's interaction delete, unbatched against batched"
    $contentOldest = (Invoke-Rows $conn "SELECT MIN(created_utc) AS lo FROM conversation_content.interaction_bodies").Rows[0].lo
    # Clear of the day M7's Clean Old Data case uses (the oldest content day + 1).
    $codBase = ([datetime]$contentOldest).Date.AddDays(5)
    $codState = [hashtable]::Synchronized(@{ Stop = $false })
    $codCaptureSql = "DECLARE @i int, @c int, @n int; EXEC bench.simulate_capture @pairs = 250, @capture = 1, @tvp_rows = 1000, @insert_ms = @i OUTPUT, @capture_ms = @c OUTPUT, @captured = @n OUTPUT;"
    $codWriter = Start-Worker $writerScript @($cs, $codState, $codCaptureSql, 200)
    $baselineFrom = (Get-Date).ToUniversalTime()
    Start-Sleep -Seconds 15
    $baselineTo = (Get-Date).ToUniversalTime()
    $cod = @()
    $plan = @(@{ Batched = $false; Day = 0 }, @{ Batched = $true; Day = 1 }, @{ Batched = $true; Day = 2 }, @{ Batched = $false; Day = 3 })
    foreach ($step in $plan) {
        $day = $codBase.AddDays($step.Day)
        $p = @{ cut = $day.AddDays(1); fromDay = $day }
        $held = (Invoke-Rows $conn "SELECT (SELECT COUNT(*) FROM dbo.copilot_interactions WHERE created_utc >= @fromDay AND created_utc < @cut) AS interactions, (SELECT COUNT(*) FROM conversation_content.interaction_bodies b JOIN dbo.copilot_interactions i ON i.id = b.interaction_id WHERE i.created_utc >= @fromDay AND i.created_utc < @cut) AS bodies, (SELECT COUNT(*) FROM conversation_content.response_summaries s JOIN dbo.copilot_interactions i ON i.id = s.interaction_id WHERE i.created_utc >= @fromDay AND i.created_utc < @cut) AS summaries" $p).Rows[0]
        Invoke-NonQuery $conn $codPreludeSql $p
        Invoke-NonQuery $conn "CHECKPOINT;"
        $before = Get-CodEscalations
        $codMonitorState = [hashtable]::Synchronized(@{ Stop = $false })
        $codMonitor = Start-Worker $monitorScript @($cs, $codMonitorState)
        Start-Sleep -Milliseconds 500
        $label = if ($step.Batched) { 'batched, TOP (2000)' } else { 'unbatched (as shipped)' }
        Log "  COD: $label, day +$($step.Day) ($([int]$held.interactions) interactions)"
        $from = (Get-Date).ToUniversalTime()
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $t = Invoke-Rows $conn $(if ($step.Batched) { $codBatchedSql } else { $codUnbatchedSql }) $p
        $sw.Stop()
        $to = (Get-Date).ToUniversalTime()
        Start-Sleep -Milliseconds 500
        $codMonitorState.Stop = $true
        $lockWaits = Receive-Job $codMonitor -Wait -AutoRemoveJob
        $after = Get-CodEscalations
        $attempts = 0; $escalations = 0; $escalatedOn = @()
        foreach ($k in $after.Keys) {
            $b0 = if ($before.ContainsKey($k)) { $before[$k] } else { @(0, 0) }
            $da = $after[$k][0] - $b0[0]; $de = $after[$k][1] - $b0[1]
            $attempts += $da; $escalations += $de
            if ($de -gt 0) { $escalatedOn += "$k x$de" }
        }
        $longest = $null
        if ($lockWaits -and $lockWaits.Count) { $longest = $lockWaits.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1 }
        $cod += [pscustomobject]@{
            Run = $label; Batched = $step.Batched; Day = $step.Day; FromUtc = $from.ToString('HH:mm:ss'); ToUtc = $to.ToString('HH:mm:ss'); FromUtcFull = $from; ToUtcFull = $to
            Interactions = [int]$held.interactions; Bodies = [int]$held.bodies; Summaries = [int]$held.summaries
            Deleted = [int]$t.Rows[0].deleted; Statements = [int]$t.Rows[0].statements; Seconds = [Math]::Round($sw.Elapsed.TotalSeconds, 1)
            LogMB = [Math]::Round([int64]$t.Rows[0].log_bytes / 1MB, 1); MaxStatementLogMB = [Math]::Round([int64]$t.Rows[0].max_statement_log_bytes / 1MB, 2)
            EscalationAttempts = $attempts; Escalations = $escalations; EscalatedOn = ($escalatedOn -join ', ')
            LongestLockWaitMs = $(if ($longest) { [int]$longest.Value } else { 0 }); LongestLockWait = $(if ($longest) { ($longest.Name -split '\|')[0..1] -join ' ' } else { 'none' })
        }
    }
    $codState.Stop = $true
    $codSamples = Receive-Job $codWriter -Wait -AutoRemoveJob
    function Format-Overlap($Samples, [datetime]$From, [datetime]$To) {
        $sel = @($Samples | Where-Object { $_.StartUtc -lt $To -and $_.StartUtc.AddMilliseconds($_.Ms) -gt $From })
        if ($sel.Count -eq 0) { return "n=0" }
        $ms = @($sel | ForEach-Object { $_.Ms })
        return ("n={0}, p50={1:N0}, p95={2:N0}, max={3:N0}" -f $sel.Count, (Get-Median $ms), (Get-Percentile $ms 0.95), ($ms | Measure-Object -Maximum).Maximum)
    }
    $codBaseline = Format-Overlap $codSamples $baselineFrom $baselineTo
    foreach ($r in $cod) { $r | Add-Member -NotePropertyName Capture -NotePropertyValue (Format-Overlap $codSamples $r.FromUtcFull $r.ToUtcFull) }
    $raw.cod = @{ runs = @($cod | Select-Object * -ExcludeProperty FromUtcFull, ToUtcFull); baseline = $codBaseline; base_day = $codBase.ToString('yyyy-MM-dd') }; Save-Raw
    Write-Report "## COD - Clean Old Data's interaction delete: unbatched (as shipped) against batched TOP (2000) (#968), under concurrent capture`n"
    Write-Report "One day of history that still holds content per run, deleted and committed (runs in the order unbatched, batched, batched, unbatched over four consecutive days). The statements are the script's with a lower bound added, so each run covers one day; @archiveDateMax is a local variable, as in the script. Log is each statement's own transaction log. Lock escalations are the change in sys.dm_db_index_operational_stats over the run, on copilot_interactions and the two content tables. Concurrent capture: bench.simulate_capture, 250-pair chunks every 200 ms; its latency is over the calls that overlapped the run (baseline, no delete running: $codBaseline ms). Each run starts right after a CHECKPOINT.`n"
    Write-Report "| Run | UTC | Interactions deleted | Content rows (bodies / summaries) | Statements | Seconds | ms per 1,000 rows | Log MB | Largest transaction log MB | Lock escalations (attempts) | Capture latency during the run, ms | Longest lock wait ms (type, resource) |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|---|---|"
    foreach ($r in $cod) {
        Write-Report ("| {0} | {1}-{2} | {3:N0} | {4:N0} / {5:N0} | {6:N0} | {7:N1} | {8:N0} | {9:N1} | {10:N2} | {11} ({12}){13} | {14} | {15:N0} ({16}) |" -f $r.Run, $r.FromUtc, $r.ToUtc, $r.Deleted, $r.Bodies, $r.Summaries, $r.Statements, $r.Seconds, ($r.Seconds * 1000000 / [Math]::Max(1, $r.Deleted)), $r.LogMB, $r.MaxStatementLogMB, $r.Escalations, $r.EscalationAttempts, $(if ($r.EscalatedOn) { ": $($r.EscalatedOn)" } else { '' }), $r.Capture, $r.LongestLockWaitMs, $r.LongestLockWait)
    }
    Write-Report ""
}

# ------------------------------------------------------------------------------------------------
# STATUS - conversation_content.get_content_status, which the portal's Read action runs before EVERY
# read_conversations page (cursor pages included). Opt-in. Besides the capture_state singleton and the
# oldest/newest content and audit rows, it sums the capture gaps that overlap the period, so capture_gaps
# is what can grow: it is seeded with synthetic gaps (recorded_utc = 2000-01-01, which no real gap has),
# deleted again at the end. The procedure is made to match $statusScript's, capture_gaps' indexes -MigrationScript's.
# ------------------------------------------------------------------------------------------------
function Get-ScriptBatch([string]$Path, [string]$StartPattern) {
    $lines = @(Get-Content -Path $Path)
    $start = -1
    for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match $StartPattern) { $start = $i; break } }
    if ($start -lt 0) { return $null }
    $end = $start
    while ($end -lt $lines.Count -and $lines[$end].Trim() -ne 'GO') { $end++ }
    return ($lines[$start..($end - 1)] -join "`n")
}
function Get-ModuleBody([string]$Text) {
    $lines = @(($Text -replace "`r", '') -split "`n" | ForEach-Object { $_.TrimEnd() })
    $i = 0
    while ($i -lt $lines.Count -and ($lines[$i] -eq '' -or $lines[$i] -match '^\s*--')) { $i++ }
    if ($i -ge $lines.Count) { return '' }
    # SQL Server keeps CREATE OR ALTER as "CREATE   PROCEDURE" in the module's text.
    return ((($lines[$i..($lines.Count - 1)]) -join "`n").Trim() -replace '^CREATE\s+(OR\s+ALTER\s+)?PROCEDURE\s+', 'CREATE PROCEDURE ')
}
function New-LoadProbe {
    try {
        $probe = [pscustomobject]@{
            Cpu   = New-Object System.Diagnostics.PerformanceCounter('Processor', '% Processor Time', '_Total')
            Write = New-Object System.Diagnostics.PerformanceCounter('PhysicalDisk', 'Avg. Disk sec/Write', '_Total')
            Iops  = New-Object System.Diagnostics.PerformanceCounter('PhysicalDisk', 'Disk Transfers/sec', '_Total')
        }
        [void]$probe.Cpu.NextValue(); [void]$probe.Write.NextValue(); [void]$probe.Iops.NextValue()
        return $probe
    }
    catch { return $null }
}
# Machine-wide averages since New-LoadProbe: a rate counter's NextValue covers the interval since its previous call.
function Read-LoadProbe($Probe) {
    if (-not $Probe) { return 'n/a' }
    return ("CPU {0:N0} %, {1:N0} ms/write, {2:N0} IO/s" -f $Probe.Cpu.NextValue(), ($Probe.Write.NextValue() * 1000), $Probe.Iops.NextValue())
}
function Get-ActualPlans($Conn, [string]$Sql, [hashtable]$Params) {
    $plans = New-Object System.Collections.Generic.List[string]
    Invoke-NonQuery $Conn "SET STATISTICS XML ON;"
    try {
        $cmd = New-Cmd $Conn $Sql $Params
        $reader = $cmd.ExecuteReader()
        do {
            $isPlan = $reader.FieldCount -eq 1 -and $reader.GetName(0) -like '*Showplan*'
            while ($reader.Read()) { if ($isPlan) { $plans.Add([string]$reader.GetValue(0)) } }
        } while ($reader.NextResult())
        $reader.Close(); $cmd.Dispose()
    }
    finally { Invoke-NonQuery $Conn "SET STATISTICS XML OFF;" }
    return , $plans
}
<# Rows each table's operators read in an actual plan (ActualRowsRead where the plan has it, else ActualRows; key lookups included). #>
function Get-RowsReadPerTable([System.Collections.Generic.List[string]]$Plans) {
    $rows = @{}
    foreach ($planText in $Plans) {
        $xml = [xml]$planText
        $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
        $ns.AddNamespace("p", "http://schemas.microsoft.com/sqlserver/2004/07/showplan")
        foreach ($relOp in $xml.SelectNodes("//p:RelOp", $ns)) {
            $object = $relOp.SelectSingleNode("./*/p:Object", $ns)
            if ($object -eq $null) { continue }
            $table = $object.GetAttribute("Table").Trim('[', ']')
            $n = [int64]0
            foreach ($t in $relOp.SelectNodes("./p:RunTimeInformation/p:RunTimeCountersPerThread", $ns)) {
                $read = $t.GetAttribute('ActualRowsRead')
                $n += $(if ($read) { [int64]$read } else { [int64]$t.GetAttribute('ActualRows') })
            }
            if ($rows.ContainsKey($table)) { $rows[$table] += $n } else { $rows[$table] = $n }
        }
    }
    return $rows
}
if ('STATUS' -in $Measurements) {
    Log "STATUS: get_content_status"
    $statusProc = 'conversation_content.get_content_status'
    if ($null -eq (Invoke-Scalar $conn "SELECT OBJECT_ID(N'$statusProc', N'P')")) { throw "STATUS needs $statusProc in the database: apply the migration first." }
    $shippedStatus = Get-ScriptBatch $statusScript '^CREATE OR ALTER PROCEDURE conversation_content\.get_content_status\b'
    if (-not $shippedStatus) { throw "STATUS: $(Split-Path -Leaf $statusScript) has no get_content_status." }
    $installed = [string](Invoke-Scalar $conn "SELECT OBJECT_DEFINITION(OBJECT_ID(N'$statusProc'))")
    if ((Get-ModuleBody $installed) -ceq (Get-ModuleBody $shippedStatus)) { $statusVersion = "identical to $(Split-Path -Leaf $statusScript)'s (header aside), left as it was" }
    else { Invoke-NonQuery $conn $shippedStatus; $statusVersion = "DIFFERED from $(Split-Path -Leaf $statusScript)'s, so it was replaced with that definition before measuring" }
    Log "  procedure $statusVersion"
    # capture_gaps' nonclustered indexes decide the plan, so they follow -MigrationScript too (dropped, created or
    # rebuilt to match), and one command re-measures a changed index as well as a changed procedure.
    $scriptText = (Get-Content -Raw -Path $MigrationScript) -replace "`r", ''
    $wantIdx = @{}
    foreach ($m in [regex]::Matches($scriptText, '(?im)^[ \t]*CREATE[ \t]+(?:NONCLUSTERED[ \t]+)?INDEX[ \t]+(\w+)[ \t]+ON[ \t]+conversation_content\.capture_gaps[ \t]*\(([^)]*)\)(?:\s*INCLUDE\s*\(([^)]*)\))?(?:\s*WITH\s*\([^)]*\))?')) {
        $keys = @($m.Groups[2].Value -split ',' | ForEach-Object { ($_.Trim() -replace '(?i)\s+ASC$', '') -replace '\s+', ' ' })
        $incl = [string[]]@($m.Groups[3].Value -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ }); [Array]::Sort($incl, [StringComparer]::Ordinal)
        $wantIdx[$m.Groups[1].Value] = [pscustomobject]@{ Sql = $m.Value.Trim(); Def = (($keys -join ', ') + $(if ($incl.Count) { ' INCLUDE ' + ($incl -join ', ') } else { '' })) }
    }
    if ($wantIdx.Count -eq 0 -and $scriptText -match '(?i)INDEX\s+\w+\s+ON\s+conversation_content\.capture_gaps\b') { throw "STATUS: cannot read capture_gaps' index from $(Split-Path -Leaf $MigrationScript)." }
    $haveIdx = @{}
    foreach ($row in (Invoke-Rows $conn @"
SELECT i.name,
  (SELECT STRING_AGG(c.name + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N'' END, N', ') WITHIN GROUP (ORDER BY ic.key_ordinal)
   FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
   WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) AS keys,
  (SELECT STRING_AGG(c.name, N', ') WITHIN GROUP (ORDER BY c.name COLLATE Latin1_General_BIN2)
   FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
   WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1) AS incl
FROM sys.indexes i WHERE i.object_id = OBJECT_ID(N'conversation_content.capture_gaps') AND i.type = 2 AND i.is_primary_key = 0 AND i.is_unique_constraint = 0;
"@).Rows) { $haveIdx[[string]$row.name] = ([string]$row.keys) + $(if ($row.incl -isnot [DBNull] -and $row.incl) { ' INCLUDE ' + $row.incl } else { '' }) }
    $indexChanges = @()
    foreach ($name in @($haveIdx.Keys)) { if (-not $wantIdx.ContainsKey($name)) { Invoke-NonQuery $conn "DROP INDEX [$name] ON conversation_content.capture_gaps;"; $indexChanges += "dropped $name" } }
    foreach ($name in @($wantIdx.Keys)) {
        if ($haveIdx.ContainsKey($name) -and $haveIdx[$name] -ceq $wantIdx[$name].Def) { continue }
        $stmt = $wantIdx[$name].Sql
        if ($haveIdx.ContainsKey($name)) { $stmt = $(if ($stmt -match '(?i)WITH\s*\(') { $stmt -replace '\)\s*$', ', DROP_EXISTING = ON)' } else { "$stmt WITH (DROP_EXISTING = ON)" }) }
        Invoke-NonQuery $conn "$stmt;"
        $indexChanges += "$(if ($haveIdx.ContainsKey($name)) { 'rebuilt' } else { 'created' }) $name ($($wantIdx[$name].Def))"
    }
    $indexVersion = if ($indexChanges.Count) { "capture_gaps' indexes DIFFERED from $(Split-Path -Leaf $MigrationScript)'s and were changed to match it before measuring: $($indexChanges -join '; ')" } else { "capture_gaps' indexes match $(Split-Path -Leaf $MigrationScript)'s" }
    Log "  $indexVersion"
    $gapIndexes = @((Invoke-Rows $conn "SELECT i.name, STRING_AGG(CASE WHEN ic.is_included_column = 1 THEN N'INCLUDE ' ELSE N'' END + c.name, N', ') WITHIN GROUP (ORDER BY ic.is_included_column, ic.key_ordinal) AS cols FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE i.object_id = OBJECT_ID(N'conversation_content.capture_gaps') GROUP BY i.name ORDER BY i.name;").Rows | ForEach-Object { "$($_.name) ($($_.cols))" })

    # What a portal page costs anyway: read_conversations' first page on the user and the all-users paths.
    $today = $nowUtc.Date.AddDays(1)
    $readSql = Get-ReadSql 'conversation_content.read_conversations'
    $refPages = @()
    foreach ($sc in @(
            @{ Name = 'one user x 92 d, max 200'; From = $today.AddDays(-92); To = $today; User = $typicalUser; Max = 200 },
            @{ Name = 'all users x 1 d, max 200'; From = $today.AddDays(-2); To = $today.AddDays(-1); User = $null; Max = 200 })) {
        $s = Measure-Adaptive $conn $readSql (Get-ReadParams $sc) 'copilot_interactions'
        $refPages += [pscustomobject]@{ Name = $sc.Name; Reads = $s.Reads; Ms = $s.ElapsedMs; Cpu = $s.CpuMs }
        Log ("  read_conversations {0}: reads {1:N0}, {2:N1} ms" -f $sc.Name, $s.Reads, $s.ElapsedMs)
    }
    $refPage = $refPages | Sort-Object Reads | Select-Object -First 1

    $sn = [DateTime]::UtcNow; $statusNow = $sn.AddTicks(-($sn.Ticks % [TimeSpan]::TicksPerMinute))
    $periods = @(
        [pscustomobject]@{ Name = 'no period'; From = $null; To = $null },
        [pscustomobject]@{ Name = '1 d'; From = $statusNow.AddDays(-1); To = $statusNow },
        [pscustomobject]@{ Name = '92 d'; From = $statusNow.AddDays(-92); To = $statusNow },
        [pscustomobject]@{ Name = '365 d'; From = $statusNow.AddDays(-365); To = $statusNow },
        [pscustomobject]@{ Name = '1 d, 60 d ago'; From = $statusNow.AddDays(-61); To = $statusNow.AddDays(-60) }
    )
    $compileFor = @([pscustomobject]@{ Name = 'narrow'; Period = $periods[1] }, [pscustomobject]@{ Name = 'wide'; Period = $periods[3] })
    $statusSql = "EXEC conversation_content.get_content_status @from_utc = @from, @to_utc = @to;"
    $gapMarker = [datetime]'2000-01-01'
    # A year with a failed cycle every 19 days (two body batches and a summary batch) and a deferred batch every 45.
    $gapYearSql = @"
WITH d AS (SELECT TOP (365) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects)
INSERT conversation_content.capture_gaps (recorded_utc, content_kind, reason, items, oldest_created_utc, newest_created_utc)
SELECT @m, k.kind, k.reason, k.items, DATEADD(MINUTE, -k.span, DATEADD(HOUR, -(2 + d.n % 20), DATEADD(DAY, -d.n, @now))), DATEADD(HOUR, -(2 + d.n % 20), DATEADD(DAY, -d.n, @now))
FROM d CROSS APPLY (VALUES (1, 1, 500, 90), (1, 1, 500, 150), (2, 3, 120, 120)) AS k (kind, reason, items, span)
WHERE d.n % 19 = 7
UNION ALL
SELECT @m, 1, 2, 2000, DATEADD(HOUR, -30, DATEADD(DAY, -d.n, @now)), DATEADD(HOUR, -6, DATEADD(DAY, -d.n, @now))
FROM d WHERE d.n % 45 = 11;
"@
    # An importer failing every 10-minute cycle for the newest weeks, each gap covering its cycle's 10 minutes.
    $gapCyclesSql = @"
WITH c AS (SELECT TOP (@cycles) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
INSERT conversation_content.capture_gaps (recorded_utc, content_kind, reason, items, oldest_created_utc, newest_created_utc)
SELECT @m, k.kind, k.reason, k.items, DATEADD(MINUTE, -10 * c.n - 10, @now), DATEADD(MINUTE, -10 * c.n - 1, @now)
FROM c CROSS APPLY (VALUES (1, 1, 1, 250), (2, 2, 3, 120), (3, 1, 1, 250), (4, 1, 2, 500)) AS k (slot, kind, reason, items)
WHERE k.slot <= @per_cycle;
"@
    $gapStates = @(
        [pscustomobject]@{ Name = 'none'; Seed = @() },
        [pscustomobject]@{ Name = 'a year of occasional failures'; Seed = @(@{ Sql = $gapYearSql; P = @{} }) },
        [pscustomobject]@{ Name = 'the year + 4 weeks failing every 10-minute cycle (3 gaps each)'; Seed = @(@{ Sql = $gapYearSql; P = @{} }, @{ Sql = $gapCyclesSql; P = @{ cycles = 4 * 7 * 144; per_cycle = 3 } }) },
        [pscustomobject]@{ Name = 'the year + 12 weeks failing every 10-minute cycle (4 gaps each)'; Seed = @(@{ Sql = $gapYearSql; P = @{} }, @{ Sql = $gapCyclesSql; P = @{ cycles = 12 * 7 * 144; per_cycle = 4 } }) },
        # The importer records a summary gap per chunk once a cycle's summary cap or budget is spent, so a large tenant
        # with summaries on can hold this many gaps within its retention without anything failing.
        [pscustomobject]@{ Name = 'the year + 52 weeks of 4 gaps every 10 minutes'; Seed = @(@{ Sql = $gapYearSql; P = @{} }, @{ Sql = $gapCyclesSql; P = @{ cycles = 52 * 7 * 144; per_cycle = 4 } }) }
    )
    $statusRuns = @()
    try {
        foreach ($state in $gapStates) {
            Invoke-NonQuery $conn "DELETE FROM conversation_content.capture_gaps WHERE recorded_utc = @m;" @{ m = $gapMarker }
            foreach ($seed in $state.Seed) { Invoke-NonQuery $conn $seed.Sql (@{ m = $gapMarker; now = $statusNow } + $seed.P) }
            # Compact, as the append-only production table is, and with fresh statistics: the previous state's delete
            # leaves ghost pages that a scan reads, and the seeds arrive out of key order, which leaves a secondary index sparse.
            Invoke-NonQuery $conn "ALTER INDEX ALL ON conversation_content.capture_gaps REBUILD; UPDATE STATISTICS conversation_content.capture_gaps WITH FULLSCAN;"
            $gapRows = [int](Invoke-Scalar $conn "SELECT COUNT(*) FROM conversation_content.capture_gaps")
            foreach ($mode in $compileFor) {
                # The plan is cached: whichever period runs first after a recompile decides it for every later call.
                Invoke-NonQuery $conn "EXEC sp_recompile N'$statusProc';"
                [void](Invoke-Rows $conn $statusSql @{ from = $mode.Period.From; to = $mode.Period.To })
                foreach ($period in $periods) {
                    $pp = @{ from = $period.From; to = $period.To }
                    $overlap = if ($null -eq $period.From) { 0 } else { [int](Invoke-Scalar $conn "SELECT COUNT(*) FROM conversation_content.capture_gaps WHERE oldest_created_utc < @to AND newest_created_utc >= @from" $pp) }
                    $probe = New-LoadProbe
                    $samples = @()
                    for ($r = 0; $r -le $Repeats; $r++) { $s = Measure-Command2 $conn $statusSql $pp; if ($r -gt 0) { $samples += $s } }
                    $load = Read-LoadProbe $probe
                    $plans = Get-ActualPlans $conn $statusSql $pp
                    $sum = Get-Summary $samples
                    $rowsRead = Get-RowsReadPerTable $plans
                    $gapOps = @(((Get-PlanSummary -Plans $plans -Marker 'capture_gaps') -split '; | \| |\|\|') | Where-Object { $_ -like '*capture_gaps*' } | ForEach-Object { $_.Trim() -replace 'capture_gaps\.', '' -replace '_conversation_content_capture_gaps', '' } | Sort-Object -Unique)
                    $statusRuns += [pscustomobject]@{
                        State = $state.Name; GapRows = $gapRows; Period = $period.Name; Overlapping = $overlap; CompiledFor = $mode.Name
                        Reads = $sum.Reads; CpuMs = $sum.CpuMs; Ms = $sum.ElapsedMs; MinMs = $sum.MinMs; MaxMs = $sum.MaxMs
                        GapRowsRead = $(if ($rowsRead.ContainsKey('capture_gaps')) { $rowsRead['capture_gaps'] } else { 0 })
                        RowsRead = (($rowsRead.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name) $($_.Value)" }) -join ', ')
                        GapPlan = ($gapOps -join '; '); Load = $load; FromUtc = $period.From; ToUtc = $period.To
                    }
                    Log ("  gaps {0} ({1:N0}), {2}, plan for {3}: reads {4:N0}, {5:N1} ms, capture_gaps rows read {6:N0}" -f $state.Name, $gapRows, $period.Name, $mode.Name, $sum.Reads, $sum.ElapsedMs, $statusRuns[-1].GapRowsRead)
                }
            }
        }
    }
    finally {
        Invoke-NonQuery $conn "DELETE FROM conversation_content.capture_gaps WHERE recorded_utc = @m; ALTER INDEX ALL ON conversation_content.capture_gaps REBUILD; UPDATE STATISTICS conversation_content.capture_gaps WITH FULLSCAN; EXEC sp_recompile N'$statusProc';" @{ m = $gapMarker }
    }
    $raw.status = @{ version = $statusVersion; index_version = $indexVersion; gap_indexes = $gapIndexes; reference_pages = $refPages; runs = $statusRuns }; Save-Raw
    Write-Report "## STATUS - get_content_status, which the portal's Read action runs before every read_conversations page (cursor pages included)`n"
    Write-Report "- Procedure: $statusVersion. Indexes: $indexVersion; capture_gaps now has $($gapIndexes -join '; ').`n- read_conversations first pages in this run (the cost a portal page has anyway): $(($refPages | ForEach-Object { '{0}: {1:N0} reads, {2:N1} ms' -f $_.Name, $_.Reads, $_.Ms }) -join '; '). The cheaper one is the denominator of '% of a page'.`n"
    Write-Report "Synthetic gaps (deleted afterwards): a year with a failed cycle every 19 days (two body batches and a summary batch) and a deferred batch every 45 days; the larger states add an importer failing every 10-minute cycle for the newest 4 weeks (3 gaps per cycle) or 12 weeks (4 per cycle), and a whole year of 4 gaps every 10 minutes (the importer records a summary gap per chunk once a cycle's summary cap or budget is spent, so a large tenant with summaries on can reach this without anything failing). Periods end now; '1 d, 60 d ago' is a past day. Each figure is the median of $Repeats warm runs (cold run discarded), first with the procedure's plan compiled for a 1-day period, then recompiled for a 365-day period: the plan is cached, so whichever period runs first after a recompile decides it for later calls. Reads are logical reads (STATISTICS IO); CPU ms is what STATISTICS TIME reports, summed over the statements and the EXEC, so up to twice the true figure; rows read per table come from the actual plan (key lookups included). Load is the machine-wide average over the measured runs.`n"
    Write-Report "| Gaps held | Period | Gaps overlapping it | Reads, plan for 1 d / 365 d | CPU ms | ms median (min-max), plan for 1 d / 365 d | capture_gaps rows read | Rows read per table (plan for 1 d) | capture_gaps access, plan for 1 d / 365 d | % of a page: reads, ms (worse plan) | Load (1 d / 365 d plan) |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|---|"
    foreach ($state in $gapStates) {
        foreach ($period in $periods) {
            $n = $statusRuns | Where-Object { $_.State -eq $state.Name -and $_.Period -eq $period.Name -and $_.CompiledFor -eq 'narrow' } | Select-Object -First 1
            $w = $statusRuns | Where-Object { $_.State -eq $state.Name -and $_.Period -eq $period.Name -and $_.CompiledFor -eq 'wide' } | Select-Object -First 1
            if (-not $n -or -not $w) { continue }
            $worstReads = [Math]::Max($n.Reads, $w.Reads); $worstMs = [Math]::Max($n.Ms, $w.Ms)
            $plansCell = if ($n.GapPlan -eq $w.GapPlan) { $n.GapPlan } else { "$($n.GapPlan) / $($w.GapPlan)" }
            Write-Report ("| {0} ({1:N0}) | {2} | {3:N0} | {4:N0} / {5:N0} | {6:N0} / {7:N0} | {8:N1} ({9:N1}-{10:N1}) / {11:N1} ({12:N1}-{13:N1}) | {14:N0} / {15:N0} | {16} | {17} | {18:N1} %, {19:N0} % | {20} / {21} |" -f $state.Name, $n.GapRows, $period.Name, $n.Overlapping, $n.Reads, $w.Reads, $n.CpuMs, $w.CpuMs, $n.Ms, $n.MinMs, $n.MaxMs, $w.Ms, $w.MinMs, $w.MaxMs, $n.GapRowsRead, $w.GapRowsRead, $n.RowsRead, $(if ($plansCell) { $plansCell } else { '(not run: no period)' }), (100.0 * $worstReads / [Math]::Max(1, $refPage.Reads)), (100.0 * $worstMs / [Math]::Max(0.1, $refPage.Ms)), $n.Load, $w.Load)
        }
    }
    Write-Report ""
}

# ------------------------------------------------------------------------------------------------
# M7 - user purge and Clean Old Data, with and without content, under concurrent capture. Destructive.
# ------------------------------------------------------------------------------------------------
$purgeWindowSql = @"
DECLARE @end bigint = (SELECT TOP (1) w.k FROM (SELECT TOP (@window) t.[id] AS k FROM dbo.copilot_interactions t WHERE t.[id] > @after ORDER BY t.[id]) w ORDER BY w.k DESC);
IF @end IS NULL BEGIN SELECT CAST(NULL AS bigint) AS end_key, 0 AS affected, CAST(0 AS bigint) AS log_bytes; RETURN; END;
DECLARE @affected int = 0, @n int, @log bigint = 0;
WHILE 1 = 1
BEGIN
    -- One statement per transaction, as the engine's autocommit DELETE; the explicit transaction only lets the
    -- statement's own log (cascades included, background ghost cleanup and other sessions excluded) be read.
    BEGIN TRANSACTION;
    DELETE TOP (@batch) t FROM dbo.copilot_interactions t WITH (INDEX(1)) WHERE t.[id] <= @end AND t.[id] > @after AND (EXISTS (SELECT 1 FROM #purge_candidates c WHERE c.user_id = t.[user_id]));
    SET @n = @@ROWCOUNT; SET @affected += @n;
    SELECT @log += ISNULL(SUM(database_transaction_log_bytes_used), 0) FROM sys.dm_tran_database_transactions WHERE transaction_id = CURRENT_TRANSACTION_ID() AND database_id = DB_ID();
    COMMIT TRANSACTION;
    IF @n < @batch BREAK;
END;
SELECT @end AS end_key, @affected AS affected, @log AS log_bytes;
"@
function Invoke-PurgeRun([int[]]$Users, [int]$Window, [string]$Label) {
    Invoke-NonQuery $conn "IF OBJECT_ID('tempdb..#purge_candidates') IS NOT NULL DROP TABLE #purge_candidates; CREATE TABLE #purge_candidates (user_id int NOT NULL PRIMARY KEY);"
    $dt = New-Object System.Data.DataTable; [void]$dt.Columns.Add("user_id", [int]); foreach ($u in $Users) { [void]$dt.Rows.Add($u) }
    $bulk = New-Object System.Data.SqlClient.SqlBulkCopy($conn); $bulk.DestinationTableName = "#purge_candidates"; $bulk.WriteToServer($dt); $bulk.Close()
    $held = (Invoke-Rows $conn "SELECT (SELECT COUNT(*) FROM conversation_content.interaction_bodies b JOIN dbo.copilot_interactions i ON i.id = b.interaction_id JOIN #purge_candidates c ON c.user_id = i.user_id) AS bodies, (SELECT COUNT(*) FROM conversation_content.response_summaries s JOIN dbo.copilot_interactions i ON i.id = s.interaction_id JOIN #purge_candidates c ON c.user_id = i.user_id) AS summaries").Rows[0]
    # Every run starts from a flushed buffer pool, so no run pays for the previous run's dirty pages
    # (the "without content" runs already got one from Remove-M7Content; the "with content" runs did not).
    Invoke-NonQuery $conn "CHECKPOINT;"
    $after = [long]0; $windows = 0; $affected = 0; $winMs = @(); $winLog = @(); $stmtLog = [int64]0
    $costBefore = Get-SessionCost $conn
    $probe = New-LoadProbe
    $total = [System.Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $t = Invoke-Rows $conn $purgeWindowSql @{ window = $Window; after = $after; batch = 4000 }
        $sw.Stop()
        if ($t.Rows[0].end_key -is [DBNull]) { break }
        $windows++; $affected += [int]$t.Rows[0].affected; $after = [long]$t.Rows[0].end_key
        $winMs += $sw.Elapsed.TotalMilliseconds; $winLog += [int64]$t.Rows[0].log_bytes; $stmtLog += [int64]$t.Rows[0].log_bytes
    }
    $total.Stop()
    $load = Read-LoadProbe $probe
    $cost = Get-SessionCost $conn $costBefore
    return [pscustomobject]@{ Run = $Label; Window = $Window; Users = $Users.Count; Windows = $windows; Deleted = $affected; Bodies = [int]$held.bodies; Summaries = [int]$held.summaries; Seconds = [Math]::Round($total.Elapsed.TotalSeconds, 2); TotalMs = $total.Elapsed.TotalMilliseconds; MaxWindowMs = [Math]::Round(($winMs | Measure-Object -Maximum).Maximum, 0); MedianWindowMs = [Math]::Round((Get-Median $winMs), 1); LogMB = [Math]::Round($stmtLog / 1MB, 1); LogBytes = $stmtLog; MaxWindowLogMB = [Math]::Round((($winLog | Measure-Object -Maximum).Maximum) / 1MB, 2); Cost = $cost; Load = $load }
}
<# This session's server CPU, logical reads and waits since $Since (or the totals when $Since is not given). #>
function Get-SessionCost($Conn, $Since = $null) {
    $r = (Invoke-Rows $Conn @"
SELECT s.cpu_time AS cpu_ms, s.logical_reads,
       ISNULL(SUM(CASE WHEN w.wait_type = N'WRITELOG' THEN w.wait_time_ms END), 0) AS writelog_ms,
       ISNULL(SUM(CASE WHEN w.wait_type LIKE N'PAGEIOLATCH%' THEN w.wait_time_ms END), 0) AS pageiolatch_ms,
       ISNULL(SUM(CASE WHEN w.wait_type LIKE N'LCK%' THEN w.wait_time_ms END), 0) AS lock_ms,
       ISNULL(SUM(w.wait_time_ms), 0) AS all_waits_ms
FROM sys.dm_exec_sessions s LEFT JOIN sys.dm_exec_session_wait_stats w ON w.session_id = s.session_id
WHERE s.session_id = @@SPID GROUP BY s.cpu_time, s.logical_reads;
"@).Rows[0]
    $c = [pscustomobject]@{ CpuMs = [int64]$r.cpu_ms; LogicalReads = [int64]$r.logical_reads; WriteLogMs = [int64]$r.writelog_ms; PageIoLatchMs = [int64]$r.pageiolatch_ms; LockMs = [int64]$r.lock_ms; AllWaitsMs = [int64]$r.all_waits_ms }
    if ($Since) { foreach ($p in $c.PSObject.Properties) { $p.Value = $p.Value - $Since.($p.Name) } }
    return $c
}
if ('M7' -in $Measurements) {
    Log "M7: purge"
    $m7 = @()
    $state = [hashtable]::Synchronized(@{ Stop = $false })
    $captureSql = "DECLARE @i int, @c int, @n int; EXEC bench.simulate_capture @pairs = 250, @capture = 1, @tvp_rows = 1000, @insert_ms = @i OUTPUT, @capture_ms = @c OUTPUT, @captured = @n OUTPUT;"
    # Typical users only (not the power users, id % 100 = 0, and not users another measurement added rows to:
    # within 40% of the median user's interaction count). Each group, and each single user, is used once.
    # "Without content" users have their content removed first (not measured), as on a tenant with capture off.
    $m7Pool = New-Object 'System.Collections.Generic.Queue[int]'
    $poolSql = @"
WITH c AS (SELECT user_id, COUNT(*) AS n FROM dbo.copilot_interactions GROUP BY user_id),
m AS (SELECT DISTINCT PERCENTILE_DISC(0.5) WITHIN GROUP (ORDER BY n) OVER () AS med FROM c)
SELECT c.user_id FROM c CROSS JOIN m WHERE c.user_id % 100 <> 0 AND c.n BETWEEN m.med * 0.6 AND m.med * 1.4 ORDER BY c.user_id;
"@
    foreach ($row in (Invoke-Rows $conn $poolSql).Rows) { $m7Pool.Enqueue([int]$row.user_id) }
    function Get-M7Users([int]$Count) { $list = @(); while ($list.Count -lt $Count -and $m7Pool.Count -gt 0) { $list += $m7Pool.Dequeue() }; return , $list }
    function Remove-M7Content([int[]]$Users) {
        $in = ($Users | ForEach-Object { [string][int]$_ }) -join ','
        Invoke-NonQuery $conn "DELETE b FROM conversation_content.interaction_bodies b JOIN dbo.copilot_interactions i ON i.id = b.interaction_id WHERE i.user_id IN ($in); DELETE r FROM conversation_content.response_summaries r JOIN dbo.copilot_interactions i ON i.id = r.interaction_id WHERE i.user_id IN ($in); CHECKPOINT;"
    }
    $groupSize = [Math]::Max(3, [Math]::Min(20, [int][Math]::Floor($m7Pool.Count / 22)))
    $writer = $null; $monitor = $null
    foreach ($round in 1..2) {
        # Round 1 is quiet, so the log file's growth is the purge's own log; round 2 runs under concurrent capture.
        if ($round -eq 2) {
            $monitor = Start-Worker $monitorScript @($cs, $state)
            $writer = Start-Worker $writerScript @($cs, $state, $captureSql, 200)
            Start-Sleep -Seconds 3
        }
        foreach ($window in @(20000, 5000)) {
            foreach ($withContent in @($true, $false)) {
                $users = Get-M7Users $groupSize
                if ($users.Count -eq 0) { Log "  M7: no typical users left"; continue }
                if (-not $withContent) { Remove-M7Content $users }
                $label = "{0} content, window {1}, {2}" -f $(if ($withContent) { 'with' } else { 'without' }), $window, $(if ($round -eq 1) { 'quiet' } else { 'under capture' })
                Log "  $label ($($users.Count) users)"
                $r = Invoke-PurgeRun $users $window $label
                $r | Add-Member -NotePropertyName Round -NotePropertyValue $round
                $r | Add-Member -NotePropertyName Content -NotePropertyValue $withContent
                $m7 += $r
            }
        }
    }
    # "Clean Data By User": one user's interactions in one statement (cascades to content), under capture.
    $single = @()
    foreach ($withContent in @($true, $false)) {
        foreach ($k in 1..3) {
            $uList = Get-M7Users 1
            if ($uList.Count -eq 0) { continue }
            $u = [int]$uList[0]
            if (-not $withContent) { Remove-M7Content @($u) }
            $tran = $conn.BeginTransaction()
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $cmd = New-Cmd $conn "DELETE FROM dbo.copilot_interaction_keywords WHERE interaction_id IN (SELECT id FROM dbo.copilot_interactions WHERE user_id = @u); DELETE pc FROM dbo.copilot_prompt_classifications pc JOIN dbo.copilot_interactions i ON i.id = pc.interaction_id WHERE i.user_id = @u; DELETE FROM dbo.copilot_interactions WHERE user_id = @u; SELECT @@ROWCOUNT;" @{ u = $u } $tran
            $n = [int]$cmd.ExecuteScalar(); $cmd.Dispose()
            $sw.Stop()
            $lb = Get-TranLogBytes $conn $tran
            $tran.Commit()
            $single += [pscustomobject]@{ Content = $withContent; User = $u; Deleted = $n; Ms = [Math]::Round($sw.Elapsed.TotalMilliseconds, 1); LogKB = [Math]::Round($lb / 1KB, 0); LogPerRow = [Math]::Round($lb / [Math]::Max(1, $n), 0) }
        }
    }
    # "Clean Old Data": the unbatched delete of interactions older than a cut-off, for ONE day of history that
    # still holds content (as it would with a retention longer than a month), and one day that does not.
    $oldest = (Invoke-Rows $conn "SELECT MIN(created_utc) AS lo FROM dbo.copilot_interactions").Rows[0].lo
    $contentOldest = (Invoke-Rows $conn "SELECT MIN(created_utc) AS lo FROM conversation_content.interaction_bodies").Rows[0].lo
    $cleanOld = @()
    foreach ($case in @(@{ Name = 'one day without content'; From = ([datetime]$oldest).Date }, @{ Name = 'one day with content'; From = ([datetime]$contentOldest).Date.AddDays(1) })) {
        $tran = $conn.BeginTransaction()
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $cmd = New-Cmd $conn "delete from copilot_interaction_keywords where interaction_id in (select id from copilot_interactions where created_utc >= @f and created_utc < @t); delete from copilot_interactions where created_utc >= @f and created_utc < @t; SELECT @@ROWCOUNT;" @{ f = $case.From; t = $case.From.AddDays(1) } $tran
        $n = [int]$cmd.ExecuteScalar(); $cmd.Dispose()
        $sw.Stop()
        $lb = Get-TranLogBytes $conn $tran
        $tran.Rollback()
        $cleanOld += [pscustomobject]@{ Case = $case.Name; Deleted = $n; Ms = [Math]::Round($sw.Elapsed.TotalMilliseconds, 0); LogMB = [Math]::Round($lb / 1MB, 1); LogPerRow = [Math]::Round($lb / [Math]::Max(1, $n), 0) }
    }
    $state.Stop = $true
    $wSamples = Receive-Job $writer -Wait -AutoRemoveJob
    $waits = Receive-Job $monitor -Wait -AutoRemoveJob
    $raw.m7 = @{ windows = $m7; single = $single; cleanOld = $cleanOld; writer = (Format-Latency $wSamples); waits = $waits; group_size = $groupSize }; Save-Raw
    Write-Report "## M7 - purge with and without content (round 1 quiet; round 2 under concurrent capture, 250-pair chunks every 200 ms)`n"
    Write-Report "UserScopePurgeEngine window statement (DELETE TOP (4000) per statement, repeated within a key window of copilot_interactions), purging $groupSize typical users per run. Every run walks the whole key range, so it includes the same fixed scan cost; the content cost is in the deleted rows. Log is each DELETE statement's own (sys.dm_tran_database_transactions: the cascades to content included; background ghost cleanup, which follows every delete, and the concurrent writer excluded). "Content rows" is what the purged users held in interaction_bodies / response_summaries before the run. Each run starts right after a CHECKPOINT, so it does not pay for an earlier run's dirty pages.`n"
    Write-Report "| Run | Window | Windows | Rows deleted | Content rows (bodies / summaries) | Seconds | ms per 1,000 rows | Median window ms | Longest window ms | Log MB | Log bytes per row | Largest window log MB |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|---|"
    foreach ($r in $m7) {
        $perK = $r.TotalMs / [Math]::Max(1, $r.Deleted) * 1000
        $logRow = "{0:N0}" -f ($r.LogBytes / [Math]::Max(1, $r.Deleted))
        Write-Report ("| {0} | {1:N0} | {2:N0} | {3:N0} | {11:N0} / {12:N0} | {4:N1} | {5:N0} | {6:N1} | {7:N0} | {8:N1} | {9} | {10:N2} |" -f $r.Run, $r.Window, $r.Windows, $r.Deleted, $r.Seconds, $perK, $r.MedianWindowMs, $r.MaxWindowMs, $r.LogMB, $logRow, $r.MaxWindowLogMB, $r.Bodies, $r.Summaries)
    }
    Write-Report ""
    Write-Report "Where each run's time went: the purging session's server CPU and logical reads (sys.dm_exec_sessions) and its waits (sys.dm_exec_session_wait_stats), from just after the CHECKPOINT to the end of the run; 'unaccounted' is elapsed minus CPU minus waits (client round trips, and CPU not yet charged). CPU and logical reads do not depend on the disk; WRITELOG and PAGEIOLATCH are the disk. Load is the machine-wide average over the run.`n"
    Write-Report "| Run | Seconds | CPU s | WRITELOG s | PAGEIOLATCH s | Lock waits s | Other waits s | Unaccounted s | CPU ms per 1,000 rows | Logical reads per row | Load |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|---|"
    foreach ($r in $m7) {
        $c = $r.Cost; $other = $c.AllWaitsMs - $c.WriteLogMs - $c.PageIoLatchMs - $c.LockMs
        Write-Report ("| {0} | {1:N1} | {2:N1} | {3:N1} | {4:N1} | {5:N1} | {6:N1} | {7:N1} | {8:N0} | {9:N1} | {10} |" -f $r.Run, $r.Seconds, ($c.CpuMs / 1000), ($c.WriteLogMs / 1000), ($c.PageIoLatchMs / 1000), ($c.LockMs / 1000), ($other / 1000), (($r.TotalMs - $c.CpuMs - $c.AllWaitsMs) / 1000), ($c.CpuMs / [Math]::Max(1, $r.Deleted) * 1000), ($c.LogicalReads / [Math]::Max(1, $r.Deleted)), $r.Load)
    }
    Write-Report ""
    Write-Report "With content against without, same window and round (time, log, server CPU and logical reads per interaction deleted):`n"
    Write-Report "| Window | Round | ms per 1,000 rows with / without | Ratio | Log bytes per row with / without | Ratio | CPU ms per 1,000 rows with / without | Ratio | Logical reads per row with / without | Ratio |"
    Write-Report "|---|---|---|---|---|---|---|---|---|---|"
    foreach ($round in 1..2) {
        foreach ($window in @(20000, 5000)) {
            $w = $m7 | Where-Object { $_.Round -eq $round -and $_.Window -eq $window -and $_.Content } | Select-Object -First 1
            $wo = $m7 | Where-Object { $_.Round -eq $round -and $_.Window -eq $window -and -not $_.Content } | Select-Object -First 1
            if (-not $w -or -not $wo -or $w.Deleted -eq 0 -or $wo.Deleted -eq 0) { continue }
            $a = $w.TotalMs / $w.Deleted * 1000; $b = $wo.TotalMs / $wo.Deleted * 1000
            $la = $w.LogBytes / $w.Deleted; $lb2 = $wo.LogBytes / $wo.Deleted
            $logCell = "{0:N0} / {1:N0} | {2:N2}x" -f $la, $lb2, ($la / [Math]::Max(1, $lb2))
            $ca = $w.Cost.CpuMs / $w.Deleted * 1000; $cb = $wo.Cost.CpuMs / $wo.Deleted * 1000
            $ra = $w.Cost.LogicalReads / $w.Deleted; $rb = $wo.Cost.LogicalReads / $wo.Deleted
            $costCell = "{0:N0} / {1:N0} | {2:N2}x | {3:N1} / {4:N1} | {5:N2}x" -f $ca, $cb, ($ca / [Math]::Max(0.001, $cb)), $ra, $rb, ($ra / [Math]::Max(0.001, $rb))
            Write-Report ("| {0:N0} | {1} | {2:N0} / {3:N0} | {4:N2}x | {5} | {6} |" -f $window, $(if ($round -eq 1) { 'quiet' } else { 'under capture' }), $a, $b, ($a / [Math]::Max(0.001, $b)), $logCell, $costCell)
        }
    }
    Write-Report ""
    Write-Report "Clean Data By User (one user, one transaction):`n"
    Write-Report "| Content | Interactions deleted | ms | Log KB | Log bytes per interaction |"
    Write-Report "|---|---|---|---|---|"
    foreach ($r in $single) { Write-Report ("| {0} | {1:N0} | {2:N1} | {3:N0} | {4:N0} |" -f $(if ($r.Content) { 'with' } else { 'without' }), $r.Deleted, $r.Ms, $r.LogKB, $r.LogPerRow) }
    Write-Report ""
    Write-Report "Clean Old Data's unbatched delete, one day of history (rolled back):`n"
    Write-Report "| Case | Interactions deleted | ms | Log MB | Log bytes per interaction |"
    Write-Report "|---|---|---|---|---|"
    foreach ($r in $cleanOld) { Write-Report ("| {0} | {1:N0} | {2:N0} | {3:N1} | {4:N0} |" -f $r.Case, $r.Deleted, $r.Ms, $r.LogMB, $r.LogPerRow) }
    Write-Report ""
    Write-Report ("Concurrent capture during M7: {0}. Lock waits: {1}`n" -f $raw.m7.writer, $(if ($waits.Count) { (($waits.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 6 | ForEach-Object { "$($_.Name) max $($_.Value) ms" }) -join '; ') } else { 'none' }))
}

$conn.Close()
if ($SkipFixture) {
    if (-not $KeepDatabase) { Log "[$DatabaseName] was not created by this run (-SkipFixture), so it is left in place." }
}
elseif (-not $KeepDatabase) {
    # One batch: drop the database only while it is still the one this run created.
    $master = Open-Conn $csMaster
    $dropped = Invoke-Scalar $master @"
SET NOCOUNT ON;
IF DB_ID(@db) = @created_id
   AND EXISTS (SELECT 1 FROM sys.databases WHERE database_id = @created_id AND name = @db AND create_date = @created_date)
BEGIN
    DECLARE @quoted nvarchar(260) = QUOTENAME(@db);
    EXEC (N'ALTER DATABASE ' + @quoted + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + @quoted + N';');
    SELECT 1;
END
ELSE SELECT 0;
"@ @{ db = $DatabaseName; created_id = $createdDb.Id; created_date = $createdDb.CreateDate }
    $master.Close()
    if ([int]$dropped -eq 1) { Log "Dropped database $DatabaseName (database_id $($createdDb.Id))." }
    else { Write-Warning "[$DatabaseName] on $ServerInstance is no longer the database this run created (database_id $($createdDb.Id), created $($createdDb.CreateDate.ToString('yyyy-MM-dd HH:mm:ss.fff'))), so it was left alone. Drop it by hand if it is yours." }
}
Save-Raw
Log "Report: $OutputPath"
