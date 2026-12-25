// Bookings that go on with the rates they were made with. A guest pays what was agreed, so a new tax setting never changes a charge that is there.
import { cmp, isBlank, listAll, orZero, stored, sumOf } from '../commands/common.mjs';
import { isReversal } from '../commands/lines.mjs';
import { taxFields } from '../commands/tax.mjs';
import { postedLines, reservedBookings } from './many.mjs';

const ratesOf = (line) => ({ serviceRate: orZero(line.ServiceRate).toNumber(), vatRate: orZero(line.VatRate).toNumber(), pricesIncludeVat: Boolean(line.PriceIncludesVat) });
const same = (a, b) => ['serviceRate', 'vatRate', 'pricesIncludeVat'].every((name) => a[name] === b[name]);

/**
 * The bookings of guests who are here or still to come with a charge on or after the first day of a setting at other rates than it has. `setting`
 * is a tax setting, stored or still being typed; without it the newest one is taken.
 */
export async function keepsOldRates(store, { setting } = {}) {
  const chosen = setting ?? (await listAll(store, 'taxSetting')).sort((a, b) => cmp(b.EffectiveFrom, a.EffectiveFrom))[0];
  if (isBlank(chosen?.EffectiveFrom)) return { from: null, rates: null, rows: [] };
  const rates = ratesOf(taxFields(chosen));
  const current = (await Promise.all([listAll(store, 'booking', { where: { Staying: true } }), reservedBookings(store)])).flat();
  const charges = await postedLines(store, current);
  const rows = current.flatMap((booking) => {
    const lines = charges.get(booking.id).filter((line) => line.BusinessDate >= chosen.EffectiveFrom);
    const takenBack = new Set(lines.map((line) => line.TakesBack).filter(Boolean));
    const kept = lines.filter((line) => !isReversal(line) && !takenBack.has(line.id) && !same(ratesOf(line), rates)).sort((a, b) => cmp(a.BusinessDate, b.BusinessDate));
    return kept.length === 0 ? [] : [{ ...booking, ...ratesOf(kept[0]), charges: kept.length, first: kept[0].BusinessDate, last: kept.at(-1).BusinessDate, amount: stored(sumOf(kept, 'LineTotal')) }];
  });
  return { from: chosen.EffectiveFrom, rates, rows: rows.sort((a, b) => cmp(a.first, b.first) || cmp(a.Number, b.Number)) };
}
