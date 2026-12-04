using Azure;
using System;

namespace DataUtils
{
    /// <summary>
    /// A failed Azure AI Language call, described by <see cref="CognitiveFailure.Describe"/> and nothing else. Thrown in
    /// place of the original exception where the failure has to reach a caller that logs the exception it catches.
    /// </summary>
    /// <remarks>
    /// The original is deliberately not kept as the inner exception: a <see cref="RequestFailedException"/>'s message
    /// carries the service's response content, and any other exception's message can quote the text it failed on.
    /// Either would reach the log, and Application Insights, through the caller's catch.
    /// </remarks>
    public sealed class CognitiveCallFailedException : Exception
    {
        public CognitiveCallFailedException(string operation, Exception failure)
            : base($"Azure AI Language {operation} failed ({CognitiveFailure.Describe(failure)})")
        {
            if (failure is RequestFailedException rfe)
            {
                Status = rfe.Status;
                ErrorCode = rfe.ErrorCode;
            }
        }

        /// <summary>The HTTP status the service returned; null when the call failed without a response.</summary>
        public int? Status { get; }

        /// <summary>The service's error code, such as <c>InvalidArgument</c>; null when it sent none.</summary>
        public string ErrorCode { get; }
    }
}
