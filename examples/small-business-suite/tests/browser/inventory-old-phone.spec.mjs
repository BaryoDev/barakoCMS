// A phone with the screens of an earlier edition saves bills without internet, the server is upgraded meanwhile, and then the phone is back.
// Skipped unless an empty server and the folder of an earlier edition are named, as in tests/inventory-upgrade-server.test.mjs:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_BEFORE=<folder> SUITE_PASSWORD=<of admin> node tests/browser/inventory-old-phone.spec.mjs
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { randomUUID as id } from 'node:crypto';
import http from 'node:http';
import { createRequire } from 'node:module';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { ApiStore } from '../../web/engine/api-store.mjs';
import { submit } from '../../web/demo/shop.mjs';
import { packageDocument } from '../../web/package/suite.mjs';
import { supplierBills } from '../../web/parts/inventory/payables.mjs';
import { setUpBusiness } from '../../tools/setup-business.mjs';
import { serve, WEB } from './server.mjs';

const { SUITE_SERVER, SUITE_BEFORE, SUITE_USER = 'admin', SUITE_PASSWORD, SHOTS } = process.env;
if (!SUITE_SERVER || !SUITE_BEFORE || !SUITE_PASSWORD) {
  console.log('skip an old phone after an upgrade: SUITE_SERVER, SUITE_BEFORE and SUITE_PASSWORD are not set');
  process.exit(0);
}
const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');
const password = `${SUITE_PASSWORD}-staff`;
const plan = {
  server: SUITE_SERVER, kind: 'shop', admin: SUITE_USER, password: SUITE_PASSWORD, vat: true, from: '2025-01-01', business: { Name: 'Example Shop' },
  staff: 'Name,Position,SignIn\nOlga Sy,Owner,olga\nKlaro Go,Stock clerk,klaro\n', passwords: () => ({ for: () => password }),
};
// Rice has no VAT. The others are 1 x 10.01 to 7 x 10.07.
const GOODS = ['Rice', 'Soap', 'Nails', 'Tape', 'Paint', 'Rope', 'Glue', 'Wire'];

/** The client and the server at one address. change() puts the new client in the place of the old one, as an update does. */
async function oneAddress() {
  const extra = { '/config.json': JSON.stringify({ baseUrl: '/', name: 'Example Shop', staffDomain: 'staff.invalid', offline: true }) };
  const [before, after] = [await serve({ roots: [path.join(SUITE_BEFORE, 'web')], extra }), await serve({ roots: [WEB], extra })];
  let files = before;
  const front = http.createServer((request, response) => {
    const to = new URL(request.url, /^\/(api|health)/.test(request.url) ? SUITE_SERVER : files.url);
    const onward = http.request(to, { method: request.method, headers: { ...request.headers, host: to.host } }, (answer) => { response.writeHead(answer.statusCode, answer.headers); answer.pipe(response); });
    onward.on('error', () => response.destroy());
    request.pipe(onward);
  });
  await new Promise((done) => front.listen(0, '127.0.0.1', done));
  return { url: `http://127.0.0.1:${front.address().port}`, change: () => { files = after; }, close: async () => { front.closeAllConnections(); front.close(); await before.close(); await after.close(); } };
}

const signInTo = async (name) => {
  const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
  await store.login(`${name}@staff.invalid`, password);
  return store;
};
const keep = (page, label) => SHOTS && page.screenshot({ path: `${SHOTS}/old-phone-${label}.png` });
const says = async (scope) => (await scope.innerText()).replace(/\s+/g, ' ');

async function signIn(page) {
  await page.getByLabel(/^(Name|Sign-in name|User name|Username)/).first().fill('klaro');
  await page.getByLabel(/^Password/).first().fill(password);
  await page.getByRole('button', { name: /^Sign in/ }).click();
  const canGoAway = () => page.evaluate(async () => { const { listsState, offlineState } = await import('/shell/offline.mjs'); return listsState() === 'here' && offlineState() === 'kept'; });
  for (const until = Date.now() + 90000; !await canGoAway();) {
    assert.ok(Date.now() < until, 'the screens and the lists are kept on the phone');
    await page.waitForTimeout(500);
  }
}

async function writeBill(page, invoice, goods) {
  await page.evaluate(() => { location.hash = '#inventory-receive'; });
  const [free, supplier] = [page.getByRole('button', { name: 'Receive without an order' }), page.getByLabel(/^Supplier/).first()];
  // The page remembers that the last one came without an order, and then shows the empty form at once.
  await free.or(supplier).first().waitFor();
  if (await free.count()) await free.click();
  await supplier.selectOption({ label: 'Wholesaler' });
  for (const [index, name] of goods) {
    await page.getByRole('combobox', { name: 'Add an item' }).first().fill(name);
    await page.locator('[role="option"]').first().click();
    await page.getByLabel(`Came now: ${name}`).fill(String(index || 10));
    await page.getByLabel(`Cost of ${name}`).fill(index ? `10.0${index}` : '40');
  }
  await page.getByLabel(/^Their delivery/).fill(invoice);
  await page.getByRole('radio', { name: 'No, VAT is added' }).check();
  await page.getByRole('button', { name: 'Save the delivery' }).first().click();
  await page.getByText(/owed to Wholesaler/).first().waitFor();
}

const statusOf = (page) => page.locator('.rail-foot button:visible, .top button:visible').first();
async function openQueue(page) {
  await statusOf(page).click();
  const dialog = page.locator('dialog[open]').last();
  await dialog.getByText('Not accepted', { exact: true }).waitFor();
  return dialog;
}

