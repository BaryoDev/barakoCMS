// Who is where: the calendar, one bill, and the lists of the day.
import { addDays, cmp, dayFrom, fail, listAll, loadFolio, stayOf, stored, today } from '../commands/common.mjs';
import { isReversal, mirrorId, reversedIds } from '../commands/lines.mjs';
import { bookingOn } from '../commands/history.mjs';
import { owedOn, refundsOf } from '../commands/money.mjs';
import { leftOf } from '../commands/payments.mjs';
import { roomStates } from '../commands/rooms.mjs';
import { unchargedNights } from '../commands/uncharged.mjs';
import { foliosOf, moneyOf, staysOn } from './many.mjs';
import { byId, fromTill, groupBy, guestRooms, lineTotals, saysVat, trueAmounts } from './reading.mjs';
import { withNames } from './shift.mjs';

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

/** With balances: false the bars come without what is owed, much sooner; balances() reads it afterwards. */
export async function calendar(store, { from, days = 7, balances: withBalances = true }) {
  dayFrom(from, 'from', 'first');
  if (!(days >= 1 && days <= 92)) fail('Show from 1 to 92 days.', 'days');
  const to = addDays(from, days);
  const [{ all }, states, { held, bookings, nightsOf, capped }] = await Promise.all([guestRooms(store), roomStates(store), staysOn(store, { from, to: addDays(to, -1) })]);
  const guestNights = held.filter((n) => n.Hold === 'Guest');
  const rooms = all.filter((room) => !room.Inactive || guestNights.some((n) => n.Room === room.id));
  const shown = [...new Set(guestNights.map((n) => n.Booking))].map((id) => bookings.get(id));
  const owed = withBalances ? await owedOf(store, shown) : {};
  const stays = shown.map((booking) => ({ booking, nights: nightsOf(booking.id), balance: owed[booking.id] ?? null }));

  const bars = stays.flatMap(({ booking, balance, nights: own }) => [...groupBy(own, 'Room')].flatMap(([room, nights]) => spans(nights.map((n) => n.Night))
    .filter((span) => span.from < to && span.to > from)
    .map((span) => ({ booking: booking.id, number: booking.Number, room, ...span, guest: booking.GuestName, status: booking.state, balance }))));
  const blocks = [...groupBy(held.filter((n) => n.Hold !== 'Guest'), (n) => `${n.Room}|${n.Note ?? ''}`).values()]
    .flatMap((nights) => spans(nights.map((n) => n.Night)).map((span) => ({ room: nights[0].Room, ...span, note: nights[0].Note ?? '' })));
  return {
    from, to, rooms: rooms.map((r) => ({ id: r.id, code: r.Code, type: r.type?.Name ?? '', floor: r.Floor ?? '', state: states.get(r.id)?.State ?? 'Clean', note: states.get(r.id)?.Note ?? '' })),
    bars: bars.sort((a, b) => cmp(a.from, b.from) || cmp(a.guest, b.guest)), blocks, capped,
  };
}

const owedOf = async (store, bookings) => Object.fromEntries([...await moneyOf(store, bookings)].map(([id, { lines, payments }]) => [id, stored(owedOn(lines, payments).balance)]));

/** What is owed on each of these bookings: { bookings: [ids] } gives { id: amount }. With from and to, the days they are shown on, they are read together. */
export async function balances(store, { bookings: ids, from, to }) {
  const wanted = new Set(ids);
  const near = from && to ? await listAll(store, 'booking', { where: { Arrival: { gte: from, lte: to } } }) : [];
  const known = near.filter((b) => wanted.has(b.id));
  known.forEach((b) => wanted.delete(b.id));
  return owedOf(store, [...known, ...(await byId(store, [...wanted])).values()]);
}

const OPEN = ['Reserved', 'InHouse'];

export async function bill(store, { booking: id }) {
  const folio = await loadFolio(store, id);
  const { booking, nights } = folio;
  const [entries, rooms, lines, payments, uncharged] = await Promise.all([
    byId(store, [booking.Customer, ...folio.payments.map((p) => p.Shift)]), byId(store, nights.map((n) => n.Room)),
    trueAmounts(store, folio.lines), withNames(store, folio.payments),
    OPEN.includes(booking.state) ? unchargedNights(store, nights, folio.lines) : [],
  ]);
  const gone = reversedIds(folio.lines);
  const stay = stayOf(folio);
  const { gross, lessVat, statutoryDiscount, otherDiscount, vatable, vat, exempt, outsideVat, serviceCharge } = lineTotals(lines);
  const { charges, paid, refunded, depositHeld, balance } = owedOn(folio.lines, folio.payments);
  return {
    booking: { ...booking, Arrival: stay.arrival, Departure: stay.departure, BookedDeparture: booking.Departure, nights: stay.count, rooms: [...new Set(nights.map((n) => rooms.get(n.Room)?.Code))] },
    customer: entries.get(booking.Customer) ?? null, nights,
    uncharged: uncharged.map((n) => ({ id: n.id, night: n.Night, room: rooms.get(n.Room)?.Code ?? '' })),
    lines: lines.map((line) => {
      const [taking, taken] = [isReversal(line), gone.has(line.id)];
      return { ...line, isReversal: taking, isReversed: taken, reversalOf: taking ? mirrorId(line.id) : null, canChange: !line.Sale && !taking && !taken && OPEN.includes(booking.state) };
    }),
    payments: payments.map((p) => ({
      ...p, refunded: stored(refundsOf(folio.payments, p.id)), left: stored(leftOf(folio.payments, p)), canVoid: entries.get(p.Shift)?.state === 'Open',
    })),
    voided: folio.voided, saysVat: await saysVat(store, { from: stay.arrival, to: stay.departure }, lines),
    totals: {
      gross, lessVat, charges: stored(charges), fromTill: fromTill(folio.lines), statutoryDiscount, otherDiscount, vatable, vat, exempt, outsideVat, serviceCharge,
      paid: stored(paid), refunded: stored(refunded), depositHeld: stored(depositHeld), balance: stored(balance),
    },
  };
}

