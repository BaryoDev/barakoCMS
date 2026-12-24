// The suite in a real browser against a real server that tools/setup-business.mjs prepared: lost internet in the middle of a shift, a reload
// while it is lost, refused entries, a session that ends meanwhile, and two devices after the last piece.
//
//   SUITE_URL=https://192.168.1.10 SUITE_ROOT=suite-certificate.crt SUITE_PASSWORDS=~/suite-passwords.csv SUITE_ADMIN_PASSWORD=... \
//     SUITE_API=http://127.0.0.1:5005 node tests/browser/offline-live.spec.mjs [part of a name]
//
// SUITE_FRONT and SUITE_TILL are the sign-in names used, carla and jun when left out, and SUITE_BOSS is a supervisor, noel.
// It makes entries on that server, so run it on one made for trying. SHOTS=<folder> keeps pictures.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { X509Certificate, createHash, randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { connect } from 'node:tls';
import { ApiStore } from '../../web/engine/api-store.mjs';
import { run } from '../../web/engine/run.mjs';
import { addDays, today } from '../../web/shell/dates.mjs';
import * as stock from '../../web/parts/inventory/commands.mjs';
import { packageDocument } from '../../web/package/suite.mjs';
import { PasswordFile, Server, STAFF_DOMAIN, newPassword } from '../../tools/setup-business.mjs';

const { SUITE_URL, SUITE_API, SUITE_ROOT, SUITE_PASSWORDS, SUITE_ADMIN_PASSWORD, SUITE_FRONT = 'carla', SUITE_TILL = 'jun', SUITE_BOSS = 'noel', SHOTS } = process.env;
if (!SUITE_URL || !SUITE_API || !SUITE_PASSWORDS || !SUITE_ADMIN_PASSWORD) throw new Error('Set SUITE_URL, SUITE_API, SUITE_PASSWORDS and SUITE_ADMIN_PASSWORD. The top of this file says what they are.');

const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');
const checks = [];
const check = (name, fn) => checks.push({ name, fn });

/** What the browser is told to trust: the certificate this server shows, after Node has checked it against the root one. */
function trusted() {
  const { protocol, hostname, port } = new URL(SUITE_URL);
  if (protocol !== 'https:' || !SUITE_ROOT) return [];
  return new Promise((resolve, reject) => {
    const socket = connect({ host: hostname, port: port || 443, ca: readFileSync(SUITE_ROOT) }, () => {
      const key = new X509Certificate(socket.getPeerCertificate().raw).publicKey.export({ type: 'spki', format: 'der' });
      socket.end();
      resolve([`--ignore-certificate-errors-spki-list=${createHash('sha256').update(key).digest('base64')}`]);
    }).on('error', reject);
  });
}

const browser = await chromium.launch({ args: await trusted() });
const passwords = new PasswordFile(SUITE_PASSWORDS);

async function signedIn(name) {
  const store = new ApiStore({ baseUrl: SUITE_API, packageDocument });
  await store.login(`${name}@${STAFF_DOMAIN}`, passwords.for(name));
  return store;
}
const boss = await signedIn(SUITE_BOSS);
const [business] = await boss.list('business');
const hotel = business.data.Kind === 'Hotel';
const other = hotel ? SUITE_FRONT : SUITE_BOSS;
const ctx = () => ({ now: new Date(), businessDate: today(), user: boss.user, id: randomUUID });
const goods = async (name, qty) => (await run(boss, stock.addItem, { code: `T-${randomUUID().slice(0, 8)}`, name, unit: 'piece', price: 25, cost: 15, opening: { qty } }, ctx())).result.id;
const theCash = (await boss.list('payMethod')).find((method) => method.data.Kind === 'Cash').id;
const onHand = async (item) => (await boss.list('stockLevel', { where: { Item: item } }))[0].data.Balance;
const timesSold = async (item) => (await boss.list('saleLine', { where: { Item: item } })).length;

// The page

async function signIn(page, name) {
  await page.getByLabel('User name').fill(name);
  await page.getByLabel('Password').fill(passwords.for(name));
  await page.getByRole('button', { name: 'Sign in', exact: true }).click();
  await page.locator('.rail').waitFor();
  await reach(page);
}

async function device(name) {
  const context = await browser.newContext({ viewport: { width: 1280, height: 860 } });
  const page = await context.newPage();
  page.problems = [];
  page.on('pageerror', (error) => page.problems.push(error.message));
  await page.goto(SUITE_URL);
  await signIn(page, name);
  await page.waitForFunction(() => localStorage.getItem('suite:offline-kept') === 'true', null, { timeout: 40_000 });
  await shift(page);
  return page;
}

