# Tests.FakeDataGen

Console host that produces real-looking test data for the Microsoft 365 Analytics
Insights database, and also stress-tests the import + SQL commit code paths.

The two capabilities share user/license/lookup seeding so generated data and
stress runs land in the same shape and can be re-run side-by-side.

## Usage

For a rounded demo rather than an importer stress test:

```
Tests.FakeDataGen.exe demo --database ContosoDemo_Example
Tests.FakeDataGen.exe demo --help
```

This non-interactive command creates a **new LocalDB-only** target, applies the
existing schema, and generates current overlapping licence assignments, daily
workload coverage (including explicit zero rows), Copilot adoption and synthetic
per-user Copilot usage snapshots (daily D28 and Sunday D7), prompt/response pairs
with default prompt categories, SharePoint/web facts, detailed
Teams activity, sent email, Power Platform activity, billed Copilot Studio credits and
daily Azure agent spend, preview Copilot credit balance history, and complete-week Power BI
profiles. Actual Power BI report
views are separate from these profiling tables. It never reads a configured production
connection.
Exact completed reruns are read-only no-ops; other existing targets are refused.
`--preview` runs the same generator without SQL. Fix `--as-of` and `--seed` for
reproducibility. `--help` lists all flags and the deliberately unsupported datasets.
The full demo and `--areas copilot-history` assign synthetic prompts across the default
taxonomy, including directing and supervising modes, without calling a model or enabling
live classification. The category report still requires ten distinct people per group;
small populations or narrow filters can legitimately be empty. Use a new database name
after rebuilding: older completed demos are not backfilled by an exact rerun.

### Full synthetic prompts, responses and summaries

Format `contoso-demo-v7` adds independent `--full-content` and
`--response-summaries` switches to `demo` and `append`. Both default to off,
preserving metadata-only generation. Select `copilot-history` (or `all`) and
enable either or both:

```text
Tests.FakeDataGen.exe demo --database ContosoDemo_Conversations --areas copilot-history --full-content --response-summaries
Tests.FakeDataGen.exe demo --preview --areas copilot-history --response-summaries
Tests.FakeDataGen.exe append "<test-database-connection-string>" --areas copilot-history --full-content --response-summaries --confirm-existing
```

The full-demo and Copilot interaction history menus always ask for both
switches, whether or not the data set is customised. They default to yes for a
new database, so pressing Enter gives the Copilot conversations page something to
show, and to no for an append, which needs an existing capture policy. The
legacy interaction-history menu also asks separately.
Everything is fictional Contoso content, generated locally without Graph,
Azure AI Language, a summary model or any external call.

Full content includes compressed text, HTML, inline Adaptive Cards and
reference-only attachments. Each thread uses a fictional Contoso workstream,
including Unicode document titles. Prompts span the default categories, from
quick lookups to delegated research, with replies and summaries that share the
same decisions, figures and actions. Summary fixtures include successful
summaries, nothing-to-summarise and model-refusal outcomes. The
fixtures populate the existing governed `conversation_content` store and
per-user coverage, so the portal's audited reader, filters and exports can use
them without bypassing read permissions. A viewer needs
`Portal.ConversationContent`, and identifying people additionally needs
`Portal.SeePII`; a portal with `EnforcePortalRoles=false` grants both to every
signed-in user. No roles or SQL grants are added.

Historical synthetic seeding requires `dbo` and deliberately writes historical
fixtures rather than calling live capture procedures, which reject messages
from before opt-in. A new demo records its synthetic capture policy, 3,650-day
retention (so fixed historical examples remain readable) and complete-window
coverage. This is demo policy, not a recommendation for live data. The legacy
generator creates policy only when absent and never claims a tenant-wide
completed capture pass. An append requires policy to exist already and leaves
its switches, retention and tenant-wide coverage unchanged. Existing policy can
therefore limit which historical fixtures the reader exposes.

No live importer switches are enabled. Keep demo databases separate from live
imports. Generate a new database for v7 or for a different content mode; a
completed older demo is never backfilled by rerunning it.

