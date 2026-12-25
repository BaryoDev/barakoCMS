import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { ApiStore } from '../web/engine/api-store.mjs';
import { MemoryPersistence, StoreError } from '../web/engine/local-store.mjs';
import { OfflineStore } from '../web/engine/offline-store.mjs';
import { run } from '../web/engine/run.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';

const fixture = (name) => JSON.parse(readFileSync(new URL(`./fixtures/${name}.json`, import.meta.url), 'utf8'));
const packageDocument = fixture('mini-package');
const selfTransitions = fixture('mini-self-transitions');
const owner = { id: '11111111-1111-4111-8111-111111111111', name: 'olivia', roles: ['Owner'] };
const clerk = { id: '22222222-2222-4222-8222-222222222222', name: 'carlo', roles: ['Clerk'] };

const id = () => crypto.randomUUID();
const make = (contentType, entryId, data) => ({ op: 'create', contentType, id: entryId, data });
const move = (entryId, transition, data) => ({ op: 'transition', id: entryId, transition, data });
const charge = (shift, more = {}) => make('charge', id(), { Shift: shift, What: 'Meal', Qty: 2, Price: 56, VatRate: 0.12, ...more });
const account = (Code, entryId = id()) => make('account', entryId, { Code, Name: `Account ${Code}` });
const refusedWith = (status, message) => (error) => error instanceof StoreError && error.status === status && message.test(error.message);

/** A device: the same persistence opened again is the same device after a restart. */
async function open(server, { persistence = new MemoryPersistence(), user = owner, fetch = server.fetch } = {}) {
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument, fetch });
  const down = server.down;
  server.down = false;
  await api.login(user.name, 'secret');
  server.down = down;
  // Tests send by calling sync themselves, so no timer may fire on its own.
  const store = new OfflineStore(api, { packageDocument, persistence, selfTransitions, schedule: () => 0 });
  return { api, store, persistence };
}

const start = (options) => {
  const server = new FakeServer(packageDocument, { users: [owner, clerk], selfTransitions });
  return open(server, options).then((device) => ({ server, ...device }));
};

/** An open shift on the server and on the device, then no connection. */
async function sellingOffline() {
  const device = await start();
  const shift = id();
  await device.store.batch([make('shift', shift, { Drawer: 'Front', OpeningCash: 500 })]);
  await device.store.list('shift');
  device.server.down = true;
  await device.store.list('charge');
  assert.equal(device.store.status.online, false);
  return { ...device, shift };
}

test('With a connection a batch goes straight to the server and the answer is the server\'s', async () => {
  const { server, store } = await start();
  const answer = await store.batch([account('1000')]);
  assert.equal(answer.queued, undefined);
  assert.equal(server.posted, 1);
  assert.equal(store.queue().length, 0);
  assert.equal((await store.list('account')).length, 1);
});

test('With a connection a refusal is thrown to the caller and nothing stays in the queue', async () => {
  const { store } = await start();
  await store.batch([account('1000')]);
  await assert.rejects(store.batch([account('1001'), account('1000')]), (error) => refusedWith(409, /OneCode/)(error) && error.step === 1);
  assert.equal(store.queue().length, 0);
  assert.equal((await store.list('account')).length, 1);
});

test('Without a connection a batch is checked, shown at once as pending, and sent later under its own key', async () => {
  const { server, store, shift } = await sellingOffline();
  const sale = charge(shift);
  const answer = await store.batch([sale], { key: 'sale-1' });
  assert.equal(answer.queued, true);
  assert.equal(answer.steps[0].state, 'Posted');

  const shown = await store.list('charge');
  assert.equal(shown.length, 1);
  assert.equal(shown.fromDevice, true);
  assert.equal(shown[0].pending, true);
  assert.equal(shown[0].data.Due, 112);
  assert.equal(shown[0].data.Vat, 12);

  server.down = false;
  await store.sync();
  assert.equal(store.queue().length, 0);
  assert.equal(server.bodies.at(-1)[0], 'sale-1');
  const sent = await store.list('charge');
  assert.equal(sent.length, 1);
  assert.equal(sent.fromDevice, false);
  assert.equal(sent[0].pending, undefined);
});

test('Without a connection a batch the rules refuse is thrown and never queued', async () => {
  const { store, shift } = await sellingOffline();
  await assert.rejects(store.batch([charge(shift, { Qty: 'two' })]), refusedWith(400, /Qty/));
  await assert.rejects(store.batch([charge(id())]), refusedWith(422, /shift is closed/));
  assert.equal(store.queue().length, 0);
  assert.equal((await store.list('charge')).length, 0);
});

test('An entry made without a connection has no number until the server gives it one', async () => {
  const { server, store } = await sellingOffline();
  const paid = id();
  await store.batch([make('payment', paid, { Kind: 'Payment', Folio: 'F1', Amount: 100, Method: 'Cash' })]);
  assert.equal((await store.get(paid)).data.Number, undefined);
  server.down = false;
  await store.sync();
  assert.match((await store.get(paid)).data.Number, /^PAY-\d{4}-\d{2}-00001$/);
});

