// What the reports say of money, prices and guests: the same figure as on the bill, and nothing that happened is left out.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { CLERK, Hotel, OWNER, SUPERVISOR, day, refused, senior } from './hotel-helper.mjs';
import { belowZero, kindRows, meansRows, paymentColumns, slipRows, slipWords } from '../web/parts/hotel/screens/money-report.mjs';
import { totalsOf } from '../web/shell/table.mjs';
import { activityLog, agentCommission, dayReport, discountRegister, housekeeping, multiShiftSummary, pastBookings, registrationCard, roomRevenue, salesByBooking, salesByKind, shiftReport } from '../web/parts/hotel/reports.mjs';

test('Paid in the lists is what the bill says: money given back is taken off', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  // 1,120.00 for the room and paid, then 500.00 taken off and given back: 620.00 stays paid.
  const { payment } = await hotel.pay(booking, 1120);
  await hotel.do('addCharge', { booking, kind: 'Deduction', description: 'No hot water', unitPrice: 500, reason: 'No hot water' });
  await hotel.do('refundPayment', { booking, payment, method: hotel.ids.Cash, amount: 500, reason: 'Paid too much' });
  assert.equal((await hotel.totals(booking)).paid, 620);
  const list = await pastBookings(hotel.store, {});
  assert.equal(list.rows.length, 1);
  assert.deepEqual([list.rows[0].paid, list.rows[0].received, list.rows[0].refunds, list.rows[0].balance, list.totals.paid], [620, 1120, 500, 0, 620]);
  await hotel.do('checkOut', { booking });
  const { rows, totals } = await salesByBooking(hotel.store, { from: day(0), to: day(0) });
  assert.deepEqual([rows.length, rows[0].received, rows[0].refunds, totals.paid], [1, 1120, 500, 620]);
});

test('Cheques that are short need a note, and are found again in every report of the shift', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await hotel.pay(booking, 400, { method: hotel.ids.Cheque, chequeNumber: '0012', bank: 'Sample Bank' });
  await hotel.pay(booking, 200, { method: hotel.ids.Card, reference: 'A1' });
  const { shift } = hotel.ctx;
  const close = (note) => hotel.do('closeShift', { shift, counted: { cash: 1000, cheque: 300, card: 200 }, note });
  await refused(close(), /The cheques are short by PHP 100\.00\. Count again, or write a note/, 'note');
  await close('One cheque is missing');
  const report = await shiftReport(hotel.store, { shift });
  assert.deepEqual([report.expected.cheque, report.counted.cheque, report.differences.cheque, report.overShort], [400, 300, -100, 0]);
  assert.equal(report.differenceWords, 'The cheques are short by PHP 100.00.');
  assert.equal(slipWords(report), 'Cheques short 100.00');
  assert.deepEqual(slipRows(report).map(([label, value]) => [label, Number(value)]), [
    ['Card slips: should be', 200], ['Card slips: counted', 200], ['Card slips: exact', 0], ['Cheques: should be', 400], ['Cheques: counted', 300], ['Cheques: short', -100]]);
  const { rows } = await multiShiftSummary(hotel.store, { shifts: [shift] });
  assert.deepEqual([rows.length, rows[0].differences], [1, { cash: 0, card: 0, cheque: -100, other: null }]);
  assert.deepEqual((await dayReport(hotel.store, { date: day(0) })).shifts.map((s) => s.differences.cheque), [-100]);
  const log = await activityLog(hotel.store, { from: day(0), to: day(0), action: 'Shift closed over or short' });
  assert.deepEqual(log.rows.map((r) => r.detail), ['The cheques are short by PHP 100.00. Reason: One cheque is missing']);
});

test('A price that a supervisor lowered keeps the name of who agreed to it when breakfast or a card is added', async () => {
  const hotel = await Hotel.open({ shift: false });
  await hotel.as(SUPERVISOR).openShift(1000, 'Second desk');
  const booking = await hotel.book({ from: 1 });
  await hotel.do('changeRate', { booking, room: hotel.ids['101'], price: 950, reason: 'Noise next door' });
  await hotel.do('setBreakfast', { booking, room: hotel.ids['101'], on: true });
  const { cheaper } = (await dayReport(hotel.store, { date: day(0) })).unusualPrices;
  assert.deepEqual(cheaper.map((p) => [p.by, p.approvedBy]), [['Sol Cruz', 'Sol Cruz']]);
});

