// A stay on other dates, worked out by hand. What belongs to a night goes with its number: the first night stays the first one.
// Room 101 and 102 cost 1,120.00 a night, room 201 costs 2,240.00, the hall 5,600.00, an extra bed 350.00. For one senior alone a night of 1,120.00
// is 800.00: 1,120.00 / 1.12 = 1,000.00, less 20 percent.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { Hotel, day, refused, senior } from './hotel-helper.mjs';
import { eventContract } from '../web/parts/hotel/reports.mjs';

const charges = async (hotel, booking) => (await hotel.bill(booking)).lines.filter((l) => !l.isReversal && !l.isReversed);
const onDays = async (hotel, booking) => (await charges(hotel, booking)).map((l) => [l.Night ?? l.BusinessDate, l.Description.split(',')[0], l.LineTotal]).sort((a, b) => (a.join() < b.join() ? -1 : 1));
const nightLine = async (hotel, booking, night, kind = 'Room') => (await charges(hotel, booking)).find((l) => l.Night === night && l.Kind === kind).id;
const beds = (hotel, booking, night, extraBeds) => hotel.do('setExtras', { booking, room: hotel.ids['101'], nights: [night], extraBeds });
const seniorOn = async (hotel, booking, night) => hotel.do('applyDiscount', { booking, discount: senior(), lines: [await nightLine(hotel, booking, night)], reason: 'Card shown' });
const rowsOf = ({ rows }) => rows.map((r) => [r.number, r.description.split(',')[0], r.from, r.to, r.was, r.now, r.why]);
const [one, bed] = [1120, 'Extra bed'];

test('1. One day later: the two extra beds stay on the first night', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 3 });
  await beds(hotel, booking, day(5), 2);
  // 3 x 1,120.00 + 2 x 350.00
  assert.equal((await hotel.totals(booking)).charges, 4060);
  const moved = await hotel.do('moveStay', { booking, arrival: day(6), departure: day(9) });
  assert.deepEqual([moved.change, moved.balance, (await hotel.totals(booking)).charges], [0, 4060, 4060]);
  assert.deepEqual(await onDays(hotel, booking), [[day(6), bed, 700], [day(6), 'Room 101', one], [day(7), 'Room 101', one], [day(8), 'Room 101', one]]);
  assert.deepEqual(rowsOf(moved), [
    [1, 'Room 101', day(5), day(6), one, one, 'moved'], [1, bed, day(5), day(6), 700, 700, 'moved'],
    [2, 'Room 101', day(6), day(7), one, one, 'moved'], [3, 'Room 101', day(7), day(8), one, one, 'moved'],
  ]);
});

test('2. Ten days later: the same stay comes to the same amount', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 3 });
  await beds(hotel, booking, day(5), 2);
  const moved = await hotel.do('moveStay', { booking, arrival: day(15) });
  assert.equal(moved.change, 0);
  assert.deepEqual(await onDays(hotel, booking), [[day(15), bed, 700], [day(15), 'Room 101', one], [day(16), 'Room 101', one], [day(17), 'Room 101', one]]);
});

test('3. One day earlier: a senior discount on the first night stays on the first night', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 3 });
  await seniorOn(hotel, booking, day(5));
  await hotel.clerkAtWork();
  const moved = await hotel.do('moveStay', { booking, arrival: day(4) });
  // 800.00 + 2 x 1,120.00
  assert.deepEqual([moved.change, moved.balance], [0, 3040]);
  assert.deepEqual(await onDays(hotel, booking), [[day(4), 'Room 101', 800], [day(5), 'Room 101', one], [day(6), 'Room 101', one]]);
});

test('4. Shorter at the end: the last night and its extra bed go', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 3 });
  await beds(hotel, booking, day(7), 1);
  const moved = await hotel.do('moveStay', { booking, arrival: day(5), departure: day(7) });
  // 3,710.00 less 1,120.00 and 350.00
  assert.deepEqual([moved.change, moved.balance], [-1470, 2240]);
  assert.deepEqual(rowsOf(moved).slice(2), [[3, 'Room 101', day(7), null, one, null, 'gone'], [3, bed, day(7), null, 350, null, 'gone']]);
});

