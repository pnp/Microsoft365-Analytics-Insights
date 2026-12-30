#Requires -Version 5.1

Describe 'Weekly database maintenance' {
    BeforeAll {
        # Run the SQL and control flow unchanged, replacing only Azure Automation sign-in.
        $path = Join-Path $PSScriptRoot '..\..\src\AnalyticsEngine\WebJob.Office365ActivityImporter\AutomationPS\ProfilingJobs\Database_Maintenance.ps1'
        $source = Get-Content -LiteralPath $path -Raw
        $weekly = [scriptblock]::Create($source.Substring($source.IndexOf('$SqlCleanup =')))
        $name = 'ContosoWeekly_' + [guid]::NewGuid().ToString('N')
        $local = 'Server=(localdb)\MSSQLLocalDB;Integrated Security=True;Pooling=False;Encrypt=False;Database='
        function Invoke-FixtureSql($Sql, $Catalog = $name) {
            $db = [System.Data.SqlClient.SqlConnection]::new($local + $Catalog)
            try {
                $db.Open()
                $cmd = $db.CreateCommand()
                $cmd.CommandText = $Sql
                $cmd.ExecuteScalar()
            } finally { $db.Dispose() }
        }
        function Invoke-Weekly {
            $ErrorActionPreference = 'Stop'
            $MaintenanceType = 'weekly'
            $DatabaseConnection = [System.Data.SqlClient.SqlConnection]::new($local + $name)
            & $weekly 3>&1
        }
        Invoke-FixtureSql "CREATE DATABASE [$name]" master
        $created = $true
        Invoke-FixtureSql 'CREATE TABLE dbo.__MigrationHistory (MigrationId nvarchar(150), ContextKey nvarchar(300)); CREATE TABLE dbo.calls (id int);'
        Invoke-FixtureSql @'
CREATE PROCEDURE dbo.IndexOptimize @Databases nvarchar(258), @Indexes nvarchar(50), @FragmentationLow int,
 @FragmentationMedium nvarchar(100), @FragmentationHigh nvarchar(100), @FragmentationLevel1 int,
 @FragmentationLevel2 int, @UpdateStatistics nvarchar(10), @TimeLimit int, @MaxDOP int
AS
 INSERT dbo.calls VALUES (1);
 IF OBJECT_ID('dbo.database_maintenance') IS NOT NULL THROW 51002, 'Private index detail', 1;
 RETURN 0;
'@
    }

    AfterAll {
        if ($created) { Invoke-FixtureSql "DROP DATABASE [$name]" master }
    }

    It 'runs indexes without a retention table before the DBA applies the migration' {
        $output = Invoke-Weekly | Out-String
        $output | Should Match 'History cleanup skipped'
        $output | Should Match 'Index maintenance weekly completed'
        (Invoke-FixtureSql 'SELECT COUNT(*) FROM dbo.calls') | Should Be 1
    }

    It 'retains both safe errors and records failure when both phases fail' {
        Invoke-FixtureSql @'
DELETE dbo.calls;
INSERT dbo.__MigrationHistory VALUES ('202612281500001_DatabaseMaintenance', 'Common.Entities.Migrations.Configuration');
CREATE TABLE dbo.database_maintenance (id int, last_started_utc datetime2, last_result varchar(20));
INSERT dbo.database_maintenance (id) VALUES (1);
'@
        # Missing policy columns produce SQL 207 before the cleanup can delete anything.
        $messages = try { Invoke-Weekly } catch { $_.Exception.Message }
        $text = $messages | Out-String
        $text | Should Match 'History cleanup failed \(SQL error 207\).*Index maintenance failed \(SQL error 51002\)'
        $text | Should Not Match 'Private index detail|Invalid column|retention_days'
        (Invoke-FixtureSql 'SELECT last_result FROM dbo.database_maintenance') | Should Be 'failed'
        (Invoke-FixtureSql 'SELECT COUNT(*) FROM dbo.calls') | Should Be 1
    }
}