const site = await oneAddress();
const browser = await chromium.launch();
let page;
try {
  const { setUpBusiness: setUpBefore } = await import(pathToFileURL(path.join(SUITE_BEFORE, 'tools/setup-business.mjs')).href);
  const { addItem, addSupplier, receiveDelivery } = await import(pathToFileURL(path.join(SUITE_BEFORE, 'web/parts/inventory/commands.mjs')).href);
  await setUpBefore(plan, (what, text) => assert.notEqual(what, 'differs', text));
  const owner = await signInTo('olga');
  const run = (command, input) => submit(owner, command, input, { now: new Date(), businessDate: new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10), user: owner.user, id });
  const supplier = (await run(addSupplier, { name: 'Wholesaler', chargesVat: true })).id;
  const items = [];
  for (const name of GOODS) items.push(await run(addItem, { code: name, name, unit: 'piece', price: 100, cost: 40, vat: name === 'Rice' ? 'Exempt' : 'Vatable' }));
  // Without internet a phone cannot tell whether goods that were never in stock are in stock elsewhere, and does not save them.
  await run(receiveDelivery, { supplier, supplierInvoice: 'First', lines: items.map((item) => ({ item: item.id, qty: 1, unitCost: 40 })) });

  const context = await browser.newContext({ viewport: { width: 390, height: 844 }, hasTouch: true, timezoneId: 'Asia/Manila' });
  const open = async () => { page = await context.newPage(); page.setDefaultTimeout(30000); await page.goto(`${site.url}/#inventory-stock`); };
  await open();
  await signIn(page);
  await context.setOffline(true);
  const lines = [...GOODS.entries()];
  await writeBill(page, 'DR-901', lines);
  await writeBill(page, 'DR-902', lines.slice(1, 2));
  await keep(page, '1-saved-without-internet');
  assert.match(await says(statusOf(page)), /2/);

  await setUpBusiness({ ...plan, upgrade: true }, (what, text) => assert.notEqual(what, 'differs', text));
  site.change();
  await context.setOffline(false);
  await page.getByRole('button', { name: /1 not accepted/ }).first().waitFor({ timeout: 90000 });
  let dialog = await openQueue(page);
  assert.match(await says(dialog), /older than the server: close it and open it again, twice if needed/);
  await keep(page, '2-not-accepted');

  const isNew = () => page.evaluate(async (now) => (await import('/package/suite.mjs')).packageDocument.package.version === now, packageDocument.package.version);
  let turns = 0;
  do {
    assert.ok(turns < 3, 'the new page is there after opening it again twice at most');
    // The new files are fetched in the background, for the next time the page is opened.
    if (turns > 0) await page.waitForTimeout(10000);
    await page.close();
    await open();
    turns++;
  } while (!await isNew());
  dialog = await openQueue(page);
  await dialog.getByText(/Soap/).first().waitFor();
  await keep(page, '3-opened-again');
  const canBeRead = (text) => [/supplier Wholesaler/, /DR-901/, /item Rice, unit piece, qty 10, unit cost 40\.00, cost includes VAT no/, ...GOODS.slice(1).map((name, i) => new RegExp(`item ${name}, unit piece, qty ${i + 1}, unit cost 10\\.0${i + 1}`))].forEach((typed) => assert.match(text, typed));
  canBeRead(await says(dialog));
  assert.match(await says(dialog), /Sending it again does not help/);
  await dialog.getByRole('button', { name: 'Print' }).first().click();
  const paper = page.locator('dialog[open]').last();
  await paper.locator('.sheet').waitFor();
  canBeRead(await says(paper));
  await keep(page, '4-paper');
  await paper.getByRole('button', { name: 'Close' }).click();

  await dialog.getByRole('button', { name: 'Take it out' }).click();
  const asked = page.locator('dialog[open]').last();
  console.log(`     asked: ${await says(asked)}`);
  assert.match(await says(asked), /One later entry waits behind it: Delivery received or returned.*It is sent by itself once this one is out\./);
  await keep(page, '5-take-it-out');
  await asked.getByLabel('Why is it taken out?').fill('Typed again');
  await asked.getByRole('button', { name: 'Take it out' }).click();
  await dialog.getByText('Taken out on this device: 1').click();
  canBeRead(await says(dialog.locator('.taken-out')));
  await keep(page, '6-taken-out');
  await dialog.getByRole('button', { name: 'Close' }).first().click();
  await writeBill(page, 'DR-901', lines);
  await page.getByRole('button', { name: /^Connected\. Everything is sent/ }).first().waitFor();
  await keep(page, '7-sent');
  // Seven lines of n x 10.0n are 281.40, with 33.76 VAT line by line, and rice for 400.00 without VAT. The other bill is 10.01 and 1.20.
  const bills = (await supplierBills(owner)).rows.map((row) => [row.SupplierInvoice, row.total.toNumber()]).filter(([invoice]) => invoice !== 'First').sort();
  assert.deepEqual(bills, [['DR-901', 715.16], ['DR-902', 11.21]]);
  console.log(`ok   a bill an old phone saved without internet can be read in full, typed again and saved after an upgrade, opened again ${turns} times`);
} catch (error) {
  process.exitCode = 1;
  if (page) await keep(page, 'failed');
  console.log(`FAIL an old phone after an upgrade\n${error.stack.split('\n').slice(0, 14).join('\n')}`);
}
await browser.close();
await site.close();
