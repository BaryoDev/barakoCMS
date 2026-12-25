import { html, Dialog, Form, Stack, Facts, DateInput, DateRange, Select, Choice, Checkbox, TextInput, useForm, addDays, daysBetween, showDate, isDay } from '../../../shell/kit.mjs';
import { extendStay, moveStay, shortenStay } from '../commands.mjs';
import { dayText, nightsText, plural, said, stayText } from './common.mjs';
import { Approver, noApproval, runAgreed } from './approver.mjs';
import { Change, useChange } from './bill-change.mjs';
import { Moves } from './bill-moves.mjs';

/** Each room of the booking with its own first day and the day it is left. */
export function roomSpans(nights, rooms) {
  const spans = new Map();
  for (const n of [...nights].sort((a, b) => (a.Night < b.Night ? -1 : 1))) {
    const span = spans.get(n.Room) ?? { id: n.Room, code: rooms.find((r) => r.id === n.Room)?.Code ?? '', from: n.Night, isHall: Boolean(n.isDay) };
    spans.set(n.Room, { ...span, to: addDays(n.Night, 1) });
  }
  return [...spans.values()].sort((a, b) => a.code.localeCompare(b.code, 'en', { numeric: true }));
}
const areSame = (rooms) => rooms.every((r) => r.from === rooms[0].from && r.to === rooms[0].to);
const codes = (rooms) => `Room ${rooms.map((r) => r.code).join(', ')}`;

export const DatesDialog = (props) => (props.data.booking.state === 'Reserved' ? html`<${MoveStay} ...${props} />` : html`<${LeavingDate} ...${props} />`);

const nightsBecome = (was, now) => `${plural(was, 'night')} ${was === 1 ? 'becomes' : 'become'} ${now}.`;

/** Before the booked day both dates can change, for the whole booking or for one room. subject is today when the guest is at the desk early: the leaving date then stays as booked. */
function MoveStay({ store, ctx, run, data, lists, subject, onClose }) {
  const { booking } = data;
  const day = ctx.businessDate;
  const rooms = roomSpans(data.nights, lists.room);
  const spanOf = (id) => rooms.find((r) => r.id === id) ?? { from: booking.Arrival, to: booking.Departure };
  const datesOf = (room) => ({ dates: { from: subject ?? spanOf(room).from, to: spanOf(room).to }, leaveByHand: Boolean(subject) });
  const toInput = (v) => ({ booking: booking.id, arrival: v.dates.from, departure: v.dates.to, ...(v.room !== 'all' && { room: v.room }), [v.price === 'list' ? 'listPrice' : 'keepPrice']: true, ...(v.reason.trim() && { reason: v.reason.trim() }) });
  const isNew = (v) => v.dates.from !== spanOf(v.room).from || v.dates.to !== spanOf(v.room).to;
  const form = useForm({
    initial: { room: 'all', ...datesOf('all'), price: 'old', reason: '', ...noApproval },
    check: (v) => ({ dates: v.dates.from < day ? `${showDate(v.dates.from)} is over. Choose today or a later day.` : !isNew(v) && 'These are the dates it already has.' }),
    submit: async (v) => {
      try {
        await runAgreed({ store, ctx, run, staff: lists.staff }, moveStay, toInput(v), v, change?.asks, { saved: said(`${v.room !== 'all' ? `Room ${spanOf(v.room).code} of ${booking.GuestName}` : booking.GuestName}: new dates saved`, `${stayText(v.dates.from, v.dates.to)}.`) });
      } catch (error) { throw Object.assign(error, ['arrival', 'departure'].includes(error.field) && { field: 'dates' }); }
      onClose();
    },
  });
  const v = form.values;
  // The number of nights stays as it is booked until the leaving date itself is changed.
  const setDates = (dates) => {
    if (dates.from === v.dates.from) return form.set({ dates, leaveByHand: true });
    const { from, to } = spanOf(v.room);
    return form.set({ dates: v.leaveByHand || !isDay(dates.from) ? dates : { from: dates.from, to: addDays(dates.from, daysBetween(from, to)) } });
  };
  const ready = isDay(v.dates.from) && v.dates.from < v.dates.to && v.dates.from >= day && isNew(v);
  const nights = { was: daysBetween(spanOf(v.room).from, spanOf(v.room).to), now: ready ? daysBetween(v.dates.from, v.dates.to) : 0 };
  const change = useChange(store, ctx, moveStay, ready ? { ...toInput(v), reason: v.reason.trim() || 'Preview' } : null, data.lines, lists.staff);
  return html`<${Dialog} open title="Change the dates" onClose=${onClose}>
    <${Form} form=${form} submitLabel="Save the new dates" onCancel=${onClose}><${Stack}>
      <${Facts} items=${[['Booked now', stayText(booking.Arrival, booking.Departure)], ...(areSame(rooms) ? [['Room', booking.rooms.join(', ')]] : rooms.map((r) => [`Room ${r.code}`, stayText(r.from, r.to)]))]} />
      ${rooms.length > 1 && html`<${Select} label="Which rooms?" required ...${form.field('room')} onValue=${(room) => form.set({ room, ...datesOf(room) })}
        options=${[{ value: 'all', label: `All ${rooms.length} rooms together` }, ...rooms.map((r) => ({ value: r.id, label: `Only room ${r.code}` }))]} />`}
      <${DateRange} nights label="New dates" required min=${day} ...${form.field('dates')} onValue=${setDates} />
      ${ready && nights.now !== nights.was && html`<p role="status"><strong>${nightsBecome(nights.was, nights.now)}</strong></p>`}
      <${Choice} label="Price of the nights" hint="Discounts and extra beds stay with their night. A night that is added has the price of the list."
        options=${[{ value: 'old', label: 'Same as before' }, { value: 'list', label: 'From the price list' }]} ...${form.field('price')} />
      ${change?.asks && html`<${TextInput} label="Why?" ...${form.field('reason')} />`}
      <${Moves} rows=${change?.result?.rows} />
      <${Change} change=${change} />
      <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${Boolean(change?.asks)} />
    <//><//>
  <//>`;
}

