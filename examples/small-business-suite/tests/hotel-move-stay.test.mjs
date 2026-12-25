// A booking that moves to other dates before the guest comes. Room 101 costs 1,120.00 a night, room 201 costs 2,240.00, the hall 5,600.00.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { Hotel, day, refused, senior } from './hotel-helper.mjs';
import { flat } from '../web/parts/hotel/commands/common.mjs';

const heldBy = async (hotel, booking) => {
  const codes = Object.fromEntries(['101', '102', '201', 'HALL'].map((code) => [hotel.ids[code], code]));
  const nights = (await hotel.bill(booking)).nights;
  return nights.map((n) => `${codes[n.Room]} ${n.Night}`).sort();
};
const nightCharges = async (hotel, booking) => (await hotel.bill(booking)).lines.filter((l) => l.RoomNight && !l.isReversal && !l.isReversed)
  .map((l) => [l.Night, l.Kind, l.LineTotal]).sort((a, b) => (String(a) < String(b) ? -1 : 1));

test('A stay moves to later dates of the same length and keeps its deposit', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 3, nights: 2 });
  await hotel.do('takeDeposit', { booking, method: hotel.ids.Cash, amount: 500 });
  const moved = await hotel.do('moveStay', { booking, arrival: day(10), reason: 'Flight changed' });
  assert.deepEqual([moved.arrival, moved.departure, moved.nights, moved.change, moved.balance], [day(10), day(12), 2, 0, 2240]);
  assert.deepEqual(await heldBy(hotel, booking), [`101 ${day(10)}`, `101 ${day(11)}`]);
  assert.deepEqual(await nightCharges(hotel, booking), [[day(10), 'Room', 1120], [day(11), 'Room', 1120]]);
  const { totals, booking: shown } = await hotel.bill(booking);
  assert.deepEqual([totals.charges, totals.balance, totals.depositHeld], [2240, 2240, 500]);
  assert.deepEqual([shown.Arrival, shown.Departure], [day(10), day(12)]);
  const last = await hotel.lastNote();
  assert.equal(last.action, 'Dates changed');
  assert.match(last.detail, /12 Mar 2026 to 14 Mar 2026, was 5 Mar 2026 to 7 Mar 2026/);
  assert.equal(await hotel.book({ from: 3, nights: 2 }).then(() => 'free'), 'free', 'the old nights are free again');
});

test('A stay moves over its own nights: only the new ones are taken, and longer costs one night more', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 3, nights: 2 });
  const before = (await hotel.bill(booking)).nights.find((n) => n.Night === day(4)).id;
  const moved = await hotel.do('moveStay', { booking, arrival: day(4), departure: day(7) });
  assert.deepEqual([moved.change, moved.balance, moved.nights], [1120, 3360, 3]);
  const { nights } = await hotel.bill(booking);
  assert.deepEqual(nights.map((n) => n.Night), [day(4), day(5), day(6)]);
  assert.equal(nights[0].id, before, 'the night both have in common is not given up');
});

test('A stay that gets shorter by its first night costs one night less', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 3, nights: 3 });
  await hotel.pay(booking, 3360);
  const moved = await hotel.do('moveStay', { booking, arrival: day(4), departure: day(6) });
  assert.deepEqual([moved.change, moved.balance], [-1120, -1120]);
  assert.match(moved.warnings.join(' '), /PHP 1,120\.00 was paid too much/);
  assert.match((await hotel.lastNote()).detail, /PHP 1,120\.00 less$/);
});

test('A stay is not moved onto nights of somebody else, and then nothing has changed', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 3, nights: 2 });
  await hotel.book({ from: 11, nights: 1 });
  await refused(hotel.do('moveStay', { booking, arrival: day(10) }), /^Room 101 is taken on 13 Mar/);
  assert.deepEqual(await heldBy(hotel, booking), [`101 ${day(3)}`, `101 ${day(4)}`]);
});

