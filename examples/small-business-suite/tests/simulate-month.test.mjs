// One made-up month in a forty-room hotel, checked every evening against a record of its own. tools/simulate-year.mjs runs longer.
// Whatever a longer run found has a small test of its own below. What is still wrong is marked todo there and left out of the month by name.
import test from 'node:test';
import assert from 'node:assert/strict';
import { simulate } from '../tools/simulate-year.mjs';
import { dayReport } from '../web/parts/hotel/reports.mjs';
import { CLERK, Hotel, OWNER, day } from './hotel-helper.mjs';

const KNOWN = [];

test('A month at the desk comes out the same in the bills, the reports and the books', async () => {
  const month = await simulate({ seed: 5, days: 31, pace: 0.4, lookBack: 0, ledgerEvery: 7, skip: KNOWN });
  const { offset, commandsRun, record, findings } = month;
  const told = [...findings.values()].map(({ kind, date, detail }) => `${date} ${kind}: ${detail}`);
  assert.equal(offset, 31, told.join('\n'));
  const least = { bookings: 100, lines: 400, payments: 150, shifts: 62, days: 31 };
  for (const [name, count] of Object.entries(least)) assert.ok(record[name].size >= count, `only ${record[name].size} ${name}`);
  assert.ok(commandsRun >= 700 && record.counts.refused >= 100, `${commandsRun} commands, ${record.counts.refused} mistakes`);
  for (const name of ['checkIn', 'checkOut', 'moveRoom', 'extendStay', 'shortenStay', 'refundPayment', 'useDeposit', 'returnDeposit', 'markNoShow', 'cancelBooking', 'postDay']) {
    assert.ok(record.counts[name] > 0, `${name} never ran`);
  }
  assert.deepEqual(told, []);
});

const lists = async (hotel, date) => {
  const { rooms, arrivals, departures, inHouse } = await dayReport(hotel.store, { date });
  return { occupied: rooms.occupied, arrivals: arrivals.length, departures: departures.length, inHouse: inHouse.length };
};

test('A guest who comes a day late does not change the report of the finished day', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2, checkInNow: false });
  const before = await lists(hotel, day(0));
  await hotel.nextDay(1);
  await hotel.do('checkIn', { booking });
  assert.deepEqual(await lists(hotel, day(0)), before);
});

test('A no show marked the next morning stays in the arrivals of the finished day', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2, checkInNow: false });
  const before = await lists(hotel, day(0));
  await hotel.nextDay(1);
  await hotel.do('markNoShow', { booking, reason: 'Did not come' });
  assert.deepEqual(await lists(hotel, day(0)), before);
});

test('A stay made longer a day late does not change the occupancy of the finished day', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 1 });
  await hotel.nextDay(1);
  const before = await lists(hotel, day(1));
  await hotel.nextDay(2);
  await hotel.do('extendStay', { booking, departure: day(3) });
  assert.deepEqual(await lists(hotel, day(1)), before);
});

test('A guest who overstayed is among the departures of the day they left', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 1 });
  await hotel.pay(booking, 1120);
  await hotel.nextDay(1);
  await hotel.nextDay(2);
  await hotel.do('checkOut', { booking });
  assert.equal((await lists(hotel, day(2))).departures, 1);
});

test('A guest cannot check in to a room whose guest has not left', async () => {
  const hotel = await Hotel.open();
  await hotel.book({ nights: 1 });
  await hotel.nextDay(1);
  await assert.rejects(hotel.book({ from: 1, nights: 1, checkInNow: true }), { name: 'CommandError' });
});

test('A night that was slept is still charged when the stay is made shorter after midnight', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.nextDay(1);
  hotel.at(1, '01:30', 2);
  await hotel.do('shortenStay', { booking, departure: day(1) }).catch(() => {});
  assert.ok((await hotel.totals(booking)).charges >= 2240, 'the night from day 1 to day 2 was given away');
});

test('A longer stay is charged also when the night before it is on another bill', async () => {
  const hotel = await Hotel.open();
  const [booking, other] = [await hotel.book({ nights: 1 }), await hotel.book({ rooms: ['102'], nights: 2 })];
  await hotel.nextDay(1);
  const [{ id: line }] = await hotel.store.list('folioLine', { where: { Booking: booking } });
  await hotel.do('transferCharge', { line, toBooking: other, reason: 'The other guest pays' });
  await hotel.do('extendStay', { booking, departure: day(2) });
  assert.equal((await hotel.totals(booking)).charges, 1120);
});

test('The price can be changed after a move to a better room at the old price', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  await hotel.do('moveRoom', { booking, fromRoom: hotel.ids['101'], toRoom: hotel.ids['201'], keepPrice: true });
  await hotel.do('changeRate', { booking, room: hotel.ids['201'], price: 1500, reason: 'Agreed' });
  assert.equal((await hotel.totals(booking)).charges, 3000);
});

test('A breakfast can be charged at the desk', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await hotel.do('addCharge', { booking, kind: 'ExtraBreakfast', unitPrice: 180 });
  assert.equal((await hotel.totals(booking)).charges, 1300);
});

test('A night added after the senior rate changed has the new rate', async () => {
  const hotel = await Hotel.open();
  const discount = { kind: 'Senior', people: 1, entitled: 1, ids: ['OSCA-1'], names: ['Ana Sample'] };
  const booking = await hotel.book({ nights: 1, discount });
  const { data } = await hotel.store.get(hotel.ids.tax);
  await hotel.as(OWNER).store.batch([{ op: 'create', contentType: 'taxSetting', id: crypto.randomUUID(), data: { ...data, EffectiveFrom: day(1), SeniorRate: 0.3 } }], { key: crypto.randomUUID() });
  await hotel.as(CLERK).do('extendStay', { booking, departure: day(2) });
  // 1,120.00 less VAT is 1,000.00: 800.00 on the first night, 700.00 on the second
  assert.equal((await hotel.totals(booking)).charges, 1500);
});

test('A charge that ends on half a centavo can be taken back the next day', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  // 0.5 of 100.01 is 50.005, kept as 50.01
  const { line } = await hotel.do('addCharge', { booking, kind: 'Other', description: 'Laundry', qty: 0.5, unitPrice: 100.01 });
  await hotel.nextDay(1);
  await hotel.as(OWNER).do('voidCharge', { line, reason: 'Wrong guest' });
  assert.equal((await hotel.totals(booking)).charges, 2240);
});

const twoRoomsOneOver = async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101'], nights: 3 });
  await hotel.do('addRoom', { booking, room: hotel.ids['102'], from: day(0), to: day(1) });
  await hotel.nextDay(1);
  return { hotel, booking };
};

test('A second room whose nights are over is still taken until its key comes back', async () => {
  const { hotel } = await twoRoomsOneOver();
  await assert.rejects(hotel.book({ rooms: ['102'], from: 1 }).then((booking) => hotel.do('checkIn', { booking })), /still checked in to room 102/);
});

test('A second room whose nights are over can be given back while the guest stays in the first', async () => {
  const { hotel, booking } = await twoRoomsOneOver();
  await hotel.do('removeRoom', { booking, room: hotel.ids['102'], reason: 'The key is back' });
  await hotel.do('setRoomState', { room: hotel.ids['102'], state: 'Clean' });
  await hotel.do('checkIn', { booking: await hotel.book({ rooms: ['102'], from: 1 }) });
});
