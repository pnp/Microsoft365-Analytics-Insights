// Check the hosted-run budget and release gate without installing dependencies on every PR.
// Required status names remain compatible, but only stable releases may select the workload suite.

const meaningful = line => line.trim() !== '' && !line.trimStart().startsWith('#');
const indentOf = line => line.length - line.trimStart().length;
// A list item: a dash followed by a blank or by nothing, as in a bare - whose value is on the lines below.
const listItem = line => /^-(?:\s|$)/.test(line.trim());
// A line that starts a block mapping: a key, plain or quoted, then a colon and a blank or the end of the line.
const mappingKey = line => /^(?:"[^"]*"|'[^']*'|[^\s"'#][^#]*?)[ \t]*:(?:[ \t]|$)/.test(line.trim());
// A line that opens a list or a mapping, block or flow, rather than a scalar.
const opensCollection = line => listItem(line) || mappingKey(line) || /^(?:[[{]|\?(?:\s|$))/.test(line.trim());
// A plain item of a flow list: no blank, quote, comment, colon or bracket in it, and no YAML indicator before it.
const flowItem = /^[^\s'"#,:[\]{}&*!|>%@`?-][^\s'"#,:[\]{}]*$/;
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
      if (listItem(lines[i])) continue;
      throw new Error(`This check doesn't read the line ${lines[i].trim()}`);
    }
    const key = match[2] ?? match[3];
    // YAML allows a key once. Read twice, the first would be checked and parsers could take either.
    if (found.some(child => child.key === key)) throw new Error(`This check doesn't read a key given twice: ${key}`);
    let end = i + 1;
    // A list may sit at its key's own indentation, so a list item there, a bare dash included, still belongs to the key.
    while (end < range.end && (!meaningful(lines[end]) || indentOf(lines[end]) > indent
      || (indentOf(lines[end]) === indent && listItem(lines[end])))) end++;
    // raw keeps trailing whitespace, which an escape at the end of a quoted line can make part of the value.
    found.push({ key, value: match[4].trim(), raw: match[4].trimStart(), indent, start: i + 1, end });
  }
  return found;
}

const section = (lines, range, key) => children(lines, range).find(child => child.key === key) ?? null;

/**
 * A block list's items, each as YAML reads its scalar: quoted, over several lines, or below a bare dash. A nested list
 * or mapping, or a line that isn't an item of this list, fails the checks rather than going unread.
 */
function listItems(lines, range) {
  const starts = [];
  let indent = null;
  for (let i = range.start; i < range.end; i++) {
    if (!meaningful(lines[i])) continue;
    indent ??= indentOf(lines[i]);
    if (indentOf(lines[i]) > indent) continue;
    if (indentOf(lines[i]) < indent || !listItem(lines[i])) throw new Error(`This check doesn't read the list line ${lines[i].trim()}`);
    starts.push(i);
  }
  return starts.map((start, index) => {
    const below = lines.slice(start + 1, starts[index + 1] ?? range.end);
    const raw = lines[start].trimStart().slice(1).trimStart();
    const first = inline(raw) ? raw : below.find(meaningful) ?? '';
    if (opensCollection(first)) throw new Error(`This check doesn't read a list or a mapping as a list item: ${first.trim()}`);
    return scalar(below, indent, raw);
  });
}

/**
 * A flow list written on one line, such as [main] or [a, b], whose items are plain. YAML reads more than that (a list
 * continued on the lines below, a comment inside it, quoted or nested items), and a reader that half understands one
 * reads the wrong list, so anything else fails the checks.
 */
function flowList(lines, range) {
  const written = /^\[([^\]]*)\](?:[ \t]+#.*)?$/.exec(range.value);
  const items = written ? written[1].split(',').map(item => item.trim()) : [];
  // [] has no items, and YAML allows a comma after the last one.
  if (items.at(-1) === '') items.pop();
  if (!written || items.some(item => !flowItem.test(item)) || lines.slice(range.start, range.end).some(meaningful)) {
    throw new Error(`This check doesn't read ${range.key}: ${range.value}; write it as a block list, or as a flow list of plain items on one line.`);
  }
  return items;
}

// A list, written as a block list or a flow list, or as a single scalar, which GitHub reads as a list of one.
function list(lines, range) {
  const head = inline(range.value);
  if (head.startsWith('[')) return flowList(lines, range);
  if (head.startsWith('{')) throw new Error(`This check doesn't read ${range.key}: ${head}; write it as a block list.`);
  return head ? [decoded(lines, range)] : listItems(lines, range);
}

