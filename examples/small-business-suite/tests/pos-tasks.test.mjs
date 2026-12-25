// What a cashier, a supervisor and the office need to see after the sale: whose money, who agreed, until when, and where a sale is.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as till from '../web/parts/pos/commands.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { dayFor } from '../web/parts/pos/screens/report-data.mjs';
import { salesNumbered, isNumberLike } from '../web/parts/pos/screens/sale-data.mjs';
import { readSale } from '../web/parts/pos/screens/sale.mjs';
import { factsOf, lineColumns, linesOnPaper, noteColumns, notesOnPaper } from '../web/parts/pos/screens/sale-paper.mjs';
import { dueFor } from '../web/parts/pos/screens/sell-pay.mjs';
import { justNote, parkNoted, sellNoted } from '../web/parts/pos/screens/noted.mjs';
import { EMPTY, addLine, changeLine, fromHeld, loweredLog, takeOffLine, toInput } from '../web/parts/pos/screens/ticket.mjs';
import { activity } from '../web/parts/shared/activity.mjs';
import { allDiscounts } from '../web/parts/shared/discount-register.mjs';
import { cellValue } from '../web/shell/csv.mjs';
import { DAY, PEOPLE, openShop } from './pos-helper.mjs';

const GOODS = { cola: { price: 112, cost: 56, opening: 20 }, syrup: { price: 112, cost: 60, opening: 10, medicine: true } };

test('A cashier sees the day of their own drawer, without what the goods cost', async () => {
  const shop = await openShop({ goods: GOODS });
  await shop.sell([shop.line('cola', 2)]);
  shop.as('owner');
  await shop.run(till.openShift, { drawer: 'Second', cashier: shop.staff.Owner, openingCash: 0, businessDate: DAY });
  const second = (await shop.rows('shift', { Drawer: 'Second' }))[0].id;
  await till.sell(shop.store, { lines: [shop.line('cola', 1)], payments: shop.cash(), cashier: shop.staff.Owner }, { ...shop.ctx(), shift: second }).then(({ steps }) => shop.store.batch(steps));

  const own = await dayFor(shop.store, PEOPLE.cashier, { date: DAY, cashier: shop.staff.Owner });
  assert.deepEqual([own.isOwn, own.total, own.sales, own.shifts.map((s) => s.cashier)], [true, 224, 1, ['Joy Salcedo']]);
  for (const hidden of ['cost', 'profit', 'margin', 'noCost']) assert.equal(Object.hasOwn(own, hidden), false, hidden);
  assert.equal(own.cash, null, 'the cash of all drawers is not theirs');

  for (const who of ['owner', 'supervisor', 'bookkeeper']) {
    const all = await dayFor(shop.store, PEOPLE[who], { date: DAY, cashier: null });
    // Three cola for 336.00 with 36.00 of VAT, bought for 168.00.
    assert.deepEqual([all.isOwn, all.total, all.cost, all.profit, all.shifts.length], [false, 336, 168, 132, 2], who);
  }
  const stranger = await dayFor(shop.store, { id: 'u-nobody', roles: ['Cashier'] }, { date: DAY, cashier: null });
  assert.deepEqual(stranger, { isOwn: true, isLinked: false });
});

const show = (columns, row) => Object.fromEntries(columns.map((c) => [c.key, cellValue(c, row)]));

