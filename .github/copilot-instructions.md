# Copilot Instructions

This repository contains multiple workloads (the C# AnalyticsEngine solution, SharePoint trackers, deployment assets, reports, etc.). Workload-specific guidance lives next to each workload.

## Sensitive & customer data handling (read first)

This is a **public** repository (part of a multi-fork network). Anything pushed is effectively permanent and world-readable, and a force-push does **not** remove it — orphaned commits stay reachable by SHA until GitHub Support purges them. So the bar is: never let real data in, and always double-check before it leaves your machine.

- **Never** put real customer, tenant, or environment data anywhere in this repo or its public surface — source, tests, commit messages, PR titles/descriptions, issues, screenshots, and **all public documentation (README, wiki, samples, reports)**.
- This explicitly includes **anything obtained by analysing a database, external/production system, or "example"/sample data**: real database names, tenant/organization/agent GUIDs, agent or user display names, SharePoint/OneDrive URLs and paths, file names, row counts, and raw payloads. If you queried a real DB or inspected a real payload to understand a bug, **do not** paste those values into code, tests, commit messages, or docs — reproduce the *shape*, not the data.
- **Always use synthetic substitutes**: `Contoso`, zeroed GUIDs (`00000000-0000-0000-0000-000000000000`), obviously-fake names/URLs, and rounded/made-up counts.
- **Always double-check before you commit, push, or publish.** Re-scan the full diff *and* any new/edited documentation for real names, GUIDs, DB names, URLs, counts, and payloads. When in doubt, ask before committing.
- **Azure deployment plans must be synthetic.** Files such as `.azure/plan.md` must never record real subscription/tenant/resource names or IDs, regions, hostnames/URLs, CIDRs, app IDs, user identities, deployment timestamps, resource counts, capacity/policy failures, or production validation/deployment results. Use placeholders and generic result shapes; keep real deployment context and evidence out-of-band.
- If real data does reach a public location, treat it as **compromised**: flag it immediately so history can be rewritten and a GitHub Support purge requested (a force-push alone is not enough).

## npm registry troubleshooting

- Use the public npm registry (`https://registry.npmjs.org/`) when it is available. If it is unavailable or a package cannot be fetched, test the Microsoft employee proxy before changing dependency versions or lockfiles: `npm config get registry`, `npm ping --registry=https://packagefeedproxy.microsoft.io/npm/`, and `npm view <package>@<version> version --registry=https://packagefeedproxy.microsoft.io/npm/`.
- On managed Microsoft devices, the approved proxy is `https://packagefeedproxy.microsoft.io/npm/`. Do not add credentials or machine-specific `.npmrc` settings to the repository. If the proxy test succeeds, use it consistently to regenerate the lockfile and verify the exact failing package/version before selecting a fallback.

## Web portal UI — every UI change ships with its translations

The web portal (`src/AnalyticsEngine/Web/Scripts/portal`) is **multilingual**: it ships in English (en-GB) and Spanish (es-ES), picks a language from the browser, and lets the user change it from the header. Both languages are first-class, so a panel added in English only is not "translated later" — it is a defect visible to every Spanish-speaking admin the moment it ships.

**The rule: no string a user can read may be typed into a component. It goes in the catalog, in every language, in the same change.**

- Text lives in `src/i18n/catalog/en/<area>.ts`, with its translation in `src/i18n/catalog/es/<area>.ts`, and is rendered with `t('<key>')` from `useT()`.
- `catalog/es/*.ts` is **typed against** `catalog/en/*.ts`, so adding an English key without a Spanish one is a **compile error** (`npm run lint`). This is not advisory; the build fails.
- `npx vitest run src/i18n` additionally fails on: a user-facing string that never reached the catalog (with a file/line worklist), English pasted into the Spanish catalog to silence the compiler, a `{placeholder}` that differs between languages or is not supplied at the call site, a key that does not match its module, and a number or date formatted with `toLocaleString()` instead of the locale-aware helpers.
- Data that came out of SQL or the Graph — user names, department names, site titles, file names, URLs, agent names, SKU names — is **never** translated. Only the product's own wording is.
- Numbers and dates must go through `formatNumber` / `formatDateParts` from `src/i18n`, not bare `toLocaleString()`. `1,234` means one thousand two hundred and thirty-four in English and **one point two three four** in Spanish, so this is correctness, not polish.
- Outside a component — a thrown error, a chart callback, an exporter — use `translateActive()` from `src/i18n/runtime`. The API layer's error messages go through it, because an English error on a Spanish page is what a reader sees when something has already gone wrong.
- `src/i18n/lint/allowList.ts` is the only way to exempt a string, and it is for text that reads **identically** in both languages (Microsoft product names, file formats, units). Adding an ordinary English word to it is how a half-translated portal gets shipped with every check green — expect an addition there to be challenged in review.
- **Rewording an existing English string silently invalidates its Spanish.** The key still exists in both languages, so both checks stay green while the Spanish is now a translation of the old sentence. This is one translation defect the tooling cannot see: when you change an English value, re-read its Spanish in the same edit.
- **Display text authored by the .NET API is the other blind spot.** A string the server writes and the SPA renders verbatim — a chart title, a KPI tile name, an availability reason — is invisible to every check, because from the SPA's side there is no string at all. The rule: **the API reports facts, the UI writes the sentences.** Where the server must send text, it sends a *stable key* beside it and the SPA maps that key to a catalog entry, falling back to the server's English only for a key this build does not recognise. `src/i18n/lint/serverAuthoredText.test.ts` reads the C# and fails when the two drift apart. If you add a figure, chart or reason to an API controller, add its catalog entry in the same change.

Run both checks locally before merging a portal PR, alongside `npm run typecheck:tests` and the relevant component tests. The complete hosted portal suite runs only in the stable-release pipeline on `main`. PR statuses retain their legacy names for branch-protection compatibility, but a green `test_dotnet (Release)` on a PR does **not** mean portal or .NET workload tests ran.

Full detail, including how to add a language: [`src/AnalyticsEngine/Web/Scripts/portal/README.md`](../src/AnalyticsEngine/Web/Scripts/portal/README.md) and the module doc comment in `src/i18n/index.ts`.

**The release process enforces this.** The `release-manager` agent refuses to cut a release whose diff touches the portal until both checks are green, and reads every `allowList.ts` change in the diff — see *Releases* below.

## C# / AnalyticsEngine

For all work inside `src/AnalyticsEngine/` (the C# solution, web-jobs, installer, Common libraries and tests), follow the conventions in:

- [`src/AnalyticsEngine/.github/copilot-instructions.md`](../src/AnalyticsEngine/.github/copilot-instructions.md)

That file is the source of truth for:

- Project guidelines (e.g. `InsertBatch` row-by-row implementation preference)
- NuGet package management (App.Template.config vs App.config, .NET Standard 2.0 vs .NET Framework 4.8 mismatches)
- Runtime state (Azure Table storage) conventions
- Documentation / wiki repo location (`Microsoft365-Analytics-Insights.wiki` sibling directory)

Always read it before making changes under `src/AnalyticsEngine/`.

## SharePoint web components (`src/SPO`)

The SharePoint tracker has two parts that must keep working together. `AITracker.js` holds all the tracking logic and runs on its own on **classic** pages, which have no SPFx. The SPFx extension only bootstraps it on **modern** pages. For any change under `src/SPO/` (or to how the installer deploys it), follow:

- [`src/SPO/.github/copilot-instructions.md`](../src/SPO/.github/copilot-instructions.md)

It covers that dual mode, the intended deployment (the package is deployed tenant-wide; tracking is enabled per site collection by the installer), the rules the tracker must keep, how to build the SPFx package, which CI doesn't, and how to validate a change on a dev tenant with Playwright. **Bump the version with every change**: `AI_TRACKER_VER` for `AITracker.js`, and the SPFx solution version together with `AITRACKER_MODERN_VERSION`. Both are logged in the browser console, which is how anyone tells what a page is running.

## External APIs: prove they exist before coding against them

PR #588 shipped an import for a Microsoft Graph function, `getMicrosoft365CopilotCoworkUsageUserDetail`, that does not exist. Its name was made up by analogy with the real `getMicrosoft365CopilotUsageUserDetail`, and every test passed because the tests used synthetic fixtures. #632 then classified Graph's rejection as "not available on this tenant", which hid the problem. Two stable releases went on to describe fixes and symptoms that no tenant could have seen. The incident is #692.

- **Prove an external API exists before coding against it.**
  - For a new Microsoft Graph function, entity or property, find its exact name in `https://graph.microsoft.com/v1.0/$metadata` or `https://graph.microsoft.com/beta/$metadata` (no auth needed), or on an official Microsoft Learn API reference page. **Cite that evidence in the PR body.** Any other external API needs its official reference page cited in the same way.
  - A report documented in an admin centre is not an API. Having a page and a CSV export in the Microsoft 365 admin centre does not mean Graph serves that report.
  - Unit tests with synthetic fixtures cannot prove an endpoint exists. They only prove that our code handles the payload we imagined.
- **Graph's `400 BadRequest` "Resource not found for the segment '<name>'" means our URL names something that isn't in Graph's schema.** That's a bug in our request. Graph returns it for any name that isn't in its schema, including an obviously made-up one, and returns it before it checks permissions (reproduced in #692). Never classify it as "not available on this tenant", "not licensed" or "not rolled out"; let it fail loudly.
- **Release notes describe only symptoms that were observed or reproduced.** If a fix comes only from reading code or from tests, say so. Don't promise admins that data will appear unless an end-to-end run has shown it.

The `release-manager` and `release-critic` agents apply the same three checks to every new external call in a release diff.

## Installer prerequisites: review them with every new feature

The installer's **Prerequisites** page, and the Markdown handoff it exports, is what an admin works from before deploying. For the selected workloads it lists:
- every permission and consent;
- the Azure resources and RBAC roles;
- network paths and Azure Policy exemptions;
- licences and manual setup steps;
- who has to do each one.

[`DeploymentPrerequisites.cs`](../src/AnalyticsEngine/App.ControlPanel.Engine/Prerequisites/DeploymentPrerequisites.cs) generates it.

Nothing checks that list against the code, so it goes stale without anyone noticing:
- #944 moved Copilot Studio consumption to the usage-report API, and the catalogue kept describing the entitlement read it replaced.
- A review the same week found the Studio connection missing its Power Platform API permissions, Teams missing `User.Read.All`, and a DLP-only selection missing `ActivityFeed.Read`.

An admin who follows the list grants exactly what it says, and the import then fails or is skipped at runtime.

- **Review the catalogue in every change that adds or changes functionality, and update it in the same PR.** That means any change that:
  - adds an import, an import toggle or a portal feature;
  - makes the runtime account call an API, or read a field, that it didn't before;
  - needs a new delegated consent, app role, Azure resource, SKU, RBAC role, network endpoint or Azure Policy exemption;
  - depends on a setting, licence, tenant setting or manual admin step.
- **List the least-privileged grant the code actually needs.** Take it from the permissions table on the Microsoft Learn API reference page. A grant that only a sub-option needs is conditional, not required. For example, `Mail.Read` is needed only when sentiment scoring reads message bodies.
- **Change Test Configuration with it.** `SolutionInstallVerifier` checks some grants by exact name. If you change a grant in one place and not the other, Test Configuration reports a correctly set-up tenant as broken.
- **In the same change, update `DeploymentPrerequisitesTests` and the wiki's *Prerequisites* and *Runtime Permissions* pages.**
- **Say what you did in the PR body:** either what changed in the prerequisites, or "Installer prerequisites: reviewed, no change" and why.

The `release-manager` and `release-critic` agents check every new feature in a release diff against the catalogue.

## Git workflow: never update `dev` or `main` unasked
- **Never push to, merge into or otherwise update `dev` or `main` unless the user asks for that specific push or merge.** That covers a direct `git push`, `gh pr merge`, and anything else that moves either branch. Permission for one does not carry over to the next, so ask again each time. Never force-push either branch.
- **Every other branch is yours: commit and push whenever you like, without asking.** Checkpoint work, get CI running, open or update a PR. Work reaches `dev` through a pull request (below), and reaches `main` only through the release PR.
- **The wiki publishes its `master` the moment it is pushed**, so treat wiki `master` like `main`: commit locally whenever you like, and push only when asked.
- **Commit only your own changes.** Other Copilot instances share the local clones, so work in a `git worktree` per task and stage explicit paths. Never use `git add -A` or `git commit -a`.

## Validation: local before every PR merge
- **Before merging any PR, run the relevant builds, tests and linters locally against its current head.** This includes dependency updates, CI changes and `dev` → `main` release PRs. Record the tested commit, exact commands and results in the PR; rerun affected checks after further code or dependency changes. For documentation-only changes, explicitly explain why executable checks are not applicable.
- **Do not use GitHub Actions for the normal test/debug loop.** PRs run only lightweight Linux workflow/helper checks and secret scanning (plus narrowly scoped portable checks). The legacy `test_aitracker` and `test_dotnet (Release)` statuses do not run the workload suites on PRs. Never treat them as proof of local validation or dispatch a full hosted suite to validate an ordinary PR.
- **The complete hosted .NET, portal and tracker suite runs once per stable-release pipeline on the exact `main` commit, before any release is created or published.** Testing builds on `dev` skip that suite; their package, signing and release-asset checks still run. Manual package builds are on demand, not a substitute for local pre-merge tests.
- **C# / SQL:** use a local Release build and filtered VSTest runs covering the changed behavior and dependent callers. Include migration/upgrade tests for schema changes and permission/privacy tests for affected Web APIs. Follow the local configuration and LocalDB/Azurite guidance in [`CONTRIBUTING.md`](../CONTRIBUTING.md#running-the-tests); do not change tracked release configuration or copy credentials into the repository.
- **Portal:** run `npm run lint`, `npm run typecheck:tests`, `npx vitest run src/i18n` and the relevant component tests locally. Review Spanish alongside reworded English and challenge `allowList.ts` additions as usual.
- **SharePoint:** run the tracker tests/build and, when affected, the local SPFx tests/build and `Test-SpfxPackage.ps1`; follow the workload's Node/version/package rules. **Telemetry:** locally run the server tests and client lint/tests when that service or its shared signing/upload code changes.
- **CI/release helpers:** run `node --test .github\scripts\*.test.mjs` and `actionlint -shellcheck=''` locally. Skipped/inconclusive tests are **unverified coverage**, not passes: record reasons and resolve any missing coverage required by the change before merging. Do not merge with failing or missing required local validation.

## Pull requests
- Always open PRs against the `dev` branch unless the user explicitly says to target `main` (or another branch).
- **Start task branches from the freshly fetched remote target, never a local long-lived branch.** Run `git fetch origin dev` and create the task worktree/branch from `origin/dev` (substitute the explicitly requested target when different). Local `dev` can be stale or have divergent history even when its name looks correct. Do not reset or rewrite the shared clone's local `dev` to work around this.
- **Check the entire remote-base comparison before pushing or opening/updating a PR.** Inspect `git log --oneline origin/dev..HEAD`, `git diff --stat origin/dev...HEAD` and `git diff origin/dev...HEAD`, not just the working-tree or last-commit diff. Every commit and changed file must belong to the task. Unexpected history, unrelated files or multiple-merge-base warnings are blockers: rebuild from the fetched remote target and cherry-pick only the task commits, then revalidate. Obtain explicit permission before rewriting an already-pushed branch, and use an explicit `--force-with-lease` expected SHA, never an unconditional force-push. After creating/updating the PR, verify its base, commit list and changed files on GitHub; do not report completion until that remote comparison matches the intended scope.
- This applies to both human-driven and Copilot-driven PRs, including coding-agent tasks that auto-create branches.
- If a PR has already been opened against the wrong base, retarget it with `gh pr edit <num> --base dev` rather than closing and reopening.
- **PR bodies are for developers and reviewers.** Keep every PR description technical and implementation-focused: exact scope, architecture/code changes, tests, benchmarks, schema/config effects, risks, deferred work and reviewer hotspots.
- A `dev`→`main` release PR is also developer-focused. Its body should make the release diff reviewable and prove that migration/configuration claims are correct; it is deliberately not the customer-facing release note.
- **Issue-closing keywords: the default branch is `main`.** GitHub only auto-closes on merge to the default branch, so `Closes #N` in a PR targeting `dev` is **inert**. Prefer `Addresses #N` in `dev` PRs and let the `dev`→`main` release PR carry the closing keyword, so an issue closes when the fix actually reaches customers rather than when it reaches `dev`. Closing an issue earlier by hand is fine, but say in the comment that the fix is in `dev` and name the release PR it is riding.
- **Attribute a state change from the event data, not from prose.** Before asserting *why* an issue or PR is in some state, check `gh api repos/{owner}/{repo}/issues/{n}/timeline` — the `closed` event carries the actor and a `commit_id` (`null` means a manual close, not a keyword). Inferring the cause from a "Closes #N" line in a PR body has already produced a confident, wrong claim of a process violation in this repo. The same discipline applies to the release rule below: verify against the diff and the API, never the PR text.

## Reviews: multi-model critique is opt-in
- **Do not run a multi-model critique loop by default** — no parallel review agents, no "review until a round comes back clean" — unless the user explicitly asks for one. It is slow and costly, and it is the wrong tool for day-to-day work.
- **New features favour a quick turnaround.** Build it, prove it with the targeted tests (and a visual check for UI work), push, and summarise concisely, so the user can iterate on it in a fast human + AI feedback loop.
- **Multi-model review is for hardening releases** and similar high-stakes changes — typically via the `release-critic` agent — and even then only when the user asks for it.

### Every critique loop has an exit, a cap and a budget
A loop whose exit is "no findings at all" never ends, because a reviewer can always find something. The December 2026 release ran for over a week, with up to 26 rounds on a single PR. Late rounds were rewording comments and PR text, and critiques spawned five extra PRs, including one that mutation-tested the release tooling itself. So, for every critique/fix loop, whether per PR or for the whole release:

- **Severity decides whether there is another round.** Tag every verified finding:
  - **BLOCKER**: wrong or lost data, a privacy/PII leak, a broken upgrade or migration, a security issue, a red build or required check, or a customer-visible defect (including untranslated UI).
  - **MAJOR**: a real functional bug with a plausible production trigger.
  - **MINOR**: everything else, such as wording, comments, docs and PR text, style, test polish, hypothetical edge cases, defence in depth, or tooling robustness.

  Only BLOCKER and MAJOR findings are fixed inside the loop and earn another round. Collect a PR's MINOR findings in **one** follow-up issue. A round is **clean** when it has no BLOCKER or MAJOR, not when it has no findings.
- **Cap: 3 rounds per PR, and 2 for the final `main..dev` critique.** If the last round allowed still has a BLOCKER or MAJOR, stop and ask the user. "Autopilot" or "decide, don't ask" never authorises going past the cap.
- **From round 2 on, re-review only the delta.** Reviewers check the fixes made since the last round and the stated resolutions of earlier BLOCKER/MAJOR findings. They do not re-read the whole PR.
- **Text is checked, not looped.** Fact-check PR bodies, release notes, wiki pages and code comments once against the final diff. Wording is never a reason for another round.
- **Findings don't create scope.** A finding whose fix needs a new PR, harness, runner or test infrastructure becomes a follow-up issue unless it is a BLOCKER for this release. Tooling for the release process itself (CI workflows, release scripts, validation runners) never gates a release unless the release cannot be produced without the fix.
- **Fixes stay proportional.** Fix the cause with the smallest change, and give each BLOCKER/MAJOR fix a red/green test. Mutation testing and new test frameworks need the user's approval.
- **Read users' words conservatively.** "Until no issues remain" or "until clean" means no BLOCKER or MAJOR remains. Run an exhaustive zero-findings loop only when the user explicitly says so.
- **Report progress and stop when over budget.** After every merged PR, and at least once per working day, tell the user: the rounds used per PR, open BLOCKER/MAJOR findings, deferred MINOR issues, and an estimate of the time remaining. If the work reaches twice its original estimate, or a loop is producing only MINOR findings, stop and ask before continuing.

## Releases
GitHub release notes are for operators and customers. They are a separate deliverable from the technical `dev`→`main` PR body.

**Every stable GitHub release must have admin-friendly level-300 release notes.** Write for an IT admin / M365 or Azure operator who runs the product — technically deep, but about *operating* it, not about the source code. That means:
- **Lead with the shape of the release** — is it a bug-fix release, a feature release, or a breaking/schema release? Say so in the first line.
- **Open with a "Should you upgrade?" summary table**: upgrade urgency and who's affected, database migrations (or "none"), configuration/config-schema changes (or "none"), breaking changes, how to upgrade, and expected downtime.
- **Per significant change, cover: who it affects, the observable symptom, the root cause, what changed, and the admin action required** (explicitly say "none" when there is none). Include real error text/log lines an admin would search for, and link the relevant wiki page.
- **Explain misleading errors.** If a symptom looks like something else (e.g. a network block that surfaces as a 401), say so — that's usually the most valuable part for the reader.
- **Close with a numbered upgrade checklist.**
- Level 300 means: assume Azure/M365 admin fluency (SKUs, private endpoints, DNS zones, Entra permissions, App Service), don't assume knowledge of this codebase, and never require reading the diff to understand the impact.

Also:
- **A push or merge to `main` is not complete when the branch update finishes.** Watch the Release build, locate the resulting stable GitHub release, and update that actual release's notes to the admin-level format above. Preparing notes before merge is useful, but the generated release must still be edited after it exists.
- **Verify the release downloads before declaring success.** The stable release must contain `AITrackerInstaller.zip`, `AppInsightsImporter.zip`, `ControlPanelApp.zip`, `Office365ActivityImporter.zip`, and `Website.zip`.
- **Verify manual database-upgrade assets.** For every migration in the release diff, confirm its matching `<migrationid>.manual.sql` is attached to the stable GitHub release and byte-matches the repository source. Upload missing scripts before reporting the release complete. If there are no migrations, state that no manual SQL assets are required.
  - **CI attaches and verifies these automatically.** `ci.yml` compares with the last published stable tag, exports the scripts from git blobs, attaches them with `release-manifest.json`, then downloads and checks every asset before publication. Still verify the release diff and manifest; upload any missing script when handling an older release.
  - **State the run order.** The manual scripts form a strict prerequisite chain: each hard-fails with `RAISERROR` severity 16 if its predecessor is not stamped in `__MigrationHistory`. Tell operators to run them in migration-id order and name the predecessor of the first.
- **Attach standalone repair scripts too.** A `repair_*.sql` that the release adds or changes, such as `repair_split_copilot_agents.sql`, fixes rows that older builds wrote, with no schema change. It is not a migration. The importer runs it by itself on every cycle, and it has no `.manual.sql`, no `__MigrationHistory` stamp and no place in the run order. DBAs still want to read it or run it by hand, so attach it under its own name, byte-identical to the file at the release commit, as for the manual scripts. In the notes, say it is attached and link to the asset, not to `blob/main`.
  - **"Byte-identical" means identical to the git blob.** The repository stores these scripts with LF line endings, but a Windows checkout with `core.autocrlf=true` has CRLF, so don't upload the working-tree copy. The `release-manager` agent's *Useful commands* export the scripts and check them.
- **Publishing a release retires the releases it supersedes.** As soon as a new stable **or** testing release is published, delete every earlier `Testing build <n>` release — published prereleases and drafts alike — together with its tag, so only the newest testing build is ever kept. When the release just published is a **stable** one, also delete every earlier draft release. That is typically a stable draft that a later stable build replaced before anyone published it, as 1849 replaced 1848. Never delete a published stable release, or any release numbered above the one just published. First make sure the surviving release's notes do not link to a build you are about to delete. This is standing permission: do it without asking. The procedure is *Retire superseded releases* in the `release-manager` agent.
- **Gate stable on a fully translated portal.** If the release diff touches `src/AnalyticsEngine/Web/Scripts/portal`, run `npm run lint` and `npx vitest run src/i18n` in that directory and require both to pass **before** writing the release PR. Either failing means new UI shipped without its Spanish text, which is a customer-visible defect on a page a Spanish-speaking admin cannot avoid — it is a blocker, not a release note. Read every change to `src/i18n/lint/allowList.ts` in the diff and challenge any ordinary English word added to it; that file is the only way to make the check ignore a string. If the diff does not touch the portal, say so explicitly rather than leaving it unstated.
- **Always explain changes in plain English** — say what changed and why it matters to someone running the product, not just the technical/internal detail. Prefer more explanation over less; err on the side of over-explaining a user-facing change.
- **Don't list pure code changes individually.** Internal-only changes with no user-visible effect (e.g. "Standardise ILogger variable names to `_logger` / `logger`", trimming redundant `PackageReference`s, cleaning binding redirects, test-data tweaks) must **not** each get their own bullet. Roll them all up under a single general **"Code maintenance"** line.
- Reserve individual, plain-English bullets for changes an operator or end-user would actually notice: new features, bug fixes, installer/UI changes, performance/reliability improvements, and any schema/database or upgrade-step changes.
- **Verify the claims against the diff before publishing** — especially "no migrations" / "no config-schema change". Check `Migrations/`, `Create DB.sql` and `CONFIG_VERSION` in the `main..dev` diff rather than trusting the PR text.
- **Gate stable on proven schema changes.** Every **performance-motivated** SQL schema change in a `dev`→`main` release must have a measured before/after benchmark proving a positive impact (logical reads **and** elapsed time at synthetic scale, plan operator, and more than one selectivity — e.g. a narrow and a wide query window, or a small and a large batch). If such a migration in the diff has no measurement, it is **not** approved for stable — either get it measured or hold it back.
  - **Purely additive schema is out of scope**, and saying so is part of the review: new empty tables, `NULL`able column adds, and the FK indexes that come with them have no "before" query to measure. Classify each migration explicitly in the release PR (additive / removal / performance-motivated) rather than leaving it implicit — an unclassified migration reads as an unmeasured one.
  - See *Prove every schema change improves performance BEFORE it is approved for stable* in [`src/AnalyticsEngine/.github/copilot-instructions.md`](../src/AnalyticsEngine/.github/copilot-instructions.md), which is the authoritative detail for this rule.
- **Gate stable on a proven upgrade from the previous stable. This is mandatory, for every release with a migration.** Before a stable release is published, every migration in it must have been applied to a database at the **previous published stable release's schema**, signed in with **SQL authentication** and with **Microsoft Entra authentication**. Both, every time.
  - **Why:** the installer in stable build 1875 failed on a real Azure SQL database, with SQL error 229 partway through a migration. Every test had passed, because every test ran as `dbo` on LocalDB. `dbo` is exempt from the `DENY` on `conversation_content`; a member of `db_owner` is not.
  - **The database** starts at the previous *published* stable's schema, not a draft's and not an empty database, with rows in every table.
  - **Both kinds of account, with each sign-in:** `dbo`, which is what the server's administrator is, and a member of `db_owner` that is not `dbo`. A migration can take a different path for each: `dbo` is exempt from every `DENY`, so a run as `dbo` proves nothing about permissions, and a run as the other never tests what happens when the server's administrator installs.
  - **Both routes:** the installer's upgrade, and the `.manual.sql` scripts by hand in order. Existing rows must be unchanged, both routes must build the same schema, and a second run must change nothing. For a migration that can stop halfway, also prove, with both sign-ins, that the installer finishes it.
  - **Both engines:** SQL Server LocalDB *and* Azure SQL. LocalDB has no Entra sign-in, and it accepted the statement that Azure SQL refused in 1875.
  - **How:** `UpgradeFromPreviousStableTests`. The LocalDB test signs in with SQL and needs no setup. The Azure SQL tests upgrade disposable copies named in environment variables, and are *skipped* when those aren't set. A skipped test is a missing check, not a pass.
  - **Record it in the release PR:** the tested commit, and a result for each sign-in, account, route and engine. Name any combination that was not run. If a sign-in was not tested at all, stop and ask; don't publish.
  - **After publishing,** set `PreviousStableMigrationId` in that test to the newest migration in the release.
- **Give admins an upgrade-time estimate for every migration**, as a function of table size (e.g. 1M / 10M / 100M rows), and say whether the build is online or offline on their SQL edition. Index builds on the large fact tables (`audit_events`, `hits`) are the ones that decide the maintenance window.
- **Forward-port every stable release into the `net10` branch.** `net10` is the long-lived .NET 10 / ASP.NET Core PoC and a mirror of the stable release, not a feature branch — it rots when `main` moves, not when someone commits to it. Merge `main` → `net10` (never the reverse) as part of finishing the release, using the existing commit-message convention `Merge stable build <n> (origin/main) into net10`, and confirm the `net10 build` workflow (`.github/workflows/net10.yml`, which has a `drift_check` job) is green afterwards.
  - **The merge compiles but can be semantically wrong.** `net10` has no XML configuration: settings come from `appsettings.json` via `AnalyticsConfig.AppSettings`. Any `ConfigurationManager.AppSettings` call site merged in from `main` **compiles cleanly and silently reads nothing**, so grep the merged diff for `ConfigurationManager` and port those call sites. Conversely, a `main` change that only touches `App.config` / `Web.config` / `*.Template.config` / binding redirects / `packages.config` is a legitimate no-op on `net10` — record it as deliberately dropped rather than reconstructing it.
  - Never add `net10` to `ci.yml` or `tests.yml`: that renames the required status checks and blocks PRs on `dev`/`main` (issue #270).
- The `release-manager` agent (`.github/agents/release-manager.agent.md`) automates this end to end.
- The `release-critic` agent (`.github/agents/release-critic.agent.md`) hardens a release *before* it ships: it runs an iterative multi-model critique loop — review, fix blockers, re-review — until a round comes back clean, verifying each finding against the code and testing each fix in both directions. Run it **only when the user asks for it**, typically when preparing a release that carries schema changes — it is not part of day-to-day feature work (see *Reviews* above). It is deliberately a loop: in the session it was derived from, four consecutive rounds each found a defect introduced by the *previous* round's fix, and the two most damaging would have broken upgrades for exactly the customers the change was meant to protect. It is also a **bounded** loop: it exits on no BLOCKER/MAJOR findings and is capped, as described in *Every critique loop has an exit, a cap and a budget* above.

## Documentation
- The wiki repo for Microsoft365-Analytics-Insights is normally cloned as a sibling directory named `Microsoft365-Analytics-Insights.wiki` (e.g., `V:\Repos\Microsoft365-Analytics-Insights.wiki`).
- When a docs update is requested, make the changes in the wiki repo.
- If the wiki repo does not exist at the expected location, ask the user to clone it first before proceeding.
