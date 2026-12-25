// A solution package read for running in the browser: content types ready to check, computed fields, permissions.
//
//   new PackageView(document)      throws UnsupportedPackage, naming everything this engine does not reproduce
//   view.type(name)                a content type, its name matched ignoring case, or undefined
//   view.compute(type, data)       the data with its computed fields, computed numbers as Dec
//   view.allows(user, action, type, { transition, entry })
//   view.withheld(user, type)      the names of the fields these roles neither see nor write

import { Dec, dec } from './decimal.mjs';
import { compile, toStored } from './expression.mjs';
import { checkRules, isZone } from './rules.mjs';

export class StoreError extends Error {
  /** step is the index of the refused step, or null. offline is true when the server was never reached. */
  constructor(status, message, { step = null, offline = false, cause } = {}) {
    super(message, { cause });
    this.name = 'StoreError';
    this.status = status;
    this.step = step;
    this.offline = offline;
  }
}

/** A list that holds more than can be read at once. What is missing could change any sum or decision, so nothing is given. */
export class CutOff extends StoreError {
  constructor(message = 'There are too many entries to add up, so no figures are shown.', { onDevice = false } = {}) {
    super(413, message);
    this.cutOff = true;
    this.onDevice = onDevice;
  }
}

/** What a refusal says when its rule's message comes out empty. */
export const NO_REASON = 'This was refused.';

export class UnsupportedPackage extends Error {
  constructor(problems) {
    super(`This package cannot run in the browser:\n${problems.join('\n')}`);
    this.name = 'UnsupportedPackage';
    this.problems = problems;
  }
}

export const lower = (text) => String(text ?? '').toLowerCase();
export const same = (a, b) => lower(a) === lower(b);
export const keyOf = (data, name) => (Object.hasOwn(data, name) ? name : Object.keys(data).find((key) => same(key, name)));
export const valueOf = (data, name) => data[keyOf(data, name)];

/** Data as a JSON body carries it: undefined left out, a Dec and a Date as their JSON. */
export const asJson = (value) => JSON.parse(JSON.stringify(value));

/** Computed values as plain JSON numbers, which is how an entry is handed out. */
export const plain = (data) => Object.fromEntries(Object.entries(data).map(([key, value]) => [key, value instanceof Dec ? value.toNumber() : value]));

const ALIASES = { integer: 'int', number: 'int', boolean: 'bool' };
const FIELD_TYPES = new Set(['string', 'text', 'int', 'bool', 'datetime', 'date', 'decimal', 'array', 'object', 'email', 'url',
  'uuid', 'richtext', 'markdown', 'time', 'json', 'money', 'reference', 'choice']);
const TYPE_FEATURES = ['lookup', 'mergeClass', 'branchScoped', 'lines'];
const FIELD_FEATURES = ['rollup', 'parent', 'tokenLength', 'fileFollowsEntry'];
const CONDITION_OPS = new Set(['_eq', '_ne', '_in', '_nin', '_has']);
const RESETS = new Set(['never', 'yearly', 'monthly', 'daily']);

export class PackageView {
  #types = new Map();
  #permissions = new Map();
  #editable = new Set();

  constructor(document) {
    const problems = [];
    this.name = document.package?.name ?? '';
    this.version = document.package?.version ?? '';
    for (const [name, definition] of Object.entries(document.contentTypes ?? {})) {
      const numbering = definition.numbering ?? Object.entries(document.numbering ?? {}).find(([type]) => same(type, name))?.[1];
      this.#types.set(lower(name), readType(name, definition, numbering, problems));
    }
    this.#readPermissions(document.permissionRules ?? {}, problems);
    if (problems.length > 0) throw new UnsupportedPackage(problems);
  }

  type(name) {
    return this.#types.get(lower(name));
  }

