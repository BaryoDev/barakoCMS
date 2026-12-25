// A list that is longer than can be read must never end up in a report as if it were all there is.
import test from 'node:test';
import assert from 'node:assert/strict';
import { buildHotel } from '../web/demo/hotel.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { CLOSED_SHIFT, stillIn } from '../web/engine/still-in.mjs';
import { stayAccounts } from '../web/parts/hotel/commands/accounts.mjs';
import * as reports from '../web/parts/hotel/reports.mjs';
import { allDiscounts as wholeRegister } from '../web/parts/shared/discount-register.mjs';
import { findCustomers } from '../web/parts/shared/find-customers.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { Hotel, OWNER, day, packageDocument, refused, selfTransitions } from './hotel-helper.mjs';
import { OldHotel, watched } from './many-years.mjs';

const TODAY = '2026-03-14';

/** The same store, where no list gives more than `most` entries, however many were asked for. */
const shortStore = (store, most) => new Proxy(store, { get(target, name) {
  if (name === 'list') return (type, options = {}) => target.list(type, options.limit === undefined || options.limit <= most ? options : { ...options, limit: most });
  return typeof target[name] === 'function' ? target[name].bind(target) : target[name];
} });

test('Whatever the longest list is that a store gives, a report is the whole one or none at all', async () => {
  const store = new LocalStore(packageDocument, { user: OWNER, selfTransitions, timeZone: 'Asia/Manila', clock: () => new Date(`${TODAY}T04:00:00Z`) });
  await buildHotel(store, { today: TODAY });
  const ctx = { now: new Date(`${TODAY}T10:00:00+08:00`), businessDate: TODAY, user: OWNER, tenant: {}, id: () => crypto.randomUUID() };
  const range = { from: addDays(TODAY, -13), to: TODAY };
  const [shift] = await store.list('shift');
  const [booking] = await store.list('booking', { state: 'InHouse' });
  const dated = { date: TODAY };
  const all = {
    ...Object.fromEntries(['arrivals', 'departures', 'inHouse', 'housekeeping', 'dayReport', 'guestLedger', 'customerAccounts'].map((name) => [name, (s) => reports[name](s, dated, ctx)])),
    ...Object.fromEntries(['roomRevenue', 'salesByKind', 'discountRegister', 'agentCommission', 'bookingsBySource', 'voidRegister', 'salesByBooking', 'activityLog'].map((name) => [name, (s) => reports[name](s, range, ctx)])),
    calendar: (s) => reports.calendar(s, { from: range.from, days: 21 }, ctx),
    bill: (s) => reports.bill(s, { booking: booking.id }),
    shiftReport: (s) => reports.shiftReport(s, { shift: shift.id }),
    shifts: (s) => reports.multiShiftSummary(s, { shifts: [shift.id] }),
    statement: (s) => reports.customerStatement(s, { customer: booking.data.Customer, to: TODAY }, ctx),
    keepsOldRates: (s) => reports.keepsOldRates(s, { setting: { EffectiveFrom: range.from, VatRegistered: true, VatRate: 0.1, PricesIncludeVat: true, ServiceRate: 0 } }),
    openBookings: (s) => reports.openBookings(s, TODAY).then((rows) => ({ rows, forgotten: rows.forgotten })),
    stayAccounts: (s) => stayAccounts(s, dated).then((rows) => rows.map(({ owed, ...row }) => ({ ...row, owed: String(owed) }))),
    wholeRegister: (s) => wholeRegister(s, range, ctx),
  };
  assert.ok(Object.keys(all).length >= 23);
  let [whole, none] = [0, 0];
  for (const [name, report] of Object.entries(all)) {
    const right = await report(store);
    for (const most of [1, 2, 3, 5, 8, 13, 21, 34, 55, 100]) {
      let found;
      try {
        found = await report(shortStore(store, most));
      } catch (error) {
        assert.ok(error.cutOff, `${name}, ${most}: ${error.stack}`);
        none += 1;
        continue;
      }
      assert.ok(!found.capped, `${name}, ${most}`);
      assert.deepEqual(found, right, `${name} with lists of ${most}`);
      whole += 1;
    }
  }
  // Both happen, or this would prove nothing.
  assert.ok(whole > 30 && none > 30, `${whole} whole, ${none} refused`);
});

