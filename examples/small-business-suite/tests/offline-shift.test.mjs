// A till that was cut off while its shift was closed on another device, with the real package and the real commands.

import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { MemoryPersistence } from '../web/engine/local-store.mjs';
import { OfflineStore } from '../web/engine/offline-store.mjs';
import { run } from '../web/engine/run.mjs';
import { setUpShop, submit } from '../web/demo/shop.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { shiftReport } from '../web/parts/pos/reports/shift.mjs';
import { closedShiftOf, moveToShift, openLateShift, placesFor } from '../web/shell/closed-shift.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';
import { packageDocument, selfTransitions } from './pos-helper.mjs';

const DAY = '2026-07-06';
const suite = packageDocument('full');
const id = () => crypto.randomUUID();
const person = (name, role) => ({ id: id(), name, roles: [role] });
const [setup, joy, luis] = [person('setup', 'SuperAdmin'), person('joy', 'Cashier'), person('luis', 'Supervisor')];
const noon = (day) => new Date(`${day}T03:00:00Z`);
const ctx = (user, { shift = null, day = DAY } = {}) => ({ now: noon(day), businessDate: day, user: { ...user, role: user.roles[0] }, shift, settings: {}, id });

async function device(server, user, persistence = new MemoryPersistence()) {
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument: suite, fetch: server.fetch });
  await api.login(user.name, 'x');
  const store = new OfflineStore(api, { packageDocument: suite, persistence, selfTransitions, timeZone: 'Asia/Manila', supervisors: ['Owner', 'Supervisor'], schedule: () => 0, clock: () => server.store.clock() });
  await store.belongTo(user.id);
  for (const type of Object.keys(suite.contentTypes)) if (store.can('read', type)) await store.list(type, { limit: 1000 });
  return { store, persistence, does: (command, input, more) => run(store, command, input, ctx(user, more)) };
}

async function soldWhileClosed() {
  const server = new FakeServer(suite, { users: [setup, joy, luis], selfTransitions, timeZone: 'Asia/Manila', clock: () => noon(DAY) });
  const shop = await setUpShop(server.store, { day: DAY, id, vat: true, belowZero: 'Refuse' });
  server.store.user = setup;
  const linked = async (person, entry) => server.store.update(entry, { ...(await server.store.get(entry)).data, UserId: person.id });
  await linked(joy, shop.staff.Cashier);
  shop.staff.Supervisor = id();
  await server.store.batch([{ op: 'create', contentType: 'staff', id: shop.staff.Supervisor, data: { Name: 'Luis Ramos', Position: 'Supervisor', UserId: luis.id } }], { key: id() });
  const rice = await submit(server.store, stock.addItem, { code: 'A', name: 'Rice', unit: 'sack', price: 1120, cost: 800, kind: 'Goods', vat: 'Vatable', opening: { location: shop.store, qty: 50 } }, ctx(setup));
  const first = await device(server, joy);
  const shift = (await first.does(till.openShift, { drawer: 'Front', cashier: shop.staff.Cashier, openingCash: 0 })).result.id;
  await first.store.list('shift');
  server.down = true;
  await first.store.list('sale');
  for (let i = 0; i < 2; i++) await first.does(till.sell, { lines: [{ item: rice.id, qty: 1 }], payments: [{ method: shop.methods.Cash }] }, { shift });
  server.down = false;
  const other = await device(server, luis);
  await other.does(till.closeShift, { shift, counted: { cash: 2240 }, note: 'More than the figures say' }, { shift });
  await first.store.sync();
  return { server, shop, first, other, shift };
}

const openWith = async (store) => (await store.list('shift', { state: 'Open' })).map((shift) => ({ id: shift.id, day: shift.data.BusinessDate, label: shift.data.Drawer }));
const soldOn = async (server) => (await server.store.list('payment')).map(({ data, state }) => ({ day: data.BusinessDate, shift: data.Shift, amount: Number(data.Amount), note: data.Note, state }));

