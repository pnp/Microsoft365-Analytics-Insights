using App.ControlPanel.Engine;
using App.ControlPanel.Engine.Entities;
using App.ControlPanel.Engine.InstallerTasks;
using App.ControlPanel.Engine.Models;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;

namespace Tests.UnitTests.InstallTests
{
    [TestClass]
    public class InstallerProcessLaunchTests
    {
        [DataTestMethod]
        [DataRow(true, true, 5)]
        [DataRow(true, false, 1260)]
        [DataRow(false, true, 577)]
        [DataRow(false, false, 5)]
        [DataRow(true, true, 225)]
        [DataRow(false, true, 226)]
        public async Task BlockedDownloadedInstaller_ContinuesDeploymentAndRemovesWebJobsPause(
            bool upgradeSchema, bool installContent, int nativeError)
        {
            using (var arm = new SqlAuthenticationDetectionTests.SqlArmFixture())
            {
                var config = new SolutionInstallConfig { SQLServerAdminPassword = "synthetic-password" };
                config.TasksConfig.UpgradeSchema = upgradeSchema;
                var server = (await arm.Server.GetAsync()).Value;
                var database = (await server.GetSqlDatabases().GetAsync("analytics")).Value;
                var logger = new CapturingLogger();
                var tasks = new LaunchControlledTasks(config, new DatabasePaaSInfo(server, database, config), logger,
                    process => { throw new Win32Exception(nativeError); });
                var stages = new List<string>();
                var settings = new Dictionary<string, string>();
                Func<string, Task> stage = name => { stages.Add(name); return Task.CompletedTask; };

                await ConfigureAzureComponentsTasks.RunUpgradeDeploymentAsync(installContent, upgradeSchema,
                    () => { ConfigureAzureComponentsTasks.PauseUpgradeWebJobs(settings); return stage("pause"); },
                    () => { ConfigureAzureComponentsTasks.ResumeUpgradeWebJobs(settings); return stage("resume"); },
                    () => stage("stop"), () => stage("start"),
                    () => tasks.UpdateSqlDatabaseSchemaAndDataFromDownloadedInstaller(tasks.Executable, new InstallLogCapture()),
                    () => stage("content"), logger, schemaUpgradeDeferred: () => tasks.SchemaUpgradeDeferred);
                stages.Add("remaining-tasks");

                Assert.AreEqual(upgradeSchema ? 2 : 1, tasks.Launches, "Registration is independent of the schema checkbox.");
                Assert.AreEqual(upgradeSchema, tasks.SchemaUpgradeDeferred);
                Assert.AreEqual(installContent, stages.Contains("content"));
                Assert.AreEqual(installContent || upgradeSchema, stages.Contains("resume"));
                Assert.IsFalse(settings.ContainsKey("WEBJOBS_STOPPED"));
                Assert.AreEqual("remaining-tasks", stages.Last());
                Assert.IsTrue(logger.Lines.Any(l => l.Level == LogLevel.Warning && l.Message.Contains("not registered")));
                Assert.AreEqual(upgradeSchema, logger.Lines.Any(l => l.Level == LogLevel.Error && l.Message.Contains("Database initialisation did not run")));
                Assert.IsFalse(logger.Lines.Any(l => l.Level == LogLevel.Critical));
                Assert.IsFalse(logger.Lines.Any(l => l.Message.Contains("synthetic-password")));
                // The install summary keeps only the first 240 characters of a warning, so the cause has to come early.
                var summary = new InstallSummary();
                foreach (var line in logger.Lines) summary.Capture(line.Level, line.Message);
                var launchFailures = summary.Entries.Where(e => e.Message.Contains("nativeError=")).ToList();
                Assert.IsTrue(launchFailures.Count > 0);
                var antivirus = nativeError == 225 || nativeError == 226;
                foreach (var failure in launchFailures)
                {
                    Assert.AreEqual(antivirus, failure.Message.Contains("antivirus"), failure.Message);
                    Assert.AreEqual(!antivirus, failure.Message.Contains("application-control policy"), failure.Message);
                }
                if (upgradeSchema)
                {
                    Assert.IsFalse(logger.Lines.Any(l => l.Message.Contains("outcome=Succeeded")));
                    Assert.IsTrue(logger.Lines.Any(l => l.Message.Contains("outcome=Deferred")));
                    StringAssert.Contains(logger.Lines.Single(l => l.Level == LogLevel.Error).Message, "manual SQL");
                }
                Assert.IsFalse(File.Exists(tasks.RegistrationFile), "The temporary registration payload must be removed after a blocked launch.");
            }
        }

