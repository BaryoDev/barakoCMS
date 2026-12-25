// The order in which months and years are closed, and the days a paper may carry.
import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import * as books from '../web/parts/books/commands.mjs';
import * as reports from '../web/parts/books/reports.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { inBooks, newBusiness, packageDocument, refusedByStore, selfTransitions } from './books-helper.mjs';

const post = (business, date, debit, credit, amount) => business.do(books.postEntry, { date, description: 'Test', lines: [{ account: debit, debit: amount }, { account: credit, credit: amount }] });
const retained = async (business, to) => {
  const row = (await reports.trialBalance(business.store, { to })).rows.find(({ code }) => code === CODES.retainedEarnings);
  return row ? row.credit - row.debit : 0;
};
const closedMonths = async ({ store }) => (await store.list('periodClose', { state: 'Closed' })).map(({ data }) => data.Period).sort();

/** 2025 earns 70,000.00 and 2026 earns 30,000.00. */
async function twoYears() {
  const business = await newBusiness({ date: '2027-01-15' });
  await post(business, '2025-06-10', CODES.cash, CODES.otherIncome, 100000);
  await post(business, '2025-07-10', CODES.supplies, CODES.cash, 30000);
  await post(business, '2026-05-05', CODES.cash, CODES.otherIncome, 30000);
  return business;
}

test('Years are closed in order, so that each result lands in its own year', async () => {
  const business = await twoYears();
  assert.equal(await books.yearToClose(business.store, business.ctx), 2025);
  await assert.rejects(() => business.do(books.closeYear, { year: 2026 }), /Close the year 2025 first/);
  await business.do(books.closeYear, { year: 2025 });
  assert.equal(await books.yearToClose(business.store, business.ctx), 2026);
  await business.do(books.closeYear, { year: 2026 });
  assert.equal(await books.yearToClose(business.store, business.ctx), null);
  assert.deepEqual([await retained(business, '2025-12-31'), await retained(business, '2026-12-31')], [70000, 100000]);
});

test('A year before a closed year is not closed again or reopened until the later one is taken back', async () => {
  const business = await twoYears();
  const first = await business.do(books.closeYear, { year: 2025 });
  const second = await business.do(books.closeYear, { year: 2026 });
  await post(business, '2025-12-30', CODES.supplies, CODES.cash, 1000);
  const { data: { Number: number } } = await business.store.get(second.ids[0]);
  const tellsWhatToDo = (error) => { assert.match(error.message, /The year 2026 is closed already/); assert.ok(error.message.includes(`reverse the entry ${number} in the journal`), error.message); return true; };
  await assert.rejects(() => business.do(books.closeYear, { year: 2025 }), tellsWhatToDo);
  await assert.rejects(() => business.do(books.reverseEntry, { entry: first.ids[0], reason: 'Wrong' }), tellsWhatToDo);
  await business.do(books.reverseEntry, { entry: second.ids[0], reason: 'A late bill of 2025' });
  assert.equal((await business.do(books.closeYear, { year: 2025 })).netIncome, -1000);
  await business.do(books.closeYear, { year: 2026 });
  assert.deepEqual([await retained(business, '2025-12-31'), await retained(business, '2026-12-31')], [69000, 99000]);
});

test('Closing a month closes the empty months before it, and none of them takes an entry afterwards', async () => {
  const business = await newBusiness({ date: '2027-01-15' });
  for (const date of ['2026-06-10', '2026-07-10', '2026-12-10']) await post(business, date, CODES.cash, CODES.otherIncome, 10);
  await business.do(books.closeMonth, { period: '2026-06' });
  await business.do(books.closeMonth, { period: '2026-07' });
  const { empty } = await business.do(books.closeMonth, { period: '2026-12' });
  assert.deepEqual(empty, ['2026-08', '2026-09', '2026-10', '2026-11']);
  assert.deepEqual(await closedMonths(business), ['2026-06', '2026-07', '2026-08', '2026-09', '2026-10', '2026-11', '2026-12']);
  await assert.rejects(() => post(business, '2026-09-05', CODES.cash, CODES.otherIncome, 5), /2026-09 is closed/);
  await refusedByStore(business.store, [{ op: 'create', contentType: 'journal', id: crypto.randomUUID(), data: { BusinessDate: '2026-09-05', Period: '2026-09', Key: 'manual:late', Origin: 'Manual', Description: 'Late', Lines: [{ Account: CODES.cash, Debit: 5, Credit: 0 }, { Account: CODES.otherIncome, Debit: 0, Credit: 5 }] } }], 422, /2026-09 is closed/);
  await assert.rejects(() => post(business, '2026-05-05', CODES.cash, CODES.otherIncome, 5), /2026-12 is closed already, and 2026-05 comes before it/);
});

