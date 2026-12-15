using App.ControlPanel.Engine;
using App.ControlPanel.Frames;
using App.ControlPanel.Frames.InstallWizard;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Forms;

namespace Tests.UnitTests.InstallTests
{
    [TestClass]
    public class AzureAIConfigControlTests
    {
        [TestMethod]
        public void NetworkingCleanupIsExplicitInExistingDeploymentConfirmation()
        {
            RunOnSta(() =>
            {
                var config = SolutionInstallConfig.NewConfig();
                config.NetworkConfig.Enabled = false;
                using (var review = new App.ControlPanel.DeploymentReviewForm(config, new string[0]))
                {
                    var facts = Find<ListView>(review, "reviewFacts");
                    StringAssert.Contains(facts.Items.Cast<ListViewItem>().Single(i => i.Text == "Private-network cleanup").SubItems[1].Text,
                        "Delete only confirmed installer-owned");
                    StringAssert.Contains(facts.Items.Cast<ListViewItem>().Single(i => i.Text == "Legacy networking").SubItems[1].Text,
                        "blocks automatic cleanup");
                    Assert.IsFalse(Find<Button>(review, "confirmDeployment").Enabled);
                }
                config.NetworkConfig.Enabled = true;
                config.NetworkConfig.AllowPublicAccess = true;
                using (var review = new App.ControlPanel.DeploymentReviewForm(config, new string[0]))
                    StringAssert.Contains(Find<ListView>(review, "reviewFacts").Items.Cast<ListViewItem>()
                        .Single(i => i.Text == "Private-network cleanup").SubItems[1].Text, "retain VNet connectivity");
            });
        }

        [TestMethod]
        public void NetworkingProvenanceSurvivesWizardRecompositionAndNewConfigDoesNotAdoptIt()
        {
            RunOnSta(() =>
            {
                var directory = System.IO.Path.Combine(Environment.CurrentDirectory, "network-wizard-test-" + Guid.NewGuid().ToString("N"));
                System.IO.Directory.CreateDirectory(directory);
                try
                {
                    var config = SolutionInstallConfig.NewConfig();
                    config.PrivateNetworking.AppliedTopology = "PublicTransitionPending";
                    using (var wizard = new InstallSPOSitesControl())
                    {
                        wizard.ConfigureUI(config);
                        var first = wizard.GetConfigurationState();
                        first.Save(System.IO.Path.Combine(directory, "contoso.json"), "synthetic-password");
                        var next = wizard.GetConfigurationState();
                        Assert.AreSame(config.PrivateNetworking, next.PrivateNetworking);
                        Assert.AreEqual(first.SavedConfigFileName, next.SavedConfigFileName,
                            "The actual install rebuilds GUI config after Save; it must retain the checkpoint destination.");
                        next.PrivateNetworking.AppliedTopology = "Public";
                        Assert.AreEqual("Public", wizard.GetConfigurationState().PrivateNetworking.AppliedTopology);
                        var fresh = SolutionInstallConfig.NewConfig();
                        wizard.ConfigureUI(fresh);
                        var reset = wizard.GetConfigurationState();
                        Assert.AreSame(fresh.PrivateNetworking, reset.PrivateNetworking);
                        Assert.AreNotEqual(config.PrivateNetworking.DeploymentToken, reset.PrivateNetworking.DeploymentToken);
                        Assert.IsNull(reset.SavedConfigFileName);
                    }
                }
                finally { System.IO.Directory.Delete(directory, true); }
            });
        }

        [TestMethod]
        public void AzureAI_BothServicesRoundTripThroughInstallerUI()
        {
            RunOnSta(() =>
            {
                var config = SolutionInstallConfig.NewConfig();
                config.CognitiveServicesEnabled = true;
                config.CognitiveServiceName = "contoso-language";
                config.FoundryPromptEnabled = true;
                config.FoundryPromptResourceName = "contoso-prompt-ai";
                config.FoundryPromptDeploymentName = "prompt-categories";
                config.FoundryPromptModelName = "gpt-4o-mini";
                config.FoundryPromptModelVersion = "2024-07-18";
                config.FoundryPromptCapacity = 2;
                config.FoundryPromptDeploymentType = "GlobalStandard";
                using (var wizard = new InstallSPOSitesControl())
                {
                    wizard.ConfigureUI(config);
                    var result = wizard.GetConfigurationState();
                    AssertAIEqual(config, result);
                    var ai = Find<AzureAIConfigControl>(wizard, "azureAIConfigControl1");
                    Assert.IsTrue(Find<TextBox>(ai, "txtCognitiveName").Enabled);
                    Assert.IsTrue(Find<TextBox>(ai, "txtFoundryResourceName").Enabled);
                    ai.CognitiveServiceName = "contoso-language-new";
                    ai.FoundryPromptDeploymentName = "prompt-categories-new";
                    result = wizard.GetConfigurationState();
                    Assert.AreEqual("contoso-language-new", result.CognitiveServiceName);
                    Assert.AreEqual("prompt-categories-new", result.FoundryPromptDeploymentName);
                }
            });
        }

