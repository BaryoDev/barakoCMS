// Only days of the calendar until today, one writer at a time in a month, and a name on everything that is written.
import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import * as books from '../web/parts/books/commands.mjs';
import * as reports from '../web/parts/books/reports.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { inBooks, journalOf, newBusiness, packageDocument, refusedByStore, selfTransitions } from './books-helper.mjs';

const NO_DAY = ['2026-13-05', '2026-00-10', '2026-02-29', '2026-02-30', '2026-04-31', '2026-01-32', '2026-01-00', '2100-02-29', '2026-1-5'];
const LEAP = ['2028-02-29', '2000-02-29'];
const sold = (date, more = {}) => journalOf([[CODES.cash, 100, 0], [CODES.otherIncome, 0, 100]], { date, ...more });
const cashAt = async ({ store }, to) => {
  const row = (await reports.trialBalance(store, { to })).rows.find(({ code }) => code === CODES.cash);
  return row ? row.debit - row.credit : 0;
};
const typed = (date) => ({ date, description: 'x', lines: [{ account: CODES.cash, debit: 1 }, { account: CODES.otherIncome, credit: 1 }] });
const voucher = { payee: 'Store', purpose: 'Water', account: CODES.supplies, amount: 5, paidFrom: CODES.bank };

/** The steps of a paper and its entry on another date, without the turns around them. */
async function rawPaper(business, command, input, date) {
  const { steps } = await command(business.store, input, business.ctx);
  const kept = steps.filter((step) => step.op === 'create' && step.contentType !== 'turn');
  assert.equal(kept.length, 2);
  for (const { data } of kept) Object.assign(data, { BusinessDate: date, Period: date.slice(0, 7) });
  return kept;
}

async function refusedOn(business, date, message) {
  const [entry, paid] = await rawPaper(business, books.payVoucher, voucher, date);
  const [moved, banked] = await rawPaper(business, books.depositToBank, { amount: 5 }, date);
  for (const steps of [[sold(date)], [entry], [moved], [paid], [banked]]) await refusedByStore(business.store, steps, 422, message);
}

test('Every entry of the books has a day of the calendar', async () => {
  const business = await newBusiness({ date: '2101-03-10' });
  for (const date of NO_DAY) {
    await refusedOn(business, date, /must be a date/);
    await assert.rejects(() => business.do(books.postEntry, typed(date)), /Choose the date/);
  }
  for (const date of LEAP) await business.store.batch(inBooks([sold(date)]));
  assert.equal((await business.store.list('journal')).length, 2);
  for (const Period of ['2026-13', '2026-00']) await refusedByStore(business.store, [closeOf(Period)], 422, /Write the month as year-month/);
});

test('Nothing is written in the books for a day that is still to come', async () => {
  const business = await newBusiness();
  await refusedOn(business, '2026-03-11', /still to come/);
  await assert.rejects(() => business.do(books.postEntry, typed('2026-03-11')), /still to come/);
  await assert.rejects(() => business.do(books.payVoucher, { ...voucher, date: '2062-03-10' }), /still to come/);
  await business.do(books.postEntry, typed('2026-03-10'));
  assert.equal((await business.store.list('journal')).length, 1);
});

/** A store that an earlier edition filled: it took any two digits as a month, and any year. */
async function fromEarlier(steps, { date = '2027-02-10' } = {}) {
  const old = structuredClone(packageDocument);
  old.contentTypes.journal.rules = [];
  const business = await newBusiness({ date });
  const before = new LocalStore(old, { user: business.store.user, selfTransitions, timeZone: 'Asia/Manila' });
  await before.importAll(await business.store.exportAll());
  await before.batch(steps);
  await business.store.importAll(await before.exportAll());
  return business;
}

test('An entry of a day that does not exist is named when a month or a year is closed, and reversing it on its own day lets both close', async () => {
  const wrong = [sold('2026-13-05'), sold('2026-11-31', { origin: 'Hotel', key: 'hotel:2026-11-31:1' })];
  const business = await fromEarlier([sold('2026-11-05'), sold('2027-01-05'), ...wrong]);
  const numbers = await Promise.all(wrong.map(async ({ id }) => (await business.store.get(id)).data.Number));
  const names = (number, date) => (error) => {
    for (const part of [`entry ${number}`, `dated ${date}`, 'not a day of the calendar', 'Reverse it']) assert.ok(error.message.includes(part), error.message);
    return true;
  };
  await assert.rejects(() => business.do(books.closeMonth, { period: '2026-11' }), names(numbers[1], '2026-11-31'));
  await assert.rejects(() => business.do(books.closeYear, { year: 2026 }), names(numbers[1], '2026-11-31'));
  const seen = await reports.months(business.store);
  assert.deepEqual(seen.rows.map((row) => row.period), ['2026-11', '2027-01']);
  assert.deepEqual(seen.wrongDates.map(({ number, date }) => [number, date]), [[numbers[1], '2026-11-31'], [numbers[0], '2026-13-05']]);

  await business.do(books.reverseEntry, { entry: wrong[1].id, reason: 'No such day' });
  await business.do(books.closeMonth, { period: '2026-11' });
  await assert.rejects(() => business.do(books.closeMonth, { period: '2027-01' }), names(numbers[0], '2026-13-05'));
  await business.do(books.reverseEntry, { entry: wrong[0].id, reason: 'No such day' });
  assert.deepEqual((await reports.months(business.store)).wrongDates, []);
  assert.deepEqual([await cashAt(business, '2026-11-30'), await cashAt(business, '2026-12-31'), await cashAt(business, '2027-01-31')], [100, 100, 200], 'it is out of every report');
  await business.do(books.closeYear, { year: 2026 });
  for (const period of ['2026-12', '2027-01']) await business.do(books.closeMonth, { period });
  assert.deepEqual((await business.store.list('periodClose', { state: 'Closed' })).map(({ data }) => data.Period).sort(), ['2026-11', '2026-12', '2027-01']);
});

