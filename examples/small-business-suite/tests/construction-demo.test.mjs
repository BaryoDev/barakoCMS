import test from 'node:test';
import assert from 'node:assert/strict';
import { buildConstruction } from '../web/demo/construction.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { CODES } from '../web/parts/books/chart.mjs';
import { voucherRoom } from '../web/parts/books/commands.mjs';
import * as books from '../web/parts/books/reports.mjs';
import * as reports from '../web/parts/construction/reports.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { packageDocument, selfTransitions } from './books-helper.mjs';

const TODAY = '2026-03-31';

async function build(today = TODAY) {
  const user = { id: '10000000-0000-4000-8000-000000000001', name: 'Owner', roles: ['Owner'] };
  const store = new LocalStore(packageDocument, { user, selfTransitions, timeZone: 'Asia/Manila', clock: () => new Date(`${today}T04:00:00Z`) });
  return { store, ...(await buildConstruction(store, { today })) };
}

const built = build();

test('The sample has one finished project, fully paid, and one that is still running', async () => {
  const { store, finished, running, pendingVariation } = await built;
  const { rows } = await reports.projectList(store);
  assert.deepEqual(rows.map((row) => [row.id, row.state]).sort(), [[finished, 'Closed'], [running, 'Ongoing']].sort());
  const house = (await reports.contractLedger(store, { project: finished })).totals;
  assert.equal(house.billed, house.contract);
  assert.deepEqual([house.owed, house.advanceLeft, house.retentionHeld], [0, 0, 0]);
  assert.ok(house.advance > 0 && house.released > 0);
  const court = (await reports.contractLedger(store, { project: running })).totals;
  assert.ok(court.billed > 0 && court.billed < court.contract && court.owed > 0 && court.advanceLeft > 0 && court.retentionHeld > 0);
  assert.equal((await store.get(pendingVariation)).state, 'Sent');
});

test('The sample builder can choose how money is taken or paid', async () => {
  const { store } = await built;
  assert.deepEqual((await store.list('payMethod')).map(({ data }) => data.Kind).sort(), ['BankTransfer', 'Cash', 'Cheque', 'EWallet']);
});

test('The balance sheet balances on every day of the sample, and the bank is never overdrawn', async () => {
  const { store } = await built;
  let days = 0;
  for (let offset = -150; offset <= 0; offset++) {
    const sheet = await books.balanceSheet(store, { to: addDays(TODAY, offset) });
    assert.equal(sheet.balanced, true, `on day ${offset}`);
    assert.ok(sheet.assets.total > 0);
    days++;
  }
  assert.equal(days, 151);
  const bank = (await books.ledger(store, { account: CODES.bank })).rows;
  assert.ok(bank.length > 80);
  assert.ok(bank.every((row) => row.balance > 0));
});

test('The books agree with the project ledgers', async () => {
  const { store } = await built;
  assert.deepEqual((await reports.daysToPost(store)).rows, []);
  const held = new Map((await books.trialBalance(store)).rows.map((row) => [row.code, row.debit - row.credit]));
  const { totals } = await reports.receivables(store, { date: TODAY });
  assert.equal(held.get(CODES.receivable), totals.owed);
  assert.equal(held.get(CODES.retentionReceivable), totals.retentionHeld);
  // The year end moved last year's cost out of the accounts, so the statements are asked for the whole time.
  const { rows } = await reports.projectList(store);
  const statement = await books.incomeStatement(store, { from: addDays(TODAY, -150), to: TODAY });
  const income = statement.income.groups.flatMap((group) => group.rows).find((row) => row.code === CODES.projectIncome);
  const cents = (value) => Math.round(value * 100);
  assert.equal(cents(income.amount), rows.reduce((sum, row) => sum + cents(row.incomeSoFar), 0));
  const costCodes = [CODES.projectMaterials, CODES.projectLabour, CODES.projectEquipment, CODES.projectSubcontract, CODES.projectCost];
  const costs = statement.expenses.groups.flatMap((group) => group.rows).filter((row) => costCodes.includes(row.code));
  assert.ok(costs.length >= 4);
  assert.equal(costs.reduce((sum, row) => sum + cents(row.amount), 0), rows.reduce((sum, row) => sum + cents(row.cost), 0));
});

test('Every month that is over by more than ten days is closed, and the year with it', async () => {
  const { store } = await built;
  const { rows } = await books.months(store);
  assert.deepEqual(rows.map((row) => [row.period, row.closed]), [['2025-11', true], ['2025-12', true], ['2026-01', true], ['2026-02', true], ['2026-03', false]]);
  const lastYear = (await books.trialBalance(store, { to: '2025-12-31' })).rows.filter((row) => ['Income', 'Expense'].includes(row.kind));
  assert.ok(lastYear.length >= 6);
  assert.ok(lastYear.every((row) => row.debit === 0 && row.credit === 0));
});

test('Each practice user is somebody in the staff list, so the bookkeeper pays without an approval', async () => {
  const store = new LocalStore(packageDocument, { user: { id: 'boss', name: 'Boss', roles: ['Owner'] }, selfTransitions, timeZone: 'Asia/Manila', clock: () => new Date(`${TODAY}T04:00:00Z`) });
  const users = [{ id: 'keeper', role: 'Bookkeeper' }, { id: 'site', role: 'Site engineer' }];
  await buildConstruction(store, { today: TODAY, users });
  const staff = Object.fromEntries((await store.list('staff')).map(({ data }) => [data.Position, data.UserId]));
  assert.deepEqual([staff.Owner, staff.Bookkeeper, staff['Site engineer']], ['boss', 'keeper', 'site']);
  const user = { id: 'keeper', name: 'Keeper', roles: ['Bookkeeper'] };
  assert.equal(await voucherRoom(store, { user }), null);
});

test('Two builds for the same day are the same, and other days build too', async () => {
  const [first, second] = [await built, await build()];
  for (const type of ['journal', 'projectCost', 'projectEntry']) {
    const [a, b] = await Promise.all([first.store.list(type), second.store.list(type)]);
    assert.ok(a.length > 5, type);
    assert.deepEqual(a.map(({ id, data }) => [id, data]), b.map(({ id, data }) => [id, data]));
  }
  for (const today of ['2026-01-05', '2028-02-29']) {
    const { store } = await build(today);
    assert.equal((await books.balanceSheet(store)).balanced, true);
    assert.equal((await reports.projectList(store)).rows.length, 2);
  }
});
