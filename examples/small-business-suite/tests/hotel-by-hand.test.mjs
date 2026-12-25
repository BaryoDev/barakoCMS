// What somebody can write on a hotel bill without the screens, by role. No command is used for the steps themselves: they are sent as another program would.
import test from 'node:test';
import assert from 'node:assert/strict';
import { mirrorId } from '../web/parts/hotel/commands/lines.mjs';
import { dayEntry } from '../web/parts/hotel/commands/posting.mjs';
import { inBooksTurn, inTurn } from '../web/parts/shared/turns.mjs';
import { CLERK, Hotel, OWNER, SUPERVISOR, day, refused } from './hotel-helper.mjs';

const CASHIER = { id: '10000000-0000-4000-8000-000000000004', name: 'Cam Dizon', role: 'Cashier', roles: ['Cashier'] };
const BOOKKEEPER = { id: '10000000-0000-4000-8000-000000000005', name: 'Bea Luna', role: 'Bookkeeper', roles: ['Bookkeeper'] };

/** A hotel with one guest who had dinner for 900, with 100 off the bill that the supervisor agreed to. */
async function open() {
  const hotel = await Hotel.open();
  const staff = [CASHIER, BOOKKEEPER].map((user) => ({ op: 'create', contentType: 'staff', id: (hotel.ids[user.role] = crypto.randomUUID()), data: { Name: user.name, Position: user.role, UserId: user.id } }));
  await hotel.store.batch(staff, { key: crypto.randomUUID() });
  hotel.ownerShift = hotel.ctx.shift;
  await hotel.clerkAtWork();
  hotel.booking = await hotel.book({ nights: 2 });
  hotel.dinner = (await hotel.do('addCharge', { booking: hotel.booking, kind: 'Restaurant', description: 'Dinner', unitPrice: 900 })).line;
  hotel.off = (await hotel.do('addCharge', { booking: hotel.booking, kind: 'Deduction', description: 'No hot water', unitPrice: 100, reason: 'No hot water', approvedBy: hotel.ids.Supervisor })).line;
  return hotel;
}

const send = (hotel, steps, { bills = [hotel.booking], shifts = [] } = {}) => hotel.store.batch(inTurn(hotel.ctx, { bills, shifts }, steps), { key: crypto.randomUUID() });
const said = (promise, status, message) => assert.rejects(promise, (error) => {
  assert.equal(error.status, status, error.message);
  assert.match(error.message, message);
  return true;
});

function line(hotel, data, id = crypto.randomUUID()) {
  return {
    op: 'create', contentType: 'folioLine', id, data: {
      Key: id, Booking: hotel.booking, Kind: 'Restaurant', Description: 'By hand', Qty: 1, UnitPrice: 900, BusinessDate: hotel.ctx.businessDate, MadeOn: hotel.ctx.businessDate,
      DiscountKind: 'None', TaxSetting: hotel.ids.tax, PriceIncludesVat: true, VatRate: 0.12, ServiceRate: 0, ...data,
    },
  };
}

const payment = (hotel, data, id = crypto.randomUUID()) => ({
  op: 'create', contentType: 'payment', id, data: {
    Kind: 'Payment', Method: hotel.ids.Cash, MethodKind: 'Cash', Amount: 100, Booking: hotel.booking, Shift: hotel.ctx.shift, BusinessDate: hotel.ctx.businessDate, PaidAt: hotel.ctx.now.toISOString(), Seq: 77, ...data,
  },
});
const voids = (hotel, id, data = {}) => ({ op: 'transition', id, transition: 'Void', data: { VoidReason: 'By hand', EndedOn: hotel.ctx.businessDate, ...data } });
const voidsMoney = (id) => ({ op: 'transition', id, transition: 'Void', data: { VoidReason: 'By hand', Key: id } });
const charges = async (hotel, booking = hotel.booking) => (await hotel.totals(booking)).charges;
const NEEDS = /owner or a supervisor/;

