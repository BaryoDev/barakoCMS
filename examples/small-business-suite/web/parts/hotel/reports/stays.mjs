// Who is where: the calendar, one bill, and the lists of the day.
import { addDays, cmp, dayFrom, dayOf, eachDay, fail, listAll, loadFolio, stayOf, stored, today } from '../commands/common.mjs';
import { isReversal, mirrorId, reversedIds } from '../commands/lines.mjs';
import { owedOn, refundsOf } from '../commands/money.mjs';
import { leftOf } from '../commands/payments.mjs';
import { heldOn, roomStates } from '../commands/rooms.mjs';
import { withNames } from './shift.mjs';
import { byId, groupBy, guestRooms, lineTotals, trueAmounts } from './reading.mjs';

export async function foliosOf(store, ids) {
  const folios = await Promise.all([...new Set(ids.filter(Boolean))].map((id) => loadFolio(store, id)));
  return new Map(folios.map((folio) => [folio.booking.id, folio]));
}

/** Days next to each other as one span; `to` is the day after the last. */
function spans(days) {
  const found = [];
  for (const day of [...days].sort()) {
    const last = found.at(-1);
    if (last && last.to === day) last.to = addDays(day, 1);
    else found.push({ from: day, to: addDays(day, 1) });
  }
  return found;
}

/** With balances: false the bars come without what is owed, in fewer than half the requests; balances() reads it afterwards. */
export async function calendar(store, { from, days = 7, balances: withBalances = true }) {
  dayFrom(from, 'from', 'first');
  if (!(days >= 1 && days <= 92)) fail('Show from 1 to 92 days.', 'days');
  const to = addDays(from, days);
  const [{ all }, held] = await Promise.all([guestRooms(store), heldOn(store, eachDay(from, addDays(to, -1)))]);
  const guestNights = held.filter((n) => n.Hold === 'Guest');
  const rooms = all.filter((room) => !room.Inactive || guestNights.some((n) => n.Room === room.id));
  const [states, stays] = await Promise.all([roomStates(store, rooms.map((r) => r.id)), staysOn(store, guestNights, { from, to, withBalances })]);

  const bars = stays.flatMap(({ booking, balance, nights: own }) => [...groupBy(own, 'Room')].flatMap(([room, nights]) => spans(nights.map((n) => n.Night))
    .filter((span) => span.from < to && span.to > from)
    .map((span) => ({ booking: booking.id, number: booking.Number, room, ...span, guest: booking.GuestName, status: booking.state, balance }))));
  const blocks = [...groupBy(held.filter((n) => n.Hold !== 'Guest'), (n) => `${n.Room}|${n.Note ?? ''}`).values()]
    .flatMap((nights) => spans(nights.map((n) => n.Night)).map((span) => ({ room: nights[0].Room, ...span, note: nights[0].Note ?? '' })));
  return {
    from, to, rooms: rooms.map((r) => ({ id: r.id, code: r.Code, type: r.type?.Name ?? '', floor: r.Floor ?? '', state: states.get(r.id)?.State ?? 'Clean', note: states.get(r.id)?.Note ?? '' })),
    bars: bars.sort((a, b) => cmp(a.from, b.from) || cmp(a.guest, b.guest)), blocks, capped: held.capped,
  };
}

/** What is owed on each of these bookings: { bookings: [ids] } gives { id: amount }. */
export async function balances(store, { bookings }) {
  const found = await Promise.all([...new Set(bookings)].map(async (id) => {
    const [lines, payments] = await Promise.all(['folioLine', 'payment'].map((type) => listAll(store, type, { where: { Booking: id }, state: 'Posted' })));
    return [id, stored(owedOn(lines, payments).balance)];
  }));
  return Object.fromEntries(found);
}

/** The bookings of these nights, read by day of arrival first, because a booking at a time is a request for each. */
async function bookingsOf(store, ids, days) {
  const byArrival = await Promise.all(days.map((day) => listAll(store, 'booking', { where: { Arrival: day } })));
  const known = new Map(byArrival.flat().map((b) => [b.id, b]));
  for (const [id, booking] of await byId(store, ids.filter((id) => !known.has(id)))) known.set(id, booking);
  return known;
}

