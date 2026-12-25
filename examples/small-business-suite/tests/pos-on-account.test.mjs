// Money on an account at the till: what it is called, that it counts once, what is still owed afterwards, and what the count at closing compares.
import test from 'node:test';
import assert from 'node:assert/strict';
import { openShop, refuses, DAY } from './pos-helper.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import * as desk from '../web/parts/hotel/commands.mjs';
import { shiftReport as deskShift, dayReport as hotelDay, multiShiftSummary } from '../web/parts/hotel/reports.mjs';
import { kindRows, paymentColumns as deskColumns, slipRows } from '../web/parts/hotel/screens/money-report.mjs';
import { paymentName } from '../web/parts/hotel/screens/common.mjs';
import { shiftReport } from '../web/parts/pos/reports.mjs';
import { readSale } from '../web/parts/pos/screens/sale.mjs';
import { paymentColumns } from '../web/parts/pos/screens/shift-data.mjs';
import { standingOf, stillOwed } from '../web/parts/pos/screens/still-owed.mjs';
import { comparisonOf, slipsAsked } from '../web/parts/shared/shift-closing.mjs';
import { totalsOf } from '../web/shell/table.mjs';

const GOODS = { soap: { price: 35, cost: 20, opening: 50 } };

/** A guest who charged a stay of 2,800.00 to their account at the desk and soap for 35.00 at the till, both in the shift of the till. */
async function owing() {
  const shop = await openShop({ packageName: 'hotel', goods: GOODS });
  const type = await shop.add('roomType', { Name: 'Standard', Use: 'Guest', Capacity: 2 });
  const room = await shop.add('room', { Code: '101', RoomType: type });
  await shop.add('roomRate', { RoomType: type, Name: 'Normal', RoomOnly: 2800, WithBreakfast: 3000, DefaultFor: type });
  shop.as('owner');
  const customer = await shop.add('customer', { LastName: 'Lim', FirstName: 'Ana', CreditLimit: 10000 });
  const { booking } = await shop.run(desk.book, { customer: { id: customer }, rooms: [{ room }], arrival: DAY, departure: '2026-07-07', adults: 1, checkInNow: true, source: 'WalkIn' });
  shop.as('cashier');
  await shop.run(desk.takePayment, { booking, method: shop.methods.OnCredit, amount: 2800 });
  const { sale } = await shop.sell([shop.line('soap', 1)], { customer, payments: [shop.pay('OnCredit')] });
  return { shop, customer, booking, sale };
}

test('After a payment at the till it says what is still owed in the whole business, and for what', async () => {
  const { shop, customer, booking, sale } = await owing();
  const { Number: number } = await shop.entry(booking);
  const standing = await standingOf(shop.store, customer, shop.ctx());
  const paid = await shop.run(till.collect, { customer, sale, ...shop.pay('Cash', 35) });
  assert.equal(paid.left, 0);
  assert.equal(stillOwed({ standing, ...paid }), `PHP 2,800.00 is still owed for stay of Ana Lim, ${number}.`);
  assert.equal(stillOwed({ standing, amount: 10, left: 25 }), `PHP 2,825.00 is still owed: 25.00 for goods from the till; 2,800.00 for stay of Ana Lim, ${number}.`);
  assert.equal(stillOwed({ standing: null, ...paid, onSale: true }), 'Nothing more is owed on this sale.', 'nothing is promised about what was not read');
  assert.equal(stillOwed({ standing: { ...standing, items: standing.items.filter(({ part }) => part === 'pos'), hidden: ['Hotel'] }, ...paid }), 'Nothing more is owed at the till. You may not see what is owed to: Hotel.');

  const last = await shop.sell([shop.line('soap', 1)], { customer, payments: [shop.pay('OnCredit')] });
  await shop.run(desk.collectAccount, { customer, booking, method: shop.methods.Cash, amount: 2800 });
  const only = await standingOf(shop.store, customer, shop.ctx());
  assert.equal(stillOwed({ standing: only, ...(await shop.run(till.collect, { customer, sale: last.sale, ...shop.pay('Cash', 35) })) }), 'Nothing is owed any more.');
});