        [TestMethod]
        public void AzureAI_LegacyAndDisabledSettingsPreserveDefaultsAndValues()
        {
            RunOnSta(() =>
            {
                var config = SolutionInstallConfig.LoadFromJson("{}", "synthetic-password").Config;
                using (var wizard = new InstallSPOSitesControl())
                {
                    wizard.ConfigureUI(config);
                    AssertAIEqual(config, wizard.GetConfigurationState());
                    Assert.IsFalse(wizard.GetConfigurationState().FoundryPromptEnabled);
                    config.CognitiveServicesEnabled = false;
                    config.CognitiveServiceName = "contoso-language";
                    config.FoundryPromptEnabled = false;
                    config.FoundryPromptResourceName = "contoso-prompt-ai";
                    wizard.ConfigureUI(config);
                    AssertAIEqual(config, wizard.GetConfigurationState());
                    var ai = Find<AzureAIConfigControl>(wizard, "azureAIConfigControl1");
                    Assert.IsFalse(Find<TextBox>(ai, "txtCognitiveName").Enabled);
                    foreach (var name in new[] { "txtFoundryResourceName", "txtFoundryDeploymentName",
                        "txtFoundryModelName", "txtFoundryModelVersion", "txtFoundryCapacity" })
                        Assert.IsFalse(Find<TextBox>(ai, name).Enabled, name);
                }
            });
        }

        [TestMethod]
        public void AzureAI_SectionFollowsPaaS_AndSharePointVisibilityDoesNotMoveIt()
        {
            RunOnSta(() =>
            {
                using (var wizard = new InstallSPOSitesControl())
                using (var host = new Form())
                {
                    host.Controls.Add(wizard);
                    host.StartPosition = FormStartPosition.Manual;
                    host.Location = new System.Drawing.Point(-2000, -2000);
                    host.ShowInTaskbar = false;
                    host.Show();
                    Application.DoEvents();
                    var config = SolutionInstallConfig.NewConfig();
                    config.SolutionConfig.ImportTaskSettings.WebTraffic = false;
                    config.SolutionConfig.ImportTaskSettings.ActivityLog = false;
                    wizard.ConfigureUI(config);
                    var navigator = Find<TreeView>(wizard, "navigator");
                    AssertSectionOrder(navigator);
                    Assert.AreEqual(0, navigator.Nodes.Find("tabSharePoint", true).Length);
                    config.SolutionConfig.ImportTaskSettings.WebTraffic = true;
                    wizard.ConfigureUI(config);
                    AssertSectionOrder(navigator);
                    var pages = navigator.Nodes.Cast<TreeNode>().SelectMany(group => group.Nodes.Cast<TreeNode>())
                        .Select(node => node.Name).ToList();
                    Assert.AreEqual(pages.IndexOf("tabSources") - 1, pages.IndexOf("tabSharePoint"));
                    config.SolutionConfig.ImportTaskSettings.WebTraffic = false;
                    wizard.ConfigureUI(config);
                    AssertSectionOrder(navigator);
                    Assert.AreEqual(0, navigator.Nodes.Find("tabSharePoint", true).Length);
                    var paas = Find<AzurePaaSConfigControl>(wizard, "azurePaaSConfigControl1");
                    Assert.IsFalse(paas.Controls.Cast<Control>().Any(control =>
                        control.Name.Contains("Foundry") || control.Name.Contains("Cognitive") ||
                        control.Text.Contains("Foundry") || control.Text.Contains("Cognitive")));
                }
            });
        }

