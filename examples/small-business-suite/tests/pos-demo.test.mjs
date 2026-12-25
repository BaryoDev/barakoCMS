// The sample store is two weeks of ordinary work through the same commands as the screens, so its stock, drawers, accounts and books must agree.
import test from 'node:test';
import assert from 'node:assert/strict';
import { LocalStore } from '../web/engine/local-store.mjs';
import { buildShop, submit } from '../web/demo/shop.mjs';
import { addDays, eachDay } from '../web/shell/dates.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as stockReports from '../web/parts/inventory/reports.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import * as tillReports from '../web/parts/pos/reports.mjs';
import { packageDocument, booksOf, selfTransitions } from './pos-helper.mjs';

const TODAY = '2026-07-04';
const range = { from: addDays(TODAY, -13), to: TODAY };
const USER = { id: 'u-demo', name: 'Demo', roles: ['SuperAdmin'] };

async function build() {
  const store = new LocalStore(packageDocument('shop'), { user: USER, selfTransitions, timeZone: 'Asia/Manila', clock: () => new Date(`${TODAY}T04:00:00Z`) });
  const shop = await buildShop(store, { today: TODAY });
  return { store, shop };
}

test('The sample store has two weeks of sales, purchases and a count, and the books agree with every report', async () => {
  const { store, shop } = await build();
  const ctx = { now: new Date(`${TODAY}T04:00:00Z`), businessDate: TODAY, user: USER, id: () => crypto.randomUUID() };
  for (const post of [till.postDay, stock.postDay]) await submit(store, post, { date: TODAY }, ctx);

  assert.ok((await store.list('item')).length >= 60);
  const days = await tillReports.salesByDay(store, range);
  assert.equal(days.rows.length, 14);
  assert.ok(days.total.sales > 150);
  for (const date of eachDay(range.from, range.to)) assert.equal((await tillReports.dayReport(store, { date })).check, 0, date);

  const books = await booksOf(store);
  const [owed, owing, worth] = [await tillReports.receivables(store, { date: TODAY }), await stockReports.payables(store, { date: TODAY }), await stockReports.valuation(store)];
  assert.ok(owed.totals.total > 0 && owing.totals.total > 0 && worth.total > 0);
  assert.deepEqual([books[1120], books[2010], books[1210]], [owed.totals.total, -owing.totals.total, worth.total]);
  assert.equal(books[2210], -days.total.vat);
  assert.equal(books[2110], undefined);
  assert.ok(Math.abs(Object.values(books).reduce((sum, amount) => sum + amount, 0)) < 0.001);

  const check = await stockReports.checkStock(store);
  assert.ok(check.checked >= 60 && check.movements > 500);
  assert.deepEqual(check.rows, []);
  assert.equal((await store.list('stockCount', { state: 'Posted' })).length, 1);
  assert.equal((await store.list('sale', { state: 'Voided' })).length, 1);
  const open = (await store.list('shift', { state: 'Open' })).map(({ data }) => data);
  assert.deepEqual(open.map((shift) => [shift.Drawer, shift.BusinessDate]).sort(), [['Office', TODAY], ['Store', TODAY]]);
  assert.equal(open.find((shift) => shift.Drawer === 'Office').Cashier, shop.staff.Owner);
  assert.equal((await store.get(shop.shift)).data.BusinessDate, TODAY);
});

test('The same day always gives the same store', async () => {
  const data = async () => (await (await build()).store.list('saleLine')).map((entry) => [entry.id, entry.data.Description, entry.data.LineTotal]);
  const [first, second] = [await data(), await data()];
  assert.ok(first.length > 400);
  assert.deepEqual(first, second);
});

test('Today the sample store has a payment by GCash in an open shift, so Setup can show why it stays', async () => {
  const { store } = await build();
  const open = (await store.list('shift', { state: 'Open' })).map((shift) => shift.id);
  assert.equal(open.length, 2);
  const paid = (await store.list('payment', { where: { BusinessDate: TODAY } })).filter(({ data }) => open.includes(data.Shift));
  assert.ok(paid.length > 5, `${paid.length} payments today`);
  assert.ok(paid.some(({ data }) => data.MethodKind === 'EWallet'));
});
