#Requires -Version 7.6

<#
.SYNOPSIS
    Review or update an existing Microsoft 365 Analytics Insights deployment.
.DESCRIPTION
    Preview for existing public-cloud installations, not a new installation.
    Review is offline. No installer executable or release DLL is loaded. Use only
    trusted Windows installer JSON and an independently approved local release.
    TestAppService reads ARM and Kudu. TestDatabase checks the release's SQL chain.
    UpgradeDatabase runs incremental manual migrations, not EF initialisation.
    DeployContent publishes the portal and both WebJobs and restarts the site.
    Neither operation changes settings, grants, runbooks or SharePoint.

    Use approved PowerShell 7.6+ (FullLanguage), not Windows PowerShell 5.1.
    Keep the AnalyticsInstaller folder beside this script. No Az, SQL module or
    Azure CLI required. Use trusted 3.6.0-3.8.0 JSON with v2 encrypted secrets.
    For older files have an authorised operator save a new copy in the Windows app.

    For online tests allow HTTPS to Entra and, for App Service, ARM and the
    site's SCM host. The saved deployment identity needs site read and publish;
    deployment also reads app settings and restarts the site. SQL requires a
    direct Azure SQL route, the saved login or installer Entra identity, and
    access to history and schema metadata. Upgrades need DDL and data rights.

    Before upgrading: review release notes and sizing scripts, verify a restore
    point, drain traffic, pause runbooks and all writers, set WEBJOBS_STOPPED=1
    and wait for both jobs to stop. Do not run another deployment concurrently.
    On failure keep writers paused. Check history with the DBA before resuming;
    committed SQL is not rolled back. Check Kudu before retrying an upload.
    Verify the portal before restoring the prior WebJobs setting and traffic.
.PARAMETER ConfigPath
    Trusted saved installer JSON. The password protects secrets, not target names.
.PARAMETER Action
    Review (default) works offline. TestAppService and TestDatabase make read-only
    checks. UpgradeDatabase and DeployContent are independent, confirmed writes.
    Use -WhatIf on either write to inspect the local inputs without connecting.
.PARAMETER Password
    SecureString for the saved Windows configuration. Prompted for if omitted.
.PARAMETER ReleaseDirectory
    Local directory containing release-manifest.json and the selected assets.
    Mandatory for database and content actions. Never follows saved download paths.
.PARAMETER ManifestSha256
    Independently approved SHA-256 of release-manifest.json. Required for writes.
.PARAMETER MaintenanceConfirmed
    Confirms a backup, sizing review, downtime and paused writers for SQL, or
    paused workloads and a maintenance window for content. Does not resume jobs.
.PARAMETER DatabaseReady
    Confirms the existing site's database, extensions and settings match this
    release. Required for content, including releases with no migrations.
.PARAMETER PassThru
    Return a summary without credentials. Target names are still operational data.
.EXAMPLE
    .\Install-AnalyticsInsights.ps1 -ConfigPath .\Contoso.json
.EXAMPLE
    .\Install-AnalyticsInsights.ps1 -ConfigPath .\Contoso.json -ReleaseDirectory .\Release -Action UpgradeDatabase -WhatIf
.EXAMPLE
    .\Install-AnalyticsInsights.ps1 -ConfigPath .\Contoso.json -ReleaseDirectory .\Release -Action DeployContent -WhatIf
.EXAMPLE
    .\Install-AnalyticsInsights.ps1 -ConfigPath .\Contoso.json -Action TestAppService
.EXAMPLE
    .\Install-AnalyticsInsights.ps1 -ConfigPath .\Contoso.json -ReleaseDirectory .\Release -Action TestDatabase
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)][string] $ConfigPath,
    [securestring] $Password,
    [ValidateSet('Review','TestAppService','TestDatabase','UpgradeDatabase','DeployContent')]
    [string] $Action = 'Review',
    [string] $ReleaseDirectory,
    [ValidatePattern('\A[0-9a-fA-F]{64}\z')][string] $ManifestSha256,
    [switch] $MaintenanceConfirmed,
    [switch] $DatabaseReady,
    [switch] $PassThru
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($ExecutionContext.SessionState.LanguageMode -ne 'FullLanguage') {
    throw 'This preview needs approved FullLanguage PowerShell. Ask your administrator to review it; do not disable application control.'
}
. "$PSScriptRoot\AnalyticsInstaller\Configuration.ps1"
. "$PSScriptRoot\AnalyticsInstaller\Release.ps1"
. "$PSScriptRoot\AnalyticsInstaller\Database.ps1"
. "$PSScriptRoot\AnalyticsInstaller\AppService.ps1"