test('A month from a mistyped year does not stop the closing of this one', async () => {
  const business = await newBusiness({ date: '2027-01-15' });
  await post(business, '2006-12-10', CODES.cash, CODES.otherIncome, 10);
  await post(business, '2026-12-10', CODES.cash, CODES.otherIncome, 10);
  await business.do(books.closeMonth, { period: '2006-12' });
  await business.do(books.closeMonth, { period: '2026-12' });
  const closed = await closedMonths(business);
  assert.ok(closed.length > 12 && closed.includes('2026-11'));
  await assert.rejects(() => post(business, '2010-05-05', CODES.cash, CODES.otherIncome, 5), /is closed already/);
});

test('The store closes no month that still runs, whoever asks', async () => {
  const { store } = await newBusiness({ date: '2026-03-31' });
  const close = (Period) => [{ op: 'create', contentType: 'periodClose', id: crypto.randomUUID(), data: { Period, ClosedBy: 'Tester' } }];
  await refusedByStore(store, close('2026-03'), 422, /2026-03 is not over yet/);
  await refusedByStore(store, close('2026-04'), 422, /2026-04 is not over yet/);
  await store.batch(inBooks(close('2026-02')));
});

async function withShift(business, date) {
  const [staff] = await business.store.list('staff');
  const shift = crypto.randomUUID();
  await business.store.batch([{ op: 'create', contentType: 'shift', id: shift, data: { Key: shift, Cashier: staff.id, Drawer: 'Till 1', BusinessDate: date, OpenedAt: `${date}T01:00:00Z`, OpeningCash: 5000 } }]);
  business.ctx.shift = shift;
  return shift;
}

const PAID = { payee: 'Corner store', purpose: 'Water', account: CODES.supplies, amount: 100 };

test('Money out of a drawer carries the day of its shift, and says where the date of the paper goes', async () => {
  const business = await newBusiness();
  await withShift(business, '2026-03-10');
  const WHERE = /belongs to the day of its shift, Tue 10 Mar 2026\. Write the date of the paper in the reference/;
  for (const date of ['2026-03-09', '2026-04-19']) {
    await assert.rejects(() => business.do(books.payVoucher, { ...PAID, date }), WHERE);
    await assert.rejects(() => business.do(books.depositToBank, { amount: 5, date }), /belongs to the day of its shift/);
  }
  const { id } = await business.at('2026-03-11').do(books.payVoucher, PAID);
  assert.equal((await business.store.get(id)).data.BusinessDate, '2026-03-10', 'also when the shift goes past midnight');
  const { journal } = await business.do(books.voidVoucher, { voucher: id, reason: 'Wrong' });
  assert.equal((await business.store.get(journal)).data.BusinessDate, '2026-03-10', 'the money comes back to the same shift');
});

test('Bank money is in no drawer: it keeps its own date and stays out of the shift', async () => {
  const business = await newBusiness();
  await withShift(business, '2026-03-10');
  const { id } = await business.do(books.payVoucher, { ...PAID, paidFrom: CODES.bank, date: '2026-03-02' });
  const { data } = await business.store.get(id);
  assert.deepEqual([data.BusinessDate, data.Shift], ['2026-03-02', undefined]);
});

test('The store refuses a paper of another day out of the drawer', async () => {
  const business = await newBusiness();
  await withShift(business, '2026-03-10');
  for (const [command, input] of [[books.payVoucher, PAID], [books.depositToBank, { amount: 5 }]]) {
    const { steps } = await command(business.store, input, business.ctx);
    for (const { data } of steps) if (data?.BusinessDate) Object.assign(data, { BusinessDate: '2026-03-09' });
    await refusedByStore(business.store, steps, 422, /day of its shift/);
  }
});

