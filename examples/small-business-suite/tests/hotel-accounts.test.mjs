import test from 'node:test';
import assert from 'node:assert/strict';
import { CLERK, Hotel, OWNER, SUPERVISOR, day, refused } from './hotel-helper.mjs';
import { ACCOUNTS, CODES } from '../web/parts/books/chart.mjs';
import { customerAccounts, customerStatement, dayReport, shiftReport } from '../web/parts/hotel/reports.mjs';
import { run } from '../web/engine/run.mjs';

const EXPENSE = ACCOUNTS.find((a) => a.Kind === 'Expense').Code;
const keep = (hotel, contentType, data) => {
  const id = crypto.randomUUID();
  return hotel.store.batch([{ op: 'create', contentType, id, data }], { key: crypto.randomUUID() }).then(() => id);
};

/** Two stays of one customer that were charged to the account on day 0 and day 1. */
async function twoStaysOnCredit(customerData = {}) {
  const hotel = await Hotel.open();
  const customer = await keep(hotel, 'customer', { LastName: 'Dela Cruz', FirstName: 'Ben', Company: 'Sample Trading', ...customerData });
  const first = await hotel.book({ customer: { id: customer } });
  await hotel.pay(first, 1120, { method: hotel.ids.OnCredit });
  await hotel.do('checkOut', { booking: first });
  await hotel.nextDay(1);
  const second = await hotel.book({ customer: { id: customer }, rooms: ['102'], from: 1 });
  await hotel.pay(second, 1120, { method: hotel.ids.OnCredit });
  return { hotel, customer, first, second };
}

test('A stay charged to the account settles the bill, is never cash, and is collected once as cash later', async () => {
  const { hotel, customer, first, second } = await twoStaysOnCredit();
  assert.equal((await hotel.totals(first)).balance, 0);
  assert.equal((await shiftReport(hotel.store, { shift: hotel.ctx.shift })).expected.cash, 1000);
  await hotel.nextDay(2);
  // 1500 pays the older stay in full and 380 of the newer one.
  const got = await hotel.do('collectAccount', { customer, method: hotel.ids.Cash, amount: 1500, tendered: 2000 });
  assert.deepEqual([got.payments.length, got.change, got.left], [2, 500, 740]);
  const report = await shiftReport(hotel.store, { shift: hotel.ctx.shift });
  assert.deepEqual([report.expected.cash, report.cashIn], [2500, 1500]);
  assert.deepEqual([(await hotel.totals(first)).balance, (await hotel.totals(second)).balance], [0, 0]);
  await refused(hotel.do('collectAccount', { customer, method: hotel.ids.Cash, amount: 741 }), /Only PHP 740\.00 is owed/);
  await refused(hotel.do('collectAccount', { customer, booking: first, method: hotel.ids.Cash }), /owes nothing/);
  await refused(hotel.do('collectAccount', { customer, method: hotel.ids.OnCredit }), /how the money is received/);
  await hotel.do('collectAccount', { customer, method: hotel.ids.Card, reference: 'A1' });
  await refused(hotel.do('collectAccount', { customer, method: hotel.ids.Cash }), /owes nothing/);
});

test('Two desks collecting the same account at the same moment: one of them saves nothing', async () => {
  const { hotel, customer, second } = await twoStaysOnCredit();
  const ask = { customer, booking: second, method: hotel.ids.Cash };
  const results = await Promise.allSettled([hotel.do('collectAccount', ask), hotel.do('collectAccount', ask)]);
  assert.deepEqual(results.map((r) => r.status).sort(), ['fulfilled', 'rejected']);
  assert.equal((await shiftReport(hotel.store, { shift: hotel.ctx.shift })).cashIn, 1120);
});

test('Credit already collected cannot be taken off or voided as well', async () => {
  const { hotel, customer, second } = await twoStaysOnCredit();
  await hotel.do('collectAccount', { customer, booking: second, method: hotel.ids.Cash, amount: 1000 });
  const credit = (await hotel.bill(second)).payments.find((p) => p.MethodKind === 'OnCredit');
  await refused(hotel.do('refundPayment', { payment: credit.id, amount: 121, reason: 'x' }), /Only PHP 120\.00/);
  hotel.as(SUPERVISOR);
  await refused(hotel.do('voidPayment', { payment: credit.id, reason: 'x' }), /already paid by the customer/);
});

test('The statement starts with what was owed before, and keeps a balance after each row', async () => {
  const { hotel, customer } = await twoStaysOnCredit();
  await hotel.nextDay(3);
  await hotel.do('collectAccount', { customer, method: hotel.ids.Cash, amount: 1500 });
  const all = await customerStatement(hotel.store, { customer }, hotel.ctx);
  assert.deepEqual(all.rows.map((r) => [r.date, r.what, r.charge, r.payment, r.balance]).slice(0, 2), [[day(0), 'Stay', 1120, 0, 1120], [day(1), 'Stay', 1120, 0, 2240]]);
  assert.deepEqual([all.rows.length, all.opening, all.closing, all.name], [4, 0, 740, 'Ben Dela Cruz']);
  const later = await customerStatement(hotel.store, { customer, from: day(1), to: day(1) }, hotel.ctx);
  assert.deepEqual([later.opening, later.rows.length, later.closing], [1120, 1, 2240]);
});

