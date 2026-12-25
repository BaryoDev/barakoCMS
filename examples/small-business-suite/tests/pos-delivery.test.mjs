import test from 'node:test';
import assert from 'node:assert/strict';
import { openShop, refuses, DAY } from './pos-helper.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { deliveryPapers } from '../web/parts/pos/reports.mjs';
import { sellNoted } from '../web/parts/pos/screens/noted.mjs';
import { fromHeld, isNewSale, toInput } from '../web/parts/pos/screens/ticket.mjs';

const GOODS = { rice: { price: 50, cost: 40, opening: 100, unit: 'kilo' }, soap: { price: 112, cost: 60, opening: 20 } };
const DELIVERY = { to: ' 12 Mabini Street, Sample Town ', on: '2026-07-08', note: 'Call first' };

async function shopWithCustomer() {
  const shop = await openShop({ goods: GOODS });
  const customer = await shop.add('customer', { LastName: 'Digal', FirstName: 'Marites', Address: 'Loboc', CreditLimit: 5000 });
  shop.as('cashier');
  return { shop, customer };
}

test('A sale for delivery keeps where, when and how, and the goods leave the stock when it is saved', async () => {
  const { shop, customer } = await shopWithCustomer();
  const { sale } = await shop.sell([shop.line('soap', 2)], { customer, delivery: DELIVERY });
  const { DeliverTo, DeliverOn, DeliveryNote, state } = await shop.entry(sale);
  assert.deepEqual([DeliverTo, DeliverOn, DeliveryNote, state], ['12 Mabini Street, Sample Town', '2026-07-08', 'Call first', 'Completed']);
  assert.equal((await shop.onHand('soap')).qty, 18);
});

test('A sale for delivery needs a named customer, an address and a real day', async () => {
  const { shop, customer } = await shopWithCustomer();
  await refuses(shop.sell([shop.line('soap', 1)], { delivery: DELIVERY }), /Choose the customer/);
  await refuses(shop.sell([shop.line('soap', 1)], { customer, delivery: { to: ' ' } }), /address/);
  await refuses(shop.sell([shop.line('soap', 1)], { customer, delivery: { to: 'Loboc', on: 'tomorrow' } }), /day of the delivery/);
  const made = await till.sell(shop.store, { lines: [shop.line('soap', 1)], payments: shop.cash() }, shop.ctx());
  shop.store.user = shop.user;
  await refuses(shop.store.batch(made.steps.map((step) => (step.contentType === 'sale' ? { ...step, data: { ...step.data, DeliverTo: 'Loboc' } } : step))), /customer these goods are delivered to/);
});

test('A held sale keeps its delivery until it is finished', async () => {
  const { shop, customer } = await shopWithCustomer();
  const { id } = await shop.run(till.parkTicket, { label: 'Marites', customer, delivery: DELIVERY, lines: [shop.line('soap', 1)] });
  assert.equal((await shop.entry(id)).DeliverOn, '2026-07-08');
  await shop.run(till.sell, { ticket: id, delivery: { ...DELIVERY, on: '2026-07-09' }, payments: shop.cash() });
  assert.deepEqual([(await shop.entry(id)).DeliverOn, (await shop.entry(id)).DeliveryNote], ['2026-07-09', 'Call first']);
});

test('A held sale can be taken home after all', async () => {
  const { shop, customer } = await shopWithCustomer();
  const { id } = await shop.run(till.parkTicket, { label: 'Marites', customer, delivery: DELIVERY, lines: [shop.line('soap', 1)] });
  await refuses(shop.run(till.sell, { ticket: id, delivery: null, payments: shop.cash() }), /held for a delivery/);
  const ticket = { ...fromHeld({ ...await shop.entry(id), id }, []), delivery: null };
  const { sale } = await shop.run(sellNoted, { ...toInput(ticket), ticket: id, asNew: isNewSale(ticket), payments: shop.cash() });
  assert.deepEqual([(await shop.entry(id)).state, (await shop.entry(sale)).state, (await shop.entry(sale)).DeliverTo], ['Cancelled', 'Completed', undefined]);
});

test('The papers of a delivery have the code of each item, how it is paid and when it is due', async () => {
  const { shop, customer } = await shopWithCustomer();
  const { sale } = await shop.sell([shop.line('rice', 10), shop.line('soap', 1)], { customer, delivery: DELIVERY, dueDate: '2026-07-20', payments: [shop.pay('Cash', 100), shop.pay('OnCredit')] });
  const paper = await deliveryPapers(shop.store, { sale });
  assert.deepEqual(paper.lines.map((line) => [line.code, line.description, line.qty, line.unit, line.price, line.total]), [['T-1', 'rice', 10, 'kilo', 50, 500], ['T-2', 'soap', 1, 'piece', 112, 112]]);
  assert.deepEqual([paper.customer, paper.address, paper.deliverOn, paper.note, paper.date, paper.terms, paper.due], ['Digal, Marites', '12 Mabini Street, Sample Town', '2026-07-08', 'Call first', DAY, 'Part cash, part on credit', '2026-07-20']);
  const cash = await shop.sell([shop.line('soap', 1)], { customer, delivery: DELIVERY });
  assert.equal((await deliveryPapers(shop.store, cash)).terms, 'Cash');
});
