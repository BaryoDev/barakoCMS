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
import { approveLateShift } from '../web/parts/shared/late-shift.mjs';
import { closedShiftOf, lateShiftOf, moveToShift, openLateShift, placesFor, sendLateShift } from '../web/shell/closed-shift.mjs';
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

test('Later than that they get a shift of their own day only when a supervisor agrees', async () => {
  const { server, shop, first, other, shift } = await soldWhileClosed();
  const day = '2026-07-09';
  server.store.clock = () => noon(day);
  const next = (await first.does(till.openShift, { drawer: 'Front', cashier: shop.staff.Cashier, openingCash: 0 }, { day })).result.id;
  const places = placesFor(DAY, await openWith(first.store), day);
  assert.deepEqual(places.map((place) => [place.value, place.day, place.late]), [['new', undefined, true], [next, day, undefined]]);
  const own = id();
  const given = { from: shift, day: DAY, now: noon(day), id: own };
  await assert.rejects(openLateShift(first.store, { ...given, id: id() }), /for today/);
  const agreed = await approveLateShift(first.store, { shift: own, day: DAY, reason: 'The internet was down', approvedBy: shop.staff.Supervisor, as: other.store }, ctx(joy, { day }));
  const late = await openLateShift(first.store, { ...given, ...agreed });
  assert.equal(await moveToShift(first.store, { from: shift, to: late, reason: '' }), 2);
  const sold = await soldOn(server);
  assert.equal(sold.length, 2);
  assert.deepEqual(sold.map((one) => [one.day, one.shift]), [[DAY, late], [DAY, late]]);
});

test('Without that approval they get the day of the open shift, and the note keeps their own', async () => {
  const { server, shop, first, shift } = await soldWhileClosed();
  const day = '2026-07-09';
  server.store.clock = () => noon(day);
  const next = (await first.does(till.openShift, { drawer: 'Front', cashier: shop.staff.Cashier, openingCash: 0 }, { day })).result.id;
  const place = placesFor(DAY, await openWith(first.store), day).find(({ value }) => value === next);
  assert.equal(await moveToShift(first.store, { from: shift, to: place.value, day: place.day, reason: '' }), 2);
  const sold = await soldOn(server);
  assert.equal(sold.length, 2);
  assert.ok(sold.every((one) => one.day === day && one.shift === next && /It belongs to Mon 6 Jul 2026/.test(one.note)), sold[0].note);
});

/** A day without internet: the shift is opened, two sales are made, and the drawer is counted and closed. */
async function wholeDayOffline() {
  const { server, shop, first, other, shift } = await soldWhileClosed();
  for (let [item] = first.store.queue(); item; [item] = first.store.queue()) {
    await first.store.discard(item.key, 'Not of this test');
    await first.store.sync();
  }
  await first.store.list('shift');
  server.down = true;
  await first.store.list('sale');
  const opened = (await first.does(till.openShift, { drawer: 'Front', cashier: shop.staff.Cashier, openingCash: 100 })).result.id;
  const [rice] = await first.store.list('item');
  for (let i = 0; i < 2; i++) await first.does(till.sell, { lines: [{ item: rice.id, qty: 1 }], payments: [{ method: shop.methods.Cash }] }, { shift: opened });
  await first.does(till.closeShift, { shift: opened, counted: { cash: 2340 } }, { shift: opened });
  server.store.clock = () => noon('2026-07-08');
  server.down = false;
  await first.store.sync();
  return { server, shop, first, other, before: shift, opened };
}

const soldIn = async (server, shift) => (await soldOn(server)).filter((one) => one.shift === shift);

