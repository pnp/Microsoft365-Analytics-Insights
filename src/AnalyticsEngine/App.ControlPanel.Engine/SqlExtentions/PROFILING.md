# The SQL `profiling` subsystem — contributor guide

> Audience: engineers working on the AnalyticsEngine solution.
> Scope: what the `profiling.*` SQL schema is, how it is installed and run, and what
> every object does. This is a *how-it-works* primer, not an admin/operator guide.

Everything described here lives in **one file**:
`App.ControlPanel.Engine/SqlExtentions/Profiling-03-CreateSchema.sql` (plus the two
Ola-Hallengren maintenance scripts `Profiling-01-CommandExecute.sql` and
`Profiling-02-IndexOptimize.sql`, which create `dbo.CommandExecute` / `dbo.IndexOptimize`).

---

## Copilot correctness contract (#639 / #699)

`profiling.usp_UpsertCopilot` counts turns, not raw audit records: it excludes
`copilot_chat_duplicates` and the `Copilot Studio` maker-test host in both its
per-host and total/file/meeting paths. `Microsoft Teams` maps to Teams and an
unpaired `m365copilot` runtime record maps to Office. Same-host records seconds
apart are **not** sufficient evidence of duplicates; distinct rapid prompts stay
counted. Previously compiled weeks do not change automatically: recompile affected
weeks after repairing source data.

The two legacy templates in `reports\Copilot` use the adjacent SQL sources.
`Update-Templates.py` stamps both the model and any saved Power Query copies;
otherwise **Apply Changes** can restore stale SQL. Their inventory categories
are **Customer-built / Microsoft / Unknown**, independently of billing kind. A
legacy false flag does not establish Microsoft origin. No-agent use is separate
from Unknown origin.
Resources unique to either record of a paired turn remain attributed to the counted
turn; only the same full resource tuple is counted once. Maker testing is excluded.
The credit field is an **audit-derived estimate, not billed consumption**. Missing
historical evidence is blank, not zero, and `Estimate status` exposes the gap.
Refresh/reopen the updated templates; existing user-created reports are not rewritten.

Historical recovery is intentionally limited. `audit_events.event_data` retains
**CopilotEventData only**, not the top-level AgentId/AppIdentity/AgentPlatform.
Retained Messages and resources permit recomputation when the stored identity or
retained platform evidence still establishes billing kind. A bare GUID plus an
inventory flag cannot establish custom-engine billing kind. Old zero-estimate JSON
omitted response counts on its early-return path and is not a substitute for those
Messages. Missing/malformed/oversized retained data and unrecognised kinds remain
unrecovered. No billing-consumption records are changed.
The affected deployment interval is tenant-specific: the blanket-zero defect
starts with that deployment's first affected build (Stable build 1552 onwards)
and ends when Stable build 1852 is deployed. Earlier classification was incomplete
too; a build number alone does not prove an individual interaction is recoverable.

