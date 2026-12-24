// What the server checks in an entry's data before it is stored, in the same order and the same words.
//
//   validateEntry(type, data, { sentType, existing, typeOf }) -> texts, empty when the data is good
//
// typeOf(id) answers the content type of a stored entry, null when there is none, or undefined when only the server can tell. existing is the stored data, or null on a create.

import { Dec, dec, DecimalError } from './decimal.mjs';
import { toRegExp } from './rules.mjs';
import { compareCondition, keyOf, lower, same, valueOf } from './package.mjs';

const TEXT = new Set(['string', 'text', 'richtext', 'markdown']);
const RULED_TEXT = new Set([...TEXT, 'email', 'url', 'uuid', 'time']);
const NUMERIC = new Set(['int', 'decimal', 'money']);
const MOMENTS = new Set(['date', 'datetime']);
const INT64 = 2 ** 63;
const EMAIL_PART = '[^@\\s<>()\\[\\]\\\\,;:"\\p{C}]+';
const EMAIL = new RegExp(`^${EMAIL_PART}@${EMAIL_PART}\\.${EMAIL_PART}$`, 'u');
const UUID = /^\{?\(?[0-9a-f]{8}-?([0-9a-f]{4}-?){3}[0-9a-f]{12}\)?\}?$/i;
const NUMBER_TEXT = /^\s*([+-]?)((?:\d[\d,]*)?(?:\.\d*)?)([+-]?)\s*$/;

export function validateEntry(type, data, { sentType = type.name, existing = null, typeOf }) {
  const errors = keyErrors(type, sentType, data, existing);
  for (const field of type.fields) errors.push(...fieldErrors(type, field, data, existing, typeOf));
  return errors;
}

const isBlank = (field, value) => value === null || value === undefined || (typeof value === 'string' && value.trim() === '')
  || ((field.type === 'choice' || (field.type === 'reference' && field.multiple)) && Array.isArray(value) && value.length === 0);

function keyErrors(type, sentType, data, existing) {
  const errors = [];
  const undeclared = Object.keys(data).filter((key) => !type.byName.has(lower(key)) && !isUnchanged(key, data[key], existing));
  if (undeclared.length > 0) {
    const more = undeclared.length > 5 ? ` and ${undeclared.length - 5} more` : '';
    errors.push(`'${sentType}' does not declare ${undeclared.slice(0, 5).map((key) => `'${key}'`).join(', ')}${more}. Add each to the type as a field, or leave it out.`);
  }

  const numbered = type.numbering?.field;
  if (existing && numbered && Object.keys(data).some((key) => same(key, numbered) && !sameAsStored(data[key], valueOf(existing, numbered)))) {
    errors.push(`Field '${type.byName.get(lower(numbered))?.label ?? numbered}' (${numbered}) is numbered by the server and cannot be set. Leave it out.`);
  }
  return errors;
}

function fieldErrors(type, field, data, existing, typeOf) {
  const label = `Field '${field.label}' (${field.name})`;
  const keys = Object.keys(data).filter((key) => same(key, field.name));
  const value = data[keys[0]];
  if (field.computed) {
    const stored = existing ? valueOf(existing, field.name) : null;
    return keys.length > 0 && !sameAsStored(value, stored) ? [`${label} is computed by the server and cannot be set. Leave it out.`] : [];
  }
  if (keys.length > 1) return [`${label} was sent more than once, ignoring case.`];
  if (isBlank(field, value)) {
    if (field.isRequired) return [`${label} is required.`];
    if (isRequiredBy(field, data)) return [`${label} is required for this entry (rule 'requiredWhen').`];
  }
  return value === null || value === undefined ? [] : valueErrors(field, value, existing, typeOf);
}

function valueErrors(field, value, existing, typeOf) {
  if (field.type === 'reference' && field.multiple) return one(referenceListError(field, value, typeOf));
  const unchanged = isUnchanged(field.name, value, existing);
  if (field.type === 'email' && unchanged) return [];
  if (!isOfType(field.type, value)) return [`Field '${field.label}' expects type '${field.type}' but received '${clrType(value)}'`];
  if (field.type === 'reference') return one(referenceError(field, value, typeOf));
  if (field.type === 'choice') return unchanged ? [] : one(choiceError(field, value));
  if (field.type === 'json' && field.jsonSchema != null) return unchanged ? [] : schemaErrors(field, value);
  if (field.type === 'array' && field.itemType && !unchanged) {
    const index = value.findIndex((item) => item === null || !isOfType(field.itemType, item));
    if (index >= 0) return [`Field '${field.label}' (${field.name}) holds items of type '${field.itemType}', and the item at index ${index} is not one.`];
  }
  const money = moneyError(field, value);
  return money === null ? ruleErrors(field, value) : [money];
}