        [TestMethod]
        public void AzureAI_BothServicesHaveDistinctEmbeddedIcons()
        {
            RunOnSta(() =>
            {
                using (var ai = new AzureAIConfigControl())
                {
                    var cognitive = Find<PictureBox>(ai, "picCognitive");
                    var foundry = Find<PictureBox>(ai, "picFoundry");
                    Assert.IsNotNull(cognitive.Image);
                    Assert.IsNotNull(foundry.Image);
                    Assert.AreNotSame(cognitive.Image, foundry.Image);
                    foreach (var icon in new[] { cognitive, foundry })
                    {
                        Assert.AreEqual(PictureBoxSizeMode.Zoom, icon.SizeMode);
                        Assert.IsFalse(icon.TabStop);
                        // .NET 10's Segoe UI default font scales the legacy 6x13 design baseline.
                        Assert.IsTrue(icon.Width >= 56 && icon.Height >= 56, "Icons must not shrink below the logical design size.");
                        Assert.AreEqual(cognitive.Size, foundry.Size, "Both service icons must scale consistently.");
                    }
                }
            });
        }

        [TestMethod]
        public void AzureAI_DescriptionNamesGraphHistoryAndSeparatePortalOptIn()
        {
            RunOnSta(() =>
            {
                using (var ai = new AzureAIConfigControl())
                {
                    var text = Find<Label>(ai, "lblFoundryDescription").Text;
                    StringAssert.Contains(text, "connects the runtime automatically");
                    StringAssert.Contains(text, "'Copilot AI interaction history' on Workloads");
                    StringAssert.Contains(text, "Administration > Prompt categories");
                    StringAssert.Contains(text, "shared Azure OpenAI");
                    Assert.AreEqual("Enable shared Azure OpenAI resource", Find<CheckBox>(ai, "chkFoundryEnable").Text);
                    Assert.AreEqual("copilot-conversations", Find<TextBox>(ai, "txtFoundryDeploymentName").Text);
                    Assert.IsFalse(ai.FoundryPromptEnabled);
                }
            });
        }

        [TestMethod]
        public void AzureAI_SharedModelAndIndependentFunctionSelectionsStayInSyncAcrossPagesAndSavedConfig()
        {
            RunOnSta(() =>
            {
                using (var wizard = new InstallSPOSitesControl())
                {
                    wizard.ConfigureUI(SolutionInstallConfig.NewConfig());
                    var ai = Find<AzureAIConfigControl>(wizard, "azureAIConfigControl1");
                    ai.FoundryPromptEnabled = true;
                    ai.FoundryPromptResourceName = "contoso-shared-ai";
                    ai.FoundryPromptDeploymentName = "shared-model";
                    var summary = Find<CheckBox>(wizard, "chkConversationSummaries");
                    Find<CheckBox>(ai, "chkFoundrySummaries").Checked = true;
                    Assert.IsTrue(summary.Checked);
                    Assert.IsFalse(ai.FoundryPromptCategorisationEnabled);
                    var shared = wizard.GetConfigurationState();
                    Assert.IsTrue(shared.ConversationContent.UsesSharedModel);
                    Assert.IsFalse(shared.ConversationContent.FullCaptureEnabled);
                    Assert.IsFalse(shared.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory);
                    Assert.IsFalse(shared.ValidatInputAndGetErrors().Any(error => error.Contains("ConversationContent.")));
                    ai.FoundryPromptDeploymentName = "updated-model";
                    StringAssert.Contains(Find<Label>(wizard, "lblConversationSummaryModel").Text, "updated-model");
                    var saved = wizard.GetConfigurationState();
                    wizard.ConfigureUI(SolutionInstallConfig.LoadFromJson(saved.ToJson("synthetic-password"), "synthetic-password").Config);
                    AssertAIEqual(saved, wizard.GetConfigurationState());
                    Assert.IsTrue(ai.ConversationSummariesEnabled);
                    summary.Checked = false;
                    Assert.IsFalse(ai.ConversationSummariesEnabled);
                    ai.FoundryPromptCategorisationEnabled = true;
                    Assert.IsFalse(wizard.GetConfigurationState().ConversationContent.SummariesEnabled);
                    Assert.IsTrue(wizard.GetConfigurationState().FoundryPromptEnabled);
                    wizard.ConfigureUI(SolutionInstallConfig.NewConfig());
                    Assert.IsFalse(ai.FoundryPromptEnabled || ai.FoundryPromptCategorisationEnabled || ai.ConversationSummariesEnabled);
                }
            });
        }

