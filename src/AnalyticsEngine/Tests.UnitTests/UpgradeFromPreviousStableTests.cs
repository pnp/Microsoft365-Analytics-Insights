using App.ControlPanel.Engine;
using App.ControlPanel.Engine.Models;
using Azure.Core;
using Azure.Identity;
using DataUtils.Sql;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Migrations;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MigrationConfiguration = Common.Entities.Migrations.Configuration;

namespace Tests.UnitTests
{
    /// <summary>
    /// The release gate for schema changes: every migration since the previous published stable release, applied to a
    /// database at that release's schema with rows in every table, for every way the installer's account can reach it.
    ///
    /// It signs in with SQL or with Entra ID, and each takes its own path through <see cref="AzureSqlTokenAuth"/>. Either
    /// way it can be dbo, as the server's administrator is, or only a member of db_owner. Those differ too: conversation_content
    /// DENYs its data to public, which binds a db_owner member and exempts only dbo, so a migration can take a different path
    /// for each. Build 1875 was only ever upgraded as dbo, and failed for a db_owner member.
    ///
    /// LocalDB has no Entra sign-in, and can't stand in for Azure SQL anyway: changing a column's type in a compressed table
    /// is metadata-only on SQL Server but needed SELECT and UPDATE on Azure SQL. A release therefore also needs every run of
    /// <see cref="OnAzureSql_EveryMigrationApplies"/>.
    ///
    /// NO CUSTOMER DATA - every value is generated (Contoso, zeroed GUIDs).
    /// </summary>
    [TestClass]
    public class UpgradeFromPreviousStableTests
    {
        /// <summary>
        /// The newest migration in the previous published stable release (build 1876). Update it once a stable release is
        /// published. Until then the test starts from an older release, so it still covers every newer migration.
        /// </summary>
        private const string PreviousStableMigrationId = "202612221200001_WidenCopilotInteractionIds";

        [DataTestMethod]
        [DataRow("DBO")]
        [DataRow("DB_OWNER")]
        public void SignedInWithSql_EveryMigrationApplies_WithRowsInEveryTable_AndBothRoutesAgree(string account)
        {
            var login = "UT_installer_" + Guid.NewGuid().ToString("N");
            var password = "Aa1!" + Guid.NewGuid().ToString("N");
            using (var installer = PreviousStable("StableByInstaller"))
            using (var manual = PreviousStable("StableByHand"))
            {
                installer.Execute($"CREATE LOGIN {login} WITH PASSWORD = '{password}', CHECK_POLICY = OFF;");
                try
                {
                    string SignIn(ScratchDatabase db)
                    {
                        db.Execute(account == "DBO"
                            ? $"DECLARE @sql nvarchar(max) = N'ALTER AUTHORIZATION ON DATABASE::' + QUOTENAME(DB_NAME()) + N' TO {login};'; EXEC (@sql);"
                            : $"CREATE USER {login} FOR LOGIN {login}; ALTER ROLE db_owner ADD MEMBER {login};");
                        // Unpooled, so that no session is left to stop the login from being dropped.
                        return new SqlConnectionStringBuilder(db.ConnectionString) { IntegratedSecurity = false, UserID = login, Password = password, Pooling = false }.ConnectionString;
                    }

                    var byInstaller = SignIn(installer);
                    var byHand = SignIn(manual);
                    UpgradeWithTheInstaller(byInstaller, account);
                    UpgradeWithTheManualScripts(byHand, account);
                    foreach (var upgraded in new[] { installer, manual })
                        Assert.AreEqual(false, upgraded.Scalar("SELECT cleanup_enabled FROM dbo.database_maintenance WHERE id = 1"),
                            "Neither upgrade path may opt an existing database into history deletion.");
                    AssertSame(Schema(byInstaller), Schema(byHand), "The manual scripts and the installer build different schemas.");
                }
                finally
                {
                    // A login that still owns a database can't be dropped.
                    foreach (var db in new[] { installer, manual })
                        db.Execute("DECLARE @sql nvarchar(max) = N'ALTER AUTHORIZATION ON DATABASE::' + QUOTENAME(DB_NAME()) + N' TO ' + QUOTENAME(SUSER_SNAME(0x01)) + N';'; EXEC (@sql);");
                    installer.Execute($"DROP LOGIN {login};");
                }
            }
        }

