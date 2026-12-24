// A finished day never changes, and one room has one guest.
import test from 'node:test';
import assert from 'node:assert/strict';
import { dayReport, guestLedger } from '../web/parts/hotel/reports.mjs';
import { CLERK, Hotel, OWNER, day, refused, senior } from './hotel-helper.mjs';

const REPORTED = async (hotel, n) => JSON.stringify([await dayReport(hotel.store, { date: day(n) }), await guestLedger(hotel.store, { date: day(n) })]);

test('Whatever is done on later days, the reports of a finished day stay the same to the letter', async () => {
  const hotel = await Hotel.open();
  const [leaving, staying, late, never] = [
    await hotel.book({ nights: 1 }), await hotel.book({ rooms: ['102'], nights: 4 }), await hotel.book({ rooms: ['201'], nights: 3, checkInNow: false }), await hotel.book({ rooms: ['HALL'], nights: 1, checkInNow: false }),
  ];
  await hotel.pay(leaving, 1120);
  await hotel.nextDay(1);
  const first = await REPORTED(hotel, 0);
  assert.equal(JSON.parse(first)[0].arrivals.length, 4);
  assert.equal(JSON.parse(first)[0].rooms.occupied, 2);

  await hotel.do('checkIn', { booking: late });
  await hotel.do('markNoShow', { booking: never, reason: 'Did not come' });
  await hotel.do('checkOut', { booking: leaving });
  await hotel.do('changeRate', { booking: staying, room: hotel.ids['102'], price: 900, reason: 'Agreed' });
  await hotel.do('applyDiscount', { booking: staying, discount: senior() });
  await hotel.do('moveRoom', { booking: staying, fromRoom: hotel.ids['102'], toRoom: hotel.ids['101'] }).catch((error) => assert.match(error.message, /not cleaned/));
  await hotel.nextDay(2);
  const second = await REPORTED(hotel, 1);
  assert.equal(await REPORTED(hotel, 0), first);

  await hotel.do('reopenBooking', { booking: leaving, reason: 'Forgot the minibar' });
  await hotel.do('addCharge', { booking: leaving, item: hotel.ids.towel });
  await hotel.pay(leaving, 75);
  await hotel.do('checkOut', { booking: leaving });
  await hotel.do('extendStay', { booking: staying, departure: day(6) });
  await hotel.do('shortenStay', { booking: late, departure: day(2) });
  assert.equal(await REPORTED(hotel, 0), first);
  assert.equal(await REPORTED(hotel, 1), second);
});

const roomUses = async (hotel) => (await hotel.store.list('roomUse', { state: 'In' })).map((use) => use.data.Room).sort();
const batch = (hotel, steps) => hotel.store.batch(steps, { key: crypto.randomUUID() });

test('The store refuses a second guest in a room, also when no command is used', async () => {
  const hotel = await Hotel.open();
  await hotel.book({ nights: 1 });
  const next = await hotel.book({ from: 1, nights: 1, checkInNow: false });
  await hotel.nextDay(1);
  await refused(hotel.do('checkIn', { booking: next }), /still checked in to room 101/);
  const [night] = await hotel.store.list('roomNight', { where: { Booking: next } });
  const use = { op: 'create', contentType: 'roomUse', id: crypto.randomUUID(), data: { Room: hotel.ids['101'], Booking: next, RoomNight: night.id } };
  const enter = (RoomTaken) => ({ op: 'transition', id: next, transition: 'CheckIn', data: { ActualIn: hotel.ctx.now.toISOString(), Staying: true, RoomTaken } });
  await assert.rejects(batch(hotel, [use, enter(use.id)]), { status: 409 });
  await assert.rejects(batch(hotel, [enter(undefined)]), { status: 400 });
  await assert.rejects(batch(hotel, [{ ...use, data: { ...use.data, Room: hotel.ids['102'] } }]), /held for them/);
  assert.deepEqual(await roomUses(hotel), [hotel.ids['101']]);
});

