# Activity API – Import Pipeline Overview

This document describes how the Office 365 audit-log activity import works. It covers
the end-to-end flow, key classes, filtering logic, the staging→merge SQL pattern, and
operational guidance for extending or debugging the pipeline.

---

## Message tracing (opt-in diagnostics)

Operators: the wiki's [Message Tracing](https://github.com/pnp/Microsoft365-Analytics-Insights/wiki/Message%20Tracing)
page is the procedure. This section records how it works.

Message tracing is off by default. Set the App Service app setting `MessageTraceMatch` to one or more
semicolon-separated wildcard patterns to capture matching JSON API responses to Azure Blob storage. `*`
matches any run of characters and `?` matches one character; `*00000000-0000-0000-0000-000000000000*`
captures responses containing that synthetic app id. Patterns are case-insensitive and matched against the
whole response body. Wildcard-only patterns, and patterns with fewer than four literal characters, are refused
so the setting cannot accidentally trace every response.

Settings:

| Setting | Default | Purpose |
|---------|---------|---------|
| `MessageTraceMatch` | empty | Disabled when empty or missing. Remove this setting to turn tracing off. |
| `MessageTraceContainer` | `message-traces` | Private blob container that receives captured responses. |
| `MessageTraceMaxBodyBytes` | `33554432` (32 MB) | Responses larger than this are skipped. |
| `MessageTraceMaxPerHour` | `500` | Per-process cap on saved matching responses; later matches are dropped and counted. |

The captured blob is the response body byte-for-byte, named
`yyyy/MM/dd/HHmmssfff-<source>-<guid>.json`. Metadata records the capture time, HTTP method, request URL
(with secret-looking query parameters stripped), status code, content type and matched pattern. Uploads are
queued to a bounded background worker, so storage failures, full queues and caps are logged and counted but
never abort the import.

Blob authentication uses the solution `Storage` connection string. If that carries an account key or SAS it is
used first; if Azure Storage refuses it with 401/403, or if the connection string has no credentials, the
runtime service principal is used through RBAC. The installer grants that identity Storage Blob Data
Contributor. Azurite/development storage uses the connection string only.

Tracing can store full API responses, including personal data, so importer start-up logs a prominent warning
and emits a degraded Health component while enabled. It observes Management Activity API content fetches,
manual REST calls through the shared confidential-client HTTP handler (Graph, Azure Cost Management,
Power Platform licensing and any other JSON endpoint it reaches) and SDK Graph calls routed through
`GraphServiceClientFactory`. Microsoft 365 usage reports requested as JSON are inspected; CSV downloads are
skipped by the JSON-only content-type gate. Token endpoints, Key Vault, OAuth token bodies and Copilot AI
interaction-history responses are explicitly excluded, so this inspection never stores prompt or response text
from the interaction-history API. Only the opt-in conversation content capture keeps that text, in its own
role-restricted tables (see the [interaction history readme](../Graph/Copilot/InteractionHistory/readme.md)).

Installer upgrades merge unmanaged App Service app settings before writing the replacement settings
collection, so a manually-added `MessageTraceMatch` is preserved by an upgrade.
Remove `MessageTraceMatch` from App Service application settings to stop tracing.

---

## High-Level Flow

```
Office 365 Management Activity API
         │
         ▼
┌─────────────────────────────────────┐
│ ActivitySubscriptionManager         │ ← ensures content-type subscriptions are active
│ ContentMetaDataLoader               │ ← fetches time-chunked summary URLs
│ ActivityReportWebLoader             │ ← downloads full JSON blobs from each URL
└─────────────────────────────────────┘
         │
         ▼  (per JSON array item)
┌─────────────────────────────────────┐
│ AuditLogContentDispatcher.Dispatch  │ ← routes workload → deserialiser + per-workload filter
└─────────────────────────────────────┘
         │
         ▼  AbstractAuditLogContent subclass
┌─────────────────────────────────────┐
│ ActivityReportSqlPersistenceManager │
│  1. _filterConfig.InScope(...)      │ ← SharePoint org-URL whitelist
│  2. _userGroupsCache.IsInFilter(...) │ ← optional user/group filter
│  3. Stage to temp table             │ ← AuditLogTempEntity → ${STAGING_TABLE_ACTIVITY}
│  4. Merge SQL                       │ ← Insert_Activity_from_Staging_Table
│  5. ProcessExtendedProperties(...)  │ ← per-workload metadata (SP metadata, Power Platform, Copilot)
└─────────────────────────────────────┘
```

