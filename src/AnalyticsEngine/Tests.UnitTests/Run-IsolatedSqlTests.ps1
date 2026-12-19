# Run from a Developer PowerShell for Visual Studio after preparing the generated test config.
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Filter,
    [ValidatePattern('^[A-Za-z0-9_.-]+$')]
    [string]$LocalDbInstance,
    [string]$VSTestPath = 'vstest.console.exe',
    [string[]]$VSTestArguments = @()
)

$ErrorActionPreference = 'Stop'
$vstest = Get-Command $VSTestPath -CommandType Application
$output = Join-Path $PSScriptRoot "bin\$Configuration"
$assemblyName = 'Tests.UnitTests.dll'
if (-not (Test-Path -LiteralPath (Join-Path $output "$assemblyName.config"))) {
    throw "Build Tests.UnitTests in $Configuration and prepare its generated configuration first."
}

$id = [Guid]::NewGuid().ToString('N')
$previousId = $env:M365_TEST_SQL_RUN_ID
# Keep the copy under bin so tests that locate sources by walking up from the test assembly still work.
$runDirectory = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot "bin\sql-$id")).FullName
try {
    Copy-Item -Path "$output\*" -Destination $runDirectory -Recurse
    $configPath = Join-Path $runDirectory "$assemblyName.config"
    $config = [xml]::new()
    $config.PreserveWhitespace = $true
    $config.Load($configPath)
    $catalogs = @{
        SPOInsightsEntities = "UT_Run_$id"
        UnitTestingOffice365Services = "UT_Office_$id"
    }
    foreach ($name in $catalogs.Keys) {
        $entry = $config.SelectSingleNode("/configuration/connectionStrings/add[@name='$name']")
        if (-not $entry) {
            throw "The generated test configuration is missing the '$name' connection string."
        }
        $connection = [System.Data.Common.DbConnectionStringBuilder]::new()
        # PowerShell dot notation would address the builder's dictionary rather than its property.
        $connection.set_ConnectionString($entry.GetAttribute('connectionString'))
        $connection.Remove('Database') | Out-Null
        $connection['Initial Catalog'] = $catalogs[$name]
        # A new LocalDB catalog can take longer to open while another run provisions its schema.
        if (-not ($connection.ContainsKey('Connect Timeout') -or
                  $connection.ContainsKey('Connection Timeout') -or
                  $connection.ContainsKey('Timeout'))) {
            $connection['Connect Timeout'] = 60
        }
        if ($LocalDbInstance) {
            foreach ($alias in 'Server', 'Address', 'Addr', 'Network Address') {
                $connection.Remove($alias) | Out-Null
            }
            $connection['Data Source'] = "(localdb)\$LocalDbInstance"
        }
        $entry.SetAttribute('connectionString', $connection.get_ConnectionString())
    }
    $config.Save($configPath)

    $env:M365_TEST_SQL_RUN_ID = $id
    $arguments = @((Join-Path $runDirectory $assemblyName), '/Platform:x64')
    if ($Filter) { $arguments += "/TestCaseFilter:$Filter" }
    & $vstest.Source @arguments @VSTestArguments
    $exitCode = $LASTEXITCODE
}
finally {
    $env:M365_TEST_SQL_RUN_ID = $previousId
    Remove-Item -LiteralPath $runDirectory -Recurse -Force
}
exit $exitCode
