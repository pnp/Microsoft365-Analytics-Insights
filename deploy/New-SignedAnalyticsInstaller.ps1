#Requires -Version 5.1

<#
.SYNOPSIS
    Stage a reviewed installer for enterprise distribution on a Windows signing host.
.DESCRIPTION
    Run only on an approved source revision. Signs copies of the five operator
    scripts, never the source files. Uses the supplied Windows code-signing
    certificate without exporting the private key or changing trust or policy.
    The destination must be new and its parent must exist. If your organisation
    requires a timestamp, supply its approved Authenticode timestamp service.
.EXAMPLE
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$approvedThumbprint"
    .\New-SignedAnalyticsInstaller.ps1 -Certificate $cert -Destination .\Signed -WhatIf
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)][Security.Cryptography.X509Certificates.X509Certificate2] $Certificate,
    [Parameter(Mandatory)][string] $Destination,
    [uri] $TimestampServer
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -and !$IsWindows) { throw 'Sign the installer on Windows.' }
if (!$Certificate.HasPrivateKey) { throw 'Select an approved code-signing certificate with its private key on the signing host.' }
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$parent = Split-Path $output -Parent
if (!(Test-Path -LiteralPath $parent -PathType Container) -or (Test-Path -LiteralPath $output)) {
    throw 'Choose a new destination folder inside an existing directory.'
}
$files = @(
    'Install-AnalyticsInsights.ps1'
    'AnalyticsInstaller\Configuration.ps1'
    'AnalyticsInstaller\Release.ps1'
    'AnalyticsInstaller\Database.ps1'
    'AnalyticsInstaller\AppService.ps1'
)
$options = @{ Certificate = $Certificate; HashAlgorithm = 'SHA256'; Confirm = $false }
if ($TimestampServer) { $options.TimestampServer = $TimestampServer.AbsoluteUri }
if (!$PSCmdlet.ShouldProcess($output, "Sign five installer scripts with certificate $($Certificate.Thumbprint)")) { return }

# Only expose the requested output after every file verifies on this host.
$staging = Join-Path $parent ('.analytics-sign-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $staging
try {
    $null = New-Item -ItemType Directory -Path (Join-Path $staging 'AnalyticsInstaller')
    foreach ($relative in $files) {
        $copy = Join-Path $staging $relative
        [IO.File]::Copy((Join-Path $PSScriptRoot $relative), $copy)
        # File.Copy preserves read-only attributes from the distribution.
        [IO.FileInfo]::new($copy).IsReadOnly = $false
        $null = Set-AuthenticodeSignature -LiteralPath $copy @options
        $signature = Get-AuthenticodeSignature -LiteralPath $copy
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $Certificate.Thumbprint -or
            ($TimestampServer -and !$signature.TimeStamperCertificate)) {
            throw "Could not verify $relative ($($signature.Status)). Check publisher trust and the requested timestamp."
        }
    }
    [IO.Directory]::Move($staging, $output)
    Write-Host "Signed five scripts in $output. Verify with -Action CheckPrerequisites -SignerThumbprint $($Certificate.Thumbprint) on the operator host."
} finally {
    if (Test-Path -LiteralPath $staging) {
        foreach ($relative in $files) { [IO.File]::Delete((Join-Path $staging $relative)) }
        $subfolder = Join-Path $staging 'AnalyticsInstaller'
        if (Test-Path -LiteralPath $subfolder) { [IO.Directory]::Delete($subfolder) }
        [IO.Directory]::Delete($staging)
    }
}
