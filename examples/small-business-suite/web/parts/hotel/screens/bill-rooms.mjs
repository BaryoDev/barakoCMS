import { html, Dialog, Form, Stack, Button, DateRange, Select, Choice, Checkbox, TextInput, Notice, Loading, useForm, addDays } from '../../../shell/kit.mjs';
import { addRoom, removeRoom } from '../commands.mjs';
import { dayText, plural, said, stayText, billOf } from './common.mjs';
import { Change, useChange } from './bill-change.mjs';
import { PickedRoom, pickOf, roomLabel, toRoom, useRooms } from './room-picker.mjs';
import { AgreedBox, Approver, noApproval, runAgreed } from './approver.mjs';
import { belowList } from './own-price.mjs';

/** One place for everything about the rooms of a booking, so that the bill itself keeps few buttons. */
export function RoomsMenu({ data, open, onClose }) {
  const several = data.booking.rooms.length > 1 || data.booking.nights > 1;
  const go = (name) => () => open(name);
  return html`<${Dialog} open title="Rooms and nights" size="small" onClose=${onClose}><${Stack} tight>
    <${Button} big icon="plus" onClick=${go('addRoom')}>Add another room<//>
    ${several && html`<${Button} big onClick=${go('removeRoom')}>Take a room or a day off<//>`}
    <${Button} big onClick=${go('move')}>Move to another room<//>
    <${Button} big onClick=${go('nightPrice')}>Change the price of a night<//>
    <${Button} big onClick=${go('nightBreakfast')}>Breakfast, extra beds<//>
    <${Button} big icon="calendar" onClick=${go('dates')}>${data.booking.state === 'Reserved' ? 'Change the dates' : 'Change the leaving date'}<//>
  <//><//>`;
}

export function AddRoomDialog({ store, ctx, run, data, lists, subject, onClose }) {
  const { booking } = data;
  const first = booking.Arrival > ctx.businessDate ? booking.Arrival : ctx.businessDate;
  const last = booking.Departure > first ? booking.Departure : addDays(first, 1);
  const form = useForm({
    initial: { dates: subject ? { from: subject.from, to: subject.to } : { from: first, to: last }, pick: subject ? pickOf({ id: subject.room, rates: [] }) : null, eventName: booking.EventName ?? '', reason: '', ...noApproval },
    check: (v) => ({ dates: !(v.dates.from < v.dates.to) && 'Choose both dates.', room: !v.pick && 'Choose a room.' }),
    submit: async (v) => {
      await runAgreed({ store, ctx, run, staff: lists.staff }, addRoom, toInput(v), v, belowList(v.pick, room) || change?.asks, { saved: said(`Room ${codeOf(v.pick.room)} added to ${billOf(booking)}`, `${stayText(v.dates.from, v.dates.to)}.`) });
      onClose();
    },
  });
  const v = form.values;
  const rooms = useRooms(store, v.dates.from, v.dates.to);
  const codeOf = (id) => lists.room.find((r) => r.id === id).Code;
  const toInput = (x, draft) => ({ booking: booking.id, ...toRoom(x.pick), from: x.dates.from, to: x.dates.to, ...(isHall() && x.eventName.trim() && { eventName: x.eventName.trim() }), reason: x.reason.trim() || (draft ? 'Preview' : '') });
  const free = (rooms.value ?? []).filter((r) => r.free && r.rates[0]);
  const room = free.find((r) => r.id === v.pick?.room);
  const isHall = () => room?.type?.Use === 'Function';
  const change = useChange(store, ctx, addRoom, room ? toInput(v, true) : null, data.lines, lists.staff);
  return html`<${Dialog} open size="large" title="Add another room" onClose=${onClose}><${Form} form=${form} submitLabel="Add the room" onCancel=${onClose}><${Stack}>
    <${DateRange} nights label="For these days" ...${form.field('dates')} />
    <${Loading} of=${rooms}>${() => (free.length === 0 ? html`<${Notice} tone="wait" title="No room is free on all of these days">Try fewer days.<//>`
      : html`<${Select} label="Room" name="room" required placeholder="Choose a free room" value=${v.pick?.room ?? ''} error=${form.errors.room} options=${free.map((r) => ({ value: r.id, label: roomLabel(r) }))} onValue=${(id) => form.set({ pick: id ? pickOf(free.find((r) => r.id === id)) : null })} />`)}<//>
    ${isHall() && html`<${TextInput} label="Name of the event" placeholder="Family reunion" ...${form.field('eventName')} />`}
    ${room && html`<${PickedRoom} room=${room} pick=${v.pick} onValue=${(pick) => form.set({ pick })} /><${AgreedBox} ...${{ store, ctx, form, staff: lists.staff }} when=${belowList(v.pick, room) || change?.asks} reasonLabel="Why is the price lower?" />`}
    <${Change} change=${change} />
  <//><//><//>`;
}

