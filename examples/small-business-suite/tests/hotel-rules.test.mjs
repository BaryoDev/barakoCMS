// What the store itself refuses a clerk, whatever program sends it: these steps are written by hand and never pass through a command.
// The same on a running server, as somebody of the role Front desk and a supervisor:
//   SUITE_SERVER=http://127.0.0.1:5141 SUITE_CLERK=dan@staff.invalid SUITE_SUPERVISOR=sol@staff.invalid SUITE_STAFF_PASSWORD=... node --test tests/hotel-rules.test.mjs
// The server needs a hotel with a room, a room price, an item with a price, and both of them on the staff list with their sign-in.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { run } from '../web/engine/run.mjs';
import * as commands from '../web/parts/hotel/commands.mjs';
import { inTurn } from '../web/parts/shared/turns.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { CLERK, Hotel, OWNER, SUPERVISOR, day, packageDocument } from './hotel-helper.mjs';

const { SUITE_SERVER, SUITE_CLERK, SUITE_SUPERVISOR, SUITE_STAFF_PASSWORD } = process.env;
const live = { skip: SUITE_SERVER && SUITE_CLERK && SUITE_SUPERVISOR ? false : 'SUITE_SERVER, SUITE_CLERK and SUITE_SUPERVISOR are not set' };

const rows = async (store, type, options) => (await store.list(type, options)).map((e) => ({ ...e.data, state: e.state, id: e.id }));

/** Steps as somebody could write them by hand, and what they refer to: a guest in a room with breakfast and an extra bed. */
class ByHand {
  static async open(store, ctx, supervisor) {
    const own = Object.assign(new ByHand(), { store, ctx, supervisor });
    if (!ctx.shift) ctx.shift = (await own.go('openShift', { drawer: `Test ${ctx.id().slice(0, 8)}`, openingCash: 0 })).shift;
    const [rates, rooms, staff, items, methods, taxes] = await Promise.all(['roomRate', 'room', 'staff', 'item', 'payMethod', 'taxSetting'].map((type) => rows(store, type)));
    own.rate = rates.find((r) => r.WithBreakfast && r.ExtraBed && r.ExtraBreakfast);
    own.otherRate = rates.find((r) => r.RoomType !== own.rate.RoomType);
    own.room = rooms.find((r) => r.RoomType === own.rate.RoomType);
    own.item = items.find((i) => i.Price > 1);
    own.cash = methods.find((m) => m.Kind === 'Cash');
    own.tax = taxes.sort((a, b) => (a.EffectiveFrom < b.EffectiveFrom ? 1 : -1)).find((t) => t.EffectiveFrom <= ctx.businessDate);
    [own.boss, own.clerk] = ['Supervisor', 'Front desk'].map((position) => staff.find((s) => s.Position === position && s.UserId).id);
    return own.stay();
  }

  async stay() {
    const { booking, customer } = await this.go('book', {
      customer: { LastName: 'Rules' }, rooms: [{ room: this.room.id, rate: this.rate.id, breakfast: true, extraBeds: 1, extraBreakfasts: 1 }], arrival: this.ctx.arrival, departure: this.ctx.departure,
    });
    Object.assign(this, { booking, customer });
    const lines = await this.lines();
    assert.equal(lines.length, 3);
    this.main = lines.find((l) => l.Kind === 'Room');
    this.night = { Room: this.room.id, RoomNight: this.main.RoomNight, Night: this.main.Night, BusinessDate: this.main.BusinessDate };
    return this;
  }

  go = async (name, input) => (await run(this.store, commands[name], input, this.ctx)).result;
  lines = () => rows(this.store, 'folioLine', { where: { Booking: this.booking } });
  send = (...steps) => this.store.batch(inTurn(this.ctx, { bills: [this.booking] }, steps), { key: this.ctx.id() });

  line(data, id = this.ctx.id()) {
    const { VatRegistered, VatRate = 0, ServiceRate = 0, PricesIncludeVat } = this.tax;
    const rates = { TaxSetting: this.tax.id, PriceIncludesVat: PricesIncludeVat, VatRate: VatRegistered ? VatRate : 0, ServiceRate };
    return { op: 'create', contentType: 'folioLine', id, data: { Key: id, Booking: this.booking, BusinessDate: this.ctx.businessDate, MadeOn: this.ctx.businessDate, Description: 'By hand', Qty: 1, DiscountKind: 'None', ...rates, ...data } };
  }

