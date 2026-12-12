using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    /// <summary>The isolated synthetic LocalDB database the test configuration names, for tests that need a real SQL Server.</summary>
    internal static class LocalDbTestSql
    {
        /// <summary>The test configuration's connection string. A test is inconclusive, never run elsewhere, when it does
        /// not name a LocalDB database.</summary>
        internal static string LocalDbConnectionStringOrInconclusive()
        {
            // net10: the test configuration is appsettings.json, user secrets and the environment, read through AnalyticsConfig.
            // ConfigurationManager still compiles here, reads nothing, and would turn every caller into a silent Inconclusive.
            var connection = Common.Entities.Config.AnalyticsConfig.ConnectionStrings["SPOInsightsEntities"]?.ConnectionString;
            if (connection == null || new SqlConnectionStringBuilder(connection).DataSource.IndexOf("(localdb)", StringComparison.OrdinalIgnoreCase) < 0)
                Assert.Inconclusive("An isolated synthetic LocalDB test database is required.");
            return connection;
        }

        /// <summary>
        /// A real SqlException with <paramref name="number"/>: it has no public constructor. It is raised in master, so it
        /// never depends on the test catalogue existing yet, and any other error, such as 4060 for a catalogue not created
        /// yet or a LocalDB instance still starting, fails here instead of standing in for the one asked for.
        /// </summary>
        internal static async Task<SqlException> SqlErrorAsync(int number)
        {
            var connection = new SqlConnectionStringBuilder(LocalDbConnectionStringOrInconclusive()) { InitialCatalog = "master" };
            if (connection.ConnectTimeout < 60) connection.ConnectTimeout = 60;
            try
            {
                using (var sql = new SqlConnection(connection.ConnectionString))
                using (var command = new SqlCommand($"THROW {number}, N'synthetic', 1;", sql))
                {
                    await sql.OpenAsync();
                    await command.ExecuteNonQueryAsync();
                }
            }
            catch (SqlException ex) when (ex.Number == number)
            {
                return ex;
            }
            throw new AssertFailedException("THROW did not throw.");
        }
    }
}