### Copilot Audit Search backfill

The live import above still owns normal steady-state Copilot audit ingestion. It uses the Office 365
Management Activity API on every importer cycle (`ActivityImporter<T>` via
`ProgramTasks.DownloadActivityData`) and scans the configured `DaysBeforeNowToDownload` window
(`ContentMetaDataLoader.GetScanningTimeChunksFromNow`, default six days in `AppConfig`, and
`WebJob.Office365ActivityImporter/App.Release.config` also sets `DaysBeforeNowToDownload` to 6; a larger value is
capped 10 minutes inside 7 days, because the API refuses a listing that starts further back with `AF20055`). That API only
lists content blobs created after the tenant's subscription for that content type was started, and only
while those blobs remain available (the Management Activity API can list content created up to about
seven days back). A new install, a newly enabled Copilot
import, or an importer outage longer than the available-content retention therefore leaves history that
the live importer can never fetch. Filling that history is the backfill's only purpose; admins should not
run it routinely.

For those gaps an administrator can request an on-demand Microsoft Graph Audit Search backfill from the
portal's Administration > Copilot audit backfill page. It is never automatic. The request is stored in the
`AnalyticsState` Azure Table under the `CopilotAuditBackfill` partition; no audit rows are marked in SQL.
`CopilotAuditBackfillSlicer.RetentionWindow` clamps the requested window to 180 days, matching standard
Audit retention; the code does not currently expose a longer Premium Audit window. The Graph source is
`GraphCopilotAuditSearchSource`, which submits `/security/auditLog/queries` with
`operationFilters=["CopilotInteraction"]`, so the backfill imports Copilot `CopilotInteraction` records
only. It checks the runtime app token for the opt-in `AuditLogsQuery.Read.All` application permission
before submitting a query; that permission is not part of the installer's default consent.
The v1.0 metadata path for these calls is `security` → `auditLog` (`auditCoreRoot`) → `queries`
(`Collection(auditLogQuery)`, contained) → `records` (`Collection(auditLogRecord)`). `auditData` is an
open abstract `auditData` complex type; Copilot's derived `copilotInteractionAuditRecord` fields can
therefore arrive as top-level open properties or under `dynamicProperties`, and the mapper accepts both.

On each Office365ActivityImporter cycle, after the live Activity API content has been saved, the web job
advances the request by a bounded amount (`CopilotAuditBackfillImporter.AdvanceLatestAsync`). Backfill
failures are isolated from the live import: a state-store, Graph or paging failure is logged and retried
without making the activity import look failed. The importer keeps up to `MaxInFlightQueries` (4) Audit
Search queries in flight, polls them inside `MaxCycleBudget` (eight minutes), and tops the pipeline back
up from newest to oldest slices. Records are committed in `MaxRecordsPerCommit` batches of at most 5,000
mapped audit events, never as a whole day in memory; if the cycle budget expires during paging, the slice's
`RecordsNextLink` is saved and the next cycle resumes from it. If Graph rejects a resumed link, the slice
restarts from page one, which is safe because the SQL merge is idempotent and the backfill filters
already-complete Copilot metadata before each commit.

If all Activity API workloads have been switched off, the importer skips the live stage but still checks
the published job in durable state. On its next cycle it records an outstanding cancellation as `cancelled`
(healthy), or closes an uncancelled active job as `failed` with `copilotImportOff`. This is not a missing
Graph permission: the check neither opens an Audit Search client nor reads or writes audit data in SQL.
It does nothing to a finished job, and without shared Storage there is no portal request to check.

Cancelling writes only `Job:<id>:Cancel` for the published job, never a portal copy of its checkpoint.
The importer records the terminal `cancelled` state when it observes the request; work already in flight
can finish first. Each checkpoint renews the job row's 180-day lifetime, so the request has no independent
timeout. If the importer stays offline until the job itself expires, there is nothing to resume. Once
`LatestJob` moves to a new ID, the previous ID's marker is given the normal retention period so a worker
already holding that job can still see it. Table storage reclaims an expired marker on read or purge.
If retirement is interrupted, a leftover marker cannot cancel the new job. A cancellation already saved
in an older job checkpoint is also honoured; a request whose only evidence has expired cannot be recovered.

