using App.ControlPanel;
using App.ControlPanel.Engine;
using App.ControlPanel.Engine.Prerequisites;
using App.ControlPanel.Frames;
using App.ControlPanel.Frames.InstallWizard;
using Common.Entities;
using Common.Entities.ConversationContent;
using Common.Entities.Installer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using static Tests.UnitTests.InstallTests.InstallerWorkspaceTests;

namespace Tests.UnitTests.InstallTests
{
    [TestClass]
    public class DeploymentPrerequisitesTests
    {
        private static SolutionInstallConfig MinimalConfig() => new SolutionInstallConfig
        {
            CognitiveServicesEnabled = false, ServiceBusEnabled = false, FoundryPromptEnabled = false,
            HealthMonitoring = new HealthMonitoringConfig { Enabled = false }
        };

        [TestMethod]
        public void OptionalUsageReporting_OnlyDescribesTheSigningStateAndEndpointWhenEnabled()
        {
            var config = MinimalConfig();
            config.AllowTelemetry = true;
            var check = DeploymentPrerequisites.Build(config).Requirements.Single(r => r.Id == "check-usage-reporting");
            StringAssert.Contains(check.Scope, "StatsApiUrl");
            StringAssert.Contains(check.AdminAction, "TelemetrySigning");
            config.AllowTelemetry = false;
            Assert.IsFalse(DeploymentPrerequisites.Build(config).Requirements.Any(r => r.Id == check.Id));
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public void RuntimeClientSecretGuidance_OnlyCoversTheSelectedTeamsCapabilities(bool teams, bool calls)
        {
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.GraphTeams = teams;
            config.SolutionConfig.ImportTaskSettings.Calls = calls;

            var items = DeploymentPrerequisites.Build(config).Requirements;
            var channelContent = items.SingleOrDefault(r => r.Id == "teams-channel-content-credential");
            var callRecords = items.SingleOrDefault(r => r.Id == "teams-call-records-credential");
            Assert.AreEqual(teams, channelContent != null);
            Assert.AreEqual(calls, callRecords != null);
            if (teams)
            {
                var delegated = items.Single(r => r.Id == "teams-delegated");
                StringAssert.Contains(delegated.AdminAction, "TeamsMaxPagesPerTeamPerCycle");
                StringAssert.Contains(delegated.AdminAction, "0 disables the page limit");
                StringAssert.Contains(channelContent.Purpose, "delegated channel messages and replies");
                StringAssert.Contains(channelContent.Purpose, "app-only Team metadata");
                Assert.AreNotEqual(PrerequisiteStatus.Blocker, channelContent.Status);
            }
            if (calls)
                StringAssert.Contains(callRecords.Purpose, "ingestion and the webhook subscription status check");
        }

        [TestMethod]
        public void TestConfiguration_DoesNotMistakeAnUnsuppliedInstallerSecretForMissingRuntimeCredentials()
        {
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.Calls = true;

            var guidance = SolutionInstallVerifier.RuntimeSecretGuidance(config).ToArray();
            StringAssert.Contains(guidance[0], "does not check the deployed runtime");
            StringAssert.Contains(guidance[0], "supplied during deployment");
            StringAssert.Contains(guidance[1], "Teams call-record ingestion");
            Assert.AreEqual(2, guidance.Length);

            config.RuntimeAccountOffice365.Secret = "contoso-synthetic";
            Assert.IsFalse(SolutionInstallVerifier.RuntimeSecretGuidance(config).Any());
        }

        [TestMethod]
        public void Catalogue_DecidesPrerequisitesForEveryImportToggle()
        {
            CollectionAssert.AreEquivalent(ImportTaskSettings.GetImportPropertyNames().ToArray(),
                DeploymentPrerequisites.WorkloadProperties.ToArray(),
                "A new import toggle must declare its prerequisite decision in the catalogue.");
            foreach (var property in ImportTaskSettings.GetImportPropertyInfos())
            {
                var config = MinimalConfig();
                property.SetValue(config.SolutionConfig.ImportTaskSettings, true);
                var report = DeploymentPrerequisites.Build(config);
                Assert.AreEqual(1, report.Workloads.Count, property.Name);
                Assert.IsTrue(report.Requirements.Any(r => r.Workloads.Contains(report.Workloads[0])),
                    property.Name + " must explain its own access or setup requirements.");
                Assert.IsTrue(report.WorkloadPermissions.Any(p => p.Workload == report.Workloads[0]
                    && !string.IsNullOrWhiteSpace(p.Why)), property.Name + " needs a visible per-workload API permission decision.");
            }
        }

        [TestMethod]
        public void PortalRoleGuidance_DescribesAccessToCopilotPromptRankings()
        {
            var roles = DeploymentPrerequisites.Build(MinimalConfig()).Requirements.Single(r => r.Id == "app-portal-roles");
            StringAssert.Contains(roles.Name, "Portal.SeePII");
            StringAssert.Contains(roles.AdminAction, "the Copilot prompt phrase and language rankings do");
        }

        [DataTestMethod]
        [DataRow(nameof(ImportTaskSettings.GraphUsersMetadata), "Directory.Read.All|Organization.Read.All|User.Read.All")]
        [DataRow(nameof(ImportTaskSettings.GraphUsageReports), "Reports.Read.All")]
        [DataRow(nameof(ImportTaskSettings.GraphCopilotUsageReports), "Reports.Read.All")]
        [DataRow(nameof(ImportTaskSettings.GraphTeams), "Group.Read.All|User.Read.All")]
        [DataRow(nameof(ImportTaskSettings.Calls), "CallRecords.Read.All|User.Read.All")]
        [DataRow(nameof(ImportTaskSettings.SentEmails), "Mail.ReadBasic.All")]
        [DataRow(nameof(ImportTaskSettings.ActivityLog), "ActivityFeed.Read")]
        [DataRow(nameof(ImportTaskSettings.Copilot), "ActivityFeed.Read")]
        [DataRow(nameof(ImportTaskSettings.ImportPowerPlatform), "ActivityFeed.Read")]
        [DataRow(nameof(ImportTaskSettings.ImportDlp), "ActivityFeed.Read|ActivityFeed.ReadDlp")]
        [DataRow(nameof(ImportTaskSettings.WebTraffic), "")]
        [DataRow(nameof(ImportTaskSettings.Agent365PackageCatalog), "CopilotPackages.Read.All")]
        [DataRow(nameof(ImportTaskSettings.CopilotInteractionHistory), "AiEnterpriseInteraction.Read.All|User.Read.All")]
        [DataRow(nameof(ImportTaskSettings.CopilotStudioCredits), "")]
        [DataRow(nameof(ImportTaskSettings.AzureCostManagement), "")]
        [DataRow(nameof(ImportTaskSettings.CopilotCostManagement), "User.Read.All")]
        public void SingleWorkload_DoesNotRequestUnrelatedApplicationPermissions(string property, string permissions)
        {
            var config = MinimalConfig();
            ImportTaskSettings.GetImportPropertyInfos().Single(p => p.Name == property)
                .SetValue(config.SolutionConfig.ImportTaskSettings, true);
            var report = DeploymentPrerequisites.Build(config);
            CollectionAssert.AreEquivalent(permissions.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries),
                report.Requirements.Where(r => r.Category == PrerequisiteCategory.ApplicationPermissions).Select(r => r.Name).ToArray());
            Assert.IsFalse(report.Requirements.Any(r => r.Id == "resource-language"));
            Assert.IsFalse(report.Requirements.Any(r => r.Id == "resource-openai"));
        }

