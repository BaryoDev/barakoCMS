// Exact decimals that store and print the same value .NET's System.Decimal does: a 96-bit whole
// number with 0 to 28 decimal places. Where a result does not fit, digits are dropped half to even,
// as System.Decimal does. round() is the only place that rounds half away from zero.

const MAX_SCALE = 28;
const LIMIT = 2n ** 96n;
const POWERS = Array.from({ length: 120 }, (_, i) => 10n ** BigInt(i));
const DECIMAL_TEXT = /^([+-]?)(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d+))?$/;

export class DecimalError extends Error {
  /** code is 'not-a-number', 'overflow' or 'division-by-zero'. */
  constructor(code, message) {
    super(message);
    this.name = 'DecimalError';
    this.code = code;
  }
}

const overflow = () => new DecimalError('overflow', 'the number is too large to hold exactly');
const power = n => (n < POWERS.length ? POWERS[n] : 10n ** BigInt(n));
const magnitude = n => (n < 0n ? -n : n);

function divideHalfEven(n, d) {
  const quotient = n / d;
  const twice = magnitude(n % d) * 2n;
  const up = twice > d || (twice === d && quotient % 2n !== 0n);
  return up ? quotient + (n < 0n ? -1n : 1n) : quotient;
}

function divideHalfAway(n, d) {
  const quotient = n / d;
  return magnitude(n % d) * 2n >= d ? quotient + (n < 0n ? -1n : 1n) : quotient;
}

/** Drops the fewest decimal places that make the number fit. */
function fit(coef, scale) {
  let drop = Math.max(0, scale - MAX_SCALE);
  while (magnitude(coef) / power(drop) >= LIMIT) drop++;
  if (drop > scale) throw overflow();
  if (drop === 0) return new Dec(coef, scale);

  const rounded = divideHalfEven(coef, power(drop));
  return magnitude(rounded) < LIMIT ? new Dec(rounded, scale - drop) : fit(rounded, scale - drop);
}

function withoutTrailingZeros(coef, scale) {
  while (scale > 0 && coef % 10n === 0n) {
    coef /= 10n;
    scale--;
  }
  return new Dec(coef, scale);
}

/** Where System.Decimal gives a zero product as 0 rather than 0.00: only the printed places differ. */
function losesZeroPlaces(a, b, product, scale) {
  const bothShort = magnitude(a.coef) < 2n ** 32n && magnitude(b.coef) < 2n ** 32n;
  return bothShort ? scale >= MAX_SCALE + 19 : product === 0n;
}

function aligned(a, b) {
  const scale = Math.max(a.scale, b.scale);
  return [a.coef * power(scale - a.scale), b.coef * power(scale - b.scale), scale];
}

export class Dec {
  constructor(coef, scale) {
    this.coef = coef;
    this.scale = scale;
    Object.freeze(this);
  }

  add(other) {
    const [a, b, scale] = aligned(this, dec(other));
    return fit(a + b, scale);
  }

  sub(other) {
    return this.add(dec(other).neg());
  }

  mul(other) {
    const by = dec(other);
    const product = this.coef * by.coef;
    const scale = this.scale + by.scale;
    return losesZeroPlaces(this, by, product, scale) ? new Dec(0n, 0) : fit(product, scale);
  }

  div(other) {
    const by = dec(other);
    if (by.isZero()) throw new DecimalError('division-by-zero', 'a number cannot be divided by zero');

    const sign = by.coef < 0n ? -1n : 1n;
    const divisor = by.coef * sign;
    const start = this.scale - by.scale;
    const least = Math.max(0, start);
    const whole = this.coef * sign * power(least - start);
    if (whole % divisor === 0n) return fit(whole / divisor, least);
    if (magnitude(whole) / divisor >= LIMIT) throw overflow();

    let scale = MAX_SCALE;
    while (magnitude(whole) * power(scale - least) / divisor >= LIMIT) scale--;
    const quotient = fit(divideHalfEven(whole * power(scale - least), divisor), scale);
    return withoutTrailingZeros(quotient.coef, quotient.scale);
  }

  neg() {
    return new Dec(-this.coef, this.scale);
  }

  abs() {
    return this.coef < 0n ? this.neg() : this;
  }

  /** -1, 0 or 1. 1.5 and 1.50 are equal. */
  cmp(other) {
    const [a, b] = aligned(this, dec(other));
    return a < b ? -1 : a > b ? 1 : 0;
  }

  eq(other) {
    return this.cmp(other) === 0;
  }

  min(...others) {
    return others.map(dec).reduce((least, x) => (x.cmp(least) < 0 ? x : least), this);
  }

