// What a new visitor does first in each practice business: opened for the first time, as the person it starts with, by the menus alone.
// Run: node tests/browser/first-steps.spec.mjs [hotel, shop or construction]. SHOTS=<folder> keeps the pictures.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';
import { serve } from './server.mjs';

const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');

/** A browser that was never here: nothing is stored, so the sample is made anew and nobody chose a role. */
async function visit(browser, site, width) {
  const context = await browser.newContext({ viewport: { width, height: width < 700 ? 844 : 900 }, timezoneId: 'Asia/Manila', hasTouch: width < 700, isMobile: width < 700 });
  const page = await context.newPage();
  page.setDefaultTimeout(8000);
  const problems = [];
  page.on('console', (m) => { if (['error', 'warning'].includes(m.type()) && !/404/.test(m.text())) problems.push(m.text()); });
  page.on('pageerror', (e) => problems.push(e.message));
  await page.goto(`${site.url}/index.html`);
  const [main, dialog] = [page.locator('main'), page.getByRole('dialog')];
  await main.getByRole('heading', { level: 1 }).waitFor({ timeout: 60000 });
  const button = (label, scope = page) => scope.getByRole('button', { name: label }).first();
  const link = (name, scope) => scope.getByRole('link', { name, exact: true }).first();
  const closed = () => dialog.waitFor({ state: 'detached' });
  return {
    page, main, dialog, button, closed, problems, width,
    box: (label, scope = page) => scope.getByLabel(new RegExp(`^${label}( optional)?$`)).and(page.locator('input, select')).first(),
    sees: (text, scope = main) => scope.getByText(text).first().waitFor(),
    text: async (scope = main) => (await scope.innerText()).replace(/\s+/g, ' '),
    async open(part, screen) {
      const parts = page.getByRole('navigation', { name: 'Parts' });
      if (await link(part, parts).isVisible()) {
        await link(part, parts).click();
        if (width < 700) await button(`All ${part} screens`).click();
        await link(screen, width < 700 ? dialog : parts.locator('.screens')).click();
      } else {
        await button('More', parts).click();
        await link(screen, dialog.getByRole('navigation', { name: part })).click();
      }
      await main.getByRole('heading', { level: 1 }).waitFor();
    },
    async choose(business) {
      await page.locator('.rail-foot button:visible, .top button:visible').last().click();
      await dialog.getByLabel('Business').selectOption({ label: business });
      await dialog.getByText(business).first().waitFor({ timeout: 60000 });
      await page.waitForFunction(() => !document.querySelector('dialog select')?.disabled, null, { timeout: 60000 });
      assert.match((await dialog.innerText()).replace(/\s+/g, ' '), /Role Owner/);
      await page.keyboard.press('Escape');
      await closed();
    },
  };
}

const readyToWork = async ({ main }) => assert.equal(await main.getByText(/no open shift|No shift is open|Which drawer do you work from/).count(), 0, 'The person who starts has to open a shift first.');