/** Puts the store and the runner the screens were given within reach of the checks. */
const reach = (page) => page.evaluate(async () => {
  const find = (node) => {
    if (!node || typeof node !== 'object') return null;
    if (node.props?.store && node.props?.run) return node.props;
    for (const child of [node.__k ?? []].flat()) {
      const found = find(child);
      if (found) return found;
    }
    return null;
  };
  window.suite = find(document.getElementById('app'));
  if (!window.suite) throw new Error('No screen is open.');
  window.copies = await import('/shell/offline.mjs');
});

/** Runs a command of a part as its screens do, in the shift of this check: somebody with an older open shift may have been given that one. */
const does = (page, part, command, input) => page.evaluate(async ([part, command, input, shift]) => {
  const commands = await import(`/parts/${part}/commands.mjs`);
  if (shift) window.suite.ctx.update({ shift });
  const { result, queued } = await window.suite.run(commands[command], input);
  return { ...result, queued };
}, [part, command, input, page.shift]);
const status = (page) => page.evaluate(() => window.suite.store.status);
const queue = (page) => page.evaluate(() => window.suite.store.queue());
const lists = (page, type, where) => page.evaluate(async ([type, where]) => [...await window.suite.store.list(type, { where })], [type, where]);

/** Cut off as soon as Setup, This device would say that everything is on it. */
async function goOffline(page) {
  await page.waitForFunction(() => window.copies.listsState() === 'here', null, { timeout: 60_000 });
  await page.context().setOffline(true);
}
const goOnline = (page) => page.context().setOffline(false);
const settled = (page, timeout = 240_000) => page.waitForFunction(() => { const s = window.suite.store.status; return s.online && s.waiting === 0; }, null, { timeout });
const shot = async (page, name) => { if (SHOTS) await page.screenshot({ path: `${SHOTS}/${business.data.Kind}-${name}.png` }); };
const isBatch = (request) => request.url().endsWith('/api/contents/batch');
const footer = (page) => page.locator('.rail-foot button').first();
const done = async (page) => { assert.deepEqual(page.problems, []); await page.context().close(); };
async function shift(page) {
  page.shift = (await does(page, hotel ? 'hotel' : 'pos', 'openShift', { drawer: `Till ${randomUUID().slice(0, 6)}`, openingCash: 1000 })).id;
}
const sells = (page, item, qty = 1) => does(page, 'pos', 'sell', { lines: [{ item, qty }], payments: [{ method: theCash }] });
async function signOut(page) {
  await page.locator('.rail-foot button').last().click();
  const { waiting, conflicts } = await status(page);
  await page.getByRole('button', { name: 'Sign out' }).click();
  if (waiting + conflicts > 0) {
    await page.getByText(/Sign out with \d+ entr/).waitFor();
    await shot(page, 'sign-out-with-entries');
    await page.getByRole('button', { name: 'Sign out' }).last().click();
  }
  await page.getByLabel('User name').waitFor();
}
/** The names of the records the browser keeps, such as cache:<id> for an entry that was read and queue:<number> for one that waits. */
const recordsKept = (page) => page.evaluate(async () => {
  const names = [];
  const answer = (request) => new Promise((resolve, reject) => { request.onsuccess = () => resolve(request.result); request.onerror = () => reject(request.error); });
  for (const { name } of await indexedDB.databases()) {
    const db = await answer(indexedDB.open(name));
    for (const store of db.objectStoreNames) names.push(...(await answer(db.transaction(store).objectStore(store).getAllKeys())).map(String));
    db.close();
  }
  return names;
});

/** A booking to charge things to, on a day of its own so that the checks can be run again on the same server. */
async function guest(page) {
  const [rooms, nights] = [await boss.list('room'), await boss.list('roomNight')];
  const taken = new Set(nights.map((night) => `${night.data.Room}|${night.data.Night}`));
  const day = (function free(ahead) { return taken.has(`${rooms[0].id}|${addDays(today(), ahead)}`) ? free(ahead + 1) : addDays(today(), ahead); })(30);
  return (await does(page, 'hotel', 'book', { customer: { FirstName: 'Ana', LastName: 'Reyes' }, rooms: [{ room: rooms[0].id }], arrival: day, departure: addDays(day, 1), adults: 1, source: 'Phone' })).id;
}

// The checks