test('A sale shows the old price, who agreed to the new one, and what was taken off before it was paid', async () => {
  const shop = await openShop({ goods: GOODS });
  const note = (id) => ({ action: 'Line taken off a sale', subject: 'syrup', id, reason: 'Changed her mind', approvedBy: shop.staff.Owner, detail: '1 piece syrup at 112.00' });
  let ticket = { ...EMPTY, lines: [{ key: 'a', item: shop.items.cola, qty: '1', price: '100.00', priceReason: 'Dented' }, { key: 'b', item: shop.items.syrup, qty: '1' }] };
  await shop.run(justNote, { by: shop.staff.Cashier, log: note('0f000000-0000-4000-8000-000000000001') });
  ticket = { ...ticket, ...takeOffLine(ticket, 'b', '0f000000-0000-4000-8000-000000000001') };
  const log = [{ action: 'Price changed at the till', subject: 'cola', reason: 'Dented', approved: 'Discount', detail: '1 piece: 100.00 in place of 112.00' }];
  const sold = await shop.run(sellNoted, { ...toInput(ticket), payments: shop.cash(), approvedBy: shop.staff.Owner, by: shop.staff.Cashier, log });

  const data = await readSale(shop.store, sold.id);
  const [line] = data.lines.map((row) => show(linesOnPaper(data.lines), row));
  assert.deepEqual([line.UnitPrice, line.ListPrice, line.PriceReason, line.approver], [100, 112, 'Dented', 'Nena Bautista']);
  const notes = data.notes.map((row) => show(notesOnPaper(data.notes), row));
  assert.deepEqual(notes.map((n) => [n.Action, n.Reason, n.by, n.approver]), [
    ['Line taken off a sale', 'Changed her mind', 'Joy Salcedo', 'Nena Bautista'], ['Price changed at the till', 'Dented', 'Joy Salcedo', 'Nena Bautista'],
  ]);
  // On the screen the same is said in fewer columns.
  assert.equal(show(lineColumns(data.lines), data.lines[0]).changed, '112.00 in the list. Dented. Approved by Nena Bautista');
  const [off] = data.notes.map((row) => show(noteColumns(data.notes), row));
  assert.deepEqual([off.Action, off.Reason, off.by], ['Line taken off a sale. 1 piece syrup at 112.00', 'Changed her mind', 'Joy Salcedo. Approved by Nena Bautista']);
  assert.ok(factsOf(data, 'Joy Salcedo', () => '').some(([label, text]) => label === 'Cashier' && text === 'Joy Salcedo'));

  const plain = await shop.sell([shop.line('cola', 1)]);
  const usual = await readSale(shop.store, plain.id);
  assert.deepEqual([usual.notes, [...lineColumns(usual.lines), ...linesOnPaper(usual.lines)].some((c) => ['changed', 'ListPrice', 'approver'].includes(c.key))], [[], false]);
});

test('What was taken off a sale is still found after it was held twice and finished as a new sale', async () => {
  const shop = await openShop({ goods: GOODS });
  const lines = [{ key: 'a', item: shop.items.cola, qty: '1' }];
  const first = await shop.run(parkNoted, { ...toInput({ ...EMPTY, lines, sale: '0f000000-0000-4000-8000-000000000002' }), label: 'Blue shirt' });
  assert.equal(first.id, '0f000000-0000-4000-8000-000000000002');
  await shop.run(justNote, { by: shop.staff.Cashier, log: { action: 'Line taken off a sale', subject: 'syrup', id: first.id, reason: 'Too dear', approvedBy: shop.staff.Owner } });
  const held = async (id) => fromHeld(await shop.entry(id).then((sale) => ({ ...sale, id })), []);
  const second = await shop.run(parkNoted, { ...toInput(await held(first.id)), ticket: first.id, label: 'Blue shirt' });
  assert.notEqual(second.id, first.id);
  const sold = await shop.run(sellNoted, { ...toInput(await held(second.id)), ticket: second.id, asNew: true, payments: shop.cash() });
  assert.equal([first.id, second.id].includes(sold.id), false);
  assert.deepEqual((await readSale(shop.store, sold.id)).notes.map((n) => [n.Subject, n.approver]), [['syrup', 'Nena Bautista']]);
});

test('A sale emptied line by line leaves nothing for the next customer, neither its id nor its approval', () => {
  const ticket = { ...EMPTY, lines: [{ key: 'a' }, { key: 'b' }], sale: 's-1', approval: 'x', approved: '12' };
  const one = { ...ticket, ...takeOffLine(ticket, 'a', 'other') };
  assert.deepEqual([one.sale, one.approval, one.lines.length], ['s-1', 'x', 1]);
  const none = { ...one, ...takeOffLine(one, 'b', 'other') };
  assert.deepEqual([none.sale, none.approval, none.approved, none.lines.length], ['', '', '', 0]);
});

const typed = (qty) => ({ ...EMPTY, lines: [{ key: 'a', item: 'cola', name: 'Cola', unitName: 'bottle', first: 112, qty }], current: 'a' });
const correct = (ticket, ...amounts) => amounts.reduce((now, qty) => ({ ...now, ...changeLine(now, 'a', { qty }) }), ticket);

