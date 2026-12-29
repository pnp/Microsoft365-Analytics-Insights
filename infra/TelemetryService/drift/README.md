# Azure configuration drift detection

Detects when the deployed telemetry-service resource group no longer matches
[`../resources.bicep`](../resources.bicep).

## Why

Inspect the deployed state as well as the template. Examples of what this check can catch:

| Drift | Effect | Observable symptom |
| --- | --- | --- |
| `siteConfig.alwaysOn` is `false` when the template expects `true` | The app can cold-start after idle | Intermittently slow first request |
| EasyAuth `defaultAuthorizationPolicy.allowedApplications` is unexpectedly empty | Authorised callers cannot access protected routes | A `403` for an otherwise valid caller; a public health probe does not exercise this policy. |

## How it works

On infrastructure pull requests, the workflow builds `main.bicep` (which includes
`resources.bicep`) with the pinned Bicep CLI and compares the parsed JSON with
`azuredeploy.json`, the file `deploy.ps1` deploys. This check needs no Azure sign-in.
After editing Bicep, run `az bicep build --file main.bicep --outfile azuredeploy.json`
from `infra/TelemetryService` using the workflow's `BICEP_VERSION`, and commit the output.

[`../../../.github/workflows/infra-drift.yml`](../../../.github/workflows/infra-drift.yml) runs
weekly and on demand:

1. `az deployment group what-if` diffs the committed template against the deployed resource group.
   **This is read-only.** ARM computes the diff server-side; nothing is deployed.
2. `filter-what-if.mjs` removes the differences that are expected (see below) and turns the rest into
   a job summary.
3. The job fails if anything is left.

There is deliberately **no** remediation step. Review whether a difference is intentional before
authorising a deployment to change it.

## Configuration

No environment identifiers are committed — this repository is public. Everything comes from
repository secrets and variables, reusing what `telemetry-service.yml` already needs:

| Kind | Name | Purpose |
| --- | --- | --- |
| Secret | `AZURE_CLIENT_ID` / `AZURE_TENANT_ID` / `AZURE_SUBSCRIPTION_ID` | OIDC federated sign-in. Already configured for deployment. |
| Variable | `TELEMETRY_RESOURCE_GROUP` | Resource group to compare against. Already configured for deployment. |
| Variable | `TELEMETRY_INFRA_PARAMETERS` | **New.** The non-secret template parameters, as a JSON object. |

`TELEMETRY_INFRA_PARAMETERS` holds the values the resource group was deployed with:

```json
{
  "location": "<region>",
  "webAppName": "<app service name>",
  "namePrefix": "<prefix>",
  "vnetAddressPrefix": "<virtual network CIDR>",
  "appIntegrationSubnetPrefix": "<App Service integration subnet CIDR>",
  "privateEndpointSubnetPrefix": "<private endpoint subnet CIDR>",
  "azureAdClientId": "<app registration client id>",
  "loadFirstPartyAuth": true,
  "enablePlatformDiagnostics": false
}
```

When accepting old importers, include `telemetryRolloutUtc` with the **original** rollout
instant (`yyyy-MM-ddTHH:mm:ssZ`). Omit it for signed-only deployments.
The workflow adds `azureAdTenantId` from `AZURE_TENANT_ID`, and a **placeholder** for the
`@secure()` `telemetrySecret` parameter — its real value lives only in Key Vault, and `what-if`
cannot read the deployed secret to compare against in any case. The resulting difference on the
secret resource is suppressed by the ignore rules.

The conversion into ARM's `{"name": {"value": …}}` form is done by
[`build-parameters.mjs`](./build-parameters.mjs), which is unit tested — including a check that
every non-secure `param` declared in `resources.bicep` is actually supplied, so adding a parameter
to the template fails a pull request rather than silently breaking the weekly run.

The credential needs only **Reader** on the resource group plus
`Microsoft.Resources/deployments/whatIf/action`. It does not need Contributor; if you are reusing
the deployment credential it already has more than enough.

If either variable is unset the job logs a notice and skips, so a fork never sees a red check.

### Optional platform audit logs