  /** The line that takes the room charge back, exactly. */
  back(more = {}, id) {
    const { Kind, UnitPrice } = this.main;
    return this.line({ Kind, ...this.night, UnitPrice, Qty: -1, TakesBack: this.main.id, ...more }, id);
  }

  refund = () => ({
    op: 'create', contentType: 'payment', id: this.ctx.id(),
    data: { Kind: 'Refund', Method: this.cash.id, MethodKind: 'Cash', Amount: 10, Booking: this.booking, Customer: this.customer, Shift: this.ctx.shift, BusinessDate: this.ctx.businessDate, PaidAt: new Date(this.ctx.now).toISOString(), Seq: 50 },
  });

  void = (line, more = {}) => ({ op: 'transition', id: line, transition: 'Void', data: { VoidReason: 'By hand', EndedOn: this.ctx.businessDate, ...more } });

  approval = (more = {}) => ({
    op: 'create', contentType: 'approval', id: this.ctx.id(),
    data: { Action: 'Bill', Subject: this.booking, Amount: 100000, ApprovedBy: this.boss, RequestedBy: this.clerk, Reason: 'Agreed', BusinessDate: this.ctx.businessDate, ...more },
  });

  /** An approval given by the supervisor with their own sign-in. */
  async agreed(more) {
    const step = this.approval(more);
    await this.supervisor([step], { key: this.ctx.id() });
    return step.id;
  }

  async refuses(steps, message, what, status = 422) {
    await assert.rejects(this.send(...[steps].flat()), (error) => {
      assert.equal(error.status, status, `${what}: ${error.status} ${error.message}`);
      assert.match(error.message, message, what);
      return true;
    }, what);
  }
}

const NEEDS = /owner or (a|the) supervisor/i;

async function moneyOffNeedsApproval(desk) {
  const { night, rate, item } = desk;
  const low = (price) => Number(price) - 1;
  const cases = {
    deduction: { Kind: 'Deduction', UnitPrice: -50 },
    'manual discount': { Kind: 'Other', UnitPrice: 100, DiscountKind: 'Manual', PercentOff: 10 },
    promo: { Kind: 'Other', UnitPrice: 100, DiscountKind: 'Promo', PercentOff: 100 },
    'discount of no kind': { Kind: 'Other', UnitPrice: 100, AmountOff: 5 },
    'senior rate above the law': { Kind: 'Other', UnitPrice: 100, DiscountKind: 'Senior', DiscountRate: 0.5, RemovesVat: true, People: 1, Entitled: 1, DiscountIds: 'OSCA-1', DiscountNames: 'Ana Sample' },
    'room price': { Kind: 'Room', ...night, UnitPrice: low(rate.WithBreakfast) },
    'extra bed': { Kind: 'ExtraBed', ...night, UnitPrice: low(rate.ExtraBed) },
    'extra breakfast': { Kind: 'ExtraBreakfast', ...night, UnitPrice: low(rate.ExtraBreakfast) },
    'room charge without a night': { Kind: 'Room', UnitPrice: 99999 },
    item: { Kind: 'Item', Item: item.id, UnitPrice: low(item.Price) },
  };
  assert.equal(Object.keys(cases).length, 10);
  // A night has one room charge, so the first one goes before another is tried.
  await desk.send(desk.void(desk.main.id, { VoidApproval: await desk.agreed(), VoidTakenOff: desk.main.Gross }));
  const wrongOnes = [];
  for (const more of [{ Action: 'Refund' }, { Amount: 0 }, { Subject: crypto.randomUUID() }, { BusinessDate: '2020-01-01' }]) wrongOnes.push(await desk.agreed(more));
  const most = { TakenOff: 100000, ApprovedBy: desk.boss };
  for (const [name, data] of Object.entries(cases)) {
    await desk.refuses(desk.line(data), NEEDS, name);
    await desk.refuses(desk.line({ ...data, ApprovedBy: desk.boss }), /approval/i, `${name}, with only a name`);
    for (const Approval of wrongOnes) await desk.refuses(desk.line({ ...data, ...most, Approval }), NEEDS, `${name}, with another approval`);
  }
  await assert.rejects(desk.store.batch([desk.approval()], { key: desk.ctx.id() }), { status: 403 });
  assert.equal((await desk.lines()).length, 3);

  const Approval = await desk.agreed({ Amount: 300000 });
  for (const [name, data] of Object.entries(cases)) {
    await desk.refuses(desk.line({ ...data, TakenOff: 0, ApprovedBy: desk.boss, Approval }), NEEDS, `${name}, with a wrong amount`);
    await desk.send(desk.line({ ...data, TakenOff: name === 'room charge without a night' ? 99999 : 1500, ApprovedBy: desk.boss, Approval }));
  }
  assert.equal((await desk.lines()).length, 13);
  // One approval covers several lines, but not more than its amount together.
  const small = await desk.agreed({ Amount: 80 });
  const from = (await desk.lines()).find((l) => l.Kind === 'Room' && l.RoomNight && l.state === 'Posted').id;
  const off = () => desk.line({ Kind: 'Deduction', UnitPrice: -50, TakenFrom: from, TakenOff: 50, ApprovedBy: desk.boss, Approval: small });
  await desk.send(off());
  await desk.refuses(off(), NEEDS, 'a second deduction on the same approval');
}

