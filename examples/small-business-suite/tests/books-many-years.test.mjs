// The books and the projects after years. The journal is longer than a list may be, and every balance must still be the whole one.
import test from 'node:test';
import assert from 'node:assert/strict';
import { run } from '../web/engine/run.mjs';
import * as books from '../web/parts/books/commands.mjs';
import * as reports from '../web/parts/books/reports.mjs';
import { ACCOUNTS } from '../web/parts/books/chart.mjs';
import { costSums } from '../web/parts/construction/reports/cost-sums.mjs';
import { projectList } from '../web/parts/construction/reports.mjs';
import { keepBalances } from '../web/parts/shared/keep-balances.mjs';
import { OWNER, OldBusiness, TODAY, cents, day, dice } from './old-business.mjs';

const FUNDS = [undefined, 'F-1', 'F-2'];
const codes = ACCOUNTS.map(({ Code }) => Code);
const kindOf = new Map(ACCOUNTS.map(({ Code, Kind }) => [Code, Kind]));

/** Entries of three years at random, and costs of four projects. */
async function oldBooks(seed, count) {
  const old = new OldBusiness();
  const roll = dice(seed);
  for (const { Code, Name, Kind, Normal, Group } of ACCOUNTS) old.add('account', null, day(-4000), { Code, Name, Kind, Normal, Group });
  for (const Code of FUNDS.slice(1)) old.add('fund', null, day(-4000), { Code, Name: Code, Kind: 'Restricted' });
  old.add('staff', null, day(-4000), { Name: OWNER.name, Position: 'Owner', UserId: OWNER.id });
  const projects = [1, 2, 3, 4].map((n) => old.add('project', 'Ongoing', day(-1100), { Number: `P-${n}`, Name: `House ${n}`, ClientName: 'Sample', Key: `P-${n}` }));
  for (let i = 0; i < count; i += 1) {
    const on = day(-1090 + Math.floor((i * 1090) / count));
    const Fund = FUNDS[roll(3)];
    const amount = (1 + roll(99_999)) / 100;
    const [debit, credit] = [codes[roll(codes.length)], codes[roll(codes.length)]];
    old.add('journal', null, on, { Number: `J-${i}`, BusinessDate: on, Period: on.slice(0, 7), Key: `manual:${i}`, Origin: 'Manual', Description: 'Sample', Lines: [{ Account: debit, Debit: amount, Credit: 0, Fund }, { Account: credit, Debit: 0, Credit: amount, Fund }] });
    old.add('projectCost', null, on, { Project: projects[roll(4)], Kind: ['Material', 'Labour'][roll(2)], BusinessDate: on, Period: on.slice(0, 7), Description: 'Sample', Cost: amount, Amount: amount, Paid: amount, PaidFrom: 'Cash', Qty: 1, Unit: 'lot', Rate: amount });
  }
  await old.save();
  return old;
}

/** Debits less credits of every account from one day to another, in cents, from every entry there is. */
function plainCount(entries, { from = '0000', to = '9999', wanted = () => true }) {
  const sums = {};
  for (const { type, data } of entries) if (type === 'journal' && data.BusinessDate >= from && data.BusinessDate <= to) for (const line of data.Lines) if (wanted(line)) sums[line.Account] = (sums[line.Account] ?? 0) + cents(line.Debit) - cents(line.Credit);
  return withoutZero(sums);
}
const withoutZero = (sums) => Object.fromEntries(Object.entries(sums).filter(([, amount]) => amount !== 0).sort(([a], [b]) => (a < b ? -1 : 1)));

async function shown(store, days) {
  const { rows, balanced, totals } = await reports.trialBalance(store, days);
  assert.ok(balanced && totals.debit > 0);
  return withoutZero(Object.fromEntries(rows.map((row) => [row.code, cents(row.debit) - cents(row.credit)])));
}

const DAYS = [{}, { to: day(-1) }, { to: day(-14) }, { to: day(-400) }, { to: day(-1080) }, { from: day(-300), to: day(-200) }, { from: day(-20), to: TODAY }];