test('5. Shorter at the beginning: the first night is still the first, and the last one goes', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 3 });
  await beds(hotel, booking, day(5), 1);
  await seniorOn(hotel, booking, day(7));
  // 1,470.00 + 1,120.00 + 800.00 = 3,390.00. The third night with its discount goes.
  const moved = await hotel.do('moveStay', { booking, arrival: day(6), departure: day(8) });
  assert.deepEqual([moved.change, moved.balance], [-800, 2590]);
  assert.deepEqual(await onDays(hotel, booking), [[day(6), bed, 350], [day(6), 'Room 101', one], [day(7), 'Room 101', one]]);
});

test('6. Longer at the end: the new night has the usual price, without the discount of the others', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 2, discount: senior() });
  const moved = await hotel.do('moveStay', { booking, arrival: day(5), departure: day(8) });
  // 2 x 800.00 + 1,120.00
  assert.deepEqual([moved.change, moved.balance], [1120, 2720]);
  assert.deepEqual(rowsOf(moved).at(-1), [3, 'Room 101', null, day(7), null, one, 'new']);
  assert.match(moved.warnings.join(' '), /new night has the usual price and no discount/);
});

test('7. Longer at the beginning: the extra bed of the first night goes to the new first day', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 2 });
  await beds(hotel, booking, day(5), 1);
  const moved = await hotel.do('moveStay', { booking, arrival: day(4), departure: day(7) });
  // 2,590.00 + 1,120.00
  assert.deepEqual([moved.change, moved.balance], [1120, 3710]);
  assert.deepEqual(await onDays(hotel, booking), [[day(4), bed, 350], [day(4), 'Room 101', one], [day(5), 'Room 101', one], [day(6), 'Room 101', one]]);
});

test('8. One of three rooms moves a day: only its own bed goes along', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '102', '201'], from: 5, nights: 3 });
  await beds(hotel, booking, day(5), 1);
  await hotel.do('setExtras', { booking, room: hotel.ids['102'], nights: [day(5)], extraBeds: 1 });
  // 3 x (1,120.00 + 1,120.00 + 2,240.00) + 2 x 350.00
  const moved = await hotel.do('moveStay', { booking, room: hotel.ids['102'], arrival: day(6), departure: day(9) });
  assert.deepEqual([moved.change, moved.balance], [0, 14140]);
  const extra = (await charges(hotel, booking)).filter((l) => l.Kind === 'ExtraBed').map((l) => [l.Night, l.Description]).sort();
  assert.deepEqual(extra, [[day(5), 'Extra bed, room 101'], [day(6), 'Extra bed, room 102']]);
  assert.deepEqual([...new Set(moved.rows.map((r) => r.room))], ['102']);
});

test('9. An agreed price of one night stays with that night, and is approved again', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 3 });
  const line = await nightLine(hotel, booking, day(6));
  await hotel.do('correctCharge', { booking, line, change: { unitPrice: 900 }, reason: 'Noise next door' });
  await hotel.clerkAtWork();
  await refused(hotel.do('moveStay', { booking, arrival: day(6) }), /owner or a supervisor/i);
  const moved = await hotel.do('moveStay', { booking, arrival: day(6), approvedBy: hotel.ids.Supervisor });
  // 1,120.00 + 900.00 + 1,120.00
  assert.deepEqual([moved.change, moved.balance], [0, 3140]);
  assert.deepEqual(await onDays(hotel, booking), [[day(6), 'Room 101', one], [day(7), 'Room 101', 900], [day(8), 'Room 101', one]]);
});