test('A sale whose answer is lost after the server kept it is posted once', async () => {
  const { server, store, shift } = await sellingOffline();
  server.down = false;
  await store.sync();
  server.cut = 'after';
  const answer = await store.batch([charge(shift)]);
  assert.equal(answer.queued, true);
  assert.equal(store.queue().length, 1);
  const posted = server.posted;
  await store.sync();
  assert.equal(server.posted, posted);
  assert.equal(store.queue().length, 0);
  server.store.user = owner;
  assert.equal((await server.store.list('charge')).length, 1);
});

test('A sale whose request never arrives is sent again and posted once', async () => {
  const { server, store } = await start();
  server.cut = 'before';
  assert.equal((await store.batch([account('1000')])).queued, true);
  await store.sync();
  assert.equal(server.posted, 1);
  assert.equal(store.queue().length, 0);
});

test('A crash after the server kept a sale and before this device noted it posts nothing twice', async () => {
  const { server, store, persistence, shift } = await sellingOffline();
  await store.batch([charge(shift)], { key: 'crash' });
  await store.batch([charge(shift)], { key: 'after' });
  server.down = false;

  // The device dies the moment the server has answered: nothing it writes from here on is kept.
  const commit = persistence.commit.bind(persistence);
  let dead = false;
  persistence.commit = (change) => (dead || change.remove?.length > 0 ? new Promise(() => { dead = true; }) : commit(change));
  store.sync();
  while (!dead) await new Promise((resolve) => setImmediate(resolve));
  store.close();
  persistence.commit = commit;

  const again = await open(server, { persistence });
  const queue = (await again.store.list('charge'), again.store.queue());
  assert.deepEqual(queue.map((item) => item.key), ['crash', 'after']);
  await again.store.sync();
  assert.equal(again.store.queue().length, 0);
  const sold = await again.store.list('charge');
  assert.equal(sold.length, 2);
  assert.equal(server.bodies.filter(([key]) => key === 'crash').length, 2);
});

test('A tab closed while a batch with a connection was on its way sends it again when it opens', async () => {
  const { server, persistence, store } = await start();
  const answered = server.fetch;
  let arrived;
  const onItsWay = new Promise((resolve) => { arrived = resolve; });
  server.fetch = answered;
  const slow = await open(server, { persistence: persistence, fetch: async (url, options) => {
    const response = await answered(url, options);
    if (!url.endsWith('/batch')) return response;
    arrived();
    return new Promise(() => {});
  } });
  store.close();
  slow.store.batch([account('1000')], { key: 'closing' });
  await onItsWay;
  slow.store.close();

  const again = await open(server, { persistence });
  await again.store.sync();
  assert.equal(server.posted, 1);
  assert.deepEqual(server.bodies.map(([key]) => key), ['closing', 'closing']);
  assert.equal(again.store.queue().length, 0);
  assert.equal((await again.store.list('account')).length, 1);
});

test('Two hundred sales made without a connection all arrive once, in order, after a restart in the middle', async () => {
  const { server, store, persistence, shift } = await sellingOffline();
  const keys = [];
  for (let sale = 1; sale <= 200; sale++) {
    const key = `sale-${sale}`;
    keys.push(key);
    await store.batch([charge(shift, { What: `Item ${sale}` }), make('payment', id(), { Kind: 'Payment', Folio: `F${sale}`, Amount: 112, Method: 'Cash', Seq: 1 })], { key });
  }
  assert.equal(store.queue().length, 200);
  assert.equal((await store.list('payment')).length, 200);

  server.down = false;
  const fetch = server.fetch;
  let left = 80;
  const failing = (url, options) => {
    if (url.endsWith('/batch') && left-- <= 0) server.down = true;
    return fetch(url, options);
  };
  store.close();
  const first = await open(server, { persistence, fetch: failing });
  await first.store.sync();
  assert.equal(first.store.queue().length, 120);
  assert.equal((await first.store.list('payment')).length, 200);
  first.store.close();

  server.down = false;
  const second = await open(server, { persistence });
  await second.store.sync();
  assert.equal(second.store.queue().length, 0);
  const payments = await second.store.list('payment');
  assert.equal(payments.length, 200);
  assert.equal(payments.fromDevice, false);
  assert.equal(new Set(payments.map((entry) => entry.data.Number)).size, 200);
  assert.deepEqual(payments.filter(({ data }) => Number(data.Number.slice(-5)) !== Number(data.Folio.slice(1))), []);
  assert.deepEqual([...new Set(server.bodies.map(([key]) => key))].slice(-200), keys);
});

