import test from 'node:test';
import assert from 'node:assert/strict';
import { CLERK, Hotel, SUPERVISOR, day, refused, senior } from './hotel-helper.mjs';
import { eventContract, registrationCard } from '../web/parts/hotel/reports.mjs';

const nightsOf = async (hotel, booking) => (await hotel.store.list('roomNight', { where: { Booking: booking }, state: 'Held' })).map((n) => n.data).sort((a, b) => a.Night.localeCompare(b.Night));
const nameOf = (hotel, id) => Object.keys(hotel.ids).find((name) => hotel.ids[name] === id);

test('A second room is added for part of the stay, and taken off again with its charges', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  const added = await hotel.do('addRoom', { booking, room: hotel.ids['201'], from: day(1) });
  assert.deepEqual([added.nights, added.total, (await hotel.totals(booking)).charges], [2, 4480, 3 * 1120 + 2 * 2240]);
  await refused(hotel.do('addRoom', { booking, room: hotel.ids['201'] }), /Room 201 is taken/);
  await refused(hotel.do('addRoom', { booking, room: hotel.ids['102'], from: day(-1) }), /already over/);
  const off = await hotel.do('removeRoom', { booking, room: hotel.ids['201'], reason: 'Friends did not come' });
  assert.deepEqual([off.nightsReleased, off.balance], [2, 3360]);
  await refused(hotel.do('removeRoom', { booking, room: hotel.ids['101'], reason: 'x' }), /Check the guest out instead/);
  await refused(hotel.do('removeRoom', { booking, room: hotel.ids['102'], reason: 'x' }), /Room 102 is not on this booking/);
});

test('A function room is added to a room booking for its own day, and one of its days can be given up', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.do('addRoom', { booking, room: hotel.ids.HALL, from: day(1), to: day(3) });
  const { lines } = await hotel.bill(booking);
  assert.deepEqual(lines.filter((l) => l.Kind === 'Function').map((l) => [l.Night, l.LineTotal]), [[day(1), 5600], [day(2), 5600]]);
  const off = await hotel.do('removeRoom', { booking, room: hotel.ids.HALL, nights: [day(2)], reason: 'One day is enough' });
  assert.deepEqual([off.nightsReleased, off.balance], [1, 3360 + 5600]);
});

test('A room given up while the guest is in the house is sent to be cleaned', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '102'], nights: 2 });
  await hotel.do('removeRoom', { booking, room: hotel.ids['102'], reason: 'One room is enough' });
  await refused(hotel.book({ rooms: ['102'] }), /Room 102 is not cleaned yet/);
});

test('Breakfast is put on for one night only: the night is held again and pays the difference', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  const changed = await hotel.do('setBreakfast', { booking, room: hotel.ids['101'], nights: [day(1)], on: true });
  assert.deepEqual([changed.change, changed.balance], [224, 3 * 1120 + 224]);
  const nights = await nightsOf(hotel, booking);
  assert.deepEqual(nights.map((n) => [n.Night, Boolean(n.Breakfast)]), [[day(0), false], [day(1), true], [day(2), false]]);
  await refused(hotel.do('setBreakfast', { booking, room: hotel.ids['101'], nights: [day(1)], on: true }), /already on/);
  await hotel.do('setBreakfast', { booking, room: hotel.ids['101'], on: false });
  assert.equal((await hotel.totals(booking)).balance, 3360);
});

test('Breakfast on an agreed price keeps the agreed price and adds only the breakfast', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: [{ room: '101', price: 1000 }], nights: 1, reason: 'Friend of the house' });
  assert.equal((await hotel.do('setBreakfast', { booking, room: hotel.ids['101'], on: true })).balance, 1224);
});

test('Another price from the list changes the room and the extra bed, and keeps a senior discount', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: [{ room: '101', extraBeds: 1, extraBreakfasts: 1 }], nights: 2, discount: senior() });
  // One night: (1120 + 350 + 180) less VAT 12 percent, less 20 percent = 800 + 250 + 128.57.
  assert.equal((await hotel.totals(booking)).charges, 2 * 1178.57);
  await hotel.do('changeRate', { booking, room: hotel.ids['101'], nights: [day(1)], rate: hotel.ids.lowRate, reason: 'Low season' });
  // The second night: 1008 and 300 become 720 and 214.29. This price has no extra breakfast, so that charge stays.
  const lines = (await hotel.bill(booking)).lines.filter((l) => l.Night === day(1) && l.state === 'Posted');
  assert.deepEqual(lines.map((l) => [l.Kind, l.LineTotal]).sort(), [['ExtraBed', 214.29], ['ExtraBreakfast', 128.57], ['Room', 720]]);
  assert.equal((await nightsOf(hotel, booking))[1].RateName, 'Low season');
});

