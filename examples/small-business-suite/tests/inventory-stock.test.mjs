import test from 'node:test';
import assert from 'node:assert/strict';
import * as stock from '../web/parts/inventory/commands.mjs';
import { adjustments, checkStock, countReport, countSheet, stockCard, stockOnHand, valuation } from '../web/parts/inventory/reports.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { DAY, PEOPLE, booksOf, openShop, refuses } from './pos-helper.mjs';

const receive = async (shop, qty, unitCost) => {
  shop.supplier ??= (await shop.as('owner').run(stock.addSupplier, { name: 'Supplier' })).id;
  return shop.as('clerk').run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('soap', qty, { unitCost })] });
};
const sell = (shop, qty) => shop.as('cashier').sell([shop.line('soap', qty)]);
const noProblems = async (shop) => {
  shop.store.user = PEOPLE.owner;
  const { checked, movements, rows } = await checkStock(shop.store);
  assert.ok(checked > 0 && movements > 0);
  assert.deepEqual(rows, []);
};

test('Average cost: 10 at 10.00 and 5 at 16.00 make 12.00 each, 7 leave at 84.00, and the last pieces take what is left', async () => {
  const shop = await openShop({ goods: { soap: { price: 20, cost: 10, opening: 10 } } });
  await receive(shop, 5, 16);
  assert.deepEqual(await shop.onHand('soap'), { qty: 15, value: 180, average: 12 });
  await sell(shop, 7);
  assert.deepEqual(await shop.onHand('soap'), { qty: 8, value: 96, average: 12 });
  await receive(shop, 1, 13.01);
  await sell(shop, 4);
  await sell(shop, 5);
  assert.deepEqual(await shop.onHand('soap'), { qty: 0, value: 0, average: 12.112 });
  const costs = (await shop.rows('saleLine')).map((line) => line.Cost).reverse();
  assert.deepEqual(costs, [84, 48.45, 60.56]); // 109.01 x 4 / 9, then all that is left
  await noProblems(shop);
});

test('Goods sold before they arrive leave at the last average, and the delivery corrects the cost', async () => {
  const shop = await openShop({ belowZero: 'Warn', goods: { soap: { price: 20, cost: 12, opening: 8 } } });
  await sell(shop, 10);
  assert.deepEqual(await shop.onHand('soap'), { qty: -2, value: -24, average: 12 });
  await receive(shop, 10, 15);
  assert.deepEqual(await shop.onHand('soap'), { qty: 8, value: 120, average: 15 });
  const [line] = await shop.rows('receiptLine');
  assert.deepEqual([line.StockValue, line.CostFix], [150, '-6']);
  await noProblems(shop);
  await shop.as('owner').run(stock.postDay, { date: DAY });
  await shop.run(till.postDay, { date: DAY });
  const books = await booksOf(shop.store);
  assert.deepEqual([books[1210], books[5010], books[2010]], [120, 126, -150]); // two pieces really cost 30.00, not 24.00
});

test('Of forty sales of the last piece sent at the same time, exactly one goes through', async () => {
  const shop = await openShop({ goods: { soap: { price: 20, cost: 10, opening: 1 } } });
  shop.store.user = shop.user;
  const built = await Promise.all(Array.from({ length: 40 }, () => till.sell(shop.store, { lines: [shop.line('soap', 1)], payments: shop.cash() }, shop.ctx())));
  assert.equal(built.length, 40);
  const answers = await Promise.allSettled(built.map(({ steps, key }) => shop.store.batch(steps, { key })));
  assert.equal(answers.filter((answer) => answer.status === 'fulfilled').length, 1);
  assert.match(answers.find((answer) => answer.status === 'rejected').reason.message, /Only 0 left/);
  assert.equal((await shop.onHand('soap')).qty, 0);
  assert.equal((await shop.rows('sale')).length, 1);
  await noProblems(shop);
});

