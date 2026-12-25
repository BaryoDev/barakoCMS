// What the cost of an item means, next to a price, next to another cost and as the value of stock. Every figure of the tables is worked out by hand.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as stock from '../web/parts/inventory/commands.mjs';
import { countReport, reorder } from '../web/parts/inventory/reports.mjs';
import { costsToCompare, costsWithoutVat } from '../web/parts/inventory/item-costs.mjs';
import { newCosts } from '../web/parts/inventory/screens/new-costs.mjs';
import { firstGoods, readFirstGoods } from '../web/parts/inventory/screens/first-goods.mjs';
import * as data from '../web/parts/inventory/screens/data.mjs';
import { profitOf } from '../web/parts/hotel/screens/item-price.mjs';
import { itemForm } from '../web/parts/hotel/screens/setup-item-form.mjs';
import { profitByItem } from '../web/parts/pos/reports.mjs';
import { earnings, vatInCost } from '../web/parts/shared/item-cost.mjs';
import { DAY, PEOPLE, openShop } from './pos-helper.mjs';

/**
 * One pump, sold at 1,200.00.
 *   A  registered, the supplier charges VAT     bill 960.00 + 115.20 VAT = 1,075.20. Price without VAT 1,200.00 / 1.12 = 1,071.43. 1,071.43 - 960.00 = 111.43
 *   B  registered, the supplier charges none    bill 1,000.00.               1,071.43 - 1,000.00 = 71.43
 *   C  not registered, the supplier charges VAT bill 1,075.20, not claimed.  1,200.00 - 1,075.20 = 124.80
 *   D  not registered, the supplier charges none                             1,200.00 - 1,000.00 = 200.00
 *   E  registered, an item exempt from VAT      no VAT on either side.       1,200.00 - 1,000.00 = 200.00
 */
const KINDS = [
  { name: 'A', vat: true, chargesVat: true, cost: 1075.2, worth: 960, earns: 111.43 },
  { name: 'B', vat: true, chargesVat: false, cost: 1000, worth: 1000, earns: 71.43 },
  { name: 'C', vat: false, chargesVat: true, cost: 1075.2, worth: 1075.2, earns: 124.8 },
  { name: 'D', vat: false, chargesVat: false, cost: 1000, worth: 1000, earns: 200 },
  { name: 'E', vat: true, chargesVat: true, exempt: true, cost: 1000, worth: 1000, earns: 200 },
];

const LISTS = ['itemTerms', 'itemUnit', 'taxSetting'];
const listsOf = async (shop) => Object.fromEntries(await Promise.all(LISTS.map(async (type) => [type, await shop.rows(type)])));
const itemOf = async (shop, key) => ({ ...(await shop.entry(shop.items[key])), id: shop.items[key] });

async function openWith({ vat, exempt, cost, price = 1200, service, chargesVat = true }) {
  const shop = await openShop({ vat, goods: { pump: { price, cost, exempt, service } } });
  shop.supplier = await shop.add('supplier', { Name: 'Island Pumps', TermsDays: 0, ChargesVat: chargesVat });
  return shop;
}
const receive = (shop, unitCost, more = {}) => shop.as('clerk').run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('pump', 1, unitCost === undefined ? {} : { unitCost })], ...more });
const shownProfit = async (shop) => Number(profitOf(await itemOf(shop, 'pump'), await listsOf(shop), await costsWithoutVat(shop.store)).amount);

async function adviceOf(shop, id) {
  const receipt = (await data.readReceipts(shop.store)).rows.find((row) => row.id === id);
  return newCosts(receipt, await costsToCompare(shop.store, receipt));
}

for (const kind of KINDS) {
  test(`What an item earns is the same on the item, in the value of stock and in the sales report, business and supplier ${kind.name}`, async () => {
    const shop = await openWith(kind);
    const { id } = await receive(shop, kind.cost);
    assert.equal((await shop.onHand('pump')).value, kind.worth);
    assert.equal(await shownProfit(shop), kind.earns);
    assert.deepEqual(await adviceOf(shop, id), [], 'it came at the cost on the item');
    await shop.as('cashier').sell([shop.line('pump', 1)]);
    const { rows } = await profitByItem(shop.store, { from: DAY, to: DAY });
    assert.equal(rows.length, 1);
    assert.equal(rows[0].profit, kind.earns);
  });
}