test('A price picked from the list needs nobody, and a later discount does not put other names on it', async () => {
  const hotel = await Hotel.open({ shift: false });
  await hotel.as(SUPERVISOR).openShift(1000, 'Second desk');
  const booking = await hotel.book({ from: 1 });
  await hotel.do('changeRate', { booking, room: hotel.ids['101'], rate: hotel.ids.lowRate, reason: 'Low season' });
  const read = async () => (await dayReport(hotel.store, { date: day(0) })).unusualPrices.cheaper.map((p) => [p.price, p.by, p.approvedBy, p.isListed]);
  assert.deepEqual(await read(), [[1008, 'Sol Cruz', '', true]]);
  await hotel.as(CLERK);
  await hotel.do('applyDiscount', { booking, discount: { kind: 'Promo', percentOff: 10 }, approvedBy: hotel.ids.Owner, reason: 'Opening offer' });
  assert.deepEqual(await read(), [[1008, 'Sol Cruz', '', true]]);
  assert.deepEqual((await discountRegister(hotel.store, { from: day(1), to: day(1) })).rows.map((r) => r.approvedBy), [OWNER.name]);
});

test('A price and a discount approved by two people keep each their own name', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 1 });
  const line = async () => (await hotel.bill(booking)).lines.find((l) => l.Kind === 'Room' && !l.isReversal && !l.isReversed).id;
  await hotel.do('applyDiscount', { booking, discount: { kind: 'Promo', percentOff: 10 }, approvedBy: hotel.ids.Supervisor, reason: 'Opening offer' });
  await hotel.do('correctCharge', { booking, line: await line(), change: { unitPrice: 900 }, approvedBy: hotel.ids.Owner, reason: 'Noise next door' });
  const { cheaper } = (await dayReport(hotel.store, { date: day(0) })).unusualPrices;
  assert.deepEqual(cheaper.map((p) => [p.price, p.approvedBy, p.isListed]), [[900, OWNER.name, false]]);
  const register = async () => (await discountRegister(hotel.store, { from: day(1), to: day(1) })).rows.map((r) => r.approvedBy);
  assert.deepEqual(await register(), [SUPERVISOR.name]);
  await hotel.do('applyDiscount', { booking, discount: { kind: 'Promo', percentOff: 20 }, approvedBy: hotel.ids.Owner, reason: 'Opening offer' });
  assert.deepEqual(await register(), [OWNER.name], 'a larger discount was agreed anew');
});

test('A kept booking shows the guest it was merged into, on the bill and on paper', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ customer: { LastName: 'Lao', FirstName: 'Mia', Phone: '0917 111', Address: 'Old street' } });
  const first = (await hotel.bill(booking)).booking.Customer;
  const other = await hotel.book({ rooms: ['102'], from: 5, customer: { LastName: 'Lao', FirstName: 'Maria', Phone: '0918 222', Address: 'New street' } });
  const customer = (await hotel.bill(other)).booking.Customer;
  await hotel.do('mergeCustomers', { keep: customer, merge: first, reason: 'Same person' });
  const shown = await hotel.bill(booking);
  assert.deepEqual([shown.customer.id, shown.customer.Address, shown.booking.Phone], [customer, 'New street', '0918 222']);
  const card = await registrationCard(hotel.store, { booking }, hotel.ctx);
  assert.deepEqual([card.customer.Address, card.booking.Phone], ['New street', '0918 222']);
  assert.deepEqual((await pastBookings(hotel.store, { customer })).rows.map((r) => r.id).sort(), [booking, other].sort());
});

test('Room revenue says how much is still to come, and has function rooms beside it', async () => {
  const hotel = await Hotel.open();
  await hotel.book({ nights: 3 });
  await hotel.book({ rooms: ['HALL'], from: 1 });
  // Three nights of 1,120.00, one of them tonight, and the hall for one day at 5,600.00.
  const r = await roomRevenue(hotel.store, { from: day(0), to: day(4) }, hotel.ctx);
  assert.deepEqual([r.revenue, r.nightsSold, r.toCome, r.functions], [3360, 3, { nights: 2, revenue: 2240 }, { days: 1, revenue: 5600 }]);
});

test('Sales free of VAT are below zero only on a day that takes something off a sale of another day', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 1, discount: senior() });
  // The night of tomorrow: 1,120.00 without VAT is 1,000.00, less 20 percent. All of the bill is free of VAT, so all of the 80.00 taken off today is.
  await hotel.do('addCharge', { booking, kind: 'Deduction', description: 'Late reply', unitPrice: 80, reason: 'Late reply' });
  const exempt = async (from, to) => (await salesByKind(hotel.store, { from, to })).totals.exempt;
  const both = await exempt(day(0), day(1));
  assert.deepEqual([await exempt(day(0), day(0)), await exempt(day(1), day(1)) - 80], [-80, both]);
  const { vat, saysVat } = await dayReport(hotel.store, { date: day(0) });
  assert.equal(vat.exempt, -80);
  assert.match(belowZero(vat, saysVat), /^Sales free of VAT below zero: .* a sale of another day\.$/);
  assert.equal(belowZero((await dayReport(hotel.store, { date: day(1) })).vat, true), false);
});

test('The registration card says what is taken off, so that price and total agree', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2, discount: { kind: 'Promo', percentOff: 10 } });
  const card = await registrationCard(hotel.store, { booking }, hotel.ctx);
  assert.equal(card.rooms.length, 1);
  assert.deepEqual([card.rooms[0].price, card.rooms[0].extras, card.rooms[0].discount, card.rooms[0].total, card.discount], [1120, 0, 224, 2016, 224]);
});

