import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';

import { buildParameters } from './build-parameters.mjs';

const template = JSON.parse(readFileSync(new URL('../azuredeploy.json', import.meta.url), 'utf8'));
const deployment = template.resources.find(({ type }) => type === 'Microsoft.Resources/deployments');
const groupTemplate = deployment.properties.template;
const tenant = '00000000-0000-0000-0000-000000000000';
const actionGroupId = `/subscriptions/${tenant}/resourceGroups/contoso/providers/Microsoft.Insights/actionGroups/contoso-ops`;
const cosmosId = "[resourceId('Microsoft.DocumentDB/databaseAccounts', variables('cosmosAccountName'))]";
const workspaceId = "[resourceId('Microsoft.OperationalInsights/workspaces', variables('logAnalyticsName'))]";

test('default deployments and drift do not opt into History monitoring', () => {
  const defaults = {
    historyAlertActionGroupId: '',
    historyDataUsageThresholdGiB: 0,
    historyPartitionStatisticsMode: 'Off',
  };
  const drift = buildParameters('{}', tenant);
  for (const [name, value] of Object.entries(defaults)) {
    assert.equal(template.parameters[name]?.defaultValue, value);
    assert.equal(deployment.properties.parameters[name]?.value, `[parameters('${name}')]`);
    assert.equal(groupTemplate.parameters[name]?.defaultValue, value);
    assert.equal(drift.parameters[name]?.value, value);
  }
});

test('drift accepts collection without an alert but rejects incomplete or invalid alert settings', () => {
  const build = supplied => buildParameters(JSON.stringify(supplied), tenant).parameters;
  assert.equal(build({ historyPartitionStatisticsMode: 'Collect' }).historyPartitionStatisticsMode.value, 'Collect');
  const configured = build({
    historyAlertActionGroupId: actionGroupId,
    historyDataUsageThresholdGiB: 32,
    historyPartitionStatisticsMode: 'Alert',
  });
  assert.equal(configured.historyAlertActionGroupId.value, actionGroupId);
  assert.equal(configured.historyDataUsageThresholdGiB.value, 32);
  assert.equal(configured.historyPartitionStatisticsMode.value, 'Alert');
  assert.throws(() => build({ historyDataUsageThresholdGiB: 32 }), /requires historyAlertActionGroupId/);
  assert.throws(() => build({ historyPartitionStatisticsMode: 'Alert' }), /requires historyAlertActionGroupId/);
  assert.throws(() => build({ historyDataUsageThresholdGiB: -1 }), /historyDataUsageThresholdGiB/);
  assert.throws(() => build({ historyPartitionStatisticsMode: 'allLogs' }), /historyPartitionStatisticsMode/);
  assert.throws(() => build({ historyAlertActionGroupId: 'https://contoso.invalid' }), /historyAlertActionGroupId/);
});

test('uploaded history expires after one year, and nothing else expires', () => {
  const containers = groupTemplate.resources.filter(({ type }) =>
    type === 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers');
  assert.equal(containers.length, 3);
  assert.deepEqual(
    containers.filter(({ properties }) => 'defaultTtl' in properties.resource).map(({ properties }) => properties.resource.id),
    ["[variables('historyContainerName')]"]);
  const history = containers.find(({ properties }) => properties.resource.id === "[variables('historyContainerName')]");
  assert.equal(history.properties.resource.defaultTtl, "[variables('historyRetentionSeconds')]");
  assert.equal(groupTemplate.variables.historyRetentionSeconds, '[mul(mul(mul(365, 24), 60), 60)]');
});

test('the byte budget uses a History-only platform metric', () => {
  const rule = groupTemplate.resources.find(({ type }) => type === 'Microsoft.Insights/metricAlerts');
  assert.ok(rule);
  assert.equal(rule.condition, "[greater(parameters('historyDataUsageThresholdGiB'), 0)]");
  assert.deepEqual(rule.properties.scopes, [cosmosId]);
  assert.deepEqual(rule.properties.actions, [{ actionGroupId: "[parameters('historyAlertActionGroupId')]" }]);
  const [criterion] = rule.properties.criteria.allOf;
  assert.equal(criterion.metricName, 'DataUsageV2');
  assert.equal(criterion.timeAggregation, 'Maximum');
  assert.equal(criterion.threshold, "[mul(parameters('historyDataUsageThresholdGiB'), 1073741824)]");
  assert.deepEqual(criterion.dimensions, [
    { name: 'DatabaseName', operator: 'Include', values: ["[variables('cosmosDatabaseName')]"] },
    { name: 'CollectionName', operator: 'Include', values: ["[variables('historyContainerName')]"] },
  ]);
});

test('partition diagnostics opt in separately and send only statistics to the existing workspace', () => {
  const setting = groupTemplate.resources.find(({ type, name }) =>
    type === 'Microsoft.Insights/diagnosticSettings' && name === 'telemetry-history-partition-statistics');
  assert.ok(setting);
  assert.equal(setting.condition, "[not(equals(parameters('historyPartitionStatisticsMode'), 'Off'))]");
  assert.equal(setting.scope, cosmosId);
  assert.deepEqual(setting.properties, {
    workspaceId,
    logAnalyticsDestinationType: 'Dedicated',
    logs: [{ category: 'PartitionKeyStatistics', enabled: true }],
  });
});

test('the partition alert is scoped to reported History sizes and does not send keys to receivers', () => {
  const rule = groupTemplate.resources.find(({ type }) => type === 'Microsoft.Insights/scheduledQueryRules');
  assert.ok(rule);
  assert.equal(rule.condition, "[equals(parameters('historyPartitionStatisticsMode'), 'Alert')]");
  assert.deepEqual(rule.properties.scopes, [workspaceId]);
  assert.deepEqual(rule.properties.actions, { actionGroups: ["[parameters('historyAlertActionGroupId')]"] });
  assert.equal(rule.properties.skipQueryValidation, false);
  const [criterion] = rule.properties.criteria.allOf;
  assert.equal(criterion.dimensions, undefined);
  assert.equal(criterion.metricMeasureColumn, 'SizeKb');
  assert.equal(criterion.timeAggregation, 'Maximum');
  assert.equal(criterion.threshold, '[mul(mul(14, 1024), 1024)]');
  assert.match(criterion.query, /CDBPartitionKeyStatistics.*\| where _ResourceId =~ "\{0\}".*\| where DatabaseName == "\{0\}" and CollectionName == "\{1\}"/s);
  assert.match(criterion.query, /\| summarize arg_max\(SizeKb, TimeGenerated\).*\| where isnotnull\(SizeKb\).*\| project TimeGenerated, SizeKb/s);
  assert.ok(criterion.query.includes(cosmosId.slice(1, -1)));
  assert.match(criterion.query, /variables\('cosmosDatabaseName'\), variables\('historyContainerName'\)/);
  assert.doesNotMatch(criterion.query, /\bPartitionKey\b/);
});
