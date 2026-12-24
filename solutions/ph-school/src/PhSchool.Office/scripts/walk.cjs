// Walks every role through its work against a running trial host, on a phone and on a wide screen.
//   PHSCHOOL_URL=http://localhost:8080 PHSCHOOL_PASSWORD_FILE=... node walk.cjs [folder for screenshots]
// PHSCHOOL_BLANKS=folder with sf6.xlsx and sf10-jhs.xlsx adds the walk of the official forms.
// It needs Playwright, and the two sample schools the trial host makes. Every name it types is made up.
const fs = require('node:fs');
const path = require('node:path');
const { chromium } = require('playwright');

const URL_ = process.env.PHSCHOOL_URL ?? 'http://localhost:8080';
const password = fs.readFileSync(process.env.PHSCHOOL_PASSWORD_FILE, 'utf8').trim();
const shots = process.argv[2];
const only = process.env.WALK_ONLY?.split(',');
const NASTY = '<img onerror=alert(1) src=x>';

// The server refuses < and > in a name, so a bad name is put into its answer to see that the page would still show it as text.
const spoil = page => page.route('**/api/contents?contentType=learner&*', async route => {
  const response = await route.fetch();
  const body = await response.json();
  for (const l of body.items) l.data.FirstName += NASTY;
  await route.fulfill({ response, json: body });
});

let checks = 0;
let last = null;
const problems = [];
const is = (what, actual, expected) => {
  checks++;
  if (JSON.stringify(actual) !== JSON.stringify(expected)) problems.push(`${what}: ${JSON.stringify(actual)} and not ${JSON.stringify(expected)}`);
};
const ok = (what, value) => is(what, Boolean(value), true);
const peso = n => `${n < 0 ? '-' : ''}₱${Math.abs(n).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;

// Asks the API the same question the screen asked, as the same person, so the two can be compared.
async function signInToApi(school, role) {
  const headers = { 'X-Tenant': school, 'Content-Type': 'application/json' };
  const answer = await (await fetch(`${URL_}/api/auth/login`, { method: 'POST', headers, body: JSON.stringify({ username: `${role}@${school}.example`, password }) })).json();
  const ask = async (method, where, body) => {
    const response = await fetch(URL_ + where, { method, headers: { ...headers, Authorization: `Bearer ${answer.token}` }, body: body && JSON.stringify(body) });
    const text = await response.text();
    return { status: response.status, body: text.startsWith('{') ? JSON.parse(text) : text };
  };
  return { get: async where => (await ask('GET', where)).body, ask };
}

async function office(browser, width, role, school = 'sample-one') {
  const context = await browser.newContext({ viewport: { width, height: 900 }, colorScheme: width < 600 ? 'light' : process.env.WALK_DARK ? 'dark' : 'light' });
  const page = await context.newPage();
  last = page;
  page.setDefaultTimeout(Number(process.env.WALK_PATIENCE ?? 30) * 1000);
  const log = { console: [], outside: [], urls: [] };
  page.on('console', m => log.console.push(m.text()));
  page.on('pageerror', e => log.console.push(e.stack));
  page.on('dialog', d => { log.dialog = d.message(); d.accept(); });
  waiting.set(page, new Set());
  for (const over of ['requestfinished', 'requestfailed']) page.on(over, r => waiting.get(page).delete(r));
  page.on('request', r => { if (r.isNavigationRequest()) waiting.get(page).clear(); waiting.get(page).add(r); log.urls.push(r.url()); if (!r.url().startsWith(URL_) && !r.url().startsWith('blob:')) log.outside.push(r.url()); });
  // The list of staff is asked for, and may not be in the server yet.
  page.on('response', r => { if (r.status() === 404 && r.url().endsWith('/api/schools/staff')) it.refusals++; });
  await page.goto(URL_);
  await page.fill('[data-field=school]', school);
  await page.fill('[data-field=username]', `${role}@${school}.example`);
  await page.fill('[data-field=password]', password);
  await page.keyboard.press('Enter');
  await page.waitForSelector('#tabs a');
  const it = {
    page, log, width, role, refusals: 0,
    tab: async name => { await page.click(`#tabs >> text="${name}"`); await quiet(page); },
    field: (name, value) => page.locator(`[data-field=${name}]:visible`).last()[typeof value === 'object' ? 'selectOption' : 'fill'](value),
    shot: async name => {
      const sideways = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
      is(`${role} ${width} ${name} scrolls sideways`, sideways, 0);
      const small = await page.evaluate(() => [...document.querySelectorAll('#view button, #view select, #view input:not([type=checkbox]), #tools button, #tools select, nav a')]
        .filter(e => e.offsetParent && e.getBoundingClientRect().height < 43.5).map(e => e.outerHTML.slice(0, 90)));
      is(`${role} ${width} ${name} has targets under 44px`, small, []);
      if (shots) await page.screenshot({ path: path.join(shots, `${role}-${width}-${name}.png`), fullPage: true });
    },
    async end() {
      // The browser itself writes a line for every refused request. The walk says how many it caused on purpose.
      const refused = log.console.filter(m => /status of 4\d\d/.test(m));
      is(`${role} ${width} refused requests`, refused.length, it.refusals);
      is(`${role} ${width} console`, log.console.filter(m => !refused.includes(m)), []);
      is(`${role} ${width} requests outside`, log.outside, []);
      ok(`${role} ${width} asked the server something`, log.urls.length > 5);
      const stored = await page.evaluate(() => JSON.stringify([{ ...localStorage }, Object.keys(sessionStorage)]));
      is(`${role} ${width} keeps on the computer`, stored, JSON.stringify([{ 'school-office-school': school }, ['school-office']]));
      const told = log.urls.concat(page.url()).map(decodeURIComponent).filter(u => /Halimbawa|Subok|Kunwari|onerror|9999\d{8}|eyJ/.test(u));
      is(`${role} ${width} puts private things in an address`, told, []);
      await page.click('#sign-out');
      await page.waitForSelector('[data-field=password]');
      is(`${role} ${width} keeps after signing out`, await page.evaluate(() => sessionStorage.length), 0);
      await context.close();
    },
  };
  await quiet(page);
  return it;
}

