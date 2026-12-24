import { html, Dialog, Form, Stack, Select, DateRange, TextInput, Choice, useForm, addDays } from '../../../shell/kit.mjs';
import { blockRoom, setRoomState } from '../commands.mjs';
import { ROOM_STATE, options, stayText } from './common.mjs';

export function CloseRoomDialog({ open, ...props }) {
  return open ? html`<${CloseRoom} ...${props} />` : null;
}

function CloseRoom({ rooms, room = '', from, to, today, run, onClose }) {
  const form = useForm({
    initial: { room, dates: { from: from ?? today, to: to ?? addDays(today, 1) }, note: '' },
    submit: async (v) => {
      const code = rooms.find((r) => r.id === v.room)?.code ?? '';
      await run(blockRoom, { room: v.room, from: v.dates.from, to: v.dates.to, note: v.note.trim() }, { saved: { title: `Room ${code} is closed`, detail: `${stayText(v.dates.from, v.dates.to)}. Open it again from the room calendar.` } });
      onClose();
    },
  });
  return html`<${Dialog} open title="Close a room" onClose=${onClose}>
    <${Form} form=${form} submitLabel="Close the room" onCancel=${onClose}><${Stack}>
      <${Select} label="Room" required options=${rooms.map((r) => ({ value: r.id, label: `${r.code}, ${r.type}` }))} ...${form.field('room')} />
      <${DateRange} nights label="Nights it is closed" min=${today} required ...${form.field('dates')} />
      <${TextInput} label="Reason" required placeholder="Aircon repair" ...${form.field('note')} />
    <//><//>
  <//>`;
}

export function RoomStateDialog({ room, run, onClose }) {
  return room ? html`<${RoomState} ...${{ room, run, onClose }} />` : null;
}

function RoomState({ room, run, onClose }) {
  const form = useForm({
    initial: { state: room.state ?? 'Dirty', note: '' },
    submit: async (v) => {
      await run(setRoomState, { room: room.id, state: v.state, note: v.note.trim() }, { saved: `Room ${room.code}: ${ROOM_STATE[v.state].label.toLowerCase()}` });
      onClose();
    },
  });
  return html`<${Dialog} open title=${`Room ${room.code}`} size="small" onClose=${onClose}>
    <${Form} form=${form} submitLabel="Save" onCancel=${onClose}><${Stack}>
      <${Choice} label="Condition" required options=${options(Object.fromEntries(Object.entries(ROOM_STATE).map(([k, s]) => [k, s.label])))} ...${form.field('state')} />
      <${TextInput} label="Note" placeholder="Broken lamp" ...${form.field('note')} />
    <//><//>
  <//>`;
}
