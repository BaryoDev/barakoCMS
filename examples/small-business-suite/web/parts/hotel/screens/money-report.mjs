import { html, Stack, SheetRows, dec, sum, money, showDate, showTime, qty } from '../../../shell/kit.mjs';
import { lateWords } from '../../shared/own-shift.mjs';
import { PaperTable } from './paper-table.mjs';
import { CHARGE_KINDS, METHOD_KINDS, PAYMENT_KINDS, GIVEN_BACK, below, paidBy, paymentName, named, numberColumn } from './common.mjs';
import { Signatures } from './signatures.mjs';

export const meansName = (row) => METHOD_KINDS[row.means] ?? row.means;
export const percent = (share) => `${qty(dec(share || 0).mul(100).round(1))}%`;
export const overShortWords = (x) => { const d = dec(x || 0); return d.isZero() ? 'Exact' : d.cmp(0) > 0 ? 'Over' : 'Short'; };

/** A deposit that is used came in earlier, and a bill put on account comes in later. Both pay a bill, and neither is money of the shift. */
export const isMoney = (p) => !['FromDeposit', 'OnCredit', 'ToRoom'].includes(p.MethodKind ?? p.means);
const signed = (p) => (GIVEN_BACK.includes(p.Kind) ? dec(p.Amount).neg() : p.Amount);

/** Only money that came in or went out is added up. What paid a sale or a bill without money stands beside it. */
export const moneyColumns = [
  { key: 'Amount', title: 'Money', type: 'money', total: true, value: (p) => (isMoney(p) ? signed(p) : '') },
  { key: 'noMoney', title: 'No money', type: 'money', value: (p) => (isMoney(p) ? '' : signed(p)) },
];

export const paymentColumns = [
  numberColumn('Number'),
  { key: 'PaidAt', title: 'Time', type: 'datetime' },
  { key: 'guest', title: 'Guest' },
  { key: 'Kind', title: 'What', value: paymentName },
  { key: 'MethodKind', title: 'Paid by', value: (p) => paidBy(p) },
  ...moneyColumns,
];

/** Only a report over the days on both sides of the registration has both. */
export const outsideVat = (r) => r.saysVat && some(r.vat.outsideVat) && ['Sales outside VAT', r.vat.outsideVat];

const some = (amount) => dec(amount || 0).cmp(0) !== 0;
/** The cash part, the same on the shift report and on the daily report. */
export function cashRows(r) {
  return [
    ['Cash at opening', r.openingCash], ['Cash received', r.cashIn], ['Cash paid out', dec(r.cashOut || 0).neg()],
    some(r.takenOutCash) && ['Taken out for suppliers, vouchers and the bank', dec(r.takenOutCash).neg()], some(r.takenBetween) && ['Taken out between shifts', dec(r.takenBetween).neg()], some(r.addedBetween) && ['Put in between shifts', r.addedBetween],
    ['Cash that should be in the drawer', r.expectedCash, 'total'], some(r.handedOver) && ['Handed from shift to shift, counted once', r.handedOver, 'note'],
    r.countedCash !== null && r.countedCash !== undefined && ['Cash counted', r.countedCash],
    r.overShort !== null && r.overShort !== undefined && [overShortWords(r.overShort), r.overShort, 'total'],
  ];
}

const SLIPS = { card: 'Card slips', cheque: 'Cheques', other: 'E-wallet and bank transfers' };
const isNothing = (x) => x === null || x === undefined;
const slipsOf = (r) => Object.keys(SLIPS).filter((name) => some(r.expected?.[name]) || some(r.counted?.[name])).map((name) => ({
  title: SLIPS[name], expected: r.expected?.[name] ?? 0, counted: r.counted?.[name] ?? null, difference: r.differences?.[name] ?? null,
}));

/** Card slips, cheques and transfers of one shift, each with what should be there, what was counted and the difference. */
export const slipRows = (r) => slipsOf(r).flatMap((s) => (below(s.expected) && !some(s.counted) ? [[`${s.title}: more given back than taken`, s.expected, 'note']] : [
  [`${s.title}: should be`, s.expected], ...(r.counted ? [isNothing(s.counted) ? [`${s.title}: not counted`, 0, 'note'] : [`${s.title}: counted`, s.counted], !isNothing(s.difference) && [`${s.title}: ${overShortWords(s.difference).toLowerCase()}`, s.difference, 'total']] : []),
]));
/** The same in a few words, for a list of shifts. */
export function slipWords(r) {
  if (!r.counted) return '';
  const slips = slipsOf(r);
  const wrong = slips.filter((s) => (isNothing(s.counted) && !below(s.expected)) || some(s.difference));
  if (wrong.length === 0) return slips.length > 0 ? 'Exact' : '';
  return wrong.map((s) => `${s.title} ${isNothing(s.counted) ? 'not counted' : `${overShortWords(s.difference).toLowerCase()} ${money(dec(s.difference).abs())}`}`).join(', ');
}