export function RemoveRoomDialog({ store, ctx, run, data, lists, onClose }) {
  const { booking } = data;
  const nights = data.nights.filter((n) => n.Night >= ctx.businessDate);
  const mine = lists.room.filter((r) => nights.some((n) => n.Room === r.id));
  const form = useForm({
    initial: { room: mine.length === 1 ? mine[0].id : '', which: 'all', nights: [], reason: '', ...noApproval },
    check: (v) => ({ which: v.which === 'some' && v.nights.length === 0 && 'Tick at least one day.' }),
    submit: async (v) => {
      await runAgreed({ store, ctx, run, staff: lists.staff }, removeRoom, toInput(v), v, change?.asks, { saved: said(`Room ${mine.find((r) => r.id === v.room).Code} taken off ${billOf(booking)}`, v.which === 'all' ? 'All its days to come are free again.' : `${plural(v.nights.length, 'day')} free again.`) });
      onClose();
    },
  });
  const v = form.values;
  const toInput = (x, draft) => ({ booking: booking.id, room: x.room, reason: x.reason.trim() || (draft ? 'Preview' : ''), ...(x.which === 'some' ? { nights: x.nights } : {}) });
  const change = useChange(store, ctx, removeRoom, v.room && (v.which === 'all' || v.nights.length) ? toInput(v, true) : null, data.lines, lists.staff);
  if (mine.length === 0) return html`<${Dialog} open title="Take a room off" onClose=${onClose}><${Notice} tone="info" title="No day is left to take off">The days before today stay on the bill.<//><//>`;
  return html`<${Dialog} open title="Take a room or a day off" onClose=${onClose}><${Form} form=${form} submitLabel="Take it off" onCancel=${onClose}><${Stack}>
    <${Select} label="Room" required options=${mine.map((r) => ({ value: r.id, label: r.Code }))} ...${form.field('room')} onValue=${(room) => form.set({ room, nights: [] })} />
    <${NightChoice} form=${form} nights=${nights.filter((n) => n.Room === v.room)} />
    <${TextInput} label="Why?" required ...${form.field('reason')} />
    <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${Boolean(change?.asks)} />
    <${Change} change=${change} />
  <//><//><//>`;
}

/** All the nights still to come, or only the ticked ones. */
export function NightChoice({ form, nights }) {
  const v = form.values;
  const tick = (day, on) => form.set({ nights: on ? [...v.nights, day] : v.nights.filter((d) => d !== day) });
  if (nights.length < 2) return null;
  return html`<${Stack} tight><${Choice} label="Which nights?" ...${form.field('which')} options=${[{ value: 'all', label: `All ${nights.length} still to come` }, { value: 'some', label: 'Only some' }]} />
    ${v.which === 'some' && html`<div style=${{ display: 'flex', flexWrap: 'wrap', gap: 'calc(var(--gap) * 2)' }}>${nights.map((n) => html`<${Checkbox} key=${n.id} label=${dayText(n.Night)} value=${v.nights.includes(n.Night)} onValue=${(on) => tick(n.Night, on)} />`)}</div>`}<//>`;
}
