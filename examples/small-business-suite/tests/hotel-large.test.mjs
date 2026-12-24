// Long stays and groups. The store keeps at most 100 steps in one save, so a larger bill is made and ended in saves that are each complete.
import test from 'node:test';
import assert from 'node:assert/strict';
import { tooBig } from '../web/parts/hotel/commands.mjs';
import { roomRevenue } from '../web/parts/hotel/reports.mjs';
import { OWNER, Hotel, day, refused, senior } from './hotel-helper.mjs';

const ROOMS = Array.from({ length: 11 }, (_, i) => `R${i + 1}`);
async function largeHotel() {
  const hotel = (await Hotel.open()).as(OWNER);
  const steps = ROOMS.map((Code) => ({ op: 'create', contentType: 'room', id: (hotel.ids[Code] = crypto.randomUUID()), data: { Code, RoomType: hotel.ids.standard } }));
  await hotel.store.batch(steps, { key: crypto.randomUUID() });
  return hotel;
}
const entries = async (hotel) => Promise.all(['booking', 'customer', 'roomNight', 'folioLine'].map(async (type) => (await hotel.store.list(type)).length));

test('A guest for a month is booked, checked in, given a discount and cancelled in one step each', async () => {
  const hotel = await largeHotel();
  const booking = await hotel.book({ nights: 31 });
  // 31 x 1,120.00 = 34,720.00, and 31 x 800.00 = 24,800.00 for a senior.
  assert.equal((await hotel.totals(booking)).charges, 34720);
  await hotel.do('applyDiscount', { booking, discount: senior() });
  assert.equal((await hotel.totals(booking)).charges, 24800);
  const later = await hotel.book({ rooms: ['102'], nights: 31, checkInNow: false });
  assert.equal((await hotel.do('cancelBooking', { booking: later, reason: 'Trip off' })).nightsReleased, 31);
});

test('Ten rooms for a week go on one bill: the command says how many rooms come first, and nothing is kept of the attempt', async () => {
  const hotel = await largeHotel();
  const before = await entries(hotel);
  await refused(hotel.book({ rooms: ROOMS.slice(0, 10), nights: 7 }), /10 rooms for 7 nights are too much.*Save 6 of the rooms first, then open the bill and add the other 4 there/);
  assert.deepEqual(await entries(hotel), before);

  const booking = await hotel.book({ rooms: ROOMS.slice(0, 6), nights: 7 });
  for (const room of ROOMS.slice(6, 10)) await hotel.do('addRoom', { booking, room: hotel.ids[room] });
  // 10 x 7 x 1,120.00 = 78,400.00.
  assert.equal((await hotel.totals(booking)).charges, 78400);
  await hotel.pay(booking, 78400);
  hotel.at(7);
  await hotel.do('checkOut', { booking });
  assert.equal((await hotel.bill(booking)).booking.state, 'CheckedOut');
});

test('A group that is called off is ended room by room and then cancelled', async () => {
  const hotel = await largeHotel();
  const booking = await hotel.book({ rooms: ROOMS.slice(0, 6), nights: 7, checkInNow: false });
  for (const room of ROOMS.slice(6, 10)) await hotel.do('addRoom', { booking, room: hotel.ids[room] });
  await refused(hotel.do('cancelBooking', { booking, reason: 'Trip off' }), /too many nights to end in one step\. Take rooms off it one by one/);
  assert.equal((await hotel.bill(booking)).nights.length, 70);
  for (const room of ROOMS.slice(4, 10)) await hotel.do('removeRoom', { booking, room: hotel.ids[room], reason: 'Trip off' });
  await hotel.do('cancelBooking', { booking, reason: 'Trip off' });
  assert.equal((await hotel.totals(booking)).charges, 0);
  assert.equal((await hotel.store.list('roomNight', { state: 'Held' })).length, 0);
});

