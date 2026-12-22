# Lessons learned

Troubleshooting guidance for maintainers. See [`README.md`](README.md) for how
the service is configured today. Keep deployment evidence and incident records
in the private operational record, not in this runbook.

> This is a public repository. Nothing here records tenant IDs, subscription
> IDs, application IDs, hostnames or resource names — see the repository
> [copilot instructions](../../.github/copilot-instructions.md).

---

## Verifying a deployment

### `wwwroot` is a decoy when running from package

The app service sets `WEBSITE_RUN_FROM_PACKAGE=1`, so `/home/site/wwwroot`
(`D:\home\site\wwwroot` on Windows) contains only the `hostingstart.html`
placeholder. Listing it and concluding "nothing is deployed" is wrong.

The running code is a zip under `/home/data/SitePackages/`, and
`packagename.txt` in that folder names the active one. To confirm what is
actually live:

```powershell
$tok = az account get-access-token --resource https://management.core.windows.net/ --query accessToken -o tsv
$H = @{ Authorization = "Bearer $tok" }
$scm = "https://<app>.scm.azurewebsites.net"

$pkg = (Invoke-RestMethod "$scm/api/vfs/data/SitePackages/packagename.txt" -Headers $H).Trim()
Invoke-WebRequest "$scm/api/vfs/data/SitePackages/$pkg" -Headers $H -OutFile package.zip
```

Then read `Web.Server.deps.json` inside the zip for the exact resolved package
versions. That is the only statement about what is deployed that does not rely
on trusting the deployment API, the workflow log, or the commit history.

### Kudu basic auth is disabled; use an Entra token

`az webapp deployment list-publishing-credentials` returns credentials that
produce `401` against `*.scm.azurewebsites.net`, because SCM basic
authentication is turned off. Use a bearer token for
`https://management.core.windows.net/` instead, as above.

### "Is the right version deployed?" is a question worth asking early

Check the deployment history and compare the affected paths with
`git diff <deployed-sha>..origin/dev -- src/TelemetryService` before diagnosing
differences between builds.

Note the deployed SHA may be a `main` merge commit, so
`git merge-base --is-ancestor <sha> origin/dev` can legitimately report "no"
while the code is identical. Compare the paths you care about, not ancestry.

---

## Telemetry

### Query the Log Analytics workspace, not the App Insights component

For a workspace-based component (`ingestionMode: LogAnalytics`), query the
backing workspace before interpreting a gap as missing history:

```powershell
$ws = az monitor log-analytics workspace show -g <rg> -n <workspace> --query customerId -o tsv
az monitor log-analytics query -w $ws --analytics-query "AppRequests | where TimeGenerated > ago(30d) | summarize count() by Name"
```

Table names differ: `requests` / `dependencies` in the component view become
`AppRequests` / `AppDependencies` in the workspace. If a query returns
suspiciously little history, re-run it against the workspace before drawing any
conclusion from the gap.

Two smaller traps in the same area: `first` is a reserved word in KQL and fails
to parse as a column alias, and some `az monitor app-insights query` failures
surface only as `BadArgumentError: The request had some invalid properties`
with no indication of which property.

### Outbound dependency telemetry is the ground truth for identity behaviour

`AppDependencies.Data` records the outbound URL shape (the `Name` column drops
the query string). Use this to verify the outbound dependencies of the deployed
identity library rather than inferring them only from source:

```kusto
AppDependencies
| where TimeGenerated > ago(30d)
| where Target has "login.microsoftonline.com"
| project TimeGenerated, Data, ResultCode
```

When reasoning about what an identity library does at runtime, prefer this over
reading the library's source. It answers "what did this deployment actually
send", which is the question that matters.

### …but dependency telemetry redacts query strings

`Data` keeps the *shape* of a URL, not its query values. A request carrying
`?appid=<guid>` is recorded as `…/openid-configuration?*`, and other callers
show per-parameter redaction such as `?api-version=2019-08-01&resource=REDACTED`.

Searching `Data` for a literal parameter value therefore finds nothing even when
the parameter is definitely on the wire. **Test for the presence of `?`, not for
the parameter.** The most reliable form is a before/after count, which is immune
to how any individual URL was redacted:

