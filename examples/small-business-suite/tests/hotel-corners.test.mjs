// Bills in states that are rare but real. Each of them once stopped a command, or left a bill too low. The sums in the comments are worked out by hand.
import test from 'node:test';
import assert from 'node:assert/strict';
import { activityLog } from '../web/parts/hotel/reports.mjs';
import { saveTaxRates } from '../web/parts/shared/tax-rates.mjs';
import { CLERK, Hotel, OWNER, day, refused, senior } from './hotel-helper.mjs';

const linesOf = async (hotel, booking) => (await hotel.bill(booking)).lines.filter((line) => !line.isReversal && !line.isReversed);
const chargesOf = async (hotel, booking) => (await hotel.totals(booking)).charges;
const dinner = (hotel, booking, more = {}) => hotel.do('addCharge', { booking, kind: 'Restaurant', description: 'Dinner', unitPrice: 900, ...more });
const less = (hotel, booking, more = {}) => hotel.do('addCharge', { booking, kind: 'Deduction', description: 'Cold soup', unitPrice: 200, reason: 'Cold soup', ...more });
const notes = async (hotel, action) => (await activityLog(hotel.store, { from: day(0), to: day(40) })).rows.filter((row) => row.action === action);

async function packageOf(hotel) {
  const id = crypto.randomUUID();
  await hotel.store.batch([{ op: 'create', contentType: 'hotelPackage', id, data: { Name: 'Party', Price: 15000, GuestsIncluded: 30, ExtraGuestPrice: 350 } }], { key: id });
  return id;
}

test('A senior card on a whole bill works where one charge has a promo and another an agreed discount', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ discount: { kind: 'Promo', percentOff: 10 } });
  await hotel.do('addCharge', { booking, kind: 'Restaurant', description: 'Dinner', unitPrice: 560, discount: { kind: 'Manual', percentOff: 5 }, reason: 'Friend' });
  assert.equal(await chargesOf(hotel, booking), 1540);
  // Room: 1,000 less 20 percent is 800, under the promo it was 1,008. Dinner: 500 less 20 percent is 400, as agreed it was 532.
  const { choice, change } = await hotel.do('applyDiscount', { booking, discount: senior() });
  assert.equal(await chargesOf(hotel, booking), 1200);
  assert.equal(change, -340);
  assert.deepEqual([choice.won, choice.total, choice.lines.length], ['Senior', 1200, 2]);
  // A charge that was never offered one of them counts at what it costs now.
  assert.deepEqual(Object.fromEntries(choice.amounts.map(({ kind, total }) => [kind, total])), { Senior: 1200, Promo: 1408, Manual: 1332 });
});

test('A promo on a whole bill works where one guest is a senior and the other has a PWD card', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', '102'], people: 2 });
  const [one, two] = await linesOf(hotel, booking);
  await hotel.do('applyDiscount', { booking, lines: [one.id], discount: senior() });
  await hotel.do('applyDiscount', { booking, lines: [two.id], discount: { ...senior(), kind: 'PWD' } });
  // Half of 1,120 is 560, lower than the 800 of either card.
  const { choice } = await hotel.do('applyDiscount', { booking, discount: { kind: 'Promo', percentOff: 50 } });
  assert.equal(await chargesOf(hotel, booking), 1120);
  assert.deepEqual([choice.won, choice.total], ['Promo', 1120]);
});

test('A free night under a promo can be taken back the next day like any other', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: ['101', { room: '102', price: 0 }], nights: 2, people: 2, reason: 'One room free for the driver', discount: { kind: 'Promo', percentOff: 10 } });
  await hotel.nextDay(1);
  // Two nights of 1,120 less 10 percent. The other room stays at nothing.
  assert.equal(await chargesOf(hotel, booking), 2016);
  const free = (await linesOf(hotel, booking)).find((line) => line.UnitPrice === 0 && line.Night === day(0));
  await hotel.do('correctCharge', { line: free.id, change: { unitPrice: 500 }, reason: 'Not free after all' });
  // The promo stays on the corrected night: 500 less 50.
  assert.equal(await chargesOf(hotel, booking), 2466);
  const again = await Hotel.open();
  const late = await again.book({ rooms: ['101', { room: '102', price: 0 }], nights: 2, checkInNow: false, reason: 'Driver', discount: { kind: 'Promo', percentOff: 10 } });
  await again.nextDay(1);
  await again.do('markNoShow', { booking: late, reason: 'Did not come' });
  assert.equal(await chargesOf(again, late), 0);
});

