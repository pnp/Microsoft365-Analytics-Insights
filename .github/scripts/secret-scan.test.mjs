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
  // gitleaks exits 1 when it finds a secret.
  '  return "${SCAN_EXIT:-0}"',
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
  const scan = ({ event = 'push', before = zero, deleted = 'false', head, ref = 'refs/heads/feature', eventRef = ref, base = '', prHead = '', beforeScan, fail = false }) => {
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
        ...env, EVENT_NAME: event, EVENT_REF: eventRef, BEFORE_SHA: before, DELETED: deleted, DEFAULT_BRANCH: 'main',
        PR_BASE_SHA: base, PR_HEAD_SHA: prHead, GITHUB_SHA: head, GITHUB_REF: ref, SCAN_RECORD: slash(record),
        SCAN_EXIT: fail ? '1' : '0',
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
    EVENT_REF: '${{ github.event.ref }}',
    BEFORE_SHA: '${{ github.event.before }}',
    DELETED: '${{ github.event.deleted }}',
    DEFAULT_BRANCH: '${{ github.event.repository.default_branch }}',
    PR_BASE_SHA: '${{ github.event.pull_request.base.sha }}',
    PR_HEAD_SHA: '${{ github.event.pull_request.head.sha }}',
  });
});

/**
 * Reads the TOML that .gitleaks.toml uses: tables, arrays of tables, the four kinds of string, booleans, integers and
 * arrays. It throws on anything else, such as an inline table or a dotted key, so that an exemption written in a form
 * it doesn't read fails the test instead of going unchecked.
 */