test('Two clerks who check in to the same room at the same moment: one is refused', async () => {
  const hotel = await Hotel.open();
  const old = await hotel.book({ nights: 1 });
  await hotel.pay(old, 1120);
  await hotel.nextDay(1);
  await hotel.do('checkOut', { booking: old });
  await hotel.do('setRoomState', { room: hotel.ids['101'], state: 'Clean' });
  assert.deepEqual(await roomUses(hotel), []);
  const next = await hotel.book({ from: 1, nights: 1, checkInNow: false });
  const { checkIn } = await import('../web/parts/hotel/commands.mjs');
  const both = await Promise.all([1, 2].map(() => checkIn(hotel.store, { booking: next }, hotel.ctx)));
  const answers = await Promise.allSettled(both.map(({ steps, key }) => hotel.store.batch(steps, { key })));
  assert.deepEqual(answers.map((a) => a.status), ['fulfilled', 'rejected']);
});

test('A guest who moves frees the old room, and one who was to move by now is not in the way', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.do('moveRoom', { booking, fromRoom: hotel.ids['101'], toRoom: hotel.ids['102'] });
  assert.deepEqual(await roomUses(hotel), [hotel.ids['102']]);
  await hotel.do('moveRoom', { booking, fromRoom: hotel.ids['102'], toRoom: hotel.ids['201'], from: day(1) });
  await hotel.nextDay(1);
  const other = await hotel.book({ rooms: ['102'], from: 1, checkInNow: true });
  const [use] = await hotel.store.list('roomUse', { where: { Room: hotel.ids['102'] }, state: 'In' });
  assert.equal(use.data.Booking, other);
});

test('A hall is free for the next event although the last one was never checked out', async () => {
  const hotel = await Hotel.open();
  await hotel.book({ rooms: ['HALL'] });
  await hotel.nextDay(1);
  assert.ok(await hotel.book({ rooms: ['HALL'], from: 1, checkInNow: true }));
});

test('A breakfast below the price list and a room charge by hand need approval, a breakfast at the list price does not', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  hotel.as(CLERK);
  await hotel.do('addCharge', { booking, kind: 'ExtraBreakfast', unitPrice: 180 });
  await refused(hotel.do('addCharge', { booking, kind: 'ExtraBreakfast', unitPrice: 100 }), /approval/);
  await refused(hotel.do('addCharge', { booking, kind: 'Room', description: 'Extra night', unitPrice: 5000 }), /approval/);
  await hotel.do('addCharge', { booking, kind: 'Room', description: 'Extra night', unitPrice: 5000, approvedBy: hotel.ids.Owner });
  assert.equal((await hotel.totals(booking)).charges, 1120 + 180 + 5000);
});

test('A night whose charge was taken off costs the list price when the stay is made longer', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: [{ room: '101', price: 500 }] });
  const { lines } = await hotel.as(OWNER).bill(booking);
  await hotel.do('voidCharge', { line: lines[0].id, reason: 'Leak in the room' });
  await hotel.do('extendStay', { booking, departure: day(2) });
  assert.equal((await hotel.totals(booking)).charges, 1120);
});

test('A guest who is late in one room keeps it although another room of the same bill is booked for longer', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '102'], nights: 3 });
  await hotel.do('removeRoom', { booking, room: hotel.ids['101'], nights: [day(1), day(2)], reason: 'One leaves early' });
  await hotel.nextDay(1);
  await refused(hotel.book({ rooms: ['101'], from: 1, checkInNow: true }), /is still checked in to room 101/);
});

test('The key of a room that is over comes back once, and the last room of a stay only at check-out', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '102'], nights: 1 });
  await hotel.nextDay(1);
  const giveBack = (room) => hotel.do('removeRoom', { booking, room: hotel.ids[room], reason: 'The key is back' });
  const { nightsReleased } = await giveBack('102');
  assert.equal(nightsReleased, 0);
  assert.deepEqual(await roomUses(hotel), [hotel.ids['101']]);
  await refused(giveBack('102'), /already given back/);
  await refused(giveBack('101'), /Check the guest out instead/);
  assert.equal((await hotel.bill(booking)).lines.length, 2);
});