test('A lower quantity on a line is one entry from the most there was to the last, and none when it ends as high', () => {
  const said = (ticket) => loweredLog(ticket).map((one) => [one.action, one.subject, one.detail]);
  const entry = (detail) => [['Quantity lowered on a sale', 'Cola', detail]];
  assert.deepEqual(said(correct(typed('5'), '2')), entry('Cola: from 5 to 2 bottle at 112.00. PHP 336.00 less'));
  assert.deepEqual(said(correct(typed('5'), '2', '4')), entry('Cola: from 5 to 4 bottle at 112.00. PHP 112.00 less'));
  assert.deepEqual(said(correct(typed('5'), '2', '3', '1')), entry('Cola: from 5 to 1 bottle at 112.00. PHP 448.00 less'));
  assert.deepEqual(said(correct(typed('5'), '2', '6', '4')), entry('Cola: from 6 to 4 bottle at 112.00. PHP 224.00 less'));
  for (const ends of [['2', '5'], ['2', '5.000'], ['2', '7'], ['8'], []]) assert.deepEqual(said(correct(typed('5'), ...ends)), [], ends.join());
  const lowered = correct(typed('5'), '2');
  const option = { item: 'cola', name: 'Cola', unitName: 'bottle', price: 112, qty: '3' };
  assert.deepEqual(said({ ...lowered, ...addLine(lowered, option, 'b') }), [], 'scanned again up to what it was');
  assert.deepEqual(said({ ...lowered, ...changeLine(lowered, 'a', { price: '100.00' }) }), entry('Cola: from 5 to 2 bottle at 100.00. PHP 300.00 less'));
  assert.deepEqual(said({ ...lowered, ...takeOffLine(lowered, 'a') }), []);
});

test('A lowered quantity is in the activity with the cashier who did it, whether the sale is paid, held by one and paid by another, or cancelled', async () => {
  const shop = await openShop({ goods: GOODS });
  const line = (qty) => ({ ...typed('5'), lines: [{ ...typed('5').lines[0], item: shop.items.cola }], ...correct({ ...typed('5'), lines: [{ ...typed('5').lines[0], item: shop.items.cola }] }, qty) });
  const by = shop.staff.Cashier;
  const sold = await shop.run(sellNoted, { ...toInput(line('2')), payments: shop.cash(), by, log: loweredLog(line('2')) });
  const held = await shop.run(parkNoted, { ...toInput(line('3')), label: 'Blue shirt', by, log: loweredLog(line('3')) });
  const again = fromHeld({ ...await shop.entry(held.id), id: held.id }, []);
  assert.deepEqual(loweredLog(again), [], 'what was held is already listed');
  await shop.run(justNote, { by, log: [{ action: 'Sale cancelled before payment', subject: 'Sale', reason: 'Left' }, ...loweredLog(line('1'))] });

  const { rows } = await activity(shop.store, { from: '2020-01-01', to: '2099-12-31' });
  const lowered = rows.filter((row) => row.action === 'Quantity lowered on a sale');
  assert.equal(lowered.length, 3);
  assert.ok(lowered.every((row) => row.name === 'Joy Salcedo' && row.approvedBy === ''));
  assert.deepEqual(lowered.map((row) => row.detail).sort(), ['Cola: from 5 to 1 bottle at 112.00. PHP 448.00 less', 'Cola: from 5 to 2 bottle at 112.00. PHP 336.00 less', 'Cola: from 5 to 3 bottle at 112.00. PHP 224.00 less']);
  assert.deepEqual((await readSale(shop.store, sold.id)).notes.map((n) => n.Action), ['Quantity lowered on a sale']);
  assert.deepEqual(rows.filter((row) => row.action === 'Sale cancelled before payment').map((row) => row.place), [null], 'there is no sale to open');
});

test('A long sale with every line lowered can still be paid, and its corrections then stand in one entry', async () => {
  const goods = Object.fromEntries(Array.from({ length: 27 }, (_, i) => [`thing${i}`, { price: 10, cost: 5, opening: 20 }]));
  const shop = await openShop({ goods });
  let ticket = { ...EMPTY, lines: Object.entries(shop.items).filter(([name]) => name.startsWith('thing')).map(([name, item]) => ({ key: name, item, name, unitName: 'piece', first: 10, qty: '3' })) };
  assert.equal(ticket.lines.length, 27);
  for (const { key } of ticket.lines) ticket = { ...ticket, ...changeLine(ticket, key, { qty: '1' }) };
  const sold = await shop.run(sellNoted, { ...toInput(ticket), payments: shop.cash(), by: shop.staff.Cashier, log: loweredLog(ticket) });
  const { notes } = await readSale(shop.store, sold.id);
  assert.equal(notes.length, 1);
  for (const { name } of ticket.lines) assert.ok(notes[0].Detail.includes(`${name}: from 3 to 1 piece at 10.00. PHP 20.00 less`), name);
});

