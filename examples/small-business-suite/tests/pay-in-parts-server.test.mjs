// One payment for more sales than one save holds, on a running barakoCMS, while other tills write on the same sales. Skipped unless a server is named:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_USER=admin SUITE_PASSWORD=... node --test tests/pay-in-parts-server.test.mjs
// The server needs the shop package installed and the settings in package/dist/self-transitions.example.txt.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { run as engineRun } from '../web/engine/run.mjs';
import { setUpShop, submit } from '../web/demo/shop.mjs';
import { collectOwed } from '../web/parts/books/screens/owed.mjs';
import { create, listAll } from '../web/parts/inventory/commands/common.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { loadSale, positionOf } from '../web/parts/pos/commands/money.mjs';
import { standings } from '../web/parts/pos/open-accounts.mjs';
import { newPayment, takeAll } from '../web/parts/shared/in-parts.mjs';
import { packageDocument } from './pos-helper.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER ? false : 'SUITE_SERVER is not set', timeout: 900_000 };
const PRICE = 10;
const ROUNDS = 4;
/** A little more than one save holds. The server gets slower with every sale it keeps, so there are no more than needed. */
const MANY = 28;

async function start() {
  const signedIn = async () => {
    const one = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: packageDocument('shop') });
    await one.login(SUITE_USER, SUITE_PASSWORD);
    return one;
  };
  const store = await signedIn();
  const day = new Date().toISOString().slice(0, 10);
  const id = () => crypto.randomUUID();
  if ((await listAll(store, 'stockSetting')).length === 0) await setUpShop(store, { day, id, belowZero: 'Refuse' });
  const mine = async () => (await listAll(store, 'staff')).find((person) => person.UserId === store.user.id);
  if (!await mine()) await store.batch([create('staff', id(), { Name: 'Who runs the test', Position: 'Owner', UserId: store.user.id })]);
  const cashier = await mine();
  const ctx = { now: new Date(), businessDate: day, user: store.user, id };
  const [open] = await store.list('shift', { state: 'Open', where: { Cashier: cashier.id, BusinessDate: day } });
  ctx.shift = open?.id ?? (await submit(store, till.openShift, { drawer: `Test ${id().slice(0, 8)}`, cashier: cashier.id, openingCash: 0, businessDate: day }, ctx)).id;
  const methods = await listAll(store, 'payMethod');
  const [cash, credit] = ['Cash', 'OnCredit'].map((kind) => methods.find((method) => method.Kind === kind).id);
  const go = (command, input) => submit(store, command, input, ctx);
  const { id: item } = await go(stock.addItem, { code: `T-${id()}`, name: 'Cola', unit: 'piece', price: PRICE, cost: 6, opening: { qty: 2000 } });
  const owing = async (many) => {
    const customer = id();
    await store.batch([create('customer', customer, { LastName: 'Digal', CreditLimit: 100000 })]);
    const sales = [];
    for (let count = 0; count < many; count++) sales.push((await go(till.sell, { customer, lines: [{ item, qty: 1 }], payments: [{ method: credit }] })).id);
    return { customer, sales };
  };
  /** One person at a screen of their own, who types one amount. */
  const screen = async (command, customer, amount) => {
    const [own, so] = [await signedIn(), newPayment()];
    let left = amount;
    return { so, press: () => takeAll((one, input) => engineRun(own, one, input, ctx), command, { customer, method: cash, amount: left }, { so, onPart: (patch) => { left = patch.amount; } }) };
  };
  const positions = async (sales) => {
    const found = await standings(store, sales);
    // Read together, and some of them one by one as well: both must say the same.
    for (const { sale, owed, payments } of [found[0], found.at(-1)]) {
      const loaded = await loadSale(store, sale.id);
      assert.deepEqual([positionOf(loaded).owed.toNumber(), loaded.payments.length], [owed.toNumber(), payments.length]);
    }
    return found.map((loaded) => ({ loaded, owed: loaded.owed.toNumber() }));
  };
  return { store, ctx, cash, go, owing, screen, positions, day, staff: cashier.id };
}

