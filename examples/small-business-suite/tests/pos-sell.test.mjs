import test from 'node:test';
import assert from 'node:assert/strict';
import * as till from '../web/parts/pos/commands.mjs';
import { ticket } from '../web/parts/pos/reports.mjs';
import { openShop, refuses } from './pos-helper.mjs';

const lineOf = async (shop, sale) => (await shop.rows('saleLine', { Sale: sale })).sort((a, b) => a.LineNo - b.LineNo);

test('A sale paid by e-wallet and cash gives the right change, takes the stock out at average cost and keeps every figure', async () => {
  const shop = await openShop({ goods: { cola: { price: 78, cost: 65, opening: 10 } } });
  const sale = await shop.sell([shop.line('cola', 3)], { payments: [shop.pay('EWallet', 100, { reference: 'GC1' }), shop.pay('Cash', undefined, { tendered: 500 })] });
  assert.deepEqual([sale.total, sale.change, sale.onAccount], [234, 366, 0]);

  const [line] = await lineOf(shop, sale.id);
  assert.deepEqual([line.LineTotal, line.VatAmount, line.VatableSales, line.Cost, line.StockAfter], [234, 25.07, 208.93, 195, '7']);
  assert.deepEqual(await shop.onHand('cola'), { qty: 7, value: 455, average: 65 });
  const payments = (await shop.rows('payment', { Sale: sale.id })).sort((a, b) => a.Seq - b.Seq);
  assert.deepEqual(payments.map((p) => [p.Seq, p.Kind, p.MethodKind, p.Amount, p.Change ?? null]), [[1, 'Payment', 'EWallet', 100, null], [2, 'Payment', 'Cash', 134, 366]]);
  assert.equal((await shop.entry(sale.id)).state, 'Completed');
});

test('A payment that does not cover the total is refused, and only cash may be more', async () => {
  const shop = await openShop({ goods: { cola: { price: 78, cost: 65, opening: 10 } } });
  const sell = (payments) => shop.sell([shop.line('cola', 1)], { payments });
  await refuses(sell([shop.pay('Cash', undefined, { tendered: 50 })]), /PHP 28\.00 is still to be paid/);
  await refuses(sell([shop.pay('Card', 100, { reference: 'A1' })]), /Only PHP 78\.00 is left to pay/);
  await refuses(sell([shop.pay('EWallet', 78)]), /reference number/);
  await refuses(sell([]), /PHP 78\.00 is still to be paid/);
  await refuses(sell([shop.pay('OnCredit')]), /Choose the customer/);
  assert.equal((await shop.rows('sale')).length, 0);
  assert.equal((await shop.onHand('cola')).qty, 10);
});

test('The server refuses a sale whose total or payments do not match its lines, whatever the program sent', async () => {
  const shop = await openShop({ goods: { cola: { price: 78, cost: 65, opening: 10 } } });
  const built = await till.sell(shop.store, { lines: [shop.line('cola', 1)], payments: shop.cash() }, shop.ctx());
  const change = (type, more) => built.steps.map((step) => (step.contentType === type || step.transition === type ? { ...step, data: { ...step.data, ...more } } : step));
  await assert.rejects(shop.store.batch(change('Complete', { Total: 77 })), { status: 422 });
  await assert.rejects(shop.store.batch(change('payment', { Amount: 77 })), { status: 422 });
  await assert.rejects(shop.store.batch(change('saleLine', { StockQty: -2 })), { status: 422 });
  await shop.store.batch(built.steps, { key: built.key });
  assert.equal((await shop.rows('sale')).length, 1);
});

test('Sending the same sale again counts it once, with its key or without', async () => {
  const shop = await openShop({ goods: { cola: { price: 78, cost: 65, opening: 10 } } });
  const { steps, key } = await till.sell(shop.store, { lines: [shop.line('cola', 1)], payments: shop.cash() }, shop.ctx());
  await shop.store.batch(steps, { key });
  assert.equal((await shop.store.batch(steps, { key })).replayed, true);
  await assert.rejects(shop.store.batch(steps), { status: 409 });
  assert.equal((await shop.onHand('cola')).qty, 9);
});

test('A senior buying 1,120.00 of medicine pays 800.00 with no VAT in it, and the ID is needed', async () => {
  const shop = await openShop({ goods: { syrup: { price: 1120, cost: 700, opening: 5, medicine: true } } });
  await refuses(shop.sell([shop.line('syrup', 1)], { discount: { kind: 'Senior' } }), /ID number/);
  const sale = await shop.sell([shop.line('syrup', 1)], { discount: { kind: 'Senior', id: 'osca-1', name: 'L. Tabada' } });
  assert.equal(sale.total, 800);
  const [line] = await lineOf(shop, sale.id);
  assert.deepEqual([line.LessVat, line.StatutoryDiscount, line.ExemptSales, line.VatAmount, line.DiscountIds], [120, 200, 800, 0, 'OSCA-1']);
});