/** Rows as the desk reads them: by room, then by name. */
function rowsFrom(folios, rooms) {
  const codes = new Map(rooms.map((r) => [r.id, r.Code]));
  return folios.map((folio) => {
    const stay = stayOf(folio);
    const { balance, depositHeld } = owedOn(folio.lines, folio.payments);
    return {
      ...folio.booking, Arrival: stay.arrival, Departure: stay.departure, nights: stay.count, rooms: [...new Set(folio.nights.map((n) => codes.get(n.Room)))],
      balance: stored(balance), depositHeld: stored(depositHeld), overdue: false,
    };
  }).sort((a, b) => cmp(a.rooms[0] ?? '', b.rooms[0] ?? '') || cmp(a.GuestName, b.GuestName));
}

const dateOf = ({ date } = {}, ctx) => dayFrom(date ?? (ctx && today(ctx)), 'date', 'report');
const guestsOn = (nights) => nights.filter((n) => n.Hold === 'Guest').map((n) => n.Booking);

/** The bookings that may belong on each list of a day, before their bills are read. */
const CANDIDATES = {
  arrivals: ({ date, bookings }) => [...bookings.values()].filter((b) => b.Arrival === date && !['Cancelled', 'NoShow'].includes(b.state)).map((b) => b.id),
  // A hall is used until its own day, and someone can come and go on one day: both still hold tonight.
  departures: ({ date, before, tonight, inside, bookings, isRoom }) => [
    ...guestsOn(before), ...tonight.filter((n) => n.Hold === 'Guest' && (!isRoom.has(n.Room) || bookings.get(n.Booking).leftOn === date)).map((n) => n.Booking), ...inside.map((b) => b.id),
  ],
  inHouse: ({ date, tonight, inside }) => [...guestsOn(tonight), ...inside.map((b) => b.id)],
};

const LISTS = {
  arrivals: (folios, { all }) => rowsFrom(folios, all),
  /** Everyone who is due to leave or left today, and anyone still checked in whose last night is over. */
  departures: (folios, { date, all }) => rowsFrom(folios.filter((f) => ['InHouse', 'CheckedOut'].includes(f.booking.state) && stayOf(f).departure <= date), all)
    .map((row) => ({ ...row, overdue: row.state === 'InHouse' && row.Departure < date })).filter((row) => row.Departure === date || row.leftOn === date || row.overdue),
  inHouse: (folios, { date, all, tonight }) => {
    const slept = new Set(guestsOn(tonight));
    return rowsFrom(folios.filter((f) => f.booking.state === 'InHouse' && (slept.has(f.booking.id) || stayOf(f).departure <= date)), all)
      .map((row) => ({ ...row, overdue: row.state === 'InHouse' && row.Departure <= date }));
  },
};

/**
 * Who comes, goes and stays on one day, and the nights held, all as they stood at the end of that day: what is changed later never changes a day that
 * is over. Every bill is read once, however many of the lists it is on.
 */
export async function dayOfStays(store, date, names = Object.keys(LISTS)) {
  const came = { Arrival: { lte: date } };
  const [{ all, guest }, { held, bookings: near, capped }, staying, left] = await Promise.all([
    guestRooms(store), staysOn(store, { from: addDays(date, -1), to: date, asOf: date }),
    listAll(store, 'booking', { where: { ...came, Staying: true } }), listAll(store, 'booking', { where: { ...came, ActualOut: { gte: addDays(date, -1) } } }),
  ]);
  const known = new Map([...near.values(), ...staying, ...left].map((booking) => [booking.id, booking]));
  const bookings = new Map([...known].map(([id, booking]) => [id, bookingOn(booking, date)]));
  const inside = [...bookings.values()].filter((b) => b.state === 'InHouse' || b.leftOn === date);
  const facts = { date, all, guest, inside, bookings, isRoom: new Set(guest.map((r) => r.id)), before: held.filter((n) => n.Night < date), tonight: held.filter((n) => n.Night === date) };
  const ids = Object.fromEntries(names.map((name) => [name, [...new Set(CANDIDATES[name](facts))]]));
  const folios = await foliosOf(store, Object.values(ids).flat().map((id) => known.get(id)), { asOf: date });
  return { ...facts, lists: Object.fromEntries(names.map((name) => [name, LISTS[name](ids[name].map((id) => folios.get(id)), facts)])), capped: Boolean(capped || staying.capped || left.capped) };
}

async function listOf(store, name, options, ctx) {
  const date = dateOf(options, ctx);
  const { lists, capped } = await dayOfStays(store, date, [name]);
  return { date, rows: lists[name], capped };
}

export const arrivals = (store, options, ctx) => listOf(store, 'arrivals', options, ctx);
export const departures = (store, options, ctx) => listOf(store, 'departures', options, ctx);
export const inHouse = (store, options, ctx) => listOf(store, 'inHouse', options, ctx);

export async function housekeeping(store, options, ctx) {
  const date = dateOf(options, ctx);
  const [{ all }, states, people, { held, bookings, capped }] = await Promise.all([guestRooms(store), roomStates(store), listAll(store, 'staff'), staysOn(store, { from: addDays(date, -1), to: date })]);
  const rooms = all.filter((room) => !room.Inactive);
  const staff = new Map(people.map((p) => [p.id, p]));
  const [before, tonight] = [held.filter((n) => n.Night < date), held.filter((n) => n.Night === date)];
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
  return { date, rows, capped };
}
