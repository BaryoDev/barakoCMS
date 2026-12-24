import test from 'node:test';
import assert from 'node:assert/strict';
import { Hotel, day, refused, senior } from './hotel-helper.mjs';
import { betterDiscount } from '../web/parts/hotel/commands.mjs';
import { discountRegister, salesByKind } from '../web/parts/hotel/reports.mjs';

const pick = (totals, ...names) => Object.fromEntries(names.map((name) => [name, totals[name]]));

test('A bill with VAT in the price shows the VAT that is inside it', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  // 2 nights x 1,120.00 = 2,240.00. Each night: 1,120.00 / 1.12 = 1,000.00, VAT 120.00.
  assert.deepEqual(pick(await hotel.totals(booking), 'charges', 'vatable', 'vat', 'exempt', 'balance'), { charges: 2240, vatable: 2000, vat: 240, exempt: 0, balance: 2240 });
});

test('One senior alone pays 800.00 for a 1,120.00 room', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ discount: senior() });
  // 1,120.00 / 1.12 = 1,000.00 without VAT, less 20 percent = 800.00, all of it VAT exempt.
  assert.deepEqual(pick(await hotel.totals(booking), 'gross', 'lessVat', 'statutoryDiscount', 'exempt', 'vat', 'charges'), { gross: 1120, lessVat: 120, statutoryDiscount: 200, exempt: 800, vat: 0, charges: 800 });
});

test('One senior of two in the room pays 960.00 together with the other guest', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ people: 2, discount: senior(2) });
  // Half is 560.00: 560.00 / 1.12 = 500.00, less 20 percent = 400.00. The other half stays 560.00, VAT 60.00 inside.
  assert.deepEqual(pick(await hotel.totals(booking), 'exempt', 'vat', 'vatable', 'charges'), { exempt: 400, vat: 60, vatable: 500, charges: 960 });
});

test('With the whole-room setting one senior of two gets the discount on the whole room', async () => {
  const hotel = await Hotel.open({ tax: { RoomShare: 'WholeRoom' } });
  assert.equal((await hotel.totals(await hotel.book({ people: 2, discount: senior(2) }))).charges, 800);
});

test('A hotel that is not VAT registered takes 20 percent off the price and shows no VAT', async () => {
  const hotel = await Hotel.open({ tax: { VatRegistered: false } });
  // 1,120.00 less 224.00 = 896.00.
  assert.deepEqual(pick(await hotel.totals(await hotel.book({ discount: senior() })), 'charges', 'vat', 'statutoryDiscount', 'exempt'), { charges: 896, vat: 0, statutoryDiscount: 224, exempt: 0 });
});

test('A discount given at check-out after two nights leaves the two finished days as they were', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  const before = await Promise.all([0, 1].map((n) => salesByKind(hotel.store, { from: day(n), to: day(n) })));
  assert.equal(before.length, 2);
  hotel.at(2);
  await hotel.do('applyDiscount', { booking, discount: senior(), lines: 'all', reason: 'ID shown when leaving' });

  const { lines, totals } = await hotel.bill(booking);
  assert.equal(lines.length, 6);
  assert.equal(lines.filter((l) => l.BusinessDate === day(2)).length, 4);
  // 2 x 1,120.00 taken back and 2 x 800.00 charged: 2,240.00 - 2,240.00 + 1,600.00.
  assert.deepEqual(pick(totals, 'charges', 'exempt', 'vat', 'statutoryDiscount', 'balance'), { charges: 1600, exempt: 1600, vat: 0, statutoryDiscount: 400, balance: 1600 });
  const after = await Promise.all([0, 1].map((n) => salesByKind(hotel.store, { from: day(n), to: day(n) })));
  assert.deepEqual(after, before);
  await refused(hotel.do('applyDiscount', { booking, discount: senior(), lines: 'all' }), /already have/);
});