test('An item without stock earns on the item what the sales report says too, with its cost taken whole', async () => {
  const shop = await openWith({ vat: true, cost: 100, price: 336, service: true });
  // 336.00 / 1.12 = 300.00, less 100.00.
  assert.equal(await shownProfit(shop), 200);
  await shop.sell([shop.line('pump', 1)]);
  const { rows } = await profitByItem(shop.store, { from: DAY, to: DAY });
  assert.equal(rows.length, 1);
  assert.deepEqual([rows[0].cost, rows[0].profit], [100, 200]);
});

test('A price without VAT is not made smaller, and the VAT in the cost is still taken out', () => {
  const tax = { VatRegistered: true, PricesIncludeVat: false, VatRate: 0.12 };
  assert.equal(earnings({ cost: 112, price: 150, vat: 'Vatable' }, tax).amount.toNumber(), 50);
  assert.equal(vatInCost(tax, 'ZeroRated'), 0);
});

/**
 * The cost on the item is 1,064.00 with VAT and the price 1,324.04, a mark-up of 24.44%.
 *   950.00 and VAT is added: 950.00 x 1.12 = 1,064.00, the same.
 *   950.00 with VAT in it: lower. 950.00 x 1.2444 = 1,182.18.
 *   1,000.00 and VAT is added: 1,120.00, higher. 1,120.00 x 1.2444 = 1,393.73.
 */
const PAPERS = [
  { says: '950.00 and VAT', unitCost: 950, includesVat: false, advice: [] },
  { says: '1,064.00 with VAT', unitCost: 1064, includesVat: true, advice: [] },
  { says: '950.00 with VAT', unitCost: 950, includesVat: true, advice: [[950, 1182.18]] },
  { says: '1,000.00 and VAT', unitCost: 1000, includesVat: false, advice: [[1120, 1393.73]] },
];
for (const paper of PAPERS) {
  test(`A delivery is compared with the cost on the item with the VAT in both, for a paper that says ${paper.says}`, async () => {
    const shop = await openWith({ vat: true, cost: 1064, price: 1324.04 });
    const { id } = await receive(shop, paper.unitCost, { includesVat: paper.includesVat });
    assert.deepEqual((await adviceOf(shop, id)).map((row) => [row.cost, Number(row.otherPrice)]), paper.advice);
  });
}

test('A supplier without VAT is compared by what the goods really cost', async () => {
  const shop = await openWith({ vat: true, cost: 1064, price: 1324.04 });
  await receive(shop, 1064);
  shop.supplier = await shop.add('supplier', { Name: 'Backyard Pumps', TermsDays: 0, ChargesVat: false });
  // 950.00 without VAT is what 1,064.00 with VAT really costs: 1,324.04 / 1.12 = 1,182.18, less 950.00 = 232.18, before and after.
  const same = await receive(shop, 950);
  assert.deepEqual(await adviceOf(shop, same.id), []);
  assert.equal(await shownProfit(shop), 232.18);
  // 1,000.00 without VAT is as 1,120.00 with VAT, so it went up: 1,120.00 x 1.2444 = 1,393.73.
  const dearer = await receive(shop, 1000);
  const [row, ...more] = await adviceOf(shop, dearer.id);
  assert.equal(more.length, 0);
  assert.deepEqual([row.cost, row.isMixed, Number(row.otherPrice)], [1000, true, 1393.73]);
  // Once the new cost is on the item it has no VAT in it: 1,393.73 / 1.12 = 1,244.40, less 1,000.00.
  const { update } = await shop.as('owner').run(stock.setPrice, { item: shop.items.pump, cost: 1000, price: 1393.73 });
  await shop.store.update(update.id, update.data);
  assert.equal(await shownProfit(shop), 244.4);
  assert.deepEqual(await adviceOf(shop, dearer.id), []);
});

