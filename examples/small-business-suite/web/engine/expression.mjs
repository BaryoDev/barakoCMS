// The formula language of a computed field, as docs/expressions.md defines it. A formula reads one
// entry and gives one value: a Dec, text, true or false, a Moment (a date), or null.
//
//   compile(source, { types, refuseClock }) -> { evaluate, run, reads, systemReads, type, usesClock }
//   evaluate(data, { now, timeZone, entry }) -> value or null
//   run(data, { now, timeZone, entry })      -> { value, note }, note saying why a value is missing
//
// types maps a field name to its content type ('money', 'date', ...) and gives the check the server
// makes when a type is saved. Without it, a field's type is worked out from how the formula uses it.
// entry holds { id, status, createdAt, updatedAt } for a formula that reads the system names.
// A refused formula throws ExpressionError with the rule, the position and every error found.

import { dec, Dec, DecimalError, decFromBinary } from './decimal.mjs';

export const LIMITS = Object.freeze({
  source: 2000, nodes: 500, depth: 32, text: 10000, steps: 2000, roundPlaces: 10,
});

const SYSTEM_NAMES = new Map([['ID', 'id'], ['STATUS', 'status'], ['CREATEDAT', 'createdAt'], ['UPDATEDAT', 'updatedAt']]);
const CONTENT_TYPES = {
  int: 'number', decimal: 'number', money: 'number', number: 'number',
  string: 'text', text: 'text', bool: 'bool', date: 'date', datetime: 'date',
};

export class ExpressionError extends Error {
  constructor(errors) {
    const [{ rule, position, message }] = errors;
    super(`${rule} at ${position}: ${message}`);
    this.name = 'ExpressionError';
    this.rule = rule;
    this.position = position;
    this.errors = errors;
  }
}

const problem = (rule, position, message) => ({ rule, position, message });

function refuse(rule, position, message) {
  throw new ExpressionError([problem(rule, position, message)]);
}

// --- Text -------------------------------------------------------------------------------------

/** One character to one character, so a letter whose other case is longer stays as it is. */
function mapCase(text, change, except) {
  let result = '';
  for (const c of text) {
    const changed = change(c);
    result += c !== except && changed.length === c.length ? changed : c;
  }
  return result;
}

// The Turkish dotless and dotted i keep their case on the server.
const upper = text => mapCase(text, c => c.toUpperCase(), '\u0131');
const lower = text => mapCase(text, c => c.toLowerCase(), '\u0130');

const SPACE = '[\\t-\\r \\u0085\\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000]*';
const BLANK = new RegExp(`^${SPACE}$`);
const LEADING_SPACE = new RegExp(`^${SPACE}`);

const trimStart = text => text.replace(LEADING_SPACE, '');
function trim(text) {
  const rest = trimStart(text);
  let end = rest.length;
  while (end > 0 && BLANK.test(rest[end - 1])) end--;
  return rest.slice(0, end);
}

const isBlank = value => value === null || (typeof value === 'string' && BLANK.test(value));
const foldName = name => upper(name);

// --- Dates ------------------------------------------------------------------------------------

const TICKS_PER_SECOND = 10_000_000n;
const TICKS_PER_DAY = 86_400n * TICKS_PER_SECOND;
const EPOCH_DAYS = 719_162n;
const LAST_TICK = 3_652_059n * TICKS_PER_DAY - 1n;
const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August',
  'September', 'October', 'November', 'December'];
const ISO_MOMENT = /^(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.(\d{1,7}))?)?)?(Z|[+-]\d{2}:\d{2})?$/;

const two = n => String(n).padStart(2, '0');
const four = n => String(n).padStart(4, '0');

/** A date and time of day with no zone, to a ten-millionth of a second, from year 1 to 9999. */
export class Moment {
  constructor(ticks) {
    this.ticks = ticks;
    const civil = new Date(Number(ticks / TICKS_PER_DAY - EPOCH_DAYS) * 86_400_000);
    const seconds = Number((ticks % TICKS_PER_DAY) / TICKS_PER_SECOND);
    this.year = civil.getUTCFullYear();
    this.month = civil.getUTCMonth() + 1;
    this.day = civil.getUTCDate();
    this.hour = Math.floor(seconds / 3600);
    this.minute = Math.floor(seconds / 60) % 60;
    this.second = seconds % 60;
    Object.freeze(this);
  }

  get hasTime() {
    return this.ticks % TICKS_PER_DAY !== 0n;
  }

  startOfDay() {
    return new Moment(this.ticks - (this.ticks % TICKS_PER_DAY));
  }

  toDate() {
    return `${four(this.year)}-${two(this.month)}-${two(this.day)}`;
  }

  toTime() {
    return `${two(this.hour)}:${two(this.minute)}:${two(this.second)}`;
  }

  /** The way a datetime field is stored: 2026-11-22T08:30:00Z. */
  toIso() {
    const fraction = String(this.ticks % TICKS_PER_SECOND).padStart(7, '0').replace(/0+$/, '');
    return `${this.toDate()}T${this.toTime()}${fraction && `.${fraction}`}Z`;
  }

