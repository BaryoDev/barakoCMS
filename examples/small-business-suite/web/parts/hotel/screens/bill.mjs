import { html, Screen, Panel, Row, Stack, Button, Notice, Loading, KeyFigures, KeyFigure, Facts, DataTable, StatusTag, useEffect, useLoad, useRef, useState, money, qty, sum, showDate, showTime, dec } from '../../../shell/kit.mjs';
import { bill } from '../reports.mjs';
import { NoShift, useShift } from './drawer.mjs';
import { BookingTag, GIVEN_BACK, accountOf, SOURCES, above, below, guestName, paidBy, paymentName, plural, stayText, useLists, named, numberColumn } from './common.mjs';
import { Sums } from './sums.mjs';
import { ChargeDialog } from './bill-charge.mjs';
import { LineDialog } from './bill-line.mjs';
import { DiscountDialog } from './bill-discount.mjs';
import { PayDialog } from './bill-pay.mjs';
import { PaymentDialog } from './bill-payment.mjs';
import { CheckInDialog, CheckOutDialog, EndDialog, ReopenDialog } from './bill-status.mjs';
import { AddRoomDialog, RemoveRoomDialog, RoomsMenu } from './bill-rooms.mjs';
import { BreakfastDialog, NightPriceDialog } from './bill-nights.mjs';
import { DatesDialog } from './bill-dates.mjs';
import { MoveDialog } from './bill-stay.mjs';
import { PrintDialog } from './bill-print.mjs';

const DIALOGS = {
  charge: ChargeDialog, line: LineDialog, discount: DiscountDialog, pay: PayDialog, deposit: PayDialog, payment: PaymentDialog, giveBack: PaymentDialog, checkIn: CheckInDialog,
  checkOut: CheckOutDialog, cancel: EndDialog, noShow: EndDialog, reopen: ReopenDialog, dates: DatesDialog, move: MoveDialog, rooms: RoomsMenu, addRoom: AddRoomDialog, removeRoom: RemoveRoomDialog, nightPrice: NightPriceDialog, nightBreakfast: BreakfastDialog, print: PrintDialog,
};

const FIRST = ['Room', 'Function', 'ExtraBed', 'ExtraBreakfast'];
const place = (l) => [l.Night ?? l.BusinessDate, l.RoomNight ? 0 : 1, String(FIRST.indexOf(l.Kind) + 1 || 9), l.Room ?? '', l.Description].join(' ');
const inOrder = (a, b) => place(a).localeCompare(place(b));

async function readBill(store, id, ctx) {
  const data = await bill(store, { booking: id }, ctx);
  const rooms = [...(data.booking.rooms ?? [])].sort((a, b) => String(a).localeCompare(String(b), 'en', { numeric: true }));
  return { ...data, lines: [...data.lines].sort(inOrder), booking: { ...data.booking, rooms } };
}

const PATIENCE = 15000;

/**
 * The bill, and a run that ends only when the bill on screen shows what was saved. Without that, somebody quick could open Check out
 * on the figures from before the payment.
 */
function useBill(store, ctx, run, id) {
  const reads = useRef(0);
  const waiting = useRef([]);
  const read = useLoad(async () => {
    const turn = ++reads.current;
    return id ? { ...await readBill(store, id, ctx), turn } : null;
  }, [store, id]);
  useEffect(() => {
    const isDone = (w) => read.error || read.value?.turn >= w.turn;
    waiting.current.filter(isDone).forEach((w) => w.done());
    waiting.current = waiting.current.filter((w) => !isDone(w));
  }, [read.value, read.error]);
  const saveAndRead = async (...args) => {
    const result = await run(...args);
    await new Promise((done) => { waiting.current.push({ turn: reads.current + 1, done }); read.reload(); setTimeout(done, PATIENCE); });
    return result;
  };
  return [read, saveAndRead];
}

