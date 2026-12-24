// Walks the whole story in a sandboxed frame under the page host's content policy, and fails on any
// console error, any sideways page scroll, or an answer that is not the expected one.
// Usage: node walk.cjs <site folder> <screenshot folder> [--cors]
// --cors lets the frame fetch its own files, which some hosts allow and some do not.
const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

const [site, shots] = process.argv.slice(2);
const cors = process.argv.includes('--cors');
const CSP = "default-src 'none'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval' blob:; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; font-src https://fonts.gstatic.com data:; img-src data: blob: 'self'; connect-src 'self'; worker-src blob: 'self'";
const TYPES = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.wasm': 'application/wasm' };

const server = http.createServer((request, response) => {
  const url = new URL(request.url, 'http://local');
  if (url.pathname === '/frame') {
    response.setHeader('Content-Type', 'text/html');
    response.end(`<!doctype html><title>host</title><style>body{margin:0}iframe{border:0;width:100vw;height:100vh;display:block}</style><iframe sandbox="allow-scripts" src="/site/index.html"></iframe>`);
    return;
  }
  const file = path.join(site, url.pathname.replace('/site/', ''));
  if (!url.pathname.startsWith('/site/') || !fs.existsSync(file)) {
    response.statusCode = url.pathname === '/favicon.ico' ? 204 : 404;
    response.end();
    return;
  }
  response.setHeader('Content-Type', TYPES[path.extname(file)] ?? 'application/octet-stream');
  response.setHeader('Content-Security-Policy', CSP);
  if (cors) response.setHeader('Access-Control-Allow-Origin', '*');
  let body = fs.readFileSync(file);
  const theme = /theme=(\w+)/.exec(request.headers.cookie ?? '')?.[1];
  if (theme && file.endsWith('index.html')) body = body.toString().replace('<html lang="en">', `<html lang="en" data-theme="${theme}">`);
  response.end(body);
});

