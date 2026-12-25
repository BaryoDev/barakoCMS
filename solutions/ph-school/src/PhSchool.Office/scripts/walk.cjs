// Walks every role through its work against a running trial host, on a phone and on a wide screen.
//   PHSCHOOL_URL=http://localhost:8080 PHSCHOOL_PASSWORD_FILE=... node walk.cjs [folder for screenshots]
// PHSCHOOL_BLANKS=folder with the official blanks adds the walk of the official forms. walk-records.cjs has their file names.
// Both widths sign in more often than the host lets one address, 60 times in 15 minutes: start it with RateLimiting__Auth__PermitLimit=2000.
// PHSCHOOL_ADMIN_PASSWORD_FILE adds the walk of the Staff screen, which only admin has.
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
const spoil = page => page.route('**/api/schools/learners/search', async route => {
  const response = await route.fetch();
  const body = await response.json();
  for (const l of body.items) l.displayName += NASTY;
  await route.fulfill({ response, json: body });
});

// When each request to the server left, since an address may only send so many a minute.
const sent = [];
const mostInAMinute = () => { let [most, from] = [0, 0]; sent.sort((a, b) => a - b).forEach((at, i) => { while (at - sent[from] >= 60_000) from++; most = Math.max(most, i - from + 1); }); return most; };

const peso = n => `${n < 0 ? '-' : ''}₱${Math.abs(n).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;

// Asks the API the same question the screen asked, as the same person, so the two can be compared.
async function signInToApi(school, role, who = { name: `${role}@${school}.example`, password }) {
  const headers = { 'X-Tenant': school, 'Content-Type': 'application/json' };
  const answer = await (await fetch(`${URL_}/api/auth/login`, { method: 'POST', headers, body: JSON.stringify({ username: who.name, password: who.password }) })).json();
  const ask = async (method, where, body) => {
    sent.push(Date.now());
    const response = await fetch(URL_ + where, { method, headers: { ...headers, Authorization: `Bearer ${answer.token}` }, body: body && JSON.stringify(body) });
    if (response.status === 429) { await new Promise(next => setTimeout(next, 1000 * Number(response.headers.get('Retry-After') ?? 10))); return ask(method, where, body); }
    const text = await response.text();
    return { status: response.status, body: text.startsWith('{') ? JSON.parse(text) : text };
  };
  const get = async where => (await ask('GET', where)).body;
  const all = async type => {
    const rows = [];
    for (let page = 1; ; page++) {
      const answer = await get(`/api/contents?contentType=${type}&pageSize=100&page=${page}`);
      rows.push(...answer.items);
      if (!answer.hasNextPage) return rows;
    }
  };
  return { get, ask, all };
}

async function office(browser, state, role, school = 'sample-one', who = { name: `${role}@${school}.example`, password }) {
  const { width, is, ok } = state;
  const context = await browser.newContext({ viewport: { width, height: 900 }, colorScheme: width < 600 ? 'light' : process.env.WALK_DARK ? 'dark' : 'light' });
  const page = await context.newPage();
  state.last = page;
  // Longer than the minute after which the server answers again, since the two widths together ask as much as an office.
  page.setDefaultTimeout(Number(process.env.WALK_PATIENCE ?? 75) * 1000);
  const log = { console: [], outside: [], urls: [], signedOut: 0 };
  // The server ends every session of the person, so a real sign-out would stop the walk of the other width.
  await context.route('**/api/auth/logout', route => { log.signedOut++; return route.fulfill({ json: {} }); });
  page.on('console', m => log.console.push(m.text()));
  page.on('pageerror', e => log.console.push(e.stack));
  page.on('dialog', d => { log.dialog = d.message(); d.accept(); });
  waiting.set(page, new Set());
  const since = new Map();
  page.on('request', r => since.set(r, Date.now()));
  for (const over of ['requestfinished', 'requestfailed']) page.on(over, r => { const took = Date.now() - since.get(r); if (took > 3000) console.log(`${width} ${role}: ${r.method()} ${new URL(r.url()).pathname} took ${Math.round(took / 1000)} s`); });
  for (const over of ['requestfinished', 'requestfailed']) page.on(over, r => waiting.get(page).delete(r));
  page.on('request', r => { if (/\/api\//.test(r.url())) sent.push(Date.now()); if (r.isNavigationRequest()) waiting.get(page).clear(); waiting.get(page).add(r); log.urls.push(r.url()); if (!r.url().startsWith(URL_) && !r.url().startsWith('blob:')) log.outside.push(r.url()); });
  await page.goto(URL_);
  await page.fill('[data-field=school]', school);
  await page.fill('[data-field=username]', who.name);
  await page.fill('[data-field=password]', who.password);
  await page.keyboard.press('Enter');
  await page.waitForSelector(who.waitFor ?? '#tabs a');
  const it = {
    page, log, width, role, shots, refusals: 0,
    tab: async name => { await page.click(`#tabs >> text="${name}"`); await quiet(page); },
    field: (name, value) => page.locator(`[data-field="${name}"]:visible`).last()[typeof value === 'object' ? 'selectOption' : 'fill'](value),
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
      // A school year of these is thousands of entries. The module answers one class and term, or one section and day, at once.
      is(`${role} ${width} reads scores, ratings or marks entry by entry`, log.urls.filter(u => /contentType=(class-record-item|score|score-excuse|learning-rating|year-end-rating|attendance-day)&/.test(u)), []);
      await page.click('#sign-out');
      await page.waitForSelector('[data-field=password]');
      is(`${role} ${width} tells the server of the sign-out`, log.signedOut, 1);
      is(`${role} ${width} keeps after signing out`, await page.evaluate(() => sessionStorage.length), 0);
      await context.close();
    },
  };
  await quiet(page);
  return it;
}

