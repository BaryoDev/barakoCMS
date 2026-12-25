// How much a page asks of the server: never more than a few requests at a time, and few in all, also for a shop with a year of sales behind it.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { run } from '../web/engine/run.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { onHand } from '../web/parts/inventory/ledger.mjs';
import { collectOwed } from '../web/parts/books/screens/owed.mjs';
import { loadSale, positionOf } from '../web/parts/pos/commands/money.mjs';
import { standings } from '../web/parts/pos/open-accounts.mjs';
import { takeAll } from '../web/parts/shared/in-parts.mjs';
import { keepBalances } from '../web/parts/shared/keep-balances.mjs';
import { owedAccount, owedAccounts } from '../web/parts/shared/owed.mjs';
import { TODAY, day, fullPackage } from './old-business.mjs';
import { CUSTOMERS, shopYear } from './shop-year.mjs';

const AT_ONCE = 6;
const answer = (body, status = 200) => new Response(JSON.stringify(body), { status });

/** A server that answers when the test says so. */
function slowServer() {
  const waiting = [];
  const store = new ApiStore({ baseUrl: 'http://server.test', packageDocument: fullPackage, fetch: (url, { method }) => new Promise((done, fail) => { waiting.push({ asked: `${method} ${new URL(url).pathname}`, done, fail }); }) });
  const settled = () => new Promise((done) => { setTimeout(done, 0); });
  return { store, waiting, settled };
}

test('Fifty entries asked for together are six at a time on their way, and a save goes before those that wait', async () => {
  const { store, waiting, settled } = slowServer();
  const found = Promise.all(Array.from({ length: 50 }, (_, n) => store.get(`e-${n}`)));
  await settled();
  assert.equal(waiting.length, AT_ONCE);
  const saved = store.batch([{ op: 'create', contentType: 'customer', id: 'c', data: {} }]);
  await settled();
  assert.equal(waiting.length, AT_ONCE);
  let [answered, most] = [0, 0];
  const order = [];
  while (waiting.length > 0) {
    most = Math.max(most, waiting.length);
    const { asked, done } = waiting.shift();
    order.push(asked);
    answered += 1;
    done(answer(asked.startsWith('POST') ? { steps: [] } : { id: asked.split('/').at(-1), contentType: 'customer', data: {} }));
    await settled();
  }
  assert.deepEqual([answered, most], [51, AT_ONCE]);
  assert.equal(order.findIndex((asked) => asked.startsWith('POST')), AT_ONCE, 'right after those that were on their way');
  await saved;
  assert.deepEqual((await found).map(({ id }) => id), Array.from({ length: 50 }, (_, n) => `e-${n}`));
});

test('When the server lets one question run out of time, those that wait are not asked one after another, and a save still is', async () => {
  const { store, waiting, settled } = slowServer();
  const asked = Promise.allSettled(Array.from({ length: 20 }, (_, n) => store.get(`e-${n}`)));
  const saved = store.batch([{ op: 'create', contentType: 'customer', id: 'c', data: {} }]);
  await settled();
  const [first, ...others] = waiting.splice(0);
  assert.equal(others.length, AT_ONCE - 1);
  first.fail(new DOMException('The operation was aborted due to timeout', 'TimeoutError'));
  await settled();
  assert.deepEqual(waiting.map((one) => one.asked), ['POST /api/contents/batch']);
  for (const one of others) one.done(answer(null, 404));
  waiting[0].done(answer({ steps: [] }));
  await saved;
  const answers = await asked;
  assert.equal(answers.length, 20);
  assert.equal(answers.filter(({ status }) => status === 'fulfilled').length, AT_ONCE - 1);
  assert.ok(answers.filter(({ status }) => status === 'rejected').every(({ reason }) => reason.offline === true));
  const later = store.get('e-99');
  await settled();
  waiting.at(-1).done(answer(null, 404));
  assert.equal(await later, null);
});