$write = $Action -in 'DeployContent','UpgradeDatabase'
if (!$ReleaseDirectory -and ($ManifestSha256 -or $Action -notin 'Review','TestAppService')) {
    throw 'Supply -ReleaseDirectory with the approved release files.'
}
if ($Action -eq 'TestAppService' -and $ReleaseDirectory) { throw 'TestAppService does not use release files.' }
if (($MaintenanceConfirmed -and !$write) -or ($DatabaseReady -and $Action -ne 'DeployContent')) {
    throw 'Maintenance confirmation applies only to writes. DatabaseReady applies only to DeployContent.'
}
if ($write -and !$WhatIfPreference) {
    if (!$ManifestSha256) { throw 'Supply -ManifestSha256 from your approved release record.' }
    if (!$MaintenanceConfirmed) { throw 'Read the maintenance checklist in Get-Help before supplying -MaintenanceConfirmed.' }
    if ($Action -eq 'DeployContent' -and !$DatabaseReady) { throw 'Verify the database and settings for this build before supplying -DatabaseReady.' }
}

Write-Host "`nMicrosoft 365 Analytics Insights | Existing installation | $Action"
$config = Read-AnalyticsConfiguration $ConfigPath $Password
try {
    $site = "$($config.Subscription) / $($config.Group) / $($config.App)"
    $database = "$($config.Server).database.windows.net / $($config.Database)"
    Write-Host "  Environment   $($config.Environment) (saved selection)"
    Write-Host "  App Service   $site"
    Write-Host "  Azure SQL     $database ($($config.SqlAuth))"
    Write-Host "  Config        $($config.Version) | $($config.Network)"
    Write-Host "  Saved imports $($config.ImportNames -join ', ')"
    Write-Host '  Scope         Existing settings, permissions and infrastructure are NOT updated.'
    if ($config.Imports -contains 'WebTraffic') { Write-Host '  SharePoint    Tracker deployment is separate.' }
    if ($config.Imports -contains 'Calls') { Write-Host '  Teams calls   Plan for webhook downtime; notifications may be lost.' }
    if ($config.SqlAuth -eq 'SqlLogin' -and (!$config.SqlPassword -or $config.SqlLogin -isnot [string] -or
        [string]::IsNullOrWhiteSpace($config.SqlLogin))) {
        if ($Action -like '*Database') { throw 'A database action requires the saved SQL login and encrypted password.' }
        Write-Host '  SQL blocked   Saved login or password missing. Database actions cannot run with this file.'
    }

    $release = $null
    if ($ReleaseDirectory) {
        $release = Read-AnalyticsRelease $ReleaseDirectory $ManifestSha256 $Action
        Write-Host "  Release       $($release.Commit)"
        Write-Host "  Manifest      $($release.Hash)"
        if (!$ManifestSha256) { Write-Host '  Trust         No approved digest supplied. Checksums alone do not establish provenance.' }
        if ($release.Steps.Count) {
            Write-Host "  SQL baseline  $($release.Steps[0].Previous)"
            foreach ($step in $release.Steps) { Write-Host "             -> $($step.Id)" }
        } elseif ($Action -eq 'DeployContent') {
            Write-Host '  Database      Not checked by this action. Confirm compatibility separately before publishing.'
        } else {
            Write-Host '  SQL           No incremental migrations listed. Existing schema not checked.'
        }
    }

    $outcome = 'Reviewed'
    if ($Action -eq 'Review') {
        Write-Host "`nOffline review only. No connection or change made."
        Write-Host 'Next: -Action TestAppService, then -Action TestDatabase for a release with migrations.'
        Write-Host 'Preview UpgradeDatabase and DeployContent separately with -WhatIf. See Get-Help -Full for the checklist.'
    } else {
        $target = if ($Action -like '*Database') { $database } else { $site }
        $operation = switch ($Action) {
            'TestAppService'  { 'Check App Service and Kudu access' }
            'TestDatabase'    { 'Read SQL migration readiness' }
            'UpgradeDatabase' { "Apply incremental SQL for $($release.Commit); no rollback or restart" }
            'DeployContent'   { "Replace portal and both WebJobs with $($release.Commit) and restart site; jobs stay paused" }
        }
        $outcome = if ($WhatIfPreference) { 'Preview' } else { 'Cancelled' }
        if ($write) {
            Write-Host '  Maintenance   Keep traffic and all writers paused until the database, content and settings match.'
        }
        if ($PSCmdlet.ShouldProcess("$($config.Environment): $target", $operation)) {
            if ($Action -like '*Database') {
                Invoke-AnalyticsDatabase $config $release.Steps -Apply:$write
            } else {
                Invoke-AnalyticsAppService $config $release -Publish:$write
            }
            $outcome = 'Completed'
        }
        Write-Host "`n${Action}: $outcome"
    }
    if ($PassThru) {
        [pscustomobject]@{
            Action = $Action; Outcome = $outcome; Environment = $config.Environment; AppService = $site; Database = $database
            Imports = $config.Imports; Commit = ${release}?.Commit; ManifestSha256 = ${release}?.Hash
            Migrations = @(foreach ($step in ${release}?.Steps) { $step.Id })
        }
    }
} finally {
    $config.InstallerSecret.Dispose()
    $null = $config.SqlPassword?.Dispose()
}
