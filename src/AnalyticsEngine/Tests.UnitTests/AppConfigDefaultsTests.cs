using Common.Entities.Config;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;

namespace Tests.UnitTests
{
    /// <summary>
    /// Regression coverage for the AppConfig parsing rules tightened by
    /// PR #95 (collapsed bool.TryParse + default-preservation): missing or
    /// invalid AppSettings must not silently flip numeric configs to 0 or
    /// override constructor defaults.
    ///
    /// Note on test strategy: the AppSettings collection loaded by the test
    /// host is read-only, so we cannot Remove() keys. Setting a value to an
    /// unparseable string exercises the same fall-through default path that
    /// a missing key would, since AppConfig uses TryParse on the raw value.
    /// </summary>
    [TestClass]
    public class AppConfigDefaultsTests
    {
        private const string ChunkSize = "ChunkSize";
        private const string DaysBeforeNowToDownload = "DaysBeforeNowToDownload";
        private const string TimeChunkOverlapMinutes = "TimeChunkOverlapMinutes";
        private const string MetadataRefreshMinutes = "MetadataRefreshMinutes";
        private const string ForceUsageReportsImport = "ForceUsageReportsImport";
        private const string MaxSummaryFetchConcurrency = "MaxSummaryFetchConcurrency";
        private const string ImportAggressiveness = "ImportAggressiveness";
        private const string MaxAuditReportLoadConcurrency = "MaxAuditReportLoadConcurrency";
        private const string MaxSqlCommitConcurrency = "MaxSqlCommitConcurrency";
        private const string HttpResponseHeadersTimeoutSeconds = nameof(AppConfig.HttpResponseHeadersTimeoutSeconds);
        private const string HttpResponseStallTimeoutSeconds = nameof(AppConfig.HttpResponseStallTimeoutSeconds);
        private const string ImportCyclePauseMinutes = "ImportCyclePauseMinutes";
        private const string GraphMetadataImportIntervalHours = "GraphMetadataImportIntervalHours";
        private const string GraphTeamsImportIntervalHours = "GraphTeamsImportIntervalHours";
        private const string ForceGraphMetadataImport = "ForceGraphMetadataImport";
        private const string ImportStartStaggerMinutes = "ImportStartStaggerMinutes";
        private const string MessageTraceMatch = "MessageTraceMatch";
        private const string MessageTraceContainer = "MessageTraceContainer";
        private const string MessageTraceMaxBodyBytes = "MessageTraceMaxBodyBytes";
        private const string MessageTraceMaxPerHour = "MessageTraceMaxPerHour";
        private const string UsageReportsDaysBack = "UsageReportsDaysBack";
        private const string CleanUpConcealedIdentityUsers = AppConfig.CleanUpConcealedIdentityUsersSettingName;
        private const string SentEmailSentimentLanguage = nameof(AppConfig.SentEmailSentimentLanguage);
        private const string SentEmailMaxMinutesPerCycle = nameof(AppConfig.SentEmailMaxMinutesPerCycle);
        private const string CopilotInteractionSentimentEnabled = nameof(AppConfig.CopilotInteractionSentimentEnabled);
        private const string CopilotInteractionKeyPhrasesEnabled = nameof(AppConfig.CopilotInteractionKeyPhrasesEnabled);
        private const string CopilotInteractionLanguageDetectionEnabled = nameof(AppConfig.CopilotInteractionLanguageDetectionEnabled);
        private const string CopilotInteractionCognitiveDefaultLanguage = nameof(AppConfig.CopilotInteractionCognitiveDefaultLanguage);
        private const string CopilotInteractionCognitiveMaxChars = nameof(AppConfig.CopilotInteractionCognitiveMaxChars);
        private const string CopilotInteractionCognitiveMinWords = nameof(AppConfig.CopilotInteractionCognitiveMinWords);
        private const string CopilotInteractionCognitiveMaxDaysBack = nameof(AppConfig.CopilotInteractionCognitiveMaxDaysBack);
        private const string CopilotInteractionCognitiveMaxPromptsPerCycle = nameof(AppConfig.CopilotInteractionCognitiveMaxPromptsPerCycle);
        private const string CopilotInteractionHistoryGroupsFilter = nameof(AppConfig.CopilotInteractionHistoryGroupsFilter);
        private const string CopilotInteractionHistoryCopilotLicensedOnly = nameof(AppConfig.CopilotInteractionHistoryCopilotLicensedOnly);


