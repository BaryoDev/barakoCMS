import { html, Dialog, Button, Stack, Loading, PrintSheet, SheetRows, SheetTable, dec, money, showDate, showTime, sum, useLoad, useState } from '../../../shell/kit.mjs';
import { GIVEN_BACK, accountOf, below, guestName, paidBy, paperStay, paymentName, numberColumn, NO_NUMBER } from './common.mjs';
import { eventContract, registrationCard } from '../reports.mjs';
import { EventPaper } from './paper-event.mjs';
import { RegistrationPaper } from './paper-registration.mjs';
import { Signatures } from './signatures.mjs';
import { groupLines } from './price.mjs';
import { useCopyMark, withCopy } from './printed.mjs';

const some = (x) => !dec(x || 0).isZero();
const shownIf = (label, value, look) => (some(value) ? [label, money(value), look] : null);

function totalRows({ totals: t, payments, saysVat }) {
  const account = accountOf(payments);
  return [
    ['Total', money(t.charges), 'strong'], shownIf('Paid', dec(t.paid).sub(account.charged)), shownIf('Charged to account', account.charged), shownIf('Deposit held', t.depositHeld),
    [below(t.balance) ? 'To give back' : 'Left to pay', money(dec(t.balance).abs()), 'strong'], shownIf('Received on account since then', account.received, 'note'),
    shownIf('Sales with VAT', t.vatable, 'note'), shownIf('VAT', t.vat, 'note'), shownIf('Sales free of VAT', t.exempt, 'note'), saysVat && shownIf('Sales outside VAT', t.outsideVat, 'note'),
    shownIf('Senior and PWD discount', t.statutoryDiscount, 'note'), shownIf('Other discount', t.otherDiscount, 'note'), shownIf('Service charge', t.serviceCharge, 'note'), shownIf(saysVat ? 'From the till, VAT on its own slip' : 'From the till, on its own slip', t.fromTill, 'note')];
}

const paymentText = (p) => [paymentName(p), p.MethodKind !== 'OnCredit' && paidBy(p), showDate(p.BusinessDate, 'plain')].filter(Boolean).join(', ');
const signed = (p) => (GIVEN_BACK.includes(p.Kind) ? dec(p.Amount).neg() : dec(p.Amount));
const cards = (lines) => [...new Set(lines.filter((l) => l.DiscountIds).map((l) => `${l.DiscountKind}: ${[l.DiscountIds, l.DiscountNames].filter(Boolean).join(', ')}`))];

function Narrow({ data }) {
  const { booking, lines, payments } = data;
  return html`<${SheetRows} rows=${[
    [booking.GuestName], [`Room ${booking.rooms.join(', ')}`], [paperStay(booking.Arrival, booking.Departure)],
    ...groupLines(lines).map((g) => [g.count > 1 ? `${g.title} x ${g.count}` : g.title, money(sum(g.lines.map((l) => l.LineTotal)))]),
    ...totalRows(data), ...payments.map((p) => [paymentText(p), money(signed(p)), 'note']), ...cards(lines).map((c) => [c, undefined, 'note'])]} />`;
}

function Wide({ data }) {
  const { booking, customer, lines, payments } = data;
  const less = (l) => dec(l.LessVat || 0).add(dec(l.StatutoryDiscount || 0)).add(dec(l.OtherDiscount || 0));
  return html`<${Stack}>
    <${SheetRows} rows=${[['Guest', guestName(customer) || booking.GuestName], customer?.Address && ['Address', customer.Address], ['Room', booking.rooms.join(', ')], ['Stay', paperStay(booking.Arrival, booking.Departure)],
      booking.ActualIn && ['Checked in', showTime(booking.ActualIn)], booking.ActualOut && ['Checked out', showTime(booking.ActualOut)]]} />
    <${SheetTable} totals=${false} rows=${lines} columns=${[{ key: 'BusinessDate', title: 'Date', type: 'date' }, { key: 'Description', title: 'Charge' }, { key: 'Qty', title: 'Qty', type: 'qty' },
      { key: 'UnitPrice', title: 'Price', type: 'money' }, { key: 'less', title: 'Less', type: 'money', value: (l) => (some(less(l)) ? less(l).neg() : '') }, { key: 'LineTotal', title: 'Amount', type: 'money' }]} />
    ${payments.length > 0 && html`<${SheetTable} totals=${false} rows=${payments} columns=${[numberColumn('Payment'), { key: 'what', title: 'What', value: paymentText }, { key: 'Amount', title: 'Amount', type: 'money', value: signed }]} />`}
    <${SheetRows} rows=${totalRows(data)} />
    ${cards(lines).length > 0 && html`<${SheetRows} rows=${cards(lines).map((c) => [c])} />`}
    <${SheetRows} rows=${[['Number of the registered sales document, if one was given', '____________________']]} />
    <${Signatures} names=${['Guest', 'Front desk']} />
  <//>`;
}

