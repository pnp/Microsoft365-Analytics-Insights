using Microsoft.Extensions.Logging;
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace DataUtils.Http
{
    public interface IAutoThrottleHttpClientClock
    {
        DateTimeOffset UtcNow { get; }
        Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
    }

    internal interface IAutoThrottleHttpClientDeadlineClock : IAutoThrottleHttpClientClock
    {
        Task WaitForDeadlineAsync(TimeSpan delay, CancellationToken cancellationToken);
    }

    public sealed class SystemAutoThrottleHttpClientClock : IAutoThrottleHttpClientClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            return Task.Delay(delay, cancellationToken);
        }
    }

    public class AutoThrottleHttpClient : HttpClient
    {
        #region Constructor, Props, and Privates

        const string THROTTLE_ERROR = "Throttle error";
        private static readonly TimeSpan MinimumRetryDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaximumTimerDelay = TimeSpan.FromMilliseconds(int.MaxValue);

        private readonly bool ignoreRetryHeader;
        private readonly IAutoThrottleHttpClientClock _clock;
        protected readonly ILogger _logger;
        private DateTimeOffset? _nextCallEarliestTime = null;
        private int _concurrentCalls = 0, _throttledCalls = 0, _completedCalls = 0;
        private int _maxRetries = 10;
        private int _maxTotalRetryBudgetSeconds = 3600;
        private object _concurrentCallsObj = new object(), _throttledCallsObject = new object(), _completedCallsObject = new object(), _maxRetriesObj = new object();


        public AutoThrottleHttpClient(bool ignoreRetryHeader, ILogger logger, IAutoThrottleHttpClientClock clock = null)
        {
            Timeout = TimeSpan.FromHours(1);
            this.ignoreRetryHeader = ignoreRetryHeader;
            _logger = logger;
            _clock = clock ?? new SystemAutoThrottleHttpClientClock();
        }
        public AutoThrottleHttpClient(bool ignoreRetryHeader, ILogger logger, DelegatingHandler handler, IAutoThrottleHttpClientClock clock = null) : base(handler)
        {
            Timeout = TimeSpan.FromHours(1);
            this.ignoreRetryHeader = ignoreRetryHeader;
            _logger = logger;
            _clock = clock ?? new SystemAutoThrottleHttpClientClock();
        }

        public AutoThrottleHttpClient(HttpMessageHandler handler, ILogger logger, IAutoThrottleHttpClientClock clock = null) : base(handler)
        {
            Timeout = TimeSpan.FromHours(1);
            _logger = logger;
            _clock = clock ?? new SystemAutoThrottleHttpClientClock();
        }


        #endregion

        /// <summary>
        /// Execute a method that returns a HttpResponseMessage, with throttling retry logic.
        /// A tokenless attempt cannot be cancelled by the retry budget; only waits are checked.
        /// </summary>
        public Task<HttpResponseMessage> ExecuteHttpCallWithThrottleRetries(Func<Task<HttpResponseMessage>> httpAction, string url, bool isReplayableIdempotentGet = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (httpAction is null)
            {
                throw new ArgumentNullException(nameof(httpAction));
            }

            return ExecuteHttpCallWithThrottleRetriesCore(_ => httpAction(), url, isReplayableIdempotentGet,
                cancellationToken, _clock.UtcNow, boundAttempt: false);
        }

        /// <summary>
        /// Execute a method that returns a HttpResponseMessage, with throttling retry logic.
        /// Pass the supplied token through to the HTTP send. The positive retry budget (3,600 seconds by default)
        /// covers waits and cancellation-aware attempts until the task returns (headers or buffered content),
        /// not later body reads or parsing.
        /// </summary>
        public Task<HttpResponseMessage> ExecuteHttpCallWithThrottleRetries(Func<CancellationToken, Task<HttpResponseMessage>> httpAction, string url, bool isReplayableIdempotentGet = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            return ExecuteHttpCallWithThrottleRetriesCore(httpAction, url, isReplayableIdempotentGet,
                cancellationToken, _clock.UtcNow, boundAttempt: true);
        }

        /// <summary>
        /// A streamed GET shares one positive retry budget (3,600 seconds by default) across header retries,
        /// waits and body consumption. Once the final headers arrive, a body timeout fails the read, not a new attempt.
        /// </summary>
        protected async Task<T> ReadStreamedResponseWithThrottleRetries<T>(string url, Func<HttpResponseMessage, Task<T>> readBody)
        {
            if (string.IsNullOrEmpty(url))
                throw new ArgumentException("A streamed request needs a URL.", nameof(url));

            var startedUtc = _clock.UtcNow;
            using (var response = await ExecuteHttpCallWithThrottleRetriesCore(
                ct => GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct),
                url, true, CancellationToken.None, startedUtc, boundAttempt: true).ConfigureAwait(false))
            {
                var budget = TimeSpan.FromSeconds(MaxTotalRetryBudgetSeconds);
                if (budget <= TimeSpan.Zero)
                    return await readBody(response).ConfigureAwait(false);

                var remaining = budget - (_clock.UtcNow - startedUtc);
                if (remaining <= TimeSpan.Zero)
                    throw new HttpRetryBudgetExpiredException(GraphEndpointTemplate.Redact(url), readingResponseBody: true);

                using (var readDeadline = new CancellationTokenSource())
                using (var readFinished = new CancellationTokenSource())
                // .NET Framework response stream reads already in progress do not observe cancellation tokens.
                using (readDeadline.Token.Register(response.Dispose))
                {
                    var expiration = CancelAtDeadlineAsync(remaining, readDeadline, readFinished.Token);
                    try
                    {
                        T result;
                        try
                        {
                            readDeadline.Token.ThrowIfCancellationRequested();
                            result = await readBody(response).ConfigureAwait(false);
                        }
                        finally
                        {
                            readFinished.Cancel();
                            await expiration.ConfigureAwait(false);
                        }
                        readDeadline.Token.ThrowIfCancellationRequested(); // Closing a stalled stream can look like EOF.
                        return result;
                    }
                    catch (Exception) when (readDeadline.IsCancellationRequested)
                    {
                        throw new HttpRetryBudgetExpiredException(GraphEndpointTemplate.Redact(url), readingResponseBody: true);
                    }
                }
            }
        }

        private async Task<HttpResponseMessage> ExecuteHttpCallWithThrottleRetriesCore(
            Func<CancellationToken, Task<HttpResponseMessage>> httpAction, string url, bool isReplayableIdempotentGet,
            CancellationToken cancellationToken, DateTimeOffset startedUtc, bool boundAttempt)
        {
            if (httpAction is null)
            {
                throw new ArgumentNullException(nameof(httpAction));
            }

            var attempt = 0;

            // Everything below only logs the URL (or puts it in an exception message), and a Graph URL carries UPNs, object ids and
            // delta or skip tokens, so only its endpoint shape is ever used from here on.
            url = GraphEndpointTemplate.Redact(url);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WaitForSharedRetryDeadline(startedUtc, url, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                lock (_concurrentCallsObj)
                {
                    _concurrentCalls++;
                }

                HttpResponseMessage response;
                try
                {
                    try
                    {
                        attempt++;
                        response = boundAttempt
                            ? await SendWithinRetryBudget(httpAction, startedUtc, url, cancellationToken)
                            : await httpAction(cancellationToken);
                    }
                    finally
                    {
                        lock (_concurrentCallsObj)
                        {
                            _concurrentCalls--;
                        }
                    }
                }
                catch (Exception ex) when (IsTransientException(ex) && !cancellationToken.IsCancellationRequested)
                {
                    // Exception messages from the transport may carry the raw request URI or tokens.
                    var timedOut = ex is TaskCanceledException;
                    var failure = timedOut ? "HTTP attempt timed out" : $"Transient HTTP transport error ({ex.GetType().Name})";
                    if (attempt >= MaxRetries)
                    {
                        _logger.LogError($"{failure} calling {url}. Giving up after {MaxRetries} attempts.");
                        if (timedOut)
                            throw new TaskCanceledException($"{failure} calling {url}.");
                        throw;
                    }

                    // A client-side HTTP timeout (HttpClient.Timeout elapsed) surfaces as TaskCanceledException,
                    // and a transient socket/DNS blip as HttpRequestException thrown from the send itself before
                    // any response is received. Neither is an HTTP 429, so response-status retry logic never sees
                    // them; without retrying here they would abort a whole import section (or crash in DEBUG).
                    var delay = GetFallbackDelay(attempt);
                    _logger.LogWarning($"{failure} calling {url}. Waiting {FormatDelay(delay)} before retry (attempt #{attempt} of {MaxRetries})...");
                    await DelayWithinRetryBudget(delay, startedUtc, url, publishSharedDeadline: false, cancellationToken: cancellationToken);
                    continue;
                }

                if (!IsRetryableResponse(response, isReplayableIdempotentGet))
                {
                    lock (_completedCallsObject)
                    {
                        _completedCalls++;
                    }

                    return response;
                }

                lock (_throttledCallsObject)
                {
                    _throttledCalls++;
                }

                // Enforce the retry budget on EVERY 429, not just the ones without a 'retry-after'
                // header. Graph almost always sends that header, so the previous shape only counted
                // retries and never stopped: a persistently throttled endpoint looped forever, blocking
                // the calling import section indefinitely.
                if (attempt >= MaxRetries)
                {
                    _logger.LogError($"Retryable HTTP {(int)response.StatusCode} from {url}. Maximum retry attempts {MaxRetries} reached; giving up.");
                    try
                    {
                        response.EnsureSuccessStatusCode();
                    }
                    finally
                    {
                        response.Dispose();
                    }
                }

                var delayNeeded = GetRetryDelay(response, attempt, url);
                try
                {
                    await DelayWithinRetryBudget(delayNeeded.Delay, startedUtc, url, delayNeeded.PublishSharedDeadline, cancellationToken);
                }
                finally
                {
                    // This response is being discarded, so release it before looping or when cancellation stops
                    // the loop. It matters for callers that request HttpCompletionOption.ResponseHeadersRead
                    // (the Copilot CSV report downloads): the body is still unread, so without this each retry
                    // leaks a connection.
                    response.Dispose();
                }
            }
        }

        private async Task<HttpResponseMessage> SendWithinRetryBudget(
            Func<CancellationToken, Task<HttpResponseMessage>> httpAction, DateTimeOffset startedUtc, string url,
            CancellationToken cancellationToken)
        {
            var budget = TimeSpan.FromSeconds(MaxTotalRetryBudgetSeconds);
            if (budget <= TimeSpan.Zero)
                return await httpAction(cancellationToken).ConfigureAwait(false);

            var remaining = budget - (_clock.UtcNow - startedUtc);
            if (remaining <= TimeSpan.Zero)
                throw new HttpRetryBudgetExpiredException(url);

            using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var sendFinished = new CancellationTokenSource())
            {
                var expiration = CancelAtDeadlineAsync(remaining, attempt, sendFinished.Token);
                HttpResponseMessage response = null;
                try
                {
                    try
                    {
                        attempt.Token.ThrowIfCancellationRequested();
                        response = await httpAction(attempt.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        sendFinished.Cancel();
                        await expiration.ConfigureAwait(false);
                    }
                    attempt.Token.ThrowIfCancellationRequested();
                    return response;
                }
                catch (Exception ex)
                {
                    response?.Dispose();
                    if (attempt.IsCancellationRequested && (ex is OperationCanceledException || ex is HttpRequestException))
                    {
                        if (!cancellationToken.IsCancellationRequested)
                            throw new HttpRetryBudgetExpiredException(url);
                        if (!(ex is OperationCanceledException))
                            cancellationToken.ThrowIfCancellationRequested();
                    }
                    throw;
                }
            }
        }

        private async Task CancelAtDeadlineAsync(TimeSpan remaining, CancellationTokenSource attempt, CancellationToken sendFinished)
        {
            try
            {
                if (_clock is IAutoThrottleHttpClientDeadlineClock deadlineClock)
                {
                    await deadlineClock.WaitForDeadlineAsync(remaining, sendFinished).ConfigureAwait(false);
                }
                else
                {
                    // The budget is in seconds; Task.Delay on .NET Framework accepts at most int.MaxValue milliseconds.
                    while (remaining > MaximumTimerDelay)
                    {
                        await Task.Delay(MaximumTimerDelay, sendFinished).ConfigureAwait(false);
                        remaining -= MaximumTimerDelay;
                    }
                    await Task.Delay(remaining, sendFinished).ConfigureAwait(false);
                }

                if (!sendFinished.IsCancellationRequested)
                    attempt.Cancel();
            }
            catch (OperationCanceledException) when (sendFinished.IsCancellationRequested)
            {
                // The HTTP action reached its completion boundary; the timer is no longer needed.
            }
        }

        /// <summary>A send or streamed body ran out of the total retry budget, rather than receiving a throttling response.</summary>
        public sealed class HttpRetryBudgetExpiredException : HttpRequestException
        {
            internal HttpRetryBudgetExpiredException(string endpoint, bool readingResponseBody = false)
                : base(readingResponseBody
                    ? $"HTTP retry budget exhausted while reading the response body from {endpoint}."
                    : $"HTTP retry budget exhausted calling {endpoint}.",
                    new TimeoutException("The total HTTP retry deadline elapsed."))
            {
            }
        }

        private async Task WaitForSharedRetryDeadline(DateTimeOffset startedUtc, string url, CancellationToken cancellationToken)
        {
            while (true)
            {
                DateTimeOffset? earliest;
                lock (this)
                {
                    earliest = _nextCallEarliestTime;
                    if (earliest.HasValue && earliest.Value <= _clock.UtcNow)
                    {
                        _nextCallEarliestTime = null;
                        earliest = null;
                    }
                }

                if (!earliest.HasValue)
                {
                    return;
                }

                var delay = earliest.Value - _clock.UtcNow;
                if (delay < MinimumRetryDelay)
                {
                    delay = MinimumRetryDelay;
                }

                lock (_throttledCallsObject)
                {
                    _throttledCalls++;
                }

                await DelayWithinRetryBudget(delay, startedUtc, url, publishSharedDeadline: false, cancellationToken: cancellationToken);
            }
        }

        private RetryDelayDecision GetRetryDelay(HttpResponseMessage response, int attempt, string url)
        {
            int? retryAfterSeconds = null;
            if (!ignoreRetryHeader)
            {
                retryAfterSeconds = response.GetRetryAfterHeaderSeconds(_clock.UtcNow);
            }

            if (retryAfterSeconds.HasValue)
            {
                var delay = TimeSpan.FromSeconds(retryAfterSeconds.Value);
                if (delay < MinimumRetryDelay)
                {
                    _logger.LogInformation($"Retryable HTTP {(int)response.StatusCode} from {url}. 'retry-after' was due now/past; using {FormatDelay(MinimumRetryDelay)} minimum retry delay for attempt #{attempt}.");
                    return new RetryDelayDecision(MinimumRetryDelay, ShouldPublishSharedDeadline(response, hasRetryAfterHeader: true));
                }

                _logger.LogInformation($"Retryable HTTP {(int)response.StatusCode} from {url}. Waiting full 'retry-after' delay of {FormatDelay(delay)} for attempt #{attempt}.");
                return new RetryDelayDecision(delay, ShouldPublishSharedDeadline(response, hasRetryAfterHeader: true));
            }

            var fallback = GetFallbackDelay(attempt);
            _logger.LogInformation($"Retryable HTTP {(int)response.StatusCode} from {url} without a usable 'retry-after'. Waiting {FormatDelay(fallback)} before attempt #{attempt + 1}...");
            return new RetryDelayDecision(fallback, ShouldPublishSharedDeadline(response, hasRetryAfterHeader: false));
        }

        private static TimeSpan GetFallbackDelay(int attempt)
        {
            var seconds = Math.Max(1, attempt * 2);
            return TimeSpan.FromSeconds(seconds);
        }

        private async Task DelayWithinRetryBudget(TimeSpan delay, DateTimeOffset startedUtc, string url, bool publishSharedDeadline, CancellationToken cancellationToken)
        {
            if (delay < MinimumRetryDelay)
            {
                delay = MinimumRetryDelay;
            }

            var now = _clock.UtcNow;
            var elapsed = now - startedUtc;
            var budget = TimeSpan.FromSeconds(Math.Max(0, MaxTotalRetryBudgetSeconds));
            var remaining = budget - elapsed;

            if (remaining < TimeSpan.Zero || delay > remaining)
            {
                _logger.LogError($"Retry deadline for {url} is {FormatDelay(delay)} away, exceeding the remaining retry budget of {FormatDelay(remaining)}. Not retrying before the server's not-before time.");
                throw new HttpRequestException($"Retry deadline for {url} exceeds the remaining retry budget; not retrying before the server's not-before time.");
            }

            DateTimeOffset deadline;
            if (!TryAdd(now, delay, out deadline))
            {
                _logger.LogError($"Retry deadline for {url} is too large to represent. Not retrying before the server's not-before time.");
                throw new HttpRequestException($"Retry deadline for {url} is too large to represent.");
            }

            if (publishSharedDeadline)
            {
                lock (this)
                {
                    if (!_nextCallEarliestTime.HasValue || _nextCallEarliestTime.Value < deadline)
                    {
                        _nextCallEarliestTime = deadline;
                    }
                }
            }

            try
            {
                await _clock.DelayAsync(delay, cancellationToken);
            }
            finally
            {
                if (publishSharedDeadline)
                {
                    lock (this)
                    {
                        if (_nextCallEarliestTime.HasValue && _nextCallEarliestTime.Value <= _clock.UtcNow)
                        {
                            _nextCallEarliestTime = null;
                        }
                    }
                }
            }
        }

        private static bool TryAdd(DateTimeOffset value, TimeSpan delay, out DateTimeOffset result)
        {
            try
            {
                result = value.Add(delay);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                result = DateTimeOffset.MaxValue;
                return false;
            }
        }

        private static bool IsRetryableResponse(HttpResponseMessage response, bool isReplayableIdempotentGet)
        {
            if (response == null)
            {
                return false;
            }

            if ((int)response.StatusCode == 429)
            {
                return true;
            }

            if (!isReplayableIdempotentGet)
            {
                return false;
            }

            return response.StatusCode == HttpStatusCode.BadGateway
                || response.StatusCode == HttpStatusCode.ServiceUnavailable
                || response.StatusCode == HttpStatusCode.GatewayTimeout;
        }

        private static bool ShouldPublishSharedDeadline(HttpResponseMessage response, bool hasRetryAfterHeader)
        {
            if ((int)response.StatusCode == 429)
            {
                return true;
            }

            // A 503 Retry-After is an explicit service not-before signal, so share it across the client. Guessed
            // fallback delays for 502/503/504 are scoped only to the replayed GET: one flaky endpoint should not
            // stall unrelated requests on the same ManualGraphCallClient.
            return response.StatusCode == HttpStatusCode.ServiceUnavailable && hasRetryAfterHeader;
        }

        private struct RetryDelayDecision
        {
            public RetryDelayDecision(TimeSpan delay, bool publishSharedDeadline)
            {
                Delay = delay;
                PublishSharedDeadline = publishSharedDeadline;
            }

            public TimeSpan Delay { get; }
            public bool PublishSharedDeadline { get; }
        }

        private static string FormatDelay(TimeSpan delay)
        {
            if (delay < TimeSpan.Zero)
            {
                delay = TimeSpan.Zero;
            }

            if (delay.TotalSeconds >= 1)
            {
                return $"{delay.TotalSeconds:N0}s";
            }

            return $"{delay.TotalMilliseconds:N0}ms";
        }

        /// <summary>
        /// Transient failures worth retrying at the HTTP layer: a client-side timeout (HttpClient.Timeout
        /// elapsed) surfaces as a <see cref="TaskCanceledException"/>, and a transient socket/DNS failure as an
        /// <see cref="HttpRequestException"/> thrown from the send itself. HTTP status codes are handled
        /// separately via the response status code. A caller-requested cancellation also surfaces as
        /// <see cref="TaskCanceledException"/>, so callers must check their own token before treating this as
        /// transient; caller cancellation propagates immediately and does not consume another retry.
        /// </summary>
        private static bool IsTransientException(Exception ex)
        {
            return ex is TaskCanceledException || (ex is HttpRequestException && !(ex is HttpRetryBudgetExpiredException));
        }

        #region Props
        public int MaxRetries
        {
            get
            {
                lock (_maxRetriesObj)
                {
                    return _maxRetries;
                }
            }
            set
            {
                lock (_maxRetriesObj)
                {
                    _maxRetries = value;
                }
            }
        }

        /// <summary>
        /// Total retry budget, in seconds, defaulting to 3600. A positive budget bounds waits and token-aware HTTP
        /// sends but not a body streamed after the send completes. Retry-After is never shortened to fit the budget.
        /// A non-positive value still allows the first send if no wait is needed, but no retry delays.
        /// </summary>
        public int MaxTotalRetryBudgetSeconds
        {
            get
            {
                lock (_maxRetriesObj)
                {
                    return _maxTotalRetryBudgetSeconds;
                }
            }
            set
            {
                lock (_maxRetriesObj)
                {
                    _maxTotalRetryBudgetSeconds = value;
                }
            }
        }

        [Obsolete("Use MaxTotalRetryBudgetSeconds. Retry-After values are no longer clipped to this property; it now forwards to the total retry budget.")]
        public int MaxRetryAfterWaitSeconds
        {
            get { return MaxTotalRetryBudgetSeconds; }
            set { MaxTotalRetryBudgetSeconds = value; }
        }
        public int ConcurrentCalls
        {
            get
            {
                lock (_concurrentCallsObj)
                {
                    return _concurrentCalls;
                }
            }
        }
        public int ThrottledCalls
        {
            get
            {
                lock (_throttledCallsObject)
                {
                    return _throttledCalls;
                }
            }
        }

        public int CompletedCalls
        {
            get
            {
                lock (_completedCallsObject)
                {
                    return _completedCalls;
                }
            }
        }
        #endregion
    }
}
