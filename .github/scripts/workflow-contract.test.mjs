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
  onlyProblem(drifted('ci.yml', 'id: gate', 'id: validation'), channel);
  problemsMatching(drifted('ci.yml', 'run: node .github/scripts/ci.mjs release >> "$GITHUB_OUTPUT"', 'run: node .github/scripts/ci.mjs release'), channel, 2);
  // The publication command must be exact as well, so this drift breaks two rules.
  problemsMatching(drifted('ci.yml', 'run: gh release edit', 'run: test "$GITHUB_REF_NAME" = main && gh release edit'), channel, 2);
});

test('nothing can skip, or carry on past, the gate, the package checks or the asset verification', () => {
  const unconditional = /must run unconditionally \(no if:\)/;
  onlyProblem(drifted('ci.yml', /( {8}id: gate\r?\n)/, "$1        if: github.event_name == 'push'\n"), unconditional);
  onlyProblem(drifted('ci.yml', /(- name: Create verified release candidate\r?\n)/, '$1        if: always()\n'), unconditional);
  onlyProblem(drifted('ci.yml', /(- name: Download candidate and verify every asset\r?\n)/, '$1        if: false\n'), unconditional);
  onlyProblem(drifted('ci.yml', /(- name: Verify package contents\r?\n)/, "$1        if: vars.SKIP_PACKAGE_CHECK != 'true'\n"), unconditional);
  const tolerant = /may set continue-on-error/;
  onlyProblem(drifted('ci.yml', /( {8}id: gate\r?\n)/, '$1        continue-on-error: true\n'), tolerant);
  onlyProblem(drifted('ci.yml', /(- name: Download candidate and verify every asset\r?\n)/, "$1        continue-on-error: ${{ github.event_name == 'workflow_dispatch' }}\n"), tolerant);
  assert.deepEqual(contractProblems(drifted('ci.yml', /( {8}id: gate\r?\n)/, '$1        continue-on-error: false\n')), []);
});

test('a candidate is a draft that is not latest, and only a verified draft is published, as the gate decided', () => {
  const draft = /must be created as a draft that is not marked latest/;
  onlyProblem(drifted('ci.yml', 'draft: true', 'draft: false'), draft);
  onlyProblem(drifted('ci.yml', 'makeLatest: false', 'makeLatest: legacy'), draft);
  const publication = /Publication must run exactly gh release edit/;
  onlyProblem(drifted('ci.yml', '--latest="$IS_STABLE"', '--latest=true'), publication);
  onlyProblem(drifted('ci.yml', '--draft=false --latest', '--draft=false --prerelease=false --latest'), publication);
  onlyProblem(drifted('ci.yml', "if: vars.PUBLISH_RELEASES == 'true'", "if: always() && vars.PUBLISH_RELEASES == 'true'"), publication);
  const input = real();
  const text = input.workflows['ci.yml'];
  const publish = text.match(/^ {6}- name: Publish only after verification\r?\n[\s\S]*$/m)?.[0];
  assert.ok(publish, 'The fixture no longer matches ci.yml.');
  input.workflows['ci.yml'] = text.replace(publish, '').replace('      - name: Download candidate', `${publish.trimEnd()}\n      - name: Download candidate`);
  onlyProblem(input, publication);
});

test('only the release job\'s candidate and publication steps can create or change a release, in any workflow', () => {
  const only = /^Only the release job's draft candidate and its publication step may create or change a GitHub release/;
  const added = (file, step) => file === 'pr.yml'
    ? drifted(file, /^(jobs:\r?\n)/m, `$1  stray:\n    runs-on: ubuntu-latest\n    steps:\n${step}`)
    : drifted(file, /^( {4}steps:\r?\n)/m, `$1${step}`);
  for (const [file, step] of [
    ['build-packages.yml', '      - run: gh release create "v$BUILD" --draft\n'],
    ['pr.yml', '      - run: gh release upload "$TAG" package.zip --clobber\n'],
    ['telemetry-service.yml', '      - run: gh release delete "$TAG" --yes\n'],
    ['tests.yml', '      - uses: softprops/action-gh-release@v2\n'],
    ['infra-drift.yml', '      - run: |\n          gh api --method PATCH \\\n            "repos/$GITHUB_REPOSITORY/releases/1" -f draft=false\n'],
    ['secret-scan.yml', '      - run: gh api "repos/$GITHUB_REPOSITORY/releases" -f tag_name=v1\n'],
    ['usage-report-coverage-benchmark.yml', '      - run: curl -X DELETE -H "Authorization: Bearer $GH_TOKEN" "https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1"\n'],
    ['copilot-adoption-guidance-links.yml', '      - uses: actions/github-script@v8\n        with:\n          script: |\n            await github.rest.repos.updateRelease({ ...context.repo, release_id: 1, draft: false });\n'],
  ]) {
    const problems = contractProblems(added(file, step));
    assert.equal(problems.length, 1, `${file}: ${problems.join('\n')}`);
    assert.match(problems[0], only);
    assert.ok(problems[0].includes(`but so does ${file} job`), problems[0]);
  }
  onlyProblem(drifted('ci.yml', /^( {6}- name: Download candidate and verify every asset\r?\n)/m, '      - run: gh release upload "$RELEASE_TAG" extra.zip\n$1'), only);
  // Reading a release changes nothing.
  for (const step of [
    '      - run: gh release view "$TAG" --json assets\n',
    '      - run: gh release download "$TAG" --pattern "*.zip"\n',
    '      - run: gh api "repos/$GITHUB_REPOSITORY/releases/latest" --jq .tag_name\n',
    '      - run: gh api -X GET "repos/$GITHUB_REPOSITORY/releases" -f per_page=100\n',
    '      - run: curl --fail --location "https://github.com/rhysd/actionlint/releases/download/v1.7.12/actionlint.tar.gz" -o actionlint.tar.gz\n',
  ]) {
    assert.deepEqual(contractProblems(added('build-packages.yml', step)), [], step);
  }
});

