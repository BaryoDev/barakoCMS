import { html, Screen, Tabs, Loading, Button, Empty, useLoad, useKept, useState, useAction, showDate, showTime, SheetTable, Stack, StatusTag } from '../../../shell/kit.mjs';
import { housekeeping } from '../reports.mjs';
import { setRoomState } from '../commands.mjs';
import { ROOM_STATE, RoomTag, isOut, needsWork, plural } from './common.mjs';
import { ReportPrint as PrintSheet } from './report-kit.mjs';
import { RoomStateDialog } from './room-dialogs.mjs';

const isReady = (r) => !needsWork(r) && !isOut(r);
// The room itself is still in order, so its condition is not changed by a guest who sleeps there.
const onlyDaily = (r) => r.stayClean && ['Clean', 'Inspected'].includes(r.state);
const condition = (r) => (onlyDaily(r) ? 'Guest stays on' : ROOM_STATE[r.state]?.label ?? r.state);
const listsOf = (rows) => ({ todo: rows.filter(needsWork), ready: rows.filter(isReady), out: rows.filter(isOut), all: rows });
const ON_PAPER = { todo: 'Rooms to clean', ready: 'Rooms that are ready', out: 'Out of order', all: 'All rooms' };
const ON_BUTTON = { todo: 'rooms to clean', ready: 'ready rooms', out: 'rooms out of order', all: 'all rooms' };
const grid = { display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(min(100%, 300px), 1fr))', gap: 'calc(var(--gap) * 1.5)' };
const card = { border: '1px solid var(--line)', borderRadius: 'var(--radius)', padding: 'calc(var(--gap) * 2)', display: 'flex', flexDirection: 'column', gap: 'var(--gap)', background: 'var(--raised)' };
const line = { display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 'var(--gap)' };

const use = (r) => [r.leaving && `${r.leaving} leaves today`, r.arriving && `${r.arriving} arrives today`, r.staying && r.guest && `${r.guest} is staying`, !r.staying && !r.leaving && r.guest && `${r.guest} is in the room`].filter(Boolean).join('. ') || 'Empty';
const toWrite = (title, width) => html`<span style=${{ display: 'inline-block', width }}>${title}</span>`;
const paper = [
  { key: 'code', title: 'Room' }, { key: 'type', title: 'Type' }, { key: 'state', title: 'Condition', value: condition },
  { key: 'use', title: 'Guest today', value: use }, { key: 'note', title: 'Note' }, { key: 'remarks', title: toWrite('Remarks', '52mm'), value: () => '' }, { key: 'done', title: toWrite('Done by', '22mm'), value: () => '' },
];
const outOfOrder = [{ key: 'code', title: 'Room' }, { key: 'type', title: 'Type' }, { key: 'note', title: 'Why' }, { key: 'since', title: 'Since', type: 'datetime' }, { key: 'use', title: 'Guest today', value: use }];

function RoomCard({ room, mark, more, busy }) {
  return html`<li style=${card}>
    <div style=${line}><strong style=${{ fontSize: '1.6em' }}>${room.code}</strong>${onlyDaily(room) ? html`<${StatusTag} tone="wait">Guest stays on<//>` : html`<${RoomTag} state=${room.state} />`}</div>
    <div><div>${use(room)}</div><div class="hint">${[room.type, room.since && `${onlyDaily(room) ? 'last clean' : 'since'} ${showTime(room.since)}${room.by ? ` by ${room.by}` : ''}`, room.note].filter(Boolean).join(', ')}</div></div>
    <div style=${line}>
      ${isReady(room) ? html`<span class="hint">Nothing to do</span>` : html`<${Button} big icon="check" busy=${busy} onClick=${() => mark(room)} style=${{ flex: 1 }} aria-label=${`Mark room ${room.code} clean`}>Mark clean<//>`}
      <${Button} quiet onClick=${() => more(room)} aria-label=${`Other conditions for room ${room.code}`}>Other<//>
    </div>
  </li>`;
}

export function Housekeeping({ store, ctx, run }) {
  const day = ctx.businessDate;
  const read = useLoad(() => housekeeping(store, { date: day }, ctx), [store, day]);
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
        { id: 'todo', title: 'To clean', count: lists.todo.length }, { id: 'ready', title: 'Ready', count: lists.ready.length }, { id: 'out', title: 'Out of order', count: lists.out.length }, { id: 'all', title: 'All', count: lists.all.length }]}>
        ${lists[tab].length === 0 ? html`<${Empty} icon="check" title=${tab === 'todo' ? 'Every room is clean' : 'No rooms here'} body=${tab === 'todo' ? 'A room shows here again when its guest checks out, or has slept another night.' : ''} />`
          : html`<ul style=${{ ...grid, listStyle: 'none', margin: 0, padding: 0 }}>${lists[tab].map((r) => html`<${RoomCard} key=${r.id} room=${r} mark=${mark} more=${setRoom} busy=${saving === r.id} />`)}</ul>`}
      <//>`}<//>
    ${printing && html`<${PrintSheet} name="housekeeping-list" store=${store} ctx=${ctx} title="Housekeeping list" onClose=${() => setPrinting(false)}>${() => html`<${Stack}><p>${showDate(day)}. ${ON_PAPER[tab]}: ${plural(printed.length, 'room')}.</p><${SheetTable} columns=${tab === 'out' ? outOfOrder : paper} rows=${printed} totals=${false} />
      ${tab === 'todo' && lists.out.length > 0 && html`<p><strong>${ON_PAPER.out}: ${plural(lists.out.length, 'room')}.</strong> Not in the list above.</p><${SheetTable} columns=${outOfOrder} rows=${lists.out} totals=${false} />`}<//>`}<//>`}
    <${RoomStateDialog} key=${room?.id} room=${room} run=${run} onClose=${() => setRoom(null)} />
  <//>`;
}
