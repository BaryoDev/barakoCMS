// More bills worked out by hand before the test was written: groups with several payers, parties with more guests than the package has, leaving late as a
// senior, and moves to another room. Room 101 and 102 cost 1,120 a night, room 201 costs 2,240 and the hall 5,600, all with 12 percent VAT inside.
import test from 'node:test';
import assert from 'node:assert/strict';
import { dayReport } from '../web/parts/hotel/reports.mjs';
import { Hotel, day, refused, senior } from './hotel-helper.mjs';

const add = async (hotel, contentType, data) => {
  const id = crypto.randomUUID();
  await hotel.store.batch([{ op: 'create', contentType, id, data }], { key: id });
  return id;
};
const standing = async (hotel, booking) => (await hotel.bill(booking)).lines.filter((line) => !line.isReversal && !line.isReversed);
const roomNight = async (hotel, booking, room, n) => {
  const found = (await standing(hotel, booking)).filter((line) => line.Kind === 'Room' && line.Room === hotel.ids[room] && line.Night === day(n));
  assert.equal(found.length, 1, `room ${room} on ${day(n)}`);
  return found[0];
};
const charges = async (hotel, booking) => (await hotel.totals(booking)).charges;
const someoneElse = (hotel, name, room) => hotel.book({ customer: { LastName: name }, rooms: [room], from: 5 });
const move = (hotel, line, toBooking) => hotel.do('transferCharge', { line: line.id, toBooking, reason: 'They pay this one' });
const houseRules = (hotel) => add(hotel, 'business', { Name: 'Sample Inn', Kind: 'Hotel', CheckOutTime: '12:00', LateRate: 0.5, LateUntil: '18:00' });
const late = (hotel, booking, more = {}) => hotel.do('addCharge', { booking, kind: 'LateCheckOut', ...more });
const birthday = (hotel) => add(hotel, 'hotelPackage', { Name: 'Birthday', Price: 20000, GuestsIncluded: 50, ExtraGuestPrice: 350 });
const changeRoom = (hotel, booking, fromRoom, toRoom, more = {}) => hotel.do('moveRoom', { booking, fromRoom: hotel.ids[fromRoom], toRoom: hotel.ids[toRoom], ...more });

test('Three payers for one group: each pays the nights moved to them, and together it is what the group cost', async () => {
  // Three rooms for two nights: 2 x (1,120 + 1,120 + 2,240) = 8,960. One night of 102 goes to the first, one of 201 to the second.
  // The group keeps 8,960 - 1,120 - 2,240 = 5,600, with VAT of 600. The others pay 1,120 + 1,120 = 2,240 and 1,120 + 2,240 = 3,360. In all 11,200.
  const hotel = await Hotel.open();
  const group = await hotel.book({ rooms: ['101', '102', '201'], nights: 2, people: 5 });
  const [first, second] = [await someoneElse(hotel, 'First', '101'), await someoneElse(hotel, 'Second', '102')];
  await hotel.nextDay(1);
  await move(hotel, await roomNight(hotel, group, '102', 0), first);
  await move(hotel, await roomNight(hotel, group, '201', 0), second);
  assert.deepEqual([await charges(hotel, group), await charges(hotel, first), await charges(hotel, second)], [5600, 2240, 3360]);
  assert.equal((await hotel.totals(group)).vat, 600);
  await hotel.nextDay(2);
  for (const [booking, amount] of [[group, 5600], [first, 2240], [second, 3360]]) await hotel.pay(booking, amount);
  assert.equal((await dayReport(hotel.store, { date: day(2) })).cashIn, 11200);
  // The nights that somebody else pays are charged, so the group leaves without a question.
  assert.deepEqual((await hotel.bill(group)).uncharged, []);
  await hotel.do('checkOut', { booking: group });
  assert.equal((await hotel.bill(group)).booking.state, 'CheckedOut');
});

