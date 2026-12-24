// Joins package/parts/*.json into the solution packages in package/dist.
//   node tools/build-package.mjs           writes package/dist
//   node tools/build-package.mjs --check   writes nothing, fails when package/dist is out of date
//
// A server upgrades only to a higher version, so the same version may never name two different contents. package/edition.json
// holds the last version with the hash of its content, and a build whose content differs takes the next version by itself.
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const PART_NAMES = ['shared', 'hotel', 'pos', 'inventory', 'construction', 'books'];

export const PACKAGES = {
  hotel: { title: 'Hotel, till, stock and books', parts: ['shared', 'hotel', 'pos', 'inventory', 'books'] },
  shop: { title: 'Shop till, stock and books', parts: ['shared', 'pos', 'inventory', 'books'] },
  construction: { title: 'Construction, stock and books', parts: ['shared', 'construction', 'inventory', 'books'] },
  full: { title: 'Small business suite', parts: PART_NAMES },
};

// The order of the sections in a built file. A section in MERGED may name the same key in several parts.
const SECTIONS = ['contentTypes', 'numbering', 'roles', 'permissionRules', 'queries', 'workflows', 'screens', 'tests'];
const MERGED = new Set(['roles', 'permissionRules']);
const PART_KEYS = new Set([...SECTIONS, 'selfTransitions', 'fieldGroups']);
const SINGULAR = {
  contentTypes: 'content type', numbering: 'numbering rule', queries: 'query', workflows: 'workflow',
  screens: 'screen', tests: 'test', fieldGroups: 'field group',
};
const PLATFORM_ROLES = new Set(['SuperAdmin', 'Admin', 'User']);

// As ContentTypeName.Normalize does it on the server.
const lower = (text) => String(text).trim().toLowerCase().replaceAll(' ', '-');
const isObject = (value) => value !== null && typeof value === 'object' && !Array.isArray(value);
const sameJson = (a, b) => JSON.stringify(a) === JSON.stringify(b);
const sorted = (object) => Object.fromEntries(Object.entries(object).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)));

export function readParts(directory) {
  const parts = {};
  for (const file of readdirSync(directory).filter((name) => name.endsWith('.json')).sort()) {
    const name = file.slice(0, -'.json'.length);
    if (!PART_NAMES.includes(name)) throw new Error(`${file}: there is no part called '${name}'.`);
    try {
      parts[name] = JSON.parse(readFileSync(join(directory, file), 'utf8'));
    } catch (error) {
      throw new Error(`${file}: ${error.message}`);
    }
  }
  return parts;
}

/** Returns { files: { 'hotel.json': text, ... }, warnings } and throws one error naming every problem. */
export function buildPackages(parts, version = '0.0.0') {
  const errors = [];
  const warnings = PART_NAMES.filter((name) => !parts[name]).map((name) => `Part '${name}' is missing and was left empty.`);
  for (const [name, part] of Object.entries(parts)) {
    for (const key of Object.keys(part)) if (!PART_KEYS.has(key)) errors.push(`${name}: unknown section '${key}'.`);
  }

  const expanded = expandFieldGroups(parts, errors);
  checkReferences(expanded, warnings.length > 0 ? warnings : errors);
  const files = {};
  for (const [name, { title, parts: members }] of Object.entries(PACKAGES)) {
    const joined = joinParts(members, expanded, errors);
    const header = { name: `small-business-${name}`, version, title, requires: { core: '>=5.0.0' } };
    files[`${name}.json`] = `${JSON.stringify({ version: 1, package: header, ...joined }, null, 2)}\n`;
  }

  const transitions = selfTransitions(expanded, errors);
  files['self-transitions.json'] = `${JSON.stringify(transitions, null, 2)}\n`;
  files['self-transitions.example.txt'] = Object.entries(transitions)
    .flatMap(([type, names]) => names.map((name) => `Lifecycle__AllowSelfTransition__${type}__${name}=true\n`))
    .join('');

  if (errors.length > 0) throw new Error([...new Set(errors)].join('\n'));
  return { files, warnings };
}