const one = (error) => (error === null ? [] : [error]);

// --- Types --------------------------------------------------------------------------------------

/** A number from a JSON number or from text a person might write, null for anything else. */
function numberLike(value) {
  if (value instanceof Dec) return value;
  let text = value;
  if (typeof value === 'string') {
    const [, before, digits, after] = NUMBER_TEXT.exec(value) ?? [];
    if (!digits || digits === '.' || (before && after)) return null;
    text = `${before || after}${digits.replaceAll(',', '')}`;
  } else if (typeof value !== 'number') return null;
  try {
    return dec(text);
  } catch (error) {
    if (error instanceof DecimalError) return null;
    throw error;
  }
}

const isInt = (value) => (typeof value === 'number'
  ? Number.isInteger(value) && value >= -INT64 && value < INT64
  : typeof value === 'string' && /^\s*[+-]?\d+\s*$/.test(value) && BigInt.asIntN(64, BigInt(value.trim().replace('+', ''))) === BigInt(value.trim().replace('+', '')));

/** The instant a date text names, as milliseconds. Only year-month-day spellings are taken, where the server takes more. */
export function momentOf(value) {
  const match = typeof value === 'string' && /^\s*(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.\d{1,7})?)?(Z|[+-]\d{2}:\d{2})?)?\s*$/.exec(value);
  if (!match) return null;
  const [, year, month, day, hour = '00', minute = '00', second = '00', zone = 'Z'] = match;
  if (Number(day) < 1 || Number(day) > new Date(Date.UTC(Number(year), Number(month), 0)).getUTCDate()) return null;
  const at = Date.parse(`${year}-${month}-${day}T${hour}:${minute}:${second}${zone}`);
  return Number.isNaN(at) ? null : at;
}

function isOfType(type, value) {
  const isText = typeof value === 'string';
  switch (type) {
    case 'int': return isInt(value);
    case 'bool': return typeof value === 'boolean' || (isText && /^\s*(true|false)\s*$/i.test(value));
    case 'datetime': case 'date': return momentOf(value) !== null;
    case 'decimal': case 'money': return numberLike(value) !== null;
    case 'array': return Array.isArray(value);
    case 'object': return typeof value === 'object' && !Array.isArray(value);
    case 'json': return typeof value === 'object';
    case 'email': return isText && value.length <= 254 && EMAIL.test(value);
    case 'url': return isText && isUrl(value);
    case 'uuid': case 'reference': return isText && UUID.test(value);
    case 'time': return isText && /^\s*([01]?\d|2[0-3]):[0-5]\d(:[0-5]\d(\.\d{1,7})?)?(\s*[ap]m)?\s*$/i.test(value);
    case 'choice': return isText || (Array.isArray(value) && value.every((item) => typeof item === 'string'));
    default: return isText;
  }
}

function isUrl(text) {
  try {
    return ['http:', 'https:'].includes(new URL(text).protocol);
  } catch {
    return false;
  }
}

function clrType(value) {
  if (typeof value === 'number') return isInt(value) ? 'int64' : numberLike(value) ? 'decimal' : 'double';
  if (Array.isArray(value)) return 'list`1';
  return typeof value === 'object' ? 'dictionary`2' : typeof value;
}

// --- References, choices, money -----------------------------------------------------------------

const canonicalId = (text) => lower(text).replace(/[{}()-]/g, '').replace(/^(.{8})(.{4})(.{4})(.{4})(.{12})$/, '$1-$2-$3-$4-$5');

function referenceError(field, value, typeOf) {
  const id = canonicalId(value);
  const actual = typeOf(id);
  if (actual === undefined) return null;
  if (actual === null) return `Field '${field.label}' references ${id}, which does not exist.`;
  return same(actual, field.referenceType) ? null : `Field '${field.label}' references a '${actual}' but is declared to point at '${field.referenceType}'.`;
}

function referenceListError(field, value, typeOf) {
  if (!Array.isArray(value) || value.some((item) => typeof item !== 'string')) return `Field '${field.label}' holds a list of references, so send a list of ids, even of one.`;
  if (value.some((id) => !UUID.test(id) || canonicalId(id) !== id)) return `Field '${field.label}' expects each reference as an id in lower case with hyphens, the form this API returns ids in.`;
  if (new Set(value).size !== value.length) return `Field '${field.label}' lists the same reference more than once.`;
  const missing = value.filter((id) => typeOf(id) === null);
  if (missing.length > 0) return `Field '${field.label}' references ${missing.join(', ')}, which ${missing.length === 1 ? 'does' : 'do'} not exist.`;
  const wrong = value.filter((id) => typeOf(id) !== undefined && !same(typeOf(id), field.referenceType));
  return wrong.length === 0 ? null : `Field '${field.label}' points at '${field.referenceType}', and ${wrong.join(', ')} ${wrong.length === 1 ? 'is' : 'are'} not one.`;
}

