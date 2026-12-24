import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import { addFund, depositToBank, openingBalances, payVoucher, postEntry } from '../web/parts/books/commands.mjs';
import * as reports from '../web/parts/books/reports.mjs';
import { newBusiness } from './books-helper.mjs';

const entry = (business, date, description, lines) => business.at(date).do(postEntry, { description, lines: lines.map(([account, debit, credit, more]) => ({ account, debit, credit, ...more })) });

async function shop() {
  const business = await newBusiness({ date: '2026-01-02' });
  await business.do(openingBalances, { lines: [{ account: CODES.cash, debit: 20000 }, { account: CODES.inventory, debit: 30000 }, { account: CODES.loansPayable, credit: 10000 }] });
  // Sales of 11,200.00 with VAT: 10,000.00 net and 1,200.00 output VAT
  await entry(business, '2026-01-10', 'Sales', [[CODES.cash, 11200, 0], [CODES.salesIncome, 0, 10000], [CODES.outputVat, 0, 1200]]);
  await entry(business, '2026-01-10', 'Cost of the goods sold', [[CODES.costOfSales, 6000, 0], [CODES.inventory, 0, 6000]]);
  await business.at('2026-02-03').do(payVoucher, { payee: 'Landlord', purpose: 'Rent', account: CODES.rent, amount: 2500, inputVat: 300 });
  await business.do(depositToBank, { amount: 15000, bank: 'Sample Bank' });
  return business;
}

test('The income statement counts the days it is asked for, both ends included', async () => {
  const { store } = await shop();
  const january = await reports.incomeStatement(store, { from: '2026-01-10', to: '2026-01-31' });
  assert.deepEqual([january.income.total, january.expenses.total, january.netIncome], [10000, 6000, 4000]);
  const both = await reports.incomeStatement(store, { from: '2026-01-01', to: '2026-02-03' });
  assert.deepEqual([both.income.total, both.expenses.total, both.netIncome], [10000, 8500, 1500]);
  assert.deepEqual(both.expenses.groups.map((group) => [group.name, group.total]), [['Cost of sales', 6000], ['Operating expenses', 2500]]);
});

test('Assets equal liabilities and equity with the earnings so far', async () => {
  const { store } = await shop();
  const sheet = await reports.balanceSheet(store, { to: '2026-02-28' });
  // cash 20,000 + 11,200 - 2,800 - 15,000 = 13,400; bank 15,000; stock 24,000; input VAT 300
  assert.equal(sheet.assets.total, 13400 + 15000 + 24000 + 300);
  assert.equal(sheet.liabilities.total, 10000 + 1200);
  assert.equal(sheet.equity.total, 40000);
  assert.equal(sheet.currentEarnings, 1500);
  assert.equal(sheet.totalLiabilitiesAndEquity, 52700);
  assert.equal(sheet.balanced, true);
});

test('A trial balance from a date shows what was brought forward', async () => {
  const { store } = await shop();
  const trial = await reports.trialBalance(store, { from: '2026-02-01', to: '2026-02-28' });
  const cash = trial.rows.find((row) => row.code === CODES.cash);
  assert.deepEqual([cash.opening, cash.debits, cash.credits, cash.debit], [31200, 0, 17800, 13400]);
  assert.equal(trial.balanced, true);
});

test('The ledger of an account runs on its own side, and the cash book adds up', async () => {
  const { store } = await shop();
  const vat = await reports.ledger(store, { account: CODES.outputVat });
  assert.deepEqual(vat.rows.map((row) => [row.credit, row.balance]), [[1200, 1200]]);
  const cash = await reports.ledger(store, { account: CODES.cash, from: '2026-02-01' });
  assert.deepEqual([cash.opening, ...cash.rows.map((row) => row.balance)], [31200, 28400, 13400]);
  const book = await reports.cashBook(store, { from: '2026-02-01', to: '2026-02-28' });
  assert.deepEqual(book.books.map((held) => [held.code, held.opening, held.in, held.out, held.closing]), [[CODES.cash, 31200, 0, 17800, 13400], [CODES.bank, 0, 15000, 0, 15000]]);
  assert.deepEqual(book.totals, { opening: 31200, in: 15000, out: 17800, closing: 28400 });
});

test('The VAT summary shows output less input, and the journal list every entry', async () => {
  const { store } = await shop();
  const vat = await reports.vatSummary(store, { from: '2026-01-01', to: '2026-03-31' });
  assert.deepEqual([vat.outputVat, vat.inputVat, vat.difference], [1200, 300, 900]);
  assert.match(vat.note, /Not a tax return/);
  const list = await reports.journalList(store, { from: '2026-02-01', origin: 'Cash' });
  assert.deepEqual(list.rows.map((row) => row.total), [2800, 15000]);
});

test('A non-profit sees each fund apart: what came in, what was spent, what moved, what is left', async () => {
  const business = await newBusiness({ date: '2026-01-02' });
  await business.do(addFund, { code: 'WELL', name: 'Water well', kind: 'Restricted', purpose: 'A deep well for the school', giver: 'A donor' });
  await business.do(openingBalances, { lines: [{ account: CODES.bank, debit: 5000 }] });
  await entry(business, '2026-01-05', 'Grant', [[CODES.bank, 100000, 0, { fund: 'WELL' }], [CODES.donations, 0, 100000, { fund: 'WELL' }]]);
  await entry(business, '2026-01-06', 'Collection', [[CODES.cash, 8000, 0], [CODES.donations, 0, 8000]]);
  await business.at('2026-01-20').do(payVoucher, { payee: 'Driller', purpose: 'First payment', paidFrom: CODES.bank, lines: [{ account: CODES.programExpenses, amount: 60000, fund: 'WELL' }, { account: CODES.programExpenses, amount: 1000 }] });
  await entry(business, '2026-01-25', 'Share of the office, allowed by the giver', [[CODES.retainedEarnings, 5000, 0, { fund: 'WELL' }], [CODES.retainedEarnings, 0, 5000]]);
  const { funds, restricted, unrestricted, all } = await reports.activitiesByFund(business.store, { from: '2026-01-03', to: '2026-01-31' });
  assert.deepEqual(funds.map((fund) => [fund.code, fund.opening, fund.income.total, fund.expenses.total, fund.moved, fund.closing]), [['', 5000, 8000, 1000, 5000, 17000], ['WELL', 0, 100000, 60000, -5000, 35000]]);
  assert.equal(restricted.closing, 35000);
  assert.equal(unrestricted.closing, 17000);
  assert.equal(all.moved, 0);
  const sheet = await reports.balanceSheet(business.store, { to: '2026-01-31' });
  assert.equal(sheet.assets.total, all.closing);
});
