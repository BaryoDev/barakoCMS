// Reads what belongs to many bookings with a few lists over a range of days, because a request for each booking is slow on a server.
// Whatever a range cannot be sure to hold is still asked for by booking, so the answer is the same as reading them one at a time.
import { LIST_LIMIT, addDays, cmp, dayOf, folioOf, listAll, stayOf } from '../commands/common.mjs';
import { rowsOn, stoodOn } from '../commands/history.mjs';
import { byId, groupBy } from './reading.mjs';

const FEW = 12;
/** Stays longer than this around the days asked for are read on their own. */
const AROUND = 5;
/** How far the business day may be behind the clock before a charge could be missed. */
const BEHIND = 7;
const MANY = LIST_LIMIT * 10;
const isHeld = (night) => night.state === 'Held';

/**
 * Entries of one type by booking: Map id -> rows. startOf(booking) is the first day an entry of it can have, or null when that is not known.
 * The few that start long before the others are read on their own, so that one old booking does not stretch the range for all.
 */
async function rowsOf(store, type, field, bookings, { startOf, until, isWhole = () => true }) {
  const starts = bookings.map(startOf).filter(Boolean).sort();
  const from = bookings.length > FEW ? starts[Math.min(FEW, Math.floor(starts.length / 10))] : undefined;
  const found = from === undefined ? [] : await listAll(store, type, { where: { [field]: { gte: from, ...(until && { lte: until }) } }, limit: MANY });
  const rows = groupBy(found, 'Booking');
  const isSure = (booking) => from !== undefined && !found.capped && startOf(booking) !== null && startOf(booking) >= from && isWhole(rows.get(booking.id) ?? []);
  const alone = bookings.filter((booking) => !isSure(booking));
  const read = await Promise.all(alone.map((booking) => listAll(store, type, { where: { Booking: booking.id } })));
  alone.forEach((booking, i) => rows.set(booking.id, read[i]));
  return new Map(bookings.map((booking) => [booking.id, rows.get(booking.id) ?? []]));
}

/** A charge or payment is never dated before the business day its booking was made on. An entry made after the arrival was copied in later, so its day says nothing. */
function moneyFrom(booking) {
  const made = booking.createdAt ? dayOf(booking.createdAt) : null;
  return made && made <= addDays(booking.Arrival, 1) ? addDays(made, -BEHIND) : null;
}

const linesOf = (store, bookings) => rowsOf(store, 'folioLine', 'BusinessDate', bookings, { startOf: moneyFrom });
/** Payments of a booking are numbered from 1, which shows whether any is missing. */
const paymentsOf = (store, bookings) => rowsOf(store, 'payment', 'BusinessDate', bookings, {
  startOf: moneyFrom, isWhole: (rows) => rows.map((p) => p.Seq ?? 0).sort((a, b) => a - b).every((seq, i) => seq === i + 1),
});

const posted = (rows) => new Map([...rows].map(([id, of]) => [id, of.filter((row) => row.state === 'Posted')]));

export const postedLines = async (store, bookings) => posted(await linesOf(store, bookings));

/** The posted charges and payments of each booking: Map id -> { lines, payments }. */
export async function moneyOf(store, bookings) {
  const [lines, payments] = (await Promise.all([linesOf(store, bookings), paymentsOf(store, bookings)])).map(posted);
  return new Map(bookings.map(({ id }) => [id, { lines: lines.get(id), payments: payments.get(id) }]));
}

/**
 * The bookings that got other dates before the guest came. The dates on the booking stay the first ones, and one night of each move is marked. A server
 * with an older package does not know the mark and has none of them.
 */
async function movedOnes(store) {
  try {
    return new Set((await listAll(store, 'roomNight', { where: { MovedTo: { gte: '2000-01-01' } }, limit: MANY })).map((night) => night.Booking));
  } catch (error) {
    if (error.status === 400) return new Set();
    throw error;
  }
}

