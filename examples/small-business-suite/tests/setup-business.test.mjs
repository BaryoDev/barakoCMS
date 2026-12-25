import test from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, readFileSync, rmSync, statSync, symlinkSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { PasswordFile, SetupError, aboutOnePerson, lifecycleSettings, makePassword, readRooms, readStaff, setUpBusiness } from '../tools/setup-business.mjs';
import { UpgradeStopped, upgradePackage } from '../tools/upgrade-package.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';

const read = (path) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8');
const packageOf = (kind) => JSON.parse(read(`package/dist/${kind}.json`));
const ROLES = Object.keys(packageOf('hotel').roles);
const stops = (message) => (error) => error instanceof SetupError && message.test(error.message);

const storedTypes = ({ contentTypes }) => Object.entries(structuredClone(contentTypes)).map(([name, type]) => ({ ...type, name: name.toLowerCase(), version: 1 }));

/** As the server does it: a transition may name only fields the type has, and a save names the version it changes. */
function changeType(seen, [, name, part], { body, headers }, json) {
  const type = seen.types.find((one) => one.name === name.toLowerCase());
  const { dryRun, lifecycle, fieldName, ...field } = JSON.parse(body);
  if (part === 'fields') {
    if (!dryRun) type.fields.push({ ...field, name: fieldName });
  } else {
    const known = new Set(type.fields.map((one) => one.name));
    const unknown = lifecycle.transitions.flatMap((move) => [...move.requiredFields, ...move.optionalFields]).filter((one) => !known.has(one));
    if (unknown.length > 0) return json({ errors: [{ reason: `The type has no field ${unknown[0]}.` }] }, 400);
    if (dryRun) return json({ blockers: seen.blockers });
    assert.equal(headers['If-Match'], `"${type.version}"`);
    type.lifecycle = lifecycle;
  }
  if (!dryRun) type.version++;
  seen.changes.push(`${dryRun ? 'try' : 'save'} ${part} ${type.name}`);
  return json({});
}

/** The routes only the administrator uses, in front of the server the other tests know. */
function fakeServer(kind) {
  const admin = { id: '99999999-9999-4999-8999-999999999999', name: 'admin', roles: ['Owner'] };
  const packageDocument = packageOf(kind);
  const server = new FakeServer(packageDocument, { users: [admin], selfTransitions: {} });
  const seen = { types: storedTypes(packageDocument), blockers: [], changes: [], refuseInstall: false, state: null, installed: null, members: new Map(), locked: new Set(), passwords: new Map(), names: new Map(), writes: 0 };
  const json = (body, status = 200) => new Response(JSON.stringify(body), { status });
  const idOf = (email) => server.users.find((candidate) => candidate.name === email)?.id;
  const routes = {
    'POST /api/config/packages/plan': ({ document }) => json({
      package: { hash: 'h1', state: seen.state ?? (seen.installed === null ? 'none' : seen.installed === document.package.name ? 'same' : 'other-package') },
      ...(seen.state === 'other-version' && { upgrade: { direction: 'upgrade', fromVersion: '0.0.9', token: 't1', items: [] } }),
    }),
    'POST /api/config/packages/install': ({ document, expectHash, upgrade }) => {
      assert.equal(expectHash, 'h1');
      if (seen.refuseInstall) return json({ plan: { sections: [{ errors: ['The formula is refused.'] }] } }, 400);
      Object.assign(seen, { installed: document.package.name, state: null, upgrade, writes: seen.writes + 1 });
      return json({});
    },
    'GET /api/content-types': () => json({ items: structuredClone(seen.types), hasNextPage: false }),
    'GET /api/tenants/members/roles': () => json({ items: Object.keys(packageDocument.roles).map((name) => ({ id: `role-${name}`, name })) }),
    'GET /api/tenants/members': () => json({ items: [...seen.members].map(([email, roleIds]) => ({ userId: idOf(email), email, roleIds })) }),
    'GET /api/users': () => json({ items: [...seen.members.keys()].map((email) => ({ id: idOf(email), email, ...(seen.locked.has(idOf(email)) && { blocked: true }) })) }),
    'POST /api/tenants/members': ({ email, roleIds }) => {
      seen.writes++;
      seen.members.set(email, roleIds);
      const user = server.users.find((candidate) => candidate.name === email) ?? { id: crypto.randomUUID(), name: email, roles: [] };
      if (!server.users.includes(user)) server.users.push(user);
      return json({ userId: user.id });
    },
    'PUT /api/me/profile': ({ displayName }) => { seen.names.set(displayName, true); return json({}); },
  };
  const fetch = async (address, options) => {
    const url = new URL(address);
    const route = routes[`${options.method} ${url.pathname}`];
    if (route) return route(options.body && JSON.parse(options.body));
    const change = /^\/api\/content-types\/([^/]+)\/(lifecycle|fields)$/.exec(url.pathname);
    if (change) return changeType(seen, change, options, json);
    const lock = /^\/api\/users\/([^/]+)\/(block|unblock)$/.exec(url.pathname);
    if (lock) { seen.locked[lock[2] === 'block' ? 'add' : 'delete'](lock[1]); return json({}); }
    if (/^\/api\/users\/[^/]+\/password$/.test(url.pathname)) {
      seen.writes++;
      seen.passwords.set(url.pathname.split('/')[3], JSON.parse(options.body).newPassword);
      return json({});
    }
    return server.fetch(address, options);
  };
  return { server, seen, fetch };
}