  /** The way concat writes it: the day, and the time of day when there is one. */
  toString() {
    return this.hasTime ? `${this.toDate()}T${this.toTime()}` : this.toDate();
  }

  toJSON() {
    return this.hasTime ? this.toIso() : this.toDate();
  }
}

function daysInMonth(year, month) {
  return new Date(Date.UTC(2000 + (year % 400), month, 0)).getUTCDate();
}

/** The ticks of a day, or null when there is no such day. */
function dayTicks(year, month, day) {
  if (year < 1 || year > 9999 || month < 1 || month > 12 || day < 1 || day > daysInMonth(year, month)) return null;
  const civil = new Date(0);
  civil.setUTCFullYear(year, month - 1, day);
  return (BigInt(civil.getTime() / 86_400_000) + EPOCH_DAYS) * TICKS_PER_DAY;
}

function momentAt(ticks) {
  return ticks === null || ticks < 0n || ticks > LAST_TICK ? null : new Moment(ticks);
}

const fromUnixMs = ms => momentAt((BigInt(ms) + EPOCH_DAYS * 86_400_000n) * 10_000n);

function parseMoment(text) {
  const match = ISO_MOMENT.exec(trim(text));
  if (!match) return null;

  const [hour, minute, second] = [match[4], match[5], match[6]].map(part => Number(part ?? 0));
  const day = dayTicks(Number(match[1]), Number(match[2]), Number(match[3]));
  if (day === null || hour > 23 || minute > 59 || second > 59) return null;

  const seconds = BigInt(hour * 3600 + minute * 60 + second) - zoneSeconds(match[8]);
  return momentAt(day + seconds * TICKS_PER_SECOND + BigInt((match[7] ?? '').padEnd(7, '0')));
}

function zoneSeconds(zone) {
  if (!zone || zone === 'Z') return 0n;
  const size = Number(zone.slice(1, 3)) * 3600 + Number(zone.slice(4)) * 60;
  return BigInt(zone[0] === '-' ? -size : size);
}

/** What a clock on the wall in this time zone shows at this instant. */
function wallClock(now, timeZone = 'UTC') {
  const instant = now instanceof Date ? now : new Date(now);
  const ms = instant.getTime();
  if (now === undefined || now === null || Number.isNaN(ms)) {
    throw new TypeError('a formula that reads today() or now() needs { now }, a date');
  }

  const format = new Intl.DateTimeFormat('en-US', {
    timeZone, hourCycle: 'h23', year: 'numeric', month: 'numeric', day: 'numeric',
    hour: 'numeric', minute: 'numeric', second: 'numeric',
  });
  const at = Object.fromEntries(format.formatToParts(instant).map(p => [p.type, Number(p.value)]));
  const seconds = BigInt(at.hour * 3600 + at.minute * 60 + at.second);
  const rest = BigInt(((ms % 1000) + 1000) % 1000) * 10_000n;
  return new Moment(dayTicks(at.year, at.month, at.day) + seconds * TICKS_PER_SECOND + rest);
}

function wholeMonths(from, to) {
  if (to.startOfDay().ticks < from.startOfDay().ticks) return -wholeMonths(to, from);
  const apart = (to.year - from.year) * 12 + to.month - from.month;
  const reached = to.day >= Math.min(from.day, daysInMonth(to.year, to.month));
  return reached ? apart : apart - 1;
}

function shiftMonths(moment, count) {
  const index = moment.year * 12 + moment.month - 1 + count;
  const [year, month] = [Math.floor(index / 12), (((index % 12) + 12) % 12) + 1];
  if (year < 1 || year > 9999) return null;
  return momentAt(dayTicks(year, month, Math.min(moment.day, daysInMonth(year, month))) + (moment.ticks % TICKS_PER_DAY));
}

// --- Reading the source -----------------------------------------------------------------------

const NAME_START = /^[\p{L}_]$/u;
const NAME_PART = /^[\p{L}\p{Nd}_]$/u;
const NUMBER = /\d+(\.\d+)?/y;
const SYMBOL = /!=|<=|>=|[()=<>+\-*/,.]/y;

function matchAt(pattern, source, at) {
  pattern.lastIndex = at;
  return pattern.exec(source)?.[0] ?? null;
}

/** Tokens as { op, position, text, value }: op is what the grammar looks at, a symbol or a word in lower case. */
function tokenize(source) {
  const tokens = [];
  let at = 0;
  while (at < source.length) {
    const c = source[at];
    if (' \t\r\n'.includes(c)) {
      at++;
      continue;
    }

    const read = c >= '0' && c <= '9' ? readNumber : c === '"' ? readText : NAME_START.test(c) ? readName : readSymbol;
    const { end, ...token } = read(source, at);
    tokens.push({ position: at, ...token });
    at = end;
  }

  tokens.push({ kind: 'end', op: 'end', position: source.length });
  return tokens;
}

