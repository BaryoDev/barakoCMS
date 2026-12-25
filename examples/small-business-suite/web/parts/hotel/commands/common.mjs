// What every hotel command and report needs: exact money, days, reading one booking's folio, and errors a clerk can act on.
import { dec } from '../../../engine/decimal.mjs';
import { CommandError } from '../../../engine/errors.mjs';
import { addDays, dayOf, isDay, showDate } from '../../../shell/dates.mjs';

export { CommandError, dec };
export { addDays, daysBetween, dayOf, eachDay, isDay, showDate } from '../../../shell/dates.mjs';

export const STEP_LIMIT = 100;
/** The most entries one list reads. A list that grows with the years must ask for less than all of it long before this. */
export const MOST_READ = 50_000;
export const ZERO = dec(0);

export const fail = (message, field) => { throw new CommandError(message, { field }); };
export const isBlank = (value) => value === null || value === undefined || value === '';
export const orZero = (value) => (isBlank(value) ? ZERO : dec(value));
export const sumOf = (rows, field) => rows.reduce((total, row) => total.add(orZero(typeof field === 'function' ? field(row) : row[field])), ZERO);
export const stored = (value) => dec(value).round(2).toNumber();
export const peso = (value) => {
  const [whole, cents] = dec(value).abs().toFixed(2).split('.');
  return `${dec(value).cmp(0) < 0 ? '-' : ''}PHP ${whole.replace(/\B(?=(\d{3})+$)/g, ',')}.${cents}`;
};

/** A number a person typed, or null when nothing was. */
export function numberFrom(value, field, name = 'The amount') {
  if (isBlank(value)) return null;
  try {
    return dec(typeof value === 'string' ? value.replaceAll(',', '').trim() : value);
  } catch {
    return fail(`${name} is not a number.`, field);
  }
}

export function amountFrom(value, field = 'amount', name = 'The amount') {
  const amount = numberFrom(value, field, name);
  if (!amount) return null;
  if (!amount.eq(amount.round(2))) fail(`${name} can have only two decimals.`, field);
  return amount;
}

export function countFrom(value, field, name) {
  const count = numberFrom(value, field, name);
  if (count && !count.eq(count.floor())) fail(`${name} must be a whole number.`, field);
  return count ? count.toNumber() : null;
}

export const flat = (entry) => ({ ...entry.data, id: entry.id, state: entry.state, createdAt: entry.createdAt });
export const today = (ctx) => ctx.businessDate ?? dayOf(ctx.now);
/** After midnight the clock is a day ahead of a shift that is still open, and that night has been slept. */
export const clockDay = (ctx) => later(today(ctx), dayOf(ctx.now));
export const nowText = (ctx) => new Date(ctx.now).toISOString();
export const reasonOf = (input, what) => String(input.reason ?? input.note ?? '').trim() || fail(`Write the reason for ${what}.`, 'reason');
export const later = (a, b) => (a > b ? a : b);
export const dayText = (day) => showDate(day, 'short');
/** For what is kept: a note is read years later, so it says the year. */
export const datedText = (day) => showDate(day, 'plain');

export function dayFrom(value, field, name) {
  if (!isDay(value)) fail(`Choose the ${name} date.`, field);
  return value;
}

export const create = (contentType, id, data) => ({ op: 'create', contentType, id, data: withoutBlanks(data) });
export const transition = (id, name, data = {}) => ({ op: 'transition', id, transition: name, data: withoutBlanks(data) });
const withoutBlanks = (data) => Object.fromEntries(Object.entries(data).filter(([, value]) => !isBlank(value)));

export function command(ctx, steps, result, tooMany = 'This is too much for one step. Do it in smaller parts.') {
  if (steps.length > STEP_LIMIT) fail(tooMany);
  return { steps, key: ctx.id(), result: { warnings: [], ...result }, tooMany };
}

/** Every entry that fits. When there are more than can be read it fails: a part of them would give amounts that are wrong, and nobody would see it. */
export async function listAll(store, type, query = {}) {
  const found = await listSome(store, type, { limit: MOST_READ, ...query });
  if (found.capped) throw cutOff(store.definition(type)?.displayName ?? type, found.fromDevice);
  return found;
}

function cutOff(name, onDevice) {
  const error = new CommandError(onDevice ? 'This device has no connection and does not hold all the entries this needs. Try again when it is connected.'
    : `There are more entries under "${name}" than can be read at once, so nothing is shown: a part of them would give wrong amounts.`);
  return Object.assign(error, { cutOff: true, onDevice: Boolean(onDevice) });
}

/** The newest entries, at most `limit` of them. `capped` is true when there are more, and `total` says how many. For a list that says so itself. */
export async function listSome(store, type, query) {
  const rows = await store.list(type, query);
  return Object.assign(rows.map(flat), { total: rows.total, capped: Boolean(rows.capped), fromDevice: Boolean(rows.fromDevice) });
}