test('With more than 10,000 entries on the server a trial balance and the costs of the projects are whole', async () => {
  const old = await oldBooks(5, 10_300);
  const store = await old.onServer();
  assert.deepEqual(await shown(store, {}), plainCount(old.entries, {}));
  const projects = await projectList(store);
  assert.equal(projects.rows.length, 4);
  assert.equal(projects.rows.reduce((sum, row) => sum + cents(row.cost), 0), old.entries.filter(({ type }) => type === 'projectCost').reduce((sum, { data }) => sum + cents(data.Cost), 0));
});

test('Every report of the books equals a plain count, with lists of any length, before and after months are kept', async () => {
  for (const seed of [3, 4711]) {
    const old = await oldBooks(seed, 1500);
    const { store, ctx } = old;
    const short = await old.copy({ listCap: 150 });
    const check = async (one, note) => {
      for (const days of DAYS) assert.deepEqual(await shown(one, days), plainCount(old.entries, { to: days.to }), `seed ${seed}, ${JSON.stringify(days)}, ${note}`);
      const sheet = await reports.balanceSheet(one, { to: day(-100) });
      const right = plainCount(old.entries, { to: day(-100) });
      const assets = Object.entries(right).filter(([code]) => kindOf.get(code) === 'Asset').reduce((sum, [, amount]) => sum + amount, 0);
      assert.equal(cents(sheet.totals?.assets ?? sheet.assets.total), assets, note);
      const cash = await reports.ledger(one, { account: '1010', from: day(-250), to: day(-50) });
      const upTo = (date) => plainCount(old.entries, { to: date })['1010'] ?? 0;
      assert.deepEqual([cents(cash.opening), cents(cash.closing)], [upTo(day(-251)), upTo(day(-50))], note);
      const fund = await reports.ledger(one, { account: '1010', from: day(-250), to: day(-50), fund: 'F-1' });
      assert.equal(cents(fund.opening), plainCount(old.entries, { to: day(-251), wanted: (line) => line.Fund === 'F-1' })['1010'] ?? 0, note);
      assert.equal((await reports.months(one)).rows.reduce((sum, row) => sum + (row.entries ?? 0), 0), 1500, note);
      const costs = withoutZero(Object.fromEntries((await costSums(one)).map(({ project, kind, cost }) => [`${project} ${kind}`, cents(String(cost))])));
      const plain = {};
      for (const { type, data } of old.entries) if (type === 'projectCost') plain[`${data.Project} ${data.Kind}`] = (plain[`${data.Project} ${data.Kind}`] ?? 0) + cents(data.Cost);
      assert.equal(Object.keys(plain).length, 8);
      assert.deepEqual(costs, withoutZero(plain), note);
    };
    await check(store, 'one list');
    await check(short, 'short lists');
    for (const month of [-900, -300, 0]) await keepBalances(store, ctx, day(month));
    assert.deepEqual((await store.list('keptBalance', { where: { Part: 0 } })).map(({ data }) => data.Of).sort(), ['journal', 'journal', 'journal', 'projectCosts', 'projectCosts', 'projectCosts']);
    await check(store, 'kept');
  }
});

test('A year is closed to the cent with a journal longer than a list, and what was kept before it still holds', async () => {
  const old = await oldBooks(21, 1200);
  const { ctx } = old;
  await keepBalances(old.store, ctx, TODAY);
  const store = await old.copy({ listCap: 150 });
  await store.adopt({ put: await old.store.list('keptBalance') });
  const first = Number(day(-1090).slice(0, 4));
  assert.equal(await books.yearToClose(store, ctx), first);
  const byKind = (sums) => Object.entries(sums).filter(([code]) => ['Income', 'Expense'].includes(kindOf.get(code)));
  const right = byKind(plainCount(old.entries, { to: `${first}-12-31` }));
  assert.ok(right.length > 10);
  const { result } = await run(store, books.closeYear, { year: first }, ctx);
  assert.equal(cents(result.netIncome), -right.reduce((sum, [, amount]) => sum + amount, 0));
  assert.deepEqual(byKind(await shown(store, { to: `${first}-12-31` })), []);
  assert.equal(await books.yearToClose(store, ctx), first + 1);
});