test('secret scans cover every push, and never discard a queued commit range', () => {
  const every = /must run on every push, unfiltered/;
  for (const filter of ['branches: [main, dev, net10]', 'branches-ignore: [dependabot/**]', 'tags: [v*]', 'paths-ignore: [docs/**]']) {
    onlyProblem(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, `  push:\n    ${filter}\n`), every);
  }
  onlyProblem(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, ''), every);
  // A filter in a flow mapping, or under quoted keys, filters just the same.
  onlyProblem(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, '  push: {branches: [main]}\n'), every);
  onlyProblem(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, "  'push':\n    'branches': [main]\n"), every);
  for (const unfiltered of ['  "push":\n', '  push: # every branch and tag\n', '  push: {}\n', '  push: ~\n']) {
    assert.deepEqual(contractProblems(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, unfiltered)), [], unfiltered);
  }
  onlyProblem(drifted('secret-scan.yml', 'github.event.pull_request.number || github.run_id', 'github.event.pull_request.number || github.ref'), every);
  onlyProblem(drifted('secret-scan.yml', "cancel-in-progress: ${{ github.event_name == 'pull_request' }}", 'cancel-in-progress: true'), every);
  // A comment that quotes the right group doesn't make the real one right.
  const group = 'group: secret-scan-${{ github.event_name }}-${{ github.event.pull_request.number || github.run_id }}';
  onlyProblem(drifted('secret-scan.yml', group, `group: secret-scan-\${{ github.ref }} # ${group.slice('group: '.length)}`), every);
  onlyProblem(drifted('secret-scan.yml', /^(concurrency:\r?\n)/m, '$1  queue: max\n'), every);
  onlyProblem(drifted('secret-scan.yml', /^concurrency:\r?\n(?: {2}.*\r?\n)+/m, 'concurrency: secret-scan-${{ github.ref }}\n'), every);
});

test('no secret-scan job or step can be skipped, carried past or queued away', () => {
  const job = /secret-scan\.yml job "gitleaks" must run every step unconditionally/;
  onlyProblem(drifted('secret-scan.yml', /^( {4}runs-on: ubuntu-latest\r?\n)/m, "$1    if: github.actor != 'dependabot[bot]'\n"), job);
  onlyProblem(drifted('secret-scan.yml', /^( {4}runs-on: ubuntu-latest\r?\n)/m, '$1    concurrency: secret-scan-${{ github.ref }}\n'), job);
  onlyProblem(drifted('secret-scan.yml', /^( {4}runs-on: ubuntu-latest\r?\n)/m, '$1    continue-on-error: true\n'), job);
  onlyProblem(drifted('secret-scan.yml', /(- name: Scan commits introduced by this ref for secrets\r?\n)/, "$1        if: github.event_name != 'push'\n"), job);
  onlyProblem(drifted('secret-scan.yml', /(- name: Install gitleaks\r?\n)/, '$1        continue-on-error: true\n'), job);
  for (const off of ['false', 'False']) {
    assert.deepEqual(contractProblems(drifted('secret-scan.yml', /(- name: Install gitleaks\r?\n)/, `$1        continue-on-error: ${off}\n`)), [], off);
  }
});

test('every gitleaks scan of history includes the changes each merge commit makes', () => {
  const merges = /must pass --log-opts "--diff-merges=first-parent <range>"/;
  onlyProblem(drifted('secret-scan.yml', '--log-opts "--diff-merges=first-parent $range"', '--log-opts "$range"'), merges);
  onlyProblem(drifted('secret-scan.yml', '          gitleaks git . --redact', '          gitleaks git . --log-opts "$range"\n          gitleaks git . --redact'), merges);
  onlyProblem(drifted('secret-scan.yml', 'gitleaks git . --redact', 'echo gitleaks skipped --redact'), merges);
  // A block scalar with a chomping indicator holds the script just the same.
  assert.deepEqual(contractProblems(drifted('secret-scan.yml', /(- name: Scan commits introduced by this ref for secrets\r?\n[\s\S]*?\n {8}run: )\|/, '$1|-')), []);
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
  onlyProblem(drifted('secret-scan.yml', /^ {2}pull_request:\r?\n/m, '  pull_request: {paths-ignore: [docs/**]}\n'), /^secret-scan\.yml filters its pull_request trigger by path/);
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
