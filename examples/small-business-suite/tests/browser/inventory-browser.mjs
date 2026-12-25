// What every stock browser check needs: a page on the demo shop, short ways to find things, and a picture of each step.
// SHOTS=<folder> keeps the pictures. OVERLAY=<folder> is searched before web/, for trying stand-in files.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';
import { serve, WEB } from './server.mjs';

const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');

const PEOPLE = ['Owner', 'Supervisor', 'Front desk', 'Cashier', 'Housekeeping', 'Bookkeeper', 'Site engineer', 'Stock clerk'];
const personId = (role) => `00000000-0000-4000-8000-${String(PEOPLE.indexOf(role) + 1).padStart(12, '0')}`;
const literal = (text) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

async function openShop(browser, site, { name, width, role, first }) {
  const context = await browser.newContext({ viewport: { width, height: width < 700 ? 844 : 900 }, timezoneId: 'Asia/Manila', hasTouch: width < 700 });
  await context.addInitScript((id) => {
    if (localStorage.getItem('suite:demo-user')) return;
    localStorage.setItem('suite:demo-business', JSON.stringify('shop'));
    localStorage.setItem('suite:demo-user', JSON.stringify(id));
  }, personId(role));
  const page = await context.newPage();
  page.setDefaultTimeout(8000);
  const problems = [];
  // A part that is not installed yet is a failed request, which the shell shows in Setup.
  page.on('console', (m) => { if (['error', 'warning'].includes(m.type()) && !/404/.test(m.text())) problems.push(m.text()); });
  page.on('pageerror', (e) => problems.push(e.message));
  const main = page.locator('main');
  const dialog = page.getByRole('dialog');
  let step = 0;
  const picture = (label) => process.env.SHOTS && dialog.count().then((open) => page.screenshot({ path: `${process.env.SHOTS}/${name}-${width}-${label}.png`, fullPage: !open }));
  await page.goto(`${site.url}/index.html#${first}`);
  await main.getByRole('heading').first().waitFor({ timeout: 30000 });
  assert.match(await page.evaluate(() => document.body.innerText), /Aling Nena General Store/, 'the demo shop is offered only when the Till is installed');
  const text = async (scope = main) => (await scope.innerText()).replace(/\s+/g, ' ');
  return {
    page, main, dialog, problems, picture, text, width, phone: width < 700,
    keep: async (label) => {
      const wide = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
      assert.ok(wide <= 0, `${label} at ${width} px is ${wide} px too wide`);
      step += 1;
      await picture(`${String(step).padStart(2, '0')}-${label}`);
    },
    button: (label, scope = page) => scope.getByRole('button', { name: label }).first(),
    box: (label, scope = page) => scope.getByLabel(label instanceof RegExp ? label : new RegExp(`^${literal(label)}( optional)?$`)).and(page.locator('input, textarea, select')).first(),
    go: (hash) => page.evaluate((h) => { location.hash = h; }, hash),
    sees: (what, scope = main) => scope.getByText(what).first().waitFor(),
    closed: () => dialog.waitFor({ state: 'detached' }),
    /** Hands the device to a person with another role. */
    as: async (other) => {
      await page.evaluate((id) => localStorage.setItem('suite:demo-user', JSON.stringify(id)), personId(other));
      await page.reload();
      await main.getByRole('heading').first().waitFor({ timeout: 30000 });
    },
    /** Finds an item in a search box by part of its name and takes it. */
    pick: async (label, find) => {
      const search = page.getByRole('combobox', { name: label }).first();
      await search.fill(find);
      await page.locator('[role="option"]').first().click();
    },
    /** The line of one item in a form, on a desk or on a phone. */
    line: (item) => page.locator('[data-line]').filter({ hasText: item }).first(),
  };
}

export const CORD = 'Extension cord 3 m';
/** Pesos in centavos, and back, for amounts that depend on what the demo shop sold and bought before. */
export const cents = (amount) => Math.round(Number(amount.replaceAll(',', '')) * 100);
export const pesos = (amount) => (amount / 100).toLocaleString('en-PH', { minimumFractionDigits: 2 });

export async function onHand({ go, page, sees, text }, item, unit) {
  await go('#inventory-stock');
  const search = page.getByPlaceholder('Scan, or type a name or code');
  await search.fill(item);
  await sees(item);
  const found = Number(new RegExp(`${literal(item)}.*?(-?\\d+) ${unit}`).exec(await text())?.[1]);
  await search.fill('');
  return found;
}

/** Leaves two extension cords on the shelf, which is where the shop buys more. */
export async function runLow(shop) {
  const { box, button, go, main, page, pick, sees } = shop;
  const extra = (await onHand(shop, CORD, 'piece')) - 2;
  if (extra <= 0) return;
  await go('#inventory-adjust');
  await main.getByRole('radio', { name: 'Damaged' }).check();
  await pick('Add an item', 'extension');
  await box(`How many are gone: ${CORD}`).fill(String(extra));
  await box('Note').fill('Frayed');
  await button('Correct the stock').click();
  await sees(/Stock of 1 item corrected in Store/, page.locator('body'));
}

/** Leaves everything but the cords off the orders. What else is low depends on what the demo shop sold. */
export async function orderCordsOnly({ line, page }) {
  await line(CORD).waitFor();
  const ticks = page.getByRole('checkbox', { name: /^Order / });
  for (const tick of await ticks.all()) if (!(await tick.evaluate((node) => node.getAttribute('aria-label') ?? node.labels[0]?.textContent)).includes(CORD)) await tick.uncheck();
}

/** Runs the steps on the demo shop once at a desk and once on a phone. The page must report no fault of its own. */
export async function check(name, title, steps, { role = 'Owner', first = 'inventory-stock', widths = [1280, 390] } = {}) {
  const site = await serve({ roots: [process.env.OVERLAY, WEB].filter(Boolean) });
  const browser = await chromium.launch();
  for (const width of widths) {
    const shop = await openShop(browser, site, { name, width, role, first });
    try {
      await steps(shop);
      assert.deepEqual(shop.problems, []);
      console.log(`ok   ${title} at ${width} px`);
    } catch (error) {
      process.exitCode = 1;
      await shop.picture('failed');
      console.log(`FAIL ${title} at ${width} px\n${error.stack.split('\n').filter((l, i) => i < 4 || /spec/.test(l)).join('\n')}\n${shop.problems.join('\n')}`);
    }
    await shop.page.context().close();
  }
  await browser.close();
  await site.close();
}
