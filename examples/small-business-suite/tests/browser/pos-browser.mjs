// What every till browser check needs: a page on the sample shop, short ways to find things, and a picture of each step.
// SHOTS=<folder> keeps the pictures. WIDTHS=390 runs one width only.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';
import { serve } from './server.mjs';

const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');
const WIDTHS = (process.env.WIDTHS ?? '1280,390').split(',').map(Number);

const PEOPLE = ['Owner', 'Supervisor', 'Front desk', 'Cashier', 'Housekeeping', 'Bookkeeper'];
const personId = (role) => `00000000-0000-4000-8000-${String(PEOPLE.indexOf(role) + 1).padStart(12, '0')}`;
export const barcode = (index) => `200000${String(index).padStart(6, '0')}`;

// The sample hotel with a till added, for what only a business with both can do.
const HOTEL_PARTS = "parts: ['hotel', 'pos', 'books']";
async function addTill(context, site) {
  await context.route('**/demo/index.mjs', async (route) => {
    const text = await (await fetch(`${site.url}/demo/index.mjs`)).text();
    assert.ok(text.includes(HOTEL_PARTS), 'the sample hotel has other parts now');
    await route.fulfill({ contentType: 'text/javascript', body: text.replace(HOTEL_PARTS, "parts: ['hotel', 'pos', 'inventory', 'books']") });
  });
}

/** The sample shop of a business that is not registered for VAT. */
async function withoutVat(context, site) {
  await context.route('**/demo/shop.mjs', async (route) => {
    const text = await (await fetch(`${site.url}/demo/shop.mjs`)).text();
    assert.ok(text.includes('VatRegistered: vat'), 'the sample shop sets its taxes in another way now');
    await route.fulfill({ contentType: 'text/javascript', body: text.replace('VatRegistered: vat', 'VatRegistered: false') });
  });
}

async function openShop(browser, site, name, width, { role, business, vat, start }) {
  const context = await browser.newContext({ viewport: { width, height: width < 700 ? 844 : 900 }, timezoneId: 'Asia/Manila', hasTouch: width < 700, isMobile: width < 700 });
  if (business === 'hotel') await addTill(context, site);
  if (!vat) await withoutVat(context, site);
  await context.addInitScript(([id, which]) => { localStorage.setItem('suite:demo-user', localStorage.getItem('suite:demo-user') ?? JSON.stringify(id)); localStorage.setItem('suite:demo-business', JSON.stringify(which)); }, [personId(role), business]);
  const page = await context.newPage();
  page.setDefaultTimeout(8000);
  const problems = [];
  page.on('console', (m) => { if (['error', 'warning'].includes(m.type()) && !/404/.test(m.text())) problems.push(m.text()); });
  page.on('pageerror', (e) => problems.push(e.message));
  const main = page.locator('main');
  const dialog = page.getByRole('dialog').last();
  let step = 0;
  const picture = (label) => process.env.SHOTS && page.getByRole('dialog').count().then((open) => page.screenshot({ path: `${process.env.SHOTS}/${name}-${width}-${label}.png`, fullPage: !open }));
  await page.goto(`${site.url}/index.html#${start}`);
  const box = page.getByRole('combobox', { name: 'Scan or type an item' });
  // Not everybody may sell, so another first page is ready when it has a heading.
  await (start === 'pos-sell' ? box : main.getByRole('heading', { level: 1 })).waitFor({ timeout: 90000 }).catch(async (error) => { throw new Error(`The shop did not open. The part says: ${await page.evaluate(() => import('./parts/pos/index.mjs').then(() => 'nothing', (e) => e.message))}`, { cause: error }); });
  return {
    page, main, dialog, problems, picture, width, scanBox: box,
    keep: async (label) => {
      const wide = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
      assert.ok(wide <= 0, `${label} at ${width} px is ${wide} px too wide`);
      step += 1;
      await picture(`${String(step).padStart(2, '0')}-${label}`);
    },
    /** As a scanner does it: the digits at once, then Enter. */
    scan: async (code) => { await box.focus(); await page.keyboard.insertText(code); await page.keyboard.press('Enter'); },
    button: (label, scope = page) => scope.getByRole('button', { name: label }).first(),
    box: (label, scope = page) => scope.getByLabel(label instanceof RegExp ? label : new RegExp(`^${label.replace(/[?.()]/g, '\\$&')}( optional)?$`)).and(page.locator('input, textarea, select')).first(),
    go: (hash) => page.evaluate((h) => { location.hash = h; }, hash),
    sees: (text, scope = main) => scope.getByText(text).first().waitFor(),
    closed: () => page.getByRole('dialog').waitFor({ state: 'detached' }),
    text: async (scope = main) => (await scope.innerText()).replace(/\s+/g, ' '),
    signAs: async (other) => { await page.evaluate((id) => localStorage.setItem('suite:demo-user', JSON.stringify(id)), personId(other)); await page.reload(); },
  };
}

/** Runs the steps on the sample shop, once on a desk screen and once on a phone. The page must report no fault of its own. */
export async function check(name, title, steps, { role = 'Cashier', business = 'shop', vat = true, start = 'pos-sell' } = {}) {
  const site = await serve({});
  const browser = await chromium.launch();
  await Promise.all(WIDTHS.map(async (width) => {
    let shop = null;
    try {
      shop = await openShop(browser, site, name, width, { role, business, vat, start });
      await steps(shop);
      assert.deepEqual(shop.problems, []);
      console.log(`ok   ${title} at ${width} px`);
    } catch (error) {
      process.exitCode = 1;
      await shop?.picture('failed');
      console.log(`FAIL ${title} at ${width} px\n${error.stack.split('\n').filter((l, i) => i < 12 || /spec/.test(l)).join('\n')}\n${shop?.problems.join('\n') ?? ''}`);
    }
  }));
  await browser.close();
  await site.close();
}
