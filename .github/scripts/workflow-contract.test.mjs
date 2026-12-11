import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { test } from 'node:test';
import { broadlyScopedSecrets, contractProblems, jobs, triggers } from './workflow-contract.mjs';

const read = relative => readFileSync(new URL(relative, import.meta.url), 'utf8');
const real = () => ({
  workflows: Object.fromEntries(readdirSync(new URL('../workflows/', import.meta.url))
    .filter(name => name.endsWith('.yml')).map(name => [name, read(`../workflows/${name}`)])),
});

// The real files with one workflow's text changed. The change must really change it: a fixture that stops matching
// the file would otherwise keep "proving" a drift that is no longer there.
function drifted(workflow, from, to) {
  const { workflows } = real();
  const changed = workflows[workflow].replace(from, to);
  assert.notEqual(changed, workflows[workflow], `The fixture no longer matches ${workflow}.`);
  return { workflows: { ...workflows, [workflow]: changed } };
}

function problemsMatching(input, expected, total = 1) {
  const problems = contractProblems(input);
  assert.equal(problems.length, total, problems.join('\n'));
  assert.ok(problems.some(problem => expected.test(problem)), problems.join('\n'));
}

const onlyProblem = (input, expected) => problemsMatching(input, expected, 1);

test('the real workflows keep PRs lightweight and gate stable publication', () => {
  assert.deepEqual(contractProblems(real()), []);
});

test('the parser reads what the contract relies on from the real files', () => {
  const { workflows } = real();
  assert.ok(triggers(workflows['ci.yml']).push.paths.includes('.nvmrc'));
  assert.deepEqual(triggers(workflows['ci.yml']).push.branches, ['main']);
  assert.deepEqual(Object.keys(triggers(workflows['pr.yml'])), ['workflow_dispatch']);
  assert.equal(triggers(workflows['tests.yml']).pull_request.filtered, false);
  assert.equal(triggers(workflows['secret-scan.yml']).pull_request.filtered, false);
  const tests = jobs(workflows['tests.yml']);
  assert.equal(tests.test_dotnet.check, 'test_dotnet (Release)');
  assert.equal(tests.test_aitracker.check, 'test_aitracker');
  assert.deepEqual(tests.test_dotnet.needs, ['setup_tests', 'test_aitracker', 'build_tests', 'test_shards', 'test_portal']);
  assert.equal(tests.setup_tests.steps.find(step => step.id === 'validation').env.CI_REF, '${{ github.ref }}');
  assert.equal(jobs(workflows['ci.yml']).tests.inputs.stable_release, 'true');
  assert.equal(jobs(workflows['secret-scan.yml']).gitleaks.check, 'gitleaks');
});

test('the secret scan covers commits introduced by the push or pull request', () => {
  const workflow = real().workflows['secret-scan.yml'];
  assert.match(workflow, /PR_BASE_SHA: \$\{\{ github\.event\.pull_request\.base\.sha \}\}/);
  assert.match(workflow, /PR_HEAD_SHA: \$\{\{ github\.event\.pull_request\.head\.sha \}\}/);
  assert.match(workflow, /base_sha="\$BEFORE_SHA"/);
  assert.match(workflow, /git merge-base "origin\/\$DEFAULT_BRANCH" "\$GITHUB_SHA"/);
  assert.match(workflow, /--log-opts "\$base_sha\.\.\$head_sha"/);
});

test('automatic packaging, benchmarks and telemetry PR tests cannot creep back in', () => {
  onlyProblem(drifted('pr.yml', '  workflow_dispatch:', '  pull_request:'), /pr\.yml must run on demand only/);
  onlyProblem(drifted('usage-report-coverage-benchmark.yml', '  workflow_dispatch:', '  push:\n  workflow_dispatch:'), /benchmark\.yml must run on demand only/);
  onlyProblem(drifted('telemetry-service.yml', /^on:/m, 'on:\n  pull_request:'), /must not run workload tests on PRs/);
});