test('A room whose guest stays on is on the cleaning list each morning until somebody cleaned it', async () => {
  const hotel = await Hotel.open();
  await hotel.book({ nights: 3 });
  const toClean = async () => (await housekeeping(hotel.store, {}, hotel.ctx)).rows.filter((r) => r.stayClean).map((r) => r.code);
  assert.deepEqual(await toClean(), []);
  hotel.at(1);
  assert.deepEqual(await toClean(), ['101']);
  await hotel.do('setRoomState', { room: hotel.ids['101'], state: 'Cleaning' });
  await hotel.do('setRoomState', { room: hotel.ids['101'], state: 'Clean' });
  assert.deepEqual(await toClean(), []);
  hotel.at(2);
  assert.deepEqual(await toClean(), ['101']);
  hotel.at(3);
  assert.deepEqual(await toClean(), []);
});


test('A deposit that is taken and used counts once in the money of a shift, and a bill put on account not at all', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  const { payment } = await hotel.do('takeDeposit', { booking, method: hotel.ids.Cash, amount: 500 });
  await hotel.do('useDeposit', { booking, deposit: payment, amount: 500 });
  await hotel.pay(booking, 860);
  await hotel.pay(booking, 2000, { method: hotel.ids.OnCredit });
  // 3 x 1,120.00 is 3,360.00: 500.00 from the deposit, 860.00 in cash, 2,000.00 on account. The drawer took 500.00 and 860.00.
  assert.equal((await hotel.totals(booking)).balance, 0);
  const report = await shiftReport(hotel.store, { shift: hotel.ctx.shift });
  assert.equal(report.payments.length, 4);
  assert.equal(Number(totalsOf(paymentColumns, report.payments).Amount), 1360);
  assert.deepEqual(meansRows(report).map(([label, value, look]) => [label, Number(value), look]), [
    ['Cash (2)', 1360, undefined], ['Money in all', 1360, 'total'], ['On credit (1), no money', 2000, 'note'], ['From the deposit (1), no money', 500, 'note']]);
  assert.deepEqual(kindRows(report).map((k) => [k.title, k.count, Number(k.amount), report.payments.filter(k.keep).length]), [
    ['Payment', 1, 860, 1], ['Charged to account', 1, 2000, 1], ['Deposit', 1, 500, 1], ['Deposit used', 1, 500, 1]]);
});

test('A cheque has its own number, so it is saved without another reference', async () => {
  const hotel = await Hotel.open();
  await hotel.store.batch([{ op: 'create', contentType: 'payMethod', id: crypto.randomUUID(), data: { Name: 'Company cheque', Kind: 'Cheque', NeedsReference: true } }], { key: crypto.randomUUID() });
  const booking = await hotel.book();
  await refused(hotel.pay(booking, 100, { method: 'Company cheque' }), /Write the cheque number/, 'chequeNumber');
  await hotel.pay(booking, 1120, { method: 'Company cheque', chequeNumber: '0012' });
  assert.equal((await hotel.totals(booking)).balance, 0);
});

test('An agent earns on the whole bill, also for a guest who walked in', async () => {
  const hotel = await Hotel.open();
  const agent = crypto.randomUUID();
  await hotel.store.batch([{ op: 'create', contentType: 'agent', id: agent, data: { Name: 'Sample Travel', Percent: 10, Amount: 50 } }], { key: crypto.randomUUID() });
  const booking = await hotel.book({ source: 'WalkIn', agent });
  await hotel.do('addCharge', { booking, item: hotel.ids.towel, qty: 1 });
  // 10 percent of 1,120.00 and 75.00 is 119.50, and 50.00 for the booking.
  const { rows, total } = await agentCommission(hotel.store, { from: day(0), to: day(0) });
  assert.deepEqual([rows.length, rows[0].charges, total], [1, 1195, 169.5]);
});

test('A shift that gave back more by card than it took has no card slips to count', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  const { payment } = await hotel.pay(booking, 1120, { method: hotel.ids.Card, reference: 'A1' });
  await hotel.closeShift(1000, 'The card slip was left out');
  await hotel.openShift();
  await hotel.do('addCharge', { booking, kind: 'Deduction', description: 'No hot water', unitPrice: 200, reason: 'No hot water' });
  await hotel.do('refundPayment', { booking, payment, method: hotel.ids.Card, amount: 200, reason: 'No hot water' });
  const { id, differences, overShort } = await hotel.do('closeShift', { shift: hotel.ctx.shift, counted: { cash: 1000, card: 0 } });
  assert.deepEqual([differences.card, overShort], [0, 0]);
  const report = await shiftReport(hotel.store, { shift: id });
  assert.deepEqual([slipWords(report), slipRows(report).map(([label, value]) => [label, Number(value)])], ['Exact', [['Card slips: more given back than taken', -200]]]);
});
