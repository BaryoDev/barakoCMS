// The program always carries every part, while a server may run the package of one kind of business only. In a real browser on such a server: a drawer
// with cash in it is counted, closed and adds up, and everybody opens every page of the menu without the server refusing a request.
//
//   SUITE_API=http://127.0.0.1:5005 SUITE_PASSWORDS=~/suite-passwords.csv node tests/browser/smaller-server.spec.mjs
//
// tools/setup-business.mjs prepares the server, of any kind. The people are those of the password file; jun is the cashier, carla the front desk and
// SUITE_BOSS a supervisor, noel when left out. It makes entries, so run it on a server made for trying. SHOTS=<folder> keeps pictures.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { ApiStore } from '../../web/engine/api-store.mjs';
import { run } from '../../web/engine/run.mjs';
import { addItem } from '../../web/parts/inventory/commands.mjs';
import { today } from '../../web/shell/dates.mjs';
import { packageDocument } from '../../web/package/suite.mjs';
import { STAFF_DOMAIN } from '../../tools/setup-business.mjs';
import { together } from './server.mjs';

const { SUITE_API, SUITE_PASSWORDS, SUITE_BOSS = 'noel', SHOTS } = process.env;
if (!SUITE_API || !SUITE_PASSWORDS) throw new Error('Set SUITE_API and SUITE_PASSWORDS. The top of this file says what they are.');
const passwords = new Map(readFileSync(SUITE_PASSWORDS, 'utf8').trim().split('\n').slice(1).map((line) => line.trim().split(',')));
const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');

const boss = new ApiStore({ baseUrl: SUITE_API, packageDocument });
await boss.login(`${SUITE_BOSS}@${STAFF_DOMAIN}`, passwords.get(SUITE_BOSS));
const [{ data: { Kind: kind } }] = await boss.list('business');
const site = await together(SUITE_API);
const browser = await chromium.launch();
const isAbsent = (() => {
  const known = new Map();
  // What is in the package of this server, by its own account: a type it does not have cannot be filtered by any field.
  return async (type) => {
    if (!known.has(type)) {
      const field = packageDocument.contentTypes[type].fields[0].name;
      const answer = await fetch(`${SUITE_API}/api/contents?contentType=${type}&filter[${field}][eq]=x`, { headers: { authorization: `Bearer ${boss.session.token}` } });
      known.set(type, answer.status === 400);
    }
    return known.get(type);
  };
})();

/** Somebody at work: refused() gives every request the server refused since the last time it was asked, with the page it came from. */
async function atWork(name) {
  const context = await browser.newContext({ viewport: { width: 1280, height: 860 }, timezoneId: 'Asia/Manila' });
  const page = await context.newPage();
  page.setDefaultTimeout(30_000);
  const [answers, faults] = [[], []];
  page.on('pageerror', (error) => faults.push(error.message));
  page.on('response', (response) => {
    if (response.status() < 400 || !response.url().includes('/api/')) return;
    const from = new URL(page.url()).hash;
    answers.push(response.text().catch(() => '').then((text) => ({ from, status: response.status(), method: response.request().method(), url: new URL(response.url()), text })));
  });
  await page.goto(site.url);
  await page.getByLabel('User name').fill(name);
  await page.getByLabel('Password').fill(passwords.get(name));
  await page.getByRole('button', { name: 'Sign in', exact: true }).click();
  await page.locator('.rail').waitFor();
  const main = page.locator('main');
  return {
    page, main, faults, dialog: page.getByRole('dialog').last(),
    press: (label, scope = page) => scope.getByRole('button', { name: label }).first().click(),
    go: async (hash) => { await page.evaluate((h) => { location.hash = h; }, hash); await page.waitForFunction((h) => location.hash === h, hash); },
    refused: () => Promise.all(answers.splice(0)),
    picture: (label) => SHOTS && page.screenshot({ path: `${SHOTS}/smaller-${kind}-${name}-${label}.png`, fullPage: true }),
    leave: () => context.close(),
  };
}

let failed = 0;
async function check(title, work) {
  try {
    console.log(`ok     ${kind}: ${title}${(await work()) ?? ''}`);
  } catch (error) {
    failed += 1;
    console.log(`FAILED ${kind}: ${title}\n${String(error.stack).split('\n').slice(0, 14).join('\n')}`);
  }
}

/** Counts the drawer and closes it, then holds what the page and the server say about it against the money that came in. */
async function countsAndCloses({ main, press, picture }, own, inDrawer) {
  await press(/^Count and close/, main);
  await main.getByLabel('Pieces of 1', { exact: true }).fill(String(inDrawer));
  await picture('count');
  await press('Close the shift', main);
  await main.getByText(/The cash was exact/).first().waitFor();
  await main.getByText('Cash that should be in the drawer').or(main.getByText('Cash that should be there')).first().waitFor();
  await picture('closed');
  const shift = await boss.get(own);
  assert.equal(shift.state, 'Closed');
  const figures = [shift.data.ExpectedCash, shift.data.CountedCash, shift.data.OverShort].map(Number);
  assert.deepEqual(figures, [inDrawer, inDrawer, 0]);
  const payments = await boss.list('payment', { where: { Shift: own }, state: 'Posted' });
  assert.equal(payments.length, 1);
  assert.equal(Number(shift.data.OpeningCash) + Number(payments[0].data.Amount), inDrawer);
  const said = (await main.innerText()).replace(/\s+/g, ' ');
  assert.ok(said.includes(inDrawer.toLocaleString('en', { minimumFractionDigits: 2 })), said);
  return ` (${Number(shift.data.OpeningCash)} + ${Number(payments[0].data.Amount)} = ${inDrawer})`;
}
const openShiftOf = async (name) => {
  const person = (await boss.list('staff')).find((one) => one.data.Name === name);
  const mine = (await boss.list('shift', { state: 'Open' })).filter((one) => one.data.Cashier === person.id);
  assert.equal(mine.length, 1);
  return mine[0].id;
};

