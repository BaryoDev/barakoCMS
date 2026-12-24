import test from 'node:test';
import assert from 'node:assert/strict';
import { CLERK, Hotel, SUPERVISOR, day, refused, senior } from './hotel-helper.mjs';
import { arrivals, calendar, dayReport, departures, housekeeping, inHouse } from '../web/parts/hotel/reports.mjs';

const held = async (hotel, state = 'Held') => (await hotel.store.list('roomNight', { state })).map((n) => [n.data.Room, n.data.Night]).sort();

test('Booking holds one night and posts one charge for every room and night, dated by its night', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '201'], nights: 2, people: 3 });
  const { lines, booking: entry } = await hotel.bill(booking);
  assert.equal(lines.length, 4);
  assert.deepEqual(lines.map((l) => l.BusinessDate), [day(0), day(0), day(1), day(1)]);
  assert.deepEqual([entry.state, entry.nights, entry.rooms.sort()], ['InHouse', 4, ['101', '201']]);
  assert.equal((await held(hotel)).length, 4);
});

test('A taken room is refused by name and night, and nothing is saved', async () => {
  const hotel = await Hotel.open();
  await hotel.book({ nights: 2 });
  await refused(hotel.book({ rooms: ['102', '101'], from: 1, nights: 2 }), /Room 101 is taken on 3 Mar\./);
  assert.equal((await hotel.store.list('booking')).length, 1);
});

test('Two desks booking the same room at the same moment: one wins, the other saves nothing', async () => {
  const hotel = await Hotel.open();
  const results = await Promise.allSettled([hotel.book(), hotel.book()]);
  assert.deepEqual(results.map((r) => r.status).sort(), ['fulfilled', 'rejected']);
  assert.equal((await hotel.store.list('booking')).length, 1);
  assert.equal((await hotel.store.list('folioLine')).length, 1);
});

test('A stay longer than one batch holds is refused with what to do', async () => {
  const hotel = await Hotel.open();
  await refused(hotel.book({ nights: 46 }), /46 nights are too many to save at once\. Book until .* first, then make the stay longer/);
  assert.equal((await hotel.bill(await hotel.book({ nights: 45, deposit: { method: hotel.ids.Cash, amount: 1000 } }))).lines.length, 45);
});

test('Extra beds and breakfast are charged by the night', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: [{ room: '101', breakfast: true, extraBeds: 1 }], nights: 2, people: 3 });
  // 2 x (1,344.00 with breakfast + 350.00 for the bed) = 3,388.00.
  assert.equal((await hotel.totals(booking)).charges, 3388);
});

test('A room that is not clean cannot be given to a guest who comes in now', async () => {
  const hotel = await Hotel.open();
  await hotel.do('setRoomState', { room: hotel.ids['101'], state: 'Dirty' });
  await refused(hotel.book(), /Room 101 is not cleaned yet/);
  assert.ok(await hotel.book({ checkInNow: false }));
});

test('Moving to another room takes the nights from that day on and leaves the night slept where it was', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  hotel.at(1);
  await hotel.do('moveRoom', { booking, fromRoom: hotel.ids['101'], toRoom: hotel.ids['201'], from: day(1), keepPrice: false });
  // One night at 1,120.00 and two at 2,240.00.
  assert.equal((await hotel.totals(booking)).charges, 5600);
  assert.deepEqual(await held(hotel), [[hotel.ids['101'], day(0)], [hotel.ids['201'], day(1)], [hotel.ids['201'], day(2)]].sort());
  assert.equal((await housekeeping(hotel.store, { date: day(1) })).rows.find((r) => r.code === '101').state, 'Dirty');
  const { bars } = await calendar(hotel.store, { from: day(0), days: 7 });
  assert.deepEqual(bars.map((b) => [b.room, b.from, b.to]), [[hotel.ids['101'], day(0), day(1)], [hotel.ids['201'], day(1), day(3)]]);
});

test('Moving with the same price keeps the price and the senior discount', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2, discount: senior() });
  await hotel.do('moveRoom', { booking, fromRoom: hotel.ids['101'], toRoom: hotel.ids['201'], from: day(0), keepPrice: true });
  assert.equal((await hotel.totals(booking)).charges, 1600);
});

test('Leaving early gives up the nights not used and their charges, and the room can be sold again', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 4 });
  hotel.at(2);
  await refused(hotel.do('checkOut', { booking }), /PHP 2,240\.00 is still owed/);
  await hotel.pay(booking, 2240);
  const result = await hotel.do('checkOut', { booking });
  assert.deepEqual([result.nightsReleased, result.balance], [2, 0]);
  const { booking: entry, totals } = await hotel.bill(booking);
  assert.deepEqual([entry.state, entry.Departure, entry.BookedDeparture, totals.charges], ['CheckedOut', day(2), day(4), 2240]);
  await hotel.do('setRoomState', { room: hotel.ids['101'], state: 'Clean' });
  assert.ok(await hotel.do('book', { customer: { LastName: 'Next' }, rooms: [{ room: hotel.ids['101'] }], arrival: day(2), departure: day(3), adults: 1, checkInNow: true }));
});