test('10. A free night stays the last one', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 3 });
  await hotel.do('correctCharge', { booking, line: await nightLine(hotel, booking, day(7)), change: { unitPrice: 0 }, reason: 'Three for two' });
  const moved = await hotel.do('moveStay', { booking, arrival: day(6) });
  assert.deepEqual([moved.change, moved.balance], [0, 2240]);
  assert.deepEqual(await onDays(hotel, booking), [[day(6), 'Room 101', one], [day(7), 'Room 101', one], [day(8), 'Room 101', 0]]);
});

test('11. A deposit stays held and a payment stays made', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 3 });
  await hotel.do('takeDeposit', { booking, method: hotel.ids.Cash, amount: 500 });
  await hotel.pay(booking, 3360);
  // All paid. One night less gives 1,120.00 back, and the deposit is not touched.
  const moved = await hotel.do('moveStay', { booking, arrival: day(6), departure: day(8) });
  const { totals } = await hotel.bill(booking);
  assert.deepEqual([moved.change, moved.balance, totals.paid, totals.depositHeld], [-1120, -1120, 3360, 500]);
  assert.match(moved.warnings.join(' '), /PHP 1,120\.00 was paid too much/);
});

test('12. Over 29 February: the leap day is a night like the others', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.do('book', { customer: { LastName: 'Sample' }, rooms: [{ room: hotel.ids['101'] }], arrival: '2028-02-27', departure: '2028-03-01', source: 'WalkIn' }).then((made) => made.booking);
  await beds(hotel, booking, '2028-02-29', 1);
  const moved = await hotel.do('moveStay', { booking, arrival: '2028-02-28' });
  assert.deepEqual([moved.departure, moved.change, moved.balance], ['2028-03-02', 0, 3710]);
  assert.deepEqual(await onDays(hotel, booking), [['2028-02-28', 'Room 101', one], ['2028-02-29', 'Room 101', one], ['2028-03-01', bed, 350], ['2028-03-01', 'Room 101', one]]);
});

test('13. A deduction from the first night goes with it', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 3 });
  await hotel.do('addCharge', { booking, kind: 'Deduction', unitPrice: 200, description: 'No hot water', takenFrom: await nightLine(hotel, booking, day(5)), reason: 'Promised' });
  await hotel.clerkAtWork();
  const moved = await hotel.do('moveStay', { booking, arrival: day(6) });
  // 3 x 1,120.00 less 200.00
  assert.deepEqual([moved.change, moved.balance], [0, 3160]);
  const off = (await charges(hotel, booking)).find((l) => l.Kind === 'Deduction');
  assert.equal(off.TakenFrom, await nightLine(hotel, booking, day(6)));
});

test('14. Everything from the price list: the agreed price goes too. Same as before: it stays', async () => {
  const hotel = await Hotel.open();
  const agreed = { rooms: [{ room: '101', price: 900 }], from: 5, nights: 3, reason: 'Friend of the house' };
  const booking = await hotel.book(agreed);
  const listed = await hotel.do('moveStay', { booking, arrival: day(6), listPrice: true });
  // From 3 x 900.00 to 3 x 1,120.00
  assert.deepEqual([listed.change, listed.balance], [660, 3360]);
  assert.deepEqual(listed.rows.map((r) => [r.was, r.now, r.why]), [1, 2, 3].map(() => [900, one, 'list']));
  const other = await hotel.book({ ...agreed, from: 15 });
  assert.deepEqual([(await hotel.do('moveStay', { booking: other, arrival: day(16), keepPrice: true })).change, (await hotel.totals(other)).charges], [0, 2700]);
});

test('A night that stays the same is not given up', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 5, nights: 3 });
  const before = (await hotel.bill(booking)).nights.map((n) => n.id);
  await hotel.do('moveStay', { booking, arrival: day(6) });
  const after = (await hotel.bill(booking)).nights.map((n) => n.id);
  assert.deepEqual([after[0], after[1]], [before[1], before[2]]);
});