  types() {
    return [...this.#types.values()];
  }

  compute(type, data) {
    const result = { ...data };
    for (const { field, formula } of type.computed) {
      for (const key of Object.keys(result)) if (same(key, field.name)) delete result[key];
      const value = toStored(formula.evaluate(result, {}), { type: field.type, round: field.computed.round ?? null });
      if (value !== null) result[field.name] = value;
    }
    return result;
  }

  /** Entries of a type some role may update. Everything else is append only, for an administrator too. */
  editable(name) {
    return this.#editable.has(lower(name));
  }

  /** Whether the user's roles allow it. Without an entry, a rule that has conditions counts as allowing it. */
  allows(user, action, name, { transition, entry } = {}) {
    const roles = rolesOf(user);
    if (roles.includes('SuperAdmin')) return true;
    return roles.some((role) => {
      const rules = this.#permissions.get(`${role}/${lower(name)}`);
      const rule = action === 'transition' ? rules?.transitions?.[keyOf(rules.transitions, transition ?? '')] : rules?.[action];
      return rule?.enabled === true && (!entry || conditionsHold(rule.conditions, entry, user));
    });
  }

  withheld(user, type) {
    const roles = rolesOf(user);
    if (type.limited.length === 0 || roles.includes('SuperAdmin')) return [];
    return type.limited.filter((field) => !field.visibleToRoles.some((role) => roles.includes(role))).map((field) => field.name);
  }

  #readPermissions(rules, problems) {
    for (const [key, rule] of Object.entries(rules)) {
      const at = key.lastIndexOf('/');
      const [role, name] = [key.slice(0, at), key.slice(at + 1)];
      for (const [action, part] of [...Object.entries(rule).filter(([name]) => name !== 'transitions'), ...Object.entries(rule.transitions ?? {})]) {
        if (part?.readableFields || part?.writableFields) problems.push(`The permission rule '${key}' limits the fields of ${action}.`);
        checkConditions(part?.conditions, `The permission rule '${key}'`, problems);
      }
      this.#permissions.set(`${role}/${lower(name)}`, rule);
      if (rule.update?.enabled) this.#editable.add(lower(name));
    }
  }
}

const rolesOf = (user) => (user?.roles ?? []).map((role) => (typeof role === 'string' ? role : role.name));

function checkConditions(conditions, where, problems) {
  for (const [field, comparison] of Object.entries(conditions ?? {})) {
    if (field.includes('.')) problems.push(`${where} follows the path '${field}'.`);
    for (const [op, value] of Object.entries(comparison ?? {})) {
      if (!CONDITION_OPS.has(op)) problems.push(`${where} uses the comparison '${op}'.`);
      if (typeof value === 'string' && value.startsWith('$') && value !== '$CURRENT_USER') problems.push(`${where} compares with '${value}'.`);
    }
  }
}

// --- Reading a content type ---------------------------------------------------------------------

function readType(name, definition, numbering, problems) {
  const say = (text) => problems.push(`The type '${name}' ${text}.`);
  for (const feature of TYPE_FEATURES) if (definition[feature]) say(`uses ${feature}`);
  const fields = (definition.fields ?? []).map((field) => ({ ...field, type: ALIASES[lower(field.type)] ?? lower(field.type), label: field.displayName || field.name }));
  for (const field of fields) checkField(field, say);
  for (const problem of checkRules(definition)) say(problem);
  if (numbering) checkNumbering(numbering, say);
  return {
    name,
    definition,
    fields,
    limited: fields.filter((field) => field.visibleToRoles?.length),
    byName: new Map(fields.map((field) => [lower(field.name), field])),
    computed: computedOrder(fields, say),
    label: definition.displayName || name,
    singleton: definition.isSingleton === true,
    lifecycle: definition.lifecycle ?? null,
    rules: definition.rules ?? [],
    uniqueness: (definition.uniqueness ?? []).map((rule) => ({ ...rule, parts: rule.fields.map((part) => uniquePart(part, fields, say)) })),
    numbering: numbering ?? null,
  };
}

