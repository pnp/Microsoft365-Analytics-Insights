## AutomationPS
The Azure Automation runbooks for weekly SQL maintenance and optional `profiling` aggregation (see `App.ControlPanel.Engine/SqlExtentions/PROFILING.md`).

The release build copies this folder into Office365ActivityImporter.zip, next to the compiled webjob: the *Copy automation scripts* step of `.github/workflows/build-packages.yml`, which `ci.yml` and `pr.yml` both use. Nothing is added by hand.

So the zip contains:
* SPOInsights.WebJob.Office365ActivityImport.exe
* Common.Entities.dll
* ..
* AutomationPS\ProfilingJobs\Aggregation_Status.ps1
* AutomationPS\ProfilingJobs\Database_Maintenance.ps1
* AutomationPS\ProfilingJobs\Weekly.ps1

The installer unzips the package and finds the three scripts (`ProfilingScriptsLocateTask`). It publishes `Database_Maintenance` and links it to a weekly schedule. The `weekly` mode applies the database history policy from portal Administration before maintaining indexes and statistics. Only deployments with Microsoft 365 usage reports selected also publish the two profiling runbooks.

Use the updated installer to set `DatabaseMaintenanceTarget` before running either maintenance mode. This Automation string variable contains the SQL server, database and detected authentication mode, never credentials. Maintenance reads `SQLCredential` only for SQL login authentication. It does not infer its target or authentication from the optional profiling runbooks' assets.
