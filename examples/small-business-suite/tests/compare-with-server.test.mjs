// Replays the same batches on LocalStore and on a real server. A server runs one package, so this takes two empty ones:
//   SUITE_TEST_SERVER=http://127.0.0.1:5112 SUITE_PROBE_SERVER=http://127.0.0.1:5113 SUITE_ADMIN_PASSWORD=... node --test tests/compare-with-server.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { ApiStore } from '../web/engine/api-store.mjs';
import { OfflineStore } from '../web/engine/offline-store.mjs';
import { compareMini, compareProbes, prepareServer } from '../tools/compare-with-server.mjs';

const fixture = (name) => JSON.parse(readFileSync(new URL(`./fixtures/${name}.json`, import.meta.url), 'utf8'));

const baseUrl = process.env.SUITE_TEST_SERVER;
const probeUrl = process.env.SUITE_PROBE_SERVER;
const password = process.env.SUITE_ADMIN_PASSWORD;
const skip = baseUrl && password ? false : 'Set SUITE_TEST_SERVER and SUITE_ADMIN_PASSWORD to compare with a real server.';

test('A real server takes and refuses the same batches, and stores the same fields', { skip }, async () => {
  const result = await compareMini({ baseUrl, password, random: 200, seed: 7 });
  assert.equal(result.batches, 317);
  assert.ok(result.fields > 200, `only ${result.fields} fields were compared`);
  for (const status of [200, 400, 403, 404, 409, 422]) assert.ok(result.statuses[status] > 0, `nothing was answered ${status}`);
  assert.deepEqual(result.differences, []);
});

test('A real server reads the templates and comparisons of rules the same way', { skip: probeUrl && password ? false : 'Set SUITE_PROBE_SERVER and SUITE_ADMIN_PASSWORD to compare with a real server.' }, async () => {
  const result = await compareProbes({ baseUrl: probeUrl, password, oneIn: 25 });
  assert.ok(result.batches > 350, `only ${result.batches} batches were compared`);
  assert.deepEqual(result.differences, []);
});

test('Sales queued without a connection reach a real server once each, though every third answer is lost', { skip }, async () => {
  const packageDocument = fixture('mini-package');
  const { Owner: owner } = await prepareServer({ baseUrl, password, packageDocument, roles: ['Owner'] });
  let down = false;
  let sent = 0;
  const wire = async (url, options) => {
    if (down) throw new TypeError('fetch failed');
    const response = await fetch(url, options);
    if (url.endsWith('/batch') && ++sent % 3 === 0) throw new TypeError('fetch failed');
    return response;
  };
  const api = new ApiStore({ baseUrl, packageDocument, fetch: wire });
  api.resume({ ...owner.session, user: owner.user, tenant: owner.tenant });
  const store = new OfflineStore(api, { packageDocument, selfTransitions: fixture('mini-self-transitions'), schedule: () => 0 });

  const folio = `Queued ${Date.now()}`;
  assert.equal((await store.list('payment', { where: { Folio: folio } })).length, 0);
  down = true;
  await store.list('payment');
  for (let sale = 1; sale <= 40; sale++) {
    await store.batch([{ op: 'create', contentType: 'payment', id: crypto.randomUUID(), data: { Kind: 'Payment', Folio: folio, Amount: sale + 0.1, Method: 'Cash' } }]);
  }
  assert.equal(store.queue().length, 40);
  down = false;
  for (let round = 0; round < 40 && store.queue().length > 0; round++) await store.sync();
  assert.equal(store.queue().length, 0);
  assert.ok(sent > 50, `only ${sent} requests were sent, so no answer was lost`);

  const kept = await owner.list('payment', { where: { Folio: folio } });
  assert.equal(kept.length, 40);
  assert.deepEqual(kept.map((entry) => entry.data.Amount).reverse(), Array.from({ length: 40 }, (_, index) => index + 1.1));
  assert.equal(new Set(kept.map((entry) => entry.data.Number)).size, 40);
});