```kusto
AppDependencies
| where TimeGenerated > ago(30d)
| where Target has "login.microsoftonline.com"
| summarize total = count(), tagged = countif(Data contains "?") by bin(TimeGenerated, 1d)
```

### One token validation produces two different key fetches

Microsoft.Identity.Web runs an independent `ConfigurationManager` through
`AadIssuerValidator` to resolve the issuer, separate from the one
`JwtBearerOptions` owns. Both fetch `openid-configuration` and then the JWKS, so
a single validation emits two near-simultaneous pairs of calls.

Only the `JwtBearerOptions` one is ours to configure. The issuer validator's
pair will never carry our parameter, and its presence is not a defect. Any check
that assumes "all discovery calls should look the same" will misfire.

Related: validation short-circuits. A token rejected on audience or issuer may
never require signing keys, so a probe can produce the issuer validator's fetch
and nothing else. When forcing key discovery deliberately, the token has to get
far enough to need a signature check.

### The EasyAuth sidecar is invisible from inside the app

On Linux, App Service Authentication runs as a **separate container** — the
docker log shows `StartingAuthContainer`. It is not part of the application
process, so it does not appear in the application's Application Insights at all.
(On Windows it runs inside the site's IIS pipeline, but still emits nothing to
the application's own telemetry.)

Practical consequence: you cannot confirm what EasyAuth does, which identity
stack it uses, or what it sends to Entra, from application telemetry. Absence of
evidence in App Insights says nothing about the sidecar. App Service's own
**EasyAuth detector** is where to look instead — see
[Read the platform's own diagnostics first](#read-the-platforms-own-diagnostics-first).

---

## Identity

### Nothing adds `appid` to key discovery for you

Neither `Microsoft.Identity.Web` nor `Microsoft.IdentityModel` appends an
`appid` parameter to the OpenID Connect metadata or JWKS request — verified by
searching both repositories' `src/` trees. Left alone, an app fetches Entra's
signing keys anonymously and Entra cannot tell which application is asking.

Entra echoes the parameter from the metadata request into the `jwks_uri` it
returns, so setting it once on `MetadataAddress` covers both requests. It also
narrows the response to the keys that apply to that app.

### `MetadataAddress` must be set in `Configure`, never `PostConfigure`

This is the subtle one. `JwtBearerPostConfigureOptions` builds the
`ConfigurationManager` — the object that actually calls Entra — *from*
`MetadataAddress`, during `PostConfigure`.

Set the address in a `PostConfigure` that runs afterwards and you get a failure
that is invisible to every ordinary check: `JwtBearerOptions.MetadataAddress`
reads back correctly, configuration dumps look right, and tokens still validate
— while the real network request continues to use the old address. The only
symptom is in telemetry that nobody looks at.

`EntraKeyDiscoveryTests.ConfiguredJwtBearerOptions_FetchKeysWithTheClientId`
asserts against the `ConfigurationManager`'s own address, not just the options
string, precisely so this cannot regress silently.

### Expanding a convenience overload can drop behaviour

`AddMicrosoftIdentityWebApi(IConfigurationSection)` binds the section to
**both** `JwtBearerOptions` and `MicrosoftIdentityOptions`. Expanding it into
the two-delegate overload to customise something means both binds must be
reproduced by hand; forgetting the first is a silent behaviour change.

Read the overload you are replacing before replacing it.

---

## Compliance work

### Confirm a remediation is viable before deploying it

Identify the exact signal the control measures. Before changing authentication,
verify that the proposed component and version can produce that signal on the
target hosting platform. A successful sign-in alone only proves that the
application accepted that token.

### Read the platform's own diagnostics first

App Service's EasyAuth detector (*Diagnose and solve problems* →
*Authentication Configuration and Investigation Detector (EasyAuth)*, or
`GET {site}/detectors/EasyAuth?api-version=2022-03-01&startTime=…&endTime=…`)
can report the App Service Authentication version actually running and which
MISE generation handled a failed validation. Look for failure records from
the authorised test window; a quiet or empty detector is not version evidence.
Keep individual detector records out of public issues.

### `WEBSITE_AAD_ENABLE_MISE` is only half the switch

`WEBSITE_AAD_ENABLE_MISE=true` makes App Service Authentication validate with
MISE, but the setting alone does not establish that the required version is
running. First-party modules also depend on `WEBSITE_LOAD_FIRST_PARTY_AUTH`,
subscription eligibility and availability on the target host. Verify the
effective component on the deployment rather than generalising from a package
manifest or another hosting environment.

### A deleted app registration gets replaced without anyone deciding to

Replacing a registration by display name can silently switch the client ID.
Role assignments and consents are not transferred to the replacement.
`deploy.ps1` resolves the registration from the client ID the existing site
is configured for, and **stops** if it has gone, pointing at Entra's *Deleted
applications* (restorable for 30 days). Creating a replacement needs
`-AllowNewEntraApplication`. When a compliance notice arrives, compare its App
ID with the site's `AzureAd__ClientId` before assuming it is the one you have
already been working on.

### Destructive replacements need a resume record

The Linux-to-Windows move is intentionally destructive: App Service cannot
change a plan's operating system, so the old site and plan have to be deleted
before the Windows site can be deployed with the same hostname. Anything that
has to survive that delete — the expected Entra client ID, site-scoped RBAC and
the fact that this run is a replacement rather than a fresh install — cannot
live only in process memory.

`deploy.ps1 -ReplaceLinuxWebApp` writes a resume record under the gitignored
`artifacts/TelemetryService-state/` folder before deleting anything, and removes it
only after the replacement site has had the recorded role assignments restored.
That is deliberately local operational state: it can contain real Azure
resource and principal IDs, so never commit it or paste it into public notes.

The important failure mode is a run that dies after the old site is gone. A
plain re-run would otherwise see "no Linux site", skip RBAC restoration, and —
if no client ID is passed — fall back to display-name app adoption or creation.
That loses the CI identity's site-scoped Website Contributor assignment and can
silently create a new app registration. A resume record makes the re-run use
the old client ID, remove any leftover empty Linux plan, deploy Windows, restore
RBAC and then clear the record.

### Azure CLI 2.87 renamed the web app's plan ID field

Azure CLI 2.87 changed the shape returned by `az webapp show` and
`az webapp list`: the App Service plan resource ID can be `serverFarmId` rather
than the older `appServicePlanId` (tracked upstream as Azure/azure-cli#33732).
Under `Set-StrictMode -Version Latest`, directly reading a missing property
throws before the script reaches the safety checks.

When reading Azure CLI JSON, prefer small shape-tolerant helpers over direct
property access for fields that have moved or can be omitted. For the site plan
ID, `deploy.ps1` now checks `serverFarmId`, `appServicePlanId` and
`properties.serverFarmId`, and fails with a message naming all three when none
is present.

### Prove it with the target signal, not a proxy

Successful sign-in and a correctly configured authorisation policy are useful
functional checks. Separately verify the control's own signal before claiming
the remediation passed.

### Check package availability before designing around a dependency

The MISE packages (`Microsoft.Identity.ServiceEssentials*`,
`Microsoft.IdentityModel.S2S`) are published to an internal feed only — all
return 404 from nuget.org. This repository is public and CI restores from
nuget.org on a hosted public runner, so referencing them is structurally
impossible, not merely inconvenient.

A single query against the nuget.org flat-container API settles this in seconds
and should precede any design that assumes a package is reachable:

```powershell
Invoke-RestMethod "https://api.nuget.org/v3-flatcontainer/<lowercase.package.id>/index.json"
```

### Low-traffic services emit very little identity telemetry

Key discovery happens on cold start and cache expiry, not per request. A service
with a handful of sign-ins produces correspondingly few key-discovery events,
which makes any telemetry-derived compliance signal slow and noisy for it. Worth
stating explicitly when discussing results, rather than assuming a clean signal
exists to be read.

### Record what a change is *not*

An `appid` parameter can make key discovery attributable to an application.
It does not prove that the configured authentication component meets a
supported-version requirement. State separately what changed and what was
verified on the target host.