test('What is owed is put by age from the day it was due, and equals the accounts receivable in the books', async () => {
  const { hotel, customer } = await twoStaysOnCredit();
  await hotel.do('postDay', { date: day(0) });
  await hotel.nextDay(2);
  await hotel.do('postDay', { date: day(1) });
  const now = await customerAccounts(hotel.store, { date: day(1) });
  assert.deepEqual([now.rows.length, now.rows[0].customer, now.rows[0].stays.length], [1, customer, 2]);
  const total = now.rows[0].stays.reduce((sum, stay) => sum + stay.owed, 0);
  assert.deepEqual([total, await hotel.inBooks(CODES.receivable, day(1))], [2240, 2240]);
  // Due 30 days after the stay, so on day 45 they are 15 and 14 days late.
  const late = await customerAccounts(hotel.store, { date: day(45) });
  assert.deepEqual(late.rows[0].stays.map((s) => s.due), [day(30), day(31)]);
  assert.notDeepEqual(late.totals, now.totals);
});

test('Over the credit limit a clerk needs an approver', async () => {
  const { hotel, second } = await twoStaysOnCredit({ CreditLimit: 2500 });
  await hotel.do('addCharge', { booking: second, kind: 'Item', item: hotel.ids.towel, qty: 4 });
  await hotel.clerkAtWork();
  const ask = { booking: second, method: hotel.ids.OnCredit, amount: 300 };
  await refused(hotel.do('takePayment', ask), /PHP 40\.00 over the credit limit of PHP 2,500\.00/);
  await hotel.do('takePayment', { ...ask, amount: 260 });
  await hotel.do('takePayment', { ...ask, amount: 40, approvedBy: hotel.ids.Owner });
  assert.equal((await hotel.lastNote()).approvedBy, 'Ona Reyes');
});

test('Merging two customers keeps both entries, moves the account over and tells what to save', async () => {
  const { hotel, customer, second } = await twoStaysOnCredit();
  const stays = await keep(hotel, 'customer', { LastName: 'Dela Cruz', FirstName: 'Benjamin', Phone: '0917 555 0100' });
  hotel.as(CLERK);
  await refused(hotel.do('mergeCustomers', { keep: stays, merge: customer, approvedBy: hotel.ids.Owner }), /Ask one of them to sign in/);
  hotel.as(OWNER);
  await refused(hotel.do('mergeCustomers', { keep: stays, merge: stays }), /two different/);
  const { update } = await hotel.do('mergeCustomers', { keep: stays, merge: customer, take: ['FirstName'], reason: 'Same person' });
  assert.deepEqual(update, { id: stays, data: { LastName: 'Dela Cruz', FirstName: 'Ben', Company: 'Sample Trading', Phone: '0917 555 0100' } });
  await hotel.store.update(update.id, update.data);
  const [row, ...more] = (await customerAccounts(hotel.store, { date: day(1) })).rows;
  assert.deepEqual([more.length, row.customer, row.name, row.stays.length], [0, stays, 'Ben Dela Cruz', 2]);
  // Collecting through the old entry still finds the money, and a new booking goes to the one that stays.
  assert.equal((await hotel.do('collectAccount', { customer, booking: second, method: hotel.ids.Cash })).customer, stays);
  const again = await hotel.book({ customer: { id: customer }, from: 6 });
  assert.equal((await hotel.bill(again)).booking.Customer, stays);
  await refused(hotel.do('mergeCustomers', { keep: stays, merge: customer }), /already merged/);
});

test('A cash voucher and a bank deposit leave the drawer of the front desk', async () => {
  const hotel = await Hotel.open();
  await hotel.pay(await hotel.book(), 1120);
  const cheque = await hotel.book({ rooms: ['102'] });
  await hotel.pay(cheque, 1120, { method: hotel.ids.Cheque, bank: 'Sample Bank', chequeNumber: '100' });
  const paidBy = { BusinessDate: day(0), Period: day(0).slice(0, 7), Shift: hotel.ctx.shift };
  const supplies = 'Supplies for the desk';
  await keep(hotel, 'cashVoucher', { ...paidBy, Payee: 'Corner store', Purpose: supplies, PaidFrom: CODES.cash, Lines: [{ Account: EXPENSE, Amount: 250 }], Amount: 250 });
  await keep(hotel, 'bankDeposit', { ...paidBy, FromAccount: CODES.cash, BankAccount: '1050', Amount: 800 });
  await keep(hotel, 'bankDeposit', { ...paidBy, FromAccount: CODES.chequesOnHand, BankAccount: '1050', Amount: 1120 });
  const report = await shiftReport(hotel.store, { shift: hotel.ctx.shift });
  // 1000 opening + 1120 paid - 250 voucher - 800 to the bank.
  assert.deepEqual([report.expected.cash, report.expected.cheque, report.takenOutCash, report.takenOut.length], [1070, 0, 1050, 3]);
  const closed = await hotel.closeShift(1070);
  assert.equal(closed.overShort, 0);
  const today = await dayReport(hotel.store, { date: day(0) });
  assert.deepEqual([today.shifts[0].expectedCash, today.expectedCash, today.overShort], [1070, 1070, 0]);
});

test('A day already posted gives an empty batch, which run() answers instead of failing', async () => {
  const hotel = await Hotel.open();
  await hotel.book();
  const { postDay } = await import('../web/parts/hotel/commands.mjs');
  assert.equal((await run(hotel.store, postDay, { date: day(0) }, hotel.ctx)).nothing, undefined);
  assert.equal((await run(hotel.store, postDay, { date: day(0) }, hotel.ctx)).nothing, true);
});