test('A line that takes a charge back is its exact negative, with cents, with a promo and with a service charge', async () => {
  for (const discount of [null, senior(3), { kind: 'Promo', percentOff: 7 }, { kind: 'Manual', amountOff: 33.33 }]) {
    const hotel = await Hotel.open({ tax: { ServiceRate: 0.1 } });
    const booking = await hotel.book({ rooms: [{ room: '101', price: 999.99 }], nights: 2, discount });
    const [first] = (await hotel.bill(booking)).lines;
    hotel.at(1);
    await hotel.do('voidCharge', { line: first.id, reason: 'Wrong room' });
    const { lines } = await hotel.bill(booking);
    const back = lines.find((l) => l.reversalOf === first.id);
    assert.ok(back);
    for (const name of ['Gross', 'OtherDiscount', 'LineTotal', 'VatAmount', 'VatableSales', 'ExemptSales', 'ServiceCharge', 'StatutoryDiscount']) assert.equal(back[name] + 0, 0 - first[name], `${discount?.kind} ${name}`);
    await refused(hotel.do('voidCharge', { line: first.id, reason: 'Again' }), /already taken back/);
    await refused(hotel.do('voidCharge', { line: back.id, reason: 'Again' }), /takes another one back/);
  }
});

test('Two people cannot take back the same charge at the same time', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  const [line] = (await hotel.bill(booking)).lines;
  hotel.at(1);
  const twice = await Promise.allSettled([hotel.do('voidCharge', { line: line.id, reason: 'One' }), hotel.do('voidCharge', { line: line.id, reason: 'Two' })]);
  assert.deepEqual(twice.map((r) => r.status).sort(), ['fulfilled', 'rejected']);
  assert.equal((await hotel.totals(booking)).charges, 1120);
});

test('A stay with a promo and a senior card gets the lower price per night, never both', async () => {
  const hotel = await Hotel.open();
  const book = (percentOff) => hotel.do('book', {
    customer: { LastName: 'Sample' }, rooms: [{ room: hotel.ids[percentOff === 10 ? '101' : '102'] }], arrival: day(0), departure: day(2), adults: 1, discount: [senior(), { kind: 'Promo', percentOff }],
  });
  const small = await book(10);
  // Senior 800.00 a night, promo 1,120.00 less 10 percent = 1,008.00.
  assert.deepEqual([small.choice.won, small.choice.total, small.choice.amounts], ['Senior', 1600, [{ kind: 'Senior', total: 1600 }, { kind: 'Promo', total: 2016 }]]);
  const large = await book(40);
  // 1,120.00 less 40 percent = 672.00.
  assert.deepEqual([large.choice.won, large.choice.total], ['Promo', 1344]);
  assert.equal((await hotel.totals(large.booking)).charges, 1344);
  assert.equal((await hotel.totals(small.booking)).charges, 1600);
});

test('A senior card shown later replaces a smaller promo and leaves a larger one', async () => {
  const hotel = await Hotel.open();
  const small = await hotel.book({ discount: { kind: 'Promo', percentOff: 10 } });
  const { choice } = await hotel.do('applyDiscount', { booking: small, discount: senior(), lines: 'all' });
  assert.deepEqual([choice.won, (await hotel.totals(small)).charges], ['Senior', 800]);
  const large = await hotel.book({ rooms: ['102'], discount: { kind: 'Promo', percentOff: 40 } });
  await refused(hotel.do('applyDiscount', { booking: large, discount: senior(), lines: 'all' }), /already have the better/);
  assert.equal((await hotel.totals(large)).charges, 672);
});

test('betterDiscount prices one line both ways without saving anything', async () => {
  const hotel = await Hotel.open();
  const line = { Kind: 'Room', BusinessDate: day(0), Night: day(0), Description: 'Room 101', Qty: 1, UnitPrice: 1120, PriceIncludesVat: true, VatRate: 0.12, ServiceRate: 0 };
  const { won, amounts } = await betterDiscount(hotel.store, line, [senior(), { kind: 'Promo', percentOff: 25 }]);
  // 1,120.00 less 25 percent = 840.00.
  assert.deepEqual([won, amounts], ['Senior', [{ kind: 'Senior', total: 800 }, { kind: 'Promo', total: 840 }]]);
  assert.equal((await hotel.store.list('folioLine')).length, 0);
});