test('A day without internet that is sent two days later waits until a supervisor approves the shift, and keeps its date', async () => {
  const { server, shop, first, other, opened } = await wholeDayOffline();
  const queue = first.store.queue();
  assert.deepEqual(queue.map((item) => item.status), ['conflict', 'blocked', 'blocked', 'blocked']);
  assert.match(queue[0].message, /approval/);
  assert.deepEqual(lateShiftOf(queue[0], '2026-07-08'), { id: opened, day: DAY });
  assert.equal(lateShiftOf(queue[1], '2026-07-08'), null);
  assert.equal(lateShiftOf(queue[0], '2026-07-07'), null);

  const given = await approveLateShift(first.store, { shift: opened, day: DAY, reason: 'No internet for two days', approvedBy: shop.staff.Supervisor, as: other.store }, ctx(joy, { day: '2026-07-08' }));
  await sendLateShift(first.store, { key: queue[0].key, shift: opened, ...given });
  assert.deepEqual(first.store.queue(), []);
  const { state, data } = await server.store.get(opened);
  assert.deepEqual([state, data.BusinessDate, Number(data.OverShort)], ['Closed', DAY, 0]);
  const sold = await soldIn(server, opened);
  assert.equal(sold.length, 2);
  assert.ok(sold.every((one) => one.day === DAY && one.state === 'Posted'));
  const agreed = (await server.store.get(given.approval)).data;
  assert.deepEqual([agreed.Action, agreed.Subject, agreed.BusinessDate, agreed.ApprovedBy, agreed.RequestedBy], ['LateShift', opened, DAY, shop.staff.Supervisor, shop.staff.Cashier]);
});

test('A supervisor at the same device sends such a day for a cashier who is gone', async () => {
  const { server, shop, first, opened } = await wholeDayOffline();
  first.store.close();
  const above = await device(server, luis, first.persistence);
  const [refused] = above.store.queue();
  const given = await approveLateShift(above.store, { shift: opened, day: DAY, reason: 'Joy left', approvedBy: shop.staff.Supervisor, as: null }, ctx(luis, { day: '2026-07-08' }));
  await sendLateShift(above.store, { key: refused.key, shift: opened, ...given });
  assert.deepEqual(above.store.queue(), []);
  const { state, data } = await server.store.get(opened);
  assert.deepEqual([state, data.Cashier, data.BusinessDate], ['Closed', shop.staff.Cashier, DAY]);
  assert.equal((await soldIn(server, opened)).length, 2);
});

test('An approval is good for one shift of one day, and only the cashier or who approved can use it', async () => {
  const { server, shop, first, other, opened } = await wholeDayOffline();
  const [refused] = first.store.queue();
  const approve = async (more) => (await approveLateShift(first.store, { shift: opened, day: DAY, reason: 'Late', approvedBy: shop.staff.Supervisor, as: other.store, ...more }, ctx(joy, { day: '2026-07-08' }))).approval;
  const use = (approval, more = {}, user = joy) => {
    server.store.user = user;
    return server.store.batch([{ ...refused.steps[0], data: { ...refused.steps[0].data, Approval: approval, ...more } }], { key: id() });
  };
  await assert.rejects(use(await approve({ shift: id() })), /not for this shift/);
  await assert.rejects(use(await approve({ day: '2026-07-05' })), /not for this shift/);
  const good = await approve();
  await assert.rejects(use(good, {}, person('nobody', 'Cashier')), /person who works in it/);
  await assert.rejects(use(good, { BusinessDate: '2026-07-12' }), /for today/);
  await use(good);
});

test('Sales that waited on a device are sent although somebody left a turn on the drawer meanwhile', async () => {
  const { server, shop, first, shift: closed } = await soldWhileClosed();
  const shift = (await first.does(till.openShift, { drawer: 'Front', cashier: shop.staff.Cashier, openingCash: 0 })).result.id;
  const [rice] = await first.store.list('item');
  await moveToShift(first.store, { from: closed, to: shift, reason: '' });
  server.down = true;
  await first.store.list('sale');
  for (let i = 0; i < 2; i++) await first.does(till.sell, { lines: [{ item: rice.id, qty: 1 }], payments: [{ method: shop.methods.Cash }] }, { shift });
  server.down = false;
  server.store.user = luis;
  await server.store.batch([{ op: 'create', contentType: 'turn', id: id(), data: { Shift: shift } }], { key: id() });
  await first.store.sync();
  assert.deepEqual(first.store.queue(), []);
  assert.equal((await soldOn(server)).filter((sold) => sold.shift === shift).length, 4);
});
