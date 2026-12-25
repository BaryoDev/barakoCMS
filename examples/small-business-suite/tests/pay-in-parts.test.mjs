// One payment for more sales than one save holds: the clerk types one amount, and all of it is taken, once.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { StoreError } from '../web/engine/package.mjs';
import { MemoryPersistence } from '../web/engine/local-store.mjs';
import { OfflineStore } from '../web/engine/offline-store.mjs';
import { run as engineRun } from '../web/engine/run.mjs';
import { setUpShop, submit } from '../web/demo/shop.mjs';
import { collectOwed } from '../web/parts/books/screens/owed.mjs';
import * as building from '../web/parts/construction/commands.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { collectNoted } from '../web/parts/pos/screens/noted.mjs';
import { newPayment, savedSoFar, takeAll } from '../web/parts/shared/in-parts.mjs';
import { owedAccount } from '../web/parts/shared/owed.mjs';
import { makeRunner } from '../web/shell/runner.mjs';
import { signedProject } from './construction-helper.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';
import { openShop, packageDocument, selfTransitions } from './pos-helper.mjs';

const DAY = '2026-07-06';
const PRICE = 30;
const suite = packageDocument('shop');
const id = () => crypto.randomUUID();
const php = (amount) => `PHP ${amount.toFixed(2)}`;
const cents = (amount) => Math.round(amount * 100);
const total = (rows, field) => rows.reduce((sum, { data }) => sum + cents(data[field] ?? 0), 0) / 100;

/** A customer with `many` sales on account of 30.00 each, and tills that can take the money for them. */
async function owing(many) {
  const people = Object.fromEntries([['setup', 'SuperAdmin'], ['ann', 'Owner'], ['ben', 'Owner']].map(([name, role]) => [name, { id: id(), name, roles: [role] }]));
  let time = Date.parse(`${DAY}T01:00:00Z`);
  const clock = () => new Date(time += 1000);
  const server = new FakeServer(suite, { users: Object.values(people), selfTransitions, timeZone: 'Asia/Manila', clock });
  const { store } = server;
  const shop = await setUpShop(store, { day: DAY, id, vat: true, belowZero: 'Warn' });
  const ctx = (user, more) => ({ get now() { return clock(); }, businessDate: DAY, user: { ...user, role: user.roles[0] }, tenant: { id: 't' }, shift: null, settings: {}, id, ...more });
  store.user = people.setup;
  const cashier = await store.get(shop.staff.Cashier);
  await store.update(cashier.id, { ...cashier.data, UserId: people.setup.id });
  await store.batch(['ann', 'ben'].map((name) => ({ op: 'create', contentType: 'staff', id: id(), data: { Name: name, Position: 'Owner', UserId: people[name].id } })), { key: id() });
  const first = (command, input, more) => submit(store, command, input, ctx(people.setup, more));
  const { id: item } = await first(stock.addItem, { code: 'A', name: 'Rice', unit: 'kilo', price: PRICE, cost: 20, opening: { location: shop.store, qty: 1000 } });
  const customer = id();
  store.user = people.ann;
  await store.batch([{ op: 'create', contentType: 'customer', id: customer, data: { LastName: 'Digal', CreditLimit: 100000 } }], { key: id() });
  store.user = people.setup;
  const { id: shift } = await first(till.openShift, { drawer: 'Store', cashier: shop.staff.Cashier, openingCash: 1000, businessDate: DAY });
  for (let count = 0; count < many; count++) await first(till.sell, { customer, lines: [{ item, qty: 1 }], payments: [{ method: shop.methods.OnCredit }] }, { shift });
  const charged = await store.list('payment', { where: { MethodKind: 'OnCredit' } });
  assert.equal(charged.total, many);

  const at = { server, store, shop, customer, shift, people, first, link: { up: true } };
  const runnerOf = (target, user) => {
    const said = [];
    const tell = (message) => said.push(message);
    const run = makeRunner({ ctx: ctx(user, { shift }), toasts: { good: tell, info: tell }, submit: (command, input, given) => engineRun(target, command, input, given) });
    return { run, said, store: target };
  };
  at.local = () => runnerOf(store, people.setup);
  at.device = async (user = people.ann) => {
    const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument: suite, fetch: async (...asked) => { if (!at.link.up) throw new TypeError('fetch failed'); return server.fetch(...asked); } });
    await api.login(user.name, 'x');
    const device = new OfflineStore(api, { packageDocument: suite, persistence: new MemoryPersistence(), selfTransitions, timeZone: 'Asia/Manila', supervisors: ['Owner', 'Supervisor'], schedule: () => 0, clock });
    await device.belongTo(user.id);
    for (const type of Object.keys(suite.contentTypes)) if (device.can('read', type)) await device.list(type, { limit: 1000 });
    return runnerOf(device, user);
  };
  /** The money that came in for the sales on account, by sale. */
  at.got = async () => {
    store.user = people.setup;
    const rows = await store.list('payment', { where: { Settles: 'Account' }, state: 'Posted', limit: 1000 });
    const bySale = new Map();
    for (const { data } of rows) bySale.set(data.Sale, (bySale.get(data.Sale) ?? 0) + cents(data.Amount));
    return { rows, bySale, total: total(rows, 'Amount') };
  };
  return at;
}

