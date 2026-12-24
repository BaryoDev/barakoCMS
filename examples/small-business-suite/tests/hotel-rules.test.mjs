// What the store itself refuses a clerk, whatever program sends it: these steps are written by hand and never pass through a command.
// The same on a running server, as somebody of the role Front desk:
//   SUITE_SERVER=http://127.0.0.1:5141 SUITE_CLERK=dan@staff.invalid SUITE_CLERK_PASSWORD=... node --test tests/hotel-rules.test.mjs
// The server needs a hotel with a room, a room price, an item with a price, and staff in the positions Supervisor and Front desk.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import * as commands from '../web/parts/hotel/commands.mjs';
import { mirrorId } from '../web/parts/hotel/commands/lines.mjs';
import { CLERK, Hotel, day, packageDocument } from './hotel-helper.mjs';

const { SUITE_SERVER, SUITE_CLERK, SUITE_CLERK_PASSWORD } = process.env;
const live = { skip: SUITE_SERVER && SUITE_CLERK ? false : 'SUITE_SERVER and SUITE_CLERK are not set' };

const rows = async (store, type, options) => (await store.list(type, options)).map((e) => ({ ...e.data, id: e.id }));

/** A guest in a room with breakfast and an extra bed, and what the hand-written steps refer to. */
async function stay(store, ctx) {
  const go = async (name, input) => {
    const { steps, key, result } = await commands[name](store, input, ctx);
    await store.batch(steps, { key });
    return result;
  };
  if (!ctx.shift) ctx.shift = (await go('openShift', { drawer: `Test ${ctx.id().slice(0, 8)}`, openingCash: 0 })).shift;
  const [rates, rooms, staff, items, methods] = await Promise.all(['roomRate', 'room', 'staff', 'item', 'payMethod'].map((type) => rows(store, type)));
  const rate = rates.find((r) => r.WithBreakfast && r.ExtraBed && r.ExtraBreakfast);
  const room = rooms.find((r) => r.RoomType === rate.RoomType);
  const from = ctx.arrival;
  const { booking, customer } = await go('book', {
    customer: { LastName: 'Rules' }, rooms: [{ room: room.id, rate: rate.id, breakfast: true, extraBeds: 1, extraBreakfasts: 1 }], arrival: from, departure: ctx.departure,
  });
  const cash = methods.find((m) => m.Kind === 'Cash');
  const { payment } = await go('takePayment', { booking, method: cash.id, amount: 100 });
  const lines = await rows(store, 'folioLine', { where: { Booking: booking } });
  assert.equal(lines.length, 3);
  const by = (position) => staff.find((s) => s.Position === position).id;
  return { go, booking, customer, cash, payment, rate, room, item: items.find((i) => i.Price > 1), main: lines.find((l) => l.Kind === 'Room'), supervisor: by('Supervisor'), clerk: by('Front desk') };
}