test('A report with too many entries says so in words, and gives no figures', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.pay(booking, 1000);
  await refused(reports.salesByKind(shortStore(hotel.store, 2), { from: day(0), to: day(2) }), /^There are more entries under "[^"]+" than can be read at once, so nothing is shown/);
});

test('An open shift is found among all the closed ones, and only a few are read', async () => {
  const old = await OldHotel.open();
  old.store.user = old.hotel.ctx.user;
  const [forgotten] = await old.store.list('shift');
  await old.store.adopt({ put: Array.from({ length: 5000 }, (_, i) => ({
    ...forgotten, id: crypto.randomUUID(), state: 'Closed', createdAt: new Date(Date.parse(forgotten.createdAt) + (i + 1) * 60_000).toISOString(),
    data: { ...forgotten.data, Number: `S-${i + 10}`, Drawer: `Drawer ${i % 3}`, ClosedAt: forgotten.data.OpenedAt, CountedCash: 0, ExpectedCash: 0, OverShort: 0 },
  })) });
  // Opened before all of them and never closed.
  const far = await stillIn(old.store, 'shift', { state: 'Open', ended: CLOSED_SHIFT });
  assert.deepEqual(far.map((shift) => shift.id), [forgotten.id]);
  await old.store.adopt({ put: [{ ...forgotten, state: 'Closed', data: { ...forgotten.data, ClosedAt: forgotten.data.OpenedAt } }] });
  await old.hotel.at(10).openShift(1000, 'Second');
  const store = watched(old.store);
  const near = await stillIn(store, 'shift', { state: 'Open', ended: CLOSED_SHIFT });
  assert.deepEqual(near.map((shift) => shift.data.Drawer), ['Second']);
  assert.ok(store.seen.entries <= 102, `${store.seen.entries} entries`);
});

/** 6,000 bookings over ten years, with names and phones of all kinds. */
async function tenYears() {
  const old = await OldHotel.open();
  const states = ['CheckedOut', 'CheckedOut', 'CheckedOut', 'Cancelled', 'NoShow'];
  for (let i = 0; i < 6000; i += 1) {
    const from = -3650 + Math.floor(i * 0.6);
    old.booking({ arrival: day(from), departure: day(from + 2), state: states[i % 5], Number: `B-${String(i).padStart(5, '0')}`, GuestName: `Guest ${i}`, Phone: `0917 ${String(1000000 + i * 7).slice(0, 3)} ${String(1000000 + i * 7).slice(3)}`, ...(i % 700 === 0 && { EventName: 'Garden party' }) });
  }
  const open = {
    forgotten: old.booking({ made: day(-2000), arrival: day(-1900), departure: day(-1899), state: 'Reserved', GuestName: 'Nobody Came' }),
    late: old.booking({ made: day(-40), arrival: day(-30), departure: day(-28), state: 'Reserved', GuestName: 'Late One' }),
    here: old.booking({ arrival: day(-90), departure: day(3), state: 'InHouse', GuestName: 'Long Stay' }),
    coming: old.booking({ made: day(-1), arrival: day(200), departure: day(203), state: 'Reserved', GuestName: 'Next Year' }),
    moved: old.booking({ made: day(-1500), arrival: day(-1400), departure: day(-1398), state: 'Reserved', GuestName: 'Moved Twice' }),
  };
  for (const night of [30, 31]) old.night(open.moved, day(night), { MadeOn: day(-1390), ...(night === 30 && { MovedTo: day(30) }) });
  await old.save();
  return { old, open };
}