// Playwright counts a page as idle once and for all, so the walk counts the open requests itself.
const waiting = new WeakMap();
const open = page => [...waiting.get(page)].map(r => `${r.method()} ${r.url()}`).join(', ');
const quiet = async page => {
  const until = Date.now() + 90_000;
  for (let still = 0; still < 3;) {
    if (Date.now() > until) throw new Error('The page is never quiet');
    await page.waitForTimeout(40);
    still = waiting.get(page).size ? 0 : still + 1;
  }
  await page.waitForFunction(() => !document.querySelector('.busy'));
  if (waiting.get(page).size) await quiet(page);
};
const text = (page, selector) => page.locator(selector).first().innerText();
// The sample year is 2027, so most dates typed here are asked about. The walk says yes, as a person would.
const press = async (page, selector) => {
  await page.locator(selector).first().click();
  await quiet(page);
  if (await page.locator('[data-sure]:visible').count()) { await page.click('[data-sure]'); await quiet(page); }
};
// Types into a box that looks for learners, and gives the choices that open.
const offered = async (page, field, text) => {
  const box = page.locator(`[data-field=${field}]`);
  await box.pressSequentially(text.slice(-3), { delay: 5 });
  await box.fill(text);
  const list = await box.getAttribute('list');
  await page.waitForFunction(id => document.getElementById(id).options.length, list);
  return page.locator(`#${list} option`).evaluateAll(all => all.map(x => x.value));
};
const saved = page => page.waitForSelector('.done:focus');

const parts = Object.assign({}, ...['office', 'teacher', 'setup', 'records', 'safety', 'care', 'grades', 'cards', 'staff', 'money', 'paper'].map(file => require(`./walk-${file}.cjs`)));

// What only one of the two widths may do at a time, since both work on the records of the same school.
const SHARED = { cashier: 'money', leaving: 'money', vouchers: 'money', safety: 'money', grades: 'money', ratings: 'money', cards: 'money', anotherPerson: 'money', twoChildren: 'money', voucherMoney: 'money' };
const turns = new Map();
async function inTurn(name, run) {
  const before = turns.get(name);
  let done;
  if (name) turns.set(name, new Promise(next => { done = next; }));
  await before;
  try { await run(); } finally { done?.(); }
}

async function walkAt(width, index) {
  const browser = await chromium.launch();
  let [checks, before] = [0, 0];
  const problems = [];
  const is = (what, actual, expected) => {
    checks++;
    if (JSON.stringify(actual) !== JSON.stringify(expected)) problems.push(`${what}: ${JSON.stringify(actual)} and not ${JSON.stringify(expected)}`);
  };
  const ok = (what, value) => is(what, Boolean(value), true);
  // Each run adds its own learners, so it can be repeated on the same database.
  const run = String(Date.now() + index).slice(-8);
  const name = [...run].map(d => 'abcdefghij'[d]).join('');
  const world = { browser, width, run: name, lrn: `9999${run}`, lastName: `Kunwari${name}`, URL: URL_, password };
  const state = { width, is, ok, last: null };
  const tools = { width, shots, office: (role, school, who) => office(browser, state, role, school, who), signInToApi, staffPassword: password, is, ok, peso, quiet, text, press, offered, saved, spoil, NASTY };
  const all = Object.entries(parts).filter(([part]) => !only || only.includes(part));
  // The second width begins in the middle, so the two seldom wait for each other.
  const from = Math.floor(all.length / 2) * (index % 2);
  try {
    for (const [part, walk] of [...all.slice(from), ...all.slice(0, from)]) {
      const seen = problems.length;
      await inTurn(SHARED[part], async () => {
        const started = Date.now();
        try { await walk(world, tools); } catch (e) {
          problems.push(`${part} ${width} stopped: ${e.stack}\nstill open: ${state.last ? open(state.last) : ''}`);
          if (shots && state.last) await state.last.screenshot({ path: path.join(shots, `stopped-${part}-${width}.png`), fullPage: true }).catch(() => {});
        }
        console.log(`${width} ${part}: ${checks - before} checks, ${problems.length - seen} problems, ${Math.round((Date.now() - started) / 1000)} s`);
        before = checks;
      });
    }
  } finally {
    await browser.close();
  }
  return { checks, problems };
}

(async () => {
  const widths = (process.env.WALK_WIDTHS ?? '390,1280').split(',').map(Number);
  const answers = await Promise.all(widths.map(walkAt));
  const problems = answers.flatMap(a => a.problems);
  for (const p of problems) console.error('PROBLEM', p);
  const checks = answers.reduce((sum, a) => sum + a.checks, 0);
  console.log(`${sent.length} requests, ${mostInAMinute()} in the busiest minute`);
  console.log(`${checks} checks, ${problems.length} problems`);
  process.exitCode = problems.length || checks < 20 ? 1 : 0;
})().catch(e => { console.error(e); process.exitCode = 1; });
