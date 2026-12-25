// One credit limit for the front desk and the till: what is owed at either counts at both.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as hotel from '../web/parts/hotel/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { customerCredit } from '../web/parts/pos/reports.mjs';
import { DAY, openShop } from './pos-helper.mjs';

const TOMORROW = '2026-07-07';

/** A shop and a hotel in one, with one customer who may owe 1,500 and a room at 1,000 a night. */
async function both() {
  const shop = await openShop({ packageName: 'full', goods: { sack: { price: 150, cost: 100, opening: 50 } } });
  const roomType = await shop.add('roomType', { Name: 'Standard', Use: 'Guest', Capacity: 2 });
  const rate = await shop.add('roomRate', { RoomType: roomType, Name: 'Normal', RoomOnly: 1000 });
  const room = await shop.add('room', { Code: '101', RoomType: roomType });
  const customer = await shop.add('customer', { LastName: 'Digal', CreditLimit: 1500, DaysToPay: 7 });
  shop.as('owner');
  const { booking } = await shop.run(hotel.book, { customer: { id: customer }, rooms: [{ room, rate }], arrival: DAY, departure: TOMORROW });
  shop.as('cashier');
  return {
    shop, customer, booking, owner: shop.staff.Owner,
    charge: (more = {}) => shop.run(hotel.takePayment, { booking, method: shop.pay('OnCredit').method, amount: 1000, ...more }),
    buy: (qty, more = {}) => shop.sell([shop.line('sack', qty)], { customer, payments: [shop.pay('OnCredit')], ...more }),
  };
}

test('A stay on account leaves less to buy on account at the till', async () => {
  const { shop, customer, charge, buy } = await both();
  await charge();
  assert.deepEqual(await customerCredit(shop.store, { customer }), { limit: 1500, owed: 1000, left: 500, capped: false });
  await assert.rejects(buy(4), /PHP 100\.00 over the credit limit/);
  await buy(3);
  assert.equal((await customerCredit(shop.store, { customer })).owed, 1450);
});

test('A sale on account leaves less for a stay, and the customer\'s own days to pay give the due date', async () => {
  const { shop, buy, charge, owner } = await both();
  const { sale } = await buy(4);
  assert.equal((await shop.entry(sale)).DueDate, '2026-07-13');
  shop.as('cashier');
  await assert.rejects(charge(), /PHP 100\.00 over the credit limit/);
  await charge({ approvedBy: owner });
});

test('What a merged entry owes counts for the one that stays', async () => {
  const { shop, customer, buy } = await both();
  const old = await shop.add('customer', { LastName: 'Digal', CreditLimit: 5000 });
  await shop.run(till.sell, { customer: old, lines: [shop.line('sack', 8)], payments: [shop.pay('OnCredit')] });
  shop.as('owner');
  await shop.run(hotel.mergeCustomers, { keep: customer, merge: old, reason: 'Same person' });
  shop.as('cashier');
  assert.equal((await customerCredit(shop.store, { customer })).owed, 1200);
  await assert.rejects(buy(3), /PHP 150\.00 over the credit limit/);
});

test('An owner at the till is told of the credit limit too, and passes it only by saying so', async () => {
  const { shop, buy, owner } = await both();
  const { sale } = await buy(9);
  shop.as('owner');
  await assert.rejects(buy(2), /PHP 150\.00 over the credit limit.*needs the approval/);
  const over = await buy(2, { approvedBy: owner });
  const given = await shop.rows('approval', { Subject: over.sale });
  assert.deepEqual(given.map(({ Action, Amount, ApprovedBy }) => [Action, Amount, ApprovedBy]), [['Credit', 150, owner]]);
  assert.notEqual(over.sale, sale);
});

test('The owner takes goods back without naming anyone else, and a cashier cannot', async () => {
  const { shop, owner } = await both();
  const back = async () => shop.run(till.returnGoods, { sale: (await shop.sell([shop.line('sack', 1)])).id, reason: 'Torn', lines: 'all', refunds: [shop.pay('Cash')] });
  shop.as('cashier');
  await assert.rejects(back(), /needs the approval of the owner or a supervisor/);
  shop.as('owner');
  const { id } = await back();
  const [refund] = await shop.rows('payment', { Kind: 'Refund' });
  assert.equal(refund.ApprovedBy, owner);
  assert.equal((await shop.entry(id)).ApprovedBy, owner);
});