test('A conflict in the middle stays visible, what builds on it waits, and the rest goes through', async () => {
  const { server, store } = await start();
  const [room, other] = [id(), id()];
  await store.batch([make('room', room, { Code: '101', Rate: 1000 }), make('room', other, { Code: '102', Rate: 1000 })]);
  await store.list('room');
  await store.list('roomNight');
  server.down = true;
  await store.list('roomNight');

  const night = id();
  await store.batch([make('roomNight', id(), { Room: other, Night: '2026-12-24', Guest: 'Ana' })], { key: 'first' });
  await store.batch([make('roomNight', night, { Room: room, Night: '2026-12-24', Guest: 'Ben' })], { key: 'clash' });
  await store.batch([move(night, 'Release')], { key: 'builds on the clash' });
  await store.batch([make('roomNight', id(), { Room: other, Night: '2026-12-25', Guest: 'Carla' })], { key: 'last' });

  // Another desk sold the room meanwhile.
  server.store.user = owner;
  const sold = id();
  await server.store.batch([make('roomNight', sold, { Room: room, Night: '2026-12-24', Guest: 'Dina' })]);
  server.down = false;
  await store.sync();

  const queue = store.queue();
  assert.deepEqual(queue.map(({ key, status, waitsFor }) => [key, status, waitsFor]), [['clash', 'conflict', null], ['builds on the clash', 'blocked', 'clash']]);
  assert.equal(queue[0].httpStatus, 409);
  assert.match(queue[0].message, /OneGuestPerRoomNight/);
  const guests = (await store.list('roomNight')).map((entry) => entry.data.Guest).sort();
  assert.deepEqual(guests, ['Ana', 'Carla', 'Dina']);

  await server.store.batch([move(sold, 'Release')]);
  await store.retry('clash');
  assert.equal(store.queue().length, 0);
  assert.equal((await store.get(night)).state, 'Released');
});

test('A conflict survives a restart, and a discarded one is kept with who gave it up and why', async () => {
  const { server, store, persistence } = await start();
  await store.list('account');
  server.down = true;
  await store.list('account');
  await store.batch([account('1000')], { key: 'mine' });
  server.store.user = clerk;
  server.store.user = owner;
  await server.store.batch([account('1000')]);
  server.down = false;
  await store.sync();
  store.close();

  const again = await open(server, { persistence });
  await again.store.list('account');
  assert.equal(again.store.queue().length, 1);
  assert.equal(again.store.queue()[0].status, 'conflict');
  await again.store.discard('mine', 'The other desk made it');
  assert.equal(again.store.queue().length, 0);

  const third = await open(server, { persistence });
  await third.store.list('account');
  const history = third.store.history();
  assert.equal(history.length, 1);
  assert.equal(history[0].note, 'The other desk made it');
  assert.equal(history[0].discardedBy.id, owner.id);
  assert.equal(history[0].steps[0].data.Code, '1000');
  assert.match(history[0].reason.message, /OneCode/);
});

test('A shift is not closed while a sale that counts on it is refused', async () => {
  const { server, store, shift } = await sellingOffline();
  await store.batch([charge(shift), account('1000')], { key: 'sale' });
  await store.batch([move(shift, 'Close', { CountedCash: 500 })], { key: 'close' });
  server.store.user = owner;
  await server.store.batch([account('1000')]);
  server.down = false;
  await store.sync();
  assert.deepEqual(store.queue().map(({ key, status }) => [key, status]), [['sale', 'conflict'], ['close', 'blocked']]);
  assert.equal((await store.get(shift)).state, 'Open');
});

test('A batch the server had kept is recognised after its key has expired', async () => {
  const { server, store } = await start();
  const made = id();
  server.cut = 'after';
  await store.batch([account('1000', made)], { key: 'old' });
  const records = await server.store.exportAll();
  await server.store.importAll({ ...records, records: records.records.filter(([key]) => !key.startsWith('answer:')) });
  await store.sync();
  assert.equal(store.queue().length, 0);
  assert.equal(server.posted, 1);
  assert.equal((await store.list('account')).length, 1);
});

test('The same key with the same steps answers again, and with other steps is refused', async () => {
  const { store, shift } = await sellingOffline();
  const steps = [charge(shift)];
  await store.batch(steps, { key: 'one' });
  assert.equal((await store.batch(steps, { key: 'one' })).queued, true);
  assert.equal(store.queue().length, 1);
  await assert.rejects(store.batch([charge(shift)], { key: 'one' }), refusedWith(422, /Idempotency-Key/));
});

test('A batch of one person is not sent in the name of another', async () => {
  const { server, store, persistence, shift } = await sellingOffline();
  await store.batch([charge(shift)], { key: 'olivia' });
  store.close();
  server.down = false;
  const other = await open(server, { persistence, user: clerk });
  await other.store.sync();
  assert.equal(other.store.queue().length, 1);
  assert.equal(other.store.queue()[0].user.name, 'olivia');
  other.store.close();
  const back = await open(server, { persistence });
  await back.store.sync();
  assert.equal(back.store.queue().length, 0);
});

