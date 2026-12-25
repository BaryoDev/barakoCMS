// The program always carries the full package. The server of a shop or a hotel runs a smaller one, without the types of the other parts.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { OfflineStore } from '../web/engine/offline-store.mjs';
import { drawerFigures } from '../web/parts/shared/drawer.mjs';
import { keepBalances } from '../web/parts/shared/keep-balances.mjs';
import { packageDocument } from './pos-helper.mjs';

const SHOP = packageDocument('shop').contentTypes;
const FULL = packageDocument('full').contentTypes;
const id = () => crypto.randomUUID();
const answer = (status, body) => new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });
const refuses = (name, reason) => answer(400, { status: 400, errors: [{ name, reason }] });

/** A server with some types: a type it does not know has no field to filter by, and nothing in it. */
function serverWith(types, entries = {}, role = 'Cashier') {
  const asked = [];
  const refused = [];
  const fetch = async (url) => {
    const query = new URL(url).searchParams;
    const type = query.get('contentType');
    asked.push(type);
    const fields = types[type]?.fields.map((field) => field.name) ?? [];
    for (const key of query.keys()) {
      const field = /^filter\[(\w+)\]/.exec(key)?.[1];
      if (!field || fields.includes(field)) continue;
      refused.push(type);
      return refuses(`filter[${field}]`, `Field '${field}' is not filterable.`);
    }
    const items = entries[type] ?? [];
    return answer(200, { items, totalItems: items.length });
  };
  const store = new ApiStore({ baseUrl: 'http://shop.invalid', packageDocument: packageDocument('full'), fetch });
  store.resume({ token: 'x', user: { id: id(), roles: [role] }, tenant: 'main' });
  return { store, asked, refused };
}

test('A drawer is added up on a server that has no projects', async () => {
  assert.ok(FULL.projectCost && FULL.projectEntry);
  assert.ok(!SHOP.projectCost && !SHOP.projectEntry);
  const shift = { id: id(), OpeningCash: 1000, BusinessDate: '2026-07-06' };
  const paid = { id: id(), contentType: 'payment', lifecycleState: 'Posted', data: { Kind: 'Payment', MethodKind: 'Cash', Amount: 250, Shift: shift.id, PaidAt: '2026-07-06T01:00:00Z' } };
  const { store, asked } = serverWith(SHOP, { payment: [paid] });
  const { expected } = await drawerFigures(store, shift);
  assert.equal(Number(expected.cash), 1250);
  assert.ok(asked.includes('projectCost'));
});

test('A filter the server refuses on a type that holds something is still an error', async () => {
  const withoutShift = { ...SHOP, payment: { ...SHOP.payment, fields: SHOP.payment.fields.filter((field) => field.name !== 'Shift') } };
  const { store } = serverWith(withoutShift, { payment: [{ id: id(), contentType: 'payment', lifecycleState: 'Posted', data: { Amount: 1 } }] });
  await assert.rejects(store.list('payment', { where: { Shift: id() } }), /not filterable/);
});

test('A type the server does not have is refused once, not for every shift, and is read as soon as it holds something', async () => {
  const types = { ...SHOP };
  const entries = {};
  const { store, refused } = serverWith(types, entries);
  for (let i = 0; i < 5; i += 1) assert.equal((await store.list('projectCost', { where: { Shift: id() } })).length, 0);
  assert.deepEqual(refused, ['projectCost']);
  types.projectCost = FULL.projectCost;
  entries.projectCost = [{ id: id(), contentType: 'projectCost', lifecycleState: 'Posted', data: { Paid: 5, Shift: 's' } }];
  assert.equal((await store.list('projectCost', { where: { Shift: 's' } })).length, 1);
});

test('Keeping the balances asks nothing that a server with fewer parts refuses, also through the store a page works with', async () => {
  for (const name of ['construction', 'hotel', 'shop']) {
    const { contentTypes } = packageDocument(name);
    for (const asPage of [(api) => api, (api) => new OfflineStore(api, { packageDocument: packageDocument('full'), schedule: () => 0 })]) {
      const { store, asked, refused } = serverWith(contentTypes, {}, 'Bookkeeper');
      await keepBalances(asPage(store), { id, businessDate: '2026-07-06' });
      assert.ok(asked.filter((type) => !contentTypes[type]).length > 0, name);
      assert.ok(asked.length > 20, `${name}: ${asked.length}`);
      assert.deepEqual(refused, [], name);
    }
  }
});