test('Basic goods get five percent with VAT left in, up to 2,500.00 of purchases a week for one ID', async () => {
  const goods = { rice: { price: 1000, cost: 800, opening: 9, basic: true, exempt: true }, oil: { price: 200, cost: 150, opening: 9, basic: true }, soda: { price: 50, cost: 40, opening: 9 } };
  const senior = { discount: { kind: 'Senior', id: 'OSCA-2' } };
  const first = await openShop({ goods });
  const small = await first.sell([first.line('rice', 1), first.line('oil', 1), first.line('soda', 1)], senior);
  assert.equal(small.total, 1190); // 1,200.00 of basic goods less 60.00, and the soda in full
  const lines = await lineOf(first, small.id);
  assert.deepEqual(lines.map((l) => [l.LineTotal, l.VatAmount, l.DiscountKind]), [[950, 0, 'Senior'], [190, 20.36, 'Senior'], [50, 5.36, 'None']]);

  const rest = await first.sell([first.line('rice', 2)], senior);
  assert.equal(rest.total, 1935); // 1,300.00 of the week is left, so 65.00 off 2,000.00
  assert.match(rest.warnings.join(' '), /used up.*at least 4 kinds/);
  assert.equal((await first.sell([first.line('oil', 1)], senior)).total, 200);
  await first.run(till.closeShift, { counted: { cash: 4325 } });
  first.goTo('2026-07-13');
  await first.open();
  assert.equal((await first.sell([first.line('oil', 1)], senior)).total, 190);

  const second = await openShop({ goods });
  assert.equal((await second.sell([second.line('rice', 3)], senior)).total, 2875);
});

test('A promo and a senior discount are never added together; the customer gets the lower price', async () => {
  const shop = await openShop({ goods: { syrup: { price: 112, cost: 70, opening: 9, medicine: true }, oil: { price: 100, cost: 70, opening: 9, basic: true } } });
  const discount = { kind: 'Senior', id: 'OSCA-3' };
  const more = { percentOff: 10, priceReason: 'Sale' };
  const sale = await shop.sell([shop.line('syrup', 1, more), shop.line('oil', 1, more)], { discount, approvedBy: shop.staff.Owner });
  const lines = await lineOf(shop, sale.id);
  assert.deepEqual(lines.map((l) => [l.DiscountKind, l.LineTotal]), [['Senior', 80], ['Promo', 90]]);
});

test('An amount off the whole ticket is spread over its lines to the last centavo', async () => {
  const shop = await openShop({ goods: { a: { price: 33.33, cost: 20, opening: 9 }, b: { price: 33.33, cost: 20, opening: 9 }, c: { price: 33.34, cost: 20, opening: 9 } } });
  const lines = ['a', 'b', 'c'].map((key) => shop.line(key, 1));
  await refuses(shop.sell(lines, { discount: { kind: 'Manual', amountOff: 10, reason: 'Regular' } }), /approval of the owner or a supervisor/);
  const sale = await shop.sell(lines, { discount: { kind: 'Manual', amountOff: 10, reason: 'Regular' }, approvedBy: shop.staff.Owner });
  assert.equal(sale.total, 90);
  const saved = await lineOf(shop, sale.id);
  assert.deepEqual(saved.map((l) => l.OtherDiscount), [3.33, 3.34, 3.33]);
});

test('A price below the list price needs a reason and someone who approves it', async () => {
  const shop = await openShop({ goods: { fan: { price: 1000, cost: 800, opening: 2 } } });
  await refuses(shop.sell([shop.line('fan', 1, { price: 900 })]), /Say why/);
  await refuses(shop.sell([shop.line('fan', 1, { price: 900, priceReason: 'Scratched' })]), /approval of the owner or a supervisor/);
  assert.equal((await shop.sell([shop.line('fan', 1, { price: 900, priceReason: 'Scratched' })], { approvedBy: shop.staff.Owner })).total, 900);
});

test('A case sold at its own price takes all its pieces from the stock', async () => {
  const shop = await openShop({ goods: { cola: { price: 18, cost: 13.6, opening: 48, units: [{ name: 'case of 24', factor: 24, price: 410 }] } } });
  const sale = await shop.sell([shop.line('cola', 1, { unit: 'case of 24' }), shop.line('cola', 2)]);
  assert.equal(sale.total, 446);
  assert.deepEqual(await shop.onHand('cola'), { qty: 22, value: 299.2, average: 13.6 });
});

test('Goods run out for the second line of the same ticket too, and a shop may choose to sell below zero with a warning', async () => {
  const goods = { cola: { price: 18, cost: 10, opening: 3 } };
  const strict = await openShop({ goods });
  await refuses(strict.sell([strict.line('cola', 2), strict.line('cola', 2)]), /1 on hand, 2 needed/);
  const easy = await openShop({ goods, belowZero: 'Warn' });
  const sale = await easy.sell([easy.line('cola', 5)]);
  assert.match(sale.warnings[0], /3 on hand, 5 needed/);
  assert.deepEqual(await easy.onHand('cola'), { qty: -2, value: -20, average: 10 });
});

