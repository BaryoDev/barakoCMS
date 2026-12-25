// What a clerk could still do to a bill without anybody agreeing: by raw requests, as another program would send them, and with the normal commands.
import test from 'node:test';
import assert from 'node:assert/strict';
import { postDay } from '../web/parts/hotel/commands.mjs';
import { bill } from '../web/parts/hotel/reports.mjs';
import { unusualPrices } from '../web/parts/hotel/reports/prices.mjs';
import { run } from '../web/engine/run.mjs';
import { saveTaxRates } from '../web/parts/shared/tax-rates.mjs';
import { inTurn } from '../web/parts/shared/turns.mjs';
import { CLERK, Hotel, OWNER, SUPERVISOR, day, refused, senior } from './hotel-helper.mjs';

const NEEDS = /owner or a supervisor/;
const said = (promise, message) => assert.rejects(promise, (error) => {
  assert.equal(error.status, 422, error.message);
  assert.match(error.message, message);
  return true;
});

async function atWork(more = {}) {
  const hotel = await Hotel.open({ ...more, shift: false });
  return hotel.clerkAtWork();
}

async function open(nights = 2, more = {}) {
  const hotel = await atWork(more);
  hotel.booking = await hotel.book({ nights });
  return hotel;
}

const send = (hotel, steps, bills = [hotel.booking]) => hotel.store.batch(inTurn(hotel.ctx, { bills, shifts: [] }, steps), { key: crypto.randomUUID() });
const line = (hotel, data, id = crypto.randomUUID()) => ({
  op: 'create', contentType: 'folioLine', id, data: {
    Key: id, Booking: hotel.booking, Kind: 'Restaurant', Description: 'By hand', Qty: 1, UnitPrice: 900, BusinessDate: hotel.ctx.businessDate, MadeOn: hotel.ctx.businessDate,
    DiscountKind: 'None', TaxSetting: hotel.ids.tax, PriceIncludesVat: true, VatRate: 0.12, ServiceRate: 0, ...data,
  },
});
const night = (hotel, Night, data = {}, id = crypto.randomUUID()) => ({
  op: 'create', contentType: 'roomNight', id, data: { Room: hotel.ids['101'], Night, Booking: hotel.booking, Hold: 'Guest', Rate: hotel.ids.rate, RateName: 'Normal', Breakfast: false, MadeOn: hotel.ctx.businessDate, ...data },
});
const nightLine = (hotel, held, data = {}, id = undefined) => line(hotel, { Kind: 'Room', Room: held.data.Room, RoomNight: held.id, Night: held.data.Night, BusinessDate: held.data.Night > hotel.ctx.businessDate ? held.data.Night : hotel.ctx.businessDate, UnitPrice: 1120, ...data }, id);
const voids = (hotel, id, data = {}) => ({ op: 'transition', id, transition: 'Void', data: { VoidReason: 'By hand', EndedOn: hotel.ctx.businessDate, ...data } });
const frees = (hotel, id, data = {}) => ({ op: 'transition', id, transition: 'Release', data: { EndedOn: hotel.ctx.businessDate, ...data } });
const charges = async (hotel, booking = hotel.booking) => (await hotel.totals(booking)).charges;
const linesOf = async (hotel, booking = hotel.booking) => (await hotel.bill(booking)).lines;
const heldNights = async (hotel) => (await hotel.store.list('roomNight', { where: { Booking: hotel.booking }, state: 'Held' })).sort((a, b) => (a.data.Night < b.data.Night ? -1 : 1));
const roomLine = async (hotel, Night) => (await linesOf(hotel)).find((l) => l.Kind === 'Room' && l.Night === Night);

/** An approval that the supervisor really gave, for this bill and this amount. */
async function agreed(hotel, amount, booking = hotel.booking) {
  const id = crypto.randomUUID();
  const by = hotel.store.user;
  hotel.store.user = SUPERVISOR;
  await hotel.store.batch([{ op: 'create', contentType: 'approval', id, data: { Action: 'Bill', Subject: booking, Amount: amount, ApprovedBy: hotel.ids.Supervisor, RequestedBy: hotel.ids['Front desk'], Reason: 'Agreed', BusinessDate: hotel.ctx.businessDate } }], { key: id });
  hotel.store.user = by;
  return id;
}

