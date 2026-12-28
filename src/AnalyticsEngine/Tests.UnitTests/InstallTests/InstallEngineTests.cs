using App.ControlPanel.Engine;
using App.ControlPanel.Engine.Entities;
using App.ControlPanel.Engine.InstallerTasks;
using App.ControlPanel.Engine.InstallerTasks.Tasks;
using App.ControlPanel.Engine.Models;
using App.ControlPanel.Engine.SharePointModelBuilder;
using App.ControlPanel.Engine.SharePointModelBuilder.ValueLookups;
using Azure;
using Azure.Core;
using Azure.Identity;
using CloudInstallEngine;
using CloudInstallEngine.Models;
using Common.Entities.Config;
using Common.Entities.Installer;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tests.UnitTests.InstallTests;

namespace Tests.UnitTests
{
    /// <summary>
    /// Most of these tests are disabled in release mode until someone can figure out a way to run without interactive login so DevOps releases don't fail
    /// </summary>
    [TestClass]
    public class InstallEngineTests
    {
        ILogger _logger;
        public InstallEngineTests()
        {
            var loggerFactory = LoggerFactory.Create(builder => builder.AddConsole());

            _logger = loggerFactory.CreateLogger("");
        }

        SolutionInstallConfig GetSolutionInstallConfig(bool random)
        {
            string NAME = "o365advanalyticsunittest";
            if (random)
            {
                NAME += DateTime.Now.Ticks;
            }
            var azureAuthSettings = new AzureTestsConfigReader();
            var runtimeAuth = new AppConfig();
            var testConfig = new SolutionInstallConfig()
            {
                ResourceGroupName = "UnitTestsRG",
                AzureLocation = AzureLocation.WestEurope,
                AppInsightsName = NAME,
                AppServicePlanName = NAME,
                AppInsightsWorkspaceName = NAME,
                AppServiceWebAppName = NAME,
                CognitiveServicesEnabled = false,
                KeyVaultName = NAME,
                StorageAccountName = NAME,
                SQLServerDatabaseName = NAME,
                SQLServerName = NAME,
                SQLServerAdminUsername = NAME,
                SQLServerAdminPassword = "Corp123!",
                ServiceBusName = NAME,
                Subscription = new App.ControlPanel.Engine.Entities.AzureSubscription(azureAuthSettings.SubId, "Test sub"),
                ActivityAccount = new App.ControlPanel.Engine.Entities.AppRegistrationCredentials
                {
                    ClientId = runtimeAuth.ClientID,
                    DirectoryId = runtimeAuth.TenantGUID.ToString(),
                    Secret = runtimeAuth.ClientSecret
                },
                InstallerAccount = new App.ControlPanel.Engine.Entities.AppRegistrationCredentials
                {
                    ClientId = azureAuthSettings.ClientID,
                    Secret = azureAuthSettings.ClientSecret,
                    DirectoryId = azureAuthSettings.TenantGUID
                },
                SolutionConfig = new TargetSolutionConfig()

            };
            return testConfig;
        }

        [TestMethod]
        public void ExistingSolutionInstallConfigFileOpen()
        {
            // Try and load a pre-saved config file. 
            var configValidPassword = SolutionInstallConfig.LoadFromJson(Properties.Resources.TestInstallerConfig, "Corp123!");
            Assert.IsNotNull(configValidPassword);
            Assert.IsTrue(configValidPassword.DecryptedOk);

            var configInvalidPassword = SolutionInstallConfig.LoadFromJson(Properties.Resources.TestInstallerConfig, "weeeeee");
            Assert.IsNotNull(configInvalidPassword);
            Assert.IsFalse(configInvalidPassword.DecryptedOk);

        }

        [TestMethod]
        public void LegacyRedisConfigPropertiesLoadAndAreNotReserialized()
        {
            const string legacyJson = @"{
                ""ResourceGroupName"": ""ContosoAnalytics"",
                ""StorageAccountName"": ""contosoanalytics"",
                ""SQLServerName"": ""contoso-sql"",
                ""SQLServerDatabaseName"": ""Analytics"",
                ""RedisName"": ""contoso-redis"",
                ""NetworkConfig"": {
                    ""CustomEndpointNames"": {
                        ""Redis"": ""pe-contoso-redis"",
                        ""Storage"": ""pe-contoso-storage""
                    }
                },
                ""ConfigSchemaVersion"": ""2.6.0""
            }";

            var result = SolutionInstallConfig.LoadFromJson(legacyJson, "synthetic-password");
            Assert.IsNotNull(result.Config);

            var serialized = result.Config.ToJson("synthetic-password");
            Assert.IsFalse(serialized.Contains("RedisName"), "Removed RedisName must not be written back to saved configs.");
            Assert.IsFalse(serialized.Contains(@"""Redis"""), "Removed CustomEndpointNames.Redis must not be written back to saved configs.");
            StringAssert.Contains(serialized, "pe-contoso-storage");
        }

        [TestMethod]
        public void NewConfigSchemaVersionMarksVersion2Secrets()
        {
            Assert.AreEqual(BaseSolutionInstallConfig.CurrentConfigSchemaVersion, new SolutionInstallConfig().ConfigSchemaVersion);
            Assert.IsTrue(BaseSolutionInstallConfig.CurrentConfigSchemaVersion >= new Version(3, 6, 0),
                "Version 2 secrets require schema version 3.6.0 or later.");
        }

        [TestMethod]
        public void AReSavedOlderConfig_IsStampedWithTheCurrentSchemaVersion()
        {
            const string legacyJson = @"{
                ""ResourceGroupName"": ""ContosoAnalytics"",
                ""RedisName"": ""contoso-redis"",
                ""ConfigSchemaVersion"": ""2.6.0""
            }";

            var config = SolutionInstallConfig.LoadFromJson(legacyJson, "synthetic-password").Config;
            Assert.AreEqual(new Version(2, 6, 0), config.ConfigSchemaVersion, "A loaded file reports the version it was saved with.");

            var saved = Newtonsoft.Json.Linq.JObject.Parse(config.ToJson("synthetic-password"));

