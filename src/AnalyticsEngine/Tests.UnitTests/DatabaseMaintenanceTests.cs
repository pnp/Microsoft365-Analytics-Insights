extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using App.ControlPanel.Engine;
using App.ControlPanel.Engine.Models;
using Common.Entities;
using Common.Entities.Licences;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Http.Results;

namespace Tests.UnitTests
{
    [TestClass]
    public class DatabaseMaintenanceTests
    {
        [TestMethod]
        public void ResumingAfterInitialSchema_LeavesDeletionOffAndPointsToAdministration()
        {
            using (var db = ScratchDatabase.Create("MaintenanceResume"))
            {
                new DbMigrator(new Common.Entities.Migrations.Configuration
                {
                    TargetDatabase = new DbConnectionInfo(db.ConnectionString, "Microsoft.Data.SqlClient")
                }).Update("201803011136562_v1");

                var log = new StringWriter();
                DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString }, log.WriteLine);
                Assert.AreEqual(false, db.Scalar("SELECT cleanup_enabled FROM dbo.database_maintenance WHERE id = 1"));
                StringAssert.Contains(log.ToString(), "History cleanup is off.");
                StringAssert.Contains(log.ToString(), "Administration > Service configuration");
            }
        }

        [TestMethod]
        public async Task NewDatabase_DefaultsToOneYear_AndAnOperatorChangeSurvivesReinstallation()
        {
            using (var db = ScratchDatabase.Create("MaintenancePolicy"))
            {
                var info = new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString };
                DatabaseUpgrader.CheckDbUpgraded(info, Console.WriteLine);
                var api = new DatabaseMaintenanceAPIController(() => new AnalyticsEntitiesContext(db.ConnectionString, true, false));
                var policy = ((OkNegotiatedContentResult<DatabaseMaintenanceSettings>)await api.Get()).Content;
                Assert.IsTrue(policy.CleanupEnabled);
                Assert.AreEqual(365, policy.RetentionDays);
                var change = new DatabaseMaintenanceChange { Revision = policy.Revision, CleanupEnabled = false, RetentionDays = 730 };
                var saved = ((OkNegotiatedContentResult<DatabaseMaintenanceSettings>)await api.Save(change)).Content;
                Assert.IsFalse(saved.CleanupEnabled);
                Assert.AreEqual(730, saved.RetentionDays);
                change.CleanupEnabled = true;
                Assert.IsInstanceOfType(await api.Save(change), typeof(ConflictResult));
                DatabaseUpgrader.CheckDbUpgraded(info, Console.WriteLine);
                Assert.AreEqual(false, db.Scalar("SELECT cleanup_enabled FROM dbo.database_maintenance"));
                Assert.AreEqual(730, db.Scalar("SELECT retention_days FROM dbo.database_maintenance"));
            }
        }

        [TestMethod]
        public async Task InvalidOrIncompleteChanges_AreRejectedBeforeAccessingSql()
        {
            var api = new DatabaseMaintenanceAPIController(() => throw new InvalidOperationException());
            foreach (var change in new[]
            {
                null, new DatabaseMaintenanceChange { CleanupEnabled = true, Revision = 0 },
                new DatabaseMaintenanceChange { RetentionDays = 365, Revision = 0 },
                new DatabaseMaintenanceChange { RetentionDays = 365, CleanupEnabled = true },
                new DatabaseMaintenanceChange { RetentionDays = 29, CleanupEnabled = true, Revision = 0 },
                new DatabaseMaintenanceChange { RetentionDays = 3651, CleanupEnabled = true, Revision = 0 }
            })
                Assert.IsInstanceOfType(await api.Save(change), typeof(BadRequestResult));
        }

        [TestMethod]
        public void WeeklyCleanup_UsesUtcCutoffAcrossBatches_PreservesRootsAndProtectedHistory()
        {
            using (var db = ScratchDatabase.Create("MaintenanceCleanup"))
            {
                DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString }, Console.WriteLine);
                db.Execute(@"
CREATE USER ContosoMaintenance WITHOUT LOGIN;
ALTER ROLE db_owner ADD MEMBER ContosoMaintenance;
CREATE USER ContosoRuntime WITHOUT LOGIN;
GRANT EXECUTE TO ContosoRuntime;
ALTER ROLE db_datawriter ADD MEMBER ContosoRuntime;
UPDATE dbo.database_maintenance SET cleanup_enabled = 0, retention_days = 90;
DECLARE @cutoff date = DATEADD(day,-90,CONVERT(date,SYSUTCDATETIME())), @old datetime = '20010101';
INSERT dbo.users(user_name, created_utc) VALUES ('reader@contoso.example', @old);
DECLARE @user int = SCOPE_IDENTITY();
INSERT dbo.license_refresh_runs(completed_utc) VALUES (@old), ('20010201'), ('20010301');
INSERT dbo.license_types(name,sku_id) VALUES (N'Contoso',N'CONTOSO');
INSERT dbo.user_license_history(user_id,license_type_id,valid_from_utc,from_source)
VALUES (@user,SCOPE_IDENTITY(),'20010201',0);
INSERT dbo.teams_user_activity_log(user_id,[date],private_chat_count,team_chat_count,calls_count,meetings_count)
VALUES (@user,DATEADD(second,-1,CAST(@cutoff AS datetime)),0,0,0,0), (@user,@cutoff,0,0,0,0);
INSERT dbo.import_log(import_message, contents, machine_name, time_stamp)
SELECT TOP (2001) 'synthetic', 'sample', 'Contoso', @old FROM sys.all_columns;
INSERT dbo.audit_events(id,time_stamp) VALUES ('00000000-0000-0000-0000-000000000001', @old), ('00000000-0000-0000-0000-000000000002', @cutoff);
INSERT dbo.event_meta_general(event_id) SELECT id FROM dbo.audit_events;
INSERT dbo.copilot_chats(event_id) SELECT id FROM dbo.audit_events;
INSERT dbo.copilot_tool_executions(event_id,copilot_chat_id)
VALUES ('00000000-0000-0000-0000-000000000002','00000000-0000-0000-0000-000000000001');
INSERT dbo.copilot_interaction_sessions(session_ref,user_id) VALUES ('Contoso',@user);
DECLARE @session int = SCOPE_IDENTITY();
INSERT dbo.copilot_interactions(graph_interaction_id,session_id,user_id,created_utc,body_char_count,body_word_count,attachment_count,link_count,mention_count,context_count)
SELECT kind,@session,@user,@old,0,0,0,0,0,0 FROM (VALUES ('body'),('summary'),('expired')) AS x(kind);
INSERT conversation_content.interaction_bodies(interaction_id,created_utc,kind,content_format,char_count,body)
SELECT id,@old,1,1,1,0x41 FROM dbo.copilot_interactions WHERE graph_interaction_id='body';
INSERT conversation_content.response_summaries(interaction_id,created_utc,outcome,model_deployment,summary)
SELECT id,@old,1,'Contoso','Synthetic' FROM dbo.copilot_interactions WHERE graph_interaction_id='summary';
INSERT conversation_content.read_audit(requested_utc,access_path,original_login,database_user,reason_code,scope_from_utc,scope_to_utc,kinds,max_rows)
VALUES (@old,1,'Contoso','Contoso',1,@old,@old,1,10);
INSERT profiling.TraceLogs([Datetime],Message) VALUES (@old,'Synthetic');
INSERT profiling.ActivitiesWeekly(user_id,MetricDate,Metric,[Sum]) VALUES (@user,@old,'old',1),(@user,DATEADD(day,-6,@cutoff),'overlap',1);");

                var denied = Assert.ThrowsException<SqlException>(() => db.Execute(
                    "EXEC (N'DECLARE @removed int; EXEC conversation_content.prune_interaction_history ''20200101'', 2000, @removed OUTPUT;') AS USER = 'ContosoRuntime';"));
                Assert.AreEqual(51000, denied.Number);
                var cleanup = "EXEC (N'" + RunbookSql("SqlCleanup").Replace("'", "''") + "') AS USER = 'ContosoMaintenance';";
                Assert.AreEqual("disabled", db.Scalar(cleanup));
                Assert.AreEqual(2001, db.Scalar("SELECT COUNT(*) FROM dbo.import_log"));
                db.Execute("UPDATE dbo.database_maintenance SET cleanup_enabled = 1, revision = revision + 1;");
                Assert.AreEqual("completed", db.Scalar(cleanup));
                Assert.AreEqual("completed", db.Scalar(cleanup));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM dbo.import_log"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.teams_user_activity_log WHERE [date] = (SELECT pruned_before FROM dbo.database_maintenance)"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.teams_user_activity_log"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.users WHERE user_name='reader@contoso.example'"));
                Assert.AreEqual(2, db.Scalar("SELECT COUNT(*) FROM dbo.license_refresh_runs"), "Keep the tracking start and latest refresh, even if both expired.");
                var trackingBegan = (DateTime)db.Scalar("SELECT MIN(completed_utc) FROM dbo.license_refresh_runs");
                var repaired = (DateTime)db.Scalar("SELECT valid_from_utc FROM dbo.user_license_history WHERE from_source = 0");
                Assert.IsFalse(LicenceHistorySources.HeldBeforeTrackingBegan(0, repaired, trackingBegan));
                Assert.AreEqual(new DateTime(2001, 1, 1), trackingBegan);
                Assert.AreEqual(new DateTime(2001, 3, 1), db.Scalar("SELECT MAX(completed_utc) FROM dbo.license_refresh_runs"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.audit_events"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.event_meta_general"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM dbo.copilot_tool_executions WHERE copilot_chat_id IS NULL"));
                Assert.AreEqual(2, db.Scalar("SELECT COUNT(*) FROM dbo.copilot_interactions"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM conversation_content.interaction_bodies"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM conversation_content.response_summaries"));
                Assert.AreEqual(1, db.Scalar("SELECT COUNT(*) FROM conversation_content.read_audit"));
                Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM profiling.TraceLogs WHERE Message='Synthetic'"));
                Assert.AreEqual("overlap", db.Scalar("SELECT Metric FROM profiling.ActivitiesWeekly"));
                db.Execute(RunbookSql("SqlCmdWeekly"));
            }
        }

        private static string RunbookSql(string variable)
        {
            for (var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var file = Path.Combine(dir.FullName, @"WebJob.Office365ActivityImporter\AutomationPS\ProfilingJobs\Database_Maintenance.ps1");
                if (!File.Exists(file)) continue;
                var match = Regex.Match(File.ReadAllText(file), @"(?ms)^\$" + variable + @" = @['""]\r?\n(.*?)^['""]@");
                Assert.IsTrue(match.Success, variable);
                return match.Groups[1].Value;
            }
            throw new FileNotFoundException("Database maintenance runbook not found.");
        }
    }
}