// --- Amounts that a rule adds up --------------------------------------------------------------

test('An approval of 100 does not grow by a line that says it took less than nothing off', async () => {
  const hotel = await open();
  const Approval = await agreed(hotel, 100);
  const by = { Approval, ApprovedBy: hotel.ids.Supervisor };
  await said(send(hotel, [line(hotel, { UnitPrice: 1, ...by, TakenOff: -6000 })]), /below zero/);
  // The other amount belongs to a void, and so do its approval, its reason and its day. A new charge has none of them.
  for (const more of [{ VoidTakenOff: -6000 }, { VoidApproval: Approval }, { VoidTakenOff: 0 }, { VoidReason: 'x' }, { EndedOn: day(0) }]) await said(send(hotel, [line(hotel, { UnitPrice: 1, ...more })]), /belong to a void/);
  await send(hotel, [line(hotel, { UnitPrice: 1, ...by, TakenOff: 0 })]);
  const off = (amount) => line(hotel, { Kind: 'Deduction', UnitPrice: -amount, ExemptBack: 0, ...by, TakenOff: amount });
  await said(send(hotel, [off(2240)]), NEEDS);
  await send(hotel, [off(60)]);
  await said(send(hotel, [off(41)]), NEEDS);
  await send(hotel, [off(40)]);
  assert.equal(await charges(hotel), 2141);
});

test('A void does not say either that it took less than nothing off', async () => {
  const hotel = await open();
  const VoidApproval = await agreed(hotel, 100);
  const ids = [];
  for (const UnitPrice of [0, 900]) {
    const step = line(hotel, { UnitPrice });
    ids.push(step.id);
    await send(hotel, [step]);
  }
  await said(send(hotel, [voids(hotel, ids[0], { VoidApproval, VoidTakenOff: -6000 })]), /below zero/);
  await said(send(hotel, [voids(hotel, ids[1], { VoidApproval, VoidTakenOff: 900 })]), NEEDS);
  assert.equal(await charges(hotel), 3140);
});

test('A line of nothing is no charge, and what an agent gets is never below zero', async () => {
  const hotel = await open();
  await said(send(hotel, [line(hotel, { Qty: 0 })]), /quantity/i);
  const { Customer } = (await hotel.store.get(hotel.booking)).data;
  const stay = (data) => hotel.store.batch([{ op: 'create', contentType: 'booking', id: crypto.randomUUID(), data: { Customer, GuestName: 'Made up', Arrival: day(3), Departure: day(4), Adults: 1, Source: 'Agent', ...data } }], { key: crypto.randomUUID() });
  for (const data of [{ AgentPercent: -1 }, { AgentPercent: 101 }, { AgentAmount: -1 }]) await said(stay(data), /agent/i);
  await stay({ AgentPercent: 10, AgentAmount: 0 });
});

test('What the server writes on a charge or a night cannot be made up', async () => {
  const hotel = await open();
  const made = line(hotel, { UsualPrice: '1', EnteredBy: OWNER.id, CarriedFrom: 'x', HandedOn: 7, NightOf: 'x' });
  await send(hotel, [made]);
  const { data } = await hotel.store.get(made.id);
  assert.deepEqual([data.UsualPrice, data.EnteredBy, data.CarriedFrom, Number(data.HandedOn), data.NightOf], ['0', CLERK.id, '', 0, '']);
  await said(send(hotel, [night(hotel, day(5), { Unused: 'yes' })]), /when it is given up/);
  await said(send(hotel, [night(hotel, day(5), { EndedOn: day(0) })]), /when it is given up/);
});

// --- Nights given up --------------------------------------------------------------------------

