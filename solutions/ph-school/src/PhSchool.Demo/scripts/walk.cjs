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
  await page.addInitScript(() => {
    const save = async ({ data }) => { window.savedFile = btoa(String.fromCharCode(...data)); return { status: 'saved' }; };
    window.claude = { use: async name => name === 'downloads' ? { save } : null };
  });
  const problems = [];
  page.setDefaultTimeout(8000);
  page.on('console', m => { if (['error', 'warning'].includes(m.type())) { problems.push(`${m.type()}: ${m.text()}`); console.error(m.text()); } });
  page.on('pageerror', e => { problems.push('pageerror: ' + e.message); console.error(e.stack); });
  await page.goto(base + '/frame');
  const frame = page.frames().find(f => f.url().includes('/site/')) ?? await (await page.waitForSelector('iframe')).contentFrame();
  const on = (selector, options) => frame.locator(selector, options);
  const shot = async name => {
    const sideways = await frame.evaluate(() => document.documentElement.scrollWidth - innerWidth);
    assert.ok(sideways <= 0, `${name} at ${width} scrolls sideways by ${sideways}`);
    await page.screenshot({ path: path.join(shots, `${width}-${theme}-${name}.png`) });
    const tall = await frame.evaluate(() => document.documentElement.scrollHeight);
    await page.setViewportSize({ width, height: Math.min(tall, 5000) });
    await page.screenshot({ path: path.join(shots, `${width}-${theme}-${name}-full.png`) });
    await page.setViewportSize({ width, height: width < 600 ? 800 : 860 });
  };
  const tab = async name => { await on(`#tabs a[href="#${name}"]`).click(); await on(`#tabs a[aria-current][href="#${name}"]`).waitFor(); };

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
  await on('#family-owes').waitFor();
  assert.equal(await on('#family-owes').textContent(), '₱38,925.50');
  assert.match(await on('#learner option:checked').textContent(), /Duyan, Ligaya B\.$/);

  await on('#amount').fill('100.005');
  await on('#post').click();
  assert.match(await on('#amount-error').textContent(), /two decimals/);
  await on('#reference').fill('');
  await on('#amount').fill('10,000.25');
  await on('#post').click();
  assert.match(await on('#reference-error').textContent(), /reference number/);
  await on('#reference').fill('PR-101');
  await on('#amount').fill('10,000.25');
  await on('#post').click();
  assert.match(await on('#reused').textContent(), /PR-101 is already on a payment of 10,000.00 from Bakya, Andoy T./);
  assert.equal(await on('#family-owes').textContent(), '₱38,925.50');
  await shot('reused');
  // Accepting one number does not accept another reused one typed after the warning.
  await on('#reference').fill('pr-102');
  await on('#reuse').click();
  assert.match(await on('#reused').textContent(), /Kutsara, Benjo M./);
  await on('#change-reference').click();
  assert.equal(await frame.evaluate(() => document.activeElement.id), 'reference');
  await on('#reference').fill('PR-101');
  await on('#post').click();
  await on('#reuse').click();
  assert.equal(await on('#family-owes').textContent(), '₱28,925.25');
  assert.equal(await on('#voucher-owes').textContent(), '₱8,000.00');
  await shot('tuition');
  await on('button.link', { hasText: 'Void this payment' }).first().click();
  await on('#void-now').click();
  assert.match(await on('#reason-error').textContent(), /needs a reason/);
  await on('#reason').fill('Typed twice');
  await shot('void');
  await on('#void-now').click();
  assert.equal(await on('#family-owes').textContent(), '₱38,925.50');
  await on('#undo').click();
  assert.equal(await on('#family-owes').textContent(), '₱28,925.25');
  const parts = await on('#instalments tbody tr td:nth-child(2)').allTextContents();
  assert.equal(parts.length, 9);
  assert.equal(parts.reduce((sum, t) => sum + Number(t.replace(/[,.]/g, '')), 0), 3892550);
  await on('#amount').fill('29000');
  await on('#post').click();
  assert.equal(await on('#family-owes').textContent(), '₱0.00');
  assert.equal(await on('#family-credit').textContent(), '₱74.75');
  await on('#undo').click();

  await tab('attendance');
  await on('#Absent-learner-1').click();
  assert.match(await on('#view').textContent(), /10 not marked yet/);
  await on('#rest-present').click();
  assert.match(await on('#view').textContent(), /Complete: 10 present, 1 absent, 0 late/);
  // July has 12 weekdays to the 16th, less one suspended. 11 days, everyone marked.
  assert.match(await on('#month-counts').textContent(), /School days counted11Average/);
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
  assert.match(await on('#last').textContent(), /Bakya, Andoy T.: Quiz 1 saved, 9.5 of 10/);

  await tab('report-card');
  assert.equal(await on('.card td.slot').count(), 9);
  assert.match(await on('.card').textContent(), /Not computed yet/);
  assert.match(await on('#never-held').textContent(), /never holds back/);
  await shot('report-card');
  await tab('forms');
  assert.match(await on('.paper').textContent(), /July 2027, 11 school days counted/);
  assert.equal(await on('.paper tr').count(), 21);
  assert.equal(await on('.paper + .error').count(), 0);
  await on('#save-xlsx').click();
  await on('#save-xlsx', { hasText: 'Saved' }).waitFor();
  const file = Buffer.from(await frame.evaluate(() => window.savedFile), 'base64');
  assert.equal(file.subarray(0, 2).toString(), 'PK');
  fs.writeFileSync(path.join(shots, 'saved.xlsx'), file);
  assert.equal(await on('#forms-table tbody tr').count(), 10);
  await shot('forms');

  await tab('vouchers');
  assert.equal(await on('#bill tbody tr').count(), 7);
  assert.equal(await on('#findings').count(), 0);
  await on('#run-check').click();
  assert.equal(await on('#findings').textContent(), 'No mistakes found');
  assert.equal(await on('.finding.Error, .finding.Warning').count(), 0);
  assert.ok(await on('.finding.Info').count() > 0);
  await shot('vouchers-clean');
  const planted = [
    ['left-early', 'Warning', 'VCH-LEFT-BEFORE-CUT-OFF', /assumption/],
    ['billed-twice', 'Error', 'VCH-BILLED-TWICE', /own records/],
    ['amount-differs', 'Error', 'VCH-AMOUNT-DIFFERS', /own records/],
    ['not-enrolled', 'Error', 'VCH-NO-ENROLMENT', /RA 12327, Sec. 14\(b\)\(1\)/],
    ['same-certificate', 'Error', 'VCH-SAME-CERTIFICATE', /own records/],
    ['paper-missing', 'Warning', 'VCH-DOCUMENTS-MISSING', /RA 12327, Sec. 3/],
  ];
  assert.equal(await on('.choices button').count(), planted.length + 1);
  for (const [name, severity, code, rule] of planted) {
    await on('#plant-' + name).click();
    assert.equal(await on('#findings').count(), 0);
    await on('#run-check').click();
    assert.equal(await on('#findings').textContent(), '1 finding', name);
    const finding = on('.finding.Error, .finding.Warning');
    assert.equal(await finding.count(), 1, name);
    assert.equal(await finding.getAttribute('data-code'), code);
    assert.ok((await finding.getAttribute('class')).includes(severity), name);
    const text = await finding.textContent();
    assert.match(text, /Parol, Carlito K\./);
    assert.match(text, rule);
    assert.doesNotMatch(text, /learner-\d|programme esc|under esc/);
    if (['left-early', 'not-enrolled'].includes(name)) await shot('vouchers-' + name);
  }
  await on('#plant-none').click();
  await on('#run-check').click();
  assert.equal(await on('#findings').textContent(), 'No mistakes found');

  await tab('needs');
  assert.ok(await on('.list h3').count() > 0);
  await shot('needs');
  await tab('home');
  assert.equal(await on('.steps [aria-label="Done"]').count(), 6);
  await on('#today').fill('2027-09-20');
  await on('#move-today').click();
  assert.match(await on('#last').textContent(), /20 September 2027/);
  await shot('home-done');
  await tab('forms');
  assert.match(await on('.paper').textContent(), /September 2027, 0 school days counted/);
  await on('#sheet-month').selectOption('2027-06');
  assert.match(await on('.paper').textContent(), /June 2027, 18 school days counted/);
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
