// The till against a real server that tools/setup-business.mjs prepared: a supervisor's password for what needs one, and selling without internet.
//
//   SUITE_API=http://127.0.0.1:5005 SUITE_PASSWORDS=~/suite-passwords.csv node tests/browser/pos-live.spec.mjs
//
// SUITE_TILL is the cashier, jun when left out, SUITE_BOSS a supervisor, noel, and SUITE_OWNER the owner, liza. It makes entries, so run it on a server made for trying.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { ApiStore } from '../../web/engine/api-store.mjs';
import { run } from '../../web/engine/run.mjs';
import { today } from '../../web/shell/dates.mjs';
import { addItem } from '../../web/parts/inventory/commands.mjs';
import { packageDocument } from '../../web/package/suite.mjs';
import { STAFF_DOMAIN } from '../../tools/setup-business.mjs';
import { together } from './server.mjs';

const { SUITE_API, SUITE_PASSWORDS, SUITE_TILL = 'jun', SUITE_BOSS = 'noel', SUITE_OWNER = 'liza', SHOTS } = process.env;
if (!SUITE_API || !SUITE_PASSWORDS) throw new Error('Set SUITE_API and SUITE_PASSWORDS. The top of this file says what they are.');
const passwords = new Map(readFileSync(SUITE_PASSWORDS, 'utf8').trim().split('\n').slice(1).map((line) => line.trim().split(',')));
const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');

const [boss, owner] = [SUITE_BOSS, SUITE_OWNER].map(() => new ApiStore({ baseUrl: SUITE_API, packageDocument }));
await boss.login(`${SUITE_BOSS}@${STAFF_DOMAIN}`, passwords.get(SUITE_BOSS));
await owner.login(`${SUITE_OWNER}@${STAFF_DOMAIN}`, passwords.get(SUITE_OWNER));
const code = `T-${randomUUID().slice(0, 8)}`;
const item = (await run(boss, addItem, { code, name: `Soap ${code}`, unit: 'piece', price: 25, cost: 15, opening: { qty: 50 } }, { now: new Date(), businessDate: today(), user: boss.user, id: randomUUID })).result.id;
const onHand = async () => (await boss.list('stockLevel', { where: { Item: item } }))[0].data.Balance;

const site = await together(SUITE_API);
const browser = await chromium.launch();

async function signInAndOpen({ page, main, press }) {
  await page.goto(`${site.url}/index.html#pos-shift`);
  await page.getByLabel('User name').fill(SUITE_TILL);
  await page.getByLabel('Password').fill(passwords.get(SUITE_TILL));
  await press('Sign in');
  const opening = main.getByRole('button', { name: 'Open the shift' });
  await opening.or(main.getByRole('button', { name: 'Count and close the shift' })).first().waitFor();
  if (await opening.count()) {
    await main.getByLabel('Pieces of 100', { exact: true }).fill('10');
    await opening.click();
    await main.getByText('Ready for the next customer').waitFor();
  }
}

const askBoss = async (dialog) => {
  await dialog.getByLabel("Supervisor's sign-in name").fill(SUITE_BOSS);
  await dialog.getByLabel("Supervisor's password").fill(passwords.get(SUITE_BOSS));
};

async function lowerPriceTyped({ page, main, dialog, press }) {
  await page.keyboard.type(code);
  await page.keyboard.press('Enter');
  await main.getByRole('button', { name: /^Pay/, disabled: false }).waitFor();
  await page.keyboard.press('F3');
  await press('Change the price', dialog);
  await dialog.getByLabel(/^New price for one/).fill('20');
  await dialog.getByLabel('Why?').fill('Dented');
  await askBoss(dialog);
}

async function lowerPrice(at) {
  await lowerPriceTyped(at);
  await at.press('Use this price', at.dialog);
  await at.closed();
}

async function takeBack({ main, dialog, press, closed }) {
  await press('Take goods back', main);
  await press('Everything', dialog);
  await dialog.getByLabel('Why does it come back?').fill('Does not foam');
  await askBoss(dialog);
  await press('Give back 20.00', dialog);
  await closed();
  await main.getByText('What came back').waitFor();
}

/** Nobody can check a password without internet, so nothing is approved and nothing is kept to be sent later. */
async function noApprovalOffline({ page, main, dialog, press, closed }) {
  await lowerPriceTyped({ page, main, dialog, press });
  await dialog.getByText(/An approval needs the internet/).first().waitFor();
  await press('Use this price', dialog);
  await dialog.getByText('New price for one').first().waitFor();
  await page.keyboard.press('Escape');
  await closed();
}

