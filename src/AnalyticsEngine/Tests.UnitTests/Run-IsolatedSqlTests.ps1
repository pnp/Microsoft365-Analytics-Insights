# Run after building Tests.UnitTests. Settings come from its appsettings.json, plus any environment variables.
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Filter,
    [ValidatePattern('^[A-Za-z0-9_.-]+$')]
    [string]$LocalDbInstance,
    [string[]]$TestArguments = @()
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$dotnet = Get-Command dotnet -CommandType Application -TotalCount 1
$assemblyName = 'Tests.UnitTests.dll'
$built = Get-ChildItem -Path (Join-Path $PSScriptRoot "bin\$Configuration") -Filter $assemblyName -Recurse -ErrorAction SilentlyContinue |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.DirectoryName 'appsettings.json') } |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $built) { throw "Build Tests.UnitTests in $Configuration first." }
$output = $built.DirectoryName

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
$previousConnections = @{}
$localDb = $null
if (-not $LocalDbInstance) {
    $localDb = Get-Command SqlLocalDB.exe -CommandType Application -TotalCount 1
    $LocalDbInstance = "M365Tests_$id"
}
# Keep the copy under bin so tests that locate sources by walking up from the test assembly still work.
$runDirectory = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot "bin\sql-$id")).FullName
try {
    Copy-Item -Path "$output\*" -Destination $runDirectory -Recurse
    $settings = Get-Content -LiteralPath (Join-Path $runDirectory 'appsettings.json') -Raw | ConvertFrom-Json
    $catalogs = @{
        SPOInsightsEntities = "UT_Run_$id"
        UnitTestingOffice365Services = "UT_Office_$id"
    }
    foreach ($name in $catalogs.Keys) {
        $configured = $settings.ConnectionStrings.$name
        if (-not $configured) {
            throw "The test configuration is missing the '$name' connection string."
        }
        $connection = [System.Data.Common.DbConnectionStringBuilder]::new()
        # PowerShell dot notation would address the builder's dictionary rather than its property.
        $connection.set_ConnectionString($configured)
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
        # AnalyticsConfig reads the environment last, so this overrides appsettings.json and user secrets.
        $variable = "ConnectionStrings__$name"
        $previousConnections[$variable] = [Environment]::GetEnvironmentVariable($variable)
        [Environment]::SetEnvironmentVariable($variable, $connection.get_ConnectionString())
    }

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
    $arguments = @('test', (Join-Path $runDirectory $assemblyName), '--nologo')
    if ($Filter) { $arguments += '--filter', $Filter }
    $testsInvoked = $true
    & $dotnet.Source @arguments @TestArguments
    $exitCode = $LASTEXITCODE
}
finally {
    $env:M365_TEST_SQL_RUN_ID = $previousId
    foreach ($variable in $previousConnections.Keys) {
        [Environment]::SetEnvironmentVariable($variable, $previousConnections[$variable])
    }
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
