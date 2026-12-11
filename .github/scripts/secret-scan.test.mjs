import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { test } from 'node:test';
import { pathToFileURL } from 'node:url';
import { jobs } from './workflow-contract.mjs';

// Runs secret-scan.yml's scan script, as committed, against synthetic repositories. A stub stands in for gitleaks and
// records what the real one would read: gitleaks splits --log-opts on spaces and runs git log -p -U0 with the parts.
// The allowlist tests check that .gitleaks.toml exempts no more than its descriptions say.

const read = relative => readFileSync(new URL(relative, import.meta.url), 'utf8');
const scanStep = jobs(read('../workflows/secret-scan.yml')).gitleaks?.steps
  .find(step => step.name === 'Scan commits introduced by this ref for secrets');

function findBash() {
  try {
    if (process.platform !== 'win32') return spawnSync('bash', ['--version']).status === 0 ? 'bash' : null;
    // Git for Windows' bash. System32\bash.exe is WSL, which can't run the Windows git the fixtures are built with.
    const bash = resolve(execFileSync('git', ['--exec-path'], { encoding: 'utf8' }).trim(), '..', '..', '..', 'bin', 'bash.exe');
    return existsSync(bash) ? bash : null;
  } catch {
    return null;
  }
}
const bash = findBash();
const skip = bash ? false : 'needs bash, which on Windows is Git Bash';

const stub = [
  'gitleaks() {',
  "  local opts='' parts",
  '  while (( $# )); do',
  '    if [[ "$1" == --log-opts ]]; then opts="$2"; shift; fi',
  '    shift',
  '  done',
  '  read -r -a parts <<< "$opts"',
  "  printf '%s\\n' \"$opts\" > \"$SCAN_RECORD\"",
  // --diff-merges=first-parent implies --patch, which only an explicit --no-patch turns off.
  '  git log --format=%H --no-patch "${parts[@]}" >> "$SCAN_RECORD"',
  '  git log -p -U0 "${parts[@]}" > "$SCAN_RECORD.patch"',
  '}',
].join('\n');

function script() {
  const lines = scanStep.run.split('\n');
  const indent = Math.min(...lines.filter(line => line.trim()).map(line => line.length - line.trimStart().length));
  return `${stub}\n${lines.map(line => line.slice(indent)).join('\n')}\n`;
}

const zero = '0'.repeat(40);
const slash = path => path.replaceAll('\\', '/');
const sorted = values => [...values].sort();

