// A deduction takes back a piece of what was charged, so it has the VAT of what it is taken from. The sums in the comments are worked out by hand.
import test from 'node:test';
import assert from 'node:assert/strict';
import { inTurn } from '../web/parts/shared/turns.mjs';
import { dayEntry } from '../web/parts/hotel/commands/posting.mjs';
import { dayReport, salesByKind } from '../web/parts/hotel/reports.mjs';
import { OWNER, Hotel, day, senior } from './hotel-helper.mjs';

const van = { kind: 'Other', description: 'Van', unitPrice: 1120 };
const take = (hotel, booking, unitPrice, more = {}) => hotel.do('addCharge', { booking, kind: 'Deduction', description: 'No hot water', unitPrice, reason: 'No hot water', ...more });
const vatOf = ({ exempt, vatable, vat }) => [exempt, vatable, vat];
const partsOf = (line) => [line.ExemptSales, line.VatableSales, line.VatAmount, line.LineTotal];
const deductions = async (hotel, booking) => (await hotel.bill(booking)).lines.filter((line) => line.Kind === 'Deduction');
const open = async (more = { discount: senior() }) => {
  const hotel = (await Hotel.open()).as(OWNER);
  return { hotel, booking: await hotel.book(more) };
};

/** The bill, the day report, the sales by kind and the books must all say the same: [exempt, vatable without VAT, VAT]. */
async function everywhere(hotel, booking, expected) {
  assert.deepEqual(vatOf(await hotel.totals(booking)), expected, 'the bill');
  assert.deepEqual(vatOf((await dayReport(hotel.store, { date: day(0) })).vat), expected, 'the day report');
  assert.deepEqual(vatOf((await salesByKind(hotel.store, { from: day(0), to: day(0) })).totals), expected, 'the sales by kind');
  const posted = (await dayEntry(hotel.store, day(0))).lines().filter((line) => line.Memo === 'Output VAT');
  assert.equal(posted.reduce((sum, line) => sum + line.Credit - line.Debit, 0), expected[2], 'the books');
}

test('A deduction from a bill without VAT takes no VAT off', async () => {
  // A senior alone: 1,120 less 120 VAT is 1,000, less 20 percent is 800. Then 112 off leaves 688, all of it free of VAT.
  const { hotel, booking } = await open();
  await take(hotel, booking, 112);
  await everywhere(hotel, booking, [688, 0, 0]);
  assert.equal((await hotel.totals(booking)).balance, 688);
});

test('A deduction from a bill with VAT takes its VAT off', async () => {
  // 1,120 has 120 VAT. 112 off has 12 VAT in it: 1,008 is 900 and 108 VAT.
  const { hotel, booking } = await open({});
  await take(hotel, booking, 112);
  await everywhere(hotel, booking, [0, 900, 108]);
});

test('A deduction from a mixed bill is shared in proportion, to the centavo', async () => {
  // Room 800 free of VAT and a van of 1,120 with VAT: 800 of 1,920. Of 100 off, 41.67 is free of VAT. 58.33 is with VAT: 6.25 VAT (6.2496) and 52.08.
  const { hotel, booking } = await open();
  await hotel.do('addCharge', { booking, ...van });
  await take(hotel, booking, 100);
  const [line] = await deductions(hotel, booking);
  assert.deepEqual(partsOf(line), [-41.67, -52.08, -6.25, -100]);
  await everywhere(hotel, booking, [758.33, 947.92, 113.75]);
  // The second one is shared as the charges are, whatever was deducted before: of 96, 40 is free of VAT, and 56 has 6 VAT.
  await take(hotel, booking, 48, { qty: 2 });
  assert.deepEqual(partsOf((await deductions(hotel, booking)).find((l) => l.Gross === -96)), [-40, -50, -6, -96]);
});

test('A deduction that names a charge has the VAT of that charge', async () => {
  const { hotel, booking } = await open();
  const { line } = await hotel.do('addCharge', { booking, ...van });
  const room = (await hotel.bill(booking)).lines.find((l) => l.Kind === 'Room');
  await take(hotel, booking, 112, { takenFrom: line });
  assert.deepEqual((await deductions(hotel, booking)).map(partsOf), [[0, -100, -12, -112]]);
  await take(hotel, booking, 56, { takenFrom: room.id });
  // 800 less 56 is free of VAT. 1,120 less 112 is 900 and 108 VAT.
  await everywhere(hotel, booking, [744, 900, 108]);
  await assert.rejects(take(hotel, booking, 1, { takenFrom: (await deductions(hotel, booking))[0].id }), /Choose a charge of this bill/);
});