test('The same words stand for a charge and for the money that came in for it, at the till, at the desk and on the sale', async () => {
  const { shop, customer, booking, sale } = await owing();
  await shop.run(till.collect, { customer, sale, ...shop.pay('Cash', 35) });
  await shop.run(desk.collectAccount, { customer, booking, method: shop.methods.Cash, amount: 800 });
  await shop.sell([shop.line('soap', 2)], { payments: [shop.pay('Cash', 20), shop.pay('Card', 50, { reference: 'A1' })] });
  const words = [['Charged to account', 'OnCredit', 2800], ['Charged to account', 'OnCredit', 35], ['Received on account', 'Cash', 35], ['Received on account', 'Cash', 800], ['Payment', 'Cash', 20], ['Payment', 'Card', 50]];
  for (const report of [await shiftReport(shop.store, { shift: shop.shift }), await deskShift(shop.store, { shift: shop.shift }), await hotelDay(shop.store, { date: DAY }, shop.ctx())]) {
    assert.deepEqual(report.payments.map((p) => [paymentName(p), p.MethodKind, p.Amount]).sort(), [...words].sort());
    assert.deepEqual(kindRows(report).map((k) => [k.title, k.count, Number(k.amount), report.payments.filter(k.keep).length]), [['Payment', 2, 70, 2], ['Charged to account', 2, 2835, 2], ['Received on account', 2, 835, 2]]);
  }
  assert.deepEqual((await readSale(shop.store, sale)).payments.map(paymentName), ['Charged to account', 'Received on account']);
});

test('Only money that came in is added up in the list of payments, and several shifts agree with it', async () => {
  const { shop, customer, booking, sale } = await owing();
  await shop.run(till.collect, { customer, sale, ...shop.pay('Cash', 35) });
  await shop.run(desk.collectAccount, { customer, booking, method: shop.methods.Cash, amount: 800 });
  const report = await shiftReport(shop.store, { shift: shop.shift });
  assert.equal(report.payments.length, 4);
  for (const columns of [paymentColumns(report), deskColumns]) assert.equal(Number(totalsOf(columns, report.payments).Amount), 835);
  const apart = paymentColumns(report).find(({ key }) => key === 'noMoney');
  assert.deepEqual(report.payments.map((p) => Number(apart.value(p) || 0)).filter(Boolean).sort((a, b) => a - b), [35, 2800]);
  const { rows: [row], totals } = await multiShiftSummary(shop.store, { shifts: [shop.shift] });
  assert.deepEqual([row.onCredit, row.onAccount, totals.onAccount, row.cash], [2835, 835, 835, 835]);
});

test('A shop without accounts has no empty column for them', async () => {
  const shop = await openShop({ goods: GOODS });
  await shop.sell([shop.line('soap', 1)]);
  const keys = paymentColumns(await shiftReport(shop.store, { shift: shop.shift })).map(({ key }) => key);
  assert.deepEqual(keys, ['Number', 'PaidAt', 'saleNumber', 'Kind', 'methodName', 'Amount']);
});

test('Closing at the till compares every way to pay, and a difference in any of them needs a note', async () => {
  const shop = await openShop({ goods: { lamp: { price: 75, cost: 40, opening: 9 } } });
  await shop.sell([shop.line('lamp', 1)], { payments: [{ ...shop.pay('Cheque'), chequeNumber: '0042' }] });
  const report = await shiftReport(shop.store, { shift: shop.shift });
  assert.deepEqual(slipsAsked(report).map(([key]) => key), ['cheque']);
  const compared = comparisonOf(report, { count: { 1000: '1' }, cheque: '0' }).map(({ label, expected, counted, diff }) => [label, Number(expected), Number(counted), Number(diff)]);
  assert.deepEqual(compared, [['Cash', 1000, 1000, 0], ['Cheques', 75, 0, -75]]);
  const counted = { cash: 1000, cheque: 0 };
  await refuses(shop.run(till.closeShift, { counted }), /The cheques are short by PHP 75\.00\. Count again, or write a note\./);
  await shop.run(till.closeShift, { counted, note: 'Cheque not found' });
  const closed = await shiftReport(shop.store, { shift: shop.shift });
  assert.deepEqual([closed.differenceWords, closed.overShort, closed.differences.cheque], ['The cheques are short by PHP 75.00.', 0, -75]);
  assert.deepEqual(slipRows(closed).map(([label, value]) => [label, Number(value)]), [['Cheques: should be', 75], ['Cheques: counted', 0], ['Cheques: short', -75]]);
  const notes = await shop.rows('auditNote');
  assert.deepEqual(notes.map(({ Action, Reason }) => [Action, Reason]), [['Shift closed over or short', 'Cheque not found']]);
});

test('A closing without a note that still waits on a device with the older version is taken as it is', async () => {
  const shop = await openShop({ goods: GOODS });
  const made = await till.closeShift(shop.store, { counted: { cash: 990 }, note: 'Ten short' }, shop.ctx());
  const steps = made.steps.filter(({ contentType }) => contentType !== 'auditNote');
  assert.equal(made.steps.length - steps.length, 1);
  const close = steps.find(({ data }) => data?.CloseNote);
  delete close.data.CloseNote;
  await shop.store.batch(steps, { key: made.key });
  assert.equal((await shop.entry(shop.shift)).state, 'Closed');
});
