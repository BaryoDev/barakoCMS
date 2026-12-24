// Bookings that go on with the rates they were made with. A guest pays what was agreed, so a new tax setting never changes a charge that is there.
import { cmp, isBlank, listAll, orZero, stored, sumOf } from '../commands/common.mjs';
import { isReversal } from '../commands/lines.mjs';
import { taxFields } from '../commands/tax.mjs';
import { between, byId, groupBy } from './reading.mjs';

const CURRENT = ['Reserved', 'InHouse'];
const FAR = '9999-12-31';
const ratesOf = (line) => ({ serviceRate: orZero(line.ServiceRate).toNumber(), vatRate: orZero(line.VatRate).toNumber(), pricesIncludeVat: Boolean(line.PriceIncludesVat) });
const same = (a, b) => ['serviceRate', 'vatRate', 'pricesIncludeVat'].every((name) => a[name] === b[name]);

/**
 * The bookings of guests who are here or still to come with a charge on or after the first day of a setting at other rates than it has. `setting`
 * is a tax setting, stored or still being typed; without it the newest one is taken.
 */
export async function keepsOldRates(store, { setting } = {}) {
  const chosen = setting ?? (await listAll(store, 'taxSetting')).sort((a, b) => cmp(b.EffectiveFrom, a.EffectiveFrom))[0];
  if (isBlank(chosen?.EffectiveFrom)) return { from: null, rates: null, rows: [], capped: false };
  const rates = ratesOf(taxFields(chosen));
  const lines = await between(store, 'folioLine', 'BusinessDate', { from: chosen.EffectiveFrom, to: FAR }, 'Posted');
  const takenBack = new Set(lines.map((line) => line.TakesBack).filter(Boolean));
  const other = lines.filter((line) => !isReversal(line) && !takenBack.has(line.id) && !same(ratesOf(line), rates));
  const byBooking = groupBy(other, 'Booking');
  const bookings = await byId(store, [...byBooking.keys()]);
  const rows = [...bookings.values()].filter((booking) => CURRENT.includes(booking.state)).map((booking) => {
    const kept = byBooking.get(booking.id).sort((a, b) => cmp(a.BusinessDate, b.BusinessDate));
    return { ...booking, ...ratesOf(kept[0]), charges: kept.length, first: kept[0].BusinessDate, last: kept.at(-1).BusinessDate, amount: stored(sumOf(kept, 'LineTotal')) };
  });
  return { from: chosen.EffectiveFrom, rates, rows: rows.sort((a, b) => cmp(a.first, b.first) || cmp(a.Number, b.Number)), capped: lines.capped };
}
