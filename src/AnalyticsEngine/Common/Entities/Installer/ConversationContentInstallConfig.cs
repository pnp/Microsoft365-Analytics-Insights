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
    /// <para>A config-file setting, like <see cref="BaseSolutionInstallConfig.TeamsMaxChannelsPerTeamPerCycle"/>: the
    /// wizard has no page for it, and carries it through unchanged.</para>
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

        /// <summary>The Azure OpenAI endpoint that writes response summaries. Never the prompt-categorisation one by
        /// default: it has to be chosen for this purpose.</summary>
        public string SummaryEndpoint { get; set; } = string.Empty;

        public string SummaryDeployment { get; set; } = string.Empty;

        public int SummariesMaxPerCycle { get; set; } = ConversationContentSettings.DefaultSummariesMaxPerCycle;

        public List<string> GetErrors()
        {
            var errors = new List<string>();
            if (!ConversationContentSettings.IsValidRetentionDays(RetentionDays))
                errors.Add($"ConversationContent.RetentionDays must be between 1 and {ConversationContentSettings.MaxRetentionDays}.");
            if (!ConversationContentSettings.IsValidAuditRetentionDays(AuditRetentionDays))
                errors.Add($"ConversationContent.AuditRetentionDays must be 0 (keep the access audit for ever) or between " +
                    $"{ConversationContentSettings.MinAuditRetentionDays} and {ConversationContentSettings.MaxRetentionDays}.");
            if (SummariesMaxPerCycle < 0 || SummariesMaxPerCycle > ConversationContentSettings.MaxSummariesMaxPerCycle)
                errors.Add($"ConversationContent.SummariesMaxPerCycle must be between 0 and {ConversationContentSettings.MaxSummariesMaxPerCycle}.");
            if (SummariesEnabled && !FoundryPromptSettings.IsValidEndpoint(SummaryEndpoint?.Trim()))
                errors.Add("ConversationContent.SummaryEndpoint must be an Azure OpenAI endpoint such as https://contoso.openai.azure.com/ when summaries are enabled.");
            if (SummariesEnabled && !ConversationContentSettings.IsValidDeployment(SummaryDeployment?.Trim()))
                errors.Add("ConversationContent.SummaryDeployment must name the model deployment when summaries are enabled.");
            return errors;
        }

        /// <summary>The App Service settings this config manages, with the summary model cleared when summaries are off.</summary>
        public Dictionary<string, string> ToAppSettings()
        {
            var errors = GetErrors();
            if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
            return new Dictionary<string, string>
            {
                [ConversationContentSettings.FullCaptureEnabledName] = FullCaptureEnabled ? "true" : "false",
                [ConversationContentSettings.RetentionDaysName] = RetentionDays.ToString(CultureInfo.InvariantCulture),
                [ConversationContentSettings.AuditRetentionDaysName] = AuditRetentionDays.ToString(CultureInfo.InvariantCulture),
                [ConversationContentSettings.SummariesEnabledName] = SummariesEnabled ? "true" : "false",
                [ConversationContentSettings.SummariesMaxPerCycleName] = SummariesMaxPerCycle.ToString(CultureInfo.InvariantCulture),
                [ConversationContentSettings.SummaryEndpointName] = SummariesEnabled ? SummaryEndpoint.Trim() : string.Empty,
                [ConversationContentSettings.SummaryDeploymentName] = SummariesEnabled ? SummaryDeployment.Trim() : string.Empty,
            };
        }
    }
}