test('The night of a senior in a group keeps its discount on the bill of somebody else', async () => {
  // One senior of two in 102: half of 1,120 is 560, without VAT 500, less 20 percent 400. With the other 560 it is 960, with VAT of 60.
  const hotel = await Hotel.open();
  const group = await hotel.book({ rooms: ['101', '102'], people: 4 });
  await hotel.do('applyDiscount', { booking: group, lines: [(await roomNight(hotel, group, '102', 0)).id], discount: senior(2, 1) });
  assert.equal(await charges(hotel, group), 1120 + 960);
  const company = await someoneElse(hotel, 'Company', '101');
  await hotel.nextDay(1);
  await move(hotel, await roomNight(hotel, group, '102', 0), company);
  const { charges: total, vat, exempt } = await hotel.totals(company);
  assert.deepEqual([await charges(hotel, group), total, vat, exempt], [1120, 1120 + 960, 120 + 60, 400]);
});

test('A deposit for the whole group, and one payer who takes a room over afterwards', async () => {
  // Three rooms for one night: 4,480, with 5,000 paid before. One room of 1,120 goes to somebody else, so 3,360 is left and 1,640 goes back.
  const hotel = await Hotel.open();
  const group = await hotel.book({ rooms: ['101', '102', '201'], people: 4 });
  const other = await someoneElse(hotel, 'Other', '101');
  await hotel.do('takeDeposit', { booking: group, method: hotel.ids.Cash, amount: 5000 });
  await hotel.nextDay(1);
  await move(hotel, await roomNight(hotel, group, '102', 0), other);
  await hotel.do('useDeposit', { booking: group, amount: 3360 });
  await hotel.do('returnDeposit', { booking: group, amount: 1640, method: hotel.ids.Cash, reason: 'Left over' });
  const { balance, depositHeld } = await hotel.totals(group);
  assert.deepEqual([balance, depositHeld], [0, 0]);
  await hotel.do('checkOut', { booking: group });
  await hotel.pay(other, 2240);
  assert.equal((await hotel.totals(other)).balance, 0);
});

test('A party of 60 on a package for 50, with a service charge and something taken off the whole bill', async () => {
  // Hall 5,600: 5,000 + 600 VAT + 500 service = 6,100. Package 20,000: 17,857.14 + 2,142.86 + 1,785.71 = 21,785.71.
  // Ten more guests at 350 are 3,500: 3,125 + 375 + 312.50 = 3,812.50. Together 31,698.21.
  // 1,000 off: 892.86 + 107.14 + 89.29 = 1,089.29. That leaves 30,608.92.
  const hotel = await Hotel.open({ tax: { ServiceRate: 0.1 } });
  const pack = await birthday(hotel);
  const party = await hotel.book({ rooms: ['HALL'], people: 60 });
  await hotel.do('addCharge', { booking: party, kind: 'Package', package: pack, guests: 60 });
  assert.equal(await charges(hotel, party), 31698.21);
  const { total } = await hotel.do('addCharge', { booking: party, kind: 'Deduction', description: 'The sound failed', unitPrice: 1000, reason: 'The sound failed' });
  assert.deepEqual([total, await charges(hotel, party)], [-1089.29, 30608.92]);
});

test('Two packages have room for twice the guests', async () => {
  // Two packages for 50 and 120 guests: 40,000, and 20 more guests at 350 are 7,000. With the hall 52,600. With 105 guests 5 x 350 = 1,750: 47,350.
  const hotel = await Hotel.open();
  const pack = await birthday(hotel);
  const party = await hotel.book({ rooms: ['HALL'], people: 120 });
  const { line } = await hotel.do('addCharge', { booking: party, kind: 'Package', package: pack, qty: 2, guests: 120 });
  assert.equal(await charges(hotel, party), 52600);
  await hotel.do('correctCharge', { line, change: { guests: 105 }, reason: 'Fewer guests' });
  assert.equal(await charges(hotel, party), 47350);
});

test('One senior of two leaves late and gets the discount on their half of that charge too', async () => {
  // The night is 960. Half a night is 560: 280 of the senior is 250 without VAT, less 20 percent 200, and 280 of the other. Together 480.
  const hotel = await Hotel.open();
  await houseRules(hotel);
  const booking = await hotel.book({ people: 2, discount: senior(2, 1) });
  await hotel.nextDay(1);
  hotel.at(1, '14:00');
  assert.equal((await late(hotel, booking, { discount: senior(2, 1) })).total, 480);
  const { charges: total, vat, exempt } = await hotel.totals(booking);
  assert.deepEqual([total, vat, exempt], [1440, 60 + 30, 400 + 200]);
});

