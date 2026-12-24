using Microsoft.Data.SqlClient;
using System.Threading;
using Tests.FakeDataGen.Demo;

namespace Tests.UnitTests
{
    internal static class DemoSqlTestDatabase
    {
        private static string DataSource =>
            new SqlConnectionStringBuilder(LocalDbTestSql.LocalDbConnectionStringOrInconclusive()).DataSource;

        internal static SqlDemoDatabase Create(DemoOptions options) =>
            new SqlDemoDatabase(options, CancellationToken.None, DataSource);

        internal static string ConnectionString(string database) =>
            SqlDemoDatabase.LocalConnection(database, DataSource);
    }
}
