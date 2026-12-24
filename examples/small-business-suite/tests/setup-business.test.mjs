import test from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, readFileSync, rmSync, statSync, symlinkSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { PasswordFile, SetupError, lifecycleSettings, makePassword, readRooms, readStaff, setUpBusiness } from '../tools/setup-business.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';

const read = (path) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8');
const packageOf = (kind) => JSON.parse(read(`package/dist/${kind}.json`));
const ROLES = Object.keys(packageOf('hotel').roles);
const stops = (message) => (error) => error instanceof SetupError && message.test(error.message);

/** The routes only the administrator uses, in front of the server the other tests know. */
function fakeServer(kind) {
  const admin = { id: '99999999-9999-4999-8999-999999999999', name: 'admin', roles: ['Owner'] };
  const packageDocument = packageOf(kind);
  const server = new FakeServer(packageDocument, { users: [admin], selfTransitions: {} });
  const seen = { installed: null, members: new Map(), passwords: new Map(), names: new Map(), writes: 0 };
  const json = (body, status = 200) => new Response(JSON.stringify(body), { status });
  const routes = {
    'POST /api/config/packages/plan': ({ document }) => json({ package: { hash: 'h1', state: seen.installed === null ? 'none' : seen.installed === document.package.name ? 'same' : 'other-package' } }),
    'POST /api/config/packages/install': ({ document, expectHash }) => { assert.equal(expectHash, 'h1'); seen.installed = document.package.name; seen.writes++; return json({}); },
    'GET /api/tenants/members/roles': () => json({ items: Object.keys(packageDocument.roles).map((name) => ({ id: `role-${name}`, name })) }),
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

test('A server with another package is left alone, and a shop has no rooms', () => withServer('shop', async ({ seen, server, plan, tell }) => {
  const staff = 'Name,Position\nNena Bautista,Owner\n';
  await assert.rejects(setUpBusiness({ ...plan, staff, rooms: 'Code,Type\n101,Standard\n' }, tell), stops(/has no rooms/));
  seen.installed = 'something-else';
  await assert.rejects(setUpBusiness({ ...plan, staff }, tell), stops(/another package/));
  assert.equal(server.posted, 0);
  assert.equal(seen.writes, 0);
}));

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
