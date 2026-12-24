// What was known on a business day. Every night, charge and change of a booking keeps the day it was written on, so a report of a finished
// day can leave out what came later, and never changes.
import { create, dayOf, nowText, today, transition } from './common.mjs';

export const holdNight = (ctx, id, data) => create('roomNight', id, { ...data, MadeOn: today(ctx) });
export function releaseNight(ctx, night) {
  nightsOf(ctx).set(night.id, night);
  return transition(night.id, 'Release', { EndedOn: today(ctx) });
}

// The charges and nights a command already read, for the check of its steps at the end.
const lines = new WeakMap();
const nights = new WeakMap();
const kept = (all) => (ctx) => all.get(ctx) ?? all.set(ctx, new Map()).get(ctx);
export const linesOf = kept(lines);
export const nightsOf = kept(nights);

/** One change of a booking, with the list of all its changes so far. `on` is the business day it counts for. */
export function changeState(ctx, booking, name, state, data, on = today(ctx)) {
  return transition(booking.id, name, { ...data, History: [...(booking.History ?? []), { state, on, at: nowText(ctx) }] });
}

const ENDED = new Set(['Released', 'Voided']);

/** Whether a night or a charge stood at the end of this day. One without a day was copied in from elsewhere and counts as always known. */
export const stoodOn = (row, date) => (row.MadeOn ?? '') <= date && !(ENDED.has(row.state) && (row.EndedOn ?? '') <= date);

/** The booking as it was at the end of this day. */
export function bookingOn(booking, date) {
  const { state, at, on } = (booking.History ?? withoutHistory(booking)).findLast((change) => change.on <= date) ?? { state: 'Reserved' };
  // What later changes write over is left out, because its value on that day is not known any more.
  const { History, Key, Staying, RoomTaken, BalanceNote, EndReason, ActualIn, IdShown, ...kept } = booking;
  const came = ['InHouse', 'CheckedOut'].includes(state);
  return { ...kept, ...(came && { ActualIn, IdShown }), state, ActualOut: state === 'CheckedOut' ? at : undefined, leftOn: state === 'CheckedOut' ? on : null };
}

function withoutHistory({ state, ActualIn, ActualOut }) {
  if (['Cancelled', 'NoShow'].includes(state)) return [{ state, on: '' }];
  return [ActualIn && { state: 'InHouse', on: dayOf(ActualIn), at: ActualIn }, state === 'CheckedOut' && { state, on: dayOf(ActualOut), at: ActualOut }].filter(Boolean);
}

/** A bill as it was at the end of this day, from everything ever written on it. */
export const rowsOn = ({ booking, lines, payments, nights }, date) => ({
  booking: bookingOn(booking, date), payments: payments.filter((p) => p.BusinessDate <= date),
  lines: lines.filter((line) => stoodOn(line, date)).map((line) => ({ ...line, state: 'Posted' })), nights: nights.filter((night) => stoodOn(night, date)),
});
