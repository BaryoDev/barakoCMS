import test from 'node:test';
import assert from 'node:assert/strict';
import { create, transition } from '../web/parts/inventory/commands/common.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { checkStock, packHistory, packs, priceHistory, stockCard, valuation } from '../web/parts/inventory/reports.mjs';
import { POSTS_TO } from '../web/parts/inventory/posting.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { DAY, booksOf, openShop, refuses } from './pos-helper.mjs';

const WATER = { crate: { name: 'Water, case', unit: 'case', price: 260, cost: 216, opening: 9 }, bottle: { name: 'Water, bottle', unit: 'bottle', price: 12, cost: 9, opening: 2 } };

async function withPack({ goods = WATER, factor = 24, belowZero } = {}) {
  const shop = await openShop({ goods, belowZero });
  const { crate: item, bottle: holds } = shop.items;
  shop.pack = (await shop.as('owner').run(stock.addPack, { item, holds, factor })).id;
  shop.as('clerk');
  return shop;
}

const worth = async (shop) => (await valuation(shop.store)).total;

test('Opening two cases of 24 takes two cases off the shelf and adds 48 bottles, and the stock is worth the same', async () => {
  const shop = await withPack();
  const before = await worth(shop);
  const { packs: opened, pieces } = await shop.run(stock.openPack, { pack: shop.pack, packs: 2, staff: shop.staff['Stock clerk'], note: 'For the cooler' });
  assert.deepEqual([opened, pieces], [2, 48]);
  assert.deepEqual(await shop.onHand('crate'), { qty: 7, value: 1512, average: 216 });
  assert.deepEqual(await shop.onHand('bottle'), { qty: 50, value: 450, average: 9 });
  assert.equal(await worth(shop), before);
  assert.deepEqual((await packs(shop.store)).rows.map((row) => [row.name, row.qty, row.insideName, row.insideQty, row.factor]), [['Water, case', 7, 'Water, bottle', 50, 24]]);
  assert.deepEqual((await checkStock(shop.store)).rows, []);
});

test('Loose bottles go back into whole cases only, by the program and by the server', async () => {
  const shop = await withPack();
  await shop.run(stock.openPack, { pack: shop.pack, packs: 3 });
  await refuses(shop.run(stock.makePack, { pack: shop.pack, pieces: 30 }), /30 bottle does not fill whole packs. Water, case holds 24/);
  await refuses(shop.run(stock.openPack, { pack: shop.pack, packs: 0.5 }), /must be a whole number/);
  assert.equal((await shop.run(stock.makePack, { pack: shop.pack, pieces: 48 })).packs, 2);
  assert.deepEqual([(await shop.onHand('crate')).qty, (await shop.onHand('bottle')).qty], [8, 26]);

  const { steps } = await stock.openPack(shop.store, { pack: shop.pack, packs: 1 }, shop.ctx());
  const wrong = (change) => shop.store.batch(steps.map((step) => ({ ...step, data: { ...step.data, ...change(step) } })));
  await refuses(wrong((step) => (step.transition === 'Unpack' ? { MoveQty: 25 } : step.data?.Kind === 'ConvertIn' ? { StockQty: 25 } : {})), /What comes out must be what the packs just opened hold/);
  await refuses(wrong((step) => (step.transition === 'Issue' ? { MoveQty: 0.5 } : step.transition === 'Unpack' ? { MoveQty: 12 } : {})), /./);
  assert.deepEqual([(await shop.onHand('crate')).qty, (await shop.onHand('bottle')).qty], [8, 26]);
});

test('A case that is not there cannot be opened, also when selling below zero is allowed and two people open the last one at once', async () => {
  const shop = await withPack({ belowZero: 'Warn' });
  await refuses(shop.run(stock.openPack, { pack: shop.pack, packs: 10 }), /Water, case: 9 on hand, 10 needed/);
  const both = await Promise.all([1, 2].map(() => stock.openPack(shop.store, { pack: shop.pack, packs: 9 }, shop.ctx())));
  const answers = await Promise.allSettled(both.map(({ steps, key }) => shop.store.batch(steps, { key })));
  assert.deepEqual(answers.map((answer) => answer.status), ['fulfilled', 'rejected']);
  assert.match(answers[1].reason.message, /more than there is on hand/);
  assert.equal((await shop.onHand('crate')).qty, 0);
});

test('The value of an odd case is carried whole, bottles sold before the case was opened included, and the books stay right', async () => {
  const goods = { crate: { ...WATER.crate, cost: 100, opening: 3 }, bottle: { ...WATER.bottle, opening: 0 } };
  const shop = await withPack({ goods, factor: 7, belowZero: 'Warn' });
  await shop.as('cashier').sell([shop.line('bottle', 2)]);
  await shop.as('clerk').run(stock.openPack, { pack: shop.pack, packs: 1 });
  assert.deepEqual(await shop.onHand('bottle'), { qty: 5, value: 71.43, average: 14.286 });
  shop.as('owner');
  await shop.run(stock.postDay, { date: DAY });
  await shop.run(till.postDay, { date: DAY });
  shop.store.user = shop.user;
  assert.equal(await worth(shop), 271.43);
  assert.equal((await booksOf(shop.store))[POSTS_TO.inventory], 271.43);
});

