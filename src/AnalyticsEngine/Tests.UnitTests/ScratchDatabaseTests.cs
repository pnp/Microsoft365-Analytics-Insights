using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

namespace Tests.UnitTests
{
    [TestClass]
    public class ScratchDatabaseTests
    {
        /// <summary>
        /// LocalDB creates every database with AUTO_CLOSE ON, so without the option set a fixture's database shuts down
        /// between connections - see <see cref="ScratchDatabase.CreateDatabaseSql"/>.
        /// </summary>
        [TestMethod]
        public void ScratchDatabase_IsCreatedWithAutoCloseOff()
        {
            using (var db = ScratchDatabase.Create("AutoClose"))
            {
                Assert.IsFalse((bool)db.Scalar("SELECT is_auto_close_on FROM sys.databases WHERE database_id = DB_ID();"),
                    "A fixture's database must stay open between connections, as a production database does.");
            }
        }

        [TestMethod]
        public void NamedRunCatalogs_KeepTheirOwnDataAndNeverDropAnExistingCatalog()
        {
            var connection = new SqlConnectionStringBuilder(LocalDbTestSql.LocalDbConnectionStringOrInconclusive())
            {
                InitialCatalog = $"UT_Run_{Guid.NewGuid():N}"
            };
            using (var first = ScratchDatabase.CreateNamed(connection))
            {
                first.Execute("CREATE TABLE dbo.synthetic_marker (value int); INSERT dbo.synthetic_marker VALUES (1);");
                var collision = Assert.ThrowsException<SqlException>(() => ScratchDatabase.CreateNamed(connection));
                Assert.AreEqual(1801, collision.Number, "SQL Server must report that the catalog already exists.");
                Assert.AreEqual(1, first.Scalar("SELECT value FROM dbo.synthetic_marker;"),
                    "A name collision must not give the new run ownership of an existing database.");

                connection.InitialCatalog = $"UT_Run_{Guid.NewGuid():N}";
                using (var second = ScratchDatabase.CreateNamed(connection))
                {
                    Assert.IsFalse((bool)second.Scalar("SELECT is_auto_close_on FROM sys.databases WHERE database_id = DB_ID();"));
                    Assert.IsNull(second.Scalar("SELECT OBJECT_ID(N'dbo.synthetic_marker');"));
                }
                Assert.IsNull(first.Scalar($"SELECT DB_ID(N'{connection.InitialCatalog}');"));
                Assert.AreEqual(1, first.Scalar("SELECT value FROM dbo.synthetic_marker;"),
                    "Disposing the second run must not affect the first run's database.");
            }
        }
    }
}
