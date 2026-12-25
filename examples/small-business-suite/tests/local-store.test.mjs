import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { ApiStore } from '../web/engine/api-store.mjs';
import { LocalStore, MemoryPersistence, StoreError } from '../web/engine/local-store.mjs';
import { UnsupportedPackage } from '../web/engine/package.mjs';
import { compare } from '../tools/compare-with-server.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';
import { sequence } from './fixtures/mini-sequence.mjs';

const fixture = (name) => JSON.parse(readFileSync(new URL(`./fixtures/${name}.json`, import.meta.url), 'utf8'));
const packageDocument = fixture('mini-package');
const selfTransitions = fixture('mini-self-transitions');
const owner = { id: '11111111-1111-4111-8111-111111111111', name: 'olivia', roles: ['Owner'] };
const clerk = { id: '22222222-2222-4222-8222-222222222222', name: 'carlo', roles: ['Clerk'] };

const id = () => crypto.randomUUID();
const make = (contentType, entryId, data) => ({ op: 'create', contentType, id: entryId, data });
const move = (entryId, transition, data) => ({ op: 'transition', id: entryId, transition, data });
const account = (Code, entryId = id()) => make('account', entryId, { Code, Name: `Account ${Code}` });
const payment = (Folio, Amount, more = {}) => make('payment', id(), { Kind: 'Payment', Folio, Amount, Method: 'Cash', ...more });
const open = (options = {}) => new LocalStore(packageDocument, { user: owner, selfTransitions, ...options });
const refusedWith = (status, message, step) => (error) => error instanceof StoreError && error.status === status && message.test(error.message) && (step === undefined || error.step === step);

test('A batch with one refused step keeps none of them, and says which step it was', async () => {
  const store = open();
  await store.batch([account('1000')]);
  await assert.rejects(store.batch([account('1001'), account('1002'), account('1000')]), refusedWith(409, /OneCode/, 2));
  assert.equal((await store.list('account')).length, 1);
  await store.batch([account('1001')]);
  assert.equal((await store.list('account')).length, 2);
});

test('A batch holds one to a hundred steps', async () => {
  const store = open();
  const many = (count) => Array.from({ length: count }, (_, index) => account(`${count}-${index}`));
  await assert.rejects(store.batch([]), refusedWith(400, /At least one step/));
  await assert.rejects(store.batch(many(101)), refusedWith(400, /at most 100/));
  assert.equal((await store.batch(many(100))).steps.length, 100);
});

test('Computed fields are worked out by the store, and a sent value is refused', async () => {
  const store = open();
  const room = id();
  await store.batch([make('room', room, { Code: '101', Rate: 1000 })]);
  assert.equal((await store.get(room)).data.RateWithTax, 1120);
  assert.equal(store.preview('room', { Code: '102', Rate: 99.99 }).RateWithTax, 111.99);
  await assert.rejects(store.batch([make('room', id(), { Code: '102', Rate: 1000, RateWithTax: 1 })]), refusedWith(400, /RateWithTax/, 0));
});

test('Unknown fields, missing fields, wrong types and unknown options are refused', async () => {
  const store = open();
  for (const [data, message] of [
    [{ Code: '1', Name: 'Cash', Colour: 'red' }, /Colour/], [{ Code: '1' }, /Name/], [{ Code: 5, Name: 'Cash' }, /Code/],
  ]) await assert.rejects(store.batch([make('account', id(), data)]), refusedWith(400, message, 0));
  await assert.rejects(store.batch([payment('F1', 10, { Kind: 'Gift' })]), refusedWith(400, /Kind/));
  await assert.rejects(store.batch([payment('F1', 0)]), refusedWith(400, /Amount/));
  await assert.rejects(store.batch([make('journey', id(), {})]), refusedWith(403, /./));
  assert.equal((await store.list('payment')).length, 0);
});

test('What a role may not do is refused, and what it may not read is left out', async () => {
  const store = open();
  const [ticket, room] = [id(), id()];
  await store.batch([make('ticket', ticket, { Title: 'Fix the tap' }), make('room', room, { Code: '101', Rate: 1000 })]);
  store.user = clerk;
  assert.equal(store.can('create', 'room'), false);
  assert.equal(store.can('create', 'payment'), true);
  assert.equal(store.can('transition', 'shift', 'Close'), true);
  await assert.rejects(store.batch([make('room', id(), { Code: '102', Rate: 1 })]), refusedWith(403, /./, 0));
  await assert.rejects(store.batch([payment('F1', 5, { Kind: 'Refund' })]), refusedWith(403, /./));
  await assert.rejects(store.get(ticket), refusedWith(403, /./));
  assert.equal((await store.list('ticket')).length, 0);
  assert.equal((await store.list('room')).length, 1);
});