test('Sales of a shift that was closed elsewhere reach the server through an open shift, on their own day', async () => {
  const { server, shop, first, shift } = await soldWhileClosed();
  const refused = first.store.queue();
  assert.equal(refused.length, 2);
  assert.equal(closedShiftOf(refused[0]), shift);
  assert.equal((await soldOn(server)).length, 0);

  const next = (await first.does(till.openShift, { drawer: 'Front', cashier: shop.staff.Cashier, openingCash: 0 })).result.id;
  assert.deepEqual(placesFor(DAY, await openWith(first.store), DAY).map((place) => place.value), [next]);
  assert.equal(await moveToShift(first.store, { from: shift, to: next, reason: '' }), 2);
  assert.equal(first.store.queue().length, 0);
  const sold = await soldOn(server);
  assert.equal(sold.length, 2);
  assert.deepEqual(sold.map(({ day, shift: into, amount, state }) => [day, into, amount, state]), [[DAY, next, 1120, 'Posted'], [DAY, next, 1120, 'Posted']]);
  assert.match(sold[0].note, /Entered by joy on .* without internet/);
  assert.equal((await server.store.list('sale', { state: 'Completed' })).length, 2);
  const report = await shiftReport(first.store, { shift: next });
  assert.equal(Number(report.expected.cash), 2240);
});

test('A supervisor on the same device can enter them when the cashier is gone, and the closed report stays as it was signed', async () => {
  const { server, shop, first, shift } = await soldWhileClosed();
  first.store.close();
  const above = await device(server, luis, first.persistence);
  // The second sale moves the same stock, so it waits for the first.
  assert.deepEqual(above.store.queue().map((item) => item.status), ['conflict', 'blocked']);
  const next = (await above.does(till.openShift, { drawer: 'Front', cashier: shop.staff.Supervisor, openingCash: 0 })).result.id;
  assert.equal(await moveToShift(above.store, { from: shift, to: next, reason: '' }), 2);
  assert.equal(above.store.queue().length, 0);
  const sold = await soldOn(server);
  assert.equal(sold.length, 2);
  assert.ok(sold.every((one) => one.shift === next && /Entered by joy/.test(one.note)));
  const closed = await server.store.get(shift);
  assert.equal(closed.state, 'Closed');
  assert.equal(Number(closed.data.OverShort), 2240);
});

test('The next day they get a shift of their own, so they keep the day they were made', async () => {
  const { server, shop, first, shift } = await soldWhileClosed();
  server.store.clock = () => noon('2026-07-07');
  const today = { day: '2026-07-07' };
  const next = (await first.does(till.openShift, { drawer: 'Front', cashier: shop.staff.Cashier, openingCash: 0 }, today)).result.id;
  const places = placesFor(DAY, await openWith(first.store), today.day);
  assert.deepEqual(places.map(({ value, day }) => [value, day]), [['new', undefined], [next, '2026-07-07']]);
  const late = await openLateShift(first.store, { from: shift, day: DAY, now: noon('2026-07-07') });
  assert.equal(await moveToShift(first.store, { from: shift, to: late, reason: '' }), 2);
  const sold = await soldOn(server);
  assert.equal(sold.length, 2);
  assert.deepEqual(sold.map((one) => [one.day, one.shift]), [[DAY, late], [DAY, late]]);
});

test('After that no shift can be opened for their day, so they get the day of the open shift and the note keeps their own', async () => {
  const { server, shop, first, shift } = await soldWhileClosed();
  const day = '2026-07-09';
  server.store.clock = () => noon(day);
  const next = (await first.does(till.openShift, { drawer: 'Front', cashier: shop.staff.Cashier, openingCash: 0 }, { day })).result.id;
  const [place, ...others] = placesFor(DAY, await openWith(first.store), day);
  assert.equal(others.length, 0);
  assert.equal(await moveToShift(first.store, { from: shift, to: place.value, day: place.day, reason: '' }), 2);
  const sold = await soldOn(server);
  assert.equal(sold.length, 2);
  assert.ok(sold.every((one) => one.day === day && one.shift === next && /It belongs to Mon 6 Jul 2026/.test(one.note)), sold[0].note);
});