test('Stock on hand cannot be typed over or moved without a line that says why', async () => {
  const shop = await openShop({ goods: { soap: { price: 20, cost: 10, opening: 5 } } });
  const [level] = await shop.rows('stockLevel');
  const move = (name, data) => ({ op: 'transition', id: level.id, transition: name, ...(data && { data }) });
  shop.store.user = { id: 'u-any', roles: ['SuperAdmin'] };
  await assert.rejects(shop.store.update(level.id, { Item: level.Item, Location: level.Location }), { status: 403 });
  await assert.rejects(shop.store.batch([{ op: 'create', contentType: 'stockLevel', id: crypto.randomUUID(), data: { Item: level.Item, Location: shop.warehouse, Before: 50 } }]), { status: 422 });
  await assert.rejects(shop.store.batch([move('Issue', { MoveQty: 1 }), move('Settle')]), { status: 422 });
  await shop.store.batch([move('Issue', { MoveQty: 1 })]);
  assert.equal((await checkStock(shop.store)).rows.length, 1); // the check finds a level that was moved outside the program
});

test('An adjustment needs a reason, takes a change or a new quantity, and is worth the average cost', async () => {
  const shop = await openShop({ goods: { soap: { price: 20, cost: 10, opening: 10 }, mug: { price: 50, cost: 30, opening: 4 } } });
  shop.as('clerk');
  await refuses(shop.run(stock.adjustStock, { lines: [shop.line('soap', -1)] }), /Choose the reason/);
  await refuses(shop.run(stock.adjustStock, { reason: 'Damaged', lines: [shop.line('soap', -11)] }), /10 on hand, 11 needed/);
  await shop.run(stock.adjustStock, { reason: 'Expired', note: 'Back shelf', lines: [shop.line('soap', -3), shop.line('mug', undefined, { newQty: 6 })] });
  assert.deepEqual([await shop.onHand('soap'), await shop.onHand('mug')], [{ qty: 7, value: 70, average: 10 }, { qty: 6, value: 180, average: 30 }]);
  const report = await adjustments(shop.store, { from: DAY, to: DAY });
  assert.deepEqual(report.rows.map((r) => [r.name, r.qty, r.value, r.reason]).sort(), [['mug', 2, 60, 'Expired'], ['soap', -3, -30, 'Expired']]);
});

test('A transfer moves the quantity and its value together, so the total worth stays the same', async () => {
  const shop = await openShop({ goods: { soap: { price: 20, cost: 10, opening: 10 } } });
  await receive(shop, 5, 16);
  await refuses(shop.run(stock.transferStock, { from: shop.place, to: shop.place, lines: [shop.line('soap', 1)] }), /two different places/);
  await shop.run(stock.transferStock, { from: shop.place, to: shop.warehouse, lines: [shop.line('soap', 4)] });
  assert.deepEqual([await shop.onHand('soap'), await shop.onHand('soap', shop.warehouse)], [{ qty: 11, value: 132, average: 12 }, { qty: 4, value: 48, average: 12 }]);
  await refuses(shop.run(stock.transferStock, { from: shop.warehouse, to: shop.place, lines: [shop.line('soap', 5)] }), /4 on hand, 5 needed/);
  assert.equal((await valuation(shop.store)).total, 180);
  await noProblems(shop);
});

test('A count posts only the differences, and goods sold after counting are not a difference', async () => {
  const shop = await openShop({ goods: { soap: { price: 20, cost: 10, opening: 10 }, mug: { price: 50, cost: 30, opening: 4 }, cup: { price: 50, cost: 30, opening: 4 } } });
  const sheet = await countSheet(shop.store, { location: shop.place });
  assert.deepEqual(sheet.rows.map((r) => [r.name, r.expected]), [['cup', undefined], ['mug', undefined], ['soap', undefined]]);
  const count = await shop.as('clerk').run(stock.recordCount, { countedBy: shop.staff['Stock clerk'], lines: [{ item: shop.items.soap, counted: 8 }, { item: shop.items.mug, counted: 5 }, { item: shop.items.cup, counted: 4 }] });
  assert.equal(count.differences, 2);
  await sell(shop, 3);
  await refuses(shop.as('clerk').run(stock.postCount, { count: count.id }), /posted by the owner or a supervisor/);
  const posted = await shop.as('owner').run(stock.postCount, { count: count.id });
  assert.deepEqual([posted.posted, posted.left], [2, 0]);
  assert.deepEqual([(await shop.onHand('soap')).qty, (await shop.onHand('mug')).qty, (await shop.onHand('cup')).qty], [5, 5, 4]);
  const report = await countReport(shop.store, { count: count.id });
  assert.deepEqual(report.rows.map((r) => [r.name, r.difference, r.value]), [['soap', -2, -20], ['mug', 1, 30], ['cup', 0, 0]]);
  assert.equal(report.total, 10);
  await refuses(shop.run(stock.postCount, { count: count.id }), /already finished/);
});