test('A charge is not taken off by naming a night that was given up', async () => {
  const hotel = await open();
  const { line: dinner } = await hotel.do('addCharge', { booking: hotel.booking, kind: 'Restaurant', description: 'Dinner', unitPrice: 2000 });
  const extra = night(hotel, day(5));
  await send(hotel, [extra]);
  const night2 = (await heldNights(hotel)).find((n) => n.data.Night === day(1));
  // Only what is charged by the night names a night, and only one that is held for this bill.
  await said(send(hotel, [line(hotel, { Kind: 'Other', UnitPrice: 2000, RoomNight: extra.id, Night: day(5), BusinessDate: day(5) })]), /charged by the night/);
  // A dinner does not become an extra bed of a night to come, and a night that was slept does not become another one.
  const bed = (data) => nightLine(hotel, extra, { Kind: 'ExtraBed', UnitPrice: 2000, ...data });
  await said(send(hotel, [bed({ Replaces: dinner, BasedOn: dinner }), voids(hotel, dinner)]), /same night/);
  const first = await roomLine(hotel, day(0));
  await said(send(hotel, [nightLine(hotel, extra, { Replaces: first.id, BasedOn: first.id }), voids(hotel, first.id)]), /same night/);
  await send(hotel, [frees(hotel, extra.id)]);
  await said(send(hotel, [bed({})]), /held for this bill/);
  // The normal way for a night to come is still free: it is given up, and its charge goes with it.
  await send(hotel, [frees(hotel, night2.id), voids(hotel, (await roomLine(hotel, day(1))).id)]);
  assert.equal(await charges(hotel), 3120);
});

test('A night of another booking is not charged as if it were of this one', async () => {
  const hotel = await open(1);
  const { booking: other } = await hotel.do('book', { customer: { LastName: 'Friend' }, rooms: [{ room: hotel.ids['102'] }], arrival: day(3), departure: day(5), adults: 1, source: 'WalkIn' });
  const [theirs] = await hotel.store.list('roomNight', { where: { Booking: other }, state: 'Held' });
  await said(send(hotel, [nightLine(hotel, theirs)], [hotel.booking, other]), /held for this bill/);
});

test('A guest who is in the room does not lose tonight from the bill without approval, in the morning or late in the evening', async () => {
  for (const [time, clock] of [['10:00', 1], ['23:30', 1], ['00:30', 2]]) {
    const hotel = await open(3);
    await hotel.nextDay(1);
    hotel.at(1, time, clock);
    const tonight = (await heldNights(hotel)).find((n) => n.data.Night === day(1));
    const charge = await roomLine(hotel, day(1));
    await said(send(hotel, [frees(hotel, tonight.id), voids(hotel, charge.id)]), NEEDS);
    await assert.rejects(send(hotel, [frees(hotel, tonight.id, { Unused: 'yes' }), voids(hotel, charge.id)]));
    if (clock === 1) {
      await refused(hotel.do('shortenStay', { booking: hotel.booking, departure: day(1) }), NEEDS);
      const { balance } = await hotel.do('shortenStay', { booking: hotel.booking, departure: day(1), approvedBy: hotel.ids.Supervisor });
      assert.equal(balance, 1120);
      const { VoidTakenOff, VoidApproval } = (await hotel.store.get(charge.id)).data;
      assert.equal(VoidTakenOff, 1120);
      assert.equal((await hotel.store.get(VoidApproval)).data.ApprovedBy, hotel.ids.Supervisor);
    }
    assert.equal(await charges(hotel), clock === 1 ? 1120 : 3360, time);
  }
});

test('Tomorrow is given up by the clerk alone, and so is everything of a guest who never came', async () => {
  const hotel = await open(3);
  hotel.at(0, '23:30');
  await hotel.do('shortenStay', { booking: hotel.booking, departure: day(1) });
  assert.equal(await charges(hotel), 1120);
  const { booking } = await hotel.do('book', { customer: { LastName: 'Never' }, rooms: [{ room: hotel.ids['102'] }], arrival: day(0), departure: day(2), adults: 1, source: 'Phone' });
  await hotel.do('markNoShow', { booking, reason: 'Did not come' });
  assert.equal(await charges(hotel, booking), 0);
});

test('Leaving a day early in the check-out asks for approval, and moving rooms tonight does not', async () => {
  const hotel = await open(2);
  await hotel.do('moveRoom', { booking: hotel.booking, fromRoom: hotel.ids['101'], toRoom: hotel.ids['102'] });
  await hotel.do('setBreakfast', { booking: hotel.booking, room: hotel.ids['102'], on: true });
  assert.equal(await charges(hotel), 2688);
  await refused(hotel.do('setBreakfast', { booking: hotel.booking, room: hotel.ids['102'], on: false }), NEEDS);
  await hotel.pay(hotel.booking, 1344);
  await hotel.nextDay(1);
  await refused(hotel.do('checkOut', { booking: hotel.booking }), NEEDS);
  await hotel.do('checkOut', { booking: hotel.booking, approvedBy: hotel.ids.Supervisor });
  assert.equal(await charges(hotel), 1344);
});

