import { html, Dialog, Button, Stack, PrintSheet, SheetRows, SheetTable, dec, money, showDate, showTime, sum, useState } from '../../../shell/kit.mjs';
import { PAYMENT_KINDS, GIVEN_BACK, below, guestName, paidBy, stayText } from './common.mjs';
import { groupLines } from './price.mjs';

const some = (x) => !dec(x || 0).isZero();
const shownIf = (label, value, look) => (some(value) ? [label, money(value), look] : null);

function totalRows(t) {
  return [
    ['Total', money(t.charges), 'strong'], shownIf('Paid', t.paid), shownIf('Deposit held', t.depositHeld),
    [below(t.balance) ? 'To give back' : 'Left to pay', money(dec(t.balance).abs()), 'strong'],
    shownIf('Sales with VAT', t.vatable, 'note'), shownIf('VAT', t.vat, 'note'), shownIf('Sales free of VAT', t.exempt, 'note'),
    shownIf('Senior and PWD discount', t.statutoryDiscount, 'note'), shownIf('Other discount', t.otherDiscount, 'note'), shownIf('Service charge', t.serviceCharge, 'note')];
}

const paymentText = (p) => [PAYMENT_KINDS[p.Kind], paidBy(p), showDate(p.BusinessDate, 'short')].join(', ');
const signed = (p) => (GIVEN_BACK.includes(p.Kind) ? dec(p.Amount).neg() : dec(p.Amount));
const cards = (lines) => [...new Set(lines.filter((l) => l.DiscountIds).map((l) => `${l.DiscountKind}: ${[l.DiscountIds, l.DiscountNames].filter(Boolean).join(', ')}`))];

function Narrow({ data }) {
  const { booking, lines, payments, totals } = data;
  return html`<${SheetRows} rows=${[
    [booking.GuestName], [`Room ${booking.rooms.join(', ')}`], [stayText(booking.Arrival, booking.Departure)],
    ...groupLines(lines).map((g) => [g.count > 1 ? `${g.title} x ${g.count}` : g.title, money(sum(g.lines.map((l) => l.LineTotal)))]),
    ...totalRows(totals), ...payments.map((p) => [paymentText(p), money(signed(p)), 'note']), ...cards(lines).map((c) => [c, undefined, 'note'])]} />`;
}

function Wide({ data }) {
  const { booking, customer, lines, payments, totals } = data;
  const less = (l) => dec(l.LessVat || 0).add(dec(l.StatutoryDiscount || 0)).add(dec(l.OtherDiscount || 0));
  return html`<${Stack}>
    <${SheetRows} rows=${[['Guest', guestName(customer) || booking.GuestName], customer?.Address && ['Address', customer.Address], ['Room', booking.rooms.join(', ')], ['Stay', stayText(booking.Arrival, booking.Departure)],
      booking.ActualIn && ['Checked in', showTime(booking.ActualIn)], booking.ActualOut && ['Checked out', showTime(booking.ActualOut)]]} />
    <${SheetTable} totals=${false} rows=${lines} columns=${[{ key: 'BusinessDate', title: 'Date', type: 'date' }, { key: 'Description', title: 'Charge' }, { key: 'Qty', title: 'Qty', type: 'qty' },
      { key: 'Gross', title: 'Price', type: 'money' }, { key: 'less', title: 'Less', type: 'money', value: (l) => (some(less(l)) ? less(l).neg() : '') }, { key: 'LineTotal', title: 'Amount', type: 'money' }]} />
    ${payments.length > 0 && html`<${SheetTable} totals=${false} rows=${payments} columns=${[{ key: 'Number', title: 'Payment' }, { key: 'what', title: 'What', value: paymentText }, { key: 'Amount', title: 'Amount', type: 'money', value: signed }]} />`}
    <${SheetRows} rows=${totalRows(totals)} />
    ${cards(lines).length > 0 && html`<${SheetRows} rows=${cards(lines).map((c) => [c])} />`}
    <${SheetRows} rows=${[['Number of the registered sales document, if one was given', '____________________']]} />
    <${Signatures} names=${['Guest', 'Front desk']} />
  <//>`;
}

export const Signatures = ({ names }) => html`<div style=${{ display: 'flex', gap: '48px', marginTop: '48px' }}>${names.map((name) => html`<div style=${{ flex: 1, borderTop: '1px solid #000', textAlign: 'center' }}>${name}</div>`)}</div>`;

function RegistrationCard({ data, business }) {
  const { booking, customer } = data;
  return html`<${Stack}>
    <${SheetRows} rows=${[
      ['Guest', guestName(customer)], ['Address', customer?.Address || ' '], ['Phone', customer?.Phone || ' '], ['Nationality', customer?.Nationality || ' '],
      ['ID shown', booking.IdShown || ' '], ['Room', booking.rooms.join(', ')], ['Arrives', showDate(booking.Arrival)], ['Leaves', showDate(booking.Departure)],
      ['Adults and children', `${booking.Adults} and ${booking.Children || 0}`], business?.CheckOutTime && ['Check-out time', business.CheckOutTime]]} />
    ${business?.HouseRules && html`<div><strong>House rules</strong><p style=${{ whiteSpace: 'pre-line' }}>${business.HouseRules}</p></div>`}
    <${Signatures} names=${['Guest', 'Front desk']} />
  <//>`;
}

const PAPERS = [{ value: 'A4', label: 'Bill, full page' }, { value: '80mm', label: 'Bill, small roll' }, { value: 'card', label: 'Registration card' }];

export function PrintDialog({ ctx, data, lists, onClose }) {
  const [paper, setPaper] = useState('');
  const business = lists.business[0];
  const head = { name: business?.Name ?? ctx.tenant.name, address: business?.Address ?? ctx.tenant.address };
  if (!paper) {
    return html`<${Dialog} open title="What do you want to print?" size="small" onClose=${onClose}><${Stack} tight>
      ${PAPERS.map((p) => html`<${Button} key=${p.value} big icon="print" onClick=${() => setPaper(p.value)}>${p.label}<//>`)}
    <//><//>`;
  }
  return html`<${PrintSheet} name=${paper === 'card' ? 'registration-card' : 'guest-bill'} open onClose=${onClose} size=${paper === '80mm' ? '80mm' : 'A4'} title=${paper === 'card' ? 'Guest registration card' : 'Guest bill'} number=${data.booking.Number} business=${head}>
    ${paper === 'card' ? html`<${RegistrationCard} data=${data} business=${business} />` : paper === 'A4' ? html`<${Wide} data=${data} />` : html`<${Narrow} data=${data} />`}
    ${paper !== 'card' && business?.PrintFooter && html`<p style=${{ textAlign: 'center', marginTop: '10px' }}>${business.PrintFooter}</p>`}
  <//>`;
}
