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

    public partial class AutoThrottleHttpClient : HttpClient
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
            : this(new ResponseTimeLimitHandler(new HttpClientHandler()), ignoreRetryHeader, logger, clock)
        {
        }
        public AutoThrottleHttpClient(bool ignoreRetryHeader, ILogger logger, DelegatingHandler handler, IAutoThrottleHttpClientClock clock = null)
            : this(new ResponseTimeLimitHandler(handler), ignoreRetryHeader, logger, clock)
        {
        }

        public AutoThrottleHttpClient(HttpMessageHandler handler, ILogger logger, IAutoThrottleHttpClientClock clock = null)
            : this(new ResponseTimeLimitHandler(handler), false, logger, clock)
        {
        }

        private AutoThrottleHttpClient(ResponseTimeLimitHandler limits, bool ignoreRetryHeader, ILogger logger, IAutoThrottleHttpClientClock clock) : base(limits)
        {
            // HttpClient.Timeout covers a whole buffered download, however well it is progressing. The handler has the limits instead.
            Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            limits.Client = this;
            this.ignoreRetryHeader = ignoreRetryHeader;
            _logger = logger;
            _clock = clock ?? new SystemAutoThrottleHttpClientClock();
        }


        #endregion

        /// <summary>
        /// Execute a method that returns a HttpResponseMessage, with throttling retry logic.
        /// A tokenless attempt is not cancelled by this method, only by the limits on what this client sends: see <see cref="ResponseHeadersTimeoutSeconds"/>.
        /// </summary>
        public Task<HttpResponseMessage> ExecuteHttpCallWithThrottleRetries(Func<Task<HttpResponseMessage>> httpAction, string url, bool isReplayableIdempotentGet = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (httpAction is null)
            {
                throw new ArgumentNullException(nameof(httpAction));
            }

            return ExecuteHttpCallWithThrottleRetriesCore(_ => httpAction(), url, isReplayableIdempotentGet,
                cancellationToken, boundAttempt: false);
        }

        /// <summary>
        /// Execute a method that returns a HttpResponseMessage, with throttling retry logic.
        /// Pass the supplied token through to the HTTP send. The positive retry budget (3,600 seconds by default)
        /// covers every wait and attempt, and later reads of the body if the response is streamed.
        /// </summary>
        public Task<HttpResponseMessage> ExecuteHttpCallWithThrottleRetries(Func<CancellationToken, Task<HttpResponseMessage>> httpAction, string url, bool isReplayableIdempotentGet = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            return ExecuteHttpCallWithThrottleRetriesCore(httpAction, url, isReplayableIdempotentGet,
                cancellationToken, boundAttempt: true);
        }

        private async Task<HttpResponseMessage> ExecuteHttpCallWithThrottleRetriesCore(
            Func<CancellationToken, Task<HttpResponseMessage>> httpAction, string url, bool isReplayableIdempotentGet,
            CancellationToken cancellationToken, bool boundAttempt)
        {
            if (httpAction is null)
            {
                throw new ArgumentNullException(nameof(httpAction));
            }

            var startedUtc = _clock.UtcNow;
            _retriedRequestStartedUtc.Value = startedUtc;
            var attempt = 0;
            var responseTimeouts = 0;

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
                    var limit = ex as HttpResponseTimeoutException;
                    if (limit != null) responseTimeouts++;
                    var timedOut = limit != null || ex is TaskCanceledException;
                    var failure = (timedOut ? "HTTP attempt timed out" : $"Transient HTTP transport error ({ex.GetType().Name})") + $" calling {url}"
                        + (limit != null ? $" (limit={limit.LimitName}, {FormatDelay(limit.Limit)})" : string.Empty);
                    if (attempt >= MaxRetries || responseTimeouts > MaxResponseTimeoutRetries)
                    {
                        _logger.LogError($"{failure}. Giving up after {attempt} attempts.");
                        // A cancelled task, as when HttpClient.Timeout elapsed: paging treats an HttpRequestException as a page that
                        // failed and can keep the pages before it, but a timeout must fail the whole load.
                        if (timedOut)
                            throw new TaskCanceledException($"{failure}.", limit);
                        throw;
                    }

                    // One of our time limits surfaces as HttpResponseTimeoutException, a timeout below this client (such as a token
                    // request) as TaskCanceledException, and a transient socket/DNS blip as HttpRequestException thrown from the
                    // send itself before any response is received. None is an HTTP 429, so response-status retry logic never sees
                    // them; without retrying here they would abort a whole import section (or crash in DEBUG).
                    var delay = GetFallbackDelay(attempt);
                    var retry = limit != null ? $"timeout retry #{responseTimeouts} of {MaxResponseTimeoutRetries}" : $"attempt #{attempt} of {MaxRetries}";
                    _logger.LogWarning($"{failure}. Waiting {FormatDelay(delay)} before retry ({retry})...");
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
            var now = _clock.UtcNow;
            var budget = TimeSpan.FromSeconds(MaxTotalRetryBudgetSeconds);
            var budgetRemaining = budget > TimeSpan.Zero ? budget - (now - startedUtc) : (TimeSpan?)null;
            var limitRemaining = TimeLimit?.Invoke()?.AbandonAtUtc - now;
            if (budgetRemaining == null && limitRemaining == null)
                return await httpAction(cancellationToken).ConfigureAwait(false);

            var endsAtTimeLimit = limitRemaining.HasValue && !(budgetRemaining <= limitRemaining);
            var remaining = endsAtTimeLimit ? limitRemaining.Value : budgetRemaining.Value;
            var expired = endsAtTimeLimit
                ? (Exception)new HttpCallTimeLimitException(url, wasWaitingToRetry: false)
                : new HttpRetryBudgetExpiredException(url);
            if (remaining <= TimeSpan.Zero)
                throw expired;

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
                            throw expired;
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
                await WaitForDeadlineAsync(remaining, sendFinished).ConfigureAwait(false);
                if (!sendFinished.IsCancellationRequested)
                    attempt.Cancel();
            }
            catch (OperationCanceledException) when (sendFinished.IsCancellationRequested)
            {
                // The HTTP action reached its completion boundary; the timer is no longer needed.
            }
        }

        private async Task WaitForDeadlineAsync(TimeSpan remaining, CancellationToken cancellationToken)
        {
            if (_clock is IAutoThrottleHttpClientDeadlineClock deadlineClock)
            {
                await deadlineClock.WaitForDeadlineAsync(remaining, cancellationToken).ConfigureAwait(false);
                return;
            }

            // The limits are in seconds; Task.Delay on .NET Framework accepts at most int.MaxValue milliseconds.
            while (remaining > MaximumTimerDelay)
            {
                await Task.Delay(MaximumTimerDelay, cancellationToken).ConfigureAwait(false);
                remaining -= MaximumTimerDelay;
            }
            await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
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
            var timeLimit = TimeLimit?.Invoke();
            if (timeLimit != null && delay > timeLimit.NoWaitPastUtc - now)
            {
                if (publishSharedDeadline)
                {
                    TryAdd(now, delay, out var notBefore);
                    PublishSharedDeadline(notBefore);
                }

                _logger.LogInformation($"The {FormatDelay(delay)} wait before {url} can be called again would end after the caller's time limit, so the call is given up instead of waiting.");
                throw new HttpCallTimeLimitException(url, wasWaitingToRetry: true);
            }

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
                PublishSharedDeadline(deadline);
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

        private void PublishSharedDeadline(DateTimeOffset deadline)
        {
            lock (this)
            {
                if (!_nextCallEarliestTime.HasValue || _nextCallEarliestTime.Value < deadline)
                {
                    _nextCallEarliestTime = deadline;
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
        /// Transient failures worth retrying at the HTTP layer: an attempt that hit one of our time limits
        /// (<see cref="HttpResponseTimeoutException"/>), a timeout below this client, which surfaces as a
        /// <see cref="TaskCanceledException"/>, and a transient socket/DNS failure as an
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
        /// <summary>
        /// When set, calls made by this client also end with the caller's own time limit: see <see cref="HttpCallTimeLimit"/>.
        /// Asked before every request and wait, so the limit can start after the client is built. Null, the default, or an
        /// answer of null leaves only the retry budget.
        /// </summary>
        public Func<HttpCallTimeLimit> TimeLimit { get; set; }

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
        /// Total budget for one request, in seconds, defaulting to 3600. A positive budget bounds its attempts, its waits and
        /// reading the body, streamed or not. Retry-After is never shortened to fit the budget. A non-positive value still
        /// allows the first send if no wait is needed, held only to the headers and stall limits, but no retry delays.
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