test('An extra bed can be added for nights after new tax rates start, each night at the rates of its own day', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3, discount: senior() });
  await hotel.nextDay(1);
  const { data } = await hotel.store.get(hotel.ids.tax);
  await saveTaxRates(hotel.store, { data: { ...data, EffectiveFrom: day(2), ServiceRate: 0.1, SeniorRate: 0.25 } });
  await hotel.do('setExtras', { booking, room: hotel.ids['101'], extraBeds: 1 });
  const beds = (await linesOf(hotel, booking)).filter((line) => line.Kind === 'ExtraBed').sort((a, b) => (a.Night < b.Night ? -1 : 1));
  // 350 less 37.50 VAT is 312.50. Less 20 percent is 250. From the new day on: less 25 percent is 234.38, plus 10 percent service charge, 23.44.
  assert.deepEqual(beds.map((line) => [line.Night, line.LineTotal]), [[day(1), 250], [day(2), 257.82]]);
});

test('The guests above the number of a package can be moved to the bill of somebody else, alone or first of the two', async () => {
  for (const both of [false, true]) {
    const hotel = await Hotel.open();
    const pack = await packageOf(hotel);
    const booking = await hotel.book();
    const other = await hotel.book({ rooms: ['102'] });
    await hotel.do('addCharge', { booking, kind: 'Package', package: pack, guests: 34 });
    const party = (await linesOf(hotel, booking)).filter((line) => line.Package).sort((a, b) => b.Qty - a.Qty);
    assert.deepEqual(party.map((line) => line.LineTotal), [1400, 15000]);
    await (await hotel.clerkAtWork()).do('transferCharge', { lines: party.slice(0, both ? 2 : 1).map((line) => line.id), toBooking: other, reason: 'They pay it themselves' });
    assert.deepEqual([await chargesOf(hotel, booking), await chargesOf(hotel, other)], both ? [1120, 17520] : [16120, 2520]);
  }
});

test('A package at the price of one more guest needs an approval, and with one it is saved', async () => {
  const hotel = await Hotel.open();
  const pack = await packageOf(hotel);
  const booking = await hotel.book();
  await hotel.clerkAtWork();
  const cheap = { booking, kind: 'Package', package: pack, unitPrice: 350, reason: 'One guest only' };
  await refused(hotel.do('addCharge', cheap), /approval/);
  await hotel.do('addCharge', { ...cheap, approvedBy: hotel.ids.Supervisor });
  assert.equal(await chargesOf(hotel, booking), 1470);
});

test('A senior card takes off the VAT that a charge has, also after the business stopped being registered', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  await less(hotel, booking);
  await hotel.nextDay(1);
  const { data } = await hotel.store.get(hotel.ids.tax);
  await saveTaxRates(hotel.store, { data: { ...data, EffectiveFrom: day(1), VatRegistered: false } });
  await dinner(hotel, booking);
  await hotel.do('applyDiscount', { booking, discount: senior() });
  // Two nights booked with VAT: 800 each. Dinner without VAT: 900 less 20 percent. The deduction of 200 stays.
  assert.equal(await chargesOf(hotel, booking), 2120);
  // What is left with VAT is nothing: the nights are free of it, and so is the deduction taken from them.
  const { exempt, vatable, vat, outsideVat } = await hotel.totals(booking);
  assert.deepEqual([exempt, vatable, vat, outsideVat], [1400, 0, 0, 720]);
});

test('A charge without VAT under a senior card does not get the word free of VAT, whichever way it came to its rate', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2, discount: senior() });
  await hotel.nextDay(1);
  const { data } = await hotel.store.get(hotel.ids.tax);
  await saveTaxRates(hotel.store, { data: { ...data, EffectiveFrom: day(1), VatRegistered: false } });
  await hotel.do('moveRoom', { booking, fromRoom: hotel.ids['101'], toRoom: hotel.ids['102'] });
  // The second night is at the rates of the new day: 1,120 less 20 percent, and none of it is an exempt sale.
  const [night] = (await linesOf(hotel, booking)).filter((line) => line.Night === day(1));
  assert.deepEqual([night.LineTotal, night.ExemptSales, Boolean(night.RemovesVat)], [896, 0, false]);
  await less(hotel, booking);
  assert.equal(await chargesOf(hotel, booking), 1496);
});

test('Voiding a charge takes the deduction made from it with it, on the day itself and later', async () => {
  for (const later of [false, true]) {
    const hotel = await Hotel.open();
    const booking = await hotel.book({ nights: 2 });
    const { line } = await dinner(hotel, booking);
    await less(hotel, booking, { takenFrom: line });
    assert.equal(await chargesOf(hotel, booking), 2940);
    if (later) await hotel.nextDay(1);
    const { warnings } = await hotel.do('voidCharge', { line, reason: 'Never served' });
    // Only the two nights are left. Without the dinner nothing is taken off for its soup.
    assert.equal(await chargesOf(hotel, booking), 2240);
    assert.equal((await linesOf(hotel, booking)).length, 2);
    assert.match(warnings[0], /Cold soup.*200\.00.*taken off too/);
  }
});