function readNumber(source, start) {
  const text = matchAt(NUMBER, source, start);
  const end = start + text.length;
  const next = source[end] ?? '';
  if (next === '.' && !text.includes('.')) refuse('bad-number', end, 'digits have to follow the decimal point');
  if (next === 'e' || next === 'E') refuse('exponent', end, 'write the number out in digits, there is no exponent form');
  if (NAME_START.test(next)) refuse('bad-number', end, 'a letter follows the number directly');

  try {
    return { kind: 'number', op: 'number', value: dec(text), end };
  } catch (error) {
    if (error instanceof DecimalError) refuse('bad-number', start, 'this number is out of range');
    throw error;
  }
}

function readText(source, start) {
  let value = '';
  for (let at = start + 1; at < source.length; at++) {
    if (source[at] === '"') return { kind: 'string', op: 'string', value, end: at + 1 };
    if (source[at] === '\\') {
      if (source[at + 1] !== '"' && source[at + 1] !== '\\') refuse('bad-string', at, 'only \\" and \\\\ are escapes');
      at++;
    }
    value += source[at];
  }
  return refuse('bad-string', start, 'the closing quote is missing');
}

function readName(source, start) {
  let end = start + 1;
  while (end < source.length && NAME_PART.test(source[end])) end++;
  const text = source.slice(start, end);
  return { kind: 'name', op: lower(text), text, end };
}

function readSymbol(source, start) {
  const op = matchAt(SYMBOL, source, start) ?? refuse('unexpected-character', start, 'the language does not use this character');
  return { kind: 'symbol', op, end: start + op.length };
}

// --- Parsing ----------------------------------------------------------------------------------

// Loosest first. 'chain' levels repeat, a 'prefix' takes one operand of its own level, 'once' does not chain.
const LEVELS = [
  { style: 'chain', takes: 'bool', ops: ['or'] },
  { style: 'chain', takes: 'bool', ops: ['and'] },
  { style: 'prefix', takes: 'bool', ops: ['not'] },
  { style: 'once', ops: ['=', '!=', '<', '<=', '>', '>='] },
  { style: 'chain', takes: 'number', ops: ['+', '-'] },
  { style: 'chain', takes: 'number', ops: ['*', '/'] },
  { style: 'prefix', takes: 'number', ops: ['-'] },
];

function parse(source) {
  const tokens = tokenize(source);
  let at = 0;
  let nesting = 0;
  let nodes = 0;

  const peek = () => tokens[at];
  const take = () => tokens[at === tokens.length - 1 ? at : at++];
  const expect = (op, message) => (peek().op === op ? take() : refuse('syntax', peek().position, message));

  function node(kind, position, children, rest) {
    if (++nodes > LIMITS.nodes) refuse('node-limit', position, `a formula has at most ${LIMITS.nodes} parts`);
    const height = 1 + Math.max(0, ...children.map(child => child.height));
    if (height > LIMITS.depth) refuse('depth-limit', position, `a formula is at most ${LIMITS.depth} levels deep`);
    return { kind, position, children, height, ...rest };
  }

  function nested(position, read) {
    if (++nesting > LIMITS.depth) refuse('depth-limit', position, `a formula nests at most ${LIMITS.depth} levels deep`);
    const result = read();
    nesting--;
    return result;
  }

  const expression = () => nested(peek().position, () => level(0));

  function level(n) {
    if (n === LEVELS.length) return primary();
    const { style, ops, takes } = LEVELS[n];
    if (style === 'prefix') return prefix(n, ops, takes);

    const operands = [level(n + 1)];
    const operators = [];
    while (ops.includes(peek().op) && (style === 'chain' || operators.length === 0)) {
      const { op, position } = take();
      operators.push({ op, position });
      operands.push(level(n + 1));
    }

    if (operators.length === 0) return operands[0];
    return node(style === 'once' ? 'compare' : takes === 'bool' ? 'logic' : 'arithmetic', operators[0].position, operands, { operators, takes });
  }

  function prefix(n, ops, takes) {
    if (!ops.includes(peek().op)) return level(n + 1);
    const { op, position } = take();
    const operand = nested(position, () => level(n));
    return node('prefix', position, [operand], { op, takes });
  }

  function primary() {
    const token = take();
    const { kind, op, position } = token;
    if (kind === 'number') return literal(position, token.value, 'number');
    if (kind === 'string') return literal(position, token.value, 'text');
    if (kind === 'name' && !['and', 'or', 'not'].includes(op)) return word(token);
    if (op === '(') {
      const inner = expression();
      expect(')', 'a closing bracket is missing');
      return inner;
    }
    return refuse('syntax', position, kind === 'end' ? 'the formula stops where a value should be' : 'this is not a value');
  }

  const literal = (position, value, type) => node('literal', position, [], { value, type });

  function word({ op, position, text }) {
    if (op === 'true' || op === 'false') return literal(position, op === 'true', 'bool');
    if (op === 'null') return literal(position, null, 'null');
    if (peek().op === '(') return op === 'date' ? day(position) : call(op, position);
    if (peek().op !== '.') {
      const system = SYSTEM_NAMES.get(foldName(text));
      return node('name', position, [], { name: system ?? text, system: system !== undefined });
    }

    if (op !== 'data') refuse('member-access', peek().position, 'only data. may come before a field name');
    take();
    if (peek().kind !== 'name') refuse('syntax', peek().position, 'a field name follows data.');
    return node('name', position, [], { name: take().text, system: false });
  }

  function day(position) {
    take();
    const text = peek();
    if (text.kind !== 'string') refuse('bad-date', text.position, 'date() needs a day in quotes, like "2026-11-22"');
    take();
    expect(')', 'a closing bracket is missing');
    const value = /^\d{4}-\d{2}-\d{2}$/.test(text.value) ? parseMoment(text.value) : null;
    if (value === null) refuse('bad-date', text.position, 'this is not a day on the calendar written as yyyy-MM-dd');
    return literal(position, value, 'date');
  }

  function call(name, position) {
    take();
    const args = [];
    if (peek().op !== ')') {
      do args.push(expression());
      while (peek().op === ',' && take());
    }
    expect(')', 'a comma or a closing bracket is missing');
    return node('call', position, args, { name });
  }

  const root = expression();
  if (peek().kind !== 'end') refuse('syntax', peek().position, 'the formula was complete before this');
  return root;
}

