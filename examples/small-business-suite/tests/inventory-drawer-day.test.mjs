// Cash that leaves a drawer for a supplier is counted in the report of the shift, so it has the day of that shift and no other.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { LocalStore, MemoryPersistence } from '../web/engine/local-store.mjs';
import { OfflineStore } from '../web/engine/offline-store.mjs';
import { setUpShop, submit } from '../web/demo/shop.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { moveToShift } from '../web/shell/closed-shift.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';
import { packageDocument, refuses, selfTransitions } from './pos-helper.mjs';

const DAY = '2026-07-06';
const [EARLIER, LATER] = [addDays(DAY, -1), addDays(DAY, 1)];
const suite = packageDocument('full');
const id = () => crypto.randomUUID();
const owner = { id: id(), name: 'olga', roles: ['Owner'] };
const cashier = { id: id(), name: 'joy', roles: ['Cashier'] };

/** A shop with a supplier and the drawer of Joy, open on DAY. */
async function drawer(store, clock) {
  const shop = await setUpShop(store, { day: DAY, id, vat: true });
  for (const [position, user] of [['Owner', owner], ['Cashier', cashier]]) {
    const entry = await store.get(shop.staff[position]);
    await store.update(entry.id, { ...entry.data, UserId: user.id });
  }
  const ctx = (user = owner, more = {}) => ({ now: clock.now, businessDate: DAY, user, id, ...more });
  const as = async (user, work) => { const before = store.user; store.user = user; try { return await work(); } finally { store.user = before; } };
  const open = (businessDate) => as(cashier, () => submit(store, till.openShift, { drawer: 'Front', cashier: shop.staff.Cashier, openingCash: 1000, businessDate }, ctx(cashier, { businessDate })));
  const supplier = (await submit(store, stock.addSupplier, { name: 'Wholesaler' }, ctx())).id;
  const pay = (shift, more = {}) => ({ supplier, method: 'Cash', amount: 100, advance: true, fromDrawer: Boolean(shift), ...more });
  /** The steps the program makes, with another date written into the payment by hand. */
  const dated = async (shift, date, more) => {
    const { steps } = await stock.paySupplier(store, pay(shift, more), ctx(owner, { shift }));
    const { data } = steps.find((step) => step.contentType === 'supplierPayment');
    Object.assign(data, { BusinessDate: date, Period: date.slice(0, 7) });
    return steps;
  };
  const payments = async () => (await store.list('supplierPayment')).map((entry) => ({ id: entry.id, state: entry.state, ...entry.data }));
  return { shop, ctx, as, open, supplier, pay, dated, payments };
}

function local({ document = suite, persistence = new MemoryPersistence() } = {}) {
  const clock = { now: new Date(`${DAY}T03:00:00Z`) };
  return { clock, persistence, store: new LocalStore(document, { persistence, user: owner, selfTransitions, timeZone: 'Asia/Manila', clock: () => clock.now }) };
}

test('Cash from the drawer to a supplier is refused on any other day than that of its shift', async () => {
  const { store, clock } = local();
  const { open, dated, payments } = await drawer(store, clock);
  const shift = (await open(DAY)).id;
  for (const date of [EARLIER, LATER]) await refuses(store.batch(await dated(shift, date), { key: id() }), /belongs to the day of its shift/);
  await store.batch(await dated(shift, DAY), { key: id() });
  assert.deepEqual((await payments()).map((row) => [row.BusinessDate, row.Shift]), [[DAY, shift]]);
});

test('A payment that does not come from a drawer keeps the date it was given', async () => {
  const { store, clock } = local();
  const { open, dated, payments } = await drawer(store, clock);
  await open(DAY);
  await store.batch(await dated(undefined, addDays(DAY, -30), { method: 'Cheque', chequeNumber: '1', bank: 'Rural Bank' }), { key: id() });
  await store.batch(await dated(undefined, EARLIER), { key: id() });
  assert.deepEqual((await payments()).map((row) => row.BusinessDate).sort(), [addDays(DAY, -30), EARLIER]);
});