        /// <summary>
        /// The same upgrade on Azure SQL, on disposable databases: one for each sign-in, route and kind of account, each named
        /// by the connection string in an environment variable. INSTALLER and MANUAL start from the previous stable release's
        /// schema. RESUME is the installer finishing an upgrade that stopped part-way.
        /// <para>
        /// The SQL ones carry a user id and password. The Entra ones carry no credentials, and use the Azure CLI's sign-in.
        /// Where that is the server's Entra administrator, which is always dbo, UPGRADE_TEST_ENTRA_USER names the database
        /// user that the DB_OWNER runs switch to.
        /// </para>
        /// </summary>
        [DataTestMethod]
        [DataRow("ENTRA", "INSTALLER", "DBO")]
        [DataRow("ENTRA", "INSTALLER", "DB_OWNER")]
        [DataRow("ENTRA", "MANUAL", "DBO")]
        [DataRow("ENTRA", "MANUAL", "DB_OWNER")]
        [DataRow("ENTRA", "RESUME", "DBO")]
        [DataRow("ENTRA", "RESUME", "DB_OWNER")]
        [DataRow("SQL", "INSTALLER", "DBO")]
        [DataRow("SQL", "INSTALLER", "DB_OWNER")]
        [DataRow("SQL", "MANUAL", "DBO")]
        [DataRow("SQL", "MANUAL", "DB_OWNER")]
        [DataRow("SQL", "RESUME", "DBO")]
        [DataRow("SQL", "RESUME", "DB_OWNER")]
        public void OnAzureSql_EveryMigrationApplies(string signIn, string route, string account)
        {
            var variable = $"UPGRADE_TEST_{signIn}_{route}_{account}";
            var connectionString = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(connectionString)) Assert.Inconclusive($"{variable} is not set. A release with migrations needs this run.");
            Assert.IsTrue(AzureSqlTokenAuth.IsAzureSqlDataSource(new SqlConnectionStringBuilder(connectionString).DataSource), $"{variable} is not on Azure SQL.");
            Assert.AreEqual(signIn == "ENTRA", AzureSqlTokenAuth.NeedsAccessToken(connectionString), $"{variable} signs in the other way.");

            var user = signIn == "ENTRA" && account == "DB_OWNER" ? Environment.GetEnvironmentVariable("UPGRADE_TEST_ENTRA_USER") : null;
            if (signIn == "ENTRA") AzureSqlTokenAuth.SetCredential(new CachedCliCredential());
            try
            {
                if (route == "MANUAL") UpgradeWithTheManualScripts(connectionString, account, user);
                else UpgradeWithTheInstaller(connectionString, account, user, resume: route == "RESUME");
            }
            finally
            {
                AzureSqlTokenAuth.ResetCredential();
            }
        }

        #region The two routes

        private static void UpgradeWithTheInstaller(string connectionString, string account, string user = null, bool resume = false)
        {
            AssertRunsAs(connectionString, account, user);
            var pending = Pending(connectionString, resume);
            var rows = Rows(connectionString);
            // WidenCopilotInteractionIds keeps its progress here, and drops it when it finishes.
            if (resume) rows.RemoveAll(t => t.Table == "[dbo].[copilot_interaction_id_upgrade]");
            var output = InitDb(connectionString, user);
            foreach (var line in output.Where(l => l.Contains("MigrationOutcome"))) Console.WriteLine(line);
            foreach (var migration in pending)
                Assert.IsTrue(output.Any(l => l.Contains(migration)), $"The installer never reported {migration}:\n" + string.Join("\n", output));
            AssertUpgraded(connectionString, rows);

            var schema = Schema(connectionString);
            InitDb(connectionString, user);
            AssertUpgraded(connectionString, rows);
            AssertSame(schema, Schema(connectionString), "Running the upgrade again changed the schema.");
        }