test('Each opening has a number and is on the stock card of both items', async () => {
  const shop = await withPack();
  await shop.run(stock.openPack, { pack: shop.pack, packs: 1 });
  await shop.run(stock.makePack, { pack: shop.pack, packs: 1 });
  const { rows } = await packHistory(shop.store, { item: shop.items.bottle });
  assert.deepEqual(rows.map((row) => [row.number, row.way, row.packs, row.pieces, row.value]), [['PK-2026-00002', 'Make', 1, 24, 216], ['PK-2026-00001', 'Open', 1, 24, 216]]);
  const card = await stockCard(shop.store, { item: shop.items.bottle, location: shop.place });
  assert.deepEqual(card.rows.map((row) => [row.kind, row.number, row.in, row.out, row.balance]), [['Opening', '', 2, 0, 2], ['ConvertIn', 'PK-2026-00001', 24, 0, 26], ['ConvertOut', 'PK-2026-00002', 0, 24, 2]]);
});

test('A pack is set up once, holds another item, and only a manager sets it up', async () => {
  const shop = await withPack();
  const { crate, bottle } = shop.items;
  await refuses(shop.as('owner').run(stock.addPack, { item: crate, holds: bottle, factor: 12 }), /already set up as a pack/);
  await refuses(shop.run(stock.addPack, { item: bottle, holds: bottle, factor: 12 }), /cannot hold itself/);
  await refuses(shop.run(stock.addPack, { item: bottle, holds: crate, factor: 0 }), /more than zero/);
  await assert.rejects(shop.as('clerk').run(stock.addPack, { item: bottle, holds: crate, factor: 2 }), (error) => error.status === 403);
});

const priced = async (shop, input) => {
  const result = await shop.run(stock.setPrice, { item: shop.items.soap, ...input });
  await shop.store.update(result.update.id, result.update.data);
  return result;
};

test('A price is worked out from the cost and a mark-up to the centavo, and a typed price shows its true mark-up', async () => {
  const shop = await openShop({ goods: { soap: { price: 30, cost: 33.33 } } });
  shop.as('owner');
  assert.deepEqual(stock.workPrice(shop.store, { cost: 33.33, markup: 15 }), { cost: 33.33, price: 38.33, markup: 15 });
  assert.deepEqual(stock.workPrice(shop.store, { cost: 33.33, price: 40 }), { cost: 33.33, price: 40, markup: 20.01 });
  assert.deepEqual(stock.workPrice(shop.store, { cost: 0, price: 40 }), { cost: 0, price: 40, markup: null });
  const { price, markup } = await priced(shop, { markup: 15, staff: shop.staff.Owner });
  assert.deepEqual([price, markup], [38.33, 15]);
  await priced(shop, { cost: 32, price: 40, reason: 'New supplier' });
  const { Price, Cost, Name } = await shop.entry(shop.items.soap);
  assert.deepEqual([Price, Cost, Name], [40, 32, 'soap']);
  const { rows } = await priceHistory(shop.store, { item: shop.items.soap });
  assert.deepEqual(rows.map((row) => [row.priceBefore, row.price, row.costBefore, row.cost, row.markup, row.markupAsked, row.staff, row.reason]), [
    [38.33, 40, 33.33, 32, 25, null, '', 'New supplier'], [30, 38.33, 33.33, 33.33, 15, 15, 'Nena Bautista', ''],
  ]);
});

test('The price of a dozen comes from the cost of twelve, and a price needs exactly one of mark-up and price', async () => {
  const shop = await openShop({ goods: { soap: { price: 30, cost: 20, units: [{ name: 'dozen', factor: 12, price: 330 }] } } });
  shop.as('owner');
  const [dozen] = await shop.rows('itemUnit', { Item: shop.items.soap });
  const { price, update } = await priced(shop, { unit: dozen.id, markup: 25 });
  assert.deepEqual([price, update.id, (await shop.entry(dozen.id)).Price, (await shop.entry(shop.items.soap)).Price], [300, dozen.id, 300, 30]);
  await refuses(priced(shop, {}), /Give the mark-up or the price\./);
  await refuses(priced(shop, { markup: 10, price: 30 }), /not both/);
  await refuses(priced(shop, { cost: 0, markup: 10 }), /Write the cost first/);
  await refuses(shop.store.batch([create('itemPrice', shop.luck.id(), { Item: shop.items.soap, Cost: 0, MarkupAsked: 5, BusinessDate: DAY, At: '2026-01-01T00:00:00Z' })]), /Write the cost first/);
  await assert.rejects(shop.as('cashier').run(stock.setPrice, { item: shop.items.soap, price: 1 }), (error) => error.status === 403);
});

test('An opening cannot be made up without the packs that were taken', async () => {
  const shop = await withPack();
  shop.store.user = shop.user;
  const [level] = await shop.rows('stockLevel', { Item: shop.items.bottle });
  const [crate] = await shop.rows('stockLevel', { Item: shop.items.crate });
  await refuses(shop.store.batch([transition(level.id, 'Unpack', { MoveQty: 24, FromLevel: crate.id, Pack: shop.pack })]), /What comes out must be/);
});
