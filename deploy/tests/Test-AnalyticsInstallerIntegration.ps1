#Requires -Version 5.1

<#
.SYNOPSIS
    Developer-only interoperability and migration test. Never uses an operator config.
.DESCRIPTION
    Requires a local Release build of App.ControlPanel.Engine, Windows PowerShell
    and LocalDB. Only the test fixture uses the local .NET Framework assemblies.
    Supply an approved incremental release and its independent manifest digest.
    All changes are confined to a newly created synthetic LocalDB database.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ReleaseDirectory,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-fA-F]{64}\z')][string] $ManifestSha256
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    Add-Type -AssemblyName System.Runtime.Serialization,System.Xml.Linq
} elseif (!$IsWindows) { throw 'This integration test requires Windows LocalDB.' }
. "$PSScriptRoot\..\AnalyticsInstaller\Configuration.ps1"
. "$PSScriptRoot\..\AnalyticsInstaller\Release.ps1"
. "$PSScriptRoot\..\AnalyticsInstaller\Database.ps1"
$release = Read-AnalyticsRelease $ReleaseDirectory $ManifestSha256 UpgradeDatabase
$build = Resolve-Path "$PSScriptRoot\..\..\src\AnalyticsEngine\App.ControlPanel.Engine\bin\Release"
$name = 'ContosoTest_' + [guid]::NewGuid().ToString('N')
$path = Join-Path ([IO.Path]::GetTempPath()) "$name.json"
$local = 'Server=(localdb)\MSSQLLocalDB;Integrated Security=True;Encrypt=False;Pooling=False;'
$master = [System.Data.SqlClient.SqlConnection]::new($local + 'Database=master')
$db = [System.Data.SqlClient.SqlConnection]::new($local + 'Database=' + $name)
$cmd = $master.CreateCommand()
$created = $false
try {
    $master.Open()
    $cmd.CommandText = "CREATE DATABASE [$name]"
    $null = $cmd.ExecuteNonQuery()
    $created = $true
    Push-Location $build
    try {
        $env:CONTOSO_FIXTURE_DB = $name
        $env:CONTOSO_FIXTURE_BASELINE = $release.Steps[0].Previous
        @'
$ErrorActionPreference = 'Stop'
$null = [Reflection.Assembly]::LoadFrom((Resolve-Path .\App.ControlPanel.Engine.dll))
$null = [Reflection.Assembly]::LoadFrom((Resolve-Path .\Common.Entities.dll))
$null = [Reflection.Assembly]::LoadFrom((Resolve-Path .\EntityFramework.dll))
$config = [App.ControlPanel.Engine.SolutionInstallConfig]::new()
$config.Subscription.SubId = [guid]::NewGuid().ToString()
$config.ResourceGroupName = 'Contoso'
$config.AppServiceWebAppName = 'contoso-insights'
$config.SQLServerName = 'contoso-sql'
$config.SQLServerDatabaseName = 'Contoso'
$config.SQLServerAdminUsername = 'Contoso'
$config.SQLServerAdminPassword = 'synthetic-sql'
$config.InstallerAccount.ClientId = [guid]::NewGuid().ToString()
$config.InstallerAccount.DirectoryId = [guid]::NewGuid().ToString()
$config.InstallerAccount.Secret = 'synthetic-deployment'
$config.ActivityAccount.Secret = 'synthetic-runtime'
$config.SolutionConfig.ImportTaskSettings.GraphTeams = $true
[IO.File]::WriteAllText((Join-Path ([IO.Path]::GetTempPath()) ($env:CONTOSO_FIXTURE_DB + '.json')), $config.ToJson('Contoso-test-only', $false))
$cs = 'Server=(localdb)\MSSQLLocalDB;Integrated Security=True;Encrypt=False;Database=' + $env:CONTOSO_FIXTURE_DB
$settings = [Common.Entities.Migrations.Configuration]::new()
$settings.TargetDatabase = [System.Data.Entity.Infrastructure.DbConnectionInfo]::new($cs, 'Microsoft.Data.SqlClient')
$context = [Common.Entities.AnalyticsEntitiesContext]::new($cs, $true, $false)
$migrator = [System.Data.Entity.Migrations.DbMigrator]::new($settings, $context)
$migrator.Update($env:CONTOSO_FIXTURE_BASELINE)
'@ | powershell.exe -NoProfile -NonInteractive -Command - | Out-Null
        if ($LASTEXITCODE) { throw 'Failed to build the Windows installer / EF fixture.' }
    } finally {
        Pop-Location
        Remove-Item Env:\CONTOSO_FIXTURE_DB, Env:\CONTOSO_FIXTURE_BASELINE
    }
    $password = ConvertTo-SecureString 'Contoso-test-only' -AsPlainText -Force
    $summary = & "$PSScriptRoot\..\Install-AnalyticsInsights.ps1" -ConfigPath $path -Password $password -PassThru
    if ($summary.Outcome -ne 'Reviewed' -or 'GraphTeams' -notin $summary.Imports) { throw 'Windows JSON review failed.' }

    $db.Open()
    $steps = $release.Steps
    Invoke-ReleaseMigrations $db $steps
    if ((Get-UpgradePosition $db $steps) -ne 0) { throw 'Readiness changed the baseline.' }
    $wrong = $steps[0].Clone()
    $wrong.Previous = '200001010000001_NotInstalled'
    try { Invoke-ReleaseMigrations $db @($wrong); throw 'Accepted an unrelated baseline.' }
    catch { if ($_.Exception.Message -notlike 'Missing prerequisite*') { throw } }

    # Interrupt after a committed stamp, before the driver can check it.
    $interrupted = $steps[0].Clone()
    $interrupted.Sql += "`nGO`nPRINT 'Private progress'; THROW 50000, 'Contoso interruption', 1;"
    try { Invoke-ReleaseMigrations $db @($interrupted) -Apply; throw 'Ignored SQL failure.' }
    catch {
        $message = $_.Exception.Message
        if ($message -notlike "SQL error 50000 at $($interrupted.Id)*batch*Keep writers paused*TestDatabase*DBA*UpgradeDatabase*" -or
            $message -match 'Contoso interruption|Private progress') { throw 'Missing or unsafe SQL recovery guidance.' }
    }
    $other = [System.Data.SqlClient.SqlConnection]::new($db.ConnectionString)
    try {
        $other.Open()
        try { Invoke-ReleaseMigrations $other $steps -Apply; throw 'Accepted a competing upgrader.' }
        catch { if ($_.Exception.Message -notlike 'Another database upgrade*') { throw } }
    } finally { $other.Dispose() }
    $db.Close()
    $db.Open()
    if ((Get-UpgradePosition $db $steps) -ne 1) { throw 'Did not resume at the committed stamp.' }
    Invoke-ReleaseMigrations $db $steps -Apply
    $db.Close()
    $db.Open()
    Invoke-ReleaseMigrations $db $steps -Apply
    if ((Get-UpgradePosition $db $steps) -ne $steps.Count) { throw 'Did not reach the release schema.' }
    if ($steps.Count -gt 1) {
        try { Invoke-ReleaseMigrations $db @($steps[0]); throw 'Accepted a downgrade.' }
        catch { if ($_.Exception.Message -notlike 'Database history is newer*') { throw } }
    }
    if ($steps.Id -contains '202612221200001_WidenCopilotInteractionIds') {
        $checkpoint = $db.CreateCommand()
        $checkpoint.CommandText = 'CREATE TABLE dbo.copilot_interaction_id_upgrade (id int);'
        try { $null = $checkpoint.ExecuteNonQuery() } finally { $checkpoint.Dispose() }
        try { Invoke-ReleaseMigrations $db $steps; throw 'Accepted an unfinished physical upgrade.' }
        catch { if ($_.Exception.Message -notlike 'Incomplete Copilot interaction ID upgrade*') { throw } }
    }
    Write-Host "Verified Windows configuration, interruption, lock, resume and rerun ($($steps.Count) migrations)."
} finally {
    $db.Dispose()
    try {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
        if ($created) {
            $cmd.CommandText = "ALTER DATABASE [$name] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$name];"
            $null = $cmd.ExecuteNonQuery()
        }
    } finally { $cmd.Dispose(); $master.Dispose() }
}
