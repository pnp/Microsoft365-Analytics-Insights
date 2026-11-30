/**
 * @jest-environment jsdom
 */

import { PageViewTracker } from '../src/PageViewTracker';
import { AppInsightsWrapper } from '../src/AppInsightsWrapper';
import type { TrackerTelemetry } from '../src/TrackerTelemetry';
import { InMemoryPageStateManager } from '../src/PageProps/PageState';
import { spPageContextInfo } from '../src/Definitions';
import { TestPagePropertyManager, TestPageDataService } from './MockLoaders';
import Cookies from 'js-cookie';
import TimeMe from 'timeme.js';

function createMockAI(): TrackerTelemetry {
    return {
        trackPageView: jest.fn(),
        trackEvent: jest.fn(),
    };
}

function createContext(): spPageContextInfo {
    return {
        userLoginName: 'user@contoso.com',
        webAbsoluteUrl: 'https://contoso.sharepoint.com/sites/test',
        siteAbsoluteUrl: 'https://contoso.sharepoint.com/sites/test',
        webTitle: 'Test Site',
        pageItemId: 1,
        listTitle: 'Site Pages'
    };
}

// Mock timeme.js
jest.mock('timeme.js', () => ({
    __esModule: true,
    default: {
        getTimeOnCurrentPageInMilliseconds: jest.fn(() => 10000),
        initialize: jest.fn(),
    },
}));