// --- Nights and quantities --------------------------------------------------------------------

test('A room night is one whole night, once for each room and night', async () => {
  const hotel = await open(1);
  const held = night(hotel, day(3));
  await said(send(hotel, [held, nightLine(hotel, held, { Qty: 0.01 })]), /one whole night/);
  await said(send(hotel, [held, nightLine(hotel, held, { Qty: 2 })]), /one whole night/);
  await said(send(hotel, [held, nightLine(hotel, held), nightLine(hotel, held)]), /already has its room charge/);
  await said(send(hotel, [held, nightLine(hotel, held), nightLine(hotel, held, { Kind: 'ExtraBed', UnitPrice: 350, Qty: 0.5 })]), /whole/);
  await said(send(hotel, [held, nightLine(hotel, held), nightLine(hotel, held, { Kind: 'Function' })]), /already has its room charge/);
  await send(hotel, [held, nightLine(hotel, held), nightLine(hotel, held, { Kind: 'ExtraBed', UnitPrice: 350, Qty: 2 })]);
  assert.equal(await charges(hotel), 2940);
  const first = await roomLine(hotel, day(0));
  // In its place there is one again, and never a part of one.
  await said(send(hotel, [nightLine(hotel, { id: first.RoomNight, data: { Room: first.Room, Night: day(0) } }, { Qty: 0.5, Replaces: first.id, BasedOn: first.id }), voids(hotel, first.id)]), /one whole night/);
  await refused(hotel.do('correctCharge', { line: first.id, change: { qty: 2 }, reason: 'x' }), /one whole night/);
  await hotel.do('correctCharge', { line: first.id, change: { unitPrice: 1200 }, reason: 'Better room' });
  assert.equal(await charges(hotel), 3020);
});

test('A guest does not leave with a night that nobody charged, and the posting of that day says so', async () => {
  const hotel = await open(1);
  await hotel.pay(hotel.booking, 1120);
  await send(hotel, [night(hotel, day(0), { Room: hotel.ids['102'] })]);
  assert.deepEqual((await bill(hotel.store, { booking: hotel.booking })).uncharged.map((n) => [n.night, n.room]), [[day(0), '102']]);
  await hotel.nextDay(1);
  await refused(hotel.do('checkOut', { booking: hotel.booking }), /night of 2 Mar in room 102 has no charge/i);
  const [use] = await hotel.store.list('roomUse', { where: { Booking: hotel.booking }, state: 'In' });
  const out = { op: 'transition', id: hotel.booking, transition: 'CheckOut', data: { ActualOut: hotel.ctx.now.toISOString(), Staying: false } };
  await said(send(hotel, [{ op: 'transition', id: use.id, transition: 'Leave', data: { LeftOn: day(1) } }, out]), /no room charge/);
  hotel.as(OWNER);
  const { warnings, posted } = await hotel.do('postDay', { date: day(0) });
  assert.equal(posted, true);
  assert.match(warnings.join(' '), /room 102.*no charge/i);
  const { uncharged } = await unusualPrices(hotel.store, day(0), []);
  assert.deepEqual(uncharged.map((n) => [n.room, n.guest]), [['102', 'Guest Sample']]);
  // Even when nothing is new for the books, it is said again.
  assert.match((await run(hotel.store, postDay, { date: day(0) }, hotel.ctx)).result.warnings.join(' '), /room 102/i);
  hotel.as(CLERK);
  await hotel.do('checkOut', { booking: hotel.booking, balanceNote: 'Room of the driver', approvedBy: hotel.ids.Supervisor });
});