function parseToml(source) {
  const text = source.replace(/\r\n/g, '\n');
  let i = 0;
  const fail = message => {
    throw new Error(`.gitleaks.toml line ${text.slice(0, i).split('\n').length}: ${message}`);
  };
  const take = pattern => {
    pattern.lastIndex = i;
    const match = pattern.exec(text);
    if (match) i = pattern.lastIndex;
    return match;
  };
  const space = () => take(/[ \t]*/y);
  const comment = () => {
    while (i < text.length && text[i] !== '\n') i++;
  };
  const endOfLine = () => {
    space();
    if (text[i] === '#') comment();
    if (i < text.length && text[i] !== '\n') fail(`unexpected ${JSON.stringify(text[i])}`);
    i++;
  };

  const escapes = { b: '\b', t: '\t', n: '\n', f: '\f', r: '\r', '"': '"', '\\': '\\' };
  const escape = () => {
    const letter = text[i++];
    if (Object.hasOwn(escapes, letter)) return escapes[letter];
    if (letter === 'u' || letter === 'U') {
      const digits = take(letter === 'u' ? /[0-9A-Fa-f]{4}/y : /[0-9A-Fa-f]{8}/y);
      if (!digits) fail(`\\${letter} needs ${letter === 'u' ? 4 : 8} hex digits`);
      const code = parseInt(digits[0], 16);
      if (code > 0x10ffff || (code >= 0xd800 && code <= 0xdfff)) fail(`\\${letter}${digits[0]} is not a Unicode scalar value`);
      return String.fromCodePoint(code);
    }
    return fail(`unknown escape ${JSON.stringify(`\\${letter ?? ''}`)}`);
  };
  const basic = () => {
    let out = '';
    for (i++; ;) {
      const character = text[i];
      if (character === undefined || character === '\n') fail('unterminated string');
      i++;
      if (character === '"') return out;
      out += character === '\\' ? escape() : character;
    }
  };
  const literal = () => {
    const end = text.indexOf("'", i + 1);
    const newline = text.indexOf('\n', i + 1);
    if (end < 0 || (newline >= 0 && newline < end)) fail('unterminated string');
    const out = text.slice(i + 1, end);
    i = end + 1;
    return out;
  };
  // A closing delimiter may follow up to two quotes of the string's own.
  const closing = quote => {
    let count = 0;
    while (text[i + count] === quote) count++;
    if (count > 5) fail('more quotes than a multi-line string can end with');
    i += count;
    return quote.repeat(count - 3);
  };
  const multilineBasic = () => {
    i += 3;
    if (text[i] === '\n') i++;
    let out = '';
    for (;;) {
      if (i >= text.length) fail('unterminated string');
      if (text.startsWith('"""', i)) return out + closing('"');
      const character = text[i++];
      if (character !== '\\') out += character;
      // A backslash that ends a line drops the line break and the white space after it.
      else if (!take(/[ \t]*\n[ \t\n]*/y)) out += escape();
    }
  };
  const multilineLiteral = () => {
    i += 3;
    if (text[i] === '\n') i++;
    const end = text.indexOf("'''", i);
    if (end < 0) fail('unterminated string');
    const out = text.slice(i, end);
    i = end;
    return out + closing("'");
  };
  const key = () => {
    if (text[i] === '"') return basic();
    if (text[i] === "'") return literal();
    return take(/[A-Za-z0-9_-]+/y)?.[0] ?? fail('expected a key');
  };
  const gap = () => {
    for (;;) {
      take(/[ \t\n]*/y);
      if (text[i] !== '#') return;
      comment();
    }
  };
  const array = () => {
    const items = [];
    for (i++; ;) {
      gap();
      if (i >= text.length) fail('unterminated array');
      if (text[i] === ']') break;
      items.push(value());
      gap();
      if (text[i] === ',') i++;
      else if (text[i] === ']') break;
      else fail('expected , or ] in an array');
    }
    i++;
    return items;
  };
  const value = () => {
    if (text.startsWith('"""', i)) return multilineBasic();
    if (text.startsWith("'''", i)) return multilineLiteral();
    if (text[i] === '"') return basic();
    if (text[i] === "'") return literal();
    if (text[i] === '[') return array();
    if (text[i] === '{') fail('inline tables are not read by this test');
    const scalar = take(/(?:true|false|[+-]?(?:0|[1-9](?:_?\d)*))(?=[ \t,\]#\n]|$)/y)?.[0];
    if (scalar === undefined) fail("a value this test doesn't read");
    return scalar === 'true' ? true : scalar === 'false' ? false : Number(scalar.replaceAll('_', ''));
  };

  const root = {};
  // Tables that exist only because a header named a table inside them, which a later header may still define.
  const implicit = new WeakSet();
  const arrays = new WeakSet();
  const isTable = item => item !== null && typeof item === 'object' && !Array.isArray(item);
  // gitleaks reads keys in any case, so two that differ only by case would leave it to pick one.
  const lookup = (table, name) => {
    const found = Object.keys(table).find(existing => existing.toLowerCase() === name.toLowerCase());
    if (found !== undefined && found !== name) fail(`keys ${found} and ${name} differ only by case, and gitleaks reads keys in any case`);
    return found;
  };
  const set = (table, name, item) => {
    if (lookup(table, name) !== undefined) fail(`${name} is set twice`);
    Object.defineProperty(table, name, { value: item, enumerable: true, writable: true, configurable: true });
    return item;
  };
  const header = () => {
    const isArray = text.startsWith('[[', i);
    i += isArray ? 2 : 1;
    const names = [];
    do {
      space();
      names.push(key());
      space();
    } while (text[i] === '.' && ++i);
    if (!text.startsWith(isArray ? ']]' : ']', i)) fail('expected the end of a table header');
    i += isArray ? 2 : 1;
    endOfLine();
    let table = root;
    for (const name of names.slice(0, -1)) {
      const found = lookup(table, name);
      if (found === undefined) {
        table = set(table, name, {});
        implicit.add(table);
        continue;
      }
      const next = arrays.has(table[found]) ? table[found].at(-1) : table[found];
      if (!isTable(next)) fail(`${name} is not a table`);
      table = next;
    }
    const name = names.at(-1);
    const found = lookup(table, name);
    if (isArray) {
      if (found !== undefined && !arrays.has(table[found])) fail(`${name} is already defined as something other than an array of tables`);
      const list = found === undefined ? set(table, name, []) : table[found];
      arrays.add(list);
      const child = {};
      list.push(child);
      return child;
    }
    if (found === undefined) return set(table, name, {});
    if (!implicit.has(table[found])) fail(`[${names.join('.')}] is defined twice`);
    implicit.delete(table[found]);
    return table[found];
  };

  let table = root;
  while (i < text.length) {
    space();
    if (i >= text.length || text[i] === '\n' || text[i] === '#') endOfLine();
    else if (text[i] === '[') table = header();
    else {
      const name = key();
      space();
      if (text[i] === '.') fail('dotted keys are not read by this test');
      if (text[i] !== '=') fail('expected =');
      i++;
      space();
      set(table, name, value());
      endOfLine();
    }
  }
  return root;
}

// Values a real secret could take. A regex that matches one would hide that secret wherever it applies.
const alphanumerics = 'abcdefghijklmnopqrstuvwxyz0123456789';
const genericValues = ['', 'x', alphanumerics.repeat(2), alphanumerics.toUpperCase().repeat(2),
  `${[...alphanumerics.repeat(2)].map((character, at) => at % 2 ? character.toUpperCase() : character).join('')}+/=-_.`];
const genericPaths = ['', 'x', 'contoso.json', 'src/contoso/app.json', 'src/contoso/App.config'];

/**
 * The exact values an allowlist regex matches: ^, then literal characters (punctuation may be escaped) and groups of
 * alternatives written the same way, then $. Anything else throws, with the reason: a regex that can match a value no
 * one wrote down could match a real secret.
 */
function exactValues(regex) {
  const end = /(\\*)\$$/.exec(regex);
  if (/^\(\?[^:]/.test(regex)) throw new Error('it sets flags');
  if (!regex.startsWith('^') || !end || end[1].length % 2) throw new Error('it must start with ^ and end with $');
  const body = regex.slice(1, -1);
  let i = 0;
  const sequence = () => {
    let found = [''];
    while (i < body.length && body[i] !== '|' && body[i] !== ')') {
      const next = atom();
      found = found.flatMap(prefix => next.map(suffix => prefix + suffix));
      if (found.length > 1000) throw new Error('it matches more than 1000 values');
    }
    return found;
  };
  const alternatives = () => {
    const found = sequence();
    while (body[i] === '|') {
      i++;
      found.push(...sequence());
    }
    return found;
  };
  const atom = () => {
    const character = body[i];
    if (character === '(') {
      i++;
      if (body[i] === '?') {
        if (body[i + 1] !== ':') throw new Error('it has a group other than (...) or (?:...)');
        i += 2;
      }
      const found = alternatives();
      if (body[i] !== ')') throw new Error('it has a ( without a )');
      i++;
      return found;
    }
    if (character === '\\') {
      const escaped = body[i + 1];
      // Go reads a backslash before punctuation as that character, and before a letter or digit as a class, an
      // assertion or a code.
      if (escaped === undefined || !/^[!-/:-@[-`{-~]$/.test(escaped)) throw new Error(`it has the escape \\${escaped ?? ''}, which is not a literal character`);
      i += 2;
      return [escaped];
    }
    if (character === '[') throw new Error('it has a character class');
    if (character === '.') throw new Error('it has a . that matches any character');
    if ('*+?{'.includes(character)) throw new Error('it has a quantifier');
    if ('^$'.includes(character)) throw new Error('it has an anchor inside the value');
    if (']}'.includes(character)) throw new Error(`it has an unescaped ${character}`);
    i++;
    return [character];
  };
  const found = sequence();
  if (body[i] === '|') throw new Error('it has a | outside a group, so it is not one anchored value');
  if (body[i] === ')') throw new Error('it has a ) without a (');
  return found;
}

/**
 * Every way .gitleaks.toml could exempt more than a specific value or an untracked file, as gitleaks 8.30.1 reads it
 * (config/config.go, config/allowlist.go and detect/detect.go): it reads keys in any case, drops a key it doesn't know
 * without a word, treats an empty targetRules as every rule, has an AND allowlist check only the criteria it names,
 * matches regexes against the whole line or match if regexTarget says so, and exempts any secret containing a stopword.
 */
function allowlistProblems(text, tracked) {
  const config = parseToml(text);
  const problems = [];
  const get = (table, name) => table[Object.keys(table).find(existing => existing.toLowerCase() === name)];
  const isTable = item => item !== null && typeof item === 'object' && !Array.isArray(item);
  for (const name of Object.keys(config)) {
    if (!['title', 'description', 'minversion', 'extend', 'allowlist', 'allowlists'].includes(name.toLowerCase())) {
      problems.push(`.gitleaks.toml sets ${name}, which this test doesn't check: extend this test first.`);
    }
  }
  const extend = get(config, 'extend');
  if (!isTable(extend) || Object.keys(extend).length !== 1 || get(extend, 'usedefault') !== true) {
    problems.push('.gitleaks.toml must extend the default rules with exactly [extend] useDefault = true: without it gitleaks has only the rules the file defines, disabledRules turns default rules off, and path or url swaps them for other rules.');
  }

  const tables = [];
  for (const name of ['allowlist', 'allowlists']) {
    const found = get(config, name);
    if (found === undefined) continue;
    const list = name === 'allowlist' ? [found] : found;
    if (Array.isArray(list) && list.every(isTable)) tables.push(...list);
    else problems.push(`.gitleaks.toml's ${name} must be ${name === 'allowlist' ? 'a table' : 'an array of tables'}.`);
  }
  const lists = ['commits', 'paths', 'regexes', 'stopwords', 'targetrules'];
  const strings = ['description', 'condition', 'regextarget'];
  const compile = pattern => pattern.startsWith('(?i)') ? new RegExp(pattern.slice(4), 'iu') : new RegExp(pattern, 'u');
  tables.forEach((table, index) => {
    const label = `allowlist ${index + 1}`;
    for (const name of Object.keys(table)) {
      if (![...lists, ...strings].includes(name.toLowerCase())) {
        problems.push(`${label} sets ${name}, which gitleaks ignores without a word: a misspelt targetRules would exempt every rule.`);
      }
    }
    for (const name of lists) {
      const found = get(table, name);
      if (found !== undefined && !(Array.isArray(found) && found.every(item => typeof item === 'string'))) problems.push(`${label}'s ${name} must be an array of strings.`);
    }
    for (const name of strings) {
      const found = get(table, name);
      if (found !== undefined && typeof found !== 'string') problems.push(`${label}'s ${name} must be a string.`);
    }
    const listed = name => {
      const found = get(table, name);
      return Array.isArray(found) ? found.filter(item => typeof item === 'string') : [];
    };
    if (get(table, 'commits') !== undefined) {
      problems.push(`${label} is keyed on commits: it covers those commits alone, not a merge commit that carries the same change, which the scan also reads, and unless targetRules, and condition = "AND" with paths, narrow it, it hides other findings in them too.`);
    }
    for (const regex of listed('regexes')) {
      if (!regex) {
        problems.push(`${label} has an empty regex, which matches every finding.`);
        continue;
      }
      let values;
      try {
        values = exactValues(regex);
      } catch (error) {
        problems.push(`${label}'s regex '${regex}' doesn't name exact values: ${error.message}.`);
        continue;
      }
      if (genericValues.some(probe => values.includes(probe))) problems.push(`${label}'s regex '${regex}' matches a generic value, so it would hide real secrets.`);
    }
    // gitleaks matches the regexes against the secret, unless regexTarget makes it the whole match or the whole line.
    const target = get(table, 'regextarget');
    if (target !== undefined && target !== 'secret') {
      problems.push(`${label} sets regexTarget = '${target}': only the secret, which is what gitleaks reads when it is unset, keeps a regex to the exact values it names.`);
    }
    if (listed('stopwords').length) {
      problems.push(`${label} has stopwords, and gitleaks exempts every secret that contains one: name exact values in regexes instead.`);
    }
    const targetRules = get(table, 'targetrules');
    const condition = get(table, 'condition');
    // gitleaks upper-cases the condition but doesn't trim it.
    const narrow = (Array.isArray(targetRules) && targetRules.length > 0 && targetRules.every(rule => typeof rule === 'string' && rule))
      || (typeof condition === 'string' && ['AND', '&&'].includes(condition.toUpperCase()) && listed('regexes').length > 0);
    for (const path of listed('paths')) {
      if (!path) {
        problems.push(`${label} has an empty path, which matches every file.`);
        continue;
      }
      let pattern;
      try {
        pattern = compile(path);
      } catch (error) {
        problems.push(`gitleaks reads ${label}'s path '${path}' as a Go regular expression, which this test can't: ${error.message}`);
        continue;
      }
      if (genericPaths.some(probe => pattern.test(probe))) problems.push(`${label}'s path '${path}' matches a generic file name.`);
      else if (!narrow && tracked.some(file => pattern.test(file))) {
        problems.push(`The allowlist path '${path}' hides tracked files from every rule: ${tracked.filter(file => pattern.test(file)).join(', ')}.`);
      }
    }
    if (['paths', 'regexes', 'stopwords'].every(name => {
      const found = get(table, name);
      return found === undefined || (Array.isArray(found) && found.length === 0);
    })) problems.push(`${label} names no paths, regexes or stopwords.`);
  });
  return problems;
}

test('the real .gitleaks.toml extends the default rules and exempts only specific values or untracked files', () => {
  const text = read('../../.gitleaks.toml');
  const tracked = execFileSync('git', ['ls-files', '-z'], { cwd: new URL('../../', import.meta.url), encoding: 'utf8' })
    .split('\0').filter(Boolean);
  assert.ok(tracked.includes('.gitleaks.toml'), 'git ls-files listed no repository files.');
  assert.ok(parseToml(text).allowlists?.length > 0, '.gitleaks.toml has no allowlists to check.');
  assert.deepEqual(allowlistProblems(text, tracked), []);
});

test('an allowlist exempts whole files only from the rules it names, or only for the values it names', () => {
  const base = 'title = "Contoso"\n\n[extend]\nuseDefault = true\n\n';
  const tracked = ['src/Contoso/App.config', '.gitleaks.toml'];
  const path = "paths = ['''^src/Contoso/App\\.config$''']";
  const specific = "regexes = ['''^contoso-placeholder$''']";
  const one = (body, expected, config = `${base}${body}\n`) => {
    const problems = allowlistProblems(config, tracked);
    assert.equal(problems.length, 1, `${config}\n${problems.join('\n')}`);
    assert.match(problems[0], expected, config);
  };
  const hides = /^The allowlist path '\^src\/Contoso\/App\\\.config\$' hides tracked files from every rule: src\/Contoso\/App\.config\.$/;
  // gitleaks reads an empty targetRules as every rule, and an AND allowlist with no regexes as the paths alone.
  one(`[[allowlists]]\ntargetRules = []\n${path}`, hides);
  one(`[[allowlists]]\ncondition = "AND"\nregexes = []\n${path}`, hides);
  // A comment after a header still starts a table.
  one(`[[allowlists]] # Contoso fixtures\n${path}`, hides);
  one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\nregexes = ['']`, /empty regex/);
  const inexact = /doesn't name exact values: it must start with \^ and end with \$\.$/;
  one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\nregexes = ['''.*''']`, inexact);
  one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\nregexes = ['''contoso-placeholder''']`, inexact);
  one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\nregexes = ['''^contoso-placeholder\\$''']`, inexact);
  // gitleaks matches a regex anywhere in the secret, so only an anchored list of literal values is exact.
  for (const [regex, reason] of [
    ['(?i)^contoso-placeholder$', /it sets flags/],
    ['^(?i)contoso-placeholder$', /a group other than/],
    ['^contoso-[a-z]+$', /a character class/],
    ['^contoso-placeholder+$', /a quantifier/],
    ['^contoso.placeholder$', /a \. that matches any character/],
    ['^contoso\\dplaceholder$', /the escape \\d, which is not a literal character/],
    ['^contoso|placeholder$', /a \| outside a group/],
    ['^contoso$|^placeholder$', /an anchor inside the value/],
    ['^(contoso-placeholder$', /a \( without a \)/],
    ['^contoso-placeholder)$', /a \) without a \(/],
  ]) {
    one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\nregexes = ['''${regex}''']`, new RegExp(`doesn't name exact values: .*${reason.source}`));
  }
  one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\nregexes = ['''^x$''']`, /regex '\^x\$' matches a generic value/);
  one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\nregexes = ['''^(contoso|)$''']`, /matches a generic value/);
  for (const target of ['line', 'match']) {
    one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\nregexTarget = "${target}"\n${specific}`, new RegExp(`sets regexTarget = '${target}'`));
  }
  one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\nstopwords = ["contoso-placeholder"]`, /has stopwords, and gitleaks exempts every secret that contains one/);
  // Stopwords don't make an AND allowlist specific: a secret need only contain one.
  assert.deepEqual(allowlistProblems(`${base}[[allowlists]]\ncondition = "AND"\nstopwords = ["contoso-placeholder"]\n${path}\n`, tracked), [
    'allowlist 1 has stopwords, and gitleaks exempts every secret that contains one: name exact values in regexes instead.',
    "The allowlist path '^src/Contoso/App\\.config$' hides tracked files from every rule: src/Contoso/App.config.",
  ]);
  one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\npaths = ['''\\.json$''']`, /path '\\\.json\$' matches a generic file name/);
  one(`[[allowlists]]\ntargetRules = ["generic-api-key"]\ncondition = "AND"\n${specific}\ncommits = ["${'0'.repeat(40)}"]`, /keyed on commits/);
  one(`[[allowlists]]\ntargetRule = ["generic-api-key"]\n${specific}`, /sets targetRule, which gitleaks ignores without a word/);
  one('[[rules]]\nid = "contoso"\nregex = \'\'\'contoso\'\'\'', /sets rules, which this test doesn't check/);
  one('[[allowlists]]\ndescription = "Contoso"', /names no paths, regexes or stopwords/);
  const extend = /must extend the default rules with exactly \[extend\] useDefault = true/;
  const narrow = `[[allowlists]]\ntargetRules = ["generic-api-key"]\n${path}\n`;
  one('', extend, `[extend]\nuseDefault = false\n\n${narrow}`);
  one('', extend, `[extend]\nuseDefault = true\ndisabledRules = ["generic-api-key"]\n\n${narrow}`);
  one('', extend, narrow);
  // Forms the reader doesn't read fail the test, instead of hiding what they say.
  for (const [body, error] of [
    ["allowlists = [{ paths = ['x'] }]", /inline tables/],
    [`[[allowlists]]\nregexes.secret = ['x']`, /dotted keys/],
    [`[[allowlists]]\ntargetRules = ["generic-api-key"]\ntargetrules = []\n${path}`, /differ only by case/],
  ]) {
    assert.throws(() => allowlistProblems(`${base}${body}\n`, tracked), error, body);
  }
  assert.deepEqual(allowlistProblems(`${base}[[allowlists]]\ntargetRules = ["generic-api-key"]\n${path}\n`, tracked), []);
  assert.deepEqual(allowlistProblems(`${base}[[allowlists]]\ncondition = "AND"\n${specific}\n${path}\n`, tracked), []);
  assert.deepEqual(allowlistProblems(`${base}[[allowlists]]\ncondition = "AND"\nregexTarget = "secret"\nregexes = ['''^(?:contoso|placeholder)-(1|2)\\.value$''']\n${path}\n`, tracked), []);
});

test('the TOML reader reads what .gitleaks.toml uses, and throws on anything else', () => {
  const text = [
    'title = "Contoso \\"config\\" \\u00e9" # a comment',
    '[extend] # a comment',
    'useDefault = true',
    '[[allowlists]]',
    'description = """',
    'First line \\',
    '   continued',
    'second"""',
    'paths = [',
    "  '''^a\\.json$''', # a comment",
    '  "b",',
    ']',
    '[[allowlists]]',
    "regexes = ['x']",
    'count = 1_000',
  ].join('\r\n');
  assert.deepEqual(parseToml(text), {
    title: 'Contoso "config" \u00e9',
    extend: { useDefault: true },
    allowlists: [
      { description: 'First line continued\nsecond', paths: ['^a\\.json$', 'b'] },
      { regexes: ['x'], count: 1000 },
    ],
  });
  for (const [toml, error] of [
    ['a = { b = 1 }', /inline tables/],
    ['a.b = 1', /dotted keys/],
    ['a = 1.5', /a value this test doesn't read/],
    ['a = 1979-05-27', /a value this test doesn't read/],
    ['a = 0x1F', /a value this test doesn't read/],
    ['a = "\\q"', /unknown escape/],
    ['a = "x', /unterminated string/],
    ["a = '''x", /unterminated string/],
    ['a = 1\na = 2', /a is set twice/],
    ['a = 1\nA = 2', /differ only by case/],
    ['[t]\n[t]', /\[t\] is defined twice/],
    ['[t]\n[[t]]', /already defined as something other than an array of tables/],
    ['a = []\n[[a]]', /already defined as something other than an array of tables/],
  ]) {
    assert.throws(() => parseToml(toml), error, toml);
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

test('a previous tip that cannot be fetched scans every commit the new tip reaches, with a warning', { skip }, t => {
  const { c1, c2, c3, scan } = fixture(t);
  const before = 'deadbeef'.repeat(5);
  const result = scan({ before, head: c3 });
  assert.equal(result.status, 0, result.output);
  assert.match(result.output, new RegExp(`::warning::The push's previous commit ${before} can't be fetched, so every commit ${c3} reaches is scanned\\.`));
  assert.equal(result.opts, `--diff-merges=first-parent ${c3}`);
  assert.deepEqual(result.commits, sorted([c1, c2, c3]));
});

test('a force-push to the default branch whose old tip cannot be fetched scans every commit the new tip reaches, with a warning', { skip }, t => {
  const { git, origin, c1, c2, c3, scan } = fixture(t);
  git(origin, 'branch', '-f', 'main', c3);
  const before = 'deadbeef'.repeat(5);
  const result = scan({ before, head: c3, ref: 'refs/heads/main' });
  assert.equal(result.status, 0, result.output);
  assert.match(result.output, new RegExp(`::warning::The push's previous commit ${before} can't be fetched, so every commit ${c3} reaches is scanned\\.`));
  assert.equal(result.opts, `--diff-merges=first-parent ${c3}`);
  assert.deepEqual(result.commits, sorted([c1, c2, c3]));
});

test('a commit that a later push already put on the default branch is still scanned when the old tip cannot be fetched', { skip }, t => {
  // main is force-pushed from a lost tip to C, whose parent B is new; before this run starts, a second push moves main
  // to D, which also has B. The second run scans C..D, which leaves out B, so this run must scan it.
  const { git, origin, commit, c1, scan } = fixture(t);
  git(origin, 'checkout', '--quiet', 'main');
  const b = commit();
  const c = commit();
  git(origin, 'branch', 'pushed-tip', c);
  git(origin, 'reset', '--quiet', '--hard', b);
  commit();
  const result = scan({ before: 'deadbeef'.repeat(5), head: c, ref: 'refs/heads/main' });
  assert.equal(result.status, 0, result.output);
  assert.equal(result.opts, `--diff-merges=first-parent ${c}`, result.output);
  assert.deepEqual(result.commits, sorted([c1, b, c]));
});

test('a tag named like the default branch, or like its remote-tracking branch, does not replace it as the baseline', { skip }, t => {
  for (const tag of ['main', 'origin/main']) {
    const { git, origin, c1, c2, c3, scan } = fixture(t);
    git(origin, 'tag', tag, c3);
    scanned(scan({ head: c3 }), [c2, c3], `${c1}..${c3}`);
  }
});

test('a finding fails the scan job', { skip }, t => {
  const { c1, c3, scan } = fixture(t);
  const result = scan({ head: c3, fail: true });
  assert.equal(result.status, 1, result.output);
  assert.equal(result.opts, `--diff-merges=first-parent ${c1}..${c3}`, result.output);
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

test('a push that deletes a branch scans nothing, names the deleted branch, and passes', { skip }, t => {
  // GitHub runs a deletion on the default branch's ref and commit.
  const { c1, scan } = fixture(t);
  const result = scan({ deleted: 'true', head: c1, ref: 'refs/heads/main', eventRef: 'refs/heads/feature' });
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