        private static readonly string[] _trackedKeys =
        {
            ChunkSize,
            DaysBeforeNowToDownload,
            TimeChunkOverlapMinutes,
            MetadataRefreshMinutes,
            ForceUsageReportsImport,
            MaxSummaryFetchConcurrency,
            ImportAggressiveness,
            MaxAuditReportLoadConcurrency,
            MaxSqlCommitConcurrency,
            HttpResponseHeadersTimeoutSeconds,
            HttpResponseStallTimeoutSeconds,
            ImportCyclePauseMinutes,
            GraphMetadataImportIntervalHours,
            GraphTeamsImportIntervalHours,
            ForceGraphMetadataImport,
            ImportStartStaggerMinutes,
            MessageTraceMatch,
            MessageTraceContainer,
            MessageTraceMaxBodyBytes,
            MessageTraceMaxPerHour,
            UsageReportsDaysBack,
            CleanUpConcealedIdentityUsers,
            SentEmailSentimentLanguage,
            SentEmailMaxMinutesPerCycle,
            CopilotInteractionSentimentEnabled,
            CopilotInteractionKeyPhrasesEnabled,
            CopilotInteractionLanguageDetectionEnabled,
            CopilotInteractionCognitiveDefaultLanguage,
            CopilotInteractionCognitiveMaxChars,
            CopilotInteractionCognitiveMinWords,
            CopilotInteractionCognitiveMaxDaysBack,
            CopilotInteractionCognitiveMaxPromptsPerCycle,
            CopilotInteractionHistoryGroupsFilter,
            CopilotInteractionHistoryCopilotLicensedOnly,

        };

        private Dictionary<string, string> _originalAppSettings;

        [TestInitialize]
        public void Init()
        {
            _originalAppSettings = new Dictionary<string, string>();
            foreach (var key in _trackedKeys)
            {
                _originalAppSettings[key] = AnalyticsConfig.AppSettings[key];
            }
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (_originalAppSettings == null)
            {
                return;
            }

            foreach (var kvp in _originalAppSettings)
            {
                // Restore each key to whatever it was before the test ran.
                // We cannot Remove a key when the section is read-only, so a
                // previously-missing key is restored as empty; AppConfig treats
                // both empty and missing as "no value" via its TryParse path.
                AnalyticsConfig.AppSettings.Set(kvp.Key, kvp.Value ?? string.Empty);
            }
        }

        [DataTestMethod]
        [DataRow("900", "45", 900, 45)]
        [DataRow("", "", 600, 300)]
        [DataRow("-1", "0", 600, 300)]
        [DataRow("ten minutes", "garbage", 600, 300)]
        public void HttpTimeLimits_ReadAsSet_AndKeepTheirDefaultsForUnusableValues(string headers, string stall, int expectedHeaders, int expectedStall)
        {
            AnalyticsConfig.AppSettings.Set(HttpResponseHeadersTimeoutSeconds, headers);
            AnalyticsConfig.AppSettings.Set(HttpResponseStallTimeoutSeconds, stall);

            var cfg = new AppConfig();

            Assert.AreEqual(expectedHeaders, cfg.HttpResponseHeadersTimeoutSeconds);
            Assert.AreEqual(expectedStall, cfg.HttpResponseStallTimeoutSeconds);
        }