async function withServer(kind, work) {
  const folder = mkdtempSync(join(tmpdir(), 'suite-setup-'));
  const fake = fakeServer(kind);
  const real = globalThis.fetch;
  globalThis.fetch = fake.fetch;
  const file = join(folder, 'passwords.csv');
  const plan = {
    server: 'http://server.test', admin: 'admin', password: 'not-shown-anywhere', kind, business: { Name: 'Example Inn' }, vat: true, from: '2025-01-01',
    rooms: kind === 'hotel' ? read('deploy/rooms.example.csv') : null, staff: read('deploy/staff.example.csv'), passwords: () => new PasswordFile(file),
  };
  const told = [];
  const tell = (what, text) => told.push([what, text]);
  try {
    await work({ ...fake, plan, told, tell, file });
  } finally {
    globalThis.fetch = real;
    rmSync(folder, { recursive: true });
  }
}

test('A hotel is prepared from the example files, and a second run changes nothing', () => withServer('hotel', async ({ server, seen, plan, told, tell, file }) => {
  await setUpBusiness(plan, tell);
  const counts = {};
  for (const type of ['business', 'taxSetting', 'payMethod', 'location', 'stockSetting', 'shopSetting', 'roomType', 'room', 'roomRate', 'staff']) counts[type] = (await server.store.list(type)).length;
  assert.deepEqual(counts, { business: 1, taxSetting: 1, payMethod: 7, location: 1, stockSetting: 1, shopSetting: 1, roomType: 5, room: 6, roomRate: 5, staff: 7 });
  const [tax] = await server.store.list('taxSetting');
  assert.equal(tax.data.ConfirmedBy, undefined);
  assert.deepEqual(seen.members.get('carla@staff.invalid'), ['role-Front desk']);
  assert.equal(seen.passwords.size, 7);
  assert.equal(seen.names.size, 7);

  const kept = readFileSync(file, 'utf8');
  const [posted, writes] = [server.posted, seen.writes];
  const before = told.length;
  assert.ok(told.every(([what]) => what === 'added'));
  await setUpBusiness(plan, tell);
  assert.equal(server.posted, posted);
  assert.equal(seen.writes, writes);
  assert.equal(readFileSync(file, 'utf8'), kept);
  assert.ok(told.length > before);
  assert.ok(told.slice(before).every(([what]) => what === 'kept'));
}));