The submission budget is deliberately lower than Graph's tenant limit. Microsoft documents a baseline of
200 Audit Search query submissions per rolling 24 hours per tenant (shared with Purview, SIEM and other
clients). This importer uses `DailySubmissionBudget` = 100 submissions per rolling 24 hours, leaving half
the baseline capacity for other tooling. A 429 response pauses new submissions until Graph's
`Retry-After` (or at least `MinimumThrottlePause`, 15 minutes), keeps polling already submitted queries,
and does not count as a slice attempt. Other submission failures cost one attempt but stop top-up for that
cycle, so a systemic outage cannot burn every slice's attempts in one run. A 400 Bad Request is treated as
`queryRejected` because it means the request shape is wrong for this tenant/API response.

A failed slice is retried up to `MaxSliceAttempts` (3) submissions across cycles; after that it is
recorded as a gap and the job continues. If Graph reports the non-nullable `isRecordCountLimitExceeded`, the importer
discards the partial result and splits a day into four six-hour slices; a truncated six-hour slice splits
into hours, and a truncated hour into quarter-hours. A quarter-hour that is still truncated keeps the records
it returned - they are imported - and is then recorded as incomplete, and the job continues. Any failed or incomplete
slice makes the final state `completedWithGaps`, which the portal lists by affected day. Only systemic
conditions stop the whole job: missing permission, the Copilot import toggle being off, Graph 401/403,
Graph 400 query rejection, or a succeeded query whose returned `auditData` shape this build cannot
recognise as CopilotInteraction.

The overlap between live import and backfill is harmless, including the recent window where both can see
the same interactions. Each returned `auditData` payload is the
documented Graph object form (a defensive JSON-string form is also accepted), is mapped back through
`AuditLogContentDispatcher` and `CopilotAuditLogContent.FromJson`, and is committed as `Copilot` / record
type 261 through the same `ActivityReportSqlPersistenceManager.CommitAll` path as live Management
Activity API records. The merge SQL already has `NOT EXISTS` guards for base `audit_events` and Copilot
child rows, so duplicates do not create primary-key failures. Before each commit the backfill asks
`SqlCopilotAuditBackfillExistingEventFilter` which of the batch's interactions are already saved completely
(one query per chunk of at most 1,000 ids: a `dbo.copilot_chats` seek plus an index seek on each child table's
`copilot_chat_id`), and drops only those, counting them as `RecordsAlreadyPresent`. Complete means the chat row
and at least one row of every kind the interaction's payload makes the merges write beneath it: accessed
resources, messages, AI models, contexts, plugins and DLP matches (a DLP match also counts when another record
of the same turn holds it, as the DLP merge stores a match once per turn). File and meeting rows are not part of
the check, because whether one is written depends on what Graph resolves. An interaction with its chat row but a
missing kind - what a merge or DLP commit that failed partway leaves - is committed again, and the idempotent
merges write just the missing rows; so does an interaction imported by a build that predates one of those child
tables. An id with a base `audit_events` row but no Copilot metadata is deliberately
re-staged so the normal metadata-recovery path can write the missing child rows. The shared persistence
path applies the same
`UserGroupsFilter`/`UserImportScope` staging gate (so
users removed by the administrator user-scope purge are not reintroduced while the scope remains in
force), `audit_events` de-duplication, Copilot child-table merges, agent/app classification,
accessed-resource rows, Teams meeting rows and optional SharePoint/OneDrive metadata lookups through
`GraphFileMetadataLoader`. Application Insights receives only privacy-safe counts and stable state/error
codes (`CopilotAuditBackfill` custom events and `CopilotAuditBackfill` component `HealthCheck` events),
including mapping-failure counts by stable code; it never sends payloads, UPNs, tenant identifiers, audit
record ids or Graph Audit Search query ids. The shared Graph HTTP client can still log failing request
URLs in its generic retry/error traces, as other Graph imports do; stored job error detail is sanitised to
stable status/error codes rather than URLs or skip tokens. With the 100/day budget, 180 unsplit days take
just under two days of available budget; tenants that split many days into six-hour, hourly or quarter-hour slices take
proportionally longer. Like the live import, the backfill assumes a single active importer instance; there
is no lease or ETag around the job state in this preview.

---

## Key Classes

| Class | Responsibility |
|-------|---------------|
| `ActivityImporter<T>` | Abstract orchestrator: subscribe, fetch summaries, chunk, load full reports, save |
| `ActivityReportWebLoader` | Downloads JSON arrays from Management API content URIs |
| `AuditLogContentDispatcher` | Routes raw `JToken` + workload string to the correct `AbstractAuditLogContent` subclass; applies per-workload operation filters |
| `ActivityReportSqlPersistenceManager` | Applies global filters (org-URLs, user groups), stages into temp table, runs merge SQL, then invokes `ProcessExtendedProperties` per event |
| `PowerPlatformAuditEventManager` | Stages Power Apps / Automate / BI / Copilot Studio rows via `InsertBatch<T>` into workload-specific staging tables; commits via merge SQL scripts |
| `CopilotAuditEventManager` | Same pattern for M365 Copilot events (separate staging tables) |
| `SaveSession` | EF6-backed metadata persistence (SP sites/webs/pages/files, hit lookups) |