/** Has this shift a slip that does not agree, or that nobody counted? */
export const slipsAreOff = (r) => !['', 'Exact'].includes(slipWords(r));

/** Money by means, and apart from it what paid a bill without any money. */
export function meansRows(r, countOf = (m) => `(${m.count})`) {
  const [real, other] = [r.byMeans.filter(isMoney), r.byMeans.filter((m) => !isMoney(m))];
  const line = (m) => [`${meansName(m)} ${countOf(m)}`, m.net];
  return [...real.map(line), ['Money in all', sum(real.map((m) => m.net)), 'total'], ...other.map((m) => [`${line(m)[0]}, no money`, m.net, 'note'])];
}

/** Money by kind. What was put on an account stands by itself, because nobody paid it yet, and so does what came in for it later. */
export function kindRows(r) {
  const rows = new Map();
  const add = (title, count, amount) => rows.set(title, { count: count + (rows.get(title)?.count ?? 0), amount: dec(amount).add(rows.get(title)?.amount ?? 0) });
  for (const { kind, count, amount } of r.byKind) {
    const usual = PAYMENT_KINDS[kind] ?? kind;
    const apart = r.payments.filter((p) => p.Kind === kind && paymentName(p) !== usual);
    add(usual, count - apart.length, dec(amount).sub(sum(apart.map((p) => p.Amount))));
    for (const p of apart) add(paymentName(p), 1, p.Amount);
  }
  return [...rows].filter(([, { count }]) => count > 0).map(([title, row]) => ({ id: title, title, ...row, keep: (p) => paymentName(p) === title }));
}

/** A sale never makes these fall below zero by itself. It takes something off a sale that stands on another day. */
export const belowZero = (vat, saysVat) => {
  const names = saysVat ? [below(vat.vatable) && 'Sales with VAT', below(vat.exempt) && 'Sales free of VAT'].filter(Boolean) : [];
  return names.length > 0 && `${names.join(' and ')} below zero: something was taken off or taken back here from a sale of another day.`;
};

export function MoneySheet({ report: r, title, small, extra = [], charges = 'Charges' }) {
  const shift = r.shift?.OpenedAt ? r.shift : null;
  const rows = [
    [title], shift && [`${named('Shift', shift.Number)}, ${shift.Drawer}`], shift && lateWords(shift) && [lateWords(shift)], shift && [`Opened ${showTime(shift.OpenedAt)}${shift.ClosedAt ? `, closed ${showTime(shift.ClosedAt)}` : ''}`],
    ...cashRows(r).filter(Boolean).map(([label, value, look]) => [label, money(value), look === 'total' ? 'strong' : undefined]),
    ...slipRows(r).filter(Boolean).map(([label, value, look]) => [label, money(value), look === 'total' ? 'strong' : undefined]), ...(r.shifts ?? []).filter((s) => slipsAreOff(s)).map((s) => [`${named('Shift', s.number)}: ${slipWords(s)}`]),
    shift?.CloseNote && [`Note: ${shift.CloseNote}`],
    ['Money by means', undefined, 'strong'], ...meansRows(r).map(([label, value, look]) => [label, money(value), look === 'total' ? 'strong' : look]),
    ['Money by kind', undefined, 'strong'], ...kindRows(r).map((k) => [`${k.title} (${k.count})`, money(k.amount)]),
    r.chargesByKind?.length > 0 && [charges, undefined, 'strong'], ...(r.chargesByKind ?? []).map((c) => [`${CHARGE_KINDS[c.kind] ?? c.kind} (${c.count})`, money(c.total)]),
    ...(r.vat && r.saysVat ? [['Sales with VAT', money(r.vat.vatable), 'note'], ['VAT', money(r.vat.vat), 'note'], ['Sales free of VAT', money(r.vat.exempt), 'note'], outsideVat(r) && ['Sales outside VAT', money(r.vat.outsideVat), 'note']] : []),
    r.vat && belowZero(r.vat, r.saysVat) && [belowZero(r.vat, r.saysVat)], r.vat && ['Senior and PWD discount', money(r.vat.statutoryDiscount), 'note'], ...extra,
  ];
  return html`<${Stack}><${SheetRows} rows=${rows} />
    ${!small && r.payments?.length > 0 && html`<${PaperTable} columns=${paymentColumns} rows=${r.payments} />`}
    <${Signatures} names=${['Cashier', 'Checked by']} />
  <//>`;
}

export const dayTitle = (day) => `For ${showDate(day)}`;