  max(...others) {
    return others.map(dec).reduce((most, x) => (x.cmp(most) > 0 ? x : most), this);
  }

  isZero() {
    return this.coef === 0n;
  }

  /** Half away from zero. A number with fewer places is left as it is, so 1.5 does not become 1.50. */
  round(places = 0) {
    checkPlaces(places);
    if (this.scale <= places) return this;
    return new Dec(divideHalfAway(this.coef, power(this.scale - places)), places);
  }

  floor() {
    const whole = this.coef / power(this.scale);
    const below = this.coef < 0n && this.coef % power(this.scale) !== 0n;
    return new Dec(below ? whole - 1n : whole, 0);
  }

  ceiling() {
    return this.neg().floor().neg();
  }

  /** Text with exactly this many places, rounded half away from zero. */
  toFixed(places = 0) {
    const { coef, scale } = this.round(places);
    return new Dec(coef * power(places - scale), places).toString();
  }

  toNumber() {
    return Number(this.toString());
  }

  /** Every place the number carries, trailing zeros included: 1.50 stays '1.50'. */
  toString() {
    const digits = magnitude(this.coef).toString().padStart(this.scale + 1, '0');
    const point = digits.length - this.scale;
    const sign = this.coef < 0n ? '-' : '';
    return sign + digits.slice(0, point) + (this.scale > 0 ? `.${digits.slice(point)}` : '');
  }

  toJSON() {
    return this.toNumber();
  }
}

function checkPlaces(places) {
  if (!Number.isInteger(places) || places < 0 || places > MAX_SCALE) {
    throw new RangeError(`places is a whole number from 0 to ${MAX_SCALE}`);
  }
}

function parse(text) {
  const match = DECIMAL_TEXT.exec(text);
  const digits = match ? match[2] + (match[3] ?? '') : '';
  if (digits === '') throw new DecimalError('not-a-number', 'this text is not a decimal number');

  const coef = BigInt(digits) * (match[1] === '-' ? -1n : 1n);
  const scale = (match[3] ?? '').length - Number(match[4] ?? 0);
  if (coef === 0n) return new Dec(0n, Math.min(Math.max(scale, 0), MAX_SCALE));
  if (digits.length - scale > 400) throw overflow();
  if (scale - digits.length > 400) return new Dec(0n, MAX_SCALE);
  return scale < 0 ? fit(coef * power(-scale), 0) : fit(coef, scale);
}

/** A Dec from a Dec, a number (read as its shortest decimal text, so 0.1 is exactly 0.1), a BigInt or decimal text. */
export function dec(x) {
  if (x instanceof Dec) return x;
  if (typeof x === 'string') return parse(x.trim());
  if (typeof x === 'bigint') return fit(x, 0);
  if (typeof x === 'number') {
    if (!Number.isFinite(x)) throw new DecimalError('not-a-number', `${x} is not an amount`);
    return parse(String(x));
  }
  throw new DecimalError('not-a-number', `a decimal cannot be made from ${x === null ? 'null' : typeof x}`);
}

function biasedExponent(x) {
  const view = new DataView(new ArrayBuffer(8));
  view.setFloat64(0, x);
  return (view.getUint32(0) >>> 20) & 0x7ff;
}

/**
 * A binary fraction cut to 15 significant digits, which is what a .NET cast from double to decimal
 * gives. Only for a quantity that .NET itself works out as a double, such as the hours in a time
 * span. Anything read from data goes through dec().
 */
export function decFromBinary(x) {
  if (!Number.isFinite(x)) throw new DecimalError('not-a-number', `${x} is not an amount`);

  const size = Math.abs(x);
  const exponent = biasedExponent(size) - 1022;
  if (exponent < -94) return new Dec(0n, 0);
  if (exponent > 96) throw overflow();

  let places = Math.min(14 - ((exponent * 19728) >> 16), MAX_SCALE);
  if (places === -1 && size < 1e15) places = 0;
  let scaled = places >= 0 ? size * Number(`1e${places}`) : size / Number(`1e${-places}`);
  if (scaled < 1e14 && places < MAX_SCALE) {
    scaled *= 10;
    places++;
  }

  const mantissa = nearestEven(scaled) * (x < 0 ? -1n : 1n);
  if (mantissa === 0n) return new Dec(0n, 0);
  return places < 0 ? fit(mantissa * power(-places), 0) : withoutTrailingZeros(mantissa, places);
}

function nearestEven(x) {
  const below = Math.floor(x);
  const rest = x - below;
  const whole = BigInt(below);
  return rest > 0.5 || (rest === 0.5 && whole % 2n === 1n) ? whole + 1n : whole;
}
