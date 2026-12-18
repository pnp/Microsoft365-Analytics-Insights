using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.Graph
{
    public static class PageableGraphLoaderExtensions
    {
        public static async Task<List<T>> LoadAllPagesWithThrottleRetries<T>(this ManualGraphCallClient client, string url, ILogger logger, bool throwOnNotFound = false, bool throwOnHttpError = false)
        {
            var results = await LoadPageableGraphResponseAllWithOptionalDelta<T>(client, url, logger, null, throwOnNotFound, throwOnHttpError, null);

            return results;
        }

        /// <param name="onPageFailed">
        /// Optional. Told which failure ended a <b>lenient</b> load early, and on which page (1 = the initial
        /// request), just before the rows gathered so far are returned. Never called when every page loads, or
        /// when strict paging rethrows instead. It lets a caller keep the lenient partial result and still act on
        /// the failure: the user import uses it to recognise a delta token that Graph has rejected (issue #664).
        /// A 200 page without a <c>value</c> collection is a failed page too, reported as a
        /// <see cref="GraphPageWithoutValueException"/>.
        /// </param>
        public static async Task<List<T>> LoadAllPagesPlusDeltaWithThrottleRetries<T>(this ManualGraphCallClient client, string url, ILogger logger, Func<string, Task> deltaTokenFunc, bool throwOnNotFound = false, bool throwOnHttpError = false, Action<System.Net.Http.HttpRequestException, int> onPageFailed = null)
        {
            var results = await LoadPageableGraphResponseAllWithOptionalDelta<T>(client, url, logger, deltaTokenFunc, throwOnNotFound, throwOnHttpError, onPageFailed);

            return results;
        }

        internal static Task<List<T>> LoadDailyReportPagesAsync<T>(this ManualGraphCallClient client, string url, ILogger logger, Action<System.Net.Http.HttpRequestException, int> onPageFailed) =>
            LoadPageableGraphResponseAllWithOptionalDelta<T>(client, url, logger, deltaTokenFunc: null, throwOnNotFound: false,
                throwOnHttpError: true, onPageFailed: onPageFailed, readPage: client.GetDailyReportPageAsync<T>);

        /// <param name="throwOnNotFound">
        /// When true, a 404 is rethrown as <see cref="GraphResourceNotFoundException"/> so the caller can
        /// tell "this resource does not exist" apart from "this resource exists but is empty". Defaults to
        /// false, which preserves the long-standing behaviour of returning the pages loaded so far - most
        /// callers (usage reports, user loaders) genuinely want the partial result.
        /// </param>
        /// <param name="throwOnHttpError">
        /// Strict paging. When true, any non-transient HTTP failure (403, 5xx, an exhausted retry budget)
        /// is rethrown instead of being treated as the end of the result set - and so is a 200 page that came
        /// back without its <c>value</c> collection, as a <see cref="GraphPageWithoutValueException"/>.
        ///
        /// The default of false truncates: it logs a warning and returns the rows gathered so far, which is
        /// safe only for a caller that treats "fewer rows" as "less data", not as a business outcome. It is
        /// actively dangerous for anything that interprets an empty result - a 403 from a missing
        /// <c>Reports.Read.All</c> grant came back as zero rows, which the Copilot usage-report loaders
        /// reported to the admin as "this tenant has no Copilot licences" while recording a clean import.
        /// Any caller that reads meaning into emptiness, or that writes an import log, must pass true.
        /// </param>
        static async Task<List<T>> LoadPageableGraphResponseAllWithOptionalDelta<T>(ManualGraphCallClient client, string url, ILogger logger, Func<string, Task> deltaTokenFunc, bool throwOnNotFound, bool throwOnHttpError, Action<System.Net.Http.HttpRequestException, int> onPageFailed,
            Func<string, int, Task<PageableGraphResponseWithDelta<T>>> readPage = null)
        {
            var allResults = new List<T>();

            int pageCount = 1;

            // Loop until no pages left
            var nextUrl = url;
            while (!string.IsNullOrEmpty(nextUrl))
            {
                var pageSuccess = false;
                PageableGraphResponseWithDelta<T> queryResult = null;
                try
                {
                    queryResult = readPage == null
                        ? await client.GetAsyncWithThrottleRetries<PageableGraphResponseWithDelta<T>>(nextUrl)
                        : await readPage(nextUrl, pageCount);
                    pageSuccess = true;
                }
                catch (GraphResourceNotFoundException ex)
                {
                    // 404 - the resource doesn't exist. Always terminal, never worth a retry.
                    if (throwOnNotFound)
                        throw;

                    pageSuccess = false;
                    logger.LogDebug($"Got 404 loading {typeof(T).Name} page {pageCount} ({ex.GraphErrorCode ?? "unknown"}). " +
                        "Returning results up to current page.");
                    onPageFailed?.Invoke(ex, pageCount);
                    nextUrl = null;
                }
                catch (System.Net.Http.HttpRequestException ex)
                {
                    pageSuccess = false;

                    // No page-level retry: AutoThrottleHttpClient has already retried a 429, 502, 503 or 504 within its
                    // bounded budget before this reached the pager. A page-level retry (there was one, for "gateway
                    // timeout") restarted that budget every round, so a page that kept timing out held its caller for
                    // ever and hid the failure from strict callers and onPageFailed alike.

                    // Strict callers must not mistake a failed download for an empty result set. Rethrow
                    // with the page number so the import log says which page died, not just that one did.
                    if (throwOnHttpError)
                    {
                        logger.LogWarning($"Unexpected HTTP error on page {pageCount} of {typeof(T).Name}: {ex.Message}. " +
                            "Failing the load rather than returning a partial result.");
                        throw;
                    }

                    // ManualGraphCallClient has already logged this at error level, with the URL and the
                    // response body - which is strictly more useful than anything we can add here. Log
                    // only the paging consequence, at warning, so a single failed call produces a single
                    // Application Insights exception record instead of three.
                    logger.LogWarning($"Unexpected HTTP error on page {pageCount}: {ex.Message}. " +
                        "Will not retry page & returning results upto current page.");
                    onPageFailed?.Invoke(ex, pageCount);
                    nextUrl = null;
                }

                // A 200 without a value collection is not an empty page: its rows are unknown. Stepping over it to the
                // next page - and on to the deltaLink - would pass a partial read off as a complete one, so it fails the
                // page exactly as an HTTP error would: thrown for a strict caller, or the end of a lenient load, which
                // then never reaches its deltaLink. Graph has answered 200 without 'value' in the field (#392).
                if (pageSuccess && (queryResult == null || !queryResult.HasValueCollection))
                {
                    pageSuccess = false;
                    var withoutValue = new GraphPageWithoutValueException(pageCount);
                    if (throwOnHttpError)
                    {
                        logger.LogWarning($"Page {pageCount} of {typeof(T).Name} came back without its 'value' collection. " +
                            "Failing the load rather than returning a partial result.");
                        throw withoutValue;
                    }

                    logger.LogWarning($"Page {pageCount} of {typeof(T).Name} came back without its 'value' collection. " +
                        "Will not retry page & returning results upto the previous page.");
                    onPageFailed?.Invoke(withoutValue, pageCount);
                    nextUrl = null;
                }

                if (pageSuccess)
                {
                    // Another page?
                    nextUrl = queryResult.OdataNextLink;
                    if (nextUrl != null)
                    {
                        pageCount++;
                        // Per-page logging floods the log on large pulls (thousands of pages/cycle), so log
                        // each page at Debug and only a coarse progress line at Information every 50 pages.
                        if (pageCount % 50 == 0)
                        {
                            logger.LogInformation($"Loading {typeof(T).Name} results page #{pageCount}...");
                        }
                        else
                        {
                            logger.LogDebug($"Loading {typeof(T).Name} results page #{pageCount}...");
                        }
                    }
                    else
                    {
                        // Last page of results. Do we have a delta link?
                        if (!string.IsNullOrEmpty(queryResult.DeltaLink) && deltaTokenFunc != null)
                        {
                            await deltaTokenFunc(queryResult.DeltaLink);
                        }
                    }
                    allResults.AddRange(queryResult.PageResults);
                }

            }

            return allResults;
        }
    }

}
