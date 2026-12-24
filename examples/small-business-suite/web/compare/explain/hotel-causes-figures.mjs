// Small sums for the models of the causes.
import { dec } from '../../engine/decimal.mjs';
import { dateOf } from './hotel-answer.mjs';
import { figure, isBelow } from './hotel-desk.mjs';

export const ZERO = dec(0);

let isUnrounded = false;
const toCentavo = (value) => dec(value).round(2);
/** Rounded to the centavo, but not within `unrounded`. */
export const cents = (value) => (isUnrounded ? dec(value) : toCentavo(value));
/** Cut off after the centavo, toward zero, but not within `unrounded`. */
export function cut(value) {
  if (isUnrounded) return dec(value);
  return isBelow(value) ? dec(value).abs().mul(100).floor().div(100).neg() : dec(value).mul(100).floor().div(100);
}
/** Works a model out with every digit, to see what part of a difference is only rounding. */
export function unrounded(work) {
  isUnrounded = true;
  try {
    return work();
  } finally {
    isUnrounded = false;
  }
}
export const isInCentavos = (value) => figure(value).eq(toCentavo(figure(value)));
/** What is less than half a centavo. */
export const isNothing = (value) => toCentavo(value).isZero();
/** The figure as it comes out of a division done in floating point. */
export const roughly = (value, rounded) => (isUnrounded ? value : rounded);

export const total = (values) => values.reduce((sum, value) => sum.add(figure(value)), ZERO);
export const least = (a, b) => (a.cmp(b) < 0 ? a : b);
export const most = (a, b) => (a.cmp(b) > 0 ? a : b);
export const uniqueBy = (rows, keyOf) => [...new Map(rows.map((row) => [JSON.stringify(keyOf(row)), row])).values()];
export const plain = (value) => figure(value).toFixed(2);
export const amounts = (rows) => total(rows.map((row) => row.amount));
export const isDuring = (date, { from, to }) => date >= from && date <= to;
const dayAfter = (day) => new Date(Date.parse(`${day}T00:00:00Z`) + 86400000).toISOString().slice(0, 10);
/** Whether a guest left at midnight sharp, right after the period. */
export const isJustAfter = (at, { to }) => dateOf(at) === dayAfter(to) && /^00:00(:00)?$/.test(String(at).slice(11));
export const endsMonth = (day) => dayAfter(day).endsWith('-01');

/** The part of a deduction that holds no VAT: as large as that of the charges it is taken from, each { free, taxed }. */
export function freeOf(amount, charges) {
  const free = total(charges.map((one) => one.free));
  const all = free.add(total(charges.map((one) => one.taxed)));
  return all.isZero() ? ZERO : amount.mul(free).div(all);
}

/** The earlier way has these rates fixed. */
const LAW_RATE = dec('0.80');
export const underLaw = (price) => ({ due: cents(figure(price).div('1.12').mul(LAW_RATE)), discount: cents(figure(price).div('1.12')).sub(cents(figure(price).div('1.12').mul(LAW_RATE))) });