test('A free night is a charge of nothing that somebody agreed to, and the owner sees it', async () => {
  const hotel = await atWork();
  const gift = { customer: { LastName: 'Winner' }, rooms: [{ room: hotel.ids['101'], price: 0 }], arrival: day(0), departure: day(1), adults: 1, checkInNow: true, source: 'WalkIn', reason: 'Prize of the raffle' };
  await refused(hotel.do('book', gift), NEEDS);
  const { booking } = await hotel.do('book', { ...gift, approvedBy: hotel.ids.Supervisor });
  assert.equal(await charges(hotel, booking), 0);
  const { cheaper, uncharged } = await unusualPrices(hotel.store, day(0), [{ id: hotel.ids.Supervisor, Name: 'Sol Cruz' }]);
  assert.deepEqual(cheaper.map((r) => [r.guest, r.price, r.usual, r.below, r.approvedBy]), [['Winner', 0, 1120, 1120, 'Sol Cruz']]);
  assert.deepEqual(uncharged, []);
  await hotel.nextDay(1);
  await hotel.do('checkOut', { booking });
});

test('A price list that is switched off is not used for a new night', async () => {
  const hotel = await open(1);
  await hotel.do('changeRate', { booking: hotel.booking, room: hotel.ids['101'], rate: hotel.ids.lowRate, reason: 'Low season', approvedBy: hotel.ids.Supervisor });
  const { data } = await hotel.store.get(hotel.ids.lowRate);
  hotel.as(OWNER);
  await hotel.store.update(hotel.ids.lowRate, { ...data, Inactive: true });
  hotel.as(CLERK);
  await said(send(hotel, [night(hotel, day(3), { Rate: hotel.ids.lowRate })]), /switched off/);
  await refused(hotel.do('addRoom', { booking: hotel.booking, room: hotel.ids['102'], rate: hotel.ids.lowRate }), /not used any more/);
  // A guest who has that price keeps it when the stay changes.
  await hotel.do('moveRoom', { booking: hotel.booking, fromRoom: hotel.ids['101'], toRoom: hotel.ids['102'], keepPrice: true });
  await hotel.do('extendStay', { booking: hotel.booking, departure: day(2) });
  assert.equal(await charges(hotel), 2016);
});

// --- One approval, one price ------------------------------------------------------------------

test('A low price that was agreed once is not the price of the next ones', async () => {
  const hotel = await open(1);
  const { line: towel } = await hotel.do('addCharge', { booking: hotel.booking, item: hotel.ids.towel, unitPrice: 10, reason: 'Torn', approvedBy: hotel.ids.Supervisor });
  const more = (data) => line(hotel, { Kind: 'Item', Item: hotel.ids.towel, UnitPrice: 10, ...data });
  await said(send(hotel, [more({ Qty: 200, BasedOn: towel })]), NEEDS);
  await said(send(hotel, [more({ BasedOn: towel })]), NEEDS);
  // In its place: as many as were agreed, and not one more.
  await said(send(hotel, [more({ Qty: 200, BasedOn: towel, Replaces: towel }), voids(hotel, towel)]), NEEDS);
  await refused(hotel.do('correctCharge', { line: towel, change: { qty: 2 }, reason: 'One more' }), NEEDS);
  const { line: next } = await hotel.do('correctCharge', { line: towel, change: { description: 'Towel, torn' }, reason: 'Wording' });
  assert.equal(await charges(hotel), 1130);
  await said(send(hotel, [more({ BasedOn: towel, Replaces: towel })]), NEEDS);
  // Two of them need an approval for the second one only: 75 less 10 is 65.
  const { line: two } = await hotel.do('correctCharge', { line: next, change: { qty: 2 }, reason: 'One more', approvedBy: hotel.ids.Supervisor });
  assert.equal((await hotel.store.get(two)).data.TakenOff, 65);
  assert.equal(await charges(hotel), 1140);
});

test('A charge written in place of one that still stands keeps the guest from leaving', async () => {
  const hotel = await open(1);
  const { line: towel } = await hotel.do('addCharge', { booking: hotel.booking, item: hotel.ids.towel, unitPrice: 10, reason: 'Torn', approvedBy: hotel.ids.Supervisor });
  await send(hotel, [line(hotel, { Kind: 'Item', Item: hotel.ids.towel, UnitPrice: 10, BasedOn: towel, Replaces: towel })]);
  await hotel.pay(hotel.booking, 1140);
  await hotel.nextDay(1);
  await said(hotel.do('checkOut', { booking: hotel.booking }), /still stands/);
  await hotel.do('refundPayment', { payment: (await hotel.bill(hotel.booking)).payments[0].id, amount: 10, reason: 'Written twice', approvedBy: hotel.ids.Supervisor });
  await send(hotel, [line(hotel, { Kind: 'Item', Item: hotel.ids.towel, UnitPrice: 10, Qty: -1, TakesBack: towel, Description: 'Taken back' })]);
  await hotel.do('checkOut', { booking: hotel.booking });
});