test('A deduction that was approved once is not taken off again by a line that only names it', async () => {
  const hotel = await open();
  assert.equal(await charges(hotel), 3040);
  const copy = (more) => line(hotel, { Kind: 'Deduction', UnitPrice: -100, ExemptBack: 0, BasedOn: hotel.off, ...more });
  await said(send(hotel, [copy()]), 422, NEEDS);
  // The one it names still stands, so it does not take its place either.
  await said(send(hotel, [copy({ Replaces: hotel.off })]), 422, NEEDS);
  // In its place, once: accepted. A second one in the same place is refused, and so is one for a line that was replaced already.
  const next = copy({ Replaces: hotel.off, Description: 'No water at all' });
  await send(hotel, [voids(hotel, hotel.off), next]);
  await said(send(hotel, [copy({ Replaces: hotel.off })]), 422, NEEDS);
  await send(hotel, [voids(hotel, next.id)]);
  await said(send(hotel, [copy({ Replaces: hotel.off })]), 422, NEEDS);
  assert.equal(await charges(hotel), 3140);
});

test('A deduction is not taken off again in place of one that was taken back the next day', async () => {
  const hotel = await open();
  await hotel.as(OWNER).do('closeShift', { shift: hotel.ownerShift, counted: { cash: 1000 } });
  await hotel.as(CLERK).nextDay(1);
  const next = await hotel.do('correctCharge', { line: hotel.off, change: { unitPrice: 80 }, reason: 'Less was agreed' });
  assert.equal(await charges(hotel), 3060);
  assert.equal((await hotel.store.get(mirrorId(hotel.off))).data.Qty, -1);
  await said(send(hotel, [line(hotel, { Kind: 'Deduction', UnitPrice: -80, ExemptBack: 0, BasedOn: hotel.off, Replaces: hotel.off })]), 422, NEEDS);
  await said(send(hotel, [line(hotel, { Kind: 'Deduction', UnitPrice: -80, ExemptBack: 0, BasedOn: next.line })]), 422, NEEDS);
  assert.equal(await charges(hotel), 3060);
});

test('A charge moves only to a bill that is open', async () => {
  const hotel = await open();
  const { booking: over } = await hotel.do('book', { customer: { LastName: 'Nobody' }, rooms: [{ room: hotel.ids['102'] }], arrival: day(5), departure: day(6), adults: 1, source: 'WalkIn' });
  const { booking: next } = await hotel.do('book', { customer: { LastName: 'Friend' }, rooms: [{ room: hotel.ids['201'] }], arrival: day(5), departure: day(6), adults: 1, source: 'WalkIn' });
  await hotel.do('cancelBooking', { booking: over, reason: 'Not coming' });
  const move = (booking) => send(hotel, [line(hotel, { Booking: booking, Kind: 'Other', Replaces: hotel.dinner }), voids(hotel, hotel.dinner)], { bills: [hotel.booking, booking] });
  await said(move(over), 422, /moves only to a bill that is still open/);
  assert.deepEqual([await charges(hotel), await charges(hotel, over)], [3040, 0]);
  await move(next);
  assert.deepEqual([await charges(hotel), await charges(hotel, next)], [2140, 3140]);
});

test('A charge is not taken off while a deduction made from it stays', async () => {
  const hotel = await open();
  const { line: soup } = await hotel.do('addCharge', { booking: hotel.booking, kind: 'Deduction', description: 'Cold soup', unitPrice: 200, takenFrom: hotel.dinner, reason: 'Cold soup', approvedBy: hotel.ids.Supervisor });
  hotel.as(OWNER);
  const agreed = { op: 'create', contentType: 'approval', id: crypto.randomUUID(), data: { Action: 'Bill', Subject: hotel.booking, Amount: 900, ApprovedBy: hotel.ids.Owner, RequestedBy: hotel.ids.Owner, Reason: 'Never served', BusinessDate: day(0) } };
  const gone = voids(hotel, hotel.dinner, { VoidApproval: agreed.id, VoidTakenOff: 900 });
  await said(send(hotel, [agreed, gone]), 422, /deduction was made from this charge/i);
  await send(hotel, [agreed, voids(hotel, soup), gone]);
  assert.equal(await charges(hotel), 2140);
});