function expandFieldGroups(parts, errors) {
  const groups = new Map();
  for (const [partName, part] of Object.entries(parts)) {
    for (const [name, fields] of Object.entries(part.fieldGroups ?? {})) {
      if (groups.has(name)) errors.push(`${partName}: field group '${name}' is already declared.`);
      groups.set(name, fields);
    }
  }

  const expanded = {};
  for (const [partName, part] of Object.entries(parts)) {
    const { fieldGroups, ...rest } = part;
    const contentTypes = {};
    for (const [type, definition] of Object.entries(part.contentTypes ?? {})) {
      contentTypes[type] = withGroups(`${partName}: '${type}'`, definition, groups, errors);
    }
    expanded[partName] = part.contentTypes ? { ...rest, contentTypes } : rest;
  }
  return expanded;
}

function withGroups(where, definition, groups, errors) {
  const { use = [], ...rest } = definition;
  const fields = [...(definition.fields ?? [])];
  for (const name of use) {
    if (groups.has(name)) fields.push(...groups.get(name));
    else errors.push(`${where} uses the unknown field group '${name}'.`);
  }

  const seen = new Set();
  for (const field of fields) {
    if (seen.has(lower(field.name))) errors.push(`${where} has the field '${field.name}' twice.`);
    seen.add(lower(field.name));
  }
  return { ...rest, fields };
}

function joinParts(members, parts, errors) {
  const sections = Object.fromEntries(SECTIONS.map((section) => [section, {}]));
  for (const member of members) {
    for (const section of SECTIONS) {
      for (const [key, value] of Object.entries(parts[member]?.[section] ?? {})) {
        addTo(sections[section], section, key, value, `${member}:`, errors);
      }
    }
  }

  const types = new Map(Object.entries(sections.contentTypes).map(([name, definition]) => [lower(name), definition]));
  const everyType = new Set(Object.values(parts).flatMap((part) => Object.keys(part.contentTypes ?? {}).map(lower)));
  sections.permissionRules = rulesFor(sections, types, everyType, errors);

  return Object.fromEntries(
    SECTIONS.filter((section) => Object.keys(sections[section]).length > 0).map((section) => [section, sorted(sections[section])]),
  );
}

function addTo(target, section, key, value, where, errors) {
  const held = section === 'contentTypes' || section === 'numbering'
    ? Object.keys(target).find((name) => lower(name) === lower(key))
    : Object.hasOwn(target, key) ? key : undefined;
  if (held === undefined) target[key] = value;
  else if (MERGED.has(section)) target[key] = merge(target[key], value, `${where} ${section} '${key}'`, errors);
  else errors.push(`${where} the ${SINGULAR[section]} '${key}' is already declared by another part.`);
}

function merge(a, b, where, errors) {
  if (isObject(a) && isObject(b)) {
    const merged = { ...a };
    for (const [key, value] of Object.entries(b)) {
      merged[key] = Object.hasOwn(a, key) ? merge(a[key], value, `${where}.${key}`, errors) : value;
    }
    return merged;
  }
  if (Array.isArray(a) && Array.isArray(b)) return [...a, ...b.filter((item) => !a.some((held) => sameJson(held, item)))];
  if (!sameJson(a, b)) errors.push(`${where} is ${JSON.stringify(a)} in one part and ${JSON.stringify(b)} in another.`);
  return a;
}

function rulesFor(sections, types, everyType, errors) {
  const kept = {};
  for (const [key, rule] of Object.entries(sections.permissionRules)) {
    const at = key.lastIndexOf('/');
    const role = key.slice(0, Math.max(at, 0));
    const type = lower(key.slice(at + 1));
    if (at <= 0 || type === '') errors.push(`permissionRules '${key}' is not written as role/type.`);
    else if (!everyType.has(type)) errors.push(`permissionRules '${key}' names a content type no part declares.`);
    else if (types.has(type)) {
      if (!Object.hasOwn(sections.roles, role) && !PLATFORM_ROLES.has(role)) errors.push(`permissionRules '${key}' names a role no part of this package declares.`);
      kept[key] = rule;
    }
  }
  return kept;
}

/**
 * A field or rule may point at a type of a part its package leaves out: the server stores the definition, and
 * the field stays empty there. A type no part declares is a typo, or belongs to a part still to be written.
 */
function checkReferences(parts, problems) {
  const declared = new Set(Object.values(parts).flatMap((part) => Object.keys(part.contentTypes ?? {}).map(lower)));
  for (const part of Object.values(parts)) {
    const need = (type, where) => {
      if (typeof type === 'string' && type !== '' && !declared.has(lower(type))) problems.push(`${where} names '${type}', which no part declares.`);
    };
    for (const [name, definition] of Object.entries(part.contentTypes ?? {})) {
      for (const field of definition.fields) {
        need(field.referenceType, `The field '${name}.${field.name}'`);
        need(field.rollup?.from, `The rollup '${name}.${field.name}'`);
      }
      for (const rule of definition.rules ?? []) eachContentType(rule, (type) => need(type, `The rule '${rule.name}' of '${name}'`));
    }
    for (const name of Object.keys(part.numbering ?? {})) need(name, 'The numbering section');
  }
}