function checkField(field, say) {
  if (!FIELD_TYPES.has(field.type)) say(`has the field '${field.name}' of type '${field.type}'`);
  for (const feature of FIELD_FEATURES) if (field[feature]) say(`has the field '${field.name}' with ${feature}`);
  if (field.currency && field.currency !== 'PHP' && field.scale === undefined) say(`has the field '${field.name}' in ${field.currency} without a scale`);
  const limited = Boolean(field.sensitivity) && !same(field.sensitivity, 'Public');
  if (limited && !(field.visibleToRoles?.length && same(field.mask, 'Remove'))) say(`has the field '${field.name}', which is ${field.sensitivity} without the roles that see it and the mask Remove`);
}

function checkNumbering(rule, say) {
  if (!same(rule.strategy ?? 'gapless', 'gapless')) say(`is numbered with the strategy ${rule.strategy}`);
  if (rule.clientAllocated) say('takes numbers from the client');
  if (rule.seriesTemplate) say('has a series template');
  if (!RESETS.has(lower(rule.reset ?? 'never'))) say(`resets its numbers '${rule.reset}'`);
  if (rule.timeZoneId && !isZone(rule.timeZoneId)) say(`is numbered in the unknown time zone '${rule.timeZoneId}'`);
}

function uniquePart(name, fields, say) {
  if (same(name, '$createdBy')) return { creator: true };
  const field = fields.find((candidate) => same(candidate.name, name));
  if (!field) say(`has a uniqueness rule over '${name}', which it does not declare`);
  return { name, kind: ['reference', 'uuid'].includes(field?.type) ? 'id' : field?.type === 'email' ? 'email' : 'plain' };
}

/** The computed fields, each after the ones it reads. */
function computedOrder(fields, say) {
  const types = Object.fromEntries(fields.map((field) => [field.name, field.type]));
  const waiting = [];
  for (const field of fields.filter((candidate) => candidate.computed)) {
    if (!field.computed.expression) {
      say(`computes '${field.name}' with a function; write it as an expression`);
      continue;
    }
    try {
      waiting.push({ field, formula: compile(field.computed.expression, { types, refuseClock: true }) });
    } catch (error) {
      say(`has a formula in '${field.name}' that is refused: ${error.message}`);
    }
  }

  const ordered = [];
  while (waiting.length > 0) {
    const next = waiting.findIndex(({ formula }) => !waiting.some((other) => formula.reads.some((name) => same(name, other.field.name))));
    if (next < 0) {
      say(`has formulas that read each other: ${waiting.map(({ field }) => field.name).join(', ')}`);
      return ordered;
    }
    ordered.push(...waiting.splice(next, 1));
  }
  return ordered;
}

// --- Conditions ---------------------------------------------------------------------------------

/** The text .NET writes for a value, which is what a condition compares. */
export function clrText(value) {
  if (value === null || value === undefined) return null;
  if (typeof value === 'boolean') return value ? 'True' : 'False';
  return typeof value === 'number' ? dec(value).toString() : String(value);
}

export function compareCondition(op, actual, expected) {
  switch (op) {
    case '_eq': return clrText(actual) === clrText(expected);
    case '_ne': return clrText(actual) !== clrText(expected);
    case '_in': return Array.isArray(expected) && expected.some((item) => clrText(item) === clrText(actual));
    case '_nin': return !Array.isArray(expected) || !expected.some((item) => clrText(item) === clrText(actual));
    case '_has': return Array.isArray(actual) && actual.includes(expected);
    default: return false;
  }
}

function conditionsHold(conditions, entry, user) {
  return Object.entries(conditions ?? {}).every(([field, comparison]) => {
    const document = { $createdby: entry.createdBy, $lastmodifiedby: entry.lastModifiedBy, $status: entry.status };
    const values = field.startsWith('$') ? document : entry.data;
    const name = field.startsWith('$') ? lower(field) : field;
    // A copy of a server's entry may not say who made it. The server let this person read it, so the condition held.
    if (name === '$createdby' && !entry.createdBy) return true;
    return Object.hasOwn(values, name) && Object.entries(comparison)
      .every(([op, expected]) => compareCondition(op, values[name], expected === '$CURRENT_USER' ? user.id : expected));
  });
}