/** How many entries there are, voided ones included. */
export const countOf = async (store, type, where) => (await store.list(type, { where, limit: 1 })).total;

export async function getOne(store, type, id, missing, field) {
  const entry = id ? await store.get(id) : null;
  if (!entry || (entry.type && entry.type.toLowerCase() !== type.toLowerCase())) fail(missing, field);
  return flat(entry);
}

export const getBooking = (store, id) => getOne(store, 'booking', id, 'Choose a booking first.', 'booking');

const STATE_WORDS = { Reserved: 'not checked in yet', InHouse: 'checked in', CheckedOut: 'checked out', Cancelled: 'cancelled', NoShow: 'marked as a no show' };

export function mustBe(booking, states, todo = '') {
  if (!states.includes(booking.state)) fail(`This booking is ${STATE_WORDS[booking.state] ?? booking.state}. ${todo}`.trim(), 'booking');
}

const APPROVERS = new Set(['owner', 'supervisor', 'admin', 'superadmin']);

/** Only the owner and supervisors may reopen a booking, so without a role in ctx that permission is the one to ask about. */
export function mayApprove(store, ctx) {
  const roles = [ctx.user?.role, ...(ctx.user?.roles ?? [])].filter(Boolean);
  if (roles.length > 0) return roles.some((role) => APPROVERS.has(String(role).toLowerCase()));
  return Boolean(store.can?.('transition', 'booking', 'Reopen'));
}

/** Everything on one booking. */
export async function loadFolio(store, bookingId) {
  const where = { Booking: bookingId };
  const [booking, lines, payments, nights] = await Promise.all([
    getBooking(store, bookingId), listAll(store, 'folioLine', { where }), listAll(store, 'payment', { where }),
    listAll(store, 'roomNight', { where, state: 'Held' }),
  ]);
  return folioOf({ booking, lines, payments, nights });
}

/** Voided entries are kept apart so that no total can pick them up. */
export function folioOf({ booking, lines, payments, nights }) {
  const posted = (rows) => rows.filter((row) => row.state === 'Posted');
  const voided = (rows) => rows.filter((row) => row.state === 'Voided');
  const halls = new Set(lines.filter((line) => line.Kind === 'Function').map((line) => line.RoomNight));
  return {
    booking, allPayments: payments,
    lines: posted(lines).sort(byDay), payments: posted(payments).sort((a, b) => (a.Seq ?? 0) - (b.Seq ?? 0)),
    voided: { lines: voided(lines), payments: voided(payments) },
    nights: nights.map((n) => ({ ...n, isDay: halls.has(n.id) })).sort((a, b) => cmp(a.Night, b.Night) || cmp(a.Room, b.Room)),
  };
}

export const cmp = (a, b) => (a < b ? -1 : a > b ? 1 : 0);
export function groupBy(rows, keyOf) {
  const groups = new Map();
  for (const row of rows) {
    const key = typeof keyOf === 'function' ? keyOf(row) : row[keyOf];
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(row);
  }
  return groups;
}

const byDay = (a, b) => cmp(a.BusinessDate, b.BusinessDate) || cmp(a.Night ?? '', b.Night ?? '');

/** The name of the event: of the booking, or the one given with a hall that was added later. */
export const eventNameOf = ({ booking, nights }) => booking.EventName || nights.find((night) => night.isDay && night.Note)?.Note || '';

/** The nights that are slept. A function room is held by the day, and counts here only when the booking has nothing else. */
export function sleptIn(nights) {
  const slept = nights.filter((n) => !n.isDay);
  return slept.length > 0 ? slept : nights;
}

/** The first night between the first and the last on which nobody of this stay has a room, or nothing. */
export function openDay(nights) {
  const days = [...new Set(sleptIn(nights).map((n) => n.Night))].sort();
  const next = days.find((day, i) => i < days.length - 1 && days[i + 1] !== addDays(day, 1));
  return next && addDays(next, 1);
}

/** The dates really held. A booking with no nights left (cancelled) shows the dates first booked. */
export function stayOf({ booking, nights }) {
  if (nights.length === 0) return { arrival: booking.Arrival, departure: booking.Departure, count: 0 };
  const days = nights.map((n) => n.Night).sort();
  const planned = later(addDays(sleptIn(nights).map((n) => n.Night).sort().at(-1), 1), days.at(-1));
  // Someone who comes and goes on one day leaves before the night they paid for is over.
  const left = booking.state === 'CheckedOut' && booking.ActualOut ? dayOf(booking.ActualOut) : planned;
  return { arrival: days[0], departure: left < planned ? later(left, days[0]) : planned, count: nights.length };
}
