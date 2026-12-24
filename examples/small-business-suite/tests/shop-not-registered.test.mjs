// A shop that is not registered for VAT, from the shelf to the books. Every figure is worked out by hand in the line above it.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as stock from '../web/parts/inventory/commands.mjs';
import { postDay as postStock } from '../web/parts/inventory/posting.mjs';
import { purchasesBySupplier } from '../web/parts/inventory/reports.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { postDay as postTill } from '../web/parts/pos/posting.mjs';
import { dayReport, profitByItem, ticket } from '../web/parts/pos/reports.mjs';
import { DAY, booksOf, openShop, refuses } from './pos-helper.mjs';

const GOODS = { cola: { price: 112, cost: 56, opening: 20 }, rice: { price: 50, cost: 40, opening: 100, exempt: true }, syrup: { price: 112, cost: 60, opening: 10, medicine: true } };
const open = () => openShop({ vat: false, goods: GOODS });

/** Two colas, a syrup to a senior, ten of rice, and one cola brought back. */
async function aDay(shop) {
  const cola = await shop.sell([shop.line('cola', 2)]);
  const syrup = await shop.sell([shop.line('syrup', 1)], { discount: { kind: 'Senior', id: 'OSCA-1' } });
  await shop.sell([shop.line('rice', 10)]);
  const [line] = await shop.rows('saleLine', { Sale: cola.id });
  await shop.run(till.returnGoods, { sale: cola.id, reason: 'Flat', approvedBy: shop.staff.Owner, lines: [{ line: line.id, qty: 1 }], refunds: shop.cash() });
  return { syrup };
}

async function deliver(shop, unitCost, more = {}) {
  const supplier = await shop.add('supplier', { Name: 'Wholesaler', ChargesVat: true });
  shop.as('owner');
  return shop.run(stock.receiveDelivery, { supplier, location: shop.place, lines: [{ item: shop.items.cola, qty: 10, unitCost }], ...more });
}

test('A senior gets 20 percent off the whole price, because there is no VAT to take out first', async () => {
  const shop = await open();
  const { syrup } = await aDay(shop);
  // 112.00 x 20% = 22.40, and 112.00 - 22.40 = 89.60.
  const { totals } = await ticket(shop.store, { sale: syrup.id });
  assert.deepEqual(totals, { gross: 112, vatable: 0, vat: 0, zeroRated: 0, exempt: 89.6, lessVat: 0, statutoryDiscount: 22.4, otherDiscount: 0, total: 89.6 });
});

test('The day report has no VAT, and net sales are all that was sold', async () => {
  const shop = await open();
  await aDay(shop);
  const day = await dayReport(shop.store, { date: DAY });
  // 224.00 + 89.60 + 500.00 = 813.60, less 112.00 brought back = 701.60. Cost 56.00 + 60.00 + 400.00 = 516.00, and 701.60 - 516.00 = 185.60.
  assert.deepEqual([day.sold, day.returned, day.discount, day.total, day.vat, day.net, day.cost, day.profit, day.check], [813.6, 112, 22.4, 701.6, 0, 701.6, 516, 185.6, 0]);
  assert.deepEqual([day.vatSummary.vatable, day.vatSummary.vat, day.vatSummary.exempt], [0, 0, 701.6]);
  const { rows } = await profitByItem(shop.store, { from: DAY, to: DAY });
  assert.equal(rows.length, 3);
  assert.deepEqual(Object.fromEntries(rows.map((row) => [row.name, [row.net, row.profit]])), { cola: [112, 56], syrup: [89.6, 29.6], rice: [500, 100] });
});

test('The VAT a supplier charges is part of what the goods cost, and none of it can be claimed', async () => {
  const shop = await open();
  // 10 x 62.72 (56.00 and 6.72 VAT) = 627.20. On hand 20 x 56.00 = 1,120.00, together 1,747.20 for 30.
  const delivery = await deliver(shop, 62.72);
  assert.equal(delivery.total, 627.2);
  assert.deepEqual(await shop.onHand('cola'), { qty: 30, value: 1747.2, average: 58.24 });
  const bought = await purchasesBySupplier(shop.store, { from: DAY, to: DAY });
  assert.deepEqual([bought.total.inputVat, bought.total.total], [0, 627.2]);
});

test('A cost written without the VAT that comes on top is refused, because the bill would be saved too low', async () => {
  const shop = await open();
  await refuses(deliver(shop, 56, { includesVat: false }), /with the VAT in it/);
  assert.equal((await shop.rows('receiptLine')).length, 0);
});

test('A registered shop still takes the VAT that comes on top out of the cost', async () => {
  const shop = await openShop({ goods: GOODS });
  // 560.00 and 67.20 VAT is 627.20 to pay, and the stock takes 560.00.
  assert.equal((await deliver(shop, 56, { includesVat: false })).total, 627.2);
  assert.deepEqual(await shop.onHand('cola'), { qty: 30, value: 1680, average: 56 });
});

test('The books of the day hold no VAT at all', async () => {
  const shop = await open();
  await aDay(shop);
  await deliver(shop, 62.72);
  await shop.run(postTill, { date: DAY });
  await shop.run(postStock, { date: DAY });
  // Cash 813.60 - 112.00 = 701.60. Sales 224.00 + 112.00 + 500.00 = 836.00, returns 112.00, senior discount 22.40.
  // Opening stock 1,120.00 + 4,000.00 + 600.00 = 5,720.00. Stock 5,720.00 + 627.20 - 516.00 = 5,831.20.
  assert.deepEqual(await booksOf(shop.store), { 1010: 701.6, 1210: 5831.2, 2010: -627.2, 3010: -5720, 4110: -836, 4120: 112, 4910: 22.4, 5010: 516 });
});