test('A price typed by hand changes the room charge alone, for the nights to come', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.nextDay(1);
  await refused(hotel.do('changeRate', { booking, room: hotel.ids['101'], nights: [day(0)], price: 900, reason: 'x' }), /is over\. Correct its charge/);
  await refused(hotel.do('changeRate', { booking, room: hotel.ids['101'], price: 900 }), /reason/i);
  const changed = await hotel.do('changeRate', { booking, room: hotel.ids['101'], price: 900, reason: 'Noise at night' });
  assert.deepEqual([changed.nights, changed.balance], [2, 1120 + 900 + 900]);
  await refused(hotel.do('changeRate', { booking, room: hotel.ids['101'], price: 900, reason: 'x' }), /already have this price/);
});

test('A new price after a manual discount has the discount worked out again', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ discount: { kind: 'Manual', percentOff: 10 } });
  assert.equal((await hotel.totals(booking)).balance, 1008);
  assert.equal((await hotel.do('changeRate', { booking, room: hotel.ids['101'], price: 2000, reason: 'Peak day' })).balance, 1800);
});

test('Extra beds and breakfasts are added, changed and taken off for the nights to come', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  const room = hotel.ids['101'];
  await refused(hotel.do('setExtras', { booking, room, extraBeds: 1, extraBreakfasts: 2 }), /more extra breakfasts than extra beds/);
  assert.equal((await hotel.do('setExtras', { booking, room, extraBeds: 2, extraBreakfasts: 1 })).balance, 2240 + 2 * (700 + 180));
  assert.equal((await hotel.do('setExtras', { booking, room, nights: [day(1)], extraBeds: 1 })).balance, 2240 + 880 + 530);
  assert.equal((await hotel.do('setExtras', { booking, room, extraBeds: 0, extraBreakfasts: 0 })).balance, 2240);
  await refused(hotel.do('setExtras', { booking, room, extraBeds: 0 }), /Nothing was changed/);
});

test('Extra beds added to a senior room get the same discount as the room', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ discount: senior() });
  assert.equal((await hotel.do('setExtras', { booking, room: hotel.ids['101'], extraBeds: 1 })).balance, 800 + 250);
});

async function withPackage(hotel) {
  const id = crypto.randomUUID();
  const data = { Name: 'Birthday', Price: 20000, GuestsIncluded: 50, ExtraGuestPrice: 350, Inclusions: 'Hall, sound, lunch' };
  await hotel.store.batch([{ op: 'create', contentType: 'hotelPackage', id, data }], { key: crypto.randomUUID() });
  return id;
}

test('Package guests above the included number are one more charge, changed and voided with the package', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['HALL'] });
  const pack = await withPackage(hotel);
  const { line } = await hotel.do('addCharge', { booking, kind: 'Package', package: pack, guests: 60 });
  assert.equal((await hotel.totals(booking)).charges, 5600 + 20000 + 3500);
  const next = await hotel.do('correctCharge', { line, change: { guests: 70 }, reason: 'Ten more came' });
  assert.equal((await hotel.totals(booking)).charges, 5600 + 20000 + 7000);
  const card = await eventContract(hotel.store, { booking });
  assert.deepEqual(card.packages.map((p) => [p.total, p.isExtraGuests, p.inclusions]).sort((a, b) => b[0] - a[0]), [[20000, false, 'Hall, sound, lunch'], [7000, true, 'Hall, sound, lunch']]);
  assert.deepEqual([card.functionRooms.length, card.functionRooms[0].code, card.totals.balance], [1, 'HALL', 32600]);
  await hotel.do('voidCharge', { line: next.line, reason: 'Moved to another day' });
  assert.equal((await hotel.totals(booking)).charges, 5600);
});

test('The registration card gives each room its nights, its one price and its extras', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: [{ room: '101', extraBeds: 1 }, '201'], nights: 2, people: 3, idShown: 'Passport' });
  await hotel.do('changeRate', { booking, room: hotel.ids['201'], nights: [day(1)], price: 2000, reason: 'Second night' });
  const card = await registrationCard(hotel.store, { booking }, hotel.ctx);
  assert.deepEqual(card.rooms.map((r) => [r.code, r.nights, r.to, r.price, r.extras, r.total]), [['101', 2, day(2), 1120, 700, 2940], ['201', 2, day(2), null, 0, 4240]]);
  assert.deepEqual([card.total, card.idShown, card.customer.LastName, card.booking.Departure], [7180, 'Passport', 'Sample', day(2)]);
});

