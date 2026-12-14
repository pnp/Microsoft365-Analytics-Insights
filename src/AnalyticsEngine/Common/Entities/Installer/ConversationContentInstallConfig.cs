using Common.Entities.ConversationContent;
using Common.Entities.PromptCategories;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Common.Entities.Installer
{
    /// <summary>
    /// Copilot conversation content, as saved in the installer's config file: whether full prompts and responses, and
    /// model-written response summaries, are kept in the reporting database, and for how long.
    /// </summary>
    /// <remarks>
    /// <para>Edited on the installer's Conversation content page and persisted in its configuration file.</para>
    /// <para>Every app setting it maps to is installer-managed, so the config file is the source of truth: a switch
    /// turned on directly on the App Service is turned off again by the next installer run whose config has it off.
    /// The summary model's key is the exception. The installer never writes it, so a key an administrator sets on
    /// the App Service survives; without one the importer authenticates as its own Entra identity.</para>
    /// </remarks>
    public class ConversationContentInstallConfig
    {
        public bool FullCaptureEnabled { get; set; }

        public int RetentionDays { get; set; } = ConversationContentSettings.DefaultRetentionDays;

        public int AuditRetentionDays { get; set; } = ConversationContentSettings.DefaultAuditRetentionDays;

        public bool SummariesEnabled { get; set; }

        /// <summary>Optional separate summary model. Leave both endpoint and deployment blank to use the
        /// installer's shared Azure OpenAI model.</summary>
        public string SummaryEndpoint { get; set; } = string.Empty;

        public string SummaryDeployment { get; set; } = string.Empty;

        public int SummariesMaxPerCycle { get; set; } = ConversationContentSettings.DefaultSummariesMaxPerCycle;

        [Newtonsoft.Json.JsonIgnore]
        public bool UsesSharedModel => string.IsNullOrWhiteSpace(SummaryEndpoint) && string.IsNullOrWhiteSpace(SummaryDeployment);

        public List<string> GetErrors(string sharedEndpoint = null, string sharedDeployment = null)
        {
            var errors = new List<string>();
            var endpoint = UsesSharedModel ? sharedEndpoint : SummaryEndpoint;
            var deployment = UsesSharedModel ? sharedDeployment : SummaryDeployment;
            if (!ConversationContentSettings.IsValidRetentionDays(RetentionDays))
                errors.Add($"ConversationContent.RetentionDays must be between 1 and {ConversationContentSettings.MaxRetentionDays}.");
            if (!ConversationContentSettings.IsValidAuditRetentionDays(AuditRetentionDays))
                errors.Add($"ConversationContent.AuditRetentionDays must be 0 (keep the access audit for ever) or between " +
                    $"{ConversationContentSettings.MinAuditRetentionDays} and {ConversationContentSettings.MaxRetentionDays}.");
            if (SummariesMaxPerCycle < 0 || SummariesMaxPerCycle > ConversationContentSettings.MaxSummariesMaxPerCycle)
                errors.Add($"ConversationContent.SummariesMaxPerCycle must be between 0 and {ConversationContentSettings.MaxSummariesMaxPerCycle}.");
            if (SummariesEnabled && !FoundryPromptSettings.IsValidEndpoint(endpoint?.Trim()))
                errors.Add("ConversationContent.SummaryEndpoint needs a valid Azure OpenAI endpoint when summaries are enabled. Configure the shared model on Azure AI, or enter a separate endpoint such as https://contoso.openai.azure.com/.");
            if (SummariesEnabled && !ConversationContentSettings.IsValidDeployment(deployment?.Trim()))
                errors.Add("ConversationContent.SummaryDeployment needs a model deployment when summaries are enabled. Configure the shared model on Azure AI, or enter a separate deployment.");
            return errors;
        }

        /// <summary>The App Service settings this config manages, with the summary model cleared when summaries are off.</summary>
        public Dictionary<string, string> ToAppSettings(string sharedEndpoint = null, string sharedDeployment = null)
        {
            var errors = GetErrors(sharedEndpoint, sharedDeployment);
            if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
            var endpoint = UsesSharedModel ? sharedEndpoint : SummaryEndpoint;
            var deployment = UsesSharedModel ? sharedDeployment : SummaryDeployment;
            return new Dictionary<string, string>
            {
                [ConversationContentSettings.FullCaptureEnabledName] = FullCaptureEnabled ? "true" : "false",
                [ConversationContentSettings.RetentionDaysName] = RetentionDays.ToString(CultureInfo.InvariantCulture),
                [ConversationContentSettings.AuditRetentionDaysName] = AuditRetentionDays.ToString(CultureInfo.InvariantCulture),
                [ConversationContentSettings.SummariesEnabledName] = SummariesEnabled ? "true" : "false",
                [ConversationContentSettings.SummariesMaxPerCycleName] = SummariesMaxPerCycle.ToString(CultureInfo.InvariantCulture),
                [ConversationContentSettings.SummaryEndpointName] = SummariesEnabled ? endpoint.Trim() : string.Empty,
                [ConversationContentSettings.SummaryDeploymentName] = SummariesEnabled ? deployment.Trim() : string.Empty,
            };
        }
    }
}