        private static void UpgradeWithTheManualScripts(string connectionString, string account, string user = null)
        {
            AssertRunsAs(connectionString, account, user);
            var pending = Pending(connectionString);
            var rows = Rows(connectionString);
            foreach (var migration in pending)
            {
                var elapsed = Stopwatch.StartNew();
                RunManualScript(connectionString, user, migration);
                Console.WriteLine($"{migration}.manual.sql: {elapsed.Elapsed.TotalSeconds:F0} s");
                Assert.AreEqual(migration, Applied(connectionString).Last(), $"{migration}.manual.sql did not record itself.");
            }
            AssertUpgraded(connectionString, rows);

            var schema = Schema(connectionString);
            foreach (var migration in pending) RunManualScript(connectionString, user, migration);
            AssertSame(schema, Schema(connectionString), "Running the manual scripts again changed the schema.");

            // The installer runs its upgrade even when a DBA has already applied the scripts.
            InitDb(connectionString, user);
            AssertUpgraded(connectionString, rows);
        }

        private static List<string> InitDb(string connectionString, string user)
        {
            var output = new List<string>();
            int exitCode;
            using (user == null ? null : new RunsAs(connectionString, user))
                exitCode = InitDbCommand.Run(new DatabaseUpgradeInfo { ConnectionString = Unpooled(connectionString) }.ToBase64(), (line, isError) => output.Add(line));
            Assert.AreEqual(0, exitCode, "The installer's upgrade failed:\n" + string.Join("\n", output));
            return output;
        }