        [TestMethod]
        public void SharedPermissions_AreDeduplicatedAndKeepAllReasons()
        {
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.GraphUsageReports = true;
            config.SolutionConfig.ImportTaskSettings.GraphCopilotUsageReports = true;
            config.SolutionConfig.ImportTaskSettings.Copilot = true;
            config.SolutionConfig.ImportTaskSettings.ImportPowerPlatform = true;
            var report = DeploymentPrerequisites.Build(config);
            Assert.AreEqual(2, report.Requirements.Single(r => r.Name == "Reports.Read.All").Workloads.Count);
            Assert.AreEqual(2, report.Requirements.Single(r => r.Id == "check-report-identities").Workloads.Count);
            Assert.AreEqual(2, report.Requirements.Single(r => r.Name == "ActivityFeed.Read").Workloads.Count);
            Assert.AreEqual(report.Requirements.Count, report.Requirements.Select(r => r.Id).Distinct().Count());
            Assert.IsTrue(report.Requirements.Where(r => r.Category == PrerequisiteCategory.OptionalEnrichment)
                .Any(r => r.Name == "OnlineMeetings.Read.All"));
            StringAssert.Contains(report.ToMarkdown(), "## Optional extras");
            var sites = report.Requirements.Single(r => r.Name == "Sites.Read.All");
            Assert.AreEqual(PrerequisiteCategory.OptionalEnrichment, sites.Category);
            Assert.AreEqual(2, sites.Workloads.Count, "Usage reports and Copilot audit share one optional Sites.Read.All grant.");
            StringAssert.Contains(sites.AdminAction, "Files.ReadWrite.All");

            config.SolutionConfig.ImportTaskSettings.Copilot = false;
            sites = DeploymentPrerequisites.Build(config).Requirements.Single(r => r.Name == "Sites.Read.All");
            Assert.IsFalse(sites.AdminAction.Contains("Files.ReadWrite.All"),
                "The Copilot file-lookup warning belongs only to configurations that import Copilot audit.");
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void SentEmailPermission_FollowsSentimentScoringAndMatchesTestConfiguration(bool sentiment)
        {
            var config = MinimalConfig();
            config.CognitiveServicesEnabled = sentiment;
            config.SolutionConfig.ImportTaskSettings.SentEmails = true;
            var report = DeploymentPrerequisites.Build(config);
            var mail = report.Requirements.Single(r => r.Category == PrerequisiteCategory.ApplicationPermissions && r.Name.StartsWith("Mail."));
            var (acceptable, verifiedPermission) = SolutionInstallVerifier.SentEmailMailPermissions(sentiment);
            Assert.AreEqual(sentiment ? "Mail.Read" : "Mail.ReadBasic.All", mail.Name);
            Assert.AreEqual(mail.Name, verifiedPermission, "The report and Test Configuration must name the same mail permission.");
            CollectionAssert.Contains(acceptable, "Mail.Read", "A broader existing Mail.Read grant always satisfies the import.");
            Assert.AreEqual(!sentiment, acceptable.Contains("Mail.ReadBasic.All"),
                "Mail.ReadBasic.All cannot read the message bodies that sentiment scoring needs.");
            var language = report.Requirements.SingleOrDefault(r => r.Id == "sent-email-sentiment-language");
            if (sentiment)
            {
                StringAssert.Contains(report.OptionalComponents.Single(c => c.Id == "language").HowToRemove, "Mail.ReadBasic.All");
                Assert.AreEqual(PrerequisiteCategory.OptionalEnrichment, language.Category);
                StringAssert.Contains(language.AdminAction, "SentEmailSentimentLanguage");
            }
            else
                Assert.IsNull(language, "Do not ask metadata-only deployments to configure a sentiment language.");
        }

        [TestMethod]
        public void UserScopeFilterCheck_AppearsOnlyWhenAUserBasedImportIsSelected()
        {
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.AzureCostManagement = true;
            config.SolutionConfig.ImportTaskSettings.CopilotStudioCredits = true;
            config.SolutionConfig.ImportTaskSettings.Agent365PackageCatalog = true;
            Assert.IsFalse(DeploymentPrerequisites.Build(config).Requirements.Any(r => r.Id == "check-user-scope-filter"));

            config.SolutionConfig.ImportTaskSettings.GraphUsageReports = true;
            var report = DeploymentPrerequisites.Build(config);
            var filter = report.Requirements.Single(r => r.Id == "check-user-scope-filter");
            StringAssert.Contains(filter.AdminAction, "Group.ReadBasic.All");
            StringAssert.Contains(filter.AdminAction, "GroupMember.ReadBasic.All");
            StringAssert.Contains(filter.AdminAction, "User.Read.All");
            Assert.IsFalse(report.Requirements.Any(r => r.Category == PrerequisiteCategory.ApplicationPermissions
                && r.Name.StartsWith("Group")), "The optional filter must not turn its group read into a required grant.");
            Assert.IsFalse(report.WorkloadPermissions.Any(p => p.Requirement == filter),
                "The shared filter check must not stand in for a workload's own permission row.");
        }

        [TestMethod]
        public void DirectoryGrant_CoversGroupReadsWithoutRequestingRedundantGrants()
        {
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.GraphUsersMetadata = true;
            config.SolutionConfig.ImportTaskSettings.GraphTeams = true;
            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            var report = DeploymentPrerequisites.Build(config);
            Assert.IsFalse(report.Requirements.Any(r => r.Name == "Group.Read.All" || r.Name == "GroupMember.Read.All"));
            var directory = report.Requirements.Single(r => r.Name == "Directory.Read.All");
            CollectionAssert.AreEquivalent(new[] { "User & licence inventory", "Teams deep analytics" }, directory.Workloads.ToArray(),
                "Interaction history needs a group read only for its optional group filter, so it adds no required directory grant.");
            StringAssert.Contains(directory.Purpose, "GroupMember.Read.All");
            config.SolutionConfig.ImportTaskSettings.GraphUsersMetadata = false;
            report = DeploymentPrerequisites.Build(config);
            Assert.IsFalse(report.Requirements.Any(r => r.Name == "GroupMember.Read.All"));
            Assert.AreEqual(1, report.Requirements.Single(r => r.Name == "Group.Read.All").Workloads.Count);
        }

        [TestMethod]
        public void InteractionHistoryPilot_ExplainsBothFiltersAndTheLicenceInventoryDependency()
        {
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            var report = DeploymentPrerequisites.Build(config);
            var pilot = report.Requirements.Single(r => r.Id == "check-interaction-pilot");
            StringAssert.Contains(pilot.AdminAction, "CopilotInteractionHistoryGroupsFilter");
            StringAssert.Contains(pilot.AdminAction, "CopilotInteractionHistoryCopilotLicensedOnly");
            StringAssert.Contains(pilot.AdminAction, "imports nobody");
            StringAssert.Contains(pilot.AdminAction, "Member.Read.Hidden");
            Assert.IsFalse(report.Requirements.Any(r => r.Category == PrerequisiteCategory.ApplicationPermissions
                && r.Name.StartsWith("Group")), "Group consent is conditional on using a group filter.");
        }

        [TestMethod]
        public void PermissionRows_KeepReasonsSpecificToEachImportAndExplainCoveredGrants()
        {
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.GraphUsageReports = true;
            config.SolutionConfig.ImportTaskSettings.GraphCopilotUsageReports = true;
            config.SolutionConfig.ImportTaskSettings.ActivityLog = true;
            config.SolutionConfig.ImportTaskSettings.Copilot = true;
            config.SolutionConfig.ImportTaskSettings.GraphUsersMetadata = true;
            config.SolutionConfig.ImportTaskSettings.GraphTeams = true;
            var report = DeploymentPrerequisites.Build(config);
            var ordinaryReports = report.WorkloadPermissions.Single(p => p.Permission == "Reports.Read.All"
                && p.Workload == "Microsoft 365 usage reports");
            var copilotReports = report.WorkloadPermissions.Single(p => p.Permission == "Reports.Read.All"
                && p.Workload == "Microsoft 365 Copilot usage reports");
            StringAssert.Contains(ordinaryReports.Why, "email");
            Assert.IsFalse(ordinaryReports.Why.Contains("Copilot user-count"));
            StringAssert.Contains(copilotReports.Why, "Copilot user-count");
            StringAssert.Contains(report.WorkloadPermissions.Single(p => p.Permission == "ActivityFeed.Read"
                && p.Workload == "SharePoint / OneDrive audit").Why, "Audit.SharePoint");
            StringAssert.Contains(report.WorkloadPermissions.Single(p => p.Permission == "ActivityFeed.Read"
                && p.Workload == "Microsoft 365 Copilot audit").Why, "CopilotInteraction");
            StringAssert.Contains(report.WorkloadPermissions.Single(p => p.Permission == "Directory.Read.All"
                && p.Workload == "Teams deep analytics").Why, "Group.Read.All");
            var markdown = report.ToMarkdown();
            Assert.IsTrue(markdown.IndexOf("## Runtime API permissions by selected workload", StringComparison.Ordinal)
                < markdown.IndexOf("## Application permissions", StringComparison.Ordinal),
                "The per-import list must be prominent, not buried in the consolidated categories.");
        }

        [TestMethod]
        public void PermissionRows_ExplicitlyShowNoGraphGrantAndSeparateDelegatedAccess()
        {
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.WebTraffic = true;
            config.SolutionConfig.ImportTaskSettings.AzureCostManagement = true;
            config.SolutionConfig.ImportTaskSettings.CopilotStudioCredits = true;
            var report = DeploymentPrerequisites.Build(config);
            Assert.AreEqual(3, report.WorkloadPermissions.Count(p => p.NoApplicationGrant));
            Assert.IsTrue(report.WorkloadPermissions.Any(p => !p.NoApplicationGrant
                && p.Requirement.Category == PrerequisiteCategory.DelegatedConnections));
            StringAssert.Contains(report.WorkloadPermissions.Single(p => p.Workload == "SharePoint page traffic").Why, "no runtime Graph");
            config.SolutionConfig.ImportTaskSettings.Copilot = true;
            report = DeploymentPrerequisites.Build(config);
            Assert.IsTrue(report.WorkloadPermissions.Where(p => p.Workload == "Microsoft 365 Copilot audit")
                .Any(p => p.Need == "Optional extra" && p.Permission == "OnlineMeetings.Read.All"));
            Assert.IsFalse(report.Requirements.Any(r => r.Category == PrerequisiteCategory.ApplicationPermissions
                && r.Name == "OnlineMeetings.Read.All"));
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void SelectedOptionalResources_ExplainRemovalAndCallsDependencyWithoutChangingSettings(bool calls)
        {
            var config = MinimalConfig();
            config.CognitiveServicesEnabled = true;
            config.FoundryPromptEnabled = true;
            config.ServiceBusEnabled = true;
            config.SolutionConfig.ImportTaskSettings.Calls = calls;
            var before = config.SolutionConfig.ImportTaskSettings.ToSettingsString();
            var report = DeploymentPrerequisites.Build(config);
            Assert.AreEqual(3, report.OptionalComponents.Count);
            var bus = report.OptionalComponents.Single(c => c.Id == "service-bus");
            Assert.AreEqual(!calls, bus.CanRemoveWithoutChangingImports);
            StringAssert.Contains(bus.FunctionalityLost, "call-record");
            StringAssert.Contains(report.OptionalComponents.Single(c => c.Id == "language").FunctionalityLost, "sentiment");
            StringAssert.Contains(report.OptionalComponents.Single(c => c.Id == "openai").FunctionalityLost, "prompt-categorisation");
            var markdown = report.ToMarkdown();
            StringAssert.Contains(markdown, "Selected Azure components you could leave out");
            StringAssert.Contains(markdown, "does not delete existing Azure resources");
            StringAssert.Contains(markdown, calls ? "First deselect Teams calls" : "Teams calls import is not selected");
            Assert.AreEqual(before, config.SolutionConfig.ImportTaskSettings.ToSettingsString());
            Assert.IsTrue(config.CognitiveServicesEnabled && config.FoundryPromptEnabled && config.ServiceBusEnabled);
            config.CognitiveServicesEnabled = config.ServiceBusEnabled = config.FoundryPromptEnabled = false;
            Assert.AreEqual(0, DeploymentPrerequisites.Build(config).OptionalComponents.Count,
                "Only actually selected add-on services belong in the removal review.");
        }

        [TestMethod]
        public void Infrastructure_TracksSelectedOptionsAndSeparatesManagedIdentities()
        {
            var config = MinimalConfig();
            var initial = DeploymentPrerequisites.Build(config);
            Assert.AreEqual(0, initial.Workloads.Count);
            Assert.IsFalse(initial.Requirements.Any(r => r.Category == PrerequisiteCategory.ApplicationPermissions));
            Assert.IsFalse(initial.Requirements.Any(r => r.Id == "resource-service-bus"));
            config.ServiceBusEnabled = true;
            config.CognitiveServicesEnabled = true;
            config.FoundryPromptEnabled = true;
            config.HealthMonitoring.Enabled = true;
            config.NetworkConfig.Enabled = true;
            config.NetworkConfig.AllowPublicAccess = false;
            config.NetworkConfig.DeployDnsZones = false;
            config.SqlAuthMode = SqlServerAuthMode.EntraId;
            config.SQLEntraDatabaseUsers.Add(new SqlDatabaseUser { Login = "reader@contoso.example" });
            config.SolutionConfig.ImportTaskSettings.GraphUsageReports = true;
            var report = DeploymentPrerequisites.Build(config);
            foreach (var id in new[] { "resource-service-bus", "resource-language", "resource-openai",
                "resource-health", "resource-private-network", "resource-private-dns", "resource-automation", "resource-hybrid-worker" })
                Assert.IsTrue(report.Requirements.Any(r => r.Id == id), id);
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "resource-private-dns").AdminAction, "disabled");
            var sqlRuntime = report.Requirements.Single(r => r.Id == "sql-runtime");
            StringAssert.Contains(sqlRuntime.Identity, "App Service");
            StringAssert.Contains(sqlRuntime.Name, "CREATE TABLE + ALTER ON SCHEMA::dbo");
            Assert.IsFalse(sqlRuntime.Name.Contains("db_ddladmin"), "The old DDL role is not a runtime prerequisite.");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "automation-sql").Identity, "Automation");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "sql-additional-users").Purpose, "db_owner, not read-only");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "resource-sql").AdminAction, "S2");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "access-service-bus").Scope, "graphcalls");
            foreach (var id in new[] { "access-blob", "access-table", "access-language", "access-openai", "access-service-bus" })
                Assert.IsFalse(report.Requirements.Single(r => r.Id == id).Scope.Contains("resource group"),
                    id + ": the installer now assigns data-plane roles on the one resource, not the resource group.");

            config.ServiceBusEnabled = false;
            config.SolutionConfig.ImportTaskSettings.Calls = true;
            StringAssert.Contains(DeploymentPrerequisites.Build(config).Requirements
                .Single(r => r.Id == "resource-service-bus").AdminAction, "disabled");
            StringAssert.Contains(DeploymentPrerequisites.Build(config).Requirements
                .Single(r => r.Id == "resource-service-bus").Responsibility, "Not currently scheduled");
            config.NetworkConfig.AllowPublicAccess = true;
            Assert.IsFalse(DeploymentPrerequisites.Build(config).Requirements.Any(r => r.Id == "resource-hybrid-worker"),
                "Publicly reachable data services do not require a new Hybrid Worker VM when none is selected.");
            Assert.IsTrue(DeploymentPrerequisites.Build(config).Requirements.Any(r => r.Id == "resource-automation"),
                "The installer still provisions Automation for usage reports without a Hybrid Worker.");
        }

        [TestMethod]
        public void DelegatedBillingConnections_AreNotMistakenForRuntimeApplicationGrants()
        {
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.CopilotStudioCredits = true;
            config.SolutionConfig.ImportTaskSettings.CopilotCostManagement = true;
            var report = DeploymentPrerequisites.Build(config);
            var delegated = report.Requirements.Where(r => r.Category == PrerequisiteCategory.DelegatedConnections).ToArray();
            Assert.AreEqual(5, delegated.Length);
            var studio = delegated.Single(r => r.Id == "studio-connection");
            StringAssert.Contains(studio.AdminAction, "/signin-agent-costs");
            Assert.AreEqual("CopilotStudio.Licenses.Read", studio.Name);
            var environmentNames = report.WorkloadPermissions.Single(r => r.Permission == "EnvironmentManagement.Environments.Read");
            Assert.AreEqual("Optional extra", environmentNames.Need);
            StringAssert.Contains(environmentNames.Requirement.AdminAction, "environment IDs");
            StringAssert.Contains(delegated.Single(r => r.Name == "CopilotCostManagement.Read.All").AdminAction, "Global Reader");
            Assert.IsFalse(report.Requirements.Any(r => r.Name == "Licensing.Read"));
            StringAssert.Contains(report.ToMarkdown(), "beta and not supported for production");
        }

        [TestMethod]
        public void PlatformChecks_ListSelectedDestinationsAndProvidersWithoutUnrelatedServices()
        {
            var config = MinimalConfig();
            config.DownloadLatestStable = false;
            config.SolutionConfig.ImportTaskSettings.WebTraffic = true;
            var report = DeploymentPrerequisites.Build(config);
            Assert.IsFalse(report.Requirements.Any(r => r.Id == "check-network" || r.Id == "check-release-download"
                || r.Id == "check-calls-network" || r.Id == "check-ai-network" || r.Id == "check-private-dns-routing"));
            var providers = report.Requirements.Single(r => r.Id == "check-provider-registration").AdminAction;
            StringAssert.Contains(providers, "Microsoft.Web");
            StringAssert.Contains(providers, "Microsoft.Network");
            StringAssert.Contains(providers, "even when VNet deployment is disabled");
            Assert.IsFalse(providers.Contains("Microsoft.ServiceBus")
                || providers.Contains("Microsoft.CognitiveServices") || providers.Contains("Microsoft.Automation"));
            var apis = report.Requirements.Single(r => r.Id == "check-runtime-api-network").AdminAction;
            Assert.IsFalse(apis.Contains("manage.office.com") || apis.Contains("api.powerplatform.com"));
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "check-sql-network").Scope, "TCP 1433");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "check-storage-network").Scope, ".table.core.windows.net");

            config.DownloadLatestStable = true;
            config.NetworkConfig.Enabled = true;
            config.NetworkConfig.AllowPublicAccess = false;
            config.CognitiveServicesEnabled = true;
            config.FoundryPromptEnabled = true;
            config.SolutionConfig.ImportTaskSettings.Calls = true;
            config.SolutionConfig.ImportTaskSettings.Copilot = true;
            config.SolutionConfig.ImportTaskSettings.CopilotStudioCredits = true;
            config.SolutionConfig.ImportTaskSettings.GraphUsageReports = true;
            report = DeploymentPrerequisites.Build(config);
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "check-calls-network").Scope, "TCP 5671");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "check-calls-network").AdminAction, "only TCP 443 is not sufficient");
            providers = report.Requirements.Single(r => r.Id == "check-provider-registration").AdminAction;
            foreach (var provider in new[] { "Microsoft.ServiceBus", "Microsoft.Network", "Microsoft.CognitiveServices", "Microsoft.Automation" })
                StringAssert.Contains(providers, provider);
            apis = report.Requirements.Single(r => r.Id == "check-runtime-api-network").AdminAction;
            foreach (var host in new[] { "graph.microsoft.com", "manage.office.com", "api.powerplatform.com", "reports.office.com" })
                StringAssert.Contains(apis, host);
            var dns = report.Requirements.Single(r => r.Id == "check-private-dns-routing").AdminAction;
            StringAssert.Contains(dns, "privatelink.table.core.windows.net");
            StringAssert.Contains(dns, "privatelink.openai.azure.com");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "check-policy-compatibility").AdminAction, "SCM basic publishing is forbidden and never turns it back on");
            Assert.IsTrue(report.Requirements.Any(r => r.Id == "check-release-download"));
        }

        [TestMethod]
        public void Handoff_ExplainsAutomaticSetupAndManualExceptionsForANewReader()
        {
            var config = MinimalConfig();
            config.SqlAuthMode = SqlServerAuthMode.EntraId;
            config.SolutionConfig.ImportTaskSettings.AzureCostManagement = true;
            config.SolutionConfig.ImportTaskSettings.GraphUsageReports = true;
            config.NetworkConfig.Enabled = true;
            config.NetworkConfig.AllowPublicAccess = false;
            config.NetworkConfig.DeployDnsZones = false;
            var report = DeploymentPrerequisites.Build(config);
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "resource-sql").Responsibility, "Installer creates");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "sql-runtime").Responsibility, "Installer configures");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "azure-cost-reader").Responsibility, "does not grant");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "resource-hybrid-worker").Responsibility, "does not create the VM");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "resource-private-dns").Responsibility, "Network owner supplies DNS");
            var markdown = report.ToMarkdown();
            foreach (var heading in new[] { "What this document is for", "How setup is divided",
                "Identities and permission types", "Selected deployment options", "**Who sets this up:**", "**Setup notes and checks:**" })
                StringAssert.Contains(markdown, heading);
            Assert.IsFalse(markdown.Contains("**Administrator action:**"));
            Assert.IsFalse(markdown.Contains("Connectivity, providers, policy and capacity"));
            Assert.IsTrue(report.Requirements.All(r => !string.IsNullOrWhiteSpace(r.Responsibility)));
        }

        [TestMethod]
        public void Markdown_ExcludesEnteredValuesAndDoesNotMutateConfiguration()
        {
            const string sentinel = "contoso-sensitive-synthetic-sentinel";
            var config = MinimalConfig();
            config.ResourceGroupName = config.StorageAccountName = config.AppServiceWebAppName =
                config.SQLServerDatabaseName = config.CognitiveServiceName = sentinel;
            config.Subscription.SubId = config.InstallerAccount.ClientId = config.InstallerAccount.Secret =
                config.RuntimeAccountOffice365.ClientId = config.RuntimeAccountOffice365.Secret = sentinel;
            config.SharePointConfig.TargetSites.Add("https://" + sentinel + ".sharepoint.com/sites/test");
            config.SqlAuthMode = SqlServerAuthMode.EntraId;
            config.SQLEntraDatabaseUsers.Add(new SqlDatabaseUser { Login = sentinel, ObjectId = sentinel });
            config.SolutionConfig.ImportTaskSettings.Copilot = true;
            var before = config.SolutionConfig.ImportTaskSettings.ToSettingsString();
            var report = DeploymentPrerequisites.Build(config);
            var markdown = report.ToMarkdown();
            Assert.IsFalse(markdown.Contains(sentinel));
            Assert.IsFalse(string.Join("\n", report.Requirements.Select(r => r.Details)).Contains(sentinel));
            Assert.AreEqual(before, config.SolutionConfig.ImportTaskSettings.ToSettingsString());
            Assert.AreEqual(sentinel, config.RuntimeAccountOffice365.Secret);
            StringAssert.Contains(markdown, "Administrator handoff checklist");
            StringAssert.Contains(markdown, "Office 365 Management APIs");
            foreach (var requirement in report.Requirements)
            {
                Assert.IsTrue(Uri.TryCreate(requirement.Reference, UriKind.Absolute, out var uri));
                Assert.AreEqual("https", uri.Scheme);
                Assert.IsTrue(!string.IsNullOrEmpty(requirement.AdminAction) && !string.IsNullOrEmpty(requirement.Scope));
            }
        }

        [TestMethod]
        public void ConversationContent_ListsApprovalReadersAndSummaryModelOnlyWhenContentIsKept()
        {
            var ids = new[] { "check-conversation-content", "sql-conversation-content-readers", "resource-conversation-summaries",
                "access-conversation-summaries", "check-conversation-summaries-network" };
            string[] Listed(SolutionInstallConfig c) => DeploymentPrerequisites.Build(c).Requirements.Select(r => r.Id).Where(id => ids.Contains(id)).ToArray();
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            Assert.AreEqual(0, Listed(config).Length, "Both switches are off by default.");
            config.ConversationContent.FullCaptureEnabled = true;
            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = false;
            Assert.AreEqual(0, Listed(config).Length, "Nothing is captured without the interaction-history import.");

            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            var report = DeploymentPrerequisites.Build(config);
            CollectionAssert.AreEquivalent(ids.Take(2).ToArray(), Listed(config));
            var readers = report.Requirements.Single(r => r.Id == "sql-conversation-content-readers");
            StringAssert.Contains(readers.Name, "conversation_content_reader");
            StringAssert.Contains(readers.Responsibility, "adds no one");
            CollectionAssert.AreEqual(new[] { PrerequisiteOwner.DatabaseOwner }, readers.Owners.ToArray());
            Assert.AreEqual(PrerequisiteStage.AfterDeployment, readers.Stage);
            var approval = report.Requirements.Single(r => r.Id == "check-conversation-content");
            CollectionAssert.Contains(approval.Owners.ToArray(), PrerequisiteOwner.PrivacyOwner);
            CollectionAssert.Contains(approval.Workloads.ToArray(), "Copilot AI interaction history");
            StringAssert.Contains(approval.Purpose, "conversation reads do not create access-audit records");
            StringAssert.Contains(approval.AdminAction, "256 bytes of sensitive search data");
            StringAssert.Contains(approval.Purpose, "any retained period");
            StringAssert.Contains(approval.AdminAction, "db_securityadmin");

            const string sentinel = "contoso-sensitive-synthetic-sentinel";
            config.ConversationContent.FullCaptureEnabled = false;
            config.ConversationContent.SummariesEnabled = true;
            config.ConversationContent.SummaryEndpoint = "https://" + sentinel + ".openai.azure.com/";
            config.ConversationContent.SummaryDeployment = sentinel;
            config.NetworkConfig.Enabled = true;
            report = DeploymentPrerequisites.Build(config);
            CollectionAssert.AreEquivalent(ids, Listed(config), "Summaries are conversation content too, so they need approval and readers.");
            var access = report.Requirements.Single(r => r.Id == "access-conversation-summaries");
            Assert.AreEqual("Cognitive Services OpenAI User", access.Name);
            StringAssert.Contains(access.Purpose, "other data-plane features",
                "The role grants more than inference: it reads the resource's settings and deployments and uses features such as assistants.");
            StringAssert.Contains(access.Purpose, "cannot read the resource's keys");
            Assert.IsFalse(access.Purpose.Contains("inference calls only"), "The role is not limited to inference calls.");
            StringAssert.EndsWith(access.Reference, "#cognitive-services-openai-user", "Link the role's own definition, which lists everything it grants.");
            StringAssert.Contains(access.Responsibility, "no assignment on a separate summary resource");
            CollectionAssert.AreEqual(new[] { PrerequisiteOwner.AzureOwner }, access.Owners.ToArray());
            StringAssert.Contains(access.AdminAction, "shared Azure OpenAI",
                "The installer does assign the role on the shared resource it deploys.");
            StringAssert.Contains(access.AdminAction, "unless the runtime app already holds it");
            var resource = report.Requirements.Single(r => r.Id == "resource-conversation-summaries");
            StringAssert.Contains(resource.Responsibility, "creates and changes nothing on this separate resource");
            CollectionAssert.AreEqual(new[] { PrerequisiteOwner.AzureOwner }, resource.Owners.ToArray());
            Assert.AreEqual(PrerequisiteStage.BeforeDeployment, resource.Stage);
            StringAssert.Contains(resource.AdminAction, "max_tokens", "A model that rejects the importer's request parameters never summarises.");
            StringAssert.Contains(resource.AdminAction, "synthetic text");
            StringAssert.Contains(resource.AdminAction, "isn't retried",
                "A response whose gap was recorded isn't retried, so fixing the model later doesn't summarise it.");
            Assert.IsFalse(resource.AdminAction.Contains("is recorded as a gap"),
                "Recording a gap can fail too; only a response whose gap was recorded stays unsummarised.");
            StringAssert.Contains(resource.AdminAction, "no summary gap covers it",
                "A response whose gap couldn't be recorded is offered again if the import reads it again and no other summary gap covers it.");
            StringAssert.Contains(resource.AdminAction, "a stored outcome, such as a refusal, counts",
                "A response with a stored outcome isn't offered again either.");
            StringAssert.Contains(resource.AdminAction, "A request rejected for its parameters is a failed call",
                "The gap advice is for failed calls, such as a request the model rejects for its parameters.");
            StringAssert.Contains(resource.AdminAction, "the importer tries to store it as an outcome instead",
                "A refusal, including the content filter's 400 on the request, is queued to be stored as an outcome, not given a model-failure gap; if that write fails, it's handled as any summary that couldn't be stored.");
            Assert.IsFalse(resource.AdminAction.Contains("For a rejected request"),
                "A request the content filter rejects is a refusal, not a failed call.");
            Assert.IsFalse(resource.AdminAction.Contains("never summarised later"),
                "Only a response whose gap was recorded stays unsummarised.");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "check-conversation-summaries-network").AdminAction, "privatelink.openai.azure.com");
            Assert.IsFalse(report.ToMarkdown().Contains(sentinel), "The summary model's endpoint and deployment are entered values.");

            config.ConversationContent.FullCaptureEnabled = true;
            report = DeploymentPrerequisites.Build(config);
            CollectionAssert.AreEquivalent(ids, Listed(config), "With both switches on, every conversation-content row is listed.");
            StringAssert.StartsWith(report.Requirements.Single(r => r.Id == "check-conversation-content").Purpose,
                "Full prompts and responses, and model-written response summaries, are", "The approval names both kinds of content kept.");
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ConversationContent_SharedSummaryModelIsProvisionedAndGrantedAccessIndependentlyOfCategorisation(bool categorisation)
        {
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            config.FoundryPromptEnabled = true;
            config.FoundryPromptCategorisationEnabled = categorisation;
            config.ConversationContent.SummariesEnabled = true;
            var report = DeploymentPrerequisites.Build(config);
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "resource-conversation-summaries").Responsibility,
                "connects summaries automatically");
            var access = report.Requirements.Single(r => r.Id == "access-conversation-summaries");
            CollectionAssert.Contains(access.Owners.ToArray(), PrerequisiteOwner.Installer);
            StringAssert.Contains(access.AdminAction, "even with categorisation off");
            StringAssert.Contains(access.AdminAction, "No manual summary-specific assignment");
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "check-conversation-summaries-network").AdminAction,
                "installer manages its selected private endpoint");
            Assert.IsFalse(report.OptionalComponents.Single(c => c.Id == "openai").CanRemoveWithoutChangingImports);
            StringAssert.Contains(report.OptionalComponents.Single(c => c.Id == "openai").Status, "shared-model summaries");
        }

        [TestMethod]
        public void ConversationContent_RetentionEnteredNeverReachesTheReport()
        {
            const int enteredRetentionDays = 2917;
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            config.ConversationContent.FullCaptureEnabled = true;
            config.ConversationContent.SummariesEnabled = true;
            config.ConversationContent.SummaryEndpoint = "https://contoso-summaries.openai.azure.com/";
            config.ConversationContent.SummaryDeployment = "contoso-summaries";
            Assert.AreEqual(ConversationContentSettings.DefaultRetentionDays, config.ConversationContent.RetentionDays);
            var withDefaultRetention = DeploymentPrerequisites.Build(config).ToMarkdown();

            config.ConversationContent.RetentionDays = enteredRetentionDays;
            Assert.AreEqual(0, config.ConversationContent.GetErrors().Count, "The retention entered must be one the config file accepts.");
            var withEnteredRetention = DeploymentPrerequisites.Build(config).ToMarkdown();

            Assert.IsFalse(withEnteredRetention.Contains(enteredRetentionDays.ToString(CultureInfo.InvariantCulture)),
                "The report reads only the import selection and the two switches, never the retention entered.");
            Assert.AreEqual(withDefaultRetention, withEnteredRetention, "The retention entered must not change the report.");
        }

        [TestMethod]
        public void ConversationContent_SummaryNetworkAdviceDoesNotDependOnTheAnalyticsNetwork()
        {
            const string sentinel = "contoso-sensitive-synthetic-sentinel";
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            config.ConversationContent.SummariesEnabled = true;
            config.ConversationContent.SummaryEndpoint = "https://" + sentinel + ".openai.azure.com/";
            config.ConversationContent.SummaryDeployment = sentinel;
            (string action, string markdown) Advice(bool analyticsNetwork)
            {
                config.NetworkConfig.Enabled = analyticsNetwork;
                var report = DeploymentPrerequisites.Build(config);
                return (report.Requirements.Single(r => r.Id == "check-conversation-summaries-network").AdminAction, report.ToMarkdown());
            }
            var withAnalyticsNetwork = Advice(true);
            var withoutAnalyticsNetwork = Advice(false);

            Assert.AreEqual(withAnalyticsNetwork.action, withoutAnalyticsNetwork.action,
                "The summary resource's network is its own, so the analytics network setting must not change the advice.");
            foreach (var advice in new[] { withAnalyticsNetwork, withoutAnalyticsNetwork })
            {
                StringAssert.Contains(advice.action, "firewall", "A summary resource with public network access has its own firewall.");
                StringAssert.Contains(advice.action, "privatelink.openai.azure.com", "A summary resource with private endpoints only needs its private DNS name.");
                Assert.IsFalse(advice.markdown.Contains(sentinel), "The summary model's endpoint and deployment are entered values.");
            }
        }

        [TestMethod]
        public void InteractionHistory_ExplainsItsLanguageAnalysisSwitches_OnlyWhenSelected()
        {
            const string id = "check-interaction-analysis";
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.GraphTeams = true;
            Assert.IsFalse(DeploymentPrerequisites.Build(config).Requirements.Any(r => r.Id == id),
                "Only the interaction-history import sends Copilot prompts to Azure AI Language.");

            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            var row = DeploymentPrerequisites.Build(config).Requirements.Single(r => r.Id == id);
            CollectionAssert.Contains(row.Workloads.ToArray(), "Copilot AI interaction history");
            foreach (var setting in new[] { nameof(global::Common.Entities.Config.AppConfig.CopilotInteractionSentimentEnabled),
                nameof(global::Common.Entities.Config.AppConfig.CopilotInteractionKeyPhrasesEnabled),
                nameof(global::Common.Entities.Config.AppConfig.CopilotInteractionLanguageDetectionEnabled) })
                StringAssert.Contains(row.Purpose, setting);
            StringAssert.Contains(row.Purpose, "With all three off, no prompt is sent to Azure AI Language, even when an endpoint is configured");
            foreach (var needed in new[] { "CognitiveEndpoint", "CognitiveKey", "Cognitive Services User" })
                StringAssert.Contains(row.AdminAction, needed);
            StringAssert.Contains(row.AdminAction, "No Microsoft Graph permission");

            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = false;
            Assert.IsFalse(DeploymentPrerequisites.Build(config).Requirements.Any(r => r.Id == id), "Deselected, the row goes.");
        }

        [TestMethod]
        public void ConversationContent_TellsTheDbaWhatTheUpgradeNeeds_AndWhenTheServiceRoleIsAddedByHand()
        {
            const string upgradeId = "sql-conversation-content-upgrade", serviceId = "sql-conversation-content-service";
            var config = MinimalConfig();
            config.SqlAuthMode = SqlServerAuthMode.EntraId;
            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            string[] Listed() => DeploymentPrerequisites.Build(config).Requirements.Select(r => r.Id)
                .Where(i => i == upgradeId || i == serviceId).ToArray();
            config.ConversationContent.FullCaptureEnabled = true;
            var report = DeploymentPrerequisites.Build(config);
            var upgrade = report.Requirements.Single(r => r.Id == upgradeId);
            CollectionAssert.AreEquivalent(new[] { "Shared solution infrastructure", "Copilot AI interaction history" }, upgrade.Workloads.ToArray(),
                "Every schema upgrade applies the migration, and the history import is what captures, so the row belongs to both.");
            Assert.AreEqual(PrerequisiteCategory.DeploymentAccess, upgrade.Category);
            StringAssert.Contains(upgrade.Name, "CONTROL");
            StringAssert.Contains(upgrade.Purpose, "dbo or a member of db_owner");
            StringAssert.Contains(upgrade.Purpose, "runs conversation_content.validate_install, and the upgrade is recorded only when that passes");
            StringAssert.Contains(upgrade.AdminAction, ".manual.sql");
            StringAssert.Contains(upgrade.AdminAction, "in migration-id order: 202612041500001_AddCopilotConversationContent.manual.sql, then 202612141500001_AddConversationThreads.manual.sql, then 202612161230001_SimplifyConversationReads.manual.sql",
                "Name the complete prerequisite chain, including the procedure-only read upgrade.");
            StringAssert.Contains(upgrade.Purpose, "without deleting content or historical audit records");
            StringAssert.Contains(upgrade.AdminAction, "run 202612141500001_AddConversationThreads.manual.sql again",
                "Re-running the first script breaks validate_install on the audit's new columns; the cure is the second script, never dropping the audit.");
            StringAssert.Contains(upgrade.Purpose, "This database has not been upgraded to the version that lists and searches conversations",
                "Name the portal's message for a database without the threads migration.");
            StringAssert.Contains(upgrade.AdminAction, "Never grant CONTROL or db_owner to the App Service identity");
            var service = report.Requirements.Single(r => r.Id == serviceId);
            Assert.AreEqual(PrerequisiteCategory.RuntimeAccess, service.Category);
            StringAssert.Contains(service.Purpose, "A schema-only upgrade (File > Upgrade Database Schema, or the migration's .manual.sql script) creates the role but adds no one");
            StringAssert.Contains(service.AdminAction, "ALTER ROLE conversation_content_service ADD MEMBER [<App Service name>];");
            StringAssert.Contains(service.AdminAction, "IS_ROLEMEMBER(N'conversation_content_service', N'<App Service name>')");
            StringAssert.Contains(service.AdminAction, "service-role-missing", "Name the importer log line an admin can search for.");
            StringAssert.Contains(service.AdminAction, "not a member of conversation_content_service", "Name the portal's message too.");
            StringAssert.Contains(service.AdminAction, "the next Copilot interaction history import that reaches capture and can start it logs its capture start line",
                "Confirm with what appears once the role works, not with lines that stop appearing.");
            StringAssert.Contains(service.AdminAction, "With only summaries switched on and " + ConversationContentSettings.SummaryEndpointName + " or " +
                ConversationContentSettings.SummaryDeploymentName + " missing or invalid, capture can't start whatever the role",
                "Summaries alone with no valid model never start capture, so no start line appears however the role is granted.");
            StringAssert.Contains(service.AdminAction, "once CopilotInteractionHistoryIntervalHours (24 hours by default) has passed since its last successful run",
                "The import's own interval decides when, and an import that stops before capture (no Graph consent, say) shows nothing.");
            StringAssert.Contains(service.AdminAction, "runs only when an importer cycle reaches it and finds it due: whenever the time of its last successful run " +
                "can't be read (before its first success, or while the runtime state store can't be read), on every cycle while " +
                "CopilotInteractionHistoryIntervalHours is 0 or ForceGraphMetadataImport is true",
                "The interval is checked when a cycle reaches the import. No readable stamp (the store fails open), a zero interval and the force switch don't wait for it.");
            Assert.IsFalse(service.AdminAction.Contains("due: on its first run"), "An unreadable stamp also makes the import due, not only a first run.");
            StringAssert.Contains(service.AdminAction, "each Copilot interaction history import whose capture gets as far as checking the content store also logs a Warning",
                "Summaries alone with an invalid model stop before the content store is checked, so no no-content-role line appears then.");
            StringAssert.Contains(service.AdminAction, "also logs a Warning that nothing is captured: because the content store could not be read (no-content-role), or",
                "Without any conversation-content role the status read itself fails, so capture logs no-content-role: name that cause, not only the reader/auditor one.");
            Assert.IsFalse(service.AdminAction.Contains("import that reaches capture also logs"),
                "Reaching capture isn't enough: capture logs no-content-role only once it checks the content store.");
            StringAssert.Contains(service.AdminAction, "or, when the identity is in conversation_content_reader or conversation_content_auditor instead, " +
                "because the importer's database identity is not a member of conversation_content_service.",
                "An identity in another conversation-content role can read the status, so capture logs that line, not no-content-role.");
            Assert.IsFalse(service.AdminAction.Contains("instead of the no-content-role Warning"),
                "Either Warning gives way to the capture start line, so the confirmation names neither alone.");
            Assert.IsFalse(service.AdminAction.Contains("runs again once"), "The interval makes the import due; a later cycle runs it.");
            Assert.IsFalse(service.AdminAction.Contains("up to a day"), "The interval can be set longer than a day, so never promise one.");
            Assert.IsFalse(service.AdminAction.Contains("importer's next cycle logs its capture start line"),
                "Capture runs inside the history import, which is due every 24 hours by default, not every importer cycle.");
            StringAssert.Contains(service.AdminAction, "never grant it CONTROL or db_owner");
            Assert.IsFalse(report.Requirements.Any(r => r.Category == PrerequisiteCategory.RuntimeAccess && r.Name.Contains("CONTROL")),
                "The runtime identity never needs CONTROL.");

            config.ConversationContent.FullCaptureEnabled = false;
            config.ConversationContent.SummariesEnabled = true;
            CollectionAssert.AreEquivalent(new[] { upgradeId, serviceId }, Listed(), "Summaries are kept in the same schema.");

            config.SqlAuthMode = SqlServerAuthMode.SqlLogin;
            CollectionAssert.AreEquivalent(new[] { upgradeId }, Listed(), "The legacy SQL login connects as dbo, so there is no role to add.");
            var legacy = DeploymentPrerequisites.Build(config).Requirements.Single(r => r.Id == upgradeId);
            StringAssert.Contains(legacy.AdminAction, "connects as the database's dbo, which the procedures accept, so no role change is needed");
            StringAssert.Contains(legacy.AdminAction, "Never grant CONTROL or db_owner to the App Service identity");
        }

        [TestMethod]
        public void Markdown_EscapesEveryAngleBracket_SoTheAppServiceNamePlaceholderSurvivesRendering()
        {
            var config = MinimalConfig();
            config.SqlAuthMode = SqlServerAuthMode.EntraId;
            config.CognitiveServicesEnabled = config.ServiceBusEnabled = config.FoundryPromptEnabled = true;
            foreach (var property in ImportTaskSettings.GetImportPropertyInfos())
                property.SetValue(config.SolutionConfig.ImportTaskSettings, true);
            config.ConversationContent.FullCaptureEnabled = true;
            config.ConversationContent.SummariesEnabled = true;
            var report = DeploymentPrerequisites.Build(config);
            var markdown = report.ToMarkdown();

            StringAssert.Contains(markdown, @"ADD MEMBER [\<App Service name>];",
                "Markdown reads an unescaped <App Service name> as an HTML tag and drops it, leaving ADD MEMBER [].");
            StringAssert.Contains(markdown, @"N'\<App Service name>'");
            var unescaped = UnescapedAngleBrackets(markdown);
            Assert.AreEqual(0, unescaped.Count, "Every < in the export is escaped except a table cell's <br>: " + string.Join(" | ", unescaped));
            StringAssert.Contains(report.Requirements.Single(r => r.Id == "sql-conversation-content-service").AdminAction,
                "ADD MEMBER [<App Service name>];", "The installer shows the raw text, which needs no escaping.");
        }

        [TestMethod]
        public void Markdown_DoublesBackslashesBeforeWhatItEscapes_SoTheyStayLiteral()
        {
            var report = DeploymentPrerequisites.Build(MinimalConfig());
            var synthetic = new DeploymentRequirement
            {
                Id = "synthetic-backslashes", Category = PrerequisiteCategory.RuntimeAccess, Name = @"Contoso a\|b",
                Identity = @"C:\\<share>", Scope = "Contoso\\\r\nshare", Purpose = @"Copy it to C:\<folder>.", AdminAction = "None.",
                Responsibility = "Contoso", Reference = "https://contoso.example",
                Owners = new[] { PrerequisiteOwner.SolutionOperator }
            };
            var lineBreaks = new DeploymentRequirement
            {
                Id = "synthetic-line-breaks", Category = PrerequisiteCategory.RuntimeAccess, Name = "Contoso line breaks",
                Identity = "Fabrikam\\\rshare", Scope = "Northwind\\\nshare", Purpose = "None.", AdminAction = "None.",
                Responsibility = "Contoso", Reference = "https://contoso.example",
                Owners = new[] { PrerequisiteOwner.SolutionOperator }
            };
            report.Requirements = report.Requirements.Concat(new[] { synthetic, lineBreaks }).ToArray();
            var markdown = report.ToMarkdown();

            StringAssert.Contains(markdown, @"Copy it to C:\\\<folder>.",
                @"The backslash before < is doubled and the < escaped, which renders C:\<folder>. Escaping only the < gives C:\\<folder>, which renders C:\ and drops <folder> as a tag.");
            StringAssert.Contains(markdown, @"| C:\\\\\<share> |", "Each backslash of a run before < is doubled.");
            StringAssert.Contains(markdown, @"| Contoso a\\\|b |", @"In a table cell a backslash before | is doubled too: a\\|b renders a|b, dropping it.");
            StringAssert.Contains(markdown, @"| Contoso\\<br>share |", @"A backslash before a line break in a cell is doubled: Contoso\<br>share shows <br> as text.");
            StringAssert.Contains(markdown, @"| Fabrikam\\<br>share |", @"A lone CR is a line break too: dropping it joins the lines as Fabrikam\share.");
            StringAssert.Contains(markdown, @"| Northwind\\<br>share |", "A lone LF is a line break.");
            var unescaped = UnescapedAngleBrackets(markdown);
            Assert.AreEqual(0, unescaped.Count, "Every < in the export is escaped except a table cell's <br>: " + string.Join(" | ", unescaped));
        }

        // A < after an even number of backslashes (none included) is unescaped: each pair is one literal backslash.
        private static List<string> UnescapedAngleBrackets(string markdown) =>
            Regex.Matches(markdown, @"(?<!\\)(?:\\\\)*<(?!br>)").Cast<Match>().Select(m =>
                markdown.Substring(Math.Max(0, m.Index - 40), Math.Min(80, markdown.Length - Math.Max(0, m.Index - 40)))).ToList();

        [TestMethod]
        public void ConversationContent_WithNothingCaptured_StillHandsTheDbaTheUpgradeAndTheServiceRole_SoContentAlreadyKeptExpires()
        {
            const string upgradeId = "sql-conversation-content-upgrade", serviceId = "sql-conversation-content-service";
            var optIn = new[] { "check-conversation-content", "sql-conversation-content-readers", "check-conversation-content-settings",
                "resource-conversation-summaries", "access-conversation-summaries", "check-conversation-summaries-network" };
            var config = MinimalConfig();
            config.SqlAuthMode = SqlServerAuthMode.EntraId;
            Assert.IsFalse(config.ConversationContent.FullCaptureEnabled || config.ConversationContent.SummariesEnabled, "Both switches are off by default.");

            foreach (var history in new[] { false, true })
            {
                config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = history;
                var report = DeploymentPrerequisites.Build(config);
                var upgrade = report.Requirements.Single(r => r.Id == upgradeId);
                var service = report.Requirements.Single(r => r.Id == serviceId);
                CollectionAssert.AreEqual(new[] { "Shared solution infrastructure" }, upgrade.Workloads.ToArray(),
                    "Nothing is captured, but every schema upgrade still applies the migration.");
                CollectionAssert.AreEqual(new[] { "Shared solution infrastructure" }, service.Workloads.ToArray());
                StringAssert.Contains(upgrade.Purpose, "whether or not conversation content is switched on");
                StringAssert.Contains(upgrade.Purpose, "202612161500001_ExplainConversationAppMatches");
                StringAssert.Contains(upgrade.AdminAction, "then 202612161500001_ExplainConversationAppMatches.manual.sql");
                StringAssert.Contains(upgrade.AdminAction,
                    "before 202612181000001_BoundConversationCaptureGapStatus.manual.sql, then 202612181430001_PinConversationThreadPages.manual.sql");
                StringAssert.Contains(upgrade.AdminAction, "Pause portal reads and the Office 365 importer WebJob");
                StringAssert.Contains(upgrade.AdminAction,
                    "202612190940001_CheckpointCopilotTurnRepair.manual.sql before 202612221200001_WidenCopilotInteractionIds.manual.sql");
                StringAssert.Contains(upgrade.AdminAction, "202612221200001_WidenCopilotInteractionIds does rebuild them: plan a maintenance window");
                StringAssert.Contains(upgrade.AdminAction, "After 202612221200001_WidenCopilotInteractionIds.manual.sql run 202612281700001_IndexCopilotPromptSentiment.manual.sql");
                StringAssert.Contains(upgrade.AdminAction, "37 MiB per million interactions");
                StringAssert.Contains(upgrade.AdminAction, "After 202612281700001_IndexCopilotPromptSentiment.manual.sql run 202612282000001_FilterConversationSearch.manual.sql");
                StringAssert.Contains(upgrade.AdminAction, "EXECUTE and REFERENCES on the search_filter_list table type only to conversation_content_service");
                StringAssert.Contains(upgrade.AdminAction, "have a DBA run the matching manual script as dbo");
                StringAssert.Contains(upgrade.AdminAction, "Keep the conversation_content schema DENY");
                StringAssert.Contains(service.Purpose, "even with both capture switches off, so content kept earlier still expires",
                    "Switching capture off does not delete what was kept: expiry still needs the role.");
                StringAssert.Contains(service.AdminAction, "Do this even with both capture switches off");
                StringAssert.Contains(service.AdminAction, "an Information line while both are off",
                    "With both switches off the missing role is logged at Information, so say where to look.");
                Assert.IsFalse(report.Requirements.Any(r => optIn.Contains(r.Id)),
                    "Nothing is captured, so there is nothing to approve, read, configure or summarise.");
            }

            config.ConversationContent.FullCaptureEnabled = true;
            var captured = DeploymentPrerequisites.Build(config);
            var off = DeploymentPrerequisites.Build(MinimalEntraConfig());
            foreach (var id in new[] { upgradeId, serviceId })
            {
                var on = captured.Requirements.Single(r => r.Id == id);
                var withOff = off.Requirements.Single(r => r.Id == id);
                Assert.AreEqual(withOff.Purpose, on.Purpose, id + ": the text never depends on the switches, so adding the row again does not repeat it.");
                Assert.AreEqual(withOff.AdminAction, on.AdminAction, id);
                Assert.AreEqual(on.Purpose, on.PurposeFor("Copilot AI interaction history"), id);
            }

            config.SqlAuthMode = SqlServerAuthMode.SqlLogin;
            config.ConversationContent.FullCaptureEnabled = false;
            CollectionAssert.AreEquivalent(new[] { upgradeId }, DeploymentPrerequisites.Build(config).Requirements.Select(r => r.Id)
                .Where(i => i == upgradeId || i == serviceId).ToArray(), "The legacy SQL login connects as dbo, so there is no role to add.");

            SolutionInstallConfig MinimalEntraConfig()
            {
                var c = MinimalConfig();
                c.SqlAuthMode = SqlServerAuthMode.EntraId;
                return c;
            }
        }

        [TestMethod]
        public void ConversationContent_NamesTheConfigFileSettings_ButNeverTheValuesEntered()
        {
            const string id = "check-conversation-content-settings", sentinel = "contoso-sentinel";
            var config = MinimalConfig();
            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            config.ConversationContent.FullCaptureEnabled = true;
            config.ConversationContent.SummariesEnabled = true;
            config.ConversationContent.SummaryEndpoint = "https://contoso-summaries.openai.azure.com/";
            config.ConversationContent.SummaryDeployment = "contoso-summaries";
            var withDefaults = DeploymentPrerequisites.Build(config).ToMarkdown();

            config.ConversationContent.RetentionDays = 2917;
            config.ConversationContent.AuditRetentionDays = 3163;
            config.ConversationContent.SummariesMaxPerCycle = 87123;
            config.ConversationContent.SummaryEndpoint = "https://" + sentinel + "-summaries.openai.azure.com/";
            config.ConversationContent.SummaryDeployment = sentinel + "-deployment";
            Assert.AreEqual(0, config.ConversationContent.GetErrors().Count, "Every value entered must be one the config file accepts.");
            var withEntered = DeploymentPrerequisites.Build(config);

            var settings = withEntered.Requirements.Single(r => r.Id == id);
            StringAssert.Contains(settings.Purpose, "Configuration > Conversation content");
            foreach (var field in new[] { nameof(ConversationContentInstallConfig.FullCaptureEnabled), nameof(ConversationContentInstallConfig.SummariesEnabled),
                nameof(ConversationContentInstallConfig.RetentionDays), nameof(ConversationContentInstallConfig.AuditRetentionDays),
                nameof(ConversationContentInstallConfig.SummaryEndpoint), nameof(ConversationContentInstallConfig.SummaryDeployment) })
                StringAssert.Contains(settings.Purpose, nameof(BaseSolutionInstallConfig.ConversationContent) + "." + field);
            StringAssert.Contains(settings.Purpose, "0 keeps them indefinitely");
            StringAssert.Contains(settings.AdminAction, "a change made only on the App Service is undone at the next deployment");
            foreach (var appServiceOnly in new[] { ConversationContentSettings.ExpiryBudgetSecondsName,
                ConversationContentSettings.SummariesBudgetSecondsName, ConversationContentSettings.SummaryKeyName })
                StringAssert.Contains(settings.AdminAction, appServiceOnly);
            StringAssert.Contains(settings.AdminAction, "the DBA adds them to conversation_content_auditor");

            var markdown = withEntered.ToMarkdown();
            foreach (var entered in new[] { sentinel, "2917", "3163", "87123", "87,123" })
                Assert.IsFalse(markdown.Contains(entered), "The report names the settings but never shows a value entered: " + entered);
            Assert.AreEqual(withDefaults, markdown, "The values entered must not change the report.");

            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = false;
            Assert.IsFalse(DeploymentPrerequisites.Build(config).Requirements.Any(r => r.Id == id), "Nothing is captured without the interaction-history import.");
            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = true;
            config.ConversationContent.FullCaptureEnabled = config.ConversationContent.SummariesEnabled = false;
            Assert.IsFalse(DeploymentPrerequisites.Build(config).Requirements.Any(r => r.Id == id), "Both switches off: no conversation content.");
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void CallsWithoutServiceBus_IsABlockerForTheOperatorBeforeDeployment(bool serviceBus)
        {
            var config = MinimalConfig();
            config.ServiceBusEnabled = serviceBus;
            config.SolutionConfig.ImportTaskSettings.Calls = true;
            var report = DeploymentPrerequisites.Build(config);
            var bus = report.Requirements.Single(r => r.Id == "resource-service-bus");
            Assert.AreEqual(serviceBus ? PrerequisiteStatus.Required : PrerequisiteStatus.Blocker, bus.Status);
            Assert.AreEqual(serviceBus ? PrerequisiteOwner.Installer : PrerequisiteOwner.SolutionOperator, bus.Owners[0],
                "The installer cannot create a namespace while the operator has Service Bus turned off.");
            Assert.AreEqual(serviceBus ? PrerequisiteStage.DuringDeployment : PrerequisiteStage.BeforeDeployment, bus.Stage);
            Assert.AreEqual(serviceBus ? 0 : 1, report.Requirements.Count(r => r.Status == PrerequisiteStatus.Blocker));
        }

        [TestMethod]
        public void Markdown_OpensWithEachOwnersChecklist()
        {
            var config = MinimalConfig();
            config.ServiceBusEnabled = true;
            config.SolutionConfig.ImportTaskSettings.Calls = true;
            config.SolutionConfig.ImportTaskSettings.GraphTeams = true;
            var report = DeploymentPrerequisites.Build(config);
            var markdown = report.ToMarkdown();
            var start = markdown.IndexOf("## Checklist by owner", StringComparison.Ordinal);
            var end = markdown.IndexOf("## How setup is divided", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0 && start < end, "The owner checklists come before the background sections.");
            var checklist = markdown.Substring(start, end - start).Split('\n');
            Assert.AreEqual(report.Requirements.Sum(r => r.Owners.Count), checklist.Count(line => line.StartsWith("- ")),
                "An item with several owners is listed under each of them.");
            var installer = "### " + DeploymentPrerequisiteReport.OwnerTitle(PrerequisiteOwner.Installer) + " (";
            Assert.IsTrue(checklist.TakeWhile(line => !line.StartsWith(installer)).Any(line => line.StartsWith("- [ ] **")));
            var automatic = checklist.SkipWhile(line => !line.StartsWith(installer)).Skip(1)
                .TakeWhile(line => !line.StartsWith("### ")).ToArray();
            Assert.IsTrue(automatic.Any(line => line.StartsWith("- **")));
            Assert.IsFalse(automatic.Any(line => line.StartsWith("- [ ]")), "Nobody has to tick off what the installer does itself.");
        }

        [DataTestMethod]
        [DataRow(700, 640, 1.0f)]
        [DataRow(600, 500, 1.0f)]
        [DataRow(900, 750, 1.5f)]
        [DataRow(1200, 1000, 2.0f)]
        [DataRow(950, 800, 2.0f)]
        public void PrerequisitesPage_KeepsActionsAndDetailsReachableAndExportsFreshSelections(int width, int height, float scale)
        {
            RunSta(() =>
            {
                var config = MinimalConfig();
                foreach (var property in ImportTaskSettings.GetImportPropertyInfos())
                    property.SetValue(config.SolutionConfig.ImportTaskSettings, true);
                using (var page = new DeploymentPrerequisitesControl { Dock = DockStyle.Fill })
                using (var host = new Form { ShowInTaskbar = false })
                {
                    page.ConfigurationProvider = () => config;
                    page.RefreshConfiguration(config);
                    host.Controls.Add(page);
                    var size = new Size(width, height);
                    InstallerTestWindow.ShowAtClientSize(host, size);
                    if (scale != 1.0f) page.Font = new Font(page.Font.FontFamily, page.Font.Size * scale);
                    Application.DoEvents();
                    InstallerTestWindow.AssertSize(host, size, clientSize: true);
                    var grid = Find<DataGridView>(page, "prerequisiteRequirements");
                    var category = Find<ComboBox>(page, "prerequisiteCategory");
                    Assert.AreEqual("What to grant", category.SelectedItem.ToString(),
                        "What has to be granted must be the initial view when imports are selected.");
                    Assert.AreEqual(page.Report.Requirements.Count(r => r.Status == PrerequisiteStatus.Blocker
                        || r.Category != PrerequisiteCategory.AzureResources && r.Category != PrerequisiteCategory.OperationalChecks), grid.Rows.Count,
                        "What to grant leaves Azure resources and setup checks to All requirements, except blockers.");
                    Assert.IsFalse(grid.Columns["Why"].Visible);
                    Assert.IsTrue(grid.Columns["Status"].Visible, "Status must remain visible.");
                    Assert.IsTrue(grid.Columns["Owner"].Visible, "Owner must remain visible.");
                    if (width == 950 && scale == 2.0f)
                        Assert.IsFalse(grid.Columns["When"].Visible, "Compact enlarged text must exercise the secondary-column fallback.");
                    var selectedRequirement = (DeploymentRequirement)grid.CurrentRow.Tag;
                    StringAssert.Contains(Find<RichTextBox>(page, "prerequisiteDetails").Text,
                        DeploymentPrerequisiteReport.StageTitle(selectedRequirement.Stage),
                        "The selected requirement's stage must remain readable when its grid column is hidden.");
                    Assert.IsFalse(grid.Controls.OfType<HScrollBar>().Single().Visible,
                        "The requirement columns must fit the page; the details pane repeats any column left out. "
                        + "Grid: " + grid.ClientSize + "; " + string.Join(", ", grid.Columns.Cast<DataGridViewColumn>()
                            .Where(column => column.Visible).Select(column => column.Name + "=" + column.Width + " (minimum " + column.MinimumWidth + ")")));
                    Assert.IsTrue(grid.Rows.Cast<DataGridViewRow>().All(row => row.Tag is DeploymentRequirement));
                    category.SelectedItem = category.Items.Cast<object>().Single(item => item.ToString() == "Why, by workload");
                    Assert.AreEqual(page.Report.WorkloadPermissions.Count, grid.Rows.Count);
                    Assert.IsTrue(grid.Columns["Why"].Visible);
                    Assert.IsFalse(grid.Columns["Status"].Visible);
                    Assert.IsTrue(grid.Rows.Cast<DataGridViewRow>().All(row => row.Tag is WorkloadPermissionRow));
                    category.SelectedItem = category.Items.Cast<object>().Single(item => item.ToString() == "Application permissions");
                    Assert.IsTrue(category.Width >= category.Items.Cast<object>()
                        .Max(item => TextRenderer.MeasureText(item.ToString(), category.Font).Width) + 20,
                        "Category names must remain readable at enlarged fonts.");
                    Assert.IsTrue(grid.Rows.Count > 0);
                    Assert.IsTrue(grid.Rows.Cast<DataGridViewRow>().All(row =>
                        ((DeploymentRequirement)row.Tag).Category == PrerequisiteCategory.ApplicationPermissions));
                    grid.CurrentCell = grid.Rows[grid.Rows.Count - 1].Cells[0];
                    StringAssert.Contains(Find<RichTextBox>(page, "prerequisiteDetails").Text,
                        ((DeploymentRequirement)grid.CurrentRow.Tag).Name);
                    foreach (var name in new[] { "exportPrerequisites", "prerequisiteDetails", "prerequisiteReference" })
                    {
                        var control = Find<Control>(page, name);
                        page.ScrollControlIntoView(control);
                        Application.DoEvents();
                        Assert.IsTrue(page.ClientRectangle.IntersectsWith(page.RectangleToClient(
                            control.Parent.RectangleToScreen(control.Bounds))), name + " must be reachable.");
                        Assert.IsTrue(control.Width > 0 && control.Height > 0, name + " must have usable bounds.");
                    }
                    Assert.IsFalse(page.HorizontalScroll.Visible, "The page must wrap rather than require horizontal scrolling.");
                    Assert.IsTrue(grid.Height >= 100, "Keep a useful requirements viewport.");
                    Assert.IsTrue(Find<RichTextBox>(page, "prerequisiteDetails").Height >= 80, "Keep a useful detail viewport.");
                    var directory = Environment.GetEnvironmentVariable("INSTALLER_PREVIEW_DIR");
                    if (!string.IsNullOrEmpty(directory))
                    {
                        if (width == 700) page.ExportMarkdown(Path.Combine(directory, "prerequisites-example.md"));
                        page.AutoScrollPosition = Point.Empty;
                        using (var image = new Bitmap(host.Width, host.Height))
                        {
                            host.DrawToBitmap(image, new Rectangle(Point.Empty, host.Size));
                            image.Save(Path.Combine(directory, $"prerequisites-{width}-{height}-{scale}.png"));
                        }
                        page.ScrollControlIntoView(Find<Control>(page, "prerequisiteReference"));
                        using (var image = new Bitmap(host.Width, host.Height))
                        {
                            host.DrawToBitmap(image, new Rectangle(Point.Empty, host.Size));
                            image.Save(Path.Combine(directory, $"prerequisites-details-{width}-{height}-{scale}.png"));
                        }
                    }
                    var path = Path.Combine(Path.GetTempPath(), "prerequisites-" + Guid.NewGuid().ToString("N") + ".md");
                    try
                    {
                        config.SolutionConfig.ImportTaskSettings = new ImportTaskSettings { WebTraffic = true };
                        page.ExportMarkdown(path);
                        var actual = File.ReadAllText(path);
                        Assert.AreEqual(DeploymentPrerequisites.Build(config).ToMarkdown(), actual);
                        Assert.IsFalse(actual.Contains("Mail.Read"), "Export must refresh the configuration, not reuse stale preview rows.");
                        StringAssert.Contains(actual, "SharePoint page traffic");
                        StringAssert.Contains(actual, "Administrator handoff checklist");
                    }
                    finally { if (File.Exists(path)) File.Delete(path); }
                }
            });
        }

        [DataTestMethod]
        [DataRow(700, 640, 1.0f)]
        [DataRow(600, 500, 1.0f)]
        [DataRow(900, 750, 1.5f)]
        [DataRow(1200, 1000, 2.0f)]
        public void ResourceAndPermissionViews_ShowSelectedTradeoffsAndReasonsWithoutClipping(int width, int height, float scale)
        {
            RunSta(() =>
            {
                var config = MinimalConfig();
                config.ServiceBusEnabled = config.CognitiveServicesEnabled = config.FoundryPromptEnabled = true;
                config.SolutionConfig.ImportTaskSettings.SentEmails = true;
                config.SolutionConfig.ImportTaskSettings.Calls = true;
                using (var page = new DeploymentPrerequisitesControl { Dock = DockStyle.Fill })
                using (var host = new Form { ShowInTaskbar = false })
                {
                    page.RefreshConfiguration(config);
                    host.Controls.Add(page);
                    var size = new Size(width, height);
                    InstallerTestWindow.ShowAtClientSize(host, size);
                    if (scale != 1.0f) page.Font = new Font(page.Font.FontFamily, page.Font.Size * scale);
                    Application.DoEvents();
                    InstallerTestWindow.AssertSize(host, size, clientSize: true);
                    var views = Find<ComboBox>(page, "prerequisiteCategory");
                    var grid = Find<DataGridView>(page, "prerequisiteRequirements");
                    Assert.AreEqual("What to grant", views.SelectedItem.ToString());
                    views.SelectedItem = views.Items.Cast<object>().Single(item => item.ToString() == "Why, by workload");
                    Assert.IsTrue(grid.Rows.Cast<DataGridViewRow>().Any(row =>
                        (row.Tag as WorkloadPermissionRow)?.Permission == "Mail.Read"));
                    Assert.IsTrue(grid.Rows.Cast<DataGridViewRow>().All(row => !string.IsNullOrWhiteSpace((string)row.Cells["Why"].Value)));
                    StringAssert.Contains(Find<Label>(page, "prerequisiteWorkloads").Text, "Azure AI Language");
                    StringAssert.Contains(Find<Label>(page, "prerequisiteWorkloads").Text, "required for Calls");
                    var directory = Environment.GetEnvironmentVariable("INSTALLER_PREVIEW_DIR");
                    CaptureView("workload-permissions");
                    views.SelectedItem = views.Items.Cast<object>().Single(item => item.ToString() == "Selected optional resources");
                    Assert.AreEqual(3, grid.Rows.Count);
                    Assert.IsTrue(grid.Rows.Cast<DataGridViewRow>().All(row => row.Tag is OptionalAzureComponent));
                    var bus = grid.Rows.Cast<DataGridViewRow>().Single(row => ((OptionalAzureComponent)row.Tag).Id == "service-bus");
                    grid.CurrentCell = bus.Cells[0];
                    StringAssert.Contains(Find<RichTextBox>(page, "prerequisiteDetails").Text, "First deselect Teams calls");
                    StringAssert.Contains(Find<Label>(page, "prerequisiteCategoryHelp").Text, "does not delete");
                    Assert.IsFalse(page.HorizontalScroll.Visible);
                    Assert.IsTrue(grid.Height >= 100);
                    Assert.IsTrue(Find<Label>(page, "prerequisiteCategoryHelp").Height >=
                        Find<Label>(page, "prerequisiteCategoryHelp").GetPreferredSize(new Size(grid.Width, 0)).Height);
                    CaptureView("selected-resources");
                    config.ServiceBusEnabled = config.CognitiveServicesEnabled = config.FoundryPromptEnabled = false;
                    page.RefreshConfiguration(config);
                    Assert.AreEqual("What to grant", views.SelectedItem.ToString(),
                        "A chosen view that no longer applies falls back to the default view.");
                    Assert.IsFalse(views.Items.Cast<object>().Any(item => item.ToString() == "Selected optional resources"));
                    StringAssert.Contains(Find<Label>(page, "prerequisiteWorkloads").Text, "Service Bus provisioning is currently off");
                    StringAssert.Contains(Find<Label>(page, "prerequisiteSummary").Text, "Blockers: 1");
                    Assert.AreEqual("resource-service-bus", ((DeploymentRequirement)grid.Rows[0].Tag).Id,
                        "Calls without Service Bus is pinned first, although Azure resources are otherwise left to All requirements.");

                    void CaptureView(string name)
                    {
                        if (string.IsNullOrEmpty(directory)) return;
                        page.AutoScrollPosition = Point.Empty;
                        Application.DoEvents();
                        using (var image = new Bitmap(host.Width, host.Height))
                        {
                            host.DrawToBitmap(image, new Rectangle(Point.Empty, host.Size));
                            image.Save(Path.Combine(directory, $"prerequisites-{name}-{width}-{scale}.png"));
                        }
                    }
                }
            });
        }

        [DataTestMethod]
        [DataRow(700, 640, 1.0f)]
        [DataRow(900, 750, 1.5f)]
        [DataRow(1200, 1000, 2.0f)]
        public void OptionalExtrasCategory_ExplainsItsPurposeAndDisappearsWhenNotApplicable(int width, int height, float scale)
        {
            RunSta(() =>
            {
                var config = MinimalConfig();
                config.SolutionConfig.ImportTaskSettings.Copilot = true;
                using (var page = new DeploymentPrerequisitesControl { Dock = DockStyle.Fill })
                using (var host = new Form())
                {
                    page.RefreshConfiguration(config);
                    host.Controls.Add(page);
                    var size = new Size(width, height);
                    InstallerTestWindow.ShowAtClientSize(host, size);
                    if (scale != 1.0f) page.Font = new Font(page.Font.FontFamily, page.Font.Size * scale);
                    Application.DoEvents();
                    InstallerTestWindow.AssertSize(host, size, clientSize: true);
                    var categories = Find<ComboBox>(page, "prerequisiteCategory");
                    var grid = Find<DataGridView>(page, "prerequisiteRequirements");
                    var optional = categories.Items.Cast<object>().Single(item => item.ToString() == "Optional extras");
                    categories.SelectedItem = optional;
                    Assert.AreEqual(3, grid.Rows.Count);
                    var help = Find<Label>(page, "prerequisiteCategoryHelp");
                    StringAssert.Contains(help.Text, "readable file/site and meeting context");
                    StringAssert.Contains(help.Text, "not required for raw audit ingestion");
                    Assert.IsTrue(help.Height >= help.GetPreferredSize(new Size(help.Width, 0)).Height);
                    Assert.IsTrue(grid.Rows.Cast<DataGridViewRow>().All(row =>
                        ((DeploymentRequirement)row.Tag).Category == PrerequisiteCategory.OptionalEnrichment));
                    var directory = Environment.GetEnvironmentVariable("INSTALLER_PREVIEW_DIR");
                    if (!string.IsNullOrEmpty(directory))
                    {
                        using (var image = new Bitmap(host.Width, host.Height))
                        {
                            host.DrawToBitmap(image, new Rectangle(Point.Empty, host.Size));
                            image.Save(Path.Combine(directory, $"prerequisites-optional-extras-{scale}.png"));
                        }
                    }
                    config.SolutionConfig.ImportTaskSettings.Copilot = false;
                    page.RefreshConfiguration(config);
                    Assert.IsFalse(categories.Items.Cast<object>().Any(item => item.ToString() == "Optional extras"));
                    Assert.AreEqual("What to grant", categories.SelectedItem.ToString());
                    Assert.IsFalse(page.Report.ToMarkdown().Contains("## Optional extras"));
                    foreach (var item in categories.Items.Cast<object>().ToArray())
                    {
                        categories.SelectedItem = item;
                        Assert.IsTrue(grid.Rows.Count > 0, "Empty categories must not be offered.");
                        Assert.IsTrue(grid.Rows.Cast<DataGridViewRow>().All(row =>
                            row.Tag is DeploymentRequirement && !string.IsNullOrEmpty(((DeploymentRequirement)row.Tag).Responsibility)));
                    }
                }
            });
        }

        [TestMethod]
        public void OwnerFilter_NarrowsTheListToOneOwnerAndBlockersStayOnTop()
        {
            RunSta(() =>
            {
                var config = MinimalConfig();
                config.SolutionConfig.ImportTaskSettings.GraphUsersMetadata = true;
                config.SolutionConfig.ImportTaskSettings.Calls = true;
                using (var page = new DeploymentPrerequisitesControl { Dock = DockStyle.Fill })
                using (var host = new Form())
                {
                    page.RefreshConfiguration(config);
                    host.Controls.Add(page);
                    InstallerTestWindow.ShowAtClientSize(host, new Size(900, 750));
                    var views = Find<ComboBox>(page, "prerequisiteCategory");
                    var grid = Find<DataGridView>(page, "prerequisiteRequirements");
                    var help = Find<Label>(page, "prerequisiteCategoryHelp");
                    Assert.IsFalse(Find<Label>(page, "prerequisiteWorkloads").UseMnemonic,
                        "Workload names such as User & licence inventory must keep their ampersand.");
                    StringAssert.Contains(Find<Label>(page, "prerequisiteSummary").Text, "Blockers: 1");
                    Assert.AreEqual(PrerequisiteStatus.Blocker, ((DeploymentRequirement)grid.Rows[0].Tag).Status);
                    Assert.IsTrue(grid.Rows[0].InheritedStyle.Font.Bold, "A blocker must stand out.");
                    Assert.IsFalse(grid.Rows[1].InheritedStyle.Font.Bold);
                    var owners = Find<ComboBox>(page, "prerequisiteOwner");
                    Assert.AreEqual(0, owners.SelectedIndex);
                    StringAssert.StartsWith(owners.Text, "Everyone (");

                    owners.SelectedItem = owners.Items.Cast<object>().Single(item =>
                        item.ToString().StartsWith(DeploymentPrerequisiteReport.OwnerTitle(PrerequisiteOwner.EntraAdmin) + " ("));
                    Assert.AreEqual("All requirements", views.SelectedItem.ToString(),
                        "What to grant is already grouped by owner, so one owner's items are shown from All requirements.");
                    Assert.AreEqual(page.Report.ByOwner().Single(g => g.Key == PrerequisiteOwner.EntraAdmin).Value.Count, grid.Rows.Count);
                    Assert.IsTrue(grid.Rows.Cast<DataGridViewRow>().All(row =>
                        ((DeploymentRequirement)row.Tag).Owners.Contains(PrerequisiteOwner.EntraAdmin)));
                    StringAssert.Contains(help.Text, "Choose Everyone");

                    views.SelectedItem = views.Items.Cast<object>().Single(item => item.ToString() == "What to grant");
                    Assert.AreEqual(0, owners.SelectedIndex, "A view that is not filtered by owner resets the filter to Everyone.");
                    Assert.IsFalse(help.Text.Contains("Choose Everyone"));
                }
            });
        }

        [TestMethod]
        public void WizardPrerequisites_AppearUnderDeploymentAndRefreshFromUnsavedWorkloads()
        {
            RunSta(() =>
            {
                using (var wizard = new InstallSPOSitesControl { Dock = DockStyle.Fill })
                using (var host = new Form())
                {
                    host.Controls.Add(wizard);
                    InstallerTestWindow.ShowAtClientSize(host, new Size(1100, 760));
                    var config = MinimalConfig();
                    config.SolutionConfig.ImportTaskSettings.SentEmails = true;
                    wizard.ConfigureUI(config);
                    var navigation = Find<TreeView>(wizard, "navigator");
                    var node = navigation.Nodes.Find("tabPrerequisites", true).Single();
                    Assert.AreEqual("Deployment", node.Parent.Text);
                    navigation.SelectedNode = node;
                    var page = Find<DeploymentPrerequisitesControl>(wizard, "deploymentPrerequisites");
                    Assert.IsTrue(page.Visible);
                    Assert.IsTrue(page.Report.Requirements.Any(r => r.Name == "Mail.ReadBasic.All"));
                    navigation.SelectedNode = navigation.Nodes.Find("tabTargets", true).Single();
                    Find<App.ControlPanel.Controls.TargetSolutionConfigControl>(wizard, "importJobSettingsSelection").Config =
                        new TargetSolutionConfig { ImportTaskSettings = new ImportTaskSettings { WebTraffic = true } };
                    navigation.SelectedNode = navigation.Nodes.Find("tabPrerequisites", true).Single();
                    Assert.IsFalse(page.Report.Requirements.Any(r => r.Name.StartsWith("Mail.")));
                    Assert.IsTrue(page.Report.Workloads.Contains("SharePoint page traffic"));
                    Assert.IsNull(typeof(InstallSPOSitesControl).GetField("_installerEngine",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(wizard),
                        "Planning must not create an installer engine or start deployment.");
                }
            });
        }
    }
}
