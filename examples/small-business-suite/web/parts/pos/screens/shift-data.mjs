// One shift with everything its screen and its paper show.
import { dec } from '../../../shell/kit.mjs';
import { saysVat } from '../../hotel/reports/reading.mjs';
import { shiftReport } from '../reports.mjs';
import { figures, soldIn, vatSummary } from '../reports/sales.mjs';
import { METHOD_KINDS, PAYMENT_KINDS, above, vatRows } from './common.mjs';

export async function readShift(store, id) {
  const report = await shiftReport(store, { shift: id });
  const day = report.shift.BusinessDate;
  const sold = await soldIn(store, { from: day, to: day });
  const lines = sold.lines.filter((line) => line.sale.Shift === id);
  return { ...report, vat: vatSummary(lines), figures: figures(lines), saysVat: await saysVat(store, { from: day, to: day }, lines), capped: sold.capped };
}

export const overShortWords = (x) => { const d = dec(x || 0); return d.isZero() ? 'Exact' : d.cmp(0) > 0 ? 'Over' : 'Short'; };

/** The cash, line by line, so that what is above adds up to what is below. */
export const cashRows = (r) => [
  ['Cash at opening', r.openingCash], ['Cash received', r.cashIn], ['Cash given back', dec(r.cashOut || 0).neg()], above(r.takenOutCash) && ['Taken out of the drawer', dec(r.takenOutCash).neg()], ['Cash that should be there', r.expectedCash, 'total'],
  r.countedCash !== null && ['Cash counted', r.countedCash], r.overShort !== null && [overShortWords(r.overShort), r.overShort, 'total'],
].filter(Boolean);

export const meansRows = (r) => r.byMeans.map((m) => [`${METHOD_KINDS[m.means] ?? m.means} (${m.count})`, m.net]);
export const salesRows = (r) => [
  ['Sales before discount', dec(r.vat.total).add(dec(r.vat.statutoryDiscount)).add(dec(r.vat.otherDiscount)).add(dec(r.vat.lessVat))], ['Discount by law', dec(r.vat.statutoryDiscount).neg()], ['Other discount', dec(r.vat.otherDiscount).neg()], above(r.vat.lessVat) && ['VAT taken off', dec(r.vat.lessVat).neg()],
  ['Sales', r.vat.total, 'total'], ...vatRows(r.vat, r.saysVat),
].filter(Boolean);

const PAYMENT_COLUMNS = [
  { key: 'Number', title: 'Number', value: (p) => p.Number ?? 'Not sent yet' }, { key: 'PaidAt', title: 'Time', type: 'datetime' }, { key: 'saleNumber', title: 'Sale' }, { key: 'Kind', title: 'What', value: (p) => PAYMENT_KINDS[p.Kind] ?? p.Kind },
  { key: 'methodName', title: 'Paid by' }, { key: 'Amount', title: 'Amount', type: 'money', total: true, value: (p) => (p.paidOut ? dec(p.Amount).neg() : p.Amount) },
];

/** Money that somebody else took into this drawer, or out of it, is shown with their name. */
export const paymentColumns = ({ payments }) => (payments.some((p) => p.enteredBy) ? [...PAYMENT_COLUMNS, { key: 'enteredBy', title: 'Entered by' }] : PAYMENT_COLUMNS);