/** Only a stay that touches the edge can go on outside the days shown, so only for those are the other nights read. */
async function staysOn(store, nights, { from, to, withBalances }) {
  const inside = groupBy(nights, 'Booking');
  const ids = [...inside.keys()];
  const edges = [...new Set(nights.filter((n) => n.Night === from || n.Night === addDays(to, -1)).map((n) => n.Booking))];
  const [bookings, owed, whole] = await Promise.all([
    bookingsOf(store, ids, eachDay(from, addDays(to, -1))), withBalances ? balances(store, { bookings: ids }) : {},
    Promise.all(edges.map((id) => listAll(store, 'roomNight', { where: { Booking: id }, state: 'Held' }))),
  ]);
  edges.forEach((id, i) => inside.set(id, whole[i]));
  return ids.map((id) => ({ booking: bookings.get(id), nights: inside.get(id), balance: owed[id] ?? null }));
}

const OPEN = ['Reserved', 'InHouse'];

export async function bill(store, { booking: id }) {
  const folio = await loadFolio(store, id);
  const { booking, nights } = folio;
  const [entries, rooms, lines, payments] = await Promise.all([
    byId(store, [booking.Customer, ...folio.payments.map((p) => p.Shift)]), byId(store, nights.map((n) => n.Room)),
    trueAmounts(store, folio.lines), withNames(store, folio.payments),
  ]);
  const gone = reversedIds(folio.lines);
  const stay = stayOf(folio);
  const { gross, lessVat, statutoryDiscount, otherDiscount, vatable, vat, exempt, serviceCharge } = lineTotals(lines);
  const { charges, paid, refunded, depositHeld, balance } = owedOn(folio.lines, folio.payments);
  return {
    booking: { ...booking, Arrival: stay.arrival, Departure: stay.departure, BookedDeparture: booking.Departure, nights: stay.count, rooms: [...new Set(nights.map((n) => rooms.get(n.Room)?.Code))] },
    customer: entries.get(booking.Customer) ?? null, nights,
    lines: lines.map((line) => {
      const [taking, taken] = [isReversal(line), gone.has(line.id)];
      return { ...line, isReversal: taking, isReversed: taken, reversalOf: taking ? mirrorId(line.id) : null, canChange: !taking && !taken && OPEN.includes(booking.state) };
    }),
    payments: payments.map((p) => ({
      ...p, refunded: stored(refundsOf(folio.payments, p.id)), left: stored(leftOf(folio.payments, p)), canVoid: entries.get(p.Shift)?.state === 'Open',
    })),
    voided: folio.voided,
    totals: {
      gross, lessVat, charges: stored(charges), statutoryDiscount, otherDiscount, vatable, vat, exempt, serviceCharge,
      paid: stored(paid), refunded: stored(refunded), depositHeld: stored(depositHeld), balance: stored(balance),
    },
  };
}

async function bookingRows(store, ids, wanted) {
  const folios = [...(await foliosOf(store, ids)).values()].filter(wanted);
  const rooms = await byId(store, folios.flatMap((f) => f.nights.map((n) => n.Room)));
  return folios.map((folio) => {
    const stay = stayOf(folio);
    const { balance, depositHeld } = owedOn(folio.lines, folio.payments);
    return {
      ...folio.booking, Arrival: stay.arrival, Departure: stay.departure, nights: stay.count, rooms: [...new Set(folio.nights.map((n) => rooms.get(n.Room)?.Code))],
      balance: stored(balance), depositHeld: stored(depositHeld), overdue: false,
    };
  }).sort((a, b) => cmp(a.rooms[0] ?? '', b.rooms[0] ?? '') || cmp(a.GuestName, b.GuestName));
}

const dateOf = ({ date } = {}, ctx) => dayFrom(date ?? (ctx && today(ctx)), 'date', 'report');
const guestsOn = (nights) => nights.filter((n) => n.Hold === 'Guest').map((n) => n.Booking);