Before deploying with `-EnablePlatformDiagnostics`, review access to the existing telemetry Log
Analytics workspace and expected ingestion costs. The deployment identity needs
`Microsoft.Insights/diagnosticSettings/write` on the Key Vault, Cosmos DB account and App Service.
The switch sends Key Vault `AuditEvent`, Cosmos `ControlPlaneRequests` and App Service
`AppServiceAuditLogs` (publishing sign-ins) to that workspace. The entries can contain audit
metadata such as resource names and caller details. The setting does not opt into Cosmos query
logging, telemetry request or payload logging, or App Service HTTP logs.

After an authorised deployment, set `enablePlatformDiagnostics` to `true` in
`TELEMETRY_INFRA_PARAMETERS` so the drift check expects the settings. The default is `false`;
omitting the deployment switch does not remove settings from an earlier incremental deployment.
To stop collection, remove only the `telemetry-platform-audit` setting from each resource and
restore the drift parameter to `false`. Previously collected data follows the workspace's retention.

### History retention

Uploaded history is kept for at most one year. The template sets `defaultTtl` on the `History` container
to 31,536,000 seconds, counted from each record's last write. The current record for each install and the
maintainer annotations have no expiry.

**The first infrastructure deployment with this setting permanently deletes history that is already more
than a year old**, including the records written without a partition key. Cosmos DB does it in the
background, and only restoring the account from a backup brings it back, so export anything that must be
kept before running `deploy.ps1`. The account is serverless, so these deletions are charged as request
units, most of them just after that first deployment. Merging the template changes nothing by itself: `telemetry-service.yml` deploys the application, not the
infrastructure. Until `deploy.ps1` has run, the weekly drift check reports the missing `defaultTtl`.

### Optional Cosmos History storage alerts

The new-write partition key does not redistribute history already written without a key, but that history
leaves with the one-year limit above. Monitor
`Telemetry` / `History` with two independent signals. Neither is enabled by default:

| Alert rule | Signal and threshold | Deployment options |
| --- | --- | --- |
| `telemetry-history-data-usage` | Cosmos account [`DataUsageV2`](https://learn.microsoft.com/en-us/azure/azure-monitor/reference/supported-metrics/microsoft-documentdb-databaseaccounts-metrics) (bytes), filtered to the exact database and container. Every 15 minutes it checks the maximum sample over 30 minutes. This is a storage budget, not a percent of a container quota or a partition measurement. | `-HistoryDataUsageThresholdGiB` (positive integer, chosen by the operator), plus `-HistoryAlertActionGroupId`. Zero, the default, does not create the rule. No diagnostics are needed for this metric. |
| `telemetry-history-largest-reported-partition` | Maximum reported [`SizeKb`](https://learn.microsoft.com/en-us/azure/azure-monitor/reference/tables/cdbpartitionkeystatistics) for this account, database and container in the last hour, checked hourly. The alert warns above 14 GiB (70% of the default 20 GiB logical partition limit, [as in Microsoft's example](https://learn.microsoft.com/en-us/azure/cosmos-db/how-to-alert-on-logical-partition-key-storage-size)). | `-HistoryPartitionStatisticsMode Alert`, after `Collect` and verification below, plus `-HistoryAlertActionGroupId`. |

The partition log is sampled and approximate; keys below 1 GB may not appear. The reference does
not specify how an undefined key is represented or guarantee it is emitted. The rule does not
try to identify it: it covers any **reported** large History partition, including the legacy one
if it is reported. Delayed or missing samples can leave the rule with no data. Silence does not
mean it is safe to keep writing to the legacy partition.

1. Approve an **existing** action group and review its receivers. Supply its resource ID out of
   band; the template creates no recipients, webhooks or external sinks. Check the `DataUsageV2`
   series with the two History filters in Metrics before choosing the budget. The metric rule
   does not send platform metrics to Log Analytics.
2. Before opting in to logs, review workspace access, retention and
   [Azure Monitor charges](https://azure.microsoft.com/pricing/details/monitor/) for log ingestion,
   retention and alert evaluations. Run `deploy.ps1` with `-HistoryPartitionStatisticsMode Collect`
   (default `Off`) to enable only the `PartitionKeyStatistics` category, in resource-specific
   mode, on the Cosmos account. Collection is **account-wide**, so the existing telemetry
   workspace can receive partition key values (including pseudonymous install IDs) and sizes from
   other containers too. The alert query later selects History and returns timestamps and sizes
   only, without key dimensions. This setting does not enable per-request, query or payload logging
   and is independent of `-EnablePlatformDiagnostics`.
3. Wait until `CDBPartitionKeyStatistics` exists on the
   [Analytics table plan](https://learn.microsoft.com/en-us/azure/azure-monitor/logs/logs-table-plans)
   and the filtered alert query can run in the workspace.
   [Azure creates the table on first ingestion](https://learn.microsoft.com/en-us/azure/azure-monitor/data-collection/diagnostic-settings);
   a quiet account may not emit any qualifying partitions. Then redeploy with mode `Alert` and
   the approved action group. The template does not skip query validation. Verify both rules in
   Azure Monitor, including the action group and [log rule health](https://learn.microsoft.com/en-us/azure/azure-monitor/alerts/log-alert-rule-health).
   Test delivery and confirm that the intended account emits the signals before relying on them.

The deployer needs read access to the targets and action group, rule write permissions
(`Microsoft.Insights/metricAlerts/write` and/or `Microsoft.Insights/scheduledQueryRules/write`),
and `Microsoft.Insights/diagnosticSettings/write` on Cosmos for log collection. The
[log rule uses the last editor's permissions](https://learn.microsoft.com/en-us/azure/azure-monitor/alerts/alerts-create-log-alert-rule#configure-alert-rule-details),
so create or update it with an identity that can query the workspace
(`Microsoft.OperationalInsights/workspaces/query/read`). Check workspace and rule health after
changing permissions. These are maintainer-side resources; customer installer prerequisites do
not change.

Set `historyDataUsageThresholdGiB`, `historyPartitionStatisticsMode` and `historyAlertActionGroupId`
in `TELEMETRY_INFRA_PARAMETERS` out of band to match the authorised deployment. To stop monitoring,
delete the applicable alert rule first and, if stopping log collection, remove only the
`telemetry-history-partition-statistics` diagnostic setting from the Cosmos account. Reset the drift
parameters accordingly. Omitting options on an incremental deployment does not delete previously
deployed resources. Collected logs follow workspace retention. These options do not change History
retention, move records, or change the service's upload or authentication behaviour.

## The ignore rules

[`drift-ignore.json`](./drift-ignore.json). Without them the check is red on day one and muted by day
two — the Key Vault secret value alone guarantees a permanent difference.

Each rule needs a `reason`. `propertyPath` is a JavaScript regular expression matched against the
flattened delta path, and `propertyChangeType` narrows a rule to one kind of difference. A rule with
no `propertyPath` suppresses the whole resource; that is a blind spot, and a test asserts none are
present.

The precision matters. Platform-injected `WEBSITE_*` app settings are suppressed **only** when they
are being *deleted* (the platform added something the template does not declare). A `WEBSITE_*`
setting the template does own being *modified* is still reported. A regression test covers
`WEBSITE_AAD_ENABLE_MISE`.

### Adding a rule

Prefer a property-specific rule over ignoring the affected resource.

1. Add the entry with a `reason` that explains *why the difference is expected*, not what it is.
2. Add a test to `filter-what-if.test.mjs` proving the rule suppresses what it should, and — if the
   rule is at all broad — that it does **not** suppress a neighbouring real difference.
3. `node --test`.

## Running the filter locally

The filter is pure and needs no Azure access, so it can be run against saved `what-if` output:

```bash
az deployment group what-if -g <rg> --template-file ../resources.bicep \
  --parameters @params.json --result-format FullResourcePayloads --no-pretty-print -o json > what-if.json

node filter-what-if.mjs what-if.json drift-ignore.json
node --test          # the filter's own tests
```

`what-if.json` contains subscription and resource-group identifiers, and — because the check runs with
`--result-format FullResourcePayloads` — full resource payloads including app settings. Do not commit
it or paste it into an issue.

The job summary is redacted, not anonymised. `shortenResourceId` trims each reported ID
to its provider-relative part, which can still contain resource names. String values are
redacted, but property paths, types, sizes, booleans and numbers are shown
(`alwaysOn: false -> true`). Do not copy deployment-specific summaries or raw settings
to public issues. There are regression tests for the value rendering.
