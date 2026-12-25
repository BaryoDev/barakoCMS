// One shift with everything its screen and its paper show.
import { dec, html } from '../../../shell/kit.mjs';
import { showValue } from '../../../shell/show.mjs';
import { cellValue } from '../../../shell/csv.mjs';
import { saysVat } from '../../hotel/reports/reading.mjs';
import { shiftReport } from '../reports.mjs';
import { soldIn, vatSummary } from '../reports/sales.mjs';
import { isMoney, moneyColumns, overShortWords } from '../../hotel/screens/money-report.mjs';
import { above, paymentName, vatRows } from './common.mjs';

export { meansRows, overShortWords, slipRows, slipsAreOff } from '../../hotel/screens/money-report.mjs';

export async function readShift(store, id) {
  const report = await shiftReport(store, { shift: id });
  const day = report.shift.BusinessDate;
  const sold = await soldIn(store, { from: day, to: day });
  const lines = sold.lines.filter((line) => line.sale.Shift === id);
  return { ...report, vat: vatSummary(lines), saysVat: await saysVat(store, { from: day, to: day }, lines) };
}

/** The cash, line by line, so that what is above adds up to what is below. */
export const cashRows = (r) => [
  ['Cash at opening', r.openingCash], ['Cash received', r.cashIn], ['Cash given back', dec(r.cashOut || 0).neg()], above(r.takenOutCash) && ['Taken out of the drawer', dec(r.takenOutCash).neg()], ['Cash that should be there', r.expectedCash, 'total'],
  r.countedCash !== null && ['Cash counted', r.countedCash], r.overShort !== null && [overShortWords(r.overShort), r.overShort, 'total'],
].filter(Boolean);

export const salesRows = (r) => [
  ['Sales before discount', dec(r.vat.total).add(dec(r.vat.statutoryDiscount)).add(dec(r.vat.otherDiscount)).add(dec(r.vat.lessVat))], ['Discount by law', dec(r.vat.statutoryDiscount).neg()], ['Other discount', dec(r.vat.otherDiscount).neg()], above(r.vat.lessVat) && ['VAT taken off', dec(r.vat.lessVat).neg()],
  ['Sales', r.vat.total, 'total'], ...vatRows(r.vat, r.saysVat),
].filter(Boolean);

// Beside the menu the list is wider than the screen unless these words go on two lines. On a phone, below 700px, they have all the room.
const FOLDED = { display: 'inline-block', whiteSpace: 'normal', maxWidth: 'max(96px, (700px - 100vw) * 999)' };
const folded = (column, minWidth) => ({ ...column, render: (row) => html`<span style=${{ ...FOLDED, minWidth }}>${showValue(cellValue(column, row), column.type)}</span>` });

const PAYMENT_COLUMNS = [
  { key: 'Number', title: 'Number', value: (p) => p.Number ?? 'Not sent yet' }, folded({ key: 'PaidAt', title: 'Time', type: 'datetime' }), { key: 'saleNumber', title: 'Sale' }, folded({ key: 'Kind', title: 'What', value: paymentName }, 86), folded({ key: 'methodName', title: 'Paid by' }),
];
const [MONEY, NO_MONEY] = moneyColumns;

/** What was charged to an account stands apart, because the money comes later. Money that somebody else took into this drawer, or out of it, is shown with their name. */
export const paymentColumns = ({ payments }) => [
  ...PAYMENT_COLUMNS, MONEY, !payments.every(isMoney) && NO_MONEY, payments.some((p) => p.enteredBy) && folded({ key: 'enteredBy', title: 'Entered by' }),
].filter(Boolean);