describe('PageViewTracker', () => {
    let mockAppInsights: TrackerTelemetry;
    let wrapper: AppInsightsWrapper;
    let tracker: PageViewTracker;
    let context: spPageContextInfo;
    let stateManager: InMemoryPageStateManager;
    let pagePropManager: TestPagePropertyManager;

    beforeEach(() => {
        // Clear all cookies
        Object.keys(Cookies.get()).forEach(name => Cookies.remove(name));
        (TimeMe.getTimeOnCurrentPageInMilliseconds as jest.Mock).mockReturnValue(10000);

        mockAppInsights = createMockAI();
        wrapper = new AppInsightsWrapper(mockAppInsights, 'session-123');
        context = createContext();
        stateManager = new InMemoryPageStateManager();
        pagePropManager = new TestPagePropertyManager('testVal', stateManager, new TestPageDataService());
        // Setup window._spPageContextInfo
        (window as any)._spPageContextInfo = context;
        Object.defineProperty(document, 'URL', { value: 'https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx', writable: true, configurable: true });
        Object.defineProperty(document, 'title', { value: 'Home', writable: true, configurable: true });
        tracker = new PageViewTracker(wrapper, context, pagePropManager);
    });

    describe('trackCurrentPageViewAndLastPageExit', () => {
        test('tracks current page view', () => {
            tracker.trackCurrentPageViewAndLastPageExit(
                'https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx',
                'Site Pages', 1
            );

            expect(mockAppInsights.trackPageView).toHaveBeenCalledTimes(1);
        });

        test('tracks last page stats from cookie if present', () => {
            // Set up a last-page cookie
            Cookies.set('SPOInsightsLastPageStats', JSON.stringify({
                pageRequestId: 'prev-req-id',
                secondsOnPage: 30,
                url: 'https%3A%2F%2Fcontoso.sharepoint.com%2Fsites%2Ftest%2FSitePages%2FOld.aspx'
            }));

            tracker.trackCurrentPageViewAndLastPageExit(
                'https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx',
                'Site Pages', 1
            );

            // Page view + timing event for previous page
            expect(mockAppInsights.trackPageView).toHaveBeenCalledTimes(1);
        });

        test('clears last page stats cookie after tracking', () => {
            Cookies.set('SPOInsightsLastPageStats', JSON.stringify({
                pageRequestId: 'req-1',
                secondsOnPage: 5,
                url: 'https://old.com'
            }));

            tracker.trackCurrentPageViewAndLastPageExit(
                'https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx',
                'Site Pages', 1
            );

            expect(Cookies.get('SPOInsightsLastPageStats')).toBeUndefined();
        });

        test('does nothing if _spPageContextInfo is undefined', () => {
            delete (window as any)._spPageContextInfo;
            (window as any)._spPageContextInfo = undefined;

            tracker.trackCurrentPageViewAndLastPageExit('https://test.com', 'Site Pages', 1);
            expect(mockAppInsights.trackPageView).not.toHaveBeenCalled();
        });
    });

    describe('handleModernPageNav', () => {
        test('tracks timing for previous page and new page view', () => {
            // First track a page to establish state
            tracker.trackCurrentPageViewAndLastPageExit(
                'https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx',
                'Site Pages', 1
            );

            // Set up a "last tracked page" cookie
            Cookies.set('SPOInsightsLastTrackedUrl', 'https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx');

            Object.defineProperty(document, 'URL', {
                value: 'https://contoso.sharepoint.com/sites/test/SitePages/About.aspx',
                writable: true, configurable: true
            });

            tracker.handleModernPageNav(
                'https://contoso.sharepoint.com/sites/test',
                'Test Site',
                context.siteAbsoluteUrl,
                'https://contoso.sharepoint.com/sites/test/SitePages/About.aspx',
                'Site Pages', 2
            );

            // Should have tracked page exit for old page (via trackEvent) and new page view
            expect(mockAppInsights.trackPageView).toHaveBeenCalledTimes(2);
            expect(mockAppInsights.trackEvent).toHaveBeenCalled();
        });

        test('tracks new page with 0 load duration', () => {
            // Navigate somewhere first
            Cookies.set('SPOInsightsLastTrackedUrl', 'https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx');

            Object.defineProperty(document, 'URL', {
                value: 'https://contoso.sharepoint.com/sites/test/SitePages/New.aspx',
                writable: true, configurable: true
            });

            tracker.handleModernPageNav(
                'https://contoso.sharepoint.com/sites/test',
                'Test Site',
                context.siteAbsoluteUrl,
                'https://contoso.sharepoint.com/sites/test/SitePages/New.aspx'
            );

            expect(mockAppInsights.trackPageView).toHaveBeenCalledTimes(1);
            const callArg = (mockAppInsights.trackPageView as jest.Mock).mock.calls[0][0];
            expect(callArg.properties['pageLoad']).toBe(0);
        });
    });

    describe('savePageExitToCookie', () => {
        test('saves page exit stats when page request ID exists', () => {
            // Track a page first to get a request ID
            tracker.trackCurrentPageViewAndLastPageExit(
                'https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx',
                'Site Pages', 1
            );

            tracker.savePageExitToCookie();

            const stats = Cookies.get('SPOInsightsLastPageStats');
            expect(stats).toBeDefined();
            const parsed = JSON.parse(stats!);
            expect(parsed.pageRequestId).toBeTruthy();
            expect(parsed.url).toBeDefined();
            expect((mockAppInsights.trackEvent as jest.Mock).mock.calls
                .filter(call => call[0].name === 'PAGE_EXIT')).toHaveLength(0);
        });

        test('does not save when no page request ID', () => {
            tracker.savePageExitToCookie();
            expect(Cookies.get('SPOInsightsLastPageStats')).toBeUndefined();
        });

        test.each([false, true])('sends an exit rejected by the browser cookie-size limit without retaining an older snapshot (persisted: %s)', persisted => {
            const path = '/sites/test/SitePages/' + Array(4).fill('\u754c'.repeat(50)).join('/') + '/Home.aspx';
            const url = new URL(path, context.webAbsoluteUrl).href;
            Object.defineProperty(document, 'URL', { value: url, writable: true, configurable: true });
            tracker = new PageViewTracker(wrapper, context, pagePropManager);
            tracker.trackCurrentPageViewAndLastPageExit(url, 'Site Pages', 1);
            const requestId = wrapper._pageRequestId;
            const previousUrl = context.webAbsoluteUrl + '/SitePages/Other.aspx';
            Cookies.set('SPOInsightsLastPageStats', JSON.stringify({
                pageRequestId: 'other-visit', secondsOnPage: 5, url: encodeURI(previousUrl)
            }));
            const cookie = Object.getOwnPropertyDescriptor(Document.prototype, 'cookie')!;
            const writes: string[] = [];
            const setter = jest.spyOn(document, 'cookie', 'set').mockImplementation(value => {
                writes.push(value);
                if (value.split(';')[0].length <= 4096) cookie.set!.call(document, value);
            });
            try {
                tracker.savePageExitToCookie(persisted);

                expect(writes.some(value => value.split(';')[0].length > 4096)).toBe(true);
                expect(Cookies.get('SPOInsightsLastPageStats')).toBeUndefined();
                const exits = () => (mockAppInsights.trackEvent as jest.Mock).mock.calls
                    .map(call => call[0]).filter(event => event.name === 'PAGE_EXIT');
                expect(exits().map(event => event.properties)).toEqual([
                    expect.objectContaining({ pageRequestId: 'other-visit', url: previousUrl, activeTime: 5 }),
                    expect.objectContaining({ pageRequestId: requestId, url, activeTime: 10 })
                ]);
                if (persisted) {
                    (TimeMe.getTimeOnCurrentPageInMilliseconds as jest.Mock).mockReturnValue(15000);
                    tracker.resumeFromCache();
                    (TimeMe.getTimeOnCurrentPageInMilliseconds as jest.Mock).mockReturnValue(20000);
                    tracker.savePageExitToCookie();
                    expect(exits().map(event => event.properties.activeTime)).toEqual([5, 10, 15]);
                    expect(exits().slice(1).every(event => event.properties.pageRequestId === requestId && event.properties.url === url)).toBe(true);
                    expect(Cookies.get('SPOInsightsLastPageStats')).toBeUndefined();
                }
            } finally {
                setter.mockRestore();
            }
        });
    });

    describe('updatePageContext', () => {
        test('updates internal context', () => {
            const newContext: spPageContextInfo = {
                ...context,
                webTitle: 'New Title',
                userLoginName: 'other@contoso.com'
            };
            tracker.updatePageContext(newContext);
            expect(tracker._context.webTitle).toBe('New Title');
            expect(tracker._context.userLoginName).toBe('other@contoso.com');
        });
    });

    describe('setPageUpdateIntervalMinutes', () => {
        test('delegates to page property manager', () => {
            const spy = jest.spyOn(pagePropManager, 'setPageUpdateIntervalMinutes');
            tracker.setPageUpdateIntervalMinutes(120);
            expect(spy).toHaveBeenCalledWith(120);
        });
    });

    describe('page exit attribution', () => {
        const homeUrl = 'https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx';
        const aboutUrl = 'https://contoso.sharepoint.com/sites/test/SitePages/About.aspx';
        const events = () => (mockAppInsights.trackEvent as jest.Mock).mock.calls.map(c => c[0]);

        test('time saved as the browser left a page goes to that page request, not the page just loaded', () => {
            Cookies.set('SPOInsightsLastPageStats', JSON.stringify({
                pageRequestId: '33333333-3333-3333-3333-333333333333',
                secondsOnPage: 30,
                url: encodeURI('https://contoso.sharepoint.com/sites/test/SitePages/Old.aspx')
            }));

            tracker.trackCurrentPageViewAndLastPageExit(homeUrl, 'Site Pages', 1);

            const exits = events().filter(e => e.name === 'PAGE_EXIT');
            expect(exits.length).toBe(1);
            expect(exits[0].properties.pageRequestId).toBe('33333333-3333-3333-3333-333333333333');
            expect(exits[0].properties.pageRequestId).not.toBe(wrapper._pageRequestId);
            expect(exits[0].properties.activeTime).toBe(30);
        });

        test('ignores the SPFx extension reporting the page that is already tracked', () => {
            tracker.trackCurrentPageViewAndLastPageExit(homeUrl, 'Site Pages', 1);
            (mockAppInsights.trackEvent as jest.Mock).mockClear();
            (mockAppInsights.trackPageView as jest.Mock).mockClear();

            tracker.handleModernPageNav(context.webAbsoluteUrl, 'Test Site', context.siteAbsoluteUrl, homeUrl, 'Site Pages', 1);

            expect(mockAppInsights.trackEvent).not.toHaveBeenCalled();
            expect(mockAppInsights.trackPageView).not.toHaveBeenCalled();
            tracker.savePageExitToCookie();
            expect(JSON.parse(Cookies.get('SPOInsightsLastPageStats')!).secondsOnPage).toBe(10);
        });

        test('a page navigation ends the previous page, from this page\'s own record rather than a cookie other tabs write', () => {
            tracker.trackCurrentPageViewAndLastPageExit(homeUrl, 'Site Pages', 1);
            const homeRequestId = wrapper._pageRequestId;
            Cookies.set('SPOInsightsLastTrackedUrl', 'https://contoso.sharepoint.com/sites/other/SitePages/OtherTab.aspx');
            (mockAppInsights.trackEvent as jest.Mock).mockClear();

            Object.defineProperty(document, 'URL', { value: aboutUrl, writable: true, configurable: true });
            tracker.handleModernPageNav(context.webAbsoluteUrl, 'Test Site', context.siteAbsoluteUrl, aboutUrl, 'Site Pages', 2);

            const exits = events().filter(e => e.name === 'PAGE_EXIT');
            expect(exits.length).toBe(1);
            expect(exits[0].properties.url).toBe(homeUrl);
            expect(exits[0].properties.pageRequestId).toBe(homeRequestId);
            expect(wrapper._pageRequestId).not.toBe(homeRequestId);
        });
    });

    describe('page details', () => {
        const pageViews = () => (mockAppInsights.trackPageView as jest.Mock).mock.calls.map(c => c[0]);
        const searches = () => (mockAppInsights.trackEvent as jest.Mock).mock.calls.map(c => c[0]).filter(e => e.name === 'UserSearch');

        afterEach(() => {
            document.body.innerHTML = '';
            window._o365AnalyticsInfo = undefined;
        });

        test('spRequestDuration is only sent for the page the browser loaded', () => {
            document.body.innerHTML = '<script>var x = {"perf":{"spRequestDuration":519,"IsSPO":true},"y":2};</script>';

            tracker.trackCurrentPageViewAndLastPageExit('https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx', 'Site Pages', 1);

            Object.defineProperty(document, 'URL', { value: 'https://contoso.sharepoint.com/sites/other', writable: true, configurable: true });
            tracker.handleModernPageNav('https://contoso.sharepoint.com/sites/other', 'Other', 'https://contoso.sharepoint.com/sites/other',
                'https://contoso.sharepoint.com/sites/other', 'Site Pages', 2);

            expect(pageViews()[0].properties.spRequestDuration).toBe(519);
            expect(pageViews()[1].properties.spRequestDuration).toBeUndefined();
        });

        test('finds spRequestDuration without serialising the page', () => {
            document.body.innerHTML = '<div>' + '<p>Contoso news</p>'.repeat(50) + '</div>' +
                '<script src="https://contoso.example.invalid/lib.js"></script>' +
                '<script>var a = 1;</script>' +
                '<script>var x = {"perf":{"spRequestDuration":\\r321,"IsSPO":true},"y":2};</script>';
            const innerHtml = jest.spyOn(Element.prototype, 'innerHTML', 'get');

            tracker.trackCurrentPageViewAndLastPageExit('https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx', 'Site Pages', 1);

            expect(innerHtml).not.toHaveBeenCalled();
            innerHtml.mockRestore();
            expect(pageViews()[0].properties.spRequestDuration).toBe(321);
        });

        test('no spRequestDuration when the perf block is not in a script', () => {
            // An attribute value: innerHTML wrote its quotes as &quot;, so it never matched before either
            document.body.innerHTML = `<div data-x='{"perf":{"spRequestDuration":519},"y":2}'></div>`;

            tracker.trackCurrentPageViewAndLastPageExit('https://contoso.sharepoint.com/sites/test/SitePages/Home.aspx', 'Site Pages', 1);

            expect(pageViews()[0].properties.spRequestDuration).toBeUndefined();
        });

        test('tracks the search on a modern search results page the browser loaded', () => {
            const url = 'https://contoso.sharepoint.com/sites/test/_layouts/15/search.aspx/siteall?q=Καλημέρα%20κόσμε';
            Object.defineProperty(document, 'URL', { value: url, writable: true, configurable: true });

            tracker.trackCurrentPageViewAndLastPageExit(url, '', undefined);

            expect(searches().length).toBe(1);
            expect(searches()[0].properties.userSearch).toBe('Καλημέρα κόσμε');
            expect(searches()[0].properties.pageRequestId).toBe(wrapper._pageRequestId);
        });

        test('tracks the search on a classic search results page', () => {
            const url = 'https://contoso.sharepoint.com/sites/test/_layouts/15/osssearchresults.aspx?u=x&k=quarterly%20report';
            Object.defineProperty(document, 'URL', { value: url, writable: true, configurable: true });

            tracker.trackCurrentPageViewAndLastPageExit(url, '', undefined);

            expect(searches().map(s => s.properties.userSearch)).toEqual(['quarterly report']);
        });

        test('does not track the same search again for the same page', () => {
            const url = 'https://contoso.sharepoint.com/sites/test/_layouts/15/search.aspx/siteall?q=contoso';
            Object.defineProperty(document, 'URL', { value: url, writable: true, configurable: true });

            tracker.trackCurrentPageViewAndLastPageExit(url, '', undefined);
            tracker.handleModernPageNav(context.webAbsoluteUrl, 'Test Site', context.siteAbsoluteUrl, url);

            expect(searches().length).toBe(1);
        });

        test.each(['positional', 'older snapshot'])('omits unverified metadata when a %s report reaches a later visit', mode => {
            const spy = jest.spyOn(pagePropManager, 'handleNewPage');
            tracker.trackCurrentPageViewAndLastPageExit(document.URL);
            spy.mockClear();
            const url = 'https://contoso.sharepoint.com/sites/other/SitePages/News.aspx';
            Object.defineProperty(document, 'URL', { value: url, writable: true, configurable: true });
            const site = 'https://contoso.sharepoint.com/sites/other';
            const unbound = { url, siteUrl: site, webUrl: site, webTitle: 'Earlier', listTitle: 'Earlier pages', listItemId: 10 };
            window._o365AnalyticsInfo = { siteUrls: [site], visits: mode === 'positional' ? undefined : { currentPageContext: () => unbound } };
            expect(tracker.handleModernPageNav(site, unbound.webTitle, site, url, unbound.listTitle, 10)).toBe(true);
            const view = pageViews()[1];
            expect(view).toMatchObject({ name: new URL(url).pathname, properties: { siteUrl: site, pageLoad: 0 } });
            for (const key of ['pageTitle', 'webTitle', 'webUrl']) expect(view.properties).not.toHaveProperty(key);
            expect(spy).not.toHaveBeenCalled();
        });

        test('a positional sibling web cannot veto the registered collection or identify page metadata', () => {
            const site = context.siteAbsoluteUrl;
            const url = site + '/second/SitePages/News.aspx';
            Object.defineProperty(document, 'URL', { value: url, configurable: true });
            window._o365AnalyticsInfo = { siteUrls: [site] };
            const lookup = jest.spyOn(pagePropManager, 'handleNewPage');
            expect(tracker.handleModernPageNav(site + '/first', 'Earlier', site, url + '?old')).toBe(false);
            expect(tracker.handleModernPageNav(site + '/first', 'Earlier', 'https://contoso.sharepoint.com', url)).toBe(false);
            expect(tracker.handleModernPageNav(site + '/first', 'Earlier', site, url, 'Earlier pages', 10)).toBe(true);
            expect(pageViews()).toHaveLength(1);
            expect(pageViews()[0].properties.siteUrl).toBe(site);
            for (const key of ['pageTitle', 'webTitle', 'webUrl']) expect(pageViews()[0].properties).not.toHaveProperty(key);
            expect(lookup).not.toHaveBeenCalled();
        });
    });
});