        [TestMethod]
        public async Task BlockedDownloadedInstaller_DoesNotDeployContentOverAnInterruptedInteractionUpgrade()
        {
            using (var db = ScratchDatabase.CreateMigrated("BlockedUpgrade"))
            using (var arm = new SqlAuthenticationDetectionTests.SqlArmFixture())
            {
                db.Execute(@"UPDATE dbo.__MigrationHistory SET ContextKey = 'Contoso.Other' WHERE MigrationId = '202612221200001_WidenCopilotInteractionIds';
CREATE TABLE dbo.copilot_interaction_id_upgrade (seq int);");
                var config = new SolutionInstallConfig { SQLServerAdminPassword = "synthetic-password" };
                var server = (await arm.Server.GetAsync()).Value;
                var database = (await server.GetSqlDatabases().GetAsync("analytics")).Value;
                var logger = new CapturingLogger();
                var tasks = new LaunchControlledTasks(config, new DatabasePaaSInfo(server, database, config), logger,
                    process => { throw new Win32Exception(1260); });
                var deployed = false;
                var resumed = false;
                var failure = await Assert.ThrowsExceptionAsync<UnexpectedInstallException>(() =>
                    ConfigureAzureComponentsTasks.RunUpgradeDeploymentAsync(true, true,
                        () => Task.CompletedTask, () => { resumed = true; return Task.CompletedTask; },
                        () => Task.CompletedTask, () => Task.CompletedTask,
                        () => tasks.UpdateSqlDatabaseSchemaAndDataFromDownloadedInstaller(tasks.Executable, new InstallLogCapture()),
                        () => { deployed = true; return Task.CompletedTask; }, logger,
                        preflight: () => tasks.CheckDatabaseSizeBeforeUpgradeAsync(db.ConnectionString)));
                StringAssert.Contains(failure.Message, "write guards");
                Assert.AreEqual(1, tasks.Launches);
                Assert.IsFalse(deployed);
                Assert.IsTrue(resumed);
            }
        }

        [TestMethod]
        public async Task RunningMigrationFailure_RemainsFatalAndDoesNotDeployContent()
        {
            using (var arm = new SqlAuthenticationDetectionTests.SqlArmFixture())
            {
                var config = new SolutionInstallConfig { SQLServerAdminPassword = "synthetic-password" };
                var server = (await arm.Server.GetAsync()).Value;
                var database = (await server.GetSqlDatabases().GetAsync("analytics")).Value;
                var logger = new CapturingLogger();
                var tasks = new LaunchControlledTasks(config, new DatabasePaaSInfo(server, database, config), logger, process =>
                {
                    process.StartInfo.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                        @"WindowsPowerShell\v1.0\powershell.exe");
                    process.StartInfo.Arguments = "-NoProfile -NonInteractive -Command \"Write-Output 'Synthetic migration failure'; exit 7\"";
                    process.Start();
                });
                var deployed = false;
                var resumed = false;
                var restarted = false;
                await Assert.ThrowsExceptionAsync<UnexpectedInstallException>(() =>
                    ConfigureAzureComponentsTasks.RunUpgradeDeploymentAsync(true, true,
                        () => Task.CompletedTask, () => { resumed = true; return Task.CompletedTask; },
                        () => Task.CompletedTask, () => { restarted = true; return Task.CompletedTask; },
                        () => tasks.UpdateSqlDatabaseSchemaAndDataFromDownloadedInstaller(tasks.Executable, new InstallLogCapture()),
                        () => { deployed = true; return Task.CompletedTask; }, logger,
                        schemaUpgradeDeferred: () => tasks.SchemaUpgradeDeferred));
                Assert.IsFalse(tasks.SchemaUpgradeDeferred);
                Assert.IsTrue(restarted);
                Assert.IsFalse(deployed);
                Assert.IsTrue(resumed, "A failed migration must not strand WEBJOBS_STOPPED.");
                Assert.AreEqual(1, tasks.Launches, "Registration must not follow a failed migration.");
            }
        }

