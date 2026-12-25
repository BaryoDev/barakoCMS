import test from 'node:test';
import assert from 'node:assert/strict';
import * as stock from '../web/parts/inventory/commands.mjs';
import { payables, purchaseOrders, purchasesByItem, purchasesBySupplier, reorder, supplierStatement } from '../web/parts/inventory/reports.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { sumOf, transition } from '../web/parts/inventory/commands/common.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { dice } from '../web/demo/shop.mjs';
import { DAY, PEOPLE, booksOf, openShop, refuses } from './pos-helper.mjs';

const GOODS = { oil: { price: 160, cost: 100, opening: 1 }, rice: { price: 60, cost: 50, opening: 10, exempt: true } };

async function withSupplier(more) {
  const shop = await openShop({ goods: GOODS });
  shop.as('owner');
  const supplier = (await shop.run(stock.addSupplier, { name: 'Bohol Grocers', termsDays: 30, ...more })).id;
  return Object.assign(shop, { supplier });
}

test('An order received in parts keeps every delivery, and closes itself when all of it came', async () => {
  const shop = await withSupplier();
  const order = await shop.run(stock.createOrder, { supplier: shop.supplier, lines: [shop.line('oil', 100, { unitCost: 125.75 })], approvedBy: shop.staff.Owner });
  assert.equal(order.total, 12575);
  const [line] = await shop.rows('purchaseLine');
  const receive = (qty, more = {}) => shop.run(stock.receiveDelivery, { order: order.id, lines: [{ orderLine: line.id, qty, ...more }] });
  const first = await receive(60, { unitCost: 125.75 });
  assert.deepEqual([first.total, first.orderComplete], [7545, false]);
  const [open] = (await purchaseOrders(shop.store)).rows;
  assert.deepEqual(open.lines.map((l) => [l.name, l.received, l.left]), [['oil', 60, 40]]);
  await refuses(receive(41), /Only 40 of oil is still to come/);
  const second = await receive(40, { unitCost: 126 });
  assert.deepEqual([second.total, second.orderComplete], [5040, true]);
  assert.deepEqual((await shop.rows('receiptLine')).map((l) => l.LineTotal).sort((a, b) => a - b), [5040, 7545]);
  assert.equal((await payables(shop.store, { date: DAY })).totals.total, 12585);
  assert.equal((await shop.entry(order.id)).state, 'Closed');
  await refuses(receive(1), /Only an approved order/);
});

test('More than was ordered is accepted only with a reason, also by the server', async () => {
  const shop = await withSupplier();
  const order = await shop.run(stock.createOrder, { supplier: shop.supplier, lines: [shop.line('oil', 10, { unitCost: 100 })], approvedBy: shop.staff.Owner });
  const [line] = await shop.rows('purchaseLine');
  const { steps } = await stock.receiveDelivery(shop.store, { order: order.id, lines: [{ orderLine: line.id, qty: 10 }] }, shop.ctx());
  await shop.run(stock.receiveDelivery, { order: order.id, lines: [{ orderLine: line.id, qty: 9 }] });
  await assert.rejects(shop.store.batch(steps), { status: 422 });
  assert.equal((await shop.run(stock.receiveDelivery, { order: order.id, lines: [{ orderLine: line.id, qty: 2, overReason: 'Free piece' }] })).orderComplete, true);
  assert.equal((await shop.onHand('oil')).qty, 12);
});

test('VAT paid to a registered supplier is kept apart from the cost, and exempt goods have none', async () => {
  const shop = await withSupplier({ chargesVat: true });
  await shop.run(stock.receiveDelivery, { supplier: shop.supplier, supplierInvoice: 'INV-1', lines: [shop.line('oil', 1, { unitCost: 112 }), shop.line('rice', 10, { unitCost: 50 })] });
  assert.deepEqual([await shop.onHand('oil'), await shop.onHand('rice')], [{ qty: 2, value: 200, average: 100 }, { qty: 20, value: 1000, average: 50 }]);
  const { total } = await purchasesBySupplier(shop.store, { from: DAY, to: DAY });
  assert.deepEqual(total, { received: 612, returned: 0, inputVat: 12, net: 600, total: 612 });
  assert.equal((await purchasesByItem(shop.store, { from: DAY, to: DAY })).rows.length, 2);
  await assert.rejects(shop.run(stock.receiveDelivery, { supplier: shop.supplier, supplierInvoice: 'INV-1', lines: [shop.line('oil', 1, { unitCost: 112 })] }), { status: 409 });
});