test('A senior alone leaves late in a house with a service charge', async () => {
  // The night is 1,000 without VAT, less 200, with 10 percent of 800 as service: 880 (question 5 for the accountant). Half of all that is 440.
  const hotel = await Hotel.open({ tax: { ServiceRate: 0.1 } });
  await houseRules(hotel);
  const booking = await hotel.book({ discount: senior() });
  await hotel.nextDay(1);
  hotel.at(1, '14:00');
  assert.equal((await late(hotel, booking, { discount: senior() })).total, 440);
  const { charges: total, vat, serviceCharge } = await hotel.totals(booking);
  assert.deepEqual([total, vat, serviceCharge], [1320, 0, 120]);
});

test('Two rooms on one bill leave late, and only one of them is of a senior', async () => {
  // 800 for the senior and 1,120. Late: 400 for the senior, 560 for the other. Together 2,880.
  const hotel = await Hotel.open();
  await houseRules(hotel);
  const booking = await hotel.book({ rooms: ['101', '102'], people: 2 });
  await hotel.do('applyDiscount', { booking, lines: [(await roomNight(hotel, booking, '101', 0)).id], discount: senior() });
  await hotel.nextDay(1);
  hotel.at(1, '15:00');
  const totals = [(await late(hotel, booking, { room: hotel.ids['101'], discount: senior() })).total, (await late(hotel, booking, { room: hotel.ids['102'] })).total];
  assert.deepEqual([totals, await charges(hotel, booking)], [[400, 560], 2880]);
});

test('A guest who moved to a dearer room pays for leaving late by that room', async () => {
  // One night in 101 and one in 201: 1,120 + 2,240. Half of the last night is 1,120. Together 4,480.
  const hotel = await Hotel.open();
  await houseRules(hotel);
  const booking = await hotel.book({ nights: 2 });
  await hotel.nextDay(1);
  await changeRoom(hotel, booking, '101', '201');
  await hotel.nextDay(2);
  hotel.at(2, '13:00');
  assert.equal((await late(hotel, booking)).total, 1120);
  assert.equal(await charges(hotel, booking), 4480);
});

const giveNight = async (hotel, booking, room, n, atZero = false) => {
  const line = (await roomNight(hotel, booking, room, n)).id;
  const agreed = { approvedBy: hotel.ids.Supervisor, reason: 'A present' };
  await (atZero ? hotel.do('correctCharge', { line, change: { unitPrice: 0 }, ...agreed }) : hotel.do('voidCharge', { line, ...agreed }));
};

test('A free last night does not make the late hours free, and does not make them a whole night', async () => {
  // Two nights of 1,120, the second one a present. Leaving at 13:00 costs half of 1,120: 560. After 18:00 it is 1,120.
  for (const atZero of [false, true]) {
    for (const [clock, price] of [['13:00', 560], ['19:00', 1120]]) {
      const hotel = await Hotel.open();
      await houseRules(hotel);
      const booking = await hotel.book({ nights: 2 });
      await hotel.nextDay(1);
      await giveNight(hotel, booking, '101', 1, atZero);
      await hotel.nextDay(2);
      hotel.at(2, clock);
      assert.equal((await late(hotel, booking)).total, price, `${clock}, ${atZero ? 'a charge of zero' : 'no charge'}`);
      assert.equal(await charges(hotel, booking), 1120 + price);
    }
  }
});

test('Two rooms leave late, and the last night of one was free', async () => {
  // Half of 1,120 for 101 and half of 2,240 for 201: 1,680 together, and 560 for 101 by itself.
  for (const [room, price] of [[null, 1680], ['101', 560], ['201', 1120]]) {
    const hotel = await Hotel.open();
    await houseRules(hotel);
    const booking = await hotel.book({ rooms: ['101', '201'], nights: 2 });
    await hotel.nextDay(1);
    await giveNight(hotel, booking, '101', 1);
    await hotel.nextDay(2);
    hotel.at(2, '13:00');
    assert.equal((await late(hotel, booking, room ? { room: hotel.ids[room] } : {})).total, price, room ?? 'both');
  }
});