test('The same key with the same steps answers again without saving, and with other steps is refused', async () => {
  const store = open();
  const steps = [account('1000')];
  const first = await store.batch(steps, { key: 'one' });
  const again = await store.batch(steps, { key: 'one' });
  assert.equal(again.replayed, true);
  assert.deepEqual(again.steps, first.steps);
  assert.equal((await store.list('account')).length, 1);
  await assert.rejects(store.batch([account('1001')], { key: 'one' }), refusedWith(422, /already used for a different request/));
});

test('A refused batch gives its key back, and another person may use the same key', async () => {
  const store = open();
  await store.batch([account('1000')]);
  await assert.rejects(store.batch([account('1000')], { key: 'one' }), refusedWith(409, /OneCode/));
  assert.equal((await store.batch([account('1001')], { key: 'one' })).replayed, undefined);
  store.user = clerk;
  assert.equal((await store.batch([payment('F1', 5)], { key: 'one' })).replayed, undefined);
});

test('A key is forgotten after a day, as on the server', async () => {
  let now = new Date('2026-12-24T01:00:00Z');
  const store = open({ clock: () => now });
  const steps = [account('1000')];
  await store.batch(steps, { key: 'one' });
  now = new Date('2026-12-25T00:59:00Z');
  assert.equal((await store.batch(steps, { key: 'one' })).replayed, true);
  now = new Date('2026-12-25T01:01:00Z');
  await assert.rejects(store.batch(steps, { key: 'one' }), refusedWith(409, /already in use/));
});

test('Numbers have no gaps after a refusal, and start again with the month in Manila', async () => {
  let now = new Date('2026-12-31T15:00:00Z');
  const store = open({ clock: () => now });
  const numbers = async () => (await store.list('payment')).map((entry) => entry.data.Number).reverse();
  await store.batch([payment('F1', 1), payment('F2', 1)]);
  await assert.rejects(store.batch([payment('F3', 1), payment('F4', -1)]), refusedWith(400, /Amount/, 1));
  await store.batch([payment('F3', 1, { Number: 'MINE' })]);
  now = new Date('2026-12-31T16:30:00Z');
  await store.batch([payment('F4', 1)]);
  assert.deepEqual(await numbers(), ['PAY-2026-12-00001', 'PAY-2026-12-00002', 'PAY-2026-12-00003', 'PAY-2027-01-00001']);
});

test('A room is held once a night, and is free again after a release', async () => {
  const store = open();
  const [room, first] = [id(), id()];
  const night = (entryId = id()) => make('roomNight', entryId, { Room: room, Night: '2026-12-24' });
  await store.batch([make('room', room, { Code: '101', Rate: 1000 }), night(first)]);
  await assert.rejects(store.batch([night()]), refusedWith(409, /OneGuestPerRoomNight.*while Held/));
  await store.batch([move(first, 'Release'), night()]);
  await assert.rejects(store.batch([move(first, 'HoldAgain')]), refusedWith(409, /OneGuestPerRoomNight/));
  assert.equal((await store.list('roomNight', { state: 'Held' })).length, 1);
});

test('A transition needs its fields, its state and a rule that lets it through', async () => {
  const store = open();
  const shift = id();
  await store.batch([make('shift', shift, { Drawer: 'Front', OpeningCash: 500 })]);
  await assert.rejects(store.batch([move(shift, 'Close')]), refusedWith(400, /Counted cash.*required/));
  await assert.rejects(store.batch([move(shift, 'Close', { CountedCash: 400 })]), refusedWith(422, /Say why 400 was counted and 500 was expected/));
  await store.batch([move(shift, 'Close', { CountedCash: 400, Note: 'Short on coins' })]);
  const closed = await store.get(shift);
  assert.equal(closed.state, 'Closed');
  assert.equal(closed.data.OverShort, -100);
  await assert.rejects(store.batch([move(shift, 'Close', { CountedCash: 500 })]), refusedWith(409, /moves Open to Closed, and this entry is Closed/));
  await assert.rejects(store.batch([move(id(), 'Close')]), refusedWith(404, /not found/));
});

test('A person moves their own entry only where the server is set to allow it', async () => {
  const strict = open({ selfTransitions: {} });
  const shift = id();
  await strict.batch([make('shift', shift, { Drawer: 'Front', OpeningCash: 0 })]);
  await assert.rejects(strict.batch([move(shift, 'Close', { CountedCash: 0 })]), refusedWith(403, /./));
  strict.user = clerk;
  await strict.batch([move(shift, 'Close', { CountedCash: 0 })]);
  assert.equal((await strict.get(shift)).state, 'Closed');
});