test('No password is ever told, and what the owner changed stays changed', () => withServer('hotel', async ({ server, seen, plan, told, tell }) => {
  await setUpBusiness(plan, tell);
  const secrets = [plan.password, ...seen.passwords.values()];
  assert.equal(secrets.length, 8);
  for (const secret of secrets) assert.ok(!told.some(([, text]) => text.includes(secret)));

  const [rate] = await server.store.list('roomRate');
  await server.store.update(rate.id, { ...rate.data, RoomOnly: 9999 });
  await setUpBusiness({ ...plan, rooms: `${plan.rooms}\n203,Deluxe,2\n`, business: { Name: 'Another name' } }, tell);
  assert.equal((await server.store.get(rate.id)).data.RoomOnly, 9999);
  assert.equal((await server.store.list('business'))[0].data.Name, 'Example Inn');
  assert.equal((await server.store.list('room')).length, 7);
  assert.equal((await server.store.list('roomRate')).length, 5);
}));

test('A run that stopped before the staff entry was made finishes that account next time', () => withServer('hotel', async ({ server, seen, plan, tell, fetch, file }) => {
  let broken = true;
  globalThis.fetch = (address, options) => (broken && /profile$/.test(address) ? Promise.resolve(new Response('{"title":"Busy"}', { status: 503 })) : fetch(address, options));
  await assert.rejects(setUpBusiness(plan, tell), stops(/503/));
  assert.equal((await server.store.list('staff')).length, 0);
  broken = false;
  await setUpBusiness(plan, tell);
  assert.equal((await server.store.list('staff')).length, 7);
  const [first, ...rest] = readFileSync(file, 'utf8').trim().split('\n').slice(1);
  assert.equal(rest.length, 6);
  const liza = server.users.find((user) => user.name === 'liza@staff.invalid');
  assert.equal(first, `liza,${seen.passwords.get(liza.id)}`);
}));

test('Somebody who left is locked out with one command, and only the staff list of a server that has the fields says so', () => withServer('hotel', async ({ server, seen, plan, tell }) => {
  await setUpBusiness(plan, tell);
  const carla = async () => (await server.store.list('staff')).find(({ data }) => data.SignIn === 'carla').data;
  assert.deepEqual([(await carla()).Role, seen.locked.size], ['Front desk', 0]);
  const told = await aboutOnePerson(plan, 'left', 'Carla');
  assert.equal(seen.locked.size, 1);
  assert.match(told.join(' '), /can no longer sign in as carla.*marked as having left/);
  assert.equal((await carla()).Inactive, true);
  assert.ok((await carla()).SignInLockedAt);
  await aboutOnePerson(plan, 'back', 'carla');
  assert.deepEqual([seen.locked.size, (await carla()).Inactive, (await carla()).SignInLockedAt], [0, false, undefined]);

  const staff = seen.types.find(({ name }) => name === 'staff');
  staff.fields = staff.fields.filter(({ name }) => name !== 'SignInLockedAt');
  assert.match((await aboutOnePerson(plan, 'left', 'carla')).join(' '), /can no longer sign in as carla.*older edition, so Setup, Staff cannot show this/);
  assert.deepEqual([seen.locked.size, (await carla()).Inactive], [1, false]);
  await assert.rejects(aboutOnePerson(plan, 'left', 'liza'), stops(/liza is the only owner who can sign in/));
  await assert.rejects(aboutOnePerson(plan, 'left', 'nobody'), stops(/Nobody signs in as nobody/));
}));

test('A server with another package is left alone, and a shop has no rooms', () => withServer('shop', async ({ seen, server, plan, tell }) => {
  const staff = 'Name,Position\nNena Bautista,Owner\n';
  await assert.rejects(setUpBusiness({ ...plan, staff, rooms: 'Code,Type\n101,Standard\n' }, tell), stops(/has no rooms/));
  seen.installed = 'something-else';
  await assert.rejects(setUpBusiness({ ...plan, staff }, tell), stops(/another package/));
  assert.equal(server.posted, 0);
  assert.equal(seen.writes, 0);
}));