test('Master data is updated with a connection and refused without one', async () => {
  const { server, store } = await start();
  const room = id();
  await store.batch([make('room', room, { Code: '101', Rate: 1000 })]);
  const changed = await store.update(room, { Code: '101', Rate: 2000 });
  assert.equal(changed.data.RateWithTax, 2240);
  server.down = true;
  await assert.rejects(store.update(room, { Code: '101', Rate: 3000 }), (error) => refusedWith(0, /^This needs a connection\.$/)(error) && error.offline);
  assert.equal((await store.get(room)).data.Rate, 2000);
});

test('A list read before stays readable without a connection, and an entry never read is refused, not reported missing', async () => {
  const { server, store } = await start();
  await store.batch([account('1000')]);
  await store.list('account');
  server.store.user = owner;
  const unseen = id();
  await server.store.batch([account('1001', unseen)]);
  server.down = true;
  const kept = await store.list('account', { where: { Code: '1000' } });
  assert.equal(kept.length, 1);
  assert.equal(kept.fromDevice, true);
  await assert.rejects(store.get(unseen), refusedWith(0, /not on this device/));
});

test('An entry another desk moved on leaves the lists it no longer belongs to', async () => {
  const { server, store } = await start();
  const shift = id();
  await store.batch([make('shift', shift, { Drawer: 'Front', OpeningCash: 0 })]);
  assert.equal((await store.list('shift', { state: 'Open' })).length, 1);
  server.store.user = owner;
  await server.store.batch([move(shift, 'Close', { CountedCash: 0 })]);
  assert.equal((await store.list('shift', { state: 'Open' })).length, 0);
  server.down = true;
  assert.equal((await store.list('shift', { state: 'Open' })).length, 0);
});

test('An entry that was changed until it no longer fits what was asked for leaves the list, whatever the filter', async () => {
  const cheap = { Rate: { gte: 500, lte: 1500 } };
  for (const where of [cheap, { Code: { contains: '10' }, ...cheap }, { Rate: 1000 }, { rate: { lt: 1500 } }]) {
    const { server, store } = await start();
    const [stays, leaves] = [id(), id()];
    await store.batch([make('room', stays, { Code: '101', Rate: 1000 }), make('room', leaves, { Code: '102', Rate: 1000 })]);
    assert.equal((await store.list('room', { where })).length, 2);
    server.store.user = owner;
    await server.store.update(leaves, { Code: '102', Rate: 2000 });
    assert.deepEqual((await store.list('room', { where })).map((entry) => entry.id), [stays], JSON.stringify(where));
    server.down = true;
    assert.deepEqual((await store.list('room', { where })).map((entry) => entry.id), [stays], JSON.stringify(where));
  }
});

test('A device that cannot write refuses the sale and shows nothing of it', async () => {
  const { store, persistence, shift } = await sellingOffline();
  persistence.commit = async () => { throw new Error('The disk is full.'); };
  await assert.rejects(store.batch([charge(shift)]), refusedWith(500, /Nothing was saved.*disk is full/));
  assert.equal(store.queue().length, 0);
  assert.equal((await store.list('charge')).length, 0);
});

test('An expired session is renewed once and the request goes through', async () => {
  const { server, api, store } = await start();
  server.expired.add(api.session.token);
  const [first, second] = await Promise.all([api.list('account'), api.list('room')]);
  assert.equal(first.length + second.length, 0);
  assert.equal(server.requests.filter((request) => request.endsWith('/refresh')).length, 1);
  await store.batch([account('1000')]);
  assert.equal(server.posted, 1);
});

test('A queue waits for its person to sign in again and is not lost', async () => {
  const { server, api, store } = await start();
  api.resume({ ...api.session, refreshToken: null });
  server.expired.add(api.session.token);
  assert.equal((await store.batch([account('1000')])).queued, true);
  assert.equal(store.status.needsSignIn, true);
  assert.equal(store.queue().length, 1);
  await api.login('olivia', 'secret');
  await store.sync();
  assert.equal(server.posted, 1);
  assert.equal(store.queue().length, 0);
});

test('A device keeps the records of one tenant', async () => {
  const { server, persistence, store } = await start();
  await store.list('account');
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument, fetch: server.fetch, tenant: 'other' });
  await api.login('olivia', 'secret');
  await assert.rejects(new OfflineStore(api, { packageDocument, persistence }).list('account'), refusedWith(409, /keeps the records of 'default'/));
});

test('A long list is read page by page, and one that is cut short says so', async () => {
  const { server, api } = await start();
  server.store.user = owner;
  for (let batch = 0; batch < 3; batch++) await server.store.batch(Array.from({ length: 90 }, (_, index) => account(`${batch}-${index}`)));
  const all = await api.list('account');
  assert.equal(all.length, 270);
  assert.equal(all.capped, false);
  assert.equal(new Set(all.map((entry) => entry.id)).size, 270);
  const some = await api.list('account', { limit: 120 });
  assert.equal(some.length, 120);
  assert.equal(some.capped, true);
  assert.equal(some.total, 270);
});

