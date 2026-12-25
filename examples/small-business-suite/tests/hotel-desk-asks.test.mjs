// What the desk asks of a booking: some rooms longer or shorter, a charge for a later day, the name of an event, and who eats in the morning.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { Hotel, day, refused, senior } from './hotel-helper.mjs';
import { activityLog, arrivals, dayReport, eventContract, inHouse, pastBookings } from '../web/parts/hotel/reports.mjs';
import { flat } from '../web/parts/hotel/commands/common.mjs';

const nightsOf = async (hotel, booking, code) => (await hotel.bill(booking)).nights.filter((n) => n.Room === hotel.ids[code]).map((n) => n.Night);
const notes = async (hotel) => (await activityLog(hotel.store, { from: day(0), to: day(40) })).rows.map((r) => [r.action, r.detail, r.approvedBy]).reverse();

test('One room of two stays longer from its own last night, and the other keeps its day', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '201'], nights: 2 });
  const longer = await hotel.do('extendStay', { booking, departure: day(4), rooms: [hotel.ids['201']] });
  assert.deepEqual([longer.nights, longer.change], [2, 4480]);
  assert.deepEqual([await nightsOf(hotel, booking, '101'), await nightsOf(hotel, booking, '201')], [[day(0), day(1)], [day(0), day(1), day(2), day(3)]]);
  // Room 101 follows from its own last night, and room 201 is left as it is.
  assert.equal((await hotel.do('extendStay', { booking, departure: day(4), rooms: [hotel.ids['101'], hotel.ids['201']] })).nights, 2);
  assert.equal((await hotel.totals(booking)).charges, 4 * 1120 + 4 * 2240);
  await refused(hotel.do('extendStay', { booking, departure: day(6), rooms: [hotel.ids['102']] }), /not on this booking/);
  await refused(hotel.do('extendStay', { booking, departure: day(6), rooms: [] }), /at least one room/);
});

test('One room of two leaves earlier, and nobody is left without a room in the middle', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '201'], from: 2, nights: 3 });
  const shorter = await hotel.do('shortenStay', { booking, departure: day(3), rooms: [hotel.ids['201']] });
  assert.deepEqual([shorter.nightsReleased, shorter.balance], [2, 3 * 1120 + 2240]);
  await refused(hotel.do('shortenStay', { booking, departure: day(2), rooms: [hotel.ids['201']] }), /Take the room off/);
  const apart = await hotel.book({ rooms: ['102'], from: 2, nights: 2 });
  await hotel.do('addRoom', { booking: apart, room: hotel.ids['201'], from: day(4), to: day(6) });
  await refused(hotel.do('shortenStay', { booking: apart, departure: day(3), rooms: [hotel.ids['102']] }), /Nobody would have a room on 5 Mar/);
});

test('A charge for a later day of the stay is a sale of that day', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.do('addCharge', { booking, item: hotel.ids.towel, qty: 2, date: day(2) });
  const sold = async (n) => (await dayReport(hotel.store, { date: day(n) })).chargesByKind.find((k) => k.kind === 'Item')?.total ?? 0;
  assert.deepEqual([await sold(0), await sold(2)], [0, 150]);
  await refused(hotel.do('addCharge', { booking, item: hotel.ids.towel, date: day(-1) }), /already over/);
  await refused(hotel.do('addCharge', { booking, item: hotel.ids.towel, date: day(3) }), /no room on 5 Mar/);
  await refused(hotel.do('addCharge', { booking, kind: 'LateCheckOut', unitPrice: 100, date: day(1) }), /later day/);
  const line = (await hotel.bill(booking)).lines.find((l) => l.Kind === 'Item');
  await hotel.do('voidCharge', { line: line.id, reason: 'Not wanted' });
  assert.equal((await hotel.totals(booking)).charges, 3360);
  assert.equal(await sold(2), 0);
});

test('The store itself refuses a charge for a day before the one it is written on', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.do('addCharge', { booking, item: hotel.ids.towel, date: day(1) });
  const line = flat((await hotel.store.list('folioLine', { where: { Kind: 'Item' } }))[0]);
  assert.deepEqual([line.BusinessDate, line.MadeOn], [day(1), day(0)]);
  const { rules } = (await import('./hotel-helper.mjs')).packageDocument.contentTypes.folioLine;
  assert.equal(rules.filter((r) => r.name === 'day-of-the-charge').length, 1);
  const { inTurn, turnsOf } = await import('../web/parts/shared/turns.mjs');
  const facts = { Booking: booking, Kind: 'Other', Description: 'Laundry', Qty: 1, UnitPrice: 50, TaxSetting: hotel.ids.tax, PriceIncludesVat: true, VatRate: 0.12, ServiceRate: 0, DiscountKind: 'None', MadeOn: day(0), Shift: hotel.ctx.shift };
  const write = async (more) => {
    const id = crypto.randomUUID();
    const seen = new Map([[booking, await turnsOf(hotel.store, booking)]]);
    const steps = inTurn(hotel.ctx, { bills: [booking], shifts: [] }, [{ op: 'create', contentType: 'folioLine', id, data: { ...facts, Key: id, ...more } }], seen);
    return hotel.store.batch(steps, { key: crypto.randomUUID() });
  };
  await write({ BusinessDate: day(2) });
  await assert.rejects(write({ BusinessDate: day(3) }), /later day of the stay/);
  await assert.rejects(write({ BusinessDate: day(-1) }), /day it is made/);
  await assert.rejects(write({ BusinessDate: day(2), Kind: 'LateCheckOut' }), /day it is made/);
});