async function takenOffOnce(desk) {
  const { main, night } = desk;
  const [gross, Approval] = [main.Gross, await desk.agreed()];
  const taken = { Approval, ApprovedBy: desk.boss, TakenOff: gross };
  const wrong = /must take back a charge/;
  await desk.refuses(desk.void(main.id), NEEDS, 'a void');
  await desk.refuses(desk.back(), NEEDS, 'taking back');
  await desk.refuses(desk.line({ Kind: 'Other', UnitPrice: 100, Qty: -1 }), wrong, 'a line below zero for nothing');
  await desk.refuses(desk.back({ ...taken, Qty: -2 }), wrong, 'twice as many');
  await desk.refuses(desk.back({ ...taken, UnitPrice: main.UnitPrice + 1 }), wrong, 'a higher price');
  await desk.refuses(desk.back({ ...taken, Booking: crypto.randomUUID() }), /turn on it first/, 'on another bill');

  await desk.send(desk.back(taken));
  await desk.refuses(desk.back(taken), /TakenBackOnce/, 'a second time', 409);
  await desk.refuses(desk.void(main.id, { VoidApproval: Approval, VoidTakenOff: gross }), /already taken back/, 'a void after it');
  // A charge at the same price in its place needs nobody.
  const { Kind, UnitPrice } = main;
  const again = desk.line({ Kind, ...night, UnitPrice, BasedOn: main.id });
  await desk.send(again);
  await desk.send(desk.line({ Kind, ...night, UnitPrice, Replaces: again.id }), desk.void(again.id));
  const bed = (await desk.lines()).find((l) => l.Kind === 'ExtraBed' && l.state === 'Posted');
  await desk.send(desk.void(bed.id, { VoidApproval: Approval, VoidTakenOff: bed.Gross }));
  await desk.refuses(desk.line({ Kind: 'ExtraBed', ...night, UnitPrice: bed.UnitPrice, Qty: -1, TakesBack: bed.id, ...taken }), /was voided/, 'taking back what was voided');
}

async function pricesFromTheLists(desk) {
  const { night, rate, item, ctx } = desk;
  const rates = /are those of the tax setting/;
  const plain = { Kind: 'Item', Item: item.id, UnitPrice: item.Price };
  await desk.refuses(desk.line({ ...plain, VatRate: 0 }), rates, 'no VAT');
  await desk.refuses(desk.line({ ...plain, ServiceRate: 0.07 }), rates, 'another service charge');
  await desk.refuses(desk.line({ ...plain, PriceIncludesVat: !desk.tax.PricesIncludeVat }), rates, 'VAT on top');
  await desk.refuses(desk.line({ ...plain, TaxSetting: null }), rates, 'no tax setting');
  await desk.refuses(desk.line({ ...plain, ApprovedBy: desk.boss }), /comes with an approval/, 'a name without an approval');
  await desk.refuses(desk.line({ ...plain, Item: null }), /Choose the item/, 'no item');
  const held = (data) => ({ op: 'create', contentType: 'roomNight', id: ctx.id(), data: { Room: desk.room.id, Booking: desk.booking, Hold: 'Guest', Night: `2${ctx.departure.slice(1, 3)}9${ctx.departure.slice(4)}`, MadeOn: ctx.businessDate, ...data } });
  await desk.refuses(held({}), /price of this night from the list/, 'a night without a price');
  await desk.refuses(held({ Rate: desk.otherRate.id }), NEEDS, 'the price of another room type');
  await desk.send(held({ Rate: rate.id }), desk.line(plain), desk.line({ Kind: 'ExtraBed', ...night, UnitPrice: rate.ExtraBed }));
}

