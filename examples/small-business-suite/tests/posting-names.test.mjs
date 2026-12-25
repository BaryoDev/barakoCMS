// Whose account an entry of the books is written under: also for a payment of a sale of another day, and when a name is not found.
import test from 'node:test';
import assert from 'node:assert/strict';
import { submit } from '../web/demo/shop.mjs';
import * as books from '../web/parts/books/reports.mjs';
import { daysLeft, draftDay, postWholeDay } from '../web/parts/books/screens/posting.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as purchases from '../web/parts/inventory/reports.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { layaways, receivables } from '../web/parts/pos/reports.mjs';
import { salesOf } from '../web/parts/pos/screens/sale-data.mjs';
import { owedAccounts } from '../web/parts/shared/owed.mjs';
import { DAY, PEOPLE, openShop, refuses } from './pos-helper.mjs';

const [NEXT, LAST] = ['2026-07-07', '2026-07-08'];
const GOODS = { rice: { price: 30, cost: 20, opening: 100 } };

async function shopWith(...names) {
  const shop = await openShop({ goods: GOODS });
  const customers = [];
  for (const LastName of names) customers.push(await shop.add('customer', { LastName, CreditLimit: 5000 }));
  shop.as('cashier');
  return { shop, customers };
}
/** The owner posts a day, and then the cashier goes on. */
async function post(shop, date) {
  await shop.as('owner').run(postWholeDay, { date });
  shop.as('cashier');
}
function left(shop, store = shop.store) {
  shop.store.user = PEOPLE.owner;
  return daysLeft(store, { from: DAY, to: shop.day }, shop.ctx());
}
const journals = async (shop) => (await shop.rows('journal')).length;

/** What the books hold for each person on an account, in whole amounts. */
async function byPerson(shop, account) {
  const sums = {};
  const { rows } = await books.ledger(shop.store, { account, from: DAY, to: LAST });
  assert.ok(rows.length > 0);
  for (const { party, debit, credit } of rows) sums[party] = Math.round(((sums[party] ?? 0) + debit - credit) * 100) / 100;
  return sums;
}

/** The cashier counts the drawer, which has nothing over or short, and starts again on another day. */
async function nextDay(shop, date, cash = 1000) {
  await shop.run(till.closeShift, { counted: { cash } });
  shop.goTo(date);
  await shop.open();
}

/** The same store, in which these entries cannot be found. */
const without = (store, ...ids) => new Proxy(store, { get(target, name) {
  if (name === 'get') return async (id) => (ids.includes(id) ? null : target.get(id));
  if (name === 'list') return async (type, query) => { const rows = await target.list(type, query); const found = rows.filter(({ id }) => !ids.includes(id)); return Object.assign(found, { total: rows.total, capped: rows.capped }); };
  return typeof target[name] === 'function' ? target[name].bind(target) : target[name];
} });

test('A payment on a day without a sale is taken off the account of the person who paid', async () => {
  const { shop, customers: [eatery] } = await shopWith('Eatery 1', 'Eatery 2');
  await shop.sell([shop.line('rice', 1)], { customer: eatery, payments: [shop.pay('OnCredit')] });
  await post(shop, DAY);
  assert.deepEqual(await byPerson(shop, '1120'), { 'Eatery 1': 30 });
  await nextDay(shop, NEXT);
  await shop.run(till.collect, { customer: eatery, method: shop.methods.Cash });
  await post(shop, NEXT);
  assert.deepEqual(await byPerson(shop, '1120'), { 'Eatery 1': 0 });
  assert.deepEqual(await left(shop), []);
});

test('A layaway that is handed over later leaves the day of its deposit as it was posted', async () => {
  const { shop, customers: [eatery] } = await shopWith('Eatery 1');
  const { id } = await shop.run(till.startLayaway, { customer: eatery, lines: [shop.line('rice', 2)], deposit: shop.pay('Cash', 20) });
  await post(shop, DAY);
  await nextDay(shop, NEXT, 1020);
  await shop.run(till.addLayawayDeposit, { sale: id, ...shop.pay('Cash', 10) });
  await post(shop, NEXT);
  await nextDay(shop, LAST, 1010);
  await shop.run(till.releaseLayaway, { sale: id, payments: shop.cash() });
  assert.deepEqual((await left(shop)).map((row) => row.date), [LAST]);
  await post(shop, LAST);
  const deposits = (await shop.rows('journal')).flatMap((entry) => entry.Lines).filter((line) => line.Party);
  assert.ok(deposits.length >= 3);
  assert.deepEqual([...new Set(deposits.map((line) => line.Party))], ['Eatery 1']);
  assert.equal(deposits.reduce((sum, line) => sum + line.Debit - line.Credit, 0), 0);
});