test('A charge belongs to the day it is made, or to a later night of the stay', async () => {
  const hotel = await open();
  for (const BusinessDate of ['2025-01-15', day(-1), day(30), '2099-12-31', '9999-99-99']) await said(send(hotel, [line(hotel, { BusinessDate })]), 422, /day it is made|tax setting/);
  await send(hotel, [line(hotel, {})]);
  const [night] = (await hotel.store.list('roomNight', { where: { Booking: hotel.booking, Night: day(1) } }));
  const bed = { Kind: 'ExtraBed', UnitPrice: 350, Room: hotel.ids['101'], RoomNight: night.id };
  for (const BusinessDate of [day(0), day(2)]) await said(send(hotel, [line(hotel, { ...bed, Night: BusinessDate, BusinessDate })]), 422, /day it is made/);
  await send(hotel, [line(hotel, { ...bed, Night: day(1), BusinessDate: day(1) })]);
  assert.equal(await charges(hotel), 4290);
});

test('Money above what is owed stays on the bill as money to give back, and the guest does not leave with it open', async () => {
  const hotel = await open();
  await refused(hotel.pay(hotel.booking, 5000), /Only PHP 3,040\.00 is owed\. Take that, and the rest as a deposit/);
  const paid = payment(hotel, { Amount: 5000 });
  await send(hotel, [paid], { shifts: [hotel.ctx.shift] });
  assert.equal((await hotel.totals(hotel.booking)).balance, -1960);
  // Who leaves today does not use the second night of 1,120, so that comes back too.
  await refused(hotel.do('checkOut', { booking: hotel.booking }), /PHP 3,080\.00 was paid too much\. Give it back first/);
  await hotel.do('refundPayment', { payment: paid.id, amount: 1960, reason: 'Paid too much', approvedBy: hotel.ids.Supervisor });
  assert.equal((await hotel.totals(hotel.booking)).balance, 0);
});

test('The desk cannot make up a hotel day, and one made up in the office is put right by the next posting of that day', async () => {
  const hotel = await open();
  await hotel.pay(hotel.booking, 3040);
  const made = { BusinessDate: day(0), Period: day(0).slice(0, 7), Key: `hotel:${day(0)}:1`, SourceId: `hotel:${day(0)}`, Origin: 'Hotel', Description: 'Made up', Lines: [{ Account: '1010', Debit: 5000, Credit: 0 }, { Account: '4010', Debit: 0, Credit: 5000 }] };
  const post = () => hotel.store.batch(inBooksTurn({ id: () => crypto.randomUUID() }, [{ op: 'create', contentType: 'journal', id: crypto.randomUUID(), data: made }]), { key: crypto.randomUUID() });
  for (const user of [CLERK, CASHIER]) await said((hotel.as(user), post()), 403, /./);
  await (hotel.as(BOOKKEEPER), post());
  assert.equal(await hotel.inBooks('1010', day(0)), 5000);
  assert.equal((await hotel.as(OWNER).do('postDay', { date: day(0) })).posted, true);
  // The day itself: cash of 3,040, and every account as if the made up entry was never there.
  const right = new Map((await dayEntry(hotel.store, day(0))).lines().reduce((all, l) => all.set(l.Account, (all.get(l.Account) ?? 0) + Math.round(l.Debit * 100) - Math.round(l.Credit * 100)), new Map()));
  assert.ok(right.size >= 4);
  assert.equal(await hotel.inBooks('1010', day(0)), 3040);
  for (const [account, amount] of right) assert.equal(await hotel.inBooks(account, day(0)), amount / 100, account);
});

