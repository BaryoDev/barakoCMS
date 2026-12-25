// What one sale shows, on the screen and on the paper that stays in the office. The customer's slip is in slip.mjs.
import { html, SheetRows, Stack, dec, money, showDate, showTime } from '../../../shell/kit.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { NOT_FOUND, isBlank } from '../../inventory/commands/common.mjs';
import { isMoneyBack, methodName } from '../commands/money.mjs';
import { discountOf } from '../commands/pricing.mjs';
import { DISCOUNT_KINDS, NO_NUMBER, above, customerName, named, paymentName, stateOf } from './common.mjs';
import { totalRows } from './sell-parts.mjs';

/** Columns that are empty on every row only take up room, most of all on a phone. */
export const filled = (columns, rows, always) => columns.filter((c) => always.includes(c.key) || rows.some((row) => { const x = c.value ? c.value(row) : row[c.key]; return x && !(c.type === 'money' && dec(x).isZero()); }));

/** The price before it was changed, and nothing when it was not. */
const listPrice = (l) => (isBlank(l.ListPrice) || dec(l.ListPrice).eq(dec(l.UnitPrice)) ? null : l.ListPrice);
const LINE = [
  { key: 'Description', title: 'Item', wrap: true }, { key: 'Qty', title: 'Quantity', type: 'qty' }, { key: 'Unit', title: 'Unit' }, { key: 'UnitPrice', title: 'Price', type: 'money' }, { key: 'LineTotal', title: 'Amount', type: 'money', total: true },
  { key: 'less', title: 'Less', type: 'money', value: (l) => dec(l.LessVat || 0).add(discountOf(l)), render: (l) => { const less = dec(l.LessVat || 0).add(discountOf(l)); return less.isZero() ? '' : `${money(less)} ${DISCOUNT_KINDS[l.DiscountKind] ?? ''}`; } },
  { key: 'ListPrice', title: 'Price in the list', type: 'money', value: listPrice }, { key: 'PriceReason', title: 'Why', wrap: true }, { key: 'approver', title: 'Approved by' },
];
const sentence = (...parts) => parts.filter(Boolean).map((part) => String(part).replace(/\.$/, '')).join('. ');
const agreedBy = ({ approver }) => approver && `Approved by ${approver}`;
// On the screen one column says it all, or the approval would stand outside the window.
const LINE_ON_SCREEN = [...LINE.filter((c) => !['ListPrice', 'PriceReason', 'approver'].includes(c.key)), { key: 'changed', title: 'Price changed', wrap: true, value: (l) => sentence(listPrice(l) && `${money(listPrice(l))} in the list`, l.PriceReason, agreedBy(l)) }];
const NOTE = [
  { key: 'At', title: 'Time', type: 'datetime' }, { key: 'Action', title: 'What' }, { key: 'Subject', title: 'Of', wrap: true }, { key: 'Detail', title: 'Detail', wrap: true }, { key: 'Reason', title: 'Why', wrap: true }, { key: 'by', title: 'By' }, { key: 'approver', title: 'Approved by' },
];
const NOTE_ON_SCREEN = [
  { key: 'At', title: 'Time', type: 'datetime' }, { key: 'Action', title: 'What', wrap: true, value: (n) => sentence(n.Action, !n.Detail?.includes(n.Subject) && n.Subject, n.Detail) },
  { key: 'Reason', title: 'Why', wrap: true }, { key: 'by', title: 'Who', wrap: true, value: (n) => sentence(n.by, agreedBy(n)) },
];
const payment = (methods) => [
  { key: 'Number', title: 'Payment', value: (p) => p.Number ?? 'Not sent yet' }, { key: 'PaidAt', title: 'Time', type: 'datetime' }, { key: 'Kind', title: 'What', value: paymentName },
  { key: 'Method', title: 'Paid by', value: (p) => methodName(methods, p) },
  { key: 'Amount', title: 'Amount', type: 'money', value: (p) => (isMoneyBack(p) ? dec(p.Amount).neg() : p.Amount) }, { key: 'Tendered', title: 'Received', type: 'money' }, { key: 'Change', title: 'Change', type: 'money' }, { key: 'Reference', title: 'Reference', value: (p) => [p.Reference, p.ChequeNumber, p.Bank, p.Note].filter(Boolean).join(', ') },
];

