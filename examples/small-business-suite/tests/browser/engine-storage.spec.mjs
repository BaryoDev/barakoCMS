// Runs with plain node: node tests/browser/engine-storage.spec.mjs
// Playwright is taken from the global npm folder, or from PLAYWRIGHT_ROOT.
// The stores on a real IndexedDB, with the page killed while a batch is on its way.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { FakeServer } from '../fixtures/fake-server.mjs';
import { serve } from './server.mjs';

const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');
const fixture = (name) => JSON.parse(readFileSync(new URL(`../fixtures/${name}.json`, import.meta.url), 'utf8'));
const packageDocument = fixture('mini-package');
const selfTransitions = fixture('mini-self-transitions');
const user = { id: '11111111-1111-4111-8111-111111111111', name: 'olivia', roles: ['Owner'] };

const server = new FakeServer(packageDocument, { users: [user], selfTransitions });
const site = await serve({ extra: { '/engine.html': '<!doctype html><title>Engine</title>' } });
const browser = await chromium.launch();
const context = await browser.newContext();

let holdAnswers = false;
await context.route('**/api/**', async (route) => {
  const request = route.request();
  try {
    const response = await server.fetch(request.url(), { method: request.method(), body: request.postData(), headers: await headersOf(request) });
    if (holdAnswers && request.url().endsWith('/batch')) return;
    await route.fulfill({ status: response.status, headers: Object.fromEntries(response.headers), body: await response.text() });
  } catch {
    // A page that was closed meanwhile takes no answer at all.
    await route.abort().catch(() => {});
  }
});

async function headersOf(request) {
  const { authorization, 'idempotency-key': key } = await request.allHeaders();
  return { authorization, 'Idempotency-Key': key };
}

async function open() {
  const page = await context.newPage();
  await page.goto(`${site.url}/engine.html`);
  await page.evaluate(async ({ packageDocument, selfTransitions, user }) => {
    const [{ LocalStore, IndexedDbPersistence }, { ApiStore }, { OfflineStore }] = await Promise.all(['local-store', 'api-store', 'offline-store'].map((name) => import(`/engine/${name}.mjs`)));
    window.account = (Code) => ({ op: 'create', contentType: 'account', id: crypto.randomUUID(), data: { Code, Name: `Account ${Code}` } });
    window.local = new LocalStore(packageDocument, { user, selfTransitions, persistence: new IndexedDbPersistence('local') });
    window.api = new ApiStore({ baseUrl: location.origin, packageDocument });
    window.offline = async () => {
      await api.login('olivia', 'secret');
      window.store = new OfflineStore(api, { packageDocument, selfTransitions, persistence: new IndexedDbPersistence('offline'), schedule: () => 0 });
    };
  }, { packageDocument, selfTransitions, user });
  return page;
}

const checks = {
  'What a page saved on the device is there after the page is gone': async () => {
    const page = await open();
    await page.evaluate(() => local.batch([account('1000'), account('1001')], { key: 'one' }));
    await page.close();
    const again = await open();
    assert.deepEqual(await again.evaluate(async () => (await local.list('account')).map((entry) => entry.data.Code)), ['1001', '1000']);
    await again.close();
  },
  'A second tab is told to use the first one': async () => {
    const [first, second] = [await open(), await open()];
    await first.evaluate(() => local.list('account'));
    const message = await second.evaluate(() => local.list('account').then(() => 'opened', (error) => error.message));
    assert.match(message, /already open in another tab/);
    await first.close();
    await second.close();
  },
  'A batch whose page is closed before the answer arrives is posted once': async () => {
    const page = await open();
    await page.evaluate(() => offline());
    holdAnswers = true;
    const kept = server.posted;
    await page.evaluate(() => { store.batch([account('2000')], { key: 'closing' }); });
    while (server.posted === kept) await new Promise((resolve) => setTimeout(resolve, 20));
    await page.close();
    holdAnswers = false;

    const again = await open();
    await again.evaluate(() => offline());
    const seen = await again.evaluate(async () => {
      await store.list('account');
      const waiting = store.queue().map((item) => item.key);
      await store.sync();
      return { waiting, left: store.queue().length, accounts: (await store.list('account')).length };
    });
    assert.deepEqual(seen, { waiting: ['closing'], left: 0, accounts: 1 });
    assert.equal(server.posted, kept + 1);
    assert.deepEqual(server.bodies.map(([key]) => key), ['closing', 'closing']);
    await again.close();
  },
  'Batches made without a connection are still queued after the page is closed, and arrive in order': async () => {
    const page = await open();
    await page.evaluate(() => offline());
    server.down = true;
    await page.evaluate(async () => {
      await store.list('account');
      for (let number = 1; number <= 30; number++) await store.batch([account(`3${number}`)], { key: `offline-${number}` });
    });
    await page.close();
    server.down = false;
    const again = await open();
    await again.evaluate(() => offline());
    await again.evaluate(async () => { await store.list('account'); await store.sync(); });
    const keys = [...new Set(server.bodies.map(([key]) => key))].filter((key) => key.startsWith('offline-'));
    assert.deepEqual(keys, Array.from({ length: 30 }, (_, index) => `offline-${index + 1}`));
    assert.equal((await server.store.list('account')).length, 31);
    await again.close();
  },
};

let failed = 0;
for (const [name, check] of Object.entries(checks)) {
  try {
    await check();
    console.log(`ok - ${name}`);
  } catch (error) {
    failed++;
    console.log(`not ok - ${name}\n${error.stack}`);
  }
}
await browser.close();
await site.close();
process.exitCode = failed === 0 ? 0 : 1;