check('A shift goes on without internet and through a reload, and everything arrives once, with its numbers', async () => {
  const item = await goods('Soap', 100);
  const page = await device(hotel ? SUITE_FRONT : SUITE_TILL);
  const booking = hotel ? await guest(page) : null;
  await goOffline(page);

  const made = [];
  for (let i = 0; i < 3; i++) {
    if (hotel) {
      made.push(await does(page, 'hotel', 'addCharge', { booking, kind: 'Other', description: `Laundry ${i + 1}`, unitPrice: 100 + i }));
      made.push(await does(page, 'hotel', 'takePayment', { booking, method: 'Cash', amount: 50 + i }));
    }
    made.push(await sells(page, item));
  }
  assert.equal(made.length, hotel ? 9 : 3);
  assert.ok(made.every(({ queued }) => queued));
  assert.match(await footer(page).innerText(), new RegExp(`No internet[\\s\\S]*${made.length} waiting`));
  await shot(page, 'offline');

  await page.reload();
  await page.locator('.rail').waitFor();
  await reach(page);
  assert.equal((await status(page)).waiting, made.length);
  assert.deepEqual((await queue(page)).map((item) => item.message).filter(Boolean), []);
  assert.equal((await lists(page, 'sale', { Shift: page.shift })).length, 3);
  await sells(page, item, 2);
  assert.equal((await status(page)).waiting, made.length + 1);

  // Right after a try of its own has failed, the store waits 15 seconds or more, so only the browser's signal can make it send sooner.
  await page.waitForTimeout(9_000);
  await page.waitForEvent('requestfailed', { predicate: isBatch, timeout: 40_000 });
  const sending = page.waitForRequest(isBatch, { timeout: 8_000 });
  await goOnline(page);
  await sending;
  await settled(page);

  const sales = await boss.list('sale', { where: { Shift: page.shift } });
  assert.equal(sales.length, 4);
  assert.ok(sales.every((sale) => sale.state === 'Completed' && sale.data.Number));
  assert.equal(new Set(sales.map((sale) => sale.data.Number)).size, 4);
  assert.equal(await onHand(item), 95);
  if (hotel) {
    const charges = (await boss.list('folioLine', { where: { Booking: booking } })).filter((line) => /^Laundry/.test(line.data.Description));
    const paid = (await boss.list('payment', { where: { Booking: booking } })).filter((payment) => payment.data.Kind === 'Payment');
    assert.deepEqual(charges.map((line) => line.data.UnitPrice).sort(), [100, 101, 102]);
    assert.deepEqual(paid.map((payment) => payment.data.Amount).sort(), [50, 51, 52]);
    assert.ok(paid.every((payment) => payment.data.Number));
  }
  const shown = await lists(page, 'sale', { Shift: page.shift });
  assert.equal(shown.length, 4);
  assert.ok(shown.every((sale) => sale.data.Number && !sale.pending));
  assert.match(await footer(page).innerText(), /Connected/);
  await done(page);
});

async function belowZero(word) {
  const [settings] = await boss.list('stockSetting');
  if (settings.data.BelowZero === word) return;
  const admin = new ApiStore({ baseUrl: SUITE_API, packageDocument });
  await admin.login('admin', SUITE_ADMIN_PASSWORD);
  await admin.update(settings.id, { ...settings.data, BelowZero: word });
}

check('Two devices sell the last piece, one of them offline: the later one is shown with the reason, and is fixed or taken out', async () => {
  await belowZero('Refuse');
  const [fan, lamp] = [await goods('Last fan', 1), await goods('Last lamp', 1)];
  const [away, near] = [await device(SUITE_TILL), await device(other)];
  await goOffline(away);
  const [lost, fixed] = [await sells(away, fan), await sells(away, lamp)];
  await sells(near, fan);
  await sells(near, lamp);
  await goOnline(away);
  await settled(away);
  assert.deepEqual((await queue(away)).map((item) => item.status), ['conflict', 'conflict']);
  assert.match(await footer(away).innerText(), /2 not accepted/);

  await footer(away).click();
  const rows = away.locator('.queue > li');
  assert.equal(await rows.count(), 2);
  assert.match(await rows.first().innerText(), /Only 0 left/);
  await shot(away, 'refused');
  await rows.first().getByRole('button', { name: 'Take it out' }).click();
  await away.getByLabel('Why is it taken out?').fill('The other till sold it');
  await away.getByRole('button', { name: 'Take it out', exact: true }).last().click();
  await away.waitForFunction(() => window.suite.store.queue().length === 1);

  await run(boss, stock.adjustStock, { reason: 'Found', lines: [{ item: lamp, qty: 1 }] }, ctx());
  await rows.first().getByRole('button', { name: 'Send again' }).click();
  await away.waitForFunction(() => window.suite.store.queue().length === 0);
  assert.match(await footer(away).innerText(), /Connected/);

  assert.equal(await boss.get(lost.id), null);
  assert.equal((await boss.get(fixed.id)).state, 'Completed');
  for (const item of [fan, lamp]) assert.equal(await onHand(item), 0);
  await done(near);
  await done(away);
});

