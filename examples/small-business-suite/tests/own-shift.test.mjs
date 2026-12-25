// A shift for late entries can be open beside the one of today. Money of today never goes into it by accident, and the owner sees that it came late.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as books from '../web/parts/books/commands.mjs';
import { CODES } from '../web/parts/books/chart.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { salesByCashier, ticket } from '../web/parts/pos/reports.mjs';
import { ownShifts, isLateShift, lateWords } from '../web/parts/shared/own-shift.mjs';
import { openLateShift } from '../web/shell/closed-shift.mjs';
import { openShop } from './pos-helper.mjs';

const TODAY = '2026-07-07';
const openOf = async (shop) => (await shop.store.list('shift', { state: 'Open' })).map((entry) => ({ ...entry.data, id: entry.id, createdAt: entry.createdAt }));

/** The supervisor has the shift of today and one for late entries of the day before, opened in this order or the other. */
async function withBoth(lateFirst) {
  const shop = await openShop({ goods: { fan: { price: 1120, cost: 700, opening: 10 } }, packageName: 'full', openingCash: null });
  shop.as('supervisor');
  shop.goTo(TODAY);
  const late = async () => openLateShift(Object.assign(shop.store, { user: shop.user }), { from: crypto.randomUUID(), day: '2026-07-06', now: shop.clock.now });
  const normal = async () => (await shop.run(till.openShift, { drawer: 'Store', openingCash: 5000, businessDate: TODAY })).id;
  const ids = {};
  for (const which of lateFirst ? ['late', 'today'] : ['today', 'late']) ids[which] = await (which === 'late' ? late() : normal());
  return { shop, ...ids };
}

for (const lateFirst of [false, true]) {
  test(`With a late shift opened ${lateFirst ? 'before' : 'after'} the one of today, a sale, a payment, a refund, a supplier payment and a voucher go into today's`, async () => {
    const { shop, today, late } = await withBoth(lateFirst);
    const open = await openOf(shop);
    assert.equal(open.length, 2);
    const chosen = ownShifts(open, shop.staff.Supervisor);
    assert.deepEqual([chosen.own.id, chosen.late.map((shift) => shift.id)], [today, [late]]);

    shop.shift = chosen.own.id;
    shop.day = chosen.own.BusinessDate;
    const customer = await shop.add('customer', { LastName: 'Digal', CreditLimit: 5000 });
    const supplier = await shop.add('supplier', { Name: 'Wholesaler' });
    const by = { approvedBy: shop.staff.Supervisor };
    const { id: sold } = await shop.sell([shop.line('fan', 1)]);
    await shop.sell([shop.line('fan', 1)], { customer, payments: [shop.pay('OnCredit')] });
    await shop.run(till.collect, { customer, method: shop.methods.Cash, amount: 300 });
    await shop.run(till.returnGoods, { sale: sold, lines: 'all', reason: 'Broken', refunds: shop.cash(), ...by });
    await shop.run(stock.paySupplier, { supplier, method: 'Cash', amount: 200, fromDrawer: true, advance: true, ...by });
    await shop.run(books.payVoucher, { payee: 'Corner store', purpose: 'Water', paidFrom: 'Cash', account: CODES.supplies, amount: 100, ...by });
    const kept = {};
    for (const type of ['sale', 'payment', 'supplierPayment', 'cashVoucher']) kept[type] = await shop.rows(type);
    assert.deepEqual(Object.values(kept).map((rows) => rows.length), [3, 4, 1, 1]);
    assert.deepEqual(kept.payment.map((row) => row.Kind).sort(), ['OnAccount', 'Payment', 'Payment', 'Refund']);
    for (const row of Object.values(kept).flat()) assert.equal(row.Shift, today);
    for (const row of [...kept.sale, ...kept.payment, ...kept.supplierPayment]) assert.equal(row.BusinessDate, TODAY);
  });
}

test('With only a late shift open there is no shift for new money, and the night shift stays the own one after midnight', () => {
  const shift = (more) => ({ id: crypto.randomUUID(), Cashier: 'joy', BusinessDate: '2026-07-06', OpenedAt: '2026-07-06T14:00:00Z', ...more });
  const [night, late, sent] = [shift(), shift({ OpenedAt: '2026-07-06T16:30:00Z' }), shift({ Approval: 'a' })];
  assert.deepEqual([night, late, sent].map(isLateShift), [false, true, true]);
  assert.equal(ownShifts([late, sent], 'joy').own, null);
  assert.equal(ownShifts([late, sent], 'joy').late.length, 2);
  assert.equal(ownShifts([late, night, sent], 'joy').own, night);
  assert.equal(ownShifts([night], 'mia').own, null);
  assert.equal(ownShifts([night], undefined).own, null);
});

test('A shift entered after its day says so, also when it was written by hand with an earlier time', async () => {
  const { shop, late, today } = await withBoth(false);
  const open = await openOf(shop);
  const words = (id) => lateWords(open.find((shift) => shift.id === id));
  assert.equal(words(today), '');
  assert.match(words(late), /^Late: for .*6.*2026.*, entered .*7/);
  assert.match(lateWords({ ...open.find((shift) => shift.id === late), OpenedAt: '2026-07-06T01:00:00Z' }), /^Late: /);
});

test('A sale that the supervisor enters for the cashier shows both names, and the server says who typed it', async () => {
  const shop = await openShop({ goods: { fan: { price: 1120, cost: 700, opening: 10 } } });
  await shop.sell([shop.line('fan', 1)]);
  shop.as('supervisor');
  const { id } = await shop.sell([shop.line('fan', 2)], { cashier: shop.staff.Cashier, EnteredBy: 'u-joy' });
  const sale = await shop.entry(id);
  assert.deepEqual([sale.Cashier, sale.EnteredBy], [shop.staff.Cashier, 'u-luis']);
  const name = async (who) => (await shop.store.get(shop.staff[who])).data.Name;
  const both = `${await name('Cashier')}, entered by ${await name('Supervisor')}`;
  assert.equal((await ticket(shop.store, { sale: id })).cashier, both);
  const { rows, total } = await salesByCashier(shop.store, { from: shop.day, to: shop.day });
  assert.deepEqual(rows.map((row) => [row.name, row.total]), [[both, 2240], [await name('Cashier'), 1120]]);
  assert.equal(total.total, 3360);
});
