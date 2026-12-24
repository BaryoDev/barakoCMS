import { html, Dialog, Form, Stack, Facts, DateInput, Select, Choice, Loading, Notice, useForm, addDays, showDate } from '../../../shell/kit.mjs';
import { extendStay, shortenStay, moveRoom } from '../commands.mjs';
import { nightsText, said, stayText } from './common.mjs';
import { roomLabel, useRooms } from './room-picker.mjs';
import { Approver, noApproval, runAgreed } from './approver.mjs';
import { Change, useChange } from './bill-change.mjs';

export function DatesDialog({ store, ctx, run, data, lists, subject, onClose }) {
  const { booking } = data;
  const day = ctx.businessDate;
  const inHouse = booking.state === 'InHouse';
  const earliest = inHouse && day > booking.Arrival ? day : addDays(booking.Arrival, 1);
  const commandFor = (departure) => (departure > booking.Departure ? extendStay : shortenStay);
  const form = useForm({
    initial: { departure: subject ?? booking.Departure, ...noApproval },
    check: (v) => ({ departure: v.departure === booking.Departure && 'This is the leaving date it already has.' }),
    submit: async (v) => {
      await runAgreed({ store, ctx, run, staff: lists.staff }, commandFor(v.departure), { booking: booking.id, departure: v.departure }, v, change?.asks, { saved: said(`${booking.GuestName} now leaves on ${showDate(v.departure)}`, `${nightsText(booking.Arrival, v.departure)} in all.`) });
      onClose();
    },
  });
  const { departure } = form.values;
  const changed = departure && departure !== booking.Departure && departure >= earliest;
  const change = useChange(store, ctx, commandFor(departure), changed ? { booking: booking.id, departure } : null, data.lines, lists.staff);
  return html`<${Dialog} open title="Change the leaving date" onClose=${onClose}>
    <${Form} form=${form} submitLabel="Save the new date" onCancel=${onClose}><${Stack}>
      <${Facts} items=${[['Booked now', stayText(booking.Arrival, booking.Departure)], ['Room', booking.rooms.join(', ')]]} />
      <${DateInput} label="The guest leaves on" required buttons min=${earliest} ...${form.field('departure')}
        hint=${departure > booking.Departure ? `${nightsText(booking.Departure, departure)} more.` : departure < booking.Departure ? `${nightsText(departure, booking.Departure)} fewer. The nights not used come off the bill.` : 'To change the arrival date, cancel this booking and make a new one.'} />
      <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${change?.asks} />
      <${Change} change=${change} />
    <//><//>
  <//>`;
}

export function MoveDialog({ store, ctx, run, data, lists, onClose }) {
  const { booking } = data;
  const day = ctx.businessDate;
  const first = booking.Arrival > day ? booking.Arrival : day;
  const mine = lists.room.filter((r) => booking.rooms.includes(r.Code));
  const form = useForm({
    initial: { fromRoom: mine[0]?.id ?? '', toRoom: '', from: first, keepPrice: 'yes', ...noApproval },
    submit: async (v) => {
      const [old, next] = [v.fromRoom, v.toRoom].map((id) => lists.room.find((r) => r.id === id).Code);
      await runAgreed({ store, ctx, run, staff: lists.staff }, moveRoom, toInput(v), v, change?.asks, { saved: said(`${booking.GuestName} moved from room ${old} to room ${next}`, `From ${showDate(v.from)} until ${showDate(booking.Departure)}.`) });
      onClose();
    },
  });
  const toInput = (v) => ({ booking: booking.id, fromRoom: v.fromRoom, toRoom: v.toRoom, from: v.from, keepPrice: v.keepPrice === 'yes' });
  const v = form.values;
  const rooms = useRooms(store, v.from, booking.Departure);
  const change = useChange(store, ctx, moveRoom, v.toRoom && v.fromRoom && v.from ? toInput(v) : null, data.lines, lists.staff);
  if (first >= booking.Departure) {
    return html`<${Dialog} open title="Move to another room" onClose=${onClose}><${Notice} tone="info" title="There is no night left to move">Extend the stay first, then move the guest.<//><//>`;
  }
  return html`<${Dialog} open title="Move to another room" onClose=${onClose}>
    <${Form} form=${form} submitLabel="Move the guest" onCancel=${onClose}><${Stack}>
      ${mine.length > 1 && html`<${Select} label="Move out of room" required options=${mine.map((r) => ({ value: r.id, label: r.Code }))} ...${form.field('fromRoom')} />`}
      <${Loading} of=${rooms}>${() => {
        const free = (rooms.value ?? []).filter((r) => r.free);
        return free.length === 0 ? html`<${Notice} tone="wait" title="No other room is free for the rest of the stay">Shorten the stay or choose a later first night.<//>`
          : html`<${Select} label="Move into room" required placeholder="Choose a free room" ...${form.field('toRoom')}
            options=${free.map((r) => ({ value: r.id, label: roomLabel(r) }))} />`;
      }}<//>
      <${DateInput} label="First night in the new room" required min=${first} max=${addDays(booking.Departure, -1)} ...${form.field('from')} />
      <${Choice} label="Price of the new room" value=${v.keepPrice} onValue=${(keepPrice) => form.set({ keepPrice })} options=${[{ value: 'yes', label: 'Keep the same price' }, { value: 'no', label: 'Use its own price' }]} />
      <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${change?.asks} />
      <${Change} change=${change} />
    <//><//>
  <//>`;
}
