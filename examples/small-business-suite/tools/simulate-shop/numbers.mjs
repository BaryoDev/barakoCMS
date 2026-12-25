// Days, chance and whole numbers. Nothing here comes from the suite: money is in centavos, quantities in thousandths, unit costs in ten-thousandths.

const DAY_MS = 86400000;
export const plus = (day, n) => new Date(Date.parse(`${day}T00:00:00Z`) + n * DAY_MS).toISOString().slice(0, 10);
export const daysFrom = (a, b) => Math.round((Date.parse(b) - Date.parse(a)) / DAY_MS);
export const monthOf = (day) => day.slice(0, 7);
export const weekday = (day) => new Date(`${day}T00:00:00Z`).getUTCDay();
export const mondayOf = (day) => plus(day, -((weekday(day) + 6) % 7));
export const lastDayOf = (month) => plus(`${plus(`${month}-28`, 5).slice(0, 7)}-01`, -1);

export const cents = (amount) => Math.round(Number(amount ?? 0) * 100);
export const pesos = (amount) => amount / 100;
export const thousandths = (qty) => Math.round(Number(qty ?? 0) * 1000);
export const units = (qty) => qty / 1000;
export const sum = (rows, of = (row) => row) => rows.reduce((total, row) => total + of(row), 0);

/** num / den in whole numbers, a half going away from zero. Large ones are worked out in full. */
export function share(num, den) {
  const isLess = (num < 0) !== (den < 0);
  const [a, b] = [Math.abs(num), Math.abs(den)];
  const whole = Number.isSafeInteger(2 * a + b) ? Math.floor((2 * a + b) / (2 * b)) : Number((2n * BigInt(a) + BigInt(b)) / (2n * BigInt(b)));
  return isLess ? 0 - whole : whole;
}

/** a * b / den, the product exact however large it is. */
export function partOf(a, b, den) {
  const product = a * b;
  if (Number.isSafeInteger(product)) return share(product, den);
  const big = BigInt(a) * BigInt(b);
  const [n, d] = [big < 0n ? -big : big, BigInt(Math.abs(den))];
  const whole = Number((2n * n + d) / (2n * d));
  return (big < 0n) !== (den < 0) ? 0 - whole : whole;
}

/** What `now` of `of` pieces come to when `before` were counted already, so that all parts together are the whole amount. */
export const nextPart = (amount, of, before, now) => partOf(amount, before + now, of) - partOf(amount, before, of);

/** Repeatable chance: its whole state is one number, so a saved run goes on as if it had never stopped. */
export class Chance {
  constructor(state) {
    this.state = state >>> 0;
  }

  next() {
    this.state = (this.state + 0x6d2b79f5) >>> 0;
    let t = Math.imul(this.state ^ (this.state >>> 15), this.state | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  }

  is(share_) {
    return this.next() < share_;
  }

  from(low, high) {
    return low + Math.floor(this.next() * (high - low + 1));
  }

  one(list) {
    return list[Math.floor(this.next() * list.length)];
  }

  some(list, count) {
    return list.map((value) => [this.next(), value]).sort((a, b) => a[0] - b[0]).slice(0, count).map(([, value]) => value);
  }

  /** weights: [[value, weight]] */
  weighted(weights) {
    let left = this.next() * sum(weights, ([, weight]) => weight);
    for (const [value, weight] of weights) if ((left -= weight) < 0) return value;
    return weights.at(-1)[0];
  }

  id() {
    const hex = Array.from({ length: 4 }, () => Math.floor(this.next() * 4294967296).toString(16).padStart(8, '0')).join('');
    return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-4${hex.slice(13, 16)}-a${hex.slice(17, 20)}-${hex.slice(20)}`;
  }
}