        [TestMethod]
        public void CopilotInteractionCognitiveSettings_ReadAsSet_AndKeepTheirDefaultsForUnusableValues()
        {
            AnalyticsConfig.AppSettings.Set(CopilotInteractionSentimentEnabled, "false");
            AnalyticsConfig.AppSettings.Set(CopilotInteractionKeyPhrasesEnabled, "garbage");
            AnalyticsConfig.AppSettings.Set(CopilotInteractionLanguageDetectionEnabled, string.Empty);
            AnalyticsConfig.AppSettings.Set(CopilotInteractionCognitiveDefaultLanguage, " es ");
            AnalyticsConfig.AppSettings.Set(CopilotInteractionCognitiveMaxChars, "0");
            AnalyticsConfig.AppSettings.Set(CopilotInteractionCognitiveMinWords, "0");
            AnalyticsConfig.AppSettings.Set(CopilotInteractionCognitiveMaxDaysBack, "garbage");
            AnalyticsConfig.AppSettings.Set(CopilotInteractionCognitiveMaxPromptsPerCycle, "-5");
            AnalyticsConfig.AppSettings.Set(CopilotInteractionHistoryGroupsFilter, "Contoso History");
            AnalyticsConfig.AppSettings.Set(CopilotInteractionHistoryCopilotLicensedOnly, "true");

            var cfg = new AppConfig();

            Assert.IsFalse(cfg.CopilotInteractionSentimentEnabled, "Each analysis can be switched off on its own.");
            Assert.IsTrue(cfg.CopilotInteractionKeyPhrasesEnabled, "An unreadable value keeps today's behaviour: on.");
            Assert.IsTrue(cfg.CopilotInteractionLanguageDetectionEnabled, "Not set keeps today's behaviour: on.");
            Assert.AreEqual("es", cfg.CopilotInteractionCognitiveDefaultLanguage);
            Assert.AreEqual(AppConfig.DefaultCopilotInteractionCognitiveMaxChars, cfg.CopilotInteractionCognitiveMaxChars,
                "0 characters would send nothing but still be billed per document, so it is not a valid cut.");
            Assert.AreEqual(0, cfg.CopilotInteractionCognitiveMinWords, "0 switches the trivial-prompt check off.");
            Assert.AreEqual(AppConfig.DefaultCopilotInteractionCognitiveMaxDaysBack, cfg.CopilotInteractionCognitiveMaxDaysBack);
            Assert.AreEqual(0, cfg.CopilotInteractionCognitiveMaxPromptsPerCycle, "A negative budget is not a budget: unlimited.");
            Assert.AreEqual("Contoso History", cfg.CopilotInteractionHistoryGroupsFilter);
            Assert.IsTrue(cfg.CopilotInteractionHistoryCopilotLicensedOnly);
        }

        [TestMethod]
        public void SentEmailSentimentLanguage_ReadsTheOptionalRuntimeSetting()
        {
            AnalyticsConfig.AppSettings.Set(SentEmailSentimentLanguage, " es ");
            Assert.AreEqual("es", new AppConfig().SentEmailSentimentLanguage);
        }

        [DataTestMethod]
        [DataRow("15", 15)]
        [DataRow("0", 0, DisplayName = "0 is an answer: no limit")]
        [DataRow("-5", AppConfig.DefaultSentEmailMaxMinutesPerCycle)]
        [DataRow("an hour", AppConfig.DefaultSentEmailMaxMinutesPerCycle)]
        [DataRow("", AppConfig.DefaultSentEmailMaxMinutesPerCycle)]
        public void SentEmailMaxMinutesPerCycle_IsReadAsSet_AndIsTheDefaultForUnusableValues(string value, int expected)
        {
            AnalyticsConfig.AppSettings.Set(SentEmailMaxMinutesPerCycle, value);
            Assert.AreEqual(expected, new AppConfig().SentEmailMaxMinutesPerCycle);
        }

        [TestMethod]
        public void CleanUpConcealedIdentityUsers_IsOnWhenAbsent_AsSetWhenBoolean_AndFailsClosedForAnythingElse()
        {
            // The delete is irreversible, so a value that cannot be read as true or false - including the "0", "no" and "off"
            // an operator reaches for to opt out - must not leave it on. The old rule left it on for all of them, silently.
            foreach (var absent in new[] { string.Empty, "  " })
            {
                AnalyticsConfig.AppSettings.Set(CleanUpConcealedIdentityUsers, absent);
                var cfg = new AppConfig();
                Assert.IsTrue(cfg.CleanUpConcealedIdentityUsers, $"'{absent}' counts as not set: the default (on) stands.");
                Assert.IsNull(cfg.CleanUpConcealedIdentityUsersUnparseableValue);
            }

            foreach (var (value, expected) in new[] { ("true", true), ("True", true), (" TRUE ", true), ("false", false), ("False", false) })
            {
                AnalyticsConfig.AppSettings.Set(CleanUpConcealedIdentityUsers, value);
                var cfg = new AppConfig();
                Assert.AreEqual(expected, cfg.CleanUpConcealedIdentityUsers, $"'{value}'");
                Assert.IsNull(cfg.CleanUpConcealedIdentityUsersUnparseableValue, $"'{value}' is a boolean, so nothing was ignored.");
            }

            foreach (var unreadable in new[] { "0", "no", "off", "disabled", "1", "yes", "tru" })
            {
                AnalyticsConfig.AppSettings.Set(CleanUpConcealedIdentityUsers, unreadable);
                var cfg = new AppConfig();
                Assert.IsFalse(cfg.CleanUpConcealedIdentityUsers, $"'{unreadable}' is not true or false: the delete fails closed.");
                Assert.AreEqual(unreadable, cfg.CleanUpConcealedIdentityUsersUnparseableValue, "The ignored value is kept so the cleanup can name it in its Error.");
            }
        }