// Playwright counts a page as idle once and for all, so the walk counts the open requests itself.
const waiting = new WeakMap();
const quiet = async page => {
  const until = Date.now() + 60_000;
  for (let still = 0; still < 3;) {
    if (Date.now() > until) throw new Error(`Still open: ${[...waiting.get(page)].map(r => `${r.method()} ${r.url()}`).join(', ')}`);
    await page.waitForTimeout(40);
    still = waiting.get(page).size ? 0 : still + 1;
  }
  await page.waitForFunction(() => !document.querySelector('#view.busy, form.busy'));
};
const text = (page, selector) => page.locator(selector).first().innerText();
// The sample year is 2027, so most dates typed here are asked about. The walk says yes, as a person would.
const press = async (page, selector) => {
  await page.locator(selector).first().click();
  await quiet(page);
  if (await page.locator('[data-sure]:visible').count()) { await page.click('[data-sure]'); await quiet(page); }
};
const saved = page => page.waitForSelector('.done:focus');

const parts = Object.assign({}, ...['office', 'teacher', 'setup', 'records', 'safety', 'care'].map(file => require(`./walk-${file}.cjs`)));

(async () => {
  const browser = await chromium.launch();
  try {
    for (const width of (process.env.WALK_WIDTHS ?? '390,1280').split(',').map(Number)) {
      // Each run adds its own learner, so it can be repeated on the same database.
      const run = String(Date.now()).slice(-8);
      const name = [...run].map(d => 'abcdefghij'[d]).join('');
      const world = { browser, width, run: name, lrn: `9999${run}`, lastName: `Kunwari${name}`, URL: URL_, password };
      const tools = { office: (role, school) => office(browser, width, role, school), signInToApi, is, ok, peso, quiet, text, press, saved, spoil, NASTY };
      for (const [name, walk] of Object.entries(parts)) {
        const before = checks;
        if (only && !only.includes(name)) continue;
        try {
          await walk(world, tools);
        } catch (e) {
          problems.push(`${name} ${width} stopped: ${e.stack}`);
          if (shots && last) await last.screenshot({ path: path.join(shots, `stopped-${name}-${width}.png`), fullPage: true }).catch(() => {});
        }
        console.log(`${width} ${name}: ${checks - before} checks, ${problems.length} problems`);
      }
    }
  } finally {
    await browser.close();
  }
  for (const p of problems) console.error('PROBLEM', p);
  process.exitCode = problems.length || checks < 20 ? 1 : 0;
})().catch(e => { for (const p of problems) console.error('PROBLEM', p); console.error(e); process.exitCode = 1; });