function choiceError(field, value) {
  const accepted = (field.options ?? []).map((option) => (typeof option === 'string' ? option : option.value));
  const values = Array.isArray(value) ? value : [value];
  if (field.multiple && !Array.isArray(value)) return `Field '${field.label}' holds a list of options, so send a list, even of one.`;
  if (!field.multiple && Array.isArray(value)) return `Field '${field.label}' holds one option and received a list.`;
  if (values.some((item) => !accepted.includes(item))) return `Field '${field.label}' (${field.name}) accepts ${accepted.join(', ') || 'no values'}, and received a value that is not one of them.`;
  return new Set(values).size < values.length ? `Field '${field.label}' (${field.name}) lists an option more than once.` : null;
}

function moneyError(field, value) {
  if (field.type !== 'money' || !field.currency) return null;
  const label = `Field '${field.label}' (${field.name})`;
  const scale = field.scale ?? 2;
  if (typeof value !== 'number') return `${label} holds an amount in ${field.currency} and takes a JSON number a decimal can hold exactly. Text, and a number outside that range, are refused.`;
  const amount = numberLike(value);
  return amount.round(scale).eq(amount) ? null
    : `${label} holds an amount in ${field.currency} with at most ${scale} decimal ${scale === 1 ? 'place' : 'places'}, and this one has more. An amount is never rounded for you, so send it already rounded.`;
}

// --- validationRules ----------------------------------------------------------------------------

function ruleErrors(field, value) {
  const rules = field.validationRules ?? {};
  const label = `Field '${field.label}' (${field.name})`;
  if (NUMERIC.has(field.type)) return numberRuleErrors(label, rules, numberLike(value));
  if (MOMENTS.has(field.type)) return momentRuleErrors(label, rules, momentOf(value));
  if (!RULED_TEXT.has(field.type) || value.trim() === '') return [];

  const errors = [];
  const pattern = rules.pattern ?? rules.regex;
  if (rules.minLength != null && value.length < rules.minLength) errors.push(`${label} must be at least ${rules.minLength} characters long (rule 'minLength').`);
  if (rules.maxLength != null && value.length > rules.maxLength) errors.push(`${label} must be at most ${rules.maxLength} characters long (rule 'maxLength').`);
  if (pattern && value.endsWith('\n')) errors.push(`${label} must not end with a line break (rule 'pattern').`);
  else if (pattern && !toRegExp(pattern).test(value)) errors.push(`${label} does not match the format this field requires (rule 'pattern').`);
  return errors;
}

function numberRuleErrors(label, rules, number) {
  const errors = [];
  const [min, max] = [numberLike(rules.min), numberLike(rules.max)];
  if (min && number.cmp(min) < 0) errors.push(`${label} must be at least ${min} (rule 'min').`);
  if (max && number.cmp(max) > 0) errors.push(`${label} must be at most ${max} (rule 'max').`);
  return errors;
}

function momentRuleErrors(label, rules, at) {
  const errors = [];
  const [min, max] = [momentOf(rules.min), momentOf(rules.max)];
  if (min !== null && at < min) errors.push(`${label} must be on or after ${rules.min} (rule 'min').`);
  if (max !== null && at > max) errors.push(`${label} must be on or before ${rules.max} (rule 'max').`);
  return errors;
}

function isRequiredBy(field, data) {
  const conditions = Object.entries(field.validationRules?.requiredWhen ?? {});
  return conditions.length > 0 && conditions.every(([name, comparisons]) => {
    const key = keyOf(data, name);
    return Object.entries(comparisons).every(([op, bound]) => {
      if (key === undefined && !['_ne', '_nin'].includes(op)) return false;
      const actual = key === undefined ? null : data[key];
      return op in ORDERS ? ordered(op, actual, bound) : compareCondition(op, actual, bound);
    });
  });
}

const ORDERS = { _lt: (order) => order < 0, _lte: (order) => order <= 0, _gt: (order) => order > 0, _gte: (order) => order >= 0 };

function ordered(op, actual, bound) {
  const [a, b] = [numberLike(actual), numberLike(bound)];
  if (b) return a !== null && ORDERS[op](a.cmp(b));
  const [x, y] = [momentOf(actual), momentOf(bound)];
  return x !== null && y !== null && ORDERS[op](x - y);
}

// --- Stored values ------------------------------------------------------------------------------

function sameAsStored(sent, stored) {
  const blank = (value) => value === null || value === undefined || (typeof value === 'string' && value.trim() === '');
  if (blank(sent) || blank(stored)) return blank(sent) && blank(stored);
  const [a, b] = [numberLike(sent), numberLike(stored)];
  return a && b ? a.eq(b) : String(sent) === String(stored);
}

