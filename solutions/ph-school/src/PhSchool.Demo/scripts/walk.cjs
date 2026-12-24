// Walks the whole story in a sandboxed frame under the page host's content policy, and fails on any
// console error, any sideways page scroll, or an answer that is not the expected one.
// Usage: node walk.cjs <site folder> <screenshot folder> [--cors] [--blanks <folder>]
// --blanks is a folder with the official sf5.xlsx and sf10-jhs.xlsx. They are never part of the repository or
// the site, so without it the walk says that filling them was not tried.
// --cors lets the frame fetch its own files, which some hosts allow and some do not.
const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { chromium } = require('playwright');
const { compare } = require('./xlsx-cells.cjs');

const [site, shots] = process.argv.slice(2);
const cors = process.argv.includes('--cors');
const blanks = process.argv.includes('--blanks') ? process.argv[process.argv.indexOf('--blanks') + 1] : null;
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

const SF5 = {
  C7: 'Kunwari Academy', G5: '2027-2028', J7: 'Grade 7', M7: 'Sampaguita', L36: 'Gng. Pisara', A33: '5', A60: '6', A61: '11',
  A13: '999900000001', B13: 'Bakya, Andoy Tabo', A14: '999900000002', B14: 'Kutsara, Benjo Mangkok', A15: '999900000003', B15: 'Parol, Carlito Kandila',
  A16: '999900000004', B16: 'Salakot, Dindo Kapote', A17: '999900000005', B17: 'Walis, Edong Pandakot',
  A34: '999900000006', B34: 'Banig, Luningning Unan', A35: '999900000011', B35: 'Duyan, Ligaya Kumot', A36: '999900000007', B36: 'Kaldero, Mayumi Sandok',
  A37: '999900000008', B37: 'Payong, Nenita Bota', B38: 'Suklay, Perlita Salamin', A39: '999900000010', B39: 'Tsinelas, Rosing Medyas',
};
const SF10 = {
  G7: 'Kutsara', W7: 'Benjo', AX7: 'Mangkok', M8: '999900000002', AH8: '11/02/2014', AV8: 'Male',
  E21: 'Kunwari Academy', I22: '7', N22: 'Sampaguita', V22: '2027-2028', AI22: 'Gng. Pisara',
};

async function officialBlanks(page, on, frame, shot) {
  const asked = [];
  page.on('request', r => asked.push(r.url()));
  const pick = (name, buffer) => on('#blank').setInputFiles({ name, mimeType: 'application/octet-stream', buffer });
  const refused = async (name, buffer, words) => {
    await pick(name, buffer);
    await on('#blank-problem', { hasText: words }).waitFor();
    assert.equal(await on('#filled').count(), 0);
  };
  const fill = async (name, expected, emptied, lostNames) => {
    const blank = fs.readFileSync(path.join(blanks, name));
    await pick(name, blank);
    await on('#filled').waitFor();
    if (name.startsWith('sf10')) await on('#blank-learner').selectOption('learner-2');
    await on('#save-form-0').click();
    await on('#save-form-0', { hasText: 'Saved' }).waitFor();
    const copy = Buffer.from(await frame.evaluate(() => window.savedFile), 'base64');
    fs.writeFileSync(path.join(shots, 'filled-' + name), copy);
    const result = compare(blank, copy);
    assert.ok(result.compared > 500, `only ${result.compared} cells compared`);
    assert.deepEqual(result.changed, expected);
    assert.deepEqual(result.other, []);
    assert.deepEqual(result.emptied, emptied);
    assert.deepEqual(result.lostNames, lostNames);
    const seen = await on('.paper.tall td.line').allTextContents();
    assert.deepEqual([...seen].sort(), Object.values(expected).sort());
    assert.match(await on('.filled-count').textContent(), new RegExp(`^${seen.length} boxes filled in`));
    assert.match(await on('#filled-notes').textContent(), /"Sampaguita" is there in full, but the box is narrow/);
    await on('#filled').scrollIntoViewIfNeeded();
    await shot('blank-' + name.replace('.xlsx', ''));
    return copy;
  };

  assert.equal(await on('#address').textContent(), 'https://support.lis.deped.gov.ph/support/downloads/');
  assert.match(await on('#stays').textContent(), /stays in your browser/);
  assert.match(await on('#stays-empty').textContent(), /four quarters.*have not seen an official blank for three terms/);
  await refused('notes.xlsx', Buffer.from('not a workbook'), 'could not be read');
  await refused('big.xlsx', Buffer.alloc(10 * 1024 * 1024 + 1), 'larger than 10 MB');
  await refused('other.xlsx', fs.readFileSync(path.join(shots, 'saved.xlsx')), 'not one of the two blanks');
  await shot('blank-refused');
  if (blanks) {
    const sf5 = await fill('sf5.xlsx', SF5, [], ['docProps/core.xml', 'xl/comments1.xml', 'xl/workbook.xml']);
    assert.match(await on('#filled-notes').textContent(), /Suklay, Perlita S\. has no LRN yet/);
    await refused('sf5-again.xlsx', sf5, 'already has something typed');
    await fill('sf10-jhs.xlsx', SF10, ['xl/worksheets/sheet2.xml A11'], ['docProps/core.xml', 'xl/sharedStrings.xml', 'xl/workbook.xml']);
  }
  assert.deepEqual(asked, [], 'the page asked the network for something while it had the file');
}