/** An origin with main at c1 and feature at c1 -> c2 -> c3, which each test may change before it scans a fresh clone. */
function fixture(t) {
  const root = mkdtempSync(join(tmpdir(), 'contoso-scan-'));
  t.after(() => rmSync(root, { recursive: true, force: true, maxRetries: 5 }));
  writeFileSync(join(root, 'empty.gitconfig'), '');
  const env = {
    ...Object.fromEntries(Object.entries(process.env).filter(([key]) => !key.toUpperCase().startsWith('GIT_'))),
    GIT_CONFIG_NOSYSTEM: '1',
    GIT_CONFIG_GLOBAL: join(root, 'empty.gitconfig'),
    GIT_AUTHOR_NAME: 'Contoso Tester',
    GIT_AUTHOR_EMAIL: 'tester@contoso.example',
    GIT_COMMITTER_NAME: 'Contoso Tester',
    GIT_COMMITTER_EMAIL: 'tester@contoso.example',
  };
  const git = (cwd, ...args) => execFileSync('git', args, { cwd, env, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  const origin = join(root, 'origin');
  git(root, 'init', '--quiet', '--initial-branch=main', origin);
  // GitHub serves any commit it holds by SHA, including one a force-push left on no branch.
  git(origin, 'config', 'uploadpack.allowAnySHA1InWant', 'true');
  let count = 0;
  const commit = (content = `change ${++count}\n`, file = `file-${count}.txt`) => {
    writeFileSync(join(origin, file), content);
    git(origin, 'add', '--', file);
    git(origin, 'commit', '--quiet', '-m', `Change ${file}`);
    return git(origin, 'rev-parse', 'HEAD');
  };
  const c1 = commit();
  git(origin, 'checkout', '--quiet', '-b', 'feature');
  const c2 = commit();
  const c3 = commit();

  let runs = 0;
  /** Clones origin as the checkout would after the event, then runs the scan script there. */
  const scan = ({ event = 'push', before = zero, deleted = 'false', head, ref = 'refs/heads/feature', base = '', prHead = '', beforeScan }) => {
    const clone = join(root, `clone-${++runs}`);
    // A file URL makes git transfer only what the refs reach, as a fetch from GitHub does; a plain path copies every object.
    git(root, 'clone', '--quiet', pathToFileURL(origin).href, clone);
    git(clone, 'checkout', '--quiet', '--detach', head);
    beforeScan?.(clone);
    const record = join(root, `record-${runs}.txt`);
    const file = join(root, `scan-${runs}.sh`);
    writeFileSync(file, script());
    const result = spawnSync(bash, ['--noprofile', '--norc', '-eo', 'pipefail', slash(file)], {
      cwd: clone,
      encoding: 'utf8',
      env: {
        ...env, EVENT_NAME: event, BEFORE_SHA: before, DELETED: deleted, DEFAULT_BRANCH: 'main',
        PR_BASE_SHA: base, PR_HEAD_SHA: prHead, GITHUB_SHA: head, GITHUB_REF: ref, SCAN_RECORD: slash(record),
      },
    });
    const lines = existsSync(record) ? readFileSync(record, 'utf8').split('\n').filter(Boolean) : null;
    return {
      status: result.status,
      output: `${result.stdout}${result.stderr}`,
      opts: lines?.[0],
      commits: lines && sorted(lines.slice(1)),
      patch: existsSync(`${record}.patch`) ? readFileSync(`${record}.patch`, 'utf8') : '',
      clone,
    };
  };
  const has = (clone, sha) => spawnSync('git', ['cat-file', '-e', `${sha}^{commit}`], { cwd: clone, env }).status === 0;
  return { git, origin, commit, c1, c2, c3, scan, has };
}

function scanned(result, commits, range) {
  assert.equal(result.status, 0, result.output);
  assert.equal(result.opts, `--diff-merges=first-parent ${range}`, result.output);
  assert.deepEqual(result.commits, sorted(commits), result.output);
  assert.doesNotMatch(result.output, /::warning::/);
}

test('the scan step reads exactly the event fields the script relies on', () => {
  assert.ok(scanStep, 'secret-scan.yml has no step "Scan commits introduced by this ref for secrets".');
  assert.deepEqual(scanStep.env, {
    GITHUB_TOKEN: '${{ secrets.GITHUB_TOKEN }}',
    EVENT_NAME: '${{ github.event_name }}',
    BEFORE_SHA: '${{ github.event.before }}',
    DELETED: '${{ github.event.deleted }}',
    DEFAULT_BRANCH: '${{ github.event.repository.default_branch }}',
    PR_BASE_SHA: '${{ github.event.pull_request.base.sha }}',
    PR_HEAD_SHA: '${{ github.event.pull_request.head.sha }}',
  });
});

/** Each global allowlist in .gitleaks.toml: the keys it sets, its condition and the patterns in its paths. */
function allowlists() {
  const toml = read('../../.gitleaks.toml').replace(/\r\n/g, '\n').replace(/"""[\s\S]*?"""/g, '""');
  return toml.split(/^(?:\[\[allowlists\]\]|\[allowlist\])[ \t]*$/m).slice(1).map(table => {
    const body = table.split(/^\[/m)[0];
    const entries = [...body.matchAll(/^[ \t]*(?:"([^"]+)"|'([^']+)'|([A-Za-z][\w-]*))[ \t]*=/gm)]
      .map(match => ({ key: match[1] ?? match[2] ?? match[3], start: match.index, end: match.index + match[0].length }));
    const strings = key => {
      const at = entries.findIndex(entry => entry.key.toLowerCase() === key);
      if (at < 0) return [];
      const text = body.slice(entries[at].end, entries[at + 1]?.start ?? body.length);
      return [...text.matchAll(/'''([\s\S]*?)'''|'([^'\n]*)'|"((?:[^"\\\n]|\\.)*)"/g)]
        .map(([, multiline, literal, basic]) => multiline ?? literal ?? JSON.parse(`"${basic}"`));
    };
    return { keys: entries.map(entry => entry.key), condition: strings('condition')[0], paths: strings('paths') };
  });
}

test('every gitleaks allowlist sets only keys gitleaks reads, and none is keyed on a commit', () => {
  // A commit allowlist hides every finding in that commit, of any rule in any file, and none in a merge that repeats it.
  assert.doesNotMatch(read('../../.gitleaks.toml'), /^\s*["']?commits["']?\s*=/im);
  const tables = allowlists();
  assert.ok(tables.length > 0, '.gitleaks.toml has no allowlists to check.');
  // gitleaks 8.30.1 reads these keys of a global allowlist, in any case, and drops any other without a word
  // (config/config.go, viperGlobalAllowlist). A misspelt targetRules leaves an allowlist exempting every rule.
  const known = ['description', 'condition', 'commits', 'paths', 'regextarget', 'regexes', 'stopwords', 'targetrules'];
  for (const { keys } of tables) {
    assert.deepEqual(keys.filter(key => !known.includes(key.toLowerCase())), [], `An allowlist sets a key gitleaks ignores: ${keys}`);
  }
});

test('no allowlist that exempts whole files from every rule covers a file git tracks', () => {
  const tracked = execFileSync('git', ['ls-files', '-z'], { cwd: new URL('../../', import.meta.url), encoding: 'utf8' })
    .split('\0').filter(Boolean);
  assert.ok(tracked.includes('.gitleaks.toml'), 'git ls-files listed no repository files.');
  for (const { keys, condition, paths } of allowlists()) {
    const has = name => keys.some(key => key.toLowerCase() === name);
    // Limited to some rules, or to findings whose value also matches, the exemption is narrower than the file.
    if (has('targetrules') || (condition?.toUpperCase() === 'AND' && (has('regexes') || has('stopwords')))) continue;
    for (const path of paths) {
      let pattern;
      try {
        pattern = new RegExp(path.replace(/^\(\?i\)/, ''), path.startsWith('(?i)') ? 'iu' : 'u');
      } catch (error) {
        assert.fail(`gitleaks reads the allowlist path '${path}' as a Go regular expression, which this test can't: ${error.message}`);
      }
      assert.deepEqual(tracked.filter(file => pattern.test(file)), [], `The allowlist path '${path}' hides tracked files from every rule.`);
    }
  }
});

test('a pull request scans the commits it adds to its base', { skip }, t => {
  const { c1, c2, c3, scan } = fixture(t);
  scanned(scan({ event: 'pull_request', before: '', head: c3, base: c1, prHead: c3 }), [c2, c3], `${c1}..${c3}`);
});

test('a pull request whose commits are missing from the checkout fails the scan', { skip }, t => {
  const { c1, c3, scan } = fixture(t);
  const result = scan({ event: 'pull_request', before: '', head: c3, base: c1, prHead: 'deadbeef'.repeat(5) });
  assert.equal(result.status, 1, result.output);
  assert.match(result.output, /not in the checkout/);
  assert.equal(result.commits, null);
});

test('a push scans the commits added since the previous tip', { skip }, t => {
  const { c2, c3, scan } = fixture(t);
  scanned(scan({ before: c2, head: c3 }), [c3], `${c2}..${c3}`);
});

test('a new branch scans every commit the default branch lacks', { skip }, t => {
  const { c1, c2, c3, scan } = fixture(t);
  scanned(scan({ head: c3 }), [c2, c3], `${c1}..${c3}`);
});

test('a new tag on a commit the default branch already has adds nothing to scan', { skip }, t => {
  const { c1, scan } = fixture(t);
  scanned(scan({ head: c1, ref: 'refs/tags/v1' }), [], `${c1}..${c1}`);
});

test('a force-push fetches the old tip by SHA and scans only the rewritten commits', { skip }, t => {
  const { git, origin, commit, c2, c3, scan, has } = fixture(t);
  git(origin, 'reset', '--quiet', '--hard', c2);
  const c4 = commit();
  const result = scan({ before: c3, head: c4, beforeScan: clone => assert.equal(has(clone, c3), false, 'The clone already has the old tip.') });
  scanned(result, [c4], `${c3}..${c4}`);
  assert.equal(has(result.clone, c3), true);
});

test('a previous tip that cannot be fetched falls back to every commit the default branch lacks, with a warning', { skip }, t => {
  const { c1, c2, c3, scan } = fixture(t);
  const before = 'deadbeef'.repeat(5);
  const result = scan({ before, head: c3 });
  assert.equal(result.status, 0, result.output);
  assert.match(result.output, new RegExp(`::warning::The push's previous commit ${before} can't be fetched`));
  assert.equal(result.opts, `--diff-merges=first-parent ${c1}..${c3}`);
  assert.deepEqual(result.commits, sorted([c2, c3]));
});

test('a branch that shares no history with the default branch scans every commit it reaches', { skip }, t => {
  const { git, origin, commit, scan } = fixture(t);
  git(origin, 'checkout', '--quiet', '--orphan', 'lonely');
  git(origin, 'rm', '-r', '--quiet', '--cached', '.');
  const o1 = commit();
  const o2 = commit();
  const result = scan({ head: o2, ref: 'refs/heads/lonely' });
  assert.match(result.output, new RegExp(`${o2} shares no history with main`));
  scanned(result, [o1, o2], o2);
});

test('a push that deletes a branch scans nothing and passes', { skip }, t => {
  const { c1, scan } = fixture(t);
  const result = scan({ deleted: 'true', head: c1 });
  assert.equal(result.status, 0, result.output);
  assert.match(result.output, /This push deleted refs\/heads\/feature, so it added no commits to scan\./);
  assert.equal(result.commits, null);
});

test('a manual run on a commit the default branch has scans that commit', { skip }, t => {
  const { c1, scan } = fixture(t);
  scanned(scan({ event: 'workflow_dispatch', before: '', head: c1, ref: 'refs/heads/main' }), [c1], `${c1}^!`);
});

test('a change made while resolving a merge is scanned, which git log -p alone would miss', { skip }, t => {
  const { git, origin, commit, c1, c3, scan } = fixture(t);
  git(origin, 'checkout', '--quiet', '-b', 'side', c1);
  const s1 = commit();
  git(origin, 'checkout', '--quiet', 'feature');
  git(origin, 'merge', '--quiet', '--no-ff', '--no-commit', 'side');
  const marker = 'contoso-merge-only-change';
  writeFileSync(join(origin, 'merge-only.txt'), `${marker}\n`);
  git(origin, 'add', '--', 'merge-only.txt');
  git(origin, 'commit', '--quiet', '-m', 'Merge side');
  const merge = git(origin, 'rev-parse', 'HEAD');
  const result = scan({ before: c3, head: merge });
  scanned(result, [s1, merge], `${c3}..${merge}`);
  assert.ok(result.patch.includes(`+${marker}`), result.patch);
  assert.ok(!git(result.clone, 'log', '-p', '-U0', `${c3}..${merge}`).includes(marker), 'Without the option, git log -p would show the change after all.');
});