test('Staying longer at an agreed price asks again, and at the price of the list it does not', async () => {
  const hotel = await atWork();
  const { booking } = await hotel.do('book', { customer: { LastName: 'Long' }, rooms: [{ room: hotel.ids['101'], price: 900 }], arrival: day(0), departure: day(1), adults: 1, checkInNow: true, source: 'WalkIn', reason: 'Friend', approvedBy: hotel.ids.Supervisor });
  await refused(hotel.do('extendStay', { booking, departure: day(3) }), NEEDS);
  await hotel.do('extendStay', { booking, departure: day(3), approvedBy: hotel.ids.Supervisor });
  assert.equal(await charges(hotel, booking), 2700);
  const plain = await hotel.book({ rooms: ['102'] });
  await hotel.do('extendStay', { booking: plain, departure: day(3) });
  assert.equal(await charges(hotel, plain), 3360);
});

test('A package or an item is named only by the charge for it, and one more guest goes with a whole package', async () => {
  const hotel = await open(1);
  const pack = crypto.randomUUID();
  hotel.as(OWNER);
  await hotel.store.batch([{ op: 'create', contentType: 'hotelPackage', id: pack, data: { Name: 'Party', Price: 10000, GuestsIncluded: 20, ExtraGuestPrice: 500 } }], { key: pack });
  hotel.as(CLERK);
  await said(send(hotel, [line(hotel, { Kind: 'Other', UnitPrice: 0.01, Package: pack })]), /item or package/);
  await said(send(hotel, [line(hotel, { Kind: 'Other', UnitPrice: 0.01, Item: hotel.ids.towel })]), /item or package/);
  await said(send(hotel, [line(hotel, { Kind: 'Package', UnitPrice: 10000, Qty: 0.01, Package: pack })]), /whole/);
  const guests = (more) => line(hotel, { Kind: 'Package', Package: pack, UnitPrice: 500, Qty: 5, ...more });
  await said(send(hotel, [guests()]), NEEDS);
  const { line: party } = await hotel.do('addCharge', { booking: hotel.booking, package: pack, guests: 22 });
  assert.equal(await charges(hotel), 12120);
  await hotel.do('correctCharge', { line: party, change: { guests: 24 }, reason: 'Two more' });
  assert.equal(await charges(hotel), 13120);
});

// --- A deduction and its charge ---------------------------------------------------------------

const sums = (rows) => rows.map((r) => [r.LineTotal, r.VatAmount, r.ServiceCharge]);
const deductions = async (hotel, booking = hotel.booking) => (await linesOf(hotel, booking)).filter((l) => l.Kind === 'Deduction' && !l.isReversal && !l.isReversed);
async function newRates(hotel, from, data) {
  const by = hotel.store.user;
  hotel.as(OWNER);
  const { Ended, ReplacedOn, ...now } = (await hotel.store.get(hotel.ids.tax)).data;
  const id = await saveTaxRates(hotel.store, { data: { ...now, EffectiveFrom: from, ...data } });
  hotel.as(by);
  return id;
}