---

## Workload Dispatch (`AuditLogContentDispatcher`)

Located at `Loaders/AuditLogContentDispatcher.cs`. Single static `Dispatch()` method.

Each supported workload (`Constants.cs → ActivityImportConstants.WORKLOAD_*`) maps to:
- A deserialization target (e.g. `SharePointAuditLogContent`, `PowerBIAuditLogContent`).
- An optional **operation filter** that drops events before they reach the staging table.

### Supported Workloads

| Workload string | Content class | Filter |
|----------------|---------------|--------|
| `SharePoint` / `OneDrive` | `SharePointAuditLogContent` | Org-URL whitelist (at persistence layer) |
| `Exchange` | `ExchangeAuditLogContent` | None |
| `AzureActiveDirectory` | `AzureADAuditLogContent` | None |
| `MicrosoftStream` | `GeneralAuditLogContent` | None (Stream Classic is retired; its dedicated tables were removed, so records are stored as generic events) |
| `Copilot` | `CopilotAuditLogContent` | None (custom parser from JSON string) |
| `PowerPlatform` (RecordType 256) | → `PowerPlatformAdminActivityRecordContent.ToWorkloadSpecificContent()` | Requires a supported resource identity |
| `PowerApps` (legacy) | `PowerAppsAuditLogContent` | None |
| `MicrosoftFlow` | `PowerAutomateAuditLogContent` | Requires FlowId or usable FlowDetailsUrl |
| `PowerBI` | `PowerBIAuditLogContent` | ViewReport only |
| Copilot Studio authoring record (`BotId` present) | `CopilotStudioAuditLogContent` | Requires BotId |
| `MicrosoftCopilotStudio` (legacy workload route) | `CopilotStudioAuditLogContent` | None |

---

## Unified PowerPlatform Schema (RecordType 256)

Microsoft now delivers most Power Platform audit events under `Workload="PowerPlatform"` with
`RecordType=256`. Data arrives as OpenTelemetry-style key/value pairs inside a `PropertyCollection`
array (and duplicated as a `JsonPropertiesCollection` JSON string), NOT as top-level fields.

### Mapping Flow

```
PowerPlatformAdminActivityRecordContent (raw record)
    │
    ├── .PropertyCollection  (List<NameValuePair>)
    │       ├── powerplatform.analytics.resource.type  → route to subclass
    │       ├── powerplatform.analytics.resource.power_app.id / .display_name
    │       ├── powerplatform.analytics.resource.cloud_flow.id / .display_name
    │       ├── powerplatform.analytics.resource.environment.name / .id
    │       ├── user_agent.original
    │       └── ... (see Constants.cs → PowerPlatformProps)
    │
    └── .ToWorkloadSpecificContent(logger)
            │
            ├── resource.type == "PowerApp"  → PowerAppsAuditLogContent
            ├── resource.type == "CloudFlow" → PowerAutomateAuditLogContent
            └── otherwise → logs "unsupported resource type" and returns null
```

### What's NOT in the Unified Schema
- **AppType** (Canvas/Model-Driven/etc.) – not present in `LaunchPowerApp` events.
- **RecurrenceType** – not present in the current lifecycle/permission schema.
- **Per-run metadata** – Purview does not emit individual flow runs.

These were removed in migration `202605201510051_RemovePowerAppTypesAndFlowRecurrenceTypes`.

---

## Filtering Layers

### 1. Workload Validation / Operation Filters (Dispatcher level)
Applied **before** any staging. Defined in:
- `PowerPlatformAuditLogFilter.ShouldPersistPowerAutomateRecord()` → normalises documented fields and requires a flow identity
- `ActivityImportConstants.PowerBIOps.IsSupported()` → ViewReport only
- `PowerPlatformOps.IsPowerAppShareOp()` → recognises share operation names

