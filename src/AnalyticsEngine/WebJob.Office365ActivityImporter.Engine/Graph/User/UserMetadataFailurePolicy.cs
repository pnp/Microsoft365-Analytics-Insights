using Microsoft.Data.SqlClient;
using Microsoft.Kiota.Abstractions;
using System;
using System.Data.Entity.Core;
using System.Data.Entity.Infrastructure;
using System.Linq;

namespace WebJob.Office365ActivityImporter.Engine.Graph
{
    internal static class UserMetadataFailurePolicy
    {
        internal static string RetryReason(Exception failure)
        {
            switch (failure)
            {
                case DeltaTokenUnavailableException _:
                    return "DeltaCheckpointUnavailable";
                case UserDirectoryWriterLockLostException _:
                    return "WriterLockLost";
                case GraphHttpException http when IsRetryableGraphStatus((int)http.StatusCode):
                case ApiException sdk when IsRetryableGraphStatus(sdk.ResponseStatusCode):
                    return "TransientGraph";
                default:
                    return IsRetryableSqlFailure(failure) ? "TransientSql" : null;
            }
        }

        private static bool IsRetryableGraphStatus(int status)
            => status == 429 || status == 500 || status == 502 || status == 503 || status == 504;

        private static bool IsRetryableSqlFailure(Exception failure)
        {
            // EF6 wraps provider failures from opening a connection, executing a command and saving changes.
            // Do not unwrap general exceptions or aggregate failures: they can carry a separate fatal fault.
            while (failure != null)
            {
                var type = failure.GetType();
                if (type != typeof(EntityException) && type != typeof(EntityCommandExecutionException) &&
                    type != typeof(DbUpdateException) && type != typeof(UpdateException))
                {
                    break;
                }
                failure = failure.InnerException;
            }

            return failure is SqlException sql && sql.Errors.Count > 0 &&
                sql.Errors.Cast<SqlError>().All(error => IsRetryableSqlNumber(error.Number));
        }

        private static bool IsRetryableSqlNumber(int number)
        {
            switch (number)
            {
                case -2: // command timeout
                case 1205: // deadlock victim
                case 10928: case 10929: case 40501: case 49918: case 49919: case 49920: // Azure SQL limits
                case 40197: case 40613: // Azure SQL failover / temporarily unavailable
                    return true;
                default:
                    return false;
            }
        }
    }

    internal sealed class UserDirectoryWriterLockLostException : InvalidOperationException
    {
        internal UserDirectoryWriterLockLostException(string phase)
            : base($"User import - lost the users-and-licences writer lock {phase}; not writing an answer that may now be out of date.") { }
    }
}
