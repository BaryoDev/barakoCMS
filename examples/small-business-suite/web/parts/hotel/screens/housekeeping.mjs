import { html, Screen, Tabs, Loading, Button, Empty, useLoad, useState, useAction, showDate, showTime, SheetTable, Stack } from '../../../shell/kit.mjs';
import { housekeeping } from '../reports.mjs';
import { setRoomState } from '../commands.mjs';
import { ROOM_STATE, RoomTag, flat } from './common.mjs';
import { ReportPrint as PrintSheet } from './report-kit.mjs';
import { RoomStateDialog } from './room-dialogs.mjs';

const isReady = (r) => ['Clean', 'Inspected'].includes(r.state);
const grid = { display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(min(100%, 300px), 1fr))', gap: 'calc(var(--gap) * 1.5)' };
const card = { border: '1px solid var(--line)', borderRadius: 'var(--radius)', padding: 'calc(var(--gap) * 2)', display: 'flex', flexDirection: 'column', gap: 'var(--gap)', background: 'var(--raised)' };
const line = { display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 'var(--gap)' };

const use = (r) => [r.leaving && `${r.leaving} leaves today`, r.arriving && `${r.arriving} arrives today`, r.staying && r.guest && `${r.guest} is staying`, !r.staying && !r.leaving && r.guest && `${r.guest} is in the room`].filter(Boolean).join('. ') || 'Empty';
const paper = [
  { key: 'code', title: 'Room' }, { key: 'type', title: 'Type' }, { key: 'state', title: 'Condition', value: (r) => ROOM_STATE[r.state]?.label ?? r.state },
  { key: 'use', title: 'Guest today', value: use }, { key: 'note', title: 'Note' }, { key: 'remarks', title: 'Remarks', value: () => '' }, { key: 'done', title: 'Done by', value: () => '' },
];

function RoomCard({ room, mark, more, busy }) {
  return html`<li style=${card}>
    <div style=${line}><strong style=${{ fontSize: '1.6em' }}>${room.code}</strong><${RoomTag} state=${room.state} /></div>
    <div><div>${use(room)}</div><div class="hint">${[room.type, room.at && `since ${showTime(room.at)}${room.by ? ` by ${room.by}` : ''}`, room.note].filter(Boolean).join(', ')}</div></div>
    <div style=${line}>
      ${isReady(room) ? html`<span class="hint">Nothing to do</span>` : html`<${Button} big icon="check" busy=${busy} onClick=${() => mark(room)} style=${{ flex: 1 }} aria-label=${`Mark room ${room.code} clean`}>Mark clean<//>`}
      <${Button} quiet onClick=${() => more(room)} aria-label=${`Other conditions for room ${room.code}`}>Other<//>
    </div>
  </li>`;
}

/** Who marked a room and when, next to who is in it. */
async function readRooms(store, day, ctx) {
  const [report, states, staff] = await Promise.all([housekeeping(store, { date: day }, ctx), store.list('roomState'), store.list('staff')]);
  const latest = new Map();
  for (const s of states.map(flat)) if (!(latest.get(s.Room)?.At > s.At)) latest.set(s.Room, s);
  const names = new Map(staff.map((s) => [s.id, s.data.Name]));
  return { ...report, rows: report.rows.map((r) => ({ ...r, at: latest.get(r.id)?.At, by: names.get(latest.get(r.id)?.Staff) })) };
}

export function Housekeeping({ store, ctx, run }) {
  const day = ctx.businessDate;
  const read = useLoad(() => readRooms(store, day, ctx), [store, day]);
  const [printing, setPrinting] = useState(false);
  const [tab, setTab] = useState('todo');
  const [room, setRoom] = useState(null);
  const [saving, setSaving] = useState(null);
  const act = useAction();
  const mark = (r) => act.go(async () => {
    setSaving(r.id);
    try {
      await run(setRoomState, { room: r.id, state: 'Clean' }, { saved: { title: `Room ${r.code} is marked clean`, undo: () => run(setRoomState, { room: r.id, state: r.state, note: r.note }, { saved: `Room ${r.code} is as it was` }) } });
    } finally { setSaving(null); }
  });
  return html`<${Screen} title="Housekeeping" sub="Tap once when a room is clean." more=${html`<${Button} icon="print" disabled=${!read.value} onClick=${() => setPrinting(true)}>Print the list<//>`}>
    <${Loading} of=${read}>${() => {
      const { rows } = read.value;
      const lists = { todo: rows.filter((r) => !isReady(r)), ready: rows.filter(isReady), all: rows };
      return html`<${Tabs} label="Rooms" value=${tab} onValue=${setTab} tabs=${[
        { id: 'todo', title: 'To clean', count: lists.todo.length }, { id: 'ready', title: 'Ready', count: lists.ready.length }, { id: 'all', title: 'All', count: rows.length }]}>
        ${lists[tab].length === 0 ? html`<${Empty} icon="check" title=${tab === 'todo' ? 'Every room is clean' : 'No rooms here'} body=${tab === 'todo' ? 'A room shows here again when its guest checks out.' : ''} />`
          : html`<ul style=${{ ...grid, listStyle: 'none', margin: 0, padding: 0 }}>${lists[tab].map((r) => html`<${RoomCard} key=${r.id} room=${r} mark=${mark} more=${setRoom} busy=${saving === r.id} />`)}</ul>`}
      <//>`;
    }}<//>
    ${printing && html`<${PrintSheet} name="housekeeping-list" store=${store} ctx=${ctx} title="Housekeeping list" onClose=${() => setPrinting(false)}>${() => html`<${Stack}><p>${showDate(day)}</p><${SheetTable} columns=${paper} rows=${read.value.rows} totals=${false} /><//>`}<//>`}
    <${RoomStateDialog} key=${room?.id} room=${room} run=${run} onClose=${() => setRoom(null)} />
  <//>`;
}
