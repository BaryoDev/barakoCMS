// The save and transition rules of a content type, as docs/rules.md defines them, run in the browser.
//
//   checkRules(definition) -> texts of what cannot be run here, empty when every rule can
//   evaluateRules(rules, when, context) -> { passed: true, derived } or { passed: false, message, rule }
//
// context:
//   type, id         the content type and the entry's id
//   data             the entry as it would be stored: numbers, Dec, text, booleans, lists and objects
//   existing         the stored entry { data, state }, or null on a create
//   transition       the transition's name, or null; fromState is the state it leaves
//   userId, now      the caller's id and a Date
//   siteTimeZone     the IANA zone of a rule that names none
//   entries          { ofType(type) -> [entry], get(id) -> entry or null, initialState(type) -> text }
//
// derived holds the fields a rule wrote. What a rule asks for and this file cannot do throws
// UnsupportedRule: a rule that is skipped would let through what the server refuses.

import { Dec, dec, DecimalError } from './decimal.mjs';

export class UnsupportedRule extends Error {
  constructor(message) {
    super(message);
    this.name = 'UnsupportedRule';
  }
}

/** An expression that could not be worked out. The rule fails with this text. */
class RuleExpressionError extends Error {}

const SCAN_CAP = 5000;
const KINDS = new Set([
  'field', 'length', 'pattern', 'each', 'itemcount', 'state', 'changed', 'unique', 'related', 'count', 'sum',
  'stored', 'member', 'covers', 'distinct',
]);
const LET_KINDS = new Set(['sum', 'count', 'field', 'value']);
const OPS = new Set(['eq', 'ne', 'gt', 'gte', 'lt', 'lte', 'in', 'empty', 'notempty']);
const NORMALISE = new Set(['trim', 'lower', 'digits']);
const TEXT_PROPERTIES = ['field', 'op', 'value', 'contentType', 'where', 'state', 'sum', 'message', 'ref', 'of', 'also', 'as'];

// What .NET answers when a list or an object is asked for as text, which is what a rule reads there.
const LIST_TEXT = 'System.Collections.Generic.List`1[System.Object]';
const OBJECT_TEXT = 'System.Collections.Generic.Dictionary`2[System.String,System.Object]';

const lower = (text) => String(text ?? '').toLowerCase();
const same = (a, b) => lower(a) === lower(b);
const isObject = (value) => value !== null && typeof value === 'object' && !Array.isArray(value) && !(value instanceof Dec) && !(value instanceof JsonText);
const has = (values, wanted) => values.some((value) => same(value, wanted));

// --- Checking a definition ----------------------------------------------------------------------

export function checkRules(definition) {
  const problems = [];
  for (const rule of definition.rules ?? []) {
    const say = (text) => problems.push(`the rule '${rule.name}' ${text}`);
    if (!['save', 'transition'].includes(lower(rule.when ?? 'Save'))) say(`runs on '${rule.when}', which is not Save or Transition`);
    for (const condition of rule.if ?? []) checkCondition(condition, say);
    for (const condition of rule.all ?? []) checkCondition(condition, say);
    for (const condition of rule.let ?? []) checkLet(condition, say);
    for (const template of [rule.message, ...Object.values(rule.set ?? {})]) checkTemplate(template, say);
  }
  return problems;
}

function checkCondition(condition, say) {
  if (!KINDS.has(kindOf(condition))) say(`uses the kind '${condition.kind}', which does not run in the browser`);
  checkParts(condition, say);
}

function checkLet(condition, say) {
  if (!LET_KINDS.has(kindOf(condition))) say(`has a let of the kind '${condition.kind}', which does not run in the browser`);
  checkParts(condition, say);
}

function checkParts(condition, say) {
  if (!OPS.has(opOf(condition))) say(`uses the unknown op '${condition.op}'`);
  if (condition.lookup) say('calls a lookup, which only a server module can answer');
  for (const name of TEXT_PROPERTIES) {
    if (condition[name] !== undefined && condition[name] !== null && typeof condition[name] !== 'string') say(`has a '${name}' that is not text`);
    else checkTemplate(condition[name], say);
  }
  for (const step of condition.normalise ?? []) if (!NORMALISE.has(lower(step))) say(`has the unknown normalise step '${step}'`);
  if (kindOf(condition) === 'pattern') patternProblem(condition.value ?? '', say);
  for (const inner of [...(condition.if ?? []), ...(condition.each ?? [])]) checkCondition(inner, say);
}

