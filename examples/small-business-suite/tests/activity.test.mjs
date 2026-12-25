// Reports, Activity: everything that costs the business money is listed once, whether or not a note was written with it.
import test from 'node:test';
import assert from 'node:assert/strict';
import { run } from '../web/engine/run.mjs';
import { CODES } from '../web/parts/books/chart.mjs';
import * as books from '../web/parts/books/commands.mjs';
import * as building from '../web/parts/construction/commands.mjs';
import * as hotelCommands from '../web/parts/hotel/commands.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { activity } from '../web/parts/shared/activity.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import { newBusiness } from './books-helper.mjs';
import { signedProject } from './construction-helper.mjs';
import { CLERK, Hotel, OWNER, day, senior } from './hotel-helper.mjs';
import { DAY, openShop } from './pos-helper.mjs';

const SETUP = ['Tax and discount rates set'];
const listed = async (store, from, to) => (await activity(store, { from, to })).rows.filter((row) => !SETUP.includes(row.action));
const countOf = (rows) => rows.reduce((sums, { action }) => ({ ...sums, [action]: (sums[action] ?? 0) + 1 }), {});

/** Runs a hotel command as an earlier edition did, that wrote no note with it. */
const withoutNote = (hotel) => async (name, input) => {
  const plain = async (...given) => {
    const made = await hotelCommands[name](...given);
    return { ...made, steps: made.steps.filter((step) => step.contentType !== 'auditNote') };
  };
  return (await run(hotel.store, withApproval(plain, { give: (steps) => hotel.approve(steps) }), input, hotel.ctx)).result;
};

/** What a front desk can do to a booking that takes money off it. */
async function busyDay(hotel, act) {
  const stay = await hotel.book({ nights: 4, rooms: ['101', '102'], customer: { LastName: 'Lim', FirstName: 'Ana' } });
  await act('applyDiscount', { booking: stay, discount: senior() });
  await act('shortenStay', { booking: stay, departure: day(3), reason: 'Called home' });
  await act('removeRoom', { booking: stay, room: hotel.ids['102'], reason: 'One room is enough' });
  const [gone, missing] = [await hotel.book({ from: 5, nights: 2, rooms: ['102'] }), await hotel.book({ from: 0, nights: 1, rooms: ['201'], checkInNow: false })];
  await act('cancelBooking', { booking: gone, reason: 'The trip was put off' });
  await hotel.nextDay(1);
  await act('markNoShow', { booking: missing, reason: 'Did not answer the phone' });
}

test('A discount, a shorter stay, a room less, a cancellation and a no-show are each listed once, with who, why and how much', async () => {
  const hotel = await Hotel.open();
  await busyDay(hotel, (name, input) => hotel.do(name, input));
  const rows = await listed(hotel.store, day(0), day(1));
  assert.deepEqual(countOf(rows), { 'Discount given': 1, 'Stay made shorter': 1, 'Room taken off': 1, 'Booking cancelled': 1, 'No show': 1 });
  assert.ok(rows.every((row) => row.name === OWNER.name && row.place[0] === 'hotel-bill'), JSON.stringify(rows));
  assert.match(rows.find((row) => row.action === 'Discount given').detail, /Senior.*PHP [\d,.]+ off/);
  assert.match(rows.find((row) => row.action === 'Booking cancelled').detail, /The trip was put off/);
});

test('What an earlier edition did without a note is listed as well', async () => {
  const hotel = await Hotel.open();
  await busyDay(hotel, withoutNote(hotel));
  assert.equal((await hotel.store.list('auditNote')).length, 0);
  const rows = await listed(hotel.store, day(0), day(1));
  assert.deepEqual(countOf(rows), { 'Discount given': 1, 'Charge taken off': 2, 'Booking cancelled': 1, 'No show': 1 });
  assert.ok(rows.every((row) => row.name === OWNER.name && row.subject.startsWith('Bill ')), JSON.stringify(rows));
  assert.match(rows.find((row) => row.action === 'No show').detail, /PHP 2,240\.00 of charges taken off.*Did not answer the phone/);
});

test('Payments that are voided or given back are listed once, and other days show nothing', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  const paid = [await hotel.pay(booking, 500), await hotel.pay(booking, 700)];
  const act = withoutNote(hotel);
  await hotel.do('voidPayment', { payment: paid[0].id, reason: 'Wrong bill' });
  await act('refundPayment', { payment: paid[1].id, amount: 200, method: hotel.ids.Cash, reason: 'Paid too much' });
  const third = await hotel.pay(booking, 90);
  await act('voidPayment', { payment: third.id, reason: 'Typed twice' });
  const rows = await listed(hotel.store, day(0), day(0));
  assert.deepEqual(countOf(rows), { 'Payment voided': 2, Refund: 1 });
  assert.equal((await activity(hotel.store, { from: day(0), to: day(0), action: 'Refund' })).rows.length, 1);
  assert.equal((await activity(hotel.store, { from: day(0), to: day(0), search: 'typed twice' })).rows.length, 1);
  assert.deepEqual((await activity(hotel.store, { from: day(1), to: day(9) })).rows, []);
});