test('A server with an older edition still gets its new people, and the package itself changes only when that is asked for', () => withServer('shop', async ({ seen, server, plan, told, tell }) => {
  const staff = 'Name,Position\nNena Bautista,Owner\n';
  Object.assign(seen, { installed: 'small-business-shop', state: 'other-version' });
  await setUpBusiness({ ...plan, staff, rooms: null }, tell);
  assert.equal((await server.store.list('staff')).length, 1);
  assert.equal(seen.writes, 0);
  assert.match(told.find(([what]) => what === 'differs')[1], /runs small-business-shop 0\.0\.9.*backup.*--upgrade/);
  await setUpBusiness({ ...plan, staff, rooms: null, upgrade: true }, tell);
  assert.deepEqual(seen.upgrade, { expectPlan: 't1', allowDestructive: false });
  assert.equal(seen.writes, 1);
}));

/** A server from before a shift could be closed only with its report, and before a drawer had a name. */
function olderShift(seen) {
  Object.assign(seen, { installed: 'small-business-shop', state: 'other-version' });
  const shift = seen.types.find((type) => type.name === 'shift');
  shift.fields = shift.fields.filter((field) => field.name !== 'Report');
  shift.lifecycle.transitions[0].requiredFields = shift.lifecycle.transitions[0].requiredFields.filter((field) => field !== 'Report');
  return { shift, before: structuredClone(shift.lifecycle) };
}
const upgraded = (plan) => ({ ...plan, staff: 'Name,Position\nNena Bautista,Owner\n', rooms: null, upgrade: true });

test('An upgrade changes the steps of a type first, after trying everything', () => withServer('shop', async ({ seen, plan, tell }) => {
  const { shift } = olderShift(seen);
  await setUpBusiness(upgraded(plan), tell);
  assert.deepEqual(seen.changes, ['try fields shift', 'save fields shift', 'save lifecycle shift']);
  assert.ok(shift.lifecycle.transitions[0].requiredFields.includes('Report'));
  assert.equal(seen.upgrade.expectPlan, 't1');
}));

test('An upgrade that entries stand in the way of stops before anything changes', () => withServer('shop', async ({ seen, plan, tell }) => {
  const { shift, before } = olderShift(seen);
  seen.blockers = [{ message: '3 entries are in the state Paused.' }];
  await assert.rejects(setUpBusiness(upgraded(plan), tell), (error) => error instanceof UpgradeStopped && /3 entries are in the state Paused.*Nothing was changed/.test(error.message));
  assert.deepEqual(seen.changes, ['try fields shift']);
  assert.deepEqual(shift.lifecycle, before);
  assert.equal(seen.writes, 0);
}));

test('An upgrade the server refuses at the end puts the steps back and says so', () => withServer('shop', async ({ seen, plan, tell }) => {
  const { before } = olderShift(seen);
  seen.refuseInstall = true;
  await assert.rejects(setUpBusiness(upgraded(plan), tell), (error) => error instanceof UpgradeStopped && /The formula is refused.*put back/.test(error.message));
  const shift = seen.types.find((type) => type.name === 'shift');
  assert.deepEqual(shift.lifecycle.transitions[0].requiredFields, before.transitions[0].requiredFields);
  assert.equal(seen.changes.filter((change) => change === 'save lifecycle shift').length, 2);
  assert.equal(seen.writes, 0);
}));