/** Bookings that arrive in the range { from, to }, either may be left out, each with the dates it has now. `where` and `state` narrow them down further. */
export async function arrivingBookings(store, { from, to }, { where = {}, state } = {}) {
  const Arrival = { ...(from && { gte: from }), ...(to && { lte: to }) };
  const [booked, moved] = await Promise.all([listAll(store, 'booking', { where: { ...where, ...((from || to) && { Arrival }) }, state, limit: MANY }), movedOnes(store)]);
  const ids = [...moved];
  const [others, nights] = await Promise.all([byId(store, ids), Promise.all(ids.map((id) => listAll(store, 'roomNight', { where: { Booking: id }, state: 'Held' })))]);
  const fits = (booking) => (!state || booking.state === state) && Object.entries(where).every(([name, value]) => booking[name] === value);
  const now = ids.map((id, i) => {
    const { arrival, departure } = stayOf(folioOf({ booking: others.get(id), lines: [], payments: [], nights: nights[i] }));
    return { ...others.get(id), Arrival: arrival, Departure: departure };
  }).filter((booking) => fits(booking) && (!from || booking.Arrival >= from) && (!to || booking.Arrival <= to));
  return Object.assign([...booked.filter((booking) => !moved.has(booking.id)), ...now], { capped: Boolean(booked.capped) });
}

/**
 * Whole folios of these bookings, which are already read: Map id -> folio. No night of a booking is before its arrival, unless it moved. With asOf they are as they
 * were at the end of that day.
 */
export async function foliosOf(store, bookings, { asOf } = {}) {
  const each = [...new Map(bookings.map((booking) => [booking.id, booking])).values()];
  const last = each.map((b) => b.Departure).sort().at(-1);
  const until = last && addDays(last, AROUND);
  const moved = each.length > FEW ? await movedOnes(store) : new Set();
  const [lines, payments, nights] = await Promise.all([
    linesOf(store, each), paymentsOf(store, each),
    rowsOf(store, 'roomNight', 'Night', each, { startOf: (b) => (moved.has(b.id) ? null : b.Arrival), until, isWhole: (rows) => !rows.some((n) => n.Night === until) }),
  ]);
  return new Map(each.map((booking) => {
    const rows = { booking, lines: lines.get(booking.id), payments: payments.get(booking.id), nights: nights.get(booking.id) };
    return [booking.id, folioOf(asOf ? rowsOn(rows, asOf) : { ...rows, nights: rows.nights.filter(isHeld) })];
  }));
}

/**
 * Who holds a room on these days: { held, bookings, nightsOf }. held is every night held in the range, for guests or repairs. bookings has each
 * booking of them, and any other that arrives in the range. nightsOf(id) gives all nights of a stay, also those outside the range. With asOf the
 * nights are those held at the end of that day.
 */
export async function staysOn(store, { from, to, asOf }) {
  const [first, last] = [addDays(from, -AROUND), addDays(to, AROUND)];
  const stands = asOf ? (night) => stoodOn(night, asOf) : isHeld;
  const [read, arriving] = await Promise.all([
    listAll(store, 'roomNight', { where: { Night: { gte: first, lte: last } }, limit: MANY }), listAll(store, 'booking', { where: { Arrival: { gte: first, lte: to } }, limit: MANY }),
  ]);
  const near = read.filter(stands);
  const held = near.filter((n) => n.Night >= from && n.Night <= to);
  const guests = held.filter((n) => n.Hold === 'Guest');
  const nights = groupBy(near.filter((n) => n.Booking), 'Booking');
  const ids = [...new Set(guests.map((n) => n.Booking))];
  const bookings = new Map(arriving.map((b) => [b.id, b]));
  // The nights of one stay follow each other, so only one that reaches the edge can go on beyond it.
  const beyond = ids.filter((id) => read.capped || nights.get(id).some((n) => n.Night === first || n.Night === last));
  const [others, whole] = await Promise.all([
    byId(store, ids.filter((id) => !bookings.has(id))), Promise.all(beyond.map((id) => listAll(store, 'roomNight', { where: { Booking: id } }))),
  ]);
  for (const [id, booking] of others) bookings.set(id, booking);
  beyond.forEach((id, i) => nights.set(id, whole[i].filter(stands)));
  return {
    held: Object.assign(held.sort((a, b) => cmp(a.Night, b.Night)), { capped: read.capped }), bookings, nightsOf: (id) => nights.get(id) ?? [], capped: read.capped || arriving.capped,
  };
}
