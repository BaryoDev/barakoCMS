// Approvals at the till, goods put aside for a layaway, and what a parked ticket keeps. The same rules on a real server are in pos-guards-server.test.mjs.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as till from '../web/parts/pos/commands.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import { listAll } from '../web/parts/inventory/commands/common.mjs';
import { openShop, refuses } from './pos-helper.mjs';

const FAN = { fan: { price: 1000, cost: 800, opening: 2 } };
const promo = (percentOff) => ({ discount: { kind: 'Promo', percentOff, reason: 'Fiesta' } });

/** The approval given while the ticket is rung up, before it is paid. */
async function agreedBefore(shop, lines, more) {
  const id = shop.luck.id();
  const input = { id, lines, ...more };
  const { steps, result } = await withApproval(till.approveCut, shop)(shop.store, { ...input, approvedBy: shop.staff.Supervisor }, shop.ctx());
  assert.equal(steps.length, 0);
  return { input: { ...input, approval: result.id }, amount: result.amount };
}

test('An approval given while the ticket is rung up covers it up to its amount, and names who gave it', async () => {
  const shop = await openShop({ goods: FAN });
  const { input, amount } = await agreedBefore(shop, [shop.line('fan', 1)], promo(10));
  assert.equal(amount, 100);
  await refuses(shop.run(till.sell, { ...input, lines: [shop.line('fan', 2)], payments: shop.cash() }), /approval is for PHP 100\.00 off, and this ticket now takes off PHP 200\.00/);
  const sale = await shop.run(till.sell, { ...input, payments: shop.cash() });
  assert.equal(sale.id, input.id);
  const [line] = await shop.rows('saleLine', { Sale: sale.id });
  assert.deepEqual([line.LineTotal, line.Reduced, line.Approval, line.ApprovedBy], [900, 100, input.approval, shop.staff.Supervisor]);
});

test('An approval for one sale does not serve another', async () => {
  const shop = await openShop({ goods: FAN });
  const { input } = await agreedBefore(shop, [shop.line('fan', 1)], promo(10));
  await refuses(shop.run(till.sell, { ...input, id: shop.luck.id(), payments: shop.cash() }), /approval of the owner or a supervisor/);
});

test('A parked ticket keeps its price and its approval, and loses the approval when it is parked again', async () => {
  const shop = await openShop({ goods: FAN });
  const { input } = await agreedBefore(shop, [shop.line('fan', 1)], promo(10));
  const parked = await shop.run(till.parkTicket, { ...input, label: 'Blue dress' });
  const again = await shop.run(till.parkTicket, { ...input, id: undefined, ticket: parked.id, label: 'Blue dress' });
  await refuses(shop.run(till.sell, { ticket: again.id, payments: shop.cash() }), /approval of the owner or a supervisor/);
  const next = await agreedBefore(shop, [shop.line('fan', 1)], promo(10));
  const kept = await shop.run(till.parkTicket, { ...next.input, label: 'Red dress' });
  const fan = await shop.store.get(shop.items.fan);
  shop.store.user = { id: 'u-nena', roles: ['Owner'] };
  await shop.store.update(fan.id, { ...fan.data, Price: 1200 });
  assert.equal((await shop.run(till.sell, { ticket: kept.id, payments: shop.cash() })).total, 900);
});

test('Goods put aside for a layaway are not sold to somebody else', async () => {
  const shop = await openShop({ goods: { tv: { price: 9000, cost: 7000, opening: 1 } } });
  const customer = await shop.add('customer', { LastName: 'Pacatang' });
  const held = await shop.run(till.startLayaway, { customer, lines: [shop.line('tv', 1)], deposit: shop.pay('Cash', 500) });
  await refuses(shop.sell([shop.line('tv', 1)]), /tv: 1 on hand, but 1 put aside for a layaway/);
  assert.equal((await shop.run(till.releaseLayaway, { sale: held.id, payments: shop.cash() })).total, 9000);
});

test('A shop that sells below zero is warned that the goods are put aside', async () => {
  const shop = await openShop({ goods: { tv: { price: 9000, cost: 7000, opening: 2 } }, belowZero: 'Warn' });
  const customer = await shop.add('customer', { LastName: 'Pacatang' });
  await shop.run(till.startLayaway, { customer, lines: [shop.line('tv', 1)] });
  assert.deepEqual((await shop.sell([shop.line('tv', 1)])).warnings, []);
  assert.match((await shop.sell([shop.line('tv', 1)])).warnings.join(), /1 on hand, but 1 put aside/);
});

test('Goods on a layaway are handed over although the item is no longer sold', async () => {
  const shop = await openShop({ goods: FAN });
  const customer = await shop.add('customer', { LastName: 'Pacatang' });
  const held = await shop.run(till.startLayaway, { customer, lines: [shop.line('fan', 1)], deposit: shop.pay('Cash', 500) });
  const fan = await shop.store.get(shop.items.fan);
  shop.store.user = { id: 'u-nena', roles: ['Owner'] };
  await shop.store.update(fan.id, { ...fan.data, Inactive: true });
  await refuses(shop.sell([shop.line('fan', 1)]), /no longer sold/);
  assert.equal((await shop.run(till.releaseLayaway, { sale: held.id, payments: shop.cash() })).total, 1000);
});

test('Each refund has an approval of its own, and a layaway deposit goes back as a deposit', async () => {
  const shop = await openShop({ goods: FAN });
  const customer = await shop.add('customer', { LastName: 'Pacatang' });
  const held = await shop.run(till.startLayaway, { customer, lines: [shop.line('fan', 1)], deposit: shop.pay('Cash', 500) });
  await shop.run(till.addLayawayDeposit, { sale: held.id, ...shop.pay('Cash', 300) });
  await shop.run(till.cancelLayaway, { sale: held.id, reason: 'Moved away', approvedBy: shop.staff.Owner, refunds: shop.cash() });
  const back = (await listAll(shop.store, 'payment', { where: { Sale: held.id } })).filter((row) => row.Kind === 'DepositReturn');
  assert.deepEqual(back.map((row) => row.Amount).sort(), [300, 500]);
  assert.equal(new Set(back.map((row) => row.Approval)).size, 2);
  const closed = await shop.run(till.closeShift, { counted: { cash: 1000 } });
  assert.equal(closed.overShort, 0);
});

test('A cashier cannot name a supervisor and send the approval alone', async () => {
  const shop = await openShop({ goods: FAN });
  await assert.rejects(shop.store.batch((await till.approveCut(shop.store, { id: shop.luck.id(), lines: [shop.line('fan', 1)], ...promo(10), approvedBy: shop.staff.Owner }, shop.ctx())).steps), { status: 403 });
});
