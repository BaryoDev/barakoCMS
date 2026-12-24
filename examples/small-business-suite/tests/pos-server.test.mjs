// The same rules on a running barakoCMS, with many tills at once. Skipped unless a server is named:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_USER=admin SUITE_PASSWORD=... node --test tests/pos-server.test.mjs
// The server needs the shop package installed and the settings in package/dist/self-transitions.example.txt.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { prepareServer } from '../tools/compare-with-server.mjs';
import { setUpShop, submit } from '../web/demo/shop.mjs';
import { create, listAll, transition } from '../web/parts/inventory/commands/common.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { packageDocument } from './pos-helper.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER ? false : 'SUITE_SERVER is not set' };
const TILLS = 40;

async function start() {
  const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: packageDocument('shop') });
  await store.login(SUITE_USER, SUITE_PASSWORD);
  const day = new Date().toISOString().slice(0, 10);
  const id = () => crypto.randomUUID();
  if ((await listAll(store, 'stockSetting')).length === 0) await setUpShop(store, { day, id, belowZero: 'Refuse' });
  const [settings] = await store.list('stockSetting');
  if (settings.data.BelowZero !== 'Refuse') await store.update(settings.id, { ...settings.data, BelowZero: 'Refuse' });
  const mine = async () => (await listAll(store, 'staff')).find((person) => person.UserId === store.user.id);
  if (!await mine()) await store.batch([create('staff', id(), { Name: 'Who runs the test', Position: 'Owner', UserId: store.user.id })]);
  const cashier = await mine();
  const ctx = { now: new Date(), businessDate: day, user: store.user, id };
  ctx.shift = (await submit(store, till.openShift, { drawer: `Test ${id().slice(0, 8)}`, cashier: cashier.id, openingCash: 0, businessDate: day }, ctx)).id;
  const cash = (await listAll(store, 'payMethod')).find((method) => method.Kind === 'Cash').id;
  const goods = async (qty) => (await submit(store, stock.addItem, { code: `T-${id()}`, name: 'Last piece', unit: 'piece', price: 10, cost: 6, opening: { qty } }, ctx)).id;
  return { store, ctx, cash, goods };
}

/** Everyone sends at once. The number that got through, and the statuses of the others. */
async function together(store, built) {
  const answers = await Promise.all(built.map(({ steps, key }) => store.batch(steps, { key }).then(() => 200, (error) => error.status)));
  assert.equal(answers.length, built.length);
  return { through: answers.filter((status) => status === 200).length, others: [...new Set(answers.filter((status) => status !== 200))] };
}

test('Forty tills sell the last piece at the same moment, and exactly one sale is kept', live, async () => {
  const { store, ctx, cash, goods } = await start();
  const item = await goods(1);
  const built = await Promise.all(Array.from({ length: TILLS }, () => till.sell(store, { lines: [{ item, qty: 1 }], payments: [{ method: cash }] }, ctx)));
  const { through, others } = await together(store, built);
  assert.equal(through, 1);
  assert.ok(others.every((status) => [409, 422].includes(status)), `answers were ${others}`);
  assert.equal((await store.list('saleLine', { where: { Item: item } })).length, 1);
  assert.equal((await store.list('stockLevel', { where: { Item: item } }))[0].data.Balance, 0);
});

test('The same money is collected once, however many tills send it', live, async () => {
  const { store, ctx, cash, goods } = await start();
  const customer = ctx.id();
  await store.batch([{ op: 'create', contentType: 'customer', id: customer, data: { LastName: 'Digal' } }]);
  const credit = (await listAll(store, 'payMethod')).find((method) => method.Kind === 'OnCredit').id;
  await submit(store, till.sell, { customer, lines: [{ item: await goods(5), qty: 5 }], payments: [{ method: credit }] }, ctx);
  const built = await Promise.all(Array.from({ length: 10 }, () => till.collect(store, { customer, method: cash }, ctx)));
  assert.equal((await together(store, built)).through, 1);
  await assert.rejects(till.collect(store, { customer, method: cash }, ctx), /Nothing is owed/);
});

test('One supplier bill is paid once, however many desks pay it', live, async () => {
  const { store, ctx, cash, goods } = await start();
  const supplier = (await submit(store, stock.addSupplier, { name: `Supplier ${ctx.id()}` }, ctx)).id;
  await submit(store, stock.receiveDelivery, { supplier, lines: [{ item: await goods(1), qty: 10, unitCost: 6 }] }, ctx);
  const built = await Promise.all(Array.from({ length: 10 }, () => stock.paySupplier(store, { supplier, method: cash, amount: 60 }, ctx)));
  assert.deepEqual(await together(store, built), { through: 1, others: [409] });
  await assert.rejects(stock.paySupplier(store, { supplier, method: cash, amount: 60 }, ctx), /is owed/);
});