// The numbers are the page's own made-up scores put through the rules. They are not official examples.
async function grades(on, frame, shot) {
  const grade = id => on('#grade-' + id).textContent();
  const open = async id => { await on('#grade-' + id).click(); assert.equal(await frame.evaluate(() => document.activeElement.id), 'workings-title'); };
  assert.equal(await on('.grade').count(), 11);
  // One learner's scores land on an exact half, so the open rounding rule would change the grade.
  assert.equal(await grade('learner-6'), '86or 85');
  await open('learner-6');
  assert.equal(await on('#steps tbody tr').count(), 6);
  assert.match(await on('#steps tfoot').textContent(), /Added up85\.5Term grade86/);
  assert.match(await on('#open-rules').textContent(), /This rule is not confirmed yet\. .*exact half.*85, with this answer instead/);
  await shot('grade-steps');
  await open('learner-2');
  assert.equal(await on('#open-rules .other').count(), 0);
  assert.equal(await on('#open-rules details[open]').count(), 0);
  assert.match(await on('#open-rules summary').textContent(), /2 rules used here are not confirmed yet/);
  // The grade answers to the score at once, and the box keeps the cursor.
  const before = await grade('learner-2');
  await on('#score-1-3').fill('0');
  await on('#score-1-3').press('Enter');
  assert.equal(await frame.evaluate(() => document.activeElement.id), 'score-2-3');
  assert.ok(parseInt(await grade('learner-2'), 10) < parseInt(before, 10));
  await on('#undo').click();
  assert.equal(await grade('learner-2'), before);
  // A blank is not a zero.
  await open('learner-4');
  assert.equal(await grade('learner-4'), 'Held');
  assert.match(await on('#held').textContent(), /Quiz 2 is not recorded yet/);
  assert.equal(await on('#term-grade').count(), 0);
  await shot('grade-held');
  await open('learner-3');
  assert.match(await on('#floor').textContent(), /The scores give 52\./);
  await on('#fill-term').click();
  assert.equal(await on('.grade.Held').count(), 0);
  assert.equal(await on('#fill-term').count(), 0);
  await on('#subject').selectOption('Music and Arts');
  assert.match(await on('#part-of').textContent(), /part of MAPEH/);
  assert.equal(await on('.grade.Held').count(), 11);
  await on('#subject').selectOption('Mathematics');
}

