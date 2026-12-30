#Requires -Version 5.1

<#
.SYNOPSIS
    Review or update an existing Microsoft 365 Analytics Insights deployment.
.DESCRIPTION
    Preview for existing public-cloud installations, not a new installation.
    Review is offline. No installer executable or release DLL is loaded. Use only
    trusted Windows installer JSON and an independently approved local release.
    TestAppService reads ARM and Kudu. TestDatabase checks the release's SQL chain.
    UpgradeDatabase runs incremental manual migrations, not EF initialisation.
    DeployContent requires Kudu to report both jobs stopped on every instance.
    It publishes the portal and both WebJobs and restarts the site.
    Neither operation changes settings, grants, runbooks or SharePoint.
    ZIP deployment is not a clean of the site. Legacy files with no prior
    deployment manifest may remain. Back up operator files outside the site,
    check for path conflicts before upload and verify obsolete files afterwards.
    A release manifest lists changed files, not just new migrations. If edited
    historical scripts prevent a single verified chain, use the DBA route.
    Never remove entries from an approved manifest to make it run.

    Use 64-bit Windows PowerShell 5.1 (.NET Framework 4.8, included with
    Windows 11) or PowerShell 7.6+, with FullLanguage approval. Start with
    -Action CheckPrerequisites. It needs no configuration or password.
    If policy blocks the script itself, run Get-ExecutionPolicy -List and
    $ExecutionContext.SessionState.LanguageMode in the shell. Ask IT to
    approve the complete bundle. Do not relax policy or application control.
    On a separate signing host, IT can use New-SignedAnalyticsInstaller.ps1
    with an approved code-signing certificate to prepare a signed copy.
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
    committed SQL is not rolled back. Run TestDatabase with the same release.
    UpgradeDatabase skips verified migrations, not individual batches. For an
    interrupted script verify it is safe to start again from its first batch.
    Check Kudu before retrying an upload.
    Verify the portal before restoring the prior WebJobs setting and traffic.
.PARAMETER ConfigPath
    Trusted saved installer JSON. Required except for CheckPrerequisites.
    The password protects secrets, not target names.
.PARAMETER Action
    CheckPrerequisites checks the local host and script bundle, not Azure.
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
.PARAMETER SignerThumbprint
    On Windows, require valid Authenticode signatures from this approved signing
    certificate on the entry point and every helper before loading any helper.
    Obtain the thumbprint independently. Windows policy must protect the entry
    point itself. Certificate validation may use the OS trust network.
.PARAMETER SqlAuthentication
    For TestDatabase and UpgradeDatabase only. The Windows installer detects
    existing server settings; this script uses the saved preference unless
    you explicitly select EntraId or SqlLogin. Confirm the method with the DBA
    and supply the same choice for both actions. Never retries with another identity.
.PARAMETER MaintenanceConfirmed
    Confirms a backup, sizing review, downtime and paused writers for SQL, or
    paused workloads and a maintenance window for content. Does not resume jobs.
.PARAMETER DatabaseReady
    Confirms the existing site's database, extensions and settings match this
    release. Required for content, including releases with no migrations.
.PARAMETER PassThru
    Return a summary without credentials. Target names are still operational data.