test('A shop with a year of sales, 200 customers on account and 650 sales unpaid asks little for each thing people do', async (t) => {
  const { old, store, ctx, asked, go, shop, item, customers, daily, open } = await shopYear();
  assert.ok(open > 600);
  const sell = (customer) => go(till.sell, { customer, lines: [{ item, qty: 1 }], payments: [{ method: shop.methods.OnCredit }] });
  const take = (command, amount) => takeAll((one, input) => go(one, input), command, { customer: daily, method: shop.methods.Cash, amount });
  const accounts = () => owedAccounts(store, { date: TODAY, all: true }, ctx);
  const steps = [
    ['keeping balances for the first time', 800, () => keepBalances(store, ctx, TODAY)],
    ['keeping balances again', 40, () => keepBalances(store, ctx, TODAY)],
    ['Customer accounts', 100, accounts, ({ rows, totals }) => assert.deepEqual([rows.length, totals.owed], [CUSTOMERS + 1, open * 10])],
    ['one customer', 20, () => owedAccount(store, { id: customers[3], date: TODAY }, ctx)],
    ['one customer who buys daily', 20, () => owedAccount(store, { id: daily, date: TODAY }, ctx), ({ account }) => assert.deepEqual([account.owed, account.items.length], [600, 60])],
    ['stock value on a date', 30, () => onHand(store, { date: day(-14) }), (rows) => assert.equal(rows.length, 40)],
    ['a sale on account', 40, () => sell(customers[3])],
    ['a sale on account to who owes 60', 40, () => sell(daily)],
    ['collecting 61 sales at the till', 40, () => take(till.collect, '610.00'), ({ amount, left, paid }) => assert.deepEqual([amount, left, paid.length], [610, 0, 61])],
  ];
  for (const [name, limit, work, check] of steps) {
    const from = Date.now();
    const { requests, most, answer: given } = await asked(work);
    t.diagnostic(`${name}: ${requests} requests, ${most} at a time, ${((Date.now() - from) / 1000).toFixed(1)} s`);
    assert.ok(requests <= limit, `${name}: ${requests} requests`);
    assert.ok(most <= AT_ONCE, `${name}: ${most} at a time`);
    check?.(given);
  }

  // Everything that can happen to a sale on account, read together and one by one.
  const sold = [];
  for (let n = 0; n < 30; n += 1) sold.push(await sell(daily).then(({ result }) => result.id));
  const lines = async (sale) => [{ line: (await store.list('saleLine', { where: { Sale: sale } }))[0].id, qty: 1 }];
  const by = { reason: 'Sample', approvedBy: (await store.list('staff')).find(({ data }) => data.UserId === store.user.id).id };
  // Somebody else than who sold it.
  const ben = ctx.id();
  await store.batch([{ op: 'create', contentType: 'staff', id: ben, data: { Name: 'Ben', Position: 'Owner', UserId: 'u-second' } }]);
  old.store.user = { id: 'u-second', name: 'Ben', roles: ['Owner'] };
  await run(old.store, till.voidSale, { reason: 'Sample', sale: sold[4], voidedBy: ben }, { ...ctx, user: old.store.user });
  await go(till.returnGoods, { ...by, sale: sold[3], lines: await lines(sold[3]) });
  await go(till.collect, { sale: sold[5], method: shop.methods.Cash, amount: '4.00' });
  await go(till.collect, { sale: sold[6], method: shop.methods.Cash });
  await go(till.returnGoods, { ...by, sale: sold[6], lines: await lines(sold[6]), refunds: [{ method: shop.methods.Cash }] });
  const { requests, answer: together } = await asked(() => standings(store, sold));
  assert.ok(requests < 40, `${requests} requests`);
  const alone = await Promise.all(sold.map((id) => loadSale(store, id)));
  const shown = ({ sale, payments, returns, ...rest }) => [sale.id, sale.state, payments.map(({ id }) => id).sort(), returns.length, ...['goods', 'money', 'owed'].map((name) => rest[name].toNumber())];
  assert.deepEqual(together.map(shown), alone.map((one) => shown({ ...one, ...positionOf(one) })));
  assert.deepEqual([3, 4, 5, 6].map((n) => together[n].owed.toNumber()), [0, 0, 6, 0]);
  const left = await asked(() => takeAll((one, input) => go(one, input), collectOwed, { customer: daily, method: shop.methods.Cash, amount: '266.00' }));
  t.diagnostic(`collecting 27 sales in Customer accounts: ${left.requests} requests, ${left.most} at a time`);
  assert.ok(left.requests <= 60, `${left.requests} requests`);
  assert.deepEqual([left.answer.amount, left.answer.left, left.answer.paid.length], [266, 0, 27]);
});