async function cashAtTheTill() {
  const code = `T-${randomUUID().slice(0, 8)}`;
  await run(boss, addItem, { code, name: `Soap ${code}`, unit: 'piece', price: 25, cost: 15, opening: { qty: 50 } }, { now: new Date(), businessDate: today(), user: boss.user, id: randomUUID });
  const at = await atWork('jun');
  const { page, main, dialog, press, go } = at;
  await go('#pos-shift');
  await main.getByLabel('Pieces of 100', { exact: true }).fill('10');
  await press('Open the shift', main);
  await main.getByText('Ready for the next customer').waitFor();
  await page.keyboard.type(`3*${code}`);
  await page.keyboard.press('Enter');
  await press(/^Pay/, main);
  await dialog.getByLabel('Cash received').waitFor();
  await press(/^Exact/, dialog);
  await press('Finish the sale', dialog);
  await page.getByRole('dialog').waitFor({ state: 'detached' });
  await go('#pos-shift');
  const sum = await countsAndCloses(at, await openShiftOf('Jun Abella'), 1075);
  assert.deepEqual(at.faults, []);
  await at.leave();
  return sum;
}

async function cashAtTheDesk() {
  const at = await atWork('carla');
  const { page, main, dialog, press, go } = at;
  await go('#hotel-shift');
  await main.getByLabel('Pieces of 1000', { exact: true }).fill('2');
  await main.getByLabel(/^Drawer/).fill('Front desk');
  await press('Open the shift', main);
  await main.getByText('Payments in this shift').first().waitFor();
  await go('#hotel-new');
  await main.getByRole('button', { name: /^\d{3}/, disabled: false }).first().click();
  await page.getByPlaceholder('Type a name or phone number').fill(`Ana Cash${Date.now().toString(36)}`);
  await page.getByText('Add new guest').first().click();
  await press(/^Save and check in/);
  await press(/^Take payment/, main);
  await press(/^Exact/, dialog);
  await press(/^Save the payment/, dialog);
  await page.getByRole('dialog').waitFor({ state: 'detached' });
  const own = await openShiftOf('Carla Dizon');
  const paid = (await boss.list('payment', { where: { Shift: own } })).map((payment) => Number(payment.data.Amount));
  assert.equal(paid.length, 1);
  assert.ok(paid[0] > 0);
  await go('#hotel-shift');
  const sum = await countsAndCloses(at, own, 2000 + paid[0]);
  assert.deepEqual(at.faults, []);
  await at.leave();
  return sum;
}

/** The addresses of every page in the menu of this person. */
async function menuOf({ page, go }) {
  const links = () => page.locator('.rail nav a[href^="#"]').evaluateAll((found) => found.map((a) => a.getAttribute('href')));
  const all = new Set();
  for (const part of await links()) {
    await go(part);
    await page.locator('.rail .is-here > a').and(page.locator(`[href="${part}"]`)).or(page.locator(`.rail .screens a[href="${part}"]`)).first().waitFor();
    for (const link of await links()) all.add(link);
  }
  return [...all];
}

/** What the server refused, with everybody and every page it was asked from. */
const refusals = new Map();
const everyPage = (name) => async () => {
  const at = await atWork(name);
  const { page, main } = at;
  await page.waitForFunction(() => import('/shell/offline.mjs').then(({ listsState }) => listsState() === 'here'), null, { timeout: 90_000 });
  const pages = await menuOf(at);
  assert.ok(pages.length > 1, `${name} has ${pages.length} pages`);
  const wrong = [];
  for (const hash of pages) {
    await at.go(hash);
    await main.locator('h1').first().waitFor();
    await page.waitForLoadState('networkidle');
    await page.waitForTimeout(400);
    if (/could not be read|could not be opened|is not allowed|went wrong|not filterable/i.test(await main.innerText())) { wrong.push(`${hash} shows a fault`); await at.picture(`fault-${hash.slice(1)}`); }
  }
  for (const { from, status, method, url, text } of await at.refused()) {
    const type = url.searchParams.get('contentType');
    const expected = status === 400 && type && /not filterable/.test(text) && await isAbsent(type);
    const said = expected ? `400 ${type}, which this server does not have: read as empty` : `${status} ${method} ${decodeURIComponent(url.pathname + url.search)} ${text.slice(0, 200)}`;
    refusals.set(said, (refusals.get(said) ?? new Set()).add(`${name} ${from || 'at the start'}`));
    if (!expected) wrong.push(`${from}: ${said}`);
  }
  await at.leave();
  assert.deepEqual([...wrong, ...at.faults], []);
  return ` (${pages.length} pages)`;
};

if (kind !== 'Construction') await check('a cashier sells for cash, and the drawer adds up when it is closed', cashAtTheTill);
if (kind === 'Hotel') await check('the front desk takes a payment in cash, and the drawer adds up when it is closed', cashAtTheDesk);
for (const name of passwords.keys()) await check(`${name} opens every page of the menu`, everyPage(name));
console.log(refusals.size === 0 ? '\nThe server refused nothing.' : `\nThe server refused:\n${[...refusals].map(([said, from]) => `${said}\n  ${[...from].join(', ')}`).join('\n')}`);
console.log(failed === 0 ? '\nAll of them passed.' : `\n${failed} failed.`);
process.exitCode = failed === 0 ? 0 : 1;
await browser.close();
await site.close();