async function inTurnOnly(desk) {
  const { item, store, ctx } = desk;
  const line = () => desk.line({ Kind: 'Item', Item: item.id, UnitPrice: item.Price });
  const night = { op: 'create', contentType: 'roomNight', id: ctx.id(), data: { Room: desk.room.id, Booking: desk.booking, Hold: 'Guest', Night: ctx.tomorrow, MadeOn: ctx.businessDate, Rate: desk.rate.id } };
  const release = { op: 'transition', id: desk.night.RoomNight, transition: 'Release', data: { EndedOn: ctx.businessDate } };
  for (const step of [line(), night, release, desk.void(desk.main.id)]) {
    await assert.rejects(store.batch([step], { key: ctx.id() }), (error) => error.status === 422 && /Take a turn on it first/.test(error.message), step.transition ?? step.contentType);
  }
  // Two saves of what was read at the same moment: the later one is told to look again.
  const seen = new Map([[desk.booking, (await store.list('turn', { where: { Bill: desk.booking } })).length]]);
  const both = await Promise.allSettled([1, 2].map(() => store.batch(inTurn(ctx, { bills: [desk.booking] }, [line()], seen), { key: ctx.id() })));
  assert.deepEqual(both.map((b) => b.status).sort(), ['fulfilled', 'rejected']);
  assert.match(both.find((b) => b.reason).reason.message, /Somebody else changed this at the same moment/);
}

/** A guest who came in today, checked out by hand. */
async function leavingIsSettled(desk) {
  const { store, ctx, item } = desk;
  const { booking, rooms } = await desk.go('book', { customer: { LastName: 'Leaving' }, rooms: [{ room: ctx.free }], arrival: ctx.businessDate, departure: ctx.tomorrow, checkInNow: true });
  assert.equal(rooms?.length ?? 1, 1);
  desk.booking = booking;
  const [charge] = await desk.lines();
  const out = (more = {}) => ({ op: 'transition', id: booking, transition: 'CheckOut', data: { ActualOut: new Date(ctx.now).toISOString(), Staying: false, ...more } });
  await desk.refuses(out(), /not settled/, 'leaving with money owed');
  await desk.refuses(out({ BalanceNote: 'Pays later' }), NEEDS, 'with only a note');
  await desk.refuses(out({ BalanceNote: 'Pays later', Approval: await desk.agreed({ Action: 'CheckOut', Amount: 1 }) }), NEEDS, 'approved for less');
  await desk.refuses(out({ BalanceNote: 'Pays later', Approval: await desk.agreed() }), NEEDS, 'approved for something else');
  await desk.go('takePayment', { booking, method: desk.cash.id, amount: charge.LineTotal });
  await desk.go('checkOut', { booking });
  await desk.refuses(desk.line({ Kind: 'Item', Item: item.id, UnitPrice: item.Price }), /has checked out/, 'a charge after leaving');
  await desk.refuses(desk.void(charge.id, { VoidApproval: await desk.agreed(), VoidTakenOff: charge.Gross }), /has checked out/, 'a void after leaving');
  const more = { Room: ctx.free, Booking: booking, Hold: 'Guest', Night: ctx.tomorrow, MadeOn: ctx.businessDate, Rate: (await store.get(charge.RoomNight)).data.Rate };
  await desk.refuses({ op: 'create', contentType: 'roomNight', id: ctx.id(), data: more }, /has checked out/, 'another night after leaving');
  assert.equal((await store.get(booking)).state, 'CheckedOut');
}

