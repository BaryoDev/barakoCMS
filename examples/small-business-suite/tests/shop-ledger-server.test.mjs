// What customers owe, what is owed to suppliers and the stock on a running barakoCMS, read in short lists and from kept balances. Skipped unless a server is named:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_USER=admin SUITE_PASSWORD=... node --test tests/shop-ledger-server.test.mjs
// The server needs the shop package installed and the settings in package/dist/self-transitions.example.txt.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { setUpShop, submit } from '../web/demo/shop.mjs';
import { create, listAll } from '../web/parts/inventory/commands/common.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { layaways } from '../web/parts/pos/reports.mjs';
import { activity } from '../web/parts/shared/activity.mjs';
import { keepBalances } from '../web/parts/shared/keep-balances.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { plainCount, shown } from './plain-count.mjs';
import { packageDocument } from './pos-helper.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER ? false : 'SUITE_SERVER is not set', timeout: 600_000 };
const TYPES = ['sale', 'saleLine', 'payment', 'receipt', 'receiptLine', 'supplierPayment', 'stockMove'];

async function signedIn(options = {}) {
  const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: packageDocument('shop'), ...options });
  await store.login(SUITE_USER, SUITE_PASSWORD);
  return store;
}

test('On a real server every sum is what a plain count gives, in short lists, and once balances are kept', live, async () => {
  const store = await signedIn();
  const day = new Date().toISOString().slice(0, 10);
  const id = () => crypto.randomUUID();
  if ((await listAll(store, 'stockSetting')).length === 0) await setUpShop(store, { day, id, belowZero: 'Refuse' });
  const cashier = (await listAll(store, 'staff')).find((person) => person.UserId === store.user.id) ?? { id: id(), isNew: true };
  if (cashier.isNew) await store.batch([create('staff', cashier.id, { Name: 'Who runs the test', Position: 'Owner', UserId: store.user.id })]);
  const ctx = { now: new Date(), businessDate: day, user: store.user, id };
  const go = (command, input) => submit(store, command, input, ctx);
  ctx.shift = (await go(till.openShift, { drawer: `Test ${id().slice(0, 8)}`, cashier: cashier.id, openingCash: 0, businessDate: day })).id;
  const methods = await listAll(store, 'payMethod');
  const [cash, credit] = ['Cash', 'OnCredit'].map((kind) => methods.find((method) => method.Kind === kind).id);
  const item = (await go(stock.addItem, { code: `T-${id()}`, name: 'Cola', unit: 'piece', price: 10, cost: 6, opening: { qty: 500 } })).id;
  const customers = [id(), id()];
  await store.batch(customers.map((one, i) => create('customer', one, { LastName: `Sample ${i}`, CreditLimit: 5000 })));
  for (let i = 0; i < 24; i += 1) await go(till.sell, { customer: customers[i % 2], lines: [{ item, qty: 1 + (i % 3) }], payments: [{ method: credit }] });
  await go(till.collect, { customer: customers[0], method: cash, amount: 45 });
  await go(till.collect, { customer: customers[1], method: cash });
  const held = await go(till.startLayaway, { customer: customers[0], lines: [{ item, qty: 5 }], pickUpBy: addDays(day, 20), deposit: { method: cash, amount: 20 } });
  const supplier = (await go(stock.addSupplier, { name: `Supplier ${id()}` })).id;
  for (let i = 0; i < 14; i += 1) await go(stock.receiveDelivery, { supplier, lines: [{ item, qty: 2 + i, unitCost: 5.25 }] });
  await go(stock.paySupplier, { supplier, method: cash, amount: 100 });

  const entries = (await Promise.all(TYPES.map((type) => store.list(type)))).flat();
  const right = plainCount(entries, day);
  assert.ok(entries.length > 100 && right.owed[customers[0]] > 0 && right.owed[customers[1]] === undefined);
  const short = await signedIn({ listCap: 12 });
  await assert.rejects(short.list('payment'), (error) => error.cutOff === true);
  for (const one of [store, short]) {
    assert.deepEqual(await shown(one, ctx, day), right);
    assert.ok((await layaways(one)).rows.some((row) => row.id === held.id && row.paid === 20));
    assert.ok(Array.isArray((await activity(one, { from: day, to: day })).rows));
  }

  // The end of this month is a day still to come: what is dated until then is in the sums, and taken off again.
  const later = { ...ctx, businessDate: addDays(day, 32) };
  const kept = async () => (await store.list('keptBalance', { where: { Part: 0 } })).map(({ data }) => data.Of).sort();
  await keepBalances(store, later);
  const first = await kept();
  for (const what of ['receiptTotals', 'stock', 'tillAccounts']) assert.ok(first.includes(what), what);
  await keepBalances(store, later);
  assert.deepEqual(await kept(), first);
  for (const one of [store, short]) assert.deepEqual(await shown(one, ctx, day), right);
  assert.deepEqual((await shown(store, ctx, addDays(day, -1))).qty, plainCount(entries, addDays(day, -1)).qty);

  await go(till.sell, { customer: customers[1], lines: [{ item, qty: 4 }], payments: [{ method: credit }] });
  await go(stock.receiveDelivery, { supplier, lines: [{ item, qty: 1, unitCost: 7 }] });
  const after = plainCount((await Promise.all(TYPES.map((type) => store.list(type)))).flat(), day);
  assert.equal(after.owed[customers[1]], 4000);
  assert.deepEqual(await shown(store, ctx, day), after);
  await keepBalances(store, later);
  assert.ok((await kept()).length > first.length);
  assert.deepEqual(await shown(store, ctx, day), after);
});
