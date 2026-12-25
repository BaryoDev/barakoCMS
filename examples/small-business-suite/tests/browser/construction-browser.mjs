// A page on the practice contractor, short ways to find things, and a picture of each step. SHOTS=<folder> keeps the pictures, ONLY=<name> runs one check.
// With `server` the same is done on a running barakoCMS by one person of the staff.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';
import { serve, WEB } from './server.mjs';

const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');

const PEOPLE = ['Owner', 'Supervisor', 'Front desk', 'Cashier', 'Housekeeping', 'Bookkeeper', 'Site engineer'];
const personId = (role) => `00000000-0000-4000-8000-${String(PEOPLE.indexOf(role) + 1).padStart(12, '0')}`;
const escaped = (text) => text.replace(/[?.()%]/g, '\\$&');

/** Lets the page speak to a real server as if it came from there, and signs a person in. */
async function signIn(page, site, { api, person, password }) {
  await page.route(`${site.url}/{api,health}{/**,}`, async (route) => {
    const { pathname, search } = new URL(route.request().url());
    const failed = (error) => { if (!page.isClosed()) throw error; };
    await route.fetch({ url: `${api}${pathname}${search}`, timeout: 0 }).then((response) => route.fulfill({ response })).catch(failed);
  });
  await page.goto(`${site.url}/index.html`);
  await page.getByLabel('User name').fill(person);
  await page.getByLabel('Password').fill(password);
  await page.getByRole('button', { name: 'Sign in', exact: true }).click();
  await page.locator('main').getByRole('heading', { level: 1 }).waitFor({ timeout: 60000 });
}

async function openPage(browser, site, { name, width, role, start, business, server }) {
  const context = await browser.newContext({ viewport: { width, height: width < 700 ? 844 : 900 }, timezoneId: 'Asia/Manila', hasTouch: width < 700 });
  await context.addInitScript(([id, sample]) => { localStorage.setItem('suite:demo-user', JSON.stringify(id)); localStorage.setItem('suite:demo-business', JSON.stringify(sample)); }, [personId(role), business]);
  const page = await context.newPage();
  page.setDefaultTimeout(server ? 60000 : 12000);
  const problems = [];
  // Two widths work on one server at once. A refusal for coming second is tried again by the app, and each step checks what came of it.
  const expected = server ? /404|status of 4(09|22)/ : /404/;
  page.on('console', (m) => { if (['error', 'warning'].includes(m.type()) && !expected.test(m.text())) problems.push(m.text()); });
  page.on('pageerror', (e) => problems.push(e.stack));
  page.on('response', async (answer) => { if (answer.status() === 400) problems.push(`400 at ${answer.url()}: ${await answer.text().catch(() => '')}`.slice(0, 600)); });
  const main = page.locator('main');
  const dialog = page.getByRole('dialog');
  let step = 0;
  const picture = (label) => process.env.SHOTS && dialog.count().then((open) => page.screenshot({ path: `${process.env.SHOTS}/${name}-${width}-${label}.png`, fullPage: !open }));
  if (server) await signIn(page, site, server);
  await page.goto(`${site.url}/index.html#${start}`);
  await main.getByRole('heading', { level: 1 }).waitFor({ timeout: 60000 });
  const box = (label, scope = page) => scope.getByLabel(label instanceof RegExp ? label : new RegExp(`^${escaped(label)}( optional)?$`)).and(page.locator('input, textarea, select')).first();
  const button = (label, scope = page) => scope.getByRole('button', { name: label }).first();
  return {
    page, main, dialog, problems, picture, box, button, width,
    async keep(label) {
      const wide = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
      assert.ok(wide <= 0, `${label} at ${width} px is ${wide} px too wide`);
      step += 1;
      await picture(`${String(step).padStart(2, '0')}-${label}`);
    },
    go: (hash) => page.evaluate((h) => { location.hash = h; }, hash),
    sees: (text, scope = main) => scope.getByText(text).first().waitFor(),
    closed: () => dialog.waitFor({ state: 'detached' }),
    async pick(label, text, scope = page) { await box(label, scope).click(); await box(label, scope).fill(text); await page.getByRole('option', { name: new RegExp(escaped(text), 'i') }).first().click(); },
    /** A reason is typed once its box has the focus and the screen was drawn, as a person would. */
    async because(text) { const reason = dialog.last().locator('input'); await reason.and(page.locator(':focus')).waitFor(); await page.evaluate(() => new Promise((done) => { requestAnimationFrame(() => setTimeout(done, 50)); })); await reason.fill(text); },
    text: async (scope = main) => (await scope.innerText()).replace(/\s+/g, ' '),
    /** The amount shown as a key figure or beside its label, as the text of a number. */
    async figure(label, scope = main) { return (await scope.innerText()).replace(/\s+/g, ' ').match(new RegExp(`${escaped(label)}[^0-9-]*(-?[0-9,]+\\.[0-9]{2})`, 'i'))?.[1] ?? null; },
  };
}

/** Another practice business in place of the usual ones. `seed` is the body of its seed(store, { today, ctx, run, commands, books }) as text. */
export const sampleWith = (seed) => ({
  '/demo/index.mjs': `import { run as send } from '../engine/run.mjs';
    import * as commands from '../parts/construction/commands.mjs';
    import * as books from '../parts/books/commands.mjs';
    export const businesses = [{ id: 'sample', name: 'Test Builders', place: 'Sample Town', parts: ['construction', 'books'], async seed(store, { users, newId, today }) {
      const ctx = { now: new Date(), businessDate: today, user: users[0], tenant: {}, shift: null, settings: {}, id: newId };
      const run = async (command, input) => (await send(store, command, input, ctx)).result;
      ${seed}
    } }];`,
});

/** Runs the steps on the practice contractor, once on a desk screen and once on a phone. The page must report no fault of its own. */
export async function check(name, title, steps, { role = 'Owner', start = 'construction-projects', business = 'construction', extra = {}, server = null } = {}) {
  if (process.env.ONLY && process.env.ONLY !== name) return;
  const answers = { ...extra };
  const site = await serve({ roots: [WEB], extra: answers });
  if (server) answers['/config.json'] = JSON.stringify({ baseUrl: site.url, staffDomain: server.staffDomain });
  const browser = await chromium.launch();
  await Promise.all([1280, 390].map(async (width) => {
    const at = await openPage(browser, site, { name, width, role, start, business, server });
    try {
      await steps(at);
      // A slow server makes the page keep its work and send it later, and what was never sent proves nothing.
      if (server) await at.page.waitForFunction(() => !document.querySelector('.waiting-count'), null, { timeout: 120_000 });
      assert.deepEqual(at.problems, []);
      console.log(`ok   ${title} at ${width} px`);
    } catch (error) {
      process.exitCode = 1;
      await at.picture('failed');
      console.log(`FAIL ${title} at ${width} px\n${error.stack.split('\n').filter((line, i) => i < 5 || /spec/.test(line)).join('\n')}\n${at.problems.join('\n')}`);
    }
    // A read still on its way would be refused by the closed page, with nobody left to catch that.
    await at.page.unrouteAll({ behavior: 'ignoreErrors' });
    await at.page.context().close();
  }));
  await browser.close();
  await site.close();
}
