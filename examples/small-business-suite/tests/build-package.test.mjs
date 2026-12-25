import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { buildPackages, editionOf, isHigher, outOfDate, PACKAGES, readParts } from '../tools/build-package.mjs';

const parts = () => ({
  shared: {
    fieldGroups: { priceLine: [{ name: 'Gross', type: 'money', currency: 'PHP' }, { name: 'Net', type: 'money', currency: 'PHP', computed: { expression: 'Gross' } }] },
    contentTypes: { guest: { displayName: 'Guest', fields: [{ name: 'Name', type: 'string' }] } },
    roles: { Manager: { description: 'Runs the place', systemCapabilities: ['view_audit'] } },
    permissionRules: { 'Manager/guest': { read: { enabled: true } }, 'Manager/sale': { read: { enabled: true } } },
  },
  hotel: {
    contentTypes: {
      folioLine: {
        displayName: 'Folio line', use: ['priceLine'],
        fields: [{ name: 'Guest', type: 'reference', referenceType: 'guest' }],
        lifecycle: { states: ['Posted', 'Voided'], initialState: 'Posted', transitions: [{ name: 'Void', from: 'Posted', to: 'Voided' }] },
      },
    },
    permissionRules: { 'Manager/guest': { create: { enabled: true } }, 'Manager/folioLine': { read: { enabled: true } } },
    selfTransitions: { folioLine: ['Void'] },
  },
  pos: { contentTypes: { sale: { displayName: 'Sale', use: ['priceLine'], fields: [] } }, roles: { Manager: { systemCapabilities: ['manage_queries'] } } },
  inventory: {},
  construction: {},
  books: { contentTypes: { journal: { displayName: 'Journal', fields: [{ name: 'Lines', type: 'json' }] } } },
});

const built = (source, name) => JSON.parse(buildPackages(source).files[`${name}.json`]);
const refusal = (change) => {
  const source = parts();
  change(source);
  return () => buildPackages(source);
};

test('Each package holds the types of its own parts and no others', () => {
  const types = Object.fromEntries(Object.keys(PACKAGES).map((name) => [name, Object.keys(built(parts(), name).contentTypes)]));
  assert.deepEqual(types, {
    hotel: ['folioLine', 'guest', 'journal', 'sale'],
    shop: ['guest', 'journal', 'sale'],
    construction: ['guest', 'journal'],
    full: ['folioLine', 'guest', 'journal', 'sale'],
  });
});

test('A field group lands after the own fields of every type that uses it, and leaves no trace of itself', () => {
  const document = built(parts(), 'hotel');
  assert.deepEqual(document.contentTypes.folioLine.fields.map((field) => field.name), ['Guest', 'Gross', 'Net']);
  assert.deepEqual(document.contentTypes.sale.fields.map((field) => field.name), ['Gross', 'Net']);
  assert.equal(document.contentTypes.folioLine.fields[2].computed.expression, 'Gross');
  assert.ok(!('use' in document.contentTypes.folioLine));
  assert.ok(!('fieldGroups' in document));
});

test('An unknown field group and a duplicate field name are errors', () => {
  assert.throws(refusal((source) => { source.pos.contentTypes.sale.use = ['nothing']; }), /'sale' uses the unknown field group 'nothing'/);
  assert.throws(refusal((source) => { source.pos.contentTypes.sale.fields = [{ name: 'gross', type: 'money' }]; }), /'sale' has the field 'Gross' twice/);
  assert.throws(refusal((source) => { source.hotel.fieldGroups = { priceLine: [] }; }), /field group 'priceLine' is already declared/);
});

test('Roles and rules of several parts merge, and a contradiction is an error', () => {
  const document = built(parts(), 'hotel');
  assert.deepEqual(document.roles.Manager, { description: 'Runs the place', systemCapabilities: ['view_audit', 'manage_queries'] });
  assert.deepEqual(document.permissionRules['Manager/guest'], { read: { enabled: true }, create: { enabled: true } });
  assert.throws(refusal((source) => { source.hotel.permissionRules['Manager/guest'].read = { enabled: false }; }), /read\.enabled is true in one part and false in another/);
});

test('A rule on a type outside the package is left out, and a rule on a type nobody declares is an error', () => {
  assert.deepEqual(Object.keys(built(parts(), 'construction').permissionRules), ['Manager/guest']);
  assert.deepEqual(Object.keys(built(parts(), 'shop').permissionRules), ['Manager/guest', 'Manager/sale']);
  assert.throws(refusal((source) => { source.shared.permissionRules['Manager/gest'] = {}; }), /'Manager\/gest' names a content type no part declares/);
  assert.throws(refusal((source) => { source.shared.permissionRules['Boss/guest'] = {}; }), /'Boss\/guest' names a role no part/);
});

test('A duplicate content type is an error, whatever its case', () => {
  assert.throws(refusal((source) => { source.books.contentTypes.Guest = { fields: [] }; }), /content type 'Guest' is already declared/);
});

test('A field or a rule may name a type of a part the package leaves out, but not one that no part declares', () => {
  const source = parts();
  source.pos.contentTypes.sale.fields = [{ name: 'Folio', type: 'reference', referenceType: 'folioLine' }];
  assert.equal(built(source, 'shop').contentTypes.sale.fields[0].referenceType, 'folioLine');

  assert.throws(refusal((changed) => { changed.pos.contentTypes.sale.fields = [{ name: 'Folio', type: 'reference', referenceType: 'folio' }]; }),
    /field 'sale\.Folio' names 'folio', which no part declares/);
  assert.throws(refusal((changed) => { changed.books.contentTypes.journal.rules = [{ name: 'open', all: [{ kind: 'related', contentType: 'day' }] }]; }),
    /rule 'open' of 'journal' names 'day'/);
});