// A workflow's lines. A document may open with ---, which adds nothing; a second document, or any other marker or
// directive, fails the checks, because children() reads no such line as a key.
function split(text) {
  const lines = text.split(/\r?\n/);
  const first = lines.findIndex(meaningful);
  if (first >= 0 && /^---(?:[ \t]+#.*)?[ \t]*$/.test(lines[first])) lines[first] = '';
  return lines;
}

// children() reads a mapping and passes over list items, which belong to the key above them, so a list where a
// mapping belongs, such as on: with a list of events, would read as empty. It fails the checks instead.
function refuseList(lines, range) {
  const first = lines.slice(range.start, range.end).find(meaningful);
  if (first !== undefined && listItem(first)) throw new Error(`This check doesn't read ${range.key} as a list; write it as a block mapping.`);
}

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
    if (listItem(line) || mappingKey(line)) return '';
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

function values(lines, range) {
  if (!range || refuseInline(lines, range, '{}')) return {};
  refuseList(lines, range);
  return Object.fromEntries(children(lines, range).map(field => [field.key, decoded(lines, field)]));
}

function steps(lines, job) {
  const range = section(lines, job, 'steps');
  if (!range || refuseInline(lines, range, '[]')) return [];
  const starts = [];
  let indent = null;
  for (let i = range.start; i < range.end; i++) {
    if (!meaningful(lines[i])) continue;
    indent ??= indentOf(lines[i]);
    if (indentOf(lines[i]) !== indent) continue;
    if (!listItem(lines[i])) throw new Error(`This check doesn't read the step line ${lines[i].trim()}`);
    starts.push(i);
  }
  return starts.map((start, index) => {
    const body = lines.slice(start, starts[index + 1] ?? range.end);
    if (/^-\s*[*&!]/.test(body[0].trim())) throw new Error(`This check doesn't decode YAML aliases, anchors or tags: ${body[0].trim()}`);
    body[0] = body[0].replace(/^(\s*)-/, '$1 ');
    const content = body.find(meaningful);
    if (content !== undefined && listItem(content)) throw new Error(`This check doesn't read a list as a step: ${content.trim()}`);
    const fields = children(body, { start: 0, end: body.length });
    const own = Object.fromEntries(fields.map(field => [field.key, decoded(body, field)]));
    const env = values(body, fields.find(field => field.key === 'env'));
    const input = values(body, fields.find(field => field.key === 'with'));
    // Everything the step says, read separately so that a quote left open in one can't swallow the next: its lines as
    // written, comments aside, and each value as YAML reads it, so that a command folded over several lines, or a
    // script passed as an input, is read whole.
    const parts = [body.filter(meaningful).join('\n'), ...Object.values(own), ...Object.values(env), ...Object.values(input)];
    return {
      ...own,
      fields: own,
      condition: own.if ?? '',
      run: own.run ?? '',
      env,
      with: input,
      parts,
      text: parts.join('\n'),
    };
  });
}

/**
 * The events a workflow starts on, each with the names of its filters and its branches, paths and types. An event's
 * filters must be a block mapping: an event written inline, such as push: {branches: [main]}, fails the checks, unless
 * it is empty (push:, push: ~ or push: {}). So does a list where the filters belong, except schedule's list of crons.
 */
export function triggers(text) {
  const lines = split(text);
  const on = section(lines, { start: 0, end: lines.length }, 'on');
  if (!on) throw new Error('Could not find a block-style "on:" in the workflow.');
  if (refuseInline(lines, on, '{}')) return {};
  refuseList(lines, on);
  return Object.fromEntries(children(lines, on).map(event => {
    const flow = inline(event.value);
    const configured = lines.slice(event.start, event.end).some(meaningful);
    if (flow && (configured || !['~', 'null', 'Null', 'NULL', '{}'].includes(flow))) {
      throw new Error(`This check doesn't read the event ${event.key}: ${flow}; write its filters as a block mapping.`);
    }
    if (event.key !== 'schedule') refuseList(lines, event);
    const filters = children(lines, event);
    const filter = key => filters.find(child => child.key === key);
    const listed = key => filter(key) ? list(lines, filter(key)) : null;
    return [event.key, {
      keys: filters.map(child => child.key),
      paths: listed('paths'),
      branches: listed('branches'),
      branchesIgnore: listed('branches-ignore'),
      types: listed('types'),
      filtered: Boolean(filter('paths') || filter('paths-ignore')),
      configured,
    }];
  }));
}

/** Each job of a workflow: the status check it reports (its name, else its id), its condition and what it waits for. */
export function jobs(text) {
  const lines = split(text);
  const all = section(lines, { start: 0, end: lines.length }, 'jobs');
  if (!all) throw new Error('Could not find "jobs:" in the workflow.');
  if (refuseInline(lines, all, '{}')) return {};
  refuseList(lines, all);
  return Object.fromEntries(children(lines, all).map(job => {
    const field = key => section(lines, job, key);
    const needs = field('needs');
    const fields = values(lines, job);
    const strategy = field('strategy');
    return [job.key, {
      check: fields.name || job.key,
      condition: fields.if ?? '',
      needs: needs ? list(lines, needs) : [],
      // An opaque inline strategy may contain a matrix; fail closed for required check names.
      matrix: Boolean(strategy && (!['', '{}'].includes(inline(strategy.value)) || section(lines, strategy, 'matrix'))),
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

// bash's redirection operators, longest first. The word after one is its target, not an argument.
const redirections = ['&>>', '<<<', '<<-', '>>', '>|', '>&', '<&', '<<', '<>', '&>', '<', '>'];
// The characters bash's $'...' quoting writes for a backslash and a letter.
const ansiEscapes = {
  a: '\x07', b: '\b', e: '\x1b', E: '\x1b', f: '\f', n: '\n', r: '\r', t: '\t', v: '\v', '\\': '\\', "'": "'", '"': '"',
  '?': '?',
};
const expansions = /^(?:`|\$[({\[]|[<>]\()/;
const quotedExpansions = /^(?:`|\$[({\[])/;
const extglob = /^[?*+@!]\(/;

class UncertainShellSyntax extends Error {}

function ansiClose(text, i) {
  for (let j = i + 2; j < text.length; j++) {
    if (text[j] === '\\') j++;
    else if (text[j] === "'") return j;
  }
  return text.length;
}

// Find the closing quote before decoding: a control or hex escape cannot consume the delimiter. Octal, hex and
// control escapes write bytes, Unicode escapes write UTF-8, and a NUL ends this quoted fragment (not the whole word).
function ansiValue(literal) {
  const text = Buffer.from(literal).toString('latin1');
  let value = '';
  for (let i = 0; i < text.length; i++) {
    if (text[i] !== '\\') {
      value += text[i];
      continue;
    }
    const code = /^(?:x\{([0-9a-fA-F]*)\}?|x([0-9a-fA-F]{1,2})|u([0-9a-fA-F]{1,4})|U([0-9a-fA-F]{1,8})|([0-7]{1,3}))/.exec(text.slice(i + 1));
    const next = text[i + 1];
    if (code) {
      const [, braced, hex, shortUnicode, longUnicode, octal] = code;
      const point = parseInt(braced?.slice(-2) ?? hex ?? shortUnicode ?? longUnicode ?? octal, octal ? 8 : 16) || 0;
      i += code[0].length;
      if (shortUnicode || longUnicode) {
        if (point > 0x10ffff || (point >= 0xd800 && point <= 0xdfff)) {
          throw new UncertainShellSyntax('non-scalar ANSI-C Unicode escape');
        }
        if (point === 0) break;
        value += Buffer.from(String.fromCodePoint(point)).toString('latin1');
      } else {
        if ((point & 0xff) === 0) break;
        value += String.fromCharCode(point & 0xff);
      }
    } else if (next === 'c' && i + 2 < text.length) {
      const char = text.charCodeAt(i + 2);
      const control = char === 63 ? 127 : char & 31;
      if (control === 0) break;
      value += String.fromCharCode(control);
      i += text[i + 2] === '\\' && text[i + 3] === '\\' ? 3 : 2;
    } else if (Object.hasOwn(ansiEscapes, next)) {
      value += ansiEscapes[text[++i]];
    } else {
      value += '\\';
    }
  }
  return Buffer.from(value, 'latin1').toString('utf8');
}

// The end of a quote or expansion. A parameter expansion closes at the first unquoted }, outside a nested span;
// command and arithmetic substitutions balance their own delimiters, and only command substitutions have comments.
function spanEnd(text, i) {
  if (text.startsWith("$'", i)) return Math.min(ansiClose(text, i) + 1, text.length);
  if (text[i] === "'") {
    const end = text.indexOf("'", i + 1);
    return end < 0 ? text.length : end + 1;
  }
  if (text[i] === '"' || text[i] === '`') {
    for (let j = i + 1; j < text.length; j++) {
      if (text[j] === '\\') j++;
      else if (text[j] === text[i]) return j + 1;
      else if (text[i] === '"' && quotedExpansions.test(text.slice(j, j + 2))) j = spanEnd(text, j) - 1;
    }
    return text.length;
  }
  const open = text[i + 1];
  const close = { '(': ')', '{': '}', '[': ']' }[open];
  const command = open === '(' && !text.startsWith('$((', i);
  let wordStart = true;
  let depth = 1;
  for (let j = i + 2; j < text.length; j++) {
    const ch = text[j];
    const two = text.slice(j, j + 2);
    if (ch === '\\') {
      if (text[++j] !== '\n') wordStart = false;
    } else if (command && wordStart && ch === '#') {
      const end = text.indexOf('\n', j + 1);
      if (end < 0) return text.length;
      j = end;
    } else if (command && two === '<<') {
      if (text[j + 2] !== '<') throw new UncertainShellSyntax('here-document in a shell substitution');
      j += 2; // <<< is a here-string; it has no separate body that could contain a closing parenthesis.
      wordStart = true;
    } else if (command && wordStart && /^case[ \t\n]/.test(text.slice(j, j + 5))) {
      throw new UncertainShellSyntax('case in a shell substitution');
    } else if (command && extglob.test(two)) {
      throw new UncertainShellSyntax('extglob in a shell substitution');
    } else if (ch === "'" || ch === '"' || two === "$'" || expansions.test(two)) {
      j = spanEnd(text, j) - 1;
      wordStart = false;
    } else {
      if (ch === close && --depth === 0) return j + 1;
      if (ch === open && open !== '{') depth++;
      wordStart = /[ \t\n;|&()<>]/.test(ch);
    }
  }
  return text.length;
}

/**
 * A shell command's words, as bash splits and unquotes them, from the start of text to the end of the command: an
 * unquoted line break, ;, |, &, ( or ), or a # that starts a word. A quoted word may run over several lines, and a
 * backslash at the end of a line joins it to the next. A redirection and its target are not words. A substitution or
 * expansion, such as $(...), ${...} or `...`, is kept as written, as part of its word, and $VAR is left as written.
 */
function commandWords(text) {
  const words = [];
  let word = null;
  const braces = [];
  // Whether the word so far is written without quotes, escapes or substitutions, as a file descriptor must be.
  let plain = true;
  // Whether the next word is a redirection's target.
  let target = false;
  const add = (part, literal = false) => {
    word = (word ?? '') + part;
    plain &&= literal;
  };
  const finish = () => {
    if (word !== null && !target) words.push(word);
    else if (word !== null) target = false;
    word = null;
    plain = true;
    braces.length = 0;
  };
  for (let i = 0; i < text.length; i++) {
    const ch = text[i];
    const two = text.slice(i, i + 2);
    const operator = redirections.find(op => text.startsWith(op, i));
    if (ch === '\\') {
      if (text[++i] !== '\n') add(text[i] ?? '');
    } else if (two === "$'") {
      const end = ansiClose(text, i);
      add(ansiValue(text.slice(i + 2, end)));
      i = end;
    } else if (two === '$"') {
      // A $"..." string is a double-quoted one, translated for the locale.
      plain = false;
    } else if (ch === "'") {
      const end = spanEnd(text, i);
      add(text.slice(i + 1, text[end - 1] === "'" && end > i + 1 ? end - 1 : end));
      i = end - 1;
    } else if (ch === '"') {
      let value = '';
      for (i++; i < text.length && text[i] !== '"'; i++) {
        if (/^\\[$`"\\\n]/.test(text.slice(i, i + 2))) {
          if (text[++i] !== '\n') value += text[i];
        } else if (quotedExpansions.test(text.slice(i, i + 2))) {
          const end = spanEnd(text, i);
          value += text.slice(i, end);
          i = end - 1;
        } else {
          value += text[i];
        }
      }
      add(value);
    } else if (expansions.test(two)) {
      const end = spanEnd(text, i);
      add(text.slice(i, end));
      i = end - 1;
    } else if (extglob.test(two)) {
      throw new UncertainShellSyntax('extglob in a shell word');
    } else if (operator) {
      // A word of digits, or {name}, written against the operator names the file descriptor it redirects.
      if (plain && /^(?:\d+|\{[A-Za-z_]\w*\})$/.test(word ?? '')) word = null;
      finish();
      target = true;
      i += operator.length - 1;
    } else if (ch === ' ' || ch === '\t') {
      finish();
    } else if (/[\n;|&()]/.test(ch) || (ch === '#' && word === null && !target)) {
      break;
    } else {
      if (ch === '{') braces.push(false);
      else if (ch === '}' && braces.pop()) throw new UncertainShellSyntax('brace expansion in a shell word');
      else if (braces.length && (ch === ',' || two === '..')) braces[braces.length - 1] = true;
      add(ch, true);
    }
  }
  finish();
  return words;
}

// gh api's flags in gh 2.95, with whether each takes a value, and their short letters. gh reads them with pflag:
// --name=value works for any flag, a short flag's value may follow it in the same word (-XGET, -X=GET) or the next,
// switches may be grouped (-iX GET), and operands may come anywhere before --.
const ghFlags = new Map([
  ...['cache', 'field', 'header', 'hostname', 'input', 'jq', 'method', 'preview', 'raw-field', 'template']
    .map(name => [name, true]),
  ...['help', 'include', 'paginate', 'silent', 'slurp', 'verbose'].map(name => [name, false]),
]);
const ghShort = new Map(Object.entries({
  F: 'field', H: 'header', X: 'method', f: 'raw-field', h: 'help', i: 'include', p: 'preview', q: 'jq', t: 'template',
}));
// The gh release subcommands that only read.
const ghReleaseReads = ['download', 'list', 'view', 'verify', 'verify-asset'];

/**
 * A gh api request's method and the words that name its endpoint (its operands), as gh reads its arguments, or null if
 * it uses a flag gh api doesn't have or leaves a flag without its value. The method is the last --method, upper-cased,
 * else POST if a field or --input is given, else GET.
 */
function ghRequest(words) {
  const options = [];
  const operands = [];
  for (let i = 0; i < words.length; i++) {
    const word = words[i];
    if (word === '--') {
      operands.push(...words.slice(i + 1));
      break;
    }
    if (word.length < 2 || !word.startsWith('-')) {
      operands.push(word);
    } else if (word.startsWith('--')) {
      const [name, ...value] = word.slice(2).split('=');
      if (!ghFlags.has(name)) return null;
      if (value.length) options.push([name, value.join('=')]);
      else if (!ghFlags.get(name)) options.push([name, '']);
      else if (i + 1 < words.length) options.push([name, words[++i]]);
      else return null;
    } else {
      for (let j = 1; j < word.length; j++) {
        const name = ghShort.get(word[j]);
        const rest = word.slice(j + 1);
        if (!name) return null;
        if (rest.length > 1 && rest[0] === '=') {
          options.push([name, rest.slice(1)]);
          break;
        }
        if (!ghFlags.get(name)) {
          options.push([name, '']);
          continue;
        }
        if (rest) options.push([name, rest]);
        else if (i + 1 < words.length) options.push([name, words[++i]]);
        else return null;
        break;
      }
    }
  }
  const method = options.filter(([name]) => name === 'method').at(-1)?.[1].toUpperCase()
    ?? (options.some(([name]) => ['field', 'raw-field', 'input'].includes(name)) ? 'POST' : 'GET');
  return { method, endpoint: operands };
}

// curl's options, from tool_getparam.c in curl 7.81 (Ubuntu 22.04's), 8.5 (Ubuntu 24.04's) and 8.13: those that take a
// value, the booleans, which --no- turns off, and the rest, which take none. A short option is its letter followed by
// its long name.
const curlValued = new Set(`
  abstract-unix-socket alt-svc aws-sigv4 cacert capath cert cert-type ciphers config connect-timeout connect-to
  continue-at cookie cookie-jar create-file-mode crlfile curves data data-ascii data-binary data-raw data-urlencode
  delegation dns-interface dns-ipv4-addr dns-ipv6-addr dns-servers dump-header ech egd-file engine etag-compare
  etag-save expect100-timeout form form-string ftp-account ftp-alternative-to-user ftp-method ftp-port
  ftp-ssl-ccc-mode happy-eyeballs-timeout-ms haproxy-clientip header hostpubmd5 hostpubsha256 hsts interface ip-tos
  ipfs-gateway json keepalive-cnt keepalive-time key key-type krb krb4 libcurl limit-rate local-port login-options
  mail-auth mail-from mail-rcpt max-filesize max-redirs max-time netrc-file noproxy oauth2-bearer output output-dir
  parallel-max pass pinnedpubkey preproxy proto proto-default proto-redir proxy proxy-cacert proxy-capath proxy-cert
  proxy-cert-type proxy-ciphers proxy-crlfile proxy-header proxy-key proxy-key-type proxy-pass proxy-pinnedpubkey
  proxy-service-name proxy-tls13-ciphers proxy-tlsauthtype proxy-tlspassword proxy-tlsuser proxy-user proxy1.0 pubkey
  quote random-file range rate referer request request-target resolve retry retry-delay retry-max-time sasl-authzid
  service-name socks4 socks4a socks5 socks5-gssapi-service socks5-hostname speed-limit speed-time ssl-sessions stderr
  telnet-option tftp-blksize time-cond tls-max tls13-ciphers tlsauthtype tlspassword tlsuser trace trace-ascii
  trace-config unix-socket upload-file upload-flags url url-query user user-agent variable vlan-priority write-out
`.trim().split(/\s+/));
const curlBooleans = new Set(`
  alpn anyauth append basic buffer ca-native cert-status clobber compressed compressed-ssh create-dirs crlf digest
  disable disable-eprt disable-epsv disallow-username-in-url doh-cert-status doh-insecure eprt epsv fail fail-early
  fail-with-body false-start form-escape ftp-create-dirs ftp-pasv ftp-pret ftp-skip-pasv-ip ftp-ssl ftp-ssl-ccc
  ftp-ssl-control ftp-ssl-reqd get globoff haproxy-protocol head help http0.9 ignore-content-length include insecure
  junk-session-cookies keepalive list-only location location-trusted mail-rcpt-allowfails manual metalink mptcp
  negotiate netrc netrc-optional npn ntlm ntlm-wb parallel parallel-immediate path-as-is post301 post302 post303
  progress-bar progress-meter proxy-anyauth proxy-basic proxy-ca-native proxy-digest proxy-http2 proxy-insecure
  proxy-negotiate proxy-ntlm proxy-ssl-allow-beast proxy-ssl-auto-client-cert proxytunnel raw remote-header-name
  remote-name remote-name-all remote-time remove-on-error retry-all-errors retry-connrefused sasl-ir sessionid
  show-error show-headers silent skip-existing socks5-basic socks5-gssapi socks5-gssapi-nec ssl ssl-allow-beast
  ssl-auto-client-cert ssl-no-revoke ssl-reqd ssl-revoke-best-effort styled-output suppress-connect-headers
  tcp-fastopen tcp-nodelay test-duphandle test-event tftp-no-options tls-earlydata tr-encoding trace-ids trace-time
  use-ascii verbose version wdebug xattr
`.trim().split(/\s+/));
const curlOthers = new Set(`
  dump-ca-embed http1.0 http1.1 http2 http2-prior-knowledge http3 http3-only ipv4 ipv6 next proxy-tlsv1 sslv2 sslv3
  tlsv1 tlsv1.0 tlsv1.1 tlsv1.2 tlsv1.3
`.trim().split(/\s+/));
const curlShort = new Map(`
  #progress-bar 0http1.0 1tlsv1 2sslv2 3sslv3 4ipv4 6ipv6 :next Auser-agent Buse-ascii Ccontinue-at Ddump-header Ecert
  Fform Gget Hheader Ihead Jremote-header-name Kconfig Llocation Mmanual Nbuffer Oremote-name Pftp-port Qquote
  Rremote-time Sshow-error Tupload-file Uproxy-user Vversion Xrequest Yspeed-limit Zparallel aappend bcookie
  ccookie-jar ddata ereferer ffail ggloboff hhelp iinclude jjunk-session-cookies kinsecure llist-only mmax-time nnetrc
  ooutput pproxytunnel qdisable rrange ssilent ttelnet-option uuser vverbose wwrite-out xproxy yspeed-time ztime-cond
`.trim().split(/\s+/).map(entry => [entry[0], entry.slice(1)]));
const curlData = ['data', 'data-ascii', 'data-binary', 'data-raw', 'data-urlencode', 'json'];
// Options whose value is only data, a header, a credential or a local file, never part of the endpoint.
const curlDataOnly = new Set([...curlData, 'form', 'form-string', 'url-query', 'header', 'proxy-header', 'user-agent',
  'referer', 'cookie', 'cookie-jar', 'user', 'proxy-user', 'oauth2-bearer', 'output', 'output-dir', 'dump-header',
  'write-out', 'trace', 'trace-ascii', 'stderr', 'etag-save', 'etag-compare']);

/**
 * A curl command's transfers, as curl reads its arguments, each with its method and the words that could name its
 * endpoint: its URLs and the value of every option not in curlDataOnly, so --url, --request-target, -T (which a URL
 * ending in / takes as its last segment) and a proxy all count. --next, or -: anywhere in a group of short options,
 * starts a transfer with options of its own, and -- makes every later word a URL. The method is the last -X, else PUT
 * for -T, POST for a form, GET for --get (which sends data as a query), POST for data, HEAD for --head, else GET.
 *
 * Null if curl would read options from a file (-K), or the command uses an option missing from these tables
 * (--name=value, which curl rejects, or an abbreviation, which 8.13 rejects and 7.81 and 8.5 accept when it begins only
 * one option), --no- on an option that isn't a boolean, which curl rejects, or an option without its value.
 */
function curlTransfers(words) {
  const transfers = [];
  let current;
  const next = () => transfers.push(current = { options: [], urls: [] });
  next();
  let reading = true;
  for (let i = 0; i < words.length; i++) {
    const word = words[i];
    if (!reading || !word.startsWith('-')) {
      current.urls.push(word);
    } else if (word === '--') {
      reading = false;
    } else if (word === '-') {
      return null;
    } else if (word.startsWith('--')) {
      const negated = word.startsWith('--no-');
      const name = word.slice(negated ? 5 : 2);
      if (negated ? !curlBooleans.has(name)
        : name === 'config' || ![curlValued, curlBooleans, curlOthers].some(names => names.has(name))) return null;
      if (name === 'next') next();
      else if (!curlValued.has(name)) current.options.push([name, !negated]);
      else if (i + 1 < words.length) current.options.push([name, words[++i]]);
      else return null;
    } else {
      for (let j = 1; j < word.length; j++) {
        const name = curlShort.get(word[j]);
        if (!name || name === 'config') return null;
        if (name === 'next') {
          next();
          break;
        }
        if (!curlValued.has(name)) {
          current.options.push([name, true]);
          continue;
        }
        if (j + 1 < word.length) current.options.push([name, word.slice(j + 1)]);
        else if (i + 1 < words.length) current.options.push([name, words[++i]]);
        else return null;
        break;
      }
    }
  }
  return transfers.map(({ options, urls }) => {
    const last = name => options.filter(([option]) => option === name).at(-1)?.[1];
    const given = names => options.some(([option]) => names.includes(option));
    const method = last('request')?.toUpperCase() ?? (given(['upload-file']) ? 'PUT' : given(['form', 'form-string']) ? 'POST'
      : last('get') ? 'GET' : given(curlData) ? 'POST' : last('head') ? 'HEAD' : 'GET');
    const values = options.filter(([name, value]) => typeof value === 'string' && !curlDataOnly.has(name));
    return { method, endpoint: [...urls, ...values.map(([, value]) => value)] };
  });
}

const mentions = (words, pattern = /\breleases\b/i) => words.some(word => pattern.test(word));
const reads = method => ['GET', 'HEAD'].includes(method);

/**
 * Whether a script runs a gh or curl command that creates, changes or deletes a release. A command is found wherever
 * gh or curl starts a word, in any case, as gh.exe or quoted, comments included, and read as the shell words that
 * follow, by the rules of the program it runs: a gh release subcommand other than download, list, view, verify or
 * verify-asset; a gh api request, or a curl transfer, by any method but GET or HEAD to an endpoint that mentions
 * releases. A command this can't read in full, such as gh with an option before its subcommand, is a write if any of
 * its words mentions a release.
 */
function writesRelease(script) {
  return [...script.matchAll(/\b(gh|curl)(?:\.exe)?\b["']?/gi)].some(found => {
    const words = commandWords(script.slice(found.index + found[0].length));
    if (found[1].toLowerCase() === 'curl') {
      const transfers = curlTransfers(words);
      return transfers ? transfers.some(({ method, endpoint }) => !reads(method) && mentions(endpoint))
        : mentions(words, /\breleases?\b/i);
    }
    if (words[0] === 'release') return words.length > 1 && !ghReleaseReads.includes(words[1]);
    if (words[0] && words[0] !== 'api' && !words[0].startsWith('-')) return false;
    const request = words[0] === 'api' ? ghRequest(words.slice(1)) : null;
    return request ? !reads(request.method) && mentions(request.endpoint) : mentions(words, /\breleases?\b/i);
  });
}

/**
 * Whether a step creates, changes or deletes a GitHub release: a release action, an Octokit release call or route, or
 * a gh or curl command that writesRelease() reads as one. Each value is read as YAML decodes it, whole, so a quoted
 * word may run over several lines, and the step is read four ways, for the shells' line continuations: as bash and sh
 * read it (a backslash at the end of a line joins it to the next, even inside a word), as PowerShell reads it (a
 * backtick there is a break between words), as cmd reads it (a caret there joins the lines), and as written. A release
 * change in any reading counts. A comment is read too, since cmd has none: a command it names counts.
 *
 * A static check can't see what is assembled at run time or read from a file, nor an Octokit request whose method is
 * set in an options object; the README lists what else it doesn't read. If the shell words use syntax that needs a
 * human to read them, throw UncertainShellSyntax so the contract can report the step rather than silently omit it.
 */
export function changesRelease(step) {
  if (/release/i.test(step.uses?.split('@')[0] ?? '')) return true;
  return step.parts.some(text => [text.replace(/\\\n/g, ''), text.replace(/`\n/g, ' '), text.replace(/\^\n/g, ''), text]
    .some(reading => /\b(?:createRelease|updateRelease|deleteRelease|uploadReleaseAsset|updateReleaseAsset|deleteReleaseAsset)\b/.test(reading)
      || /\b(?:POST|PATCH|PUT|DELETE)\s+\/\S*\breleases\b/i.test(reading)
      || writesRelease(reading)));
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

/**
 * A job name's literal text, split around its expressions. GitHub ends an expression at the first }} outside a
 * string, where a string is quoted with ' (and '' is a quote inside one), as in ${{ format('}}{0}', x) }}. One that
 * never ends runs to the end of the name.
 */
function nameParts(name) {
  const parts = [];
  let from = 0;
  for (let start = name.indexOf('${{'); start >= 0; start = name.indexOf('${{', from)) {
    parts.push(name.slice(from, start));
    let inString = false;
    let end = start + 3;
    for (; end < name.length; end++) {
      if (name[end] === "'") inString = !inString;
      else if (!inString && name.startsWith('}}', end)) break;
    }
    from = Math.min(end + 2, name.length);
  }
  parts.push(name.slice(from));
  return parts;
}

/**
 * Whether a job's check run could be named check: its name, or its id, where an expression may render as anything and
 * blanks may render as more or fewer, and which GitHub follows with the matrix values of a matrix job. A job that calls
 * a reusable workflow reports none of its own: its check runs are named after the caller and the called job.
 */
function mayReport(job, check) {
  if (job.uses) return false;
  const name = nameParts(job.check)
    .map(part => part.replace(/[.*+?^${}()|[\]\\]/g, '\\$&').replace(/\s+/g, '\\s*')).join('[\\s\\S]*');
  return new RegExp(`^\\s*${name}${job.matrix ? '(?:\\s*\\(.*\\))?' : ''}\\s*$`, 'i').test(check);
}

/** Every way the lightweight-PR / stable-only workload policy has drifted. */
export function contractProblems({ workflows }) {
  const problems = [];
  const release = triggers(workflows['ci.yml']).push;
  if (!release) problems.push('ci.yml does not start on a push, so merging to main would build no release.');
  else if (release.branches?.join(',') !== 'main' || release.keys.some(key => !['branches', 'paths', 'paths-ignore'].includes(key))) {
    problems.push('ci.yml automatic releases must be restricted to main: its push trigger must take branches: [main], and may filter by path, but must have no tags, tags-ignore or branches-ignore, since a pushed tag would build a testing release.');
  }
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
    // GitHub adds the matrix values to a matrix job's name, and names a reusable workflow's check runs after the
    // caller and the called job, so only a single job of exactly this name reports it.
    if (!Object.values(jobs(workflows[file])).some(job => job.check === check && !job.uses && !job.matrix)) {
      problems.push(`${file} no longer reports the required status check "${check}". Branch protection waits for that exact name, from a single job with no matrix that doesn't call a reusable workflow.`);
    }
    const reporters = Object.entries(workflows).flatMap(([where, text]) => Object.entries(jobs(text))
      .filter(([, job]) => mayReport(job, check)).map(([id]) => `${where} job "${id}"`));
    if (reporters.length > 1) {
      problems.push(`More than one job may report the required status check "${check}" (${reporters.join(', ')}). Branch protection accepts a check run of that name from any workflow, so a job other than the one that does the work could pass it.`);
    }
  }
  for (const file of new Set(requiredChecks.map(([name]) => name))) {
    const onPullRequest = triggers(workflows[file]).pull_request;
    if (!onPullRequest) {
      problems.push(`${file} does not run on pull_request, so its required checks would never report.`);
      continue;
    }
    if (onPullRequest.filtered) problems.push(`${file} filters its pull_request trigger by path, so its required checks would never report on an unrelated pull request and would block it for ever. Gate the work inside the workflow instead.`);
    // This PoC deliberately keeps net10 out of the Framework workflow. Only that exact
    // exclusion is valid, and only while an unconditional Core build/test job covers
    // every net10 PR. Do not relax the required checks for dev/main or the secret scan.
    const net10Pr = workflows['net10.yml'] && triggers(workflows['net10.yml']).pull_request;
    const net10Build = workflows['net10.yml'] && jobs(workflows['net10.yml']).build_and_test;
    const coreReplacesFramework = file === 'tests.yml'
      && !onPullRequest.keys.includes('branches')
      && onPullRequest.branchesIgnore?.length === 1 && onPullRequest.branchesIgnore[0] === 'net10'
      && net10Pr?.branches?.length === 1 && net10Pr.branches[0] === 'net10'
      && !net10Pr.filtered && !net10Pr.keys.includes('branches-ignore')
      && (!net10Pr.types || ['opened', 'synchronize', 'reopened'].every(type => net10Pr.types.includes(type)))
      && net10Build && !net10Build.condition
      && [undefined, 'false'].includes(net10Build.fields['continue-on-error'])
      && net10Build.steps.some(step => !step.condition
        && [undefined, 'false'].includes(step.fields['continue-on-error'])
        && /^[ \t]*dotnet[ \t]+test(?:[ \t]|$)/m.test(step.run)
        && /^[ \t]*exit[ \t]+\$LASTEXITCODE[ \t]*$/m.test(step.run));
    // With no types, GitHub runs on opened, synchronize and reopened.
    if ((onPullRequest.keys.some(key => ['branches', 'branches-ignore'].includes(key)) && !coreReplacesFramework)
      || (onPullRequest.types && !['opened', 'synchronize', 'reopened'].every(type => onPullRequest.types.includes(type)))) {
      problems.push(`${file} filters its pull_request trigger by branch, or runs on fewer activity types than opened, synchronize and reopened, so its required checks would never report on some pull requests and would block them for ever. Gate the work inside the workflow instead.`);
    }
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
  const releaseWrite = (step, index, file, id) => {
    try {
      return changesRelease(step);
    } catch (error) {
      if (!(error instanceof UncertainShellSyntax)) throw error;
      problems.push(`Review shell syntax in ${file} job "${id}" step "${step.name ?? step.id ?? `#${index + 1}`}": ${error.message}. Use explicit shell words so the contract can check whether this step writes a release.`);
      return false;
    }
  };
  const mutations = publish?.steps.flatMap((step, index) => releaseWrite(step, index, 'ci.yml', 'release') ? [index] : []) ?? [];
  if (gateIndex < 0 || mutations.some(index => index < gateIndex)
    || gate?.env.CI_REF !== '${{ github.ref }}' || gate?.env.TEST_RESULT !== '${{ needs.tests.result }}') {
    problems.push('Release creation/publication must first require ci.mjs validation of the actual branch and hosted test result.');
  }
  // A tag called main has the short name main too, and skips the hosted suite: classified by its short name, it would
  // build a "Stable" release, and publish it as latest, without running a test.
  const candidate = publish?.steps.find(step => step.uses?.startsWith('ncipollo/release-action@'));
  // GitHub reads an action's input names in any capitalisation: it passes each as INPUT_<NAME>, upper-cased.
  const candidateWith = Object.fromEntries(Object.entries(candidate?.with ?? {}).map(([key, value]) => [key.toLowerCase(), value]));
  const published = publish?.steps.find(step => /\bgh release edit\b/.test(step.run));
  if (split(workflows['ci.yml']).some(line => meaningful(line) && /\bgithub\.ref_name\b|\bGITHUB_REF_NAME\b/.test(line))
    || publish?.steps.find(step => step.id === 'gate')?.run !== gateCommand
    || candidateWith.prerelease !== "${{ steps.gate.outputs.stable != 'true' }}"
    || !candidateWith.name?.startsWith("${{ steps.gate.outputs.stable == 'true' && 'Stable' || 'Testing' }} build ")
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
  // These are all the candidate needs: another input could change what it creates, as allowUpdates with
  // omitDraftDuringUpdate would update a release that is already published, and owner or repo would create it in
  // another repository.
  const candidateInputs = ['artifactErrorsFailBuild', 'artifacts', 'commit', 'draft', 'generateReleaseNotes',
    'generateReleaseNotesPreviousTag', 'makeLatest', 'name', 'prerelease', 'tag'];
  const candidateKeys = Object.keys(candidate?.with ?? {}).map(key => key.toLowerCase());
  if (candidateWith.draft !== 'true' || candidateWith.makelatest !== 'false'
    || [...new Set(candidateKeys)].sort().join() !== candidateInputs.map(key => key.toLowerCase()).sort().join()) {
    problems.push(`The release candidate must be created as a new draft that is not marked latest, so nothing is public before every asset is verified, with exactly the inputs ${candidateInputs.join(', ')}: another input could change that, as allowUpdates with omitDraftDuringUpdate would update an existing, published release, and owner or repo would create the release in another repository.`);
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
  // An input repeated under another capitalisation leaves GitHub to choose between the two values.
  if (publish && (!exactly(publish.env, releaseEnv) || section(ciLines, { start: 0, end: ciLines.length }, 'env')
    || Object.keys(published?.env ?? {}).join() !== 'IS_STABLE'
    || candidateWith.tag !== '${{ env.RELEASE_TAG }}' || candidateWith.commit !== '${{ github.sha }}'
    || new Set(candidateKeys).size !== candidateKeys.length
    || 'env' in candidate.fields
    || releaseSteps.some(step => /\bGITHUB_(?:ENV|PATH)\b/.test(step.text)))) {
    problems.push(`The release job must name one release, in one place: its env must be exactly ${Object.entries(releaseEnv).map(([key, value]) => `${key}: ${value}`).join(', ')}, with no workflow-level env; the candidate takes tag \${{ env.RELEASE_TAG }} and commit \${{ github.sha }}, with no env of its own and no input repeated under another capitalisation; publication's env is IS_STABLE alone; and no release step writes GITHUB_ENV or GITHUB_PATH. Otherwise the release published could differ from the one verified.`);
  }
  const elsewhere = Object.entries(workflows).flatMap(([file, text]) => Object.entries(jobs(text))
    .filter(([id]) => file !== 'ci.yml' || id !== 'release')
    .flatMap(([id, job]) => job.steps.filter((step, index) => releaseWrite(step, index, file, id))
      .map(step => `${file} job "${id}" step "${step.name ?? step.uses ?? step.run}"`)));
  const releaseChanges = mutations.map(index => releaseSteps[index]);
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
  const historyScans = job => job.steps.flatMap(step => step.run.split('\n'))
    .filter(line => meaningful(line) && /\bgitleaks\s+(?:git|detect)\b/.test(line)).map(line => line.trim());
  const scans = Object.values(scanJobs).flatMap(historyScans);
  if (!scans.length || scans.some(line => line !== scanCommand)) {
    problems.push(`Every gitleaks scan of git history must be exactly ${scanCommand}: git log -p shows no changes for a merge commit, so a secret added in a merge would go unseen, and any other option, such as --exit-code 0, or || true, could pass a scan that found a secret.`);
  }
  // Branch protection waits for the gitleaks check, so the scan must be what reports it, not a job beside it.
  if (scans.length && Object.values(scanJobs).some(job => job.check === 'gitleaks' && !historyScans(job).length)) {
    problems.push(`The job that reports the required gitleaks check must be the one that runs ${scanCommand}: a check run with that name from any other job would pass the branch's protection without a scan.`);
  }
  if (Object.values(jobs(workflows['copilot-adoption-guidance-links.yml'])).some(job => job.runner !== 'ubuntu-latest')) {
    problems.push('The portable guidance-link check must run on Linux.');
  }
  return problems;
}
