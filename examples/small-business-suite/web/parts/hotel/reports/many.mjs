// Reads what belongs to many bookings with a few lists over a range of days, because a request for each booking is slow on a server.
// Whatever a range cannot be sure to hold is still asked for by booking, so the answer is the same as reading them one at a time.
import { MOST_READ, addDays, cmp, countOf, dayOf, flat, folioOf, listAll, stayOf } from '../commands/common.mjs';
import { countStillIn, stillIn } from '../../../engine/still-in.mjs';
import { rowsOn, stoodOn } from '../commands/history.mjs';
import { byId, groupBy } from './reading.mjs';

const FEW = 12;
/** Stays longer than this around the days asked for are read on their own. */
const AROUND = 5;
/** How far the business day may be behind the clock before a charge could be missed. */
const BEHIND = 7;
/** A stay that moved can begin later than the day it moved to, when its first room was given up afterwards. It is looked for this many days. */
const GIVEN_UP = 100;
/** How many entries come with one request. */
const A_PAGE = 100;
const isHeld = (night) => night.state === 'Held';

/**
 * Entries of one type by booking: Map id -> rows. startOf(booking) is the first day an entry of it can have, or null when that is not known.
 * The few that start long before the others are read on their own, so that one old booking does not stretch the range for all. A range that holds more
 * than reading each booking would take, as for the guests of years ago, is not read at all.
 */