function checkTemplate(template, say) {
  if (typeof template === 'string' && /\{\{\s*lookup\./i.test(template)) say('fills a lookup value, which only a server module can answer');
}

function patternProblem(pattern, say) {
  try {
    toRegExp(pattern);
  } catch (error) {
    say(error.message);
  }
}

const kindOf = (condition) => lower(condition.kind ?? 'field');
const opOf = (condition) => lower(condition.op ?? 'eq');

// --- Running rules ------------------------------------------------------------------------------

export function evaluateRules(rules, when, context) {
  const working = new Bag(context.data);
  const from = currentState(context);
  for (const rule of rules ?? []) {
    if (!applies(rule, when, context.transition, from)) continue;
    const zone = rule.timeZone || context.siteTimeZone || 'UTC';
    if (!isZone(zone)) return refusal(rule, `Time zone '${zone}' is not known on this server.`);

    const scope = new Scope(context, working, { now: context.now, zone, lets: {}, parent: null });
    const failed = runRule(rule, scope);
    if (failed !== null) return refusal(rule, failed);
  }
  return { passed: true, derived: working.changes() };
}

const refusal = (rule, message) => ({ passed: false, message, rule: rule.name });

function currentState({ fromState, existing, type, entries }) {
  if (fromState) return fromState;
  if (!existing) return null;
  return existing.state ?? (entries.initialState(type) || null);
}

function applies(rule, when, transition, from) {
  return same(rule.when ?? 'Save', when)
    && (rule.transition == null || same(rule.transition, transition))
    && (rule.inState == null || (from !== null && same(rule.inState, from)));
}

/** Null when the rule passed or was skipped, the refusal's text otherwise. */
function runRule(rule, scope) {
  try {
    return conditions(rule, scope);
  } catch (error) {
    if (error instanceof RuleExpressionError) return `Rule '${rule.name}': ${error.message}`;
    throw error;
  }
}

function conditions(rule, scope) {
  for (const guard of rule.if ?? []) {
    const { passed, error } = scope.holds(guard);
    if (error) return error;
    if (passed === Boolean(guard.negate)) return null;
  }
  for (const binding of rule.let ?? []) {
    const error = scope.bind(binding);
    if (error) return error;
  }
  for (const condition of rule.all ?? []) {
    const { passed, error } = scope.holds(condition);
    if (error) return error;
    if (passed === Boolean(condition.negate)) {
      const message = condition.message || rule.message;
      return message ? scope.fill(message) : `Rule '${rule.name}' failed.`;
    }
  }
  for (const [field, template] of Object.entries(rule.set ?? {})) scope.data.set(field, scope.fill(template));
  return null;
}

/** The entry's data with names matched ignoring case, and what the rules wrote into it. */
class Bag {
  constructor(data) {
    this.values = { ...data };
    this.before = { ...data };
  }

  set(field, value) {
    this.values[Object.keys(this.values).find((key) => same(key, field)) ?? field] = value;
  }

  changes() {
    return Object.fromEntries(Object.entries(this.values).filter(([key, value]) => value !== this.before[key]));
  }
}

const passed = (value) => ({ passed: value, error: null });
const failedWith = (error) => ({ passed: false, error });

/** One rule's view of the entry, the lets so far and, inside each, the entry that holds the list. */
class Scope {
  constructor(context, data, values) {
    this.context = context;
    this.data = data;
    this.values = values;
  }

  /** A condition whose guards do not all hold counts as met. */
  holds(condition) {
    for (const guard of condition.if ?? []) {
      const guarded = this.check(guard);
      if (guarded.error) return guarded;
      if (guarded.passed === Boolean(guard.negate)) return passed(!condition.negate);
    }
    return this.check(condition);
  }

  check(condition) {
    const { value } = condition;
    switch (kindOf(condition)) {
      case 'field': return passed(this.compare(condition, this.fieldValue(condition), this.fill(value)));
      case 'length': return passed(this.compare(condition, String((this.ownText(condition.field) ?? '').length), value));
      case 'pattern': return this.pattern(condition);
      case 'itemcount': return this.itemCount(condition);
      case 'state': return passed(this.compare(condition, this.state(condition), value));
      case 'each': return this.each(condition);
      case 'changed': return passed(this.changed(condition.field));
      case 'stored': return passed(this.compare(condition, this.stored(condition.field), this.fill(value)));
      case 'unique': return this.unique(condition);
      case 'related': return this.related(condition);
      case 'count': return this.total(condition, this.count(condition));
      case 'sum': return this.total(condition, this.sum(condition));
      case 'member': return this.member(condition);
      case 'covers': return this.covers(condition);
      case 'distinct': return passed(this.distinct(condition));
      default: return failedWith(`A rule uses an unknown condition kind '${condition.kind}'.`);
    }
  }

  /** Works out one let. Returns the error that fails the rule, or null. */
  bind(binding) {
    if (!binding.as?.trim()) return "A let needs a name in 'as'.";
    let value;
    switch (kindOf(binding)) {
      case 'sum': case 'count': {
        const { total, error } = kindOf(binding) === 'sum' ? this.sum(binding) : this.count(binding);
        if (error) return error;
        value = total;
        break;
      }
      case 'field': value = this.fieldValue(binding); break;
      case 'value': value = this.fill(binding.value); break;
      default: return `Let '${binding.as}' cannot use kind '${binding.kind}'.`;
    }
    this.values.lets[binding.as] = value;
    return null;
  }

  // Text and templates

  fill(template) {
    if (template == null) return null;
    const { now, zone } = this.values;
    return fillClock(template, now, zone)
      .replace(/\{\{\s*([^}]+?)\s*\}\}/g, (_, name) => this.placeholder(name))
      .replaceAll('$CURRENT_USER', () => this.context.userId);
  }

  placeholder(name) {
    if (name.startsWith('=')) return calculate(name.slice(1).trim(), (path) => this.read(path));
    if (/^lookup\./i.test(name)) throw new UnsupportedRule(`'${name}' is a lookup value, which only a server module can answer.`);
    return textOf(this.read(name)[0]) ?? '';
  }

  read(path) {
    return valuesAt(this.data.values, path, this.values);
  }

  /** The value's text without lets, parent or templates, which the field level kinds do not take. */
  ownText(field) {
    return field == null ? null : textOf(valuesAt(this.data.values, field, null)[0]);
  }

  /** Every value at a path that is not empty, a list at its end spread, after the normalise steps. */
  texts(path, normalise = []) {
    return spread(this.read(this.fill(path) ?? '')).map(textOf).filter((text) => text)
      .map((text) => normaliseText(text, normalise, (value) => value.trim()));
  }

  compare(condition, left, right) {
    return compare(opOf(condition), left ?? '', right ?? '', this.values.now);
  }

  // The entry being written

  fieldValue(condition) {
    if (condition.ref == null) return condition.field == null ? null : textOf(this.read(this.fill(condition.field))[0]);
    const entry = this.ref(condition);
    return entry && condition.field != null ? textOf(valuesAt(entry.data, this.fill(condition.field), this.values)[0]) : null;
  }

  stored(field) {
    const { existing } = this.context;
    return existing && field != null ? textOf(valuesAt(existing.data, this.fill(field), this.values)[0]) : null;
  }

  state(condition) {
    if (condition.ref == null) return currentState(this.context) ?? '';
    const entry = this.ref(condition);
    return entry ? this.stateOf(entry) : '';
  }

  pattern({ field, value }) {
    const text = this.ownText(field) ?? '';
    return passed(text === '' || toRegExp(value ?? '').test(text));
  }

  itemCount(condition) {
    const { items, error } = itemsOf(this.data.values, condition.field);
    return error ? failedWith(error) : passed(this.compare(condition, String(items.length), condition.value));
  }

  changed(field) {
    const { existing } = this.context;
    const now = shapeOf(this.data.values, field);
    return existing ? now !== shapeOf(existing.data, field) : now.length > 0;
  }

  each(condition) {
    const { items, error } = itemsOf(this.data.values, condition.field);
    if (error) return failedWith(error);
    for (const item of items) {
      const inside = new Scope(this.context, new Bag(item), { ...this.values, parent: this.data.values });
      for (const inner of condition.each ?? []) {
        const held = inside.holds(inner);
        if (held.error) return held;
        if (held.passed === Boolean(inner.negate)) {
          return inner.message && !condition.negate ? failedWith(inside.fill(inner.message)) : passed(false);
        }
      }
    }
    return passed(true);
  }

  // Other entries

  ref(condition) {
    const id = this.fill(condition.ref);
    if (!/^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id)) return null;
    const entry = this.context.entries.get(id.toLowerCase());
    return entry && (condition.contentType == null || same(entry.type, condition.contentType)) ? entry : null;
  }

  stateOf(entry) {
    return entry.state ?? this.context.entries.initialState(entry.type);
  }

  inStates(condition, entry) {
    return condition.state == null || has(commaList(condition.state), this.stateOf(entry));
  }

  rows(condition) {
    const filters = [];
    for (const pair of (condition.where ?? '').split(';').map((part) => part.trim()).filter(Boolean)) {
      const at = pair.indexOf('=');
      const name = at < 0 ? pair : pair.slice(0, at).trim();
      if (!isFieldName(name)) return { rows: [], error: invalidName(name) };
      filters.push([name, lower(this.fill(at < 0 ? '' : pair.slice(at + 1).trim()))]);
    }

    const rows = this.context.entries.ofType(condition.contentType ?? this.context.type)
      .filter((entry) => filters.every(([name, wanted]) => lowerOrNull(columnText(child(entry.data, name))) === wanted) && this.inStates(condition, entry));
    return rows.length > SCAN_CAP ? { rows: [], error: `Rule scan is too large (over ${SCAN_CAP} entries).` } : { rows, error: null };
  }

  sources(condition, ownWhenBare) {
    if (condition.ref != null) {
      const entry = this.ref(condition);
      return { data: entry && this.inStates(condition, entry) ? [entry.data] : [], error: null };
    }
    if (ownWhenBare && condition.contentType == null && condition.where == null && condition.state == null) {
      return { data: [this.data.values], error: null };
    }
    const { rows, error } = this.rows(condition);
    return { data: rows.map((entry) => entry.data), error };
  }

  related(condition) {
    if (condition.ref != null) {
      const entry = this.ref(condition);
      return passed(Boolean(entry) && this.inStates(condition, entry));
    }
    const { rows, error } = this.rows(condition);
    return error ? failedWith(error) : passed(rows.length > 0);
  }

  count(condition) {
    const { rows, error } = this.rows(condition);
    return { total: dec(rows.length), error };
  }

  sum(condition) {
    const { data, error } = this.sources(condition, false);
    const path = this.fill(condition.sum) ?? '';
    const numbers = data.flatMap((row) => spread(valuesAt(row, path, this.values))).map((value) => numberOf(textOf(value)));
    return { total: numbers.reduce((total, number) => (number ? total.add(number) : total), dec(0)), error };
  }

  total(condition, { total, error }) {
    return error ? failedWith(error) : passed(this.compare(condition, total.toString(), condition.value));
  }

  unique({ field, normalise = [] }) {
    if (!isFieldName(field ?? '')) return failedWith(invalidName(field));
    // The database trims spaces only.
    const shape = (text) => normaliseText(text, normalise, (value) => value.replace(/^ +| +$/g, ''));
    const wanted = shape(this.ownText(field) ?? '');
    if (wanted === '') return passed(true);
    return passed(!this.context.entries.ofType(this.context.type).some((entry) => {
      const text = columnText(child(entry.data, field));
      return entry.id !== this.context.id && text !== null && shape(text) === wanted;
    }));
  }

  allowed(condition) {
    const { data, error } = this.sources(condition, true);
    const of = condition.of ?? '';
    const texts = of.includes('{{')
      ? data.map((row) => new Scope(this.context, new Bag(row), this.values).fill(of))
      : data.flatMap((row) => spread(valuesAt(row, of, this.values))).map(textOf);
    return { values: new Set([...commaList(condition.also), ...texts.filter((text) => text)].map(lower)), error };
  }

  member(condition) {
    const wanted = condition.field != null ? this.texts(condition.field) : [this.fill(condition.value) ?? ''].filter(Boolean);
    if (wanted.length === 0) return passed(true);
    const { values, error } = this.allowed(condition);
    return error ? failedWith(error) : passed(wanted.every((text) => values.has(lower(text))));
  }

  covers(condition) {
    const { values, error } = this.allowed(condition);
    if (error) return failedWith(error);
    const held = new Set(this.texts(condition.field).map(lower));
    return passed([...values].every((text) => held.has(text)));
  }

  distinct({ field, normalise }) {
    const texts = this.texts(field, normalise).map(lower);
    return new Set(texts).size === texts.length;
  }
}