/** Rooms and days no other test uses, and a store in which the supervisor signs in for themselves. */
/** A deduction keeps its approval only in the place of the old one, and it goes with the charge it was made from. A charge has its own day and an open bill. */
async function goesWithItsCharge(desk) {
  const { ctx, boss } = desk;
  const plain = (more, id) => desk.line({ Kind: 'Other', UnitPrice: 900, ...more }, id);
  const off = (more, id) => desk.line({ Kind: 'Deduction', UnitPrice: -200, ExemptBack: 0, ...more }, id);
  for (const BusinessDate of ['2025-01-15', '2099-12-31']) await desk.refuses(plain({ BusinessDate }), /day it is made|tax setting/, `a charge of ${BusinessDate}`);
  await desk.refuses(plain({ Kind: 'LateCheckOut', BusinessDate: ctx.tomorrow }), /day it is made/, 'a late check-out of a later day');
  await desk.refuses(desk.line({ Kind: 'ExtraBed', ...desk.night, UnitPrice: desk.rate.ExtraBed, BusinessDate: ctx.tomorrow }), /day it is made/, 'an extra bed on another day than its night');

  const [dinner, first, next] = [ctx.id(), ctx.id(), ctx.id()];
  await desk.send(plain({}, dinner));
  const Approval = await desk.agreed({ Amount: 200 });
  await desk.send(off({ TakenFrom: dinner, TakenOff: 200, ApprovedBy: boss, Approval }, first));
  const copy = { TakenFrom: dinner, BasedOn: first };
  await desk.refuses(off(copy), NEEDS, 'a copy of an approved deduction');
  await desk.refuses(off({ ...copy, Replaces: first }), NEEDS, 'a copy in place of one that stands');
  await desk.send(desk.void(first), off({ ...copy, Replaces: first }, next));
  await desk.refuses(off({ ...copy, Replaces: first }), NEEDS, 'a second one in the same place');

  const enough = await desk.agreed({ Amount: 900 });
  const gone = desk.void(dinner, { VoidApproval: enough, VoidTakenOff: 900 });
  await desk.refuses(gone, /deduction was made from this charge/, 'a void that leaves the deduction');
  await desk.send(desk.void(next), gone);
  assert.equal((await desk.lines()).filter((l) => l.state === 'Posted').length, 3);

  const laundry = ctx.id();
  await desk.send(plain({}, laundry));
  const { booking: over } = await desk.go('book', { customer: { LastName: 'Nobody' }, rooms: [{ room: desk.room.id, rate: desk.rate.id }], arrival: ctx.departure, departure: addDays(ctx.departure, 1) });
  await desk.go('cancelBooking', { booking: over, reason: 'Not coming' });
  const move = [desk.line({ Kind: 'Other', UnitPrice: 900, Booking: over, Replaces: laundry }), desk.void(laundry)];
  await assert.rejects(desk.store.batch(inTurn(ctx, { bills: [desk.booking, over] }, move), { key: ctx.id() }), (error) => error.status === 422 && /moves only to a bill that is still open/.test(error.message));
}

/** What an approval was given for, once and for no more, and one whole charge for a night. */
async function coversWhatWasAsked(desk) {
  const { store, ctx, item, night, rate, boss } = desk;
  const approved = async (Amount, TakenOff) => ({ ApprovedBy: boss, Approval: await desk.agreed({ Amount }), TakenOff });
  await desk.refuses(desk.line({ Kind: 'Item', Item: item.id, UnitPrice: item.Price, ...await approved(100, -6000) }), /never below zero/, 'an amount below zero to make room on an approval');
  await desk.refuses(desk.line({ Kind: 'Deduction', UnitPrice: -6000, ...await approved(100, 100) }), NEEDS, 'more than was approved');

  const cheap = desk.line({ Kind: 'Item', Item: item.id, UnitPrice: Number(item.Price) - 1, ...await approved(1, 1) });
  await desk.send(cheap);
  await desk.refuses(desk.line({ Kind: 'Item', Item: item.id, UnitPrice: Number(item.Price) - 1, Qty: 200, BasedOn: cheap.id }), NEEDS, 'many more at a price that was agreed for one');
  await desk.refuses(desk.line({ Kind: 'Room', ...night, UnitPrice: rate.WithBreakfast }), /already has its room charge/, 'a second charge for the night');
  await desk.refuses([desk.void(desk.main.id, { VoidApproval: await desk.agreed(), VoidTakenOff: desk.main.Gross }), desk.line({ Kind: 'Room', ...night, UnitPrice: rate.WithBreakfast, Qty: 0.01 })], /one whole night/, 'a hundredth of a night');
  await desk.refuses(desk.line({ Kind: 'Deduction', UnitPrice: -10, TakenFrom: desk.main.id, ServiceRate: 0.5, ...await approved(10, 10) }), /VAT and the service charge of the charge|tax setting/, 'a deduction at other rates than its charge');

  // A booking is not called off while its charges stand, and a free night frees nothing else.
  const free = { op: 'transition', id: night.RoomNight, transition: 'Release', data: { EndedOn: ctx.businessDate } };
  await desk.refuses([free, { op: 'transition', id: desk.booking, transition: 'Cancel', data: { Key: desk.booking, EndReason: 'By hand' } }], /still open on this booking/, 'called off with money open');
  assert.equal((await store.get(desk.booking)).state, 'Reserved');
}

