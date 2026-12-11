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
    if (/^<<\s*:/.test(lines[i].trim())) throw new Error(`This check doesn't decode YAML merge keys: ${lines[i].trim()}`);
    // A quoted key means the same as a bare one: 'push': is push:. YAML allows blanks before the colon, and needs one
    // after it: run:echo is a string, not a key.
    const match = /^(?:(['"])([\w.-]+)\1|([\w.-]+))[ \t]*:(?=[ \t]|$)(.*)$/.exec(lines[i].trimStart());
    if (!match) {
      // A list item belongs to the key above it. Anything else here, such as a flow mapping, an explicit ? key or a
      // key with an escape in it, would hide its content from every check, so it fails them instead.
      if (/^-(?:\s|$)/.test(lines[i].trim())) continue;
      throw new Error(`This check doesn't read the line ${lines[i].trim()}`);
    }
    let end = i + 1;
    // A list may sit at its key's own indentation, so a "- " line there still belongs to the key.
    while (end < range.end && (!meaningful(lines[end]) || indentOf(lines[end]) > indent
      || (indentOf(lines[end]) === indent && lines[end].trim().startsWith('- ')))) end++;
    // raw keeps trailing whitespace, which an escape at the end of a quoted line can make part of the value.
    found.push({ key: match[2] ?? match[3], value: match[4].trim(), raw: match[4].trimStart(), indent, start: i + 1, end });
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

/**
 * A scalar value as YAML reads it, from the text after its key's colon (raw, without leading whitespace) and the lines
 * below the key (body): plain, single- or double-quoted, literal (|) or folded (>), with its final line breaks
 * dropped. A flow collection is returned as written, and a block mapping or sequence below the key as ''. What this
 * reader doesn't decode (anchors, aliases and tags) throws, rather than hiding a value from the checks.
 */
function scalar(body, keyIndent, raw) {
  const head = raw.trim();
  if (/^[[{]/.test(head)) return inline(head);
  if (/^[*&!]/.test(head)) throw new Error(`This check doesn't decode YAML aliases, anchors or tags: ${head}`);
  if (/^[|>]/.test(head)) {
    const header = /^([|>])(?:([1-9])[-+]?|[-+]([1-9])?)?(?:[ \t]+#.*)?$/.exec(head);
    if (!header) throw new Error(`This check doesn't read the block scalar header ${head}`);
    return block(body, keyIndent, header[1], Number(header[2] ?? header[3] ?? 0));
  }
  if (/^["']/.test(head)) return quoted(body, raw);
  if (inline(head) === '') {
    // The value starts on a line of its own, unless that line starts a mapping or a sequence.
    const first = body.findIndex(meaningful);
    if (first < 0) return '';
    const line = body[first].trim();
    if (/^-(?:\s|$)/.test(line) || /^(?:"[^"]*"|'[^']*'|[^\s"'#][^#]*?)[ \t]*:(?:[ \t]|$)/.test(line)) return '';
    return scalar(body.slice(first + 1), keyIndent, body[first].trimStart());
  }
  return plain(body, keyIndent, head);
}

// A literal or folded block scalar: its lines, less their common indentation, joined or folded as YAML does.
function block(body, keyIndent, style, digit) {
  const first = body.find(line => line.trim() !== '');
  const indent = digit ? keyIndent + digit : first === undefined ? 0 : indentOf(first);
  if (indent <= keyIndent) return '';
  const lines = [];
  for (const raw of body) {
    if (raw.trim() !== '' && indentOf(raw) < indent) break;
    lines.push(raw.length > indent ? raw.slice(indent) : '');
  }
  while (lines.length && lines[lines.length - 1] === '') lines.pop();
  if (style === '|') return lines.join('\n');
  // Folding joins lines with a space, keeps the breaks around a more-indented line, and turns n empty lines into n breaks.
  let out = '';
  let empty = 0;
  let read = false;
  let more = false;
  for (const line of lines) {
    if (line === '') {
      empty++;
      continue;
    }
    if (/^[ \t]/.test(line)) {
      more = true;
      out += '\n'.repeat(read ? 1 + empty : empty);
    } else if (more) {
      more = false;
      out += '\n'.repeat(empty + 1);
    } else if (empty === 0) {
      if (read) out += ' ';
    } else {
      out += '\n'.repeat(empty);
    }
    out += line;
    read = true;
    empty = 0;
  }
  return out;
}

const escapes = {
  0: '\0', a: '\x07', b: '\b', t: '\t', '\t': '\t', n: '\n', v: '\v', f: '\f', r: '\r', e: '\x1b', ' ': ' ', '"': '"',
  '/': '/', '\\': '\\', N: '\x85', _: '\xa0', L: '\u2028', P: '\u2029',
};

// A single- or double-quoted scalar, which may run over several lines: each line break folds to a space, and each
// empty line to a break.
function quoted(body, head) {
  const quote = head[0];
  const text = [head.slice(1), ...body].join('\n');
  let out = '';
  // Whitespace an escape wrote is content; other whitespace before a line break is not.
  let keep = 0;
  let i = 0;
  const breaks = () => {
    let count = 1;
    while (i + 1 < text.length && /[ \t\n]/.test(text[i + 1])) if (text[++i] === '\n') count++;
    return count;
  };
  for (; i < text.length; i++) {
    const ch = text[i];
    if (ch === quote && quote === "'" && text[i + 1] === "'") {
      out += "'";
      i++;
    } else if (ch === quote) {
      const rest = text.slice(i + 1).split('\n');
      if (!/^(?:[ \t]+#.*|[ \t]*)$/.test(rest[0]) || rest.slice(1).some(meaningful)) {
        throw new Error(`This check doesn't read text after a quoted value: ${head}`);
      }
      return out;
    } else if (ch === '\n') {
      out = out.slice(0, keep) + out.slice(keep).replace(/[ \t]+$/, '');
      const count = breaks();
      out += count === 1 ? ' ' : '\n'.repeat(count - 1);
    } else if (ch === '\\' && quote === '"') {
      const next = text[++i];
      const digits = { x: 2, u: 4, U: 8 }[next];
      if (next === '\n') {
        // YAML reads an empty line after an escaped line break as a break, but parsers disagree, so refuse it.
        if (breaks() > 1) throw new Error(`This check doesn't read an empty line after an escaped line break in ${head}`);
      } else if (digits) {
        const code = text.slice(i + 1, i + 1 + digits);
        if (!new RegExp(`^[0-9A-Fa-f]{${digits}}$`).test(code)) throw new Error(`Bad escape \\${next}${code} in ${head}`);
        out += String.fromCodePoint(parseInt(code, 16));
        i += digits;
      } else if (next !== undefined && Object.hasOwn(escapes, next)) {
        out += escapes[next];
      } else {
        throw new Error(`This check doesn't read the escape \\${next ?? ''} in ${head}`);
      }
      keep = out.length;
    } else {
      out += ch;
    }
  }
  throw new Error(`Unterminated quoted value: ${head}`);
}

// A plain scalar: its first line and any more-indented lines that continue it, up to a comment.
function plain(body, keyIndent, head) {
  let text = inline(head);
  if (text !== head) return text;
  let empty = 0;
  for (const line of body) {
    if (line.trim() === '') {
      empty++;
      continue;
    }
    if (indentOf(line) <= keyIndent || line.trimStart().startsWith('#')) break;
    const part = inline(line.trim());
    text += (empty ? '\n'.repeat(empty) : ' ') + part;
    empty = 0;
    if (part !== line.trim()) break;
  }
  return text;
}

// A field's value as YAML reads it, or undefined if there is no such field.
const decoded = (lines, field) => field ? scalar(lines.slice(field.start, field.end), field.indent, field.raw) : undefined;

// A key whose value is written inline has no body: steps: [{run: ...}] reads as no steps, and env: {A: b} as no env.
function refuseInline(lines, range, empty) {
  const flow = inline(range.value);
  if (!flow) return false;
  if (flow === empty && !lines.slice(range.start, range.end).some(meaningful)) return true;
  throw new Error(`This check doesn't read ${range.key}: ${flow}; write it as a block ${empty === '[]' ? 'list' : 'mapping'}.`);
}

const values = (lines, range) => !range || refuseInline(lines, range, '{}') ? {}
  : Object.fromEntries(children(lines, range).map(field => [field.key, decoded(lines, field)]));

function steps(lines, job) {
  const range = section(lines, job, 'steps');
  if (!range || refuseInline(lines, range, '[]')) return [];
  const starts = [];
  let indent = null;
  for (let i = range.start; i < range.end; i++) {
    if (!meaningful(lines[i])) continue;
    indent ??= indentOf(lines[i]);
    if (indentOf(lines[i]) !== indent) continue;
    if (!/^-(?:\s|$)/.test(lines[i].trim())) throw new Error(`This check doesn't read the step line ${lines[i].trim()}`);
    starts.push(i);
  }
  return starts.map((start, index) => {
    const body = lines.slice(start, starts[index + 1] ?? range.end);
    if (/^-\s*[*&!]/.test(body[0].trim())) throw new Error(`This check doesn't decode YAML aliases, anchors or tags: ${body[0].trim()}`);
    body[0] = body[0].replace(/^(\s*)-/, '$1 ');
    const fields = children(body, { start: 0, end: body.length });
    const own = Object.fromEntries(fields.map(field => [field.key, decoded(body, field)]));
    const env = values(body, fields.find(field => field.key === 'env'));
    const input = values(body, fields.find(field => field.key === 'with'));
    return {
      ...own,
      fields: own,
      condition: own.if ?? '',
      run: own.run ?? '',
      env,
      with: input,
      // Everything the step says, comments aside, and each value as YAML reads it, so that a command folded over
      // several lines, or a script passed as an input, is read whole.
      text: [...body.filter(meaningful), ...Object.values(own), ...Object.values(env), ...Object.values(input)].join('\n'),
    };
  });
}

/** Event paths and branches, including whether a required PR workflow is path-filtered. */
export function triggers(text) {
  const lines = split(text);
  const on = section(lines, { start: 0, end: lines.length }, 'on');
  if (!on) throw new Error('Could not find a block-style "on:" in the workflow.');
  if (refuseInline(lines, on, '{}')) return {};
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
  if (refuseInline(lines, all, '{}')) return {};
  return Object.fromEntries(children(lines, all).map(job => {
    const field = key => section(lines, job, key);
    const needs = field('needs');
    const fields = values(lines, job);
    return [job.key, {
      check: fields.name || job.key,
      condition: fields.if ?? '',
      needs: !needs ? [] : needs.value.startsWith('[') ? flowList(needs.value) : needs.value ? [unquote(needs.value)] : listItems(lines, needs),
      runner: fields['runs-on'] ?? '',
      uses: fields.uses ?? '',
      inputs: values(lines, field('with')),
      outputs: values(lines, field('outputs')),
      env: values(lines, field('env')),
      fields,
      steps: steps(lines, job),
    }];
  }));
}

// A step or job that sets continue-on-error to anything but false carries on past a failure.
const tolerant = fields => 'continue-on-error' in fields && !['false', 'False', 'FALSE'].includes(fields['continue-on-error']);

// A step's script as the commands it runs: each line trimmed, without comments or blank lines.
const script = step => step.run.split('\n').filter(meaningful).map(line => line.trim()).join('\n');

// The shells GitHub knows by name. It runs any other shell: value as a command template.
const builtInShells = ['bash', 'pwsh', 'python', 'sh', 'cmd', 'powershell'];

/**
 * A shell command's words, as bash splits and unquotes them, up to the end of the command: an unquoted ;, |, &, (, ),
 * backtick, or a # that starts a word. Expansions such as $VAR are left as written.
 */
function commandWords(line) {
  const words = [];
  let word = null;
  for (let i = 0; i < line.length; i++) {
    const ch = line[i];
    if (ch === "'") {
      const end = line.indexOf("'", i + 1) < 0 ? line.length : line.indexOf("'", i + 1);
      word = (word ?? '') + line.slice(i + 1, end);
      i = end;
    } else if (ch === '"') {
      word ??= '';
      for (i++; i < line.length && line[i] !== '"'; i++) {
        if (line[i] === '\\' && i + 1 < line.length && '$`"\\\n'.includes(line[i + 1])) i++;
        word += line[i];
      }
    } else if (ch === '\\') {
      word = (word ?? '') + (line[++i] ?? '');
    } else if (/\s/.test(ch)) {
      if (word !== null) words.push(word);
      word = null;
    } else if (/[;|&()`]/.test(ch) || (ch === '#' && word === null)) {
      break;
    } else {
      word = (word ?? '') + ch;
    }
  }
  if (word !== null) words.push(word);
  return words;
}

/**
 * A command's options in order, as [name, value] pairs, up to --. Short options may be grouped, as in -sSX DELETE, and
 * take their value from the rest of the word or the next one; a long option takes --name=value, or the next word if
 * it is one that has a value. Names are matched in full: neither gh nor curl accepts an abbreviated option.
 */
function optionsOf(words, shortValued, longValued) {
  const options = [];
  for (let i = 0; i < words.length; i++) {
    const word = words[i];
    if (word === '--') break;
    if (word.startsWith('--')) {
      const equals = word.indexOf('=');
      if (equals > 0) options.push([word.slice(2, equals), word.slice(equals + 1)]);
      else options.push([word.slice(2), longValued.includes(word.slice(2)) ? words[++i] ?? '' : '']);
    } else if (/^-[^-]/.test(word)) {
      for (let j = 1; j < word.length; j++) {
        if (!shortValued.includes(word[j])) {
          options.push([word[j], '']);
          continue;
        }
        // The rest of the word is the value, = and all, as curl reads it. gh would drop the =, so -X=GET is a read
        // there, but reading it as a write only errs on the safe side.
        options.push([word[j], j + 1 < word.length ? word.slice(j + 1) : words[++i] ?? '']);
        break;
      }
    }
  }
  return options;
}

const ghValued = ['method', 'input', 'field', 'raw-field', 'header', 'jq', 'template', 'preview', 'cache', 'hostname'];
const curlData = ['data', 'data-ascii', 'data-binary', 'data-raw', 'data-urlencode', 'json'];
const curlValued = [...curlData, 'request', 'form', 'form-string', 'upload-file', 'header', 'output', 'url', 'user',
  'write-out', 'max-time', 'retry', 'retry-delay', 'retry-max-time', 'connect-timeout', 'config', 'user-agent', 'cookie',
  'cookie-jar', 'referer', 'proxy'];
// curl's short options that take a value.
const curlShortValued = 'AbcCdDeEFHKmoPQrtTuUwxXyYz';

/**
 * A curl command's words, after curl itself, split into its transfers. --next, or -: alone or in a group of short
 * options, starts a new transfer with options of its own, so each transfer's method is decided by its own options.
 */
function curlTransfers(words) {
  const transfers = [[]];
  const add = word => transfers.at(-1).push(word);
  for (let i = 0; i < words.length; i++) {
    const word = words[i];
    if (word === '--') {
      words.slice(i).forEach(add);
      break;
    }
    if (word === '--next') {
      transfers.push([]);
    } else if (word.startsWith('--')) {
      add(word);
      if (!word.includes('=') && curlValued.includes(word.slice(2)) && i + 1 < words.length) add(words[++i]);
    } else if (/^-[^-]/.test(word)) {
      let group = '-';
      const flush = () => {
        if (group !== '-') add(group);
        group = '-';
      };
      for (let j = 1; j < word.length; j++) {
        if (word[j] === ':') {
          flush();
          transfers.push([]);
          continue;
        }
        group += word[j];
        if (!curlShortValued.includes(word[j])) continue;
        // The rest of the word, or else the next word, is this option's value, colons and all.
        group += word.slice(j + 1);
        flush();
        if (j + 1 === word.length && i + 1 < words.length) add(words[++i]);
        break;
      }
      flush();
    } else {
      add(word);
    }
  }
  return transfers;
}

// The HTTP method a gh api or curl command's own options give it, upper-cased.
function methodOf(words) {
  if (words[0] === 'gh' && words[1] === 'api') {
    const options = optionsOf(words.slice(2), 'fFHXpqt', ghValued);
    const named = options.filter(([name]) => ['X', 'method'].includes(name)).at(-1);
    if (named) return named[1].toUpperCase();
    return options.some(([name]) => ['f', 'F', 'field', 'raw-field', 'input'].includes(name)) ? 'POST' : 'GET';
  }
  const options = optionsOf(words.slice(1), curlShortValued, curlValued);
  const has = names => options.some(([name]) => names.includes(name));
  const named = options.filter(([name]) => ['X', 'request'].includes(name)).at(-1);
  if (named) return named[1].toUpperCase();
  if (has(['T', 'upload-file'])) return 'PUT';
  // --get sends -d and --json data as a query string, but can't do that with a form.
  if (has(['F', 'form', 'form-string'])) return 'POST';
  if (has(['G', 'get'])) return 'GET';
  if (has(['d', ...curlData])) return 'POST';
  return has(['I', 'head']) ? 'HEAD' : 'GET';
}

/**
 * Whether a step creates, changes or deletes a GitHub release: a release action, a gh release command other than
 * download, list, view or verify, an Octokit release call or route, or a gh api request, or a curl transfer, to a
 * releases endpoint by any method but GET or HEAD. Each value is read as YAML decodes it and shell continuation lines
 * are joined, so a command folded or split over several lines is read whole; each gh api or curl command is then split
 * into words as the shell would, and a curl command into its transfers, so that their own options decide each method.
 *
 * A static check can't see a URL, method or option that is built at run time, read from a file (curl -K) or passed
 * through another program, nor an Octokit request whose method is set in an options object.
 */
export function changesRelease(step) {
  const text = step.text.split('\n').filter(meaningful).join('\n').replace(/\\\r?\n\s*/g, ' ');
  const writes = words => words.some(word => /\breleases\b/.test(word)) && !['GET', 'HEAD'].includes(methodOf(words));
  return /release/i.test(step.uses?.split('@')[0] ?? '')
    || /\bgh\s+release\s+(?!(?:download|list|view|verify)\b)[\w-]/.test(text)
    || /\b(?:createRelease|updateRelease|deleteRelease|uploadReleaseAsset|updateReleaseAsset|deleteReleaseAsset)\b/.test(text)
    || /\b(?:POST|PATCH|PUT|DELETE)\s+\/\S*\breleases\b/i.test(text)
    || text.split('\n').some(line => [...line.matchAll(/\bgh\s+api\b|\bcurl\b/g)].some(found => {
      const words = commandWords(line.slice(found.index));
      return words[0] === 'gh' ? writes(words) : curlTransfers(words.slice(1)).some(transfer => writes([words[0], ...transfer]));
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
  const download = 'gh release download "$RELEASE_TAG" --dir "$RUNNER_TEMP/downloaded-assets"';
  const verifyCommand = 'node .github/scripts/prepare-release.mjs verify "$RUNNER_TEMP/release-assets" "$RUNNER_TEMP/downloaded-assets"';
  const releaseSteps = publish?.steps ?? [];
  const candidateIndex = releaseSteps.indexOf(candidate);
  // A condition, continue-on-error or shell on this step breaks a rule of its own, below or above.
  const verifyIndex = releaseSteps.findIndex(step => script(step) === `${download}\n${verifyCommand}`
    && Object.keys(step.fields).every(key => ['name', 'id', 'run', 'if', 'continue-on-error', 'timeout-minutes', 'shell'].includes(key)));
  if (verifyIndex < 0 || (candidateIndex >= 0 && verifyIndex < candidateIndex)) {
    problems.push(`The asset verification must run exactly ${download} and then ${verifyCommand}, with no env of its own, under the default shell, after the draft candidate is created: anything else, such as || true or comparing the staged assets with themselves, would publish assets nobody checked.`);
  }
  if (published?.run !== publishCommand || published.condition !== "vars.PUBLISH_RELEASES == 'true'"
    || (verifyIndex >= 0 && releaseSteps.indexOf(published) < verifyIndex)) {
    problems.push(`Publication must run exactly ${publishCommand}, only when PUBLISH_RELEASES is 'true', and only after the step that verifies every downloaded asset.`);
  }
  // GitHub runs a shell: it doesn't know as a template, so true {0} runs nothing and fails nothing.
  const ciLines = split(workflows['ci.yml']);
  if ([gate, releaseSteps[verifyIndex]].some(step => step && 'shell' in step.fields)
    || (publish && 'defaults' in publish.fields) || section(ciLines, { start: 0, end: ciLines.length }, 'defaults')
    || releaseSteps.some(step => 'shell' in step.fields && !builtInShells.includes(step.fields.shell))) {
    problems.push('The gate and the asset verification must run in the default shell, with no shell: on either step and no defaults: on the release job or the workflow, and no release job step may use a custom shell: one such as `true {0}` would run nothing and fail nothing.');
  }
  // The candidate, the verification and publication must all name the same release in the same repository: an env
  // anywhere else, or a value written to GITHUB_ENV, could publish a release other than the one that was verified.
  const releaseEnv = {
    GH_TOKEN: '${{ github.token }}',
    GH_REPO: '${{ github.repository }}',
    RELEASE_TAG: '${{ needs.setup_build.outputs.build_number }}',
    RELEASE_COMMIT: '${{ github.sha }}',
  };
  const exactly = (found, expected) => Object.keys(found).length === Object.keys(expected).length
    && Object.entries(expected).every(([key, value]) => Object.hasOwn(found, key) && found[key] === value);
  // GitHub reads an action's inputs in any case.
  const candidateInputs = Object.keys(candidate?.with ?? {}).map(key => key.toLowerCase());
  if (publish && (!exactly(publish.env, releaseEnv) || section(ciLines, { start: 0, end: ciLines.length }, 'env')
    || Object.keys(published?.env ?? {}).join() !== 'IS_STABLE'
    || candidate?.with.tag !== '${{ env.RELEASE_TAG }}' || candidate.with.commit !== '${{ github.sha }}'
    || new Set(candidateInputs).size !== candidateInputs.length || candidateInputs.some(key => ['owner', 'repo'].includes(key))
    || 'env' in candidate.fields
    || releaseSteps.some(step => /\bGITHUB_(?:ENV|PATH)\b/.test(step.text)))) {
    problems.push(`The release job must name one release, in one place: its env must be exactly ${Object.entries(releaseEnv).map(([key, value]) => `${key}: ${value}`).join(', ')}, with no workflow-level env; the candidate takes tag \${{ env.RELEASE_TAG }} and commit \${{ github.sha }}, with no owner, repo or env of its own; publication's env is IS_STABLE alone; and no release step writes GITHUB_ENV or GITHUB_PATH. Otherwise the release published could differ from the one verified.`);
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
  // An inline value, such as a group name alone, has no cancel-in-progress to read.
  const queue = concurrency && !inline(concurrency.value) ? values(scanLines, concurrency) : {};
  if (!pushScan || pushScan.configured || !concurrency || inline(concurrency.value) || Object.keys(queue).length !== 2
    || queue.group !== 'secret-scan-${{ github.event_name }}-${{ github.event.pull_request.number || github.run_id }}'
    || queue['cancel-in-progress'] !== "${{ github.event_name == 'pull_request' }}") {
    problems.push('Secret scans must run on every push, unfiltered, because a pushed commit is public at once, and cancel only superseded PR scans, never queue away a pushed commit range.');
  }
  const scanJobs = jobs(scan);
  const scanDefaults = section(scanLines, { start: 0, end: scanLines.length }, 'defaults');
  for (const [id, job] of Object.entries(scanJobs)) {
    if (scanDefaults || 'defaults' in job.fields || 'if' in job.fields || 'needs' in job.fields || 'concurrency' in job.fields
      || tolerant(job.fields) || job.steps.some(step => 'if' in step.fields || 'shell' in step.fields || tolerant(step.fields))) {
      problems.push(`secret-scan.yml job "${id}" must run every step unconditionally, in the default shell, and fail when one fails: no if:, needs:, continue-on-error, shell: or concurrency of its own, and no defaults: in the job or the workflow. A job whose needs fail is skipped, and GitHub counts a skipped required check as passed.`);
    }
  }
  const scanCommand = 'gitleaks git . --redact --config .gitleaks.toml --log-opts "--diff-merges=first-parent $range"';
  const scans = Object.values(scanJobs).flatMap(job => job.steps).flatMap(step => step.run.split('\n'))
    .filter(line => meaningful(line) && /\bgitleaks\s+(?:git|detect)\b/.test(line)).map(line => line.trim());
  if (!scans.length || scans.some(line => line !== scanCommand)) {
    problems.push(`Every gitleaks scan of git history must be exactly ${scanCommand}: git log -p shows no changes for a merge commit, so a secret added in a merge would go unseen, and any other option, such as --exit-code 0, or || true, could pass a scan that found a secret.`);
  }
  if (Object.values(jobs(workflows['copilot-adoption-guidance-links.yml'])).some(job => job.runner !== 'ubuntu-latest')) {
    problems.push('The portable guidance-link check must run on Linux.');
  }
  return problems;
}
