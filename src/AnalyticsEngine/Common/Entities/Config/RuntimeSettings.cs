using System.Collections.Generic;
using System.Collections.Specialized;
using System.Configuration;

namespace Common.Entities.Config
{
    /// <summary>
    /// App Service and .NET Framework share flat names. Keep the installer and consumers on
    /// one mapping for at least two stable releases after grouped settings ship (#154).
    /// </summary>
    public sealed class RuntimeSettings
    {
        public const string LegacyMirrors = "RuntimeConfig_LegacyMirrors";
        public static readonly Setting ClientId = new Setting("Identity_ClientId", "ClientID");
        public static readonly Setting ClientSecret = new Setting("Identity_ClientSecret", "ClientSecret");
        public static readonly Setting TenantId = new Setting("Identity_TenantId", "TenantGUID");
        public static readonly Setting KeyVaultUrl = new Setting("Resources_KeyVaultUrl", "KeyVaultURL");
        public static readonly Setting WebAppUrl = new Setting("Resources_WebAppUrl", "WebAppURL");
        public static readonly Setting AppInsights = new Setting("Resources_AppInsightsConnectionString", "AppInsightsConnectionString");
        public static readonly Setting CognitiveEndpoint = new Setting("Resources_CognitiveEndpoint", "CognitiveEndpoint");
        public static readonly Setting CognitiveKey = new Setting("Resources_CognitiveKey", "CognitiveKey");

        public sealed class Setting
        {
            public string Name { get; }
            public string LegacyName { get; }

            internal Setting(string name, string legacyName)
            {
                Name = name;
                LegacyName = legacyName;
            }

            public void Write(IDictionary<string, string> settings, string value)
            {
                settings.Add(Name, value);
                settings.Add(LegacyName, value);
            }
        }

        private readonly NameValueCollection _settings;
        public static RuntimeSettings Current => new RuntimeSettings(ConfigurationManager.AppSettings);

        internal RuntimeSettings(NameValueCollection settings)
        {
            _settings = settings;
        }

        // An older installer refreshes only the old names and preserves unfamiliar keys.
        // On dual-written sites those copies must not mask a rotation or a deliberate clear.
        internal bool UseLegacyMirrors => bool.TryParse(_settings[LegacyMirrors], out var enabled) && enabled;

        public string Read(Setting setting)
        {
            // Migrate credential sets together. An absent key can mean "use RBAC", not
            // "send a previous deployment's key to the new endpoint".
            var legacy = UseLegacyMirrors;
            bool Present(Setting key) => _settings[legacy ? key.LegacyName : key.Name] != null;
            bool preferredPresent;
            if (setting == ClientId || setting == ClientSecret || setting == TenantId)
                preferredPresent = Present(ClientId) || Present(ClientSecret) || Present(TenantId);
            else if (setting == CognitiveEndpoint || setting == CognitiveKey)
                preferredPresent = Present(CognitiveEndpoint) || Present(CognitiveKey);
            else
                preferredPresent = Present(setting);
            if (!preferredPresent) legacy = !legacy;
            return _settings[legacy ? setting.LegacyName : setting.Name];
        }

        // These remain operator-owned. Do not manufacture a second copy on upgrade.
        internal string TenantDomain => _settings["Identity_TenantDomain"] ?? _settings["TenantDomain"];
        internal string AadInstance => _settings["Identity_AadInstance"] ?? _settings["AADInstance"];
        internal string UseClientCertificate => _settings["Identity_UseClientCertificate"] ?? _settings["UseClientCertificate"];
        internal string AppInsightsContainerName => _settings["Resources_AppInsightsContainerName"] ?? _settings["AppInsightsContainerName"];
    }
}
