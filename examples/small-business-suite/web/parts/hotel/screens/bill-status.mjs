import { html, Dialog, Form, Stack, Facts, Notice, TextInput, Button, useForm, addDays, money, dec, showDate } from '../../../shell/kit.mjs';
import { checkIn, checkOut, cancelBooking, markNoShow, reopenBooking } from '../commands.mjs';
import { Approver, noApproval, runAgreed } from './approver.mjs';
import { LateCharge } from './bill-late.mjs';
import { above, below, nightsText, said, stayText, named } from './common.mjs';

export function CheckInDialog({ ctx, run, data, open, onClose }) {
  const { booking } = data;
  const form = useForm({
    initial: { idShown: '' },
    submit: async (v) => {
      await run(checkIn, { booking: booking.id, idShown: v.idShown.trim() }, { saved: said(`${booking.GuestName} is checked in`, `Room ${booking.rooms.join(', ')} until ${showDate(booking.Departure)}.`) });
      onClose();
    },
  });
  if (booking.Arrival > ctx.businessDate) {
    return html`<${Dialog} open title="Arriving early" onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Go back<//><${Button} main onClick=${() => open('dates', { subject: ctx.businessDate })}>Change the dates<//>`}>
      <p>${booking.GuestName} is booked from ${showDate(booking.Arrival)}. Change the dates first, so that the guest has the room from today. Then check them in.</p>
    <//>`;
  }
  return html`<${Dialog} open title=${`Check in ${booking.GuestName}`} onClose=${onClose}>
    <${Form} form=${form} big submitLabel="Check in" hotkey="F9" onCancel=${onClose}><${Stack}>
      <${Facts} items=${[['Room', booking.rooms.join(', ')], ['Stay', stayText(booking.Arrival, booking.Departure)], ['Left to pay', money(data.totals.balance, { currency: true })]]} />
      <${TextInput} label="ID shown" placeholder="Passport, driver's licence" hint="The kind of ID and its number." ...${form.field('idShown')} />
    <//><//>
  <//>`;
}

export function CheckOutDialog({ store, ctx, run, data, lists, open, shift, onClose }) {
  const { booking, totals } = data;
  const day = ctx.businessDate;
  // The first night counts as used even when the guest leaves on the day they came.
  const slept = day > booking.Arrival ? day : addDays(booking.Arrival, 1);
  const early = booking.Departure > slept;
  const free = data.uncharged ?? [];
  const settledMoney = dec(totals.balance).isZero() && dec(totals.depositHeld).isZero();
  const settled = settledMoney && free.length === 0;
  const form = useForm({
    initial: { balanceNote: '', ...noApproval },
    submit: async (v) => {
      await runAgreed({ store, ctx, run, staff: lists.staff }, checkOut, { booking: booking.id, ...(v.balanceNote.trim() && { balanceNote: v.balanceNote.trim() }) }, v, !settled, { saved: said(`${booking.GuestName} is checked out`, `Room ${booking.rooms.join(', ')} is now on the list to clean.`) });
      onClose();
    },
  });
  const why = above(totals.balance) ? `${money(totals.balance, { currency: true })} is still to pay` : below(totals.balance) ? `${money(dec(totals.balance).neg(), { currency: true })} is to be given back` : above(totals.depositHeld) ? `A deposit of ${money(totals.depositHeld, { currency: true })} is still held` : 'A night of this stay has no charge';
  if (early) {
    return html`<${Dialog} open title="Leaving early" onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Go back<//><${Button} main onClick=${() => open('dates', { subject: slept })}>Change the leaving date<//>`}>
      <p>${booking.GuestName} is booked until ${showDate(booking.Departure)}, ${nightsText(slept, booking.Departure)} more.</p>
      <p>Change the leaving date first. The nights not used come off the bill, and the room is free again. Then check them out.</p>
    <//>`;
  }
  return html`<${Dialog} open title=${`Check out ${booking.GuestName}`} onClose=${onClose}>
    <${Form} form=${form} big submitLabel="Check out" hotkey="F9" onCancel=${onClose}><${Stack}>
      <${Facts} items=${[['Room', booking.rooms.join(', ')], ['Stay', stayText(booking.Arrival, booking.Departure)], ['Charges', money(totals.charges, { currency: true })], ['Paid', money(totals.paid, { currency: true })]]} />
      <${LateCharge} ...${{ store, ctx, run, data, lists }} />
      ${settled ? html`<${Notice} tone="good" title="Nothing is left to pay">Ask for the room key before saving.<//>` : html`<${Notice} tone="wait" title=${why} action=${shift && above(totals.balance) && html`<${Button} onClick=${() => open('pay')}>Take payment<//>`}>${above(totals.balance) ? 'Take the payment first. ' : settledMoney ? '' : 'Give the money back first: open the payment on the bill. '}${free.map((n) => `The night of ${showDate(n.night)} in room ${n.room} has no charge. `).join('')}If the guest may leave like this, write why. It is kept on the bill.<//>
        <${TextInput} label="Why may the guest leave with this unsettled?" required multiline ...${form.field('balanceNote')} /><${Approver} ...${{ store, ctx, form, staff: lists.staff }} />`}
    <//><//>
  <//>`;
}

export function EndDialog({ store, ctx, mode, run, data, lists, onClose }) {
  const { booking, totals } = data;
  const absent = mode === 'noShow';
  const form = useForm({
    initial: { reason: '', ...noApproval },
    submit: async (v) => {
      await runAgreed({ store, ctx, run, staff: lists.staff }, absent ? markNoShow : cancelBooking, { booking: booking.id, reason: v.reason.trim() }, v, false, { saved: said(absent ? `${booking.GuestName} is marked as a no show` : `Booking ${booking.Number} is cancelled`, `Room ${booking.rooms.join(', ')} is free again.`) });
      onClose();
    },
  });
  return html`<${Dialog} open title=${absent ? 'Mark as no show' : 'Cancel this booking'} onClose=${onClose}>
    <${Form} form=${form} submitLabel=${absent ? 'Mark as no show' : 'Cancel the booking'} onCancel=${onClose} cancelLabel="Go back"><${Stack}>
      <p>The rooms held for ${booking.GuestName}, ${stayText(booking.Arrival, booking.Departure)}, become free again and the night charges come off the bill. The booking stays in the record.</p>
      ${above(totals.depositHeld) && html`<${Notice} tone="wait" title=${`A deposit of ${money(totals.depositHeld, { currency: true })} is held`}>It stays on the bill. Return it, or keep it by adding a charge.<//>`}
      <${TextInput} label=${absent ? 'What happened?' : 'Why is it cancelled?'} required placeholder=${absent ? 'Did not arrive, phone not answered' : 'Guest changed plans'} ...${form.field('reason')} />
      <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${false} />
    <//><//>
  <//>`;
}

export function ReopenDialog({ run, data, onClose }) {
  const { booking } = data;
  const form = useForm({
    initial: { note: '' },
    submit: async (v) => {
      await run(reopenBooking, { booking: booking.id, note: v.note.trim(), reason: v.note.trim() }, { saved: said(`${named('Bill', booking.Number)} is open again`, 'Correct it, then check the guest out.') });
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
