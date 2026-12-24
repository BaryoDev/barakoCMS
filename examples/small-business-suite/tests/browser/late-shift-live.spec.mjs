// A whole day without internet, sent two days later, against a real server that tools/setup-business.mjs prepared: the shift is refused, a supervisor
// agrees to it on the cashier's device, and everything arrives with the date it was worked.
//
//   SUITE_API=http://127.0.0.1:5005 SUITE_PASSWORDS=~/suite-passwords.csv node tests/browser/late-shift-live.spec.mjs
//
// SUITE_TILL is the cashier, jun when left out, who must have no open shift, and SUITE_BOSS a supervisor, noel. Run it on a server made for trying.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { ApiStore } from '../../web/engine/api-store.mjs';
import { run } from '../../web/engine/run.mjs';
import { addDays, today } from '../../web/shell/dates.mjs';
import { addItem } from '../../web/parts/inventory/commands.mjs';
import { packageDocument } from '../../web/package/suite.mjs';
import { STAFF_DOMAIN } from '../../tools/setup-business.mjs';
import { together } from './server.mjs';

const { SUITE_API, SUITE_PASSWORDS, SUITE_TILL = 'jun', SUITE_BOSS = 'noel', SHOTS } = process.env;
if (!SUITE_API || !SUITE_PASSWORDS) throw new Error('Set SUITE_API and SUITE_PASSWORDS. The top of this file says what they are.');
const passwords = new Map(readFileSync(SUITE_PASSWORDS, 'utf8').trim().split('\n').slice(1).map((line) => line.trim().split(',')));
const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');

const boss = new ApiStore({ baseUrl: SUITE_API, packageDocument });
await boss.login(`${SUITE_BOSS}@${STAFF_DOMAIN}`, passwords.get(SUITE_BOSS));
const code = `T-${randomUUID().slice(0, 8)}`;
const item = (await run(boss, addItem, { code, name: `Soap ${code}`, unit: 'piece', price: 25, cost: 15, opening: { qty: 50 } }, { now: new Date(), businessDate: today(), user: boss.user, id: randomUUID })).result.id;
const worked = addDays(today(), -2);

const site = await together(SUITE_API);
const browser = await chromium.launch();

async function aDayOffline({ page, main, dialog, press, closed }) {
  await page.evaluate(() => { location.hash = '#pos-shift'; });
  await main.getByLabel('Pieces of 100', { exact: true }).fill('10');
  await press('Open the shift', main);
  await main.getByText('Ready for the next customer').waitFor();
  for (const [qty, waiting] of [[1, /Sale kept on this device/], [2, /2 sales kept/], [3, /3 sales kept/]]) {
    await page.keyboard.type(`${qty}*${code}`);
    await page.keyboard.press('Enter');
    await press(/^Pay/, main);
    await dialog.getByLabel('Cash received').waitFor();
    await press(/^Exact/, dialog);
    await press('Finish the sale', dialog);
    await closed();
    await main.getByText(waiting).first().waitFor();
  }
  await page.evaluate(() => { location.hash = '#pos-shift'; });
  await press(/^Count and close/, main);
  await main.getByLabel('Pieces of 1', { exact: true }).fill('1150');
  await press('Close the shift', main);
  await main.getByText('The cash was exact').first().waitFor();
}

async function atWidth(width) {
  const context = await browser.newContext({ viewport: { width, height: 844 }, timezoneId: 'Asia/Manila', hasTouch: width < 700, isMobile: width < 700 });
  const page = await context.newPage();
  page.setDefaultTimeout(60000);
  const problems = [];
  page.on('pageerror', (error) => problems.push(error.message));
  const main = page.locator('main');
  const dialog = page.getByRole('dialog').last();
  const picture = (label) => SHOTS && page.screenshot({ path: `${SHOTS}/late-${width}-${label}.png` });
  const closed = () => page.getByRole('dialog').waitFor({ state: 'detached' });
  const press = (label, scope = page) => scope.getByRole('button', { name: label }).first().click();
  try {
    await page.clock.setSystemTime(new Date(Date.now() - 2 * 86400e3));
    await page.goto(`${site.url}/index.html#pos-sell`);
    await page.getByLabel('User name').fill(SUITE_TILL);
    await page.getByLabel('Password').fill(passwords.get(SUITE_TILL));
    await press('Sign in');
    await main.getByText(/Open a shift|shift is open/).first().waitFor();
    await page.waitForFunction(async () => (await import('/shell/offline.mjs')).listsState() === 'here');
    await context.setOffline(true);
    await aDayOffline({ page, main, dialog, press, closed });
    await picture('day-is-over');

    await page.clock.setSystemTime(new Date());
    await context.setOffline(false);
    await page.getByRole('button', { name: /not accepted/i }).first().click();
    await press('Approve this late shift', dialog);
    await dialog.getByText(/opened and sent more than a day apart/).waitFor();
    await dialog.getByLabel('Why is it sent late?').fill('No internet for two days');
    await dialog.getByLabel("Supervisor's sign-in name").fill(SUITE_BOSS);
    await dialog.getByLabel("Supervisor's password").fill(passwords.get(SUITE_BOSS));
    await picture('approving');
    await press('Approve and send', dialog);

    const shift = async () => (await boss.list('shift', { where: { BusinessDate: worked } })).sort((a, b) => (a.data.OpenedAt < b.data.OpenedAt ? 1 : -1))[0];
    for (let i = 0; i < 80 && (await shift())?.state !== 'Closed'; i++) await page.waitForTimeout(500);
    const sent = await shift();
    assert.deepEqual([sent.state, sent.data.CountedCash, sent.data.OverShort], ['Closed', 1150, 0]);
    const { data: approval } = await boss.get(sent.data.Approval);
    assert.deepEqual([approval.Action, approval.Subject, approval.BusinessDate, approval.Reason], ['LateShift', sent.id, worked, 'No internet for two days']);
    const sales = await boss.list('sale', { where: { Shift: sent.id } });
    assert.equal(sales.length, 3);
    assert.deepEqual([...new Set(sales.map((sale) => `${sale.state} ${sale.data.BusinessDate}`))], [`Completed ${worked}`]);
    assert.equal((await boss.list('saleLine', { where: { Item: item } })).filter((line) => sales.some((sale) => sale.id === line.data.Sale)).length, 3);
    await picture('sent');
    assert.deepEqual(problems, []);
    console.log(`ok   a day without internet, sent two days later with a supervisor's password, keeps its own date, at ${width} px`);
  } catch (error) {
    process.exitCode = 1;
    await picture('failed');
    console.log(`FAIL at ${width} px\n${error.stack.split('\n').slice(0, 10).join('\n')}\n${problems.join('\n')}`);
  }
  await context.close();
}

for (const width of [1280, 390]) await atWidth(width);
await browser.close();
await site.close();