test('A deduction has the VAT and the service charge of the charge it is taken from, whatever is in force on its own day', async () => {
  // [rates before, rates after, what 224 off the night of the first day comes to]
  const cases = [
    ['registered on the second day', { VatRegistered: false }, { VatRegistered: true }, [-224, 0, 0]],
    ['no longer registered on the second day', {}, { VatRegistered: false }, [-224, -24, 0]],
    ['service charge from the second day', {}, { ServiceRate: 0.1 }, [-224, -24, 0]],
    // 224 with VAT is 200 without it, and 10 percent of that is 20.
    ['no service charge any more', { ServiceRate: 0.1 }, { ServiceRate: 0 }, [-244, -24, -20]],
  ];
  for (const [name, before, after, off] of cases) {
    const hotel = await open(1, { tax: before });
    const next = await newRates(hotel, day(1), after);
    await hotel.nextDay(1);
    const first = await roomLine(hotel, day(0));
    const from = { VatRate: first.VatRate, ServiceRate: first.ServiceRate };
    const named = { booking: hotel.booking, kind: 'Deduction', description: 'Noise', unitPrice: 224, reason: 'Noise', approvedBy: hotel.ids.Supervisor };
    const { total } = await hotel.do('addCharge', { ...named, takenFrom: first.id });
    assert.equal(total, off[0], name);
    assert.deepEqual(sums(await deductions(hotel)), [off], name);
    // The same for the whole bill, which has only this charge.
    await hotel.do('addCharge', named);
    assert.deepEqual(sums(await deductions(hotel)), [off, off], name);
    // By hand at the rates of today it is refused, for the charge and for the whole bill.
    const Approval = await agreed(hotel, 5000);
    const setting = (await hotel.store.get(next)).data;
    const wrong = { Kind: 'Deduction', UnitPrice: -224, ExemptBack: 0, Approval, ApprovedBy: hotel.ids.Supervisor, TakenOff: 224, TaxSetting: next, VatRate: setting.VatRegistered ? 0.12 : 0, ServiceRate: setting.ServiceRate };
    await said(send(hotel, [line(hotel, { ...wrong, TakenFrom: first.id })]), /charge it is taken from/);
    await said(send(hotel, [line(hotel, wrong)]), /charge it is taken from/);
    await send(hotel, [line(hotel, { ...wrong, TaxSetting: hotel.ids.tax, ...from, TakenFrom: first.id })]);
    assert.deepEqual(sums(await deductions(hotel)), [off, off, off], name);
  }
});

test('A deduction on a whole bill with two rates is divided over them, and the senior share stays within each', async () => {
  const hotel = await open(2);
  await newRates(hotel, day(2), { ServiceRate: 0.1 });
  await hotel.nextDay(1);
  await hotel.do('extendStay', { booking: hotel.booking, departure: day(3) });
  // Three nights of 1,120: two without service charge, one with 10 percent of 1,000. In all 3,460.
  assert.equal(await charges(hotel), 3460);
  const off = { booking: hotel.booking, kind: 'Deduction', description: 'Noise', unitPrice: 300, reason: 'Noise', approvedBy: hotel.ids.Supervisor };
  // 300 over prices of 2,240 and 1,120 is 200 and 100. Of 200, VAT is 21.43. Of 100 it is 10.71, and 10 percent of 89.29 is 8.93.
  const { total } = await hotel.do('addCharge', off);
  assert.equal(total, -308.93);
  assert.deepEqual(sums(await deductions(hotel)).sort((a, b) => a[0] - b[0]), [[-200, -21.43, 0], [-108.93, -10.71, -8.93]]);
  // Each part can be voided, and the clerk is told of the other one.
  const parts = await deductions(hotel);
  assert.equal(parts.length, 2);
  const { warnings } = await hotel.do('voidCharge', { line: parts.find((l) => l.LineTotal === -200).id, reason: 'Too much', approvedBy: hotel.ids.Supervisor });
  assert.deepEqual(warnings, ['Another PHP 108.93 of the deduction Noise stays on this bill, from charges with other rates. If all of it has to go, void it too.']);
  assert.equal(await charges(hotel), 3460 - 108.93);
  await hotel.do('voidCharge', { line: parts.find((l) => l.LineTotal !== -200).id, reason: 'Too much', approvedBy: hotel.ids.Supervisor });
  await hotel.do('addCharge', off);
  // The night with service charge becomes one of a senior: 1,000 less 20 percent is 800 free of VAT. Its deduction follows, the other one stays as it is.
  await hotel.do('applyDiscount', { booking: hotel.booking, lines: [(await roomLine(hotel, day(2))).id], discount: senior() });
  assert.deepEqual(sums(await deductions(hotel)).sort((a, b) => a[0] - b[0]), [[-200, -21.43, 0], [-110, 0, -10]]);
});