const CHECKS = {
  'An approval covers what it was asked for, and a night has one whole charge': coversWhatWasAsked,
  'Money off a bill needs an approval the store checks, not a name': moneyOffNeedsApproval,
  'A charge is taken off once, with approval, and not both ways': takenOffOnce,
  'VAT, service charge and price are those of the lists': pricesFromTheLists,
  'A bill is changed by one person at a time': inTurnOnly,
  'A booking is checked in, cancelled or a no show only in turn': endedInTurn,
  'A deduction keeps its approval only in its place and goes with its charge, and a charge has its own day and an open bill': goesWithItsCharge,
  'A guest leaves with a settled bill or with an approval, and then the bill is closed': leavingIsSettled,
};

for (const [name, check] of Object.entries(CHECKS)) {
  test(name, async () => {
    const hotel = await Hotel.open();
    await hotel.clerkAtWork();
    const supervisor = async (...batch) => {
      hotel.store.user = SUPERVISOR;
      try { return await hotel.store.batch(...batch); } finally { hotel.store.user = CLERK; }
    };
    const ctx = Object.assign(hotel.ctx, { arrival: day(3), departure: day(4), tomorrow: day(1), free: hotel.ids['102'] });
    await check(await ByHand.open(hotel.store, ctx, supervisor));
  });
}

test('A refund by hand needs an approval as well', async () => {
  const hotel = await Hotel.open();
  await hotel.clerkAtWork();
  const desk = await ByHand.open(hotel.store, Object.assign(hotel.ctx, { arrival: day(3), departure: day(4) }));
  const { payment } = await desk.go('takePayment', { booking: desk.booking, method: desk.cash.id, amount: 100 });
  const step = desk.refund();
  step.data.RefundOf = payment;
  await assert.rejects(hotel.store.batch(inTurn(hotel.ctx, { bills: [desk.booking], shifts: [hotel.ctx.shift] }, [step]), { key: 'refund' }), NEEDS);
});

test('A package below its price needs approval, and its extra guests at their own price do not', async () => {
  const hotel = await Hotel.open();
  const pack = crypto.randomUUID();
  await hotel.store.batch([{ op: 'create', contentType: 'hotelPackage', id: pack, data: { Name: 'Birthday', Price: 20000, GuestsIncluded: 50, ExtraGuestPrice: 350 } }], { key: 'pack' });
  const booking = await hotel.book({ rooms: ['HALL'] });
  hotel.as(CLERK);
  await hotel.do('addCharge', { booking, kind: 'Package', package: pack, guests: 60 });
  const id = crypto.randomUUID();
  const data = { Key: id, Booking: booking, Kind: 'Package', Package: pack, BusinessDate: day(0), MadeOn: day(0), Description: 'By hand', Qty: 1, UnitPrice: 300, DiscountKind: 'None', TaxSetting: hotel.ids.tax, PriceIncludesVat: true, VatRate: 0.12, ServiceRate: 0 };
  const low = (UnitPrice) => hotel.store.batch(inTurn(hotel.ctx, { bills: [booking] }, [{ op: 'create', contentType: 'folioLine', id, data: { ...data, UnitPrice } }]), { key: `low ${UnitPrice}` });
  await assert.rejects(low(300), NEEDS);
  assert.equal((await hotel.totals(booking)).charges, 5600 + 20000 + 3500);
});

