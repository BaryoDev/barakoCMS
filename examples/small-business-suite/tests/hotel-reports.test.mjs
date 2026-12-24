import test from 'node:test';
import assert from 'node:assert/strict';
import { CLERK, Hotel, OWNER, SUPERVISOR, day, refused, senior } from './hotel-helper.mjs';
import { activityLog, balances, calendar, dayReport, departures, housekeeping, keepsOldRates, multiShiftSummary, pastBookings, salesByBooking } from '../web/parts/hotel/reports.mjs';
import { saveTaxRates } from '../web/parts/shared/tax-rates.mjs';

const guest = (LastName, more = {}) => ({ LastName, ...more });

test('Someone who comes and goes on one day is in the departures of that day', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 1 });
  await hotel.pay(booking, 1120);
  hotel.at(0, '15:00');
  await hotel.do('checkOut', { booking });
  const { rows } = await departures(hotel.store, { date: day(0) });
  assert.deepEqual(rows.map((r) => [r.id, r.Departure, r.state]), [[booking, day(0), 'CheckedOut']]);
  assert.equal((await departures(hotel.store, { date: day(1) })).rows.length, 0);
});

test('A guest who stays the night is in the departures of the next day only', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 1 });
  assert.equal((await departures(hotel.store, { date: day(0) })).rows.length, 0);
  assert.deepEqual((await departures(hotel.store, { date: day(1) })).rows.map((r) => r.id), [booking]);
});

test('A hall used on the last day keeps the guest until that day; a hall alone is over when it is checked out', async () => {
  const hotel = await Hotel.open();
  const wedding = await hotel.book({ nights: 1 });
  await hotel.do('addRoom', { booking: wedding, room: hotel.ids.HALL, from: day(2), to: day(3) });
  assert.deepEqual((await departures(hotel.store, { date: day(2) })).rows.map((r) => r.id), [wedding]);
  assert.equal((await departures(hotel.store, { date: day(1) })).rows.length, 0);
  const meeting = await hotel.book({ rooms: ['HALL'] });
  await hotel.pay(meeting, 5600);
  await hotel.do('checkOut', { booking: meeting });
  assert.deepEqual((await departures(hotel.store, { date: day(0) })).rows.map((r) => r.id), [meeting]);
});

test('The calendar shows a stay that began before it and goes on after it in full, with its balance', async () => {
  const hotel = await Hotel.open();
  const long = await hotel.book({ nights: 12 });
  const inside = await hotel.book({ rooms: ['102'], from: 4, nights: 2, customer: guest('Reyes') });
  await hotel.pay(long, 1000);
  const { bars, rooms } = await calendar(hotel.store, { from: day(3), days: 4 });
  assert.deepEqual(bars.map((b) => [b.booking, b.from, b.to, b.balance]), [[long, day(0), day(12), 12 * 1120 - 1000], [inside, day(4), day(6), 2240]]);
  assert.equal(rooms.length, 4);
  const quick = await calendar(hotel.store, { from: day(3), days: 4, balances: false });
  assert.deepEqual(quick.bars.map((b) => [b.booking, b.balance]), [[long, null], [inside, null]]);
  assert.deepEqual(await balances(hotel.store, { bookings: [long, inside, long] }), { [long]: 12440, [inside]: 2240 });
});

test('Housekeeping lists the hall too', async () => {
  const hotel = await Hotel.open();
  const { rows } = await housekeeping(hotel.store, { date: day(0) }, hotel.ctx);
  assert.deepEqual(rows.map((r) => r.code).sort(), ['101', '102', '201', 'HALL']);
});

/** Day 0: a senior stay of one night paid with cash and card. Day 1: a two-night stay with a promo, on credit in part. */
async function twoFinished() {
  const hotel = await Hotel.open();
  const first = await hotel.book({ customer: guest('Ocampo', { Phone: '0917-555-0123' }), discount: senior() });
  await hotel.pay(first, 300);
  await hotel.pay(first, 500, { method: hotel.ids.Card, reference: 'A1' });
  const second = await hotel.book({ customer: guest('Villar'), rooms: ['102'], nights: 2, discount: { kind: 'Manual', percentOff: 10 } });
  const shifts = [hotel.ctx.shift];
  await hotel.nextDay(1);
  await hotel.do('checkOut', { booking: first });
  shifts.push(hotel.ctx.shift);
  await hotel.nextDay(2);
  await hotel.pay(second, 1000);
  await hotel.pay(second, 1016, { method: hotel.ids.OnCredit });
  await hotel.do('checkOut', { booking: second });
  shifts.push(hotel.ctx.shift);
  return { hotel, first, second, shifts };
}