test('A named deduction follows its charge to the rates of another night', async () => {
  const hotel = await open(1);
  await hotel.do('extendStay', { booking: hotel.booking, departure: day(3) });
  await hotel.do('addCharge', { booking: hotel.booking, kind: 'Deduction', description: 'Noise', unitPrice: 112, takenFrom: (await roomLine(hotel, day(2))).id, reason: 'Noise', approvedBy: hotel.ids.Supervisor });
  await newRates(hotel, day(2), { ServiceRate: 0.1 });
  assert.deepEqual(sums(await deductions(hotel)), [[-112, -12, 0]]);
  // The room move writes the night again at the rates of its day: 1,220, and the deduction of 112 is then 122.
  await hotel.do('moveRoom', { booking: hotel.booking, fromRoom: hotel.ids['101'], toRoom: hotel.ids['102'], from: day(1) });
  assert.equal((await roomLine(hotel, day(2))).LineTotal, 1220);
  assert.deepEqual(sums(await deductions(hotel)), [[-122, -12, -10]]);
});

test('A charge in place of another has its rates or those of today, not some other setting', async () => {
  const hotel = await open(1, { tax: { ServiceRate: 0.1 } });
  const free = crypto.randomUUID();
  hotel.as(OWNER);
  const { Ended, ...data } = (await hotel.store.get(hotel.ids.tax)).data;
  await hotel.store.batch([{ op: 'create', contentType: 'taxSetting', id: free, data: { ...data, EffectiveFrom: '2023-01-01', ReplacedOn: '2024-01-01', ServiceRate: 0 } }], { key: free });
  hotel.as(CLERK);
  const { line: dinner } = await hotel.do('addCharge', { booking: hotel.booking, kind: 'Restaurant', description: 'Dinner', unitPrice: 1120 });
  await said(send(hotel, [line(hotel, { UnitPrice: 1120, TaxSetting: free, Replaces: dinner, BasedOn: dinner }), voids(hotel, dinner)]), /tax setting/);
});

// --- Calling off ------------------------------------------------------------------------------

test('A booking is not called off with money open on it', async () => {
  const hotel = await open(1);
  const { booking: next } = await hotel.do('book', { customer: { LastName: 'Dummy' }, rooms: [{ room: hotel.ids['102'] }], arrival: day(0), departure: day(1), adults: 1, source: 'Phone' });
  const { line: dinner } = await hotel.do('addCharge', { booking: hotel.booking, kind: 'Restaurant', description: 'Dinner', unitPrice: 5000 });
  await hotel.do('transferCharge', { line: dinner, toBooking: next, reason: 'Pays for it' });
  for (const [transition, command] of [['Cancel', 'cancelBooking'], ['MarkNoShow', 'markNoShow']]) {
    await said(send(hotel, [{ op: 'transition', id: next, transition, data: { EndReason: 'x', Key: next } }], [next]), /6120.*still open/);
    await refused(hotel.do(command, { booking: next, reason: 'x' }), NEEDS);
  }
  await hotel.do('cancelBooking', { booking: next, reason: 'Mistake', approvedBy: hotel.ids.Supervisor });
  assert.equal(await charges(hotel, next), 0);
  // One that was only booked is called off as before, also with a deposit on it.
  const { booking: plain } = await hotel.do('book', { customer: { LastName: 'Plain' }, rooms: [{ room: hotel.ids['102'] }], arrival: day(2), departure: day(3), adults: 1, source: 'Phone', deposit: { method: hotel.ids.Cash, amount: 500 } });
  await hotel.do('cancelBooking', { booking: plain, reason: 'Sick' });
});

// --- On account -------------------------------------------------------------------------------

test('On account without a limit each time needs an approval, for the amount of that payment', async () => {
  const hotel = await open(1);
  const pay = (more) => hotel.do('takePayment', { booking: hotel.booking, method: hotel.ids.OnCredit, amount: 500, reference: 'x', ...more });
  await refused(pay(), /no credit limit yet\. PHP 500\.00 on account needs the approval of the owner or a supervisor/);
  await pay({ approvedBy: hotel.ids.Supervisor, reason: 'Known guest' });
  await refused(pay(), /no credit limit yet/);
  const approvals = (await hotel.store.list('approval', { where: { Action: 'CreditLimit' } })).map((a) => [a.data.Subject, a.data.Amount]);
  assert.deepEqual(approvals, [[hotel.booking, 500]]);
});
