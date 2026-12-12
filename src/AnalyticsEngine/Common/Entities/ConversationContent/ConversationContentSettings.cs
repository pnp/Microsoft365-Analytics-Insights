using Common.Entities.PromptCategories;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Common.Entities.ConversationContent
{
    /// <summary>
    /// Settings for Copilot conversation content: the full text of prompts and responses, and model-written summaries of
    /// responses, kept in the reporting database's governed <c>conversation_content</c> schema.
    /// </summary>
    /// <remarks>
    /// <para>Both switches are off by default and independent of each other: an organisation can keep summaries without
    /// keeping full text.</para>
    /// <para>The summary model has settings of its own and never falls back to the prompt-categorisation model, so
    /// switching summaries on can never send response text to a deployment that was chosen for something else.</para>
    /// <para>A setting that is present but invalid falls back to its default, and is named (never quoted) in
    /// <see cref="InvalidSettings"/> so the importer can say so.</para>
    /// </remarks>
    public sealed class ConversationContentSettings
    {
        public const string FullCaptureEnabledName = "ConversationContentFullCaptureEnabled";
        public const string RetentionDaysName = "ConversationContentRetentionDays";
        public const string AuditRetentionDaysName = "ConversationContentAuditRetentionDays";
        public const string SummariesEnabledName = "ConversationContentSummariesEnabled";
        public const string SummariesMaxPerCycleName = "ConversationContentSummariesMaxPerCycle";
        public const string SummaryEndpointName = "FoundryResponseSummaryEndpoint";
        public const string SummaryDeploymentName = "FoundryResponseSummaryDeployment";
        public const string SummaryKeyName = "FoundryResponseSummaryKey";
        public const string ExpiryBudgetSecondsName = "ConversationContentExpiryBudgetSeconds";
        public const string SummariesBudgetSecondsName = "ConversationContentSummariesBudgetSeconds";

        /// <summary>Owner decision for milestone 27: content is kept for 30 days unless the organisation says otherwise.</summary>
        public const int DefaultRetentionDays = 30;
        public const int MaxRetentionDays = 3650;
        public const int DefaultAuditRetentionDays = 365;
        public const int MinAuditRetentionDays = 30;
        public const int DefaultSummariesMaxPerCycle = 1000;
        public const int MaxSummariesMaxPerCycle = 100000;
        public const int MinExpiryBudgetSeconds = 10;
        public const int MaxExpiryBudgetSeconds = 3600;
        /// <summary>The automatic expiry budget's floor, which is also the whole budget of the first run after a start.</summary>
        public const int AutomaticExpiryBudgetFloorSeconds = 120;
        /// <summary>The automatic expiry budget's share of the time since the previous run.</summary>
        public const int AutomaticExpiryBudgetPercent = 10;
        public const int DefaultSummariesBudgetSeconds = 600;

        public bool FullCaptureEnabled { get; set; }

        /// <summary>Days prompts, responses and summaries are kept, 1 to 3650.</summary>
        public int RetentionDays { get; set; } = DefaultRetentionDays;

        /// <summary>Days the access audit is kept: 0 keeps it for ever, otherwise 30 to 3650.</summary>
        public int AuditRetentionDays { get; set; } = DefaultAuditRetentionDays;

        public bool SummariesEnabled { get; set; }

        /// <summary>Most responses summarised in one import cycle, so the model's cost is bounded.</summary>
        public int SummariesMaxPerCycle { get; set; } = DefaultSummariesMaxPerCycle;

        public string SummaryEndpoint { get; set; }
        public string SummaryDeployment { get; set; }
        public string SummaryKey { get; set; }

        /// <summary>Most seconds one cycle spends deleting expired content, when set (10 to 3600). Null, the default, makes the
        /// budget automatic: see <see cref="ExpiryBudget"/>.</summary>
        public int? ExpiryBudgetSeconds { get; set; }

        /// <summary>Most seconds one cycle spends waiting on the summary model, whatever the count cap.</summary>
        public int SummariesBudgetSeconds { get; set; } = DefaultSummariesBudgetSeconds;

        public IReadOnlyList<string> InvalidSettings { get; private set; } = new string[0];

        /// <summary>The summary model's endpoint and deployment are both usable. Says nothing about the key: without one,
        /// the importer's own Entra identity is used.</summary>
        public bool SummaryModelConfigured =>
            FoundryPromptSettings.IsValidEndpoint(SummaryEndpoint) && IsValidDeployment(SummaryDeployment);

        public static bool IsValidDeployment(string deployment) =>
            Regex.IsMatch(deployment ?? "", @"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}\z");

        public static bool IsValidRetentionDays(int days) => days >= 1 && days <= MaxRetentionDays;

        public static bool IsValidAuditRetentionDays(int days) =>
            days == 0 || (days >= MinAuditRetentionDays && days <= MaxRetentionDays);

        /// <summary>
        /// How long one cycle may spend deleting expired content. <paramref name="configuredSeconds"/>, when set, is a fixed
        /// cap. Otherwise the budget grows with the importer's cycle: <see cref="AutomaticExpiryBudgetPercent"/>% of
        /// <paramref name="sincePreviousRun"/>, at least <see cref="AutomaticExpiryBudgetFloorSeconds"/> (all a first run gets,
        /// when there is no previous run) and at most <see cref="MaxExpiryBudgetSeconds"/>.
        /// </summary>
        /// <remarks>
        /// A fixed two minutes a cycle deletes about 400,000 rows at the rate measured on the synthetic benchmark (about
        /// 3,400 a second). A large tenant can write millions of rows a day, and with cycles hours apart a fixed budget falls
        /// further behind every day, so content would be kept past the retention period the organisation set. Projected from
        /// that rate, a tenth of the elapsed time deletes about 30 million rows a day, and cycles up to 10 hours apart get at
        /// least that; further apart, the one-hour cap binds, and one cycle a day deletes about 12 million.
        /// </remarks>
        public static TimeSpan ExpiryBudget(int? configuredSeconds, TimeSpan? sincePreviousRun)
        {
            if (configuredSeconds.HasValue) return TimeSpan.FromSeconds(configuredSeconds.Value);

            var floor = TimeSpan.FromSeconds(AutomaticExpiryBudgetFloorSeconds);
            if (!sincePreviousRun.HasValue) return floor;
            var share = TimeSpan.FromTicks(sincePreviousRun.Value.Ticks / 100 * AutomaticExpiryBudgetPercent);
            if (share < floor) return floor;
            var cap = TimeSpan.FromSeconds(MaxExpiryBudgetSeconds);
            return share > cap ? cap : share;
        }

        /// <summary>Reads every setting through <paramref name="setting"/>, which returns null for a missing one.</summary>
        public static ConversationContentSettings Read(Func<string, string> setting)
        {
            if (setting == null) throw new ArgumentNullException(nameof(setting));
            var invalid = new List<string>();
            var settings = new ConversationContentSettings
            {
                FullCaptureEnabled = ReadBool(setting, FullCaptureEnabledName, invalid),
                RetentionDays = ReadInt(setting, RetentionDaysName, DefaultRetentionDays, IsValidRetentionDays, invalid),
                AuditRetentionDays = ReadInt(setting, AuditRetentionDaysName, DefaultAuditRetentionDays, IsValidAuditRetentionDays, invalid),
                SummariesEnabled = ReadBool(setting, SummariesEnabledName, invalid),
                SummariesMaxPerCycle = ReadInt(setting, SummariesMaxPerCycleName, DefaultSummariesMaxPerCycle,
                    v => v >= 0 && v <= MaxSummariesMaxPerCycle, invalid),
                SummaryEndpoint = Trimmed(setting(SummaryEndpointName)),
                SummaryDeployment = Trimmed(setting(SummaryDeploymentName)),
                SummaryKey = Trimmed(setting(SummaryKeyName)),
                ExpiryBudgetSeconds = ReadOptionalInt(setting, ExpiryBudgetSecondsName,
                    v => v >= MinExpiryBudgetSeconds && v <= MaxExpiryBudgetSeconds, invalid),
                SummariesBudgetSeconds = ReadInt(setting, SummariesBudgetSecondsName, DefaultSummariesBudgetSeconds,
                    v => v >= 30 && v <= 7200, invalid),
            };
            settings.InvalidSettings = invalid;
            return settings;
        }

        private static string Trimmed(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static bool ReadBool(Func<string, string> setting, string name, List<string> invalid)
        {
            var value = Trimmed(setting(name));
            if (value == null) return false;
            if (bool.TryParse(value, out var parsed)) return parsed;
            // Anything unclear leaves the content switches off.
            invalid.Add(name);
            return false;
        }

        private static int ReadInt(Func<string, string> setting, string name, int fallback, Func<int, bool> valid, List<string> invalid) =>
            ReadOptionalInt(setting, name, valid, invalid) ?? fallback;

        /// <summary>Null when the setting is missing or invalid; an invalid one is also named in <paramref name="invalid"/>.</summary>
        private static int? ReadOptionalInt(Func<string, string> setting, string name, Func<int, bool> valid, List<string> invalid)
        {
            var value = Trimmed(setting(name));
            if (value == null) return null;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && valid(parsed)) return parsed;
            invalid.Add(name);
            return null;
        }
    }
}