test('Sales by booking show each booking once on the day it ended, however often it was paid', async () => {
  const { hotel, first, second } = await twoFinished();
  const { rows, totals } = await salesByBooking(hotel.store, { from: day(0), to: day(2) });
  assert.deepEqual(rows.map((r) => [r.id, r.checkedOut, r.nights]), [[first, day(1), 1], [second, day(2), 2]]);
  // Senior: 1120 less 120 VAT, less 200. Manual: 2 x 1120 less 10 percent.
  assert.deepEqual(rows.map((r) => [r.gross, r.lessVat, r.statutoryDiscount, r.otherDiscount, r.charges, r.paid, r.onCredit, r.balance]),
    [[1120, 120, 200, 0, 800, 800, 0, 0], [2240, 0, 0, 224, 2016, 1000, 1016, 0]]);
  assert.deepEqual([totals.bookings, totals.nights, totals.charges, totals.paid, totals.onCredit], [2, 3, 2816, 1800, 1016]);
  assert.equal((await salesByBooking(hotel.store, { from: day(2), to: day(2) })).rows.length, 1);
});

test('A summary of several shifts holds only the shifts chosen', async () => {
  const { hotel, shifts } = await twoFinished();
  const { rows, totals } = await multiShiftSummary(hotel.store, { shifts: [shifts[2], shifts[0]] });
  assert.deepEqual(rows.map((r) => [r.id, r.cash, r.card, r.onCredit, r.expectedCash, r.state]), [[shifts[0], 300, 500, 0, 1300, 'Closed'], [shifts[2], 1000, 0, 1016, 2000, 'Open']]);
  assert.deepEqual([totals.cash, totals.card, totals.onCredit, totals.overShort], [1300, 500, 1016, 0]);
  await refused(multiShiftSummary(hotel.store, { shifts: [] }), /at least one shift/);
});

test('Past bookings are found by name, phone, number, room, day and state', async () => {
  const { hotel, first, second } = await twoFinished();
  const coming = await hotel.book({ customer: guest('Tan'), rooms: ['201'], from: 5 });
  const find = async (options) => (await pastBookings(hotel.store, options)).rows.map((r) => r.id);
  assert.deepEqual(await find({}), [coming, ...(await find({ to: day(0) }))]);
  assert.deepEqual(await find({ search: 'ocam' }), [first]);
  assert.deepEqual(await find({ search: '917 555 01' }), [first]);
  assert.deepEqual(await find({ room: hotel.ids['102'] }), [second]);
  assert.deepEqual(await find({ state: 'Reserved' }), [coming]);
  assert.deepEqual(await find({ from: day(1) }), [coming]);
  const one = await pastBookings(hotel.store, { limit: 1 });
  assert.deepEqual([one.rows.length, one.found, one.capped], [1, 3, true]);
});

test('The activity log can be read by person, kind and words', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ customer: guest('Ocampo') });
  await hotel.do('addCharge', { booking, kind: 'Deduction', description: 'Breakfast', unitPrice: 100, reason: 'Cold food' });
  hotel.as(CLERK).at(0, '11:00');
  await hotel.do('changeRate', { booking, room: hotel.ids['101'], price: 1000, reason: 'Noise', approvedBy: hotel.ids.Supervisor });
  const all = await activityLog(hotel.store, { from: day(0), to: day(0) });
  assert.deepEqual(all.rows.map((r) => [r.action, r.name, r.approvedBy]), [['Price lowered', 'Dan Lim', 'Sol Cruz'], ['Deduction', 'Ona Reyes', 'Ona Reyes']]);
  assert.deepEqual(all.actions, ['Deduction', 'Price lowered']);
  const size = async (options) => (await activityLog(hotel.store, { from: day(0), to: day(0), ...options })).rows.length;
  assert.deepEqual([await size({ staff: hotel.ids['Front desk'] }), await size({ action: 'Deduction' }), await size({ search: 'cold' }), await size({ search: 'ocampo' })], [1, 1, 1, 2]);
  assert.equal((await activityLog(hotel.store, { from: day(1), to: day(2) })).rows.length, 0);
});

