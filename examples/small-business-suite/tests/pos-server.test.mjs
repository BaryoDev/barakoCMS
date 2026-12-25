// The same rules on a running barakoCMS, with many tills at once. Skipped unless a server is named:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_USER=admin SUITE_PASSWORD=... node --test tests/pos-server.test.mjs
// The server needs the shop package installed and the settings in package/dist/self-transitions.example.txt.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { setUpShop, submit } from '../web/demo/shop.mjs';
import { create, listAll } from '../web/parts/inventory/commands/common.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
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
  // One person has one open shift a day, so the tests that follow use the one the first opened.
  const [open] = await store.list('shift', { state: 'Open', where: { Cashier: cashier.id, BusinessDate: day } });
  ctx.shift = open?.id ?? (await submit(store, till.openShift, { drawer: `Test ${id().slice(0, 8)}`, cashier: cashier.id, openingCash: 0, businessDate: day }, ctx)).id;
  const cash = (await listAll(store, 'payMethod')).find((method) => method.Kind === 'Cash').id;
  const goods = async (qty) => (await submit(store, stock.addItem, { code: `T-${id()}`, name: 'Last piece', unit: 'piece', price: 10, cost: 6, opening: { qty } }, ctx)).id;
  return { store, ctx, cash, goods };
}

/** A till that got no answer sends the same work again under the same key, as the screens do, so a slow server is no reason not to know. */
async function answerTo(store, { steps, key }, tries = 8) {
  const status = await store.batch(steps, { key }).then(() => 200, (error) => error.status);
  return status === 0 && tries > 1 ? answerTo(store, { steps, key }, tries - 1) : status;
}

/** Everyone sends at once. The number that got through, and the statuses of the others. */
async function together(store, built) {
  const answers = await Promise.all(built.map((work) => answerTo(store, work)));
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
  await store.batch([{ op: 'create', contentType: 'customer', id: customer, data: { LastName: 'Digal', CreditLimit: 1000 } }]);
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
  const { through, others } = await together(store, built);
  assert.equal(through, 1);
  assert.ok(others.length > 0 && others.every((status) => [409, 422].includes(status)), `answers were ${others}`);
  await assert.rejects(sell(await goods(5)), /over the credit limit/);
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
