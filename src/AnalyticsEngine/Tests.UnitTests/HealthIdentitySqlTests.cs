extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Models.Health;
using Common.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    [TestClass]
    public class HealthIdentitySqlTests
    {
        [TestMethod]
        public async Task IdentityHeadroom_UsesCurrentAllocationEvenAfterRollbackAndDelete_WithOnlyReadPermission()
        {
            using (var db = ScratchDatabase.Create("IdentityHealth"))
            using (var connection = db.OpenWithin(10))
            {
                var probe = new SqlHealthDataSource(new BorrowedConnectionFactory(connection));
                db.Execute(@"CREATE TABLE dbo.copilot_interactions (id int IDENTITY(1,1) PRIMARY KEY);
CREATE USER ContosoRuntimeReader WITHOUT LOGIN;
ALTER ROLE db_datareader ADD MEMBER ContosoRuntimeReader;");

                await ExecuteAsync(connection, "EXECUTE AS USER = 'ContosoRuntimeReader';");
                try
                {
                    await AssertCurrentUserAsync(connection, "ContosoRuntimeReader");
                    var fresh = await probe.ProbeDatabaseAsync();
                    Assert.IsTrue(fresh.Reachable, fresh.Error);
                    Assert.AreEqual(1, fresh.CopilotInteractionIdentity, "IDENT_CURRENT reports the seed before the first insert.");
                    Assert.AreEqual(int.MaxValue, fresh.CopilotInteractionIdentityMaximum, "A database that hasn't been upgraded still has the 32-bit limit.");
                }
                finally
                {
                    await ExecuteAsync(connection, "REVERT;");
                }

                db.Execute(@"INSERT dbo.copilot_interactions DEFAULT VALUES;
DBCC CHECKIDENT('dbo.copilot_interactions', RESEED, 1610612735) WITH NO_INFOMSGS;
BEGIN TRANSACTION;
INSERT dbo.copilot_interactions DEFAULT VALUES;
ROLLBACK TRANSACTION;
DELETE FROM dbo.copilot_interactions;");

                await ExecuteAsync(connection, "EXECUTE AS USER = 'ContosoRuntimeReader';");
                try
                {
                    var consumed = await probe.ProbeDatabaseAsync();
                    Assert.IsTrue(consumed.Reachable, consumed.Error);
                    Assert.AreEqual(1610612736, consumed.CopilotInteractionIdentity, "Neither rollback nor deleting retained rows returns IDs.");
                }
                finally
                {
                    await ExecuteAsync(connection, "REVERT;");
                }
            }
        }

        [TestMethod]
        public async Task IdentityHeadroom_ReportsLastAllocationWhenTheNextInsertOverflows()
        {
            using (var db = ScratchDatabase.Create("IdentityHealth"))
            using (var connection = db.OpenWithin(10))
            {
                db.Execute(@"CREATE TABLE dbo.copilot_interactions (id int IDENTITY(1,1) PRIMARY KEY);
CREATE USER ContosoRuntimeReader WITHOUT LOGIN;
ALTER ROLE db_datareader ADD MEMBER ContosoRuntimeReader;
INSERT dbo.copilot_interactions DEFAULT VALUES;
DBCC CHECKIDENT('dbo.copilot_interactions', RESEED, 2147483646) WITH NO_INFOMSGS;
INSERT dbo.copilot_interactions DEFAULT VALUES;");

                var error = await Assert.ThrowsExactlyAsync<SqlException>(
                    () => ExecuteAsync(connection, "INSERT dbo.copilot_interactions DEFAULT VALUES;"));
                Assert.AreEqual(8115, error.Number);

                await ExecuteAsync(connection, "EXECUTE AS USER = 'ContosoRuntimeReader';");
                try
                {
                    var result = await new SqlHealthDataSource(new BorrowedConnectionFactory(connection)).ProbeDatabaseAsync();

                    Assert.IsTrue(result.Reachable, result.Error);
                    Assert.AreEqual(int.MaxValue, result.CopilotInteractionIdentity);
                    Assert.AreEqual(int.MaxValue, result.CopilotInteractionIdentityMaximum);

                    // The upgrade that widens the column is what gives the room back; no ID is changed.
                    await ExecuteAsync(connection, "REVERT;");
                    db.Execute(@"DECLARE @key sysname = (SELECT name FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.copilot_interactions'));
EXEC(N'ALTER TABLE dbo.copilot_interactions DROP CONSTRAINT ' + @key + N';
ALTER TABLE dbo.copilot_interactions ALTER COLUMN id bigint NOT NULL;
ALTER TABLE dbo.copilot_interactions ADD PRIMARY KEY (id);');
INSERT dbo.copilot_interactions DEFAULT VALUES;");
                    await ExecuteAsync(connection, "EXECUTE AS USER = 'ContosoRuntimeReader';");
                    var widened = await new SqlHealthDataSource(new BorrowedConnectionFactory(connection)).ProbeDatabaseAsync();

                    Assert.IsTrue(widened.Reachable, widened.Error);
                    Assert.AreEqual(int.MaxValue + 1L, widened.CopilotInteractionIdentity);
                    Assert.AreEqual(long.MaxValue, widened.CopilotInteractionIdentityMaximum);
                }
                finally
                {
                    await ExecuteAsync(connection, "REVERT;");
                }
            }
        }

        [TestMethod]
        public async Task IdentityHeadroom_IsUnknownForMissingHiddenOrIncompatibleIdentity()
        {
            using (var db = ScratchDatabase.Create("IdentityHealth"))
            using (var connection = db.OpenWithin(10))
            {
                // An empty database can trigger EF's create-if-not-exists initializer.
                db.Execute("CREATE TABLE dbo.users (id int PRIMARY KEY);");
                var probe = new SqlHealthDataSource(new BorrowedConnectionFactory(connection));
                await AssertUnknownAsync(probe, "missing table");

                db.Execute(@"CREATE TABLE dbo.copilot_interactions (id int IDENTITY(1,1) PRIMARY KEY);
CREATE USER ContosoNoAccess WITHOUT LOGIN;");
                await ExecuteAsync(connection, "EXECUTE AS USER = 'ContosoNoAccess';");
                try
                {
                    await AssertCurrentUserAsync(connection, "ContosoNoAccess");
                    await AssertUnknownAsync(probe, "hidden identity metadata");
                }
                finally
                {
                    await ExecuteAsync(connection, "REVERT;");
                }

                db.Execute("DBCC CHECKIDENT('dbo.copilot_interactions', RESEED, -2147483648) WITH NO_INFOMSGS;");
                await AssertUnknownAsync(probe, "negative reseed");

                db.Execute("DROP TABLE dbo.copilot_interactions; CREATE TABLE dbo.copilot_interactions (id decimal(19,0) IDENTITY(1,1) PRIMARY KEY);");
                await AssertUnknownAsync(probe, "an identity type this product never creates");
            }
        }

        private static async Task AssertUnknownAsync(SqlHealthDataSource probe, string scenario)
        {
            var result = await probe.ProbeDatabaseAsync();
            Assert.IsTrue(result.Reachable, result.Error);
            Assert.IsNull(result.CopilotInteractionIdentity, $"Expected no measured value for {scenario}.");
        }

        private static async Task AssertCurrentUserAsync(SqlConnection connection, string expectedUser)
        {
            using (var command = new SqlCommand("SELECT USER_NAME();", connection))
                Assert.AreEqual(expectedUser, await command.ExecuteScalarAsync());
        }

        private static async Task ExecuteAsync(SqlConnection connection, string sql)
        {
            using (var command = new SqlCommand(sql, connection))
                await command.ExecuteNonQueryAsync();
        }

        private sealed class BorrowedConnectionFactory : IAnalyticsDbContextFactory
        {
            private readonly SqlConnection _connection;

            public BorrowedConnectionFactory(SqlConnection connection) => _connection = connection;

            public AnalyticsEntitiesContext Create() => new AnalyticsEntitiesContext(_connection, contextOwnsConnection: false);
        }
    }
}