test('manual tests and non-stable reusable calls cannot start the full suite', () => {
  onlyProblem(drifted('tests.yml', '  workflow_call:', '  workflow_dispatch:\n  workflow_call:'), /only lightweight pull_request checks/);
  onlyProblem(drifted('ci.yml', "if: github.ref == 'refs/heads/main'", "if: github.ref != 'refs/heads/main'"), /only for stable main releases/);
  onlyProblem(drifted('ci.yml', 'stable_release: true', 'stable_release: false'), /stable_release=true/);
  onlyProblem(drifted('pr.yml', './.github/workflows/build-packages.yml', './.github/workflows/tests.yml'), /outside the stable release pipeline/);
  onlyProblem(drifted('ci.yml', 'branches: [main]', 'branches: [main, dev]'), /automatic releases must be restricted to main/);
});

test('workload runners and tracker steps cannot bypass the event/ref eligibility decision', () => {
  for (const id of ['build_tests', 'test_shards', 'test_portal']) {
    onlyProblem(drifted('tests.yml', new RegExp(`(^  ${id}:[\\s\\S]*?\\n    )if: [^\\r\\n]+`, 'm'), '$1if: true'),
      /must require stable full-suite eligibility before starting/);
  }
  onlyProblem(drifted('tests.yml', /(- name: Run AI Tracker tests\r?\n +)if: [^\r\n]+/, '$1if: true'), /Tracker step "Run AI Tracker tests" must require/);
  onlyProblem(drifted('tests.yml', 'STABLE_RELEASE: ${{ inputs.stable_release || false }}', 'STABLE_RELEASE: true'), /actual event, ref and stable-release input/);
  onlyProblem(drifted('tests.yml', 'run_full_suite: ${{ steps.validation.outputs.full_suite }}', 'run_full_suite: true'), /actual event, ref and stable-release input/);
});

test('testing-build skips are explicit and a release cannot mutate assets before validating the real test result', () => {
  onlyProblem(drifted('ci.yml', 'if: always() && !cancelled()', 'if: !cancelled()'), /handle skipped testing-build validation explicitly/);
  onlyProblem(drifted('ci.yml', 'TEST_RESULT: ${{ needs.tests.result }}', 'TEST_RESULT: success'), /actual branch and hosted test result/);
  const input = real();
  const text = input.workflows['ci.yml'];
  const guard = text.match(/^ {6}- name: Require stable-release validation\r?\n[\s\S]*?run: node \.github\/scripts\/ci\.mjs release >> "\$GITHUB_OUTPUT"\r?\n/m)?.[0];
  assert.ok(guard, 'The fixture no longer matches ci.yml.');
  input.workflows['ci.yml'] = text.replace(guard, '').replace('      - name: Download candidate', `${guard}      - name: Download candidate`);
  onlyProblem(input, /Release creation\/publication must first require/);
});

test('a release\'s channel comes from the gate\'s full-ref decision, never the short ref name a tag can share', () => {
  const channel = /never github\.ref_name/;
  onlyProblem(drifted('ci.yml', "prerelease: ${{ steps.gate.outputs.stable != 'true' }}", "prerelease: ${{ github.ref_name != 'main' }}"), channel);
  onlyProblem(drifted('ci.yml', "name: ${{ steps.gate.outputs.stable == 'true' && 'Stable' || 'Testing' }} build", "name: ${{ github.ref_name == 'main' && 'Stable' || 'Testing' }} build"), channel);
  onlyProblem(drifted('ci.yml', "IS_STABLE: ${{ steps.gate.outputs.stable == 'true' }}", "IS_STABLE: ${{ github.ref == 'refs/heads/main' }}"), channel);
  onlyProblem(drifted('ci.yml', 'run: gh release edit', 'run: test "$GITHUB_REF_NAME" = main && gh release edit'), channel);
  onlyProblem(drifted('ci.yml', 'id: gate', 'id: validation'), channel);
  problemsMatching(drifted('ci.yml', 'run: node .github/scripts/ci.mjs release >> "$GITHUB_OUTPUT"', 'run: node .github/scripts/ci.mjs release'), channel, 2);
});