        [TestMethod]
        public void AzureAI_ExistingSeparateSummaryModelIsPreservedUntilSharedModelIsChosen()
        {
            RunOnSta(() =>
            {
                var config = SolutionInstallConfig.NewConfig();
                config.ConversationContent.SummariesEnabled = true;
                config.ConversationContent.SummaryEndpoint = "https://contoso-separate.openai.azure.com/";
                config.ConversationContent.SummaryDeployment = "separate-model";
                using (var wizard = new InstallSPOSitesControl())
                {
                    wizard.ConfigureUI(config);
                    var choice = Find<CheckBox>(wizard, "chkConversationSharedModel");
                    Assert.IsFalse(choice.Checked);
                    Assert.IsTrue(Find<TextBox>(wizard, "txtConversationSummaryEndpoint").Enabled);
                    choice.Checked = true;
                    Assert.IsFalse(Find<TextBox>(wizard, "txtConversationSummaryEndpoint").Enabled);
                    var shared = wizard.GetConfigurationState().ConversationContent;
                    Assert.AreEqual("", shared.SummaryEndpoint);
                    Assert.AreEqual("", shared.SummaryDeployment);
                    choice.Checked = false;
                    Assert.AreEqual(config.ConversationContent.SummaryEndpoint, wizard.GetConfigurationState().ConversationContent.SummaryEndpoint);
                    Assert.AreEqual(config.ConversationContent.SummaryDeployment, wizard.GetConfigurationState().ConversationContent.SummaryDeployment);
                    Find<AzureAIConfigControl>(wizard, "azureAIConfigControl1").ConversationSummariesEnabled = false;
                    Assert.AreEqual(config.ConversationContent.SummaryEndpoint, wizard.GetConfigurationState().ConversationContent.SummaryEndpoint);
                }
            });
        }

        private static void AssertSectionOrder(TreeView navigator)
        {
            var pages = navigator.Nodes.Cast<TreeNode>().SelectMany(group => group.Nodes.Cast<TreeNode>())
                .Select(node => node.Name).ToList();
            Assert.AreEqual(pages.IndexOf("tabAzureResources") + 1, pages.IndexOf("tabAzureAI"));
            Assert.AreEqual("Azure AI", navigator.Nodes.Find("tabAzureAI", true).Single().Text);
            Assert.AreEqual(pages.IndexOf("tabAzureAI") + 1, pages.IndexOf("tabAzureStorage"));
        }

        private static void AssertAIEqual(SolutionInstallConfig expected, SolutionInstallConfig actual)
        {
            Assert.AreEqual(expected.CognitiveServicesEnabled, actual.CognitiveServicesEnabled);
            Assert.AreEqual(expected.CognitiveServiceName, actual.CognitiveServiceName);
            Assert.AreEqual(expected.FoundryPromptEnabled, actual.FoundryPromptEnabled);
            Assert.AreEqual(expected.FoundryPromptCategorisationEnabled, actual.FoundryPromptCategorisationEnabled);
            Assert.AreEqual(expected.FoundryPromptResourceName, actual.FoundryPromptResourceName);
            Assert.AreEqual(expected.FoundryPromptDeploymentName, actual.FoundryPromptDeploymentName);
            Assert.AreEqual(expected.FoundryPromptModelName, actual.FoundryPromptModelName);
            Assert.AreEqual(expected.FoundryPromptModelVersion, actual.FoundryPromptModelVersion);
            Assert.AreEqual(expected.FoundryPromptDeploymentType, actual.FoundryPromptDeploymentType);
            Assert.AreEqual(expected.FoundryPromptCapacity, actual.FoundryPromptCapacity);
            Assert.AreEqual(expected.ConfigSchemaVersion, actual.ConfigSchemaVersion);
        }

        private static T Find<T>(Control parent, string name) where T : Control =>
            (T)parent.Controls.Find(name, true).Single();

        private static void RunOnSta(Action action)
        {
            Exception failure = null;
            var thread = new Thread(() =>
            {
                try { Application.EnableVisualStyles(); action(); }
                catch (Exception ex) { failure = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "Installer UI test did not finish.");
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
