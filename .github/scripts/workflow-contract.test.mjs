import assert from 'node:assert/strict';
import { mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { broadlyScopedSecrets, changesRelease, contractProblems, jobs, triggers } from './workflow-contract.mjs';

const read = relative => readFileSync(new URL(relative, import.meta.url), 'utf8');
// GitHub runs every .yml and .yaml file in .github/workflows.
const workflowsIn = dir => readdirSync(dir).filter(name => /\.ya?ml$/i.test(name)).sort();
const real = () => ({
  workflows: Object.fromEntries(workflowsIn(new URL('../workflows/', import.meta.url))
    .map(name => [name, read(`../workflows/${name}`)])),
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

test('optional public signing is confined to the installer and verified before packaging, without PFX fallback', () => {
  const { workflows } = real();
  const { steps } = jobs(workflows['build-packages.yml']).build_dotnet;
  const select = steps.find(step => step.id === 'signing');
  const artifact = steps.find(step => step.uses?.startsWith('Azure/artifact-signing-action@'));
  const pfx = steps.find(step => step.env.PFX_BASE64);
  const verify = steps.find(step => step.env.SIGNING_PUBLISHER_SUBJECT);
  const archive = steps.find(step => step.run.includes('Build-ReleasePackage.ps1'));
  assert.equal(jobs(workflows['pr.yml']).packages.inputs.sign_installer, undefined);
  assert.equal(select.condition, "inputs.sign_installer && matrix.project.package == 'ControlPanelApp'");
  assert.equal(pfx.condition, "steps.signing.outputs.provider == 'pfx'");
  assert.equal(artifact.condition, "steps.signing.outputs.provider == 'artifact-signing'");
  assert.equal(verify.condition, artifact.condition);
  assert.equal(artifact.with.files, '${{ runner.temp }}\\ControlPanelApp\\AnalyticsInstaller.exe');
  assert.ok(!artifact.with['files-folder'] && !artifact.with['files-catalog']);
  assert.ok(steps.indexOf(artifact) < steps.indexOf(verify) && steps.indexOf(verify) < steps.indexOf(archive));
});

test('workflows are found by either extension GitHub reads', t => {
  const dir = mkdtempSync(join(tmpdir(), 'contoso-workflows-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  for (const name of ['b.yaml', 'a.yml', 'c.txt', 'README.md']) writeFileSync(join(dir, name), '');
  assert.deepEqual(workflowsIn(dir), ['a.yml', 'b.yaml']);
});

test('the parser reads what the contract relies on from the real files', () => {
  const { workflows } = real();
  assert.ok(triggers(workflows['ci.yml']).push.paths.includes('.nvmrc'));
  assert.deepEqual(triggers(workflows['ci.yml']).push.branches, ['main']);
  assert.deepEqual(triggers(workflows['ci.yml']).push.keys, ['branches', 'paths']);
  assert.deepEqual(triggers(workflows['tests.yml']).pull_request.types, ['opened', 'synchronize', 'reopened', 'ready_for_review']);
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

test('the parser reads keys and quoted values as YAML does, and refuses what it can\'t decode unambiguously', () => {
  const run = step => jobs(`on: push\njobs:\n  j:\n    runs-on: ubuntu-latest\n    steps:\n${step}`).j.steps[0].run;
  // Blanks may come before a key's colon.
  assert.equal(run('      - name : spaced\n        run : echo spaced\n'), 'echo spaced');
  // An escaped blank before a line break is content, and the break still folds to a space.
  assert.equal(run('      - run: "keep\\ \n          next"\n'), 'keep  next');
  // js-yaml and yaml read an empty line after an escaped line break differently.
  assert.throws(() => run('      - run: "first\\\n\n          second"\n'), /empty line after an escaped line break/);
  // An alias, tag, merge key or unknown block header fails the check rather than hiding a value from it.
  for (const step of ['      - *publish\n', '      - run: *publish\n', '      - run: !!str gh release edit\n', '      - <<: *defaults\n',
    '      - run: |x\n          echo\n']) {
    assert.throws(() => run(step), /doesn't (?:decode|read)/, step);
  }
});

test('the parser refuses a flow collection or a line it can\'t read as a key, rather than reading it as nothing', () => {
  const job = body => `on:\n  push:\njobs:\n  j:\n    runs-on: ubuntu-latest\n${body}`;
  for (const body of [
    '    steps: [{run: gh release edit x}]\n',
    '    steps:\n      - { uses: softprops/action-gh-release@v2 }\n',
    // An explicit key.
    '    steps:\n      - ? run\n        : gh release edit x\n',
    '    steps:\n      - run: echo\n      run: gh release edit x\n',
    '    env: {GH_REPO: contoso/releases}\n    steps:\n      - run: echo\n',
    '    steps:\n      - uses: actions/checkout@v4\n        with: {repository: contoso/releases}\n',
    '    steps:\n      - run: echo\n        env: {GH_REPO: contoso/releases}\n',
    // A step that is itself a list, or a list below a dash of its own, and a list where a mapping belongs.
    '    steps:\n      - - run: gh release edit x\n',
    '    steps:\n      -\n        - run: gh release edit x\n',
    '    steps:\n      - run: gh release edit x\n        env:\n          - GH_REPO=contoso/releases\n',
  ]) {
    assert.throws(() => jobs(job(body)), /^Error: This check doesn't read /, body);
  }
  assert.throws(() => jobs('on:\n  push:\njobs: {j: {runs-on: ubuntu-latest, steps: [{run: gh release edit x}]}}\n'), /doesn't read jobs: /);
  assert.throws(() => triggers('on: [push]\njobs:\n  j:\n    runs-on: ubuntu-latest\n'), /doesn't read on: \[push\]/);
  // A list where a mapping belongs would read as empty, at its key's indentation or below it.
  for (const on of ['on:\n  - push\n', 'on:\n- push\n']) {
    assert.throws(() => triggers(`${on}jobs:\n  j:\n    runs-on: ubuntu-latest\n`), /doesn't read on as a list/, on);
  }
  assert.throws(() => jobs('on:\n  push:\njobs:\n  - runs-on: ubuntu-latest\n'), /doesn't read jobs as a list/);
  // A list item is a scalar here, so a list or a mapping in one fails the check.
  for (const branches of ['branches:\n      - name: main', 'branches:\n      - - main', 'branches:\n      -\n        name: main']) {
    assert.throws(() => contractProblems(drifted('ci.yml', 'branches: [main]', branches)), /doesn't read a list or a mapping as a list item/, branches);
  }
  // Nor is a line in a list that isn't one of its items, or an item less indented than the first.
  for (const branches of ['branches:\n      - main\n      dev', 'branches:\n        - main\n      - dev']) {
    assert.throws(() => contractProblems(drifted('ci.yml', 'branches: [main]', branches)), /doesn't read the list line (?:dev|- dev)$/, branches);
  }
  // An empty flow collection says nothing, and the contract reads it as such.
  assert.deepEqual(jobs(job('    env: {}\n    steps: []\n')).j.steps, []);
  // Every workflow is read, so a step the reader can't read fails the contract rather than hiding a release change.
  assert.throws(() => contractProblems(drifted('pr.yml', /^(jobs:\r?\n)/m, '$1  stray:\n    runs-on: ubuntu-latest\n    steps: [{run: gh release edit x}]\n')), /doesn't read steps: /);
  assert.throws(() => contractProblems(drifted('tests.yml', /^( {4}steps:\r?\n)/m, '$1      - { uses: softprops/action-gh-release@v2 }\n')), /doesn't read the line \{ uses: /);
});

test('a list is read only as a block list or a plain flow list on one line, and an event\'s filters only as a block mapping', () => {
  // YAML reads [main, dev] here: a flow list may run on to the lines below, past a comment.
  assert.throws(() => contractProblems(drifted('ci.yml', 'branches: [main]', 'branches: [main, # stable\n      dev]')), /doesn't read branches: \[main, # stable;/);
  assert.throws(() => contractProblems(drifted('tests.yml', ', test_portal]', ',\n      test_portal]')), /doesn't read needs: /);
  // A quoted item may hold a comma, a bracket or a comment sign.
  for (const branches of ["branches: ['main']", 'branches: [main, "dev"]', 'branches: {main: stable}']) {
    assert.throws(() => contractProblems(drifted('ci.yml', 'branches: [main]', branches)), /doesn't read branches: /, branches);
  }
  // An inline event's filters may sit under quoted keys.
  for (const file of ['tests.yml', 'secret-scan.yml']) {
    assert.throws(() => contractProblems(drifted(file, /^ {2}pull_request:\r?\n(?: {4}types: .*\r?\n)?/m, '  pull_request: {"paths": ["src/**"]}\n')),
      /doesn't read the event pull_request: \{"paths"/, file);
  }
  // schedule takes a list of crons, and every other event a block mapping.
  assert.deepEqual(triggers('on:\n  schedule:\n    - cron: "0 3 * * 1"\n').schedule.keys, []);
  assert.throws(() => triggers('on:\n  push:\n    - main\n'), /doesn't read push as a list/);
  // YAML allows a key once, and parsers disagree on which of two to keep.
  assert.throws(() => contractProblems(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, '  push:\n  push:\n    branches: [main]\n')), /doesn't read a key given twice: push/);
  // A comment after the list, an empty list and a comma after the last item read as they do in YAML.
  assert.deepEqual(contractProblems(drifted('ci.yml', 'branches: [main]', 'branches: [ main, ] # stable only')), []);
  assert.deepEqual(triggers('on:\n  push:\n    branches: []\n').push.branches, []);
  // An inline collection or empty event cannot also have a block body.
  assert.throws(() => triggers('on:\n  push:\n    branches: [main]\n      dev\n'), /doesn't read branches:/);
  assert.throws(() => triggers('on:\n  push: {}\n    branches: [main]\n'), /doesn't read the event push:/);
});

test('a workflow may open with ---, and anything else that isn\'t a key fails the checks', () => {
  for (const marker of ['---\n', '--- # the release workflow\n', '# the release workflow\n---\n']) {
    assert.deepEqual(contractProblems(drifted('ci.yml', /^/, marker)), [], marker);
  }
  assert.deepEqual(Object.keys(jobs('---\non:\n  push:\njobs:\n  j:\n    runs-on: ubuntu-latest\n')), ['j']);
  // A second document, which GitHub doesn't read, or a directive.
  assert.throws(() => contractProblems(drifted('ci.yml', /$/, '\n---\nname: second\n')), /doesn't read the line ---/);
  assert.throws(() => contractProblems(drifted('ci.yml', /^/, '%YAML 1.2\n---\n')), /doesn't read the line %YAML 1\.2/);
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
  // A list item's value may start on the line below its dash, and the list may sit at its key's indentation.
  onlyProblem(drifted('ci.yml', 'branches: [main]', 'branches:\n    - main\n    -\n      dev'), /automatic releases must be restricted to main/);
  // A pushed tag would build a testing release.
  for (const filter of ["tags: ['v*']", 'tags-ignore: [v0*]', 'branches-ignore: [dev]']) {
    onlyProblem(drifted('ci.yml', /branches: \[main\](\r?\n)/, `branches: [main]$1    ${filter}$1`), /automatic releases must be restricted to main/);
  }
  // A path filter only narrows the pushes to main that build.
  assert.deepEqual(contractProblems(drifted('ci.yml', /^( {4})paths:/m, '$1paths-ignore:')), []);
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
  // A plain scalar can't start with !, which YAML reads as a tag, so the drift keeps a valid workflow.
  onlyProblem(drifted('ci.yml', 'if: always() && !cancelled()', 'if: success() && !cancelled()'), /handle skipped testing-build validation explicitly/);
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
  const draft = /must be created as a new draft that is not marked latest/;
  onlyProblem(drifted('ci.yml', 'draft: true', 'draft: false'), draft);
  onlyProblem(drifted('ci.yml', 'makeLatest: false', 'makeLatest: legacy'), draft);
  // Any other input could change what is created: allowUpdates with omitDraftDuringUpdate updates a release that is
  // already published, and owner or repo creates it in another repository. GitHub reads an input's name in any
  // capitalisation.
  const tag = /( {10}tag: \$\{\{ env\.RELEASE_TAG \}\}\r?\n)/;
  for (const input of ['allowUpdates: true\n          omitDraftDuringUpdate: true', 'allowupdates: true', 'owner: contoso', 'Repo: releases']) {
    onlyProblem(drifted('ci.yml', tag, `$1          ${input}\n`), draft);
  }
  onlyProblem(drifted('ci.yml', /^ {10}artifactErrorsFailBuild: true\r?\n/m, ''), draft);
  // So each input is read in any capitalisation too.
  for (const [from, to] of [['draft: true', 'Draft: true'], ['makeLatest: false', 'makelatest: false'],
    ['prerelease: ${{', 'Prerelease: ${{'], ["name: ${{ steps.gate.outputs.stable == 'true'", "NAME: ${{ steps.gate.outputs.stable == 'true'"]]) {
    assert.deepEqual(contractProblems(drifted('ci.yml', from, to)), [], to);
  }
  onlyProblem(drifted('ci.yml', 'draft: true', 'Draft: false'), draft);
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

test('the asset verification compares every downloaded asset with the staged one, after the candidate exists', () => {
  const verify = /^The asset verification must run exactly gh release download/;
  const pair = '"$RUNNER_TEMP/release-assets" "$RUNNER_TEMP/downloaded-assets"';
  onlyProblem(drifted('ci.yml', pair, '"$RUNNER_TEMP/release-assets" "$RUNNER_TEMP/release-assets"'), verify);
  onlyProblem(drifted('ci.yml', pair, `${pair} || true`), verify);
  onlyProblem(drifted('ci.yml', /^ {10}gh release download "\$RELEASE_TAG" --dir "\$RUNNER_TEMP\/downloaded-assets"\r?\n/m, ''), verify);
  onlyProblem(drifted('ci.yml', /(- name: Download candidate and verify every asset\r?\n)/, '$1        env:\n          RUNNER_TEMP: /tmp/contoso\n'), verify);
  const step = /^ {6}- name: Download candidate and verify every asset\r?\n[\s\S]*?(?=^ {6}- name: Publish only after verification)/m;
  const input = real();
  const text = input.workflows['ci.yml'];
  const block = text.match(step)?.[0];
  assert.ok(block, 'The fixture no longer matches ci.yml.');
  input.workflows['ci.yml'] = text.replace(block, '').replace('      - name: Create verified release candidate', () => `${block}      - name: Create verified release candidate`);
  onlyProblem(input, verify);
  // Comments and blank lines change nothing the step runs.
  assert.deepEqual(contractProblems(drifted('ci.yml', /(- name: Download candidate and verify every asset\r?\n {8}run: \|\r?\n)/, '$1          # Every byte is compared.\n\n')), []);
});

test('the gate and the asset verification run in the default shell, and no release step runs in a custom one', () => {
  const shell = /must run in the default shell/;
  onlyProblem(drifted('ci.yml', /(- name: Download candidate and verify every asset\r?\n)/, '$1        shell: bash {0}\n'), shell);
  onlyProblem(drifted('ci.yml', /( {8}id: gate\r?\n)/, '$1        shell: bash {0}\n'), shell);
  // Even a built-in shell changes how the exact script runs: sh in place of the default bash -e, or pwsh.
  onlyProblem(drifted('ci.yml', /(- name: Download candidate and verify every asset\r?\n)/, '$1        shell: sh\n'), shell);
  onlyProblem(drifted('ci.yml', /( {8}id: gate\r?\n)/, '$1        shell: pwsh\n'), shell);
  onlyProblem(drifted('ci.yml', /^(concurrency:)/m, 'defaults:\n  run:\n    shell: bash\n\n$1'), shell);
  onlyProblem(drifted('ci.yml', /( {4}permissions:\r?\n {6}contents: write\r?\n)/, '$1    defaults:\n      run:\n        shell: bash\n'), shell);
  // A custom shell such as true {0} runs nothing and fails nothing.
  onlyProblem(drifted('ci.yml', 'shell: pwsh', 'shell: true {0}'), shell);
});

test('the candidate, its verification and publication all name one release, set in one place', () => {
  const one = /^The release job must name one release, in one place/;
  const commit = /( {6}RELEASE_COMMIT: \$\{\{ github\.sha \}\}\r?\n)/;
  const tag = /( {10}tag: \$\{\{ env\.RELEASE_TAG \}\}\r?\n)/;
  for (const input of [
    drifted('ci.yml', 'GH_REPO: ${{ github.repository }}', 'GH_REPO: contoso/releases'),
    drifted('ci.yml', 'RELEASE_TAG: ${{ needs.setup_build.outputs.build_number }}', 'RELEASE_TAG: 1'),
    drifted('ci.yml', commit, '$1      GH_HOST: github.contoso.com\n'),
    drifted('ci.yml', /^jobs:/m, 'env:\n  GH_HOST: github.contoso.com\n\njobs:'),
    drifted('ci.yml', /( {10}IS_STABLE: [^\r\n]+\r?\n)/, '$1          RELEASE_TAG: 1\n'),
    drifted('ci.yml', 'tag: ${{ env.RELEASE_TAG }}', 'tag: v${{ env.RELEASE_TAG }}'),
    drifted('ci.yml', 'commit: ${{ github.sha }}', 'commit: ${{ github.event.before }}'),
    // Both orders matter: a matching final value must not hide a differently-cased duplicate.
    drifted('ci.yml', tag, '$1          Tag: v1\n'),
    drifted('ci.yml', tag, '          Tag: v1\n$1'),
    drifted('ci.yml', /( {8}uses: ncipollo\/release-action@[^\r\n]+\r?\n)/, '$1        env:\n          GITHUB_REPOSITORY: contoso/releases\n'),
    // A later step would read the value written to GITHUB_ENV, or run a gh found first on GITHUB_PATH.
    drifted('ci.yml', /^( {6}- uses: actions\/download-artifact@)/m, '      - run: echo "RELEASE_TAG=1" >> "$GITHUB_ENV"\n$1'),
    drifted('ci.yml', /^( {6}- uses: actions\/download-artifact@)/m, '      - run: echo "$RUNNER_TEMP/bin" >> "$GITHUB_PATH"\n$1'),
  ]) {
    onlyProblem(input, one);
  }
  for (const [from, to] of [['tag: ${{ env.RELEASE_TAG }}', 'Tag: ${{ env.RELEASE_TAG }}'], ['commit: ${{ github.sha }}', 'COMMIT: ${{ github.sha }}']]) {
    assert.deepEqual(contractProblems(drifted('ci.yml', from, to)), [], to);
  }
  onlyProblem(drifted('ci.yml', 'tag: ${{ env.RELEASE_TAG }}', 'Tag: v${{ env.RELEASE_TAG }}'), one);
});

test('only the release job\'s candidate and publication steps can create or change a release, in any workflow', () => {
  const only = /^Only the release job's draft candidate and its publication step may create or change a GitHub release/;
  // Each step is inserted as written: a $' in it is shell quoting, not a replacement pattern.
  const added = (file, step) => file === 'pr.yml'
    ? drifted(file, /^(jobs:\r?\n)/m, jobs => `${jobs}  stray:\n    runs-on: ubuntu-latest\n    steps:\n${step}`)
    : drifted(file, /^( {4}steps:\r?\n)/m, steps => `${steps}${step}`);
  for (const [file, step] of [
    ['build-packages.yml', '      - run: gh release create "v$BUILD" --draft\n'],
    ['pr.yml', '      - run: gh release upload "$TAG" package.zip --clobber\n'],
    ['telemetry-service.yml', '      - run: gh release delete "$TAG" --yes\n'],
    ['tests.yml', '      - uses: softprops/action-gh-release@v2\n'],
    ['infra-drift.yml', '      - run: |\n          gh api --method PATCH \\\n            "repos/$GITHUB_REPOSITORY/releases/1" -f draft=false\n'],
    ['secret-scan.yml', '      - run: gh api "repos/$GITHUB_REPOSITORY/releases" -f tag_name=v1\n'],
    ['usage-report-coverage-benchmark.yml', '      - run: |\n          curl -X DELETE -H "Authorization: Bearer $GH_TOKEN" "https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1"\n'],
    ['copilot-adoption-guidance-links.yml', '      - uses: actions/github-script@v8\n        with:\n          script: |\n            await github.rest.repos.updateRelease({ ...context.repo, release_id: 1, draft: false });\n'],
    // YAML folds these scalars into one command line.
    ['build-packages.yml', '      - run: >-\n          gh api --method PATCH\n          "repos/$GITHUB_REPOSITORY/releases/1"\n          -F draft=false\n'],
    ['pr.yml', '      - run: gh api --method PATCH\n          repos/$GITHUB_REPOSITORY/releases/1 -F draft=false\n'],
    ['tests.yml', '      - run: "gh api --method PATCH\n          repos/$GITHUB_REPOSITORY/releases/1 -F draft=false"\n'],
    // Grouped short options, a value joined to its option, and --option=value.
    ['telemetry-service.yml', '      - run: |\n          curl -sSX DELETE -H "Authorization: Bearer $GH_TOKEN" "https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1"\n'],
    ['secret-scan.yml', '      - run: gh api -iX DELETE "repos/$GITHUB_REPOSITORY/releases/1"\n'],
    ['tests.yml', '      - run: curl -XPATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['infra-drift.yml', '      - run: curl -d@body.json https://api.github.com/repos/$GITHUB_REPOSITORY/releases\n'],
    // --json sends its data with POST, as -d does.
    ['build-packages.yml', "      - run: curl --json '{}' https://api.github.com/repos/$GITHUB_REPOSITORY/releases\n"],
    ['secret-scan.yml', '      - run: gh api --method=DELETE "repos/$GITHUB_REPOSITORY/releases/1"\n'],
    // curl and gh both use the last method given.
    ['tests.yml', '      - run: curl -X GET -X DELETE https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['pr.yml', '      - run: gh api -X GET --method PATCH "repos/$GITHUB_REPOSITORY/releases/1" -F draft=false\n'],
    // --get moves only -d data into the URL, so a form still counts as a write.
    ['secret-scan.yml', '      - run: curl --get -F a=b https://api.github.com/repos/$GITHUB_REPOSITORY/releases\n'],
    // Each command's own options decide its method, whichever comes first on the line.
    ['usage-report-coverage-benchmark.yml', '      - run: curl -sS -X GET https://example.com/health; gh api -X PATCH "repos/$GITHUB_REPOSITORY/releases/1" -F draft=false\n'],
    ['copilot-adoption-guidance-links.yml', '      - run: gh api -X PATCH "repos/$GITHUB_REPOSITORY/releases/1" -F draft=false; curl -sS -X GET https://example.com/health\n'],
    ['build-packages.yml', "      - uses: actions/github-script@v8\n        with:\n          script: |\n            await github.request('PATCH /repos/{owner}/{repo}/releases/{release_id}', { ...context.repo, release_id: 1, draft: false });\n"],
    // --next, or -: alone or in a group, starts a transfer with a method of its own.
    ['tests.yml', '      - run: curl -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1 --next -X GET https://example.com/health\n'],
    ['pr.yml', '      - run: |\n          curl -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1 -: -X GET https://example.com/health\n'],
    ['infra-drift.yml', '      - run: |\n          curl -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1 -s: -X GET https://example.com/health\n'],
    ['secret-scan.yml', '      - run: curl https://example.com/health --next -d x=1 https://api.github.com/repos/$GITHUB_REPOSITORY/releases\n'],
    // An option's value is never read as an option: curl sends -: and --next here as headers, in a single transfer.
    ['usage-report-coverage-benchmark.yml', '      - run: |\n          curl -X PATCH -H -: https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['copilot-adoption-guidance-links.yml', '      - run: curl -X PATCH --header --next https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    // An option takes the next word as its value, whatever it looks like: --url-query takes --next here.
    ['tests.yml', '      - run: curl -X PATCH --url-query --next https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    // After --, curl reads every word as a URL, so -X GET there sets no method.
    ['usage-report-coverage-benchmark.yml', '      - run: curl -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1 -- -X GET\n'],
    // --no-get turns --get off again, so --json data goes with POST.
    ['infra-drift.yml', "      - run: curl --get --no-get --json '{}' https://api.github.com/repos/$GITHUB_REPOSITORY/releases\n"],
    // A command this can't read in full is a write if any of its words mentions a release: here an abbreviated option
    // (curl 8.13 accepts none, and 7.81 and 8.5 only one that begins a single option, which --req doesn't),
    // --name=value and --no- on an option that takes a value, which curl rejects, --expand-url, which this doesn't
    // know and curl 8.5 and 8.13 fill in from --variable, options read from a file, and a gh api flag that gh 2.95
    // doesn't have, which might take a value or set the method.
    ['build-packages.yml', '      - run: curl --req PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['secret-scan.yml', '      - run: curl --request=PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['tests.yml', '      - run: curl --no-data https://api.github.com/repos/$GITHUB_REPOSITORY/releases -X POST\n'],
    ['usage-report-coverage-benchmark.yml', "      - run: curl --variable u=https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1 -X PATCH --expand-url '{{u}}'\n"],
    ['copilot-adoption-guidance-links.yml', '      - run: curl -K patch.txt https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['telemetry-service.yml', '      - run: gh api --from-file body.json "repos/$GITHUB_REPOSITORY/releases"\n'],
    // -T sends a PUT, to the URL with the file's name added when the URL ends in /; --request-target names the path.
    ['telemetry-service.yml', '      - run: curl -T releases https://api.github.com/repos/$GITHUB_REPOSITORY/\n'],
    ['tests.yml', '      - run: curl -X PATCH --request-target /repos/$GITHUB_REPOSITORY/releases/1 https://api.github.com\n'],
    // gh as gh.exe, quoted, or in capitals, which Windows runs as gh, and gh with an option before its subcommand, which
    // it accepts.
    ['pr.yml', '      - run: gh.exe api -X PATCH "repos/$GITHUB_REPOSITORY/releases/1" -F draft=false\n'],
    ['copilot-adoption-guidance-links.yml', '      - shell: pwsh\n        run: |\n          & "gh" release create v1\n'],
    ['pr.yml', '      - shell: cmd\n        run: GH release create v1\n'],
    ['infra-drift.yml', '      - run: gh -R contoso/releases release create v1\n'],
    // A line continued in PowerShell, in bash (even inside a word) or in cmd is one command.
    ['pr.yml', '      - shell: pwsh\n        run: |\n          gh api `\n            --method PATCH `\n            "repos/$env:GITHUB_REPOSITORY/releases/1"\n'],
    ['build-packages.yml', '      - run: |\n          gh api --method PATCH repos/$GITHUB_REPOSITORY/rel\\\n          eases/1\n'],
    ['build-packages.yml', '      - run: |\n          g\\\n          h release create v1\n'],
    ['pr.yml', '      - shell: cmd\n        run: |\n          gh api --method PATCH ^\n            repos/%GITHUB_REPOSITORY%/releases/1\n'],
    // A step whose dash stands alone, at the indentation of steps:, with the step below it.
    ['pr.yml', '    -\n      run: gh release edit "$TAG" --draft=false\n'],
    // A quoted word may run over several lines, past a line that starts with #, and the words after it are read.
    ['pr.yml', "      - run: |\n          curl --request PATCH --json '{\n            \"draft\": false\n          }' https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n"],
    ['tests.yml', "      - run: |\n          curl -H 'X-Notes: line one\n          ## Fixed' -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n"],
    // A redirection and its target are not words of the command, wherever they are written.
    ['build-packages.yml', '      - run: curl 2>&1 -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['secret-scan.yml', '      - run: curl &>/dev/null -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['infra-drift.yml', '      - run: curl >"$RUNNER_TEMP/out.json" -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['pr.yml', '      - run: gh 2>/dev/null release delete "$TAG" --yes\n'],
    ['tests.yml', '      - run: gh {log}>"$RUNNER_TEMP/gh.log" release delete "$TAG" --yes\n'],
    // A substitution is part of one word, whatever is inside it, so a pipe, a bracket or a quote there ends nothing.
    ['usage-report-coverage-benchmark.yml', '      - run: curl $(cat opts.txt | head -n 1) -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['copilot-adoption-guidance-links.yml', '      - run: curl `cat opts.txt | head -n 1` -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['build-packages.yml', "      - run: curl $(printf ')') -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n"],
    ['secret-scan.yml', "      - run: |\n          curl -H \"X-Quote: $(printf '\"')\" -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n"],
    // Inside a substitution, a quote, an escape or a substitution of its own hides a ) or a " as bash reads it.
    ['tests.yml', '      - run: curl $(printf ")") -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['pr.yml', '      - run: curl $(printf \\)) -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['usage-report-coverage-benchmark.yml', '      - run: |\n          curl $(echo "\\")") -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n'],
    ['copilot-adoption-guidance-links.yml', "      - run: |\n          curl $(echo \"$(printf '\"')\") -X PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n"],
    // $'...' decodes its escapes: \x2d is -. And $"..." is a double-quoted string.
    ['telemetry-service.yml', "      - run: curl $'\\x2dX' PATCH https://api.github.com/repos/$GITHUB_REPOSITORY/releases/1\n"],
    ['infra-drift.yml', '      - run: gh $"release" delete "$TAG" --yes\n'],
    // cmd reads ' as an ordinary character, so the quote the bash reading opens at it's must not run on into the next
    // value, where -X GET would read as an option: each value is read on its own.
    ['telemetry-service.yml', "      - shell: cmd\n        run: gh api -X PATCH repos/%GITHUB_REPOSITORY%/releases/1 -f body=it's\n        env:\n          NOTE: x' -X GET\n"],
    // A comment is read too, since cmd has none.
    ['build-packages.yml', '      - run: |\n          # gh release delete "$TAG" --yes\n          echo done\n'],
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
    '      - run: curl --get --data-urlencode q=x https://api.github.com/repos/$GITHUB_REPOSITORY/releases\n',
    '      - run: curl -G -d x=1 https://api.github.com/repos/$GITHUB_REPOSITORY/releases\n',
    // Quoted text is a single word, so neither a pipe in a filter nor an option inside a header starts anything.
    "      - run: gh api \"repos/$GITHUB_REPOSITORY/releases\" --jq '.[] | select(.draft) | .id'\n",
    '      - run: |\n          curl -H "X-Note: -X POST" https://api.github.com/repos/$GITHUB_REPOSITORY/releases/latest\n',
    // --get sends --json data as a query string, and data sent in one transfer isn't sent in the next.
    "      - run: curl --get --json '{}' https://api.github.com/repos/$GITHUB_REPOSITORY/releases\n",
    '      - run: curl -d x=1 https://example.com/health --next https://api.github.com/repos/$GITHUB_REPOSITORY/releases\n',
    // Nor does a request to another endpoint, whose data or headers mention releases.
    "      - run: gh api \"repos/$GITHUB_REPOSITORY/issues\" -f title='Review releases'\n",
    "      - run: curl -d '{\"note\":\"releases\"}' -X POST https://example.com/hook\n",
    '      - run: curl -H "X-Topic: releases" -X POST https://example.com/hook\n',
    // Nor does a gh command other than release or api, whatever its words say.
    '      - run: gh issue create --title "Plan the next releases"\n',
    // A redirection after a read, and a quoted filter over several lines with pipes in it, start nothing.
    '      - run: gh release view "$TAG" --json assets > "$RUNNER_TEMP/assets.json"\n',
    '      - run: curl -sS https://api.github.com/repos/$GITHUB_REPOSITORY/releases/latest 2>/dev/null >latest.json\n',
    "      - run: |\n          gh api \"repos/$GITHUB_REPOSITORY/releases\" --jq '.[]\n            | select(.draft) | .id'\n",
  ]) {
    assert.deepEqual(contractProblems(added('build-packages.yml', step)), [], step);
  }
});

test('release scanning decodes Bash ANSI-C quotes without consuming the closing quote or the next word', () => {
  const writes = run => changesRelease({ parts: [run] });
  for (const run of [
    "curl -H $'X-Note: \\c' -X PATCH example.invalid/releases",
    "gh $'rel\\x{00165}ase' create v1",
    "gh $'rele\\541se\\400discarded' create v1",
    "gh $'release\\u0000discarded' create v1",
    "gh $'rele\\u0061s\\U00000065' create v1",
  ]) {
    assert.equal(writes(run), true, run);
  }
  for (const run of [
    "curl -X $'GET\\c@discarded' example.invalid/releases",
    "curl -X $'GET\\x{100}discarded' example.invalid/releases",
    "curl -X $'GET\\U00000000discarded' example.invalid/releases",
  ]) {
    assert.equal(writes(run), false, run);
  }
});

test('shell expansions and comments do not run past their actual boundaries', () => {
  for (const run of [
    String.raw`curl $(printf '%s' $'\')still quoted') -X PATCH example.invalid/releases`,
    'curl $(printf %s value # )\n) -X PATCH example.invalid/releases',
    String.raw`curl $(printf %s value\ #) -X PATCH example.invalid/releases`,
    "curl $(cat <<< ')') -X PATCH example.invalid/releases",
    'curl ${x:-{} -X PATCH example.invalid/releases',
    'curl $[1 + (2 * 3)] -X PATCH example.invalid/releases',
  ]) {
    assert.equal(changesRelease({ parts: [run] }), true, run);
  }
  assert.equal(changesRelease({ parts: ['curl $(printf %s value # )\n) -d data -X GET example.invalid/releases'] }), false);
});

test('the contract names the step for review when it cannot read shell grammar confidently', () => {
  for (const [run, reason] of [
    ['curl {-X,PATCH} example.invalid', 'brace expansion'],
    ['curl @(one|two) example.invalid', 'extglob'],
    ['curl $(case x in x) printf x;; esac) example.invalid', 'case'],
    ["curl $(cat <<'EOF'\n)\nEOF\n) example.invalid", 'here-document'],
    ["curl -H $'X-Note: \\U00110000' example.invalid", 'non-scalar ANSI-C Unicode escape'],
  ]) {
    const body = run.split('\n').map(line => `          ${line}`).join('\n');
    const input = drifted('build-packages.yml', /^( {4}steps:\r?\n)/m,
      steps => `${steps}      - name: Contoso shell example\n        run: |\n${body}\n`);
    onlyProblem(input, new RegExp(`^Review shell syntax in build-packages\\.yml job ".*" step "Contoso shell example": .*${reason}`));
  }
  assert.equal(changesRelease({ parts: ["curl -H 'X-Note: {one,two} @(one|two)' -X GET example.invalid/releases"] }), false);
});

test('secret scans cover every push, and never discard a queued commit range', () => {
  const every = /must run on every push, unfiltered/;
  for (const filter of ['branches: [main, dev, net10]', 'branches-ignore: [dependabot/**]', 'tags: [v*]', 'paths-ignore: [docs/**]']) {
    onlyProblem(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, `  push:\n    ${filter}\n`), every);
  }
  onlyProblem(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, ''), every);
  // A filter under quoted keys filters just the same, and one in a flow mapping fails the check.
  onlyProblem(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, "  'push':\n    'branches': [main]\n"), every);
  assert.throws(() => contractProblems(drifted('secret-scan.yml', /^ {2}push:\r?\n/m, '  push: {branches: [main]}\n')), /doesn't read the event push: \{branches: \[main\]\}/);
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

test('no secret-scan job or step can be skipped, carried past, queued away or run in another shell', () => {
  const job = /secret-scan\.yml job "gitleaks" must run every step unconditionally, in the default shell/;
  onlyProblem(drifted('secret-scan.yml', /(- name: Scan commits introduced by this ref for secrets\r?\n)/, '$1        shell: bash {0}\n'), job);
  onlyProblem(drifted('secret-scan.yml', /^( {4}runs-on: ubuntu-latest\r?\n)/m, '$1    defaults:\n      run:\n        shell: bash\n'), job);
  onlyProblem(drifted('secret-scan.yml', /^(concurrency:)/m, 'defaults:\n  run:\n    shell: bash\n\n$1'), job);
  onlyProblem(drifted('secret-scan.yml', /^( {4}runs-on: ubuntu-latest\r?\n)/m, "$1    if: github.actor != 'dependabot[bot]'\n"), job);
  onlyProblem(drifted('secret-scan.yml', /^( {4}runs-on: ubuntu-latest\r?\n)/m, '$1    concurrency: secret-scan-${{ github.ref }}\n'), job);
  // A job whose needs fail is skipped, and a skipped required check counts as passed.
  onlyProblem(drifted('secret-scan.yml', /^( {4}runs-on: ubuntu-latest\r?\n)/m, '$1    needs: setup\n'), job);
  onlyProblem(drifted('secret-scan.yml', /^( {4}runs-on: ubuntu-latest\r?\n)/m, '$1    continue-on-error: true\n'), job);
  onlyProblem(drifted('secret-scan.yml', /(- name: Scan commits introduced by this ref for secrets\r?\n)/, "$1        if: github.event_name != 'push'\n"), job);
  onlyProblem(drifted('secret-scan.yml', /(- name: Install gitleaks\r?\n)/, '$1        continue-on-error: true\n'), job);
  for (const off of ['false', 'False']) {
    assert.deepEqual(contractProblems(drifted('secret-scan.yml', /(- name: Install gitleaks\r?\n)/, `$1        continue-on-error: ${off}\n`)), [], off);
  }
});

test('every gitleaks scan of history includes the changes each merge commit makes, and fails on a finding', () => {
  const merges = /Every gitleaks scan of git history must be exactly gitleaks git \. --redact/;
  onlyProblem(drifted('secret-scan.yml', '--log-opts "--diff-merges=first-parent $range"', '--log-opts "$range"'), merges);
  onlyProblem(drifted('secret-scan.yml', '          gitleaks git . --redact', '          gitleaks git . --log-opts "$range"\n          gitleaks git . --redact'), merges);
  onlyProblem(drifted('secret-scan.yml', 'gitleaks git . --redact', 'echo gitleaks skipped --redact'), merges);
  onlyProblem(drifted('secret-scan.yml', 'gitleaks git . --redact', 'gitleaks git . --exit-code 0 --redact'), merges);
  onlyProblem(drifted('secret-scan.yml', '--diff-merges=first-parent $range"', '--diff-merges=first-parent $range" || true'), merges);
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
  // A matrix job's checks are named with its matrix values, and a job that calls a reusable workflow reports none of
  // its own.
  const aitracker = /^( {2}test_aitracker:\r?\n)/m;
  assert.deepEqual(contractProblems(drifted('tests.yml', aitracker, '$1    strategy:\n      fail-fast: false\n')), []);
  onlyProblem(drifted('tests.yml', aitracker, '$1    strategy:\n      matrix:\n        node: [20, 22]\n'), /no longer reports the required status check "test_aitracker"/);
  onlyProblem(drifted('tests.yml', aitracker, '$1    uses: ./.github/workflows/build-packages.yml\n'), /no longer reports the required status check "test_aitracker"/);
});

test('each required check can come from one job only, and the gitleaks check from the job that scans', () => {
  const twice = check => new RegExp(`^More than one job may report the required status check "${check.replace(/[()]/g, '\\$&')}"`);
  const stray = head => drifted('pr.yml', /^(jobs:\r?\n)/m, `$1${head}    runs-on: ubuntu-latest\n    steps:\n      - run: echo\n\n`);
  // Branch protection accepts a check run of the required name from any workflow.
  onlyProblem(stray('  scan:\n    name: gitleaks\n'), twice('gitleaks'));
  onlyProblem(stray('  test_aitracker:\n'), twice('test_aitracker'));
  // An expression may render as the required name, and GitHub follows a matrix job's name with its matrix values.
  onlyProblem(stray("  scan:\n    name: git${{ 'leaks' }}\n"), twice('gitleaks'));
  // GitHub ends an expression at the first }} outside a quoted string, and one never closed runs to the end of the name.
  onlyProblem(stray("  scan:\n    name: git${{ '}}' }}leaks\n"), twice('gitleaks'));
  onlyProblem(stray("  scan:\n    name: git${{ 'leaks'\n"), twice('gitleaks'));
  problemsMatching(stray("  scan:\n    name: ${{ fromJSON('{\"outer\":{\"name\":\"gitleaks\"}}').outer.name }}\n"), /^More than one job may report the required status check/, 3);
  onlyProblem(stray('  test_dotnet:\n    strategy:\n      matrix:\n        configuration: [Release]\n'), twice('test_dotnet (Release)'));
  assert.deepEqual(contractProblems(stray('  test_dotnet:\n    strategy:\n      fail-fast: false\n')), []);
  // A job that calls a reusable workflow reports "caller / called job", never a name of its own.
  assert.deepEqual(contractProblems(drifted('pr.yml', /^ {2}packages:/m, '  test_aitracker:')), []);
  // A job beside the scan, with the required name, would pass the check without one.
  const renamed = drifted('secret-scan.yml', /^( {4}name: )gitleaks(\r?\n)/m, '$1gitleaks (history)$2');
  const text = renamed.workflows['secret-scan.yml'];
  renamed.workflows['secret-scan.yml'] = text.replace(/^(jobs:\r?\n)/m,
    '$1  config:\n    name: gitleaks\n    runs-on: ubuntu-latest\n    steps:\n      - run: test -f .gitleaks.toml\n\n');
  assert.notEqual(renamed.workflows['secret-scan.yml'], text, 'The fixture no longer matches secret-scan.yml.');
  onlyProblem(renamed, /^The job that reports the required gitleaks check must be the one that runs gitleaks git /);
});

test('a path or branch filter, or fewer activity types, on a required workflow is reported, because its checks would never report on some pull requests', () => {
  const filtered = drifted('tests.yml', /(^ {2}pull_request:\r?\n {4}types: .*\r?\n)/m, '$1    paths:\n      - src/**\n');
  onlyProblem(filtered, /^tests\.yml filters its pull_request trigger by path/);
  onlyProblem(drifted('secret-scan.yml', /^ {2}pull_request:/m, '  pull_request:\n    paths-ignore:\n      - docs/**'), /^secret-scan\.yml filters its pull_request trigger by path/);
  assert.throws(() => contractProblems(drifted('secret-scan.yml', /^ {2}pull_request:\r?\n/m, '  pull_request: {paths-ignore: [docs/**]}\n')), /doesn't read the event pull_request: /);
  problemsMatching(drifted('tests.yml', /^ {2}pull_request:/m, '  pull_request_target:'), /^tests\.yml does not run on pull_request/, 2);
  const narrowed = /filters its pull_request trigger by branch, or runs on fewer activity types than opened, synchronize and reopened/;
  onlyProblem(drifted('tests.yml', /(^ {2}pull_request:\r?\n {4}types: .*\r?\n)/m, '$1    branches: [dev]\n'), narrowed);
  onlyProblem(drifted('secret-scan.yml', /^ {2}pull_request:\r?\n/m, '  pull_request:\n    branches-ignore: [release/**]\n'), narrowed);
  const types = 'types: [opened, synchronize, reopened, ready_for_review]';
  for (const type of ['opened', 'synchronize', 'reopened']) {
    onlyProblem(drifted('tests.yml', types, types.replace(`${type}, `, '')), narrowed);
  }
  onlyProblem(drifted('secret-scan.yml', /^ {2}pull_request:\r?\n/m, '  pull_request:\n    types: opened\n'), narrowed);
  // Without types, GitHub runs on opened, synchronize and reopened, and more types than those report more often.
  assert.deepEqual(contractProblems(drifted('tests.yml', /^ {4}types: .*\r?\n/m, '')), []);
  assert.deepEqual(contractProblems(drifted('tests.yml', 'types: [opened, synchronize, reopened, ready_for_review]', 'types:\n      - opened\n      - synchronize\n      - reopened\n      - labeled')), []);
});

test('only the exact net10 Framework exclusion is permitted, with an unconditional dedicated Core test job', () => {
  const narrowed = /^tests\.yml filters its pull_request trigger by branch/;
  assert.deepEqual(triggers(real().workflows['tests.yml']).pull_request.branchesIgnore, ['net10']);
  onlyProblem(drifted('tests.yml', /(branches-ignore:\r?\n\s+- )net10/, '$1dev'), narrowed);
  onlyProblem(drifted('tests.yml', /(branches-ignore:\r?\n\s+- net10)/, '$1\n      - dev'), narrowed);
  onlyProblem(drifted('net10.yml', /(^ {2}build_and_test:\r?\n)/m, '$1    if: false\n'), narrowed);
  onlyProblem(drifted('net10.yml', /(^ {2}build_and_test:\r?\n)/m, '$1    continue-on-error: true\n'), narrowed);
  onlyProblem(drifted('net10.yml', /^ {2}build_and_test:/m, '  no_core_build:'), narrowed);
  onlyProblem(drifted('net10.yml', /dotnet test/g, 'echo test'), narrowed);
  onlyProblem(drifted('net10.yml', /(^ {2}pull_request:\r?\n)/m, '$1    paths: [src/**]\n'), narrowed);
  onlyProblem(drifted('net10.yml', /(^ {2}pull_request:\r?\n)/m, '$1    types: [opened]\n'), narrowed);
  const missing = real();
  delete missing.workflows['net10.yml'];
  onlyProblem(missing, narrowed);
  const noFrameworkExclusion = drifted('tests.yml', /^ {4}branches-ignore:\r?\n {6}- net10\r?\n/m, '');
  assert.deepEqual(contractProblems(noFrameworkExclusion), [], 'The original main contract must remain valid.');
});

test('the aggregate check cannot be skipped into a pass, and waits for every job', () => {
  onlyProblem(drifted('tests.yml', 'if: always() && needs.setup_tests.result', 'if: needs.setup_tests.result'), /no always\(\) in its condition/);
  onlyProblem(drifted('tests.yml', ', test_portal]', ']'), /job "test_portal" is not in the needs of "test_dotnet \(Release\)"/);
  onlyProblem(drifted('tests.yml', /^ {2}test_aitracker:/m, '  test_spfx:\n    runs-on: ubuntu-latest\n    steps: []\n\n  test_aitracker:'), /job "test_spfx" is not in the needs/);
});

test('no workflow hands a secret to every step of the workflow or of a job', () => {
  for (const name of workflowsIn(new URL('../workflows/', import.meta.url))) {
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
