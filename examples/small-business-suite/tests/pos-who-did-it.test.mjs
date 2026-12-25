// Who did it, who agreed and how much: in Activity, on the page of a sale and a customer, and on the papers.
import test from 'node:test';
import assert from 'node:assert/strict';
import { create } from '../web/parts/inventory/commands/common.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { deliveryPapers, ticket } from '../web/parts/pos/reports.mjs';
import { returnNoted, sellNoted, voidNoted } from '../web/parts/pos/screens/noted.mjs';
import { readSale } from '../web/parts/pos/screens/sale.mjs';
import { paidRows } from '../web/parts/pos/screens/slip.mjs';
import { salesTitle } from '../web/parts/hotel/screens/customer-view.mjs';
import { activity } from '../web/parts/shared/activity.mjs';
import { submit, workAs } from '../web/demo/shop.mjs';
import { namedFromStaff } from '../web/shell/connect.mjs';
import { unbroken } from '../web/shell/print.mjs';
import { DAY, PEOPLE, openShop } from './pos-helper.mjs';

const GOODS = { soap: { price: 170, cost: 90, opening: 50 } };
const listed = async (shop, options = {}) => (await activity(shop.store, { from: DAY, to: DAY, ...options })).rows;
const told = ({ action, name, approvedBy, detail }) => [action, name, approvedBy, detail];

/** As the screen does it: the cashier asks, and the change is sent under the sign-in of the supervisor who agrees. */
async function voidAt(shop, sale) {
  const { Total, Number: number } = await shop.entry(sale);
  const luis = shop.staff.Supervisor;
  const log = { action: 'Sale voided', subject: `Sale ${number}`, id: sale, reason: 'Wrong customer', approvedBy: luis, detail: `PHP ${Total}.00` };
  await workAs(shop.store, PEOPLE.supervisor, () => submit(shop.store, voidNoted, { sale, reason: 'Wrong customer', voidedBy: luis, by: luis, log }, shop.ctx()));
}

test('A void names the cashier who did it and the supervisor who agreed, in Activity and on the page of the sale', async () => {
  const shop = await openShop({ goods: GOODS });
  const { sale } = await shop.sell([shop.line('soap', 1)]);
  await voidAt(shop, sale);
  const [note] = await shop.rows('auditNote');
  assert.equal(note.Staff, shop.staff.Supervisor, 'the server lets nobody write a note in the name of somebody else');
  const rows = (await listed(shop)).filter(({ action }) => action === 'Sale voided');
  assert.deepEqual(rows.map(told), [['Sale voided', 'Joy Salcedo', 'Luis Amper', 'PHP 170.00. Reason: Wrong customer']]);
  assert.equal((await listed(shop, { staff: shop.staff.Cashier, action: 'Sale voided' })).length, 1, 'the filter goes by who did it');
  const { notes } = await readSale(shop.store, sale);
  assert.deepEqual(notes.map(({ by, approver }) => [by, approver]), [['Joy Salcedo', 'Luis Amper']]);
});

test('A discount and goods taken back are told with the amount, also when their note has none', async () => {
  const shop = await openShop({ goods: GOODS });
  const agreed = { approvedBy: shop.staff.Supervisor, by: shop.staff.Cashier };
  const promo = { action: 'Discount given at the till', subject: 'Sale', reason: 'Regular', approved: 'Discount', detail: '10% off' };
  const { sale } = await shop.run(sellNoted, { ...agreed, lines: [shop.line('soap', 2)], payments: shop.cash(), discount: { kind: 'Promo', percentOff: 10, reason: 'Regular' }, log: [promo] });
  const [line] = await shop.rows('saleLine', { Sale: sale });
  await shop.run(returnNoted, { ...agreed, sale, reason: 'Cracked', lines: [{ line: line.id, qty: 1 }], refunds: shop.cash(), log: { action: 'Goods taken back', subject: 'Sale', reason: 'Cracked', approved: 'Return', detail: '1 soap.' } });
  const rows = (await listed(shop)).filter(({ action }) => [promo.action, 'Goods taken back'].includes(action));
  assert.deepEqual(rows.map(told), [
    ['Goods taken back', 'Joy Salcedo', 'Luis Amper', '1 soap, PHP 153.00. Reason: Cracked'], [promo.action, 'Joy Salcedo', 'Luis Amper', '10% off, PHP 34.00. Reason: Regular'],
  ]);
});

