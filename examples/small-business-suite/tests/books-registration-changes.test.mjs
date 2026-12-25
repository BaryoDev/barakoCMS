// A business that starts or stops being registered for VAT while a guest stays: what the books say of the VAT charged and taken back.
import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import * as reports from '../web/parts/books/reports.mjs';
import { saveTaxRates } from '../web/parts/shared/tax-rates.mjs';
import { Hotel, OWNER, day } from './hotel-helper.mjs';

const RATES = { VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' };

/** One night, and 224.00 taken off the next day, when the registration is another one. Both days are posted. */
async function stay({ before, after, named }) {
  const hotel = await Hotel.open({ tax: { VatRegistered: before } });
  hotel.as(OWNER);
  await saveTaxRates(hotel.store, { data: { ...RATES, EffectiveFrom: day(1), VatRegistered: after } });
  const booking = await hotel.book({ nights: 1 });
  await hotel.nextDay(1);
  const [room] = await hotel.store.list('folioLine', { where: { Booking: booking } });
  await hotel.do('addCharge', { booking, kind: 'Deduction', unitPrice: 224, description: 'Noise', reason: 'Noise', takenFrom: named ? room.id : undefined });
  for (const date of [day(0), day(1)]) await hotel.do('postDay', { date });
  return hotel;
}

for (const named of [true, false]) {
  const what = named ? 'one charge' : 'the whole bill';

  test(`Money taken off ${what} from before the registration takes back no VAT, because none was charged`, async () => {
    const hotel = await stay({ before: false, after: true, named });
    assert.equal((await hotel.store.list('journal')).length, 2);
    const vat = await reports.vatSummary(hotel.store, { from: day(0), to: day(1) });
    assert.equal(vat.outputVat, 0);
    await balanced(hotel, { vat: 0, owed: 896 });
  });

  test(`Money taken off ${what} after the registration ended takes back the VAT that was charged`, async () => {
    const hotel = await stay({ before: true, after: false, named });
    assert.equal((await hotel.store.list('journal')).length, 2);
    const [first, second] = await Promise.all([day(0), day(1)].map((date) => reports.vatSummary(hotel.store, { from: date, to: date })));
    assert.deepEqual([first.outputVat, second.outputVat], [120, -24]);
    await balanced(hotel, { vat: 96, owed: 896 });
  });
}

/** What is owed as VAT is a credit, and what the guest owes a debit. */
async function balanced({ store }, { vat, owed }) {
  const { rows, balanced: equal } = await reports.trialBalance(store, { to: day(1) });
  const of = (code) => rows.filter((row) => row.code === code).reduce((sum, row) => sum + row.debit - row.credit, 0);
  assert.equal(equal, true);
  assert.deepEqual({ vat: of(CODES.outputVat) || 0, owed: of(CODES.guestLedger) }, { vat: -vat || 0, owed });
}
