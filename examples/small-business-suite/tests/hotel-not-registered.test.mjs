// A hotel that is not registered for VAT, from the bill to the books. Every figure is worked out by hand in the line above it.
import test from 'node:test';
import assert from 'node:assert/strict';
import { dayReport, discountRegister, eventContract, registrationCard, roomRevenue, salesByBooking, salesByKind } from '../web/parts/hotel/reports.mjs';
import { saveTaxRates } from '../web/parts/shared/tax-rates.mjs';
import { CODES } from '../web/parts/books/chart.mjs';
import { OWNER, Hotel, day, senior } from './hotel-helper.mjs';

const today = { from: day(0), to: day(0) };
const pwd = { ...senior(), kind: 'PWD' };
const noVat = ({ vatable, vat, exempt, lessVat }) => assert.deepEqual([vatable, vat, exempt, lessVat], [0, 0, 0, 0]);
const open = async (registered = false) => (await Hotel.open({ tax: { VatRegistered: registered } })).as(OWNER);

/** A senior's room, a PWD's room and a van, with 100.00 taken off the first bill. Both are paid and gone. */
async function aDay(hotel) {
  const first = await hotel.book({ discount: senior() });
  const second = await hotel.book({ rooms: ['102'], discount: pwd });
  await hotel.do('addCharge', { booking: first, kind: 'Other', description: 'Van', unitPrice: 500 });
  await hotel.do('addCharge', { booking: first, kind: 'Deduction', description: 'No hot water', unitPrice: 100, reason: 'No hot water' });
  return { first, second };
}

test('A senior and a PWD get 20 percent off the whole price, and a deduction takes off no VAT', async () => {
  const hotel = await open();
  const { first, second } = await aDay(hotel);
  // 1,120.00 less 224.00 = 896.00. With the van 1,396.00, less 100.00 = 1,296.00.
  const bill = await hotel.bill(first);
  assert.deepEqual([bill.totals.statutoryDiscount, bill.totals.charges, bill.totals.outsideVat, bill.saysVat], [224, 1296, 1296, false]);
  noVat(bill.totals);
  assert.equal(bill.lines.length, 3);
  for (const line of bill.lines) assert.deepEqual([line.VatRate, line.VatAmount, line.ExemptSales, line.LessVat ?? 0], [0, 0, 0, 0]);
  const other = await hotel.bill(second);
  assert.deepEqual([other.totals.statutoryDiscount, other.totals.charges, other.saysVat], [224, 896, false]);
  noVat(other.totals);
});

test('No report has VAT, and each says that it has nothing to say about it', async () => {
  const hotel = await open();
  const { first, second } = await aDay(hotel);
  await hotel.pay(first, 1296);
  await hotel.pay(second, 896);
  const dayOne = await dayReport(hotel.store, { date: day(0) });
  // 1,296.00 + 896.00 = 2,192.00, and 2 x 224.00 = 448.00 off.
  assert.deepEqual([dayOne.vat.total, dayOne.vat.statutoryDiscount, dayOne.saysVat], [2192, 448, false]);
  noVat(dayOne.vat);
  const kinds = await salesByKind(hotel.store, today);
  assert.equal(kinds.rows.length, 3);
  kinds.rows.forEach(noVat);
  const register = await discountRegister(hotel.store, today);
  assert.deepEqual(register.rows.map((row) => [row.kind, row.gross, row.lessVat, row.discount, row.total]).sort(), [['PWD', 1120, 0, 224, 896], ['Senior', 1120, 0, 224, 896]]);
  const rooms = await roomRevenue(hotel.store, today);
  assert.deepEqual([rooms.revenue, rooms.netRevenue], [1792, 1792]);

  hotel.at(1);
  for (const booking of [first, second]) await hotel.do('checkOut', { booking });
  const gone = await salesByBooking(hotel.store, { from: day(1), to: day(1) });
  assert.deepEqual([gone.rows.length, gone.totals.vat, gone.totals.lessVat, gone.totals.charges], [2, 0, 0, 2192]);
  assert.deepEqual([kinds, register, rooms, gone].map((report) => report.saysVat), [false, false, false, false]);
  for (const paper of [registrationCard, eventContract]) assert.doesNotMatch(JSON.stringify(await paper(hotel.store, { booking: first }, hotel.ctx)), /"(vat|exempt|vatable)":[^0]/i);
});

test('The books of the day hold no VAT, and income is the whole price', async () => {
  const hotel = await open();
  await aDay(hotel);
  await hotel.do('postDay', { date: day(0) });
  const books = await Promise.all([CODES.outputVat, CODES.seniorDiscount, CODES.roomIncome, CODES.otherIncome, CODES.guestLedger].map((code) => hotel.inBooks(code, day(0))));
  // Rooms 2 x 1,120.00 = 2,240.00. Van 500.00 - 100.00 = 400.00. Discounts 448.00. Guests owe 2,192.00.
  assert.deepEqual(books, [0, 448, -2240, -400, 2192]);
  const memos = (await hotel.store.list('journal')).flatMap((entry) => entry.data.Lines.map((line) => line.Memo));
  assert.ok(memos.length > 0);
  assert.ok(memos.every((memo) => !/VAT/.test(memo)), memos.join(', '));
});

test('A hotel that registers later has both kinds of sales on one bill, apart from each other', async () => {
  const hotel = await open();
  const booking = await hotel.book({ nights: 2 });
  await saveTaxRates(hotel.store, { data: { EffectiveFrom: day(1), VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' } });
  await hotel.nextDay(1);
  await hotel.do('addCharge', { booking, kind: 'Other', description: 'Van', unitPrice: 560 });
  const { totals, saysVat } = await hotel.bill(booking);
  // The rooms were booked before: 2,240.00 outside VAT. The van has 560.00 / 1.12 = 500.00 and 60.00 VAT.
  assert.deepEqual([totals.outsideVat, totals.vatable, totals.vat, totals.charges, saysVat], [2240, 500, 60, 2800, true]);
  const said = await Promise.all([0, 1].map(async (n) => (await dayReport(hotel.store, { date: day(n) })).saysVat));
  assert.deepEqual(said, [false, true]);
});

test('A registered hotel still says that a day had no VAT', async () => {
  const hotel = await open(true);
  assert.equal((await dayReport(hotel.store, { date: day(0) })).saysVat, true);
});
