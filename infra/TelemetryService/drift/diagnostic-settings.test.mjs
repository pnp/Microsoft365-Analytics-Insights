import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';

import { buildParameters } from './build-parameters.mjs';

const template = JSON.parse(readFileSync(new URL('../azuredeploy.json', import.meta.url), 'utf8'));
const deployment = template.resources.find(({ type }) => type === 'Microsoft.Resources/deployments');
const resources = deployment.properties.template.resources;
const diagnostics = resources.filter(({ type, name }) =>
  type === 'Microsoft.Insights/diagnosticSettings' && name !== 'telemetry-history-partition-statistics');
const tenant = '00000000-0000-0000-0000-000000000000';

test('platform diagnostics are opt-in at deployment and drift-check scope', () => {
  const setting = 'enablePlatformDiagnostics';
  assert.equal(template.parameters[setting]?.defaultValue, false);
  assert.equal(deployment.properties.parameters[setting]?.value, `[parameters('${setting}')]`);
  assert.equal(deployment.properties.template.parameters[setting]?.defaultValue, false);
  assert.equal(buildParameters('{}', tenant).parameters[setting]?.value, false);
  assert.equal(buildParameters('{"enablePlatformDiagnostics":true}', tenant).parameters[setting]?.value, true);
  assert.throws(() => buildParameters('{"enablePlatformDiagnostics":"true"}', tenant),
    /enablePlatformDiagnostics must be a boolean/);
});

test('the opt-in routes only selected audit categories for all three resources to the existing workspace', () => {
  const byProvider = {
    'Microsoft.KeyVault/vaults': 'AuditEvent',
    'Microsoft.DocumentDB/databaseAccounts': 'ControlPlaneRequests',
    'Microsoft.Web/sites': 'AppServiceAuditLogs',
  };
  const workspace = resources.find(({ type }) => type === 'Microsoft.OperationalInsights/workspaces');
  assert.equal(diagnostics.length, Object.keys(byProvider).length);
  for (const [provider, category] of Object.entries(byProvider)) {
    const target = resources.find(({ type }) => type === provider);
    const setting = diagnostics.find(({ scope }) =>
      scope === `[resourceId('${provider}', ${target.name.slice(1, -1)})]`);
    assert.ok(setting, `${provider} has a resource-scoped diagnostic setting`);
    assert.equal(setting.condition, "[parameters('enablePlatformDiagnostics')]");
    assert.equal(setting.properties.workspaceId,
      `[resourceId('Microsoft.OperationalInsights/workspaces', ${workspace.name.slice(1, -1)})]`);
    assert.deepEqual(setting.properties.logs, [{ category, enabled: true }]);
    assert.equal(setting.properties.metrics, undefined);
  }
});
