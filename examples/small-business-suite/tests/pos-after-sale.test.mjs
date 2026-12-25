import test from 'node:test';
import assert from 'node:assert/strict';
import { withApproval } from '../web/parts/shared/approval.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { customerCredit, customerStatement, layaways, receivables, returnsAndVoids, salesByDay } from '../web/parts/pos/reports.mjs';
import { stockOnHand } from '../web/parts/inventory/reports.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { layawayNoted } from '../web/parts/pos/screens/noted.mjs';
import { fromHeld, toInput } from '../web/parts/pos/screens/ticket.mjs';
import { DAY, openShop, refuses } from './pos-helper.mjs';

const lines = async (shop, sale) => (await shop.rows('saleLine', { Sale: sale })).sort((a, b) => a.LineNo - b.LineNo);
const back = (shop, sale, wanted, more = {}) => shop.run(till.returnGoods, { sale, reason: 'Changed their mind', approvedBy: shop.staff.Owner, lines: wanted, refunds: shop.cash(), ...more });

test('Three pieces returned one at a time give back exactly what was paid for the three', async () => {
  const shop = await openShop({ goods: { mug: { price: 100, cost: 60, opening: 10 } } });
  const sale = await shop.sell([shop.line('mug', 3, { amountOff: 10 })], { approvedBy: shop.staff.Owner });
  assert.equal(sale.total, 290);
  const [line] = await lines(shop, sale.id);
  const given = [];
  for (let i = 0; i < 3; i++) given.push((await back(shop, sale.id, [{ line: line.id, qty: 1 }])).total);
  assert.deepEqual(given, [96.67, 96.66, 96.67]);
  assert.deepEqual(await shop.onHand('mug'), { qty: 10, value: 600, average: 60 });
  assert.equal((await shop.entry(sale.id)).state, 'Returned');
  await refuses(back(shop, sale.id, [{ line: line.id, qty: 1 }]), /Only a finished sale/);
  assert.equal((await salesByDay(shop.store, { from: DAY, to: DAY })).total.total, 0);
});

test('No more than what was sold can come back, by the program or straight to the server', async () => {
  const shop = await openShop({ goods: { mug: { price: 100, cost: 60, opening: 10 } } });
  const sale = await shop.sell([shop.line('mug', 2)]);
  const [line] = await lines(shop, sale.id);
  await refuses(back(shop, sale.id, [{ line: line.id, qty: 3 }]), /Only 2 of mug/);
  const { steps } = await withApproval(till.returnGoods, shop)(shop.store, { sale: sale.id, reason: 'x', approvedBy: shop.staff.Owner, lines: [{ line: line.id, qty: 2 }], refunds: shop.cash() }, shop.ctx());
  await back(shop, sale.id, [{ line: line.id, qty: 1 }]);
  await assert.rejects(shop.store.batch(steps), { status: 422 });
  assert.equal((await shop.onHand('mug')).qty, 9);
});

test('Damaged goods are paid back but do not return to the shelf, and their cost stays a cost', async () => {
  const shop = await openShop({ goods: { bulb: { price: 95, cost: 68, opening: 10 } } });
  const sale = await shop.sell([shop.line('bulb', 2)]);
  const [line] = await lines(shop, sale.id);
  await back(shop, sale.id, [{ line: line.id, qty: 1, damaged: true }]);
  assert.equal((await shop.onHand('bulb')).qty, 8);
  const { total } = await salesByDay(shop.store, { from: DAY, to: DAY });
  assert.deepEqual([total.sold, total.returned, total.total, total.cost], [190, 95, 95, 136]);
});

test('A senior gets back the 80.00 paid, not the 112.00 on the shelf, and the discount is taken back', async () => {
  const shop = await openShop({ goods: { syrup: { price: 112, cost: 70, opening: 9, medicine: true } } });
  const sale = await shop.sell([shop.line('syrup', 2)], { discount: { kind: 'Senior', id: 'OSCA-9' } });
  const [line] = await lines(shop, sale.id);
  const slip = await back(shop, sale.id, [{ line: line.id, qty: 1 }]);
  assert.equal(slip.total, 80);
  const [returned] = await lines(shop, slip.id);
  assert.deepEqual([returned.LineTotal, returned.VatAmount, returned.DiscountBack, returned.DiscountKind], [-80, 0, 20, 'Senior']);
});