        /// <summary>Runs a shipped script as sqlcmd does: QUOTED_IDENTIFIER off, batch by batch, on one connection.</summary>
        private static void RunManualScript(string connectionString, string user, string migration)
        {
            var script = File.ReadAllText(Path.Combine(MigrationsDirectory(), migration + ".manual.sql"));
            using (var connection = OwnConnection(connectionString))
            {
                connection.Open();
                Execute(connection, "SET QUOTED_IDENTIFIER OFF; " + ExecuteAs(user));
                foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline).Where(b => !string.IsNullOrWhiteSpace(b)))
                    try
                    {
                        Execute(connection, batch);
                    }
                    catch (SqlException ex)
                    {
                        Assert.Fail($"{migration}.manual.sql failed with SQL error {ex.Number}: {ex.Message}");
                    }
            }
        }

        private static string ExecuteAs(string user) => user == null ? string.Empty : $"EXECUTE AS USER = N'{user.Replace("'", "''")}'; ";

        /// <summary>dbo is exempt from every DENY, so an upgrade that ran as dbo proves nothing about other accounts.</summary>
        private static void AssertRunsAs(string connectionString, string account, string user)
        {
            var actual = Query(connectionString, "SELECT USER_NAME(), IS_ROLEMEMBER(N'db_owner');", r => (Name: r.GetString(0), IsOwner: r.GetInt32(1)), user).Single();
            Assert.AreEqual(account == "DBO", actual.Name == "dbo", $"This run is for {account}, but its account is {(actual.Name == "dbo" ? "" : "not ")}dbo.");
            Assert.AreEqual(1, actual.IsOwner, "The account is not a member of db_owner.");
        }

        private static string MigrationsDirectory()
        {
            for (var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); directory != null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "Common", "Entities", "Migrations");
                if (Directory.Exists(candidate)) return candidate;
            }
            throw new DirectoryNotFoundException("The migrations were not found above the test assembly.");
        }

        /// <summary>
        /// Entity Framework opens its own connections, so this switches each of them to <paramref name="user"/> before its
        /// first command. The connections must not be pooled: a pooled one can't be reset while it impersonates.
        /// </summary>
        private sealed class RunsAs : DbCommandInterceptor, IDisposable
        {
            private readonly string _catalog;
            private readonly string _user;

            public RunsAs(string connectionString, string user)
            {
                _catalog = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
                _user = user;
                DbInterception.Add(this);
            }

            public override void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> context) => Switch(command);
            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> context) => Switch(command);
            public override void ScalarExecuting(DbCommand command, DbCommandInterceptionContext<object> context) => Switch(command);

            private void Switch(DbCommand command)
            {
                if (!(command.Connection is SqlConnection connection) || connection.Database != _catalog) return;
                // No parameters: with one, the switch would end with the sp_executesql call that carries it.
                using (var change = new SqlCommand($"IF USER_NAME() = N'dbo' {ExecuteAs(_user)}SELECT USER_NAME();", connection, (SqlTransaction)command.Transaction))
                    Assert.AreEqual(_user, change.ExecuteScalar());
            }

            public void Dispose() => DbInterception.Remove(this);
        }

        /// <summary>The Azure CLI's token, kept until it nears expiry. AzureCliCredential itself starts az for every connection.</summary>
        private sealed class CachedCliCredential : TokenCredential
        {
            private readonly AzureCliCredential _cli = new AzureCliCredential(new AzureCliCredentialOptions { ProcessTimeout = TimeSpan.FromMinutes(1) });
            private AccessToken _token;

            public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            {
                lock (_cli)
                {
                    if (_token.ExpiresOn < DateTimeOffset.UtcNow.AddMinutes(5)) _token = _cli.GetToken(requestContext, cancellationToken);
                    return _token;
                }
            }

            public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
                new ValueTask<AccessToken>(GetToken(requestContext, cancellationToken));
        }
        #endregion

        #region What the upgrade has to keep

        private static void AssertUpgraded(string connectionString, List<TableRows> before)
        {
            Assert.AreEqual(Migrator(connectionString).GetLocalMigrations().Last(), Applied(connectionString).Last(), "The newest migration is not recorded.");
            var changed = before.Where(t => Fingerprint(connectionString, t.Table, t.Columns) != t.Fingerprint).Select(t => t.Table).ToList();
            Assert.AreEqual(0, changed.Count, "The upgrade changed the rows of " + string.Join(", ", changed));
        }

        private sealed class TableRows
        {
            public string Table;
            public List<string> Columns;
            public string Fingerprint;
        }

        /// <summary>Every table, and a fingerprint of its rows in the columns it has before the upgrade.</summary>
        private static List<TableRows> Rows(string connectionString) => Query(connectionString, @"
SELECT QUOTENAME(SCHEMA_NAME(t.schema_id)) + N'.' + QUOTENAME(t.name), QUOTENAME(c.name) FROM sys.tables t JOIN sys.columns c ON c.object_id = t.object_id
WHERE t.is_ms_shipped = 0 AND t.name <> N'__MigrationHistory' AND TYPE_NAME(c.system_type_id) <> N'timestamp' ORDER BY 1, c.column_id;", r => (Table: r.GetString(0), Column: r.GetString(1)))
            .GroupBy(c => c.Table).Select(g => g.ToList()).Select(g => new TableRows
            {
                Table = g[0].Table,
                Columns = g.Select(c => c.Column).ToList(),
                Fingerprint = Fingerprint(connectionString, g[0].Table, g.Select(c => c.Column).ToList())
            }).ToList();

        // Through JSON, so that an ID which only changes from int to bigint counts as unchanged.
        private static string Fingerprint(string connectionString, string table, List<string> columns) => Query(connectionString,
            $"SELECT CONCAT(COUNT_BIG(*), N':', CHECKSUM_AGG(BINARY_CHECKSUM(HASHBYTES('SHA2_256', x.j)))) FROM {table} t CROSS APPLY (SELECT (SELECT " +
            string.Join(", ", columns.Select((c, i) => $"t.{c} AS c{i}")) + " FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER) j) x;", r => r.GetString(0)).Single();

        /// <summary>One line for each column, index, key, constraint, module and permission. Names SQL Server made up are left out.</summary>
        private static List<string> Schema(string connectionString) => Query(connectionString, @"
SELECT CONCAT(N'column ', ISNULL(SCHEMA_NAME(o.schema_id), N'type'), N'.', ISNULL(y.name, o.name), N'.', c.name, N' ', TYPE_NAME(c.user_type_id), N'(', c.max_length, N',', c.precision, N',', c.scale, N') null=', c.is_nullable, N' identity=', c.is_identity,
 N' collation=', c.collation_name COLLATE DATABASE_DEFAULT, N' computed=', m.definition, N' default=', d.definition) COLLATE DATABASE_DEFAULT line
FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id AND o.type IN ('U', 'V', 'TT') LEFT JOIN sys.table_types y ON y.type_table_object_id = o.object_id
LEFT JOIN sys.computed_columns m ON m.object_id = c.object_id AND m.column_id = c.column_id LEFT JOIN sys.default_constraints d ON d.object_id = c.default_object_id
WHERE o.is_ms_shipped = 0 OR y.name IS NOT NULL
UNION ALL SELECT CONCAT(N'index ', ISNULL(y.name, o.name), N'.', CASE WHEN k.is_system_named = 1 OR y.name IS NOT NULL THEN N'' ELSE i.name END, N' ', i.type_desc COLLATE DATABASE_DEFAULT, N' unique=', i.is_unique, N' pk=', i.is_primary_key, N' disabled=', i.is_disabled,
 N' fill=', i.fill_factor, N' where=', i.filter_definition, N' compression=', (SELECT MAX(p.data_compression_desc COLLATE DATABASE_DEFAULT) FROM sys.partitions p WHERE p.object_id = i.object_id AND p.index_id = i.index_id),
 (SELECT CONCAT(N' ', COL_NAME(ic.object_id, ic.column_id), N':', ic.key_ordinal, ic.is_descending_key, ic.is_included_column) FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id
  ORDER BY ic.is_included_column, ic.key_ordinal, COL_NAME(ic.object_id, ic.column_id) FOR XML PATH(N'')))
FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id AND o.type IN ('U', 'V', 'TT') LEFT JOIN sys.table_types y ON y.type_table_object_id = o.object_id
LEFT JOIN sys.key_constraints k ON k.parent_object_id = i.object_id AND k.unique_index_id = i.index_id WHERE o.is_ms_shipped = 0 OR y.name IS NOT NULL
UNION ALL SELECT CONCAT(N'key ', OBJECT_NAME(f.parent_object_id), N'.', CASE WHEN f.is_system_named = 0 THEN f.name END, N' ', f.delete_referential_action_desc COLLATE DATABASE_DEFAULT, N' disabled=', f.is_disabled, N' untrusted=', f.is_not_trusted,
 N' ', COL_NAME(c.parent_object_id, c.parent_column_id), N'>', OBJECT_NAME(c.referenced_object_id), N'.', COL_NAME(c.referenced_object_id, c.referenced_column_id))
FROM sys.foreign_keys f JOIN sys.foreign_key_columns c ON c.constraint_object_id = f.object_id
UNION ALL SELECT CONCAT(N'check ', OBJECT_NAME(k.parent_object_id), N' ', k.definition, N' disabled=', k.is_disabled, N' untrusted=', k.is_not_trusted) FROM sys.check_constraints k WHERE k.is_ms_shipped = 0
UNION ALL SELECT CONCAT(N'module ', SCHEMA_NAME(o.schema_id), N'.', o.name, N' ', o.type_desc COLLATE DATABASE_DEFAULT, N' quoted=', m.uses_quoted_identifier, N' ansi=', m.uses_ansi_nulls, N' runs as=', m.execute_as_principal_id, N' ',
 CONVERT(varchar(64), HASHBYTES('SHA2_256', REPLACE(REPLACE(REPLACE(REPLACE(m.definition, CHAR(13), N''), CHAR(10), N''), N' ', N''), CHAR(9), N'')), 2))
FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id WHERE o.is_ms_shipped = 0
UNION ALL SELECT CONCAT(N'permission ', p.class_desc COLLATE DATABASE_DEFAULT, N' ', CASE p.class WHEN 1 THEN OBJECT_NAME(p.major_id) WHEN 3 THEN SCHEMA_NAME(p.major_id) WHEN 6 THEN TYPE_NAME(p.major_id) END, N'.', CASE p.class WHEN 1 THEN COL_NAME(p.major_id, p.minor_id) END,
 N' ', p.state_desc COLLATE DATABASE_DEFAULT, N' ', p.permission_name COLLATE DATABASE_DEFAULT, N' ', USER_NAME(p.grantee_principal_id)) FROM sys.database_permissions p WHERE p.major_id >= 0
UNION ALL SELECT CONCAT(N'migration ', MigrationId) FROM dbo.__MigrationHistory;", r => r.GetString(0)).OrderBy(l => l, StringComparer.Ordinal).ToList();

        private static void AssertSame(List<string> expected, List<string> actual, string message) => CollectionAssert.AreEqual(expected, actual,
            message + "\nMissing: " + string.Join("\n", expected.Except(actual).Take(20)) + "\nAdded: " + string.Join("\n", actual.Except(expected).Take(20)));

        #endregion

        #region A database at the previous stable release's schema

        private static ScratchDatabase PreviousStable(string purpose)
        {
            var db = ScratchDatabase.Create(purpose);
            try
            {
                var migrator = Migrator(db.ConnectionString);
                if (migrator.GetLocalMigrations().OrderBy(id => id, StringComparer.Ordinal).Last() == PreviousStableMigrationId)
                    Assert.Inconclusive($"There is no migration after {PreviousStableMigrationId}, so there is no upgrade to test. If this release has migrations, that is not the previous stable's.");
                migrator.Update(PreviousStableMigrationId);
                FillEveryTable(db.ConnectionString);
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        private sealed class Column
        {
            public int Table;
            public string Name;
            public string Type;
            public int Length;
            public bool Nullable;
            public string Check;
            public int ForeignKey;
            public int ParentTable;
            public string ParentColumn;
        }

        /// <summary>
        /// Up to three rows in every table, the last with NULL wherever that is allowed. Built from the catalog rather than
        /// written out, so a table that a later release adds is never left empty: an ALTER on an empty table proves little.
        /// </summary>
        private static void FillEveryTable(string connectionString)
        {
            var tables = Query(connectionString, "SELECT object_id, QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) FROM sys.tables WHERE is_ms_shipped = 0 AND name <> N'__MigrationHistory';",
                r => (Id: r.GetInt32(0), Name: r.GetString(1))).ToDictionary(t => t.Id, t => t.Name);
            var columns = Query(connectionString, @"
SELECT c.object_id, c.name, TYPE_NAME(c.system_type_id), CONVERT(int, c.max_length), c.is_nullable, ISNULL(k.definition, N''), ISNULL(f.constraint_object_id, 0), ISNULL(f.referenced_object_id, 0), ISNULL(COL_NAME(f.referenced_object_id, f.referenced_column_id), N'')
FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id
OUTER APPLY (SELECT STRING_AGG(k.definition, N' ') definition FROM sys.check_constraints k WHERE k.parent_object_id = c.object_id AND k.definition LIKE N'%![' + c.name + N'!]%' ESCAPE N'!') k
OUTER APPLY (SELECT TOP (1) f.* FROM sys.foreign_key_columns f WHERE f.parent_object_id = c.object_id AND f.parent_column_id = c.column_id
 ORDER BY (SELECT COUNT(*) FROM sys.foreign_key_columns a WHERE a.constraint_object_id = f.constraint_object_id) DESC, f.constraint_object_id) f
WHERE c.is_identity = 0 AND c.is_computed = 0 AND TYPE_NAME(c.system_type_id) <> N'timestamp' ORDER BY c.column_id;", r => new Column
            {
                Table = r.GetInt32(0), Name = r.GetString(1), Type = r.GetString(2), Length = r.GetInt32(3), Nullable = r.GetBoolean(4),
                Check = r.GetString(5), ForeignKey = r.GetInt32(6), ParentTable = r.GetInt32(7), ParentColumn = r.GetString(8)
            }).ToLookup(c => c.Table);

            var waiting = tables.Keys.ToList();
            var problems = new List<string>();
            using (var connection = new SqlConnection(connectionString))
            {
                connection.Open();
                while (waiting.Count > 0)
                {
                    bool Waits(Column c) => c.ParentTable != 0 && c.ParentTable != c.Table && waiting.Contains(c.ParentTable);
                    // Parents first. In a circle of references, a table that can do without its parent goes first.
                    var next = waiting.FirstOrDefault(t => !columns[t].Any(Waits));
                    if (next == 0) next = waiting.First(t => !columns[t].Any(c => Waits(c) && !c.Nullable));
                    waiting.Remove(next);

                    // The columns of one foreign key take their values from one row of the parent. Each key starts at a
                    // different row, so that two keys to the same table don't always point at the same one.
                    var parents = new Dictionary<string, List<object>>();
                    var keys = 0;
                    foreach (var key in columns[next].Where(c => c.ParentTable != 0).GroupBy(c => c.ForeignKey).Select(g => g.ToList()))
                    {
                        var rows = FirstRows(connection, tables[key[0].ParentTable], string.Join(", ", key.Select(c => "[" + c.ParentColumn + "]")));
                        for (var i = 0; i < key.Count; i++)
                            parents[key[i].Name] = rows.Skip(keys % Math.Max(rows.Count, 1)).Concat(rows.Take(keys % Math.Max(rows.Count, 1))).Select(r => r[i]).ToList();
                        keys++;
                    }
                    for (var row = 1; row <= 3; row++)
                        using (var insert = new SqlCommand { Connection = connection })
                        {
                            var given = columns[next].Select((c, i) => (Column: c, Value: Value(c, i, row, parents))).Where(v => v.Value != null).ToList();
                            foreach (var v in given)
                                insert.Parameters.Add(new SqlParameter("@p" + insert.Parameters.Count, Kind(v.Column.Type)) { Value = v.Value });
                            insert.CommandText = $"INSERT {tables[next]} " + (given.Count == 0 ? "DEFAULT VALUES;" :
                                $"({string.Join(", ", given.Select(v => "[" + v.Column.Name + "]"))}) VALUES ({string.Join(", ", given.Select((v, i) => "@p" + i))});");
                            try
                            {
                                insert.ExecuteNonQuery();
                            }
                            catch (SqlException ex)
                            {
                                // A table that takes only one row, or no NULL in some combination, still has its first row.
                                if (row == 1) problems.Add($"{tables[next]}: {ex.Message}");
                            }
                        }
                }
                problems = problems.Where(p => FirstRows(connection, p.Substring(0, p.IndexOf(": ", StringComparison.Ordinal)), "1 AS one").Count == 0).ToList();
            }
            Assert.AreEqual(0, problems.Count, "These tables would be upgraded empty:\n" + string.Join("\n", problems));
        }

        private static List<object[]> FirstRows(SqlConnection connection, string table, string columns)
        {
            using (var command = new SqlCommand($"SELECT TOP (3) {columns} FROM {table} ORDER BY 1;", connection))
            using (var reader = command.ExecuteReader())
            {
                var rows = new List<object[]>();
                while (reader.Read())
                {
                    rows.Add(new object[reader.FieldCount]);
                    reader.GetValues(rows.Last());
                }
                return rows;
            }
        }

        private static SqlDbType Kind(string type) => type == "numeric" ? SqlDbType.Decimal : (SqlDbType)Enum.Parse(typeof(SqlDbType), type, ignoreCase: true);

        private static object Value(Column column, int ordinal, int row, Dictionary<string, List<object>> parents)
        {
            if (row == 3 && column.Nullable) return null;
            if (column.ParentTable != 0)
            {
                var values = parents[column.Name];
                return values.Count == 0 ? null : values[(row - 1) % values.Count];
            }

            var date = new DateTime(2026, 1, 1, 9, 0, 0).AddDays(row);
            var number = column.Check.Length > 0 ? 1 : row;
            switch (column.Type)
            {
                case "bit": return row == 1;
                case "tinyint": return (byte)number;
                case "smallint": return (short)number;
                case "int": return number;
                case "bigint": return (long)number;
                case "decimal": case "numeric": case "money": case "smallmoney": return (decimal)number;
                case "float": return (double)number;
                case "real": return (float)number;
                case "date": case "datetime": case "datetime2": case "smalldatetime": return date;
                case "datetimeoffset": return new DateTimeOffset(date, TimeSpan.FromHours(2));
                case "time": return TimeSpan.FromHours(row);
                case "uniqueidentifier": return new Guid(row, (short)ordinal, 0, new byte[8]);
                case "binary": case "varbinary": case "image": return new[] { (byte)row };
                case "xml": return "<contoso />";
                case "sql_variant": return row;
                default:
                    var allowed = Regex.Match(column.Check, Regex.Escape("[" + column.Name + "]") + "=N?'([^']*)'");
                    if (allowed.Success) return allowed.Groups[1].Value;
                    var exactly = Regex.Match(column.Check, @"len\(" + Regex.Escape("[" + column.Name + "]") + @"\)=\((\d+)\)", RegexOptions.IgnoreCase);
                    if (exactly.Success) return new string((char)('0' + row), int.Parse(exactly.Groups[1].Value));
                    if (column.Name.EndsWith("json", StringComparison.OrdinalIgnoreCase)) return $"{{\"contoso\":{row}}}";
                    var unicode = column.Type.StartsWith("n");
                    var text = row + (unicode ? " \u03BA\u03CC\u03C3\u03BC\u03B5" : "") + " Contoso " + column.Name;
                    var length = column.Length <= 0 || column.Type == "ntext" || column.Type == "text" ? text.Length : column.Length / (unicode ? 2 : 1);
                    return text.Substring(0, Math.Min(text.Length, length));
            }
        }

        #endregion

        #region SQL

        private static DbMigrator Migrator(string connectionString) => new DbMigrator(new MigrationConfiguration
        {
            TargetDatabase = new DbConnectionInfo(connectionString, "Microsoft.Data.SqlClient")
        });

        private static List<string> Applied(string connectionString) =>
            Query(connectionString, "SELECT MigrationId FROM dbo.__MigrationHistory;", r => r.GetString(0)).OrderBy(id => id, StringComparer.Ordinal).ToList();

        private static List<string> Pending(string connectionString, bool resume = false)
        {
            var applied = Applied(connectionString);
            if (!resume) Assert.AreEqual(PreviousStableMigrationId, applied.Last(), "The database is not at the previous stable release's schema.");
            var pending = Migrator(connectionString).GetLocalMigrations().Except(applied).OrderBy(id => id, StringComparer.Ordinal).ToList();
            Assert.AreNotEqual(0, pending.Count, "The database is already up to date, so this run would prove nothing.");
            return pending;
        }

        private static string Unpooled(string connectionString) => new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

        // A connection can't switch user while MARS might have another batch running on it.
        private static SqlConnection OwnConnection(string connectionString) => AzureSqlTokenAuth.CreateConnection(
            new SqlConnectionStringBuilder(connectionString) { Pooling = false, MultipleActiveResultSets = false }.ConnectionString);

        private static void Execute(SqlConnection connection, string sql)
        {
            using (var command = new SqlCommand(sql, connection) { CommandTimeout = 0 }) command.ExecuteNonQuery();
        }

        /// <summary>As dbo unless told otherwise: the checks have to read rows that the installer's account may not.</summary>
        private static List<T> Query<T>(string connectionString, string sql, Func<SqlDataReader, T> read, string user = "dbo")
        {
            var results = new List<T>();
            using (var connection = OwnConnection(connectionString))
            using (var command = new SqlCommand(ExecuteAs(user) + sql, connection) { CommandTimeout = 0 })
            {
                connection.Open();
                using (var reader = command.ExecuteReader())
                    while (reader.Read()) results.Add(read(reader));
            }
            return results;
        }

        #endregion
    }
}