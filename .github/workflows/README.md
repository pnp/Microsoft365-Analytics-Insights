# Github actions

**Local validation is required before every PR merge.** Record the tested head, exact local
build/test/lint commands, results and unverified skips in the PR. See
[`CONTRIBUTING.md`](../../CONTRIBUTING.md#running-the-tests) for workload commands.
Hosted PR checks are deliberately lightweight and Linux-only; their legacy names do not prove
workload tests ran. The complete hosted .NET/portal/tracker suite runs once per stable-release
pipeline on the exact `main` commit, before release creation/publication. Testing builds skip it.
Packaging uses the shared `build-packages.yml`, for releases or explicit manual requests only.
Telemetry-service deployment has its own Linux workflow and does not run on PRs.

## Node.js version

No workflow hardcodes a Node version. Every job that runs `npm` — directly, or indirectly via
MSBuild building the portal SPA — uses `actions/setup-node` with `node-version-file: .nvmrc`, so
the repo-root [`.nvmrc`](../../.nvmrc) is the single place the Node major is set for CI and for
developer machines alike. See the *Node.js version* section of
[`CONTRIBUTING.md`](../../CONTRIBUTING.md).

Note that .NET build jobs also need Node:
`Web.csproj` shells out to `npm ci` and `npm run build` for the portal, and its
`CheckNodeVersion` guard fails the build if the Node major does not match the pin.

## ci

* Runs on relevant pushes to `main`, or on demand on a selected branch.
* On `main` only, calls the complete test workflow once with `stable_release=true`, testing
  the exact release SHA. There is no separate PR or push-to-main full test workflow.
* Manual non-`main` testing builds skip the full suite and rely on local validation.
* Builds/signs with `build-packages.yml`. Before creating any release, `ci.mjs` requires
  successful full validation on `main`, or an intentionally skipped suite for testing builds.
  A failed/cancelled/skipped stable suite cannot create or publish a release.
* Only the `main` branch itself (`refs/heads/main`) builds a stable release. `ci.mjs` decides the
  channel from the full ref, and the release's name, prerelease flag and "latest" all read that
  decision, never the short ref name, which is also `main` for a tag called `main`. A run on any
  other branch or tag is a testing build.
* Known limitation: GitHub compares strings in workflow expressions without regard to case, so a
  manual run on a branch named like `main` in another case (`Main`, say) starts the full test suite
  as if it were `main`. `ci.mjs` then rejects the ref, the suite fails, and no release is created,
  not even a testing build. That fails safe, so it is left alone: fixing it would mean deciding the
  channel before the suite starts.
* Validates all five ZIPs, including portal assets and singleton WebJob settings.
* Compares against the last published stable tag and exports matching migration manual SQL
  and changed `repair_*.sql` directly from git blobs, preserving LF and Unicode bytes.
* Attaches those scripts and a `release-manifest.json` recording the commit, baseline and SHA-256
  of every ZIP/script. Missing manual SQL for a new migration or an unresolved stable baseline
  fails the release; historical migrations without a manual script do not block documentation edits.
* Always creates a draft first, downloads every attached asset and verifies the checksums.
  Only then does `PUBLISH_RELEASES=true` publish it. Otherwise it remains a verified draft.
* Generated notes remain a starting point: the release manager still writes admin-friendly notes,
  states migration run order, retires superseded releases and forward-ports stable to `net10`.
* Release runs are serialized per branch and are never cancelled in progress.

## pr

* Named **Build packages on demand**; runs only by manual dispatch, not PR updates.
* Calls the same packaging workflow as releases, without signing or a full test run.
* Cancels obsolete manual builds for the same branch.

## Release packages

`ci` and `pr` both zip each .NET package with
[`.github/scripts/Build-ReleasePackage.ps1`](../scripts/Build-ReleasePackage.ps1) rather than a bare
`Compress-Archive`, so an on-demand package is validated like the release it would become. The
script:

* **prunes** what a package never uses: satellite resource assemblies for languages the product
  doesn't ship (it keeps `es`), third-party `.pdb` files (our own stay, for stack-trace line numbers),
  and `Microsoft.Data.SqlClient`'s ARM64 native library from the three packages that run on App
  Service, which has no ARM64 Windows workers;
* **fails the job** if a package carries a dependency it must never ship - the Cosmos DB SDK anywhere,
  installer-only assemblies (`Azure.ResourceManager.*`, `BouncyCastle`, the installer engine) outside
  `ControlPanelApp.zip`, or the Graph SDK and importer engines in `Website.zip` - or is missing its
  entry point;
* writes each package's size to the job summary.

Transient ZIP and reusable test-binary artifacts expire after one day; TRX/JUnit results after
seven days. Download an on-demand package before it expires or build it again. Assets attached
to a GitHub release are not affected by Actions artifact retention.

The dependency rules exist because every package references `Common/DataUtils` and
`Common/Entities`: a package reference added there ships in all four zips. If the check fails, move
the reference to the project that actually needs it rather than relaxing the rule.

## Secrets in the package build

`build-packages.yml` gives a secret only to the step that uses it:

* `STATSAPIURL` goes to the Office 365 importer's *Configure packages* step, which writes
  only the upload endpoint into `App.Release.config`. Each installation creates its own signing
  key at runtime. No shared telemetry credential belongs in the package.
* `PFX_BASE64` and `PFX_KEY` go to *Sign and verify installer with PFX*, which runs only for
  the installer in signed builds using the existing PFX provider.
* When Artifact Signing is selected, the signing credentials and profile settings go only to
  *Sign installer with Azure Artifact Signing*. The expected publisher subject goes only to
  *Verify publicly trusted installer signature*.

No other step sees a secret: not the MSBuild step that runs the portal's `npm ci` and build, not
AITracker's `npm ci`, and not the other third-party actions. `ci` and `pr` still pass
`secrets: inherit`, but a secret that the workflow never names reaches no step. Put a new
secret-backed value in the `env` or action inputs of the step that consumes it, never in workflow- or job-level `env`,
where every step and every npm lifecycle script would get it.

### Opting in to public installer signing

Signed release builds use the existing PFX when `INSTALLER_SIGNING_PROVIDER` is unset or `pfx`.
Ordinary on-demand packages remain unsigned. Before setting the repository variable to
`artifact-signing`, complete [Artifact Signing identity validation](https://learn.microsoft.com/azure/artifact-signing/quickstart),
create a **Public Trust** certificate profile, and grant the CI app the
**Artifact Signing Certificate Profile Signer** role on that profile. Configure these repository secrets:

* `SIGNING_AZURE_TENANT_ID`, `SIGNING_AZURE_CLIENT_ID` and `SIGNING_AZURE_CLIENT_SECRET`: the CI app identity and credential.
* `SIGNING_ENDPOINT`, `SIGNING_ACCOUNT_NAME` and `SIGNING_CERT_PROFILE_NAME`: the account's signing endpoint and profile.
* `SIGNING_PUBLISHER_SUBJECT`: the full signing certificate subject as returned by Windows, not its rotating thumbprint.

The selected provider signs only `AnalyticsInstaller.exe`. With Artifact Signing selected, a failed
signing attempt or an invalid, wrong-publisher or untimestamped signature blocks packaging; it
does not fall back to the PFX. Before relying on it for stable releases, download an authorized
testing build and run `signtool verify /pa /v /tw AnalyticsInstaller.exe` on a clean Windows machine.
Verify the publisher and test downloads on both default and managed Windows. A trusted signature
does not guarantee that SmartScreen or an organization's application-control policy will allow it.

## SPFx package

CI never builds the SharePoint Framework extension (`src/SPO/ModernPagesAITrackerExtension`). The
release zips the package committed at `src/SPO/AITracker/spoinsights-modern-ui-aitracker.sppkg` into
`AITrackerInstaller.zip`, and the installer deploys it as it is. So a change to the extension that wasn't
rebuilt and committed would ship the old package.
[`.github/scripts/Test-SpfxPackage.ps1`](../scripts/Test-SpfxPackage.ps1) fails the job unless these all
carry the same version:

* `package-solution.json`;
* `AITRACKER_MODERN_VERSION`;
* the committed package's `AppManifest.xml`;
* the bundle inside that package.

It runs in two places:

* in stable-release `tests`' `test_aitracker` job;
* in the shared packaging workflow, before an on-demand or release tracker ZIP is built.

Run it locally before merging an affected PR. If it fails, rebuild the extension and commit the package, as
[`src/SPO/.github/copilot-instructions.md`](../../src/SPO/.github/copilot-instructions.md) describes.

## tests

### Pull requests

* Runs on every non-draft PR without a path filter, including release PRs, so required checks
  always report. Runs the CI helper regression tests and checksum-pinned actionlint on Linux.
* Preserves required-compatible names `test_dotnet (Release)` and `test_aitracker`, but explicitly
  reports that .NET, portal and tracker workload tests **did not run**. Green is not pre-merge
  test evidence: maintainers must verify the local results for the current PR head.
* Cancels superseded PR runs. No Windows runner, npm workload install or package build starts.

### Stable releases

* Only `ci.yml` on `main` can opt in to the complete suite; there is no standalone manual test
  dispatch. The selector rejects other events/refs, and testing builds do not call it.
* Builds .NET test binaries once, then runs four exhaustive, disjoint VSTest filters on
  separate Windows runners: demo, migrations/upgrades, reports and everything else.
  New tests automatically join a shard; no category or test is dropped.
* Each runner has its own LocalDB instance and Azurite. Separate catalogs on one shared SQL
  instance would not isolate the global staging tables.
* `Start-LocalDb.ps1` starts LocalDB before the tests and prints the sector size of every volume it
  writes to. Some runner VMs have disks that report physical sectors larger than 4 KB, which no
  version of SQL Server supports ([Learn](https://learn.microsoft.com/en-us/troubleshoot/sql/database-engine/database-file-operations/troubleshoot-os-4kb-disk-sector-size)).
  On those, it moves LocalDB's instances, its default database location and the test binaries'
  folder to a virtual disk, which reports 4 KB sectors, before LocalDB starts. If it can't, the
  step fails at once and says to re-run the job. **Re-run failed jobs** works only while the run's
  test binaries still exist, which is one day (see *Release packages*); after that, use **Re-run
  all jobs**, which builds them again from the same commit. Set `LOCALDB_FORCE_RELOCATION=true` to
  move the files on any runner, to test the move.
* Runs the `TimeZone` test category again in Romance Standard Time (UTC+1, or UTC+2 in summer) at
  the end of the `migrations` shard, which finishes well before `core`. The runners' clock is UTC,
  where a local and a UTC timestamp have the same ticks, so in the main run these tests are
  Inconclusive or cannot fail. The second run counts Inconclusive as failed, fails if no test
  matches, and then restores the zone. Tag a test `[TestCategory("TimeZone")]` when it converts
  between local time and UTC and can only fail on a host outside UTC. `ci.test.mjs` checks that
  every step limited to one shard names a shard that exists, so such a step can't silently stop running.
* Downloadable test binaries contain synthetic configuration only. Credentials are substituted
  into the executing runner's config after download, and that config is never re-uploaded.
* Sets `REQUIRE_LIVE_CREDENTIALS=true`, which changes one outcome only. When the tests sign in with a
  client secret and none is configured, a live Graph test that starts with
  `LiveCredentials.RequireGraphClientSecret` fails instead of reporting Inconclusive. In certificate
  mode, or with the secret set, the setting changes nothing, and it never decides how any other test
  behaves without its service: `CommentsCognitiveTests`, for example, is Inconclusive without a real
  Azure AI Language endpoint whatever the setting. Offline tests must still work without credentials
  (`OfflineSqlActivityPersistence` for the audit-event SQL path). Record local skips honestly. Never
  add repository secrets as Dependabot secrets.
* Runs portal production/test type checks and the complete Vitest suite independently on Linux.
  The i18n suite is included. `npm run typecheck:tests` uses `tsconfig.tests.json`, because
  production TypeScript excludes test files and Vitest alone does not type-check them.
* Uploads per-shard TRX and portal JUnit results. Each shard's job summary lists its slowest .NET
  tests and every test that did not run, with the reason it gave, so a green run doesn't overstate
  what ran. It also warns when a live Graph test was skipped for want of its client secret (the
  `Needs a live credential:` message that `LiveCredentials` writes); other live-service skips are
  listed but not warned about.
* `test_dotnet (Release)` is a final gate that fails if any build, shard, tracker, portal or
  CI-helper check fails or is cancelled. `workflow-contract.test.mjs` protects the legacy names (and
  `gitleaks`), always-reporting PR checks, stable-only workload eligibility, on-demand packaging and
  fail-closed release validation, including deliberately skipped testing-build tests, and a release
  channel that only `refs/heads/main` makes stable. `ci.yml`'s push trigger may take only
  `branches: [main]` and a path filter, so no tag or other branch starts an automatic release build
  (a pushed tag would build a testing release). Each required check can come from one job only,
  in any workflow, because branch protection accepts a check run of that name from any of them. A
  job counts if its check run could have that name, taking an expression in the job's name to render
  as anything (as GitHub reads it, an expression ends at the first `}}` outside a quoted string) and
  allowing for the matrix values GitHub adds to a matrix job's name. A block `strategy` without a
  `matrix` does not rename a job; an opaque inline strategy is treated as possibly having a matrix.
  A job that calls a reusable workflow doesn't report under its own name, so the job that owns a
  required check must have no `uses` and no matrix, and report exactly that name. A required
  workflow's `pull_request` trigger has no path or branch filter and runs at least on `opened`,
  `synchronize` and `reopened` (GitHub's default), or its checks would never report on some pull
  requests and would block them for ever.
  The job that reports `gitleaks` must be the one that runs the scan. No release-job step can be
  skipped or carried past on failure, and in every workflow only two steps can create or change a
  release: the release job's draft candidate, and its publication, which runs after the assets are
  verified. The candidate is a new draft, not marked latest, with exactly the ten inputs it uses,
  each read whatever its capitalisation, as GitHub reads them, so no other input can change what it
  creates: `allowUpdates` with `omitDraftDuringUpdate` would
  update a release that is already published, and `owner` or `repo` would create it in another
  repository. The verification must be exactly the download of the candidate and the check of every
  downloaded asset's SHA-256 against the staged manifest, after the candidate is created. It and the
  gate run in the default shell, no release step names a custom shell command, and neither the
  release job nor `ci.yml` sets `defaults:`. The candidate, the verification and publication name
  the same release, set in one place: the release job's `env` is exactly `GH_TOKEN`, `GH_REPO`,
  `RELEASE_TAG` and `RELEASE_COMMIT` (the run's token, repository, build number and commit),
  `ci.yml` has no workflow-level `env`, the candidate takes that tag and commit, has no `env` of its
  own and repeats no input under another capitalisation, publication's only `env` is `IS_STABLE`,
  and no release step writes to `GITHUB_ENV` or `GITHUB_PATH`. The same test checks that no secret
  scan can be skipped (by an `if:`, or by a `needs:` whose job fails, since GitHub counts a skipped
  required check as passed), carried past or run in another shell, that only a superseded PR scan is
  ever cancelled, and that every gitleaks scan of history is exactly the committed command, which
  reads each merge commit's own changes and fails on a finding.
  * The test reads every workflow GitHub runs (`.yml` and `.yaml`) and decodes each value as YAML
    does: plain, quoted, literal (`|`) and folded (`>`), including a list item whose value starts
    on the line below its dash. A workflow may open with `---`. A list, such as `branches`, `types`
    or `needs`, may also be a flow list of plain items on one line (`[main, dev]`), and an event's
    filters must be a block mapping unless it has none (`push:`, `push: ~` or `push: {}`). What it
    can't decode, such as an anchor, alias, tag, merge key, any other flow collection
    (`steps: [...]`, `env: {...}`, `push: {branches: [main]}`, or a flow list over several lines or
    with a quoted item), a key given twice, a second document, a list where it expects a mapping, a
    list or mapping as a list item, or a line it can't read as a key, fails the test rather than
    going unread.
  * It reads each `gh` and `curl` command as shell words, by that program's own rules, using the
    option tables of gh 2.95 and of curl 7.81, 8.5 and 8.13 (Ubuntu 22.04's and 24.04's curl among
    them): which options take a value, which booleans `--no-` turns off, and which start a new
    `curl` transfer (`--next`, `-:`). A release write is a `gh release` subcommand other than
    `download`, `list`, `view`, `verify` and `verify-asset`, or a `gh api` request or `curl`
    transfer whose method isn't GET or HEAD and whose endpoint mentions releases. A `gh api`
    endpoint is its operands. A `curl` endpoint is its URLs and every option value except data,
    headers, credentials and output files, so `--url`, `--request-target`, a proxy and the file
    `-T` uploads (which curl adds to a URL that ends in `/`) all count. A command it can't read in
    full counts as a release write if any of its words mentions a release: one that uses an option
    missing from those tables (`--name=value`, which curl rejects, or an abbreviation, which curl
    8.13 rejects and 7.81 and 8.5 accept when it begins only one option), reads curl's options from
    a file (`-K`), leaves an option without its value, or puts an option before gh's subcommand.
    Each value is read whole, as YAML decodes it, so a quoted word may run over several lines. A
    redirection and its target (`2>&1`, `&>/dev/null`, `>out.json`) are not words, wherever they
    are written; a substitution (`$(...)`, `` `...` ``) or expansion is part of the word it is in,
    so a `|` inside one ends no command. A Bash command substitution's comments and nested `$'...'`
    quotes do not end it. The reader keeps `${...}` and arithmetic expansions (`$((...))`,
    `$[...]`) together and decodes Bash ANSI-C quotes (`$'...'`) in UTF-8, including octal, hex,
    Unicode, control escapes and NUL truncation. If it encounters brace expansion or extglob in
    the command's words, or a `case` or here-document in a parenthesized substitution there, it
    reports the step for review rather than guessing. Non-scalar ANSI-C Unicode escapes also require
    review. Rewrite these as explicit shell words so the contract can check them.
    Each step is read as written, and as bash, PowerShell and cmd read a line continued with `\`, a
    backtick or `^`, so a command continued over several lines is read whole. It errs on the side
    of reporting: a command named in a comment counts, since cmd has no comments, and so does a
    release URL anywhere in a `curl -T` command, although curl uploads the file to the first URL
    only.
  * It checks what a workflow says. It can't see what is assembled at run time (a URL, method or
    option built from variables or command substitution, curl's URL globbing, a redirect), options
    read from a file (`-K`, `.curlrc`, `--url @file`), an endpoint spelled other than as
    `releases` (percent-encoded, say), gh aliases and extensions, other HTTP clients
    (`Invoke-RestMethod`, `Invoke-WebRequest` and Windows PowerShell's `curl` alias for it,
    `wget`, script libraries), a command name with quoting or escaping inside the word (`c''url`),
    arbitrary `${...}` inside `$((...))`, PowerShell's and cmd's escapes inside a word, a release's tag
    pushed, moved or deleted with git, a commit status or check run with a required check's name
    that the API or an app posts, an Octokit request whose method is set in an options object, or
    what a called script, an action or a composite action does. It guards against accidental
    drift, not a workflow author who sets out to hide a change from it.
* Jobs have explicit timeouts. CI helpers and actionlint run without
  tenant credentials. NuGet caches are keyed on dependency manifests, not build outputs.
* Downloaded tools are pinned by SHA-256 and their downloads retry a transient failure: actionlint
  here, gitleaks in `secret-scan.yml`. Change a tool's version and its checksum together, taking the
  checksum from that release's published checksums file.

All workflow actions are pinned to immutable commits. Dependabot proposes updates against `dev`:
actions weekly, and the four npm packages (the portal, AITracker, the SPFx extension and the
telemetry dashboard) monthly. Each npm package gets one pull request for its development
dependencies and one for its production minor and patch updates; a production major update gets
its own. Two of them need more than a green build before merging, as
[`src/SPO/.github/copilot-instructions.md`](../../src/SPO/.github/copilot-instructions.md) describes:

* an AITracker update needs an `AI_TRACKER_VER` bump;
* an SPFx extension update needs a local build (CI doesn't build the extension), a solution version
  bump with `AITRACKER_MODERN_VERSION`, and the rebuilt package committed. For the extension,
  Dependabot proposes no major update and no new SPFx release (SPFx ships each release as a semver
  minor), because the SPFx generator chose those versions together. Take them in a deliberate SPFx
  upgrade.

Dependabot also proposes no TypeScript 7 for the portal or AITracker. The portal's translation gate
(`src/i18n/lint/hardcodedStrings.ts`) uses the TypeScript compiler API, which TypeScript 7 doesn't
expose the same way, and AITracker's `ts-jest` 29 doesn't accept it (#836, #840). Take it in a
deliberate upgrade.

To validate workflow changes locally:

```powershell
node --test .github\scripts\*.test.mjs
actionlint -shellcheck=''
```

`secret-scan.test.mjs` runs the scan script under bash, which on Windows means Git for Windows'
bash; without it, those cases are skipped. To check your branch's commits for secrets as CI does,
with the gitleaks version `secret-scan.yml` pins:

```powershell
gitleaks git . --redact --config .gitleaks.toml --log-opts "--diff-merges=first-parent origin/dev..HEAD"
```

A `gitleaks dir` scan of a working tree also reads files git ignores, such as your generated
`App.config` and `Web.config`, and reports any secrets in them; the commit scan reads only what you
would push.

## telemetry-service

* Builds, tests and deploys the maintainer-side telemetry dashboard (`src/TelemetryService`).
* Separate from the workflows above because it is a .NET 10 Linux web app deployed straight to
  App Service, not a .NET Framework build published as a GitHub release.
* Automatic runs occur only on relevant `main` pushes, not PRs. Run the local server/client
  checks before merging telemetry or shared upload/signature changes.
* Deploys relevant pushes to `main` to production; never from a pull request or a fork.
* Manual runs default to `deployment=none` (build/test only). `development` is permitted only
  from `dev`, `production` only from `main`. Development requires a distinct configured App
  Service and never falls back to production.
* Uses `telemetry-service` for production and `telemetry-service-dev` for development, with
  destination-specific deployment concurrency. Configure environment reviewers/branch protection
  in GitHub settings as appropriate; workflow files do not create those policies or Azure resources.
* Requires the repository secrets/variables listed in
  [`src/TelemetryService/README.md`](../../src/TelemetryService/README.md#continuous-delivery).

## Other low-cost checks

* `secret-scan.yml` scans every PR and every push, to any branch: a pushed commit is public the
  moment it lands, whether or not it ever reaches a PR. A feature branch with a PR is scanned
  twice, once for the push and once for the PR; that duplicate is the price of scanning branches
  that never get one. Only superseded PR scans are cancelled; each push has its own concurrency
  group, so a pending scan can't discard an earlier commit range.
  * A push is scanned for the commits it added after the branch's previous tip. If a force-push
    left that tip on no branch, the scan fetches it by SHA; if even that fails, it warns and scans
    every commit the new tip reaches. Nothing narrower is safe: by the time the scan runs, a later
    push may already have put one of this push's commits on the default branch, so "what the
    default branch lacks" could leave that commit out of every scan. A new branch, and a manual
    run, are scanned for what the default branch lacks; a manual run on a commit the default
    branch already has scans that commit. A new tag on such a commit adds nothing to scan, and a
    branch with no history in common with the default branch is scanned in full. A deleted branch
    or tag adds nothing either, and the log names the ref that was deleted (GitHub runs a deletion
    on the default branch's ref and commit). The default branch is always named by its full ref,
    so a tag called `main` or `origin/main` can't stand in for it.
  * GitHub starts no push workflow for a push whose head commit's message contains `[skip ci]`,
    `[ci skip]`, `[no ci]`, `[skip actions]` or `[actions skip]`, or ends with a `skip-checks: true`
    trailer, nor for a push of more than three tags at once. The next push scan of that branch
    starts from the skipped push's tip, so it doesn't cover those commits. They are scanned when they
    reach a PR, and a PR whose head commit says to skip can't merge, because the required `gitleaks`
    check never reports.
  * Every scan also reads each merge commit's own changes (`--diff-merges=first-parent`). A secret
    added while resolving a merge appears nowhere else, and a plain `git log -p` doesn't show it.
  * `.gitleaks.toml` exempts only confirmed false positives, each limited to named rules or to its
    exact value in one file. None is keyed on a commit. Such an exception covers that commit alone:
    a merge commit that brings the same line in has a SHA of its own, and the scan reads it too, so
    the finding comes back. Unless `targetRules`, and `condition = "AND"` with `paths`, narrow it,
    it also hides other findings in its commit. `secret-scan.test.mjs` runs the scan script against
    synthetic repositories for each of these cases, including one where gitleaks reports a finding,
    which must fail the job. It also reads `.gitleaks.toml` as gitleaks 8.30.1 does, with a strict
    TOML reader that fails on syntax it doesn't know, and checks that:
    * the file extends the default rules with exactly `[extend] useDefault = true`, and defines or
      disables no rule;
    * every allowlist sets only keys gitleaks reads, because gitleaks ignores any other key without
      a word (a misspelt `targetRules` once left an allowlist exempting every rule), and names at
      least one path or regex;
    * every regex names exact values: `^`, then literal characters (punctuation may be escaped) and
      groups of alternatives written the same way, then `$`, with no flags, classes, `.`,
      quantifiers or other escapes, and none of those values is empty or generic. gitleaks matches
      a regex anywhere in the secret, so anything looser could match a real one;
    * no allowlist has stopwords, because gitleaks exempts every secret that contains one, or sets
      `regexTarget` to anything but `secret`, the default, which tests each regex against the
      secret alone, as the exact-value check assumes;
    * no path is empty or matches a generic file name;
    * an allowlist whose paths cover a file git tracks is narrowed, by a non-empty `targetRules` or
      by `condition = "AND"` with regexes. gitleaks reads an empty `targetRules` as every rule, and
      an AND allowlist checks only the criteria it names.
* Copilot-adoption guidance links are checked on Linux, weekly or for narrowly related PRs.
* The Windows usage-report coverage benchmark is manual-only.

## infra-drift

* Weekly (and on demand) check that the deployed telemetry-service resource group still matches
  `infra/TelemetryService/resources.bicep`, via read-only `az deployment group what-if`.
* Deploys nothing and can change nothing — it only reports.
* On a pull request only the filter's own unit tests run; the Azure job is skipped, so a PR never
  needs Azure access.
* Skips with a notice when the environment variables are not configured, so forks stay green.
* See [`infra/TelemetryService/drift/README.md`](../../infra/TelemetryService/drift/README.md).
