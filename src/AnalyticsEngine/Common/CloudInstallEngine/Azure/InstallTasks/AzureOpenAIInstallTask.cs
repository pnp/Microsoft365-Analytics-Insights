using Azure;
using Azure.Core;
using Azure.ResourceManager.CognitiveServices;
using Azure.ResourceManager.CognitiveServices.Models;
using Azure.ResourceManager.Resources;
using CloudInstallEngine.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CloudInstallEngine.Azure.InstallTasks
{
    public sealed class FoundryPromptInfo
    {
        public string Endpoint { get; set; }
        public string Deployment { get; set; }
    }

    public static class FoundryPromptAppSettings
    {
        public static Dictionary<string, string> Build(bool enabled, FoundryPromptInfo service, bool categorisationEnabled = true)
        {
            if (enabled &&
                (service == null || !IsValidEndpoint(service.Endpoint) ||
                 !Regex.IsMatch(service.Deployment ?? string.Empty, @"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}\z")))
            {
                throw new InstallException("Azure AI Foundry is enabled, but provisioning did not return a valid Azure OpenAI endpoint and deployment. Re-run the installer after resolving the provisioning failure.");
            }

            var useCategorisation = enabled && categorisationEnabled;
            return new Dictionary<string, string>
            {
                ["FoundryPromptCategorisationEndpoint"] = useCategorisation ? service.Endpoint : string.Empty,
                ["FoundryPromptCategorisationDeployment"] = useCategorisation ? service.Deployment : string.Empty,
                ["FoundryPromptCategorisationKey"] = string.Empty,
                // Clear the former namespace on upgrade so it cannot reactivate a disabled service.
                ["FoundryPromptEndpoint"] = string.Empty,
                ["FoundryPromptDeployment"] = string.Empty,
                ["FoundryPromptKey"] = string.Empty
            };
        }

        private static bool IsValidEndpoint(string endpoint)
        {
            return !string.IsNullOrWhiteSpace(endpoint) && endpoint == endpoint.Trim() &&
                Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
                string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) &&
                string.IsNullOrEmpty(uri.Fragment) && uri.AbsolutePath == "/" &&
                Regex.IsMatch(uri.Host, @"\A[a-z0-9][a-z0-9-]{0,61}[a-z0-9]\.(openai|cognitiveservices)\.azure\.com\z",
                    RegexOptions.IgnoreCase);
        }
    }

    /// <summary>Creates or updates the Azure OpenAI account and its configured model deployment.</summary>
    public sealed class AzureOpenAIInstallTask : InstallTaskInAzResourceGroup<FoundryPromptInfo>
    {
        public const string CONFIG_KEY_DEPLOYMENT_NAME = "deploymentName";
        public const string CONFIG_KEY_MODEL_NAME = "modelName";
        public const string CONFIG_KEY_MODEL_VERSION = "modelVersion";
        public const string CONFIG_KEY_CAPACITY = "capacity";
        public const string CONFIG_KEY_DEPLOYMENT_TYPE = "deploymentType";

        private readonly bool _allowPublicAccess;
        private readonly SubscriptionResource _subscription;

        public AzureOpenAIInstallTask(TaskConfig config, ILogger logger, AzureLocation azureLocation,
            Dictionary<string, string> tags, SubscriptionResource subscription, bool allowPublicAccess = true)
            : base(config, logger, azureLocation, tags)
        {
            _allowPublicAccess = allowPublicAccess;
            _subscription = subscription ?? throw new ArgumentNullException(nameof(subscription));
        }

        public override string TaskName => "get/create Azure AI Foundry OpenAI service and deployment";

        public override async Task<FoundryPromptInfo> ExecuteTaskReturnResult(object contextArg)
        {
            var name = _config.GetNameConfigValue();
            var desiredAccess = _allowPublicAccess ? ServiceAccountPublicNetworkAccess.Enabled : ServiceAccountPublicNetworkAccess.Disabled;
            var account = Container.GetCognitiveServicesAccounts()
                .GetAll(cancellationToken: CancellationToken)
                .SingleOrDefault(item => string.Equals(item.Data.Name, name, StringComparison.OrdinalIgnoreCase));

            if (account != null && !string.Equals(account.Data.Kind, "OpenAI", StringComparison.OrdinalIgnoreCase))
                throw new InstallException($"Azure resource '{name}' exists but is not an OpenAI account. Choose a different Azure AI Foundry resource name.");

            var deploymentName = _config.GetConfigValue(CONFIG_KEY_DEPLOYMENT_NAME);
            var modelName = _config.GetConfigValue(CONFIG_KEY_MODEL_NAME);
            var modelVersion = _config.GetConfigValue(CONFIG_KEY_MODEL_VERSION);
            var deploymentType = _config.GetConfigValue(CONFIG_KEY_DEPLOYMENT_TYPE);
            var capacity = int.Parse(_config.GetConfigValue(CONFIG_KEY_CAPACITY));
            // Validate before changing the account; an existing resource's actual location wins.
            using (var timeout = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(CancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(90));
                var choices = await OpenAIModelCatalog.LoadAsync(_subscription, account?.Data.Location ?? AzureLocation, timeout.Token);
                OpenAIModelCatalog.ValidateSelection(choices, modelName, modelVersion, deploymentType, capacity);
            }

            if (account == null)
            {
                var data = BuildAccountData(AzureLocation, name, _allowPublicAccess);
                EnsureTagsOnNew(data.Tags);
                account = (await Container.GetCognitiveServicesAccounts()
                    .CreateOrUpdateAsync(WaitUntil.Completed, name, data, cancellationToken: CancellationToken)).Value;
                _logger.LogInformation($"Created Azure AI Foundry OpenAI resource '{name}'.");
            }
            else
            {
                var currentProperties = account.Data.Properties;
                var needsUpdate = currentProperties == null ||
                    string.IsNullOrWhiteSpace(currentProperties.CustomSubDomainName) ||
                    currentProperties.PublicNetworkAccess == null ||
                    currentProperties.PublicNetworkAccess.Value != desiredAccess;

                if (needsUpdate)
                {
                    var update = BuildAccountUpdateData(account.Data, name, desiredAccess);
                    account = (await Container.GetCognitiveServicesAccounts()
                        .CreateOrUpdateAsync(WaitUntil.Completed, name, update, cancellationToken: CancellationToken)).Value;
                }

                await EnsureTagsOnExisting(account.Data.Tags, account.GetTagResource());
                _logger.LogInformation($"Found existing Azure AI Foundry OpenAI resource '{name}'.");
            }

            await account.GetCognitiveServicesAccountDeployments().CreateOrUpdateAsync(
                WaitUntil.Completed,
                deploymentName,
                BuildDeploymentData(modelName, modelVersion, capacity, deploymentType), cancellationToken: CancellationToken);

            var endpoint = account.Data.Properties?.Endpoint;
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                var subdomain = account.Data.Properties?.CustomSubDomainName;
                endpoint = $"https://{(string.IsNullOrWhiteSpace(subdomain) ? name : subdomain)}.openai.azure.com/";
            }

            _logger.LogInformation($"Ensured Azure OpenAI model deployment '{deploymentName}' on resource '{name}'.");
            return new FoundryPromptInfo { Endpoint = endpoint, Deployment = deploymentName };
        }

        internal static CognitiveServicesAccountDeploymentData BuildDeploymentData(string modelName, string modelVersion, int capacity, string deploymentType = "Standard")
        {
            if (!OpenAIModelCatalog.DeploymentTypes.Contains(deploymentType))
                throw new InstallException("Unsupported Azure OpenAI deployment type.");
            return new CognitiveServicesAccountDeploymentData
            {
                Sku = new CognitiveServicesSku(deploymentType) { Capacity = capacity },
                Properties = new CognitiveServicesAccountDeploymentProperties
                {
                    Model = new CognitiveServicesAccountDeploymentModel
                    {
                        Format = "OpenAI",
                        Name = modelName,
                        Version = string.IsNullOrWhiteSpace(modelVersion) ? null : modelVersion
                    }
                }
            };
        }

        /// <summary>
        /// Builds the PUT payload that updates an existing account. A PUT replaces the resource, so
        /// everything the installer doesn't manage (tags, managed identity) is copied from <paramref name="existing"/>;
        /// leaving <c>Identity</c> out would remove a managed identity an admin had assigned.
        /// </summary>
        internal static CognitiveServicesAccountData BuildAccountUpdateData(CognitiveServicesAccountData existing, string name,
            ServiceAccountPublicNetworkAccess desiredAccess)
        {
            if (existing == null) throw new ArgumentNullException(nameof(existing));

            var updateProperties = existing.Properties ?? new CognitiveServicesAccountProperties();
            if (string.IsNullOrWhiteSpace(updateProperties.CustomSubDomainName))
            {
                updateProperties.CustomSubDomainName = name;
            }
            updateProperties.PublicNetworkAccess = desiredAccess;
            var update = new CognitiveServicesAccountData(existing.Location)
            {
                Sku = existing.Sku,
                Kind = existing.Kind,
                Identity = existing.Identity,
                Properties = updateProperties
            };
            if (existing.Tags != null)
            {
                foreach (var tag in existing.Tags)
                {
                    update.Tags[tag.Key] = tag.Value;
                }
            }
            return update;
        }

        internal static CognitiveServicesAccountData BuildAccountData(AzureLocation location, string name, bool allowPublicAccess)
        {
            return new CognitiveServicesAccountData(location)
            {
                Sku = new CognitiveServicesSku("S0"),
                Kind = "OpenAI",
                Properties = new CognitiveServicesAccountProperties
                {
                    CustomSubDomainName = name,
                    PublicNetworkAccess = allowPublicAccess
                        ? ServiceAccountPublicNetworkAccess.Enabled
                        : ServiceAccountPublicNetworkAccess.Disabled
                }
            };
        }
    }
}
