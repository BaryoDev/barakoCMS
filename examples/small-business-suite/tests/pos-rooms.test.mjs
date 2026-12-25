// A business with rooms and a till: a sale is charged to the bill of a guest who is staying, and is counted once.
import test from 'node:test';
import assert from 'node:assert/strict';
import { openShop, booksOf, refuses, DAY } from './pos-helper.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import * as desk from '../web/parts/hotel/commands.mjs';
import { guestsInHouse } from '../web/parts/pos/commands/room-charge.mjs';
import { dayReport, salesByMeans, ticket } from '../web/parts/pos/reports.mjs';
import { bill, dayReport as hotelDay, guestLedger, salesByKind } from '../web/parts/hotel/reports.mjs';
import { allDiscounts } from '../web/parts/shared/discount-register.mjs';
import { listAll } from '../web/parts/inventory/commands/common.mjs';

const GOODS = { soap: { price: 112, cost: 60, opening: 20 }, water: { price: 56, cost: 20, opening: 20 } };

async function inn() {
  const shop = await openShop({ packageName: 'hotel', goods: GOODS });
  const type = await shop.add('roomType', { Name: 'Standard', Use: 'Guest', Capacity: 2 });
  const room = await shop.add('room', { Code: '101', RoomType: type });
  await shop.add('roomRate', { RoomType: type, Name: 'Normal', RoomOnly: 1120, WithBreakfast: 1344, DefaultFor: type });
  shop.as('owner');
  const { booking } = await shop.run(desk.book, { customer: { LastName: 'Santos', FirstName: 'Mila' }, rooms: [{ room }], arrival: DAY, departure: '2026-07-07', adults: 1, checkInNow: true, source: 'WalkIn' });
  shop.as('cashier');
  return { shop, booking };
}

const toRoom = (booking, more = {}) => ({ payments: [{ method: 'ToRoom', booking, reference: 'Room 101, Mila Santos', ...more }] });
const linesOf = async (shop, booking, state = 'Posted') => (await listAll(shop.store, 'folioLine', { where: { Booking: booking }, state })).filter((line) => line.Sale);

test('The guests who are staying are found with their rooms', async () => {
  const { shop, booking } = await inn();
  assert.deepEqual(await guestsInHouse(shop.store, { date: DAY }), [{ booking, number: (await shop.entry(booking)).Number, guest: 'Mila Santos', rooms: ['101'] }]);
});

test('A sale charged to a room is one line on the bill with the number of the sale, and the drawer gets nothing', async () => {
  const { shop, booking } = await inn();
  const { sale } = await shop.sell([shop.line('soap', 2)], toRoom(booking));
  const { Number: number, state } = await shop.entry(sale);
  assert.equal(state, 'Completed');
  const [line, ...others] = await linesOf(shop, booking);
  assert.equal(others.length, 0);
  assert.deepEqual([line.Kind, line.Description, line.LineTotal, line.VatAmount, line.Sale], ['Restaurant', `From the till, sale ${number}`, 224, 0, sale]);
  const shown = await bill(shop.store, { booking });
  assert.equal(shown.totals.charges, 1120 + 224);
  assert.equal(shown.totals.vat, 120);
  assert.equal(shown.totals.fromTill, 224);
  assert.equal(shown.lines.find((row) => row.id === line.id).canChange, false);
  const cashier = (await listAll(shop.store, 'staff')).find((person) => person.UserId === shop.store.user.id);
  assert.deepEqual(shown.lines.filter((row) => row.Sale).map((row) => [row.saleNumber, row.postedBy, row.approvedBy]), [[number, cashier.Name, '']]);
  const day = await dayReport(shop.store, { date: DAY });
  assert.deepEqual([day.total, day.toRooms, day.money, day.check, day.drawers[0].expected], [224, 224, 0, 0, 1000]);
  assert.deepEqual((await salesByMeans(shop.store, { from: DAY, to: DAY })).rows.map((row) => [row.name, row.net]), [['To a room', 224]]);
  assert.deepEqual((await ticket(shop.store, { sale })).payments.map((p) => [p.name, p.amount, p.reference]), [['To a room', 224, 'Room 101, Mila Santos']]);
});

test('A sale is counted at the till and not once more by the hotel, and the books agree with what guests owe', async () => {
  const { shop, booking } = await inn();
  await shop.sell([shop.line('soap', 2)], toRoom(booking));
  await shop.sell([shop.line('water', 1)], { payments: [shop.pay('Cash', 20), { method: 'ToRoom', booking }] });
  assert.equal((await linesOf(shop, booking)).length, 2);
  const kinds = await salesByKind(shop.store, { from: DAY, to: DAY });
  assert.deepEqual([kinds.totals.total, kinds.totals.vat, kinds.fromTill, kinds.rows.map((row) => row.kind)], [1120, 120, 260, ['Room']]);
  shop.as('owner');
  assert.equal((await hotelDay(shop.store, { date: DAY }, shop.ctx())).fromTill, 260);
  await shop.run(till.postDay, { date: DAY });
  await shop.run(desk.postDay, { date: DAY });
  const books = await booksOf(shop.store);
  assert.equal(books['1110'], 1120 + 260);
  assert.equal((await guestLedger(shop.store, { date: DAY }, shop.ctx())).totals.balance, 1120 + 260);
  assert.equal(books['2210'], -(120 + 24 + 6));
  assert.equal(books['4110'], -(200 + 50));
  assert.equal(books['4010'], -1000);
  assert.equal(books['1010'], 20);
});

