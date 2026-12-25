import test from 'node:test';
import assert from 'node:assert/strict';
import * as till from '../web/parts/pos/commands.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { addDays } from '../web/shell/dates.mjs';
import {
  dayReport, discountRegister, hourlySales, profitByItem, receivables, salesByCashier, salesByCategory, salesByDay, salesByItem, salesByMeans, shiftReport,
} from '../web/parts/pos/reports.mjs';
import { DAY, booksOf, openShop, refuses } from './pos-helper.mjs';

const today = { from: DAY, to: DAY };
const GOODS = {
  cola: { price: 112, cost: 56, opening: 20 }, rice: { price: 50, cost: 40, opening: 100, exempt: true, unit: 'kilo' }, syrup: { price: 112, cost: 60, opening: 10, medicine: true },
  copy: { price: 5, cost: 1, service: true },
};

/** Cash 224.00, a senior 80.00 by e-wallet, rice 500.00 with 200.00 in cash and the rest on account, 100.00 collected of it, and one cola returned. */
async function aDay(shop) {
  const customer = await shop.add('customer', { LastName: 'Digal', CreditLimit: 5000 });
  const cola = await shop.sell([shop.line('cola', 2)]);
  await shop.sell([shop.line('syrup', 1)], { discount: { kind: 'Senior', id: 'OSCA-1' }, payments: [shop.pay('EWallet', 80, { reference: 'G1' })] });
  const rice = await shop.sell([shop.line('rice', 10)], { customer, payments: [shop.pay('Cash', 200), shop.pay('OnCredit')] });
  await shop.run(till.collect, { sale: rice.id, ...shop.pay('Cash', 100) });
  const [line] = await shop.rows('saleLine', { Sale: cola.id });
  await shop.run(till.returnGoods, { sale: cola.id, reason: 'Flat', approvedBy: shop.staff.Owner, lines: [{ line: line.id, qty: 1 }], refunds: shop.cash() });
  return customer;
}

test('The day report adds up: what was sold equals what was received, put on account and collected', async () => {
  const shop = await openShop({ goods: GOODS });
  await aDay(shop);
  const day = await dayReport(shop.store, { date: DAY });
  // 224 + 80 + 500 - 112 returned = 692. VAT: 12 on the one cola kept. Cost: 56 + 60 + 400.
  assert.deepEqual([day.sold, day.returned, day.total, day.vat, day.net, day.cost, day.profit], [804, 112, 692, 12, 680, 516, 164]);
  assert.deepEqual(day.vatSummary, { vatable: 100, vat: 12, zeroRated: 0, exempt: 580, lessVat: 12, statutoryDiscount: 20, otherDiscount: 0, total: 692 });
  assert.deepEqual([day.money, day.account.added, day.account.collected, day.check], [492, 300, 100, 0]);
  assert.deepEqual(day.counts, { sales: 3, customers: 3, returns: 1, voided: 0, parked: 0 });
  assert.equal(day.drawers.length, 1);
  assert.deepEqual([day.drawers[0].opening, day.drawers[0].cashIn, day.drawers[0].cashOut, day.drawers[0].expected], [1000, 524, 112, 1412]);
});

test('Closing the drawer compares the count with what should be there, less what was taken out for a supplier', async () => {
  const shop = await openShop({ goods: GOODS });
  await aDay(shop);
  shop.as('owner');
  const supplier = (await shop.run(stock.addSupplier, { name: 'Bohol Grocers' })).id;
  await shop.run(stock.receiveDelivery, { supplier, lines: [shop.line('cola', 10, { unitCost: 56 })] });
  await shop.run(stock.paySupplier, { supplier, ...shop.pay('Cash', 300), fromDrawer: true });
  shop.as('cashier');
  await refuses(shop.run(till.closeShift, { counted: {} }), /The cash counted: write the amount or count the pieces/);
  await refuses(shop.run(till.closeShift, { counted: { cash: 1000 }, count: { 1000: 2 } }), /pieces come to 2000\.00/);
  const closed = await shop.run(till.closeShift, { count: { 1000: 1, 100: 1, 1: 2 }, counted: { other: 80 }, note: 'Ten short' });
  assert.deepEqual([closed.expected.cash, closed.counted.cash, closed.overShort, closed.differences.other], [1112, 1102, -10, 0]);

  const report = await shiftReport(shop.store, { shift: shop.shift });
  assert.deepEqual([report.expectedCash, report.countedCash, report.overShort, report.takenOutCash, report.cashier], [1112, 1102, -10, 300, 'Joy Salcedo']);
  assert.deepEqual(report.sales, { count: 3, voided: 0, returns: 1, parked: 0 });
  assert.equal(report.payments.length, 6);
  assert.equal(report.saved.overShort, -10);
});

