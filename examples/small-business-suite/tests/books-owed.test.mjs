// What customers owe the whole business, put together from the hotel, the till and the projects, and one payment for all of it.
import test from 'node:test';
import assert from 'node:assert/strict';
import { run } from '../web/engine/run.mjs';
import { accountStatement, collectOwed, owedAccount, owedAccounts } from '../web/parts/books/screens/owed.mjs';
import * as building from '../web/parts/construction/commands.mjs';
import { receivables as projectsOwe } from '../web/parts/construction/reports.mjs';
import { customerAccounts } from '../web/parts/hotel/reports.mjs';
import { receivables } from '../web/parts/pos/reports.mjs';
import { signedProject } from './construction-helper.mjs';
import { Hotel, day } from './hotel-helper.mjs';
import { openShop } from './pos-helper.mjs';

const refused = (work, message) => assert.rejects(work, (error) => { assert.equal(error.name, 'CommandError', error.stack); assert.match(error.message, message); return true; });

test('A hotel guest with two stays on account: ages, a part payment on the stay that is chosen, and the statement', async () => {
  const hotel = await Hotel.open();
  const customer = crypto.randomUUID();
  await hotel.store.batch([{ op: 'create', contentType: 'customer', id: customer, data: { LastName: 'Dela Cruz', FirstName: 'Ben', Phone: '0917', CreditLimit: 50000 } }], { key: crypto.randomUUID() });
  const stays = [];
  for (const [index, room] of ['101', '102'].entries()) {
    if (index > 0) await hotel.nextDay(1);
    stays.push(await hotel.book({ customer: { id: customer }, rooms: [room], from: index }));
    await hotel.pay(stays[index], 1120, { method: hotel.ids.OnCredit });
  }
  const { rows, totals, hidden } = await owedAccounts(hotel.store, { date: day(40) }, hotel.ctx);
  const { totals: expected } = await customerAccounts(hotel.store, { date: day(40) }, hotel.ctx);
  assert.deepEqual([totals.owed, totals.days30, totals.notDue, hidden], [expected.total, expected.days30, expected.notDue, []]);
  assert.equal(totals.owed, 2240);
  const [owing] = rows.filter((row) => row.owed > 0);
  assert.deepEqual([owing.name, owing.phone, owing.items.length], ['Ben Dela Cruz', '0917', 2]);
  const pay = (input) => run(hotel.store, collectOwed, { customer, method: hotel.ids.Cash, ...input }, hotel.ctx);
  const { result } = await pay({ amount: '500', tendered: '1000', only: [`hotel-${stays[1]}`] });
  assert.deepEqual([result.change, result.left], [500, 1740]);
  const { account } = await owedAccount(hotel.store, { id: customer, date: day(1) }, hotel.ctx);
  assert.deepEqual(account.items.map((item) => [item.id, item.owed.toNumber()]), [[stays[0], 1120], [stays[1], 620]]);
  await refused(pay({ amount: '0' }), /above zero/);
  await refused(pay({ amount: '1740.01' }), /Only 1740.00 is owed/);
  const statement = await accountStatement(hotel.store, { id: customer, from: day(1), to: day(1) }, hotel.ctx);
  assert.deepEqual([statement.opening, statement.closing], [1120, 1740]);
  assert.deepEqual(statement.rows.map((row) => [row.what, row.charge, row.payment, row.balance]), [['Stay, charged to account', 1120, null, 2240], ['Received on account', null, 500, 1740]]);
});

test('One client who bought at the till and has a project pays both at once, and the drawer takes only its own part', async () => {
  const shop = await openShop({ packageName: 'full', goods: { rice: { price: 56, cost: 40, opening: 100 } } });
  shop.as('owner');
  const business = { store: shop.store, do: (command, input) => shop.run(command, input) };
  const { project } = await signedProject(business);
  const customer = (await shop.store.get(project)).data.Customer;
  await shop.store.update(customer, { ...(await shop.store.get(customer)).data, CreditLimit: 5000 });
  await shop.sell([shop.line('rice', 10)], { customer, payments: [shop.pay('Cash', 60), shop.pay('OnCredit', 500)] });
  await shop.run(building.billAdvance, { project });
  const ctx = shop.ctx();
  const [till, works] = [await receivables(shop.store, {}, ctx), await projectsOwe(shop.store, { date: shop.day })];
  const { rows, totals } = await owedAccounts(shop.store, { date: shop.day }, ctx);
  assert.deepEqual([till.totals.total, works.totals.owed, totals.owed], [500, 33600, 34100]);
  const account = rows.find((row) => row.id === customer);
  assert.deepEqual(account.items.map((item) => item.part).sort(), ['construction', 'pos']);
  assert.deepEqual([account.charged, account.paid], [34160, 60]);
  const { amount, left } = await shop.run(collectOwed, { customer, method: shop.methods.Cheque, amount: '34000', chequeNumber: '778812', bank: 'Sample Bank' });
  assert.deepEqual([amount, left], [34000, 100]);
  const payments = (await shop.rows('payment', { Kind: 'Payment', MethodKind: 'Cheque' })).map((row) => row.Amount);
  const [entry] = (await shop.rows('projectEntry', { Kind: 'Collection' }));
  assert.equal(payments.length, 1);
  assert.equal(payments[0] + entry.Collected, 34000);
  assert.deepEqual([entry.MethodKind, entry.Reference], ['Cheque', '778812']);
  const statement = await accountStatement(shop.store, { id: customer, from: '2026-01-01', to: shop.day }, shop.ctx());
  assert.deepEqual([statement.rows.length, statement.closing], [4, 100]);
  shop.shift = null;
  await refused(shop.run(collectOwed, { customer, method: shop.methods.Cash, amount: '100' }), /shift/i);
});
