// The papers of one sale. The date on them is the date of the sale; the foot of the paper says when it was printed.
import { html, Dialog, Loading, PrintSheet, SheetRows, Stack, dec, money, qty, showDate, showTime, useLoad } from '../../../shell/kit.mjs';
import { ticket as readSlip } from '../reports.mjs';
import { DISCOUNT_KINDS, METHOD_KINDS, above, named, vatRows } from './common.mjs';

const some = (x) => !dec(x || 0).isZero();

function lineRows(slip, sign = 1) {
  return slip.lines.flatMap((l) => {
    const less = dec(l.lessVat || 0).add(dec(l.discount || 0));
    const shown = dec(l.gross).mul(sign);
    return [[l.description, undefined, 'strong'], [`${qty(dec(l.qty).mul(sign))} ${l.unit} x ${money(l.price)}`, money(shown)], sign > 0 && above(less) && [`less ${DISCOUNT_KINDS[l.discountKind] ?? ''}`, money(less.neg()), 'note']];
  });
}

function totalRows({ totals, lines, returnOf, saysVat }) {
  const shown = lines.reduce((all, l) => all.add(dec(l.gross)), dec(0));
  // The lines of a return hold what was paid, discount already off.
  const cut = returnOf !== null ? [] : [
    ['Before discount', money(shown)], some(totals.statutoryDiscount) && ['Discount by law', money(dec(totals.statutoryDiscount).neg())], some(totals.otherDiscount) && ['Discount', money(dec(totals.otherDiscount).neg())],
    some(totals.lessVat) && ['VAT taken off', money(dec(totals.lessVat).neg())],
  ];
  return [
    ...cut, ['TOTAL', money(totals.total, { currency: true }), 'strong'],
    ...vatRows(totals, saysVat).map(([label, amount, look]) => [label, money(amount), look]),
  ];
}

const paidName = (p) => (p.isLater ? `${p.name}, paid later` : { OnAccount: 'On account', Refund: `Given back, ${p.name}`, DepositReturn: `Given back, ${p.name}` }[p.kind] ?? p.name ?? METHOD_KINDS[p.kind]);

/** What came in later pays what went on account, so both together are the total and no more. */
export function paidRows(payments) {
  const later = payments.filter((p) => p.isLater);
  let left = later.reduce((all, p) => all.add(dec(p.amount)), dec(0));
  const first = payments.filter((p) => !p.isLater).flatMap((p) => {
    if (p.kind !== 'OnAccount') return [p];
    const open = dec(p.amount).sub(left).max(0);
    left = left.sub(p.amount).max(0);
    return open.isZero() ? [] : [{ ...p, amount: open.toString() }];
  });
  return [...first, ...later];
}

export function SaleSlip({ slip, first }) {
  const isReturn = slip.returnOf !== null;
  return html`<${Stack} tight>
    <${SheetRows} rows=${[[showTime(slip.at)], [`Cashier: ${slip.cashier}`], slip.customer && [`Customer: ${slip.customer}`], isReturn && [`Goods back from sale ${slip.returnOf}`], slip.reason && [`Reason: ${slip.reason}`]]} />
    <${SheetRows} rows=${lineRows(slip)} />
    <${SheetRows} rows=${totalRows(slip)} />
    <${SheetRows} rows=${[...paidRows(slip.payments).flatMap((p) => [[paidName(p), money(p.tendered ?? p.amount)], p.reference && [`Reference ${p.reference}`, undefined, 'note']]), !isReturn && ['CHANGE', money(slip.change), 'strong'], slip.due && ['To be paid by', showDate(slip.due, 'short')]]} />
    ${slip.discountIds.map((d) => html`<p key=${d.id}>${DISCOUNT_KINDS[d.kind] ?? d.kind} ID ${d.id}${d.name && `, ${d.name}`}</p>`)}
    ${slip.discountIds.length > 0 && html`<p>Signature: ____________________</p>`}
    ${slip.business?.footer && first && html`<p>${slip.business.footer}</p>`}
  <//>`;
}

/** first: the paper given when the sale is made. Every later one is marked Copy. */
export function SlipPrint({ store, sale, copy = false, onClose }) {
  const read = useLoad(() => readSlip(store, { sale }), [sale]);
  if (!read.value) return html`<${Dialog} open title="The slip" size="small" onClose=${onClose}><${Loading} of=${read}>${() => null}<//><//>`;
  const slip = read.value;
  const number = [slip.number ?? 'Number follows when it is sent', copy && 'COPY'].filter(Boolean).join('  ');
  return html`<${PrintSheet} open onClose=${onClose} name="sale-slip" size="80mm" title=${slip.title} number=${number} business=${businessOf(slip)}><${SaleSlip} slip=${slip} first=${!copy} /><//>`;
}

const businessOf = ({ business }) => business && { name: business.name, address: [business.address, business.phone, business.taxId && `TIN ${business.taxId}`].filter(Boolean).join(', ') };

export function VoidPrint({ store, sale, staff, onClose }) {
  const read = useLoad(async () => ({ slip: await readSlip(store, { sale: sale.id }), entry: (await store.get(sale.id)).data }), [sale.id]);
  if (!read.value) return html`<${Dialog} open title="The slip" size="small" onClose=${onClose}><${Loading} of=${read}>${() => null}<//><//>`;
  const { slip, entry } = read.value;
  const by = staff.find((p) => p.id === entry.VoidedBy)?.Name ?? '-';
  return html`<${PrintSheet} open onClose=${onClose} name="void-slip" size="80mm" title="VOID" number=${named('Sale', slip.number)} business=${businessOf(slip)}><${Stack} tight>
    <${SheetRows} rows=${[[`Sold ${showTime(slip.at)}`], [`Voided ${showTime(entry.VoidedAt)}`], [`Reason: ${entry.VoidReason}`], [`Cashier: ${slip.cashier}`], [`Approved by: ${by}`]]} />
    <${SheetRows} rows=${lineRows(slip, -1)} />
    <${SheetRows} rows=${[['TOTAL', money(dec(slip.totals.total).neg(), { currency: true }), 'strong'], ...paidRows(slip.payments).map((p) => [paidName(p), money(dec(p.amount).neg()), 'note'])]} />
    <p>Signature: ____________________</p>
  <//><//>`;
}