/** A store that an earlier edition filled: papers counted from the start there, with or without their entry. */
async function fromEarlier(fill) {
  const old = structuredClone(packageDocument);
  const types = old.contentTypes;
  for (const name of ['cashVoucher', 'bankDeposit', 'journal']) types[name].rules = [];
  const business = await newBusiness();
  const before = new LocalStore(old, { user: business.store.user, selfTransitions, timeZone: 'Asia/Manila', clock: () => new Date('2026-03-10T04:00:00Z') });
  await before.importAll(await business.store.exportAll());
  const papers = await fill(before);
  await business.store.importAll(await before.exportAll());
  return { business, papers };
}

test('A voucher of an earlier edition can be voided, whether its entry is there or not', async () => {
  const day = { BusinessDate: '2026-03-10', Period: '2026-03' };
  const { business, papers: [whole, alone, halfVoid] } = await fromEarlier(async (store) => {
    const ids = [crypto.randomUUID(), crypto.randomUUID(), crypto.randomUUID()];
    const paper = (id) => ({ op: 'create', contentType: 'cashVoucher', id, data: { ...day, Payee: 'Corner store', Purpose: 'Water', PaidFrom: CODES.cash, Lines: [{ Account: CODES.supplies, Amount: 100 }], Amount: 100 } });
    const entry = (id) => ({ op: 'create', contentType: 'journal', id: crypto.randomUUID(), data: { ...day, Key: `voucher:${id}`, SourceId: id, Origin: 'Cash', Description: 'Water', Lines: [{ Account: CODES.supplies, Debit: 100, Credit: 0 }, { Account: CODES.cash, Debit: 0, Credit: 100 }] } });
    await store.batch([paper(ids[0]), entry(ids[0]), paper(ids[1]), paper(ids[2]), entry(ids[2]), { op: 'transition', id: ids[2], transition: 'Void', data: { VoidReason: 'Twice', Key: ids[2] } }]);
    return ids;
  });
  const supplies = async () => (await reports.trialBalance(business.store)).rows.filter(({ code }) => code === CODES.supplies).reduce((sum, row) => sum + row.debit - row.credit, 0);
  assert.equal(await supplies(), 200);
  await business.do(books.voidVoucher, { voucher: whole, reason: 'Wrong' });
  assert.equal(await supplies(), 100);
  await business.do(books.voidVoucher, { voucher: alone, reason: 'No entry' });
  assert.equal(await supplies(), 100);
  const [standing] = (await business.store.list('journal', { where: { SourceId: halfVoid } }));
  await business.do(books.reverseEntry, { entry: standing.id, reason: 'Its voucher is void' });
  assert.equal(await supplies(), 0);
  for (const id of [whole, alone, halfVoid]) assert.equal((await business.store.get(id)).state, 'Voided');
});

test('A voucher without its entry, or with an entry that says something else, is refused by the store', async () => {
  const business = await newBusiness();
  for (const [command, input, account] of [[books.payVoucher, PAID, 'PaidFrom'], [books.depositToBank, { amount: 100, fee: 5 }, 'FromAccount']]) {
    const steps = (await command(business.store, input, business.ctx)).steps.filter(({ op, contentType }) => op === 'create' && contentType !== 'turn');
    const [entry, paper] = steps;
    assert.deepEqual(steps.map((step) => step.contentType), ['journal', command === books.payVoucher ? 'cashVoucher' : 'bankDeposit']);
    const saying = (more) => ({ ...paper, data: { ...paper.data, ...more } });
    const wrong = [
      [paper], [entry, saying({ Entry: undefined })], [entry, saying({ [account]: CODES.eWallet })],
      [entry, saying({ Amount: 101, ...(paper.data.Lines && { Lines: [{ Account: CODES.supplies, Amount: 101 }] }) })],
      [entry, saying(paper.data.Lines ? { Lines: [{ Account: CODES.rent, Amount: 100 }] } : { Fee: 6 })],
    ];
    for (const sent of wrong) await refusedByStore(business.store, sent, 422, /together with its journal entry|no '?journal|not found|does not exist/i);
    await business.store.batch(inBooks(steps));
  }
});
