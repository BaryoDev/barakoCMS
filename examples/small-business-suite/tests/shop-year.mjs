// A shop with a normal year behind it on a server: 200 customers with an account, 100 sales a day, 20 of them on account and paid a month later. It counts
// the requests of whoever asks, and how many of them are on their way at the same time.
import { ApiStore } from '../web/engine/api-store.mjs';
import { run } from '../web/engine/run.mjs';
import { setUpShop, submit } from '../web/demo/shop.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';
import { OWNER, OldBusiness, TODAY, day, dice, fullPackage, selfTransitions } from './old-business.mjs';

export const CUSTOMERS = 200;
const [A_DAY, ON_ACCOUNT, ITEMS] = [100, 20, 40];

/** Every page asks for a type anew, and copying a year each time would take longer than the test. */
const readOnce = (store) => {
  const kept = new Map();
  return new Proxy(store, {
    get(target, name) {
      if (name === 'list') return (type, options) => { if (options) return target.list(type, options); if (!kept.has(type)) kept.set(type, target.list(type, { limit: Infinity })); return kept.get(type); };
      if (name === 'batch') return async (...given) => { try { return await target.batch(...given); } finally { kept.clear(); } };
      return typeof target[name] === 'function' ? target[name].bind(target) : target[name];
    },
    set(target, name, value) { target[name] = value; return true; },
  });
};

/** { store, ctx, customers, daily, asked }. `daily` buys on account every day and owes 60 sales. asked(fn) gives { requests, most, of, answer } of what fn does, `of` being what was asked. */
export async function shopYear({ years = 1 } = {}) {
  // The server takes only such ids where one entry names another.
  const old = new OldBusiness({ id: (count) => `00000000-0000-4000-8000-${String(count).padStart(12, '0')}` });
  const { store, ctx } = old;
  const shop = await setUpShop(store, { day: TODAY, id: ctx.id, belowZero: 'Warn' });
  await store.batch([{ op: 'create', contentType: 'staff', id: ctx.id(), data: { Name: OWNER.name, Position: 'Owner', UserId: OWNER.id } }]);
  const items = [];
  for (let n = 0; n < ITEMS; n += 1) items.push((await submit(store, stock.addItem, { code: `A-${n}`, name: `Goods ${n}`, unit: 'piece', price: 10, cost: 6, opening: { location: shop.store, qty: 100 } }, ctx)).id);
  const levels = new Map((await store.list('stockLevel')).map((level) => [level.data.Item, level]));
  const staff = (await store.list('staff')).find(({ data }) => data.UserId === OWNER.id).id;
  old.shift = (await submit(store, till.openShift, { drawer: 'Store', cashier: staff, openingCash: 1000, businessDate: TODAY }, ctx)).id;
  old.method = shop.methods;
  const customers = Array.from({ length: CUSTOMERS }, (_, n) => old.customer(`Customer ${n}`, { CreditLimit: 50_000 }));
  const daily = old.customer('Daily', { CreditLimit: 50_000 });
  const roll = dice(7);
  const sell = (on, Customer) => {
    const item = items[roll(ITEMS)];
    const { id, data } = levels.get(item);
    const move = { Item: item, Location: shop.store, Level: id, StockQty: -1, StockValue: -6, StockSeq: data.Seq + 1, StockAfter: 0, ValueAfter: 0 };
    levels.set(item, { id, data: { ...data, Seq: data.Seq + 1, Balance: data.Balance - 1, Value: data.Value - 6 } });
    const sale = old.sale(on, 10, { Customer, credit: Boolean(Customer), line: move, CreditSeq: Customer && ++places[Customer] || undefined });
    return { sale, Customer };
  };
  const places = Object.fromEntries([...customers, daily].map((id) => [id, 0]));
  const unpaid = [];
  for (let n = -365 * years; n < 0; n += 1) {
    for (let i = 0; i < A_DAY; i += 1) {
      const sold = sell(day(n), i < ON_ACCOUNT ? customers[roll(CUSTOMERS)] : undefined);
      if (i < ON_ACCOUNT) unpaid.push({ ...sold, due: n + 20 + roll(20) });
    }
    if (n >= -60) sell(day(n), daily);
    for (const one of unpaid.filter(({ due }) => due === n)) old.payment(one.sale, day(n), 10, { Customer: one.Customer, Seq: 2, Settles: 'Account' });
  }
  const now = await store.list('stockLevel');
  await store.adopt({ put: now.map((level) => ({ ...level, data: { ...level.data, ...levels.get(level.data.Item).data } })) });
  await old.save();
  return Object.assign({ old, shop, customers, daily, item: items[0], open: unpaid.filter(({ due }) => due >= 0).length + 60 }, await onServer(old));
}

async function onServer(old) {
  const server = new FakeServer(fullPackage, { users: [OWNER], selfTransitions });
  server.store = readOnce(old.store);
  const seen = { requests: 0, now: 0, most: 0, of: [] };
  const fetch = async (...asked) => {
    seen.requests += 1;
    seen.of.push(`${asked[1].method} ${decodeURIComponent(asked[0]).replace(/^.*?\/api\//, '').replace(/&page=\d+/, '')}`);
    seen.now += 1;
    seen.most = Math.max(seen.most, seen.now);
    // As on a wire, others are asked for before this one is answered.
    await new Promise((done) => { setTimeout(done, 1); });
    try { return await server.fetch(...asked); } finally { seen.now -= 1; }
  };
  const store = new ApiStore({ baseUrl: 'http://server.test', packageDocument: fullPackage, fetch });
  await store.login(OWNER.name, 'x');
  const ctx = { ...old.ctx, shift: old.shift, tenant: { parts: ['pos', 'inventory', 'books'] } };
  const asked = async (work) => {
    Object.assign(seen, { requests: 0, most: 0, of: [] });
    const answer = await work();
    return { requests: seen.requests, most: seen.most, of: seen.of, answer };
  };
  return { store, ctx, asked, go: (command, input) => run(store, command, input, ctx) };
}
