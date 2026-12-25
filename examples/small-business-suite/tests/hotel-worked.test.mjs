// Whole bills worked out by hand before the test was written: leaving late, a party with a package, and a group of ten rooms.
import test from 'node:test';
import assert from 'node:assert/strict';
import { dayReport, salesByKind } from '../web/parts/hotel/reports.mjs';
import { Hotel, day, refused, senior } from './hotel-helper.mjs';

const standing = async (hotel, booking) => (await hotel.bill(booking)).lines.filter((line) => !line.isReversal && !line.isReversed);
const vatOf = ({ exempt, vatable, vat }) => [exempt, vatable, vat];
const add = (hotel, contentType, data) => {
  const id = crypto.randomUUID();
  return hotel.store.batch([{ op: 'create', contentType, id, data }], { key: id }).then(() => id);
};

const houseRules = (hotel) => add(hotel, 'business', { Name: 'Sample Inn', Kind: 'Hotel', CheckOutTime: '12:00', LateRate: 0.5, LateUntil: '18:00' });
const late = (hotel, booking, more = {}) => hotel.do('addCharge', { booking, kind: 'LateCheckOut', ...more });
const lateLine = async (hotel, booking) => (await standing(hotel, booking)).filter((line) => line.Kind === 'LateCheckOut').at(-1);

test('Leaving late costs half of the last night, for every room of the bill or for the one that is named', async () => {
  const hotel = await Hotel.open();
  await houseRules(hotel);
  const booking = await hotel.book({ rooms: ['101', '201'], people: 2 });
  await hotel.nextDay(1);
  hotel.at(1, '14:00');
  // Rooms of 1,120 and 2,240: half of 3,360 is 1,680, of which 180 is VAT. Half of the first room alone is 560.
  await late(hotel, booking);
  const both = await lateLine(hotel, booking);
  assert.deepEqual([both.LineTotal, both.VatableSales, both.VatAmount, both.BusinessDate], [1680, 1500, 180, day(1)]);
  await hotel.do('voidCharge', { line: both.id, reason: 'Only one room' });
  await late(hotel, booking, { room: hotel.ids['101'] });
  assert.equal((await lateLine(hotel, booking)).LineTotal, 560);
  assert.equal((await hotel.totals(booking)).charges, 3920);
});

test('A senior leaves late with the discount, and after the late hours the whole night is charged', async () => {
  const hotel = await Hotel.open();
  await houseRules(hotel);
  const booking = await hotel.book({ nights: 2, discount: senior() });
  await hotel.nextDay(2);
  hotel.at(2, '17:59');
  // The price of the night before any discount is 1,120. Half is 560, without VAT 500, less 20 percent 400.
  await late(hotel, booking, { discount: senior() });
  const line = await lateLine(hotel, booking);
  assert.deepEqual([line.LineTotal, line.ExemptSales, line.VatAmount], [400, 400, 0]);
  await hotel.do('voidCharge', { line: line.id, reason: 'Still here' });
  for (const [time, clock, price] of [['18:01', 2, 1120], ['00:30', 3, 1120]]) {
    hotel.at(2, time, clock);
    const { line: id } = await late(hotel, booking);
    assert.equal((await lateLine(hotel, booking)).LineTotal, price, time);
    await hotel.do('voidCharge', { line: id, reason: 'Next try' });
  }
  // The day before the guest leaves, late in the evening, nothing is late yet: it is still the half that is agreed ahead.
  const next = await hotel.book({ rooms: ['102'], from: 2, checkInNow: true });
  hotel.at(2, '20:00');
  await late(hotel, next);
  assert.equal((await lateLine(hotel, next)).LineTotal, 560);
});

test('Without a rule of the house the price for leaving late is written by hand', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await refused(late(hotel, booking), /Write the price for the late check-out/);
  await late(hotel, booking, { unitPrice: 300 });
  assert.equal((await hotel.totals(booking)).charges, 1420);
});