        [TestMethod]
        public void ChunkSize_InvalidAppSetting_KeepsOneDayDefault()
        {
            AnalyticsConfig.AppSettings.Set(ChunkSize, "not-a-timespan");
            var cfg = new AppConfig();
            Assert.AreEqual(TimeSpan.FromDays(1), cfg.ChunkSize,
                "ChunkSize must fall back to 1 day when the AppSetting is invalid, not TimeSpan.Zero.");
        }

        /// <summary>
        /// Message tracing (#698). main reads these four with <c>ConfigurationManager</c>, which still compiles on
        /// this branch but has no App.config behind it: a value set here must actually reach <see cref="AppConfig"/>,
        /// or tracing could never be switched on.
        /// </summary>
        [TestMethod]
        public void MessageTrace_Settings_AreReadFromConfiguration()
        {
            AnalyticsConfig.AppSettings.Set(MessageTraceMatch, "*contoso-app*");
            AnalyticsConfig.AppSettings.Set(MessageTraceContainer, " contoso-traces ");
            AnalyticsConfig.AppSettings.Set(MessageTraceMaxBodyBytes, "1048576");
            AnalyticsConfig.AppSettings.Set(MessageTraceMaxPerHour, "25");

            var cfg = new AppConfig();

            Assert.AreEqual("*contoso-app*", cfg.MessageTraceMatch);
            Assert.AreEqual("contoso-traces", cfg.MessageTraceContainer, "The container name is trimmed.");
            Assert.AreEqual(1048576L, cfg.MessageTraceMaxBodyBytes);
            Assert.AreEqual(25, cfg.MessageTraceMaxPerHour);
        }

        [TestMethod]
        public void MessageTrace_MissingOrInvalidSettings_KeepTheDefaults()
        {
            AnalyticsConfig.AppSettings.Set(MessageTraceMatch, string.Empty);
            AnalyticsConfig.AppSettings.Set(MessageTraceContainer, "   ");
            AnalyticsConfig.AppSettings.Set(MessageTraceMaxBodyBytes, "0");
            AnalyticsConfig.AppSettings.Set(MessageTraceMaxPerHour, "not-an-int");

            var cfg = new AppConfig();

            Assert.IsTrue(string.IsNullOrWhiteSpace(cfg.MessageTraceMatch), "No pattern means tracing is off.");
            Assert.AreEqual("message-traces", cfg.MessageTraceContainer);
            Assert.AreEqual(32L * 1024 * 1024, cfg.MessageTraceMaxBodyBytes);
            Assert.AreEqual(500, cfg.MessageTraceMaxPerHour);
        }

        [TestMethod]
        public void MessageTrace_MaxBodyBytes_IsClampedToTheCeiling()
        {
            AnalyticsConfig.AppSettings.Set(MessageTraceMaxBodyBytes, (AppConfig.MaxMessageTraceBodyBytes * 4).ToString(System.Globalization.CultureInfo.InvariantCulture));

            Assert.AreEqual(AppConfig.MaxMessageTraceBodyBytes, new AppConfig().MessageTraceMaxBodyBytes);
        }

        [TestMethod]
        public void ChunkSize_EmptyAppSetting_KeepsOneDayDefault()
        {
            AnalyticsConfig.AppSettings.Set(ChunkSize, string.Empty);
            var cfg = new AppConfig();
            Assert.AreEqual(TimeSpan.FromDays(1), cfg.ChunkSize,
                "An empty ChunkSize setting must not silently parse to TimeSpan.Zero.");
        }

        [TestMethod]
        public void ChunkSize_ValidAppSetting_IsParsed()
        {
            AnalyticsConfig.AppSettings.Set(ChunkSize, "0.02:00:00");
            var cfg = new AppConfig();
            Assert.AreEqual(TimeSpan.FromHours(2), cfg.ChunkSize);
        }

        [TestMethod]
        public void DaysBeforeNowToDownload_InvalidAppSetting_KeepsSixDefault()
        {
            AnalyticsConfig.AppSettings.Set(DaysBeforeNowToDownload, "not-an-int");
            var cfg = new AppConfig();
            Assert.AreEqual(6, cfg.DaysBeforeNowToDownload,
                "DaysBeforeNowToDownload must fall back to 6 when the AppSetting is invalid, not 0.");
        }

        [TestMethod]
        public void DaysBeforeNowToDownload_EmptyAppSetting_KeepsSixDefault()
        {
            AnalyticsConfig.AppSettings.Set(DaysBeforeNowToDownload, string.Empty);
            var cfg = new AppConfig();
            Assert.AreEqual(6, cfg.DaysBeforeNowToDownload);
        }

