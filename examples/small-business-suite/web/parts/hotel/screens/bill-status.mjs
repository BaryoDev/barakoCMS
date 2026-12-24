import { html, Dialog, Form, Stack, Facts, Notice, TextInput, Button, useForm, addDays, money, dec, showDate } from '../../../shell/kit.mjs';
import { checkIn, checkOut, cancelBooking, markNoShow, reopenBooking } from '../commands.mjs';
import { above, below, isManager, nightsText, said, stayText } from './common.mjs';

export function CheckInDialog({ ctx, run, data, onClose }) {
  const { booking } = data;
  const form = useForm({
    initial: { idShown: '' },
    submit: async (v) => {
      await run(checkIn, { booking: booking.id, idShown: v.idShown.trim() }, { saved: said(`${booking.GuestName} is checked in`, `Room ${booking.rooms.join(', ')} until ${showDate(booking.Departure)}.`) });
      onClose();
    },
  });
  return html`<${Dialog} open title=${`Check in ${booking.GuestName}`} onClose=${onClose}>
    <${Form} form=${form} big submitLabel="Check in" hotkey="F9" onCancel=${onClose}><${Stack}>
      ${booking.Arrival > ctx.businessDate && html`<${Notice} tone="wait" title=${`This booking starts on ${showDate(booking.Arrival)}`}>Change the dates first if the guest is staying from today.<//>`}
      <${Facts} items=${[['Room', booking.rooms.join(', ')], ['Stay', stayText(booking.Arrival, booking.Departure)], ['Left to pay', money(data.totals.balance, { currency: true })]]} />
      <${TextInput} label="ID shown" placeholder="Passport, driver's licence" hint="The kind of ID and its number." ...${form.field('idShown')} />
    <//><//>
  <//>`;
}

export function CheckOutDialog({ ctx, run, data, open, shift, onClose }) {
  const { booking, totals } = data;
  const day = ctx.businessDate;
  // The first night counts as used even when the guest leaves on the day they came.
  const slept = day > booking.Arrival ? day : addDays(booking.Arrival, 1);
  const early = booking.Departure > slept;
  const settled = dec(totals.balance).isZero() && dec(totals.depositHeld).isZero();
  const manager = isManager(ctx);
  const form = useForm({
    initial: { balanceNote: '' },
    submit: async (v) => {
      await run(checkOut, { booking: booking.id, ...(v.balanceNote.trim() ? { balanceNote: v.balanceNote.trim() } : {}) }, { saved: said(`${booking.GuestName} is checked out`, `Room ${booking.rooms.join(', ')} is now on the list to clean.`) });
      onClose();
    },
  });
  const why = above(totals.balance) ? `${money(totals.balance, { currency: true })} is still to pay` : below(totals.balance) ? `${money(dec(totals.balance).neg(), { currency: true })} is to be given back` : `A deposit of ${money(totals.depositHeld, { currency: true })} is still held`;
  if (early) {
    return html`<${Dialog} open title="Leaving early" onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Go back<//><${Button} main onClick=${() => open('dates', { subject: slept })}>Change the leaving date<//>`}>
      <p>${booking.GuestName} is booked until ${showDate(booking.Departure)}, ${nightsText(slept, booking.Departure)} more.</p>
      <p>Change the leaving date first. The nights not used come off the bill, and the room is free again. Then check them out.</p>
    <//>`;
  }
  if (!settled && !manager) {
    return html`<${Dialog} open title="Not settled yet" onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Go back<//>${shift && above(totals.balance) && html`<${Button} main onClick=${() => open('pay')}>Take payment<//>`}`}>
      <${Notice} tone="wait" title=${why}>${above(totals.balance) ? 'Take the payment, then check the guest out.' : 'Open the payment on the bill to give the money back, then check the guest out.'} A supervisor can check the guest out with a note.<//>
    <//>`;
  }
  return html`<${Dialog} open title=${`Check out ${booking.GuestName}`} onClose=${onClose}>
    <${Form} form=${form} big submitLabel="Check out" hotkey="F9" onCancel=${onClose}><${Stack}>
      <${Facts} items=${[['Room', booking.rooms.join(', ')], ['Stay', stayText(booking.Arrival, booking.Departure)], ['Charges', money(totals.charges, { currency: true })], ['Paid', money(totals.paid, { currency: true })]]} />
      ${settled ? html`<${Notice} tone="good" title="Nothing is left to pay">Ask for the room key before saving.<//>` : html`<${Notice} tone="wait" title=${why}>Write why the guest may leave like this. It is kept on the bill.<//>
        <${TextInput} label="Why may the guest leave with this unsettled?" required multiline ...${form.field('balanceNote')} />`}
    <//><//>
  <//>`;
}

export function EndDialog({ mode, run, data, onClose }) {
  const { booking, totals } = data;
  const absent = mode === 'noShow';
  const form = useForm({
    initial: { reason: '' },
    submit: async (v) => {
      await run(absent ? markNoShow : cancelBooking, { booking: booking.id, reason: v.reason.trim() }, { saved: said(absent ? `${booking.GuestName} is marked as a no show` : `Booking ${booking.Number} is cancelled`, `Room ${booking.rooms.join(', ')} is free again.`) });
      onClose();
    },
  });
  return html`<${Dialog} open title=${absent ? 'Mark as no show' : 'Cancel this booking'} onClose=${onClose}>
    <${Form} form=${form} submitLabel=${absent ? 'Mark as no show' : 'Cancel the booking'} onCancel=${onClose} cancelLabel="Go back"><${Stack}>
      <p>The rooms held for ${booking.GuestName}, ${stayText(booking.Arrival, booking.Departure)}, become free again and the night charges come off the bill. The booking stays in the record.</p>
      ${above(totals.depositHeld) && html`<${Notice} tone="wait" title=${`A deposit of ${money(totals.depositHeld, { currency: true })} is held`}>It stays on the bill. Return it, or keep it by adding a charge.<//>`}
      <${TextInput} label=${absent ? 'What happened?' : 'Why is it cancelled?'} required placeholder=${absent ? 'Did not arrive, phone not answered' : 'Guest changed plans'} ...${form.field('reason')} />
    <//><//>
  <//>`;
}

export function ReopenDialog({ run, data, onClose }) {
  const { booking } = data;
  const form = useForm({
    initial: { note: '' },
    submit: async (v) => {
      await run(reopenBooking, { booking: booking.id, note: v.note.trim(), reason: v.note.trim() }, { saved: said(`Bill ${booking.Number} is open again`, 'Correct it, then check the guest out.') });
      onClose();
    },
  });
  return html`<${Dialog} open title="Reopen this bill" onClose=${onClose}>
    <${Form} form=${form} submitLabel="Reopen the bill" onCancel=${onClose}><${Stack}>
      <p>${booking.GuestName} shows as in house again until you check them out.</p>
      <${TextInput} label="Why is it reopened?" required ...${form.field('note')} />
    <//><//>
  <//>`;
}