test('A long count is posted in groups and goes on where it stopped', async () => {
  const keys = Array.from({ length: 40 }, (_, i) => `g${i + 1}`);
  const shop = await openShop({ goods: Object.fromEntries(keys.map((key) => [key, { price: 10, cost: 8, opening: 5 }])) });
  shop.as('owner');
  const count = await shop.run(stock.recordCount, { lines: keys.map((key) => ({ item: shop.items[key], counted: 4 })) });
  const first = await shop.run(stock.postCount, { count: count.id });
  assert.deepEqual([first.posted, first.left], [33, 7]);
  assert.equal((await shop.entry(count.id)).state, 'Open');
  await refuses(shop.run(stock.cancelCount, { count: count.id, reason: 'x' }), /already posted/);
  const second = await shop.run(stock.postCount, { count: count.id });
  assert.deepEqual([second.posted, second.left], [7, 0]);
  assert.equal((await valuation(shop.store)).total, 40 * 4 * 8);
  await noProblems(shop);
});

test('The stock card runs from the opening to the balance on hand, with where each movement came from', async () => {
  const shop = await openShop({ goods: { soap: { price: 20, cost: 10, opening: 10 } } });
  await receive(shop, 5, 16);
  await shop.as('cashier').run(till.closeShift, { counted: { cash: 1000 } });
  shop.goTo(addDays(DAY, 1));
  await shop.open();
  const sale = await sell(shop, 6);
  const [line] = await shop.rows('saleLine', { Sale: sale.id });
  await shop.run(till.returnGoods, { sale: sale.id, reason: 'Wrong kind', approvedBy: shop.staff.Owner, lines: [{ line: line.id, qty: 1 }], refunds: shop.cash() });
  await refuses(stockCard(shop.store, { item: shop.items.soap, location: shop.place }), /may not see "Line of a delivery"/);
  shop.store.user = PEOPLE.clerk;
  const card = await stockCard(shop.store, { item: shop.items.soap, location: shop.place, from: shop.day, to: shop.day });
  assert.deepEqual([card.opening, card.closing], [{ qty: 15, value: 180 }, { qty: 10, value: 120 }]);
  assert.deepEqual(card.rows.map((r) => [r.kind, r.number, r.in, r.out, r.value, r.balance]), [['Sale', 'S-2026-000001', 0, 6, -72, 9], ['SaleReturn', 'S-2026-000002', 1, 0, 12, 10]]);
  const whole = await stockCard(shop.store, { item: shop.items.soap, location: shop.place });
  assert.deepEqual(whole.rows.map((r) => r.kind), ['Opening', 'Receipt', 'Sale', 'SaleReturn']);
  const before = await stockOnHand(shop.store, { date: DAY });
  assert.deepEqual([before.rows[0].qty, before.totals.value], [15, 180]);
});

test('Stock taken for the business itself can be partly put back at the cost it left with', async () => {
  const shop = await openShop({ goods: { soap: { price: 20, cost: 10, opening: 10 } } });
  const taken = await shop.as('clerk').run(stock.issueStock, { lines: [shop.line('soap', 4)], note: 'For cleaning' });
  assert.equal(taken.id, shop.place);
  const move = (await shop.rows('stockMove', { Kind: 'Issue' }))[0];
  await shop.run(stock.returnIssued, { move: move.id, qty: 1 });
  await refuses(shop.run(stock.returnIssued, { move: move.id, qty: 4 }), /Only 3 can still/);
  assert.deepEqual(await shop.onHand('soap'), { qty: 7, value: 70, average: 10 });
  await shop.as('owner').run(stock.postDay, { date: DAY });
  assert.deepEqual(await booksOf(shop.store), { 1210: 70, 3010: -100, 6050: 30 });
});

test('The stock part works in a business without a till', async () => {
  const shop = await openShop({ packageName: 'construction', openingCash: null, goods: { cement: { price: 260, cost: 230, opening: 100 } } });
  await shop.as('clerk').run(stock.issueStock, { lines: [shop.line('cement', 40)], note: 'Site 1' });
  assert.equal((await stockOnHand(shop.store)).totals.value, 13800);
  await noProblems(shop);
  assert.equal((await shop.as('owner').run(stock.postDay, { date: DAY })).posted, true);
});