test('A party: a hall with a promo, a package for more guests than it includes, a deposit, and fewer guests in the end', async () => {
  const hotel = await Hotel.open();
  const party = await add(hotel, 'hotelPackage', { Name: 'Party', Price: 15000, GuestsIncluded: 30, ExtraGuestPrice: 350 });
  const booking = await hotel.book({ rooms: ['HALL'], people: 34, discount: { kind: 'Promo', percentOff: 10 }, deposit: { method: hotel.ids.Cash, amount: 5000 } });
  const { line } = await hotel.do('addCharge', { booking, kind: 'Package', package: party, guests: 34 });
  // Hall 5,600 less 10 percent is 5,040, with 540 VAT. Package 15,000, with 1,607.14. Four more guests 1,400, with 150.
  assert.equal((await hotel.totals(booking)).charges, 21440);
  assert.deepEqual(vatOf(await hotel.totals(booking)), [0, 19142.86, 2297.14]);
  // The price of a party is agreed as a whole, so a senior card takes nothing off it.
  await refused(hotel.do('applyDiscount', { booking, discount: senior() }), /no charge here that this discount applies to/);
  await hotel.do('correctCharge', { line, change: { guests: 32 }, reason: 'Two did not come' });
  // Two guests less: 700, with 75 VAT.
  assert.deepEqual(vatOf(await hotel.totals(booking)), [0, 18517.86, 2222.14]);
  await hotel.do('useDeposit', { booking });
  assert.equal((await hotel.totals(booking)).balance, 15740);
  await hotel.pay(booking, 15740);
  await hotel.do('checkOut', { booking });
  const kinds = (await salesByKind(hotel.store, { from: day(0), to: day(0) })).rows.map((row) => [row.kind, row.total]);
  assert.deepEqual(Object.fromEntries(kinds), { Function: 5040, Package: 15700 });
  // In the drawer: 1,000 to start with, the deposit and the rest.
  assert.equal((await hotel.closeShift(21740)).overShort, 0);
});

test('A party with service charge and prices without VAT', async () => {
  const hotel = await Hotel.open({ tax: { PricesIncludeVat: false, ServiceRate: 0.1 } });
  const party = await add(hotel, 'hotelPackage', { Name: 'Party', Price: 15000, GuestsIncluded: 30, ExtraGuestPrice: 350 });
  const booking = await hotel.book({ rooms: ['HALL'], people: 30 });
  await hotel.do('addCharge', { booking, kind: 'Package', package: party, guests: 30 });
  // 20,600 is the price. VAT of 12 percent is 2,472 and service charge of 10 percent is 2,060: 25,132.
  const { charges, vatable, vat, serviceCharge } = await hotel.totals(booking);
  assert.deepEqual([charges, vatable, vat, serviceCharge], [25132, 20600, 2472, 2060]);
});

test('A group of ten rooms with four seniors: discount, one room that leaves early, a night for the company, and the books', async () => {
  const hotel = await Hotel.open();
  const codes = Array.from({ length: 10 }, (_, i) => `G${i}`);
  for (const code of codes) hotel.ids[code] = await add(hotel, 'room', { Code: code, RoomType: hotel.ids.standard });
  const company = await hotel.book({ rooms: ['201'], nights: 3, customer: { LastName: 'Company' } });
  const booking = await hotel.book({ rooms: codes, nights: 3, people: 20, deposit: { method: hotel.ids.Cash, amount: 10000 } });
  assert.equal((await hotel.totals(booking)).charges, 33600);
  await hotel.do('applyDiscount', { booking, discount: senior(20, 4) });
  // One night: 4 of 20 people is 224 of the 1,120. Without VAT 200, less 20 percent 160, free of VAT. The other 896 is 800 and 96 VAT. Together 1,056.
  assert.equal((await hotel.totals(booking)).charges, 31680);
  assert.deepEqual(vatOf(await hotel.totals(booking)), [4800, 24000, 2880]);

  await hotel.nextDay(1);
  await hotel.do('removeRoom', { booking, room: hotel.ids.G9, reason: 'Two went home' });
  assert.equal((await hotel.totals(booking)).charges, 29568);
  // The company pays the first night of all ten rooms: 10,560.
  const first = (await standing(hotel, booking)).filter((line) => line.Night === day(0));
  assert.equal(first.length, 10);
  await hotel.do('transferCharge', { lines: first.map((line) => line.id), toBooking: company, reason: 'The company pays the first night' });
  assert.deepEqual([(await hotel.totals(booking)).charges, (await hotel.totals(company)).charges], [19008, 17280]);
  // On the second day the first night leaves one bill and comes onto the other, so the day has its own nine nights and the room of the company.
  assert.deepEqual(vatOf((await dayReport(hotel.store, { date: day(1) })).vat), [1440, 9200, 1104]);

  await hotel.nextDay(3);
  await hotel.do('useDeposit', { booking });
  await hotel.pay(booking, 9008);
  await hotel.do('checkOut', { booking });
  await hotel.pay(company, 17280);
  await hotel.do('checkOut', { booking: company });
  for (let n = 0; n <= 3; n += 1) await hotel.do('postDay', { date: day(n) });
  // 28 nights of 1,056 and three of 2,240. The guests owe nothing, no deposit is held, and all of it is in the drawer.
  assert.deepEqual([await hotel.inBooks('1110', day(3)), await hotel.inBooks('2110', day(3)), await hotel.inBooks('1010', day(3))], [0, 0, 36288]);
  // VAT: 28 times 96 and three times 240.
  assert.equal(await hotel.inBooks('2210', day(3)), -3408);
});