The importer's opt-in `--repair-copilot-history <from UTC ISO-8601> <to UTC ISO-8601>
<private checkpoint file>` mode processes at most 500 stored chats per invocation,
without Graph access, using the configured database. Repeat the same command until
`Scanned=0`. The checkpoint is private operational state, bound to the connection
configuration and half-open UTC window; it contains internal record/user cursor
identifiers, so never publish it or add it to the repository.
CLI preflight requires an existing private directory **outside every Git worktree**;
ignored directories are rejected too, as are paths traversing junctions/symbolic
links. Validation runs before configuration/target access or artifact creation.
Paging follows the existing timestamp/user index and retains all cursor components
even if retention deletes the last processed row. A failure before checkpoint
replacement can be retried safely. After historical writers
finish, make another pass with a **new** checkpoint, because inserts behind a
watermark cannot be guaranteed by any one-pass repair.
Retained payloads over 1 MiB (1,048,576 bytes) are skipped explicitly; a batch buffers
at most 8 MiB (8,388,608 bytes) of UTF-16 retained payload text, not total process
memory. `Unrecoverable` reports invalid/missing/oversized input, including a null
item inside a retained messages, accessed resources, or model details list;
`UnknownKind` reports replayed agent records whose retained evidence cannot price
the agent. These are not successful credit recoveries.

ConversationId can be recovered from retained event data and used by the existing
one-to-one pairing SQL. If neither that field nor retained evidence survives,
ThreadId and nearby timestamps cannot recover the missing conversation: there is
no whole-history pairing claim. The bounded `repair_historical_copilot_evidence.sql`
self-heal fills only recognised NULL origin flags and removes unsupported legacy
reason-2 time-only mappings. It does not delete or relocate chats/resources.
Already-deleted DLP copies are not reconstructed by this repair; original-source
replay is required if those copies are still available.
Historical mode also leaves overlapping multi-candidate pairings untouched:
without a prompt correlation key it cannot prove which runtime resource belongs
to which client prompt. Same-host runtime repeats cannot be distinguished from
rapid real prompts either. Such rows stay counted, so incomplete historical
coverage can still overstate distinct turns; it must not be sold as exact recovery.
Pending or unrecoverable nearby user/conversation facts and unrecognised hosts prevent historical pairing;
an unhydrated page neighbor is not proof of uniqueness. Only pairs touching the
current batch's seeds are considered, keeping both endpoints' potential counterpart
windows inside the bounded neighborhood. Positive legacy credit estimates are
preserved and labelled as legacy audit estimates, not billed consumption.
Repeating the replay CLI does not globally drain the separate origin/reason-2
self-heal: use normal importer cycles or explicitly rerun that bounded SQL repair.
At large-tenant scale, replay is opt-in and bounded, not an automatic whole-history
scan. The automatic repair still searches the agent table, but checks at most one
50,000-mapping primary-key page per invocation and records its progress in SQL.
After a pass it waits one day before starting at the beginning again, so overlap
with an older writer or an insertion behind the cursor does not leave a permanent
gap. `ScannedTurnMappings` and `RestoredTurns` report page work, not whole-table
counts. The repair needs the checkpoint table installed by the
`CheckpointCopilotTurnRepair` migration, which does not rebuild a Copilot index.
Weekly resource attribution adds counted-event index lookups; run historical
replay/recompilation in a maintenance window.

---

## 1. What it is (in one paragraph)

The product imports **raw per-user, per-day Microsoft 365 activity/usage** from the Graph
usage reports and Copilot audit into `dbo.*_user_activity_log` tables (written by EF, see
§4). The `profiling` schema is a **weekly roll-up layer** on top of that raw data: a set of
stored procedures aggregate each ISO week (Mon–Sun) into three wide "weekly" tables that
downstream **business-intelligence dashboards** (Power BI, external to this repo) and the
portal's **Activity analysis** page read. It is
a classic ELT batch: raw daily rows in → weekly aggregates out.

It is deliberately **decoupled** from the importer: it is plain T-SQL, installed as a
schema extension, and driven on a schedule by **Azure Automation runbooks**, not by the WebJob.

---

## 2. How it is installed

- The installer runs **every `*.sql` in `SqlExtentions/`** (they are embedded resources) as
  part of the database upgrade, **after** the EF Code-First migrations, in **alphabetical
  order** — so `Profiling-01` → `02` → `03`. See `SqlExtentions/readme.md` and
  `App.ControlPanel.Engine/Utils/DatabaseUpgrader.cs` (`CheckDbUpgraded`, custom-SQL step).
- The scripts are **idempotent**: each object is guarded with `IF OBJECT_ID(...) IS NULL`
  (create-if-absent for tables) or `DROP ... ; CREATE ...` (procs/views/functions), and
  columns are added with `IF NOT EXISTS (... sys.columns ...)` `ALTER TABLE ADD`. You can
  re-run the whole file safely on an existing database.
- `usp_...` procedures cannot contain `GO`; the installer splits a file on `GO` and executes
  each batch separately (a hack — see the readme). Keep `GO` only as batch separators.

### Legacy cleanup block (the `CLEANUP` section)
The section of `Profiling-03` under the `CLEANUP` / `Remove unused objects` banner, near the top of
the file, **drops** objects from earlier versions of this subsystem that no longer exist:
`usp_GetErrorInfo`, `usp_CompileDaily`, `usp_Version`, `udf_GetLimitDate`, `tvf_ActivitiesBetweenDates`,
`tvf_DuplicatedUsers`, `tvf_Version`, `usp_CompileWeek/Columns/Rows`, and the old
`profiling.Activities` / `profiling.ActivitiesDaily` tables. If you see these names referenced
anywhere, they are **historical** — the current pipeline does not use them.

---

## 3. How it is run (orchestration)

Three PowerShell **Azure Automation runbooks** live in
`WebJob.Office365ActivityImporter/AutomationPS/ProfilingJobs/`. The installer
(`ProfilingScriptsLocateTask` → `RunbookUploadTask`) uploads their bodies straight into the
customer's Automation account as runbook drafts (it deliberately avoids a storage account so
it works with public network access disabled).

| Runbook | What it does | Key call |
|---|---|---|
| **`Weekly.ps1`** | The actual aggregation. Opens SQL, `EXEC [profiling].[usp_CompileWeekly] @WeeksToKeep`, 3-hour command timeout. Non-zero return ⇒ `Write-Error`. | `usp_CompileWeekly` |
| **`Aggregation_Status.ps1`** | Monitoring only. Prints `profiling.*` + `*_activity_log` table row counts and the MIN/MAX dates of the three weekly tables. | 4 `SELECT`s |
| **`Database_Maintenance.ps1`** | `weekly` applies the portal's history policy in batches before maintaining indexes and statistics across the database (`ALL_INDEXES`, `@UpdateStatistics = 'ALL'`, `@TimeLimit = 8700`). `activitylog` is the legacy targeted index-only run for the usage logs. | `dbo.database_maintenance`, `dbo.IndexOptimize` |

`@WeeksToKeep` and the SQL connection come from Automation variables/credentials. The installer schedules `Database_Maintenance` independently of profiling. The history policy in Administration is separate from the compiler's `@WeeksToKeep`; both can limit the weeks available.

---

## 4. Data flow

```mermaid
flowchart LR
  subgraph Graph/Audit import (C#, EF)
    A[Graph usage reports<br/>Copilot audit] -->|AbstractDailyActivityLoader<br/>DbSet.Add / SaveChangesAsync| B
  end
  subgraph dbo (raw, per user per day)
    B[teams/onedrive/outlook/sharepoint/yammer_user_activity_log<br/>teams_user_device_usage_log, platform_user_activity_log,<br/>yammer_device_activity_log, copilot_chats + audit_events]
  end
  subgraph profiling (weekly roll-up, this subsystem)
    B --> C[usp_CompileWeekly<br/>(Azure Automation, weekly)]
    C --> D[usp_CompileActivityWeek]
    C --> E[usp_CompileUsageWeek]
    D -->|usp_Upsert* → #ActivitiesStaging| F[ActivitiesWeekly &#40;long&#41;<br/>ActivitiesWeeklyColumns &#40;wide&#41;]
    E -->|usp_Upsert*Devices/M365Apps → #UsageStaging| G[UsageWeekly &#40;wide, BIT flags&#41;]
  end
  F --> H[External Power BI dashboards]
  G --> H
  F -->|ActivitiesWeeklyColumns + profiling.users,<br/>one statement per period, cached| J[ActivityAnalysisAPIController<br/>portal Activity analysis page]
  F -. freshness only .-> I[ProfilingStatusAPIController<br/>Aggregation_Status.ps1]
  G -. freshness only .-> I
```

**Important:** the raw `dbo.*_user_activity_log` tables are written by **EF**
(`WebJob.Office365ActivityImporter.Engine/Graph/UsageReports/*` →
`AbstractDailyActivityLoader`), **not** by the `usp_Upsert*` procs. The `usp_Upsert*` procs
read those tables; they are internal helpers of the compile pipeline.

**Consumers:**
- **The web app's Activity analysis page** (`Web/Controllers/ActivityAnalysisAPIController.cs`,
  `Common/Entities/ActivityAnalysis/*`) reads the aggregated values: `profiling.ActivitiesWeeklyColumns`
  joined to `profiling.users`, plus `dbo.license_types` / `dbo.user_license_type_lookups` for the
  licence filter. A period is read with **one** `GROUP BY GROUPING SETS ((user_id), (date))` statement
  (which SQL Server evaluates as two passes over the period's rows of the clustered index) into an
  in-memory read model (per-person totals + the population's weekly figures), cached and shared by every
  reader; the weekly series of a filtered set of people is a second query that joins a `#people` temp
  table filled from one JSON parameter. When most people match (a licence most staff hold, "at least one
  Teams call"), that query reads everybody else instead and their figures are taken from the population's,
  so it never reads more than half the period's people. It reads `sys.columns` on every load, so a metric column an older
  install lacks is reported as unavailable rather than failing the query. It **never** reads
  `profiling.ActivitiesWeekly` - the same data one row per user × week × metric, zeros included - and it
  adds no index: the read of each period is cached instead (15 minutes idle, at most two periods, and read
  again once a run of the runbooks has changed the table's first or last week).
- **Freshness only** (MIN/MAX date, row counts): `ProfilingStatusAPIController` (the SPA "Profiling" tab)
  and `Aggregation_Status.ps1`.
- **External BI** (Power BI) reads everything.

---

## 5. Object reference

### Output tables (the product of the subsystem)

| Table | Shape | Grain / PK | Notes |
|---|---|---|---|
| `profiling.ActivitiesWeekly` | **long / EAV** | `(user_id, MetricDate, Metric)` | One row per user × week × metric, `Sum INT`. `Metric VARCHAR(250)`. Indexed on `MetricDate`. |
| `profiling.ActivitiesWeeklyColumns` | **wide** | `(user_id, date)` | ~70 `BIGINT` metric columns (OneDrive/Email/SPO/Teams/Yammer/**Copilot** + per-Copilot-app). Same data as `ActivitiesWeekly`, pivoted. Grown over time via `ALTER TABLE ADD` blocks. |
| `profiling.UsageWeekly` | **wide, boolean** | `(user_id, date)` | ~50 `BIT` "did user use platform X this week" flags (Teams device, Office app×OS, Yammer device) + `Yammer Platform Count TINYINT`. |

`ActivitiesWeekly` and `ActivitiesWeeklyColumns` are two representations of the **same** data
(long vs wide); `UsageWeekly` is a separate boolean "platforms used" fact.

### Views
- `profiling.users` — the users "worth reporting on": enabled, has an Azure AD id, joined to
  their license count. Wraps `dbo.users` + `dbo.user_license_type_lookups`.
- `profiling.user_PostalCodes` — `DISTINCT postalcode` from `profiling.users`.

### Support objects
- `profiling.TraceLogs` (`Id, Datetime, Message`) + `profiling.usp_Trace(@Message, @p1..@p5)` —
  the pipeline's own log. `usp_Trace` uses `FORMATMESSAGE` and inserts one row. This is the
  **only** place compile progress/errors surface (see §6, error handling).
- `profiling.udf_GetMonday(@date)` — returns the Monday of `@date`'s week (week bucketing).
- `ut_*` **table types** (9) — schemas for the local table variables used inside `usp_Upsert*`
  (e.g. `ut_teams_user_activity_log`, `ut_copilot_activities`). Only used internally.

### Stored procedures

**Orchestrator**
- `usp_CompileWeekly(@WeeksToKeep, @All = 0)` — the entry point (called by `Weekly.ps1`):
  1. `@ThisWeeksMonday` = Monday of `GETDATE() - 4 days` (the 4 days allow for M365 report
     latency; the current partial week is never compiled).
  2. `@RetentionDate` = `@ThisWeeksMonday - @WeeksToKeep` weeks.
  3. Resume point `@LastDateInTables` = **MIN** of `MAX(date)` across the three weekly tables
     (so a lagging table pulls the whole run back to re-fill it). `NULL` (or `@All=1`) ⇒ start
     at `@RetentionDate`.
  4. `WHILE @ThisWeeksMonday > @Monday`: `usp_CompileActivityWeek @Monday` then
     `usp_CompileUsageWeek @Monday`, stepping forward 7 days.
  5. **Retention**: `DELETE` rows older than `@RetentionDate` from all three tables.

**Per-week compilers**
- `usp_CompileActivityWeek(@Monday)` — builds a temp `#ActivitiesStaging`, calls the six
  activity upserts (`usp_UpsertTeams/OneDrive/SharePoint/Outlook/Yammer/Copilot`, each
  `@Monday..@Sunday`), then `usp_CompileWeekActivityColumns` and/or `usp_CompileWeekActivityRows`.
  Guarded by `@ColumnsDone`/`@RowsDone` row-existence checks so each target is filled at most once.
- `usp_CompileUsageWeek(@Monday)` — builds `#UsageStaging`, calls the three device/app upserts
  (`usp_UpsertTeamsDevices/M365Apps/YammerDevices`), inserts into `UsageWeekly`. Guarded by a
  `@ColumnsDone` check.
- `usp_CompileWeekActivityColumns(@Monday)` — `INSERT ... SELECT` `#ActivitiesStaging` →
  `ActivitiesWeeklyColumns` (wide → wide).
- `usp_CompileWeekActivityRows(@Monday)` — `UNPIVOT`s `#ActivitiesStaging`'s ~58 metric columns
  into `ActivitiesWeekly` (wide → long), `GROUP BY user_id, Metric`.

**Upserts (staging populators)** — pattern: aggregate the source `dbo.*_activity_log` for
`@StartDate..@EndDate` (`SUM ... GROUP BY user_id`) into a local `ut_*` table variable, then
`UPDATE` matching rows in the staging temp table and `INSERT` the rest.
- Activity: `usp_UpsertTeams`, `usp_UpsertOneDrive`, `usp_UpsertSharePoint`, `usp_UpsertOutlook`,
  `usp_UpsertYammer`, `usp_UpsertCopilot`.
- Usage: `usp_UpsertTeamsDevices`, `usp_UpsertM365Apps`, `usp_UpsertYammerDevices`.

`usp_UpsertCopilot` is the most complex: it `PIVOT`s `dbo.copilot_chats` (joined to
`dbo.audit_events` for the timestamp) by `app_host` into per-app counts, folds
`bizchat + M365App → copilot_m365app` and `appchat + Office → copilot_office`, and separately
counts chats/files/meetings via `dbo.copilot_event_files` / `dbo.copilot_event_meetings`.

---

## 6. Behaviours a contributor must know

- **Week = Monday.** All bucketing is ISO-week via `udf_GetMonday`. Dates stored are the Monday.
- **4-day latency.** `usp_CompileWeekly` never compiles the current week; it stops at the Monday
  of `today-4`.
- **Insert-once, resume-forward.** A week is compiled only if its target table has **no** rows
  for that Monday. `usp_CompileWeekly` resumes from the least-advanced table. There is **no
  update path** — once a week is written it is never recompiled (see critique).
- **Retention** is enforced every run by the `DELETE`s at the end of `usp_CompileWeekly`
  (`@WeeksToKeep` weeks kept).
- **Error handling = trace-and-continue.** Every compile proc wraps its body in
  `BEGIN TRY ... BEGIN CATCH` that writes `ERROR_MESSAGE()` to `profiling.TraceLogs` and
  **does not re-raise**. So a failed week is logged but the run still returns success. The
  Profiling tab / `TraceLogs` are the only place failures show up.
- **Idempotent installer, idempotent compile** (via the row-existence guards). Re-running is safe.
- **Date predicates: watch the column type.** All the `usp_Upsert*` procs take `@StartDate DATE,
  @EndDate DATE` and are called with `@Monday, @Sunday` — an **inclusive** Sunday. Most of them
  read a daily `*_user_activity_log` table whose `"date"` column, although declared `datetime`,
  only ever holds midnight values, so `"date" <= @EndDate` is exact. **`usp_UpsertCopilot` is the
  exception**: it aggregates raw `dbo.audit_events`, whose `time_stamp` carries a real time of day.
  There, `time_stamp <= @EndDate` compares against the Sunday widened to `00:00:00.000` and keeps
  only the first instant of the day — it must use a half-open
  `time_stamp < DATEADD(DAY, 1, @EndDate)` window. This was a live bug (issue #300): every weekly
  Copilot metric under-counted by a full day (~1/7). If you add another proc that filters a
  timestamped table, use the half-open form.

---

## 6a. Recompiling history after an aggregation fix

There is no update path — a week is compiled once and never revisited — so a change to *how* a week
is aggregated does **not** correct weeks already written. Until history is recompiled, a fix shows up
as a step change in the middle of every trend chart.

To recompile, delete the affected weeks and let the next run refill them, or force a full recompile:

```sql
-- Recompile every retained week from scratch (@All = 1 starts from the retention date).
EXEC profiling.usp_CompileWeekly @WeeksToKeep = 53, @All = 1;
```

`@All = 1` only moves the *start* date back; the row-existence guard still skips weeks that already
have rows, so the existing rows must be removed first for the recompile to take effect:

```sql
DELETE FROM profiling.ActivitiesWeekly       WHERE MetricDate >= @FromMonday;
DELETE FROM profiling.ActivitiesWeeklyColumns WHERE "date"    >= @FromMonday;
DELETE FROM profiling.UsageWeekly            WHERE "date"     >= @FromMonday;
```

Recompilation is only as good as the retained raw data: `usp_CompileWeekly` reads
`dbo.audit_events` and the `*_user_activity_log` tables, so weeks whose raw rows have already been
aged out cannot be corrected. Recompile in a maintenance window — it re-aggregates every retained
week in one pass.

---

## 7. How to run / test / observe

- **Run** (prod): the `Weekly` Automation runbook (or `EXEC profiling.usp_CompileWeekly @WeeksToKeep = 53`).
- **Test**: `Tests.UnitTests/ProfilingStoredProcedureTests.cs` seeds raw rows then calls
  `profiling.usp_CompileActivityWeek @monday` and asserts on the weekly tables (needs LocalDB).
- **Observe**:
  - SPA **Profiling tab** → `GET api/ProfilingStatus` (per-table MIN/MAX date, source freshness)
    and `GET api/ProfilingStatus/tracelogs` (paged `TraceLogs`, newest first).
  - `Aggregation_Status.ps1` for table sizes + date coverage.

---

## 8. Gotchas when changing it

- **Adding a metric column touches ~6 places consistently**: the `ALTER TABLE ADD` on
  `ActivitiesWeeklyColumns`, the `#ActivitiesStaging` temp definition, the owning `usp_Upsert*`
  (`ut_*` type + `INSERT`/`UPDATE` lists), the `usp_CompileWeekActivityColumns` insert+select
  lists, and the `usp_CompileWeekActivityRows` `UNPIVOT` list. Miss one and you get a silent
  gap or a swallowed error. There is no single source of truth for the column set.
- **...and the Activity analysis page.** Its metric catalogue
  (`Common/Entities/ActivityAnalysis/ActivityAnalysisMetrics.cs`, stable keys such as `teams.calls`) must
  name exactly the metric columns this script creates - `Catalogue_NamesExactlyTheMetricColumnsTheShippedProfilingScriptCreates`
  fails until it does - and the portal needs the new key's label in English and Spanish
  (`activityAnalysis.metric.<key>`). Never rename a column the catalogue names: older installs keep the old name, and
  the page reports a metric whose column is missing as unavailable.
- **New Copilot `app_host` values** must be added to the `PIVOT` list in `usp_UpsertCopilot`
  *and* the corresponding column plumbing above — unmapped hosts are silently dropped.
- Keep everything `nvarchar`-safe and don't reintroduce `GO` inside a procedure body.
- The `usp_Upsert*` procs reference the caller's temp table (`#ActivitiesStaging` /
  `#UsageStaging`) by name — they only work when executed inside the matching `usp_Compile*Week`.
