// Every senior, PWD and other discount in one register, whether it was given on a hotel bill or at the till.
import { discountRegister as ofHotel } from '../hotel/reports.mjs';
import { saysVat } from '../hotel/reports/reading.mjs';
import { discountRegister as ofTill } from '../pos/reports.mjs';
import { cmp, groupBy, stored, sumOf } from '../hotel/commands/common.mjs';

const NOTHING = { rows: [], capped: false };
const MONEY = ['gross', 'lessVat', 'discount', 'total'];

const fromHotel = (row) => ({ ...row, where: 'Hotel' });
const fromTill = (row) => ({
  id: row.id, where: 'Till', date: row.date, sale: row.sale, number: row.number ?? '', guest: row.buyer || row.customer || 'Walk-in', description: row.name, kind: row.kind, ids: row.idNumber, names: row.customer, approvedBy: row.approvedBy,
  gross: row.gross, lessVat: row.lessVat, discount: row.discount, total: row.total,
});

/** { from, to }: { rows, totals, saysVat, capped }. A business that has only one of the two gets that one. */
export async function allDiscounts(store, { from, to }) {
  const range = { from, to };
  const [vat, hotel, till] = await Promise.all([
    saysVat(store, range),
    store.definition('folioLine') ? ofHotel(store, range) : NOTHING,
    store.definition('saleLine') ? ofTill(store, range) : NOTHING,
  ]);
  const rows = [...hotel.rows.map(fromHotel), ...till.rows.map(fromTill)].sort((a, b) => cmp(a.date, b.date) || cmp(a.where, b.where) || cmp(a.number, b.number));
  const totals = [...groupBy(rows, 'kind')].map(([kind, of]) => ({ kind, count: of.length, ...Object.fromEntries(MONEY.map((name) => [name, stored(sumOf(of, name))])) }));
  return { from, to, rows, totals, saysVat: Boolean(vat || hotel.saysVat), capped: Boolean(hotel.capped || till.capped) };
}
