// Who is where: the calendar, one bill, and the lists of the day.
import { addDays, cmp, dayFrom, dayOf, eachDay, fail, listAll, loadFolio, stayOf, stored, today } from '../commands/common.mjs';
import { isReversal, mirrorId, reversedIds } from '../commands/lines.mjs';
import { owedOn, refundsOf } from '../commands/money.mjs';
import { leftOf } from '../commands/payments.mjs';
import { heldOn, roomState } from '../commands/rooms.mjs';
import { withNames } from './shift.mjs';
import { byId, groupBy, guestRooms, lineTotals, trueAmounts } from './reading.mjs';

async function foliosOf(store, ids) {
  const folios = await Promise.all([...new Set(ids.filter(Boolean))].map((id) => loadFolio(store, id)));
  return new Map(folios.map((folio) => [folio.booking.id, folio]));
}

const balanceOf = (folio) => stored(owedOn(folio.lines, folio.payments).balance);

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

export async function calendar(store, { from, days = 7 }) {
  dayFrom(from, 'from', 'first');
  if (!(days >= 1 && days <= 92)) fail('Show from 1 to 92 days.', 'days');
  const to = addDays(from, days);
  const [{ all }, held] = await Promise.all([guestRooms(store), heldOn(store, eachDay(from, addDays(to, -1)))]);
  const guestNights = held.filter((n) => n.Hold === 'Guest');
  const rooms = all.filter((room) => !room.Inactive || guestNights.some((n) => n.Room === room.id));
  const [states, folios] = await Promise.all([Promise.all(rooms.map((r) => roomState(store, r.id))), foliosOf(store, guestNights.map((n) => n.Booking))]);

  const bars = [...folios.values()].flatMap((folio) => [...groupBy(folio.nights, 'Room')].flatMap(([room, nights]) => spans(nights.map((n) => n.Night))
    .filter((span) => span.from < to && span.to > from)
    .map((span) => ({ booking: folio.booking.id, number: folio.booking.Number, room, ...span, guest: folio.booking.GuestName, status: folio.booking.state, balance: balanceOf(folio) }))));
  const blocks = [...groupBy(held.filter((n) => n.Hold !== 'Guest'), (n) => `${n.Room}|${n.Note ?? ''}`).values()]
    .flatMap((nights) => spans(nights.map((n) => n.Night)).map((span) => ({ room: nights[0].Room, ...span, note: nights[0].Note ?? '' })));
  return {
    from, to, rooms: rooms.map((r, i) => ({ id: r.id, code: r.Code, type: r.type?.Name ?? '', floor: r.Floor ?? '', state: states[i]?.State ?? 'Clean', note: states[i]?.Note ?? '' })),
    bars: bars.sort((a, b) => cmp(a.from, b.from) || cmp(a.guest, b.guest)), blocks, capped: held.capped,
  };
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
  const [last, inside] = await Promise.all([heldOn(store, [addDays(date, -1)]), listAll(store, 'booking', { state: 'InHouse' })]);
  const found = await bookingRows(store, [...guestsOn(last), ...inside.map((b) => b.id)], (f) => ['InHouse', 'CheckedOut'].includes(f.booking.state) && stayOf(f).departure <= date);
  const rows = found.map((row) => ({ ...row, overdue: row.state === 'InHouse' && row.Departure < date })).filter((row) => row.Departure === date || row.overdue);
  return { date, rows, capped: last.capped || inside.capped };
}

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
  const [{ guest: rooms }, before, tonight] = await Promise.all([guestRooms(store), heldOn(store, [addDays(date, -1)]), heldOn(store, [date])]);
  const [states, bookings] = await Promise.all([Promise.all(rooms.map((r) => roomState(store, r.id))), byId(store, [...before, ...tonight].map((n) => n.Booking))]);
  const holder = (nights, room) => bookings.get(nights.find((n) => n.Room === room && n.Hold === 'Guest')?.Booking);
  const rows = rooms.map((room, i) => {
    const [last, next] = [holder(before, room.id), holder(tonight, room.id)];
    const staying = Boolean(last && next && last.id === next.id);
    return {
      id: room.id, code: room.Code, type: room.type?.Name ?? '', floor: room.Floor ?? '', state: states[i]?.State ?? 'Clean', note: states[i]?.Note ?? '',
      guest: (next?.state === 'InHouse' ? next : last?.state === 'InHouse' ? last : null)?.GuestName ?? '', staying,
      leaving: !staying && last?.state === 'InHouse' ? last.GuestName : '', arriving: !staying && next?.state === 'Reserved' ? next.GuestName : '',
    };
  });
  return { date, rows, capped: false };
}