export function Bill({ store, ctx, run, navigate, params }) {
  const lists = useLists(store, ['payMethod', 'item', 'hotelPackage', 'staff', 'room', 'roomType', 'roomRate', 'business']);
  const [read, saveAndRead] = useBill(store, ctx, run, params.id);
  const drawer = useShift(store, ctx);
  const { shift } = drawer;
  const [dialog, setDialog] = useState(params.add ? { name: 'addRoom', subject: { room: params.add, from: params.from, to: params.to } } : null);
  const close = () => setDialog(null);
  if (!params.id) return html`<${Screen} title="Bill"><${Notice} tone="info" title="No bill chosen" action=${html`<${Button} onClick=${() => navigate('hotel-desk')}>Go to the front desk<//>`}>Open a guest from the front desk or the room calendar.<//><//>`;
  if (!read.value || !lists.value) return html`<${Screen} title="Bill"><${Loading} of=${read.error ? read : lists.error ? lists : { loading: true, value: null }}>${() => null}<//><//>`;

  const shared = { store, ctx, run: saveAndRead, navigate, data: read.value, lists: lists.value, shift, drawer, open: (name, extra) => setDialog({ name, ...extra }), onClose: close };
  const Open = dialog && DIALOGS[dialog.name];
  return html`<${Opened} ...${shared} />${Open && html`<${Open} key=${dialog.name} ...${shared} mode=${dialog.name} subject=${dialog.subject} />`}`;
}

/** The one thing to do next, in the order a stay goes. */
function nextStep({ booking, totals, payments }, open, shift) {
  const pay = html`<${Button} main big icon="till" hotkey="F8" onClick=${() => open('pay')}>Take payment<//>`;
  if (booking.state === 'Reserved') return html`<${Button} main big icon="check" hotkey="F8" onClick=${() => open('checkIn')}>Check in<//>`;
  const over = below(totals.balance) && shift && [...payments].reverse().find((p) => above(p.left));
  if (over) return html`<${Button} main big icon="undo" hotkey="F8" onClick=${() => open('giveBack', { subject: over.id })}>Give back ${money(dec(totals.balance).neg())}<//>`;
  if (booking.state === 'InHouse') return above(totals.balance) && shift ? pay : html`<${Button} main big icon="check" hotkey="F8" onClick=${() => open('checkOut')}>Check out<//>`;
  if (booking.state === 'CheckedOut' && above(totals.balance) && shift) return pay;
  return null;
}