export async function arrivals(store, options, ctx) {
  const date = dateOf(options, ctx);
  const booked = await listAll(store, 'booking', { where: { Arrival: date } });
  const rows = await bookingRows(store, booked.map((b) => b.id), (f) => !['Cancelled', 'NoShow'].includes(f.booking.state));
  return { date, rows, capped: booked.capped };
}

/** Everyone who leaves today, and anyone still checked in whose last night is over. */
export async function departures(store, options, ctx) {
  const date = dateOf(options, ctx);
  const [last, tonight, inside, { guest }] = await Promise.all([heldOn(store, [addDays(date, -1)]), heldOn(store, [date]), listAll(store, 'booking', { state: 'InHouse' }), guestRooms(store)]);
  const isRoom = new Set(guest.map((r) => r.id));
  const bookings = await byId(store, guestsOn(tonight));
  // A hall is used until its own day, and someone can come and go on one day: both still hold tonight.
  const sameDay = tonight.filter((n) => n.Hold === 'Guest' && (!isRoom.has(n.Room) || leftOn(bookings.get(n.Booking)) === date)).map((n) => n.Booking);
  const found = await bookingRows(store, [...guestsOn(last), ...sameDay, ...inside.map((b) => b.id)], (f) => ['InHouse', 'CheckedOut'].includes(f.booking.state) && stayOf(f).departure <= date);
  const rows = found.map((row) => ({ ...row, overdue: row.state === 'InHouse' && row.Departure < date })).filter((row) => row.Departure === date || row.overdue);
  return { date, rows, capped: last.capped || inside.capped };
}

const leftOn = (booking) => (booking?.state === 'CheckedOut' ? dayOf(booking.ActualOut) : null);
const stillThere = (booking, date) => booking.state === 'InHouse' || (booking.state === 'CheckedOut' && dayOf(booking.ActualOut) > date);

export async function inHouse(store, options, ctx) {
  const date = dateOf(options, ctx);
  const [held, inside] = await Promise.all([heldOn(store, [date]), listAll(store, 'booking', { state: 'InHouse' })]);
  const tonight = new Set(guestsOn(held));
  const late = inside.filter((b) => !tonight.has(b.id) && b.Arrival <= date);
  const rows = await bookingRows(store, [...tonight, ...late.map((b) => b.id)], (f) => stillThere(f.booking, date) && (tonight.has(f.booking.id) || stayOf(f).departure <= date));
  return { date, rows: rows.map((row) => ({ ...row, overdue: row.state === 'InHouse' && row.Departure <= date })), capped: held.capped || inside.capped };
}

export async function housekeeping(store, options, ctx) {
  const date = dateOf(options, ctx);
  const [{ all }, before, tonight] = await Promise.all([guestRooms(store), heldOn(store, [addDays(date, -1)]), heldOn(store, [date])]);
  const rooms = all.filter((room) => !room.Inactive);
  const [states, bookings] = await Promise.all([roomStates(store, rooms.map((r) => r.id)), byId(store, [...before, ...tonight].map((n) => n.Booking))]);
  const staff = await byId(store, [...states.values()].map((s) => s.Staff));
  const holder = (nights, room) => bookings.get(nights.find((n) => n.Room === room && n.Hold === 'Guest')?.Booking);
  const rows = rooms.map((room) => {
    const state = states.get(room.id);
    const [last, next] = [holder(before, room.id), holder(tonight, room.id)];
    const staying = Boolean(last && next && last.id === next.id);
    return {
      id: room.id, code: room.Code, type: room.type?.Name ?? '', floor: room.Floor ?? '', state: state?.State ?? 'Clean', note: state?.Note ?? '', since: state?.At ?? null, by: staff.get(state?.Staff)?.Name ?? '',
      guest: (next?.state === 'InHouse' ? next : last?.state === 'InHouse' ? last : null)?.GuestName ?? '', staying,
      leaving: !staying && last?.state === 'InHouse' ? last.GuestName : '', arriving: !staying && next?.state === 'Reserved' ? next.GuestName : '',
    };
  });
  return { date, rows, capped: false };
}
