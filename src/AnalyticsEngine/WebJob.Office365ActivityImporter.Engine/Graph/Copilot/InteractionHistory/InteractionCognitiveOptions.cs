using Common.Entities.Config;
using System;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory
{
    /// <summary>
    /// What the Copilot prompt enricher sends to Azure AI Language, and how much of it. Every operation is
    /// switched separately, and every brake exists because each operation is billed per text record.
    /// </summary>
    public class InteractionCognitiveOptions
    {
        public bool SentimentEnabled { get; set; } = true;
        public bool KeyPhrasesEnabled { get; set; } = true;
        public bool LanguageDetectionEnabled { get; set; } = true;

        /// <summary>Language for prompts whose language was not detected.</summary>
        public string DefaultLanguage { get; set; } = AppConfig.DefaultCopilotInteractionCognitiveDefaultLanguage;

        /// <summary>Characters a prompt is cut to before it is sent; never above the service's document limit.</summary>
        public int MaxChars { get; set; } = AppConfig.DefaultCopilotInteractionCognitiveMaxChars;

        /// <summary>Minimum words a prompt needs to be sent; 0 sends every prompt.</summary>
        public int MinWords { get; set; } = AppConfig.DefaultCopilotInteractionCognitiveMinWords;

        /// <summary>Only prompts created in the last this-many days are sent; 0 sends prompts of any age.</summary>
        public int MaxDaysBack { get; set; } = AppConfig.DefaultCopilotInteractionCognitiveMaxDaysBack;

        public bool ScoringEnabled => SentimentEnabled || KeyPhrasesEnabled;

        public bool AnyOperationEnabled => ScoringEnabled || LanguageDetectionEnabled;

        public int EnabledOperationCount =>
            (SentimentEnabled ? 1 : 0) + (KeyPhrasesEnabled ? 1 : 0) + (LanguageDetectionEnabled ? 1 : 0);

        /// <summary>Characters actually sent: the setting, held inside the service's synchronous document limit.</summary>
        internal int EffectiveMaxChars => MaxChars > 0
            ? Math.Min(MaxChars, AzureLanguageInteractionCognitiveEnricher.MaxDocChars)
            : AppConfig.DefaultCopilotInteractionCognitiveMaxChars;

        internal string EffectiveDefaultLanguage => string.IsNullOrWhiteSpace(DefaultLanguage)
            ? AppConfig.DefaultCopilotInteractionCognitiveDefaultLanguage
            : DefaultLanguage.Trim();

        public static InteractionCognitiveOptions FromConfig(AppConfig settings)
        {
            if (settings == null)
                return new InteractionCognitiveOptions();

            return new InteractionCognitiveOptions
            {
                SentimentEnabled = settings.CopilotInteractionSentimentEnabled,
                KeyPhrasesEnabled = settings.CopilotInteractionKeyPhrasesEnabled,
                LanguageDetectionEnabled = settings.CopilotInteractionLanguageDetectionEnabled,
                DefaultLanguage = settings.CopilotInteractionCognitiveDefaultLanguage,
                MaxChars = settings.CopilotInteractionCognitiveMaxChars,
                MinWords = settings.CopilotInteractionCognitiveMinWords,
                MaxDaysBack = settings.CopilotInteractionCognitiveMaxDaysBack,
            };
        }
    }
}
