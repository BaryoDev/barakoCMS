import { html, Screen, Tabs, Loading, Button, Empty, useLoad, useKept, useState, useAction, showDate, showTime, SheetTable, Stack, StatusTag } from '../../../shell/kit.mjs';
import { housekeeping } from '../reports.mjs';
import { setRoomState } from '../commands.mjs';
import { ROOM_STATE, RoomTag, flat, needsWork, plural } from './common.mjs';
import { ReportPrint as PrintSheet } from './report-kit.mjs';
import { RoomStateDialog } from './room-dialogs.mjs';

const isReady = (r) => !needsWork(r);
// The room itself is still in order, so its condition is not changed by a guest who sleeps there.
const onlyDaily = (r) => r.stayClean && ['Clean', 'Inspected'].includes(r.state);
const condition = (r) => (onlyDaily(r) ? 'Guest stays on' : ROOM_STATE[r.state]?.label ?? r.state);
const listsOf = (rows) => ({ todo: rows.filter((r) => !isReady(r)), ready: rows.filter(isReady), all: rows });
const ON_PAPER = { todo: 'Rooms to clean', ready: 'Rooms that are ready', all: 'All rooms' };
const ON_BUTTON = { todo: 'rooms to clean', ready: 'ready rooms', all: 'all rooms' };
const grid = { display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(min(100%, 300px), 1fr))', gap: 'calc(var(--gap) * 1.5)' };
const card = { border: '1px solid var(--line)', borderRadius: 'var(--radius)', padding: 'calc(var(--gap) * 2)', display: 'flex', flexDirection: 'column', gap: 'var(--gap)', background: 'var(--raised)' };
const line = { display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 'var(--gap)' };

const use = (r) => [r.leaving && `${r.leaving} leaves today`, r.arriving && `${r.arriving} arrives today`, r.staying && r.guest && `${r.guest} is staying`, !r.staying && !r.leaving && r.guest && `${r.guest} is in the room`].filter(Boolean).join('. ') || 'Empty';
const paper = [
  { key: 'code', title: 'Room' }, { key: 'type', title: 'Type' }, { key: 'state', title: 'Condition', value: condition },
  { key: 'use', title: 'Guest today', value: use }, { key: 'note', title: 'Note' }, { key: 'remarks', title: 'Remarks', value: () => '' }, { key: 'done', title: 'Done by', value: () => '' },
];

function RoomCard({ room, mark, more, busy }) {
  return html`<li style=${card}>
    <div style=${line}><strong style=${{ fontSize: '1.6em' }}>${room.code}</strong>${onlyDaily(room) ? html`<${StatusTag} tone="wait">Guest stays on<//>` : html`<${RoomTag} state=${room.state} />`}</div>
    <div><div>${use(room)}</div><div class="hint">${[room.type, room.at && `${onlyDaily(room) ? 'last clean' : 'since'} ${showTime(room.at)}${room.by ? ` by ${room.by}` : ''}`, room.note].filter(Boolean).join(', ')}</div></div>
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
  const [tab, setTab] = useKept('tab', 'todo');
  const [room, setRoom] = useState(null);
  const [saving, setSaving] = useState(null);
  const act = useAction();
  const mark = (r) => act.go(async () => {
    setSaving(r.id);
    try {
      await run(setRoomState, { room: r.id, state: 'Clean' }, { saved: { title: `Room ${r.code} is marked clean`, undo: onlyDaily(r) ? undefined : () => run(setRoomState, { room: r.id, state: r.state, note: r.note }, { saved: `Room ${r.code} is as it was` }) } });
    } finally { setSaving(null); }
  });
  const lists = listsOf(read.value?.rows ?? []);
  const printed = lists[tab];
  return html`<${Screen} title="Housekeeping" sub="Tap once when a room is clean." more=${html`<${Button} icon="print" disabled=${printed.length === 0} onClick=${() => setPrinting(true)}>Print ${ON_BUTTON[tab]}<//>`}>
    <${Loading} of=${read}>${() => html`<${Tabs} label="Rooms" value=${tab} onValue=${setTab} tabs=${[
        { id: 'todo', title: 'To clean', count: lists.todo.length }, { id: 'ready', title: 'Ready', count: lists.ready.length }, { id: 'all', title: 'All', count: lists.all.length }]}>
        ${lists[tab].length === 0 ? html`<${Empty} icon="check" title=${tab === 'todo' ? 'Every room is clean' : 'No rooms here'} body=${tab === 'todo' ? 'A room shows here again when its guest checks out, or has slept another night.' : ''} />`
          : html`<ul style=${{ ...grid, listStyle: 'none', margin: 0, padding: 0 }}>${lists[tab].map((r) => html`<${RoomCard} key=${r.id} room=${r} mark=${mark} more=${setRoom} busy=${saving === r.id} />`)}</ul>`}
      <//>`}<//>
    ${printing && html`<${PrintSheet} name="housekeeping-list" store=${store} ctx=${ctx} title="Housekeeping list" onClose=${() => setPrinting(false)}>${() => html`<${Stack}><p>${showDate(day)}. ${ON_PAPER[tab]}: ${plural(printed.length, 'room')}.</p><${SheetTable} columns=${paper} rows=${printed} totals=${false} /><//>`}<//>`}
    <${RoomStateDialog} key=${room?.id} room=${room} run=${run} onClose=${() => setRoom(null)} />
  <//>`;
}