test('Sales on account at the same moment cannot pass the credit limit together', live, async () => {
  const { store, ctx, goods } = await start();
  const customer = ctx.id();
  await store.batch([{ op: 'create', contentType: 'customer', id: customer, data: { LastName: 'Digal', CreditLimit: 60 } }]);
  const credit = (await listAll(store, 'payMethod')).find((method) => method.Kind === 'OnCredit').id;
  const items = await Promise.all(Array.from({ length: 10 }, () => goods(5)));
  const sell = (item) => till.sell(store, { customer, lines: [{ item, qty: 5 }], payments: [{ method: credit }] }, ctx);
  const built = await Promise.all(items.map(sell));
  assert.deepEqual(await together(store, built), { through: 1, others: [409] });
  await assert.rejects(sell(items[0]), /over the credit limit/);
});

test('The last case is opened once, however many try, and only into what it holds', live, async () => {
  const { store, ctx, goods } = await start();
  const [item, holds] = [await goods(1), await goods(2)];
  const pack = (await submit(store, stock.addPack, { item, holds, factor: 24 }, ctx)).id;
  const built = await Promise.all(Array.from({ length: 10 }, () => stock.openPack(store, { pack, packs: 1 }, ctx)));
  const wrong = built[0].steps.map((step) => ({ ...step, data: { ...step.data, ...(step.transition === 'Unpack' && { MoveQty: 25 }), ...(step.data?.Kind === 'ConvertIn' && { StockQty: 25 }) } }));
  await assert.rejects(store.batch(wrong), /What comes out must be what the packs just opened hold/);
  assert.equal((await together(store, built)).through, 1);
  await submit(store, stock.makePack, { pack, pieces: 24 }, ctx);
  await submit(store, stock.openPack, { pack, packs: 1 }, ctx);
  const have = async (id) => (await store.list('stockLevel', { where: { Item: id } }))[0].data;
  assert.deepEqual([(await have(item)).Balance, (await have(holds)).Balance, (await have(holds)).Value], [0, 26, 18]);
  assert.equal((await listAll(store, 'stockConversion', { where: { Pack: pack } })).length, 3);
});

test('A price from a mark-up is the same on the server as in the program', live, async () => {
  const { store, ctx, goods } = await start();
  const item = await goods(1);
  const { id, price, markup, update } = await submit(store, stock.setPrice, { item, cost: 33.33, markup: 15 }, ctx);
  await store.update(update.id, update.data);
  const { Price, Markup } = (await store.get(id)).data;
  assert.deepEqual([price, markup, (await store.get(item)).data.Price], [38.33, 15, 38.33]);
  assert.deepEqual([Price, Markup], [38.33, 15]);
});

test('A payment to a supplier is voided by the owner or a supervisor, their own too, and by nobody else or later', live, async () => {
  const { ctx, cash, store: admin } = await start();
  const people = await prepareServer({ baseUrl: SUITE_SERVER, username: SUITE_USER, password: SUITE_PASSWORD, packageDocument: packageDocument('shop'), roles: ['Owner', 'Supervisor', 'Bookkeeper', 'Stock clerk', 'Cashier'] });
  const { Owner: owner, Supervisor: supervisor, Bookkeeper: bookkeeper } = people;
  const { id: supplier } = await submit(owner, stock.addSupplier, { name: `Supplier ${ctx.id()}` }, ctx);
  const pay = async (store, more = {}) => (await submit(store, stock.paySupplier, { supplier, method: cash, amount: 100, advance: true, ...more }, { ...ctx, ...more.ctx })).id;
  const undo = (store, payment, data = { VoidReason: 'Wrong supplier' }) => store.batch([transition(payment, 'Void', data)]);
  const byBookkeeper = await pay(bookkeeper);
  for (const role of ['Bookkeeper', 'Stock clerk', 'Cashier']) for (const payment of [byBookkeeper, await pay(owner)]) await assert.rejects(undo(people[role], payment), { status: 403 });

  await assert.rejects(undo(owner, byBookkeeper, {}), { status: 400 });
  await undo(owner, byBookkeeper);
  for (const store of [owner, supervisor]) {
    const own = await pay(store);
    await undo(store, own);
    const { data, state } = await store.get(own);
    assert.deepEqual([state, data.VoidReason, data.Amount], ['Voided', 'Wrong supplier', 100]);
    const answer = await fetch(`${SUITE_SERVER}/api/contents/${own}/history`, { headers: { authorization: `Bearer ${store.session.token}` } });
    const { items } = await answer.json();
    const undone = items.filter((change) => change.data?.VoidReason === 'Wrong supplier');
    assert.equal(undone.length, 1);
    assert.equal(undone[0].lastModifiedBy, store.user.id);
  }

  const [fromDrawer, today] = [await pay(owner, { fromDrawer: true }), await pay(owner)];
  const earlier = await pay(owner, { ctx: { businessDate: addDays(ctx.businessDate, -30) } });
  await assert.rejects(undo(owner, earlier), /That day is finished/);
  await submit(admin, till.closeShift, { counted: { cash: 0 }, note: 'Test' }, ctx);
  await assert.rejects(undo(owner, fromDrawer), /The shift that paid this is closed/);
  await undo(owner, today);
});
