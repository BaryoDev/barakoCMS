import { html, Stack, SheetRows, dec, money, showDate, showTime, qty } from '../../../shell/kit.mjs';
import { PaperTable } from './paper-table.mjs';
import { CHARGE_KINDS, METHOD_KINDS, PAYMENT_KINDS, GIVEN_BACK, paidBy } from './common.mjs';
import { Signatures } from './signatures.mjs';

export const meansName = (row) => METHOD_KINDS[row.means] ?? row.means;
export const percent = (share) => `${qty(dec(share || 0).mul(100).round(1))}%`;
export const overShortWords = (x) => { const d = dec(x || 0); return d.isZero() ? 'Exact' : d.cmp(0) > 0 ? 'Over' : 'Short'; };

export const paymentColumns = [
  { key: 'Number', title: 'Number' },
  { key: 'PaidAt', title: 'Time', type: 'datetime' },
  { key: 'guest', title: 'Guest' },
  { key: 'Kind', title: 'What', value: (p) => PAYMENT_KINDS[p.Kind] ?? p.Kind },
  { key: 'MethodKind', title: 'Paid by', value: (p) => paidBy(p) },
  { key: 'Amount', title: 'Amount', type: 'money', total: true, value: (p) => (GIVEN_BACK.includes(p.Kind) ? dec(p.Amount).neg() : p.Amount) },
];

/** The cash part, the same on the shift report and on the daily report. */
export function cashRows(r) {
  return [
    ['Cash at opening', r.openingCash], ['Cash received', r.cashIn], ['Cash paid out', dec(r.cashOut || 0).neg()], ['Cash that should be in the drawer', r.expectedCash, 'total'],
    r.countedCash !== null && r.countedCash !== undefined && ['Cash counted', r.countedCash],
    r.overShort !== null && r.overShort !== undefined && [overShortWords(r.overShort), r.overShort, 'total'],
  ];
}

export function MoneySheet({ report: r, title, small, extra = [], charges = 'Charges' }) {
  const shift = r.shift?.Number ? r.shift : null;
  const rows = [
    [title], shift && [`Shift ${shift.Number}, ${shift.Drawer}`], shift && [`Opened ${showTime(shift.OpenedAt)}${shift.ClosedAt ? `, closed ${showTime(shift.ClosedAt)}` : ''}`],
    ...cashRows(r).filter(Boolean).map(([label, value, look]) => [label, money(value), look === 'total' ? 'strong' : undefined]),
    ['Money by means', undefined, 'strong'], ...r.byMeans.map((m) => [`${meansName(m)} (${m.count})`, money(m.net)]),
    ['Money by kind', undefined, 'strong'], ...r.byKind.map((k) => [`${PAYMENT_KINDS[k.kind] ?? k.kind} (${k.count})`, money(k.amount)]),
    r.chargesByKind?.length > 0 && [charges, undefined, 'strong'], ...(r.chargesByKind ?? []).map((c) => [`${CHARGE_KINDS[c.kind] ?? c.kind} (${c.count})`, money(c.total)]),
    r.vat && ['Sales with VAT', money(r.vat.vatable), 'note'], r.vat && ['VAT', money(r.vat.vat), 'note'], r.vat && ['Sales free of VAT', money(r.vat.exempt), 'note'],
    r.vat && ['Senior and PWD discount', money(r.vat.statutoryDiscount), 'note'], ...extra,
  ];
  return html`<${Stack}><${SheetRows} rows=${rows} />
    ${!small && r.payments?.length > 0 && html`<${PaperTable} columns=${paymentColumns} rows=${r.payments} />`}
    <${Signatures} names=${['Cashier', 'Checked by']} />
  <//>`;
}

export const dayTitle = (day) => `For ${showDate(day)}`;