const commaList = (text) => (text ?? '').split(',').map((part) => part.trim()).filter(Boolean);
const isFieldName = (name) => /^[\p{L}\p{Nd}_]+$/u.test(name);
const invalidName = (name) => `Field '${name ?? ''}' is not a valid field name.`;
const lowerOrNull = (text) => (text === null ? null : text.toLowerCase());

/** A field's text as the database's where reads it: null for a field that is missing, which matches nothing. */
function columnText(value) {
  if (value === null || value === undefined) return null;
  if (typeof value === 'object' && !(value instanceof Dec)) throw new UnsupportedRule('A rule filters other entries by a field that holds a list or an object.');
  return typeof value === 'string' ? value : textOf(value);
}

function normaliseText(text, steps, trim) {
  return steps.reduce((value, step) => {
    if (same(step, 'trim')) return trim(value);
    if (same(step, 'lower')) return value.toLowerCase();
    return same(step, 'digits') ? value.replace(/[^0-9]/g, '') : value;
  }, text);
}

// --- Comparing ----------------------------------------------------------------------------------

/** A number as a rule reads one: a sign and a decimal point only. Null when the text is not one. */
function numberOf(text) {
  if (text == null || !/^\s*[+-]?(\d+\.?\d*|\.\d+)\s*$/.test(text) || /\s/.test(text)) return null;
  try {
    return dec(text);
  } catch (error) {
    if (error instanceof DecimalError) return null;
    throw error;
  }
}

