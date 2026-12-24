import { html, Dialog, Form, Stack, Facts, DateInput, Select, Choice, Panel, Loading, Notice, useForm, useEffect, useState, addDays, money, sum, showDate } from '../../../shell/kit.mjs';
import { extendStay, shortenStay, moveRoom } from '../commands.mjs';
import { ROOM_STATE, nightsText, said, stayText } from './common.mjs';
import { useRooms } from './room-picker.mjs';
import { priceOf } from './price.mjs';
import { Sums } from './sums.mjs';

/** What a change does to the bill, worked out by the command itself without saving. */
function useChange(store, ctx, command, input, lines) {
  const [state, setState] = useState(null);
  const key = input ? JSON.stringify(input) : '';
  useEffect(() => {
    if (!key) { setState(null); return undefined; }
    let on = true;
    const timer = setTimeout(async () => {
      let next;
      try {
        const made = await priceOf(store, command, input, ctx);
        const { steps } = await command(store, input, ctx);
        const gone = new Set(steps.filter((s) => s.op === 'transition').map((s) => s.id));
        const now = sum(lines.map((l) => l.LineTotal));
        next = { now, next: sum(lines.filter((l) => !gone.has(l.id)).map((l) => l.LineTotal)).add(sum(made.map((l) => l.LineTotal))) };
      } catch (error) { next = { error: error.message }; }
      if (on) setState(next);
    }, 200);
    return () => { on = false; clearTimeout(timer); };
  }, [key]);
  return state;
}

const Change = ({ change }) => (!change ? null : change.error ? html`<${Notice} tone="wait" title="This cannot be done yet">${change.error}<//>`
  : html`<${Panel} title="The bill"><${Sums} rows=${[['Charges now', change.now], ['Difference', change.next.sub(change.now), 'note'], ['Charges after', change.next, 'total']]} /><//>`);

export function DatesDialog({ store, ctx, run, data, subject, onClose }) {
  const { booking } = data;
  const day = ctx.businessDate;
  const inHouse = booking.state === 'InHouse';
  const earliest = inHouse && day > booking.Arrival ? day : addDays(booking.Arrival, 1);
  const commandFor = (departure) => (departure > booking.Departure ? extendStay : shortenStay);
  const form = useForm({
    initial: { departure: subject ?? booking.Departure },
    check: (v) => ({ departure: v.departure === booking.Departure && 'This is the leaving date it already has.' }),
    submit: async (v) => {
      await run(commandFor(v.departure), { booking: booking.id, departure: v.departure }, { saved: said(`${booking.GuestName} now leaves on ${showDate(v.departure)}`, `${nightsText(booking.Arrival, v.departure)} in all.`) });
      onClose();
    },
  });
  const { departure } = form.values;
  const changed = departure && departure !== booking.Departure && departure >= earliest;
  const change = useChange(store, ctx, commandFor(departure), changed ? { booking: booking.id, departure } : null, data.lines);
  return html`<${Dialog} open title="Change the leaving date" onClose=${onClose}>
    <${Form} form=${form} submitLabel="Save the new date" onCancel=${onClose}><${Stack}>
      <${Facts} items=${[['Booked now', stayText(booking.Arrival, booking.Departure)], ['Room', booking.rooms.join(', ')]]} />
      <${DateInput} label="The guest leaves on" required buttons min=${earliest} ...${form.field('departure')}
        hint=${departure > booking.Departure ? `${nightsText(booking.Departure, departure)} more.` : departure < booking.Departure ? `${nightsText(departure, booking.Departure)} fewer. The nights not used come off the bill.` : 'To change the arrival date, cancel this booking and make a new one.'} />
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
    initial: { fromRoom: mine[0]?.id ?? '', toRoom: '', from: first, keepPrice: 'yes' },
    submit: async (v) => {
      const [old, next] = [v.fromRoom, v.toRoom].map((id) => lists.room.find((r) => r.id === id).Code);
      await run(moveRoom, toInput(v), { saved: said(`${booking.GuestName} moved from room ${old} to room ${next}`, `From ${showDate(v.from)} until ${showDate(booking.Departure)}.`) });
      onClose();
    },
  });
  const toInput = (v) => ({ booking: booking.id, fromRoom: v.fromRoom, toRoom: v.toRoom, from: v.from, keepPrice: v.keepPrice === 'yes' });
  const v = form.values;
  const rooms = useRooms(store, v.from, booking.Departure);
  const change = useChange(store, ctx, moveRoom, v.toRoom && v.fromRoom && v.from ? toInput(v) : null, data.lines);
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
            options=${free.map((r) => ({ value: r.id, label: [r.Code, r.type?.Name, r.rates[0] && money(r.rates[0].RoomOnly), ROOM_STATE[r.condition]?.tone !== 'good' && ROOM_STATE[r.condition]?.label].filter(Boolean).join(', ') }))} />`;
      }}<//>
      <${DateInput} label="First night in the new room" required min=${first} max=${addDays(booking.Departure, -1)} ...${form.field('from')} />
      <${Choice} label="Price of the new room" value=${v.keepPrice} onValue=${(keepPrice) => form.set({ keepPrice })} options=${[{ value: 'yes', label: 'Keep the same price' }, { value: 'no', label: 'Use its own price' }]} />
      <${Change} change=${change} />
    <//><//>
  <//>`;
}