test('A refund goes back against the payments it came from and never over them', async () => {
  const shop = await openShop({ goods: { mug: { price: 100, cost: 60, opening: 10 } } });
  const sale = await shop.sell([shop.line('mug', 2)], { payments: [shop.pay('Card', 150, { reference: 'A1' }), shop.pay('Cash', 50)] });
  const [line] = await lines(shop, sale.id);
  await refuses(back(shop, sale.id, [{ line: line.id }], { refunds: [shop.pay('Cash', 100)] }), /PHP 100\.00 is still to be paid/);
  const slip = await back(shop, sale.id, [{ line: line.id }], { refunds: [shop.pay('Cash', 200)] });
  const refunds = (await shop.rows('payment', { Sale: slip.id })).sort((a, b) => a.Seq - b.Seq);
  assert.deepEqual(refunds.map((p) => [p.Kind, p.MethodKind, p.Amount]), [['Refund', 'Cash', 150], ['Refund', 'Cash', 50]]);
  assert.equal(new Set(refunds.map((p) => p.RefundOf)).size, 2);
});

test('A credit sale is owed until it is collected, oldest first, and the money counts only once', async () => {
  const shop = await openShop({ goods: { rice: { price: 50, cost: 40, opening: 100 } } });
  const customer = await shop.add('customer', { LastName: 'Digal', FirstName: 'Marites', CreditLimit: 1000 });
  const credit = (qty, more) => shop.sell([shop.line('rice', qty)], { customer, payments: [shop.pay('OnCredit')], ...more });
  const first = await credit(6, { dueDate: '2026-05-31' });
  await credit(8);
  await refuses(credit(7), /PHP 50\.00 over the credit limit.*needs the approval/);

  const owed = await receivables(shop.store, { date: DAY });
  assert.equal(owed.rows.length, 1);
  assert.deepEqual([owed.rows[0].name, owed.totals.total, owed.totals.days60, owed.totals.notDue], ['Digal, Marites', 700, 300, 400]);
  assert.deepEqual(owed.rows[0].sales.map((s) => s.due), ['2026-05-31', addDays(DAY, 15)]);

  const paid = await shop.run(till.collect, { customer, ...shop.pay('Cash', 450, { tendered: 500 }) });
  assert.deepEqual([paid.change, paid.left, paid.payments.length], [50, 250, 2]);
  const late = await till.collect(shop.store, { customer, ...shop.pay('Cash') }, shop.ctx());
  await shop.run(till.collect, { customer, ...shop.pay('Cash') });
  await refuses(shop.store.batch(late.steps), /Only 0 is still owed on this sale/);
  assert.equal((await receivables(shop.store, { date: DAY })).totals.total, 0);
  await refuses(shop.run(till.collect, { customer, ...shop.pay('Cash') }), /Nothing is owed/);

  const statement = await customerStatement(shop.store, { customer });
  assert.deepEqual(statement.rows.map((r) => [r.what, r.amount]), [['Sale', 300], ['Sale', 400], ['Payment', -300], ['Payment', -150], ['Payment', -250]]);
  assert.equal(statement.closing, 0);
  assert.equal((await shop.entry(first.id)).state, 'Completed');
});

test('Two sales on account at the same moment cannot pass the credit limit together', async () => {
  const shop = await openShop({ goods: { sack: { price: 150, cost: 100, opening: 50 } } });
  const customer = await shop.add('customer', { LastName: 'Digal', CreditLimit: 1000 });
  const credit = (qty) => till.sell(shop.store, { customer, lines: [shop.line('sack', qty)], payments: [shop.pay('OnCredit')] }, shop.ctx());
  const both = await Promise.all([credit(4), credit(4)]);
  const answers = await Promise.allSettled(both.map(({ steps, key }) => shop.store.batch(steps, { key })));
  assert.deepEqual(answers.map((answer) => answer.status), ['fulfilled', 'rejected']);
  assert.match(answers[1].reason.message, /200 over the credit limit of 1000/);
  await refuses(credit(4), /PHP 200\.00 over the credit limit/);
  const { steps, key } = await credit(2);
  await shop.store.batch(steps, { key });
  assert.equal((await receivables(shop.store, { date: DAY })).totals.total, 900);
  assert.deepEqual(await customerCredit(shop.store, { customer }), { limit: 1000, owed: 900, left: 100, capped: false });
});

