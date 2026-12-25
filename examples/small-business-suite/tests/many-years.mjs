// A hotel with years behind it, put into the store directly: entries as commands would have left them, thousands in a moment.
import { Hotel, day } from './hotel-helper.mjs';

export const cents = (amount) => Math.round(amount * 100);

export class OldHotel {
  #made = 0;
  #put = [];

  static async open() {
    const old = new OldHotel();
    old.hotel = await Hotel.open();
    old.customer = old.#entry('customer', 'Active', day(-4000), { LastName: 'Sample', FirstName: 'Guest' });
    return old;
  }

  get store() {
    return this.hotel.store;
  }

  /** Every entry is a moment later than the one before it, as the server has them. */
  #entry(type, state, on, data) {
    const at = new Date(Date.parse(`${on}T01:00:00Z`) + (this.#made++ % 80_000)).toISOString();
    const id = crypto.randomUUID();
    this.#put.push({ id, type, state, status: 'Published', data, createdAt: at, updatedAt: at, createdBy: this.hotel.ctx.user.id, lastModifiedBy: this.hotel.ctx.user.id, version: 1 });
    return id;
  }

  booking({ made, arrival, departure, state = 'CheckedOut', ended = departure, ...more }) {
    const came = ['InHouse', 'CheckedOut'].includes(state);
    const change = (name, on) => ({ state: name, on, at: `${on}T03:00:00Z` });
    return this.#entry('booking', state, made ?? arrival, {
      Number: `B-${this.#made}`, Customer: this.customer, GuestName: `Guest ${this.#made}`, Arrival: arrival, Departure: departure, Adults: 1, Source: 'WalkIn',
      ...(came && { ActualIn: `${arrival}T03:00:00Z`, Staying: state === 'InHouse' }), ...(state === 'CheckedOut' && { ActualOut: `${ended}T03:00:00Z` }), ...(['Cancelled', 'NoShow'].includes(state) && { EndReason: 'Did not come' }),
      History: [came && change('InHouse', arrival), !['InHouse', 'Reserved'].includes(state) && change(state, ended)].filter(Boolean), ...more,
    });
  }

  charge(booking, on, amount, { made = on, voided, ...more } = {}) {
    return this.#entry('folioLine', voided ? 'Voided' : 'Posted', made, {
      Booking: booking, Kind: 'Room', BusinessDate: on, Night: on, MadeOn: made, Description: 'Room', Qty: 1, UnitPrice: amount, Gross: amount, LineTotal: amount, VatableSales: amount, ExemptSales: 0, VatAmount: 0, ServiceCharge: 0,
      ...(voided && { EndedOn: voided, VoidReason: 'Mistake' }), ...more,
    });
  }

  pay(booking, on, amount, { kind = 'Payment', means = 'Cash', voided, ...more } = {}) {
    return this.#entry('payment', voided ? 'Voided' : 'Posted', on, {
      Booking: booking, Customer: this.customer, Kind: kind, MethodKind: means, Method: this.hotel.ids[means], Amount: amount, BusinessDate: on, PaidAt: `${on}T04:00:00Z`, ...(voided && { VoidReason: 'Mistake' }), ...more,
    });
  }

  night(booking, on, more = {}) {
    return this.#entry('roomNight', 'Held', more.MadeOn ?? on, { Room: this.hotel.ids['101'], Night: on, Booking: booking, Hold: 'Guest', MadeOn: on, ...more });
  }

  async save() {
    await this.store.adopt({ put: this.#put.splice(0) });
    return this;
  }
}

/** The ledger as a plain count gives it, from all entries there are: { balance, depositHeld, bills } in cents. */
export async function plainCount(store, date) {
  const [lines, payments] = await Promise.all(['folioLine', 'payment'].map(async (type) => (await store.list(type, { limit: Infinity })).filter((entry) => entry.state === 'Posted' && entry.data.BusinessDate <= date && entry.data.Booking)));
  const bills = new Map();
  const add = (id, balance, deposit) => { const held = bills.get(id) ?? [0, 0]; bills.set(id, [held[0] + balance, held[1] + deposit]); };
  for (const { data } of lines) add(data.Booking, cents(data.LineTotal), 0);
  const effect = { Payment: [-1, 0], Refund: [1, 0], Deposit: [0, 1], DepositReturn: [0, -1], DepositUse: [-1, -1], OnAccount: [0, 0] };
  for (const { data } of payments) add(data.Booking, ...effect[data.Kind].map((sign) => sign * cents(data.Amount)));
  const open = [...bills].filter(([, amounts]) => amounts.some((amount) => amount !== 0)).sort(([a], [b]) => (a < b ? -1 : 1));
  return { bills: open, balance: open.reduce((sum, [, [balance]]) => sum + balance, 0), depositHeld: open.reduce((sum, [, [, held]]) => sum + held, 0) };
}

export const asCount = ({ rows, totals }) => ({
  bills: rows.map((row) => [row.booking, [cents(row.balance), cents(row.depositHeld)]]).sort(([a], [b]) => (a < b ? -1 : 1)), balance: cents(totals.balance), depositHeld: cents(totals.depositHeld),
});

/** What a store was asked: how many lists, and how many entries came back. */
export function watched(store) {
  const seen = { lists: 0, entries: 0 };
  const watching = new Proxy(store, { get(target, name) {
    const own = target[name];
    if (name === 'seen') return seen;
    if (name !== 'list') return typeof own === 'function' ? own.bind(target) : own;
    return async (...asked) => { const found = await target.list(...asked); seen.lists += 1; seen.entries += found.length; return found; };
  } });
  return watching;
}