test('Entries from before a type had its own id get it, with the rules off only meanwhile', async () => {
  const lifecycle = { states: ['Posted', 'Voided'], initialState: 'Posted', transitions: [{ name: 'Void', from: 'Posted', to: 'Voided' }] };
  const rules = [{ name: 'written-once' }];
  const charge = { name: 'charge', displayName: 'Charge', version: 1, lifecycle, rules, fields: [{ name: 'Amount', type: 'money' }, { name: 'Twice', computed: {} }] };
  const entries = [['a', 'Posted'], ['b', 'Voided'], ['c', 'Posted']].map(([id, lifecycleState]) => ({ id, lifecycleState, version: 1, data: { Amount: 5, Twice: 10 } }));
  const calls = [];
  const answers = {
    '/api/content-types': () => ({ items: [structuredClone(charge)] }),
    '/api/contents': () => ({ items: structuredClone(entries), totalPages: 1 }),
    '/api/config/export': () => ({ version: 1, contentTypes: { charge: { rules: charge.rules } } }),
    '/api/config/apply': ({ document }) => { charge.rules = document.contentTypes.charge.rules; },
    '/api/config/packages/plan': () => ({ package: { hash: 'h' }, upgrade: { token: 't', items: [] } }),
  };
  const server = { call: async (method, path, body) => {
    const route = path.split('?')[0];
    if (method === 'PUT') assert.deepEqual(charge.rules, [], 'The rules are off while entries are written');
    if (method !== 'GET') calls.push([method, route, body]);
    return answers[route]?.(body);
  } };
  const next = { contentTypes: { charge: { lifecycle, rules, fields: [...charge.fields, { name: 'Key', type: 'string', isRequired: true }] } } };
  await upgradePackage(server, next, await server.call('POST', '/api/config/packages/plan', {}));
  const written = calls.filter(([method]) => method === 'PUT');
  assert.deepEqual(written.map(([, route, body]) => [route, body.data]), [['/api/contents/a', { Amount: 5, Key: 'a' }], ['/api/contents/c', { Amount: 5, Key: 'c' }]]);
  assert.deepEqual(charge.rules, rules);
  assert.match(calls.at(-1)[1], /install$/);
});

test('A mistake in a file names its line', () => {
  assert.throws(() => readRooms('Code,Floor\n101,1'), stops(/no column Type/));
  assert.throws(() => readRooms('Code,Type\n101,Standard\n101,Twin'), stops(/Line 3 repeats the Code of line 2/));
  assert.throws(() => readRooms('Code,Type,Price\n101,Standard,1500\n102,Standard,1600'), stops(/Line 3: Price .* differs/));
  assert.throws(() => readRooms('Code,Type,Price\n101,Standard,a lot'), stops(/Line 2: Price is 'a lot'/));
  assert.throws(() => readStaff('Name,Position\nAna Cruz,Manager', ROLES), stops(/Line 2: 'Manager' is not a position/));
  assert.throws(() => readStaff('Name,Position,SignIn\nAna Cruz,Cashier,ana\nBen Lim,Cashier,ANA', ROLES), stops(/Line 3 repeats the SignIn/));
  assert.equal(readRooms('Code,Type,Price\n101,Standard,"1,500.50"').types[0].Price, 1500.5);
});

test('The passwords file is readable by its owner only, and is refused inside the repository, also through a link', () => {
  const folder = mkdtempSync(join(tmpdir(), 'suite-passwords-'));
  try {
    const path = join(folder, 'new', 'passwords.csv');
    const passwords = new PasswordFile(path);
    assert.equal(existsSync(path), false);
    const made = passwords.for('ana');
    assert.equal(passwords.for('ana'), made);
    assert.equal(statSync(path).mode & 0o777, 0o600);
    assert.equal(new PasswordFile(path).for('ana'), made);
    assert.notEqual(passwords.for('ana', { fresh: true }), made);

    const inside = fileURLToPath(new URL('../deploy/', import.meta.url));
    assert.throws(() => new PasswordFile(join(inside, 'made', 'p.csv')), stops(/outside this repository/));
    symlinkSync(inside, join(folder, 'link'));
    assert.throws(() => new PasswordFile(join(folder, 'link', 'p.csv')), stops(/outside this repository/));
  } finally {
    rmSync(folder, { recursive: true });
  }
});

test('A made password is long, different every time and has no letters that look alike', () => {
  const made = Array.from({ length: 200 }, makePassword);
  assert.equal(new Set(made).size, 200);
  assert.ok(made.every((password) => /^[A-Z][a-z]{4}-[a-z]{5}-\d{4}-[a-z]{4}$/.test(password) && !/[ilo01IO]/.test(password)));
});

test('The settings for the server are those of the types the package has', () => {
  const [hotel, shop] = [lifecycleSettings(packageOf('hotel')), lifecycleSettings(packageOf('shop'))];
  assert.ok(hotel.length > shop.length && shop.length > 0);
  assert.ok(hotel.includes('Lifecycle__AllowSelfTransition__booking__CheckIn=true'));
  assert.ok(!shop.some((line) => line.includes('__booking__')));
});
