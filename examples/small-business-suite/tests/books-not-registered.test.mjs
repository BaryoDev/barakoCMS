// The books of a business that is not registered for VAT, and of one whose registration ends or starts. Every figure is worked out by hand.
import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import * as books from '../web/parts/books/commands.mjs';
import * as reports from '../web/parts/books/reports.mjs';
import { inBooks, journalOf, newBusiness, refusedByStore } from './books-helper.mjs';

const NEVER = [{ from: '2020-01-01', registered: false }];
const ENDS = [{ from: '2020-01-01' }, { from: '2026-03-11', registered: false }];
const STARTS = [{ from: '2020-01-01', registered: false }, { from: '2026-03-11' }];
const paper = { payee: 'Corner store', purpose: 'Bond paper', account: CODES.supplies };

async function balances(store, to) {
  const { rows } = await reports.trialBalance(store, { to });
  return Object.fromEntries(rows.map((row) => [row.code, Number(row.debit ?? 0) - Number(row.credit ?? 0)]));
}

/** A voucher of 1,120.00 with 120.00 on the account of the VAT to claim, sent past the command. */
function rawVoucher(date, more = {}, account = CODES.inputVat) {
  const id = crypto.randomUUID();
  const Lines = [{ Account: CODES.supplies, Amount: 1000 }, { Account: account, Amount: 120 }];
  const entry = journalOf([[CODES.supplies, 1000, 0], [account, 120, 0], [CODES.cash, 0, 1120]], { date, origin: 'Cash', key: `voucher:${id}` });
  entry.data = { ...entry.data, SourceId: id, ...more };
  return [entry, { op: 'create', contentType: 'cashVoucher', id, data: { BusinessDate: date, Period: date.slice(0, 7), Payee: 'Corner store', Purpose: 'Paper', PaidFrom: CODES.cash, Lines, Amount: 1120, Key: id, Entry: entry.id, ...more } }];
}

const settingsOf = async (store) => (await store.list('taxSetting')).sort((a, b) => a.data.EffectiveFrom.localeCompare(b.data.EffectiveFrom));

test('Not registered, the whole amount paid is the cost, and VAT to claim is refused by the command and by the server', async () => {
  const business = await newBusiness({ tax: NEVER });
  await assert.rejects(() => business.do(books.payVoucher, { ...paper, amount: 1000, inputVat: 120 }), /not registered for VAT on Tue 10 Mar 2026/);
  const [setting] = await settingsOf(business.store);
  await refusedByStore(business.store, rawVoucher('2026-03-10'), 422, /not registered for VAT/);
  await refusedByStore(business.store, rawVoucher('2026-03-10', { TaxSetting: setting.id }), 422, /not registered for VAT/);
  // Paid 1,120.00, of which the supplier calls 120.00 VAT: the cost is 1,120.00.
  await business.do(books.payVoucher, { ...paper, amount: 1120 });
  const held = await balances(business.store);
  assert.deepEqual([held[CODES.supplies], held[CODES.inputVat] ?? 0, held[CODES.cash]], [1120, 0, -1120]);
});

test('An entry by hand cannot claim VAT either, but what is on hand from before can be moved', async () => {
  const business = await newBusiness({ tax: NEVER });
  const [{ id: TaxSetting }] = await settingsOf(business.store);
  const claim = journalOf([[CODES.inputVat, 120, 0], [CODES.cash, 0, 120]]);
  await assert.rejects(() => business.do(books.postEntry, { description: 'VAT', lines: [{ account: CODES.inputVat, debit: 120 }, { account: CODES.cash, credit: 120 }] }), /not registered for VAT/);
  await refusedByStore(business.store, [claim], 422, /not registered for VAT/);
  await refusedByStore(business.store, [{ ...claim, data: { ...claim.data, TaxSetting } }], 422, /not registered for VAT/);
  await refusedByStore(business.store, [journalOf([[CODES.inputVat, 120, 0], [CODES.payable, 0, 120]], { origin: 'Purchase', key: 'purchase:1' })], 422, /not registered for VAT/);
  await assert.rejects(() => business.do(books.depositToBank, { from: 'Cash', bankAccount: CODES.inputVat, amount: 120 }), /bank or a cash account/);
  // 300.00 of VAT is still on hand from the time it was registered. 300.00 of it goes to the cost of supplies.
  await business.do(books.openingBalances, { lines: [{ account: CODES.inputVat, debit: 300 }] });
  await business.do(books.postEntry, { description: 'VAT that cannot be claimed', lines: [{ account: CODES.supplies, debit: 300 }, { account: CODES.inputVat, credit: 300 }] });
  const held = await balances(business.store);
  assert.deepEqual([held[CODES.inputVat] ?? 0, held[CODES.supplies], held[CODES.ownerEquity]], [0, 300, -300]);
});