async function reportCard(on, frame, shot) {
  const line = async area => (await on('#card tr', { hasText: area }).first().locator('td').allTextContents()).map(t => t.trim());
  assert.match(await on('#card').textContent(), /school layout, not the official SF9/);
  assert.match(await on('.top').textContent(), /School layout, not the official SF9/);
  assert.match(await on('#never-held').textContent(), /never holds back/);
  await on('#card-learner').selectOption('learner-6');
  assert.deepEqual((await line('Mathematics')).slice(0, 5), ['Mathematics', '86', '', '', '']);
  assert.match(await on('#card').textContent(), /Filipino, Term 1: no grade yet/);
  await shot('report-card-term-1');
  await on('#fill-year').click();
  await on('#through').selectOption('3');
  const maths = await line('Mathematics');
  assert.ok(maths.slice(1, 5).every(t => /^\d\d$/.test(t)), maths.join());
  assert.equal(maths[6], 'Passed');
  assert.equal(await on('#card tr', { hasText: 'PE and Health' }).count(), 1);
  assert.match(await on('#results').textContent(), /General average: \d\d.*Promoted\./);
  assert.match(await on('#open-rules').textContent(), /The official SF9 for three terms/);
  await shot('report-card-year');
  await on('#save-card').click();
  await on('#save-card', { hasText: 'Saved' }).waitFor();
  const file = Buffer.from(await frame.evaluate(() => window.savedFile), 'base64');
  assert.equal(file.subarray(0, 2).toString(), 'PK');
  fs.writeFileSync(path.join(shots, 'report-card.xlsx'), file);
  await on('#card-learner').selectOption('learner-5');
  assert.match(await on('#results').textContent(), /Summer Remedial Class: Mathematics, Science/);
  await on('#card-learner').selectOption('learner-6');
}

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
  await on('#enrol').click();
  assert.match(await on('#middleName-error').textContent(), /cannot have < or >/);
  await on('#middleName').fill('Kumot');
  await on('#lrn').fill('123');
  await on('#enrol').click();
  assert.match(await on('#lrn-error').textContent(), /12 digits/);
  await shot('learners');
  await on('#lrn').fill('999900000011');
  await on('#enrol').click();
  await on('#family-owes').waitFor();
  assert.equal(await on('#family-owes').textContent(), '₱38,925.50');
  assert.match(await on('#learner option:checked').textContent(), /Duyan, Ligaya K\.$/);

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
  const takeBack = async (owes, rows) => {
    await on('button.link', { hasText: 'Take the voucher back' }).click();
    await on('#reason').fill('Left the program');
    await on('#void-now').click();
    assert.equal(await on('#family-owes').textContent(), '₱' + owes);
    const left = (await on('#instalments tbody td:nth-child(3)').allTextContents()).map(t => Number(t.replace(/[,.]/g, '')));
    assert.equal(left.length, rows);
    assert.equal(left.reduce((sum, n) => sum + n, 0), Number(owes.replace(/[,.]/g, '')));
    assert.equal(await on('#left-in-all').textContent(), owes);
  };
  // On the day it was posted, a voucher taken back was a mistake, and the instalments simply grow.
  await takeBack('36,925.25', 9);
  assert.equal(await on('#undecided').count(), 0);
  await on('#undo').click();
  await on('#learner').selectOption('learner-3');
  await takeBack('36,925.50', 11);
  assert.match(await on('#undecided').textContent(), /8,000\.00Due date not decided/);
  await shot('voucher-back');
  await on('#undo').click();
  assert.equal(await on('#undecided').count(), 0);
  await on('#learner').selectOption('learner-11');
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
  await grades(on, frame, shot);

  await tab('report-card');
  await reportCard(on, frame, shot);
  await on('#undo').click();
  await tab('forms');
  assert.match(await on('#paper').textContent(), /July 2027, 11 school days counted/);
  assert.equal(await on('#paper tr').count(), 21);
  assert.equal(await on('#paper + .error').count(), 0);
  await on('#save-xlsx').click();
  await on('#save-xlsx', { hasText: 'Saved' }).waitFor();
  const file = Buffer.from(await frame.evaluate(() => window.savedFile), 'base64');
  assert.equal(file.subarray(0, 2).toString(), 'PK');
  fs.writeFileSync(path.join(shots, 'saved.xlsx'), file);
  assert.equal(await on('#forms-table tbody tr').count(), 10);
  await shot('forms');
  await officialBlanks(page, on, frame, shot);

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
    ['amount-differs', 'Warning', 'VCH-AMOUNT-DIFFERS', /own records/],
    ['not-enrolled', 'Error', 'VCH-NO-ENROLMENT', /RA 12327, Sec. 14\(b\)\(1\)/],
    ['same-certificate', 'Error', 'VCH-SAME-CERTIFICATE', /own records/],
    ['paper-missing', 'Warning', 'VCH-DOCUMENTS-MISSING', /RA 12327, Sec. 3/],
    ['enrolled-twice', 'Warning', 'VCH-TWO-ENROLMENTS', /^Enrolled twice at the same time/],
    ['impossible-attendance', 'Warning', 'VCH-ATTENDANCE-NOT-POSSIBLE', /^The attendance numbers cannot be true/],
    ['lrn-on-another', 'Warning', 'VCH-LRN-ON-ANOTHER-RECORD', /^Two learners have the same LRN/],
    ['certificate-on-another', 'Warning', 'VCH-CERTIFICATE-ON-ANOTHER-GRANT', /^Two grants have the same certificate number/],
    ['wrong-year', 'Error', 'VCH-SCHOOL-YEAR-DIFFERS', /^The bill has a line for the wrong school year/],
    ['wrong-instalment', 'Warning', 'VCH-INSTALMENT-WRONG', /^Billed for an instalment that does not exist/],
    ['impossible-amount', 'Warning', 'VCH-AMOUNT-NOT-POSSIBLE', /^The billed amount cannot be right/],
    ['impossible-charges', 'Warning', 'VCH-CHARGES-NOT-POSSIBLE', /^The learner's fees add up to less than zero/],
  ];
  const notes = [
    ['same-grade-last-year', 'VCH-INFO-LEFT-SAME-GRADE-LAST-YEAR', /^In the same grade for part of last yearParol, Carlito K/],
    ['credit-not-posted', 'VCH-INFO-CREDIT-NOT-POSTED', /^On the draft bill, but not on the account yet.*Parol, Carlito K/],
    ['no-summary', 'VCH-INFO-NO-SUMMARY', /^The bill has no summary by grade/],
    ['grant-ended', 'VCH-GRANT-ENDED', /^The grant has endedParol, Carlito K.*The billing cut-off is not known/],
  ];
  assert.equal(await on('.choices button').count(), planted.length + notes.length + 1);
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
    if (name !== 'wrong-year') assert.match(text, /Parol, Carlito K\./);
    assert.match(text, rule);
    assert.doesNotMatch(text, /learner-\d|section-\d|programme|under esc/);
    if (['left-early', 'enrolled-twice'].includes(name)) await shot('vouchers-' + name);
  }
  for (const [name, code, words] of notes) {
    await on('#plant-' + name).click();
    await on('#run-check').click();
    assert.equal(await on('#findings').textContent(), 'No mistakes found', name);
    assert.match(await on(`.finding.Info[data-code="${code}"]`).textContent(), words);
  }
  const clean = async () => {
    await tab('vouchers');
    await on('#plant-none').click();
    await on('#run-check').click();
    assert.equal(await on('#findings').textContent(), 'No mistakes found');
    assert.equal(await on('.finding.Error, .finding.Warning').count(), 0);
    for (const [, code] of notes) assert.equal(await on(`.finding[data-code="${code}"]`).count(), 0, code);
  };
  await clean();

  // Take a voucher back for real, check, undo, check.
  await tab('tuition');
  await on('#learner').selectOption('learner-3');
  await takeBack('36,925.50', 11);
  await tab('vouchers');
  await on('#run-check').click();
  assert.equal(await on('#findings').textContent(), '1 finding');
  const back = on('.finding.Warning');
  assert.equal(await back.count(), 1);
  assert.equal(await back.getAttribute('data-code'), 'VCH-CREDIT-VOIDED');
  assert.match(await back.textContent(), /^The voucher was taken back, but it is still on the bill.*Parol, Carlito K.*8,000\.00 was reversed/);
  await shot('voucher-taken-back');
  await on('#undo').click();
  await clean();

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
  assert.match(await on('#paper').textContent(), /September 2027, 0 school days counted/);
  await on('#sheet-month').selectOption('2027-06');
  assert.match(await on('#paper').textContent(), /June 2027, 18 school days counted/);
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
    if (!blanks) console.log('The official blanks were not tried. Give their folder with --blanks.');
  } finally {
    await browser.close();
    server.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