        [TestMethod]
        public void UsageReportsDaysBack_IsIndependentOfTheAuditWindow_DefaultsWhenUnusable_AndIsCappedAtWhatGraphKeeps()
        {
            // The usage reports used to borrow the audit import's 6-day window, so a date that aged out of it before
            // its import succeeded could never be fetched again, though Graph keeps about 28 days.
            AnalyticsConfig.AppSettings.Set(DaysBeforeNowToDownload, "6");
            foreach (var unusable in new[] { string.Empty, "not-an-int", "0", "-3" })
            {
                AnalyticsConfig.AppSettings.Set(UsageReportsDaysBack, unusable);
                Assert.AreEqual(AppConfig.DefaultUsageReportsDaysBack, new AppConfig().UsageReportsDaysBack, $"UsageReportsDaysBack='{unusable}'");
            }

            AnalyticsConfig.AppSettings.Set(UsageReportsDaysBack, "14");
            var cfg = new AppConfig();
            Assert.AreEqual(14, cfg.UsageReportsDaysBack);
            Assert.AreEqual(6, cfg.DaysBeforeNowToDownload, "The audit window is unaffected.");

            AnalyticsConfig.AppSettings.Set(UsageReportsDaysBack, "90");
            Assert.AreEqual(28, new AppConfig().UsageReportsDaysBack, "Graph cannot answer a date older than ~28 days.");
        }

        [TestMethod]
        public void TimeChunkOverlapMinutes_InvalidAppSetting_KeepsFiveDefault()
        {
            AnalyticsConfig.AppSettings.Set(TimeChunkOverlapMinutes, "abc");
            var cfg = new AppConfig();
            Assert.AreEqual(5, cfg.TimeChunkOverlapMinutes,
                "TimeChunkOverlapMinutes must fall back to 5 when the AppSetting is invalid, not 0.");
        }

        [TestMethod]
        public void TimeChunkOverlapMinutes_EmptyAppSetting_KeepsFiveDefault()
        {
            AnalyticsConfig.AppSettings.Set(TimeChunkOverlapMinutes, string.Empty);
            var cfg = new AppConfig();
            Assert.AreEqual(5, cfg.TimeChunkOverlapMinutes);
        }

        [TestMethod]
        public void MetadataRefreshMinutes_InvalidAppSetting_KeepsTwentyFourHourDefault()
        {
            AnalyticsConfig.AppSettings.Set(MetadataRefreshMinutes, "nope");
            var cfg = new AppConfig();
            Assert.AreEqual(24 * 60, cfg.MetadataRefreshMinutes,
                "MetadataRefreshMinutes must keep its 24-hour property default when the AppSetting is invalid.");
        }

        [TestMethod]
        public void MetadataRefreshMinutes_NegativeAppSetting_KeepsTwentyFourHourDefault()
        {
            AnalyticsConfig.AppSettings.Set(MetadataRefreshMinutes, "-1");
            var cfg = new AppConfig();
            Assert.AreEqual(24 * 60, cfg.MetadataRefreshMinutes,
                "Negative refresh intervals are rejected; default must be preserved.");
        }

        [TestMethod]
        public void MaxSummaryFetchConcurrency_InvalidAppSetting_DefaultsToEight()
        {
            AnalyticsConfig.AppSettings.Set(MaxSummaryFetchConcurrency, "abc");
            var cfg = new AppConfig();
            Assert.AreEqual(8, cfg.MaxSummaryFetchConcurrency);
        }

        [TestMethod]
        public void MaxSummaryFetchConcurrency_EmptyAppSetting_DefaultsToEight()
        {
            AnalyticsConfig.AppSettings.Set(MaxSummaryFetchConcurrency, string.Empty);
            var cfg = new AppConfig();
            Assert.AreEqual(8, cfg.MaxSummaryFetchConcurrency);
        }

        [TestMethod]
        public void MaxSummaryFetchConcurrency_ZeroOrNegative_DefaultsToEight()
        {
            AnalyticsConfig.AppSettings.Set(MaxSummaryFetchConcurrency, "0");
            Assert.AreEqual(8, new AppConfig().MaxSummaryFetchConcurrency,
                "0 disables concurrency entirely; default of 8 must be preserved.");

            AnalyticsConfig.AppSettings.Set(MaxSummaryFetchConcurrency, "-3");
            Assert.AreEqual(8, new AppConfig().MaxSummaryFetchConcurrency,
                "Negative concurrency is invalid; default of 8 must be preserved.");
        }