test('A sack bought by the sack is stocked by the kilo', async () => {
  const shop = await openShop({ goods: { rice: { price: 60, cost: 50, unit: 'kilo', units: [{ name: 'sack', factor: 25, price: 1400 }] } } });
  shop.as('owner');
  const supplier = (await shop.run(stock.addSupplier, { name: 'Rice Trading' })).id;
  await shop.run(stock.receiveDelivery, { supplier, lines: [shop.line('rice', 2, { unit: 'sack', unitCost: 1200, amountOff: 100 })] });
  assert.deepEqual(await shop.onHand('rice'), { qty: 50, value: 2300, average: 46 });
});

test('Goods sent back lower what is owed by what they cost, and never more than came', async () => {
  const shop = await withSupplier();
  const receipt = await shop.run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('oil', 4, { unitCost: 125 })] });
  const [line] = await shop.rows('receiptLine');
  await refuses(shop.run(stock.returnToSupplier, { receipt: receipt.id, reason: 'Leaking', lines: [{ line: line.id, qty: 5 }] }), /Only 4 of oil/);
  await shop.run(stock.returnToSupplier, { receipt: receipt.id, reason: 'Leaking', lines: [{ line: line.id, qty: 1 }] });
  // Five on hand were worth 600.00, so one leaves at 120.00 while the supplier credits 125.00.
  assert.deepEqual(await shop.onHand('oil'), { qty: 4, value: 480, average: 120 });
  assert.equal((await payables(shop.store, { date: DAY })).totals.total, 375);
  await shop.run(stock.postDay, { date: DAY });
  assert.deepEqual(await booksOf(shop.store), { 1210: 980, 2010: -375, 3010: -600, 5010: -5 });
});

// Pieces, cost, taken off, is VAT put on top, what is billed for all of it, and the parts it goes back in.
const LARGE = [
  // 999 x 1.05 = 1,048.95, less 0.50 = 1,048.45, and 125.81 VAT.
  [999, 1.05, 0.5, true, 1174.26, [333, 665, 1]],
  [999, 14.29, 0, false, 14275.71, [665, 333, 1]],
  // 12,000 x 0.37 = 4,440.00, less 0.01.
  [12000, 0.37, 0.01, false, 4439.99, [7, 4999, 6994]],
  // 777.7777 x 3.33 = 2,590.00 rounded, and 310.80 VAT.
  [777.7777, 3.33, 0, true, 2900.8, [0.0001, 259.2593, 518.5183]],
  [3, 0.01, 0, false, 0.03, [1, 1, 1]],
];

test('A delivery of any size goes back in any parts and in any order, and the parts come to what was billed', async () => {
  const shop = await withSupplier({ chargesVat: true });
  let done = 0;
  for (const [qty, unitCost, amountOff, isOnTop, billed, [a, b, c]] of LARGE) {
    for (const parts of [[qty], [a, b, c], [c, b, a], [b, a, c]]) {
      const receipt = await shop.run(stock.receiveDelivery, { supplier: shop.supplier, includesVat: !isOnTop, lines: [shop.line('oil', qty, { unitCost, amountOff })] });
      assert.equal(receipt.total, billed);
      const [line] = await shop.rows('receiptLine', { Receipt: receipt.id });
      const back = [];
      for (const part of parts) back.push((await shop.run(stock.returnToSupplier, { receipt: receipt.id, reason: 'Wet', lines: [{ line: line.id, qty: part }] })).total);
      assert.equal(sumOf(back, (amount) => amount).toNumber(), billed, `${parts} of ${qty} at ${unitCost}`);
      for (const [index, part] of parts.entries()) assert.ok(Math.abs(back[index] - (billed * part) / qty) < 0.0151, `${part} of ${qty} came to ${back[index]}`);
      done += 1;
    }
  }
  assert.equal(done, 20);
  assert.equal((await payables(shop.store, { date: DAY })).totals.total, 0);
});

test('Once everything is back, a delivery has cost nothing and claims no VAT, whatever the parts and their order', async () => {
  const shop = await withSupplier({ chargesVat: true });
  const luck = dice(41);
  let returns = 0;
  for (let run = 0; run < 300; run++) {
    const [qty, unitCost, includesVat] = [luck.whole(2, run % 3 ? 40 : 12000), luck.whole(50, 90000) / 100, run % 2 === 0];
    const amountOff = run % 5 ? 0 : luck.whole(1, Math.min(5000, Math.floor(qty * unitCost * 50))) / 100;
    const receipt = await shop.run(stock.receiveDelivery, { supplier: shop.supplier, includesVat, lines: [shop.line('oil', qty, { unitCost, amountOff })] });
    const [line] = await shop.rows('receiptLine', { Receipt: receipt.id });
    assert.ok(line.InputVat > 0 && line.NetCost > 0);
    for (let left = qty; left > 0; returns++) {
      const part = returns % 4 ? luck.whole(1, left) : left;
      await shop.run(stock.returnToSupplier, { receipt: receipt.id, reason: 'Wet', lines: [{ line: line.id, qty: part }] });
      left -= part;
    }
    const all = [line, ...await shop.rows('receiptLine', { ReturnOf: line.id })];
    assert.deepEqual(['LineTotal', 'InputVat', 'NetCost'].map((field) => sumOf(all, field).toNumber()), [0, 0, 0], `${all.map((row) => row.Qty)} at ${unitCost} less ${amountOff}`);
  }
  assert.ok(returns > 600, `${returns} returns`);
  assert.equal((await payables(shop.store, { date: DAY })).totals.total, 0);
});

