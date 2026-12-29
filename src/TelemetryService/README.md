# Telemetry Service

ASP.NET Core 10 + React/Vite web app that acts as the **receiver endpoint**
for anonymous usage telemetry sent by Microsoft 365 Analytics Insights
installations (the AnalyticsEngine importer in
`src/AnalyticsEngine/WebJob.Office365ActivityImporter`).

> This is a **separate solution** from `AnalyticsEngine`. It only depends on
> the shared `Common/UsageReporting` netstandard2.0 project (data contracts)
> so the wire format stays in sync. The Cosmos DB stores live here, in
> `Web.Server/Storage/`, not in `UsageReporting`: that project also ships in the
> importer, web site and installer packages, which never talk to Cosmos.

> See [`LESSONS-LEARNED.md`](LESSONS-LEARNED.md) for operational gotchas that
> have already cost real time — verifying what is actually deployed, querying
> this service's telemetry correctly, and the identity-configuration traps.

## What it does

- Receives `TelemetryPayload` POSTs from instances of
  [`WebApiStatsUploader`](../AnalyticsEngine/WebJob.Office365ActivityImporter.Engine/StatsUploader/WebApiStatsUploader.cs).
- Verifies each install's signed report and rejects stale or repeated reports, within
  [size and rate limits](#upload-limits) for the anonymous upload endpoint.
- Conditionally writes the latest report into a Cosmos DB "current" container and appends
  a per-update row to a "history" container (see
  [`CosmosTelemetrySaveAdaptor`](Web.Server/Storage/CosmosTelemetrySaveAdaptor.cs)).
- Exposes an Entra-protected read API + React dashboard that surfaces
  aggregate stats across all reporting installations.

New importer reports include table metrics only for tables mapped by the product's
data model. Row counts and allocated sizes are bucketed; allocations below 1 MiB
are reported as zero. Treat dashboard totals as estimates: they can mix bucketed
values with older reports that included unbucketed volumes and custom tables.

## Projects

| Project | What it is |
| --- | --- |
| `Web.Server/` | ASP.NET Core 10 host. Exposes `/api/Telemetry`. Serves the built SPA in production and proxies to Vite in development. Owns the Cosmos DB stores (`Storage/`). |
| `web.client/` | React 19 + Vite SPA. Renders a minimal dashboard from the read API. |
| `../AnalyticsEngine/Common/UsageReporting/` | Shared (netstandard2.0) data contracts. Also referenced by the importer, so it must not take the Cosmos DB SDK. |

## Endpoints

| Method | Path | Purpose | Auth |
| --- | --- | --- | --- |
| `POST` | `/api/Telemetry` | Receive a `TelemetryPayload` from an importer instance. | [Per-install signature](#auth-model), or legacy during the transition. Anonymous, so [size and rate limited](#upload-limits). |
| `GET`  | `/api/auth/config` | Public MSAL configuration (authority, client ID and API scope; no secrets). | Anonymous. |
| `GET`  | `/api/Telemetry/stats` | Aggregated headline figures (client count, total rows / size, last update, per-table totals, per-schema totals, build adoption, import-feature adoption, reporting freshness and deployment-size distribution). | Entra token with `Telemetry.Read` scope and `Telemetry.Dashboard.Read` role. |
| `GET`  | `/api/Telemetry/clients` | Per-client summary rows for the dashboard table. | Entra token with `Telemetry.Read` scope and `Telemetry.Dashboard.Read` role. |

### Auth model

- **Uploads** (`POST /api/Telemetry`) require no sign-in. With
  [`SignedTelemetry`](../AnalyticsEngine/Common/UsageReporting/SignedTelemetry.cs),
  `StatsModel.UploadProtocolVersion` is `2`. `X-Telemetry-Public-Key` carries
  the Base64 RSA-2048 modulus (unsigned big-endian, exponent 65537). The ID is
  `v2-` plus the lowercase hex SHA-256 digest of those 256 bytes. The service
  checks that binding on **every** request, so there is no first-writer key
  registration or tenant lookup. `X-Telemetry-Signature` carries a Base64
  RSASSA-PKCS1-v1_5/SHA-256 signature of the **exact UTF-8 JSON bytes**, including
  the ID, UTC `Generated` time, version and all figures. Don't reformat the JSON.
  Neither the private key nor the runtime credential travels with the report.

  **Legacy** reports have no version or proof headers. The original BCrypt
  `Secret` covers only `TelemetrySecret + Generated.Ticks`; old packages contain
  that shared value. Legacy reports can never address v2 IDs. See
  [rollout](#rolling-out-signed-uploads) for the fixed 90-day limit.

  Both methods require `Generated` within 15 minutes of server UTC and newer than
  that ID's current report. A Cosmos create or ETag-conditional replace arbitrates
  concurrent requests across instances and restarts. A replay or lost race returns
  `409` without appending history. Current and history are separate containers,
  not a transaction: if the history write fails, current can advance without that
  history entry. The importer retries with a fresh report on a later cycle.

  Treat this endpoint as **public**. Anyone can create an anonymous key. V2
  proves continuity and integrity, not the existence of a deployment or the
  correctness of its figures. Keep the [upload limits](#upload-limits).
- **Dashboard reads** require a delegated Entra access token. The API checks
  both the `Telemetry.Read` scope and the `Telemetry.Dashboard.Read` app role,
  so only explicitly assigned users or groups can view the reports. The SPA
  uses MSAL and stores tokens in session storage.

  Both checks live in a **single authorization policy**
  (`DashboardAuthorization.PolicyName`), not in separate `[Authorize(Roles = …)]`
  and `[RequiredScope(…)]` attributes. That attribute pair reads as if it
  enforces both, but only the role is applied: `RequiredScopeAttribute` is
  endpoint *metadata*, and the handler that evaluates it is reached only through
  the default authorization policy — which `[Authorize(Roles = …)]` replaces
  rather than extends. The integration tests assert the scope is genuinely
  enforced.
- **App Service Authentication** runs in allow-anonymous mode so it validates
  bearer tokens without becoming the authorization boundary. The ASP.NET Core
  API still performs the scope and role checks, while anonymous health,
  configuration and signed-upload requests continue to reach the application.

  It is also what the S360 MISE Compliance KPI measures, and that KPI needs
  **MISE v2**. `WEBSITE_AAD_ENABLE_MISE=true` on its own only gives MISE v1:
  while this service ran on Linux, App Service's own EasyAuth diagnostics
  reported every validation as `MISEv1 enabled`, MISE component version
  `1.37.0.0`, which is why the registration stayed non-compliant from August
  2026 onwards even though tokens validated correctly. MISE v2 comes from App
  Service Authentication's *first-party* modules, which also need
  `WEBSITE_LOAD_FIRST_PARTY_AUTH=true` and which App Service only allows on a
  subscription it has enabled for first-party authentication. They were not
  yet available for Linux in this service's region, so the service now runs
  on **Windows** App Service. See
  [MISE compliance](#mise-compliance--current-status).
- **Key discovery is tagged with our own client ID.** `Program.cs` sets
  `JwtBearerOptions.MetadataAddress` to
  `…/{tenant}/v2.0/.well-known/openid-configuration?appid={clientId}` (see
  `EntraKeyDiscovery`). Without the `appid` parameter the API fetches Entra's
  signing keys anonymously, so Entra cannot tell which application is asking.
  Neither Microsoft.Identity.Web nor Microsoft.IdentityModel adds it, so it has
  to be set explicitly. Entra echoes the parameter into the `jwks_uri` it
  returns, so the follow-up key fetch is attributed too, and the response is
  narrowed to the keys that apply to this app.

  This is a diagnosability and hygiene improvement. It is **not** remediation
  for the MISE compliance KPI, and must not be recorded as such: that KPI also
  requires a supported MISE version, and MISE identifies the calling app with a
  request header rather than this query parameter.

  It must be assigned in a **`Configure`** delegate, not a `PostConfigure`:
  `JwtBearerPostConfigureOptions` builds the `ConfigurationManager` — the thing
  that actually calls Entra — from `MetadataAddress` during `PostConfigure`, so
  a later write would update the string while the key request still went out on
  the old address. `EntraKeyDiscoveryTests` asserts the address survives
  Microsoft.Identity.Web's own post-configuration.
- **EasyAuth `allowedApplications` must be set explicitly.** If
  `defaultAuthorizationPolicy` is omitted, the platform stores
  `allowed_client_applications` as an *empty array*, which EasyAuth reads as
  "permit nothing": it authenticates the caller and then returns a bare `403`
  before the request reaches the application. The symptom is deeply misleading —
  anonymous requests still succeed, and a token with an invalid signature also
  succeeds (it fails validation, so it is treated as anonymous), so a **valid**
  token is the only thing that gets rejected. Verify with
  `az webapp auth show` that `aadClaimsAuthorization` lists the SPA client ID
  rather than `"allowed_client_applications":[]`.
- **Restart the App Service after changing `authsettingsV2`.** The EasyAuth /
  MISE runtime caches the auth configuration, so a corrected
  `allowedApplications` is not honoured until the site restarts. Until then the
  config APIs report the new value while requests are still rejected using the
  old one, which makes the fix look like it did not work.

### Upload limits

The upload endpoint has to stay anonymous, so these limits
are what bound the cost of a request. See
[`UploadLimits`](Web.Server/Startup/UploadLimits.cs),
[`UploadSignature`](Web.Server/Auth/UploadSignature.cs), and
[`TelemetryReportLimits`](Web.Server/TelemetryReportLimits.cs).

| Limit | Value | What a caller over it gets |
| --- | --- | --- |
| Signature and time | V2: fixed-size RSA key and proof. Legacy: `$2a$04$` followed by 53 characters, checked **before** BCrypt runs. UTC time within ±15 minutes. | `401` for invalid proof, time or expired legacy support; `409` for a replay or concurrent update. |
| Request body | 1 MiB (`UploadLimits.MaxRequestBodyBytes`). | `413`. |
| Client ID and table metrics | A v2 key fingerprint, or a 32- or 64-digit hexadecimal legacy ID. Up to 1,024 tables; each has a name, 0 to 1 trillion rows and 0 to 1 billion MiB allocated. Older reports without a table schema are still accepted. | `400` for an invalid shape; nothing is stored. |
| Requests per IP address | 30 an hour (fixed window), configurable with `MaxUploadsPerAddressPerHour`. Every request counts, accepted or not. IPv6 addresses are counted per `/64`. | `429` with `Retry-After`. |

- **Why the signature shape is checked first.** A bcrypt hash names its own
  cost factor, and verifying it means hashing again at that cost: 2^cost
  rounds, for any cost up to 31. Without the check, one anonymous request
  could make the server spend minutes or hours of CPU before anything was
  authenticated. A rate limit cannot help there, because it acts before a
  request, not during one. Legacy importers sign with
  `StringUtils.GetHashedStringWithSalt`, which has always used cost 4 (about a
  millisecond to verify), so a signature of any other shape cannot be genuine.
  A malformed signature used to make BCrypt throw, which surfaced as a `500`;
  it is now a `401`. `SignatureFromTheImporterCode_HasTheShapeTheServerAccepts`
  checks the old client format locally.
- **Why 1 MiB.** An importer sends one report a day: a row for each table in
  its database (a couple of hundred rows at about 100 bytes) plus, when
  adoption metrics are on, roughly 500 bytes per licence SKU — about 40 KB for
  200 tables and 15 SKUs. A test builds a report with 1,000 tables and 100
  SKUs, far beyond any real deployment (about 180 KB), and fails if it ever
  reaches a quarter of the limit. The limit also keeps every stored document
  well inside Cosmos DB's 2 MB item size. Before it, ASP.NET Core's default of
  about 30 MB applied.
- **Why validate table metrics.** The ranges allow for large installations
  while preventing invalid or overflowing totals. Dashboard reads skip
  invalid table entries in older stored reports and ignore oversized table
  lists, without discarding the other metrics or rewriting the reports.
  Row totals saturate at the API's 64-bit limit rather than wrapping.
- **Why 30 an hour.** An importer uploads at most once a day after a successful
  upload, and on its next import cycle after a failed one, so even several
  installs sharing one outbound address stay far below it. A refused importer
  logs the `429` as a failed upload and sends a fresh report on a later cycle.
  Each server process counts requests against `HttpContext.Connection.RemoteIpAddress`,
  as supplied by the host. Missing addresses share one partition, and the upload
  policy does not read forwarding headers.
  On Windows App Service this is the caller's own address: in a test on a
  disposable single-instance app, callers at two addresses each had their own
  limit, and a forged `X-Forwarded-For` header did not get round it. A proxy such
  as Front Door in front of the app was not tested. If genuine importers see
  `429`, determine whether different callers share a limiter partition before
  changing `MaxUploadsPerAddressPerHour`. Raising the limit increases the upload
  cost the service will accept; it does not fix attribution.
  Verify the application's limiter partitions on the target hosting topology,
  not just an IP column in request logs, and retain only aggregate evidence.
- **What the limits do not do.** They bound cost; they cannot tell a forged
  report from a real one. Each accepted upload still adds a document to the
  history container, which keeps it for up to one year (see
  [History retention](../../infra/TelemetryService/drift/README.md#history-retention)).

### Application Insights

Telemetry is emitted **in-process** by
[`Azure.Monitor.OpenTelemetry.AspNetCore`](https://www.nuget.org/packages/Azure.Monitor.OpenTelemetry.AspNetCore),
wired up in `Program.cs` via `AddOpenTelemetry().UseAzureMonitor()`. It reads
`APPLICATIONINSIGHTS_CONNECTION_STRING` and no-ops when that is unset, so local
development sends nothing.

Do **not** add the `ApplicationInsightsAgent_EXTENSION_VERSION` codeless
attach setting. The service runs on **Windows** App Service, where that agent
could attach alongside the in-process exporter and duplicate telemetry. (While
the service ran on Linux it was worse: the setting applies only to Windows, so
it did nothing for .NET while making the site look instrumented — the
connection string was present and the ingestion endpoint reachable, yet nothing
was ever sent.) If the Application Insights resource is empty, check that this
package is actually referenced before investigating networking.

## Dashboard

The SPA uses [Fluent UI v9](https://react.fluentui.dev/) and mirrors the look and
feel of the in-product portal
(`src/AnalyticsEngine/Web/Scripts/portal`): brand header, `TabList`
navigation and the same content width. Content is split across four tabs, each
lazy-loaded as its own chunk:

| Tab | Contents |
| --- | --- |
| Overview | Headline figures, reporting freshness, deployment-size distribution (median/average/largest), Azure AI usage, storage by schema and the top tables. |
| Tables | Every table aggregated across clients, filterable and sortable, including average rows per client. |
| Clients | One row per installation, with relative "last report" times, stale highlighting and the enabled imports per client. |
| Adoption | Build-version adoption and per-import feature adoption across the install base. |

All figures are derived server-side in `DashboardService.Aggregate` from the
telemetry each client already sends — no client-side change is needed to
populate them. Two derived values are worth knowing about:

- **Build adoption** groups clients that never sent a `BuildVersionLabel` under
  `(unknown)` rather than dropping them, so the counts always total the client
  count.
- **Import feature adoption** parses each client's
  `ConfiguredImportsEnabledDescription` (a `Name=True;Name=False` string) and
  reports percentages **of the clients reporting that toggle**, not of all
  clients — otherwise a newly added import would look widely disabled simply
  because older builds do not mention it.

## Tests

| Project | Runner | Command |
| --- | --- | --- |
| `Tests.Unit` | MSTest (net10.0) | `dotnet test src/TelemetryService/Tests.Unit/Tests.Unit.csproj` |
| `web.client` | Vitest + Testing Library | `npm test` (from `src/TelemetryService/web.client`) |

The server tests cover the dashboard aggregation (freshness bucketing, build and feature
adoption, schema/table keying, medians), the settings-string parser, the upload endpoint's
signature checks and [limits](#upload-limits), the save/merge behaviour, configuration binding,
and that the deployment template provisions every Cosmos container the service uses with the
partition key the code expects (`InfrastructureTemplateTests.cs`, which reads
`infra/TelemetryService/azuredeploy.json`). `Aggregate` takes an
injectable `nowUtc` so the freshness buckets are deterministic rather than dependent on when
the suite runs, and the internal helpers are exposed to the test project via `InternalsVisibleTo`.

The client tests cover the formatting helpers and the sortable table component. Fluent UI is
inlined in `vitest.config.ts` (`server.deps.inline`) because `@fluentui/react-icons` ships
extensionless ESM chunk imports that Vite's node resolver cannot follow.

### Integration tests

`IntegrationTests.cs` hosts the real application with `WebApplicationFactory` (see
`TelemetryWebAppFactory.cs`), so routing, the authorisation pipeline, model binding and the DI
graph are exercised as they run in Azure. The Cosmos adaptors are replaced with the in-memory
`FakeTelemetryStore` and JWT bearer validation with a header-driven test scheme, so the tests need
no Azure resources and no real tokens; they run in the ordinary `dotnet test` pass.

They assert that `/health` and `/api/auth/config` stay anonymous, that the dashboard endpoints
return `401` unauthenticated and `403` for a token missing either the role or the scope, that
the signed upload endpoint accepts a correct signature and rejects a wrong one, and that it
refuses an over-cost or malformed signature, an oversized body and an address over its hourly
budget (`UploadProtectionTests.cs`). TestServer has no network connection, so a test chooses the
caller's IP address with the `X-Test-Remote-Address` header, which a test-only startup filter
copies into `HttpContext.Connection.RemoteIpAddress`.

Configuration is supplied through **environment variables** rather than
`ConfigureAppConfiguration`. `Program.cs` reads `builder.Configuration` while registering services,
which happens inside `Main` — before `WebApplicationFactory` applies its configuration callbacks at
`Build()`. Environment variables are read by `WebApplication.CreateBuilder` itself, so they are the
only injection point early enough.

## Continuous delivery

[`.github/workflows/telemetry-service.yml`](../../.github/workflows/telemetry-service.yml)
builds, lints and tests both halves before deployment on relevant pushes to `main`.
Before the first such push with v2 support, [configure the original rollout
instant](#rolling-out-signed-uploads) on the receiver to keep accepting old clients.
PRs do not run this workflow: run the server tests and client lint/tests **locally
before merging**, including for changes to shared upload/signature code, and record
the tested commit plus exact commands/results in the PR.
Manual runs default to `deployment=none`: build and test without touching Azure.
Choose `development` from `dev` or `production` from `main` to deploy explicitly.
`dotnet publish` also builds the Vite client into `wwwroot`, so a single artifact is the
whole deployable site. After deploying, the workflow polls `/health` so a build that deploys but
fails to start is reported as a failed deployment rather than a successful one.

Azure sign-in uses **OIDC federated credentials**, so no client secret is stored. Configure the
app registration with a federated credential for this repository and the `telemetry-service`
environment, and grant it Website Contributor (or Contributor) on the target App Service. A role
assignment scoped to the App Service is deleted with it; `deploy.ps1 -ReplaceLinuxWebApp` records
and restores it.

Development uses the separate `telemetry-service-dev` GitHub environment and needs its own
federated credential and App Service role assignment. Set both `TELEMETRY_DEV_*` variables below
before selecting it. An unset development target, or one naming the production App Service,
fails before Azure sign-in; there is no production fallback. The workflow does not provision
development resources or change environment protection rules. Configure reviewers and branch
restrictions in GitHub settings; protect `telemetry-service` for production approvals.

| Kind | Name | Purpose |
| --- | --- | --- |
| Secret | `AZURE_CLIENT_ID` | App registration used for the federated deployment credential. |
| Secret | `AZURE_TENANT_ID` | Tenant of that app registration. |
| Secret | `AZURE_SUBSCRIPTION_ID` | Subscription containing the App Service. |
| Variable | `TELEMETRY_APP_NAME` | Production App Service name. |
| Variable | `TELEMETRY_RESOURCE_GROUP` | Resource group containing the production App Service. |
| Variable | `TELEMETRY_DEV_APP_NAME` | Separate development App Service; required only for a development deploy. |
| Variable | `TELEMETRY_DEV_RESOURCE_GROUP` | Resource group containing the development App Service. |
| Variable | `TELEMETRY_INFRA_PARAMETERS` | Non-secret Bicep parameters as a JSON object, used by the [drift check](../../infra/TelemetryService/drift/README.md#configuration). Only needed for `infra-drift.yml`. |

The deploy job is guarded so it can only run from this repository on the permitted branch and
event, never from a pull request or a fork. Deployments are serialized by destination, not branch;
an in-progress deployment is not cancelled.

Configuration drift between these deployed resources and `infra/TelemetryService/resources.bicep` is
detected weekly by [`.github/workflows/infra-drift.yml`](../../.github/workflows/infra-drift.yml),
which runs a read-only `az deployment group what-if` and deploys nothing. See
[`infra/TelemetryService/drift/README.md`](../../infra/TelemetryService/drift/README.md).
Maintainers can opt into [History storage alerts](../../infra/TelemetryService/drift/README.md#optional-cosmos-history-storage-alerts)
for container data usage and the largest reported logical partition.

## Configuration

| Key | Required | Description |
| --- | --- | --- |
| `TelemetryRolloutUtc` | legacy only | Original rollout instant (`yyyy-MM-ddTHH:mm:ssZ`). Absent, malformed, future or at least 90 days ago: v2 only. |
| `TelemetrySecret` | legacy only | Existing verifier matching old importers' `StatsApiSecret`. Missing, blank or unresolved Key Vault reference disables legacy uploads. |
| `AzureAd:Instance` | yes | Entra authority base URL. Use `https://login.microsoftonline.com/`. |
| `AzureAd:TenantId` | yes | Tenant containing the dashboard app registration. |
| `AzureAd:ClientId` | yes | Client ID of the single-tenant SPA/API app registration. |
| `AzureAd:Scopes` | yes | Delegated scope name exposed by the app registration. Must be `Telemetry.Read`. |
| `WEBSITE_AAD_ENABLE_MISE` | Azure deployment | Makes App Service Authentication validate tokens with MISE. On its own this is MISE v1. The Bicep deployment sets this to `true`. |
| `WEBSITE_LOAD_FIRST_PARTY_AUTH` | Azure deployment | Loads App Service Authentication's first-party modules, which use MISE v2 — the version the MISE compliance KPI requires. Only accepted on a subscription App Service has enabled for first-party authentication. The Bicep deployment sets this to `true` unless `loadFirstPartyAuth` is `false` (`deploy.ps1 -SkipFirstPartyAuth`). |
| `CosmosDb:AccountEndpoint` | yes | Cosmos account URL, e.g. `https://myaccount.documents.azure.com:443/`. The account uses AAD (key auth disabled) — `DefaultAzureCredential` is used. |
| `CosmosDb:DatabaseName` | yes | Cosmos database to use. Must already exist: see the note below. |
| `CosmosDb:ContainerNameCurrent` | yes | Container for the latest record per client (partition key `/AnonClientId`). |
| `CosmosDb:ContainerNameHistory` | yes | Container for the append-only history (partition key `/AnonClientId`). The Bicep deployment sets a one-year time to live, so Cosmos deletes older records. |
| `CosmosDb:ContainerNameAnnotations` | optional | Container for maintainer annotations (partition key `/id`). Defaults to `annotations`. Must not be the current container, whose documents every upload replaces. |
| `AZURE_TENANT_ID` | optional | Set when your default Azure tenant differs from the Cosmos account's home tenant. |
| `MaxDashboardItems` | optional | Cap on the number of client records the dashboard endpoints will pull in one request. Defaults to `5000`. When there are more clients, Cosmos selects the first records by anonymous client ID, not by upload time. Totals cover only that subset; the client list still displays it newest first. |
| `DashboardCacheSeconds` | optional | How long the dashboard endpoints cache the Cosmos read for. Defaults to `60`. Set to `0` to disable caching (useful for local debugging). |
| `MaxUploadsPerAddressPerHour` | optional | How many uploads one IP address may send in an hour — see [Upload limits](#upload-limits). Defaults to `30`; zero, negative or unreadable values also mean `30`, so the limit cannot be switched off by mistake. |

### Entra app registration

Use one single-tenant app registration for the SPA and API:

1. Add SPA redirect URIs for the deployed service root and
   `https://localhost:7167` for local development.
2. Under **Expose an API**, keep the default Application ID URI
   `api://<client-id>` and add delegated scope `Telemetry.Read`.
3. Add an app role with value `Telemetry.Dashboard.Read`, allowed for
   users/groups.
4. In the Enterprise Application, assign only the users or groups that may
   view the dashboard to that role.
5. Grant tenant admin consent for the delegated scope.

The upload endpoint does not use Entra authentication because deployed
importers sign each payload locally instead.

Local development: use `dotnet user-secrets` so secrets stay out of source
control. Example:

```pwsh
dotnet user-secrets set "AzureAd:TenantId" "00000000-0000-0000-0000-000000000000" --project Web.Server
dotnet user-secrets set "AzureAd:ClientId" "00000000-0000-0000-0000-000000000000" --project Web.Server
dotnet user-secrets set "CosmosDb:AccountEndpoint" "https://myaccount.documents.azure.com:443/" --project Web.Server
dotnet user-secrets set "CosmosDb:DatabaseName" "Telemetry" --project Web.Server
dotnet user-secrets set "CosmosDb:ContainerNameCurrent" "Current" --project Web.Server
dotnet user-secrets set "CosmosDb:ContainerNameHistory" "History" --project Web.Server
```

> **The service does not create its database or containers.** It authenticates
> to Cosmos DB with Microsoft Entra ID, and Entra data-plane roles cannot create
> databases or containers: the SDK's `CreateDatabaseIfNotExistsAsync` /
> `CreateContainerIfNotExistsAsync` fail with `403`, substatus `5300`, for one
> that is missing
> ([Microsoft Learn](https://learn.microsoft.com/azure/cosmos-db/troubleshoot-forbidden#nondata-operations-arent-allowed)).
> The service used to call them on startup anyway, which only worked because
> the containers already existed; on a fresh deployment the annotations
> container, which the template did not provision, was never created. The
> Bicep template now provisions all three containers. On startup the service
> only **checks** them (reading container metadata is allowed) and logs an
> error naming any container that is missing or partitioned on the wrong key.
>
> For a development Cosmos account, create them through Azure Resource Manager
> — the portal, or the Azure CLI with an identity that has control-plane rights
> on the account:
>
> ```pwsh
> az cosmosdb sql database create -g <resource-group> -a <account> -n Telemetry
> az cosmosdb sql container create -g <resource-group> -a <account> -d Telemetry -n Current -p /AnonClientId --partition-key-version 2
> az cosmosdb sql container create -g <resource-group> -a <account> -d Telemetry -n History -p /AnonClientId --partition-key-version 2 --ttl 31536000
> az cosmosdb sql container create -g <resource-group> -a <account> -d Telemetry -n annotations -p /id --partition-key-version 2
> ```

## Deploying to Azure

The deployment assets are in [`infra/TelemetryService/`](../../infra/TelemetryService):

| File | Purpose |
| --- | --- |
| `main.bicep` | Subscription-scope entry point; creates the resource group. |
| `resources.bicep` | App Service, serverless Cosmos DB, Key Vault, VNet, private endpoints/DNS, RBAC and monitoring. |
| `azuredeploy.json` | Compiled ARM template generated from the Bicep files. |
| `deploy.ps1` | Recommended deployment and redeployment entry point. It also configures Entra, builds/publishes the app and verifies the result. |

The script intentionally does **not** use or generate a committed environment
parameter file. Supply environment-specific values at runtime and keep them in
your approved secure backup system.

### Prerequisites

- PowerShell 7, Azure CLI, .NET 10 SDK and Node.js 26.15.1 (the repo-wide pin — see the
  *Node.js version* section of [`CONTRIBUTING.md`](../../CONTRIBUTING.md)).
- Azure CLI signed into the target tenant and subscription.
- Permission to create resources and role assignments in the subscription.
- Permission to create an Entra app registration and assign its app role.
- A globally unique App Service name.
- Only for the legacy transition: the old verifier and original rollout instant.
- For the MISE compliance KPI (Microsoft-internal deployments only): a
  subscription App Service has enabled for first-party authentication, so it
  accepts `WEBSITE_LOAD_FIRST_PARTY_AUTH`. Anywhere else, pass
  `-SkipFirstPartyAuth`.

On a managed Microsoft device, configure npm to use the approved package feed:

```pwsh
npm config set registry "https://packagefeedproxy.microsoft.io/npm/" --location=user
npm config set replace-registry-host npmjs --location=user
```

### Parameters to retain securely

Back up these values outside the public repository so the deployment can be
reproduced:

- subscription ID and tenant/domain;
- Azure region and resource-group name;
- App Service name and resource-name prefix;
- VNet and subnet CIDR prefixes;
- Entra app display name, if changed from the default;
- during the transition only: `TelemetrySecret` and `TelemetryRolloutUtc`.

### Rolling out signed uploads

1. **Receiver first.** Before deploying the updated API to a service with old
   clients, record the operator-approved rollout instant once, in UTC. Supply
   `-TelemetryRolloutUtc "<original-UTC-instant>"` to both preview and deploy
   commands below, and supply the old verifier from approved secret storage via
   `TELEMETRY_SERVICE_SECRET`. For a code-only rollout, set `TelemetryRolloutUtc`
   and retain the existing `TelemetrySecret` Key Vault reference **before** the
   code goes live. Use the same instant on every instance and in drift settings.
   A new v2-only deployment needs neither setting. When an existing site has
   a legacy verifier but no rollout instant, the script requires an explicit
   instant or `-DisableLegacyUploads` rather than silently cutting off clients.
2. **Upgrade the importers.** New packages contain the endpoint only. They never
   downgrade on rejection. In **Reporting clients → Upload method**, distinguish
   legacy rows (including pre-version records) from v2. The first v2 report
   starts a separate ID; old history and annotations are not linked. Counts of
   IDs can therefore exceed the number of installations.
3. **Do not restart the clock.** `deploy.ps1` retains an existing site's instant
   and refuses changes. Use that original value when rebuilding. Legacy support
   ends automatically at exactly `rollout + 90 days`, not 90 days after any
   restart or last upload. Upgrade old importers before then or their reports
   get `401`; importing continues. Redeploy with `-DisableLegacyUploads` to
   remove both settings, remove the drift parameter and retire the old vault
   secret and obsolete package-build secret separately.

### Preview the deployment

From the repository root, **only during the transition**, set the verifier for the current PowerShell process:

```pwsh
$env:TELEMETRY_SERVICE_SECRET = "<existing-importer-StatsApiSecret>"
```

Run an ARM what-if before provisioning:

```pwsh
.\infra\TelemetryService\deploy.ps1 `
  -SubscriptionId "<subscription-id>" `
  -Tenant "<tenant-domain-or-id>" `
  -Location "<azure-region>" `
  -ResourceGroupName "<resource-group-name>" `
  -WebAppName "<globally-unique-app-service-name>" `
  -NamePrefix "<short-resource-prefix>" `
  -VnetAddressPrefix "<vnet-cidr>" `
  -AppIntegrationSubnetPrefix "<app-service-subnet-cidr>" `
  -PrivateEndpointSubnetPrefix "<private-endpoint-subnet-cidr>" `
  -WhatIf
```

The preview does not create or change the Entra application. It uses the
client ID the existing site is configured for (or `-AzureAdClientId`), or a
synthetic one for a new deployment, and warns if that registration no longer
exists or if the existing site still runs on Linux.

### Deploy or redeploy

Run the same command without `-WhatIf`:

```pwsh
.\infra\TelemetryService\deploy.ps1 `
  -SubscriptionId "<subscription-id>" `
  -Tenant "<tenant-domain-or-id>" `
  -Location "<azure-region>" `
  -ResourceGroupName "<resource-group-name>" `
  -WebAppName "<globally-unique-app-service-name>" `
  -NamePrefix "<short-resource-prefix>" `
  -VnetAddressPrefix "<vnet-cidr>" `
  -AppIntegrationSubnetPrefix "<app-service-subnet-cidr>" `
  -PrivateEndpointSubnetPrefix "<private-endpoint-subnet-cidr>"

Remove-Item Env:TELEMETRY_SERVICE_SECRET -ErrorAction SilentlyContinue
```

The deployment is idempotent. Reusing the same values updates the existing
resources and republishes the current application. Use
`-SkipApplicationPublish` to update only infrastructure and Entra configuration.

The script:

1. checks the Azure context and App Service hostname;
2. registers required Azure resource providers;
3. updates the single-tenant Entra SPA/API registration the existing site is
   configured for (or the one named by `-AzureAdClientId`) and assigns the
   current user the `Telemetry.Dashboard.Read` role. Only a *new* deployment
   creates a registration — see below if it has been deleted;
4. with `-ReplaceLinuxWebApp`, deletes an existing Linux site and its plan so
   they can be re-created on Windows — see below;
5. deploys the ARM template, including non-enforcing App Service
   Authentication and the MISE v2 settings, using a temporary parameters file
   that is deleted afterward;
6. during the legacy transition, stores the verifier in private Key Vault;
7. builds and ZIP-deploys the application using Entra authentication;
8. verifies health, application authorization, EasyAuth configuration and
   runtime version, the MISE settings and Windows hosting, Cosmos/Key Vault
   network isolation, private endpoints and any legacy Key Vault reference.

Tenant admin consent might need to be granted manually after deployment. The
assigned dashboard user can otherwise be prompted for delegated
`Telemetry.Read` consent on first sign-in.

> Deploying `azuredeploy.json` directly provisions only Azure resources. Use
> `deploy.ps1` for the complete Entra configuration, secure secret handling,
> application publication and verification workflow.

#### If the app registration has been deleted

A deployment is tied to its app registration's client ID: the site's settings,
user role assignments, consent and any compliance tracking all refer to it. If
that registration no longer exists — for example because a compliance process
deleted it — the script **stops** instead of creating a replacement, because a
replacement has a new client ID and silently restarts everything tied to the
old one. Either:

- restore it (Microsoft Entra ID → App registrations → Deleted applications;
  deleted registrations are kept for 30 days) and re-run;
- re-run with `-AzureAdClientId <client-id>` to use another existing
  registration; or
- re-run with `-AllowNewEntraApplication` to create a replacement
  deliberately, then assign the `Telemetry.Dashboard.Read` role to the
  dashboard's users again.

#### Moving an existing Linux deployment to Windows

The template deploys a Windows App Service (see
[MISE compliance](#mise-compliance--current-status)). An App Service cannot
change operating system, so an existing Linux site has to be deleted and
re-created with the **same name**, because deployed importers post to that
hostname. The script refuses to do that unless asked: run the deploy command
above with `-ReplaceLinuxWebApp` added. It then:

1. checks, while nothing has been changed, that no management lock would stop
   the deletion part-way, that the plan hosts no other app, and that App
   Service accepts `WEBSITE_LOAD_FIRST_PARTY_AUTH` on the subscription;
2. records role assignments scoped to the site itself — typically the CI
   deployment identity's Website Contributor — so it can restore them. The
   record includes any Azure RBAC ABAC condition and condition version, and is
   written to the gitignored `artifacts/TelemetryService-state/` folder before the
   first destructive step;
3. deletes the old site's managed-identity role assignments on Key Vault and
   Cosmos DB (the replacement gets a new identity, and ARM will not repoint an
   existing assignment at it), disconnects the site from its subnet (deleting
   an app that is still integrated can leave the subnet unusable for the
   replacement), then deletes the site and its plan;
4. deploys the Windows plan and site, restores the recorded role assignments,
   and publishes and verifies as usual.

The service is unavailable from step 3 until the deployment completes.
Importers treat a failed upload as non-fatal and do not record it, so their
next cycle sends again. The old site's deployment history and logs do not
survive the replacement.

If the replacement fails after the old site has been deleted, re-run the same
command. The script detects the resume record for that subscription, resource
group and site, reuses its expected Entra client ID, restores the captured
site-scoped role assignments after the Windows site exists, and deletes the
record only after the restore succeeds. If the old empty Linux plan survived,
the re-run deletes it before deploying; if the plan still hosts any app, the
script refuses to continue. A conflicting `-AzureAdClientId` is an error,
because changing the client ID during a resume would recreate the app
registration problem this deployment guard prevents. `-WhatIf` remains
read-only: it reports that a resume record or leftover Linux plan exists, but
does not delete plans, create role assignments or change Entra.

The resume record is operational state, not source: it may contain real Azure
resource IDs and principal IDs, so keep it in `artifacts/TelemetryService-state/`
where the repository `.gitignore` excludes it. Delete it by hand only after
verifying the replacement site has the intended role assignments.

Azure CLI 2.87 changed `az webapp show` / `az webapp list` so the site's plan
resource ID can appear as `serverFarmId` instead of the older
`appServicePlanId`. `deploy.ps1` accepts both shapes, plus
`properties.serverFarmId`, so the replacement preflight still works on newer
CLI builds.

After this change reaches `main`, the weekly `infra-drift.yml` Monday run is
expected to report drift until a maintainer runs
`deploy.ps1 -ReplaceLinuxWebApp`: the deployed Linux plan/site still have
Linux `kind`/`reserved` values, Linux runtime settings and no
`WEBSITE_LOAD_FIRST_PARTY_AUTH` setting while the template declares Windows
MISE v2 hosting. Running the replacement before the release creates the mirror
image: the live service becomes Windows while the released template still says
Linux. The `telemetry-service.yml` deploy job keeps working against the
existing Linux site before the replacement because the application change in
this PR is only a comment update; there are no project, hosting or `web.config`
changes.

If App Service has not enabled the subscription for first-party
authentication, step 1 stops the script with nothing changed. The Azure CLI
reports this only as `Operation returned an invalid status 'Bad Request'`. The
underlying App Service message, shown by `az webapp config appsettings set
… --debug` or in the ARM deployment error, is:

```text
AppSetting with name 'WEBSITE_LOAD_FIRST_PARTY_AUTH' is not allowed for subscription '<subscription-id>' because subscription is not marked as first party.
```

### MISE compliance — current status

The public repository intentionally keeps `Microsoft.Identity.Web` for its
portable, public NuGet restore path. **MISE itself cannot be referenced from
this repository**: `Microsoft.Identity.ServiceEssentials*` and
`Microsoft.IdentityModel.S2S` are published to an internal feed only (they 404
on nuget.org), and `telemetry-service.yml` builds on `ubuntu-latest` restoring
from nuget.org, so wiring an internal feed into a public repository's workflow
is not an option.

MISE therefore comes from the platform: App Service Authentication validates
every bearer token before the application sees it, and that validation is what
the KPI measures. The KPI requires **MISE v2**, which needs all three of:

| Requirement | Where it comes from |
| --- | --- |
| `WEBSITE_AAD_ENABLE_MISE=true` | Bicep app settings. |
| `WEBSITE_LOAD_FIRST_PARTY_AUTH=true` | Bicep app settings (`loadFirstPartyAuth`). App Service rejects it unless it has enabled the subscription for first-party authentication, which is a Microsoft-internal arrangement made with the App Service team, outside this repository. |
| A host where the first-party (MISE v2) modules are available | Windows App Service, in every public region. Linux support was still rolling out region by region and had not reached this service's region, which is why the service moved to Windows. |

**What went wrong before.** From August 2026 the service ran on Linux with only
`WEBSITE_AAD_ENABLE_MISE`. Tokens validated correctly, but App Service's
EasyAuth diagnostics recorded every validation as `MISEv1 enabled`, MISE
component version `1.37.0.0` — below the KPI's minimum — so the registration
stayed non-compliant through every KPI cycle until it was deleted. None of the
configuration fixes made in that period could have changed that. See
[`LESSONS-LEARNED.md`](LESSONS-LEARNED.md).

#### Verifying MISE v2 after deploying

A token validated by MISE v2 looks no different from one validated by MISE v1,
and App Service Authentication is invisible to the application's own telemetry,
so check the platform's diagnostics instead:

1. Send one request with a well-formed but unsigned token, so App Service
   Authentication records a validation failure (the application still answers
   `401`):

   ```pwsh
   $b64 = { param($s) [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($s)).TrimEnd('=').Replace('+', '-').Replace('/', '_') }
   $exp = [DateTimeOffset]::UtcNow.AddHours(1).ToUnixTimeSeconds()
   $jwt = (& $b64 '{"alg":"RS256","typ":"JWT","kid":"mise-probe"}') + '.' +
          (& $b64 "{`"aud`":`"api://<client-id>`",`"iss`":`"https://login.microsoftonline.com/<tenant-id>/v2.0`",`"exp`":$exp}") + '.c2ln'
   Invoke-WebRequest "https://<app>.azurewebsites.net/api/Telemetry/stats" -Headers @{ Authorization = "Bearer $jwt" } -SkipHttpErrorCheck | Select-Object StatusCode
   ```

2. A few minutes later, read the **EasyAuth** detector — in the portal,
   *Diagnose and solve problems* → *Authentication Configuration and
   Investigation Detector (EasyAuth)*, or from the command line:

   ```pwsh
   $site = az webapp show -g <resource-group> -n <app> --query id -o tsv
   $end = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:00Z')
   $start = (Get-Date).ToUniversalTime().AddHours(-6).ToString('yyyy-MM-ddTHH:mm:00Z')
   # Query parameters go in --url-parameters: on Windows, az is a batch file and cmd.exe would split
   # a URL at its '&'.
   az rest --method get --url "https://management.azure.com$site/detectors/EasyAuth" `
     --url-parameters api-version=2022-03-01 startTime=$start endTime=$end
   ```

   It reports the App Service Authentication version actually running and,
   for each failed validation, which MISE generation handled it. If it still
   says `MISEv1 enabled`, the first-party modules did not load: check the two
   app settings, the host, and that the site was restarted after they changed.
3. Sign in to the dashboard, so a real token is acquired and validated, then
   allow 3–5 days for the compliance pipeline to reflect it.

#### Key-discovery attribution (in-process validator)

The application validates tokens a second time itself, with
Microsoft.Identity.Web. What this repository guarantees there is that its key
discovery identifies the app registration, via the `appid` parameter described
in the auth-model section. That is a diagnosability improvement only — it is
explicitly **not** remediation for the compliance KPI, which also requires a
supported MISE version and uses a different attribution mechanism. Do not
record it as remediation.

To verify attribution after deploying:

1. Sign in to the dashboard and load both protected API endpoints, so token
   acquisition and key discovery occur together.
2. In Application Insights, confirm the outbound dependency URLs carry a query
   string:

   ```kusto
   AppDependencies
   | where TimeGenerated > ago(1d)
   | where Target has "login.microsoftonline.com"
   | project TimeGenerated, Data, ResultCode
   ```

   **Do not look for the literal `appid=` — you will not find it.** The
   dependency exporter redacts query strings, so a tagged request appears as
   `…/v2.0/.well-known/openid-configuration?*`. Presence of the `?` is the
   signal; the value is never recorded.

   **Expect a mix of tagged and untagged calls, and do not read the untagged
   ones as failure.** Microsoft.Identity.Web runs a second, independent
   `ConfigurationManager` through `AadIssuerValidator` to resolve the issuer,
   and that one is not ours to configure — it will always fetch without the
   parameter. A single token validation therefore produces both a tagged pair
   and a bare pair, side by side.

   So the check is: **does any `openid-configuration` call carry a `?`**. If
   one does, the metadata address is applied and the matching
   `discovery/v2.0/keys` call will carry it too, because Entra echoes the
   parameter into `jwks_uri`. If *none* of them do, over a window in which a
   token was definitely validated, then the address was lost — the most likely
   cause is a Microsoft.Identity.Web upgrade changing the post-configuration
   order, which `EntraKeyDiscoveryTests` is there to catch.

   A useful before/after form, which avoids all of the above ambiguity:

   ```kusto
   AppDependencies
   | where TimeGenerated > ago(7d)
   | where Target has "login.microsoftonline.com"
   | summarize total = count(), tagged = countif(Data contains "?") by bin(TimeGenerated, 1d)
   ```

Note that key discovery only happens on a cold start or when a cached
configuration expires, so a service with very little authenticated traffic emits
very little of this telemetry.

Do not change EasyAuth to require authentication globally without preserving
the anonymous signed-upload, health and public authentication-configuration
paths. Deployed importers do not send Entra tokens to the upload endpoint.

## Importer side — pointing an installation at this service

The importer reads the HTTPS endpoint from its `App.config` / Azure app settings
(see [`Common/Entities/Config/AppConfig.cs`](../AnalyticsEngine/Common/Entities/Config/AppConfig.cs)):

| Importer key | Set to |
| --- | --- |
| `StatsApiUrl` | Full POST URL of this service, e.g. `https://telemetry.example.com/api/Telemetry`. |

Reporting defaults on. To opt out, untick **Allow anonymous usage reporting**
in **Review & deploy** and redeploy. The latest applied configuration is checked
before signing. Successful reports are throttled to once a day.

The first upload creates an encrypted signing key in the existing `AnalyticsState`
table (`TelemetrySigning` partition, `v2` row), using the runtime app secret or
certificate for protection. Preserve both across redeployments, including their
access controls. Never copy this credential between installations. Clearing SQL
report history does not reset the ID. If storage or decryption fails (including
after a credential change), reporting fails without replacing the key or stopping
imports. Restore access or the original credential; if permanently lost, remove
only that signing row to start a **new anonymous installation** on the next due
upload. No extra Entra consent, Azure role or upload sign-in is required.

## Running locally

Visual Studio: open `TelemetryService.slnx`, set `Web.Server` as the startup
project, hit F5. The Vite dev server is launched automatically by
`Microsoft.AspNetCore.SpaProxy`.

From the CLI:

```pwsh
# Inside src/TelemetryService/Web.Server
dotnet run
```

Without a reachable Cosmos account the site still starts — the startup
container check runs as a hosted service, logs that it could not verify the
containers and carries on — but every telemetry read and write fails, so the
dashboard is only meaningful once user-secrets point at a dev Cosmos account
that has the database and containers described above.
