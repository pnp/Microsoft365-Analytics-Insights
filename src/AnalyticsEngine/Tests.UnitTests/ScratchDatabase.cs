using Common.Entities.Config;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using Microsoft.Data.SqlClient;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MigrationConfiguration = Common.Entities.Migrations.Configuration;

namespace Tests.UnitTests
{
    /// <summary>
    /// A throwaway SQL Server database for exercising raw-SQL schema migrations.
    ///
    /// Index migrations have to be tested against real <c>sys.indexes</c> metadata, but running them
    /// against the shared unit-test database would leave its indexes permanently redefined for every
    /// other test (and would make the "index already exists in its old shape" rebuild path
    /// untestable, because the first run would have already fixed it). Each test therefore builds
    /// its own database on the same server, creates just the tables the migration touches, and drops
    /// the database again on dispose.
    ///
    /// Every fixture that creates a database of its own creates it with <see cref="CreateDatabaseSql"/>, or runs
    /// <see cref="AutoCloseOffSql"/> as soon as it exists, so that none of them auto-closes - see
    /// <see cref="CreateDatabaseSql"/> for why.
    /// </summary>
    internal sealed class ScratchDatabase : IDisposable
    {
        private readonly string _databaseName;
        private readonly string _masterConnectionString;
        private bool _dropped;
        private int _disposeWithinSeconds;

        public string ConnectionString { get; }

        private ScratchDatabase(string databaseName, string masterConnectionString, string connectionString)
        {
            _databaseName = databaseName;
            _masterConnectionString = masterConnectionString;
            ConnectionString = connectionString;
        }