test('A cost nobody typed is written on a delivery the way its paper writes it', async () => {
  const shop = await openWith({ vat: true, cost: 1064 });
  const { id: order } = await shop.as('owner').run(stock.createOrder, { supplier: shop.supplier, location: shop.place, lines: [shop.line('pump', 2)], approvedBy: shop.staff.Owner });
  const [line] = await shop.rows('purchaseLine', { Order: order });
  assert.equal(line.UnitCost, 1064, 'an order is written with the VAT in it');
  await receive(shop, undefined, { includesVat: false });
  await receive(shop, undefined, { order, includesVat: false, lines: [{ orderLine: line.id, qty: 1 }] });
  await receive(shop, undefined, { order, includesVat: true, lines: [{ orderLine: line.id, qty: 1 }] });
  const lines = await shop.rows('receiptLine');
  assert.equal(lines.length, 3);
  assert.deepEqual(lines.map((row) => [row.UnitCost, row.NetCost, row.LineTotal]).sort((a, b) => a[0] - b[0]), [[950, 950, 1064], [950, 950, 1064], [1064, 950, 1064]]);
  assert.equal((await shop.onHand('pump')).average, 950);
});

test('The stock list and the list of what to buy each say their own cost of the same goods', async () => {
  const shop = await openShop({ goods: { pump: { price: 1200, cost: 1064, reorder: 5 } } });
  shop.supplier = await shop.add('supplier', { Name: 'Island Pumps', TermsDays: 0, ChargesVat: true });
  await receive(shop, 1000, { includesVat: false });
  shop.store.user = PEOPLE.owner;
  const { rows } = await reorder(shop.store);
  assert.equal(rows.length, 1);
  assert.equal(rows[0].lastCost, 1120, 'an order is written with VAT');
  const { rows: [some] } = await data.readStock(shop.store, {});
  assert.deepEqual([some.cost, some.value], [1000, 1000]);
  await shop.as('cashier').sell([shop.line('pump', 1)]);
  shop.store.user = PEOPLE.owner;
  const { rows: [none] } = await data.readStock(shop.store, {});
  assert.deepEqual([none.here, none.cost], [0, 1000], 'the average stays when none are left, and is not mixed with the cost on the item');
});

test('The mark-up stays what the server works out, the price over the cost as both are written', async () => {
  const shop = await openWith({ vat: true, cost: 1064, price: 1324.04 });
  assert.equal(Number(itemForm(await itemOf(shop, 'pump'), await listsOf(shop)).markup), 24.44);
  const { markup } = await shop.as('owner').run(stock.setPrice, { item: shop.items.pump, cost: 1064, price: 1324.04 });
  assert.equal(Number(markup), 24.44);
});

test('The first goods of a place are named with their cost when they come in without a delivery, and those with VAT in it apart', async () => {
  const shop = await openShop({ goods: { pump: { price: 1324.04, cost: 1064 }, rice: { price: 50, cost: 40, exempt: true }, hose: { price: 112, cost: 56, opening: 5 } } });
  const rows = ['pump', 'rice', 'hose'].map((name) => ({ item: shop.items[name], name }));
  const found = firstGoods(rows, await readFirstGoods(shop.store, shop.place, DAY));
  assert.deepEqual([found.first, found.taxed].map((list) => list.map((row) => row.name)), [['pump', 'rice'], ['pump']]);
  const free = await openShop({ vat: false, goods: { pump: { price: 1200, cost: 1064 } } });
  const { first, taxed } = firstGoods([{ item: free.items.pump, name: 'pump' }], await readFirstGoods(free.store, free.place, DAY));
  assert.deepEqual([first.length, taxed.length], [1, 0], 'without a registration there is no VAT to take out');
});