test('Later steps of a batch see the earlier ones', async () => {
  const store = open();
  const deposit = (Kind, Amount) => payment('F1', Amount, { Kind });
  await store.batch([deposit('Deposit', 100.1), deposit('DepositUse', 100)]);
  await assert.rejects(store.batch([deposit('DepositUse', 0.11)]), refusedWith(422, /Only 0\.1 of the deposit is left/));
  await store.batch([deposit('DepositUse', 0.1)]);
  assert.equal((await store.list('payment')).length, 3);
});

test('Master data is updated under the same checks, and a stale version is refused', async () => {
  const store = open();
  const [first, second] = [id(), id()];
  await store.batch([make('room', first, { Code: '101', Rate: 1000, Note: 'Sea view' }), make('room', second, { Code: '102', Rate: 1000 })]);
  const changed = await store.update(first, { Code: '101', Rate: 2000 });
  assert.equal(changed.data.RateWithTax, 2240);
  assert.equal(changed.data.Note, undefined);
  assert.equal(changed.version, 2);
  await assert.rejects(store.update(first, { Code: '102', Rate: 2000 }), refusedWith(409, /OneCode/));
  await assert.rejects(store.update(first, { Code: '101', Rate: -1 }), refusedWith(400, /Rate/));
  await assert.rejects(store.update(first, { Code: '101', Rate: 5 }, { version: 1 }), refusedWith(412, /modified by another user/));
  await assert.rejects(store.update(id(), { Code: '103', Rate: 5 }), refusedWith(404, /./));
  assert.equal((await store.get(first)).data.Rate, 2000);
  store.user = clerk;
  await assert.rejects(store.update(first, { Code: '101', Rate: 1 }), refusedWith(403, /./));
});

test('Money records are not updated in place, by anybody', async () => {
  const store = open();
  const paid = payment('F1', 100);
  await store.batch([paid]);
  assert.equal(store.can('update', 'payment'), false);
  for (const user of [owner, { ...owner, roles: ['SuperAdmin'] }]) {
    store.user = user;
    await assert.rejects(store.update(paid.id, { ...paid.data, Amount: 1 }), refusedWith(403, /not edited once saved/));
  }
  assert.equal((await store.get(paid.id)).data.Amount, 100);
});

test('What was saved is there after a restart, with its numbers, keys and newest first', async () => {
  const persistence = new MemoryPersistence();
  const store = open({ persistence });
  const steps = [payment('F1', 1), payment('F2', 1)];
  await store.batch(steps, { key: 'one' });
  const again = open({ persistence });
  assert.equal((await again.batch(steps, { key: 'one' })).replayed, true);
  await again.batch([payment('F3', 1)]);
  const kept = await again.list('payment');
  assert.deepEqual(kept.map((entry) => entry.data.Folio), ['F3', 'F2', 'F1']);
  assert.match(kept[0].data.Number, /-00003$/);
  await assert.rejects(again.batch([payment('F1', 1, { Seq: 1 }), payment('F1', 1, { Seq: 1 })]), refusedWith(409, /OnePlaceInTheBill/, 1));
});

test('Entries of one moment come in the order they were made, also after a restart that reads them by their ids', async () => {
  const persistence = new MemoryPersistence();
  const store = open({ persistence });
  const codes = Array.from({ length: 40 }, (_, index) => String(1000 + index));
  await store.batch(codes.map((code) => account(code)));
  const load = persistence.load.bind(persistence);
  persistence.load = async () => (await load()).sort(([a], [b]) => (a < b ? -1 : 1));
  const listed = async (from) => (await from.list('account', { pageSize: 100 })).map((entry) => entry.data.Code);
  const newestFirst = codes.toReversed();
  assert.deepEqual(await listed(store), newestFirst);
  assert.deepEqual(await listed(open({ persistence })), newestFirst);
});

test('When the device refuses to store a batch, nothing of it stays and the next one works', async () => {
  const persistence = new MemoryPersistence();
  const store = open({ persistence });
  const commit = persistence.commit.bind(persistence);
  persistence.commit = async () => { throw new Error('The disk is full.'); };
  await assert.rejects(store.batch([payment('F1', 1)], { key: 'one' }), refusedWith(500, /Nothing was saved/));
  persistence.commit = commit;
  assert.equal((await store.list('payment')).length, 0);
  assert.equal((await store.batch([payment('F1', 1)], { key: 'one' })).replayed, undefined);
  assert.match((await store.list('payment'))[0].data.Number, /-00001$/);
});