test('200 sales are paid with one amount', live, async () => {
  const { owing, screen, positions } = await start();
  for (const [many, command] of [[26, collectOwed], [200, till.collect], [60, collectOwed]]) {
    const { customer, sales } = await owing(many);
    const { press } = await screen(command, customer, String(many * PRICE));
    const from = Date.now();
    const { amount, left, paid } = await press();
    console.log(`${many} sales: ${((Date.now() - from) / 1000).toFixed(1)} s`);
    assert.deepEqual([amount, left, paid.length], [many * PRICE, 0, many]);
    const all = await positions(sales);
    assert.equal(all.length, many);
    assert.ok(all.every(({ owed, loaded }) => owed === 0 && loaded.payments.length === 2));
  }
});

test('Two screens that take the money of one customer at the same moment never take a sale twice', live, async () => {
  const { owing, screen, positions } = await start();
  for (let round = 0; round < ROUNDS; round++) {
    const { customer, sales } = await owing(MANY);
    const both = await Promise.all([till.collect, collectOwed].map((command) => screen(command, customer, String(MANY * PRICE))));
    const answers = await Promise.allSettled(both.map(({ press }) => press()));
    const all = await positions(sales);
    assert.equal(all.length, MANY);
    assert.ok(all.every(({ owed, loaded }) => owed >= 0 && loaded.payments.length <= 2), JSON.stringify(all.map(({ owed }) => owed)));
    const took = both.map(({ so }, index) => (answers[index].status === 'fulfilled' ? answers[index].value.amount : Number(so.taken.toFixed(2))));
    assert.equal(took[0] + took[1], MANY * PRICE - all.reduce((sum, { owed }) => sum + owed, 0), 'each says exactly what it took');
    for (const { reason } of answers.filter(({ status }) => status === 'rejected')) assert.match(reason.message, /owed|same moment|same record/);
  }
});

test('A void, a return and money for one of the sales, as an older edition sends them, do not cross a payment for all of them', live, async () => {
  const { owing, screen, positions, go, cash, staff, store } = await start();
  const line = async (sale) => (await listAll(store, 'saleLine', { where: { Sale: sale } }))[0].id;
  // They take the turn of the sale alone, as every edition does.
  const others = {
    void: async (sale) => go(till.voidSale, { sale, reason: 'Wrong customer', voidedBy: staff }),
    return: async (sale) => go(till.returnGoods, { sale, reason: 'Not wanted', approvedBy: staff, lines: [{ line: await line(sale), qty: 1 }], refunds: [{ method: cash }] }),
    pay: async (sale) => go(till.collect, { sale, method: cash }),
  };
  const seen = { full: 0, nothing: 0, part: 0 };
  // At once, during the first save, and about when the second begins.
  for (const [round, wait] of [0, 700, 2500].entries()) {
    for (const [name, other] of Object.entries(others)) {
      const { customer, sales } = await owing(MANY);
      const { press, so } = await screen(round % 2 ? collectOwed : till.collect, customer, String(MANY * PRICE));
      const later = new Promise((done) => { setTimeout(done, wait); });
      // One of the second save, so that the first is kept when it is refused.
      const sale = sales[26];
      const [all, one] = await Promise.allSettled([press(), later.then(() => other(sale))]);
      seen[all.status === 'fulfilled' ? 'full' : so.taken.isZero() ? 'nothing' : 'part'] += 1;
      const found = await positions(sales);
      assert.equal(found.length, MANY);
      assert.ok(found.every(({ owed }) => owed >= 0), `${name}: ${JSON.stringify(found.map(({ owed }) => owed))}`);
      const paidOn = (loaded) => loaded.payments.filter((payment) => payment.Kind === 'Payment' && payment.state === 'Posted').length;
      assert.ok(found.every(({ loaded }) => paidOn(loaded) <= 1));
      if (name === 'void' && one.status === 'fulfilled') assert.equal(paidOn(found[26].loaded), 0, 'a voided sale has no money on it');
      if (all.status === 'rejected') {
        assert.match(all.reason.message, /owed/);
        assert.ok([0, 250].includes(so.taken.toNumber()), `${so.taken}`);
      }
      const rest = found.reduce((sum, { owed }) => sum + owed, 0);
      if (all.status === 'fulfilled') assert.equal(rest, 0);
    }
  }
  console.log(`Paid in full ${seen.full} times, refused in the middle ${seen.part} times, before the first save ${seen.nothing} times.`);
});