const WAYS = { 'at the till': collectNoted, 'in Customer accounts': collectOwed };

/** A form as the two dialogs have it: what is left of the amount takes the place of what was typed. */
function dialog(who, command, at, values) {
  const form = { values, so: newPayment() };
  const run = async (...given) => { const answer = await who.run(...given); await who.meanwhile?.(); return answer; };
  form.press = () => takeAll(run, command, { customer: at.customer, method: at.shop.methods.Cash, ...form.values }, {
    so: form.so, onPart: (patch) => { form.values = { ...form.values, ...patch }; }, saved: ({ result }) => ({ title: `${result.amount} taken`, detail: `Change ${result.change}, left ${result.left}` }),
  });
  form.said = who.said;
  return form;
}

for (const many of [25, 26, 60, 200]) {
  test(`${many} unpaid sales are paid with one amount, at the till and in Customer accounts, with and without internet`, async (t) => {
    for (const [where, command] of Object.entries(WAYS)) {
      for (const link of ['this device alone', 'the internet', 'no internet']) {
        // The longest list is tried once for each way to keep it.
        if (many === 200 && link !== 'no internet' && command === collectOwed) continue;
        await t.test(`${where}, ${link}`, async () => {
          const at = await owing(many);
          const who = link === 'this device alone' ? at.local() : await at.device();
          at.link.up = link !== 'no internet';
          const form = dialog(who, command, at, { amount: String(many * PRICE), tendered: String(many * PRICE + 50) });
          const { amount, change, left, paid } = await form.press();
          assert.deepEqual([amount, change, left], [many * PRICE, 50, 0]);
          assert.equal(paid.length, many);
          assert.equal(new Set(paid).size, many);
          assert.equal(form.said.length, 1, 'one amount is said once');
          assert.equal(form.said[0].title, `${many * PRICE} taken`);
          if (link === 'no internet') {
            assert.equal((await at.got()).rows.length, 0);
            at.link.up = true;
            await who.store.sync();
            assert.equal(who.store.queue().length, 0);
          }
          const got = await at.got();
          assert.equal(got.rows.length, many);
          assert.equal(got.bySale.size, many);
          assert.deepEqual([got.total, total(got.rows, 'Tendered'), total(got.rows, 'Change')], [many * PRICE, many * PRICE + 50, 50]);
        });
      }
    }
  });
}

test('A part payment goes to the oldest sales first, over more than one save', async () => {
  for (const command of Object.values(WAYS)) {
    const at = await owing(40);
    const { amount, left } = await dialog(at.local(), command, at, { amount: '1000' }).press();
    assert.deepEqual([amount, left], [1000, 200]);
    const { rows, bySale } = await at.got();
    assert.equal(rows.length, 34);
    const sales = await at.store.list('sale', { where: { Customer: at.customer }, limit: 1000 });
    assert.equal(sales.length, 40);
    const oldest = sales.sort((a, b) => (a.data.Number < b.data.Number ? -1 : 1)).map((sale) => (bySale.get(sale.id) ?? 0) / 100);
    assert.deepEqual(oldest, [...Array(33).fill(30), 10, ...Array(6).fill(0)]);
  }
});

/** The store refuses the save with this number, once. */
function refuseSave(store, number, error) {
  const batch = store.batch.bind(store);
  let count = 0;
  store.batch = async (...given) => { if (++count === number) throw error; return batch(...given); };
}

test('A save that is refused in the middle says what was taken, leaves only the rest on the screen, and pressing again takes nothing twice', async () => {
  for (const command of Object.values(WAYS)) {
    const at = await owing(60);
    const who = await at.device();
    refuseSave(who.store, 2, new StoreError(422, 'This shift is closed. Open a shift first.'));
    const form = dialog(who, command, at, { amount: '1800', tendered: '2000' });
    await assert.rejects(form.press(), /This shift is closed/);
    assert.equal((await at.got()).total, 750);
    assert.deepEqual([form.values, form.said], [{ amount: '1050.00', tendered: '1250.00' }, []]);
    const { title, body } = savedSoFar(form.so, php);
    assert.equal(title, 'PHP 750.00 of this payment is saved');
    assert.match(body, /It paid the oldest first: S-2026-000001 to S-2026-000025, 25 in all\. .*What is saved is not taken again\./);
    assert.equal(savedSoFar(newPayment(), php), null);

    const { amount, change, left, paid } = await form.press();
    assert.deepEqual([amount, change, left, paid.length], [1800, 200, 0, 60]);
    assert.deepEqual(form.said, [{ title: '1800 taken', detail: 'Change 200, left 0' }]);
    const got = await at.got();
    assert.deepEqual([got.rows.length, got.bySale.size, got.total, total(got.rows, 'Tendered'), total(got.rows, 'Change')], [60, 60, 1800, 2000, 200]);
  }
});