/** The owner says whether goods taken off a sale that is not saved yet need a supervisor. The till reads it when it opens. */
async function unsavedNeedsApproval(value) {
  const [settings] = await owner.list('shopSetting');
  await owner.update(settings.id, { ...settings.data, UnsavedNeedsApproval: value });
}
async function takenOff({ page, main, dialog, press, closed }, width) {
  const askToTakeOff = async (needs) => {
    await unsavedNeedsApproval(needs);
    await page.reload();
    await page.getByRole('combobox', { name: 'Scan or type an item' }).waitFor();
    await page.keyboard.type(code);
    await page.keyboard.press('Enter');
    await main.getByRole('button', { name: /^Pay/, disabled: false }).waitFor();
    await page.keyboard.press('F3');
    await press('Take it off', dialog);
    await dialog.getByLabel('Why?').fill(`Too dear at ${width}`);
  };
  await askToTakeOff(false);
  assert.equal(await dialog.getByLabel("Supervisor's password").count(), 0, 'no supervisor is asked');
  await press('Take it off', dialog);
  await closed();
  await main.getByText('Ready for the next customer').waitFor();
  const said = async () => (await boss.list('auditNote')).filter(({ data }) => JSON.stringify(data).includes(`Too dear at ${width}`));
  for (let i = 0; i < 20 && (await said()).length === 0; i++) await page.waitForTimeout(500);
  const notes = await said();
  assert.equal(notes.length, 1, 'the activity log on the server says it once');
  assert.equal(notes[0].data.Action, 'Line taken off a sale');
  await askToTakeOff(true);
  await dialog.getByLabel("Supervisor's password").waitFor();
  await page.keyboard.press('Escape');
  await closed();
  await press(/^Pay/, main);
  await dialog.getByLabel('Cash received').waitFor();
  await press(/^Exact/, dialog);
  await press('Finish the sale', dialog);
  await closed();
}

async function atWidth(width) {
  const context = await browser.newContext({ viewport: { width, height: 844 }, timezoneId: 'Asia/Manila', hasTouch: width < 700, isMobile: width < 700 });
  const page = await context.newPage();
  page.setDefaultTimeout(40000);
  const problems = [];
  page.on('pageerror', (error) => problems.push(error.message));
  const main = page.locator('main');
  const dialog = page.getByRole('dialog').last();
  const picture = (label) => SHOTS && page.screenshot({ path: `${SHOTS}/live-${width}-${label}.png` });
  const closed = () => page.getByRole('dialog').waitFor({ state: 'detached' });
  const press = (label, scope = page) => scope.getByRole('button', { name: label }).first().click();
  const go = (hash) => page.evaluate((h) => { location.hash = h; }, hash);
  const sell = async (typed) => {
    await page.keyboard.type(typed);
    await page.keyboard.press('Enter');
    await press(/^Pay/, main);
    await dialog.getByLabel('Cash received').waitFor();
    await press(/^Exact/, dialog);
    await press('Finish the sale', dialog);
    await closed();
  };
  try {
    await signInAndOpen({ page, main, press });
    await go('#pos-sell');
    await page.getByRole('combobox', { name: 'Scan or type an item' }).waitFor();
    const before = await onHand();

    await sell(`2*${code}`);
    await main.getByText(/^Sale .+ saved$/).waitFor();
    await press('Open this sale');
    await press('Void', main);
    await dialog.getByLabel('Why?').fill('Wrong item');
    await dialog.getByLabel("Supervisor's sign-in name").fill(SUITE_BOSS);
    await dialog.getByLabel("Supervisor's password").fill('not the password');
    await press('Void the sale', dialog);
    await dialog.getByText('That name and password do not match.').first().waitFor();
    await picture('wrong-password');
    await dialog.getByLabel("Supervisor's password").fill(passwords.get(SUITE_BOSS));
    await press('Void the sale', dialog);
    await page.locator('[data-print="void-slip"]').waitFor();
    assert.match(await page.locator('[data-print="void-slip"]').innerText(), /Approved by: \w+/);
    await page.keyboard.press('Escape');
    await closed();
    assert.equal(await onHand(), before);

    await go('#pos-sell');
    await main.getByText('Ready for the next customer').waitFor();
    await lowerPrice({ page, main, dialog, press, closed });
    await picture('approved-price');
    await press(/^Pay/, main);
    await dialog.getByLabel('Cash received').waitFor();
    await press(/^Exact/, dialog);
    await press('Finish the sale', dialog);
    await closed();
    await press('Open this sale');
    await takeBack({ main, dialog, press, closed });
    assert.equal(await onHand(), before);

    await go('#pos-sell');
    await main.getByText('Ready for the next customer').waitFor();
    await page.waitForLoadState('networkidle');
    await context.setOffline(true);
    await sell(`3*${code}`);
    await main.getByRole('heading', { name: 'Sale kept on this device' }).waitFor();
    await main.getByText('No internet. You can keep selling').waitFor();
    await main.getByText(/1 sale kept on this device, not sent yet/).waitFor();
    await picture('offline');
    await sell(code);
    await main.getByText(/2 sales kept on this device, not sent yet/).waitFor();
    await noApprovalOffline({ page, main, dialog, press, closed });
    await picture('no-approval-offline');
    assert.equal(await onHand(), before);
    await context.setOffline(false);
    await main.getByText('No internet. You can keep selling').waitFor({ state: 'detached', timeout: 40000 });
    for (let i = 0; i < 20 && await onHand() !== before - 4; i++) await page.waitForTimeout(500);
    assert.equal(await onHand(), before - 4);
    await go('#pos-sales');
    await main.getByText('Finished').first().waitFor();
    await picture('sent');

    await go('#pos-sell');
    await takenOff({ page, main, dialog, press, closed }, width);
    assert.deepEqual(problems, []);
    console.log(`ok   a void, a lower price and a return by password, two sales without internet that arrive once, and a line taken off as the owner allows, at ${width} px`);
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