test('The name of an event given with a hall that is added later is on the bill and the contract', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 2, nights: 3 });
  await hotel.do('addRoom', { booking, room: hotel.ids.HALL, from: day(3), to: day(4), eventName: 'Reunion' });
  assert.equal((await hotel.bill(booking)).booking.EventName, 'Reunion');
  await hotel.do('moveStay', { booking, arrival: day(10) });
  const paper = await eventContract(hotel.store, { booking });
  assert.deepEqual([paper.eventName, paper.eventDates], ['Reunion', { from: day(11), to: day(11) }]);
  const plain = await hotel.book({ rooms: ['102'], from: 2 });
  assert.equal((await eventContract(hotel.store, { booking: plain })).eventDates, null);
});

test('The list of the guests says who has breakfast in the morning', async () => {
  const hotel = await Hotel.open();
  const all = await hotel.book({ rooms: [{ room: '101', breakfast: true, extraBeds: 1 }], nights: 2, people: 3 });
  const some = await hotel.book({ rooms: [{ room: '102', breakfast: true }, '201'], nights: 2, people: 4 });
  await hotel.nextDay(1);
  const rows = Object.fromEntries((await inHouse(hotel.store, { date: day(1) })).rows.map((r) => [r.id, [r.breakfastRooms, r.extraBreakfasts, r.breakfasts]]));
  // Three guests, one of them in the extra bed without a breakfast of its own.
  assert.deepEqual(rows, { [all]: [['101'], 0, 2], [some]: [['102'], 0, null] });
  await hotel.do('setExtras', { booking: all, room: hotel.ids['101'], nights: [day(1)], extraBreakfasts: 1 });
  await hotel.nextDay(2);
  const [row] = (await inHouse(hotel.store, { date: day(2) })).rows.filter((r) => r.id === all);
  assert.deepEqual([row.extraBreakfasts, row.breakfasts], [1, 3]);
  assert.equal((await arrivals(hotel.store, { date: day(0) })).rows[0].breakfasts, 0);
});

test('The bookings of one customer', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 1 });
  await hotel.book({ rooms: ['102'], from: 1 });
  const { Customer } = (await hotel.bill(booking)).booking;
  assert.deepEqual((await pastBookings(hotel.store, { customer: Customer })).rows.map((r) => r.id), [booking]);
});

test('Every change that takes money off or gives up a booking leaves a note, with who agreed to it', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '102'], from: 2, nights: 2, discount: senior(2, 1) });
  await hotel.do('extendStay', { booking, departure: day(5) });
  await hotel.do('shortenStay', { booking, departure: day(4) });
  await hotel.do('removeRoom', { booking, room: hotel.ids['102'], reason: 'Friend stays home' });
  await hotel.do('changeRate', { booking, room: hotel.ids['101'], rate: hotel.ids.lowRate, reason: 'Low season' });
  await hotel.do('applyDiscount', { booking, discount: null });
  await hotel.clerkAtWork();
  await hotel.do('applyDiscount', { booking, discount: { kind: 'Promo', percentOff: 10 }, approvedBy: hotel.ids.Supervisor, reason: 'Opening offer' });
  await hotel.do('cancelBooking', { booking, reason: 'Ill' });
  const gone = await hotel.book({ rooms: ['201'], from: 0, checkInNow: false });
  await hotel.do('markNoShow', { booking: gone, reason: 'Never came' });
  // One of two is a senior: 1,120.00 is 1,000.00 without VAT. Half of it, 500.00, loses 60.00 VAT and 100.00 discount: 160.00 a night.
  assert.deepEqual(await notes(hotel), [
    ['Discount given', 'Senior, 4 charges: PHP 640.00 off', ''],
    ['Stay made longer', 'Until 7 Mar 2026, was 6 Mar 2026. PHP 1,920.00 more', ''],
    ['Stay made shorter', 'Until 6 Mar 2026, was 7 Mar 2026. PHP 1,920.00 less', ''],
    ['Room taken off', 'Room 102, 2 nights from 4 Mar 2026. PHP 1,920.00 less. Reason: Friend stays home', ''],
    // 1,008.00 is 900.00 without VAT: 450.00 loses 54.00 and 90.00, so 864.00 a night in place of 960.00.
    ['Price changed', 'Room 101, 2 nights: price Low season. PHP 192.00 less. Reason: Low season', ''],
    ['Discount taken off', '2 charges. PHP 288.00 more', ''],
    ['Discount given', 'Promo, 2 charges: PHP 201.60 off. Reason: Opening offer', 'Sol Cruz'],
    ['Booking cancelled', '4 Mar 2026 to 6 Mar 2026. PHP 1,814.40 less. Reason: Ill', ''],
    ['No show', '2 Mar 2026 to 3 Mar 2026. PHP 2,240.00 less. Reason: Never came', ''],
  ].map(([action, detail, by]) => [action, detail, by]));
});

test('A new discount takes the place of the old one, and the command says which one goes and what it was', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 1, nights: 2 });
  const give = (discount) => hotel.do('applyDiscount', { booking, discount: { kind: 'Manual', ...discount }, reason: 'Friend of the house' });
  const first = await give({ percentOff: 10 });
  assert.deepEqual([first.change, first.replaced], [-224, []]);
  const second = await give({ amountOff: 50 });
  // 10 percent of 1,120.00 is 112.00 on each of two nights. In its place 50.00 a night: 124.00 more to pay.
  assert.deepEqual([second.change, second.replaced], [124, [{ kind: 'Manual', percentOff: 10, amountOff: null, charges: 2, off: 224 }]]);
  assert.equal((await hotel.totals(booking)).charges, 2140);
  // Both at once: the percentage first, then the amount.
  assert.equal((await give({ percentOff: 10, amountOff: 50 })).change, -224);
  assert.equal((await hotel.totals(booking)).charges, 2 * (1120 - 112 - 50));
});