// --- Functions --------------------------------------------------------------------------------

const isWhole = n => n.scale === 0 || n.eq(n.floor());
const isPlaces = n => isWhole(n) && n.cmp(0) >= 0 && n.cmp(LIMITS.roundPlaces) <= 0;
const asInt = n => Number(n.floor().coef);

const NUMBER_PATTERNS = {
  '0': [0], '0.0': [1], '0.00': [2], '0.000': [3],
  '#,##0': [0, { group: true }], '#,##0.00': [2, { group: true }],
  '0%': [0, { percent: true }], '0.0%': [1, { percent: true }],
};
const DATE_PATTERNS = {
  'yyyy-MM-dd': d => d.toDate(),
  'yyyy-MM-dd HH:mm': d => `${d.toDate()} ${d.toTime().slice(0, 5)}`,
  'dd/MM/yyyy': d => `${two(d.day)}/${two(d.month)}/${four(d.year)}`,
  'MM/dd/yyyy': d => `${two(d.month)}/${two(d.day)}/${four(d.year)}`,
  'd MMM yyyy': d => `${d.day} ${MONTHS[d.month - 1].slice(0, 3)} ${four(d.year)}`,
  'MMMM d, yyyy': d => `${MONTHS[d.month - 1]} ${d.day}, ${four(d.year)}`,
  'MMM yyyy': d => `${MONTHS[d.month - 1].slice(0, 3)} ${four(d.year)}`,
  'yyyy': d => four(d.year),
  'HH:mm': d => d.toTime().slice(0, 5),
};
const isNumberPattern = pattern => Object.hasOwn(NUMBER_PATTERNS, pattern);
const isDatePattern = pattern => Object.hasOwn(DATE_PATTERNS, pattern);

function formatNumber(value, pattern) {
  const [places, { group = false, percent = false } = {}] = NUMBER_PATTERNS[pattern];
  const text = (percent ? value.mul(100) : value).toFixed(places);
  const grouped = group ? text.replace(/\d+/, digits => digits.replace(/\B(?=(\d{3})+$)/g, ',')) : text;
  return percent ? `${grouped}%` : grouped;
}

function format(run, node, [value, pattern]) {
  if (value instanceof Moment && isDatePattern(pattern)) return DATE_PATTERNS[pattern](value);
  if (!(value instanceof Dec) || !isNumberPattern(pattern)) {
    return run.note('format-pattern', node.position, 'this pattern is for another kind of value');
  }
  return run.exact(node.position, () => formatNumber(value, pattern));
}

function round(run, node, [value, places = dec(0)]) {
  if (!isPlaces(places)) return run.note('argument-range', node.position, `places go from 0 to ${LIMITS.roundPlaces}`);
  return value.round(asInt(places));
}

function textPart(cut) {
  return (run, node, [text, count]) => {
    if (count.cmp(0) < 0 || !isWhole(count)) {
      return run.note('argument-range', node.position, 'a count of characters is a whole number, 0 or more');
    }
    const length = count.cmp(text.length) >= 0 ? text.length : asInt(count);
    run.write(length, node.position);
    return cut(text, length);
  };
}

function concat(run, node, args) {
  const parts = args.filter(arg => arg !== null).map(String).filter(text => !isBlank(text));
  const length = parts.reduce((sum, text) => sum + text.length, 0);
  run.write(length, node.position);
  return parts.length === 0 ? null : parts.join('');
}

function replace(run, node, [text, find, substitute]) {
  if (find === '') return run.note('argument-range', node.position, 'the text to find may not be empty');
  run.charge(text.length, node.position);
  const pieces = text.split(find);
  run.bound(text.length + (pieces.length - 1) * (substitute.length - find.length), node.position);
  return pieces.join(substitute);
}