### 2. SharePoint Org-URL Whitelist (`AuditFilterConfig.cs`)
Applied per event at the **staging** step of each save batch. `ActivityStagingPass.RunAsync`
(`ActivityAPI/Persistence/`) hands `AuditFilterConfig.InScope` to
`ActivityStagingRules.DecideAndRememberAsync` (`ActivityAPI/Rules/`), which tests the URL after
de-duplication and before the user-groups filter. Both were lifted out of
`ActivityReportSqlPersistenceManager.SaveToSqlAllTheThings` by #373; that method now calls
`ActivityStagingPass` and then runs the metadata pass.
- Non-SharePoint content → always in scope (filter doesn't apply), apart from DLP records (below).
- SharePoint content without ObjectId → out of scope.
- SharePoint content with ObjectId → `OrgUrlConfigs.UrlInScope(SiteUrl, ObjectId)`; out of scope
  when no org URLs are configured.
- DLP.All records detected in SharePoint/OneDrive → the same whitelist, matched on the record's site
  collection (`DlpRecordInScope`); kept when there is no URL or no whitelist to test.

### 3. User Groups Filter
Optional. Checks if the event's `UserId` belongs to configured Azure AD groups.

---

## Staging → Merge SQL Pattern

Most workloads follow this pattern:

1. **Stage**: `InsertBatch<T>` writes rows to a temp table (e.g. `##import_staging_power_app`
   in Release, `debug_import_staging_power_app` in Debug).
2. **Merge**: An embedded `.sql` resource script runs a series of numbered sections:
   - Upsert lookup tables (environments, flows, apps, workspaces, connectors, etc.)
   - Insert event metadata rows linking `audit_events.id` → workload-specific tables
   - Handle idempotency via `NOT EXISTS` / `LEFT JOIN ... WHERE target.id IS NULL`

### SQL Scripts (in `PowerPlatform/SQL/`)
| Script | Purpose |
|--------|---------|
| `insert_power_app_events_from_staging_table.sql` | Power Apps: environments → apps → client types → event_meta |
| `insert_power_app_share_events_from_staging_table.sql` | Power App share permissions |
| `insert_power_automate_events_from_staging_table.sql` | Power Automate: environments → flows → event_meta |
| `insert_power_automate_share_events_from_staging_table.sql` | Flow share permissions |
| `insert_power_bi_events_from_staging_table.sql` | Power BI: workspaces → reports → event_meta |
| `insert_copilot_studio_events_from_staging_table.sql` | Copilot Studio: bots → event_meta |

### SQL Conventions (Important)
- Dedupe lookup-table upserts by the **unique key only** (use `GROUP BY + MAX/MIN` for other
  columns). `SELECT DISTINCT key, name` breaks when name varies for the same key.
- Use the `InsertBatch` row-by-row implementation (project preference – do NOT replace with
  `SqlBulkCopy`).
- Staging table names use `##` prefix (session-scoped temp tables) in Release, `debug_` prefix
  in Debug for easier inspection.

---

## ProcessExtendedProperties (Per-Event Metadata)

After the base audit event is merged into `audit_events`, each `AbstractAuditLogContent`
subclass implements `ProcessExtendedProperties(SaveSession, CommonAuditEvent, ILogger)`:

- **SharePoint**: resolves SP site/web/page/file lookups, hit counts, etc.
- **Power Platform subclasses**: delegates to `PowerPlatformAuditEventManager` which stages
  into its own workload-specific temp tables and runs the corresponding merge SQL.
- **Copilot**: delegates to `CopilotAuditEventManager` similarly.
- **General**: stamps the workload and the raw record JSON onto the `event_meta_general` row.
- **Exchange / Entra ID**: nothing. Their `event_meta_*` rows are written entirely by the merge SQL.
  These used to persist the record's `ExtendedProperties` bag into `audit_event_prop_names` /
  `audit_event_prop_vals` / `audit_event_*_props`; those tables were retired (nothing read them back)
  by the `RetireUnusedAuditYammerStreamTables` migration.

---

## Debugging & Trace

### Trace Dump
Set `AuditTraceConfig.TraceDirectory` (via `--traceAuditDir` CLI param) to dump every raw audit
JSON blob to disk as `audit_trace_{timestamp}_{guid}.json`. Useful for capturing real event
payloads to verify property names.

### Common Issues
| Symptom | Likely Cause |
|---------|-------------|
| "0 imported" but events exist | `SharePointOrgUrlsFilterConfig.InScope` returning false – check `org_urls` table has matching prefixes. Non-SP events must NOT be filtered by this. |
| "skipping record with unsupported resource type ''" | Unified PowerPlatform event with an unknown `powerplatform.analytics.resource.type` value. Add handling to `ToWorkloadSpecificContent`. |
| "Power Automate ... has no flow identity" | The record has neither legacy `FlowId` nor a `FlowDetailsUrl` containing `/flows/{id}`. Non-resource events such as trial licensing are intentionally skipped. |
| Power BI events not saving | Only `ViewReport` is persisted. Other operations (Login, PublishReport, etc.) are intentionally dropped. |
| Duplicate key violations in merge SQL | Typically a staging batch that includes the same natural key with different attribute values. Fix: `GROUP BY natural_key` + `MAX(other_cols)` in the upsert SELECT. |

---

## EF6 Migrations

Located in `Common/Entities/Migrations/`. Key points:

- `Configuration.cs`: `AutomaticMigrationsEnabled = true`. A context migrates on first use only when
  it is created with `autoUpdate: true` (`MigrateDatabaseToLatestVersion`), and the parameterless
  `AnalyticsEntitiesContext()` does that only in DEBUG builds. Release builds use
  `CreateDatabaseIfNotExists`, so the importers and the web app never migrate at runtime: a deployed
  schema is upgraded by `DatabaseUpgrader.CheckDbUpgraded` (the installer's `--initdb` step), or by
  hand with the release's `<migrationid>.manual.sql` scripts.
- Each explicit migration has `.cs` (Up/Down), `.Designer.cs` (metadata), and `.resx`
  (compressed EDMX model snapshot).
- The `.resx` Target value is **gzip + base64 of a UTF-8 BOM + EDMX XML**. When manually
  creating a migration, the EDMX must have `encoding="utf-8"` (not utf-16) and include the
  BOM prefix (`EF BB BF`) before gzipping.
- The `__MigrationHistory` table now has a `CreatedOn` column (EF 6.5.x requirement). If
  running tests on an older LocalDB, you may need:  
  `ALTER TABLE __MigrationHistory ADD CreatedOn DATETIME NOT NULL DEFAULT GETUTCDATE()`

### Finding the latest migration

The migrations are in `Common/Entities/Migrations/`. Their ids start with a timestamp
(`yyyyMMddHHmmssf`), so the latest is the one with the highest id. A new migration's id must sort
after it, and `UrlFullUrlMigrationPipelineTests.LatestId` must be updated to match. The
AnalyticsEngine [copilot instructions](../../.github/copilot-instructions.md) list everything else
a new migration needs, including its `<migrationid>.manual.sql`.

---

## Extending the Pipeline

### Adding a New Workload
1. Define `WORKLOAD_*` constant in `Constants.cs`.
2. Create `*AuditLogContent` class in `Entities/Serialisation/` extending `AbstractAuditLogContent`.
3. Add a branch in `AuditLogContentDispatcher.Dispatch()`.
4. Create staging entity class in the appropriate `StagingClasses.cs`.
5. Create merge SQL in the relevant `SQL/` directory.
6. Wire up in `ProcessExtendedProperties` (either in the content class or via a manager).
7. Add EF entities + DbSets + a new migration if new tables are needed.
8. Add unit tests mirroring `PowerPlatformAuditEventManagerTests` style.

### Adding a New Operation to an Existing Workload
1. Verify the operation carries the required resource identity and metadata fields.
2. Capture and sanitise a JSON sample before adding schema-specific handling.
3. Update the dispatcher validation and staging class if new columns are needed.
4. Update the merge SQL.

---

## Build & Test

From a Developer PowerShell for Visual Studio, in `src/AnalyticsEngine`:

```powershell
# Build
msbuild Tests.UnitTests\Tests.UnitTests.csproj /restore /v:minimal /p:Configuration=Debug

# Run tests (vstest.console)
vstest.console.exe Tests.UnitTests\bin\Debug\Tests.UnitTests.dll `
  /TestCaseFilter:"FullyQualifiedName~PowerPlatformAuditEventManagerTests|FullyQualifiedName~OrgURLsFilter"
```

The SQL tests use the LocalDB database `UnitTestingSPOInsights` on `(localdb)\MSSQLLocalDB`. Its
connection string comes from `Tests.UnitTests/App.Debug.config`, which you copy from
`deploy/Debug Config Files/Unit tests/` before the first build: `App.config` is generated from
`App.Template.config` at build time. The test DB auto-migrates on first use (the DEBUG build sets
`autoUpdate: true`). [CONTRIBUTING](../../../../CONTRIBUTING.md#running-the-tests) covers the
rest: Azurite, and which tests go Inconclusive without credentials.