test('The day is posted balanced to the centavo, a second time posts nothing, and a late change posts only its difference', async () => {
  const shop = await openShop({ goods: GOODS, openingCash: 1000 });
  const customer = await aDay(shop);
  shop.as('owner');
  assert.equal((await shop.run(till.postDay, { date: DAY })).posted, true);
  // Opening stock 1,120 + 4,000 + 600 is posted by the stock part, not here.
  const first = { 1010: 412, 1040: 80, 1120: 200, 1210: -516, 2210: -12, 4110: -800, 4120: 100, 4910: 20, 5010: 516 };
  assert.deepEqual(await booksOf(shop.store), first);
  assert.equal((await shop.run(till.postDay, { date: DAY })).posted, false);
  assert.equal((await shop.rows('journal')).length, 1);
  assert.equal((await receivables(shop.store, { date: DAY })).totals.total, 200);

  await shop.as('cashier').sell([shop.line('cola', 1)], { customer, payments: [shop.pay('OnCredit')] });
  await shop.as('owner').run(till.postDay, { date: DAY });
  const journals = (await shop.rows('journal')).reverse();
  assert.equal(journals.length, 2);
  assert.deepEqual(journals[1].Lines, [
    { Account: '1120', Debit: 112, Credit: 0, Party: 'Digal' }, { Account: '1210', Debit: 0, Credit: 56 }, { Account: '2210', Debit: 0, Credit: 12 }, { Account: '4110', Debit: 0, Credit: 100 }, { Account: '5010', Debit: 56, Credit: 0 },
  ]);
  assert.deepEqual(journals.map((j) => j.Key), [`Till:${DAY}:1`, `Till:${DAY}:2`]);
});

test('A voided sale leaves nothing in the books, posted before or after', async () => {
  const shop = await openShop({ goods: GOODS });
  const sale = await shop.sell([shop.line('cola', 1)]);
  await shop.as('owner').run(till.postDay, { date: DAY });
  assert.equal((await booksOf(shop.store))[1010], 112);
  await shop.run(till.voidSale, { sale: sale.id, reason: 'Mistake' });
  await shop.run(till.postDay, { date: DAY });
  assert.deepEqual(await booksOf(shop.store), {});
});

test('Deposits on a layaway are held as money of the customer until the goods are released', async () => {
  const shop = await openShop({ goods: GOODS });
  const customer = await shop.add('customer', { LastName: 'Pacatang' });
  const held = await shop.run(till.startLayaway, { customer, lines: [shop.line('cola', 2)], deposit: shop.pay('Cash', 100) });
  await shop.as('owner').run(till.postDay, { date: DAY });
  assert.deepEqual(await booksOf(shop.store), { 1010: 100, 2110: -100 });
  await shop.as('cashier').run(till.closeShift, { counted: { cash: 1100 } });
  shop.goTo(addDays(DAY, 1));
  await shop.open(500);
  await shop.run(till.releaseLayaway, { sale: held.id, payments: shop.cash() });
  await shop.as('owner').run(till.postDay, { date: shop.day });
  assert.deepEqual(await booksOf(shop.store), { 1010: 224, 1210: -112, 2210: -24, 4110: -200, 5010: 112 });
  assert.equal((await dayReport(shop.store, { date: shop.day })).check, 0);
});

test('Cash over or short is posted once the drawer is counted', async () => {
  const shop = await openShop({ goods: GOODS });
  await shop.sell([shop.line('copy', 4)]);
  await shop.run(till.closeShift, { counted: { cash: 1015 }, note: 'Five short' });
  await shop.as('owner').run(till.postDay, { date: DAY });
  assert.deepEqual(await booksOf(shop.store), { 1010: 15, 2210: -2.14, 4110: -17.86, 6910: 5 });
});

