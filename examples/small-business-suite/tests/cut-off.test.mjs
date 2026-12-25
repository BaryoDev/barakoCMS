// A list that is longer than a store reads at once. Nobody may take a part of it for the whole.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { ApiStore } from '../web/engine/api-store.mjs';
import { LocalStore, MemoryPersistence } from '../web/engine/local-store.mjs';
import { OfflineStore } from '../web/engine/offline-store.mjs';
import { whole } from '../web/engine/whole.mjs';
import { errorText } from '../web/shell/errors.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';
import { OWNER, OldBusiness, TODAY, day, dice } from './old-business.mjs';

const fixture = (name) => JSON.parse(readFileSync(new URL(`./fixtures/${name}.json`, import.meta.url), 'utf8'));
const packageDocument = fixture('mini-package');
const owner = { id: '11111111-1111-4111-8111-111111111111', name: 'olivia', roles: ['Owner'] };
const accounts = (count, from = 0) => Array.from({ length: count }, (_, i) => ({
  id: `00000000-0000-4000-8000-${String(from + i).padStart(12, '0')}`, type: 'account', state: null, status: 'Published', data: { Code: String(1000 + from + i), Name: 'Sample' }, version: 1,
  createdAt: new Date(Date.UTC(2026, 0, 1, 0, from + i)).toISOString(), updatedAt: new Date(Date.UTC(2026, 0, 1, 0, from + i)).toISOString(), createdBy: owner.id, lastModifiedBy: owner.id,
}));

const cutOff = (error) => { assert.equal(error.cutOff, true, error.stack); assert.match(errorText(error).title, /too much to read/); return true; };

async function stores(count, listCap) {
  const server = new FakeServer(packageDocument, { users: [owner] });
  await server.store.adopt({ put: accounts(count) });
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument, fetch: server.fetch, listCap });
  await api.login(owner.name, 'secret');
  const local = new LocalStore(packageDocument, { user: owner, listCap });
  await local.adopt({ put: accounts(count) });
  const offline = new OfflineStore(api, { packageDocument, persistence: new MemoryPersistence(), schedule: () => 0 });
  return { server, api, local, offline };
}

test('Every store refuses a list that is too long, and tells so when a part was asked for', async () => {
  const { api, local, offline } = await stores(250, 200);
  for (const store of [api, local, offline]) {
    await assert.rejects(store.list('account'), cutOff, store.constructor.name);
    const part = await store.list('account', { limit: 30 });
    assert.deepEqual([part.length, part.capped, part.total], [30, true, 250], store.constructor.name);
    const all = await store.list('account', { upTo: 300 });
    assert.deepEqual([all.length, all.capped, new Set(all.map(({ id }) => id)).size], [250, false, 250], store.constructor.name);
  }
  // All of it fits on the first page the server gives.
  for (const store of Object.values(await stores(18, 12)).slice(1)) await assert.rejects(store.list('account'), cutOff, store.constructor.name);
  const { api: other, local: here, offline: device } = await stores(200, 200);
  for (const store of [other, here, device]) assert.equal((await store.list('account')).length, 200);
});

test('Without a connection a device that took only the newest along gives no whole list, and the newest are marked as a part', async () => {
  const { server, offline } = await stores(250, 200);
  await offline.list('account', { limit: 100 });
  server.down = true;
  await assert.rejects(offline.list('account'), (error) => { assert.equal(error.cutOff, true); assert.match(error.message, /no connection/); return true; });
  const part = await offline.list('account', { limit: 30 });
  assert.deepEqual([part.length, part.capped, part.fromDevice], [30, true, true]);
  server.down = false;
  await offline.sync();
  await offline.list('account', { upTo: 300 });
  server.down = true;
  const all = await offline.list('account');
  assert.deepEqual([all.length, all.capped], [250, false]);
});

test('A long list is read whole in pieces of days, whatever is asked of it, and refused when it is longer than that', async () => {
  const old = new OldBusiness({ listCap: 25 });
  const roll = dice(9);
  for (let i = 0; i < 900; i += 1) old.payment(`sale-${roll(3)}`, day(-roll(700)), 5, { Customer: `c-${roll(2)}`, state: roll(5) === 0 ? 'Voided' : 'Posted' });
  for (let i = 0; i < 60; i += 1) old.payment('sale-0', day(-350), 5, { Customer: 'c-0' });
  for (let i = 0; i < 80; i += 1) old.add('auditNote', null, TODAY, { Action: 'Sample', At: `${day(-Math.floor(i / 9))}T${String(i % 24).padStart(2, '0')}:59:59.500Z` });
  await old.save();
  const plain = (type, fits) => old.entries.filter((entry) => entry.type === type && fits(entry)).map(({ id }) => id).sort();
  const ids = (list) => list.map(({ id }) => id).sort();
  await assert.rejects(old.store.list('payment'), cutOff);
  for (const [query, fits] of [
    [{}, () => true], [{ state: 'Voided' }, ({ state }) => state === 'Voided'], [{ where: { Customer: 'c-1' } }, ({ data }) => data.Customer === 'c-1'],
    [{ where: { BusinessDate: { gte: day(-500), lte: day(-100) } }, state: 'Posted' }, ({ state, data }) => state === 'Posted' && data.BusinessDate >= day(-500) && data.BusinessDate <= day(-100)],
    [{ where: { BusinessDate: { gt: day(-350) } } }, ({ data }) => data.BusinessDate > day(-350)], [{ where: { BusinessDate: { lte: '9999-12-31' } } }, () => true], [{ where: { BusinessDate: day(-350) } }, ({ data }) => data.BusinessDate === day(-350)],
  ]) {
    const right = plain('payment', fits);
    assert.ok(right.length > 25, JSON.stringify(query));
    const found = await whole(old.store, 'payment', query);
    assert.deepEqual(ids(found), right, JSON.stringify(query));
    assert.equal(found.capped, false);
    assert.deepEqual(found.map(({ createdAt }) => createdAt), found.map(({ createdAt }) => createdAt).sort().reverse());
  }
  const last = plain('auditNote', ({ data }) => data.At.slice(0, 10) >= day(-5) && data.At.slice(0, 10) <= day(-1));
  assert.ok(last.length > 25);
  assert.deepEqual(ids(await whole(old.store, 'auditNote', { where: { At: { gte: day(-5), lte: day(-1) } } }, { by: 'At' })), last);
  await assert.rejects(whole(old.store, 'payment', {}, { most: 900 }), cutOff);
  await assert.rejects(whole(old.store, 'payment', { where: { BusinessDate: { gte: day(-700), lte: TODAY } } }, { most: 900 }), /Choose fewer days/);
});

test('An entry without a day is not lost when a list is read in pieces', async () => {
  const old = new OldBusiness({ listCap: 10 });
  for (let i = 0; i < 30; i += 1) old.payment('sale', day(-i), 5);
  old.add('payment', 'Posted', TODAY, { Sale: 'sale', Kind: 'Payment', Amount: 7 });
  await old.save();
  assert.equal((await whole(old.store, 'payment')).length, 31);
});
