using Azure;
using System;

namespace DataUtils
{
    /// <summary>
    /// Describes a failed Azure AI Language call for a log line, without the exception's message.
    /// </summary>
    /// <remarks>
    /// A <see cref="RequestFailedException"/>'s message carries the service's response content, and any other
    /// exception's message can quote the value it failed on, which here is a user's prompt, message, comment or email.
    /// The status and error code, or the type name, say what failed without either. Callers log this description and
    /// never the exception itself, which would record the same message.
    /// </remarks>
    public static class CognitiveFailure
    {
        public static string Describe(Exception ex)
        {
            if (ex is RequestFailedException rfe)
                return $"HTTP {rfe.Status}, code '{rfe.ErrorCode ?? "unknown"}'";

            return ex?.GetType().Name ?? "unknown error";
        }
    }
}