        [TestMethod]
        public async Task CancelDuringBlockedLaunch_DoesNotContinueToRegistration()
        {
            using (var cancellation = new CancellationTokenSource())
            using (var arm = new SqlAuthenticationDetectionTests.SqlArmFixture())
            {
                var config = new SolutionInstallConfig { SQLServerAdminPassword = "synthetic-password" };
                var server = (await arm.Server.GetAsync()).Value;
                var database = (await server.GetSqlDatabases().GetAsync("analytics")).Value;
                var tasks = new LaunchControlledTasks(config, new DatabasePaaSInfo(server, database, config), new CapturingLogger(),
                    process => { cancellation.Cancel(); throw new Win32Exception(5); })
                { CancellationToken = cancellation.Token };
                await Assert.ThrowsExceptionAsync<OperationCanceledException>(() =>
                    tasks.UpdateSqlDatabaseSchemaAndDataFromDownloadedInstaller(tasks.Executable, new InstallLogCapture()));
                Assert.AreEqual(1, tasks.Launches);
                Assert.IsFalse(tasks.SchemaUpgradeDeferred);
            }
        }

        /// <summary>
        /// The downloaded app's standard output and standard error are each read on a thread of their own, and both log,
        /// so the install log registered in the database is written from several threads at once. A plain list lost
        /// messages, or threw, when two arrived together (#852 R11-13).
        /// </summary>
        [TestMethod]
        public void InstallLog_KeepsEveryMessageWrittenFromManyThreadsAtOnce()
        {
            const int writers = 8, perWriter = 20000;
            var capture = new InstallLogCapture();
            var logger = new InstallLogCapturingLogger(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, capture);

            Parallel.For(0, writers, new ParallelOptions { MaxDegreeOfParallelism = writers }, writer =>
            {
                for (var line = 0; line < perWriter; line++)
                {
                    logger.LogInformation("writer {Writer} line {Line}", writer, line);
                    if (line % 2000 == 0)
                    {
                        // Reading while others write, as registering the log does.
                        Assert.IsTrue(capture.Snapshot().All(e => e != null && e.Text != null), "A torn entry was captured.");
                    }
                }
            });

            var captured = capture.Snapshot();
            Assert.AreEqual(writers * perWriter, captured.Count, "Messages were lost.");
            Assert.AreEqual(writers * perWriter, captured.Select(e => e.Text).Distinct().Count(), "Messages were duplicated or overwritten.");
        }

        [DataTestMethod]
        [DataRow("win32")]
        [DataRow("access")]
        [DataRow("security")]
        public void BlockedBrowserLaunch_LogsManualUrlAndDoesNotThrow(string failure)
        {
            var logger = new CapturingLogger();
            const string url = "https://contoso.azurewebsites.net/";
            SolutionInstaller.OpenAdminSite(logger, url, target =>
            {
                Assert.AreEqual(url, target);
                if (failure == "win32") throw new Win32Exception(5);
                if (failure == "access") throw new UnauthorizedAccessException();
                throw new SecurityException();
            });
            StringAssert.Contains(logger.Single(LogLevel.Warning), url);
            StringAssert.Contains(logger.Single(LogLevel.Warning), "manually");
        }

        private sealed class LaunchControlledTasks : SqlInstallerTasks
        {
            private readonly Action<Process> _launch;
            internal FileInfo Executable { get; } = new FileInfo(@"C:\Contoso\AnalyticsInstaller.exe");
            internal int Launches { get; private set; }
            internal string RegistrationFile { get; private set; }

            internal LaunchControlledTasks(SolutionInstallConfig config, DatabasePaaSInfo database, ILogger logger, Action<Process> launch)
                : base(config, new FileInfo(@"C:\Contoso\AnalyticsInstaller.exe"), database, logger,
                    "Synthetic operator", connection => Task.FromResult(true))
            {
                _launch = launch;
            }

            internal override void StartChildProcess(Process process)
            {
                Launches++;
                if (process.StartInfo.Arguments.StartsWith(InstallerConstants.PARAM_REGISTERCONFIG + " ", StringComparison.Ordinal))
                {
                    var encoded = process.StartInfo.Arguments.Substring(InstallerConstants.PARAM_REGISTERCONFIG.Length + 1);
                    RegistrationFile = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                    Assert.IsTrue(File.Exists(RegistrationFile));
                }
                _launch(process);
            }
        }
    }
}