test('While a part is still to be written, a type nobody declares is a warning', () => {
  const source = parts();
  delete source.construction;
  source.pos.contentTypes.sale.fields = [{ name: 'Project', type: 'reference', referenceType: 'project' }];
  const { warnings } = buildPackages(source);
  assert.equal(warnings.length, 2);
  assert.match(warnings[0], /'construction' is missing/);
  assert.match(warnings[1], /'sale\.Project' names 'project'/);
});

test('An unknown section is an error', () => {
  assert.throws(refusal((source) => { source.books.contentType = {}; }), /books: unknown section 'contentType'/);
});

test('The self transition settings name the type as declared, and only transitions it has', () => {
  const { files } = buildPackages(parts());
  assert.equal(files['self-transitions.example.txt'], 'Lifecycle__AllowSelfTransition__folioLine__Void=true\n');
  assert.deepEqual(JSON.parse(files['self-transitions.json']), { folioLine: ['Void'] });
  assert.throws(refusal((source) => { source.hotel.selfTransitions = { folioLine: ['Erase'] }; }), /'folioLine\.Erase', which is not a transition/);
  assert.throws(refusal((source) => { source.hotel.selfTransitions = { folio: ['Void'] }; }), /'folio', which no part declares/);
});

test('The order of the keys in a part does not change the built file', () => {
  const source = parts();
  const reversed = parts();
  reversed.hotel.permissionRules = Object.fromEntries(Object.entries(source.hotel.permissionRules).reverse());
  assert.equal(Object.keys(source.hotel.permissionRules).length, 2);
  assert.equal(buildPackages(reversed).files['hotel.json'], buildPackages(source).files['hotel.json']);
});

test('A dist file that is missing, changed or left over is out of date', () => {
  const directory = mkdtempSync(join(tmpdir(), 'suite-build-'));
  try {
    mkdirSync(join(directory, 'parts'));
    mkdirSync(join(directory, 'dist'));
    for (const [name, part] of Object.entries(parts())) writeFileSync(join(directory, 'parts', `${name}.json`), JSON.stringify(part));
    const { files, warnings } = buildPackages(readParts(join(directory, 'parts')));
    assert.deepEqual(warnings, []);
    assert.equal(outOfDate(files, join(directory, 'dist')).length, 6);

    for (const [name, text] of Object.entries(files)) writeFileSync(join(directory, 'dist', name), text);
    assert.deepEqual(outOfDate(files, join(directory, 'dist')), []);

    writeFileSync(join(directory, 'dist', 'shop.json'), '{}');
    writeFileSync(join(directory, 'dist', 'old.json'), '{}');
    assert.deepEqual(outOfDate(files, join(directory, 'dist')), ['old.json', 'shop.json']);

    writeFileSync(join(directory, 'parts', 'hotels.json'), '{}');
    assert.throws(() => readParts(join(directory, 'parts')), /no part called 'hotels'/);
  } finally {
    rmSync(directory, { recursive: true });
  }
});

test('Changed content takes a higher version, and the same content keeps its version', () => {
  const first = editionOf(parts(), { version: '0.9.9', content: 'something else' });
  assert.equal(first.version, '0.9.10');
  assert.equal(editionOf(parts(), first), first);
  const changed = parts();
  changed.shared.contentTypes.guest.fields.push({ name: 'Phone', type: 'string' });
  assert.equal(editionOf(changed, first).version, '0.9.11');
  assert.deepEqual([isHigher('0.10.0', '0.9.9'), isHigher('0.9.9', '0.9.9'), isHigher('0.9.9', '1.0.0')], [true, false, false]);
});

const root = new URL('../package/', import.meta.url).pathname;
const edition = () => JSON.parse(readFileSync(join(root, 'edition.json'), 'utf8'));

test('The package here is the edition it says it is', () => {
  const source = readParts(join(root, 'parts'));
  assert.equal(editionOf(source, edition()).version, edition().version, 'The package changed: run node tools/build-package.mjs, then node tools/copy-package-to-web.mjs');
  assert.deepEqual(outOfDate(buildPackages(source, edition().version).files, join(root, 'dist')), []);
});

const committed = () => {
  try {
    return JSON.parse(execFileSync('git', ['show', 'HEAD:./edition.json'], { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }));
  } catch {
    return null;
  }
};

test('A package that differs from the committed one has a higher version', { skip: committed() === null && 'no committed edition here' }, () => {
  const [now, before] = [edition(), committed()];
  assert.ok(now.content === before.content ? now.version === before.version : isHigher(now.version, before.version), `Edition ${now.version} against ${before.version}`);
});

// An entry can be sent as Sensitive or Hidden. One that somebody at work does not see still counts in the drawer and on the bill.
test('Every role of every package sees entries of every level', () => {
  const { files } = buildPackages(readParts(join(root, 'parts')), edition().version);
  const packages = Object.entries(files).filter(([name]) => name.endsWith('.json')).map(([name, text]) => [name, JSON.parse(text)]).filter(([, document]) => document.roles);
  assert.equal(packages.length, 4);
  for (const [name, document] of packages) {
    const roles = Object.entries(document.roles);
    assert.ok(roles.length >= 5, `${name} has only ${roles.length} roles`);
    const blind = roles.filter(([, role]) => !['view_sensitive', 'view_hidden'].every((right) => role.systemCapabilities?.includes(right)));
    assert.deepEqual(blind.map(([role]) => role), [], name);
  }
});