function shiftDate(most, move) {
  return (run, node, [date, count]) => {
    if (!isWhole(count)) return run.note('argument-range', node.position, 'a date moves by a whole number');
    const moved = count.abs().cmp(most) > 0 ? null : move(date, asInt(count));
    return moved ?? run.note('overflow', node.position, 'the new date is out of range');
  };
}

const span = ticksPerUnit => (_run, _node, [from, to]) => decFromBinary(Number(to.ticks - from.ticks) / ticksPerUnit);
const plain = work => (_run, _node, args) => work(...args);
const reading = work => (run, node, args) => {
  run.charge(args[0].length, node.position);
  return work(...args);
};
const recase = change => (run, node, [text]) => {
  run.write(text.length, node.position);
  return change(text);
};

function trimmed(run, node, [text]) {
  run.charge(text.length, node.position);
  const result = trim(text);
  run.bound(result.length, node.position);
  return result;
}

// takes: the type of each argument, the last one repeating. count: the fewest and the most arguments.
// A function with a choice instead of work runs only the arguments it picks, and choices lists
// the arguments that can be the result.
const FUNCTIONS = {
  round: { takes: ['number'], count: [1, 2], gives: 'number', work: round },
  floor: { takes: ['number'], count: [1, 1], gives: 'number', work: plain(n => n.floor()) },
  ceiling: { takes: ['number'], count: [1, 1], gives: 'number', work: plain(n => n.ceiling()) },
  abs: { takes: ['number'], count: [1, 1], gives: 'number', work: plain(n => n.abs()) },
  min: { takes: ['number'], count: [2, Infinity], gives: 'number', work: plain((first, ...rest) => first.min(...rest)) },
  max: { takes: ['number'], count: [2, Infinity], gives: 'number', work: plain((first, ...rest) => first.max(...rest)) },

  iif: { count: [3, 3], choices: () => [1, 2], pick: runSwitch },
  switch: { count: [3, Infinity], choices: n => range(n).filter(i => i % 2 === 1 || i === n - 1), pick: runSwitch },
  coalesce: { count: [2, Infinity], choices: range, pick: runCoalesce },
  isblank: { takes: ['any'], count: [1, 1], gives: 'bool', nulls: true, work: plain(isBlank) },

  concat: { takes: ['any'], count: [2, Infinity], gives: 'text', nulls: true, work: concat },
  upper: { takes: ['text'], count: [1, 1], gives: 'text', work: recase(upper) },
  lower: { takes: ['text'], count: [1, 1], gives: 'text', work: recase(lower) },
  trim: { takes: ['text'], count: [1, 1], gives: 'text', work: trimmed },
  left: { takes: ['text', 'number'], count: [2, 2], gives: 'text', work: textPart((t, n) => t.slice(0, n)) },
  right: { takes: ['text', 'number'], count: [2, 2], gives: 'text', work: textPart((t, n) => t.slice(t.length - n)) },
  len: { takes: ['text'], count: [1, 1], gives: 'number', work: plain(t => dec(t.length)) },
  replace: { takes: ['text'], count: [3, 3], gives: 'text', work: replace },
  contains: { takes: ['text'], count: [2, 2], gives: 'bool', work: reading((t, part) => t.includes(part)) },
  startswith: { takes: ['text'], count: [2, 2], gives: 'bool', work: reading((t, part) => t.startsWith(part)) },

  years: { takes: ['date'], count: [2, 2], gives: 'number', work: plain((a, b) => dec(Math.trunc(wholeMonths(a, b) / 12))) },
  months: { takes: ['date'], count: [2, 2], gives: 'number', work: plain((a, b) => dec(wholeMonths(a, b))) },
  days: { takes: ['date'], count: [2, 2], gives: 'number', work: span(864e9) },
  hours: { takes: ['date'], count: [2, 2], gives: 'number', work: span(36e9) },
  adddays: {
    takes: ['date', 'number'], count: [2, 2], gives: 'date',
    work: shiftDate(3_652_059, (d, n) => momentAt(d.ticks + BigInt(n) * TICKS_PER_DAY)),
  },
  addmonths: { takes: ['date', 'number'], count: [2, 2], gives: 'date', work: shiftDate(120_000, shiftMonths) },
  year: { takes: ['date'], count: [1, 1], gives: 'number', work: plain(d => dec(d.year)) },
  month: { takes: ['date'], count: [1, 1], gives: 'number', work: plain(d => dec(d.month)) },
  day: { takes: ['date'], count: [1, 1], gives: 'number', work: plain(d => dec(d.day)) },
  today: { count: [0, 0], gives: 'date', clock: true, work: run => run.now().startOfDay() },
  now: { count: [0, 0], gives: 'date', clock: true, work: run => run.now() },

  format: { count: [2, 2], gives: 'text', work: format },
};

function range(n) {
  return Array.from({ length: n }, (_, i) => i);
}

const functionNamed = name => (Object.hasOwn(FUNCTIONS, name) ? FUNCTIONS[name] : null);