test('A backup restores everything elsewhere, and a file of another kind changes nothing', async () => {
  const store = open();
  await store.batch([payment('F1', 1), account('1000')]);
  const backup = JSON.parse(JSON.stringify(await store.exportAll()));
  const other = open();
  await other.batch([account('9000')]);
  await assert.rejects(other.importAll({ hello: 1 }), refusedWith(400, /not a file/));
  assert.equal((await other.list('account'))[0].data.Code, '9000');
  await other.importAll(backup);
  assert.deepEqual(await other.list('account'), await store.list('account'));
  assert.equal((await other.list('account')).length, 1);
  await other.batch([payment('F2', 1)]);
  assert.match((await other.list('payment'))[0].data.Number, /-00002$/);
  await other.reset();
  assert.equal((await other.list('payment')).length, 0);
});

test('Listeners hear what changed, and not what was refused', async () => {
  const store = open();
  const heard = [];
  const stop = store.on('change', (change) => heard.push(change));
  const step = account('1000');
  await store.batch([step]);
  await assert.rejects(store.batch([account('1000')]));
  stop();
  await store.batch([account('1001')]);
  assert.deepEqual(heard, [{ ids: [step.id], types: ['account'] }]);
});

test('Lists are filtered by fields and state, cut to a limit, and say how many there are', async () => {
  const store = open();
  await store.batch([payment('F1', 1), payment('F1', 2), payment('F2', 3)]);
  assert.equal((await store.list('payment', { where: { Folio: 'F1' } })).length, 2);
  const cut = await store.list('payment', { limit: 2 });
  assert.deepEqual([cut.length, cut.total, cut.capped], [2, 3, true]);
  await assert.rejects(store.list('payment', { where: { Colour: 'red' } }), refusedWith(400, /does not declare 'Colour'/));
});

test('A returned entry can be changed without changing the store', async () => {
  const store = open();
  const step = account('1000');
  await store.batch([step]);
  (await store.get(step.id)).data.Code = 'changed';
  (await store.list('account'))[0].data.Code = 'changed';
  assert.equal((await store.get(step.id)).data.Code, '1000');
});

test('A settings type holds one entry and fills in its defaults', async () => {
  const store = open();
  const settings = id();
  await store.batch([make('settings', settings, { Name: 'Sample Inn' })]);
  const { data } = await store.get(settings);
  assert.deepEqual([data.Open, data.Rate, data.Tags], [true, 0.12, ['Hotel']]);
  await assert.rejects(store.batch([make('settings', id(), { Name: 'Second' })]), refusedWith(400, /holds a single entry/));
});

test('A package that asks for what the browser cannot check is refused at once', () => {
  const changed = (change) => {
    const copy = structuredClone(packageDocument);
    change(copy);
    return () => new LocalStore(copy, { user: owner });
  };
  const rule = (condition) => changed((copy) => { copy.contentTypes.account.rules = [{ name: 'odd', when: 'Save', all: [condition], message: 'No.' }]; });
  assert.throws(rule({ kind: 'stockLeft', field: 'Code', op: 'eq', value: '1' }), UnsupportedPackage);
  assert.throws(rule({ kind: 'field', field: 'Code', op: 'about', value: '1' }), UnsupportedPackage);
  assert.doesNotThrow(rule({ kind: 'field', field: 'Code', op: 'eq', value: '1' }));
});

async function besideFakeServer(tamper = (store) => store) {
  const server = new FakeServer(packageDocument, { users: [owner, clerk], selfTransitions });
  const remotes = {};
  for (const [role, user] of [['Owner', owner], ['Clerk', clerk]]) {
    remotes[role] = new ApiStore({ baseUrl: 'http://server.test', packageDocument, fetch: server.fetch });
    await remotes[role].login(user.name, 'secret');
  }
  tamper(server);
  return compare({ packageDocument, selfTransitions, remotes, items: sequence() });
}

test('Over the wire every answer, refusal and stored field comes back as the store gave it', async () => {
  const result = await besideFakeServer();
  assert.equal(result.batches, 117);
  assert.ok(result.fields > 100, `only ${result.fields} fields were compared`);
  assert.deepEqual(result.differences, []);
});

test('The comparison notices one stored centavo and one refusal that differ', async () => {
  const result = await besideFakeServer((server) => {
    const batch = server.store.batch.bind(server.store);
    let left = 1;
    server.store.batch = async (steps, options) => {
      const paid = steps.find((step) => step.contentType === 'payment' && step.data.Amount > 1);
      if (paid && left-- > 0) paid.data.Amount += 0.01;
      return batch(steps, options);
    };
  });
  assert.ok(result.differences.some((difference) => /^payment\.Amount/.test(difference.name)), JSON.stringify(result.differences).slice(0, 500));
});