test('A senior card shown after the deduction changes the deduction with the charges, and leaves a finished day alone', async () => {
  const same = await open({});
  await take(same.hotel, same.booking, 112);
  await same.hotel.do('applyDiscount', { booking: same.booking, discount: senior() });
  await everywhere(same.hotel, same.booking, [688, 0, 0]);
  await same.hotel.do('applyDiscount', { booking: same.booking, discounts: [] });
  await everywhere(same.hotel, same.booking, [0, 900, 108]);

  const { hotel, booking } = await open({});
  await take(hotel, booking, 112);
  await hotel.nextDay(1);
  const finished = async () => JSON.stringify([await dayReport(hotel.store, { date: day(0) }), (await dayEntry(hotel.store, day(0))).lines()]);
  const before = await finished();
  await hotel.do('applyDiscount', { booking, discount: senior() });
  assert.equal(await finished(), before);
  assert.deepEqual(vatOf(await hotel.totals(booking)), [688, 0, 0]);
  // On the second day: 900 and 108 VAT are taken back, and 688 free of VAT comes in their place.
  assert.deepEqual(vatOf((await dayReport(hotel.store, { date: day(1) })).vat), [688, -900, -108]);
});

test('A named charge that gets a senior discount takes its deduction with it, and another one stays', async () => {
  const { hotel, booking } = await open({});
  const room = (await hotel.bill(booking)).lines[0];
  const { line } = await hotel.do('addCharge', { booking, ...van });
  await take(hotel, booking, 112, { takenFrom: room.id });
  await take(hotel, booking, 56, { takenFrom: line });
  await hotel.do('correctCharge', { line: room.id, change: { discount: senior() }, reason: 'Card shown' });
  assert.deepEqual((await deductions(hotel, booking)).map(partsOf).sort((a, b) => a[3] - b[3]), [[-112, 0, 0, -112], [0, -50, -6, -56]]);
});

test('A deduction that is voided, taken back or corrected leaves no VAT behind', async () => {
  const { hotel, booking } = await open();
  await hotel.do('addCharge', { booking, ...van });
  const first = await take(hotel, booking, 100);
  const next = await hotel.do('correctCharge', { line: first.line, change: { unitPrice: 96 }, reason: 'Less was agreed' });
  assert.deepEqual((await deductions(hotel, booking)).map(partsOf), [[-40, -50, -6, -96]]);
  await hotel.do('voidCharge', { line: next.line, reason: 'Not agreed' });
  await everywhere(hotel, booking, [800, 1000, 120]);

  const late = await take(hotel, booking, 100);
  await hotel.nextDay(1);
  await hotel.do('voidCharge', { line: late.line, reason: 'Not agreed' });
  assert.deepEqual(vatOf(await hotel.totals(booking)), [800, 1000, 120]);
  assert.deepEqual(vatOf((await dayReport(hotel.store, { date: day(1) })).vat), [41.67, 52.08, 6.25]);
});

test('A discount given by hand and a promo take the VAT of their own charge off, and none where none was charged', async () => {
  for (const kind of ['Manual', 'Promo']) {
    // 10 percent off the van: 1,008 is 900 and 108 VAT. The room of the senior stays at 800 free of VAT.
    const { hotel, booking } = await open();
    const { line } = await hotel.do('addCharge', { booking, ...van });
    await hotel.do('applyDiscount', { booking, lines: [line], discount: { kind, percentOff: 10 }, reason: 'Agreed' });
    await everywhere(hotel, booking, [800, 900, 108]);
  }
});

test('A moved deduction keeps the VAT it had', async () => {
  const { hotel, booking } = await open();
  const other = await hotel.book({ rooms: ['102'] });
  const { line } = await take(hotel, booking, 112);
  await hotel.do('transferCharge', { lines: [line], toBooking: other, reason: 'Wrong bill' });
  assert.deepEqual((await deductions(hotel, other)).map(partsOf), [[-112, 0, 0, -112]]);
});

test('The server refuses a deduction with another share of VAT, also from another program', async () => {
  const { hotel, booking } = await open();
  await hotel.do('addCharge', { booking, ...van });
  const { store, ctx } = hotel;
  await take(hotel, booking, 96);
  const [{ id, state, ...line }] = (await store.list('folioLine', { where: { Kind: 'Deduction' } })).map((entry) => ({ ...entry.data, id: entry.id, state: entry.state }));
  const typed = Object.fromEntries(['Booking', 'Kind', 'Description', 'BusinessDate', 'MadeOn', 'Shift', 'TaxSetting', 'Qty', 'UnitPrice', 'PriceIncludesVat', 'VatRate', 'ServiceRate', 'DiscountKind', 'Approval', 'ApprovedBy', 'TakenOff', 'ExemptBack'].map((name) => [name, line[name]]).filter(([, value]) => value !== undefined));
  const send = async (more) => {
    const approval = { ...(await store.get(line.Approval)).data };
    const [Approval, Key] = [crypto.randomUUID(), crypto.randomUUID()];
    return store.batch(inTurn(ctx, { bills: [booking] }, [{ op: 'create', contentType: 'approval', id: Approval, data: approval }, { op: 'create', contentType: 'folioLine', id: Key, data: { ...typed, Approval, Key, ...more } }]), { key: Key });
  };
  const wrong = /VAT of what it is taken from/;
  await assert.rejects(send({ ExemptBack: 0 }), wrong);
  await assert.rejects(send({ ExemptBack: undefined }), wrong);
  await assert.rejects(send({ ExemptBack: -96 }), wrong);
  await assert.rejects(send({ ExemptBack: -40.01 }), wrong);
  await send({});
  assert.equal((await deductions(hotel, booking)).length, 2);
});