// --- Checking ---------------------------------------------------------------------------------

/**
 * Gives every node a type: 'number', 'text', 'bool', 'date', 'null' (fits anything), 'open' (a field
 * whose type is not known yet) or 'unknown' (already reported). typeOfField gives the type of a
 * field, undefined when there is no such field. learn is told what an open field has to be.
 */
function checkTypes(root, { typeOfField, learn, refuseClock }) {
  const errors = [];
  const report = (rule, position, message) => {
    errors.push(problem(rule, position, message));
    return 'unknown';
  };

  function settle(node, type) {
    if (node.type !== 'open') return;
    node.type = type;
    if (node.kind === 'name') learn(node.name, type);
    else node.children.forEach(child => settle(child, type));
  }

  function fits(node, wanted) {
    settle(node, wanted);
    return ['unknown', 'null', wanted].includes(node.type);
  }

  /** The one type these nodes share, or the first that does not match the ones before it. */
  function share(nodes) {
    const known = nodes.filter(n => n.type !== 'unknown');
    const typed = known.filter(n => n.type !== 'null' && n.type !== 'open');
    const odd = typed.find(n => n.type !== typed[0].type);
    if (odd) return { odd };
    if (typed.length > 0) known.forEach(n => settle(n, typed[0].type));
    return { type: typed[0]?.type ?? (known.some(n => n.type === 'open') ? 'open' : 'null') };
  }

  const rules = {
    literal: node => node.type,

    name(node) {
      if (node.system) {
        if (typeOfField(node.name, { exact: true })) {
          return report('ambiguous-name', node.position, `${node.name} is both a field and a system name; data.${node.name} reads the field`);
        }
        return node.name.endsWith('At') ? 'date' : 'text';
      }
      return typeOfField(node.name) ?? report('unknown-name', node.position, 'there is no such field, or a formula cannot read it');
    },

    prefix(node) {
      if (!fits(node.children[0], node.takes)) report('type-mismatch', node.position, `${node.op} needs a ${node.takes}`);
      return node.takes;
    },

    arithmetic: checkChain,
    logic: checkChain,

    compare(node) {
      const [left, right] = node.children;
      if (left.type === 'unknown' || right.type === 'unknown') return 'bool';
      const { type, odd } = share(node.children);
      const { op } = node.operators[0];
      if (odd) report('type-mismatch', node.position, `${op} needs the same type on both sides, not ${left.type} and ${right.type}`);
      else if (type === 'bool' && op !== '=' && op !== '!=') report('type-mismatch', node.position, 'a bool has no order, so use = or !=');
      return 'bool';
    },

    call(node) {
      const def = functionNamed(node.name);
      if (!def) return report('unknown-function', node.position, 'there is no such function');

      const [fewest, most] = def.count;
      const given = node.children.length;
      if (given < fewest || given > most) return report('arity', node.position, `${node.name} was given ${given} arguments`);
      if (def.clock && refuseClock) report('clock-function', node.position, `${node.name}() would make a stored value go stale`);
      if (node.name === 'format') return checkFormat(node);
      if (def.choices) return checkChoice(node, def);

      node.children.forEach((arg, i) => {
        const wanted = def.takes[Math.min(i, def.takes.length - 1)];
        if (wanted !== 'any' && !fits(arg, wanted)) {
          report('type-mismatch', arg.position, `argument ${i + 1} of ${node.name} is a ${wanted}, not a ${arg.type}`);
        }
      });
      if (node.name === 'round') checkPlacesLiteral(node.children[1]);
      return def.gives;
    },
  };

  function checkChain(node) {
    const good = node.children.map(child => fits(child, node.takes));
    node.operators.forEach(({ op, position }, i) => {
      const left = i === 0 ? node.children[0].type : node.takes;
      if (left === 'unknown' || node.children[i + 1].type === 'unknown') return;
      if (!good[i + 1] || (i === 0 && !good[0])) report('type-mismatch', position, `${op} needs a ${node.takes} on both sides`);
    });
    return node.takes;
  }

  function checkPlacesLiteral(places) {
    if (places?.kind === 'literal' && places.value instanceof Dec && !isPlaces(places.value)) {
      report('argument-range', places.position, `places go from 0 to ${LIMITS.roundPlaces}`);
    }
  }

  function checkChoice(node, def) {
    if (node.name === 'switch' && node.children.length % 2 === 0) {
      return report('arity', node.position, 'switch needs a condition and a value in pairs, and a default at the end');
    }

    const choices = def.choices(node.children.length);
    node.children.forEach((arg, i) => {
      if (!choices.includes(i) && !fits(arg, 'bool')) report('type-mismatch', arg.position, `argument ${i + 1} of ${node.name} is a condition`);
    });
    const { type, odd } = share(choices.map(i => node.children[i]));
    return odd ? report('type-mismatch', odd.position, `the results of ${node.name} do not share one type`) : type;
  }

  function checkFormat(node) {
    const [value, pattern] = node.children;
    if (pattern.kind !== 'literal' || typeof pattern.value !== 'string') {
      return report('format-pattern', pattern.position, 'the pattern is quoted text from the fixed list');
    }

    if (isNumberPattern(pattern.value)) settle(value, 'number');
    if (isDatePattern(pattern.value)) settle(value, 'date');
    if (value.type === 'text' || value.type === 'bool') return report('type-mismatch', value.position, 'format takes a number or a date');

    const onList = (value.type !== 'date' && isNumberPattern(pattern.value)) || (value.type !== 'number' && isDatePattern(pattern.value));
    if (!onList) report('format-pattern', pattern.position, 'this pattern is not on the fixed list for this kind of value');
    return 'text';
  }

  (function check(node) {
    node.children.forEach(check);
    node.type = rules[node.kind](node);
  })(root);
  return errors;
}