test('Payments are taken off the oldest bill, payables are aged, and the statement runs to the same balance', async () => {
  const shop = await withSupplier({ termsDays: 0 });
  const receive = (qty) => shop.run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('oil', qty, { unitCost: 100 })] });
  await receive(3);
  shop.goTo(addDays(DAY, 40));
  await receive(2);
  await refuses(shop.run(stock.paySupplier, { supplier: shop.supplier, ...shop.pay('Cash', 600) }), /Only PHP 500\.00 is owed/);
  await refuses(shop.run(stock.paySupplier, { supplier: shop.supplier, ...shop.pay('BankTransfer', 100) }), /reference number/);
  await shop.run(stock.paySupplier, { supplier: shop.supplier, ...shop.pay('Cheque', 100, { chequeNumber: '1001', bank: 'Rural Bank' }) });
  const { rows, totals } = await payables(shop.store, { date: shop.day });
  assert.equal(rows.length, 1);
  assert.deepEqual([totals.days60, totals.notDue, totals.total], [200, 200, 400]);
  assert.deepEqual(rows[0].bills.map((b) => [b.total, b.paid, b.balance]), [[300, 100, 200], [200, 0, 200]]);
  const statement = await supplierStatement(shop.store, { supplier: shop.supplier, from: shop.day });
  assert.deepEqual([statement.opening, statement.closing], [300, 400]);
  assert.deepEqual(statement.rows.map((r) => [r.what, r.amount, r.balance]), [['Receipt', 200, 500], ['Payment', -100, 400]]);
  assert.equal((await payables(shop.store, { date: DAY })).totals.total, 300);
});

test('A payment to a supplier is voided by the owner or a supervisor, their own too, with a reason and only while its day is open', async () => {
  const shop = await withSupplier();
  await shop.run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('oil', 20, { unitCost: 100 })] });
  const pay = (who, more = {}) => shop.as(who).run(stock.paySupplier, { supplier: shop.supplier, ...shop.pay('Cash', 100), ...more });
  const undo = (who, payment, reason = 'Wrong supplier') => shop.as(who).run(stock.voidSupplierPayment, { payment: payment.id, reason });
  const own = await pay('owner');
  await refuses(undo('owner', own, ' '), /reason/i);
  shop.store.user = PEOPLE.owner;
  await assert.rejects(shop.store.batch([transition(own.id, 'Void', {})]), { status: 400 });
  await undo('owner', own);
  assert.deepEqual([(await shop.entry(own.id)).state, (await shop.entry(own.id)).VoidReason], ['Voided', 'Wrong supplier']);
  assert.equal((await payables(shop.store, { date: shop.day })).totals.total, 2000);

  const byBookkeeper = await pay('bookkeeper');
  for (const who of ['bookkeeper', 'clerk', 'cashier']) for (const payment of [byBookkeeper, await pay('supervisor')]) await assert.rejects(undo(who, payment), { status: 403 });
  await undo('supervisor', byBookkeeper);

  const [fromDrawer, byHand, later] = [await pay('owner', { fromDrawer: true }), await pay('owner'), await pay('owner')];
  await shop.run(till.closeShift, { counted: { cash: 900 } });
  await refuses(shop.store.batch([transition(fromDrawer.id, 'Void', { VoidReason: 'Late' })]), /The shift that paid this is closed/);
  await undo('owner', byHand);
  shop.goTo(addDays(DAY, 1), 1);
  await refuses(shop.store.batch([transition(later.id, 'Void', { VoidReason: 'Late' })]), /That day is finished/);
  await refuses(undo('owner', later), /That day is finished/);
});

