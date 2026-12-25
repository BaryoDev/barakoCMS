import test from 'node:test';
import assert from 'node:assert/strict';
import { CLERK, Hotel, SUPERVISOR, day, refused, senior } from './hotel-helper.mjs';
import { dayReport, shiftReport } from '../web/parts/hotel/reports.mjs';
import { CODES } from '../web/parts/books/chart.mjs';
import { inTurn } from '../web/parts/shared/turns.mjs';

test('A deposit is used first and the rest is paid; it never counts twice as cash', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2, deposit: { method: hotel.ids.Cash, amount: 500 } });
  assert.deepEqual([(await hotel.totals(booking)).balance, (await hotel.totals(booking)).depositHeld], [2240, 500]);
  await hotel.do('useDeposit', { booking });
  // 2,240.00 - 500.00 = 1,740.00 left; 2,000.00 received gives 260.00 change.
  const { change, balance } = await hotel.pay(booking, 1740, { tendered: 2000 });
  assert.deepEqual([change, balance], [260, 0]);
  const report = await dayReport(hotel.store, { date: day(0) });
  // 1,000.00 opening + 500.00 + 1,740.00.
  assert.deepEqual([report.cashIn, report.expectedCash, report.deposits], [2240, 3240, { taken: 500, used: 500, returned: 0 }]);
});

test('A deposit cannot be used or returned beyond what is left, whatever was done before', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ deposit: { method: hotel.ids.Cash, amount: 1000 } });
  await hotel.do('useDeposit', { booking, amount: 600 });
  await refused(hotel.do('returnDeposit', { booking, amount: 600 }), /Only PHP 400\.00/);
  await hotel.do('returnDeposit', { booking });
  await refused(hotel.do('returnDeposit', { booking }), /No deposit is left/);
  await refused(hotel.do('useDeposit', { booking }), /No deposit is left/);
});

test('A refund opens the balance again, in part or whole, and never beyond the payment', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  const { payment } = await hotel.pay(booking, 1120);
  assert.equal((await hotel.do('refundPayment', { payment, amount: 300, reason: 'Paid too much' })).balance, 300);
  await refused(hotel.do('refundPayment', { payment, amount: 900, reason: 'Again' }), /Only PHP 820\.00/);
  await hotel.do('refundPayment', { payment, reason: 'The rest' });
  await refused(hotel.do('refundPayment', { payment, reason: 'Again' }), /already given back/);
  assert.deepEqual([(await hotel.totals(booking)).balance, (await dayReport(hotel.store, { date: day(0) })).cashOut], [1120, 1120]);
});

test('A refund of a card payment leaves the drawer alone', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  const { payment } = await hotel.pay(booking, 1120, { method: hotel.ids.Card });
  await hotel.do('refundPayment', { payment, reason: 'Wrong card' });
  const { expectedCash, byMeans } = await dayReport(hotel.store, { date: day(0) });
  assert.deepEqual([expectedCash, byMeans], [1000, [{ means: 'Card', received: 1120, paidOut: 1120, net: 0, count: 2 }]]);
});

test('A payment at one in the morning stays on the day of the shift that took it', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  hotel.at(0, '01:00', 1);
  await hotel.pay(booking, 1120);
  const [evening, next] = [await dayReport(hotel.store, { date: day(0) }), await dayReport(hotel.store, { date: day(1) })];
  assert.deepEqual([evening.payments.length, evening.payments[0].BusinessDate, evening.expectedCash], [1, day(0), 2120]);
  assert.equal(next.payments.length, 0);
});

test('Two equal payments of one guest both count, and so do equal ones of two guests', async () => {
  const hotel = await Hotel.open();
  const [one, two] = [await hotel.book({ nights: 2 }), await hotel.book({ rooms: ['102'] })];
  await hotel.pay(one, 500);
  await hotel.pay(one, 500);
  await hotel.pay(two, 500);
  const report = await dayReport(hotel.store, { date: day(0) });
  assert.equal(report.payments.length, 3);
  assert.equal(new Set(report.payments.map((p) => p.id)).size, 3);
  assert.deepEqual([report.cashIn, report.expectedCash], [1500, 2500]);
});