test('A front desk clerk is named for what they did', async () => {
  const hotel = await (await Hotel.open()).clerkAtWork();
  const booking = await hotel.book({ nights: 2 });
  await hotel.do('applyDiscount', { booking, discount: senior() });
  const rows = await listed(hotel.as(OWNER).store, day(0), day(0));
  assert.deepEqual(rows.map((row) => [row.action, row.name]), [['Discount given', CLERK.name]]);
});

test('At the till: discounts by law and by hand, a lower price, a voided sale, goods taken back and a held sale that is dropped', async () => {
  const shop = await openShop({ goods: { rice: { price: 100, cost: 60, opening: 100 }, soap: { price: 50, cost: 30, opening: 100 }, syrup: { price: 112, cost: 60, opening: 100, medicine: true } } });
  const approvedBy = shop.staff.Owner;
  await shop.sell([shop.line('syrup', 1)], { discount: { kind: 'Senior', id: 'OSCA-9', name: 'Pedro Amora' } });
  await shop.sell([shop.line('rice', 1)], { discount: { kind: 'Manual', percentOff: 10, reason: 'Regular customer' }, approvedBy });
  await shop.sell([shop.line('soap', 1, { price: 40, priceReason: 'Torn wrapper' })], { approvedBy });
  const [wrong, back] = [await shop.sell([shop.line('soap', 2)]), await shop.sell([shop.line('soap', 1)])];
  await shop.as('owner').run(till.voidSale, { sale: wrong.id, reason: 'Wrong size', voidedBy: approvedBy });
  const [line] = await shop.rows('saleLine', { Sale: back.id });
  await shop.as('cashier').run(till.returnGoods, { sale: back.id, reason: 'Does not foam', approvedBy, lines: [{ line: line.id, qty: 1 }], refunds: shop.cash() });
  const held = await shop.run(till.parkTicket, { lines: [shop.line('rice', 2)], label: 'Blue shirt' });
  await shop.run(till.dropTicket, { ticket: held.id, reason: 'Did not come back' });
  const rows = await listed(shop.as('owner').store, DAY, DAY);
  assert.deepEqual(countOf(rows), { 'Discount given at the till': 2, 'Price changed at the till': 1, 'Sale voided': 1, 'Goods taken back': 1, Refund: 1, 'Held sale dropped': 1 });
  assert.ok(rows.every((row) => row.name && row.place), JSON.stringify(rows));
  assert.match(rows.find((row) => row.detail.startsWith('Senior')).detail, /for Pedro Amora/);
});

test('Stock written off, sent back or received beyond the order, prices, and money paid to a supplier', async () => {
  const shop = await openShop({ goods: { soap: { price: 50, cost: 30, opening: 100 } } });
  const supplier = await shop.as('owner').add('supplier', { Name: 'Bohol Grocers Sample' });
  await shop.run(stock.adjustStock, { reason: 'Expired', note: 'Back shelf', lines: [shop.line('soap', -3)] });
  const order = await shop.run(stock.createOrder, { supplier, lines: [shop.line('soap', 10, { unitCost: 30 })], approvedBy: shop.staff.Owner });
  const [wanted] = await shop.rows('purchaseLine', { Order: order.id });
  const { id: receipt } = await shop.run(stock.receiveDelivery, { order: order.id, lines: [{ orderLine: wanted.id, qty: 11, overReason: 'Free piece' }] });
  const [line] = await shop.rows('receiptLine', { Receipt: receipt });
  await shop.run(stock.returnToSupplier, { receipt, reason: 'Broken', lines: [{ line: line.id, qty: 1 }] });
  const paid = await shop.run(stock.paySupplier, { supplier, amount: 100, method: shop.methods.Cash });
  await shop.run(stock.voidSupplierPayment, { payment: paid.id, reason: 'Paid by the owner' });
  await shop.run(stock.setPrice, { item: shop.items.soap, price: 45, reason: 'Old stock', staff: shop.staff.Owner });
  const rows = await listed(shop.store, DAY, DAY);
  assert.deepEqual(countOf(rows), { 'Stock adjusted': 1, 'More received than ordered': 1, 'Goods sent back to a supplier': 1, 'Supplier paid': 1, 'Payment to a supplier voided': 1, 'Price changed': 1 });
  assert.match(rows.find((row) => row.action === 'Goods sent back to a supplier').detail, /^PHP 30\.00, .*Reason: Broken/);
  assert.match(rows.find((row) => row.action === 'Price changed').detail, /From PHP 50\.00 to PHP 45\.00\. Reason: Old stock/);
});