function compare(op, left, right, now) {
  switch (op) {
    case 'eq': return same(left, right);
    case 'ne': return !same(left, right);
    case 'empty': return left === '';
    case 'notempty': return left !== '';
    case 'in': return has(right.split(',').map((part) => part.trim()), left);
    case 'gt': case 'gte': case 'lt': case 'lte': {
      const order = orderOf(left, right, now);
      if (order === null) return false;
      return { gt: order > 0, gte: order >= 0, lt: order < 0, lte: order <= 0 }[op];
    }
    default: return false;
  }
}

/** Numbers as numbers, dates as instants, then text. A number or a date has no order against anything else. */
function orderOf(left, right, now) {
  const [a, b] = [numberOf(left), numberOf(right)];
  if (a && b) return a.cmp(b);
  if (a || b) return null;
  const [x, y] = [instantOf(left, now), instantOf(right, now)];
  if (x !== null && y !== null) return x < y ? -1 : x > y ? 1 : 0;
  if (x !== null || y !== null) return null;
  return left < right ? -1 : left > right ? 1 : 0;
}

const MOMENT = /^(\d{4})-(\d{1,2})(?:-(\d{1,2})(?:[T ](\d{1,2}):(\d{2})(?::(\d{2})(?:\.(\d{1,7}))?)?\s*(Z|[+-]\d{2}:?\d{2})?)?)?$/i;
const TIME = /^(\d{1,2}):(\d{2})(?::(\d{2}))?$/;
const PERHAPS_A_DATE = /^(?=.*\d)[\d\s:./,+-]+$|\d.*\b(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec|am|pm)|\b(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\W*\d/i;

const ONE_NUMBER = /^[+-]?(\d+|\d{1,3}(,\d{3})+)(\.\d+)?$/;

/** The instant a text names, in ticks, null when it is no date. No offset means UTC. */
function instantOf(raw, now) {
  const text = raw.trim();
  const time = TIME.exec(text);
  const match = time ? null : MOMENT.exec(text);
  if (!time && !match) {
    // The server reads many more spellings than this does, and would order these two as dates.
    if (PERHAPS_A_DATE.test(text) && !ONE_NUMBER.test(text)) throw new UnsupportedRule(`'${raw}' may be a date to the server. Write dates as year-month-day.`);
    return null;
  }
  const [year, month, day] = time ? [now.getUTCFullYear(), now.getUTCMonth() + 1, now.getUTCDate()] : [Number(match[1]), Number(match[2]), Number(match[3] ?? 1)];
  const [hour, minute, second, fraction, offset] = time
    ? [Number(time[1]), Number(time[2]), Number(time[3] ?? 0), '', undefined]
    : [Number(match[4] ?? 0), Number(match[5] ?? 0), Number(match[6] ?? 0), match[7] ?? '', match[8]];
  if (month < 1 || month > 12 || day < 1 || day > new Date(Date.UTC(year, month, 0)).getUTCDate() || hour > 23 || minute > 59 || second > 59) return null;
  const ticks = BigInt(Date.UTC(year, month - 1, day, hour, minute, second)) * 10_000n + BigInt(fraction.padEnd(7, '0'));
  return ticks - BigInt(offsetMinutes(offset)) * 600_000_000n;
}

function offsetMinutes(offset) {
  if (!offset || same(offset, 'Z')) return 0;
  const minutes = Number(offset.slice(1, 3)) * 60 + Number(offset.slice(-2));
  return offset[0] === '-' ? -minutes : minutes;
}

// --- Patterns -----------------------------------------------------------------------------------

// Written in .NET's regex language. These parts mean something else to a browser, or nothing.
const DOTNET_ONLY = /\\[AZzGpPkaexc]|\(\?(?![:=!]|<[=!])|\[[^\]]*-\[|\(\?<(?![=!])/;

/** A pattern as .NET matches it, where $ also matches before a final line break. */
export function toRegExp(pattern) {
  if (DOTNET_ONLY.test(pattern)) throw new UnsupportedRule(`has the pattern '${pattern}', which a browser reads differently from the server`);
  try {
    return new RegExp(pattern.replace(/\\[^]|\[(?:\\[^]|[^\]\\])*\]|\$/g, (part) => (part === '$' ? '(?=\\n?$)' : part)));
  } catch {
    throw new UnsupportedRule(`has the pattern '${pattern}', which is not a valid regular expression`);
  }
}

// --- Paths --------------------------------------------------------------------------------------

/** Text that holds JSON. The server reads into it; here only the text as a whole can be read. */
class JsonText {
  constructor(text) {
    this.text = text;
  }
}

function nodeOf(value) {
  if (typeof value !== 'string' || !/^\s*[[{]/.test(value)) return value ?? null;
  try {
    JSON.parse(value);
    return new JsonText(value.trim());
  } catch {
    return value;
  }
}

function readable(node) {
  if (node instanceof JsonText) throw new UnsupportedRule('A rule reads into text that holds JSON. Store it in a json field.');
  return node;
}

/** The first field of that name, matched exactly and then ignoring case. */
function child(node, name) {
  if (!isObject(node)) return null;
  if (Object.hasOwn(node, name)) return node[name] ?? null;
  const key = Object.keys(node).find((candidate) => same(candidate, name));
  return key === undefined ? null : node[key] ?? null;
}

function valuesAt(data, path, values) {
  const segments = splitPath(path);
  let nodes = [data];
  if (segments.length > 1 && values && same(segments[0], 'let')) {
    nodes = [values.lets];
    segments.shift();
  } else if (segments.length > 1 && values?.parent && same(segments[0], 'parent')) {
    nodes = [values.parent];
    segments.shift();
  }
  segments.forEach((segment, index) => {
    nodes = nodes.flatMap((node) => step(readable(nodeOf(node)), segment, index === segments.length - 1));
  });
  return nodes;
}

function step(node, segment, last) {
  if (segment === '$keys') return isObject(node) ? Object.keys(node) : [];
  const open = segment.indexOf('[');
  const value = nodeOf(child(node, open < 0 ? segment : segment.slice(0, open)));
  if (open < 0) return !last && Array.isArray(readable(value)) ? value : [value];
  return Array.isArray(readable(value)) ? pick(value, segment.slice(open + 1, -1).trim()) : [];
}

function pick(items, choice) {
  if (same(choice, 'last')) return items.slice(-1);
  if (/^\d+$/.test(choice)) return items.slice(Number(choice), Number(choice) + 1);
  const at = choice.indexOf('=');
  if (at < 0) return [];
  const [field, wanted] = [choice.slice(0, at).trim(), choice.slice(at + 1).trim()];
  return items.filter((item) => {
    const text = textOf(child(readable(nodeOf(item)), field));
    return text !== null && same(text, wanted);
  });
}

function splitPath(path) {
  const parts = [];
  let depth = 0;
  let start = 0;
  for (let at = 0; at < path.length; at++) {
    if (path[at] === '[') depth++;
    else if (path[at] === ']') depth--;
    else if (path[at] === '.' && depth === 0) {
      parts.push(path.slice(start, at));
      start = at + 1;
    }
  }
  parts.push(path.slice(start));
  return parts;
}

const spread = (values) => values.flatMap((value) => {
  const node = readable(nodeOf(value));
  return Array.isArray(node) ? node : [node];
});

/** The text a rule reads a value as, null for no value. */
function textOf(value) {
  const node = nodeOf(value);
  if (node === null) return null;
  if (typeof node === 'string') return node;
  if (node instanceof JsonText) return node.text;
  if (node instanceof Dec) return node.toString();
  if (typeof node === 'number') return numberText(node);
  if (typeof node === 'boolean') return node ? 'true' : 'false';
  return Array.isArray(node) ? LIST_TEXT : OBJECT_TEXT;
}

function numberText(value) {
  try {
    return dec(value).toString();
  } catch (error) {
    if (error instanceof DecimalError) return String(value);
    throw error;
  }
}

/** The items of a list or of an object used as a map. A plain item is read as $value, a map's key as $key. */
function itemsOf(data, field) {
  const node = nodeOf(child(data, field ?? ''));
  if (node === null) return { items: [], error: null };
  if (Array.isArray(readable(node))) return { items: node.map(itemOf), error: null };
  if (isObject(node)) return { items: Object.entries(node).map(([key, value]) => ({ ...itemOf(value), $key: key })), error: null };
  return { items: [], error: `Field '${field}' is not an array.` };
}

function itemOf(value) {
  const node = readable(nodeOf(value));
  return isObject(node) ? node : { $value: node };
}

/** What changed compares: a list or an object by its contents, anything else by its text. */
function shapeOf(data, field) {
  if (field == null) return '';
  const node = nodeOf(valuesAt(data, field, null)[0]);
  return Array.isArray(node) || isObject(node) ? canonical(node) : textOf(node) ?? '';
}

function canonical(value) {
  const node = value ?? null;
  if (Array.isArray(node)) return `[${node.map(canonical).join(',')}]`;
  if (isObject(node)) return `{${Object.keys(node).sort().map((key) => `${JSON.stringify(key)}:${canonical(node[key])}`).join(',')}}`;
  if (node instanceof Dec || typeof node === 'number') return dec(dec(node).toNumber()).toString();
  return JSON.stringify(node);
}

// --- The clock ----------------------------------------------------------------------------------

const zones = new Map();

export function isZone(zone) {
  if (!zones.has(zone)) zones.set(zone, zoneExists(zone));
  return zones.get(zone);
}

function zoneExists(zone) {
  try {
    return Boolean(new Intl.DateTimeFormat('en-US', { timeZone: zone }));
  } catch {
    return false;
  }
}

/** The clock in a zone, as a Date whose UTC parts are the local ones. */
export function wallClock(now, zone) {
  const parts = new Intl.DateTimeFormat('en-US', {
    timeZone: zone, hourCycle: 'h23', year: 'numeric', month: 'numeric', day: 'numeric', hour: 'numeric', minute: 'numeric', second: 'numeric',
  }).formatToParts(now);
  const part = (type) => Number(parts.find((candidate) => candidate.type === type).value);
  return new Date(Date.UTC(part('year'), part('month') - 1, part('day'), part('hour'), part('minute'), part('second'), now.getUTCMilliseconds()));
}

function fillClock(template, now, zone) {
  return template.replace(/\$(NOW|TODAY)(?:([+-])(\d{1,4})(mo|y|d|h|m))?/g, (_, token, sign, count, unit) => {
    const local = wallClock(now, zone);
    const offset = local.getTime() - now.getTime();
    const moved = sign ? shift(local, Number(count) * (sign === '-' ? -1 : 1), unit) : local;
    return token === 'TODAY' ? moved.toISOString().slice(0, 10) : new Date(moved.getTime() - offset).toISOString().replace('Z', '0000+00:00');
  });
}

function shift(date, count, unit) {
  const milliseconds = { d: 86_400_000, h: 3_600_000, m: 60_000 }[unit];
  if (milliseconds) return new Date(date.getTime() + count * milliseconds);
  const months = date.getUTCMonth() + count * (unit === 'y' ? 12 : 1);
  const lastDay = new Date(Date.UTC(date.getUTCFullYear(), months + 1, 0)).getUTCDate();
  const moved = new Date(date);
  moved.setUTCFullYear(date.getUTCFullYear(), months, Math.min(date.getUTCDate(), lastDay));
  return moved;
}

// --- {{= expressions }} -------------------------------------------------------------------------

/** Works out {{= text }}: numbers, 'text', paths, + - * /, brackets, round, min, max, sum and ifeq. */
function calculate(text, read) {
  const calculation = new Calculation(text, read);
  try {
    return calculation.run();
  } catch (error) {
    if (error instanceof DecimalError && error.code === 'overflow') throw new RuleExpressionError(`'${text}' gives a number too large to hold.`);
    throw error;
  }
}

class Calculation {
  constructor(text, read) {
    this.text = text;
    this.read = read;
    this.at = 0;
    this.depth = 0;
  }

  run() {
    const value = this.additive();
    this.skip();
    if (this.at < this.text.length) this.fail(`has an unexpected '${this.text[this.at]}'`);
    return this.asText(value);
  }

  fail(problem) {
    throw new RuleExpressionError(`'${this.text}' ${problem}.`);
  }

  additive() {
    let left = this.term();
    while (this.peek('+') || this.peek('-')) {
      const add = this.text[this.at++] === '+';
      const right = this.number(this.term());
      left = add ? this.number(left).add(right) : this.number(left).sub(right);
    }
    return left;
  }

  term() {
    let left = this.unary();
    while (this.peek('*') || this.peek('/')) {
      const multiply = this.text[this.at++] === '*';
      const right = this.number(this.unary());
      if (!multiply && right.isZero()) this.fail('divides by zero');
      left = multiply ? this.number(left).mul(right) : this.number(left).div(right);
    }
    return left;
  }

  unary() {
    if (++this.depth > 64) this.fail('nests too deeply');
    try {
      if (!this.peek('-')) return this.atom();
      this.at++;
      return this.number(this.unary()).neg();
    } finally {
      this.depth--;
    }
  }

  atom() {
    this.skip();
    if (this.at >= this.text.length) this.fail('ends too early');
    const character = this.text[this.at];
    if (character === '(') {
      this.at++;
      const inner = this.additive();
      this.expect(')');
      return inner;
    }
    if (character === "'") return this.quoted();
    if (/\d/.test(character)) return this.number(this.take(/[\d.]/));
    const name = this.name();
    if (name === '') this.fail(`has an unexpected '${character}'`);
    return this.peek('(') ? this.call(name) : this.asText(this.read(name)[0]);
  }

  call(name) {
    this.at++;
    if (same(name, 'sum')) {
      this.skip();
      const path = this.name();
      this.expect(')');
      return this.read(path).reduce((total, value) => total.add(this.number(this.asText(value))), dec(0));
    }

    const values = [this.additive()];
    while (this.peek(',')) {
      this.at++;
      values.push(this.additive());
    }
    this.expect(')');
    return this.apply(name, values);
  }

  apply(name, values) {
    switch (name.toLowerCase()) {
      case 'round':
        if (values.length > 2) break;
        return this.number(values[0]).round(values.length === 2 ? this.places(values[1]) : 0);
      case 'min': return values.map((value) => this.number(value)).reduce((least, value) => (value.cmp(least) < 0 ? value : least));
      case 'max': return values.map((value) => this.number(value)).reduce((most, value) => (value.cmp(most) > 0 ? value : most));
      case 'ifeq':
        if (values.length !== 4) break;
        return same(this.asText(values[0]), this.asText(values[1])) ? values[2] : values[3];
      default:
    }
    return this.fail(`calls an unknown function '${name}' or gives it the wrong number of values`);
  }

  places(value) {
    const places = this.number(value);
    if (places.cmp(0) < 0 || places.cmp(28) > 0 || !places.eq(places.floor())) this.fail(`rounds to '${this.asText(value)}' places; use a whole number from 0 to 28`);
    return places.toNumber();
  }

  number(value) {
    if (value instanceof Dec) return value;
    if (value === '') return dec(0);
    const number = numberOf(value);
    if (!number) throw new RuleExpressionError(`'${this.text}': '${value}' is not a number.`);
    return number;
  }

  asText(value) {
    return textOf(value) ?? '';
  }

  quoted() {
    const end = this.text.indexOf("'", this.at + 1);
    if (end < 0) this.fail('has a quote that is not closed');
    const inner = this.text.slice(this.at + 1, end);
    this.at = end + 1;
    return inner;
  }

  name() {
    const start = this.at;
    let depth = 0;
    while (this.at < this.text.length && (depth > 0 || /[\p{L}\p{Nd}_.$[]/u.test(this.text[this.at]))) {
      if (this.text[this.at] === '[') depth++;
      else if (this.text[this.at] === ']') depth--;
      this.at++;
    }
    return this.text.slice(start, this.at);
  }

  take(keep) {
    const start = this.at;
    while (this.at < this.text.length && keep.test(this.text[this.at])) this.at++;
    return this.text.slice(start, this.at);
  }

  peek(character) {
    this.skip();
    return this.text[this.at] === character;
  }

  expect(character) {
    if (!this.peek(character)) this.fail(`is missing '${character}'`);
    this.at++;
  }

  skip() {
    while (this.at < this.text.length && /\s/.test(this.text[this.at])) this.at++;
  }
}