test('More than the balance is not taken as payment, and nothing is taken without a shift', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await refused(hotel.pay(booking, 1200), /Only PHP 1,120\.00 is owed/);
  await refused(hotel.pay(booking, 1120, { tendered: 1000 }), /less than/);
  hotel.ctx.shift = null;
  await refused(hotel.pay(booking, 1120), /Open a shift first/);
});

test('A payment is voided while its shift is open; once it is closed the command refuses', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  const [first, second] = [await hotel.pay(booking, 100), await hotel.pay(booking, 200)];
  hotel.as(SUPERVISOR);
  await hotel.do('voidPayment', { payment: first.payment, reason: 'Typed twice' });
  assert.deepEqual([(await hotel.totals(booking)).paid, (await hotel.bill(booking)).voided.payments.length], [200, 1]);
  await hotel.closeShift(1200);
  await refused(hotel.do('voidPayment', { payment: second.payment, reason: 'Late' }), /closed.*refund/);
  assert.equal((await hotel.totals(booking)).paid, 200);
});

test('The store refuses to void a payment of a closed shift, whoever asks', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  const { payment } = await hotel.pay(booking, 200);
  const { shift } = hotel.ctx;
  await hotel.closeShift(1200);
  hotel.as(SUPERVISOR);
  const late = { op: 'transition', id: payment, transition: 'Void', data: { VoidReason: 'Late', Key: payment } };
  await assert.rejects(hotel.store.batch(inTurn(hotel.ctx, { bills: [booking], shifts: [shift] }, [late]), { key: crypto.randomUUID() }), (error) => error.status === 422 && /shift is closed/.test(error.message));
});

test('A deposit already used cannot be voided under the payment it covered', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ deposit: { method: hotel.ids.Cash, amount: 500 } });
  await hotel.do('useDeposit', { booking });
  const deposit = (await hotel.bill(booking)).payments.find((p) => p.Kind === 'Deposit');
  hotel.as(SUPERVISOR);
  await refused(hotel.do('voidPayment', { payment: deposit.id, reason: 'Mistake' }), /already used or returned/);
});

test('Closing a shift compares each kind of money and lists every cheque with its amount', async () => {
  const hotel = await Hotel.open();
  const [one, two] = [await hotel.book({ nights: 3 }), await hotel.book({ rooms: ['201'] })];
  await hotel.pay(one, 1500, { method: hotel.ids.Cheque, bank: 'Sample Bank', chequeNumber: '0001' });
  await hotel.pay(two, 2240, { method: hotel.ids.Cheque, bank: 'Sample Bank', chequeNumber: '0002' });
  await hotel.pay(one, 860);
  const shift = hotel.ctx.shift;
  // The pieces: 1,000.00 + 500.00 + 300.00 + 10.00 = 1,810.00.
  const count = { 1000: 1, 500: 1, 100: 3, 5: 2 };
  await refused(hotel.do('closeShift', { shift, counted: { cash: 1800 }, count }), /written as 1800\.00, but the pieces come to 1810\.00/);
  const closed = await hotel.do('closeShift', { shift, counted: { cheque: 3740 }, count, note: 'Counted twice' });
  // Cash: 1,000.00 + 860.00 = 1,860.00 expected, 1,810.00 counted. Cheques: 1,500.00 + 2,240.00.
  assert.deepEqual([closed.expected, closed.overShort, closed.differences.cheque], [{ cash: 1860, card: 0, cheque: 3740, other: 0 }, -50, 0]);
  const report = await shiftReport(hotel.store, { shift });
  assert.deepEqual(report.cheques.map((c) => [c.number, c.bank, c.amount]), [['0001', 'Sample Bank', 1500], ['0002', 'Sample Bank', 2240]]);
  assert.equal(report.saved.overShort, -50);
  assert.deepEqual([(await dayReport(hotel.store, { date: day(0) })).overShort, report.differences.card], [-50, null]);
});

