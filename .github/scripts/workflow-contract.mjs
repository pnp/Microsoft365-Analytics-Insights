// Check the hosted-run budget and release gate without installing dependencies on every PR.
// Required status names remain compatible, but only stable releases may select the workload suite.

const meaningful = line => line.trim() !== '' && !line.trimStart().startsWith('#');
const indentOf = line => line.length - line.trimStart().length;
const unquote = value => value.replace(/\s+#.*$/, '').trim().replace(/^(['"])(.*)\1$/, '$2');
const flowList = value => value.replace(/^\[|\]$/g, '').split(',').map(unquote).filter(Boolean);

/** The direct children of a block ({ start, end } line indexes), each with the extent of its own body. */
function children(lines, range) {
  const found = [];
  let indent = null;
  for (let i = range.start; i < range.end; i++) {
    if (!meaningful(lines[i])) continue;
    indent ??= indentOf(lines[i]);
    if (indentOf(lines[i]) !== indent) continue;
    const match = /^([\w.-]+):(.*)$/.exec(lines[i].trim());
    if (!match) continue;
    let end = i + 1;
    // A list may sit at its key's own indentation, so a "- " line there still belongs to the key.
    while (end < range.end && (!meaningful(lines[end]) || indentOf(lines[end]) > indent
      || (indentOf(lines[end]) === indent && lines[end].trim().startsWith('- ')))) end++;
    found.push({ key: match[1], value: match[2].trim(), start: i + 1, end });
  }
  return found;
}

const section = (lines, range, key) => children(lines, range).find(child => child.key === key) ?? null;

function listItems(lines, range) {
  const items = [];
  for (let i = range.start; i < range.end; i++) {
    const match = /^\s*-\s+(.+)$/.exec(lines[i]);
    if (match) items.push(unquote(match[1]));
  }
  return items;
}

const split = text => text.split(/\r?\n/);

const values = (lines, range) => range ? Object.fromEntries(children(lines, range).map(field => [field.key, unquote(field.value)])) : {};

function steps(lines, job) {
  const range = section(lines, job, 'steps');
  if (!range) return [];
  const starts = [];
  let indent = null;
  for (let i = range.start; i < range.end; i++) {
    if (!meaningful(lines[i])) continue;
    indent ??= indentOf(lines[i]);
    if (indentOf(lines[i]) === indent && lines[i].trimStart().startsWith('- ')) starts.push(i);
  }
  return starts.map((start, index) => {
    const body = lines.slice(start, starts[index + 1] ?? range.end);
    body[0] = body[0].replace(/^(\s*)- /, '$1  ');
    const fields = children(body, { start: 0, end: body.length });
    const field = key => fields.find(item => item.key === key);
    const run = field('run');
    return {
      ...Object.fromEntries(fields.map(item => [item.key, unquote(item.value)])),
      condition: unquote(field('if')?.value ?? ''),
      run: !run ? '' : ['|', '>'].includes(run.value) ? body.slice(run.start, run.end).join('\n') : unquote(run.value),
      env: values(body, field('env')),
      with: values(body, field('with')),
    };
  });
}

/** Event paths and branches, including whether a required PR workflow is path-filtered. */
export function triggers(text) {
  const lines = split(text);
  const on = section(lines, { start: 0, end: lines.length }, 'on');
  if (!on) throw new Error('Could not find a block-style "on:" in the workflow.');
  return Object.fromEntries(children(lines, on).map(event => {
    const paths = section(lines, event, 'paths');
    const ignored = section(lines, event, 'paths-ignore');
    const branches = section(lines, event, 'branches');
    return [event.key, {
      paths: paths ? listItems(lines, paths) : null,
      filtered: Boolean(paths || ignored),
      branches: !branches ? null : branches.value ? flowList(branches.value) : listItems(lines, branches),
      filters: children(lines, event).map(child => child.key),
    }];
  }));
}

/** Each job of a workflow: the status check it reports (its name, else its id), its condition and what it waits for. */
export function jobs(text) {
  const lines = split(text);
  const all = section(lines, { start: 0, end: lines.length }, 'jobs');
  if (!all) throw new Error('Could not find "jobs:" in the workflow.');
  return Object.fromEntries(children(lines, all).map(job => {
    const field = key => section(lines, job, key);
    const needs = field('needs');
    return [job.key, {
      check: unquote(field('name')?.value ?? '') || job.key,
      condition: unquote(field('if')?.value ?? ''),
      needs: !needs ? [] : needs.value.startsWith('[') ? flowList(needs.value) : needs.value ? [unquote(needs.value)] : listItems(lines, needs),
      runner: unquote(field('runs-on')?.value ?? ''),
      uses: unquote(field('uses')?.value ?? ''),
      inputs: values(lines, field('with')),
      outputs: values(lines, field('outputs')),
      steps: steps(lines, job),
    }];
  }));
}

/**
 * Lines that name a secret in a workflow-level or job-level env block. Every step of the workflow or job gets those
 * values, including third-party actions and the lifecycle scripts `npm ci` runs, so a secret belongs in the env (or
 * with) of the one step that uses it.
 */
export function broadlyScopedSecrets(text) {
  const lines = split(text);
  const root = { start: 0, end: lines.length };
  const all = section(lines, root, 'jobs');
  const blocks = [section(lines, root, 'env'), ...(all ? children(lines, all).map(job => section(lines, job, 'env')) : [])];
  return blocks.filter(Boolean).flatMap(block => [block.value, ...lines.slice(block.start, block.end)])
    .filter(line => meaningful(line) && /\bsecrets\./.test(line)).map(line => line.trim());
}

/** The status checks protected branches wait for. Branch protection matches these names exactly; which branch requires which is a GitHub setting, not something this repository records. */
export const requiredChecks = [
  ['tests.yml', 'test_dotnet (Release)'],
  ['tests.yml', 'test_aitracker'],
  ['secret-scan.yml', 'gitleaks'],
];

/** Every way the lightweight-PR / stable-only workload policy has drifted. */
export function contractProblems({ workflows }) {
  const problems = [];
  const release = triggers(workflows['ci.yml']).push;
  if (!release) problems.push('ci.yml does not start on a push, so merging to main would build no release.');
  else if (release.branches?.join(',') !== 'main') problems.push('ci.yml automatic releases must be restricted to main.');
  for (const file of ['pr.yml', 'usage-report-coverage-benchmark.yml']) {
    const events = Object.keys(triggers(workflows[file]));
    if (events.length !== 1 || events[0] !== 'workflow_dispatch') {
      problems.push(`${file} must run on demand only, not automatically on PRs or pushes.`);
    }
  }
  if (triggers(workflows['telemetry-service.yml']).pull_request) {
    problems.push('telemetry-service.yml must not run workload tests on PRs; validate locally before merge.');
  }

  const tests = jobs(workflows['tests.yml']);
  const testEvents = Object.keys(triggers(workflows['tests.yml']));
  if (!testEvents.includes('workflow_call') || testEvents.some(event => !['pull_request', 'workflow_call'].includes(event))) {
    problems.push('tests.yml must expose only lightweight pull_request checks and the stable workflow_call.');
  }
  const caller = jobs(workflows['ci.yml']).tests;
  if (caller?.uses !== './.github/workflows/tests.yml' || caller.condition !== "github.ref == 'refs/heads/main'" || caller.inputs.stable_release !== 'true') {
    problems.push('ci.yml must call the complete test suite only for stable main releases, with stable_release=true.');
  }
  for (const [file, text] of Object.entries(workflows)) {
    for (const job of Object.values(jobs(text))) {
      if (file !== 'ci.yml' && job.uses === './.github/workflows/tests.yml') {
        problems.push(`${file} must not call the full test workflow outside the stable release pipeline.`);
      }
    }
  }
  for (const [file, check] of requiredChecks) {
    if (!Object.values(jobs(workflows[file])).some(job => job.check === check)) {
      problems.push(`${file} no longer reports the required status check "${check}". Branch protection waits for that exact name.`);
    }
  }
  for (const file of new Set(requiredChecks.map(([name]) => name))) {
    const onPullRequest = triggers(workflows[file]).pull_request;
    if (!onPullRequest) problems.push(`${file} does not run on pull_request, so its required checks would never report.`);
    else if (onPullRequest.filtered) problems.push(`${file} filters its pull_request trigger by path, so its required checks would never report on an unrelated pull request and would block it for ever. Gate the work inside the workflow instead.`);
  }

  const aggregator = Object.values(tests).find(job => job.check === 'test_dotnet (Release)');
  if (aggregator) {
    if (!/\balways\(\)/.test(aggregator.condition)) {
      problems.push('"test_dotnet (Release)" has no always() in its condition, so a failed or cancelled job upstream would skip it, and GitHub counts a skipped required check as passed.');
    }
    for (const [id, job] of Object.entries(tests)) {
      if (job === aggregator || aggregator.needs.includes(id)) continue;
      problems.push(`The tests.yml job "${id}" is not in the needs of "test_dotnet (Release)", so nothing requires it. Add it there, or make it a required check of its own.`);
    }
  }

  const fullSuite = "needs.setup_tests.outputs.run_full_suite == 'true'";
  const selection = tests.setup_tests?.steps.find(step => step.id === 'validation');
  if (tests.setup_tests?.outputs.run_full_suite !== '${{ steps.validation.outputs.full_suite }}'
    || selection?.run !== 'node .github/scripts/ci.mjs validation >> "$GITHUB_OUTPUT"'
    || selection.env.CI_EVENT !== '${{ github.event_name }}'
    || selection.env.CI_REF !== '${{ github.ref }}'
    || selection.env.STABLE_RELEASE !== '${{ inputs.stable_release || false }}') {
    problems.push('tests.yml must select full-suite eligibility through ci.mjs using the actual event, ref and stable-release input.');
  }
  for (const [id, job] of Object.entries(tests)) {
    if ((job.runner.startsWith('windows-') || id === 'test_portal') && (job.condition !== fullSuite || !job.needs.includes('setup_tests'))) {
      problems.push(`tests.yml job "${id}" must require stable full-suite eligibility before starting a workload runner.`);
    }
    if (!['build_tests', 'test_shards'].includes(id) && job.runner !== 'ubuntu-latest') {
      problems.push(`tests.yml job "${id}" must keep lightweight PR checks on Linux.`);
    }
  }
  for (const step of tests.test_aitracker?.steps ?? []) {
    if (step.condition === "needs.setup_tests.outputs.run_full_suite != 'true'" && !step.uses
      && step.run.startsWith('echo ') && step.run.includes('$GITHUB_STEP_SUMMARY')) continue;
    if (step.condition !== fullSuite) problems.push(`Tracker step "${step.name}" must require stable full-suite eligibility.`);
  }

  const publish = jobs(workflows['ci.yml']).release;
  if (!publish?.condition.includes('always()') || !publish.condition.includes('!cancelled()')
    || !publish.condition.includes("needs.setup_build.result == 'success'")
    || !publish.condition.includes("needs.packages.result == 'success'")
    || !['setup_build', 'tests', 'packages'].every(id => publish.needs.includes(id))) {
    problems.push('The release job must handle skipped testing-build validation explicitly without ignoring failed packages or cancelled builds.');
  }
  const gateCommand = 'node .github/scripts/ci.mjs release >> "$GITHUB_OUTPUT"';
  const gateIndex = publish?.steps.findIndex(step => step.run === gateCommand) ?? -1;
  const gate = publish?.steps[gateIndex];
  const mutations = publish?.steps.flatMap((step, index) =>
    step.uses?.startsWith('ncipollo/release-action@') || /\bgh release (create|upload|edit)\b/.test(step.run) ? [index] : []) ?? [];
  if (gateIndex < 0 || mutations.some(index => index < gateIndex)
    || gate?.env.CI_REF !== '${{ github.ref }}' || gate?.env.TEST_RESULT !== '${{ needs.tests.result }}') {
    problems.push('Release creation/publication must first require ci.mjs validation of the actual branch and hosted test result.');
  }
  // A tag called main has the short name main too, and skips the hosted suite: classified by its short name, it would
  // build a "Stable" release, and publish it as latest, without running a test.
  const candidate = publish?.steps.find(step => step.uses?.startsWith('ncipollo/release-action@'));
  const published = publish?.steps.find(step => /\bgh release edit\b/.test(step.run));
  if (split(workflows['ci.yml']).some(line => meaningful(line) && /\bgithub\.ref_name\b|\bGITHUB_REF_NAME\b/.test(line))
    || publish?.steps.find(step => step.id === 'gate')?.run !== gateCommand
    || candidate?.with.prerelease !== "${{ steps.gate.outputs.stable != 'true' }}"
    || !candidate?.with.name?.startsWith("${{ steps.gate.outputs.stable == 'true' && 'Stable' || 'Testing' }} build ")
    || published?.env.IS_STABLE !== "${{ steps.gate.outputs.stable == 'true' }}") {
    problems.push('A release\'s name, prerelease flag and latest must all come from the gate\'s stable output (id: gate), never github.ref_name, which is also "main" for a tag called main.');
  }

  const scan = workflows['secret-scan.yml'];
  const pushScan = triggers(scan).push;
  if (!pushScan || pushScan.filters.length
    || !scan.includes("group: secret-scan-${{ github.event_name }}-${{ github.event.pull_request.number || github.run_id }}")
    || !scan.includes("cancel-in-progress: ${{ github.event_name == 'pull_request' }}")) {
    problems.push('Secret scans must run on every push, unfiltered, because a pushed commit is public at once, and cancel only superseded PR scans, never queue away a pushed commit range.');
  }
  if (Object.values(jobs(workflows['copilot-adoption-guidance-links.yml'])).some(job => job.runner !== 'ubuntu-latest')) {
    problems.push('The portable guidance-link check must run on Linux.');
  }
  return problems;
}