const PAPERS = [{ value: 'A4', label: 'Bill, full page' }, { value: '80mm', label: 'Bill, small roll' }, { value: 'card', label: 'Registration card' }, { value: 'event', label: 'Event contract' }];

export function PrintDialog({ store, ctx, data, lists, onClose }) {
  const [paper, setPaper] = useState('');
  const business = lists.business[0];
  const mark = useCopyMark(ctx, 'guest-bill', { id: data.booking.id, stamp: [data.booking.state, data.booking.GuestName, data.lines, data.payments].map((x) => (Array.isArray(x) ? x.map((r) => [r.id, r.LineTotal ?? r.Amount]) : x)) });
  const head = { name: business?.Name ?? ctx.tenant.name, address: business?.Address ?? ctx.tenant.address };
  if (!paper) {
    return html`<${Dialog} open title="What do you want to print?" size="small" onClose=${onClose}><${Stack} tight>
      ${PAPERS.filter((p) => p.value !== 'event' || isEvent(data)).map((p) => html`<${Button} key=${p.value} big icon="print" onClick=${() => setPaper(p.value)}>${p.label}<//>`)}
    <//><//>`;
  }
  if (paper === 'card' || paper === 'event') return html`<${Agreement} key=${paper} ...${{ store, ctx, data, head, paper, onClose }} />`;
  return html`<${PrintSheet} name="guest-bill" open onClose=${onClose} size=${paper} title="Guest bill" number=${withCopy(data.booking.Number || NO_NUMBER, mark)} business=${head}>
    ${paper === 'A4' ? html`<${Wide} data=${data} />` : html`<${Narrow} data=${data} />`}
    ${business?.PrintFooter && html`<p style=${{ textAlign: 'center', marginTop: '10px' }}>${business.PrintFooter}</p>`}
  <//>`;
}

const isEvent = ({ booking, lines }) => Boolean(booking.EventName) || lines.some((l) => ['Function', 'Package'].includes(l.Kind));

function Agreement({ store, ctx, data, head, paper, onClose }) {
  const read = useLoad(() => (paper === 'card' ? registrationCard : eventContract)(store, { booking: data.booking.id }, ctx), [store, data.booking.id]);
  const name = paper === 'card' ? 'registration-card' : 'event-contract';
  const mark = useCopyMark(ctx, name, read.value && { id: data.booking.id, stamp: [read.value.rooms ?? [], read.value.packages ?? [], read.value.functionRooms ?? [], read.value.payments?.length, read.value.total, read.value.totals, read.value.terms] });
  if (!read.value) return html`<${Dialog} open title="Getting it ready" size="small" onClose=${onClose}><${Loading} of=${read}>${() => null}<//><//>`;
  return html`<${PrintSheet} name=${paper === 'card' ? 'registration-card' : 'event-contract'} open onClose=${onClose} size="A4" title=${paper === 'card' ? 'Guest registration card' : 'Event contract'} number=${withCopy(data.booking.Number || NO_NUMBER, mark)} business=${head}>
    ${paper === 'card' ? html`<${RegistrationPaper} card=${read.value} />` : html`<${EventPaper} paper=${read.value} />`}
  <//>`;
}