        [TestMethod]
        public void MaxSummaryFetchConcurrency_PositiveAppSetting_IsParsed()
        {
            AnalyticsConfig.AppSettings.Set(MaxSummaryFetchConcurrency, "16");
            var cfg = new AppConfig();
            Assert.AreEqual(16, cfg.MaxSummaryFetchConcurrency);
        }

        [TestMethod]
        public void ForceUsageReportsImport_EmptyAppSetting_DefaultsToFalse()
        {
            AnalyticsConfig.AppSettings.Set(ForceUsageReportsImport, string.Empty);
            var cfg = new AppConfig();
            Assert.IsFalse(cfg.ForceUsageReportsImport,
                "ForceUsageReportsImport must default to false when the AppSetting is empty.");
        }

        [TestMethod]
        public void ForceUsageReportsImport_TrueAppSetting_IsParsed()
        {
            AnalyticsConfig.AppSettings.Set(ForceUsageReportsImport, "true");
            var cfg = new AppConfig();
            Assert.IsTrue(cfg.ForceUsageReportsImport);
        }

        [TestMethod]
        public void ForceUsageReportsImport_InvalidAppSetting_DefaultsToFalse()
        {
            AnalyticsConfig.AppSettings.Set(ForceUsageReportsImport, "garbage");
            var cfg = new AppConfig();
            Assert.IsFalse(cfg.ForceUsageReportsImport,
                "Unparseable values must not flip ForceUsageReportsImport to true.");
        }

        // ----- Import aggressiveness preset & cadence knobs (issue #161) -----

