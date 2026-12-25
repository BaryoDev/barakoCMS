// What one customer owes is the same sum wherever it is said: the list of customers, their account at the till, the books, the statements and the credit limit.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as building from '../web/parts/construction/commands.mjs';
import { receivables as projectsOwe } from '../web/parts/construction/reports.mjs';
import * as hotel from '../web/parts/hotel/commands.mjs';
import { customerAccounts } from '../web/parts/hotel/reports.mjs';
import { customerCredit, receivables } from '../web/parts/pos/reports.mjs';
import { accountStatement, owedAccount, owedAccounts, usesPart } from '../web/parts/shared/owed.mjs';
import { signedProject } from './construction-helper.mjs';
import { DAY, openShop } from './pos-helper.mjs';

/** One customer with a stay, goods and a project, each partly on account, in a business that uses all three. */
async function customerOfAll() {
  const shop = await openShop({ packageName: 'full', goods: { rice: { price: 56, cost: 40, opening: 100 } } });
  shop.as('owner');
  const { project } = await signedProject({ store: shop.store, do: (command, input) => shop.run(command, input) });
  const customer = (await shop.store.get(project)).data.Customer;
  const { data } = await shop.store.get(customer);
  await shop.store.update(customer, { ...data, LastName: 'Lim', FirstName: 'Ana', Company: 'Lim Trading', CreditLimit: 5000 });
  await shop.run(building.billAdvance, { project });
  await shop.sell([shop.line('rice', 10)], { customer, payments: [shop.pay('Cash', 60), shop.pay('OnCredit', 500)] });
  const type = await shop.add('roomType', { Name: 'Standard', Use: 'Guest', Capacity: 2 });
  const room = await shop.add('room', { Code: '101', RoomType: type });
  await shop.add('roomRate', { RoomType: type, Name: 'Normal', RoomOnly: 1120, DefaultFor: type });
  const { booking } = await shop.run(hotel.book, { customer: { id: customer }, rooms: [{ room }], arrival: DAY, departure: '2026-07-07', adults: 1, checkInNow: true, source: 'WalkIn' });
  await shop.run(hotel.takePayment, { booking, method: shop.methods.OnCredit, amount: 1120 });
  return { shop, customer };
}

test('Every place that says what a customer owes says the same', async () => {
  const { shop, customer } = await customerOfAll();
  const ctx = shop.ctx();
  const parts = [(await customerAccounts(shop.store, {}, ctx)).totals.total, (await receivables(shop.store, {}, ctx)).totals.total, (await projectsOwe(shop.store, { date: DAY })).totals.owed];
  assert.deepEqual(parts, [1120, 500, 33600]);
  const { rows, totals, hidden } = await owedAccounts(shop.store, { date: DAY }, ctx);
  const [row] = rows.filter((one) => one.id === customer);
  const { account } = await owedAccount(shop.store, { id: customer, date: '9999-12-31' }, ctx);
  const statement = await accountStatement(shop.store, { id: customer, from: '2026-01-01', to: DAY }, ctx);
  assert.deepEqual([row.owed, account.owed, statement.closing, totals.owed, hidden], [35220, 35220, 35220, 35220, []]);
  // Only what is bought on account counts against the limit: 1,120.00 and 500.00 of 5,000.00.
  const credit = await customerCredit(shop.store, { customer });
  assert.deepEqual([row.limit, row.left, account.left, credit.owed, credit.left], [5000, 3380, 3380, 1620, 3380]);
  assert.deepEqual(statement.rows.map((one) => one.what).sort(), ['Advance billed', 'Goods, charged to account', 'Stay, charged to account']);
});

test('A guest of a company is found by the company and by their own name', async () => {
  const { shop, customer } = await customerOfAll();
  const nameless = await shop.add('customer', { LastName: 'Office', Company: 'Sample Elementary School' });
  const { rows } = await owedAccounts(shop.store, { date: DAY, all: true }, shop.ctx());
  const names = Object.fromEntries(rows.map((row) => [row.id, row.name]));
  assert.deepEqual([names[customer], names[nameless]], ['Lim Trading, Ana Lim', 'Sample Elementary School, Office']);
});

test('A business is asked only for the parts it uses', async () => {
  const { shop, customer } = await customerOfAll();
  const ctx = { ...shop.ctx(), tenant: { parts: ['pos', 'inventory'] } };
  assert.deepEqual(['hotel', 'pos', 'construction'].map((part) => usesPart(shop.store, ctx, part)), [false, true, false]);
  assert.equal((await owedAccounts(shop.store, { date: DAY }, ctx)).rows.find((row) => row.id === customer).owed, 500);
});
