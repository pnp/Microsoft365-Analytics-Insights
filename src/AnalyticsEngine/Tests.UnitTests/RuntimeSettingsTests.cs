using Azure.Messaging.ServiceBus;
using Common.Entities;
using Common.Entities.Config;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Specialized;
using System.Configuration;

namespace Tests.UnitTests
{
    [TestClass]
    public class RuntimeSettingsTests
    {
        [TestMethod]
        public void GroupedSettings_ReplaceCredentialSetsWithoutInheritingUnrelatedKeys()
        {
            var values = new NameValueCollection
            {
                ["ClientID"] = "old", ["ClientSecret"] = "old credential", ["TenantGUID"] = "old tenant",
                ["KeyVaultUrl"] = "old vault", ["AADInstance"] = "authority", ["TenantDomain"] = "domain",
                ["UseClientCertificate"] = "true", ["CognitiveEndpoint"] = "old service", ["CognitiveKey"] = "old key",
                ["AppInsightsConnectionString"] = "channel", ["WebAppURL"] = "portal"
            };
            var settings = new RuntimeSettings(values);
            Assert.AreEqual("old", settings.Read(RuntimeSettings.ClientId));
            Assert.AreEqual("old credential", settings.Read(RuntimeSettings.ClientSecret));
            Assert.AreEqual("old tenant", settings.Read(RuntimeSettings.TenantId));
            Assert.AreEqual("old vault", settings.Read(RuntimeSettings.KeyVaultUrl));
            Assert.AreEqual("old key", settings.Read(RuntimeSettings.CognitiveKey));
            Assert.AreEqual("channel", settings.Read(RuntimeSettings.AppInsights));
            Assert.AreEqual("portal", settings.Read(RuntimeSettings.WebAppUrl));
            Assert.AreEqual("authority", settings.AadInstance);

            values["Identity_ClientId"] = "new";
            values["Identity_TenantId"] = "new tenant";
            values["Resources_CognitiveEndpoint"] = "new service";
            values["Resources_WebAppUrl"] = "new portal";
            Assert.AreEqual("new", settings.Read(RuntimeSettings.ClientId));
            Assert.AreEqual("new tenant", settings.Read(RuntimeSettings.TenantId));
            Assert.IsNull(settings.Read(RuntimeSettings.ClientSecret));
            Assert.AreEqual("new service", settings.Read(RuntimeSettings.CognitiveEndpoint));
            Assert.IsNull(settings.Read(RuntimeSettings.CognitiveKey));
            Assert.AreEqual("new portal", settings.Read(RuntimeSettings.WebAppUrl));
            Assert.AreEqual("domain", settings.TenantDomain);
            Assert.AreEqual("true", settings.UseClientCertificate);
            values["Identity_ClientSecret"] = "replacement";
            values["Resources_CognitiveEndpoint"] = "";
            Assert.AreEqual("replacement", settings.Read(RuntimeSettings.ClientSecret));
            Assert.AreEqual("", settings.Read(RuntimeSettings.CognitiveEndpoint));
        }

        [TestMethod]
        public void ConnectionSelection_PreservesSqlAndStorageAliasesAndExplicitDisables()
        {
            var values = new NameValueCollection
            {
                ["SPOInsightsEntities"] = "legacy", ["AzureWebJobsDashboard"] = "dashboard",
                ["ServiceBus"] = "legacy queue"
            };
            AppConnectionStrings Read() => new AppConnectionStrings(values.Get);
            Assert.AreEqual("legacy", Read().SQL);
            Assert.AreEqual("dashboard", Read().StorageConnectionString);
            Assert.AreEqual("legacy queue", Read().ServiceBusConnectionString);
            values["AzureWebJobsStorage"] = "host";
            Assert.AreEqual("host", Read().StorageConnectionString);
            values["Storage"] = "state";
            Assert.AreEqual("state", Read().StorageConnectionString);
            values["Storage"] = "";
            Assert.AreEqual("", Read().StorageConnectionString);
            values["Resources_Storage"] = "UseDevelopmentStorage=true";
            values["Resources_AnalyticsDatabase"] = "grouped";
            values["Resources_ServiceBus"] = "Endpoint=sb://contoso.servicebus.windows.net/;EntityPath=graphcalls";
            Assert.AreEqual("grouped", Read().SQL);
            Assert.AreEqual("UseDevelopmentStorage=true", Read().StorageConnectionString);
            var queue = ServiceBusConnectionStringProperties.Parse(Read().ServiceBusConnectionString);
            Assert.AreEqual("contoso.servicebus.windows.net", queue.FullyQualifiedNamespace);
            Assert.AreEqual("graphcalls", queue.EntityPath);
            values["Resources_ServiceBus"] = "";
            values["Resources_AnalyticsDatabase"] = " ";
            Assert.AreEqual("", Read().ServiceBusConnectionString);
            Assert.AreEqual("legacy", Read().SQL);
            values.Remove("SPOInsightsEntities");
            Assert.ThrowsException<ConfigurationErrorsException>(() => Read());
        }

        [TestMethod]
        public void DefaultEfContextAndImporter_UseTheSameConfiguredDatabase()
        {
            var config = new TestsAppConfig();
            var expected = new SqlConnectionStringBuilder(config.ConnectionStrings.SQL);
            using (var context = new AnalyticsEntitiesContext())
            {
                var actual = new SqlConnectionStringBuilder(context.Database.Connection.ConnectionString);
                Assert.AreEqual(expected.DataSource, actual.DataSource);
                Assert.AreEqual(expected.InitialCatalog, actual.InitialCatalog);
                Assert.IsInstanceOfType(context.Database.Connection, typeof(SqlConnection));
            }
        }
    }
}
