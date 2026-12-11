// Check the hosted-run budget and release gate without installing dependencies on every PR.
// Required status names remain compatible, but only stable releases may select the workload suite.

const meaningful = line => line.trim() !== '' && !line.trimStart().startsWith('#');
const indentOf = line => line.length - line.trimStart().length;
const unquote = value => value.replace(/\s+#.*$/, '').trim().replace(/^(['"])(.*)\1$/, '$2');
const flowList = value => value.replace(/^\[|\]$/g, '').split(',').map(unquote).filter(Boolean);
// A key's inline value without its comment: "push: # every push" has none.
const inline = value => value.replace(/(^|\s+)#.*$/, '').trim();

/** The direct children of a block ({ start, end } line indexes), each with the extent of its own body. */
function children(lines, range) {
  const found = [];
  let indent = null;
  for (let i = range.start; i < range.end; i++) {
    if (!meaningful(lines[i])) continue;
    indent ??= indentOf(lines[i]);
    if (indentOf(lines[i]) !== indent) continue;
    // A quoted key means the same as a bare one: 'push': is push:.
    const match = /^(?:(['"])([\w.-]+)\1|([\w.-]+)):(.*)$/.exec(lines[i].trim());
    if (!match) continue;
    let end = i + 1;
    // A list may sit at its key's own indentation, so a "- " line there still belongs to the key.
    while (end < range.end && (!meaningful(lines[end]) || indentOf(lines[end]) > indent
      || (indentOf(lines[end]) === indent && lines[end].trim().startsWith('- ')))) end++;
    found.push({ key: match[2] ?? match[3], value: match[4].trim(), start: i + 1, end });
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
    const own = Object.fromEntries(fields.map(item => [item.key, unquote(item.value)]));
    return {
      ...own,
      fields: own,
      condition: unquote(field('if')?.value ?? ''),
      // A block scalar (|, >, |-, >+2 and so on) holds the script on the lines below.
      run: !run ? '' : /^[|>][-+1-9]*$/.test(inline(run.value)) ? body.slice(run.start, run.end).join('\n') : unquote(run.value),
      env: values(body, field('env')),
      with: values(body, field('with')),
      // Everything the step says, comments aside, including a script passed as an input.
      text: body.filter(meaningful).join('\n'),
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
    const flow = inline(event.value);
    return [event.key, {
      paths: paths ? listItems(lines, paths) : null,
      filtered: Boolean(paths || ignored) || /(?:^|[{,\s])paths(?:-ignore)?\s*:/.test(flow),
      branches: !branches ? null : branches.value ? flowList(branches.value) : listItems(lines, branches),
      // Anything in the event's body, or on its own line, as in the flow mapping push: {branches: [main]}.
      configured: !['', '~', 'null', '{}'].includes(flow) || lines.slice(event.start, event.end).some(meaningful),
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
      fields: values(lines, job),
      steps: steps(lines, job),
    }];
  }));
}

// A step or job that sets continue-on-error to anything but false carries on past a failure.
const tolerant = fields => 'continue-on-error' in fields && !['false', 'False', 'FALSE'].includes(fields['continue-on-error']);

// The method a gh api or curl command names, upper-cased, or undefined if it names none.
const methodOf = (line, flags) => new RegExp(`(?:^|\\s)(?:${flags})[\\s=]*['"]?([A-Za-z]+)`).exec(line)?.[1]?.toUpperCase();

/**
 * Whether a step creates, changes or deletes a GitHub release: a release action, a gh release command other than
 * download, list, view or verify, a gh api or curl request to a releases endpoint that isn't a GET, or an Octokit
 * release call. Shell continuation lines are joined first, so a command split over several lines is read whole.
 */
export function changesRelease(step) {
  const text = step.text.replace(/\\\n\s*/g, ' ');
  const lines = text.split('\n');
  return /release/i.test(step.uses?.split('@')[0] ?? '')
    || /\bgh\s+release\s+(?!(?:download|list|view|verify)\b)[\w-]/.test(text)
    || lines.some(line => /\bgh\s+api\b/.test(line) && /\breleases\b/.test(line)
      && (methodOf(line, '-X|--method') ?? (/(?:^|\s)(?:-f|-F|--field|--raw-field|--input)(?:[\s=]|$)/.test(line) ? 'POST' : 'GET')) !== 'GET')
    || lines.some(line => /\bcurl\b/.test(line) && /\breleases\b/.test(line)
      && (methodOf(line, '-X|--request') ?? (/(?:^|\s)(?:-d|--data[\w-]*|-F|--form|-T|--upload-file|--json)(?:[\s=]|$)/.test(line) ? 'POST' : 'GET')) !== 'GET')
    || /\b(?:createRelease|updateRelease|deleteRelease|uploadReleaseAsset|updateReleaseAsset|deleteReleaseAsset)\b/.test(text);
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
  const mutations = publish?.steps.flatMap((step, index) => changesRelease(step) ? [index] : []) ?? [];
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
  // A skipped step fails nothing, so a condition on the gate, a package check or the asset verification would let the
  // release go ahead without it. Only publication waits for a setting.
  if (publish?.steps.some(step => step !== published && 'if' in step.fields)) {
    problems.push('Every release job step except publication must run unconditionally (no if:): a skipped gate, package check or asset verification fails nothing, so the release would go ahead without it.');
  }
  if (publish?.steps.some(step => tolerant(step.fields))) {
    problems.push('No release job step may set continue-on-error: a failed gate, package check or verification must stop the release.');
  }
  if (candidate?.with.draft !== 'true' || candidate.with.makeLatest !== 'false') {
    problems.push('The release candidate must be created as a draft that is not marked latest, so nothing is public before every asset is verified.');
  }
  const publishCommand = 'gh release edit "$RELEASE_TAG" --draft=false --latest="$IS_STABLE"';
  const verifyIndex = publish?.steps.findIndex(step => step.run.split('\n')
    .some(line => line.trim().startsWith('node .github/scripts/prepare-release.mjs verify '))) ?? -1;
  if (published?.run !== publishCommand || published.condition !== "vars.PUBLISH_RELEASES == 'true'"
    || verifyIndex < 0 || publish.steps.indexOf(published) < verifyIndex) {
    problems.push(`Publication must run exactly ${publishCommand}, only when PUBLISH_RELEASES is 'true', and only after the step that verifies every downloaded asset.`);
  }
  const elsewhere = Object.entries(workflows).flatMap(([file, text]) => Object.entries(jobs(text))
    .filter(([id]) => file !== 'ci.yml' || id !== 'release')
    .flatMap(([id, job]) => job.steps.filter(changesRelease).map(step => `${file} job "${id}" step "${step.name ?? step.uses ?? step.run}"`)));
  const releaseChanges = publish?.steps.filter(changesRelease) ?? [];
  if (elsewhere.length || releaseChanges.length !== 2 || !releaseChanges.includes(candidate) || !releaseChanges.includes(published)) {
    problems.push(`Only the release job's draft candidate and its publication step may create or change a GitHub release${elsewhere.length ? `, but so does ${elsewhere.join(', ')}` : ''}.`);
  }

  const scan = workflows['secret-scan.yml'];
  const scanLines = split(scan);
  const pushScan = triggers(scan).push;
  const concurrency = section(scanLines, { start: 0, end: scanLines.length }, 'concurrency');
  const queue = values(scanLines, concurrency);
  if (!pushScan || pushScan.configured || !concurrency || inline(concurrency.value) || Object.keys(queue).length !== 2
    || queue.group !== 'secret-scan-${{ github.event_name }}-${{ github.event.pull_request.number || github.run_id }}'
    || queue['cancel-in-progress'] !== "${{ github.event_name == 'pull_request' }}") {
    problems.push('Secret scans must run on every push, unfiltered, because a pushed commit is public at once, and cancel only superseded PR scans, never queue away a pushed commit range.');
  }
  const scanJobs = jobs(scan);
  for (const [id, job] of Object.entries(scanJobs)) {
    if ('if' in job.fields || 'concurrency' in job.fields || tolerant(job.fields)
      || job.steps.some(step => 'if' in step.fields || tolerant(step.fields))) {
      problems.push(`secret-scan.yml job "${id}" must run every step unconditionally and fail when one fails: no if:, continue-on-error or concurrency of its own.`);
    }
  }
  const scans = Object.values(scanJobs).flatMap(job => job.steps).flatMap(step => step.run.split('\n'))
    .filter(line => /\bgitleaks\s+(?:git|detect)\b/.test(line));
  if (!scans.length || scans.some(line => !line.includes('--log-opts "--diff-merges=first-parent '))) {
    problems.push('Every gitleaks scan of git history must pass --log-opts "--diff-merges=first-parent <range>": git log -p shows no changes for a merge commit, so a secret added in a merge would go unseen.');
  }
  if (Object.values(jobs(workflows['copilot-adoption-guidance-links.yml'])).some(job => job.runner !== 'ubuntu-latest')) {
    problems.push('The portable guidance-link check must run on Linux.');
  }
  return problems;
}
