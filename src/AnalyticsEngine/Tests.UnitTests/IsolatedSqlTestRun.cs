using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Configuration;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;

namespace Tests.UnitTests
{
    [TestClass]
    public class IsolatedSqlTestRun
    {
        private static ScratchDatabase _analytics;
        private static ScratchDatabase _office;

        [AssemblyInitialize]
        public static void Initialize(TestContext context)
        {
            var runId = Environment.GetEnvironmentVariable("M365_TEST_SQL_RUN_ID");
            if (runId == null)
                return;
            if (!Guid.TryParseExact(runId, "N", out var id))
                throw new InvalidOperationException("Use Run-IsolatedSqlTests.ps1 to start an isolated SQL test run.");

            var analytics = ReadLocalDb(TestsAppConfig.SqlName, "UT_Run_" + id.ToString("N"));
            var office = ReadLocalDb("UnitTestingOffice365Services", "UT_Office_" + id.ToString("N"));
            try
            {
                _analytics = ScratchDatabase.CreateNamed(analytics).DisposeWithin(20);
                new DbMigrator(new Common.Entities.Migrations.Configuration
                {
                    TargetDatabase = new DbConnectionInfo(analytics.ConnectionString, "Microsoft.Data.SqlClient"),
                }).Update();

                // Disable AUTO_CLOSE and acquire ownership before creating the fake store's EF schema.
                _office = ScratchDatabase.CreateNamed(office).DisposeWithin(20);
                Database.SetInitializer<FakeOfficeServicesDB>(null);
                using (var fake = new FakeOfficeServicesDB())
                    _office.Execute(((IObjectContextAdapter)fake).ObjectContext.CreateDatabaseScript(), 180);

                context.WriteLine($"Isolated SQL catalogs: {analytics.InitialCatalog}, {office.InitialCatalog}");
            }
            catch
            {
                Cleanup();
                throw;
            }
        }

        [AssemblyCleanup]
        public static void Cleanup()
        {
            _office?.Dispose();
            _analytics?.Dispose();
        }

        private static SqlConnectionStringBuilder ReadLocalDb(string name, string expectedCatalog)
        {
            var configured = ConfigurationManager.ConnectionStrings[name];
            if (configured != null)
            {
                var builder = new SqlConnectionStringBuilder(configured.ConnectionString);
                if (IsOwnedLocalDb(builder, expectedCatalog))
                    return builder;
            }
            throw new InvalidOperationException(
                $"Isolated SQL test runs require '{name}' to use the throwaway catalog on an integrated-security LocalDB instance.");
        }

        private static bool IsOwnedLocalDb(SqlConnectionStringBuilder builder, string expectedCatalog) =>
            builder.DataSource.StartsWith(@"(localdb)\", StringComparison.OrdinalIgnoreCase) &&
            builder.IntegratedSecurity &&
            string.IsNullOrEmpty(builder.AttachDBFilename) &&
            string.IsNullOrEmpty(builder.FailoverPartner) &&
            string.Equals(builder.InitialCatalog, expectedCatalog, StringComparison.Ordinal);
    }
}