test('Money from the drawer to a supplier, and its void, take a turn on the shift, so that neither can cross its close', async () => {
  const shop = await withSupplier();
  await shop.run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('oil', 10, { unitCost: 50 })] });
  const paid = await stock.paySupplier(shop.store, { supplier: shop.supplier, ...shop.pay('Cash', 100), fromDrawer: true }, shop.ctx());
  const withoutTurn = ({ steps }) => {
    const turns = new Set(steps.filter((step) => step.contentType === 'turn').map((step) => step.id));
    assert.equal(turns.size, 1);
    return shop.store.batch(steps.filter((step) => !turns.has(step.id)), { key: crypto.randomUUID() });
  };
  await refuses(withoutTurn(paid), /Take a turn on it first/);
  await shop.store.batch(paid.steps, { key: paid.key });
  const undone = await stock.voidSupplierPayment(shop.store, { payment: paid.result.id, reason: 'Wrong supplier' }, shop.ctx());
  await refuses(withoutTurn(undone), /Take a turn on it first/);
  await shop.store.batch(undone.steps, { key: undone.key });
  assert.equal((await shop.rows('supplierPayment'))[0].state, 'Voided');

  const byBank = await stock.paySupplier(shop.store, { supplier: shop.supplier, ...shop.pay('Cheque', 100, { chequeNumber: '1', bank: 'Rural Bank' }) }, shop.ctx());
  assert.deepEqual(byBank.steps.map((step) => step.contentType), ['supplierPayment'], 'no drawer, no turn');
});

test('A bill paid from two desks at the same moment is paid once', async () => {
  const shop = await withSupplier({});
  await shop.run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('oil', 5, { unitCost: 100 })] });
  const pay = () => stock.paySupplier(shop.store, { supplier: shop.supplier, ...shop.pay('Cash', 500) }, shop.ctx());
  const both = await Promise.all([pay(), pay()]);
  const answers = await Promise.allSettled(both.map(({ steps, key }) => shop.store.batch(steps, { key })));
  assert.deepEqual(answers.map((answer) => answer.reason?.status), [undefined, 409]);
  assert.equal((await payables(shop.store, { date: DAY })).totals.total, 0);
  await refuses(pay(), /Only PHP 0\.00 is owed/);
});

test('The purchase day is posted balanced, and posting it again adds nothing', async () => {
  const shop = await withSupplier({ chargesVat: true });
  await shop.run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('oil', 10, { unitCost: 112 })] });
  await shop.run(stock.paySupplier, { supplier: shop.supplier, ...shop.pay('Cheque', 500, { chequeNumber: '1' }) });
  await shop.run(stock.adjustStock, { reason: 'Damaged', lines: [shop.line('oil', -1)] });
  await shop.run(stock.postDay, { date: DAY });
  assert.deepEqual(await booksOf(shop.store), { 1050: -500, 1210: 1500, 1310: 120, 2010: -620, 3010: -600, 5020: 100 });
  assert.equal((await shop.run(stock.postDay, { date: DAY })).posted, false);
});

test('The reorder report leaves out what is already on order and suggests twice the reorder level', async () => {
  const shop = await openShop({ goods: { oil: { price: 160, cost: 100, opening: 3, reorder: 5 }, soap: { price: 20, cost: 10, opening: 4, reorder: 5 }, mug: { price: 50, cost: 30, opening: 9, reorder: 5 } } });
  shop.as('owner');
  const supplier = (await shop.run(stock.addSupplier, { name: 'Bohol Grocers' })).id;
  await shop.run(stock.receiveDelivery, { supplier, lines: [shop.line('oil', 1, { unitCost: 101.5 })] });
  await shop.run(stock.createOrder, { supplier, lines: [shop.line('soap', 12)], approvedBy: shop.staff.Owner });
  const { rows } = await reorder(shop.store);
  assert.equal(rows.length, 1);
  assert.deepEqual([rows[0].name, rows[0].qty, rows[0].suggested, rows[0].supplierName, rows[0].lastCost], ['oil', 4, 6, 'Bohol Grocers', 101.5]);
});

test('An order nobody received can be withdrawn; one that was partly received is closed instead', async () => {
  const shop = await withSupplier();
  const make = () => shop.run(stock.createOrder, { supplier: shop.supplier, lines: [shop.line('oil', 5)] });
  const [first, second] = [await make(), await make()];
  await refuses(shop.run(stock.receiveDelivery, { order: first.id, lines: [] }), /Only an approved order/);
  for (const order of [first, second]) await shop.run(stock.approveOrder, { order: order.id, approvedBy: shop.staff.Owner });
  await shop.run(stock.cancelOrder, { order: first.id, reason: 'Out of stock' });
  const line = (await shop.rows('purchaseLine', { Order: second.id }))[0];
  await shop.run(stock.receiveDelivery, { order: second.id, lines: [{ orderLine: line.id, qty: 2 }] });
  await refuses(shop.run(stock.cancelOrder, { order: second.id, reason: 'x' }), /Close the order instead/);
  await shop.run(stock.closeOrder, { order: second.id, reason: 'No more coming' });
  assert.deepEqual([(await shop.entry(first.id)).state, (await shop.entry(second.id)).state], ['Cancelled', 'Closed']);
});