const APPROVED = [
  ['a price typed below the list', (h) => h.book({ rooms: [{ room: '101', price: 900 }], reason: 'Regular guest', approvedBy: h.approver }), 'Price lowered'],
  ['a discount agreed by hand', (h) => h.book({ discount: { kind: 'Manual', percentOff: 5 }, approvedBy: h.approver }), 'Discount agreed'],
  ['a deduction', (h, booking) => h.do('addCharge', { booking, kind: 'Deduction', description: 'Breakfast', unitPrice: 100, reason: 'Cold food', approvedBy: h.approver }), 'Deduction'],
  ['a lower item price', (h, booking) => h.do('addCharge', { booking, kind: 'Item', item: h.ids.towel, unitPrice: 50, approvedBy: h.approver }), 'Price lowered'],
  ['a lower room price later', (h, booking) => h.do('changeRate', { booking, room: h.ids['101'], price: 1000, reason: 'Noise', approvedBy: h.approver }), 'Price lowered'],
  ['voiding a charge', (h, booking, line) => h.do('voidCharge', { line, reason: 'Wrong guest', approvedBy: h.approver }), 'Charge voided'],
  ['lowering a charge', (h, booking, line) => h.do('correctCharge', { line, change: { unitPrice: 20 }, reason: 'Used towel', approvedBy: h.approver }), 'Charge lowered'],
  ['a refund', (h, booking, line, payment) => h.do('refundPayment', { payment, reason: 'Paid by the company', approvedBy: h.approver }), 'Refund'],
  ['checking out with an amount open', (h, booking) => h.do('checkOut', { booking, balanceNote: 'Company pays', approvedBy: h.approver }), 'Checked out with an amount open'],
];

for (const [what, act, action] of APPROVED) {
  test(`At the front desk ${what} needs an approver, and leaves a note`, async () => {
    const hotel = await Hotel.open();
    const booking = await hotel.book();
    const { line } = await hotel.do('addCharge', { booking, kind: 'Item', item: hotel.ids.towel });
    const { payment } = await hotel.pay(booking, 100);
    // The booking in the case itself takes room 101 on a later day, so it never meets this one.
    const book = hotel.book.bind(hotel);
    hotel.book = (more) => book({ from: 5, ...more });
    await hotel.clerkAtWork();
    await refused(act(hotel, booking, line, payment), /owner or a supervisor/);
    hotel.approver = hotel.ids['Front desk'];
    await refused(act(hotel, booking, line, payment), /Dan Lim cannot approve this/);
    assert.equal(await hotel.lastNote(), null);
    hotel.approver = hotel.ids.Supervisor;
    await act(hotel, booking, line, payment);
    const note = await hotel.lastNote();
    assert.deepEqual([note.action, note.name, note.approvedBy], [action, 'Dan Lim', 'Sol Cruz']);
  });
}

test('A supervisor needs nobody else, and the note says who it was', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  const { payment } = await hotel.pay(booking, 100);
  hotel.as(SUPERVISOR);
  await hotel.do('voidPayment', { payment, reason: 'Typed twice' });
  const note = await hotel.lastNote();
  assert.deepEqual([note.action, note.name, note.approvedBy, note.subjectId], ['Payment voided', 'Sol Cruz', 'Sol Cruz', booking]);
  assert.match(note.detail, /PHP 100\.00.*Reason: Typed twice/);
});

test('A payment cannot be voided at the front desk, and the reason is told in words', async () => {
  const hotel = await Hotel.open();
  const { payment } = await hotel.pay(await hotel.book(), 100);
  hotel.as(CLERK);
  await refused(hotel.do('voidPayment', { payment, reason: 'x', approvedBy: hotel.ids.Owner }), /Ask one of them to sign in/);
});

test('A price at or above the list, a senior discount and more of an item need no approval at the desk', async () => {
  const hotel = await Hotel.open();
  hotel.as(CLERK);
  const booking = await hotel.book({ rooms: [{ room: '101', price: 1500 }], discount: senior() });
  const { line } = await hotel.do('addCharge', { booking, kind: 'Item', item: hotel.ids.towel });
  await hotel.do('correctCharge', { line, change: { qty: 2 }, reason: 'One more' });
  const { action, approvedBy } = await hotel.lastNote();
  assert.deepEqual([action, approvedBy], ['Discount given', '']);
  assert.equal((await hotel.store.list('approval')).length, 0);
});
