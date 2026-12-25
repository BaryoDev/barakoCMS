// What every hotel browser check needs: a page on the sample hotel, short ways to find things, and a picture of each step.
// SHOTS=<folder> keeps the pictures. OVERLAY=<folder> is searched before web/, for trying stand-in files.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { serve, WEB } from './server.mjs';

const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');
const sample = readFileSync(new URL('./hotel-sample.mjs', import.meta.url));

const PEOPLE = ['Owner', 'Supervisor', 'Front desk', 'Cashier', 'Housekeeping', 'Bookkeeper'];
const personId = (role) => `00000000-0000-4000-8000-${String(PEOPLE.indexOf(role) + 1).padStart(12, '0')}`;

async function openHotel(browser, site, name, width, role, signIn) {
  const context = await browser.newContext({ viewport: { width, height: width < 700 ? 844 : 900 }, timezoneId: 'Asia/Manila', hasTouch: width < 700 });
  await context.addInitScript((id) => localStorage.setItem('suite:demo-user', JSON.stringify(id)), personId(role));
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
  await page.goto(`${site.url}/index.html#hotel-desk`);
  if (signIn) await signIn(page);
  // The two weeks of the demo hotel are made while it opens, which is slow on a busy machine.
  else await page.getByText('Opening the suite').waitFor({ state: 'detached', timeout: 60000 });
  return {
    page, main, dialog, problems, picture,
    keep: async (label) => {
      const wide = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
      assert.ok(wide <= 0, `${label} at ${width} px is ${wide} px too wide`);
      step += 1;
      await picture(`${String(step).padStart(2, '0')}-${label}`);
    },
    button: (label, scope = page) => scope.getByRole('button', { name: label }).first(),
    box: (label, scope = page) => scope.getByLabel(label instanceof RegExp ? label : new RegExp(`^${label.replace(/[?.()]/g, '\\$&')}( optional)?$`)).and(page.locator('input, textarea, select')).first(),
    go: (hash) => page.evaluate((h) => { location.hash = h; }, hash),
    sees: (text, scope = main) => scope.getByText(text).first().waitFor(),
    closed: () => dialog.waitFor({ state: 'detached' }),
    text: async (scope = main) => (await scope.innerText()).replace(/\s+/g, ' '),
  };
}

/** Runs the steps on the sample above, or with demo on the demo hotel itself: once on a desk screen and once on a phone, signed in with one role. site and signIn are for a running server. The page must report no fault of its own. */
export async function check(name, title, steps, { role = 'Front desk', demo = false, site: own, signIn } = {}) {
  const site = own ?? await serve({ roots: [process.env.OVERLAY, WEB].filter(Boolean), extra: demo ? {} : { '/demo/index.mjs': sample } });
  const browser = await chromium.launch();
  for (const width of [1280, 390]) {
    const hotel = await openHotel(browser, site, name, width, role, signIn);
    try {
      await steps(hotel);
      assert.deepEqual(hotel.problems, []);
      console.log(`ok   ${title} at ${width} px`);
    } catch (error) {
      process.exitCode = 1;
      await hotel.picture('failed');
      console.log(`FAIL ${title} at ${width} px\n${error.stack.split('\n').filter((l, i) => i < 4 || /spec/.test(l)).join('\n')}\n${hotel.problems.join('\n')}`);
    }
    await hotel.page.context().close();
  }
  await browser.close();
  if (!own) await site.close();
}

/** Opens a shift with 2,500.00 in the drawer. */
export async function openShift({ go, box, button, sees }) {
  await go('#hotel-shift');
  await box('Pieces of 1000').fill('2');
  await box('Pieces of 100').fill('5');
  await sees('2,500.00');
  await button('Open the shift').click();
  await sees('Count and close the shift');
}
