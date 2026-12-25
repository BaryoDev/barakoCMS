import { html, Screen, Row, Choice, Loading, TimelineGrid, DayNav, StatusTag, Button, Dialog, Facts, Stack, Empty, Notice, useLoad, useKept, useState, useAction, useToast, DateInput, addDays, isDay, showDate, money } from '../../../shell/kit.mjs';
import { calendar } from '../reports.mjs';
import { unblockRoom } from '../commands.mjs';
import { BOOKING_STATUS, ROOM_STATE, above, flat, stayText } from './common.mjs';
import { AddToBooking } from './add-to-booking.mjs';
import { CloseRoomDialog } from './room-dialogs.mjs';

const TOOLS = { display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 'calc(var(--gap) * 1) calc(var(--gap) * 4)' };
const LEGEND = [['info', 'Reserved'], ['good', 'In house'], ['wait', 'Leaves today'], ['neutral', 'Checked out'], ['bad', 'Room closed']];

// A year typed digit by digit is a day in the year 2 at first.
const FIRST_DAY = '2000-01-01';
// Kept while the page is open, so that coming back from a bill shows the same days.
// How many days a person likes to see stays as chosen. Where the calendar starts does not: from the menu it shows today.
let daysLiked = '14';

function toBar(bar, today) {
  const leaving = bar.status === 'InHouse' && bar.to <= today;
  const status = leaving ? 'Leaves today' : BOOKING_STATUS[bar.status]?.label ?? bar.status;
  return {
    id: `${bar.booking}-${bar.room}-${bar.from}`, rowId: bar.room, from: bar.from, to: bar.to, label: bar.guest || 'Guest', booking: bar.booking,
    tone: leaving ? 'wait' : BOOKING_STATUS[bar.status]?.tone ?? 'neutral', sub: above(bar.balance) ? `${status}, ${money(bar.balance)} to pay` : status,
  };
}
const toBlock = (block) => ({ id: `closed-${block.room}-${block.from}`, rowId: block.room, from: block.from, to: block.to, label: block.note ? `Closed: ${block.note}` : 'Closed', tone: 'bad', block });