async function rowsOf(store, type, field, bookings, { startOf, until, isWhole = () => true }) {
  const starts = bookings.map(startOf).filter(Boolean).sort();
  const from = bookings.length > FEW ? starts[Math.min(FEW, Math.floor(starts.length / 10))] : undefined;
  const where = { [field]: { gte: from, ...(until && { lte: until }) } };
  const isShort = from !== undefined && await countOf(store, type, where) <= Math.min(MOST_READ, bookings.length * A_PAGE);
  const rows = groupBy(isShort ? await listAll(store, type, { where }) : [], 'Booking');
  const isSure = (booking) => isShort && startOf(booking) !== null && startOf(booking) >= from && isWhole(rows.get(booking.id) ?? []);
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
 * The bookings that got other dates before the guest came: Map id -> the first days it moved to. The dates on the booking stay the first ones, and one
 * night of each move is marked. A server with an older package does not know the mark and has none of them.
 */
async function movedOnes(store) {
  try {
    const marks = groupBy(await listAll(store, 'roomNight', { where: { MovedTo: { gte: '2000-01-01' } } }), 'Booking');
    return new Map([...marks].map(([id, nights]) => [id, nights.map((night) => night.MovedTo)]));
  } catch (error) {
    if (error.status === 400) return new Map();
    throw error;
  }
}

/** Bookings that arrive in the range { from, to }, either may be left out, each with the dates it has now. `where` and `state` narrow them down further. */
export async function arrivingBookings(store, { from, to }, { where = {}, state } = {}) {
  const Arrival = { ...(from && { gte: from }), ...(to && { lte: to }) };
  const [booked, moved] = await Promise.all([listAll(store, 'booking', { where: { ...where, ...((from || to) && { Arrival }) }, state }), movedOnes(store)]);
  const known = new Map(booked.map((booking) => [booking.id, booking]));
  const comes = (day) => (!from || day >= addDays(from, -GIVEN_UP)) && (!to || day <= to);
  const ids = [...moved.keys()].filter((id) => known.has(id) || ((from || to) && moved.get(id).some(comes)));
  const [found, nights] = await Promise.all([byId(store, ids.filter((id) => !known.has(id))), Promise.all(ids.map((id) => listAll(store, 'roomNight', { where: { Booking: id }, state: 'Held' })))]);
  const fits = (booking) => (!state || booking.state === state) && Object.entries(where).every(([name, value]) => booking[name] === value);
  const now = ids.map((id, i) => {
    const booking = known.get(id) ?? found.get(id);
    const { arrival, departure } = stayOf(folioOf({ booking, lines: [], payments: [], nights: nights[i] }));
    return { ...booking, Arrival: arrival, Departure: departure };
  }).filter((booking) => fits(booking) && (!from || booking.Arrival >= from) && (!to || booking.Arrival <= to));
  return [...booked.filter((booking) => !moved.has(booking.id)), ...now];
}

/** The server cannot be asked for a state or for an empty field, so what has any value is asked for as "not this". */
export const HAS_VALUE = { ne: 'no value at all' };
/** Each booking has one of three marks: `Staying` is true from check-in to check-out and false afterwards, and one that was cancelled or not used has a reason. */

const RESERVED = { state: 'Reserved', ended: [{ Staying: true }, { Staying: false }, { EndReason: HAS_VALUE }] };

/** Every reserved booking, however old. */
export const reservedBookings = async (store, where = {}) => (await stillIn(store, 'booking', { where, ...RESERVED })).map(flat);

/** How long a booking that nobody came for stays on the lists of the desk. */
export const LATE_DAYS = 60;

/**
 * The bookings that can still change: guests in house, and those reserved whose stay is not over for longer than LATE_DAYS. `forgotten` says how many more
 * are reserved from before that. The dates are the first ones.
 */
export async function openBookings(store, day) {
  const since = addDays(day, -LATE_DAYS);
  const [inside, near, moved, reserved] = await Promise.all([
    listAll(store, 'booking', { where: { Staying: true } }), listAll(store, 'booking', { where: { Departure: { gte: since } } }), movedOnes(store), countStillIn(store, 'booking', RESERVED),
  ]);
  const known = new Set(near.map((booking) => booking.id));
  const later = [...moved].filter(([id, days]) => !known.has(id) && days.some((to) => to >= since)).map(([id]) => id);
  const waiting = [...near, ...(await byId(store, later)).values()].filter((booking) => booking.state === 'Reserved');
  return Object.assign([...inside, ...waiting], { forgotten: Math.max(0, reserved - waiting.length) });
}

/**
 * Whole folios of these bookings, which are already read: Map id -> folio. No night of a booking is before its arrival, unless it moved. With asOf they are as they
 * were at the end of that day.
 */
export async function foliosOf(store, bookings, { asOf } = {}) {
  const each = [...new Map(bookings.map((booking) => [booking.id, booking])).values()];
  const last = each.map((b) => b.Departure).sort().at(-1);
  const until = last && addDays(last, AROUND);
  const moved = each.length > FEW ? await movedOnes(store) : new Map();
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
    listAll(store, 'roomNight', { where: { Night: { gte: first, lte: last } } }), listAll(store, 'booking', { where: { Arrival: { gte: first, lte: to } } }),
  ]);
  const near = read.filter(stands);
  const held = near.filter((n) => n.Night >= from && n.Night <= to);
  const guests = held.filter((n) => n.Hold === 'Guest');
  const nights = groupBy(near.filter((n) => n.Booking), 'Booking');
  const ids = [...new Set(guests.map((n) => n.Booking))];
  const bookings = new Map(arriving.map((b) => [b.id, b]));
  // The nights of one stay follow each other, so only one that reaches the edge can go on beyond it.
  const beyond = ids.filter((id) => nights.get(id).some((n) => n.Night === first || n.Night === last));
  const [others, whole] = await Promise.all([
    byId(store, ids.filter((id) => !bookings.has(id))), Promise.all(beyond.map((id) => listAll(store, 'roomNight', { where: { Booking: id } }))),
  ]);
  for (const [id, booking] of others) bookings.set(id, booking);
  beyond.forEach((id, i) => nights.set(id, whole[i].filter(stands)));
  return { held: held.sort((a, b) => cmp(a.Night, b.Night)), bookings, nightsOf: (id) => nights.get(id) ?? [] };
}