async function hotel(at) {
  const { page, main, dialog, button, box, sees, closed, open, text } = at;
  await sees('Front desk');
  await readyToWork(at);
  await open('Hotel', 'New booking');
  await button(/^105/, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill('Maria Reyes');
  await page.getByText('Add new guest').first().click();
  await main.getByRole('radio', { name: 'Senior' }).check();
  await box('Senior citizen ID number').fill('SC-1234');
  await button(/^Save and check in/).click();
  await page.getByRole('heading', { name: 'Maria Reyes' }).waitFor();
  await readyToWork(at);

  await button(/^Take payment/).click();
  // Room 105 is 1,800.00 with VAT: 1,607.14 without it, less 20 percent.
  await dialog.getByRole('button', { name: '1,500', exact: true }).click();
  await sees('Change PHP 214.29', dialog);
  await button(/^Save the payment/, dialog).click();
  await closed();
  await button(/^Check out/, main).click();
  await sees('Nothing is left to pay', dialog);
  await button(/^Check out/, dialog).click();
  await closed();
  await sees('Checked out');

  await open('Reports', 'Hotel day');
  await sees('Cash at opening');
  const report = await text();
  // 5,000.00 at the front desk and 1,000.00 in the drawer of the owner.
  for (const line of ['Cash at opening 6,000.00', 'Office', 'Front desk']) assert.ok(report.includes(line), `The daily report should say "${line}". It says: ${report}`);
  await button(/Money taken in/, main).click();
  await sees('Maria Reyes', dialog);
  assert.match(await text(dialog), /1,285\.71/);
}

/** The first account that owes pays 100.00. */
async function receive(at, method) {
  const { page, main, dialog, button, box, sees, closed, open } = at;
  await open('Books', 'Owed by customers');
  await sees('Owed to the business');
  await main.getByRole('radio', { name: 'Those who owe' }).check();
  await main.locator('tbody tr').first().getByRole('button').first().click();
  await sees('Not paid yet');
  await readyToWork(at);
  await button('Receive a payment').click();
  await box('Amount to pay').fill('100');
  await dialog.getByRole('radio', { name: method, exact: true }).check();
  await button('Save the payment of PHP 100.00').click();
  await closed();
  await page.getByText(/PHP 100\.00 received from/).first().waitFor();
}

async function payOut({ page, dialog, button, box, sees, open, main }) {
  await open('Books', 'Money paid out');
  await button('Pay money out', main).click();
  await box('Paid to').fill('Corner store');
  await box('What for').fill('Pails');
  await box('Kind of cost').click();
  await box('Kind of cost').fill('6050');
  await page.getByRole('option', { name: /6050/ }).first().click();
  await box('Amount').fill('150');
  await button(/^Pay PHP 150\.00/).click();
  await sees(/Voucher CV-/, dialog);
  assert.match(await dialog.innerText(), /150\.00/);
}

async function shop(at) {
  const { page, main, dialog, button, closed, sees, open, choose, text } = at;
  await choose('Aling Nena General Store');
  await open('Till', 'Sell');
  await readyToWork(at);
  // F9 in the very moment the button can be pressed: a fast cashier must not lose it.
  await page.evaluate(() => {
    const ready = () => [...document.querySelectorAll('button[aria-keyshortcuts="F9"]')].some((b) => b.getAttribute('aria-disabled') !== 'true');
    const watch = new MutationObserver(() => {
      if (!ready()) return;
      watch.disconnect();
      document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: 'F9', bubbles: true, cancelable: true }));
    });
    watch.observe(document.body, { subtree: true, childList: true, attributes: true });
  });
  await page.getByRole('combobox', { name: 'Scan or type an item' }).fill('CAN-01');
  await page.keyboard.press('Enter');
  await dialog.getByText('To pay', { exact: true }).waitFor();
  await page.keyboard.type('100');
  await page.keyboard.press('Enter');
  await closed();
  await sees('Give change');
  await receive(at, 'Cash');
  await payOut(at);
  await button('Close', dialog).click();
  await closed();
  await open('Till', 'Shift');
  await sees('Cash that should be there');
  // 1,000.00 at the start, 26.00 for the sardines, 100.00 from the customer, less 150.00 for the pails.
  assert.match(await text(), /Cash that should be there 976\.00/);
}

async function construction(at) {
  const { page, main, dialog, button, box, closed, open, choose } = at;
  await choose('Kalachuchi Builders');
  await open('Projects', 'Projects');
  await main.getByText('Covered court, Cogon').first().click();
  await button('Record a payment', main).click();
  await box('Amount received').fill('5000');
  await button('Save the payment of PHP 5,000.00').click();
  await closed();
  await page.getByText(/PHP 5,000\.00 received for/).first().waitFor();
  await receive(at, 'Cash');
  await payOut(at);
  assert.equal(await dialog.count(), 1);
}

const site = await serve({});
const browser = await chromium.launch();
for (const [name, steps] of Object.entries({ hotel, shop, construction })) {
  if (process.argv[2] && process.argv[2] !== name) continue;
  for (const width of [1280, 390]) {
    const at = await visit(browser, site, width);
    try {
      await steps(at);
      assert.deepEqual(at.problems, []);
      console.log(`ok   first steps in the practice ${name} at ${width} px`);
    } catch (error) {
      process.exitCode = 1;
      console.log(`FAIL first steps in the practice ${name} at ${width} px\n${error.stack.split('\n').filter((l, i) => i < 5 || /spec/.test(l)).join('\n')}\n${at.problems.join('\n')}`);
    }
    if (process.env.SHOTS) await at.page.screenshot({ path: `${process.env.SHOTS}/first-${name}-${width}.png` });
    await at.page.context().close();
  }
}
await browser.close();
await site.close();