test('Dates that cannot be are refused in words', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 3, nights: 2 });
  await refused(hotel.do('moveStay', { booking, arrival: day(-1) }), /already over/);
  await refused(hotel.do('moveStay', { booking, arrival: day(6), departure: day(6) }), /leave after the day they arrive/);
  await refused(hotel.do('moveStay', { booking, arrival: day(3) }), /already has these dates/);
  await refused(hotel.do('moveStay', { booking, arrival: day(6), room: hotel.ids['102'] }), /Room 102 is not on this booking/);
  const here = await hotel.book({ rooms: ['102'], from: 0 });
  await refused(hotel.do('moveStay', { booking: here, arrival: day(6) }), /The guest is here already/);
});

test('A price agreed below the list asks for approval again on the new dates', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: [{ room: '101', price: 900 }], from: 3, nights: 2, reason: 'Friend of the house' });
  await hotel.clerkAtWork();
  await refused(hotel.do('moveStay', { booking, arrival: day(10) }), /owner or a supervisor/i);
  await hotel.do('moveStay', { booking, arrival: day(10), approvedBy: hotel.ids.Supervisor, reason: 'Flight changed' });
  assert.deepEqual(await nightCharges(hotel, booking), [[day(10), 'Room', 900], [day(11), 'Room', 900]]);
});

test('Nights at the list price take the list of today, unless the old price is kept', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 3, nights: 1 });
  const second = await hotel.book({ from: 5, nights: 1 });
  const rate = flat(await hotel.store.get(hotel.ids.rate));
  const { id, state, createdAt, updatedAt, ...facts } = rate;
  await hotel.store.update(hotel.ids.rate, { ...facts, RoomOnly: 1200 });
  await hotel.clerkAtWork();
  const moved = await hotel.do('moveStay', { booking, arrival: day(10) });
  assert.deepEqual([moved.change, moved.balance], [80, 1200]);
  await hotel.do('moveStay', { booking: second, arrival: day(12), keepPrice: true });
  assert.equal((await hotel.totals(second)).charges, 1120);
});

test('Another price of the list can be chosen for the new nights', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 3, nights: 1 });
  const moved = await hotel.do('moveStay', { booking, arrival: day(10), rate: hotel.ids.lowRate });
  assert.equal(moved.change, -112);
  const [line] = (await hotel.bill(booking)).lines.filter((l) => l.Night === day(10));
  assert.match(line.Description, /Low season/);
});

test('Extra beds, breakfast and a senior card go along', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: [{ room: '101', breakfast: true, extraBeds: 1 }], from: 3, nights: 1, discount: senior() });
  const before = await nightCharges(hotel, booking);
  assert.equal(before.length, 2);
  await hotel.clerkAtWork();
  await hotel.do('moveStay', { booking, arrival: day(10) });
  assert.deepEqual((await nightCharges(hotel, booking)).map(([, ...rest]) => rest), before.map(([, ...rest]) => rest));
});

test('One room of two moves its own dates, and a gap in the stay is refused', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '201'], from: 3, nights: 2 });
  const moved = await hotel.do('moveStay', { booking, room: hotel.ids['201'], arrival: day(4), departure: day(7) });
  assert.deepEqual(await heldBy(hotel, booking), [`101 ${day(3)}`, `101 ${day(4)}`, `201 ${day(4)}`, `201 ${day(5)}`, `201 ${day(6)}`]);
  assert.deepEqual([moved.arrival, moved.departure, moved.change], [day(3), day(7), 2240]);
  await refused(hotel.do('moveStay', { booking, room: hotel.ids['201'], arrival: day(9) }), /Nobody would have a room/);
});

test('A hall for one day moves with the stay and keeps its place in it', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 3, nights: 3 });
  await hotel.do('addRoom', { booking, room: hotel.ids.HALL, from: day(4), to: day(5) });
  await hotel.do('moveStay', { booking, arrival: day(10), departure: day(14) });
  assert.deepEqual(await heldBy(hotel, booking), [...[10, 11, 12, 13].map((n) => `101 ${day(n)}`), `HALL ${day(11)}`]);
  await hotel.do('moveStay', { booking, arrival: day(20), departure: day(22) });
  assert.deepEqual(await heldBy(hotel, booking), [`101 ${day(20)}`, `101 ${day(21)}`, `HALL ${day(21)}`]);
});

