import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { test } from 'node:test';
import { releaseChannel, requireReleaseValidation, testShards, validationMode } from './ci.mjs';

test('PRs use local validation, including release PRs and attempted full-suite opt-ins', () => {
  for (const ref of ['refs/pull/42/merge', 'refs/heads/main', 'refs/heads/dev']) {
    for (const stableRelease of [false, true]) {
      assert.equal(validationMode({ eventName: 'pull_request', ref, stableRelease }), 'local');
    }
  }
});

test('only an opted-in stable pipeline on main can select the complete hosted suite', () => {
  for (const eventName of ['push', 'workflow_dispatch']) {
    assert.equal(validationMode({ eventName, ref: 'refs/heads/main', stableRelease: true }), 'stable');
    for (const ref of ['refs/heads/dev', 'refs/heads/net10', 'refs/heads/feature/contoso', 'refs/tags/contoso']) {
      assert.throws(() => validationMode({ eventName, ref, stableRelease: true }), /reserved for stable releases/);
    }
    for (const stableRelease of [false, 'true', undefined]) {
      assert.throws(() => validationMode({ eventName, ref: 'refs/heads/main', stableRelease }), /reserved for stable releases/);
    }
  }
  assert.throws(() => validationMode({ eventName: 'schedule', ref: 'refs/heads/main', stableRelease: true }), /reserved for stable releases/);
});

test('stable publication requires a successful suite, while testing builds require it to be skipped', () => {
  for (const result of ['success', 'failure', 'cancelled', 'skipped', '']) {
    for (const ref of ['refs/heads/main', 'refs/heads/dev', 'refs/tags/main']) {
      const expected = ref === 'refs/heads/main' ? 'success' : 'skipped';
      if (result === expected) assert.equal(requireReleaseValidation({ ref, result }), releaseChannel(ref));
      else assert.throws(() => requireReleaseValidation({ ref, result }), /Release validation must be/);
    }
  }
  for (const ref of [undefined, '', 'main']) {
    assert.throws(() => requireReleaseValidation({ ref, result: 'skipped' }), /fully qualified branch or tag ref/);
  }
});

test('only the main branch itself is stable, not a tag or branch whose short name looks like it', () => {
  assert.equal(releaseChannel('refs/heads/main'), 'stable');
  for (const ref of ['refs/tags/main', 'refs/heads/dev', 'refs/heads/mainline', 'refs/heads/feature/main', 'refs/heads/main/hotfix']) {
    assert.equal(releaseChannel(ref), 'testing', ref);
  }
  for (const ref of [undefined, '', 'main', 'heads/main', 'refs/pull/42/merge']) {
    assert.throws(() => releaseChannel(ref), /fully qualified branch or tag ref/, String(ref));
  }
});

test('workflow commands handle boolean inputs and fail closed before creating an unvalidated stable release', () => {
  const script = fileURLToPath(new URL('./ci.mjs', import.meta.url));
  const run = (command, env) => execFileSync(process.execPath, [script, command], {
    env: { ...process.env, ...env },
    encoding: 'utf8',
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  assert.equal(run('validation', { CI_EVENT: 'pull_request', CI_REF: 'refs/pull/42/merge', STABLE_RELEASE: 'false' }).trim(), 'full_suite=false');
  assert.equal(run('validation', { CI_EVENT: 'push', CI_REF: 'refs/heads/main', STABLE_RELEASE: 'true' }).trim(), 'full_suite=true');
  assert.throws(() => run('validation', { CI_EVENT: 'push', CI_REF: 'refs/heads/main', STABLE_RELEASE: 'false' }), /reserved for stable releases/);
  assert.equal(run('release', { CI_REF: 'refs/heads/main', TEST_RESULT: 'success' }), 'stable=true\n');
  assert.throws(() => run('release', { CI_REF: 'refs/heads/main', TEST_RESULT: 'skipped' }), /Release validation must be success/);
  assert.equal(run('release', { CI_REF: 'refs/heads/dev', TEST_RESULT: 'skipped' }), 'stable=false\n');
  assert.throws(() => run('release', { CI_REF: 'refs/heads/dev', TEST_RESULT: 'failure' }), /Release validation must be skipped/);
  assert.equal(run('release', { CI_REF: 'refs/tags/main', TEST_RESULT: 'skipped' }), 'stable=false\n');
  assert.throws(() => run('release', { CI_REF: 'refs/tags/main', TEST_RESULT: 'success' }), /Release validation must be skipped/);
});

function matches(filter, name) {
  return filter.split('&').every(part => part.replace(/^\(|\)$/g, '').split('|').some(predicate => {
    const [, operator, value] = /^FullyQualifiedName(!~|~)(.+)$/.exec(predicate);
    const contains = name.toLowerCase().includes(value.toLowerCase());
    return operator === '~' ? contains : !contains;
  }));
}

test('shards are exhaustive and disjoint, including overlapping names and future namespaces', () => {
  const cases = [
    ['Tests.UnitTests.DemoGeneratorTests.Generates', 'demo'],
    ['Tests.UnitTests.DemoCopilotMigrationTests.Upgrades', 'demo'],
    ['Tests.UnitTests.CopilotMigrationTests.Upgrades', 'migrations'],
    ['Tests.UnitTests.UpgradeFromStableTests.Upgrades', 'migrations'],
    ['Tests.UnitTests.CopilotAdoptionTests.Scores', 'reports'],
    ['Tests.UnitTests.LicenceActivityTests.Loads', 'reports'],
    ['Tests.UnitTests.TeamsTests.Loads', 'core'],
    ['Future.Namespace.NewFeatureTests.Works', 'core'],
  ];
  for (const [name, expected] of cases) {
    assert.deepEqual(testShards().filter(shard => matches(shard.filter, name)).map(shard => shard.name), [expected]);
  }
});

test('a step that runs in one shard names a shard that exists, or it would silently never run', () => {
  const workflow = readFileSync(new URL('../workflows/tests.yml', import.meta.url), 'utf8');
  const gated = [...workflow.matchAll(/matrix\.name == '([^']+)'/g)].map(match => match[1]);
  assert.ok(gated.length > 0, 'The parser no longer finds the shard-gated steps in tests.yml.');
  const shards = testShards().map(shard => shard.name);
  for (const name of gated) assert.ok(shards.includes(name), `tests.yml gates a step on "${name}", which is not a shard.`);
});