test('A guest who leaves at four in the morning, before the shift is closed, pays for the night slept', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  hotel.at(0, '04:00', 1);
  await hotel.pay(booking, 1120);
  assert.equal((await hotel.do('checkOut', { booking })).nightsReleased, 0);
  assert.equal((await hotel.totals(booking)).charges, 1120);
});

test('A no show found the next day takes the finished night back today and frees the rest', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3, checkInNow: false });
  hotel.at(1);
  await hotel.do('markNoShow', { booking, reason: 'Did not come' });
  const { booking: entry, lines, voided, totals } = await hotel.bill(booking);
  assert.deepEqual([entry.state, totals.charges, voided.lines.length], ['NoShow', 0, 2]);
  assert.deepEqual(lines.map((l) => [l.BusinessDate, l.LineTotal]), [[day(0), 1120], [day(1), -1120]]);
  assert.equal((await held(hotel)).length, 0);
  assert.equal((await dayReport(hotel.store, { date: day(0) })).rooms.occupied, 0);
});

test('A cancelled booking frees its nights, owes nothing, and its deposit goes back once', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 2, deposit: { method: hotel.ids.Cash, amount: 1000 } });
  const { warnings, depositHeld } = await hotel.do('cancelBooking', { booking, reason: 'Trip put off' });
  assert.equal(depositHeld, 1000);
  assert.match(warnings[0], /PHP 1,000\.00 of deposit/);
  await hotel.do('returnDeposit', { booking, reason: 'Cancelled' });
  await refused(hotel.do('returnDeposit', { booking }), /No deposit is left/);
  const { totals, booking: entry } = await hotel.bill(booking);
  assert.deepEqual([entry.state, totals.charges, totals.balance, totals.depositHeld], ['Cancelled', 0, 0, 0]);
  assert.equal((await held(hotel)).length, 0);
});

test('A longer stay keeps price and discount; a shorter one gives nights up, but none that are over', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2, discount: senior() });
  await hotel.do('extendStay', { booking, departure: day(5) });
  assert.deepEqual([(await hotel.totals(booking)).charges, (await hotel.bill(booking)).booking.Departure], [4000, day(5)]);
  hotel.at(3);
  await refused(hotel.do('shortenStay', { booking, departure: day(2) }), /over cannot be given up/);
  await hotel.do('shortenStay', { booking, departure: day(4) });
  assert.equal((await hotel.totals(booking)).charges, 3200);
});

test('Only the owner or a supervisor checks out a guest who still owes, and only with a note', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  hotel.at(1).as(CLERK);
  await refused(hotel.do('checkOut', { booking, balanceNote: 'Company pays' }), /Only the owner or a supervisor/);
  hotel.as(SUPERVISOR);
  assert.equal((await hotel.do('checkOut', { booking, balanceNote: 'Company pays' })).balance, 1120);
  await hotel.do('reopenBooking', { booking, reason: 'Forgot the minibar' });
  assert.equal((await hotel.bill(booking)).booking.state, 'InHouse');
});

test('A room closed for repairs cannot be booked until it is opened again', async () => {
  const hotel = await Hotel.open();
  await hotel.do('blockRoom', { room: hotel.ids['101'], from: day(1), to: day(4), note: 'Paint' });
  await refused(hotel.book({ nights: 2 }), /taken on 3 Mar/);
  assert.deepEqual((await calendar(hotel.store, { from: day(0), days: 7 })).blocks, [{ room: hotel.ids['101'], from: day(1), to: day(4), note: 'Paint' }]);
  assert.equal((await hotel.do('unblockRoom', { room: hotel.ids['101'], from: day(1), to: day(4) })).nights, 3);
  assert.ok(await hotel.book({ nights: 2 }));
});

test('Arrivals, guests in the house and departures of a day', async () => {
  const hotel = await Hotel.open();
  const staying = await hotel.book({ nights: 2 });
  const leaving = await hotel.book({ rooms: ['102'], nights: 1 });
  const coming = await hotel.book({ rooms: ['201'], from: 1 });
  hotel.at(1);
  const ids = (list) => list.rows.map((r) => r.id);
  assert.deepEqual(ids(await arrivals(hotel.store, { date: day(1) })), [coming]);
  assert.deepEqual(ids(await departures(hotel.store, { date: day(1) })), [leaving]);
  assert.deepEqual(ids(await inHouse(hotel.store, { date: day(1) })).sort(), [staying, leaving].sort());
  assert.equal((await departures(hotel.store, { date: day(3) })).rows.filter((r) => r.overdue).length, 2);
});