test('A command runs as one batch under its key, and one with nothing new to keep says so and sends nothing', async () => {
  const { server, store } = await start();
  const ctx = { id };
  const open = async (_, input) => ({ steps: [make('shift', id(), { Drawer: input.drawer, OpeningCash: 0 })], key: 'open-1', result: { drawer: input.drawer } });
  const done = await run(store, open, { drawer: 'Front' }, ctx);
  assert.deepEqual([done.key, done.result, done.queued, done.steps.length], ['open-1', { drawer: 'Front' }, false, 1]);
  assert.equal(server.bodies.at(-1)[0], 'open-1');
  assert.equal((await run(store, async () => ({ steps: [], result: 'posted' }), {}, ctx)).nothing, true);
  await assert.rejects(run(store, async () => ({}), {}, ctx), refusedWith(400, /nothing to save/));
});

test('A browser that refuses its timer to anybody but the page itself still gets it for the next try', async () => {
  const server = new FakeServer(packageDocument, { users: [owner], selfTransitions });
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument, fetch: server.fetch });
  await api.login(owner.name, 'secret');
  const real = globalThis.setTimeout;
  let asked = 0;
  globalThis.setTimeout = function setTimeout() {
    if (this !== undefined && this !== globalThis) throw new TypeError('Illegal invocation');
    asked++;
    return 0;
  };
  try {
    const store = new OfflineStore(api, { packageDocument, selfTransitions });
    server.down = true;
    const answer = await store.batch([account('1000')]);
    assert.equal(answer.queued, true);
    assert.equal(asked, 1);
    store.close();
  } finally {
    globalThis.setTimeout = real;
  }
});

test('Sending a long queue tells the screens to read again when it is done, not after every entry', async () => {
  const { server, store, shift } = await sellingOffline();
  const sales = Array.from({ length: 12 }, () => charge(shift));
  for (const sale of sales) await store.batch([sale]);
  await store.sync();
  const told = [];
  const waiting = [];
  store.on('change', (what) => told.push(what));
  store.on('queue', (status) => waiting.push(status.waiting));
  server.down = false;
  await store.sync();
  assert.equal(store.queue().length, 0);
  assert.ok(told.length >= 1 && told.length <= 2, `the screens were told ${told.length} times`);
  assert.deepEqual(new Set(told.flatMap((what) => what.ids)), new Set(sales.map((sale) => sale.id)));
  assert.deepEqual(waiting.filter((count, index) => count !== waiting[index - 1]), [12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0]);
});

test('An entry that names one this device never read is kept and sent, not refused as naming nothing', async () => {
  const { server, store } = await start();
  const [room, night] = [id(), id()];
  await store.batch([make('room', room, { Code: '101', Rate: 1000 })]);
  const away = await open(server);
  await away.store.list('roomNight');
  server.down = true;
  await away.store.list('roomNight');
  const answer = await away.store.batch([make('roomNight', night, { Room: room, Night: '2026-05-01' })]);
  assert.equal(answer.queued, true);
  server.down = false;
  await away.store.sync();
  assert.equal(away.store.queue().length, 0);
  assert.equal((await store.get(night)).data.Room, room);
  await assert.rejects(store.batch([make('roomNight', id(), { Room: id(), Night: '2026-05-02' })]), refusedWith(400, /does not exist/));
});

test('An answer that was on its way when the connection was lost does not count as being back', async () => {
  const { server } = await start();
  let letGo;
  const held = new Promise((resolve) => { letGo = resolve; });
  const { store } = await open(server, { fetch: async (url, options) => {
    const answer = await server.fetch(url, options);
    if (url.includes('contentType=account')) await held;
    return answer;
  } });
  const slow = store.list('account');
  await new Promise((resolve) => setImmediate(resolve));
  server.down = true;
  await store.list('charge');
  assert.equal(store.status.online, false);
  letGo();
  await slow;
  assert.equal(store.status.online, false);
  server.down = false;
  await store.sync();
  assert.equal(store.status.online, true);
});

const helper = { id: '33333333-3333-4333-8333-333333333333', name: 'hilda', roles: ['Clerk'] };
const boss = { id: '44444444-4444-4444-8444-444444444444', name: 'luis', roles: ['Supervisor', 'Owner'] };

/** A device of the shell: it is told who signed in, and knows who may handle the entries of others. */
async function sit(server, user, { persistence } = {}) {
  server.users.push(...[helper, boss].filter((one) => !server.users.includes(one)));
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument, fetch: server.fetch });
  await api.login(user.name, 'secret');
  const store = new OfflineStore(api, { packageDocument, persistence, selfTransitions, supervisors: ['Supervisor'], personal: ['room.Note'], needed: ['room.Code'], schedule: () => 0 });
  await store.belongTo(user.id);
  return { api, store, persistence };
}

const recordsOf = async (persistence, kind) => (await persistence.load()).filter(([key]) => key.startsWith(`${kind}:`));