function Opened({ store, ctx, navigate, data, lists, shift, drawer, open }) {
  const { booking, customer, lines, payments, totals, voided } = data;
  const day = ctx.businessDate;
  const live = ['Reserved', 'InHouse'].includes(booking.state);
  const rooms = booking.rooms ?? [];
  const over = below(totals.balance);
  const next = nextStep(data, open, shift);
  const account = accountOf(payments);
  return html`<${Screen} title=${booking.GuestName || guestName(customer)} sub=${`${named('Bill', booking.Number)}. ${rooms.length ? `Room ${rooms.join(', ')}. ` : ''}${stayText(booking.Arrival, booking.Departure)}`}
    more=${html`<span style=${{ alignSelf: 'center' }}><${BookingTag} state=${booking.state} /></span><${Button} icon="print" onClick=${() => open('print')}>Print bill<//>`}>
    ${(live || above(totals.balance)) && !shift && html`<${NoShift} drawer=${drawer} navigate=${navigate} />`}
    ${booking.state === 'InHouse' && booking.Departure < day && html`<${Notice} tone="wait" title=${`This guest was to leave on ${showDate(booking.Departure)}`} action=${html`<${Button} onClick=${() => open('dates')}>Extend the stay<//>`}>Extend the stay, or check them out.<//>`}
    ${live && booking.state === 'Reserved' && booking.Arrival < day && html`<${Notice} tone="wait" title=${`This guest was to arrive on ${showDate(booking.Arrival)}`} action=${html`<${Button} onClick=${() => open('noShow')}>Mark as no show<//>`}>Check them in if they are here.<//>`}
    ${live && above(totals.depositHeld) && above(totals.balance) && shift && html`<${Notice} tone="info" title=${`A deposit of ${money(totals.depositHeld, { currency: true })} is held for this guest`}
      action=${html`<${Button} onClick=${() => open('pay', { subject: 'deposit' })}>Use the deposit<//>`}>Use it on this bill before taking more money.<//>`}
    ${(booking.EndReason || booking.BalanceNote) && html`<${Notice} tone="info" title=${booking.EndReason ? 'Why this booking ended' : 'Note on this bill'}>${booking.EndReason || booking.BalanceNote}<//>`}
    <${KeyFigures} label="Bill totals">
      <${KeyFigure} label="Charges" value=${totals.charges} type="money" />
      <${KeyFigure} label="Paid" value=${dec(totals.paid).sub(account.charged)} type="money" />
      ${!account.charged.isZero() && html`<${KeyFigure} label="Charged to account" value=${account.charged} type="money" />`}
      ${!dec(totals.depositHeld).isZero() && html`<${KeyFigure} label="Deposit held" value=${totals.depositHeld} type="money" />`}
      <${KeyFigure} label=${over ? 'To give back' : 'Left to pay'} value=${over ? dec(totals.balance).neg() : totals.balance} type="money" tone=${dec(totals.balance).isZero() ? 'good' : 'wait'} />
    <//>
    <${Actions} next=${next} data=${data} open=${open} live=${live} shift=${shift} mayReopen=${store.can('transition', 'booking', 'Reopen')} />
    <${Charges} lines=${lines} voided=${voided.lines} rooms=${lists.room} open=${open} live=${live} />
    <${Payments} payments=${payments} voided=${voided.payments} open=${open} />
    <${Panel} title="How the total is made up"><${Totals} totals=${totals} account=${account} saysVat=${data.saysVat} /><//>
    <${Panel} title="Booking"><${Facts} items=${[
      ['Guest', guestName(customer)], ['Phone', customer?.Phone || booking.Phone || '-'],
      ['Guests', [plural(booking.Adults, 'adult'), booking.Children ? plural(booking.Children, 'child', 'children') : ''].filter(Boolean).join(', ')],
      ['Booked by', SOURCES.find((s) => s.value === booking.Source)?.label ?? '-'],
      booking.ActualIn && ['Checked in', showTime(booking.ActualIn)], booking.ActualOut && ['Checked out', showTime(booking.ActualOut)],
      booking.IdShown && ['ID shown', booking.IdShown], booking.Notes && ['Notes', booking.Notes]]} /><//>
  <//>`;
}

function Actions({ next, data, open, live, shift, mayReopen }) {
  const { booking, totals } = data;
  const inHouse = booking.state === 'InHouse';
  if (!live) return next || (booking.state === 'CheckedOut' && mayReopen) ? html`<${Row}>${next}${booking.state === 'CheckedOut' && mayReopen && html`<${Button} icon="undo" onClick=${() => open('reopen')}>Reopen this bill<//>`}<//>` : null;
  return html`<${Stack}>${next && html`<${Row}>${next}<//>`}<${Row}>
    <${Button} icon="plus" hotkey="F4" onClick=${() => open('charge')}>Add charge<//>
    <${Button} onClick=${() => open('discount')}>Give discount<//>
    ${shift && booking.state === 'Reserved' && above(totals.balance) && html`<${Button} onClick=${() => open('pay')}>Take payment<//>`}
    ${shift && html`<${Button} onClick=${() => open('deposit')}>Take deposit<//>`}
    <${Button} icon="calendar" onClick=${() => open('dates')}>Change dates<//>
    <${Button} onClick=${() => open('rooms')}>Rooms and nights<//>
    ${inHouse && above(totals.balance) && shift && html`<${Button} onClick=${() => open('checkOut')}>Check out<//>`}
    ${!inHouse && html`<${Button} quiet onClick=${() => open('noShow')}>No show<//><${Button} quiet onClick=${() => open('cancel')}>Cancel booking<//>`}
  <//><//>`;
}

const less = (l) => dec(l.LessVat ?? 0).add(dec(l.StatutoryDiscount ?? 0)).add(dec(l.OtherDiscount ?? 0));

const struck = (row, text) => (row.state === 'Voided' ? html`<s>${text}</s>` : text);
const markOf = (row) => (row.state === 'Voided' ? 'Voided' : row.isReversal ? 'Correction' : row.isReversed ? 'Corrected' : '');
// Plain text while there is no mark, because the table reads plain text out as the name of its open button.
const marked = (row, text) => (markOf(row) ? html`${text} <${StatusTag}>${markOf(row)}<//>` : text);

/** Voided entries stay out of the way and out of the totals, one tap from being seen. */
function useVoided(rows, voided, name) {
  const [on, setOn] = useState(false);
  const button = voided.length > 0 && html`<${Button} quiet aria-pressed=${on ? 'true' : 'false'} onClick=${() => setOn(!on)}>${on ? 'Hide' : 'Show'} ${voided.length} voided ${name}<//>`;
  return { button, rows: on ? [...rows, ...voided] : rows };
}

function Charges({ lines, voided, rooms, open, live }) {
  const shown = useVoided(lines, voided, voided.length === 1 ? 'charge' : 'charges');
  const columns = [
    { key: 'Description', title: 'Charge', wrap: true, render: (l) => marked(l, l.Description) },
    { key: 'BusinessDate', title: 'Date', type: 'date' },
    { key: 'Room', title: 'Room', value: (l) => rooms.find((r) => r.id === l.Room)?.Code ?? '' },
    { key: 'UnitPrice', title: 'Price', type: 'money', render: (l) => (dec(l.Qty).abs().cmp(dec(1)) === 0 ? money(l.UnitPrice) : `${qty(l.Qty)} x ${money(l.UnitPrice)}`) },
    { key: 'less', title: 'Less', type: 'money', value: (l) => (less(l).isZero() ? '' : less(l).neg()) },
    { key: 'LineTotal', title: 'Amount', type: 'money', total: sum(lines.map((l) => l.LineTotal)), render: (l) => struck(l, money(l.LineTotal)) },
  ];
  return html`<${Panel} title="Charges" action=${shown.button}><${DataTable} caption="Charges" columns=${columns} rows=${shown.rows} onOpen=${(line) => open('line', { subject: line.id })}
    empty=${{ title: live ? 'No charges yet' : 'No charges', body: live ? 'Room nights show here by themselves. Add anything else with Add charge.' : '' }} /><//>`;
}

const signed = (p) => (GIVEN_BACK.includes(p.Kind) ? dec(p.Amount).neg() : p.Amount);

function Payments({ payments, voided, open }) {
  const shown = useVoided(payments, voided, voided.length === 1 ? 'payment' : 'payments');
  const columns = [
    numberColumn('Number'),
    { key: 'Kind', title: 'What', value: paymentName, render: (p) => marked(p, paymentName(p)) },
    { key: 'MethodKind', title: 'Paid by', value: (p) => paidBy(p) },
    { key: 'PaidAt', title: 'When', type: 'datetime' },
    { key: 'Amount', title: 'Amount', type: 'money', value: signed, render: (p) => struck(p, money(signed(p))) },
  ];
  return html`<${Panel} title="Payments" action=${shown.button}><${DataTable} caption="Payments" columns=${columns} rows=${shown.rows} onOpen=${(p) => open('payment', { subject: p.id })}
    empty=${{ title: 'No payments' }} /><//>`;
}

export function Totals({ totals: t, account, saysVat }) {
  const zero = (x) => dec(x || 0).isZero();
  return html`<div style=${{ maxWidth: '460px' }}><${Sums} label="Totals" rows=${[
    ['Charges, after discounts', t.charges],
    !zero(t.statutoryDiscount) && ['Senior and PWD discount already taken off', t.statutoryDiscount, 'note'],
    !zero(t.otherDiscount) && ['Other discount already taken off', t.otherDiscount, 'note'],
    !zero(t.vatable) && ['Sales with VAT', t.vatable, 'note'], !zero(t.vat) && ['VAT inside', t.vat, 'note'],
    !zero(t.exempt) && ['Sales free of VAT', t.exempt, 'note'], saysVat && !zero(t.outsideVat) && ['Sales outside VAT', t.outsideVat, 'note'], !zero(t.serviceCharge) && ['Service charge inside', t.serviceCharge, 'note'],
    !zero(t.fromTill) && [saysVat ? 'From the till, with VAT on its own slip' : 'From the till, on its own slip', t.fromTill, 'note'],
    ['Paid', dec(t.paid || 0).sub(account.charged).neg()], !account.charged.isZero() && ['Charged to account', account.charged.neg()],
    [below(t.balance) ? 'To give back' : 'Left to pay', below(t.balance) ? dec(t.balance).neg() : t.balance, 'total'],
    !account.received.isZero() && ['Received on account since then', account.received, 'note']]} /></div>`;
}