test('A first count takes the cost on the item when it is posted, so the cost without VAT can be written there for that moment', async () => {
  // 10 x 1,064.00 = 10,640.00 and 10 x 950.00 = 9,500.00. The price without VAT is 1,182.18: less 1,064.00 is 118.18, less 950.00 is 232.18.
  for (const { written, worth, profit } of [{ written: 1064, worth: 10640, profit: 118.18 }, { written: 950, worth: 9500, profit: 232.18 }]) {
    const shop = await openWith({ vat: true, cost: 1064, price: 1324.04 });
    const write = async (Cost) => { shop.store.user = PEOPLE.owner; const { data: now } = await shop.store.get(shop.items.pump); await shop.store.update(shop.items.pump, { ...now, Cost }); };
    const { id } = await shop.as('owner').run(stock.recordCount, { location: shop.place, lines: [{ item: shop.items.pump, counted: 10 }] });
    await write(written);
    await shop.run(stock.postCount, { count: id, reason: 'Opening stock' });
    await write(1064);
    assert.equal((await shop.onHand('pump')).value, worth);
    await shop.as('cashier').sell([shop.line('pump', 1)]);
    const { rows } = await profitByItem(shop.store, { from: DAY, to: DAY });
    assert.equal(rows.length, 1);
    assert.equal(rows[0].profit, profit);
  }
});

test('What the differences of a count are worth is the same before it is posted and after it', async () => {
  const goods = { soap: { price: 112, cost: 56 }, pump: { price: 1324.04, cost: 1064 }, rope: { price: 40, cost: 20 }, tape: { price: 30, cost: 12, opening: 7 }, nails: { price: 60, cost: 33.33 }, glue: { price: 90, cost: 45, opening: 4 } };
  const shop = await openShop({ goods });
  shop.as('owner');
  const enter = (location, lines) => shop.run(stock.enterOpeningStock, { location, lines });
  // Three at 10.00 and four at 11.01 are seven for 74.04: 10.5771 each, so three of them leave with 31.73.
  await enter(shop.place, [shop.line('soap', 3, { unitCost: 10 }), shop.line('nails', 6, { unitCost: 20 })]);
  await shop.run(stock.adjustStock, { location: shop.place, reason: 'Found', lines: [shop.line('soap', 4, { unitCost: 11.01 })] });
  await enter(shop.warehouse, [shop.line('pump', 5, { unitCost: 950 }), shop.line('soap', 9, { unitCost: 30 })]);
  const counted = { soap: 4, pump: 2, rope: 3, tape: 0, nails: 8, glue: 4 };
  const { id } = await shop.run(stock.recordCount, { location: shop.place, lines: Object.entries(counted).map(([key, qty]) => ({ item: shop.items[key], counted: qty })) });
  const worth = async () => { const { rows, total } = await countReport(shop.store, { count: id }); return { rows: rows.map((row) => [row.name, row.value]), total }; };
  const before = await worth();
  await shop.run(stock.postCount, { count: id, reason: 'Year end' });
  const after = await worth();
  assert.equal(after.rows.length, 6);
  // Pumps and rope have no average cost here, only on the item: 2 x 1,064.00 and 3 x 20.00. Pumps in the other place cost 950.00.
  assert.deepEqual(after.rows, [['soap', -31.73], ['pump', 2128], ['rope', 60], ['tape', -84], ['nails', 40], ['glue', 0]]);
  assert.deepEqual(before, after);
});

test('A shortage that takes the goods below zero is worth the same before it is posted and after it', async () => {
  const shop = await openShop({ belowZero: 'Warn', goods: { sand: { price: 60, cost: 30, opening: 5 }, salt: { price: 60, cost: 30, opening: 5 } } });
  shop.as('owner');
  const { id } = await shop.run(stock.recordCount, { location: shop.place, lines: ['sand', 'salt'].map((key) => ({ item: shop.items[key], counted: 2 })) });
  // Sold after the count: one sand and no salt are left when three of each are taken off.
  await shop.as('cashier').sell([shop.line('sand', 4), shop.line('salt', 5)]);
  shop.as('owner').store.user = PEOPLE.owner;
  const valuesOf = async () => (await countReport(shop.store, { count: id })).rows.map((row) => row.value);
  const before = await valuesOf();
  await shop.run(stock.postCount, { count: id, reason: 'Year end' });
  assert.deepEqual([(await shop.onHand('sand')).qty, (await shop.onHand('salt')).qty], [-2, -3]);
  assert.deepEqual(await valuesOf(), [-90, -90]);
  assert.deepEqual(before, [-90, -90]);
});