test('When somebody else takes money for the last sales meanwhile, the first are kept and the rest is refused with what is still owed', async () => {
  for (const command of Object.values(WAYS)) {
    const at = await owing(30);
    const who = await at.device();
    const sales = (await at.store.list('sale', { where: { Customer: at.customer }, limit: 1000 })).sort((a, b) => (a.data.Number < b.data.Number ? -1 : 1));
    assert.equal(sales.length, 30);
    const form = dialog(who, command, at, { amount: '900' });
    let others = 0;
    who.meanwhile = async () => {
      if (others++ === 0) for (const { id: sale } of sales.slice(28)) { at.store.user = at.people.setup; await at.first(till.collect, { sale, method: at.shop.methods.Cash }, { shift: at.shift }); }
    };
    await assert.rejects(form.press(), (error) => {
      assert.match(error.message, /Only (PHP )?90\.00 is owed/);
      assert.equal(error.field, null, 'a word beside the box would also say that nothing is saved');
      return true;
    });
    form.values.amount = '90';
    const { amount, left } = await form.press();
    assert.equal(amount, 840);
    if (command === collectOwed) assert.equal(left, 0, 'what others paid is not owed any more');
    const got = await at.got();
    assert.deepEqual([got.rows.length, got.bySale.size, got.total], [30, 30, 900]);
  }
});

test('Two tills that take the money of the same customer at once take no sale twice', async () => {
  const at = await owing(60);
  const tills = [await at.device(at.people.ann), await at.device(at.people.ben)];
  const forms = tills.map((one, index) => dialog(one, Object.values(WAYS)[index], at, { amount: '1800' }));
  const answers = await Promise.allSettled(forms.map((form) => form.press()));
  assert.ok(answers.some(({ status }) => status === 'rejected'), 'there is money for one of them only');
  const got = await at.got();
  assert.ok(got.bySale.size >= 50);
  assert.ok([...got.bySale.values()].every((amount) => amount === cents(PRICE)));
  const kept = forms.map(({ so }, index) => (answers[index].status === 'fulfilled' ? answers[index].value.amount : Number(so.taken.toFixed(2))));
  assert.equal(kept[0] + kept[1], got.total, 'each till says what it took');
});

test('A save that waits behind an entry that was refused does not let the ones after it pay the same sales', async () => {
  const at = await owing(30);
  const who = at.local();
  const paid = [];
  // What waits behind another entry is in no list, so the sales look unpaid to the save after it.
  const behind = new Proxy(at.store, { get(target, name) {
    if (name === 'batch') return async (steps) => { paid.push(...steps.filter((step) => step.contentType === 'payment').map((step) => step.data.Sale)); return { steps: [], queued: true, behind: true }; };
    return typeof target[name] === 'function' ? target[name].bind(target) : target[name];
  } });
  for (const command of Object.values(WAYS)) {
    paid.length = 0;
    const run = async (command_, input) => engineRun(behind, command_, input, { now: new Date(`${DAY}T05:00:00Z`), businessDate: DAY, user: at.people.setup, shift: at.shift, settings: {}, id });
    await takeAll(run, command, { customer: at.customer, method: at.shop.methods.Cash, amount: '900' });
    assert.equal(paid.length, 30);
    assert.equal(new Set(paid).size, 30);
  }
  assert.equal(who.said.length, 0);
});

test('A project and 40 sales are paid together, and what is taken off the list is left alone', async () => {
  const shop = await openShop({ packageName: 'full', goods: { rice: { price: 30, cost: 20, opening: 100 } } });
  shop.as('owner');
  const { project } = await signedProject({ store: shop.store, do: (command, input) => shop.run(command, input) });
  const customer = (await shop.store.get(project)).data.Customer;
  await shop.store.update(customer, { ...(await shop.store.get(customer)).data, CreditLimit: 5000 });
  const sales = [];
  for (let count = 0; count < 40; count++) sales.push((await shop.sell([shop.line('rice', 1)], { customer, payments: [shop.pay('OnCredit')] })).sale);
  await shop.run(building.billAdvance, { project });
  const only = [`construction-${project}`, ...sales.slice(1).map((sale) => `pos-${sale}`)];
  const run = async (command, input) => ({ result: await shop.run(command, input) });
  const { amount, left, paid } = await takeAll(run, collectOwed, { customer, only, method: shop.methods.Cheque, chequeNumber: '778812', bank: 'Sample Bank', amount: String(33600 + 39 * 30) });
  assert.deepEqual([amount, left, paid.length], [33600 + 39 * 30, 30, 40]);
  const { account } = await owedAccount(shop.store, { id: customer, date: shop.day }, shop.ctx());
  assert.deepEqual(account.items.map((item) => item.id), [sales[0]]);
});