        [TestMethod]
        public void ImportAggressiveness_EmptyAppSetting_DefaultsToHigh()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, string.Empty);
            Assert.AreEqual(ImportAggressivenessLevel.High, new AppConfig().ImportAggressiveness,
                "Default must be High so upgrading never silently slows an existing deployment down.");
        }

        [TestMethod]
        public void ImportAggressiveness_InvalidAppSetting_DefaultsToHigh()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "turbo");
            Assert.AreEqual(ImportAggressivenessLevel.High, new AppConfig().ImportAggressiveness);
        }

        [TestMethod]
        public void ImportAggressiveness_IsCaseInsensitive()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "gEnTlE");
            Assert.AreEqual(ImportAggressivenessLevel.Gentle, new AppConfig().ImportAggressiveness);
        }

        [TestMethod]
        public void BalancedPreset_SetsModeratedDefaults()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "Balanced");
            AnalyticsConfig.AppSettings.Set(MaxAuditReportLoadConcurrency, string.Empty);
            AnalyticsConfig.AppSettings.Set(ImportCyclePauseMinutes, string.Empty);
            var cfg = new AppConfig();
            Assert.AreEqual(8, cfg.MaxAuditReportLoadConcurrency, "Balanced audit-load concurrency should be 8.");
            Assert.AreEqual(8, cfg.MaxSqlCommitConcurrency, "Balanced SQL-commit concurrency should be 8.");
            Assert.AreEqual(10, cfg.ImportCyclePauseMinutes, "Balanced cycle pause should be 10 min.");
        }

        [TestMethod]
        public void HighPreset_SetsLegacyDefaults()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "High");
            AnalyticsConfig.AppSettings.Set(MaxAuditReportLoadConcurrency, string.Empty);
            AnalyticsConfig.AppSettings.Set(ImportCyclePauseMinutes, string.Empty);
            var cfg = new AppConfig();
            Assert.AreEqual(20, cfg.MaxAuditReportLoadConcurrency, "High audit-load concurrency should be 20 (legacy).");
            Assert.AreEqual(20, cfg.MaxSqlCommitConcurrency, "High SQL-commit concurrency should be 20 (legacy).");
            Assert.AreEqual(10, cfg.ImportCyclePauseMinutes);
        }

        [TestMethod]
        public void GentlePreset_SetsLowCpuDefaults()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "Gentle");
            AnalyticsConfig.AppSettings.Set(MaxAuditReportLoadConcurrency, string.Empty);
            AnalyticsConfig.AppSettings.Set(ImportCyclePauseMinutes, string.Empty);
            var cfg = new AppConfig();
            Assert.AreEqual(3, cfg.MaxAuditReportLoadConcurrency, "Gentle audit-load concurrency should be 3.");
            Assert.AreEqual(3, cfg.MaxSqlCommitConcurrency, "Gentle SQL-commit concurrency should be 3.");
            Assert.AreEqual(20, cfg.ImportCyclePauseMinutes, "Gentle cycle pause should be 20 min.");
        }

        [TestMethod]
        public void ExplicitMaxAuditReportLoadConcurrency_OverridesPreset()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "Gentle");
            AnalyticsConfig.AppSettings.Set(MaxAuditReportLoadConcurrency, "12");
            Assert.AreEqual(12, new AppConfig().MaxAuditReportLoadConcurrency,
                "An explicit MaxAuditReportLoadConcurrency must override the preset.");
        }

        [TestMethod]
        public void MaxAuditReportLoadConcurrency_ZeroOrInvalid_FallsBackToPreset()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "Balanced");
            AnalyticsConfig.AppSettings.Set(MaxAuditReportLoadConcurrency, "0");
            Assert.AreEqual(8, new AppConfig().MaxAuditReportLoadConcurrency, "0 is invalid; preset (8) preserved.");

            AnalyticsConfig.AppSettings.Set(MaxAuditReportLoadConcurrency, "abc");
            Assert.AreEqual(8, new AppConfig().MaxAuditReportLoadConcurrency, "Unparseable; preset (8) preserved.");
        }

        [TestMethod]
        public void ExplicitMaxSqlCommitConcurrency_OverridesPreset()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "Gentle");
            AnalyticsConfig.AppSettings.Set(MaxSqlCommitConcurrency, "12");
            Assert.AreEqual(12, new AppConfig().MaxSqlCommitConcurrency,
                "An explicit MaxSqlCommitConcurrency must override the preset.");
        }

        [TestMethod]
        public void MaxSqlCommitConcurrency_ZeroOrInvalid_FallsBackToPreset()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "Balanced");
            AnalyticsConfig.AppSettings.Set(MaxSqlCommitConcurrency, "0");
            Assert.AreEqual(8, new AppConfig().MaxSqlCommitConcurrency, "0 is invalid; preset (8) preserved.");

            AnalyticsConfig.AppSettings.Set(MaxSqlCommitConcurrency, "abc");
            Assert.AreEqual(8, new AppConfig().MaxSqlCommitConcurrency, "Unparseable; preset (8) preserved.");
        }

        [TestMethod]
        public void NoAppSettingsAtAll_ReproducesLegacyStableBehaviour()
        {
            // Upgrade-parity guard. An existing deployment upgrading to this build has none of the new
            // AppSettings, so every knob must land on the pre-throttling ("stable") value. If any of these
            // change, the upgrade silently slows customers' imports down - which is exactly what the
            // throttling work must NOT do by default.
            foreach (var key in _trackedKeys)
            {
                AnalyticsConfig.AppSettings.Set(key, string.Empty);
            }

            var cfg = new AppConfig();

            Assert.AreEqual(ImportAggressivenessLevel.High, cfg.ImportAggressiveness, "Preset must default to High.");
            Assert.AreEqual(20, cfg.MaxAuditReportLoadConcurrency, "Legacy audit-load concurrency was a hardcoded 20.");
            Assert.AreEqual(20, cfg.MaxSqlCommitConcurrency, "Legacy SQL-commit concurrency was a hardcoded 20.");
            Assert.AreEqual(10, cfg.ImportCyclePauseMinutes, "Legacy cycle pause was a hardcoded 10 minutes.");
            Assert.AreEqual(0, cfg.GraphMetadataImportIntervalHours, "Legacy ran the static Graph imports every cycle.");
            Assert.AreEqual(0, cfg.GraphTeamsImportIntervalHours, "Legacy ran the Teams crawl every cycle.");
            Assert.AreEqual(0, cfg.ImportStartStaggerMinutes, "Legacy had no start stagger.");
        }

        [TestMethod]
        public void ExplicitImportCyclePauseMinutes_OverridesPreset()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "High");
            AnalyticsConfig.AppSettings.Set(ImportCyclePauseMinutes, "30");
            Assert.AreEqual(30, new AppConfig().ImportCyclePauseMinutes);
        }

        [TestMethod]
        public void GraphMetadataImportIntervalHours_EmptyOrInvalid_DefaultsToZero()
        {
            // Default preset is High, whose non-fresh Graph interval is 0 (every cycle = legacy behaviour).
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, string.Empty);
            AnalyticsConfig.AppSettings.Set(GraphMetadataImportIntervalHours, string.Empty);
            Assert.AreEqual(0, new AppConfig().GraphMetadataImportIntervalHours,
                "With the default High preset the gate is off, matching pre-throttling behaviour.");

            AnalyticsConfig.AppSettings.Set(GraphMetadataImportIntervalHours, "nope");
            Assert.AreEqual(0, new AppConfig().GraphMetadataImportIntervalHours);
        }

        [TestMethod]
        public void GraphMetadataImportIntervalHours_ZeroIsAllowed()
        {
            AnalyticsConfig.AppSettings.Set(GraphMetadataImportIntervalHours, "0");
            Assert.AreEqual(0, new AppConfig().GraphMetadataImportIntervalHours,
                "0 explicitly disables the gate and must be honoured.");
        }

        [TestMethod]
        public void GraphMetadataImportIntervalHours_PositiveIsParsed()
        {
            AnalyticsConfig.AppSettings.Set(GraphMetadataImportIntervalHours, "6");
            Assert.AreEqual(6, new AppConfig().GraphMetadataImportIntervalHours);
        }

        [TestMethod]
        public void ImportStartStaggerMinutes_EmptyOrInvalid_DefaultsToZero()
        {
            // Staggering delays the first cycle, so it is opt-in: an upgrade must not silently add a delay.
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "Gentle");
            AnalyticsConfig.AppSettings.Set(ImportCyclePauseMinutes, string.Empty);
            AnalyticsConfig.AppSettings.Set(ImportStartStaggerMinutes, string.Empty);
            Assert.AreEqual(0, new AppConfig().ImportStartStaggerMinutes,
                "Default stagger must be 0 (no added start delay) regardless of preset.");
        }

        [TestMethod]
        public void ImportStartStaggerMinutes_ExplicitAndZeroHonoured()
        {
            AnalyticsConfig.AppSettings.Set(ImportStartStaggerMinutes, "7");
            Assert.AreEqual(7, new AppConfig().ImportStartStaggerMinutes);

            AnalyticsConfig.AppSettings.Set(ImportStartStaggerMinutes, "0");
            Assert.AreEqual(0, new AppConfig().ImportStartStaggerMinutes, "0 disables stagger and must be honoured.");
        }

        [TestMethod]
        public void HighPreset_DisablesNonFreshGraphGate()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "High");
            AnalyticsConfig.AppSettings.Set(GraphMetadataImportIntervalHours, string.Empty);
            AnalyticsConfig.AppSettings.Set(GraphTeamsImportIntervalHours, string.Empty);
            var cfg = new AppConfig();
            Assert.AreEqual(0, cfg.GraphMetadataImportIntervalHours, "High must run metadata/apps every cycle (legacy).");
            Assert.AreEqual(0, cfg.GraphTeamsImportIntervalHours, "High must run Teams every cycle (legacy).");
        }

        [TestMethod]
        public void BalancedPreset_DailyGatesNonFreshGraph()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "Balanced");
            AnalyticsConfig.AppSettings.Set(GraphMetadataImportIntervalHours, string.Empty);
            AnalyticsConfig.AppSettings.Set(GraphTeamsImportIntervalHours, string.Empty);
            var cfg = new AppConfig();
            Assert.AreEqual(24, cfg.GraphMetadataImportIntervalHours);
            Assert.AreEqual(24, cfg.GraphTeamsImportIntervalHours);
        }

        [TestMethod]
        public void GraphTeamsImportIntervalHours_ZeroAndExplicitHonoured()
        {
            AnalyticsConfig.AppSettings.Set(ImportAggressiveness, "Balanced");
            AnalyticsConfig.AppSettings.Set(GraphTeamsImportIntervalHours, "0");
            Assert.AreEqual(0, new AppConfig().GraphTeamsImportIntervalHours, "0 disables the Teams gate.");

            AnalyticsConfig.AppSettings.Set(GraphTeamsImportIntervalHours, "6");
            Assert.AreEqual(6, new AppConfig().GraphTeamsImportIntervalHours);
        }

        [TestMethod]
        public void ForceGraphMetadataImport_DefaultsFalse_ParsesTrue_IgnoresGarbage()
        {
            AnalyticsConfig.AppSettings.Set(ForceGraphMetadataImport, string.Empty);
            Assert.IsFalse(new AppConfig().ForceGraphMetadataImport);

            AnalyticsConfig.AppSettings.Set(ForceGraphMetadataImport, "true");
            Assert.IsTrue(new AppConfig().ForceGraphMetadataImport);

            AnalyticsConfig.AppSettings.Set(ForceGraphMetadataImport, "garbage");
            Assert.IsFalse(new AppConfig().ForceGraphMetadataImport, "Unparseable must not flip to true.");
        }
    }
}
