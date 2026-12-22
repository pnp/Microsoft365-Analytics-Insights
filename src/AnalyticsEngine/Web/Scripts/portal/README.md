# Microsoft 365 Advanced Analytics - Web Portal (`portal`)

A React single-page application that is the whole web experience for the Microsoft 365 Advanced
Analytics Engine. The ASP.NET `Web` project serves it at the site root (`/`, via
`HomeController.Index`) and its built assets live under `/Scripts/portal/build/`.

> This app replaces the old single-purpose `teams-permission-grant` sample and the old
> server-rendered home page. It is built with **Vite + React 19 + TypeScript** and uses
> **Fluent UI React v9** (`@fluentui/react-components`) for an Office 365 look & feel.

## Areas and pages

The portal is split into two areas so the two audiences it serves don't have to wade through
each other's tooling. The area switcher sits in the header; each area has its own left nav.

**Insights** — what the data says, for a business/adoption reader.

| Route (hash) | Page | What it does |
| --- | --- | --- |
| `#/insights/overview` | **Overview** | The landing page. Headline figures for the workloads this deployment actually imports - each one saying whether it is a current inventory, all retained activity or a time window, with the earliest retained and newest record dates for activity and when its import last refreshed it, where known - a system-health snapshot (overall status, per-section state, data freshness and 24h volume) and a short tour of the rest of the portal. |
| `#/insights/reports` | **Reports** | A catalog of the built-in reports, including disabled imports with links to prerequisite explanations. The catalog requests import availability only, not chart data. |
| `#/insights/reports/copilot` | **Copilot usage** | Existing interaction, active-user and app charts, separate from prompt insights and the specialist Adoption page. |
| `#/insights/reports/copilot-prompts` | **Prompt insights** | Existing phrase, sentiment and language charts, plus prompt categories from interaction history. Describes observed prompts, not quality or business outcomes. The sentiment chart says what its score is (Azure AI Language's confidence that a prompt is worded positively - not satisfaction or prompt quality), with examples, how many of the period's prompts were scored, and why a prompt goes unscored. |
| `#/insights/reports/copilot-agents` | **Copilot agents** | Existing agent-execution and interaction charts, with agent-name and top-agent filters. |
| `#/insights/reports/usage` and `#/insights/reports/office-apps` | **Microsoft 365 usage / Office apps** | Existing workload and app usage charts, including platforms, departments and Copilot reach. |
| `#/insights/reports/spo-audit` and `#/insights/reports/web-traffic` | **File activity / Website traffic** | Existing SharePoint/OneDrive audit charts and page-tracker volume charts. Web activity remains a separate explorer. |
| `#/insights/reports/calls` and `#/insights/reports/emails` | **Teams calls / Emails** | Existing call-volume/duration and sent-email charts. Teams Explorer remains separate. |
| `#/insights/copilot-adoption` | **Copilot Adoption** | Which licensed users aren't getting value from their licence, and which unlicensed heavy users have the strongest case for one. Meeting workflow evidence compares retained Copilot meeting-context interactions with recorded Teams workload for the same assessed seat holders and settled days. The Analyst view and Excel include separate occurrence and modality profiles with the same small-group floors as the Executive view. The observed share is a lower bound on people with an interaction, not a recap rate, proof of non-use, or time saved. |
| `#/insights/copilot-investment` | **Copilot investment** | What the organisation invests in Copilot and what observed use supports it. The landing page leads with a verdict, the return and break-even, what would change the answer (the shortfall in active days, reclaim and reassignment), actions grouped by kind of decision, the weekly trend and how far to trust each part. The modelled cost is the analysed licensed users' Microsoft 365 Copilot licences plus their own billed Copilot Studio credits for the same window; preview credit balances are reported beside it and never added, because their accounting period is unverified. Every amount is modelled from the administrator's assumptions (or the reader's own browser-only what-if figures), with a conservative/base/upside value range, break-even minutes, sensitivity, cohorts, organisation and concentration. Tabs: Executive, Value & break-even, Organisation, Credits & sources, People (See PII only, sortable by every column, with a per-person evidence drill-down) and Method. With no organisation figures set, **What-if** explains which figures are needed and offers clearly labelled illustrative example figures that apply only in the reader's browser and are never saved. Excel export carries the same scope and is written in the reader's language (the page passes `language`); its People sheet needs See PII. No figure is a measured saving or an invoice. |
| `#/insights/copilot-spend` | **Copilot spend** | Who consumed Copilot credits, when, from which source and where in the organisation - facts only, with no prices, value or recommendations, so it works before anyone sets the investment assumptions. Two sources kept apart and never added: **Copilot Studio billed usage** (the daily per-agent ledger for the whole organisation, which adds up over the period, by day, Power Platform environment and agent; it names no person, so a filtered view has no Copilot Studio figures and says why) and **Copilot credit balances** (each person's latest preview reading, with its reading date, freshness and an accounting period the source does not confirm; never summed across days). Department, company, country and custom-dimension aggregates are for every reader; the People tab (sortable by every column, with a per-person drill-down), manager grouping and the People sheet of the Excel export need See PII. The administrator's filter and the reader's own filter apply to every figure and the export; a filtered view withholds the tenant-only facts (unmatched charges and accounts, policies, pool balances and the agent ledger) and says so. |
| `#/insights/teams` | **Teams Explorer** | How Microsoft Teams is actually being used: adoption and reach, engagement segments, meeting load and patterns, team/channel health and governance, conversation insight, and champions. Replaces the archived `reports\Misc\Archive\Teams.pbit`. |
| `#/insights/web-activity` | **Web activity** | What people do on the SharePoint intranet: visits and visitors, page views, where visitors arrive and give up (entry/exit pages, bounce, page-to-page journeys), geography, search terms and the terms that lead nowhere, and browser/device/load-time technology. Replaces the Power BI web-traffic report. A reader without See PII sees no search terms and no searches by site, and no page, entry/exit/bounce page, step, flow, clicked element, engagement segment, site, place, browser, device or technology row of fewer than five people: each list leaves those out with its smallest row shown, so no total less the rows shown gives one back, and each card says how many rows it left out. Lists that share a figure leave out the same pages, and the Pages tab's tables show this reader no unique page views, entries, exits or bounces. |
| `#/insights/licence-activity` | **Licence activity** | Whether assigned licences are being used. One sortable table compares every licence - people assigned, a 0-100 adoption score (the share of measured holder-weeks that were active, over the services with a known band) and per-service activity - against the all-licences baseline, with empty and unassigned licences hidden by default. Choosing a licence, or **All licences**, shows each service's activity bands next to the baseline and its rank among the licences, the most and least active people (See PII only, and available for all licences as well as one), and a department and country breakdown. Explanatory notes can be hidden and stay hidden. |
| `#/insights/activity-analysis` | **Activity analysis** | Microsoft 365 activity week by week from the profiling runbooks' weekly roll-up (`profiling.ActivitiesWeeklyColumns`): a metric slicer over the 58 Teams, Outlook, OneDrive, SharePoint, Copilot and Viva Engage metrics, active people by company and department, metrics by week, and a department results matrix (Sum and Unique per metric) with a pinned total. Filters narrow the people by directory attributes, licences held and min/max ranges on each person's totals - all See PII only, because any condition can be differenced against the unfiltered report to single one person out; durations are entered and shown in hours. A department expands to its people, and a Top people list ranks the champions - both See PII only. Replaces the Power BI "Activity Analysis" and "Filter Settings" views. |
| `#/insights/copilot-conversations` | **Copilot conversations** | Full Copilot prompts, responses and response summaries kept when an administrator has switched capture or summaries on. Needs **Conversation content** (`Portal.ConversationContent`). Switching role checks off grants every signed-in user access, names included, and shows a warning. Search any retained UTC date range, with optional app, person and keyword filters (keyword up to 100 characters, ignoring case and accents). There is no 92-day window cap, justification field or new conversation-access logging; existing audit history keeps its expiry policy. Results are one card per conversation, newest matching activity first. App and keyword filters must match the same retained message within the dates: its plain-text preview replaces the opening preview, the matching app is prominent, and other apps with retained content appear as context. Unfiltered cards show the opening prompt. The form folds into an explicit **Conversations containing {app} messages** summary with **Change search**, preserving its app and other filters. Bounded scans may return an empty page with more to read: the page continues at most five more calls, then offers **Keep searching**. Opening a result reads the whole retained thread across apps and dates, oldest first and grouped by turn, labelling each message's app and marking messages that satisfy the search filters. It seeks the first matching message and offers **Jump to matching message** without hiding the surrounding context. **Back to results** and browser Back restore the list without reading it again; Forward does not reopen content. Filters travel only in POST bodies, replies are `no-store`, and content is rendered as plain text. Person selection and names additionally need See PII; without it, people have pseudonymous labels that change when the web app restarts. Message text itself is not de-identified. The global report filter does not apply. Coverage notes distinguish missing, expired or failed capture from no matching activity. Requires `202612161500001_ExplainConversationAppMatches` after the three earlier conversation migrations. |
| `#/insights/agent-costs` | **Agent costs** | What Microsoft charged for Copilot Studio agents, broken down as far as the billing data allows - by agent, environment, harness and billing feature - plus Azure spend for the subscriptions the deployment imports. A breakdown appears only once Microsoft reports the dimension behind it. Figures come from Microsoft's Copilot Credit usage reports, which have no per-person view; neither does Azure spend. Each agent row of the breakdown opens that agent's profile. |
| `#/insights/agent-profile?agentKey=…&days=7\|28\|90\|180` | **Agent profile** | One agent over a rolling window (28 days by default): counted turns, people, active days, a daily trend and the departments of the people who used it; the people who used it most (See PII only); and the Copilot Studio credits billed under its key. Not in the left nav - opened from the agent list on **Copilot Adoption** and the agent breakdown on **Agent costs**. See [Agent profile](#agent-profile). |
| `#/insights/dlp` | **DLP impact** | Where Microsoft Purview Data Loss Prevention policies stopped Microsoft 365 Copilot from using content: which agents and people are most affected, and which policies are responsible. The most-affected people need See PII. |

**Administration** — running the service, for an IT operator.

| Route (hash) | Page | Nav group | What it does |
| --- | --- | --- | --- |
| `#/admin/health` | **Service health** | Service | System health: overview, import liveness, exceptions, component health, data overview and configuration, each lazily loaded from its own cached endpoint. |
| `#/admin/configuration` | **Service configuration** | Service | What this deployment is pointed at: SQL, the storage account (which holds the runtime state table), Cognitive Services and Service Bus, plus the Teams calls import state and the Graph call webhook (with a live validation POST to test it). The **Dead-lettered Teams calls** card shows how many call notifications the calls queue has dead-lettered, asks the activity importer to **Reprocess** them (send back what it could still import) or **Clear** them (delete every one, after a confirmation), and follows the request until the importer records what it did. The portal only records the request, in the `CallDeadLetters` partition of `AnalyticsState`; it needs the calls import, Service Bus and a Storage connection string. |
| `#/admin/install-log` | **Install log** | Service | History of configurations applied to the solution (the `sys_configs` table): when, by whom, install messages, and the config JSON per entry. The API removes every secret from that JSON before returning it, including the encrypted SQL administrator password and app registration secrets that earlier installers recorded, and withholds an entry that is not valid JSON. The most recent is the current configuration. |
| `#/admin/profiling` | **Profiling** | Service | Current state of the profiling data: earliest/latest dates for each compiled profiling table and the source activity tables that feed it (each with the **SQL** behind it), plus a paged view of the profiling runbooks' trace log (`profiling.TraceLogs`). Lets admins quickly check the runbooks have run, data is fresh, and spot errors. |
| `#/admin/teams-permissions` | **Teams permissions** | Connections | Authorise / de-authorise Teams for deep analytics (stores a delegated refresh token per Team in the `TeamsAuth` partition of the `AnalyticsState` Azure Table in the solution's storage account). Ported from the original app. |
| `#/admin/agent-cost-connection` | **Copilot Studio billing connection** | Connections | Connect/reconnect, disconnect and inspect the deployment-wide delegated billing administrator used for Copilot Studio consumption. Administration only; no tokens or named-user analytics are returned to the SPA. |
| `#/admin/copilot-cost-connection` | **Copilot credit history (preview)** | Connections | Connects the deployment-wide work or school account (Microsoft requires the Global Reader role) that the importer reads Copilot credit balances with, checks access to the credit data, and shows the scheduled collection. A saved connection doesn't prove that Microsoft returns usable credit data, and credits are not a bill. |
| `#/admin/user-import` | **User import** | Users & scope | Whether the Graph user import has a stored checkpoint (its `/users/delta` token, kept in the `UserImport` partition of the `AnalyticsState` Azure Table), where it is kept, when the import last completed and how often it runs - and a confirmed **Clear checkpoint** action so the next run reads every user again, optionally on the next import cycle. The in-product version of deleting the stored token by hand (issue #664). The token itself never reaches the browser. |
| `#/admin/user-scope` | **User scope** | Users & scope | The scope `UserGroupsFilter` resolves to (direct members of named Entra ID groups): refresh it, and remove the stored analytics data of people outside it with a purge you can follow and cancel. |
| `#/admin/user-orgs` | **User organisations** | Users & scope | Organisation types that group users by something the directory doesn't track reliably, such as a cost centre or an HR team. A type takes its values from a custom Entra ID attribute, read on every user import, or from an uploaded CSV; a user has at most one value per type. |
| `#/admin/user-lookup` | **User data lookup** | Users & scope | Enter a user's UPN to see all of their data held in SQL: profile, per-category record counts (broken down by workload, including Copilot and Power Platform; each row has a **SQL** button to view & copy the query behind its count), drill-down to recent rows, and which **import workloads** are enabled (so a legitimate 0 count is explained). |
| `#/admin/global-filter` | **Report filter** | Copilot & reporting | The administrator's global report filter: conditions every Insights report except Copilot conversations applies for everyone, on top of their own filters, optionally compared with the viewer's own attributes. Previews the draft against the administrator's own account before saving. Needs See PII as well as Administration. See [The administrator's global filter](#the-administrators-global-filter). |
| `#/admin/copilot-adoption-settings` | **Copilot Adoption settings** | Copilot & reporting | Configures the tenant-wide frequency, depth and breadth weights and adoption-level thresholds. Settings and change history are stored in the `CopilotAdoptionSettings` partition of `AnalyticsState`. |
| `#/admin/copilot-investment-assumptions` | **Copilot investment assumptions** | Copilot & reporting | The organisation's own figures for the Copilot investment report: currency, licence price, credit prices, fully loaded hourly cost, and conservative/base/upside minutes per active day and realisation. Empty until an administrator sets them - the report never models money from a figure nobody chose. Saved with optimistic concurrency and a change history in the `CopilotInvestmentAssumptions` partition of `AnalyticsState`. |
| `#/admin/leadership-cohort` | **Leadership group** | Copilot & reporting | Saves an explicit Entra ID group for the Copilot Adoption comparison and requests membership reads by the activity importer. The response acknowledges durable settings/request storage, not Graph completion. **Check status** retrieves the worker outcome without requesting another read. |
| `#/admin/prompt-categories` | **Prompt categories** | Copilot & reporting | Configures prompt goals and import opt-in. When an Azure OpenAI backend is configured, an explicit test-drive sends one synthetic sample against the saved taxonomy, even with import categorisation off. Shows the selected category, administrator-assigned human mode, taxonomy version and token usage without writing prompts/results or import counters. |
| `#/admin/copilot-audit-backfill` | **Copilot audit backfill** | Copilot & reporting | Starts, follows and cancels an on-demand Audit Search backfill of retained Copilot interaction history, for when the normal audit import can't reach older interactions (a new install, a stopped importer, Copilot import enabled later). Overlap with the live import is de-duplicated. |
| `#/admin/agent365-catalog` | **Agent 365 catalogue** | Copilot & reporting | The latest package catalogue imported from Microsoft Agent 365. It has no owner column, because the catalogue API provides no verified owner field. |

Copilot conversation cards offer a short plain-text preview, not the full original. If the opening
or app-matched original is too large to render as a preview, the card shows the saved response
summary if one is available, or invites the reader to open the conversation. The original remains
available in the conversation while retained; this does not change keyword searching or retention.

Routing uses `HashRouter`, so the whole SPA is served by a single MVC action and no IIS /
MVC route changes are needed to add pages.

The User organisations CSV preview can export rejected rows for repair. This download uses
semicolons in the Spanish portal and commas in the English portal, regardless of the uploaded file's
delimiter. If the spreadsheet expects a different separator, select the download's delimiter when
importing it. Keep the headers and save as UTF-8 CSV when uploading the corrected rows to the same
organisation type. The upload reads the user and value columns, not the original line or reason.
Use **Merge** for a repair file containing just the corrected rows. Report API CSVs and other
downloads retain their existing formats.

Insights uses one workload sidebar: **Copilot**, **Agents**, **Apps & licences**,
**SharePoint & OneDrive**, and **Teams** expand to the existing report and specialist destinations.
Overview, Reports, Emails, Activity analysis and DLP impact remain standalone. Opening a route expands
its active workload; other groups can be expanded manually. Narrow screens use a dismissible overlay
instead of squeezing the report beside the rail. Administration's section headings and permissions
are unchanged, as are existing specialist-page addresses and internal navigation.

Report-derived routes accept `?months=1`, `3` or `6` (default `3`). Period changes replace the current
history entry; switching reports pushes a destination and carries the period, so Back restores the
report and period together. The catalog's links carry that period too. Agent reports also accept
`top=5|8|10|15|20` and `agentName`; Apply/Clear and the count selector update those URL parameters.
Unsupported period/count values display a warning before using the corresponding default.
These controls do not change the independent date-window semantics of Adoption or the explorers.

On the weekly active-users-by-workload chart, open **Weekly values** with the mouse or keyboard to
read each week. A verified zero is `0`; a missing week is **No data**. Hollow diamonds mark lower
bounds, which the table identifies as **at least** the displayed value.

Prompt insights exposes prompt categories when `CopilotInteractionHistory` is enabled without the
Copilot audit import. In that mode it requests only the category report and explains why the other
prompt charts are not requested. Those charts still share the existing audit-report endpoint, so the
UI split does **not** reduce its SQL work or create new analytics. When audit import is on, the usage
and prompt pages render their respective charts from that bundle; Azure AI Language availability is
still reported by the server. Categories are requested only with history import enabled. Nothing in
the report enables history import, categorisation or cognitive enrichment.

The category mix is a proportional treemap with exact counts and shares beneath it. Tile colours
match the Directing, Supervising and Unassigned summaries; the leading assigned human mode is
highlighted, with explicit tied/no-assignment states. Mode totals use the immutable taxonomy for
the selected version, not today's administration settings. Human modes are administrator annotations
of goals, not behaviours inferred by the model. Every share uses the sum of the displayed,
privacy-eligible classified categories (including Unassigned); suppressed categories are never
reconstructed and `not-classified` is shown separately, outside the denominator. Thus these are
shares of the displayed classified sample, not all tenant prompts or all people. Weekly trend
suppression and gaps are unchanged. The breakdown uses the existing report response, with no
additional SQL queries or schema/configuration changes.

The administration test-drive uses `POST api/PromptCategories/test`, protected by Administration
and the same-origin XHR filter. Save or discard edits before testing; the submitted taxonomy version
must still match the stored configuration. Samples are limited to 5,000 characters (longer requests
are rejected, not truncated), and a process-wide gate admits at most two concurrent tests without
queueing. Storage reads and model calls have separate 10-second and 20-second deadlines. The shared
Azure OpenAI backend uses the importer's structured-output schema and key-to-Entra fallback; the
web app does not reference an importer engine. A malformed model response fails the test rather than
displaying the importer's `Other` fallback. A valid `Other` selection remains a successful test.
No model explanations, raw responses, endpoint/key details or sample text are returned. Tests incur
model usage but never opt the importer in, change the taxonomy or write classification/report data.
The portal keeps the sample/result only in component memory; Azure's deployment-side handling still
applies, so use synthetic text rather than personal or confidential data.

Import availability is shared between the sidebar and report through `ReportAreasProvider`. Disabled
report leaves are omitted from the rail unless directly opened, but remain in the catalog. A direct
link explains the prerequisite without redirecting or requesting the disabled workload's charts.
Availability-read failures are shown with a retry, never presented as disabled imports or empty data.

`src/navigation.tsx` is the single source of truth for both the router and the left nav, so
the two cannot drift. Built-in chart routes and catalog entries share `src/reportNavigation.ts`;
specialist routes remain in `ROUTES`, with an optional workload association. The tables above are a
copy for readers, and can drift: when you add a route to `ROUTES`, add it to them too, and add its
controller to [Backend APIs used](#backend-apis-used).

> The pre-split routes (`#/home`, `#/reports`, `#/teams`, `#/health`, ...) are **not**
> redirected. Anything unrecognised falls back to the Insights overview.

## Leadership membership requests

The leadership admin API does not run Graph or SQL in an HTTP request. Settings are durably saved in
the `LeadershipCohort` partition of `AnalyticsState`; a new settings revision is due in the activity
importer's next available cycle. Explicit read requests use a separate `RefreshRequest` row for
the currently configured group, so they cannot overwrite a concurrently saved group. Each worker snapshot
acknowledges the request ID it started with; a newer request remains pending. Requests survive
web-app/importer restarts, and a failed outcome is still an acknowledged attempt (normally retried
after one hour). No new SQL migration or installer configuration is needed.

The report comparison reads settings, the snapshot header and the durable request together whenever
its 60-second header cache expires (or immediately after a local save/request invalidates it).
An unacknowledged request yields `pendingRefresh` without loading member pages or returning the
previous figures. Only a snapshot acknowledging that request clears pending: success exposes the
new membership, failure exposes its unavailable reason. A newer request made during a worker write
stays pending. Unreachable or malformed request state fails closed as `stateUnavailable`, cached for
15 seconds. Other web instances can retain their previous cached comparison for up to 60 seconds;
this bounded cache policy is unchanged.

A save/read request returns the configured group with `refresh: null` (pending). Keep the
Office 365 activity importer running and use **Check status** after its next cycle; Graph retries
may delay that cycle. A membership failure is shown as a refresh outcome, not a settings-save
error. Clearing the group immediately disables the comparison. Status/storage operations share
a cancellable 30-second request deadline, below App Service's HTTP deadline. If storage cannot
acknowledge a write, check status before retrying: as with any network write, an interrupted
response does not prove that the write failed.

## Copilot Adoption score settings

Copilot Adoption score-settings reads and saves have a cancellable **10-second storage deadline**,
including lazy opening of `AnalyticsState`. Every adoption report request reads the current settings
before consulting the analysis cache. A storage deadline or outage returns the existing
settings-unavailable **503**, never a report scored with last-known or default rules. Administration
reads, saves and resets use the same deadline; a cancelled client request remains a cancellation.
After an interrupted save, read the current settings before retrying because a network timeout
cannot prove whether a conditional write committed. No additional app setting or installer
configuration is required.

## Copilot Studio billing administrator connection

Copilot Studio credit **consumption** is read with a delegated administrator, because Microsoft's Power
Platform licensing API refuses the runtime application's app-only identity on every consumption route.
Only the tenant **capacity** read (and Azure Cost Management) stays app-only. With no connection the
importer still imports capacity, makes no consumption calls and records a non-error
"connection required" state (`agentCosts.import.connectionRequired`) instead of a 403 every cycle.
A failed connected identity never silently falls back or reports success.

The Administration connection page shows a green checkmark and the connected administrator's
account, read from the encrypted MSAL cache without requesting a token or calling Power Platform.
New connections also retain the UTC time at which billing access was verified; old caches still show
the account but omit that timestamp rather than inventing one. Refreshing tokens preserves the original
verification time. This is saved-connection status, not proof that the latest usage import succeeded.
An unreadable cache requires reconnection, and a failed status refresh removes stale success details.
Only operational account metadata is returned to administrators, never tokens or the cache itself.

**Prepaid credits and Azure charges are separate measures.** The report explicitly shows prepaid
Copilot Credits consumed from the tenant capacity snapshot, including Microsoft's consumption period
and timestamp, alongside Azure monetary spend for the selected date window. The snapshot is not
recalculated for that window. Prepaid consumption is pooled, not attributed to individual purchased
packs. Per-agent "billed credits" means chargeable usage, not necessarily an additional Azure charge.
Pay-as-you-go credit consumption is shown only if the entitlement API supplies it; a missing value is
not zero and is never inferred from `payGo.entitled` or by subtracting per-agent totals from capacity.
Credits and money are never added together. Both import toggles can be enabled independently.

**Health checks the billing connection only when Copilot Studio credit tracking is enabled.**
Component health shows whether a Power Platform billing administrator connection is saved.
A missing connection, a required reconnect, or an unreadable connection store degrades the overall
health status and points to Administration > Agent costs. This is a saved-connection check, not a
live Power Platform token validation. Azure-cost-only tracking does not require this connection
and does not add the check.

**How per-agent figures are built (#914).** Microsoft has marked every Entitlement Insight consumption
operation deprecated ([Learn](https://learn.microsoft.com/rest/api/power-platform/licensing/entitlement-insight)),
and a Microsoft collaborator said they are intended for internal Microsoft scenarios such as the Power Platform
admin center ([Power CAT](https://github.com/microsoft/Power-CAT-Copilot-Studio-Kit/issues/855)). On the test
tenant they now refuse every identity tried with HTTP 403 and an empty body - including accounts with the Power
Platform Administrator role, and Microsoft's own Azure CLI - and other customers report the same refusal on a
related route. Adding roles or reconnecting doesn't bring them back, so the importer no longer calls
`/MCSMessages/users`, `/users/{id}/resources` or `/resources`. It reads Microsoft's
[Copilot Credit usage reports API](https://learn.microsoft.com/power-platform/admin/programmability-tutorial-download-copilot-credit-usage-reports)
(public preview) instead: `POST /copilotstudio/licensing/reports/FeatureDetailsPerResource` for a `Daily`
JSON report of the trailing window ending yesterday (UTC; 28 days by default, which is also the cap), then polls the returned `Location` until `status`
is `Succeeded` (a 200 does not mean ready) and downloads the gzip-compressed file. A report takes minutes, so
the import never waits inside a cycle: it stores the pending operation and resumes it on later cycles once
`Retry-After` has passed, never requesting a second report while one is pending. Each finished report
**replaces** every stored row of the days it has rows for in `copilot_studio_credit_daily` (rows from older
builds included); a day it has no rows for keeps what was stored, so an empty report changes nothing. Rows are
summed per day x environment x agent x billing feature; the report's channel, tool, model and
knowledge-source split is not stored.

**No people.** The report has no person column, so new rows have no `distinct_users`, and there is no
per-person Copilot Studio view: the per-person panel and `/api/AgentCosts/users` are gone, and
`copilot_studio_credit_user_daily` keeps only the rows older builds wrote.

**The privacy floor on the per-agent ledger (#844).** One rule for Agent costs, Copilot spend and Copilot
investment and their exports (`CopilotStudioLedgerFloor`). A line with no number of people - every line from the
usage reports, and any older line Microsoft reported without a count - is billing per agent with no person in it,
so like Azure costs it is shown to every signed-in reader. A line Microsoft reported fewer than 5 people on (only
imports before the usage reports carry a count) is withheld from a reader without See PII, and so is every line
without a count in the same calendar month: the capacity tiles are month-to-date tenant totals, so those lines are
what keep the month's total less the lines shown from giving the small line back. Every figure such a reader is
given adds up shown lines only.

**Limits.** The window is capped at Microsoft's 30-day report lookback. Microsoft's service protection limits
are tenant-wide: a `429` on a report request starts nothing and the next request waits at least its
`Retry-After`; a report not ready after 12 hours is abandoned; a failed report is never resumed.

Route access, verified live on a demo tenant (2026-12-02): with the product's own runtime app registration and
its existing delegated consent, the usage reports accept a Global Administrator; capacity and environments
still answer; `/users` refused every identity tried. The connection is verified by requesting a one-day `Summary`
report for yesterday (202 required; it is never downloaded).

Setup for a build containing this page:

1. On the **runtime** app registration, open **Authentication** and add a **Web** redirect URI
   `https://<portal-host>/signin-agent-costs`. The server builds it from `WebAppURL.TrimEnd('/')`
   plus `/signin-agent-costs`. Register each hosted slot/local instance separately; for the synthetic
   example `WebAppURL=https://localhost:44400/`, its callback is `https://localhost:44400/signin-agent-costs`.
   Use your actual local port, not the example's. Keep the existing portal and Teams callbacks.
   Do not select SPA/mobile, append a hash route, or add a trailing slash after the callback path.
   The callback uses a separate passive Katana OIDC v2 middleware; normal sign-in requests no billing scopes.
2. Under **API permissions → Add a permission → APIs my organization uses**, search for
   **Power Platform API**, application ID `8578e004-a5c6-46e7-913e-12f58912df43`,
   not a similarly named legacy resource. Select **Delegated permissions**, add
   **CopilotStudio.Licenses.Read** and **EnvironmentManagement.Environments.Read**, then
   **Grant admin consent** and confirm the granted status. These are advertised read-only permissions;
   if absent in your tenant, consult Microsoft rather than inventing a scope or substituting write access.
   The connection uses the documented
   `https://api.powerplatform.com/.default` scope plus `openid profile offline_access`.
   `.default` selects the app's configured delegated permissions; it is not a permission to add.
   The entitlement REST reference documents `.default`; it does **not** document a `Licensing.Read`
   scope, so this feature does not invent one or claim a generic allocation permission guarantees entitlement access.
   See Microsoft's [authentication guide](https://learn.microsoft.com/power-platform/admin/programmability-authentication-v2),
   [permission reference](https://learn.microsoft.com/power-platform/admin/programmability-permission-reference), and
   [resources endpoint reference](https://learn.microsoft.com/rest/api/power-platform/licensing/entitlement-insight/get-tenant-resources-across-environments).
3. Configure the existing `Storage` connection string, Table service reachability and the runtime identity's
   **Storage Table Data Contributor** access. Both portal and importer must use the same Storage and runtime
   credential. Missing/unreachable Storage is explicit; there is no browser-only or in-memory token fallback.
4. Sign in to the portal with **Portal.Administration**, using an account with the **Global Administrator**,
   **Power Platform Administrator** or **Dynamics 365 Administrator** role - the usage reports accept no other.
   Under Administration → Copilot Studio billing connection, connect the **same account**. The server verifies MSAL can
   renew the credential and that Microsoft accepts a usage report request before publishing the connection.
5. Keep the Copilot Studio credit import toggle enabled. A successful connection or disconnect changes the
   credit cadence generation, so the next cycle does not wait behind the previous 24-hour stamp.

Setup failures:

| Error | Fix |
| --- | --- |
| `AADSTS650057` / Invalid resource | Configure the **Power Platform API** delegated permissions and grant consent on the runtime registration. Power Platform Reader RBAC alone does not configure an Entra requested resource. |
| `AADSTS50011` / Redirect URI mismatch | Add the exact callback shown in the error to **Authentication → Web**, including the instance's scheme, host, local port and path. A hosted callback does not cover localhost. If a hosted instance sends localhost, correct its `WebAppURL` instead. |
| Administrator consent required | Grant consent using an authorized Entra administrator, then start a fresh connection attempt. |
| Account mismatch | Connect the same account signed into the portal; it needs the portal's Administration permission. |
| `adminRoleRequired` (HTTP 403) | The usage report request was refused: the account must be a Global, Power Platform or Dynamics 365 Administrator. The connection is not published. |
| `reportsBusy` (HTTP 429) | Microsoft's tenant-wide service protection turned the request down; nothing is wrong with the account. Try again later. |
| `reportsUnavailable` (HTTP 404) | Microsoft says licensing reports aren't available for the tenant (the API is in preview; sovereign clouds aren't supported). |

After fixing registration, retry Connect, refresh status and verify the next credit import succeeds.
Registration changes alone do not require a deployment or SQL migration; successful sign-in alone
does not prove a successful connection/import.

Security and operational contract:

- Same-origin XHR POST issues the short-lived, protected connect intent; MVC refuses direct/tampered or
  account-mismatched intents and separately enforces Administration. Katana validates the OIDC state,
  ID-token issuer/audience and nonce; the callback also binds the tenant/object ID and Administration role
  to the initiator and ignores any supplied return URL.
- MSAL owns code redemption, refresh-token rotation and serialization. Its complete user cache is stored
  encrypted and authenticated in `AnalyticsState`, partition **AgentCostDelegatedAuth**. The runtime secret
  derives AES/HMAC keys; certificate mode wraps random AES/HMAC keys with the runtime certificate.
  Neither credentials nor tenant response payloads enter the connection status, browser, or connection logs.
- State addresses: **Connection** is the active generation pointer; **Cache_&lt;generation&gt;** and
  **Error_&lt;generation&gt;** belong to that generation. Refresh writes cannot replace the pointer, so an old
  refresh cannot undo disconnect/reconnect. Cache/error rows expire 90 days after their last write; old
  replaced generations age out. Keep this partition restricted like credentials, including backups.
- ImportSchedule retains the legacy **CopilotStudioCreditsLastImported** key when no connection has ever
  existed. A changed connection uses **CopilotStudioCreditsLastImported_&lt;generation&gt;**.
  **AzureCostLastImported** is unchanged. To force an existing connection's retry, clear its matching stamp.
  **CopilotStudioCreditsReportOperation_&lt;generation&gt;** holds the usage report being generated (operation URL, window,
  next poll); delete it to make the next due run request a new report.
- Revocation, refresh expiry, consent/Conditional Access challenges or a consumption 401 set
  **Reconnect needed**. A transient token or Storage outage does not erase the connection. Reconnect with
  an account whose access and policies permit unattended refresh; this flow does not bypass Conditional Access.
  Credential replacement can make the saved cache unreadable and require reconnection.
- A usage-report 403 sets **Administrator role required** instead: the token was accepted, but the account is not
  a Global, Power Platform or Dynamics 365 Administrator. It does not block token refresh and clears itself after
  the next request Microsoft accepts; the connect probe reports it as the `adminRoleRequired` outcome (a 401
  there stays `accessDenied`). A `RouteRefused_<generation>` marker left by builds before #914's fix is ignored
  and deleted, so it cannot block or mislabel the connection after an upgrade.
- Import diagnostics `agentCosts.import.reconnectNeeded`, `agentCosts.import.adminRoleRequired`,
  `agentCosts.import.reportsBusy`, `agentCosts.import.reportsUnavailable` and `agentCosts.import.tokenUnavailable`
  are stable keys, translated on the cost page. `agentCosts.import.routeRefused` is no longer written; it stays
  translated for an import-log row an older build left.
- Disconnect stops new imports using the connection, not an import already in progress; it does not revoke Entra
  consent or erase imported cost data. Manage the consent separately in Entra if that is also required.

There is no SQL migration, installer configuration schema change or new app setting. Registration and
live delegated authorization must be performed by the deployment administrator after upgrade; tests use
synthetic identity-provider/API responses and do not prove access for a particular deployment.

## Agent profile

`#/insights/agent-profile` (`src/pages/AgentProfilePage.tsx`) describes one agent over a rolling window, from
`api/AgentProfile` (`AgentProfileAPIController`). It is not in the left nav: the agent list on **Copilot Adoption** and
the agent breakdown on **Agent costs** link to it.

- **One agent is its stable key.** The route takes `agentKey`, the `copilot_agents.agent_id` that Copilot interaction
  records carry, never a display name: a name can change, and two agents can share one. The page shows the latest
  name imported and lists any other names stored against the key by builds before #699. A key no interaction has
  carried answers `404 agentNotFound`, and the page says so and links to the two lists that open profiles. Agent
  costs links by the ledger's agent ID, which is not proven to equal the interaction key for every agent, so a profile
  opened from there can show the agent as not found while still showing its credits.
- **The period** is a rolling window of 7, 28, 90 or 180 days ending today, 28 by default, kept in the URL as `days`.
  A link from a page with another period opens the nearest window, the shorter on a tie (Agent costs' 30 days opens
  28). Changing the window replaces the history entry.
- **Usage** (`/summary`) is counted the way every agent report counts it: one counted turn per Copilot turn, without
  a turn's extra records or maker testing in the Copilot Studio test pane (#699). It shows counted turns, people,
  active days, the first and last active dates, a daily trend over the whole window and the departments of the people
  who used the agent. The administrator's global filter applies. Turns that can't be matched to a person are
  counted, but name no one.
- **The privacy floor (#844).** For a reader without See PII, every usage figure is withheld (never shown as zero)
  when one to four people used the agent; a trend date or department of one to four people is withheld, together
  with the smallest one still shown beside it, so a total less the rows shown never gives a small group back. A
  date shown to such a reader carries its turns and no people, and a department its people and no turns (the
  table then drops its turns column and says why), so no figure of one can be set against the other. The
  other periods are [rounded](#rounded-periods).
  The most active people (`/people`: up to 50, with department, job title, counted turns, active days and last active date) name
  people, so the server refuses them without See PII and the page never asks for them, showing the shared
  `PiiHiddenNote` instead.
- **Costs** (`/costs`) load separately from usage, so a failure in one costs only that card:
  - **Copilot Studio credits billed** are the ledger lines whose `ResourceID` is the agent key: equal under the
    database's collation and of equal length, the same comparison the usage lookup makes. Nothing is
    matched by name. The card says when the period has ledger lines but none carries this key, and when no line was
    imported for the period at all. Lines are held to the same floor as on Agent costs.
  - **Azure spend** is always shown as not attributable: Azure bills resources, and no imported Azure cost row names
    an agent.
  - **No cost per person, anywhere.** Microsoft bills Copilot Studio per agent, environment and feature and Azure per
    resource, and no supported API gives Copilot Studio credits per person, so dividing an agent's bill among its
    people would invent a figure.

### Conversation content (next)

The profile does not show prompts, responses or summaries yet, and has no placeholder for them. They will come only
through milestone 27's governed capture and its `Portal.ConversationContent` role, in a section that loads on its
own, independent of usage and costs. When that section has no content to show, it must say which of these is the
case and never present one as another:

| State | Meaning |
| --- | --- |
| `captureOff` | Content capture is switched off for this deployment. |
| `roleMissing` | The reader doesn't hold `Portal.ConversationContent`. |
| `sourceExcludesCopilotStudio` | The agent is a Copilot Studio agent, and Graph's interaction history (`getAllEnterpriseInteractions`) excludes those. The opt-in Dataverse transcript source is follow-up #954. |
| `cannotAttributeFromSource` | The source's records can't be tied to this agent's key without guessing. `copilot_interactions` has no agent column; its only route to an agent is its session's `session_ref` (`copilot_interaction_sessions`), which the importer documents as the audit feed's `copilot_chats.thread_id`, and a thread is not yet proven to involve only one agent. |
| `noActivity` | Content is available for this agent, but it had no counted turns in the window. Only this state means "no activity". |

## Permissions

The portal reads `GET /api/PortalAccess` once at startup through `PortalAccessProvider`.
Components use `usePortalAccess()` to check the three app-role permissions:

| Permission | Wire name | Entra app role |
| --- | --- | --- |
| Administration | `administration` | `Portal.Administration` |
| See PII | `seePii` | `Portal.SeePII` |
| Conversation content | `conversationContent` | `Portal.ConversationContent` |

**Conversation content guards the text of Copilot prompts, responses and response summaries.**
Administration and See PII do not imply it, so with role checks on only its own app role grants it. On
the Copilot conversations page, names and user principal names additionally need See PII. Switching
role checks off (`EnforcePortalRoles=false`) grants every signed-in user all three permissions,
conversation text and names included, and the shell then shows its role-checks-off warning in
Administration and on every route that requires `conversationContent`. A route that shows conversation
text adds `requires: 'conversationContent'`.

The Copilot credit-history connection under **Administration > Service configuration** uses
`administration` for all six `CopilotCostConnection` API actions and the dedicated callback.
There is no separate connection-operator role. Tenant, application, object-ID and browser bindings
still apply even if `EnforcePortalRoles=false`. The portal lists the four Graph delegated read
scopes, admin consent, the reader's active tenant-wide Global Reader role, application
`User.Read.All` for directory inventory, and the Table-storage/callback prerequisites. Portal
Administration is not a Microsoft Graph permission and does not grant the reader source access.

`src/navigation.tsx` has a `requires` field for areas and routes. New administration pages must
live in the `admin` area so they inherit `administration`; a route that exposes individual people
adds `requires: 'seePii'`. New per-person UI inside an aggregate page must check `seePii`, avoid
calling the per-person endpoint without it, and render the shared `PiiHiddenNote` instead.

The server enforces both permissions on its own (see *Portal permissions* in
`src/AnalyticsEngine/.github/copilot-instructions.md`); the portal's job is to not offer what the
server would refuse. So:

- **It fails closed.** Until `/api/PortalAccess` answers, the shell shows only a spinner; if it cannot
  be read, the portal behaves as if neither permission is held and says so.
- **A refusal is an error, not an empty result.** `apiFetch` turns the server's
  `403 { code: 'portalPermissionRequired' }` into a `PortalPermissionError` carrying a translated
  message, so a call the page should not have made fails loudly rather than rendering "no data".
- **Tests default to Administration and See PII.** `renderWithProvider` wraps the tree in a `PortalAccessProvider`
  holding `ALL_GRANTED_PORTAL_ACCESS`: Administration and See PII, but not
  conversation content. So existing tests see the whole portal except the Copilot conversations page. A test
  of that page passes `{ access: { ...ALL_GRANTED_PORTAL_ACCESS, conversationContent: true } }`, and a test of
  a restricted view passes `{ access: { administration: false, seePii: false } }`. Fields left out of
  `access` are treated as not held.

### Rounded periods

The periods a report offers all end today, so one less another would give the figures of the days between, which can be
those of a group too small to show. A reader without See PII therefore gets exact figures for the report's default
period only, 28 days (three months on Reports), and rounded ones for every other (#844):

- **The server rounds** (`Common.Entities.PeriodRounding`), after it has withheld the small groups and before the page,
  a CSV or a workbook is made, so all of them carry the same figures. People go to the nearest 5, amounts to 1, 1.2,
  1.5, 2, 2.5, 3, 4, 5, 6 or 8 times a power of ten, percentages to the nearest 5, and dates to the week. A share,
  average or total is worked out again from the rounded figures. A figure that is the same whatever the period, such as
  the number of licences assigned, is not rounded.
- **The response says `rounded: true`**, only when it is. The page shows `RoundedFiguresNote`, a workbook carries the
  same note, and a CSV's file name ends in `-rounded`.
- **Copilot spend, Agent costs and the credit-balance trends are never rounded**: each adds up billing lines that are
  shown or withheld alike in every period, or gives a reading of one date.
- **A new report with a period** implements `IPeriodRounded` and passes its reader's copy through
  `PeriodRounding.ForPeriod`. `PeriodRoundingTests` fails for a figure that comes back exact without being marked
  `[RoundedAs(FigureKind.Exact)]`.

## Authentication

The user signs in via the server's Azure AD (OIDC) redirect, which gates the `[Authorize]`'d
host action. Signing in asks for `openid email profile` only — nothing that needs consent beyond
signing in — so an optional feature's permissions can never lock anyone out of the portal
(issue #670: it used to redeem every sign-in's code for the Teams scopes, and a tenant that hadn't
granted them got a server error instead of the portal).

The only page that needs the admin's own Microsoft Graph token is **Teams permissions** (Teams deep
analytics), and it asks for the delegated `Team.ReadBasic.All` and `ChannelMessage.Read.All`
permissions **on demand**. When the site has no Graph token for the session, the page offers
*Connect to Microsoft Teams*: a full-page POST to `/Account/ConnectTeams` (`src/auth/serverPost.ts`; the
server refuses a GET, and a POST another site sent, so a link elsewhere can't start it), which re-runs the
OIDC challenge marked as a Teams connection. The callback redeems the authorisation code for the
Teams scopes and captures the OAuth **refresh token** into the encrypted, httpOnly auth cookie.
If Entra ID refuses — no admin consent, or the prompt was declined — the admin comes back to the
page still signed in, with an outcome key
(`?teamsConnect=consent_required|access_denied|failed&teamsConnectError=AADSTS…`) that
`src/auth/teamsConnect.ts` turns into translated guidance. The server half is
`App_Start/DelegatedGraphConsent.cs`, and `src/i18n/lint/serverAuthoredText.test.ts` keeps the two
in step.

The SPA then gets a fresh Graph **access token** from `api/SiteTokenAPI` (which mints one from the
cookie's refresh token). Nothing about the signed-in admin's token is stored server-side.
`TeamsAuthAPIController.Put` copies that refresh token into the `TeamsAuth` partition of the
`AnalyticsState` Azure Table only for each Team the admin explicitly authorises, so the importer
can read that Team's channels. When there is no refresh token, or the one in the cookie no longer
works (expired, revoked, or blocked by a sign-in-frequency policy), `SiteTokenAPI` answers `401`
and the page offers the Teams connection again. It never falls back to a carried access token:
that short-lived token would normally already be expired, so Graph would reject it and the page
could only say "No Teams found".

There is **no client-side sign-in**. A client-side MSAL fallback used to exist for when
`SiteTokenAPI` returned no token, but it was pinned to a hard-coded app registration that no
longer resolves (`AADSTS5000224`), so it could not sign anyone in — it only replaced a clear
failure with an opaque popup error, while adding `@azure/msal-browser` to the initial bundle for
every page. The Teams permissions page offers the Teams connection instead when no token is available.

### Expired sessions

Every call to the site's own API goes through `apiFetch` (`src/api/http.ts`) rather than raw
`fetch`. That exists because of how an expired session used to surface: the OIDC middleware runs
in Active mode, so it turns the 401 from an `[Authorize]`'d controller into a **302 to
login.microsoftonline.com**. A top-level navigation follows that happily, but `fetch` follows it
cross-origin, the login page carries no CORS headers, and the call rejects with an opaque
`TypeError: Failed to fetch`. Leave the portal open long enough — or let the App Service recycle,
so the new instance can't decrypt the old auth cookie — and every page started failing with a
network-looking error that was really just "please sign in again".

`Startup.ConfigureAuth` now suppresses that redirect for API requests (matched by the `/api` path
or the `X-Requested-With: XMLHttpRequest` header `apiFetch` always sends) and returns a plain
`401` carrying `X-Auth-Session-Expired: true`. `apiFetch` watches for that header and
re-authenticates with a full-page navigation, which is the only thing that can complete the OIDC
round-trip — and normally completes silently, because the user's Entra session outlives the
site's. The current hash route is stashed first and restored by `restoreRouteAfterReauth()` in
`main.tsx`, so the user lands back where they were, and a `sessionStorage` flag makes it one-shot
so a session that can't be re-established fails loudly instead of looping.

The header matters: a bare 401 is **not** enough to conclude the session is gone. `SiteTokenAPI`
returns 401 to mean "you are signed in, but I have no Graph refresh token for you" — the server
only sets the header when there is genuinely no authenticated user, so that case still shows the
Teams page's *Connect to Microsoft Teams* prompt instead of bouncing through a pointless sign-in.

Graph access tokens are fetched at the point of use (`src/auth/siteToken.ts`), never cached on a
page, because they only last about an hour and the pages that need them are ones an admin leaves
open. They are used for the SPA's **direct** calls to `graph.microsoft.com` (the Teams page's
profile and joined-teams lookups). The Teams authorisation save does **not** send one:
`TeamsAuthAPIController.Put` authorises each Team with the refresh token it already holds in the
auth cookie, so a token in the request body would be ignored.

## Backend APIs used

| Window var | Endpoint | Purpose |
| --- | --- | --- |
| `o365AnalyticsTokenAPI` | `api/SiteTokenAPI` | Fresh Graph access token for the signed-in admin (minted from the cookie refresh token). |
| `o365AnalyticsAuthAPI` | `api/TeamsAuthAPI` | Get / set Teams deep-analytics authorisation. |
| _(none - origin-relative)_ | `api/AgentCostConnection` | Administration-only delegated billing status, same-origin `/begin` and `/disconnect` POSTs. |
| `o365AnalyticsUserLookupAPI` | `api/UserDataLookup` | User data lookup (summary + per-category detail). |
| `o365AnalyticsSystemStatusAPI` | `api/SystemStatus` | System status / configuration for the Overview and Service configuration pages, plus the record counts for the imports this deployment runs. Each count carries facts, never sentences: its `kind` (`inventory`, `retainedActivity` or `window`, with `windowDays`), and where they can be read cheaply `earliestUtc` / `newestUtc` (activity tables with an index leading on the date; the UTC day only, always midnight) and `lastRefreshUtc` (the import completion stamp, for users, licences and Teams). |
| `o365AnalyticsInstallLogAPI` | `api/InstallLog` | Install log (config history from `sys_configs`) for the Install Log page. |
| `o365AnalyticsProfilingStatusAPI` | `api/ProfilingStatus` | Profiling data freshness + paged `profiling.TraceLogs` for the Profiling page. |
| `o365AnalyticsReportsAPI` | `api/Reports` | Lite in-app reports: enabled areas (`/areas`) + weekly usage charts per area (`/copilot`, `/copilot-agents`, `/usage`, `/office-apps`, `/spo-audit`, `/web-traffic`, `/calls`, `/emails`). The `/copilot` prompt-sentiment chart carries `coverage` (`scored` of `total` user prompts in the period), from the same query as its weekly mean. When Azure AI Language is configured, `/copilot` omits both the prompt phrase and language charts for readers without See PII and sends `promptBreakdownsWithheld: true` for every period, regardless of the data. Usage, sentiment and the separate Prompt categories report are unchanged. For a reader without See PII, the Office apps department and email-domain grids leave out columns of fewer than five people and withhold cells of one to four, and the Copilot agents charts are the top agents of those five or more people used, without saying how many others were left out. That reader's charts also withhold every weekly point of one to four people, and a chart carries `periodWithheld` and no figures when that few people are behind its whole period. |
| `o365AnalyticsCopilotAdoptionAPI` | `api/CopilotAdoption` | Copilot licence adoption: availability, executive summary, licensed-user and licence-opportunity lists, and their CSV exports. Every endpoint takes the page-wide `userFilter` - see [The user filter](#the-user-filter). The summary, licence types, filters, queries and workbook are aggregates for every reader; the per-person lists and their exports need See PII, and so does anything that narrows the population: an `emailDomain`, a `userFilter` or a `seatLicenceTypeIds` override of the automatic Copilot seat classification. For a reader without See PII, the summary, `/licence-types` and the workbook withhold the idle-seat count (`assignedIdleUsers: null`, `assignedIdleWithheld`, `assignedIdleWithheldReason`) of a Copilot seat fewer than 5 people hold, and of the smallest other Copilot seat that would give it back with the reclaimable total (#844). The summary and the workbook also floor each population on an email-domain row on its own - seat holders, unlicensed Chat users, licence candidates - with its figures `null` and the reason in `seatHoldersWithheld`, `unlicensedUsersWithheld` or `licenceCandidatesWithheld` (`fewPeople`); and wherever rows are published beside a total - the domains' columns, the departments' `recommendedCandidates` and `opportunityByDepartment` beside `recommendedForLicence`, and `managerModellingByDepartment` beside the whole population's manager figures - the smallest rows shown are withheld too (`revealsSmallerGroup`, in `recommendedCandidatesWithheld`, `opportunityByDepartmentWithheld`, `managersWithheld`, `comparisonWithheld` and `seatSplitWithheld`), so the total less the rows shown never gives back fewer than 5 people (#844). Before those, the department, country and accountability breakdowns, the `combinedByDepartment` unlicensed side and agent figures, and its `agentBuilders` (a count of 1-4 withheld first, `agentBuildersWithheld: fewPeople`) leave out their smallest listed group from every view of them whenever they leave a group out: a withheld row is left out, a withheld side or agent figure of `combinedByDepartment` is `null` with `licensedWithheld`, `unlicensedWithheld`, `agentFiguresWithheldReason` or `agentBuildersWithheld` (`revealsSmallerGroup`) and `minimumPeople`, and `smallestGroupsWithheld` names the breakdowns that did (`departments`, `countries`, `accountability`, `unlicensedDepartments`, `agentDepartments`, `builderDepartments`). The totals over the whole scope hold the floor too: when one to four people are behind the licensed activity, the interactions, a week, a cohort or a growth figure, the response carries null and a `*Withheld` flag. An agent one to four people used is listed by name with no figures, together with the smallest other agent. |
| _(none - origin-relative)_ | `api/CopilotInvestment` | Copilot investment: `/availability`, `/summary` (aggregates for every reader; a `userFilter` or a grouping that names people, such as `manager`, needs See PII), `/trend` (credit-balance snapshots, never summed), `/people` and `/person/{userId}` (See PII only) and `/export/workbook` (its People sheet only with See PII; `language=en\|es` writes it in that language, English when absent or unrecognised, from this catalog's `copilotInvestment.workbook.*` keys, which `Common.Entities` embeds - so a workbook key is translated, placeholder-checked and gated like any page text, and an error the link answers with is plain text in the same language). For a reader without See PII, when the report covers one to four seat holders, `/summary` returns `suppressed: true` and both the summary and workbook show the scoped seat count and report dates instead of investment figures or evidence. Every endpoint takes `windowDays`, the page-wide `userFilter` and optional what-if figures (`currency`, `seatPrice`, `creditPrice`, `studioCreditPrice`, `hourlyCost`, `minutesLow/Base/High`, `realisationLow/Base/High`, parsed culture-free). The administrator's global filter applies to every endpoint. Answers stable codes the portal translates. |
| _(none - origin-relative)_ | `api/CopilotInvestmentSettings` | The investment assumptions: `GET` (Administration) and a same-origin `POST` (`{ expectedVersion, assumptions }`) that answers `versionConflict` when someone else saved first. |
| _(none - origin-relative)_ | `api/UserFilter` | The user filter's picker: which attributes can be filtered on (`/dimensions`) and each one's values, largest first (`/values?dimension=&search=&take=`). For a reader the global filter applies to, both are counted within it. |
| _(none - origin-relative)_ | `api/GlobalFilter` | The administrator's global filter: `GET /effective` (how it applies to the signed-in reader, for the bar on every Insights page); and, for administrators with See PII, `GET` the definition, `POST` a new one (`{ filter, revision }`) and `POST /preview` a draft. The two POSTs are state-changing calls, so they go through `apiFetch` (see below). |
| _(none - origin-relative)_ | `api/TeamsExplorer` | Teams Explorer: source availability, and one endpoint per tab (`/overview`, `/adoption`, `/meetings`, `/collaboration`, `/conversations`, `/people`) plus `/export/{section}` CSVs. For a reader without See PII every section, and the team and channel CSVs, leave out or withhold what fewer than five people are behind (see `TeamsExplorerAPIController`). That reader's `/overview` and `/adoption` count only people with an enabled account - the population the adoption breakdown is made of - and are cached apart from a See PII reader's, so their totals can differ slightly; the tab says so. That reader's ranked lists (teams, channels, sentiment, power users per department) are decided over the whole export-sized list, or every department, before they are cut to `top`, so any `top` leaves out the same rows; `/collaboration`, `/conversations` and `/people` are cached apart from a See PII reader's too. That reader's `/meetings` figures that split the calls (type, out of hours, weekend, size, length, time of day, feedback, failures) are each checked against the people on those calls, counted by two extra queries only that reader's request runs. If those counts fail, the figures are withheld and the tab says so. |
| _(none - origin-relative)_ | `api/WebActivity` | SharePoint web activity: source availability, and one endpoint per tab (`/overview`, `/visits`, `/pages`, `/journeys`, `/geography`, `/search`, `/technology`) plus `/export/{section}` CSVs. For a reader without See PII every tab withholds the search terms and the searches by site, and leaves out every page, path, click, segment, site, place, platform and technology row of fewer than five people (each counted as the distinct people behind the row) with the smallest row shown, so none can be worked out from the totals. Each list is floored over the first `WebActivityQuery.MaximumTop` rows it can hold, fetched with one row more (`WebActivityQuery.ForFloor`) so that a list cut at that cap loses its smallest row shown too, and then cut to `top`, so a shorter answer is always the first rows of a longer one; each `withheld*` count is the whole floored list's, the same whatever `top`, so it never says where a row is left out. Lists that share a figure (the entry, exit and bounce pages; the most viewed, slowest and quiet pages) leave out one combined set of pages, no flow that starts or ends on one is sent, and `/pages` sends no page's unique page views, entries, exits or bounces (`visitFiguresWithheld`), which the Visits and Journeys tabs floor on their own. The technology detail names only the cities Geography shows. Every CSV carries the same rows as the page, and `/export/search-terms` always answers 403 (see `WebActivityAPIController`). The totals, weeks, periods of the day and visit charts are held to the same floor, from people counts queried only for that reader; a tab of one to four people is `withheld` as a whole and its export is refused. |
| _(none - origin-relative)_ | `api/ActivityAnalysis` | Activity analysis: `/availability` (whether the profiling tables exist and hold weeks, the period bounds and the metric catalogue), `/report` (aggregates for a period and the selected `metrics`, open to every reader with small groups folded and 1-4 people suppressed for a reader without See PII; any `userFilter`, `licences` or `ranges` condition - and the `rangeMaxima` bounds, each one person's total - need See PII) and `/people` (a department's people or the top people; See PII only). The metric labels, categories, reasons and error codes are stable keys the portal translates. |
| _(none - origin-relative)_ | `api/UserImportCheckpoint` | User import checkpoint: `GET` its state; `POST /clear` (body `{ "runOnNextCycle": bool }`) deletes it. A state-changing call, so it goes through `apiFetch` (see below). |
| _(none - origin-relative)_ | `api/ConversationContent` | `GET /status` answers only `{ entitled: false }` without Conversation content permission; an entitled reader with a ready database also gets the policy and available raw app-class names in `apps`. A `from`/`to` period adds coverage. `POST /threads` accepts `{ from, to, app?, userPrincipalName?, search?, cursor? }` and returns up to 50 threads, newest matching activity first; a bounded page can be empty with more to read. `POST /thread` accepts `{ conversationId, search?, cursor? }` and returns up to 100 retained messages across apps, oldest first. `POST /read` remains available for flat message pages. No read needs justification or an asserted audit identity, and upgraded procedures write no new access rows; legacy `auditId` is null. Filters travel in POST bodies, and replies are `Cache-Control: no-store`. Stable error codes are translated by the portal. |
| _(none - origin-relative)_ | `api/PortalAccess` | What the signed-in user holds (Administration, See PII, Conversation content), so the SPA leaves out what the server would refuse. Advisory only, and open to every signed-in user. See [Permissions](#permissions). |
| _(none - origin-relative)_ | `api/Health` | Service health, one independently cached endpoint per section: `/summary` (also plain `GET api/Health`), `/data`, `/liveness`, `/exceptions`, `/components` and `/config`. |
| _(none - origin-relative)_ | `api/UpdateCheck` | Whether a newer release than the running build exists, for the Service configuration page. Asked on demand, never polled in the background. |
| _(none - origin-relative)_ | `api/AgentCosts` | Agent costs: `/availability`, `/summary`, `/trend`, `/breakdown`, `/detail`, `/azure` and `/filters` for every reader (Copilot Studio figures held to the privacy floor). |
| _(none - origin-relative)_ | `api/AgentProfile` | One agent's profile, by `agentKey` and `days` (7, 28, 90 or 180; anything else snaps to the nearest): `/summary` and `/costs` for every reader, `/people` See PII only. `/summary` and `/people` answer 404 `agentNotFound` for a key no Copilot interaction has carried. See [Agent profile](#agent-profile). |
| _(none - origin-relative)_ | `api/CopilotSpend` | Copilot spend: `/summary`, `/trend` and `/export/workbook`; `/people` and `/person/{userId}` need See PII. |
| _(none - origin-relative)_ | `api/CopilotCostHealth` | The state of both Copilot cost sources, behind the warnings on the Copilot investment and Copilot spend pages. |
| _(none - origin-relative)_ | `api/LicenceActivity` | Licence activity: `/availability`, `/overview` and `/export`; `/users` needs See PII. For a reader without See PII, `/overview` withholds a licence's activity (`withheld`, with `withheldReason`) when fewer than five people hold it (`fewHolders`), or when, set against "Everyone holding a licence" and the other licences, its figures would give back fewer than five people's activity (`revealsFewPeople`); `/export` says the same. |
| _(none - origin-relative)_ | `api/Dlp` | DLP impact: `/availability`, `/summary` and `/governance`. For a reader without See PII, `/summary` has no top-users table and leaves out every agent, policy and label row of fewer than five people; whenever a table or an agent's policies leave one out, or a table has more rows than it lists, the row of the fewest people still listed goes too, so the totals less the rows listed cannot give a small one back. `withheldRowsByTable` counts the rows each table left out, so a table that lists none says so rather than that there was nothing. The totals, days and Copilot governance figures are withheld when one to four people are behind them. |
| _(none - origin-relative)_ | `api/PromptCategories` | Prompt categories: the configuration (`GET`, a `POST` to save, `POST /reset`), the test-drive (`POST /test`) and the run history (`GET /runs`), all Administration only; and `GET /report`, the category report on the Prompt insights page. |
| _(none - origin-relative)_ | `api/CopilotAdoptionSettings` | Copilot Adoption score settings: `GET`, a `POST` to save and `POST /reset`. |
| _(none - origin-relative)_ | `api/LeadershipCohort` | The leadership group: `GET`, a `PUT` to save and `POST /refresh`, which asks the activity importer to read the group's members. |
| _(none - origin-relative)_ | `api/CopilotAuditBackfill` | Copilot audit backfill: `GET` its status, `POST /start` and `POST /{id}/cancel`. |
| _(none - origin-relative)_ | `api/CopilotCostConnection` | Copilot credit history (preview): `GET` the connection status (with the anti-forgery token the POSTs need) and `GET /collection`; `POST /connect`, `/disconnect`, `/probe` and `/resetProbe`. |
| _(none - origin-relative)_ | `api/UserScope` | User scope: `GET` the resolved scope and `POST /refresh`; `POST /purge`, `GET /purge/{id}` and `POST /purge/{id}/cancel` for the purge. |
| _(none - origin-relative)_ | `api/UserOrg` | User organisations: organisation types (`GET`/`POST /types`, `PUT`/`DELETE /types/{id}`), `GET /attributes` and `POST /test-entra` for an Entra attribute, `POST /preview-csv` and `POST /import-csv` for a CSV, and read-only views of jobs, imports, values and members. |
| _(none - origin-relative)_ | `api/Agent365Catalog` | `GET` the latest completed Agent 365 package-catalogue snapshot. |
| _(none - origin-relative)_ | `api/CallDeadLetters` | The dead-lettered Teams calls card: `GET` the dead-letter count (the Health page's queue-depth read), whether a request can reach the importer (or a stable code saying why not) and the latest request with its result; `POST /requests` (`{ "action": "reprocess" }` or `{ "action": "clear" }`) records a request for the importer, answering `400 unknownAction`, `409 requestPending` while another is waiting or running and not stale, `409` with the unavailability code, or `503 stateStoreUnavailable`. Administration only. |

Every controller in `Web/Controllers` is listed above except the ones the SPA doesn't call:
`HomeController` serves `index.html`; `AccountController` handles sign-in and sign-out and starts
the Teams and Copilot Studio billing consent flows; and the anonymous `CallRecordWebhookController`
(Microsoft Graph call-record notifications) and `ImportConfigController` (the SharePoint tracker's
configuration) serve callers outside the portal. `BaseAPIController` is a base class. Who may call
each action is pinned in `PortalPermissionTests`; see [Permissions](#permissions).

### Calls that change something

The site authenticates with a cookie, and a browser sends that cookie with a request whichever page started it,
so an action that changes state is open to cross-site request forgery unless the server checks where the request
came from. The `Web` project's `SameOriginStateChangeFilter` does that for **every** Web API call whose method is
not `GET`, `HEAD`, `OPTIONS` or `TRACE`. It is registered globally in `WebApiConfig`, so a new action is protected
without anyone remembering to protect it. The request must have `X-Requested-With: XMLHttpRequest` - which
`apiFetch` always sends, an HTML form cannot set, and another origin can only add after a CORS preflight that this
site never grants with credentials - and, when the browser sends `Sec-Fetch-Site`, it must be `same-origin`. A
refused request gets a bare `403` and the action does not run. Call such an action through `apiFetch`, never raw
`fetch`, or it will be refused. `RequireSameOriginXhrAttribute` applies the same test to one action; several still
carry it, which is now redundant but harmless.

Two anonymous endpoints are exempt, with `AllowCrossSiteRequestsAttribute`, because other systems call them from
other origins and they act on no signed-in session: the Graph call-records webhook (`POST api/CallRecordWebhook`)
and the AITracker's `POST api/ImportConfig`. An action that requires sign-in can't be exempted: the filter ignores
the attribute there. `SameOriginStateChangeFilterTests` pins both lists.

These are the state-changing calls the portal makes to its own API, and the checks each one gets:

| Calls | How the server checks the request came from the portal |
| --- | --- |
| `POST api/UserImportCheckpoint/clear`; `POST api/GlobalFilter` and `/preview`; `POST api/CopilotInvestmentSettings`; `POST api/CopilotAdoptionSettings` and `/reset`; `PUT api/LeadershipCohort` and `POST /refresh`; `POST api/PromptCategories`, `/reset` and `/test`; `POST api/CopilotAuditBackfill/start` and `/{id}/cancel`; `POST api/UserScope/refresh`, `/purge` and `/purge/{id}/cancel`; `POST api/UserDataLookup/refresh`; `POST api/AgentCostConnection/begin` and `/disconnect`; `POST api/CallDeadLetters/requests` | `SameOriginStateChangeFilter`, as above (and `RequireSameOriginXhrAttribute` on the action, except `api/CallDeadLetters`, which relies on the filter alone). `/preview` and `/test` change nothing stored, but are guarded the same way. |
| `api/UserOrg`: `POST /types`, `PUT` and `DELETE /types/{id}`, `POST /test-entra`, `POST /preview-csv` and `POST /import-csv` | `SameOriginStateChangeFilter`, then the controller's own `X-Requested-With: XMLHttpRequest` check, which answers `400` with the `notFromPortal` code. |
| `POST api/CopilotCostConnection/connect`, `/disconnect`, `/probe` and `/resetProbe` | `SameOriginStateChangeFilter`; then the `Origin` header must be this site, and the `X-Copilot-Cost-CSRF` header must carry the anti-forgery token from `GET api/CopilotCostConnection`, matched to its `__Host-CopilotCostCsrf` cookie. |
| `PUT api/TeamsAuthAPI` (authorise or de-authorise Teams) | `SameOriginStateChangeFilter`. Before it, this call relied on browsers refusing a cross-site `PUT` without a CORS preflight. |

`POST api/SiteTokenAPI` (mints an access token) and `POST api/TeamsAuthAPI` (reads each Team's authorisation
status) change nothing, despite the verb, and are checked by the filter all the same. The Service configuration
page's validation `POST` to the call-records webhook (with a `validationToken`, which the webhook only echoes) uses
raw `fetch`, which the webhook's exemption allows.

`window.o365AnalyticsBuildLabel` is not an endpoint: it is the running build's label
(`Common.Entities.BuildConstants.BuildLabel`, stamped as `Build <number>` by ci.yml), substituted
into `index.html` by `HomeController.InjectBuildLabel` when it serves the page. The SPA prints it in
the footer of a printed report, which has to exist *before* `window.print()` runs - so it cannot be
fetched; and `api/SystemStatus`, which carries the same label elsewhere, `COUNT(*)`s whole tables
and is far too expensive to call on every page just to name a version.

The footer reads `Microsoft 365 Advanced Analytics (build 1836) · https://github.com/...`, and the
parenthesis is never empty. `npm run dev` serves `index.html` straight from disk, so the placeholder
survives; the SPA reads that, and `DEV_BUILD`, as an unstamped build and prints
`(development build)`. It prints neither a fake version nor - as it once did - nothing at all, which
made a report run off a developer's machine indistinguishable on paper from one off a release.

### Conversation search coverage across pages

The first thread-list page checks capture gaps for the selected period. Continuation pages still
check the current access, capture policy, retention and any person's read record. They don't
recount gaps; they report partial coverage rather than certifying an unchecked period as covered.
The portal keeps the first page's known gaps visible and notes that a fresh search is needed to
check for new ones. The dated status and flat message endpoints continue to check gaps.

### Recover a user-scope purge blocked by an orphaned coverage fence

A restart normally hands off a usage-report coverage fence to a later run of the **same** purge.
If the durable job history cannot identify the owner of an old active fence, the portal refuses to
replace it. Waiting does not make an unproven fence safe to remove.

1. Plan a maintenance window. Stop and drain **all** portal instances and Microsoft 365 activity
   importers or slots that share this SQL database and coverage ledger. Confirm no purge still holds
   the SQL application lock `AnalyticsInsights.UserScopePurge`. Do not proceed if an old host can
   still run a purge, import, or publish reports.
2. Upgrade the stopped hosts to a build that supports `UsageReportCoverageGeneration`. Set that
   App Setting to the **same fresh nonzero GUID in N format** (32 hexadecimal digits, no hyphens) on
   every portal and Office 365 activity importer using the ledger. Leave the existing Storage
   connection, purge jobs and old ledger rows intact.
3. Restart only after the settings match. The portal can retry or honour the existing job's stop
   request. It uses the new coverage namespace without touching the unproven fence. Unseen dates
   in the new namespace are unverified, even if SQL still has rows for them. Fresh, settled,
   whole-tenant imports can rebuild coverage only for dates the source can still provide.

Keep this setting across future restarts and deployments. Do not remove it, reuse an older
generation, or run a build that ignores it against the same database: its coverage cannot reflect
deletions made under a different generation. This recovery does not grant new purge consent.
If SQL did not acknowledge a usage-table commit, the affected table shows **At least** the
acknowledged count, not a claim that no other rows were removed.

## Printing

Every page prints without the app shell. The report keeps the whole sheet, each numbered section of
a report starts a new page, and a footer naming the product, build and repository repeats at the
foot of every page.

This is a contract between components and the `@media print` block in `src/index.css`, expressed as
`data-print` attributes (class names are Griffel-generated and cannot be targeted from a
stylesheet):

| Attribute | Meaning |
| --- | --- |
| `data-print="hide"` | Chrome the reader cannot use on paper - nav, tabs, filter controls, buttons. |
| `data-print="content"` | A layout wrapper, flattened so it imposes no width limit, gutter or viewport-height floor. |
| `data-print="flow"` | A flex/grid stack of sections, returned to block flow so page breaks take effect. |
| `data-print="page-break"` | Starts a new sheet, and keeps its own content with it. |
| `data-print="keep-with-next"` | Never left stranded at the foot of a page with its content overleaf. |
| `data-print="only"` | Rendered on paper only - standing in for a control that is not: the line stating a list's filters, the figure typed into an assumption box. |
| `data-print="shell"` | The layout table that carries the running footer. Block flow on screen. |
| `data-print="footer"` | The `<tfoot>` repeated at the foot of every printed page. |

Nothing that can only be clicked is printed. A filter bar is hidden and replaced by a line naming what
each drop-down is set to, plus any ticked box and applied search; row expanders, sort arrows other
than the active one, info buttons and SQL buttons are hidden; and an accordion section prints only if
it is open (a closed one is left out altogether, since Fluent does not render its panel).

### Paged lists print in full

A stylesheet cannot print rows that are not on the page, so the server-paged lists (licensed users,
licence candidates, Cowork people) register with `src/components/shared/printPreparation.ts` while
they are showing. The **Print** button - and Ctrl+P/Cmd+P while that button is on the page - goes
through `requestPrint`, which loads every row of each such list in pages of 500 (the API's `MaxTake`),
commits them with `flushSync`, calls `window.print()`, and then puts each list back to its page.

- **Lists longer than `PRINT_ROW_LIMIT` (1,000 rows) print their first 1,000 rows, and say so.** Only
  that many are ever loaded - in the list's own sort order, so the people the sort puts first - and the
  printout opens the list with a warning naming how many of how many rows it holds and how to get the
  rest (narrow the filters, or use the list's CSV export for every row); the Print button also raises
  an on-screen warning toast. These lists grow with the tenant, and laying out tens of thousands of rows
  to print would stall the tab, but refusing outright left nothing to print at all.
- **"Expand all" is a mode, not a list of ids**, so it also opens the rows only the printout loads.
- **A list in a hidden section or tab does not take part**: it is not on the printout, so it must not
  hold the print up loading rows nobody will see.
- **The browser's own File > Print cannot be delayed** (`beforeprint` is synchronous), so it prints the
  page on screen, and each list says on paper that it holds only the rows that were on screen.

Wide lists are still clipped at the right-hand edge of the sheet: the Cowork people table lays out
at about 1,190px against roughly 700px of printable A4 width, and landscape does not recover it. On
the lists with expandable rows, **Expand all** also prints each clipped column's figure in that row's
detail. The licensed-user table is the exception: it is sized to fit the page, with the signal, apps,
Cowork use and reclaim detail in each row's expander, and its interactions and last-used columns step
aside on a narrow page (a container query on the table's wrapper) rather than scroll.

The footer is a real `<tfoot>` inside a layout `<table>` wrapping the report, and that is load-bearing.
A running footer must repeat on every page *and* have room reserved for it; `position: fixed` gives
only the first, so it overprints the last line of a full page, and Chromium mis-resolves the negative
`bottom` meant to lift it into the page margin - it lands the footer across the *top* of each sheet.
A table section is the only construct that does both, the same mechanism that repeats a long report
table's header row. On screen `src/index.css` flattens the table back to block flow and hides the
footer, so it costs nothing there.

`src/printStyles.test.ts` asserts the stylesheet half - Vitest runs with `css: false`, so a
component test can prove an attribute is present but never that it does anything. It also fails on
any `data-print` value the stylesheet has never heard of.

## The user filter

One filter control narrows a whole report to the people it matches: their standard **Entra ID
attributes** (user name, email domain, department, job title, company, office location, country or
region, state or province, postal code, usage location, user type, account status, manager, management chain) and
every enabled **custom organisation type** an administrator has defined on the *User organisations*
page. It is shown as pills, the way Azure Monitor shows metric filters: `Department = Sales, Marketing`,
`Cost centre ≠ CC-100`, `User name contains “smith”`.

- **Operators:** *is* (=), *is not* (≠), and - on text attributes - *contains* / *does not contain*.
  Every attribute except the user name and the management chain also offers **(not set)**. *Is not*
  includes people with no value, so *is* and *is not* always divide the directory between them.
- **User name** is the free-text search: it opens on *contains*, a term typed and never added with
  Enter still counts when Apply is pressed, and Enter on an empty box applies - so a name search is
  "smith", Enter, Enter. *Does not contain* leaves accounts out by pattern (`svc-`, `#EXT#`), and *is*
  picks named people from a searchable list.
- **Email domain** is the page's domain filter: the domain breakdown's **Filter** buttons add or
  replace an email-domain condition, so it combines with everything else by AND / OR like any other.
  The lists on the tabs have no department or domain drop-downs of their own - two department filters
  combining by AND could contradict each other and leave an empty list nobody can explain.
- **AND / OR:** the first condition needs neither; from the second on, a connector sits between the
  pills. AND binds tighter than OR, exactly as in SQL, and the bar draws each OR-group in its own box
  and reads the whole filter back in words, so nobody has to know the rule to read it. An existing
  condition is edited under the pills, with its pill highlighted, so switching a connector while it is
  open keeps the draft.
- **Management chain** matches everyone who reports to a manager at any level (the manager
  excluded). Custom organisations carry the organisation icon of the *User organisations* page;
  Entra attributes carry a person icon.
- **Where it lives:** `src/components/userFilter` - `UserFilterBar` (the pills),
  `UserFilterClauseEditor` (property / operator / values), `UserFilterPrintSummary` (the paper
  version), `describeUserFilter` (the words) and `userFilterModel` (the rules and the wire format).
  None of it knows which report it narrows.
- **Wire format:** `serializeUserFilter` produces the compact JSON `Common.Entities.UserFilters.UserFilterCodec`
  reads - `[{"d":"department","v":["Sales"]},{"j":"or","d":"org:12","op":"isNot","v":["CC-1"],"n":true}]`
  - passed as the `userFilter` query parameter. GET, because a report's CSV and Excel exports are
  plain links. The portal refuses a filter over 6,000 encoded characters; `Web.Template.config` lifts
  the host's 2,048-character query-string default for `api/CopilotAdoption`, `api/CopilotInvestment`,
  `api/CopilotSpend` and `api/ActivityAnalysis` (a test fails if another API that takes a `userFilter`
  is added without its own block).
- **On the server** the filter is evaluated in memory against a shared directory snapshot
  (`IUserDirectorySource`, refreshed every few minutes and invalidated when an organisation type
  changes), so changing a filter never re-runs a report's SQL. The response echoes the filter it
  applied (`userFilter` on the adoption summary) and the page describes *that*, not what it asked for.
- **On paper** the bar is hidden like every other control, and a **Who this report covers** block
  states the filter in plain English - one sentence for one condition, a list for several, numbered
  groups for OR - with how many people in the directory match.
- **In the address:** the Copilot Adoption page keeps its filter in `?filter=`, so a filtered view is
  a link that can be bookmarked or sent to a colleague.

To adopt it in another report: render `UserFilterBar`, send `serializeUserFilter(filter)` with every
request and export, and on the server parse it with `UserFilterCodec.Parse`, compile it with
`UserFilterCompiler.Compile(expression, await directory.GetAsync())`, and keep the rows whose user id
`Matches`.

## The administrator's global filter

A portal administrator can set conditions that **every report in Insights** applies for everyone who
opens it, on top of any filter the reader adds - on the **Report filter** page
(`#/admin/global-filter`). The one exception is the **Copilot conversations** page: its read uses only
the date range, optional person, app and keyword, and the page says so. Readers see the conditions as locked pills above their own filter, on every
Insights page, and cannot change or remove them. Editing the filter needs **See PII** as well as
Administration, as the reader's own filter does: its value picker lists people, and a filter that
selects one person turns every report into that person's record (#680). It applies to every reader,
with or without See PII.

- **Same conditions as the user filter**, with one more kind of value: **the viewer's own**. A
  condition can compare an attribute with the value the person viewing holds - "Department is the
  viewer's own value" shows each manager their own department, with one filter for everyone. The
  comparisons offered are deliberately few (`GlobalFilterViewerAttributes.AllowedFor`, mirrored by
  `viewerAttributesFor`): most attributes compare with the viewer's value of the same attribute; the
  user name with the viewer ("only my own figures"); the manager and management chain with the viewer
  ("my team", "my organisation") or the viewer's manager ("my peers"). Text searches cannot use it.
- **Enforced by the server, never by the page.** `ReportScopeResolver` resolves the filter for the
  signed-in person (found by Entra object id, then sign-in name) on every report request, whatever the
  page sends. In-memory reports (Copilot Adoption, Licence activity, the DLP and agent-cost people lists)
  keep only rows whose user it `Includes`. SQL reports carry a comment marker on each statement -
  `/*scope: AND x.user_id IN {scopeUsers}*/` - which `ReportScopeSql.Apply` removes when nothing is
  filtered (the statement is byte for byte what it was) and uncomments when something is, against a
  temporary table filled from one JSON parameter. Filling it uses `OPENJSON`, so it needs database
  compatibility level 130 or later - which the Copilot and Power Platform imports already require
  (`OPENJSON`, `STRING_SPLIT`). A statement that is tenant-wide by design says so
  with `/*scope:none*/`; a statement with no marker is **refused** under a filter rather than run
  unfiltered.
- **Fails closed.** A filter that cannot be read, cannot be parsed, or cannot be evaluated because the
  directory is unavailable refuses the report with a `503` and a code (`globalFilterUnavailable`,
  `globalFilterInvalid`, `filterDirectoryUnavailable`), which `apiFetch` turns into a translated
  `ReportScopeError`. A condition needing a value the viewer does not have - or a viewer the directory
  does not hold - matches **nobody**, whatever its operator, and the bar says why. Activity that cannot
  be linked to a person in the directory is not counted while a filter applies.
- **Readers without See PII** are never shown who a condition names. In the echo (`api/GlobalFilter/effective`
  and every report's) and in the Excel descriptions, the sign-in names on a user name, manager or
  management chain condition become a count (`hiddenValues`), and a viewer value that is a sign-in name -
  their own, their manager's - is withheld (`viewerValueHidden`) and read as "you" / "your manager". A
  filter that leaves such a reader **1 to 4 people** (`ReportScopeResolver.MinimumPeopleWithoutSeePii`,
  the same floor as `CopilotAdoptionOptions.MinSeatsPerSegment`) turns every figure into a few
  individuals' records, so their reports are refused with the portal's own See PII `403`, and the bar
  says why (`tooFewPeople`). None at all is not refused: an empty report shows nobody's activity. The
  reader alone - "only my own figures" - is refused too: the user import moves a directory row to
  whoever holds its sign-in name now, so a reused address carries its former holder's activity with
  it. The floor bounds **the people the filter admits from the directory**, not the
  people a given report has rows for nor the groups a report breaks them into: a department, country or
  adoption breakdown can still show a group smaller than five, exactly as it can with no filter.
- **What stays tenant-wide**, and says so beside the figures: the Overview page's data counts, Teams
  team-level figures (collaboration and conversations), and agent and Azure cost figures. The Copilot
  Adoption sections it marks as tenant-wide under a reader's own filter (use by app, resource types, the
  weekly trend, the agent inventory, purchased seats, the Copilot Studio capacity snapshot and Microsoft's
  report figures) are instead left out under this filter and listed in the summary's `withheldSections`,
  together with the tenant's seat count; the page says they are not shown rather than showing them empty.
  The Copilot conversations page doesn't apply the filter at all: its read uses its own date range,
  optional person, app and keyword.
- **Administrators** see the filter applied too, so they see what everyone sees. Only those with **both
  Administration and See PII** can switch it off for their own view from the bar, which sets the session
  cookie `GlobalFilterBypass=1`; the server requires both permissions, and exports follow it because it
  is a cookie. `GlobalFilterProvider` remounts the Insights pages (`viewKey`) whenever the switch or the
  filter changes, so no figures from before the change sit under a bar describing after it. The cookie is
  the browser's, not the tab's, so a tab coming back into view reads the filter again when the cookie no
  longer agrees with what it last read - switched off or on in another tab. The browser clears a stored
  bypass only after a fresh server answer says the reader cannot bypass, including after a sign-in or
  permission change: an older tab's cached denial must not undo an authorized sign-in's explicit switch.
  A failed read leaves the shared cookie alone without granting a cached-denied reader bypass;
  a manually set or stale cookie never bypasses the server's permission checks.
- **Not a security boundary without roles.** With `EnforcePortalRoles=false` everyone who can sign in is
  granted every permission and can switch the filter off; the editor warns about this.
- **Where it is kept:** one row in `dbo.portal_global_filters` (migration
  `202610011330001_PortalGlobalFilter`, with its manual upgrade script). Each web process caches it for
  a minute, and a save is refused (`409`) if someone else saved since the editor opened it. Every save
  is recorded in Application Insights as a `GlobalFilterChanged` event with who made it.
- **Where it lives:** `src/components/globalFilter` - `GlobalFilterBar` (the locked pills),
  `GlobalFilterEditor` (the editor, reusing `UserFilterClauseEditor` with its `viewer` options),
  `GlobalFilterProvider` (the reader's view of it), `describeGlobalFilter` and `globalFilterModel` (the
  `vu` wire format of `GlobalFilterCodec`); `src/pages/GlobalFilterPage.tsx`.

A new Insights page must render `<GlobalFilterBar />` - `insightsCoverage.test.ts` fails otherwise - and
its endpoints must resolve the scope with `ReportScopeResolver.ResolveAsync` and narrow every statement:
a marker on each SQL statement, or `scope.Includes(userId)` on rows held in memory.

## Languages

The portal ships in **English (en-GB)** and **Spanish (es-ES)**.

It opens in the visitor's own language with nothing to configure: an earlier explicit choice wins,
then the browser's `navigator.languages`, then English. Matching is on the primary subtag, so
`es-MX` and `es-419` get Spanish rather than falling back to English because the region is not
Spain. The picker is a globe in the brand bar — in the header rather than on a settings page,
because somebody who has landed on a portal in a language they cannot read also cannot navigate to
a settings page to fix it. The choice is kept in `localStorage`, and a browser with site data
blocked degrades to detection instead of throwing.

### Report CSVs in Excel

In Teams Explorer, Web activity, Copilot Adoption's people lists, the Agent Costs ledger, and
the User organisations import change log, the main export button still downloads the standard
comma-delimited CSV. Use the arrow next to it and choose **CSV for Excel** to use the portal's
regional format: commas and decimal points in English (en-GB), or semicolons and decimal commas
in Spanish (es-ES). Both formats preserve Unicode, headings and data scope. The change log keeps
its localised headings and does not reformat before/after values that look like numbers.
Match the portal language to Excel's regional settings for direct opening; otherwise,
use Excel's **From Text/CSV** import and choose the matching delimiter and locale.

The existing Teams Explorer, Web activity and Copilot Adoption CSV URLs still return the original
bytes by default, regardless of the request language. Only an explicit `excelLocale=en-GB` or
`excelLocale=es-ES` selects the Excel variant. Other values leave the standard CSV unchanged.
Agent Costs and the change log still build the file in the browser from the existing JSON routes.
The Copilot Adoption `.xlsx` workbook and CSV repair re-uploads are unchanged.

### How it works

| File | Role |
| --- | --- |
| `src/i18n/index.ts` | The public API. Import from here, not from the files behind it. |
| `src/i18n/catalog/en/<area>.ts` | English text for one area, as a flat `as const` object of dotted keys. |
| `src/i18n/catalog/es/<area>.ts` | The Spanish counterpart, typed `Record<keyof typeof en, string>`. |
| `src/i18n/catalog/index.ts` | Merges the modules, derives `TranslationKey`, and fetches non-English catalogs. |
| `src/i18n/I18nProvider.tsx` | Context, `useT()`/`useTNode()`, and `<html lang>`. |
| `src/i18n/locale.ts` | Locale-aware `formatNumber` / `formatDateParts` / `compareStrings`. |
| `src/i18n/lint/` | The untranslated-text check and its allow-list. |

```tsx
import { useT } from '../../i18n';

export default function Panel() {
  const t = useT();
  return <Text>{t('health.title')}</Text>;
}
```

`t()` takes a `TranslationKey`, so a typo or a renamed key is a build error rather than a key name
appearing on screen. `{placeholder}` markers are substituted from the second argument; `useTNode()`
does the same but accepts elements, so a sentence containing a link stays one translatable
sentence. `plural(count, oneKey, otherKey)` picks between two real keys — English and Spanish share
the same one/other split, so a runtime plural engine would buy nothing and would hide both forms
from the compiler.

Outside a component — in a thrown error, a chart callback, an exporter — use `translateActive()`
from `src/i18n/runtime`, which resolves in whatever language is currently in force. That is how the
API layer's error messages are translated: `src/api/*.ts` throws `Error`s whose `message` the pages
render directly, and an English failure message on a Spanish page is what a reader sees at the
moment something has already gone wrong. Import it from `../i18n/runtime`, not from `../i18n` —
the package index re-exports `LanguageSwitcher`, which would pull Fluent UI into the API chunk.

Switching language re-renders the page; it must not reload it. Keep keys and codes in state and word
them when rendering, never translated text: an effect that lists `t` in its dependencies, so that it can
word a failure, runs again — and asks the server again — every time the reader picks a language. A
message that stays on screen, such as a failed request, is kept as its catalog key: Copilot Adoption
keeps request failures as an `AdoptionFailure` (`adoptionFailure()` and `adoptionFailureText()` in
`src/api/copilotAdoptionApi.ts`).

Text that came out of the customer's tenant — user and display names, departments, site and team
names, file names, URLs, agent and SKU names — is **never** translated. Only the product's own
wording is.

Numbers and dates must go through `formatNumber` / `formatDateParts` rather than a bare
`toLocaleString()`. This is correctness, not polish: `1,234` is one thousand two hundred and
thirty-four in English and **one point two three four** in Spanish.

### Only the language you read is downloaded

English is bundled — it is the source language and the runtime fallback. Every other language is a
separate chunk (one per language, not one per module: `Promise.all` over many chunks rejects if any
single request fails, which would drop a whole language over one proxy hiccup) that `main.tsx`
fetches for the language it detects, before the first render, so a Spanish reader never sees an
English flash and an English reader never downloads Spanish. A fetch that does fail falls the
*whole* language back to English — text, locale and `<html lang>` together — and picking the
language again retries it.

Measured on the production build (gzipped, eagerly-loaded chunks):

| | eager |
| --- | --- |
| before this feature | 178 kB |
| English reader | 275 kB |
| Spanish reader | 275 kB + 86 kB in one chunk |

**The point of the split is the third language, not the second.** Bundling every language would
make each new one a permanent download for every user, which turns "should we support Norwegian?"
into a question about page weight. This way it costs existing readers nothing.

The English catalog is the +94 kB: text that used to live inside each page's lazily-loaded chunk
now sits in the eager bundle. Moving it back — one catalog module per route, loaded with the page —
is possible but would mean each page registering its own catalog at runtime, and a page that forgot
would render raw keys. That trade (a guaranteed-correct 94 kB against a silently-breakable saving)
was not worth taking on an authenticated internal admin portal whose assets are content-hashed and
cached.

### Two checks stop a half-translated portal shipping

1. **`npm run lint` (`tsc --noEmit`)** — each Spanish module is typed against its English
   counterpart, so an English key with no Spanish translation is a *compile error*:
   `Property '"health.title"' is missing in type ... src/i18n/catalog/es/health.ts`.
   The production build runs the same type-check, so an untranslated string cannot be built.

2. **`npx vitest run src/i18n`** — catches what the type system cannot see:
   - `hardcodedStrings.test.ts` parses every page and component with the TypeScript AST and fails
     on any string a user could read that is not a catalog key, listing file, line and text. It
     covers JSX text, user-facing props (`label`, `title`, `aria-label`, `content`, `blurb`,
     `sublabel`, …), rendered expressions, the `label`/`title`/`what`/`how` properties of the
     constant tables this portal keeps most of its text in, toasts, **English passed as a *value*
     to `t()`** (which would land inside a translated sentence), and — as a catch-all — **any
     phrase of three words or more wherever it is written**, which is what catches a sentence
     assembled inside a helper and returned as a string.
   - `catalog.test.ts` runs against **every language in `LANGUAGES`**, and fails on a key claimed
     by two modules, a key not namespaced to its module, a language whose modules do not line up
     with English module-for-module, a `{placeholder}` present in one language and not the other,
     an empty translation, a sentence chopped into fragments that no translator can reassemble, an
     HTML entity that would be shown to the reader verbatim, and English pasted into a translated
     catalog to satisfy the compiler — which is the realistic way a half-translated page ships
     while every other check is green.
   - `placeholders.test.ts` fails when a call site does not supply a `{placeholder}` the string
     needs (it would render as literal `{count}`) or supplies one the string does not have (it is
     silently dropped, so a figure vanishes from the sentence). It resolves `t(plural(…))` to both
     of its keys, because that is the shape most likely to carry a placeholder.
   - `localeFormatting.test.ts` fails on any `toLocaleString()` / `toLocaleDateString(undefined, …)`
     / `new Intl.*(undefined, …)` outside `locale.ts`. That class is invisible to every other
     check, because such a call contains no string at all — and three of them survived the initial
     conversion in a module twelve components import from.

`src/i18n/lint/allowList.ts` is the only escape hatch, and is for text that reads *identically* in
both languages: Microsoft product names Microsoft itself does not translate (Copilot, Teams,
SharePoint, Power BI…), technical identifiers (SQL, CSV, GUID, UPN, DLP), units and symbols. An
ordinary English word added there defeats the whole mechanism, so additions are expected to be
challenged in review — and the `release-manager` agent reads every change to it in a release diff.

Run both checks, `npm run typecheck:tests` and the relevant component tests **locally before
merging every portal PR**, recording the tested commit and exact commands/results in the PR.
An untranslated string must block the merge. Hosted PR checks are lightweight only: a green
legacy `test_dotnet (Release)` status does not mean portal or .NET workload tests ran.
`tests.yml` repeats the complete portal suite only in the stable-release pipeline on `main`,
before a release can be created or published.
`typecheck:tests` uses `tsconfig.tests.json` to check test fixtures and helpers too; the production
config excludes those files, and Vitest transpiles them without checking their types.

### Adding a language

1. Add it to `LANGUAGES` in `src/i18n/languages.ts` with a region-qualified locale and its name in
   its own language, and extend the `Language` union.
2. Copy `src/i18n/catalog/es/` to `src/i18n/catalog/<id>/`, including its `index.ts`, and translate.
3. Add one line to `LOADERS` in `src/i18n/catalog/index.ts`: `import('./<id>')`. Write the path
   literally — Vite has to see it to split the chunk.
4. Register it in `MODULES` in `src/test/catalogModules.ts`, so the per-module checks cover it.
   `catalog.test.ts` runs its whole suite against every language in `LANGUAGES` and fails if one is
   missing from that list, so this cannot be forgotten silently.

`npm run lint` then lists every key still missing, and will not go green until the new language is
complete. A language with more than two plural categories (Polish, Arabic, Russian) needs a real
plural selector in `plural.ts` first — that is a deliberate deferral, not an oversight.

### Adding a string

Put it in the catalog module for its area, translate it in every language, and render it with
`t()`. Existing component tests assert **English** wording and `renderWithProvider` pins the
language to English, so a test failing after a translation change means the English text changed —
restore the English rather than editing the test.

### Text the server writes from the catalog

The Copilot investment workbook is written on the server, in the reader's language, from this
catalog rather than from C# strings. `Common.Entities` embeds the `copilotInvestment`,
`userFilter`, `globalFilter` and `common` modules in both languages, and
`Localisation/PortalCatalog.cs` reads them with a strict parser that throws on anything but
`'key': 'value'` entries. Workbook wording is therefore translated, placeholder-checked and
English-in-Spanish-checked like page text, and `serverAuthoredText.test.ts` fails when the C# reads
a key the catalog lacks, or the catalog keeps a `copilotInvestment.workbook.*` key nothing reads.
Adding a language also means adding it to `PortalLanguage` and embedding its modules in
`Entities.csproj`; until then its readers get the English workbook.

## Local development

```bash
npm ci           # the locked dependencies, as the build and CI install them
npm run dev      # Vite dev server (http://localhost:5173)
```

When running the Vite dev server in isolation the backend APIs are not available, so the
Overview and User data lookup pages will report an API error and the Teams page reports that no
Graph token could be obtained - that is expected outside the ASP.NET host.

## Tests and checks

The `test_portal` job in `.github/workflows/tests.yml` runs these, and `test_dotnet (Release)`, the
required check, waits for it:

```bash
npm run lint              # tsc over the app; fails on a missing Spanish key
npm run typecheck:tests   # tsc over the tests
npm test                  # every vitest test, including the translation checks
npx vitest run src/i18n   # just the translation checks
```

Vitest and the production build share the same locked Vite version. The test workers are forked
with Node's Web Storage disabled so jsdom supplies the browser storage APIs.

**A test that renders in Spanish must let the Spanish catalog arrive first.** `I18nProvider` shows
English until the catalog's dynamic import resolves, and Vitest loads modules afresh for each test
file, so a file's first Spanish render waits for that import. On a busy machine it can take longer
than the one second `findBy*` and `waitFor` wait by default, and the test then fails on English
text. Load the catalog before rendering, with `await loadCatalog('es')` in the test or in a
`beforeAll`. A test about the catalog arriving after the first render keeps that path and waits
longer instead, with `{ timeout: 5000 }`. It also allows itself ten seconds, with
`it(name, { timeout: 10000 }, fn)`, because Vitest stops a test after five: a wait that runs out
then fails with its own message, naming what it looked for, rather than the test's time-out.

## Production build

```bash
npm run build    # type-checks then emits ./build (served by the ASP.NET site)
```

The Vite config sets `base = /Scripts/portal/build/` and `build.outDir = build`. The
ASP.NET `Web.csproj` runs `npm ci` + `npm run build` automatically (and fails first if the Node.js
on `PATH` isn't the major in the repository's `.nvmrc`), and the
`HomeController.Index` action serves the generated `build/index.html` at the site root.