test('A cashier writes a charge or takes money in the own drawer, and nothing that lowers a bill or changes a stay', async () => {
  const hotel = await open();
  hotel.as(CASHIER);
  await send(hotel, [line(hotel, {})]);
  assert.equal(await charges(hotel), 3940);
  const [night] = await hotel.store.list('roomNight', { where: { Booking: hotel.booking, Night: day(1) } });
  await said(send(hotel, [voids(hotel, hotel.dinner)]), 403, /./);
  await said(send(hotel, [{ op: 'transition', id: night.id, transition: 'Release', data: { Reason: 'By hand' } }]), 403, /./);
  await said(send(hotel, [{ op: 'transition', id: hotel.booking, transition: 'CheckOut', data: {} }]), 403, /./);
  await said(send(hotel, [line(hotel, { Kind: 'Deduction', UnitPrice: -100, ExemptBack: 0 })]), 422, NEEDS);
  await said(send(hotel, [line(hotel, { Qty: -1, TakesBack: hotel.dinner }, mirrorId(hotel.dinner))]), 422, NEEDS);
  await said(send(hotel, [line(hotel, { UnitPrice: 900, DiscountKind: 'Manual', PercentOff: 50 })]), 422, NEEDS);
  await said(send(hotel, [line(hotel, { Kind: 'Room', UnitPrice: 1 })]), 422, NEEDS);
  // The drawer of the clerk is not theirs. In their own it is accepted, and they may not void it.
  await said(send(hotel, [payment(hotel, {})], { shifts: [hotel.ctx.shift] }), 422, /own drawer/);
  await hotel.openShift(500, 'Till');
  const own = payment(hotel, {});
  await send(hotel, [own], { shifts: [hotel.ctx.shift] });
  await said(send(hotel, [voidsMoney(own.id)], { shifts: [hotel.ctx.shift] }), 403, /./);
  await said(send(hotel, [payment(hotel, { Kind: 'Refund', RefundOf: own.id, Seq: 78 })], { shifts: [hotel.ctx.shift] }), 422, NEEDS);
  assert.deepEqual([await charges(hotel), (await hotel.totals(hotel.booking)).balance], [3940, 3840]);
});

test('A bookkeeper reads the bills and writes nothing on them, and no money into a drawer of the desk', async () => {
  const hotel = await open();
  hotel.as(BOOKKEEPER);
  assert.equal(await charges(hotel), 3040);
  await said(send(hotel, [line(hotel, {})]), 403, /./);
  await said(send(hotel, [voids(hotel, hotel.off)]), 403, /./);
  await said(send(hotel, [{ op: 'transition', id: hotel.booking, transition: 'Cancel', data: { EndReason: 'x', Key: hotel.booking } }]), 403, /./);
  for (const shift of [hotel.ctx.shift, hotel.ownerShift]) await said(send(hotel, [payment(hotel, { Shift: shift })], { shifts: [shift] }), 422, /own drawer/);
  await said(hotel.store.batch([{ op: 'create', contentType: 'approval', id: crypto.randomUUID(), data: { Action: 'Bill', Subject: hotel.booking, Amount: 1, ApprovedBy: hotel.ids.Bookkeeper, BusinessDate: day(0), Reason: 'x' } }], { key: crypto.randomUUID() }), 403, /./);
  assert.deepEqual([await charges(hotel), (await hotel.totals(hotel.booking)).paid], [3040, 0]);
});

test('A deposit that was used is not voided, also not by a supervisor', async () => {
  const hotel = await open();
  hotel.as(SUPERVISOR);
  const { payment: deposit } = await hotel.do('takeDeposit', { booking: hotel.booking, method: hotel.ids.Cash, amount: 500 });
  await hotel.do('useDeposit', { booking: hotel.booking, amount: 200 });
  await said(send(hotel, [voidsMoney(deposit)], { shifts: [hotel.ctx.shift] }), 422, /deposit was already used or returned/);
  assert.equal((await hotel.totals(hotel.booking)).balance, 2840);
});