            Assert.AreEqual(BaseSolutionInstallConfig.CurrentConfigSchemaVersion.ToString(), (string)saved["ConfigSchemaVersion"],
                "A re-saved legacy file must carry the current schema version.");
            Assert.IsNull(saved["RedisName"]);
            Assert.AreEqual(BaseSolutionInstallConfig.CurrentConfigSchemaVersion, config.ConfigSchemaVersion, "The in-memory config matches what was written.");
        }

        [TestMethod]
        public void LeftoverRedisWarningFiltersResourceTypesAndNamesResourceGroup()
        {
            var warnings = LeftoverRedisResourceWarning.BuildWarnings(
                new[]
                {
                    new RedisResourceWarningInfo("contoso-classic-cache", "Microsoft.Cache/redis"),
                    new RedisResourceWarningInfo("contoso-managed-cache", "Microsoft.Cache/redisEnterprise"),
                    new RedisResourceWarningInfo("contoso-storage", "Microsoft.Storage/storageAccounts"),
                },
                "ContosoAnalytics");

            Assert.AreEqual(2, warnings.Count);
            StringAssert.Contains(warnings[0], "contoso-classic-cache");
            StringAssert.Contains(warnings[0], "Microsoft.Cache/redis");
            StringAssert.Contains(warnings[0], "ContosoAnalytics");
            StringAssert.Contains(warnings[0], "Azure Table storage");
            StringAssert.Contains(warnings[1], "contoso-managed-cache");
            StringAssert.Contains(warnings[1], "Microsoft.Cache/redisEnterprise");
        }

        [TestMethod]
        public void LeftoverRedisWarningReturnsNoWarningsForEmptyInput()
        {
            Assert.AreEqual(0, LeftoverRedisResourceWarning.BuildWarnings(Array.Empty<RedisResourceWarningInfo>(), "ContosoAnalytics").Count);
            Assert.AreEqual(0, LeftoverRedisResourceWarning.BuildWarnings(null, "ContosoAnalytics").Count);
        }

        [TestMethod]
        public void DeploymentProxyConfigIsValid()
        {
            Assert.IsTrue(new InstallerProxyConfig().IsValid);
            Assert.IsFalse(new InstallerProxyConfig { UseProxy = true, IntegratedAuth = true, Host = "proxy.contoso.test", Port = -1 }.IsValid);
            Assert.IsTrue(new InstallerProxyConfig { UseProxy = true, IntegratedAuth = true, Host = "proxy.contoso.test", Port = 8080 }.IsValid);
            Assert.IsFalse(new InstallerProxyConfig { UseProxy = true, IntegratedAuth = true, Port = 8080 }.IsValid);
            Assert.IsFalse(new InstallerProxyConfig { UseProxy = true, Host = "proxy.contoso.test", Port = 8080, Username = "installer" }.IsValid);
            Assert.IsTrue(new InstallerProxyConfig { UseProxy = true, Host = "proxy.contoso.test", Port = 8080, Username = "installer", Password = "synthetic-password" }.IsValid);
        }

        [TestMethod]
        public void DeploymentProxyConfigLoadsLegacyPreferenceNames()
        {
            const string legacyJson = @"{
                ""UseFtpProxy"": true,
                ""ProxyHost"": ""proxy.contoso.test"",
                ""ProxyPort"": 8080,
                ""IntegratedAuth"": false,
                ""ProxyUsername"": ""installer"",
                ""ProxyPassword"": ""synthetic-password""
            }";

            var config = Newtonsoft.Json.JsonConvert.DeserializeObject<InstallerProxyConfig>(legacyJson);

            Assert.IsTrue(config.UseProxy);
            Assert.AreEqual("proxy.contoso.test", config.Host);
            Assert.AreEqual(8080, config.Port);
            Assert.AreEqual("installer", config.Username);
            Assert.IsTrue(config.IsValid);
        }

        /// <summary>
        /// A proxy host typed with its scheme, a trailing slash or its own port must still reach the right
        /// proxy. .NET Framework's <c>WebProxy(string, int)</c> prefixes "http://" itself, so
        /// "http://proxy.contoso.com" became a proxy whose host name was "http", and the Kudu deployment failed
        /// with "The remote name could not be resolved: 'http'" deep into an install (#613). Asserted on the
        /// <see cref="System.Net.WebProxy"/> the installer actually builds, because the defect lived in that
        /// Uri round-trip rather than in the saved config string.
        /// </summary>
        [DataTestMethod]
        [DataRow("proxy.contoso.com", 8080, "http://proxy.contoso.com:8080/", DisplayName = "Bare host")]
        [DataRow("http://proxy.contoso.com", 8080, "http://proxy.contoso.com:8080/", DisplayName = "http scheme")]
        [DataRow("https://proxy.contoso.com", 8080, "http://proxy.contoso.com:8080/", DisplayName = "https scheme")]
        [DataRow("HTTP://Proxy.Contoso.com/", 8080, "http://proxy.contoso.com:8080/", DisplayName = "Upper-case scheme, trailing slash")]
        [DataRow("  proxy.contoso.com  ", 8080, "http://proxy.contoso.com:8080/", DisplayName = "Surrounding whitespace")]
        [DataRow("http://proxy.contoso.com:3128", 0, "http://proxy.contoso.com:3128/", DisplayName = "Port only in the host")]
        [DataRow("https://proxy.contoso.com:3128/", 3128, "http://proxy.contoso.com:3128/", DisplayName = "Port in both, matching")]
        [DataRow("10.0.0.5", 3128, "http://10.0.0.5:3128/", DisplayName = "IPv4 literal")]
        [DataRow("[fd00::10]:3128", 0, "http://[fd00::10]:3128/", DisplayName = "IPv6 literal with port")]
        [DataRow("proxy_01", 8080, "http://proxy_01:8080/", DisplayName = "NetBIOS-style name")]
        public void DeploymentProxy_NormalisesTheHostBeforeBuildingTheProxy(string host, int port, string expectedAddress)
        {
            var config = new InstallerProxyConfig { UseProxy = true, IntegratedAuth = true, Host = host, Port = port };

            Assert.IsTrue(config.IsValid, config.ValidationError);
            using (var handler = InstallAppServiceContentsTask.CreateHttpClientHandler(config))
            {
                Assert.IsTrue(handler.UseProxy);
                var proxy = (System.Net.WebProxy)handler.Proxy;
                Assert.AreEqual(new Uri(expectedAddress), proxy.Address);
            }
        }

        /// <summary>
        /// What cannot be normalised must be refused in words the admin can act on - both in the proxy form
        /// (<see cref="InstallerProxyConfig.ValidationError"/>) and, for a preference saved before the form
        /// validated it, at the point the installer would otherwise have built a broken proxy.
        /// </summary>
        [DataTestMethod]
        [DataRow("http://proxy.contoso.com:3128", 8080, "3128", DisplayName = "Port in the host contradicts the Port box")]
        [DataRow("proxy.contoso.com/proxy.pac", 8080, "without a path", DisplayName = "Path")]
        [DataRow("installer@proxy.contoso.com", 8080, "user name", DisplayName = "User name in the host")]
        [DataRow("proxy.contoso.com:http", 8080, "valid port", DisplayName = "Non-numeric port")]
        [DataRow("proxy.contoso.com", 0, "port number", DisplayName = "No port anywhere")]
        [DataRow("proxy.contoso.com", 70000, "port number", DisplayName = "Port out of range")]
        [DataRow("http://", 8080, "server name", DisplayName = "Scheme only")]
        [DataRow("", 8080, "server name", DisplayName = "Empty host")]
        [DataRow("proxy.contoso.com;", 8080, "not a valid proxy server name", DisplayName = "Character a URI host cannot hold")]
        [DataRow("[not-an-ipv6]", 8080, "not a valid proxy server name", DisplayName = "Malformed IPv6 literal")]
        public void DeploymentProxy_RejectsHostsItCannotUse(string host, int port, string expectedMessageFragment)
        {
            var config = new InstallerProxyConfig { UseProxy = true, IntegratedAuth = true, Host = host, Port = port };

            Assert.IsFalse(config.IsValid);
            StringAssert.Contains(config.ValidationError, expectedMessageFragment);

            var ex = Assert.ThrowsException<InvalidOperationException>(() => InstallAppServiceContentsTask.CreateHttpClientHandler(config));
            StringAssert.Contains(ex.Message, expectedMessageFragment);
        }

        [TestMethod]
        public void DeploymentProxy_NotUsed_BuildsNoProxyWhateverTheHostSays()
        {
            var config = new InstallerProxyConfig { UseProxy = false, Host = "http://proxy.contoso.com:3128", Port = 8080 };

            Assert.IsTrue(config.IsValid);
            Assert.IsNull(config.ValidationError);
            using (var handler = InstallAppServiceContentsTask.CreateHttpClientHandler(config))
            {
                Assert.IsNull(handler.Proxy, "With the proxy switched off the handler must keep the system default.");
            }
        }


        [TestMethod]
        public async Task UpgradeDeployment_KeepsWebJobsPausedAcrossSchemaRestartAndContentDeployment()
        {
            var stages = new List<string>();
            Func<string, Task> stage = name => { stages.Add(name); return Task.CompletedTask; };

            await ConfigureAzureComponentsTasks.RunUpgradeDeploymentAsync(true, true,
                () => stage("pause"), () => stage("resume"), () => stage("stop"), () => stage("start"),
                () => stage("schema"), () => stage("content"), _logger);

            CollectionAssert.AreEqual(new[] { "pause", "stop", "schema", "start", "content", "resume" }, stages,
                "SCM needs a running site, but old WebJobs must remain paused until new content is deployed.");
        }

        [DataTestMethod]
        [DataRow("pause")]
        [DataRow("schema")]
        [DataRow("content")]
        [DataRow("stop")]
        [DataRow("start")]
        public async Task UpgradeDeployment_FailureAlwaysAttemptsWebJobsCleanup_AndPreservesOriginalError(string failingStage)
        {
            var stages = new List<string>();
            var failure = new InvalidOperationException("Synthetic " + failingStage + " failure");
            Func<string, Task> stage = name =>
            {
                stages.Add(name);
                return name == failingStage ? Task.FromException(failure) : Task.CompletedTask;
            };

            var error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                ConfigureAzureComponentsTasks.RunUpgradeDeploymentAsync(true, true,
                    () => stage("pause"), () => stage("resume"), () => stage("stop"), () => stage("start"),
                    () => stage("schema"), () => stage("content"), _logger));

            Assert.AreSame(failure, error, "The original failure and stack must survive cleanup.");
            Assert.AreEqual("pause", stages[0]);
            Assert.AreEqual(failingStage != "pause", stages.Contains("start"),
                "A stop that throws may have completed server-side; restore SCM access.");
            Assert.AreEqual("resume", stages.Last(), "An error must not strand the WebJobs pause setting.");
            if (failingStage != "content") Assert.IsFalse(stages.Contains("content"));
        }

        [TestMethod]
        public async Task UpgradeDeployment_SchemaOnlyStillRemovesTheWebJobsPause()
        {
            var stages = new List<string>();
            Func<string, Task> stage = name => { stages.Add(name); return Task.CompletedTask; };

            await ConfigureAzureComponentsTasks.RunUpgradeDeploymentAsync(false, true,
                () => stage("pause"), () => stage("resume"), () => stage("stop"), () => stage("start"),
                () => stage("schema"), () => stage("content"), _logger);

            CollectionAssert.AreEqual(new[] { "pause", "stop", "schema", "start", "resume" }, stages);
        }

        [TestMethod]
        public async Task UpgradeDeployment_PreflightRefusalPausesAndStopsNothing_AndAPassingPreflightRunsFirst()
        {
            // A downloaded build too old for this installer used to be refused inside the schema stage, after the WebJobs
            // were paused: the refusal left WEBJOBS_STOPPED=1 and the imports stopped until a later run succeeded.
            var stages = new List<string>();
            Func<string, Task> stage = name => { stages.Add(name); return Task.CompletedTask; };
            var refusal = new UnexpectedInstallException("Synthetic: the downloaded build is too old.");

            var error = await Assert.ThrowsExceptionAsync<UnexpectedInstallException>(() =>
                ConfigureAzureComponentsTasks.RunUpgradeDeploymentAsync(true, true,
                    () => stage("pause"), () => stage("resume"), () => stage("stop"), () => stage("start"),
                    () => stage("schema"), () => stage("content"), _logger, preflight: () => Task.FromException(refusal)));

            Assert.AreSame(refusal, error);
            CollectionAssert.AreEqual(new string[0], stages, "A refused upgrade must leave the WebJobs and the site as they were.");

            await ConfigureAzureComponentsTasks.RunUpgradeDeploymentAsync(true, true,
                () => stage("pause"), () => stage("resume"), () => stage("stop"), () => stage("start"),
                () => stage("schema"), () => stage("content"), _logger, preflight: () => stage("preflight"));

            CollectionAssert.AreEqual(new[] { "preflight", "pause", "stop", "schema", "start", "content", "resume" }, stages);
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("0")]
        [DataRow("1")]
        public void UpgradeDeployment_RetryRemovesTheWebJobsPauseRegardlessOfItsPreviousValue(string original)
        {
            var settings = new Dictionary<string, string> { ["ContosoUnmanagedSetting"] = "keep" };
            if (original != null) settings["WEBJOBS_STOPPED"] = original;

            ConfigureAzureComponentsTasks.PauseUpgradeWebJobs(settings);
            Assert.AreEqual("1", settings["WEBJOBS_STOPPED"]);
            ConfigureAzureComponentsTasks.PauseUpgradeWebJobs(settings); // Recovery run after a schema/deployment failure.
            ConfigureAzureComponentsTasks.ResumeUpgradeWebJobs(settings);

            Assert.IsFalse(settings.ContainsKey("WEBJOBS_STOPPED"));
            Assert.IsFalse(settings.ContainsKey(ConfigureAzureComponentsTasks.UpgradeWebJobsStateSetting));
            Assert.AreEqual("keep", settings["ContosoUnmanagedSetting"]);
        }

        [DataTestMethod]
        [DataRow("[2000-01-01T00:00:00Z] MigrationSqlProgress: severity=Error sqlError=0; outcome=Failed sqlError=547", LogLevel.Error)]
        [DataRow("[2000-01-01T00:00:00Z] MigrationOutcome: migration=Contoso stage=apply outcome=Failed elapsedMs=100 sqlError=547.", LogLevel.Error)]
        [DataRow("MigrationSchema: stage=after outcome=Failed pending=0 reason=defaultHealth.sqlUpgradeUnfinished.", LogLevel.Error)]
        [DataRow("[2000-01-01T00:00:00Z] MigrationSqlProgress: severity=Warning sqlError=0; retrying offline.", LogLevel.Warning)]
        [DataRow("[2000-01-01T00:00:00Z] MigrationSqlProgress: severity=Information sqlError=0; starting step=find.", LogLevel.Information)]
        public void DatabaseUpgrade_ChildProgressRetainsFailureAndWarningSeverity(string output, LogLevel expected)
        {
            Assert.AreEqual(expected, SqlInstallerTasks.ChildOutputLevel(output));
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task DatabaseUpgrade_ForwardsSqlProgressAndLogsEachMigrationsElapsedTime(bool existingSchema)
        {
            using (var db = ScratchDatabase.Create("upgradeprogress"))
            {
                if (existingSchema)
                    new System.Data.Entity.Migrations.DbMigrator(new Common.Entities.Migrations.Configuration
                    {
                        TargetDatabase = new System.Data.Entity.Infrastructure.DbConnectionInfo(db.ConnectionString, "Microsoft.Data.SqlClient")
                    }).Update("202610221500001_CopilotAgentNameAndFlagRecency");
                var messages = new List<string>();
                var recorder = new MigrationConnectionRecorder(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.ConnectionString).InitialCatalog);
                System.Data.Entity.Infrastructure.Interception.DbInterception.Add(recorder);
                try
                {
                    // The installer builds its connection string with this setting.
                    DatabaseUpgrader.CheckDbUpgraded(new DatabaseUpgradeInfo { ConnectionString = db.ConnectionString + ";MultipleActiveResultSets=True" }, messages.Add);
                }
                finally
                {
                    System.Data.Entity.Infrastructure.Interception.DbInterception.Remove(recorder);
                }
                Assert.AreEqual("False", string.Join(", ", recorder.MultipleActiveResultSets.Distinct()),
                    "With the setting on, Entity Framework does not recognise a lost connection, and one network drop fails the upgrade.");

                Assert.IsTrue(messages.Any(m => m.Contains("MigrationSqlProgress:") && m.Contains("EventFileExtensionUnicode:")),
                    "SQL InfoMessage progress must reach the caller's installer log.");
                Assert.IsTrue(messages.Any(m => m.Contains("MigrationOutcome:") && m.Contains("202610221500002_EventFileExtensionUnicode")
                    && m.Contains("elapsedMs=") && m.Contains("outcome=Succeeded")));
                Assert.IsTrue(messages.Any(m => m.Contains("MigrationOutcome:") && m.Contains("202610221500003_UniqueOnlineMeetingIds")
                    && m.Contains("elapsedMs=") && m.Contains("outcome=Succeeded")));

                messages.Clear();
                using (var context = new Common.Entities.AnalyticsEntitiesContext(db.ConnectionString, true, false))
                {
                    context.Database.Connection.Open();
                    using (var progress = new MigrationProgressInterceptor(db.ConnectionString, messages.Add))
                    {
                        var error = Assert.ThrowsException<Microsoft.Data.SqlClient.SqlException>(() => context.Database.ExecuteSqlCommand(
                            System.Data.Entity.TransactionalBehavior.DoNotEnsureTransaction,
                            "RAISERROR('Contoso: outcome=Failed step=repoint pass=1 batch=0 sqlError=50001', 10, 1) WITH NOWAIT; THROW 50001, 'Synthetic collision', 1;"));
                        Assert.AreEqual(50001, error.Number, "Forwarding diagnostics must never turn SQL errors into successful commands.");
                        Assert.IsTrue(messages.Any(m => m.Contains("MigrationSqlProgress: severity=Error") && m.Contains("step=repoint")));

                        context.Database.ExecuteSqlCommand(System.Data.Entity.TransactionalBehavior.DoNotEnsureTransaction,
                            "SET ANSI_WARNINGS ON; DECLARE @total bigint; SELECT @total = SUM(v) FROM (VALUES (CONVERT(bigint, 1)), (NULL)) AS t(v); " +
                            "RAISERROR('Contoso warning: retrying offline', 0, 1) WITH NOWAIT;");
                        StringAssert.Contains(messages.Single(m => m.Contains("sqlError=8153")), "severity=Information",
                            "SQL Server says this whenever a total skips a NULL. It is nothing for an operator to act on.");
                        StringAssert.Contains(messages.Single(m => m.Contains("Contoso warning")), "severity=Warning");
                    }
                    using (var reached = new ManualResetEventSlim())
                    using (var progress = new MigrationProgressInterceptor(db.ConnectionString, message =>
                    {
                        messages.Add(message);
                        if (message.Contains("Contoso live progress")) reached.Set();
                    }))
                    {
                        var running = Task.Run(() => context.Database.ExecuteSqlCommand(
                            System.Data.Entity.TransactionalBehavior.DoNotEnsureTransaction,
                            "RAISERROR('Contoso live progress', 0, 1) WITH NOWAIT; WAITFOR DELAY '00:00:05';"));
                        var arrivedBeforeCompletion = reached.Wait(TimeSpan.FromSeconds(3)) && !running.IsCompleted;
                        await running;
                        Assert.IsTrue(arrivedBeforeCompletion, "NOWAIT progress must reach the installer while the SQL command is still running.");
                    }
                    var countAfterDispose = messages.Count;
                    using (var command = context.Database.Connection.CreateCommand())
                    {
                        command.CommandText = "RAISERROR('Contoso after disposal', 0, 1) WITH NOWAIT;";
                        command.ExecuteNonQuery();
                    }
                    Assert.AreEqual(countAfterDispose, messages.Count, "The scoped bridge must remove its connection event handlers.");
                }
            }
        }

        [TestMethod]
        public async Task ALongUpgradeStep_SaysThatItIsStillRunning_AndWhatItIsWaitingFor()
        {
            using (var db = ScratchDatabase.Create("UpgradeHeartbeat"))
            {
                db.Execute("CREATE TABLE dbo.synthetic (id int NOT NULL); INSERT dbo.synthetic VALUES (1);");
                var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
                // MARS is off, as on the upgrade's own connections: with it on, SqlClient doesn't know the session's number.
                var connectionString = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.ConnectionString) { MultipleActiveResultSets = false }.ConnectionString;
                using (var other = new Microsoft.Data.SqlClient.SqlConnection(connectionString))
                using (var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString))
                using (new MigrationProgressInterceptor(connectionString, messages.Enqueue, TimeSpan.FromMilliseconds(200)))
                using (var step = new Microsoft.Data.SqlClient.SqlCommand("RAISERROR('Contoso step', 0, 1) WITH NOWAIT; UPDATE dbo.synthetic SET id = 3;", connection) { CommandTimeout = 120 })
                {
                    other.Open();
                    connection.Open();
                    using (var transaction = other.BeginTransaction())
                    {
                        using (var update = new Microsoft.Data.SqlClient.SqlCommand("UPDATE dbo.synthetic SET id = 2;", other, transaction)) update.ExecuteNonQuery();
                        var running = Task.Run(() => System.Data.Entity.Infrastructure.Interception.DbInterception.Dispatch.Command.NonQuery(step,
                            new System.Data.Entity.Infrastructure.Interception.DbCommandInterceptionContext()));
                        var waiting = $"It is waiting for session {other.ServerProcessId},";
                        for (var i = 0; i < 300 && !messages.Any(m => m.Contains(waiting)); i++) await Task.Delay(100);

                        Assert.IsTrue(messages.Any(m => m.Contains("MigrationHeartbeat: elapsedSeconds=") && m.Contains(waiting)), string.Join("\n", messages));
                        Assert.IsFalse(running.IsCompleted);

                        transaction.Rollback();
                        Assert.AreEqual(1, await running);
                        var said = messages.Count;
                        await Task.Delay(1000);
                        Assert.AreEqual(said, messages.Count, "It stops with the step.");
                    }
                }
            }
        }

        /// <summary>Notes how the connection that records each migration was opened.</summary>
        private sealed class MigrationConnectionRecorder : System.Data.Entity.Infrastructure.Interception.DbCommandInterceptor
        {
            private readonly string _database;
            public List<bool> MultipleActiveResultSets { get; } = new List<bool>();

            public MigrationConnectionRecorder(string database) => _database = database;

            public override void NonQueryExecuting(System.Data.Common.DbCommand command,
                System.Data.Entity.Infrastructure.Interception.DbCommandInterceptionContext<int> interceptionContext)
            {
                if (command.Connection?.Database == _database && command.CommandText.Contains("INSERT [dbo].[__MigrationHistory]"))
                    MultipleActiveResultSets.Add(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(command.Connection.ConnectionString).MultipleActiveResultSets);
            }
        }

        [TestMethod]
        public void PublishDataXmlTests()
        {
            var data = publishData.FromXml(Properties.Resources.PublishXml);
            Assert.IsNotNull(data);
        }

        [TestMethod]
        public void KuduPublishingProfileBuildsHttpsPublishUri()
        {
            const string publishXml = @"<publishData>
                <publishProfile publishMethod=""MSDeploy""
                                publishUrl=""contoso.scm.azurewebsites.net:443""
                                userName=""$contoso""
                                userPWD=""not-a-real-password"" />
            </publishData>";

            var publishInfo = publishData.FromXml(publishXml).GetKuduPublishInfo();
            var publishUri = InstallAppServiceContentsTask.BuildKuduPublishUri(publishInfo.RootUrl);

            // async=true is not cosmetic: Azure's front end aborts any single request at ~230 seconds, so a
            // synchronous publish of a large package fails with "500 - The request timed out" even when the
            // deployment is fine. Losing this parameter silently reintroduces that failure.
            Assert.AreEqual("https://contoso.scm.azurewebsites.net/api/publish?type=zip&async=true", publishUri.ToString());
            Assert.AreEqual("$contoso", publishInfo.Username);
        }

        [TestMethod]
        public void DeploymentStatusUriPrefersKuduLocationHeader()
        {
            var fromHeader = InstallAppServiceContentsTask.ResolveDeploymentStatusUri(
                new Uri("https://contoso.scm.azurewebsites.net/api/deployments/abc123"),
                "contoso.scm.azurewebsites.net:443");

            Assert.AreEqual("https://contoso.scm.azurewebsites.net/api/deployments/abc123", fromHeader.ToString());
        }

        [TestMethod]
        public void DeploymentStatusUriFallsBackToLatestWhenNoLocationHeader()
        {
            var noHeader = InstallAppServiceContentsTask.ResolveDeploymentStatusUri(
                null, "contoso.scm.azurewebsites.net:443");
            Assert.AreEqual("https://contoso.scm.azurewebsites.net/api/deployments/latest", noHeader.ToString());

            // A relative Location can't be polled directly, so it must fall back too.
            var relativeHeader = InstallAppServiceContentsTask.ResolveDeploymentStatusUri(
                new Uri("/api/deployments/abc123", UriKind.Relative), "contoso.scm.azurewebsites.net:443");
            Assert.AreEqual("https://contoso.scm.azurewebsites.net/api/deployments/latest", relativeHeader.ToString());
        }

        [TestMethod]
        public void KuduDeploymentStatusDistinguishesSuccessFailureAndInProgress()
        {
            // Kudu: 3 = Failed, 4 = Success. "complete" gates both.
            var success = InstallAppServiceContentsTask.ParseDeploymentStatus(
                @"{""id"":""abc"",""status"":4,""status_text"":"""",""complete"":true,""progress"":""""}");
            Assert.IsTrue(success.IsSuccess, "status 4 + complete must be treated as a successful deployment.");
            Assert.IsFalse(success.IsFailed);

            var failed = InstallAppServiceContentsTask.ParseDeploymentStatus(
                @"{""id"":""abc"",""status"":3,""status_text"":""Deployment failed"",""complete"":true,""log_url"":""https://contoso.scm.azurewebsites.net/api/deployments/abc/log""}");
            Assert.IsTrue(failed.IsFailed, "status 3 + complete must be surfaced as a failure, not a success.");
            Assert.IsFalse(failed.IsSuccess);

            // Still running: must NOT be reported as either outcome, or we'd stop polling early.
            var running = InstallAppServiceContentsTask.ParseDeploymentStatus(
                @"{""id"":""abc"",""status"":2,""status_text"":""Deploying"",""complete"":false,""progress"":""Copying files""}");
            Assert.IsFalse(running.IsSuccess);
            Assert.IsFalse(running.IsFailed);
            Assert.AreEqual("Copying files", running.DescribeProgress());
        }

        [TestMethod]
        public void KuduContinuousWebJobsUriUsesHttpsApiEndpoint()
        {
            var uri = AppServiceWebJobHealthVerifier.BuildKuduContinuousWebJobsUri(
                "contoso.scm.azurewebsites.net:443");

            Assert.AreEqual(
                "https://contoso.scm.azurewebsites.net/api/continuouswebjobs",
                uri.ToString());
        }

        [TestMethod]
        public void WebJobHealthCheckRequiresBothJobsRunning()
        {
            const string statusesJson = @"[
                { ""name"": ""Office365ActivityImporter"", ""status"": ""Running"" },
                { ""name"": ""AppInsightsImporter"", ""status"": ""Stopped"" }
            ]";

            var failures = AppServiceWebJobHealthVerifier.FindFailures(
                AppServiceWebJobHealthVerifier.ParseStatuses(statusesJson));

            CollectionAssert.AreEqual(
                new[] { "AppInsightsImporter=Stopped" },
                failures);
        }

        [TestMethod]
        public void WebJobHealthCheckReportsMissingJob()
        {
            const string statusesJson = @"[
                { ""name"": ""Office365ActivityImporter"", ""status"": ""Running"" }
            ]";

            var failures = AppServiceWebJobHealthVerifier.FindFailures(
                AppServiceWebJobHealthVerifier.ParseStatuses(statusesJson));

            CollectionAssert.AreEqual(
                new[] { "AppInsightsImporter=missing" },
                failures);
        }

        [TestMethod]
        public void WebJobHealthCheckPassesWhenBothJobsAreRunning()
        {
            const string statusesJson = @"[
                { ""name"": ""AppInsightsImporter"", ""status"": ""Running"" },
                { ""name"": ""Office365ActivityImporter"", ""status"": ""Running"" }
            ]";

            var failures = AppServiceWebJobHealthVerifier.FindFailures(
                AppServiceWebJobHealthVerifier.ParseStatuses(statusesJson));

            Assert.AreEqual(0, failures.Count);
        }

        [TestMethod]
        public void AppServiceDeploymentPackageContainsWebsiteAndWebJobs()
        {
            var testRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(testRoot);

            try
            {
                var websiteZip = CreateTestZip(testRoot, "Website", "default.htm");
                var activityZip = CreateTestZip(testRoot, "Office365ActivityImporter", "job.exe",
                    Path.Combine(AnalyticsEngineSourceRoot(), "WebJob.Office365ActivityImporter", "settings.job"));
                var appInsightsZip = CreateTestZip(testRoot, "AppInsightsImporter", "job.exe",
                    Path.Combine(AnalyticsEngineSourceRoot(), "WebJob.AppInsightsImporter", "settings.job"));
                var sources = new LocalStorageInstallSourceInfo();
                sources.GetSolutionComponentLocation(SoftwareComponent.WebSite).FileLocation = websiteZip;
                sources.GetSolutionComponentLocation(SoftwareComponent.WebJobActivity).FileLocation = activityZip;
                sources.GetSolutionComponentLocation(SoftwareComponent.WebJobAppInsights).FileLocation = appInsightsZip;

                using (var workspace = new InstallPackageWorkspace(_logger, testRoot))
                using (var archive = ZipFile.OpenRead(InstallAppServiceContentsTask.BuildDeploymentPackage(sources, workspace).FullName))
                {
                    var entries = archive.Entries.Select(entry => entry.FullName.Replace('\\', '/')).ToList();
                    CollectionAssert.Contains(entries, "default.htm");
                    CollectionAssert.Contains(entries, "app_data/jobs/continuous/Office365ActivityImporter/job.exe");
                    CollectionAssert.Contains(entries, "app_data/jobs/continuous/AppInsightsImporter/job.exe");

                    // Kudu reads settings.job only from the root of the job's own folder.
                    foreach (var job in new[] { "Office365ActivityImporter", "AppInsightsImporter" })
                    {
                        var settings = archive.Entries.SingleOrDefault(
                            entry => entry.FullName.Replace('\\', '/') == $"app_data/jobs/continuous/{job}/settings.job");
                        Assert.IsNotNull(settings, $"{job} must be deployed with settings.job next to its .exe.");
                        using (var reader = new StreamReader(settings.Open()))
                        {
                            AssertIsSingletonSettingsJob(reader.ReadToEnd(), job);
                        }
                    }
                }
            }
            finally
            {
                Directory.Delete(testRoot, true);
            }
        }

        private static string CreateTestZip(string testRoot, string rootDirectoryName, string fileName, params string[] filesToCopy)
        {
            var sourceDirectory = Path.Combine(testRoot, rootDirectoryName);
            Directory.CreateDirectory(sourceDirectory);
            System.IO.File.WriteAllText(Path.Combine(sourceDirectory, fileName), "synthetic test content");
            foreach (var file in filesToCopy)
            {
                System.IO.File.Copy(file, Path.Combine(sourceDirectory, Path.GetFileName(file)));
            }

            var zipPath = Path.Combine(testRoot, rootDirectoryName + ".zip");
            ZipFile.CreateFromDirectory(sourceDirectory, zipPath, CompressionLevel.Optimal, true);
            return zipPath;
        }

        /// <summary>
        /// Kudu runs a continuous WebJob on every instance of a scaled-out App Service unless its settings.job sets
        /// is_singleton, and both importers stage rows in fixed-name global ##temp tables that every save drops and
        /// re-creates - so a second instance destroys the first one's staging data mid-save. The file has to be listed
        /// in the project (both set EnableDefaultNoneItems=false) and copied to the root of the build output: that is
        /// the folder CI zips, and the installer unpacks the zip into app_data\jobs\continuous\&lt;name&gt;.
        /// </summary>
        [DataTestMethod]
        [DataRow("WebJob.Office365ActivityImporter")]
        [DataRow("WebJob.AppInsightsImporter")]
        public void WebJobProjectShipsSingletonSettingsJob(string projectName)
        {
            var projectDirectory = Path.Combine(AnalyticsEngineSourceRoot(), projectName);
            var settingsPath = Path.Combine(projectDirectory, "settings.job");
            Assert.IsTrue(System.IO.File.Exists(settingsPath), $"{projectName} has no settings.job.");
            AssertIsSingletonSettingsJob(System.IO.File.ReadAllText(settingsPath), projectName);

            var project = System.Xml.Linq.XDocument.Load(Path.Combine(projectDirectory, projectName + ".csproj"));
            var items = project.Descendants()
                .Where(e => e.Name.LocalName == "None" || e.Name.LocalName == "Content")
                .Where(e => string.Equals((string)e.Attribute("Include"), "settings.job", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.AreEqual(1, items.Count, $"{projectName}.csproj must include settings.job exactly once.");
            var item = items[0];

            string Metadata(string name) =>
                ((string)item.Attribute(name) ?? item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value)?.Trim();

            CollectionAssert.Contains(new[] { "PreserveNewest", "Always" }, Metadata("CopyToOutputDirectory"),
                $"{projectName}.csproj must copy settings.job to the build output.");
            Assert.IsNull(item.Attribute("Condition") ?? item.Parent.Attribute("Condition"),
                $"{projectName}.csproj must ship settings.job in every build configuration.");
            foreach (var relocation in new[] { "Link", "TargetPath" })
            {
                var value = Metadata(relocation);
                Assert.IsTrue(value == null || string.Equals(value, "settings.job", StringComparison.OrdinalIgnoreCase),
                    $"settings.job must land next to the .exe, but {relocation} moves it to '{value}'.");
            }
        }

        /// <summary>Kudu only honours a JSON boolean: <c>"is_singleton": "true"</c> is silently ignored.</summary>
        private static void AssertIsSingletonSettingsJob(string json, string webJob)
        {
            using (var settings = JsonDocument.Parse(json))
            {
                Assert.IsTrue(
                    settings.RootElement.ValueKind == JsonValueKind.Object &&
                    settings.RootElement.TryGetProperty("is_singleton", out var isSingleton) &&
                    isSingleton.ValueKind == JsonValueKind.True,
                    $"{webJob}'s settings.job must set \"is_singleton\": true, or Kudu runs it on every App Service instance.");
            }
        }

        /// <summary>The src\AnalyticsEngine folder, found by walking up from the test assembly.</summary>
        private static string AnalyticsEngineSourceRoot()
        {
            for (var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (System.IO.File.Exists(Path.Combine(dir.FullName, "WebJob.Office365ActivityImporter", "WebJob.Office365ActivityImporter.csproj")))
                {
                    return dir.FullName;
                }
            }

            Assert.Fail("Could not locate src\\AnalyticsEngine above the test assembly.");
            return null;
        }

        [TestMethod]
        public void TaskConfigTests()
        {
            var c = TaskConfig.GetConfigForName("testName");

            // Test we get Json from a config
            var cObj = c.ToArmParamsObject();
            Assert.IsNotNull(cObj);

            var json1 = JsonSerializer.Serialize(cObj);
            Assert.IsNotNull(json1);

            // Test with anon object
            var c2 = TaskConfig.GetConfigForPropAndVal("testProp", "testVal");
            Assert.IsNotNull(c2);

            var tagsDict = new Dictionary<string, string>
            {
                { "testKey", "testVal" }
            };
            var cObj2 = c.ToArmParamsObject(new { tagsArray = new { value = tagsDict } });

            Assert.IsNotNull(cObj2);

            var json2 = JsonSerializer.Serialize(cObj2);
            Assert.IsNotNull(json2);
        }

        [TestMethod]
        public async Task InstallTestsFake()
        {
            var fakeJob = new TestInstallParentJob(_logger);

            // Not run yet
            Assert.ThrowsException<InstallException>(() => fakeJob.TaskResult);

            await fakeJob.Install();

            // Check result tree
            Assert.IsNotNull(fakeJob.TaskResult.FakeCloudResourceType1);
            Assert.IsNotNull(fakeJob.TaskResult.FakeCloudResourceType2);
            Assert.IsNotNull(fakeJob.ResultingContainer);
        }

        /// <summary>
        /// A non-critical task that fails must be logged but NOT abort the install - the next task still runs.
        /// This is the KeyVaultSecretAddTask DNS-failure scenario from the field.
        /// </summary>
        [TestMethod]
        public async Task NonCriticalTaskFailureDoesNotAbortInstall()
        {
            var job = new FakeSequentialJob(_logger);
            var failing = new FakeThrowingTask(TaskConfig.NoConfig, _logger, isCritical: false);
            var after = new FakeMarkerTask(TaskConfig.NoConfig, _logger);
            job.AddTask(failing);
            job.AddTask(after);

            // Should complete without throwing despite the failing task.
            await job.Install();

            Assert.IsTrue(failing.WasRun, "The non-critical failing task should have run.");
            Assert.IsTrue(after.WasRun, "A task after a non-critical failure should still run.");
        }

        /// <summary>A critical task that fails must abort the install - the next task does not run.</summary>
        [TestMethod]
        public async Task CriticalTaskFailureAbortsInstall()
        {
            var job = new FakeSequentialJob(_logger);
            var failing = new FakeThrowingTask(TaskConfig.NoConfig, _logger, isCritical: true);
            var after = new FakeMarkerTask(TaskConfig.NoConfig, _logger);
            job.AddTask(failing);
            job.AddTask(after);

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => job.Install());

            Assert.IsTrue(failing.WasRun, "The critical failing task should have run.");
            Assert.IsFalse(after.WasRun, "A task after a critical failure should NOT run.");
        }

        [TestMethod]
        public void BuildResourceDnsTargetsIncludesEnabledResources()
        {
            var config = new SolutionInstallConfig
            {
                KeyVaultName = "myvault",
                SQLServerName = "mysqlsvr",
                StorageAccountName = "mystorage",
                AppServiceWebAppName = "myapp",
                ServiceBusName = "mysb",
                ServiceBusEnabled = true,
                CognitiveServiceName = "mycog",
                CognitiveServicesEnabled = true,
            };

            var fqdns = SolutionInstallVerifier.BuildResourceDnsTargets(config).Select(t => t.Fqdn).ToList();

            CollectionAssert.Contains(fqdns, "myvault.vault.azure.net");
            CollectionAssert.Contains(fqdns, "mysqlsvr.database.windows.net");
            CollectionAssert.Contains(fqdns, "mystorage.blob.core.windows.net");
            CollectionAssert.Contains(fqdns, "mystorage.table.core.windows.net");
            CollectionAssert.Contains(fqdns, "myapp.azurewebsites.net");
            CollectionAssert.Contains(fqdns, "mysb.servicebus.windows.net");
            CollectionAssert.Contains(fqdns, "mycog.cognitiveservices.azure.com");
        }

        [TestMethod]
        public void BuildResourceDnsTargetsExcludesDisabledAndEmptyResources()
        {
            var config = new SolutionInstallConfig
            {
                KeyVaultName = "myvault",
                SQLServerName = "",                 // empty -> excluded
                ServiceBusName = "mysb",
                ServiceBusEnabled = false,          // disabled -> excluded even though named
                CognitiveServiceName = "mycog",
                CognitiveServicesEnabled = false,   // disabled -> excluded even though named
            };

            var labels = SolutionInstallVerifier.BuildResourceDnsTargets(config).Select(t => t.Label).ToList();

            CollectionAssert.Contains(labels, "Key Vault");
            CollectionAssert.DoesNotContain(labels, "SQL Server");
            CollectionAssert.DoesNotContain(labels, "Service Bus");
            CollectionAssert.DoesNotContain(labels, "Cognitive Services");
        }

        [TestMethod]
        public void BuildResourceDnsTargetsNullConfigReturnsEmpty()
        {
            Assert.AreEqual(0, SolutionInstallVerifier.BuildResourceDnsTargets(null).Count);
        }

        [TestMethod]
        public void BuildResourceDnsTargetsDefaultConfigReturnsEmpty()
        {
            // A brand-new config has no resource names set yet.
            Assert.AreEqual(0, SolutionInstallVerifier.BuildResourceDnsTargets(new SolutionInstallConfig()).Count);
        }

        [TestMethod]
        public void BuildResourceDnsTargetsTrimsAndIgnoresWhitespaceNames()
        {
            var config = new SolutionInstallConfig
            {
                KeyVaultName = "  myvault  ",   // padded -> trimmed
                SQLServerName = "   ",           // whitespace only -> excluded
            };

            var targets = SolutionInstallVerifier.BuildResourceDnsTargets(config);

            Assert.AreEqual(1, targets.Count);
            Assert.AreEqual("myvault.vault.azure.net", targets.Single().Fqdn);
        }

        [TestMethod]
        public void BuildResourceDnsTargetsServiceBusEnabledButEmptyIsExcluded()
        {
            var config = new SolutionInstallConfig
            {
                ServiceBusEnabled = true,
                ServiceBusName = "",   // enabled but no name -> nothing to resolve
            };

            CollectionAssert.DoesNotContain(
                SolutionInstallVerifier.BuildResourceDnsTargets(config).Select(t => t.Label).ToList(),
                "Service Bus");
        }

        [TestMethod]
        public void BuildResourceDnsTargetsSingleResourceHasCorrectLabelAndFqdn()
        {
            var config = new SolutionInstallConfig { KeyVaultName = "myvault" };

            var targets = SolutionInstallVerifier.BuildResourceDnsTargets(config);

            Assert.AreEqual(1, targets.Count);
            Assert.AreEqual("Key Vault", targets.Single().Label);
            Assert.AreEqual("myvault.vault.azure.net", targets.Single().Fqdn);
        }

        [TestMethod]
        public void ResourceDnsTargetRejectsEmptyCandidateList()
        {
            Assert.ThrowsException<ArgumentException>(() => new ResourceDnsTarget("Key Vault", new List<string>()));
            Assert.ThrowsException<ArgumentException>(() => new ResourceDnsTarget("Key Vault", (List<string>)null));
        }

        [TestMethod]
        public void StorageCheckpointFirewall_PublicInstallWithDefaultDenyWarns()
        {
            var result = SolutionInstallVerifier.EvaluateStorageCheckpointFirewall(
                privateEndpointInstall: false,
                publicNetworkAccess: "Enabled",
                defaultAction: "Deny");

            Assert.IsTrue(result.Warns);
            StringAssert.Contains(result.Message, "selected virtual networks and IP addresses");
            StringAssert.Contains(result.Message, "same Azure region");
            StringAssert.Contains(result.Message, "IP allow-list rules do not apply");
            StringAssert.Contains(result.Message, "runtime state",
                "The same Table endpoint now holds the runtime state, so the warning must not read as 'only the checkpoint degrades'.");
            StringAssert.Contains(result.Message, "user import");
        }

        [TestMethod]
        public void StorageCheckpointFirewall_PublicInstallWithPublicAccessDisabledWarns()
        {
            var result = SolutionInstallVerifier.EvaluateStorageCheckpointFirewall(
                privateEndpointInstall: false,
                publicNetworkAccess: "Disabled",
                defaultAction: "Allow");

            Assert.IsTrue(result.Warns);
            StringAssert.Contains(result.Message, "public network access is Disabled");
            StringAssert.Contains(result.Message, "Enabled from all networks");
            StringAssert.Contains(result.Message, "runtime state");
        }

        [TestMethod]
        public void StorageCheckpointFirewall_PublicInstallWithAllowAndEnabledPasses()
        {
            var result = SolutionInstallVerifier.EvaluateStorageCheckpointFirewall(
                privateEndpointInstall: false,
                publicNetworkAccess: "Enabled",
                defaultAction: "Allow");

            Assert.IsFalse(result.Warns);
            StringAssert.Contains(result.Message, "check passed");
        }

        [TestMethod]
        public void StorageCheckpointFirewall_PrivateEndpointInstallDoesNotWarnAboutDeny()
        {
            var result = SolutionInstallVerifier.EvaluateStorageCheckpointFirewall(
                privateEndpointInstall: true,
                publicNetworkAccess: "Disabled",
                defaultAction: "Deny");

            Assert.IsFalse(result.Warns);
            StringAssert.Contains(result.Message, "private-endpoint");
        }


        [TestMethod]
        public void TransportFailureDetectorDetectsDnsAggregateException()
        {
            // Mirrors the field failure: AggregateException -> RequestFailedException(Status 0) -> WebException.
            var dns = new System.Net.WebException("The remote name could not be resolved: 'x.vault.azure.net'");
            var ex = new AggregateException(new RequestFailedException(0, "Retry failed after 4 tries", dns));

            Assert.IsTrue(TransportFailureDetector.IsTransportOrDnsFailure(ex, out var leaf));
            StringAssert.Contains(leaf, "could not be resolved");
        }

        [TestMethod]
        public void TransportFailureDetectorIgnoresHttpErrorResponses()
        {
            Assert.IsFalse(TransportFailureDetector.IsTransportOrDnsFailure(new RequestFailedException(403, "Forbidden"), out _));
            Assert.IsFalse(TransportFailureDetector.IsTransportOrDnsFailure(new RequestFailedException(404, "Not Found"), out _));
        }

        [TestMethod]
        public void TransportFailureDetectorDetectsSocketAndHttpExceptions()
        {
            Assert.IsTrue(TransportFailureDetector.IsTransportOrDnsFailure(new System.Net.Sockets.SocketException(11001), out _));
            Assert.IsTrue(TransportFailureDetector.IsTransportOrDnsFailure(
                new InvalidOperationException("wrap", new System.Net.Http.HttpRequestException("transport down")), out _));
        }

        [TestMethod]
        public void TransportFailureDetectorNullAndGenericAreNotTransport()
        {
            Assert.IsFalse(TransportFailureDetector.IsTransportOrDnsFailure(null, out _));
            Assert.IsFalse(TransportFailureDetector.IsTransportOrDnsFailure(new InvalidOperationException("boom"), out _));
        }

        [TestMethod]
        public void TransportFailureDetectorInnermostMessageWins()
        {
            var sock = new System.Net.Sockets.SocketException(11001);
            var ex = new AggregateException(new RequestFailedException(0, "outer status-0 wrapper", sock));

            Assert.IsTrue(TransportFailureDetector.IsTransportOrDnsFailure(ex, out var leaf));
            Assert.AreEqual(sock.Message, leaf, "The innermost (most specific) transport message should win.");
        }

        [TestMethod]
        public async Task NonCriticalTaskFailureCarriesPreviousResultForward()
        {
            var job = new FakeSequentialJob(_logger);
            var sentinel = new object();
            var produce = new FakeResultTask(TaskConfig.NoConfig, _logger, sentinel);
            var failing = new FakeThrowingTask(TaskConfig.NoConfig, _logger, isCritical: false);
            var capture = new FakeContextCapturingTask(TaskConfig.NoConfig, _logger);
            job.AddTask(produce);
            job.AddTask(failing);
            job.AddTask(capture);

            await job.Install();

            Assert.IsTrue(capture.WasRun, "Task after a non-critical failure should still run.");
            Assert.AreSame(sentinel, capture.ReceivedContext,
                "After a non-critical failure, the previous task's result must carry forward to the next task.");
        }

        [TestMethod]
        public async Task NonCriticalThenCriticalFailureStillAborts()
        {
            var job = new FakeSequentialJob(_logger);
            var nonCrit = new FakeThrowingTask(TaskConfig.NoConfig, _logger, isCritical: false);
            var crit = new FakeThrowingTask(TaskConfig.NoConfig, _logger, isCritical: true);
            var after = new FakeMarkerTask(TaskConfig.NoConfig, _logger);
            job.AddTask(nonCrit);
            job.AddTask(crit);
            job.AddTask(after);

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => job.Install());

            Assert.IsTrue(nonCrit.WasRun);
            Assert.IsTrue(crit.WasRun);
            Assert.IsFalse(after.WasRun, "A task after a critical failure must not run.");
        }

        [TestMethod]
        public void TaskIsCriticalDefaultsToTrue()
        {
            Assert.IsTrue(new FakeMarkerTask(TaskConfig.NoConfig, _logger).IsCritical,
                "Install tasks should be critical by default.");
        }

        /// <summary>
        /// Reading the result of a task that was never registered - because the feature that creates it is
        /// disabled - must fail with a diagnosable InstallException, not ArgumentNullException. Regression
        /// test for issue #490: CreatedAutomationAccount read _automationAccountTask unconditionally, so
        /// GetTaskResult hit Dictionary.ContainsKey(null) and the install died with a bare
        /// "Value cannot be null. Parameter name: key" that named neither the task nor the setting.
        /// </summary>
        [TestMethod]
        public async Task DisabledOptionalTaskResultIsNullAndNeverArgumentNullException()
        {
            var job = new FakeOptionalTaskJob(_logger, featureEnabled: false);
            await job.Install();

            var ex = Assert.ThrowsException<InstallException>(() => { var ignored = job.OptionalResultUnguarded; },
                "An unregistered task must raise InstallException, not the ArgumentNullException from Dictionary.ContainsKey(null).");
            StringAssert.Contains(ex.Message, nameof(FakeCloudResourceType1),
                "The error must name the resource type that could not be resolved.");

            Assert.IsNull(job.OptionalResultNullSafe,
                "An optional resource that was never provisioned must read as null so callers can skip it.");
        }

        /// <summary>
        /// The other direction: when the feature IS enabled the null-safe getter must still return the real
        /// result, so the fix cannot silently disable an optional resource that was actually provisioned.
        /// </summary>
        [TestMethod]
        public async Task EnabledOptionalTaskStillReturnsItsResult()
        {
            var job = new FakeOptionalTaskJob(_logger, featureEnabled: true);
            await job.Install();

            Assert.IsNotNull(job.OptionalResultNullSafe, "An optional resource that WAS provisioned must not read as null.");
            Assert.AreSame(job.OptionalResultUnguarded, job.OptionalResultNullSafe,
                "The null-safe getter must return the same result as reading the task result directly.");
        }

        /// <summary>
        /// Needs an account with owner rights to the sub.
        /// The sub should have all the solution pre-reqs applied (resource providers, etc)
        /// </summary>