        /// <summary>Creates an empty database on the same server as the unit-test database.</summary>
        /// <param name="purpose">A word for the database's name, so a leftover one says what made it.</param>
        /// <param name="collation">
        /// The database's collation, or <c>null</c> for the server's. Given to test SQL that must work on a
        /// database whose collation is not the server's - and so not tempdb's.
        /// </param>
        public static ScratchDatabase Create(string purpose, string collation = null)
        {
            // Unique per test run so parallel or repeated runs never collide. Well within SQL
            // Server's 128-character identifier limit, so no truncation is needed.
            var name = $"UT_{purpose}_{Guid.NewGuid():N}";
            var createSql = CreateDatabaseSql(name, collation);

            // Read the connection string straight from configuration rather than constructing an
            // AnalyticsEntitiesContext: in a DEBUG build that context's initializer migrates the
            // shared unit-test database to the latest schema as a side effect, and these tests only
            // need the server details.
            var master = MasterConnectionString();
            var configured = AnalyticsConfig.ConnectionStrings["SPOInsightsEntities"];

            var scratch = new SqlConnectionStringBuilder(configured.ConnectionString) { InitialCatalog = name };
            if (scratch.DataSource.IndexOf("(localdb)", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                scratch.TrustServerCertificate = true;
            }

            var database = new ScratchDatabase(name, master, scratch.ConnectionString);
            ExecuteOn(master, createSql);
            return database;
        }

        internal static ScratchDatabase CreateMigrated(string purpose)
        {
            var database = Create(purpose);
            try
            {
                var configuration = new MigrationConfiguration
                {
                    TargetDatabase = new DbConnectionInfo(database.ConnectionString, "Microsoft.Data.SqlClient")
                };
                new DbMigrator(configuration).Update();
                return database;
            }
            catch
            {
                database.Dispose();
                throw;
            }
        }

        /// <summary>Creates a fresh, pre-named test run catalog so the generated configuration and fixture agree.</summary>
        internal static ScratchDatabase CreateNamed(SqlConnectionStringBuilder configured)
        {
            var name = configured.InitialCatalog;
            if (!Regex.IsMatch(name, @"\AUT_(Run|Office)_[a-f0-9]{32}\z"))
                throw new ArgumentException("A generated test run catalog is required.", nameof(configured));

            var master = new SqlConnectionStringBuilder(configured.ConnectionString) { InitialCatalog = "master" };
            var database = new ScratchDatabase(name, master.ConnectionString, configured.ConnectionString);
            // Claim ownership only after creation succeeds; an existing catalog must never be dropped on failure.
            ExecuteOn(master.ConnectionString, "CREATE DATABASE " + QuoteName(name) + ";");

            try
            {
                ExecuteOn(master.ConnectionString, AutoCloseOffSql(name));
                return database;
            }
            catch
            {
                database.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Creates database <paramref name="name"/>, in <paramref name="collation"/> or the server's when null,
        /// with <c>AUTO_CLOSE OFF</c>. Run it on <c>master</c>.
        /// </summary>
        /// <remarks>
        /// LocalDB, like every Express edition, creates a database with <c>AUTO_CLOSE ON</c> whatever <c>model</c>
        /// says, so the database shuts down whenever its last connection closes and starts up again on the next one.
        /// A production database never does: Azure SQL Database doesn't offer the option. That cycle is not what a
        /// fixture sets out to test, and it is not reliable. The shutdown is asynchronous, and a database set
        /// <c>READ_ONLY</c> from <c>master</c> just after its last connection closed came back <c>READ_WRITE</c> to
        /// the next connection in 2-7% of tries on LocalDB 2019 and 2025, although <c>sys.databases</c> said
        /// read-only - which is how <c>RuntimeHealthTests</c> failed on the CI runners. With the option off it never did.
        /// </remarks>
        public static string CreateDatabaseSql(string name, string collation = null)
        {
            if (collation != null && !Regex.IsMatch(collation, "^[A-Za-z0-9_]+$"))
            {
                throw new ArgumentException("Not a collation name.", nameof(collation));
            }

            return "CREATE DATABASE " + QuoteName(name) + (collation == null ? string.Empty : " COLLATE " + collation) + "; " +
                AutoCloseOffSql(name);
        }

        /// <summary>
        /// Turns <c>AUTO_CLOSE</c> off for database <paramref name="name"/>, for a fixture whose database is not
        /// created by <see cref="CreateDatabaseSql"/> (one EF creates, or one placed in files of its own). Run it on
        /// <c>master</c> as soon as the database exists.
        /// </summary>
        public static string AutoCloseOffSql(string name) => "ALTER DATABASE " + QuoteName(name) + " SET AUTO_CLOSE OFF;";

        private static string QuoteName(string name)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A database name is required.", nameof(name));
            return "[" + name.Replace("]", "]]") + "]";
        }

        /// <summary>
        /// A collation the test server does not use - and therefore tempdb does not either - for SQL that
        /// must not depend on the two matching. Case- and accent-insensitive like the default, so nothing
        /// but the collation's name differs.
        /// </summary>
        public static string CollationUnlikeTheServers()
        {
            string serverCollation;
            using (var connection = new SqlConnection(MasterConnectionString()))
            using (var cmd = new SqlCommand("SELECT CONVERT(nvarchar(128), SERVERPROPERTY('Collation'));", connection))
            {
                connection.Open();
                serverCollation = (string)cmd.ExecuteScalar();
            }

            return string.Equals(serverCollation, "Latin1_General_100_CI_AS", StringComparison.OrdinalIgnoreCase)
                ? "SQL_Latin1_General_CP1_CI_AS"
                : "Latin1_General_100_CI_AS";
        }

        private static string MasterConnectionString()
        {
            var configured = AnalyticsConfig.ConnectionStrings["SPOInsightsEntities"];
            if (configured == null)
            {
                throw new InvalidOperationException(
                    "The 'SPOInsightsEntities' connection string is missing, so no server is available to create a scratch database on.");
            }

            var master = new SqlConnectionStringBuilder(configured.ConnectionString) { InitialCatalog = "master" };
            if (master.DataSource.IndexOf("(localdb)", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                master.TrustServerCertificate = true;
            }

            return master.ConnectionString;
        }

        public void Execute(string sql) => ExecuteOn(ConnectionString, sql);

        /// <summary>Runs <paramref name="sql"/> with a command time-out of <paramref name="commandTimeoutSeconds"/>.</summary>
        public void Execute(string sql, int commandTimeoutSeconds) => ExecuteOn(ConnectionString, sql, commandTimeoutSeconds);

        /// <summary>
        /// Opens a connection to this database that gives up after <paramref name="seconds"/>, whatever the configured
        /// connection string says; see <see cref="OpenWithin(string, int)"/>.
        /// </summary>
        public SqlConnection OpenWithin(int seconds) => OpenWithin(ConnectionString, seconds);

        /// <summary>
        /// Runs a GO-separated script the way a DBA's client would: one connection for the whole script,
        /// batch by batch, with <c>QUOTED_IDENTIFIER</c> pinned to <paramref name="quotedIdentifierOn"/>
        /// for the session.
        /// </summary>
        /// <remarks>
        /// The manual upgrade scripts are the path CI otherwise never executes - the tests run the
        /// migration's <c>Up_Sql</c> through SqlClient instead, which is a different client with different
        /// defaults. sqlcmd defaults <c>QUOTED_IDENTIFIER</c> to OFF while SSMS and SqlClient default it
        /// ON, and <c>CREATE</c>/<c>ALTER VIEW</c> permanently captures whichever was in force. Passing
        /// <c>false</c> therefore reproduces the by-hand upgrade rather than approximating it.
        ///
        /// Unlike sqlcmd this does NOT continue past a failed batch: a severity-16 <c>RAISERROR</c>
        /// surfaces as a <see cref="SqlException"/> so a test cannot pass while the script is reporting
        /// that it refused to stamp.
        /// </remarks>
        public void ExecuteScript(string sql, bool quotedIdentifierOn)
        {
            using (var connection = new SqlConnection(ConnectionString))
            {
                connection.Open();

                using (var session = new SqlCommand(
                    quotedIdentifierOn ? "SET QUOTED_IDENTIFIER ON;" : "SET QUOTED_IDENTIFIER OFF;", connection))
                {
                    session.ExecuteNonQuery();
                }

                foreach (var batch in SplitOnGo(sql))
                {
                    using (var command = new SqlCommand(batch, connection) { CommandTimeout = 0 })
                    {
                        command.ExecuteNonQuery();
                    }
                }
            }
        }

        /// <summary>
        /// Splits on the <c>GO</c> batch separator. <c>GO</c> is a client-side convention rather than
        /// T-SQL, so it has to be handled here exactly as sqlcmd does: alone on its line, any case.
        /// </summary>
        /// <remarks>
        /// The <c>\r?</c> is load-bearing. These scripts are CRLF, and in .NET multiline mode <c>$</c>
        /// matches immediately before the <c>\n</c> - so without it the trailing <c>\r</c> sits between
        /// <c>GO</c> and the anchor, nothing matches, and the whole script is sent as one batch that
        /// fails with "Incorrect syntax near 'GO'".
        /// </remarks>
        private static IEnumerable<string> SplitOnGo(string sql)
        {
            foreach (var batch in Regex.Split(sql, @"^[ \t]*GO[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(batch))
                {
                    yield return batch;
                }
            }
        }

        /// <summary>
        /// True when <paramref name="index"/> exists on <paramref name="table"/> with
        /// <paramref name="column"/> at the given key position (0 = an INCLUDE column).
        /// </summary>
        public bool IndexHasColumn(string table, string index, string column, int keyOrdinal, bool included)
        {
            const string sql =
                @"SELECT COUNT(*)
                  FROM sys.indexes AS i
                  JOIN sys.index_columns AS ic
                    ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                  JOIN sys.columns AS c
                    ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                  WHERE i.object_id = OBJECT_ID(@table)
                    AND i.name = @index
                    AND c.name = @column
                    AND ic.key_ordinal = @keyOrdinal
                    AND ic.is_included_column = @included;";

            using (var connection = new SqlConnection(ConnectionString))
            {
                connection.Open();
                using (var command = new SqlCommand(sql, connection))
                {
                    command.Parameters.AddWithValue("@table", "dbo." + table);
                    command.Parameters.AddWithValue("@index", index);
                    command.Parameters.AddWithValue("@column", column);
                    command.Parameters.AddWithValue("@keyOrdinal", keyOrdinal);
                    command.Parameters.AddWithValue("@included", included);
                    return (int)command.ExecuteScalar() == 1;
                }
            }
        }

        /// <summary>How many columns <paramref name="index"/> has (keys + includes), 0 when absent.</summary>
        public int IndexColumnCount(string table, string index)
        {
            const string sql =
                @"SELECT COUNT(*)
                  FROM sys.indexes AS i
                  JOIN sys.index_columns AS ic
                    ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                  WHERE i.object_id = OBJECT_ID(@table) AND i.name = @index;";

            using (var connection = new SqlConnection(ConnectionString))
            {
                connection.Open();
                using (var command = new SqlCommand(sql, connection))
                {
                    command.Parameters.AddWithValue("@table", "dbo." + table);
                    command.Parameters.AddWithValue("@index", index);
                    return (int)command.ExecuteScalar();
                }
            }
        }

        /// <summary>How many non-clustered indexes exist on the table (to catch duplicates).</summary>
        public int NonClusteredIndexCount(string table)
        {
            const string sql =
                @"SELECT COUNT(*)
                  FROM sys.indexes
                  WHERE object_id = OBJECT_ID(@table) AND type_desc = N'NONCLUSTERED';";

            using (var connection = new SqlConnection(ConnectionString))
            {
                connection.Open();
                using (var command = new SqlCommand(sql, connection))
                {
                    command.Parameters.AddWithValue("@table", "dbo." + table);
                    return (int)command.ExecuteScalar();
                }
            }
        }

        public bool IndexExists(string table, string index) => IndexColumnCount(table, index) > 0;

        /// <summary>Runs a scalar query. Returns <c>null</c> for <c>DBNULL</c>.</summary>
        public object Scalar(string sql)
        {
            using (var connection = new SqlConnection(ConnectionString))
            {
                connection.Open();
                using (var command = new SqlCommand(sql, connection) { CommandTimeout = 0 })
                {
                    var value = command.ExecuteScalar();
                    return value == DBNull.Value ? null : value;
                }
            }
        }

        private static void ExecuteOn(string connectionString, string sql, int commandTimeout = 0)
        {
            using (var connection = new SqlConnection(connectionString))
            {
                connection.Open();
                using (var command = new SqlCommand(sql, connection) { CommandTimeout = commandTimeout })
                {
                    command.ExecuteNonQuery();
                }
            }
        }

        /// <summary>
        /// Opens a connection that gives up after <paramref name="seconds"/>, whatever <paramref name="connectionString"/>
        /// says. The connection isn't pooled, so opening it never first queues for a pool, and the caller stops waiting at
        /// the deadline, whatever the open is doing then: an open that ends after it is closed as soon as it does, unused, on
        /// a thread-pool thread, never the caller's, even when the open ends just as the caller gives up.
        /// </summary>
        private static SqlConnection OpenWithin(string connectionString, int seconds)
        {
            if (seconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(seconds), "A connection time-out of 0 means none.");
            }

            var connection = new SqlConnection(
                new SqlConnectionStringBuilder(connectionString) { ConnectTimeout = seconds, Pooling = false }.ConnectionString);
            var opening = Task.Run(() => connection.Open());
            if (Task.WaitAny(new Task[] { opening }, TimeSpan.FromSeconds(seconds)) != 0)
            {
                opening.ContinueWith(late =>
                {
                    _ = late.Exception;
                    try
                    {
                        connection.Dispose();
                    }
                    catch (Exception)
                    {
                        // Nothing uses the connection, and nothing waits for it to close.
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                throw new TimeoutException($"Connecting took longer than {seconds} seconds.");
            }

            try
            {
                opening.GetAwaiter().GetResult();
            }
            catch
            {
                connection.Dispose();
                throw;
            }
            return connection;
        }

        /// <summary>
        /// Drops the database now, ending the sessions in it. It gives up after <paramref name="timeoutSeconds"/> seconds to
        /// connect, whatever the configured connection string says (see <see cref="OpenWithin(string, int)"/>), and after as
        /// long again for the command. Unlike
        /// <see cref="Dispose"/>, it throws what went wrong, naming the database, which may still exist, for a test that must
        /// neither hang nor hide it. Either way the database is not dropped a second time: <see cref="Dispose"/> then does
        /// nothing.
        /// </summary>
        public void Drop(int timeoutSeconds)
        {
            if (_dropped)
            {
                return;
            }
            _dropped = true;

            try
            {
                using (var connection = OpenWithin(_masterConnectionString, timeoutSeconds))
                using (var command = new SqlCommand(DropSql(), connection) { CommandTimeout = timeoutSeconds })
                {
                    command.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Dropping scratch database {_databaseName} failed, so it may still exist: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Makes <see cref="Dispose"/> drop the database as <see cref="Drop"/> does, giving up after
        /// <paramref name="seconds"/>, for a test that must not be held up by its teardown either. Dispose still throws
        /// nothing, so a test that has failed already fails with its own failure; what went wrong dropping the database is
        /// written to the test's output instead, if the output can still be written to.
        /// </summary>
        /// <returns>This database.</returns>
        public ScratchDatabase DisposeWithin(int seconds)
        {
            if (seconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(seconds), "A time-out of 0 means none.");
            }

            _disposeWithinSeconds = seconds;
            return this;
        }

        public void Dispose()
        {
            if (_disposeWithinSeconds > 0)
            {
                try
                {
                    Drop(_disposeWithinSeconds);
                }
                catch (InvalidOperationException ex)
                {
                    try
                    {
                        Console.WriteLine(ex.Message);
                    }
                    catch (Exception)
                    {
                        // Disposal can run while the test's own failure unwinds, which a failed write must not replace.
                    }
                }
                return;
            }

            if (_dropped)
            {
                return;
            }
            _dropped = true;

            try
            {
                ExecuteOn(_masterConnectionString, DropSql());
            }
            catch (SqlException)
            {
                // A scratch database left behind by an aborted run is noise, not a test failure.
            }
        }

        private string DropSql() =>
            $@"IF DB_ID(N'{_databaseName}') IS NOT NULL
                       BEGIN
                           ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                           DROP DATABASE [{_databaseName}];
                       END";
    }
}