test('Money paid out, and entries by hand, are listed from the books', async () => {
  const business = await newBusiness();
  const voucher = await business.do(books.payVoucher, { payee: 'Tindahan Sample', purpose: 'Bond paper', paidFrom: 'Cash', account: CODES.supplies, amount: 1000 });
  await business.do(books.voidVoucher, { voucher: voucher.id, reason: 'Paid twice' });
  const { id: entry } = await business.do(books.postEntry, { description: 'Bank charge', lines: [{ account: CODES.supplies, debit: 50 }, { account: CODES.bank, credit: 50 }] });
  await business.do(books.reverseEntry, { entry, reason: 'Wrong bank' });
  const rows = await listed(business.store, '2026-03-10', '2026-03-10');
  assert.deepEqual(countOf(rows), { 'Money paid out': 1, 'Voucher voided': 1, 'Journal entry by hand': 1, 'Journal entry reversed': 1 });
  assert.ok(rows.every((row) => row.name === 'Tester'), JSON.stringify(rows));
});

test('A project: a cost taken back, a bill cancelled and a new day rate', async () => {
  const business = await newBusiness();
  const { project, items } = await signedProject(business);
  const cost = await business.do(building.addCost, { project, workItem: items[0], kind: 'Material', description: 'Cement', qty: 10, unit: 'bag', rate: 224, paidFrom: 'Bank' });
  await business.do(building.reverseCost, { cost: cost.id, reason: 'Other project' });
  const bill = await business.do(building.billAdvance, { project });
  await business.do(building.cancelEntry, { entry: bill.id, reason: 'Wrong percent' });
  await business.do(building.addWorker, { name: 'Berto Sample', trade: 'Mason', dayRate: 700 });
  const rows = await listed(business.store, '2026-03-10', '2026-03-10');
  assert.deepEqual(countOf(rows), { 'Project cost reversed': 1, 'Project bill or payment cancelled': 1, 'Day rate of a worker set': 1 });
  assert.ok(rows.every((row) => row.name === 'Tester'), JSON.stringify(rows));
});

test('An approval that was given and never used is listed, with who gave it', async () => {
  const shop = await openShop({ goods: { rice: { price: 100, cost: 60, opening: 100 } } });
  await shop.as('owner').add('approval', { Action: 'Discount', Subject: 'a sale that was never saved', Amount: 25, RequestedBy: shop.staff.Cashier, ApprovedBy: shop.staff.Owner, Reason: 'Fiesta', BusinessDate: DAY });
  const rows = await listed(shop.store, DAY, DAY);
  assert.equal(rows.length, 1);
  assert.deepEqual([rows[0].action, rows[0].detail, rows[0].approvedBy], ['Approval given', 'For a lower price at the till, up to PHP 25.00. Reason: Fiesta', 'Nena Bautista']);
});

test('Every kind of business has the report on the menu of the owner and the supervisor, and nobody else has it', async () => {
  for (const part of ['hotel', 'pos', 'inventory', 'construction', 'books']) await import(`../web/parts/${part}/index.mjs`);
  const { visibleParts } = await import('../web/shell/registry.mjs');
  const kinds = [['hotel'], ['pos', 'inventory', 'books'], ['construction', 'books'], undefined];
  const sees = (role, parts) => visibleParts(role, parts).flatMap((part) => part.screens).filter((screen) => screen.route === 'reports-activity').length;
  for (const parts of kinds) {
    for (const role of ['Owner', 'Supervisor']) assert.equal(sees(role, parts), 1, `${role} in ${parts}`);
    for (const role of ['Cashier', 'Front desk']) assert.equal(sees(role, parts), 0, `${role} in ${parts}`);
  }
});

test('A business that was never registered for VAT does not read the word, and one that gave it up does', async () => {
  const said = async (tax) => {
    const { store } = await newBusiness({ tax });
    const { rows } = await activity(store, { from: '2000-01-01', to: '2100-01-01' });
    const details = rows.filter((row) => row.action === SETUP[0]).map((row) => row.detail);
    assert.equal(details.length, tax.length);
    return details.filter((detail) => /VAT/.test(detail)).length;
  };
  assert.equal(await said([{ from: '2020-01-01', registered: false }]), 0);
  assert.equal(await said([{ from: '2020-01-01', registered: false }, { from: '2026-01-01' }]), 1);
  assert.equal(await said([{ from: '2020-01-01' }, { from: '2026-01-01', registered: false }]), 2);
});
