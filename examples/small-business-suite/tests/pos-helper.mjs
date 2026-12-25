// A small shop in memory for the tests of the till and the stock, with the rights each person really has.
import assert from 'node:assert/strict';
import { buildPackages, readParts } from '../tools/build-package.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { dice, manila, setUpShop, submit, workAs } from '../web/demo/shop.mjs';
import { create, listAll } from '../web/parts/inventory/commands/common.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';

const { files } = buildPackages(readParts(new URL('../package/parts', import.meta.url).pathname));
export const packageDocument = (name) => JSON.parse(files[`${name}.json`]);
export const selfTransitions = JSON.parse(files['self-transitions.json']);
export const DAY = '2026-07-06';

export const PEOPLE = {
  owner: { id: 'u-nena', name: 'Nena', roles: ['Owner'] }, supervisor: { id: 'u-luis', name: 'Luis', roles: ['Supervisor'] },
  cashier: { id: 'u-joy', name: 'Joy', roles: ['Cashier'] }, clerk: { id: 'u-ramil', name: 'Ramil', roles: ['Stock clerk'] }, bookkeeper: { id: 'u-fe', name: 'Fe', roles: ['Bookkeeper'] },
};

/** goods: { key: { price, cost, opening, basic, medicine, exempt, service, reorder } }. Every price includes VAT. */
export async function openShop({ goods, packageName = 'shop', vat = true, belowZero = 'Refuse', openingCash = 1000, document = packageDocument(packageName), persistence } = {}) {
  const clock = { now: manila(DAY, 9) };
  const luck = dice(7);
  const store = new LocalStore(document, { ...(persistence && { persistence }), user: { id: 'u-setup', name: 'Setup', roles: ['SuperAdmin'] }, clock: () => clock.now, selfTransitions, timeZone: 'Asia/Manila' });
  const places = await setUpShop(store, { day: DAY, id: luck.id, vat, belowZero, users: Object.values(PEOPLE) });
  const shop = {
    ...places, store, place: places.store, clock, luck, day: DAY, shift: null, items: {},
    as: (who) => Object.assign(shop, { user: PEOPLE[who] }),
    ctx: () => ({ now: clock.now, businessDate: shop.day, user: shop.user, shift: shop.shift, settings: {}, id: luck.id }),
    /** Runs a command as the person chosen with `as`, a minute after the one before. */
    async run(command, input) {
      clock.now = new Date(clock.now.getTime() + 60000);
      store.user = shop.user;
      return submit(store, withApproval(command, shop), input, shop.ctx());
    },
    /** Sends approvals under the sign-in of the person they name, as the approval dialog does. */
    async give(steps) {
      const { UserId } = (await store.get(steps[0].data.ApprovedBy)).data;
      await workAs(store, Object.values(PEOPLE).find((person) => person.id === UserId), () => store.batch(steps));
    },
    async add(type, data) {
      const step = create(type, luck.id(), data);
      store.user = PEOPLE.owner;
      await store.batch([step]);
      return step.id;
    },
    goTo(day, hour = 9) {
      shop.day = day;
      clock.now = manila(day, hour);
    },
    async open(cash = openingCash) {
      shop.shift = (await shop.run(till.openShift, { drawer: 'Store', cashier: places.staff.Cashier, openingCash: cash, businessDate: shop.day })).id;
    },
    line: (key, qty, more = {}) => ({ item: shop.items[key], qty, ...more }),
    pay: (kind, amount, more = {}) => ({ method: places.methods[kind], amount, ...more }),
    cash: () => [shop.pay('Cash')],
    sell: (lines, more = {}) => shop.run(till.sell, { lines, payments: shop.cash(), ...more }),
    rows: (type, where) => listAll(store, type, { where }),
    entry: async (id) => { const { data, state } = await store.get(id); return { ...data, state }; },
    async onHand(key, place = places.store) {
      const [level] = await listAll(store, 'stockLevel', { where: { Item: shop.items[key], Location: place } });
      return level ? { qty: level.Balance, value: level.Value, average: level.AverageCost } : null;
    },
  };
  shop.as('owner');
  let number = 0;
  for (const [key, item] of Object.entries(goods ?? {})) {
    const vatClass = item.exempt ? 'Exempt' : 'Vatable';
    shop.items[key] = (await shop.run(stock.addItem, {
      code: `T-${++number}`, name: item.name ?? key, unit: item.unit ?? 'piece', price: item.price, cost: item.cost, kind: item.service ? 'Service' : 'Goods', reorderLevel: item.reorder, discountEligible: Boolean(item.medicine),
      vat: vatClass, basicGoods: Boolean(item.basic), units: item.units, opening: item.opening ? { location: places.store, qty: item.opening } : null,
    })).id;
  }
  shop.as('cashier');
  if (openingCash !== null) await shop.open();
  return shop;
}

/** The step is refused with a text that a person can act on. */
export const refuses = (work, text) => assert.rejects(work, (error) => {
  assert.match(error.message, text);
  return true;
});

/** The journal as { account: debit less credit }. */
export async function booksOf(store) {
  const sums = {};
  for (const entry of await listAll(store, 'journal')) for (const line of entry.Lines) sums[line.Account] = Math.round(((sums[line.Account] ?? 0) + line.Debit - line.Credit) * 100) / 100;
  return Object.fromEntries(Object.entries(sums).filter(([, amount]) => amount !== 0));
}