test('A discount by law needs the ID of each person and fits the people in the room', async () => {
  const hotel = await Hotel.open();
  await refused(hotel.book({ people: 2, discount: senior(2, 2, { ids: ['OSCA-1'] }) }), /2 needed, 1 written/);
  await refused(hotel.book({ people: 1, discount: senior(1, 2) }), /More people/);
  await refused(hotel.do('addCharge', { booking: await hotel.book(), kind: 'Item', item: hotel.ids.towel, discount: senior() }), /does not apply to Extra towel/);
});

test('A charge of today is voided and a corrected one posted; the voided one counts nowhere', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  const { line } = await hotel.do('addCharge', { booking, kind: 'Item', item: hotel.ids.towel, qty: 3 });
  assert.equal((await hotel.totals(booking)).charges, 1345);
  await hotel.do('correctCharge', { line, change: { qty: 1 }, reason: 'One towel' });
  const { totals, voided } = await hotel.bill(booking);
  assert.deepEqual([totals.charges, voided.lines.length], [1195, 1]);
});

test('Correcting a charge of an earlier day keeps its VAT rate when the rate has changed since', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 3 });
  await hotel.store.batch([{ op: 'create', contentType: 'taxSetting', id: crypto.randomUUID(), data: { EffectiveFrom: day(1), VatRegistered: true, VatRate: 0.1, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' } }], { key: crypto.randomUUID() });
  const [first] = (await hotel.bill(booking)).lines;
  hotel.at(1);
  await hotel.do('correctCharge', { line: first.id, change: { unitPrice: 560 }, reason: 'Half price agreed' });
  const { lines } = await hotel.bill(booking);
  assert.equal(lines.length, 5);
  // 560.00 at 12 percent: 500.00 and VAT 60.00.
  assert.deepEqual(lines.filter((l) => l.UnitPrice === 560).map((l) => [l.BusinessDate, l.VatRate, l.VatAmount]), [[day(1), 0.12, 60]]);
  const extra = await hotel.do('addCharge', { booking, kind: 'Other', description: 'Lost key', unitPrice: 110 });
  // A new charge takes the new rate: 110.00 / 1.10 = 100.00, VAT 10.00.
  assert.equal((await hotel.store.get(extra.line)).data.VatAmount, 10);
});

test('A deduction lowers the bill and is written with a minus', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await hotel.do('addCharge', { booking, kind: 'Deduction', description: 'No hot water', unitPrice: 200 });
  assert.equal((await hotel.totals(booking)).charges, 920);
});

test('Charges moved to another bill leave one and arrive on the other, with the same amounts', async () => {
  const hotel = await Hotel.open();
  const [one, two] = [await hotel.book({ nights: 2 }), await hotel.book({ rooms: ['102'], nights: 2 })];
  const night = (await hotel.bill(one)).lines[0];
  await refused(hotel.do('transferCharge', { line: night.id, toBooking: two, reason: 'Paid by a friend' }), /still to come/);
  hotel.at(1);
  await hotel.do('transferCharge', { line: night.id, toBooking: two, reason: 'Paid by a friend' });
  assert.deepEqual([(await hotel.totals(one)).charges, (await hotel.totals(two)).charges], [1120, 3360]);
});

test('The discount register nets to nothing for a promo that was taken back, and lists the ID of a senior', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2, discount: { kind: 'Promo', percentOff: 10 } });
  const [line] = (await hotel.bill(booking)).lines;
  hotel.at(1);
  await hotel.do('voidCharge', { line: line.id, reason: 'Free night' });
  await hotel.book({ rooms: ['102'], from: 1, discount: senior() });
  const { rows, totals } = await discountRegister(hotel.store, { from: day(0), to: day(1) });
  assert.equal(rows.length, 4);
  assert.deepEqual(totals.find((t) => t.kind === 'Promo'), { kind: 'Promo', count: 3, gross: 1120, lessVat: 0, discount: 112, total: 1008 });
  assert.equal(rows.find((r) => r.kind === 'Senior').ids, 'OSCA-1');
});