Since format `contoso-demo-v6` the Copilot interaction history is persona-driven, so the
per-person view of the Copilot spend report has something to say:

- **Categories** follow the person's department, the app the prompt was typed in and the agent
  answering (Finance mostly *analysis*, Legal *document editing*, Engineering and IT *delegated
  problem solving*), with about 4% *other*.
- **Key phrases**: every analysed prompt has 1-3 distinct phrases in `copilot_interaction_keywords`,
  drawn from department vocabularies that include Greek phrases. Unanalysed prompts and Copilot's
  responses have none, as with Azure AI Language.
- **Prompt shape**: word counts, attachments, links and mentions follow the category and the app.
- **Files and sites**: Copilot reads department documents, mail, Teams posts and sites
  (`copilot_event_accessed_resources`), including Greek file names and external web pages.
- **Credit estimates**: `copilot_chats` carries the importer's own audit credit estimate, computed
  by `CopilotCreditEstimation`. It is positive on the four custom-engine Copilot Studio agents and
  averages close to what each agent is billed per turn. It is 0 on Cowork and plain Copilot turns.
  Plain Copilot turns have no JSON, to keep a million-user database small.

A database generated in v5 or earlier has none of this. Generate a new one.

The operator guide lives in the wiki: [Copilot Adoption Design Notes, section 8 (Demo and test data)](https://github.com/pnp/Microsoft365-Analytics-Insights/wiki/Copilot-Adoption-Design-Notes#8-demo-and-test-data).

### Rebuilding a demo database: `--recreate`

```
Tests.FakeDataGen.exe demo --database ContosoDemo_Nightly --recreate
Tests.FakeDataGen.exe demo --connection-string "<ContosoDemo_ database connection string>" --recreate
```

`--recreate` drops the target and builds it again from scratch, instead of refusing an existing one.
It exists for a demo that must stay current - the
[Container Apps demo](../../../infra/ContainerAppsDemo/README.md) runs it every night - so the data's
end date keeps moving forward with the calendar.

- A **LocalDB** target (`--database`) is dropped and re-created.
- A **`--connection-string`** target - any SQL Server or Azure SQL database - is emptied in place:
  every table, view, procedure, function, type and schema, the EF migration history included, and
  then rebuilt through the migrations exactly like a new database. The database itself, its users,
  roles and settings stay, so an Azure SQL database keeps its SKU (the free serverless offer and its
  auto-pause), its firewall and the Entra identities that sign in to it. It must already exist, and a
  connection-string target always needs `--recreate`.

The safety rules do not relax. The database must be named `ContosoDemo_*`, and it is only reset when
it carries this generator's synthetic-demo marker - any version, so a run that failed half-way can be
rebuilt - or holds no objects at all. A database with content and no marker is refused unchanged,
whatever its name. A failed `--recreate` leaves a marked target that the same command rebuilds.

An auto-paused Azure SQL serverless database is given up to five minutes to resume on the first
connection.

The same demo is the **first option on the interactive menu**, so it can be run
without knowing any of the flags - see
[Full synthetic demo](#full-synthetic-demo-contoso) below.

Each major area also has a menu entry offering a new database or additive
generation into an existing **test/demo** database. Supply the existing connection
when starting the menu:

```
Tests.FakeDataGen.exe "<SQL Connection String>"
```

The connection string is optional. Options that need SQL will refuse to run
without one; stress tests that work in-memory still run. The synthetic demo
option never uses it - it always creates its own new LocalDB database. The
individual-area entries default to a new target and require explicit confirmation
before appending to an existing one.

The first time a **legacy generator or database-backed stress test** runs, the
host invokes `App.ControlPanel.Engine.DatabaseUpgrader.CheckDbUpgraded` against
the supplied connection string. This applies the Entity Framework migrations
and the custom SQL scripts under
`App.ControlPanel.Engine/SqlExtentions/` (including the profiling schema and
stored procedures) so generators and stress tests never run against a stale
schema. The upgrade is performed once per process; the in-memory
`ActivityAPIStressTest` skips it because it does not touch SQL.

The new existing-database path does **not** run that upgrader: it checks the
schema before inserting, preserves existing users, remaps generated IDs and adds
a separate synthetic population on each run. No deletes, resets or automatic
cleanup are performed; committed batches remain after an interrupted append.

The menu has three sections: **Data Generation** (full demo followed by each
activity area, existing or new DB), **Legacy Generators**, and **Stress Tests**.
Area keys and display labels come from `DemoAreas.Catalogue`, which also drives
the command-line selector:

```text
Tests.FakeDataGen.exe demo --database ContosoDemo_Teams --areas teams
Tests.FakeDataGen.exe demo --database ContosoDemo_PowerPlatform --areas powerapps,powerautomate,powerbi,copilot-studio
Tests.FakeDataGen.exe append "<test-database-connection-string>" --areas powerbi --confirm-existing
```

`--areas all` is the default. Other keys are `directory`, `copilot`,
`copilot-history`, `copilot-credits`, `outlook`, `sent-email`, `sharepoint`, `web`, `onedrive`,
`engage`, `office` and `dlp`. `copilot-history` is Copilot *prompt* history (interaction
history); `copilot-credits` is the preview Copilot *credit balance* history the Copilot
investment report reads - see [Copilot credit history](#copilot-credit-history-preview).
DLP includes prerequisite Copilot audit interactions
and preserves the blocked-versus-audit-only policy scenarios. Shared users/licences and dependent dimensions accompany
individual areas. Appends skip tenant-wide Copilot count snapshots, agent costs
(Copilot Studio credits, the capacity snapshot and Azure agent spend), the preview
credit balance history (its sweeps, balances, policies and tenant balances are
tenant-wide snapshots) and global
profile compilation rather than publishing partial-population totals as tenant
data. Use a full new demo for a self-contained profiled database.

## Folder layout

```
Tests.FakeDataGen/
├── Program.cs                # menu + dispatcher
├── App.config                # EF + Azure binding redirects
├── Copilot/                  # Copilot audit, chat, resource and adoption-scenario generators
│   └── SQL/                  # refusal-only compatibility stub for the retired shaper
├── Dlp/                      # DLP activity generator
├── Office365/                # O365 audit activity generator
├── Seeding/
│   └── UserMetadataSeeder.cs # user / license / lookup seeding for the legacy generators
└── StressTests/
    ├── BaseStressTest.cs
    ├── StressTestResult.cs
    ├── MemoryMonitor.cs
    ├── ActivityAPIStressTest.cs
    ├── CopilotStressTest.cs
    ├── PowerPlatformStressTest.cs
    ├── UserActivityStressTest.cs
    └── FakeLoaders/          # fakes only used by stress tests

Tests.FakeDataGen.Shared/     # library used by this console and by Tests.UnitTests
├── Copilot/                  # adoption personas, interaction history, Copilot users and licences
├── Demo/                     # safe single-command + menu generator, calendar, plan and bounded SQL sink
├── Generation/               # shared synthetic activity helpers
└── Seeding/
    └── SeedDataCatalogue.cs  # shared user / license / lookup seed data
```

The demo generator and the data it shares with the legacy generators live in
`Tests.FakeDataGen.Shared`, which this console and `Tests.UnitTests` both reference, so each of
those types is compiled into one assembly. They keep their `Tests.FakeDataGen.*` namespaces, and
the library makes its internals visible to both projects.

`SeedDataCatalogue` is intentionally shared: legacy generators and stress tests call
`UserMetadataSeeder`, which seeds from it; the new `demo` command uses the same `SeedDataCatalogue`
through its new-target bounded sink or additive, identity-remapping existing-target sink. Users are made as
realistic as a live tenant: `SeedDataCatalogue` assigns each user a coherent geo
locale (country / state / city / office / usage location / postal code all agree,
across 21 countries incl. non-Latin values), a job title that fits its department,
a company, a realistic account-enabled state, a UPN on one of several tenant
domains, and a manager in their own company.

## Data generation

### Full synthetic demo (Contoso)

Menu option 1 is the interactive front end for the `demo` command. It asks for
the values the flags carry - preview or a new database name, then optionally
population size, SKU count, history length, end date, seed, Copilot licence
percentage, activity mix, weekly profile compilation, SQL batch size and a JSON
summary path, then always full conversation content and response summaries.
Every other question that shapes the data offers the command line's own
default. The menu invents two defaults: the timestamped target name, because
the command line has no default target, and yes to both content questions,
because the Copilot conversations page is empty without them while the command
line keeps them opt-in. Pressing Enter through the prompts therefore produces
the documented `demo` data set plus synthetic conversations; answer no to both
content questions to get exactly the command line's defaults.

Before it starts, it prints a summary and the **equivalent command line**, which
records exactly what was chosen:

```
Equivalent command line: Tests.FakeDataGen.exe demo --database ContosoDemo_20260901_134530
  --as-of 2026-09-01 --users 1000 --skus 50 --days 180 --seed 42 --copilot-percent 60
  --mix 30,35,20,8,7 --batch-size 250 --full-content --response-summaries
```

`--as-of` is always emitted explicitly, so the line still describes the same
window on a later day. To generate another copy from it, give `--database` (and
`--output`, if one was chosen) new names: a completed target is a read-only
no-op and an existing summary file is never overwritten. The default target name
is timestamped because the menu never resets a target (only the command line's
`--recreate` does).

The menu option only chooses flag values: `DemoCommand` still parses and
validates them, so the LocalDB-only rule, the `ContosoDemo_` name restriction,
the refusal of unmarked or changed targets and the read-only no-op on an
identical rerun apply exactly as they do on the command line. It ignores the
connection string the tool was started with.

#### Viewing it in the portal

A finished run prints the two settings a web application needs:

```
  connectionStrings   SPOInsightsEntities = Server=(localdb)\MSSQLLocalDB;Database=ContosoDemo_X;Integrated Security=True
  appSettings         ImportJobSettings = GraphUsersMetadata=True;GraphUsageReports=True;GraphCopilotUsageReports=True;Copilot=True;CopilotInteractionHistory=True;ActivityLog=True;WebTraffic=True;Calls=True;GraphTeams=True;SentEmails=True;ImportPowerPlatform=True;ImportDlp=True;CopilotStudioCredits=True;AzureCostManagement=True;CopilotCostManagement=True
  appSettings         CopilotCostConnectionEnabled = true
```

**The portal decides which workloads it can measure from `ImportJobSettings`, not
from the rows in the database**, and every one of those flags is opt-in with a
default of `false`. Without `GraphCopilotUsageReports=True` the Licence
assignments report renders Copilot as *"Not measured"* for every user even though
the database is full of Copilot activity: the Copilot audit and interaction
sources are positive evidence only and never produce activity bands. The Agent
costs page does the same thing more visibly - it leads with *"Neither agent cost
import is switched on"* until `CopilotStudioCredits` and `AzureCostManagement`
are set, however much billing data the database holds. No generated data can
change either, so the generator prints the setting instead.

It then runs the Licence assignments report's **own coverage query** against the
finished database and prints what the portal will be able to measure:

```
Default reporting period 2026-08-03 to 2026-08-30, licence "Contoso Demo Workplace" (40 users):
  teams      available        40 measured, 0 unknown
  ...
  copilot    available        24 measured, 16 unknown
```

Copilot unknowns are expected and correct: the official per-user report covers
Copilot-licensed users only. *Every* user unknown is the symptom to look for.

- Starting with `contoso-demo-v8`, the `copilot` area (included by default)
  produces a **7-day reading** for each Sunday in the reported dates, through
  the existing three-day settlement cutoff. Like the live importer, it dates
  the reading on Sunday and counts only that Monday–Sunday week's prompts and
  active days. Licensed users with no use still get a zero reading.
- Licence activity prefers complete weekly coverage: the default 28-day
  range uses four Sunday readings. If weekly coverage is incomplete, the
  report can still use a single D28 snapshot when it matches the selected
  range exactly. Copilot Adoption still uses D28, not D7.
- The existing 28 hidden days before the demo window warm both sets of
  counters, so the first Sunday reading and the first D28 snapshot have
  their full history even in a short demo. No snapshots are dated before the
  reported window. Use a new database name to see the weekly readings:
  existing completed demos are not backfilled.

#### Agent costs

The demo fills all four agent-cost tables, so the **Agent costs** page has
figures on every panel: billed Copilot Studio credits per agent
(`copilot_studio_credit_daily`), the same spend per person
(`copilot_studio_credit_user_daily`), a daily Copilot Credits entitlement
snapshot (`copilot_studio_credit_capacity`), daily Azure spend
(`azure_cost_daily`) and a clean run per import in `agent_cost_import_log`.

Things worth knowing about that data:

- **The credits are derived from the demo's own agent traffic**, so the agent the
  Copilot Adoption report shows as busiest is also the one the cost report shows
  as most expensive. A population that never uses an agent gets no credits, no
  per-user rows and no capacity snapshot - nothing is invented.
- **Azure spend is the deliberate exception.** A deployed AI Search index or App
  Service plan is billed whether or not anybody talks to the agent, so its fixed
  meters are charged every day and only the token meters follow usage. The last
  few days are flagged `is_estimated`, as an open Azure billing period is.
- **The per-agent and per-user totals do not reconcile exactly**, which is the
  honest shape: Microsoft reports them through different endpoints and neither is
  a breakdown of the other. The page says so too.
- The feature names cover all three harness classifications, including one the
  classifier deliberately does not recognise, so the "unclassified harness"
  figure is exercised rather than permanently zero. One synthetic person has left
  the directory, so the unresolved-user path is exercised as well.
- The credit rates and Azure meter prices are **illustrative, not Microsoft's
  price list**. They only need to be plausible and stable for the relative
  figures on the page to make sense.
- `agent_cost_import_log` rows are written even when there was nothing to
  import. That is what lets the report tell *"the import has never run"* apart
  from *"the import ran, succeeded, and this tenant has no Copilot Studio
  agents"* - two states that otherwise both render as zero.

#### Copilot credit history (preview)

The `copilot-credits` area (part of `all`) fills the preview credit collector's own
`copilot_cost_*` tables exactly as the collector leaves them, so the **Copilot
investment** report (`#/insights/copilot-investment`), the **Copilot spend** report
(`#/insights/copilot-spend`) and the Copilot credit history connection page have data. It is generated after the Copilot activity, from the same
synthetic people and IDs:

- **One sweep a day of every directory object**, each person's latest reading per
  service, the spending policies and tenant balances that sweep read, and the archived
  publication behind every reading. History is bounded: at most 92 days, fewer for a
  large population so the observation count stays near 1.5 million.
- **Balances, not a daily bill.** A reading is what the source reports a person has
  consumed in its current period; here that resets on the first of each month, so
  balances climb through the month and drop to zero on the 1st. As on a live tenant,
  `source_month` is NULL and `period_status` is `unverified`: the report never adds
  successive readings together or infers a daily cost from them.
- **Spend follows each person's own Copilot activity**, with deliberate
  counter-examples so more spend is not read as more value: lightly evidenced licensed
  users whose scheduled agent spends heavily on days they never open Copilot,
  well-evidenced agent power users, people without a Microsoft 365 Copilot licence paying for metered agents,
  heavy users who hit a pooled per-user limit, and disabled accounts that are refused.
- **Imperfect, like a real sweep:** a few days have no sweep (absent, not zero), a
  throttled day misses part of the directory, a degraded day leaves readings partial
  with an unevaluated category, a few readings are corrected later the same day (both
  publications archived), some readings lag a day, a recently enabled service reports a
  unit this build does not know, and a handful of directory accounts the user import
  never picked up carry balances that match no imported person.
- Three policies (one unlimited pilot, one disabled with a Greek name) and two tenant
  balances (prepaid and pay-as-you-go). Service IDs, policy names, limits and pools are
  **illustrative synthetic values**, not Microsoft's catalogue or prices.

The Copilot Studio ledger above and these preview balances are separate sources; the
report shows them side by side and never adds them together. The report starts with
**no prices or productivity assumptions**: until an administrator sets them under
**Administration > Copilot investment assumptions** (which needs the `Storage`
connection string, e.g. `UseDevelopmentStorage=true` with Azurite), it shows the
evidence and withholds every money figure. Any reader can try figures for themselves
with **What-if** without saving them. To view it, the web application needs
`CopilotCostManagement=True` in `ImportJobSettings` and the separate app setting
`CopilotCostConnectionEnabled = true`, both printed by the demo; otherwise the balances
are labelled as retained history from a switched-off collector. Never connect a real
Graph reader to a demo web application.

### Copilot activity

`CopilotActivityGenerator` inserts:

- License types (Copilot, E5, E3, Business Premium, Exchange Online) if missing.
- Test users with coherent, realistic metadata (country / state / city / office /
  usage location / postal code, department + fitting job title, company, account
  state) spread across several email domains and a manager hierarchy, plus license
  assignments (configurable Copilot percentage).
- Copilot chat events (configurable count) tagged with a mix of standard and
  custom agents, plus the matching `audit_events` + meeting / file metadata
  rows when applicable.

The generator confirms before writing if the target database already has data.

### O365 audit activity

`Office365ActivityGenerator` inserts a realistic weighted mix of:

- SharePoint and OneDrive file activity with reusable sites, webs, URLs, file
  metadata, and Unicode paths.
- Exchange mailbox activity with synthetic client, IP, and logon properties.
- Microsoft Entra ID sign-in and directory activity with authentication and
  result properties.
- Matching `audit_events` rows, operations, users, licenses, and workload-specific
  metadata rows.
- Daily SharePoint, OneDrive, Outlook, and Teams usage-report source rows so
  `[profiling].[usp_CompileWeekly]` produces non-zero weekly metrics from the
  generated activity. Entra ID does not have an `ActivitiesWeekly` metric.

Activity is spread across a configurable date window, weighted toward weekdays
and business hours, and saved in bounded batches so large runs do not retain the
entire generated data set in the EF change tracker.

`usp_CompileActivityWeek` deliberately skips weeks already present in
`profiling.ActivitiesWeekly` and `profiling.ActivitiesWeeklyColumns`. Generate
the source data before compiling, or clear/rebuild previously compiled fake-data
weeks before re-running the weekly procedure.

### Copilot prompt history (AI interaction history)

`CopilotInteractionHistoryGenerator` fills the per-turn interaction-history tables that the
Graph `getAllEnterpriseInteractions` import writes, so **interaction reports can be built and
measured without a real tenant**. It writes sessions, interactions, the five lookups, key-phrase
links, per-user watermarks and an import-log row.

It generates report *shape*, not uniform noise:

- **Real turns.** Every `userPrompt` is followed by an `aiResponse` sharing its `request_id`, which is
  what makes turn counts and prompt-to-response ratios meaningful. `response_latency_ms` is set on the
  response only - never the prompt - matching what the importer stores. Latency has a deliberate long
  tail so percentile reports have something to show.
- **Prompt-only enrichment.** Sentiment, language and key phrases land on `userPrompt` rows only,
  because the importer never scores Copilot's own output. A report that averaged sentiment across all
  rows would look correct against uniform data and be wrong in production.
- **Shared threads.** A configurable share of conversations exist under the same `session_ref` for two
  users - a Teams meeting Copilot session in more than one participant's history. That is why the
  sessions table is unique on (user, ref) rather than ref alone.
- **Skew.** App class, device and locale are weighted and turns-per-conversation varies, so "top N"
  reports have something to rank.
- **Unicode.** Locales and key phrases include Greek, so a truncation or collation bug surfaces here
  rather than in a customer tenant.

By default only metadata and topical key phrases are stored. Optional full
synthetic originals and response summaries use the same governed store as the
live importer; see [Full synthetic prompts, responses and summaries](#full-synthetic-prompts-responses-and-summaries).

Prompts for users, conversations per user, turns per conversation, window, enrichment percentage and
shared-thread percentage, then the two independent content opt-ins.
Roughly `users x conversations x turns x 2` interaction rows.

### Combined profiling data

The combined option prompts once for the event count, shared user count, and date
window, then generates both Copilot and O365 data with the same UTC window
endpoint. Copilot runs first so a new database gets one user population with the
requested Copilot-license distribution; the O365 generator reuses those users
while adding SharePoint, OneDrive, Outlook, and Teams profiling sources.

### Shaping an existing demo database

`Copilot/SQL/ShapeCopilotAdoptionDemo.sql` is now a **refusal-only compatibility
stub**. Run the `demo` command against a new name instead. The new command reuses
`CopilotAdoptionPersonas` and the real adoption scorer instead of maintaining a
second scoring implementation in SQL. It adds the script's useful shaping to the
wider demo dataset without carrying forward its destructive rewrite path.
The legacy menu's random-volume generators remain available for their original
stress-testing purposes; they do not have the new command's target safeguards.

## Stress tests

Each stress test prompts for load parameters (event counts, batch sizes, GC
behaviour, verbosity) and reports:

- Items processed / throughput (items per second)
- Initial / peak / final memory
- Memory growth warnings (default > 50% growth from initial to final)
- Any errors or exceptions caught during the run

### Available stress tests

| Test | Purpose |
| ---- | ------- |
| `ActivityAPIStressTest` | Drives the ActivityAPI ingestion pipeline with fake loaders to detect leaks and benchmark the batch save path. |
| `ActivityApiDbStressTest` | Drives the real SQL persistence path through repeatable cold and warm scenarios. |
| `CopilotStressTest` | Exercises `CopilotAuditEventManager` at scale and validates the accessed-resources SQL path under load. |
| `CopilotAdoptionPerfTest` | Read-only before/after timing of the Copilot Adoption page's analysis against an existing database. |
| `PowerPlatformStressTest` | Exercises `PowerPlatformAuditEventManager` across Power Apps, Power Automate, Power BI and Copilot Studio. |
| `SentEmailImporterStressTest` | Exercises sent-email persistence and sentiment-scoring boundaries with synthetic messages. |
| `UserActivityStressTest` | Loads user/licence/daily workload rows and optionally compiles weekly profiling tables. |

### Adding a new stress test

1. Create a new class in `StressTests/` that inherits from `BaseStressTest`.
2. Implement `Execute()` to return a populated `StressTestResult`.
3. Register the test in the `MenuItems` list in `Program.cs`.

```csharp
public class MyNewStressTest : BaseStressTest
{
    protected override StressTestResult Execute()
    {
        var result = new StressTestResult { Success = true };
        // ... drive the system under test ...
        return result;
    }
}
```

## Best practices

- Start with low iteration / event counts to establish baselines, then scale up.
- Run each test multiple times to check for variance.
- For long runs, watch Task Manager / Resource Monitor in parallel to confirm
  memory and CPU behaviour matches what the test reports.
- Use the forced-GC option to confirm that growth is genuine retention, not
  delayed collection.

## Dependencies

- `WebJob.Office365ActivityImporter.Engine` - the system under test.
- `Tests.FakeDataGen.Shared` - the demo generator, Copilot personas and history, and seed data.
- `Tests.UnitTests` - reused fake entities and fake loader base classes.
- `Common.Entities` - entity models.
- `Common.DataUtils` - logging + batch helpers.