export function Calendar({ store, ctx, run, navigate }) {
  const today = ctx.businessDate;
  const [view, setView] = useKept('view', () => ({ start: addDays(today, -1), days: daysLiked, use: 'Guest' }));
  const [closed, setClosed] = useState(null);
  const [closing, setClosing] = useState(null);
  const [picked, setPicked] = useState(null);
  const [adding, setAdding] = useState(null);
  const toast = useToast();
  const change = (patch) => { daysLiked = patch.days ?? daysLiked; setView({ ...view, ...patch }); };
  const days = Number(view.days);
  const read = useLoad(async () => {
    const [grid, types] = await Promise.all([calendar(store, { from: view.start, days }, ctx), store.list('roomType')]);
    return { ...grid, uses: new Map(types.map(flat).map((t) => [t.Name, t.Use])) };
  }, [store, view.start, days]);

  const pick = ({ rowId, from, to }) => {
    if (from < today) { toast.info({ title: 'That day has passed', detail: `Choose ${showDate(today)} or later.` }); return; }
    setPicked({ room: read.value.rooms.find((r) => r.id === rowId), from, to });
  };

  return html`<${Screen} wide title="Room calendar" sub="Pick free nights to book a room. Open a name to see the bill."
    more=${html`<${Button} main icon="plus" hotkey="F2" onClick=${() => navigate('hotel-new')}>New booking<//><${Button} icon="lock" onClick=${() => setClosing({})}>Close a room<//>`}>
    <div style=${TOOLS}>
      <${DayNav} start=${view.start} days=${days} today=${today} onStart=${(start) => change({ start })} />
      <div style=${{ flex: '0 1 190px' }}><${DateInput} label="Go to a day" value=${view.start} onValue=${(day) => { if (isDay(day) && day > FIRST_DAY) change({ start: day }); }} /></div>
      <div style=${{ flex: '1 1 300px', maxWidth: '380px' }}><${Choice} label="Days shown" hideLabel value=${view.days} onValue=${(next) => change({ days: next })} options=${['7', '14', '30'].map((n) => ({ value: n, label: `${n} days` }))} /></div>
    </div>
    <${Loading} of=${read}>${() => {
      const { rooms, bars, blocks, uses } = read.value;
      const halls = rooms.some((r) => uses.get(r.type) === 'Function');
      const shown = rooms.filter((r) => !halls || (uses.get(r.type) ?? 'Guest') === view.use);
      const rows = shown.map((r) => ({
        id: r.id, label: r.code, sub: r.type, tone: ROOM_STATE[r.state]?.tone === 'good' ? undefined : ROOM_STATE[r.state]?.tone,
        note: ROOM_STATE[r.state]?.tone === 'good' ? '' : ROOM_STATE[r.state]?.label ?? '',
      }));
      return html`<${Stack}>
        ${halls && html`<div style=${{ maxWidth: '380px' }}><${Choice} label="Rooms shown" hideLabel value=${view.use} onValue=${(use) => change({ use })} options=${[{ value: 'Guest', label: 'Guest rooms' }, { value: 'Function', label: 'Function rooms' }]} /></div>`}
        <${Row}>${LEGEND.map(([tone, label]) => html`<${StatusTag} key=${label} tone=${tone}>${label}<//>`)}<//>
        ${rows.length === 0 ? html`<${Empty} title="No rooms yet" body="Add the rooms under Setup, then they show here." />`
          : html`<${TimelineGrid} label="Room calendar" start=${view.start} days=${days} today=${today} rows=${rows}
            bars=${[...bars.map((b) => toBar(b, today)), ...blocks.map(toBlock)]} onPick=${pick}
            onOpen=${(bar) => (bar.block ? setClosed(bar) : navigate('hotel-bill', { id: bar.booking }))} />`}
      <//>`;
    }}<//>
    <${ClosedRoom} bar=${closed} rooms=${read.value?.rooms ?? []} run=${run} onClose=${() => setClosed(null)} />
    <${Picked} picked=${picked} today=${today} onClose=${() => setPicked(null)} onBook=${() => navigate('hotel-new', { room: picked.room.id, from: picked.from, to: picked.to }, { once: true })}
      onAdd=${() => { setAdding(picked); setPicked(null); }} onCloseRoom=${() => { setClosing({ room: picked.room.id, from: picked.from, to: picked.to }); setPicked(null); }} />
    ${adding && html`<${AddToBooking} store=${store} today=${today} picked=${adding} onClose=${() => setAdding(null)} onChoose=${(id) => navigate('hotel-bill', { id, add: adding.room.id, from: adding.from, to: adding.to }, { once: true })} />`}
    <${CloseRoomDialog} open=${closing !== null} ...${closing ?? {}} rooms=${read.value?.rooms ?? []} today=${today} run=${run} onClose=${() => setClosing(null)} />
  <//>`;
}

function Picked({ picked, today, onClose, onBook, onAdd, onCloseRoom }) {
  if (!picked) return null;
  const { room, from, to } = picked;
  const notReady = from === today && ROOM_STATE[room.state]?.tone !== 'good';
  return html`<${Dialog} open title=${`Room ${room.code}`} size="small" onClose=${onClose}
    footer=${html`<${Button} icon="lock" onClick=${onCloseRoom}>Close the room<//><${Button} onClick=${onAdd}>Add to a booking<//><${Button} main onClick=${onBook}>New booking<//>`}>
    <${Stack}><${Facts} items=${[['Type', room.type], ['Nights', stayText(from, to)]]} />
      ${notReady && html`<${Notice} tone="wait" title=${`This room is not ready: ${ROOM_STATE[room.state]?.label.toLowerCase() ?? room.state}`}>It can be booked now, and must be clean before the guest checks in.<//>`}<//>
  <//>`;
}

function ClosedRoom({ bar, rooms, run, onClose }) {
  const act = useAction();
  if (!bar) return null;
  const { room, from, to, note } = bar.block;
  const code = rooms.find((r) => r.id === room)?.code ?? '';
  const reopen = () => act.go(async () => {
    await run(unblockRoom, { room, from, to }, { saved: { title: `Room ${code} can be booked again`, detail: stayText(from, to) } });
    onClose();
  });
  return html`<${Dialog} open title=${`Room ${code} is closed`} size="small" onClose=${onClose}
    footer=${html`<${Button} onClick=${onClose}>Keep it closed<//><${Button} main busy=${act.busy} onClick=${reopen}>Open the room again<//>`}>
    <${Facts} items=${[['Nights', stayText(from, to)], ['Reason', note || '-']]} />
  <//>`;
}