test('A price kept from before the price list went up can be corrected by a clerk', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  const rate = await hotel.store.get(hotel.ids.rate);
  await hotel.store.update(rate.id, { ...rate.data, RoomOnly: 1500 });
  hotel.as(CLERK);
  await hotel.do('extendStay', { booking, departure: day(3) });
  await hotel.do('moveRoom', { booking, fromRoom: hotel.ids['101'], toRoom: hotel.ids['102'], keepPrice: true });
  await hotel.do('applyDiscount', { booking, discount: { kind: 'Senior', people: 1, entitled: 1, ids: ['OSCA-1'], names: ['Ana Sample'] } });
  assert.equal((await hotel.totals(booking)).charges, 3 * 800);
});

test('A finished day with every kind of approved line is taken back in full by the owner', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: [{ room: '101', price: 900 }], nights: 3, discount: { kind: 'Manual', percentOff: 10 } });
  const { line } = await hotel.do('addCharge', { booking, kind: 'Deduction', description: 'Cold food', unitPrice: 50, qty: 2, reason: 'Cold' });
  await hotel.nextDay(1);
  const main = (await hotel.bill(booking)).lines.find((l) => l.Night === day(0));
  for (const id of [line, main.id]) await hotel.do('voidCharge', { line: id, reason: 'Wrong guest' });
  assert.equal((await hotel.totals(booking)).charges, 2 * 810);
});

test('A night that was slept is given up only with an approval', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.nextDay(1);
  hotel.at(1, '23:30').as(CLERK);
  const nights = await rows(hotel.store, 'roomNight', { where: { Booking: booking } });
  const release = (night, more = {}) => hotel.store.batch(inTurn(hotel.ctx, { bills: [booking] }, [{ op: 'transition', id: nights.find((n) => n.Night === night).id, transition: 'Release', data: { EndedOn: day(1), ...more } }]), { key: crypto.randomUUID() });
  await assert.rejects(release(day(0)), NEEDS);
  await release(day(2));
  const approval = { op: 'create', contentType: 'approval', id: crypto.randomUUID(), data: { Action: 'Bill', Subject: booking, Amount: 0, ApprovedBy: hotel.ids.Supervisor, RequestedBy: hotel.ids['Front desk'], Reason: 'Room was flooded', BusinessDate: day(1) } };
  hotel.as(SUPERVISOR);
  await hotel.store.batch([approval], { key: crypto.randomUUID() });
  hotel.as(CLERK);
  await release(day(0), { ReleaseApproval: approval.id });
  assert.equal((await rows(hotel.store, 'roomNight', { where: { Booking: booking }, state: 'Released' })).length, 2);
});

test('A guest cannot come in on the room somebody else took, and the room they took is not changed', async () => {
  const hotel = await Hotel.open();
  const first = await hotel.book();
  const second = await hotel.book({ rooms: ['102'], checkInNow: false });
  const { RoomTaken } = (await hotel.store.get(first)).data;
  const enter = { op: 'transition', id: second, transition: 'CheckIn', data: { ActualIn: hotel.ctx.now.toISOString(), Staying: true, RoomTaken } };
  await assert.rejects(hotel.store.batch([enter], { key: 'enter' }), /must be taken for this booking/);
  await hotel.do('checkIn', { booking: second });
  const { data } = await hotel.store.get(second);
  await assert.rejects(hotel.store.update(second, { ...data, RoomTaken }), /is not edited/);
});

/** A booking is ended, opened again or checked in only by somebody who has the turn on it. */
async function endedInTurn(desk) {
  const { store, ctx, booking } = desk;
  const move = (transition, data) => ({ op: 'transition', id: booking, transition, data });
  const use = { op: 'create', contentType: 'roomUse', id: ctx.id(), data: { Room: desk.night.Room, Booking: booking, RoomNight: desk.night.RoomNight, EnteredOn: ctx.businessDate } };
  const alone = { 'a cancel': [move('Cancel', { EndReason: 'By hand', Key: booking })], 'a no show': [move('MarkNoShow', { EndReason: 'By hand', Key: booking })], 'a check-in': [use, move('CheckIn', { ActualIn: new Date(ctx.now).toISOString(), Staying: true, RoomTaken: use.id })] };
  assert.equal(Object.keys(alone).length, 3);
  for (const [what, steps] of Object.entries(alone)) {
    await assert.rejects(store.batch(steps, { key: ctx.id() }), (error) => error.status === 422 && /Take a turn on it first/.test(error.message), what);
  }
  for (const name of ['Cancel', 'MarkNoShow']) await desk.refuses(move(name, { EndReason: 'By hand', Key: ctx.shift }), /under its own id/, `${name} with the turn of something else`);
  assert.equal((await store.get(booking)).state, 'Reserved');
  await desk.go('cancelBooking', { booking, reason: 'Changed plans' });
  assert.equal((await store.get(booking)).state, 'Cancelled');
}