test('Goods returned from a sale on account lower what is owed before any money is given back', async () => {
  const shop = await openShop({ goods: { rice: { price: 100, cost: 80, opening: 50 } } });
  const customer = await shop.add('customer', { LastName: 'Digal', CreditLimit: 5000 });
  const sale = await shop.sell([shop.line('rice', 10)], { customer, payments: [shop.pay('OnCredit')] });
  await shop.run(till.collect, { sale: sale.id, ...shop.pay('Cash', 600) });
  const [line] = await lines(shop, sale.id);
  const slip = await back(shop, sale.id, [{ line: line.id, qty: 5 }]);
  assert.deepEqual([slip.total, slip.offAccount, slip.refunded], [500, 400, 100]);
  assert.equal((await receivables(shop.store, { date: DAY })).totals.total, 0);
});

test('A layaway keeps the goods and the price, takes deposits, and is released when the rest is paid', async () => {
  const shop = await openShop({ goods: { fan: { price: 1290, cost: 980, opening: 3 } } });
  const customer = await shop.add('customer', { LastName: 'Pacatang' });
  await refuses(shop.run(till.startLayaway, { lines: [shop.line('fan', 1)] }), /Choose the customer/);
  const held = await shop.run(till.startLayaway, { customer, lines: [shop.line('fan', 1)], deposit: shop.pay('Cash', 500) });
  assert.equal(held.left, 790);
  await refuses(shop.run(till.addLayawayDeposit, { sale: held.id, ...shop.pay('Cash', 800) }), /Only 790\.00 is left/);
  await shop.run(till.addLayawayDeposit, { sale: held.id, ...shop.pay('Cash', 290) });
  const [onHand] = (await stockOnHand(shop.store)).rows;
  assert.deepEqual([onHand.qty, onHand.reserved], [3, 1]);
  assert.deepEqual((await layaways(shop.store)).totals, { total: 1290, paid: 790, left: 500 });
  assert.equal((await salesByDay(shop.store, { from: DAY, to: DAY })).rows.length, 0);

  const item = await shop.entry(shop.items.fan);
  shop.store.user = { id: 'u-nena', roles: ['Owner'] };
  const { state, ...data } = item;
  await shop.store.update(shop.items.fan, { ...data, Price: 1500 });
  const done = await shop.run(till.releaseLayaway, { sale: held.id, payments: shop.cash() });
  assert.equal(done.total, 1290);
  assert.deepEqual((await shop.rows('payment', { Sale: held.id })).map((p) => [p.Kind, p.Amount]).sort(), [['Deposit', 290], ['Deposit', 500], ['Payment', 500]]);
  assert.equal((await shop.onHand('fan')).qty, 2);
});

test('A cancelled layaway gives every deposit back', async () => {
  const shop = await openShop({ goods: { fan: { price: 1290, cost: 980, opening: 3 } } });
  const customer = await shop.add('customer', { LastName: 'Pacatang' });
  const held = await shop.run(till.startLayaway, { customer, lines: [shop.line('fan', 1)], deposit: shop.pay('Cash', 500) });
  await refuses(shop.run(till.cancelLayaway, { sale: held.id, reason: 'No longer needed', refunds: shop.cash() }), /approval of the owner or a supervisor/);
  await refuses(shop.run(till.cancelLayaway, { sale: held.id, reason: 'No longer needed', approvedBy: shop.staff.Owner }), /deposit of PHP 500\.00/);
  assert.equal((await shop.run(till.cancelLayaway, { sale: held.id, reason: 'No longer needed', approvedBy: shop.staff.Owner, refunds: shop.cash() })).refunded, 500);
  assert.equal((await shop.entry(held.id)).state, 'Cancelled');
  assert.equal((await layaways(shop.store)).rows.length, 0);
});