test('Sales by day, item, category, cashier, hour and way of paying all come to the same total', async () => {
  const shop = await openShop({ goods: GOODS });
  await aDay(shop);
  await shop.run(till.closeShift, { counted: { cash: 1412 } });
  shop.goTo(addDays(DAY, 1), 15);
  await shop.open();
  await shop.sell([shop.line('copy', 10), shop.line('cola', 1)]);
  const range = { from: DAY, to: shop.day };
  for (const report of [salesByDay, salesByItem, salesByCategory, salesByCashier, hourlySales, profitByItem]) {
    const { rows, total } = await report(shop.store, range);
    assert.ok(rows.length > 0);
    assert.equal(Math.round(rows.reduce((sum, row) => sum + row.total, 0) * 100) / 100, 854, report.name);
    assert.deepEqual([total.total, total.sales], [854, 4], report.name);
  }
  assert.deepEqual((await salesByDay(shop.store, range)).rows.map((r) => [r.date, r.total]), [[DAY, 692], [shop.day, 162]]);
  assert.deepEqual((await hourlySales(shop.store, range)).rows.map((r) => [r.hour, r.total]), [[9, 692], [15, 162]]);
  const items = await salesByItem(shop.store, today);
  assert.deepEqual(items.rows.map((r) => [r.name, r.qty, r.total]), [['rice', 10, 500], ['cola', 1, 112], ['syrup', 1, 80]]);
  const means = await salesByMeans(shop.store, today);
  assert.deepEqual(means.rows.map((r) => [r.means, r.received, r.refunded, r.net]), [['Cash', 524, 112, 412], ['OnCredit', 300, 0, 300], ['EWallet', 80, 0, 80]]);
  assert.equal(means.total.net, 492);
});

test('The profit of an item is its sales without VAT less what it cost when it was sold', async () => {
  const shop = await openShop({ goods: { cola: { price: 112, cost: 56, opening: 1 } } });
  shop.as('owner');
  const supplier = (await shop.run(stock.addSupplier, { name: 'Drinks' })).id;
  await shop.run(stock.receiveDelivery, { supplier, lines: [shop.line('cola', 1, { unitCost: 70 })] });
  await shop.as('cashier').sell([shop.line('cola', 1)]);
  await shop.as('owner').run(stock.receiveDelivery, { supplier, lines: [shop.line('cola', 5, { unitCost: 90 })] });
  const [row] = (await profitByItem(shop.store, today)).rows;
  assert.deepEqual([row.net, row.cost, row.profit, row.margin], [100, 63, 37, 0.37]);
});

test('The discount register lists each discount with its ID and takes back the ones on returned goods', async () => {
  const shop = await openShop({ goods: GOODS });
  const sale = await shop.sell([shop.line('syrup', 2), shop.line('cola', 1)], { discount: { kind: 'Senior', id: 'OSCA-7', name: 'L. Tabada' } });
  await shop.sell([shop.line('cola', 1, { percentOff: 10, priceReason: 'Dented' })], { approvedBy: shop.staff.Owner });
  const line = (await shop.rows('saleLine', { Sale: sale.id })).find((row) => row.Item === shop.items.syrup);
  await shop.run(till.returnGoods, { sale: sale.id, reason: 'Allergic', approvedBy: shop.staff.Owner, lines: [{ line: line.id, qty: 1 }], refunds: shop.cash() });
  const { rows, totals } = await discountRegister(shop.store, today);
  assert.deepEqual(rows.map((r) => [r.kind, r.idNumber, r.discount]), [['Senior', 'OSCA-7', 40], ['Promo', '', 11.2], ['Senior', 'OSCA-7', -20]]);
  assert.deepEqual(totals.map((t) => [t.kind, t.discount]), [['Senior', 20], ['Promo', 11.2]]);
});

test('Somebody whose sign-in is not linked to the staff list is told who can fix it and where', async () => {
  const shop = await openShop({ openingCash: null });
  shop.user = { id: 'u-new', name: 'New cashier', roles: ['Cashier'] };
  await refuses(shop.run(till.openShift, { drawer: 'Store', openingCash: 0, businessDate: DAY }), /not linked to your name in the staff list.*Ask the owner: Setup, Staff says how it is linked\./);
  assert.equal((await shop.rows('shift')).length, 0);
});

test('A shift that has no number yet is said to be closed in words', async () => {
  const shop = await openShop({ goods: {} });
  const { store, shift } = shop;
  await shop.as('cashier').run(till.closeShift, { shift, counted: { cash: 1000 } });
  const { get } = store;
  store.get = async (id) => { const entry = await get.call(store, id); return id === shift ? { ...entry, data: { ...entry.data, Number: undefined } } : entry; };
  await assert.rejects(shop.run(till.closeShift, { shift, counted: { cash: 1000 } }), /This shift, number follows, is already closed\./);
});