test('The program takes the day from the shift, also when the screen does not know it', async () => {
  const { store, clock } = local();
  const { open, pay, ctx, payments } = await drawer(store, clock);
  const shift = (await open(EARLIER)).id;
  await submit(store, stock.paySupplier, pay(shift), ctx(owner, { shift, businessDate: DAY }));
  const [paid] = await payments();
  assert.equal(paid.BusinessDate, EARLIER);
  await submit(store, stock.voidSupplierPayment, { payment: paid.id, reason: 'Wrong supplier' }, ctx(owner, { shift, businessDate: DAY }));
  assert.equal((await payments())[0].state, 'Voided', 'while its shift is open');
});

test('A payment of an older edition with another date keeps it, and can still be voided', async () => {
  const older = structuredClone(suite);
  const { rules } = older.contentTypes.supplierPayment;
  older.contentTypes.supplierPayment.rules = rules.filter((rule) => rule.name !== 'day-of-its-shift');
  const { store, clock, persistence } = local({ document: older });
  const { open, dated, payments } = await drawer(store, clock);
  const shift = (await open(DAY)).id;
  for (const date of [EARLIER, LATER]) await store.batch(await dated(shift, date), { key: id() });
  const stored = await payments();
  assert.deepEqual(stored.map((row) => row.BusinessDate).sort(), [EARLIER, LATER]);

  const upgraded = local({ persistence }).store;
  for (const paid of stored) {
    assert.equal((await upgraded.get(paid.id)).data.BusinessDate, paid.BusinessDate);
    await submit(upgraded, stock.voidSupplierPayment, { payment: paid.id, reason: 'Wrong supplier' }, { now: clock.now, businessDate: DAY, user: owner, id });
    const { state, data } = await upgraded.get(paid.id);
    assert.deepEqual([state, data.BusinessDate], ['Voided', paid.BusinessDate]);
  }
});

async function away() {
  const clock = { now: new Date(`${DAY}T03:00:00Z`) };
  const server = new FakeServer(suite, { users: [owner, cashier], selfTransitions, timeZone: 'Asia/Manila', clock: () => clock.now });
  server.store.user = owner;
  const at = await drawer(server.store, clock);
  const shift = (await at.open(DAY)).id;
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument: suite, fetch: server.fetch });
  await api.login(owner.name, 'x');
  const store = new OfflineStore(api, { packageDocument: suite, persistence: new MemoryPersistence(), selfTransitions, timeZone: 'Asia/Manila', schedule: () => 0, clock: () => clock.now });
  await store.belongTo(owner.id);
  for (const type of Object.keys(suite.contentTypes)) if (store.can('read', type)) await store.list(type, { limit: 1000 });
  server.down = true;
  await store.list('supplier');
  await submit(store, stock.paySupplier, at.pay(shift), at.ctx(owner, { shift }));
  assert.equal(store.queue().length, 1);
  clock.now = new Date(`${LATER}T03:00:00Z`);
  return { ...at, server, store, shift, clock, sent: async () => { server.down = false; await store.sync(); return store.queue(); } };
}

test('A payment made without internet and sent the next day is accepted on the day of its shift', async () => {
  const { payments, sent } = await away();
  assert.deepEqual(await sent(), []);
  assert.deepEqual((await payments()).map((row) => row.BusinessDate), [DAY]);
});

test('A payment made without internet in a shift that was closed meanwhile goes into one of another day, with that day', async () => {
  const { as, ctx, open, payments, sent, server, shift, store } = await away();
  await as(cashier, () => submit(server.store, till.closeShift, { shift, counted: { cash: 900 }, note: 'Counted' }, ctx(cashier, { shift })));
  const next = (await open(LATER)).id;
  const [refused] = await sent();
  assert.match(refused.message, /shift is closed/i);
  assert.equal(await moveToShift(store, { from: shift, to: next, day: LATER, reason: '' }), 1);
  assert.deepEqual(store.queue(), []);
  assert.deepEqual((await payments()).map((row) => [row.BusinessDate, row.Shift]), [[LATER, next]]);
});