test('A sale on account is due after the days of the customer, and after the days of the shop when there are none', async () => {
  const shop = await openShop({ goods: GOODS });
  const catalog = { settings: { CreditDays: 15 } };
  const thirty = await shop.add('customer', { LastName: 'Digal', CreditLimit: 5000, DaysToPay: 30 });
  const same = await shop.add('customer', { LastName: 'Lao', CreditLimit: 5000, DaysToPay: 0 });
  const old = await shop.add('customer', { LastName: 'Uy', CreditLimit: 5000 });
  const [settings] = await shop.rows('shopSetting');
  await shop.store.update(settings.id, { CreditDays: 15 });
  // 6 July 2026 and 30 days is 5 August; and 15 days is 21 July.
  for (const [customer, days, due] of [[thirty, 30, '2026-08-05'], [same, 0, '2026-07-06'], [old, null, '2026-07-21']]) {
    assert.equal(dueFor({ ctx: { businessDate: DAY }, account: { days }, catalog }), due);
    const sale = await shop.sell([shop.line('cola', 1)], { customer, payments: [shop.pay('OnCredit')] });
    assert.equal((await shop.entry(sale.id)).DueDate, due);
  }
  // Entered for 1 July: 31 July.
  assert.equal(dueFor({ ctx: { businessDate: '2026-07-01' }, account: { days: 30 }, catalog }), '2026-07-31');
});

test('A sale is found by its number, or its last digits, whatever day it was made', async () => {
  const shop = await openShop({ goods: GOODS });
  const first = await shop.sell([shop.line('cola', 1)]);
  await shop.run(till.closeShift, { counted: { cash: 1112 }, count: { 1000: 1, 100: 1, 10: 1, 1: 2 } });
  shop.goTo(addDays(DAY, 40));
  await shop.open();
  await shop.sell([shop.line('cola', 2)]);
  const { Number: number } = await shop.entry(first.id);
  assert.match(number, /^S-2026-000001$/);
  for (const typed of [number, ` ${number.toLowerCase()} `, '1', '000001', 's-1']) {
    assert.equal(isNumberLike(typed), true, typed);
    const found = await salesNumbered(shop.store, typed, shop.day);
    assert.deepEqual(found.map((row) => [row.id, row.BusinessDate, Number(row.total.toString())]), [[first.id, DAY, 112]], typed);
  }
  assert.deepEqual(await salesNumbered(shop.store, '77', shop.day), []);
  for (const name of ['Digal', 'Maria 2', '']) assert.equal(isNumberLike(name), false, name);
});

test('The discount register of a shop holds the senior sale of the till with its ID, and who approved another discount', async () => {
  const shop = await openShop({ goods: GOODS });
  await shop.sell([shop.line('syrup', 1)], { discount: { kind: 'Senior', id: 'OSCA-1', name: 'Corazon Pena' }, payments: [shop.pay('Cash')] });
  await shop.sell([shop.line('cola', 1)], { discount: { kind: 'Manual', amountOff: 12, reason: 'Dented' }, approvedBy: shop.staff.Owner, payments: [shop.pay('Cash')] });
  const v = await allDiscounts(shop.store, { from: DAY, to: DAY });
  assert.equal(v.rows.length, 2);
  // 112.00 with VAT is 100.00 without; 20 percent of it is 20.00, so 80.00 is paid.
  const [senior, other] = v.rows;
  assert.deepEqual([senior.where, senior.kind, senior.ids, senior.names, senior.gross, senior.lessVat, senior.discount, senior.total], ['Till', 'Senior', 'OSCA-1', 'Corazon Pena', 112, 12, 20, 80]);
  assert.deepEqual([other.kind, other.discount, other.approvedBy], ['Manual', 12, 'Nena Bautista']);
  assert.deepEqual(v.totals.map((t) => [t.kind, t.count, t.discount]), [['Senior', 1, 20], ['Manual', 1, 12]]);
  assert.equal(v.saysVat, true);
});
