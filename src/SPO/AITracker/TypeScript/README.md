# AITracker.js

The SharePoint page tracker: page views, time on page, link clicks, searches and page metadata, sent to Application Insights for the importer to load into SQL.

It runs on its own on classic SharePoint pages, loaded by a `ScriptLink` custom action. On modern pages the SPFx extension in [`../../ModernPagesAITrackerExtension`](../../ModernPagesAITrackerExtension) bootstraps it. How the two fit together, and the rules the tracker has to keep, are in [`src/SPO/.github/copilot-instructions.md`](../../.github/copilot-instructions.md).

Registering the root collection does not enable tracking in `/sites/<collection>` or `/teams/<collection>`. Each needs its own registration. Only the original document visit owns its DOM title and load timing. SPFx 1.0.1.68 remembers if the browser left that visit while `AITracker.js` was downloading. Returning to the original URL is then a soft navigation, not a second hard load. A detour neither component observed cannot be inferred from URL equality.

Site contents can replace `/_layouts/15/viewlsts.aspx` with the same address plus `?view=14`. AITracker 1.6.18 and SPFx 1.0.1.75 keep the pending visit, including its early clicks and active time. If the view was already sent, the replacement keeps the same request ID for clicks and timing, and the exit retains the URL originally reported. A late script checks the original history entry's key if SPFx did not observe the replacement. Without replacement evidence, a changed query still counts as a different page.

Every modern soft view uses the destination pathname as its name and omits the unverified DOM title. The tracker takes web/list details from a request-bound SPFx snapshot, never from the callback's positional arguments. A fresh navigation event without a request path can establish the visit and collection, but not a list metadata lookup. A contradictory snapshot leaves the visit unreported and its clicks pending for a correct callback; it does not end the preceding request. An older extension can still report the URL and collection, but without the new binding evidence the tracker omits web/list fields. If no eligible report arrives before an unconfirmed visit ends, it is not recorded.

```
npm ci
npx jest              # unit tests
npm run build:prod    # writes ../aitracker.js
```

Bump `AI_TRACKER_VER` in `src/AiTrackerConstants.ts` with every change. It is logged in the browser console on every tracked page, and sent with every page view.

`TrackerTelemetry.ts` uses the Application Insights core, analytics, properties and sender packages. Update the four together. The full web SDK also bundles dependency collection and remote configuration, neither of which the tracker uses. The production build fails above 190 KiB of minified JavaScript; compare the actual bundle and compressed sizes before raising that limit. The tracker must still load as one site-hosted script on classic and modern pages.

Check the serialized envelope when updating the SDK. A tracked page view must not carry the browser's referrer, and a saved event must not acquire its operation name from an untracked site. Pass a measured hard load to both the importer's `pageLoad` field and the SDK's `duration` so a short visit's view enters the sender before its clicks. Leave the SDK duration unset when hard-load timing is unavailable. A navigation without a document load uses the time the tracker saw the page, with explicit zero duration and no document performance breakdown.

In SDK 3.4.6 a supplied duration also triggers an immediate ordinary XHR. The sender moves the view out of its unload queue **before** the collector responds. For the first measured view only, the tracker watches the SDK's serialized item (up to 16 KiB) without extending its lifetime; on browsers without `WeakRef` it holds the item for at most one minute of running timers. On a real, non-BFCache `pagehide`, an outstanding view can join the front of the SDK's unload batch if the batch fits 48 KiB. Nothing is added to cookies or browser storage by the tracker for this fallback. An acknowledged or rejected view isn't replayed; the SDK still owns retries. If the server accepted the original POST but its acknowledgement hasn't reached the tab, the fallback can duplicate that view. Browser quotas or network failures can still lose an upload.

On `pagehide`, hand off the accepted visit's cumulative active time **before** flushing the SDK sender. A different tab's exit cookie may need to be sent before this tab replaces it; an already hidden tab can close without another visibility change. The activity clock starts when the document is visible and stops after 30 seconds without input. TimeMe checks periodically: it includes the grace period but does not charge the time between stopping and the user's return.

For a browser-level check on Windows with Edge and Python Playwright (1.65.3 respects native tab visibility with `connect_over_cdp(no_defaults=True)`), run `python tests\tracker_lifecycle_edge.py` after `npm run build:prod`. The fixture launches a fresh headless profile, checks the Site contents replacement before the tracker loads, closes foreground and already-hidden tabs, checks a native back/forward-cache restore, and reads real SDK POST bodies at loopback. The short-visit test holds the ordinary POST at its CORS preflight, then closes the tab at 50 ms of renderer time; its healthy control releases the preflight before closing. Set `TRACKER_IDLE_WALL_CLOCK=1` to also observe a full 180 seconds of inactivity without advancing timers, or set `TRACKER_TEST_BUNDLE` to test a previous local build. No tenant, existing profile or cloud endpoint is used.