test('A room that never had a price on the bill needs one for leaving late', async () => {
  const hotel = await Hotel.open();
  await houseRules(hotel);
  const booking = await hotel.book({ nights: 2 });
  await hotel.nextDay(1);
  await changeRoom(hotel, booking, '101', '201');
  await giveNight(hotel, booking, '201', 1);
  await hotel.nextDay(2);
  hotel.at(2, '13:00');
  await refused(late(hotel, booking), /^Room 201 has no price on this bill\. Write the price for the late check-out\.$/);
  assert.equal((await late(hotel, booking, { unitPrice: 1120 })).total, 1120);
});

test('Somebody who pays the room of another guest is charged for its late hours by that room', async () => {
  // The night of 102 stands on the bill of the first guest, who leaves late with it: half of 1,120.
  const hotel = await Hotel.open();
  await houseRules(hotel);
  const payer = await hotel.book({});
  const friend = await hotel.book({ customer: { LastName: 'Friend' }, rooms: ['102'] });
  await hotel.nextDay(1);
  await move(hotel, await roomNight(hotel, friend, '102', 0), payer);
  hotel.at(1, '13:00');
  assert.equal((await late(hotel, payer, { room: hotel.ids['102'] })).total, 560);
});

test('A better room at the old price costs the guest nothing more, and somebody agrees to it', async () => {
  // Three nights stay at 1,120: 3,360. The two nights in 201 cost 2,240 each on the list.
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.nextDay(1);
  await hotel.clerkAtWork();
  const input = { keepPrice: true, reason: 'The first room leaked' };
  await refused(changeRoom(hotel, booking, '101', '201', input), /approval of the owner or a supervisor/);
  await changeRoom(hotel, booking, '101', '201', { ...input, approvedBy: hotel.ids.Supervisor });
  const { action, detail, approvedBy } = await hotel.lastNote();
  assert.deepEqual([action, detail, approvedBy], ['Room of another type at the same price', 'From room 101 to 201, 2 nights. Reason: The first room leaked', 'Sol Cruz']);
  assert.equal(await charges(hotel, booking), 3360);
});

test('A room with breakfast, an extra bed and an extra breakfast moves with all of it, and back again', async () => {
  // 1,344 + 350 + 180 = 1,874 a night, 3,748 for two. Room 102 has the same prices. 201 has a price without breakfast of 2,240.
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: [{ room: '101', breakfast: true, extraBeds: 1, extraBreakfasts: 1 }], nights: 2, people: 3 });
  assert.equal(await charges(hotel, booking), 3748);
  await hotel.nextDay(1);
  await changeRoom(hotel, booking, '101', '102');
  assert.equal(await charges(hotel, booking), 3748);
  await hotel.do('setRoomState', { room: hotel.ids['101'], state: 'Clean' });
  await changeRoom(hotel, booking, '102', '101');
  assert.equal(await charges(hotel, booking), 3748);
  assert.equal((await standing(hotel, booking)).length, 6);
});

test('What was taken off for one night stays off when the guest moves to another room', async () => {
  // Three nights are 3,360. 120 off the second one: 3,240, also after the move to a room of the same price.
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.do('addCharge', { booking, kind: 'Deduction', description: 'No hot water', unitPrice: 120, takenFrom: (await roomNight(hotel, booking, '101', 1)).id, reason: 'No hot water' });
  assert.equal(await charges(hotel, booking), 3240);
  await hotel.nextDay(1);
  await changeRoom(hotel, booking, '101', '102');
  assert.equal(await charges(hotel, booking), 3240);
});

test('One room of a group moves to a dearer one in the middle of the stay, and leaves before the others', async () => {
  // Two rooms for three nights are 6,720. 102 moves to 201 for the last two: 1,120 + 2 x 2,240 = 5,600, so 8,960. Its last night is given up: 6,720.
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '102'], nights: 3, people: 2 });
  await hotel.nextDay(1);
  await changeRoom(hotel, booking, '102', '201');
  assert.equal(await charges(hotel, booking), 8960);
  await hotel.do('removeRoom', { booking, room: hotel.ids['201'], nights: [day(2)], reason: 'Leaves earlier' });
  assert.equal(await charges(hotel, booking), 6720);
});