test('A day posted to the books balances, leaves the opening cash out, and is right for a senior room', async () => {
  const hotel = await Hotel.open();
  const [plain, old] = [await hotel.book(), await hotel.book({ rooms: ['102'], discount: senior() })];
  await hotel.pay(plain, 1120);
  await hotel.pay(old, 500);
  await refused(hotel.closeShift(2600), /short by PHP 20\.00/);
  await hotel.closeShift(2600, 'Counted twice');
  const { posted, lines } = await hotel.do('postDay', { date: day(0) });
  assert.equal(posted, true);
  const net = (code) => lines.filter((l) => l.Account === code).reduce((sum, l) => sum + l.Debit * 100 - l.Credit * 100, 0) / 100;
  // Cash 1,620.00 taken, 20.00 short (1,000.00 opening + 1,620.00 = 2,620.00 expected).
  assert.deepEqual([net(CODES.cash), net(CODES.overShort)], [1600, 20]);
  // Guests were charged 1,120.00 + 800.00 and paid 1,620.00.
  assert.equal(net(CODES.guestLedger), 300);
  // Rooms 1,000.00 + 1,000.00 before the 200.00 discount; VAT only on the first.
  assert.deepEqual([net(CODES.roomIncome), net(CODES.seniorDiscount), net(CODES.outputVat)], [-2000, 200, -120]);
  assert.equal(lines.reduce((sum, l) => sum + l.Debit * 100 - l.Credit * 100, 0), 0);
});

test('Posting a day again adds nothing, and after a new charge only the difference', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await hotel.do('postDay', { date: day(0) });
  assert.equal((await hotel.do('postDay', { date: day(0) })).posted, false);
  assert.equal((await hotel.store.list('journal')).length, 1);

  await hotel.do('addCharge', { booking, kind: 'Restaurant', description: 'Dinner', unitPrice: 224 });
  const { lines } = await hotel.do('postDay', { date: day(0) });
  assert.deepEqual(lines.map((l) => [l.Account, l.Debit, l.Credit]), [[CODES.guestLedger, 224, 0], [CODES.outputVat, 0, 24], [CODES.foodIncome, 0, 200]]);
  assert.equal((await hotel.do('postDay', { date: day(0) })).posted, false);
  assert.equal((await hotel.store.list('journal')).length, 2);
});

test('A charge on credit moves to accounts receivable and never into the drawer', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await hotel.pay(booking, 1120, { method: hotel.ids.OnCredit });
  const report = await dayReport(hotel.store, { date: day(0) });
  assert.deepEqual([report.cashIn, report.expectedCash], [0, 1000]);
  await hotel.do('postDay', { date: day(0) });
  assert.deepEqual([await hotel.inBooks(CODES.receivable, day(0)), await hotel.inBooks(CODES.guestLedger, day(0))], [1120, 0]);
});

test('A shift for late entries stands beside the one of today, and the night shift does not', async () => {
  const hotel = await Hotel.open({ shift: false });
  hotel.as(SUPERVISOR).at(1);
  const open = (drawer, more = {}) => hotel.do('openShift', { drawer, openingCash: 0, ...more });
  await open('Late', { businessDate: day(0) });
  await refused(open('Late 2', { businessDate: day(0) }), /already have an open shift at drawer Late/);
  await open('Front');
  await refused(open('Bar'), /already have an open shift at drawer/);
  assert.deepEqual((await hotel.store.list('shift', { state: 'Open' })).map((s) => s.data.BusinessDate).sort(), [day(0), day(1)]);

  const night = await Hotel.open();
  night.at(1, '01:00');
  await refused(night.do('openShift', { drawer: 'Bar', openingCash: 0 }), /already have an open shift at drawer Front/);
});

test('Two drawers on one day are added up in the day report and shown apart', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  const first = hotel.ctx.shift;
  await hotel.pay(booking, 1000);
  await refused(hotel.do('openShift', { drawer: 'Front', openingCash: 0 }), /already has an open shift/);
  await refused(hotel.do('openShift', { drawer: 'Bar', openingCash: 200 }), /already have an open shift at drawer Front/);
  await hotel.as(CLERK).do('openShift', { drawer: 'Bar', openingCash: 200 }).then((r) => { hotel.ctx.shift = r.shift; });
  await hotel.pay(booking, 1240);
  const report = await dayReport(hotel.store, { date: day(0) });
  assert.equal(report.shifts.length, 2);
  assert.deepEqual([report.openingCash, report.expectedCash, (await dayReport(hotel.store, { shift: first })).expectedCash], [1200, 3440, 2000]);
});
