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
$PSNativeCommandUseErrorActionPreference = $false
$vstest = Get-Command $VSTestPath -CommandType Application -TotalCount 1
$output = Join-Path $PSScriptRoot "bin\$Configuration"
$assemblyName = 'Tests.UnitTests.dll'
if (-not (Test-Path -LiteralPath (Join-Path $output "$assemblyName.config"))) {
    throw "Build Tests.UnitTests in $Configuration and prepare its generated configuration first."
}

function Remove-RemainingTestCatalogs([string]$Instance) {
    # Deleting an instance does not necessarily remove database files outside its instance directory.
    $connection = [System.Data.SqlClient.SqlConnection]::new(
        "Data Source=(localdb)\$Instance;Initial Catalog=master;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=30;Pooling=False")
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        try {
            $command.CommandTimeout = 60
            $command.CommandText = 'SELECT QUOTENAME(name) FROM sys.databases WHERE database_id > 4;'
            $reader = $command.ExecuteReader()
            try {
                $remaining = @(while ($reader.Read()) { $reader.GetString(0) })
            } finally {
                $reader.Dispose()
            }
            foreach ($catalog in $remaining) {
                $command.CommandText = "ALTER DATABASE $catalog SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE $catalog;"
                $command.ExecuteNonQuery() | Out-Null
            }
        } finally {
            $command.Dispose()
        }
    } finally {
        $connection.Dispose()
    }
}

$id = [Guid]::NewGuid().ToString('N')
$ownedInstance = $false
$testsInvoked = $false
$exitCode = 1
$previousId = $env:M365_TEST_SQL_RUN_ID
$localDb = $null
if (-not $LocalDbInstance) {
    $localDb = Get-Command SqlLocalDB.exe -CommandType Application -TotalCount 1
    $LocalDbInstance = "M365Tests_$id"
}
# Keep the copy under bin so tests that locate sources by walking up from the test assembly still work.
$runDirectory = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot "bin\sql-$id")).FullName
try {
    Copy-Item -Path "$output\*" -Destination $runDirectory -Recurse
    $configPath = Join-Path $runDirectory "$assemblyName.config"
    $config = [xml]::new()
    $config.PreserveWhitespace = $true
    $config.Load($configPath)
    $analytics = @($config.configuration.connectionStrings.add | Where-Object { $_.name -in 'Resources_AnalyticsDatabase', 'SPOInsightsEntities' })
    if (!$analytics.Count) { throw 'The generated test configuration is missing the analytics connection string.' }
    $catalogs = @{ UnitTestingOffice365Services = "UT_Office_$id" }
    # Both aliases, if present, must be isolated even when a test switches configuration.
    foreach ($entry in $analytics) {
        $catalogs[$entry.name] = "UT_Run_$id"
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
        foreach ($alias in 'Server', 'Address', 'Addr', 'Network Address') {
            $connection.Remove($alias) | Out-Null
        }
        $connection['Data Source'] = "(localdb)\$LocalDbInstance"
        $entry.SetAttribute('connectionString', $connection.get_ConnectionString())
    }
    $config.Save($configPath)

    if ($localDb) {
        $instances = & $localDb.Source info
        if ($LASTEXITCODE -ne 0 -or $instances -contains $LocalDbInstance) {
            throw "Could not reserve a new LocalDB instance '$LocalDbInstance'."
        }
        & $localDb.Source create $LocalDbInstance
        if ($LASTEXITCODE -ne 0) { throw "Could not create LocalDB instance '$LocalDbInstance'." }
        $ownedInstance = $true
        & $localDb.Source start $LocalDbInstance
        if ($LASTEXITCODE -ne 0) { throw "Could not start LocalDB instance '$LocalDbInstance'." }
    }

    $env:M365_TEST_SQL_RUN_ID = $id
    $arguments = @((Join-Path $runDirectory $assemblyName), '/Platform:x64')
    if ($Filter) { $arguments += "/TestCaseFilter:$Filter" }
    $testsInvoked = $true
    & $vstest.Source @arguments @VSTestArguments
    $exitCode = $LASTEXITCODE
}
finally {
    $env:M365_TEST_SQL_RUN_ID = $previousId
    try {
        if ($ownedInstance) {
            if ($testsInvoked) { Remove-RemainingTestCatalogs $LocalDbInstance }
            & $localDb.Source stop $LocalDbInstance
            if ($LASTEXITCODE -ne 0) { throw 'Stopping the instance failed.' }
            & $localDb.Source delete $LocalDbInstance
            if ($LASTEXITCODE -ne 0) { throw 'Deleting the instance failed.' }
        }
    } catch {
        Write-Warning "Could not clean up the owned LocalDB instance '$LocalDbInstance': $_" -WarningAction Continue
        if ($exitCode -eq 0) { $exitCode = 1 }
    }
    try {
        Remove-Item -LiteralPath $runDirectory -Recurse -Force
    } catch {
        Write-Warning "Could not remove the staged test binaries: $_" -WarningAction Continue
        if ($exitCode -eq 0) { $exitCode = 1 }
    }
}
exit $exitCode