test('Signing out removes everything that was read, and keeps only what waits, without the personal details', async () => {
  const persistence = new MemoryPersistence();
  const server = new FakeServer(packageDocument, { users: [owner, clerk], selfTransitions });
  const { api, store } = await sit(server, owner, { persistence });
  const shift = id();
  await store.batch([make('shift', shift, { Drawer: 'Front', OpeningCash: 500 })]);
  await store.list('shift');
  assert.notEqual((await recordsOf(persistence, 'cache')).length, 0);
  server.down = true;
  await store.list('shift');
  await store.batch([make('room', id(), { Code: '101', Rate: 1000, Note: 'Tried' })], { key: 'first' });
  const room = id();
  await store.batch([make('room', room, { Code: '102', Rate: 1000, Note: 'ID N-1234567' })], { key: 'second' });
  assert.match(JSON.stringify(await persistence.load()), /N-1234567/);
  await store.belongTo(null);
  api.logout();
  assert.equal((await recordsOf(persistence, 'cache')).length, 0);
  const waiting = await recordsOf(persistence, 'queue');
  assert.equal(waiting.length, 2);
  // What was tried once may be on the server, so it is sent again as it was.
  assert.match(waiting[0][1].body, /Tried/);
  assert.doesNotMatch(JSON.stringify(await persistence.load()), /N-1234567/);
  store.close();
  server.down = false;
  const back = await sit(server, owner, { persistence });
  await back.store.sync();
  assert.equal(back.store.queue().length, 0);
  assert.deepEqual((await server.store.get(room)).data.Note ?? null, null);
});

test('A list that was on its way at the sign-out is not kept', async () => {
  const persistence = new MemoryPersistence();
  const server = new FakeServer(packageDocument, { users: [owner, clerk], selfTransitions });
  server.store.user = owner;
  await server.store.batch([account('1000')]);
  const { store } = await sit(server, owner, { persistence });
  const reading = store.list('account');
  await store.belongTo(null);
  await reading;
  assert.equal((await recordsOf(persistence, 'cache')).length, 0);
});

test('The next person learns that entries wait and whose they are, and nothing else', async () => {
  const persistence = new MemoryPersistence();
  const server = new FakeServer(packageDocument, { users: [owner, clerk], selfTransitions });
  const first = await sit(server, clerk, { persistence });
  const shift = id();
  await first.store.batch([make('shift', shift, { Drawer: 'Front', OpeningCash: 500 })]);
  await first.store.list('shift');
  server.down = true;
  await first.store.list('shift');
  await first.store.batch([charge(shift)], { key: 'sale' });
  await first.store.belongTo(null);
  first.store.close();

  server.down = false;
  const next = await sit(server, helper, { persistence });
  await next.store.sync();
  const [item, ...more] = next.store.queue();
  assert.equal(more.length, 0);
  assert.deepEqual([item.user.name, item.status, item.steps, item.message], ['carlo', 'other', [], null]);
  assert.deepEqual([next.store.status.waiting, next.store.status.conflicts, next.store.status.others], [0, 0, 1]);
  assert.equal((await next.store.list('charge')).length, 0);
  assert.equal((await next.store.batch([make('shift', id(), { Drawer: 'Back', OpeningCash: 1 })])).queued, undefined);
  next.store.close();

  const back = await sit(server, clerk, { persistence });
  await back.store.sync();
  assert.equal(back.store.queue().length, 0);
  assert.equal((await back.store.list('charge')).length, 1);
});

/** A sale that waits on a device while its shift is closed at the server. */
async function shiftClosedElsewhere() {
  const persistence = new MemoryPersistence();
  const server = new FakeServer(packageDocument, { users: [owner, clerk], selfTransitions });
  const device = await sit(server, clerk, { persistence });
  const [closed, open] = [id(), id()];
  await device.store.batch([make('shift', closed, { Drawer: 'Front', OpeningCash: 500 })]);
  await device.store.batch([make('shift', open, { Drawer: 'Back', OpeningCash: 500 })]);
  await device.store.list('shift');
  server.down = true;
  await device.store.list('shift');
  const sale = charge(closed);
  await device.store.batch([sale], { key: 'sale' });
  server.down = false;
  server.store.user = owner;
  await server.store.batch([move(closed, 'Close', { CountedCash: 500 })]);
  await device.store.sync();
  return { server, persistence, ...device, closed, open, sale };
}

test('A sale whose shift was closed elsewhere is entered again into an open one, under its own id', async () => {
  const { server, store, open, sale } = await shiftClosedElsewhere();
  assert.deepEqual(store.queue().map((item) => item.status), ['conflict']);
  await store.revise('sale', (steps) => steps.map((step) => ({ ...step, data: { ...step.data, Shift: open } })));
  assert.equal(store.queue().length, 0);
  const kept = await server.store.get(sale.id);
  assert.equal(kept.data.Shift, open);
  assert.equal(server.bodies.filter(([, body]) => body.includes(sale.id)).length, 2);
  assert.notEqual(server.bodies.at(-1)[0], 'sale');
});