test('A parked ticket keeps its price and number, and a dropped one stays on the list as cancelled', async () => {
  const shop = await openShop({ goods: { cola: { price: 78, cost: 65, opening: 10 } } });
  const parked = await shop.run(till.parkTicket, { label: 'Blue shirt', lines: [shop.line('cola', 2)] });
  const other = await shop.run(till.parkTicket, { label: 'Red shirt', lines: [shop.line('cola', 1)] });
  assert.equal((await shop.onHand('cola')).qty, 10);
  await shop.run(till.dropTicket, { ticket: other.id, reason: 'Left the shop' });
  await shop.run(till.sell, { ticket: parked.id, payments: shop.cash() });
  const sales = (await shop.rows('sale')).map((s) => [s.Number, s.state, s.Total ?? null]).sort();
  assert.deepEqual(sales, [['S-2026-000001', 'Completed', 156], ['S-2026-000002', 'Cancelled', null]]);
  await refuses(shop.run(till.sell, { ticket: parked.id, payments: shop.cash() }), /already finished/);
});

test('A sale is voided only while its shift is open and by a second person, and everything goes back', async () => {
  const shop = await openShop({ goods: { cola: { price: 78, cost: 65, opening: 10 }, oil: { price: 100, cost: 80, opening: 5, basic: true } } });
  const sale = await shop.sell([shop.line('cola', 3), shop.line('oil', 1)], { discount: { kind: 'Senior', id: 'OSCA-4' } });
  const input = { sale: sale.id, reason: 'Wrong size' };
  await assert.rejects(shop.run(till.voidSale, input), { status: 403 });
  await shop.as('supervisor').run(till.voidSale, input);
  assert.deepEqual([await shop.onHand('cola'), await shop.onHand('oil')], [{ qty: 10, value: 650, average: 65 }, { qty: 5, value: 400, average: 80 }]);
  assert.deepEqual((await shop.rows('payment', { Sale: sale.id })).map((p) => p.state), ['Voided']);
  assert.deepEqual((await shop.rows('basicGoodsUse')).map((u) => u.state), ['Voided']);

  const later = await shop.as('cashier').sell([shop.line('cola', 1)]);
  await shop.run(till.closeShift, { counted: { cash: 1078 } });
  await refuses(shop.as('supervisor').run(till.voidSale, { sale: later.id, reason: 'Late' }), /shift of this sale is closed/);
  await refuses(shop.as('cashier').sell([shop.line('cola', 1)]), /shift is closed/);
});

test('A ticket of 31 stocked lines is saved in one step and a longer one is refused with advice', async () => {
  const keys = Array.from({ length: 33 }, (_, i) => `g${i + 1}`);
  const shop = await openShop({ goods: Object.fromEntries(keys.map((key) => [key, { price: 10, cost: 8, opening: 5 }])) });
  await refuses(shop.sell(keys.map((key) => shop.line(key, 1))), /two tickets/);
  const sale = await shop.sell(keys.slice(0, 31).map((key) => shop.line(key, 1)));
  assert.equal(sale.total, 310);
  assert.equal((await shop.rows('saleLine')).length, 31);
});

test('A shop that is not registered for VAT sells without VAT in the price', async () => {
  const shop = await openShop({ vat: false, goods: { cola: { price: 112, cost: 65, opening: 10 }, syrup: { price: 100, cost: 70, opening: 5, medicine: true } } });
  const sale = await shop.sell([shop.line('cola', 1), shop.line('syrup', 1)], { discount: { kind: 'PWD', id: 'PWD-1' } });
  assert.equal(sale.total, 192);
  const lines = await lineOf(shop, sale.id);
  assert.deepEqual(lines.map((l) => [l.VatAmount, l.LessVat, l.LineTotal]), [[0, 0, 112], [0, 0, 80]]);
});

test('The printed ticket holds the shop, every line, the VAT, the payments and the change, and says what it is not', async () => {
  const shop = await openShop({ goods: { cola: { price: 78, cost: 65, opening: 10 }, rice: { price: 52, cost: 44, opening: 50, exempt: true, unit: 'kilo' } } });
  const sale = await shop.sell([shop.line('cola', 2), shop.line('rice', 2.5)], { payments: [shop.pay('Cash', undefined, { tendered: 300 })] });
  const paper = await ticket(shop.store, { sale: sale.id });
  assert.deepEqual([paper.notice, paper.number, paper.business.name, paper.cashier], ['Not an official receipt', 'S-2026-000001', 'Aling Nena General Store', 'Joy Salcedo']);
  assert.deepEqual(paper.lines.map((l) => [l.description, l.qty, l.total, l.vatClass]), [['cola', 2, 156, 'V'], ['rice', 2.5, 130, 'E']]);
  assert.deepEqual([paper.totals.vatable, paper.totals.vat, paper.totals.exempt, paper.totals.total, paper.change, paper.items], [139.29, 16.71, 130, 286, 14, 3]);
});