const SOLD = ['Description', 'Qty', 'Unit', 'UnitPrice', 'LineTotal'];

export const linesOnPaper = (lines) => filled(LINE, lines, SOLD);
export const lineColumns = (lines) => filled(LINE_ON_SCREEN, lines, SOLD);
export const paymentColumns = (methods, payments) => filled(payment(new Map(methods.map((m) => [m.id, m]))), payments, ['Number', 'PaidAt', 'Method', 'Amount']);
export const notesOnPaper = (notes) => filled(NOTE, notes, ['At', 'Action']);
export const noteColumns = (notes) => filled(NOTE_ON_SCREEN, notes, ['At', 'Action']);

/** [label, text] of everything about a sale that is not in its lines. */
export function factsOf(data, cashier, nameOf) {
  const { sale, customer, owed, lines } = data;
  const ids = [...new Set(lines.filter((l) => l.DiscountIds).map((l) => `${DISCOUNT_KINDS[l.DiscountKind]} ID ${l.DiscountIds}${l.DiscountNames ? `, ${l.DiscountNames}` : ''}`))];
  return [
    ['Status', data.pending ? 'Waiting to be sent' : stateOf(sale)], ['Customer', customerName(customer) || sale.CustomerName || (sale.Customer ? NOT_FOUND : 'Walk-in')], ['Cashier', cashier], ['Shift', data.shiftNumber ?? NO_NUMBER],
    sale.ApprovedBy && ['Approved by', nameOf(sale.ApprovedBy)], sale.DueDate && ['To be paid by', showDate(sale.DueDate)], above(owed) && ['Still owed', money(owed, { currency: true })], ids.length > 0 && ['Discount', ids.join('; ')], sale.Label && ['Held as', sale.Label],
    sale.DeliverTo && ['Deliver to', sale.DeliverTo], sale.DeliverTo && sale.DeliverOn && ['Deliver on', showDate(sale.DeliverOn)], sale.DeliverTo && sale.DeliveryNote && ['Instruction', sale.DeliveryNote],
  ].filter(Boolean);
}

const endOf = (sale, nameOf) => ({ Voided: `Voided ${showTime(sale.VoidedAt)}, approved by ${nameOf(sale.VoidedBy) || 'a supervisor'}. ${sale.VoidReason}`, Cancelled: `Dropped before it was paid. ${sale.EndReason}` })[sale.state];

export function SalePaper({ store, ctx, data, methods, cashier, nameOf, onClose }) {
  const { sale, lines, payments, notes } = data;
  const isReturn = sale.Kind === 'Return';
  const heading = (text) => html`<${SheetRows} rows=${[[text, undefined, 'strong']]} />`;
  return html`<${ReportPrint} store=${store} ctx=${ctx} name="sale-office" title=${isReturn ? 'Return, for the office' : 'Sale, for the office'} number=${named(isReturn ? 'Return' : 'Sale', sale.Number)} onClose=${onClose}>${() => html`<${Stack} tight>
    <${SheetRows} rows=${[['Time', showTime(sale.CompletedAt ?? sale.OpenedAt)], ...factsOf(data, cashier, nameOf)]} />
    ${endOf(sale, nameOf) && html`<p>${endOf(sale, nameOf)}</p>`}
    ${lines.length > 0 && html`<${PaperTable} columns=${linesOnPaper(lines)} rows=${lines} />
      <${SheetRows} rows=${totalRows(lines, { isReturn, saysVat: data.saysVat }).map(([label, amount, look]) => [label, money(amount), look === 'total' ? 'strong' : look])} />`}
    ${payments.length > 0 && html`${heading('Payments')}<${PaperTable} columns=${paymentColumns(methods, payments)} rows=${payments} />`}
    ${notes.length > 0 && html`${heading('Changed and agreed to')}<${PaperTable} columns=${notesOnPaper(notes)} rows=${notes} />`}
  <//>`}<//>`;
}