test('Only the person who made an entry, or a supervisor, may drop it or enter it again', async () => {
  const { server, store, persistence, open, sale } = await shiftClosedElsewhere();
  await store.belongTo(null);
  store.close();
  const [{ key }] = store.queue();
  const other = await sit(server, helper, { persistence });
  await assert.rejects(other.store.discard(key, 'not mine'), refusedWith(403, /Only carlo or a supervisor/));
  await assert.rejects(other.store.revise(key, (steps) => steps), refusedWith(403, /Only carlo or a supervisor/));
  await assert.rejects(other.store.retry(key), refusedWith(403, /Only carlo or a supervisor/));
  assert.equal(other.store.queue().length, 1);
  await other.store.belongTo(null);
  other.store.close();
  const above = await sit(server, boss, { persistence });
  assert.equal(above.store.queue()[0].status, 'conflict');
  await above.store.revise(key, (steps) => steps.map((step) => ({ ...step, data: { ...step.data, Shift: open } })));
  assert.equal(above.store.queue().length, 0);
  assert.equal((await server.store.get(sale.id)).data.Shift, open);
});

test('What the rules need waits with an entry, and is not kept when that entry is taken out', async () => {
  const persistence = new MemoryPersistence();
  const server = new FakeServer(packageDocument, { users: [owner, clerk], selfTransitions });
  const { store } = await sit(server, owner, { persistence });
  server.down = true;
  await store.list('room');
  await server.store.batch([make('room', id(), { Code: 'N-7654321', Rate: 1000 })]);
  await store.batch([make('room', id(), { Code: 'N-7654321', Rate: 900 })]);
  await store.belongTo(null);
  await store.belongTo(owner.id);
  assert.match(JSON.stringify(await recordsOf(persistence, 'queue')), /N-7654321/);
  server.down = false;
  await store.sync();
  const [refused] = store.queue();
  assert.equal(refused.status, 'conflict');
  await store.discard(refused.key, 'Entered twice');
  const logs = await recordsOf(persistence, 'log');
  assert.equal(logs.length, 1);
  assert.equal(logs[0][1].steps[0].data.Rate, 900);
  assert.doesNotMatch(JSON.stringify(logs), /N-7654321/);
});

/** A device whose timer is turned by hand, and whose server has the same clock. */
async function slowly(persistence = new MemoryPersistence(), server = new FakeServer(packageDocument, { users: [owner, clerk], selfTransitions }), clock = { now: 0 }) {
  const waits = [];
  server.now = () => clock.now;
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument, fetch: server.fetch });
  await api.login('olivia', 'secret');
  let next = null;
  const store = new OfflineStore(api, { packageDocument, persistence, selfTransitions, schedule: (fn, ms) => { next = { fn, ms }; return 0; } });
  /** Lets the time go by until nothing is asked any more, or until the time given. */
  const pass = async (until) => {
    while (next && clock.now + next.ms <= until) {
      const { fn, ms } = next;
      next = null;
      clock.now += ms;
      waits.push(ms);
      fn();
      await store.sync();
    }
  };
  return { server, store, persistence, clock, waits, pass };
}
const MINUTE = 60_000;

test('A batch the server is still busy with is asked for again calmly for more than ten minutes, never as refused, and is saved once', async () => {
  const { server, store, clock, waits, pass } = await slowly();
  const room = id();
  server.stall = { kept: false, until: 11 * MINUTE };
  const answer = await store.batch([make('room', room, { Code: '101', Rate: 1000 })], { key: 'stuck' });
  assert.equal(answer.queued, true);
  assert.deepEqual([store.status.slow, store.status.waiting, store.status.conflicts], [true, 1, 0]);
  // Another question is answered at once, and still nobody may be told that this one is saved.
  await store.sync();
  server.fail = (method, path) => path.endsWith('/batch');
  await store.list('room');
  assert.equal(store.status.slow, true);
  server.fail = () => false;
  for (let minute = 1; minute <= 10; minute++) {
    await pass(minute * MINUTE);
    const [item] = store.queue();
    assert.deepEqual([item.status, item.tried, store.status.slow, store.status.conflicts], ['waiting', true, true, 0]);
    await assert.rejects(store.discard('stuck', 'mistake'), refusedWith(409, /not refused/));
  }
  assert.ok(waits.length > 15 && waits.length < 30, `${waits.length} tries in ten minutes`);
  await pass(12 * MINUTE);
  assert.ok(clock.now >= 11 * MINUTE);
  assert.deepEqual([store.queue().length, server.posted, store.status.slow], [0, 1, false]);
  assert.equal((await store.get(room)).data.Code, '101');
});

