using System;

namespace DataUtils.Http
{
    /// <summary>
    /// When a caller with limited time wants its HTTP calls given up: a wait before a retry (Retry-After or back-off) that would
    /// end after <see cref="NoWaitPastUtc"/> isn't started, and a request still unanswered at <see cref="AbandonAtUtc"/> is
    /// cancelled. Both surface as <see cref="HttpCallTimeLimitException"/>.
    /// </summary>
    public sealed class HttpCallTimeLimit
    {
        public HttpCallTimeLimit(DateTimeOffset noWaitPastUtc, DateTimeOffset abandonAtUtc)
        {
            NoWaitPastUtc = noWaitPastUtc;
            AbandonAtUtc = abandonAtUtc;
        }

        public DateTimeOffset NoWaitPastUtc { get; }

        public DateTimeOffset AbandonAtUtc { get; }
    }

    /// <summary>
    /// A call was given up because its caller ran out of time, not because it failed. Deliberately not an
    /// <see cref="System.Net.Http.HttpRequestException"/>, so nothing retries it or reports it as a failed request.
    /// </summary>
    public sealed class HttpCallTimeLimitException : Exception
    {
        public HttpCallTimeLimitException(string endpoint, bool wasWaitingToRetry)
            : base(wasWaitingToRetry
                ? $"The wait before {endpoint} can be called again would end after the caller's time limit."
                : $"{endpoint} had not answered when the caller's time limit ended.")
        {
            WasWaitingToRetry = wasWaitingToRetry;
        }

        /// <summary>True when the server asked for a wait that was too long; false when a request was still unanswered.</summary>
        public bool WasWaitingToRetry { get; }
    }
}
