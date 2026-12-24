// How the earlier front desk rounded what it had divided in floating point.
import { dec } from '../../engine/decimal.mjs';

/** Times 100, cut to a whole number, one more when half or more was cut off. An exact half can be held as slightly less and then stays below. */
export function halfUpInBinary(value) {
  const cents = value * 100;
  const whole = Math.trunc(cents);
  return dec((Math.abs(cents - whole) >= 0.5 ? whole + Math.sign(cents) : whole) / 100);
}

/** Income without its VAT. */
export const netInBinary = (gross) => halfUpInBinary(gross.toNumber() / 1.12);

/** The part of the seniors in a price without VAT, and their discount on it. */
export const seniorInBinary = (withoutVat, seniors, guests, rate) => halfUpInBinary(withoutVat.toNumber() * (seniors / guests) * rate);