test('Voiding a charge says which deductions of the whole bill stay on it', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  const { line } = await dinner(hotel, booking);
  await less(hotel, booking);
  const { warnings } = await hotel.do('voidCharge', { line, reason: 'Never served' });
  assert.equal(await chargesOf(hotel, booking), 920);
  assert.deepEqual(warnings, ['The deduction Cold soup of PHP 200.00 stays on this bill. If it was for this charge, void it too.']);
});

test('Giving up a night takes the deduction from that night with it, and the balance says so', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  const second = (await linesOf(hotel, booking)).find((line) => line.Night === day(1));
  await less(hotel, booking, { takenFrom: second.id });
  await hotel.pay(booking, 2040);
  const { balance, warnings } = await hotel.do('shortenStay', { booking, departure: day(1) });
  assert.equal(await chargesOf(hotel, booking), 1120);
  assert.deepEqual([balance, warnings], [-920, ['PHP 920.00 was paid too much. Give it back.']]);
});

test('An extra bed that is taken off takes its deduction with it', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ rooms: [{ room: '101', extraBeds: 1 }] });
  const bed = (await linesOf(hotel, booking)).find((line) => line.Kind === 'ExtraBed');
  await less(hotel, booking, { takenFrom: bed.id });
  const { change, balance } = await hotel.do('setExtras', { booking, room: hotel.ids['101'], extraBeds: 0 });
  assert.equal(await chargesOf(hotel, booking), 1120);
  assert.deepEqual([change, balance], [-150, 1120]);
});

test('A charge that moves to another bill takes its deduction along, and both bills keep a note', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  const other = await hotel.book({ rooms: ['102'] });
  const { line } = await dinner(hotel, booking);
  await less(hotel, booking, { takenFrom: line });
  await hotel.do('transferCharge', { line, toBooking: other, reason: 'The company pays' });
  assert.deepEqual([await chargesOf(hotel, booking), await chargesOf(hotel, other)], [1120, 1820]);
  const moved = (await linesOf(hotel, other)).filter((one) => one.Kind !== 'Room').sort((a, b) => b.LineTotal - a.LineTotal);
  assert.deepEqual(moved.map((one) => one.LineTotal), [900, -200]);
  assert.equal(moved[1].TakenFrom, moved[0].id);
  const kept = await notes(hotel, 'Charge moved');
  assert.equal(kept.length, 2);
  assert.deepEqual(kept.map((note) => note.reason), ['The company pays', 'The company pays']);
  assert.ok(kept.every((note) => /Dinner/.test(note.detail) && /700\.00/.test(note.detail)), JSON.stringify(kept));
});

test('A clerk moves a plain charge without an approval, but not one with a deduction, and the note names the clerk', async () => {
  const hotel = await (await Hotel.open()).clerkAtWork();
  const booking = await hotel.book();
  const other = await hotel.book({ rooms: ['102'] });
  const { line } = await dinner(hotel, booking);
  await hotel.do('transferCharge', { line, toBooking: other, reason: 'They pay' });
  const [note] = await notes(hotel, 'Charge moved');
  assert.equal(note.name, CLERK.name);
  const [there] = (await linesOf(hotel, other)).filter((one) => one.Kind === 'Restaurant');
  await less(hotel, other, { takenFrom: there.id, approvedBy: hotel.ids.Supervisor });
  await refused(hotel.do('transferCharge', { line: there.id, toBooking: booking, reason: 'Back again' }), /approval/);
  await hotel.do('transferCharge', { line: there.id, toBooking: booking, reason: 'Back again', approvedBy: hotel.ids.Supervisor });
  assert.deepEqual([await chargesOf(hotel, booking), await chargesOf(hotel, other)], [1820, 1120]);
});

test('Cash given back out of a drawer that does not hold it is saved with a warning', async () => {
  const hotel = await Hotel.open({ shift: false });
  hotel.as(OWNER);
  await hotel.openShift(100);
  const booking = await hotel.book();
  const { payment } = await hotel.pay(booking, 1120, { method: hotel.ids.Card, reference: 'A1' });
  const cash = { payment, method: hotel.ids.Cash, reason: 'Agreed' };
  // 100 in the drawer, then 60 and 90 out of it: 50 more than it holds.
  assert.deepEqual((await hotel.do('refundPayment', { ...cash, amount: 60 })).warnings, []);
  assert.deepEqual((await hotel.do('refundPayment', { ...cash, amount: 90 })).warnings, ['By what is written down, PHP 50.00 more cash went out of this drawer than was in it. Check that the money came out of this drawer.']);
  await hotel.do('takeDeposit', { booking, method: hotel.ids.Card, amount: 500, reference: 'A2' });
  assert.match((await hotel.do('returnDeposit', { booking, method: hotel.ids.Cash, amount: 500, reason: 'Not needed' })).warnings[0], /PHP 550\.00 more cash/);
  assert.deepEqual((await hotel.do('refundPayment', { ...cash, method: hotel.ids.Card, amount: 10 })).warnings, []);
});
