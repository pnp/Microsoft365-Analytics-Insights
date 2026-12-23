---
name: importer-log-triage
description: Triage a log export (Application Insights traces, exceptions and customEvents, or Kudu/App Service log text) from the Microsoft 365 Analytics Insights importers and web portal. Use when the user hands over logs, a KQL export or "the importer is slow / stuck / failing" and wants to know what is failing or running slowly, per area (user import, Teams, sent email, usage reports, audit and Copilot enrichment, calls, App Insights importer, agent costs, migrations, portal errors, Copilot interaction history and its Azure AI Language cost, Copilot conversation content).
---

# Importer log triage

Goal: from a log export of **any** environment, say what is failing, what is slow and what is merely quiet, with the line that proves it.

This contract was read from the code after the S1-S10 logging fixes. If a line you expect is missing, check the build label first: the build may predate it. Grep the repository for the quoted prefix before concluding a line "should" exist. The prefix is the contract; wording after it can drift.

## Privacy

- An export contains personal data (UPNs, display names, Team and site names, user ids). **Treat it as private**: keep it out of the repository, PRs, issues, wiki pages and commit messages.
- In anything public, use synthetic values (`Contoso`, zeroed GUIDs, rounded counts). Quote the *shape* of a line, not the tenant's values.
- Never ask for secrets. The importers do not log tokens, `clientState` or skip tokens; if one appears in an export, say so and treat it as a defect.
- A value SQL Server quotes in an error (a duplicate key, a truncated or unconvertible value) is logged as `<redacted>`, in every trace and exception the importers and the web app send (#853): `The duplicate key value is (<redacted>)`, `Truncated value: <redacted>.`. The error number (`SqlErrorNumber`), the table and the column are kept. Pages are reported by URL id, never by address; look the id up in `dbo.urls`.

## 1. Where logs live

| Source | What it holds | Use it for |
|---|---|---|
| **Application Insights** `traces`, `exceptions`, `customEvents` | Everything, every host, every build. | The only complete source. Always ask for this. |
| Kudu `data/jobs/continuous/<job>/job_log.txt` | Console output; **keeps only the first ~100 lines of each process start**. | Startup crashes that never reached App Insights (SQL login failure, missing settings). Useless after startup. |
| App Service application logs (if enabled) | Console output. stdout lines are INFO, stderr lines are ERR. | Fallback when App Insights is not configured. |

Console lines look like `2026-01-02T03:04:05.678Z [WRN] [op 1a2b3c4d] message`. Level tokens: `DBG INF WRN ERR CRT`, and `EVT` for custom events. Error and Critical go to stderr.

### What to ask the user for

One KQL export for a stated UTC window (the failure plus about an hour before it), from **all three tables**:

```kusto
let startUtc = datetime(2000-01-01T00:00:00Z); // replace
let endUtc   = datetime(2000-01-01T06:00:00Z); // replace
union
  (traces       | extend kind = "trace"),
  (exceptions   | extend kind = "exception"),
  (customEvents | extend kind = "event")
| where timestamp between (startUtc .. endUtc)
| project timestamp, kind, severityLevel, name, message, type, operation_Id, operation_Name,
          cloud_RoleInstance, customDimensions, customMeasurements
| order by timestamp asc
```

`name` exists only on events, `message` on traces and exceptions; the union leaves the other blank. Also ask: which environment and build, whether the nightly Always-On policy applies, and for a portal error the `errorId` the admin saw.

### Severity (`severityLevel`)

0 Verbose, 1 Information, 2 Warning, 3 Error, 4 Critical. Contract: Warning = degraded but continuing; Error = a unit of work failed; Critical = a feature is down; Information is never a failure.

## 2. Orient first

Every telemetry item carries `customDimensions`: **`RunId`** (new per process start), **`ProcessStartedUtc`**, **`JobName`** (`Office365ActivityImporter` or `AppInsightsImporter`) and **`BuildLabel`**. Items sent before configuration was read carry only `RunId`.

1. **Builds and restarts.** Group by `JobName, BuildLabel, RunId`. Many short runs = crash loop; a gap between runs = host stopped.
2. **Startup.** Both importers check SQL with a read-only, 30-second probe (`hits` for web traffic, `audit_events` for activity). `SQL startup probe failed: table=..; ...` reports an outage. Continuous jobs then log `STARTUP-SQL-CHECK Failed: job=..; attempt=..` (Critical) and back off until `Recovered` or `Abandoned`; an explicit App Insights one-shot instead exits nonzero after its first failure. A Kudu stop interrupts an active probe or retry wait and is not a SQL outage. `FATAL <job>: unhandled exception in <source>; the process is stopping.` is Critical, with the exception chain; `Shutdown requested by host ...` indicates a graceful stop (Kudu stop, restart or deploy); `Unobserved task exception in <job>` identifies an unobserved background failure.
3. **Heartbeat.** Event `ImporterHeartbeat` about every minute with `JobName, LastCycleUtc, LastCycleDurationSeconds, ProcessStartedUtc, BuildLabel, CurrentStage, StageStartedUtc, BackgroundStage, BackgroundStageStartedUtc`. It proves the process is alive, **not** that it made progress: no `LastCycleUtc` means no cycle has finished in this process yet.
   - A heartbeat gap means the process was not running or telemetry did not flush.
   - **Dev environments often have Always On disabled nightly by policy**, so an overnight gap there is expected. Ask before reporting it.
4. **Where it hung.** The last heartbeat's `CurrentStage` + `StageStartedUtc` is what the process was doing; compare to the last timestamp in the export. `BackgroundStage` is the usage-report import running off the main loop.
5. **Stage outcomes.** Trace `ImportStage start: Stage=<s>; Slot=<Cycle|Background>.`, then event `ImportStage` with dimensions `Stage, Slot, Outcome (Succeeded|Skipped|Failed), Reason, ExceptionType, SqlErrorNumber, HttpStatus` and measurement `DurationMs`. A failed stage also writes Error `ImportStage finish: Stage=<s>; Outcome=Failed; DurationMs=<n>; ...; Reason=<r>.` A `start` with no matching event = still running, or the process died inside it. Stage names include `CallQueueWebhook`, `GraphMainPass`, `GraphDeferredPass`, `ActivityImport`, `RepairDenormalisedCopilotColumns`, `RepairSplitCopilotAgents`, `AgentCosts`, `CopilotCosts`, `LeadershipCohort`, `ConcealedIdentityCleanup`, `Stats`, `AppInsightsImport`, plus the Graph section names.
   - `Outcome=Skipped`, `Reason=HostShutdown` during a user SKU read or `AppInsightsImport` means the host interrupted the cycle. Expect no finished-cycle event; it is not a Graph or App Insights outage. A checkpoint already committed stays committed (see §3.7).
6. **Cycle durations.** Event `FinishedSectionImport` (dimension `OperationName`, measurement `ElapsedSeconds`) and trace `<OperationName>: N hours, N mins, and N seconds.`; heartbeat `LastCycleDurationSeconds`.
7. **Exceptions** carry `ExceptionType`, `RootExceptionType`, `SqlErrorNumber`, `HttpStatus` in `customDimensions`. An exception object is sent once; the outcome trace holds the context.

### Ready-to-run: orientation

```kusto
// Runs, builds and how long each lived
union traces, customEvents, exceptions
| where timestamp between (startUtc .. endUtc)
| extend Job=tostring(customDimensions.JobName), Build=tostring(customDimensions.BuildLabel), Run=tostring(customDimensions.RunId)
| summarize firstSeen=min(timestamp), lastSeen=max(timestamp), items=count(), errors=countif(severityLevel >= 3) by Job, Build, Run
| order by firstSeen asc
```

```kusto
// Heartbeat gaps over 5 minutes
customEvents
| where timestamp between (startUtc .. endUtc) and name == "ImporterHeartbeat"
| extend Job=tostring(customDimensions.JobName)
| order by Job asc, timestamp asc
| extend prevTs=prev(timestamp), prevJob=prev(Job)
| where Job == prevJob and timestamp - prevTs > 5m
| project Job, gapStart=prevTs, gapEnd=timestamp, gap=timestamp - prevTs
```

```kusto
// What each run was doing at its last heartbeat
customEvents
| where timestamp between (startUtc .. endUtc) and name == "ImporterHeartbeat"
| extend Job=tostring(customDimensions.JobName), Run=tostring(customDimensions.RunId),
         Stage=tostring(customDimensions.CurrentStage), StageSince=todatetime(customDimensions.StageStartedUtc),
         Background=tostring(customDimensions.BackgroundStage), LastCycle=todatetime(customDimensions.LastCycleUtc)
| summarize arg_max(timestamp, Stage, StageSince, Background, LastCycle) by Job, Run
| extend stageAge=timestamp - StageSince
| order by timestamp desc
```

```kusto
// Stage outcomes and durations
customEvents
| where timestamp between (startUtc .. endUtc) and name == "ImportStage"
| extend Stage=tostring(customDimensions.Stage), Outcome=tostring(customDimensions.Outcome), DurationMs=todouble(customMeasurements.DurationMs)
| summarize runs=count(), failed=countif(Outcome == "Failed"), skipped=countif(Outcome == "Skipped"),
            p50=percentile(DurationMs, 50), p95=percentile(DurationMs, 95), worst=max(DurationMs) by Stage
| order by p95 desc
```

### Ready-to-run: what's slow

```kusto
// Stages over five minutes, with the failure classification
customEvents
| where timestamp between (startUtc .. endUtc) and name == "ImportStage"
| extend DurationMin=round(todouble(customMeasurements.DurationMs) / 60000.0, 1)
| where DurationMin > 5
| project timestamp, Stage=tostring(customDimensions.Stage), Outcome=tostring(customDimensions.Outcome), DurationMin,
          Reason=tostring(customDimensions.Reason), Exc=tostring(customDimensions.ExceptionType)
| order by DurationMin desc
```

```kusto
// Section durations
customEvents
| where timestamp between (startUtc .. endUtc) and name == "FinishedSectionImport"
| summarize runs=count(), avgSec=avg(todouble(customMeasurements.ElapsedSeconds)), maxSec=max(todouble(customMeasurements.ElapsedSeconds))
    by Section=tostring(customDimensions.OperationName)
| order by maxSec desc
```

Area timing lines (`SentEmailChunk` `*Ms`, audit `save-phase timing` / `metadata breakdown`, `Usage report phase` per-report ms, `TeamsCrawlSummary elapsedMs`, App Insights `FetchSeconds`/`SaveSeconds`) are in section 3.

## 3. Per area

Each area lists key lines (`{}` are values), what healthy looks like, a decision table and a query. Lines are `traces` unless marked event.

**HTTP time limits.** Every manual HTTP call in the importers (Graph, Management Activity, Power Platform, Cost Management)
is held to three limits. The activity importer's startup line `HTTP time limits: {n}s for a response to begin, {n}s without data while it arrives.`
gives the first two. Every line below names the endpoint's shape, never its URL.

| Line | What it proves |
|---|---|
| Warning `HTTP attempt timed out calling {endpoint} (limit=response-headers, {n}s). Waiting ...s before retry (timeout retry #{i} of 2)...` | The service had not begun to answer within the limit (`HttpResponseHeadersTimeoutSeconds`, 600 by default) |
| The same with `limit=response-stall` | The answer began, then no data arrived for the limit (`HttpResponseStallTimeoutSeconds`, 300 by default). A slow download that keeps arriving never logs this |
| Error `HTTP attempt timed out calling {endpoint} (limit=...). Giving up after {n} attempts.` | Two retries timed out as well. At the defaults that is about 30 minutes for `response-headers` and up to 45 for `response-stall`. The exception is a `TaskCanceledException` with the same text |
| `HTTP attempt timed out calling {endpoint}` with no `limit=` | Something below this client timed out, normally the access token request. Retried up to 10 times |
| Exception `HTTP response timed out: no data arrived from {endpoint} for {n}s while reading the response body.` | A streamed Microsoft 365 Copilot CSV stalled. The incomplete report is discarded: not read again this run, and not replaced by another report |
| Exception `HTTP retry budget exhausted calling {endpoint}.` or `... while reading the response body from {endpoint}.`, inner `The total HTTP retry deadline elapsed.` | All attempts, waits and body reads of one request together reached the total budget (one hour). Not a sign of throttling by itself |
| `Retry deadline for {endpoint} exceeds the remaining retry budget` | The next wait would not fit in that budget. The client stopped rather than shorten a server Retry-After or its own fallback delay |
| `Retryable HTTP 429` or `Retryable HTTP 503` | The service answered and asked the client to wait. Not a timeout |

Builds before these limits stopped any buffered download after one hour, however well it was progressing, and did not time a
streamed body at all.

### 3.1 User import and identity reconciliation

Prefix **`User import - `** (activity job, stage `GraphMainPass`).

- Read: `User import - read {n} users (all) from Graph API` (full) or `... updated users from Graph API, using last delta.`; `loaded {n} users from database`; `{n} of the {m} users read are in UserGroupsFilter; only they are written.`
- Outcome: `User import - complete. Inserted {n} new users, updated metadata for {n} existing users (from {n} Graph users)`; `User import - metadata only (licence refresh still due)` means the scheduled app saved metadata without refreshing licences.
- Checkpoint (Warning): `NOT moving the user checkpoint forward: the Graph /users/delta read did not reach its end (no @odata.deltaLink)`; `NOT committing the Graph delta token: at least one import phase did not complete`; `the /users/delta read stopped on page {n} ({failure}) after {n} user(s)`; `Microsoft Graph rejected the stored /users/delta token`; `the stored /users/delta checkpoint was cleared while this import was running`.
- Checkpoint store (the `Storage` table): Warning `User delta token store {read|write|delete} attempt {n}/{max} failed ({type}); retrying.`; Warning `User delta token store read failed after {n} attempt(s); using the checkpoint this import cycle already read or committed.`; or the import is deferred: `User delta token store is unavailable and this import cycle has not read or committed a checkpoint. Deferring user metadata/licence import ...`. The fallback is per cycle (a new provider each cycle), so a store that can't be read when a cycle starts defers that cycle's user import; older builds' text said "for this WebJob process", which was never true.
- Identity: `identity reconciliation: {n} renamed in place (...), {n} placeholder row(s) adopted (...), {n} obsolete sign-in name(s) released atomically (...), {n} quarantined, {n} retried from earlier cycles, {n} resolved, {n} dropped (...), in {ms} ms.` (Warning when anything is quarantined or the store was unavailable); `identity quarantine: {n} user(s) quarantined, oldest since {u}, {n} retried, {n} resolved` (Warning while any remain); Errors `identity quarantine: could not save ...`, `... stored set could not be read ...`, `... more than the {max} the state store keeps`.
- A released obsolete name requires three direct answers: a fresh enabled-current-owner read, a previous-object-ID 404 with `Request_ResourceNotFound` or `ResourceNotFound`, and a successful bounded directory query corroborating exclusive current ownership and previous-object absence. A bare 404, an unreadable error or a redirect leaves the name quarantined. A prior deletion event or complete-directory omission never bypasses the previous-object read: the object may have been restored and directory lists can lag. The previous row keeps its PK, Entra ID and history under a reserved `retired:entra:...:row:...@history.invalid` name and is disabled; the current account has a separate row. Only conflicting pairs are verified (at most 50 per cycle, rotating); no full tenant crawl is required. Incomplete reads and a narrowing `UserGroupsFilter` keep names quarantined, even if group lookup fails and the rest of the import falls back to unfiltered scope. `reused UPN verification unavailable (...)`, `reused UPN verification declined: {reason}`, or `reused UPN verification budget` explains why identities remain quarantined, not that they were merged.
- `metadata batch identity changed or a row disappeared: expected ... updates, matched ...` means a competing writer invalidated a bulk metadata batch. The entire batch is rolled back, the user import throws before licence/organisation attribution, and its delta checkpoint is withheld so the next run re-reads those users.
- Writer lock (Warning): `another writer of users and licences (a one-person refresh from the portal, or this import ...)`: the import skipped this cycle because the lock was held.
- Isolated failures: `ImportStage finish: Stage=User metadata refresh; Outcome=Failed` with `Reason=DeltaCheckpointUnavailable`, `WriterLockLost`, `TransientGraph` or `TransientSql`. This attempt did not finish, so it did not stamp the last completion. The main Graph pass can still run its later sections; its success is not proof the user refresh succeeded. Check the stage's HTTP status or SQL error number when present.
- Retry: `ImportBackoff: section=User metadata refresh; consecutiveFailures={n}; nextAttemptAfterUtc={u}` and `Skipping User metadata refresh: backing off after ...`. Exceptions with the reasons above wait one hour, then double up to the normal cadence (a one-hour wait if cadence is disabled). A success resets backoff. An ordinary incomplete result still retries next cycle. `ForceGraphMetadataImport=true` bypasses the wait; clearing a checkpoint with the portal's **Run on next cycle** option also clears the backoff. The backoff uses `GraphUsersMetadataLastImported:FailedAttempts` in `ImportSchedule`; if state storage is unreachable the gate fails open.
- Licences: Warning `Graph reported ZERO tenant SKUs`; Error `Graph reports {n} consumed seat(s) for SKU '{x}' but returned NO users holding it. Refusing to delete ...`; Warning `held back {n} licence removal(s)`. These protect existing data.
- Disable: `marked {n} users row(s) disabled ...`; Warning `NOT marking {n} account(s) disabled although this complete read of the directory did not list them`.

Healthy when due: `read` -> `loaded` -> `complete`, no `NOT moving/committing` warnings, quarantine absent or zero, `User metadata refresh` Succeeded.

| Last evidence | What it proves |
|---|---|
| `read ... users`, then nothing; heartbeat `CurrentStage=GraphMainPass` for a long time | Stuck or slow in the SQL phase after the read. The next expected line (`Insert phase`, `Starting metadata update`, `licence refresh`) names the phase |
| `/users/delta read stopped on page N` + `NOT moving the user checkpoint` | Graph paging failed mid-read. What was read is saved; next cycle retries from the stored checkpoint. The first line carries the HTTP/Graph code |
| `Graph rejected the stored /users/delta token` | Normal after a long gap or tenant reset; the next run is a full read (big, slow). A defect only if every cycle |
| `identity reconciliation ... N quarantined` with the same `oldest since` repeating | Ambiguous identities are parked and the import continues; the checkpoint will not move until each quarantined profile is stored safely. A growing count points at the directory, not the importer |
| `another writer of users and licences` every cycle | The lock is permanently held (stuck refresh or old process); users are not updating at all |
| `Reason=WriterLockLost` | The writer's SQL session no longer owned the lock; the refresh stopped before making the next fenced write. Earlier committed batches may remain; the delta checkpoint is not advanced by the failed run |
| `Reason=DeltaCheckpointUnavailable` | No checkpoint could be confirmed. This is not a cache miss, so the refresh did not start a full directory crawl |
| `NOT committing the Graph delta token` | A phase failed earlier in the same run; find the Error just above |
| `ZERO tenant SKUs` or `NO users holding it` | Graph or permission glitch handled safely; licence data is stale, not deleted |
| `tenant subscribedSkus request returned HTTP 403` and `licence refresh unavailable: the scheduled app cannot read licence details per user` | The scheduled app did not refresh assignments or licence history. A direct HTTP 403 is sufficient for this fallback even when the error body is missing or malformed; it does not establish why access was refused. Purchased-seat capacity is unknown, not zero. Metadata can still advance its delta checkpoint, but the combined import is not stamped complete. When the inventory can be read again, the next run reconciles all in-scope users, even with an empty metadata delta. [Graph does not support application permissions for per-user licence details](https://learn.microsoft.com/en-us/graph/api/user-list-licensedetails?view=graph-rest-1.0#permissions). |

```kusto
traces
| where timestamp between (startUtc .. endUtc)
| where (message startswith "User import - " and (severityLevel >= 2 or message has_any ("complete.", "identity reconciliation", "identity quarantine")))
    or message startswith "ImportStage finish: Stage=User metadata refresh;"
    or message startswith "ImportBackoff: section=User metadata refresh;"
    or message startswith "Skipping User metadata refresh: backing off after"
| project timestamp, severityLevel, message, Run=tostring(customDimensions.RunId)
| order by timestamp asc
```

### 3.2 Teams crawl

Stage `GraphMainPass`. Prefixes **`TeamsCrawlSummary:`**, **`Teams import:`**, `TeamsChannel*`.

- One summary per crawl: `TeamsCrawlSummary: groups={n}; withTeam={n}; crawled={n}; saved={n}; failed={n}; channelsRead={n}; channelsSkipped={n}; channelsFailed={n} (in {n} Team(s)); channelsWithheld={n}; tokensCommitted={n}; tokensKept={n}; tokensReset={n}; elapsedMs={n}; topFailure={x}.` Warning when `failed>0` or `channelsFailed>0`, else Information.
- `Teams import: all {n} Team(s) failed to load or save this cycle - most likely an outage ...` (Error; back-off from one hour up). `Teams import: {n} of {m} Team(s) couldn't be loaded or saved ... (most common: {x})` (Warning).
- Channels (Warning unless noted): `TeamsChannelReadFailed: teamId=..; channelId=..; status=..; code=..; failure=..; consecutive=..; kind=..`; `TeamsChannelReadWithheld`; `TeamsChannelReadIncomplete`; `Withholding Teams channel delta token`; `TeamsChannelGraphFailure`; `TeamsChannelBudgetExhausted: ... channelsRead=..; channelsDeferred=..; limit=..`; Information `TeamsChannelBudgetProgressSaved`, `TeamsChannelReadSkipped`.
- Replay: `TeamsChannelReplayLegacyHistoryUnverified` means existing SQL counts had no checkpoint when the new importer first read the channel. It keeps the old facts and cannot identify which historical items they represent, so the first protected read may overlap with those facts. Later reads do not add items already committed by the replay-aware importer. Keep the SQL replay tables with the aggregate tables, including in backups; do not clear them when resetting Graph delta tokens.
- Deep-analytics tokens: Error `Entra ID no longer accepts the refresh token read for Team '{x}' (...)`; Warning `Deleted the refresh token stored for Team '{x}'. Authorise the Team again ...`; Warning `No Storage connection string found in config. No deep Teams analytics will be possible.`
- Per-Team: Error `Couldn't load team from Group ...`, `Couldn't save Group ... to SQL`, `Got SQL exception saving Team: ... Will try again next cycle.`
- A Graph read that came back without its collection fails that Team for the cycle (it keeps what was saved before): `Couldn't load team from Group ...: Graph answered page {n} with no 'value' collection, so the rows on that page are unknown.` for the owner list, the member list, the channel list or a channel's tabs (older builds read these as "none"). Owners are read from `/groups/{id}/owners` page by page (older builds used `$expand=owners`, which Graph cuts short); `... a group's owners went past {n} pages` or `... back to a page it had already returned` is a Graph paging loop.
- Message sentiment (deep analytics with `CognitiveEndpoint` set): Information `Sentiment analysis: {n} message(s) keep their detected language but have no sentiment score, because sentiment analysis does not support that language.` is expected, not a fault. Messages are analysed in their detected language; those the service cannot score keep their detected language, are left without a sentiment score, are counted and are never retried (a retry is billed). Older builds analysed every message as English.

Healthy: one `TeamsCrawlSummary` per cycle at Information, `failed=0`, `topFailure=none`.

| Last evidence | What it proves |
|---|---|
| Summary at Information, large `elapsedMs` | Not a failure; size the cost from channel counts |
| `channelsWithheld>0` or `TeamsChannelBudgetExhausted` | Channel reading is budgeted per cycle; deferred channels resume after SQL persistence. Persistent only on a big tenant |
| `Withholding Teams channel delta token` or `TeamsChannelReadIncomplete` | Graph did not finish this read. A later crawl may reread the same pages; items already committed by the replay-aware importer do not increase the SQL counts again. Persistent paging limits can still prevent further pages from being reached. |
| `Teams import: all N Team(s) failed` | Outage-shaped (SQL, Graph, throttling). `topFailure` and the per-Team Errors above it name it |
| `Entra ID no longer accepts the refresh token` | That Team's deep analytics need re-authorisation in the portal; nothing else is affected |
| `ImportStage start: Stage=GraphMainPass`, no summary, no finish | Crawl still running, or the process died in it |

```kusto
traces
| where timestamp between (startUtc .. endUtc) and message startswith "TeamsCrawlSummary:"
| extend failed=toint(extract(@"failed=(\d+);", 1, message)),
         elapsedMs=tolong(replace_string(extract(@"elapsedMs=([\d,]+);", 1, message), ",", "")),
         topFailure=extract(@"topFailure=([^.]+)\.", 1, message)
| project timestamp, severityLevel, failed, elapsedMs, topFailure
| order by timestamp asc
```

### 3.3 Sent email

Prefixes **`SentEmailChunk:`**, `SentEmailQuarantine:`, `Sent emails:`; runs inside `GraphMainPass`.

- `Starting sent emails import...`; Warning `Skipping sent emails import: the configured identity does not have Mail.Read permission.`; `Sent emails: {n} of {m} users with a mail address are in UserGroupsFilter; the other mailboxes are not read.`; `Found {n} users with email addresses to scan for sent items. Processing in chunks of {n} ...`; `Sent emails: skipping {n} of {m} users already known to have no mailbox.`; `Sent emails: re-checking every mailbox (last full sweep ...)`.
- **One line per chunk**: `SentEmailChunk: chunk={i}/{n}; mailboxes=; loaded=; committed=; failed=; quarantined=; messages=; inserted=; recipients=; skippedNoSentDate=; aborted=; loadMs=; addressMs=; existingMs=; scoreMs=; persistMs=; checkpointMs=; totalMs=.` Warning when `failed>0`, `aborted=True` or `skippedNoSentDate>0`.
- Per mailbox, by user id (no UPNs): Error `Sent emails: persistence or checkpoint failed for user ID {id} ...`, `Error loading sent emails for user ID {id} (...)`; Warning `SentEmailMailboxQuarantined: userId=; consecutiveFailures=; failure=; sqlError=`; Warning `SentEmailQuarantine: {n} mailbox(es) are not read this run`; Warning `SentEmailCheckpointBatchFailed: mailboxes=; failure=. Committing them one at a time.`; Warning `SentEmailStateDegraded: no Storage connection string ...` (checkpoints in memory).
- End: `Finished sent emails import in {hh:mm:ss}. ...`; Warning `Sent emails: a chunk completed with failures ...`.

Healthy: Information `SentEmailChunk` lines, `failed=0`, `chunk=i/n` advancing, then `Finished sent emails import`.

| Last evidence | What it proves |
|---|---|
| `SentEmailChunk` stops at `i/n`, no `Finished` | Hung or killed in chunk i+1. The previous chunk's `*Ms` fields show which phase was slowing |
| `loadMs` dominates | Graph mailbox reads (throttling, 429s in `exceptions`) |
| `persistMs` or `checkpointMs` dominates | SQL cost (contention, locks); the failure lines carry the SQL error number |
| `failed>0` for the same user ids, then `SentEmailMailboxQuarantined` | That mailbox cannot be saved and sits out its quarantine; others continue |
| `Skipping sent emails import: ... Mail.Read` | Permission missing; nothing imported by design |
| `skipping N of M users already known to have no mailbox` | Normal skip list, not an error |

```kusto
traces
| where timestamp between (startUtc .. endUtc) and message startswith "SentEmailChunk:"
| extend chunk=extract(@"chunk=([0-9/]+);", 1, message), failed=toint(extract(@"failed=(\d+);", 1, message)),
         loadMs=tolong(extract(@"loadMs=(\d+);", 1, message)), persistMs=tolong(extract(@"persistMs=(\d+);", 1, message)),
         totalMs=tolong(extract(@"totalMs=(\d+)", 1, message))
| project timestamp, severityLevel, chunk, failed, loadMs, persistMs, totalMs
| order by timestamp asc
```

### 3.4 Usage reports and the concealed-identity cleanup

Usage reports run in the **background** (`GraphDeferredPass`, heartbeat `BackgroundStage`), so they do not block the audit import.

- Gate: `Skipping activity reports as have processed recently (less than {n} hours ago)`; `Reading all activity reports from {n} days back (the UsageReportsDaysBack setting ...)`; `ForceUsageReportsImport=true; bypassing ...`. A recent run that found all ten daily tables empty and fully accounted for its rows (including rows excluded by `UserGroupsFilter`) still waits a day. If that run retained rows but all ten tables are now empty, the importer rechecks the configured window immediately. No Teams rows alone does not trigger this.
- `All daily usage tables are empty and ...; rechecking the configured report window.` distinguishes a loss of stored rows from an unverified run or a legacy timestamp with no matching evidence. A genuinely empty installation upgraded from the old timestamp is rechecked once, not on every poll. `ImportSchedule` stores the run's observation at `UserActivityPhaseFacts:v1` alongside the matching `UserActivityLastImported` timestamp; it is not a certificate that Graph published a report. Deleting the timestamp still forces the next run. A current refusal for concealed identities keeps its existing daily backoff.
- Per report: `Importing {thing} reports...`; `{thing}: skipping {n} finalized day(s) with matching SQL outcomes`; `{thing}: downloading the full {n}-date window from Graph ...`; `Imported {n} {thing} reports.`
- `Graph returned HTTP 404 for continuation page ...`: the importer kept the rows it received, but did not mark the report or daily phase complete. The affected report retries its configured window next cycle. A 404 on **page one** means the date is unavailable, not successfully empty: the daily throttle can still apply, but that date is checked again.
- Each daily report stores the mature dates it finished (including successful empty dates) in `ImportSchedule`, row `UserActivityReportWindow:v1:{loader}`, beside its existing completion timestamp. Only a matching run and SQL row presence can skip a date. The first run with an older timestamp but no matching window rechecks the configured look-back once. After a missed run, dates last requested before age three are fetched again even if their nonempty D+2 response already verified dashboard coverage.
- **Phase summary (one line)**: `Usage report phase: {n} of {m} daily report(s) imported, {n} failed, {n} refused for concealed identities; {n} row(s) read, {n} written, in {ms} ms. Per report: {name} {r} read/{w} written, {d} date(s) downloaded, {s} finalized date(s) skipped, {ms} ms; ... Failed: ... Refused: ... SharePoint sites weekly usage: {status}.` Warning if any failed or refused. The totals count completed reports only; earlier rows retained by a failed report are not included.
- Failures: Error `Activity reports did NOT fully import - {n} of {m} report(s) failed: ...`; Error `{report} failed with HTTP {code} ...`; Warning `{loader}: every identity Graph returned for {date} is concealed (hashed) ...` and `skipping {n} of {m} row(s) whose identity ...`. Concealment is a Microsoft 365 admin-centre privacy setting; the importer cannot retry past it.
- Per-workload coverage: each daily Teams, Outlook, SharePoint, OneDrive and Viva Engage **user activity** import records its outcome in `AnalyticsState`, PartitionKey `UsageReportCoverage`, RowKey `v1:{source}:yyyyMMdd`. Viva Engage (`yammer`) is used by the weekly active-users chart only; the group and device reports do not certify it. Copilot Adoption still uses the other four sources.
- Outcomes: `partial` (refresh in progress, interrupted, or requested before the day settled), `complete` (tenant-wide, every row saved, requested at least 2 days after the day), `empty` (no rows, requested at least 3 days after the day; an earlier empty answer may mean Graph has not published the report), `incomplete` (settled, but concealed or blank identities were skipped) and `scopeUnverified` (UserGroupsFilter). Only `complete`/`empty` verify an Adoption source. A new request marks its day `partial` before the first page. Unlike historical days with no ledger entry, a partial day cannot be verified by the weekly chart from surviving rows alone. A later complete tenant-wide download can reverify a purged day while Graph still retains it. Dates skipped as finalized are not invalidated.
- Information `{loader}: re-downloading {n} date(s) with no matching final coverage outcome.` is expected for days with a missing or unfinished ledger outcome, or where an `empty` outcome contradicts stored rows; it is not a failure. `incomplete` and `scopeUnverified` days with retained rows can settle like other stored days (a `scopeUnverified` day is re-downloaded once after the filter is removed). Warning `{loader}: could not read usage-report coverage outcomes ({ExType}); ...` means Storage could not be read during the skip check. The importer does not trust a rowless day as empty without its ledger outcome. If the `partial` marker cannot be written, the importer does not start that day's SQL save.
- SharePoint sites weekly report (the `SharePoint sites weekly usage:` part of the phase summary): progress is `{report}: loading page {n}...` (Information every 50th page, Debug otherwise; older builds logged every page's link, `Loading next page from '...'`, with its `$skiptoken`). The report fails for the cycle, before anything is saved, on `Graph returned page {n} of the report in a form that could not be read`, `page {n} of the report came back from Graph without its "value" collection`, `Graph linked page {n} of the report back to a page it had already returned` or `Graph's paging of the report went past 10,000 pages` (older builds looped for ever on the last two, holding the background pass).
- Copilot per-user report: `Copilot per-user report {request}: parsed {n} row(s), wrote {n} to SQL.`; Warning `... is not available on this tenant: ...`; Error `... came back with concealed user identities for all {n} row(s)`. Warning `Copilot per-user report: Graph returned {n} extra row(s) for a user, date and period it had already reported. Kept the last row for each` (and the `Copilot user-count report '{type}': ... for an app and date` equivalent) is informational: the report was saved. Before this was handled, such a duplicate failed the whole report on every cycle.
- Copilot per-user weekly reading (the 7-day report Licence activity measures Copilot from, taken once a week): Information `Copilot per-user weekly reading: none due. ...` on most days (no Graph call); `Copilot per-user weekly reading: Microsoft's newest per-user report is dated Sunday {date}; collecting its D7 report for Licence activity.` then the per-user report line above for `(period='D7',...)`. Warning `Copilot per-user report {request} is dated {date}, not Sunday {date}, so it doesn't cover a Monday-to-Sunday week and was not stored.` means that week's reading was missed: Licence activity leaves Copilot Unknown (or falls back to an exactly matching 28-day report) for any period containing that week.
- Optional `UsageReportSaveStage` events exist only when save instrumentation is enabled.
- **Concealed cleanup** (stage `ConcealedIdentityCleanup`), one outcome line: `Concealed-identity user cleanup: deleted {n} placeholder user(s) ... in {n} batch(es) taking {s} s.` or `nothing deleted in {n} batch(es).`, ending `None left to check; the next cycle confirms it.` or `None left to delete; checked again in {h} hours.` Error `Stopped by an error at step '{step}' ({type}, SQL error {n})` (the whole batch rolled back, retried later); Warning on lost lock or pre-flight timeout; Error `... is turned OFF: the {Setting} app setting is '{v}', which is neither true nor false` (fail-closed kill switch); Information `waiting for the usage-report import running in the background to finish` and `skipped this cycle: another writer of users and licences`.

Healthy: one `Usage report phase` Information line per refresh window (hours apart), `0 failed, 0 refused`; cleanup `None left to delete`.

| Last evidence | What it proves |
|---|---|
| `Usage report phase ... N failed` | Failures are isolated per report; `Failed:` lists them. The HTTP code in the Error above separates permission (403) from throttling or outage |
| `refused for concealed identities` | Graph returned hashed names so rows were not stored; the tenant setting must change |
| Heartbeat `BackgroundStage=GraphDeferredPass` for hours, no phase summary | Long first-time or backfill window; `Importing ... for date` progress and, once printed, per-report ms show the cost |
| `cleanup ... Stopped by an error at step` | Batch rolled back, retries after the stated minutes; the SQL error number separates deadlock from timeout |
| `cleanup ... waiting for the usage-report import` | Intentional ordering; repeats until the background pass ends |
| `cleanup is turned OFF` | Setting invalid or false; cleanup deliberately does nothing |

```kusto
traces
| where timestamp between (startUtc .. endUtc)
| where message startswith "Usage report phase:" or message startswith "Concealed-identity user cleanup" or message startswith "Activity reports did NOT"
| project timestamp, severityLevel, message
| order by timestamp asc
```

### 3.5 Audit import, Copilot enrichment and the enrichment queue

Stage `ActivityImport` (plus the enrichment retry pass). Prefix **`Audit events import:`**.

- `Audit events import: Got {n} audit events from {m} summary reports. {i} imported, {p} processed already, {u} URLs out of scope ...`.
- Outcome, exactly one per cycle: Information `all save batches committed successfully this cycle.` **or** Error `COMPLETED WITH FAILURES - {n} save batch(es) (~{m} event(s)) could not be committed this cycle after retries. Their content blobs were NOT checkpointed and will be retried next cycle`.
- Warnings: `DOWNLOAD ERRORS DETECTED - {n} metadata download failures, {m} report download failures` (retried next cycle); `{n} audit record(s) were SKIPPED this cycle because they could not be deserialised, and will not be retried`; `blob checkpoint read failed (...); processing all content blobs`. Error `batch save FAILED after retries for {n} event(s)`.
- Error `Timed out downloading activity {content|metadata}: endpoint={shape}; reason={response-headers|response-stall|retry-budget|attempt}.` The report or metadata page was not read; the importer counts it as a download failure and tries again next cycle. The reasons are the limits in *HTTP time limits* at the start of this section; `attempt` is the timeout with no `limit=`. The line never contains the tenant ID, blob ID or continuation query.
- Progress: `processed {n}% activity report data...`; `blob checkpoint skipped {n} of {m} content blobs already committed in a previous cycle`.
- A save batch whose merge failed carries `Couldn't merge batch insert using given SQL: {SQL Server's message, values as <redacted>}` (any importer that stages through `InsertBatch`); `SqlErrorNumber` says which error. Warning `Could not find SP event for audit-log content ID {id} in cached SP events when assigning web for its site|item URL`: by content id, not by the file's or site's address (#853).
- **Timing**: `save-phase timing (aggregate ...): dedup+scope {s}s, staging+merge {s}s, metadata {s}s.`; `metadata breakdown - EF-load {s}s, Copilot resource resolution {s}s, Copilot SQL commit {s}s, Power Platform {s}s, EF save-changes {s}s.`; `Copilot commit timing: SP-docs ..., Teams ..., chat-only ...` (Information only when the commit took 5 s or more).
- **Historical turn repair**: `Recovered origin for {n} Copilot agent(s) and restored {n} unsupported time-only turn mappings.` counts changes in this cycle only. An empty page or an active one-day cooldown is silent; neither proves that all mappings are clear. `Could not repair historical Copilot origin flags or unsupported time-only mappings this cycle` is retried; if SQL says `requires the CheckpointCopilotTurnRepair database upgrade`, check the database schema.
- Inline enrichment, per batch (Warning): `Copilot enrichment: {n} interaction(s) in this batch were saved without their file or meeting details because Microsoft Graph failed transiently ... queued for durable re-enrichment`; or `... saved chat-only ... no durable retry queue is configured (no Storage connection string)`. `Copilot enrichment in-lock lookups: {n} lookup(s), {n} cache hit(s), {n} resolved, {n} unresolvable, {n} transient ({n} skipped Graph after a recent transient failure, {n} hit the deadline); {n} Graph call(s), no SDK retries; elapsed {ms} ms.` (Warning when any transient, Information when slow). The counts include the user lookup a Teams meeting interaction needs before its meeting lookup.
- Warning, once per run: `Copilot meeting enrichment could not read a user from Microsoft Graph (Graph returned HTTP 404) ...` - expected for a deleted account; that user's meeting interactions are saved without meeting details and the user isn't looked up again that run.
- Warning, per batch: `Copilot metadata: {n} message id(s) were longer than copilot_event_messages.message_id ... {n} AI model name(s) were longer than copilot_ai_models.name ... The interactions were saved.` Lengths only. Such a value used to fail the whole Copilot merge for the batch on every retry.
- **Queue summary**: `Copilot enrichment queue: due {n}, claimed {n}, completed {n}, terminal {n}, deferred {n}, abandoned {n}, leased-skipped {n}; oldest due {m} min ago; max attempts {n}; (run budget of {n} min reached with work still due | no more work due); elapsed {ms} ms.` Warning when deferred, abandoned or budget reached. Follow-ups: Warning `{n} item(s) completed without file or meeting details because retrying can never succeed` (`terminal`); Error `{n} item(s) abandoned after {k} failed attempts or {d} days, and parked as 'abandoned-<event id>' rows in the CopilotEnrichment state partition`.
- Graph lookups (Warning, capped): `Transient Graph error resolving ... (status {s}, code {c})`; `Copilot meeting enrichment is unavailable in this tenant`; HTTP 403 and 404 variants. Warning `Graph answered a document library enumeration without its drives collection; contexts depending on this fallback will not be cached as unresolvable`: a transient failure, retried like a 503 (older builds took it as "no other libraries" and saved those interactions without their file).
- Repairs run every cycle as stages `RepairDenormalisedCopilotColumns` and `RepairSplitCopilotAgents`; `Recovered origin for {n} Copilot agent(s) ...`.
- Backfill: `Copilot audit backfill {id}: ...` lines and event `CopilotAuditBackfill` (`Outcome, State, ErrorCode, PermissionStatus`; metrics `RecordsSeen, RecordsImported, RecordsAlreadyPresent, MappingFailure_*`). Warning `Skipping Copilot audit backfill: ... AuditLogsQuery.Read.All` means the opt-in permission is not granted (expected).
- Section back-off: Warning `ImportBackoff: section={name}; consecutiveFailures={n}; nextAttemptAfterUtc=..`.

Healthy: each cycle ends with `all save batches committed`; the queue line says `no more work due`, `abandoned 0`.

| Last evidence | What it proves |
|---|---|
| `Got {n} audit events`, then no outcome line | Process died or is still in the save phase; heartbeat `CurrentStage=ActivityImport` and its age decide which |
| `COMPLETED WITH FAILURES` | Some blobs were not checkpointed and will retry; data is late, not lost. The preceding `batch save FAILED` / exception has the SQL error number |
| `DOWNLOAD ERRORS DETECTED` alone | Source (Management Activity API) flakiness; retried next cycle |
| `SKIPPED ... could not be deserialised, and will not be retried` | Those records are permanently lost; the first capped `Failed to deserialize` warnings show why |
| `Copilot SQL commit` dominates `metadata breakdown` | The Copilot merge is the bottleneck (see the slow-merge guidance in the engine instructions) |
| Queue `oldest due` growing, `budget reached` | Backlog exceeds the per-run budget; it drains over cycles unless `abandoned` rises |
| Queue `abandoned > 0` (Error) | Items parked after repeated failures; interactions stay counted chat-only; read "By last failure" |
| `saved chat-only ... no durable retry queue` | No Storage connection string; transient Graph failures are never retried |

```kusto
traces
| where timestamp between (startUtc .. endUtc)
| where message startswith "Audit events import:" or message startswith "Copilot enrichment" or message startswith "Copilot commit timing"
| where severityLevel >= 2 or message has_any ("all save batches", "Got ", "timing", "breakdown", "queue:")
| project timestamp, severityLevel, message
| order by timestamp asc
```

### 3.6 Calls queue and webhook subscription

Stage `CallQueueWebhook`. The subscription timer runs **independently of the import cycle**. Tags **`[Calls Webhook]`**, **`CallImport outcome:`**, `Teams calls import`.

- Subscription: `Created subscription id '{id}' for webhook at '{url}' in {ms} ms`; `Renewed subscription id ... New expiry: {u}.`; `Replacing call-records subscription id ...: {reason}`; Warning `Subscription lapsed: subscription id ..., {what}`; Warning `The client secret has changed since subscription id ... was created ...` (the subscription is replaced); Warning `Graph refused a second call-records subscription (409 Conflict)`, then Error `Removed conflicting subscription ... but the replacement could not be created` if the second create fails; `Webhook warm-up answered in {ms} ms.` / Warning `Warming the webhook up failed ...`.
- Timer: `Subscription timer started: checks every {n} minutes, independently of the import cycle`; Error `Subscription timer tick failed unexpectedly (...); the timer carries on.`; `Recovered: the subscription check succeeded on attempt {n} in {ms} ms, after failing since ...`; Critical for a missing client secret (subscription cannot be kept).
- Queue: `ServiceBus client: Now listening for service-bus messages.` / Warning `Not listening for service-bus messages?`; Error `ServiceBus processor encountered an exception` with Namespace, Entity Path and Error Source lines; `New message received from ServiceBus with ID ...`; `Succesfully processed & completed ServiceBus message ID ...`. A listener that fails to start fails the `CallQueueWebhook` stage with Critical `Got exception on ProcessCallQueueAndWebhook: ...`, and is started again on the next cycle (older builds started it fire-and-forget, so the failure was never logged, and once a start had failed every later start failed too).
- **Per-call outcome**: Information `CallImport outcome: call='{id}' outcome=Saved sessions={n} [skippedSessions={n}] pages={n} ...`; Warning `CallImport outcome: call='{id}' outcome=Retry:{kind} failure={code} elapsedMs={n}.`; Error `CallImport outcome: call='{id}' outcome=DeadLettered:{reason}`. Pause: Warning `Teams calls import paused for {n} minute(s): more than one call has failed in a way ...`, then `Teams calls import resumed: a call was saved after the pause.`
- Malformed sessions: `skippedSessions={n}` and Warning (at most every 10 minutes) `Call record '{id}' was saved without {n} of its {m} session(s): nobody on them could be attributed ...` - a session without a caller or callee, or two people neither of whom organised the call; the rest of the call is saved. A call with nothing usable is dead-lettered at once, not retried, as `DeadLettered:NoUsableSessions` (every session malformed) or `DeadLettered:NoCallType`: fetching the same record again cannot help, so a default dead-letter replay skips both. Older builds failed the whole call on one such session and dead-lettered it as `CallImportRetriesExhausted` after about 4 hours of retries.
- Missing session list: a call record that comes back without `sessions` (or with `"sessions": null`) is a failed read, not a call with nobody on it - Graph can still be completing the record. Warning `CallImport outcome: call='{id}' outcome=Retry:Transient failure=SessionPagingFailed ...` with `Last error: CallRecordSessionPagingException: Call record '{id}' came back without its session list (sessions page 1) ...`, retried with the usual back-off; if it never comes back whole, `DeadLettered:CallImportRetriesExhausted`, which a default replay replays. `"sessions": []` is Graph saying the call had no sessions: it is saved without them.
- Dead-letter replay tool: `Teams calls dead-letter replay ...`. A default `--replayCallDeadLetters` run skips the reasons the importer gives a notification that can never be imported as it stands - `InvalidCallNotification`, `MissingCallId`, `CallImportNotRetryable`, `NoUsableSessions`, `NoCallType` - which `--include-invalid` replays and `--purge-invalid` deletes. Every other reason is replayed, unless the notification was first queued over 30 days ago or has been replayed 3 times already.
- Operator single-call mode (`--callId`): `Loaded call record '{id}' from Graph: {n} session(s) on {p} page(s). The payload is not logged.`, then `Nobody on this call is in UserGroupsFilter, so it is not saved.` or `Saving call to SQL...`. It no longer logs the call record's JSON (#853).
- Webhook (the web app's own traces): `CallRecordWebhookController: {n} validation request(s) received (from Graph, or the importer's warm-up) since {u}. Logged at most every 15 minutes.` and `CallRecordWebhookController invoked with invalid body {n} time(s) since {u}. ...` - sampled per web app instance, so one line can stand for many requests.
- Startup: Critical `Teams calls import is enabled but Service Bus is not configured. Skipping Call Queue import & webhook validation.`

Healthy: `Created`/`Renewed` on schedule with a future expiry, one `listening` line per process, `Succesfully processed` per message, no `DeadLettered`.

| Last evidence | What it proves |
|---|---|
| Last `Renewed`/`Created` has an expiry in the past, no later subscription lines | The timer is not running (process down, or ticks failing: see `tick failed`); no call notifications arrive |
| `Subscription lapsed`, then `Created` | Self-healed; a problem only if it repeats quickly |
| `Graph refused a second call-records subscription (409 Conflict)` | Graph's [documented duplicate response](https://learn.microsoft.com/en-us/graph/api/subscription-post-subscriptions?view=graph-rest-1.0#duplicate-subscription-behavior) named a subscription on this webhook's resource and URL. Only that ID is removed before retrying creation. If the retry fails, delivery is at risk. |
| `The response does not establish a permission problem or a duplicate owned subscription` on replacement | The direct request failed, but a bare status, an empty or unreadable error, or an unrelated conflict does not justify deletion or a consent change. The importer leaves the old subscription in place and attempts renewal if due. |
| `a redirect is not an answer from the requested Graph endpoint` | The subscription operation returned a redirect rather than a result. It was not followed; no further subscription change is started on that evidence. Check the route to Graph. |
| `Graph refused the replacement after retries (HTTP ...)` | The SDK exhausted its retries. The importer does not issue another create or delete. It attempts to renew this webhook's existing subscription if due; look for `Renewed subscription id` to confirm that worked. The timer still retries the failed replacement. |
| `The fallback renewal ... also failed (Graph SDK request deadline)` | The PATCH for the old subscription did not finish in time. Renewal is unconfirmed; the timer reports the original replacement failure and retries it. Stopping the importer cancels the check instead. |
| `Webhook warm-up failed` or a Graph validation timeout | Web app cold or unreachable from Graph; it must answer within seconds |
| `DeadLettered:{reason}` | The importer gave up on the notification; the reason names why. A default replay replays it unless the reason is one of the never-importable ones above (`--include-invalid` for those) |
| `paused for N minute(s)` | Systemic failure (SQL down, for example); resumes after one success. The `Retry:{kind}` lines before it say why |
| `Not listening for service-bus messages?` or processor errors | Queue connectivity or RBAC; messages accumulate in Service Bus |

```kusto
traces
| where timestamp between (startUtc .. endUtc)
| where message has "[Calls Webhook]" or message startswith "CallImport outcome:" or message startswith "Teams calls import" or message has "ServiceBus"
| project timestamp, severityLevel, message
| order by timestamp asc
```

#### Reprocess and clear requests from the portal

Administration > Service configuration's **Dead-lettered Teams calls** card records a request - reprocess, or clear - in the runtime state table; the activity job's poller checks for one every minute, claims it, runs the same replay as `--replayCallDeadLetters` (clear is its `--purge-all`), and records the outcome. Importer lines are under operation `Office365CallsImporter`, like the queue's; the web app's under `CallDeadLetters`. They carry the action, counts, codes and the request's random id - never a message, call id, user or URL.

- Poller: once per process `Teams calls dead-letter requests from the portal: checked every 1 minute(s) in partition 'CallDeadLetters' of the runtime state table; each is worked on for at most 15 minutes.`; without a Storage connection string, `... not checked. There is no Storage connection string ...` (the card then says the feature is unavailable). Warning, at most hourly, `Teams calls dead-letter requests from the portal: couldn't check for one in the runtime state table ({type}, HTTP {status}, {code}). Tried again every 1 minute(s).`
- **The one line saying a run was requested from the portal**: `Teams calls dead-letter request from the portal: reprocess (send the dead-lettered calls back to the queue) (request {id}, recorded {u}), claimed by this importer instance and worked on for at most 15 minutes. The replay's summary follows.` (or `clear (DELETE every dead-lettered call, whatever its reason or age)`). Then, per pass over the dead-letter queue, the replay tool's own `Teams calls dead-letter replay starting: ...` line and summary. Reprocess repeats passes while one stops at its limit having replayed something; clear is `DELETING every message it looks at`.
- Claim whose reply the state table lost (the write landed, and the SDK's retry then failed on the ETag it had changed): Information `Teams calls dead-letter request from the portal {id}: the runtime state table didn't confirm the claim, but the row holds this instance's claim, so it stands.`, then the claimed line as usual. When the row couldn't be read back either: Warning `... {id}: couldn't tell whether this instance's claim landed, as the runtime state table couldn't be read ({type}, HTTP {status}, {code}). It looks again at the next check, and carries the request out then if the claim is its own.`, and at a later check Information `... {id}: the claim this instance couldn't confirm at the last check did land, so it carries the request out now.` before the claimed line.
- Finish: Information (succeeded) or Warning `Teams calls dead-letter request from the portal {id} ({action}) finished: {succeeded|partial|failed} ({failureCode}) after {n} pass(es); replayed {n}, deleted {n}, left in the dead-letter queue {n}. Recorded for the portal.` Failure codes: `queueUnavailable` (Error `... couldn't open the Teams calls queue ({type}), so nothing was done.`), `readFailed`, `sendFailures`, `sendFailed`, `deleteFailed`, `lockedElsewhere`, `locksLapsing`, `timeBudget` (15 minutes used, more to do), `scanLimit`, `unexpectedError`.
- Warning `... was interrupted: the importer is stopping. It stays claimed ...` (shutdown mid-run; nothing recorded); Warning `... The request was replaced while it ran, so this result is in this log only.`; Warning `... Couldn't record it for the portal (...)`.
- Web app: `Teams calls dead-letter {reprocess|clear} requested from the portal (request {id}); the importer checks for requests every 1 minute(s).`; Warnings `Teams calls dead-letter requests: couldn't read the latest request ({type}).`, `... couldn't record a {action} request ({type}).`, `... couldn't read the calls queue's counts ({type}).`

**Reading a request's state.** The card shows it; so does the row itself: table `AnalyticsState`, PartitionKey `CallDeadLetters`, RowKey `LatestRequest`, column `Value` - JSON with `id`, `action`, `requestedUtc`, `claimedUtc`, `claimToken` (a random value the claiming importer instance writes, to recognise its own claim; absent on a request claimed by an older importer), `finishedUtc`, `outcome`, `failureCode` and `result` (`passes`, `scanned`, `replayed`, `deleted`, `sendFailed`, `deleteFailed`, `skipped` by code, `reasons` by dead-letter reason, `stopCode`). Only the latest request is kept. Deleting the row forgets it and lets a new request be made at once.

| Last evidence | What it proves |
|---|---|
| `requested from the portal` (web app), then no `claimed by this importer instance` within a few minutes | No importer is polling: the WebJob is stopped, or it has no Storage connection string or a different one. After 15 minutes the card says "Not picked up" and lets it be asked again; the importer never runs a request that went stale unclaimed |
| `claimed by this importer instance`, then neither `finished:` nor `interrupted` | The process died mid-run (Kudu restart, scale-in). The card shows "Running" until 2 hours after the claim, then "Not finished"; ask again then, or delete the row |
| `couldn't tell whether this instance's claim landed`, then no `did land` line | The state table failed while the claim was written and read back. Had the claim landed, the next check able to read the row would have carried it out. So either it didn't land - the request is claimed as usual, with a `claimed by this importer instance` line - or the process restarted first, when the card shows "Running" until 2 hours after the claim, then "Not finished" |
| `finished: partial (timeBudget)` | A big backlog: each request works for 15 minutes. Ask again to carry on |
| `finished: partial (scanLimit)` after a reprocess | The head of the dead-letter queue is mostly what can never be imported; clear it (or `--purge-invalid` / `--purge-unimportable`) so a reprocess reaches the calls behind |
| `finished: failed (queueUnavailable)` | The importer couldn't open Service Bus: see the Health page's Service Bus row and the queue's RBAC |

```kusto
traces
| where timestamp between (startUtc .. endUtc)
| where message startswith "Teams calls dead-letter request" or message startswith "Teams calls dead-letter replay" or message has "requested from the portal"
| project timestamp, severityLevel, cloud_RoleName, message
| order by timestamp asc
```

### 3.7 App Insights importer (per-day outcomes)

Job `AppInsightsImporter`, stage `AppInsightsImport`. Reads App Insights by an ingestion-time cursor, one bounded window at a time. Stage `AppInsightsSearchRecovery` (`Mode=SearchRecovery`) is a search-only pass, not another normal poll or a completed-cycle heartbeat.

- **Event `AppInsightsImportCycle`**: dimensions `Outcome (Succeeded|Degraded|Failed), Mode, Reasons, FailedDays, CursorUtc` plus exception dimensions; measurements `Days, Windows, PageViews, Events, ElapsedSeconds, PendingSearchHours, ReconciledSearches`. The last two are pending ingestion hours (omitted when unknown) and new search facts recovered, not replays. Trace twin `AppInsightsImportCycle: Outcome=..; Mode=..; Days=..; Windows=..; PageViews=..; Events=..; ElapsedMs=..; Reasons=..; FailedDays=..` (Information, Warning for Degraded, Error for Failed).
- **Event `AppInsightsDay`**, one per day: `Day, Outcome (Saved|NoData|UnmatchedSearches|Failed|RetriesStopped), Mode, FailedStage (Download|Save), FailedSections`; measurements `Windows, PageViews, Events, UnmatchedSearches, FetchSeconds, SaveSeconds, ConsecutiveFailures`. For searches, `Events` counts newly inserted facts, not replayed, missing or invalid rows or new lookup terms. Other event kinds retain their accepted-input count for a successful window. `UnmatchedSearches` counts inputs awaiting an eligible visit at the end of their window, not distinct missing visits. Trace twin `AppInsightsDay: Day=..; Outcome=..; ...`.
- **Event `AppInsightsDayGivenUp`**: sent once when forced retries of a day stop (`Attempts`).
- Cursor: `AppInsightsCursor: Outcome=Advanced|ReadFailed|WriteFailed; Cursor=..; Previous=..`; Warning `AppInsightsCursor: Outcome=RewoundAfterRestore; Cursor=..; RewoundTo=..; NewestStoredHit=..; NewestStoredHitAtCursor=..|none` when the hits table holds older data than when the cursor was written; Warning when the cursor says data was imported but the hits table is empty; `AppInsightsImport plan: Mode=..; Range=..; Cursor=..; NewestStoredHit=..`; Error `AppInsightsRowCounts: Outcome=Failed ...`.
- Failures: Error `Failed {what} data for day {date} (attempt {n} of {max}).` and `... again ({n} failed attempts in a row). Stopped forced retries of this day ...`; `Day {date} failed in an earlier cycle; starting from it so it is retried before any later day.`
- Progress: `Importing day {i}/{n}: {date} in {p} page-view and {e} event window(s)...`; `Left out data by people outside UserGroupsFilter for {date}: ...`; `Import loop finished: {n} days processed ...`.
- Host: Warning `Web-traffic import is disabled in app configuration. Stopping here until the app is restarted.`; Critical `No Application Insights connection string found - can't continue.` and `Check settings & restart app. The Application Insights import is not running.`
- Page metadata (the `Page updates` section): Information `Updated {n} URLs from {m} page-update events`; Error `Failed saving page-update metadata for URL id {id}: {exception types, SQL error number and message without values}. Skipping this URL; it is not marked as refreshed.` for each page whose metadata could not be saved, then Error `The metadata of {n} page(s) could not be saved ...`. Those pages do not fail the day: each is read again the next time the tracker sends its metadata. A transient SQL failure (timeout, dropped connection) is not skipped: it fails the section (`FailedSections=Page updates`) and the day is retried. Look a URL up by id in `dbo.urls`.
- Unreadable tracker data (#853): Warning `Page update for URL id {id}: {what}.`, where `{what}` is `CommentsString|LikesString|TaxonomyPropsString is {n} characters that aren't a valid JSON list, so it is ignored`, `props aren't valid JSON, so they are ignored`, `props contain a value that isn't a simple JSON value, so it is ignored`, or `props contain legacy comments|likes data; check the AITracker is updated`. The rest of the page's update is still saved. These used to be console-only `ERROR:Unexpected ... value for URL ...` / `DEBUG ERROR: Page update for '{url}' ...` lines.
- Debug switch `-logApiResponses` (operator use only): writes each query response to `%TEMP%\AppInsightsImporter\REST\{query type}\` as `{WrittenUtc, Operation, Request{Method, Uri}, Response{StatusCode, ReasonPhrase}, Body}`, never the request headers or token. The body is raw telemetry: delete the folder when the investigation is over, within 7 days at most.

Healthy: `AppInsightsImportCycle` Succeeded each interval, days `Saved` or `NoData`, cursor `Advanced`.

If Kudu stops a normal poll while it is resolving `UserGroupsFilter`, the `AppInsightsImport` stage has not started. Expect no outcome for that poll and no cursor advance. A search-only pass resolves its scope inside `AppInsightsSearchRecovery` so it can also yield to the next normal poll. Neither interruption is a directory failure or a decision to import everyone. If a stage is waiting for an Entra SQL token, that connection has not yet issued a command; earlier connections may already have committed.

With a site filter, a search needs its **own** admitted page request, the same user and case-sensitive tracker session, and a page that still matches the current rules. Exact-site rules also need the hit's stored site collection. An unrelated allowed page in the same session does not qualify. `Skipped ... search event(s) not eligible under the site filter` is an exclusion, not a request to retry. If the request id is usable but no hit or explicit exclusion is known, its ingestion hour can remain pending. `Site filters changed while saving searches` means the policy changed during staging: the batch was not committed and can retry under the new rules. Without any configured site rules, historical searches still match by user and session.

This gates new writes and retries. Existing search rows do not record their page request or site; the importer does not reclassify or delete them retrospectively.

After a database restore, a drop in the newest SQL hit reopens the recorded search hours even if the last committed ingestion cursor is already early enough. The importer saves the reopened hours before writing new hits. If the restored hits table is empty and retained search hours need replay, the normal import first rebuilds visit coverage across the retained 90-day ingestion window under the current filters. A first install still uses the ordinary 31-day bootstrap.

| Last evidence | What it proves |
|---|---|
| Cycle `Failed`, same `FailedDays` repeating, `ConsecutiveFailures` climbing | The cycle stops at the failed day and retries it before any later day, so nothing after it imports. `FailedStage` separates download (App Insights query, permission, throttle) from save (SQL) |
| `AppInsightsDayGivenUp` | After the attempt limit the cycle moves past that day; it stays a gap until fixed |
| Cycle `Degraded` with `Reasons` | Imported with a caveat; not a hard failure |
| `SearchSessionsPending` | A search reached App Insights before its matching visit was in SQL. Other imports continue. The pending checkpoint contains only the UTC ingestion hour and next retry time, never the search or identity. Without Storage, it lasts only for this process. At most eight due hours per pass reread **only searches**, first after 30 minutes and once more when the hour is three days old if needed. If more hours were due at the last normal cursor, the continuous job runs additional search-only passes between polls, one minute apart when healthy. They use the current cycle scope and never advance the cursor. A one-shot does not wait or drain later passes. Completed hours leave the pending list. A separate list of attempted hours, per App Insights resource, lets a **detected database restore** replay SQL inserts that the restore might have undone. Healthy cycles don't reread those searches. Neither list extends source retention or reads beyond the importer's 90-day ingestion lookback. |
| `SearchReplayReadFailed`, `SearchReplayWriteFailed` | A detected restore couldn't read the pending/replay hours, so normal SQL writes are deferred; or a retry couldn't record which hours it might write, so those hours stay pending. Check runtime state storage. A first bootstrap or empty restore can retry a historical search after that run has saved the later timestamp day's visit. A database last confirmed empty is not treated as another restore just because it is still empty. |
| `AppInsightsSearchRetry: ... Final=True` / `SearchRetriesStopped` | `Final=True` means this was the last completed check, not necessarily a loss. `SearchRetriesStopped` means a visit was still missing, a final query returned no source data, or the source hour was too old. Check for the page view and site/user filters. A search alone doesn't identify its site's eligibility; no visit is invented. After an eligible visit exists, `ReadHitsDaysBeforeToday` can reread the **event timestamp day** while the source retains it. A manual backfill leaves the cursor and retry checkpoint alone; `UnmatchedBackfillSearches` means it couldn't match every search. |
| `SearchRetrySourceEmpty`, `SearchRetryFailed`, `SearchNoIngestionTime` | A pending hour returned no searches, a retry threw, or an unmatched event had no source ingestion hour to retry. Check the `AppInsightsSearchRetry` trace for the hour/exception. An empty first result is retried at the final pass. An outage leaves the hour pending for a later normal cursor even if it was due its final check; other due hours may proceed, with a 5–60 minute backoff between failed passes. A missing ingestion time needs a timestamp-day backfill. |
| `SearchRecoveryYielded` / `SearchRecoveryCursorChanged` | A search-only pass stopped for the next scheduled normal import, or the normal cursor it was draining has changed. Its deadline includes refreshing the current user scope, querying App Insights and saving to SQL. It does not advance the cursor; a later pass can safely retry any unfinished hour. |
| `SearchRetryReadFailed` / `SearchRetryWriteFailed` / `AppInsightsCursor: Outcome=WriteFailed` | The normal cursor didn't advance. Check the runtime state store. During a search-only pass, an unreadable or unconfirmed checkpoint is not an empty queue: the continuous job retries after 5 minutes, doubling to at most 60 minutes without delaying the next normal poll. Each attempt checks the committed cursor and reads the pending hours again before saving anything. Replays do not create duplicate searches. |
| `AppInsightsImport` stage skipped with `HostShutdown` | No normal cycle result. Earlier SQL commits can remain: a stop during a later page's metadata or comment enrichment does not reverse a saved search. An interrupted search merge rolls back unless it already committed. A stop while rereading searches does **not** spend the pending hour's retry. The importer saves the remaining hours **before** moving the ingestion cursor. If only the hours were saved, the next run uses them and replays the old cursor, skipping facts already in SQL. If the cursor write also committed, all preceding work was already saved or marked for retry. |
| `CursorReadFailed` / `ReplayStartReadFailed` / `ReplayStartWriteFailed` | The cycle failed before writing to SQL. Check runtime state storage. An unreadable cursor or restore watermark is **not** a first run: importing whole days on that assumption could let a newer SQL hit hide an earlier search. The next cycle retries. For a confirmed bootstrap or database restore, the importer pins the starting times against the previous cursor (`IngestionCursorReplayStart`) before SQL can change them. Advancing the cursor makes that record obsolete. Without Storage, checkpoints do not survive a process restart: use a timestamp-day backfill for older work if needed. |
| `AppInsightsCursor: Outcome=RewoundAfterRestore` | The database lost its newest hits (point-in-time restore, or pointed at an older copy). That cycle re-reads ingestion from a day before `NewestStoredHit` (at most 90 days back); rows already stored are skipped. Expected once after a restore; repeating every cycle means something keeps deleting hits |
| Warning `AppInsightsCursor: could not re-read the newest stored hit after saving (...)` | The cycle's data and cursor are saved; only the restore watermark beside the cursor is older (the value read when the cycle started). Harmless once; repeated, the SQL read of the newest hit is failing and the next restore check compares against a stale value |
| `NoData` every day while the site has traffic | Out-of-scope filter (UserGroupsFilter or URL filters), wrong App Insights resource, or an empty read; the `plan` line's `Range` shows what was asked |
| No cycle event, heartbeat alive, `CurrentStage=AppInsightsImport` for hours | One very long window; compare earlier days' `FetchSeconds` |

```kusto
customEvents
| where timestamp between (startUtc .. endUtc) and name == "AppInsightsDay"
| project timestamp, Day=tostring(customDimensions.Day), Outcome=tostring(customDimensions.Outcome),
          Stage=tostring(customDimensions.FailedStage), Fetch=todouble(customMeasurements.FetchSeconds),
          Save=todouble(customMeasurements.SaveSeconds), PageViews=todouble(customMeasurements.PageViews),
          Events=todouble(customMeasurements.Events), Fails=toint(customMeasurements.ConsecutiveFailures)
| order by timestamp asc
```

```kusto
customEvents
| where timestamp between (startUtc .. endUtc) and name in ("AppInsightsImportCycle", "AppInsightsDayGivenUp")
| project timestamp, name, Outcome=tostring(customDimensions.Outcome), Reasons=tostring(customDimensions.Reasons),
          FailedDays=tostring(customDimensions.FailedDays), ElapsedSeconds=todouble(customMeasurements.ElapsedSeconds)
| order by timestamp asc
```

### 3.8 Agent costs (Copilot Studio credits and Azure cost)

Stages `AgentCosts` and `CopilotCosts`.

- Gate: `Skipping Copilot Studio credit import.`; `Skipping Azure Cost Management import.`; `Skipping {description} - last ran {u}, and the interval is {n}h.`; `Skipping {description} - its last attempt did not succeed, and it is backing off ...`.
- Copilot Studio (Copilot Credit usage reports, #914): `Copilot Studio credits: requested Microsoft's Copilot Credit usage report for {from}..{to}. Reports take minutes to generate ...`; `... the usage report for {from}..{to} is still being generated; it will be checked again after {u}.`; `Copilot Studio credit import: waiting for Microsoft's usage report, next checked after {u}.`; `Copilot Studio credits: read {n} usage report row(s) for {from}..{to} and stored {m} per-agent row(s), replacing what was stored for the {d} day(s) the report has; days it has nothing for keep what was stored.`; `Copilot Studio credits: replaced {n} stored row(s) on the {d} day(s) ...`; Information `... usage report for {from}..{to} had no rows in that window (read {n}), so nothing stored was changed.` (an empty report: nothing is deleted); `Copilot Studio credit entitlement: consumed {x} of ...`; Information `Copilot Studio consumption was not imported: no delegated administrator connection ...` (not configured, expected); Warning `Copilot Studio credits: Microsoft's service protection refused the usage report request (HTTP 429) ...`; Warning `... Copilot Credit usage reports aren't available for this tenant (HTTP 404) ...`; Warning `Copilot Studio credits: downloading or storing the generated usage report failed (...), attempt {n} of 3 ...`; Error `Copilot Studio credit import failed: ...` or `could not start` (`Microsoft could not generate the Copilot Credit usage report ...`, `... was still not ready after 12 hours, so it was abandoned ...`); Error `Copilot Studio credit entitlement read failed`. Builds before #914's fix logged `Copilot Studio per-user credits: read ...` and `resumed an unfinished read` instead; Microsoft has marked those routes deprecated, and where they were tested they refuse every identity with HTTP 403.
- Azure cost: `Azure costs for scope '{scope}': read {n} row(s) for ...`; `... the query matched no rows.`; Error `Azure cost import failed for scope '{scope}': ...`; Warning `Azure Cost Management rejected the configured query ...`; Warning `Azure Cost Management import has failed on every attempt since {u}, so it ...`; Warning `Azure cost import is enabled but no scope is configured, so it did nothing.`
- Delegated connection: Error `Copilot Studio credit import failed: agentCosts.import.reconnectNeeded` means Microsoft no longer accepts the connected administrator's sign-in (HTTP 401, or a token refresh it refused), and reconnecting is the fix. Error `Copilot Studio credit import failed: agentCosts.import.adminRoleRequired` means the sign-in was accepted but the usage reports API answered HTTP 403: the account is not a Global, Power Platform or Dynamics 365 Administrator. Reconnecting the same account will not clear it; the state clears after the next request Microsoft accepts. `agentCosts.import.reportsBusy` (429) and `agentCosts.import.reportsUnavailable` (404) are recorded in `agent_cost_import_log`. `agentCosts.import.routeRefused` comes only from builds before #914's fix: Microsoft refused the deprecated per-user routes, and adding roles or reconnecting doesn't bring them back.
- Recording: Warning `{description} did not fully succeed, so it has NOT been recorded as up to date.`; Warning `{description} was refused, and retrying cannot fix that, so it will wait for the ...`; `Copilot cost preview collection: {Outcome}` - logged at its level (Warning for a failure code) only when the outcome changes, a persisting warning once an hour, and at Debug otherwise (older builds logged every 5-second poll of the cycle pause, about 16,000 lines a day).
- A Power Platform licensing read that answered HTTP 200 with a blank or non-JSON body is a failed read, e.g. Error `Copilot Studio credit entitlement read failed: The Power Platform licensing API answered the {what} request with HTTP 200 and an empty body ...`; older builds took it as an empty page (no consumption, or "no entitlement for this tenant"). A 204 is still an empty page.
- Copilot Credit report downloads returning `partial content (HTTP 206)`, a row with `invalid JSON or repeated fields` or `repeats a JSON field`, or a file that `repeats a CSV column name` fail before replacing any day. The importer retries the same download on its normal schedule and requests a new report after repeated failure. These are failed reads, not evidence of zero consumption; the diagnostics do not include the offending names or values.
- Per-run detail also lands in the `agent_cost_import_log` table and the portal Health page.

Healthy: `read {n} row(s)` lines at the configured interval, no `NOT been recorded`.

| Last evidence | What it proves |
|---|---|
| `... was refused, and retrying cannot fix that` | Permission or configuration (401/403 class); an admin must act, waiting will not help |
| `failed on every attempt since {u}` | Persistent failure for days; read the first Error after `{u}` |
| `matched no rows` | Query returned nothing (scope, filters, period); not a failure by itself |
| `Azure cost import failed ...` with `HTTP 200 ... and an empty body` or `a query result without its 'columns'/'rows'` | Cost Management answered without its rows. Nothing was stored or removed for that scope and a closed month is not marked final; retried next cycle |
| `no delegated administrator connection` | Feature not authorised; expected until an admin connects |
| `skipping ... backing off` repeating | Failure back-off in effect; find the original failure line |

```kusto
traces
| where timestamp between (startUtc .. endUtc)
| where message has_any ("Copilot Studio", "Azure cost", "Azure Cost Management", "Azure costs for scope", "Copilot cost preview")
| project timestamp, severityLevel, message
| order by timestamp asc
```

### 3.9 Migrations and installer upgrade output

Not App Insights: this is `AnalyticsInstaller.exe --initdb` output, which the installer relays line by line (`[child] ...`) and also writes to the Windows application log.

- `Build '{label}' - begin database upgrade.`; `Authenticating to Azure SQL with Microsoft Entra ID (no SQL login in the connection string).`
- Per migration: `[{utc}] MigrationStarting: migration={id} stage=apply.`, then `MigrationOutcome: migration={id} stage=apply outcome=Succeeded elapsedMs={n}.` or `outcome=Failed elapsedMs={n} exceptionType={t} sqlError={n}.` SQL progress: `MigrationSqlProgress: severity={n} sqlError={n}; {text}`. The installer relays `severity=Error` and `outcome=Failed` lines at Error.
- Final: `Database initialised successfully. Everything worked.` Failures: `Initialise database failed with EF. Exception: ...`, `Run custom SQL scripts failed`, `Org URL population check failed`.
- Installer wrapper: `Database initialisation failed: downloaded control-panel app exited with code {n}. Last output: ...`; `Database initialisation completed (exit 0)`. `=== Phase: <name> ===` headers delimit installer phases.
- Blocked process launch: Warning `Downloaded installer launch failed: operation=... exceptionType=... nativeError=...`; Error `Database initialisation did not run because Windows could not launch the downloaded installer.` The remaining tasks continue, and `UpgradeDeployment: stage=complete outcome=Deferred` means the schema still needs upgrading. Deployment cleanup now removes `WEBJOBS_STOPPED` even after failure or cancellation, and `=== Phase: Final WebJobs check ===` checks again before the final install summary. Configuration registration and opening the browser are separate best-effort operations and report their own warnings.
- Downloaded release older than the installer (#814), checked before anything is paused or stopped (#832): Error `UpgradeDeployment: stage=preflight outcome=Refused exceptionType=UnexpectedInstallException; nothing was paused or stopped by this upgrade.`, and the run stops with `FATAL: Unexpected error of type 'UnexpectedInstallException': [UnexpectedInstallException] The control-panel app downloaded for this release is older than this installer, and can only receive the database credentials on its command line, ... so the schema upgrade was not run and nothing was changed in the database.` The same preflight line, followed by `This database uses Microsoft Entra ID authentication, but the control-panel app downloaded for this release has no support for it, ...`, is the refusal of a release without Entra ID SQL support. A release the installer can't classify is not refused; the run logs `NOTE: could not confirm that the downloaded control-panel app reads the database credentials from a file. If the database upgrade fails as soon as it starts, that release is older than this installer: deploy it with the installer from the same release instead.` and goes ahead. The final check still removes a pause setting left by an earlier installer.

| Last evidence | What it proves |
|---|---|
| `MigrationStarting` with no `MigrationOutcome` | Still running (large index builds take a long time) or the process was killed. Migrations are idempotent and resumable, so a re-run converges |
| `outcome=Failed ... sqlError=N` | That migration did not apply and later ones did not run; N names the cause (1205 deadlock, -2 timeout, 207/208 schema) |
| `migration=202612041500001_AddCopilotConversationContent ... outcome=Failed ... sqlError=50000`, and the exception text starts `AddCopilotConversationContent [51150]: NOT finished` | The conversation-content upgrade's step that links the new tables to `dbo.copilot_interactions` and `dbo.copilot_interaction_user_watermarks` did not finish within its 30-second retry budget. The budget is checked only when an attempt fails in a way the step retries (1205, 1222 or 1750), so it doesn't limit how long the step runs. `[51150]` is a marker in the message, not the error number, which is 50000. Read SQL Server's errors that follow it. `Lock request time out period exceeded` (1222, then 1750) or a deadlock (1205) means a running import or a long query (a Power BI refresh, an export) kept a table busy: stop the Office 365 importer WebJob, let long queries finish, then re-run the upgrade. Anything else has another cause to fix first, for example 1785 then 1750, a key that would cause cycles or multiple cascade paths. In each attempt, each of the step's lock requests waits at most a second (none at all for the first 10 seconds); its check for the keys still missing sets no lock time-out of its own (the first check uses the session's, none by default; the checks after a failed attempt wait without limit), so it can wait behind another session's unfinished schema change, such as a second upgrade. Other queries on a table queue behind a request while it waits, and behind the lock once it is granted, until that transaction commits or rolls back (the two keys to `dbo.copilot_interactions` commit before the watermarks key is tried). Nothing was stamped and what it created is kept; the re-run adds whichever link is missing |
| `Database initialised successfully` | Schema current; per-migration `elapsedMs` gives the maintenance-window estimate |
| `outcome=Deferred` after a downloaded-installer launch failure | Schema upgrade did not run, even if content deployment completed. Apply the matching release's manual SQL scripts in migration-id order or upgrade from an approved machine. Cleanup removes the WebJobs pause regardless; importers may fail until schema and binaries match. This is not a successful migration |
| `WebJobsCleanup: outcome=Verified` | A fresh, complete ARM settings list confirmed `WEBJOBS_STOPPED` and the legacy pause marker are absent. An explicitly empty list is valid; a response missing the list is not. This does not prove a WebJob is healthy or the App Service is running |
| `WebJobsCleanup: outcome=Retry attempt=N` | One read-remove-reread of the App Service settings failed, including an incomplete list or verification response; up to three attempts a second apart. Only the final `Verified` or `Failed` line is the outcome |
| `WebJobsCleanup: outcome=Failed` | The final check could not confirm removal. An ARM rejection identifies the failed settings read or update and its HTTP status. For `ScopeLocked`, check inherited resource locks; for `RequestDisallowedByPolicy`, check the policy assignment before retrying. Other service codes and response bodies are not logged. Follow the manual removal instructions in the install summary; do not assume the WebJobs resumed |
| `UpgradeDeployment: stage=resume outcome=Failed` | Removing the upgrade's WebJobs pause right after deployment failed. Not the outcome: the final WebJobs check retries it, so read its `WebJobsCleanup` line. Any earlier `stage=... outcome=Failed` deployment error is still the one to act on |
| `UpgradeDeployment: stage=complete outcome=CleanupFailed` | The deployment stages ran, but the resume above failed. The schema/content result is as the earlier lines say; whether the WebJobs run again is decided by the later `WebJobsCleanup` line |
| WebJobs running after `outcome=Failed`, `Cancelled` or `Deferred`, or after an administrator had paused them | Expected since #911: the installer always removes `WEBJOBS_STOPPED` at the end, whatever the upgrade outcome, and does not restore an earlier manual pause. If the schema did not upgrade, importers may fail until schema and binaries match; pause them again by hand if needed |
| `stage=preflight outcome=Refused` followed by "older than this installer" | The chosen release is older than the installer, so its control-panel app can only take the database credentials on its command line. The run stopped before pausing the WebJobs or stopping the site, and before any database change. Deploy a release at least as new as the installer, or deploy the older release with the installer from that release |
| Portal or importer errors naming a missing column right after a deploy | The upgrade was not applied for that build; the portal Health page shows the pending migration |

### 3.10 Web portal errors (`errorId`)

A remote 500 returns `{ code: "unexpected", errorId: "<guid>" }`. The same value is `customDimensions.ErrorId` on the exception and is in the trace text.

- Error `Unhandled web request error in {context}. [RunId {id}.] ErrorId {guid}. {base exception message}`. The `operation_Id` is the `ErrorId`, unless a Copilot Adoption run owns it (then it is that `RunId`). For Copilot Adoption pages also use events `CopilotAdoptionLifecycle` and `CopilotAdoptionAnalysis` and the decision table in `src/AnalyticsEngine/.github/copilot-instructions.md`.
- A report section, chart or Copilot Adoption warning whose query failed shows the reader a reason and `error reference <guid>`, never the SQL message (`ReportQueryFailure`). The reference is `customDimensions.ErrorId` on the `CopilotAdoptionLifecycle` `QueryFailed` event, or `errorReference=<guid>` in a Warning `WebActivity query failed: key=... reason=... sqlError=... exceptionChain=...`, `Reports query failed: ...` or `TeamsExplorer query failed: ...`. These carry the classification only; the message is deliberately not logged, because SQL Server can quote a data value in it.

| Last evidence | What it proves |
|---|---|
| Exception with `ErrorId` equal to the one quoted | That exact request; read `type`, `SqlErrorNumber`, `HttpStatus` and the stack |
| `QueryFailed` event or `query failed` Warning with the quoted reference | That one degraded section; read `FailureKind`/`reason` and the SQL error number (-2 timeout, 207/208 schema not upgraded, 18456 login) |
| Many distinct ErrorIds with the same `type` and `SqlErrorNumber` | One systemic cause (SQL timeout, schema mismatch), not many bugs |
| No exception for a quoted ErrorId | Telemetry not flushed (host stopping), wrong resource, or the time window is too narrow |

```kusto
let errorId = "00000000-0000-0000-0000-000000000000"; // replace
union exceptions, traces, customEvents
| where timestamp between (startUtc .. endUtc)
| where tostring(customDimensions.ErrorId) == errorId or operation_Id == errorId or message has errorId
| project timestamp, itemType, severityLevel, type, name, message, ErrorId=tostring(customDimensions.ErrorId),
          Sql=tostring(customDimensions.SqlErrorNumber), Http=tostring(customDimensions.HttpStatus),
          FailureKind=tostring(customDimensions.FailureKind), Query=tostring(customDimensions.Query), operation_Id
| order by timestamp asc
```

```kusto
exceptions
| where timestamp between (startUtc .. endUtc)
| summarize n=count(), sampleErrorId=any(tostring(customDimensions.ErrorId))
    by type, Sql=tostring(customDimensions.SqlErrorNumber), Http=tostring(customDimensions.HttpStatus), cloud_RoleName
| order by n desc
```

### 3.11 Copilot interaction history and its Azure AI Language cost

Runs in the Graph import when `ImportJobSettings` -> `CopilotInteractionHistory` is on; cadence-gated (`CopilotInteractionHistoryIntervalHours`, default daily). Prefix **`Copilot interaction history`**. Prompt text and key phrases are never logged.

- Start: `Starting Copilot AI interaction history import...`; Warning `Skipping the Copilot interaction history import: the runtime identity does not hold the AiEnterpriseInteraction.Read.All application permission.` (opt-in permission; expected until granted).
- Scope: `Copilot interaction history: {n} user(s) in scope (narrowed by ...), calling Graph for {d} of them this cycle (cap {c}, least-recently-run first). Cognitive enrichment is enabled|disabled.` The narrowing names `UserGroupsFilter`, `CopilotInteractionHistoryGroupsFilter` and `Microsoft 365 Copilot seat holders only (CopilotInteractionHistoryCopilotLicensedOnly)`.
- Empty scope (Warning, nothing imported this cycle): `No users matched CopilotInteractionHistoryGroupsFilter ('...')`; `No user is in both UserGroupsFilter ('...') and CopilotInteractionHistoryGroupsFilter ('...')`; `CopilotInteractionHistoryCopilotLicensedOnly is on, but {no licence data has been imported yet | none of the tenant's {n} licence type(s) is a Microsoft 365 Copilot seat | no user holds a Microsoft 365 Copilot seat in the imported licence data}, so no user is eligible ...`; `Copilot interaction history: CopilotInteractionHistoryGroupsFilter ('...') can't narrow the import, because it names no group or matches every group, so nobody is imported this cycle. ...` The last one is also the run's `error` in `copilot_interaction_import_log`: the setting holds a value such as `; ;`, `*` or `Pilot;*`. Name the group(s), or clear it (blank = unset) to import everyone `UserGroupsFilter` allows.
- Nobody to call (Information, not a failure; nothing is imported this cycle): `Copilot interaction history: all {n} in-scope user(s) are inside their back-off window, so no interaction history requests were made this cycle.` Every user in scope is inside an active back-off window. A user is backed off for `CopilotInteractionHistoryEmptyUserBackOffHours` (72 by default) after two import runs in a row in which either a complete read of their window found no new interactions (including a read whose interactions were all already stored) or Graph refused that user (a 403/404 or another refusal the importer treats as final: usually no Copilot seat, or no such user). A page-capped read accepted for resumption resets the count, even when every interaction it read was already stored; a retryable failure neither counts towards the two nor resets the count. The message itself proves neither what Graph returned nor anyone's licence status. `Copilot interaction history: none of the user(s) chosen this cycle could still be imported when they were loaded (an account disabled, a Copilot seat removed or a back-off started since they were chosen), so no interaction history requests were made this cycle.` Only on the group path, which is taken when either `UserGroupsFilter` or `CopilotInteractionHistoryGroupsFilter` narrows the import: every user chosen in the first read of the scope was dropped by the second, because in between their account was disabled, they lost their Microsoft 365 Copilot seat (when `CopilotInteractionHistoryCopilotLicensedOnly` is on) or a back-off started. Either way, resolving the scope may already have read group members from Graph. Older builds end the first message `so no Graph calls were made this cycle`.
- Budget (Information): `Copilot interaction history: {n} prompt(s) sent to Azure AI Language reached CopilotInteractionCognitiveMaxPromptsPerCycle ({b}), so the remaining {d} due user(s) are deferred to this import's next run, in about {h} h (CopilotInteractionHistoryIntervalHours), where they go first.` (with the interval set to 0: `…next run, the next cycle (CopilotInteractionHistoryIntervalHours is 0)…`) Its "in about {h} h" assumes the run succeeds: if the run also records an error (the run's `error` in `copilot_interaction_import_log`, with the Warning `Copilot interaction history import did not complete successfully; it will be retried on the next cycle.`), no stamp is written and the next loop runs this import again. That run chooses its users afresh, least-recently-run first, under the same per-cycle user cap and prompt budget, so it can defer users again. Deferred users keep their watermarks; they are not failures. They wait for this import's next eligible run. The cadence gate counts elapsed time from this import's last successful run, not WebJob loops, so that run is normally the first WebJob loop once `CopilotInteractionHistoryIntervalHours` has passed since that success (loops the gate turns away log `Skipping Copilot interaction history import: ran recently ({u} UTC). Next run after {u} UTC …`). It is the next loop instead when the interval is 0, when `ForceGraphMetadataImport=true`, or when the budget-stopped run itself ended with an error, because an unsuccessful run writes no stamp and this import has no failure back-off. A user never imported before who is deferred run after run loses the oldest days of their first window (`CopilotInteractionHistoryMaxDaysBackOnFirstRun` is counted back from the run that reaches them).
- Enrichment failures (Warning, per batch, the import continues): `Copilot interaction {language detection|sentiment analysis|key phrase extraction} failed for {n} prompt(s) (HTTP {s}, code '{c}')` or `... ({ExceptionType})`, then `. Continuing without scores for this batch. The exception message is withheld because it can contain prompt text.`
- All three analyses off: Information `Copilot interaction sentiment, key phrases and language detection are all switched off (...), so no prompt is sent to Azure AI Language.` Statistics still import.
- Page-capped history (Warning): `Copilot interaction history: completed an older part of a page-capped window. The remaining range will resume on the next run.` The initial pages did not establish coverage; an older date range was then read completely, and only it reaches storage. This is partial progress, not proof of full coverage.
- Page-capped history without progress (Warning): `Copilot interaction history: Could not complete an older part of a page-capped window within the page budget. The user's watermark is unchanged.` Even the smaller date-range reads did not finish within their budgets. `Graph returned an interaction outside the older range or without a creation time.` means the response failed the range check instead. The reason is kept in `copilot_interaction_user_watermarks.last_error`; neither case means an empty read or a licence refusal. On earlier builds, `Graph returned undated or out-of-order interactions in a page-capped window; cannot safely resume` was the warning from the ordering check.
- Paging loop (Warning): `Copilot interaction history: Graph linked page {n} of the interaction-history window back to a page it had already returned. The user's watermark is unchanged.` The importer discards the window and retries that user on a later run, even if the loop was detected at the page cap or while reading a smaller range. `copilot_interaction_user_watermarks.last_error` records the reason and page number, not the continuation link or token.
- Every attempted user failed (Warning): `Copilot interaction history failed for every user attempted; will retry next cycle.` The run records an error and does not advance its cadence stamp. A partial failure keeps the normal cadence and each failed user's watermark stays where it was.
- **Finish line (one per run)**: `Copilot interaction history import finished in {s}s: {n} in scope, {n} called, {n} backed off, {n} failed; {n} interaction(s) read, {n} saved, {n} prompt(s) submitted for analysis. Azure AI Language: {n} skipped as trivial, {n} deduplicated, {n} outside the scoring window, {n} unsupported language, {n} estimated text record(s) submitted[; budget reached; {n} due user(s) deferred].` The `Azure AI Language:` part appears only while enrichment is on. `submitted for analysis` counts prompts sent to the service, including any whose call then failed, so it is not the number of scores saved; older builds print `prompt(s) scored` for every prompt with text they sent, before this release's filters existed, so counts either side of the upgrade aren't like for like. The records are counted as each call is made: one per started 1,000 characters per document, per analysis switched on. It is an estimate of what was submitted, not the bill: it includes calls that failed (not usually billed), counts UTF-16 units where the service counts text elements, and can't see a retry the Azure SDK makes after a lost response. The `Azure AI Language:` counters are log-only; the prompt count is also stored, as `copilot_interaction_import_log.cognitive_docs_scored` (the column keeps its old name).

Healthy: one finish line per interval, `0 failed`; `skipped as trivial`, `deduplicated` and `outside the scoring window` are savings, not losses.

| Last evidence | What it proves |
|---|---|
| `budget reached; N due user(s) deferred` every run | A prompt-budget backlog: the budget is smaller than the daily volume of prompts worth scoring, so users wait. Raise `CopilotInteractionCognitiveMaxPromptsPerCycle`, or send fewer prompts: a shorter `CopilotInteractionCognitiveMaxDaysBack`, a higher `CopilotInteractionCognitiveMinWords`, or a narrower scope (`CopilotInteractionHistoryGroupsFilter`, `CopilotInteractionHistoryCopilotLicensedOnly`). `MaxChars` and the analysis switches don't help here: the budget counts prompts, not records. While users are being onboarded the backlog also costs history: a new user's first window is counted back from the run that reaches them, so raise the budget or `CopilotInteractionHistoryMaxDaysBackOnFirstRun`, or add people in batches |
| `estimated text record(s) submitted` higher than expected | Records per prompt: compare with `prompt(s) submitted for analysis` x analyses on. A higher ratio means prompts longer than 1,000 characters (`CopilotInteractionCognitiveMaxChars` raised); lower `MaxChars`, or switch off key phrases (`CopilotInteractionKeyPhrasesEnabled`) or detection (`CopilotInteractionLanguageDetectionEnabled`) to cut the records each prompt costs |
| `unsupported language` rising | Prompts in languages Azure AI Language does not score; they stay unscored by design |
| `outside the scoring window` large on one run | New users' 30-day backfill: statistics imported, only the last `CopilotInteractionCognitiveMaxDaysBack` days scored |
| `CopilotInteractionHistoryCopilotLicensedOnly is on, but ...` | Nobody was imported; the user import's licence data is missing or holds no Copilot seat |
| `CopilotInteractionHistoryGroupsFilter ('...') can't narrow the import` | Nobody was imported: the setting names no group or matches every group. Fix or clear it |
| `failed for N prompt(s) (HTTP 401 ...)` or `(HTTP 403 ...)` on every batch | The Language resource rejects the identity or key; statistics import, scores do not |

```kusto
traces
| where timestamp between (startUtc .. endUtc)
| where message startswith "Copilot interaction" or message startswith "CopilotInteractionHistoryCopilotLicensedOnly"
    or message startswith "No users matched CopilotInteractionHistoryGroupsFilter" or message startswith "No user is in both"
| extend submitted=toint(extract(@"(\d+) prompt\(s\) (?:submitted for analysis|scored)", 1, message)), // older builds said "scored"
         records=tolong(extract(@"(\d+) estimated text record", 1, message)),
         deferred=toint(extract(@"budget reached; (\d+) due user", 1, message)),
         historyFilterCantNarrow=message has "CopilotInteractionHistoryGroupsFilter" and message has "can't narrow the import"
| project timestamp, severityLevel, submitted, records, deferred, historyFilterCantNarrow, message
| order by timestamp asc
```

### 3.12 Copilot conversation content (opt-in full text and summaries)

Stage `ConversationContent` runs every cycle, before the Graph import and outside its gates, whether or not capture is on: it records the capture policy, then deletes expired content and access-audit rows within the expiry budget. The budget is automatic (a tenth of the time since the previous cycle's expiry, 120 s to 3,600 s, 120 s on the first cycle after a restart) unless `ConversationContentExpiryBudgetSeconds` sets a fixed one. Capture itself runs inside the Copilot interaction history import, so its lines appear only on the runs that import does. Prefix **`Copilot conversation content:`**. No line holds message text, a name or a SQL message: a failure is a fixed classification (`not-installed`, `service-role-missing`, `no-content-role`, `capture-off`, `timeout`, `deadlock`, `sql-error`, `unexpected`). A batch cancelled while it runs (a body or summary write at its own time limit, or an expiry batch by the shutdown) can fail as `timeout`, `sql-error` or `unexpected`, depending on when the cancellation lands, so read an `unexpected` near a write's time limit or a shutdown with them, not as an unrelated failure.

- **Maintenance line (one per cycle, the unit of truth)**: `Copilot conversation content: full capture on|off[ since {u}], summaries on|off[ since {u}], retention {n} day(s), access audit kept for ever|{n} day(s); expiry deleted {n} bodies, {n} summaries, {n} gap record(s) and {n} audit row(s) in {s}s of a {b}s automatic|fixed budget[ and stopped at its time budget with more to delete| and stopped because the importer is shutting down, with more to delete][, then content expiry failed ({class})][ and|, then access audit expiry failed ({class})]. Content overdue by {h} h, access audit by {h} h; {n} bodies and {n} summaries not captured[ (last failure {u})].` A Warning when expiry failed or either is overdue by 24 h or more, Information otherwise. The second sentence is missing when the status could not be read.
- Policy not recorded: `... the capture policy could not be recorded and expired content was not deleted this cycle ({class}).`, a Warning when a switch is on (Information when both are off). With `service-role-missing` it adds `Re-run the installer, or ask a DBA to run: ALTER ROLE conversation_content_service ADD MEMBER [<importer identity>];`.
- Settings: Warning `... the setting {name} is not valid and its default is used instead.`; Warning `... switched on in settings, but the database has not been upgraded to a version with the conversation_content schema, or that upgrade has not finished[, so nothing is captured]. Run the database upgrade.` With both switches off, a database without the schema, or with an unfinished upgrade, logs nothing.
- **Capture start (one per interaction history run)**: `Copilot conversation content: keeping the full text of prompts and responses created since {u}|full text is not kept; summarising responses created since {u} (at most {n} a cycle)|responses are not summarised.` Or a Warning saying why nothing is captured this run: `... the content store could not be read ({class}).`; `... the importer's database identity is not a member of conversation_content_service.` (with the `ALTER ROLE` advice); `... full capture is switched on in settings but the database does not record it as on yet ...`; `... response summaries are switched on in settings but the database does not record them as on yet ...`; `... response summaries are switched on, but FoundryResponseSummaryEndpoint or FoundryResponseSummaryDeployment is missing or invalid, so no response is summarised. The prompt-categorisation model is never used instead.`
- **Capture result (one per run, just before `Copilot interaction history import finished`)**: `Copilot conversation content: {n} bodies captured of {n} offered ({x} MB before compression, {y} MB after), {n} failed|full text not kept; summaries: {n} written, {n} with nothing to summarise, {n} refused by the summary model, {n} failed, {n} not attempted (cap {c} a cycle, {s}s budget), {n} created before summaries were last switched on|responses not summarised; {n} chunk(s) ended early at the 64 MB memory cap; read records: {n} people recorded, {n} withheld; messages read again: {n} bodies and {n} summaries restored; {s}s storing, {s}s summarising.[ Last failure: {class}.]` `bodies captured` counts rows the database took. `written`, `with nothing to summarise` and `refused by the summary model` count outcomes before they are stored, so they are not receipts: when a summary write fails, its responses are counted there and again in `{n} failed` (except a write refused because summaries were switched off during the run: see the `refused by the summary model` row), and `1 written` can mean nothing was saved. `Last failure` is the last failure of the kinds the run tracks: a body or summary write (an unprefixed class), a summary model call or the preparation of one response (`summary-{class}`), the read of the summaries switch (`summary-policy-{class}`) and the check of messages read again (`reconcile-{class}`). A gap, read record or pass that could not be recorded, and a chunk whose storing stopped early, have their own lines and don't set it.
- During a run: Warning `... storing this chunk's content stopped early ({class}). Interaction statistics are kept.`; Warning `... a capture gap of {n} item(s) could not be recorded ({class}), so the portal may not show that period as incomplete.`; Information `... full capture was switched off during this cycle, so no more text is kept.`; Information `... response summaries were switched off during this cycle, so no more responses are summarised.` (before a set of model calls) or `... so no more are kept.` (when storing); Warning, once a run, `... could not confirm that response summaries are still switched on ({class}), so no model is called for the responses about to be summarised, and the importer tries to record them as a capture gap. It asks again before summarising any more, in this chunk or a later one.` (`Last failure: summary-policy-{class}`); Warning `... could not check whether {n} message(s) read again have their content ({class}), so this chunk's people are not recorded as read this cycle. Interaction statistics are kept.` (`Last failure: reconcile-{class}`); Warning `... how far {n} people have been read could not be recorded ({class}): the database did not confirm their read records, so no completed pass is recorded this cycle. A later read records only its own window, so searches for them may report this cycle's window as not read unless that read reaches back to where their record ends.` (the write can commit before a dropped connection reports it, so this doesn't prove the records are unchanged); Information `... the database did not record how far some people have been read (it records other switches than this cycle captured with, or a user scope purge may have run while it read them), so no completed pass is recorded this cycle.`; Information, once a run, `... a user scope purge may have run while this cycle was reading, so the database only extended read records that already existed. People without one, or whose record would have to start again, get no record for this cycle's window, and nothing retries it: a later read records only its own window, so until a recorded read covers this one, searches for them can't report it as having no activity. They report it as not read or not imported yet, unless an earlier coverage reason applies, such as capture being off or the content having expired.` (logged after the database answers a chunk's write that asked it only to extend, because a purge couldn't be ruled out for that chunk, even when that write extended no one; a chunk whose reads aren't offered, or whose write fails, doesn't log it, and a later chunk is checked again unless the check has failed this cycle, and is recorded as usual if the marker clears it; see the `read records: ... {n} withheld` row); Warning, once a run, `... could not check whether a user scope purge is running ({exception type}), so for the rest of this cycle read records are only extended, without checking again. The next cycle checks again.` The check reads the purge's marker in Azure Table storage, which says whether a purge is running and when the last one ended; without a Storage connection there is no marker, so only the purge's SQL lock guards. The Warning means the check failed: any exception, or no answer within 30 seconds; the exception type says why. So the Warning can appear without the Information line, and both can appear for the same chunk.
- **Capture pass (at most one per run, just before the capture result)**: only after a run that read everyone in scope, Information `Copilot conversation content: everyone in scope has been read up to messages created before {u}, and the pass is recorded.` or `... the database did not record this pass. It records a pass only when its switches match the ones this cycle captured with, and the pass is the first one recorded or ends later than the one already recorded.`; Warning `... the database did not confirm this completed pass ({class}), so it may or may not have been recorded. The portal's conversation content page shows the latest pass recorded; dates after it may still show as not imported yet until a later pass is recorded.` The portal's page is the authority on which pass is recorded. No line means no pass was confirmed in these logs, not that none was recorded: check the latest pass the portal shows. The "not imported for everyone in scope yet" row below lists causes to check, not a diagnosis. Unless the database recorded a pass, the portal's date for the latest import that read everyone in scope stays where it was.
- Portal: Error `Unhandled web request error in ConversationContent. ErrorId {guid}. Conversation content status|read|read status after the read failed ({class}[, SQL error {n}]).` After a `status` or `read` failure the reader gets a code (`conversationServiceRoleMissing`, `conversationContentNotInstalled`, `conversationContentBusy`, `conversationContentFailed`), never the SQL message. `read status after the read` is the second status check of a search for one person, made once their page has been read: the page is still returned, and that person's read record is taken as absent, so the search reports them as not read (`personNotRead`) unless an earlier coverage reason applies. A portal identity without the service role logs nothing on the first checks (see the `conversationServiceRoleMissing` row). Readers and reasons are in the database's access audit (`conversation_content.read_access_audit`), not in telemetry.

Healthy: one maintenance line per cycle at Information, with no `expiry failed` and `Content overdue by` and `access audit by` near 0 h rather than growing. It reports deletions whenever content or audit rows pass their retention, including after both switches are off, because content kept earlier still ages out. With capture on, also `0 failed` and `not captured` counts that don't grow.

| Last evidence | What it proves |
|---|---|
| `not a member of conversation_content_service` or `({class})` = `service-role-missing` or `no-content-role` | The operation that logged it was refused: the importer's runtime connection doesn't have `conversation_content_service` access. It doesn't prove nothing ran that cycle, since the membership can be removed part-way through: the maintenance line's `expiry deleted` counts and the capture result line's `bodies captured` and `restored` counts are what the database confirmed, so they show what had already succeeded. The capture result line's summary outcome counts (`written`, `with nothing to summarise`, `refused by the summary model`) are counted before the write, so they are not evidence that anything was stored (see the capture result). Usually its identity was never added, because the database was upgraded by hand (File > Upgrade Database Schema or the `.manual.sql`) on an Entra-auth deployment or the installer's role step failed; or the membership was removed later. First check which SQL identity the importer's connection uses, then re-run the installer, or have a DBA run the `ALTER ROLE` line for that identity. An identity that can read the database's tables but has no EXECUTE on `record_capture_state` or `get_content_status` (the installer grants EXECUTE on the whole database; an identity created by hand may have neither that nor a content role) is refused by SQL Server before the procedures run, with error 229: the capture line still says `no-content-role`, with the `ALTER ROLE` advice, but the policy line says `sql-error`, without it. Adding the identity to `conversation_content_service` fixes a missing grant for both, because that role is granted EXECUTE on those two procedures. If the identity is already in the role and either line persists, a DBA checks its effective permissions for an explicit DENY, which overrides the role's grant, and resolves it under their own policy. Other mixes log other lines: an identity in `conversation_content_reader` or `conversation_content_auditor`, which can run `get_content_status`, gets the `not a member of conversation_content_service` line instead of `no-content-role`, and the role fixes that too; one that can't read `dbo.__MigrationHistory` stops there with `sql-error`, which no content role fixes: give it the table access the installer grants (`db_datareader`). `db_datawriter` is not enough |
| `has not been upgraded to a version with the conversation_content schema` | Binaries are newer than the database, or its upgrade stopped part-way (the `[51150]` marker, or a manual script that ended `NOT stamped`). The store counts as installed only once the upgrade is recorded in `__MigrationHistory`; until then the importer records, captures and expires nothing and the portal reads nothing. Run the database upgrade (§3.9) |
| `does not record it as on yet` | The stage, which runs before the import in the same cycle, could not record the switch. Its maintenance line says why, usually `service-role-missing` or `timeout` |
| `stopped at its time budget with more to delete` on many cycles, `Content overdue by` rising | Expiry is behind: the budget is too small for the volume, or blocking. Reads already hide content past retention, so this is storage and log growth, not exposure. With a `fixed` budget, remove `ConversationContentExpiryBudgetSeconds` (automatic) or raise it; with an `automatic` one at 3600s, or a short one because cycles are minutes apart, look for blocking on `conversation_content` |
| Maintenance Warning `content expiry failed (timeout)` or `access audit expiry failed (deadlock)` | That part of expiry failed, and the next cycle resumes it oldest first. Each part has its own failure, so one failing never stops the other. `deadlock` is a batch chosen as a deadlock victim; `timeout` is a batch that ran past its 300 s command timeout, whether waiting for a lock, doing slow work or waiting on I/O, or a connection that timed out. Repeating while the importer isn't stopping usually means blocking on `conversation_content`, a slow or overloaded database, or one that can't be reached in time: before choosing a remedy, check the request's waits in SQL Server while it runs (`sys.dm_exec_requests`, `sys.dm_os_waiting_tasks`) or in Query Store's wait statistics, or whether the connection opened at all. As the importer stops, a batch the shutdown cancels can fail as `timeout`, `sql-error` or `unexpected`, depending on when the cancellation lands, and a part that starts after the shutdown fails too, usually as `timeout`. The clause `and stopped because the importer is shutting down, with more to delete` is not a failure: it appears only when the shutdown was noticed between batches while a part still had more to delete, and the other part's failure can follow it on the same line |
| `{n} failed` bodies, `storing ... stopped early`, `not captured` rising | Partial coverage, judged per kind of content and per period. The maintenance line's `{n} bodies and {n} summaries not captured` are running totals, not coverage for the dates a search asks about: a rise says new gaps were recorded, and only a gap that overlaps the searched period (from its oldest to its newest message) affects that search. `{n} failed` bodies counts every body write that failed, whether or not its gap could then be recorded. The importer tries to record those bodies as a gap in the captured text: a period a recorded gap overlaps shows as incomplete in the portal, never as "no activity". A summary gap makes only the summaries partial, so a period whose text is fully covered can still show as "no activity", beside a warning that some responses have no summary. `storing ... stopped early`, and a gap that could not be recorded, leave messages with neither content nor a gap, so that chunk's reads are withheld (see the `read records: ... {n} withheld` row) and its window isn't reported as "no activity" either. The `stopped early ({class})` Warning says why storing stopped. For `{n} failed` bodies, a body write that failed sets an unprefixed `Last failure` class, read as in the `{n} failed` summaries row below, but `Last failure` keeps only the last failure the run tracks (see the capture result), so a later one can replace it. A crash between saving interactions and storing their bodies leaves no gap record, and so does a run whose capture could not start (`nothing is captured this cycle`) |
| Portal shows recent periods as "not imported for everyone in scope yet", and no `everyone in scope has been read` line | No pass that reaches those dates was confirmed in these logs. A search of everyone in scope uses the latest pass the database had recorded when the search started, which can be one whose answer was lost (the `did not confirm this completed pass` Warning) or one recorded after these logs end: check the latest pass the portal shows. The causes include more people in scope than `CopilotInteractionHistoryMaxUsersPerCycle` (500 by default), people backed off after empty reads, people Graph answered "not available" for (for example no Copilot licence, an access policy that blocks them, or no such user), users deferred by the prompt-scoring budget, a failed or page-capped user, a run that failed (`Copilot interaction history import failed`), capture that didn't start (`nothing is captured this cycle`), anything that withheld read records (`read records: ... {n} withheld` above 0: see that row), a pass the database didn't confirm or didn't take (the capture pass lines above), and an empty scope. Expected in large tenants. Kept content still shows; only the "no activity" answer is held back. A search for one person rests on that person's own read record instead of a pass: it shows the same text when that record ends before those dates, even when a pass reaches them, so check that person's `read_to_utc` in `conversation_content.user_reads`. The maintenance stage never moves this date |
| `read records: ... {n} withheld` above 0 | Those people's chunk let content go without a gap (`storing this chunk's content stopped early`, `a capture gap of {n} item(s) could not be recorded`), the check of messages read again could not be made (`could not check whether {n} message(s) read again have their content`) or reported content the run can't offer again, a switch was turned off during the run, the records could not be stored (`how far {n} people have been read could not be recorded`), or the database took fewer records than it was offered (Information `the database did not record how far some people have been read (it records other switches than this cycle captured with, or a user scope purge may have run while it read them)`), as when its switches no longer match the ones the run captured with, or when a user scope purge may have run during the run (Information `a user scope purge may have run while this cycle was reading`, the Warning `could not check whether a user scope purge is running`, or both; the database also does this by itself while the purge holds its SQL lock, and that alone logs neither line): the database then only extends records that already exist, so it takes none for people without one, or whose record would have to start again. That is deliberate: a purge deletes a person's record before their conversations, and a record started in between would vouch for conversations the purge then deletes. The records the database didn't take stay as they were (after a failed write, the database confirmed nothing either way), and no pass is recorded that run. A search for one of them can then report a person with no record yet as not read (`personNotRead`), and dates after the end of an existing record as not imported yet (`pendingImport`); a later read that is recorded starts the record again if its window begins after the old record's end, and the dates before it then read as "earlier than the importer has read" (`beforeRead`). Depending on the store, the portal's role, the switches and the dates searched, the search can give other reasons instead or as well (`ConversationContentCoverage.Evaluate`). Fix the cause above; nothing to repair |
| Portal search for one person says the importer has not read them (`personNotRead`) | No read record for that person, which on its own doesn't say why: outside the import's scope (`UserGroupsFilter`, `CopilotInteractionHistoryGroupsFilter`, `CopilotInteractionHistoryCopilotLicensedOnly`), no Copilot licence (backed off), not reached yet under the per-cycle cap, purged, read only while capture was off or couldn't start (`nothing is captured this cycle`), or their read withheld (`read records: ... {n} withheld` above 0: see the row above). To tell which, check the import's scope settings, then the capture start and capture result lines of the runs that should have read them |
| `refused by the summary model` high | The summary deployment refused those responses: its content filter blocked the text sent to it or the summary written from it, or the model declined to answer. Loosening the filter doesn't help a model that declines. The count is of refusals, counted before they are stored, not of rows stored. A refusal that is stored isn't retried, so changing the filter or the model later doesn't summarise those responses; there is no backfill. A refusal whose write failed is also counted in `{n} failed`. The importer tries to record it as a gap instead, and a response with a recorded gap isn't retried either; if the gap could not be recorded too, the response is offered again only if the import reads it again and no other summary gap covers it. If summaries were switched off during the run, the refusals in the summary write the database turned away, and in the writes after it, which aren't attempted, are counted but not stored, with no `{n} failed` and no gap; earlier writes were handled as usual: each stored the rows the database still accepted and skipped the rest (such as a response that had aged out, been purged or already had a summary row) with no failure and no gap, and a write that failed was counted in `{n} failed`, with a gap tried, as above. The run logs `response summaries were switched off during this cycle, so no more are kept.`, and from that chunk on, read records are withheld |
| `not attempted (cap ...)` every run | The summary cap or time budget is below the response volume. Or, if the run logged the Warning `could not confirm that response summaries are still switched on ({class})`, the database's summaries switch could not be read before at least one set of summary calls (a chunk's new responses, or the responses of messages it read again; each set asks on its own), so no model was called for that set. That Warning, logged once a run, is the evidence on its own: `Last failure: summary-policy-{class}` appears only when such a read was the last failure the run tracks. Either way the importer tries to record them as a gap, and a response with a recorded gap isn't retried. If the gap could not be recorded either (`a capture gap of {n} item(s) could not be recorded`), the response is offered again only if the import reads it again and no other summary gap covers it; there is no backfill. Raise `ConversationContentSummariesMaxPerCycle` or `ConversationContentSummariesBudgetSeconds`, or fix what the Warning's classification names |
| `{n} failed` summaries | `Last failure` names the last failure the run tracks (see the capture result), which may not be the one behind this count: a later body write, check of messages read again (`reconcile-{class}`) or policy read (`summary-policy-{class}`) replaces it. As a guide: `summary-throttled`, `summary-access-denied`, `summary-service-failure`, `summary-timeout` or `summary-invalid-response` is the summary model call failing (throttling, key or RBAC, network, the deployment); `summary-unexpected` is an unexpected error while preparing or summarising one response, which can be the importer's own processing rather than the endpoint. Unprefixed means a body or summary write to the database failed, not the endpoint: `deadlock` is a write chosen as a deadlock victim; a write still running at its time limit (5 minutes for a batch of bodies, 2 for a batch of summaries), usually because it is blocked on `conversation_content`, is cancelled and can fail as `timeout`, `sql-error` or `unexpected`, depending on when the cancellation lands; `timeout` is also a connection that timed out, and `sql-error` any other SQL Server error; `service-role-missing` is the role, as in the first row; and `unexpected` is otherwise a failure outside SQL Server, such as signing in to it. A failed summary write is counted here as well as in `written`, `with nothing to summarise` or `refused by the summary model`, and can include responses that needed no model call. A failure recorded as a gap isn't retried. If its gap could not be recorded either (`a capture gap of {n} item(s) could not be recorded`), the response is offered again only if the import reads it again and no other summary gap covers it; there is no backfill. A summary failure leaves interaction statistics and bodies as they were |
| `chunk(s) ended early at the 64 MB memory cap` | Large responses filled the chunk's memory budget; the rest of the users carry over. Not a failure; many per run lengthen the import |
| Portal `conversationServiceRoleMissing` (HTTP 412 on a read) | The portal's runtime connection doesn't have `conversation_content_service` access: its identity is in no content role, or only in `conversation_content_reader` or `conversation_content_auditor`, and the portal needs the service role. The status call (`GET api/ConversationContent/status`) never returns this code: it answers HTTP 200 with `ready: false`. When the identity lacks the role from the start, neither the status call nor the read logs anything. Two related lines do: `Conversation content read failed (service-role-missing)`, a read the database refused after the status check passed (for example, the role was removed in between), which also returns this code; and `Conversation content read status after the read failed (no-content-role)`, a search for one person whose second status check was refused, whose page is still returned with that person taken as not read. As for the importer above, check which SQL identity the connection uses, then re-run the installer, or have a DBA add that identity to `conversation_content_service` |

```kusto
traces
| where timestamp between (startUtc .. endUtc)
| where message startswith "Copilot conversation content:" or message startswith "Unhandled web request error in ConversationContent"
| extend overdueH=toint(extract(@"Content overdue by (\d+) h", 1, message)),
         captured=toint(extract(@"(\d+) bodies captured", 1, message)),
         failed=toint(extract(@"MB after\), (\d+) failed", 1, message))
| project timestamp, severityLevel, overdueH, captured, failed, message
| order by timestamp asc
```

## 4. Triage routine

1. Orient (section 2): builds, runs, heartbeat gaps, current stage.
2. List `severityLevel >= 3` rows and `exceptions` grouped by prefix: that is the failing list. Then `severityLevel == 2` by prefix for degraded work.
3. For each failing area, read its decision table and name the *last evidence*.
4. For slowness, run the stage and section duration queries, then the area's timing lines.
5. State what the evidence does **not** show: no telemetry before the window, no heartbeat means no data, per-record warnings are capped.
6. Separate expected gaps (Always-On policy overnight in dev, opt-in permissions not granted, features not configured) from real faults.

A Warning is degraded-but-continuing, so do not report it as an outage. An Error is one failed unit of work. Only Critical means a feature is down. The aggregate line (chunk, crawl, phase, queue, cycle) is the unit of truth, not individual Information lines.