test('A new service charge shows which guests who are here or still to come keep the old one', async () => {
  const hotel = await Hotel.open({ tax: { ServiceRate: 0.1 } });
  const staying = await hotel.book({ rooms: ['101'], nights: 4 });
  const coming = await hotel.book({ rooms: ['102'], from: 3, nights: 2 });
  const earlier = await hotel.book({ rooms: ['201'], from: 1, nights: 1 });
  const cancelled = await hotel.book({ rooms: ['201'], from: 5, nights: 1 });
  await hotel.do('cancelBooking', { booking: cancelled, reason: 'Changed plans' });
  const setting = { EffectiveFrom: day(2), VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0.05, RoomShare: 'OwnShare' };
  const before = await keepsOldRates(hotel.store, { setting });
  assert.deepEqual(before.rows.map((row) => [row.id, row.serviceRate, row.charges, row.first, row.last]), [[staying, 0.1, 2, day(2), day(3)], [coming, 0.1, 2, day(3), day(4)]]);
  assert.ok(!before.rows.some((row) => row.id === earlier));

  await saveTaxRates(hotel.store, { data: setting });
  const later = await hotel.book({ rooms: ['201'], from: 3, nights: 1 });
  const after = await keepsOldRates(hotel.store);
  assert.deepEqual(after.rows.map((row) => row.id), [staying, coming]);
  assert.deepEqual([after.from, after.rates.serviceRate], [day(2), 0.05]);
  assert.equal((await hotel.bill(later)).lines[0].ServiceRate, 0.05);
  assert.equal((await keepsOldRates(hotel.store, { setting: { ...setting, ServiceRate: 0.1 } })).rows.some((row) => row.id === staying), false);
});

test('The day report shows prices typed by hand and prices below the usual one, with who wrote them', async () => {
  const hotel = await Hotel.open();
  hotel.as(CLERK);
  const cheap = await hotel.book({ rooms: [{ room: '101', rate: hotel.ids.lowRate, extraBeds: 1 }], nights: 3 });
  const usual = await hotel.book({ rooms: ['102'], nights: 2 });
  await hotel.do('addCharge', { booking: usual, kind: 'Other', description: 'Van to the airport', unitPrice: 20 });
  hotel.at(0, '10:05');
  await hotel.do('addCharge', { booking: usual, kind: 'ExtraBed', unitPrice: 5, approvedBy: hotel.ids.Supervisor });
  await hotel.do('addCharge', { booking: usual, kind: 'Item', item: hotel.ids.towel });
  await hotel.do('addCharge', { booking: usual, kind: 'Item', item: hotel.ids.towel, unitPrice: 50, approvedBy: hotel.ids.Supervisor, reason: 'Stained' });
  const mistake = await hotel.do('addCharge', { booking: usual, kind: 'Other', description: 'Mistake', unitPrice: 1 });
  await hotel.as(OWNER).do('voidCharge', { line: mistake.line, reason: 'Wrong guest' });

  const read = async (n) => (await dayReport(hotel.store, { date: day(n) })).unusualPrices;
  const first = await read(0);
  assert.deepEqual(first.typed.map((r) => [r.kind, r.description, r.price, r.by, r.Booking]), [['Other', 'Van to the airport', 20, CLERK.name, usual], ['ExtraBed', 'Extra bed', 5, CLERK.name, usual]]);
  assert.deepEqual(first.cheaper.map((r) => [r.kind, r.count, r.price, r.usual, r.below, r.by, r.approvedBy]).sort(), [
    ['ExtraBed', 3, 300, 350, 150, CLERK.name, ''], ['Item', 1, 50, 75, 25, CLERK.name, SUPERVISOR.name], ['Room', 3, 1008, 1120, 336, CLERK.name, ''],
  ]);
  assert.equal(first.cheaperTotal, 511);

  // Later changes belong to their own day: a new price list, a longer stay at the agreed price, and a discount that leaves the price as it was.
  await hotel.nextDay(1);
  const rate = await hotel.store.get(hotel.ids.rate);
  await hotel.store.update(rate.id, { ...rate.data, RoomOnly: 1500 });
  hotel.as(SUPERVISOR);
  await hotel.do('extendStay', { booking: cheap, departure: day(4) });
  await hotel.do('applyDiscount', { booking: cheap, discount: senior() });
  assert.deepEqual(await read(0), first);
  const second = await read(1);
  assert.deepEqual(second.cheaper.filter((r) => r.kind === 'Room').map((r) => [r.first, r.count, r.price, r.usual, r.by]), [[day(3), 1, 1008, 1500, SUPERVISOR.name]]);
});
