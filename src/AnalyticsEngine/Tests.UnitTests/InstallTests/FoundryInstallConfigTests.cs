using App.ControlPanel.Engine;
using App.ControlPanel.Engine.InstallerTasks;
using Azure.Core;
using CloudInstallEngine.Azure.InstallTasks;
using CloudInstallEngine.Models;
using Common.Entities.ConversationContent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Tests.UnitTests.InstallTests
{
    [TestClass]
    public class FoundryInstallConfigTests
    {
        [TestMethod]
        public void NewInstallConfig_LeavesFoundryDisabled()
        {
            var config = SolutionInstallConfig.NewConfig();

            Assert.IsFalse(config.FoundryPromptEnabled);
            Assert.IsFalse(config.FoundryPromptCategorisationEnabled || config.ConversationContent.SummariesEnabled);
            Assert.IsTrue(config.ValidatInputAndGetErrors().All(error => !error.Contains("Azure AI Foundry") && !error.Contains("Azure OpenAI")));
        }

        [DataTestMethod]
        [DataRow(null, "copilot-conversations")]
        [DataRow("prompt-categories", "prompt-categories")]
        public void FoundrySettings_RoundTripThroughSavedInstallerConfig(string deploymentOverride, string expectedDeployment)
        {
            var config = SolutionInstallConfig.NewConfig();
            config.FoundryPromptEnabled = true;
            config.FoundryPromptCategorisationEnabled = false;
            config.FoundryPromptResourceName = "contoso-prompt-ai";
            if (deploymentOverride != null)
                config.FoundryPromptDeploymentName = deploymentOverride;
            config.FoundryPromptModelName = "gpt-4o-mini";
            config.FoundryPromptModelVersion = "2024-07-18";
            config.FoundryPromptCapacity = 2;
            config.FoundryPromptDeploymentType = "DataZoneStandard";

            var json = config.ToJson("synthetic-password");
            var loaded = SolutionInstallConfig.LoadFromJson(json, "synthetic-password").Config;

            Assert.IsTrue(loaded.FoundryPromptEnabled);
            Assert.IsFalse(loaded.FoundryPromptCategorisationEnabled);
            Assert.AreEqual("contoso-prompt-ai", loaded.FoundryPromptResourceName);
            Assert.AreEqual(expectedDeployment, loaded.FoundryPromptDeploymentName);
            Assert.AreEqual("gpt-4o-mini", loaded.FoundryPromptModelName);
            Assert.AreEqual("2024-07-18", loaded.FoundryPromptModelVersion);
            Assert.AreEqual(2, loaded.FoundryPromptCapacity);
            Assert.AreEqual("DataZoneStandard", loaded.FoundryPromptDeploymentType);
            Assert.AreEqual(Common.Entities.Installer.BaseSolutionInstallConfig.CurrentConfigSchemaVersion, loaded.ConfigSchemaVersion);
        }

        [TestMethod]
        public void FoundrySettings_MissingFromLegacyConfigUseDisabledDefaults()
        {
            var config = SolutionInstallConfig.LoadFromJson("{}", "synthetic-password").Config;

            Assert.IsFalse(config.FoundryPromptEnabled);
            Assert.IsTrue(config.FoundryPromptCategorisationEnabled, "An older config keeps its existing categorisation behaviour when the resource is enabled.");
            Assert.AreEqual(string.Empty, config.FoundryPromptResourceName);
            Assert.AreEqual("prompt-categories", config.FoundryPromptDeploymentName);
            Assert.AreEqual("gpt-4o-mini", config.FoundryPromptModelName);
            Assert.AreEqual(string.Empty, config.FoundryPromptModelVersion);
            Assert.AreEqual(1, config.FoundryPromptCapacity);
            Assert.AreEqual("Standard", config.FoundryPromptDeploymentType);
        }

        [TestMethod]
        public void FoundryValidation_RequiresValidResourceAndDeploymentInputsOnlyWhenEnabled()
        {
            var config = SolutionInstallConfig.NewConfig();
            config.FoundryPromptEnabled = true;
            config.FoundryPromptResourceName = "Invalid_Name";
            config.FoundryPromptDeploymentName = "";
            config.FoundryPromptModelName = "";
            config.FoundryPromptCapacity = 0;

            var foundryErrors = config.ValidatInputAndGetErrors()
                .Where(error => error.Contains("Azure AI Foundry") || error.Contains("Azure OpenAI"))
                .ToList();

            Assert.AreEqual(4, foundryErrors.Count);
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public void SharedOpenAI_WiresBothFunctionsIndependentlyUsingTheProvisionedModel(bool categorisation, bool summaries)
        {
            var config = SolutionInstallConfig.NewConfig();
            config.FoundryPromptEnabled = true;
            config.FoundryPromptResourceName = "contoso-configured-ai";
            config.FoundryPromptCategorisationEnabled = categorisation;
            config.ConversationContent.SummariesEnabled = summaries;
            Assert.IsFalse(config.ValidatInputAndGetErrors().Any(error => error.Contains("ConversationContent.")),
                "A configured shared model needs no duplicate summary endpoint or deployment.");
            var service = new FoundryPromptInfo
            {
                Endpoint = "https://contoso-provisioned-ai.openai.azure.com/", Deployment = "shared-model"
            };
            var settings = new Dictionary<string, string>();
            ConfigureAzureComponentsTasks.AddOpenAIAppSettings(settings, config, service);
            Assert.AreEqual(categorisation ? service.Endpoint : "", settings["FoundryPromptCategorisationEndpoint"]);
            Assert.AreEqual(categorisation ? service.Deployment : "", settings["FoundryPromptCategorisationDeployment"]);
            Assert.AreEqual(summaries ? service.Endpoint : "", settings[ConversationContentSettings.SummaryEndpointName]);
            Assert.AreEqual(summaries ? service.Deployment : "", settings[ConversationContentSettings.SummaryDeploymentName]);
            var read = ConversationContentSettings.Read(name => settings.TryGetValue(name, out var value) ? value : null);
            Assert.AreEqual(summaries, read.SummariesEnabled && read.SummaryModelConfigured);
            Assert.IsFalse(read.FullCaptureEnabled);
            Assert.IsFalse(settings.ContainsKey(ConversationContentSettings.SummaryKeyName));
            Assert.AreEqual("", config.ConversationContent.SummaryEndpoint, "Do not snapshot the shared model into an explicit override.");
            Assert.AreEqual("", config.ConversationContent.SummaryDeployment);
        }

        [TestMethod]
        public void SharedOpenAI_LegacyConfigKeepsCategorisationAndItsExplicitSummaryModel()
        {
            var config = SolutionInstallConfig.LoadFromJson(
                "{\"FoundryPromptEnabled\":true,\"ConversationContent\":{\"SummariesEnabled\":true,"
                + "\"SummaryEndpoint\":\"https://contoso-summary.openai.azure.com/\",\"SummaryDeployment\":\"separate-model\"}}",
                "synthetic-password").Config;
            var settings = new Dictionary<string, string>();
            var shared = new FoundryPromptInfo { Endpoint = "https://contoso-shared.openai.azure.com/", Deployment = "shared-model" };
            ConfigureAzureComponentsTasks.AddOpenAIAppSettings(settings, config, shared);
            Assert.AreEqual(shared.Endpoint, settings["FoundryPromptCategorisationEndpoint"]);
            Assert.AreEqual("https://contoso-summary.openai.azure.com/", settings[ConversationContentSettings.SummaryEndpointName]);
            Assert.AreEqual("separate-model", settings[ConversationContentSettings.SummaryDeploymentName]);
            config.FoundryPromptEnabled = false;
            settings.Clear();
            ConfigureAzureComponentsTasks.AddOpenAIAppSettings(settings, config, shared);
            Assert.AreEqual("", settings["FoundryPromptCategorisationEndpoint"]);
            Assert.AreEqual("separate-model", settings[ConversationContentSettings.SummaryDeploymentName],
                "An existing separate summary model must also work without the shared resource.");
        }

        [DataTestMethod]
        [DataRow("", "separate-model", "SummaryEndpoint")]
        [DataRow("https://contoso-summary.openai.azure.com/", "", "SummaryDeployment")]
        public void SharedOpenAI_DoesNotMixAnIncompleteOverrideWithTheSharedModel(string endpoint, string deployment, string field)
        {
            var content = new Common.Entities.Installer.ConversationContentInstallConfig
            {
                SummariesEnabled = true, SummaryEndpoint = endpoint, SummaryDeployment = deployment
            };
            var errors = content.GetErrors("https://contoso-shared.openai.azure.com/", "shared-model");
            Assert.AreEqual(1, errors.Count);
            StringAssert.Contains(errors.Single(), field);
            Assert.ThrowsException<InvalidOperationException>(() =>
                content.ToAppSettings("https://contoso-shared.openai.azure.com/", "shared-model"));
        }

        [TestMethod]
        public void SharedOpenAI_SummariesRejectADisabledResourceOrMissingProvisioningResult()
        {
            var config = SolutionInstallConfig.NewConfig();
            config.ConversationContent.SummariesEnabled = true;
            Assert.IsTrue(config.ValidatInputAndGetErrors().Any(error => error.Contains("ConversationContent.SummaryEndpoint")));
            var stale = new FoundryPromptInfo { Endpoint = "https://contoso-old.openai.azure.com/", Deployment = "old-model" };
            Assert.ThrowsException<InvalidOperationException>(() =>
                ConfigureAzureComponentsTasks.AddOpenAIAppSettings(new Dictionary<string, string>(), config, stale));
            config.FoundryPromptEnabled = true;
            Assert.ThrowsException<InstallException>(() =>
                ConfigureAzureComponentsTasks.AddOpenAIAppSettings(new Dictionary<string, string>(), config, null));
        }

        [TestMethod]
        public void DeploymentData_UsesConfiguredOpenAIModelAndCapacity()
        {
            var data = AzureOpenAIInstallTask.BuildDeploymentData("gpt-4o-mini", "2024-07-18", 2);

            Assert.AreEqual("OpenAI", data.Properties.Model.Format);
            Assert.AreEqual("gpt-4o-mini", data.Properties.Model.Name);
            Assert.AreEqual("2024-07-18", data.Properties.Model.Version);
            Assert.AreEqual("Standard", data.Sku.Name);
            Assert.AreEqual(2, data.Sku.Capacity);
        }

        [DataTestMethod]
        [DataRow("Standard")]
        [DataRow("DataZoneStandard")]
        [DataRow("GlobalStandard")]
        public void DeploymentType_RoundTripsAndReachesAzureSku(string type)
        {
            var config = SolutionInstallConfig.NewConfig();
            config.FoundryPromptDeploymentType = type;
            var loaded = SolutionInstallConfig.LoadFromJson(config.ToJson("synthetic-password"), "synthetic-password").Config;
            Assert.AreEqual(type, loaded.FoundryPromptDeploymentType);
            Assert.AreEqual(type, AzureOpenAIInstallTask.BuildDeploymentData("gpt-4.1-nano", "2025-04-14", 1, type).Sku.Name);
        }

        [DataTestMethod]
        [DataRow("")]
        [DataRow(null)]
        [DataRow("GlobalBatch")]
        [DataRow("standard")]
        public void DeploymentType_InvalidValuesAreRefusedNotDefaulted(string type)
        {
            var config = SolutionInstallConfig.NewConfig();
            config.FoundryPromptEnabled = true;
            config.FoundryPromptDeploymentType = type;
            Assert.IsTrue(config.ValidatInputAndGetErrors().Any(x => x.Contains("deployment type")));
            Assert.ThrowsException<InstallException>(() => AzureOpenAIInstallTask.BuildDeploymentData("gpt-4o-mini", "", 1, type));
        }

        [TestMethod]
        public void AccountData_UsesOpenAIKindAndHonoursPublicNetworkChoice()
        {
            var data = AzureOpenAIInstallTask.BuildAccountData(AzureLocation.WestEurope, "contoso-prompt-ai", false);

            Assert.AreEqual("OpenAI", data.Kind);
            Assert.AreEqual("S0", data.Sku.Name);
            Assert.AreEqual("contoso-prompt-ai", data.Properties.CustomSubDomainName);
            Assert.AreEqual("Disabled", data.Properties.PublicNetworkAccess.ToString());
        }

        [TestMethod]
        public void AccountUpdate_KeepsExistingManagedIdentityAndTags()
        {
            var identity = new Azure.ResourceManager.Models.ManagedServiceIdentity(
                Azure.ResourceManager.Models.ManagedServiceIdentityType.SystemAssigned);
            var existing = new Azure.ResourceManager.CognitiveServices.CognitiveServicesAccountData(AzureLocation.WestEurope)
            {
                Kind = "OpenAI",
                Sku = new Azure.ResourceManager.CognitiveServices.Models.CognitiveServicesSku("S0"),
                Identity = identity,
                Properties = new Azure.ResourceManager.CognitiveServices.Models.CognitiveServicesAccountProperties()
            };
            existing.Tags["owner"] = "contoso";

            var update = AzureOpenAIInstallTask.BuildAccountUpdateData(existing, "contoso-prompt-ai",
                Azure.ResourceManager.CognitiveServices.Models.ServiceAccountPublicNetworkAccess.Disabled);

            Assert.AreSame(identity, update.Identity, "A PUT without identity would remove the account's managed identity.");
            Assert.AreEqual("contoso", update.Tags["owner"]);
            Assert.AreEqual("OpenAI", update.Kind);
            Assert.AreEqual("S0", update.Sku.Name);
            Assert.AreEqual("contoso-prompt-ai", update.Properties.CustomSubDomainName);
            Assert.AreEqual("Disabled", update.Properties.PublicNetworkAccess.ToString());
        }

        [TestMethod]
        public void FoundryRuntimeRole_IsInferenceOnlyBuiltInRole()
        {
            Assert.AreEqual("Cognitive Services OpenAI User", ResourceSecurityInstallJob.FOUNDRY_OPENAI_USER_ROLE_NAME);
        }

        [TestMethod]
        public void DisabledFoundrySettings_ClearManagedRuntimeValues()
        {
            var settings = FoundryPromptAppSettings.Build(false,
                new FoundryPromptInfo { Endpoint = "https://contoso.openai.azure.com/", Deployment = "old-model" });

            Assert.AreEqual(string.Empty, settings["FoundryPromptEndpoint"]);
            Assert.AreEqual(string.Empty, settings["FoundryPromptDeployment"]);
            Assert.AreEqual(string.Empty, settings["FoundryPromptKey"]);
            Assert.AreEqual(string.Empty, settings["FoundryPromptCategorisationEndpoint"]);
            Assert.AreEqual(string.Empty, settings["FoundryPromptCategorisationDeployment"]);
            Assert.AreEqual(string.Empty, settings["FoundryPromptCategorisationKey"]);
        }

        [TestMethod]
        public void DisabledFoundrySettings_WithNoProvisioningInfoRemainDisabled()
        {
            var settings = FoundryPromptAppSettings.Build(false, null);
            Assert.IsTrue(settings.Values.All(value => value == string.Empty));
        }

        [TestMethod]
        public void EnabledFoundrySettings_RequireValidProvisioningInfo()
        {
            Assert.ThrowsException<InstallException>(() => FoundryPromptAppSettings.Build(true, null));
            foreach (var service in new[]
            {
                new FoundryPromptInfo(),
                new FoundryPromptInfo { Endpoint = "http://contoso.openai.azure.com/", Deployment = "prompt-categories" },
                new FoundryPromptInfo { Endpoint = "https://contoso.example/", Deployment = "prompt-categories" },
                new FoundryPromptInfo { Endpoint = "https://" + new string('a', 64) + ".openai.azure.com/", Deployment = "prompt-categories" },
                new FoundryPromptInfo { Endpoint = "https://contoso.openai.azure.com/", Deployment = "" },
                new FoundryPromptInfo { Endpoint = "https://contoso.openai.azure.com/", Deployment = "prompt-categories\n" }
            })
                Assert.ThrowsException<InstallException>(() => FoundryPromptAppSettings.Build(true, service));
        }

        [TestMethod]
        public void FoundryValidation_RejectsWhitespaceAndTrailingNewlines()
        {
            var config = SolutionInstallConfig.NewConfig();
            config.FoundryPromptEnabled = true;
            config.FoundryPromptResourceName = " contoso-prompt-ai ";
            config.FoundryPromptDeploymentName = "prompt-categories\n";
            config.FoundryPromptModelName = "gpt-4o-mini\n";
            config.FoundryPromptModelVersion = "2024-07-18\n";
            Assert.AreEqual(4, config.ValidatInputAndGetErrors()
                .Count(error => error.Contains("Azure AI Foundry") || error.Contains("Azure OpenAI")));
        }

        [TestMethod]
        public void FoundryResourceName_IsLimitedToADnsLabel()
        {
            var config = SolutionInstallConfig.NewConfig();
            config.FoundryPromptEnabled = true;
            config.FoundryPromptResourceName = new string('a', 63);
            Assert.IsFalse(config.ValidatInputAndGetErrors().Any(error => error.Contains("resource name")));
            config.FoundryPromptResourceName += "a";
            Assert.IsTrue(config.ValidatInputAndGetErrors().Any(error => error.Contains("Azure AI Foundry resource name")));
        }

        [TestMethod]
        public void EnabledFoundrySettingsConfigureEndpointAndDeploymentWithoutAKey()
        {
            var settings = FoundryPromptAppSettings.Build(true,
                new FoundryPromptInfo { Endpoint = "https://contoso.openai.azure.com/", Deployment = "prompt-categories" });

            CollectionAssert.AreEquivalent(new[]
            {
                "FoundryPromptCategorisationEndpoint", "FoundryPromptCategorisationDeployment", "FoundryPromptCategorisationKey",
                "FoundryPromptEndpoint", "FoundryPromptDeployment", "FoundryPromptKey"
            }, settings.Keys.ToArray());
            Assert.AreEqual("https://contoso.openai.azure.com/", settings["FoundryPromptCategorisationEndpoint"]);
            Assert.AreEqual("prompt-categories", settings["FoundryPromptCategorisationDeployment"]);
            Assert.AreEqual(string.Empty, settings["FoundryPromptCategorisationKey"]);
            Assert.AreEqual(string.Empty, settings["FoundryPromptEndpoint"]);
            Assert.AreEqual(string.Empty, settings["FoundryPromptDeployment"]);
            Assert.AreEqual(string.Empty, settings["FoundryPromptKey"]);
        }
    }
}