/** Longer or shorter: the rooms chosen all end on the new day, whichever day they end on now. */
function LeavingDate({ store, ctx, run, data, lists, subject, onClose }) {
  const { booking } = data;
  const day = ctx.businessDate;
  const guestRooms = roomSpans(data.nights, lists.room).filter((r) => !r.isHall && (r.to >= day || r.to === booking.Departure));
  const several = guestRooms.length > 1;
  const earliest = day > booking.Arrival ? day : addDays(booking.Arrival, 1);
  const chosen = (v) => (several && v.which === 'some' ? guestRooms.filter((r) => v.rooms.includes(r.id)) : guestRooms);
  const ends = (v) => (guestRooms.length ? chosen(v).map((r) => r.to) : [booking.Departure]);
  const isLonger = (v) => ends(v).some((to) => to < v.departure);
  const isShorter = (v) => ends(v).some((to) => to > v.departure);
  const commandFor = (v) => (isLonger(v) ? extendStay : shortenStay);
  const toInput = (v) => ({ booking: booking.id, departure: v.departure, ...(several && { rooms: chosen(v).map((r) => r.id) }) });
  const form = useForm({
    initial: { departure: subject ?? booking.Departure, which: 'all', rooms: [], ...noApproval },
    check: (v) => ({
      rooms: several && chosen(v).length === 0 && 'Tick at least one room.',
      departure: isLonger(v) && isShorter(v) ? 'Some of these rooms would stay longer and others shorter. Change them one after the other.'
        : chosen(v).length > 0 && !isLonger(v) && !isShorter(v) && 'This is the leaving date it already has.',
    }),
    submit: async (v) => {
      await runAgreed({ store, ctx, run, staff: lists.staff }, commandFor(v), toInput(v), v, change?.asks, { saved: said(`${booking.GuestName} now leaves on ${showDate(v.departure)}`, `${guestRooms.length ? codes(chosen(v)) : ''}${several ? '' : `, ${nightsText(booking.Arrival, v.departure)} in all`}.`) });
      onClose();
    },
  });
  const v = form.values;
  const ready = isDay(v.departure) && v.departure >= earliest && isLonger(v) !== isShorter(v);
  const change = useChange(store, ctx, commandFor(v), ready ? toInput(v) : null, data.lines, lists.staff);
  const tick = (id, on) => form.set({ rooms: on ? [...v.rooms, id] : v.rooms.filter((one) => one !== id) });
  const difference = () => {
    const [from] = ends(v);
    if (!ready || !ends(v).every((to) => to === from)) return isShorter(v) && ready ? 'The nights not used come off the bill.' : undefined;
    return isLonger(v) ? `${nightsText(from, v.departure)} more.` : `${nightsText(v.departure, from)} fewer. The nights not used come off the bill.`;
  };
  return html`<${Dialog} open title="Change the leaving date" onClose=${onClose}>
    <${Form} form=${form} submitLabel="Save the new date" onCancel=${onClose}><${Stack}>
      <${Facts} items=${[['Booked now', stayText(booking.Arrival, booking.Departure)], !several && ['Room', booking.rooms.join(', ')]].filter(Boolean)} />
      ${several && html`<${Choice} label="Which rooms?" ...${form.field('which')} options=${[{ value: 'all', label: `All ${plural(guestRooms.length, 'room')}: ${guestRooms.map((r) => r.code).join(', ')}` }, { value: 'some', label: 'Only some' }]} />
        ${v.which === 'some' ? html`<div role="group" aria-label="Rooms"><${Stack} tight>${guestRooms.map((r) => html`<${Checkbox} key=${r.id} name="rooms" label=${`Room ${r.code}, now until ${dayText(r.to)}`} value=${v.rooms.includes(r.id)} onValue=${(on) => tick(r.id, on)} />`)}<//>${form.errors.rooms && html`<p class="error">${form.errors.rooms}</p>`}</div>`
          : guestRooms.some((r) => r.to !== guestRooms[0].to) && html`<p class="hint">Now: ${guestRooms.map((r) => `room ${r.code} until ${dayText(r.to)}`).join(', ')}.</p>`}`}
      <${DateInput} label=${several ? 'They leave on' : 'The guest leaves on'} required buttons min=${earliest} ...${form.field('departure')} hint=${difference()} />
      <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${Boolean(change?.asks)} />
      <${Change} change=${change} />
    <//><//>
  <//>`;
}
