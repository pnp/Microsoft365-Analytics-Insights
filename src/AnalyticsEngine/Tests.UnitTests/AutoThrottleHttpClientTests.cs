using DataUtils;
using DataUtils.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Tests.UnitTests.FakeLoaderClasses;

namespace Tests.UnitTests
{
    [TestClass]
    public class AutoThrottleHttpClientTests
    {
        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_HonoursFullRetryAfterWithoutClipping()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, HeaderStatus((HttpStatusCode)429, "Retry-After", "600"), Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 900))
            using (var response = await client.GetAsyncWithThrottleRetries("https://contoso.example/throttled", AnalyticsLogger.ConsoleOnlyTracer()))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            AssertAttemptOffsets(clock, handler, 0, 600);
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_HonoursCostManagementRateLimitRetryAfter()
        {
            // Microsoft Cost Management throttles with its own x-ms-ratelimit-*-retry-after headers rather than the
            // standard Retry-After. Ignoring them meant a 2-second fallback that retried straight into the same
            // limit until the retry budget ran out, failing the scope on every cycle.
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock,
                HeaderStatus((HttpStatusCode)429, "x-ms-ratelimit-microsoft.costmanagement-qpu-retry-after", "45"),
                Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 300))
            using (var response = await client.GetAsyncWithThrottleRetries("https://contoso.example/costs", AnalyticsLogger.ConsoleOnlyTracer()))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            AssertAttemptOffsets(clock, handler, 0, 45);
        }

        [TestMethod]
        public void GetRetryAfterHeaderSeconds_TakesTheLongestOfEveryRateLimitHint()
        {
            using (var response = new HttpResponseMessage((HttpStatusCode)429))
            {
                response.Headers.TryAddWithoutValidation("Retry-After", "10");
                response.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-entity-retry-after", "20");
                response.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-qpu-retry-after", "45");
                response.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.consumption-retry-after", "30");

                // A remaining-quota counter, not a delay: it must never be read as one.
                response.Headers.TryAddWithoutValidation("x-ms-ratelimit-remaining-subscription-reads", "11999");

                Assert.AreEqual(45, response.GetRetryAfterHeaderSeconds(),
                    "Each hint names a separate limit, so the longest must have elapsed before a retry can succeed.");
            }
        }

        [TestMethod]
        public void GetRetryAfterHeaderSeconds_ReadsTheSpecDocumentedConsumptionHeaderAlone()
        {
            using (var response = new HttpResponseMessage((HttpStatusCode)429))
            {
                response.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.consumption-retry-after", "30");

                Assert.AreEqual(30, response.GetRetryAfterHeaderSeconds());
            }
        }

        [TestMethod]
        public void GetRetryAfterHeaderSeconds_IgnoresMalformedRateLimitHints()
        {
            using (var malformedOnly = new HttpResponseMessage((HttpStatusCode)429))
            {
                malformedOnly.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-qpu-retry-after", "soon");

                Assert.IsNull(malformedOnly.GetRetryAfterHeaderSeconds(),
                    "An unparseable hint must fall through to the bounded fallback, not be read as zero.");
            }

            using (var withStandard = new HttpResponseMessage((HttpStatusCode)429))
            {
                withStandard.Headers.TryAddWithoutValidation("Retry-After", "7");
                withStandard.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-qpu-retry-after", "-5");

                Assert.AreEqual(7, withStandard.GetRetryAfterHeaderSeconds());
            }
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_DelayShorterThanBudgetStillWaitsFullDelay()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, HeaderStatus((HttpStatusCode)429, "Retry-After", "30"), Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 120))
            using (var response = await client.GetAsyncWithThrottleRetries("https://contoso.example/throttled", AnalyticsLogger.ConsoleOnlyTracer()))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            AssertAttemptOffsets(clock, handler, 0, 30);
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_HonoursHttpDateRetryAfter()
        {
            var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var clock = new FakeRetryClock(start);
            var retryAt = start.AddSeconds(120).UtcDateTime.ToString("r");
            var handler = SequencedHandler.FromStatuses(clock, HeaderStatus((HttpStatusCode)429, "Retry-After", retryAt), Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 300))
            using (var response = await client.GetAsyncWithThrottleRetries("https://contoso.example/throttled", AnalyticsLogger.ConsoleOnlyTracer()))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            AssertAttemptOffsets(clock, handler, 0, 120);
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_DelayBeyondBudgetFailsWithoutEarlyRetry()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, HeaderStatus((HttpStatusCode)429, "Retry-After", "600"), Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 180))
            {
                await AssertThrowsAsync<HttpRequestException>(() => client.GetAsyncWithThrottleRetries("https://contoso.example/throttled", AnalyticsLogger.ConsoleOnlyTracer()));
            }

            AssertAttemptOffsets(clock, handler, 0);
            Assert.AreEqual(TimeSpan.Zero, clock.Elapsed, "The client must not shorten the server's deadline to fit the local budget.");
        }

        [TestMethod]
        public async Task TimeLimit_AWaitThatWouldOutlastIt_IsGivenUpAtOnce_AndSoIsEveryCallBehindTheSameWait()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock,
                HeaderStatus((HttpStatusCode)429, "Retry-After", "60"), Status(HttpStatusCode.OK),
                HeaderStatus((HttpStatusCode)429, "Retry-After", "600"), Status(HttpStatusCode.OK));
            var limit = new HttpCallTimeLimit(clock.UtcNow.AddMinutes(5), clock.UtcNow.AddMinutes(10));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 3600))
            {
                client.TimeLimit = () => limit;
                Task<HttpResponseMessage> Get() => client.GetAsyncWithThrottleRetries("https://contoso.example/throttled", AnalyticsLogger.ConsoleOnlyTracer());

                using (var response = await Get())
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "A wait that ends in time is still honoured.");

                Assert.IsTrue((await AssertThrowsAsync<HttpCallTimeLimitException>(Get)).WasWaitingToRetry);
                Assert.IsTrue((await AssertThrowsAsync<HttpCallTimeLimitException>(Get)).WasWaitingToRetry);

                AssertAttemptOffsets(clock, handler, 0, 60, 60);
                Assert.AreEqual(TimeSpan.FromSeconds(60), clock.Elapsed, "Neither call waited, and the second was not sent before Graph allows it.");
                Assert.AreEqual(0, client.ConcurrentCalls);
            }
        }

        [DataTestMethod]
        [DataRow(0, DisplayName = "No retry budget")]
        [DataRow(3600, DisplayName = "Retry budget longer than the limit")]
        public async Task TimeLimit_ARequestStillUnanswered_IsCancelledWhenItsGraceEnds(int retryBudgetSeconds)
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var limit = new HttpCallTimeLimit(clock.UtcNow.AddMinutes(5), clock.UtcNow.AddMinutes(10));
            using (var client = NewClient(new StalledHandler(clock), clock, retryBudgetSeconds))
            {
                client.TimeLimit = () => limit;
                var call = client.GetAsyncWithThrottleRetries("https://contoso.example/stalled", AnalyticsLogger.ConsoleOnlyTracer());

                clock.Advance(TimeSpan.FromMinutes(9));
                Assert.IsFalse(call.IsCompleted, "Work in flight at the limit is given time to finish.");
                clock.Advance(TimeSpan.FromMinutes(1));

                Assert.IsFalse((await AssertThrowsAsync<HttpCallTimeLimitException>(() => call)).WasWaitingToRetry);
            }
        }

        [DataTestMethod]
        [DataRow(HttpCompletionOption.ResponseHeadersRead)]
        [DataRow(HttpCompletionOption.ResponseContentRead)]
        public async Task ExecuteHttpCallWithThrottleRetries_StalledRetryUsesOnlyTheRemainingBudget(HttpCompletionOption completionOption)
        {
            const string url = "https://graph.microsoft.com/v1.0/users/contoso@example.invalid/messages?$skiptoken=SYNTHETIC";
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var throttledContent = new DisposalTrackingContent();
            var retryContent = new PausedBodyContent();
            var handler = new PausedRetryHandler(clock, "9", throttledContent,
                completionOption == HttpCompletionOption.ResponseContentRead ? retryContent : null);

            using (retryContent)
            using (var client = NewClient(handler, clock, retryBudgetSeconds: 10))
            {
                var call = client.GetAsyncWithThrottleRetries(url, completionOption, AnalyticsLogger.ConsoleOnlyTracer());
                AssertAttemptOffsets(clock, handler, 0, 9);
                Assert.AreEqual(1, client.ConcurrentCalls);
                Assert.IsTrue(throttledContent.Disposed, "Release the throttled response before the retry starts.");

                clock.Advance(TimeSpan.FromMilliseconds(999));
                Assert.IsFalse(handler.RetryToken.IsCancellationRequested, "Do not shorten the remaining budget.");
                clock.Advance(TimeSpan.FromMilliseconds(1));
                Assert.IsTrue(handler.RetryToken.IsCancellationRequested, "Cancel the actual transport, not just its waiter.");

                var error = await AssertThrowsAsync<HttpRequestException>(() => call);
                Assert.IsInstanceOfType(error.InnerException, typeof(TimeoutException));
                Assert.IsFalse(error.Message.Contains("contoso@example.invalid") || error.Message.Contains("SYNTHETIC"));
                Assert.AreEqual(0, client.ConcurrentCalls);
                Assert.AreEqual(1, client.ThrottledCalls, "The cancelled send is not another throttle.");
                Assert.AreEqual(0, client.CompletedCalls);
                if (completionOption == HttpCompletionOption.ResponseContentRead)
                    Assert.IsTrue(retryContent.Disposed, "A failed buffer read must release the response.");
                AssertAttemptOffsets(clock, handler, 0, 9);
            }
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_DoesNotStartARetryAtTheDeadline()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, HeaderStatus((HttpStatusCode)429, "Retry-After", "10"), Status(HttpStatusCode.OK));
            using (var client = NewClient(handler, clock, retryBudgetSeconds: 10))
            {
                await AssertThrowsAsync<HttpRequestException>(() => client.GetAsyncWithThrottleRetries(
                    "https://contoso.example/throttled", AnalyticsLogger.ConsoleOnlyTracer()));
                AssertAttemptOffsets(clock, handler, 0);
                Assert.AreEqual(TimeSpan.FromSeconds(10), clock.Elapsed);
            }
        }

        [DataTestMethod]
        [DataRow(HttpCompletionOption.ResponseHeadersRead)]
        [DataRow(HttpCompletionOption.ResponseContentRead)]
        [Timeout(10000)]
        public async Task ExecuteHttpCallWithThrottleRetries_SlowLegalResponseRemainsReadable(HttpCompletionOption completionOption)
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var throttledContent = new DisposalTrackingContent();
            var retryContent = new PausedBodyContent();
            var handler = new PausedRetryHandler(clock, "9", throttledContent, retryContent);

            // A streamed body still has to fit in the total budget; a buffered one is complete once the call returns.
            var retryBudgetSeconds = completionOption == HttpCompletionOption.ResponseContentRead ? 30 : 40;
            using (var client = NewClient(handler, clock, retryBudgetSeconds))
            {
                var call = client.GetAsyncWithThrottleRetries("https://contoso.example/reports", completionOption,
                    AnalyticsLogger.ConsoleOnlyTracer());
                clock.Advance(TimeSpan.FromSeconds(10));
                retryContent.FirstChunk.TrySetResult(true);
                clock.Advance(TimeSpan.FromSeconds(10));
                if (completionOption == HttpCompletionOption.ResponseContentRead)
                {
                    Assert.IsFalse(call.IsCompleted, "Buffered callers still await the entire response.");
                    retryContent.FinalChunk.TrySetResult(true);
                }

                using (var response = await call)
                {
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    clock.Advance(TimeSpan.FromSeconds(2));
                    Assert.IsFalse(handler.RetryToken.IsCancellationRequested, "The send deadline must stop at its completion boundary.");
                    retryContent.FinalChunk.TrySetResult(true);
                    Assert.AreEqual("OK", await response.Content.ReadAsStringAsync());
                    Assert.IsFalse(retryContent.Disposed);
                }
                Assert.IsTrue(retryContent.Disposed);
                Assert.AreEqual(0, client.ConcurrentCalls);
                Assert.AreEqual(1, client.CompletedCalls);
                AssertAttemptOffsets(clock, handler, 0, 9);
            }
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task ExecuteHttpCallWithThrottleRetries_PreservesLegacyAttemptWithNoSendBudget(bool tokenAware)
        {
            const string url = "https://contoso.example/reports";
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, () =>
            {
                clock.Advance(TimeSpan.FromSeconds(15));
                return new HttpResponseMessage(HttpStatusCode.OK);
            });

            using (var client = NewClient(handler, clock, retryBudgetSeconds: tokenAware ? 0 : 10))
            using (var response = tokenAware
                ? await client.ExecuteHttpCallWithThrottleRetries(ct => client.GetAsync(url, ct), url)
                : await client.ExecuteHttpCallWithThrottleRetries(() => client.GetAsync(url), url))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(1, client.CompletedCalls);
            }
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_RepeatedRetryAfterHintsEachSetANewDeadline()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock,
                HeaderStatus((HttpStatusCode)429, "Retry-After", "10"),
                HeaderStatus((HttpStatusCode)429, "Retry-After", "20"),
                Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 60))
            using (var response = await client.GetAsyncWithThrottleRetries("https://contoso.example/throttled", AnalyticsLogger.ConsoleOnlyTracer()))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            AssertAttemptOffsets(clock, handler, 0, 10, 30);
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_MissingMalformedZeroAndPastRetryAfterUseBoundedFallbacks()
        {
            var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var clock = new FakeRetryClock(start);
            var past = start.AddSeconds(-10).UtcDateTime.ToString("r");
            var handler = SequencedHandler.FromStatuses(clock,
                Status((HttpStatusCode)429),
                HeaderStatus((HttpStatusCode)429, "Retry-After", "not-a-date"),
                HeaderStatus((HttpStatusCode)429, "Retry-After", "0"),
                HeaderStatus((HttpStatusCode)429, "Retry-After", past),
                Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 60))
            using (var response = await client.GetAsyncWithThrottleRetries("https://contoso.example/throttled", AnalyticsLogger.ConsoleOnlyTracer()))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            AssertAttemptOffsets(clock, handler, 0, 2, 6, 7, 8);
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_VeryLargeRetryAfterFailsSafelyWithoutOverflowOrBusyLoop()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, HeaderStatus((HttpStatusCode)429, "Retry-After", "999999999999"), Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 3600))
            {
                await AssertThrowsAsync<HttpRequestException>(() => client.GetAsyncWithThrottleRetries("https://contoso.example/throttled", AnalyticsLogger.ConsoleOnlyTracer()));
            }

            AssertAttemptOffsets(clock, handler, 0);
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_CancellationDuringBackoffStopsBeforeNextAttempt()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, HeaderStatus((HttpStatusCode)429, "Retry-After", "600"), Status(HttpStatusCode.OK));
            using (var cts = new CancellationTokenSource())
            {
                clock.BeforeDelay = (delay, token) => cts.Cancel();

                using (var client = NewClient(handler, clock, retryBudgetSeconds: 900))
                {
                    await AssertThrowsAsync<OperationCanceledException>(() => client.GetAsyncWithThrottleRetries("https://contoso.example/throttled", AnalyticsLogger.ConsoleOnlyTracer(), cts.Token));
                }
            }

            AssertAttemptOffsets(clock, handler, 0);
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_CancellationDuringBackoffDisposesHeadersReadResponse()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var content = new DisposalTrackingContent();
            var handler = SequencedHandler.FromStatuses(clock, () =>
            {
                var response = new HttpResponseMessage((HttpStatusCode)429) { Content = content };
                response.Headers.TryAddWithoutValidation("Retry-After", "600");
                return response;
            }, Status(HttpStatusCode.OK));

            using (var cts = new CancellationTokenSource())
            {
                clock.BeforeDelay = (delay, token) => cts.Cancel();

                using (var client = NewClient(handler, clock, retryBudgetSeconds: 900))
                {
                    await AssertThrowsAsync<OperationCanceledException>(() => client.GetAsyncWithThrottleRetries(
                        "https://contoso.example/throttled",
                        HttpCompletionOption.ResponseHeadersRead,
                        AnalyticsLogger.ConsoleOnlyTracer(),
                        cts.Token));
                }
            }

            AssertAttemptOffsets(clock, handler, 0);
            Assert.IsTrue(content.Disposed, "The discarded 429 response content must be disposed even when cancellation interrupts the backoff.");
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_CallerCancellationDuringRequestPropagatesWithoutRetry()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            using (var cts = new CancellationTokenSource())
            {
                var handler = new StalledHandler(clock);

                using (var client = NewClient(handler, clock, retryBudgetSeconds: 30))
                {
                    var call = client.GetAsyncWithThrottleRetries("https://contoso.example/cancelled", AnalyticsLogger.ConsoleOnlyTracer(), cts.Token);
                    Assert.AreEqual(1, client.ConcurrentCalls);
                    cts.Cancel();
                    await AssertThrowsAsync<TaskCanceledException>(() => call);
                    Assert.AreEqual(0, client.ConcurrentCalls);
                    Assert.AreEqual(0, client.ThrottledCalls);
                    Assert.AreEqual(0, client.CompletedCalls);
                }

                AssertAttemptOffsets(clock, handler, 0);
                Assert.AreEqual(TimeSpan.Zero, clock.Elapsed, "Caller cancellation during the request must not consume a retry/backoff attempt.");
            }
        }

        [TestMethod]
        public async Task GetAsyncWithThrottleRetries_RetriesGatewayResponsesForIdempotentGet()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, Status(HttpStatusCode.BadGateway), Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 30))
            using (var response = await client.GetAsyncWithThrottleRetries("https://contoso.example/gateway", AnalyticsLogger.ConsoleOnlyTracer()))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            AssertAttemptOffsets(clock, handler, 0, 2);
            CollectionAssert.AreEqual(new[] { HttpMethod.Get, HttpMethod.Get }, handler.Requests.Select(r => r.Method).ToArray());
        }

        [TestMethod]
        public async Task GetAsyncWithThrottleRetries_ServiceUnavailableHonoursRetryAfter()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, HeaderStatus(HttpStatusCode.ServiceUnavailable, "Retry-After", "45"), Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 90))
            using (var response = await client.GetAsyncWithThrottleRetries("https://contoso.example/gateway", AnalyticsLogger.ConsoleOnlyTracer()))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            AssertAttemptOffsets(clock, handler, 0, 45);
        }

        [TestMethod]
        public async Task GetAsyncWithThrottleRetries_RepeatedGatewayFailuresRespectAttemptLimitAndRemainVisible()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, Status(HttpStatusCode.GatewayTimeout), Status(HttpStatusCode.GatewayTimeout), Status(HttpStatusCode.GatewayTimeout), Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 30, maxRetries: 3))
            {
                await AssertThrowsAsync<HttpRequestException>(() => client.GetAsyncWithThrottleRetries("https://contoso.example/gateway", AnalyticsLogger.ConsoleOnlyTracer()));
            }

            AssertAttemptOffsets(clock, handler, 0, 2, 6);
        }

        [TestMethod]
        public async Task GetAsyncWithThrottleRetries_DoesNotRetryPermanentClientErrors()
        {
            foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound })
            {
                var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
                var handler = SequencedHandler.FromStatuses(clock, Status(status), Status(HttpStatusCode.OK));

                using (var client = NewClient(handler, clock, retryBudgetSeconds: 30))
                using (var response = await client.GetAsyncWithThrottleRetries("https://contoso.example/client-error", AnalyticsLogger.ConsoleOnlyTracer()))
                {
                    Assert.AreEqual(status, response.StatusCode);
                }

                AssertAttemptOffsets(clock, handler, 0);
            }
        }

        [TestMethod]
        public async Task PostAsyncWithThrottleRetries_DoesNotUseIdempotentGatewayRetryPolicy()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, Status(HttpStatusCode.BadGateway), Status(HttpStatusCode.OK));

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 30))
            using (var response = await client.PostAsyncWithThrottleRetries("https://contoso.example/post", new { value = "synthetic" }, AnalyticsLogger.ConsoleOnlyTracer()))
            {
                Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
            }

            AssertAttemptOffsets(clock, handler, 0);
            Assert.AreEqual(HttpMethod.Post, handler.Requests[0].Method);
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_RetriesTransientTimeout_ThenSucceeds()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = new TimeoutThenOkHandler(clock, timeoutsBeforeSuccess: 1);

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 30))
            using (var response = await client.ExecuteHttpCallWithThrottleRetries(ct => client.GetAsync("https://contoso.example/timeout", ct), "https://contoso.example/timeout", isReplayableIdempotentGet: true))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "A transient timeout should be retried and then succeed.");
            }

            AssertAttemptOffsets(clock, handler, 0, 2);
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_GivesUpAndRethrows_OnPersistentTimeout()
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = new TimeoutThenOkHandler(clock, timeoutsBeforeSuccess: int.MaxValue);

            using (var client = NewClient(handler, clock, retryBudgetSeconds: 30, maxRetries: 2))
            {
                await AssertThrowsAsync<TaskCanceledException>(() => client.ExecuteHttpCallWithThrottleRetries(ct => client.GetAsync("https://contoso.example/timeout", ct), "https://contoso.example/timeout", isReplayableIdempotentGet: true));
            }

            AssertAttemptOffsets(clock, handler, 0, 2);
        }

        [TestMethod]
        public async Task ExecuteHttpCallWithThrottleRetries_LogsTimeoutRatherThanThrottlingWithoutRawDetails()
        {
            const string url = "https://graph.microsoft.com/v1.0/users/contoso@example.invalid/messages?$skiptoken=SYNTHETIC";
            const string endpoint = "graph.microsoft.com/v1.0/users/{id}/messages";
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = new TimeoutThenOkHandler(clock, int.MaxValue, "Transport error: " + url);
            var log = new RecordingLogger();

            using (var client = new AutoThrottleHttpClient(handler, log, clock) { MaxRetries = 2 })
            {
                var error = await AssertThrowsAsync<TaskCanceledException>(
                    () => client.GetAsyncWithThrottleRetries(url, log));

                Assert.IsFalse(error.ToString().Contains("SYNTHETIC") || error.ToString().Contains("contoso@example.invalid"));
                StringAssert.Contains(error.Message, endpoint);
                Assert.AreEqual(0, client.ThrottledCalls);
            }

            var entries = log.Entries.ToArray();
            Assert.AreEqual(2, entries.Length);
            Assert.AreEqual(Microsoft.Extensions.Logging.LogLevel.Warning, entries[0].Level);
            Assert.AreEqual(Microsoft.Extensions.Logging.LogLevel.Error, entries[1].Level);
            foreach (var entry in entries)
            {
                StringAssert.Contains(entry.Message, "HTTP attempt timed out");
                StringAssert.Contains(entry.Message, endpoint);
                var loggedText = entry.Message + entry.Exception;
                Assert.IsFalse(loggedText.Contains("SYNTHETIC") || loggedText.Contains("contoso@example.invalid"));
            }
            AssertAttemptOffsets(clock, handler, 0, 2);
        }

        /// <summary>
        /// The longest one request can hold an import section, as <see cref="AutoThrottleHttpClient"/> documents it: 30 minutes for
        /// a service that never answers, and 45 for one that answers at the last moment and then stalls (plus the 2 and 4 second
        /// waits between attempts). Uses the default limits, so changing one means revisiting that promise.
        /// </summary>
        [DataTestMethod]
        [DataRow(null, "response-headers", 600, 3 * 600 + 6, HttpCompletionOption.ResponseContentRead)]
        [DataRow(null, "response-headers", 600, 3 * 600 + 6, HttpCompletionOption.ResponseHeadersRead)]
        [DataRow(599, "response-stall", 300, 3 * (599 + 1 + 300) + 6, HttpCompletionOption.ResponseContentRead)]
        [Timeout(30000)]
        public async Task ResponseTimeLimits_ADeadEndpointHoldsItsCallerNoLongerThanTheDocumentedWorstCase(
            int? secondsToHeaders, string limitName, int limitSeconds, int worstCaseSeconds, HttpCompletionOption completionOption)
        {
            const string url = "https://graph.microsoft.com/v1.0/users/contoso@example.invalid/messages?$skiptoken=SYNTHETIC";
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = new PacedHandler(clock, secondsToHeaders, () => new PacedBody(clock, 1, null));
            var log = new RecordingLogger();

            using (var client = new AutoThrottleHttpClient(handler, log, clock))
            {
                var error = await AssertThrowsAsync<TaskCanceledException>(() => client.GetAsyncWithThrottleRetries(url, completionOption, log));

                Assert.AreEqual(TimeSpan.FromSeconds(worstCaseSeconds), clock.Elapsed);
                Assert.AreEqual(3, handler.Requests.Count, "A timeout costs minutes, so it is retried far less than a quick failure.");
                Assert.AreEqual(limitName, AutoThrottleHttpClient.GetTimeoutReason(error));
                Assert.AreEqual(0, client.ThrottledCalls);
                Assert.IsFalse(error.ToString().Contains("SYNTHETIC") || error.ToString().Contains("contoso@example.invalid"));
            }

            Assert.AreEqual(3, log.Entries.Count);
            foreach (var entry in log.Entries)
            {
                StringAssert.Contains(entry.Message, $"HTTP attempt timed out calling graph.microsoft.com/v1.0/users/{{id}}/messages (limit={limitName}, {limitSeconds}s)");
                Assert.IsFalse((entry.Message + entry.Exception).Contains("SYNTHETIC"));
            }
        }

        [DataTestMethod]
        [DataRow(HttpCompletionOption.ResponseContentRead)]
        [DataRow(HttpCompletionOption.ResponseHeadersRead)]
        [Timeout(30000)]
        public async Task ResponseTimeLimits_ASlowDownloadThatKeepsArrivingCompletes(HttpCompletionOption completionOption)
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = new PacedHandler(clock, 500, () => new PacedBody(clock, Enumerable.Repeat((int?)250, 12).ToArray()));

            using (var client = new AutoThrottleHttpClient(handler, AnalyticsLogger.ConsoleOnlyTracer(), clock))
            using (var response = await client.GetAsyncWithThrottleRetries("https://contoso.example/report", completionOption, AnalyticsLogger.ConsoleOnlyTracer()))
            {
                Assert.AreEqual(12, (await response.Content.ReadAsByteArrayAsync()).Length);
            }

            Assert.AreEqual(TimeSpan.FromSeconds(500 + 12 * 250), clock.Elapsed, "Longer than both limits together, and still inside the total budget.");
            Assert.AreEqual(1, handler.Requests.Count);
        }

        [DataTestMethod]
        [DataRow("buffered")]
        [DataRow("streamed")]
        [DataRow("tokenless")]
        [DataRow("direct")]
        [Timeout(30000)]
        public async Task ResponseTimeLimits_TheTotalBudgetEndsEvenADownloadThatKeepsArriving(string call)
        {
            const string url = "https://contoso.example/report";
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = new PacedHandler(clock, 1, () => new PacedBody(clock, Enumerable.Repeat((int?)250, 100).ToArray()));

            using (var client = new AutoThrottleHttpClient(handler, AnalyticsLogger.ConsoleOnlyTracer(), clock))
            {
                var error = await AssertThrowsAsync<AutoThrottleHttpClient.HttpRetryBudgetExpiredException>(async () =>
                {
                    using (var response = call == "direct" ? await client.GetAsync(url)
                        : call == "tokenless" ? await client.ExecuteHttpCallWithThrottleRetries(() => client.GetAsync(url), url)
                        : await client.GetAsyncWithThrottleRetries(url, call == "streamed" ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                            AnalyticsLogger.ConsoleOnlyTracer()))
                    {
                        await response.Content.ReadAsByteArrayAsync();
                    }
                });

                Assert.AreEqual("retry-budget", AutoThrottleHttpClient.GetTimeoutReason(error));
            }

            Assert.AreEqual(TimeSpan.FromHours(1), clock.Elapsed);
            Assert.AreEqual(1, handler.Requests.Count);
        }

        [DataTestMethod]
        [DataRow(null, 3 * 20 + 6)]
        [DataRow(19, 3 * (19 + 1 + 7) + 6)]
        [DoNotParallelize]
        [Timeout(30000)]
        public async Task ResponseTimeLimits_ConfiguredForTheProcessReachTheClientsBuiltOnThisOne(int? secondsToHeaders, int givesUpAfterSeconds)
        {
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var log = AnalyticsLogger.ConsoleOnlyTracer();
            try
            {
                HttpResponseTimeLimits.HeadersTimeoutSeconds = 20;
                HttpResponseTimeLimits.StallTimeoutSeconds = 7;
                using (var client = new WebJob.Office365ActivityImporter.Engine.Graph.ManualGraphCallClient(
                    new PacedHandler(clock, secondsToHeaders, () => new PacedBody(clock, 1, null)), log, clock))
                {
                    await AssertThrowsAsync<TaskCanceledException>(() => client.GetStringAsyncWithThrottleRetries("https://contoso.example/page"));
                }
                Assert.AreEqual(TimeSpan.FromSeconds(givesUpAfterSeconds), clock.Elapsed);
            }
            finally
            {
                HttpResponseTimeLimits.HeadersTimeoutSeconds = HttpResponseTimeLimits.DefaultHeadersTimeoutSeconds;
                HttpResponseTimeLimits.StallTimeoutSeconds = HttpResponseTimeLimits.DefaultStallTimeoutSeconds;
            }
        }

        /// <summary>
        /// The real .NET Framework transport, which a cancellation token doesn't interrupt once a body read is pending. The response
        /// has no Content-Length, so an abandoned body that looks complete would be accepted as a short report.
        /// </summary>
        [DataTestMethod]
        [DataRow("buffered")]
        [DataRow("streamed")]
        [DataRow("streamed-sync")]
        [Timeout(60000)]
        public async Task ResponseTimeLimits_AStalledBodyOnTheRealTransportFailsAsATimeout(string read)
        {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                using (var client = new AutoThrottleHttpClient(new HttpClientHandler { UseProxy = false }, AnalyticsLogger.ConsoleOnlyTracer())
                    { ResponseHeadersTimeoutSeconds = 30, ResponseStallTimeoutSeconds = 1 })
                {
                    var accept = listener.AcceptTcpClientAsync();
                    var download = Task.Run(async () =>
                    {
                        using (var response = await client.GetAsync("http://" + listener.LocalEndpoint + "/report",
                            read == "buffered" ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead))
                        using (var reader = new StreamReader(await response.Content.ReadAsStreamAsync()))
                        {
                            return read == "streamed-sync" ? reader.ReadToEnd() : await reader.ReadToEndAsync();
                        }
                    });
                    using (var service = await accept)
                    {
                        var prefix = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nfirst,row\r\n");
                        await service.GetStream().WriteAsync(prefix, 0, prefix.Length);

                        Assert.AreSame(download, await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(20))), "The server never closes the body.");
                        var error = await AssertThrowsAsync<AutoThrottleHttpClient.HttpResponseTimeoutException>(() => download);
                        Assert.AreEqual("response-stall", error.LimitName);
                    }
                }
            }
            finally
            {
                listener.Stop();
            }
        }

        [TestMethod]
        public async Task RetryLogging_NamesTheEndpointShapeNeverTheUrl()
        {
            // The URL of a Graph call carries the mailbox's UPN and the sync token; the retry lines are logged at every attempt.
            const string url = "https://graph.microsoft.com/v1.0/users/alex.contoso@contoso.com/mailFolders/sentitems/messages/delta?$deltatoken=SYNTHETIC-DELTA-TOKEN";
            var clock = new FakeRetryClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var handler = SequencedHandler.FromStatuses(clock, Status((HttpStatusCode)429), Status((HttpStatusCode)429), Status((HttpStatusCode)429));
            var log = new LoggedLines();

            using (var client = new AutoThrottleHttpClient(handler, log, clock) { MaxTotalRetryBudgetSeconds = 60, MaxRetries = 2 })
            {
                await AssertThrowsAsync<HttpRequestException>(() => client.GetAsyncWithThrottleRetries(url, log));
            }

            Assert.IsTrue(log.Messages.Count >= 2, "A retry and the give-up are logged.");
            foreach (var message in log.Messages)
            {
                Assert.IsFalse(message.Contains("alex.contoso@contoso.com") || message.Contains("SYNTHETIC-DELTA-TOKEN") || message.Contains("$deltatoken"), message);
            }
            Assert.IsTrue(log.Messages.Any(m => m.Contains("graph.microsoft.com/v1.0/users/{id}/mailFolders/sentitems/messages/delta")),
                "The endpoint shape is still logged, so a retry is attributable.");
        }

        private sealed class LoggedLines : Microsoft.Extensions.Logging.ILogger
        {
            public List<string> Messages { get; } = new List<string>();
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
                Exception exception, Func<TState, Exception, string> formatter) => Messages.Add(formatter(state, exception));
        }

        private static AutoThrottleHttpClient NewClient(HttpMessageHandler handler, FakeRetryClock clock, int retryBudgetSeconds, int maxRetries = 10)
        {
            return new AutoThrottleHttpClient(handler, AnalyticsLogger.ConsoleOnlyTracer(), clock)
            {
                MaxTotalRetryBudgetSeconds = retryBudgetSeconds,
                MaxRetries = maxRetries
            };
        }

        private static Func<HttpResponseMessage> Status(HttpStatusCode status)
        {
            return () => new HttpResponseMessage(status) { Content = new StringContent(string.Empty) };
        }

        private static Func<HttpResponseMessage> HeaderStatus(HttpStatusCode status, string headerName, string headerValue)
        {
            return () =>
            {
                var response = new HttpResponseMessage(status) { Content = new StringContent(string.Empty) };
                response.Headers.TryAddWithoutValidation(headerName, headerValue);
                return response;
            };
        }

        private static void AssertAttemptOffsets(FakeRetryClock clock, RecordingHandler handler, params int[] expectedSeconds)
        {
            CollectionAssert.AreEqual(expectedSeconds, handler.Requests.Select(r => (int)(r.TimestampUtc - clock.StartUtc).TotalSeconds).ToArray());
        }

        private static async Task<TException> AssertThrowsAsync<TException>(Func<Task> action) where TException : Exception
        {
            try
            {
                await action();
            }
            catch (TException ex)
            {
                return ex;
            }

            Assert.Fail($"Expected {typeof(TException).Name}.");
            return null;
        }

        public sealed class FakeRetryClock : IAutoThrottleHttpClientDeadlineClock
        {
            private readonly Dictionary<TaskCompletionSource<bool>, DateTimeOffset> _deadlines =
                new Dictionary<TaskCompletionSource<bool>, DateTimeOffset>();

            public FakeRetryClock(DateTimeOffset startUtc)
            {
                StartUtc = startUtc;
                UtcNow = startUtc;
            }

            public DateTimeOffset StartUtc { get; }
            public DateTimeOffset UtcNow { get; private set; }
            public TimeSpan Elapsed => UtcNow - StartUtc;
            public Action<TimeSpan, CancellationToken> BeforeDelay { get; set; }
            private bool _serverIsBusy;

            /// <summary>
            /// The service taking this long, or for ever. Time jumps to whichever deadline is due first, the service's or one of the
            /// client's, as soon as the client has put a time limit on it.
            /// </summary>
            public async Task ServerTakesAsync(int? seconds, CancellationToken cancellationToken)
            {
                var timer = new TaskCompletionSource<bool>();
                lock (_deadlines)
                {
                    _deadlines.Add(timer, seconds.HasValue ? UtcNow.AddSeconds(seconds.Value) : DateTimeOffset.MaxValue);
                    _serverIsBusy = true;
                }
                try
                {
                    using (cancellationToken.Register(() => timer.TrySetCanceled()))
                        await timer.Task.ConfigureAwait(false);
                }
                finally
                {
                    lock (_deadlines)
                        _deadlines.Remove(timer);
                }
            }

            public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
            {
                BeforeDelay?.Invoke(delay, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                Advance(delay);
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(0);
            }

            public void Advance(TimeSpan amount)
            {
                TaskCompletionSource<bool>[] due;
                lock (_deadlines)
                {
                    UtcNow += amount;
                    due = _deadlines.Where(deadline => deadline.Value <= UtcNow).Select(deadline => deadline.Key).ToArray();
                }
                foreach (var timer in due)
                    timer.TrySetResult(true);
            }

            async Task IAutoThrottleHttpClientDeadlineClock.WaitForDeadlineAsync(TimeSpan delay, CancellationToken cancellationToken)
            {
                var timer = new TaskCompletionSource<bool>();
                TimeSpan? jump = null;
                lock (_deadlines)
                {
                    _deadlines.Add(timer, UtcNow + delay);
                    if (_serverIsBusy) jump = _deadlines.Values.Min() - UtcNow;
                    _serverIsBusy = false;
                }
                if (jump.HasValue) Advance(jump.Value);
                try
                {
                    using (cancellationToken.Register(() => timer.TrySetCanceled()))
                        await timer.Task.ConfigureAwait(false);
                }
                finally
                {
                    lock (_deadlines)
                        _deadlines.Remove(timer);
                }
            }
        }

        internal sealed class RequestRecord
        {
            public DateTimeOffset TimestampUtc { get; set; }
            public HttpMethod Method { get; set; }
            public Uri RequestUri { get; set; }
        }

        internal abstract class RecordingHandler : HttpMessageHandler
        {
            private readonly FakeRetryClock _clock;
            private readonly List<RequestRecord> _requests = new List<RequestRecord>();

            protected RecordingHandler(FakeRetryClock clock)
            {
                _clock = clock;
            }

            public List<RequestRecord> Requests => _requests;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                _requests.Add(new RequestRecord { TimestampUtc = _clock.UtcNow, Method = request.Method, RequestUri = request.RequestUri });
                return SendRecordedAsync(request, cancellationToken);
            }

            protected abstract Task<HttpResponseMessage> SendRecordedAsync(HttpRequestMessage request, CancellationToken cancellationToken);
        }

        private sealed class SequencedHandler : RecordingHandler
        {
            private readonly Queue<Func<HttpResponseMessage>> _responses;

            private SequencedHandler(FakeRetryClock clock, IEnumerable<Func<HttpResponseMessage>> responses) : base(clock)
            {
                _responses = new Queue<Func<HttpResponseMessage>>(responses);
            }

            public static SequencedHandler FromStatuses(FakeRetryClock clock, params Func<HttpResponseMessage>[] responses)
            {
                return new SequencedHandler(clock, responses);
            }

            protected override Task<HttpResponseMessage> SendRecordedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (_responses.Count == 0)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                }

                return Task.FromResult(_responses.Dequeue()());
            }
        }

        private sealed class TimeoutThenOkHandler : RecordingHandler
        {
            private int _callCount;
            private readonly int _timeoutsBeforeSuccess;
            private readonly string _message;

            public TimeoutThenOkHandler(FakeRetryClock clock, int timeoutsBeforeSuccess, string message = "Simulated HTTP timeout.") : base(clock)
            {
                _timeoutsBeforeSuccess = timeoutsBeforeSuccess;
                _message = message;
            }

            protected override Task<HttpResponseMessage> SendRecordedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                _callCount++;
                if (_callCount <= _timeoutsBeforeSuccess)
                {
                    return Task.FromException<HttpResponseMessage>(new TaskCanceledException(_message));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
        }

        private sealed class StalledHandler : RecordingHandler
        {
            public StalledHandler(FakeRetryClock clock) : base(clock)
            {
            }

            protected override async Task<HttpResponseMessage> SendRecordedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("The stalled request must be cancelled.");
            }
        }

        /// <summary>A service that takes this long, or for ever, to send its headers.</summary>
        internal sealed class PacedHandler : RecordingHandler
        {
            private readonly FakeRetryClock _clock;
            private readonly int? _secondsToHeaders;
            private readonly Func<HttpContent> _newBody;

            public PacedHandler(FakeRetryClock clock, int? secondsToHeaders, Func<HttpContent> newBody = null) : base(clock)
            {
                _clock = clock;
                _secondsToHeaders = secondsToHeaders;
                _newBody = newBody;
            }

            protected override async Task<HttpResponseMessage> SendRecordedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await _clock.ServerTakesAsync(_secondsToHeaders, cancellationToken).ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = _newBody?.Invoke() };
            }
        }

        /// <summary>
        /// A body that sends one byte after each gap, in seconds; a null gap never ends. As on .NET Framework, a pending read ignores
        /// its cancellation token, and closing the body makes that read look like the end of a complete response.
        /// </summary>
        private sealed class PacedBody : HttpContent
        {
            private readonly PacedStream _stream;

            public PacedBody(FakeRetryClock clock, params int?[] gaps)
            {
                _stream = new PacedStream(clock, gaps);
            }

            protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(_stream);
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) => _stream.CopyToAsync(stream);

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _stream.Dispose();
                base.Dispose(disposing);
            }

            private sealed class PacedStream : MemoryStream
            {
                private readonly FakeRetryClock _clock;
                private readonly Queue<int?> _gaps;
                private readonly CancellationTokenSource _closed = new CancellationTokenSource();

                public PacedStream(FakeRetryClock clock, IEnumerable<int?> gaps)
                {
                    _clock = clock;
                    _gaps = new Queue<int?>(gaps);
                }

                public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                {
                    if (_gaps.Count == 0) return 0;
                    try
                    {
                        await _clock.ServerTakesAsync(_gaps.Dequeue(), _closed.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return 0;
                    }
                    buffer[offset] = (byte)'x';
                    return 1;
                }

                public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
                {
                    var buffer = new byte[1];
                    while (await ReadAsync(buffer, 0, 1, cancellationToken).ConfigureAwait(false) > 0) destination.WriteByte(buffer[0]);
                }

                protected override void Dispose(bool disposing)
                {
                    if (disposing) _closed.Cancel();
                    base.Dispose(disposing);
                }
            }
        }

        internal sealed class PausedRetryHandler : RecordingHandler
        {
            private readonly string _retryAfter;
            private readonly HttpContent _throttledContent;
            private readonly PausedBodyContent _retryContent;

            public PausedRetryHandler(FakeRetryClock clock, string retryAfter, HttpContent throttledContent = null,
                PausedBodyContent retryContent = null) : base(clock)
            {
                _retryAfter = retryAfter;
                _throttledContent = throttledContent;
                _retryContent = retryContent;
            }

            public CancellationToken RetryToken { get; private set; }

            protected override async Task<HttpResponseMessage> SendRecordedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (Requests.Count == 1)
                {
                    var throttled = new HttpResponseMessage((HttpStatusCode)429) { Content = _throttledContent };
                    throttled.Headers.TryAddWithoutValidation("Retry-After", _retryAfter);
                    return throttled;
                }

                RetryToken = cancellationToken;
                if (_retryContent == null)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    throw new InvalidOperationException("The stalled request must be cancelled.");
                }

                _retryContent.SendToken = cancellationToken;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = _retryContent };
            }
        }

        internal sealed class PausedBodyContent : HttpContent
        {
            public CancellationToken SendToken { get; set; }
            public TaskCompletionSource<bool> FirstChunk { get; } = new TaskCompletionSource<bool>();
            public TaskCompletionSource<bool> FinalChunk { get; } = new TaskCompletionSource<bool>();
            public bool Disposed { get; private set; }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                using (SendToken.Register(() =>
                {
                    FirstChunk.TrySetCanceled();
                    FinalChunk.TrySetCanceled();
                }))
                {
                    await FirstChunk.Task.ConfigureAwait(false);
                    stream.WriteByte((byte)'O');
                    await FinalChunk.Task.ConfigureAwait(false);
                    stream.WriteByte((byte)'K');
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 2;
                return true;
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = disposing || Disposed;
                base.Dispose(disposing);
            }
        }

        private sealed class DisposalTrackingContent : HttpContent
        {
            public bool Disposed { get; private set; }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                return Task.FromResult(0);
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return true;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Disposed = true;
                }

                base.Dispose(disposing);
            }
        }
    }
}