check('Two devices take a payment on one bill, one of them offline: the later one is shown with what to do', async () => {
  if (!hotel) return;
  const [away, near] = [await device(SUITE_TILL), await device(SUITE_FRONT)];
  const booking = await guest(near);
  await near.evaluate((id) => window.suite.store.get(id), booking);
  await away.evaluate(async (id) => { for (const [type, where] of [['booking', {}], ['customer', {}], ['folioLine', { Booking: id }], ['payment', { Booking: id }], ['roomNight', { Booking: id }]]) await window.suite.store.list(type, { where }); }, booking);
  await goOffline(away);
  await does(away, 'hotel', 'takePayment', { booking, method: 'Cash', amount: 300 });
  await does(near, 'hotel', 'takePayment', { booking, method: 'Cash', amount: 200 });
  await goOnline(away);
  await settled(away);
  assert.deepEqual((await queue(away)).map((item) => item.status), ['conflict']);
  await footer(away).click();
  const dialog = away.locator('dialog[open]');
  await dialog.getByText(/amount 300\.00/).waitFor();
  await dialog.getByText(/Another device saved an entry on the same record first/).waitFor();
  await shot(away, 'same-bill');
  await dialog.getByRole('button', { name: 'Take it out' }).click();
  await away.getByLabel('Why is it taken out?').fill('Entered again');
  await away.locator('dialog[open]').last().getByRole('button', { name: 'Take it out' }).click();
  await away.waitForFunction(() => window.suite.store.queue().length === 0);
  await does(away, 'hotel', 'takePayment', { booking, method: 'Cash', amount: 300 });
  await settled(away);
  const amounts = await near.evaluate(async (id) => (await window.suite.store.list('payment', { where: { Booking: id } })).map((entry) => Number(entry.data.Amount)).sort(), booking);
  assert.deepEqual(amounts, [200, 300]);
  await done(near);
  await done(away);
});

check('With the usual setting both sell the last piece, and the count goes below zero with nothing lost', async () => {
  await belowZero('Warn');
  const item = await goods('Last basket', 1);
  const [away, near] = [await device(SUITE_TILL), await device(other)];
  await goOffline(away);
  const later = await sells(away, item);
  await sells(near, item);
  await goOnline(away);
  await settled(away);
  assert.deepEqual(await queue(away), []);
  assert.equal((await boss.get(later.id)).state, 'Completed');
  assert.equal(await onHand(item), -1);
  await done(near);
  await done(away);
});

check('An access token that ran out while offline is renewed without a word', async () => {
  const item = await goods('Rope', 5);
  const page = await device(SUITE_TILL);
  await goOffline(page);
  await sells(page, item);
  await page.evaluate(() => {
    const kept = JSON.parse(localStorage.getItem('suite:server-session'));
    localStorage.setItem('suite:server-session', JSON.stringify({ ...kept, token: `${kept.token.slice(0, -8)}AAAAAAAA` }));
  });
  await page.reload();
  await page.locator('.rail').waitFor();
  await reach(page);
  assert.equal((await status(page)).waiting, 1);
  await goOnline(page);
  await settled(page);
  assert.equal(await timesSold(item), 1);
  await done(page);
});

check('A session that ends while offline asks for a new sign-in, and what waited is sent then', async () => {
  const item = await goods('Pail', 5);
  const page = await device(SUITE_TILL);
  await goOffline(page);
  await sells(page, item);
  await newPassword(await new Server(SUITE_API).signIn('admin', SUITE_ADMIN_PASSWORD), SUITE_TILL, passwords);
  await goOnline(page);
  await page.waitForFunction(() => window.suite.store.status.needsSignIn, null, { timeout: 60_000 });
  assert.match(await footer(page).innerText(), /Sign in again[\s\S]*1 waiting/);
  assert.equal(await timesSold(item), 0);
  await shot(page, 'sign-in-again');
  await footer(page).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Sign in', exact: true }).click();
  await signIn(page, SUITE_TILL);
  await settled(page);
  assert.equal(await timesSold(item), 1);
  assert.match(await footer(page).innerText(), /Connected/);
  await done(page);
});

