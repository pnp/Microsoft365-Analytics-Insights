using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace DataUtils.Http
{
    /// <summary>
    /// The time limits on a request (#846). They replace <see cref="HttpClient.Timeout"/>, which timed a buffered download as a
    /// whole, so it couldn't tell a large report from a dead connection, and didn't time a streamed body at all.
    /// <list type="bullet">
    /// <item>Headers: each attempt has <see cref="ResponseHeadersTimeoutSeconds"/> (10 minutes by default) to start answering.</item>
    /// <item>Stall: while a body is read, buffered or streamed, no gap without bytes may exceed
    /// <see cref="ResponseStallTimeoutSeconds"/> (5 minutes by default). Slow but steady progress never hits it.</item>
    /// <item>Total: <see cref="MaxTotalRetryBudgetSeconds"/> (1 hour by default) is the ceiling for the request across all its
    /// attempts, waits and body reads.</item>
    /// </list>
    /// An attempt that hits either of the first two is retried at most <see cref="MaxResponseTimeoutRetries"/> times, so at the
    /// defaults the longest one request can hold an import section is:
    /// <list type="bullet">
    /// <item>30 minutes when the service never answers: 3 attempts of 10 minutes, plus 6 seconds between them.</item>
    /// <item>45 minutes when each attempt answers at the last moment and then stalls: 3 attempts of 15 minutes, plus 6 seconds.</item>
    /// <item>60 minutes, the total budget, for anything else, such as a body that keeps trickling in or a mix of throttling and
    /// timeouts.</item>
    /// </list>
    /// A call made straight through <see cref="HttpClient"/>, or a streamed body that has begun to arrive, isn't retried, but has
    /// the same limits.
    /// </summary>
    public partial class AutoThrottleHttpClient
    {
        /// <summary>
        /// How often one request is tried again after an attempt hit the headers or stall limit. Each of those costs minutes
        /// rather than seconds, so <see cref="MaxRetries"/> alone would let one dead endpoint use up the whole total budget.
        /// </summary>
        internal const int MaxResponseTimeoutRetries = 2;

        /// <summary>
        /// When the request that this async flow is retrying began, so that every attempt and its body share one total budget.
        /// Not set for a call that doesn't go through the retry loop: its budget starts when it is sent.
        /// </summary>
        private readonly AsyncLocal<DateTimeOffset?> _retriedRequestStartedUtc = new AsyncLocal<DateTimeOffset?>();

        /// <summary>Longest wait for one attempt's response headers, getting an access token included.</summary>
        public int ResponseHeadersTimeoutSeconds { get; set; } = HttpResponseTimeLimits.HeadersTimeoutSeconds;

        /// <summary>Longest gap with no bytes arriving while a response body is read.</summary>
        public int ResponseStallTimeoutSeconds { get; set; } = HttpResponseTimeLimits.StallTimeoutSeconds;

        /// <summary>
        /// Which time limit ended a call, for a log line: <c>response-headers</c>, <c>response-stall</c>, <c>retry-budget</c> (the
        /// total), or <c>attempt</c> when something below this client, such as getting an access token, timed out. Null when the
        /// failure is not a timeout.
        /// </summary>
        public static string GetTimeoutReason(Exception ex)
        {
            if (ex is HttpRetryBudgetExpiredException) return "retry-budget";
            var limit = ex as HttpResponseTimeoutException ?? (ex as TaskCanceledException)?.InnerException as HttpResponseTimeoutException;
            if (limit != null) return limit.LimitName;
            return ex is TaskCanceledException ? "attempt" : null;
        }

        /// <summary>
        /// An attempt hit the headers or the stall limit. Not an <see cref="OperationCanceledException"/>, because
        /// <see cref="HttpClient"/> on .NET Framework replaces those with a bare <see cref="TaskCanceledException"/>, which would
        /// lose which limit it was.
        /// </summary>
        public sealed class HttpResponseTimeoutException : HttpRequestException
        {
            internal HttpResponseTimeoutException(string endpoint, bool readingResponseBody, TimeSpan limit)
                : base(readingResponseBody
                    ? $"HTTP response timed out: no data arrived from {endpoint} for {FormatDelay(limit)} while reading the response body."
                    : $"HTTP response timed out: no response headers arrived from {endpoint} within {FormatDelay(limit)}.",
                    new TimeoutException("An HTTP response time limit elapsed."))
            {
                LimitName = readingResponseBody ? "response-stall" : "response-headers";
                Limit = limit;
            }

            public string LimitName { get; }
            public TimeSpan Limit { get; }
        }

        /// <summary>
        /// Applies the limits to everything this client sends. A handler, because <see cref="HttpClient.GetAsync(string)"/> and
        /// the like can't be overridden on .NET Framework, and several callers use them directly. Always the outermost handler, so
        /// the headers limit also covers getting an access token (and, while message tracing is on, the copy it takes of the body).
        /// </summary>
        private sealed class ResponseTimeLimitHandler : DelegatingHandler
        {
            public ResponseTimeLimitHandler(HttpMessageHandler innerHandler) : base(innerHandler)
            {
            }

            public AutoThrottleHttpClient Client { private get; set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var attempt = new TimeLimitedAttempt(Client, request.RequestUri, cancellationToken);
                var response = await attempt.WithinLimitsAsync(() => base.SendAsync(request, attempt.AbortToken),
                    readingResponseBody: false, discardLateResult: late => late?.Dispose()).ConfigureAwait(false);

                // .NET never leaves Content null, as .NET Framework does for a response without a body. An empty body has
                // nothing to wait for, so it can't run out of time after the answer has already arrived.
                if (response?.Content != null && response.Content.Headers.ContentLength != 0)
                {
                    response.Content = new TimeLimitedContent(response.Content, attempt);
                }
                return response;
            }
        }

        private sealed class TimeLimitedAttempt
        {
            private readonly AutoThrottleHttpClient _client;
            private readonly string _endpoint;
            private readonly CancellationToken _callerToken;
            private readonly DateTimeOffset? _requestEndsUtc;

            // Never disposed: it has no timer, and the transport can still be using its token when an attempt is abandoned. The
            // transport aborts the request on this token until the whole body has been read, not only until the headers arrive.
            // Nothing builds up on the caller's token: the one HttpClient passes on is its own, and ends with the request.
            private readonly CancellationTokenSource _abort;
            private HttpRequestException _expired;

            public TimeLimitedAttempt(AutoThrottleHttpClient client, Uri requestUri, CancellationToken callerToken)
            {
                _client = client;
                _endpoint = GraphEndpointTemplate.Redact(requestUri?.OriginalString);
                _callerToken = callerToken;
                _abort = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
                if (client.MaxTotalRetryBudgetSeconds > 0)
                {
                    _requestEndsUtc = (client._retriedRequestStartedUtc.Value ?? client._clock.UtcNow)
                        + TimeSpan.FromSeconds(client.MaxTotalRetryBudgetSeconds);
                }
            }

            public CancellationToken AbortToken => _abort.Token;

            /// <summary>The body to release on expiry: not every transport watches the token once the headers have arrived.</summary>
            public HttpContent Body { private get; set; }

            /// <summary>
            /// Waits for one step, either the headers or the next bytes, for no longer than its limit or what is left of the total
            /// budget. It stops waiting when time is up even if the step ignores being aborted. What an aborted step returns is
            /// never used: closing a stalled stream can look like the end of a complete body.
            /// </summary>
            public async Task<T> WithinLimitsAsync<T>(Func<Task<T>> step, bool readingResponseBody, Action<T> discardLateResult = null)
            {
                if (_expired != null) throw _expired;

                var limit = TimeSpan.FromSeconds(readingResponseBody ? _client.ResponseStallTimeoutSeconds : _client.ResponseHeadersTimeoutSeconds);
                var now = _client._clock.UtcNow;
                var deadline = now + limit;
                var endsAtTotal = _requestEndsUtc <= deadline;
                if (endsAtTotal) deadline = _requestEndsUtc.Value;
                if (deadline <= now) throw Expire(readingResponseBody, limit, endsAtTotal);

                var work = step();
                if (!work.IsCompleted)
                {
                    using (var finished = new CancellationTokenSource())
                    {
                        var remaining = deadline - _client._clock.UtcNow;
                        var timer = _client.WaitForDeadlineAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, finished.Token);
                        var timedOut = await Task.WhenAny(work, timer).ConfigureAwait(false) == timer;
                        finished.Cancel();
                        if (timedOut)
                        {
                            var expired = Expire(readingResponseBody, limit, endsAtTotal);
                            Discard(work, discardLateResult);
                            throw expired;
                        }
                    }
                }

                var result = await work.ConfigureAwait(false);
                if (readingResponseBody) _callerToken.ThrowIfCancellationRequested();
                return result;
            }

            private HttpRequestException Expire(bool readingResponseBody, TimeSpan limit, bool endsAtTotal)
            {
                _expired = endsAtTotal
                    ? new HttpRetryBudgetExpiredException(_endpoint, readingResponseBody)
                    : (HttpRequestException)new HttpResponseTimeoutException(_endpoint, readingResponseBody, limit);
                try
                {
                    _abort.Cancel();
                    Body?.Dispose();
                }
                catch (Exception)
                {
                    // The request is being given up: how its transport reacts to that can't change the outcome.
                }
                return _expired;
            }

            private static void Discard<T>(Task<T> abandoned, Action<T> discardLateResult)
            {
                abandoned.ContinueWith(late =>
                {
                    if (late.Status == TaskStatus.RanToCompletion) discardLateResult?.Invoke(late.Result);
                    else _ = late.Exception; // Observed, so it isn't raised later as an unobserved task exception.
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        /// <summary>A response body whose reads are held to the limits, whether it is buffered or streamed.</summary>
        private sealed class TimeLimitedContent : HttpContent
        {
            private readonly HttpContent _inner;
            private readonly TimeLimitedAttempt _attempt;

            public TimeLimitedContent(HttpContent inner, TimeLimitedAttempt attempt)
            {
                _inner = inner;
                _attempt = attempt;
                attempt.Body = inner;
                foreach (var header in inner.Headers)
                {
                    Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            protected override async Task<Stream> CreateContentReadStreamAsync()
            {
                var body = await _attempt.WithinLimitsAsync(() => _inner.ReadAsStreamAsync(), readingResponseBody: true).ConfigureAwait(false);
                return new TimeLimitedStream(body, _attempt);
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                using (var body = await CreateContentReadStreamAsync().ConfigureAwait(false))
                {
                    await body.CopyToAsync(stream).ConfigureAwait(false);
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                var known = _inner.Headers.ContentLength;
                length = known ?? 0;
                return known.HasValue;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        private sealed class TimeLimitedStream : Stream
        {
            private readonly Stream _inner;
            private readonly TimeLimitedAttempt _attempt;

            public TimeLimitedStream(Stream inner, TimeLimitedAttempt attempt)
            {
                _inner = inner;
                _attempt = attempt;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _attempt.WithinLimitsAsync(() => _inner.ReadAsync(buffer, offset, count, cancellationToken), readingResponseBody: true);

            // The report parsers read synchronously, so this has to be held to the limits too.
            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}