test('An entry an earlier edition dated ahead is reversed on its own day', async () => {
  const ahead = sold('2062-03-05');
  const business = await fromEarlier([ahead]);
  await business.do(books.reverseEntry, { entry: ahead.id, reason: 'Wrong year' });
  assert.equal(await cashAt(business, '2062-12-31'), 0);
});

test('Only the reversal of such an entry may have its day, and the reversal of any other has a real one', async () => {
  const [right, wrong] = [sold('2026-11-05'), sold('2026-13-05')];
  const business = await fromEarlier([right, wrong]);
  const back = (of, date) => {
    const step = journalOf([[CODES.otherIncome, 100, 0], [CODES.cash, 0, 100]], { date, key: `reverse:${of.id}` });
    step.data.Reverses = of.id;
    return [step];
  };
  await refusedByStore(business.store, back(right, '2026-13-05'), 422, /must be a date/);
  await refusedByStore(business.store, back(wrong, '2026-13-06'), 422, /must be a date/);
  await business.store.batch(inBooks(back(wrong, '2026-13-05')));
  assert.equal(await cashAt(business, '2027-12-31'), 100);
});

const closeOf = (Period, more = {}) => ({ op: 'create', contentType: 'periodClose', id: crypto.randomUUID(), data: { Period, ClosedBy: 'Somebody else', ...more } });

test('An entry and the close of a month each take the turn of the books', async () => {
  const business = await newBusiness();
  for (const step of [sold('2026-02-05'), closeOf('2026-02')]) await assert.rejects(() => business.store.batch([step]), /Take a turn on the books first/);
  await business.store.batch(inBooks([sold('2026-02-05')]));
  await business.store.batch(inBooks([closeOf('2026-02')]));
  await refusedByStore(business.store, [sold('2026-02-06')], 422, /2026-02 is closed/);
});

test('Who wrote an entry, a paper or a close is known, whatever name was sent with it', async () => {
  const business = await newBusiness();
  const { store } = business;
  const me = store.user.id;
  const papers = [await business.do(books.payVoucher, voucher), await business.do(books.depositToBank, { amount: 5 })];
  for (const { rows: [row] } of [await reports.voucherList(store), await reports.depositList(store)]) assert.equal(row.by, 'Tester');
  for (const { id } of papers) assert.equal((await store.get(id)).data.EnteredBy, me);
  const raw = closeOf('2026-01', { EnteredBy: 'somebody' });
  const entry = sold('2026-02-05');
  entry.data.EnteredBy = 'somebody';
  await store.batch(inBooks([raw]));
  await store.batch(inBooks([entry]));
  await business.do(books.closeMonth, { period: '2026-02' });
  for (const type of ['journal', 'periodClose']) {
    const all = await store.list(type);
    assert.equal(all.length, type === 'journal' ? 3 : 2);
    for (const { data } of all) assert.equal(data.EnteredBy, me);
  }
  const { rows } = await reports.journalList(store);
  assert.deepEqual(rows.map((row) => row.by), ['Tester', 'Tester', 'Tester']);
  assert.deepEqual((await reports.months(store)).rows.map((row) => [row.period, row.closedBy]), [['2026-01', 'Tester'], ['2026-02', 'Tester'], ['2026-03', '']]);
  await business.do(books.reopenMonth, { period: '2026-02', note: 'A late bill' });
  const [{ data }] = await store.list('periodClose', { state: 'Reopened' });
  assert.equal(data.ReopenedBy, me);
  assert.deepEqual((await reports.months(store)).rows.map((row) => row.openedBy), ['', 'Tester', '']);
  await business.do(books.closeMonth, { period: '2026-02' });
  assert.deepEqual((await reports.months(store)).rows.map((row) => row.openedBy), ['', '', '']);
});