test('A stay moved to today can be checked in, and the lists of the day have it on its new day only', async () => {
  const { arrivals, pastBookings, agentCommission, bookingsBySource, dayReport } = await import('../web/parts/hotel/reports.mjs');
  const hotel = await Hotel.open();
  const early = await hotel.book({ from: 10, nights: 2 });
  const late = await hotel.book({ rooms: ['102'], from: 1, nights: 1 });
  await hotel.do('moveStay', { booking: early, arrival: day(0) });
  await hotel.do('moveStay', { booking: late, arrival: day(12) });
  const on = async (n) => (await arrivals(hotel.store, { date: day(n) })).rows.map((r) => r.id);
  assert.deepEqual([await on(0), await on(1), await on(10), await on(12)], [[early], [], [], [late]]);
  await hotel.do('checkIn', { booking: early });
  const inRange = async (from, to) => (await pastBookings(hotel.store, { from: day(from), to: day(to) })).rows.map((r) => r.id);
  assert.deepEqual([await inRange(0, 0), await inRange(1, 11), await inRange(12, 12)], [[early], [], [late]]);
  assert.equal((await bookingsBySource(hotel.store, { from: day(0), to: day(5) })).totals.bookings, 1);
  assert.equal((await dayReport(hotel.store, { date: day(0) })).arrivals.length, 1);
  assert.equal((await agentCommission(hotel.store, { from: day(0), to: day(20) })).rows.length, 0);
});

test('Many bookings are read together, and one that moved far away still has all its nights', async () => {
  const { pastBookings } = await import('../web/parts/hotel/reports.mjs');
  const hotel = await Hotel.open();
  const all = [];
  for (let n = 0; n < 14; n += 1) all.push(await hotel.book({ rooms: ['102'], from: 5 + n, nights: 1 }));
  const booking = await hotel.book({ from: 18, nights: 2 });
  await hotel.do('moveStay', { booking, arrival: day(1), departure: day(4) });
  const other = await hotel.book({ from: 6, nights: 1 });
  await hotel.do('moveStay', { booking: other, arrival: day(60), departure: day(63) });
  const { rows } = await pastBookings(hotel.store);
  assert.equal(rows.length, 16);
  const found = Object.fromEntries(rows.map((r) => [r.id, [r.Arrival, r.nights, r.charges]]));
  assert.deepEqual([found[booking], found[other]], [[day(1), 3, 3360], [day(60), 3, 3360]]);
  assert.deepEqual([rows[0].id, rows.at(-1).id], [other, booking], 'the newest arrival is first');
});

test('A booking that moved and was then cancelled, or not used, shows the dates it had last', async () => {
  const { bill, pastBookings } = await import('../web/parts/hotel/reports.mjs');
  const hotel = await Hotel.open();
  const cancelled = await hotel.book({ from: 10, nights: 3 });
  await hotel.do('moveStay', { booking: cancelled, arrival: day(20), departure: day(22) });
  await hotel.do('cancelBooking', { booking: cancelled, reason: 'Changed their mind' });
  const missed = await hotel.book({ rooms: ['102'], from: 5, nights: 2 });
  await hotel.do('moveStay', { booking: missed, arrival: day(0), departure: day(1) });
  await hotel.do('markNoShow', { booking: missed, reason: 'Did not come' });
  const { rows } = await pastBookings(hotel.store);
  const listed = Object.fromEntries(rows.map((r) => [r.id, [r.state, r.Arrival, r.Departure]]));
  assert.deepEqual(listed, { [cancelled]: ['Cancelled', day(20), day(22)], [missed]: ['NoShow', day(0), day(1)] });
  const { booking } = await bill(hotel.store, { booking: cancelled });
  assert.deepEqual([booking.Arrival, booking.Departure], [day(20), day(22)]);
  const inRange = async (from, to) => (await pastBookings(hotel.store, { from: day(from), to: day(to) })).rows.map((r) => r.id);
  assert.deepEqual([await inRange(9, 12), await inRange(19, 21)], [[], [cancelled]]);
});