const party = async (hotel) => {
  const id = crypto.randomUUID();
  await hotel.store.batch([{ op: 'create', contentType: 'hotelPackage', id, data: { Name: 'Party', Price: 15000, GuestsIncluded: 30, ExtraGuestPrice: 350 } }], { key: id });
  return id;
};
const dated = async (hotel, booking) => (await charges(hotel, booking)).filter((l) => !l.RoomNight).map((l) => [l.BusinessDate, l.Description, l.LineTotal]).sort((a, b) => (a.join() < b.join() ? -1 : 1));

test('The package and the items of an event go with it, on the bill and on the contract', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['HALL'], from: 6, nights: 2, eventName: 'Reunion' });
  await hotel.do('addCharge', { booking, package: await party(hotel), guests: 32, date: day(6) });
  await hotel.do('addCharge', { booking, item: hotel.ids.towel, qty: 2, date: day(7) });
  await hotel.clerkAtWork();
  const moved = await hotel.do('moveStay', { booking, arrival: day(7) });
  // 2 x 5,600.00 + 15,000.00 + 2 x 350.00 + 2 x 75.00
  assert.deepEqual([moved.change, moved.balance], [0, 27050]);
  assert.deepEqual(await dated(hotel, booking), [[day(7), 'Party, extra guests', 700], [day(7), 'Party', 15000], [day(8), 'Extra towel', 150]]);
  const paper = await eventContract(hotel.store, { booking });
  assert.deepEqual([paper.eventDates, paper.packages.map((p) => p.date)], [{ from: day(7), to: day(8) }, [day(7), day(7)]]);
  assert.deepEqual(rowsOf(moved).filter(([number]) => number === null).map(([, , ...rest]) => rest).sort(), [[day(6), day(7), 15000, 15000, 'day'], [day(6), day(7), 700, 700, 'day'], [day(7), day(8), 150, 150, 'day']]);
  assert.deepEqual(moved.warnings, []);
});

test('A charge that is in the books already, or whose day is gone, stays and is named', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['HALL'], from: 1, nights: 2, eventName: 'Reunion' });
  await hotel.do('addCharge', { booking, kind: 'Other', description: 'Flowers', unitPrice: 500, date: day(1) });
  await hotel.do('addCharge', { booking, kind: 'Other', description: 'Cake', unitPrice: 900, date: day(2) });
  await hotel.nextDay(2);
  const moved = await hotel.do('moveStay', { booking, arrival: day(8), departure: day(9) });
  assert.deepEqual(await dated(hotel, booking), [[day(1), 'Flowers', 500], [day(2), 'Cake', 900]]);
  assert.deepEqual(moved.rows.filter((r) => r.number === null).map((r) => [r.description, r.why]).sort(), [['Cake', 'no day'], ['Flowers', 'posted']]);
  assert.match(moved.warnings.join(' '), /Flowers of 3 Mar.* is in the books already and stays/);
  assert.match(moved.warnings.join(' '), /Cake stays on 4 Mar/);
});

test('With rooms beside it, a hall that moves alone takes its package along, and a room does not', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '102'], from: 5, nights: 4 });
  await hotel.do('addRoom', { booking, room: hotel.ids.HALL, from: day(6), to: day(7), eventName: 'Reunion' });
  await hotel.do('addCharge', { booking, package: await party(hotel), date: day(6) });
  await hotel.do('moveStay', { booking, room: hotel.ids.HALL, arrival: day(7) });
  assert.deepEqual(await dated(hotel, booking), [[day(7), 'Party', 15000]]);
  await hotel.do('moveStay', { booking, room: hotel.ids['102'], arrival: day(6) });
  assert.deepEqual(await dated(hotel, booking), [[day(7), 'Party', 15000]]);
});

test('What changes is listed room by room, whatever the order they were booked in', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['201', '102', '101'], from: 1, nights: 2 });
  const { rows } = await hotel.do('moveStay', { booking, arrival: day(3), departure: day(5) });
  assert.deepEqual(rows.map((r) => [r.room, r.number]), [['101', 1], ['101', 2], ['102', 1], ['102', 2], ['201', 1], ['201', 2]]);
});