test('All bookings finds a booking of any year, without reading ten years for it', async () => {
  const { old, open } = await tenYears();
  const all = (await old.store.list('booking', { limit: Infinity })).map((entry) => ({ ...entry.data, id: entry.id, state: entry.state }));
  assert.equal(all.length, 6005);
  const find = async (options) => {
    const store = watched(old.store);
    const found = await reports.pastBookings(store, options);
    assert.ok(store.seen.entries < 3000, `${JSON.stringify(options)}: ${store.seen.entries} entries`);
    return found;
  };
  const plain = await find({});
  assert.deepEqual([plain.found, plain.rows.length, plain.capped, plain.totals], [6005, 200, true, null], 'a part of the bookings has no totals');
  const digits = (text) => String(text ?? '').replace(/\D/g, '');
  const expected = {
    'guest 412': (b) => b.GuestName.toLowerCase().includes('guest 412'),
    'B-00007': (b) => b.Number.includes('B-00007'),
    'garden': (b) => b.EventName === 'Garden party',
    '917-100-0063': (b) => digits(b.Phone).includes('9171000063'),
  };
  for (const [search, fits] of Object.entries(expected)) {
    const wanted = all.filter(fits).map((b) => b.id).sort();
    assert.ok(wanted.length > 0, search);
    const found = await find({ search });
    assert.deepEqual(found.rows.map((row) => row.id).sort(), wanted, search);
    assert.deepEqual([found.found, found.capped], [wanted.length, false]);
    assert.equal(found.totals.bookings, wanted.length, search);
  }
  for (const state of ['CheckedOut', 'Cancelled', 'NoShow', 'InHouse']) {
    const { rows, found } = await find({ state });
    assert.equal(found, all.filter((b) => b.state === state).length, state);
    assert.ok(rows.length > 0 && rows.every((row) => row.state === state), state);
  }
  const reserved = await reports.pastBookings(old.store, { state: 'Reserved' });
  assert.deepEqual(reserved.rows.map((row) => row.GuestName).sort(), ['Late One', 'Moved Twice', 'Next Year', 'Nobody Came']);
  await refused(reports.pastBookings(old.store, { room: old.hotel.ids['101'] }), /too many bookings to look for a room in all of them\. Choose the days/);
  // The desk has all that can still change, and is told of the one that is long over.
  const desk = watched(old.store);
  const now = await reports.openBookings(desk, day(0));
  assert.deepEqual(now.map((b) => b.id).sort(), [open.late, open.here, open.coming, open.moved].sort());
  assert.equal(now.forgotten, 1);
  assert.ok(desk.seen.entries < 300, `${desk.seen.entries} entries`);
});

test('A customer of long ago is found by a part of the name, the phone or the company', async () => {
  const old = await (await OldHotel.open()).save();
  const [one] = await old.store.list('customer');
  const names = [['Reyes', 'Maria', '0917 111 2222'], ['Santos', 'Maria', '0917 333 4444'], ['Cruz', 'Jun', '0918 555 6666']];
  await old.store.adopt({ put: names.map(([LastName, FirstName, Phone], i) => ({ ...one, id: crypto.randomUUID(), state: i === 2 ? 'Merged' : 'Active', data: { LastName, FirstName, Phone, ...(i === 1 && { Company: 'Santos Trading' }) } })) });
  const find = async (text) => (await findCustomers(old.store, text)).map((entry) => entry.data.LastName).sort();
  assert.deepEqual(await find('maria'), ['Reyes', 'Santos']);
  assert.deepEqual(await find('Reyes, M'), ['Reyes']);
  assert.deepEqual(await find('trading'), ['Santos']);
  assert.deepEqual(await find('2222'), ['Reyes']);
  // Joined into another entry, so it is not offered.
  assert.deepEqual(await find('Cruz'), []);
  assert.deepEqual(await find('  '), []);
  assert.equal((await findCustomers(old.store, 'maria')).capped, false);
  // More than are read say so, and one more word leaves few enough.
  await old.store.adopt({ put: Array.from({ length: 1001 }, (_, i) => ({ ...one, id: crypto.randomUUID(), state: 'Active', data: { LastName: `Bautista ${i}`, FirstName: 'Ana' } })) });
  assert.equal((await findCustomers(old.store, 'bautista')).capped, true);
});
