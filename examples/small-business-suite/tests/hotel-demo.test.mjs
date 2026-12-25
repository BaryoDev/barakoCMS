import test from 'node:test';
import assert from 'node:assert/strict';
import { LocalStore } from '../web/engine/local-store.mjs';
import { buildHotel } from '../web/demo/hotel.mjs';
import { CODES } from '../web/parts/books/chart.mjs';
import { agentCommission, bookingsBySource, calendar, dayReport, discountRegister, guestLedger, roomRevenue, salesByKind, voidRegister } from '../web/parts/hotel/reports.mjs';
import { demoUsers } from '../web/shell/connect.mjs';
import { addDays, eachDay } from '../web/shell/dates.mjs';
import { OWNER, packageDocument, selfTransitions } from './hotel-helper.mjs';

const TODAY = '2026-12-24';
const newStore = () => new LocalStore(packageDocument, { user: OWNER, selfTransitions, timeZone: 'Asia/Manila', clock: () => new Date(`${TODAY}T04:00:00Z`) });
const store = newStore();
// Processor time, so that other programs on the machine do not count.
const started = process.cpuUsage();
const built = await buildHotel(store, { today: TODAY });
const used = process.cpuUsage(started);
const took = (used.user + used.system) / 1000;
const days = eachDay(addDays(TODAY, -14), TODAY);
const cents = (x) => Math.round(x * 100);

test('The sample hotel has ten rooms and two weeks of guests, and takes under two seconds of work to make', async () => {
  assert.ok(took < 2000, `${Math.round(took)} ms`);
  const states = Object.groupBy(await store.list('booking'), (b) => b.state);
  assert.ok(states.CheckedOut.length > 20);
  for (const state of ['Reserved', 'InHouse', 'Cancelled', 'NoShow']) assert.ok(states[state]?.length > 0, state);
  const view = await calendar(store, { from: TODAY, days: 7 });
  assert.equal(view.rooms.length, 11);
  assert.ok(view.bars.length >= 10);
  assert.equal(view.blocks.length, 1);
  assert.equal((await store.get(built.shift)).state, 'Open');
});

test('Opening cash plus cash in less cash out is the expected cash on every day', async () => {
  assert.equal(days.length, 15);
  for (const date of days) {
    const report = await dayReport(store, { date });
    assert.equal(report.shifts.length, date === TODAY ? 2 : 1, date);
    const posted = (await store.list('payment', { where: { BusinessDate: date, MethodKind: 'Cash' }, state: 'Posted' })).map((p) => (['Refund', 'DepositReturn'].includes(p.data.Kind) ? -1 : 1) * cents(p.data.Amount));
    assert.equal(cents(report.openingCash) + posted.reduce((a, b) => a + b, 0), cents(report.expectedCash), date);
    assert.equal(cents(report.openingCash) + cents(report.cashIn) - cents(report.cashOut), cents(report.expectedCash), date);
    if (date !== TODAY) assert.equal(cents(report.countedCash) - cents(report.expectedCash), cents(report.overShort), date);
  }
});

test('The owner, who is the person that starts in the practice hotel, has a drawer of their own today', async () => {
  const open = (await store.list('shift', { state: 'Open' })).map((s) => s.data);
  assert.deepEqual(open.map((s) => [s.Drawer, s.BusinessDate]).sort(), [['Front desk', TODAY], ['Office', TODAY]]);
  const office = open.find((s) => s.Drawer === 'Office');
  assert.equal((await store.get(office.Cashier)).data.UserId, OWNER.id);
  // 5,000.00 at the front desk, and 1,000.00 in the office.
  assert.deepEqual([office.OpeningCash, (await dayReport(store, { date: TODAY })).openingCash], [1000, 6000]);
});

test('Everybody in the practice hotel who may hold a drawer is linked to a name on the staff list, so each can open a shift', async () => {
  const users = demoUsers().map((user) => (user.role === 'Owner' ? { ...user, id: OWNER.id } : user));
  const own = newStore();
  await buildHotel(own, { today: TODAY, users });
  const staff = (await own.list('staff')).map(({ data }) => data);
  const holders = users.filter(({ role }) => ['Owner', 'Supervisor', 'Front desk', 'Cashier'].includes(role));
  assert.equal(holders.length, 4);
  for (const { id, role } of holders) assert.deepEqual(staff.filter((one) => one.UserId === id).map((one) => one.Position), [role]);
});

test('The guest ledger in the books is the sum of the open bills at the end of every finished day', async () => {
  const lines = (await store.list('journal')).flatMap((j) => j.data.Lines.map((l) => ({ ...l, date: j.data.BusinessDate })));
  const inBooks = (account, date) => lines.filter((l) => l.Account === account && l.date <= date).reduce((sum, l) => sum + cents(l.Debit) - cents(l.Credit), 0);
  let largest = 0;
  for (const date of days.slice(0, -1)) {
    const { totals, rows } = await guestLedger(store, { date });
    assert.equal(inBooks(CODES.guestLedger, date), cents(totals.balance), date);
    assert.equal(-inBooks(CODES.depositsHeld, date), cents(totals.depositHeld), date);
    largest = Math.max(largest, rows.length);
  }
  assert.ok(largest >= 5);
});

test('Every report over the two weeks has rows and agrees with the others', async () => {
  const range = { from: days[0], to: TODAY };
  const [sales, rooms, byDay] = await Promise.all([salesByKind(store, range), roomRevenue(store, range), Promise.all(days.map((date) => dayReport(store, { date })))]);
  assert.ok(sales.rows.length >= 5);
  assert.equal(cents(sales.totals.total), byDay.reduce((sum, d) => sum + cents(d.vat.total), 0));
  assert.equal(cents(rooms.revenue), byDay.reduce((sum, d) => sum + cents(d.rooms.revenue), 0));
  assert.equal(cents(rooms.revenue), rooms.byRoom.reduce((sum, r) => sum + cents(r.revenue), 0));
  assert.equal(rooms.nightsSold, rooms.byType.reduce((sum, r) => sum + r.nightsSold, 0));
  const [discounts, agents, sources, voids] = await Promise.all([discountRegister(store, range), agentCommission(store, range), bookingsBySource(store, range), voidRegister(store, range)]);
  for (const [name, list] of Object.entries({ discounts, agents, sources, voids })) assert.ok(list.rows.length > 0, name);
  // A list that was cut off gives no report at all: see hotel-cut-off.test.mjs.
  assert.ok([sales, rooms, discounts, agents, sources, voids].every((r) => !r.capped));
});

test('Building it again for the same day gives the same entries', async () => {
  const other = newStore();
  await buildHotel(other, { today: TODAY });
  const lines = async (s) => (await s.list('folioLine')).map((l) => [l.id, l.state, l.data.LineTotal]);
  assert.ok((await lines(store)).length > 60);
  assert.deepEqual(await lines(other), await lines(store));
});