test('A day of goods or of projects cannot claim VAT for a business that never was registered', async () => {
  const business = await newBusiness({ tax: NEVER });
  const day = (origin, key) => journalOf([[CODES.inputVat, 120, 0], [CODES.payable, 0, 120]], { origin, key });
  const sent = [day('Stock', 'Stock:2026-03-10:1'), day('Project', 'construction:2026-03-10:1')].map((step, index) => ({ ...step, data: { ...step.data, SourceId: ['Stock:2026-03-10', 'construction:2026-03-10'][index] } }));
  assert.equal(sent.length, 2);
  for (const step of sent) await refusedByStore(business.store, [step], 422, /never registered for VAT/);
  const registered = await newBusiness();
  for (const step of sent) await registered.store.batch(inBooks([step]));
});

test('Registered until 10 March: a voucher of that day keeps its VAT, also when it is voided later, and one of 11 March has none', async () => {
  const business = await newBusiness({ tax: ENDS });
  const { id } = await business.do(books.payVoucher, { ...paper, amount: 1000, inputVat: 120 });
  const before = JSON.stringify(await reports.trialBalance(business.store, { to: '2026-03-10' }));
  business.at('2026-03-11');
  await assert.rejects(() => business.do(books.payVoucher, { ...paper, amount: 1000, inputVat: 120 }), /not registered for VAT on Wed 11 Mar 2026/);
  await business.do(books.payVoucher, { ...paper, amount: 1120 });
  assert.equal(JSON.stringify(await reports.trialBalance(business.store, { to: '2026-03-10' })), before);
  // Dated back to the last day of the registration, it still has VAT.
  await business.do(books.payVoucher, { ...paper, date: '2026-03-10', amount: 500, inputVat: 60 });
  // Supplies 1,000.00 + 1,120.00 + 500.00 = 2,620.00. VAT 120.00 + 60.00 = 180.00. Cash 1,120.00 + 1,120.00 + 560.00 = 2,800.00.
  let held = await balances(business.store);
  assert.deepEqual([held[CODES.supplies], held[CODES.inputVat], held[CODES.cash]], [2620, 180, -2800]);
  await business.do(books.voidVoucher, { voucher: id, reason: 'Wrong payee' });
  held = await balances(business.store);
  assert.deepEqual([held[CODES.supplies], held[CODES.inputVat], held[CODES.cash]], [1620, 60, -1680]);
  const [first, second] = await settingsOf(business.store);
  await refusedByStore(business.store, rawVoucher('2026-03-11', { TaxSetting: first.id }), 422, /not registered for VAT/);
  await refusedByStore(business.store, rawVoucher('2026-03-11', { TaxSetting: second.id }), 422, /not registered for VAT/);
});

test('Registered from 11 March: VAT is claimed from that day, not before', async () => {
  const business = await newBusiness({ tax: STARTS });
  const second = (await settingsOf(business.store))[1];
  await assert.rejects(() => business.do(books.payVoucher, { ...paper, amount: 1000, inputVat: 120 }), /not registered/);
  await refusedByStore(business.store, rawVoucher('2026-03-10', { TaxSetting: second.id }), 422, /not registered for VAT/);
  business.at('2026-03-11');
  await business.do(books.payVoucher, { ...paper, amount: 1000, inputVat: 120 });
  assert.equal((await balances(business.store))[CODES.inputVat], 120);
});

test('The VAT summary says whether the business was registered on those days, and shows VAT that should not be there', async () => {
  const never = await newBusiness({ tax: NEVER });
  await never.do(books.payVoucher, { ...paper, amount: 1120 });
  const march = { from: '2026-03-01', to: '2026-03-31' };
  const none = await reports.vatSummary(never.store, march);
  assert.deepEqual([none.registered, none.outputVat, none.inputVat, none.difference, none.input.length], ['No', 0, 0, 0, 0]);
  const part = await newBusiness({ tax: ENDS });
  await part.do(books.payVoucher, { ...paper, amount: 1000, inputVat: 120 });
  const some = await reports.vatSummary(part.store, march);
  assert.deepEqual([some.registered, some.inputVat, some.difference], ['Part', 120, -120]);
  assert.equal((await reports.vatSummary(part.store, { from: '2026-03-01', to: '2026-03-10' })).registered, 'Yes');
  assert.equal((await reports.vatSummary(part.store, { from: '2026-03-11', to: '2026-03-31' })).registered, 'No');
});

test('A month of a business that is not registered closes with no VAT in its statements', async () => {
  const business = await newBusiness({ date: '2026-02-10', tax: NEVER });
  // Billed 11,200.00 for a job, paid 1,120.00 for paper: earned 10,080.00.
  await business.do(books.postEntry, { description: 'Service', lines: [{ account: CODES.cash, debit: 11200 }, { account: CODES.otherIncome, credit: 11200 }] });
  await business.do(books.payVoucher, { ...paper, amount: 1120 });
  business.at('2026-03-01');
  await business.do(books.closeMonth, { period: '2026-02' });
  const income = await reports.incomeStatement(business.store, { from: '2026-02-01', to: '2026-02-28' });
  assert.deepEqual([income.income.total, income.expenses.total, income.netIncome], [11200, 1120, 10080]);
  const sheet = await reports.balanceSheet(business.store, { to: '2026-02-28' });
  assert.deepEqual([sheet.assets.total, sheet.liabilities.total, sheet.currentEarnings, sheet.balanced], [10080, 0, 10080, true]);
  assert.doesNotMatch(JSON.stringify(sheet), /VAT/);
});
