import { html, Screen, Stack, Tabs, Button, Notice, Loading, KeyFigures, KeyFigure, useLoad, useKept, dec, showDate, addDays, daysBetween } from '../../../shell/kit.mjs';
import { arrivals, bill, departures, housekeeping, inHouse, LATE_DAYS, openBookings } from '../reports.mjs';
import { ListTable } from './list-table.mjs';
import { NoShift, useShift } from './drawer.mjs';
import { BOOKING_STATUS, BookingTag, flat, plural, named, needsWork, numberColumn } from './common.mjs';

const status = { key: 'state', title: 'Status', value: (r) => BOOKING_STATUS[r.state]?.label ?? r.state, render: (r) => html`<${BookingTag} state=${r.state} />` };
const guest = { key: 'GuestName', title: 'Guest' };
const room = { key: 'rooms', title: 'Room', value: (r) => (r.rooms ?? []).join(', ') };
const arrives = { key: 'Arrival', title: 'Arrives', type: 'date' };
const leaves = { key: 'Departure', title: 'Leaves', type: 'date' };
const people = { key: 'people', title: 'Guests', type: 'number', value: (r) => (r.Adults ?? 0) + (r.Children ?? 0) };
const owed = { key: 'balance', title: 'Left to pay', type: 'money' };
const nights = { key: 'nights', title: 'Nights', type: 'number', value: (r) => daysBetween(r.Arrival, r.Departure) };
const breakfast = { key: 'breakfast', title: 'Breakfast', value: (r) => (r.breakfast ? 'Yes' : 'No') };
const number = numberColumn('Bill');

/** A booking that is on none of today's lists, with its rooms and what is left to pay. */
async function fullRow(store, booking) {
  const { booking: b, nights: held, totals } = await bill(store, { booking: booking.id });
  return { ...b, balance: totals.balance, breakfast: held.some((n) => n.Breakfast) };
}

async function readDesk(store, day, ctx) {
  const [coming, leaving, staying, rooms, unended, tonight, lastNight] = await Promise.all([
    ...[arrivals, departures, inHouse, housekeeping].map((report) => report(store, { date: day }, ctx)), openBookings(store, day),
    ...[day, addDays(day, -1)].map((night) => store.list('roomNight', { where: { Night: night }, state: 'Held' })),
  ]);
  const eats = (list) => new Set(list.filter((n) => n.data.Breakfast).map((n) => n.data.Booking));
  const mark = (rows, list) => { const fed = eats(list); return rows.map((r) => ({ ...r, breakfast: fed.has(r.id) })); };
  const here = mark([...coming.rows, ...staying.rows], tonight);
  const going = mark(leaving.rows, lastNight);
  const known = new Map([...going, ...here].map((r) => [r.id, r]));
  const ahead = await Promise.all(unended.filter((b) => !known.has(b.id)).map((b) => fullRow(store, b)));
  const open = [...known.values(), ...ahead].filter((b) => ['Reserved', 'InHouse'].includes(b.state));
  const pick = (rows) => rows.map((r) => known.get(r.id));
  return { coming: pick(coming.rows), leaving: going, staying: pick(staying.rows), rooms: rooms.rows, open: open.sort((a, b) => (a.Arrival < b.Arrival ? -1 : a.Arrival > b.Arrival ? 1 : 0)), forgotten: unended.forgotten };
}

export function Desk({ store, ctx, navigate }) {
  const day = ctx.businessDate;
  const read = useLoad(() => readDesk(store, day, ctx), [store, day]);
  const drawer = useShift(store, ctx);
  const { shift, own, loading } = drawer;
  const [tab, setTab] = useKept('tab', 'coming');
  return html`<${Screen} title="Front desk" sub=${`${showDate(day)}${shift ? `. ${named('Shift', shift.Number)}, drawer ${shift.Drawer}${shift.id === own?.id ? '' : ', of somebody else'}` : ''}`}
    more=${html`<${Button} main icon="plus" hotkey="F2" onClick=${() => navigate('hotel-new')}>New booking<//><${Button} icon="calendar" onClick=${() => navigate('hotel-calendar')}>Room calendar<//>`}>
    ${!loading && !shift && html`<${NoShift} drawer=${drawer} navigate=${navigate} />`}
    <${Loading} of=${read}>${() => html`<${Today} ...${{ day, tab, setTab, navigate }} ...${read.value} />`}<//>
  <//>`;
}

function Today({ day, coming, leaving, staying, rooms, open, forgotten, tab, setTab, navigate }) {
  const expected = coming.filter((r) => r.state === 'Reserved');
  const going = leaving.filter((r) => r.state === 'InHouse');
  const late = staying.filter((r) => r.Departure < day);
  const paid = going.filter((r) => dec(r.balance || 0).isZero());
  const toClean = rooms.filter(needsWork).length;
  const lists = {
    coming: [expected, [guest, number, room, leaves, nights, people, breakfast, owed], 'Nobody else is expected today'],
    leaving: [going, [guest, number, room, arrives, nights, breakfast, owed], 'Nobody else is leaving today'],
    staying: [staying, [guest, number, room, leaves, nights, people, breakfast, owed], 'No guests in house'],
    open: [open, [guest, number, room, arrives, leaves, nights, owed, status], 'No open bookings'],
  };
  const tabName = { coming: 'arriving', leaving: 'leaving', staying: 'in-house', open: 'open-bookings' };
  const [rows, columns, empty] = lists[tab];
  return html`<${Stack}>
    <${KeyFigures} label="Today">
      <${KeyFigure} label="Still to arrive" value=${expected.length} note=${`${coming.length - expected.length} already here`} />
      <${KeyFigure} label="Still to leave" value=${going.length} note=${`${leaving.length - going.length} already left`} />
      <${KeyFigure} label="In house" value=${staying.length} />
      <${KeyFigure} label="Rooms to clean" value=${toClean} note="Open housekeeping" onClick=${() => navigate('hotel-housekeeping')} />
    <//>
    ${late.length > 0 && html`<${Notice} tone="wait" title=${`${plural(late.length, 'guest')} should have left before today`}>${late.map((r) => `${r.GuestName}, room ${(r.rooms ?? []).join(', ')}`).join('. ')}. Open the bill to extend the stay or check out.<//>`}
    ${paid.length > 0 && html`<${Notice} tone="info" title=${`${plural(paid.length, 'guest')} leaving today paid in full`}>${paid.map((r) => r.GuestName).join(', ')}. Check them out when they hand in the key.<//>`}
    ${tab === 'open' && forgotten > 0 && html`<${Notice} tone="wait" title=${`${plural(forgotten, 'more booking')} should have ended more than ${LATE_DAYS} days ago`}>Nobody checked them in or cancelled them. Find them under All bookings, with the status Reserved.<//>`}
    <${Tabs} label="Guests" value=${tab} onValue=${setTab} tabs=${[
      { id: 'coming', title: 'Arriving', count: expected.length }, { id: 'leaving', title: 'Leaving', count: going.length }, { id: 'staying', title: 'In house', count: staying.length }, { id: 'open', title: 'Open bookings', count: open.length }]}>
      <${ListTable} key=${tab} file=${`${tabName[tab]}-${day}`} caption="Guests" columns=${columns} rows=${rows} openLabel="Open the bill of" onOpen=${(r) => navigate('hotel-bill', { id: r.id })} empty=${{ title: empty }} />
    <//>
  <//>`;
}