check('Somebody else on the same device neither sends nor loses what the first one left', async () => {
  const item = await goods('Broom', 5);
  const page = await device(SUITE_TILL);
  await goOffline(page);
  await sells(page, item);
  // Leaving while offline is possible. Coming in is not, because only the server knows a password.
  const before = await recordsKept(page);
  assert.ok(before.filter((name) => name.startsWith('cache:')).length > 20, 'What was read is on the device before');
  await signOut(page);
  const after = await recordsKept(page);
  assert.deepEqual([after.filter((name) => name.startsWith('cache:')).length, after.filter((name) => name.startsWith('queue:')).length], [0, 1]);
  await goOnline(page);
  await signIn(page, other);
  await page.waitForTimeout(2_000);
  const { waiting, others } = await status(page);
  assert.deepEqual([waiting, others], [0, 1]);
  if (hotel) assert.deepEqual((await queue(page)).map((one) => [one.status, one.steps]), [['other', []]]);
  assert.equal(await timesSold(item), 0);
  await shot(page, 'left-by-another');
  await signOut(page);
  await signIn(page, SUITE_TILL);
  await settled(page);
  assert.equal(await timesSold(item), 1);
  await done(page);
});

check('A sale whose shift was closed on another device is entered again in an open one, and closing warns about other devices', async () => {
  const item = await goods('Lamp', 5);
  const page = await device(SUITE_TILL);
  const closed = page.shift;
  await goOffline(page);
  await sells(page, item);
  const commands = await import('../../web/parts/pos/commands.mjs');
  await run(boss, commands.closeShift, { shift: closed, counted: { cash: 1025 }, note: 'Closed on another device' }, ctx());
  await goOnline(page);
  await page.waitForFunction(() => window.suite.store.status.conflicts === 1, null, { timeout: 60_000 });
  assert.equal(await timesSold(item), 0);
  await shift(page);
  await footer(page).click();
  await page.getByRole('button', { name: 'Enter in an open shift' }).click();
  const drawer = (await boss.get(page.shift)).data.Drawer;
  const choice = page.getByLabel('Enter them into');
  const label = (await choice.locator('option').allInnerTexts()).find((text) => text.includes(drawer));
  await choice.selectOption({ label });
  await shot(page, 'enter-in-an-open-shift');
  await page.getByRole('button', { name: 'Enter again' }).click();
  await page.waitForFunction(() => window.suite.store.status.conflicts === 0 && window.suite.store.status.waiting === 0, null, { timeout: 60_000 });
  const [payment, ...more] = await boss.list('payment', { where: { Shift: page.shift } });
  assert.equal(more.length, 0);
  assert.equal(payment.data.BusinessDate, today());
  assert.match(payment.data.Note, /without internet\. That shift was closed/);
  assert.equal(await timesSold(item), 1);

  await page.getByRole('dialog').getByRole('button', { name: 'Close', exact: true }).click();
  await page.evaluate(() => window.suite.navigate('pos-shift'));
  await page.getByRole('button', { name: /Close (the|this) shift|Count and close/ }).first().click();
  await page.getByText('Look at the other phones and tills first').waitFor();
  await shot(page, 'close-warning');
  await done(page);
});

check('A device whose clock is wrong says so', async () => {
  const context = await browser.newContext({ viewport: { width: 1280, height: 860 } });
  const page = await context.newPage();
  page.problems = [];
  await page.clock.install({ time: Date.now() + 25 * 60_000 });
  await page.goto(SUITE_URL);
  await signIn(page, SUITE_TILL);
  await page.getByText(/The clock of this device is about 25 minutes fast/).waitFor();
  await shot(page, 'wrong-clock');
  await done(page);
});

const wanted = process.argv[2] ?? '';
let failed = 0;
for (const { name, fn } of checks.filter((each) => each.name.includes(wanted))) {
  const began = Date.now();
  try {
    await fn();
    console.log(`ok     ${name} (${((Date.now() - began) / 1000).toFixed(1)} s)`);
  } catch (error) {
    failed++;
    console.log(`FAILED ${name}\n${String(error.stack).split('\n').slice(0, 12).join('\n')}`);
  }
}
await browser.close();
console.log(failed === 0 ? '\nAll of them passed.' : `\n${failed} failed.`);
process.exitCode = failed === 0 ? 0 : 1;