test('A guest for a month moves to another room in two steps, the last nights first', async () => {
  const hotel = await largeHotel();
  const booking = await hotel.book({ nights: 31 });
  const move = (from) => hotel.do('moveRoom', { booking, fromRoom: hotel.ids['101'], toRoom: hotel.ids.R1, from, keepPrice: true });
  // Four steps a night and ten around them: 22 nights fit, so 31 nights start again at the tenth.
  await refused(move(day(0)), /31 nights are too many to move in one step\. Move the nights from 11 Mar.* on first/);
  assert.equal((await move(day(9))).nights, 22);
  assert.equal((await move(day(0))).nights, 9);
  const { nights, totals } = await hotel.bill(booking);
  assert.deepEqual([nights.length, new Set(nights.map((n) => n.Room)).size, totals.charges], [31, 1, 34720]);
});

test('What the screen says beforehand is what the store keeps: every size that fits is saved, and one more is not', async () => {
  const both = { extraBeds: 1, extraBreakfasts: 1 };
  // Nights with everything around them: a new guest, a deposit and the check-in.
  const most = [[1, {}, 45], [1, { extraBeds: 1 }, 30], [1, both, 23], [2, {}, 22], [2, both, 11], [5, {}, 8], [10, {}, 4], [10, both, 2]];
  for (const [count, extras, nights] of most) {
    const hotel = await largeHotel();
    const rooms = ROOMS.slice(0, count).map((room) => ({ room, ...extras }));
    const asked = (n) => tooBig({ rooms, arrival: day(0), departure: day(n), checkInNow: true });
    assert.equal(asked(nights), '', `${count} rooms, ${nights} nights`);
    assert.notEqual(asked(nights + 1), '', `${count} rooms, ${nights + 1} nights`);
    await hotel.book({ rooms, nights, deposit: { method: hotel.ids.Cash, amount: 100 } });
  }
});

test('The extras of a room stand beside its revenue, and the parts add up to the whole', async () => {
  const hotel = await largeHotel();
  const one = await hotel.book({ rooms: [{ room: '101', extraBeds: 1, extraBreakfasts: 1 }], people: 3 });
  const two = await hotel.book({ rooms: ['102', '201'] });
  await hotel.do('addCharge', { booking: one, kind: 'LateCheckOut', unitPrice: 560 });
  await hotel.do('addCharge', { booking: two, kind: 'LateCheckOut', unitPrice: 300 });
  await hotel.do('addCharge', { booking: one, kind: 'Restaurant', description: 'Lunch', unitPrice: 250 });
  const report = await roomRevenue(hotel.store, { from: day(0), to: day(0) });
  // Room 101: bed 350.00, breakfast 180.00 and late 560.00 = 1,090.00. The other late check-out is for two rooms. Lunch is no extra of a room.
  assert.deepEqual([report.revenue, report.extras], [4480, 1390]);
  const extras = (rows, name) => rows.filter((row) => row.extras !== 0).map((row) => [row[name], row.extras]);
  assert.deepEqual(extras(report.byRoom, 'room'), [['101', 1090], ['Not one room', 300]]);
  assert.deepEqual(extras(report.byType, 'type'), [['Standard', 1090], ['Not one room', 300]]);
  for (const rows of [report.byRoom, report.byType]) assert.equal(rows.reduce((sum, row) => sum + row.revenue, 0), 4480);
});

test('A shift that has no number yet is named in words', async () => {
  const hotel = await Hotel.open();
  const { store } = hotel;
  const without = (entry) => { const { Number: _, ...data } = entry.data; return { ...entry, data }; };
  hotel.store = new Proxy(store, { get(target, name) {
    const own = target[name];
    if (name === 'list') return async (...asked) => { const found = await target.list(...asked); return Object.assign(found.map(without), { total: found.total, capped: found.capped }); };
    if (name === 'get') return async (id) => { const entry = await target.get(id); return entry && without(entry); };
    return typeof own === 'function' ? own.bind(target) : own;
  } });
  const { shift } = hotel.ctx;
  await refused(hotel.do('openShift', { drawer: 'Front', openingCash: 0 }), /Drawer Front already has an open shift, number follows\. Close it first\./);
  await hotel.do('closeShift', { shift, counted: { cash: 1000 } });
  await refused(hotel.do('closeShift', { shift, counted: { cash: 1000 } }), /This shift, number follows, is already closed\./);
});
