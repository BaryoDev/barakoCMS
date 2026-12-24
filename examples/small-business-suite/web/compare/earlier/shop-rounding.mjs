// Where the earlier till and stock method rounded an amount or cut off its decimals. All of it is here, so the same working can also be done without
// any of it: what then comes out different is the part of a difference that is only rounding.
import { dec, decFromBinary } from '../../engine/decimal.mjs';

let isExact = false;

/** Does `work` with nothing rounded and nothing cut off, the figures it shows included. */
export function exactly(work) {
  isExact = true;
  try {
    return work();
  } finally {
    isExact = false;
  }
}

export const isUnrounded = () => isExact;
export const rounded = (value, places = 2) => (isExact ? dec(value) : dec(value).round(places));
export const money = (value) => (isExact ? dec(value).toString() : dec(value).toFixed(2));

/** Saved figures had two decimals, and any more were cut off. */
export function cut(value) {
  if (isExact) return dec(value);
  const cents = dec(value).mul(100);
  return (cents.cmp(0) < 0 ? cents.ceiling() : cents.floor()).div(100);
}

/** Halves go to the even number. */
export function wholePeso(value) {
  if (isExact) return dec(value);
  const below = dec(value).floor();
  const half = dec(value).sub(below).cmp('0.5');
  const isOdd = below.coef % 2n !== 0n;
  return half > 0 || (half === 0 && isOdd) ? below.add(1) : below;
}

/**
 * Two decimals the way the old runtime rounded a binary number: times 100, half or more away from zero. A price such as 3.50 has a VAT of exactly
 * 0.375, which is held as slightly less, so it becomes 0.37.
 */
export function roundBinary(value) {
  if (isExact) return decFromBinary(value);
  const cents = value * 100;
  const whole = Math.trunc(cents);
  return dec((Math.abs(cents - whole) >= 0.5 ? whole + Math.sign(cents) : whole) / 100);
}

/** The slip had room for five characters in the price and in the amount of a line, the comma counted: 1,120.00 came out as 1,120 and 12,345.00 as 12,34. */
export function slipFigure(value) {
  if (isExact) return money(value);
  const [whole, cents] = money(value).split('.');
  return money(`${whole.replace(/\B(?=(\d{3})+$)/g, ',')}.${cents}`.slice(0, 5).replaceAll(',', ''));
}