async function story(browser, base, width, theme) {
  const context = await browser.newContext({ viewport: { width, height: width < 600 ? 800 : 860 }, hasTouch: width < 600 });
  await context.addCookies([{ name: 'theme', value: theme, url: base, sameSite: 'Lax' }]);
  const page = await context.newPage();
  const problems = [];
  page.on('console', m => { if (['error', 'warning'].includes(m.type())) problems.push(`${m.type()}: ${m.text()}`); });
  page.on('pageerror', e => problems.push('pageerror: ' + e.message));
  await page.goto(base + '/frame');
  const frame = page.frames().find(f => f.url().includes('/site/')) ?? await (await page.waitForSelector('iframe')).contentFrame();
  const on = selector => frame.locator(selector);
  const shot = async name => {
    const sideways = await frame.evaluate(() => document.documentElement.scrollWidth - innerWidth);
    assert.ok(sideways <= 0, `${name} at ${width} scrolls sideways by ${sideways}`);
    await page.screenshot({ path: path.join(shots, `${width}-${theme}-${name}.png`) });
    const tall = await frame.evaluate(() => document.documentElement.scrollHeight);
    await page.setViewportSize({ width, height: Math.min(tall, 5000) });
    await page.screenshot({ path: path.join(shots, `${width}-${theme}-${name}-full.png`) });
    await page.setViewportSize({ width, height: width < 600 ? 800 : 860 });
  };
  const tab = async name => { await on(`#tabs a[href="#${name}"]`).click(); };

  if (process.env.DEBUG) { await page.waitForTimeout(6000); console.log(problems, page.frames().map(f => f.url()), await frame.evaluate(() => document.body?.innerText.slice(0, 500))); }
  await on('#loading').waitFor();
  await page.screenshot({ path: path.join(shots, `${width}-${theme}-loading.png`) });
  await on('.pad tbody tr').first().waitFor({ timeout: 60000 });
  assert.equal(await frame.evaluate(() => self.origin), 'null');
  await shot('home');

  await on('.top .button.main').click();
  await on('#enrol').click();
  assert.match(await on('#lastName-error').textContent(), /last name/);
  await on('#fill-learner-11').click();
  await on('#middleName').fill('<b>Kumot</b>');
  await on('#lrn').fill('123');
  await on('#enrol').click();
  assert.match(await on('#lrn-error').textContent(), /12 digits/);
  await shot('learners');
  await on('#lrn').fill('999900000011');
  await on('#enrol').click();
  await on('#balance').waitFor();
  assert.equal(await on('#balance').textContent(), '₱38,925.50');
  assert.match(await on('#learner option:checked').textContent(), /Duyan, Ligaya </);

  await on('#amount').fill('100.005');
  await on('#post').click();
  assert.match(await on('#amount-error').textContent(), /two decimals/);
  await on('#amount').fill('99,999');
  await on('#post').click();
  assert.match(await on('#amount-error').textContent(), /more than the balance/);
  await on('#amount').fill('10,000.25');
  await on('#post').click();
  assert.equal(await on('#balance').textContent(), '₱28,925.25');
  await shot('tuition');
  await on('button.link', { hasText: 'Void this payment' }).first().click();
  await on('#void-now').click();
  assert.match(await on('#reason-error').textContent(), /why/);
  await on('#reason').fill('Typed twice');
  await shot('void');
  await on('#void-now').click();
  assert.equal(await on('#balance').textContent(), '₱38,925.50');
  await on('#undo').click();
  assert.equal(await on('#balance').textContent(), '₱28,925.25');
  const parts = await on('table:has(caption:text("Down payment")) tbody tr td:nth-child(2)').allTextContents();
  assert.equal(parts.length, 10);
  const centavos = parts.reduce((sum, t) => sum + Number(t.replace(/[,.]/g, '')), 0);
  assert.equal(centavos, 3892550);

  await tab('attendance');
  await on('#Absent-learner-1').click();
  assert.match(await on('#view').textContent(), /10 not marked yet/);
  await on('#rest-present').click();
  assert.match(await on('#view').textContent(), /Complete: 10 present, 1 absent, 0 late/);
  await shot('attendance');

  await tab('class-record');
  await on('#score-0-0').fill('11');
  await on('#score-0-0').press('Enter');
  assert.match(await on('#score-error').textContent(), /highest possible score is 10/);
  assert.equal(await frame.evaluate(() => document.activeElement.id), 'score-1-0');
  await shot('class-record');
  await on('#score-0-0').fill('9.5');
  await on('#score-0-0').press('Enter');
  assert.equal(await on('#score-error').textContent(), '');
  assert.match(await on('#last').textContent(), /Saved 9.5 of 10 in Quiz 1 for Bakya/);

  await tab('report-card');
  assert.equal(await on('.card td.slot').count(), 9);
  assert.match(await on('.card').textContent(), /Not computed yet/);
  await shot('report-card');
  await tab('forms');
  assert.equal(await on('#forms-table tbody tr').count(), 10);
  await shot('forms');

  await tab('vouchers');
  assert.match(await on('#findings').textContent(), /4 things/);
  await shot('vouchers');
  await on('#voucher-6-amount').fill('8000');
  await on('#voucher-6-save').click();
  assert.match(await on('#findings').textContent(), /3 things/);

  await tab('needs');
  assert.ok(await on('.list h3').count() > 0);
  await shot('needs');
  await tab('home');
  assert.equal(await on('.steps [aria-label="Done"]').count(), 6);
  await on('#today').fill('2027-09-20');
  await on('#move-today').click();
  assert.match(await on('#last').textContent(), /20 September 2027/);
  await shot('home-done');
  assert.deepEqual(problems, []);
  await context.close();
  console.log(`ok ${width} ${theme}`);
}

(async () => {
  fs.mkdirSync(shots, { recursive: true });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const base = `http://127.0.0.1:${server.address().port}`;
  const browser = await chromium.launch();
  try {
    for (const width of [360, 390, 720, 1280]) for (const theme of ['light', 'dark']) await story(browser, base, width, theme);
  } finally {
    await browser.close();
    server.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
