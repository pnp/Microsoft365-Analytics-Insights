using DataUtils.Sql;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.Entity.Infrastructure.Interception;
using System.Diagnostics;
using System.Threading;

namespace App.ControlPanel.Engine
{
    /// <summary>Forwards SQL progress from migration connections EF creates internally, scoped to one upgrade.</summary>
    internal sealed class MigrationProgressInterceptor : DbCommandInterceptor, IDisposable
    {
        private readonly Action<string> _log;
        private readonly string _server;
        private readonly string _database;
        private readonly string _connectionString;
        private readonly TimeSpan _heartbeat;
        // The heartbeat logs from a thread of its own.
        private readonly object _logging = new object();
        private readonly HashSet<SqlConnection> _connections = new HashSet<SqlConnection>();

        internal MigrationProgressInterceptor(string connectionString, Action<string> log, TimeSpan? heartbeat = null)
        {
            _connectionString = connectionString;
            _heartbeat = heartbeat ?? TimeSpan.FromMinutes(2);
            var target = new SqlConnectionStringBuilder(connectionString);
            _server = target.DataSource;
            _database = target.InitialCatalog;
            _log = log;
            DbInterception.Add(this);
        }

        public override void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> interceptionContext)
        {
            // Attach before execution, not to the caller's context connection: EF may use a different one.
            if (command.Connection is SqlConnection connection
                && string.Equals(connection.DataSource, _server, StringComparison.OrdinalIgnoreCase)
                && string.Equals(connection.Database, _database, StringComparison.OrdinalIgnoreCase))
            {
                lock (_connections)
                {
                    if (_connections.Add(connection)) connection.InfoMessage += OnInfoMessage;
                }
                if (command.CommandText.IndexOf("NOWAIT", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // ExecuteNonQuery buffers InfoMessage until the batch finishes. A drained reader streams NOWAIT
                    // without FireInfoMessageEventOnUserErrors, which would turn real SQL failures into success.
                    try
                    {
                        using (new Heartbeat(this, connection.ServerProcessId))
                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.NextResult()) { }
                            interceptionContext.Result = reader.RecordsAffected;
                        }
                    }
                    catch (SqlException exception)
                    {
                        LogInformationalErrors(exception);
                        throw;
                    }
                }
            }
            base.NonQueryExecuting(command, interceptionContext);
        }

        private void OnInfoMessage(object sender, SqlInfoMessageEventArgs args)
        {
            foreach (SqlError error in args.Errors) LogMessage(error);
        }

        public override void NonQueryExecuted(DbCommand command, DbCommandInterceptionContext<int> interceptionContext)
        {
            // SqlClient can bundle informational messages into the exception instead of raising InfoMessage.
            if (interceptionContext.Exception is SqlException exception && command.Connection is SqlConnection connection)
            {
                lock (_connections)
                {
                    if (_connections.Contains(connection))
                        LogInformationalErrors(exception);
                }
            }
            base.NonQueryExecuted(command, interceptionContext);
        }

        private void LogInformationalErrors(SqlException exception)
        {
            foreach (SqlError error in exception.Errors)
                if (error.Class <= 10) LogMessage(error);
        }

        private void LogMessage(SqlError error)
        {
            // 8153, "Warning: Null value is eliminated by an aggregate", only says that a total skipped a NULL.
            var severity = error.Message.IndexOf("outcome=Failed", StringComparison.OrdinalIgnoreCase) >= 0 ? "Error"
                : error.Number == 8153 ? "Information"
                : error.Message.IndexOf("warning", StringComparison.OrdinalIgnoreCase) >= 0
                  || error.Message.IndexOf("retry", StringComparison.OrdinalIgnoreCase) >= 0 ? "Warning" : "Information";
            Log($"MigrationSqlProgress: severity={severity} sqlError={error.Number}; {error.Message}");
        }

        private void Log(string message)
        {
            lock (_logging) _log?.Invoke($"[{DateTime.UtcNow:O}] {message}");
        }

        /// <summary>
        /// Rebuilding one index can take an hour without a word from SQL Server, and waiting for a lock takes as long as the
        /// session that holds it does. Says every so often that a statement is still running, and whether it is waiting.
        /// </summary>
        private sealed class Heartbeat : IDisposable
        {
            private readonly MigrationProgressInterceptor _owner;
            private readonly int _session;
            private readonly Stopwatch _elapsed = Stopwatch.StartNew();
            private readonly Timer _timer;
            private int _busy;

            internal Heartbeat(MigrationProgressInterceptor owner, int session)
            {
                _owner = owner;
                _session = session;
                _timer = new Timer(_ => Beat(), null, owner._heartbeat, owner._heartbeat);
            }

            private void Beat()
            {
                if (Interlocked.Exchange(ref _busy, 1) == 1) return;
                try
                {
                    var blocker = BlockingSession();
                    _owner.Log($"MigrationHeartbeat: elapsedSeconds={(int)_elapsed.Elapsed.TotalSeconds}; the database is still working on this step." +
                        (blocker > 0 ? $" It is waiting for session {blocker}, which is using something this step has to change, and carries on as soon as that session has finished." : null));
                }
                // An upgrade must not fail because nobody could be told about it.
                catch (Exception)
                {
                }
                finally
                {
                    Interlocked.Exchange(ref _busy, 0);
                }
            }

            /// <summary>0 when nothing is in the way, or when this tier only lets an account see its own session.</summary>
            private int BlockingSession()
            {
                try
                {
                    using (var connection = AzureSqlTokenAuth.CreateConnection(_owner._connectionString))
                    using (var command = new SqlCommand("SELECT TOP (1) CAST(blocking_session_id AS int) FROM sys.dm_exec_requests WHERE session_id = @session AND blocking_session_id <> session_id;", connection) { CommandTimeout = 15 })
                    {
                        command.Parameters.AddWithValue("@session", _session);
                        connection.Open();
                        return command.ExecuteScalar() as int? ?? 0;
                    }
                }
                catch (Exception)
                {
                    return 0;
                }
            }

            public void Dispose()
            {
                using (var stopped = new ManualResetEvent(false))
                    if (_timer.Dispose(stopped)) stopped.WaitOne();
            }
        }

        public void Dispose()
        {
            DbInterception.Remove(this);
            lock (_connections)
            {
                foreach (var connection in _connections) connection.InfoMessage -= OnInfoMessage;
                _connections.Clear();
            }
        }
    }
}