/** Checks against the declared types, or works the types out until a pass learns nothing new. */
function check(root, types, refuseClock) {
  const declared = types && new Map(Object.entries(types).map(([name, type]) => [foldName(name), CONTENT_TYPES[lower(type)]]));
  const learned = new Map();
  const typeOfField = declared
    ? name => declared.get(foldName(name))
    : (name, { exact = false } = {}) => (exact ? undefined : learned.get(foldName(name)) ?? 'open');
  const learn = (name, type) => learned.set(foldName(name), type);

  let errors;
  let known;
  do {
    known = learned.size;
    errors = checkTypes(root, { typeOfField, learn, refuseClock });
  } while (learned.size > known);

  if (errors.length > 0) throw new ExpressionError(errors);
}

// --- Values from an entry ---------------------------------------------------------------------

const LOOSE_NUMBER = /^([+-]?)((?:\d[\d,]*)?)(\.\d*)?([+-]?)$/;

function numberFrom(value) {
  let text = value;
  if (typeof value === 'string') {
    const [, before, whole, fraction = '', after] = LOOSE_NUMBER.exec(trim(value)) ?? [];
    if (whole === undefined || (before && after)) return null;
    text = `${before || after}${whole.replaceAll(',', '')}${fraction}`;
  }

  try {
    return dec(text);
  } catch (error) {
    if (error instanceof DecimalError) return null;
    throw error;
  }
}

function dateFrom(value) {
  if (value instanceof Moment) return value;
  if (value instanceof Date) return Number.isNaN(value.getTime()) ? null : fromUnixMs(value.getTime());
  return typeof value === 'string' ? parseMoment(value) : null;
}

function boolFrom(value) {
  const word = typeof value === 'string' ? lower(trim(value)) : value;
  if (word === true || word === 'true') return true;
  return word === false || word === 'false' ? false : null;
}

function textFrom(value) {
  if (typeof value === 'string') return value;
  if (typeof value === 'object' && !(value instanceof Dec) && !(value instanceof Moment)) return null;
  return String(typeof value === 'number' ? numberFrom(value) : value);
}

function asItIs(value) {
  if (typeof value === 'number' || typeof value === 'bigint') return numberFrom(value);
  if (value instanceof Date) return dateFrom(value);
  return value instanceof Dec || value instanceof Moment || ['string', 'boolean'].includes(typeof value) ? value : null;
}

const CONVERT = { number: numberFrom, text: textFrom, bool: boolFrom, date: dateFrom, open: asItIs };

/** A stored value as the type a formula expects. One that does not fit reads as null, as on the server. */
function convert(value, type) {
  return value === undefined || value === null ? null : CONVERT[type](value);
}

function fieldValue(data, name) {
  const wanted = foldName(name);
  const key = Object.keys(data).find(k => k === name || foldName(k) === wanted);
  return key === undefined ? null : data[key];
}

// --- Running ----------------------------------------------------------------------------------

/** Ends the whole evaluation: a bound that is hit is never a null that coalesce could replace. */
class BoundHit extends Error {
  constructor(found) {
    super(found.rule);
    this.found = found;
  }
}

class Run {
  constructor(data, options) {
    this.data = data;
    this.options = options;
    this.steps = 0;
    this.firstNote = null;
  }

  note(rule, position, message) {
    this.firstNote ??= problem(rule, position, message);
    return null;
  }

  step(cost, position) {
    this.steps += cost;
    if (this.steps > LIMITS.steps) throw new BoundHit(problem('step-budget', position, `a formula takes at most ${LIMITS.steps} steps`));
  }

  charge(characters, position) {
    this.step(Math.floor(characters / 32), position);
  }

  bound(length, position) {
    if (length > LIMITS.text) throw new BoundHit(problem('text-too-long', position, `text has at most ${LIMITS.text} characters`));
  }

  write(length, position) {
    this.bound(length, position);
    this.charge(length, position);
  }

  exact(position, work) {
    try {
      return work();
    } catch (error) {
      if (!(error instanceof DecimalError)) throw error;
      return this.note(error.code, position, error.message);
    }
  }

  now() {
    return wallClock(this.options.now, this.options.timeZone);
  }

  eval(node) {
    this.step(1, node.position);
    return EVALUATE[node.kind](this, node);
  }
}