test('A batch the server kept before it fell silent is known to be there at once, with its number', async () => {
  const { server, store, clock, pass } = await slowly();
  const [shift, sale] = [id(), id()];
  await store.batch([make('shift', shift, { Drawer: 'Front', OpeningCash: 0 })]);
  server.stall = { kept: true, until: 10 * MINUTE };
  const step = make('charge', sale, { Shift: shift, What: 'Meal', Qty: 2, Price: 56, VatRate: 0.12 });
  assert.equal((await store.batch([step])).queued, true);
  await pass(MINUTE);
  assert.ok(clock.now < MINUTE);
  assert.equal(store.queue().length, 0);
  assert.equal(server.posted, 2);
  assert.equal((await store.list('charge')).length, 1);
});

test('What is entered behind a refused entry is in no list and no figure until that one is settled', async () => {
  const { server, store } = await start();
  const room = id();
  await store.batch([make('room', room, { Code: '101', Rate: 1000 })]);
  await store.list('roomNight');
  server.down = true;
  await store.list('roomNight');
  const night = id();
  await store.batch([make('roomNight', night, { Room: room, Night: '2026-12-24', Guest: 'Ben' })], { key: 'clash' });
  server.store.user = owner;
  await server.store.batch([make('roomNight', id(), { Room: room, Night: '2026-12-24', Guest: 'Dina' })]);
  server.down = false;
  await store.sync();

  const later = id();
  const answer = await store.batch([make('roomNight', later, { Room: room, Night: '2026-12-26', Guest: `Friend of ${night}` })], { key: 'behind it' });
  assert.equal(answer.queued, true);
  assert.deepEqual(store.queue().map(({ status }) => status), ['conflict', 'blocked']);
  assert.deepEqual((await store.list('roomNight')).map((entry) => entry.data.Guest), ['Dina']);
  await store.revise('clash', ([step]) => [{ ...step, data: { ...step.data, Night: '2026-12-25' } }]);
  assert.equal(store.queue().length, 0);
  assert.equal((await store.list('roomNight')).length, 3);
});

test('While one batch is stuck the others are saved, and what builds on it waits for it', async () => {
  const { server, store, pass } = await slowly();
  const shift = id();
  server.stall = { kept: false, until: 10 * MINUTE };
  await store.batch([make('shift', shift, { Drawer: 'Front', OpeningCash: 0 })]);
  await pass(10_000);
  assert.equal((await store.batch([make('room', id(), { Code: '102', Rate: 900 })])).queued, undefined);
  assert.equal((await store.batch([charge(shift)])).queued, true);
  await pass(5 * MINUTE);
  assert.deepEqual(store.queue().map((item) => item.status), ['waiting', 'blocked']);
  assert.equal((await store.list('charge')).length, 1);
  assert.equal(server.posted, 1);
  await pass(12 * MINUTE);
  assert.deepEqual([store.queue().length, server.posted], [0, 3]);
});

test('A stuck batch survives a reload and is still saved once', async () => {
  for (const kept of [true, false]) {
    const first = await slowly();
    first.server.stall = { kept, until: 10 * MINUTE };
    await first.store.batch([make('room', id(), { Code: '103', Rate: 900 })]);
    first.store.close();
    const again = await slowly(first.persistence, first.server, first.clock);
    await again.store.sync();
    if (!kept) assert.deepEqual(again.store.queue().map(({ status, tried }) => [status, tried]), [['waiting', true]]);
    await again.pass(12 * MINUTE);
    assert.deepEqual([again.store.queue().length, first.server.posted, again.store.status.conflicts], [0, 1, 0]);
    assert.equal((await again.store.list('room')).length, 1);
  }
});

test('When the server refuses a second try and does not say whether the first is there, nothing is called refused', async () => {
  const { server, store, pass } = await slowly();
  const room = id();
  server.stall = { kept: true, until: 0 };
  await store.batch([make('room', room, { Code: '104', Rate: 900 })]);
  let deaf = 3;
  server.fail = (method, path) => method === 'GET' && path.endsWith(room) && deaf-- > 0;
  await pass(5_000);
  assert.deepEqual([store.queue()[0].status, store.status.conflicts], ['waiting', 0]);
  await pass(5 * MINUTE);
  assert.ok(deaf <= 0);
  assert.deepEqual([store.queue().length, store.status.conflicts, server.posted], [0, 0, 1]);
});

test('A supervisor may send on what another person left unanswered, but not take it out', async () => {
  const persistence = new MemoryPersistence();
  const server = new FakeServer(packageDocument, { users: [owner, clerk], selfTransitions });
  const { store } = await sit(server, owner, { persistence });
  await store.list('room');
  server.stall = { kept: true, until: Infinity };
  await store.batch([make('room', id(), { Code: '105', Rate: 900 })], { key: 'left' });
  assert.equal(store.queue().length, 1);
  store.close();
  const other = await sit(server, boss, { persistence });
  await assert.rejects(other.store.discard('left', 'not needed'), refusedWith(409, /may have saved this one already/));
  await other.store.retry('left');
  assert.deepEqual([other.store.queue().length, server.posted], [0, 1]);
});