test('A booking is opened again only in turn', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await hotel.pay(booking, 1120);
  await hotel.do('checkOut', { booking });
  hotel.as(SUPERVISOR);
  const again = { op: 'transition', id: booking, transition: 'Reopen', data: { BalanceNote: 'By hand', Staying: true } };
  await assert.rejects(hotel.store.batch([again], { key: 'again' }), /Take a turn on it first/);
  await hotel.store.batch(inTurn(hotel.ctx, { bills: [booking] }, [again]), { key: 'in turn' });
  assert.equal((await hotel.store.get(booking)).state, 'InHouse');
});

test('The server writes the usual price and who wrote a charge, and a charge is not dated back', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.as(CLERK).book({ rooms: [{ room: '101', rate: hotel.ids.lowRate }] });
  const [line] = await rows(hotel.store, 'folioLine');
  assert.deepEqual([line.UnitPrice, Number(line.UsualPrice), line.EnteredBy], [1008, 1120, CLERK.id]);
  const { Gross, EntitledGross, EntitledDue, LessVat, StatutoryDiscount, RestDue, OtherDiscount, ExemptSales, TaxBase, VatAmount, VatableSales, ServiceCharge, LineTotal, state, id, ...typed } = line;
  await hotel.as(OWNER).do('voidCharge', { line: id, reason: 'Written again' });
  hotel.as(CLERK);
  const send = (more) => {
    const Key = crypto.randomUUID();
    return hotel.store.batch(inTurn(hotel.ctx, { bills: [booking] }, [{ op: 'create', contentType: 'folioLine', id: Key, data: { ...typed, Key, ...more } }]), { key: Key }).then(() => hotel.store.get(Key));
  };
  const { data } = await send({ UsualPrice: '1', EnteredBy: OWNER.id });
  assert.deepEqual([Number(data.UsualPrice), data.EnteredBy], [1120, CLERK.id]);
  const loose = { Kind: 'Other', Room: null, RoomNight: null, Night: null };
  await assert.rejects(send({ ...loose, MadeOn: day(-3) }), /on the day it is made/);
  await assert.rejects(send({ ...loose, MadeOn: day(3) }), /on the day it is made/);
});

test('On a running server a clerk is refused by the server itself', live, async (t) => {
  const signIn = async (name) => {
    const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
    await store.login(name, SUITE_STAFF_PASSWORD);
    return store;
  };
  const [store, supervisor] = await Promise.all([SUITE_CLERK, SUITE_SUPERVISOR].map(signIn));
  const manila = (time) => new Date(time + 8 * 3600000).toISOString().slice(0, 10);
  const names = Object.entries(CHECKS);
  assert.equal(names.length, 8);
  let shift = null;
  for (const [name, check] of names) {
    await t.test(name, async () => {
      // Far enough ahead, and never the same night twice, so that the test can run again.
      const start = Date.now() + (400 + Math.floor(Math.random() * 3000)) * 86400000;
      const states = await rows(store, 'roomUse', { state: 'In' });
      const rates = await rows(store, 'roomRate');
      const today = manila(Date.now());
      const [held, last] = [await rows(store, 'roomNight', { where: { Night: today } }), await rows(store, 'roomState')];
      const free = (await rows(store, 'room')).find((r) => rates.some((p) => p.DefaultFor === r.RoomType) && ![...states, ...held].some((s) => s.Room === r.id) && !last.some((s) => s.Room === r.id));
      const ctx = {
        now: new Date(), businessDate: today, user: { ...store.user, role: 'Front desk' }, shift, settings: {}, id: () => crypto.randomUUID(),
        arrival: manila(start), departure: manila(start + 86400000), tomorrow: manila(Date.now() + 86400000), free: free.id,
      };
      await check(await ByHand.open(store, ctx, (...batch) => supervisor.batch(...batch)));
      shift = ctx.shift;
    });
  }
});