const ARITHMETIC = {
  '+': (a, b) => a.add(b),
  '-': (a, b) => a.sub(b),
  '*': (a, b) => a.mul(b),
  '/': (a, b) => a.div(b),
};
const ORDER = { '<': o => o < 0, '<=': o => o <= 0, '>': o => o > 0, '>=': o => o >= 0 };

const EVALUATE = {
  literal: (_run, node) => node.value,

  name(run, { name, system, type }) {
    return system ? convert(run.options.entry?.[name], type) : convert(fieldValue(run.data, name), type);
  },

  prefix(run, node) {
    const value = run.eval(node.children[0]);
    if (value === null) return null;
    return node.op === '-' ? value.neg() : !value;
  },

  arithmetic(run, node) {
    let total = run.eval(node.children[0]);
    node.operators.forEach(({ op, position }, i) => {
      const next = run.eval(node.children[i + 1]);
      total = total === null || next === null ? null : run.exact(position, () => ARITHMETIC[op](total, next));
    });
    return total;
  },

  logic(run, node) {
    const decides = node.operators[0].op === 'or';
    let result = !decides;
    for (const child of node.children) {
      const value = run.eval(child);
      if (value === decides) return decides;
      if (value === null) result = null;
    }
    return result;
  },

  compare(run, node) {
    const [left, right] = node.children.map(child => run.eval(child));
    const { op } = node.operators[0];
    const equality = op === '=' || op === '!=';
    if (left === null || right === null) return equality ? (left === right) === (op === '=') : null;

    const order = compareValues(run, node, left, right);
    if (order === null) return null;
    return equality ? (order === 0) === (op === '=') : ORDER[op](order);
  },

  call(run, node) {
    const def = functionNamed(node.name);
    if (def.pick) return def.pick(run, node);
    const args = node.children.map(child => run.eval(child));
    return !def.nulls && args.includes(null) ? null : def.work(run, node, args);
  },
};

function compareValues(run, node, left, right) {
  if (kindOf(left) !== kindOf(right)) return run.note('value-type', node.position, 'the two sides hold different kinds of value');
  if (left instanceof Dec) return left.cmp(right);
  if (typeof left === 'string') run.charge(left.length + right.length, node.position);
  const [a, b] = left instanceof Moment ? [left.ticks, right.ticks] : [left, right];
  return a < b ? -1 : a > b ? 1 : 0;
}

const kindOf = value => (typeof value === 'object' ? value.constructor : typeof value);

function runSwitch(run, node) {
  const args = node.children;
  let i = 0;
  while (i + 1 < args.length && run.eval(args[i]) !== true) i += 2;
  return run.eval(i + 1 < args.length ? args[i + 1] : args[args.length - 1]);
}

function runCoalesce(run, node) {
  for (const arg of node.children) {
    const value = run.eval(arg);
    if (!isBlank(value)) return value;
  }
  return null;
}

// --- The interface ----------------------------------------------------------------------------

function namesRead(root) {
  const found = { fields: new Map(), system: new Set() };
  (function visit(node) {
    if (node.kind === 'name' && node.system) found.system.add(node.name);
    else if (node.kind === 'name' && !found.fields.has(foldName(node.name))) found.fields.set(foldName(node.name), node.name);
    node.children.forEach(visit);
  })(root);
  return found;
}

function usesClock(node) {
  return Boolean(node.kind === 'call' && functionNamed(node.name).clock) || node.children.some(usesClock);
}

export function compile(source, { types = null, refuseClock = false } = {}) {
  if (typeof source !== 'string' || BLANK.test(source)) refuse('empty', 0, 'there is no formula');
  if (source.length > LIMITS.source) refuse('source-too-long', LIMITS.source, `a formula has at most ${LIMITS.source} characters`);

  const root = parse(source);
  check(root, types, refuseClock);
  const { fields, system } = namesRead(root);

  function run(data = {}, options = {}) {
    const state = new Run(data, options);
    try {
      const value = state.eval(root);
      if (typeof value === 'string') state.bound(value.length, root.position);
      return { value, note: state.firstNote };
    } catch (error) {
      if (error instanceof BoundHit) return { value: null, note: error.found };
      throw error;
    }
  }

  return {
    run,
    evaluate: (data, options) => run(data, options).value,
    reads: [...fields.values()],
    systemReads: [...system],
    type: root.type,
    usesClock: usesClock(root),
  };
}

const LONG_MIN = dec(-(2n ** 63n));
const LONG_MAX = dec(2n ** 63n - 1n);

/** What the server keeps in a computed field of this content type: a Dec, text, a bool, date text, or null for no value. */
export function toStored(value, { type, round: places = null } = {}) {
  if (value instanceof Moment) return type === 'date' ? value.toDate() : value.toIso();
  if (!(value instanceof Dec)) return value;
  if (type !== 'int') return places === null ? value : value.round(places);
  const whole = value.round(0);
  return whole.cmp(LONG_MIN) < 0 || whole.cmp(LONG_MAX) > 0 ? null : whole;
}