function isUnchanged(name, value, existing) {
  const stored = existing ? valueOf(existing, name) : null;
  return stored !== null && stored !== undefined && deepEqual(stored, value);
}

export function deepEqual(a, b) {
  if (a instanceof Dec || b instanceof Dec) return numberLike(a) !== null && numberLike(b) !== null && numberLike(a).eq(numberLike(b));
  if (a === null || b === null || typeof a !== 'object' || typeof b !== 'object') return a === b;
  if (Array.isArray(a) !== Array.isArray(b) || Object.keys(a).length !== Object.keys(b).length) return false;
  return Object.keys(a).every((key) => Object.hasOwn(b, key) && deepEqual(a[key], b[key]));
}

// --- JSON fields with a schema ------------------------------------------------------------------

const MAX_SCHEMA_ERRORS = 5;

function schemaErrors(field, value) {
  const errors = [];
  checkSchema(field.jsonSchema, value, field.name, errors);
  return errors.slice(0, MAX_SCHEMA_ERRORS).map((error) => `Field '${field.label}' (${field.name}) does not match its schema: ${error}`);
}

function checkSchema(schema, value, at, errors) {
  if (errors.length >= MAX_SCHEMA_ERRORS || schema === true) return;
  if (schema === false) {
    errors.push(`${at} is not allowed.`);
    return;
  }
  const types = schema.type === undefined ? null : [schema.type].flat();
  if (types && !types.some((type) => isJsonType(type, value))) {
    const wanted = Array.isArray(schema.type) ? `one of ${types.join(', ')}` : `${/^[aeiou]/.test(schema.type) ? 'an' : 'a'} ${schema.type}`;
    errors.push(`${at} should be ${wanted} and is ${jsonKind(value)}.`);
    return;
  }
  if (schema.const !== undefined && !deepEqual(schema.const, value)) errors.push(`${at} should be ${JSON.stringify(schema.const)}.`);
  if (schema.enum && !schema.enum.some((option) => deepEqual(option, value))) errors.push(`${at} should be one of ${JSON.stringify(schema.enum)}.`);
  if (Array.isArray(value)) checkSchemaList(schema, value, at, errors);
  else if (value !== null && typeof value === 'object') checkSchemaObject(schema, value, at, errors);
  else if (typeof value === 'string') checkSchemaText(schema, value, at, errors);
  else if (typeof value === 'number') {
    if (schema.minimum !== undefined && value < schema.minimum) errors.push(`${at} should be at least ${schema.minimum}.`);
    if (schema.maximum !== undefined && value > schema.maximum) errors.push(`${at} should be at most ${schema.maximum}.`);
  }
}

function checkSchemaObject(schema, value, at, errors) {
  for (const name of schema.required ?? []) if (!Object.hasOwn(value, name)) errors.push(`${at}.${name} is required.`);
  for (const [name, item] of Object.entries(value)) {
    if (schema.properties && Object.hasOwn(schema.properties, name)) checkSchema(schema.properties[name], item, `${at}.${name}`, errors);
    else if (schema.additionalProperties !== undefined) checkSchema(schema.additionalProperties, item, `${at}.${name}`, errors);
  }
}

function checkSchemaList(schema, value, at, errors) {
  if (value.length < schema.minItems) errors.push(`${at} should hold at least ${schema.minItems} items and holds ${value.length}.`);
  if (value.length > schema.maxItems) errors.push(`${at} should hold at most ${schema.maxItems} items and holds ${value.length}.`);
  if (schema.items !== undefined) value.forEach((item, index) => checkSchema(schema.items, item, `${at}[${index}]`, errors));
}

function checkSchemaText(schema, value, at, errors) {
  const length = [...value].length;
  if (length < schema.minLength) errors.push(`${at} should be at least ${schema.minLength} characters.`);
  if (length > schema.maxLength) errors.push(`${at} should be at most ${schema.maxLength} characters.`);
  if (schema.pattern && !toRegExp(schema.pattern).test(value)) errors.push(`${at} does not match the pattern ${JSON.stringify(schema.pattern)}.`);
}

const isJsonType = (type, value) => {
  switch (type) {
    case 'object': return value !== null && typeof value === 'object' && !Array.isArray(value);
    case 'array': return Array.isArray(value);
    case 'integer': return Number.isInteger(value);
    case 'null': return value === null;
    default: return typeof value === type;
  }
};

const jsonKind = (value) => {
  if (value === null) return 'null';
  if (Array.isArray(value)) return 'an array';
  return typeof value === 'object' ? 'an object' : `a ${typeof value}`;
};
