// A shop, a builder or any business with years behind it, put into the store directly: entries as commands would have left them, thousands in a moment.
import { ApiStore } from '../web/engine/api-store.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';
import { buildPackages, readParts } from '../tools/build-package.mjs';
import { addDays } from '../web/shell/dates.mjs';

const { files } = buildPackages(readParts(new URL('../package/parts', import.meta.url).pathname));
export const fullPackage = JSON.parse(files['full.json']);
export const selfTransitions = JSON.parse(files['self-transitions.json']);
export const TODAY = '2026-03-14';
export const day = (n) => addDays(TODAY, n);
export const cents = (amount) => Math.round(Number(amount) * 100);
export const OWNER = { id: 'u-owner', name: 'Olivia', roles: ['Owner'] };

/** The same numbers every time: roll(n) is 0 to n - 1. */
export const dice = (seed) => { let x = seed; return (n) => { x = (x * 48271) % 2147483647; return x % n; }; };

export class OldBusiness {
  #made = 0;
  #put = [];

  constructor({ listCap, id = (count) => `e-${count}` } = {}) {
    this.idOf = id;
    this.store = new LocalStore(fullPackage, { user: OWNER, selfTransitions, timeZone: 'Asia/Manila', clock: () => this.ctx.now, ...(listCap && { listCap }) });
    this.ctx = { now: new Date(`${TODAY}T04:00:00Z`), businessDate: TODAY, user: OWNER, shift: null, settings: {}, tenant: {}, id: () => crypto.randomUUID() };
    this.shift = 'a-shift-of-long-ago';
    this.method = { Cash: 'cash', OnCredit: 'on-credit' };
  }

  /** The same entries in a store that reads fewer of them at once. */
  async copy({ listCap }) {
    const other = new OldBusiness({ listCap });
    const types = [...new Set(this.entries.map(({ type }) => type))];
    await other.store.adopt({ put: (await Promise.all(types.map((type) => this.store.list(type, { limit: Infinity })))).flat() });
    return other.store;
  }

  /** The same entries on a server, read as a device reads them: a page at a time. Nothing can be saved there. */
  async onServer(options = {}) {
    const server = new FakeServer(fullPackage, { users: [OWNER], selfTransitions });
    const newestFirst = Map.groupBy([...this.entries].sort((a, b) => (a.createdAt < b.createdAt ? 1 : -1)), ({ type }) => type);
    server.store = { list: async (type) => newestFirst.get(type) ?? [], get: async (id) => this.entries.find((entry) => entry.id === id) ?? null };
    const store = new ApiStore({ baseUrl: 'http://server.test', packageDocument: fullPackage, fetch: server.fetch, ...options });
    await store.login(OWNER.name, 'secret');
    return store;
  }

  entries = [];

  /** Every entry is a moment later than the one before it, as a server has them. */
  add(type, state, on, data) {
    const at = new Date(Date.parse(`${on}T01:00:00Z`) + (this.#made++ % 80_000)).toISOString();
    const entry = { id: this.idOf(this.#made), type, state, status: 'Published', data, createdAt: at, updatedAt: at, createdBy: OWNER.id, lastModifiedBy: OWNER.id, version: 1 };
    this.#put.push(entry);
    this.entries.push(entry);
    return entry.id;
  }

  customer(LastName, more = {}) { return this.add('customer', 'Active', day(-4000), { LastName, ...more }); }

  supplier(Name) { return this.add('supplier', 'Kept', day(-4000), { Name, TermsDays: 30 }); }

  payment(sale, on, Amount, { Customer, Kind = 'Payment', Means = 'Cash', Seq = 1, state = 'Posted', ...more } = {}) {
    return this.add('payment', state, on, {
      Sale: sale, Customer, Kind, Method: this.method[Means], MethodKind: Means, Amount, Shift: this.shift, BusinessDate: on, PaidAt: `${on}T04:00:00Z`, Seq, ...(state === 'Voided' && { VoidReason: 'Mistake' }), ...more,
    });
  }

  saleLine(sale, on, total, more = {}) {
    return this.add('saleLine', 'Posted', on, {
      Sale: sale, LineNo: 1, Description: 'Goods', Unit: 'piece', Factor: 1, Qty: 1, UnitPrice: total, PriceIncludesVat: true, VatClass: 'Vatable', VatRate: 0.12, BusinessDate: on, Gross: total, LineTotal: total, VatAmount: 0, VatableSales: total, ...more,
    });
  }

  /** A finished sale, all of it on account when `credit` is given. */
  sale(on, total, { Customer, credit = false, state = 'Completed', line = {}, ...more } = {}) {
    const id = this.add('sale', state, on, {
      Number: `S-${this.#made}`, Kind: 'Sale', Customer, Shift: this.shift, Cashier: 'Joy', BusinessDate: on, OpenedAt: `${on}T02:00:00Z`, CompletedAt: `${on}T02:05:00Z`, Total: total, Tenders: 1, ...(credit && { DueDate: addDays(on, 30) }),
      ...(state === 'Voided' && { VoidReason: 'Mistake', VoidedAt: `${on}T03:00:00Z` }), ...more,
    });
    const gone = { state: state === 'Voided' ? 'Voided' : 'Posted' };
    this.saleLine(id, on, total, line);
    this.payment(id, on, total, credit ? { Customer, Kind: 'OnAccount', Means: 'OnCredit', ...gone } : { Customer, ...gone });
    return id;
  }

  async save() {
    await this.store.adopt({ put: this.#put.splice(0) });
    return this;
  }
}