test('A shift that did not add up has one name in Activity, also where an earlier edition wrote another', async () => {
  const shop = await openShop({ goods: GOODS });
  await shop.run(till.closeShift, { counted: { cash: 980 }, note: 'Twenty short' });
  shop.shift = null;
  await shop.open(980);
  const second = shop.shift;
  await shop.run(till.closeShift, { counted: { cash: 970 }, note: 'Ten short' });
  const old = (await shop.store.list('auditNote', { where: { SubjectId: second } }))[0];
  await shop.store.batch([{ ...create('auditNote', shop.luck.id(), { ...old.data, SubjectId: 'an-older-shift', Action: 'Shift closed with a difference' }) }]);
  const { rows, actions } = await activity(shop.store, { from: DAY, to: DAY, action: 'Shift closed over or short' });
  assert.equal(rows.length, 3);
  assert.deepEqual(actions.filter((action) => action.startsWith('Shift')), ['Shift closed over or short']);
});

test('The page of a customer counts one sale and one return, and leaves a voided sale out', () => {
  const sales = [{ state: 'Completed', Total: 1359.04 }, { state: 'Completed', Kind: 'Return', Total: -35 }, { state: 'Voided', Total: 420 }];
  assert.equal(salesTitle(sales), '1 sale and 1 return, 1,324.04 in all');
  assert.equal(salesTitle(sales.slice(0, 1)), '1 sale, 1,359.04 in all');
  assert.equal(salesTitle(sales.slice(2)), '0 sales, 0.00 in all');
});

test('On the slip of a sale on account what was paid later comes off the account, so the payments add up to the total', async () => {
  const shop = await openShop({ goods: GOODS });
  const customer = await shop.add('customer', { LastName: 'Dayless', FirstName: 'Nilo', CreditLimit: 2000 });
  const { sale } = await shop.sell([shop.line('soap', 1)], { customer, payments: [shop.pay('OnCredit')] });
  await shop.run(till.collect, { sale, ...shop.pay('Cash', 100) });
  const shown = async () => paidRows((await ticket(shop.store, { sale })).payments).map((p) => [p.kind, Boolean(p.isLater), Number(p.amount)]);
  assert.deepEqual(await shown(), [['OnAccount', false, 70], ['Payment', true, 100]]);
  await voidAt(shop, sale);
  assert.deepEqual(await shown(), [['OnAccount', false, 70], ['Payment', true, 100]]);
});

test('The sales order names who made the sale and who agreed to its discount, and stays open where nobody had to', async () => {
  const shop = await openShop({ goods: GOODS });
  const customer = await shop.add('customer', { LastName: 'Limtuaco', FirstName: 'Bea', CreditLimit: 10000 });
  const delivery = { to: 'Purok 3, Loay', on: DAY };
  const { sale } = await shop.sell([shop.line('soap', 2)], { customer, delivery, discount: { kind: 'Promo', amountOff: 40, reason: 'Regular' }, approvedBy: shop.staff.Supervisor });
  const plain = await shop.sell([shop.line('soap', 1)], { customer, delivery });
  const [agreed, alone] = await Promise.all([deliveryPapers(shop.store, { sale }), deliveryPapers(shop.store, { sale: plain.sale })]);
  assert.deepEqual([agreed.cashier, agreed.approvedBy, alone.cashier, alone.approvedBy], ['Joy Salcedo', 'Luis Amper', 'Joy Salcedo', '']);
});

test('A second cashier on the staff list does not become the cashier of the practice copy', async () => {
  const shop = await openShop({ goods: GOODS });
  await shop.add('staff', { Name: 'Aaron Abad', Position: 'Cashier' });
  const people = Object.values(PEOPLE).map(({ id, name, roles }) => ({ id, name, role: roles[0] }));
  const reversed = { list: async (...query) => (await shop.store.list(...query)).reverse() };
  for (const store of [shop.store, reversed]) {
    const named = await namedFromStaff(store, people);
    assert.deepEqual(named.filter(({ role }) => role === 'Cashier').map(({ name }) => name), ['Joy Salcedo']);
  }
});

test('On paper a code and an amount inside a text are kept on one line', () => {
  const kept = (text) => [unbroken(text)].flat().filter((part) => typeof part !== 'string').map((part) => part.props.children);
  assert.deepEqual(kept('PHP 42.80, RR-2026-00011. Reason: Dented'), ['PHP 42.80', 'RR-2026-00011']);
  assert.deepEqual(kept('Sale S-2026-000227'), ['S-2026-000227']);
  assert.deepEqual(kept('Shift SH-00014, value -PHP 69.30'), ['SH-00014', '-PHP 69.30']);
  assert.equal(unbroken('Walk-in, VAT-exempt and 10% off'), 'Walk-in, VAT-exempt and 10% off');
});