async function clerkCannot(store, ctx) {
  const s = await stay(store, ctx);
  const line = (data) => ({ op: 'create', contentType: 'folioLine', id: ctx.id(), data: { Booking: s.booking, BusinessDate: ctx.businessDate, Description: 'By hand', Qty: 1, DiscountKind: 'None', PriceIncludesVat: true, VatRate: 0.12, ...data } });
  const night = { Room: s.room.id, RoomNight: s.main.RoomNight, Night: s.main.Night };
  const low = (price) => Number(price) - 1;
  const refund = {
    op: 'create', contentType: 'payment', id: ctx.id(),
    data: { Kind: 'Refund', Method: s.cash.id, MethodKind: 'Cash', Amount: 10, Booking: s.booking, Customer: s.customer, Shift: ctx.shift, BusinessDate: ctx.businessDate, PaidAt: new Date(ctx.now).toISOString(), Seq: 50, RefundOf: s.payment },
  };
  const needsApproval = {
    refund,
    deduction: line({ Kind: 'Deduction', UnitPrice: -50 }),
    'manual discount': line({ Kind: 'Other', UnitPrice: 100, DiscountKind: 'Manual', PercentOff: 10 }),
    'room price': line({ Kind: 'Room', ...night, UnitPrice: low(s.rate.WithBreakfast) }),
    'extra bed': line({ Kind: 'ExtraBed', ...night, UnitPrice: low(s.rate.ExtraBed) }),
    'extra breakfast': line({ Kind: 'ExtraBreakfast', ...night, UnitPrice: low(s.rate.ExtraBreakfast) }),
    item: line({ Kind: 'Item', Item: s.item.id, UnitPrice: low(s.item.Price) }),
  };
  const send = (step, more = {}) => store.batch([{ ...step, id: ctx.id(), data: { ...step.data, ...more } }], { key: ctx.id() });
  const names = Object.keys(needsApproval);
  assert.equal(names.length, 7);
  for (const name of names) {
    const refusedBy = async (more) => assert.rejects(send(needsApproval[name], more), (error) => {
      assert.equal(error.status, 422, `${name}: ${error.status} ${error.message}`);
      assert.match(error.message, /owner or a supervisor/i, name);
      return true;
    }, name);
    await refusedBy({});
    await refusedBy({ ApprovedBy: s.clerk });
  }
  const refusedFor = (step, message) => assert.rejects(store.batch([step], { key: ctx.id() }), (error) => error.status === 422 && message.test(error.message));
  await refusedFor(line({ Kind: 'Other', UnitPrice: 100, Qty: -1 }), /must take back a charge/);
  await refusedFor(line({ Kind: 'Room', ...night, UnitPrice: s.main.UnitPrice, Qty: -2, BasedOn: s.main.id }), /must take back a charge/);
  await refusedFor(line({ Kind: 'Room', UnitPrice: 99999 }), /belongs to a night/);
  assert.equal((await rows(store, 'folioLine', { where: { Booking: s.booking } })).length, 3);

  for (const name of names) await send(needsApproval[name], { ApprovedBy: s.supervisor });
  // A line that takes a charge back, and one in its place at the same price, need nobody.
  const { RoomNight, Night, Room, Kind, UnitPrice } = s.main;
  await store.batch([
    { ...line({ Kind, Room, RoomNight, Night, UnitPrice, Qty: -1, BasedOn: s.main.id }), id: mirrorId(s.main.id) }, line({ Kind, Room, RoomNight, Night, UnitPrice, BasedOn: s.main.id }),
  ], { key: ctx.id() });
  assert.equal((await rows(store, 'folioLine', { where: { Booking: s.booking } })).length, 3 + 6 + 2);
}

test('The store refuses a clerk without approval, also when no command is used', async () => {
  const hotel = await Hotel.open();
  hotel.as(CLERK);
  await clerkCannot(hotel.store, Object.assign(hotel.ctx, { arrival: day(3), departure: day(4) }));
});

test('A package below its price needs approval, and its extra guests at their own price do not', async () => {
  const hotel = await Hotel.open();
  const pack = crypto.randomUUID();
  await hotel.store.batch([{ op: 'create', contentType: 'hotelPackage', id: pack, data: { Name: 'Birthday', Price: 20000, GuestsIncluded: 50, ExtraGuestPrice: 350 } }], { key: 'pack' });
  const booking = await hotel.book({ rooms: ['HALL'] });
  hotel.as(CLERK);
  await hotel.do('addCharge', { booking, kind: 'Package', package: pack, guests: 60 });
  const data = { Booking: booking, Kind: 'Package', Package: pack, BusinessDate: day(0), Description: 'By hand', Qty: 1, UnitPrice: 19000, DiscountKind: 'None', PriceIncludesVat: true, VatRate: 0.12 };
  await assert.rejects(hotel.store.batch([{ op: 'create', contentType: 'folioLine', id: crypto.randomUUID(), data }], { key: 'low' }), /owner or a supervisor/);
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

test('On a running server a clerk is refused by the server itself', live, async () => {
  const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
  await store.login(SUITE_CLERK, SUITE_CLERK_PASSWORD);
  const now = new Date();
  const today = now.toISOString().slice(0, 10);
  // Far enough ahead, and never the same night twice, so that the test can run again.
  const start = Date.now() + (400 + Math.floor(Math.random() * 3000)) * 86400000;
  const [arrival, departure] = [0, 1].map((n) => new Date(start + n * 86400000).toISOString().slice(0, 10));
  await clerkCannot(store, { now, businessDate: today, user: store.user, settings: {}, id: () => crypto.randomUUID(), arrival, departure });
});