test('Voiding the sale takes it off the bill, and the front desk cannot take it off alone', async () => {
  const { shop, booking } = await inn();
  const { sale } = await shop.sell([shop.line('soap', 2)], toRoom(booking));
  const [line] = await linesOf(shop, booking);
  shop.as('supervisor');
  await refuses(shop.run(desk.voidCharge, { booking, line: line.id, reason: 'Wrong room', approvedBy: shop.staff.Supervisor }), /came from the till/);
  await refuses(shop.store.batch([{ op: 'transition', id: line.id, transition: 'Void', data: { VoidReason: 'Wrong room', EndedOn: DAY } }]), /Take a turn|came from the till/);
  await shop.run(till.voidSale, { sale, reason: 'Wrong room', voidedBy: shop.staff.Supervisor });
  assert.equal((await linesOf(shop, booking)).length, 0);
  assert.equal((await linesOf(shop, booking, 'Voided')).length, 1);
  assert.equal((await bill(shop.store, { booking })).totals.charges, 1120);
  assert.equal((await shop.onHand('soap')).qty, 20);
});

test('Goods taken back come off the bill while the guest stays', async () => {
  const { shop, booking } = await inn();
  const { sale } = await shop.sell([shop.line('soap', 2)], toRoom(booking));
  const [line] = await listAll(shop.store, 'saleLine', { where: { Sale: sale } });
  const back = await shop.run(till.returnGoods, { sale, reason: 'Not needed', approvedBy: shop.staff.Supervisor, lines: [{ line: line.id, qty: 1 }] });
  assert.deepEqual([back.offBill, back.refunded], [112, 0]);
  assert.deepEqual((await linesOf(shop, booking)).map((row) => [row.Kind, row.LineTotal]).sort(), [['Deduction', -112], ['Restaurant', 224]]);
  assert.equal((await bill(shop.store, { booking })).totals.charges, 1120 + 112);
  assert.equal((await dayReport(shop.store, { date: DAY })).check, 0);
});

test('When the guest has left, goods taken back are paid back in money and the sale cannot be voided', async () => {
  const { shop, booking } = await inn();
  const { sale } = await shop.sell([shop.line('soap', 2)], toRoom(booking));
  shop.as('owner');
  await shop.run(desk.takePayment, { booking, method: shop.methods.Cash, amount: 1344 });
  await shop.run(desk.checkOut, { booking });
  await refuses(shop.run(till.voidSale, { sale, reason: 'Wrong', voidedBy: shop.staff.Owner }), /already paid this with the stay/);
  shop.as('cashier');
  await refuses(shop.sell([shop.line('water', 1)], toRoom(booking)), /staying now/);
  const back = await shop.run(till.returnGoods, { sale, reason: 'Broken', approvedBy: shop.staff.Supervisor, lines: 'all', refunds: [{ method: shop.methods.Cash }] });
  assert.deepEqual([back.offBill, back.refunded], [0, 224]);
  assert.equal((await linesOf(shop, booking)).length, 1);
});

test('The store refuses a room charge that is missing on the bill, for another amount, or made up at the front desk', async () => {
  const { shop, booking } = await inn();
  const other = async (change) => {
    const made = await till.sell(shop.store, { lines: [shop.line('soap', 1)], ...toRoom(booking) }, shop.ctx());
    return shop.store.batch(change(made.steps));
  };
  shop.store.user = shop.user;
  const isBill = (step) => step.contentType === 'folioLine';
  await refuses(other((steps) => steps.filter((step) => !isBill(step))), /must be on the bill/);
  await refuses(other((steps) => steps.map((step) => (isBill(step) ? { ...step, data: { ...step.data, UnitPrice: 1 } } : step))), /charge from the till/);
  const withoutTurn = (steps) => {
    const { id } = steps.find((step) => step.data?.Bill === booking);
    return steps.filter((step) => step.id !== id);
  };
  await refuses(other(withoutTurn), /Take a turn/);
  assert.equal((await linesOf(shop, booking)).length, 0);
  assert.equal((await listAll(shop.store, 'sale')).length, 0);
});

test('A layaway deposit and money on an account cannot be charged to a room', async () => {
  const { shop, booking } = await inn();
  const customer = await shop.add('customer', { LastName: 'Digal' });
  shop.as('cashier');
  await refuses(shop.run(till.startLayaway, { customer, lines: [shop.line('soap', 1)], deposit: { method: 'ToRoom', booking, amount: 50 } }), /money received now/);
});

test('One register holds the senior discount of a room and the one of the till, side by side', async () => {
  const { shop, booking } = await inn();
  shop.as('owner');
  await shop.run(desk.applyDiscount, { booking, discount: { kind: 'Senior', ids: ['OSCA-7'], names: ['Mila Santos'], people: 1, entitled: 1 } });
  shop.as('cashier');
  await shop.sell([shop.line('soap', 1)], { discount: { kind: 'Manual', amountOff: 12, reason: 'Dented' }, approvedBy: shop.staff.Owner });
  const v = await allDiscounts(shop.store, { from: DAY, to: DAY });
  assert.equal(v.rows.length, 2);
  // The room is 1,120.00: 1,000.00 without VAT, less 20 percent, 800.00.
  assert.deepEqual(v.rows.map((r) => [r.where, r.kind, r.guest, r.discount, r.total]), [['Hotel', 'Senior', 'Mila Santos', 200, 800], ['Till', 'Manual', 'Walk-in', 12, 100]]);
  assert.deepEqual(v.totals.map((t) => [t.kind, t.discount]), [['Senior', 200], ['Manual', 12]]);
});