function eachContentType(node, visit) {
  if (Array.isArray(node)) node.forEach((item) => eachContentType(item, visit));
  else if (isObject(node)) {
    for (const [key, value] of Object.entries(node)) {
      if (key === 'contentType') visit(value);
      else eachContentType(value, visit);
    }
  }
}

function selfTransitions(parts, errors) {
  const definitions = new Map();
  for (const part of Object.values(parts)) {
    for (const [name, definition] of Object.entries(part.contentTypes ?? {})) definitions.set(lower(name), { name, definition });
  }

  const merged = {};
  for (const [partName, part] of Object.entries(parts)) {
    for (const [type, names] of Object.entries(part.selfTransitions ?? {})) {
      const declared = definitions.get(lower(type));
      if (!declared) {
        errors.push(`${partName}: selfTransitions names the content type '${type}', which no part declares.`);
        continue;
      }
      const known = new Set((declared.definition.lifecycle?.transitions ?? []).map((transition) => lower(transition.name)));
      for (const name of names) {
        if (!known.has(lower(name))) errors.push(`${partName}: selfTransitions names '${type}.${name}', which is not a transition of that type.`);
      }
      merged[declared.name] = [...new Set([...(merged[declared.name] ?? []), ...names])].sort();
    }
  }
  return sorted(merged);
}

/** The names of the files in dist that differ from what the parts build, or are missing or left over. */
export function outOfDate(files, directory) {
  const present = existsSync(directory) ? readdirSync(directory) : [];
  const changed = Object.keys(files).filter((name) => !present.includes(name) || readFileSync(join(directory, name), 'utf8') !== files[name]);
  return [...changed, ...present.filter((name) => !Object.hasOwn(files, name))].sort();
}

/** One hash for all the files, whatever version they were built as. */
export function contentOf(parts) {
  return createHash('sha256').update(JSON.stringify(Object.entries(buildPackages(parts).files).sort(([a], [b]) => (a < b ? -1 : 1)))).digest('hex');
}

/** The edition these parts are: the last one when nothing changed, and otherwise the next. */
export function editionOf(parts, last) {
  const content = contentOf(parts);
  if (content === last.content) return last;
  const [major, minor, patch] = last.version.split('.').map(Number);
  return { version: `${major}.${minor}.${patch + 1}`, content };
}

export const isHigher = (a, b) => {
  const [x, y] = [a, b].map((version) => version.split('.').map(Number));
  const first = x.findIndex((number, i) => number !== y[i]);
  return first >= 0 && x[first] > y[first];
};

function main(args) {
  const unknown = args.filter((argument) => argument !== '--check');
  if (unknown.length > 0) throw new Error(`Unknown argument '${unknown[0]}'. The only one is --check.`);

  const root = join(dirname(fileURLToPath(import.meta.url)), '..', 'package');
  const dist = join(root, 'dist');
  const parts = readParts(join(root, 'parts'));
  const last = JSON.parse(readFileSync(join(root, 'edition.json'), 'utf8'));
  const edition = editionOf(parts, last);
  const { files, warnings } = buildPackages(parts, edition.version);
  warnings.forEach((warning) => console.error(`warning: ${warning}`));

  if (args.includes('--check')) {
    const stale = outOfDate(files, dist);
    if (edition !== last) throw new Error(`The package changed since edition ${last.version}. Run node tools/build-package.mjs, which makes it ${edition.version}.`);
    if (stale.length > 0) throw new Error(`package/dist is out of date: ${stale.join(', ')}. Run node tools/build-package.mjs.`);
    console.log('package/dist is up to date.');
    return;
  }

  mkdirSync(dist, { recursive: true });
  for (const [name, text] of Object.entries(files)) writeFileSync(join(dist, name), text);
  writeFileSync(join(root, 'edition.json'), `${JSON.stringify(edition, null, 2)}\n`);
  console.log(`Edition ${edition.version}. Wrote ${Object.keys(files).join(', ')}.`);
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  try {
    main(process.argv.slice(2));
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