test('A name that is not found stops the day, is said on the screen and changes nothing in the books', async () => {
  const { shop, customers: [eatery] } = await shopWith('Eatery 1');
  await shop.sell([shop.line('rice', 1)], { customer: eatery, payments: [shop.pay('OnCredit')] });
  const { id: supplier } = await shop.as('owner').run(stock.addSupplier, { name: 'Sample Mill' });
  await shop.run(stock.receiveDelivery, { supplier, lines: [shop.line('rice', 5, { unitCost: 20 })] });

  for (const [lost, part, words] of [[eatery, 'Till', /Name not found: the customer of S-/], [supplier, 'Stock', /Name not found: the supplier of a delivery/]]) {
    const store = without(shop.store, lost);
    const problems = (await draftDay(store, DAY, shop.ctx())).filter((entry) => entry.problem);
    assert.deepEqual(problems.map((entry) => entry.title), [part]);
    assert.match(problems[0].problem, words);
    assert.ok((await left(shop, store))[0].parts.includes(`${part} (name not found)`));
    await refuses(submit(store, postWholeDay, { date: DAY }, shop.ctx()), words);
  }
  assert.equal(await journals(shop), 0);
  await post(shop, DAY);
  assert.ok(await journals(shop) > 0);
  const held = await journals(shop);
  await refuses(submit(without(shop.store, eatery), postWholeDay, { date: DAY }, shop.ctx()), /Name not found/);
  assert.equal(await journals(shop), held);
});

test('A day an earlier edition posted without the name is not brought up again, and what comes to it later has the name', async () => {
  const { shop, customers: [eatery] } = await shopWith('Eatery 1');
  await shop.sell([shop.line('rice', 1)], { customer: eatery, payments: [shop.pay('OnCredit')] });
  const asBefore = async (store, input, ctx) => {
    const made = await till.postDay(store, input, ctx);
    const named = made.steps.find((step) => step.contentType === 'journal').data.Lines.filter((line) => line.Party);
    assert.equal(named.length, 1);
    named[0].Party = 'Customer';
    return made;
  };
  await shop.as('owner').run(stock.postDay, { date: DAY });
  await shop.run(asBefore, { date: DAY });
  assert.deepEqual(await byPerson(shop, '1120'), { Customer: 30 });
  assert.deepEqual(await left(shop), []);
  assert.deepEqual(await left(shop, without(shop.store, eatery)), []);
  assert.equal((await shop.run(till.postDay, { date: DAY })).posted, false);
  shop.as('cashier');
  await shop.sell([shop.line('rice', 2)], { customer: eatery, payments: [shop.pay('OnCredit')] });
  await post(shop, DAY);
  assert.deepEqual(await byPerson(shop, '1120'), { Customer: 0, 'Eatery 1': 90 });
});

test('Lists say that a name was not found, and never leave it out', async () => {
  const { shop, customers: [eatery] } = await shopWith('Eatery 1');
  await shop.sell([shop.line('rice', 1)], { customer: eatery, payments: [shop.pay('OnCredit')] });
  await shop.run(till.startLayaway, { customer: eatery, lines: [shop.line('rice', 2)] });
  const { id: supplier } = await shop.as('owner').run(stock.addSupplier, { name: 'Sample Mill' });
  await shop.run(stock.receiveDelivery, { supplier, lines: [shop.line('rice', 5, { unitCost: 20 })] });
  const names = async (store) => {
    const ctx = shop.ctx();
    const lists = [
      (await receivables(store, {}, ctx)).rows.map((row) => row.name), (await layaways(store)).rows.map((row) => row.name), (await owedAccounts(store, { date: DAY }, ctx)).rows.map((row) => row.name),
      (await salesOf(store, { from: DAY, to: DAY })).rows.filter((row) => row.Kind === 'Sale').map((row) => row.customer), (await purchases.payables(store, {}, ctx)).rows.map((row) => row.name),
    ];
    for (const list of lists) assert.equal(list.length, 1);
    return lists.flat();
  };
  assert.deepEqual(await names(shop.store), ['Eatery 1', 'Eatery 1', 'Eatery 1', 'Eatery 1', 'Sample Mill']);
  assert.deepEqual(await names(without(shop.store, eatery, supplier)), Array(5).fill('Name not found'));
});