test('Returns and voids are listed with who approved them and why', async () => {
  const shop = await openShop({ goods: { mug: { price: 100, cost: 60, opening: 10 } } });
  const [first, second] = [await shop.sell([shop.line('mug', 2)]), await shop.sell([shop.line('mug', 1)])];
  const [line] = await lines(shop, first.id);
  await back(shop, first.id, [{ line: line.id, qty: 1 }]);
  await shop.as('owner').run(till.voidSale, { sale: second.id, reason: 'Twice by mistake', voidedBy: shop.staff.Owner });
  const { returns, voids, totals } = await returnsAndVoids(shop.store, { from: DAY, to: DAY });
  assert.deepEqual(returns.map((r) => [r.number, r.amount, r.approvedBy, r.reason]), [['S-2026-000003', 100, 'Nena Bautista', 'Changed their mind']]);
  assert.deepEqual(voids.map((r) => [r.number, r.amount, r.approvedBy, r.reason]), [['S-2026-000002', 100, 'Nena Bautista', 'Twice by mistake']]);
  assert.deepEqual(totals, { returns: 100, voids: 100 });
});

test('The last piece is sold or put aside, never both, when two tills save together', async () => {
  const shop = await openShop({ goods: { fan: { price: 1290, cost: 980, opening: 3 } } });
  const customer = await shop.add('customer', { LastName: 'Pacatang' });
  const sale = await till.sell(shop.store, { lines: [shop.line('fan', 2)], payments: shop.cash() }, shop.ctx());
  const second = await till.startLayaway(shop.store, { customer, lines: [shop.line('fan', 2)], deposit: shop.pay('Cash', 100) }, shop.ctx());
  const held = await shop.run(till.startLayaway, { customer, lines: [shop.line('fan', 2)], deposit: shop.pay('Cash', 500) });
  shop.store.user = shop.user;
  await refuses(shop.store.batch(sale.steps), /2 of fan are put aside for a layaway/);
  await refuses(shop.store.batch(second.steps), /Only 1 of these can be put aside: 3 on hand, 2 already put aside/);
  const [kept] = await shop.rows('reservation', { Sale: held.id });
  assert.deepEqual([kept.state, kept.Qty], ['Held', 2]);
  await refuses(shop.store.batch([{ op: 'transition', id: kept.id, transition: 'Release' }]), /still open/);

  await shop.sell([shop.line('fan', 1)]);
  await shop.run(till.releaseLayaway, { sale: held.id, payments: shop.cash() });
  assert.deepEqual([(await shop.entry(kept.id)).state, (await shop.onHand('fan')).qty, (await shop.onHand('fan')).value], ['Released', 0, 0]);
});

test('Goods of a cancelled layaway can be sold again', async () => {
  const shop = await openShop({ goods: { fan: { price: 1290, cost: 980, opening: 1 } } });
  const customer = await shop.add('customer', { LastName: 'Pacatang' });
  const held = await shop.run(till.startLayaway, { customer, lines: [shop.line('fan', 1)] });
  await refuses(shop.sell([shop.line('fan', 1)]), /put aside for a layaway/);
  await shop.run(till.cancelLayaway, { sale: held.id, reason: 'No longer needed' });
  await shop.sell([shop.line('fan', 1)]);
  assert.equal((await shop.onHand('fan')).qty, 0);
});

test('A held sale that becomes a layaway is dropped with it, and the layaway has an approval of its own', async () => {
  const shop = await openShop({ goods: { fan: { price: 1290, cost: 980, opening: 3 } } });
  const customer = await shop.add('customer', { LastName: 'Pacatang' });
  const cut = { discount: { kind: 'Manual', amountOff: 90, reason: 'Regular customer' }, approvedBy: shop.staff.Supervisor };
  const held = await shop.run(till.parkTicket, { label: 'Fan', customer, lines: [shop.line('fan', 1)], ...cut });
  const ticket = await shop.entry(held.id);
  const input = { ...toInput(fromHeld({ ...ticket, id: held.id }, [])), ticket: held.id, by: shop.staff.Cashier, pickUpBy: '2026-07-20' };
  await refuses(shop.run(layawayNoted, input), /approval/);
  const made = await shop.run(layawayNoted, { ...input, approvedBy: shop.staff.Supervisor });
  assert.equal(made.total, 1200);
  assert.deepEqual([(await shop.entry(held.id)).state, (await shop.entry(made.id)).state, (await shop.entry(made.id)).PickUpBy], ['Cancelled', 'Open', '2026-07-20']);
});