test('secret scans cover every push, and never discard a queued commit range', () => {
  for (const filter of ['branches: [main, dev, net10]', 'branches-ignore: [dependabot/**]', 'tags: [v*]', 'paths-ignore: [docs/**]']) {
    onlyProblem(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, `  push:\n    ${filter}\n`), /must run on every push, unfiltered/);
  }
  onlyProblem(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, ''), /must run on every push, unfiltered/);
  onlyProblem(drifted('secret-scan.yml', 'github.event.pull_request.number || github.run_id', 'github.event.pull_request.number || github.ref'), /never queue away a pushed commit range/);
  onlyProblem(drifted('secret-scan.yml', "cancel-in-progress: ${{ github.event_name == 'pull_request' }}", 'cancel-in-progress: true'), /cancel only superseded PR scans/);
});

test('losing a build trigger altogether is reported', () => {
  onlyProblem(drifted('ci.yml', /^ {2}push:/m, '  schedule:'), /^ci\.yml does not start on a push/);
});

test('a renamed required check is reported, because branch protection waits for the exact name', () => {
  onlyProblem(drifted('tests.yml', 'name: test_dotnet (Release)', 'name: test_dotnet (Debug)'), /no longer reports the required status check "test_dotnet \(Release\)"/);
  // Renaming a job's id renames its check, and leaves the job outside the aggregate's needs as well.
  problemsMatching(drifted('tests.yml', /^ {2}test_aitracker:/m, '  test_ai_tracker:'), /required status check "test_aitracker"/, 2);
  onlyProblem(drifted('secret-scan.yml', 'name: gitleaks', 'name: secret scan'), /required status check "gitleaks"/);
});

test('a path filter on a required workflow is reported, because the check would never report on other pull requests', () => {
  const filtered = drifted('tests.yml', /(^ {2}pull_request:\r?\n {4}types: .*\r?\n)/m, '$1    paths:\n      - src/**\n');
  onlyProblem(filtered, /^tests\.yml filters its pull_request trigger by path/);
  onlyProblem(drifted('secret-scan.yml', /^ {2}pull_request:/m, '  pull_request:\n    paths-ignore:\n      - docs/**'), /^secret-scan\.yml filters its pull_request trigger by path/);
  problemsMatching(drifted('tests.yml', /^ {2}pull_request:/m, '  pull_request_target:'), /^tests\.yml does not run on pull_request/, 2);
});

test('the aggregate check cannot be skipped into a pass, and waits for every job', () => {
  onlyProblem(drifted('tests.yml', 'if: always() && needs.setup_tests.result', 'if: needs.setup_tests.result'), /no always\(\) in its condition/);
  onlyProblem(drifted('tests.yml', ', test_portal]', ']'), /job "test_portal" is not in the needs of "test_dotnet \(Release\)"/);
  onlyProblem(drifted('tests.yml', /^ {2}test_aitracker:/m, '  test_spfx:\n    runs-on: ubuntu-latest\n    steps: []\n\n  test_aitracker:'), /job "test_spfx" is not in the needs/);
});

test('no workflow hands a secret to every step of the workflow or of a job', () => {
  for (const name of readdirSync(new URL('../workflows/', import.meta.url)).filter(file => file.endsWith('.yml'))) {
    assert.deepEqual(broadlyScopedSecrets(read(`../workflows/${name}`)), [], name);
  }
});

test('a secret in workflow-level or job-level env is reported, and one in a step env is not', () => {
  const packages = read('../workflows/build-packages.yml');
  assert.match(packages, /^ {10}StatsApiSecret: \$\{\{ secrets\.STATSAPISECRET \}\}/m, 'The fixture needs a step-level secret.');
  const changed = (from, to) => {
    const text = packages.replace(from, to);
    assert.notEqual(text, packages, 'The fixture no longer matches build-packages.yml.');
    return text;
  };
  assert.deepEqual(broadlyScopedSecrets(changed(/^jobs:/m, 'env:\n  Storage: ${{ secrets.CONNECTIONSTRINGS_STORAGE }}\n\njobs:')),
    ['Storage: ${{ secrets.CONNECTIONSTRINGS_STORAGE }}']);
  assert.deepEqual(broadlyScopedSecrets(changed(/^( {4}runs-on: windows-2022\r?\n)/m, '$1    env:\n      ClientSecret: ${{ secrets.APP_CLIENTSECRET }}\n')),
    ['ClientSecret: ${{ secrets.APP_CLIENTSECRET }}']);
});