#if DEBUG
        //[TestMethod]
#endif
        public async Task InstallTestsAzureRealBackend()
        {
            var testConfig = GetSolutionInstallConfig(false);

            var azureSub = BaseAnalyticsSolutionInstallJob.FromConfig(testConfig);
            var azJob = new AzurePaaSInstallJob(_logger, testConfig, azureSub);

            // Install new
            await azJob.Install();
        }

        [TestMethod]
        public void InstallModelsTests()
        {
            var config = new SoftwareReleaseConfig();
            Assert.IsTrue(config.RepoOwner == SoftwareReleaseConfig.GITHUB_REPO_OWNER);
            Assert.IsTrue(config.RepoName == SoftwareReleaseConfig.GITHUB_REPO_NAME);
            Assert.IsTrue(config.RepoOwner == "pnp");
            Assert.IsTrue(config.RepoName == "Microsoft365-Analytics-Insights");
        }


        [TestMethod]
        public async Task DownloadLatestReleaseZipsHaveContent()
        {
            var cfg = TaskConfig.GetConfigForPropAndVal(
                    LatestStableSoftwarePackageDownloadTask.CFG_KEY_RepoOwner, SoftwareReleaseConfig.GITHUB_REPO_OWNER)
                .AddSetting(LatestStableSoftwarePackageDownloadTask.CFG_KEY_RepoName, SoftwareReleaseConfig.GITHUB_REPO_NAME);

            using (var workspace = new InstallPackageWorkspace(_logger))
            {
                var task = new LatestStableSoftwarePackageDownloadTask(cfg, _logger, workspace);
                var result = await task.ExecuteTaskReturnResult(null);

                Assert.IsNotNull(result);
                Assert.IsTrue(result.IsValid, "Downloaded release should be valid (5 non-empty .zip files)");

                foreach (var component in new[] { SoftwareComponent.WebJobActivity, SoftwareComponent.WebJobAppInsights,
                    SoftwareComponent.AITracker, SoftwareComponent.ControlPanel, SoftwareComponent.WebSite })
                {
                    var fileLocation = result.GetSolutionComponentLocation(component).FileLocation;
                    Assert.IsTrue(System.IO.File.Exists(fileLocation), $"{component} zip should exist at {fileLocation}");
                    Assert.IsTrue(new FileInfo(fileLocation).Length > 0, $"{component} zip should not be empty");
                    Assert.IsTrue(fileLocation.EndsWith(".zip"), $"{component} should be a .zip file");
                }
            }
        }
        [TestMethod]
        public async Task SharePointJsonInsertLookupTests()
        {
            // Content lookup classes.

            var jsonPayLoad = new { whatever = "123" };
            var jsonObj = new
            {
                lookupType = "JsonObjectToStringLookup",
                lookupParams = new
                {
                    jsonPayLoad = jsonPayLoad,
                }
            };

            var lookup = AbstractValueLookup.GetListLookup(JsonSerializer.Serialize(jsonObj));
            var lookupJson = await lookup.GetLookupValue();
            Assert.IsNotNull(lookupJson);
            Assert.IsTrue(AbstractValueLookup.IsListLookupDefintion(JsonSerializer.Serialize(jsonObj)));
        }

        [TestMethod]
        public void Automation_Next_Tuesday()
        {
            var thisDayWasTuesday = new DateTime(2024, 7, 23, 1, 0, 0, DateTimeKind.Utc);
            var aSunday = AutomationAccountTask.Next(thisDayWasTuesday, DayOfWeek.Sunday);
            Assert.IsTrue(aSunday.DayOfWeek == DayOfWeek.Sunday);
            Assert.IsTrue(aSunday == new DateTime(2024, 7, 28, 1, 0, 0, DateTimeKind.Utc));
        }

        [TestMethod]
        public void Automation_Next_Sunday()
        {
            var thisDayWasSunday = new DateTime(2024, 7, 28, 1, 0, 0, DateTimeKind.Utc);
            var aSunday = AutomationAccountTask.Next(thisDayWasSunday, DayOfWeek.Sunday);
            Assert.IsTrue(aSunday.DayOfWeek == DayOfWeek.Sunday);
            Assert.IsTrue(aSunday == new DateTime(2024, 8, 4, 1, 0, 0, DateTimeKind.Utc));
        }

        [DataTestMethod]
        [DataRow(27, 23, 30, 7, 28)]
        [DataRow(28, 0, 0, 8, 4)]
        public void Automation_Next_Sunday_AroundMidnight(int day, int hour, int minute, int expectedMonth, int expectedDay)
        {
            var now = new DateTime(2024, 7, day, hour, minute, 0, DateTimeKind.Utc);
            Assert.AreEqual(new DateTime(2024, expectedMonth, expectedDay, hour, minute, 0, DateTimeKind.Utc),
                AutomationAccountTask.Next(now, DayOfWeek.Sunday));
        }

        [DataTestMethod]
        [TestCategory("TimeZone")]
        [DataRow(DateTimeKind.Utc, 13)]
        [DataRow(DateTimeKind.Local, 16)]
        public void Automation_NextSundayAt_UsesTheRequestedClock(DateTimeKind kind, int hour)
        {
            var utc = kind == DateTimeKind.Utc;
            var before = utc ? DateTime.UtcNow : DateTime.Now;
            var scheduled = utc ? AutomationAccountTask.NextSundayAt(hour, kind) : AutomationAccountTask.NextSundayAt(hour);
            var after = utc ? DateTime.UtcNow : DateTime.Now;

            Assert.AreEqual(kind, scheduled.Kind);
            var expectedBefore = AutomationAccountTask.Next(before, DayOfWeek.Sunday).Date.AddHours(hour);
            var expectedAfter = AutomationAccountTask.Next(after, DayOfWeek.Sunday).Date.AddHours(hour);
            Assert.IsTrue(scheduled == expectedBefore || scheduled == expectedAfter,
                $"Expected {expectedBefore:o} or {expectedAfter:o}, got {scheduled:o}.");
        }
    }

    public class AzureTestsConfigReader
    {
        public AzureTestsConfigReader() : base()
        {
            this.ClientID = ConfigurationManager.AppSettings.Get("AzureSubClientID");
            this.ClientSecret = ConfigurationManager.AppSettings.Get("AzureSubClientSecret");
            this.TenantGUID = ConfigurationManager.AppSettings.Get("AzureSubTenantGUID");
            this.SubId = ConfigurationManager.AppSettings.Get("AzureSubId");
        }


        public string ClientID { get; set; }
        public string ClientSecret { get; set; }
        public string TenantGUID { get; set; }
        public string SubId { get; set; }
    }

}