.EXAMPLE
    .\Install-AnalyticsInsights.ps1 -Action CheckPrerequisites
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
    [string] $ConfigPath,
    [securestring] $Password,
    [ValidateSet('CheckPrerequisites','Review','TestAppService','TestDatabase','UpgradeDatabase','DeployContent')]
    [string] $Action = 'Review',
    [string] $ReleaseDirectory,
    [ValidatePattern('\A[0-9a-fA-F]{64}\z')][string] $ManifestSha256,
    [ValidatePattern('\A[0-9a-fA-F]{40}\z')][string] $SignerThumbprint,
    [ValidateSet('EntraId','SqlLogin')][string] $SqlAuthentication,
    [switch] $MaintenanceConfirmed,
    [switch] $DatabaseReady,
    [switch] $PassThru
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($ExecutionContext.SessionState.LanguageMode -ne 'FullLanguage') {
    throw 'This preview needs approved FullLanguage PowerShell. Ask your administrator to review it; do not disable application control.'
}
$check = $Action -eq 'CheckPrerequisites'
if ($SqlAuthentication -and $Action -notlike '*Database') { throw 'SqlAuthentication applies only to database actions.' }
if ($check -and ($ConfigPath -or $Password -or $ReleaseDirectory -or $ManifestSha256 -or $MaintenanceConfirmed -or $DatabaseReady)) {
    throw 'CheckPrerequisites needs no configuration, password, release or maintenance options.'
}
if (!$check -and !$ConfigPath) { throw 'Supply -ConfigPath with the trusted Windows installer JSON.' }
if (![Environment]::Is64BitProcess) { throw 'Open a 64-bit PowerShell session, not the x86 shortcut.' }
$desktop = $PSVersionTable.PSEdition -eq 'Desktop'
if ($desktop) {
    $framework = Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -Name Release
    if ($framework -lt 528040) { throw 'Windows PowerShell requires .NET Framework 4.8 or later (included with Windows 11).' }
} elseif ($PSVersionTable.PSVersion -lt [version]'7.6') {
    throw 'Use Windows PowerShell 5.1 (powershell.exe) or PowerShell 7.6+ (pwsh).'
}
$windowsHost = $desktop -or $IsWindows
if ($SignerThumbprint -and !$windowsHost) { throw 'Authenticode verification requires Windows.' }
$helpers = foreach ($name in 'Configuration','Release','Database','AppService') {
    $path = Join-Path $PSScriptRoot "AnalyticsInstaller\$name.ps1"
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing $name.ps1. Restore the complete approved AnalyticsInstaller folder." }
    $path
}
if ($check) {
    Write-Host 'Microsoft 365 Analytics Insights | Workstation prerequisites'
    Write-Host "  Shell        $($PSVersionTable.PSEdition) $($PSVersionTable.PSVersion) | 64-bit | FullLanguage"
    $policy = Get-ExecutionPolicy
    Write-Host "  Policy       $policy (effective; application control also applies)"
    if ($policy -eq 'Restricted') { throw 'Script execution is restricted. Request an approved deployment host from IT.' }
}
if ($windowsHost -and ($check -or $SignerThumbprint)) {
    $unsigned = 0
    foreach ($file in @($PSCommandPath) + $helpers) {
        $signature = Get-AuthenticodeSignature -LiteralPath $file
        $leaf = Split-Path $file -Leaf
        if ($check) { Write-Host "  Signature    $leaf : $($signature.Status)" }
        if ($signature.Status -eq 'NotSigned' -and !$SignerThumbprint) { $unsigned++; continue }
        if ($signature.Status -ne 'Valid' -or ($SignerThumbprint -and $signature.SignerCertificate.Thumbprint -ne $SignerThumbprint)) {
            throw "Signature refused for $leaf. Obtain a complete, trusted bundle from the approved publisher."
        }
    }
    if ($unsigned) {
        if ($unsigned -ne ($helpers.Count + 1) -or $policy -eq 'AllSigned') {
            throw 'Incomplete script signatures. Ask IT to sign and approve the entire bundle.'
        }
        Write-Warning 'Unsigned scripts. Downloaded files may be blocked by RemoteSigned or application control. Ask IT to review or sign all five files.'
    }
}
if ($desktop) {
    Add-Type -AssemblyName System.IO.Compression,System.Runtime.Serialization,System.Xml.Linq
}
if ($check) {
    $null = [IO.Compression.ZipArchive], [System.Data.SqlClient.SqlConnection], [Security.Cryptography.Rfc2898DeriveBytes]
    Write-Host '  Local files  Entry point and four helpers present. ZIP, SQL and password libraries available.'
    Write-Host '  Next         Review the approved configuration with -ConfigPath. Azure access and deployment rights have not been tested.'
    if ($PassThru) { [pscustomobject]@{ Action = $Action; Outcome = 'Checked'; Version = $PSVersionTable.PSVersion; SignerThumbprint = $SignerThumbprint } }
    return
}
foreach ($helper in $helpers) { . $helper }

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
    $savedAuth = $config.SqlAuth
    if ($SqlAuthentication) { $config.SqlAuth = $SqlAuthentication }
    $site = "$($config.Subscription) / $($config.Group) / $($config.App)"
    $database = "$($config.Server).database.windows.net / $($config.Database)"
    Write-Host "  Environment   $($config.Environment) (saved selection)"
    Write-Host "  App Service   $site"
    Write-Host "  Azure SQL     $database (saved preference: $savedAuth)"
    if ($Action -like '*Database') {
        Write-Host "  SQL sign-in   $($config.SqlAuth) (no server detection or automatic fallback)"
    }
    Write-Host "  Config        $($config.Version) | $($config.Network)"
    Write-Host "  Saved imports $($config.ImportNames -join ', ')"
    Write-Host '  Scope         Existing settings, permissions and infrastructure are NOT updated.'
    if ($config.Imports -contains 'WebTraffic') { Write-Host '  SharePoint    Tracker deployment is separate.' }
    if ($config.Imports -contains 'Calls') { Write-Host '  Teams calls   Plan for webhook downtime; notifications may be lost.' }
    if ($config.SqlAuth -eq 'SqlLogin' -and (!$config.SqlPassword -or $config.SqlLogin -isnot [string] -or
        [string]::IsNullOrWhiteSpace($config.SqlLogin))) {
        if ($Action -like '*Database') { throw 'A database action requires the saved SQL login and encrypted password.' }
        Write-Host '  SQL blocked   Saved login or password missing. Confirm the sign-in method with the DBA before a database action.'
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
        $target = if ($Action -like '*Database') { "$database ($($config.SqlAuth))" } else { $site }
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
            SavedSqlAuthentication = $savedAuth; SqlAuthentication = $config.SqlAuth
            Imports = $config.Imports
            Commit = $(if ($release) { $release.Commit })
            ManifestSha256 = $(if ($release) { $release.Hash })
            Migrations = @(if ($release) { foreach ($step in $release.Steps) { $step.Id } })
        }
    }
} finally {
    $config.InstallerSecret.Dispose()
    if ($config.SqlPassword) { $config.SqlPassword.Dispose() }
}
